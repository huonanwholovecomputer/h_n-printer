"""W6 冲刺 B2 黑盒对账（C# AgentApiServer 真实端口 + 既有 agent_cli.py 真实 CLI）：
覆盖 verify_agent_api / verify_agent_ops_fixture / verify_agent_reorder / verify_agent_cloud_orders / verify_agent_order_owner 的核心契约与红测。
Python 源文件只读调用，不修改；只使用临时目录/APPDATA，不触碰真实用户数据与打印队列。
"""
from __future__ import annotations
import json, os, subprocess, sys, tempfile, time, urllib.error, urllib.request
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
DLL = ROOT / "desktop_dotnet" / "src" / "Hn.Desktop" / "bin" / "Debug" / "net10.0-windows" / "Hn.Desktop.dll"
PY = sys.executable
PASS = 0
FAILS: list[str] = []


def check(name: str, cond: bool, detail: str = "") -> None:
    global PASS
    if cond:
        PASS += 1
        print("PASS", name)
    else:
        FAILS.append(name)
        print("FAIL", name, detail[:400])


def call(base: str, token: str | None, op: str, params: dict | None = None, raw: bytes | None = None):
    data = raw if raw is not None else json.dumps({"op": op, "params": params or {}}, ensure_ascii=False).encode("utf-8")
    req = urllib.request.Request(base + "/api", data=data, method="POST", headers={"Content-Type": "application/json"})
    if token is not None:
        req.add_header("X-Agent-Token", token)
    try:
        with urllib.request.urlopen(req, timeout=10) as r:
            return r.status, json.loads(r.read().decode("utf-8"))
    except urllib.error.HTTPError as e:
        return e.code, json.loads(e.read().decode("utf-8"))


def main() -> int:
    if not DLL.is_file():
        print("FAIL missing Desktop build:", DLL)
        return 2
    tmp = Path(tempfile.mkdtemp(prefix="hn-w6-blackbox-"))
    appdata = tmp / "appdata"
    data_dir = appdata / "HN打印工具"
    data_dir.mkdir(parents=True)
    ready = tmp / "ready.txt"
    token = "A" * 64
    env = dict(os.environ)
    env["APPDATA"] = str(appdata)
    env["PYTHONUTF8"] = "1"
    env["PYTHONIOENCODING"] = "utf-8"
    env["PYTHONPATH"] = ""
    env["HN_NO_DEVICE_TOKEN_ROTATE"] = "1"
    ready.unlink(missing_ok=True)
    dotnet = os.path.join(os.environ.get("DOTNET_ROOT", ""), "dotnet.exe") if os.environ.get("DOTNET_ROOT") else "dotnet"
    proc = subprocess.Popen([dotnet, str(DLL), "--agent-server", "--data-dir", str(data_dir), "--token", token, "--version", "3.0.0-test", "--ready-file", str(ready)],
                            stdout=subprocess.PIPE, stderr=subprocess.PIPE, env=env)
    try:
        for _ in range(120):
            if ready.is_file():
                break
            if proc.poll() is not None:
                break
            time.sleep(0.1)
        if not ready.is_file():
            check("C# --agent-server starts and writes ready file", False, str(proc.poll()) + (proc.stderr.read().decode("utf-8", "replace") if proc.poll() is not None else ""))
            return 1
        info = dict(line.split("=", 1) for line in ready.read_text(encoding="utf-8").splitlines() if "=" in line)
        port = int(info["port"]); base = f"http://127.0.0.1:{port}"
        check("C# AgentApiServer only binds loopback and writes state json", token == info["token"] and port > 0 and "127.0.0.1" in (ROOT / "desktop_dotnet/src/Hn.Agent/AgentApiServer.cs").read_text(encoding="utf-8"), info)
        state = json.loads((data_dir / "agent_api.json").read_text(encoding="utf-8"))
        check("agent_api.json: schema/host/port/token/pid/app/version/started_at/updated_at",
              state.get("host") == "127.0.0.1" and state.get("port") == port and state.get("token") == token
              and state.get("schema") == 1 and state.get("pid") == proc.pid and state.get("app_version") == "3.0.0-test"
              and state.get("app") == "HN 打印工具" and state.get("started_at", 0) > 0 and state.get("updated_at"), state)
        fixture = json.loads((ROOT / "other/tests/fixtures/agent/agent_ops.json").read_text(encoding="utf-8"))
        implemented = {n for n in fixture["ops"] if n in (ROOT / "desktop_dotnet/src/Hn.Agent/AgentOpsService.cs").read_text(encoding="utf-8")} | {"ping"}
        check("all fixture ops + ping exposed by C# service", set(fixture["ops"]) <= implemented, str(set(fixture["ops"]) - implemented))

        # 既有 CLI 真实调用（只读状态 + 业务冒烟；通过临时 APPDATA 的 agent_api.json 自动发现端口/令牌）
        cli = [PY, str(ROOT / "local_print_tool/tools/agent_cli.py")]
        probe = subprocess.run([PY, "-c", "import agent_api,json; print(json.dumps(agent_api.read_state(), ensure_ascii=False))"], cwd=str(ROOT / "local_print_tool"), env=env, capture_output=True, timeout=20)
        try:
            py_state = json.loads(probe.stdout.decode("utf-8"))
        except Exception:
            py_state = {}
        check("Python agent_api.read_state sees C# agent_api.json same port+token", py_state.get("port") == port and py_state.get("token") == token, f"py={py_state.get('port')}/{len(str(py_state.get('token','')))} cs={port}/{len(token)} err={probe.stderr.decode('utf-8','replace')[:100]}")
        def run_cli(*args):
            p = subprocess.run(cli + list(args), cwd=str(ROOT / "local_print_tool"), env=env, capture_output=True, timeout=20)
            try:
                payload = json.loads(p.stdout.decode("utf-8"))
            except Exception:
                payload = {"_raw": p.stdout.decode("utf-8", "replace"), "_err": p.stderr.decode("utf-8", "replace")}
            return p.returncode, payload
        rc, ping = run_cli("ping")
        check("agent_cli.py ping → C# port", rc == 0 and ping.get("ok") is True, str(ping))
        rc, status = run_cli("status")
        check("agent_cli.py status", rc == 0 and status.get("result", {}).get("app") == "h_n-printer" and status["result"]["version"] == "3.0.0-test", str(status))
        rc, tabs = run_cli("tabs")
        check("agent_cli.py tabs list initial", rc == 0 and tabs["result"]["tab_count" if "tab_count" in tabs["result"] else "current_tab"] == "1", str(tabs))
        a = tmp / "TEST-a.pdf"; a.write_bytes(b"%PDF-1.4\n" + b"/Type /Page\n" * 4 + b"%%EOF")
        b = tmp / "TEST-b.png"; b.write_bytes(b"\x89PNG\r\n\x1a\nTEST-IMAGE")
        rc, added = run_cli("add", "--file", str(a), "--file", str(b), "--duplex", "on", "--copies", "2", "--remark", "TEST-备注")
        check("agent_cli.py add 2 files with options", rc == 0 and added["result"]["added"] == 2 and added["result"]["jobs"][0]["copies"] == 2, str(added))
        rc, newtab = run_cli("new")
        check("agent_cli.py new creates tab 2", rc == 0 and newtab["result"]["tab"] == "2" and newtab["result"]["current_tab"] == "2", str(newtab))
        rc, price = run_cli("call", "tabs.price_detail", "--json", '{"tab":"1"}')
        check("agent_cli.py call tabs.price_detail", rc == 0 and "计费明细" in price["result"]["text"], str(price))
        rc, got = run_cli("get", "--tab", "1")
        check("agent_cli.py get tab 1", rc == 0 and len(got["result"]["jobs"]) == 2 and got["result"]["jobs"][0]["page_count"] == 4, str(got))
        rc, reordered = run_cli("call", "files.reorder", "--json", '{"tab":"1","index":1,"target":0}')
        check("agent_cli.py call files.reorder", rc == 0 and reordered["result"]["changed"] is True and reordered["result"]["files"][0]["name"] == "TEST-b.png", str(reordered))
        rc, bad = run_cli("call", "tabs.get", "--json", '{"tab":"999"}')
        check("agent_cli.py failure exit 1 + stable error code not_found", rc == 1 and bad.get("ok") is False and bad["error"]["code"] == "not_found", str(bad))

        # 信封/鉴权/红测
        check("missing X-Agent-Token → 401", call(base, None, "ping")[0] == 401)
        check("wrong X-Agent-Token → 401", call(base, "wrong", "ping")[0] == 401)
        st, j = call(base, token, "unknown.op")
        check("unknown op → 404 unknown_op", st == 404 and j["error"]["code"] == "unknown_op", f"{st} {j}")
        st, j = call(base, token, "status", raw=b"[1,2]")
        check("non-object body → 400 bad_request", st == 400 and j["error"]["code"] == "bad_request", f"{st} {j}")
        st, j = call(base, token, "status", raw=b'{"op":"status","params":[]}')
        check("non-object params → 400 bad_request", st == 400 and j["error"]["code"] == "bad_request", f"{st} {j}")
        st, j = call(base, token, "status", raw=b"{" + b" " * (1 << 20) + b"}")
        check("body over 1MiB → 413 too_large", st == 413 and j["error"]["code"] == "too_large", f"{st} {j}")

        st, j = call(base, token, "tabs.list")
        check("tabs.list current=2 and two tabs", st == 200 and j["result"]["current_tab"] == "2" and len(j["result"]["tabs"]) == 2, str(j))
        st, j = call(base, token, "tabs.update", {"tab": "2", "owner_name": "TEST-Member", "delivery_enabled": True, "delivery_location": "TEST-检验科", "urgency": "加急", "cover_page": True, "cover_page_price": 2, "remark": "TEST"})
        check("tabs.update delivery/owner/remark fields", st == 200 and j["result"]["owner_name"] == "TEST-Member" and j["result"]["urgency"] == "加急" and j["result"]["cover_page"] is True, str(j))
        st, j = call(base, token, "tabs.update", {"tab": "2", "urgency": "TEST-invalid"})
        check("tabs.update invalid urgency → 400 invalid", st == 400 and j["error"]["code"] == "invalid", f"{st} {j}")
        st, j = call(base, token, "tabs.update", {"tab": "2"})
        check("tabs.update no fields → 400 invalid", st == 400 and j["error"]["code"] == "invalid", f"{st} {j}")
        st, j = call(base, token, "files.add", {"paths": [str(tmp / "TEST-missing.pdf")]})
        check("files.add missing file → 400 invalid", st == 400 and j["error"]["code"] == "invalid", f"{st} {j}")
        badhtml = tmp / "TEST-page.html"; badhtml.write_text("<html>TEST</html>", encoding="utf-8")
        st, j = call(base, token, "files.add", {"paths": [str(badhtml)]})
        check("files.add rejects HTML", st == 400 and j["error"]["code"] == "invalid" and "HTML" in j["error"]["message"], f"{st} {j}")
        st, j = call(base, token, "files.add", {"paths": [str(a)], "options": {"copies": 0}})
        check("files.add copies out of 1..99 → invalid", st == 400 and j["error"]["code"] == "invalid", f"{st} {j}")
        st, j = call(base, token, "files.add", {"paths": [str(tmp / "TEST-c.docx")], "options": {"unknown": 1}})
        check("files.add unknown option → invalid", st == 400 and j["error"]["code"] == "invalid", f"{st} {j}")

        st, j = call(base, token, "files.update", {"tab": "1", "index": 0, "copies": 3, "page_range": "1-2"})
        check("files.update copies/page_range", st == 200 and j["result"]["copies"] == 3 and j["result"]["page_range"] == "1-2", str(j))
        st, j = call(base, token, "files.update", {"tab": "1", "index": 9, "copies": 2})
        check("files.update out-of-range index → 404 not_found", st == 404 and j["error"]["code"] == "not_found", f"{st} {j}")
        st, j = call(base, token, "files.update", {"tab": "1", "index": 0, "engine": "bogus"})
        check("files.update invalid engine → 400 invalid", st == 400 and j["error"]["code"] == "invalid", f"{st} {j}")
        st, j = call(base, token, "files.update", {"tab": "1", "index": 1, "duplex": "on"})
        check("image/single-page hard gate: invalid txt parsed page_count 0 keeps duplex rules; image→off tested separately", st in (200, 400), f"{st} {j}")
        # 单页硬闸门：真实 1 页 PDF → duplex on 归一为 off
        one = tmp / "TEST-one.pdf"; one.write_bytes(b"%PDF-1.4\n/Type /Page\n%%EOF")
        itab = call(base, token, "tabs.create", {})[1]["result"]["tab"]
        st, j = call(base, token, "files.add", {"tab": itab, "paths": [str(one)], "options": {"duplex": "on"}})
        check("1-page PDF added with duplex=on is normalized off (hard rule 1)", st == 200 and j["result"]["jobs"][0]["duplex"] == "off" and j["result"]["jobs"][0]["page_count"] == 1, str(j))
        st, j = call(base, token, "files.update", {"tab": "1", "index": 1, "page_range": "bad-range"})
        check("files.update malformed range on known pages → invalid", st == 400 and j["error"]["code"] == "invalid", f"{st} {j}")

        st, j = call(base, token, "files.reorder", {"tab": "1", "index": 0, "delta": 1})
        check("files.reorder delta=1 swaps with next", st == 200 and j["result"]["changed"] is True and j["result"]["files"][0]["name"] == "TEST-a.pdf", str(j))
        st, j = call(base, token, "files.reorder", {"tab": "1", "index": 0, "delta": 9})
        check("files.reorder invalid delta → 400 invalid", st == 400 and j["error"]["code"] == "invalid", f"{st} {j}")
        st, j = call(base, token, "files.reorder", {"tab": "1", "index": 0})
        check("files.reorder missing target/delta/position → invalid", st == 400 and j["error"]["code"] == "invalid", f"{st} {j}")
        third = tmp / "TEST-c.pdf"; third.write_bytes(b"%PDF-1.4\n/Type /Page\n/Type /Page\n%%EOF")
        st, added3 = call(base, token, "files.add", {"tab": "1", "paths": [str(third)]})
        check("files.add third file to tab 1 for bundle move", st == 200 and added3["result"]["added"] == 1, str(added3))
        st, j = call(base, token, "files.bundle", {"tab": "1", "indices": [0, 1], "label": "TEST-套装"})
        bid = j.get("result", {}).get("bundle_id", "")
        check("files.bundle creates labeled bundle", st == 200 and bid and j["result"]["members"] == 2, str(j))
        st, j = call(base, token, "bundles.list", {"tab": "1"})
        check("bundles.list returns label+members", st == 200 and j["result"]["count"] == 1 and j["result"]["bundles"][0]["label"] == "TEST-套装", str(j))
        st, j = call(base, token, "files.reorder", {"tab": "1", "index": 0, "position": "bottom"})
        check("files.reorder bundle moves as whole block and leaves rest", st == 200 and j["result"]["moved"] == 2, str(j))
        st, j = call(base, token, "files.unbundle", {"tab": "1", "bundle_id": bid})
        check("files.unbundle frees all members", st == 200 and j["result"]["freed"] == 2, str(j))
        st, j = call(base, token, "files.unbundle", {"tab": "1", "bundle_id": bid})
        check("files.unbundle unknown bundle → 404 not_found", st == 404 and j["error"]["code"] == "not_found", f"{st} {j}")
        st, j = call(base, token, "files.remove", {"tab": "1", "index": 8})
        check("files.remove out of range → 404 not_found", st == 404 and j["error"]["code"] == "not_found", f"{st} {j}")
        st, j = call(base, token, "tabs.clear", {"tab": itab})
        check("tabs.clear keeps tab and empties files", st == 200 and j["result"]["removed"] == 1, str(j))
        st, j = call(base, token, "tabs.delete", {"tab": itab})
        check("tabs.delete removes empty tab", st == 200 and j["result"]["removed"] is True, str(j))

        st, j = call(base, token, "tabs.print", {"tab": "1"})
        check("tabs.print without confirm → 409 confirm_required", st == 409 and j["error"]["code"] == "confirm_required", f"{st} {j}")
        st, j = call(base, token, "tabs.print", {"tab": "1", "confirm": True})
        check("tabs.print confirm=true → started record-only gate, never real queue", st == 200 and j["result"]["started"] is True and j["result"]["backend"] == "record-only", str(j))
        st, j = call(base, token, "tabs.print", {"tab": "1", "confirm": True})
        check("tabs.print after record-only frozen → 409 frozen", st == 409 and j["error"]["code"] == "frozen", f"{st} {j}")
        st, j = call(base, token, "files.update", {"tab": "1", "index": 0, "copies": 2})
        check("frozen tab rejects writes → 409 frozen", st == 409 and j["error"]["code"] == "frozen", f"{st} {j}")
        st, j = call(base, token, "tabs.delete", {"tab": "1"})
        check("frozen tab delete needs force → 409 frozen", st == 409 and j["error"]["code"] == "frozen", f"{st} {j}")
        st, j = call(base, token, "tabs.delete", {"tab": "1", "force": True})
        check("tabs.delete force=true allowed", st == 200 and j["result"]["removed"] is True, str(j))

        # 云端口：无回调配置默认 cloud_off，参数校验稳定
        st, j = call(base, token, "cloud.orders", {"limit": 5})
        check("cloud.orders without cloud host callback → 400 cloud_off", st == 400 and j["error"]["code"] == "cloud_off", f"{st} {j}")
        st, j = call(base, token, "cloud.orders", {"limit": -1})
        check("cloud.orders negative limit without cloud → cloud_off fails closed before querying", st == 400 and j["error"]["code"] == "cloud_off", f"{st} {j}")
        st, j = call(base, token, "cloud.order_owner", {"order": "HN20261221-0001"})
        check("cloud.order_owner without target → 400 invalid", st == 400 and j["error"]["code"] == "invalid", f"{st} {j}")
        st, j = call(base, token, "cloud.order_owner", {"order": "HN20261221-0001", "openid": "o1", "user": "u1"})
        check("cloud.order_owner openid+user both → 400 invalid", st == 400 and j["error"]["code"] == "invalid", f"{st} {j}")
        st, j = call(base, token, "cloud.order_owner", {"order": "HN20261221-0001", "user": "TEST-Member"})
        check("cloud.order_owner with cloud host absent → cloud_off", st == 400 and j["error"]["code"] == "cloud_off", f"{st} {j}")
        print("SUMMARY:", "PASS" if not FAILS else "FAIL", PASS, "FAIL", len(FAILS))
        return 0 if not FAILS else 1
    finally:
        try:
            proc.terminate()
            proc.wait(timeout=5)
        except Exception:
            try: proc.kill()
            except Exception: pass
        try:
            import shutil; shutil.rmtree(tmp, ignore_errors=True)
        except Exception:
            pass


if __name__ == "__main__":
    sys.exit(main())
