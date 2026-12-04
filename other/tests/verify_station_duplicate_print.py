#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""站点重复投递不重打（T? 夜间加固验收）：同一订单/任务在真实重复路径下只出一次纸。

跑法（仓库根目录，PowerShell）::

    $env:PYTHONPATH=''; $env:PYTHONIOENCODING='utf-8'
    python other/tests/verify_station_duplicate_print.py

    ... --keep      # 保留 %TEMP% 现场（默认跑完删除）

判定：退出码 0 = 全绿；任何一条断言失败 = 1；运行时间目标 < 20s。

被测对象（**真实现，不复制、不 mock 业务逻辑**）
------------------------------------------------
* 站点侧：``local_print_tool/station`` 的真 CLI
  ``python -m local_print_tool.station --once --dry-run``；每一轮都是**新解释器**
  （真实进程重启），账本/PDF 落临时 ``data_dir``；
* 云端侧：``mobile_apps/printer-backend/station_api.py`` 的**真实事件应用**。
  本脚本用最小 Flask 宿主调 ``register_station_api(app, deps)`` 挂上真实端点，
  deps（get_db / 认证 / refresh_order_status / now）是桩 —— 因此事件去重、
  stage 单调守卫、批次账本、订单终裁全部是真代码在跑；
* 拉单端点是桩（为了确定性重投 / 同响应重复 task）。

场景（互不重复已提交的 e2e / outbox_failure / concurrency 用例）
-----------------------------------------------------------------
A. 正常打完一单 → 服务端把 ``order_files.status`` 重置 ``queued``（运维重投/幂等失败）
   → 新进程第二轮必须 ``polled=1, action=skip``；PDF/SHA、``station_events``、
   ``order_files.stage``、``station_batches`` 全部原样，且**没有第二次事件请求**；
B. 同一次拉单返回**两条完全相同 task**（服务端重复投递同一 task_id）→ 只出 1 份纸、
   只发 1 条 print_success、批次只前进一次；
C. 本地 outbox 里同一条 print_success（同 event_id）重放两次 → 服务端第二次
   ``duplicate=true / applied=false``；再走一次真实 CLI 补发 → 不重打、stage 不变；
D. 账本 DONE 后新解释器重启再拉同一单（服务端强制重投）→ skip 且 detail 命中
   「账本 DONE」，不新增 PDF / 事件 / 批次；
E. 同 data_dir 两个实例背靠背启动 → 重复单总共只出 1 份纸（只断言 PDF 计数）。

规矩：只写本文件；临时目录全部在 %TEMP% 并退出清理；不连生产；不真机出纸；
不 import / 不出现 GUI 框架与打印驱动模块名。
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
BACKEND_DIR = REPO / "mobile_apps" / "printer-backend"
sys.dont_write_bytecode = True  # 不往仓库里写 __pycache__

STATION_ID = "STATION-DUP-01"
TOKEN = "duplicate-print-token-0001"
PULL_PATH = "/api/pull_queued_orders"
EVENT_PATH = "/api/station/event"

# 拆开拼：本文件自身不出现被禁模块名 / 生产地址字面量（避免 grep 误报）。
FORBIDDEN_MARKERS = ("Py" + "Side6", "win32" + "print", "win" + "spool")
PRODUCTION_HOST = "82." + "156." + "66." + "18"

RESULTS = []
STARTED = 0.0
RUNS = []          # 所有真实 CLI 运行记录（pid/rc/输出/耗时）
CONFIGS = []       # 所有临时 config 的 dict


# ---------------------------------------------------------------------------
# 断言 / 证据
# ---------------------------------------------------------------------------

def check(name, cond, detail=""):
    """记录并打印一条断言；detail 只在失败时打印（失败行原文进交付报告）。"""
    ok = bool(cond)
    RESULTS.append((ok, name, str(detail)))
    line = "  [%s] %s" % ("PASS" if ok else "FAIL", name)
    if detail and not ok:
        line += "\n         ← %s" % (detail,)
    print(line, flush=True)
    return ok


def section(title):
    print("\n== %s ==" % (title,), flush=True)


def evidence(label, payload):
    try:
        text = json.dumps(payload, ensure_ascii=False, default=str)
    except (TypeError, ValueError):
        text = repr(payload)
    print("  [EVIDENCE] %s: %s" % (label, text), flush=True)


def sha256_bytes(data):
    return hashlib.sha256(data).hexdigest()


def safe_query(db_path, sql, params=()):
    """只读查询；表不存在等异常折成 error 文本，不炸脚本（失败要能收集证据）。"""
    try:
        conn = sqlite3.connect(str(db_path), timeout=30)
        conn.row_factory = sqlite3.Row
        try:
            conn.execute("PRAGMA busy_timeout=30000")
            return [dict(row) for row in conn.execute(sql, params).fetchall()], ""
        finally:
            conn.close()
    except Exception as exc:  # noqa: BLE001 - 断言失败要继续收集证据
        return [], "%s: %s" % (type(exc).__name__, exc)


def one(rows):
    return rows[0] if rows else None


# ---------------------------------------------------------------------------
# 临时配置 / 子进程
# ---------------------------------------------------------------------------

def child_env():
    env = os.environ.copy()
    for key in list(env.keys()):
        if key.upper() in {
            "PYTHONPATH", "PYTHONSTARTUP", "PYTHONHOME", "HN_CONFIG_PATH",
            "FLASK_APP", "FLASK_ENV",
        }:
            env.pop(key, None)
    env["PYTHONPATH"] = str(REPO)
    env["PYTHONUTF8"] = "1"
    env["PYTHONIOENCODING"] = "utf-8"
    env["PYTHONDONTWRITEBYTECODE"] = "1"
    # 与已提交站点验收一致：演练模式，服务端不跑启动清理 / MD5 全盘扫描。
    env["HN_DRILL_MODE"] = "1"
    return env


def write_config(path, port, data_dir, *, max_tasks=2):
    config = {
        "station_id": STATION_ID,
        "station_name": "duplicate print station",
        "api_url": "http://127.0.0.1:%d" % port,
        "token": TOKEN,
        "dry_run": True,
        "data_dir": str(data_dir),
        "poll_interval_seconds": 0.05,
        "http_timeout_seconds": 5.0,
        "max_tasks_per_poll": max_tasks,
        "pull_path": PULL_PATH,
        "event_path": EVENT_PATH,
        "allow_remote": False,
        "log_level": "INFO",
    }
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(json.dumps(config, ensure_ascii=False, indent=2) + "\n",
                    encoding="utf-8")
    config["_config_path"] = str(path)
    CONFIGS.append(config)
    return config


def config_path_of(config):
    return config["_config_path"] if isinstance(config, dict) else str(config)


def cli_command(config):
    return [sys.executable, "-m", "local_print_tool.station",
            "--config", config_path_of(config), "--once", "--dry-run"]


def launch_cli(config):
    return subprocess.Popen(
        cli_command(config), cwd=str(REPO), env=child_env(),
        stdin=subprocess.DEVNULL, stdout=subprocess.PIPE, stderr=subprocess.PIPE,
    )


def finish_cli(proc, t0, timeout=90.0):
    try:
        out_b, err_b = proc.communicate(timeout=timeout)
    except subprocess.TimeoutExpired:
        proc.kill()
        out_b, err_b = proc.communicate()
        return {"rc": "TIMEOUT", "pid": proc.pid, "summary": {},
                "secs": time.time() - t0,
                "out": (out_b or b"").decode("utf-8", "replace")[-2000:],
                "err": (err_b or b"").decode("utf-8", "replace")[-3000:]}
    out = (out_b or b"").decode("utf-8", "replace")
    err = (err_b or b"").decode("utf-8", "replace")
    summary = {}
    idx = out.find("{")
    if idx >= 0:
        try:
            summary = json.loads(out[idx:])
        except ValueError:
            summary = {"_parse_error": out[-800:]}
    else:
        summary = {"_parse_error": out[-800:]}
    return {"rc": proc.returncode, "pid": proc.pid, "summary": summary,
            "secs": time.time() - t0, "out": out, "err": err}


def run_cli(config_path, timeout=90.0):
    proc = launch_cli(config_path)
    record = finish_cli(proc, time.time(), timeout=timeout)
    RUNS.append(record)
    print("  [CLI] pid=%s rc=%s %.2fs" % (record["pid"], record["rc"], record["secs"]),
          flush=True)
    return record


# ---------------------------------------------------------------------------
# 桩服务端：最小 Flask 宿主 + **真实 station_api**（deps 为桩）
# ---------------------------------------------------------------------------

class _State(object):
    """服务端状态（与 Flask 同进程，测试线程直接读写，不需要 IPC）。"""

    def __init__(self):
        self.db_path = ""
        self.port = 0
        self.requests = []       # [(method, path)]
        self.event_calls = []    # 每次事件 POST：{n, event_id, batch_id, kind, ...}
        self.force_task_ids = []  # 拉单强制重投（D：服务端再投一次，不看 status）
        self.duplicate_first = False  # 拉单响应里把第一条 task 原样复制一份（B）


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


def seed_task(order_number, file_name, *, page_count=1, order_id=None):
    """在服务端真库里 seed 一条排队任务；返回 {order_id, task_id}。"""
    stamp = time.strftime("%Y-%m-%d %H:%M:%S")
    conn = db_connect()
    try:
        conn.execute("BEGIN IMMEDIATE")
        if order_id is None:
            cur = conn.execute(
                "INSERT INTO orders(status, order_number, created_at)"
                " VALUES('queued',?,?)",
                (order_number, stamp),
            )
            order_id = int(cur.lastrowid)
        else:
            conn.execute(
                "INSERT INTO orders(id, status, order_number, created_at)"
                " VALUES(?, 'queued', ?, ?)",
                (order_id, order_number, stamp),
            )
        cur = conn.execute(
            "INSERT INTO order_files(order_id, status, file_name, page_count,"
            " copies, duplex, created_at) VALUES(?, 'queued', ?, ?, 1, 'off', ?)",
            (order_id, file_name, page_count, stamp),
        )
        task_id = int(cur.lastrowid)
        conn.execute("COMMIT")
        return {"order_id": int(order_id), "task_id": task_id}
    finally:
        conn.close()


def update_server_task(task_id, **fields):
    """测试侧模拟运维/服务端动作（只允许 status/stage 两个字段）。"""
    allowed = {"status", "stage"}
    unknown = set(fields) - allowed
    if unknown:
        raise ValueError("不支持的字段：%s" % sorted(unknown))
    sets = ", ".join("%s = ?" % key for key in fields)
    conn = db_connect()
    try:
        conn.execute("BEGIN IMMEDIATE")
        cur = conn.execute(
            "UPDATE order_files SET %s WHERE id = ?" % sets,
            tuple(fields.values()) + (task_id,),
        )
        conn.execute("COMMIT")
        return int(cur.rowcount or 0)
    finally:
        conn.close()


def _task_row(conn, task_id):
    return conn.execute(
        "SELECT id, order_id, status, stage, batch_id, file_name, page_count"
        " FROM order_files WHERE id = ?",
        (task_id,),
    ).fetchone()


def _order_dict(row):
    return {
        "task_id": int(row["id"]),
        "order_id": int(row["order_id"]),
        "order_number": "ORD-%d" % int(row["order_id"]),
        "file_id": "",
        "file_name": row["file_name"] or "",
        "page_count": int(row["page_count"] or 1),
        "copies": 1,
        "duplex": "off",
        "download_url": "",
    }


def build_app():
    """最小 Flask 宿主 + station_api 真实应用逻辑（真实注册，非伪造 SQLite 空转）。"""
    if str(BACKEND_DIR) not in sys.path:
        sys.path.insert(0, str(BACKEND_DIR))
    import flask

    import station_api  # noqa: E402 - 依赖上一步的 sys.path

    app = flask.Flask("station-duplicate-print-verify")
    app.config["PROPAGATE_EXCEPTIONS"] = False

    # ---- deps：宿主替身（get_db/认证/通知），不是被测逻辑 ----
    def get_db():
        return db_connect()

    def now_text():
        return time.strftime("%Y-%m-%d %H:%M:%S")

    def get_printer_token():
        return flask.request.headers.get("X-Printer-Token", "")

    def authenticate_printer(token):
        if token and token == TOKEN:
            return {"client_id": STATION_ID, "scopes": ["print", "admin"],
                    "legacy": False}
        return None

    def load_devices():
        return {STATION_ID: {"client_id": STATION_ID, "device_name": "dup verify",
                             "scopes": ["print", "admin"]}}

    def refresh_order_status(conn, order_id):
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

    @app.before_request
    def _record_request():
        STATE.requests.append((flask.request.method, flask.request.path))
        if flask.request.method != "POST" or flask.request.path != EVENT_PATH:
            return None
        record = {"n": len(STATE.event_calls) + 1, "event_id": "", "batch_id": "",
                  "kind": "", "status": None}
        try:
            payload = json.loads(flask.request.get_data(cache=True).decode("utf-8"))
            record["event_id"] = str(payload.get("id") or "")
            record["batch_id"] = str(payload.get("batch_id") or "")
            record["kind"] = str(payload.get("t") or "")
        except Exception:  # noqa: BLE001 - 旁证失败不改变真实端点行为
            pass
        STATE.event_calls.append(record)
        return None

    @app.after_request
    def _record_event_status(resp):
        if STATE.event_calls and STATE.event_calls[-1].get("status") is None:
            record = STATE.event_calls[-1]
            if record.get("n") == len(STATE.event_calls):
                record["status"] = int(resp.status_code)
                try:
                    record["body"] = resp.get_data(as_text=True)[:400]
                except Exception:  # noqa: BLE001
                    record["body"] = ""
        return resp

    # ---- 拉单：桩。正常按 status 取排队任务；B 复制同一 task；D 强制重投 ----
    @app.get(PULL_PATH)
    def pull_queued_orders():
        if flask.request.headers.get("X-Printer-Token", "") != TOKEN:
            return flask.jsonify({"success": False, "code": "TOKEN_INVALID",
                                  "message": "token 无效"}), 403
        try:
            limit = int(flask.request.args.get("limit", "2"))
        except ValueError:
            limit = 2
        limit = max(1, min(limit, 100))
        conn = db_connect()
        try:
            if STATE.force_task_ids:
                rows = []
                for task_id in STATE.force_task_ids:
                    row = _task_row(conn, task_id)
                    if row is not None:
                        rows.append(row)
            else:
                rows = conn.execute(
                    "SELECT id, order_id, status, stage, batch_id, file_name, page_count"
                    " FROM order_files WHERE status IN"
                    " ('queued', 'waiting', 'downloading', 'printing')"
                    " ORDER BY id ASC LIMIT ?",
                    (limit,),
                ).fetchall()
            orders = [_order_dict(row) for row in rows]
        finally:
            conn.close()
        if STATE.duplicate_first and orders:
            # 同一次响应里同一 task 原样出现两次（服务端重复投递的极端形态）。
            orders = [dict(orders[0])] + orders
        return flask.jsonify({"success": True, "take_orders": True,
                              "orders": orders[:limit]})

    return app


class StubServer(object):
    """wsgiref 多线程宿主（in-process；站点 CLI 通过 127.0.0.1 随机端口访问）。"""

    def __init__(self, app):
        from socketserver import ThreadingMixIn
        from wsgiref.simple_server import WSGIRequestHandler, WSGIServer, make_server

        class _Handler(WSGIRequestHandler):
            def log_message(self, fmt, *args):  # 逐请求日志太吵，静音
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
        STATE.port = self.port
        return self.port

    def stop(self):
        try:
            self.httpd.shutdown()
        finally:
            self.httpd.server_close()
            self.thread.join(5.0)


# ---------------------------------------------------------------------------
# 服务端 / 本地账本 / PDF 证据
# ---------------------------------------------------------------------------

def server_task(task_id):
    rows, err = safe_query(
        STATE.db_path,
        "SELECT id, order_id, status, stage, batch_id, file_name, page_count"
        " FROM order_files WHERE id = ?",
        (task_id,),
    )
    return one(rows), err


def event_rows(batch_id):
    return safe_query(
        STATE.db_path,
        "SELECT event_id, station_id, batch_id, task_id, order_id, kind, outcome,"
        " stage_before, stage_after FROM station_events WHERE batch_id = ? ORDER BY id",
        (batch_id,),
    )


def applied_events(batch_id):
    rows, err = event_rows(batch_id)
    return [row for row in rows if row.get("outcome") == "applied"], err


def batch_rows(order_id):
    return safe_query(
        STATE.db_path,
        "SELECT batch_id, station_id, task_id, order_id, stage, printed_at"
        " FROM station_batches WHERE order_id = ? ORDER BY batch_id",
        (order_id,),
    )


def batch_row(batch_id):
    rows, err = safe_query(
        STATE.db_path,
        "SELECT batch_id, station_id, task_id, order_id, stage, printed_at"
        " FROM station_batches WHERE batch_id = ?",
        (batch_id,),
    )
    return one(rows), err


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


def ledger_outbox(ledger_path, batch_id):
    return safe_query(
        ledger_path,
        "SELECT seq, event_id, batch_id, event_type, payload, sent_at, attempts"
        " FROM outbox WHERE batch_id = ? ORDER BY seq ASC",
        (batch_id,),
    )


def reset_outbox_sent(ledger_path, event_id):
    conn = sqlite3.connect(str(ledger_path), timeout=30)
    try:
        conn.execute("PRAGMA busy_timeout=30000")
        cur = conn.execute("UPDATE outbox SET sent_at = 0 WHERE event_id = ?",
                           (event_id,))
        conn.commit()
        return int(cur.rowcount or 0)
    finally:
        conn.close()


def post_event_raw(payload_text):
    """把账本里的 payload 原样重发一次（真服务端，验真实幂等响应）。"""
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


def outcome_of(summary):
    outcomes = summary.get("outcomes") or []
    return outcomes[0] if outcomes else {}


def event_posts_for(batch_id):
    return [call for call in STATE.event_calls if call.get("batch_id") == batch_id]


# ---------------------------------------------------------------------------
# 场景
# ---------------------------------------------------------------------------

def scenario_a(cfg_a, data_a, task_a):
    section("A 正常打完一单后服务端重投同一单（运维重投 / 幂等失败）")
    r1 = run_cli(cfg_a)
    sum1 = r1["summary"]
    o1 = outcome_of(sum1)
    batch = str(o1.get("batch_id") or "")

    check("A1 第一轮真实 CLI exit 0", r1["rc"] == 0,
          "rc=%r stderr=%r" % (r1["rc"], r1["err"][-600:]))
    check("A2 第一轮 polled=1 / printed=1 / failed=0",
          sum1.get("polled") == 1 and sum1.get("printed") == 1
          and sum1.get("failed") == 0,
          "summary=%r" % (sum1,))
    row, err = server_task(task_a["task_id"])
    check("A3 服务端 print_success 生效：status=sent 且 stage=printed",
          bool(row) and row.get("status") == "sent" and row.get("stage") == "printed",
          "row=%r err=%r" % (row, err))
    applied, err = applied_events(batch)
    check("A4 applied 通道恰好 1 条 print_success",
          len(applied) == 1 and applied[0].get("kind") == "print_success",
          "applied=%r err=%r" % (applied, err))
    brow, err = batch_row(batch)
    check("A5 station_batches 1 行且 stage=done / printed_at 非空",
          bool(brow) and brow.get("stage") == "done" and bool(brow.get("printed_at")),
          "batch=%r err=%r" % (brow, err))
    pdfs1 = pdf_report(data_a)
    check("A6 出 1 份合法 dry-run PDF（%s.pdf）" % batch,
          len(pdfs1) == 1 and pdfs1[0]["pdf"] and pdfs1[0]["name"] == batch + ".pdf",
          "pdfs=%r" % (pdfs1,))

    reset = update_server_task(task_a["task_id"], status="queued")
    check("A7 模拟重投：服务端 status 重置 queued 命中 1 行", reset == 1,
          "rowcount=%r" % (reset,))
    posts_before = len(STATE.event_calls)

    r2 = run_cli(cfg_a)
    sum2 = r2["summary"]
    o2 = outcome_of(sum2)
    check("A8 第二轮新解释器 polled=1", r2["rc"] == 0 and sum2.get("polled") == 1,
          "rc=%r summary=%r" % (r2["rc"], sum2))
    check("A9 第二轮 action=skip 且 printed=0（不重打）",
          o2.get("action") == "skip" and sum2.get("printed") == 0,
          "outcome=%r summary=%r" % (o2, sum2))
    check("A10 重复单 skip 原因命中「账本 DONE」",
          "账本 DONE" in str(o2.get("detail") or ""),
          "detail=%r" % (o2.get("detail"),))
    pdfs2 = pdf_report(data_a)
    check("A11 PDF 集合与 SHA256 不变（没有第二份纸）", pdfs2 == pdfs1,
          "before=%r after=%r" % (pdfs1, pdfs2))
    row2, err2 = server_task(task_a["task_id"])
    brow2, errb = batch_row(batch)
    applied2, erra = applied_events(batch)
    check("A12 服务端账本原样：1 条 applied / 1 行 batch done / stage 仍 printed",
          len(applied2) == 1 and bool(brow2) and brow2.get("stage") == "done"
          and bool(row2) and row2.get("stage") == "printed",
          "applied=%r batch=%r row=%r errs=%r" % (applied2, brow2, row2,
                                                  [err2, errb, erra]))
    check("A13 重投没有二次记账：status 仍 queued（skip 未回报）且无新事件请求",
          bool(row2) and row2.get("status") == "queued"
          and len(STATE.event_calls) == posts_before
          and sum2.get("reports_sent") == 0,
          "status=%r posts=%d→%d reports_sent=%r"
          % (row2 and row2.get("status"), posts_before, len(STATE.event_calls),
             sum2.get("reports_sent")))

    # 后续 C/D 需要干净基线：把服务端状态恢复到 sent（等价运维确认重投问题已修）。
    update_server_task(task_a["task_id"], status="sent")
    return batch, pdfs1, r1["pid"]


def scenario_b(cfg_b, data_b, task_b):
    section("B 同一次拉单返回两条完全相同 task（服务端重复投递同一 task_id）")
    STATE.duplicate_first = True
    try:
        rb = run_cli(cfg_b)
    finally:
        STATE.duplicate_first = False
    sumb = rb["summary"]
    outcomes = sumb.get("outcomes") or []
    batches = {str(item.get("batch_id") or "") for item in outcomes}

    check("B1 真实 CLI exit 0", rb["rc"] == 0,
          "rc=%r stderr=%r" % (rb["rc"], rb["err"][-600:]))
    check("B2 polled=2（同一 task 出现两次）/ printed=1 / skipped=1",
          sumb.get("polled") == 2 and sumb.get("printed") == 1
          and sumb.get("skipped") == 1,
          "summary=%r" % (sumb,))
    check("B3 两条 outcome 指向同一 batch：第一条 printed、第二条 skip",
          len(outcomes) == 2
          and outcomes[0].get("action") == "printed"
          and outcomes[1].get("action") == "skip"
          and len(batches) == 1 and "" not in batches,
          "outcomes=%r batches=%r" % (outcomes, batches))
    batch = str((outcomes[0] or {}).get("batch_id") or "") if outcomes else ""
    pdfs = pdf_report(data_b)
    check("B4 只出 1 份合法 dry-run PDF", len(pdfs) == 1 and pdfs[0]["pdf"],
          "pdfs=%r" % (pdfs,))
    applied, err = applied_events(batch)
    check("B5 只发 1 条 print_success（applied 通道仍 1 条）",
          len(applied) == 1, "applied=%r err=%r" % (applied, err))
    rows_b, errb = batch_rows(task_b["order_id"])
    row_b, err_row = server_task(task_b["task_id"])
    check("B6 批次只前进一次：station_batches 1 行 done，order_files 1 行 printed",
          len(rows_b) == 1 and rows_b[0].get("stage") == "done"
          and bool(row_b) and row_b.get("stage") == "printed"
          and row_b.get("status") == "sent",
          "batches=%r row=%r errs=%r" % (rows_b, row_b, [errb, err_row]))
    posts = event_posts_for(batch)
    check("B7 重复 task 没有第二次事件请求（事件 POST 恰好 1 次）",
          len(posts) == 1, "posts=%r" % (posts,))


def scenario_c(cfg_a, data_a, task_a, batch_a, pdfs_before):
    section("C outbox 同一 event_id 重放两次（服务端已 applied）")
    outbox, err = ledger_outbox(Path(cfg_a["data_dir"]) / "station_ledger.sqlite3",
                                batch_a)
    check("C1 本地 outbox 恰好 1 条 print_success（sent_at 已置位）",
          len(outbox) == 1 and outbox[0].get("event_type") == "print_success"
          and float(outbox[0].get("sent_at") or 0) > 0,
          "outbox=%r err=%r" % (outbox, err))
    payload = str((outbox[0] if outbox else {}).get("payload") or "")
    event_id = str((outbox[0] if outbox else {}).get("event_id") or "")

    status1, body1 = post_event_raw(payload)
    status2, body2 = post_event_raw(payload)
    check("C2 同 event_id 重放两次均 duplicate=true / applied=false",
          status1 == 200 and status2 == 200
          and body1.get("duplicate") is True and body2.get("duplicate") is True
          and body1.get("applied") is False and body2.get("applied") is False,
          "status=%r/%r body1=%r body2=%r"
          % (status1, status2, body1, body2))
    applied, erra = applied_events(batch_a)
    rows_a, erra2 = event_rows(batch_a)
    check("C3 服务端 applied 通道仍 1 条、事件总行数不增",
          len(applied) == 1 and len(rows_a) == 1,
          "applied=%r rows=%r errs=%r" % (applied, rows_a, [erra, erra2]))
    # 任务号从 payload 的 data.task_id 取（与服务端 order_files.id 对齐）
    task_id = 0
    try:
        task_id = int(json.loads(payload)["data"]["task_id"])
    except (ValueError, TypeError, KeyError):
        pass
    row, err_row = server_task(task_id)
    check("C4 重放不改 stage / status（仍 printed / sent）",
          bool(row) and row.get("stage") == "printed"
          and row.get("status") == "sent",
          "row=%r err=%r" % (row, err_row))
    check("C5 重放不产生新 PDF、SHA 不变", pdf_report(data_a) == pdfs_before,
          "before=%r after=%r" % (pdfs_before, pdf_report(data_a)))

    # 真实 outbox 补发路径：把 sent_at 清零，让 CLI 再按同 event_id 发一次。
    reset = reset_outbox_sent(Path(cfg_a["data_dir"]) / "station_ledger.sqlite3",
                              event_id)
    rc = run_cli(cfg_a)
    outbox2, err2 = ledger_outbox(Path(cfg_a["data_dir"]) / "station_ledger.sqlite3",
                                  batch_a)
    check("C6 真实 CLI 补发同一 event_id：exit 0 / reports_sent=1 / sent_at 重新置位",
          reset == 1 and rc["rc"] == 0 and rc["summary"].get("reports_sent") == 1
          and len(outbox2) == 1 and float(outbox2[0].get("sent_at") or 0) > 0,
          "reset=%r rc=%r summary=%r outbox=%r err=%r"
          % (reset, rc["rc"], rc["summary"], outbox2, err2))
    applied3, err3 = applied_events(batch_a)
    rows_a_after, err_batches = batch_rows(task_a["order_id"])
    check("C7 补发后仍只有 1 条 applied、1 个 batch、1 份 PDF（不重打）",
          len(applied3) == 1 and len(rows_a_after) == 1
          and pdf_report(data_a) == pdfs_before,
          "applied=%r batches=%r pdfs=%r errs=%r"
          % (applied3, rows_a_after, pdf_report(data_a),
             [err3, err_batches]))


def scenario_d(cfg_a, data_a, task_a, batch_a, pdfs_before, pid_a):
    section("D 账本 DONE 后站点新解释器重启再拉同一单")
    STATE.force_task_ids = [task_a["task_id"]]
    posts_before = len(STATE.event_calls)
    try:
        rd = run_cli(cfg_a)
    finally:
        STATE.force_task_ids = []
    sumd = rd["summary"]
    od = outcome_of(sumd)
    check("D1 新解释器（pid 不同）且 exit 0",
          rd["rc"] == 0 and rd["pid"] != pid_a,
          "pid=%r vs %r rc=%r stderr=%r"
          % (rd["pid"], pid_a, rd["rc"], rd["err"][-600:]))
    check("D2 polled=1 / printed=0 / action=skip",
          sumd.get("polled") == 1 and sumd.get("printed") == 0
          and od.get("action") == "skip",
          "summary=%r" % (sumd,))
    check("D3 skip 原因命中「账本 DONE」", "账本 DONE" in str(od.get("detail") or ""),
          "detail=%r" % (od.get("detail"),))
    check("D4 不新增 PDF（集合与 SHA256 不变）", pdf_report(data_a) == pdfs_before,
          "before=%r after=%r" % (pdfs_before, pdf_report(data_a)))
    applied, err = applied_events(batch_a)
    check("D5 不新增事件：事件 POST 数不变、applied 仍 1 条",
          len(STATE.event_calls) == posts_before and len(applied) == 1,
          "posts=%d→%d applied=%r err=%r"
          % (posts_before, len(STATE.event_calls), applied, err))
    brow, errb = batch_row(batch_a)
    row, err_row = server_task(task_a["task_id"])
    rows_d, err_batches = batch_rows(task_a["order_id"])
    check("D6 不改 stage / 不多建批次：printed + 1 行 done",
          bool(row) and row.get("stage") == "printed"
          and bool(brow) and brow.get("stage") == "done"
          and len(rows_d) == 1,
          "row=%r batch=%r batches=%r errs=%r"
          % (row, brow, rows_d, [errb, err_row, err_batches]))


def scenario_e(cfg_e, data_e, task_e):
    section("E 同 data_dir 两个实例背靠背启动（重复单只出 1 份纸）")
    t0 = time.time()
    p1 = launch_cli(cfg_e)
    p2 = launch_cli(cfg_e)
    r1 = finish_cli(p1, t0)
    r2 = finish_cli(p2, t0)
    RUNS.extend([r1, r2])
    print("  [CLI] concurrent pid=%s rc=%s / pid=%s rc=%s"
          % (r1["pid"], r1["rc"], r2["pid"], r2["rc"]), flush=True)

    ok_runs = [run for run in (r1, r2) if run["rc"] == 0]
    blocked = [run for run in (r1, r2) if run["rc"] != 0]
    lock_msg_ok = all("已有站点实例在运行" in run["err"] for run in blocked)
    check("E1 两实例都结束、至少一个 rc=0，被挡实例是单实例锁",
          bool(ok_runs) and lock_msg_ok,
          "rcs=%r errs=%r" % ([r1["rc"], r2["rc"]],
                              [r1["err"][-300:], r2["err"][-300:]]))
    pdfs = pdf_report(data_e)
    check("E2 重复单总共只出 1 份合法 PDF", len(pdfs) == 1 and pdfs[0]["pdf"],
          "pdfs=%r" % (pdfs,))
    applied, err = applied_events(pdfs[0]["name"][:-4]) if pdfs else ([], "")
    rows_e, errb = batch_rows(task_e["order_id"])
    check("E3 服务端只 applied 1 条、station_batches 只 1 行 done",
          len(applied) == 1 and len(rows_e) == 1
          and rows_e[0].get("stage") == "done",
          "applied=%r rows=%r errs=%r" % (applied, rows_e, [err, errb]))
    row, err_row = server_task(task_e["task_id"])
    check("E4 order_files 只前进到 printed",
          bool(row) and row.get("stage") == "printed",
          "row=%r err=%r" % (row, err_row))


# ---------------------------------------------------------------------------
# 入口
# ---------------------------------------------------------------------------

def main(argv=None):
    global STARTED
    parser = argparse.ArgumentParser(
        description="站点重复投递不重打验收（真 station_api + 真 CLI）")
    parser.add_argument("--keep", action="store_true",
                        help="保留 %%TEMP%% 现场（默认跑完删除）")
    args = parser.parse_args(argv)

    os.environ.setdefault("HN_DRILL_MODE", "1")
    STARTED = time.time()
    temp_root = Path(tempfile.mkdtemp(prefix="hn_station_dup_"))
    print("temp_root = %s" % temp_root, flush=True)

    server = None
    ledger_conns_ok = True
    data_a = temp_root / "data_a"
    data_b = temp_root / "data_b"
    data_e = temp_root / "data_e"
    STATE.db_path = str(temp_root / "server.sqlite3")
    init_db(STATE.db_path)

    try:
        app = build_app()
        server = StubServer(app)
        port = server.start()
        print("server = http://127.0.0.1:%d (db=%s)" % (port, STATE.db_path), flush=True)

        cfg_a = write_config(temp_root / "config_a.json", port, data_a, max_tasks=2)
        cfg_b = write_config(temp_root / "config_b.json", port, data_b, max_tasks=3)
        cfg_e = write_config(temp_root / "config_e.json", port, data_e, max_tasks=3)

        # 每个场景只在轮到自己之前 seed，避免上一场景的轮次把别家的排队单一起拉走。
        task_a = seed_task("ORD-DUP-A", "dup-a.pdf", page_count=2)
        evidence("seed A", task_a)
        batch_a, pdfs_a, pid_a = scenario_a(cfg_a, data_a, task_a)

        task_b = seed_task("ORD-DUP-B", "dup-b.pdf", page_count=3)
        evidence("seed B", task_b)
        scenario_b(cfg_b, data_b, task_b)

        scenario_c(cfg_a, data_a, task_a, batch_a, pdfs_a)
        scenario_d(cfg_a, data_a, task_a, batch_a, pdfs_a, pid_a)

        task_e = seed_task("ORD-DUP-E", "dup-e.pdf", page_count=1)
        evidence("seed E", task_e)
        scenario_e(cfg_e, data_e, task_e)

        section("G 全局硬规矩")
        check("G1 所有临时 config 都是 dry_run=true / allow_remote=false / 回环地址",
              len(CONFIGS) == 3
              and all(cfg.get("dry_run") is True
                      and cfg.get("allow_remote") is False
                      and cfg.get("api_url", "").startswith("http://127.0.0.1:")
                      for cfg in CONFIGS),
              "configs=%r" % (CONFIGS,))
        joined = "\n".join(run["out"] + run["err"] for run in RUNS)
        check("G2 子进程输出无 GUI/打印驱动模块名、不连生产地址",
              not any(marker in joined for marker in FORBIDDEN_MARKERS)
              and PRODUCTION_HOST not in joined
              and PRODUCTION_HOST not in json.dumps(CONFIGS),
              "命中=%r" % ([(idx, marker in joined)
                            for idx, marker in enumerate(FORBIDDEN_MARKERS)],))
    except Exception:  # noqa: BLE001 - 脚本自身异常必须显式红，不吞
        traceback.print_exc()
        RESULTS.append((False, "脚本未崩溃（未捕获异常）", "见上方 Traceback"))
    finally:
        if server is not None:
            try:
                server.stop()
            except Exception:  # noqa: BLE001
                pass
        elapsed = time.time() - STARTED
        if args.keep:
            print("\n[EVIDENCE] 现场保留：%s" % temp_root, flush=True)
            residual = 1
        else:
            shutil.rmtree(temp_root, ignore_errors=True)
            residual = 1 if temp_root.exists() else 0
        if not args.keep:
            # 清理后再核对一次，防止 rmtree 静默失败留下现场。
            RESULTS.append((residual == 0, "G3 临时目录已清理（残留 0）",
                            "residual=%d" % (residual,)))
        total = len(RESULTS)
        failed = [item for item in RESULTS if not item[0]]
        print("\n== 结果 ==", flush=True)
        print("[EVIDENCE] 断言: total=%d passed=%d failed=%d"
              % (total, total - len(failed), len(failed)), flush=True)
        print("[EVIDENCE] 耗时: %.2fs" % (elapsed,), flush=True)
        print("[EVIDENCE] 临时目录残留: %d" % (residual,), flush=True)
        print("[EVIDENCE] 红行:")
        if failed:
            for _ok, name, detail in failed:
                print("  FAIL %s ← %s" % (name, detail), flush=True)
        else:
            print("  （无）", flush=True)
        return 0 if not failed else 1


if __name__ == "__main__":
    raise SystemExit(main())
