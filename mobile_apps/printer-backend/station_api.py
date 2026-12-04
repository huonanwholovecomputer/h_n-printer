"""常驻打印终端（station）云端事件通道 —— T2 增量模块（只新增，不改既有行为）。

端点
----
``POST /api/station/event``（= 站点 config 的 ``event_path``，见
``local_print_tool/station/config.py``；可用 ``STATION_EVENT_PATH`` 常量对照）
请求头：``X-Station-API: 1`` + ``X-Printer-Token: <token>``（T3 的 ``cloud_link`` 两个都发）
请求体：``protocol.encode()`` 的 JSON 信封（``v/kind/t/id/ts/batch_id/station_id/data``）
响应：``{success:true, duplicate, applied, event, task_id, batch_id, stage, status}``；
失败：``{success:false, code, message}``，HTTP 码由 ``station_protocol.http_status_for`` 决定
（TOKEN_INVALID→403、STATION_NOT_FOUND→404、CODE_INVALID→400、EXPIRED/CANCEL_AFTER_PAPER→409）。

落库（全部为**新增**表/列，迁移幂等，不改既有表结构语义）
------------------------------------------------------
``station_events``   去重账本：``dedupe_key UNIQUE`` ⇒ 同一事件跨进程/重启只生效一次。
``station_batches``  批次 ↔ 站点/任务绑定：一个 batch 只能被一个站点的一个任务领取。
``order_files``      新增 ``stage`` / ``batch_id`` / ``pass1_done_at`` / ``sheets_expected`` /
                     ``sheets_counted``（设计 §10.2）。
``orders``           新增 ``station_id``（追溯用）。

事务：一个事件 = 一个 ``BEGIN IMMEDIATE`` 事务（查重 / stage 单调守卫 / 状态写入 / 账本
全部在内），异常整体回滚 —— 被拒绝的事件不留任何行。既有
``/api/pull_queued_orders`` 及其余路由一行未改。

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
· ``page_count_result`` / ``station_state`` / ``station_fault`` / ``pickup_done`` 只入账
  不产生订单副作用（T3 dry-run 不发；page_count 的价格重算属于既有分析链路，别在这里另算）。
"""

from __future__ import annotations

import sqlite3
import threading
import time

from flask import jsonify, request

import station_protocol as P

# 端点路径：与 local_print_tool/station/config.py 的 DEFAULT event_path 一致。
# 站点侧若改 config.event_path，这里要同步（verify_station_api.py 会断言这个默认值）。
STATION_EVENT_PATH = "/api/station/event"
STATION_ENDPOINT_NAME = "station_event"
STATION_API_HEADER = "X-Station-API"

# 一次事件只允许一个事务；BEGIN IMMEDIATE 抢写锁，跨进程去重靠 station_events.dedupe_key。
_DEPS = {}
_STATE = {"registered": False, "schema_ready": False}
_LOCK = threading.Lock()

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
    """把站点事件端点挂到既有 Flask app 上；重复调用安全。

    deps 需要的键：get_db / authenticate_printer / get_printer_token / load_devices /
    refresh_order_status / now。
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
        if STATION_ENDPOINT_NAME in app.view_functions:
            _STATE["registered"] = True
            return False
        app.add_url_rule(STATION_EVENT_PATH, endpoint=STATION_ENDPOINT_NAME,
                         view_func=station_event, methods=["POST"])
        _STATE["registered"] = True
    return True


def _dep(name):
    fn = _DEPS.get(name)
    if fn is None:
        raise RuntimeError("station_api 未注册：缺少依赖 %s（app.py 末尾的注册段没执行？）" % name)
    return fn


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
    """无 task 的站点事件：只写事件账本，不改订单/文件。"""
    kind = payload["t"]
    data = payload["data"]
    dedupe_key = _dedupe_key(station_id, kind, payload["batch_id"], [], event_id)
    order_id = _as_int(data.get("order_id"), 0)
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
    return {
        "duplicate": False, "applied": False, "event": kind, "task_id": 0,
        "task_ids": [], "batch_id": payload["batch_id"], "order_id": order_id,
        "stage": "", "status": "",
    }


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
