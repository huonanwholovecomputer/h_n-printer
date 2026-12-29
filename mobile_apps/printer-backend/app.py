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
# ==================== 进程内共享状态与常量（锁 / 缓存 / 限流桶 / 配置常量）（B7 收口自 app.py 迁出，纯搬运）。（迁至 core/state） ====================
from core import state as _core_state
globals().update({_n: getattr(_core_state, _n) for _n in _core_state._EXPORT_NAMES})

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


# ==================== 文件服务：上传核心 / MD5 索引 / 保留期清理 / 预览图与缩略图。（B2 迁至 services.files） ====================
from services import files as _svc_files
globals().update({_n: getattr(_svc_files, _n) for _n in _svc_files._EXPORT_NAMES})


_SECURITY = dict(DEFAULT_SECURITY)


# 模块加载即读取已保存的配置（若无则用默认值）
_SECURITY = load_security_config()

_RECENT_ORDERS_LIMIT = DEFAULT_RECENT_ORDERS_LIMIT


# 模块加载即读取已保存的条数（若无/损坏则用默认值）
_RECENT_ORDERS_LIMIT = load_recent_orders_config()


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

if SECRET_KEY == "fallback-dev-key-please-change-in-production" and not _DEV_MODE:
    raise RuntimeError(
        "SECRET_KEY 未配置：生产环境必须在 config.py 中设置 SECRET_KEY，"
        "或设置 FLASK_ENV=development 以开发模式运行"
    )


# ==================== 核心认证模块：登录 token / 设备 token / scope 装饰器 / 角色与绑定。（B2 迁至 core.auth） ====================
from core import auth as _core_auth
globals().update({_n: getattr(_core_auth, _n) for _n in _core_auth._EXPORT_NAMES})


# Token 签名器（依赖 SECRET_KEY，必须在配置加载之后初始化）
app.config["SECRET_KEY"] = SECRET_KEY
# S0-07（D-3 已拍板：接受一次全员重登）：登录令牌与下载令牌**各用独立 salt**，
# 两个 serializer 不再可互换（此前同 key 同 salt ⇒ download.loads(login_token) 能成功，
# 任何一个令牌被拿到就等于拿到另一个域的权限）。
# ⚠ 换 salt 会一次性作废全部 7 天登录态与 1 小时内的旧下载 URL —— 这是必须公告的上线事件。
token_serializer = URLSafeTimedSerializer(app.config["SECRET_KEY"], salt="login-v2")

# 文件下载签名器（短时效，供打印机客户端下载文件用）
download_serializer = URLSafeTimedSerializer(app.config["SECRET_KEY"], salt="dl-v1")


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


_stack_intent = {}


# 模块加载即读取已保存的期望（若无则空字典，不打印噪音）
_stack_intent = load_stack_intent()


# 推送后等待反馈的任务: { order_id: {"pushed_at": datetime, "client_id": str} }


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


# ==================== 「提交云端订单」身份（2026-12-07） ====================
# 本地打印工具向任意接单设备下单，走 /api/publisher/*。**不引入微信登录**：身份 = 本机
# 设备 token（scope 含 admin）+ 设备绑定所有者；建出来的单是内部单
# （openid='local' / source='local' / is_admin_print=1）。设备 token 本来就能读订单/改状态，
# 增加「建内部单」不是权限跃迁（设计文档 ADR-01）。


# ==================== 价格与页数计费服务：算价 / 封面与末尾空白页折算 / 覆盖率 / 补算。（B2 迁至 services.pricing） ====================
from services import pricing as _svc_pricing
globals().update({_n: getattr(_svc_pricing, _n) for _n in _svc_pricing._EXPORT_NAMES})


# ==================== 文件页数分析（统计基础）====================


# ==================== 页数分析服务：页数读取 / 页码区间计数 / 分析请求推送与取消。（B2 迁至 services.page_analysis） ====================
from services import page_analysis as _svc_page_analysis
globals().update({_n: getattr(_svc_page_analysis, _n) for _n in _svc_page_analysis._EXPORT_NAMES})


# ==================== 数据库 ====================


# ==================== 订单号生成 ====================


# ==================== 订单号生成（内部函数）====================


# ==================== 订单服务：订单号/幂等去重、状态聚合与超时清理、下单核心 _create_order_core、取消核心、订单视图（B6 自 app.py 迁出，纯搬运）。（迁至 services.orders） ====================
from services import orders as _svc_orders
globals().update({_n: getattr(_svc_orders, _n) for _n in _svc_orders._EXPORT_NAMES})


# ==================== 价格计算 ====================

# ---- 「封面单独打印」/「排除末尾空白页」的同口径工具（2026-11-02 用户需求） ----
# 口径唯一来源：local_print_tool/manual_duplex.py 的 split_simplex_runs / charge_units。
# 单面页各占一张纸（背面留空），其余页两页一张纸；双面段页数为奇数时末页按单面计费。
# 后端 / 小程序 / APP / 本地工具必须算出**同一个张数与金额**，改这里先改口径文档。


# ==================== 订单状态聚合 ====================


# ==================== 原子任务领取 ====================


# ==================== 派发服务：原子领取、待处理/预约订单扫描、推送与保活、超时与孤儿/滞留恢复（B6 自 app.py 迁出，纯搬运）。（迁至 services.dispatch） ====================
from services import dispatch as _svc_dispatch
globals().update({_n: getattr(_svc_dispatch, _n) for _n in _svc_dispatch._EXPORT_NAMES})


# ==================== 定时任务：扫描并推送打印任务 ====================


_wait_throttle = _WaitThrottle()


# ==================== SocketIO 事件 ====================


# ==================== Socket.IO 事件处理：连接/心跳/打印回执/页数回报/攒批状态/日志拉取等（B7 自 app.py 迁出，纯搬运）。（迁至 realtime） ====================
import realtime as _realtime
globals().update({_n: getattr(_realtime, _n) for _n in _realtime._EXPORT_NAMES})


# ==================== 预约打印（无障碍打印的预约形式） ====================


_collect_logs: dict = {}      # client_id → 设备回报的日志内容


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


_wx_http.mount("https://", requests.adapters.HTTPAdapter(
    pool_connections=4, pool_maxsize=8, max_retries=0))


_PREVIEW_WARM_FMTS = (_PREVIEW_FMT_JPEG, _PREVIEW_FMT_WEBP)


_SERVER_COUNT_INFLIGHT: set[str] = set()
_SERVER_COUNT_LAST_ATTEMPT: dict[str, float] = {}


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


# ==================== 认证与账户蓝图：登录/设备登录/绑定/退出/me/主题/资料/头像（B4 自 app.py 迁出，纯搬运）。（迁至 blueprints.auth_bp） ====================
from blueprints import auth_bp as _bp_auth
globals().update(_bp_auth.register_auth_blueprint(app, sys.modules[__name__]))


# ==================== 微信账号绑定（个人认证密钥） ====================


# ==================== 接单接管 / 设备授权（2026-11） ====================
# 多设备共连服务器时的唯一接管者机制：
#   · 仅「启用接单」的设备可接收订单（push / pull 均已门控到 active printer）；
#   · 启用接单时若已有其他在线设备接管 → 拒绝并告知接管者（计算机名 + 所有者）；
#   · 设备所有者绑定（计算机名 → 成员姓名）在收支清算「授权」页维护。


# ==================== 定时任务函数：许可密钥清理、测试设备清理、下载码轮换、滞留 printing 恢复、预留单清理（B7 自 app.py 迁出，纯搬运）。（迁至 scheduler_jobs） ====================
import scheduler_jobs as _scheduler_jobs
globals().update({_n: getattr(_scheduler_jobs, _n) for _n in _scheduler_jobs._EXPORT_NAMES})
register_scheduler_jobs = _scheduler_jobs.register_scheduler_jobs


# ==================== 收支清算配置（云端存储） ====================


# ==================== 财务与统计蓝图：财务配置/我的统计/管理员统计/订单状态类型人工订正（B4 自 app.py 迁出，纯搬运）。（迁至 blueprints.finance_bp） ====================
from blueprints import finance_bp as _bp_finance
globals().update(_bp_finance.register_finance_blueprint(app, sys.modules[__name__]))


# ==================== 本地订单上报（本地打印工具使用）====================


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


# ==================== 管理员：管理员列表/移除 ====================


# ==================== 管理员：存储统计 ====================


# ---------- 「最近 N 条订单」速览（2026-11）----------
# 现场要一块"最近打了什么"的卡片：跨所有用户、只给最近 N 条、不提供翻页 —— 目的是让管理员
# 一眼看到全站最新动态，而不是把 /api/orders 的权限放大成"能查全站历史"。N 由超管设置
# （/api/admin/recent_orders_limit，默认 10，范围 1..100，落 uploads/recent_orders_config.json）。


# ==================== 统计与报表接口 ====================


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
# 端点：POST /api/station/event + D1 的 register/state/pause/resume/queue +
# D2 的 list/claim/command/commands/command_ack。落库 / 幂等 / stage 单调守卫 /
# 站点能力过滤全部在 station_api.py 里实现，本段只做依赖注入。
def _set_station_claim(client_id: str, enable: bool, device_name: str = "") -> int:
    """供 station_api 同级启停站点接单（严格锁外广播，防 2026-11-17 重入自锁事故）。"""
    cid = (client_id or "").strip()
    if enable:
        register_device(cid, (device_name or "").strip()[:64])
    changed = False
    with _claim_lock:
        claim = _load_claim_impl()
        devices = claim.get("claiming_devices")
        if not isinstance(devices, dict):
            devices = {}
        if enable:
            devices[cid] = {
                "claimed_at": datetime.now().strftime("%Y-%m-%d %H:%M:%S"),
                "owner_name": get_device_owner(cid),
            }
            claim["claiming_devices"] = devices
            _save_claim_impl(claim)
            changed = True
        elif cid in devices:
            devices.pop(cid, None)
            claim["claiming_devices"] = devices
            _save_claim_impl(claim)
            changed = True
        count = len(devices)
    if changed:
        broadcast_printer_state()
        print(f"[CLAIM] 站点 {cid} 已{'启用' if enable else '关闭'}接单（当前共 {count} 台可接单设备）")
    return count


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
        "touch_printer_heartbeat": touch_printer_heartbeat,
        "load_login_token": _load_login_token,
        "compute_role": compute_role,
        "operator_display_name": operator_display_name,
        "set_station_claim": _set_station_claim,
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
