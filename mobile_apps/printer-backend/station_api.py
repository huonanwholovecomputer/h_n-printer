"""常驻打印终端（station）云端通道 —— T2 事件通道 + D1 站点注册/队列（只新增）。

端点
----
``POST /api/station/event``（= 站点 config 的 ``event_path``，见
``local_print_tool/station/config.py``；可用 ``STATION_EVENT_PATH`` 常量对照）
请求头：``X-Station-API: 1`` + ``X-Printer-Token: <token>``（T3 的 ``cloud_link`` 两个都发）
请求体：``protocol.encode()`` 的 JSON 信封（``v/kind/t/id/ts/batch_id/station_id/data``）
响应：``{success:true, duplicate, applied, event, task_id, batch_id, stage, status}``；
失败：``{success:false, code, message}``，HTTP 码由 ``station_protocol.http_status_for`` 决定
（TOKEN_INVALID→403、STATION_NOT_FOUND→404、CODE_INVALID→400、EXPIRED/CANCEL_AFTER_PAPER→409）。

D1（设计 §11.1）追加的站点端点（同样要求 ``X-Station-API: 1`` + ``X-Printer-Token``）::

    POST /api/station/register  申报名称/位置/能力（capabilities.duplex: none|auto|manual）
    GET  /api/station/state     站点状态 + 队列深度 + 当前任务
    POST /api/station/pause     暂停接单（soft/hard 只记状态，真正停纸由站点面板执行）
    POST /api/station/resume    恢复接单
    GET  /api/station/queue     只返回**本站可打**的排队任务（duplex=none 站看不到双面单）

能力过滤是**双保险**：``/api/station/queue`` 不展示、``/api/pull_queued_orders`` 不分配、
``push_print_task_to_client`` 不推送。未注册的普通打印客户端（devices.json 里有、stations
表里没有）不受影响 —— 保持 D1 之前的全部行为。

落库（全部为**新增**表/列，迁移幂等，不改既有表结构语义）
------------------------------------------------------
``stations``          站点档案：名称/位置/状态/暂停原因/排期/最大队列/**能力声明**（D1）。
``station_events``    去重账本：``dedupe_key UNIQUE`` ⇒ 同一事件跨进程/重启只生效一次。
``station_batches``   批次 ↔ 站点/任务绑定：一个 batch 只能被一个站点的一个任务领取。
``order_files``       新增 ``stage`` / ``batch_id`` / ``pass1_done_at`` / ``sheets_expected`` /
                      ``sheets_counted``（设计 §10.2）。
``orders``            新增 ``station_id``（追溯用）。

事务：一个事件 = 一个 ``BEGIN IMMEDIATE`` 事务（查重 / stage 单调守卫 / 状态写入 / 账本
全部在内），异常整体回滚 —— 被拒绝的事件不留任何行。

口径对齐（硬规矩 6 / 13）
------------------------
· ``print_success`` 是设备终裁：状态白名单与 ``app.on_print_success`` 完全一致，
  覆盖 ``failed/timeout/canceled/abandoned/rejected``，并把订单级人工订正留痕清掉；
· ``print_fail`` 刻意不对称：只覆盖分发/领取过程中的工作状态，**不**覆盖 sent 与三终态；
· stage 单调不倒退：目标 stage 序号小于当前 ⇒ ``EXPIRED`` 409，整条事件回滚（不写库）。

未做（v1 范围，见报告「需人工决定」）
------------------------------------
· 不镜像 ``_sync_subtask_config``（份数/页码/价格重算）与 ``_purge_file_after_print``
  （失败清理延后到既有清理任务）；不写覆盖率（站点事件不带 coverage）；
· ``page_count_result`` / ``station_fault`` / ``pickup_done`` 只入账不产生订单副作用
  （T3 dry-run 不发；page_count 的价格重算属于既有分析链路，别在这里另算）；
· ``station_state`` 只落 ``stations.status / pause_reason / schedule / last_seen``，
  队列深度由 ``GET /api/station/state`` 实时数，不落库；
· 队列 ETA 未建模（D1 只返回 ``eta_seconds: null``；站点侧出纸速度由本地学习）。
"""

from __future__ import annotations

import json
import sqlite3
import threading
import time
import uuid
from datetime import datetime, timedelta

from flask import jsonify, request

import station_protocol as P

# 端点路径：与 local_print_tool/station/config.py 的 DEFAULT event_path 一致。
# 站点侧若改 config.event_path，这里要同步（verify_station_api.py 会断言这个默认值）。
STATION_EVENT_PATH = "/api/station/event"
STATION_ENDPOINT_NAME = "station_event"
STATION_API_HEADER = "X-Station-API"
# D1：站点档案 / 状态 / 暂停恢复 / 可打队列（设计 §7.2 / §11.1）。
STATION_REGISTER_PATH = "/api/station/register"
STATION_STATE_PATH = "/api/station/state"
STATION_PAUSE_PATH = "/api/station/pause"
STATION_RESUME_PATH = "/api/station/resume"
STATION_QUEUE_PATH = "/api/station/queue"
# D2：双端（主机控制台 + 移动端管理员）同级控制面与指令队列。
STATION_LIST_PATH = "/api/station/list"
STATION_CLAIM_PATH = "/api/station/claim"
STATION_COMMAND_PATH = "/api/station/command"
STATION_COMMANDS_PATH = "/api/station/commands"
STATION_COMMAND_ACK_PATH = "/api/station/command_ack"
STATION_ENDPOINTS = (
    (STATION_EVENT_PATH, "station_event", ("POST",), "station_event"),
    (STATION_REGISTER_PATH, "station_register", ("POST",), "station_register"),
    (STATION_STATE_PATH, "station_state_api", ("GET",), "station_state_api"),
    (STATION_PAUSE_PATH, "station_pause", ("POST",), "station_pause"),
    (STATION_RESUME_PATH, "station_resume", ("POST",), "station_resume"),
    (STATION_QUEUE_PATH, "station_queue", ("GET",), "station_queue"),
    (STATION_LIST_PATH, "station_list", ("GET",), "station_list"),
    (STATION_CLAIM_PATH, "station_claim", ("POST",), "station_claim"),
    (STATION_COMMAND_PATH, "station_command_post", ("POST",), "station_command_post"),
    (STATION_COMMANDS_PATH, "station_commands_get", ("GET",), "station_commands_get"),
    (STATION_COMMAND_ACK_PATH, "station_command_ack", ("POST",), "station_command_ack"),
)

# 双端同级控制指令：命令名 → (默认 TTL 秒, 最大 TTL 秒)
# flip_confirm 短 TTL（默认 15s）防断网重连后延迟误放行第 2 趟；start_print 默认 120s。
_CONTROL_COMMAND_TTL = {
    "start_print": (120, 300),
    "flip_confirm": (15, 60),
    "flip_skip": (60, 180),
    "pause": (60, 180),
    "resume": (60, 180),
}

# 一次事件只允许一个事务；BEGIN IMMEDIATE 抢写锁，跨进程去重靠 station_events.dedupe_key。
_DEPS = {}
_STATE = {"registered": False, "schema_ready": False}
_LOCK = threading.Lock()

# 能力声明（设计 §6.8）：duplex 只允许三值；默认 none = 只接单面（宁可少接单，不可盲打双面）。
STATION_CAP_DUPLEX_NONE = "none"
STATION_CAP_DUPLEX_AUTO = "auto"
STATION_CAP_DUPLEX_MANUAL = "manual"
_STATION_CAP_DUPLEX_VALUES = (STATION_CAP_DUPLEX_NONE, STATION_CAP_DUPLEX_AUTO,
                              STATION_CAP_DUPLEX_MANUAL)
DEFAULT_STATION_CAPABILITIES = {
    "duplex": STATION_CAP_DUPLEX_NONE,
    "auto_start": True,
    "panel": False,
}
_DEFAULT_CAPABILITIES_JSON = json.dumps(DEFAULT_STATION_CAPABILITIES, ensure_ascii=False,
                                        sort_keys=True)
# 「这些值 = 双面单」；空白/off/0/false/none = 单面。必须与
# local_print_tool/station/job_runner.py 的 _DUPLEX_UNSUPPORTED 逐字一致（测试会比对）。
_DUPLEX_UNSUPPORTED_VALUES = ("on", "true", "1", "auto", "manual", "long-edge", "short-edge",
                              "long_edge", "short_edge", "duplex")
_STATION_MAX_QUEUE = 100
_STATION_MAX_NAME = 64
_STATION_MAX_REASON = 200
_STATION_MAX_SCHEDULE_BYTES = 8192
_STATION_QUEUE_SCAN_LIMIT = 500


# 与 app.py 的同名常量逐字一致（硬规矩 6：人工订正只允许终态；设备是最终裁决者）。
_NO_LONGER_PRINTABLE = ("canceled", "abandoned", "rejected")
_TIMEOUT_STATUS = "timeout"
# print_success 的覆盖白名单（app.py:6267 原文）—— 设备是最终裁决者。
_SUCCESS_COVER_STATUSES = (
    "printing", "accepted", "offline_unknown", "waiting", "downloading", "queued",
    "failed", "timeout", "canceled", "abandoned", "rejected",
)
# print_fail 的白名单（app.py:6386 原文）—— 刻意不对称，不覆盖 sent/三终态/failed。
_FAIL_COVER_STATUSES = ("printing", "accepted", "offline_unknown", "waiting", "downloading",
                        "queued")
# print_success 时清 reject_reason 的状态集（app.py:6263 原文）。
_SUCCESS_REASON_CLEAR = ("failed", "timeout", "rejected", "canceled", "abandoned")

# 事件 → 目标 order_files.stage（None = 不改 stage）。
_TARGET_STAGE = {
    P.Event.START_PRINTING: P.Stage.PRINTING_PASS1,
    P.Event.PASS1_DONE: P.Stage.AWAITING_FLIP,
    P.Event.PASS2_START: P.Stage.PRINTING_PASS2,
    P.Event.PRINT_SUCCESS: P.Stage.PRINTED,
}
# 批次级「只记一次」的事件：同一 batch + 同一组任务重复投递只生效一次。
_BATCH_ONCE_EVENTS = frozenset({
    P.Event.START_PRINTING, P.Event.PASS1_DONE, P.Event.PASS2_START,
    P.Event.PRINT_SUCCESS, P.Event.PRINT_FAIL,
})
# 批次账本 stage（§6.4）；只往前推，终态后不再改。
_BATCH_STAGE_FOR_EVENT = {
    P.Event.START_PRINTING: P.BatchStage.PRINTING_PASS1,
    P.Event.PASS1_DONE: P.BatchStage.AWAITING_FLIP,
    P.Event.PASS2_START: P.BatchStage.PRINTING_PASS2,
    P.Event.PRINT_SUCCESS: P.BatchStage.DONE,
    P.Event.PRINT_FAIL: P.BatchStage.ABORTED,
}
_BATCH_RANK = {
    P.BatchStage.PLANNED: 0,
    P.BatchStage.PRINTING_PASS1: 1,
    P.BatchStage.AWAITING_FLIP: 2,
    P.BatchStage.PRINTING_PASS2: 3,
    P.BatchStage.DONE: 4,
    P.BatchStage.ABORTED: 4,
}


class _Reject(Exception):
    """业务拒绝：映射成 {success:false, code, message} + protocol 的 HTTP 码。"""

    def __init__(self, code, message):
        super().__init__(message)
        self.code = code
        self.message = message


# ---------------------------------------------------------------------------
# 注册（app.py 末尾只追加一次调用）
# ---------------------------------------------------------------------------

def register_station_api(app, deps):
    """把站点通道端点挂到既有 Flask app 上；重复调用安全。

    deps 需要的键：get_db / authenticate_printer / get_printer_token / load_devices /
    refresh_order_status / now；D1 追加可选：is_claiming / get_active_clients
    （缺省时队列按「不接单」处理，仍可用）。
    """
    with _LOCK:
        if _STATE["registered"]:
            return False
        missing = [k for k in ("get_db", "authenticate_printer", "get_printer_token",
                               "load_devices", "refresh_order_status", "now") if k not in deps]
        if missing:
            raise RuntimeError("station_api 缺少依赖: %s" % ",".join(missing))
        _DEPS.clear()
        _DEPS.update(deps)
        added = False
        for path, endpoint, methods, view_name in STATION_ENDPOINTS:
            if endpoint in app.view_functions:
                continue
            app.add_url_rule(path, endpoint=endpoint, view_func=globals()[view_name],
                             methods=list(methods))
            added = True
        _STATE["registered"] = True
    return added


def _dep(name):
    fn = _DEPS.get(name)
    if fn is None:
        raise RuntimeError("station_api 未注册：缺少依赖 %s（app.py 末尾的注册段没执行？）" % name)
    return fn


def _optional_dep(name):
    return _DEPS.get(name)


# ---------------------------------------------------------------------------
# 表结构（幂等迁移；只加表/列，不改既有列）
# ---------------------------------------------------------------------------

_SCHEMA = (
    """
    CREATE TABLE IF NOT EXISTS station_events (
        id            INTEGER PRIMARY KEY AUTOINCREMENT,
        dedupe_key    TEXT NOT NULL UNIQUE,
        event_id      TEXT NOT NULL DEFAULT '',
        station_id    TEXT NOT NULL DEFAULT '',
        batch_id      TEXT NOT NULL DEFAULT '',
        order_id      INTEGER NOT NULL DEFAULT 0,
        task_id       INTEGER NOT NULL DEFAULT 0,
        kind          TEXT NOT NULL DEFAULT '',
        fingerprint   TEXT NOT NULL DEFAULT '',
        outcome       TEXT NOT NULL DEFAULT 'applied',
        stage_before  TEXT NOT NULL DEFAULT '',
        stage_after   TEXT NOT NULL DEFAULT '',
        created_at    TEXT NOT NULL
    )
    """,
    "CREATE INDEX IF NOT EXISTS idx_station_events_batch"
    " ON station_events(station_id, batch_id)",
    "CREATE INDEX IF NOT EXISTS idx_station_events_task ON station_events(task_id)",
    """
    CREATE TABLE IF NOT EXISTS station_batches (
        batch_id        TEXT PRIMARY KEY,
        station_id      TEXT NOT NULL DEFAULT '',
        task_id         INTEGER NOT NULL DEFAULT 0,
        order_id        INTEGER NOT NULL DEFAULT 0,
        stage           TEXT NOT NULL DEFAULT 'planned',
        sheets_expected INTEGER NOT NULL DEFAULT 0,
        sheets_counted  INTEGER NOT NULL DEFAULT 0,
        printed_at      TEXT NOT NULL DEFAULT '',
        created_at      TEXT NOT NULL DEFAULT '',
        updated_at      TEXT NOT NULL DEFAULT ''
    )
    """,
    # D1：站点档案（设计 §10.1）。id 沿用 client_id（与 devices.json / printer_clients 同键）。
    """
    CREATE TABLE IF NOT EXISTS stations (
        id                TEXT PRIMARY KEY,
        name              TEXT NOT NULL DEFAULT '',
        owner_name        TEXT NOT NULL DEFAULT '',
        location          TEXT NOT NULL DEFAULT '',
        status            TEXT NOT NULL DEFAULT 'offline',
        pause_reason      TEXT NOT NULL DEFAULT '',
        schedule_json     TEXT NOT NULL DEFAULT '{}',
        max_queue         INTEGER NOT NULL DEFAULT 20,
        capabilities_json TEXT NOT NULL DEFAULT '%s',
        auto_start        INTEGER NOT NULL DEFAULT 1,
        last_seen         TEXT NOT NULL DEFAULT '',
        created_at        TEXT NOT NULL DEFAULT '',
        updated_at        TEXT NOT NULL DEFAULT ''
    )
    """ % _DEFAULT_CAPABILITIES_JSON,
    "CREATE INDEX IF NOT EXISTS idx_stations_status ON stations(status)",
    # D2：双端同级指令队列（主机控制台 / 手机端管理页写入，站点守护进程轮询执行并 ACK）。
    """
    CREATE TABLE IF NOT EXISTS station_commands (
        cmd_id        TEXT PRIMARY KEY,
        station_id    TEXT NOT NULL,
        command       TEXT NOT NULL,
        task_id       INTEGER NOT NULL DEFAULT 0,
        order_id      INTEGER NOT NULL DEFAULT 0,
        batch_id      TEXT NOT NULL DEFAULT '',
        payload_json  TEXT NOT NULL DEFAULT '{}',
        source        TEXT NOT NULL DEFAULT '',
        issued_by     TEXT NOT NULL DEFAULT '',
        status        TEXT NOT NULL DEFAULT 'pending',
        ack_message   TEXT NOT NULL DEFAULT '',
        ttl_seconds   INTEGER NOT NULL DEFAULT 60,
        created_at    TEXT NOT NULL,
        expires_at    TEXT NOT NULL,
        acked_at      TEXT NOT NULL DEFAULT ''
    )
    """,
    "CREATE INDEX IF NOT EXISTS idx_station_commands_station_status"
    " ON station_commands(station_id, status, created_at)",
)
_NEW_ORDER_FILE_COLUMNS = (
    ("stage", "TEXT NOT NULL DEFAULT ''"),
    ("batch_id", "TEXT NOT NULL DEFAULT ''"),
    ("pass1_done_at", "TEXT NOT NULL DEFAULT ''"),
    ("sheets_expected", "INTEGER NOT NULL DEFAULT 0"),
    ("sheets_counted", "INTEGER NOT NULL DEFAULT 0"),
)
_NEW_ORDER_COLUMNS = (
    ("station_id", "TEXT NOT NULL DEFAULT ''"),
)
_NEW_STATION_COLUMNS = (
    ("capabilities_json", "TEXT NOT NULL DEFAULT '%s'" % _DEFAULT_CAPABILITIES_JSON),
    ("auto_start", "INTEGER NOT NULL DEFAULT 1"),
)


def ensure_schema():
    """建站点点表/列（幂等、跨进程安全）；首次调用后进程内短路。"""
    if _STATE["schema_ready"]:
        return
    get_db = _dep("get_db")
    conn = get_db()
    try:
        conn.execute("BEGIN IMMEDIATE")
        for stmt in _SCHEMA:
            conn.execute(stmt)
        _ensure_columns(conn, "order_files", _NEW_ORDER_FILE_COLUMNS)
        _ensure_columns(conn, "orders", _NEW_ORDER_COLUMNS)
        _ensure_columns(conn, "stations", _NEW_STATION_COLUMNS)
        conn.commit()
    except Exception:
        try:
            conn.rollback()
        except sqlite3.Error:
            pass
        raise
    finally:
        conn.close()
    _STATE["schema_ready"] = True



def _ensure_columns(conn, table, columns):
    existing = {row["name"] for row in conn.execute("PRAGMA table_info(%s)" % table)}
    for name, decl in columns:
        if name in existing:
            continue
        try:
            # 表名/列名都是本模块常量，不经请求输入，无注入面。
            conn.execute("ALTER TABLE %s ADD COLUMN %s %s" % (table, name, decl))
        except sqlite3.OperationalError as exc:
            # 并发进程已经加过（duplicate column name）属正常竞态
            if "duplicate column name" not in str(exc).lower():
                raise


# ---------------------------------------------------------------------------
# 端点
# ---------------------------------------------------------------------------

def station_event():
    """站点事件入口：认证 → 信封校验 → 单事务幂等落库。"""
    t0 = time.time()
    auth = _authenticate()
    if isinstance(auth, tuple):
        return auth[0]
    payload = _decode_body()
    if isinstance(payload, tuple):
        return payload[0]

    station_id = payload["station_id"] or (request.headers.get("X-Station-Id", "") or "").strip()
    if not station_id:
        return _error(P.ErrorCode.CODE_INVALID, "事件缺少 station_id")
    if auth["dev_client_id"] and auth["dev_client_id"] != station_id:
        # per-device token 只能代表自己那台站点；全局 TOKEN（迁移窗口）不受此限。
        return _error(P.ErrorCode.TOKEN_INVALID, "token 与 station_id 不匹配")
    if not P.is_valid_station_id(station_id):
        return _error(P.ErrorCode.CODE_INVALID, "station_id 格式不合法")

    devices = _dep("load_devices")() or {}
    if station_id not in devices:
        return _error(P.ErrorCode.STATION_NOT_FOUND, "未知站点: %s" % station_id)

    # 站点事件是活着的证据：刷一下设备在线心跳。否则长时间打印（HTTP 拉单阻塞，
    # 没有新的 pull）90s 后设备被判离线，孤儿回收会在 5 分钟后把在飞任务回退 queued。
    # 这是可选依赖：只注册事件通道的测试桩没有该函数也不影响。
    _touch = _optional_dep("touch_printer_heartbeat")
    if _touch is not None:
        try:
            _touch(station_id)
        except Exception as _hb_err:  # noqa: BLE001 —— 心跳失败不能拖垮事件本身
            print("  [STATION] 刷新心跳失败 station=%s: %s" % (station_id, _hb_err))

    try:
        ensure_schema()
        result = _run_transaction(payload, station_id)
    except _Reject as rej:
        print("  [STATION] 拒绝 event=%s station=%s: %s %s"
              % (payload["t"], station_id, rej.code, rej.message))
        return _error(rej.code, rej.message)
    except sqlite3.Error as exc:
        print("  [STATION] 事件落库失败 event=%s station=%s: %s: %s"
              % (payload["t"], station_id, type(exc).__name__, exc))
        return _internal_error()
    except Exception as exc:  # noqa: BLE001 —— 事件通道异常不能影响其他路由
        print("  [STATION] 事件处理异常 event=%s station=%s: %s: %s"
              % (payload["t"], station_id, type(exc).__name__, exc))
        return _internal_error()

    result.setdefault("event", payload["t"])
    print("  [STATION] %s %s station=%s task=%s batch=%s stage=%s dup=%s %.1fms"
          % ("DUP" if result.get("duplicate") else "OK", payload["t"], station_id,
             result.get("task_id"), (result.get("batch_id") or "-"),
             result.get("stage") or "-", bool(result.get("duplicate")),
             (time.time() - t0) * 1000.0))
    resp = jsonify(P.ok_body(**result))
    resp.headers[STATION_API_HEADER] = "1"
    return resp


def _authenticate():
    """返回 {dev_client_id, scopes, legacy}；失败时返回 (response,) 元组。"""
    tok = _dep("get_printer_token")()
    if not tok:
        return (_error(P.ErrorCode.TOKEN_INVALID, "缺少 X-Printer-Token"),)
    rec = _dep("authenticate_printer")(tok)
    if not rec:
        return (_error(P.ErrorCode.TOKEN_INVALID, "token 无效"),)
    if "print" not in (rec.get("scopes") or ()):
        return (_error(P.ErrorCode.TOKEN_INVALID, "token 缺少 print 权限"),)
    if request.headers.get(STATION_API_HEADER, "") != "1":
        return (_error(P.ErrorCode.CODE_INVALID,
                       "缺少 %s: 1 请求头" % STATION_API_HEADER),)
    return {
        "dev_client_id": "" if rec.get("legacy") else (rec.get("client_id") or ""),
        "scopes": rec.get("scopes") or set(),
        "legacy": bool(rec.get("legacy")),
        "actor_kind": "device",
        "actor_name": rec.get("client_id") or "device",
    }


def _authenticate_control(allow_admin=True):
    """双通道控制面鉴权：
    1) 带 X-Printer-Token → 原设备鉴权（完全保持旧错误码与语义）；
    2) 未带 X-Printer-Token 且带 Authorization: Bearer → 管理员登录态（供手机端控制台同级调用）。
    """
    tok = _dep("get_printer_token")()
    if tok or not allow_admin:
        return _authenticate()
    auth_hdr = (request.headers.get("Authorization") or "").strip()
    if not auth_hdr.startswith("Bearer "):
        return _authenticate()
    load_login_token = _optional_dep("load_login_token")
    compute_role = _optional_dep("compute_role")
    if load_login_token is None or compute_role is None:
        return (_error(P.ErrorCode.TOKEN_INVALID, "未启用管理员登录鉴权"),)
    bearer = auth_hdr[7:].strip()
    if not bearer:
        return (_error(P.ErrorCode.TOKEN_INVALID, "缺少管理员登录凭证"),)
    try:
        openid = load_login_token(bearer)
    except Exception:  # noqa: BLE001
        return (_error(P.ErrorCode.TOKEN_INVALID, "管理员登录已失效或无效"),)
    role = compute_role(openid)
    if role not in ("admin", "super_admin"):
        return (_error(P.ErrorCode.TOKEN_INVALID, "仅管理员可操控打印站点"),)
    op_name_fn = _optional_dep("operator_display_name")
    actor_name = ""
    if op_name_fn is not None:
        try:
            actor_name = str(op_name_fn(openid) or "")
        except Exception:  # noqa: BLE001
            actor_name = ""
    return {
        "dev_client_id": "",
        "scopes": {"print", "admin"},
        "legacy": False,
        "actor_kind": "admin",
        "actor_openid": openid,
        "actor_role": role,
        "actor_name": actor_name or role,
    }


def _decode_body():
    try:
        payload = P.decode_event(request.get_data(cache=False, as_text=False) or b"")
    except P.EnvelopeError as exc:
        return (_error(P.ErrorCode.CODE_INVALID, "事件信封不合法: %s" % exc),)
    return payload


def _error(code, message):
    resp = jsonify(P.error_body(code, message))
    resp.status_code = P.http_status_for(code)
    resp.headers[STATION_API_HEADER] = "1"
    return resp


def _internal_error():
    # 非业务失败不套协议稳定码（协议词表里没有 INTERNAL）；调用方可据 5xx 重试。
    resp = jsonify({"success": False, "code": "", "message": "站点事件处理失败"})
    resp.status_code = 500
    resp.headers[STATION_API_HEADER] = "1"
    return resp


# ---------------------------------------------------------------------------
# D1：站点档案 / 状态 / 暂停恢复 / 可打队列
# ---------------------------------------------------------------------------

def station_register():
    """申报站点档案与能力（设计 §10.3）。重复 register = 更新，不重置状态。"""
    try:
        body = _json_body()
        resolved = _resolve_station(body)
        if isinstance(resolved, tuple):
            return resolved[0]
        sid = resolved["station_id"]
        now = _dep("now")()
        ensure_schema()
        conn = _dep("get_db")()
        try:
            conn.execute("BEGIN IMMEDIATE")
            existing = _station_row(conn, sid)
            # 新站必须给名字；更新时省略 = 保留旧名，但显式传空串仍拒绝（不允许把名字擦空）。
            name = None
            if "name" in body or existing is None:
                name = _clean_text(body.get("name"), "name", _STATION_MAX_NAME, required=True)
            owner_name = (_clean_text(body.get("owner_name"), "owner_name", _STATION_MAX_NAME)
                          if "owner_name" in body else None)
            location = (_clean_text(body.get("location"), "location", 128)
                        if "location" in body else None)
            schedule_json = (_parse_schedule(body.get("schedule"))
                             if "schedule" in body else None)
            max_queue = (_parse_max_queue(body.get("max_queue"))
                         if "max_queue" in body else None)
            base_caps = (_decode_caps_json(existing["capabilities_json"]) if existing
                         else dict(DEFAULT_STATION_CAPABILITIES))
            caps = (_parse_capabilities(body.get("capabilities"), base_caps)
                    if "capabilities" in body else base_caps)
            if "auto_start" in body:
                if type(body["auto_start"]) is not bool:
                    raise _Reject(P.ErrorCode.CODE_INVALID, "auto_start 必须是布尔值")
                caps["auto_start"] = body["auto_start"]
            caps_json = json.dumps(caps, ensure_ascii=False, sort_keys=True)
            auto_start = 1 if caps["auto_start"] else 0
            if existing is None:
                conn.execute(
                    "INSERT INTO stations (id, name, owner_name, location, status,"
                    " pause_reason, schedule_json, max_queue, capabilities_json, auto_start,"
                    " last_seen, created_at, updated_at) VALUES (?,?,?,?,?,?,?,?,?,?,?,?,?)",
                    (sid, name, owner_name or "", location or "", "offline", "",
                     schedule_json or "{}", max_queue if max_queue is not None else 20,
                     caps_json, auto_start, now, now, now),
                )
            else:
                conn.execute(
                    "UPDATE stations SET name=COALESCE(?, name),"
                    " owner_name=COALESCE(?, owner_name), location=COALESCE(?, location),"
                    " schedule_json=COALESCE(?, schedule_json),"
                    " max_queue=COALESCE(?, max_queue), capabilities_json=?,"
                    " auto_start=?, last_seen=?, updated_at=? WHERE id=?",
                    (name, owner_name, location, schedule_json, max_queue, caps_json,
                     auto_start, now, now, sid),
                )
            row = _station_row(conn, sid)
            payload = _station_payload(row, sid)
            conn.commit()
        except Exception:
            conn.rollback()
            raise
        finally:
            conn.close()
    except _Reject as rej:
        return _error(rej.code, rej.message)
    except sqlite3.Error as exc:
        print("  [STATION] register 失败 station=%s: %s: %s" % (sid, type(exc).__name__, exc))
        return _internal_error()
    print("  [STATION] register station=%s duplex=%s auto_start=%s"
          % (sid, payload["capabilities"]["duplex"], payload["auto_start"]))
    return _api_ok(station_id=sid, station=payload)


def station_state_api():
    """站点状态 + 队列深度 + 当前任务（设计 §10.3）。纯读，不建站、不写库。"""
    try:
        body = _json_body()
        resolved = _resolve_station(body)
        if isinstance(resolved, tuple):
            return resolved[0]
        sid = resolved["station_id"]
        ensure_schema()
        conn = _dep("get_db")()
        try:
            row = _station_row(conn, sid)
            payload = _station_payload(row, sid)
            caps = payload["capabilities"]
            max_queue = payload["max_queue"]
            blocked = payload["status"] in ("paused", "fault")
            items, total = _queue_for_station(conn, sid, caps, max_queue,
                                              paused=blocked)
            held_items = _accepted_waiting_start_tasks(conn, sid, limit=10)
            preview_items = (held_items + items)[:10]
            current = _current_task(conn, sid)
            awaiting_flip = _awaiting_flip_task(conn, sid)
            now_str = _dep("now")()
            _expire_stale_commands(conn, sid, now_str)
            pending_cmds = _list_pending_commands(conn, sid, now_str)
        finally:
            conn.close()
    except _Reject as rej:
        return _error(rej.code, rej.message)
    except sqlite3.Error as exc:
        print("  [STATION] state 失败 station=%s: %s: %s" % (sid, type(exc).__name__, exc))
        return _internal_error()
    online = sid in _online_station_ids()
    claiming = _is_claiming(sid)
    payload["online"] = online
    payload["claiming"] = claiming
    if not online and payload["status"] == "online":
        payload["status"] = "offline"
    elif online and payload["status"] == "offline":
        payload["status"] = "online"
    return _api_ok(
        station_id=sid,
        status=payload["status"],
        paused=payload["status"] == "paused",
        pause_reason=payload["pause_reason"],
        claiming=claiming,
        queue_depth=total + len(held_items),
        max_queue=max_queue,
        current=current,
        awaiting_flip=awaiting_flip,
        pending_commands=pending_cmds,
        queue_preview=preview_items,
        stage=(current or {}).get("stage", ""),
        schedule=payload["schedule"],
        capabilities=caps,
        auto_start=payload["auto_start"],
        take_orders=claiming and not blocked,
        last_seen=payload["last_seen"],
        station=payload,
    )


def station_pause():
    """暂停接单：只落状态；真正停纸由站点面板执行（设计 §10.3）。"""
    try:
        body = _json_body()
        resolved = _resolve_station(body)
        if isinstance(resolved, tuple):
            return resolved[0]
        sid = resolved["station_id"]
        reason = _clean_text(body.get("reason"), "reason", _STATION_MAX_REASON) or ""
        mode = str(body.get("mode") or "soft").strip().lower()
        if mode not in ("soft", "hard"):
            raise _Reject(P.ErrorCode.CODE_INVALID, "mode 只能是 soft 或 hard")
        now = _dep("now")()
        ensure_schema()
        conn = _dep("get_db")()
        try:
            conn.execute("BEGIN IMMEDIATE")
            _ensure_station_row(conn, sid, now)
            conn.execute(
                "UPDATE stations SET status='paused', pause_reason=?, last_seen=?,"
                " updated_at=? WHERE id=?", (reason, now, now, sid))
            row = _station_row(conn, sid)
            payload = _station_payload(row, sid)
            conn.commit()
        except Exception:
            conn.rollback()
            raise
        finally:
            conn.close()
    except _Reject as rej:
        return _error(rej.code, rej.message)
    except sqlite3.Error as exc:
        print("  [STATION] pause 失败 station=%s: %s: %s" % (sid, type(exc).__name__, exc))
        return _internal_error()
    print("  [STATION] pause station=%s mode=%s reason=%r" % (sid, mode, reason))
    return _api_ok(station_id=sid, status="paused", paused=True, mode=mode,
                   pause_reason=reason, station=payload)


def station_resume():
    """恢复接单：清暂停原因；站点是否真能出纸仍由它自己的心跳/面板决定。"""
    try:
        body = _json_body()
        resolved = _resolve_station(body)
        if isinstance(resolved, tuple):
            return resolved[0]
        sid = resolved["station_id"]
        now = _dep("now")()
        ensure_schema()
        conn = _dep("get_db")()
        try:
            conn.execute("BEGIN IMMEDIATE")
            _ensure_station_row(conn, sid, now)
            conn.execute(
                "UPDATE stations SET status=CASE WHEN status='fault' THEN status"
                " ELSE 'online' END, pause_reason='', last_seen=?, updated_at=? WHERE id=?",
                (now, now, sid))
            row = _station_row(conn, sid)
            payload = _station_payload(row, sid)
            conn.commit()
        except Exception:
            conn.rollback()
            raise
        finally:
            conn.close()
    except _Reject as rej:
        return _error(rej.code, rej.message)
    except sqlite3.Error as exc:
        print("  [STATION] resume 失败 station=%s: %s: %s" % (sid, type(exc).__name__, exc))
        return _internal_error()
    print("  [STATION] resume station=%s status=%s" % (sid, payload["status"]))
    return _api_ok(station_id=sid, status=payload["status"], paused=False,
                   pause_reason="", station=payload)


def station_queue():
    """只返回本站可打的排队任务（D1 退出标准：duplex=none 站看不到双面单）。"""
    try:
        body = _json_body()
        resolved = _resolve_station(body)
        if isinstance(resolved, tuple):
            return resolved[0]
        sid = resolved["station_id"]
        ensure_schema()
        conn = _dep("get_db")()
        try:
            row = _station_row(conn, sid)
            payload = _station_payload(row, sid)
            caps = payload["capabilities"]
            default_limit = payload["max_queue"]
            blocked = payload["status"] in ("paused", "fault")
            limit = _parse_limit(request.args.get("limit"), default_limit, default_limit)
            items, total = _queue_for_station(conn, sid, caps, limit, paused=blocked)
        finally:
            conn.close()
    except _Reject as rej:
        return _error(rej.code, rej.message)
    except sqlite3.Error as exc:
        print("  [STATION] queue 失败 station=%s: %s: %s" % (sid, type(exc).__name__, exc))
        return _internal_error()
    return _api_ok(
        station_id=sid,
        capabilities=caps,
        auto_start=payload["auto_start"],
        take_orders=_is_claiming(sid) and not blocked,
        queue=items,
        count=len(items),
        total=total,
        max_queue=payload["max_queue"],
        eta_seconds=None,
    )


# ---------------------------------------------------------------------------
# D1 共用：站点档案 / 能力 / 队列（app.py 的能力过滤也复用这几个纯函数）
# ---------------------------------------------------------------------------

def is_simplex_duplex(value):
    """duplex 值是否按单面处理；与站点 job_runner._DUPLEX_UNSUPPORTED 同表。"""
    return str(value or "").strip().lower() not in _DUPLEX_UNSUPPORTED_VALUES


def station_capability_map():
    """{client_id: {duplex, auto_start, panel, status, paused}}；表不存在/依赖未注册时返回空。"""
    get_db = _optional_dep("get_db")
    if get_db is None:
        return {}
    conn = None
    try:
        conn = get_db()
        rows = conn.execute(
            "SELECT id, capabilities_json, status FROM stations").fetchall()
    except (sqlite3.Error, RuntimeError):
        return {}
    finally:
        if conn is not None:
            conn.close()
    out = {}
    for row in rows:
        caps = _decode_caps_json(row["capabilities_json"])
        status = (row["status"] or "offline").strip() or "offline"
        caps["status"] = status
        caps["paused"] = status == "paused"
        out[row["id"]] = caps
    return out


def station_duplex_capability(client_id):
    """某站声明的 duplex 能力；未注册返回 None（= 不改变旧客户端行为）。"""
    if not client_id:
        return None
    caps = station_capability_map().get(client_id)
    return caps.get("duplex") if caps else None


def _cap_json(caps):
    return json.dumps(caps, ensure_ascii=False, sort_keys=True)


def _decode_capabilities(obj):
    caps = dict(DEFAULT_STATION_CAPABILITIES)
    if isinstance(obj, dict):
        duplex = obj.get("duplex")
        if isinstance(duplex, str) and duplex.strip().lower() in _STATION_CAP_DUPLEX_VALUES:
            caps["duplex"] = duplex.strip().lower()
        for key in ("auto_start", "panel"):
            if type(obj.get(key)) is bool:
                caps[key] = obj[key]
    return caps


def _decode_caps_json(text):
    try:
        obj = json.loads(text or "")
    except (TypeError, ValueError):
        obj = {}
    return _decode_capabilities(obj if isinstance(obj, dict) else {})


def _parse_capabilities(raw, base):
    if not isinstance(raw, dict):
        raise _Reject(P.ErrorCode.CODE_INVALID, "capabilities 必须是 JSON 对象")
    caps = dict(base or DEFAULT_STATION_CAPABILITIES)
    if "duplex" in raw:
        duplex = raw["duplex"]
        if not isinstance(duplex, str) or duplex.strip().lower() not in _STATION_CAP_DUPLEX_VALUES:
            raise _Reject(P.ErrorCode.CODE_INVALID, "capabilities.duplex 只能是 none/auto/manual")
        caps["duplex"] = duplex.strip().lower()
    for key in ("auto_start", "panel"):
        if key in raw:
            if type(raw[key]) is not bool:
                raise _Reject(P.ErrorCode.CODE_INVALID, "capabilities.%s 必须是布尔值" % key)
            caps[key] = raw[key]
    return caps


def _parse_schedule(raw):
    if not isinstance(raw, dict):
        raise _Reject(P.ErrorCode.CODE_INVALID, "schedule 必须是 JSON 对象")
    try:
        text = json.dumps(raw, ensure_ascii=False, sort_keys=True, separators=(",", ":"))
    except (TypeError, ValueError) as exc:
        raise _Reject(P.ErrorCode.CODE_INVALID, "schedule 不能序列化: %s" % exc)
    if len(text.encode("utf-8")) > _STATION_MAX_SCHEDULE_BYTES:
        raise _Reject(P.ErrorCode.CODE_INVALID, "schedule 超过 %d 字节"
                      % _STATION_MAX_SCHEDULE_BYTES)
    return text


def _parse_max_queue(value):
    if type(value) is not int or value < 1 or value > _STATION_MAX_QUEUE:
        raise _Reject(P.ErrorCode.CODE_INVALID, "max_queue 必须是 1..%d 的整数"
                      % _STATION_MAX_QUEUE)
    return value


def _parse_limit(raw, default, maximum):
    if raw is None or raw == "":
        return default
    try:
        value = int(raw)
    except (TypeError, ValueError):
        raise _Reject(P.ErrorCode.CODE_INVALID, "limit 必须是整数")
    if value < 1 or value > maximum:
        raise _Reject(P.ErrorCode.CODE_INVALID, "limit 必须是 1..%d" % maximum)
    return value


def _clean_text(value, field, maxlen, required=False):
    if value is None:
        if required:
            raise _Reject(P.ErrorCode.CODE_INVALID, "%s 不能为空" % field)
        return None
    if not isinstance(value, str):
        raise _Reject(P.ErrorCode.CODE_INVALID, "%s 必须是字符串" % field)
    text = value.strip()
    if required and not text:
        raise _Reject(P.ErrorCode.CODE_INVALID, "%s 不能为空" % field)
    if len(text) > maxlen:
        raise _Reject(P.ErrorCode.CODE_INVALID, "%s 超过 %d 字符" % (field, maxlen))
    return text


def _json_body():
    raw = request.get_data(cache=False, as_text=False) or b""
    if not raw:
        return {}
    try:
        body = json.loads(raw.decode("utf-8"))
    except (UnicodeDecodeError, ValueError) as exc:
        raise _Reject(P.ErrorCode.CODE_INVALID, "请求体不是合法 JSON: %s" % exc)
    if not isinstance(body, dict):
        raise _Reject(P.ErrorCode.CODE_INVALID, "请求体必须是 JSON 对象")
    return body


def _api_ok(**fields):
    resp = jsonify(P.ok_body(**fields))
    resp.headers[STATION_API_HEADER] = "1"
    return resp


def _resolve_station(body, *, allow_admin=True):
    """认证 + 解析并校验 station_id；失败返回 (response,) 元组。"""
    auth = _authenticate_control(allow_admin=allow_admin)
    if isinstance(auth, tuple):
        return auth
    sid = ""
    if isinstance(body, dict):
        sid = str(body.get("station_id") or "").strip()
    if not sid:
        sid = (request.args.get("client_id") or request.args.get("station_id") or "").strip()
    if not sid:
        sid = auth["dev_client_id"]
    if not sid:
        return (_error(P.ErrorCode.CODE_INVALID, "缺少 station_id"),)
    if auth["dev_client_id"] and auth["dev_client_id"] != sid:
        return (_error(P.ErrorCode.TOKEN_INVALID, "token 与 station_id 不匹配"),)
    if not P.is_valid_station_id(sid):
        return (_error(P.ErrorCode.CODE_INVALID, "station_id 格式不合法"),)
    devices = _dep("load_devices")() or {}
    if sid not in devices:
        return (_error(P.ErrorCode.STATION_NOT_FOUND, "未知站点: %s" % sid),)
    return {"auth": auth, "station_id": sid}


def _is_claiming(sid):
    fn = _optional_dep("is_claiming")
    if fn is None:
        return False
    try:
        return bool(fn(sid))
    except Exception:  # noqa: BLE001 —— 接单状态读失败按「不接单」处理
        return False


def _online_station_ids():
    fn = _optional_dep("get_active_clients")
    if fn is None:
        return set()
    try:
        return set(fn())
    except Exception:  # noqa: BLE001
        return set()


def _station_row(conn, sid):
    return conn.execute("SELECT * FROM stations WHERE id=?", (sid,)).fetchone()


def _ensure_station_row(conn, sid, now):
    row = _station_row(conn, sid)
    if row is None:
        conn.execute(
            "INSERT INTO stations (id, name, status, capabilities_json, auto_start,"
            " last_seen, created_at, updated_at) VALUES (?,?,'offline',?,1,?,?,?)",
            (sid, sid, _DEFAULT_CAPABILITIES_JSON, now, now, now),
        )
        row = _station_row(conn, sid)
    return row


def _station_payload(row, sid):
    if row is None:
        caps = dict(DEFAULT_STATION_CAPABILITIES)
        return {
            "id": sid, "name": "", "owner_name": "", "location": "",
            "status": "offline", "paused": False, "pause_reason": "",
            "schedule": {}, "max_queue": 20, "capabilities": caps,
            "auto_start": caps["auto_start"], "last_seen": "",
            "created_at": "", "updated_at": "",
        }
    caps = _decode_caps_json(row["capabilities_json"])
    status = (row["status"] or "offline").strip() or "offline"
    return {
        "id": row["id"], "name": row["name"] or "", "owner_name": row["owner_name"] or "",
        "location": row["location"] or "", "status": status, "paused": status == "paused",
        "pause_reason": row["pause_reason"] or "",
        "schedule": _schedule_object(row["schedule_json"]),
        "max_queue": int(row["max_queue"] or 20), "capabilities": caps,
        "auto_start": bool(caps["auto_start"]), "last_seen": row["last_seen"] or "",
        "created_at": row["created_at"] or "", "updated_at": row["updated_at"] or "",
    }


def _schedule_object(text):
    try:
        obj = json.loads(text or "{}")
    except (TypeError, ValueError):
        return {}
    return obj if isinstance(obj, dict) else {}


def _queue_for_station(conn, sid, caps, limit, paused=False):
    """返回 (最多 limit 条任务, 全部可打任务数)；不接单/已暂停的站点一律返回空。"""
    if paused or not _is_claiming(sid):
        return [], 0
    rows = conn.execute(
        "SELECT of.id AS task_id, of.order_id, of.file_id, of.file_name, of.copies,"
        " of.page_range, of.duplex, of.stage, of.status, of.created_at, o.order_number,"
        " COALESCE(o.auto_print, 1) AS auto_print"
        " FROM order_files of JOIN orders o ON of.order_id=o.id"
        " WHERE of.status='queued'"
        " AND (COALESCE(o.target_client,'')='' OR COALESCE(o.target_client,'')=?)"
        " ORDER BY of.created_at ASC, of.id ASC LIMIT ?",
        (sid, _STATION_QUEUE_SCAN_LIMIT),
    ).fetchall()
    only_simplex = caps.get("duplex") == STATION_CAP_DUPLEX_NONE
    items = []
    total = 0
    for row in rows:
        if only_simplex and not is_simplex_duplex(row["duplex"]):
            continue
        total += 1
        if len(items) < limit:
            items.append(_queue_item(row))
    return items, total


def _queue_item(row):
    duplex = row["duplex"] or ""
    keys = row.keys() if hasattr(row, "keys") else ()
    auto_print = bool(row["auto_print"]) if "auto_print" in keys else True
    return {
        "task_id": int(row["task_id"]),
        "order_id": int(row["order_id"]),
        "order_number": row["order_number"] or "",
        "file_id": row["file_id"] or "",
        "file_name": row["file_name"] or "",
        "copies": int(row["copies"] or 1),
        "duplex": duplex or "on",
        "simplex": is_simplex_duplex(duplex),
        "auto_print": auto_print,
        "page_range": row["page_range"] or "",
        "stage": row["stage"] or "",
        "status": row["status"] or "",
        "created_at": row["created_at"] or "",
    }


def _accepted_waiting_start_tasks(conn, sid, limit=10):
    """查询本站已预拉但仍在等待人工点击「开始出纸」的任务。

    fetch_and_lock_task 领单时会把 status 置为 printing（stage 仍为空）；
    只有真正开始出纸才会推进到 printing_pass1/awaiting_flip/printed。
    因此 status IN ('accepted','printing') 且 stage IN ('','ready') 且
    (auto_print=0 或 status='accepted') 即精确对应「已预拉待人工起打」。
    """
    rows = conn.execute(
        "SELECT of.id AS task_id, of.order_id, of.file_id, of.file_name, of.copies,"
        " of.page_range, of.duplex, of.stage, of.status, of.created_at, o.order_number,"
        " COALESCE(o.auto_print, 1) AS auto_print"
        " FROM order_files of JOIN orders o ON of.order_id=o.id"
        " WHERE of.status IN ('accepted', 'printing')"
        " AND COALESCE(of.stage,'') IN ('', 'ready')"
        " AND (of.status='accepted' OR COALESCE(o.auto_print, 1)=0)"
        " AND COALESCE(of.operator_client,'')=?"
        " ORDER BY of.locked_at ASC, of.id ASC LIMIT ?",
        (sid, int(limit)),
    ).fetchall()
    out = []
    for row in rows:
        it = _queue_item(row)
        it["waiting_start"] = True
        out.append(it)
    return out


def _awaiting_flip_task(conn, sid):
    """查询本站当前处于 awaiting_flip（待人工翻纸）的任务（供主机/手机端同级展示）。"""
    row = conn.execute(
        "SELECT of.id AS task_id, of.order_id, of.file_name, of.stage, of.status,"
        " of.batch_id, of.pass1_done_at, of.sheets_expected, of.sheets_counted,"
        " COALESCE(o.order_number, '') AS order_number"
        " FROM order_files of LEFT JOIN orders o ON of.order_id=o.id"
        " WHERE of.stage=? AND of.status IN ('printing', 'accepted')"
        " AND (COALESCE(of.operator_client,'')=? OR COALESCE(o.station_id,'')=?)"
        " ORDER BY of.pass1_done_at DESC, of.id DESC LIMIT 1",
        (P.Stage.AWAITING_FLIP, sid, sid),
    ).fetchone()
    if row is None:
        return None
    return {
        "task_id": int(row["task_id"]),
        "order_id": int(row["order_id"]),
        "order_number": row["order_number"] or "",
        "file_name": row["file_name"] or "",
        "batch_id": row["batch_id"] or "",
        "stage": row["stage"] or "",
        "status": row["status"] or "",
        "pass1_done_at": row["pass1_done_at"] or "",
        "sheets_expected": int(row["sheets_expected"] or 0),
        "sheets_counted": int(row["sheets_counted"] or 0),
    }


def _parse_clock(now_str):
    try:
        return datetime.strptime(str(now_str), "%Y-%m-%d %H:%M:%S")
    except (TypeError, ValueError):
        return datetime.now()


def _expire_stale_commands(conn, sid, now_str):
    """只读或写事务内安全过期超时指令（不强行开写锁，由调用方在写事务内或独立更新）。"""
    try:
        conn.execute(
            "UPDATE station_commands SET status='expired'"
            " WHERE station_id=? AND status='pending' AND expires_at <= ?",
            (sid, now_str),
        )
        if not conn.in_transaction:
            conn.commit()
    except sqlite3.Error:
        pass


def _command_row_dict(row):
    try:
        payload = json.loads(row["payload_json"] or "{}")
    except (TypeError, ValueError):
        payload = {}
    return {
        "cmd_id": row["cmd_id"],
        "station_id": row["station_id"],
        "command": row["command"],
        "task_id": int(row["task_id"] or 0),
        "order_id": int(row["order_id"] or 0),
        "batch_id": row["batch_id"] or "",
        "payload": payload if isinstance(payload, dict) else {},
        "source": row["source"] or "",
        "issued_by": row["issued_by"] or "",
        "status": row["status"] or "pending",
        "ack_message": row["ack_message"] or "",
        "ttl_seconds": int(row["ttl_seconds"] or 60),
        "created_at": row["created_at"] or "",
        "expires_at": row["expires_at"] or "",
        "acked_at": row["acked_at"] or "",
    }


def _list_pending_commands(conn, sid, now_str, limit=20):
    rows = conn.execute(
        "SELECT * FROM station_commands"
        " WHERE station_id=? AND status='pending' AND expires_at > ?"
        " ORDER BY created_at ASC, rowid ASC LIMIT ?",
        (sid, now_str, int(limit)),
    ).fetchall()
    return [_command_row_dict(r) for r in rows]


def station_list():
    """返回站点列表与状态摘要（供移动端管理员控制台或有 admin 权限的设备展示）。"""
    auth = _authenticate_control(allow_admin=True)
    if isinstance(auth, tuple):
        return auth[0]
    if auth.get("actor_kind") != "admin" and "admin" not in (auth.get("scopes") or ()):
        return _error(P.ErrorCode.TOKEN_INVALID, "仅管理员或带 admin 权限的设备可查看全部站点")
    ensure_schema()
    devices = _dep("load_devices")() or {}
    online_set = _online_station_ids()
    now_str = _dep("now")()
    conn = _dep("get_db")()
    try:
        st_rows = {r["id"]: r for r in conn.execute("SELECT * FROM stations").fetchall()}
        # 展示所有已在 stations 注册的设备 + 名称包含 station 的设备（过滤测试设备）
        cids = sorted(set(st_rows.keys()) | {
            cid for cid in devices.keys()
            if str(cid).lower().startswith("station")
        })
        items = []
        for sid in cids:
            if sid not in devices and sid not in st_rows:
                continue
            row = st_rows.get(sid)
            payload = _station_payload(row, sid)
            dev = devices.get(sid) or {}
            caps = payload["capabilities"]
            blocked = payload["status"] in ("paused", "fault")
            q_items, q_total = _queue_for_station(conn, sid, caps, payload["max_queue"], paused=blocked)
            online = sid in online_set
            claiming = _is_claiming(sid)
            status = payload["status"]
            if not online and status == "online":
                status = "offline"
            elif online and status == "offline":
                status = "online"
            items.append({
                "station_id": sid,
                "name": payload["name"] or dev.get("device_name") or sid,
                "owner_name": payload["owner_name"] or dev.get("owner_name") or "",
                "location": payload["location"],
                "status": status,
                "online": online,
                "claiming": claiming,
                "paused": status == "paused",
                "pause_reason": payload["pause_reason"],
                "take_orders": claiming and not blocked,
                "capabilities": caps,
                "auto_start": payload["auto_start"],
                "queue_depth": q_total,
                "max_queue": payload["max_queue"],
                "queue_preview": q_items[:5],
                "current": _current_task(conn, sid),
                "awaiting_flip": _awaiting_flip_task(conn, sid),
                "pending_commands": _list_pending_commands(conn, sid, now_str, limit=10),
                "last_seen": payload["last_seen"] or dev.get("last_seen") or "",
            })
    except sqlite3.Error as exc:
        print("  [STATION] list 失败: %s: %s" % (type(exc).__name__, exc))
        return _internal_error()
    finally:
        conn.close()
    items.sort(key=lambda x: (not x["online"], not x["claiming"], x["station_id"].lower()))
    return _api_ok(stations=items, count=len(items))


def station_claim():
    """双端同级启停站点云端接单（主机控制台 / 手机端管理员共用）。"""
    try:
        body = _json_body()
        resolved = _resolve_station(body, allow_admin=True)
        if isinstance(resolved, tuple):
            return resolved[0]
        sid = resolved["station_id"]
        if "enable" not in body or type(body.get("enable")) is not bool:
            raise _Reject(P.ErrorCode.CODE_INVALID, "enable 必须是布尔值 true/false")
        enable = bool(body["enable"])
        set_fn = _optional_dep("set_station_claim")
        if set_fn is None:
            return _error(P.ErrorCode.CODE_INVALID, "后端未注入接单切换能力")
        device_name = _clean_text(body.get("device_name"), "device_name", _STATION_MAX_NAME) or ""
        claiming_count = int(set_fn(sid, enable, device_name=device_name) or 0)
    except _Reject as rej:
        return _error(rej.code, rej.message)
    except Exception as exc:  # noqa: BLE001
        print("  [STATION] claim 失败 station=%s: %s: %s" % (sid, type(exc).__name__, exc))
        return _internal_error()
    return _api_ok(
        station_id=sid,
        claiming=enable,
        claiming_count=claiming_count,
        message="已启用接单" if enable else "已关闭接单",
    )


def station_command_post():
    """双端同级指令下发（start_print / flip_confirm / flip_skip / pause / resume）。

    幂等与并发去重：
    - 同 cmd_id 重发 → 直接返回原记录（duplicate=true）；
    - 同站同批次 flip_confirm / flip_skip 若已有 pending 或 acked 指令 → 自动去重，绝不重复发第 2 趟；
    - 同站同任务 start_print 若已有 pending 或 acked 指令 → 自动去重，绝不重复起打。
    """
    try:
        body = _json_body()
        resolved = _resolve_station(body, allow_admin=True)
        if isinstance(resolved, tuple):
            return resolved[0]
        sid = resolved["station_id"]
        auth = resolved["auth"]
        cmd = str(body.get("command") or "").strip().lower()
        if cmd not in _CONTROL_COMMAND_TTL:
            raise _Reject(P.ErrorCode.CODE_INVALID, "不支持的 command: %s" % cmd)

        default_ttl, max_ttl = _CONTROL_COMMAND_TTL[cmd]
        raw_ttl = body.get("ttl_seconds")
        if raw_ttl is None:
            ttl = default_ttl
        else:
            if type(raw_ttl) is not int or raw_ttl < 1 or raw_ttl > max_ttl:
                raise _Reject(P.ErrorCode.CODE_INVALID,
                              "ttl_seconds 必须是 1..%d 的整数" % max_ttl)
            ttl = raw_ttl

        cmd_id = _clean_text(body.get("cmd_id"), "cmd_id", 128) or ("cmd-" + uuid.uuid4().hex[:16])
        task_id = _as_non_negative_int(body.get("task_id"), 0)
        order_id = _as_non_negative_int(body.get("order_id"), 0)
        batch_id = _clean_text(body.get("batch_id"), "batch_id", 128) or ""
        reason = _clean_text(body.get("reason"), "reason", _STATION_MAX_REASON) or ""
        source = _clean_text(body.get("source"), "source", 32) or (
            "mobile" if auth.get("actor_kind") == "admin" else "host_ui"
        )
        if cmd in ("flip_confirm", "flip_skip") and not batch_id and not task_id:
            raise _Reject(P.ErrorCode.CODE_INVALID, "%s 需要提供 batch_id 或 task_id" % cmd)
        if cmd == "start_print" and not task_id and not order_id:
            raise _Reject(P.ErrorCode.CODE_INVALID, "start_print 需要提供 task_id 或 order_id")

        now_str = _dep("now")()
        exp_str = (_parse_clock(now_str) + timedelta(seconds=ttl)).strftime("%Y-%m-%d %H:%M:%S")
        payload_json = json.dumps({"reason": reason}, ensure_ascii=False)
        issued_by = str(auth.get("actor_name") or source)[:64]

        ensure_schema()
        conn = _dep("get_db")()
        duplicate = False
        try:
            conn.execute("BEGIN IMMEDIATE")
            _ensure_station_row(conn, sid, now_str)
            _expire_stale_commands(conn, sid, now_str)

            # 1) 按 cmd_id 去重
            existing = conn.execute(
                "SELECT * FROM station_commands WHERE cmd_id=?", (cmd_id,)
            ).fetchone()
            if existing is not None:
                if existing["station_id"] != sid:
                    raise _Reject(P.ErrorCode.CODE_INVALID, "cmd_id 已被其他站点占用")
                cmd_obj = _command_row_dict(existing)
                duplicate = True
            else:
                # 2) 按语义去重（防主机与手机端几乎同时点击触发两次翻纸或两次起打）
                dup_row = None
                if cmd in ("flip_confirm", "flip_skip") and batch_id:
                    dup_row = conn.execute(
                        "SELECT * FROM station_commands"
                        " WHERE station_id=? AND command=? AND batch_id=?"
                        " AND status IN ('pending', 'acked')"
                        " ORDER BY created_at DESC LIMIT 1",
                        (sid, cmd, batch_id),
                    ).fetchone()
                elif cmd == "start_print" and task_id:
                    dup_row = conn.execute(
                        "SELECT * FROM station_commands"
                        " WHERE station_id=? AND command='start_print' AND task_id=?"
                        " AND status IN ('pending', 'acked')"
                        " ORDER BY created_at DESC LIMIT 1",
                        (sid, task_id),
                    ).fetchone()

                if dup_row is not None:
                    cmd_obj = _command_row_dict(dup_row)
                    duplicate = True
                else:
                    # pause/resume 同步落 stations 状态，立即在两端体现
                    if cmd == "pause":
                        conn.execute(
                            "UPDATE stations SET status='paused', pause_reason=?,"
                            " updated_at=? WHERE id=?",
                            (reason, now_str, sid),
                        )
                    elif cmd == "resume":
                        conn.execute(
                            "UPDATE stations SET status=CASE WHEN status='fault' THEN status"
                            " ELSE 'online' END, pause_reason='', updated_at=? WHERE id=?",
                            (now_str, sid),
                        )
                    conn.execute(
                        "INSERT INTO station_commands"
                        " (cmd_id, station_id, command, task_id, order_id, batch_id,"
                        "  payload_json, source, issued_by, status, ack_message,"
                        "  ttl_seconds, created_at, expires_at, acked_at)"
                        " VALUES (?,?,?,?,?,?,?,?,?,'pending','',?,?,?, '')",
                        (cmd_id, sid, cmd, task_id, order_id, batch_id,
                         payload_json, source, issued_by, ttl, now_str, exp_str),
                    )
                    row = conn.execute(
                        "SELECT * FROM station_commands WHERE cmd_id=?", (cmd_id,)
                    ).fetchone()
                    cmd_obj = _command_row_dict(row)
            conn.commit()
        except Exception:
            conn.rollback()
            raise
        finally:
            conn.close()
    except _Reject as rej:
        return _error(rej.code, rej.message)
    except sqlite3.Error as exc:
        print("  [STATION] command 失败 station=%s: %s: %s" % (sid, type(exc).__name__, exc))
        return _internal_error()
    return _api_ok(station_id=sid, duplicate=duplicate, command=cmd_obj)


def station_commands_get():
    """站点守护进程轮询拉取本站未过期的 pending 指令（只认设备 token）。"""
    try:
        resolved = _resolve_station({}, allow_admin=False)
        if isinstance(resolved, tuple):
            return resolved[0]
        sid = resolved["station_id"]
        limit = _parse_limit(request.args.get("limit"), 20, 50)
        now_str = _dep("now")()
        ensure_schema()
        conn = _dep("get_db")()
        try:
            conn.execute("BEGIN IMMEDIATE")
            _expire_stale_commands(conn, sid, now_str)
            cmds = _list_pending_commands(conn, sid, now_str, limit=limit)
            conn.commit()
        except Exception:
            conn.rollback()
            raise
        finally:
            conn.close()
    except _Reject as rej:
        return _error(rej.code, rej.message)
    except sqlite3.Error as exc:
        print("  [STATION] commands_get 失败 station=%s: %s: %s" % (sid, type(exc).__name__, exc))
        return _internal_error()
    return _api_ok(station_id=sid, commands=cmds, count=len(cmds))


def station_command_ack():
    """站点守护进程回执指令执行结果（只认设备 token；幂等）。"""
    try:
        body = _json_body()
        resolved = _resolve_station(body, allow_admin=False)
        if isinstance(resolved, tuple):
            return resolved[0]
        sid = resolved["station_id"]
        cmd_id = _clean_text(body.get("cmd_id"), "cmd_id", 128, required=True)
        ok_flag = body.get("ok")
        if type(ok_flag) is not bool:
            raise _Reject(P.ErrorCode.CODE_INVALID, "ok 必须是布尔值 true/false")
        ack_msg = _clean_text(body.get("message"), "message", _STATION_MAX_REASON) or ""
        now_str = _dep("now")()
        ensure_schema()
        conn = _dep("get_db")()
        try:
            conn.execute("BEGIN IMMEDIATE")
            row = conn.execute(
                "SELECT * FROM station_commands WHERE cmd_id=? AND station_id=?",
                (cmd_id, sid),
            ).fetchone()
            if row is None:
                raise _Reject(P.ErrorCode.CODE_INVALID, "未知指令 cmd_id: %s" % cmd_id)
            if row["status"] == "pending":
                new_status = "acked" if ok_flag else "rejected"
                conn.execute(
                    "UPDATE station_commands SET status=?, ack_message=?, acked_at=?"
                    " WHERE cmd_id=?",
                    (new_status, ack_msg, now_str, cmd_id),
                )
            row = conn.execute(
                "SELECT * FROM station_commands WHERE cmd_id=?", (cmd_id,)
            ).fetchone()
            cmd_obj = _command_row_dict(row)
            conn.commit()
        except Exception:
            conn.rollback()
            raise
        finally:
            conn.close()
    except _Reject as rej:
        return _error(rej.code, rej.message)
    except sqlite3.Error as exc:
        print("  [STATION] command_ack 失败 station=%s: %s: %s" % (sid, type(exc).__name__, exc))
        return _internal_error()
    return _api_ok(station_id=sid, command=cmd_obj)


def _current_task(conn, sid):
    row = conn.execute(
        "SELECT of.id AS task_id, of.order_id, of.file_name, of.stage, of.status,"
        " of.locked_at FROM order_files of"
        " WHERE of.status IN ('printing', 'accepted')"
        " AND COALESCE(of.operator_client,'')=? ORDER BY of.locked_at DESC, of.id DESC LIMIT 1",
        (sid,),
    ).fetchone()
    if row is None:
        return None
    return {
        "task_id": int(row["task_id"]), "order_id": int(row["order_id"]),
        "file_name": row["file_name"] or "", "stage": row["stage"] or "",
        "status": row["status"] or "", "locked_at": row["locked_at"] or "",
    }


def _run_transaction(payload, station_id):
    get_db = _dep("get_db")
    now = _dep("now")()
    conn = get_db()
    try:
        conn.execute("BEGIN IMMEDIATE")
        result = _apply_event(conn, payload, station_id, now)
        conn.commit()
        return result
    except Exception:
        try:
            conn.rollback()
        except sqlite3.Error:
            pass
        raise
    finally:
        conn.close()


# ---------------------------------------------------------------------------
# 事件应用（全部在一个事务里）
# ---------------------------------------------------------------------------

def _apply_event(conn, payload, station_id, now):
    kind = payload["t"]
    batch_id = payload["batch_id"]
    event_id = payload["id"]
    data = payload["data"]

    task_ids = _task_ids(payload)
    if kind in P.EVENT_REQUIRES_BATCH:
        if not task_ids:
            raise _Reject(P.ErrorCode.CODE_INVALID, "事件 %s 缺少整数 task_id" % kind)
        if not batch_id:
            raise _Reject(P.ErrorCode.CODE_INVALID, "事件 %s 必须带 batch_id" % kind)

    if not task_ids:
        # 站点级事件（station_state / station_fault / pickup_done）：只入账，不碰订单。
        return _apply_station_level(conn, payload, station_id, now, event_id)

    rows = [_load_task(conn, tid) for tid in task_ids]
    if any(r is None for r in rows):
        missing = [tid for tid, r in zip(task_ids, rows) if r is None]
        raise _Reject(P.ErrorCode.STATION_NOT_FOUND,
                      "未知任务/批次：order_files.id=%s 不存在" % (missing,))
    rows = [dict(r) for r in rows]

    if batch_id:
        for row in rows:
            bound = (row.get("batch_id") or "")
            if bound and bound != batch_id:
                raise _Reject(
                    P.ErrorCode.EXPIRED,
                    "任务 #%d 已绑定其它批次（batch 只允许领取一次）" % row["id"])
        _claim_batch(conn, station_id, batch_id, rows[0]["id"], rows[0]["order_id"], now)
        for row in rows:
            if not (row.get("batch_id") or ""):
                conn.execute(
                    "UPDATE order_files SET batch_id = ? WHERE id = ?"
                    " AND (batch_id IS NULL OR batch_id = '')",
                    (batch_id, row["id"]))
                row["batch_id"] = batch_id

    dedupe_key = _dedupe_key(station_id, kind, batch_id, task_ids, event_id)
    if dedupe_key:
        ins = conn.execute(
            "INSERT OR IGNORE INTO station_events (dedupe_key, event_id, station_id,"
            " batch_id, order_id, task_id, kind, fingerprint, outcome, stage_before,"
            " stage_after, created_at) VALUES (?,?,?,?,?,?,?,?,?,?,?,?)",
            (dedupe_key, event_id, station_id, batch_id, rows[0]["order_id"], task_ids[0],
             kind, payload_fingerprint(payload), "applied", rows[0]["stage"] or "", "", now),
        )
        if ins.rowcount == 0:
            return _duplicate_result(conn, station_id, kind, batch_id, task_ids)

    target = _TARGET_STAGE.get(kind)
    if target is not None:
        target_rank = P.stage_rank(target)
        for row in rows:
            current = row.get("stage") or ""
            current_rank = P.stage_rank(current)
            if target_rank < current_rank:
                raise _Reject(
                    P.ErrorCode.EXPIRED,
                    "stage 倒退被拒绝：任务 #%d 当前 %r（序号 %d）→ 目标 %r（序号 %d）"
                    % (row["id"], current, current_rank, target, target_rank))

    if kind == P.Event.START_PRINTING:
        _check_start_allowed(conn, rows)

    applied = False
    for row in rows:
        if kind == P.Event.START_PRINTING:
            applied = _do_start_printing(conn, row, station_id, now) or applied
        elif kind == P.Event.PASS1_DONE:
            applied = _do_pass1_done(conn, row, data, now) or applied
        elif kind == P.Event.PASS1_PROGRESS:
            applied = _do_pass1_progress(conn, row, data, now) or applied
        elif kind == P.Event.PASS2_START:
            applied = _do_stage(conn, row, P.Stage.PRINTING_PASS2) or applied
        elif kind == P.Event.PRINT_SUCCESS:
            applied = _do_print_success(conn, row, station_id, now) or applied
        elif kind == P.Event.PRINT_FAIL:
            applied = _do_print_fail(conn, row, data, now) or applied
        elif kind == P.Event.PRINT_KEEPALIVE:
            applied = _do_keepalive(conn, row, now) or applied
        # page_count_result 不在这里出现（task_ids 为空时会走站点级分支的情况不存在：
        # 它按 EVENT_REQUIRES_BATCH 需要 batch；有 task_id 时只入账不动订单）

    _finish_batch(conn, kind, batch_id, applied, now)

    if dedupe_key:
        conn.execute(
            "UPDATE station_events SET outcome=?, stage_after=?, task_id=? WHERE dedupe_key=?",
            ("applied" if applied else "ignored", _stage_of(conn, task_ids[0]), task_ids[0],
             dedupe_key),
        )

    for order_id in {row["order_id"] for row in rows}:
        _dep("refresh_order_status")(conn, order_id)

    first = _load_task(conn, task_ids[0])
    return {
        "duplicate": False,
        "applied": bool(applied),
        "event": kind,
        "task_id": task_ids[0],
        "task_ids": task_ids,
        "batch_id": batch_id,
        "order_id": first["order_id"] if first else rows[0]["order_id"],
        "stage": (first["stage"] if first else "") or "",
        "status": (first["status"] if first else "") or "",
    }


def _apply_station_level(conn, payload, station_id, now, event_id):
    """无 task 的站点事件：写事件账本；station_state 额外落站点状态（D1）。"""
    kind = payload["t"]
    data = payload["data"]
    dedupe_key = _dedupe_key(station_id, kind, payload["batch_id"], [], event_id)
    order_id = _as_int(data.get("order_id"), 0)
    applied = False
    if dedupe_key:
        ins = conn.execute(
            "INSERT OR IGNORE INTO station_events (dedupe_key, event_id, station_id,"
            " batch_id, order_id, task_id, kind, fingerprint, outcome, stage_before,"
            " stage_after, created_at) VALUES (?,?,?,?,?,?,?,?,?,?,?,?)",
            (dedupe_key, event_id, station_id, payload["batch_id"], order_id, 0, kind,
             payload_fingerprint(payload), "ignored", "", "", now),
        )
        if ins.rowcount == 0:
            return {
                "duplicate": True, "applied": False, "event": kind, "task_id": 0,
                "task_ids": [], "batch_id": payload["batch_id"], "order_id": order_id,
                "stage": "", "status": "",
            }
    if kind == P.Event.STATION_STATE:
        applied = _apply_station_state(conn, station_id, data, now)
        if dedupe_key:
            conn.execute("UPDATE station_events SET outcome=? WHERE dedupe_key=?",
                         ("applied" if applied else "ignored", dedupe_key))
    return {
        "duplicate": False, "applied": bool(applied), "event": kind, "task_id": 0,
        "task_ids": [], "batch_id": payload["batch_id"], "order_id": order_id,
        "stage": "", "status": "",
    }


def _apply_station_state(conn, station_id, data, now):
    """station_state：paused/暂停原因/排期/最近心跳落 stations；其余字段只入账。"""
    data = data if isinstance(data, dict) else {}
    paused = data.get("paused")
    if paused is not None and type(paused) is not bool:
        raise _Reject(P.ErrorCode.CODE_INVALID, "station_state.paused 必须是布尔值")
    reason = None
    if "reason" in data:
        reason = _clean_text(data.get("reason"), "station_state.reason",
                             _STATION_MAX_REASON) or ""
    schedule_json = _parse_schedule(data["schedule"]) if "schedule" in data else None
    # 恢复（paused=false）必须把暂停原因一并清掉；否则面板显示「在线 · 换硒鼓」自相矛盾。
    # 暂停（paused=true）不给原因时保留旧原因（宁可多留一条线索）。
    reason_for_update = "" if paused is False else reason
    row = _station_row(conn, station_id)
    if row is None:
        status = "paused" if paused is True else "offline"
        conn.execute(
            "INSERT INTO stations (id, name, status, pause_reason, schedule_json,"
            " capabilities_json, auto_start, last_seen, created_at, updated_at)"
            " VALUES (?,?,?,?,?,?,?,?,?,?)",
            (station_id, station_id, status, reason_for_update or "",
             schedule_json or "{}",
             _DEFAULT_CAPABILITIES_JSON, 1, now, now, now),
        )
        return True
    old_status = (row["status"] or "offline").strip() or "offline"
    status = old_status
    if paused is True:
        status = "paused"
    elif paused is False and old_status == "paused":
        status = "online"
    conn.execute(
        "UPDATE stations SET status=?, pause_reason=COALESCE(?, pause_reason),"
        " schedule_json=COALESCE(?, schedule_json), last_seen=?, updated_at=? WHERE id=?",
        (status, reason_for_update, schedule_json, now, now, station_id),
    )
    return True



def _duplicate_result(conn, station_id, kind, batch_id, task_ids):
    """重放：返回成功但不再产生任何副作用（设计 §7.5）。"""
    first = _load_task(conn, task_ids[0]) if task_ids else None
    return {
        "duplicate": True,
        "applied": False,
        "event": kind,
        "station_id": station_id,
        "task_id": task_ids[0] if task_ids else 0,
        "task_ids": list(task_ids),
        "batch_id": batch_id,
        "order_id": first["order_id"] if first else 0,
        "stage": (first["stage"] if first else "") or "",
        "status": (first["status"] if first else "") or "",
    }


# ---------------------------------------------------------------------------
# 单个事件的副作用
# ---------------------------------------------------------------------------

def _do_start_printing(conn, row, station_id, now):
    conn.execute(
        "UPDATE orders SET print_started_at = ? WHERE id = ?"
        " AND (print_started_at IS NULL OR print_started_at = '')",
        (now, row["order_id"]),
    )
    conn.execute(
        "UPDATE orders SET station_id = ? WHERE id = ?"
        " AND (station_id IS NULL OR station_id = '')",
        (station_id, row["order_id"]),
    )
    conn.execute(
        "UPDATE order_files SET status = 'printing', operator_client = ?, locked_at = ?,"
        " last_operator_client = ? WHERE id = ? AND status IN ('waiting', 'downloading', 'queued')",
        (station_id, now, station_id, row["id"]),
    )
    return _do_stage(conn, row, P.Stage.PRINTING_PASS1)


def _do_pass1_done(conn, row, data, now):
    expected = _as_non_negative_int(data.get("sheets_expected", data.get("expected")), 0)
    counted = _as_non_negative_int(data.get("sheets_counted", data.get("sheets")), 0)
    conn.execute(
        "UPDATE order_files SET stage = ?, pass1_done_at = ?, sheets_expected = ?,"
        " sheets_counted = ? WHERE id = ?",
        (P.Stage.AWAITING_FLIP, now,
         expected if expected else (row.get("sheets_expected") or 0),
         counted if counted else (row.get("sheets_counted") or 0), row["id"]),
    )
    conn.execute(
        "UPDATE station_batches SET sheets_expected = MAX(sheets_expected, ?),"
        " sheets_counted = MAX(sheets_counted, ?), updated_at = ?"
        " WHERE batch_id = ? AND batch_id <> ''",
        (expected, counted, now, row.get("batch_id") or ""),
    )
    return True


def _do_pass1_progress(conn, row, data, now):
    expected = _as_non_negative_int(data.get("sheets_expected", data.get("expected")), 0)
    counted = _as_non_negative_int(data.get("sheets_counted", data.get("counted")), 0)
    if not expected and not counted:
        return False
    conn.execute(
        "UPDATE order_files SET sheets_expected = MAX(sheets_expected, ?),"
        " sheets_counted = MAX(sheets_counted, ?) WHERE id = ?",
        (expected, counted, row["id"]),
    )
    conn.execute(
        "UPDATE station_batches SET sheets_expected = MAX(sheets_expected, ?),"
        " sheets_counted = MAX(sheets_counted, ?), updated_at = ?"
        " WHERE batch_id = ? AND batch_id <> ''",
        (expected, counted, now, row.get("batch_id") or ""),
    )
    return True


def _do_stage(conn, row, target):
    if (row.get("stage") or "") == target:
        return False
    conn.execute("UPDATE order_files SET stage = ? WHERE id = ? AND stage = ?",
                 (target, row["id"], row.get("stage") or ""))
    return True


def _do_keepalive(conn, row, now):
    cur = conn.execute(
        "UPDATE order_files SET locked_at = ? WHERE id = ? AND status IN ('printing', 'accepted')",
        (now, row["id"]),
    )
    return (cur.rowcount or 0) > 0


def _do_print_success(conn, row, station_id, now):
    prev = (row.get("status") or "").strip()
    # ① 与 app.on_print_success 同序：先清失败/取消留下的解释文案
    conn.execute(
        "UPDATE order_files SET reject_reason = '' WHERE id = ? AND status IN (?,?,?,?,?)",
        (row["id"],) + _SUCCESS_REASON_CLEAR,
    )
    # ② 设备最终裁决：覆盖一切状态（含 canceled/abandoned/rejected/failed/timeout）
    conn.execute(
        "UPDATE order_files SET status = 'sent', locked_at = '' WHERE id = ? AND status IN (%s)"
        % ",".join("?" * len(_SUCCESS_COVER_STATUSES)),
        (row["id"],) + _SUCCESS_COVER_STATUSES,
    )
    # ③ 设备把「失败/超时/取消/放弃/打回」翻成 sent ⇒ 订单级人工订正留痕一并清掉
    if prev in (("failed", _TIMEOUT_STATUS) + _NO_LONGER_PRINTABLE):
        conn.execute(
            "UPDATE orders SET manual_status_by = '', manual_status_at = '' WHERE id = ?",
            (row["order_id"],),
        )
    conn.execute(
        "UPDATE orders SET station_id = ? WHERE id = ?"
        " AND (station_id IS NULL OR station_id = '')",
        (station_id, row["order_id"]),
    )
    _do_stage(conn, row, P.Stage.PRINTED)
    return True


def _do_print_fail(conn, row, data, now):
    reason = "打印失败: " + str(data.get("code") or data.get("message") or "未知错误")
    cur = conn.execute(
        "UPDATE order_files SET status = 'failed', locked_at = '', reject_reason = ?"
        " WHERE id = ? AND status IN (%s)" % ",".join("?" * len(_FAIL_COVER_STATUSES)),
        (reason[:200], row["id"]) + _FAIL_COVER_STATUSES,
    )
    return (cur.rowcount or 0) > 0


def _check_start_allowed(conn, rows):
    for row in rows:
        o = conn.execute("SELECT status FROM orders WHERE id = ?", (row["order_id"],)).fetchone()
        if o and (o["status"] or "") in _NO_LONGER_PRINTABLE:
            raise _Reject(P.ErrorCode.CANCEL_AFTER_PAPER,
                          "订单 #%d 已%s，拒绝开始打印" % (row["order_id"], o["status"]))


# ---------------------------------------------------------------------------
# 批次账本 / 查询 / 去重键
# ---------------------------------------------------------------------------

def _claim_batch(conn, station_id, batch_id, task_id, order_id, now):
    row = conn.execute("SELECT station_id FROM station_batches WHERE batch_id = ?",
                       (batch_id,)).fetchone()
    if row is None:
        # batch_id 是主键：一个批次只允许被一个站点领取（重复领取在这里被唯一键挡住）
        conn.execute(
            "INSERT OR IGNORE INTO station_batches (batch_id, station_id, task_id, order_id,"
            " stage, created_at, updated_at) VALUES (?,?,?,?,?,?,?)",
            (batch_id, station_id, task_id, order_id or 0, P.BatchStage.PLANNED, now, now),
        )
        return
    if (row["station_id"] or "") != station_id:
        raise _Reject(P.ErrorCode.EXPIRED, "批次 %s 已被其它站点领取" % batch_id)


def _finish_batch(conn, kind, batch_id, applied, now):
    target = _BATCH_STAGE_FOR_EVENT.get(kind)
    if not batch_id or target is None or not applied:
        return
    row = conn.execute("SELECT stage FROM station_batches WHERE batch_id = ?",
                       (batch_id,)).fetchone()
    if row is None:
        return
    current = row["stage"] or P.BatchStage.PLANNED
    if current in P.BATCH_TERMINAL_STAGES:
        return
    if _BATCH_RANK.get(target, 0) < _BATCH_RANK.get(current, 0):
        return
    conn.execute("UPDATE station_batches SET stage = ?, updated_at = ? WHERE batch_id = ?",
                 (target, now, batch_id))
    if kind == P.Event.PRINT_SUCCESS:
        conn.execute(
            "UPDATE station_batches SET printed_at = ?, updated_at = ?"
            " WHERE batch_id = ? AND (printed_at IS NULL OR printed_at = '')",
            (now, now, batch_id),
        )


def _dedupe_key(station_id, kind, batch_id, task_ids, event_id):
    """去重键：批次级一次性事件按 (station,batch,kind,任务组)；其余按 event id。

    返回 None = 不做去重（keepalive / pass1_progress 这类周期性事件，每次都要刷新，
    不能因为内容相同就被当成重放）。
    """
    if kind in _BATCH_ONCE_EVENTS and batch_id:
        sig = ",".join(str(t) for t in sorted(task_ids)) if task_ids else "-"
        return "batch:%s:%s:%s:%s" % (station_id, batch_id, kind, sig)
    if event_id:
        return "evt:%s:%s" % (station_id, event_id)
    return None


def _task_ids(payload):
    """从 data.task_id / data.task_ids 提取整数任务号（顺序去重）。"""
    data = payload["data"]
    raw = data.get("task_id")
    if raw is None and isinstance(data.get("task_ids"), (list, tuple)):
        raw = list(data.get("task_ids"))
    elif raw is not None and isinstance(data.get("task_ids"), (list, tuple)):
        raw = list(data.get("task_ids")) + [raw]
    if raw is None:
        return []
    if not isinstance(raw, (list, tuple)):
        raw = [raw]
    out = []
    for item in raw:
        tid = _as_int(item, 0)
        if tid > 0 and tid not in out:
            out.append(tid)
    return out


def _load_task(conn, task_id):
    return conn.execute(
        "SELECT id, order_id, status, stage, batch_id, sheets_expected, sheets_counted"
        " FROM order_files WHERE id = ?", (task_id,)).fetchone()


def _stage_of(conn, task_id):
    row = conn.execute("SELECT stage FROM order_files WHERE id = ?", (task_id,)).fetchone()
    return (row["stage"] if row else "") or ""


def payload_fingerprint(payload):
    """事件内容指纹（去重账本留痕用；不是 protocol.payload_fingerprint）。

    站点侧的 build_push 由 protocol.Message 自动补 message_id，线上 id 恒有值；
    这里保留指纹只用于账本追溯（以及给手工拼包、漏填 id 的旧客户端做兜底排查）。
    """
    return P.payload_fingerprint({
        "t": payload.get("t"),
        "batch_id": payload.get("batch_id"),
        "station_id": payload.get("station_id"),
        "data": payload.get("data") or {},
    })


def _as_int(value, default=0):
    try:
        if isinstance(value, bool):
            return default
        return int(value)
    except (TypeError, ValueError):
        return default


def _as_non_negative_int(value, default=0):
    num = _as_int(value, default)
    return num if num > 0 else default
