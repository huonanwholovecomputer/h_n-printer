# -*- coding: utf-8 -*-
"""核心安全模块：安全响应头 / 限流 / 脱敏 / 安全与最近订单配置 / 输入清洗。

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
    raise RuntimeError("core.security 必须由 app.py 导入（依赖 app 模块动态解析）")

# ===== S2-04（DS-13/R4）：安全响应头 =====
# 这些头对所有响应生效（含上传目录里被下载的文件）：
#   · nosniff —— 浏览器不得把上传的文件按内容猜成 HTML/JS 执行（文件下载面必配）；
#   · X-Frame-Options + CSP frame-ancestors —— 任何站点都不能把接口/文件嵌进 iframe；
#   · Referrer-Policy —— 带 file_id/下载 token 的 URL 不随 Referer 外发；
#   · HSTS 只在 https 下加（本机 http 调试不加，避免"localhost 被强制 https"）。
# 刻意不加 Cross-Origin-Resource-Policy：APK 的 WebView 与第三方客户端会跨源取图，
# 收紧它容易变成"图片不显示"的线上疑难杂症，收益（防 no-cors 嵌入）远小于代价。
def _apply_security_headers(resp):
    resp.headers.setdefault("X-Content-Type-Options", "nosniff")
    resp.headers.setdefault("X-Frame-Options", "DENY")
    resp.headers.setdefault("Referrer-Policy", "no-referrer")
    resp.headers.setdefault("Content-Security-Policy",
                            "default-src 'none'; frame-ancestors 'none'; base-uri 'none'")
    resp.headers.setdefault("Permissions-Policy",
                            "geolocation=(), microphone=(), camera=()")
    try:
        if request.is_secure:
            resp.headers.setdefault("Strict-Transport-Security",
                                    "max-age=31536000; includeSubDomains")
    except Exception:
        pass
    return resp


def load_security_config():
    """加载防滥用配置（文件缺失/损坏时回退默认值），返回配置副本。"""
    global _SECURITY
    cfg = dict(_APP.DEFAULT_SECURITY)
    if os.path.exists(_APP.SECURITY_CONFIG_FILE):
        try:
            with open(_APP.SECURITY_CONFIG_FILE, "r", encoding="utf-8") as f:
                data = json.load(f)
            for k in cfg:
                if k in data and isinstance(data[k], (int, float)):
                    cfg[k] = int(data[k])
        except (json.JSONDecodeError, IOError):
            pass
    _APP._SECURITY = cfg
    return dict(cfg)


def save_security_config(cfg):
    """保存防滥用配置并立即更新内存副本（运行时生效，无需重启）。"""
    global _SECURITY
    _APP._SECURITY = dict(cfg)
    os.makedirs(_APP.UPLOAD_DIR, exist_ok=True)
    with open(_APP.SECURITY_CONFIG_FILE, "w", encoding="utf-8") as f:
        json.dump(_APP._SECURITY, f, ensure_ascii=False, indent=2)


def load_recent_orders_config():
    """加载「最近订单」条数（文件缺失/损坏/越界 → 回退默认 10）。

    越界值也回退：手改文件写出 limit=99999 时，宁可显示默认 10 条，
    也不让一张卡片把 /api/admin/recent_orders 变成全表扫描入口。
    """
    global _RECENT_ORDERS_LIMIT
    limit = _APP.DEFAULT_RECENT_ORDERS_LIMIT
    if os.path.exists(_APP.RECENT_ORDERS_CONFIG_FILE):
        try:
            with open(_APP.RECENT_ORDERS_CONFIG_FILE, "r", encoding="utf-8") as f:
                data = json.load(f)
            v = data.get("limit") if isinstance(data, dict) else None
            if (isinstance(v, int) and not isinstance(v, bool)
                    and _APP.RECENT_ORDERS_LIMIT_RANGE[0] <= v <= _APP.RECENT_ORDERS_LIMIT_RANGE[1]):
                limit = v
        except (json.JSONDecodeError, OSError):
            pass
    _APP._RECENT_ORDERS_LIMIT = limit
    return limit


def save_recent_orders_config(limit):
    """保存「最近订单」条数并立即更新内存副本（原子写：临时文件 + os.replace）。

    先落盘再改内存：写盘失败时旧值仍然有效，接口层能如实回 500，
    不会出现"接口报错但内存已经变了、重启又变回去"的错位。
    """
    global _RECENT_ORDERS_LIMIT
    limit = int(limit)
    os.makedirs(_APP.UPLOAD_DIR, exist_ok=True)
    tmp = _APP.RECENT_ORDERS_CONFIG_FILE + ".tmp"
    with open(tmp, "w", encoding="utf-8") as f:
        json.dump({"limit": limit}, f, ensure_ascii=False, indent=2)
    os.replace(tmp, _APP.RECENT_ORDERS_CONFIG_FILE)
    _APP._RECENT_ORDERS_LIMIT = limit


def _rate_limit_hash(key):
    """限速 key 统一 sha256 截断：原串不进字典（R8 的内存增长面 / 长 key 放大面）。"""
    return hashlib.sha256(str(key).encode("utf-8", "replace")).hexdigest()[:16]


def _sweep_rate_limits_locked(now):
    """清掉「窗口内已无有效时间戳」的 key。**必须在持锁下调用**。

    桶结构刻意用**单个 list**（`[window_seconds, ts1, ts2, ...]`）而不是
    `{"ts": [...], "win": n}`：50k 个 key 时前者约 14 MB 堆、后者约 24 MB（实测），
    而 §S1-08 的验收线是"灌 10 万个 key 后堆增长 < 20 MB"。少一层容器就是少一半开销。
    """
    dead = []
    for k, bucket in _APP._rate_limits.items():
        if len(bucket) <= 1 or bucket[-1] <= now - bucket[0]:
            dead.append(k)
    for k in dead:
        _APP._rate_limits.pop(k, None)
    _APP._rate_limits_last_sweep[0] = now
    _APP._rate_limits_stats["sweeps"] += 1


def _scan_unsafe_markdown(text):
    """返回命中的规则名（没命中返回 ""）。空文档/编码异常一律放行交给后续流程。"""
    if not text:
        return ""
    for name, pat in _APP._UNSAFE_MD_PATTERNS:
        if pat.search(text):
            return name
    return ""


def _scrub_secret(text):
    if not text:
        return text
    try:
        return _APP._SCRUB_RE.sub(r"\1***", str(text))
    except Exception:
        return "[scrub-failed]"


def _json_dict():
    """统一 JSON 请求体解析（S0-04）：只有 dict 才算有效请求体。

    数组/字符串/数字/布尔、畸形 JSON 一律 None（调用方回 400）；超深嵌套抛的 RecursionError
    由全局 errorhandler 兜成 400。原实现直接 `data.get(...)` ⇒ `[1]` 会 500。
    """
    data = request.get_json(silent=True)
    return data if isinstance(data, dict) else None


def _rate_limit(key, max_count, window_seconds):
    """滑动窗口限速：key 在 window_seconds 秒内最多 max_count 次，超限返回 False。

    key 只用于寻址（内部 sha256[:16]），容量与清扫见上面的 `_RATE_LIMIT_*`。"""
    now = time.time()
    hkey = _APP._rate_limit_hash(key)
    with _APP._rate_limits_lock:
        # 定期全量清扫（每 60s 一次；冷 key 不会永久占内存）
        if now - _APP._rate_limits_last_sweep[0] >= _APP._RATE_LIMIT_SWEEP_INTERVAL:
            _APP._sweep_rate_limits_locked(now)
        bucket = _APP._rate_limits.get(hkey)
        if bucket is None:
            # 容量上限：按插入顺序淘汰最旧（OrderedDict，O(1)）。
            # ⚠ 这里**绝不**做全量清扫（S2-12 压测实测：满 50k 后每插入一个 key 就扫 50k 条
            #   ⇒ O(N×M)，灌 10 万 key 从 0.3 s 劣化到 64 s，等于给攻击者一个 CPU 放大器）。
            #   过期 key 由上面「每 60s 一次」的周期清扫回收，够用且成本摊薄。
            if len(_APP._rate_limits) >= _APP._RATE_LIMIT_MAX_KEYS:
                while len(_APP._rate_limits) >= _APP._RATE_LIMIT_MAX_KEYS:
                    _APP._rate_limits.popitem(last=False)
                    _APP._rate_limits_stats["evicted"] += 1
            bucket = [window_seconds]
            _APP._rate_limits[hkey] = bucket
        else:
            bucket[0] = window_seconds
            _APP._rate_limits.move_to_end(hkey)
        # 清理窗口外的旧时间戳（下标 1 是队头，最旧）
        while len(bucket) > 1 and bucket[1] <= now - window_seconds:
            del bucket[1]
        if len(bucket) - 1 >= max_count:
            _APP._rate_limits_stats["rejected"] += 1
            return False
        bucket.append(now)
        return True


def _rate_limit_ok(key, max_count, window_seconds):
    """语义别名（S1-08 起新入口统一用这个读起来更直白）。"""
    return _APP._rate_limit(key, max_count, window_seconds)


_EXPORT_NAMES = (
    "_apply_security_headers",
    "_json_dict",
    "_rate_limit",
    "_rate_limit_hash",
    "_rate_limit_ok",
    "_scan_unsafe_markdown",
    "_scrub_secret",
    "_sweep_rate_limits_locked",
    "load_recent_orders_config",
    "load_security_config",
    "save_recent_orders_config",
    "save_security_config",
)
