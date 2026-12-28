# -*- coding: utf-8 -*-
"""进程内共享状态与常量（锁 / 缓存 / 限流桶 / 配置常量）（B7 收口自 app.py 迁出，纯搬运）。

2026-12-22 单文件巨石拆分：自 app.py 纯搬运。对外 URL / 响应 / 事务边界不变。
依赖解析：本模块内的函数/类互相直接用名字；对 app.py 仍保留的全局（配置、锁、其他模块函数）
一律通过 ``_APP.<name>`` 在调用时动态读取，保证测试 monkeypatch 与运行时重赋值语义等价。
"""
from __future__ import annotations

import os
import sys
import threading
import re
from collections import OrderedDict

import requests



import sys as _sys
_APP = _sys.modules.get("app")
if _APP is None or not hasattr(_APP, "app"):
    _APP = _sys.modules.get("__main__")
if _APP is None or not hasattr(_APP, "app"):
    raise RuntimeError("core/state 必须由 app.py 导入（依赖 app 模块动态解析）")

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


_PATH_IN_TEXT_RE = re.compile(r"(?:[A-Za-z]:\[^\s'\"<>]+|/(?:[\w.\-]+/)*[\w.\-]+)")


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


# 安全策略（P2-7）：生产环境禁止使用内置默认 SECRET_KEY。
# 仅开发模式（FLASK_ENV=development 或命令行带 --debug）才允许默认 key。
_DEV_MODE = os.environ.get("FLASK_ENV") == "development" or "--debug" in " ".join(sys.argv)


_AVATAR_MAX_SIZE = 2 * 1024 * 1024  # 头像大小上限 2MB（P0-2）


TOKEN_MAX_AGE = 7 * 24 * 3600  # token 有效期 7 天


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


# -------- 攒批模式「期望状态」（2026-11：离线也能先记下来，设备上线自动应用）--------
# 现场口径：设备离线时移动端点攒批开关，原先直接拒绝；现在改成"记下期望，等它上线照办"。
# 存 uploads/stack_intent.json：{client_id: {"enable": bool, "by": str, "by_role": str,
#   "ts": "YYYY-MM-DD HH:MM:SS", "applied": bool}}；启动载入内存副本，写盘原子（临时文件 + os.replace）。
# 语义：**期望**（人想让它变成什么），不是实际状态 —— 实际状态永远以设备端 `stack_state` 上报为准
#   （printer_stack_state 只是镜像）。设备上线后第一次上报时比对：一致 → 清期望不下发；
#   不一致 → 下发 set_stack_mode（reason=offline_intent）；设备忙/拒绝 → 保留期望，下次上线再试。
STACK_INTENT_FILE = os.path.join(UPLOAD_DIR, "stack_intent.json")


_stack_intent_lock = threading.RLock()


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


# 多打印机负载均衡（P2-12）：轮询选择客户端，避免总推给 active_clients[0] 造成负载不均
_client_round_robin_idx = 0


_client_round_robin_lock = threading.Lock()


# 2026-12：Markdown 转换引擎（order_files.md_engine / 预览按 engine 隔离）。
# 取值与本地 converter.MD_ENGINES 一致；"" = 未指定（旧数据/旧客户端，按 auto）。
MD_ENGINE_CHOICES = ("", "auto", "wkhtmltopdf", "browser", "pandoc")


MD_PREVIEW_ENGINES = ("wkhtmltopdf", "browser", "pandoc")


_MD_EXT_SET = (".md", ".markdown", ".mdown", ".mkd")


_MD_ENGINE_ORDER = ("auto", "wkhtmltopdf", "browser", "pandoc")


_ORDER_COUNTER_LOCK = threading.Lock()


ORDER_COUNTER_FILE = os.path.join(UPLOAD_DIR, "order_counter.json")


_SIMPLEX_MAX_CHARS = 500

# 「封面单独打印」页集合硬上限（与本地 printer_config.check_simplex_pages 同值）：
# 字符上限挡不住 "1-999999999" 展开十亿个 int；页数已知/已验证时先按 page_count 判
# 越界（话术不变），页数未知时超上限明确打回、不建集合。
_SIMPLEX_MAX_PAGE = 1000000
_SIMPLEX_MAX_RANGE_SPAN = 10000
_SIMPLEX_MAX_PAGES = 100000


_paper_prices_cache = {"sig": None, "data": None}


_paper_prices_lock = threading.Lock()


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


# 站点能力过滤（D1）：未在 stations 表注册的客户端 = 旧行为，一律不过滤。
# 值表必须与 local_print_tool/station/job_runner.py 的 _DUPLEX_UNSUPPORTED 一致。
_DUPLEX_UNSUPPORTED_VALUES = ("on", "true", "1", "auto", "manual", "long-edge", "short-edge",
                              "long_edge", "short_edge", "duplex")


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


# ── 在线设备日志收集（日志管理页发起：后端下发 request_log → 各在线设备回报本机日志）──
_collect_logs_lock = threading.Lock()


# S1-07：用 Condition 替代 `time.sleep(0.2)` 轮询 —— 设备回报即唤醒，最坏只等
# `COLLECT_MAX_WAIT` 秒（原实现可占线程 20 秒，是 R1 的直接放大器）。
_collect_cond = threading.Condition(_collect_logs_lock)


# 全局只允许一次收集在飞（第二次直接 503，不排队、不占线程）
_collect_sem = threading.Semaphore(1)


COLLECT_MAX_WAIT = 3.0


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


# ===== S0-03：微信登录闸门（真实 IP 限速 + 有界并发 + 短超时 + 连接池）=====
# 未认证入口是"一口气打瘫全站"的首选目标：并发 /api/login 会让每个线程阻塞在微信 HTTP
# 调用上，16 个请求即占满 threads=16。三处收敛：
#   ① 每真实 IP 10 次/分（ProxyFix 之后桶才按真实 IP 分，否则全站共用一个 127.0.0.1 桶）；
#   ② 全局 BoundedSemaphore(4) **非阻塞**获取 —— 拿不到立即 503（快速失败，不排队占线程）；
#   ③ 微信调用 timeout=3 + requests.Session 连接池（原 urllib 每次新建连接、超时 10 秒）。
_WX_LOGIN_SEM = threading.BoundedSemaphore(4)


_wx_http = requests.Session()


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


_SERVER_COUNT_LOCK = threading.Lock()


_SERVER_PAGE_OFFICE_EXTS = (".doc", ".docx", ".wps", ".rtf", ".xls", ".xlsx", ".et",
                            ".ppt", ".pptx")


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


_BIND_KEY_ALPHABET = "ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789"


_BIND_DEVICE_LIMIT = 3   # 每微信账号最多绑定的设备数


_BIND_UNUSED_LIMIT = 3   # 每微信账号同时未使用的密钥数上限


_MACRO_STREAM_NAMES = frozenset({
    "vba", "macros", "_vba_project", "_vba_project_cur", "vbaproject.bin",
    "vbadata.xml", "vba project",
})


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


_DL_ALPHABET = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789"  # 去掉 I/L/O/0/1：念得清、抄不错


_DL_CODE_LEN = 8


_DL_VERSION_RE = re.compile(r"^\d+(\.\d+){1,3}$")


_DL_TOKEN_TTL = 600        # 令牌有效期（秒）：够点下载、不够转发到群里


_DL_TOKEN_MAX_HITS = 12    # 同一令牌允许的 GET 次数（浏览器多连接/断点续传）


_DL_FMT = "%Y-%m-%d %H:%M:%S"


_DL_INTERNAL_DAYS = 30     # 内部码默认轮换周期


_DL_INTERNAL_GRACE = 24    # 旧内部码默认过渡期（小时）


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


_EXPORT_NAMES = (
    "ACCEPT_WAIT_TIMEOUT",
    "ADMIN_OPENIDS",
    "AVATAR_DIR",
    "CANCELED_BY_USER_REASON",
    "CLAIM_FILE",
    "CLIENT_HEARTBEAT_TIMEOUT",
    "COLLECT_MAX_WAIT",
    "CORS_ALLOWED_ORIGINS",
    "DANGEROUS_UPLOAD_EXTS",
    "DATABASE",
    "DEFAULT_FILE_RETENTION_HOURS",
    "DEFAULT_OWNER_NAME",
    "DEFAULT_RECENT_ORDERS_LIMIT",
    "DEFAULT_RETENTION",
    "DEFAULT_SECURITY",
    "DEVICES_FILE",
    "DEVICE_PIN_CID_MAXLEN",
    "DEVICE_PIN_FILE",
    "DEVICE_PIN_MAX",
    "DEVICE_SECRETS_FILE",
    "DEVICE_SECRET_GRACE_SECONDS",
    "DOWNLOAD_STALL_TIMEOUT",
    "DUPLEX_STAGES",
    "EXT_DIR_MAP",
    "FROZEN_STUCK_TIMEOUT",
    "IMMEDIATE_DELETE_RETENTION_HOURS",
    "LOCAL_THUMB_DIR",
    "MANUAL_FIX_ORDER_TYPES",
    "MANUAL_FIX_STATUSES",
    "MAX_ECHO_FILES",
    "MAX_EVENT_TASK_IDS",
    "MAX_ORDER_FILES",
    "MAX_PAGE_RANGE_LEN",
    "MAX_REPORTED_PAGES",
    "MAX_RETENTION_HOURS",
    "MD5_INDEX_FILE",
    "MD_ENGINE_CHOICES",
    "MD_PREVIEW_ENGINES",
    "NO_LONGER_PRINTABLE_STATUSES",
    "OFFLINE_UNKNOWN_TIMEOUT",
    "ORDER_COUNTER_FILE",
    "PREVIEW_DIR",
    "PREVIEW_MAX_PAGES",
    "PRICE_PENDING_LOCAL_EXTS",
    "PRINTER_NAME",
    "PRINTER_TOKEN",
    "PRINTER_TOKEN_PREV",
    "PRINT_FEEDBACK_TIMEOUT",
    "PUBLIC_BASE_URL",
    "RECENT_ORDERS_CONFIG_FILE",
    "RECENT_ORDERS_LIMIT_RANGE",
    "RECENT_ORDERS_PER_PAGE_CHOICES",
    "RETENTION_CHOICES_HOURS",
    "RETENTION_CONFIG_FILE",
    "SECRET_KEY",
    "SECURITY_CONFIG_FILE",
    "SECURITY_RANGES",
    "STACK_INTENT_FILE",
    "STACK_INTENT_RETRY_COOLDOWN_SEC",
    "STACK_TOGGLE_WAIT_SEC",
    "SUPER_ADMIN_OPENID",
    "TEST_DEVICE_IDS",
    "TEST_DEVICE_PREFIXES",
    "TIMEOUT_STATUS",
    "TOKEN_MAX_AGE",
    "TOKEN_VERSION_CACHE_TTL",
    "UPDATE_COS_BUCKET",
    "UPDATE_COS_REGION",
    "UPDATE_COS_SECRET_ID",
    "UPDATE_COS_SECRET_KEY",
    "UPDATE_COS_URL_TTL",
    "UPDATE_DL_BASE_URL",
    "UPDATE_DL_DAILY_QUOTA",
    "UPDATE_GITHUB_RELEASE_URL",
    "UPDATE_OBJECT_TEMPLATE",
    "UPLOAD_DIR",
    "UPLOAD_EXT_WHITELIST",
    "USER_DATABASE",
    "WECHAT_APPID",
    "WECHAT_APPSECRET",
    "_AVATAR_MAX_SIZE",
    "_BIND_DEVICE_LIMIT",
    "_BIND_KEY_ALPHABET",
    "_BIND_UNUSED_LIMIT",
    "_CALC_ONE_PAGE_FILTER",
    "_COLLECT_LOG_MAX_BYTES",
    "_DANGEROUS_MIMES",
    "_DEFAULT_DEVICE_SCOPES",
    "_DEV_MODE",
    "_DL_ALPHABET",
    "_DL_CODE_LEN",
    "_DL_FMT",
    "_DL_INTERNAL_DAYS",
    "_DL_INTERNAL_GRACE",
    "_DL_TOKEN_MAX_HITS",
    "_DL_TOKEN_TTL",
    "_DL_VERSION_RE",
    "_DUPLEX_UNSUPPORTED_VALUES",
    "_EVENT_BUCKET_CAP",
    "_EVENT_BUCKET_RATE",
    "_LOCAL_THUMB_KEEP_DAYS",
    "_LOCAL_THUMB_MAX_ORDERS",
    "_LOCAL_THUMB_SAFE_RE",
    "_LOG_BROWSE_PROTO",
    "_LOG_BROWSE_WAIT",
    "_LOG_CHUNK_DEFAULT_BYTES",
    "_LOG_CHUNK_MAX_BYTES",
    "_LOG_JSON_MAX_BYTES",
    "_MACRO_STREAM_NAMES",
    "_MD_ENGINE_ORDER",
    "_MD_EXT_SET",
    "_MIME_FAMILIES",
    "_ORDER_COUNTER_LOCK",
    "_ORPHAN_ONLINE_GRACE_MIN",
    "_PATH_IN_TEXT_RE",
    "_PREVIEW_FAIL_TTL",
    "_PREVIEW_IMAGE_EXTS",
    "_PREVIEW_INDEX_CACHE",
    "_PREVIEW_JPEG_QUALITY",
    "_PREVIEW_LOCK_GUARD",
    "_PREVIEW_MIME",
    "_PREVIEW_OFFICE_EXTS",
    "_PREVIEW_OFFICE_TIMEOUT",
    "_PREVIEW_RENDER_LOCK",
    "_PREVIEW_TIER_RE",
    "_PREVIEW_UPLOAD_MAX_BYTES",
    "_PREVIEW_WARM_SIZES",
    "_PREVIEW_WEBP_QUALITY",
    "_PRINTER_QUEUES_MAX",
    "_PRINTER_SCOPES",
    "_RATE_LIMIT_MAX_KEYS",
    "_RATE_LIMIT_SWEEP_INTERVAL",
    "_SCRUB_RE",
    "_SERVER_COUNT_LOCK",
    "_SERVER_PAGE_OFFICE_EXTS",
    "_SIMPLEX_MAX_CHARS",
    "_SIMPLEX_MAX_PAGE",
    "_SIMPLEX_MAX_PAGES",
    "_SIMPLEX_MAX_RANGE_SPAN",
    "_SIO_GATE_MAX_QUERY",
    "_SIO_GATE_STATS",
    "_START_PRINT_FAST_LIMIT",
    "_START_PRINT_MAX",
    "_START_PRINT_SLOW_GAP",
    "_STATUS_LABELS_ZH",
    "_STATUS_PRIORITY",
    "_TEMP_UPLOAD_NAME_RE",
    "_TEXT_UPLOAD_EXTS",
    "_UNSAFE_MD_PATTERNS",
    "_UPLOAD_EXT_FAMILIES",
    "_WX_LOGIN_SEM",
    "_analysis_push_sid",
    "_claim_cache",
    "_claim_lock",
    "_client_round_robin_idx",
    "_client_round_robin_lock",
    "_collect_cond",
    "_collect_logs_lock",
    "_collect_request_id",
    "_collect_sem",
    "_device_pin_cache",
    "_device_pin_lock",
    "_device_secrets_lock",
    "_devices_cache",
    "_devices_lock",
    "_event_bucket_stats",
    "_event_buckets",
    "_event_buckets_lock",
    "_last_page_analysis_push",
    "_last_page_analysis_push_lock",
    "_local_thumb_prune_lock",
    "_local_thumb_prune_ts",
    "_log_browse_cond",
    "_log_browse_lock",
    "_log_browse_seq",
    "_md5_index_lock",
    "_paper_prices_cache",
    "_paper_prices_lock",
    "_preview_caps",
    "_preview_fail_cache",
    "_preview_meta_index_cache",
    "_preview_page_locks",
    "_rate_limits",
    "_rate_limits_last_sweep",
    "_rate_limits_lock",
    "_rate_limits_stats",
    "_sid_to_client",
    "_soffice_path",
    "_stack_intent_dispatched",
    "_stack_intent_lock",
    "_start_print_attempts",
    "_start_print_lock",
    "_token_version_cache",
    "_token_version_lock",
    "_wx_http",
    "db_lock",
    "printer_clients",
    "printer_clients_lock",
    "printer_modes",
    "printer_modes_lock",
    "printer_stack_results",
    "printer_stack_state",
    "printer_stack_state_lock",
    "printer_stack_waiters",
    "pushed_tasks",
    "pushed_tasks_lock",
)
