#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""站点 outbox 真实失败重放（T5）：HTTP 500 / 真实超时下的「不丢不重」。

跑法（仓库根目录，PowerShell）::

    $env:PYTHONPATH=''; $env:PYTHONIOENCODING='utf-8'
    C:\\Users\\Administrator\\AppData\\Local\\Programs\\Python\\Python312\\python.exe `
        other/tests/verify_station_outbox_failure.py

    ... --keep      # 保留 %TEMP% 现场（默认跑完删除）
    ... --mutate    # 改坏自证：临时改 cloud_link.py，跑完 finally 恢复并核 SHA256；期望 exit 1

判定：退出码 0 = 全绿；任何一条断言失败 = 1。

被测对象（**实现代码本身**，不复制、不 mock）
------------------------------------------------
* ``local_print_tool/station/{job_runner,cloud_link,ledger}.py`` + 真实 CLI
  ``python -m local_print_tool.station --once``（每轮都是新解释器 = 真实进程重启）；
* ``mobile_apps/printer-backend/station_api.py`` 的**真实事件应用**：本脚本用最小 Flask 宿主
  调 ``register_station_api(app, deps)`` 挂上去，deps（get_db/认证/refresh_order_status/now）
  是桩 —— 因此「按 event_id 去重、duplicate=true 不再改 stage、事务回滚」都是真代码在跑；
* 拉单端点是桩（按用例要求「拉单正常」且返回哪些任务可确定性控制）。

服务端故障脚本（事件端点，按第 n 次 POST）
------------------------------------------
#1 → HTTP 500；#2 → HTTP 500；#3 → sleep 2.0s（> 站点 HTTP 超时 1.0s）后 503；#4 → 真实 apply 200。
超时是**真的 socket 超时**（服务端在客户端超时之后才写响应），不是伪造的状态码。

场景
----
A. 主场景（1 单）：500 → 500 → 真实超时 → 200；断言不丢单（outbox pending、attempts、退避）、
   账本不回滚、恢复后只 apply 一次、stage 只前进一次、不重复入队。
B. 加分（1 单）：服务端已 apply 但客户端在 ``mark_outbox_sent`` 之前被 **真实 kill -9**
   （驱动进程在 transport 拿到响应后 ``os._exit(9)``）→ 重启补发同一 event_id →
   服务端 duplicate=true、不重复记账、printed_at 不变。
C. FIFO（2 单）：队首一直失败时队尾一次都不许被发送；恢复后严格按 seq 顺序补发。

规矩：只写本文件（+ %TEMP% 临时目录，跑完清理）；不改实现；不 commit；不连生产；不真机出纸。
"""

from __future__ import annotations

import argparse
import hashlib
import json
import os
import shutil
import sqlite3
import subprocess
import sys
import tempfile
import threading
import time
import traceback
import urllib.request
from pathlib import Path

REPO = Path(__file__).resolve().parents[2]
SCRIPT = Path(__file__).resolve()
BACKEND_DIR = REPO / "mobile_apps" / "printer-backend"

STATION_ID = "STATION-OUTBOX-01"
TOKEN = "outbox-failure-token-0001"
PULL_PATH = "/api/pull_queued_orders"
EVENT_PATH = "/api/station/event"

# 站点 HTTP 超时（config.http_timeout_seconds）与「注入超时」时服务端要睡的时长。
# 必须满足 SERVER_SLEEP 明显大于 HTTP_TIMEOUT，否则客户端会等到 503 而不是真超时。
HTTP_TIMEOUT = 1.0
SERVER_SLEEP = 2.0

# 站点配置允许的退避表（protocol.HTTP_RETRY.delays=(1,3,6,12,24)）：第 n 次失败后等 delays[n-1]
RETRY_DELAYS = (1.0, 3.0, 6.0, 12.0, 24.0)

RESULTS = []
STARTED = 0.0


# ---------------------------------------------------------------------------
# 断言 / 证据
# ---------------------------------------------------------------------------

def check(name, cond, detail=""):
    """记录并打印一条断言；detail 只在失败时打印，便于收藏现场。"""
    ok = bool(cond)
    RESULTS.append((ok, name, str(detail)))
    line = "  [%s] %s" % ("PASS" if ok else "FAIL", name)
    if detail and not ok:
        line += "\n         ← %s" % (detail,)
    print(line)
    return ok


def section(title):
    print("\n== %s ==" % (title,))


def evidence(label, payload):
    try:
        text = json.dumps(payload, ensure_ascii=False, default=str)
    except (TypeError, ValueError):
        text = repr(payload)
    print("  [EVIDENCE] %s: %s" % (label, text))


def sha256_bytes(data):
    return hashlib.sha256(data).hexdigest()


def sha256_file(path):
    return sha256_bytes(Path(path).read_bytes())


def workspace_digest():
    """本任务不许改的实现文件整体指纹（变异前后唯一判据）。"""
    files = [
        BACKEND_DIR / "station_api.py",
        BACKEND_DIR / "station_protocol.py",
        REPO / "local_print_tool" / "station" / "cloud_link.py",
        REPO / "local_print_tool" / "station" / "ledger.py",
        REPO / "local_print_tool" / "station" / "job_runner.py",
        REPO / "local_print_tool" / "station" / "config.py",
        REPO / "local_print_tool" / "station" / "__main__.py",
    ]
    lines = ["%s  %s" % (sha256_file(p), p.relative_to(REPO).as_posix()) for p in files]
    return sha256_bytes("\n".join(lines).encode("utf-8")), lines


def safe_query(db_path, sql, params=()):
    """只读查询；表不存在等异常折成 error 文本，不炸脚本。"""
    try:
        conn = sqlite3.connect(str(db_path), timeout=30)
        conn.row_factory = sqlite3.Row
        try:
            conn.execute("PRAGMA busy_timeout=30000")
            return [dict(row) for row in conn.execute(sql, params).fetchall()], ""
        finally:
            conn.close()
    except Exception as exc:  # noqa: BLE001 - 断言失败要能继续收集证据
        return [], "%s: %s" % (type(exc).__name__, exc)


def one(rows):
    return rows[0] if rows else None


def child_env():
    env = os.environ.copy()
    for key in list(env.keys()):
        if key.upper() in {"PYTHONPATH", "PYTHONSTARTUP", "PYTHONHOME", "HN_CONFIG_PATH"}:
            env.pop(key, None)
    env["PYTHONPATH"] = str(REPO)
    env["PYTHONUTF8"] = "1"
    env["PYTHONIOENCODING"] = "utf-8"
    env["PYTHONDONTWRITEBYTECODE"] = "1"
    return env


def write_config(path, port, data_dir, *, max_tasks=1):
    config = {
        "station_id": STATION_ID,
        "station_name": "outbox failure station",
        "api_url": "http://127.0.0.1:%d" % port,
        "token": TOKEN,
        "dry_run": True,
        "data_dir": str(data_dir),
        "poll_interval_seconds": 0.05,
        "http_timeout_seconds": HTTP_TIMEOUT,
        "max_tasks_per_poll": max_tasks,
        "pull_path": PULL_PATH,
        "event_path": EVENT_PATH,
        "allow_remote": False,
        "log_level": "INFO",
    }
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(json.dumps(config, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    return config


# ---------------------------------------------------------------------------
# 桩服务端：真实 station_api + 故障注入中间层
# ---------------------------------------------------------------------------

class _State(object):
    """服务端状态（与 Flask 同进程，测试线程直接读，不需要 IPC）。"""

    def __init__(self):
        self.db_path = ""
        self.event_plan = []      # 依次消费："500" / "timeout" / "ok（默认）"
        self.event_calls = []     # 每次事件 POST 的记录
        self.requests = []        # [(method, path)]
        self.server_sleep = SERVER_SLEEP


STATE = _State()

_SCHEMA = """
CREATE TABLE IF NOT EXISTS orders (
    id                INTEGER PRIMARY KEY AUTOINCREMENT,
    status            TEXT NOT NULL DEFAULT 'queued',
    print_started_at  TEXT NOT NULL DEFAULT '',
    station_id        TEXT NOT NULL DEFAULT '',
    manual_status_by  TEXT NOT NULL DEFAULT '',
    manual_status_at  TEXT NOT NULL DEFAULT '',
    order_number      TEXT NOT NULL DEFAULT '',
    created_at        TEXT NOT NULL DEFAULT ''
);
CREATE TABLE IF NOT EXISTS order_files (
    id                   INTEGER PRIMARY KEY AUTOINCREMENT,
    order_id             INTEGER NOT NULL,
    status               TEXT NOT NULL DEFAULT 'queued',
    stage                TEXT NOT NULL DEFAULT '',
    batch_id             TEXT NOT NULL DEFAULT '',
    pass1_done_at        TEXT NOT NULL DEFAULT '',
    sheets_expected      INTEGER NOT NULL DEFAULT 0,
    sheets_counted       INTEGER NOT NULL DEFAULT 0,
    locked_at            TEXT NOT NULL DEFAULT '',
    operator_client      TEXT NOT NULL DEFAULT '',
    last_operator_client TEXT NOT NULL DEFAULT '',
    reject_reason        TEXT NOT NULL DEFAULT '',
    file_id              TEXT NOT NULL DEFAULT '',
    file_name            TEXT NOT NULL DEFAULT '',
    page_count           INTEGER NOT NULL DEFAULT 1,
    copies               INTEGER NOT NULL DEFAULT 1,
    duplex               TEXT NOT NULL DEFAULT 'off',
    created_at           TEXT NOT NULL DEFAULT ''
);
"""


def db_connect():
    """每请求一条连接（autocommit；station_api 自己 BEGIN IMMEDIATE）。"""
    conn = sqlite3.connect(STATE.db_path, timeout=30.0, isolation_level=None)
    conn.row_factory = sqlite3.Row
    conn.execute("PRAGMA busy_timeout=30000")
    return conn


def init_db(path):
    conn = sqlite3.connect(str(path), timeout=30)
    try:
        conn.executescript(_SCHEMA)
        conn.commit()
    finally:
        conn.close()


def seed_task(order_number, file_name, *, page_count=1):
    """在**服务端真库**里 seed 一条排队任务；返回 {order_id, task_id}。"""
    stamp = time.strftime("%Y-%m-%d %H:%M:%S")
    conn = db_connect()
    try:
        conn.execute("BEGIN IMMEDIATE")
        cur = conn.execute(
            "INSERT INTO orders(status, order_number, created_at) VALUES('queued',?,?)",
            (order_number, stamp),
        )
        order_id = int(cur.lastrowid)
        cur = conn.execute(
            "INSERT INTO order_files(order_id, status, file_name, page_count, copies,"
            " duplex, created_at) VALUES(?, 'queued', ?, ?, 1, 'off', ?)",
            (order_id, file_name, page_count, stamp),
        )
        task_id = int(cur.lastrowid)
        conn.execute("COMMIT")
        return {"order_id": order_id, "task_id": task_id}
    finally:
        conn.close()


def _json_response(flask, status, payload):
    resp = flask.jsonify(payload)
    resp.status_code = status
    return resp


def build_app():
    """最小 Flask 宿主 + station_api 真实应用逻辑 + 故障注入。"""
    if str(BACKEND_DIR) not in sys.path:
        sys.path.insert(0, str(BACKEND_DIR))
    import flask

    import station_api  # noqa: E402 - 依赖上一步的 sys.path

    app = flask.Flask("station-outbox-verify")
    app.config["PROPAGATE_EXCEPTIONS"] = False

    # ---- deps：这些是「宿主替身」，不是被测逻辑 ----
    def get_db():
        return db_connect()

    def now_text():
        return time.strftime("%Y-%m-%d %H:%M:%S")

    def get_printer_token():
        return flask.request.headers.get("X-Printer-Token", "")

    def authenticate_printer(token):
        if token and token == TOKEN:
            return {"client_id": STATION_ID, "scopes": ["print", "admin"], "legacy": False}
        return None

    def load_devices():
        return {STATION_ID: {"client_id": STATION_ID, "device_name": "outbox verify",
                             "scopes": ["print", "admin"]}}

    def refresh_order_status(conn, order_id):
        """app.py 的通知函数替身：全部任务 printed ⇒ 订单 sent（只影响订单级状态断言）。"""
        rows = conn.execute(
            "SELECT stage FROM order_files WHERE order_id = ?", (order_id,)
        ).fetchall()
        if rows and all((row["stage"] or "") == "printed" for row in rows):
            conn.execute("UPDATE orders SET status = 'sent' WHERE id = ?", (order_id,))

    station_api.register_station_api(app, {
        "get_db": get_db,
        "now": now_text,
        "get_printer_token": get_printer_token,
        "authenticate_printer": authenticate_printer,
        "load_devices": load_devices,
        "refresh_order_status": refresh_order_status,
    })

    # ---- 请求计数（A4「不再产生任何事件请求」要用） ----
    @app.before_request
    def _count_request():
        STATE.requests.append((flask.request.method, flask.request.path))

    # ---- 故障注入：吃在 station_api 前面，命中就短路（不落库） ----
    @app.before_request
    def _fault_gate():
        if flask.request.method != "POST" or flask.request.path != EVENT_PATH:
            return None
        action = STATE.event_plan.pop(0) if STATE.event_plan else "ok"
        record = {
            "n": len(STATE.event_calls) + 1,
            "action": action,
            "t0": time.time(),
            "event_id": "",
            "batch_id": "",
            "status": None,
            "body": None,
        }
        STATE.event_calls.append(record)
        flask.g.record = record
        try:  # 事件 id / batch_id 只用于旁证（解不出来也不影响注入）
            payload = json.loads(flask.request.get_data(cache=True).decode("utf-8"))
            record["event_id"] = str(payload.get("id") or "")
            record["batch_id"] = str(payload.get("batch_id") or "")
        except Exception:  # noqa: BLE001 - 旁证失败不改变注入结果
            pass
        if action == "500":
            return _json_response(flask, 500, {
                "success": False, "code": "INJECTED_500",
                "message": "注入：事件端点第 %d 次返回 500" % record["n"],
            })
        if action == "timeout":
            # 真睡过客户端超时之后再写响应：客户端拿到的是 socket 超时，不是 503。
            time.sleep(STATE.server_sleep)
            return _json_response(flask, 503, {
                "success": False, "code": "INJECTED_TIMEOUT",
                "message": "注入：服务端处理超过客户端超时",
            })
        return None

    @app.after_request
    def _record_response(resp):
        record = getattr(flask.g, "record", None)
        if record is not None:
            record["status"] = int(resp.status_code)
            record["elapsed"] = round(time.time() - record["t0"], 3)
            try:
                record["body"] = resp.get_data(as_text=True)[:800]
            except Exception:  # noqa: BLE001
                record["body"] = ""
        return resp

    # ---- 拉单：桩（要求「拉单正常」，且返回哪些任务可确定性控制） ----
    @app.get(PULL_PATH)
    def pull_queued_orders():
        if flask.request.headers.get("X-Printer-Token", "") != TOKEN:
            return _json_response(flask, 403, {"success": False, "code": "TOKEN_INVALID",
                                               "message": "token 无效"})
        try:
            limit = int(flask.request.args.get("limit", "1"))
        except ValueError:
            limit = 1
        limit = max(1, min(limit, 100))
        conn = db_connect()
        try:
            rows = conn.execute(
                "SELECT id, order_id, status, stage, file_name, page_count, copies, duplex"
                " FROM order_files WHERE stage <> 'printed' ORDER BY id ASC LIMIT ?",
                (limit,),
            ).fetchall()
            orders = []
            for row in rows:
                orders.append({
                    "task_id": int(row["id"]),
                    "order_id": int(row["order_id"]),
                    "order_number": "ORD-%d" % int(row["order_id"]),
                    "file_id": "",
                    "file_name": row["file_name"],
                    "page_count": int(row["page_count"] or 1),
                    "copies": int(row["copies"] or 1),
                    "duplex": row["duplex"] or "off",
                    "download_url": "",
                })
        finally:
            conn.close()
        return flask.jsonify({"success": True, "take_orders": True, "orders": orders})

    return app


class StubServer(object):
    """wsgiref 多线程宿主（注入超时会占住一个线程，不能单线程）。"""

    def __init__(self, app):
        from socketserver import ThreadingMixIn
        from wsgiref.simple_server import WSGIRequestHandler, WSGIServer, make_server

        class _Handler(WSGIRequestHandler):
            def log_message(self, fmt, *args):  # 逐请求日志噪声太大，静音
                pass

        class _Server(ThreadingMixIn, WSGIServer):
            daemon_threads = True
            allow_reuse_address = True

        self.httpd = make_server("127.0.0.1", 0, app, server_class=_Server,
                                 handler_class=_Handler)
        self.port = int(self.httpd.server_address[1])
        self.thread = threading.Thread(
            target=self.httpd.serve_forever, kwargs={"poll_interval": 0.1}, daemon=True
        )

    def start(self):
        self.thread.start()
        return self.port

    def stop(self):
        try:
            self.httpd.shutdown()
        finally:
            self.httpd.server_close()
            self.thread.join(5.0)


# ---------------------------------------------------------------------------
# 站点侧运行
# ---------------------------------------------------------------------------

def run_cli(config_path, timeout=90.0):
    cmd = [sys.executable, "-m", "local_print_tool.station",
           "--config", str(config_path), "--once", "--dry-run"]
    t0 = time.time()
    try:
        proc = subprocess.run(
            cmd, cwd=str(REPO), env=child_env(), stdin=subprocess.DEVNULL,
            stdout=subprocess.PIPE, stderr=subprocess.PIPE, timeout=timeout,
        )
    except subprocess.TimeoutExpired as exc:
        return {"rc": "TIMEOUT", "summary": {}, "secs": time.time() - t0,
                "out": (exc.stdout or b"").decode("utf-8", "replace")[-1500:],
                "err": (exc.stderr or b"").decode("utf-8", "replace")[-2500:]}
    out = proc.stdout.decode("utf-8", "replace")
    err = proc.stderr.decode("utf-8", "replace")
    summary = {}
    idx = out.find("{")
    if idx >= 0:
        try:
            summary = json.loads(out[idx:])
        except ValueError:
            summary = {"_parse_error": out[-800:]}
    else:
        summary = {"_parse_error": out[-800:]}
    return {"rc": proc.returncode, "summary": summary, "secs": time.time() - t0,
            "out": out, "err": err}


def run_kill_driver(config_path, timeout=90.0):
    """起一个真实站点进程，在事件响应到手后 os._exit(9)（= 死在 mark_outbox_sent 之前）。"""
    driver = r'''
import os, sys
from local_print_tool.station.config import StationConfig
from local_print_tool.station.cloud_link import CloudLink, HttpTransport
from local_print_tool.station.job_runner import StationRunner
from local_print_tool.station.ledger import Ledger

class KillAfterEvent(HttpTransport):
    """服务端已经 200 apply 之后、CloudLink.mark_outbox_sent 之前杀掉进程。"""
    def request(self, method, url, **kwargs):
        response = super().request(method, url, **kwargs)
        if str(method).upper() == "POST":
            sys.stderr.write("KILL_AFTER_EVENT_APPLIED\n")
            sys.stderr.flush()
            os._exit(9)
        return response

cfg = StationConfig.load(sys.argv[1])
ledger = Ledger(cfg.ledger_path, station_id=cfg.station_id)
cloud = CloudLink(cfg, ledger, transport=KillAfterEvent(timeout=cfg.http_timeout_seconds))
try:
    summary = StationRunner(cfg, ledger, cloud).run_once(flush_force=True)
    print("DRIVER_NOT_KILLED %r" % (summary.as_dict(),))
finally:
    cloud.close()
    ledger.close()
'''
    cmd = [sys.executable, "-c", driver, str(config_path)]
    t0 = time.time()
    proc = subprocess.run(
        cmd, cwd=str(REPO), env=child_env(), stdin=subprocess.DEVNULL,
        stdout=subprocess.PIPE, stderr=subprocess.PIPE, timeout=timeout,
    )
    return {
        "rc": proc.returncode,
        "out": proc.stdout.decode("utf-8", "replace"),
        "err": proc.stderr.decode("utf-8", "replace"),
        "secs": time.time() - t0,
    }


def reset_plan(*actions):
    STATE.event_plan = list(actions)


def wait_event_settled(index, timeout=6.0):
    """等某次事件请求的响应真正写完（注入超时那次要比客户端晚 ~1s 才落 status）。"""
    deadline = time.time() + timeout
    while time.time() < deadline:
        if index < len(STATE.event_calls) and STATE.event_calls[index].get("status") is not None:
            return True
        time.sleep(0.02)
    return False


def post_event_raw(payload_text):
    """手工把账本里的 payload 原样重发一次（用来验真实幂等响应）。"""
    body = payload_text.encode("utf-8")
    url = "http://127.0.0.1:%d%s" % (STATE.port, EVENT_PATH)
    req = urllib.request.Request(
        url, data=body, method="POST",
        headers={
            "Content-Type": "application/json; charset=utf-8",
            "Accept": "application/json",
            "X-Station-API": "1",
            "X-Printer-Token": TOKEN,
            "X-Station-Id": STATION_ID,
        },
    )
    opener = urllib.request.build_opener(urllib.request.ProxyHandler({}))
    with opener.open(req, timeout=10.0) as resp:
        return int(resp.status), json.loads(resp.read().decode("utf-8"))


def ledger_snapshot(ledger_path):
    outbox, err1 = safe_query(
        ledger_path,
        "SELECT seq, event_id, batch_id, event_type, payload, attempts, sent_at,"
        " next_attempt_at, last_error FROM outbox ORDER BY seq ASC",
    )
    batches, err2 = safe_query(
        ledger_path,
        "SELECT batch_id, stage, expected_sheets, counted_sheets, page_count, dryrun_path,"
        " created_at, updated_at FROM batches ORDER BY created_at ASC",
    )
    return {"outbox": outbox, "batches": batches, "errors": [err1, err2]}


def server_task(task_id):
    rows, err = safe_query(
        STATE.db_path,
        "SELECT id, order_id, status, stage, batch_id, sheets_expected, sheets_counted,"
        " locked_at, operator_client, last_operator_client FROM order_files WHERE id = ?",
        (task_id,),
    )
    return one(rows), err


def server_events(batch_id=None):
    if batch_id:
        return safe_query(
            STATE.db_path,
            "SELECT event_id, station_id, batch_id, task_id, order_id, kind, outcome,"
            " stage_before, stage_after FROM station_events WHERE batch_id = ? ORDER BY id",
            (batch_id,),
        )
    return safe_query(
        STATE.db_path,
        "SELECT event_id, station_id, batch_id, task_id, order_id, kind, outcome,"
        " stage_before, stage_after FROM station_events ORDER BY id",
    )


def batch_row(batch_id):
    rows, err = safe_query(
        STATE.db_path,
        "SELECT batch_id, station_id, task_id, order_id, stage, printed_at, created_at,"
        " updated_at FROM station_batches WHERE batch_id = ?",
        (batch_id,),
    )
    return one(rows), err


def order_status(order_id):
    rows, err = safe_query(STATE.db_path, "SELECT status FROM orders WHERE id = ?", (order_id,))
    return (one(rows) or {}).get("status", ""), err


def pdf_report(data_dir):
    dryrun = Path(data_dir) / "dryrun"
    if not dryrun.is_dir():
        return []
    report = []
    for path in sorted(dryrun.glob("*.pdf")):
        data = path.read_bytes()
        report.append({
            "name": path.name,
            "size": len(data),
            "sha256": sha256_bytes(data),
            "pdf": data.startswith(b"%PDF-") and b"%%EOF" in data,
        })
    return report


# ---------------------------------------------------------------------------
# 场景 A：主场景（1 单）—— 500 / 500 / 真实超时 / 200
# ---------------------------------------------------------------------------

def scenario_a(work, port):
    section("场景 A：HTTP 500 ×2 → 真实超时 ×1 → 200（1 单，3 次进程重启）")
    data_dir = work / "a_data"
    config_path = work / "a_config.json"
    write_config(config_path, port, data_dir, max_tasks=1)
    task = seed_task("A-ORDER-01", "A-测试单.pdf")
    evidence("A.seed", task)

    # ---- 第 1 轮：打印 + 首次回报 500 ----
    reset_plan("500", "500", "timeout")
    run1 = run_cli(config_path)
    s1 = run1["summary"]
    evidence("A.run1", {"rc": run1["rc"], "secs": round(run1["secs"], 2), "summary": s1})
    led1 = ledger_snapshot(Path(data_dir) / "station_ledger.sqlite3")
    out1 = led1["outbox"]
    row1 = one(out1)
    now = time.time()
    check("A1 第1轮 exit 0、printed=1、reported=false（回报失败不许假装成功）",
          run1["rc"] == 0 and s1.get("printed") == 1 and s1.get("reports_pending") == 1
          and (s1.get("outcomes") or [{}])[0].get("reported") is False,
          "rc=%s summary=%r" % (run1["rc"], s1))
    check("A1 事件已落 outbox：1 条 print_success、pending、attempts>=1、next_attempt_at 在退避窗口内",
          len(out1) == 1 and row1.get("event_type") == "print_success"
          and float(row1.get("sent_at") or 0) == 0 and int(row1.get("attempts") or 0) >= 1
          and (now + 0.2) <= float(row1.get("next_attempt_at") or 0) <= (now + 2.0)
          and "HTTP 500" in (row1.get("last_error") or ""),
          "outbox=%r err=%r" % (out1, led1["errors"]))
    check("A1 账本不回滚：批次仍 DONE（同事务）、page_count=1、counted_sheets=1、dryrun_path 指向 PDF",
          len(led1["batches"]) == 1 and led1["batches"][0].get("stage") == "done"
          and led1["batches"][0].get("page_count") == 1
          and led1["batches"][0].get("counted_sheets") == 1
          and Path(led1["batches"][0].get("dryrun_path") or "").is_file(),
          "batches=%r err=%r" % (led1["batches"], led1["errors"]))
    of1, _ = server_task(task["task_id"])
    events1, _ = server_events(task.get("batch_id") or None)
    check("A1 500 没被 apply：服务端 order_files.stage 仍空、station_events 0 条",
          bool(of1) and (of1.get("stage") or "") == "" and len(events1) == 0,
          "order_files=%r events=%r" % (of1, events1))
    pdfs = pdf_report(data_dir)
    check("A1 dry-run PDF 照常生成（1 个、合法 PDF 头尾）",
          len(pdfs) == 1 and pdfs[0]["pdf"], "pdfs=%r" % (pdfs,))
    batch_id = pdfs[0]["name"][:-4] if pdfs else ""
    event_id = row1.get("event_id") if row1 else ""
    evidence("A.batch", {"batch_id": batch_id, "event_id": event_id, "pdf": pdfs[0] if pdfs else None})

    # ---- 第 2 轮：启动补发 500#2 + 账本 DONE 补发真实超时 ----
    run2 = run_cli(config_path)
    s2 = run2["summary"]
    led2 = ledger_snapshot(Path(data_dir) / "station_ledger.sqlite3")
    out2 = led2["outbox"]
    row2 = one(out2)
    now2 = time.time()
    evidence("A.run2", {"rc": run2["rc"], "secs": round(run2["secs"], 2), "summary": s2})
    check("A2 第2轮 exit 0、repaired=1、仍 pending（超时后不许丢单）",
          run2["rc"] == 0 and s2.get("repaired") == 1 and s2.get("reports_pending") == 1
          and s2.get("reports_sent") == 0,
          "rc=%s summary=%r" % (run2["rc"], s2))
    check("A2 attempts 累加到 3、last_error 是真实 socket 超时（不是 500）",
          int(row2.get("attempts") or 0) == 3
          and "网络失败" in (row2.get("last_error") or "")
          and ("timed out" in (row2.get("last_error") or "").lower()
               or "timeout" in (row2.get("last_error") or "").lower())
          and "HTTP 500" not in (row2.get("last_error") or ""),
          "outbox=%r" % (out2,))
    check("A2 超时后退避按 HTTP_RETRY.delay(3)=6s（next_attempt_at 落在 4~8s 内）",
          len(out2) == 1 and len(out2) == len(led1["outbox"])
          and (now2 + 4.0) <= float(row2.get("next_attempt_at") or 0) <= (now2 + 8.0)
          and float(row2.get("sent_at") or 0) == 0,
          "outbox=%r" % (out2,))
    check("A2 账本没回滚（批次仍 DONE 且 updated_at 不变）",
          len(led2["batches"]) == 1 and led2["batches"][0].get("stage") == "done"
          and led2["batches"][0].get("updated_at") == led1["batches"][0].get("updated_at"),
          "batches=%r" % (led2["batches"],))
    of2, _ = server_task(task["task_id"])
    events2, _ = server_events()
    check("A2 超时同样没被 apply：服务端 stage 仍空、station_events 仍 0 条",
          bool(of2) and (of2.get("stage") or "") == "" and len(events2) == 0,
          "order_files=%r events=%r" % (of2, events2))
    calls_before_recover = len(STATE.event_calls)
    evidence("A.calls_before_recover", {
        "n": calls_before_recover,
        "actions": [c["action"] for c in STATE.event_calls],
        "statuses": [c["status"] for c in STATE.event_calls],
    })

    # ---- 第 3 轮：恢复 200，补发生效 ----
    reset_plan()  # 之后全部 ok
    run3 = run_cli(config_path)
    s3 = run3["summary"]
    led3 = ledger_snapshot(Path(data_dir) / "station_ledger.sqlite3")
    out3 = led3["outbox"]
    row3 = one(out3)
    evidence("A.run3", {"rc": run3["rc"], "secs": round(run3["secs"], 2), "summary": s3})
    check("A3 第3轮 exit 0、polled=0、reports_sent=1、pending=0",
          run3["rc"] == 0 and s3.get("polled") == 0 and s3.get("reports_sent") == 1
          and s3.get("reports_pending") == 0,
          "rc=%s summary=%r" % (run3["rc"], s3))
    check("A3 outbox 仍只有 1 条、已 sent、无重复入队（4 次失败/重试只 1 行）",
          len(out3) == 1 and float(row3.get("sent_at") or 0) > 0
          and row3.get("event_id") == event_id,
          "outbox=%r" % (out3,))
    of3, _ = server_task(task["task_id"])
    ev3, err3 = server_events()
    batch3, berr3 = batch_row(row3.get("batch_id") or "")
    check("A3 服务端 apply 且只 apply 1 次：stage ''→printed、station_events 1 条 applied",
          bool(of3) and of3.get("stage") == "printed" and of3.get("status") == "sent"
          and len(ev3) == 1 and ev3[0].get("outcome") == "applied"
          and ev3[0].get("kind") == "print_success"
          and ev3[0].get("event_id") == event_id
          and ev3[0].get("stage_before") == "" and ev3[0].get("stage_after") == "printed"
          and ev3[0].get("task_id") == task["task_id"],
          "order_files=%r events=%r err=%r" % (of3, ev3, err3))
    check("A3 批次账本：station_batches 1 行 stage=done、printed_at 非空、batch_id 对",
          bool(batch3) and batch3.get("stage") == "done" and bool(batch3.get("printed_at"))
          and batch3.get("batch_id") == (row3.get("batch_id") or ""),
          "batch=%r err=%r" % (batch3, berr3))
    ostatus, _ = order_status(task["order_id"])
    check("A3 订单状态推进到 sent（人工订正/状态机没被打乱）", ostatus == "sent", ostatus)
    check("A3 重放全程复用同一个 event_id（4 次 POST 同 id，服务端可幂等）",
          [c["event_id"] for c in STATE.event_calls][:4] == [event_id] * 4,
          "calls=%r" % ([c["event_id"] for c in STATE.event_calls],))
    settled = wait_event_settled(2)  # 注入超时那次要比客户端晚 ~1s 才把 503 写完
    check("A3 客户端 HTTP 序列 = 500 / 500 / 超时(503) / 200，且超时那次服务端真的睡过 1s 以上",
          settled
          and [c["status"] for c in STATE.event_calls][:4] == [500, 500, 503, 200]
          and STATE.event_calls[2]["elapsed"] >= (SERVER_SLEEP - 0.2),
          "settled=%r calls=%r"
          % (settled, [(c["action"], c["status"], c.get("elapsed")) for c in STATE.event_calls]))

    # ---- 第 4 轮：已发送后不再产生任何事件请求 ----
    before_events = len(STATE.event_calls)
    run4 = run_cli(config_path)
    s4 = run4["summary"]
    check("A4 再重启一轮：0 次新事件请求、不重发（sent 后不再碰服务端）",
          run4["rc"] == 0 and len(STATE.event_calls) == before_events
          and s4.get("reports_sent") == 0 and s4.get("polled") == 0,
          "rc=%s summary=%r events=%d→%d"
          % (run4["rc"], s4, before_events, len(STATE.event_calls)))

    # ---- A5：真实端点幂等复打 ----
    status, body = post_event_raw(row3.get("payload") or "")
    of5, _ = server_task(task["task_id"])
    ev5, _ = server_events()
    batch5, _ = batch_row(row3.get("batch_id") or "")
    evidence("A5.replay", {"status": status, "body": body})
    check("A5 同一 event_id 再 POST：HTTP 200 且 duplicate=true / applied=false",
          status == 200 and body.get("duplicate") is True and body.get("applied") is False,
          "status=%s body=%r" % (status, body))
    check("A5 复打后 stage 与 station_events 都不变（只前进一次）",
          bool(of5) and of5.get("stage") == "printed" and len(ev5) == 1
          and bool(batch5) and batch5.get("printed_at") == (batch3 or {}).get("printed_at"),
          "order_files=%r events=%r batch=%r" % (of5, ev5, batch5))
    return {"batch_id": row3.get("batch_id"), "event_id": event_id, "task": task}


# ---------------------------------------------------------------------------
# 场景 B：服务端已 apply，客户端 kill 在 mark_outbox_sent 之前
# ---------------------------------------------------------------------------

def scenario_b(work, port):
    section("场景 B（加分）：服务端已 apply 但客户端在 mark_outbox_sent 前被 kill -9")
    data_dir = work / "b_data"
    config_path = work / "b_config.json"
    write_config(config_path, port, data_dir, max_tasks=1)
    task = seed_task("B-ORDER-01", "B-测试单.pdf")
    reset_plan()  # 服务端全程正常：先 apply，再让客户端死
    evidence("B.seed", task)

    killed = run_kill_driver(config_path)
    evidence("B.kill", {"rc": killed["rc"], "secs": round(killed["secs"], 2),
                        "stderr_tail": killed["err"][-400:]})
    led = ledger_snapshot(Path(data_dir) / "station_ledger.sqlite3")
    out = one(led["outbox"]) or {}
    batch_id_b = out.get("batch_id") or ""
    of, _ = server_task(task["task_id"])
    ev, _ = server_events(batch_id_b)
    check("B1 服务端已 apply（stage=printed、station_events 1 条 applied）",
          bool(of) and of.get("stage") == "printed" and len(ev) == 1
          and ev[0].get("outcome") == "applied",
          "order_files=%r events=%r" % (of, ev))
    check("B1 客户端确实死在 mark_outbox_sent 之前（exit=9、账本仍 pending/sent_at=0）",
          killed["rc"] == 9 and "KILL_AFTER_EVENT_APPLIED" in killed["err"]
          and float(out.get("sent_at") or 0) == 0 and out.get("event_id"),
          "rc=%r outbox=%r stderr=%r" % (killed["rc"], out, killed["err"][-300:]))
    printed_at_before = (batch_row(out.get("batch_id") or "")[0] or {}).get("printed_at")
    calls_before = len(STATE.event_calls)

    replay = run_cli(config_path)
    led2 = ledger_snapshot(Path(data_dir) / "station_ledger.sqlite3")
    out2 = one(led2["outbox"]) or {}
    replay_calls = STATE.event_calls[calls_before:]
    payloads = []
    for call in replay_calls:
        try:
            payloads.append(json.loads(call.get("body") or "{}"))
        except ValueError:
            payloads.append({})
    replayed_duplicate = [p.get("duplicate") for p in payloads]
    of2, _ = server_task(task["task_id"])
    ev2, _ = server_events(batch_id_b)
    batch2, _ = batch_row(batch_id_b)
    evidence("B.replay", {
        "rc": replay["rc"], "summary": replay["summary"],
        "duplicate": replayed_duplicate,
        "server_events": len(ev2),
    })
    check("B2 重启补发同一 event_id → 服务端返回 duplicate=true / applied=false",
          replay["rc"] == 0 and any(p.get("batch_id") == batch_id_b
                                    and p.get("duplicate") is True
                                    and p.get("applied") is False for p in payloads),
          "payloads=%r expect_batch=%r" % (payloads, batch_id_b))
    check("B2 不重复记账：station_events 仍 1 条 applied、stage 不变、printed_at 不变",
          len(ev2) == 1 and ev2[0].get("outcome") == "applied"
          and bool(of2) and of2.get("stage") == "printed"
          and bool(batch2) and batch2.get("printed_at") == printed_at_before,
          "events=%r order_files=%r batch=%r" % (ev2, of2, batch2))
    check("B2 补发后 outbox 落 sent（1 条、不重复入队）",
          len(led2["outbox"]) == 1 and float(out2.get("sent_at") or 0) > 0,
          "outbox=%r" % (led2["outbox"],))


# ---------------------------------------------------------------------------
# 场景 C：FIFO —— 队首失败时队尾一次都不许被发送
# ---------------------------------------------------------------------------

def scenario_c(work, port):
    section("场景 C：FIFO（2 单）—— 队首失败时队尾一次都不许被发送")
    data_dir = work / "c_data"
    config_path = work / "c_config.json"
    write_config(config_path, port, data_dir, max_tasks=2)
    first = seed_task("C-ORDER-01", "C-测试单-1.pdf")
    second = seed_task("C-ORDER-02", "C-测试单-2.pdf")
    reset_plan("500", "500", "500", "500")
    evidence("C.seed", {"first": first, "second": second})

    run1 = run_cli(config_path)
    led1 = ledger_snapshot(Path(data_dir) / "station_ledger.sqlite3")
    out1 = led1["outbox"]
    seqs = [int(row.get("seq") or 0) for row in out1]
    first_event = out1[0] if out1 else {}
    second_event = out1[1] if len(out1) > 1 else {}
    check("C1 两条事件都按 seq 严格递增入队（FIFO 有序、各 1 行不重复）",
          run1["rc"] == 0 and len(out1) == 2 and seqs == sorted(seqs) and seqs[0] < seqs[1]
          and first_event.get("event_type") == "print_success"
          and second_event.get("event_type") == "print_success",
          "outbox=%r" % (out1,))
    check("C1 队首失败后队尾一次都没被发送（队首 attempts>=1、队尾 attempts=0）",
          int(first_event.get("attempts") or 0) >= 1
          and int(second_event.get("attempts") or 0) == 0
          and float(second_event.get("sent_at") or 0) == 0,
          "outbox=%r" % (out1,))
    sent_batches = [c["batch_id"] for c in STATE.event_calls]
    check("C1 服务端在队首成功之前没收到过队尾事件",
          second_event.get("batch_id") not in sent_batches,
          "second_batch=%r calls=%r" % (second_event.get("batch_id"), sent_batches))

    run2 = run_cli(config_path)
    led2 = ledger_snapshot(Path(data_dir) / "station_ledger.sqlite3")
    out2 = led2["outbox"]
    first2 = out2[0] if out2 else {}
    second2 = out2[1] if len(out2) > 1 else {}
    check("C2 再失败一轮：队首 attempts 继续增长、队尾仍 0、服务端仍只收到队首",
          run2["rc"] == 0
          and int(first2.get("attempts") or 0) > int(first_event.get("attempts") or 0)
          and int(second2.get("attempts") or 0) == 0
          and [c["batch_id"] for c in STATE.event_calls].count(
              second2.get("batch_id")) == 0,
          "before=%r after=%r calls=%r"
          % (out1, out2, [c["batch_id"] for c in STATE.event_calls]))

    reset_plan()  # 恢复
    calls_before = len(STATE.event_calls)
    run3 = run_cli(config_path)
    led3 = ledger_snapshot(Path(data_dir) / "station_ledger.sqlite3")
    out3 = led3["outbox"]
    order_after = [c["batch_id"] for c in STATE.event_calls[calls_before:]]
    expected_order = [first2.get("batch_id"), second2.get("batch_id")]
    ev_first, _ = server_events(first2.get("batch_id") or "")
    ev_second, _ = server_events(second2.get("batch_id") or "")
    check("C3 恢复后严格按 seq 顺序补发（先队首后队尾），两条都 applied",
          run3["rc"] == 0 and len(out3) == 2
          and all(float(row.get("sent_at") or 0) > 0 for row in out3)
          and order_after == expected_order
          and len(ev_first) == 1 and len(ev_second) == 1
          and ev_first[0].get("outcome") == "applied"
          and ev_second[0].get("outcome") == "applied",
          "order=%r expect=%r outbox=%r" % (order_after, expected_order, out3))
    of1, _ = server_task(first["task_id"])
    of2, _ = server_task(second["task_id"])
    check("C3 每个任务 stage 只前进一次（都是 printed，且各自只有 1 条 applied 事件）",
          (of1 or {}).get("stage") == "printed" and (of2 or {}).get("stage") == "printed"
          and len(ev_first) == 1 and len(ev_second) == 1,
          "first=%r second=%r" % (of1, of2))


# ---------------------------------------------------------------------------
# 改坏自证（临时改实现，跑完 finally 恢复并核 SHA256）
# ---------------------------------------------------------------------------

MUTATIONS = {
    "non_2xx_as_ok": {
        "file": "local_print_tool/station/cloud_link.py",
        "old": (
            "        if not 200 <= response.status < 300:\n"
            "            raise _error_from(response.status, response.body, context=\"事件回报\")\n"
        ),
        "new": (
            "        if not 200 <= response.status < 300:\n"
            "            return  # [OUTBOX-MUTATION] 把非 2xx 当成功\n"
        ),
        "expect": [
            "A1 事件已落 outbox",
            "A2 attempts 累加到 3",
            "A3 服务端 apply 且只 apply 1 次",
            "C1 队首失败后队尾一次都没被发送",
        ],
        "desc": "cloud_link._post_event 把非 2xx 当成功（不发，直接 return）",
    },
}


def apply_mutation(name):
    spec = MUTATIONS[name]
    path = REPO / spec["file"]
    original = path.read_bytes()
    text = original.decode("utf-8")
    if text.count(spec["old"]) != 1:
        raise RuntimeError("改坏锚点在 %s 里出现 %d 次（要求 1 次），拒绝注入"
                           % (spec["file"], text.count(spec["old"])))
    path.write_bytes(text.replace(spec["old"], spec["new"], 1).encode("utf-8"))
    return {
        "name": name, "path": path, "original": original,
        "before_sha": sha256_bytes(original), "mutated_sha": sha256_file(path),
    }


def restore_mutation(backup):
    path = backup["path"]
    path.write_bytes(backup["original"])
    restored = sha256_file(path)
    print("\n[MUTATE] 恢复 %s" % (path.relative_to(REPO).as_posix(),))
    print("  改前 SHA256 = %s" % (backup["before_sha"],))
    print("  改后 SHA256 = %s" % (backup["mutated_sha"],))
    print("  复原 SHA256 = %s" % (restored,))
    check("[MUTATE] 实现文件已恢复且 SHA256 与改前一致",
          restored == backup["before_sha"],
          "before=%s restored=%s" % (backup["before_sha"], restored))


# ---------------------------------------------------------------------------
# main
# ---------------------------------------------------------------------------

def run_all(work):
    init_db(work / "orders.db")
    STATE.db_path = str(work / "orders.db")
    app = build_app()
    server = StubServer(app)
    port = server.start()
    STATE.port = port
    print("桩服务端: http://127.0.0.1:%d（真实 station_api apply + 故障注入）" % port)
    try:
        scenario_a(work, port)
        scenario_b(work, port)
        scenario_c(work, port)
    finally:
        server.stop()


def main(argv):
    global STARTED
    parser = argparse.ArgumentParser(
        description="站点 outbox 真实失败重放验收（500 / 超时 / kill 不丢不重）"
    )
    parser.add_argument("--keep", action="store_true", help="保留 %TEMP% 临时现场")
    parser.add_argument("--mutate", choices=sorted(MUTATIONS), default="",
                        help="改坏自证：临时改实现文件，跑完恢复；期望 exit 1")
    args = parser.parse_args(argv)

    STARTED = time.time()
    digest_before, lines_before = workspace_digest()
    print("[outbox] 工作区实现文件指纹 before=%s" % (digest_before,))
    tmp = None
    backup = None
    try:
        tmp = Path(tempfile.mkdtemp(prefix="hn_station_outbox_"))
        if args.mutate:
            backup = apply_mutation(args.mutate)
            print("[MUTATE] 已注入 %s：%s" % (args.mutate, MUTATIONS[args.mutate]["desc"]))
            print("  文件 = %s" % (backup["path"].relative_to(REPO).as_posix(),))
            print("  改前 SHA256 = %s\n  改后 SHA256 = %s"
                  % (backup["before_sha"], backup["mutated_sha"]))
        run_all(tmp)
    except Exception:  # noqa: BLE001 - 异常也要走完汇总/恢复
        traceback.print_exc()
        RESULTS.append((False, "脚本异常", traceback.format_exc()[-1500:]))
    finally:
        if backup is not None:
            try:
                restore_mutation(backup)
            except Exception:  # noqa: BLE001
                traceback.print_exc()
                RESULTS.append((False, "[MUTATE] 恢复失败", traceback.format_exc()[-800:]))

    digest_after, lines_after = workspace_digest()
    if not args.mutate:
        section("收尾：工作区实现文件未被改动")
        print("  before=%s\n  after =%s" % (digest_before, digest_after))
        for line in lines_after:
            print("    %s" % (line,))
        check("实现文件 SHA256 前后一致（cloud_link/ledger/job_runner/station_api/station_protocol）",
              digest_before == digest_after,
              "before=%s after=%s" % (digest_before, digest_after))
        check("红线：本进程没 import PySide6/winspool/spooler（不真机出纸）",
              not [m for m in ("PySide6", "PyQt5", "win32print", "winspool", "spooler")
                   if m in sys.modules],
              "loaded=%r" % ([m for m in ("PySide6", "PyQt5", "win32print", "winspool",
                                          "spooler") if m in sys.modules],))

    failed = [name for ok, name, _ in RESULTS if not ok]
    elapsed = time.time() - STARTED
    print("\n---- 汇总：%d 项断言，失败 %d，耗时 %.1fs ----"
          % (len(RESULTS), len(failed), elapsed))
    for name in failed:
        print("  FAILED: %s" % (name,))

    if args.mutate:
        expected = MUTATIONS[args.mutate]["expect"]
        hit = [name for name in failed
               if any(name.startswith(prefix) for prefix in expected)]
        missing = [prefix for prefix in expected
                   if not any(name.startswith(prefix) for name in failed)]
        check("[MUTATE] 改坏点被语义化断言检出（失败行与改坏点对应）",
              not missing, "缺：%r 实际失败：%r" % (missing, failed))
        print("\n[MUTATE] 改坏：%s" % (MUTATIONS[args.mutate]["desc"],))
        print("[MUTATE] 期望红：%r" % (expected,))
        print("[MUTATE] 实际红：%r" % (hit,))
        print("[MUTATE] 按约定 exit 1（不带 --mutate 再跑应 exit 0）")
        _cleanup(tmp, args.keep)
        return 1

    print("\n全部通过（exit 0）" if not failed else "\n存在失败（exit 1）")
    _cleanup(tmp, args.keep)
    return 0 if not failed else 1


def _cleanup(tmp, keep):
    if tmp is None:
        return
    if keep:
        print("临时现场保留在：%s" % (tmp,))
    else:
        shutil.rmtree(str(tmp), ignore_errors=True)


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
