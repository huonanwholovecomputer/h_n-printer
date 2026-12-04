#!/usr/bin/env python
# -*- coding: utf-8 -*-
"""T3 站点骨架验收：本地账本 / dry-run / 断网 outbox / 重启去重。

纯标准库断言，退出码 0 才算绿。覆盖《夜间长任务执行手册》的机器判据：
a. 桩服务端（127.0.0.1 随机端口）发假任务 -> 站点拉单 -> dry-run 出 PDF ->
   回报 print_success；
b. 对端在拉单后掉线（socket 层关闭）-> 回报失败入 outbox -> 服务端恢复后
   按 1/3/6s 退避补发成功，且不重复；
c. 打印后关闭并重新加载 ledger（进程重启）-> 同一 batch 不重复出 PDF、
   不重复回报；另验证 outbox 严格 FIFO 与 event_id 幂等。

不访问任何生产地址，不 import PySide6 / spooler，所有产物写 tempfile 临时目录。
"""
from __future__ import annotations

import io
import json
import os
import re
import socket
import sys
import tempfile
import threading
import time
import traceback
import urllib.parse
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from typing import Any

# 让脚本从任意 cwd 都能 import 仓库内包（不依赖 PYTHONPATH）。
REPO = Path(__file__).resolve().parents[2]
if str(REPO) not in sys.path:
    sys.path.insert(0, str(REPO))

from local_print_tool.station import StationConfig, Ledger, LedgerError  # noqa: E402
from local_print_tool.station import protocol as P  # noqa: E402
from local_print_tool.station.cloud_link import CloudLink  # noqa: E402
from local_print_tool.station.job_runner import StationRunner  # noqa: E402
from local_print_tool.station.printer_dryrun import build_pdf  # noqa: E402

try:  # 让 Windows 控制台的 [PASS]/[FAIL] 不因编码中断
    sys.stdout = io.TextIOWrapper(
        sys.stdout.buffer, encoding="utf-8", errors="replace", line_buffering=True
    )
except Exception:  # pragma: no cover - 已被重定向时保持原样
    pass

PASS = 0
FAIL = 0
RESULTS: list[tuple[str, bool, str]] = []


def check(name: str, condition: Any, detail: str = "") -> bool:
    global PASS, FAIL
    ok = bool(condition)
    RESULTS.append((name, ok, detail))
    if ok:
        PASS += 1
        print("[PASS] %s" % name)
    else:
        FAIL += 1
        print("[FAIL] %s%s" % (name, ("  :: " + detail) if detail else ""))
    return ok


# --------------------------------------------------------------------------- 桩服务端
class StubState:
    def __init__(self, *, token: str, station_id: str) -> None:
        self.token = token
        self.station_id = station_id
        self.lock = threading.RLock()
        self.orders: list[dict[str, Any]] = []
        self.events: list[dict[str, Any]] = []
        self.event_ids: list[str] = []
        self.seen_ids: set[str] = set()
        self.requests: list[tuple[str, str]] = []
        self.auth_ok = False
        self.last_query: dict[str, list[str]] = {}
        self.reports_mode = "ok"  # ok | close | status
        self.report_status = 503
        self.pull_mode = "ok"  # ok | close | status
        self.pull_status = 503
        self.drop_reports_after_pull = False

    def queue(self, *orders: dict[str, Any]) -> None:
        with self.lock:
            self.orders.extend(orders)

    def take_orders(self) -> list[dict[str, Any]]:
        with self.lock:
            taken, self.orders = self.orders, []
            return taken


def _json_bytes(obj: Any) -> bytes:
    return json.dumps(obj, ensure_ascii=False).encode("utf-8")


class StubHandler(BaseHTTPRequestHandler):
    server_version = "T3Stub/1.0"
    protocol_version = "HTTP/1.1"
    state: StubState

    def log_message(self, fmt: str, *args: Any) -> None:  # 静音
        return

    # -- 帮助函数 ---------------------------------------------------------
    def _send_json(self, status: int, obj: Any) -> None:
        body = _json_bytes(obj)
        self.send_response(status)
        self.send_header("Content-Type", "application/json; charset=utf-8")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        try:
            self.wfile.write(body)
            self.wfile.flush()
        except OSError:
            pass

    def _authorized(self) -> bool:
        token = self.headers.get("X-Printer-Token", "")
        api = self.headers.get("X-Station-API", "")
        ok = token == self.state.token and api == "1"
        with self.state.lock:
            self.state.auth_ok = ok
        if not ok:
            self._send_json(
                401, {"success": False, "code": "UNAUTHORIZED", "message": "bad token"}
            )
        return ok

    def _drop_socket(self) -> None:
        """模拟对端掉线：连接直接断掉，客户端读不到任何 HTTP 响应。"""
        self.close_connection = True
        try:
            self.connection.shutdown(socket.SHUT_RDWR)
        except OSError:
            pass

    # -- GET /api/pull_queued_orders -------------------------------------
    def do_GET(self) -> None:  # noqa: N802
        parsed = urllib.parse.urlparse(self.path)
        with self.state.lock:
            self.state.requests.append(("GET", parsed.path))
        if parsed.path != "/api/pull_queued_orders":
            self._send_json(404, {"success": False, "message": "not found"})
            return
        if not self._authorized():
            return
        with self.state.lock:
            self.state.last_query = urllib.parse.parse_qs(parsed.query)
            mode = self.state.pull_mode
        if mode == "close":
            self._drop_socket()
            return
        if mode == "status":
            self._send_json(
                self.state.pull_status,
                {"success": False, "code": "STATION_OFFLINE", "message": "down"},
            )
            return
        orders = self.state.take_orders()
        self._send_json(
            200,
            {
                "success": True,
                "orders": orders,
                "count": len(orders),
                "take_orders": True,
            },
        )
        if self.state.drop_reports_after_pull:
            with self.state.lock:
                self.state.drop_reports_after_pull = False
                self.state.reports_mode = "close"

    # -- POST /api/station/event -----------------------------------------
    def do_POST(self) -> None:  # noqa: N802
        parsed = urllib.parse.urlparse(self.path)
        with self.state.lock:
            self.state.requests.append(("POST", parsed.path))
        if parsed.path != "/api/station/event":
            self._send_json(404, {"success": False, "message": "not found"})
            return
        if not self._authorized():
            return
        try:
            length = int(self.headers.get("Content-Length") or "0")
        except ValueError:
            length = 0
        body = self.rfile.read(length) if length > 0 else b""
        with self.state.lock:
            mode = self.state.reports_mode
        if mode == "close":
            self._drop_socket()
            return
        if mode == "status":
            self._send_json(
                self.state.report_status,
                {"success": False, "code": "STATION_OFFLINE", "message": "report down"},
            )
            return
        try:
            message = P.decode_message(body)
            P.validate_message(message, require_station_id=True)
        except (P.ProtocolError, ValueError) as exc:
            self._send_json(
                400, {"success": False, "code": "BAD_ENVELOPE", "message": str(exc)}
            )
            return
        with self.state.lock:
            duplicate = message.message_id in self.state.seen_ids
            self.state.seen_ids.add(message.message_id)
            self.state.event_ids.append(message.message_id)
            self.state.events.append(message.to_dict())
        self._send_json(
            200,
            {
                "success": True,
                "event_id": message.message_id,
                "duplicate": duplicate,
            },
        )


class StubServer(ThreadingHTTPServer):
    daemon_threads = True
    allow_reuse_address = True

    def handle_error(self, request: Any, client_address: Any) -> None:
        # 断线模拟会故意让 handler 抛错；验收不把它当失败噪音。
        return


def start_stub(state: StubState, port: int = 0) -> tuple[StubServer, threading.Thread]:
    handler = type("BoundStubHandler", (StubHandler,), {"state": state})
    server = StubServer(("127.0.0.1", port), handler)
    thread = threading.Thread(
        target=server.serve_forever, kwargs={"poll_interval": 0.01}, daemon=True
    )
    thread.start()
    return server, thread


def stop_stub(server: StubServer, thread: threading.Thread) -> None:
    try:
        server.shutdown()
    except Exception:
        pass
    try:
        server.server_close()
    except Exception:
        pass
    thread.join(timeout=5.0)


# --------------------------------------------------------------------------- 数据
def make_task(seq: int) -> dict[str, Any]:
    return {
        "id": 9000 + seq,
        "order_id": "ORD-T3-%d" % seq,
        "order_number": "HN-T3-%d" % seq,
        "task_id": 500 + seq,
        "file_id": "file-t3-%d" % seq,
        "file_name": "dryrun-%d.pdf" % seq,
        "page_count": 3,
        "copies": 1,
        "duplex": "off",
        "source_md5": "md5-t3-%d" % seq,
        "download_url": "http://127.0.0.1:1/never-downloaded-%d" % seq,
    }


def count_success(state: StubState, batch_id: str) -> int:
    with state.lock:
        return sum(
            1
            for event in state.events
            if event.get("t") == P.Event.PRINT_SUCCESS
            and event.get("batch_id") == batch_id
        )


def pdf_page_count(data: bytes) -> int:
    return len(re.findall(rb"/Type\s*/Page(?![sS])", data))


def check_pdf(path: Path, expected_pages: int, label: str) -> bool:
    if not check("%s PDF 存在" % label, path.is_file(), str(path)):
        return False
    data = path.read_bytes()
    ok = True
    ok &= check(
        "%s PDF 头尾合法" % label,
        data.startswith(b"%PDF-1.4") and data.rstrip().endswith(b"%%EOF"),
        repr(data[:16]),
    )
    ok &= check(
        "%s PDF 页数=%d" % (label, expected_pages),
        pdf_page_count(data) == expected_pages and data.count(b"/MediaBox") == expected_pages,
        "pages=%d media=%d" % (pdf_page_count(data), data.count(b"/MediaBox")),
    )
    match = re.search(rb"startxref\n(\d+)\n%%EOF", data)
    xref_ok = False
    if match:
        offset = int(match.group(1))
        xref_ok = data[offset : offset + 4] == b"xref"
    ok &= check("%s startxref 指向 xref" % label, xref_ok, str(match.group(0) if match else None))
    return bool(ok)


def check_config_roundtrip(tmp: Path, base_url: str) -> None:
    cfg_path = tmp / "nested" / "station.json"
    cfg = StationConfig(
        station_id="STATION-T3-TEST",
        station_name="T3 verify",
        api_url=base_url,
        token="TEST-TOKEN",
        dry_run=True,
        data_dir="data-rel",
        poll_interval_seconds=0.2,
        http_timeout_seconds=2.0,
        max_tasks_per_poll=5,
        log_level="debug",
    )
    try:
        written = cfg.save(cfg_path)
        loaded = StationConfig.load(cfg_path)
    except Exception as exc:
        check("config JSON 保存/加载", False, repr(exc))
        return
    check(
        "config JSON 保存/加载",
        written.resolve() == cfg_path.resolve(),
        "%s != %s" % (written, cfg_path),
    )
    check(
        "config 字段往返",
        loaded.station_id == cfg.station_id
        and loaded.api_url == cfg.api_url
        and loaded.token == cfg.token
        and loaded.dry_run is True
        and loaded.max_tasks_per_poll == 5,
        repr(loaded.to_dict()),
    )
    check(
        "config 相对 data_dir 按配置文件目录解析",
        loaded.data_dir_path == (cfg_path.parent / "data-rel").resolve(),
        str(loaded.data_dir_path),
    )
    check("config log_level 归一化", loaded.log_level == "DEBUG", loaded.log_level)

    bad = StationConfig(
        station_id="STATION-T3-TEST",
        token="TEST-TOKEN",
        api_url="http://192.0.2.1:5000",
    )
    try:
        bad.validate()
    except ValueError:
        check("config 默认拒绝非回环地址（不访问生产）", True)
    else:
        check("config 默认拒绝非回环地址（不访问生产）", False)

    try:
        build_pdf(0)
    except ValueError:
        check("dryrun 拒绝 0 页", True)
    else:
        check("dryrun 拒绝 0 页", False)


# --------------------------------------------------------------------------- 主流程
def run_checks() -> int:
    with tempfile.TemporaryDirectory(prefix="hn_station_t3_") as tmp_name:
        tmp = Path(tmp_name)
        state = StubState(token="TEST-TOKEN", station_id="STATION-T3-TEST")
        state.queue(make_task(1))
        server, thread = start_stub(state)
        port = int(server.server_address[1])
        base_url = "http://127.0.0.1:%d" % port

        check_config_roundtrip(tmp, base_url)

        config = StationConfig(
            station_id="STATION-T3-TEST",
            station_name="T3 verify",
            api_url=base_url,
            token="TEST-TOKEN",
            dry_run=True,
            data_dir=str(tmp / "data"),
            poll_interval_seconds=0.05,
            http_timeout_seconds=0.75,
            max_tasks_per_poll=5,
        )
        config.validate()
        config.ensure_dirs()
        check(
            "config 数据目录已创建",
            config.data_dir_path.is_dir() and config.dryrun_dir.is_dir(),
        )

        ledger = Ledger(config.ledger_path, station_id=config.station_id)
        cloud = CloudLink(config, ledger)
        runner = StationRunner(config, ledger, cloud)
        batch1 = ""
        batch2 = ""
        server_down = False
        try:
            # ---------------------------------------------------------- a
            summary = runner.run_once()
            check(
                "a 拉单 1 条并成功 dry-run",
                summary.polled == 1
                and summary.printed == 1
                and summary.failed == 0
                and summary.pull_error == "",
                repr(summary.as_dict()),
            )
            check("a 拉单携带 token/station 头", state.auth_ok is True)
            check(
                "a 拉单 query client_id/limit",
                state.last_query.get("client_id") == [config.station_id]
                and state.last_query.get("limit") == ["5"],
                repr(state.last_query),
            )
            check("a 有且仅有一个批次结果", len(summary.outcomes) == 1)
            if summary.outcomes:
                batch1 = summary.outcomes[0].batch_id
            check("a batch_id 是协议规范 UUID", P.is_valid_batch_id(batch1), batch1)
            check("a 账本判定已打印", ledger.is_printed(batch1))
            record1 = ledger.get_batch(batch1)
            check(
                "a 账本 DONE / 页数 / 张数落盘",
                record1 is not None
                and record1.stage == P.BatchStage.DONE
                and record1.page_count == 3
                and record1.counted_sheets == 3,
                repr(record1),
            )
            pdf1 = config.dryrun_dir / ("%s.pdf" % batch1)
            check_pdf(pdf1, 3, "a")
            check(
                "a 账本 dryrun_path 指向 PDF",
                record1 is not None and Path(record1.dryrun_path) == pdf1,
                record1.dryrun_path if record1 else "",
            )
            check(
                "a 服务端收到 1 条 print_success",
                count_success(state, batch1) == 1,
                "count=%d" % count_success(state, batch1),
            )
            success_events = [
                e
                for e in state.events
                if e.get("t") == P.Event.PRINT_SUCCESS and e.get("batch_id") == batch1
            ]
            check(
                "a print_success data 正确",
                bool(success_events)
                and success_events[0].get("data", {}).get("task_id") == 501
                and success_events[0].get("data", {}).get("sheets") == 3
                and success_events[0].get("data", {}).get("dry_run") is True,
                repr(success_events[0].get("data") if success_events else None),
            )
            check(
                "a outbox 已发送且无残留",
                ledger.outbox_sent_count() == 1 and ledger.outbox_pending_count() == 0,
                "sent=%d pending=%d"
                % (ledger.outbox_sent_count(), ledger.outbox_pending_count()),
            )
            record_again, created = ledger.begin_batch(
                batch1,
                order_id="ORD-T3-1",
                task_ids=("501",),
                expected_sheets=3,
                page_count=3,
            )
            check(
                "a begin_batch 按 batch_id 幂等",
                created is False and record_again.stage == P.BatchStage.DONE,
                repr(record_again),
            )

            # ---------------------------------------------------------- b
            state.queue(make_task(2))
            state.drop_reports_after_pull = True
            summary_b = runner.run_once()
            check(
                "b 拉单并出 PDF，但回报失败",
                summary_b.polled == 1
                and summary_b.printed == 1
                and summary_b.reports_sent == 0,
                repr(summary_b.as_dict()),
            )
            if summary_b.outcomes:
                batch2 = summary_b.outcomes[0].batch_id
            check("b batch2 与 batch1 不同", bool(batch2) and batch2 != batch1)
            check("b batch2 账本 DONE", ledger.is_printed(batch2))
            check(
                "b print_success 落 outbox 待补发",
                ledger.print_success_state(batch2) == "pending"
                and ledger.outbox_pending_count() == 1,
                "state=%s pending=%d"
                % (ledger.print_success_state(batch2), ledger.outbox_pending_count()),
            )
            check(
                "b 服务端尚未收到 batch2 success",
                count_success(state, batch2) == 0,
            )
            pending_entries = ledger.pending_outbox()
            check("b outbox 有一条", len(pending_entries) == 1)
            entry = pending_entries[0]
            wait_first = entry.next_attempt_at - time.time()
            check(
                "b 首次失败按 HTTP_RETRY 退避 1s",
                0.0 < wait_first <= 2.0,
                "wait=%.3f attempts=%d" % (wait_first, entry.attempts),
            )
            check_pdf(config.dryrun_dir / ("%s.pdf" % batch2), 3, "b")

            # 真正把桩服务端关掉：pull 与 outbox 补发都应失败，事件不能丢。
            stop_stub(server, thread)
            server_down = True
            summary_down = runner.run_once()
            check(
                "b 服务端关闭时拉单失败",
                summary_down.pull_error != "" and summary_down.polled == 0,
                repr(summary_down.as_dict()),
            )
            check(
                "b 服务端关闭时事件仍留在 outbox",
                summary_down.reports_sent == 0
                and ledger.outbox_pending_count() == 1
                and count_success(state, batch2) == 0,
                "pending=%d" % ledger.outbox_pending_count(),
            )
            entry_down = ledger.pending_outbox()[0]
            wait_second = entry_down.next_attempt_at - time.time()
            check(
                "b 第二次失败按 HTTP_RETRY 退避 3s",
                entry_down.attempts == 2 and 0.5 < wait_second <= 4.5,
                "wait=%.3f attempts=%d" % (wait_second, entry_down.attempts),
            )

            # 恢复：同一端口重启桩服务端（若端口被占用则退回随机端口）。
            with state.lock:
                state.reports_mode = "ok"
            try:
                server, thread = start_stub(state, port=port)
            except OSError:
                server, thread = start_stub(state)
                port = int(server.server_address[1])
                base_url = "http://127.0.0.1:%d" % port
                config.api_url = base_url
            server_down = False
            old_event_id = entry_down.event_id
            cloud.close()
            cloud = CloudLink(config, ledger)
            runner = StationRunner(config, ledger, cloud)
            summary_recover = runner.run_once()
            check(
                "b 恢复后补发成功",
                summary_recover.reports_sent == 1
                and ledger.outbox_pending_count() == 0
                and ledger.print_success_state(batch2) == "sent",
                repr(summary_recover.as_dict()),
            )
            check(
                "b 服务端收到 batch2 success 一次",
                count_success(state, batch2) == 1,
                "count=%d" % count_success(state, batch2),
            )
            check(
                "b 补发复用同一 event_id（服务端可幂等）",
                state.event_ids.count(old_event_id) == 1,
                "count=%d" % state.event_ids.count(old_event_id),
            )
            summary_no_dup = runner.run_once()
            check(
                "b 再次轮询不重复回报",
                summary_no_dup.reports_sent == 0
                and count_success(state, batch2) == 1
                and ledger.outbox_pending_count() == 0,
                repr(summary_no_dup.as_dict()),
            )

            # ---------------------------------------------------------- c
            bytes_before = pdf1.read_bytes()
            mtime_before = pdf1.stat().st_mtime_ns
            success_before = count_success(state, batch1)
            ledger.close()
            cloud.close()

            ledger2 = Ledger(config.ledger_path, station_id=config.station_id)
            check("c 重启后账本仍判已打印", ledger2.is_printed(batch1))
            check(
                "c 重启后 print_success 仍为已发送",
                ledger2.print_success_state(batch1) == "sent",
            )
            ledger2.close()

            ledger2 = Ledger(config.ledger_path, station_id=config.station_id)
            cloud2 = CloudLink(config, ledger2)
            runner2 = StationRunner(config, ledger2, cloud2)
            state.queue(make_task(1))  # 云端重新推送同一个任务
            summary_restart = runner2.run_once()
            check(
                "c 重启后同一 batch 不重复出纸/回报",
                summary_restart.polled == 1
                and summary_restart.printed == 0
                and summary_restart.skipped == 1
                and summary_restart.failed == 0,
                repr(summary_restart.as_dict()),
            )
            if summary_restart.outcomes:
                check(
                    "c 重启后 batch_id 稳定派生",
                    summary_restart.outcomes[0].batch_id == batch1,
                    "%s != %s"
                    % (summary_restart.outcomes[0].batch_id, batch1),
                )
                check(
                    "c 走的是「已发送」分支而非通用跳过",
                    "print_success 已发送" in summary_restart.outcomes[0].detail,
                    summary_restart.outcomes[0].detail,
                )
            check(
                "c PDF 字节未重写",
                pdf1.read_bytes() == bytes_before,
                "len=%d" % len(pdf1.read_bytes()),
            )
            check(
                "c PDF mtime 未变化",
                pdf1.stat().st_mtime_ns == mtime_before,
                "%s != %s" % (pdf1.stat().st_mtime_ns, mtime_before),
            )
            check(
                "c 服务端 batch1 success 未增加",
                count_success(state, batch1) == success_before == 1,
                "count=%d before=%d" % (count_success(state, batch1), success_before),
            )
            check(
                "c 无新增 outbox",
                ledger2.outbox_pending_count() == 0
                and ledger2.outbox_sent_count() == 2,
                "pending=%d sent=%d"
                % (ledger2.outbox_pending_count(), ledger2.outbox_sent_count()),
            )

            # ---------------------------------------------------------- outbox FIFO / 幂等
            fifo_ledger = Ledger(tmp / "fifo" / "ledger.sqlite3", station_id=config.station_id)
            fifo_cloud = CloudLink(config, fifo_ledger)
            fifo_batches: list[str] = []
            for index in range(2):
                batch_id = P.new_batch_id()
                fifo_batches.append(batch_id)
                message = P.build_push(
                    P.Event.PRINT_SUCCESS,
                    data={
                        "task_id": 700 + index,
                        "batch_id": batch_id,
                        "dry_run": True,
                    },
                    batch_id=batch_id,
                    station_id=config.station_id,
                )
                fifo_ledger.enqueue_outbox(message)
            pending = fifo_ledger.pending_outbox()
            check(
                "outbox 按 seq FIFO",
                [item.batch_id for item in pending] == fifo_batches,
                repr([item.batch_id for item in pending]),
            )
            before = len(state.events)
            flush1 = fifo_cloud.flush_outbox(force=True)
            sent_batches = [
                event.get("batch_id") for event in state.events[before:]
            ]
            check(
                "outbox 补发按顺序发送",
                flush1.sent == 2
                and flush1.pending == 0
                and sent_batches == fifo_batches,
                repr(sent_batches),
            )
            flush2 = fifo_cloud.flush_outbox(force=True)
            check(
                "outbox 已发送不重发",
                flush2.sent == 0
                and flush2.pending == 0
                and len(state.events) == before + 2,
                repr(flush2),
            )
            fifo_cloud.close()
            fifo_ledger.close()
            ledger2.close()
            cloud2.close()
        finally:
            if server_down:
                try:
                    stop_stub(server, thread)
                except Exception:
                    pass
            else:
                stop_stub(server, thread)
            try:
                ledger.close()
            except Exception:
                pass
            try:
                cloud.close()
            except Exception:
                pass
            try:
                ledger2.close()  # type: ignore[has-type]
            except Exception:
                pass
            try:
                cloud2.close()  # type: ignore[has-type]
            except Exception:
                pass

    print("\nT3 verify_station_ledger: %d passed, %d failed" % (PASS, FAIL))
    return 0 if FAIL == 0 else 1


def main() -> int:
    started = time.time()
    try:
        return run_checks()
    except Exception:
        traceback.print_exc()
        print("\nT3 verify_station_ledger: 未捕获异常，判失败")
        return 1
    finally:
        elapsed = time.time() - started
        if elapsed > 60.0:
            print("[WARN] 验收耗时 %.1fs 超过 60s 预算" % elapsed)


if __name__ == "__main__":
    raise SystemExit(main())
