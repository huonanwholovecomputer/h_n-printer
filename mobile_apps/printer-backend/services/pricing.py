# -*- coding: utf-8 -*-
"""价格与页数计费服务：算价 / 封面与末尾空白页折算 / 覆盖率 / 补算。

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
    raise RuntimeError("services.pricing 必须由 app.py 导入（依赖 app 模块动态解析）")

def _get_pricing_config():
    """读取 pricing.json（不缓存，供提交订单时按服务端配置重算附加费），失败返回空 dict。"""
    path = os.path.join(os.path.dirname(os.path.dirname(os.path.abspath(__file__))), "pricing.json")
    try:
        with open(path, "r", encoding="utf-8") as f:
            return json.load(f)
    except (FileNotFoundError, json.JSONDecodeError):
        return {}


def _iter_range_tokens(raw):
    """把 '1,2-3' 切成 [(start, end|None)]；无法解析的段以 (None, 原文) 返回。

    与 _parse_page_range_set 的差别：那个是"打印够用"的宽松解析，会静默丢掉非法段；
    「封面单独打印」的页填错了必须打回（否则顾客以为封面单面、实际整份双面还多收钱），
    所以这里把非法段原样交回给调用方去决定。
    """
    out = []
    text = str(raw or "").strip()
    for ch in ("、", "，", "；", " ", "\u3000"):
        text = text.replace(ch, ",")
    for part in text.split(","):
        part = part.strip()
        if not part:
            continue
        if "-" in part:
            a, b = part.split("-", 1)
            try:
                start, end = int(a), int(b)
            except ValueError:
                out.append((None, part))
                continue
            if start < 1 or end <= start:
                out.append((None, part))
                continue
            out.append((start, end))
        else:
            try:
                n = int(part)
            except ValueError:
                out.append((None, part))
                continue
            if n < 1:
                out.append((None, part))
                continue
            out.append((n, None))
    return out


def _format_page_selection(pages):
    """页集合 → '1,2,16-23'（升序、连续段合并）—— 与本地 format_page_selection 同口径。"""
    nums = sorted({int(p) for p in pages})
    if not nums:
        return ""
    parts = []
    start = prev = nums[0]
    for n in nums[1:]:
        if n == prev + 1:
            prev = n
            continue
        parts.append(str(start) if start == prev else "%d-%d" % (start, prev))
        start = prev = n
    parts.append(str(start) if start == prev else "%d-%d" % (start, prev))
    return ",".join(parts)


def _selected_page_list(page_count, page_range=""):
    """页码范围 → 升序页列表（空范围 / 全非法范围 = 全部页，与 _count_pages_in_range 一致）。"""
    if page_count <= 0:
        return []
    if (page_range or "").strip():
        pages = sorted(_APP._parse_page_range_set(page_range, page_count))
        if pages:
            return pages
    return list(range(1, page_count + 1))


def _simplex_page_set(page_count, simplex_pages=""):
    """「封面单独打印」页集合（宽松解析：用于已入库数据与统计，提交校验另走 _simplex_pages_checked）。"""
    if page_count <= 0 or not (simplex_pages or "").strip():
        return set()
    return _APP._parse_page_range_set(simplex_pages, page_count)


def _charge_units(page_count, page_range="", simplex_pages=""):
    """双面打印的纸张拆分 → (双面张数, 单面张数)。逐字对齐 manual_duplex.charge_units。

    按"这一页是否属于单面页"把页码范围切成连续段：单面段每页一张（背面留空）；
    双面段 len//2 张 + len%2 张单面收尾（末页另占一张纸）。
    """
    pages = _APP._selected_page_list(page_count, page_range)
    if not pages:
        return (0, 0)
    simplex = _APP._simplex_page_set(page_count, simplex_pages)
    dup = single = 0
    i, n = 0, len(pages)
    while i < n:
        flag = pages[i] in simplex
        j = i
        while j < n and (pages[j] in simplex) == flag:
            j += 1
        seg = j - i
        if flag:
            single += seg
        else:
            dup += seg // 2
            single += seg % 2
        i = j
    return (dup, single)


def _simplex_pages_checked(raw, page_range, page_count, page_count_verified):
    """校验并归一化「封面单独打印」页串 → (归一化字符串, 打回原因)。

    打回原因（逐字，与本地工具提示同一套）：
      「封面单独打印」页码格式不正确：{raw}（应为如 1-5 或 7）
      「封面单独打印」第 {n} 页超出文件总页数（文件共 {pc} 页）
      「封面单独打印」第 {n} 页不在页码范围「{range}」内
    单面打印时该配置无意义，调用方负责跳过。
    """
    text = (raw or "").strip()[:_APP._SIMPLEX_MAX_CHARS]
    if not text:
        return "", ""
    tokens = _APP._iter_range_tokens(text)
    bad = [part for (start, part) in tokens if start is None]
    if bad:
        return "", "「封面单独打印」页码格式不正确：%s（应为如 1-5 或 7）" % bad[0]
    pages = set()
    for start, end in tokens:
        if start is None:
            continue
        if end is None:
            pages.add(start)
        else:
            pages.update(range(start, end + 1))
    if not pages:
        return "", "「封面单独打印」页码格式不正确：%s（应为如 1-5 或 7）" % text
    if page_count_verified and page_count > 0:
        over = sorted(p for p in pages if p > page_count)
        if over:
            return "", "「封面单独打印」第 %d 页超出文件总页数（文件共 %d 页）" % (over[0], page_count)
        scope = set(_APP._selected_page_list(page_count, page_range))
        outside = sorted(p for p in pages if p not in scope)
        if outside:
            return "", ("「封面单独打印」第 %d 页不在页码范围「%s」内"
                        % (outside[0], (page_range or "").strip()))
    return _APP._format_page_selection(pages), ""


def _row_simplex_pages(row):
    """从 sqlite3.Row / dict 里安全取 simplex_pages（老库/老查询没有该列时当空）。"""
    try:
        return (row["simplex_pages"] or "") if row["simplex_pages"] is not None else ""
    except (IndexError, KeyError, TypeError):
        return ""


def _row_blank_tail_exclude(row):
    """从 sqlite3.Row / dict 里安全取 blank_tail_exclude（缺列当 0）。"""
    try:
        return int(row["blank_tail_exclude"] or 0)
    except (IndexError, KeyError, TypeError, ValueError):
        return 0


def calculate_price(page_count, duplex, page_range="", prices=None, simplex_pages=""):
    """根据有效打印页数（范围过滤后）和双面模式计算价格（单份文件，不含份数倍率）。
    单面打印: simplex_price 元/页（默认 0.2）
    双面打印: duplex_price 元/张（默认 0.3，每张纸可印两页，奇数页最后一张按单面价计费）
    价格来源 pricing.json（与 /api/pricing、前端计费显示、本地打印工具一致，
    在「收支统计 → 设置」中统一维护）；读取失败回退默认 0.2/0.3。
    page_range 为空 → 按整份页数计。
    simplex_pages：「封面单独打印」的页（每页各占一张纸、背面留空）。给了就按
    「单面段每页一张 + 双面段两页一张」摊纸（见 _charge_units），与本地工具同口径；
    留空时行为与老版本**逐字一致**（ceil(eff/2) 双面张 + 奇数末页单面）。
    prices：可选 (单面, 双面) 单价。批量计价（如 submit_order 的文件循环）应在循环外
    调一次 `_load_paper_prices()` 传进来，避免每个文件各走一次读盘/缓存查询。"""
    if page_count <= 0:
        return 0.0
    simplex_price, duplex_price = prices or _APP._load_paper_prices()
    effective = _APP._count_pages_in_range(page_range or "", page_count)
    if duplex == "on":
        dup_sheets, single_sheets = _APP._charge_units(page_count, page_range, simplex_pages)
        if dup_sheets + single_sheets <= 0:
            # 兜底：页数/范围异常时退回老口径，绝不因口径函数空转而算成 0 元
            dup_sheets = math.ceil(effective / 2)
            single_sheets = effective % 2
        price = dup_sheets * duplex_price + single_sheets * simplex_price
    else:
        price = effective * simplex_price
    return round(price, 2)


def _load_paper_prices() -> tuple[float, float]:
    """读取 pricing.json 的单双面价格，失败/非法回退默认 0.2/0.3。

    S2-01：带进程内缓存（按文件指纹失效）—— 原实现**每一笔计价**都读盘 + json.loads，
    而计价出现在提交订单的每个文件、每个订单的金额重算、结算页每次刷新里。"""
    path = os.path.join(os.path.dirname(os.path.dirname(os.path.abspath(__file__))), "pricing.json")
    cfg = _APP._cached_json_read(path, _APP._paper_prices_cache, _APP._paper_prices_lock)
    if not isinstance(cfg, dict):
        return 0.2, 0.3
    try:
        sp = float(cfg.get("simplex_price", 0.2) or 0.2)
        dp = float(cfg.get("duplex_price", 0.3) or 0.3)
    except (TypeError, ValueError):
        return 0.2, 0.3
    return (sp if sp > 0 else 0.2), (dp if dp > 0 else 0.3)


def _order_price_pending(files):
    """这一单的金额是不是「临时价」（还有文件没回报页数，提交时按 1 页兜底算的）。

    口径（2026-11-23 用户要求）：未知页数不允许展示价格、不允许复制价格 —— 页数没回来之前
    金额一定是错的（截图那单 5 个 docx 真实 44 页，临时价只算 5 页 ¥1.50）。
    · page_count<=0 或缺失 → 待定（页面统计都出不来，价不可能是准的）；
    · 只有 PRICE_PENDING_LOCAL_EXTS 里的类型、且 page_count_verified=0 → 待定；
    · 图片 / PDF / 其它「服务端自己数得出」的类型：页数是确定值而不是兜底值，
      verified=0 不影响金额正确性 ⇒ 不算待定（历史行/本地单没有 verified 这列 → 视为已可信）。

    2026-12-08 修正（现场 HN20261208-0039）：一张 jpg 明明「1 页 1 份 1 张 单面」、
    出纸与金额 ¥0.30 早就定了，详情页却一直写「合计价格 待定」—— 因为旧口径把
    "没经过设备回报"当成了"页数不可信"。图片 1 页是上传时就算出来的确定值，
    这不是兜底价，不该藏金额。"""
    for f in files or []:
        if int(f.get("is_free") or 0):
            continue
        if f.get("page_count") is None or int(f.get("page_count") or 0) <= 0:
            return True
        verified = f.get("page_count_verified")
        if verified is None or int(verified or 0):
            continue
        name = str(f.get("file_name") or f.get("file") or "")
        ext = os.path.splitext(name)[1].lower().lstrip(".")
        if ext in _APP.PRICE_PENDING_LOCAL_EXTS or not ext:
            # 认不出类型的（无扩展名）按最保守处理：只要没验证就算临时价
            return True
    return False


def _is_simplex_duplex(value):
    return str(value or "").strip().lower() not in _APP._DUPLEX_UNSUPPORTED_VALUES


def resync_pending_prices():
    """把 needs_repricing=1 的子任务按**当前**配置重算价格，并汇总父订单总额。

    为什么需要它（🔴-B10，2026-11-10 体检）：`_sync_subtask_config()` 是"设备回报实际
    打印配置后改价"的唯一入口，它整段在一个 try 里 —— 任何一步抛异常就 rollback，
    而调用方 `on_print_success` 早已把子任务 commit 成 sent，`_recalc_prices_for_file`
    又只处理非终态，于是这单永远停在估价。现在失败时打 needs_repricing=1，由这个
    10 分钟一次的扫描补算（幂等：算完清标记；失败保持标记下轮再来）。
    """
    fixed = 0
    try:
        conn = _APP.get_db()
        rows = conn.execute(
            "SELECT id, order_id, page_count, copies, duplex, page_range, simplex_pages"
            " FROM order_files WHERE COALESCE(needs_repricing, 0) = 1 LIMIT 200"
        ).fetchall()
        for row in rows:
            try:
                per_copy = _APP.calculate_price(row["page_count"] or 1, row["duplex"] or "on",
                                           row["page_range"] or "",
                                           simplex_pages=_APP._row_simplex_pages(row))
                new_total = round(per_copy * (row["copies"] or 1), 2)
                conn.execute("UPDATE order_files SET total_price = ?, needs_repricing = 0"
                             " WHERE id = ?", (new_total, row["id"]))
                oid = row["order_id"]
                sub_sum = conn.execute(
                    "SELECT COALESCE(SUM(total_price), 0) FROM order_files WHERE order_id = ?",
                    (oid,)).fetchone()[0]
                o = conn.execute(
                    "SELECT delivery_enabled, delivery_percentage, urgency_price,"
                    " cover_page, cover_page_price FROM orders WHERE id = ?", (oid,)).fetchone()
                if o:
                    delivery_fee = (round(float(sub_sum) * (o["delivery_percentage"] or 0) / 100, 2)
                                    if o["delivery_enabled"] else 0)
                    urgency_fee = float(o["urgency_price"] or 0)
                    cover_fee = (round(float(o["cover_page_price"] or 0) * o["cover_page"], 2)
                                 if o["cover_page"] else 0)
                    parent_total = round(float(sub_sum) + urgency_fee + cover_fee + delivery_fee, 2)
                    conn.execute("UPDATE orders SET total_price = ? WHERE id = ?",
                                 (parent_total, oid))
                fixed += 1
            except Exception as e:
                print(f"  [REPRICE] 子任务 #{row['id']} 重算失败（下轮再试）: {e}")
        conn.commit()
        conn.close()
        if fixed:
            print(f"  [REPRICE] 已补算 {fixed} 个子任务的实价")
    except Exception as e:
        print(f"  [REPRICE] 扫描待补算子任务失败: {e}")
    return fixed


def _coverage_key(name: str) -> str:
    """文件名归一键（与服务端缩略图/本地单口径同源：md5(name.strip().lower())）。"""
    return hashlib.md5((name or "").strip().lower().encode("utf-8")).hexdigest()


def _coverage_norm(cov):
    """客户端 coverage 载荷 → (milli[], blanks, source)；非法载荷返回 (None, 0, '')。

    客户端值只当日志：avg/equiv5 一律由服务端按 pages 重算（防止旧客户端/脏数据）。
    """
    if not isinstance(cov, dict):
        return None, 0, ""
    raw = cov.get("pages")
    if not isinstance(raw, list):
        return None, 0, ""
    milli = []
    for v in raw:
        try:
            milli.append(max(0, min(1000, int(v))))
        except (TypeError, ValueError):
            milli.append(0)
    if not milli:
        return None, 0, ""
    try:
        blanks = max(0, int(cov.get("blanks") or 0))
    except (TypeError, ValueError):
        blanks = 0
    source = "gdi" if str(cov.get("source") or "gdi") != "unmeasured" else "gdi"
    return milli, blanks, source


def _record_coverage(conn, order_id: int, order_file_id: int, file_key: str,
                     coverage, measured_at: str = "") -> bool:
    """插一行 print_runs（幂等：同一 run 重复上报不翻倍），并重算订单聚合。

    ⚠ 只插入、绝不 UPDATE 旧行：补打/重打是**另一次真实打印**，各算各的耗材。
    """
    milli, blanks, source = _APP._coverage_norm(coverage)
    if not milli or not order_id:
        return False
    run_id = str((coverage or {}).get("run_id") or "").strip()
    if not run_id:
        return False                      # 没有幂等键就不敢插（重放会翻倍）
    pages = len(milli)
    avg = round(sum(milli) / pages / 10.0, 2)
    equiv = round(sum(milli) / 50.0, 2)
    printed_at = str((coverage or {}).get("printed_at") or "") or datetime.now().strftime(
        "%Y-%m-%d %H:%M:%S")
    if not measured_at:
        measured_at = datetime.now().strftime("%Y-%m-%d %H:%M:%S")
    try:
        cur = conn.execute(
            "INSERT INTO print_runs (order_id, order_file_id, file_key, client_run_id,"
            " printed_at, pages, blanks, cov_milli, avg_cov, equiv5, estimated_pages,"
            " source, measured_at) VALUES (?,?,?,?,?,?,?,?,?,?,?,?,?)"
            " ON CONFLICT(order_id, order_file_id, file_key, client_run_id) DO NOTHING",
            (int(order_id), int(order_file_id or 0), str(file_key or ""), run_id,
             printed_at, pages, int(blanks or 0), ",".join(str(v) for v in milli),
             avg, equiv, 0, source, measured_at),
        )
        inserted = bool(getattr(cur, "rowcount", 0))
    except sqlite3.Error as e:
        print(f"  [WARN] 写覆盖率明细失败 order={order_id}: {e}")
        return False
    _APP._refresh_order_coverage(conn, int(order_id))
    return inserted


def _refresh_order_coverage(conn, order_id: int) -> None:
    """按明细重算 orders.coverage_* 缓存（均覆盖按页数加权，等效页直接求和）。"""
    try:
        rows = conn.execute(
            "SELECT pages, avg_cov, equiv5, source FROM print_runs WHERE order_id = ?",
            (int(order_id),),
        ).fetchall()
    except sqlite3.Error:
        return
    total_pages = sum(int(r["pages"] or 0) for r in rows)
    if not rows or total_pages <= 0:
        conn.execute(
            "UPDATE orders SET coverage_avg = 0, coverage_equiv = 0,"
            " coverage_pages = 0, coverage_source = '' WHERE id = ?", (int(order_id),))
        return
    weighted = sum(float(r["avg_cov"] or 0) * int(r["pages"] or 0) for r in rows)
    equiv = sum(float(r["equiv5"] or 0) for r in rows)
    conn.execute(
        "UPDATE orders SET coverage_avg = ?, coverage_equiv = ?, coverage_pages = ?,"
        " coverage_source = ? WHERE id = ?",
        (round(weighted / total_pages, 2), round(equiv, 2), total_pages, "gdi",
         int(order_id)),
    )


def _recalc_prices_for_file(file_id, page_count):
    """页数回报后回溯修正子任务价格与父订单总额（P2-1）：
    对引用该文件、状态未终结（非 sent/failed/canceled/rejected/abandoned）的子任务，
    用新页数重算 total_price（calculate_price × copies），并重算父订单 total_price
    （基础打印费 + 附加服务费，口径与 submit_order 一致），同时刷新聚合状态。"""
    conn = _APP.get_db()
    try:
        rows = conn.execute(
            "SELECT id, order_id, copies, duplex, page_range, simplex_pages FROM order_files"
            " WHERE file_id = ? AND status NOT IN ('sent','failed','timeout','canceled','rejected','abandoned')",
            (file_id,),
        ).fetchall()
        if not rows:
            return
        order_ids = set()
        for r in rows:
            per_copy = _APP.calculate_price(page_count, r["duplex"] or "on", r["page_range"] or "",
                                       simplex_pages=_APP._row_simplex_pages(r))
            new_total = round(per_copy * (r["copies"] or 1), 2)
            conn.execute(
                "UPDATE order_files SET page_count = ?, total_price = ?, page_count_verified = 1"
                " WHERE id = ?",
                (page_count, new_total, r["id"]),
            )
            order_ids.add(r["order_id"])
        for oid in order_ids:
            sub_sum = conn.execute(
                "SELECT COALESCE(SUM(total_price), 0) FROM order_files WHERE order_id = ?",
                (oid,),
            ).fetchone()[0]
            o = conn.execute(
                "SELECT delivery_enabled, delivery_percentage, urgency_price, cover_page, cover_page_price"
                " FROM orders WHERE id = ?",
                (oid,),
            ).fetchone()
            if o:
                delivery_fee = round(float(sub_sum) * (o["delivery_percentage"] or 0) / 100, 2) if o["delivery_enabled"] else 0
                urgency_fee = float(o["urgency_price"] or 0)
                cover_fee = round(float(o["cover_page_price"] or 0) * o["cover_page"], 2) if o["cover_page"] else 0
                parent_total = round(float(sub_sum) + urgency_fee + cover_fee + delivery_fee, 2)
                # 2026-10-17：父订单页数一起刷新 —— 否则「我的」订单详情会出现
                # 「合计页数 1 页 / 金额却是 7 页的价」这种自相矛盾的展示。
                _pc = conn.execute(
                    "SELECT COALESCE(SUM(page_count * copies), 0) FROM order_files WHERE order_id = ?",
                    (oid,),
                ).fetchone()[0]
                conn.execute("UPDATE orders SET total_price = ?, page_count = ? WHERE id = ?",
                             (parent_total, int(_pc or 0), oid))
            _APP.refresh_order_status(conn, oid)
        conn.commit()
        print(f"  [PRICE] 已回溯重算 {len(rows)} 个子任务的价格（页数修正为 {page_count} 页）")
    except Exception as e:
        print(f"  [WARN] 价格回溯重算失败: {e}")
        conn.rollback()
    finally:
        conn.close()


def _sync_subtask_config(task_id, copies, duplex, page_range, page_count):
    """本地回报实际打印配置后，同步 order_files 并重算子任务价格与父订单总额。
    场景：用户在小程序选了份数/双面，本地打印工具可能在打印前修改（含单页强制单面），
    打印成功回报时带上实际配置，后端据此更新记录与价格。"""
    conn = _APP.get_db()
    try:
        row = conn.execute("SELECT id, order_id FROM order_files WHERE id = ?", (task_id,)).fetchone()
        if not row:
            conn.close()
            return
        set_parts = []
        params = []
        if copies is not None:
            try:
                c = int(copies)
                if 1 <= c <= 999:
                    set_parts.append("copies = ?"); params.append(c)
            except (ValueError, TypeError):
                pass
        if duplex in ("on", "off"):
            set_parts.append("duplex = ?"); params.append(duplex)
        if page_range is not None:
            set_parts.append("page_range = ?"); params.append(str(page_range)[:500])
        if page_count is not None:
            try:
                pc = int(page_count)
                if pc > 0:
                    set_parts.append("page_count = ?"); params.append(pc)
                    # 设备回报了真实页数 = 页数已可信，前端可以展示/复制这一单的价格了
                    set_parts.append("page_count_verified = 1")
            except (ValueError, TypeError):
                pass
        if not set_parts:
            conn.close()
            return
        params.append(task_id)
        conn.execute(f"UPDATE order_files SET {', '.join(set_parts)} WHERE id = ?", params)
        # 用更新后的值重算子任务价格
        cur = conn.execute(
            "SELECT page_count, copies, duplex, page_range, simplex_pages FROM order_files WHERE id = ?", (task_id,)
        ).fetchone()
        if cur:
            per_copy = _APP.calculate_price(cur["page_count"] or 1, cur["duplex"] or "on",
                                       cur["page_range"] or "",
                                       simplex_pages=_APP._row_simplex_pages(cur))
            new_total = round(per_copy * (cur["copies"] or 1), 2)
            conn.execute("UPDATE order_files SET total_price = ? WHERE id = ?", (new_total, task_id))
            # 重算父订单总额（基础打印费 + 附加服务费，口径与 submit_order 一致）
            oid = row["order_id"]
            sub_sum = conn.execute(
                "SELECT COALESCE(SUM(total_price), 0) FROM order_files WHERE order_id = ?", (oid,)
            ).fetchone()[0]
            o = conn.execute(
                "SELECT delivery_enabled, delivery_percentage, urgency_price, cover_page, cover_page_price"
                " FROM orders WHERE id = ?", (oid,)
            ).fetchone()
            if o:
                delivery_fee = round(float(sub_sum) * (o["delivery_percentage"] or 0) / 100, 2) if o["delivery_enabled"] else 0
                urgency_fee = float(o["urgency_price"] or 0)
                cover_fee = round(float(o["cover_page_price"] or 0) * o["cover_page"], 2) if o["cover_page"] else 0
                parent_total = round(float(sub_sum) + urgency_fee + cover_fee + delivery_fee, 2)
                _pc = conn.execute(
                    "SELECT COALESCE(SUM(page_count * copies), 0) FROM order_files WHERE order_id = ?",
                    (oid,),
                ).fetchone()[0]
                conn.execute("UPDATE orders SET total_price = ?, page_count = ? WHERE id = ?",
                             (parent_total, int(_pc or 0), oid))
            _APP.refresh_order_status(conn, oid)
        conn.commit()
        print(f"  [SYNC] 子任务 #{task_id} 实际打印配置已同步后端")
    except Exception as e:
        print(f"  [WARN] 子任务配置同步失败: {e}")
        conn.rollback()
        # 🔴-B10：回滚掉之后这一单的价格就停在估价上了（sent 已是终态，_recalc 不会再碰它）。
        # 至少把"待重算"标记落盘，交给 resync_pending_prices() 慢慢补 —— 不能让一次
        # 改价失败变成永久错账（顾客看到的价和实际纸张不符）。
        try:
            _c2 = _APP.get_db()
            _c2.execute("UPDATE order_files SET needs_repricing = 1 WHERE id = ?", (task_id,))
            _c2.commit()
            print(f"  [WARN] 子任务 #{task_id} 已标记 needs_repricing=1，等待定时重算")
        except Exception as e2:
            print(f"  [WARN] 标记 needs_repricing 失败: {e2}")
        finally:
            try:
                _c2.close()
            except Exception:
                pass
    finally:
        conn.close()


_EXPORT_NAMES = (
    "_charge_units",
    "_coverage_key",
    "_coverage_norm",
    "_format_page_selection",
    "_get_pricing_config",
    "_is_simplex_duplex",
    "_iter_range_tokens",
    "_load_paper_prices",
    "_order_price_pending",
    "_recalc_prices_for_file",
    "_record_coverage",
    "_refresh_order_coverage",
    "_row_blank_tail_exclude",
    "_row_simplex_pages",
    "_selected_page_list",
    "_simplex_page_set",
    "_simplex_pages_checked",
    "_sync_subtask_config",
    "calculate_price",
    "resync_pending_prices",
)
