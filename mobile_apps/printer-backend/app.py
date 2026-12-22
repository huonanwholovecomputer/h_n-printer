# ============================================================================
# S3-01（2026-10-24）：**可选运行时** gevent —— 一条实时连接不再独占 worker
#
# 背景（S2-12 压测实测）：threading 模式下每条 WebSocket 连接占住一个 gthread worker，
# 生产 `threads=16` ⇒ 15 条设备连接就把 HTTP 全部堵死（3 台约需 8、6 台约需 15、10 台需 25，
# 按 §11.2 required_threads=ceil(设备×2.5)+4）。gevent 下一条连接 = 一个 greenlet，
# 不再占 OS 线程，因此 16/24/32 条连接时 HTTP 仍然可用（`tests/staging/09_gevent_runtime.py`）。
#
# 开关：环境变量 `HN_RUNTIME=gevent`（**同时**决定 gunicorn worker_class，见 gunicorn_config.py）。
#   · 不设 / 其它值 = 现状（async_mode="threading" + gthread worker），行为与性能零变化；
#   · 设了 = 下面先 monkey-patch（必须在**任何网络/线程模块导入之前**，这是 gevent 的硬要求），
#     再让 SocketIO 用 async_mode="gevent"；回滚 = 去掉该环境变量并重启。
#
# ⚠ 已知取舍（验证数据见 09 实验与 docs/容量压测报告）：
#   · **SQLite 不受 monkey-patch 影响**（C 扩展）：一次 `BEGIN IMMEDIATE` 等写锁会阻塞整个
#     greenlet 事件循环（线程模型下只阻塞一个线程）。所以必须保持写事务短（S2-02 已做）；
#     `tests/staging/09` 里专门量了「32 条连接 + 并发写」时 HTTP p95。
#   · `workers` 仍必须为 1（printer_clients/pushed_tasks/限速桶/sid 映射都是进程内内存）；
#     workers>1 需要把这几样迁到 Redis —— 那是 S3-01 的**后半段**，本次不做。
# ============================================================================
import os

_RUNTIME = (os.environ.get("HN_RUNTIME", "") or "").strip().lower()
_GEVENT = _RUNTIME == "gevent"
if _GEVENT:                                                    # pragma: no cover
    try:
        from gevent import monkey as _gevent_monkey
        _gevent_monkey.patch_all()
    except ImportError as _e:                                  # 明确失败，不静默降级
        raise RuntimeError(
            "HN_RUNTIME=gevent 但未安装 gevent：pip install -r requirements.txt") from _e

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

app = Flask(__name__)
app.config["MAX_CONTENT_LENGTH"] = 50 * 1024 * 1024  # 最大上传 50MB
# HTTP CORS：桌面浏览器预览（file:// 或 localhost）与 Capacitor WebView（https://localhost）
# 均需跨域访问 /api/*。认证走 Bearer token（非 Cookie），放行任意 Origin 无越权风险，
# 与下方 SocketIO 的 cors_allowed_origins="*" 保持一致。只配此一层即可，nginx 不要再加
# Access-Control-* 头，避免出现重复头。
# max_age=86400：浏览器缓存 OPTIONS 预检 1 天，避免每次刷新都重发预检导致 nginx 限流 503
#
# S2-04（DS-13）：从 "*" 收窄到**白名单**。鉴权走 Bearer 不是 Cookie，所以"任意 Origin"
# 不算凭据泄露，但它意味着任何网页都能以访客浏览器身份打接口、读状态（含设备列表）。
# 说明：
#   · 小程序原生 wx.request 不带 Origin ⇒ 不受 CORS 影响；
#   · Android Capacitor WebView 的 Origin 是 https://localhost（新版本）/ capacitor://localhost；
#   · 本地开发端口（127.0.0.1 / localhost 任意端口）用正则放行；
#   · SocketIO 那一层刻意**不收窄**：本地打印工具的 python-socketio 不发 Origin，
#     而实时通道本身已经有 S0-02 的握手 token 门 + 事件归属校验，收窄收益小、掉线风险大。
CORS_ALLOWED_ORIGINS = [
    "https://hn-space.cn",
    "https://www.hn-space.cn",
    "https://localhost",
    "capacitor://localhost",
    r"http://localhost(:\d+)?",
    r"http://127\.0\.0\.1(:\d+)?",
]
CORS(app, resources={r"/api/*": {"origins": CORS_ALLOWED_ORIGINS}}, max_age=86400)
# S1-07（R7）：`async_handlers=False` —— 事件在处理线程内**同步**执行。本仓 handler
# 全是同步 SQL，异步化只会把"一个请求占线程"搬成"占住该设备的事件线程"，症状更隐蔽
# （计划 §1.4 依赖 2：先做 collect_all 的异步化，再改这里 —— 见 log_collect_all）。
# engineio 参数同时收紧：心跳 15s / 超时 10s（更快发现死连接、释放线程），
# 单帧缓冲 256 KB（默认 1 MB；事件载荷正常远小于它）。
# S3-01：async_mode 跟随运行时开关（HN_RUNTIME=gevent ⇒ "gevent"，否则维持 "threading"）。
# **不能混用**：gevent 的 WSGI 服务器 + async_mode="threading" 会重演 2026-09 那次
# eventlet/gthread 混用的"连接建立与数据面脱节"（见 gunicorn_config.py 末尾的现场证据）。
_ASYNC_MODE = "gevent" if _GEVENT else "threading"
socketio = SocketIO(app, cors_allowed_origins="*", async_mode=_ASYNC_MODE,
                    async_handlers=False, ping_interval=15, ping_timeout=10,
                    max_http_buffer_size=262144)

# ===== S0-02：Engine.IO 握手前置 token 门 =====
# 背景（安全加固计划 S0-02 / DDoS R1）：token 校验原先只在 Socket.IO 的 "40 CONNECT" 里做，
# 攻击者只要完成 Engine.IO 握手（不发 40）就能占住一个 gthread —— 16 条连接即打满全站。
# 这里把校验前移到**首次握手**（无 sid 的 /socket.io/ 请求）：无 token 直接 403，一个线程都不占。
# 只拦无 sid 的握手、放行带 sid 的长轮询后续请求：第三方自研设备/旧客户端可能只在首次握手带
# token，若后续 poll 被 403 会表现为"连上又掉"；而伪造 sid 会被 engineio 快速 400，不构成线程耗尽。
# ⚠ 赋值次序不可调换（计划附录 A-4）：必须在 SocketIO() 之后赋值，否则会被 Flask-SocketIO
# 当成"内层 WSGI app"捕获，engineio 处理 /socket.io/ 时根本不调用它（门看着装上了、一条都拦不住）；
# 且 ProxyFix 必须在 gate 外层，否则真实 IP 永远是 nginx 的 127.0.0.1。
_SIO_GATE_STATS = {"rejected": 0, "accepted": 0}
_SIO_GATE_MAX_QUERY = 8192

# S1-07：sid → client_id 映射（on_ping O(1) 用；connect 建、disconnect 删）
_sid_to_client = {}

# ===== S1-07：每连接事件令牌桶 =====
# 一条连接发 1000 事件/秒时，原实现会逐个进 handler（同步 SQL）⇒ 占死该连接的处理线程。
# 桶：20 事件/秒补充、突发上限 40；超出的**丢弃并计数**（不报错、不断连接 —— 正常客户端
# 不会有这种流量，断开只会让"网络抖动导致的重发"变成掉线）。
_EVENT_BUCKET_RATE = 20.0
_EVENT_BUCKET_CAP = 40.0
_event_buckets = {}
_event_buckets_lock = threading.Lock()
_event_bucket_stats = {"dropped": 0, "conns": 0}


def _event_rate_ok():
    """该连接当前是否还有事件配额。取不到 sid（非事件上下文）时一律放行。"""
    try:
        sid = request.sid
    except Exception:
        return True
    now = time.time()
    with _event_buckets_lock:
        b = _event_buckets.get(sid)
        if b is None:
            b = [_EVENT_BUCKET_CAP, now]
            _event_buckets[sid] = b
            _event_bucket_stats["conns"] += 1
            if len(_event_buckets) > 5000:
                # 兜底清理：60s 没动静的连接直接删（正常情况下 disconnect 会删）
                for k in [k for k, v in _event_buckets.items() if now - v[1] > 60]:
                    _event_buckets.pop(k, None)
        else:
            b[0] = min(_EVENT_BUCKET_CAP, b[0] + (now - b[1]) * _EVENT_BUCKET_RATE)
            b[1] = now
        if b[0] < 1.0:
            _event_bucket_stats["dropped"] += 1
            return False
        b[0] -= 1.0
        return True


def _with_event_bucket(fn):
    """给 socketio 事件处理器套一层令牌桶（connect/disconnect 不套）。"""
    @wraps(fn)
    def wrapper(*args, **kwargs):
        if not _event_rate_ok():
            return None
        return fn(*args, **kwargs)
    return wrapper


def sio_event(name):
    """`@sio_event(...)` 的替代：注册时套上事件令牌桶（S1-07）。

    刻意用同一个装饰器入口替换全部 `@sio_event(...)`：这样"以后新增的 handler 忘了
    加限速"在结构上不会发生（漏写装饰器 = 事件根本没注册，验收脚本会立刻发现）。
    """
    def deco(fn):
        if name in ("connect", "disconnect"):
            socketio.on(name)(fn)
            return fn
        wrapped = _with_event_bucket(fn)
        socketio.on(name)(wrapped)
        return wrapped
    return deco


def _sio_handshake_gate(wsgi_app):
    """WSGI 门：拦截无 token 的 Engine.IO 首次握手。失败关闭（门内异常也回 403）。"""

    def middleware(environ, start_response):
        def _forbid():
            body = b"Forbidden"
            start_response("403 Forbidden", [
                ("Content-Type", "text/plain; charset=utf-8"),
                ("Content-Length", str(len(body))),
            ])
            return [body]

        try:
            path = environ.get("PATH_INFO") or ""
            if path.startswith("/socket.io/"):
                qs = environ.get("QUERY_STRING") or ""
                # 超长 query 直接当"无 token"（403），避免 parse_qsl 成为 CPU 放大面
                params = (dict(urllib.parse.parse_qsl(qs, keep_blank_values=True))
                          if len(qs) <= _SIO_GATE_MAX_QUERY else {})
                if "sid" not in params:
                    tok = environ.get("HTTP_X_PRINTER_TOKEN") or params.get("token") or ""
                    # S1-01：per-device token 与全局 TOKEN 都走统一认证
                    if not _authenticate_printer(tok):
                        _SIO_GATE_STATS["rejected"] += 1
                        return _forbid()
                    _SIO_GATE_STATS["accepted"] += 1
        except Exception:
            return _forbid()
        return wsgi_app(environ, start_response)

    return middleware


app.wsgi_app = _sio_handshake_gate(app.wsgi_app)
# ===== S0-03：ProxyFix（nginx 用 $proxy_add_x_forwarded_for 追加，x_for=1 取最右一项 =
# nginx 看到的真实客户端；客户端伪造左侧 XFF 无效）。注意 werkzeug 没有 x_real_ip 参数
# （计划附录 A-1：传了会 TypeError、后端直接起不来）。
app.wsgi_app = ProxyFix(app.wsgi_app, x_for=1, x_proto=1)
# 注意：以上两行依赖下方定义的 _printer_token_ok()，在请求期解析（模块导入完成后才收请求）。


# ==================== 核心安全模块：安全响应头 / 限流 / 脱敏 / 安全与最近订单配置 / 输入清洗。（B2 迁至 core.security） ====================
from core import security as _core_security
globals().update({_n: getattr(_core_security, _n) for _n in _core_security._EXPORT_NAMES})
app.after_request(_core_security._apply_security_headers)


DATABASE = "orders.db"
USER_DATABASE = "users.db"
UPLOAD_DIR = "uploads"
# 注意（P0-2）：avatars/ 目录（用户头像）不参与保留期清理与缓存统计——用户数据不随
# 打印文件过期删除是设计使然，但头像目前没有数量/大小配额与独立清理机制，长期运行
# 可能持续占用磁盘（每次上传 ≤2MB，但无人回收）。如需要回收需另加独立策略（如
# 按用户头像数量上限或未活跃时间清理）。
AVATAR_DIR = os.path.join(UPLOAD_DIR, "avatars")
MD5_INDEX_FILE = os.path.join(UPLOAD_DIR, "md5_index.json")
RETENTION_CONFIG_FILE = os.path.join(UPLOAD_DIR, "retention_config.json")

# ==================== 文件服务：上传核心 / MD5 索引 / 保留期清理 / 预览图与缩略图。（B2 迁至 services.files） ====================
from services import files as _svc_files
globals().update({_n: getattr(_svc_files, _n) for _n in _svc_files._EXPORT_NAMES})


_PATH_IN_TEXT_RE = re.compile(r"(?:[A-Za-z]:\[^\s'\"<>]+|/(?:[\w.\-]+/)*[\w.\-]+)")


def _redact_paths(text: str) -> str:
    """把一段文本里的绝对路径（C:\\... 或 /a/b/c）替换成 <path>。

    用于异常文本：`str(e)` 经常带完整路径（OSError/FileNotFoundError），而异常文本会进
    journald 并被「日志管理」打包回传。只留诊断用的类名 + 少量上下文，路径不落盘。"""
    return _PATH_IN_TEXT_RE.sub("<path>", text or "")


def _rel_display(path: str) -> str:
    """日志用路径：uploads 下的给相对路径，其余只给 basename（绝不打印绝对路径）。"""
    if not path:
        return ""
    try:
        base = os.path.abspath(UPLOAD_DIR)
        full = os.path.abspath(path)
        if full == base or full.startswith(base + os.sep):
            return os.path.relpath(full, base)
    except (OSError, ValueError):
        pass
    return os.path.basename(path)


# ===== 2026-10-25：原文件名（「我 → 我的文件」显示的是微信临时名） =====
# 现场：/api/my_files 列出的是 tmp_617c7e76….pdf 这种名字。根因是**上传** ——
# 小程序 `wx.uploadFile` 的 multipart 文件名取自「临时路径的 basename」，微信把它变成
# `tmp_<40~64 位十六进制>.<ext>`（真机实测），而 `files.original_name` 直接存了这个值。
# 真正对顾客有意义的名字记录在 `order_files.file_name`（提交订单时客户端把自己选的文件名
# 带上来）。四条落地（缺一不可）：
#   ① 客户端在 /api/upload 表单里带真实文件名 `file_name`（小程序 chooseMessageFile 的 name）；
#   ② 服务端优先用它当 `files.original_name`（`clean_original_name` 规整：basename、
#      去控制字符、限长、扩展名必须与本次上传一致；不通过就退回上传头里的名字，不拒单）；
#   ③ 存量行：`/api/my_files` 用 `order_files.file_name`（最近一次下单用过的名字）兜底显示；
#   ④ 存量行自愈：提交订单时若该行仍是临时名，按本次提交的真实名回填（同扩展名才写）。
_TEMP_UPLOAD_NAME_RE = re.compile(r"^tmp_[0-9a-fA-F]{16,}\.[A-Za-z0-9]{1,8}$")


# 打印机设备注册表 / 接单接管状态（2026-11 新增：多设备共连服务器时的唯一接管者机制）
# devices.json: { client_id: {device_name, owner_name, first_seen, last_seen} }
DEVICES_FILE = "devices.json"
# device_pin_order.json: {"order": [client_id, ...], "updated_at": <epoch 秒>, "updated_by": <openid|"">}
# 「接单设备置顶顺序」（2026-10）—— 全局共享一份，第一项就是默认选中的设备。
DEVICE_PIN_FILE = "device_pin_order.json"
# S1-06：APP/网页设备的"设备密钥"（不是 printer token）。{sha256(device_id)[:32]: {...}}
# 只存 secret 的哈希；首次登录下发一次，之后凭 secret 换 token —— 不再只凭自报 device_id。
DEVICE_SECRETS_FILE = "device_secrets.json"
# 迁移宽限：老 APP 不会带 device_secret，窗口内放行并（轮换）下发一次；窗口后强制。
# 解除条件：门店/用户手机全部 ≥ 会存 device_secret 的客户端版本后，把这里改成 0 并观察 24h。
DEVICE_SECRET_GRACE_SECONDS = 14 * 24 * 3600
_device_secrets_lock = threading.Lock()

# printer_claim.json: { active_client_id, owner_name, claimed_at } — 当前启用「接单」的设备
CLAIM_FILE = "printer_claim.json"

# ── 测试/联调设备的识别（2026-10）─────────────────────────────────────────────
# 联调与部署冒烟脚本会以固定前缀注册设备。历史上它们直连生产，把 48 台 debug-* /
# socketio-debug-* 灌进了生产 devices.json，授权页一屏全是"测试设备"、还留着僵尸接单记录。
# 真机的 client_id 形态是 "<计算机名>-<8~12 位十六进制>"，下面这些是脚本自造的名字，不会撞车。
# 识别出来后：① 列表接口默认隐藏（附 hidden_test_devices 计数，页面可提示）；
# ② 定时任务把**离线**的它们连同接单记录一起清掉（在线的不动，避免打断正在跑的机器）；
# ③ 授权页有「清理测试设备」按钮（先 dry-run 预览再确认）。
TEST_DEVICE_PREFIXES = (
    "debug-", "socketio-debug", "deploy-check", "wscheck-",
    "fallback-", "staging-", "test-device", "pc-test", "PRODTEST",
)
TEST_DEVICE_IDS = {"debug", "test"}


def is_test_device_id(client_id: str) -> bool:
    """是否像测试/联调脚本注册的设备（只认明确前缀，避免误伤真机）。"""
    cid = (client_id or "").strip()
    if not cid:
        return False
    return cid in TEST_DEVICE_IDS or cid.startswith(TEST_DEVICE_PREFIXES)


def _delete_devices(client_ids, reason: str = "") -> list[str]:
    """批量删除设备并清掉它们的接单记录（返回真正删掉的 id 列表）。"""
    ids = [c for c in dict.fromkeys(client_ids or []) if c]
    if not ids:
        return []
    devices = load_devices()
    removed = [c for c in ids if devices.pop(c, None) is not None]
    if removed:
        save_devices(devices)
    cleared = []
    with _claim_lock:
        claim = _load_claim_impl()
        claiming = claim.get("claiming_devices")
        if isinstance(claiming, dict):
            for c in ids:
                if claiming.pop(c, None) is not None:
                    cleared.append(c)
            if cleared:
                _save_claim_impl(claim)
    if removed or cleared:
        broadcast_printer_state()
        print(f"[DEV] 清理设备 {len(removed)} 台（{reason}）"
              f"{f'，同时清空 {len(cleared)} 条接单记录' if cleared else ''}: {removed[:8]}")
    return removed

# 默认保留时间：7 天
DEFAULT_RETENTION = {"days": 7, "hours": 0}

# ===== S1-03（D-6 / D-7 已拍板）：客户保留模式 =====
# `-1` = 打印完成后立即从服务器删除；`0` = 遵从管理员在「服务器存储」里的当前设置。
# 正数小时仍保留给旧版客户端，并夹到 1..MAX_RETENTION_HOURS。
MAX_RETENTION_HOURS = 168
IMMEDIATE_DELETE_RETENTION_HOURS = -1
DEFAULT_FILE_RETENTION_HOURS = 0
RETENTION_CHOICES_HOURS = (IMMEDIATE_DELETE_RETENTION_HOURS, 0)


# -------- 防滥用 / DDoS 防护阈值 --------
# 管理员/超管可通过 /api/admin/security 查看和调整，持久化到 uploads/security_config.json，
# 运行中保存立即生效（无需重启）。0 表示关闭对应检查。各项说明：
#   - user_quota_mb           每用户累计文件配额（MB），超限拒绝上传（防存储型 DDoS）
#   - disk_min_free_mb        磁盘剩余空间守卫（MB），低于阈值拒绝上传
#   - queued_timeout_hours    排队子任务超时淘汰（小时），释放被 queued 订单钉住的磁盘文件
#   - upload_rate_limit       每用户每分钟上传次数上限
#   - submit_order_rate_limit 每用户每分钟提交订单次数上限
#   - device_login_rate_limit 每 IP / 每设备每小时设备登录次数上限
#   - redeem_rate_limit       每用户每分钟密钥兑换次数上限
#   - log_report_rate_limit   每 IP 每分钟日志上报条数上限
SECURITY_CONFIG_FILE = os.path.join(UPLOAD_DIR, "security_config.json")

DEFAULT_SECURITY = {
    "user_quota_mb": 2048,
    # 本机「提交云端订单」的上传配额（按设备独立统计；与 user_quota_mb 分开，
    # 否则所有本地设备共用一份 openid='local' 配额互相挤占）。
    "publisher_quota_mb": 2048,
    "disk_min_free_mb": 5120,
    "queued_timeout_hours": 24,
    "upload_rate_limit": 20,
    "submit_order_rate_limit": 20,
    "device_login_rate_limit": 20,
    "redeem_rate_limit": 10,
    "log_report_rate_limit": 30,
}

# 每项允许范围 (min, max)，POST 保存时校验（0 是否允许见 DEFAULT_SECURITY 注释）
SECURITY_RANGES = {
    "user_quota_mb": (0, 102400),
    "publisher_quota_mb": (0, 102400),
    "disk_min_free_mb": (0, 102400),
    "queued_timeout_hours": (0, 720),
    "upload_rate_limit": (1, 600),
    "submit_order_rate_limit": (1, 600),
    "device_login_rate_limit": (1, 600),
    "redeem_rate_limit": (1, 600),
    "log_report_rate_limit": (1, 600),
}

_SECURITY = dict(DEFAULT_SECURITY)


# 模块加载即读取已保存的配置（若无则用默认值）
_SECURITY = load_security_config()

# -------- 「最近订单」条数（2026-11）--------
# 管理端「最近 N 条订单」卡片显示多少条：默认 10，超管可在 1..100 之间调整。
# 与防滥用阈值同款持久化（uploads/recent_orders_config.json：启动载入内存副本、保存即时生效），
# 但**写权限只给超管**（见 /api/admin/recent_orders_limit；判据是 SUPER_ADMIN_OPENID，
# 不是 compute_role —— compute_role 会把超管折叠成 "admin"，照抄 /api/admin/security 会让谁都改得动）。
RECENT_ORDERS_CONFIG_FILE = os.path.join(UPLOAD_DIR, "recent_orders_config.json")
DEFAULT_RECENT_ORDERS_LIMIT = 10
RECENT_ORDERS_LIMIT_RANGE = (1, 100)
# 2026-11：翻页模式只接受这几档每页条数（与结算页/前端下拉框对齐，避免任意值把响应撑大）
RECENT_ORDERS_PER_PAGE_CHOICES = (10, 20, 50, 100)
_RECENT_ORDERS_LIMIT = DEFAULT_RECENT_ORDERS_LIMIT


# 模块加载即读取已保存的条数（若无/损坏则用默认值）
_RECENT_ORDERS_LIMIT = load_recent_orders_config()

# 已知扩展名 → 子目录映射
EXT_DIR_MAP = {
    "pdf": "pdf", "doc": "doc", "docx": "docx", "xls": "xls", "xlsx": "xlsx",
    "wps": "wps", "et": "et", "rtf": "rtf",
    "ppt": "ppt", "pptx": "pptx", "txt": "txt", "csv": "csv",
    "png": "png", "jpg": "jpg", "jpeg": "jpg", "gif": "gif", "bmp": "bmp",
    "webp": "webp", "tiff": "tiff", "tif": "tiff", "svg": "svg",
    "zip": "zip", "rar": "rar", "7z": "7z",
}


# -------- 全局数据库锁与独立连接（供后台线程和加锁事务使用）--------
db_lock = threading.Lock()

# -------- MD5 索引文件锁（P2-5）：load/save 均需持锁，防并发读写损坏索引 --------
_md5_index_lock = threading.Lock()

# -------- 内存限速器（P1-6；S1-08 改造）--------
# 滑动窗口 {key_hash: {"ts": [timestamp, ...], "win": 窗口秒数}}。
# 注意：内存计数仅对单 worker 生效，生产环境多 worker / 多实例时需要在 nginx 层再加
# IP 维度限速（S0-01 已加）。
#
# S1-08 改造（docs/安全加固修复计划_2026-10-23.md §S1-08 / R8）——原来有三个洞：
#   ① **无界增长**：`defaultdict(list)` 永不删 key，任何"带随机后缀"的参数（device_id、
#      file_id、openid）都能让字典无限涨（R8 的内存增长面）；
#   ② **key 是原串**：一个 1 MB 的 device_id 直接成为 key（S0-03 已在调用侧用
#      sha256 截断，这里再统一兜一层，避免下一个入口又忘了）；
#   ③ **无清扫**：过期时间戳只在被再次访问时才清理，冷 key 永久占内存。
# 现在：key 一律 sha256[:16]；容量上限 50k（超了先清过期、再按插入顺序淘汰最旧）；
# 每 60 秒做一次全量清扫（摊薄成本，不在每次请求里扫全表）。
_RATE_LIMIT_MAX_KEYS = 50000
_RATE_LIMIT_SWEEP_INTERVAL = 60.0
_rate_limits = OrderedDict()
_rate_limits_lock = threading.Lock()
_rate_limits_last_sweep = [0.0]
_rate_limits_stats = {"sweeps": 0, "evicted": 0, "rejected": 0}


# 页数分析惰性触发防抖：file_id → 最近一次主动推送时间戳
# （前端 /api/file_page 轮询时，若打印机在线且文件未分析，可主动补推；
#   30s 防抖避免每 2s 轮询刷爆分析请求，也避免补推 + 轮询双重推送）
_last_page_analysis_push = {}
_last_page_analysis_push_lock = threading.Lock()
# 页数分析推送目标记录（file_id → {"sid": …, "client_id": …}）：
#   · sid       供取消分析时精确转发（to=sid）
#   · client_id 供 page_count_result 的**归属判定**（🔴-D3）——sid 会随重连变化，
#     设备分析到一半断线重连后仍应能回报，故判据取 client_id
_analysis_push_sid = {}

# 回报页数的上限（🔴-D3）：页数是计费输入（calculate_price × 份数 + 父订单回溯重算），
# 离谱数值会炸掉价格。真机最大作业量远低于此值（A3 图纸/合订本量级也在千页内）。
MAX_REPORTED_PAGES = 20000

# ===== S0-04：无上限输入一族的边界（R5/R6/R8/DS-20/DS-21）=====
# 1 MB JSON 能塞进的元素数远大于任何真实业务（最大单通常十几份），超限一律 400。
MAX_ORDER_FILES = 20          # /api/submit_order 的 files 数组上限
MAX_PAGE_RANGE_LEN = 200      # 单条页码范围字符串上限（库里另有 500 字符截断兜底）
MAX_ECHO_FILES = 50           # submit_order 响应回显的子任务上限（超出只给 files_total/files_omitted）
MAX_EVENT_TASK_IDS = 100      # SocketIO 事件的 task_ids 上限

# ===== S0-05（D-2 已拍板：永久拒绝，不做开关）=====
# 这些类型在店铺机的转换/浏览器管线里可执行脚本或读本机文件 ⇒ 顾客文件可读
# file:///…/print_config.json 并把全站 printer token 外发（DS-01）。
DANGEROUS_UPLOAD_EXTS = frozenset({"html", "htm", "shtml", "xhtml", "svg", "js", "mjs"})

# ===== S2-03：上传类型白名单 + 魔数一致性 =====
# 与 S0-05 的 denylist 是**两层**：denylist 挡"已知危险"，白名单保证"只收认识的格式" ——
# 以后出现新花样（.svgz / .hta / .mhtml …）默认进不来，不用等有人想起来往 denylist 里补。
# 口径 = 两端客户端 supportedExts（pdf/doc/docx/txt/csv/md/图片）+ 客户端明确列为"不支持"
# 的办公格式（xls/xlsx/ppt/pptx，保留兼容，服务端不主动扩大拒绝面）。压缩包与未知类型不再收。
UPLOAD_EXT_WHITELIST = frozenset({
    "pdf", "doc", "docx", "xls", "xlsx", "ppt", "pptx", "txt", "csv", "md",
    "wps", "et", "rtf",
    "jpg", "jpeg", "png", "bmp", "gif", "webp", "tiff", "tif",
})

# 扩展名 → 允许的"真实家族"（魔数判定结果）。file 头对不上 ⇒ 改名/伪装，拒绝。
#   ole  = OLE2 复合文档（doc/xls/ppt 的经典格式）
#   zip  = OOXML 容器（docx/xlsx/pptx），本质是 zip
#   text = 无魔数，只粗判"是否二进制"（见 _looks_binary_text）
_UPLOAD_EXT_FAMILIES = {
    "pdf": ("pdf",),
    "doc": ("ole", "rtf"), "xls": ("ole",), "ppt": ("ole",),
    "wps": ("ole",), "et": ("ole",), "rtf": ("rtf", "text"),
    "docx": ("zip",), "xlsx": ("zip",), "pptx": ("zip",),
    "jpg": ("jpeg",), "jpeg": ("jpeg",), "png": ("png",), "gif": ("gif",),
    "bmp": ("bmp",), "webp": ("webp",), "tiff": ("tiff",), "tif": ("tiff",),
}
_TEXT_UPLOAD_EXTS = frozenset({"txt", "csv", "md"})

# 明确的"危险 MIME"：即便扩展名看着正常也拒绝（与 denylist 同一条链的纵深）
_DANGEROUS_MIMES = frozenset({"text/html", "application/xhtml+xml", "image/svg+xml",
                              "application/javascript", "text/javascript",
                              "application/x-javascript"})
# MIME → 家族（只用于"扩展名与 MIME 明确冲突"时拒绝；octet-stream/空值一律放行，
# 真实客户端（微信 wx.uploadFile）大量使用 application/octet-stream，不能因此误杀）
_MIME_FAMILIES = {
    "application/pdf": "pdf",
    "application/msword": "ole",
    "application/vnd.ms-excel": "ole",
    "application/vnd.ms-powerpoint": "ole",
    "application/vnd.openxmlformats-officedocument.wordprocessingml.document": "zip",
    "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet": "zip",
    "application/vnd.openxmlformats-officedocument.presentationml.presentation": "zip",
    "image/jpeg": "jpeg", "image/png": "png", "image/gif": "gif", "image/bmp": "bmp",
    "image/webp": "webp", "image/tiff": "tiff",
    "text/plain": "text", "text/csv": "text", "text/markdown": "text",
    "application/rtf": "rtf", "text/rtf": "rtf",
}

# Markdown 在 wkhtmltopdf 里被渲染成 HTML：扫描危险语法（与客户端 converter 同一份口径）
_UNSAFE_MD_PATTERNS = (
    ("<script", re.compile(r"<\s*script", re.I)),
    ("<iframe", re.compile(r"<\s*iframe", re.I)),
    ("<object", re.compile(r"<\s*object", re.I)),
    ("<embed", re.compile(r"<\s*embed", re.I)),
    ("on-event", re.compile(r"\bon[a-z]+\s*=", re.I)),
    ("data:text/html", re.compile(r"data\s*:\s*text/html", re.I)),
    ("file-url", re.compile(r"\bfile\s*:", re.I)),
    ("unc", re.compile(r"\\\\[A-Za-z0-9_.$-]+\\")),
)


# 日志脱敏（S0-06 动作 3）：把 URL 里的 token / t / key / access_token 值替换成 ***。
# requests 的异常文本与前端上报的日志都可能带完整 URL。
_SCRUB_RE = re.compile(r"([?&](?:token|t|key|access_token)=)[^&\s\"'<>]+", re.I)


class OrderRejected(Exception):
    """提交订单业务校验失败（默认返回 400）：在事务内抛出以中止并回滚。

    code / http_status 只有「提交云端订单（publisher）」路径会用到（如 403 FILE_NOT_OWNED、
    409 TARGET_NOT_CLAIMING）；移动端老路径不传，行为保持 400。
    """
    def __init__(self, message, code="", http_status=400):
        super().__init__(message)
        self.message = message
        self.code = code
        self.http_status = http_status


# ==================== 核心数据库模块：get_db / get_user_db / init_db 建表与幂等迁移。（B2 迁至 core.db） ====================
from core import db as _core_db
globals().update({_n: getattr(_core_db, _n) for _n in _core_db._EXPORT_NAMES})


# -------- 加载配置（内部默认值 + config.py 覆盖）--------
# 所有敏感信息使用占位符/空值作为内部默认值，
# 部署后通过 config.py 覆盖（config.py 已排除在 git 外）。
WECHAT_APPID = None
WECHAT_APPSECRET = None
SECRET_KEY = "fallback-dev-key-please-change-in-production"
PUBLIC_BASE_URL = "http://127.0.0.1:5000"
ADMIN_OPENIDS = set()
SUPER_ADMIN_OPENID = None
PRINTER_TOKEN = None
# S0-06：token 轮换过渡期的旧值（config.py 可选 TOKEN_PREV，窗口 ≤24h）
PRINTER_TOKEN_PREV = None
PRINTER_NAME = ""

# 订单归属默认占位名（未显式指定归属时使用通用占位，避免把真实用户名硬编码为默认值）
DEFAULT_OWNER_NAME = "张三"

# ===== S1-10（DS-10 / DS-18）：配置由**服务器侧**维护，不进程序目录、不进部署包 =====
# 生产：/etc/hn-printer/config.py（root:root 600）。程序目录里的 config.py 只作为
# 开发机/旧部署的兼容回退。这样"部署时把开发机配置覆盖到生产"在结构上不可能发生
# （部署 tar 也已经 --exclude=config.py，见 更新后端服务.txt）。
_CONFIG_PATHS = [
    os.environ.get("HN_CONFIG_PATH", "/etc/hn-printer/config.py"),
    os.path.join(os.path.dirname(os.path.abspath(__file__)), "config.py"),
]


def _load_config_module():
    """按顺序找第一个存在的配置文件并作为模块执行；都没有返回 None。"""
    import importlib.util
    for _p in _CONFIG_PATHS:
        if not _p or not os.path.exists(_p):
            continue
        try:
            _spec = importlib.util.spec_from_file_location("hn_printer_config", _p)
            _mod = importlib.util.module_from_spec(_spec)
            _spec.loader.exec_module(_mod)
            print(f"已加载配置: {_p}")
            return _mod
        except Exception as e:  # noqa: BLE001
            print(f"[WARN] 配置文件 {_p} 加载失败: {type(e).__name__}: {e}")
    return None


# ── 安装包分发（COS 下载码体系）默认值 ──────────────────────────────────
# 密钥只读（该桶 GetObject），桶私有读；**未配置时通道自动关闭**：/dl 返回
# 503，客户端回退 GitHub Release，所以这套东西可以在没配密钥前就先上线。
UPDATE_COS_SECRET_ID = ""
UPDATE_COS_SECRET_KEY = ""
UPDATE_COS_BUCKET = ""
UPDATE_COS_REGION = ""
UPDATE_COS_URL_TTL = 180
# 桶内安装包对象名模板（与 coscmd 上传时保持一致）
UPDATE_OBJECT_TEMPLATE = "h_n-printer_setup_{version}.exe"
# 换直链的服务地址：客户端只接受 https + hn-space.cn，别写内网地址
UPDATE_DL_BASE_URL = "https://hn-space.cn"
# 每日 COS 下载配额（按「发出的令牌」计；超额当日只放行 GitHub）
UPDATE_DL_DAILY_QUOTA = 30
# 推荐渠道：任何人都能直接下载，不设限
UPDATE_GITHUB_RELEASE_URL = "https://github.com/huonanwholovecomputer/h_n-printer/releases/latest"

try:
    config = _load_config_module()
    if config is None:
        raise ImportError("no config file")
    WECHAT_APPID = getattr(config, "WECHAT_APPID", WECHAT_APPID)
    WECHAT_APPSECRET = getattr(config, "WECHAT_APPSECRET", WECHAT_APPSECRET)
    SECRET_KEY = getattr(config, "SECRET_KEY", SECRET_KEY)
    PUBLIC_BASE_URL = getattr(config, "PUBLIC_BASE_URL", PUBLIC_BASE_URL)
    PRINTER_TOKEN = getattr(config, "TOKEN", PRINTER_TOKEN)
    PRINTER_TOKEN_PREV = getattr(config, "TOKEN_PREV", PRINTER_TOKEN_PREV)
    PRINTER_NAME = getattr(config, "PRINTER_NAME", PRINTER_NAME)
    ADMIN_OPENIDS = set(getattr(config, "ADMIN_OPENIDS", []))
    SUPER_ADMIN_OPENID = getattr(config, "SUPER_ADMIN_OPENID", SUPER_ADMIN_OPENID)
    UPDATE_COS_SECRET_ID = getattr(config, "UPDATE_COS_SECRET_ID", "")
    UPDATE_COS_SECRET_KEY = getattr(config, "UPDATE_COS_SECRET_KEY", "")
    UPDATE_COS_BUCKET = getattr(config, "UPDATE_COS_BUCKET", "")
    UPDATE_COS_REGION = getattr(config, "UPDATE_COS_REGION", "")
    UPDATE_COS_URL_TTL = int(getattr(config, "UPDATE_COS_URL_TTL", UPDATE_COS_URL_TTL) or 180)
    UPDATE_OBJECT_TEMPLATE = getattr(config, "UPDATE_OBJECT_TEMPLATE", UPDATE_OBJECT_TEMPLATE)
    UPDATE_DL_BASE_URL = getattr(config, "UPDATE_DL_BASE_URL", UPDATE_DL_BASE_URL)
    UPDATE_DL_DAILY_QUOTA = int(getattr(config, "UPDATE_DL_DAILY_QUOTA", UPDATE_DL_DAILY_QUOTA) or 30)
    UPDATE_GITHUB_RELEASE_URL = getattr(config, "UPDATE_GITHUB_RELEASE_URL",
                                        UPDATE_GITHUB_RELEASE_URL)
    if WECHAT_APPID and WECHAT_APPSECRET and SECRET_KEY != "fallback-dev-key-please-change-in-production":
        print("已加载 config.py 微信配置")
    else:
        print("[WARN] config.py 中缺少微信配置项（WECHAT_APPID / WECHAT_APPSECRET / SECRET_KEY），登录功能不可用")
    if ADMIN_OPENIDS:
        print(f"已加载 {len(ADMIN_OPENIDS)} 个管理员 openid")
except ImportError:
    print("[INFO] 未找到 config.py，使用内部默认配置。复制 config.py.example → config.py 后可自定义。")

# 安全策略（P2-7）：生产环境禁止使用内置默认 SECRET_KEY。
# 仅开发模式（FLASK_ENV=development 或命令行带 --debug）才允许默认 key。
_DEV_MODE = os.environ.get("FLASK_ENV") == "development" or "--debug" in " ".join(sys.argv)
if SECRET_KEY == "fallback-dev-key-please-change-in-production" and not _DEV_MODE:
    raise RuntimeError(
        "SECRET_KEY 未配置：生产环境必须在 config.py 中设置 SECRET_KEY，"
        "或设置 FLASK_ENV=development 以开发模式运行"
    )


# ==================== 核心认证模块：登录 token / 设备 token / scope 装饰器 / 角色与绑定。（B2 迁至 core.auth） ====================
from core import auth as _core_auth
globals().update({_n: getattr(_core_auth, _n) for _n in _core_auth._EXPORT_NAMES})


_AVATAR_MAX_SIZE = 2 * 1024 * 1024  # 头像大小上限 2MB（P0-2）


def _is_valid_avatar(stream):
    """校验头像文件魔数（P0-2）：仅允许 jpeg/png/webp/gif 头，读前 8 字节。
    读取后把流位置复位到 0，供后续 save 使用。"""
    head = stream.read(8)
    stream.seek(0)
    if not head:
        return False
    if head.startswith(b"\xff\xd8\xff"):            # JPEG
        return True
    if head.startswith(b"\x89PNG\r\n\x1a\n"):       # PNG
        return True
    if head[:4] == b"RIFF" and head[4:8] == b"WEBP":  # WebP (RIFF....WEBP)
        return True
    if head.startswith(b"GIF8"):                    # GIF87a / GIF89a
        return True
    return False


def compress_avatar(file_path, max_size=200):
    """压缩头像：缩放到 max_size×max_size 以内，转 JPEG 质量 80。
    返回压缩后的文件路径（可能不同于原路径，因为扩展名变为 .jpg）；
    无法处理（损坏/解压炸弹/非图片）时返回 None，由调用方删除已保存文件并拒绝（P0-2）。"""
    if not HAS_PIL:
        return file_path  # 没有 Pillow 就原样存储

    try:
        img = Image.open(file_path)
        img.load()  # 提前完整解码，尽早暴露损坏文件/解压炸弹
        # 统一为 RGB（去掉透明通道）
        if img.mode in ('RGBA', 'P'):
            img = img.convert('RGB')
        # 等比缩放到 max_size 以内
        img.thumbnail((max_size, max_size), Image.LANCZOS)
        # 输出为 JPEG
        jpg_path = os.path.splitext(file_path)[0] + '.jpg'
        img.save(jpg_path, 'JPEG', quality=80, optimize=True)
        # 如果原文件与压缩文件不同，删除原文件
        if jpg_path != file_path and os.path.exists(file_path):
            os.remove(file_path)
        return jpg_path
    except Exception as e:
        print(f"[WARN] 头像压缩失败: {e}")
        return None


# Token 签名器（依赖 SECRET_KEY，必须在配置加载之后初始化）
app.config["SECRET_KEY"] = SECRET_KEY
TOKEN_MAX_AGE = 7 * 24 * 3600  # token 有效期 7 天
# S0-07（D-3 已拍板：接受一次全员重登）：登录令牌与下载令牌**各用独立 salt**，
# 两个 serializer 不再可互换（此前同 key 同 salt ⇒ download.loads(login_token) 能成功，
# 任何一个令牌被拿到就等于拿到另一个域的权限）。
# ⚠ 换 salt 会一次性作废全部 7 天登录态与 1 小时内的旧下载 URL —— 这是必须公告的上线事件。
token_serializer = URLSafeTimedSerializer(app.config["SECRET_KEY"], salt="login-v2")

# 文件下载签名器（短时效，供打印机客户端下载文件用）
download_serializer = URLSafeTimedSerializer(app.config["SECRET_KEY"], salt="dl-v1")

# -------- 打印机客户端状态 --------
# { client_id: {"sid": socketio_sid, "heartbeat": datetime, "connected_at": datetime} }
printer_clients = {}
printer_clients_lock = threading.Lock()

# -------- 攒批模式（多任务合并翻纸）远程状态（2026-10）--------
# { client_id: {"mode": True/False/None, "busy": bool, "note": str, "updated_at": datetime} }
# 与 auto_duplex 能力同源：**以设备端为准**。本地工具连上后 + 状态每次变化时用 `stack_state`
# 事件上报，服务端只做镜像（给移动端展示）+ 转发控制指令（移动端 → 设备端），并把设备端的
# 执行结果回给移动端。mode=None = 从未上报（旧版客户端/刚接入）→ 移动端显示未知、不可远程切换。
printer_stack_state = {}
printer_stack_state_lock = threading.Lock()
# 在途的远程控制请求：{ client_id: threading.Event }；设备端回报 stack_state 时唤醒等待方
printer_stack_waiters = {}
printer_stack_results = {}
STACK_TOGGLE_WAIT_SEC = 3.0      # 移动端下发指令后等设备端回报的上限（秒）

# -------- 设备运行模式（2026-12：接单 / 仅转换 解耦）--------
# { client_id: {"accept_orders": bool, "convert_worker": bool, "pause_source": str,
#               "pause_reason": str, "pause_until": str, "updated_at": datetime} }
# accept_orders=False = 暂停接单（订单仍可提交、在后端排队；不派发/不拉取打印任务），
# convert_worker=True = 仍承接管理员文档的云端页数分析/COM 转换。
# 默认（旧客户端/未上报）accept_orders=True、convert_worker=True，保持旧行为不变。
printer_modes = {}
printer_modes_lock = threading.Lock()


# ==================== 设备服务：打印机模式、攒批远程开关、设备注册表/接管/心跳、双面能力（按队列名）、状态广播（B5 自 app.py 迁出，纯搬运）。（迁至 services.devices） ====================
from services import devices as _svc_devices
globals().update({_n: getattr(_svc_devices, _n) for _n in _svc_devices._EXPORT_NAMES})


# -------- 云端 Word 转换引擎（2026-10-26 晚定稿：隐式规则，没有开关/镜像）--------
# 云端 .doc/.docx 默认强制 LibreOffice（S1-04，不执行宏）。**唯一例外**：该子任务是
# 「管理员自打」（orders.is_admin_print）**且**文件由管理员上传（files/orders 的 openid
# 属于 admin / super_admin）⇒ 设备端允许 Word/WPS COM（仍带宏/弹窗/外链硬化）。
# 用户口径：「管理员直接默认不强制使用 LO 即可，普通用户必须强制使用 LO」——
# 判定本体在设备端 `printer_config.cloud_word_com_allowed()`，服务端只负责如实下发
# `is_admin_print` + `uploader_is_admin` 两个位；不再有策略镜像 / 远程切换端点。
# ⚠ 光看 is_admin_print 不够：它是可变的业务列（人工类型订正 / 机位勾选 / print_success
#   都会改写），顾客上传的文件一旦被订正成"自打"，就会把顾客内容送进 COM。内容归属只看
#   上传者 ⇒ 第二道位 uploader_is_admin 必须同时成立。


# -------- 攒批模式「期望状态」（2026-11：离线也能先记下来，设备上线自动应用）--------
# 现场口径：设备离线时移动端点攒批开关，原先直接拒绝；现在改成"记下期望，等它上线照办"。
# 存 uploads/stack_intent.json：{client_id: {"enable": bool, "by": str, "by_role": str,
#   "ts": "YYYY-MM-DD HH:MM:SS", "applied": bool}}；启动载入内存副本，写盘原子（临时文件 + os.replace）。
# 语义：**期望**（人想让它变成什么），不是实际状态 —— 实际状态永远以设备端 `stack_state` 上报为准
#   （printer_stack_state 只是镜像）。设备上线后第一次上报时比对：一致 → 清期望不下发；
#   不一致 → 下发 set_stack_mode（reason=offline_intent）；设备忙/拒绝 → 保留期望，下次上线再试。
STACK_INTENT_FILE = os.path.join(UPLOAD_DIR, "stack_intent.json")
_stack_intent_lock = threading.RLock()
_stack_intent = {}
# 下发去重 + 重试冷却：{client_id: {"enable": bool, "at": datetime, "count": int}}
# 用来打断「设备拒绝 → 再回报 stack_state → 又比对不一致 → 再下发」这条死循环。
# 2026-11 口径变更：不再是「每次上线最多试一次」（那样设备端升级前/偶发拒绝就永远不重试），
# 改成**可重试**：期望仍在、设备空闲、仍不一致时，距上次下发超过
# STACK_INTENT_RETRY_COOLDOWN_SEC 秒就再发一次；设备接受（mode == 期望）即清期望。
# 设备重连（on_connect）时清空该设备的记录 ⇒ 上线立刻可以再试一次（不等冷却）。
_stack_intent_dispatched = {}
# 两次自动下发之间的最小间隔（秒）：防抖（设备反复回报 state 时不至于刷屏）+ 给设备端留
# 出「拒绝并回报原因」的时间窗。设备端每次拒绝后仍保留期望，只是要等冷却结束再试。
STACK_INTENT_RETRY_COOLDOWN_SEC = 20


# 模块加载即读取已保存的期望（若无则空字典，不打印噪音）
_stack_intent = load_stack_intent()


# 推送后等待反馈的任务: { order_id: {"pushed_at": datetime, "client_id": str} }

pushed_tasks = {}
pushed_tasks_lock = threading.Lock()

CLIENT_HEARTBEAT_TIMEOUT = 90    # 心跳超时秒数（超过此值视为离线）
PRINT_FEEDBACK_TIMEOUT = 180     # 打印反馈超时秒数（3 分钟，断线回滚兜底）
ACCEPT_WAIT_TIMEOUT = 600        # 推送后未被 accept 的任务（打印机端等待用户确认）：超过该时长停止计时，但不判失败（任务保持等待，由孤儿回收+重推兜底）
# 断线未知超时秒数（30 分钟）：客户端断线后任务置 offline_unknown，等待原客户端重连回报；
# 超时仍未解决 → 保守标记 failed（方案 B：不重复打印，用户可手动重发）
OFFLINE_UNKNOWN_TIMEOUT = 1800
# 预约单「下载不动」的判定（🔴14）：push 时写过 locked_at，但客户端心跳还在、进度早就不动。
# 设备连着网却永远传不完时，子任务会挂在 downloading 上——既不打印也不失败、零日志。
# 30 分钟没刷新 locked_at ⇒ 回退 scheduled 重下（重下是幂等的，不会重复出纸）。
DOWNLOAD_STALL_TIMEOUT = 1800
# 预约单「冻结」的自愈上限（🔴13）：文件迟迟没到齐 ⇒ schedule_frozen=1、scheduled_at=''，
# 而唯一的解冻点是 file_ready；该事件可能永远不再来（设备掉线/上传失败），订单就永久冻结。
# 冻结超过该时长：全就绪就解冻重排，否则把没就绪的那几份标 timeout，让订单有结论。
FROZEN_STUCK_TIMEOUT = 1800


# ==================== 打印机设备注册表 + 接单接管（多设备唯一接管者） ====================
# 需求背景：多台设备可同时连接同一台服务器，但只有「启用接单」的那一台能接收订单。
#   · devices.json 持久化每台设备的计算机名 / 所有者 / 首末次在线时间（跨重启保留）；
#   · printer_claim.json 持久化当前「接单」设备（谁启用了接单），重启后端不丢失。
_devices_lock = threading.Lock()
_claim_lock = threading.Lock()

# ==================== 小 JSON 文件的进程内读取缓存（S2-01）====================
# 背景：devices.json / printer_claim.json / pricing.json 都是"每个请求都读一遍再 json.loads"
# 的小文件，而命中它们的路径全是高频的 —— 心跳 / printer_state 广播（每次广播遍历全部设备）、
# 设备列表、接单状态、**每一笔计价**。文件不大，但磁盘 IO + 解析被放大成每秒数百次，
# 且都发生在持有业务锁的调用方附近。
#
# 判据：文件内容的"指纹" = (st_mtime_ns, st_size, st_ino)。带 inode 是刻意的 ——
# 本仓所有写盘都走"临时文件 + os.replace"，换的是 inode，所以哪怕 mtime 精度粗、
# 同一秒内改两次，也不会被误判成"没变"。
_devices_cache = {"sig": None, "data": None}
_claim_cache = {"sig": None, "data": None}


# ── 打印机能力：自动双面（2026-10）──────────────────────────────────────────
# 需求背景：现场有「不支持自动双面、只有手动双面」的旧机型（HP LaserJet 1018/1020/1022），
# 它们靠驱动弹「双面打印说明」框指挥用户翻纸，机器本身没有双面器。程序过去一律假设
# 「打印机支持自动双面」，在这种机器上会**静默打成单面却报成功**（客户付双面的钱、店里
# 出双倍纸）。所以能力必须显式收集、随设备上报、并让下游（移动端禁用无障碍打印）能看到。
#
# 判定分两层，且**人工盖章优先、不可被自动探测覆盖**：
#   · probe_*  —— 本地打印工具探测上报（DeviceCapabilities(DC_DUPLEX) + DEVMODE 合并回读
#                 是否被驱动改回 SIMPLEX），下一次探测可以刷新它；
#   · manual_* —— 人工确认的结论（授权页「自动双面」下拉 / 本地工具勾选），只有再人工改
#                 才会变。**刻意不让探测覆盖人工**：这类 HP 驱动会把「手动双面」也算进双面
#                 能力（DC_DUPLEX 可能报 1），"有没有双面器"这个事实只有人能盖章确认。
# 解析优先级 manual > probe > unknown（不设"设备名/驱动名预设库"作为判据：队列名用户可改、
# 驱动名随版本变，预设只能当提示，放在本地工具侧，不进服务端判定链路）。


# 一台设备最多记多少个打印队列（防脏客户端把 devices.json 塞爆）。超出按 seen_at 淘汰最旧。
_PRINTER_QUEUES_MAX = 16


# ── 接单设备置顶顺序（2026-10）──────────────────────────────────────────────
# 需求：设备列表原先按「在线优先」排；用户可以把某台设备**置顶**，置顶后它成为默认选中的
# 设备（不管在不在线），多台置顶时还能再排优先级。顺序存服务端、全局共享（小程序与 APP
# 同一份），只有 admin / super_admin 能改。
#
# 为什么单独一个文件而不是塞进 devices.json：顺序是一份**有序列表**，而 devices.json 是字典
# —— 键顺序会被其它写盘路径（load_devices/save_devices 的读-改-写）与 JSON 序列化打乱；
# 而且它与注册表的生命周期不同（设备被删/改名不该连带把顺序清掉）。
# 结构：{"order": [client_id, ...], "updated_at": <epoch 秒>, "updated_by": <openid 或 "">}
# fail-open：文件缺失/损坏/结构不对一律当空列表 —— 这只是「默认选中哪台」的偏好，读不出来就
# 退回「在线优先」的老口径，绝不让公开的设备列表接口 500。
DEVICE_PIN_MAX = 50         # 置顶列表上限（单次提交也按它截断）
DEVICE_PIN_CID_MAXLEN = 64  # 单个 client_id 的最大长度（与 /api/printer/bind_owner 同口径）
_device_pin_lock = threading.Lock()
_device_pin_cache = {"sig": None, "data": None}


# -------- S1-06：会话可吊销（jti/ver + users.token_version，60s 缓存避免每请求打库）--------
TOKEN_VERSION_CACHE_TTL = 60
_token_version_cache = {}
_token_version_lock = threading.Lock()


# ===== S1-01：per-device token（DS-02 根治 / R7）=====
# 现状：全站只有 config.py 里的**一个** TOKEN —— 泄露一次就要全站轮换、无法单独吊销某台
# 设备、也无法区分"这台设备能做什么"。现在每台设备在 devices.json 里各有一条：
#   token_hash / scopes / token_issued_at / revoked_at / label（**只存哈希**，明文只在
#   签发响应里出现一次）。
# 迁移窗口：全局 TOKEN 继续被接受（`legacy=True`，映射成 print+admin 全部 scope），
# 等两台门店都换成本机 token 后再把它降权/删除（见 docs/安全加固修复计划 §S1-01）。
_PRINTER_SCOPES = ("print", "admin")
_DEFAULT_DEVICE_SCOPES = ("print", "admin")   # 门店机既要拉单/回报，也要看统计/订正


# ==================== 「提交云端订单」身份（2026-12-07） ====================
# 本地打印工具向任意接单设备下单，走 /api/publisher/*。**不引入微信登录**：身份 = 本机
# 设备 token（scope 含 admin）+ 设备绑定所有者；建出来的单是内部单
# （openid='local' / source='local' / is_admin_print=1）。设备 token 本来就能读订单/改状态，
# 增加「建内部单」不是权限跃迁（设计文档 ADR-01）。


# ==================== 价格与页数计费服务：算价 / 封面与末尾空白页折算 / 覆盖率 / 补算。（B2 迁至 services.pricing） ====================
from services import pricing as _svc_pricing
globals().update({_n: getattr(_svc_pricing, _n) for _n in _svc_pricing._EXPORT_NAMES})


# 多打印机负载均衡（P2-12）：轮询选择客户端，避免总推给 active_clients[0] 造成负载不均
_client_round_robin_idx = 0
_client_round_robin_lock = threading.Lock()


# ==================== 文件页数分析（统计基础）====================


# 2026-12：Markdown 转换引擎（order_files.md_engine / 预览按 engine 隔离）。
# 取值与本地 converter.MD_ENGINES 一致；"" = 未指定（旧数据/旧客户端，按 auto）。
MD_ENGINE_CHOICES = ("", "auto", "wkhtmltopdf", "browser", "pandoc")
MD_PREVIEW_ENGINES = ("wkhtmltopdf", "browser", "pandoc")
_MD_EXT_SET = (".md", ".markdown", ".mdown", ".mkd")
_MD_ENGINE_ORDER = ("auto", "wkhtmltopdf", "browser", "pandoc")


def normalize_md_engine(raw) -> str:
    """Markdown 引擎白名单归一：非法值一律 ""（按 auto / 跟随本机默认）。"""
    e = str(raw or "").strip().lower()
    return e if e in MD_ENGINE_CHOICES else ""


def _is_md_ext(ext_or_name) -> bool:
    s = str(ext_or_name or "").lower()
    ext = s if s.startswith(".") else os.path.splitext(s)[1]
    return ext in _MD_EXT_SET


def _preview_engine(param) -> str:
    """预览缓存的 engine 隔离键：只有 wkhtmltopdf/browser/pandoc 才隔离，auto/空走旧路径。"""
    e = str(param or "").strip().lower()
    return e if e in MD_PREVIEW_ENGINES else ""


def _parse_md_engines_report(raw):
    """解析设备上报的可用 Markdown 引擎（查询串逗号分隔 / 列表）；未上报返回 None。"""
    if raw is None:
        return None
    if isinstance(raw, str):
        items = {x.strip().lower() for x in raw.split(",") if x.strip()}
    elif isinstance(raw, (list, tuple, set)):
        items = {str(x).strip().lower() for x in raw if str(x).strip()}
    else:
        return None
    out = [v for v in _MD_ENGINE_ORDER if v in items]
    return out or ["auto"]


def _md_engines_of(client_id: str) -> list[str]:
    """某设备上报的可用 Markdown 引擎；未上报的老客户端默认 ["auto"]。"""
    entry = get_device_entry(client_id) or {}
    raw = entry.get("md_engines")
    parsed = _parse_md_engines_report(raw if raw is not None else "auto")
    return parsed or ["auto"]


# ==================== 页数分析服务：页数读取 / 页码区间计数 / 分析请求推送与取消。（B2 迁至 services.page_analysis） ====================
from services import page_analysis as _svc_page_analysis
globals().update({_n: getattr(_svc_page_analysis, _n) for _n in _svc_page_analysis._EXPORT_NAMES})


# ==================== 数据库 ====================


# ==================== 订单号生成 ====================


# ==================== 订单号生成（内部函数）====================

_ORDER_COUNTER_LOCK = threading.Lock()
ORDER_COUNTER_FILE = os.path.join(UPLOAD_DIR, "order_counter.json")


# ==================== 订单服务：订单号/幂等去重、状态聚合与超时清理、下单核心 _create_order_core、取消核心、订单视图（B6 自 app.py 迁出，纯搬运）。（迁至 services.orders） ====================
from services import orders as _svc_orders
globals().update({_n: getattr(_svc_orders, _n) for _n in _svc_orders._EXPORT_NAMES})


# ==================== 价格计算 ====================

# ---- 「封面单独打印」/「排除末尾空白页」的同口径工具（2026-11-02 用户需求） ----
# 口径唯一来源：local_print_tool/manual_duplex.py 的 split_simplex_runs / charge_units。
# 单面页各占一张纸（背面留空），其余页两页一张纸；双面段页数为奇数时末页按单面计费。
# 后端 / 小程序 / APP / 本地工具必须算出**同一个张数与金额**，改这里先改口径文档。

_SIMPLEX_MAX_CHARS = 500


_paper_prices_cache = {"sig": None, "data": None}
_paper_prices_lock = threading.Lock()


# ==================== 订单状态聚合 ====================

# 状态优先级：超时/失败 > 打印中/排队中 > 已完成 > 被打回 > 已取消
# 用于把多个子任务 (order_files) 的状态聚合为父订单 (orders) 的状态
# 2026-11：新增 "timeout"（超时）—— 与 failed 同列（优先级 9），结算口径里也按失败处理，
# 但**不**进 NO_LONGER_PRINTABLE_STATUSES：设备迟到的 print_success 仍能把它救回 sent。
_STATUS_PRIORITY = {"timeout": 9, "failed": 9, "printing": 8, "waiting": 7, "accepted": 6,
                    "downloading": 5, "offline_unknown": 5, "scheduled": 4, "queued": 4,
                    "sent": 3, "abandoned": 2, "rejected": 1, "canceled": 0}

# 「超时」状态（2026-11）：设备已确认但迟迟不回报 / 断线未回报 / 排队过期 —— 判定为
# "这一单不会再有结果了"，与 failed 一样是终态（结算里算失败、不再参与推送与排队）。
# ⚠ 但**不是** NO_LONGER_PRINTABLE_STATUSES：设备是最终裁决者，迟到的 print_success
#   仍按 on_print_success 的白名单把它救回 sent（现场：断线恢复后补打成功的那单）。
TIMEOUT_STATUS = "timeout"


# 「这单不该再有纸出来」的终态（2026-10-18 审查 🔴 的统一判据 = 「云端不要再主动让它打印」）。
# 人工订正成这三种状态后：① 必须通知设备端停止/丢弃在飞队列（admin_order_status →
# _notify_order_no_longer_printable）；② 预约单到点也不许开始打印（start_printing）。
# ⚠ 这三态**不是**对设备的最终裁决（2026-10-18 用户口径）：设备若仍把纸打出来并如实回报成功
# （典型是它当时离线、没收到通知），云端按回报记 sent —— 见 on_print_success 的白名单与日志。
# failed 刻意不在本常量里：它同样可以被设备迟到的成功回报救回（2026-09 的既有决定）。
NO_LONGER_PRINTABLE_STATUSES = ("canceled", "abandoned", "rejected")


CANCELED_BY_USER_REASON = "用户取消了该订单"


# 「页数只能靠本地打印工具数」的类型 —— 与两端前端 `PAGE_COUNT_LOCAL_EXTS`
# （mobile_apps/h_n_print/pages/index/index.js、mobile_apps/android_app/www/print.js）
# 是同一份清单，改一处必须同步三处。
# 这些类型服务端数不了页：上传时 page_count=0，提交时只能按 1 页兜底，
# 所以在 page_count_verified=0 期间金额一定是临时价。
# 反过来，图片（恒 1 页）与 PDF（服务端 pypdf 直接数）的页数**上传时就定了**，
# verified=0 只表示"没经过设备回报"，不是"页数是猜的"。
PRICE_PENDING_LOCAL_EXTS = ("doc", "docx", "md", "txt", "csv", "xls", "xlsx", "wps", "et", "rtf",
                            "ppt", "pptx")


# ==================== 原子任务领取 ====================

# 站点能力过滤（D1）：未在 stations 表注册的客户端 = 旧行为，一律不过滤。
# 值表必须与 local_print_tool/station/job_runner.py 的 _DUPLEX_UNSUPPORTED 一致。
_DUPLEX_UNSUPPORTED_VALUES = ("on", "true", "1", "auto", "manual", "long-edge", "short-edge",
                              "long_edge", "short_edge", "duplex")


# ==================== 派发服务：原子领取、待处理/预约订单扫描、推送与保活、超时与孤儿/滞留恢复（B6 自 app.py 迁出，纯搬运）。（迁至 services.dispatch） ====================
from services import dispatch as _svc_dispatch
globals().update({_n: getattr(_svc_dispatch, _n) for _n in _svc_dispatch._EXPORT_NAMES})


# ==================== 定时任务：扫描并推送打印任务 ====================


_wait_throttle = _WaitThrottle()


# ── 预约单 start_print 兜底推送的节流状态（2026-11-10 现场 HN20261110-0005）──────────
# 症状：一张预约单到点后每 30 秒收到一次「开始打印指令」，却一次也没打出来，日志刷到几百行。
# 根因链（三段都真实存在，改任何一段都要一起看）：
#   ① 本机是手动双面机型（HP LaserJet 1020）。预约单到点命中 `_hold_for_manual_duplex()`
#      后**故意挂起**（顾客按双面付了钱，没人翻纸就不能打），并结束自己的预约状态机；
#   ② 服务端这边子任务仍是 waiting、scheduled_at 已过、未冻结 ⇒ 每 30 秒发一次兜底 start_print；
#   ③ 设备端状态机已结束 ⇒ 收到只记一行「收到开始打印指令」就丢弃。于是**指令永远无效、推送永远不停**
#      —— 现场看上去就是「开始打印指令失效」，其实是一直在被重发。
# 设备端目前**没有**「我挂起了，别再发」的回执通道（新增要动协议 + 双端版本兼容），
# 所以服务端按次数退避：前 10 次（≈5 分钟）保持 30 秒节奏（覆盖设备重启/时钟偏差的兜底），
# 之后每 10 分钟一次，到上限就停发并只打一行日志。订单仍是 waiting ⇒ 人工点「开始打印」照常能打、
# 打完照常回报成功（设备是最终裁决者）。**别改成「到点一次就把子任务判失败」**：那会让一张
# 只是等人翻纸的单子变成「打印失败」，顾客要重下单。
_START_PRINT_FAST_LIMIT = 10        # 前 10 次保持 30 秒节奏
_START_PRINT_SLOW_GAP = 600         # 之后每 10 分钟一次
_START_PRINT_MAX = 16               # 一共最多 16 次（≈ 5 分钟 + 100 分钟）
_start_print_attempts = {}          # of_id -> {"n": int, "last": float, "stopped": bool}
_start_print_lock = threading.Lock()


# 🔴-A5：printing 任务的硬上限。设备仍在线时先把 5 分钟回退窗口放宽到这个时长，
# 超过它才认定「在线但卡死」并回退 queued（见 recover_orphaned_printing_tasks）。
_ORPHAN_ONLINE_GRACE_MIN = 30


# ==================== SocketIO 事件 ====================


# ==================== Socket.IO 事件处理：连接/心跳/打印回执/页数回报/攒批状态/日志拉取等（B7 自 app.py 迁出，纯搬运）。（迁至 realtime） ====================
import realtime as _realtime
globals().update({_n: getattr(_realtime, _n) for _n in _realtime._EXPORT_NAMES})


# ==================== 预约打印（无障碍打印的预约形式） ====================


# ── 在线设备日志收集（日志管理页发起：后端下发 request_log → 各在线设备回报本机日志）──
_collect_logs_lock = threading.Lock()
# S1-07：用 Condition 替代 `time.sleep(0.2)` 轮询 —— 设备回报即唤醒，最坏只等
# `COLLECT_MAX_WAIT` 秒（原实现可占线程 20 秒，是 R1 的直接放大器）。
_collect_cond = threading.Condition(_collect_logs_lock)
# 全局只允许一次收集在飞（第二次直接 503，不排队、不占线程）
_collect_sem = threading.Semaphore(1)
COLLECT_MAX_WAIT = 3.0
_collect_logs: dict = {}      # client_id → 设备回报的日志内容
_collect_request_id = 0       # 区分多次收集请求，防旧回报串台
# 每台设备最多回报 64KB 尾部日志（原始字节）。这里必须比 256KB 低得多：
# engineio 的 max_http_buffer_size=262144 认的是 JSON 化后的**帧字节数**，而
# python-socketio 走 ensure_ascii=True，中文一字 3 字节 → 6 字节（\uXXXX）⇒ 165KB
# 中文日志约 1MB JSON，服务端直接 `packet is too large` 拆连接（2026-12-03 现场：
# 成员B那边「一拉日志就掉线」就是这个）。设备端还会按 _LOG_JSON_MAX_BYTES 再收一次口。
_COLLECT_LOG_MAX_BYTES = 64 * 1024
_LOG_JSON_MAX_BYTES = 160 * 1024   # 单帧 JSON 预算（设备端 clip_for_json 的目标值）


# ── 按文件拉取设备日志（V2：先列文件，再按分片读）─────────────────────────
# 15MB 级的日志不可能一把拉完（单帧上限 + GUI 一次读进内存都会炸），所以协议是：
#   ① 设备端连上来时声明 log_proto=2；② 服务端 emit request_log_files 换回 log_files
#   清单；③ 服务端 emit request_log_chunk {name, offset, max_bytes} 换回 log_chunk
#   {content, next_offset, eof, size}；④ 循环到 eof 为止。
# 旧客户端（log_proto=0）收不到这两条事件，端点会回「设备端不支持按文件拉取」，
# 退回老的 collect_all 尾部收集（现在只有 64KB，不会再拆连接）。
_LOG_BROWSE_PROTO = 2
_LOG_BROWSE_WAIT = 4.0            # 单次 list/read 等设备回报的上限（秒）
_LOG_CHUNK_MAX_BYTES = 64 * 1024   # 单个分片原始字节上限（端点夹紧用）
_LOG_CHUNK_DEFAULT_BYTES = 48 * 1024
_log_browse_lock = threading.Lock()
_log_browse_cond = threading.Condition(_log_browse_lock)
_log_browse_seq = 0
_log_browse_results: dict = {}     # request_id → {"done", "data"}


# ==================== 页面分析请求（推送到本地打印工具）====================


# ==================== 认证 ====================


def login_required(f):
    """装饰器：验证 Bearer token，将 openid 注入 g.openid"""

    @wraps(f)
    def decorated(*args, **kwargs):
        auth = request.headers.get("Authorization", "")
        if not auth.startswith("Bearer "):
            return jsonify({"success": False, "message": "未登录，请先授权"}), 401
        token = auth[7:]  # "Bearer " 之后的内容
        try:
            g.openid = _load_login_token(token)
        except TokenRevoked:
            # S1-06：ver 对不上 = 该账号已"退出全部设备"
            return jsonify({"success": False, "message": "登录已失效，请重新登录"}), 401
        except SignatureExpired:
            return jsonify({"success": False, "message": "登录已过期，请重新登录"}), 401
        except BadSignature:
            return jsonify({"success": False, "message": "无效的登录凭证"}), 401
        return f(*args, **kwargs)

    return decorated


def require_printer_access(f):
    """装饰器：验证登录 + 检查非访客（需管理员或许可用户）"""

    @wraps(f)
    def decorated(*args, **kwargs):
        auth = request.headers.get("Authorization", "")
        if not auth.startswith("Bearer "):
            return jsonify({"success": False, "message": "未登录，请先授权"}), 401
        token = auth[7:]
        try:
            g.openid = _load_login_token(token)
        except TokenRevoked:
            return jsonify({"success": False, "message": "登录已失效，请重新登录"}), 401
        except SignatureExpired:
            return jsonify({"success": False, "message": "登录已过期，请重新登录"}), 401
        except BadSignature:
            return jsonify({"success": False, "message": "无效的登录凭证"}), 401

        role = compute_role(g.openid)
        if role not in ("admin", "user"):
            # 检查临时授权（temp_until > 当前时间）
            # （P2-17）时区说明：temp_until 为服务器本地时间，依赖服务器时区，
            # 部署时须配置为 Asia/Shanghai
            now_str = datetime.now().strftime("%Y-%m-%d %H:%M:%S")
            conn = get_user_db()
            row = conn.execute(
                "SELECT temp_until FROM users WHERE openid = ?", (g.openid,)
            ).fetchone()
            conn.close()
            if not row or not row["temp_until"] or row["temp_until"] <= now_str:
                return jsonify({"success": False, "message": "请先出示管理员许可"}), 403
        g.user_role = role
        return f(*args, **kwargs)

    return decorated


# ==================== API 路由 ====================


@app.before_request
def limit_json_body():
    """P2-11：JSON 请求体上限 1MB（全局 MAX_CONTENT_LENGTH=50MB 只防文件上传撑爆内存，
    JSON 接口正常数据远小于 1MB，超大 JSON 多为异常请求）。multipart 文件上传不受影响。"""
    if request.is_json:
        cl = request.content_length or 0
        if cl > 1024 * 1024:
            return jsonify({"success": False, "message": "请求体过大"}), 413


# ===== S0-04：统一错误面（R8 / DS-20）=====
@app.errorhandler(RecursionError)
def _on_recursion_error(e):
    """深嵌套 JSON（depth ≥ 1000）会抛 RecursionError —— 它不是 ValueError，
    `get_json(silent=True)` 挡不住；不处理时 Werkzeug 回 HTML 500 并打完整 traceback。
    统一回 400（fail-closed），只记一行。"""
    print(f"[BOUNDS] RecursionError {request.method} {request.path} ip={request.remote_addr}")
    return jsonify({"success": False, "message": "请求体格式不合法"}), 400


@app.errorhandler(Exception)
def _on_unhandled_exception(e):
    """兜底错误面：HTTP 异常原样放行（否则 404/403 会被改成 500）；
    其余只记**一行**结构化日志，不打印完整 traceback（traceback 会带绝对路径与内部变量）。"""
    if isinstance(e, HTTPException):
        return e
    print(f"[ERROR] {request.method} {request.path} ip={request.remote_addr} "
          f"exc={type(e).__name__}: {_redact_paths(_scrub_secret(str(e)))[:160]}")
    return jsonify({"success": False, "message": "服务器内部错误"}), 500


@app.route("/api/ping")
def ping():
    return {"msg": "pong", "status": "ok"}


# ==================== 打印机蓝图：状态/接管/模式/暂停/释放/设备管理/能力上报/攒批开关/订单视图/本地订单（B5 自 app.py 迁出，纯搬运）。（迁至 blueprints.printer_bp） ====================
from blueprints import printer_bp as _bp_printer
globals().update(_bp_printer.register_printer_blueprint(app, sys.modules[__name__]))


@app.route("/api/pricing", methods=["GET"])
def get_pricing():
    """返回打印定价配置（地点、优先级、首页费等），前端加载后与本地打印工具保持一致。"""
    pricing_path = os.path.join(os.path.dirname(os.path.abspath(__file__)), "pricing.json")
    try:
        with open(pricing_path, "r", encoding="utf-8") as f:
            pricing = json.load(f)
        return jsonify({"success": True, "pricing": pricing})
    except (FileNotFoundError, json.JSONDecodeError) as e:
        return jsonify({"success": False, "message": f"定价配置不可用: {e}"}), 500


@app.route("/api/pricing", methods=["POST"])
@require_printer_scope("admin")
def save_pricing():
    """更新打印定价配置（pricing.json，需 printer token 认证）。
    价格权威源：小程序/APP 计费显示、后端订单计价（calculate_price / submit_order）、
    本地打印工具打印首页全部从 pricing.json 读取，因此统一在此处维护。
    body: { "pricing": { ...完整 pricing.json 结构... } }（兼容直接传 pricing 对象）
    """
    token = _get_printer_token() or (request.get_json(silent=True) or {}).get("token", "")
    if not _authenticate_printer(token):
        return jsonify({"success": False, "message": "token 无效"}), 403
    data = request.get_json(silent=True) or {}
    payload = data.get("pricing", data)
    if not isinstance(payload, dict):
        return jsonify({"success": False, "message": "缺少 pricing"}), 400

    pricing_path = os.path.join(os.path.dirname(os.path.abspath(__file__)), "pricing.json")
    # 读取现有配置作为缺失字段的兜底（允许部分更新）
    try:
        with open(pricing_path, "r", encoding="utf-8") as f:
            current = json.load(f)
    except (FileNotFoundError, json.JSONDecodeError):
        current = {}

    merged = dict(current)

    # P1-4：边界钳制 + 类型校验，非法值直接 400 拒绝（不写盘）。
    # 选择性合并：标量字段按 payload 覆盖；delivery_percentages / urgency_prices 为空 dict
    # 时视为未修改（保留现有），防御前端误传空表清空服务器配置。
    try:
        for _k in ("simplex_price", "duplex_price", "cover_page_price", "pickup_address"):
            if _k in payload:
                merged[_k] = payload[_k]
        merged["simplex_price"] = max(0.01, min(99.99, float(merged.get("simplex_price", 0.2))))
        merged["duplex_price"] = max(0.01, min(99.99, float(merged.get("duplex_price", 0.3))))
        merged["cover_page_price"] = max(0.0, min(99.99, float(merged.get("cover_page_price", 0.1))))
        merged["pickup_address"] = str(merged.get("pickup_address", "") or "")[:100]
        dp = payload.get("delivery_percentages")
        if dp is not None and not isinstance(dp, dict):
            return jsonify({"success": False, "message": "delivery_percentages 格式不正确"}), 400
        if dp:
            merged["delivery_percentages"] = {
                str(k): max(0.0, min(100.0, float(v))) for k, v in dp.items()
            }
        merged["delivery_locations"] = [str(x) for x in (merged.get("delivery_locations") or list(merged.get("delivery_percentages", {}).keys()))]
        up = payload.get("urgency_prices")
        if up is not None and not isinstance(up, dict):
            return jsonify({"success": False, "message": "urgency_prices 格式不正确"}), 400
        if up:
            ordered_up = {str(k): max(0.0, min(99.99, float(v))) for k, v in up.items()}
            # 按档位业务顺序重排（低→中→高），未知档位按原顺序追加在后
            sorted_up = {lvl: ordered_up[lvl] for lvl in ("低", "中", "高") if lvl in ordered_up}
            for _k, _v in ordered_up.items():
                if _k not in sorted_up:
                    sorted_up[_k] = _v
            merged["urgency_prices"] = sorted_up
        merged["urgency_levels"] = [str(x) for x in (merged.get("urgency_levels") or list(merged.get("urgency_prices", {}).keys()))]
    except (TypeError, ValueError):
        return jsonify({"success": False, "message": "定价参数格式不正确"}), 400

    # 原子写盘：先写临时文件再替换，避免进程中断留下半个 pricing.json
    tmp_path = pricing_path + ".tmp"
    try:
        with open(tmp_path, "w", encoding="utf-8") as f:
            json.dump(merged, f, ensure_ascii=False, indent=2)
        os.replace(tmp_path, pricing_path)
    except OSError:
        try:
            if os.path.exists(tmp_path):
                os.remove(tmp_path)
        except OSError:
            pass
        return jsonify({"success": False, "message": "定价配置写入失败"}), 500

    print(f"定价配置已更新: 单面={merged['simplex_price']} 双面={merged['duplex_price']} "
          f"首页费={merged['cover_page_price']} 派送地点={len(merged['delivery_percentages'])} 个")
    return jsonify({"success": True, "message": "定价配置已更新", "pricing": merged})


# ===== S0-03：微信登录闸门（真实 IP 限速 + 有界并发 + 短超时 + 连接池）=====
# 未认证入口是"一口气打瘫全站"的首选目标：并发 /api/login 会让每个线程阻塞在微信 HTTP
# 调用上，16 个请求即占满 threads=16。三处收敛：
#   ① 每真实 IP 10 次/分（ProxyFix 之后桶才按真实 IP 分，否则全站共用一个 127.0.0.1 桶）；
#   ② 全局 BoundedSemaphore(4) **非阻塞**获取 —— 拿不到立即 503（快速失败，不排队占线程）；
#   ③ 微信调用 timeout=3 + requests.Session 连接池（原 urllib 每次新建连接、超时 10 秒）。
_WX_LOGIN_SEM = threading.BoundedSemaphore(4)
_wx_http = requests.Session()
_wx_http.mount("https://", requests.adapters.HTTPAdapter(
    pool_connections=4, pool_maxsize=8, max_retries=0))


def _my_file_item(row, display_name: str, order_item: dict, busy: bool,
                  global_hours: int) -> dict:
    """一行 files 记录 + 上下文 → 列表项（`/api/my_files` 与 `/api/file_detail` 共用）。

    两个接口必须同形状：订单卡片里的「文件列表」点开的详情弹窗要跟「我的文件」
    长得一模一样（用户 2026-11-13 原话「行为与文件管理界面一致，可复用代码逻辑」）。
    """
    own_hours = int(row["retention_hours"] or 0)
    immediate = own_hours == IMMEDIATE_DELETE_RETENTION_HOURS
    eff_hours = own_hours if own_hours > 0 else global_hours
    auto_delete_at = ""
    if not immediate and eff_hours > 0 and row["created_at"]:
        try:
            auto_delete_at = (datetime.strptime(row["created_at"], "%Y-%m-%d %H:%M:%S")
                              + timedelta(hours=eff_hours)).strftime("%Y-%m-%d %H:%M:%S")
        except (TypeError, ValueError):
            auto_delete_at = ""
    if immediate:
        retention_label = "打印完成后立即删除"
    elif eff_hours > 0:
        retention_label = (
            f"保留 {eff_hours // 24} 天"
            if eff_hours >= 24 and eff_hours % 24 == 0
            else f"保留 {eff_hours} 小时"
        )
    else:
        retention_label = "不自动删除"
    name_or_path = row["original_name"] or row["path"] or ""
    _is_md = _is_md_ext(name_or_path)
    _mtime = "0"
    try:
        _p = _resolve_files_path(row["path"]) if row["path"] else ""
        if _p and os.path.isfile(_p):
            _mtime = str(int(os.path.getmtime(_p)))
    except Exception:  # noqa: BLE001
        _mtime = "0"
    _md_engine = _latest_md_engine(row["id"], _mtime) if _is_md else ""
    # 2026-11-19 阶段二：txt/csv/md 这类服务端不会渲的类型，只要本地打印工具回传过
    # 首页缩略图也照样算「有预览」—— 判定要和 GET 的 415 闸门保持同一份语义。
    has_preview = _has_preview_for(name_or_path) or _preview_tier_exists(row["id"])
    if _is_md and not has_preview:
        has_preview = bool(_md_engine_preview_ready(row["id"], _mtime, _md_engine))
    _preview_pages = _preview_pages_hint(row["id"], name_or_path,
                                         int(row["page_count"] or 0))
    if _is_md:
        _md_pages = _md_engine_preview_pages(row["id"], _mtime, _md_engine)
        if _md_pages > 0:
            _preview_pages = _md_pages
    return {
        "file_id": row["id"],
        # 展示名：老客户端上传留下的微信临时名（tmp_<hex>.pdf）用
        # order_files.file_name（该文件最近一次下单用的名字）兜底；没有下单记录时照实回。
        "original_name": display_name,
        # 原始落库值（诊断用：想区分「这行到底存了什么」时看它）
        "stored_original_name": row["original_name"],
        "size": int(row["size"] or 0),
        "page_count": int(row["page_count"] or 0),
        "created_at": row["created_at"],
        "retention_hours": -1 if immediate else eff_hours,
        "retention_mode": "immediate" if immediate else "server",
        "retention_label": retention_label,
        "auto_delete_at": auto_delete_at,
        "in_active_order": bool(busy),
        # 2026-11：详情页需要「所属订单」与「预览图」两件事
        "order_id": int((order_item or {}).get("order_id") or 0),
        "order_number": (order_item or {}).get("order_number", "") or "",
        "has_preview": has_preview,
        # 2026-11-13：多页预览的页数（0=前端要再问 /api/file_preview/<id>/info）
        "preview_pages": _preview_pages,
        # 2026-12：Markdown 最近一次分析/渲染用的引擎（前端拼预览 URL 时带 &engine=）
        "md_engine": _md_engine,
        # 前端（小程序 <image>/APP <img>）不能带 Authorization 头 ⇒ 预览鉴权支持 ?token=，
        # 拼接方式是 `<base>/api/file_preview/<id>?token=<登录token>`，前端自己拼。
        "preview_url": (f"/api/file_preview/{row['id']}" if has_preview else ""),
    }


def _file_detail_payload(conn, row, global_hours: int) -> dict:
    """单个文件的详情项（补齐「最近一次下单用的名字/订单」「是否被活跃订单占用」）。"""
    fid = row["id"]
    active_statuses = ('queued', 'printing', 'accepted', 'reserved',
                       'scheduled', 'waiting', 'downloading')
    _sp = ",".join("?" for _ in active_statuses)
    busy = bool(conn.execute(
        f"SELECT 1 FROM order_files WHERE file_id = ? AND status IN ({_sp}) LIMIT 1",
        (fid, *active_statuses)).fetchone())
    if not busy:
        busy = bool(conn.execute(
            f"SELECT 1 FROM orders WHERE file_id = ? AND status IN ({_sp}) LIMIT 1",
            (fid, *active_statuses)).fetchone())
    name_row = conn.execute(
        "SELECT file_name FROM order_files WHERE file_id = ? AND file_name != '' "
        "ORDER BY id DESC LIMIT 1", (fid,)).fetchone()
    order_row = conn.execute(
        "SELECT of1.file_id AS fid, o.id AS oid, o.order_number AS onum "
        "FROM order_files of1 LEFT JOIN orders o ON o.id = of1.order_id "
        "WHERE of1.file_id = ? ORDER BY of1.id DESC LIMIT 1", (fid,)).fetchone()
    order_item = {}
    if order_row is not None:
        order_item = {"order_id": int(order_row["oid"] or 0),
                      "order_number": (order_row["onum"] or "").strip()}
    display = ((name_row["file_name"] or "").strip() if name_row is not None else "") \
        or row["original_name"]
    return _my_file_item(row, display, order_item, busy, global_hours)


# ==================== 文件预览图（2026-11「我的文件」详情页） ====================
#
# 需求（用户原话）：「云端保存该文件的 1024×1024 jpg 图片，需按需显示」。
# 落地口径：
#   · **懒生成**：第一次请求才渲染，结果落盘缓存到 `uploads/previews/<file_id>_<mtime>.jpg`，
#     之后直接 send_file（不动原文件、不重复解码、mtime 变了自动换新文件）；
#   · **分层尺寸 + 格式协商（2026-11-19）**：`?size=t|p|z` + `?fmt=jpeg|webp`；
#     缓存文件名带档位后缀（`<stem>_p2_p.webp`），1024/JPEG 沿用老名字所以旧缓存照样命中；
#   · 覆盖面（2026-11-13 追加「缩略图尽量显示一下」后从「图片 + PDF」扩到 Office）：
#       图片类 → PIL 直读；PDF → PyMuPDF，兜底 pdftoppm；
#       Word/Excel/PPT（doc docx xls xlsx ppt pptx）→ LibreOffice 转 PDF 再取第 1 页。
#       txt/csv/md 仍然 `has_preview=False`（纯文本没有"首页"可言，前端显示类型图标）；
#   · **能力探测而非硬依赖**：没装 soffice / PyMuPDF 的部署照样启动，只是对应类型回落 415。
#     不许为了预览图让后端起不来（预览图是锦上添花，不是启动前置条件）；
#   · **串行 + 超时 + 负缓存**：soffice 一次转换 2~5 秒、峰值内存约 200MB，本机只有 2GB
#     ⇒ 全局一把锁（同时只跑一个 soffice）、120 秒硬超时、失败结果 10 分钟内不再重试；
#   · 前端收到 415 **静默退回图标**（不是错误弹窗）；
#   · 鉴权：小程序的 <image src> 与 WebView 的 <img> 都带不了请求头 ⇒ 本端点接受
#     `Authorization: Bearer` **或** `?token=`，校验走同一个 `_load_login_token`
#     （撤销/过期/签名判据与 login_required 不分叉），并且**只放行属主或管理员**
#     （与 `/api/file/<id>` 下载同口径）。
PREVIEW_DIR = os.path.join(UPLOAD_DIR, "previews")
_PREVIEW_JPEG_QUALITY = 82                 # 1024 文本页 ≈ 91KB（q95 是 149KB，肉眼几乎无差）
_PREVIEW_WEBP_QUALITY = 80                 # PIL 编码；服务端 Pillow 没带 webp 时自动回落 JPEG
_PREVIEW_MIME = {"jpeg": "image/jpeg", "webp": "image/webp"}
_preview_caps = {}                         # {"webp": bool}：能力探测一次，别每张图都问 PIL
# 上传预热只做「小程序/APP 真正会请求的那一档」：p × jpeg/webp。
# t（结算页小图）与 z（放大）按需生成 —— 一页光栅化才几十毫秒，预热它们只会让上传更慢。
_PREVIEW_WARM_SIZES = ("p",)
_PREVIEW_WARM_FMTS = (_PREVIEW_FMT_JPEG, _PREVIEW_FMT_WEBP)
_PREVIEW_IMAGE_EXTS = (".jpg", ".jpeg", ".png", ".webp", ".bmp", ".gif", ".tif", ".tiff")
# Office 家族：必须同时落在 UPLOAD_EXT_WHITELIST 里（见本文件"上传校验"一节）
_PREVIEW_OFFICE_EXTS = (".doc", ".docx", ".wps", ".rtf", ".xls", ".xlsx", ".et", ".ppt", ".pptx")
_PREVIEW_OFFICE_TIMEOUT = 120              # 秒；soffice 卡死时不能把 gunicorn 线程一起拖住
_PREVIEW_FAIL_TTL = 600                    # 秒；同一 (file_id, mtime) 渲染失败后 10 分钟内不重试
_PREVIEW_RENDER_LOCK = threading.Lock()    # 全局串行：2GB 内存同时起两个 soffice 会打到 swap
_preview_fail_cache = {}                   # {(file_id, mtime): (过期时间戳, 失败原因)}
_soffice_path = None                       # None=还没探过；""=探过但没有；其它=可执行路径
# 2026-11-13（用户要求）：上传即把缩略图/首页预览**暂存**下来（跟着文件保留期一起删），
# 并且支持多页预览。原来只懒生成第 1 页 ⇒ 用户点开 Word 要等 2 秒、且只能看第一页。
PREVIEW_MAX_PAGES = 12                     # 上传时预生成的页数上限（更多页按需单页生成）
_PREVIEW_LOCK_GUARD = threading.Lock()
_preview_page_locks = {}
_preview_meta_index_cache = {}                   # file_id -> Lock（同一文件别并发跑两个 soffice）


def _openid_for_media() -> str:
    """媒体端点（<image src> 用）的登录判定：请求头优先，其次 ?token=。

    返回空串 = 未登录/凭证失效（过期、撤销、坏签名在这一层**不区分**，
    与 login_required 一致：不外泄失败原因）。
    """
    auth = request.headers.get("Authorization", "")
    token = auth[7:].strip() if auth.startswith("Bearer ") else ""
    if not token:
        token = (request.args.get("token") or request.args.get("access_token") or "").strip()
    if not token:
        return ""
    try:
        return _load_login_token(token)
    except Exception:  # noqa: BLE001  任何凭证异常都当未登录
        return ""


# ── 客户端回传的首页缩略图（2026-11-19 阶段二）──────────────────────────────
# 本地打印工具把文件转成 PDF 打印时顺手光栅化首页、编码成 640px WebP/JPEG 上传，
# 服务端直接落进 GET 会先查的那条缓存路径 ⇒ 从此不再自己渲染（省掉串行 soffice）。
# 纯文本 txt/csv/md 服务端**没有**「首页」这个概念，只有客户端能渲，所以这一档的
# 415 闸门放宽为「有客户端缩略图就放行」。
_PREVIEW_UPLOAD_MAX_BYTES = 512 * 1024     # 正常 7~30 KB；512 KB 只是防呆上限
# `<stem>_t.jpg` / `<stem>_p.webp`：中段是档位字母、后面直接跟扩展名。
# 老的多页缓名叫 `<stem>_p2.jpg`（中段是页号），两者只差一个字符 —— 必须用正则区分，
# 否则「第 2 页的 JPEG」会被当成 p 档。
_PREVIEW_TIER_RE = re.compile(r"_\d+_[tpz]\.(?:jpe?g|webp)$")


# 一次盘点目录 → 「哪些 file_id 有首页缩略图」的集合（按目录 mtime 缓存）。
# 2026-11-19 实测：结算明细整段刷新 2936 个子任务逐文件 glob 要 0.402 s（占整个接口 0.36 s
# 的大头，且随缓存文件数与订单量同时变慢）；改成一次 listdir 后约 1 ms。
_PREVIEW_INDEX_CACHE = {"stamp": None, "ids": frozenset()}


# 表格导出：整张表压进一页（缩略图上能看出表格形状，而不是只看到被切掉的左上角）
_CALC_ONE_PAGE_FILTER = (
    'pdf:calc_pdf_Export:{"SinglePageSheets":{"type":"boolean","value":"true"}}'
)


_SERVER_COUNT_INFLIGHT: set[str] = set()
_SERVER_COUNT_LOCK = threading.Lock()
_SERVER_COUNT_LAST_ATTEMPT: dict[str, float] = {}
_SERVER_PAGE_OFFICE_EXTS = (".doc", ".docx", ".wps", ".rtf", ".xls", ".xlsx", ".et",
                            ".ppt", ".pptx")


# ── 管理端预览（收支清算「订单明细」点文件名看首页缩略图）────────────────────────
# 页面在**本地** stats_server 上（finance/settlement.html），它只知道 printer token
# （代理出站走 X-Printer-Token），没有小程序 openid ⇒ 上面的 /api/file_preview/<id>
# 对它永远是 401。所以另开一条只认 admin scope 的入口，渲染/缓存/415 语义**完全复用**
# _preview_page_response，不写第二份：
#   · 鉴权：@require_printer_scope("admin")（内部已 _authenticate_printer，含全局 TOKEN=print+admin）
#   · 属主：不做判定（allow_any=True）—— 能拿 admin scope 就等于能看结算账；判定本身
#     对"看账的人不是下单的人"只会误杀
#   · 审计：actor="printer"（与 user 分开记，事后能看出是谁读的）
# 注意：只在 stats_server 里以 /api/local/file_preview/<id> 暴露（那条路会带上 X-Launch-Token
# 的本地闸门并原样透传二进制）；**不要**把它加进 /api/proxy 白名单 —— 那条代理只透传
# JSON 白名单字段，图片会被 _extract_proxy_body 吃成"响应格式错误"。

# ==================== 管理后台蓝图：管理员/临时授权/存储/安全/最近订单/下载码/许可/发布端（B4 自 app.py 迁出，纯搬运）。（迁至 blueprints.admin_bp） ====================
from blueprints import admin_bp as _bp_admin
globals().update(_bp_admin.register_admin_blueprint(app, sys.modules[__name__]))


# ── 本地单（openid='local'）的文件缩略图（2026-11-23 用户需求）─────────────────────
# 为什么另开一套：云端预览体系全部以 `files.id` 为键（上传=files 行、缓存=file_id 前缀、
# 清理=按 file_id 前缀），而本地单的文件**从来没有上传**，`order_files.file_id` 就是空的
# （生产库 2000+ 行）。所以上面两个端点对本地单必然 404，小程序「我」页文件详情只能写
# 「源文件只保存在店主的电脑上，云端没有副本，所以没有预览图」。
#
# 这套新端点以 **(订单号, 文件名)** 为键，与 order_files 行的身份一致：
#   · `order_files.id` 不能用 —— `/api/local_orders` 每次上报都是
#     `DELETE FROM order_files` + 重插，行 id 会变；文件名在同一单里稳定且能重复匹配。
#   · 上传：本地打印工具在渲染完本机缩略图（order_thumbs，结算页那一套）后顺手回传
#     640px WebP，键为 (订单号, 文件名, 页号)；只存一档 —— 移动端详情卡要的就是 p 档，
#     服务端不再下采样，省一层缓存与档位索引。
#   · 读取：用户 token 走 query（<image> 带不了 Authorization），鉴权/可见性口径
#     与 `/api/orders` 的默认分支**逐条对齐**（自己的单 / 管理员 / 绑定了成员的本地单）。
#   · 保留期：本地单不会被删（orders 只在极少数路径上 DELETE），所以靠上传时顺手
#     清 45 天前的订单目录 + 总量上限，别让 2000+ 单的缩略图把磁盘吃满。
LOCAL_THUMB_DIR = os.path.join(UPLOAD_DIR, "local_thumbs")
_LOCAL_THUMB_KEEP_DAYS = 45
_LOCAL_THUMB_MAX_ORDERS = 900
_LOCAL_THUMB_SAFE_RE = re.compile(r"[^0-9A-Za-z._-]")
_local_thumb_prune_lock = threading.Lock()
_local_thumb_prune_ts = 0.0


def _local_order_row(order_number: str):
    conn = get_db()
    try:
        return conn.execute(
            "SELECT id, order_number, openid, source, owner_name FROM orders WHERE order_number = ?",
            (order_number,),
        ).fetchone()
    finally:
        conn.close()


def _local_order_visible(row, openid: str) -> bool:
    """本地单的可见性：与 /api/orders 默认分支同口径（自己的 / 管理员 / 绑定成员名下的）。"""
    if row is None:
        return False
    if is_admin(openid):
        return True
    if str(row["openid"] or "") == str(openid or ""):
        return True
    try:
        bound = _get_bound_owner_name(openid)
    except Exception:  # noqa: BLE001  绑定表异常别把预览也弄挂
        bound = ""
    if bound and str(row["source"] or "") in ("", "local") \
            and str(row["owner_name"] or "") == bound:
        return True
    return False


# ==================== 认证与账户蓝图：登录/设备登录/绑定/退出/me/主题/资料/头像（B4 自 app.py 迁出，纯搬运）。（迁至 blueprints.auth_bp） ====================
from blueprints import auth_bp as _bp_auth
globals().update(_bp_auth.register_auth_blueprint(app, sys.modules[__name__]))


# ==================== 微信账号绑定（个人认证密钥） ====================

_BIND_KEY_ALPHABET = "ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789"
_BIND_DEVICE_LIMIT = 3   # 每微信账号最多绑定的设备数
_BIND_UNUSED_LIMIT = 3   # 每微信账号同时未使用的密钥数上限


_MACRO_STREAM_NAMES = frozenset({
    "vba", "macros", "_vba_project", "_vba_project_cur", "vbaproject.bin",
    "vbadata.xml", "vba project",
})


# ==================== 接单接管 / 设备授权（2026-11） ====================
# 多设备共连服务器时的唯一接管者机制：
#   · 仅「启用接单」的设备可接收订单（push / pull 均已门控到 active printer）；
#   · 启用接单时若已有其他在线设备接管 → 拒绝并告知接管者（计算机名 + 所有者）；
#   · 设备所有者绑定（计算机名 → 成员姓名）在收支清算「授权」页维护。


# ==================== 定时任务函数：许可密钥清理、测试设备清理、下载码轮换、滞留 printing 恢复、预留单清理（B7 自 app.py 迁出，纯搬运）。（迁至 scheduler_jobs） ====================
import scheduler_jobs as _scheduler_jobs
globals().update({_n: getattr(_scheduler_jobs, _n) for _n in _scheduler_jobs._EXPORT_NAMES})
register_scheduler_jobs = _scheduler_jobs.register_scheduler_jobs


def _target_openid_arg() -> str:
    """S2-09（DS-22）：管理员"查看指定用户"的目标 openid。

    优先读请求头 `X-Target-Openid`，回退 query 参数 `?openid=`（老客户端兼容）。
    换成头的原因：openid 是跨设备稳定的用户标识，放进 URL 会落进 nginx/gunicorn
    访问日志、浏览器历史与 Referer。**它本身不是凭据** —— 两个调用点（/api/orders、
    /api/admin/user_detail）在取到目标后仍各自做角色/授权校验，伪造头得不到额外数据。
    """
    val = (request.headers.get("X-Target-Openid", "") or "").strip()
    if not val:
        val = (request.args.get("openid", "") or "").strip()
    return val


# ==================== 收支清算配置（云端存储） ====================


# ==================== 财务与统计蓝图：财务配置/我的统计/管理员统计/订单状态类型人工订正（B4 自 app.py 迁出，纯搬运）。（迁至 blueprints.finance_bp） ====================
from blueprints import finance_bp as _bp_finance
globals().update(_bp_finance.register_finance_blueprint(app, sys.modules[__name__]))


# ==================== 本地订单上报（本地打印工具使用）====================


# ── 手动双面中间态（2026-11-19 用户要求）──────────────────────────────────────
# 不支持自动双面的打印机（HP LaserJet 1020）一单双面要打两趟、中间还要操作员翻纸。
# 结算页原先这一段时间只能看到「已完成」——看不出纸走到第几趟，也看不出是哪一趟被跳过。
# 这里只写两列**显示层**字段，status 一个字都不改：
#   · orders.duplex_stage：pass1 / pass2_wait / pass2 / pass2_skipped / pass1_skipped
#                          / pass2_failed / ''（结束）
#   · orders.duplex_note ：给人看的一句话（如「第二趟被跳过（第 1 趟已打 3 张纸）」）
# 不改 status 的三个理由：
#   ① 本地单「打印启动即完成」是既有口径（/api/local_orders 写在开机那刻、幂等）；
#   ② 跳过/翻纸未确认**不是失败**（硬规矩 13：进半成品补救台账，发 job_stalled）；
#   ③ 结算口径只认 sent（_count_pages_in_range，硬规矩 7），动 status 会连带改盈亏。
# 半成品补救补打成功后，客户端发 stage='' + restore=true，把这一单从 failed 修回 sent。
DUPLEX_STAGES = ("", "pass1", "pass2_wait", "pass2",
                 "pass2_skipped", "pass1_skipped", "pass2_failed")


# ==================== 用户身份接口 ====================


# ==================== 主题偏好同步 ====================


# ==================== 授权用户列表（管理员查看）====================


# ==================== 用户资料接口 ====================


# ==================== 许可密钥接口 ====================


# ==================== 安装包下载码（COS 分发闸门） ====================
#
# 链路是三跳，每一跳单独可关：
#   ① POST /api/dl/grant {code, version, hwid}
#        校验下载码 → 查配额/设备数 → 发一枚 10 分钟有效的下载令牌
#   ② GET  /dl/<令牌>
#        302 到 COS 预签名直链（默认 180 秒、只绑 host，过期即失效）
#   ③ COS 桶私有读
#        没有桶的密钥就一个字节也拿不到
#
# 为什么这样做：桶转私有之后，仓库/历史里那些公开的 COS 对象名（GitHub 仓库本身是
# 公开的）就退化成无害字符串；旧客户端拿到「不含 url」的清单会直接拒绝更新，
# 「用旧版本自己下新版本」这条路自然断掉，不需要另加版本封锁逻辑。
#
# 内部码（family=internal）永远只有「一个当前码」：过期就自动换新，旧码按
# grace_hours 留一段过渡期（给已经打印出去的说明纸留面子），然后正式作废。

_DL_ALPHABET = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789"  # 去掉 I/L/O/0/1：念得清、抄不错
_DL_CODE_LEN = 8
_DL_VERSION_RE = re.compile(r"^\d+(\.\d+){1,3}$")
_DL_TOKEN_TTL = 600        # 令牌有效期（秒）：够点下载、不够转发到群里
_DL_TOKEN_MAX_HITS = 12    # 同一令牌允许的 GET 次数（浏览器多连接/断点续传）
_DL_FMT = "%Y-%m-%d %H:%M:%S"
_DL_INTERNAL_DAYS = 30     # 内部码默认轮换周期
_DL_INTERNAL_GRACE = 24    # 旧内部码默认过渡期（小时）


def _dl_now():
    return datetime.now()


def _dl_fmt(dt):
    return dt.strftime(_DL_FMT)


def _dl_parse(s):
    try:
        return datetime.strptime(str(s or "").strip(), _DL_FMT)
    except Exception:
        return None


def _dl_norm_code(raw):
    """用户输入的码归一化：去掉连字符/空格，统一大写。"""
    return re.sub(r"[^0-9A-Za-z]", "", str(raw or "")).upper()


def _dl_format_code(code):
    """展示形态 XXXX-XXXX（念给对方听、手抄都不容易错）。"""
    c = _dl_norm_code(code)
    if len(c) == _DL_CODE_LEN:
        return f"{c[:4]}-{c[4:]}"
    return c


def _dl_gen_code():
    return "".join(secrets.choice(_DL_ALPHABET) for _ in range(_DL_CODE_LEN))


def _dl_cos_ready():
    return bool(update_cos is not None and UPDATE_COS_SECRET_ID and UPDATE_COS_SECRET_KEY
                and UPDATE_COS_BUCKET and UPDATE_COS_REGION)


def _dl_presign(version, ttl=None):
    """给某个版本的安装包签一条只读直链；通道未配置返回空串。"""
    if not _dl_cos_ready():
        return ""
    key = str(UPDATE_OBJECT_TEMPLATE or "h_n-printer_setup_{version}.exe").format(version=version)
    t = UPDATE_COS_URL_TTL if ttl is None else ttl
    return update_cos.presign_get_url(UPDATE_COS_SECRET_ID, UPDATE_COS_SECRET_KEY,
                                      UPDATE_COS_BUCKET, UPDATE_COS_REGION, key, ttl=t)


def _dl_flag_get(name, default=""):
    try:
        conn = get_user_db()
        try:
            row = conn.execute("SELECT value FROM app_flags WHERE name = ?", (name,)).fetchone()
            return row["value"] if row else default
        finally:
            conn.close()
    except Exception:
        return default


def _dl_flag_set(name, value, by=""):
    conn = get_user_db()
    try:
        conn.execute(
            "INSERT INTO app_flags(name, value, updated_at, updated_by) VALUES(?,?,?,?) "
            "ON CONFLICT(name) DO UPDATE SET value=excluded.value, "
            "updated_at=excluded.updated_at, updated_by=excluded.updated_by",
            (name, str(value), _dl_fmt(_dl_now()), str(by or "")),
        )
        conn.commit()
    finally:
        conn.close()


def _dl_channel_enabled():
    """总闸：没显式设过就以「COS 配置齐全」为准。"""
    v = _dl_flag_get("dl_channel_enabled", "")
    if v == "":
        return _dl_cos_ready()
    return v == "1"


def _dl_row_status(row, now_str):
    """算当前状态（不改库）：revoked / expired / exhausted / active。"""
    st = (row["status"] or "active")
    if st != "active":
        return st
    if row["expires_at"] and str(row["expires_at"]) <= now_str:
        return "expired"
    if row["max_uses"] is not None and int(row["used_count"] or 0) >= int(row["max_uses"]):
        return "exhausted"
    return "active"


def _dl_today_prefix():
    return _dl_fmt(_dl_now())[:10]


def _dl_quota_used(conn):
    row = conn.execute("SELECT COUNT(*) AS n FROM download_grants WHERE created_at LIKE ?",
                       (_dl_today_prefix() + "%",)).fetchone()
    return int(row["n"] or 0) if row else 0


def _dl_new_code(conn, family="temp", mode="periodic", expires_at=None, rotate_every_days=0,
                 grace_hours=0, max_uses=None, max_devices=None, note="", by=""):
    """生成并插入一个新码，返回 (id, 原始码)。"""
    code = ""
    for _ in range(30):
        cand = _dl_gen_code()
        if not conn.execute("SELECT 1 FROM download_codes WHERE code = ?", (cand,)).fetchone():
            code = cand
            break
    if not code:
        raise RuntimeError("下载码生成失败（连续 30 次撞码）")
    cur = conn.execute(
        "INSERT INTO download_codes(code, family, mode, created_by, created_at, expires_at,"
        " rotate_every_days, grace_hours, max_uses, max_devices, status, note)"
        " VALUES(?,?,?,?,?,?,?,?,?,?,'active',?)",
        (code, family, mode, str(by or ""), _dl_fmt(_dl_now()), expires_at,
         int(rotate_every_days or 0), int(grace_hours or 0), max_uses, max_devices,
         str(note or "")),
    )
    return cur.lastrowid, code


def _dl_current_internal(conn):
    return conn.execute(
        "SELECT * FROM download_codes WHERE family = 'internal' AND status = 'active'"
        " AND superseded_by IS NULL ORDER BY id DESC LIMIT 1").fetchone()


def _dl_new_internal(conn, mode="periodic", days=_DL_INTERNAL_DAYS,
                     grace_hours=_DL_INTERNAL_GRACE, note="内部工作人员下载码", by="system"):
    now = _dl_now()
    if mode == "permanent":
        expires, rotate_days = None, 0
    else:
        days = max(1, int(days or _DL_INTERNAL_DAYS))
        expires, rotate_days = _dl_fmt(now + timedelta(days=days)), days
    return _dl_new_code(conn, family="internal", mode=mode, expires_at=expires,
                        rotate_every_days=rotate_days, grace_hours=grace_hours,
                        note=note, by=by)


def _dl_rotate_internal(conn, row, by="system", mode=None, days=None):
    """换一个内部码：新码立刻生效，旧码保留 grace_hours 过渡期。

    `mode` / `days` 是可选覆盖（管理端「设为永不过期 / 改成定期更换」用）：
    不传就沿用旧码的策略，所以单纯「立即更换」不会悄悄改掉有效期设置。
    """
    now = _dl_now()
    mode = mode if mode in ("periodic", "permanent") else (row["mode"] or "periodic")
    days = int(days or row["rotate_every_days"] or 0) or _DL_INTERNAL_DAYS
    grace = int(row["grace_hours"] or 0)
    new_id, new_code = _dl_new_internal(
        conn, mode=mode, days=days or _DL_INTERNAL_DAYS, grace_hours=grace,
        note=(row["note"] or "内部工作人员下载码"), by=by)
    old_exp = _dl_fmt(now + timedelta(hours=grace)) if grace > 0 else _dl_fmt(now)
    conn.execute("UPDATE download_codes SET superseded_by = ?, expires_at = ? WHERE id = ?",
                 (new_id, old_exp, row["id"]))
    return new_id, new_code


def ensure_internal_download_code(conn=None, by="system"):
    """保证「当前内部码」存在且有效；没有就建，过期了就轮换。返回行 dict。"""
    own = conn is None
    if own:
        conn = get_user_db()
    try:
        now_str = _dl_fmt(_dl_now())
        row = _dl_current_internal(conn)
        if row is not None and _dl_row_status(row, now_str) == "active":
            return dict(row)
        if row is not None:
            new_id, _ = _dl_rotate_internal(conn, row, by=by)
        else:
            new_id, _ = _dl_new_internal(conn, by=by)
        conn.commit()
        nrow = conn.execute("SELECT * FROM download_codes WHERE id = ?", (new_id,)).fetchone()
        return dict(nrow) if nrow is not None else {}
    finally:
        if own:
            conn.close()


def _dl_is_super_admin():
    return bool(SUPER_ADMIN_OPENID) and getattr(g, "openid", None) == SUPER_ADMIN_OPENID


def _dl_client_ip():
    fwd = (request.headers.get("X-Forwarded-For") or "").split(",")[0].strip()
    return fwd or (request.headers.get("X-Real-IP") or "").strip() or (request.remote_addr or "")


def _dl_html(msg, status=403):
    body = (
        "<!doctype html><html lang=\"zh-CN\"><head><meta charset=\"utf-8\">"
        "<meta name=\"viewport\" content=\"width=device-width,initial-scale=1\">"
        "<title>安装包下载</title></head>"
        "<body style=\"font:16px/1.7 system-ui,-apple-system,'Microsoft YaHei',sans-serif;"
        "padding:40px 24px;color:#1f2329;background:#f6f7f9;max-width:640px;margin:0 auto\">"
        f"<h2 style=\"font-size:18px;margin:0 0 12px;font-weight:600\">{msg}</h2>"
        "<p style=\"color:#6b7280;margin:0 0 8px\">请回到「HN 打印工具」客户端，"
        "在更新窗口里重新申请下载；</p>"
        f"<p style=\"color:#6b7280;margin:0\">或直接到 <a href=\"{UPDATE_GITHUB_RELEASE_URL}\">"
        "GitHub Release</a> 下载安装包（推荐，永久免费）。</p>"
        "</body></html>"
    )
    resp = Response(body, status=status, mimetype="text/html")
    resp.headers["Cache-Control"] = "no-store"
    return resp


def _dl_fail(code, message, status=400):
    return jsonify({
        "success": False,
        "code": code,
        "message": message,
        "github_url": UPDATE_GITHUB_RELEASE_URL,
    }), status


def _dl_row_to_dict(row, now=None):
    now = now or _dl_now()
    expires = _dl_parse(row["expires_at"])
    days_left = None
    if expires is not None:
        days_left = round((expires - now).total_seconds() / 86400.0, 1)
    return {
        "id": row["id"],
        "code": _dl_format_code(row["code"]),
        "cdkey": row["code"],
        "family": row["family"] or "temp",
        "mode": row["mode"] or "periodic",
        "status": _dl_row_status(row, _dl_fmt(now)),
        "created_by": row["created_by"] or "",
        "created_at": row["created_at"] or "",
        "expires_at": row["expires_at"] or "",
        "days_left": days_left,
        "rotate_every_days": int(row["rotate_every_days"] or 0),
        "grace_hours": int(row["grace_hours"] or 0),
        "max_uses": row["max_uses"],
        "max_devices": row["max_devices"],
        "used_count": int(row["used_count"] or 0),
        "device_count": int(row["device_count"] or 0),
        "note": row["note"] or "",
        "superseded_by": row["superseded_by"],
        "last_used_at": row["last_used_at"] or "",
        "revoked_at": row["revoked_at"] or "",
    }


# ==================== 管理员：管理员列表/移除 ====================


# ==================== 管理员：存储统计 ====================


def _storage_live_subtasks():
    """返回「还在等文件」的子任务（status, 个数）与几个订单号样本。

    D5 第 8 条：/api/admin/storage 的 DELETE 会把 UPLOAD_DIR 里的文件删光并清空
    `files.path`，却不检查有没有**在飞/预约**的子任务 —— 预约单的文件到点前一直躺在服务器上，
    清空后到点必然「文件不存在」，订单永久打不出来（旧实现连二次确认都没有）。
    判据取**白名单式排除**（只把明确已终结的状态排除），未知状态一律算"还在等"，宁可拦住也不误删。
    """
    conn = get_db()
    try:
        rows = conn.execute(
            """SELECT status, COUNT(*) AS n FROM order_files
               WHERE status NOT IN ('sent', 'failed', 'timeout', 'canceled', 'rejected', 'abandoned')
               GROUP BY status ORDER BY n DESC"""
        ).fetchall()
        samples = [r[0] for r in conn.execute(
            """SELECT DISTINCT o.order_number FROM order_files of
               JOIN orders o ON of.order_id = o.id
               WHERE of.status NOT IN ('sent', 'failed', 'timeout', 'canceled', 'rejected', 'abandoned')
                 AND o.order_number != ''
               ORDER BY of.id DESC LIMIT 5"""
        ).fetchall()]
        return [dict(r) for r in rows], samples
    finally:
        conn.close()


def _format_size(size_bytes):
    """将字节数格式化为人类可读的字符串"""
    if size_bytes < 1024:
        return f"{size_bytes} B"
    elif size_bytes < 1024 * 1024:
        return f"{size_bytes / 1024:.1f} KB"
    elif size_bytes < 1024 * 1024 * 1024:
        return f"{size_bytes / (1024 * 1024):.1f} MB"
    else:
        return f"{size_bytes / (1024 * 1024 * 1024):.2f} GB"


# ---------- 「最近 N 条订单」速览（2026-11）----------
# 现场要一块"最近打了什么"的卡片：跨所有用户、只给最近 N 条、不提供翻页 —— 目的是让管理员
# 一眼看到全站最新动态，而不是把 /api/orders 的权限放大成"能查全站历史"。N 由超管设置
# （/api/admin/recent_orders_limit，默认 10，范围 1..100，落 uploads/recent_orders_config.json）。


def _recent_orders_owner(row, profiles):
    """订单「谁下的」显示名（脱敏由调用方用 _mask_person_name 做，这里给真名）。

    · source='local'（本机打印工具直打）没有用户账号，owner 就是 orders.owner_name
      （打印时盖章的成员名）；连这个都没有 → "本机打印"。
    · 云端单（wechat/app）优先 users.nickname；没填昵称才退回 orders.owner_name
      （那通常是执行打印的管理员），最后退回 openid 末四位。
    """
    source = str(row["source"] or "")
    openid = str(row["openid"] or "")
    owner_name = str(row["owner_name"] or "").strip()
    if source == "local" or openid in ("", "local"):
        return owner_name or "本机打印"
    nick = str((profiles.get(openid) or {}).get("nickname") or "").strip()
    if nick:
        return nick
    if owner_name:
        return owner_name
    return ("用户" + openid[-4:]) if len(openid) >= 4 else "微信用户"


# ==================== 统计与报表接口 ====================


# ==================== 订单状态人工订正（收支清算「云端数据 → 订单明细」）====================
# 现场需求（2026-10-18）：打印出错时，订单状态与实际不符（该打的没打出来却显示已完成、
# 打好了却被超时误判失败……），而状态直接决定结算口径（sent 计入收益，其余不计）。
# 原先只能人工连服务器改库（前端页面无入口）。现提供页面内订正接口。
#
# 只允许改成**终态**：queued/printing/waiting 等非终态是任务分发与预约调度的工作状态，
# 人工把订单改成它们会让 push/pull/预约调度重新把这张单捡起来打印 —— 页面上的「订正」
# 不该有这个副作用，后端用白名单一并拦下（前端只列出这几项，两侧同源）。
# 🔴-B7（2026-11-10 体检）：`timeout` 也是终态，必须可人工订正。
# 预约单到点后设备一直没接单 → 后端 expire_stale_scheduled_orders() 把它置 timeout
# （一张纸都没出，revenue 里也排除它）。若操作员后来手工打出来了，只能靠这里订正成 sent，
# 否则那笔钱永远是 0、订单永远停在"超时"。前端 ORDER_FIXABLE_STATUSES 是同一份清单。
# v7.19（2026-11-17 用户决定）：把 timeout 真正落进清单 —— 上面 🔴-B7 只是写了注释、代码没跟，
# 清单里一直没有它，超时单在结算页点不出订正入口，那笔钱永远是 0。
MANUAL_FIX_STATUSES = ("sent", "failed", "abandoned", "canceled", "rejected", "timeout")

# 人工订正被「当前状态还不是终态」拦下时给操作员看的一句话（中文、无 markdown 星号 —— 硬规矩 8）。
# 文案要让人自己判断下一步：活跃态的单会被分发/预约调度继续捡起来打印，等它结束再订正。
_STATUS_LABELS_ZH = {"queued": "排队中", "printing": "打印中", "waiting": "等待打印",
                     "downloading": "文件传输中", "scheduled": "已预约", "accepted": "已添加",
                     "reserved": "已预留", "offline_unknown": "断线未知",
                     "unsynced": "离线未同步"}


# ==================== 订单**类型**人工订正（接单 / 自打）====================
# 2026-10-20 用户需求：类型列也要能订正，且与「状态」共用**同一个锁**（同一密码、任一边解锁
# 两边一起解锁）。只允许「接单 / 自打」两种 —— 类型列其余槽位（自动/预约/免费/派送/加急/封面）
# 都是订单属性派生出来的，改它们等于伪造订单参数；而接单/自打只是**结算归类**：
# 自打订单不计入收益（前端 `_orderMoney(o, true)` 与全部 KPI 同口径），顾客单被误标成自打会少收钱、
# 本地自打单被误标成接单会虚增收益 —— 所以它和状态订正一样默认锁定、共用同一把锁。
#
# 与状态订正**刻意不同**（别照抄）：不改任何 status、不清 locked_at、不通知设备端 ——
# 纸打没打、还能不能打，一点没变；只写 orders.is_admin_print（order_files 没有该列，
# 展示与统计都按订单级算）。
MANUAL_FIX_ORDER_TYPES = ("receive", "self")


# ==================== 定时任务调度器（模块级，供 Gunicorn worker 钩子引用）========

scheduler = BackgroundScheduler()


# ==================== 日志系统 / 云端字体库（B1 迁至 blueprints/） ====================
# 2026-12-22 单文件巨石拆分 B1：原 app.py「日志系统」与「云端字体库」两段整体搬到
# blueprints/logs_bp.py、blueprints/fonts_bp.py；此处只做注册 + 顶层兼容 re-export。
# 依赖注入：跨模块依赖在注册时显式传入；会被测试 monkeypatch 的 app 属性
# （subprocess / shutil / get_active_clients / socketio / _collect_request_id）
# 由蓝图通过 _APP.<name> 动态读取，测试替身继续生效。
from blueprints import logs_bp as _logs_bp
globals().update(_logs_bp.register_logs_blueprint(app, {
    "socketio": socketio,
    "_authenticate_printer": _authenticate_printer,
    "_get_printer_token": _get_printer_token,
    "_load_login_token": _load_login_token,
    "_rate_limit": _rate_limit,
    "_scrub_secret": _scrub_secret,
    "_json_dict": _json_dict,
    "_SECURITY": _SECURITY,
    "_collect_cond": _collect_cond,
    "_collect_logs": _collect_logs,
    "_collect_sem": _collect_sem,
    "_log_browse_request": _log_browse_request,
    "get_active_clients": get_active_clients,
    "load_devices": load_devices,
    "printer_clients": printer_clients,
    "printer_clients_lock": printer_clients_lock,
    "require_printer_scope": require_printer_scope,
    "COLLECT_MAX_WAIT": COLLECT_MAX_WAIT,
    "_COLLECT_LOG_MAX_BYTES": _COLLECT_LOG_MAX_BYTES,
    "_LOG_JSON_MAX_BYTES": _LOG_JSON_MAX_BYTES,
    "_LOG_BROWSE_PROTO": _LOG_BROWSE_PROTO,
    "_LOG_CHUNK_DEFAULT_BYTES": _LOG_CHUNK_DEFAULT_BYTES,
    "_LOG_CHUNK_MAX_BYTES": _LOG_CHUNK_MAX_BYTES,
}, sys.modules[__name__]))

from blueprints import fonts_bp as _fonts_bp
globals().update(_fonts_bp.register_fonts_blueprint(app, {
    "_authenticate_printer": _authenticate_printer,
    "_get_printer_token": _get_printer_token,
    "_json_dict": _json_dict,
    "_content_disposition": _content_disposition,
    "_server_log": _server_log,
    "require_printer_scope": require_printer_scope,
}, sys.modules[__name__]))

# ==================== 常驻站点事件通道（2026-12 增量，只新增） ====================
# 端点：POST /api/station/event + D1 的 register/state/pause/resume/queue。落库 / 幂等 /
# stage 单调守卫 / 站点能力过滤全部在 station_api.py 里实现，本段只做依赖注入。
try:
    import station_api as _station_api
    _station_api.register_station_api(app, {
        "get_db": get_db,
        "authenticate_printer": _authenticate_printer,
        "get_printer_token": _get_printer_token,
        "load_devices": load_devices,
        "refresh_order_status": refresh_order_status,
        "is_claiming": is_claiming,
        "get_active_clients": get_active_clients,
        "now": lambda: datetime.now().strftime("%Y-%m-%d %H:%M:%S"),
    })
except Exception as _station_api_err:  # noqa: BLE001
    print("[WARN] station_api 注册失败（站点事件通道不可用）: %s: %s"
          % (type(_station_api_err).__name__, _station_api_err))


# ==================== 文件蓝图：上传/下载/我的文件/详情/预览/页数分析/保留期/下载码/本地缩略图（B5 自 app.py 迁出，纯搬运）。（迁至 blueprints.files_bp） ====================
from blueprints import files_bp as _bp_files
globals().update(_bp_files.register_files_blueprint(app, sys.modules[__name__]))

# ==================== 订单蓝图：取号/提交/拉单/列表/详情/报价/取消/接单/拒单/放弃/覆盖率（B6 自 app.py 迁出，纯搬运）。（迁至 blueprints.orders_bp） ====================
from blueprints import orders_bp as _bp_orders
globals().update(_bp_orders.register_orders_blueprint(app, sys.modules[__name__]))
# ==================== 启动 ====================


if __name__ == "__main__":
    init_db()
    print("数据库已初始化")

    register_scheduler_jobs(scheduler)
    scheduler.start()
    print("定时扫描已启动（任务扫描每 30s，预约扫描每 30s，超时检查每 60s，预留订单清理每 5min）")

    # P2-8：debug 直跑仅限开发（FLASK_DEBUG=1）；生产必须用 gunicorn（systemd 服务），
    # 直跑模式是单进程开发服务器，不用于生产。
    socketio.run(app, host="127.0.0.1", port=5000,
                 debug=os.environ.get("FLASK_DEBUG") == "1", use_reloader=False,
                 allow_unsafe_werkzeug=True)
