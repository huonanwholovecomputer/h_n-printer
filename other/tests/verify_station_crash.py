#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""站点崩溃恢复验收（T5）：强杀 + 重启不重打，只补发不重出纸。

跑法（仓库根目录，PowerShell）：
    $env:PYTHONPATH=''; $env:PYTHONIOENCODING='utf-8'
    python other/tests/verify_station_crash.py
    python other/tests/verify_station_crash.py --keep   # 保留 %TEMP% 现场

判定：退出码 0 = 全绿；任何一条 FAIL = 1。单次 < 90s。
约束：只连 127.0.0.1 桩服务端；不 import PySide6/winspool/spooler；不读真实
      config.py；临时文件全部在 %TEMP%，默认跑完删除；只写 other/tests/。

三个场景（互相独立，各自的临时 data_dir / 桩服务端）：
  1. printing_pass1 卡住：用站点自己的 Ledger/begin_batch/set_stage 构造
     「批次 printing_pass1 + 已有 1 个 dryrun PDF」，跑 --once。启动恢复必须把
     unfinished 批次标 aborted（日志 WARNING），同一单 action=skip，dryrun 目录
     PDF 文件名+SHA256 集合完全不变，服务端 0 条 print_success。
  2. 拉单途中 kill：桩服务端在 pull 处挂起，站点子进程阻塞时 kill（Windows 的
     Popen.kill = TerminateProcess，等价 kill -9），同一 data_dir 重启 -> 整链
     只出 1 个 PDF、服务端 print_success 只 apply 1 次；再让云端重投同一单 ->
     skip，不新增 PDF。
  3. DONE 但回执未送达：桩服务端收下 print_success 并 apply 后挂起响应，站点被
     强杀；重启只补发同一 event_id（服务端 duplicate=true、applied 仍 1 次），
     PDF 集合与批次 updated_at 不变，summary printed=0 / skipped=1 —— 证明是
     「补发」而不是「重打」。

确定性说明：
  * 出纸渲染窗口只有几毫秒，无法稳定在「PDF 已写、DONE 未提交」处 kill；
    该状态由场景 1 用真实账本 API 直接构造并验证（不修改实现）。
  * 场景 2/3 的 kill 窗口由桩服务端 sleep 固定，命中后测试才发 kill。

变红自证（人工执行，不在本脚本内）：
  把 local_print_tool/station/job_runner.py 的
      for record in self.ledger.unfinished_batches():
  临时改成
      for record in []:  # [CRASH-MUTATION]
  再跑本脚本 -> 场景 1 的「WARNING 恢复日志 / 账本 aborted / outcome detail」
  三条断言应 FAIL、exit 1；恢复文件并核对 SHA256 后复跑应 exit 0。
"""

from __future__ import annotations

import argparse
import hashlib
import json
import os
import re
import shutil
import socket
import sqlite3
import subprocess
import sys
import tempfile
import threading
import time
import traceback
import urllib.parse
import uuid
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path

# 不往仓库写 __pycache__（临时文件只放 %TEMP%）。
sys.dont_write_bytecode = True

REPO = Path(__file__).resolve().parents[2]
STATION_PKG = REPO / "local_print_tool" / "station"
if str(REPO) not in sys.path:
    sys.path.insert(0, str(REPO))

from local_print_tool.station import Ledger, StationConfig  # noqa: E402
from local_print_tool.station import protocol as P  # noqa: E402
from local_print_tool.station.job_runner import derive_batch_id  # noqa: E402
from local_print_tool.station.printer_dryrun import write_dryrun_pdf  # noqa: E402

try:  # 控制台编码不定时不让中文/箭头把脚本自己打崩
    sys.stdout.reconfigure(errors="replace")
    sys.stderr.reconfigure(errors="replace")
except (AttributeError, ValueError):
    pass

STATION_ID = "STATION-CRASH-01"
TOKEN = "crash-station-token-0001"
PULL_PATH = "/api/pull_queued_orders"
EVENT_PATH = "/api/station/event"
PAGES_PER_ORDER = 2

RESULTS: list[tuple[str, bool, str]] = []
STARTED = 0.0


# ---------------------------------------------------------------------------
# 断言 / 小工具
# ---------------------------------------------------------------------------

def check(name: str, cond: object, detail: str = "") -> bool:
    ok = bool(cond)
    RESULTS.append((name, ok, str(detail)))
    if ok:
        print("[PASS] %s" % (name,))
    else:
        line = "[FAIL] %s" % (name,)
        if detail:
            line += "  :: %s" % (str(detail)[:1200],)
        print(line)
    return ok


def section(title: str) -> None:
    print("\n== %s ==" % (title,))


def evidence(label: str, payload: object) -> None:
    try:
        text = json.dumps(payload, ensure_ascii=False, default=str)
    except (TypeError, ValueError):
        text = repr(payload)
    print("[EVIDENCE] %s: %s" % (label, text[:1600]))


def sha256_bytes(data: bytes) -> str:
    return hashlib.sha256(data).hexdigest()


def sha256_file(path: Path) -> str:
    return sha256_bytes(path.read_bytes())


def tail(text: str, size: int = 1500) -> str:
    text = text or ""
    return text[-size:]


def implementation_digest() -> tuple[str, list[str]]:
    """站点实现 .py 的整体指纹：证明本脚本没有改动实现。"""
    files = sorted(
        path for path in STATION_PKG.rglob("*.py") if "__pycache__" not in path.parts
    )
    lines = [
        "%s  %s" % (sha256_file(path), path.relative_to(REPO).as_posix())
        for path in files
    ]
    return sha256_bytes("\n".join(lines).encode("utf-8")), lines


def child_env() -> dict[str, str]:
    env = os.environ.copy()
    for key in list(env):
        if key.upper() in {
            "PYTHONPATH", "PYTHONSTARTUP", "PYTHONHOME", "HN_CONFIG_PATH",
            "FLASK_APP", "FLASK_ENV", "HN_DRILL_MODE",
        }:
            env.pop(key, None)
    env["PYTHONPATH"] = str(REPO)
    env["PYTHONUTF8"] = "1"
    env["PYTHONIOENCODING"] = "utf-8"
    env["PYTHONDONTWRITEBYTECODE"] = "1"
    return env


def safe_query(db_path: Path, sql: str, params: tuple = ()) -> tuple[list[dict], str]:
    if not db_path.exists():
        return [], "db 不存在：%s" % (db_path,)
    try:
        conn = sqlite3.connect(str(db_path), timeout=30)
        conn.row_factory = sqlite3.Row
        try:
            conn.execute("PRAGMA busy_timeout=30000")
            rows = [dict(row) for row in conn.execute(sql, params).fetchall()]
            return rows, ""
        finally:
            conn.close()
    except Exception as exc:  # noqa: BLE001 - 断言失败要继续收集证据
        return [], "%s: %s" % (type(exc).__name__, exc)


def batch_rows(db_path: Path) -> list[dict]:
    rows, _err = safe_query(
        db_path,
        "SELECT batch_id, station_id, order_id, stage, expected_sheets,"
        " counted_sheets, page_count, dryrun_path, note, created_at, updated_at"
        " FROM batches ORDER BY created_at",
    )
    return rows


def outbox_rows(db_path: Path) -> list[dict]:
    rows, _err = safe_query(
        db_path,
        "SELECT seq, event_id, batch_id, event_type, sent_at, attempts,"
        " next_attempt_at, last_error FROM outbox ORDER BY seq",
    )
    return rows


def query_one(db_path: Path, sql: str, params: tuple = ()) -> dict | None:
    rows, _err = safe_query(db_path, sql, params)
    return rows[0] if rows else None


def pdf_manifest(dryrun_dir: Path) -> list[dict]:
    if not dryrun_dir.is_dir():
        return []
    out = []
    for path in sorted(dryrun_dir.glob("*.pdf")):
        data = path.read_bytes()
        out.append({"name": path.name, "sha256": sha256_bytes(data), "size": len(data)})
    return out


def pdf_pages(data: bytes) -> int:
    return len(re.findall(rb"/Type\s*/Page(?![sS])", data))


def make_order(seq: int) -> dict:
    return {
        "id": 8000 + seq,
        "order_id": "ORD-CRASH-%d" % seq,
        "order_number": "HN-CRASH-%d" % seq,
        "task_id": 500 + seq,
        "file_id": "file-crash-%d" % seq,
        "file_name": "crash-%d.pdf" % seq,
        "page_count": PAGES_PER_ORDER,
        "copies": 1,
        "duplex": "off",
        "source_md5": "md5-crash-%d" % seq,
        "download_url": "http://127.0.0.1:1/never-downloaded-%d" % seq,
    }


def batch_id_for(order: dict) -> str:
    return derive_batch_id(
        STATION_ID, str(order["order_id"]), str(order["task_id"]), str(order["source_md5"])
    )


def write_config(root: Path, port: int) -> Path:
    root.mkdir(parents=True, exist_ok=True)
    path = root / "station_config.json"
    config = {
        "station_id": STATION_ID,
        "station_name": "Crash verify station",
        "api_url": "http://127.0.0.1:%d" % (port,),
        "token": TOKEN,
        "dry_run": True,
        "data_dir": "data",
        "poll_interval_seconds": 0.05,
        # 挂起场景必须比测试 kill 的等待时间长：20s 内一定杀得掉。
        "http_timeout_seconds": 20.0,
        "max_tasks_per_poll": 1,
        "pull_path": PULL_PATH,
        "event_path": EVENT_PATH,
        "allow_remote": False,
        "log_level": "INFO",
    }
    path.write_text(json.dumps(config, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    return path


def station_cmd(config_path: Path) -> list[str]:
    return [
        sys.executable, "-m", "local_print_tool.station",
        "--config", str(config_path), "--once", "--dry-run",
    ]


def run_station(config_path: Path, timeout: float = 30.0) -> dict:
    """整轮 --once（同步等待），返回 rc/stdout/stderr/summary/pid。"""
    t0 = time.time()
    proc = start_station(config_path)
    try:
        out_b, err_b = proc.communicate(timeout=timeout)
    except subprocess.TimeoutExpired:
        proc.kill()
        out_b, err_b = proc.communicate(timeout=10)
        return {
            "rc": "TIMEOUT", "out": _decode(out_b), "err": _decode(err_b),
            "secs": time.time() - t0, "pid": proc.pid, "summary": {},
        }
    out = _decode(out_b)
    err = _decode(err_b)
    return {
        "rc": proc.returncode, "out": out, "err": err,
        "secs": time.time() - t0, "pid": proc.pid,
        "summary": parse_summary(out, err),
    }


def start_station(config_path: Path) -> subprocess.Popen:
    return subprocess.Popen(
        station_cmd(config_path),
        cwd=str(REPO),
        env=child_env(),
        stdin=subprocess.DEVNULL,
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
    )


def _decode(raw: bytes | str | None) -> str:
    if raw is None:
        return ""
    if isinstance(raw, str):
        return raw
    return raw.decode("utf-8", "replace")


def kill_and_collect(proc: subprocess.Popen) -> dict:
    """Windows Popen.kill() = TerminateProcess，等价 kill -9（不给 finally 机会）。"""
    t0 = time.time()
    proc.kill()
    try:
        out_b, err_b = proc.communicate(timeout=20)
    except subprocess.TimeoutExpired:
        proc.kill()
        out_b, err_b = proc.communicate(timeout=10)
    return {
        "rc": proc.returncode, "out": _decode(out_b), "err": _decode(err_b),
        "secs": time.time() - t0, "pid": proc.pid,
    }


def parse_summary(stdout: str, stderr: str) -> dict:
    idx = stdout.find("{")
    if idx < 0:
        return {
            "_parse_error": "stdout 里没有 JSON",
            "_stdout_tail": tail(stdout, 800),
            "_stderr_tail": tail(stderr, 800),
        }
    try:
        parsed = json.loads(stdout[idx:])
    except ValueError as exc:
        return {
            "_parse_error": str(exc),
            "_stdout_tail": tail(stdout, 800),
            "_stderr_tail": tail(stderr, 800),
        }
    return parsed if isinstance(parsed, dict) else {"_parse_error": "summary 不是对象"}


# ---------------------------------------------------------------------------
# 桩服务端：供单 + 收事件 + 可挂起（模拟网络/服务端卡住）
# ---------------------------------------------------------------------------

class StubState:
    def __init__(self) -> None:
        self.lock = threading.RLock()
        self.orders: list[dict] = []
        self.auth_failures = 0
        self.pull_requests = 0
        self.event_requests: list[dict] = []
        self.applied: list[dict] = []
        self.seen_event_ids: set[str] = set()
        self.duplicates = 0

        # 场景 2：pull 挂起（kill 窗口）
        self.hold_pull = False
        self.abort_pull = False
        self.pull_seen = threading.Event()
        self.pull_release = threading.Event()
        self.pull_finished = threading.Event()

        # 场景 3：事件已 apply、响应挂起（kill 窗口）
        self.hold_event = False
        self.event_seen = threading.Event()
        self.event_release = threading.Event()
        self.event_finished = threading.Event()

    def queue(self, *orders: dict) -> None:
        with self.lock:
            self.orders.extend(orders)

    def take(self) -> list[dict]:
        with self.lock:
            taken, self.orders = self.orders, []
            return taken

    def print_success_payloads(self, batch_id: str) -> list[dict]:
        with self.lock:
            return [
                item for item in self.event_requests
                if item.get("t") == P.Event.PRINT_SUCCESS
                and item.get("batch_id") == batch_id
            ]

    def applied_print_success(self, batch_id: str) -> list[dict]:
        with self.lock:
            return [
                item for item in self.applied
                if item.get("t") == P.Event.PRINT_SUCCESS
                and item.get("batch_id") == batch_id
            ]


class StubHandler(BaseHTTPRequestHandler):
    server_version = "CrashStub/1.0"
    protocol_version = "HTTP/1.1"
    state: StubState

    def log_message(self, fmt: str, *args: object) -> None:
        return

    # -- 基础 -------------------------------------------------------------
    def _send_json(self, status: int, obj: object) -> None:
        body = json.dumps(obj, ensure_ascii=False).encode("utf-8")
        self.send_response(status)
        self.send_header("Content-Type", "application/json; charset=utf-8")
        self.send_header("Content-Length", str(len(body)))
        self.send_header("Connection", "close")
        self.end_headers()
        self.close_connection = True
        try:
            self.wfile.write(body)
            self.wfile.flush()
        except OSError:
            pass

    def _authorized(self) -> bool:
        ok = (
            self.headers.get("X-Printer-Token", "") == TOKEN
            and self.headers.get("X-Station-API", "") == "1"
        )
        if not ok:
            with self.state.lock:
                self.state.auth_failures += 1
            self._send_json(401, {"success": False, "code": "UNAUTHORIZED", "message": "bad token"})
        return ok

    def _drop(self) -> None:
        self.close_connection = True
        try:
            self.connection.shutdown(socket.SHUT_RDWR)
        except OSError:
            pass

    # -- GET /api/pull_queued_orders --------------------------------------
    def do_GET(self) -> None:  # noqa: N802
        try:
            self._handle_pull()
        finally:
            self.state.pull_finished.set()

    def _handle_pull(self) -> None:
        parsed = urllib.parse.urlparse(self.path)
        if parsed.path != PULL_PATH:
            self._send_json(404, {"success": False, "message": "not found"})
            return
        if not self._authorized():
            return
        state = self.state
        with state.lock:
            state.pull_requests += 1
            hold = state.hold_pull
        state.pull_seen.set()
        if hold:
            # 场景 2：把站点进程按在「拉单请求已发出、响应未返回」的窗口里。
            state.pull_release.wait(60)
            with state.lock:
                abort = state.abort_pull
            if abort:
                self._drop()
                return
        orders = state.take()
        self._send_json(
            200,
            {"success": True, "orders": orders, "count": len(orders), "take_orders": True},
        )

    # -- POST /api/station/event ------------------------------------------
    def do_POST(self) -> None:  # noqa: N802
        try:
            self._handle_event()
        finally:
            self.state.event_finished.set()

    def _handle_event(self) -> None:
        parsed = urllib.parse.urlparse(self.path)
        if parsed.path != EVENT_PATH:
            self._send_json(404, {"success": False, "message": "not found"})
            return
        if not self._authorized():
            return
        try:
            length = int(self.headers.get("Content-Length") or "0")
        except ValueError:
            length = 0
        body = self.rfile.read(length) if length > 0 else b""
        try:
            message = P.decode_message(body)
            P.validate_message(message, require_station_id=True)
        except (P.ProtocolError, ValueError) as exc:
            self._send_json(400, {"success": False, "code": "BAD_ENVELOPE", "message": str(exc)})
            return

        payload = message.to_dict()
        state = self.state
        with state.lock:
            state.event_requests.append(payload)
            duplicate = message.message_id in state.seen_event_ids
            if duplicate:
                state.duplicates += 1
            else:
                state.seen_event_ids.add(message.message_id)
                state.applied.append(payload)
            hold = state.hold_event and message.type == P.Event.PRINT_SUCCESS
        state.event_seen.set()
        if hold:
            # 场景 3：事件已经 apply，但响应不返回 -> 站点被强杀时回执必定未确认。
            state.event_release.wait(60)
            self._drop()
            return
        self._send_json(
            200,
            {
                "success": True,
                "event_id": message.message_id,
                "duplicate": duplicate,
                "applied": not duplicate,
            },
        )


class StubServer(ThreadingHTTPServer):
    daemon_threads = True
    allow_reuse_address = True

    def handle_error(self, request: object, client_address: object) -> None:
        # 故意断链/强杀会让 handler 抛错，不当作验收噪音。
        return


class Stub:
    def __init__(self) -> None:
        self.state = StubState()
        handler = type("CrashBoundStubHandler", (StubHandler,), {"state": self.state})
        self.server = StubServer(("127.0.0.1", 0), handler)
        self.thread = threading.Thread(
            target=self.server.serve_forever, kwargs={"poll_interval": 0.01}, daemon=True
        )
        self.thread.start()

    @property
    def port(self) -> int:
        return int(self.server.server_address[1])

    def stop(self) -> None:
        try:
            self.server.shutdown()
        except Exception:
            pass
        try:
            self.server.server_close()
        except Exception:
            pass
        self.thread.join(timeout=5.0)


# ---------------------------------------------------------------------------
# 场景 1：printing_pass1 卡住（直接构造真实账本状态）
# ---------------------------------------------------------------------------

def seed_printing_pass1(config: StationConfig, order: dict) -> str:
    batch_id = batch_id_for(order)
    ledger = Ledger(config.ledger_path, station_id=STATION_ID)
    try:
        record, created = ledger.begin_batch(
            batch_id,
            order_id=str(order["order_id"]),
            task_ids=(str(order["task_id"]),),
            expected_sheets=PAGES_PER_ORDER,
            page_count=PAGES_PER_ORDER,
            note="崩溃前已领单，准备出纸",
        )
        if not created:
            raise RuntimeError("种子批次已存在（临时目录不干净）：%s" % batch_id)
        ledger.set_stage(
            batch_id,
            P.BatchStage.PRINTING_PASS1,
            note="崩溃前卡在 printing_pass1（模拟出纸中）",
        )
        path, created_pdf = write_dryrun_pdf(
            config.data_dir_path,
            batch_id,
            PAGES_PER_ORDER,
            title="crash seed",
            lines=["seeded before kill -9"],
        )
        if not created_pdf:
            raise RuntimeError("种子 PDF 已存在（临时目录不干净）：%s" % path)
    finally:
        ledger.close()
    return batch_id


def scenario_printing_pass1(tmp: Path) -> None:
    section("场景 1：printing_pass1 卡住 -> 启动恢复标 aborted，不重打")
    root = tmp / "scenario1"
    stub = Stub()
    try:
        order = make_order(1)
        batch_id = batch_id_for(order)
        stub.state.queue(order)
        config_path = write_config(root, stub.port)
        config = StationConfig.load(config_path)
        config.ensure_dirs()

        seeded = seed_printing_pass1(config, order)
        check("S1 前置：批次按真实账本 API 停在 printing_pass1", seeded == batch_id)
        before_rows = batch_rows(config.ledger_path)
        check(
            "S1 前置：账本 1 行 stage=printing_pass1 / PDF 已存在",
            len(before_rows) == 1
            and before_rows[0].get("stage") == P.BatchStage.PRINTING_PASS1
            and len(pdf_manifest(config.dryrun_dir)) == 1,
            "rows=%r pdfs=%r" % (before_rows, pdf_manifest(config.dryrun_dir)),
        )
        manifest_before = pdf_manifest(config.dryrun_dir)
        evidence("S1.seed", {
            "batch_id": batch_id, "stage": before_rows[0].get("stage") if before_rows else None,
            "pdf": manifest_before,
        })

        run = run_station(config_path)
        evidence("S1.run", {
            "rc": run["rc"], "secs": round(run["secs"], 2),
            "summary": run["summary"], "stderr_tail": tail(run["err"], 700),
        })
        check("S1 CLI：--once --dry-run exit 0", run["rc"] == 0,
              "rc=%r\nstderr=%s" % (run["rc"], tail(run["err"], 1600)))

        summary = run["summary"]
        outcomes = summary.get("outcomes") or []
        check(
            "S1 summary：polled=1 / printed=0 / skipped=1 / failed=0",
            summary.get("polled") == 1 and summary.get("printed") == 0
            and summary.get("skipped") == 1 and summary.get("failed") == 0,
            "summary=%r" % (summary,),
        )
        outcome = outcomes[0] if outcomes else {}
        check(
            "S1 summary：该单 action=skip 且 detail 指向账本 aborted",
            len(outcomes) == 1 and outcome.get("batch_id") == batch_id
            and outcome.get("action") == "skip"
            and "aborted" in str(outcome.get("detail") or "").lower(),
            "outcome=%r" % (outcome,),
        )

        err = run["err"]
        check(
            "S1 启动恢复：stderr 出现 WARNING 恢复日志（批次 + printing_pass1 -> aborted）",
            "WARNING" in err and batch_id in err and "aborted" in err
            and P.BatchStage.PRINTING_PASS1 in err,
            "stderr=%s" % (tail(err, 1800),),
        )

        after_rows = batch_rows(config.ledger_path)
        after = after_rows[0] if after_rows else {}
        check(
            "S1 账本：批次被标记 aborted（note=重启恢复/不自动重打）",
            len(after_rows) == 1 and after.get("batch_id") == batch_id
            and after.get("stage") == P.BatchStage.ABORTED
            and "重启恢复" in str(after.get("note") or "")
            and "不自动重打" in str(after.get("note") or ""),
            "rows=%r" % (after_rows,),
        )
        check(
            "S1 账本：counted_sheets 仍为 0（恢复不伪造已出纸）",
            after.get("counted_sheets") == 0, "after=%r" % (after,),
        )

        manifest_after = pdf_manifest(config.dryrun_dir)
        check(
            "S1 dryrun：PDF 文件名+SHA256 集合与恢复前完全一致（不新增/不重写）",
            manifest_after == manifest_before,
            "before=%r after=%r" % (manifest_before, manifest_after),
        )
        payloads = stub.state.print_success_payloads(batch_id)
        check(
            "S1 服务端：0 条 print_success（skip 不产生新事件）",
            len(payloads) == 0 and len(stub.state.applied_print_success(batch_id)) == 0,
            "requests=%r" % (payloads,),
        )
        check("S1 服务端：认证 0 次失败", stub.state.auth_failures == 0,
              "auth_failures=%d" % (stub.state.auth_failures,))
    finally:
        stub.stop()


# ---------------------------------------------------------------------------
# 场景 2：拉单途中 kill -9，同一 data_dir 重启 -> 只出 1 个 PDF
# ---------------------------------------------------------------------------

def scenario_kill_during_pull(tmp: Path) -> None:
    section("场景 2：拉单途中强杀 -> 重启只出 1 个 PDF，服务端只 apply 1 次")
    root = tmp / "scenario2"
    stub = Stub()
    proc: subprocess.Popen | None = None
    try:
        order = make_order(2)
        batch_id = batch_id_for(order)
        stub.state.queue(order)
        stub.state.hold_pull = True
        config_path = write_config(root, stub.port)
        config = StationConfig.load(config_path)

        proc = start_station(config_path)
        seen = stub.state.pull_seen.wait(15.0)
        check("S2 前置：站点已发出拉单请求（kill 窗口命中）", seen,
              "15s 未收到 pull 请求；stderr=%s" % (tail(_decode(proc.stderr.read() if proc.poll() is not None else b""), 800),))
        if not seen:
            killed = kill_and_collect(proc)
            proc = None
            evidence("S2.not_seen", killed)
            return

        manifest_before_kill = pdf_manifest(config.dryrun_dir)
        rows_before_kill = batch_rows(config.ledger_path)
        killed = kill_and_collect(proc)
        proc = None
        evidence("S2.kill", {
            "pid": killed["pid"], "rc": killed["rc"], "secs": round(killed["secs"], 2),
            "stderr_tail": tail(killed["err"], 700),
        })
        check(
            "S2 强杀：进程非零退出（TerminateProcess / kill -9）",
            killed["rc"] not in (0, None), "rc=%r" % (killed["rc"],),
        )
        check(
            "S2 强杀时：dryrun 尚无 PDF（kill 在出纸之前）",
            manifest_before_kill == [], "pdfs=%r" % (manifest_before_kill,),
        )
        check(
            "S2 强杀时：账本没有批次行（pull 未返回，未 begin_batch）",
            rows_before_kill == [], "rows=%r" % (rows_before_kill,),
        )

        # 释放被挂起的 pull；先置 abort，确保它不会把订单吞掉。
        with stub.state.lock:
            stub.state.abort_pull = True
            stub.state.hold_pull = False
        stub.state.pull_release.set()
        stub.state.pull_finished.wait(5.0)
        with stub.state.lock:
            remaining = list(stub.state.orders)
        check(
            "S2 释放挂起 pull：订单仍在桩服务端（未被吞单）",
            len(remaining) == 1 and remaining[0].get("order_id") == order["order_id"],
            "orders=%r" % (remaining,),
        )

        restart = run_station(config_path)
        evidence("S2.restart", {
            "pid": restart["pid"], "rc": restart["rc"],
            "secs": round(restart["secs"], 2), "summary": restart["summary"],
            "stderr_tail": tail(restart["err"], 700),
        })
        check("S2 重启：CLI exit 0", restart["rc"] == 0,
              "rc=%r\nstderr=%s" % (restart["rc"], tail(restart["err"], 1800)))
        summary = restart["summary"]
        outcomes = summary.get("outcomes") or []
        check(
            "S2 重启：summary polled=1 / printed=1 / skipped=0 / failed=0",
            summary.get("polled") == 1 and summary.get("printed") == 1
            and summary.get("skipped") == 0 and summary.get("failed") == 0,
            "summary=%r" % (summary,),
        )
        outcome = outcomes[0] if outcomes else {}
        check(
            "S2 重启：outcome action=printed / reported=true",
            len(outcomes) == 1 and outcome.get("batch_id") == batch_id
            and outcome.get("action") == "printed" and outcome.get("reported") is True,
            "outcome=%r" % (outcome,),
        )

        manifest_after_restart = pdf_manifest(config.dryrun_dir)
        check(
            "S2 重启：dryrun 恰好 1 个 PDF 且文件名=batch_id.pdf",
            len(manifest_after_restart) == 1
            and manifest_after_restart[0]["name"] == "%s.pdf" % batch_id,
            "pdfs=%r" % (manifest_after_restart,),
        )
        if manifest_after_restart:
            pdf_path = config.dryrun_dir / manifest_after_restart[0]["name"]
            data = pdf_path.read_bytes()
            check(
                "S2 重启：PDF 合法且页数=2（没有重复出纸）",
                data.startswith(b"%PDF-") and b"%%EOF" in data
                and pdf_pages(data) == PAGES_PER_ORDER,
                "size=%d pages=%d" % (len(data), pdf_pages(data)),
            )
            expected_pdf = pdf_path
        else:
            expected_pdf = None

        rows = batch_rows(config.ledger_path)
        row = rows[0] if rows else {}
        check(
            "S2 账本：1 行 DONE，counted/expected=2，dryrun_path 指向该 PDF",
            len(rows) == 1 and row.get("batch_id") == batch_id
            and row.get("stage") == P.BatchStage.DONE
            and row.get("counted_sheets") == PAGES_PER_ORDER
            and row.get("expected_sheets") == PAGES_PER_ORDER
            and row.get("page_count") == PAGES_PER_ORDER
            and expected_pdf is not None
            and Path(str(row.get("dryrun_path") or "")).resolve() == expected_pdf.resolve(),
            "row=%r" % (row,),
        )
        outbox = outbox_rows(config.ledger_path)
        check(
            "S2 账本：outbox 1 条 print_success 已发送、pending=0",
            len(outbox) == 1 and outbox[0].get("event_type") == P.Event.PRINT_SUCCESS
            and outbox[0].get("batch_id") == batch_id
            and float(outbox[0].get("sent_at") or 0) > 0
            and float(outbox[0].get("next_attempt_at") or 0) == 0,
            "outbox=%r" % (outbox,),
        )

        payloads = stub.state.print_success_payloads(batch_id)
        applied = stub.state.applied_print_success(batch_id)
        event_ids = {item.get("id") for item in payloads}
        check(
            "S2 服务端：print_success 只 apply 1 次（event_id 唯一）",
            len(applied) == 1 and len(payloads) == 1 and len(event_ids) == 1,
            "requests=%r applied=%r" % (payloads, applied),
        )
        check(
            "S2 服务端：事件请求 1 次、无 duplicate、认证无失败",
            stub.state.pull_requests >= 2 and len(stub.state.event_requests) == 1
            and stub.state.duplicates == 0 and stub.state.auth_failures == 0,
            "pulls=%d events=%d dup=%d auth_fail=%d"
            % (stub.state.pull_requests, len(stub.state.event_requests),
               stub.state.duplicates, stub.state.auth_failures),
        )

        # 云端重投同一单：账本 DONE -> skip，PDF 不新增。
        stub.state.queue(order)
        third = run_station(config_path)
        third_summary = third["summary"]
        third_outcomes = third_summary.get("outcomes") or []
        third_outcome = third_outcomes[0] if third_outcomes else {}
        evidence("S2.redeliver", {
            "pid": third["pid"], "rc": third["rc"], "summary": third_summary,
        })
        check(
            "S2 重投：exit 0 / polled=1 / printed=0 / skipped=1",
            third["rc"] == 0 and third_summary.get("polled") == 1
            and third_summary.get("printed") == 0
            and third_summary.get("skipped") == 1,
            "rc=%r summary=%r" % (third["rc"], third_summary),
        )
        check(
            "S2 重投：action=skip 且 detail 指向账本 DONE（不是重打）",
            len(third_outcomes) == 1 and third_outcome.get("batch_id") == batch_id
            and third_outcome.get("action") == "skip"
            and "DONE" in str(third_outcome.get("detail") or ""),
            "outcome=%r" % (third_outcome,),
        )
        manifest_final = pdf_manifest(config.dryrun_dir)
        check(
            "S2 重投：PDF 集合仍与重启后完全一致（不重出纸）",
            manifest_final == manifest_after_restart,
            "before=%r after=%r" % (manifest_after_restart, manifest_final),
        )
        rows_final = batch_rows(config.ledger_path)
        row_final = rows_final[0] if rows_final else {}
        check(
            "S2 重投：服务端 applied 仍 1，账本批次 updated_at 不变（没重写）",
            len(stub.state.applied_print_success(batch_id)) == 1
            and row_final.get("updated_at") == row.get("updated_at"),
            "applied=%d updated_before=%r updated_after=%r"
            % (len(stub.state.applied_print_success(batch_id)),
               row.get("updated_at"), row_final.get("updated_at")),
        )
        check(
            "S2 进程：kill 前后确是两个不同解释器进程",
            killed["pid"] is not None and restart["pid"] is not None
            and killed["pid"] != restart["pid"],
            "killed_pid=%r restart_pid=%r" % (killed["pid"], restart["pid"]),
        )
    finally:
        if proc is not None and proc.poll() is None:
            try:
                proc.kill()
                proc.communicate(timeout=10)
            except Exception:
                pass
        stub.stop()


# ---------------------------------------------------------------------------
# 场景 3：DONE 但 print_success 未送达 -> 只补发，不重出纸
# ---------------------------------------------------------------------------

def scenario_done_not_delivered(tmp: Path) -> None:
    section("场景 3：DONE 但回执未送达 -> 重启只补发，不重出纸")
    root = tmp / "scenario3"
    stub = Stub()
    proc: subprocess.Popen | None = None
    try:
        order = make_order(3)
        batch_id = batch_id_for(order)
        stub.state.queue(order)
        stub.state.hold_event = True
        config_path = write_config(root, stub.port)
        config = StationConfig.load(config_path)

        proc = start_station(config_path)
        seen = stub.state.event_seen.wait(20.0)
        applied = stub.state.applied_print_success(batch_id)
        check(
            "S3 前置：print_success 已到服务端并 apply（响应被挂起）",
            seen and len(applied) == 1 and len(stub.state.print_success_payloads(batch_id)) == 1,
            "seen=%r applied=%r" % (seen, applied),
        )
        if not seen:
            killed = kill_and_collect(proc)
            proc = None
            evidence("S3.not_seen", killed)
            return

        manifest_before_kill = pdf_manifest(config.dryrun_dir)
        rows_before_kill = batch_rows(config.ledger_path)
        outbox_before_kill = outbox_rows(config.ledger_path)
        row_before = rows_before_kill[0] if rows_before_kill else {}
        outbox_before = outbox_before_kill[0] if outbox_before_kill else {}
        evidence("S3.before_kill", {
            "pdfs": manifest_before_kill, "batch": row_before, "outbox": outbox_before,
            "server_applied": len(applied),
        })
        check(
            "S3 强杀时：dryrun 恰好 1 个 PDF（纸已出）",
            len(manifest_before_kill) == 1
            and manifest_before_kill[0]["name"] == "%s.pdf" % batch_id,
            "pdfs=%r" % (manifest_before_kill,),
        )
        check(
            "S3 强杀时：账本批次 DONE（PDF 与 DONE 已同事务提交）",
            len(rows_before_kill) == 1 and row_before.get("batch_id") == batch_id
            and row_before.get("stage") == P.BatchStage.DONE,
            "rows=%r" % (rows_before_kill,),
        )
        check(
            "S3 强杀时：outbox 1 条 print_success pending（sent_at=0，回执未确认）",
            len(outbox_before_kill) == 1
            and outbox_before.get("batch_id") == batch_id
            and outbox_before.get("event_type") == P.Event.PRINT_SUCCESS
            and float(outbox_before.get("sent_at") or 0) == 0,
            "outbox=%r" % (outbox_before_kill,),
        )
        check(
            "S3 强杀时：服务端 applied=1 / 请求=1（它确实收到了，只是没回 200）",
            len(applied) == 1 and len(stub.state.event_requests) == 1,
            "requests=%r applied=%r" % (stub.state.event_requests, applied),
        )

        killed = kill_and_collect(proc)
        proc = None
        evidence("S3.kill", {"pid": killed["pid"], "rc": killed["rc"]})
        check(
            "S3 强杀：进程非零退出（TerminateProcess / kill -9）",
            killed["rc"] not in (0, None), "rc=%r" % (killed["rc"],),
        )

        # 恢复正常响应；云端把同一单再投一次（真实场景里是重投/重连）。
        with stub.state.lock:
            stub.state.hold_event = False
        stub.state.event_release.set()
        stub.state.event_finished.wait(5.0)
        stub.state.queue(order)

        restart = run_station(config_path)
        evidence("S3.restart", {
            "pid": restart["pid"], "rc": restart["rc"],
            "secs": round(restart["secs"], 2), "summary": restart["summary"],
            "stderr_tail": tail(restart["err"], 700),
        })
        summary = restart["summary"]
        outcomes = summary.get("outcomes") or []
        outcome = outcomes[0] if outcomes else {}
        check("S3 重启：CLI exit 0", restart["rc"] == 0,
              "rc=%r\nstderr=%s" % (restart["rc"], tail(restart["err"], 1800)))
        check(
            "S3 重启：summary reports_sent=1 / reports_pending=0（补发了一次回执）",
            summary.get("reports_sent") == 1 and summary.get("reports_pending") == 0,
            "summary=%r" % (summary,),
        )
        check(
            "S3 重启：polled=1 / printed=0 / skipped=1，action=skip（不是重打）",
            summary.get("polled") == 1 and summary.get("printed") == 0
            and summary.get("skipped") == 1
            and len(outcomes) == 1 and outcome.get("batch_id") == batch_id
            and outcome.get("action") == "skip"
            and "DONE" in str(outcome.get("detail") or ""),
            "summary=%r" % (summary,),
        )

        manifest_after = pdf_manifest(config.dryrun_dir)
        check(
            "S3 重启：PDF 文件名+SHA256 集合与强杀前完全一致（不重出纸）",
            manifest_after == manifest_before_kill,
            "before=%r after=%r" % (manifest_before_kill, manifest_after),
        )
        rows_after = batch_rows(config.ledger_path)
        row_after = rows_after[0] if rows_after else {}
        check(
            "S3 重启：账本批次仍 DONE 且 updated_at 不变（没有重写 DONE 批次）",
            len(rows_after) == 1 and row_after.get("stage") == P.BatchStage.DONE
            and row_after.get("batch_id") == batch_id
            and row_after.get("updated_at") == row_before.get("updated_at")
            and row_after.get("counted_sheets") == row_before.get("counted_sheets"),
            "before=%r after=%r" % (row_before, row_after),
        )
        outbox_after = outbox_rows(config.ledger_path)
        out_after = outbox_after[0] if outbox_after else {}
        check(
            "S3 重启：outbox 1 条已发送、pending=0，event_id 不变",
            len(outbox_after) == 1
            and out_after.get("event_id") == outbox_before.get("event_id")
            and float(out_after.get("sent_at") or 0) > 0,
            "before=%r after=%r" % (outbox_before, outbox_after),
        )

        payloads = stub.state.print_success_payloads(batch_id)
        applied_after = stub.state.applied_print_success(batch_id)
        event_ids = {item.get("id") for item in payloads}
        check(
            "S3 服务端：print_success 请求 2 次，但 event_id 只有 1 个（补发复用回执）",
            len(payloads) == 2 and len(event_ids) == 1
            and next(iter(event_ids)) == out_after.get("event_id"),
            "payloads=%r ledger_event_id=%r" % (payloads, out_after.get("event_id")),
        )
        check(
            "S3 服务端：applied 仍 1 次、duplicate=1（按 event_id 幂等）",
            len(applied_after) == 1 and stub.state.duplicates == 1,
            "applied=%r duplicates=%d" % (applied_after, stub.state.duplicates),
        )
        applied_payload = applied_after[0] if applied_after else {}
        applied_data = applied_payload.get("data") or {}
        check(
            "S3 服务端：最终 applied 的 page_count/sheets/dry_run 语义正确",
            applied_data.get("page_count") == PAGES_PER_ORDER
            and applied_data.get("sheets") == PAGES_PER_ORDER
            and applied_data.get("dry_run") is True
            and applied_data.get("task_id") == order["task_id"],
            "data=%r" % (applied_data,),
        )
        check(
            "S3 服务端：认证 0 次失败",
            stub.state.auth_failures == 0,
            "auth_failures=%d" % (stub.state.auth_failures,),
        )
    finally:
        if proc is not None and proc.poll() is None:
            try:
                proc.kill()
                proc.communicate(timeout=10)
            except Exception:
                pass
        stub.stop()


# ---------------------------------------------------------------------------
# main
# ---------------------------------------------------------------------------

def main(argv: list[str] | None = None) -> int:
    global STARTED
    parser = argparse.ArgumentParser(
        description="站点崩溃恢复验收（强杀 + 重启不重打；只连 127.0.0.1 桩）"
    )
    parser.add_argument("--keep", action="store_true", help="保留 %%TEMP%% 现场（默认删除）")
    args = parser.parse_args(argv)

    STARTED = time.time()
    digest_before, lines_before = implementation_digest()
    print("[crash] 工作区实现指纹 before=%s" % (digest_before,))

    tmp: Path | None = None
    try:
        tmp = Path(tempfile.mkdtemp(prefix="hn_station_crash_"))
        print("[crash] 临时现场: %s" % (tmp,))
        scenarios = (
            ("场景 1：printing_pass1 卡住", scenario_printing_pass1),
            ("场景 2：拉单途中强杀", scenario_kill_during_pull),
            ("场景 3：DONE 未送达回执", scenario_done_not_delivered),
        )
        for title, func in scenarios:
            try:
                func(tmp)
            except Exception:  # noqa: BLE001 - 单场景异常也要继续收集证据
                traceback.print_exc()
                check("%s：未捕获异常" % (title,), False, traceback.format_exc()[-1200:])
    except Exception:  # noqa: BLE001
        traceback.print_exc()
        check("脚本启动/主流程异常", False, traceback.format_exc()[-1200:])
    finally:
        digest_after, lines_after = implementation_digest()
        section("实现文件未被测试改动（只写 other/tests/ 与 %%TEMP%%）")
        print("  before=%s\n  after =%s" % (digest_before, digest_after))
        for line in lines_after:
            print("    %s" % (line,))
        check(
            "站点实现文件 SHA256 前后一致（local_print_tool/station/*.py）",
            digest_before == digest_after,
            "before=%s after=%s" % (digest_before, digest_after),
        )
        if tmp is not None:
            if args.keep:
                print("[crash] 临时现场保留在：%s" % (tmp,))
            else:
                shutil.rmtree(tmp, ignore_errors=True)

    failed = [name for name, ok, _ in RESULTS if not ok]
    elapsed = time.time() - STARTED
    print("\n---- 汇总：%d 项，失败 %d，耗时 %.1fs ----" % (len(RESULTS), len(failed), elapsed))
    for name in failed:
        print("  FAILED: %s" % (name,))
    print("\n全部通过（exit 0）" if not failed else "\n存在失败（exit 1）")
    return 0 if not failed else 1


if __name__ == "__main__":
    raise SystemExit(main())
