#!/usr/bin/env python3
"""站点事件通道降级验收（T5）：station_api 导入失败 ⇒ 后端仍能起服、只打 WARN。

跑法（仓库根目录，PowerShell）：
    $env:PYTHONPATH=''; $env:PYTHONIOENCODING='utf-8'
    & 'C:\\Users\\Administrator\\AppData\\Local\\Programs\\Python\\Python312\\python.exe' `
        other/tests/verify_station_degrade.py
    # 可选：--keep 保留 %TEMP% 现场；--timeout 30 调整单个子进程起服超时

判定：退出码 0 = 全绿；任何一条 check 失败 = 1。单次运行目标 < 90s（脚本打印耗时）。

隔离方式（沿用 verify_station_e2e.py，**不复制**后端整目录）：
  * 子进程先 chdir 到 %TEMP% 现场，再 import 仓库里的
    mobile_apps/printer-backend/app.py —— app.py 的 DATABASE / UPLOAD_DIR / devices.json
    全是相对 CWD 的，所以临时库、临时上传目录都在 %TEMP% 里；
  * HN_CONFIG_PATH 指向临时配置模块（带哨兵值），**绝不落到仓库里的 config.py**；
  * HN_DRILL_MODE=1 跳过启动清理 / MD5 扫描；子进程显式 init_db()；
  * wsgiref 在 127.0.0.1 随机端口真监听，父进程用 urllib 打真端口（不用 test_client）。

降级注入：子进程的 PYTHONPATH 指向 %TEMP%/hook，里面只有一个 sitecustomize.py；
它往 sys.meta_path 头插 finder，**只对精确模块名 station_api** 抛 ImportError
（station_protocol 等一律放行），模拟 station_api.py 导入失败 / 缺失。

断言（编号与输出一致）：
  0. 现场边界：hook 只有 sitecustomize.py、仓库里没有新增 sitecustomize.py、
     现场在 %TEMP% 下、临时配置不是仓库 config.py。
  A. 降级场景：子进程起服真监听；/api/ping、/api/pricing 仍 200；
     /api/station/event GET/POST 都 404；url_map 里没有该规则；station_api 未加载，
     station_protocol 仍可导入；日志恰 1 条 [WARN] station_api 注册失败且带注入文案；
     日志无 Traceback；加载的是临时配置；子进程 exit 0。
  B. 对照组（PYTHONPATH 指向空目录，不装 hook）：同一端点 GET → 405、POST → 403，
     证明 A 的 404 是「没注册」而不是这条路由本来就不存在。
  C. 两个子进程的 url_map 差值恰好是 station_api 声明的全部路由（当前 D1 为 6 条：
     event / register / state / pause / resume / queue；其它路由零差异），且加载的
     是仓库里同一份 app.py（跑的是真实现，不是副本）。
  D. 工作区实现文件 SHA256 前后一致；临时现场跑完清理；耗时 < 90s。

改坏自证（人工执行；脚本不提供工作区变异开关，避免误改实现）：
  把 app.py 末尾 `except Exception as _station_api_err:  # noqa: BLE001` 的下一行临时
  插入 `raise`（取消降级）→ 本脚本应 exit 1，红行是 A1「起服」/ A14「exit 0」；
  恢复后 SHA256 必须与改坏前一致，再跑应 exit 0。
  交付前实测（2026-12-05 夜）：插入 `raise` 后 app.py sha256 变为
  659bf1fd…a5f9，脚本 exit 1（30 项里 16 项红，A1 详情为「子进程提前退出 exit=1」+
  ImportError: degrade-probe: station_api import blocked，A6「恰 1 条 WARN」也红）；
  恢复后 sha256 回到 8afbe528…28dd，复绿 30/30，约 3.2s。
"""

from __future__ import annotations

import argparse
import hashlib
import json
import os
import shutil
import socket
import subprocess
import sys
import tempfile
import time
import traceback
import urllib.error
import urllib.request
from pathlib import Path

REPO = Path(__file__).resolve().parents[2]
SCRIPT = Path(__file__).resolve()
BACKEND_DIR = REPO / "mobile_apps" / "printer-backend"


def expected_station_rules():
    """期望的「station_api 注册后会多出来的路由」。

    延迟到父进程 C 段才 import：降级子进程会重新执行本文件的模块顶层，而它装了
    「拦截 station_api」的 hook；在模块顶层 import 会把子进程直接打崩（A1 全红）。
    """
    if str(BACKEND_DIR) not in sys.path:
        sys.path.insert(0, str(BACKEND_DIR))
    import station_api

    return sorted(
        "%s|%s|%s" % (
            path, endpoint,
            ",".join(sorted(m for m in methods if m not in ("HEAD", "OPTIONS"))),
        )
        for path, endpoint, methods, _view in station_api.STATION_ENDPOINTS
    )

STATION_EVENT_PATH = "/api/station/event"
PING_PATH = "/api/ping"
PRICING_PATH = "/api/pricing"

# 注入的 ImportError 文案：WARN 日志里出现它，才能证明是我们的 hook 触发的降级，
# 而不是 station_api 因为别的原因（缺依赖等）自己炸了。
HOOK_SENTINEL = "degrade-probe: station_api import blocked"
HOOK_MARK = "[HOOK] sitecustomize installed"

WARN_NEEDLES = ("[WARN]", "station_api", "注册失败", "站点事件通道不可用")

IMPL_FILES = ("app.py", "station_api.py", "station_protocol.py")

CONFIG_SECRET_KEY = "degrade-probe-secret-not-for-production"
CONFIG_PUBLIC_BASE_URL = "http://127.0.0.1:59999"

CONFIG_MODULE = '''# T5 降级验收临时配置（只活在 %TEMP%，不属于仓库；故意不含 TOKEN/微信真值）
SECRET_KEY = "@SECRET_KEY@"
PUBLIC_BASE_URL = "@PUBLIC_BASE_URL@"
PRINTER_NAME = "DEGRADE 探针打印机"
'''.replace("@SECRET_KEY@", CONFIG_SECRET_KEY).replace(
    "@PUBLIC_BASE_URL@", CONFIG_PUBLIC_BASE_URL)

HOOK_MODULE = '''"""T5 降级验收专用（只活在 %TEMP%，跑完删除）。

在 sys.meta_path 头插一个 finder：**只对精确模块名 station_api** 抛 ImportError，
模拟 station_api.py 缺失 / 导入失败；其余模块（含 station_protocol）一律放行。
"""
import sys

_BLOCKED_NAME = "station_api"


class _StationApiBlockFinder:
    def find_spec(self, fullname, path=None, target=None):
        if fullname != _BLOCKED_NAME:
            return None
        info = getattr(sys, "_degrade_probe_hook", None)
        if isinstance(info, dict):
            info["blocked"].append(fullname)
        raise ImportError("degrade-probe: station_api import blocked")


_info = getattr(sys, "_degrade_probe_hook", None)
if not isinstance(_info, dict):
    _info = {"installed": True, "blocked": [], "file": __file__}
    sys._degrade_probe_hook = _info
    sys.meta_path.insert(0, _StationApiBlockFinder())
    print("[HOOK] sitecustomize installed: block exact module %r" % _BLOCKED_NAME, flush=True)
'''

RESULTS = []
STARTED = 0.0

_ENV_DROP = {
    "PYTHONPATH", "PYTHONHOME", "PYTHONSTARTUP", "PYTHONUSERBASE",
    "HN_CONFIG_PATH", "FLASK_APP", "FLASK_ENV", "HN_DRILL_MODE",
}


# ---------------------------------------------------------------------------
# 小工具
# ---------------------------------------------------------------------------

def check(name, cond, detail=""):
    """记录并打印一条断言。detail 只在失败时打印，便于收藏现场。"""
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


def sha256_file(path):
    h = hashlib.sha256()
    with open(path, "rb") as fp:
        for chunk in iter(lambda: fp.read(65536), b""):
            h.update(chunk)
    return h.hexdigest()


def workspace_digest():
    """本任务不许动的实现文件整体指纹（红线：测试只读实现代码）。"""
    lines = []
    for name in IMPL_FILES:
        path = BACKEND_DIR / name
        lines.append("%s  %s" % (sha256_file(path), path.relative_to(REPO).as_posix()))
    return hashlib.sha256("\n".join(lines).encode("utf-8")).hexdigest(), lines


def is_under_temp(path):
    try:
        p = os.path.normcase(str(Path(path).resolve()))
        t = os.path.normcase(str(Path(tempfile.gettempdir()).resolve()))
        return p.startswith(t + os.sep)
    except OSError:
        return False


def parse_json(text):
    try:
        return json.loads(text)
    except (TypeError, ValueError):
        return {}


def http_probe(url, method="GET", headers=None, data=None, timeout=5.0):
    """返回 (status, body_text)；连不上返回 (None, 异常文本)。不走系统代理。"""
    req = urllib.request.Request(url, method=method, headers=headers or {}, data=data)
    opener = urllib.request.build_opener(urllib.request.ProxyHandler({}))
    try:
        with opener.open(req, timeout=timeout) as resp:
            return int(resp.status), (resp.read() or b"").decode("utf-8", "replace")
    except urllib.error.HTTPError as exc:
        return int(exc.code), (exc.read() or b"").decode("utf-8", "replace")
    except Exception as exc:  # noqa: BLE001 - 断言失败要能继续收集证据
        return None, "%s: %s" % (type(exc).__name__, exc)


def parse_child_state(text):
    """从子进程日志里取出唯一一行 CHILD_STATE {json}。"""
    for line in reversed(text.splitlines()):
        if line.startswith("CHILD_STATE "):
            data = parse_json(line[len("CHILD_STATE "):])
            return data if isinstance(data, dict) else {}
    return {}


def loaded_config_path(text):
    """app.py 加载配置时会打印 `已加载配置: <path>`；取出来核对读的是临时配置。"""
    for line in text.splitlines():
        if line.startswith("已加载配置:"):
            return line.split(":", 1)[1].strip()
    return ""


def child_env(pythonpath):
    """子进程环境：显式定死 PYTHONPATH，不吃用户环境；禁写 __pycache__。"""
    env = os.environ.copy()
    for key in list(env.keys()):
        if key.upper() in _ENV_DROP:
            env.pop(key, None)
    env["PYTHONPATH"] = str(pythonpath)
    env["PYTHONUTF8"] = "1"
    env["PYTHONIOENCODING"] = "utf-8"
    env["PYTHONDONTWRITEBYTECODE"] = "1"
    env["HN_DRILL_MODE"] = "1"  # 跳过启动清理 / MD5 全盘扫描（临时 uploads 是空的）
    return env


# ---------------------------------------------------------------------------
# 子进程模式：真实 Flask app 宿主（先 chdir，再 import app）
# ---------------------------------------------------------------------------

def serve_backend(argv):
    parser = argparse.ArgumentParser(prog="verify_station_degrade.py --serve-backend")
    parser.add_argument("--serve-backend", action="store_true", help=argparse.SUPPRESS)
    parser.add_argument("--work-dir", required=True, help=argparse.SUPPRESS)
    parser.add_argument("--config", required=True, help=argparse.SUPPRESS)
    parser.add_argument("--port-file", required=True, help=argparse.SUPPRESS)
    parser.add_argument("--stop-file", required=True, help=argparse.SUPPRESS)
    parser.add_argument("--max-seconds", type=float, default=180.0, help=argparse.SUPPRESS)
    parser.add_argument("--tag", default="child", help=argparse.SUPPRESS)
    args = parser.parse_args(argv)

    import importlib.util

    work_dir = Path(args.work_dir).resolve()
    # 必须在 import app 之前：_load_config_module() 第一顺位读 HN_CONFIG_PATH。
    os.environ["HN_CONFIG_PATH"] = str(Path(args.config).resolve())
    os.environ.setdefault("HN_DRILL_MODE", "1")
    if str(BACKEND_DIR) not in sys.path:
        sys.path.insert(0, str(BACKEND_DIR))
    os.chdir(work_dir)  # DATABASE / UPLOAD_DIR / DEVICES_FILE 都是相对 CWD

    import app as backend  # noqa: E402 - 故意延后，等 chdir/环境变量就位

    hook_info = getattr(sys, "_degrade_probe_hook", None)
    if not isinstance(hook_info, dict):
        hook_info = {"installed": False, "blocked": [], "file": ""}

    # station_api 的导入探测：降级场景下 finder 会在这里再次抛 ImportError。
    spec_found = False
    spec_err = ""
    try:
        spec_found = importlib.util.find_spec("station_api") is not None
    except BaseException as exc:  # noqa: BLE001 - 这里就是要接住 finder 的 ImportError
        spec_err = "%s: %s" % (type(exc).__name__, exc)

    proto_ok = False
    proto_err = ""
    proto_file = ""
    try:
        import station_protocol as _proto
        # 只探 station_protocol 的公开契约（Event 信封 + decode_event），不复制它的逻辑。
        proto_ok = callable(getattr(_proto, "decode_event", None)) and bool(
            getattr(_proto, "Event", None)) and int(
                getattr(_proto, "PROTOCOL_VERSION", 0)) >= 1
        proto_file = str(getattr(_proto, "__file__", "") or "")
    except BaseException as exc:  # noqa: BLE001
        proto_err = "%s: %s" % (type(exc).__name__, exc)

    rules = []
    station_rule = None
    for rule in backend.app.url_map.iter_rules():
        methods = sorted(m for m in rule.methods if m not in ("HEAD", "OPTIONS"))
        rules.append("%s|%s|%s" % (rule.rule, rule.endpoint, ",".join(methods)))
        if str(rule.rule) == STATION_EVENT_PATH:
            station_rule = {"endpoint": rule.endpoint, "methods": methods}

    state = {
        "tag": args.tag,
        "pid": os.getpid(),
        "python": sys.version.split()[0],
        "cwd": os.getcwd(),
        "app_file": str(Path(backend.__file__).resolve()),
        "config_public_base_url": backend.PUBLIC_BASE_URL,
        "config_secret_ok": backend.SECRET_KEY == CONFIG_SECRET_KEY,
        "hook_installed": bool(hook_info.get("installed")),
        "hook_file": str(hook_info.get("file") or ""),
        "hook_blocked": list(hook_info.get("blocked") or []),
        "station_api_in_sys_modules": "station_api" in sys.modules,
        "station_api_found": bool(spec_found),
        "station_api_spec_error": spec_err,
        "station_protocol_ok": bool(proto_ok),
        "station_protocol_error": proto_err,
        "station_protocol_file": proto_file,
        "station_rule": station_rule,
        "rule_count": len(rules),
        "rules": rules,
    }
    print("CHILD_STATE " + json.dumps(state, ensure_ascii=False, sort_keys=True), flush=True)

    print("[serve] app=%s cwd=%s DATABASE=%r"
          % (backend.__file__, os.getcwd(), backend.DATABASE), flush=True)
    backend.init_db()
    print("CHILD_DB_READY", flush=True)

    from wsgiref.simple_server import WSGIRequestHandler, make_server

    class _QuietHandler(WSGIRequestHandler):
        def log_message(self, fmt, *a):  # 逐请求日志进日志文件，留作证据
            # 注意 fmt % a：wsgiref 的 log_request 会传 3 个占位参数，写成 % (a,) 会
            # TypeError 并在 stderr 里吐 Traceback（那是脚本自己的噪音，不是后端问题）。
            sys.stderr.write("[http] %s\n" % (fmt % a,))
            sys.stderr.flush()

    httpd = make_server("127.0.0.1", 0, backend.app, handler_class=_QuietHandler)
    port = int(httpd.server_address[1])
    Path(args.port_file).write_text(str(port), encoding="utf-8")
    print("SERVE_READY 127.0.0.1:%d" % port, flush=True)

    import threading
    thread = threading.Thread(
        target=httpd.serve_forever, kwargs={"poll_interval": 0.2}, daemon=True)
    thread.start()
    stop_file = Path(args.stop_file)
    deadline = time.time() + max(5.0, float(args.max_seconds))
    try:
        while time.time() < deadline:
            if stop_file.exists():
                break
            time.sleep(0.05)
    finally:
        httpd.shutdown()
        httpd.server_close()
        print("SERVE_STOPPED", flush=True)
    return 0


# ---------------------------------------------------------------------------
# 后端子进程句柄
# ---------------------------------------------------------------------------

class ChildBackend(object):
    def __init__(self, root, config_path, log_path, pythonpath, tag):
        self.root = root
        self.config_path = config_path
        self.log_path = log_path
        self.pythonpath = pythonpath
        self.tag = tag
        self.port_file = root / ("%s_port.txt" % tag)
        self.stop_file = root / ("%s_stop.txt" % tag)
        self.proc = None
        self.handle = None
        self.port = 0
        self._log_text = ""

    def start(self, timeout):
        cmd = [
            sys.executable, str(SCRIPT), "--serve-backend",
            "--work-dir", str(self.root),
            "--config", str(self.config_path),
            "--port-file", str(self.port_file),
            "--stop-file", str(self.stop_file),
            "--max-seconds", "180",
            "--tag", self.tag,
        ]
        self.log_path.parent.mkdir(parents=True, exist_ok=True)
        self.handle = open(self.log_path, "wb")
        self.proc = subprocess.Popen(
            cmd,
            cwd=str(self.root),
            env=child_env(self.pythonpath),
            stdin=subprocess.DEVNULL,
            stdout=self.handle,
            stderr=subprocess.STDOUT,
        )
        deadline = time.time() + timeout
        while time.time() < deadline:
            if self.proc.poll() is not None:
                rc = self.proc.returncode
                self.close_log()
                raise RuntimeError("子进程提前退出 exit=%s\n---- 日志尾部 ----\n%s"
                                   % (rc, self.log_tail()))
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
            time.sleep(0.05)
        self.close_log()
        raise RuntimeError("%ss 内没等到 127.0.0.1 端口就绪\n---- 日志尾部 ----\n%s"
                           % (timeout, self.log_tail()))

    def close_log(self):
        if self.handle is not None:
            try:
                self.handle.close()
            finally:
                self.handle = None

    def stop(self, timeout=15.0):
        rc = None
        if self.proc is not None:
            if self.proc.poll() is None:
                try:
                    self.stop_file.write_text("stop", encoding="utf-8")
                except OSError:
                    pass
                try:
                    self.proc.wait(timeout=timeout)
                except subprocess.TimeoutExpired:
                    self.proc.terminate()
                    try:
                        self.proc.wait(timeout=5)
                    except subprocess.TimeoutExpired:
                        self.proc.kill()
                        self.proc.wait(timeout=5)
            rc = self.proc.returncode
        self.close_log()
        return rc

    def log_text(self):
        try:
            self._log_text = self.log_path.read_text(encoding="utf-8", errors="replace")
        except OSError:
            pass
        return self._log_text

    def log_tail(self, size=2500):
        return self.log_text()[-size:]


# ---------------------------------------------------------------------------
# 主流程
# ---------------------------------------------------------------------------

def run_acceptance(root, args):
    logs = root / "logs"
    logs.mkdir()
    config_path = root / "degrade_backend_config.py"
    config_path.write_text(CONFIG_MODULE, encoding="utf-8")
    hook_dir = root / "hook"
    hook_dir.mkdir()
    (hook_dir / "sitecustomize.py").write_text(HOOK_MODULE, encoding="utf-8")
    clean_dir = root / "clean_pythonpath"
    clean_dir.mkdir()

    # ---------------------------------------------------------------- 0
    section("0. 现场与隔离边界（临时文件只在 %TEMP%）")
    print("  临时现场: %s" % (root,))
    evidence("scene", {
        "root": str(root),
        "hook": str(hook_dir / "sitecustomize.py"),
        "config": str(config_path),
        "python": sys.executable,
    })
    hook_files = sorted(p.name for p in hook_dir.iterdir())
    check("0a 注入点：hook 目录里恰好 1 个 sitecustomize.py（不往 other/tests 塞 helper）",
          hook_files == ["sitecustomize.py"], hook_files)
    check("0b 仓库里没有新增 sitecustomize.py（other/tests / printer-backend / 仓库根）",
          not (SCRIPT.parent / "sitecustomize.py").exists()
          and not (BACKEND_DIR / "sitecustomize.py").exists()
          and not (REPO / "sitecustomize.py").exists())
    check("0c 临时现场在 %%TEMP%% 下", is_under_temp(root), str(root))
    check("0d 临时配置不是仓库 config.py（HN_CONFIG_PATH 指向临时文件）",
          config_path.is_file()
          and config_path.resolve() != (BACKEND_DIR / "config.py").resolve(),
          "config=%s repo_config=%s" % (config_path, BACKEND_DIR / "config.py"))

    # ---------------------------------------------------------------- A
    section("A. 降级场景：只拦精确模块名 station_api（子进程 PYTHONPATH=hook）")
    degrade = ChildBackend(root, config_path, logs / "degrade.log", hook_dir, "degrade")
    state_a = {}
    log_a = ""
    rc_a = None
    try:
        started_err = ""
        try:
            port_a = degrade.start(args.timeout)
        except Exception as exc:  # noqa: BLE001 - 起服失败要转成 FAIL 而不是崩脚本
            port_a = 0
            started_err = "%s: %s" % (type(exc).__name__, exc)
        check("A1 降级场景：后端仍能起服（127.0.0.1 随机端口真实监听）",
              port_a > 0, started_err or "port=%r" % (port_a,))
        base_a = ("http://127.0.0.1:%d" % port_a) if port_a else ""
        unreachable = "" if port_a else "降级子进程未起服（%s）" % (started_err or "no port")

        ping_status, ping_body = (http_probe(base_a + PING_PATH) if port_a else (None, ""))
        check("A2 降级场景：GET /api/ping 仍 200（普通路由不受影响）",
              ping_status == 200 and "pong" in ping_body,
              unreachable or "GET /api/ping → %r body=%r" % (ping_status, ping_body[:200]))

        pricing_status, pricing_body = (
            http_probe(base_a + PRICING_PATH) if port_a else (None, ""))
        pricing_json = parse_json(pricing_body)
        check("A3 降级场景：GET /api/pricing 仍 200 且 success=true（既有路由未受牵连）",
              pricing_status == 200 and pricing_json.get("success") is True,
              unreachable or "GET /api/pricing → %r body=%r"
              % (pricing_status, pricing_body[:200]))

        event_get, event_get_body = (
            http_probe(base_a + STATION_EVENT_PATH) if port_a else (None, ""))
        check("A4 降级场景：GET /api/station/event → 404（路由确实没注册）",
              event_get == 404,
              unreachable or "GET → %r body=%r" % (event_get, event_get_body[:200]))

        event_post, event_post_body = (
            http_probe(base_a + STATION_EVENT_PATH, method="POST",
                       headers={"X-Station-API": "1",
                                "Content-Type": "application/json; charset=utf-8"},
                       data=b"{}")
            if port_a else (None, ""))
        check("A5 降级场景：POST /api/station/event → 404（不是 403/400 的鉴权失败）",
              event_post == 404,
              unreachable or "POST → %r body=%r" % (event_post, event_post_body[:200]))
    finally:
        rc_a = degrade.stop()
        log_a = degrade.log_text()
        state_a = parse_child_state(log_a)
    evidence("degrade.state", {
        "pid": state_a.get("pid"), "port": degrade.port, "rc": rc_a,
        "station_api_in_sys_modules": state_a.get("station_api_in_sys_modules"),
        "station_rule": state_a.get("station_rule"),
        "hook_blocked": state_a.get("hook_blocked"),
        "rule_count": state_a.get("rule_count"),
    })

    warn_hits = [line for line in log_a.splitlines()
                 if all(needle in line for needle in WARN_NEEDLES)]
    check("A6 降级场景：日志恰 1 条 [WARN] station_api 注册失败（关键字命中）",
          len(warn_hits) == 1, "命中 %d 条：%r" % (len(warn_hits), warn_hits[:3]))
    check("A7 降级场景：WARN 带注入的 ImportError 文案（证明确实是 hook 触发的降级）",
          bool(warn_hits) and HOOK_SENTINEL in warn_hits[0],
          warn_hits[0] if warn_hits else "没有 WARN 行")
    check("A8 降级场景：日志里没有 Traceback（是降级不是崩溃）",
          "Traceback (most recent call last)" not in log_a,
          [line for line in log_a.splitlines() if "Traceback" in line][:2])

    blocked = state_a.get("hook_blocked") or []
    check("A9 降级场景：hook 已安装且只拦过 station_api（精确模块名，不误伤别的模块）",
          state_a.get("hook_installed") is True
          and set(blocked) == {"station_api"}
          and HOOK_MARK in log_a,
          "installed=%r blocked=%r hook_file=%r"
          % (state_a.get("hook_installed"), blocked, state_a.get("hook_file")))
    check("A10 降级场景：子进程里 station_api 未加载（sys.modules 无它、find_spec 抛注入错误）",
          state_a.get("station_api_in_sys_modules") is False
          and state_a.get("station_api_found") is False
          and HOOK_SENTINEL in str(state_a.get("station_api_spec_error") or ""),
          "in_sys_modules=%r found=%r spec_error=%r"
          % (state_a.get("station_api_in_sys_modules"), state_a.get("station_api_found"),
             state_a.get("station_api_spec_error")))
    check("A11 降级场景：station_protocol 仍可正常导入（隔离作用面只有 station_api）",
          state_a.get("station_protocol_ok") is True,
          "ok=%r error=%r" % (state_a.get("station_protocol_ok"),
                              state_a.get("station_protocol_error")))
    check("A12 降级场景：Flask url_map 里没有 /api/station/event 规则",
          state_a.get("station_rule") is None and bool(state_a.get("rules")),
          "station_rule=%r rule_count=%r"
          % (state_a.get("station_rule"), state_a.get("rule_count")))

    loaded_cfg = loaded_config_path(log_a)
    cfg_ok = False
    try:
        cfg_ok = bool(loaded_cfg) and Path(loaded_cfg).resolve() == config_path.resolve()
    except OSError:
        cfg_ok = False
    check("A13 降级场景：加载的是临时配置（PUBLIC_BASE_URL/SECRET_KEY 哨兵生效，没读仓库 config.py）",
          state_a.get("config_public_base_url") == CONFIG_PUBLIC_BASE_URL
          and state_a.get("config_secret_ok") is True
          and cfg_ok,
          "public_base_url=%r secret_ok=%r loaded_config=%r"
          % (state_a.get("config_public_base_url"), state_a.get("config_secret_ok"),
             loaded_cfg))

    check("A14 降级场景：子进程 exit 0（未被打断，SERVE_READY/SERVE_STOPPED 成对）",
          rc_a == 0 and "SERVE_READY" in log_a and "SERVE_STOPPED" in log_a,
          "rc=%r has_ready=%r has_stopped=%r\n---- 日志尾部 ----\n%s"
          % (rc_a, "SERVE_READY" in log_a, "SERVE_STOPPED" in log_a, log_a[-2500:]))

    # ---------------------------------------------------------------- B
    section("B. 对照组：不装 hook（子进程 PYTHONPATH=空目录）⇒ 路由应当存在")
    control = ChildBackend(root, config_path, logs / "control.log", clean_dir, "control")
    state_b = {}
    log_b = ""
    rc_b = None
    try:
        started_err = ""
        try:
            port_b = control.start(args.timeout)
        except Exception as exc:  # noqa: BLE001
            port_b = 0
            started_err = "%s: %s" % (type(exc).__name__, exc)
        check("B1 对照组：后端起服（与降级场景同一份 app.py / 同一临时配置）",
              port_b > 0, started_err or "port=%r" % (port_b,))
        base_b = ("http://127.0.0.1:%d" % port_b) if port_b else ""
        unreachable_b = "" if port_b else "对照子进程未起服（%s）" % (started_err or "no port")

        ping_status_b, ping_body_b = (
            http_probe(base_b + PING_PATH) if port_b else (None, ""))
        check("B2 对照组：GET /api/ping 200（基线本身可用）",
              ping_status_b == 200 and "pong" in ping_body_b,
              unreachable_b or "GET /api/ping → %r body=%r"
              % (ping_status_b, ping_body_b[:200]))

        event_get_b, event_get_body_b = (
            http_probe(base_b + STATION_EVENT_PATH) if port_b else (None, ""))
        check("B3 对照组：GET /api/station/event → 405（路由已注册，只是只收 POST）",
              event_get_b == 405,
              unreachable_b or "GET → %r body=%r" % (event_get_b, event_get_body_b[:200]))

        event_post_b, event_post_body_b = (
            http_probe(base_b + STATION_EVENT_PATH, method="POST",
                       headers={"X-Station-API": "1",
                                "Content-Type": "application/json; charset=utf-8"},
                       data=b"{}")
            if port_b else (None, ""))
        check("B4 对照组：POST /api/station/event → 403（handler 已执行到鉴权，绝非 404）",
              event_post_b == 403,
              unreachable_b or "POST → %r body=%r" % (event_post_b, event_post_body_b[:200]))
    finally:
        rc_b = control.stop()
        log_b = control.log_text()
        state_b = parse_child_state(log_b)
    evidence("control.state", {
        "pid": state_b.get("pid"), "port": control.port, "rc": rc_b,
        "station_api_in_sys_modules": state_b.get("station_api_in_sys_modules"),
        "station_rule": state_b.get("station_rule"),
        "hook_installed": state_b.get("hook_installed"),
        "rule_count": state_b.get("rule_count"),
    })

    check("B5 对照组：station_api 正常加载且路由挂在 url_map 上（methods=POST）",
          state_b.get("station_api_in_sys_modules") is True
          and state_b.get("station_api_found") is True
          and isinstance(state_b.get("station_rule"), dict)
          and state_b["station_rule"].get("methods") == ["POST"],
          "in_sys_modules=%r found=%r station_rule=%r"
          % (state_b.get("station_api_in_sys_modules"), state_b.get("station_api_found"),
             state_b.get("station_rule")))
    check("B6 对照组：没有装 hook（hook_installed=False，blocked 为空）",
          state_b.get("hook_installed") is False and not (state_b.get("hook_blocked") or []),
          "installed=%r blocked=%r" % (state_b.get("hook_installed"),
                                       state_b.get("hook_blocked")))
    check("B7 对照组：子进程 exit 0",
          rc_b == 0 and "SERVE_READY" in log_b and "SERVE_STOPPED" in log_b,
          "rc=%r\n---- 日志尾部 ----\n%s" % (rc_b, log_b[-1500:]))

    # ---------------------------------------------------------------- C
    section("C. 差异面：降级缺的恰好是 station_api 声明的全部路由，其余完全一致")
    deg_rules = set(state_a.get("rules") or [])
    ctl_rules = set(state_b.get("rules") or [])
    added = sorted(ctl_rules - deg_rules)
    removed = sorted(deg_rules - ctl_rules)
    want_rules = expected_station_rules()
    check("C1 两个子进程的 url_map 差值 == station_api.STATION_ENDPOINTS，其它路由零差异",
          added == want_rules and not removed,
          "added=%r\nwant=%r\nremoved=%r"
          % (added, want_rules, removed[:5]))
    app_path = str((BACKEND_DIR / "app.py").resolve())
    check("C2 降级/对照加载的是仓库里同一份 app.py（跑的是真实现，不是副本）",
          state_a.get("app_file") == app_path and state_b.get("app_file") == app_path,
          "degrade=%r control=%r want=%r"
          % (state_a.get("app_file"), state_b.get("app_file"), app_path))


# ---------------------------------------------------------------------------
# 入口
# ---------------------------------------------------------------------------

def main(argv):
    global STARTED
    parser = argparse.ArgumentParser(
        description="T5 站点事件通道降级验收（station_api 导入失败仍能起服）")
    parser.add_argument("--serve-backend", action="store_true", help=argparse.SUPPRESS)
    parser.add_argument("--work-dir", default="", help=argparse.SUPPRESS)
    parser.add_argument("--config", default="", help=argparse.SUPPRESS)
    parser.add_argument("--port-file", default="", help=argparse.SUPPRESS)
    parser.add_argument("--stop-file", default="", help=argparse.SUPPRESS)
    parser.add_argument("--max-seconds", type=float, default=180.0, help=argparse.SUPPRESS)
    parser.add_argument("--tag", default="child", help=argparse.SUPPRESS)
    parser.add_argument("--timeout", type=float, default=40.0,
                        help="单个子进程起服超时秒数（默认 40）")
    parser.add_argument("--keep", action="store_true", help="保留 %TEMP% 现场（默认跑完删除）")
    args = parser.parse_args(argv)

    if args.serve_backend:
        return serve_backend(argv)

    STARTED = time.time()
    print("verify_station_degrade: 站点事件通道降级验收（T5）")
    digest_before, lines_before = workspace_digest()
    print("[degrade] 工作区实现文件指纹 before=%s" % (digest_before,))
    for line in lines_before:
        print("    %s" % (line,))

    tmp = Path(tempfile.mkdtemp(prefix="hn_station_degrade_"))
    try:
        run_acceptance(tmp, args)
    except Exception:  # noqa: BLE001 - 任何异常都要折成 FAIL，保证退出码非 0
        traceback.print_exc()
        RESULTS.append((False, "脚本异常", traceback.format_exc()[-1500:]))

    # ---------------------------------------------------------------- D
    section("D. 红线：工作区未被改动 / 临时现场清理 / 耗时")
    digest_after, lines_after = workspace_digest()
    print("  before=%s\n  after =%s" % (digest_before, digest_after))
    for line in lines_after:
        print("    %s" % (line,))
    check("D1 工作区实现文件 SHA256 前后一致（app.py / station_api.py / station_protocol.py）",
          digest_before == digest_after,
          "before=%s after=%s" % (digest_before, digest_after))

    if args.keep:
        print("  临时现场保留在：%s" % (tmp,))
        check("D2 临时现场在 %%TEMP%% 下（--keep 未删除）", is_under_temp(tmp), str(tmp))
    else:
        shutil.rmtree(tmp, ignore_errors=True)
        check("D2 临时现场已清理（%%TEMP%% 下不留档）", not tmp.exists(), str(tmp))

    elapsed = time.time() - STARTED
    check("D3 单次运行 < 90s", elapsed < 90.0, "%.1fs" % (elapsed,))

    failed = [name for ok, name, _ in RESULTS if not ok]
    print("\n---- 汇总：%d 项，失败 %d，耗时 %.1fs ----"
          % (len(RESULTS), len(failed), elapsed))
    for name in failed:
        print("  FAILED: %s" % (name,))
    if failed:
        print("\n存在失败（exit 1）")
        return 1
    print("\n全部通过（exit 0）")
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
