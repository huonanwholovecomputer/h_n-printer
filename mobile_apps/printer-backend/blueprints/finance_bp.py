# -*- coding: utf-8 -*-
"""财务与统计蓝图：财务配置/我的统计/管理员统计/订单状态类型人工订正（B4 自 app.py 迁出，纯搬运）。

2026-12-22 单文件巨石拆分 B2：自 app.py 纯搬运。对外 URL / 响应 / 事务边界不变。
依赖解析：本模块内的函数/类互相直接用名字；对 app.py 仍保留的全局（配置、锁、其他模块函数）
一律通过 ``_APP.<name>`` 在调用时动态读取，保证测试 monkeypatch 与运行时重赋值语义等价。
"""
from __future__ import annotations

import os
import copy
import base64
import glob
import hashlib
import hmac
import io
import json
import logging
import shutil
import socket
import sqlite3
import string
import secrets
import subprocess
import sys
import tempfile
import threading
import time
import uuid
import math
import re
import urllib.parse
from collections import OrderedDict, defaultdict
from datetime import datetime, timedelta
from functools import wraps
from urllib import request as urlrequest, parse as urlparse

from apscheduler.schedulers.background import BackgroundScheduler
from flask import Flask, g, request, jsonify, send_file, redirect, Response
from flask_socketio import SocketIO, emit, disconnect, join_room
from flask_cors import CORS
import requests

from itsdangerous import URLSafeTimedSerializer, BadSignature, SignatureExpired
from werkzeug.exceptions import HTTPException
from werkzeug.middleware.proxy_fix import ProxyFix

# S3-04（DS-24）：文件访问审计（谁、读了哪个文件、何时）。
# 独立模块：不 import Flask、不依赖 app 的任何全局量；坏了也只影响"记不记"，不影响主流程。
import file_audit

# COS 只读预签名（下载码体系）。这个模块是纯标准库实现，缺文件时整体降级为
# 「通道未配置」，不会把服务拖挂。
try:
    import update_cos
except Exception as _e:  # noqa: BLE001
    update_cos = None
    print(f"[WARN] update_cos 模块加载失败，COS 下载通道不可用: {type(_e).__name__}: {_e}")

try:
    from PIL import Image
    HAS_PIL = True
    # 防解压炸弹（P0-2）：单张图片像素数上限 5000 万，超限抛 DecompressionBombError
    Image.MAX_IMAGE_PIXELS = 50_000_000
except ImportError:
    HAS_PIL = False

import sys as _sys
_APP = _sys.modules.get("app")
if _APP is None or not hasattr(_APP, "app"):
    _APP = _sys.modules.get("__main__")
if _APP is None or not hasattr(_APP, "app"):
    raise RuntimeError("blueprints.finance_bp 必须由 app.py 导入（依赖 app 模块动态解析）")

def get_finance_config():
    """读取收支清算云端配置（需 printer token 认证）。data 为 null 表示尚未保存。"""
    token = _APP._get_printer_token()
    if not _APP._authenticate_printer(token):
        return jsonify({"success": False, "message": "token 无效"}), 403
    conn = _APP.get_db()
    try:
        row = conn.execute(
            "SELECT data, COALESCE(rev, 0) AS rev FROM finance_config WHERE id = 1").fetchone()
    finally:
        conn.close()
    if row and row["data"]:
        try:
            return jsonify({"success": True, "data": json.loads(row["data"]),
                            "server_version": int(row["rev"] or 0)})
        except Exception:
            return jsonify({"success": False, "message": "配置数据损坏"}), 500
    return jsonify({"success": True, "data": None, "server_version": 0})


def save_finance_config():
    """保存收支清算云端配置（需 printer token 认证）。body: {"data": {...完整配置}}"""
    token = _APP._get_printer_token() or (request.get_json(silent=True) or {}).get("token", "")
    if not _APP._authenticate_printer(token):
        return jsonify({"success": False, "message": "token 无效"}), 403
    data = request.get_json(silent=True) or {}
    payload = data.get("data", None)
    if payload is None:
        return jsonify({"success": False, "message": "缺少 data"}), 400
    if isinstance(payload, dict):
        payload.pop("_filepath", None)  # 清理内部字段
    with _APP.db_lock:
        conn = _APP.get_db()
        try:
            # 修订号回写进正文（2026-11-30）：落库那份 data.meta.version 以前是**保存前**的
            # 客户端基线（前端先序列化 body 再收 server_version），天生比 rev 落后一版。
            # 于是每次重开页面，页面的基线就比 rev 少 1，第一次保存必然判成「别的设备改过」
            # —— 现场就是这个弹框每分钟刷一次（服务器 v100、本机也显示基于 v100）。
            # 现在保存前先算出本次的修订号并写进 data.meta.version：落库那份与 rev 同号，
            # 下一台设备 GET 回来的基线就是准的。只改带 meta 的正文（结算页固定带），
            # 不往其它形状的 payload 里塞字段，保证 data 对这类调用方仍原样往返。
            _cur_row = conn.execute(
                "SELECT COALESCE(rev, 0) FROM finance_config WHERE id = 1").fetchone()
            _new_rev = (int(_cur_row[0]) if _cur_row else 0) + 1
            if isinstance(payload, dict) and isinstance(payload.get("meta"), dict):
                payload["meta"]["version"] = _new_rev
            # 体检 🔴8（2026-11-10）：每次成功保存都把 rev +1，并**返回**新修订号。
            # 前端 `_saveToServer` 拿它和本地 clientVersion 比：`server_version > clientVersion + 1`
            # 就说明期间有别的设备写过 —— 这时必须由人来选「重新加载云端」还是「强制覆盖」，
            # 不能像以前那样静默整份覆盖（后端不返回 server_version 时前端 conflict 恒 false）。
            conn.execute(
                "INSERT INTO finance_config (id, data, updated_at, rev) VALUES (1, ?, ?, 1) "
                "ON CONFLICT(id) DO UPDATE SET data = excluded.data, "
                "updated_at = excluded.updated_at, "
                "rev = COALESCE(finance_config.rev, 0) + 1",
                (json.dumps(payload, ensure_ascii=False),
                 datetime.now().strftime("%Y-%m-%d %H:%M:%S")),
            )
            conn.commit()
            _rev_row = conn.execute(
                "SELECT COALESCE(rev, 0) FROM finance_config WHERE id = 1").fetchone()
            _rev = int(_rev_row[0]) if _rev_row else 0
        except Exception:
            conn.rollback()
            raise
        finally:
            conn.close()
    return jsonify({"success": True, "server_version": _rev, "message": "配置已保存"})


def statistics_my():
    """当前登录用户查看自己的月度打印统计（基于 order_files 聚合）"""
    _now = datetime.now()
    year = request.args.get("year", str(_now.year))
    month = request.args.get("month", str(_now.month))
    # D5：参数来自 query，**必须校验**后再用。原实现把 year/month 原样塞进 SQL 比较，
    # 末尾又 int(year)/int(month) ⇒ 任意已登录用户 GET ?year=abc 就能拿到 500。
    # 这里显式收敛（年份 1970..2100、月份 1..12；允许 "7" 这种不带前导零的写法并归一），
    # 非法值直接 400 —— 不静默回落到本月：那会给用户看**错月份**的统计，比报错更糟。
    try:
        _year_int = int(str(year).strip())
        if not (1970 <= _year_int <= 2100):
            raise ValueError
        _month_int = int(str(month).strip())
        if not (1 <= _month_int <= 12):
            raise ValueError
    except (TypeError, ValueError):
        return jsonify({"success": False,
                        "message": "参数非法：year 需为 1970-2100、month 需为 1-12"}), 400
    year = f"{_year_int:04d}"
    month = f"{_month_int:02d}"

    conn = _APP.get_db()
    row = conn.execute(
        """
        SELECT SUM(COALESCE(of_count.pages, o.page_count * o.copies)) AS total_pages,
               COUNT(DISTINCT o.id) AS total_orders
        FROM orders o
        LEFT JOIN (
            SELECT order_id,
                   SUM(page_count * copies) AS pages
            FROM order_files
            WHERE status != 'canceled'
            GROUP BY order_id
        ) of_count ON o.id = of_count.order_id
        WHERE o.openid = ?
          AND strftime('%Y', o.created_at) = ?
          AND strftime('%m', o.created_at) = ?
          AND o.status != 'canceled'
        """,
        (g.openid, year, month.zfill(2)),
    ).fetchone()
    conn.close()

    total_pages = row["total_pages"] or 0
    total_orders = row["total_orders"] or 0

    return jsonify({
        "success": True,
        "year": _year_int,
        "month": _month_int,
        "stats": {
            "total_pages": total_pages,
            "total_orders": total_orders,
        },
    })


def admin_order_status():
    """收支清算页人工订正订单状态（需 printer token 认证）。

    为什么父订单与子任务一起改：`aggregate_order_status()` 才是状态的权威口径
    （订单明细展示的也是聚合值），只改 orders.status 会被下一次聚合/回报刷回去 ——
    把全部子任务一并写成目标终态，聚合结果就等于目标状态（无子任务的历史老单直接改父订单）。

    locked_at 一并清空：终态不该再被 3 分钟反馈超时 / 孤儿回收 / 保活逻辑盯上。
    子任务里已 sent 的也照改（订正的是账目口径，与 abandon_order「只动非终态、语义是打印机放弃」不同）。

    **五终态不都是"最终裁决"**（2026-10-18 审查 🟡 + 用户口径）：
      · canceled / abandoned / rejected = 「云端不再主动让它打印」⇒ 提交成功后**必须通知设备端**
        （`_notify_order_no_longer_printable` 复用 order_canceled 链路，真的清掉在线设备侧在飞队列）。
        ⚠ 但它**不是**对设备的最终裁决：设备离线时收不到通知、照旧把纸打出来并如实回报成功的话，
        `on_print_success` 会按回报把它记成 sent（**打印这张单的机器说了算**，纸出来了账就要算）。
      · failed = 「本轮没成功」：设备迟到的 print_success 同样会把它救回 sent
        （2026-09 已为"迟到的成功回报被白名单挡掉 ⇒ 订单永久失败"付过代价）。
        前端订正为 failed 后不要假设库内恒为 failed，页面刷新/切口径会重新拉数。
      · sent 天然不会再被改动（除非设备真的又回报一次成功，那也是 sent）。
      · 反向不成立：设备报**失败**不会把人工终态改掉（`on_print_fail` 的白名单不含这三态与 sent）——
        那是「被取消后剩余任务回报失败」的副产物，放行只会把「已取消」标签弄成「打印失败」，与钱无关。

    畸形请求体（JSON 数组/字符串/数字/布尔）必须 fail-closed：请求体解析一次并做 dict 守卫，
    不能让鉴权表达式自己崩成 500（未认证也能 500 属可用性缺陷）。
    **深嵌套请求体**（depth ≥ 1000）会让 json.loads 抛 RecursionError —— 它不是 ValueError，
    `silent=True` 挡不住，所以解析本身也要包住（2026-10-18 审查 🟡）。
    order_id 只认**规范十进制**（纯 ASCII 数字、无前后空白、无前导零）：SQLite 的 INTEGER
    亲和性会把 '1.0' / '01' / '+1' / ' 1 ' / '1e0' 都折算成 id=1 并**真的改写订单 1**，
    「id 写错」绝不能命中另一张单。
    """
    try:
        data = request.get_json(silent=True)
    except Exception:
        # RecursionError（深嵌套）/ 解析期其它异常：当成"没有请求体"，交给下面的鉴权与参数校验
        data = None
    if not isinstance(data, dict):
        data = {}
    token = _APP._get_printer_token() or str(data.get("token") or "")
    if not _APP._authenticate_printer(token):
        return jsonify({"success": False, "message": "token 无效"}), 403

    raw_id = data.get("order_id")
    if raw_id is None or raw_id == "":
        return jsonify({"success": False, "message": "缺少 order_id"}), 400
    if isinstance(raw_id, bool) or not isinstance(raw_id, (int, str)):
        return jsonify({"success": False, "message": "order_id 不合法"}), 400
    # 只认**规范十进制**（纯 ASCII 数字、无前后空白、无前导零）：
    # '1.0' / '+1' / '1e0' / ' 1 ' 一律拒绝，'01' 还要单独挡 ——
    # SQLite 的 INTEGER 亲和性会把它们都折成 id=1，从而改错单（id 写错绝不能命中另一张单）。
    s_id = raw_id if isinstance(raw_id, str) else str(raw_id)
    if not re.fullmatch(r"[0-9]+", s_id) or (len(s_id) > 1 and s_id[0] == "0"):
        return jsonify({"success": False, "message": "order_id 不合法"}), 400
    order_id = s_id
    raw_status = data.get("status")
    new_status = raw_status.strip() if isinstance(raw_status, str) else ""
    if new_status not in _APP.MANUAL_FIX_STATUSES:
        return jsonify({"success": False, "message": "不允许改为该状态"}), 400
    # 2026-11：订正人留痕（可选字段 by，≤32 字符）。空/缺省 = ''（不记录操作者，
    # 兼容老版本前端只发 {order_id, status} 的请求体）。超长直接截断而不是 400 ——
    # 昵称类字段不值得为长度把整次订正打回。
    raw_by = data.get("by")
    by = raw_by.strip()[:32] if isinstance(raw_by, str) else ""
    fixed_at = datetime.now().strftime("%Y-%m-%d %H:%M:%S")

    files_updated = 0
    old_status = ""
    task_ids = []
    owner_clients = set()
    target_client = ""
    with _APP.db_lock:
        conn = _APP.get_db_conn()
        try:
            conn.execute("BEGIN IMMEDIATE")
            row = conn.execute(
                "SELECT status, target_client FROM orders WHERE id = ?", (order_id,)
            ).fetchone()
            if not row:
                return jsonify({"success": False, "message": "订单不存在"}), 404
            old_status = row["status"]
            target_client = (row["target_client"] or "").strip()
            # v7.19（L1-2）：人工订正**只对已经结束的单开放** —— 前置判据是「当前状态是终态」，
            # 终态集就是 MANUAL_FIX_STATUSES（两份清单同源，不再另立第三份）。
            # 活跃态（排队中 / 打印中 / 等待打印 / 文件传输中 / 预约 / 待添加 / 断线未知…）意味着
            # 任务分发（push/pull）或预约调度还会把这张单捡起来打印、设备可能正把纸打出来；
            # 这时改状态等于「页面说已结束，机器还在出纸」——钱按终态算、纸照样出。
            # 设备是订单的最终裁决者（硬规矩 6），人工只能补它已经报过的结果，不能抢跑。
            if (old_status or "").strip() not in _APP.MANUAL_FIX_STATUSES:
                conn.rollback()
                return jsonify({
                    "success": False,
                    "error": _APP._manual_fix_reject_reason(old_status),
                    "message": _APP._manual_fix_reject_reason(old_status),
                    "current_status": old_status or "",
                }), 409
            # 通知设备用的目标清单（在改写之前收集）：谁摸过这单 + 这单的目标设备。
            # 改写只动 status/locked_at，不碰 operator_client/last_operator_client，先后无差别。
            # 子任务的状态一并读出来：父单是终态、但还有一个子任务在活跃态时同样不许订正 ——
            # 聚合状态是刷出来的（aggregate_order_status），子任务还在跑就是「这单还在跑」。
            _active_files = []
            for r in conn.execute(
                "SELECT id, operator_client, last_operator_client, status FROM order_files"
                " WHERE order_id = ?",
                (order_id,),
            ).fetchall():
                task_ids.append(r["id"])
                if (r["status"] or "").strip() not in _APP.MANUAL_FIX_STATUSES:
                    _active_files.append(((r["status"] or "").strip(), r["id"]))
                for cid in (r["operator_client"], r["last_operator_client"]):
                    cid = (cid or "").strip()
                    if cid:
                        owner_clients.add(cid)
            if _active_files:
                conn.rollback()
                return jsonify({
                    "success": False,
                    "error": _APP._manual_fix_reject_reason(old_status, _active_files),
                    "message": _APP._manual_fix_reject_reason(old_status, _active_files),
                    "current_status": old_status or "",
                    "active_task_ids": [str(t) for _s, t in _active_files],
                }), 409
            cur = conn.execute(
                "UPDATE order_files SET status = ?, locked_at = '' WHERE order_id = ?",
                (new_status, order_id),
            )
            files_updated = cur.rowcount or 0
            # 订单级人工订正留痕（2026-11）：谁、什么时候把这单订正成了终态。
            # 与子任务 status 同事务写入 —— 半截成功（改了状态没记人）在审计上更糟。
            conn.execute(
                "UPDATE orders SET status = ?, manual_status_by = ?, manual_status_at = ?"
                " WHERE id = ?",
                (new_status, by, fixed_at, order_id),
            )
            conn.commit()
        except Exception:
            conn.rollback()
            raise
        finally:
            conn.close()

    print(f"  [FIX] 订单 #{order_id} 状态人工订正: {old_status} → {new_status}"
          f"（子任务 {files_updated} 个，操作者：{by or '未记录'}）")
    if new_status in _APP.NO_LONGER_PRINTABLE_STATUSES:
        # 「这单不该再有纸出来」⇒ 必须通知设备端清掉在飞队列（否则照打、账是终态、零日志）
        _APP._notify_order_no_longer_printable(order_id, new_status, task_ids,
                                          owner_clients, target_client)
    return jsonify({
        "success": True,
        "message": "订单状态已订正",
        "order_id": order_id,
        "status": new_status,
        "previous_status": old_status,
        "files_updated": files_updated,
        "manual_status_by": by,
        "manual_status_at": fixed_at,
    })


def admin_order_type():
    """收支清算页人工订正订单类型（接单 / 自打；需 printer token）。

    校验与 /api/admin/order_status 同一套（dict 守卫 / 规范十进制 id / 白名单 /
    db_lock + BEGIN IMMEDIATE）——两处口径一致，畸形请求一律 fail-closed，绝不 500。
    """
    try:
        data = request.get_json(silent=True)
    except Exception:
        data = None
    if not isinstance(data, dict):
        data = {}
    token = _APP._get_printer_token() or str(data.get("token") or "")
    if not _APP._authenticate_printer(token):
        return jsonify({"success": False, "message": "token 无效"}), 403

    raw_id = data.get("order_id")
    if raw_id is None or raw_id == "":
        return jsonify({"success": False, "message": "缺少 order_id"}), 400
    if isinstance(raw_id, bool) or not isinstance(raw_id, (int, str)):
        return jsonify({"success": False, "message": "order_id 不合法"}), 400
    s_id = raw_id if isinstance(raw_id, str) else str(raw_id)
    if not re.fullmatch(r"[0-9]+", s_id) or (len(s_id) > 1 and s_id[0] == "0"):
        return jsonify({"success": False, "message": "order_id 不合法"}), 400

    raw_type = data.get("order_type")
    new_type = raw_type.strip() if isinstance(raw_type, str) else ""
    if new_type not in _APP.MANUAL_FIX_ORDER_TYPES:
        return jsonify({"success": False, "message": "不允许改为该类型"}), 400
    is_admin_print = 1 if new_type == "self" else 0

    with _APP.db_lock:
        conn = _APP.get_db_conn()
        try:
            conn.execute("BEGIN IMMEDIATE")
            row = conn.execute(
                "SELECT is_admin_print FROM orders WHERE id = ?", (s_id,)
            ).fetchone()
            if not row:
                return jsonify({"success": False, "message": "订单不存在"}), 404
            prev = 1 if int(row["is_admin_print"] or 0) else 0
            conn.execute(
                "UPDATE orders SET is_admin_print = ? WHERE id = ?", (is_admin_print, s_id)
            )
            conn.commit()
        except Exception:
            conn.rollback()
            raise
        finally:
            conn.close()

    print(f"  [FIX] 订单 #{s_id} 类型人工订正: "
          f"{'自打' if prev else '接单'} → {'自打' if is_admin_print else '接单'}")
    return jsonify({
        "success": True,
        "message": "订单类型已订正",
        "order_id": s_id,
        "order_type": new_type,
        "previous_order_type": "self" if prev else "receive",
        "is_admin_print": is_admin_print,
    })


# 2026-11 用户需求：订单明细「用户」列也要能快捷调整（与「状态」同一把锁 / 同一个密码）。
# 与状态/类型订正的区别（别照抄状态那一套）：
#   · 改的是 orders.openid —— 订单的**实际归属用户**，小程序 / APP 的「我的订单」随新 openid 变；
#   · 不碰任何 status / locked_at / 子任务状态、不通知设备：纸打没打、还能不能打，一点没变；
#   · 只接云端订单（当前 openid 非空且 != 'local'），目标 openid 必须已存在于 users 表；
#   · files.openid 是「这份副本的上传者」（S2-05 起每次上传各自一行），**不跟着改** ——
#     那是上传者归属与保留期配额的事实记录，跟着改等于篡改审计。
def admin_order_user():
    """收支清算页人工调整订单所属用户（需 printer token）。

    校验与 /api/admin/order_status 同一套（dict 守卫 / 规范十进制 id / db_lock +
    BEGIN IMMEDIATE）—— 两处口径一致，畸形请求一律 fail-closed，绝不 500。
    """
    try:
        data = request.get_json(silent=True)
    except Exception:
        data = None
    if not isinstance(data, dict):
        data = {}
    token = _APP._get_printer_token() or str(data.get("token") or "")
    if not _APP._authenticate_printer(token):
        return jsonify({"success": False, "message": "token 无效"}), 403

    raw_id = data.get("order_id")
    if raw_id is None or raw_id == "":
        return jsonify({"success": False, "message": "缺少 order_id"}), 400
    if isinstance(raw_id, bool) or not isinstance(raw_id, (int, str)):
        return jsonify({"success": False, "message": "order_id 不合法"}), 400
    s_id = raw_id if isinstance(raw_id, str) else str(raw_id)
    if not re.fullmatch(r"[0-9]+", s_id) or (len(s_id) > 1 and s_id[0] == "0"):
        return jsonify({"success": False, "message": "order_id 不合法"}), 400

    raw_openid = data.get("openid")
    new_openid = raw_openid.strip() if isinstance(raw_openid, str) else ""
    raw_owner = data.get("owner_name")
    new_owner = raw_owner.strip() if isinstance(raw_owner, str) else ""
    # v7.19：两种归属口径互斥 —— 云端订单改 openid（真的转给某个账号），本地订单改
    # owner_name（只改变展示归属，不涉及登录）。同时给或都不给一律 fail-closed。
    if new_openid and new_owner:
        return jsonify({"success": False, "message": "openid 与 owner_name 只能二选一"}), 400
    if not new_openid and not new_owner:
        return jsonify({"success": False,
                        "message": "缺少目标用户（openid 或 owner_name）"}), 400
    if new_openid:
        if (len(new_openid) > 128
                or new_openid == "local" or new_openid.startswith("dev_")
                or not re.fullmatch(r"[A-Za-z0-9_.\-]+", new_openid)):
            return jsonify({"success": False, "message": "目标用户不合法"}), 400
        target = None
    else:
        # 所属人只是一个展示名（统计/分账按它分组），没有账号可校验；只挡空值、
        # 超长和控制字符，避免把不可见字符写进 /api/admin/statistics/owners 的分组键。
        if (len(new_owner) > 32 or not new_owner
                or re.search(r"[\x00-\x1f]", new_owner)):
            return jsonify({"success": False, "message": "目标所属人不合法"}), 400

    by = data.get("by")
    by = by.strip()[:32] if isinstance(by, str) else ""
    fixed_at = datetime.now().strftime("%Y-%m-%d %H:%M:%S")

    # 目标用户必须真实存在：把订单转给一个没人能登录的 openid，等于让这单从所有
    # 「我的订单」里消失（旧用户看不到、新用户不存在）—— 这才是这次调整最危险的失败态。
    new_nickname = ""
    if new_openid:
        user_conn = _APP.get_user_db()
        try:
            target = user_conn.execute(
                "SELECT openid, nickname FROM users WHERE openid = ?", (new_openid,)
            ).fetchone()
        finally:
            user_conn.close()
        if not target:
            return jsonify({"success": False, "message": "目标用户不存在"}), 404
        new_nickname = (target["nickname"] or "").strip()

    with _APP.db_lock:
        conn = _APP.get_db_conn()
        try:
            conn.execute("BEGIN IMMEDIATE")
            row = conn.execute(
                "SELECT openid, owner_name FROM orders WHERE id = ?", (s_id,)
            ).fetchone()
            if not row:
                conn.rollback()
                return jsonify({"success": False, "message": "订单不存在"}), 404
            prev_openid = row["openid"] or ""
            prev_owner = row["owner_name"] or ""
            if prev_openid == "local":
                # 本地归属订单没有可转的账号：只允许改展示所属人（owner_name）。
                if not new_owner:
                    conn.rollback()
                    return jsonify({"success": False,
                                    "message": "本地归属订单不支持改云端用户，"
                                               "只能调整所属人"}), 400
                if prev_owner == new_owner:
                    conn.commit()
                    return jsonify({
                        "success": True,
                        "message": "订单已属于该所属人",
                        "order_id": s_id,
                        "owner_name": new_owner,
                        "previous_owner_name": prev_owner,
                        "manual_user_by": by,
                        "manual_user_at": "",
                    })
                conn.execute(
                    "UPDATE orders SET owner_name = ?, manual_user_by = ?, "
                    "manual_user_at = ? WHERE id = ?",
                    (new_owner, by, fixed_at, s_id),
                )
                conn.commit()
                print(f"  [FIX] 订单 #{s_id} 归属人人工调整: {prev_owner} → {new_owner}"
                      f"（by={by or '-'}）")
                return jsonify({
                    "success": True,
                    "message": "订单所属人已调整",
                    "order_id": s_id,
                    "owner_name": new_owner,
                    "previous_owner_name": prev_owner,
                    "manual_user_by": by,
                    "manual_user_at": fixed_at,
                })
            if new_owner:
                conn.rollback()
                return jsonify({"success": False,
                                "message": "云端订单请用 openid 调整所属用户"}), 400
            if prev_openid == new_openid:
                conn.commit()
                return jsonify({
                    "success": True,
                    "message": "订单已属于该用户",
                    "order_id": s_id,
                    "openid": new_openid,
                    "nickname": new_nickname,
                    "previous_openid": prev_openid,
                    "manual_user_by": by,
                    "manual_user_at": "",
                })
            conn.execute(
                "UPDATE orders SET openid = ?, manual_user_by = ?, manual_user_at = ? "
                "WHERE id = ?",
                (new_openid, by, fixed_at, s_id),
            )
            conn.commit()
        except Exception:
            conn.rollback()
            raise
        finally:
            conn.close()

    print(f"  [FIX] 订单 #{s_id} 归属用户人工调整: {prev_openid} → {new_openid}"
          f"（by={by or '-'}）")
    return jsonify({
        "success": True,
        "message": "订单所属用户已调整",
        "order_id": s_id,
        "openid": new_openid,
        "nickname": new_nickname,
        "previous_openid": prev_openid,
        "manual_user_by": by,
        "manual_user_at": fixed_at,
    })


def admin_statistics_revenue():
    """管理员收益统计接口（printer token 鉴权）。
    查询指定日期区间内的所有订单收益，按来源/用户/月份分组。
    参数:
        start_date  - 起始日期 (YYYY-MM-DD)，必填
        end_date    - 结束日期 (YYYY-MM-DD)，必填
        status      - 订单状态筛选，逗号分隔，默认不含 canceled/rejected/abandoned/reserved
        token       - 打印机认证 token
    金额口径: 已入账 = sent 子任务合计；自打订单（is_admin_print=1）不计入收益金额，
              订单/文件/页数等运营量仍计入。
    """
    token = _APP._get_printer_token()
    if not _APP._authenticate_printer(token):
        return jsonify({"success": False, "message": "token 无效"}), 403

    start_date = request.args.get("start_date", "").strip()
    end_date = request.args.get("end_date", "").strip()
    if not start_date or not end_date:
        return jsonify({"success": False, "message": "缺少 start_date 或 end_date 参数"}), 400

    # 状态筛选（排除已取消/已拒绝/已放弃/已预留）
    status_param = request.args.get("status", "").strip()
    if status_param:
        allowed_statuses = [s.strip() for s in status_param.split(",") if s.strip()]
    else:
        # 2026-11：默认口径把 timeout（超时）与 failed 同列 —— 结算里都算"没有成功入账"，
        # 明细行各自带 status_reason 区分原因
        allowed_statuses = ["sent", "printing", "queued", "failed", "timeout", "offline_unknown"]

    conn = _APP.get_db()
    # 构建状态占位符
    status_placeholders = ",".join("?" for _ in allowed_statuses)
    params = [start_date + " 00:00:00", end_date + " 23:59:59"] + allowed_statuses

    # ── 汇总 / 按用户分组在订单明细构建后由 Python 统一聚合 ──
    # 金额口径 = 文件费（按子任务状态归入已入账/应收未收）+ 订单级附加服务费
    # （派送/加急/首页费，按订单有效文件状态归入）。自打订单金额不计。
    revenue_summary = {"total": 0.0,
                       "wechat": 0.0, "app": 0.0, "local": 0.0,
                       "wechat_orders": 0, "app_orders": 0, "local_orders": 0,
                       "wechat_files": 0, "app_files": 0, "local_files": 0,
                       "total_pages": 0,
                       "wechat_pages": 0, "app_pages": 0, "local_pages": 0}
    by_user = []

    # ── 订单明细（时间倒序） ──
    # v25 重构：保留无子任务的订单（如本地放弃单）；补充附加服务/自动打印/预约/地址等字段。
    # 2026-11-19 性能：去掉原来的 `LEFT JOIN order_files of ON … AND of.status IN (…)`
    # + `GROUP BY o.id` —— 这个 JOIN 不筛订单行、也不取子任务列，只是把每个订单按子任务数
    # 物化成多行再 GROUP BY 去重（2936 个子任务 ⇒ 2936 行再收 1500 行）。子任务本来就在
    # 下面单独批量查，等价且更快。
    order_rows = conn.execute(
        f"""SELECT o.id, o.order_number, o.source, o.openid, o.status,
                   o.total_price, o.created_at, o.delivery_enabled,
                   o.delivery_location, o.urgency, o.cover_page,
                   o.owner_name, o.is_admin_print,
                   o.auto_print, o.schedule_mode, o.scheduled_at,
                   o.delivery_percentage, o.urgency_price, o.cover_page_price,
                   o.pickup_address, o.remark, o.print_started_at,
                   o.received_client, o.target_client,
                   o.manual_status_by, o.manual_status_at,
                   o.manual_user_by, o.manual_user_at,
                   o.duplex_stage, o.duplex_note,
                   o.coverage_avg, o.coverage_equiv, o.coverage_pages, o.coverage_source
            FROM orders o
            WHERE o.created_at >= ? AND o.created_at <= ?
              AND o.status IN ({status_placeholders})
            ORDER BY o.created_at DESC""",
        [start_date + " 00:00:00", end_date + " 23:59:59"] + allowed_statuses,
    ).fetchall()

    # 收集所有订单 ID 用于批量查询子文件
    order_ids = [r["id"] for r in order_rows]
    files_by_order = {}
    # 文件级覆盖率（按 file_key 归一，硬规矩 16：本地单 order_files.id 不可靠）
    # ⚠ 必须先于文件循环算好：循环里要用它填 coverage_*（曾把这段放在循环后面，
    #   空订单列表时还会 UnboundLocalError）。
    cov_by_file = {}
    cov_by_order = {}
    if order_ids:
        of_placeholders = ",".join("?" for _ in order_ids)
        cov_rows = conn.execute(
            f"""SELECT order_id, file_key,
                       SUM(pages) AS cov_pages,
                       SUM(pages * avg_cov) AS cov_weighted,
                       SUM(equiv5) AS cov_equiv,
                       SUM(estimated_pages) AS cov_est
                FROM print_runs
                WHERE order_id IN ({of_placeholders})
                GROUP BY order_id, file_key""",
            order_ids,
        ).fetchall()
        for cr in cov_rows:
            cp = int(cr["cov_pages"] or 0)
            est = int(cr["cov_est"] or 0)
            cov_by_file[(cr["order_id"], cr["file_key"])] = {
                "avg": round(float(cr["cov_weighted"] or 0) / cp, 2) if cp else 0.0,
                "equiv": round(float(cr["cov_equiv"] or 0), 2),
                "pages": cp,
                "estimated": est,
            }
            acc = cov_by_order.setdefault(cr["order_id"], {"pages": 0, "estimated": 0})
            acc["pages"] += cp
            acc["estimated"] += est
    if order_ids:
        of_placeholders = ",".join("?" for _ in order_ids)
        of_rows = conn.execute(
            f"""SELECT id, order_id, file_id, file_name, copies, page_count, duplex,
                       page_range, simplex_pages, total_price, status, created_at,
                       image_orientation, is_free, reject_reason
                FROM order_files
                WHERE order_id IN ({of_placeholders})
                ORDER BY order_id, id""",
            order_ids,
        ).fetchall()
        for of_row in of_rows:
            oid = of_row["order_id"]
            if oid not in files_by_order:
                files_by_order[oid] = []
            # 有效口径（v7.2）：页数/张数一律按**页码范围折算**后下发，前端只展示不再自行折算
            # ——页数 = 实际要打的页（折范围）、张数 = 实际出纸张数（单面每页 1 张 / 双面每 2 页 1 张）。
            # 与 calculate_price / _file_range_stats 同源，避免结算页与金额对不上。
            # 🟡2：simplex_pages（封面单独打印的页）必须一起传，否则 `_charge_units` 摊不出来
            # ——31 页里 9 页单面是 20 张，不传就按 ceil(31/2)=16 张少算 4 张。
            # v7.19（L1-3）：这一列此前**没进 SELECT**（_row_simplex_pages 缺列静默返回空串），
            # 于是"封面单独打印"的单按全双面摊纸，账和纸对不上。列已补上，并且单价一律走
            # calculate_price（内部 _charge_units）——不在这里再写一份双面/单面摊纸公式。
            _sim = _APP._row_simplex_pages(of_row)
            _pc = of_row["page_count"] or 0
            _pr = of_row["page_range"] or ""
            _dup_mode = (of_row["duplex"] or "on") == "on"
            _st = _APP._file_range_stats(_pc, of_row["copies"] or 1,
                                    of_row["duplex"] or "on", _pr, _sim)
            _calc_price = _APP.calculate_price(_pc, of_row["duplex"] or "on", _pr, simplex_pages=_sim)
            _dup_units, _single_units = (_APP._charge_units(_pc, _pr, _sim) if _dup_mode
                                         else (0, _st["effective_pages"]))
            files_by_order[oid].append({
                "id": of_row["id"],
                "file_name": of_row["file_name"],
                # v7.21（收支清算点文件名看首页缩略图）：子任务行要带 files.id 与"有没有预览图"，
                # 页面才知道这一行的文件名能不能点。has_preview 只在**有 file_id 且扩展名
                # 可渲染**时才为真 —— 老订单/本地放弃单的 file_id 是空，点开只会 404。
                # 判定与预览端点同一份 _has_preview_for（那边 415 的清单就是这一份）。
                "file_id": of_row["file_id"] or "",
                # 2026-11-19 阶段二：客户端回传过首页缩略图的类型（txt/csv/md）也算有预览，
                # 否则结算页那一行仍点不开 —— 判定与 GET 的 415 闸门同一份语义。
                "has_preview": bool(of_row["file_id"]) and
                               (_APP._has_preview_for(of_row["file_name"] or "") or
                                _APP._preview_tier_exists(of_row["file_id"])),
                "copies": of_row["copies"] or 1,
                "page_count": of_row["page_count"] or 0,
                "duplex": of_row["duplex"] or "on",
                "page_range": of_row["page_range"] or "",
                # v7.19（L1-3）：结算页要用同一份摊纸结果复算算式 —— 直接下发 calculate_price
                # 的单价与 _charge_units 的张数，前端只负责排文案，不再自己再算一遍。
                "simplex_pages": _sim,
                "calc_price": round(_calc_price, 2),
                "calc_dup_sheets": _dup_units,
                "calc_single_sheets": _single_units,
                "image_orientation": of_row["image_orientation"] or "auto",
                "total_price": round(of_row["total_price"] or 0.0, 2),
                "status": of_row["status"],
                "is_free": bool(of_row["is_free"]),
                "created_at": of_row["created_at"],
                "reject_reason": of_row["reject_reason"] or "",
                "effective_pages": _st["effective_pages"],
                "sheets": _st["sheets"],
                "total_pages": _st["total_pages"],
                "total_sheets": _st["total_sheets"],
                # 文件级覆盖率（顺序按文件归一键匹配；没测过 → 0/0，前端显示「—」）
                "coverage_avg": cov_by_file.get(
                    (oid, _APP._coverage_key(of_row["file_name"])), {}).get("avg", 0.0),
                "coverage_equiv": cov_by_file.get(
                    (oid, _APP._coverage_key(of_row["file_name"])), {}).get("equiv", 0.0),
                "coverage_pages": cov_by_file.get(
                    (oid, _APP._coverage_key(of_row["file_name"])), {}).get("pages", 0),
                # 其中未测页（老客户端/兜底打印），前端据此显示「~」与占比
                "coverage_estimated_pages": cov_by_file.get(
                    (oid, _APP._coverage_key(of_row["file_name"])), {}).get("estimated", 0),
            })

    # 全部子任务费用合计（含被排除状态；订单级附加服务费 = 父订单 total_price − 全部子任务费）
    all_file_sum = {}
    if order_ids:
        all_sum_rows = conn.execute(
            f"""SELECT order_id, SUM(total_price) AS file_sum
                FROM order_files
                WHERE order_id IN ({of_placeholders})
                GROUP BY order_id""",
            order_ids,
        ).fetchall()
        all_file_sum = {r["order_id"]: (r["file_sum"] or 0.0) for r in all_sum_rows}

    # 批量查昵称和头像
    all_openids = list(set(r["openid"] for r in order_rows if r["openid"] and r["openid"] != "local"))
    all_profiles = {}
    if all_openids:
        user_conn2 = _APP.get_user_db()
        ap_placeholders = ",".join("?" for _ in all_openids)
        nn_rows = user_conn2.execute(
            f"SELECT openid, nickname, avatar_path FROM users WHERE openid IN ({ap_placeholders})",
            all_openids,
        ).fetchall()
        for nr in nn_rows:
            all_profiles[nr["openid"]] = {
                "nickname": nr["nickname"] or "",
                "avatar_url": _APP.get_avatar_url(nr["openid"], nr["avatar_path"] or ""),
            }
        user_conn2.close()

    orders = []
    for row in order_rows:
        oid = row["id"]
        prof = all_profiles.get(row["openid"], {})
        files = files_by_order.get(oid, [])
        # 状态与移动端完全一致：用子任务实时聚合（orders.status 存储值可能滞后，
        # 如任务推送后回退 queued 未刷新父订单），聚合逻辑与 /api/orders 相同。
        # 2026-11-19 性能：直接喂上面已批量查到的子任务状态，省掉逐单再查一次（N+1）。
        agg_status = _APP.aggregate_status_from_statuses(
            [f["status"] for f in files]) or row["status"]
        # 金额口径：已入账 = sent 子任务合计；应收未收 = 其余未排除状态（排队/打印中/断线未知）合计；
        # 取消/放弃/打回/失败不计（失败单大概率不收费，仍可在明细状态列看到）。
        # 文件级 is_free 免费文件不计入金额但单独计数。
        # v5.1：自打订单（is_admin_print=1）不计入收益金额（明细文件单价仍原样展示）。
        paid_revenue = 0.0
        receivable = 0.0
        free_files = 0
        is_self_print = bool(row["is_admin_print"])
        for f in files:
            if f["is_free"]:
                free_files += 1
            if is_self_print:
                continue
            if f["status"] == "sent":
                paid_revenue += f["total_price"]
            elif f["status"] not in ("canceled", "abandoned", "rejected", "failed", "timeout"):
                receivable += f["total_price"]
        # 订单级附加服务费（派送/加急/首页费）= 父订单 total_price − 全部子任务费。
        # 仅当订单存在「有效文件」（非取消/放弃/打回/失败）时计入，且按有效文件状态整体
        # 归入已入账（全部 sent）/ 应收未收（有未 sent）；自打订单 / 无有效文件（如整单放弃）不计。
        extra_fee = max(0.0, (row["total_price"] or 0.0) - all_file_sum.get(oid, 0.0))
        if extra_fee > 0 and not is_self_print and files:
            active_files = [f for f in files if f["status"] == "sent" or f["status"] not in ("canceled", "abandoned", "rejected", "failed", "timeout")]
            if active_files:
                if all(f["status"] == "sent" for f in active_files):
                    paid_revenue += extra_fee
                else:
                    receivable += extra_fee
        orders.append({
            "order_id": oid,
            "order_number": row["order_number"] or "",
            "source": row["source"] or "wechat",
            "openid": row["openid"] or "",
            "nickname": prof.get("nickname", ""),
            "avatar_url": prof.get("avatar_url", ""),
            "status": agg_status,
            "total_price": round(row["total_price"] or 0.0, 2),
            "created_at": row["created_at"],
            "owner_name": row["owner_name"] or "",
            "is_admin_print": bool(row["is_admin_print"]),
            "delivery_enabled": bool(row["delivery_enabled"]),
            "delivery_location": row["delivery_location"] or "",
            "delivery_percentage": row["delivery_percentage"] or 0,
            "urgency": row["urgency"] or "低",
            "urgency_price": row["urgency_price"] or 0,
            "cover_page": bool(row["cover_page"]),
            "cover_page_price": row["cover_page_price"] or 0,
            "pickup_address": row["pickup_address"] or "",
            "remark": row["remark"] or "",
            "auto_print": bool(row["auto_print"]),
            "schedule_mode": row["schedule_mode"] or "now",
            "scheduled_at": row["scheduled_at"] or "",
            "print_started_at": row["print_started_at"] or "",
            "wait_seconds": _APP.calc_wait_seconds(row["created_at"], row["print_started_at"]),
            # 接单设备展示名（{所有者}的设备（{client_id}））；空值显示 —
            "received_client": row["received_client"] or "",
            "received_label": _APP.device_display_label(row["received_client"] or ""),
            "files_count": len(files),
            # 有效口径（v7.2）：页数 = Σ(折范围后的每份有效页 × 份数)，张数 = Σ(折范围后的张数 × 份数)。
            # 与各文件 total_pages/total_sheets 完全同源，保证「订单行 = 文件行之和」，也与金额口径一致。
            "total_page_count": sum(f["total_pages"] for f in files),
            "total_sheet_count": sum(f["total_sheets"] for f in files),
            # 覆盖率（2026-12-02 墨量计划）：orders 缓存列，明细见 /api/order_file/<id>/coverage。
            # 无数据一律 0/''，前端显示「—」（不能把"没测"显示成"0% 墨量"）。
            "coverage_avg": round(float(row["coverage_avg"] or 0), 2),
            "coverage_equiv": round(float(row["coverage_equiv"] or 0), 2),
            "coverage_pages": int(row["coverage_pages"] or 0),
            "coverage_source": str(row["coverage_source"] or ""),
            "coverage_estimated_pages": int(
                (cov_by_order.get(row["id"]) or {}).get("estimated", 0)),
            "revenue": round(paid_revenue, 2),
            "receivable": round(receivable, 2),
            "free_files": free_files,
            # 2026-11：订单级原因与人工订正留痕 —— 结算明细里"为什么这单没钱/为什么状态被改"
            # 一眼可见（子任务级原因仍逐个在 files[i].reject_reason）。
            "status_reason": next((str(f.get("reject_reason") or "").strip()
                                   for f in files if str(f.get("reject_reason") or "").strip()), ""),
            "manual_status_by": row["manual_status_by"] or "",
            "manual_status_at": row["manual_status_at"] or "",
            # v7.18：订单归属用户的人工调整留痕（用户列 tooltip 显示"谁在何时改的归属"）
            "manual_user_by": row["manual_user_by"] or "",
            "manual_user_at": row["manual_user_at"] or "",
            # v7.28：手动双面中间态（只影响结算页「状态」标签，不改 status 与金额口径）
            "duplex_stage": str(row["duplex_stage"] or ""),
            "duplex_note": str(row["duplex_note"] or ""),
            "files": files,
        })

    # ── 基于订单明细统一聚合：按来源汇总 + 按用户分组 ──
    # 金额 = 已入账 + 应收未收（v5.17 合并口径，含订单级附加服务费）；自打订单金额已在上方剔除。
    for o in orders:
        src = o["source"] if o["source"] in ("wechat", "app", "local") else "wechat"
        rev = o["revenue"] + o["receivable"]
        revenue_summary["total"] += rev
        revenue_summary[src] += rev
        revenue_summary[f"{src}_orders"] += 1
        revenue_summary[f"{src}_files"] += o["files_count"]
        revenue_summary[f"{src}_pages"] += o["total_page_count"]
        revenue_summary["total_pages"] += o["total_page_count"]
    for _k in ("total", "wechat", "app", "local"):
        revenue_summary[_k] = round(revenue_summary[_k], 2)

    by_user_map = {}
    for o in orders:
        if not o["openid"] or o["openid"] == "local":
            continue
        key = o["openid"]
        u = by_user_map.get(key)
        if u is None:
            u = by_user_map[key] = {
                "openid": key,
                "nickname": o["nickname"],
                "avatar_url": o["avatar_url"],
                "revenue": 0.0,
                "order_count": 0,
                "wechat_orders": 0,
                "app_orders": 0,
                "file_count": 0,
                "total_pages": 0,
            }
        u["revenue"] += o["revenue"] + o["receivable"]
        u["order_count"] += 1
        if o["source"] == "wechat":
            u["wechat_orders"] += 1
        elif o["source"] == "app":
            u["app_orders"] += 1
        u["file_count"] += o["files_count"]
        u["total_pages"] += o["total_page_count"]
    by_user = sorted(by_user_map.values(), key=lambda u: u["revenue"], reverse=True)
    for u in by_user:
        u["revenue"] = round(u["revenue"], 2)

    conn.close()

    # 2026-11：订单「用户」列人工调整的候选名单 —— 只列真实用户（排除设备账号 dev_* 与
    # 已移除账号），否则菜单里会出现一堆点不进去的名字。用户表很小，一次带走即可，
    # 不必为此单开一个代理 GET 接口（少一条白名单 = 少一个 fail-open 面）。
    assignable_users = []
    try:
        user_conn = _APP.get_user_db()
        assignable_rows = user_conn.execute(
            """SELECT openid, nickname, role FROM users
               WHERE openid != '' AND openid != 'local'
                 AND substr(openid, 1, 4) != 'dev_'
                 AND (removed_at IS NULL OR removed_at = '')
               ORDER BY nickname COLLATE NOCASE, openid
               LIMIT 500"""
        ).fetchall()
        user_conn.close()
        # 2026-11-10 现场：候选名单里混进了「第一次登录就被自动分配占位昵称、之后从没下过单」
        # 的账号（如 user_s0iaj5b0）—— 结算页的「用户」列本来只该出现能对得上账的人。
        # 判据：占位昵称（user_ + 8 位小写字母数字，见首次登录那段生成规则）**且**名下没有任何
        # 有效订单。两个条件缺一不可：真下过单的占位昵称要保留（不然老订单的归属人消失）。
        _placeholder_nick = re.compile(r"^user_[a-z0-9]{8}$")
        _order_openids: set = set()
        _orders_known = False
        try:
            _main_conn = _APP.get_db()
            _order_rows = _main_conn.execute(
                """SELECT DISTINCT openid FROM orders
                   WHERE openid != '' AND status NOT IN ('canceled', 'abandoned', 'rejected')"""
            ).fetchall()
            _main_conn.close()
            _order_openids = {r["openid"] for r in _order_rows}
            _orders_known = True
        except Exception as e:
            # 查不到订单就**别过滤**：宁可多列一个名字，也不能把真实用户从名单里吞掉。
            print(f"[WARN] 统计用户订单数失败，候选名单不做占位账号过滤：{e}")
            _orders_known = False
        assignable_users = [
            {"openid": r["openid"], "nickname": r["nickname"] or "",
             "role": r["role"] or "guest"}
            for r in assignable_rows
            if not (_orders_known
                    and _placeholder_nick.match(str(r["nickname"] or ""))
                    and r["openid"] not in _order_openids)
        ]
    except Exception:
        assignable_users = []

    return jsonify({
        "success": True,
        "data": {
            "period": {"start": start_date, "end": end_date},
            "revenue_summary": revenue_summary,
            "by_user": by_user,
            "orders": orders,
            "assignable_users": assignable_users,
        },
    })


def admin_statistics_owners():
    """管理员订单归属统计（printer token 鉴权）。
    按订单归属管理员（orders.owner_name）分组，拆分"管理员自己的订单"（is_admin_print=1）
    与"接单打印的顾客订单"（is_admin_print=0），供本地打印工具收支清算页展示每位管理员的
    自打/接单比例与整体明细。
    参数: start_date / end_date / status（同 revenue 接口）
    """
    token = _APP._get_printer_token()
    if not _APP._authenticate_printer(token):
        return jsonify({"success": False, "message": "token 无效"}), 403

    start_date = request.args.get("start_date", "").strip()
    end_date = request.args.get("end_date", "").strip()
    if not start_date or not end_date:
        return jsonify({"success": False, "message": "缺少 start_date 或 end_date 参数"}), 400

    # 状态筛选（排除已取消/已拒绝/已放弃/已预留），口径与 revenue 接口一致
    status_param = request.args.get("status", "").strip()
    if status_param:
        allowed_statuses = [s.strip() for s in status_param.split(",") if s.strip()]
    else:
        # 2026-11：默认口径把 timeout（超时）与 failed 同列 —— 结算里都算"没有成功入账"，
        # 明细行各自带 status_reason 区分原因
        allowed_statuses = ["sent", "printing", "queued", "failed", "timeout", "offline_unknown"]

    conn = _APP.get_db()
    status_placeholders = ",".join("?" for _ in allowed_statuses)
    params = [start_date + " 00:00:00", end_date + " 23:59:59"] + allowed_statuses

    # ── 按归属管理员分组（自打 / 接单两维度） ──
    rows = conn.execute(
        f"""SELECT o.owner_name,
                   COUNT(DISTINCT o.id) AS order_count,
                   COUNT(DISTINCT CASE WHEN o.is_admin_print = 1 THEN o.id END) AS own_orders,
                   COUNT(DISTINCT CASE WHEN o.is_admin_print = 0 THEN o.id END) AS accepted_orders,
                   COUNT(DISTINCT CASE WHEN o.is_admin_print = 1 THEN of.id END) AS own_files,
                   COUNT(DISTINCT CASE WHEN o.is_admin_print = 0 THEN of.id END) AS accepted_files,
                   SUM(CASE WHEN o.is_admin_print = 1 THEN of.page_count * of.copies ELSE 0 END) AS own_pages,
                   SUM(CASE WHEN o.is_admin_print = 0 THEN of.page_count * of.copies ELSE 0 END) AS accepted_pages,
                   SUM(CASE WHEN o.is_admin_print = 1 AND of.status = 'sent' THEN of.total_price ELSE 0 END) AS own_revenue,
                   SUM(CASE WHEN o.is_admin_print = 0 AND of.status = 'sent' THEN of.total_price ELSE 0 END) AS accepted_revenue
            FROM orders o
            INNER JOIN order_files of ON o.id = of.order_id
            WHERE o.created_at >= ? AND o.created_at <= ?
              AND of.status IN ({status_placeholders})
            GROUP BY o.owner_name
            ORDER BY order_count DESC""",
        params,
    ).fetchall()
    conn.close()

    owners = []
    totals = {"order_count": 0,
              "own_orders": 0, "accepted_orders": 0,
              "own_files": 0, "accepted_files": 0,
              "own_pages": 0, "accepted_pages": 0,
              "own_revenue": 0.0, "accepted_revenue": 0.0}
    for row in rows:
        name = (row["owner_name"] or "").strip() or "未归属"
        own = row["own_orders"] or 0
        acc = row["accepted_orders"] or 0
        own_rev = round(row["own_revenue"] or 0.0, 2)
        acc_rev = round(row["accepted_revenue"] or 0.0, 2)
        owners.append({
            "owner_name": name,
            "order_count": row["order_count"] or 0,
            "own_orders": own,
            "accepted_orders": acc,
            "own_ratio": round(own / (own + acc), 4) if (own + acc) else 0,
            "own_files": row["own_files"] or 0,
            "accepted_files": row["accepted_files"] or 0,
            "own_pages": row["own_pages"] or 0,
            "accepted_pages": row["accepted_pages"] or 0,
            "own_revenue": own_rev,
            "accepted_revenue": acc_rev,
        })
        totals["order_count"] += row["order_count"] or 0
        for k in ("own_orders", "accepted_orders", "own_files", "accepted_files",
                  "own_pages", "accepted_pages"):
            totals[k] += row[k] or 0
        totals["own_revenue"] = round(totals["own_revenue"] + own_rev, 2)
        totals["accepted_revenue"] = round(totals["accepted_revenue"] + acc_rev, 2)

    return jsonify({
        "success": True,
        "data": {
            "period": {"start": start_date, "end": end_date},
            "owners": owners,
            "summary": totals,
        },
    })


def admin_statistics_months():
    """按月份统计订单/文件数与收益（printer token 鉴权），供收支清算云端模块自动列出月份。
    收益口径沿用 revenue 接口：of.status='sent' 的 total_price 合计。
    """
    token = _APP._get_printer_token()
    if not _APP._authenticate_printer(token):
        return jsonify({"success": False, "message": "token 无效"}), 403

    conn = _APP.get_db()
    try:
        rows = conn.execute(
            """SELECT strftime('%Y-%m', o.created_at) AS month,
                      COUNT(DISTINCT o.id) AS order_count,
                      COUNT(of.id) AS file_count,
                      SUM(CASE WHEN of.status = 'sent' THEN of.total_price ELSE 0 END) AS revenue
               FROM orders o
               INNER JOIN order_files of ON o.id = of.order_id
               WHERE o.created_at IS NOT NULL
               GROUP BY month
               ORDER BY month"""
        ).fetchall()
    finally:
        conn.close()

    months = []
    for row in rows:
        month = row["month"]
        try:
            y, m = month.split("-")
            label = f"{int(y)}年{int(m)}月"
        except Exception:
            label = month
        months.append({
            "month": month,
            "label": label,
            "orders": row["order_count"] or 0,
            "files": row["file_count"] or 0,
            "revenue": round(row["revenue"] or 0.0, 2),
        })
    return jsonify({"success": True, "data": {"months": months}})


_EXPORT_NAMES = (
    "admin_order_status",
    "admin_order_type",
    "admin_order_user",
    "admin_statistics_months",
    "admin_statistics_owners",
    "admin_statistics_revenue",
    "get_finance_config",
    "save_finance_config",
    "statistics_my",
)


_ROUTES = (
    ('/api/finance/config', 'get_finance_config', ('GET',), ()),
    ('/api/finance/config', 'save_finance_config', ('POST',), ()),
    ('/api/statistics/my', 'statistics_my', ('GET',), ('_APP.login_required',)),
    ('/api/admin/order_status', 'admin_order_status', ('POST',), ("_APP.require_printer_scope('admin')",)),
    ('/api/admin/order_type', 'admin_order_type', ('POST',), ("_APP.require_printer_scope('admin')",)),
    ('/api/admin/order_user', 'admin_order_user', ('POST',), ("_APP.require_printer_scope('admin')",)),
    ('/api/admin/statistics/revenue', 'admin_statistics_revenue', ('GET',), ("_APP.require_printer_scope('admin')",)),
    ('/api/admin/statistics/owners', 'admin_statistics_owners', ('GET',), ("_APP.require_printer_scope('admin')",)),
    ('/api/admin/statistics/months', 'admin_statistics_months', ('GET',), ("_APP.require_printer_scope('admin')",)),
)


def register_finance_blueprint(app_obj, app_module):
    """按原 @app.route / 鉴权 decorator 顺序把路由注册回 Flask app（endpoint 名不变）。"""
    global _APP
    _APP = app_module
    for rule, endpoint, methods, decos in _ROUTES:
        view = globals()[endpoint]
        for deco_src in reversed(decos):
            view = eval(deco_src, {"_APP": _APP})(view)
        globals()[endpoint] = view
        app_obj.add_url_rule(rule, endpoint, view, methods=list(methods))
    return {name: globals()[name] for name in _EXPORT_NAMES}
