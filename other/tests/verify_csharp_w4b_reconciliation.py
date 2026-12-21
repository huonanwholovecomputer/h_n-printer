#!/usr/bin/env python3
"""W4b 冲刺 B1 对账（只读，不改 Python 实现/默认账本）：

启动 C# Hn.LocalServer（真实 LocalHttpHost，127.0.0.1 随机端口），用临时账本/临时价格配置跑：
  1) 外部监视单只读 payload 与既有 stats_server.build_external_prints_payload（Python 真源）逐键一致；
  2) 人工订正状态（终态白名单）与归属/类型（receive/self）后两边 payload 与响应一致；非法值两边错误码一致；
  3) 硬规矩 16：/api/proxy 严格白名单，所有缩略图/预览端点（含 local order_thumb）拒绝且不打上游；
     /api/local/file_preview 为独立二进制路由；云端 token 只走出站 X-Printer-Token 头，查询串 token 被剥离；
  4) 启动令牌门（X-Launch-Token 头 / HTML 入口 ?token=）、Host 白名单、真实 settlement.html 注入与静态托管；
  5) 有效页数/张数口径：外部记录 pages/duplex/copies/simplex_pages 的金额与 total_pages/total_sheets 与 Python 一致。

用法（仓库根目录）：python other/tests/verify_csharp_w4b_reconciliation.py
"""
from __future__ import annotations

import http.client
import json
import os
import shutil
import subprocess
import sys
import tempfile
import threading
import time
import urllib.error
import urllib.request
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
LOCAL_TOOL = os.path.join(ROOT, "local_print_tool")
if LOCAL_TOOL not in sys.path:
    sys.path.insert(0, LOCAL_TOOL)

import print_watch as pw  # noqa: E402
import stats_server as ss  # noqa: E402

FAILS: list[str] = []


def check(name: str, cond: bool, detail: str = "") -> None:
    if cond:
        print(f"PASS {name}")
    else:
        print(f"FAIL {name}: {detail}")
        FAILS.append(name)


def diff_json(expected, actual, path="") -> str:
    if type(expected) is not type(actual):
        if isinstance(expected, (int, float)) and isinstance(actual, (int, float)) and not isinstance(expected, bool) and not isinstance(actual, bool):
            if abs(float(expected) - float(actual)) <= 1e-9:
                return ""
        return f"{path}: type {type(expected).__name__} != {type(actual).__name__} ({expected!r} vs {actual!r})"
    if isinstance(expected, dict):
        ek, ak = sorted(expected), sorted(actual)
        if ek != ak:
            return f"{path}: keys differ expected-only={set(ek) - set(ak)} actual-only={set(ak) - set(ek)}"
        for k in ek:
            d = diff_json(expected[k], actual[k], f"{path}.{k}")
            if d:
                return d
        return ""
    if isinstance(expected, list):
        if len(expected) != len(actual):
            return f"{path}: len {len(expected)} != {len(actual)}"
        for i, (e, a) in enumerate(zip(expected, actual)):
            d = diff_json(e, a, f"{path}[{i}]")
            if d:
                return d
        return ""
    if expected != actual:
        return f"{path}: {expected!r} != {actual!r}"
    return ""


def request_json(base_url: str, method: str, path: str, token: str | None = None, body: dict | None = None):
    data = None if body is None else json.dumps(body, ensure_ascii=False).encode("utf-8")
    req = urllib.request.Request(base_url + path, data=data, method=method)
    if token is not None:
        req.add_header("X-Launch-Token", token)
    if data is not None:
        req.add_header("Content-Type", "application/json")
    try:
        with urllib.request.urlopen(req, timeout=10) as resp:
            return resp.status, json.loads(resp.read().decode("utf-8"))
    except urllib.error.HTTPError as e:
        raw = e.read().decode("utf-8", "replace")
        try:
            return e.code, json.loads(raw)
        except Exception:
            return e.code, {"raw": raw}


def raw_http(base_url: str, method: str, path: str, headers: dict | None = None, body: bytes | None = None):
    hostport = base_url.replace("http://", "").split("/")[0]
    host, port = hostport.rsplit(":", 1)
    conn = http.client.HTTPConnection(host, int(port), timeout=10)
    try:
        conn.request(method, path, body=body, headers=headers or {})
        resp = conn.getresponse()
        return resp.status, dict(resp.getheaders()), resp.read()
    finally:
        conn.close()


def make_upstream():
    calls: list[dict] = []
    lock = threading.Lock()

    class Handler(BaseHTTPRequestHandler):
        def log_message(self, *args):
            pass

        def _record(self):
            length = int(self.headers.get("Content-Length") or 0)
            raw = self.rfile.read(length) if length else b""
            entry = {
                "method": self.command,
                "path": self.path,
                "printer_token": self.headers.get("X-Printer-Token", ""),
                "body": raw.decode("utf-8", "replace"),
            }
            with lock:
                calls.append(entry)
            return entry

        def do_GET(self):
            self._record()
            if self.path.startswith("/api/admin/file_preview/"):
                data = b"\x01\x02\x03TEST-PREVIEW"
                self.send_response(200)
                self.send_header("Content-Type", "image/jpeg")
                self.send_header("Content-Length", str(len(data)))
                self.send_header("X-Preview-Page", "2")
                self.send_header("X-Preview-Pages", "3")
                self.end_headers()
                self.wfile.write(data)
                return
            body = json.dumps({"success": True, "data": {"pricing": "TEST-CLOUD"}}, ensure_ascii=False).encode("utf-8")
            self.send_response(200)
            self.send_header("Content-Type", "application/json; charset=utf-8")
            self.send_header("Content-Length", str(len(body)))
            self.end_headers()
            self.wfile.write(body)

        def do_POST(self):
            entry = self._record()
            body = json.dumps({"success": True, "echo": entry["body"]}, ensure_ascii=False).encode("utf-8")
            self.send_response(200)
            self.send_header("Content-Type", "application/json; charset=utf-8")
            self.send_header("Content-Length", str(len(body)))
            self.end_headers()
            self.wfile.write(body)

    server = ThreadingHTTPServer(("127.0.0.1", 0), Handler)
    thread = threading.Thread(target=server.serve_forever, daemon=True)
    thread.start()
    return server, calls, lock


def build_items():
    epoch = 1790000000
    return [
        pw.ExternalPrint(job_id=1, printer="TEST-Printer", document="TEST-a.pdf", user="TEST-User", pages=4,
                         pages_source="auto", duplex="on", simplex_pages="1", color=1, copies=2, size_bytes=1000,
                         detected_at="2026-12-20T10:00:00", submitted=epoch + 1, printer_virtual=False, status="confirmed"),
        pw.ExternalPrint(job_id=2, printer="TEST-Printer", document="TEST-b.pdf", user="TEST-User", pages=3,
                         pages_source="auto", duplex="on", simplex_pages="", color=1, copies=1, size_bytes=900,
                         detected_at="2026-12-21T09:00:00", submitted=epoch + 2, printer_virtual=False, status="confirmed"),
        pw.ExternalPrint(job_id=3, printer="TEST-Printer", document="TEST-new.pdf", user="TEST-User", pages=5,
                         pages_source="auto", duplex="off", color=1, copies=1, size_bytes=800,
                         detected_at="2026-12-21T11:00:00", submitted=epoch + 3, printer_virtual=False, status="new"),
        pw.ExternalPrint(job_id=4, printer="TEST-Printer", document="TEST-unknown.pdf", user="TEST-User", pages=0,
                         pages_source="unknown", duplex="", color=1, copies=1, size_bytes=700,
                         detected_at="2026-12-21T12:00:00", submitted=epoch + 4, printer_virtual=False, status="confirmed"),
        pw.ExternalPrint(job_id=5, printer="TEST-PDF-Printer", document="TEST-virtual.pdf", user="TEST-User", pages=2,
                         pages_source="auto", duplex="off", color=1, copies=1, size_bytes=600,
                         detected_at="2026-12-21T13:00:00", submitted=epoch + 5, printer_virtual=True, status="confirmed"),
    ]


def main() -> int:
    tmp = tempfile.mkdtemp(prefix="hn-csharp-w4b-")
    csharp_proc = None
    upstream = None
    try:
        items = build_items()
        ledger = os.path.join(tmp, "external_prints.json")
        py_store = pw.ExternalPrintStore(os.path.join(tmp, "python_ledger.json"))
        for item in items:
            py_store.add(pw.ExternalPrint(**item.to_dict()))
        # 与 C# 读取同一份初始账本（独立路径，防止两端互相污染）
        c_store = pw.ExternalPrintStore(ledger)
        for item in items:
            c_store.add(pw.ExternalPrint(**item.to_dict()))
        with open(os.path.join(tmp, "print_config.json"), "w", encoding="utf-8") as f:
            json.dump({"simplex_price": 0.2, "duplex_price": 0.3}, f)

        upstream, upstream_calls, upstream_lock = make_upstream()
        upstream_url = f"http://127.0.0.1:{upstream.server_address[1]}"
        dotnet = shutil.which("dotnet") or "dotnet"
        dll = os.path.join(ROOT, "desktop_dotnet", "src", "Hn.Desktop", "bin", "Debug", "net10.0-windows", "Hn.Desktop.dll")
        if not os.path.isfile(dll):
            print("FAIL built Desktop dll missing; run dotnet build first: " + dll)
            return 1
        ready = os.path.join(tmp, "ready.txt")
        token = "TEST-LAUNCH-TOKEN-W4B"
        csharp_proc = subprocess.Popen(
            [dotnet, dll, "--settlement-server", "--data-dir", tmp, "--port", "0", "--token", token,
             "--owner", "TEST-Owner", "--cloud-url", upstream_url, "--cloud-token", "TEST-CLOUD-TOKEN",
             "--ready-file", ready],
            cwd=ROOT, stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True, encoding="utf-8", errors="replace",
        )
        deadline = time.time() + 30
        while time.time() < deadline and not os.path.exists(ready):
            if csharp_proc.poll() is not None:
                break
            time.sleep(0.05)
        if not os.path.exists(ready):
            out, err = csharp_proc.communicate(timeout=5)
            print(f"FAIL C# settlement server did not start rc={csharp_proc.returncode} out={out!r} err={err!r}")
            return 1
        info = {}
        with open(ready, encoding="utf-8") as f:
            for line in f:
                if "=" in line:
                    k, v = line.rstrip("\n").split("=", 1)
                    info[k] = v
        port = int(info["port"])
        token = info["token"]
        base = f"http://127.0.0.1:{port}"
        check("C# LocalHttpHost listens on 127.0.0.1", base.startswith("http://127.0.0.1:") and port > 0, base)

        # 1) 外部监视单只读 payload 与 Python oracle 逐键一致
        status, payload = request_json(base, "GET", "/api/local/external_prints", token)
        expected = ss.build_external_prints_payload(items, 0.2, 0.3, "TEST-Owner")
        d = diff_json(expected, payload)
        check("external_prints payload == Python build_external_prints_payload", status == 200 and not d, f"status={status} diff={d}")
        status_r, payload_r = request_json(base, "GET", "/api/local/external_prints?start_date=2026-12-21&end_date=2026-12-21", token)
        expected_r = ss.build_external_prints_payload(items, 0.2, 0.3, "TEST-Owner", "2026-12-21", "2026-12-21")
        d = diff_json(expected_r, payload_r)
        check("external_prints start/end filter == Python", status_r == 200 and not d, f"status={status_r} diff={d}")

        # 2) 人工订正状态（终态白名单）与 Python 口径一致
        order_id = "ext:1:2026-12-20T10:00:00"
        st, resp = request_json(base, "POST", "/api/local/external_prints/status", token,
                                {"order_id": order_id, "status": "failed", "by": "TEST-Member"})
        check("status bad value rejected before mutation", request_json(base, "POST", "/api/local/external_prints/status", token,
                                                                       {"order_id": order_id, "status": "printing"})[1].get("code") == "bad_status")
        ok_py, code_py, msg_py, info_py = ss.set_external_order_status(
            py_store, order_id, "failed", by="TEST-Member", at=resp.get("manual_status_at", ""))
        expected_resp = {"success": ok_py, "message": "状态已订正"}
        expected_resp.update(info_py)
        d = diff_json(expected_resp, resp)
        check("status correction response == Python (terminal whitelist)", st == 200 and ok_py and not d, f"status={st} diff={d} resp={resp}")
        st, payload = request_json(base, "GET", "/api/local/external_prints", token)
        expected = ss.build_external_prints_payload(py_store.load(), 0.2, 0.3, "TEST-Owner")
        d = diff_json(expected, payload)
        check("payload after status correction == Python", st == 200 and not d, f"diff={d}")

        # 3) 归属/类型订正
        st, resp = request_json(base, "POST", "/api/local/external_prints/meta", token,
                                {"order_id": order_id, "owner_name": "TEST-Member", "order_type": "self"})
        ok_py, code_py, msg_py, info_py = ss.set_external_order_meta(py_store, order_id, owner="TEST-Member", order_type="self")
        expected_resp = {"success": True, "message": "已更新"}
        expected_resp.update(info_py)
        d = diff_json(expected_resp, resp)
        check("meta correction response == Python (owner/type)", st == 200 and ok_py and not d, f"status={st} diff={d} resp={resp}")
        st, payload = request_json(base, "GET", "/api/local/external_prints", token)
        expected = ss.build_external_prints_payload(py_store.load(), 0.2, 0.3, "TEST-Owner")
        d = diff_json(expected, payload)
        check("payload after meta correction == Python", st == 200 and not d, f"diff={d}")
        check("bad meta type rejected", request_json(base, "POST", "/api/local/external_prints/meta", token,
                                                    {"order_id": order_id, "order_type": "free"})[1].get("code") == "bad_type")
        check("status on non-confirmed record rejected", request_json(base, "POST", "/api/local/external_prints/status", token,
                                                                     {"order_id": "ext:3:2026-12-21T11:00:00", "status": "failed"})[1].get("code") == "not_confirmed")

        # 4) 硬规矩 16：缩略图/预览端点绝不进 /api/proxy 白名单且不打上游
        with upstream_lock:
            calls_before = len(upstream_calls)
        for path in ("/api/proxy/admin/file_preview/TEST-FILE", "/api/proxy/local/file_preview/TEST-FILE",
                     "/api/proxy/local/file_thumb/TEST-FILE", "/api/proxy/local/order_thumb/HN20261221-0001",
                     "/api/proxy/file_preview/TEST-FILE", "/api/proxy/admin/file_thumb/TEST-FILE",
                     "/api/proxy/admin/not_in_whitelist"):
            st, _ = request_json(base, "GET", path, token)
            check(f"proxy rejects {path}", st in (400, 403), f"status={st}")
        st, _, _ = raw_http(base, "GET", "/api/proxy/admin/%2e%2e/statistics/revenue", {"X-Launch-Token": token})
        check("proxy rejects encoded traversal", st == 400, f"status={st}")
        with upstream_lock:
            check("rejected proxy paths never touch upstream", len(upstream_calls) == calls_before,
                  f"calls={upstream_calls[calls_before:]}")
        st, body = request_json(base, "GET", "/api/proxy/pricing?token=TEST-QUERY-SECRET&x=1", token)
        with upstream_lock:
            last = upstream_calls[-1] if len(upstream_calls) > calls_before else {}
        check("proxy GET whitelist forwards to cloud with header token and stripped query token",
              st == 200 and last.get("path") == "/api/pricing?x=1" and last.get("printer_token") == "TEST-CLOUD-TOKEN",
              f"status={st} last={last!r}")
        st, body = request_json(base, "POST", "/api/proxy/admin/order_status", token, {"id": 1, "status": "failed"})
        with upstream_lock:
            last = upstream_calls[-1]
        check("proxy POST forwards JSON body and token header",
              st == 200 and json.loads(last["body"]) == {"id": 1, "status": "failed"} and last["printer_token"] == "TEST-CLOUD-TOKEN",
              f"status={st} last={last!r}")
        st, headers, raw = raw_http(base, "GET", "/api/local/file_preview/TEST-FILE?page=2", {"X-Launch-Token": token})
        check("independent file_preview binary route works (not proxy)",
              st == 200 and raw[:1] == b"\x01" and b"TEST-PREVIEW" in raw and headers.get("X-Preview-Page") == "2",
              f"status={st} len={len(raw)} headers={headers!r}")

        # 5) 启动令牌门 / Host 白名单 / 真实静态注入
        st, _ = request_json(base, "GET", "/api/local/external_prints", None)
        check("API without X-Launch-Token is 403", st == 403, f"status={st}")
        st, _, _ = raw_http(base, "GET", "/api/health", {"X-Launch-Token": token, "Host": "evil.example"})
        check("bad Host rejected (DNS rebinding guard)", st == 400, f"status={st}")
        st, headers, body = raw_http(base, "GET", "/", {})
        check("HTML without token is 403", st == 403, f"status={st}")
        st, headers, body = raw_http(base, "GET", "/?token=" + token, {})
        text = body.decode("utf-8", "replace")
        check("settlement.html served & injected with launch token / finance mode / print model",
              st == 200 and f"var LAUNCH_TOKEN = '{token}'" in text and "__LAUNCH_TOKEN__" not in text
              and "__FINANCE_MODE__" not in text and "__PRINT_MODEL_JSON__" not in text
              and "var FINANCE_MODE = 'local'" in text,
              f"status={st} len={len(text)}")
        st, headers, body = raw_http(base, "GET", "/chart.umd.min.js", {})
        check("chart.umd.min.js public chart asset served", st == 200 and len(body) > 200000, f"status={st} len={len(body)}")

        print(f"SUMMARY: FAIL {len(FAILS)}")
        return 0 if not FAILS else 1
    finally:
        if csharp_proc is not None and csharp_proc.poll() is None:
            csharp_proc.terminate()
            try:
                csharp_proc.wait(timeout=5)
            except subprocess.TimeoutExpired:
                csharp_proc.kill()
        if upstream is not None:
            upstream.shutdown()
            upstream.server_close()
        shutil.rmtree(tmp, ignore_errors=True)


if __name__ == "__main__":
    sys.exit(main())
