#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""站点 T4 真实打印链路验收（假打印机 + 127.0.0.1 桩，不碰真实队列、不出纸）。

覆盖：
  1. 配置：dry_run=false 必须有 printer_name、paper 归一化/往返；下载 URL 只准同源。
  2. 成功：docx → 假 Convert → PDF 页数/页码范围/份数 → 假单面打印 1 次 →
     账本 DONE（page_count/expected/counted）→ 一条 print_success（dry_run=false）。
  3. 重投：同 batch 再来一次不转换、不打印、不重复回报。
  4. 失败：MD5 不符 / 下载 404 / 缺 md5 / 扩展名不支持 / 转换失败 / PDF 0 页 /
     打印失败 / [部分出纸] / cover_page=true——各自 aborted + print_fail，不重打。
  5. 双面单直接 skip，不下载不打印。
  6. 重启恢复：账本停在 printing_pass1 的重启后 aborted、不自动重打（不加载真打印）。
  7. 长作业保活：假打印 sleep 期间持续发 print_keepalive（带 batch/task_id）。
  8. 真 adapter：RealPrinter 构造校验 + 模块 import 不加载 pdf_printer/converter。

退出码 0 = 全绿。
"""
from __future__ import annotations

import hashlib
import io
import json
import os
import sys
import tempfile
import threading
import time
import traceback
import urllib.parse
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from typing import Any

REPO = Path(__file__).resolve().parents[2]
if str(REPO) not in sys.path:
    sys.path.insert(0, str(REPO))

try:
    sys.stdout = io.TextIOWrapper(
        sys.stdout.buffer, encoding="utf-8", errors="replace", line_buffering=True
    )
except Exception:
    pass

from local_print_tool.station import StationConfig, Ledger, protocol as P  # noqa: E402
from local_print_tool.station.cloud_link import CloudError, CloudLink  # noqa: E402
from local_print_tool.station.job_runner import (  # noqa: E402
    IncomingTask,
    StationRunner,
    derive_batch_id,
)

STATION_ID = "STATION-T4-TEST"
TOKEN = "t4-test-token"
PASS = 0
FAIL = 0
FAILED: list[str] = []


def check(name: str, cond: Any, detail: str = "") -> bool:
    global PASS, FAIL
    ok = bool(cond)
    if ok:
        PASS += 1
        print("  [PASS] %s" % name)
    else:
        FAIL += 1
        FAILED.append(name)
        print("  [FAIL] %s%s" % (name, ("  :: " + str(detail)) if detail else ""))
    return ok


# --------------------------------------------------------------------------- 桩服务端
class StubState:
    def __init__(self) -> None:
        self.lock = threading.RLock()
        self.orders: list[dict[str, Any]] = []
        self.files: dict[str, bytes] = {}
        self.events: list[dict[str, Any]] = []
        self.requests: list[tuple[str, str]] = []
        self.download_fail_status = 0
        self.download_requests = 0
        self.pull_count = 0


class StubHandler(BaseHTTPRequestHandler):
    server_version = "T4Stub/1.0"
    protocol_version = "HTTP/1.1"
    state: StubState

    def log_message(self, fmt: str, *args: Any) -> None:
        return

    def _send(self, status: int, body: bytes, ctype: str = "application/json") -> None:
        self.send_response(status)
        self.send_header("Content-Type", ctype)
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        try:
            self.wfile.write(body)
        except OSError:
            pass

    def _json(self, status: int, obj: Any) -> None:
        self._send(status, json.dumps(obj, ensure_ascii=False).encode("utf-8"))

    def _auth(self) -> bool:
        if self.headers.get("X-Printer-Token") != TOKEN or self.headers.get("X-Station-API") != "1":
            self._json(401, {"success": False, "message": "bad auth"})
            return False
        return True

    def do_GET(self) -> None:  # noqa: N802
        parsed = urllib.parse.urlparse(self.path)
        with self.state.lock:
            self.state.requests.append(("GET", parsed.path))
        if parsed.path == "/api/pull_queued_orders":
            if not self._auth():
                return
            with self.state.lock:
                self.state.pull_count += 1
                orders = [dict(x) for x in self.state.orders]
            self._json(200, {"success": True, "orders": orders, "count": len(orders),
                             "take_orders": True})
            return
        if parsed.path.startswith("/dl/"):
            key = parsed.path[len("/dl/"):]
            with self.state.lock:
                self.state.download_requests += 1
                fail = self.state.download_fail_status
                data = self.state.files.get(key)
            if fail:
                self._json(fail, {"success": False, "message": "stub download failure"})
                return
            if data is None:
                self._json(404, {"success": False, "message": "no file"})
                return
            self._send(200, data, "application/octet-stream")
            return
        self._json(404, {"success": False, "message": "not found"})

    def do_POST(self) -> None:  # noqa: N802
        parsed = urllib.parse.urlparse(self.path)
        with self.state.lock:
            self.state.requests.append(("POST", parsed.path))
        if parsed.path != "/api/station/event":
            self._json(404, {"success": False, "message": "not found"})
            return
        if not self._auth():
            return
        try:
            length = int(self.headers.get("Content-Length") or "0")
        except ValueError:
            length = 0
        body = self.rfile.read(length) if length > 0 else b""
        try:
            msg = P.decode_message(body)
            P.validate_message(msg, require_station_id=True)
        except Exception as exc:  # noqa: BLE001
            self._json(400, {"success": False, "message": "bad envelope: %s" % exc})
            return
        with self.state.lock:
            self.state.events.append(msg.to_dict())
        self._json(200, {"success": True, "applied": True, "event": msg.type})


class StubServer(ThreadingHTTPServer):
    daemon_threads = True
    allow_reuse_address = True


# --------------------------------------------------------------------------- 假打印机后端
class FakePrinter:
    def __init__(
        self,
        *,
        pages: int = 5,
        indices: list[int] | None = None,
        print_result: tuple[bool, str] = (True, "打印成功 (fake)"),
        convert_error: Exception | None = None,
        print_error: Exception | None = None,
        print_sleep: float = 0.0,
    ) -> None:
        self.pages = pages
        self.indices = indices
        self.print_result = print_result
        self.convert_error = convert_error
        self.print_error = print_error
        self.print_sleep = print_sleep
        self.convert_calls: list[dict[str, Any]] = []
        self.print_calls: list[dict[str, Any]] = []

    def convert(self, source_path, output_pdf, *, allow_cloud_com=False,
                image_orientation="auto"):
        self.convert_calls.append({
            "source": str(source_path), "output": str(output_pdf),
            "allow_cloud_com": allow_cloud_com,
            "image_orientation": image_orientation,
        })
        if self.convert_error is not None:
            raise self.convert_error
        Path(output_pdf).write_bytes(b"%PDF-1.4\n% fake converted\n")

    def page_count(self, pdf_path) -> int:
        return int(self.pages)

    def page_indices(self, page_range: str, total_pages: int) -> list[int]:
        if self.indices is not None:
            return list(self.indices)
        if page_range == "1,3-4":
            return [0, 2, 3]
        return list(range(int(total_pages)))

    def print_pdf(self, pdf_path, *, copies, page_range="", orientation=""):
        self.print_calls.append({
            "pdf": str(pdf_path), "copies": copies, "page_range": page_range,
            "orientation": orientation,
        })
        if self.print_sleep:
            time.sleep(self.print_sleep)
        if self.print_error is not None:
            raise self.print_error
        return self.print_result


class Harness:
    """一个桩服务端 + 临时数据目录 + 真 CloudLink/Ledger + 假打印机。"""

    def __init__(self, tmp: Path, printer: FakePrinter, *, keepalive_interval: float = 5.0) -> None:
        self.state = StubState()
        handler = type("BoundStub", (StubHandler,), {"state": self.state})
        self.server = StubServer(("127.0.0.1", 0), handler)
        self.thread = threading.Thread(
            target=self.server.serve_forever, kwargs={"poll_interval": 0.01}, daemon=True
        )
        self.thread.start()
        self.base = "http://127.0.0.1:%d" % self.server.server_port
        self.tmp = tmp
        self.cfg = StationConfig(
            station_id=STATION_ID,
            station_name="T4 test station",
            api_url=self.base,
            token=TOKEN,
            dry_run=False,
            data_dir=str(tmp / "data"),
            poll_interval_seconds=0.05,
            http_timeout_seconds=5.0,
            max_tasks_per_poll=1,
            allow_remote=False,
            log_level="INFO",
            printer_name="Fake Printer 1020",
            paper="A4",
        )
        self.cfg.validate()
        self.cfg.ensure_dirs()
        self.printer = printer
        self.ledger = Ledger(self.cfg.ledger_path, station_id=STATION_ID)
        self.cloud = CloudLink(self.cfg, self.ledger)
        self.runner = StationRunner(
            self.cfg, self.ledger, self.cloud, printer=printer,
            keepalive_interval=keepalive_interval,
        )

    def add_file(self, key: str, content: bytes) -> str:
        self.state.files[key] = content
        return self.base + "/dl/" + key + "?t=fake-signature"

    def close(self) -> None:
        try:
            self.cloud.close()
        except Exception:
            pass
        try:
            self.ledger.close()
        except Exception:
            pass
        try:
            self.server.shutdown()
        except Exception:
            pass
        try:
            self.server.server_close()
        except Exception:
            pass
        self.thread.join(timeout=3.0)

    def event_types(self) -> list[str]:
        with self.state.lock:
            return [str(e.get("t")) for e in self.state.events]

    def events_of(self, event_type: str) -> list[dict[str, Any]]:
        with self.state.lock:
            return [e for e in self.state.events if e.get("t") == event_type]

    def order(self, *, key: str = "f1", task_id: int = 5555, order_id: int = 2440,
              file_name: str = "test.docx", content: bytes = b"PK fake-docx body",
              copies: int = 1, page_range: str = "", duplex: str = "off",
              uploader_is_admin: bool = False, image_orientation: str = "landscape",
              source_md5: str | None = None, cover_page: bool = False) -> dict[str, Any]:
        url = self.add_file(key, content)
        md5 = hashlib.md5(content).hexdigest()
        return {
            "id": task_id, "task_id": task_id, "order_id": order_id,
            "order_number": "T4-TEST-%s" % task_id, "file_id": "file-%s" % key,
            "file": file_name, "file_name": file_name,
            "source_md5": md5 if source_md5 is None else source_md5,
            "download_url": url, "copies": copies, "page_range": page_range,
            "duplex": duplex, "image_orientation": image_orientation,
            "uploader_is_admin": uploader_is_admin, "cover_page": cover_page,
            "is_admin_print": False, "owner_name": "",
        }


# --------------------------------------------------------------------------- 用例
def test_config_and_download_url() -> None:
    print("\n== 1. 配置与下载 URL ==")
    base = dict(
        station_id="STATION-T4-TEST", token="T", api_url="http://127.0.0.1:9",
        dry_run=False,
    )
    bad = StationConfig(**base, printer_name="")
    try:
        bad.validate()
        check("dry_run=false 且无 printer_name 被拒", False)
    except ValueError:
        check("dry_run=false 且无 printer_name 被拒", True)
    try:
        StationConfig(**base, printer_name="X", paper="A0").validate()
        check("非法 paper 被拒", False)
    except ValueError:
        check("非法 paper 被拒", True)

    cfg = StationConfig(**base, printer_name="Fake Printer", paper="a4")
    cfg.validate()
    check("paper 归一化为 A4", cfg.paper == "A4", cfg.paper)
    rt = StationConfig.from_dict(cfg.to_dict(), config_path="x.json")
    check("新字段 to_dict/from_dict 往返",
          rt.printer_name == "Fake Printer" and rt.paper == "A4" and rt.dry_run is False)

    # 旧配置无 printer_name/paper → 默认值仍可加载（dry_run=true 不要求打印机）
    old = {k: v for k, v in cfg.to_dict().items() if k not in ("printer_name", "paper")}
    old["dry_run"] = True
    rt2 = StationConfig.from_dict(old)
    check("旧配置缺新字段走默认", rt2.printer_name == "" and rt2.paper == "A4" and rt2.dry_run is True)

    from local_print_tool.station.__main__ import build_parser
    parsed = build_parser().parse_args(["--check"])
    check("CLI 提供不领单的 --check 入口", parsed.check is True)

    with tempfile.TemporaryDirectory(prefix="hn_t4_cfg_") as tmp:
        h = Harness(Path(tmp), FakePrinter())
        try:
            url = h.add_file("u1", b"abc")
            check("同源绝对下载 URL 接受", h.cloud.resolve_download_url(url) == url)
            check("相对下载 URL 归一为绝对",
                  h.cloud.resolve_download_url("/dl/u1") == h.base + "/dl/u1")
            try:
                h.cloud.resolve_download_url("http://127.0.0.1:9/dl/x")
                check("不同端口/主机的下载 URL 被拒", False)
            except CloudError:
                check("不同端口/主机的下载 URL 被拒", True)
            try:
                h.cloud.download_bytes("https://evil.example/dl/x")
                check("www 外站下载 URL 被拒", False)
            except CloudError:
                check("www 外站下载 URL 被拒", True)
            got = h.cloud.download_bytes(url)
            check("download_bytes 返回原始字节", got == b"abc", repr(got))
        finally:
            h.close()


def test_success_and_reoffer() -> None:
    print("\n== 2. 成功链路 / 重投不重打 ==")
    with tempfile.TemporaryDirectory(prefix="hn_t4_ok_") as tmp:
        printer = FakePrinter(pages=5, indices=[0, 2, 3])
        h = Harness(Path(tmp), printer)
        try:
            content = b"PK fake docx for success"
            order = h.order(key="ok1", task_id=7001, order_id=3001, content=content,
                            copies=2, page_range="1,3-4", uploader_is_admin=True)
            h.state.orders = [order]
            summary = h.runner.run_once()
            md5 = hashlib.md5(content).hexdigest()
            batch = derive_batch_id(STATION_ID, "3001", "7001", md5)
            rec = h.ledger.get_batch(batch)
            check("入口判定：processed=1/printed=1",
                  summary.polled == 1 and summary.printed == 1 and not summary.failed,
                  summary.as_dict())
            check("真机 run_once 写了 station.alive 状态屏心跳",
                  (h.cfg.data_dir_path / "station.alive").is_file())
            check("账本 DONE / expected=counted=6 / page_count=5",
                  rec is not None and rec.stage == "done" and rec.expected_sheets == 6
                  and rec.counted_sheets == 6 and rec.page_count == 5,
                  str(rec))
            check("outbox 无待发（print_success 已发送）",
                  h.ledger.outbox_pending_count() == 0
                  and h.ledger.print_success_state(batch) == "sent")
            check("转换调用 1 次，allow_cloud_com 来自 uploader_is_admin",
                  len(printer.convert_calls) == 1
                  and printer.convert_calls[0]["allow_cloud_com"] is True
                  and printer.convert_calls[0]["image_orientation"] == "landscape",
                  printer.convert_calls)
            check("打印调用 1 次：copies=2 / page_range 保留 / orientation=landscape",
                  len(printer.print_calls) == 1
                  and printer.print_calls[0]["copies"] == 2
                  and printer.print_calls[0]["page_range"] == "1,3-4"
                  and printer.print_calls[0]["orientation"] == "landscape",
                  printer.print_calls)
            src = h.cfg.files_dir / (md5 + ".docx")
            pdf = h.cfg.files_dir / (md5 + ".pdf")
            check("源文件按 md5 落持久 files/，内容一致",
                  src.exists() and src.read_bytes() == content, str(src))
            check("PDF 落盘且记录路径正确",
                  pdf.exists() and rec is not None and rec.dryrun_path == str(pdf),
                  str(pdf))
            check("下载用原始字节并发生 1 次 GET /dl",
                  h.state.download_requests == 1, h.state.download_requests)
            succ = h.events_of("print_success")
            check("恰好 1 条 print_success 且 dry_run=false / sheets=6 / page_count=5",
                  len(succ) == 1
                  and succ[0].get("data", {}).get("dry_run") is False
                  and succ[0].get("data", {}).get("sheets") == 6
                  and succ[0].get("data", {}).get("page_count") == 5,
                  succ)
            check("print_success 带 batch_id 与整数 task_id",
                  succ and succ[0].get("batch_id") == batch
                  and succ[0].get("data", {}).get("task_id") == 7001)
            check("没有 print_fail", not h.events_of("print_fail"))
            check("站点状态事件走了 real 路径（paused=false）",
                  any(e.get("data", {}).get("paused") is False
                      for e in h.events_of("station_state")))

            # 重投：同样 orders 再跑一次，账本 DONE → skip，不转换/不打印/不回报
            before_events = len(h.state.events)
            summary2 = h.runner.run_once()
            check("重投走账本 DONE → skip，不再调用假打印/转换",
                  summary2.printed == 0 and summary2.skipped == 1
                  and len(printer.print_calls) == 1 and len(printer.convert_calls) == 1,
                  summary2.as_dict())
            check("重投没有第二条 print_success",
                  len([e for e in h.events_of("print_success")]) == 1
                  and len(h.state.events) >= before_events)
        finally:
            h.close()


def _run_fail_case(label: str, *, build_order, printer_kwargs=None,
                   expect_code: str, expect_calls: str = "none",
                   expect_fault: bool = False) -> None:
    """一个失败用例：断言 failed / aborted / print_fail / 不重复打印。"""
    with tempfile.TemporaryDirectory(prefix="hn_t4_fail_") as tmp:
        printer = FakePrinter(**(printer_kwargs or {}))
        h = Harness(Path(tmp), printer)
        try:
            order = h.order(**build_order(h))
            h.state.orders = [order]
            summary = h.runner.run_once()
            batch = IncomingTask.from_order(order, STATION_ID).batch_id
            rec = h.ledger.get_batch(batch)
            fails = h.events_of("print_fail")
            detail = (fails[0].get("data", {}).get("code", "") if fails else "")
            check("%s：failed=1 且账本 aborted" % label,
                  summary.failed == 1 and summary.printed == 0
                  and rec is not None and rec.stage == "aborted",
                  summary.as_dict())
            check("%s：print_fail 含 %s" % (label, expect_code),
                  len(fails) == 1 and expect_code in detail, detail)
            check("%s：outbox 已发/无 pending" % label,
                  h.ledger.outbox_pending_count() == 0
                  and h.ledger.print_success_state(batch) == "missing")
            if expect_calls == "none":
                check("%s：没有调用假打印" % label, len(printer.print_calls) == 0)
            elif expect_calls == "one":
                check("%s：假打印恰好调用 1 次" % label, len(printer.print_calls) == 1)

            # 重投同 task：账本 aborted → skip，不再下载/转换/打印
            old_dl = h.state.download_requests
            old_convert = len(printer.convert_calls)
            old_print = len(printer.print_calls)
            summary2 = h.runner.run_once()
            if expect_fault:
                check("%s：打印级失败写 FAULT，下一轮停领单" % label,
                      (h.cfg.data_dir_path / "FAULT").exists()
                      and summary2.polled == 0 and "fault" in str(summary2.pull_error).lower()
                      and not summary2.failed,
                      summary2.as_dict())
                check("%s：fault 期间不重复下载/转换/打印" % label,
                      len(printer.print_calls) == old_print
                      and len(printer.convert_calls) == old_convert
                      and h.state.download_requests == old_dl)
                (h.cfg.data_dir_path / "FAULT").unlink()
                summary3 = h.runner.run_once()
                check("%s：清 FAULT 后同 task 由账本 aborted 跳过" % label,
                      summary3.skipped == 1 and summary3.failed == 0
                      and summary3.polled == 1
                      and len(printer.print_calls) == old_print,
                      summary3.as_dict())
            else:
                check("%s：重投 skip 不重打" % label,
                      summary2.failed == 0 and summary2.skipped == 1
                      and len(printer.print_calls) == old_print
                      and len(printer.convert_calls) == old_convert
                      and h.state.download_requests == old_dl,
                      summary2.as_dict())
        finally:
            h.close()


def test_failure_cases() -> None:
    print("\n== 3. 失败 / 部分出纸 / 不重打 ==")
    _run_fail_case(
        "MD5 不符",
        build_order=lambda h: dict(key="badmd5", task_id=7101, order_id=3101,
                                   source_md5="0" * 32),
        expect_code="MD5_MISMATCH",
    )
    _run_fail_case(
        "缺 source_md5",
        build_order=lambda h: dict(key="nomd5", task_id=7102, order_id=3102,
                                   source_md5=""),
        expect_code="MD5_MISSING",
    )
    _run_fail_case(
        "扩展名不支持",
        build_order=lambda h: dict(key="exe", task_id=7103, order_id=3103,
                                   file_name="malware.exe"),
        expect_code="UNSUPPORTED_FILE",
    )
    _run_fail_case(
        "cover_page=true 暂不支持",
        build_order=lambda h: dict(key="cover", task_id=7104, order_id=3104,
                                   cover_page=True),
        expect_code="UNSUPPORTED_OPTION",
    )
    _run_fail_case(
        "转换失败",
        build_order=lambda h: dict(key="conv", task_id=7105, order_id=3105),
        printer_kwargs={"convert_error": RuntimeError("simulated convert failure")},
        expect_code="CONVERT_FAILED",
    )
    _run_fail_case(
        "PDF 0 页",
        build_order=lambda h: dict(key="zero", task_id=7106, order_id=3106),
        printer_kwargs={"pages": 0},
        expect_code="PDF_INVALID",
    )
    _run_fail_case(
        "打印失败（未出纸）",
        build_order=lambda h: dict(key="printfail", task_id=7107, order_id=3107),
        printer_kwargs={"print_result": (False, "打印机不可用：缺纸")},
        expect_code="PRINT_FAILED",
        expect_calls="one",
        expect_fault=True,
    )
    _run_fail_case(
        "部分出纸",
        build_order=lambda h: dict(key="partial", task_id=7108, order_id=3108),
        printer_kwargs={"print_result": (False, "[部分出纸] 卡纸")},
        expect_code="PARTIAL_PRINT",
        expect_calls="one",
        expect_fault=True,
    )
    # 下载 404 单独做，因为需要先设置 state.download_fail_status
    with tempfile.TemporaryDirectory(prefix="hn_t4_dl_") as tmp:
        printer = FakePrinter()
        h = Harness(Path(tmp), printer)
        try:
            order = h.order(key="dl404", task_id=7109, order_id=3109)
            h.state.download_fail_status = 404
            h.state.orders = [order]
            summary = h.runner.run_once()
            batch = derive_batch_id(STATION_ID, "3109", "7109",
                                    order["source_md5"])
            fails = h.events_of("print_fail")
            check("下载 404：failed + aborted + DOWNLOAD_FAILED",
                  summary.failed == 1
                  and h.ledger.get_batch(batch).stage == "aborted"
                  and len(fails) == 1
                  and "DOWNLOAD_FAILED" in fails[0].get("data", {}).get("code", ""))
            check("下载 404：不转换不打印",
                  not printer.convert_calls and not printer.print_calls)
        finally:
            h.close()

    print("\n== 4. 双面单跳过 ==")
    with tempfile.TemporaryDirectory(prefix="hn_t4_dup_") as tmp:
        printer = FakePrinter()
        h = Harness(Path(tmp), printer)
        try:
            order = h.order(key="duplex", task_id=7110, order_id=3110, duplex="on")
            h.state.orders = [order]
            summary = h.runner.run_once()
            check("duplex=on：unsupported→skipped，不下载/转换/打印",
                  summary.skipped == 1 and summary.printed == 0 and summary.failed == 0
                  and h.state.download_requests == 0
                  and not printer.convert_calls and not printer.print_calls,
                  summary.as_dict())
            check("双面单不产生 print_fail/success",
                  not h.events_of("print_fail") and not h.events_of("print_success"))
            check("双面单不建账本", h.ledger.get_batch(
                derive_batch_id(STATION_ID, "3110", "7110",
                                hashlib.md5(b"PK fake-docx body").hexdigest())) is None)
        finally:
            h.close()


def test_crash_recovery() -> None:
    print("\n== 5. 重启恢复：不自动重打 ==")
    with tempfile.TemporaryDirectory(prefix="hn_t4_crash_") as tmp:
        printer = FakePrinter()
        h = Harness(Path(tmp), printer)
        try:
            content = b"PK crash-body"
            order = h.order(key="crash", task_id=7201, order_id=3201, content=content)
            task = IncomingTask.from_order(order, STATION_ID)
            h.ledger.begin_batch(
                task.batch_id, order_id=task.order_id, task_ids=(task.task_id,),
                expected_sheets=3, page_count=3, note="simulate crash",
            )
            h.ledger.set_stage(task.batch_id, P.BatchStage.PRINTING_PASS1)
            h.state.orders = [order]
            summary = h.runner.run_once()
            rec = h.ledger.get_batch(task.batch_id)
            check("重启后发现 printing_pass1 → aborted",
                  rec is not None and rec.stage == "aborted")
            check("恢复后写 FAULT 并停领单（不自动重打/不调用假打印机）",
                  (h.cfg.data_dir_path / "FAULT").exists()
                  and "fault" in str(summary.pull_error).lower()
                  and len(printer.print_calls) == 0 and len(printer.convert_calls) == 0
                  and summary.failed == 0 and summary.polled == 0,
                  summary.as_dict())
            check("恢复路径不发 print_success / print_fail",
                  not h.events_of("print_success") and not h.events_of("print_fail"))
            check("没有遗留非终态批次", h.ledger.unfinished_batches() == [])
            (h.cfg.data_dir_path / "FAULT").unlink()
            summary2 = h.runner.run_once()
            check("清 FAULT 后同 task 仍由账本 aborted 跳过，不重打",
                  summary2.skipped == 1 and len(printer.print_calls) == 0,
                  summary2.as_dict())
        finally:
            h.close()


def test_keepalive() -> None:
    print("\n== 6. 长作业保活 ==")
    with tempfile.TemporaryDirectory(prefix="hn_t4_keep_") as tmp:
        printer = FakePrinter(pages=1, indices=[0], print_sleep=0.28)
        h = Harness(Path(tmp), printer, keepalive_interval=0.05)
        try:
            order = h.order(key="keep", task_id=7301, order_id=3301, content=b"PK keep")
            h.state.orders = [order]
            summary = h.runner.run_once()
            keeps = h.events_of("print_keepalive")
            check("打印成功且期间发出多次 print_keepalive",
                  summary.printed == 1 and len(keeps) >= 2, len(keeps))
            batch = IncomingTask.from_order(order, STATION_ID).batch_id
            check("每条 keepalive 都带同一 batch_id 和 task_id",
                  all(k.get("batch_id") == batch
                      and k.get("data", {}).get("task_id") == 7301 for k in keeps),
                  keeps[:2])
            check("keepalive 之后仍有 print_success",
                  len(h.events_of("print_success")) == 1)
        finally:
            h.close()


def test_real_adapter_import() -> None:
    print("\n== 7. RealPrinter 适配层 ==")
    # 清掉任何已加载状态后 import station.printer_real：顶层不得拉入 pdf_printer/converter
    for name in ("pdf_printer", "converter", "pypdf", "fitz", "pymupdf"):
        sys.modules.pop(name, None)
    from local_print_tool.station import printer_real

    check("printer_real 顶层 import 不加载 pdf_printer/converter",
          "pdf_printer" not in sys.modules and "converter" not in sys.modules)
    try:
        printer_real.RealPrinter("")
        check("RealPrinter 空打印机名被拒", False)
    except ValueError:
        check("RealPrinter 空打印机名被拒", True)
    rp = printer_real.RealPrinter("Fake Printer 1020", "a4")
    check("RealPrinter 保存归一化 paper 和打印机名",
          rp.printer_name == "Fake Printer 1020" and rp.paper == "A4")

    # 不加载真 pdf_printer：塞一个假模块只验适配层怎么传参
    class FakePP:
        def __init__(self) -> None:
            self.calls: list[tuple[str, dict[str, Any]]] = []

        def print_pdf(self, path, **kwargs):
            self.calls.append((str(path), dict(kwargs)))
            return True, "fake ok"

    fake_pp = FakePP()
    rp._pdf_printer = fake_pp
    ok, msg = rp.print_pdf(
        Path("x.pdf"), copies=2, page_range="1,3-4",
        orientation="landscape", progress_callback=None,
    )
    call = fake_pp.calls[0][1] if fake_pp.calls else {}
    check("RealPrinter 调 print_pdf 参数：duplex=off / copies / range / orientation / paper",
          ok is True and msg == "fake ok"
          and call.get("printer_name") == "Fake Printer 1020"
          and call.get("duplex") == "off"
          and call.get("copies") == 2
          and call.get("page_range") == "1,3-4"
          and call.get("orientation") == "landscape"
          and call.get("paper") == "A4"
          and call.get("dpi") == 0,
          call)


def main() -> int:
    for fn in (
        test_config_and_download_url,
        test_success_and_reoffer,
        test_failure_cases,
        test_crash_recovery,
        test_keepalive,
        test_real_adapter_import,
    ):
        try:
            fn()
        except Exception:
            traceback.print_exc()
            FAILED.append(fn.__name__ + " (exception)")
            return 1
    print("\n---- 汇总：PASS %d / FAIL %d ----" % (PASS, FAIL))
    if FAIL:
        print("失败项：" + "; ".join(FAILED))
        return 1
    print("全部通过")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
