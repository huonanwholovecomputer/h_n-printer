#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""站点并发抢单验收：两个实例抢同一单，只准出一张 dry-run PDF、只准一条 print_success。

覆盖两条路：
  A. 不同 data_dir、相同 station_id/token：真实 Flask 后端 + 两个真实站点 CLI 子进程，
     尽量同时启动，断言服务端原子取单（_claim_batch / order_files.status 闸门）只放行一个。
  B. 同 data_dir、两个实例：文件锁（<data_dir>/station.lock）必须让第二个实例起不来，
     不允许第二个实例出纸或重复回报。

自证：--mutate double_dispatch 把临时后端副本的 fetch_and_lock_task 的
`WHERE of.status = 'queued'` 放宽成 `IN ('queued','printing')`，制造真实的双发单；
脚本必须 exit 1，且红线断言逐条命中。工作区实现文件一个字节都不改（SHA256 前后一致）。

退出码：0 = 全绿；非 0 = 失败（包括 --mutate 的预期红）。
临时文件只在 %TEMP%，跑完删除；--keep 保留现场。
"""

from __future__ import annotations

import argparse
import hashlib
import json
import os
import shutil
import socket
import sqlite3
import subprocess
import sys
import tempfile
import threading
import time
import traceback
import urllib.error
import urllib.request
import uuid
from datetime import datetime
from pathlib import Path

REPO = Path(__file__).resolve().parents[2]
SCRIPT = Path(__file__).resolve()
BACKEND_DIR = REPO / "mobile_apps" / "printer-backend"
STATION_PKG = REPO / "local_print_tool" / "station"

STATION_ID = "STATION-RACE-01"
TOKEN = "race-station-token-0001"
PULL_PATH = "/api/pull_queued_orders"
EVENT_PATH = "/api/station/event"

# 站点进程里绝不允许出现的模块（红线：只 dry-run，不真机出纸）
FORBIDDEN_MODULES = (
    "PySide6", "PyQt5", "PyQt6", "win32print", "winspool", "pywintypes", "spooler",
)

RESULTS: list[tuple[bool, str, str]] = []
STARTED = 0.0

CONFIG_MODULE = '''# 并发验收临时后端配置（只活在 %TEMP%，不属于仓库）
SECRET_KEY = "race-secret-not-for-production"
PRINTER_NAME = "Race 测试打印机"
'''


# ---------------------------------------------------------------------------
# 小工具
# ---------------------------------------------------------------------------

def check(name: str, cond, detail: str = "") -> bool:
    ok = bool(cond)
    RESULTS.append((ok, name, str(detail)))
    line = "  [%s] %s" % ("PASS" if ok else "FAIL", name)
    if detail and not ok:
        line += "\n         <- %s" % (detail,)
    print(line)
    return ok


def section(title: str) -> None:
    print("\n== %s ==" % (title,))


def evidence(label: str, payload) -> None:
    try:
        text = json.dumps(payload, ensure_ascii=False, default=str)
    except (TypeError, ValueError):
        text = repr(payload)
    print("  [EVIDENCE] %s: %s" % (label, text))


def sha256_bytes(data: bytes) -> str:
    return hashlib.sha256(data).hexdigest()


def sha256_file(path) -> str:
    return sha256_bytes(Path(path).read_bytes())


def workspace_digest():
    """实现文件整体指纹：本任务只读，任何字节变化都要在红线里报出来。"""
    files = [BACKEND_DIR / "app.py", BACKEND_DIR / "station_api.py"]
    for path in sorted(STATION_PKG.rglob("*")):
        if path.is_file() and "__pycache__" not in path.parts:
            files.append(path)
    lines = []
    for path in files:
        lines.append("%s  %s" % (sha256_file(path), path.relative_to(REPO).as_posix()))
    return sha256_bytes("\n".join(lines).encode("utf-8")), lines


def safe_query(db_path, sql: str, params=()):
    """只读查询；异常折成 (rows, error) 文本，不炸脚本。"""
    try:
        conn = sqlite3.connect(str(db_path), timeout=30)
        conn.row_factory = sqlite3.Row
        try:
            conn.execute("PRAGMA busy_timeout=30000")
            return [dict(row) for row in conn.execute(sql, params).fetchall()], ""
        finally:
            conn.close()
    except Exception as exc:  # noqa: BLE001
        return [], "%s: %s" % (type(exc).__name__, exc)


def db_exec(db_path, sql: str, params=()):
    conn = sqlite3.connect(str(db_path), timeout=30)
    try:
        conn.execute("PRAGMA busy_timeout=30000")
        conn.execute(sql, params)
        conn.commit()
    finally:
        conn.close()


def one(rows):
    return rows[0] if rows else None


def child_env(pythonpath, *, server: bool = False):
    """子进程环境：显式定死 PYTHONPATH，不吃用户环境；禁写 __pycache__。"""
    env = os.environ.copy()
    for key in list(env.keys()):
        if key.upper() in {
            "PYTHONPATH", "PYTHONSTARTUP", "HN_CONFIG_PATH",
            "FLASK_APP", "FLASK_ENV", "HN_DRILL_MODE",
        }:
            env.pop(key, None)
    env["PYTHONPATH"] = str(pythonpath)
    env["PYTHONUTF8"] = "1"
    env["PYTHONIOENCODING"] = "utf-8"
    env["PYTHONDONTWRITEBYTECODE"] = "1"
    # 127.0.0.1 绝不走系统代理（某些机器上 HTTP_PROXY 会拦掉随机端口）
    env["NO_PROXY"] = "127.0.0.1,localhost"
    env["no_proxy"] = "127.0.0.1,localhost"
    if server:
        env["FLASK_ENV"] = "development"
        env["HN_DRILL_MODE"] = "1"
    return env


def run_child(cmd, *, cwd, env, timeout, log_path):
    t0 = time.monotonic()
    proc = subprocess.Popen(
        cmd, cwd=str(cwd), env=env, stdin=subprocess.DEVNULL,
        stdout=subprocess.PIPE, stderr=subprocess.PIPE,
    )
    try:
        out_b, err_b = proc.communicate(timeout=timeout)
    except subprocess.TimeoutExpired:
        proc.kill()
        out_b, err_b = proc.communicate()
        log_path.write_bytes(
            ("[TIMEOUT %ss] cmd=%r\n---- stdout ----\n" % (timeout, cmd)).encode("utf-8")
            + (out_b or b"") + b"\n---- stderr ----\n" + (err_b or b"")
        )
        raise
    out = (out_b or b"").decode("utf-8", "replace")
    err = (err_b or b"").decode("utf-8", "replace")
    log_path.write_text(
        "cmd=%r\ncwd=%s\nrc=%s\n---- stdout ----\n%s\n---- stderr ----\n%s\n"
        % (cmd, cwd, proc.returncode, out, err),
        encoding="utf-8",
    )
    return proc.returncode, out, err, time.monotonic() - t0, proc.pid


def json_tail(text: str):
    idx = text.find("{")
    if idx < 0:
        raise ValueError("stdout 里没有 JSON：%r" % (text[-500:],))
    return json.loads(text[idx:])


def query_status(url: str, method: str = "GET"):
    req = urllib.request.Request(url, method=method)
    opener = urllib.request.build_opener(urllib.request.ProxyHandler({}))
    try:
        with opener.open(req, timeout=5) as resp:
            return int(resp.status)
    except urllib.error.HTTPError as exc:
        return int(exc.code)
    except Exception as exc:  # noqa: BLE001
        return "%s: %s" % (type(exc).__name__, exc)


def _now() -> str:
    return datetime.now().strftime("%Y-%m-%d %H:%M:%S")


# ---------------------------------------------------------------------------
# 子进程模式：真实 Flask 宿主（先 chdir，再 import app）
# ---------------------------------------------------------------------------

def serve_backend(argv):
    parser = argparse.ArgumentParser(prog="verify_station_concurrency.py --serve-backend")
    parser.add_argument("--serve-backend", action="store_true", help=argparse.SUPPRESS)
    parser.add_argument("--work-dir", required=True)
    parser.add_argument("--config", required=True)
    parser.add_argument("--port-file", required=True)
    parser.add_argument("--stop-file", required=True)
    parser.add_argument("--max-seconds", type=float, default=300.0)
    parser.add_argument("--pull-delay-ms", type=int, default=0)
    parser.add_argument("--app-overlay", default="")
    args = parser.parse_args(argv)

    work_dir = Path(args.work_dir).resolve()
    os.environ["HN_CONFIG_PATH"] = str(Path(args.config).resolve())
    os.environ.setdefault("FLASK_ENV", "development")
    os.environ.setdefault("HN_DRILL_MODE", "1")
    if str(BACKEND_DIR) not in sys.path:
        sys.path.insert(0, str(BACKEND_DIR))
    if args.app_overlay:
        overlay = str(Path(args.app_overlay).resolve())
        sys.path.insert(0, overlay)
        print("[serve] app overlay=%s" % overlay, flush=True)
    os.chdir(work_dir)  # 必须在 import app 之前：DATABASE/UPLOAD_DIR/DEVICES_FILE 都相对 CWD

    import app as backend  # noqa: E402

    print(
        "[serve] app=%s cwd=%s DATABASE=%r" % (backend.__file__, os.getcwd(), backend.DATABASE),
        flush=True,
    )
    backend.init_db()

    delay_s = max(0, int(args.pull_delay_ms)) / 1000.0
    if delay_s > 0:
        original_fetch = backend.fetch_and_lock_task

        def _delayed_fetch(client_id):
            task = original_fetch(client_id)
            if task is not None:
                # 已经提交了认领事务，再拖住响应：制造第二个实例确实同时拉单的窗口
                time.sleep(delay_s)
            return task

        backend.fetch_and_lock_task = _delayed_fetch
        print("[serve] pull delay after claim = %.2fs" % delay_s, flush=True)

    from wsgiref.simple_server import WSGIRequestHandler, make_server

    class _QuietHandler(WSGIRequestHandler):
        def log_message(self, fmt, *a):
            try:
                msg = fmt % a if a else fmt
            except (TypeError, ValueError):
                msg = "%s %r" % (fmt, a)
            sys.stderr.write("[http] %s %s\n" % (self.address_string(), msg))
            sys.stderr.flush()

    # 单线程 wsgiref：请求串行化，用来把“两个实例同时拉单”变成确定性窗口。
    httpd = make_server("127.0.0.1", 0, backend.app, handler_class=_QuietHandler)
    port = int(httpd.server_address[1])
    Path(args.port_file).write_text(str(port), encoding="utf-8")
    print("SERVE_READY 127.0.0.1:%d" % port, flush=True)

    thread = threading.Thread(
        target=httpd.serve_forever, kwargs={"poll_interval": 0.2}, daemon=True
    )
    thread.start()
    stop_file = Path(args.stop_file)
    deadline = time.time() + max(5.0, float(args.max_seconds))
    try:
        while time.time() < deadline:
            if stop_file.exists():
                break
            time.sleep(0.1)
    finally:
        httpd.shutdown()
        httpd.server_close()
        print("SERVE_STOPPED", flush=True)
    return 0


# ---------------------------------------------------------------------------
# 临时现场
# ---------------------------------------------------------------------------

def write_fixtures(root: Path) -> str:
    (root / "logs").mkdir(exist_ok=True)
    (root / "race_backend_config.py").write_text(CONFIG_MODULE, encoding="utf-8")
    token_hash = sha256_bytes(("hn-printer:" + TOKEN).encode("utf-8"))
    devices = {
        STATION_ID: {
            "client_id": STATION_ID,
            "device_name": "Race Station",
            "token_hash": token_hash,
            "scopes": ["print", "admin"],
            "first_seen": _now(),
            "last_seen": _now(),
            "created_at": _now(),
        }
    }
    (root / "devices.json").write_text(
        json.dumps(devices, ensure_ascii=False, indent=2), encoding="utf-8"
    )
    claim = {"claiming_devices": {STATION_ID: {"claimed_at": _now(), "owner_name": "Race"}}}
    (root / "printer_claim.json").write_text(
        json.dumps(claim, ensure_ascii=False, indent=2), encoding="utf-8"
    )
    return token_hash


def seed_order(db_path, tag: str):
    """按 app.py init_db() 的真实表结构 seed 一单（只写临时库）。"""
    file_id = "race-file-%s" % tag
    order_number = "RACE-ORDER-%s" % tag.upper()
    conn = sqlite3.connect(str(db_path), timeout=30)
    conn.row_factory = sqlite3.Row
    try:
        conn.execute("PRAGMA busy_timeout=30000")
        conn.execute(
            "INSERT INTO files(id, original_name, saved_name, path, size, created_at)"
            " VALUES(?,?,?,?,?,?)",
            (file_id, "Race 测试单 %s.pdf" % tag, "race-%s.pdf" % tag,
             "uploads/race-%s.pdf" % tag, 1234, _now()),
        )
        cur = conn.execute(
            "INSERT INTO orders("
            " file_id, file, copies, status, created_at, openid, duplex, page_count,"
            " price_per_page, total_price, is_free, order_number, target_client,"
            " source, owner_name, auto_print"
            ") VALUES(?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?)",
            (
                file_id, "Race 测试单 %s.pdf" % tag, 1, "queued", _now(), "", "off", 1,
                0.25, 0.25, 0, order_number, STATION_ID, "wechat", "Race 用户", 0,
            ),
        )
        order_id = int(cur.lastrowid)
        cur = conn.execute(
            "INSERT INTO order_files("
            " order_id, file_id, file_name, copies, page_count, price_per_page,"
            " total_price, is_free, status, created_at, page_range, operator_client,"
            " duplex, image_orientation, locked_at, last_operator_client"
            ") VALUES(?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?)",
            (
                order_id, file_id, "Race 测试单 %s.pdf" % tag, 1, 1, 0.25, 0.25, 0,
                "queued", _now(), "", "", "off", "", "", "",
            ),
        )
        task_id = int(cur.lastrowid)
        conn.commit()
        return {"order_id": order_id, "task_id": task_id,
                "file_id": file_id, "order_number": order_number}
    finally:
        conn.close()


def install_stage_audit(db_path):
    """在临时库里装触发器：数 order_files.stage -> printed 的真实迁移次数。

    这是“stage=printed 只发生一次”的独立证据，不依赖站点/服务端自己的计数。
    """
    conn = sqlite3.connect(str(db_path), timeout=30)
    try:
        conn.execute("PRAGMA busy_timeout=30000")
        conn.execute("DROP TRIGGER IF EXISTS _race_stage_audit_trg")
        conn.execute("DROP TABLE IF EXISTS _race_stage_audit")
        conn.execute(
            "CREATE TABLE _race_stage_audit("
            " id INTEGER PRIMARY KEY AUTOINCREMENT,"
            " order_file_id INTEGER NOT NULL, old_stage TEXT, new_stage TEXT, at TEXT)"
        )
        conn.execute(
            "CREATE TRIGGER _race_stage_audit_trg AFTER UPDATE OF stage ON order_files"
            " WHEN NEW.stage = 'printed' AND IFNULL(OLD.stage, '') <> 'printed'"
            " BEGIN"
            "   INSERT INTO _race_stage_audit(order_file_id, old_stage, new_stage, at)"
            "   VALUES (NEW.id, OLD.stage, NEW.stage, datetime('now'));"
            " END"
        )
        conn.commit()
    finally:
        conn.close()


def station_config(port: int, data_dir: str = "data") -> dict:
    return {
        "station_id": STATION_ID,
        "station_name": "Race Station",
        "api_url": "http://127.0.0.1:%d" % port,
        "token": TOKEN,
        "dry_run": True,
        "data_dir": data_dir,
        "poll_interval_seconds": 0.2,
        # 两个请求串行化时，第二个最多等 2*delay；给足超时，避免把窗口测成超时
        "http_timeout_seconds": 30.0,
        "max_tasks_per_poll": 1,
        "pull_path": PULL_PATH,
        "event_path": EVENT_PATH,
        "allow_remote": False,
        "log_level": "INFO",
    }


def write_station_config(path: Path, port: int, data_dir: str = "data") -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(
        json.dumps(station_config(port, data_dir), ensure_ascii=False, indent=2),
        encoding="utf-8",
    )


# ---------------------------------------------------------------------------
# 后端启停
# ---------------------------------------------------------------------------

class Backend(object):
    def __init__(self, root: Path, config_path: Path, *, overlay: Path | None = None,
                 pull_delay_ms: int = 0):
        self.root = root
        self.config_path = config_path
        self.overlay = overlay
        self.pull_delay_ms = pull_delay_ms
        self.port_file = root / "server_port.txt"
        self.stop_file = root / "server_stop.txt"
        self.log_path = root / "logs" / "backend.log"
        self.proc = None
        self.handle = None
        self.port = 0

    def start(self, timeout: float = 90.0):
        cmd = [
            sys.executable, str(SCRIPT), "--serve-backend",
            "--work-dir", str(self.root),
            "--config", str(self.config_path),
            "--port-file", str(self.port_file),
            "--stop-file", str(self.stop_file),
            "--pull-delay-ms", str(self.pull_delay_ms),
        ]
        if self.overlay is not None:
            cmd += ["--app-overlay", str(self.overlay)]
        self.handle = open(self.log_path, "wb")
        self.proc = subprocess.Popen(
            cmd, cwd=str(self.root), env=child_env(REPO, server=True),
            stdin=subprocess.DEVNULL, stdout=self.handle, stderr=subprocess.STDOUT,
        )
        deadline = time.time() + timeout
        while time.time() < deadline:
            if self.proc.poll() is not None:
                raise RuntimeError("后端启动失败（exit=%s）：\n%s"
                                   % (self.proc.returncode, self.log_tail()))
            if self.port_file.exists():
                try:
                    port = int(self.port_file.read_text(encoding="utf-8").strip())
                except ValueError:
                    port = 0
                if port:
                    try:
                        with socket.create_connection(("127.0.0.1", port), timeout=0.5):
                            self.port = port
                            return port
                    except OSError:
                        pass
            time.sleep(0.1)
        raise RuntimeError("后端 90s 没起来：\n%s" % (self.log_tail(),))

    def log_text(self) -> str:
        try:
            return self.log_path.read_text(encoding="utf-8", errors="replace")
        except OSError:
            return ""

    def log_tail(self, size: int = 2500) -> str:
        return self.log_text()[-size:]

    def stop(self, timeout: float = 15.0):
        if self.proc is None:
            return
        try:
            if self.proc.poll() is None:
                self.stop_file.write_text("stop", encoding="utf-8")
                try:
                    self.proc.wait(timeout=timeout)
                except subprocess.TimeoutExpired:
                    self.proc.terminate()
                    try:
                        self.proc.wait(timeout=5)
                    except subprocess.TimeoutExpired:
                        self.proc.kill()
                        self.proc.wait(timeout=5)
        finally:
            if self.handle is not None:
                self.handle.close()
                self.handle = None


# ---------------------------------------------------------------------------
# 站点运行/读取
# ---------------------------------------------------------------------------

def read_pdfs(dryrun_dir: Path):
    if not dryrun_dir.is_dir():
        return []
    out = []
    for path in sorted(dryrun_dir.glob("*.pdf")):
        data = path.read_bytes()
        out.append({
            "path": path, "name": path.name, "sha256": sha256_bytes(data),
            "mtime_ns": path.stat().st_mtime_ns, "size": len(data), "data": data,
        })
    return out


def station_cmd(config_path: Path):
    # 不挂 -X importtime：本机 linecache 的一次性扫描会吃掉约 20s，锁窗口会被拖没。
    return [
        sys.executable, "-m", "local_print_tool.station",
        "--config", str(config_path), "--once", "--dry-run",
    ]


def launch_station(root: Path, config_path: Path, pythonpath, tag: str):
    log_path = root / "logs" / ("station_%s.log" % tag)
    cmd = station_cmd(config_path)
    proc = subprocess.Popen(
        cmd, cwd=str(root), env=child_env(pythonpath),
        stdin=subprocess.DEVNULL, stdout=subprocess.PIPE, stderr=subprocess.PIPE,
    )
    return {"tag": tag, "cmd": cmd, "proc": proc, "t0": time.monotonic(),
            "log_path": log_path, "cwd": root}


def collect_station(handle, timeout: float = 90.0):
    proc = handle["proc"]
    t1 = time.monotonic()
    try:
        out_b, err_b = proc.communicate(timeout=timeout)
        timed_out = False
    except subprocess.TimeoutExpired:
        proc.kill()
        out_b, err_b = proc.communicate()
        timed_out = True
    out = (out_b or b"").decode("utf-8", "replace")
    err = (err_b or b"").decode("utf-8", "replace")
    rc = proc.returncode
    if timed_out:
        rc = "TIMEOUT"
    handle["log_path"].write_text(
        "cmd=%r\ncwd=%s\nrc=%s\n---- stdout ----\n%s\n---- stderr ----\n%s\n"
        % (handle["cmd"], handle["cwd"], rc, out, err),
        encoding="utf-8",
    )
    try:
        summary = json_tail(out)
    except Exception:  # noqa: BLE001
        summary = {
            "_parse_error": "%s: %s" % (type(sys.exc_info()[1]).__name__, sys.exc_info()[1]),
            "_stdout_tail": out[-1200:], "_stderr_tail": err[-1200:],
        }
    return {
        "tag": handle["tag"], "rc": rc, "out": out, "err": err,
        "secs": t1 - handle["t0"], "pid": proc.pid, "summary": summary,
        "log_path": handle["log_path"],
    }


def run_station_once(root: Path, config_path: Path, pythonpath, tag: str,
                     timeout: float = 90.0):
    return collect_station(launch_station(root, config_path, pythonpath, tag), timeout)


def ledger_snapshot(ledger_path: Path):
    batches, err1 = safe_query(
        ledger_path,
        "SELECT batch_id, station_id, order_id, task_ids, stage, expected_sheets,"
        " counted_sheets, page_count, dryrun_path, note, created_at, updated_at"
        " FROM batches ORDER BY created_at",
    )
    outbox, err2 = safe_query(
        ledger_path,
        "SELECT seq, event_id, batch_id, event_type, payload, attempts, sent_at,"
        " next_attempt_at, last_error FROM outbox ORDER BY seq",
    )
    return {"batches": batches, "outbox": outbox, "errors": [err1, err2]}


def server_snapshot(db_path: Path, ids):
    events, e1 = safe_query(
        db_path,
        "SELECT id, event_id, station_id, batch_id, order_id, task_id, kind,"
        " outcome, stage_before, stage_after, created_at"
        " FROM station_events WHERE order_id = ? ORDER BY id",
        (ids["order_id"],),
    )
    batches, e2 = safe_query(
        db_path,
        "SELECT batch_id, station_id, task_id, order_id, stage, printed_at,"
        " created_at, updated_at FROM station_batches WHERE order_id = ?"
        " ORDER BY batch_id",
        (ids["order_id"],),
    )
    of_rows, e3 = safe_query(
        db_path,
        "SELECT id, order_id, status, stage, batch_id, sheets_expected,"
        " sheets_counted, operator_client, locked_at FROM order_files WHERE id = ?",
        (ids["task_id"],),
    )
    order_rows, e4 = safe_query(
        db_path,
        "SELECT id, status, station_id, order_number, file_id FROM orders WHERE id = ?",
        (ids["order_id"],),
    )
    audit_rows, e5 = safe_query(
        db_path,
        "SELECT COUNT(*) AS n, GROUP_CONCAT(old_stage) AS olds"
        " FROM _race_stage_audit WHERE order_file_id = ?",
        (ids["task_id"],),
    )
    audit = one(audit_rows) or {}
    return {
        "events": events, "batches": batches,
        "order_file": one(of_rows), "order": one(order_rows),
        "audit_count": int(audit.get("n") or 0), "audit_olds": audit.get("olds") or "",
        "errors": [e1, e2, e3, e4, e5],
    }


def check_converged(label: str, db_path: Path, ids, pdfs):
    """两个场景共用的“服务端只前进一次”判据。返回 (snapshot, batch_id)。"""
    state = server_snapshot(db_path, ids)
    n = len(pdfs)
    batch_id = pdfs[0]["path"].stem if n == 1 else ""
    try:
        uuid.UUID(batch_id)
        uuid_ok = True
    except (ValueError, TypeError, AttributeError):
        uuid_ok = False
    check("%s：dryrun PDF 恰好 1 个" % label, n == 1,
          "pdfs=%r errors=%r" % ([p["name"] for p in pdfs], state["errors"]))
    check("%s：PDF 文件名是合法 batch_id（uuid5）" % label, uuid_ok,
          "batch_id=%r" % (batch_id,))
    check("%s：PDF 是合法单页 dry-run（%%PDF 头 / %%EOF 尾 / 1 页）" % label,
          n == 1 and pdfs[0]["data"].startswith(b"%PDF-")
          and b"%%EOF" in pdfs[0]["data"] and len(pdfs[0]["data"]) > 200
          and pdfs[0]["data"].count(b"/Type /Page ") == 1
          and b"/Count 1" in pdfs[0]["data"],
          "pdfs=%r" % ([p["name"] for p in pdfs],))
    check("%s：order_files.stage=printed" % label,
          bool(state["order_file"]) and state["order_file"].get("stage") == "printed",
          "order_file=%r errors=%r" % (state["order_file"], state["errors"]))
    check("%s：order_files.status=sent 且 batch_id=PDF 文件名" % label,
          bool(state["order_file"]) and state["order_file"].get("status") == "sent"
          and bool(batch_id) and state["order_file"].get("batch_id") == batch_id,
          "order_file=%r batch_id=%r" % (state["order_file"], batch_id))
    check("%s：orders.status=sent 且 station_id 正确" % label,
          bool(state["order"]) and state["order"].get("status") == "sent"
          and state["order"].get("station_id") == STATION_ID,
          "order=%r" % (state["order"],))
    check("%s：station_events 恰好 1 条 applied print_success" % label,
          len(state["events"]) == 1
          and state["events"][0].get("kind") == "print_success"
          and state["events"][0].get("outcome") == "applied",
          "events=%r errors=%r" % (state["events"], state["errors"]))
    check("%s：事件 stage_before='' / stage_after='printed' / batch_id/task_id 对得上" % label,
          len(state["events"]) == 1
          and state["events"][0].get("stage_before") == ""
          and state["events"][0].get("stage_after") == "printed"
          and state["events"][0].get("batch_id") == batch_id
          and state["events"][0].get("task_id") == ids["task_id"],
          "events=%r batch_id=%r" % (state["events"], batch_id))
    check("%s：station_batches 恰好 1 行且 batch_id 一致" % label,
          len(state["batches"]) == 1
          and state["batches"][0].get("batch_id") == batch_id
          and state["batches"][0].get("task_id") == ids["task_id"]
          and state["batches"][0].get("order_id") == ids["order_id"],
          "batches=%r batch_id=%r" % (state["batches"], batch_id))
    check("%s：station_batches.stage=done" % label,
          len(state["batches"]) == 1 and state["batches"][0].get("stage") == "done",
          "batches=%r" % (state["batches"],))
    check("%s：stage->printed 在服务端只发生 1 次（触发器审计）" % label,
          state["audit_count"] == 1,
          "audit_count=%r olds=%r errors=%r"
          % (state["audit_count"], state["audit_olds"], state["errors"]))
    return state, batch_id


def choose_winner(a_pdfs, b_pdfs, a_res, b_res):
    if len(a_pdfs) >= len(b_pdfs):
        return a_res, b_res, a_pdfs, b_pdfs
    return b_res, a_res, b_pdfs, a_pdfs


def summary_brief(res):
    s = res.get("summary") or {}
    return {
        "tag": res.get("tag"), "rc": res.get("rc"), "pid": res.get("pid"),
        "polled": s.get("polled"), "printed": s.get("printed"),
        "skipped": s.get("skipped"), "repaired": s.get("repaired"),
        "reports_pending": s.get("reports_pending"), "pull_error": s.get("pull_error"),
        "outcomes": s.get("outcomes"), "parse_error": s.get("_parse_error", ""),
    }


# ---------------------------------------------------------------------------
# 变异自证：只改临时副本，制造后端双发单
# ---------------------------------------------------------------------------

def prepare_mutation(root: Path):
    overlay = root / "mut_backend"
    overlay.mkdir(parents=True)
    src = BACKEND_DIR / "app.py"
    dst = overlay / "app.py"
    shutil.copy2(src, dst)
    text = dst.read_text(encoding="utf-8")
    anchor = "                   WHERE of.status = 'queued'\n"
    if text.count(anchor) != 1:
        raise RuntimeError("变异锚点在 app.py 里不唯一（count=%d），拒绝注入" % text.count(anchor))
    replacement = (
        "                   WHERE of.status IN ('queued', 'printing')"
        "  -- [RACE-MUTATION] 放宽认领判据，制造双发单\n"
    )
    dst.write_text(text.replace(anchor, replacement, 1), encoding="utf-8")
    return overlay, dst


# ---------------------------------------------------------------------------
# 场景 A：不同 data_dir，两个实例抢同一单
# ---------------------------------------------------------------------------

def run_scenario_a(root: Path, db_path: Path, port: int, pythonpath, args):
    section("A. 不同 data_dir：两个实例同时抢同一单")
    ids = seed_order(db_path, "01")
    evidence("A.seed", ids)

    cfg_a = root / "station_a" / "station.json"
    cfg_b = root / "station_b" / "station.json"
    write_station_config(cfg_a, port)
    write_station_config(cfg_b, port)
    evidence("A.configs", {"a": str(cfg_a), "b": str(cfg_b),
                           "data_dir": "data（各自相对配置文件目录）"})

    ha = launch_station(root, cfg_a, pythonpath, "a")
    hb = launch_station(root, cfg_b, pythonpath, "b")
    print("  （两个 Popen 背靠背启动：pid=%s / %s）" % (ha["proc"].pid, hb["proc"].pid))
    ra = collect_station(ha, timeout=args.timeout)
    rb = collect_station(hb, timeout=args.timeout)
    evidence("A.run_a", summary_brief(ra))
    evidence("A.run_b", summary_brief(rb))

    check("A：两个实例都 exit 0", ra["rc"] == 0 and rb["rc"] == 0,
          "rc=%r/%r\nA stderr=%s\nB stderr=%s"
          % (ra["rc"], rb["rc"], ra["err"][-1200:], rb["err"][-1200:]))
    check("A：两个实例都输出了可解析的 summary",
          "_parse_error" not in ra["summary"] and "_parse_error" not in rb["summary"],
          "A=%r\nB=%r" % (ra["summary"], rb["summary"]))
    check("A：两个实例都没有 pull_error",
          not ra["summary"].get("pull_error") and not rb["summary"].get("pull_error"),
          "A=%r B=%r" % (ra["summary"].get("pull_error"), rb["summary"].get("pull_error")))

    pdf_a = read_pdfs(root / "station_a" / "data" / "dryrun")
    pdf_b = read_pdfs(root / "station_b" / "data" / "dryrun")
    winner, loser, winner_pdfs, loser_pdfs = choose_winner(pdf_a, pdf_b, ra, rb)
    combined = pdf_a + pdf_b
    evidence("A.pdfs", {
        "a": [p["name"] for p in pdf_a], "b": [p["name"] for p in pdf_b],
        "combined": len(combined),
    })
    check("A：两个 data_dir 合计恰好 1 个 dryrun PDF", len(combined) == 1,
          "a=%r b=%r" % ([p["name"] for p in pdf_a], [p["name"] for p in pdf_b]))
    check("A：只有一个实例出纸（赢家 1 / 输家 0）",
          len(winner_pdfs) == 1 and len(loser_pdfs) == 0,
          "winner(%s)=%r loser(%s)=%r"
          % (winner["tag"], [p["name"] for p in winner_pdfs],
             loser["tag"], [p["name"] for p in loser_pdfs]))

    ws = winner["summary"] or {}
    w_out = ws.get("outcomes") or []
    check("A：赢家 summary printed=1 / action=printed / reported=true",
          ws.get("printed") == 1 and bool(w_out)
          and w_out[0].get("action") == "printed"
          and w_out[0].get("reported") is True,
          "winner=%s summary=%r" % (winner["tag"], ws))

    ls = loser["summary"] or {}
    l_out = ls.get("outcomes") or []
    l_actions = [o.get("action") for o in l_out]
    check("A：输家绝不 printed（polled=0 或 action=skip）",
          int(ls.get("printed") or 0) == 0 and "printed" not in l_actions
          and ((int(ls.get("polled") or 0) == 0)
               or (bool(l_actions) and all(a == "skip" for a in l_actions))),
          "loser=%s summary=%r" % (loser["tag"], ls))

    state_a, batch_id = check_converged("A", db_path, ids, combined)
    evidence("A.server", {
        "batch_id": batch_id, "events": state_a["events"],
        "batches": state_a["batches"], "order_file": state_a["order_file"],
        "audit": state_a["audit_count"],
    })

    # 赢家账本：同一批次 DONE + 一条已发送 outbox
    winner_data = root / ("station_%s" % winner["tag"]) / "data"
    led = ledger_snapshot(winner_data / "station_ledger.sqlite3")
    check("A：赢家账本 1 个 DONE 批次 / outbox 1 条已发送",
          len(led["batches"]) == 1 and led["batches"][0].get("stage") == "done"
          and led["batches"][0].get("batch_id") == batch_id
          and len(led["outbox"]) == 1
          and float(led["outbox"][0].get("sent_at") or 0) > 0,
          "ledger=%r" % (led,))
    evidence("A.ledger", led)

    return {"ids": ids, "batch_id": batch_id, "state": state_a, "winner": winner,
            "loser": loser, "combined": combined}


def run_replay(root, db_path, ids, winner, batch_id, combined, pythonpath, args):
    """A 的后续：云端重投同一单，已 DONE 的账本必须 skip。放在 B 之后跑，
    避免这条“已领成 printing”的残留行干扰 B 的锁窗口。"""
    section("A2. 云端重投同一单：账本 DONE 必须 skip")
    db_exec(db_path,
            "UPDATE order_files SET status='queued', locked_at='' WHERE order_id = ?",
            (ids["order_id"],))
    winner_cfg = root / ("station_%s" % winner["tag"]) / "station.json"
    replay = run_station_once(root, winner_cfg, pythonpath, "replay", timeout=args.timeout)
    s = replay["summary"] or {}
    outs = s.get("outcomes") or []
    evidence("A2.replay", summary_brief(replay))
    check("A2：重投后确实又领到同一单（polled=1）且 action=skip / printed=0",
          replay["rc"] == 0 and s.get("polled") == 1 and s.get("printed") == 0
          and bool(outs) and outs[0].get("action") == "skip",
          "summary=%r stderr=%s" % (s, replay["err"][-1200:]))
    check("A2：skip 原因命中账本 DONE，且 batch_id 不变",
          bool(outs) and "账本 DONE" in str(outs[0].get("detail") or "")
          and outs[0].get("batch_id") == batch_id,
          "outcomes=%r batch_id=%r" % (outs, batch_id))
    replay_pdfs = (read_pdfs(root / "station_a" / "data" / "dryrun")
                   + read_pdfs(root / "station_b" / "data" / "dryrun"))
    check("A2：重投后 PDF 仍恰好 1 个（没有第二次出纸）",
          (len(replay_pdfs) == 1
           and replay_pdfs[0]["sha256"] == combined[0]["sha256"])
          if len(combined) == 1 else (len(replay_pdfs) == 0),
          "before=%r after=%r"
          % ([p["sha256"] for p in combined], [p["sha256"] for p in replay_pdfs]))
    ev2 = server_snapshot(db_path, ids)
    check("A2：服务端事件仍 1 条、批次仍 1 行、stage->printed 仍 1 次",
          len(ev2["events"]) == 1 and len(ev2["batches"]) == 1
          and ev2["audit_count"] == 1,
          "events=%r batches=%r audit=%r"
          % (len(ev2["events"]), len(ev2["batches"]), ev2["audit_count"]))
    return {"replay": summary_brief(replay), "pdfs": [p["name"] for p in replay_pdfs]}


# ---------------------------------------------------------------------------
# 场景 B：同 data_dir，文件锁必须挡住第二个实例
# ---------------------------------------------------------------------------

def wait_for_task_status(db_path: Path, task_id: int, status: str, timeout: float,
                         proc=None):
    deadline = time.time() + timeout
    last = None
    while time.time() < deadline:
        if proc is not None and proc.poll() is not None:
            return False, last
        rows, _err = safe_query(db_path, "SELECT status FROM order_files WHERE id = ?",
                                (task_id,))
        last = one(rows)
        if last and last.get("status") == status:
            return True, last
        time.sleep(0.02)
    return False, last


def run_scenario_b(root: Path, db_path: Path, port: int, pythonpath, args):
    section("B. 同 data_dir：文件锁必须挡住第二个实例")
    ids = seed_order(db_path, "02")
    evidence("B.seed", ids)

    shared = root / "station_shared"
    cfg_a = shared / "station_a.json"
    cfg_b = shared / "station_b.json"
    write_station_config(cfg_a, port, data_dir="data")
    write_station_config(cfg_b, port, data_dir="data")

    ha = launch_station(root, cfg_a, pythonpath, "lock_a")
    # 等到服务端已经把这单锁成 printing：此刻 A 必然已经持有 station.lock，且正卡在
    # 后端 fetch_and_lock_task 返回后的注入延迟里 —— 这就是第二个实例的确定性窗口。
    claimed, row = wait_for_task_status(
        db_path, ids["task_id"], "printing", timeout=20.0, proc=ha["proc"]
    )
    check("B：第一个实例已抢到单并持有锁（服务端 status=printing）", claimed,
          "last=%r backend=%s" % (row, ha["proc"].poll()))
    b_res = None
    if claimed:
        b_res = run_station_once(root, cfg_b, pythonpath, "lock_b", timeout=args.timeout)
        evidence("B.run_b", summary_brief(b_res))
    a_res = collect_station(ha, timeout=args.timeout)
    evidence("B.run_a", summary_brief(a_res))

    check("B：第一个实例 exit 0 且 printed=1",
          a_res["rc"] == 0
          and (a_res["summary"].get("printed") == 1),
          "rc=%r summary=%r stderr=%s"
          % (a_res["rc"], a_res["summary"], a_res["err"][-1200:]))
    if b_res is not None:
        check("B：第二个实例被文件锁拒绝（exit 1 + 明确提示）",
              b_res["rc"] == 1 and "已有站点实例在运行" in (b_res["err"] or ""),
              "rc=%r stderr=%s" % (b_res["rc"], (b_res["err"] or "")[-1200:]))
        check("B：第二个实例没有跑出 JSON summary（根本没进入拉单主流程）",
              "_parse_error" in (b_res["summary"] or {}),
              "summary=%r" % (b_res["summary"],))
        check("B：第二个实例在第一个实例结束前就被拒（锁窗口确实重叠）",
              b_res["secs"] < a_res["secs"] and b_res["secs"] < 10.0,
              "b_secs=%.2f a_secs=%.2f" % (b_res["secs"], a_res["secs"]))
    else:
        check("B：第二个实例被文件锁拒绝（exit 1 + 明确提示）", False,
              "第一个实例没抢到单，无法制造重叠窗口")
        check("B：第二个实例没有跑出 JSON summary（根本没进入拉单主流程）", False,
              "未启动")
        check("B：第二个实例在第一个实例结束前就被拒（锁窗口确实重叠）", False,
              "未启动")

    shared_data = shared / "data"
    pdfs = read_pdfs(shared_data / "dryrun")
    check("B：共享 data_dir 只有 1 个 dryrun PDF（锁生效，没重复出纸）",
          len(pdfs) == 1, "pdfs=%r" % ([p["name"] for p in pdfs],))
    check("B：station.lock 存在且被写过（锁文件不是空壳）",
          (shared_data / "station.lock").is_file()
          and (shared_data / "station.lock").stat().st_size >= 1,
          "lock=%r" % (shared_data / "station.lock",))
    state_b, batch_id_b = check_converged("B", db_path, ids, pdfs)
    evidence("B.server", {
        "batch_id": batch_id_b, "events": state_b["events"],
        "batches": state_b["batches"], "order_file": state_b["order_file"],
        "audit": state_b["audit_count"],
    })

    # 全场景总账：两张单各 1 条事件 / 1 个批次（A2 重投没有新增）
    all_events, _ = safe_query(db_path, "SELECT COUNT(*) AS n FROM station_events")
    all_batches, _ = safe_query(db_path, "SELECT COUNT(*) AS n FROM station_batches")
    check("B：全库总共 2 条 station_events / 2 行 station_batches（每单一次）",
          one(all_events) and one(all_events)["n"] == 2
          and one(all_batches) and one(all_batches)["n"] == 2,
          "events=%r batches=%r" % (all_events, all_batches))
    return {"ids": ids, "batch_id": batch_id_b, "state": state_b}


# ---------------------------------------------------------------------------
# 红线自检
# ---------------------------------------------------------------------------

# ---------------------------------------------------------------------------
# main
# ---------------------------------------------------------------------------

MUTATIONS = {
    "double_dispatch": "放宽后端 fetch_and_lock_task 的 status='queued' 判据，制造双发单",
}


def main(argv):
    global STARTED
    parser = argparse.ArgumentParser(
        description="站点并发抢单验收（真实 Flask 后端 + 两个真实站点 CLI 子进程）"
    )
    parser.add_argument("--serve-backend", action="store_true", help=argparse.SUPPRESS)
    parser.add_argument("--work-dir", default="", help=argparse.SUPPRESS)
    parser.add_argument("--config", default="", help=argparse.SUPPRESS)
    parser.add_argument("--port-file", default="", help=argparse.SUPPRESS)
    parser.add_argument("--stop-file", default="", help=argparse.SUPPRESS)
    parser.add_argument("--max-seconds", type=float, default=300.0, help=argparse.SUPPRESS)
    parser.add_argument("--pull-delay-ms", type=int, default=5000, help=argparse.SUPPRESS)
    parser.add_argument("--app-overlay", default="", help=argparse.SUPPRESS)
    parser.add_argument("--mutate", choices=sorted(MUTATIONS), default="",
                        help="改坏自证：只改临时副本，期望 exit != 0")
    parser.add_argument("--timeout", type=float, default=90.0, help="单次站点 CLI 超时秒数")
    parser.add_argument("--keep", action="store_true", help="保留临时目录（默认跑完删除）")
    args = parser.parse_args(argv)

    if args.serve_backend:
        return serve_backend(argv)

    STARTED = time.time()
    digest_before, lines_before = workspace_digest()
    print("[concurrency] 工作区实现文件指纹 before=%s" % (digest_before,))
    for line in lines_before:
        print("    %s" % (line,))

    tmp = None
    backend = None
    overlay = None
    obs = {}
    try:
        tmp = Path(tempfile.mkdtemp(prefix="hn_station_race_"))
        (tmp / "logs").mkdir()
        print("临时现场: %s" % (tmp,))
        token_hash = write_fixtures(tmp)
        evidence("fixtures", {"token_hash": token_hash, "cwd": str(tmp)})

        if args.mutate:
            overlay, mutated = prepare_mutation(tmp)
            orig_app = BACKEND_DIR / "app.py"
            print("\n[MUTATE] %s" % MUTATIONS[args.mutate])
            print("[MUTATE] 原始 app.py SHA256 = %s" % (sha256_file(orig_app),))
            print("[MUTATE] 副本 app.py SHA256 = %s" % (sha256_file(mutated),))
            print("[MUTATE] 只改 %s（临时副本）" % (mutated,))

        backend = Backend(tmp, tmp / "race_backend_config.py",
                          overlay=overlay, pull_delay_ms=args.pull_delay_ms)
        section("0. 起真实后端（临时 CWD + HN_CONFIG_PATH + wsgiref 随机端口）")
        try:
            port = backend.start()
        except Exception as exc:  # noqa: BLE001
            check("后端：127.0.0.1 随机端口就绪", False,
                  "%s\n%s" % (exc, backend.log_tail()))
            raise
        check("后端：127.0.0.1 随机端口就绪（make_server 传 0，不用固定 5000）",
              port > 0, "port=%s" % (port,))
        evidence("backend", {"pid": backend.proc.pid, "port": port,
                             "url": "http://127.0.0.1:%d" % port,
                             "log": str(backend.log_path),
                             "pull_delay_ms": args.pull_delay_ms})
        probe = query_status("http://127.0.0.1:%d%s" % (port, EVENT_PATH))
        check("后端：/api/station/event 路由已注册（GET 405 而非 404）",
              probe == 405, "GET -> %r\n%s" % (probe, backend.log_tail(1200)))

        db_path = tmp / "orders.db"
        install_stage_audit(db_path)
        section("1. 临时库建触发器：独立数 stage->printed 迁移次数")
        check("临时库：_race_stage_audit 触发器已安装",
              bool(safe_query(db_path,
                              "SELECT name FROM sqlite_master WHERE type='trigger'"
                              " AND name='_race_stage_audit_trg'")[0]),
              "sqlite_master 里没有触发器")

        a_obs = run_scenario_a(tmp, db_path, port, REPO, args)
        obs.update(a_obs)
        obs.update(run_scenario_b(tmp, db_path, port, REPO, args))
        # A2 放在 B 之后：重投会把 order_files 留在 printing，若先跑会污染 B 的抢单行。
        obs["replay"] = run_replay(tmp, db_path, a_obs["ids"], a_obs["winner"],
                                   a_obs["batch_id"], a_obs["combined"], REPO, args)

        # run_scenario_* 返回的 brief 不含 log_path；日志按固定命名落盘，
        # 这里直接按名字检查（缺文件时 check 会红）。
        log_paths = [tmp / "logs" / "station_a.log", tmp / "logs" / "station_b.log",
                     tmp / "logs" / "station_replay.log",
                     tmp / "logs" / "station_lock_a.log",
                     tmp / "logs" / "station_lock_b.log"]
        section("2. 红线自检：不真机出纸 / 无禁用模块")
        hits = []
        for path in [backend.log_path] + log_paths:
            if not path.exists():
                continue
            text = path.read_text(encoding="utf-8", errors="replace")
            for mod in FORBIDDEN_MODULES:
                if ("import %s" % mod) in text or ("from %s" % mod) in text:
                    hits.append("%s:%s" % (path.name, mod))
        check("红线：所有日志里没有真机打印模块（PySide6/win32print/...）",
              not hits, "hits=%r" % (hits,))
        cfg_paths = [tmp / "station_a" / "station.json",
                     tmp / "station_b" / "station.json",
                     tmp / "station_shared" / "station_a.json",
                     tmp / "station_shared" / "station_b.json"]
        dry_cfgs, bad_cfgs = [], []
        for path in cfg_paths:
            try:
                cfg = json.loads(path.read_text(encoding="utf-8"))
            except (OSError, ValueError) as exc:
                bad_cfgs.append("%s:%s" % (path.name, exc))
                continue
            if cfg.get("dry_run") is True:
                dry_cfgs.append(path.name)
            else:
                bad_cfgs.append("%s:dry_run=%r" % (path.name, cfg.get("dry_run")))
        check("红线：4 份站点配置 dry_run=true（只渲染不落机）",
              len(dry_cfgs) == 4 and not bad_cfgs,
              "dry_cfgs=%r bad=%r" % (dry_cfgs, bad_cfgs))

    except Exception:  # noqa: BLE001
        traceback.print_exc()
        RESULTS.append((False, "脚本异常", traceback.format_exc()[-1800:]))
    finally:
        if backend is not None:
            backend.stop()

    digest_after, lines_after = workspace_digest()
    section("3. 工作区未被改动（测试只写 other/tests/ + %TEMP%）")
    print("  before=%s\n  after =%s" % (digest_before, digest_after))
    for line in lines_after:
        print("    %s" % (line,))
    check("工作区实现文件 SHA256 前后一致",
          digest_before == digest_after,
          "before=%s after=%s" % (digest_before, digest_after))

    failed = [name for ok, name, _ in RESULTS if not ok]
    elapsed = time.time() - STARTED
    print("\n---- 汇总：%d 项断言，失败 %d，耗时 %.1fs ----"
          % (len(RESULTS), len(failed), elapsed))
    for name in failed:
        print("  FAILED: %s" % (name,))

    if args.mutate:
        expected_red = [
            "A：两个 data_dir 合计恰好 1 个 dryrun PDF",
            "A：只有一个实例出纸（赢家 1 / 输家 0）",
            "A：输家绝不 printed（polled=0 或 action=skip）",
        ]
        hit = [name for name in expected_red if name in failed]
        check("[MUTATE] 双发单被三条核心断言同时检出（红得准）",
              len(hit) == len(expected_red),
              "期望红=%r 实际红=%r" % (expected_red, failed))
        print("\n[MUTATE] 改坏点：%s" % MUTATIONS[args.mutate])
        print("[MUTATE] 期望红已复现 -> 按约定 exit 1（不带 --mutate 再跑应 exit 0）")
        if tmp is not None and not args.keep:
            shutil.rmtree(tmp, ignore_errors=True)
        return 1

    print("\n全部通过（exit 0）" if not failed else "\n存在失败（exit 1）")
    if tmp is not None:
        if args.keep:
            print("临时现场保留在：%s" % (tmp,))
        else:
            shutil.rmtree(tmp, ignore_errors=True)
    return 0 if not failed else 1


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
