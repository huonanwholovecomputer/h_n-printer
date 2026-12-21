# -*- coding: utf-8 -*-
"""Wave 5 对账脚本：启动真实临时 C# Hn.Backend（Kestrel + 临时 SQLite WAL），按 HTTP 契约回放关键链路。

不修改任何 other/tests/ 原 Python 契约脚本；不连接生产、不调用真实微信/COS/打印机。
覆盖：健康检查/公开配置/1MiB 请求体闸门/设备签发与轮换/publisher 上传-建单-幂等-列表/接单-拉单-签名下载/字体目录 ETag 304/管理端鉴权。
用法：python other/tests... 不对——本脚本位于 desktop_dotnet/tools/verify_backend_contract_replay.py，退出码 0=全绿。
"""
import json
import os
import re
import shutil
import subprocess
import sys
import tempfile
import time
import urllib.error
import urllib.parse
import urllib.request

REPO = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
DLL = os.path.join(REPO, "desktop_dotnet", "src", "Hn.Backend", "bin", "Debug", "net10.0", "Hn.Backend.dll")
if not os.path.isfile(DLL):
    DLL = os.path.join(REPO, "desktop_dotnet", "src", "Hn.Backend", "bin", "Release", "net10.0", "Hn.Backend.dll")
SDK_DOTNET = r"D:\dotnet-sdk\dotnet.exe"
DOTNET = SDK_DOTNET if os.path.isfile(SDK_DOTNET) else (shutil.which("dotnet") or "dotnet")
LEGACY = "TEST-REPLAY-LEGACY-TOKEN"
ok_all = True


def check(name, cond, detail=""):
    global ok_all
    if not cond:
        ok_all = False
    print(("[PASS] " if cond else "[FAIL] ") + name + (("  -- " + str(detail)[:300]) if detail and not cond else ""))


def http(method, url, body=None, headers=None, redirect=True):
    req = urllib.request.Request(url, data=body, method=method)
    for k, v in (headers or {}).items():
        req.add_header(k, v)
    opener = urllib.request.build_opener() if redirect else urllib.request.build_opener(NoRedirect)
    try:
        with opener.open(req, timeout=15) as resp:
            return resp.status, resp.read(), dict(resp.headers)
    except urllib.error.HTTPError as e:
        return e.code, e.read(), dict(e.headers)


class NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        return None


def jhttp(method, url, obj=None, headers=None):
    data = None
    h = dict(headers or {})
    if obj is not None:
        data = json.dumps(obj, ensure_ascii=False).encode("utf-8")
        h["Content-Type"] = "application/json"
    status, raw, rh = http(method, url, data, h)
    try:
        return status, json.loads(raw.decode("utf-8")), raw
    except ValueError:
        return status, {}, raw


def multipart(field, filename, content, extra=None):
    boundary = "----hnreplay" + os.urandom(6).hex()
    parts = []
    for k, v in (extra or {}).items():
        parts.append(("--%s\r\nContent-Disposition: form-data; name=\"%s\"\r\n\r\n%s\r\n" % (boundary, k, v)).encode("utf-8"))
    parts.append(("--%s\r\nContent-Disposition: form-data; name=\"%s\"; filename=\"%s\"\r\nContent-Type: application/octet-stream\r\n\r\n" % (boundary, field, filename)).encode("utf-8") + content + b"\r\n")
    parts.append(("--%s--\r\n" % boundary).encode("utf-8"))
    return b"".join(parts), "multipart/form-data; boundary=" + boundary


def main():
    tmp = tempfile.mkdtemp(prefix="hn-replay-")
    proc = None
    try:
        env = dict(os.environ)
        for k in ("HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY", "http_proxy", "https_proxy", "all_proxy"):
            env.pop(k, None)
        if os.path.isdir(r"D:\dotnet-sdk"):
            env["DOTNET_ROOT"] = r"D:\dotnet-sdk"
            env["PATH"] = r"D:\dotnet-sdk;" + env.get("PATH", "")
        env.update({
            "HN_BACKEND_DB_PATH": os.path.join(tmp, "replay.db"),
            "HN_BACKEND_LOCK_DIR": os.path.join(tmp, "locks"),
            "HN_BACKEND_PRICING_PATH": os.path.join(tmp, "pricing.json"),
            "HN_BACKEND_RETENTION_CONFIG_PATH": os.path.join(tmp, "retention_config.json"),
            "HN_BACKEND_AVATAR_DIR": os.path.join(tmp, "avatars"),
            "HN_BACKEND_UPLOAD_DIR": os.path.join(tmp, "uploads"),
            "HN_BACKEND_FONT_DIR": os.path.join(tmp, "fonts"),
            "HN_BACKEND_PUBLIC_BASE_URL": "https://cloud.example.test",
            "HN_BACKEND_TOKEN_SECRET": "TEST-REPLAY-SECRET-0123456789ABCDEF",
            "HN_BACKEND_SUPER_ADMIN_OPENID": "TEST-REPLAY-SUPER",
            "HN_BACKEND_ADMIN_OPENIDS": "TEST-REPLAY-ADMIN",
            "HN_BACKEND_LEGACY_PRINTER_TOKEN": LEGACY,
            "HN_BACKEND_WECHAT_APPID": "TEST-WX-APPID",
            "HN_BACKEND_WECHAT_SECRET": "TEST-WX-SECRET",
            "HN_BACKEND_DL_BASE_URL": "https://cloud.example.test",
            "HN_BACKEND_DL_GITHUB_URL": "https://github.example.test/TEST/releases",
            "HN_BACKEND_SCHEDULER_ENABLED": "0",
        })
        proc = subprocess.Popen([DOTNET, DLL, "--urls", "http://127.0.0.1:0"], cwd=tmp, env=env,
                                stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True, encoding="utf-8", errors="replace")
        base = None
        deadline = time.time() + 25
        lines = []
        while time.time() < deadline:
            line = proc.stdout.readline()
            if not line:
                if proc.poll() is not None:
                    break
                continue
            lines.append(line)
            m = re.search(r"Now listening on:\s+(http://127\.0\.0\.1:\d+)", line)
            if m:
                base = m.group(1)
                break
        if not base:
            print("[FAIL] 后端未在 25s 内启动：" + "".join(lines)[-1500:])
            return 1
        check("临时 C# Kestrel 启动", True)

        st, body, _ = jhttp("GET", base + "/healthz")
        check("GET /healthz", st == 200 and body.get("status") == "ok" and body.get("role") == "hn-backend", (st, body))
        st, body, raw = jhttp("GET", base + "/api/health")
        check("GET /api/health WAL/schema6/2GB/无密钥", st == 200 and body.get("db", {}).get("journal_mode", "").lower() == "wal"
              and body.get("db", {}).get("schema_version") == 6 and body.get("scheduler", {}).get("enabled") is False
              and body.get("memory", {}).get("budget_bytes") == 2 * 1024 ** 3
              and tmp.encode() not in raw and b"TEST-REPLAY-SECRET" not in raw and LEGACY.encode() not in raw, body)
        st, body, _ = jhttp("GET", base + "/api/ping")
        check("GET /api/ping", st == 200 and body.get("msg") == "pong", (st, body))
        st, body, _ = jhttp("GET", base + "/api/pricing")
        check("GET /api/pricing 公开", st == 200 and body.get("success") is True and "pricing" in body, (st, body))
        st, body, _ = jhttp("GET", base + "/api/retention_config")
        check("GET /api/retention_config 公开", st == 200 and body.get("success") is True, (st, body))

        # 1MiB JSON 闸门 + 401/403/413 信封
        big = b'{"pricing":{"x":"' + b"A" * (1024 * 1024 + 10) + b'"}}'
        st, raw, _ = http("POST", base + "/api/pricing", big, {"Content-Type": "application/json", "X-Printer-Token": LEGACY})
        check("1MiB JSON → 413 统一信封", st == 413 and json.loads(raw.decode()).get("success") is False, (st, raw[:120]))
        st, body, _ = jhttp("GET", base + "/api/admin/security")
        check("管理端无凭证 → 401", st == 401 and body.get("success") is False, (st, body))
        st, body, _ = jhttp("GET", base + "/api/publisher/time", None, {"X-Printer-Token": LEGACY, "X-Client-Id": "x"})
        check("publisher 拒 legacy token → 403 DEVICE_TOKEN_REQUIRED", st == 403 and body.get("code") == "DEVICE_TOKEN_REQUIRED", (st, body))

        # 设备 token 签发（独立 token）+ print-only 权限
        st, body, _ = jhttp("POST", base + "/api/printer/token/create", {"client_id": "dev-replay-pub", "scopes": ["print", "admin"]}, {"X-Printer-Token": LEGACY})
        check("签发 publisher 设备 token", st == 200 and body.get("success") is True and body.get("token"), (st, body))
        pub_token = body.get("token", "")
        st, body, _ = jhttp("POST", base + "/api/printer/token/create", {"client_id": "dev-replay-print", "scopes": ["print"]}, {"X-Printer-Token": LEGACY})
        check("签发 print-only 设备 token", st == 200 and body.get("token"), (st, body))
        print_token = body.get("token", "")
        pub_h = {"X-Printer-Token": pub_token, "X-Client-Id": "dev-replay-pub"}
        print_h = {"X-Printer-Token": print_token, "X-Client-Id": "dev-replay-print"}
        st, body, _ = jhttp("GET", base + "/api/printer/dl/code", headers=print_h)
        check("print-only 调 admin scope → 403", st == 403, (st, body))

        st, body, _ = jhttp("POST", base + "/api/printer/bind_owner", {"client_id": "dev-replay-pub", "owner_name": "回放门店"}, pub_h)
        check("绑定 owner", st == 200 and body.get("success") is True, (st, body))
        st, body, _ = jhttp("GET", base + "/api/printer_status")
        check("GET /api/printer_status 公开", st == 200 and body.get("success") is True, (st, body))

        # publisher 上传 → 建单 → 幂等 → 列表
        pdf = b"%PDF-1.4 TEST-REPLAY-CONTENT " + b"R" * 200
        mp_body, mp_ct = multipart("file", "TEST-replay.pdf", pdf)
        st, raw, _ = http("POST", base + "/api/publisher/upload", mp_body, {**pub_h, "Content-Type": mp_ct})
        up = json.loads(raw.decode()) if raw else {}
        check("POST /api/publisher/upload", st == 200 and up.get("success") is True, (st, up))
        file_id = up.get("file_id", "")
        req_obj = {"schedule_mode": "now", "client_request_id": "TEST-REPLAY-REQ-1",
                   "files": [{"file_id": file_id, "copies": 1, "duplex": "on", "page_count": 2, "page_count_verified": True}]}
        st, created, _ = jhttp("POST", base + "/api/publisher/orders", req_obj, pub_h)
        check("POST /api/publisher/orders 建单", st == 200 and created.get("success") is True and created.get("order_id") and created.get("total_price", 0) > 0, (st, created))
        st, again, _ = jhttp("POST", base + "/api/publisher/orders", req_obj, pub_h)
        check("publisher 建单幂等复用原单", st == 200 and again.get("reused") is True and again.get("order_id") == created.get("order_id"), (st, again))
        st, listed, _ = jhttp("GET", base + "/api/publisher/orders?client_request_id=TEST-REPLAY-REQ-1", headers=pub_h)
        check("GET /api/publisher/orders 过滤仅见自己的单", st == 200 and len(listed.get("orders", [])) == 1 and listed["orders"][0]["id"] == created.get("order_id"), (st, listed))
        st, tm, _ = jhttp("GET", base + "/api/publisher/time", headers=pub_h)
        check("GET /api/publisher/time 校时字段", st == 200 and tm.get("success") is True and isinstance(tm.get("server_ts"), int) and tm.get("tz") == "UTC+08:00", (st, tm))

        # 设备接单 → 拉单 → 签名下载（真实字节）
        st, body, _ = jhttp("POST", base + "/api/printer/claim", {"client_id": "dev-replay-print", "device_name": "回放打印机"}, print_h)
        check("POST /api/printer/claim", st == 200 and body.get("active") is True, (st, body))
        st, pulled, _ = jhttp("GET", base + "/api/pull_queued_orders?client_id=dev-replay-print&sched_proto=3", headers=print_h)
        orders = pulled.get("orders", [])
        check("GET /api/pull_queued_orders 拉到刚建的单", st == 200 and pulled.get("count") == 1 and orders and orders[0].get("order_id") == created.get("order_id"), (st, pulled))
        dl_url = orders[0].get("download_url", "") if orders else ""
        path_q = dl_url.replace("https://cloud.example.test", "")
        st, raw, rh = http("GET", base + path_q)
        check("签名下载 URL 取回原字节", st == 200 and raw == pdf, (st, len(raw)))
        st, body, _ = jhttp("GET", base + "/api/admin/statistics/revenue?start_date=2026-12-21&end_date=2026-12-21", headers=pub_h)
        check("统计接口 meta 回放 success 信封", st == 200 and "success" in body, (st, body))
        st, body, _ = jhttp("GET", base + "/api/printer/orders?limit=5", headers=pub_h)
        check("GET /api/printer/orders 只读视图", st == 200 and body.get("success") is True and body.get("total", 0) >= 1, (st, body))

        # 字体公开清单 / 目录 ETag 304
        st, body, _ = jhttp("GET", base + "/api/fonts/public")
        check("GET /api/fonts/public 公开", st == 200 and body.get("success") is True and "fonts" in body, (st, body))
        st, cat, _ = jhttp("GET", base + "/api/fonts/catalog", headers=print_h)
        etag = cat.get("etag")
        check("GET /api/fonts/catalog ETag", st == 200 and cat.get("success") is True and etag, (st, cat))
        st, raw, _ = http("GET", base + "/api/fonts/catalog", headers={**print_h, "If-None-Match": etag or ""})
        check("If-None-Match 命中 → 304 无 body", st == 304 and raw == b"", (st, raw[:40]))
        st, body, _ = jhttp("GET", base + "/api/fonts/admin/list", headers=pub_h)
        check("GET /api/fonts/admin/list（admin scope）", st == 200 and body.get("success") is True, (st, body))

        # 收尾：关闭进程
        return 0 if ok_all else 1
    finally:
        if proc is not None and proc.poll() is None:
            proc.terminate()
            try:
                proc.wait(timeout=5)
            except subprocess.TimeoutExpired:
                proc.kill()
        shutil.rmtree(tmp, ignore_errors=True)


if __name__ == "__main__":
    sys.exit(main())
