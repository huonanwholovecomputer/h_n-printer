# -*- coding: utf-8 -*-
"""派发服务：原子领取、待处理/预约订单扫描、推送与保活、超时与孤儿/滞留恢复（B6 自 app.py 迁出，纯搬运）。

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
    raise RuntimeError("services.dispatch 必须由 app.py 导入（依赖 app 模块动态解析）")

def _station_capability_map():
    """{client_id: 能力 dict}；station_api 未加载或表未建时返回空（不过滤）。"""
    mod = sys.modules.get("station_api")
    if mod is None:
        return {}
    try:
        return mod.station_capability_map()
    except Exception:  # noqa: BLE001 —— 能力读失败不能阻断既有派单
        return {}


def _station_accepting(client_id, caps=None):
    """站点是否仍在接单：未注册客户端 True；已暂停/故障的站点 False。"""
    caps = caps if caps is not None else _APP._station_capability_map()
    info = caps.get(client_id)
    if not info:
        return True
    return not (info.get("paused") or info.get("status") in ("paused", "fault"))


def _station_allows_task(client_id, duplex, caps=None):
    """该客户端是否有能力打这个 duplex 值；未注册客户端一律 True。"""
    caps = caps if caps is not None else _APP._station_capability_map()
    info = caps.get(client_id)
    if not info:
        return True
    if info.get("paused") or info.get("status") in ("paused", "fault"):
        return False
    if info.get("duplex") != "none":
        return True
    return _APP._is_simplex_duplex(duplex)


def _pick_dest_client(duplex, claiming_ids, online, caps=None):
    """未指定目标时挑第一台「接单 + 在线 + 有能力」的设备；都不行返回 None。"""
    caps = caps if caps is not None else _APP._station_capability_map()
    for client_id in claiming_ids:
        if client_id not in online:
            continue
        if not _APP.get_printer_mode(client_id).get("accept_orders", True):
            continue
        if not _APP._station_allows_task(client_id, duplex, caps):
            continue
        return client_id
    return None


def _pick_sched_dest_client(duplex, claiming_ids, online, caps=None):
    """定时单（未指定目标）：只挑「在线 + 接单 + 有能力 + sched_proto≥1」的设备。

    旧客户端绝不接定时单（它不认识 schedule_mode，但会认 auto_print=1 ⇒ 立刻打印）。"""
    caps = caps if caps is not None else _APP._station_capability_map()
    for client_id in claiming_ids:
        if client_id not in online:
            continue
        if not _APP.get_printer_mode(client_id).get("accept_orders", True):
            continue
        if _APP._client_sched_proto(client_id) < 1:
            continue
        if not _APP._station_allows_task(client_id, duplex, caps):
            continue
        return client_id
    return None


def fetch_and_lock_task(client_id):
    """原子化地获取一个 queued 任务并立即锁定为 printing，返回完整任务字典或 None。
    使用全局 db_lock 确保多台打印机并发拉取时不会重复分配同一任务。
    2026-12：多设备接单 —— 只拉取「指定给本设备」的任务（target_client=本机），
    以及「未指定目标」的任务（仅启用接单的设备可拉取，其他设备不参与分配）。
    D1：站点声明 capabilities.duplex=none 时，双面单在这里就不许被它领走。"""
    # 能力/接单判定先做完再进事务：_station_capability_map 会另开一条读连接，
    # 不能放在 BEGIN IMMEDIATE 持锁期间（生产库上等于自己跟自己抢锁）。
    if not _APP.get_printer_mode(client_id).get("accept_orders", True):
        return None
    claiming = 1 if _APP.is_claiming(client_id) else 0
    caps = _APP._station_capability_map()
    if not _APP._station_accepting(client_id, caps):
        return None
    only_simplex = 1 if not _APP._station_allows_task(client_id, "on", caps) else 0
    with _APP.db_lock:
        conn = _APP.get_db_conn()
        try:
            conn.execute("BEGIN IMMEDIATE")
            row = conn.execute(
                """SELECT of.id FROM order_files of
                   JOIN orders o ON of.order_id = o.id
                   WHERE of.status = 'queued'
                     AND (o.target_client = ? OR (COALESCE(o.target_client, '') = '' AND ? = 1))
                     AND (? = 0 OR LOWER(COALESCE(of.duplex, '')) NOT IN
                          ('on', 'true', '1', 'auto', 'manual', 'long-edge', 'short-edge',
                           'long_edge', 'short_edge', 'duplex'))
                   ORDER BY of.created_at ASC LIMIT 1""",
                (client_id, claiming, only_simplex),
            ).fetchone()
            if not row:
                conn.rollback()
                return None
            task_id = row["id"]
            # 锁定任务并记录领取者（locked_at = 锁定时刻，P0-1：孤儿回收/超时判定以它为准，
            # 不再依赖 created_at，避免"任务被反复 push/回退导致 created_at 很旧被误回收"的循环）
            conn.execute(
                "UPDATE order_files SET status = 'printing', operator_client = ?, locked_at = ?, last_operator_client = ? WHERE id = ?",
                (client_id, datetime.now().strftime("%Y-%m-%d %H:%M:%S"), client_id, task_id)
            )
            # 刷新父订单聚合状态
            parent_row = conn.execute(
                "SELECT order_id FROM order_files WHERE id = ?", (task_id,)
            ).fetchone()
            if parent_row:
                _APP.refresh_order_status(conn, parent_row["order_id"])
                # 记录实际接收设备（首次写入，幂等）
                conn.execute(
                    "UPDATE orders SET received_client = COALESCE(NULLIF(received_client, ''), ?) WHERE id = ?",
                    (client_id, parent_row["order_id"]),
                )
            conn.commit()
            # 重新查询完整数据返回（含父订单信息 + 文件 MD5）
            full_task = conn.execute(
                """SELECT of.*, o.order_number, o.delivery_enabled, o.delivery_location,
                          o.urgency, o.cover_page, o.cover_page_price, o.auto_print,
                          o.owner_name, o.is_admin_print, o.openid, o.remark, o.source,
                          f.md5 as source_md5, f.retention_hours as retention_hours
                   FROM order_files of
                   LEFT JOIN orders o ON of.order_id = o.id
                   LEFT JOIN files f ON of.file_id = f.id
                   WHERE of.id = ?""",
                (task_id,),
            ).fetchone()
            return dict(full_task)
        except Exception:
            conn.rollback()
            raise
        finally:
            conn.close()


def fetch_and_lock_scheduled_task(client_id):
    """HTTP 拉取补「预约阶段①」：socket 掉线、只剩 HTTP 时也能预下载定时单文件。

    只在 fetch_and_lock_task 没拿到任务时调用；条件与 process_scheduled_orders 阶段①同源：
    scheduled 子任务 + 已到/未到都行（提前下载）+ 目标是本机或未指定且本机接单 +
    本机 sched_proto≥1 + 站点能力允许。状态置 downloading 并记录 operator_client/locked_at。
    返回与 fetch_and_lock_task 同形的 dict（额外带 schedule_mode/scheduled_at/schedule_frozen）。
    """
    if (not client_id or not _APP.is_claiming(client_id)
            or not _APP.get_printer_mode(client_id).get("accept_orders", True)):
        return None
    if _APP._client_sched_proto(client_id) < 1:
        return None
    caps = _APP._station_capability_map()
    if not _APP._station_accepting(client_id, caps):
        return None
    only_simplex = 1 if not _APP._station_allows_task(client_id, "on", caps) else 0
    with _APP.db_lock:
        conn = _APP.get_db_conn()
        try:
            conn.execute("BEGIN IMMEDIATE")
            row = conn.execute(
                """SELECT of.id FROM order_files of
                   JOIN orders o ON of.order_id = o.id
                   WHERE of.status = 'scheduled'
                     AND o.schedule_mode != 'now'
                     AND o.status != 'canceled'
                     AND (o.target_client = ? OR (COALESCE(o.target_client, '') = '' AND ? = 1))
                     AND (? = 0 OR LOWER(COALESCE(of.duplex, '')) NOT IN
                          ('on', 'true', '1', 'auto', 'manual', 'long-edge', 'short-edge',
                           'long_edge', 'short_edge', 'duplex'))
                   ORDER BY of.created_at ASC LIMIT 1""",
                (client_id, 1 if _APP.is_claiming(client_id) else 0, only_simplex),
            ).fetchone()
            if not row:
                conn.rollback()
                return None
            task_id = row["id"]
            now_str = datetime.now().strftime("%Y-%m-%d %H:%M:%S")
            cur = conn.execute(
                "UPDATE order_files SET status = 'downloading', operator_client = ?, locked_at = ?, last_operator_client = ? WHERE id = ? AND status = 'scheduled'",
                (client_id, now_str, client_id, task_id),
            )
            if cur.rowcount == 0:
                conn.rollback()
                return None
            parent_row = conn.execute(
                "SELECT order_id FROM order_files WHERE id = ?", (task_id,)
            ).fetchone()
            if parent_row:
                _APP.refresh_order_status(conn, parent_row["order_id"])
                conn.execute(
                    "UPDATE orders SET received_client = COALESCE(NULLIF(received_client, ''), ?)"
                    " WHERE id = ?",
                    (client_id, parent_row["order_id"]),
                )
            conn.commit()
            full_task = conn.execute(
                """SELECT of.*, o.order_number, o.delivery_enabled, o.delivery_location,
                          o.urgency, o.cover_page, o.cover_page_price, o.auto_print,
                          o.owner_name, o.is_admin_print, o.openid, o.remark, o.source,
                          o.schedule_mode, o.scheduled_at, o.schedule_frozen,
                          f.md5 as source_md5, f.retention_hours as retention_hours
                   FROM order_files of
                   LEFT JOIN orders o ON of.order_id = o.id
                   LEFT JOIN files f ON of.file_id = f.id
                   WHERE of.id = ?""",
                (task_id,),
            ).fetchone()
            return dict(full_task)
        except Exception:
            conn.rollback()
            raise
        finally:
            conn.close()


class _WaitThrottle:
    """把 `[WAIT]` 从「每轮每个子任务一行」收敛成「首次 + 每 10 分钟」，并在等太久时升级。

    现场（2026-11-24 日志体检 P1-3）：25 个子任务被绑在旧 client_id
    `R7000-AHP10-168dbdc3d1` 上，扫描器把它们轮询了 **10,234 次**；
    `扫描到 10 个排队子任务` 出现 857 次 —— 积压长期存在，而日志除了刷屏没告诉人任何东西
    （哪个单、等了多久、目标设备是谁，一个都没有）。

    只做记账与措辞，**不碰排队语义**：不判失败、不改状态、不自动改派
    （人工订正只允许终态的硬规矩照旧）。
    """

    REPEAT_EVERY_S = 600.0      # 同一个子任务最多每 10 分钟再念一次
    ESCALATE_AFTER_S = 1800.0   # 等超过 30 分钟 ⇒ 升级一条，点名订单号与目标设备

    def __init__(self, now_fn=None):
        self._now = now_fn or time.time
        self._state: dict[int, dict] = {}
        self._lock = threading.Lock()

    def note(self, of_id: int, ident: str, reason: str, extra: str = "") -> str | None:
        """返回这一轮要打印的行；None = 这一轮不吭声。"""
        now = self._now()
        with self._lock:
            st = self._state.get(of_id)
            if st is None:
                self._state[of_id] = {"first": now, "last": now, "n": 1,
                                      "esc": False, "ident": ident}
                return f"  [WAIT] 子任务 #{of_id}: {reason}，保持排队{extra}"
            st["n"] += 1
            st["ident"] = ident
            waited = now - st["first"]
            if not st["esc"] and waited >= self.ESCALATE_AFTER_S:
                st["esc"] = True
                st["last"] = now
                return (f"  [WAIT] 子任务 #{of_id}: 已排队 {waited / 60:.0f} 分钟仍未派出"
                        f"（目标设备 {ident or '-'}，累计 {st['n']} 次扫描）"
                        f" —— 目标设备身份可能已更换，请人工改派或作废{extra}")
            if now - st["last"] >= self.REPEAT_EVERY_S:
                st["last"] = now
                return (f"  [WAIT] 子任务 #{of_id}: {reason}"
                        f"（已等 {waited / 60:.0f} 分钟，累计 {st['n']} 次扫描）{extra}")
            return None

    def forget_absent(self, seen: set) -> int:
        """本轮没再出现的子任务（已派出 / 已取消）从状态里剔除，防止状态无限增长。"""
        with self._lock:
            gone = [k for k in self._state if k not in seen]
            for k in gone:
                self._state.pop(k, None)
            return len(gone)


def process_pending_orders():
    """扫描排队中的子任务（order_files）：当目标打印机客户端上线时，推送排队任务。
    2026-12：多设备接单 —— 订单指定了目标设备（target_client）则只发往该设备，
    未指定则发往任一在线接单设备；目标设备离线 → 保持排队等其上线。"""
    conn = _APP.get_db()
    rows = conn.execute(
        """
        SELECT of.id AS of_id, of.order_id, of.file_id, of.file_name,
               of.copies, of.page_range, of.duplex, of.image_orientation,
               of.simplex_pages, of.blank_tail_exclude, of.md_engine,
               o.auto_print, o.target_client, o.order_number
        FROM order_files of
        JOIN orders o ON of.order_id = o.id
        WHERE of.status = 'queued'
        ORDER BY of.created_at ASC
        """
    ).fetchall()
    conn.close()

    if not rows:
        return

    now_str = datetime.now().strftime("%Y-%m-%d %H:%M:%S")
    online = set(_APP.get_active_clients())
    claiming_ids = _APP.get_claiming_device_ids()
    caps_map = _APP._station_capability_map()
    print(f"\n[{now_str}] 扫描到 {len(rows)} 个排队子任务, {len(online)} 个活跃客户端, "
          f"{len(claiming_ids)} 台可接单设备")

    if not claiming_ids:
        print("  无启用接单的打印机，订单保持排队（等待接单设备上线）")
        return

    seen_ids: set = set()
    for row in rows:
        of_id = row["of_id"]
        seen_ids.add(of_id)
        order_id = row["order_id"]
        file_id = row["file_id"]
        file_name = row["file_name"]
        copies = row["copies"]
        page_range = row["page_range"] or ""
        duplex = row["duplex"]
        target_client = row["target_client"] or ""
        # 订单号只用于把 [WAIT] 与结算页那笔单对上（同一子任务被轮询上千次时，
        # 光有 of_id 在现场查不到是哪一单）
        try:
            _order_no = row["order_number"] or ""
        except (IndexError, KeyError):
            _order_no = ""

        # 确定目标设备：指定设备 → 仅该设备（须在接单集合且在线 + 有能力）；未指定 →
        # 任一在线接单且有能力的设备。站点能力只约束「已注册且声明 duplex=none」的站。
        if target_client:
            if target_client not in claiming_ids or target_client not in online:
                _line = _APP._wait_throttle.note(
                    of_id, target_client,
                    f"目标设备 {target_client} 未在线/未接单",
                    extra=(f"（订单 {_order_no}）" if _order_no else ""))
                if _line:
                    print(_line)
                continue
            if not _APP.get_printer_mode(target_client).get("accept_orders", True):
                _mode = _APP.get_printer_mode(target_client)
                _when = _mode.get("pause_until") or ""
                _why = _mode.get("pause_reason") or "暂停接单"
                _line = _APP._wait_throttle.note(
                    of_id, target_client,
                    f"目标设备 {target_client} 处于暂停接单（{_why}"
                    f"{'，预计 ' + _when + ' 恢复' if _when else ''}）",
                    extra=(f"（订单 {_order_no}）" if _order_no else ""))
                if _line:
                    print(_line)
                continue
            if not _APP._station_allows_task(target_client, duplex, caps_map):
                _line = _APP._wait_throttle.note(
                    of_id, target_client,
                    f"目标设备 {target_client} 不具备该打印能力（双面单/单面站）",
                    extra=(f"（订单 {_order_no}）" if _order_no else ""))
                if _line:
                    print(_line)
                continue
            dest_client = target_client
        else:
            dest_client = _APP._pick_dest_client(duplex, claiming_ids, online, caps_map)
            if not dest_client:
                _line = _APP._wait_throttle.note(
                    of_id, "", "无在线且有能力的接单设备",
                    extra=(f"（订单 {_order_no}）" if _order_no else ""))
                if _line:
                    print(_line)
                continue

        # 查找文件路径
        file_path = None
        if file_id:
            conn = _APP.get_db()
            frow = conn.execute("SELECT path, original_name FROM files WHERE id = ?", (file_id,)).fetchone()
            conn.close()
            if frow and os.path.exists(frow["path"]):
                file_path = frow["path"]
                # 文件名以 order_files.file_name（顾客看到的原始名）为准；files.original_name
                # 是**上传时的临时名**（小程序 tmp_xxx.pdf），只在订单元数据为空时兜底。
                # 2026-10-25 现场 HN20261025-0005：同一订单两个文件，走 HTTP 拉单的那个显示
                # 「示波器的使用.pdf」，走本推送的这个显示「tmp_3de4….pdf」—— 两条通道口径
                # 不一致，操作员在标签页里看到的就是一串乱码名。
                if not (file_name or "").strip():
                    file_name = frow["original_name"]

        if not file_path:
            print(f"  [FAIL] 子任务 #{of_id}: 文件不存在")
            conn = _APP.get_db()
            # 2026-11：失败必须带原因（用户/结算页要看得出"为什么没打"），
            # 这条不是超时（文件真的没了），所以保持 failed 而不是 timeout。
            _APP._retry_on_lock(
                conn.execute,
                "UPDATE order_files SET status = 'failed', reject_reason = ?"
                " WHERE id = ? AND status = 'queued'",
                ("订单文件已失效（服务器上找不到该文件），无法打印，请联系客服重传", of_id),
            )
            _APP.refresh_order_status(conn, order_id)
            _APP._retry_on_lock(conn.commit)
            conn.close()
            continue

        pushed = _APP.push_print_task_to_client(of_id, file_id, file_name, copies, duplex,
                                           page_range, dest_client,
                                           auto_print=bool(row["auto_print"]),
                                           image_orientation=row["image_orientation"] or "auto",
                                           simplex_pages=_APP._row_simplex_pages(row),
                                           blank_tail_exclude=_APP._row_blank_tail_exclude(row),
                                           md_engine=row["md_engine"] or "")
        if pushed:
            continue

        # 推送失败：保持 queued，等待下次扫描
        print(f"  [WAIT] 子任务 #{of_id}: 推送失败，保持排队")

    # 本轮已经不在 queued 里的子任务（派出 / 取消）从节流状态剔除，防状态无限增长
    _APP._wait_throttle.forget_absent(seen_ids)


def _start_print_state_path():
    """兜底重发计数落盘位置（与 orders.db 同目录，独立小 JSON）。"""
    return os.path.join(os.path.dirname(_APP.DATABASE) or ".", "start_print_attempts.json")


def _load_start_print_attempts():
    """启动时读回上次的兜底重发计数（🟡3）。

    为什么要落盘：这份计数原来只在进程内存里 —— 后端一重启，「已经重发 16 次、
    决定停发」这件事就忘了，对同一张永远不接单的预约单重新再刷 16 轮（每轮都有
    一条日志、一条 socket）。落盘之后重启不会重置上限，也不会把"已停发"丢掉。
    """
    try:
        with open(_APP._start_print_state_path(), "r", encoding="utf-8") as f:
            data = json.load(f)
        if not isinstance(data, dict):
            return 0
        with _APP._start_print_lock:
            for k, v in data.items():
                try:
                    _of_id = int(k)
                    _n = int((v or {}).get("n") or 0)
                    _last = float((v or {}).get("last") or 0.0)
                    _stopped = bool((v or {}).get("stopped"))
                except (TypeError, ValueError):
                    continue
                if _n <= 0 and not _stopped:
                    continue
                _APP._start_print_attempts[_of_id] = {"n": _n, "last": _last,
                                                 "stopped": _stopped}
        return len(_APP._start_print_attempts)
    except FileNotFoundError:
        return 0
    except Exception as e:      # 坏文件/没权限都不能挡住调度器起来
        print(f"  [SCHEDULER] 兜底重发计数读取失败（当作从零开始）: {e}")
        return 0


def _save_start_print_attempts():
    """把兜底重发计数写盘（原子替换；调用方已持锁或接受轻微竞态）。"""
    try:
        with _APP._start_print_lock:
            data = {str(k): {"n": int(v.get("n") or 0),
                             "last": float(v.get("last") or 0.0),
                             "stopped": bool(v.get("stopped"))}
                    for k, v in _APP._start_print_attempts.items()}
        path = _APP._start_print_state_path()
        tmp = path + ".tmp"
        with open(tmp, "w", encoding="utf-8") as f:
            json.dump(data, f, ensure_ascii=False)
            f.flush()
            os.fsync(f.fileno())
        os.replace(tmp, path)
    except Exception as e:
        print(f"  [SCHEDULER] 兜底重发计数写盘失败（不影响本轮发送）: {e}")


def _start_print_push_due(of_id, now_ts):
    """这次扫描要不要给该子任务发 start_print。返回 (是否发, 是否刚停发)。

    🟡3：判定"该发"之后**先不计数** —— 上层真正 emit 成功才调
    `_mark_start_print_sent()`。以前 `st["n"] += 1` 写在返回之前，发送失败
    （设备刚掉、socket 层抛错）也算一次，16 次上限被白白烧掉。
    """
    with _APP._start_print_lock:
        st = _APP._start_print_attempts.setdefault(
            int(of_id), {"n": 0, "last": 0.0, "stopped": False})
        if st["stopped"]:
            return False, False
        if st["n"] >= _APP._START_PRINT_MAX:
            st["stopped"] = True
            return False, True
        gap = 30 if st["n"] < _APP._START_PRINT_FAST_LIMIT else _APP._START_PRINT_SLOW_GAP
        if st["last"] and (now_ts - st["last"]) < gap - 1:   # -1 容忍扫描抖动
            return False, False
        return True, False


def _mark_start_print_sent(of_id, now_ts):
    """真正发出去了才计数（见 `_start_print_push_due` 的说明）。"""
    with _APP._start_print_lock:
        st = _APP._start_print_attempts.setdefault(
            int(of_id), {"n": 0, "last": 0.0, "stopped": False})
        st["n"] += 1
        st["last"] = now_ts
    _APP._save_start_print_attempts()


def _forget_start_print_attempts(keep_ids):
    """子任务离开 waiting（打出来了 / 作废 / 取消）⇒ 丢掉它的节流计数，别让内存无限涨。"""
    changed = False
    with _APP._start_print_lock:
        for k in list(_APP._start_print_attempts):
            if k not in keep_ids:
                _APP._start_print_attempts.pop(k, None)
                changed = True
    if changed:
        _APP._save_start_print_attempts()


def process_scheduled_orders():
    """预约订单扫描（每 30s）：
    - scheduled 子任务（阶段①文件尚未下发，如提交时打印机离线）→ 有在线客户端时下发文件（downloading）
    - waiting 子任务且 scheduled_at 已到、未冻结 → 向拥有该文件的客户端发 start_print 兜底
      （本地通常已按 scheduled_ts 自触发，此信号为幂等冗余，用于恢复/兜底）
    """
    conn = _APP.get_db()
    rows = conn.execute(
        """
        SELECT of.id AS of_id, of.order_id, of.file_id, of.file_name,
               of.copies, of.page_range, of.duplex, of.status AS of_status,
               of.operator_client, of.image_orientation,
               of.simplex_pages, of.blank_tail_exclude, of.md_engine,
               o.auto_print, o.schedule_mode, o.scheduled_at, o.schedule_frozen,
               o.target_client
        FROM order_files of
        JOIN orders o ON of.order_id = o.id
        WHERE of.status IN ('scheduled', 'waiting')
          AND o.schedule_mode != 'now'
          AND o.status != 'canceled'   -- 已取消订单的子任务不再下发/兜底（P2-9）
        ORDER BY of.created_at ASC
        """
    ).fetchall()
    conn.close()
    if not rows:
        # 没有待下发/待兜底的子任务 ⇒ 节流计数全部作废（否则「单子已打完」之后这份 dict 会一直挂着）
        _APP._forget_start_print_attempts(set())
        return

    active_printer = _APP.get_active_printer_client()  # 兜底：未指定目标时任一在线接单设备
    online = set(_APP.get_active_clients())
    caps_map = _APP._station_capability_map()
    now = datetime.now()
    seen_waiting = set()   # 本轮仍是 waiting 的子任务（离开 waiting 的清掉节流计数）

    for row in rows:
        order_id = row["order_id"]
        row_duplex = row["duplex"] or "on"

        # 确定下发目标设备：指定目标 → 该设备（须在线 + 有能力）；未指定 → 任一在线接单
        # 且有能力的设备（D1：duplex=none 的站点不下发双面预约单）。
        dest_client = row["target_client"] or ""
        if dest_client:
            if dest_client not in online:
                continue
            if not _APP.get_printer_mode(dest_client).get("accept_orders", True):
                _mode = _APP.get_printer_mode(dest_client)
                _line = _APP._wait_throttle.note(
                    row["of_id"], dest_client,
                    f"目标设备 {dest_client} 处于暂停接单"
                    f"（{_mode.get('pause_reason') or '暂停中'}"
                    f"{'，预计 ' + _mode.get('pause_until') + ' 恢复' if _mode.get('pause_until') else ''}）")
                if _line:
                    print(_line)
                continue
            # 定时能力闸门（2026-12-07）：旧客户端不认识 schedule_mode，但会认
            # auto_print=1 ⇒ 立刻打印。当前连接 sched_proto<1 一律不推/不发 start_print，
            # 保持 scheduled/downloading，等它升级或换设备（目标设备是硬选择，不改派）。
            if _APP._client_sched_proto(dest_client) < 1:
                _line = _APP._wait_throttle.note(
                    row["of_id"], dest_client, "目标设备不支持定时打印（sched_proto<1）")
                if _line:
                    print(_line)
                continue
            if not _APP._station_allows_task(dest_client, row_duplex, caps_map):
                continue
        else:
            dest_client = _APP._pick_sched_dest_client(
                row_duplex, _APP.get_claiming_device_ids(), online, caps_map)
            if not dest_client:
                continue

        if row["of_status"] == "scheduled":
            # 阶段①：文件下发（下发到目标设备/任一在线接单设备；无可用设备则保持 scheduled 等待）
            if not dest_client:
                continue
            file_id = row["file_id"]
            if not file_id:
                continue
            conn = _APP.get_db()
            frow = conn.execute("SELECT path FROM files WHERE id = ?", (file_id,)).fetchone()
            conn.close()
            if not frow or not os.path.exists(frow["path"]):
                # 文件已被清理 → 标记失败（2026-11：必须写原因，否则用户只看到"失败"）
                conn = _APP.get_db()
                _APP._retry_on_lock(
                    conn.execute,
                    "UPDATE order_files SET status = 'failed', reject_reason = ?"
                    " WHERE id = ? AND status = 'scheduled'",
                    ("预约订单的文件已被清理，无法打印，请联系客服重传", row["of_id"]),
                )
                _APP.refresh_order_status(conn, order_id)
                _APP._retry_on_lock(conn.commit)
                conn.close()
                continue
            _APP.push_print_task_to_client(row["of_id"], file_id, row["file_name"],
                                      row["copies"], row["duplex"] or "on",
                                      row["page_range"] or "", dest_client,
                                      auto_print=True,
                                      scheduled_download=True,
                                      schedule_mode=row["schedule_mode"],
                                      scheduled_at=row["scheduled_at"] or "",
                                      schedule_frozen=row["schedule_frozen"],
                                      image_orientation=row["image_orientation"] or "auto",
                                      simplex_pages=_APP._row_simplex_pages(row),
                                      blank_tail_exclude=_APP._row_blank_tail_exclude(row),
                                      md_engine=row["md_engine"] or "")

        elif row["of_status"] == "waiting":
            # 阶段②兜底：到点且未冻结 → 发 start_print（本地通常已自触发，幂等）
            seen_waiting.add(int(row["of_id"]))
            if row["schedule_frozen"]:
                continue
            sat = row["scheduled_at"] or ""
            if not sat:
                continue
            try:
                target = datetime.strptime(sat, "%Y-%m-%d %H:%M:%S")
            except ValueError:
                continue
            if target > now:
                continue
            client_id = row["operator_client"] or active_printer
            if not client_id:
                continue
            if not _APP.get_printer_mode(client_id).get("accept_orders", True):
                _mode = _APP.get_printer_mode(client_id)
                _line = _APP._wait_throttle.note(
                    row["of_id"], client_id,
                    f"预约单到点但目标设备 {client_id} 暂停接单"
                    f"（{_mode.get('pause_reason') or '暂停中'}"
                    f"{'，预计 ' + _mode.get('pause_until') + ' 恢复' if _mode.get('pause_until') else ''}），保持 waiting")
                if _line:
                    print(_line)
                continue
            with _APP.printer_clients_lock:
                info = _APP.printer_clients.get(client_id)
                sid = info["sid"] if info else None
            if not sid:
                continue
            # 兜底重发要节流（见 _start_print_push_due 顶部现场记录）：设备端可能已经挂起等人工
            # 翻纸并结束了状态机，此时每 30 秒重发只会让「指令无效」看起来像故障、日志无限刷。
            _due, _just_stopped = _APP._start_print_push_due(row["of_id"], time.time())
            if not _due:
                if _just_stopped:
                    print(f"  [SKIP] 预约单 #{row['of_id']}: start_print 兜底已重发 "
                          f"{_APP._START_PRINT_MAX} 次仍无动静，停止重发"
                          f"（子任务保持 waiting：人工点「开始打印」照常可打、打完照常回报成功）")
                continue
            try:
                _APP.socketio.emit("start_print", {
                    "order_id": order_id,
                    "task_ids": [row["of_id"]],
                    "scheduled_at": sat,
                    "scheduled_ts": _APP._iso_to_ts(sat),
                    "server_ts": int(time.time()),
                }, to=sid)
                # 🟡3：真的发出去了才记一次（发射抛异常不烧额度）
                _APP._mark_start_print_sent(row["of_id"], time.time())
            except Exception as e:
                print(f"  [FAIL] 预约单 #{row['of_id']} start_print 兜底推送失败: {e}")

    _APP._forget_start_print_attempts(seen_waiting)


def push_print_task_to_client(sub_task_id, file_id, file_name, copies, duplex, page_range, client_id,
                              auto_print=False, scheduled_download=False,
                              schedule_mode="now", scheduled_at="", schedule_frozen=0,
                              image_orientation="auto", simplex_pages="", blank_tail_exclude=0,
                              md_engine=""):
    """通过 SocketIO 推送子任务 (order_files) 到指定打印机客户端。
    sub_task_id = order_files.id。

    - 普通推送：子任务 queued → printing（登记 pushed_tasks，3 分钟超时兜底）。
    - scheduled_download=True（预约单阶段①）：子任务 scheduled → downloading，仅下发文件
      提前下载（把 scheduled_at 一并带给本地，本地到点自触发打印），不登记 pushed_tasks，
      避免"提前下发文件"被 3 分钟打印超时误杀。

    关键顺序：先在数据库中把子任务标记状态（并登记 pushed_tasks），再通过 SocketIO emit。
    这样即使 emit 之后客户端来不及回报，数据库状态也是一致的；若数据库写失败（锁等），
    任务保持原状态不会被推送，避免"客户端已处理但数据库仍旧状态"的幽灵任务。"""
    if not file_id:
        return False
    # 2026-12：暂停接单/仅转换模式的设备收不到任何打印任务推送（订单留在后端 queued）。
    if not _APP.get_printer_mode(client_id).get("accept_orders", True):
        _m = _APP.get_printer_mode(client_id)
        if _m.get("pause_until") or _m.get("pause_reason"):
            print(f"  [WAIT] 子任务 #{sub_task_id}: 目标设备 {client_id} 暂停接单"
                  f"（{_m.get('pause_reason') or '暂停中'}），保持排队")
        return False
    # D1 双保险的最后一道：即使调用方漏了目标过滤，也不把站点打不了的单推给它。
    # 只读能力表、不改任务状态（任务保持 queued，等下一台有能力的设备）。
    if not _APP._station_allows_task(client_id, duplex):
        print(f"  [WAIT] 子任务 #{sub_task_id}: 目标设备 {client_id} 不具备该打印能力"
              f"（duplex={duplex!r}），不推送")
        return False

    # 1. 原子锁定任务（db_lock 内使用独立连接，防止与 pull 接口并发重复推送）
    order_id = None
    with _APP.db_lock:
        conn = _APP.get_db_conn()
        try:
            now_str = datetime.now().strftime("%Y-%m-%d %H:%M:%S")
            if scheduled_download:
                cur = conn.execute(
                    "UPDATE order_files SET status = 'downloading', operator_client = ?, locked_at = ?, last_operator_client = ? WHERE id = ? AND status = 'scheduled'",
                    (client_id, now_str, client_id, sub_task_id),
                )
            else:
                cur = conn.execute(
                    "UPDATE order_files SET status = 'printing', operator_client = ?, locked_at = ?, last_operator_client = ? WHERE id = ? AND status = 'queued'",
                    (client_id, now_str, client_id, sub_task_id),
                )
            # cur.rowcount == 0 表示该任务已不是 queued（正被其他流程处理或已结束）→ 跳过
            if cur.rowcount == 0:
                print(f"  [SKIP] 子任务 #{sub_task_id}: 非 queued 状态，跳过推送")
                return False
            order_row = conn.execute(
                "SELECT order_id FROM order_files WHERE id = ?", (sub_task_id,)
            ).fetchone()
            if order_row:
                order_id = order_row["order_id"]
                _APP.refresh_order_status(conn, order_id)
                # 记录实际接收设备（首次写入，幂等）
                conn.execute(
                    "UPDATE orders SET received_client = COALESCE(NULLIF(received_client, ''), ?) WHERE id = ?",
                    (client_id, order_id),
                )
            conn.commit()
        except Exception:
            conn.rollback()
            raise
        finally:
            conn.close()

    # 2. 登记推送等待反馈（必须在 emit 之前登记，避免回调先到导致漏清理）
    #    预约阶段①只下发文件不等待打印反馈，不登记（否则 3 分钟未打印会被超时误杀）
    if not scheduled_download:
        with _APP.pushed_tasks_lock:
            _APP.pushed_tasks[sub_task_id] = {   # key = order_files.id
                "pushed_at": datetime.now(),
                "client_id": client_id,
            }

    # 3. 取出客户端 sid 并 emit
    with _APP.printer_clients_lock:
        client_info = _APP.printer_clients.get(client_id)
        sid = client_info["sid"] if client_info else None

    # S1-06：把 openid + task_id 绑进下载 URL（泄露也只能下这一单的这一个文件）
    _bind_openid = ""
    if order_id:
        _c = _APP.get_db()
        try:
            _r = _c.execute("SELECT openid FROM orders WHERE id = ?", (order_id,)).fetchone()
            _bind_openid = (_r["openid"] or "") if _r else ""
        finally:
            _c.close()
    download_url = _APP.make_download_url(file_id, openid=_bind_openid, task_id=sub_task_id)

    # 查询订单号
    order_number = ""
    if order_id:
        conn = _APP.get_db()
        row = conn.execute(
            "SELECT order_number FROM orders WHERE id = ?", (order_id,)
        ).fetchone()
        conn.close()
        if row:
            order_number = row["order_number"] or ""

    task_msg = {
        "type": "print_task",
        "task_id": sub_task_id,          # 语义切换为 order_files.id
        # 服务器校时（2026-12-07）：接收端用它修正本机时钟偏差再算预约到点/倒计时；
        # 旧客户端忽略未知字段，行为与改动前一致。
        "server_ts": int(time.time()),
        "order_id": order_id,
        "order_number": order_number,
        "file_url": download_url,
        "file_name": file_name,          # 原始文件名（含扩展名）
        # 2026-11-19 阶段二：本地工具回传首页缩略图要用它（旧客户端忽略未知字段即可）
        "file_id": file_id,
        "source_md5": "",               # 由后续代码填充
        "auto_print": auto_print,       # 无障碍打印：本地工具收到后自动建标签页并开始打印
        # 预约打印（无障碍打印的预约形式）：阶段①先下发文件，本地到 scheduled_ts 再开始打印
        "schedule_mode": schedule_mode,          # now | at | countdown
        "scheduled_at": scheduled_at,            # 绝对时间 "%Y-%m-%d %H:%M:%S"
        "scheduled_ts": _APP._iso_to_ts(scheduled_at) if scheduled_at else 0,  # epoch 秒
        "schedule_frozen": int(schedule_frozen or 0),
        "options": {
            "copies": copies,
            "duplex": duplex or "on",
            "page_range": page_range or "",
            "image_orientation": image_orientation or "auto",
            # 2026-11-02：「封面单独打印」所列页 / 「排除末尾空白页」开关 —— 设备端据此
            # 分两趟摊纸（单面页各占一张）并在真排除掉空白页后回报 page_range_truncated。
            "simplex_pages": simplex_pages or "",
            "blank_tail_exclude": int(blank_tail_exclude or 0),
            # 2026-12：Markdown 转换引擎（空串 = 跟随本机默认 / auto）
            "md_engine": _APP.normalize_md_engine(md_engine),
        },
    }

    # 查询父订单的附加服务配置，传递给本地工具
    if order_id:
        conn2 = _APP.get_db()
        o_row = conn2.execute(
            "SELECT delivery_enabled, delivery_location, urgency, cover_page, cover_page_price, owner_name, is_admin_print, openid, remark, source FROM orders WHERE id = ?",
            (order_id,),
        ).fetchone()
        conn2.close()
        if o_row:
            task_msg["delivery_enabled"] = bool(o_row["delivery_enabled"])
            task_msg["delivery_location"] = o_row["delivery_location"] or ""
            task_msg["urgency"] = o_row["urgency"] or "低"
            task_msg["cover_page"] = bool(o_row["cover_page"])
            task_msg["cover_page_price"] = float(o_row["cover_page_price"] or 0.10)
            # 订单备注（本地工具展示）
            task_msg["remark"] = o_row["remark"] or ""
            # v24.1：订单归属标记随任务下发，本地工具据此预勾选"管理员自行打印"
            task_msg["owner_name"] = o_row["owner_name"] or ""
            task_msg["is_admin_print"] = bool(o_row["is_admin_print"])
            # 2026-10-26（隐式规则）：内容归属看**上传者**（is_admin_print 是可变的业务列：
            # 人工类型订正 / 机位勾选 / print_success 都会改写它，光看它会把顾客内容送进 COM）。
            task_msg["uploader_is_admin"] = _APP._file_uploader_is_admin(file_id)
            # 2026-12：顾客订单的标签页归属 = 下单用户绑定的成员名（收支清算成员绑定）。
            # 管理员自行打印订单沿用 orders.owner_name（提交者昵称/前端指定）。
            task_msg["bound_owner_name"] = _APP._get_bound_owner_name(o_row["openid"] or "")
            # 订单来源（wechat/app/local），本地工具云端任务列表展示
            task_msg["source"] = o_row["source"] or "wechat"

    # 查询文件 MD5（供本地工具 PDF 缓存命中，避免重复下载，P1-7）
    if file_id:
        conn = _APP.get_db()
        row = conn.execute(
            "SELECT md5, path, retention_hours FROM files WHERE id = ?", (file_id,)
        ).fetchone()
        conn.close()
        # S1-03：把该文件的保留模式一并下发（-1 立即删除 / 0 服务器管理 / 正数旧客户端）
        if row is not None:
            try:
                task_msg["retention_hours"] = int(row["retention_hours"] or 0)
            except (KeyError, TypeError, ValueError):
                task_msg["retention_hours"] = 0
        if row and row["md5"]:
            task_msg["source_md5"] = row["md5"]
        elif row and row["path"]:
            # 兜底：老记录 md5 列为空 → 从 MD5 索引按路径反查（load_md5_index 自带锁）
            rel = os.path.relpath(row["path"], _APP.UPLOAD_DIR)
            md5_index = _APP.load_md5_index()
            for k, v in md5_index.items():
                p = v if isinstance(v, str) else (v or {}).get("path", "")
                if p == rel:
                    task_msg["source_md5"] = k
                    break

    if not sid:
        # 客户端刚断开：预约单回退 scheduled，普通单回退 queued，等下次扫描重试
        with _APP.db_lock:
            conn = _APP.get_db_conn()
            try:
                if scheduled_download:
                    conn.execute(
                        "UPDATE order_files SET status = 'scheduled', locked_at = '' WHERE id = ? AND status = 'downloading'",
                        (sub_task_id,),
                    )
                else:
                    conn.execute(
                        "UPDATE order_files SET status = 'queued', locked_at = '' WHERE id = ? AND status = 'printing'",
                        (sub_task_id,),
                    )
                if order_id:
                    _APP.refresh_order_status(conn, order_id)
                conn.commit()
            except Exception:
                conn.rollback()
                raise
            finally:
                conn.close()
        if not scheduled_download:
            with _APP.pushed_tasks_lock:
                _APP.pushed_tasks.pop(sub_task_id, None)
        print(f"  [WAIT] 子任务 #{sub_task_id}: 客户端已离线，保持排队")
        return False

    try:
        _APP.socketio.emit("print_task", task_msg, to=sid)
        print(f"  [PUSH] 子任务 #{sub_task_id}: 已推送到客户端 {client_id}")
        return True
    except Exception as e:
        print(f"  [FAIL] 子任务 #{sub_task_id}: 推送失败: {e}")
        # emit 失败：预约单回退 scheduled，普通单回退 queued，清理登记
        with _APP.db_lock:
            conn = _APP.get_db_conn()
            try:
                if scheduled_download:
                    conn.execute(
                        "UPDATE order_files SET status = 'scheduled', locked_at = '' WHERE id = ? AND status = 'downloading'",
                        (sub_task_id,),
                    )
                else:
                    conn.execute(
                        "UPDATE order_files SET status = 'queued', locked_at = '' WHERE id = ? AND status = 'printing'",
                        (sub_task_id,),
                    )
                if order_id:
                    _APP.refresh_order_status(conn, order_id)
                conn.commit()
            except Exception:
                conn.rollback()
                raise
            finally:
                conn.close()
        if not scheduled_download:
            with _APP.pushed_tasks_lock:
                _APP.pushed_tasks.pop(sub_task_id, None)
        return False


def check_printing_timeout():
    """检查超过超时时间未反馈的 printing/accepted/offline_unknown 子任务 (order_files)，
    标记为 **timeout（超时）** 并聚合父订单。

    2026-11 口径变更：这三条超时路径原先一律标 failed —— 用户看到「失败」却没有任何原因，
    分不清「打印机坏了」「纸没出来」还是「纯粹没人管/设备掉线」。现在统一标 timeout，
    并且**每条都写 reject_reason**（订单详情/结算页直接展示给用户）。

    P1-8 超时判定（按是否已被客户端 accept 区分）：
    - 未 accept（status='printing'，打印机端窗口等待用户确认）：**不再判失败**——
      订单提交后一直未确认是常见场景（打印机端管理员未处理/忙），超时仅清 pushed_tasks
      计时条目；任务保持 printing，由 recover_orphaned_printing_tasks 5 分钟回退 queued 后
      重新推送，直到打印机确认/打回/用户取消（或排队超 queued_timeout_hours 被淘汰）。
    - 已 accept（status='accepted'）：accept 时刻（locked_at，由 accept_order 刷新）起算 3 分钟
      （PRINT_FEEDBACK_TIMEOUT）；locked_at 距今不足 3 分钟 → 跳过（仍在反馈窗口内）。
      ⚠ 这条就是现场「添加到本地十来分钟还没打，订单被判失败」的真实落点之一：客户端
      accept 之后若用户没点开始打印（job 只进了标签页、不在保活集合里），locked_at 不再被
      print_keepalive 刷新，3 分钟后就落到这里。
    - 断线未知（status='offline_unknown'）：accept 时刻起算 OFFLINE_UNKNOWN_TIMEOUT（30 分钟）。
    """
    now = datetime.now()
    timeout_sub_tasks = []

    # 1) 未 accept 的任务：等待打印机确认，不判失败；仅清理 pushed_tasks 计时条目
    #    （条目只用于"推送后多久未反馈"计时，不清理会随进程一直累积）
    with _APP.pushed_tasks_lock:
        for sub_task_id, info in list(_APP.pushed_tasks.items()):
            if (now - info["pushed_at"]).total_seconds() > _APP.ACCEPT_WAIT_TIMEOUT:
                print(f"  [WAIT] 子任务 #{sub_task_id}: 推送后 {_APP.ACCEPT_WAIT_TIMEOUT // 60} 分钟未被打印机确认，"
                      f"停止计时，保持等待（不判失败）")
                del _APP.pushed_tasks[sub_task_id]

    # 2) 已 accept 的任务：locked_at（accept 时刻）起算 3 分钟
    conn = _APP.get_db()
    try:
        acc_rows = conn.execute(
            "SELECT id, order_id, locked_at FROM order_files WHERE status = 'accepted'"
        ).fetchall()
        for r in acc_rows:
            la = r["locked_at"] or ""
            if not la:
                continue  # 旧数据无 locked_at，不参与超时判定
            try:
                la_dt = datetime.strptime(la, "%Y-%m-%d %H:%M:%S")
            except ValueError:
                continue
            if (now - la_dt).total_seconds() > _APP.PRINT_FEEDBACK_TIMEOUT:
                timeout_sub_tasks.append(r["id"])

        # 3) offline_unknown（断线未知）：客户端断线且未回报结果，超时后保守标 timeout
        #    （方案 B：不自动重新入队，避免重复打印；用户可在订单列表看到超时后手动重发。
        #     ⚠ 不是 failed：结果未知 ≠ 确定没打出来，设备迟到的 print_success 仍能救回 sent）
        off_rows = conn.execute(
            "SELECT id, order_id, locked_at FROM order_files WHERE status = 'offline_unknown'"
        ).fetchall()
        for r in off_rows:
            la = r["locked_at"] or ""
            if not la:
                continue  # 无 accept 时刻，不参与超时判定
            try:
                la_dt = datetime.strptime(la, "%Y-%m-%d %H:%M:%S")
            except ValueError:
                continue
            if (now - la_dt).total_seconds() <= _APP.OFFLINE_UNKNOWN_TIMEOUT:
                continue
            print(f"  [TIMEOUT] 子任务 #{r['id']}: 断线未知超过 {_APP.OFFLINE_UNKNOWN_TIMEOUT // 60} 分钟，标记为超时")
            conn.execute(
                "UPDATE order_files SET status = ?, locked_at = '',"
                " reject_reason = '打印机断线，打印结果未知，已超时' WHERE id = ?",
                (_APP.TIMEOUT_STATUS, r["id"]),
            )
            _APP.refresh_order_status(conn, r["order_id"])
            conn.commit()

        if not timeout_sub_tasks:
            return

        print(f"\n[TIMEOUT] 超时检查: {len(timeout_sub_tasks)} 个子任务超时")
        for sub_task_id in timeout_sub_tasks:
            of_row = conn.execute(
                "SELECT id, status, order_id, locked_at FROM order_files WHERE id = ?", (sub_task_id,)
            ).fetchone()

            if not of_row or of_row["status"] != "accepted":
                if of_row:
                    print(f"  [INFO] 子任务 #{sub_task_id}: 状态已变更为 {of_row['status']}，跳过")
                continue
            # 已 accept 但 locked_at 距今 < 3 分钟 → 刚 accept 不久，仍在反馈窗口内，跳过
            la = of_row["locked_at"] or ""
            if la:
                try:
                    la_dt = datetime.strptime(la, "%Y-%m-%d %H:%M:%S")
                except ValueError:
                    la_dt = None
                if la_dt and (now - la_dt).total_seconds() < _APP.PRINT_FEEDBACK_TIMEOUT:
                    print(f"  [INFO] 子任务 #{sub_task_id}: 刚被 accept，仍在反馈窗口内，跳过")
                    continue
            print(f"  [TIMEOUT] 子任务 #{sub_task_id}: 已确认但超时未反馈，标记为超时")
            conn.execute(
                "UPDATE order_files SET status = ?, locked_at = '',"
                " reject_reason = ? WHERE id = ? AND status = 'accepted'",
                (_APP.TIMEOUT_STATUS,
                 "打印机已确认，但 3 分钟内未开始打印/未回报结果，已超时",
                 sub_task_id),
            )
            _APP.refresh_order_status(conn, of_row["order_id"])
            conn.commit()
    finally:
        conn.close()


def recover_orphaned_printing_tasks():
    """扫描超过 5 分钟仍处于 printing 的任务，检查文件是否存在：
    - 文件存在 → 回退为 queued（让其他打印机重试）
    - 文件不存在 → 标记为 failed（避免无限循环）
    覆盖极端场景：服务器断电/客户端失联但未触发 disconnect 事件。

    P0-1：判定基准从 created_at 改为 locked_at（任务被锁定的时刻）。
    旧逻辑用 created_at，任务被"push → 客户端断线回滚 → 再 push"循环时会不断刷新
    created_at 附近的锁定，但 created_at 是创建时间不会变——实际问题是 created_at 很久
    的任务若被反复回退/重推，会立刻被回收造成无限循环；locked_at 只在锁定瞬间写入，
    回退时清空（locked_at=''），新锁定重新写入，语义正确且兼容旧数据（'' 视为未锁定，
    直接按超时处理）。

    🔴-A5（2026-11-10 体检）：**领取任务的那台设备还在线、且锁定时间还在硬上限内，就不许
    回退**。旧逻辑只看 locked_at 超过 5 分钟 —— 而现场一次手动双面/攒批动辄十分钟，只要
    保活断了几拍（网络抖动、切网、客户端卡在 COM 转换），这里就会把「纸正在这张一叠里、
    第 2 趟还没开始」的任务回退 queued 再推给别的设备打一遍：同一份文件出两次纸，订单状态
    来回翻转。参照 `recover_stale_downloading()` 的在线判据，这里给它补上：
      · 设备离线（或 operator_client 为空，历史数据）→ 照旧 5 分钟回退（真孤儿）；
      · 设备在线 → 继续等，直到 locked_at 超过 `_ORPHAN_ONLINE_GRACE_MIN` 分钟（硬上限）
        才回退 —— 在线却半小时毫无动静，说明它卡死了、纸也不可能还在出，此时回退/重推才是
        正确处置。
    · 文件已被清理（path 不存在）仍然立刻判 failed：没有重出纸的风险，早失败早通知。
    """
    cutoff_time = (datetime.now() - timedelta(minutes=5)).strftime("%Y-%m-%d %H:%M:%S")
    hard_cutoff = (datetime.now() - timedelta(minutes=_APP._ORPHAN_ONLINE_GRACE_MIN)).strftime(
        "%Y-%m-%d %H:%M:%S")
    with _APP.db_lock:
        conn = _APP.get_db_conn()
        rows = conn.execute(
            """SELECT of.id, of.order_id, of.file_id, of.operator_client, of.locked_at, f.path
               FROM order_files of
               LEFT JOIN files f ON of.file_id = f.id
               WHERE of.status = 'printing' AND (of.locked_at = '' OR of.locked_at < ?)""",
            (cutoff_time,)
        ).fetchall()
        if not rows:
            conn.close()
            return

        online = set(_APP.get_active_clients())

        reset_ids = []  # → queued（文件还在）
        fail_ids = []   # → failed（文件已删）
        kept_ids = []   # 在线设备的在飞作业：先不动（避免重复出纸）
        for r in rows:
            file_path = r["path"]
            if not (file_path and os.path.isfile(file_path)):
                fail_ids.append(r["id"])
                continue
            _oc = str(r["operator_client"] or "")
            _lk = str(r["locked_at"] or "")
            if _oc and _oc in online and _lk and _lk >= hard_cutoff:
                # 设备还在线、锁定时间还在硬上限内：它多半真的在打（手动双面等翻纸 / 攒批
                # 整叠第 2 趟）。回退 queued 会被别的设备再打一遍。
                kept_ids.append(r["id"])
                continue
            reset_ids.append(r["id"])

        if reset_ids:
            placeholders = ",".join("?" for _ in reset_ids)
            conn.execute(
                f"UPDATE order_files SET status = 'queued', operator_client = '', locked_at = '' WHERE id IN ({placeholders})",
                [str(x) for x in reset_ids]
            )
        if fail_ids:
            placeholders = ",".join("?" for _ in fail_ids)
            conn.execute(
                f"UPDATE order_files SET status = 'failed', locked_at = '',"
                f" reject_reason = '打印机异常，任务文件已被清理，无法打印' WHERE id IN ({placeholders})",
                [str(x) for x in fail_ids]
            )

        all_ids = set(reset_ids + fail_ids)
        for r in rows:
            if r["id"] in all_ids:
                _APP.refresh_order_status(conn, r["order_id"])
        conn.commit()
        conn.close()

        if kept_ids:
            print(f"[ORPHAN] {len(kept_ids)} 个 printing 任务的设备仍在线（未超 "
                  f"{_APP._ORPHAN_ONLINE_GRACE_MIN} 分钟硬上限），本轮不回退")
        if reset_ids:
            print(f"[ORPHAN] 已回收 {len(reset_ids)} 个孤儿 printing 任务 → queued")
        if fail_ids:
            print(f"[ORPHAN] 文件不存在，{len(fail_ids)} 个孤儿任务标记为 failed")


def recover_stale_downloading():
    """预约单兜底：downloading 子任务回退 scheduled，等 process_scheduled_orders 重新下发。

    两条判据（2026-11-10 体检 🔴14）：

    1) 领取的客户端**已不在线**（服务端重启漏了 disconnect 事件等）；
    2) 客户端**心跳还在但下载早就不动了** —— push 时写过 ``locked_at``，旧实现全文件没人读它
       这个字段，于是「设备连着网、文件永远传不完」会把子任务挂到天荒地老：
       顾客的预约单既不打印也不失败，零日志、无入口。

    只有 1) 时，网络抖一下、或者 200MB 的文件慢慢传，都会被误伤；加上 2) 才能既不误杀慢速
    下载、又不会永久卡死。回退时清 ``operator_client`` 和 ``locked_at``，重新排队等于给
    设备一次重试机会（同一份文件重下是幂等的，不涉及重复出纸）。"""
    conn = _APP.get_db()
    rows = conn.execute(
        "SELECT id, order_id, operator_client, locked_at FROM order_files WHERE status = 'downloading'"
    ).fetchall()
    conn.close()
    if not rows:
        return

    active = set(_APP.get_active_clients())
    now_dt = datetime.now()
    with _APP.db_lock:
        conn2 = _APP.get_db_conn()
        try:
            conn2.execute("BEGIN IMMEDIATE")
            off_count = 0
            stall_count = 0
            for r in rows:
                _oc = r["operator_client"] or ""
                _lk = r["locked_at"] or ""
                _stalled = False
                if _lk:
                    try:
                        _lk_dt = datetime.strptime(_lk, "%Y-%m-%d %H:%M:%S")
                        _stalled = (now_dt - _lk_dt).total_seconds() > _APP.DOWNLOAD_STALL_TIMEOUT
                    except ValueError:
                        _stalled = False
                if _oc in active and not _stalled:
                    continue
                # 状态守卫：SELECT 在锁外读取，防止与 cancel 竞态把已取消子任务翻回 scheduled
                cur = conn2.execute(
                    "UPDATE order_files SET status = 'scheduled', operator_client = '', locked_at = ''"
                    " WHERE id = ? AND status = 'downloading'",
                    (r["id"],),
                )
                if cur.rowcount:
                    _APP.refresh_order_status(conn2, r["order_id"])
                    if _oc in active:
                        stall_count += 1
                    else:
                        off_count += 1
            conn2.commit()
            if off_count:
                print(f"[RECOVER] {off_count} 个 downloading 子任务的客户端已不在线，回退 scheduled")
            if stall_count:
                print(f"[RECOVER] {stall_count} 个 downloading 子任务在线但 {_APP.DOWNLOAD_STALL_TIMEOUT // 60}"
                      f" 分钟没有任何进度（locked_at 未刷新），回退 scheduled 重下")
        except Exception:
            conn2.rollback()
            raise
        finally:
            conn2.close()


_EXPORT_NAMES = (
    "_WaitThrottle",
    "_forget_start_print_attempts",
    "_load_start_print_attempts",
    "_mark_start_print_sent",
    "_pick_dest_client",
    "_pick_sched_dest_client",
    "_save_start_print_attempts",
    "_start_print_push_due",
    "_start_print_state_path",
    "_station_accepting",
    "_station_allows_task",
    "_station_capability_map",
    "check_printing_timeout",
    "fetch_and_lock_scheduled_task",
    "fetch_and_lock_task",
    "process_pending_orders",
    "process_scheduled_orders",
    "push_print_task_to_client",
    "recover_orphaned_printing_tasks",
    "recover_stale_downloading",
)
