# -*- coding: utf-8 -*-
"""日志系统路由（2026-12-22 B1 自 app.py 迁出，纯搬运）。

原 app.py「日志系统」段（LOG_DIR / 两个 logger / journald 回落 / 5 条路由）。
URL、methods、endpoint、响应结构、鉴权与限流语义与原实现一致。

依赖注入约定（register_logs_blueprint）：
  * 会被测试 monkeypatch 的 app 模块属性（subprocess、shutil、_collect_request_id）
    通过 _APP.<name> 动态读取，保持测试替身生效；
  * 其余跨模块依赖（_SECURITY / _rate_limit / printer_clients 等）同样经 _APP.<name> 动态读取
    （B7 收口：core/security.py 热改配置是整字典替换 _APP._SECURITY，静态快照会读不到新值）。
"""
from __future__ import annotations

import logging
import os
import time
from datetime import datetime

from flask import jsonify, request

_APP = None  # app.py 模块对象（register 时注入）


# ==================== 日志系统 ====================

_BACKEND_ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
LOG_DIR = os.path.join(_BACKEND_ROOT, "logs")
os.makedirs(LOG_DIR, exist_ok=True)

_server_log = logging.getLogger("printer_server")
_server_log.setLevel(logging.WARNING)
if not _server_log.handlers:
    _sh = logging.FileHandler(os.path.join(LOG_DIR, "server.log"), encoding="utf-8")
    _sh.setLevel(logging.WARNING)
    _sh.setFormatter(logging.Formatter("%(asctime)s [%(levelname)s] %(message)s", datefmt="%Y-%m-%d %H:%M:%S"))
    _server_log.addHandler(_sh)

_frontend_log = logging.getLogger("printer_frontend")
_frontend_log.setLevel(logging.WARNING)
if not _frontend_log.handlers:
    _fh = logging.FileHandler(os.path.join(LOG_DIR, "frontend.log"), encoding="utf-8")
    _fh.setLevel(logging.WARNING)
    _fh.setFormatter(logging.Formatter("%(asctime)s [%(levelname)s] %(message)s", datefmt="%Y-%m-%d %H:%M:%S"))
    _frontend_log.addHandler(_fh)


_FRONTEND_LOG_PATH = os.path.join(LOG_DIR, "frontend.log")
# 单次「拉取后端日志」最多回 200KB（journald 里可能夹着超长行，别把内存和响应撑爆）
_LOG_FETCH_MAX_BYTES = 200 * 1024
# 读 journal 用的 unit 名（与 printer-backend.service 的 unit 一致）
_JOURNAL_UNIT = os.environ.get("HN_JOURNAL_UNIT", "printer-backend")


def _journalctl_exe() -> str:
    """journalctl 的可执行路径。

    ⚠ 服务单元的 `Environment=PATH=/home/printer-backend/venv/bin` 把系统 PATH 覆盖了，
    所以**不能**只写 "journalctl" —— subprocess 会 FileNotFoundError（2026-11-02 现场：
    端点回 0 字节，检查发现是 PATH 里没有 /usr/bin）。这里显式解析并兜底绝对路径。
    """
    p = _APP.shutil.which("journalctl")
    if p:
        return p
    for cand in ("/usr/bin/journalctl", "/bin/journalctl", "/usr/sbin/journalctl"):
        if os.path.exists(cand):
            return cand
    return ""


def _journalctl_tail(lines: int) -> str:
    """取 systemd journal 里本服务的最近 N 行 —— **后端日志的真相源**。

    为什么需要兜底：`LOG_DIR/server.log` 只由 `printer_server` logger 写，而全仓没有任何
    一处往这个 logger 打日志（2026-11-02 现场核查：该文件从 2026-08-03 起一直是 0 字节）；
    gunicorn 的 access / error 日志走 stdout / stderr → journald。所以「拉取前后端日志」
    只读文件时永远显示 0 字节，看上去像拉取失败。这里回落到 journalctl，并做 token 脱敏
    （access_log_format 已去掉 query，但 journal 里别处仍可能带密钥）。
    """
    exe = _journalctl_exe()
    if not exe:
        return ""
    try:
        proc = _APP.subprocess.run(
            [exe, "-u", _JOURNAL_UNIT, "-n", str(max(1, int(lines))),
             "--no-pager", "--output=short-iso"],
            capture_output=True, text=True, timeout=12,
        )
    except Exception:
        return ""
    if proc.returncode != 0:
        return ""
    return _APP._scrub_secret(proc.stdout or "")


_FRONTEND_LOG_MAX_BYTES = 50 * 1024 * 1024  # 超过 50MB 轮转（P1-6）


def _write_frontend_log(level, message):
    """写前端日志（手动追加 + 超 50MB 轮转）。
    logging.FileHandler 在 Windows 上持有文件句柄，写期间无法重命名，故手动管理。"""
    if os.path.exists(_FRONTEND_LOG_PATH) and os.path.getsize(_FRONTEND_LOG_PATH) > _FRONTEND_LOG_MAX_BYTES:
        try:
            if os.path.exists(_FRONTEND_LOG_PATH + ".1"):
                os.remove(_FRONTEND_LOG_PATH + ".1")
            os.rename(_FRONTEND_LOG_PATH, _FRONTEND_LOG_PATH + ".1")
            print(f"[LOG] frontend.log 超过 {_FRONTEND_LOG_MAX_BYTES // (1024 * 1024)}MB，已轮转为 .1")
        except OSError as e:
            print(f"[LOG] 前端日志轮转失败: {e}")
    try:
        with open(_FRONTEND_LOG_PATH, "a", encoding="utf-8") as f:
            f.write(f"{datetime.now().strftime('%Y-%m-%d %H:%M:%S')} [{level.upper()}] {message}\n")
    except OSError as e:
        print(f"[LOG] 写前端日志失败: {e}")


def log_report():
    """前端上报错误/警告日志。
    P1-6.2：新增鉴权（打印机 token 或登录态 Bearer）、每 IP 每分钟 30 条限速、
    message 长度限制 4KB（超长截断）、frontend.log 超 50MB 自动轮转。"""
    # 鉴权：打印机 token（X-Printer-Token / ?token=）或登录态（Bearer token）二选一
    authorized = False
    if _APP._authenticate_printer(_APP._get_printer_token()):
        authorized = True
    else:
        auth = request.headers.get("Authorization", "")
        if auth.startswith("Bearer "):
            try:
                _APP._load_login_token(auth[7:])
                authorized = True
            except Exception:
                authorized = False
    if not authorized:
        return jsonify({"success": False, "message": "未授权"}), 403

    # 限速（P1-6 / 防滥用）：每 IP 每分钟日志上报条数上限（管理员可调，单 worker 内存计数）
    ip = request.remote_addr or "unknown"
    if not _APP._rate_limit(f"log_report:{ip}", _APP._SECURITY["log_report_rate_limit"], 60):
        return jsonify({"success": False, "message": "请求过于频繁"}), 429

    data = request.get_json(silent=True) or {}
    level = data.get("level", "warning")
    message = data.get("message", "")
    if not message:
        return jsonify({"success": False, "message": "缺少日志内容"}), 400
    if len(message) > 4096:
        message = message[:4096]  # 截断而非拒绝，防止日志文件被撑爆
    # S0-06：设备端上报的日志常带完整 URL（含 ?token=），落盘前脱敏
    message = _APP._scrub_secret(message)
    if level in ("error", "critical"):
        _write_frontend_log("error", message)
    else:
        _write_frontend_log("warning", message)
    return jsonify({"success": True})


def log_fetch():
    """本地打印工具拉取后端/前端日志（需 token 认证）。
    P2-14：支持 ?tail=N 只返回末尾 N 行（默认 500，0 = 不返回内容，仅取大小）。"""
    token = _APP._get_printer_token()
    if not _APP._authenticate_printer(token):
        return jsonify({"success": False, "message": "token 无效"}), 403
    log_type = request.args.get("type", "server")
    if log_type not in ("server", "frontend"):
        return jsonify({"success": False, "message": "type 只能为 server 或 frontend"}), 400
    try:
        tail = int(request.args.get("tail", "500"))
    except (ValueError, TypeError):
        tail = 500
    tail = max(0, tail)
    log_path = os.path.join(LOG_DIR, f"{log_type}.log")
    content = ""
    source = "file"
    if tail and os.path.exists(log_path):
        with open(log_path, "r", encoding="utf-8", errors="replace") as f:
            lines = f.readlines()
        content = "".join(lines[-tail:])
    # server.log 常年为空（没人往 printer_server logger 写）⇒ 回落 journald，
    # 否则这个按钮永远只报「0 字节」，看着像网络问题。
    if tail and log_type == "server" and not content.strip():
        content = _journalctl_tail(tail)
        source = "journald" if content.strip() else "file"
    if len(content.encode("utf-8")) > _LOG_FETCH_MAX_BYTES:
        content = content.encode("utf-8")[-_LOG_FETCH_MAX_BYTES:].decode("utf-8", "ignore")
    return jsonify({"success": True, "size": len(content.encode("utf-8")),
                    "content": content, "source": source})


def log_collect_all():
    """收集所有在线打印设备的日志（本地打印工具「日志管理」页发起，需打印机 token）。

    向所有在线客户端 SocketIO 推送 request_log（附本次 request_id），等待各设备
    回报本机日志尾部（logs/YYYY-MM-DD.log 末尾 64KB，按天分文件见客户端 daily_log）；超时未回报的设备标记 error。
    注意：这里只能拿「尾部一小段」—— 15MB 级的整份日志要走 /api/log/browse 按文件分片拉，
    否则单帧 JSON 超 256KB 会被 engineio 以 'packet is too large' 拆连接。
    body: {"timeout": 秒（2-20，默认 8）}
    response: {"success": true, "logs": [{client_id, device_name, online, content | error}]}
    """
    token = _APP._get_printer_token()
    if not _APP._authenticate_printer(token):
        return jsonify({"success": False, "message": "token 无效"}), 403
    data = _APP._json_dict() or {}
    try:
        timeout = max(2, min(20, int(data.get("timeout", 8) or 8)))
    except (ValueError, TypeError):
        timeout = 8
    # S1-07：单次收集最长等 3 秒（原实现最多占线程 20 秒）
    timeout = min(float(timeout), _APP.COLLECT_MAX_WAIT)

    active = _APP.get_active_clients()
    if not active:
        return jsonify({"success": True, "logs": []})

    # S1-07：全局只允许一次收集在飞；第二次立即 503（快速失败，不排队）
    if not _APP._collect_sem.acquire(blocking=False):
        return jsonify({"success": False,
                        "message": "上一次日志收集尚未结束，请稍后重试"}), 503
    try:
        with _APP._collect_cond:
            _APP._collect_request_id += 1
            request_id = _APP._collect_request_id
            _APP._collect_logs.clear()

        # 向所有在线打印机客户端下发收集指令
        for cid in active:
            with _APP.printer_clients_lock:
                info = _APP.printer_clients.get(cid)
                sid = info["sid"] if info else None
            if sid:
                try:
                    _APP.socketio.emit("request_log",
                                  {"request_id": request_id,
                                   "max_bytes": _APP._COLLECT_LOG_MAX_BYTES,
                                   "json_max_bytes": _APP._LOG_JSON_MAX_BYTES}, to=sid)
                except Exception as e:
                    print(f"  [LOG] 下发 request_log 到 {cid} 失败: {e}")

        # 等待各设备回报：Condition 唤醒（不再 sleep 轮询），最多 timeout 秒
        deadline = time.time() + timeout
        with _APP._collect_cond:
            while len(_APP._collect_logs) < len(active):
                remain = deadline - time.time()
                if remain <= 0:
                    break
                _APP._collect_cond.wait(remain)
            collected = dict(_APP._collect_logs)
    finally:
        _APP._collect_sem.release()

    devices = _APP.load_devices()
    logs = []
    for cid in active:
        entry = devices.get(cid) or {}
        item = {
            "client_id": cid,
            "device_name": entry.get("device_name", "") or cid,
            "online": True,
        }
        content = collected.get(cid)
        if content is None:
            item["error"] = "超时未回报"
        else:
            item["content"] = content
        logs.append(item)
    collected_count = sum(1 for l in logs if "content" in l)
    print(f"[LOG] 在线设备日志收集完成: {collected_count}/{len(logs)} 台回报（timeout={timeout}s）")
    return jsonify({"success": True, "logs": logs, "collected": collected_count})


def log_devices():
    """列出设备（日志管理页的设备下拉）：注册表全量 + 在线标记 + 协议版本。

    为什么要注册表全量而不只在线：现场机器常常刚被叫去「拉日志」时正好断在重连里，
    下拉里看得见它（灰着、标离线）比它凭空消失更好排查。
    """
    token = _APP._get_printer_token()
    if not _APP._authenticate_printer(token):
        return jsonify({"success": False, "message": "token 无效"}), 403
    active = set(_APP.get_active_clients())
    devices = _APP.load_devices()
    out = []
    for cid, entry in devices.items():
        entry = entry or {}
        try:
            proto = int(entry.get("log_proto") or 0)
        except (TypeError, ValueError):
            proto = 0
        out.append({
            "client_id": cid,
            "device_name": entry.get("device_name", "") or cid,
            "online": cid in active,
            "log_proto": proto,
            "last_seen": entry.get("last_seen", ""),
        })
    known = set(devices)
    for cid in active - known:          # 在线但还没进注册表（极端情况）也别漏掉
        out.append({"client_id": cid, "device_name": cid, "online": True,
                    "log_proto": 0, "last_seen": ""})
    out.sort(key=lambda x: (not x["online"], x["device_name"]))
    return jsonify({"success": True, "devices": out, "proto": _APP._LOG_BROWSE_PROTO})


def log_browse():
    """按文件拉取某台在线设备的日志（先列文件清单，再按 48KB 分片读）。

    body: {client_id, action: "list"|"read", name?, offset?, max_bytes?}
      · action=list  → 设备回报 logs/ 下 *.log 的 {name,size,mtime,daily}
      · action=read  → 读 name 从 offset 起最多 max_bytes（夹到 [1KB, 64KB]），
                       回 {content, next_offset, eof, size}；offset 落在行中会被设备
                       端自动对齐到下一行行首，所以 next_offset 一定在行首，不会拉出半行。
    大文件由调用方循环到 eof（每个分片一次 HTTP + 一次 SocketIO 往返，4 秒超时）。
    """
    token = _APP._get_printer_token()
    if not _APP._authenticate_printer(token):
        return jsonify({"success": False, "message": "token 无效"}), 403
    data = _APP._json_dict() or {}
    client_id = str(data.get("client_id") or "").strip()[:64]
    action = str(data.get("action") or "list").strip().lower()
    if not client_id:
        return jsonify({"success": False, "message": "缺少 client_id"}), 400
    if action == "list":
        res = _APP._log_browse_request(client_id, "request_log_files", {})
        if res.get("_error"):
            return jsonify({"success": False, "client_id": client_id,
                            "message": res["_error"]})
        return jsonify({"success": True, "client_id": client_id,
                        "files": res.get("files") or [],
                        "proto": res.get("proto") or 0})
    if action == "read":
        name = str(data.get("name") or "").strip()[:128]
        if not name or name != os.path.basename(name):
            return jsonify({"success": False, "message": "日志文件名不合法"}), 400
        try:
            offset = max(0, int(data.get("offset") or 0))
        except (TypeError, ValueError):
            offset = 0
        try:
            max_bytes = int(data.get("max_bytes") or _APP._LOG_CHUNK_DEFAULT_BYTES)
        except (TypeError, ValueError):
            max_bytes = _APP._LOG_CHUNK_DEFAULT_BYTES
        max_bytes = max(1024, min(_APP._LOG_CHUNK_MAX_BYTES, max_bytes))
        res = _APP._log_browse_request(client_id, "request_log_chunk",
                                  {"name": name, "offset": offset,
                                   "max_bytes": max_bytes})
        if res.get("_error"):
            return jsonify({"success": False, "client_id": client_id,
                            "message": res["_error"]})
        content = str(res.get("content") or "")
        return jsonify({
            "success": True, "client_id": client_id, "name": res.get("name") or name,
            "offset": offset, "next_offset": int(res.get("next_offset") or 0),
            "eof": bool(res.get("eof")), "size": int(res.get("size") or 0),
            "bytes": len(content.encode("utf-8")), "content": content,
            "truncated": bool(res.get("truncated")),
        })
    return jsonify({"success": False, "message": "action 只能为 list 或 read"}), 400




_ROUTES = (
    ('/api/log/report', "log_report", ("POST",), None),
    ('/api/log/fetch', "log_fetch", ("GET",), "admin"),
    ('/api/log/collect_all', "log_collect_all", ("POST",), "admin"),
    ('/api/log/devices', "log_devices", ("GET",), "admin"),
    ('/api/log/browse', "log_browse", ("POST",), "admin"),
)


_EXPORT_NAMES = (
    "LOG_DIR",
    "_server_log",
    "_frontend_log",
    "_FRONTEND_LOG_PATH",
    "_LOG_FETCH_MAX_BYTES",
    "_JOURNAL_UNIT",
    "_journalctl_exe",
    "_journalctl_tail",
    "_FRONTEND_LOG_MAX_BYTES",
    "_write_frontend_log",
    "log_report",
    "log_fetch",
    "log_collect_all",
    "log_devices",
    "log_browse",
)


def register_logs_blueprint(app_obj, deps, app_module):
    """把 5 条日志路由注册回 Flask app（endpoint 名与原 @app.route 完全一致）。

    deps 为 app.py 显式传入的跨模块依赖；返回需要兼容 re-export 回 app.py 的名字字典。
    """
    global _APP
    _APP = app_module
    # deps 入参保留兼容；实际依赖一律经 _APP.<name> 动态读取（B7 收口：热改 _SECURITY 等即时生效）
    for rule, endpoint, methods, scope in _ROUTES:
        view = globals()[endpoint]
        if scope:
            view = _APP.require_printer_scope(scope)(view)
            globals()[endpoint] = view
        app_obj.add_url_rule(rule, endpoint, view, methods=list(methods))
    return {name: globals()[name] for name in _EXPORT_NAMES}
