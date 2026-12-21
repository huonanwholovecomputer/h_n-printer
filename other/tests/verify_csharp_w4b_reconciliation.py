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
import hashlib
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


def sha256_file(path: str) -> str:
    h = hashlib.sha256()
    with open(path, "rb") as f:
        for chunk in iter(lambda: f.read(65536), b""):
            h.update(chunk)
    return h.hexdigest()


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


def request_json(base_url: str, method: str, path: str, token: str | None = None, body: dict | None = None,
                 finance: str | None = None):
    data = None if body is None else json.dumps(body, ensure_ascii=False).encode("utf-8")
    req = urllib.request.Request(base_url + path, data=data, method=method)
    if token is not None:
        req.add_header("X-Launch-Token", token)
    if finance is not None:
        req.add_header("X-Finance-Session", finance)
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
        static_dir = info.get("static", "")
        check("published static resources copied into Desktop output (outside repo finance)",
              os.path.normcase(static_dir).startswith(os.path.normcase(os.path.join(ROOT, "desktop_dotnet", "src", "Hn.Desktop", "bin"))),
              f"static={static_dir}")
        for asset in ("settlement.html", "chart.umd.min.js"):
            a = os.path.join(static_dir, asset)
            b = os.path.join(ROOT, "desktop_dotnet", "src", "Hn.Desktop", "Static", "finance", asset) if asset == "settlement.html" else os.path.join(LOCAL_TOOL, "finance", asset)
            check(f"copy static asset identical to source: {asset}",
                  os.path.isfile(a) and os.path.isfile(b) and sha256_file(a) == sha256_file(b), f"a={a}")

        # 财务安全：status 首载 needs_setup；弱口令拒绝；独立模块 setup/unlock 会话；密码不落审计
        st, status0 = request_json(base, "GET", "/api/local/finance_auth/status", token)
        check("finance status initial: 8 modules need setup",
              st == 200 and status0.get("success") is True and sorted(status0.get("needs_setup", [])) == sorted(ss.FINANCE_MODULES),
              f"status={status0}")
        st, status_post = request_json(base, "POST", "/api/local/finance_auth/status", token, {})
        check("finance status also answers POST (same status contract)",
              st == 200 and status_post.get("success") is True and sorted(status_post.get("needs_setup", [])) == sorted(ss.FINANCE_MODULES), f"{st} {status_post}")
        st, hdr, _ = raw_http(base, "OPTIONS", "/api/local/data", {"Origin": base})
        check("OPTIONS preflight returns 204 + CORS methods/headers for own origin",
              st == 204 and "X-Finance-Session" in hdr.get("Access-Control-Allow-Headers", "")
              and "POST" in hdr.get("Access-Control-Allow-Methods", ""), f"{st} {hdr}")
        st, weak = request_json(base, "POST", "/api/local/finance_auth/setup", token,
                                {"module": "orderstatus", "new_password": "123456"})
        check("finance setup rejects weak/default password", st == 400 and weak.get("code") == "weak_password", f"{st} {weak}")
        sessions = {}
        for mod in ("orderstatus", "settings"):
            st, setup = request_json(base, "POST", "/api/local/finance_auth/setup", token,
                                     {"module": mod, "new_password": "TEST-Pass-123"})
            check(f"finance setup {mod} emits pbkdf2 hash", st == 200 and setup.get("stored", {}).get(mod, "").startswith("pbkdf2_sha256$210000$"), f"{st} {setup}")
            st, wrong = request_json(base, "POST", "/api/local/finance_auth/unlock", token,
                                     {"module": mod, "password": "TEST-Wrong-999"})
            check(f"finance unlock {mod} rejects wrong password", st == 403 and wrong.get("code") == "wrong_password", f"{st} {wrong}")
            st, unlocked = request_json(base, "POST", "/api/local/finance_auth/unlock", token,
                                        {"module": mod, "password": "TEST-Pass-123"})
            check(f"finance unlock {mod} returns session", st == 200 and unlocked.get("success") is True and unlocked.get("expires_in") == 1800, f"{st} {unlocked}")
            sessions[mod] = unlocked.get("session", "")
        order_session = sessions["orderstatus"]
        settings_session = sessions["settings"]
        st, session_status = request_json(base, "GET", "/api/local/finance_auth/status", token, finance=order_session)
        check("finance status with session shows active orderstatus only",
              st == 200 and session_status.get("session", {}).get("active") is True
              and session_status.get("session", {}).get("modules") == ["orderstatus"]
              and session_status.get("integrity") == "ok", f"{st} {session_status}")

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
        st, resp = request_json(base, "POST", "/api/local/external_prints/status", token, finance=order_session, body=
                                {"order_id": order_id, "status": "failed", "by": "TEST-Member"})
        check("status bad value rejected before mutation", request_json(base, "POST", "/api/local/external_prints/status", token,
                                                                       {"order_id": order_id, "status": "printing"}, finance=order_session)[1].get("code") == "bad_status")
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
        st, resp = request_json(base, "POST", "/api/local/external_prints/meta", token, finance=order_session, body=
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
                                                    {"order_id": order_id, "order_type": "free"}, finance=order_session)[1].get("code") == "bad_type")
        check("status on non-confirmed record rejected", request_json(base, "POST", "/api/local/external_prints/status", token,
                                                                     {"order_id": "ext:3:2026-12-21T11:00:00", "status": "failed"}, finance=order_session)[1].get("code") == "not_confirmed")
        st, denied = request_json(base, "POST", "/api/local/external_prints/status", token,
                                  {"order_id": order_id, "status": "failed"})
        check("external status write without finance session is 403 finance_session_required",
              st == 403 and denied.get("code") == "finance_session_required", f"{st} {denied}")

        # 2b) 本地 data 写入/保存凭据 + 篡改 HMAC → 只读锁 423 → 显式 ack 恢复 → 删除
        st, data0 = request_json(base, "GET", "/api/local/data", token)
        check("local data initial exists & integrity ok", st == 200 and data0.get("exists") is True and data0.get("integrity") == "ok", f"{st} {data0}")
        check("local data GET strips _finance_credentials", "_finance_credentials" not in data0.get("data", {}), str(data0))
        st, no_sess = request_json(base, "POST", "/api/local/data", token, {"data": {"orders": []}})
        check("local data POST without finance session 403", st == 403 and no_sess.get("code") == "finance_session_required", f"{st} {no_sess}")
        st, saved = request_json(base, "POST", "/api/local/data", token, {"data": {"orders": [{"id": "TEST-1"}], "unknown_extra": {"keep": "TEST-KEEP"}}}, finance=settings_session)
        check("local data POST saves & preserves unknown fields", st == 200 and saved.get("success") is True, f"{st} {saved}")
        data_path = os.path.join(tmp, "print_data.json")
        stored = json.load(open(data_path, encoding="utf-8"))
        check("local data preserves server credentials on overwrite",
              stored.get("_finance_credentials", {}).get("orderstatus", "").startswith("pbkdf2_sha256$210000$")
              and stored.get("_finance_credentials", {}).get("settings", "").startswith("pbkdf2_sha256$210000$")
              and stored.get("unknown_extra", {}).get("keep") == "TEST-KEEP", str(stored)[:300])
        st, data1 = request_json(base, "GET", "/api/local/data", token)
        check("local data GET returns saved data without credentials",
              st == 200 and data1.get("data", {}).get("unknown_extra", {}).get("keep") == "TEST-KEEP"
              and "_finance_credentials" not in data1.get("data", {}), f"{data1}")
        stored["external_tamper"] = "TEST-TAMPER"
        with open(data_path, "w", encoding="utf-8") as f:
            json.dump(stored, f, ensure_ascii=False)
        tampered_raw = open(data_path, "rb").read()
        st, data2 = request_json(base, "GET", "/api/local/data", token)
        check("HMAC tamper detected → read_only + mismatch + 16-char current_mac",
              st == 200 and data2.get("read_only") is True and data2.get("integrity") == "mismatch"
              and len(data2.get("current_mac", "")) == 16, f"{st} {data2}")
        st, refused = request_json(base, "POST", "/api/local/data", token, {"data": {"orders": []}}, finance=settings_session)
        check("tampered data write refused 423 integrity_readonly and file untouched",
              st == 423 and refused.get("code") == "integrity_readonly" and refused.get("read_only") is True
              and open(data_path, "rb").read() == tampered_raw, f"{st} {refused}")
        st, ack_bad = request_json(base, "POST", "/api/local/finance_integrity/ack", token, {"confirm": False}, finance=settings_session)
        check("integrity ack requires explicit confirm=true", st == 400 and ack_bad.get("code") == "confirm_required", f"{st} {ack_bad}")
        st, ack = request_json(base, "POST", "/api/local/finance_integrity/ack", token, {"confirm": True}, finance=settings_session)
        check("integrity ack confirm=true reseals current content", st == 200 and ack.get("integrity") == "resealed", f"{st} {ack}")
        st, data3 = request_json(base, "GET", "/api/local/data", token)
        check("after ack data readable & writable again", st == 200 and data3.get("read_only") is False, f"{st} {data3}")

        # 2c) bindings 读写（需要会话）与本地设备信息
        st, bindings0 = request_json(base, "GET", "/api/local/bindings", token)
        check("bindings initial empty object", st == 200 and bindings0.get("bindings") == {}, f"{st} {bindings0}")
        st, denied_b = request_json(base, "POST", "/api/local/bindings", token, {"openid_TEST": "TEST-Member"})
        check("bindings write without session 403", st == 403, f"{st} {denied_b}")
        st, saved_b = request_json(base, "POST", "/api/local/bindings", token, {"openid_TEST": "TEST-Member"}, finance=settings_session)
        check("bindings write with session 200", st == 200 and saved_b.get("success") is True, f"{st} {saved_b}")
        st, bindings1 = request_json(base, "GET", "/api/local/bindings", token)
        check("bindings read back saved value", st == 200 and bindings1.get("bindings", {}).get("openid_TEST") == "TEST-Member", f"{st} {bindings1}")
        st, device = request_json(base, "GET", "/api/local/device", token)
        check("local device route returns success/device dict", st == 200 and device.get("success") is True and "device" in device, f"{st} {device}")

        # 2d) 离线订单 SQLite 投影：与 Python stats_server._file_sheets 同口径
        import sqlite3
        db_path = os.path.join(tmp, "printer-local.db")
        con = sqlite3.connect(db_path)
        con.execute("""CREATE TABLE offline_orders (id INTEGER PRIMARY KEY AUTOINCREMENT, order_number TEXT NOT NULL,
            files_json TEXT NOT NULL, total_price REAL DEFAULT 0, created_at TEXT NOT NULL, synced INTEGER DEFAULT 0,
            owner_name TEXT DEFAULT '', is_admin_print INTEGER DEFAULT 1, status TEXT DEFAULT 'pending')""")
        files_a = [{"seq": "f1", "file_name": "TEST-a.pdf", "copies": 2, "page_count": 6, "cost": 1.2,
                    "duplex": "on", "page_range": "1-4,6", "simplex_pages": "1",
                    "coverage_pages": 2, "coverage_avg": 0.3, "coverage_equiv": 1.1, "coverage_estimated_pages": 4}]
        files_b = [{"seq": "f2", "file_name": "TEST-b.pdf", "copies": 1, "page_count": 3, "cost": 0.6,
                    "duplex": "off", "page_range": "1-2", "is_free": True}]
        con.execute("INSERT INTO offline_orders(order_number,files_json,total_price,created_at,synced,owner_name,is_admin_print,status) VALUES (?,?,?,?,?,?,?,?)",
                    ("HN20261221-0001", json.dumps(files_a), 1.2, "2026-12-21 09:00:00", 1, "TEST-Owner", 0, "synced"))
        con.execute("INSERT INTO offline_orders(order_number,files_json,total_price,created_at,synced,owner_name,is_admin_print,status) VALUES (?,?,?,?,?,?,?,?)",
                    ("HN20261221-0002", json.dumps(files_b), 0.6, "2026-12-21 10:00:00", 0, "TEST-Owner", 1, "pending"))
        con.commit()
        con.close()
        st, orders_payload = request_json(base, "GET", "/api/local/orders?owner=TEST-Owner&start_date=2026-12-21&end_date=2026-12-21", token)
        orders = orders_payload.get("data", {}).get("orders", [])
        check("local orders route returns 2 projected orders", st == 200 and orders_payload.get("success") is True and len(orders) == 2, f"{st} {orders_payload}")
        a = next((o for o in orders if o.get("order_number") == "HN20261221-0001"), {})
        b = next((o for o in orders if o.get("order_number") == "HN20261221-0002"), {})
        eff_a, sheets_a = ss._file_sheets(6, "on", "1-4,6", "1")
        check("local order synced → sent; per-file effective pages/sheets == Python _file_sheets",
              a.get("status") == "sent" and a.get("files", [{}])[0].get("effective_pages") == eff_a
              and a.get("files", [{}])[0].get("sheets") == sheets_a
              and a.get("total_page_count") == eff_a * 2 and a.get("total_sheet_count") == sheets_a * 2
              and a.get("files", [{}])[0].get("total_pages") == eff_a * 2
              and a.get("files", [{}])[0].get("total_sheets") == sheets_a * 2,
              f"python=({eff_a},{sheets_a}) csharp={a}")
        check("local order pending → unsynced (not counted as sent), file carry is_free",
              b.get("status") == "unsynced" and b.get("unsynced") is True and b.get("sync_status") == "pending"
              and b.get("files", [{}])[0].get("is_free") is True and b.get("total_page_count") == 2,
              f"csharp={b}")
        check("local order coverage fields preserved", a.get("coverage_pages") == 2 and abs(a.get("coverage_avg", 0) - 0.3) < 1e-9
              and a.get("coverage_source") == "gdi", str(a))

        # 2e) 本地订单缩略图（order_id + file_name；SHA1 20 前缀；不进 /api/proxy）
        import order_thumbs
        thumb_name = "TEST-a.pdf"
        thumb_key = order_thumbs.name_key(thumb_name)
        order_dir = os.path.join(tmp, "order_thumbs", "HN20261221-0001")
        os.makedirs(order_dir, exist_ok=True)
        thumb_bytes = b"RIFF-TEST-WEBP-PAGE-1"
        with open(os.path.join(order_dir, thumb_key + ".webp"), "wb") as f:
            f.write(thumb_bytes)
        with open(os.path.join(order_dir, thumb_key + "_p2.webp"), "wb") as f:
            f.write(b"RIFF-TEST-WEBP-PAGE-2")
        st, headers, body = raw_http(base, "GET", "/api/local/order_thumb/HN20261221-0001?name=TEST-a.pdf&page=1", {"X-Launch-Token": token})
        check("local order_thumb returns webp bytes + page headers with Python SHA1 key",
              st == 200 and body == thumb_bytes and headers.get("X-Preview-Page") == "1"
              and headers.get("X-Preview-Pages") == "2" and headers.get("Content-Type") == "image/webp", f"{st} {headers}")
        st, _, body2 = raw_http(base, "GET", "/api/local/order_thumb/HN20261221-0001?name=TEST-a.pdf&page=2", {"X-Launch-Token": token})
        check("local order_thumb page=2 served", st == 200 and body2 == b"RIFF-TEST-WEBP-PAGE-2", f"{st}")
        st, wrong_page = request_json(base, "GET", "/api/local/order_thumb/HN20261221-0001?name=TEST-a.pdf&page=3", token)
        check("local order_thumb missing page 404 with page count message", st == 404 and "共 2 页" in wrong_page.get("message", ""), f"{st} {wrong_page}")
        st, wrong_name = request_json(base, "GET", "/api/local/order_thumb/HN20261221-0001?name=TEST-other.pdf&page=1", token)
        check("local order_thumb wrong file_name key 404", st == 404, f"{st}")
        check("order_thumb never allowed through /api/proxy", ss.normalize_proxy_target("/api/proxy/local/order_thumb/HN20261221-0001")[1] == "not_allowed")

        # 2f) 云端改价镜像（pricing_cache.json + pricing_touch.json + 审计）
        st, pricing_resp = request_json(base, "POST", "/api/proxy/pricing", token,
                                        {"pricing": {"bw": 0.1, "color": 0.5}}, finance=settings_session)
        cache_path = os.path.join(tmp, "pricing_cache.json")
        touch_path = os.path.join(tmp, "pricing_touch.json")
        check("proxy POST /api/pricing succeeds with settings session", st == 200 and pricing_resp.get("success") is True, f"{st} {pricing_resp}")
        check("cloud pricing mirrored to pricing_cache.json + pricing_touch.json",
              os.path.isfile(cache_path) and os.path.isfile(touch_path)
              and json.load(open(cache_path, encoding="utf-8")).get("source") == "cloud"
              and json.load(open(cache_path, encoding="utf-8")).get("pricing", {}).get("bw") == 0.1
              and open(touch_path, encoding="utf-8").read().strip().isdigit(), "mirror missing")
        audit_path = os.path.join(tmp, "logs", "finance_audit.log")
        audit_text = open(audit_path, encoding="utf-8").read() if os.path.isfile(audit_path) else ""
        audit_events = [json.loads(line).get("event") for line in audit_text.splitlines() if line.strip()]
        check("finance audit records setup/unlock/write/tamper/ack/pricing, no password or hash",
              all(e in audit_events for e in ("password_setup", "unlock_ok", "local_data_write", "integrity_mismatch", "integrity_rebaselined", "pricing_write"))
              and "TEST-Pass-123" not in audit_text and "pbkdf2_sha256$" not in audit_text, f"events={audit_events}")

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
        st, denied_post = request_json(base, "POST", "/api/proxy/admin/order_status", token, {"id": 1, "status": "failed"})
        check("proxy POST without finance session rejected before upstream", st == 403, f"{st} {denied_post}")
        st, body = request_json(base, "POST", "/api/proxy/admin/order_status", token, {"id": 1, "status": "failed"}, finance=order_session)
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
