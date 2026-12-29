"""
cloud_client.py — 云打印任务接收模块
通过 SocketIO 连接云端后端，接收小程序提交的打印任务，
下载文件，与主界面 GUI 通过 PySide6 Signal 通信。

架构:
  CloudClient (QObject)
    ├── SocketIO 长连接 (python-socketio)
    ├── HTTP 拉取 (requests) 作为补充
    ├── 后台文件下载
    └── PySide6 Signal 发射到 GUI 主线程
"""

from __future__ import annotations

import errno
import hashlib
import json
import logging
import os
import random
import re
import shutil
import socket
import tempfile
import threading
import time
import urllib.parse
import uuid
from datetime import datetime
from typing import Optional
from urllib.parse import quote

import requests as http_requests

from PySide6.QtCore import QObject, Signal

import staging  # 云端下载文件落到暂存目录（%APPDATA%，抗临时目录清理；见 staging.py）
import net_direct  # 云端直连：绕开系统/环境代理（代理异常会让长连接卡死；见 net_direct.py）
import retention  # 本地副本生命周期：保留期夹紧 / PDF 缓存清理 / 启动扫描（见 retention.py）

logger = logging.getLogger(__name__)

# ===== S0-06：日志脱敏（安全加固计划 §S0-06 动作 3）=====
# requests 的异常文本里带**完整 URL**（含 ?token=…），这些行会落进 logs/*.log。
# 在 logger 上挂一道过滤器：本模块任何日志记录都先过 scrub，再交给 handler ——
# 比逐处改 f-string 可靠（漏一处就漏一条凭据）。
_SECRET_QUERY_RE = re.compile(r"([?&](?:token|t|key|access_token)=)[^&\s\"'<>]+", re.I)


def scrub_secrets(text):
    """把 URL 查询串里的 token / t / key / access_token 值替换成 ***。"""
    if not text:
        return text
    try:
        return _SECRET_QUERY_RE.sub(r"\1***", str(text))
    except Exception:
        return "[scrub-failed]"


# 断开原因（python-socketio 5.x 把 engineio 的 reason 传给 disconnect 回调；旧版/桩不传）
# 光有「已断开云端连接」这行，事后分不清是本机退出、服务端踢人，还是网络/VPN 抖动。
_DISCONNECT_REASONS = {
    "client disconnect": "本机主动断开",
    "server disconnect": "服务端断开：别处用同一设备号登录，或后端重启",
    "transport error": "传输中断：断网 / VPN·代理抖动 / 心跳无响应",
}


def disconnect_hint(reason) -> str:
    """把断开原因翻成一句人话，接在「已断开云端连接」后面（空串 = 这次拿不到原因）。"""
    text = str(reason or "").strip()
    if not text:
        return ""
    return f"（原因：{_DISCONNECT_REASONS.get(text, text)}）"


def auth_headers(token: str, client_id: str = "") -> dict:
    """S1-01：printer token 一律走 `X-Printer-Token` 请求头。

    旧写法把 token 拼进 URL query（`?token=…`），它会落进 nginx access.log、代理日志、
    requests 异常文本与截图里 —— 等于把全站钥匙反复写在日志里。服务端 `_get_printer_token()`
    头优先、query 仅作旧客户端兼容（过渡期），客户端不再使用 query。

    2026-11-03（HN20261103-0014/0035/0036「接单设备」空白）起再带 `X-Client-Id`：订单
    归属的设备身份做成**会话级请求头**，后端优先读 payload.client_id、缺字段时回落此头。
    这样以后任何新增上报路径都不会因为忘写 payload 字段而丢归属。
    """
    h = {"X-Printer-Token": token} if token else {}
    cid = str(client_id or "").strip()
    if cid:
        h["X-Client-Id"] = cid
    return h


# ── 验收套件闸门（2026-11-23 现场事故后加的硬闸门）──────────────────────────
# 事故：本机 device token 被轮换两次（17:45:08 / 17:45:48），正在跑的客户端手里还是旧
# token ⇒ WS 握手一直 403「连接失败: Unexpected status code 403」，店主的机器整段掉线。
# 「签发本机 token」是**有副作用的写操作**（服务端立刻作废该设备的旧 token），任何测试都
# 不该在生产上做。所以：`other/tests/run_all.py` 给所有子进程注入
# HN_NO_DEVICE_TOKEN_ROTATE=1，`request_device_token()` 一见这个变量就直接拒绝（不联网）。
TOKEN_ROTATE_ENV = "HN_NO_DEVICE_TOKEN_ROTATE"


def token_rotation_blocked() -> bool:
    """当前进程是否被禁止签发/轮换本机 token（验收套件用）。"""
    return str(os.environ.get(TOKEN_ROTATE_ENV, "")).strip() not in ("", "0", "false", "False")


# 握手/请求被拒的判据：engineio 把「HTTP 非 2xx」包成 ConnectionError，文本形如
# `Unexpected status code 403 in server response`；requests 侧则是 HTTPError/状态码。
_AUTH_REJECT_HINTS = ("status code 401", "status code 403", "401 Unauthorized", "403 Forbidden")


def looks_like_auth_reject(exc) -> bool:
    """这个异常像不像「token 被拒」（401/403），而不是网络问题？"""
    text = str(exc or "")
    return any(h in text for h in _AUTH_REJECT_HINTS)


class DeviceTokenError(RuntimeError):
    """自签本机 token 失败（status_code=0 表示网络/其它异常，允许稍后重试）。"""

    def __init__(self, message: str, status_code: int = 0):
        super().__init__(message)
        self.status_code = int(status_code or 0)


class _SecretScrubFilter(logging.Filter):
    """logging.Filter：命中敏感查询参数就改写记录（不改变是否输出）。"""

    def filter(self, record):
        try:
            msg = record.getMessage()
            scrubbed = scrub_secrets(msg)
            if scrubbed != msg:
                record.msg = scrubbed
                record.args = ()
        except Exception:
            pass
        return True


logger.addFilter(_SecretScrubFilter())

# ---------- 常量 ----------

HEARTBEAT_INTERVAL = 30
RECONNECT_BASE_DELAY = 2
RECONNECT_MAX_DELAY = 120
# 建连超时：engineio 的 request_timeout 默认仅 5s，握手 GET 与 polling POST 都用它，
# 校园网/代理抖动时很容易整轮失败（日志里的 Read timed out / SSL EOF / 连接超时都属此类），
# 放宽到 20s 让「慢但通」的链路能连上；namespace 等待须 ≥ 它，否则会被自己掐断。
CONNECT_REQUEST_TIMEOUT = 20
CONNECT_WAIT_TIMEOUT = 25
# 断线期间 HTTP 兜底拉单间隔。必须小于服务端 CLIENT_HEARTBEAT_TIMEOUT（90s）——
# 设备「在线」只看服务端心跳，间隔大于它就会在两次轮询之间被判离线。
PULL_FALLBACK_INTERVAL = 45
# S1-09：兜底拉单是**自调度**轮询（上一轮跑完才排下一轮），失败按 1.5× 指数退避。
# 退避上限 180s **大于** PULL_FALLBACK_INTERVAL 的 90s 心跳约束 —— 这是有意的取舍：
# 退避只在"这条 HTTP 通道连续失败、且 socket 已断"时发生，此时推送路径本来就到不了本机，
# 服务端把设备标离线是**如实反映**；订单不会丢（留在服务端 queued），下一次拉通即补发，
# socket 一恢复则 delay 立刻回基线。换成"6 秒一次死磕一个 502"只会刷屏并把线程占满。
PULL_FALLBACK_BACKOFF_FACTOR = 1.5
PULL_FALLBACK_BACKOFF_MAX = 180
STATUS_QUEUE_MAX = 5000        # status_queue.json 队列上限，超出丢弃最旧条目
MAX_AUTH_FAIL_RETRIES = 6      # auth_fail 最大自动重连次数，之后停止并保持提示

# ---------- 日志回报协议（与后端 /api/log/* 对齐）----------
# V2 = 「按文件拉取」：服务端先要 log_files 清单，再按 request_log_chunk 分片读。
# 老（V1）路径是整份日志塞一个 logs 事件 —— 那是 2026-12-03 现场「拉日志必掉线」的根因：
# 服务端 engineio 的 max_http_buffer_size=262144，而 python-socketio 走
# ensure_ascii=True，中文 3 字节 UTF-8 会膨胀成 6 字节 \uXXXX ⇒ 165KB 日志≈1MB JSON
# ⇒ 服务端抛 'packet is too large' 直接拆连接。所以这里所有出站日志都必须过
# daily_log.clip_for_json，且单帧预算留足余量（160KB << 256KB）。
LOG_PROTO = 2
LOG_JSON_MAX_BYTES = 160 * 1024   # 单帧 JSON 预算（含引号/键名）
LOG_CHUNK_BYTES = 48 * 1024       # 单个分片的原始字节（中文最坏膨胀 2 倍 → 96KB JSON）
LOG_TAIL_BYTES = 64 * 1024        # 老 collect_all 只收尾部这么多（原 200KB，超帧）

# 订单状态中文名（与收支清算 settlement.html 的 STATUS_LABELS 同源）——
# 人工订正通知（order_canceled 且 reason=="manual_fix"）用它把后端 status 翻成中文再入文案，
# 避免把英文状态名直接露给操作员。
ORDER_STATUS_LABELS_CN = {
    "sent": "已完成", "failed": "失败", "timeout": "超时", "canceled": "已取消", "rejected": "被打回",
    "abandoned": "放弃打印", "printing": "待添加", "queued": "排队中",
    "accepted": "已添加", "reserved": "已预留", "offline_unknown": "断线未知",
    "scheduled": "已预约", "waiting": "等待打印", "downloading": "文件传输中",
}


def order_status_label_cn(status) -> str:
    """订单状态 → 中文名；未知状态原样返回（别吞掉信息）。"""
    s = str(status or "")
    return ORDER_STATUS_LABELS_CN.get(s, s)


_CACHE_ENGINE_SUFFIXABLE = ("word", "wps")
# 哪些扩展名的 PDF 产物随引擎变化、缓存 key 必须带引擎身份。
# 2026-11-25 把 `.doc` 也纳入：WPS 生成的 `.doc` 页码是页脚文本框，Word 渲染会把
# 「12/13」打成一个「1」（实测同一份 `计科2504朱佳琳.doc`：WPS 版 12/13、Word 版 1/1）
# ⇒ `.doc` 的渲染**不是**与引擎无关，必须像 `.docx` 一样按引擎隔离，否则改了引擎
# （或识别出作者是 WPS）之后仍会命中旧 Word 产物。
# `.wps`（WPS 老格式）同理：默认固定 WPS，但换引擎/降级 LibreOffice 时产物不同。
# `.rtf` 也按引擎隔离（Word/WPS/LibreOffice 折行与字体替换不同）。
_CACHE_ENGINE_ISOLATED_EXTS = (".doc", ".docx", ".wps", ".rtf")
# 演示文稿的缓存 key 还额外带版式签名（见 `ppt_printer.cache_key`），与上面只按
# 引擎隔离的 Word 格式不同：云端按纯 MD5 的通用预查拿不到引擎/版式，必须保守跳过。
_PPT_PDF_EXTS = (".ppt", ".pptx", ".dps")
# 表格的缓存 key 带表格引擎 + 版式签名（见 `xlsx_printer.cache_key`），分析侧同样
# 不能按纯 MD5 通用缓存命中，否则用户配的版式在页数分析阶段被旧产物顶掉。
_XLSX_PDF_EXTS = (".xls", ".xlsx", ".et")
# Markdown 的 PDF 产物也随引擎变化（wkhtmltopdf 与 Chromium 的折行、断页、
# 中文字体回退都不一样）⇒ 缓存 key 必须带引擎身份（Phase 0.3）。
_CACHE_MD_EXTS = (".md", ".markdown", ".mdown", ".mkd")
_CACHE_MD_ENGINES = ("wkhtmltopdf", "browser", "pandoc")   # auto 不加后缀（兼容老缓存）
_CACHE_MD_TAGS = tuple("md" + e for e in _CACHE_MD_ENGINES)


def md_cache_tag(md_engine: str) -> str:
    """Markdown 引擎 → 缓存后缀（`mdwkhtmltopdf` / `mdbrowser` / `mdpandoc`）。

    `auto`（默认）与空值返回 ""：改动前落盘的 md 缓存继续命中，不白转一遍。
    """
    e = str(md_engine or "").strip().lower()
    return ("md" + e) if e in _CACHE_MD_ENGINES else ""


def available_md_engines_csv() -> str:
    """本机可用 Markdown 引擎（逗号分隔，随连接/拉取/心跳上报后端按设备能力展示）。"""
    try:
        from converter import available_md_engines  # noqa: PLC0415
        return ",".join(available_md_engines())
    except Exception:  # noqa: BLE001
        return "auto"


def local_default_md_engine() -> str:
    """本机「默认任务参数」里的 Markdown 引擎（后端未指定 md_engine 时跟随它）。

    读的是用户真实配置（paths.config_path() → PrinterConfig.load）；读失败/异常一律
    回落 auto（宁可退回老行为，也不要让后台分析线程因配置问题静默死掉）。
    """
    try:
        import paths as _paths  # noqa: PLC0415
        from printer_config import PrinterConfig, effective_md_engine  # noqa: PLC0415
        cfg = PrinterConfig.load(_paths.config_path())
        return effective_md_engine(None, cfg.task_options())
    except Exception:  # noqa: BLE001
        return "auto"


def resolve_task_md_engine(md_engine) -> str:
    """云端任务/分析请求的 md_engine 生效值：显式值原样（auto 也是显式），空 ⇒ 本机默认。"""
    e = str(md_engine or "").strip().lower()
    if e in ("auto", "wkhtmltopdf", "browser", "pandoc"):
        return e
    return local_default_md_engine() or "auto"


class _LayoutAwareConverter:
    """给 converter.convert 叠加 Office 生效版式参数的薄代理（页数分析内部用）。

    保持分析路径只有一处转换调用、且参数仍是 temp_dl / from_cloud / allow_cloud_com 的
    既有形态（安全验收按它核对来源/COM 闸门），版式参数由代理合并进 kwargs，不改变
    调用点本身。
    """

    def __init__(self, converter, layout_kwargs):
        self._converter = converter
        self._layout_kwargs = dict(layout_kwargs or {})

    def convert(self, *args, **kwargs):
        merged = dict(kwargs)
        for key, value in self._layout_kwargs.items():
            merged.setdefault(key, value)
        return self._converter.convert(*args, **merged)


def _cache_index_guard_ctx(obj):
    """取缓存索引共享锁；验收存根只 stub _load/_save_index 时退化为无锁空上下文。"""
    fn = getattr(obj, "_cache_index_guard", None)
    if fn is None:
        from contextlib import nullcontext
        return nullcontext()
    return fn()


def cache_engine_for(source_ext_or_path: str, engine: str, md_engine: str = "") -> str:
    """缓存 key 的引擎后缀判定 —— 写侧 / 读侧 / 打印侧的**唯一**口径。

    规则：**`.doc` / `.docx` / `.wps` / `.rtf` 且引擎 ∈ {word, wps}** 才返回引擎名（key 里加 `_e{engine}`），
    其余一律返回 ""。理由：这两种格式的渲染结果随引擎变化（docx 的 WPS 特殊布局、
    `.doc` 的 WPS 页脚文本框页码都会被 Word 渲染错），必须按引擎隔离缓存；
    图片/PDF/TXT 的渲染与引擎无关，加后缀只会让同一个文件在写侧与读侧算出不同的键。

    `.md` 的另一维是 `md_engine`（Phase 0.3）：非 auto 返回 `md{engine}`（见 `md_cache_tag`）。

    这个函数存在的意义就是**杜绝判定漂移**：原先三处各写各的 ——
    写侧 `gui.py::_start_convert_worker` 只看 `job.engine`，读侧与打印侧却还看扩展名，
    而 `job.engine` 对图片/PDF/TXT 默认就是 "word"
    ⇒ 写 `{md5}_eword.pdf`、读 `{md5}.pdf`，本地拖入的文件缓存**永不命中**
    （每次都要重新转换），云端下载的（无后缀）却能命中 —— 正好解释"云端不反复转换、
    本地拖入才反复转换"的分裂现象。

    ⚠ 2026-11-25 起 `.doc` 也带后缀：升级前按纯 MD5 落盘的 `.doc` 缓存不再命中
    （那正是"引擎身份不明"的旧产物），下次会按识别出的引擎重转一次，旧文件由保留期
    清理回收。这比继续复用一份不知道谁转的 PDF 划算。

    参数可传路径或裸扩展名（`".docx"` / `"a.docx"` / `"D:/x/a.docx"` 均可）。
    """
    s = str(source_ext_or_path or "")
    ext = s.lower() if s.startswith(".") else os.path.splitext(s)[1].lower()
    if ext in _CACHE_ENGINE_ISOLATED_EXTS:
        return engine if engine in _CACHE_ENGINE_SUFFIXABLE else ""
    if ext in _CACHE_MD_EXTS:
        return md_cache_tag(md_engine)
    return ""


def pdf_cache_key(source_md5: str, image_orientation: str = "", engine: str = "") -> str:
    """PDF 缓存 key：图片显式方向（landscape/portrait）时加方向后缀；docx 转换引擎
    （word/wps）不同渲染结果不同，必须按引擎分开缓存，否则改引擎后仍命中旧引擎 PDF
    （WPS 特殊布局被 Word 引擎转换的错误 PDF 会被永久复用）。其余用纯 MD5（向后兼容既有缓存）。
    Markdown 引擎标签（`mdwkhtmltopdf` 等）同样追加，格式为 `{md5}_{tag}`。

    ⚠ 本函数**盲信**传入的 engine —— 调用方必须先用 cache_engine_for() 归一，
    否则会重演"写侧 _eword / 读侧无后缀、缓存永不命中"。"""
    parts = source_md5
    if image_orientation in ("landscape", "portrait"):
        parts = f"{parts}_{image_orientation}"
    if engine in _CACHE_ENGINE_SUFFIXABLE:
        parts = f"{parts}_e{engine}"
    elif engine in _CACHE_MD_TAGS:
        parts = f"{parts}_{engine}"
    return parts


def resolve_cached_page_count(meta: dict | None, pdf_path: str, info_fn=None) -> int:
    """缓存命中时的页数：索引里的 0 只是「下载时还没数页」的占位，**不能当真页数**。

    现场（2026-11-24 日志体检 §2.3）：`_save_pdf_to_cache(..., page_count=0)` 是正常写法
    —— 下载完成时注释就写着"页数在打印时确定"（cloud_client.py `_download_file_inner`）。
    可云端的缓存命中分支见 0 就跳过 `get_pdf_info`、直接记「→ 0 页」，那 0 又进了报价
    （11-23 22:20 记 0 页、22:32 同一单实际打了 20 页）。

    所以判据是「索引正数就用索引；<=0 就回 PDF 本身数」——用的是**同一把 `get_pdf_info`**，
    不另立计费口径（硬规矩 7），也不替它编数字。
    """
    try:
        n = int((meta or {}).get("page_count") or 0)
    except (TypeError, ValueError):
        n = 0
    if n > 0:
        return n
    try:
        fn = info_fn
        if fn is None:
            from pdf_printer import get_pdf_info as fn  # noqa: PLC0415
        info = fn(pdf_path) or {}
        return int(info.get("page_count", 0) or 0)
    except Exception as e:  # noqa: BLE001
        logger.warning(f"缓存命中回读页数失败: {pdf_path} ({e})")
        return 0


def get_cached_pdf_path(source_md5: str, image_orientation: str = "") -> str | None:
    """模块级函数：检查 PDF 缓存（供 PrintWorker 使用）。
    返回缓存 PDF 路径，无缓存返回 None。"""
    if not source_md5:
        return None
    import paths as _paths
    cache_dir = _paths.pdf_cache_dir()
    pdf_path = os.path.join(cache_dir, pdf_cache_key(source_md5, image_orientation) + ".pdf")
    if os.path.isfile(pdf_path):
        return pdf_path
    return None


def _header_filename(content_disposition: str) -> str:
    """从 Content-Disposition 取文件名：**优先 RFC 5987 的 `filename*=`**（percent-encoded
    UTF-8），回退 `filename="..."` / `filename=...`。

    为什么要先看 filename*：Flask/Werkzeug 的 `send_file(download_name=<中文名>)` 会把
    **非 ASCII 名走 ASCII 兜底**（`encode("ascii", "ignore")`），于是头长这样：
        attachment; filename=.pdf; filename*=UTF-8''%E4%B8%89%E9%A1%B5...pdf
    纯中文名在 `filename=` 里被吃光、只剩 `.pdf`，真名只在 `filename*=` 里。只读第一个
    `filename=` 的实现会拿到 `.pdf`（点开头被 os.path.splitext 当成"没扩展名" → 类型判定
    为空 → 打印失败），线上 2026-10 中文名云端订单全中招（#1004~#1007）。"""
    cd = str(content_disposition or "")
    if not cd:
        return ""
    m = re.search(r"filename\*\s*=\s*(?:([\w-]+)'([\w-]*)')?([^;]+)", cd, re.I)
    if m:
        raw = (m.group(3) or "").strip().strip('"')
        try:
            return urllib.parse.unquote(raw, encoding=(m.group(1) or "utf-8"), errors="replace")
        except Exception:
            return urllib.parse.unquote(raw)
    m = re.search(r'filename\s*=\s*(?:"([^"]*)"|([^;]+))', cd, re.I)
    return ((m.group(1) or m.group(2) or "").strip() if m else "")


def resolve_download_name(task_file_name: str, content_disposition: str = "",
                          task_id: int = 0) -> str:
    """决定云端任务下载后的**落盘文件名**（纯函数，便于验收）。

    优先级：**任务自带的名字**（推送 payload 里本来就是对的） > 响应头。
    再用 basename + 非法字符净化；最后保证"主名不为空"——形如 `.pdf` 的点开头名字会被
    `os.path.splitext` 当成没有扩展名，必须补一个安全主名，否则下游类型判定失败。"""
    name = str(task_file_name or "").strip()
    if not name:
        name = _header_filename(content_disposition)
    name = os.path.basename(name.replace("\\", "/")).strip()
    name = re.sub(r'[\\/:*?"<>|\x00-\x1f]', "_", name).strip()
    base = f"cloud_task_{task_id}" if task_id else "cloud_task"
    if not name:
        return base + ".dat"
    if name.startswith("."):
        rest = name[1:]
        return f"{base}.{rest}" if rest else base + ".dat"
    return name


# ---------- 下载重试（瞬时网络错误）----------
# 2026-11-04 现场：早上 08:19 两单（#2310 / #2311）下载时分别撞上
#   SSLError(SSLEOFError(8, '[SSL: UNEXPECTED_EOF_WHILE_READING] ...'))
#   ConnectionResetError(10054, '远程主机强迫关闭了一个现有的连接。')
# 旧代码只重试「MD5 不一致」，网络一抖就直接判死（任务 error + 上报打印失败），
# 用户那边表现为「打印机自己的电脑断开了一个远程连接」。店里网络本来就会抖
# （VPN/代理/校园网聚合都会掐掉长连接），所以下载要把**瞬时**错误和真正的 4xx
# 业务拒绝分开：瞬时错误退避重试，4xx 立刻放弃（文件没了就是没了，重试没意义）。
_DOWNLOAD_NET_ATTEMPTS = 4          # 含首次，最多 4 次（约 1+3+6=10s 额外等待）
_DOWNLOAD_NET_BACKOFF = (1.0, 3.0, 6.0)


class _DownloadMD5Mismatch(ValueError):
    """下载完成但 MD5 与后端声明不一致（内容级错误，不是网络抖动）。"""


def _is_transient_download_error(err: BaseException) -> bool:
    """判断下载异常是「网络抖动」（可重试）还是「别再试了」。"""
    if isinstance(err, _DownloadMD5Mismatch):
        return True                      # 内容不一致也值得再下一次（旧行为就是重试一次）
    # HTTP 状态要先判：requests 的 RequestException 继承 IOError（= OSError），
    # 放到 OSError 分支后面会被当成"磁盘错误"直接放弃（408/5xx 就再也重试不了）。
    status = getattr(getattr(err, "response", None), "status_code", None)
    if isinstance(status, int):
        # 408/425/429 与 5xx 是"服务端/链路暂时不行"；其余 4xx 是业务拒绝
        return status in (408, 425, 429) or status >= 500
    if isinstance(err, (http_requests.exceptions.ConnectionError,
                        http_requests.exceptions.Timeout,
                        http_requests.exceptions.ChunkedEncodingError,
                        http_requests.exceptions.ContentDecodingError,
                        ConnectionError, TimeoutError, socket.timeout)):
        # SSLError / ConnectionResetError / ChunkedEncodingError 都落在这些类型里
        return True
    if isinstance(err, OSError):
        # 裸 OSError 只在**网络型 errno** 时重试；磁盘写满/无权限重试没意义
        _net_errnos = {getattr(errno, n) for n in (
            "ECONNRESET", "ECONNABORTED", "EPIPE", "ETIMEDOUT", "ENETDOWN",
            "ENETUNREACH", "EHOSTUNREACH", "ENOTCONN") if hasattr(errno, n)}
        return getattr(err, "errno", None) in _net_errnos
    return False


def _purge_partial(path: str) -> None:
    """删掉失败/重试前残留的半截文件（不抛异常）。"""
    if not path:
        return
    try:
        if os.path.isfile(path):
            os.remove(path)
    except OSError:
        pass


# ---------- CloudTask 数据结构 ----------

class CloudTask:
    """云端打印任务的数据封装"""
    __slots__ = (
        "task_id", "order_id", "order_number", "file_name", "copies", "duplex",
        "page_range", "download_url", "created_at",
        "local_path", "download_progress", "status",
        "error_message", "source_md5",
        # 2026-11-19 阶段二：云端 files.id —— 回传首页缩略图要用（旧后端不下发 ⇒ 空串）
        "file_id",
        "image_orientation",
        "delivery_enabled", "delivery_location", "urgency", "cover_page", "cover_page_price",
        "owner_name", "is_admin_print",
        # 2026-10-26 方案 B：该文件的上传者是不是管理员（挡住"顾客上传→人工订正成自打→COM"）
        "uploader_is_admin",
        # 2026-12：顾客订单标签页归属 = 下单用户绑定的成员名（后端从收支清算成员绑定反查）
        "bound_owner_name",
        # 订单备注与来源（本地工具云端任务列表展示：成员/来源/备注列）
        "remark", "source",
        "auto_print",
        # 无障碍打印预约（此前 __init__ 已赋值但这些字段漏在 __slots__ 之外 → 构造必报 AttributeError）
        "schedule_mode", "scheduled_at", "scheduled_ts", "schedule_frozen",
        # 2026-12-07：服务器时间（epoch 秒）。接收端据此修正本机时钟偏差再算预约到点；
        # 旧后端不下发 ⇒ 0，行为与改动前一致。
        "server_ts",
        # S1-03：服务端该文件的保留期（小时；0 = 服务端未指定，本地回落默认 24h）
        "retention_hours",
        # 2026-11-02 用户需求：每文件的「封面单独打印」（所列页单面）与「排除末尾空白页」。
        # 后端 order_files.simplex_pages / blank_tail_exclude → task_msg["options"] 下发。
        "simplex_pages", "blank_tail_exclude",
        # 2026-12：每文件的 Markdown 转换引擎（order_files.md_engine，经 options 下发）。
        "md_engine",
        # 2026-12 收官功能包：颜色模式 / 对照 / 通用每版多页
        "color_mode", "collate", "pages_per_sheet",
    )

    def __init__(self, data: dict):
        options = data.get("options", {})
        self.task_id: int = data.get("task_id", data.get("id", 0))
        self.order_id: int | None = data.get("order_id")
        self.order_number: str = data.get("order_number", "")
        self.file_name: str = data.get("file_name", data.get("file", ""))
        # 云端 files.id（2026-11-19 阶段二：本地回传首页缩略图要用它）。旧后端不下发 ⇒ 空串。
        self.file_id: str = data.get("file_id", "") or ""
        self.copies: int = int(options.get("copies", data.get("copies", 1)) or 0)  # P1: or 0 防御空值
        self.duplex: str = options.get("duplex", data.get("duplex", "on")) or "on"
        self.page_range: str = options.get("page_range", data.get("page_range", "")) or ""
        self.download_url: str = data.get("download_url", data.get("file_url", "")) or ""
        self.created_at: str = data.get("created_at", "")

        # 本地状态
        self.local_path: str = ""
        self.download_progress: int = 0
        self.status: str = "pending"  # pending | downloading | ready | accepted | rejected | error
        self.error_message: str = ""
        self.source_md5: str = data.get("source_md5", "") or ""  # 后端传来的文件 MD5，用于 PDF 缓存查找
        # 图片打印方向（仅图片文件有意义）：auto | landscape | portrait
        self.image_orientation: str = options.get("image_orientation", data.get("image_orientation", "auto")) or "auto"
        # 附加服务（来自前端订单配置，传递给本地标签页）
        self.delivery_enabled: bool = bool(data.get("delivery_enabled", False))
        self.delivery_location: str = data.get("delivery_location", "") or ""
        self.urgency: str = data.get("urgency", "低") or "低"
        self.cover_page: bool = bool(data.get("cover_page", False))
        self.cover_page_price: float = float(data.get("cover_page_price", 0.10) or 0.10)
        # v24.1：订单归属（管理员自行打印标记随任务下发，本地标签页预勾选）
        self.owner_name: str = data.get("owner_name", "") or ""
        self.is_admin_print: bool = bool(data.get("is_admin_print", False))
        # 2026-10-26 方案 B：文件上传者是否管理员（后端按 files.openid 算好；旧后端不传 ⇒ False）
        self.uploader_is_admin: bool = bool(data.get("uploader_is_admin", False))
        # v5.24：顾客订单标签页的默认归属 = 下单用户绑定的成员名（后端反查成员绑定表）
        self.bound_owner_name: str = data.get("bound_owner_name", "") or ""
        # 订单备注（提交时填写的附加说明）与来源（wechat/app/local），供云端任务列表展示
        self.remark: str = data.get("remark", "") or ""
        self.source: str = data.get("source", "") or ""
        self.auto_print: bool = bool(data.get("auto_print", False))  # 无障碍打印
        # 无障碍打印预约形式：now | at | countdown（'now' 即立即开始）
        self.schedule_mode: str = data.get("schedule_mode", "now") or "now"
        self.scheduled_at: str = data.get("scheduled_at", "") or ""     # 绝对时间 "%Y-%m-%d %H:%M:%S"
        self.scheduled_ts: int = int(data.get("scheduled_ts", 0) or 0)  # epoch 秒，本地到点自触发
        self.schedule_frozen: bool = bool(data.get("schedule_frozen", False))
        # 2026-12-07：服务端校时（0 = 旧后端/未提供，按本机时钟走，行为不变）
        try:
            self.server_ts: int = int(data.get("server_ts", 0) or 0)
        except (TypeError, ValueError):
            self.server_ts = 0
        # S1-03：该文件的保留期（后端随任务下发，0 = 未指定 → 本地按默认 24h 清理）
        try:
            self.retention_hours: int = int(data.get("retention_hours", 0) or 0)
        except (TypeError, ValueError):
            self.retention_hours = 0
        # 2026-11-02：每文件的「封面单独打印」/「排除末尾空白页」（旧后端不下发 ⇒ 空/False，
        # 行为与改动前完全一致）。空串 = 未启用；非空 = 用户填的页（如 "1,16-23"）。
        self.simplex_pages: str = (options.get("simplex_pages", data.get("simplex_pages", "")) or "").strip()
        self.blank_tail_exclude: bool = bool(options.get(
            "blank_tail_exclude", data.get("blank_tail_exclude", False)))
        # Markdown 引擎（2026-12）："" = 未指定（跟随本机默认）；合法值原样保留。
        # 非法/未知一律按 ""（不回退 auto 字符串 —— 空串才表示"跟随本机全局默认"）。
        _md_eng_raw = options.get("md_engine", data.get("md_engine", ""))
        _md_eng = str(_md_eng_raw or "").strip().lower()
        self.md_engine: str = _md_eng if _md_eng in ("auto", "wkhtmltopdf", "browser", "pandoc") else ""
        _cm_raw = str(options.get("color_mode", data.get("color_mode", "grayscale")) or "grayscale").strip().lower()
        self.color_mode: str = _cm_raw if _cm_raw in ("grayscale", "bw", "color") else "grayscale"
        _col_raw = options.get("collate", data.get("collate", True))
        self.collate: bool = True if _col_raw is None else (
            _col_raw.strip().lower() not in ("0", "false", "no", "off")
            if isinstance(_col_raw, str) else bool(_col_raw)
        )
        try:
            _nup_raw = int(options.get("pages_per_sheet", data.get("pages_per_sheet", 1)) or 1)
        except (TypeError, ValueError):
            _nup_raw = 1
        self.pages_per_sheet: int = _nup_raw if _nup_raw in (1, 2, 4, 6, 8, 16) else 1

    def to_dict(self) -> dict:
        return {
            "task_id": self.task_id,
            "order_id": self.order_id,
            "order_number": self.order_number,
            "file_name": self.file_name,
            "copies": self.copies,
            "duplex": self.duplex,
            "page_range": self.page_range,
            "download_url": self.download_url,
            "created_at": self.created_at,
            "local_path": self.local_path,
            "download_progress": self.download_progress,
            "status": self.status,
            "error_message": self.error_message,
            "source_md5": self.source_md5,
            "image_orientation": self.image_orientation,
            "owner_name": self.owner_name,
            "is_admin_print": self.is_admin_print,
            "uploader_is_admin": self.uploader_is_admin,
            "bound_owner_name": self.bound_owner_name,
            "retention_hours": self.retention_hours,
            "simplex_pages": self.simplex_pages,
            "blank_tail_exclude": bool(self.blank_tail_exclude),
            "md_engine": self.md_engine,
            "color_mode": self.color_mode,
            "collate": bool(self.collate),
            "pages_per_sheet": int(self.pages_per_sheet),
            "server_ts": int(getattr(self, "server_ts", 0) or 0),
        }


# ---------- CloudClient ----------

def parse_stack_command(data) -> dict:
    """解析后端下发的 `set_stack_mode` 载荷（2026-11 攒批离线期望）。

    `reason == "offline_intent"` 表示这不是"现在有人点了开关"，而是**用户离线时记下的
    期望值**，设备一上线就补发过来（同一个事件，只在载荷里多一个 reason）。
    这种指令设备端必须先跟本地 `duplex_stack_mode` 比对：一致就直接回报，
    不一致才走既有切换路径（含"忙"闸门）—— 不能当成一次新的点击去执行。

    返回 {"enable": bool, "by": str, "reason": str, "request_id": str, "intent": bool}
    """
    payload = dict(data) if isinstance(data, dict) else {}
    reason = str(payload.get("reason") or "").strip()
    return {
        "enable": bool(payload.get("enable")),
        "by": str(payload.get("by") or ""),
        "reason": reason,
        "request_id": str(payload.get("request_id") or ""),
        "intent": reason == "offline_intent",
    }


class CloudClient(QObject):
    """云端打印任务客户端。

    在后台线程中维护 SocketIO 长连接，接收实时推送的打印任务。
    所有 UI 更新通过 PySide6 Signal 发射到主线程。

    用法:
        client = CloudClient(api_url, ws_url, token, client_id)
        client.task_received.connect(on_task)
        client.connection_changed.connect(on_conn_change)
        client.start()
        ...
        client.accept_task(task_id)   # 接受任务并下载文件
        client.stop()
    """

    # ── 信号 ──
    task_received = Signal(object)        # CloudTask — 收到新任务
    task_updated = Signal(object)         # CloudTask — 任务状态更新（下载进度等）
    connection_changed = Signal(bool)     # True=已连接, False=已断开
    status_message = Signal(str)          # 日志消息
    # int=order_id, list=task_ids, str=人工订正后的状态（普通用户取消为 ""）— 订单不可再打印
    order_canceled = Signal(int, list, str)
    start_print = Signal(int, int, list, int)  # 预约单到点/解除冻结：order_id, scheduled_ts, task_ids, server_ts
    auth_failed = Signal(str)             # 认证失败（含消息），GUI 可连接此信号提示用户
    printer_state = Signal(object)        # 接单状态 dict（is_active/active_owner_name/...）— 2026-11
    stack_mode_requested = Signal(bool, str)  # 移动端下发切换「🖐 攒批模式」：enable, 操作者 — 2026-10
    # 云端**离线期望**补发（2026-11 需求 2）：reason=offline_intent 时走这条 —— enable, 操作者, request_id
    stack_intent_requested = Signal(bool, str, str)
    # S1-01：启动时用迁移全局 TOKEN 换到本机专用 token（GUI 收到后写入 print_config 并持久化）
    token_issued = Signal(str, list)      # 新 token, scopes
    token_invalid = Signal()              # 本机 token 被吊销/失效 → GUI 清除已保存的本机 token
    # 云端字体库（P1）：有设备等的字体刚被上传 → {font_id, family, size, keys}
    font_available = Signal(object)

    def __init__(
        self,
        api_url: str = "",
        ws_url: str = "",
        token: str = "",
        client_id: str = "",
        device_name: str = "",
        device_token: str = "",
        parent=None,
        default_task_options: dict | None = None,
    ):
        super().__init__(parent)
        self.api_url = api_url
        self.ws_url = ws_url
        self.token = token
        # 本机「默认任务参数」：页数分析解析 Office 生效版式的来源，由 GUI 注入并与
        # 打印兜底转换同源（见 `PrinterConfig.default_task_options`）。
        self.default_task_options: dict = (
            dict(default_task_options) if isinstance(default_task_options, dict) else {})
        # S1-01：本机专用 token（优先于全局 token 使用）。为空 ⇒ 启动时尝试用全局 token 自签；
        # 保存位置与全局 token 分开，全局 token 仍留作迁移/紧急通道（吊销本机 token 后可回退）。
        self.device_token = device_token
        # 自签状态（每个进程只尝试一次成功/4xx；网络失败允许下次重连再试）
        self._self_sign_done = False
        self._self_sign_forbidden = False
        # 云端直连：构造时就登记，保证后续任何 HTTP（价格同步/成员名单等）都不过代理
        net_direct.ensure_direct(api_url, ws_url)
        # 设备（计算机）名称：随连接上报后端，用于设备注册表与「打印机已被 XXX 接管」提示
        self.device_name: str = (device_name or socket.gethostname()).strip()[:64]
        # P0-1: 同机多实例 client_id 冲突兜底 —— GUI 旧逻辑传入的是机器名（socket.gethostname()），
        # 同一台机器多开实例会共用同一 client_id 导致任务互抢。
        # 此处生成持久化后缀（优先 %APPDATA%\HN打印工具\.client_id，升级覆盖安装不丢失；
        # 兼容旧版应用目录 .client_id 并迁移），最终形如 "hostname-abcdef1234"。
        if not client_id or client_id == socket.gethostname():
            try:
                app_dir = os.path.dirname(os.path.abspath(__file__))
                user_dir = os.path.join(os.environ.get("APPDATA", ""), "HN打印工具") if os.environ.get("APPDATA") else ""
                user_file = os.path.join(user_dir, ".client_id") if user_dir else ""
                app_file = os.path.join(app_dir, ".client_id")
                suffix = ""
                for candidate in (user_file, app_file):
                    if not candidate:
                        continue
                    try:
                        if os.path.isfile(candidate):
                            with open(candidate, "r", encoding="utf-8") as f:
                                s = f.read().strip()
                            if s:
                                suffix = s
                                break
                    except OSError:
                        continue
                if not suffix:
                    suffix = uuid.uuid4().hex[:10]
                written = False
                if user_dir:
                    try:
                        os.makedirs(user_dir, exist_ok=True)
                        with open(user_file, "w", encoding="utf-8") as f:
                            f.write(suffix)
                        written = True
                    except OSError:
                        pass
                if not written:
                    with open(app_file, "w", encoding="utf-8") as f:
                        f.write(suffix)
                self.client_id = f"{socket.gethostname()}-{suffix}"
            except Exception as e:
                logger.warning(f"client_id 持久化失败，回退纯 hostname: {e}")
                self.client_id = socket.gethostname()
        else:
            self.client_id = client_id

        # 内部状态
        self._sio: object | None = None
        self._stop_event = threading.Event()
        self._thread: threading.Thread | None = None
        self._pull_thread: threading.Thread | None = None
        self._connected = False
        self._heartbeat_timer: threading.Timer | None = None
        self._reconnect_count = 0
        self._auth_fail_count = 0          # auth_fail 已发生次数（退避重连用）
        # 2026-11-23：握手 403 时「清死 token → 重签」只做一次；连上成功后清零，长期运行也能自愈
        self._token_heal_done = False
        self._auth_fail_stop = False       # auth_fail 达到最大重试次数后停止自动重连
        self._stability_timer: threading.Timer | None = None  # 连接稳定 N 秒后清零退避计数
        self._last_replay_attempt = 0.0    # status_queue 重放退避时间戳（60s 间隔）
        # 🔴-D20：等云端回执的 print_success / print_fail（task_id → {status, payload, ts}）。
        # python-socketio 的 emit 只是"塞进缓冲"，链路半开时既不抛异常也没有回应 ——
        # 不登记就永远不知道服务端到底收没收到（现场：纸被拿走了，账上 3 分钟后判失败）。
        self._pending_ack: dict[int, dict] = {}
        self._replay_lock = threading.Lock()  # 重放退避门闩锁，防 GUI/后台线程并发重复重放
        # status_queue.json 读-改-写锁：_queue_status_sync 由 GUI 线程调用、
        # sync_pending_statuses 由连接线程调用，两者都是「整文件覆盖写」——
        # 并发时会互相吞掉对方的条目（丢一次状态上报 ⇒ 后端订单状态卡住 ⇒ 重推打印）。
        # 所有对 status_queue.json 的读写都必须经此锁（RLock：同线程可重入）。
        self._status_queue_lock = threading.RLock()
        self._download_threads: list[threading.Thread] = []   # 记录下载线程，供 stop() join

        # 本地任务缓存
        self._pending_tasks: dict[int, CloudTask] = {}
        # P1: 下载并发上限 4（原 _download_lock 为死代码，从未使用）
        self._download_semaphore = threading.BoundedSemaphore(4)
        # HTTP 兜底拉单：串行化自身调用（网络卡住时 pull_pending 最长 10s，防止叠加线程）
        self._pull_lock = threading.Lock()
        # 防滥用：页数分析并发上限 2（每个分析线程会下载完整文件并 COM 转换；
        # 防批量上传大文件时分析线程无界堆积拖垮本机，与 _download_semaphore 独立计）
        self._analyze_semaphore = threading.BoundedSemaphore(2)
        # 页数分析取消标记：file_id → True（后端 cancel_page_analysis 事件置位，
        # 分析线程在下载/转换各阶段检查后中止且不回报）
        self._analysis_abort: dict[str, bool] = {}
        # 2026-12-28 审查 G2：索引锁按缓存目录共享（与 xlsx_printer/ppt_printer 的
        # upsert_cache_index 共用同一把 RLock），见 pdf_cache_index.lock_for。
        # 从本地持久化文件加载上次的保留时间（避免每次启动都从 7 天开始）
        self._load_retention()
        # 接单状态（2026-11）：True = 本机启用接单（唯一接管者，由 GUI 配置并同步后端）。
        # 连上后若本机配置为接单 → 自动向后端 claim（重启/断线重连后自动续接单）；
        # 被其他在线设备占用时 claim 被拒 → take_orders 复位为 False 并通知 GUI 弹窗。
        self.take_orders: bool = False
        # 2026-12：暂停接单 / 仅转换 模式（GUI 按「启用接单 × 暂停时段」同步；
        # accept_orders=False 时不再接收打印任务（在途 task 退回云端 queued），
        # convert_worker=True 时仍接收管理员文档的页数分析请求。
        self.accept_orders: bool = True
        self.convert_worker: bool = True
        self.pause_source: str = ""
        self.pause_reason: str = ""
        self.pause_until: str = ""
        self._mode_lock = threading.Lock()
        # 最近一次后端下发的接单状态（printer_state 事件），GUI 可据此展示接管者
        self.last_printer_state: dict = {}

    # ── S1-01：token 选择 / 请求头 / 自签本机 token ──

    @property
    def auth_token(self) -> str:
        """实际用于认证的 token：本机专用 token 优先，缺失时回退全局 token（迁移窗口）。"""
        return self.device_token or self.token

    def _auth_headers(self) -> dict:
        return auth_headers(self.auth_token)

    def request_device_token(self, scopes=None, label: str = "") -> tuple[str, list]:
        """向服务端为本机签发/轮换专用 token（S1-01）。

        当前 token 必须具备 admin scope（全局迁移 TOKEN 默认是 print+admin）。
        返回 (明文 token, scopes)；失败抛 DeviceTokenError（status_code 区分 4xx 与网络错误）。
        明文只返回这一次，调用方必须立刻持久化。
        """
        tok = self.auth_token
        if not self.api_url:
            raise DeviceTokenError("云端未配置 API 地址")
        if not tok:
            raise DeviceTokenError("云端未配置 token")
        if token_rotation_blocked():
            # 403 走「被拒」分支（_self_sign_forbidden=True），功能零退化：继续用现有 token。
            raise DeviceTokenError(
                f"测试模式禁止签发/轮换本机 token（{TOKEN_ROTATE_ENV}=1）；"
                "真机请在客户端里操作", status_code=403)
        payload = {"client_id": self.client_id, "label": (label or self.device_name)[:64]}
        if scopes:
            payload["scopes"] = list(scopes)

        def _post(tok_: str):
            return http_requests.post(
                f"{self.api_url}/api/printer/token/create",
                headers=auth_headers(tok_), json=payload, timeout=10)

        try:
            resp = _post(tok)
        except Exception as e:
            raise DeviceTokenError(f"签发请求失败: {e}") from e
        if resp.status_code in (401, 403) and self.device_token and self.token:
            # 2026-12-02 现场：服务端「签发即轮换」，上一枚本机 token 当场失效；
            # 客户端若没接住新 token（例如界面卡住、设置窗被关），再点「重新签发」
            # 就会拿这枚死 token 去请求 → 永远 403，按钮变成死路。
            # 用全局迁移 token（有 admin scope）再试一次，把这条路走通。
            try:
                resp = _post(self.token)
            except Exception as e:
                raise DeviceTokenError(f"签发请求失败: {e}") from e
        try:
            data = resp.json()
        except Exception:
            data = {}
        if not resp.ok or not data.get("success") or not data.get("token"):
            raise DeviceTokenError(
                f"签发失败 HTTP {resp.status_code}: {data.get('message') or resp.text[:120]}",
                status_code=resp.status_code)
        return data["token"], list(data.get("scopes") or [])

    def _ensure_device_token(self) -> None:
        """启动时自签一次本机 token（S1-01）。

        - 已有本机 token、或已成功、或已失败过 → 本次会话不再尝试（下次启动重试）；
        - 失败**不阻塞连接**：继续用现有（全局迁移）token，功能零退化；
        - 成功立即切换 `device_token` 并 emit `token_issued` 让 GUI 落盘。
        注意：失败后不按"重连就再试"处理 —— 每次重连多等一个 10s HTTP 超时，
        断网时会把重连节奏拖垮；换 token 不是连接的必要条件。
        """
        if self.device_token or self._self_sign_done or self._self_sign_forbidden:
            return
        if not self.api_url or not self.auth_token:
            return
        try:
            new_tok, scopes = self.request_device_token(scopes=("print", "admin"))
        except DeviceTokenError as e:
            self._self_sign_done = True   # 本次会话不再尝试（下次启动重试）
            if 400 <= e.status_code < 500:
                # 4xx：现有 token 没有 admin 权限（或 server 旧版无此接口）
                self._self_sign_forbidden = True
                logger.warning(f"本机 token 自签被拒（现有 token 可能无 admin scope），继续用现有 token: {e}")
                self.status_message.emit(
                    "⚠ 未能自签本机 token（现有 token 可能无 admin 权限），继续使用现有 token")
            else:
                logger.warning(f"本机 token 自签失败（本次会话使用现有 token，下次启动再试）: {e}")
            return
        except Exception as e:  # noqa: BLE001
            self._self_sign_done = True
            logger.warning(f"本机 token 自签异常（本次会话使用现有 token，下次启动再试）: {e}")
            return
        self.device_token = new_tok
        self._self_sign_done = True
        logger.info(f"已自签本机专用 token（scopes={scopes}）")
        self.status_message.emit(
            f"🔑 已启用本机专用 token（scopes={','.join(scopes) or 'print'}）")
        try:
            self.token_issued.emit(new_tok, list(scopes))
        except Exception:
            pass

    def _recover_dead_device_token(self, exc=None, status_code: int = 0) -> bool:
        """握手被 403 拒时救一次：清掉死掉的本机 token → 重签 → 立刻落盘 → 允许马上重连。

        2026-11-23 现场事故根因：本机专用 token 被别的进程轮换掉之后，WS 握手直接
        403（服务端 `_sio_handshake_gate` 拒绝，body 就 9 字节 `Forbidden`），而
        `token_invalid` 只在服务端推送 `auth_fail` 时才发 —— 握手门拒绝根本不走那条路，
        于是客户端拿着死 token 无限退避重连（现场 18:02–18:13 全是 403）。

        这里把「死 token → 重签一次 → 用新 token 再连」接上：
          · 只认 401/403（网络抖动/超时不算，别把重连节奏拖垮）；
          · 每次「断线事件」只救一次（`_token_heal_done`，连上成功后清零）；
          · 手里没有本机 token（纯全局 token）时不做无用功，直接提示去设置里换 token；
          · 重签成功时 `_ensure_device_token` 会 emit `token_issued`，GUI 立刻写盘。
        """
        if not (int(status_code or 0) in (401, 403) or looks_like_auth_reject(exc)):
            return False
        if self._token_heal_done:
            return False
        self._token_heal_done = True
        if not self.device_token:
            logger.error(f"云端认证被拒（{exc}）—— 本机没有专用 token，全局 token 也无效")
            self.status_message.emit(
                "☁ 云端认证被拒：全局 token 无效，请在「云端」设置里更新认证 Token")
            return False
        logger.warning(f"本机专用 token 已失效（{exc}），清掉后重签一次")
        self.status_message.emit("🔑 本机专用 token 已失效，正在重新签发…")
        self.device_token = ""
        self._self_sign_done = False
        self._self_sign_forbidden = False
        try:
            self.token_invalid.emit()   # GUI 立刻清掉配置里的死 token（重启也不会再拿它）
        except Exception:
            pass
        self._ensure_device_token()
        return bool(self.device_token)

    # ── 公共 API ──

    def fetch_download_code(self) -> dict:
        """只读取「安装包下载码」（超管在小程序「我」页或结算页创建，内部人员更新时要用）。

        从 4.7.0 起 COS 桶不再公开：客户端要更新得先有这枚 8 位码，换一枚 10 分钟令牌。
        本机只是**只读展示 + 复制**（创建/轮换都在管理端），所以这里任何失败都不抛异常，
        一律返回 {"success": False, "message": ...} —— 菜单项点开时不会因为服务器没配
        COS 或 token 没 admin scope 而崩。
        """
        if not self.api_url or not self.token:
            return {"success": False, "message": "未配置云端地址或 token"}
        try:
            resp = http_requests.get(f"{self.api_url}/api/printer/dl/code",
                                     headers=self._auth_headers(), timeout=10)
            data = resp.json() if resp.content else {}
            if resp.ok and isinstance(data, dict):
                return data
            msg = str(data.get("message") or "") if isinstance(data, dict) else ""
            return {"success": False, "message": msg or f"HTTP {resp.status_code}"}
        except Exception as e:  # noqa: BLE001
            return {"success": False, "message": str(e)}

    def start(self):
        """启动云客户端（后台线程）。"""
        if self._thread is not None and self._thread.is_alive():
            logger.warning("CloudClient 已在运行，忽略重复 start() 调用")
            return
        self._stop_event.clear()
        self._auth_fail_stop = False
        self._auth_fail_count = 0
        # 自签状态按本次启动重置：已有本机 token 就不再签；上次 4xx 拒绝允许重试
        # （用户可能在设置里改好了 token / 服务端升到了支持 scope 的版本）
        self._self_sign_done = bool(self.device_token)
        self._self_sign_forbidden = False
        self._token_heal_done = False    # 每次 start 都允许救一次（现场轮换可能发生在任何时刻）
        # P1: 启动时清理 %TEMP% 下超过 24h 的残留下载临时文件（崩溃遗留兜底）
        self._cleanup_old_temp_files()
        # S1-03：启动扫描本地 PDF 缓存（保留期夹紧 1..168 h）。旧实现只在"写新缓存"后
        # 调度清理，进程重启后不跑 ⇒ DS-06 实测 184 h 的条目仍在。
        self.cleanup_caches_on_startup()
        self._thread = threading.Thread(target=self._run_loop, daemon=True, name="cloud-client")
        self._thread.start()
        # HTTP 兜底拉单线程：socket 掉线但网络正常时仍能保持服务端心跳并领走排队订单。
        # stop()→start()（改云端设置）时旧线程可能还没退出，故按存活判断，不重复起。
        if self._pull_thread is None or not self._pull_thread.is_alive():
            self._pull_thread = threading.Thread(
                target=self._pull_fallback_loop, daemon=True, name="cloud-pull-fallback")
            self._pull_thread.start()
        logger.info("CloudClient 已启动")

    def stop(self):
        """停止云客户端。"""
        self._stop_event.set()
        self._cancel_heartbeat()
        self._cancel_backoff_reset()
        self._release_sio()
        # P2: 设置停止事件后 join 主循环/下载线程（带超时，不无限等待）
        if self._thread and self._thread.is_alive():
            self._thread.join(timeout=3)
        for t in list(self._download_threads):
            if t and t.is_alive():
                t.join(timeout=1)
        self._download_threads.clear()
        logger.info("CloudClient 已停止")

    def _release_sio(self):
        """断开并丢弃当前 socketio 客户端。

        建连失败（尤其 namespace 握手超时）时旧代码直接丢引用，留下一个仍连着的
        websocket + 收发线程；反复重连会不断堆积。统一在此断开。
        先 disconnect 再清引用：保证 disconnect 回调照常生效（退出时的
        「已断开云端连接」与 _connected=False 都来自它）。"""
        sio = self._sio
        if sio is None:
            return
        try:
            sio.disconnect()
        except Exception:
            pass
        if self._sio is sio:   # 期间没有被换成新连接
            self._sio = None

    def is_connected(self) -> bool:
        return self._connected

    # ── 2026-12：接单 / 仅转换 模式 ──

    def _mode_payload(self) -> dict:
        with self._mode_lock:
            return {
                "accept_orders": bool(self.accept_orders),
                "convert_worker": bool(self.convert_worker),
                "pause_source": str(self.pause_source or ""),
                "pause_reason": str(self.pause_reason or ""),
                "pause_until": str(self.pause_until or ""),
            }

    def get_mode_state(self) -> dict:
        return self._mode_payload()

    def set_mode_state(self, *, accept_orders=None, convert_worker=None,
                       pause_source=None, pause_reason=None, pause_until=None,
                       report: bool = True) -> None:
        """更新本机模式并（可选）上报。GUI 在模式/时段变化时调用。"""
        with self._mode_lock:
            if accept_orders is not None:
                self.accept_orders = bool(accept_orders)
            if convert_worker is not None:
                self.convert_worker = bool(convert_worker)
            if pause_source is not None:
                self.pause_source = str(pause_source or "")
            if pause_reason is not None:
                self.pause_reason = str(pause_reason or "")
            if pause_until is not None:
                self.pause_until = str(pause_until or "")
        if report:
            self.report_mode_state()

    def report_mode_state(self) -> None:
        """把当前模式发给后端：SocketIO 事件 + HTTP 兜底（幂等，两条都发）。"""
        payload = self._mode_payload()
        payload["client_id"] = self.client_id
        sio = self._sio
        if sio is not None and self._connected:
            try:
                sio.emit("device_mode_state", payload)
            except Exception as e:  # noqa: BLE001
                logger.debug(f"上报 device_mode_state 失败: {e}")
        if not self.api_url or not self.token:
            return

        def _http_report():
            try:
                http_requests.post(
                    f"{self.api_url.rstrip('/')}/api/printer/mode",
                    headers=self._auth_headers(),
                    json=payload, timeout=8,
                )
            except Exception as e:  # noqa: BLE001
                logger.debug(f"HTTP 上报设备模式失败: {e}")

        try:
            threading.Thread(target=_http_report, daemon=True,
                             name="cloud-mode-report").start()
        except Exception as e:  # noqa: BLE001
            logger.debug(f"启动模式上报线程失败: {e}")

    def defer_task_ids(self, task_ids) -> None:
        """暂停接单时把已锁定的云端子任务退回 queued（后端 pause_deferred 事件）。"""
        ids = []
        for tid in (task_ids or []):
            try:
                v = int(tid)
                if v > 0:
                    ids.append(v)
            except (TypeError, ValueError):
                continue
        if not ids:
            return
        sio = self._sio
        if sio is not None and self._connected:
            try:
                sio.emit("pause_deferred", {"client_id": self.client_id,
                                            "task_ids": ids})
                return
            except Exception as e:  # noqa: BLE001
                logger.debug(f"上报 pause_deferred 失败: {e}")
        if not self.api_url or not self.token:
            return

        def _http_defer():
            try:
                http_requests.post(
                    f"{self.api_url.rstrip('/')}/api/printer/pause_deferred",
                    headers=self._auth_headers(),
                    json={"client_id": self.client_id, "task_ids": ids},
                    timeout=8,
                )
            except Exception as e:  # noqa: BLE001
                logger.debug(f"HTTP 退回暂停期间任务失败: {e}")

        try:
            threading.Thread(target=_http_defer, daemon=True,
                             name="cloud-pause-defer").start()
        except Exception:
            pass

    def drop_pending_task(self, task_id: int) -> None:
        """从待处理缓存移除一个任务（暂停退回后，等云端重新推送同一 task_id）。"""
        try:
            self._pending_tasks.pop(int(task_id), None)
        except (TypeError, ValueError):
            pass

    def get_pending_tasks(self) -> list[CloudTask]:
        """返回当前待处理任务列表。"""
        return list(self._pending_tasks.values())

    def accept_task(self, task_id: int):
        """接受一个任务：开始下载文件。"""
        task = self._pending_tasks.get(task_id)
        if not task:
            return
        if task.status not in ("pending", "error"):
            return
        task.status = "downloading"
        task.download_progress = 0
        task.error_message = ""
        self.task_updated.emit(task)
        t = threading.Thread(target=self._download_file, args=(task,), daemon=True)
        self._download_threads.append(t)
        t.start()

    def reject_task(self, task_id: int):
        """拒绝一个任务：从列表移除，不上报。"""
        task = self._pending_tasks.pop(task_id, None)
        if task:
            task.status = "rejected"
            self.task_updated.emit(task)

    def abandon_order_to_server(self, order_id: int):
        """放弃已接受的订单：调用后端 API。"""
        if not self.api_url or not self.token:
            self._queue_status_sync(order_id, "abandoned")
            return
        self._try_status_sync(order_id, "abandoned")

    def abandon_reserved_order(self, order_number: str, total_price: float = 0.0,
                               owner_name: str = "", is_admin_print=None):
        """放弃本地预留订单（仅获取了订单号但未提交打印）。
        调用后端 /api/abandon_reserved_order，将 reserved → abandoned，并补记价格。

        owner_name / is_admin_print：把标签页的归属与「管理员自行打印」一起上报。
        不上报时后端只能按历史缺省补记（占位名 + 自打），会把「接单打印」的顾客订单
        误盖章成「自打」——类型列、结算收益分类、管理员订单统计都按这个字段区分。"""
        if not self.api_url or not self.token or not order_number:
            return
        try:
            payload = {"order_number": order_number}
            if total_price > 0:
                payload["total_price"] = round(total_price, 2)
            if owner_name:
                payload["owner_name"] = owner_name
            if is_admin_print is not None:
                payload["is_admin_print"] = bool(is_admin_print)
            resp = http_requests.post(
                f"{self.api_url}/api/abandon_reserved_order",
                headers=self._auth_headers(),
                json=payload,
                timeout=10,
            )
            if resp.ok:
                self.status_message.emit(f"☁ 预留订单 {order_number} 已标记为放弃")
        except Exception:
            pass  # 离线时静默跳过，后端定时任务兜底

    def accept_order_to_server(self, order_id: int) -> str:
        """确认接受订单：调用后端 API。
        返回三态：
        - 'ok'       后端接受成功
        - 'canceled' 业务拒绝（订单已被用户取消等，重放也不会成功，不入离线队列）
        - 'offline'  网络失败/离线，已加入离线队列，联网后重放
        P2-9：accept 前由后端权威校验订单是否仍有效（canceled → 409），
        本地据此撤回已添加的标签页，避免打印已取消订单。"""
        if not self.api_url or not self.token:
            self._queue_status_sync(order_id, "accepted")
            return "offline"
        try:
            resp = http_requests.post(
                f"{self.api_url}/api/accept_order",
                headers=self._auth_headers(),
                json={"order_id": order_id},
                timeout=10,
            )
        except Exception:
            self._queue_status_sync(order_id, "accepted")
            return "offline"
        if resp.ok:
            self.status_message.emit(f"☁ 订单 #{order_id} 已确认接受")
            return "ok"
        if 400 <= resp.status_code < 500:
            # 业务拒绝（如订单已取消）：不入离线队列，按不可接受处理
            self.status_message.emit(f"☁ 订单 #{order_id} 接受被拒绝: {(resp.text or '')[:120]}")
            return "canceled"
        self._queue_status_sync(order_id, "accepted")
        return "offline"

    def reject_order_to_server(self, order_id: int):
        """打回订单：调用后端 API，将订单状态设为 rejected。"""
        if not self.api_url or not self.token:
            return
        try:
            resp = http_requests.post(
                f"{self.api_url}/api/reject_order",
                headers=self._auth_headers(),
                json={"order_id": order_id},
                timeout=10,
            )
            if resp.ok:
                self.status_message.emit(f"☁ 订单 #{order_id} 已打回")
            else:
                self.status_message.emit(f"☁ 打回订单 #{order_id} 失败: {resp.text}")
        except Exception as e:
            self.status_message.emit(f"☁ 打回订单 #{order_id} 异常: {e}")

    def accept_and_add_to_local(self, task_id: int) -> CloudTask | None:
        """标记任务为已接受（下载完成后调用），返回任务供 GUI 添加到本地列表。"""
        task = self._pending_tasks.pop(task_id, None)
        if task:
            task.status = "accepted"
        return task

    def report_success(self, task_id: int, config: dict | None = None):
        """上报打印成功到云端（可附带实际打印配置，供后端同步 order_files）。
        断线或发送失败时暂存离线队列，联网后补报。"""
        payload = {"task_id": task_id}
        if config:
            payload.update(config)
        if self._sio and self._connected:
            try:
                self._sio.emit("print_success", payload)
                self.status_message.emit(f"☁ 任务 #{task_id} 上报: 打印成功")
                # 🔴-D20：emit 不抛异常 ≠ 云端收到。登记待回执，15 秒没 ack 就转离线队列重放。
                self._register_pending_ack(task_id, "sent", payload)
                return
            except Exception as e:
                # P0-4: 在线上报 emit 异常也走离线队列兜底，避免状态丢失
                logger.warning(f"上报 print_success 失败，转入离线队列: {e}")
        # python-socketio 的 emit 无确认回调，无法感知服务器是否收到，只能检测抛异常
        self._queue_status_sync(0, "sent", task_id=task_id, payload=payload)

    def report_fail(self, task_id: int, error: str):
        """上报打印失败到云端。断线或发送失败时暂存离线队列，联网后补报。"""
        if self._sio and self._connected:
            try:
                self._sio.emit("print_fail", {"task_id": task_id, "error": error})
                self.status_message.emit(f"☁ 任务 #{task_id} 上报: 打印失败 — {error}")
                # 🔴-D20：同 report_success，等云端 print_fail_ack
                self._register_pending_ack(task_id, "failed", {"error": error})
                return
            except Exception as e:
                # P0-4: 同 report_success，发送失败转入离线队列兜底
                logger.warning(f"上报 print_fail 失败，转入离线队列: {e}")
        self._queue_status_sync(0, "failed", task_id=task_id,
                                payload={"error": error})

    # ── 预约打印上报 ──

    def _sio_emit(self, event: str, data: dict) -> bool:
        """线程安全的 SocketIO 事件发送（断线静默返回 False）。"""
        sio = self._sio
        if sio is None or not self._connected:
            return False
        try:
            sio.emit(event, data)
            return True
        except Exception as e:
            logger.warning(f"emit {event} 失败: {e}")
            return False

    def _read_local_log_tail(self, max_bytes: int = LOG_TAIL_BYTES) -> str:
        """读取本机日志尾部（logs/YYYY-MM-DD.log），供云端日志收集回报。

        v4.5 起日志统一存用户数据目录（paths.logs_dir()），与程序安装目录解耦；
        2026-10-28 起**按天分文件**，读尾逻辑在 daily_log.read_tail（从最新的日文件
        往前拼，零点刚过也收得到内容，总量仍是 max_bytes）；读不到返回空串。"""
        import paths as _paths
        import daily_log
        return daily_log.read_tail(_paths.logs_dir(), max_bytes)

    def _logs_dir(self) -> str:
        """本机日志目录（按文件拉取/列清单用）。"""
        import paths as _paths
        return _paths.logs_dir()

    def report_file_ready(self, order_id: int, task_ids: list):
        """预约单阶段①文件下载完成 → 后端 downloading→waiting（冻结时自动解除）。"""
        if not order_id or not task_ids:
            return
        if self._sio_emit("file_ready", {"order_id": order_id, "task_ids": task_ids}):
            self.status_message.emit(f"☁ 预约单 #{order_id} 文件就绪已上报")

    def report_download_delayed(self, order_id: int, task_ids: list):
        """预约单到点文件未就绪 → 后端冻结订单（暂停倒计时）。"""
        if not order_id:
            return
        if self._sio_emit("download_delayed", {"order_id": order_id, "task_ids": task_ids}):
            self.status_message.emit(f"☁ 预约单 #{order_id} 到点未就绪，已上报冻结")

    def report_start_printing(self, order_id: int, task_ids: list):
        """本地工具开始打印 → 后端记录订单 print_started_at（幂等，仅首次）。

        只发信号、不带时间：本机时钟可能不准，且与 created_at（服务器时钟）跨设备相减
        会得出错误的等待时长。时间戳由后端在收到本事件时用服务器时钟写入，
        等待时长也由后端 calc_wait_seconds() 统一下发。"""
        if not order_id or not task_ids:
            return
        if self._sio_emit("start_printing", {"order_id": order_id, "task_ids": task_ids}):
            self.status_message.emit(f"☁ 订单 #{order_id} 已上报开始打印")

    def report_keepalive(self, task_ids: list) -> bool:
        """打印中保活：刷新后端 locked_at，避免超时机制把**仍在打印**的订单判失败。

        为什么需要：`check_printing_timeout` 对已 accept 的子任务按 locked_at 起算
        `PRINT_FEEDBACK_TIMEOUT`（3 分钟）判失败，`recover_orphaned_printing_tasks`
        又把 locked_at 超 5 分钟的 printing 任务回退 queued 重推（→ 重复打印）。
        而手动双面（HP LaserJet 1020 这类无自动双面器的机型）一次作业要分两趟 + 人工翻纸，
        攒批模式下更要把多个订单的第 1 趟先堆成一叠再统一打第 2 趟 —— 从 accept 到
        print_success 轻易超过 3 分钟。作业进行中每 60 秒保活一次即可。

        **故意不写状态栏/日志**：每分钟刷一行会把日志刷爆，成功与否只看返回值。
        """
        ids: list[int] = []
        for t in (task_ids or []):
            try:
                tid = int(t)
            except (TypeError, ValueError):
                continue
            if tid > 0:
                ids.append(tid)
        if not ids:
            return False
        return self._sio_emit("print_keepalive", {"task_ids": ids})

    def report_stack_state(self, mode: bool, busy: bool, note: str = "",
                           request_id: str = "", intent_applied: bool | None = None) -> bool:
        """上报本机「🖐 攒批模式」状态（2026-10）：连接成功后 + 每次状态/忙闲变化时调用。

        服务端只做镜像（给移动端展示「攒批中 / 攒批未开」）并用它校验远程切换请求 ——
        这是移动端看到的状态、以及「能不能远程改」的唯一数据来源。note 用于把拒绝原因带回移动端。

        2026-11 需求 2：`request_id` 回带云端那条指令的 id（服务端在途请求靠它配对）；
        `intent_applied` 只在这条状态是**对离线期望的答复**时给 —— True=期望已生效，
        False=这次没执行（设备忙/机型不适用/正在打纸叠，云端保留期望下次再试），
        None=与期望无关的常规心跳（不带这个字段，老后端/老客户端都不受影响）。
        """
        payload = {"mode": bool(mode), "busy": bool(busy), "note": (note or "")[:120]}
        if request_id:
            payload["request_id"] = str(request_id)[:64]
        if intent_applied is not None:
            payload["intent_applied"] = bool(intent_applied)
        return self._sio_emit("stack_state", payload)

    # ── 离线状态同步 ──

    def _status_queue_path(self) -> str:
        import paths as _paths
        d = _paths.pdf_cache_dir()
        return os.path.join(d, "status_queue.json")

    def _quarantine_status_queue(self, path: str):
        """status_queue.json 损坏时改名保留（不静默清空），从空队列继续。"""
        try:
            corrupt = f"{path}.corrupt-{datetime.now().strftime('%Y%m%d%H%M%S')}"
            os.replace(path, corrupt)
            logger.error(f"status_queue.json 损坏，已改名保留为 {corrupt}，从空队列继续")
        except OSError as e:
            logger.error(f"status_queue.json 损坏且无法改名保留: {e}")

    def _read_status_queue_locked(self) -> list:
        """读取 status_queue.json。**调用方必须持有 _status_queue_lock。**

        文件缺失返回 []；结构损坏则改名保留（不静默清空）后返回 []。
        """
        import json as _json
        path = self._status_queue_path()
        if not os.path.exists(path):
            return []
        try:
            with open(path, "r", encoding="utf-8") as f:
                queue = _json.load(f)
            if not isinstance(queue, list):
                raise ValueError("队列结构异常")
            return queue
        except Exception:
            # P0-3: 损坏文件改名保留，不从空队列静默覆盖
            self._quarantine_status_queue(path)
            return []

    def _write_status_queue_locked(self, queue: list) -> None:
        """原子写 status_queue.json（tmp + os.replace）。**调用方必须持有 _status_queue_lock。**

        空队列直接删除文件（与重放完成后的既有行为一致）。
        """
        import json as _json
        path = self._status_queue_path()
        if not queue:
            try:
                os.remove(path)
            except OSError:
                logger.warning("删除已同步的 status_queue.json 失败")
            return
        os.makedirs(os.path.dirname(path), exist_ok=True)
        # P0-3: tmp + os.replace 原子写，避免截断式写入损坏 JSON
        tmp = path + ".tmp"
        try:
            with open(tmp, "w", encoding="utf-8") as f:
                _json.dump(queue, f, ensure_ascii=False, indent=2)
                f.flush()
            os.replace(tmp, path)
        except Exception:
            if os.path.exists(tmp):
                try:
                    os.remove(tmp)
                except OSError:
                    pass
            raise

    @staticmethod
    def _status_item_key(item: dict):
        """条目身份标识：优先 qid；历史条目（无 qid）退化为四元组。

        用于重放写回时按条目剔除，替代"整文件覆盖"（后者会吞掉并发追加）。
        """
        return item.get("qid") or (
            item.get("order_id"), item.get("status"),
            item.get("task_id"), item.get("queued_at"))

    def _queue_status_sync(self, order_id: int, status: str, task_id: int = 0,
                           payload: dict | None = None):
        """离线时将状态变更暂存到本地队列。task_id 供 sent/failed 回放时精确定位子任务。

        🔴-2 联动：整个「读-追加-写」在 _status_queue_lock 内完成。原实现无锁，
        与 sync_pending_statuses 的整文件覆盖写并发时会互相吞掉条目。
        """
        item = {"order_id": order_id, "status": status,
                "queued_at": datetime.now().strftime("%Y-%m-%d %H:%M:%S")}
        if task_id:
            item["task_id"] = task_id
        # 🔴-B8（2026-11-10 体检）：**把原始 payload 一起存下来**。
        # 旧实现只存 task_id，重放时发 `{"task_id": …}` —— 后端拿不到 copies / duplex /
        # page_range / page_count / owner_name / is_admin_print，只能按"原订单配置"重算：
        # 操作员实际按单面打的单会被按双面收费、页码范围也不算，账单和纸对不上。
        if isinstance(payload, dict) and payload:
            item["payload"] = dict(payload)
        with self._status_queue_lock:
            queue = self._read_status_queue_locked()
            queue.append(item)
            # P2: 队列无上限保护 —— 超过 STATUS_QUEUE_MAX 条时丢弃最旧
            # 🟡-E2：丢的是**订单的最终状态**（sent/failed/abandoned），丢了云端就永远
            # 不知道这单打没打出来；所以不能只写一行 logger（界面上看不见），要报到人眼前。
            if len(queue) > STATUS_QUEUE_MAX:
                _dropped_items = queue[:len(queue) - STATUS_QUEUE_MAX]
                dropped = len(_dropped_items)
                queue = queue[dropped:]
                _labels = []
                for _d in _dropped_items[:5]:
                    _d = _d or {}
                    if _d.get("order_id"):
                        _labels.append(f"订单 #{_d.get('order_id')}→{_d.get('status')}")
                    elif _d.get("task_id"):
                        _labels.append(f"任务 #{_d.get('task_id')}→{_d.get('status')}")
                logger.warning(f"status_queue 超过 {STATUS_QUEUE_MAX} 条，丢弃最旧 {dropped} 条")
                self.status_message.emit(
                    f"⚠ 状态同步队列已满（{STATUS_QUEUE_MAX} 条），丢弃了最旧的 {dropped} 条"
                    f"（{'、'.join(_labels)}{'…' if dropped > 5 else ''}）—— 这些订单的最终状态"
                    "云端可能还不知道，请到「文件 → 离线未同步订单」里核对")
            self._write_status_queue_locked(queue)
        self.status_message.emit(f"☁ 状态同步已暂存: 订单 #{order_id} → {status}")

    # ── 上报回执（🔴-D20） ──

    ACK_TIMEOUT_SEC = 15.0

    def _register_pending_ack(self, task_id: int, status: str, payload: dict | None) -> None:
        """登记一次「已经 emit、还没确认云端收到」的上报。

        15 秒内没等到 ``print_success_ack`` / ``print_fail_ack`` 就把它按离线队列重放：
        半开链路（后端重启、代理抖动）下 emit 不会抛异常，而 ``check_printing_timeout``
        3 分钟后会把这一单判 failed —— 纸已经被顾客拿走了，账上却没这笔。
        """
        key = int(task_id or 0)
        if not key:
            return
        with self._status_queue_lock:
            self._pending_ack[key] = {
                "status": status,
                "payload": dict(payload or {}),
                "ts": time.time(),
            }
        t = threading.Timer(self.ACK_TIMEOUT_SEC, self._check_ack_timeout, args=(key,))
        t.daemon = True
        t.start()

    def _clear_pending_ack(self, task_id) -> None:
        """云端回了回执：撤掉这条待确认的上报。"""
        try:
            key = int(task_id or 0)
        except (TypeError, ValueError):
            return
        with self._status_queue_lock:
            item = self._pending_ack.pop(key, None)
        if item:
            logger.info(f"任务 #{key} 的上报已收到云端回执（{item.get('status')}）")

    def _check_ack_timeout(self, task_id: int) -> None:
        """15 秒没回执 ⇒ 当作"没送到"，转离线队列（重连后重放，payload 原样带上）。"""
        with self._status_queue_lock:
            item = self._pending_ack.pop(int(task_id or 0), None)
        if not item:
            return
        status = str(item.get("status") or "")
        if status not in ("sent", "failed"):
            return
        logger.warning(f"任务 #{task_id} 的 {status} 上报 {self.ACK_TIMEOUT_SEC:.0f} 秒没有云端回执，"
                       f"转入离线队列重放")
        try:
            self.status_message.emit(
                f"☁ 任务 #{task_id}：{self.ACK_TIMEOUT_SEC:.0f} 秒没收到云端回执，"
                f"已转入离线队列（重连后自动补报）")
        except Exception:
            pass
        self._queue_status_sync(0, status, task_id=task_id, payload=item.get("payload") or {})

    def _try_status_sync(self, order_id: int, status: str) -> bool:
        """尝试同步状态到后端，失败则加入离线队列。返回是否成功。"""
        endpoint_map = {"accepted": "accept_order", "abandoned": "abandon_order"}
        endpoint = endpoint_map.get(status, "")
        if not endpoint or not self.api_url:
            self._queue_status_sync(order_id, status)
            return False
        try:
            resp = http_requests.post(
                f"{self.api_url}/api/{endpoint}",
                headers=self._auth_headers(),
                json={"order_id": order_id},
                timeout=10,
            )
            if not resp.ok:
                if 400 <= resp.status_code < 500:
                    # 业务拒绝（如订单已取消）：不入队重放——重放也不会成功，避免死循环
                    logger.warning(f"状态同步 {status} 订单 #{order_id} 被业务拒绝"
                                   f" ({resp.status_code})，丢弃该条目")
                    return False
                self._queue_status_sync(order_id, status)
                return False
            return True
        except Exception:
            self._queue_status_sync(order_id, status)
            return False

    def sync_pending_statuses(self):
        """联网后重放离线状态同步队列。"""
        # P2: 重放退避 —— 距上次尝试不足 60s 时跳过（无论成败），
        # 避免每次重连/连接恢复都立刻重放造成循环刷后端；
        # 门闩加锁，防止 GUI（connection_changed 回调）与本模块连接线程并发重复重放
        with self._replay_lock:
            now = time.time()
            if now - self._last_replay_attempt < 60:
                return
            self._last_replay_attempt = now
        with self._status_queue_lock:
            queue = self._read_status_queue_locked()
        if not queue:
            return
        self.status_message.emit(f"☁ 正在同步 {len(queue)} 条离线状态...")
        remaining = []
        settled = set()          # 已终结（上报成功 / 业务拒绝丢弃）的条目身份
        for item in queue:
            endpoint_map = {"accepted": "accept_order", "abandoned": "abandon_order",
                          "sent": "print_success", "failed": "print_fail"}
            status = item.get("status", "")
            order_id = item.get("order_id", 0)
            if status not in endpoint_map:
                # P1: 未知状态/结构残缺的条目无法重放，直接丢弃，避免死循环
                logger.warning(f"status_queue 发现未知状态条目，已丢弃: {item}")
                settled.add(self._status_item_key(item))
                continue
            if status in ("sent", "failed"):
                # P1: 无 task_id 的死条目（回退 order_id=0 会错报到错误任务）→ 清理丢弃
                if not item.get("task_id"):
                    logger.warning(f"status_queue 发现无 task_id 的死条目，已丢弃: {item}")
                    settled.add(self._status_item_key(item))
                    continue
                # print_success/print_fail 通过 SocketIO 发送（task_id 定位子任务）
                if self._sio and self._connected:
                    try:
                        task_id = item["task_id"]
                        # 🔴-B8：重放**原样**发回当初那份 payload（含实际 copies/duplex/
                        # page_range/page_count/owner_name/is_admin_print），不能只发 task_id。
                        _replay = dict(item.get("payload") or {})
                        _replay["task_id"] = task_id
                        self._sio.emit("print_success" if status == "sent" else "print_fail",
                                       _replay)
                        settled.add(self._status_item_key(item))
                    except Exception:
                        remaining.append(item)
                else:
                    remaining.append(item)
            else:
                endpoint = endpoint_map.get(status, "").replace("_order", "_order")
                try:
                    resp = http_requests.post(
                        f"{self.api_url}/api/{endpoint}",
                        headers=self._auth_headers(),
                        json={"order_id": order_id},
                        timeout=10,
                    )
                    if not resp.ok:
                        if 400 <= resp.status_code < 500:
                            # 业务拒绝（如订单已取消）：丢弃，不反复重放
                            logger.warning(f"离线状态同步 {status} 订单 #{order_id} 被业务拒绝"
                                           f" ({resp.status_code})，丢弃该条目")
                            settled.add(self._status_item_key(item))
                            continue
                        remaining.append(item)
                    else:
                        settled.add(self._status_item_key(item))
                except Exception:
                    remaining.append(item)
        # P0-3 强化：网络重放段**不持锁**（单条 10s 超时，持锁会阻塞 GUI 线程的
        # _queue_status_sync）；写回时在锁内以磁盘为准重读，按条目身份剔除已终结项。
        # 原实现直接覆盖写 remaining，会把重放期间并发追加的条目一并吞掉（丢上报）。
        with self._status_queue_lock:
            disk = self._read_status_queue_locked()
            merged = [it for it in disk if self._status_item_key(it) not in settled]
            present = {self._status_item_key(it) for it in merged}
            for it in remaining:
                # 磁盘上已被并发整文件覆盖写吃掉的本轮条目（极罕见）补回，保证不丢
                if self._status_item_key(it) not in present:
                    merged.append(it)
            self._write_status_queue_locked(merged)
        if remaining:
            self.status_message.emit(f"☁ {len(remaining)} 条状态同步失败，已重新暂存")
        else:
            self.status_message.emit(f"☁ 离线状态同步完成 ({len(queue)} 条)")

    def report_page_range_truncated(self, task_id: int, original_range: str,
                                      effective_range: str, total_pages: int):
        """回报后端：某个任务的页码范围被截断。"""
        if self._sio and self._connected:
            try:
                self._sio.emit("page_range_truncated", {
                    "task_id": task_id,
                    "original_range": original_range,
                    "effective_range": effective_range,
                    "total_pages": total_pages,
                })
                self.status_message.emit(
                    f"☁ 已回报页码范围截断: #{task_id} {original_range} → {effective_range}"
                )
            except Exception as e:
                logger.warning(f"回报 page_range_truncated 失败: {e}")

    def pull_pending(self, quiet: bool = False) -> bool:
        """HTTP 拉取云端排队任务（作为 SocketIO 推送的补充）。

        quiet=True 时不打失败警告：断线兜底每 PULL_FALLBACK_INTERVAL 一次，长断网期间
        失败刷屏没有意义（socket 重连循环已在报网络状态）。

        Returns（S1-09）：本次**是否成功**（HTTP 通且响应可解析）—— 兜底循环据此做
        1.5× 指数退避（失败退避、成功即恢复基线间隔）。"""
        if not self.api_url or not self.token:
            return False
        try:
            resp = http_requests.get(
                f"{self.api_url}/api/pull_queued_orders",
                headers=self._auth_headers(),
                params={"client_id": self.client_id, "sched_proto": 1,
                        "md_engines": available_md_engines_csv()},
                timeout=10,
            )
            if resp.ok:
                data = resp.json()
                if data.get("success") and data.get("orders") and not self.accept_orders:
                    # 暂停接单期间即使旧后端仍返回了已锁定的订单，也不接收：退回 queued。
                    ids = []
                    for item in data.get("orders") or []:
                        try:
                            ids.append(int(item.get("task_id") or item.get("id") or 0))
                        except (TypeError, ValueError):
                            continue
                    self.defer_task_ids(ids)
                    self.status_message.emit(
                        f"⏸ 暂停接单中，已把 {len([i for i in ids if i])} 个云端任务退回排队")
                    return True
                if data.get("success") and data.get("orders"):
                    for item in data["orders"]:
                        try:
                            task = CloudTask(item)
                        except (TypeError, ValueError, AttributeError) as e:
                            # P1: 单条数据解析失败不拖垮整个拉取（AttributeError 兜底 __slots__ 遗漏）
                            logger.error(f"解析拉取的任务数据失败，已跳过: {e}")
                            continue
                        if task.task_id not in self._pending_tasks:
                            self._pending_tasks[task.task_id] = task
                            self.task_received.emit(task)
                            # 与推送路径同一条文案，只在末尾标注通道（见 _on_print_task 的说明）
                            self.status_message.emit(
                                f"☁ 收到云端任务 #{task.task_id}: {task.file_name} "
                                f"({task.copies}份, {'双面' if task.duplex == 'on' else '单面'})"
                                + (" ⚡无障碍" if task.auto_print else "")
                                + (" ⏰预约" if (task.auto_print
                                               and getattr(task, "schedule_mode", "now") != "now") else "")
                                + "（HTTP 拉取）"
                            )
                            # 自动开始下载
                            self.accept_task(task.task_id)
                return True
            if resp.status_code in (401, 403):
                # 2026-11-23：HTTP 侧同样会被 403（body `{"message":"token 无效"}`）——
                # 与 WS 握手共用同一次「清死 token → 重签」，不再静默退化成 debug 一行。
                if self._recover_dead_device_token(status_code=resp.status_code):
                    return False    # 下一次拉取就带新 token
                logger.error(f"HTTP 拉单被拒（HTTP {resp.status_code}）：token 无效")
                return False
            logger.debug(f"HTTP 兜底拉单返回非 2xx: {resp.status_code}")
            return False
        except Exception as e:
            # P2: 拉取失败不再是 debug 级别 —— 需在日志中可见
            if quiet:
                logger.debug(f"HTTP 兜底拉取失败: {e}")
            else:
                logger.warning(f"HTTP 拉取排队任务失败: {e}")
            return False

    def pull_pending_all(self, quiet: bool = False, max_rounds: int = 20) -> int:
        """连续 HTTP 拉单直到队列为空，返回本次新领到的任务数。

        为什么必须连续拉：`/api/pull_queued_orders` 每次只返回**一个**任务（后端
        `fetch_and_lock_task` 的 `LIMIT 1`，为的是多台打印机并发领取时不重复分配），
        而自动打印（无障碍）只等 AUTO_PRINT_DEBOUNCE_MS（8 秒）就开打 —— 同一订单的
        「第 2 个文件」若没在这一轮里到齐，就只能等后端 30 秒扫描用 SocketIO 补推，
        那时第一份已经开打，**整张订单被拆成两个打印作业**（2026-10-25 现场
        HN20261025-0005 / 订单 753：6 页双面文件先打，1 页单面文件 14 秒后才到，
        进了补打队列，操作员看到「一次订单打了两次」）。

        `max_rounds` 是护栏：后端异常持续返任务时也不会无限循环（正常 1~3 轮即空）。
        本轮没有新任务、或本次 HTTP 失败即停（失败不重试 —— 交给
        `_pull_fallback_loop` 的退避循环）；停止事件置位时立即退出。
        """
        total = 0
        rounds = max(1, int(max_rounds))
        for _ in range(rounds):
            if self._stop_event.is_set():
                break
            before = set(self._pending_tasks)
            if not self.pull_pending(quiet=quiet):
                break                       # HTTP 不通 / 非 2xx：不在这里死循环
            new_ids = set(self._pending_tasks) - before
            if not new_ids:
                break                       # 队列已空
            total += len(new_ids)
        return total

    def _pull_fallback_loop(self):
        """断线期间的 HTTP 兜底拉单。

        服务端设备的「在线」只由 socketio 心跳维持（本机 30s ping / 服务端 90s 超时），
        而 /api/pull_queued_orders 又被同一心跳门控 —— socket 掉线但网络正常时（本机代理
        掐断长连接、namespace 握手超时、服务端连接重建），工具会彻底隐身：服务端把订单
        排队等它上线，它却在等 socket 恢复。这里在未连接时主动走 HTTP 保活 + 领单，
        让「双通道」名副其实。socket 正常时不发这个请求（推送与连线拉取已覆盖）。

        S1-09：改成**自调度**（每一轮跑完才排下一轮，间隔从"上一轮结束"算起，绝不会
        出现两轮叠着跑），失败按 1.5× 指数退避（上限 PULL_FALLBACK_BACKOFF_MAX），
        成功立刻恢复到 PULL_FALLBACK_INTERVAL。"""
        delay = float(PULL_FALLBACK_INTERVAL)
        while not self._stop_event.is_set():
            # wait 的返回值 = 事件是否被置位（停止）：True 直接退出，不再多跑一轮
            if self._stop_event.wait(delay):
                break
            if self._stop_event.is_set():
                break
            if self._connected or not self.api_url or not self.token:
                delay = float(PULL_FALLBACK_INTERVAL)   # socket 已恢复 / 未配置 → 回基线
                continue
            if not self._pull_lock.acquire(blocking=False):
                delay = float(PULL_FALLBACK_INTERVAL)   # 上一轮还没回来（网络卡住），不叠加
                continue
            ok = False
            try:
                ok = bool(self.pull_pending(quiet=True))
            except Exception as e:  # pull_pending 内部已兜底，这里只防意外
                logger.debug(f"HTTP 兜底拉取异常: {e}")
                ok = False
            finally:
                self._pull_lock.release()
            if ok:
                delay = float(PULL_FALLBACK_INTERVAL)
            else:
                delay = min(delay * PULL_FALLBACK_BACKOFF_FACTOR,
                            float(PULL_FALLBACK_BACKOFF_MAX))
                logger.debug(f"HTTP 兜底拉单失败 → {delay:.0f}s 后再试")

    # ── 接单接管（2026-11：多设备共连时仅启用接单的设备接收订单）──

    def claim_printer(self, owner_name: str = "") -> tuple[bool, str, dict]:
        """启用接单：请求后端将本机设为唯一接管者。
        返回 (成功?, 消息, 附加信息 dict)。被其他在线设备占用时成功=False，
        消息含「打印机已被 XXX 接管」，附加信息含 holder_name/holder_owner 供弹窗展示。"""
        if not self.api_url or not self.token:
            return False, "云端未配置，无法启用接单", {}
        try:
            resp = http_requests.post(
                f"{self.api_url}/api/printer/claim",
                headers=self._auth_headers(),
                json={"client_id": self.client_id, "device_name": self.device_name,
                      "owner_name": owner_name or ""},
                timeout=10,
            )
            try:
                data = resp.json()
            except Exception:
                data = {}
            if resp.ok and data.get("success"):
                self.take_orders = True
                self.status_message.emit("☁ 接单已启用（本机已加入可接单设备）")
                return True, data.get("message", "接单已启用"), data
            msg = data.get("message", "") if isinstance(data, dict) else ""
            return False, msg or f"接单启用失败（HTTP {resp.status_code}）", data or {}
        except Exception as e:
            return False, f"接单启用失败: {e}", {}

    def release_printer(self) -> tuple[bool, str]:
        """关闭接单：释放本机的接管者身份。"""
        if not self.api_url or not self.token:
            return False, "云端未配置"
        try:
            resp = http_requests.post(
                f"{self.api_url}/api/printer/release",
                headers=self._auth_headers(),
                json={"client_id": self.client_id},
                timeout=10,
            )
            try:
                data = resp.json()
            except Exception:
                data = {}
            if resp.ok and data.get("success"):
                self.take_orders = False
                self.status_message.emit("☁ 接单已关闭")
                return True, data.get("message", "接单已关闭")
            return False, (data.get("message", "") if isinstance(data, dict) else "") or "关闭接单失败"
        except Exception as e:
            return False, f"关闭接单失败: {e}"

    def get_printer_devices(self) -> dict:
        """拉取设备列表（计算机名/在线状态/所有者/是否接单），失败返回空 dict。"""
        if not self.api_url or not self.token:
            return {}
        try:
            resp = http_requests.get(
                f"{self.api_url}/api/printer/devices",
                headers=self._auth_headers(),
                timeout=10,
            )
            if resp.ok:
                data = resp.json()
                if isinstance(data, dict) and data.get("success"):
                    return data
            return {}
        except Exception as e:
            logger.warning(f"拉取设备列表失败: {e}")
            return {}

    def report_printer_capabilities(self, capabilities: list) -> tuple[bool, dict]:
        """把本机**在役打印队列**的双面能力批量上报云端（`/api/printer/capability`）。

        2026-12：云端按「设备 + 打印队列」记能力（manual > probe），再随 `printer_state` 下发回
        各台本地工具 —— 这是「人工盖一次章、换机器不用重盖」的唯一回路。条目由
        `capability_sync.build_report()` 生成：人工章发 source="manual"，自动探测发 "probe"
        （云端只让 manual 覆盖 manual，probe 不会翻转人工结论）。

        Returns: (是否成功, 服务端回包；失败时回包多半是 {})
        """
        items = [dict(x) for x in (capabilities or []) if isinstance(x, dict)][:32]
        if not items:
            return False, {}
        if not self.api_url or not self.token:
            return False, {}
        try:
            resp = http_requests.post(
                f"{self.api_url}/api/printer/capability",
                headers=self._auth_headers(),
                json={"client_id": self.client_id, "capabilities": items},
                timeout=10,
            )
            try:
                data = resp.json()
            except Exception:
                data = {}
            if resp.ok and isinstance(data, dict) and data.get("success"):
                return True, data
            logger.warning(f"上报打印机双面能力失败: HTTP {resp.status_code} "
                           f"{str((data or {}).get('message', ''))[:120]}")
            return False, data if isinstance(data, dict) else {}
        except Exception as e:
            logger.warning(f"上报打印机双面能力失败: {e}")
            return False, {}

    def bind_owner(self, owner_name: str) -> tuple[bool, str]:
        """绑定本设备所有者（收支成员姓名）。"""
        if not self.api_url or not self.token:
            return False, "云端未配置"
        try:
            resp = http_requests.post(
                f"{self.api_url}/api/printer/bind_owner",
                headers=self._auth_headers(),
                json={"client_id": self.client_id, "owner_name": owner_name or ""},
                timeout=10,
            )
            try:
                data = resp.json()
            except Exception:
                data = {}
            if resp.ok and data.get("success"):
                return True, data.get("message", "所有者已保存")
            return False, (data.get("message", "") if isinstance(data, dict) else "") or "保存失败"
        except Exception as e:
            return False, f"保存失败: {e}"

    def _post_connect_sync(self):
        """连接成功后的异步收尾（独立线程，不阻塞 socketio 读循环）：
        先重放离线状态队列，再拉取排队任务（先重放后拉取保证状态一致）。
        2026-11：若本机配置了接单 → 自动向后端续接单（重启/重连后保持接管身份）。"""
        try:
            self.sync_pending_statuses()
        except Exception as e:
            logger.warning(f"离线状态重放异常: {e}")
        # 接单续期：本机配置为接单时，连接后自动 claim（接管者掉线期间被他人接管会被拒，
        # 此时复位 take_orders 并通知 GUI 弹窗提示「打印机已被 XXX 接管」）
        if getattr(self, "take_orders", False):
            try:
                ok, msg, extra = self.claim_printer()
                if not ok:
                    self.take_orders = False
                    self.status_message.emit(f"☁ 接单续期失败: {msg}")
                    self.printer_state.emit({
                        "is_active": False,
                        "take_orders_rejected": True,
                        "message": msg,
                        "holder_name": extra.get("holder_name", "") if isinstance(extra, dict) else "",
                        "holder_owner": extra.get("holder_owner", "") if isinstance(extra, dict) else "",
                    })
            except Exception as e:
                logger.warning(f"接单续期异常: {e}")
        if self.accept_orders:
            try:
                # 必须**连续**拉到空：拉单接口每次只给一个任务，而同一订单的多文件要尽量
                # 同时到齐（自动打印只等 AUTO_PRINT_DEBOUNCE_MS=8s，晚到的会被拆成第二个
                # 打印作业 —— 2026-10-25 HN20261025-0005 现场）。见 pull_pending_all。
                self.pull_pending_all()
            except Exception as e:
                logger.warning(f"拉取排队任务异常: {e}")

    # ── 内部实现 ──

    def _run_loop(self):
        """后台主循环：连接 → 维持 → 重连。"""
        while not self._stop_event.is_set():
            if self._auth_fail_stop:
                # P1: auth_fail 达到最大重试次数，停止自动重连并保持提示（不再静默死亡）
                self.status_message.emit(
                    "☁ 认证失败已达最大重试次数，已停止自动重连（请检查 token 后重启工具）")
                break
            try:
                self._connect_and_wait()
            except Exception as e:
                logger.warning(f"CloudClient 连接异常: {e}")
            if not self._stop_event.is_set():
                if self._auth_fail_count > 0:
                    # auth_fail 场景：重连间隔 10s 起、封顶 60s（带小抖动防同步重试）
                    delay = min(
                        10 * (2 ** (self._auth_fail_count - 1)) * (1 + random.random() * 0.3), 60)
                else:
                    # 普通断线：指数退避 + 随机抖动，避免多实例惊群同时重连
                    delay = min(RECONNECT_BASE_DELAY * (2 ** self._reconnect_count)
                                * (1 + random.random()), RECONNECT_MAX_DELAY)
                self._reconnect_count += 1
                self.status_message.emit(
                    f"☁ {int(delay)}s 后重连（第 {self._reconnect_count} 次）...")
                self._stop_event.wait(delay)

    def _make_sio_session(self):
        """给 Socket.IO 的 HTTP 会话带上 `X-Printer-Token`（Engine.IO 首次轮询握手要过 token 门）。

        为什么不能只靠 WebSocket 头：Engine.IO 默认先走 polling 握手、再升级 WebSocket；
        握手请求（无 sid）正是服务端 `_sio_handshake_gate` 唯一检查的那一条。
        """
        try:
            sess = http_requests.Session()
            hdrs = self._auth_headers()
            if hdrs:
                sess.headers.update(hdrs)
            return sess
        except Exception as e:  # noqa: BLE001
            logger.warning(f"创建 Socket.IO HTTP 会话失败（回退默认会话）: {e}")
            return None

    def _connect_and_wait(self):
        """建立 SocketIO 连接并阻塞等待，直到断开或停止。"""
        import socketio as socketio_lib

        # S1-01：先自签本机专用 token（已有 / 已 4xx 拒绝则跳过），再用它建连
        self._ensure_device_token()

        # 云端直连：把云端主机名并入本进程 NO_PROXY，避免云端长连接被系统/环境代理
        # 掐死（每次建连都调，兼顾用户在设置里改了云端地址的情况；幂等）
        net_direct.ensure_direct(self.api_url, self.ws_url)
        # 上一轮若留下活着的 transport（如 namespace 握手失败）先断开，避免堆积
        self._release_sio()

        sio = socketio_lib.Client(
            reconnection=False,
            logger=False,
            engineio_logger=False,
            request_timeout=CONNECT_REQUEST_TIMEOUT,
            # S1-01：token 走请求头，不再拼 URL query
            #  · polling 握手用带默认头的 session；WebSocket 升级用 websocket_extra_options
            http_session=self._make_sio_session(),
            websocket_extra_options={"header": self._auth_headers()},
        )
        self._sio = sio

        connect_event = threading.Event()

        @sio.on("connect")
        def _on_connect():
            if self._sio is not sio:
                return  # 旧连接的迟到回调，忽略（否则会把新连接的状态改坏）
            self._connected = True
            self._token_heal_done = False   # 连上了 ⇒ 下一次被 403 还能再救一次
            self.connection_changed.emit(True)
            self.status_message.emit("☁ 已连接到云端服务器")
            self._start_heartbeat()
            # P1: 连接稳定 10s 后才清零退避计数，避免"连上即断"循环中退避被反复重置
            self._schedule_backoff_reset()
            # P2: 同步的 pull_pending 有 10s 超时，会阻塞 socketio 读循环 → 独立线程执行；
            # 线程内先重放离线状态队列、再拉取排队任务（先重放后拉取保证状态一致）
            threading.Thread(target=self._post_connect_sync, daemon=True,
                             name="cloud-post-connect").start()
            connect_event.set()

        @sio.on("disconnect")
        def _on_disconnect(reason=None):
            if self._sio is not sio:
                return  # 旧连接的迟到回调，忽略
            self._connected = False
            self.connection_changed.emit(False)
            self.status_message.emit("☁ 已断开云端连接" + disconnect_hint(reason))
            self._cancel_heartbeat()
            self._cancel_backoff_reset()
            connect_event.set()

        @sio.on("print_task")
        def _on_print_task(data):
            try:
                task = CloudTask(data)
            except (TypeError, ValueError, AttributeError) as e:
                # P1: 单条推送数据解析失败不崩溃，跳过该任务（AttributeError 兜底 __slots__ 遗漏）
                logger.error(f"解析推送的任务数据失败，已跳过: {e}")
                self.status_message.emit(f"☁ 收到无法解析的云任务，已跳过: {e}")
                return
            if not self.accept_orders:
                # 暂停接单的本地二次闸门（服务端已拦，这里兜竞态）：不落标签页、不自动下载/打印，
                # 立即让后端把已锁定的子任务退回 queued，等恢复接单后重推。
                self.defer_task_ids([task.task_id])
                self.status_message.emit(
                    f"⏸ 暂停接单中，已把云端任务 #{task.task_id} 退回队列: {task.file_name}")
                return
            if task.task_id not in self._pending_tasks:
                self._pending_tasks[task.task_id] = task
                self.task_received.emit(task)
                # 「收到任务」只在这里写一行（2026-10-28 收敛重复日志）：推送与 HTTP 拉取共用
                # 同一段文案（拉取多带「（HTTP 拉取）」后缀），GUI 侧不再重复写一行 —— 同一事件
                # 两行，现场会读成"任务收到了两次"。份数/单双面、⚡无障碍、⏰预约 全在这一行。
                self.status_message.emit(
                    f"☁ 收到云端任务 #{task.task_id}: {task.file_name} "
                    f"({task.copies}份, {'双面' if task.duplex == 'on' else '单面'})"
                    + (" ⚡无障碍" if task.auto_print else "")
                    + (" ⏰预约" if (task.auto_print
                                   and getattr(task, "schedule_mode", "now") != "now") else "")
                )
                # 自动开始下载
                self.accept_task(task.task_id)

        @sio.on("start_print")
        def _on_start_print(data):
            """预约单到点 / 解除冻结：后端发来开始打印指令（含新的目标时间）。
            本地通常已按 scheduled_ts 自触发，此信号用于冻结解除/兜底，GUI 侧幂等处理。"""
            order_id = data.get("order_id")
            task_ids = data.get("task_ids") or []
            if not self.accept_orders:
                self.status_message.emit(
                    f"⏸ 暂停接单中，忽略预约单 #{order_id} 的开始打印指令")
                return
            if isinstance(task_ids, int):
                task_ids = [task_ids]
            scheduled_ts = int(data.get("scheduled_ts", 0) or 0)
            self.start_print.emit(order_id, scheduled_ts, [int(t) for t in task_ids],
                                  int(data.get("server_ts") or 0))
            self.status_message.emit(f"☁ 预约单 #{order_id} 收到开始打印指令"
                                     + (f"（目标 {scheduled_ts}）" if scheduled_ts else ""))

        @sio.on("analyze_page_count")
        def _on_analyze_page_count(data):
            if not self.convert_worker:
                self.status_message.emit("⏸ 云端转换服务已关闭，忽略页数分析请求")
                return
            file_id = data.get("file_id", "")
            file_name = data.get("file_name", "")
            download_url = data.get("download_url", "")
            source_md5 = data.get("source_md5", "") or ""  # 后端携带 MD5 → 本地可先查缓存免下载
            # 后端按「这份文件的上传者」判定的放行位（2026-10-28：只看上传者）——
            # 分析用的转换引擎要与打印侧一致，否则回报的页数可能与实际打出来不符。
            # 缺字段（旧后端）一律 False ⇒ 仍强制 LibreOffice（S1-04 默认口径不破）。
            allow_com = bool(data.get("uploader_is_admin"))
            # 2026-12：Markdown 按每文件指定的引擎分析（旧后端不带 ⇒ auto）
            md_engine = str(data.get("md_engine") or "").strip().lower()
            if md_engine not in ("auto", "wkhtmltopdf", "browser", "pandoc"):
                md_engine = ""
            if file_id and download_url:
                self.status_message.emit(f"☁ 收到页数分析请求: {file_name}")
                self._spawn_analysis_thread(file_id, download_url, file_name, source_md5,
                                            allow_cloud_com=allow_com, md_engine=md_engine)

        @sio.on("cancel_page_analysis")
        def _on_cancel_page_analysis(data):
            file_id = data.get("file_id", "")
            if file_id:
                self._analysis_abort[file_id] = True
                self.status_message.emit(f"⛔ 已请求取消页数分析: {file_id[:8]}...")

        @sio.on("storage_config_updated")
        def _on_storage_config_updated(data):
            """后端推送：储存保留时间已更新 → 同步到本地缓存（小时级精度）。
            仅当与本地持久化值不同时记录日志，避免每次重连都刷屏。"""
            days = data.get("retention_days", None)
            hours = data.get("retention_hours", None)
            if days is not None and hours is not None:
                # S1-03：服务端值一律夹到 1..168（0 = 服务端"永不过期"→ 本地 24h 下限保护，
                # 详见 retention.py 模块注释；这是 DS-06 要求的"本地副本不得永久驻留"）
                new_hours = retention.effective_hours(int(days) * 24 + int(hours))
                old_hours = self._CACHE_RETENTION_HOURS
                if new_hours == old_hours:
                    return  # 未变化，跳过日志和清理
                self._CACHE_RETENTION_HOURS = new_hours
                # 持久化到本地文件，下次启动直接恢复此值
                self._save_retention(new_hours)
                # 友好显示
                if new_hours >= 24 and new_hours % 24 == 0:
                    display = f"{new_hours // 24}天"
                else:
                    display = f"{new_hours}小时"
                old_display = f"{old_hours // 24}天" if old_hours >= 24 and old_hours % 24 == 0 else f"{old_hours}小时"
                self.status_message.emit(f"📦 缓存保留时间已同步: {old_display} → {display}")
                # 立即按新规则清理（PDF 缓存 + 本地单缩略图缓存）
                self._cleanup_pdf_cache()
                try:
                    import order_thumbs as _ot
                    _ot.prune_expired(new_hours)
                except Exception:
                    pass

        @sio.on("clear_local_cache")
        def _on_clear_local_cache(data):
            """后端推送：管理员清空了服务器缓存 → 同步清空本地 PDF 缓存"""
            msg = data.get("message", "管理员清空缓存") if isinstance(data, dict) else str(data)
            self.status_message.emit(f"📦 收到清空指令: {msg}")
            removed = 0
            index = self._load_cache_index()
            for key in list(index.keys()):
                # P1（审计 2026-12）：索引 key 就是缓存文件名主体，可能带
                # `_landscape`/`_portrait`/`_eword`/`_ewps` 后缀；旧代码按纯 md5 拼名，
                # 带后缀条目的文件永远匹配不上 → "清空缓存"实际清不掉。
                pdf_path = os.path.join(self._cache_dir, f"{key}.pdf")
                if os.path.isfile(pdf_path):
                    try:
                        os.remove(pdf_path)
                        removed += 1
                    except OSError:
                        pass
            # 回收无索引孤儿文件（索引已整份删除，剩下的 .pdf 必然无人引用）
            try:
                for name in os.listdir(self._cache_dir):
                    if not name.lower().endswith(".pdf"):
                        continue
                    try:
                        os.remove(os.path.join(self._cache_dir, name))
                        removed += 1
                    except OSError:
                        pass
            except OSError:
                pass
            if os.path.exists(self._cache_index_path()):
                try:
                    os.remove(self._cache_index_path())
                except OSError:
                    pass
            # 同步清空本机本地单缩略图缓存（与云端文件/缓存保持一致策略）
            thumb_removed = 0
            try:
                import order_thumbs as _ot
                thumb_removed = _ot.clear_all()
            except Exception:
                pass
            extra = f"、本地缩略图 {thumb_removed} 张" if thumb_removed else ""
            self.status_message.emit(f"📦 已清空本地 PDF 缓存 ({removed} 个文件{extra})")

        @sio.on("order_canceled")
        def _on_order_canceled(data):
            """订单不再该打印：顾客主动取消，或管理员在结算页人工订正为终态。

            人工订正复用同一事件（后端热部署即对存量客户端生效），区别只在 payload：
            reason=="manual_fix" + status="<新状态>"（**必须是字符串**）⇒ 第 3 参带状态名；
            用户取消不带（fix_status 为 ""），文案与既有语义完全一致。"""
            order_id = int(data.get("order_id", 0)) if isinstance(data, dict) else 0
            task_ids = data.get("task_ids", []) if isinstance(data, dict) else []
            reason = str(data.get("reason") or "") if isinstance(data, dict) else ""
            # status 只认字符串（与后端 `isinstance(raw_status, str)` 的 fail-closed 同调）：
            # 缺失/数字/对象等畸变载荷一律不当订正，退化成既有「用户取消」语义，不伪造订正文案。
            _st = data.get("status") if isinstance(data, dict) else None
            fix_status = _st.strip() if isinstance(_st, str) else ""
            if reason == "manual_fix" and fix_status:
                self.status_message.emit(
                    f"☁ 订单 #{order_id} 已被人工订正为「{order_status_label_cn(fix_status)}」，"
                    f"本机相关任务已停止")
            else:
                fix_status = ""      # 非人工订正一律按旧语义（用户取消）处理
                self.status_message.emit(f"☁ 订单 #{order_id} 已被用户取消")
            self.order_canceled.emit(order_id, task_ids, fix_status)
            # 从待处理列表中移除对应任务
            for tid in task_ids:
                self._pending_tasks.pop(tid, None)

        @sio.on("printer_state")
        def _on_printer_state(data):
            """后端下发接单状态：本机是否启用接单、全部可接单设备、本机所有者。
            2026-12：多设备接单 —— 不再有「唯一接管者」，多台设备可同时启用接单。"""
            try:
                payload = dict(data or {})
            except Exception:
                payload = {}
            self.last_printer_state = payload
            self.printer_state.emit(payload)
            if payload.get("is_active"):
                # 状态陈述（每次连上/收到 printer_state 都会说一遍），不是"刚刚启用"的事件 ——
                # 旧文案「本机已启用接单」容易被读成"刚开启接单"，改用正在进行时。
                self.status_message.emit("☁ 本机正在接单（可接收云端订单）")
            else:
                claiming = payload.get("claiming_devices") or {}
                if claiming:
                    self.status_message.emit(f"☁ 当前有 {len(claiming)} 台设备启用接单，本机未接单")

        @sio.on("font_available")
        def _on_font_available(data):
            """云端字体库（P1）：别的设备刚上传了本机在等的字体。

            只转给 GUI 主线程（提示 + 让下次 catalog 重新拉），不弹模态窗。
            """
            try:
                payload = dict(data or {})
            except Exception:
                payload = {}
            self.font_available.emit(payload)

        @sio.on("set_stack_mode")
        def _on_set_stack_mode(data):
            """移动端请求切换本机「🖐 攒批模式」（2026-10）。

            这里只把请求转给 GUI 主线程 —— 真正的忙闲校验与落盘在
            `MainWindow._on_remote_stack_mode`（执行前**再自查一次**，防服务端镜像过期导致的
            竞态；本机忙时直接拒绝并把原因回报云端）。

            2026-11 需求 2：载荷带 `reason == "offline_intent"` 时表示**离线时记下的期望值**
            在设备上线后补发。这种指令不是"现在有人点了开关"，设备端要先跟本地配置比对
            （一致就只回报、不一致才切换），所以单独走 `stack_intent_requested` 信号。
            """
            cmd = parse_stack_command(data)
            enable, by = cmd["enable"], cmd["by"]
            if cmd["intent"]:
                self.status_message.emit(
                    f"[stack_intent] 云端补发离线期望：{'开启' if enable else '关闭'}"
                    f"「🖐 攒批模式」（操作者：{by or '云端'}）")
                self.stack_intent_requested.emit(enable, by, cmd["request_id"])
                return
            self.status_message.emit(
                f"📱 移动端请求{'开启' if enable else '关闭'}「🖐 攒批模式」")
            self.stack_mode_requested.emit(enable, by)

        @sio.on("request_log")
        def _on_request_log(data):
            """后端收集在线设备日志：读取本机日志尾部并回报（logs 事件）。

            ⚠ 出站前必须过 daily_log.clip_for_json：单帧 JSON 超过服务端
            max_http_buffer_size（262144）时 engineio 会拆掉整条连接，
            现场表现就是「一拉日志云端就掉线」。裁剪后仍是一段可读的尾部日志。"""
            try:
                request_id = int((data or {}).get("request_id", 0) or 0)
                max_bytes = int((data or {}).get("max_bytes", 0) or 0)
                json_max = int((data or {}).get("json_max_bytes", 0) or 0)
            except (TypeError, ValueError):
                request_id, max_bytes, json_max = 0, 0, 0
            import daily_log
            content = self._read_local_log_tail(max_bytes or LOG_TAIL_BYTES)
            content, clipped = daily_log.clip_for_json(
                content, json_max or LOG_JSON_MAX_BYTES)
            if self._sio_emit("logs", {"request_id": request_id,
                                       "content": content,
                                       "truncated": clipped}):
                note = "，已裁剪到单帧上限" if clipped else ""
                self.status_message.emit(
                    f"📋 已回报本机日志（云端日志收集, {len(content)} 字节{note}）")

        @sio.on("request_log_files")
        def _on_request_log_files(data):
            """云端要「本机日志文件清单」（按文件拉取的第一步）。"""
            try:
                request_id = int((data or {}).get("request_id", 0) or 0)
            except (TypeError, ValueError):
                request_id = 0
            import daily_log
            files = daily_log.list_log_files(self._logs_dir())
            self._sio_emit("log_files", {"request_id": request_id,
                                         "files": files, "proto": LOG_PROTO})

        @sio.on("request_log_chunk")
        def _on_request_log_chunk(data):
            """云端要本机某个日志文件的一段（按文件拉取的第二步，循环到 eof）。"""
            data = data or {}
            try:
                request_id = int(data.get("request_id", 0) or 0)
                offset = max(0, int(data.get("offset", 0) or 0))
                max_bytes = int(data.get("max_bytes", 0) or 0)
            except (TypeError, ValueError):
                request_id, offset, max_bytes = 0, 0, 0
            name = str(data.get("name") or "").strip()
            import daily_log
            chunk = daily_log.read_slice(
                self._logs_dir(), name, offset,
                max_bytes=max(1024, min(LOG_CHUNK_BYTES, max_bytes or LOG_CHUNK_BYTES)))
            content, clipped = daily_log.clip_for_json(
                chunk.get("content") or "", LOG_JSON_MAX_BYTES)
            self._sio_emit("log_chunk", {
                "request_id": request_id,
                "name": name,
                "offset": offset,
                "content": content,
                "next_offset": chunk.get("next_offset") or 0,
                "eof": bool(chunk.get("eof")),
                "size": chunk.get("size") or 0,
                "truncated": clipped or not chunk.get("ok", True),
                "error": chunk.get("error") or "",
            })

        @sio.on("pong")
        def _on_pong():
            pass

        # 🔴-D20：print_success / print_fail 的回执。收到就撤掉待确认登记，
        # 没收到（半开链路）则由 ACK_TIMEOUT_SEC 计时器转离线队列重放。
        @sio.on("print_success_ack")
        def _on_print_success_ack(data):
            if self._sio is not sio:
                return  # 旧连接的迟到回调
            self._clear_pending_ack((data or {}).get("task_id"))

        @sio.on("print_fail_ack")
        def _on_print_fail_ack(data):
            if self._sio is not sio:
                return
            self._clear_pending_ack((data or {}).get("task_id"))

        @sio.on("auth_fail")
        def _on_auth_fail(data):
            if self._sio is not sio:
                return  # 旧连接的迟到回调，忽略（否则会掐断当前连接）
            msg = data.get("message", "未知原因") if isinstance(data, dict) else str(data)
            # S1-01：本机专用 token 失效（被吊销/轮换）→ 回退全局 token，并允许下次重连重新自签；
            # 通知 GUI 清掉已保存的本机 token（否则重启会一直用失效 token 重试）。
            if self.device_token:
                self.device_token = ""
                self._self_sign_done = False
                self._self_sign_forbidden = False
                logger.warning("本机专用 token 已失效，回退全局 token")
                try:
                    self.token_invalid.emit()
                except Exception:
                    pass
            self._auth_fail_count += 1
            logger.error(f"认证失败({self._auth_fail_count}/{MAX_AUTH_FAIL_RETRIES}): {msg}")
            self.status_message.emit(
                f"☁ 认证失败: {msg}（{self._auth_fail_count}/{MAX_AUTH_FAIL_RETRIES}，将按退避自动重连）")
            self.auth_failed.emit(msg)
            # P1: 不再 _stop_event.set() 静默停摆 —— 保持连接循环，
            # 由 _run_loop 按 10s→60s 退避自动重连，达上限后停止并保持提示
            if self._auth_fail_count >= MAX_AUTH_FAIL_RETRIES:
                self._auth_fail_stop = True
            # 服务端通常认证失败即断开；此处主动断开确保 _run_loop 进入退避重连
            try:
                sio.disconnect()
            except Exception:
                pass

        # 连接
        # S1-01：token 只走 X-Printer-Token 头（query 里不再出现 token，nginx/代理日志零凭据）
        _mode = self._mode_payload()
        connect_url = (f"{self.ws_url}?client_id={self.client_id}"
                       f"&device_name={quote(self.device_name)}"
                       f"&log_proto={LOG_PROTO}"
                       f"&sched_proto=1"
                       f"&md_engines={quote(available_md_engines_csv())}"
                       f"&accept_orders={1 if _mode['accept_orders'] else 0}"
                       f"&convert_worker={1 if _mode['convert_worker'] else 0}"
                       f"&pause_source={quote(_mode['pause_source'])}"
                       f"&pause_reason={quote(_mode['pause_reason'])}"
                       f"&pause_until={quote(_mode['pause_until'])}")
        self.status_message.emit(f"☁ 正在连接 {self.ws_url} ...")
        _try = 0
        while True:
            _try += 1
            try:
                sio.connect(connect_url, wait_timeout=CONNECT_WAIT_TIMEOUT)
                break
            except Exception as e:
                # 403：本机 token 可能被轮换/吊销 —— 救一次（清死 token → 重签 → 立刻再试）
                if _try == 1 and self._recover_dead_device_token(e):
                    # 新 token 必须真正进到下一次握手：session 默认头是建连前拍的快照，
                    # 不刷新就会拿旧 token 再 403 一次（现场就是这么无限循环的）。
                    try:
                        _sess = self._make_sio_session()
                        _eio = getattr(sio, "eio", None)
                        if _sess is not None and _eio is not None:
                            _eio.http = _sess
                            _eio.websocket_extra_options = {"header": self._auth_headers()}
                    except Exception as _e:  # noqa: BLE001
                        logger.warning(f"重签后刷新 Socket.IO 会话失败: {_e}")
                    continue
                self.status_message.emit(f"☁ 连接失败: {e}")
                # 失败时 engineio 可能已建立 transport（如 namespace 握手超时）→ 断开再重试
                self._release_sio()
                return

        # 阻塞等待断开
        while self._connected and not self._stop_event.is_set():
            connect_event.wait(1.0)
            connect_event.clear()

    # ── 心跳 ──

    def _start_heartbeat(self):
        self._cancel_heartbeat()
        self._schedule_heartbeat()

    def _schedule_heartbeat(self):
        if self._stop_event.is_set():
            return
        self._heartbeat_timer = threading.Timer(HEARTBEAT_INTERVAL, self._send_heartbeat)
        self._heartbeat_timer.daemon = True
        self._heartbeat_timer.start()

    def _send_heartbeat(self):
        if self._sio and self._connected:
            try:
                # 2026-12：心跳顺带刷新设备可用 Markdown 引擎（引擎是运行时探测的）
                self._sio.emit("ping", {"md_engines": available_md_engines_csv()})
            except Exception:
                pass
        self._schedule_heartbeat()

    def _cancel_heartbeat(self):
        if self._heartbeat_timer:
            self._heartbeat_timer.cancel()
            self._heartbeat_timer = None

    # ── 退避计数稳定性重置 ──

    def _schedule_backoff_reset(self):
        """连接稳定 10s 后才清零退避计数（防止连上即断时退避被反复重置）。"""
        self._cancel_backoff_reset()
        t = threading.Timer(10.0, self._reset_backoff_if_stable)
        t.daemon = True
        self._stability_timer = t
        t.start()

    def _reset_backoff_if_stable(self):
        if self._connected:
            self._reconnect_count = 0
            logger.debug("连接已稳定 10s，退避计数已清零")
        self._stability_timer = None

    def _cancel_backoff_reset(self):
        if self._stability_timer:
            self._stability_timer.cancel()
            self._stability_timer = None

    # ── 临时文件清理 ──

    def _cleanup_old_temp_files(self):
        """清理 %TEMP% 下残留超过 24h 的旧版临时文件（hn_cloud_*/hn_analyze_*）。

        2026-12 起云端任务下载文件已改存暂存目录（%APPDATA%\\HN打印工具\\file_cache，
        见 staging.py），不再受临时目录清理影响；此方法只用于回收**旧版本遗留在 %TEMP%
        的下载文件**以及页数分析的临时文件（hn_analyze_*，用完即删，此处为崩溃兜底）。"""
        cutoff = time.time() - 24 * 3600
        try:
            for name in os.listdir(tempfile.gettempdir()):
                if name.startswith("hn_cloud_") or name.startswith("hn_analyze_"):
                    p = os.path.join(tempfile.gettempdir(), name)
                    try:
                        if os.path.isfile(p) and os.path.getmtime(p) < cutoff:
                            os.remove(p)
                            logger.info(f"已清理过期临时文件: {name}")
                    except OSError:
                        pass
        except OSError as e:
            logger.warning(f"清理旧临时文件失败: {e}")

    # ── 文件下载 ──

    def _download_file(self, task: CloudTask):
        """后台下载文件。成功则 task.local_path 有值，status='ready'。
        若 source_md5 已在 PDF 缓存中，跳过下载直接使用缓存。
        P1: 下载并发上限由 _download_semaphore（BoundedSemaphore(4)）控制，
        无空闲槽位时在后台线程内等待，不阻塞 GUI。"""
        self._download_semaphore.acquire()
        try:
            self._download_file_inner(task)
        finally:
            self._download_semaphore.release()

    def _download_file_inner(self, task: CloudTask):
        """下载核心逻辑（MD5 校验重试、文件名净化、幽灵任务检查、失败清理）。"""
        task_id = task.task_id
        url = task.download_url

        if not url:
            task.status = "error"
            task.error_message = "缺少下载链接"
            self.task_updated.emit(task)
            return

        # 若后端已提供 source_md5 且本地 PDF 缓存已命中，跳过下载（图片按方向后缀分开缓存）。
        # `.doc` / `.docx` 除外：转换引擎取决于文档内容（作者程序），未下载无法确定 → 一律
        # 下载后判断，避免命中旧引擎（如 Word 渲染 WPS 页脚文本框页码）的错误缓存。
        if task.source_md5:
            _dl_ext = os.path.splitext(task.file_name)[1].lower()
            # `.ppt/.pptx` / 表格的产物随引擎+版式签名变化（`ppt_printer`/`xlsx_printer`
            # cache_key），下载前既拿不到任务版式、也可能因云端强制 LibreOffice 而不同于
            # 本地引擎缓存 ⇒ 不按纯 MD5 预查，保守下载后按真实任务选项转换/查带签名缓存。
            if (_dl_ext not in _CACHE_ENGINE_ISOLATED_EXTS
                    and _dl_ext not in _PPT_PDF_EXTS
                    and _dl_ext not in _XLSX_PDF_EXTS):
                # 2026-12：`.md` 的产物随 md_engine 变化 —— 查缓存必须带引擎标签，
                # 否则 md_engine=browser 的任务会命中 auto 引擎留下的旧 PDF。
                _dl_cache_engine = cache_engine_for(
                    task.file_name, "", resolve_task_md_engine(getattr(task, "md_engine", "")))
                cached_pdf, cached_meta = self._get_cached_pdf(
                    task.source_md5, task.image_orientation, _dl_cache_engine)
                if cached_pdf:
                    # D5 第 9 条：共享缓存会被保留期清理/放弃订单删掉 ⇒ 先复制成任务自持的
                    # 暂存副本再挂上去（复制失败才回退共享缓存本体，功能不退化）。
                    owned = self._materialize_cached_file(task, cached_pdf, cached_meta)
                    task.local_path = owned or cached_pdf
                    if owned:
                        # 已挂到任务上（按引用清扫即保护），解除「使用中」标记；
                        # 顺序不能反：先挂引用再解除，否则中间窗口可能被清扫删掉。
                        try:
                            staging.unreserve(owned)
                        except Exception:
                            pass
                    task.status = "ready"
                    task.download_progress = 100
                    self.task_updated.emit(task)
                    self.status_message.emit(
                        f"☁ 缓存命中 #{task_id}: {task.file_name} (MD5={task.source_md5[:8]}...，跳过下载)"
                    )
                    self._report_file_ready_if_scheduled(task)
                    self._spawn_thumb_upload(task, owned or cached_pdf, task.file_name)
                    return

        dest: str = ""
        _dest_holder: list[str] = [""]
        # P0-2: 后端 pull/push payload 若提供 source_md5，下载完成后比对校验
        # （后端需在 pull/push payload 中带上 source_md5 字段才能启用该校验）
        expected_md5 = task.source_md5
        try:
            self.status_message.emit(f"☁ 开始下载 #{task_id}: {task.file_name}")
            dest, source_md5, original_name = self._download_with_retry(
                task, task_id, url, expected_md5, _dest_holder)
            task.source_md5 = source_md5

            # P1: 幽灵任务检查 —— 下载期间任务已被取消/打回（从 _pending_tasks 移除），
            # 不再触发 GUI 回调，并删除临时文件
            if task.task_id not in self._pending_tasks:
                try:
                    if os.path.isfile(dest):
                        os.remove(dest)
                except OSError:
                    pass
                logger.info(f"任务 #{task.task_id} 下载完成但已不在待处理列表（取消/打回），结果丢弃")
                return

            # 若为 PDF 且缓存尚无，存入本地 PDF 缓存
            ext = os.path.splitext(original_name)[1].lower()
            if ext == ".pdf":
                cached, _ = self._get_cached_pdf(source_md5)
                if not cached:
                    self._save_pdf_to_cache(source_md5, dest, original_name, ext,
                                            page_count=0)  # 页数在打印时确定

            task.local_path = dest
            task.status = "ready"
            task.download_progress = 100
            # S1-03：把服务端该文件的保留期记到副本目录的侧车（只存小时数），
            # 启动扫描按它清理；后端没下发（旧版后端/0）则侧车不写、回落默认 24h。
            try:
                retention.write_sidecar(dest, task.retention_hours)
            except Exception:
                pass
            self.task_updated.emit(task)
            # 「下载完成」同样只在这里写一行（GUI 侧的「云端任务 #N 下载完成」已删）：
            # 文件名/字节数/⚡无障碍 都在这一行，事件本身已经是"可以打了"的信号。
            self.status_message.emit(
                f"☁ 下载完成 #{task_id}: {original_name} ({os.path.getsize(dest)} bytes)"
                + (" ⚡无障碍" if task.auto_print else "")
            )
            self._report_file_ready_if_scheduled(task)
            self._spawn_thumb_upload(task, dest, original_name)

        except Exception as e:
            task.status = "error"
            task.error_message = str(e)
            # P1: 失败路径删除残留的半截文件；成功路径文件保留给打印用，
            # 打印完成后由 GUI 侧的按引用清扫（_sweep_staged_files）负责回收
            # （重试过程中每次落盘的 dest 记在 _dest_holder 里，这里要连它一起清）
            for _p in (dest, _dest_holder[0]):
                if _p:
                    _purge_partial(_p)
            self.task_updated.emit(task)
            self.status_message.emit(f"☁ 下载失败 #{task.task_id}: {e}")
        finally:
            # 下载结束（成功已挂到 task.local_path / 失败已删除）→ 解除「使用中」标记
            staging.unreserve(_dest_holder[0] or dest)

    # ── 下载：单次尝试 + 退避重试 ──

    def _download_once(self, task: CloudTask, task_id: int, url: str,
                       expected_md5: str, dest_holder: list[str]) -> tuple[str, str, str]:
        """下载一次到暂存目录，返回 `(dest, md5, original_name)`。

        网络异常原样抛出（交给 `_download_with_retry` 判断能不能重试）；
        MD5 与后端声明不一致抛 `_DownloadMD5Mismatch`。
        `dest_holder[0]` 始终指向最后一次落盘路径，供调用方清理半截文件。
        """
        resp = http_requests.get(url, timeout=120, stream=True)
        resp.raise_for_status()

        # 文件名：**优先用任务自带的名字**（推送 payload 里就是对的），响应头只在
        # 任务名叫不出来时兜底。别再无条件改用响应头：Flask 对非 ASCII 名只给
        # ASCII 兜底（中文被吃光、只剩 ".pdf"），而真名在 filename*= 里 ——
        # 老写法无条件取第一个 filename=，于是中文名云端订单必然打成"不支持的文件类型"。
        original_name = resolve_download_name(
            task.file_name, resp.headers.get("Content-Disposition", ""), task_id)
        if not original_name:
            original_name = f"cloud_task_{task_id}.dat"

        # 下载到程序暂存目录（%APPDATA%\\HN打印工具\\file_cache\\cloud_<task_id>\\）：
        # 不再用 %TEMP% —— 临时目录被磁盘清理/安全软件清理或重启后文件会消失，
        # 而预约打印可能数小时后才到点；暂存目录里的文件同样受 GUI 按引用清理保护。
        dest = ""
        try:
            cand = staging.cloud_download_path(task_id, original_name)
            if staging.ensure_dir_for(cand):
                dest = cand
            else:
                logger.warning("暂存子目录不可用，回退下载到系统临时目录")
        except Exception as e:
            logger.warning(f"暂存目录不可用，回退下载到系统临时目录: {e}")
        if not dest:
            dest = os.path.join(tempfile.gettempdir(), f"hn_cloud_{task_id}_{original_name}")
        dest_holder[0] = dest
        # 标记「使用中」：下载/写缓存期间即使触发暂存清扫也不删（防刚下好就被清掉）
        staging.reserve(dest)

        total = int(resp.headers.get("content-length", 0))
        downloaded = 0

        md5_hasher = hashlib.md5()
        with open(dest, "wb") as f:
            for chunk in resp.iter_content(chunk_size=65536):
                if not chunk:
                    continue
                f.write(chunk)
                md5_hasher.update(chunk)
                downloaded += len(chunk)
                if total > 0:
                    progress = int(downloaded / total * 100)
                    if progress != task.download_progress:
                        task.download_progress = progress
                        self.task_updated.emit(task)

        # 计算本地 MD5（校验通过后才写入 task，供后续缓存查找）
        source_md5 = md5_hasher.hexdigest()
        if expected_md5 and source_md5 != expected_md5:
            # P0-2: 与后端声明不一致 —— 删掉半截文件，交给调用方决定重下一次
            _purge_partial(dest)
            raise _DownloadMD5Mismatch(
                f"MD5 校验失败: 期望 {expected_md5}，实际 {source_md5}")
        return dest, source_md5, original_name

    def _download_with_retry(self, task: CloudTask, task_id: int, url: str,
                             expected_md5: str,
                             dest_holder: list[str]) -> tuple[str, str, str]:
        """下载并处理两类可恢复错误：MD5 不一致（重试 1 次）、瞬时网络中断（退避重试）。

        2026-11-04 起：网络抖动不再直接判死任务（旧行为见模块顶部 `_DOWNLOAD_NET_ATTEMPTS`
        的现场说明）。4xx 业务拒绝、磁盘错误等**不重试**，立刻抛给上层走失败上报。
        """
        md5_tries = 0
        net_tries = 0
        while True:
            try:
                return self._download_once(task, task_id, url, expected_md5, dest_holder)
            except _DownloadMD5Mismatch as e:
                md5_tries += 1
                if md5_tries >= 2:
                    raise ValueError(f"{e}（重试后仍不一致）")
                logger.warning(f"任务 #{task_id} {e}，重试一次")
                self.status_message.emit(
                    f"☁ MD5 校验失败，重新下载 #{task_id}（第 2 次尝试）")
                task.download_progress = 0
                continue
            except Exception as e:
                transient = _is_transient_download_error(e)
                if not transient or net_tries >= _DOWNLOAD_NET_ATTEMPTS - 1:
                    raise
                # 任务在等待期间被取消/打回 → 没必要再下
                if task.task_id not in self._pending_tasks:
                    raise
                delay = _DOWNLOAD_NET_BACKOFF[min(net_tries, len(_DOWNLOAD_NET_BACKOFF) - 1)]
                net_tries += 1
                logger.warning(
                    f"任务 #{task_id} 下载中断（{type(e).__name__}: {e}），"
                    f"{delay:g}s 后第 {net_tries + 1}/{_DOWNLOAD_NET_ATTEMPTS} 次尝试")
                self.status_message.emit(
                    f"☁ 网络中断，{delay:g}s 后重试 #{task_id}"
                    f"（{net_tries + 1}/{_DOWNLOAD_NET_ATTEMPTS}）: {e}")
                _purge_partial(dest_holder[0])
                dest_holder[0] = ""
                task.download_progress = 0
                time.sleep(delay)


    def _report_file_ready_if_scheduled(self, task: CloudTask):
        """预约单文件下载完成 → 上报 file_ready（后端 downloading→waiting，冻结时自动解除）。
        断线时静默跳过，由本地冻结自恢复逻辑兜底。"""
        if task.order_id and getattr(task, "schedule_mode", "now") != "now":
            try:
                self.report_file_ready(task.order_id, [task.task_id])
            except Exception as e:
                logger.warning(f"上报 file_ready 异常: {e}")

    # ── PDF 缓存（MD5 绑定，默认 7 天自动清理）──

    _CACHE_DIR: str | None = None
    # S1-03：本地缓存保留期（小时）。上限 168h，缺省 24h，**"0 = 永不过期"的旧口径已废弃**
    # （DS-06：顾客文件不能因为管理员把全局保留期设成 0 就在店铺机上永久驻留）。
    _CACHE_RETENTION_HOURS = retention.DEFAULT_RETENTION_HOURS

    @property
    def cache_retention_hours(self) -> int:
        """当前生效的本地缓存保留期（已夹紧 1..168），供 GUI 启动扫描复用同一口径。"""
        return retention.effective_hours(self._CACHE_RETENTION_HOURS)

    def _retention_path(self) -> str:
        """持久化保留时间的侧边文件路径。"""
        return os.path.join(self._cache_dir, "retention.json")

    def _load_retention(self):
        """从本地文件加载上次保存的保留时间，并按 1..168 夹紧（旧值 0/超限一并归一）。"""
        path = os.path.join(self._cache_dir, "retention.json")
        if os.path.exists(path):
            try:
                with open(path, "r", encoding="utf-8") as f:
                    data = json.load(f)
                    val = int(data.get("retention_hours", 0))
                    self._CACHE_RETENTION_HOURS = retention.effective_hours(val)
            except (OSError, ValueError, json.JSONDecodeError):
                pass

    def _save_retention(self, hours: int):
        """将保留时间持久化到本地文件，供下次启动恢复（写入前夹紧）。"""
        path = os.path.join(self._cache_dir, "retention.json")
        try:
            with open(path, "w", encoding="utf-8") as f:
                json.dump({"retention_hours": retention.effective_hours(hours)}, f)
        except OSError:
            pass

    @property
    def _cache_dir(self) -> str:
        if self._CACHE_DIR:
            return self._CACHE_DIR
        # 缓存目录统一在 %APPDATA%\HN打印工具\pdf_cache（可重建，安装覆盖不丢数据）
        import paths as _paths
        d = _paths.pdf_cache_dir()
        self._CACHE_DIR = d
        return d

    def _cache_index_path(self) -> str:
        return os.path.join(self._cache_dir, "index.json")

    def _cache_index_guard(self):
        import pdf_cache_index as _pci  # noqa: PLC0415
        return _pci.lock_for(self._cache_dir)

    def _load_cache_index(self) -> dict:
        import pdf_cache_index as _pci  # noqa: PLC0415
        return _pci.read_index(self._cache_dir)

    def _save_cache_index(self, index: dict):
        # 共享目录锁 + 唯一临时文件原子写（见 pdf_cache_index.write_index）
        import pdf_cache_index as _pci  # noqa: PLC0415
        _pci.write_index(self._cache_dir, index)

    def _compute_md5_file(self, file_path: str) -> str:
        md5 = hashlib.md5()
        with open(file_path, "rb") as f:
            while True:
                chunk = f.read(65536)
                if not chunk:
                    break
                md5.update(chunk)
        return md5.hexdigest()

    @staticmethod
    def _infer_cache_engine(path: str, ext: str) -> str:
        """页数分析路径推断缓存用的引擎后缀（与 GUI 侧 cache_engine_for 同一规则）。

        仅 `.doc` / `.docx` 才可能非空：读作者程序（.docx 看 last editor，.doc 扫
        作者标记）→ 优先同名引擎，取其可用者。其余格式、读不出作者、或 word/wps 都不可用
        → 返回 ""（等于不按引擎隔离，与 GUI 侧 engine="libreoffice" 时的结果一致）。
        """
        if ext not in _CACHE_ENGINE_ISOLATED_EXTS or not path:
            return ""
        try:
            from converter import _read_office_last_editor, get_available_engines
            editor = _read_office_last_editor(path)
            available = get_available_engines()
            preferred = "wps" if editor == "wps" else "word"
            for eng in [preferred] + [e for e in _CACHE_ENGINE_SUFFIXABLE if e != preferred]:
                if available.get(eng, False):
                    return eng
        except Exception:
            pass
        return ""

    def _materialize_cached_file(self, task, cached_pdf: str, cached_meta: dict | None) -> str | None:
        r"""把缓存命中的**共享** PDF 复制成**任务自持**的暂存文件；成功返回副本路径并保持
        `staging.reserve`（调用方挂到 `task.local_path` 后必须 `staging.unreserve`），
        失败返回 None 让调用方回退共享缓存本体。

        为什么要复制（D5 第 9 条）：`pdf_cache\<key>.pdf` 是**跨任务共享**的（key = MD5 +
        方向/引擎后缀），而删它的路径有三条 —— `_cleanup_pdf_cache()`（保留期到期 / 无索引
        孤儿回收）、`remove_cached_pdf()`（放弃订单时的清理），以及用户在收支清算页把保留
        时间调小。GUI 的按引用清扫只保护 `file_cache\cloud_<task_id>\` 下的文件，**不覆盖
        pdf_cache**。旧写法直接把 `task.local_path` 指向共享缓存 ⇒ 任务还挂在列表上（预约单
        要等数小时才到点）时文件被清掉，点打印报「文件不存在」。复制后与下载路径同源同口径
        （受按引用清扫保护、完成/放弃时统一回收），共享缓存照旧跨任务复用。

        复制失败（磁盘满 / 暂存目录不可用）只降级为旧行为，功能不因暂存而不可用。"""
        if not cached_pdf or not os.path.isfile(cached_pdf):
            return None
        try:
            name = (cached_meta or {}).get("original_name", "") or ""
        except AttributeError:
            name = ""
        if not name:
            name = task.file_name or f"cloud_task_{task.task_id}.pdf"
        if os.path.splitext(name)[1].lower() != ".pdf":
            name = os.path.splitext(name)[0] + ".pdf"   # 缓存里存的永远是 PDF
        dest = ""
        try:
            dest = staging.cloud_download_path(task.task_id, name)
            if not staging.ensure_dir_for(dest):
                logger.warning("缓存命中但暂存目录不可用 → 回退直接引用共享缓存（有被清理风险）")
                return None
            staging.reserve(dest)
            try:
                same = (os.path.isfile(dest)
                        and os.path.getsize(dest) == os.path.getsize(cached_pdf))
            except OSError:
                same = False
            if not same:               # 已有同尺寸副本就不再抄一次（幂等，省 I/O）
                tmp = dest + ".tmp"
                shutil.copy2(cached_pdf, tmp)
                os.replace(tmp, dest)  # 原子落地，避免半截文件被挂到任务上
            # S1-03：缓存命中抄成的任务自持副本同样记保留期侧车（与下载路径同口径）
            try:
                retention.write_sidecar(dest, getattr(task, "retention_hours", 0))
            except Exception:
                pass
            return dest
        except Exception as e:
            logger.warning(f"缓存命中但复制到暂存目录失败 → 回退直接引用共享缓存: {e}")
            if dest:
                try:
                    staging.unreserve(dest)
                except Exception:
                    pass
            return None

    def _get_cached_pdf(self, md5: str, image_orientation: str = "", engine: str = "") -> tuple[str | None, dict | None]:
        """查找指定 MD5 的缓存 PDF。返回 (pdf_path, metadata) 或 (None, None)。
        图片按方向后缀分开缓存（landscape/portrait）；docx 按转换引擎分开缓存（word/wps），
        避免引擎变更后仍命中旧引擎的错误 PDF。P0-2: 命中时校验文件头 %PDF。"""
        key = pdf_cache_key(md5, image_orientation, engine)
        pdf_path = os.path.join(self._cache_dir, f"{key}.pdf")
        if os.path.isfile(pdf_path):
            try:
                with open(pdf_path, "rb") as f:
                    header = f.read(5)
                if not header.startswith(b"%PDF"):
                    raise ValueError("损坏的 PDF 文件头")
            except (OSError, ValueError) as e:
                logger.warning(f"缓存 PDF 损坏，删除自愈: {pdf_path} ({e})")
                try:
                    os.remove(pdf_path)
                except OSError:
                    pass
                with _cache_index_guard_ctx(self):
                    index = self._load_cache_index()
                    if key in index:
                        del index[key]
                        self._save_cache_index(index)
                return None, None
            index = self._load_cache_index()
            meta = index.get(key, {})
            return pdf_path, meta
        return None, None

    def remove_cached_pdf(self, source_md5: str, image_orientation: str = "", engine: str = ""):
        """删除指定 MD5（可含方向/引擎后缀）的缓存 PDF 及其索引条目（用于放弃订单时清理）。"""
        if not source_md5:
            return
        key = pdf_cache_key(source_md5, image_orientation, engine)
        pdf_path = os.path.join(self._cache_dir, f"{key}.pdf")
        if os.path.isfile(pdf_path):
            try:
                os.remove(pdf_path)
            except OSError:
                pass
        with _cache_index_guard_ctx(self):
            index = self._load_cache_index()
            if key in index:
                del index[key]
                self._save_cache_index(index)
                self.status_message.emit(f"📦 已清理缓存: {key[:8]}...")

    def _save_pdf_to_cache(self, md5: str, pdf_path: str, original_name: str, source_ext: str,
                           page_count: int = 0, image_orientation: str = "", engine: str = ""):
        """将 PDF 文件存入缓存并更新索引（图片按方向后缀、docx 按转换引擎分开缓存）。"""
        key = pdf_cache_key(md5, image_orientation, engine)
        dest = os.path.join(self._cache_dir, f"{key}.pdf")
        # P0-2: 原子写（tmp + os.replace），避免 copy2 截断式写入损坏缓存
        if not os.path.exists(dest) or not os.path.samefile(pdf_path, dest):
            tmp = dest + ".tmp"
            shutil.copy2(pdf_path, tmp)
            os.replace(tmp, dest)
        with _cache_index_guard_ctx(self):
            index = self._load_cache_index()
            index[key] = {
                "original_name": original_name,
                "source_ext": source_ext,
                "page_count": page_count,
                "engine": engine,
                "created_at": datetime.now().strftime("%Y-%m-%d %H:%M:%S"),
            }
            self._save_cache_index(index)
        self.status_message.emit(f"📦 PDF 已缓存: {original_name} (MD5={md5[:8]}...)")
        self._schedule_cache_cleanup()

    def _purge_stale_engine_entries(self, index: dict) -> int:
        """清理「渲染与引擎无关的格式却带了 _eword/_ewps 引擎后缀」的历史脏条目（🔴-A7 的产物）。

        这些条目是写侧判定漂移时写下的：读侧只对 Word 格式加引擎后缀 ⇒ 永远查不到它们，
        纯占空间。与保留时长无关（命中即删），故不放在过期循环里。

        ⚠ 2026-11-25：`.doc` 也成了「按引擎隔离」的格式（见 `cache_engine_for`），
        它的 `_eword`/`_ewps` 条目是**正常**的，不能当脏数据删。
        """
        removed = 0
        for key, meta in list(index.items()):
            if not isinstance(meta, dict):
                continue
            src_ext = str(meta.get("source_ext", "")).lower()
            if (src_ext and src_ext not in _CACHE_ENGINE_ISOLATED_EXTS
                    and key.endswith(("_eword", "_ewps"))):
                pdf_path = os.path.join(self._cache_dir, f"{key}.pdf")
                try:
                    if os.path.isfile(pdf_path):
                        os.remove(pdf_path)
                except OSError:
                    pass
                del index[key]
                removed += 1
                logger.info(f"清理引擎后缀脏缓存（非 docx）: {key}")
        return removed

    def _cleanup_pdf_cache(self):
        """清理过期的缓存 PDF（超过保留小时数）+ 回收无索引孤儿文件。

        S1-03：TTL 统一由 `retention.effective_hours()` 夹在 1..168 h（0/超限都归一，
        "永不过期"的旧口径已废弃）；扫描时机也从"只在写新缓存后"扩展到 start() 启动扫描
        （DS-06 实测：旧实现重启后不跑，184 h 的条目仍在）。
        """
        # 整个“读索引 → 清文件 → 写索引”在共享目录锁内，避免与 xlsx/ppt upsert 交错丢条目。
        with _cache_index_guard_ctx(self):
            index = self._load_cache_index()
            stale_removed = self._purge_stale_engine_entries(index)
            # 用 getattr 取原始值再夹紧：验收存根（tests/audit_2026_12/verify_local_tool.py）
            # 直接借用本方法、只提供 _CACHE_RETENTION_HOURS，不实现 cache_retention_hours。
            hours = retention.effective_hours(
                getattr(self, "_CACHE_RETENTION_HOURS", retention.DEFAULT_RETENTION_HOURS))
            removed, index, freed = retention.sweep_pdf_cache(
                self._cache_dir, index, hours=hours)
            if removed > 0 or stale_removed > 0:
                self._save_cache_index(index)   # 过期条目与脏条目一次落盘
        if removed > 0:
            self.status_message.emit(f"📦 已清理 {removed} 个过期缓存 PDF（保留期 {hours}h）")
            logger.info("PDF 缓存保留期清理：%d 个文件 / %.1f MB（保留期 %dh）",
                        removed, freed / 1048576.0, hours)
        if stale_removed > 0:
            logger.info(f"清理引擎后缀脏缓存 {stale_removed} 条（非 docx 带 _eword/_ewps）")

    def cleanup_caches_on_startup(self) -> int:
        """启动时扫一遍 PDF 缓存（return 删除数）。异常不外抛，清理失败不挡启动。"""
        try:
            before = len(self._load_cache_index())
            self._cleanup_pdf_cache()
            return max(0, before - len(self._load_cache_index()))
        except Exception as e:  # noqa: BLE001
            logger.warning(f"启动清理 PDF 缓存失败: {e}")
            return 0

    _cache_cleanup_scheduled = False

    def _schedule_cache_cleanup(self):
        """延迟调度一次缓存清理（避免每次存文件都清理）。"""
        if self._cache_cleanup_scheduled:
            return
        self._cache_cleanup_scheduled = True
        def _do_cleanup():
            time.sleep(5)  # 等当前操作完成
            self._cleanup_pdf_cache()
            self._cache_cleanup_scheduled = False
        t = threading.Thread(target=_do_cleanup, daemon=True)
        t.start()

    # ── 页数分析 ──

    def set_default_task_options(self, options) -> None:
        """注入本机「默认任务参数」（页数分析解析 Office 生效版式用，与打印侧同源）。"""
        self.default_task_options = dict(options) if isinstance(options, dict) else {}

    def _spawn_analysis_thread(self, file_id: str, download_url: str, file_name: str,
                               source_md5: str = "", allow_cloud_com: bool = False,
                               md_engine: str = ""):
        """以受限并发启动一个页数分析线程（防滥用：防分析线程无界堆积拖垮本机）。
        用独立信号量排队，等待者不占线程栈；超出的请求排队而非直接丢弃。"""
        def _worker():
            self._analyze_semaphore.acquire()
            try:
                self._analyze_and_report_page_count(file_id, download_url, file_name, source_md5,
                                                   md_engine=md_engine,
                                                   allow_cloud_com=allow_cloud_com)
            finally:
                self._analyze_semaphore.release()

        t = threading.Thread(target=_worker, daemon=True)
        t.start()
        self._download_threads.append(t)  # 纳入 stop() 的 join 管理

    def _analyze_and_report_page_count(self, file_id: str, download_url: str, file_name: str,
                                       source_md5: str = "", allow_cloud_com: bool = False,
                                       md_engine: str = ""):
        """后台：查缓存（后端 MD5 → 免下载） → 下载 → MD5 查缓存 → 转换 PDF → 统计页数 → 回报后端。

        支持取消：cancel_page_analysis 事件置位 _analysis_abort[file_id]，下载/转换各阶段检查后中止且不回报。

        allow_cloud_com（2026-10-28）：分析用的引擎必须与**打印侧**同一口径 —— 只剩「上传者是不是
        管理员」一条（后端按 `files.openid` 判定并放在 analyze_page_count 载荷里）。管理员上传的
        文件打印时走 Word/WPS，分析若仍用 LibreOffice，回报的页数就可能与实际排出来的不符（页数是
        文件级事实，计费与页数展示直接采用）。缺字段（旧后端）一律 False ⇒ 仍强制 LO。"""
        ext = os.path.splitext(file_name)[1].lower()
        _md_ext = ext in _CACHE_MD_EXTS
        _ppt_ext = ext in _PPT_PDF_EXTS
        _xlsx_ext = ext in _XLSX_PDF_EXTS
        # 2026-12：空 ⇒ 跟随本机默认 task_options["md_engine"]；显式 auto 就是 auto
        _md_engine = resolve_task_md_engine(md_engine) if _md_ext else ""
        # `.doc` / `.docx` 的缓存 key 带引擎身份（`cache_engine_for`）。分析侧要**先下载**才能
        # 按内容推断引擎（`_infer_cache_engine`），所以：
        #   ① 下载前的"按云端 MD5 免下载"捷径对这两类一律不走（`.docx` 里写的内容决定引擎，
        #      光有 MD5/文件名判断不了）；
        #   ② 下载后若仍推断不出引擎（`_eng` 为空），算出来的键与打印侧必然不同 ⇒ 跳过既有
        #      缓存、按平台默认重转一次，绝不拿身份不明的旧产物页数去回报。
        _cache_engine = ""
        temp_dl: str = ""
        temp_pdf: str | None = None
        # 新一轮分析开始：清掉可能残留的取消标记（取消后同一 file_id 可能被重新发起）
        self._analysis_abort.pop(file_id, None)

        def _canceled() -> bool:
            return bool(self._analysis_abort.get(file_id))

        try:
            # 0. 后端已带 MD5 → 先查 PDF 缓存，命中则跳过下载（本地按云端 MD5 直接命中）
            #    `.doc` / `.docx` 除外：转换引擎取决于文档内容（作者程序），未下载无法确定 ⇒
            #    一律下载后判断（与 _download_file_inner 同一设计，避免命中错引擎的缓存）。
            if source_md5 and ext not in _CACHE_ENGINE_ISOLATED_EXTS:
                # 演示文稿/表格也不能按纯 MD5 预查：缓存 key 带引擎+版式签名，分析
                # 请求没有每任务版式，云端引擎还可能被锁 LibreOffice ⇒ 保守重下重转。
                if not _ppt_ext and not _xlsx_ext:
                    _pre_engine = cache_engine_for(ext, "", _md_engine) if _md_ext else ""
                    cached_pdf, cached_meta = self._get_cached_pdf(source_md5, "", _pre_engine)
                    if cached_pdf and cached_meta:
                        from pdf_printer import get_pdf_info
                        info = get_pdf_info(cached_pdf)
                        page_count = info.get("page_count", 0)
                        if page_count > 0 and not _canceled():
                            self.status_message.emit(
                                f"📦 缓存命中(云端MD5): {file_name} → {page_count} 页，跳过下载")
                            if _md_ext:
                                self._upload_md_previews(file_id, file_name, cached_pdf, _md_engine)
                            self._report_page_count(file_id, file_name, page_count,
                                                    info.get("orientation", ""),
                                                    md_engine=_md_engine)
                            return

            # 1. 下载文件到临时路径（每块检查取消标记）
            self.status_message.emit(f"☁ 页数分析: 下载 {file_name} ...")
            temp_dl = os.path.join(tempfile.gettempdir(), f"hn_analyze_{file_id}{ext}")
            resp = http_requests.get(download_url, timeout=120, stream=True)
            resp.raise_for_status()
            with open(temp_dl, "wb") as wf:
                for chunk in resp.iter_content(chunk_size=65536):
                    if _canceled():
                        self.status_message.emit(f"⛔ 页数分析已取消(下载中止): {file_name}")
                        return
                    wf.write(chunk)

            # 2. 计算源文件 MD5（后端未带 MD5 时的兜底），查缓存
            if not source_md5:
                source_md5 = self._compute_md5_file(temp_dl)
            # `.doc` / `.docx` 的缓存按引擎隔离（与 GUI 侧同一口径 cache_engine_for）：
            # 此处从文件内容推断引擎（作者程序 → word/wps），与打印侧算出的键对齐。
            # 推断不出（`_eng` 为空）而分析侧被放行 COM 时：跳过既有缓存重转，避免拿到
            # 身份不明的产物（例如 WPS 生成的 .doc 命中 Word 转出来的、页码丢字的 PDF）。
            if _md_ext:
                # Markdown 的缓存 key 只取决于请求里的 md_engine（不需要推断内容）
                _cache_engine = cache_engine_for(temp_dl, "", _md_engine)
            else:
                _cache_engine = self._infer_cache_engine(temp_dl, ext)
            if _ppt_ext or _xlsx_ext:
                # 演示文稿/表格的缓存 key 带引擎+版式签名（ppt_printer/xlsx_printer
                # cache_key）；分析请求没有任务版式，跳过通用缓存（绝不再按纯 MD5
                # 命中），按转换链重新数页。
                cached_pdf, cached_meta = "", {}
            elif bool(allow_cloud_com) and ext in _CACHE_ENGINE_ISOLATED_EXTS and not _cache_engine:
                self.status_message.emit(
                    f"  → 上传者=管理员：推断不出缓存引擎身份，跳过既有缓存，重新转换 {file_name}")
                cached_pdf, cached_meta = "", {}
            else:
                cached_pdf, cached_meta = self._get_cached_pdf(source_md5, "", _cache_engine)

            if cached_pdf and cached_meta:
                # 缓存命中：直接统计页数
                self.status_message.emit(f"📦 缓存命中: {file_name} → {cached_meta.get('page_count', '?')} 页")
                from pdf_printer import get_pdf_info
                info = get_pdf_info(cached_pdf)
                page_count = info.get("page_count", 0)
                orientation = info.get("orientation", "")
                if page_count > 0 and not _canceled():
                    if _md_ext:
                        self._upload_md_previews(file_id, file_name, cached_pdf, _md_engine)
                    self._report_page_count(file_id, file_name, page_count, orientation,
                                            md_engine=_md_engine)
                    return

            # 3. 确定是否需要转换（**云端来源 ⇒ Office 默认强制 LibreOffice，S1-04**；
            #    唯一例外是管理员上传的文件，与打印侧同一口径，见 allow_cloud_com）
            # 表格（2026-11-15 移动端支持 Excel）：与 Word 走同一条转换链 —— 打印侧
            # cloud_client/gui 也是 converter.convert(from_cloud=…, allow_cloud_com=…)，
            # 分析用哪个引擎、打印就用哪个（Excel COM 与 LibreOffice 的分页可能不同，
            # 页数是计费输入，两边必须同源）。
            if ext in (".doc", ".docx", ".wps", ".rtf", ".xls", ".xlsx", ".et",
                       ".ppt", ".pptx", ".dps"):
                if _canceled():
                    return
                self.status_message.emit(f"☁ 页数分析: 转换 {file_name} → PDF ...")
                try:
                    from converter import get_converter
                    from printer_config import resolve_office_layout_options
                    converter = get_converter()
                    # 版式必须与打印兜底转换走同一份解析（默认任务参数 → 引擎口径）。
                    # 否则管理员上传的表格/演示文稿会在这里按引擎默认版式数页，
                    # 打印却按用户配置的整簿/讲义版式出纸，页数计费与实际出纸不一致。
                    _layout_kwargs = {}
                    try:
                        _xo, _po = resolve_office_layout_options(
                            ext, getattr(self, "default_task_options", {}) or {}, {}, {})
                        if _xo:
                            _layout_kwargs["print_options"] = _xo
                        elif _po:
                            _layout_kwargs["ppt_options"] = _po
                    except Exception as _le:  # noqa: BLE001 —— 版式解析失败不阻断转换
                        logger.warning("页数分析解析版式失败（按默认版式）: %s", _le)
                    if _layout_kwargs:
                        converter = _LayoutAwareConverter(converter, _layout_kwargs)
                    # 顾客上传的内容不可信：不给 Word/WPS COM 机会执行宏；
                    # 管理员上传（后端 uploader_is_admin）才放行 COM，仍带宏/弹窗/外链硬化。
                    temp_pdf = converter.convert(temp_dl, from_cloud=True, allow_cloud_com=bool(allow_cloud_com))
                except Exception:
                    # COM/LibreOffice 都不可用时的最后兜底（同样是 LibreOffice，无宏执行）
                    temp_pdf = self._convert_via_libreoffice(temp_dl)
                if temp_pdf and os.path.isfile(temp_pdf):
                    from pdf_printer import get_pdf_info
                    info = get_pdf_info(temp_pdf)
                    page_count = info.get("page_count", 0)
                    # ⚠ **Office 文档一律不写打印缓存**（.doc 也不行 —— 2026-10-28 修的真实缺陷）：
                    #   本路径恒用 LibreOffice（S1-04：云端触发、不给宏执行机会），而打印侧可能
                    #   按 `allow_cloud_com` 走 Word/WPS。`.docx` 有引擎后缀能隔离，`.doc` 的
                    #   `cache_engine_for()` 恒返回 "" ⇒ 打印侧算出的 key 与这份 LO 产物**完全相同**
                    #   ⇒ 命中复用 ⇒ 管理员例外对 `.doc` 结构性失效（现场 HN20261028-0002：
                    #   「管理员上传」放行了 COM，却永远打出 LO 版式）。
                    #   代价：`.doc` 云端单会多转换一次（分析一次、打印一次），换来引擎身份不再
                    #   被静默调包。
                    if page_count > 0 and not _canceled():
                        self._report_page_count(file_id, file_name, page_count, info.get("orientation", ""))
                    elif _canceled():
                        self.status_message.emit(f"⛔ 页数分析已取消: {file_name}")
                    else:
                        self.status_message.emit(f"☁ 页数分析失败: 转换后无法读取 {file_name} 页数")
                else:
                    self.status_message.emit(f"☁ 页数分析失败: 无法转换 {file_name}")
            elif _md_ext:
                # Markdown（2026-12）：按该文件选定的引擎真实转换 → 页数 + 首屏预览一起回传。
                if _canceled():
                    return
                self.status_message.emit(
                    f"☁ 页数分析: 转换 {file_name}（引擎 {_md_engine or 'auto'}）→ PDF ...")
                try:
                    from converter import get_converter
                    temp_pdf = get_converter().convert(
                        temp_dl, from_cloud=True, allow_cloud_com=bool(allow_cloud_com),
                        md_engine=_md_engine or "auto")
                except Exception as e:  # noqa: BLE001
                    self.status_message.emit(f"☁ 页数分析失败: 无法转换 {file_name} ({e})")
                    temp_pdf = None
                if temp_pdf and os.path.isfile(temp_pdf):
                    from pdf_printer import get_pdf_info
                    info = get_pdf_info(temp_pdf)
                    page_count = info.get("page_count", 0)
                    if page_count > 0 and not _canceled():
                        # 写入引擎隔离的本地 pdf_cache：随后打印直接命中，不重复转换
                        if source_md5:
                            try:
                                self._save_pdf_to_cache(
                                    source_md5, temp_pdf, file_name, ext,
                                    page_count=page_count, engine=_cache_engine)
                            except Exception as e:  # noqa: BLE001
                                logger.info(f"Markdown 缓存写入失败 {file_name}: {e}")
                        # 顺手回传前 12 页 p 档渲染图（带 engine，下单前即可看排版效果）
                        self._upload_md_previews(file_id, file_name, temp_pdf, _md_engine)
                        self._report_page_count(
                            file_id, file_name, page_count, info.get("orientation", ""),
                            md_engine=_md_engine)
                    elif _canceled():
                        self.status_message.emit(f"⛔ 页数分析已取消: {file_name}")
                    else:
                        self.status_message.emit(f"☁ 页数分析失败: 转换后无法读取 {file_name} 页数")
                else:
                    self.status_message.emit(f"☁ 页数分析失败: 无法转换 {file_name}")
            elif ext == ".pdf":
                from pdf_printer import get_pdf_info
                info = get_pdf_info(temp_dl)
                page_count = info.get("page_count", 0)
                if page_count > 0 and not _canceled():
                    self._report_page_count(file_id, file_name, page_count, info.get("orientation", ""))
                else:
                    self.status_message.emit(f"☁ 页数分析失败: 无法读取 {file_name} 页数")
            else:
                if not _canceled():
                    self._report_page_count(file_id, file_name, 1, "")

        except Exception as e:
            if _canceled():
                self.status_message.emit(f"⛔ 页数分析已取消: {file_name}")
            else:
                self.status_message.emit(f"☁ 页数分析失败 ({file_name}): {e}")
                logger.warning(f"页数分析失败 ({file_name}): {e}")

        finally:
            for p in (temp_dl, temp_pdf):
                if p and os.path.isfile(p):
                    try:
                        os.remove(p)
                    except OSError:
                        pass
            self._analysis_abort.pop(file_id, None)   # 分析结束清除取消标记

    @staticmethod
    def _convert_via_libreoffice(input_path: str) -> str | None:
        """通过 LibreOffice 子进程将文档转为 PDF（线程安全，不依赖 COM/Qt）。
        返回输出 PDF 路径，失败返回 None。

        2026-12 审计 M-4 加固：兜底路径以前绕过外部引用净化、也没有独立 LO profile
        （与用户已打开的 LibreOffice 抢配置锁）。现在先走 `_prepare_office_src`，
        每次用临时 UserInstallation，输出仍落在 input_path 同目录（调用方按原约定清理）。
        """
        import shutil
        import subprocess
        work = ""
        clean_src = input_path
        clean_tmp = ""
        try:
            try:
                from converter import _prepare_office_src, _find_libreoffice
                clean_src, clean_tmp = _prepare_office_src(input_path)
                exe = _find_libreoffice() or "soffice"
            except Exception:
                exe = "soffice"
            work = tempfile.mkdtemp(prefix="hn_lo_fallback_")
            profile = os.path.join(work, "profile")
            os.makedirs(profile, exist_ok=True)
            env = dict(os.environ)
            env["HOME"] = work
            result = subprocess.run(
                [exe, "--headless", "--norestore", "--nologo", "--nodefault",
                 "--nolockcheck", "--nofirststartwizard",
                 "-env:UserInstallation=file://" + profile.replace("\\", "/"),
                 "--convert-to", "pdf", "--outdir", work, clean_src],
                capture_output=True, text=True, timeout=60, env=env,
            )
            if result.returncode != 0:
                logger.warning(f"LibreOffice 转换失败 (rc={result.returncode})")
                return None
            base = os.path.splitext(os.path.basename(clean_src))[0]
            generated = os.path.join(work, base + ".pdf")
            if not os.path.isfile(generated):
                logger.warning(f"LibreOffice 未生成预期 PDF: {generated}")
                return None
            outdir = os.path.dirname(input_path)
            pdf_path = os.path.join(outdir, os.path.splitext(os.path.basename(input_path))[0] + ".pdf")
            if os.path.exists(pdf_path):
                try:
                    os.remove(pdf_path)
                except OSError:
                    pass
            shutil.move(generated, pdf_path)
            return pdf_path
        except FileNotFoundError:
            logger.warning("LibreOffice (soffice) 未安装")
            return None
        except subprocess.TimeoutExpired:
            logger.warning("LibreOffice 转换超时")
            return None
        except Exception as e:
            logger.warning(f"LibreOffice 转换异常: {e}")
            return None
        finally:
            if clean_tmp and os.path.isfile(clean_tmp):
                try:
                    os.remove(clean_tmp)
                except OSError:
                    pass
            if work:
                shutil.rmtree(work, ignore_errors=True)

    # ── 首页缩略图回传（2026-11-19 阶段二）──────────────────────────────
    # 服务端渲 .doc/.xls 必须串行起 soffice（线上 2GB 内存只许一个），而本地本来就要把
    # 同一份文件转成 PDF 打印；txt/csv/md 更是只有本地能渲（服务端没有「文本首页」）。
    # 缩略图是锦上添花：出任何问题只记一行日志，绝不影响下载/打印主流程。

    def _spawn_thumb_upload(self, task: CloudTask, local_path: str, original_name: str):
        """后台回传首页缩略图（不占用下载/打印线程）。"""
        if os.environ.get("HN_CLOUD_THUMB", "1").strip().lower() in ("0", "false", "no", "off"):
            return
        if not getattr(task, "file_id", "") or not local_path or not os.path.isfile(local_path):
            return
        t = threading.Thread(target=self._upload_thumb,
                             args=(task, local_path, original_name),
                             name=f"thumb-{task.task_id}", daemon=True)
        t.start()
        self._download_threads.append(t)     # 纳入 stop() 的 join 管理

    def _upload_thumb(self, task: CloudTask, local_path: str, original_name: str):
        """生成并 POST 缩略图。服务端按真实字节判格式，这里只保证「能出图就传」。"""
        import base64

        try:
            from cloud_thumb import OFFICE_EXTS, make_pages
        except Exception as e:  # noqa: BLE001  模块缺失（旧安装包）就当没这功能
            logger.info(f"缩略图模块不可用，跳过 #{task.task_id}: {e}")
            return
        ext = os.path.splitext(original_name or local_path)[1].lower()
        pdf_path = ""
        _md_eff = resolve_task_md_engine(getattr(task, "md_engine", ""))
        _md_eng = _md_eff if _md_eff in ("wkhtmltopdf", "browser", "pandoc") else ""
        if ((ext in OFFICE_EXTS or ext in _CACHE_MD_EXTS)
                and getattr(task, "source_md5", "")
                and ext not in _PPT_PDF_EXTS and ext not in _XLSX_PDF_EXTS):
            # 借打印/页数分析留下的转换缓存（zip 里只有 PDF 才能光栅化）；
            # 缓存里没有就交给服务端自己渲 —— 绝不在这里起 Word/WPS/LibreOffice 抢实例池。
            try:
                _thumb_cache_engine = (
                    cache_engine_for(ext, "", _md_eff) if ext in _CACHE_MD_EXTS else "")
                pdf_path, _meta = self._get_cached_pdf(
                    task.source_md5, task.image_orientation, _thumb_cache_engine)
            except Exception:  # noqa: BLE001
                pdf_path = ""
        # 下载时只传 p 档（640）首页：这时手里只有源文件/转换缓存，还不是「打印稿」；
        # 打印收尾的 upload_thumb_pages 会用实际打印的 PDF 覆盖成 z 档（1024）多页。
        # edge 必须显式给 640 —— 全局 THUMB_EDGE 已是 1024，不传就会把 1024 的图
        # 塞进 p 档缓存，档位名与像素对不上。
        pages = make_pages(local_path, original_name, pdf_path=pdf_path,
                           max_pages=1, edge=640)
        if not pages:
            logger.info(f"缩略图生成不了，跳过 #{task.task_id} {original_name}")
            return
        _pno, data, fmt = pages[0]
        url = (self.api_url or "").rstrip("/") + "/api/local/file_thumb"
        try:
            headers = dict(self._auth_headers())
            headers["Content-Type"] = "application/json"
            _body = {
                "file_id": task.file_id,
                "page": 1,
                "size": "p",
                "fmt": fmt,
                "data": base64.b64encode(data).decode("ascii"),
            }
            if _md_eng:
                _body["engine"] = _md_eng
            resp = http_requests.post(url, headers=headers, timeout=20, json=_body)
            ok = False
            try:
                ok = resp.status_code == 200 and bool((resp.json() or {}).get("success"))
            except Exception:  # noqa: BLE001  非 JSON 响应（网关错误页）
                ok = False
            if ok:
                logger.info(f"缩略图已回传 #{task.task_id}: {fmt} {len(data)} B")
            else:
                logger.info(f"缩略图回传未成功 #{task.task_id}: HTTP {resp.status_code}")
        except Exception as e:  # noqa: BLE001  网络问题不影响主流程
            logger.info(f"缩略图回传失败 #{task.task_id}: {e}")

    def upload_thumb_pages(self, file_id: str, pages, label: str = "",
                           size: str = "z", engine: str = "") -> int:
        """把「实际打印用的 PDF」渲出来的多页缩略图上传到服务端（默认 z 档 = 1024）。

        为什么不在下载时传：那时还没有本地转好的 PDF，Office 只能让服务端 LibreOffice
        重渲，字体会跟真正打出来的一致不了（2026-11-21 用户现场反馈）。打印收尾时
        `cached_pdf` 就在手边，从它出图才是纸面的样子。返回成功页数。

        2026-12：Markdown 传 `engine=<md_engine>`，服务端据此写入按引擎隔离的预览缓存；
        页数分析阶段传 `size="p"` 预渲染前 12 页，下单前就能看到排版效果。
        """
        import base64

        if os.environ.get("HN_CLOUD_THUMB", "1").strip().lower() in ("0", "false", "no", "off"):
            return 0
        pages = list(pages or [])
        if not file_id or not pages:
            return 0
        url = (self.api_url or "").rstrip("/") + "/api/local/file_thumb"
        _size = str(size or "z").strip().lower()
        if _size not in ("t", "p", "z"):
            _size = "z"
        _engine = str(engine or "").strip().lower()
        if _engine not in ("wkhtmltopdf", "browser", "pandoc"):
            _engine = ""
        ok = 0
        for page_no, data, fmt in pages:
            try:
                headers = dict(self._auth_headers())
                headers["Content-Type"] = "application/json"
                _body = {
                    "file_id": file_id,
                    "page": int(page_no),
                    "size": _size,
                    "fmt": fmt,
                    "data": base64.b64encode(data).decode("ascii"),
                }
                if _engine:
                    _body["engine"] = _engine
                resp = http_requests.post(url, headers=headers, timeout=30, json=_body)
                good = False
                try:
                    good = resp.status_code == 200 and bool((resp.json() or {}).get("success"))
                except Exception:  # noqa: BLE001  非 JSON 响应（网关错误页）
                    good = False
                if good:
                    ok += 1
                else:
                    logger.info(f"缩略图回传未成功 {label} p{page_no}: HTTP {resp.status_code}")
            except Exception as e:  # noqa: BLE001  网络问题不影响主流程
                logger.info(f"缩略图回传失败 {label} p{page_no}: {e}")
        if ok:
            logger.info(f"缩略图已回传 {label}: {ok}/{len(pages)} 页")
        return ok

    def _upload_md_previews(self, file_id: str, file_name: str, pdf_path: str,
                            md_engine: str = "") -> int:
        """Markdown 预览预渲染：从真实转换的 PDF 出前 12 页 p 档图回传（带 engine）。"""
        try:
            from cloud_thumb import make_pages
            pages = make_pages(pdf_path, file_name, pdf_path=pdf_path,
                               max_pages=12, edge=640)
            if not pages:
                return 0
            return self.upload_thumb_pages(file_id, pages, label=file_name,
                                           size="p", engine=md_engine)
        except Exception as e:  # noqa: BLE001  预览只是锦上添花
            logger.info(f"Markdown 预览回传失败 {file_name}: {e}")
            return 0

    def upload_order_thumb_pages(self, order_number: str, name: str, pages,
                                 label: str = "") -> int:
        """把**本地单**文件的缩略图回传到服务端，让移动端详情卡也能看到（2026-11-23）。

        与 `upload_thumb_pages` 的区别只有键：云端单按 `file_id`，本地单按
        (订单号, 文件名) —— 本地单的 order_files.file_id 永远是空的，而 order_files.id
        每次上报都会重插，只有文件名是稳定的。返回成功页数。
        """
        import base64

        if os.environ.get("HN_CLOUD_THUMB", "1").strip().lower() in ("0", "false", "no", "off"):
            return 0
        pages = list(pages or [])
        num = str(order_number or "").strip()
        if not num or not name or not pages:
            return 0
        url = (self.api_url or "").rstrip("/") + "/api/local/order_thumb"
        ok = 0
        for page_no, data, fmt in pages:
            payload = {
                "order_number": num,
                "name": str(name),
                "page": int(page_no),
                "fmt": fmt,
                "data": base64.b64encode(data).decode("ascii"),
            }
            # 首页若遇到 404「订单不存在」，多半是 /api/local_orders 仍在并发上报中：
            # 在后台缩略图线程里短暂退避重试 2 次（1.5s → 3s），避免竞态丢图。
            delays = (1.5, 3.0) if int(page_no) == 1 else ()
            attempt = 0
            while True:
                try:
                    headers = dict(self._auth_headers())
                    headers["Content-Type"] = "application/json"
                    resp = http_requests.post(url, headers=headers, timeout=30, json=payload)
                    good = False
                    try:
                        good = resp.status_code == 200 and bool((resp.json() or {}).get("success"))
                    except Exception:  # noqa: BLE001  非 JSON 响应（网关错误页）
                        good = False
                    if good:
                        ok += 1
                        break
                    if resp.status_code == 404 and attempt < len(delays):
                        time.sleep(delays[attempt])
                        attempt += 1
                        continue
                    logger.info(f"本地单缩略图回传未成功 {label} p{page_no}: HTTP {resp.status_code}")
                    break
                except Exception as e:  # noqa: BLE001  网络问题不影响主流程
                    logger.info(f"本地单缩略图回传失败 {label} p{page_no}: {e}")
                    break
        if ok:
            logger.info(f"本地单缩略图已回传 {label}: {ok}/{len(pages)} 页")
        return ok

    def _report_page_count(self, file_id: str, file_name: str, page_count: int, orientation: str,
                           md_engine: str = ""):
        """回报页数分析结果到后端（Markdown 附带 md_engine，供按引擎记录页数）。"""
        self.status_message.emit(f"☁ ✓ 页数分析完成: {file_name} → {page_count} 页 ({orientation})")
        if self._sio and self._connected:
            payload = {
                "file_id": file_id,
                "page_count": page_count,
                "orientation": orientation,
                "success": True,
            }
            if md_engine:
                payload["md_engine"] = md_engine
            self._sio.emit("page_count_result", payload)
            self.status_message.emit(f"☁ 已回报页数: {file_name} = {page_count} 页")
