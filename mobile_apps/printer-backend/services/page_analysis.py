# -*- coding: utf-8 -*-
"""页数分析服务：页数读取 / 页码区间计数 / 分析请求推送与取消。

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
    raise RuntimeError("services.page_analysis 必须由 app.py 导入（依赖 app 模块动态解析）")

def get_file_page_count(file_path, file_type=None):
    """
    根据文件路径计算页数：
    - PDF: 使用 pypdf 读取实际页数
    - DOC/DOCX: 通过 LibreOffice 转换为 PDF 后统计页数（不可用时返回 0）
    - 图片 (png/jpg/jpeg/gif/bmp/webp): 按 1 页计算
    - 其他: 默认返回 1 页
    file_path 为 None 时（文件不存在于磁盘），仅根据 file_type 判断，返回 0 表示未知
    """
    if file_type is None and file_path:
        file_type = os.path.splitext(file_path)[1].lower().lstrip(".")

    # PDF 文件：使用 pypdf 读取页数（需要文件存在于磁盘）
    if file_type in ("pdf",):
        if file_path and os.path.exists(file_path):
            try:
                from pypdf import PdfReader
                reader = PdfReader(file_path)
                page_count = len(reader.pages)
                print(f"  [PAGE] PDF 文件 {os.path.basename(file_path)}: {page_count} 页")
                return max(page_count, 1)
            except Exception as e:
                print(f"  [WARN] 读取 PDF 页数失败 ({e})，按 1 页计算")
                return 1
        else:
            print(f"  [PAGE] PDF 文件不在磁盘，默认按 1 页计算")
            return 1

    # Word / 表格文档：交本地打印工具转换计数（Word/WPS、Excel/WPS 表格 比服务器
    # LibreOffice 更可靠，且与**打印侧**的引擎同一口径 —— 分析用 LO、打印用 Excel 时
    # 回报的页数会与实际出纸张数不符，那是计费输入）。
    # 表格自 2026-11-15（移动端支持 Excel）并入本口径：此前落到下面的"默认 1 页"，
    # 多页表格会被按 1 页少收费，页码区间校验也永远按 1 页判。
    if file_type == "md":
        name = os.path.basename(file_path) if file_path else "未知文件"
        print(f"  [PAGE] MD {name}: 等待本地打印工具分析页数")
        return 0  # 服务端没有 Markdown 渲染器，只能等设备端转换回报
    if file_type in ("doc", "docx", "wps", "rtf", "xls", "xlsx", "et", "ppt", "pptx"):
        name = os.path.basename(file_path) if file_path else "未知文件"
        print(f"  [PAGE] {file_type.upper()} {name}: 等待本地打印工具分析页数")
        return 0  # 0 表示"待验证"，由本地打印工具转换后回报

    # 图片文件：按 1 页计算
    if file_type in ("png", "jpg", "jpeg", "gif", "bmp", "webp", "tiff", "tif"):
        name = os.path.basename(file_path) if file_path else "未知文件"
        print(f"  [PAGE] 图片文件 {name}: 按 1 页计算")
        return 1

    # 默认：1 页
    print(f"  [PAGE] 未知类型 .{file_type}，默认按 1 页计算")
    return 1


def _parse_page_range_max(range_str: str) -> int:
    """解析页码范围字符串（如 '1-5,7,9'），返回最大页码。空字符串或无效返回 0。"""
    if not range_str or not range_str.strip():
        return 0
    max_page = 0
    for part in range_str.split(","):
        part = part.strip()
        if not part:
            continue
        if "-" in part:
            try:
                a, b = part.split("-", 1)
                max_page = max(max_page, int(a.strip()), int(b.strip()))
            except ValueError:
                pass
        else:
            try:
                max_page = max(max_page, int(part))
            except ValueError:
                pass
    return max_page


def _parse_page_range_set(range_str: str, total_pages: int) -> set:
    """解析页码范围字符串为页码集合（对齐本地 printer_config._parse_range_parts）。
    支持 '1-5,7,9'、中文逗号/顿号分隔、智能拆分 '23-4' → {2,3,4}；越界部分忽略。

    P0（2026-10 审查 🔴-1）：迭代前先把区间收窄到 [1, total_pages]。**结果集合完全不变**
    （原先"全区间遍历 + 逐个过滤"），但不再为 "1-999999999" 建十亿个 int —— 实测
    1e7 区间 = 198ms，线性外推 1e9 ≈ 20s/次，而 `workers=1/threads=16` 下单个已登录
    请求即可占满线程并（配合 INSERT 持有的 SQLite 写锁）拖垮全站。
    同款写法见 local_print_tool/pdf_printer.py:299-305（其 docstring 要求"两处同步"）。
    """
    pages: set = set()
    if not range_str or not range_str.strip():
        return pages
    raw = range_str.strip().replace("、", ",").replace("，", ",").replace("；", ",").replace(" ", "")
    for part in raw.split(","):
        part = part.strip()
        if not part:
            continue
        if "-" in part:
            try:
                a, b = part.split("-", 1)
                start, end = int(a), int(b)
                if start < end:
                    for p in range(max(start, 1), min(end, total_pages) + 1):
                        pages.add(p)
                elif start > end and len(a) > 1:
                    # 智能拆分: "23-4" → 页码 2 + 范围 3-4
                    prefix = int(a[:-1])
                    last = int(a[-1])
                    if prefix < end:
                        for p in range(max(last, 1), min(end, total_pages) + 1):
                            pages.add(p)
                        if 1 <= prefix <= total_pages:
                            pages.add(prefix)
            except ValueError:
                pass
        else:
            try:
                p = int(part)
                if 1 <= p <= total_pages:
                    pages.add(p)
            except ValueError:
                pass
    return pages


def _count_pages_in_range(page_range: str, total_pages: int) -> int:
    """返回页码范围覆盖的有效打印页数；空范围返回总页数（与本地 calc_cost 同口径）。"""
    if not page_range or not page_range.strip():
        return total_pages
    pages = _APP._parse_page_range_set(page_range, total_pages)
    return len(pages) if pages else total_pages


def _file_range_stats(page_count, copies, duplex, page_range="", simplex_pages=""):
    """文件页数/纸张统计（口径与 calculate_price 一致，张数模型对齐本地工具 _fileSheets）：
    - effective_pages: 每份有效打印页数（页码范围过滤后，空范围 = 整份）
    - sheets:          每份纸张张数（单面每页 1 张；双面每 2 页 1 张，奇数页最后一张仍占 1 张）
    - total_pages:     文件合计页数 = 有效页数 × 份数
    - total_sheets:    文件合计张数 = 每份张数 × 份数
    simplex_pages：「封面单独打印」页（每页各占一张纸）；非空时双面张数按
    _charge_units 摊纸（不是 ceil(eff/2)：31 页里 9 页单面是 20 张，不是 16 张）。
    """
    eff = _APP._count_pages_in_range(page_range or "", page_count)
    if duplex == "on":
        _dup, _single = _APP._charge_units(page_count, page_range, simplex_pages)
        sheets = (_dup + _single) if (_dup + _single) > 0 else math.ceil(eff / 2)
    else:
        sheets = eff
    return {
        "effective_pages": eff,
        "sheets": sheets,
        "total_pages": eff * copies,
        "total_sheets": sheets * copies,
    }


def _validate_page_ranges_for_file(file_id: str, page_count: int):
    """检查使用指定文件的所有活跃子任务，若页码范围超出总页数则自动打回。"""
    conn = _APP.get_db()
    tasks = conn.execute(
        "SELECT id, order_id, page_range, simplex_pages FROM order_files"
        " WHERE file_id = ? AND status IN ('queued', 'printing')",
        (file_id,),
    ).fetchall()

    rejected = 0
    rejected_order_ids = set()
    for t in tasks:
        max_page = _APP._parse_page_range_max(t["page_range"] or "")
        if max_page > page_count:
            conn.execute(
                "UPDATE order_files SET status = 'rejected', reject_reason = ? WHERE id = ?",
                (f"页码范围超出文件总页数（填写 {max_page} 页，文件共 {page_count} 页）", t["id"]),
            )
            rejected += 1
            rejected_order_ids.add(t["order_id"])
            continue
        # 「封面单独打印」的页同样要拿**真实页数**复核一遍：提交时若页数还没分析出来
        # （page_count_verified=0）就没法校验，等设备端回报页数时在这里补打回。
        _sim, _sim_reason = _APP._simplex_pages_checked(
            _APP._row_simplex_pages(t), t["page_range"] or "", page_count, True)
        if _sim_reason:
            conn.execute(
                "UPDATE order_files SET status = 'rejected', reject_reason = ? WHERE id = ?",
                (_sim_reason, t["id"]),
            )
            print(f"  [REJECT] 页数验证时打回 simplex: {_sim_reason}")
            rejected += 1
            rejected_order_ids.add(t["order_id"])

    if rejected > 0:
        conn.commit()
        for oid in rejected_order_ids:
            _APP.refresh_order_status(conn, oid)
        conn.commit()
        print(f"  [REJECT] 页数验证完成: {file_id[:8]}... → 打回 {rejected} 个子任务（{len(rejected_order_ids)} 个订单），页数 {page_count}")
    conn.close()


def _resolve_analysis_client(prefer_client: str, file_id: str) -> tuple:
    """选「由哪台设备做页数分析」。返回 (client_id, 依据说明)，都不满足返回 ("", 原因)。

    页数分析要把整个文件下载到那台机器上、用 Word/WPS 转 PDF 才能数页（并把 PDF 存进
    它的本地缓存），所以"发给谁"是有成本的，不能随便挑第一台在线设备。优先级：
      ① 调用方指定（前端当前选中的接单设备 / 刚刚上线的设备）；
      ② 该文件**活跃订单**的目标设备（orders.target_client）——谁接这单谁分析；
      ③ 优先在线的「仅转换」设备（暂停接单但 convert_worker=True，不打扰打印主机）；
      ④ 任一在线接单且有 convert_worker 的设备；
      ⑤ 任一在线且开启 convert_worker 的设备（即便未启用接单）；
    2026-12：与 `claiming` 解耦 —— 只要求在线 + `convert_worker=True`。
    目标设备离线 → 返回空，等它上线由 on_connect 补推。"""
    online = set(_APP.get_active_clients())
    claiming = _APP.get_claiming_device_ids()

    def _usable(cid):
        if not cid or cid not in online:
            return False
        return bool(_APP.get_printer_mode(cid).get("convert_worker", True))

    if _usable(prefer_client):
        return prefer_client, "调用方指定"
    try:
        conn = _APP.get_db()
        row = conn.execute(
            "SELECT o.target_client FROM order_files of JOIN orders o ON of.order_id = o.id"
            " WHERE of.file_id = ? AND o.target_client != ''"
            " AND of.status IN ('scheduled', 'downloading', 'waiting', 'queued', 'printing', 'accepted')"
            " ORDER BY of.id DESC LIMIT 1",
            (file_id,),
        ).fetchone()
        conn.close()
        if row and _usable(row["target_client"]):
            return row["target_client"], "订单目标设备"
    except Exception:
        pass
    for cid in claiming:
        if _usable(cid) and not _APP.get_printer_mode(cid).get("accept_orders", True):
            return cid, "在线仅转换设备"
    for cid in claiming:
        if _usable(cid):
            return cid, "任一在线接单设备"
    for cid in sorted(online):
        if _usable(cid):
            return cid, "任一在线转换设备"
    return "", "无在线转换设备"


def _has_online_convert_worker() -> bool:
    """是否有在线设备愿意承接云端转换（convert_worker=True，不要求启用接单）。"""
    try:
        online = set(_APP.get_active_clients())
    except Exception:
        return False
    for cid in online:
        if _APP.get_printer_mode(cid).get("convert_worker", True):
            return True
    return False


def _pending_page_analysis_rows(conn, limit: int = 20):
    """「还需要本地打印工具分析页数」的文件行（接单设备上线补推的判据；/api/file_page 同源）。

    2026-10-17 修复：判据原先是写死的 `f.page_count = 0`，而 submit_order 过去会把
    「页数未知」的 Word 按 1 页兜底值**写回 files.page_count** —— 顾客一旦在分析完成
    前提交，这个文件就再也不满足 page_count = 0，从此不会被送去分析：verified 永远 0、
    价格永久停在 1 页（少收），前端「复制价格」永久被拦。

    现在按「是否已被本地工具验证过」判断：
      · page_count = 0                 —— 还没数过（Word 等需转换的类型）；
      · 或 doc/docx 且 verified = 0     —— 存量被兜底值冻结的 Word 行（自愈）。
    PDF / 图片 / 文本类在上传时服务端直接数页，verified = 0 只表示「没经过本地工具」，
    不需要也不该再推一次分析（否则每次上线都白下载转换一遍）。
    """
    # 2026-12：只有管理员 / 本机发布端上传的文件才由本地 COM 分析；
    # 普通用户文件改由服务端 LibreOffice 数页（_spawn_server_page_count），
    # 不能再在设备上线时补推给本地工具。
    admin_ids = sorted({x for x in _APP.ADMIN_OPENIDS if x}
                       | ({_APP.SUPER_ADMIN_OPENID} if _APP.SUPER_ADMIN_OPENID else set()))
    # 2026-12：Markdown 服务端没有渲染器 ⇒ 不分上传者，一律由本地打印工具分析/预览
    _md_like = (" OR lower(f.original_name) LIKE '%.md'"
                " OR lower(f.original_name) LIKE '%.markdown'"
                " OR lower(f.original_name) LIKE '%.mdown'"
                " OR lower(f.original_name) LIKE '%.mkd'")
    params: list = []
    if admin_ids:
        owner_clause = (" AND (f.publisher_client != '' OR f.openid IN ("
                        + ",".join("?" for _ in admin_ids) + ")" + _md_like + ")")
        params.extend(admin_ids)
    else:
        owner_clause = " AND (f.publisher_client != ''" + _md_like + ")"
    params.append(int(limit))
    return conn.execute(
        "SELECT DISTINCT f.id, f.original_name FROM files f"
        " LEFT JOIN order_files of ON f.id = of.file_id"
        " WHERE f.page_count_verified = 0 AND f.path != ''"
        " AND (f.page_count = 0 OR lower(f.original_name) LIKE '%.doc'"
        "      OR lower(f.original_name) LIKE '%.docx'"
        "      OR lower(f.original_name) LIKE '%.wps'"
        "      OR lower(f.original_name) LIKE '%.rtf'"
        "      OR lower(f.original_name) LIKE '%.xls'"
        "      OR lower(f.original_name) LIKE '%.xlsx'"
        "      OR lower(f.original_name) LIKE '%.et'"
        "      OR lower(f.original_name) LIKE '%.ppt'"
        "      OR lower(f.original_name) LIKE '%.pptx'"
        "      OR lower(f.original_name) LIKE '%.md'"
        "      OR lower(f.original_name) LIKE '%.markdown'"
        "      OR lower(f.original_name) LIKE '%.mdown'"
        "      OR lower(f.original_name) LIKE '%.mkd')"
        + owner_clause +
        " AND (of.id IS NULL OR of.status IN ('queued', 'printing', 'accepted'))"
        " LIMIT ?",
        tuple(params),
    ).fetchall()


def request_page_analysis(file_id: str, file_name: str, prefer_client: str = "",
                          md_engine: str = "") -> bool:
    """请求本地打印工具下载文件并分析页数。成功推送返回 True。

    prefer_client：优先由哪台设备分析（前端当前选中的接单设备 / 刚上线的设备）；
    为空时按 _resolve_analysis_client 的优先级（订单目标设备 → 任一在线接单设备）选。"""
    # 2026-12 用户决议：本地设备只承接管理员/本机发布端上传的 Office 分析；
    # 普通用户文件一律服务端 LibreOffice（不再把顾客未下单文档下载到店主电脑）。
    # ⚠ Markdown 例外：服务端没有 md 渲染器，不管谁上传都只能由本地打印工具数页/出预览。
    _ext = os.path.splitext(file_name or "")[1].lower()
    _md_ext_now = _APP._is_md_ext(_ext)
    _md_engine = _APP.normalize_md_engine(md_engine)
    if not _md_ext_now and not _APP._file_uploader_is_admin(file_id):
        print(f"  [PAGE] 普通用户文件不走本地 COM 分析，跳过推送: {file_name} (file_id={file_id[:8]}...)")
        return False
    client_id, why = _APP._resolve_analysis_client(prefer_client or "", file_id)
    if not client_id:
        print(f"  [PAGE] {why}，跳过页数分析请求: {file_name} (file_id={file_id[:8]}...)")
        return False

    # 幽灵文件校验：物理文件已清理/路径已清空 → 跳过（下载必然 404，
    # 避免打印机上线补推 / 前端轮询触发时反复推送已清理文件刷屏）
    try:
        conn = _APP.get_db()
        prow = conn.execute(
            "SELECT path, page_count, page_count_verified, md5, openid FROM files WHERE id = ?",
            (file_id,),
        ).fetchone()
        conn.close()
        if not prow or not prow["path"] or not os.path.isfile(prow["path"]):
            print(f"  [PAGE] 文件已清理，跳过页数分析: {file_name} (file_id={file_id[:8]}...)")
            return False
        if _md_ext_now:
            # Markdown 按引擎记分析结果（meta.page_count）；该引擎分析过就不再推
            _src = _APP._resolve_files_path(prow["path"])
            if _src and os.path.isfile(_src):
                _mt = str(int(os.path.getmtime(_src)))
                _eng = _md_engine if _md_engine in _APP.MD_PREVIEW_ENGINES else ""
                if _APP._md_engine_analyzed(file_id, _mt, _eng):
                    print(f"  [PAGE] Markdown 该引擎已有分析结果，跳过: {file_name}")
                    return False
        else:
            # 防御性自检：DB 已存验证页数 → 不再发起分析（各调用路径可能遗漏此判断，
            # 例如 MD5 索引丢失但 files 表仍有验证值）
            if prow["page_count_verified"] and (prow["page_count"] or 0) > 0:
                print(f"  [PAGE] 页数已验证 ({prow['page_count']} 页)，跳过分析: {file_name}")
                return False
        file_md5 = prow["md5"] or ""
    except Exception:
        return False

    print(f"  [PAGE] 分析设备: {client_id}（{why}）→ {file_name}")

    # 统一去重（30s）：on_connect 补推 / 前端 file_page 轮询触发 / 上传共用此字典，
    # 避免同一文件在短时间内被多个路径重复推送（"补推 + 轮询"双保险不能变成双推）。
    # 幽灵校验在前（幽灵不占防抖槽）；有效推送记录时间戳。
    # 2026-12：Markdown 按引擎分槽（同一文件切换引擎要重新分析，不能互相吃掉防抖）
    _push_key = (f"{file_id}|md:{_md_engine}"
                 if _md_ext_now and _md_engine in _APP.MD_PREVIEW_ENGINES else file_id)
    with _APP._last_page_analysis_push_lock:
        last = _APP._last_page_analysis_push.get(_push_key, 0)
        now = time.time()
        if now - last < 30:
            print(f"  [PAGE] 30s 内已推送过 {file_name}，跳过重复分析请求")
            return False
        _APP._last_page_analysis_push[_push_key] = now
        if len(_APP._last_page_analysis_push) > 5000:
            _APP._last_page_analysis_push.clear()   # 超限清空，防止字典无限增长

    download_url = _APP.make_download_url(file_id)

    with _APP.printer_clients_lock:
        client_info = _APP.printer_clients.get(client_id)
        sid = client_info["sid"] if client_info else None

    if not sid:
        return False

    # 记录推送目标，供取消分析时精确转发、以及 page_count_result 的归属判定（🔴-D3）
    # （同一 file_id 重新推送会覆盖为最新目标）
    with _APP._last_page_analysis_push_lock:
        _APP._analysis_push_sid[file_id] = {"sid": sid, "client_id": client_id}
        if _push_key != file_id:
            _APP._analysis_push_sid[_push_key] = {"sid": sid, "client_id": client_id}

    try:
        _APP.socketio.emit("analyze_page_count", {
            "file_id": file_id,
            "file_name": file_name,
            "download_url": download_url,
            "source_md5": file_md5,   # 本地可直接按 MD5 命中 PDF 缓存，无需下载文件
            # 分析用哪个引擎必须与**打印**同一口径（2026-10-28 起只看上传者）：
            # `files.openid` 就是这份副本的上传者（S2-05 起每次上传各自一行、不共享物理文件），
            # 因此这里给出的是与打印任务 `uploader_is_admin` 完全同源的证据。
            # 缺该字段的旧客户端照旧强制 LibreOffice（S1-04 默认口径不破）。
            "uploader_is_admin": _APP._file_uploader_is_admin(file_id),
            # 2026-12：Markdown 引擎（空串 = auto）
            "md_engine": _md_engine if _md_ext_now else "",
        }, to=sid)
        print(f"  [PAGE] 已推送页数分析请求: {file_name} (file_id={file_id[:8]}...) → {client_id}")
        return True
    except Exception as e:
        print(f"  [PAGE] 推送分析请求失败: {e}")
        return False


def _apply_server_page_count(file_id: str, page_count: int) -> bool:
    """把服务端 LibreOffice 数出的页数写回（与本地回报同一口径/同一组连带更新）。"""
    try:
        pc = int(page_count)
    except (TypeError, ValueError):
        return False
    if not file_id or pc <= 0 or pc > _APP.MAX_REPORTED_PAGES:
        return False
    conn = _APP.get_db()
    try:
        row = conn.execute(
            "SELECT page_count, page_count_verified, md5, openid, path FROM files WHERE id = ?",
            (file_id,),
        ).fetchone()
        if not row:
            return False
        if row["page_count_verified"] and int(row["page_count"] or 0) > 0:
            return int(row["page_count"] or 0) == pc
        conn.execute(
            "UPDATE files SET page_count = ?, page_count_verified = 1 WHERE id = ?",
            (pc, file_id),
        )
        if pc == 1:
            conn.execute(
                "UPDATE order_files SET duplex = 'off' WHERE file_id = ?"
                " AND status IN ('queued', 'printing', 'accepted', 'waiting', 'downloading')",
                (file_id,),
            )
        conn.commit()
    except Exception as e:  # noqa: BLE001
        print(f"  [PAGE] 服务端页数写库失败 file_id={file_id[:8]}...: {e}")
        try:
            conn.rollback()
        except Exception:
            pass
        return False
    finally:
        conn.close()
    # MD5 索引：下次同 MD5 上传直接复用
    try:
        if row["md5"]:
            md5_index = _APP.load_md5_index()
            _APP._md5_entry_set(md5_index, row["md5"], page_count=pc,
                           page_count_verified=True, openid=row["openid"])
            _APP.save_md5_index(md5_index)
    except Exception as e:  # noqa: BLE001
        print(f"  [WARN] 服务端页数更新 MD5 缓存失败: {e}")
    try:
        _APP._validate_page_ranges_for_file(file_id, pc)
    except Exception:
        pass
    try:
        _APP._recalc_prices_for_file(file_id, pc)
    except Exception:
        pass
    print(f"  [PAGE] ✓ 服务端 LibreOffice 数页: {file_id[:8]}... → {pc} 页")
    return True


def _server_office_page_count(file_id: str, src_path: str, ext: str,
                              mtime_token: str) -> int:
    """服务端 LibreOffice 数 Office 页数（普通用户文档不再下发到本地 Windows 机）。

    `.docx/.doc/.wps/.rtf` 复用预览中间 PDF（同一套普通 PDF 导出，页数一致）；
    `.xls/.xlsx/.et` 预览用的是「整表压一页」缩略图过滤器，**不能**拿来数页，
    必须另跑一次普通 `--convert-to pdf`。
    """
    exe = _APP._soffice_bin()
    if not exe or not src_path or not os.path.isfile(src_path):
        return 0
    try:
        if ext in (".doc", ".docx", ".wps", ".rtf"):
            cache = _APP._preview_pdf_path(file_id, mtime_token)
            if os.path.isfile(cache) and os.path.getsize(cache) > 0:
                n = int(_APP._pdf_page_total(cache) or 0)
                if n > 0:
                    return n
            pdf = _APP._ensure_office_pdf(src_path, cache)
            return int(_APP._pdf_page_total(pdf) or 0)
        tmpdir = tempfile.mkdtemp(prefix="hn_pgcount_")
        try:
            outdir = os.path.join(tmpdir, "out")
            os.makedirs(outdir, exist_ok=True)
            pdf = _APP._soffice_to_pdf(exe, src_path, outdir, "pdf")
            if not pdf:
                return 0
            return int(_APP._pdf_page_total(pdf) or 0)
        finally:
            shutil.rmtree(tmpdir, ignore_errors=True)
    except Exception as e:  # noqa: BLE001
        print(f"  [PAGE] 服务端数页失败 file_id={file_id[:8]}...: {e}")
        return 0


def _spawn_server_page_count(file_id: str) -> bool:
    """后台用服务端 LibreOffice 给**普通用户**的 Office 文件数页并写回。

    管理员/本机发布端上传的文件仍走本地 COM 分析（`request_page_analysis`）。
    同一 file_id 同时只跑一个；拿到文件的预览锁后再复查一次 DB，避免与预览预热重复转换。
    """
    if not file_id:
        return False
    with _APP._SERVER_COUNT_LOCK:
        if file_id in _APP._SERVER_COUNT_INFLIGHT:
            return False
        now = time.time()
        if now - float(_APP._SERVER_COUNT_LAST_ATTEMPT.get(file_id, 0)) < 60:
            return False
        if len(_APP._SERVER_COUNT_LAST_ATTEMPT) > 5000:
            _APP._SERVER_COUNT_LAST_ATTEMPT.clear()
        _APP._SERVER_COUNT_LAST_ATTEMPT[file_id] = now
        _APP._SERVER_COUNT_INFLIGHT.add(file_id)

    def _run():
        lock = None
        try:
            conn = _APP.get_db()
            try:
                row = conn.execute(
                    "SELECT id, original_name, path, page_count, page_count_verified"
                    " FROM files WHERE id = ?", (file_id,),
                ).fetchone()
            finally:
                conn.close()
            if not row or not row["path"]:
                return
            if row["page_count_verified"] and int(row["page_count"] or 0) > 0:
                return
            if _APP._file_uploader_is_admin(file_id):
                return
            ext = os.path.splitext(row["original_name"] or "")[1].lower()
            if ext not in _APP._SERVER_PAGE_OFFICE_EXTS:
                return
            src = _APP._resolve_files_path(row["path"])
            if not src or not os.path.isfile(src):
                return
            lock = _APP._preview_lock_for(file_id)
            if not lock.acquire(timeout=120):
                return
            # 等锁期间可能已被预览线程/另一轮写回
            conn = _APP.get_db()
            try:
                chk = conn.execute(
                    "SELECT page_count, page_count_verified FROM files WHERE id = ?",
                    (file_id,),
                ).fetchone()
            finally:
                conn.close()
            if chk and chk["page_count_verified"] and int(chk["page_count"] or 0) > 0:
                return
            try:
                mtime_token = str(int(os.path.getmtime(src)))
            except OSError:
                mtime_token = "0"
            n = _APP._server_office_page_count(file_id, src, ext, mtime_token)
            if n > 0:
                _APP._apply_server_page_count(file_id, n)
            else:
                print(f"  [PAGE] 服务端数页无结果 file_id={file_id[:8]}... "
                      f"({os.path.basename(row['original_name'] or src)})")
        except Exception as e:  # noqa: BLE001
            print(f"  [PAGE] 服务端数页线程异常 file_id={file_id[:8]}...: {e}")
        finally:
            if lock is not None:
                try:
                    lock.release()
                except Exception:
                    pass
            with _APP._SERVER_COUNT_LOCK:
                _APP._SERVER_COUNT_INFLIGHT.discard(file_id)

    try:
        threading.Thread(target=_run, name="server-page-count", daemon=True).start()
        return True
    except Exception as e:  # noqa: BLE001
        with _APP._SERVER_COUNT_LOCK:
            _APP._SERVER_COUNT_INFLIGHT.discard(file_id)
        print(f"  [PAGE] 无法启动服务端数页线程 file_id={file_id}: {e}")
        return False


_EXPORT_NAMES = (
    "_apply_server_page_count",
    "_count_pages_in_range",
    "_file_range_stats",
    "_has_online_convert_worker",
    "_parse_page_range_max",
    "_parse_page_range_set",
    "_pending_page_analysis_rows",
    "_resolve_analysis_client",
    "_server_office_page_count",
    "_spawn_server_page_count",
    "_validate_page_ranges_for_file",
    "get_file_page_count",
    "request_page_analysis",
)
