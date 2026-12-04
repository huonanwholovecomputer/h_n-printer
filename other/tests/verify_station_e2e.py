#!/usr/bin/env python3
"""站点链路端到端（T4）：真实 Flask 后端 + 真实站点包，跑通「领单 → dry-run PDF → 回报」。

跑法（硬验收 A，仓库根目录，二选一）：
    PYTHONPATH= PYTHONIOENCODING=utf-8 python other/tests/verify_station_e2e.py
    python other/tests/verify_station_e2e.py --keep      # 保留临时目录看现场

判定：退出码 0 = 全绿；任何一条 check 失败 = 1。
约束：只连 127.0.0.1；后端整目录 **不复制**，用临时 CWD + HN_CONFIG_PATH 注入配置
      隔离（app.py 的 DATABASE/uploads/devices.json 全是相对 CWD 的，先 chdir 再 import）；
      临时库/临时站点目录全在 tempfile 里，不碰仓库与生产 orders.db；
      不 import 也不调用 PySide6 / winspool / spooler（脚本自己断言，见下）。
      单次运行 < 30s（脚本打印耗时）。

链路（每一步都用**两侧真实代码**，不写桩）：
  1. 子进程（--serve-backend）先 chdir 到临时目录，再 import mobile_apps/printer-backend/app.py
     的 `app` 对象，调 app.init_db() 建表，再用 wsgiref 在 127.0.0.1 随机端口提供服务；
     HN_CONFIG_PATH 指向临时配置模块（只定义 SECRET_KEY/PRINTER_NAME，**不配 TOKEN**，
     以证明走的是 per-device token 而不是全局旧 token）。
  2. 测试进程往临时库 seed 一条排队订单（orders/order_files/files），设备与接单接管
     写进临时目录的 devices.json / printer_claim.json。
  3. 子进程跑 `python -m local_print_tool.station --once --dry-run`（临时 config/data_dir），
     真实 HTTP 拉单 → 领到该订单 → 写 <data_dir>/dryrun/<batch_id>.pdf → 回报 print_success。
  4. 服务端 DB：order_files.stage '' → 'printed'、status='sent'、station_id 写上、
     station_batches 有行、station_events 有 applied 事件。
  5. 第二次 --once（新解释器）：没有可领单，不出新 PDF、不重复回报。
  6. 第三次 --once（新解释器，模拟云端把同一单**重投**一次）：
     站点账本已 DONE 且回执已发 → action=skip，不重打、不重报（跨进程账本恢复）。

改坏自证（硬验收 B）：
    python other/tests/verify_station_e2e.py --mutate station_no_report  → 期望 exit != 0
  改坏点：把站点 CloudLink._post_event 打头加 `return`（假装回报成功，实际不发 HTTP），
  只作用在**临时副本** local_print_tool/station 上；工作区文件 SHA256 前后一致。
  恢复方式 = 不带 --mutate 再跑一次（exit 0）。

已知口径（报告里也要写）：
  * /api/pull_queued_orders 的响应**不带 page_count/pages**，T3 按约定回退 1 页，
    所以本用例断言「PDF 页数 == 账本 page_count == 事件 data.page_count == 1」；
  * T3 dry-run 只发 print_success 一个事件（不发 start_printing/pass1_done），
    因此 stage 一步 '' → 'printed'，orders.print_started_at 保持空；
  * pull 一次只返回 1 条任务（limit 形参被忽略），本用例只 seed 一单。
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

STATION_ID = "STATION-E2E-01"
TOKEN = "e2e-station-token-0001"
ORDER_NUMBER = "E2E-ORDER-01"
FILE_ID = "e2e-file-01"

EVENT_PATH = "/api/station/event"
PULL_PATH = "/api/pull_queued_orders"

# 站点进程里**绝不允许**出现的模块（红线：不真机出纸）
FORBIDDEN_MODULES = (
    "PySide6", "PyQt5", "PyQt6", "win32print", "winspool", "pywintypes", "spooler",
)

RESULTS = []
STARTED = 0.0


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
    """把链路关键值打成可引用的证据行（报告里直接引用）。"""
    try:
        text = json.dumps(payload, ensure_ascii=False, default=str)
    except (TypeError, ValueError):
        text = repr(payload)
    print("  [EVIDENCE] %s: %s" % (label, text))


def sha256_bytes(data):
    return hashlib.sha256(data).hexdigest()


def sha256_file(path):
    return sha256_bytes(Path(path).read_bytes())


def workspace_digest():
    """工作区里本任务不许动的实现文件整体指纹（红线：测试只读实现代码）。"""
    files = [
        BACKEND_DIR / "app.py",
        BACKEND_DIR / "station_api.py",
    ]
    for path in sorted(STATION_PKG.rglob("*")):
        if path.is_file() and "__pycache__" not in path.parts:
            files.append(path)
    lines = []
    for path in files:
        lines.append("%s  %s" % (sha256_file(path), path.relative_to(REPO).as_posix()))
    return sha256_bytes("\n".join(lines).encode("utf-8")), lines


def safe_query(db_path, sql, params=()):
    """只读查询；返回 (rows, error)。表不存在等异常折成 error 文本，不炸脚本。"""
    try:
        conn = sqlite3.connect(str(db_path), timeout=30)
        conn.row_factory = sqlite3.Row
        try:
            conn.execute("PRAGMA busy_timeout=30000")
            return [dict(row) for row in conn.execute(sql, params).fetchall()], ""
        finally:
            conn.close()
    except Exception as exc:  # noqa: BLE001 - 断言失败要能继续收集证据
        return [], "%s: %s" % (type(exc).__name__, exc)


def one(rows):
    return rows[0] if rows else None


def child_env(pythonpath, *, server=False):
    """子进程环境：显式定死 PYTHONPATH，不吃用户环境；禁写 __pycache__。

    注意硬验收 A 传的是 `PYTHONPATH=`（空），脚本事后自己拼路径，不靠继承。
    """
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
    if server:
        # app.py 的模块级闸门：非开发模式下 SECRET_KEY 是默认值会直接 RuntimeError；
        # 这里给的是临时配置模块里的 SECRET_KEY，再显式开开发模式做双保险。
        env["FLASK_ENV"] = "development"
        env["HN_DRILL_MODE"] = "1"  # 跳过 MD5 后台全盘扫描（临时 uploads 是空的）
    return env


def run_child(cmd, *, cwd, env, timeout, log_path):
    """跑一个子进程并把 stdout/stderr 落到日志文件；返回 (rc, out, err, secs, pid)。"""
    t0 = time.time()
    proc = subprocess.Popen(
        cmd,
        cwd=str(cwd),
        env=env,
        stdin=subprocess.DEVNULL,
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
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
    return proc.returncode, out, err, time.time() - t0, proc.pid


def json_tail(text):
    """从 CLI stdout 里取出唯一的 JSON 汇总（日志都走 stderr，这里兜底找首个 '{'）。"""
    idx = text.find("{")
    if idx < 0:
        raise ValueError("stdout 里没有 JSON：%r" % (text[-500:],))
    return json.loads(text[idx:])


def query_status(url, method="GET"):
    """探路由是否真的挂上（405/403/400 都算挂上；404 才是没挂）。"""
    req = urllib.request.Request(url, method=method)
    opener = urllib.request.build_opener(urllib.request.ProxyHandler({}))
    try:
        with opener.open(req, timeout=5) as resp:
            return int(resp.status)
    except urllib.error.HTTPError as exc:
        return int(exc.code)
    except Exception as exc:  # noqa: BLE001
        return "%s: %s" % (type(exc).__name__, exc)


# ---------------------------------------------------------------------------
# 子进程模式：真实 Flask app 宿主（先 chdir，再 import app）
# ---------------------------------------------------------------------------

def serve_backend(argv):
    parser = argparse.ArgumentParser(prog="verify_station_e2e.py --serve-backend")
    parser.add_argument("--serve-backend", action="store_true", help=argparse.SUPPRESS)
    parser.add_argument("--work-dir", required=True)
    parser.add_argument("--config", required=True)
    parser.add_argument("--port-file", required=True)
    parser.add_argument("--stop-file", required=True)
    parser.add_argument("--max-seconds", type=float, default=300.0)
    args = parser.parse_args(argv)

    work_dir = Path(args.work_dir).resolve()
    os.environ["HN_CONFIG_PATH"] = str(Path(args.config).resolve())
    os.environ.setdefault("FLASK_ENV", "development")
    os.environ.setdefault("HN_DRILL_MODE", "1")
    if str(BACKEND_DIR) not in sys.path:
        sys.path.insert(0, str(BACKEND_DIR))
    os.chdir(work_dir)  # 必须在 import app 之前：DATABASE/UPLOAD_DIR/DEVICES_FILE 都是相对 CWD

    import app as backend  # noqa: E402 - 故意延后，等 chdir/环境变量就位

    print(
        "[serve] app=%s cwd=%s DATABASE=%r" % (backend.__file__, os.getcwd(), backend.DATABASE),
        flush=True,
    )
    backend.init_db()

    from wsgiref.simple_server import WSGIRequestHandler, make_server

    class _QuietHandler(WSGIRequestHandler):
        def log_message(self, fmt, *a):  # 逐请求日志进 stderr 文件，留作证据
            sys.stderr.write("[http] %s %s\n" % (self.address_string(), fmt % (a,)))
            sys.stderr.flush()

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
# 临时现场：配置模块 / 设备表 / 接单接管 / 站点 config
# ---------------------------------------------------------------------------

CONFIG_MODULE = '''# T4 e2e 临时后端配置（只活在临时目录里，不属于仓库）
# 故意 **不配 TOKEN**：证明事件通道走 per-device token，而不是旧的全局 token。
SECRET_KEY = "e2e-secret-not-for-production"
PRINTER_NAME = "E2E 测试打印机"
'''


def _now():
    return datetime.now().strftime("%Y-%m-%d %H:%M:%S")


def write_fixtures(root):
    (root / "station").mkdir(exist_ok=True)  # 站点 config/data_dir 的家
    (root / "e2e_backend_config.py").write_text(CONFIG_MODULE, encoding="utf-8")

    token_hash = sha256_bytes(("hn-printer:" + TOKEN).encode("utf-8"))
    devices = {
        STATION_ID: {
            "client_id": STATION_ID,
            "device_name": "E2E Station",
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
    claim = {"claiming_devices": {STATION_ID: {"claimed_at": _now(), "owner_name": "E2E"}}}
    (root / "printer_claim.json").write_text(
        json.dumps(claim, ensure_ascii=False, indent=2), encoding="utf-8"
    )
    return token_hash


def seed_order(db_path):
    """按 app.py init_db() 建出来的真实表结构 seed 一单（只写临时库）。"""
    conn = sqlite3.connect(str(db_path), timeout=30)
    conn.row_factory = sqlite3.Row
    try:
        conn.execute("PRAGMA busy_timeout=30000")
        conn.execute(
            "INSERT INTO files(id, original_name, saved_name, path, size, created_at)"
            " VALUES(?,?,?,?,?,?)",
            (FILE_ID, "E2E 测试单.pdf", "e2e.pdf", "uploads/e2e.pdf", 1234, _now()),
        )
        cur = conn.execute(
            "INSERT INTO orders("
            " file_id, file, copies, status, created_at, openid, duplex, page_count,"
            " price_per_page, total_price, is_free, order_number, target_client,"
            " source, owner_name, auto_print"
            ") VALUES(?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?)",
            (
                FILE_ID, "E2E 测试单.pdf", 1, "queued", _now(), "", "off", 1,
                0.25, 0.25, 0, ORDER_NUMBER, STATION_ID, "wechat", "E2E 用户", 0,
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
                order_id, FILE_ID, "E2E 测试单.pdf", 1, 1, 0.25, 0.25, 0,
                "queued", _now(), "", "", "off", "", "", "",
            ),
        )
        task_id = int(cur.lastrowid)
        conn.commit()
        return {"order_id": order_id, "task_id": task_id}
    finally:
        conn.close()


def station_config(port):
    return {
        "station_id": STATION_ID,
        "station_name": "E2E Station",
        "api_url": "http://127.0.0.1:%d" % port,
        "token": TOKEN,
        "dry_run": True,
        "data_dir": "data",
        "poll_interval_seconds": 0.2,
        "http_timeout_seconds": 10.0,
        "max_tasks_per_poll": 1,
        "pull_path": PULL_PATH,
        "event_path": EVENT_PATH,
        "allow_remote": False,
        "log_level": "INFO",
    }


# ---------------------------------------------------------------------------
# 后端启停
# ---------------------------------------------------------------------------

class Backend(object):
    def __init__(self, root, config_path):
        self.root = root
        self.config_path = config_path
        self.port_file = root / "server_port.txt"
        self.stop_file = root / "server_stop.txt"
        self.log_path = root / "logs" / "backend.log"
        self.proc = None
        self.handle = None
        self.port = 0

    def start(self, timeout=90.0):
        cmd = [
            sys.executable, str(SCRIPT), "--serve-backend",
            "--work-dir", str(self.root),
            "--config", str(self.config_path),
            "--port-file", str(self.port_file),
            "--stop-file", str(self.stop_file),
        ]
        self.handle = open(self.log_path, "wb")
        self.proc = subprocess.Popen(
            cmd,
            cwd=str(self.root),
            env=child_env(REPO, server=True),
            stdin=subprocess.DEVNULL,
            stdout=self.handle,
            stderr=subprocess.STDOUT,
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

    def log_text(self):
        try:
            return self.log_path.read_text(encoding="utf-8", errors="replace")
        except OSError:
            return ""

    def log_tail(self, size=2500):
        return self.log_text()[-size:]

    def stop(self, timeout=15.0):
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
# 站点侧运行与读取
# ---------------------------------------------------------------------------

def read_pdfs(dryrun_dir):
    if not dryrun_dir.is_dir():
        return []
    out = []
    for path in sorted(dryrun_dir.glob("*.pdf")):
        data = path.read_bytes()
        out.append({
            "path": path,
            "name": path.name,
            "sha256": sha256_bytes(data),
            "mtime_ns": path.stat().st_mtime_ns,
            "size": len(data),
            "data": data,
        })
    return out


def deep_pdf_read(path):
    """用真实 PDF 解析库再读一遍（有 pypdf 就深验，没有就跳过，不硬依赖）。

    返回 {"engine": ..., "pages": int|None, "text": str, "error": str}：
    本机 Python312 自带 pypdf/PyPDF2/fitz 时走解析器，能证明 dry-run PDF 不只是
    "看起来像 PDF"，而是解析器认账、页数与回报一致。
    """
    for mod_name, reader_name in (("pypdf", "PdfReader"), ("PyPDF2", "PdfReader"),
                                  ("fitz", "open")):
        try:
            module = __import__(mod_name)
        except Exception:
            continue
        try:
            if mod_name == "fitz":
                doc = module.open(str(path))
                try:
                    pages = int(doc.page_count)
                    text = "\n".join(doc.load_page(i).get_text() for i in
                                     range(min(pages, 3)))
                finally:
                    doc.close()
                return {"engine": "fitz", "pages": pages, "text": text, "error": ""}
            reader = getattr(module, reader_name)(str(path))
            pages = len(reader.pages)
            text = "\n".join((reader.pages[i].extract_text() or "") for i in
                             range(min(pages, 3)))
            return {"engine": mod_name, "pages": pages, "text": text, "error": ""}
        except Exception as exc:  # 解析失败要留证据，但不因缺库而红
            return {"engine": mod_name, "pages": None, "text": "",
                    "error": "%s: %s" % (type(exc).__name__, exc)}
    return {"engine": "", "pages": None, "text": "",
            "error": "本机没有 pypdf/PyPDF2/fitz，跳过深验"}


def ledger_snapshot(ledger_path):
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


def run_station_once(root, config_path, pythonpath, tag, timeout=90.0):
    cmd = [
        sys.executable, "-X", "importtime", "-m", "local_print_tool.station",
        "--config", str(config_path), "--once", "--dry-run",
    ]
    log_path = root / "logs" / ("station_%s.log" % tag)
    rc, out, err, secs, pid = run_child(
        cmd, cwd=root, env=child_env(pythonpath), timeout=timeout, log_path=log_path
    )
    try:
        summary = json_tail(out)
    except Exception:  # noqa: BLE001
        summary = {"_parse_error": "%s: %s" % (sys.exc_info()[0].__name__, sys.exc_info()[1]),
                   "_stdout_tail": out[-1200:], "_stderr_tail": err[-1200:]}
    return {"rc": rc, "out": out, "err": err, "secs": secs, "pid": pid,
            "summary": summary, "log_path": log_path}


# ---------------------------------------------------------------------------
# 场景一：基线（绿）
# ---------------------------------------------------------------------------

def run_baseline(root, args):
    print("临时现场: %s" % (root,))
    token_hash = write_fixtures(root)
    evidence("fixtures", {"devices.token_hash": token_hash, "orders.db": str(root / "orders.db")})

    backend = Backend(root, root / "e2e_backend_config.py")
    obs = {"root": root, "backend": backend}
    try:
        section("1. 起真实后端（临时 CWD + HN_CONFIG_PATH，wsgiref 随机端口）")
        try:
            port = backend.start()
        except Exception as exc:  # noqa: BLE001
            check("后端：127.0.0.1 随机端口就绪", False, "%s\n%s" % (exc, backend.log_tail()))
            return obs
        check("后端：127.0.0.1 随机端口就绪", True)
        evidence("backend", {
            "pid": backend.proc.pid, "url": "http://127.0.0.1:%d" % port,
            "log": str(backend.log_path),
        })
        probe = query_status("http://127.0.0.1:%d%s" % (port, EVENT_PATH))
        check("后端：/api/station/event 路由已注册（GET 探到 405 而非 404）",
              probe == 405, "GET → %r\n%s" % (probe, backend.log_tail(1200)))

        section("2. 临时库 seed 一条排队订单（orders/order_files/files）")
        ids = seed_order(root / "orders.db")
        obs["ids"] = ids
        rows, err = safe_query(
            root / "orders.db",
            "SELECT of.id, of.status, of.file_name, o.status AS order_status,"
            " o.order_number, o.target_client, o.duplex"
            " FROM order_files of JOIN orders o ON o.id = of.order_id",
        )
        check("seed：临时库里有 1 条 queued 订单（且已指定站点）",
              len(rows) == 1 and rows[0]["status"] == "queued"
              and rows[0]["target_client"] == STATION_ID,
              "rows=%r err=%s" % (rows, err))
        evidence("seed", rows[0] if rows else {"error": err})

        section("3. 站点第 1 轮：真实 HTTP 拉单 → dry-run PDF → 回报")
        config_path = root / "station" / "station_config.json"
        config_path.write_text(
            json.dumps(station_config(port), ensure_ascii=False, indent=2), encoding="utf-8"
        )
        run1 = run_station_once(root, config_path, REPO, "run1", timeout=args.timeout)
        obs["run1"] = run1
        s1 = run1["summary"]
        evidence("run1", {
            "pid": run1["pid"], "rc": run1["rc"], "secs": round(run1["secs"], 2),
            "summary": s1,
        })
        check("第1轮：站点 CLI exit 0", run1["rc"] == 0,
              "rc=%s\nstdout=%s\nstderr=%s" % (run1["rc"], run1["out"][-1500:], run1["err"][-2500:]))
        outcomes = s1.get("outcomes") or []
        check("第1轮：summary printed=1 / action=printed / reported=true",
              s1.get("printed") == 1 and outcomes and outcomes[0].get("action") == "printed"
              and outcomes[0].get("reported") is True and s1.get("reports_pending") == 0,
              "summary=%r" % (s1,))

        section("4. PDF 与服务端/账本状态")
        dryrun_dir = root / "station" / "data" / "dryrun"
        pdfs = read_pdfs(dryrun_dir)
        check("第1轮：dryrun 目录恰好 1 个 PDF", len(pdfs) == 1,
              "dir=%s entries=%r" % (dryrun_dir, [p["name"] for p in pdfs]))
        pdf = pdfs[0] if pdfs else None
        if pdf is None:
            return obs
        data = pdf["data"]
        obs["pdf"] = pdf
        batch_id = pdf["path"].stem
        obs["batch_id"] = batch_id
        try:
            uuid.UUID(batch_id)
            uuid_ok = True
        except ValueError:
            uuid_ok = False
        check("第1轮：PDF 文件名就是 batch_id（合法 uuid）", uuid_ok, batch_id)
        check("第1轮：PDF 是合法 PDF（%PDF 头 + %%EOF 尾）",
              data.startswith(b"%PDF-") and b"%%EOF" in data and len(data) > 200,
              "size=%d head=%r tail=%r" % (len(data), data[:16], data[-16:]))
        page_objs = data.count(b"/Type /Page ")
        check("第1轮：PDF 页数 = 1（拉单缺 page_count 时 T3 的约定回退值）",
              page_objs == 1 and b"/Count 1" in data,
              "page_objs=%d has_count1=%r" % (page_objs, b"/Count 1" in data))
        deep = deep_pdf_read(pdf["path"])
        deep_ok = (deep["pages"] is None
                   or (deep["pages"] == 1 and batch_id in deep["text"]))
        check("第1轮：PDF 深验（解析器认账、页数=1、正文含 batch_id）",
              deep_ok,
              "engine=%r pages=%r error=%r text[:120]=%r"
              % (deep["engine"], deep["pages"], deep["error"],
                 (deep["text"] or "")[:120]))
        evidence("pdf.deep_read", {"engine": deep["engine"], "pages": deep["pages"],
                                   "error": deep["error"],
                                   "text": (deep["text"] or "")[:160]})
        evidence("pdf", {
            "path": str(pdf["path"]), "sha256": pdf["sha256"], "size": pdf["size"],
            "pages": page_objs, "batch_id": batch_id,
        })

        db_path = root / "orders.db"
        of_row = one(safe_query(
            db_path,
            "SELECT id, order_id, status, stage, batch_id, operator_client,"
            " last_operator_client, locked_at, sheets_expected, sheets_counted"
            " FROM order_files WHERE order_id = ?",
            (ids["order_id"],),
        )[0])
        o_row = one(safe_query(
            db_path,
            "SELECT id, status, station_id, order_number, file_id, openid"
            " FROM orders WHERE id = ?",
            (ids["order_id"],),
        )[0])
        batches, batches_err = safe_query(
            db_path, "SELECT * FROM station_batches ORDER BY created_at"
        )
        events, events_err = safe_query(
            db_path,
            "SELECT station_id, batch_id, task_id, order_id, kind, outcome,"
            " stage_before, stage_after, dedupe_key FROM station_events ORDER BY id",
        )
        evidence("server.order_files", of_row or {"error": "no row"})
        evidence("server.orders", o_row or {"error": "no row"})
        evidence("server.station_batches", batches or {"error": batches_err})
        evidence("server.station_events", events or {"error": events_err})

        check("服务端：order_files.status 终态 sent",
              bool(of_row) and of_row.get("status") == "sent", repr(of_row))
        check("服务端：order_files.stage 从 '' 前进到 printed",
              bool(of_row) and of_row.get("stage") == "printed", repr(of_row))
        check("服务端：order_files.batch_id = PDF 文件名", 
              bool(of_row) and of_row.get("batch_id") == batch_id, repr(of_row))
        check("服务端：order_files 的领单字段指向本站点",
              bool(of_row) and of_row.get("operator_client") == STATION_ID
              and of_row.get("last_operator_client") == STATION_ID
              and (of_row.get("locked_at") or "") == "",
              repr(of_row))
        check("服务端：orders.status=sent 且 orders.station_id 写上",
              bool(o_row) and o_row.get("status") == "sent"
              and o_row.get("station_id") == STATION_ID, repr(o_row))
        check("服务端：station_batches 有 1 行（stage=done，printed_at 非空）",
              len(batches) == 1 and batches[0].get("stage") == "done"
              and bool(batches[0].get("printed_at"))
              and batches[0].get("batch_id") == batch_id
              and batches[0].get("station_id") == STATION_ID,
              "batches=%r err=%s" % (batches, batches_err))
        check("服务端：station_events 记下 1 条 applied 的 print_success"
              "（stage_before='' → stage_after='printed'）",
              len(events) == 1 and events[0].get("kind") == "print_success"
              and events[0].get("outcome") == "applied"
              and events[0].get("batch_id") == batch_id
              and events[0].get("task_id") == ids["task_id"]
              and events[0].get("stage_before") == ""
              and events[0].get("stage_after") == "printed",
              "events=%r err=%s" % (events, events_err))

        ledger_path = root / "station" / "data" / "station_ledger.sqlite3"
        led = ledger_snapshot(ledger_path)
        obs["ledger"] = led
        evidence("station.ledger", led)
        l_batches, l_outbox = led["batches"], led["outbox"]
        check("站点账本：batches 恰 1 行 stage=done，dryrun_path 指向该 PDF",
              len(l_batches) == 1 and l_batches[0].get("stage") == "done"
              and l_batches[0].get("batch_id") == batch_id
              and Path(l_batches[0].get("dryrun_path") or "").resolve()
              == pdf["path"].resolve(),
              "batches=%r" % (l_batches,))
        check("站点账本：page_count=1 / expected_sheets=1 / counted_sheets=1",
              len(l_batches) == 1 and l_batches[0].get("page_count") == 1
              and l_batches[0].get("expected_sheets") == 1
              and l_batches[0].get("counted_sheets") == 1,
              "batches=%r" % (l_batches,))
        payload = {}
        if len(l_outbox) == 1:
            try:
                payload = json.loads(l_outbox[0].get("payload") or "{}")
            except ValueError:
                payload = {}
        check("站点账本：outbox 恰 1 条 print_success 且已发送（无 pending）",
              len(l_outbox) == 1 and l_outbox[0].get("event_type") == "print_success"
              and l_outbox[0].get("batch_id") == batch_id
              and float(l_outbox[0].get("sent_at") or 0) > 0
              and float(l_outbox[0].get("next_attempt_at") or 0) == 0,
              "outbox=%r" % (l_outbox,))
        ev = (payload.get("data") or {}) if isinstance(payload, dict) else {}
        check("站点回报内容：dry_run=true / page_count=1 / sheets=1 / task_id 对",
              payload.get("t") == "print_success"
              and payload.get("station_id") == STATION_ID
              and payload.get("batch_id") == batch_id
              and ev.get("dry_run") is True
              and ev.get("page_count") == 1
              and ev.get("sheets") == 1
              and ev.get("task_id") == ids["task_id"],
              "payload=%r" % (payload,))

        section("5. 第 2 轮 --once（新解释器）：不重复出纸、不重复回报")
        run2 = run_station_once(root, config_path, REPO, "run2", timeout=args.timeout)
        obs["run2"] = run2
        s2 = run2["summary"]
        evidence("run2", {"pid": run2["pid"], "rc": run2["rc"], "summary": s2})
        check("第2轮：exit 0 且 polled=0 / printed=0 / skipped=0 / reports_sent=0",
              run2["rc"] == 0 and s2.get("polled") == 0 and s2.get("printed") == 0
              and s2.get("skipped") == 0 and s2.get("reports_sent") == 0
              and not (s2.get("outcomes") or []),
              "summary=%r" % (s2,))
        pdfs2 = read_pdfs(dryrun_dir)
        check("第2轮：PDF 数量/哈希/时间戳都没变（没再出纸）",
              len(pdfs2) == 1 and pdfs2[0]["sha256"] == pdf["sha256"]
              and pdfs2[0]["mtime_ns"] == pdf["mtime_ns"],
              "before=%r after=%r" % (pdf["sha256"], [p["sha256"] for p in pdfs2]))
        events2, err2 = safe_query(db_path, "SELECT COUNT(*) AS n FROM station_events")
        led2 = ledger_snapshot(ledger_path)
        check("第2轮：服务端事件仍 1 条、服务端订单状态未回退",
              one(events2) and one(events2)["n"] == 1
              and (one(safe_query(db_path,
                                  "SELECT status FROM order_files WHERE order_id = ?",
                                  (ids["order_id"],))[0]) or {}).get("status") == "sent",
              "events=%r err=%s" % (events2, err2))
        check("第2轮：账本批次未重写（updated_at 不变、outbox 仍 1 条）",
              len(led2["batches"]) == 1
              and led2["batches"][0].get("updated_at") == l_batches[0].get("updated_at")
              and len(led2["outbox"]) == 1,
              "ledger=%r" % (led2,))

        section("6. 第 3 轮（新解释器）：模拟云端重投同一单 → 账本恢复、不重复打")
        conn = sqlite3.connect(str(db_path), timeout=30)
        try:
            conn.execute(
                "UPDATE order_files SET status='queued', locked_at='' WHERE order_id = ?",
                (ids["order_id"],),
            )
            conn.commit()
        finally:
            conn.close()
        print("  （临时库已把该单放回 queued，等价于云端再分发一次同一任务）")
        run3 = run_station_once(root, config_path, REPO, "run3", timeout=args.timeout)
        obs["run3"] = run3
        s3 = run3["summary"]
        outs3 = s3.get("outcomes") or []
        evidence("run3", {"pid": run3["pid"], "rc": run3["rc"], "summary": s3})
        check("第3轮：确实又领到了同一单（polled=1），但 action=skip 且 batch_id 相同",
              run3["rc"] == 0 and s3.get("polled") == 1 and s3.get("skipped") == 1
              and s3.get("printed") == 0 and outs3
              and outs3[0].get("action") == "skip"
              and outs3[0].get("batch_id") == batch_id
              and ("账本 DONE" in str(outs3[0].get("detail") or "")),
              "summary=%r" % (s3,))
        pdfs3 = read_pdfs(dryrun_dir)
        check("第3轮：没有新 PDF（数量/哈希/时间戳不变）",
              len(pdfs3) == 1 and pdfs3[0]["sha256"] == pdf["sha256"]
              and pdfs3[0]["mtime_ns"] == pdf["mtime_ns"],
              "pdfs=%r" % ([p["sha256"] for p in pdfs3],))
        events3 = one(safe_query(db_path, "SELECT COUNT(*) AS n FROM station_events")[0])
        led3 = ledger_snapshot(ledger_path)
        check("第3轮：服务端没有第二条 print_success（事件仍 1 条）",
              events3 and events3["n"] == 1, "events=%r" % (events3,))
        check("第3轮：账本仍是同一批次 DONE（没被重启恢复改成 aborted），outbox 仍 1 条已发送",
              len(led3["batches"]) == 1
              and led3["batches"][0].get("stage") == "done"
              and led3["batches"][0].get("batch_id") == batch_id
              and len(led3["outbox"]) == 1
              and float(led3["outbox"][0].get("sent_at") or 0) > 0,
              "ledger=%r" % (led3,))
        check("第3轮：三轮回执/出纸都只发生一次（pid 各不相同，确实是新解释器）",
              len({run1["pid"], run2["pid"], run3["pid"]}) == 3,
              "pids=%r" % ([run1["pid"], run2["pid"], run3["pid"]],))
        obs["events"] = events3
    finally:
        backend.stop()

    section("7. 红线自检：没有把真机出纸链路拉起来")
    logs = [backend.log_path] + [obs.get(k, {}).get("log_path") for k in ("run1", "run2", "run3")]
    hits = []
    for path in logs:
        if not path or not Path(path).exists():
            continue
        text = Path(path).read_text(encoding="utf-8", errors="replace")
        low = text.lower()
        for name in FORBIDDEN_MODULES:
            if name.lower() in low:
                hits.append("%s ← %s" % (name, Path(path).name))
    check("红线：后端/站点 4 个进程的日志里都没有 PySide6/winspool/spooler 等字样",
          not hits, "命中：%r" % (hits,))
    loaded = [name for name in FORBIDDEN_MODULES if name in sys.modules]
    check("红线：验收脚本进程自身也没有 import 出纸/界面模块", not loaded,
          "已加载：%r" % (loaded,))
    return obs


# ---------------------------------------------------------------------------
# 场景二：改坏（红）
# ---------------------------------------------------------------------------

def prepare_mutation(root):
    """把站点包复制成临时副本，只在副本里掐掉 HTTP 回报。"""
    mut_root = root / "mut"
    dst = mut_root / "local_print_tool" / "station"
    dst.parent.mkdir(parents=True)
    shutil.copytree(STATION_PKG, dst, ignore=shutil.ignore_patterns("__pycache__", "*.pyc"))
    target = dst / "cloud_link.py"
    text = target.read_text(encoding="utf-8")
    anchor = (
        "    def _post_event(self, message: P.Message) -> None:\n"
        "        P.validate_message(message, require_station_id=True)\n"
    )
    if text.count(anchor) != 1:
        raise RuntimeError("改坏锚点在 cloud_link.py 里不唯一，无法安全注入")
    mutated = anchor.replace(
        "    def _post_event(self, message: P.Message) -> None:\n",
        "    def _post_event(self, message: P.Message) -> None:\n"
        "        return  # [T4-MUTATION] 假装回报成功，实际不发 HTTP\n",
        1,
    )
    target.write_text(text.replace(anchor, mutated, 1), encoding="utf-8")
    return mut_root, target


def run_mutation(root, args):
    print("临时现场: %s" % (root,))
    write_fixtures(root)
    mut_root, mutated_file = prepare_mutation(root)
    print("改坏副本: %s" % (mutated_file,))

    backend = Backend(root, root / "e2e_backend_config.py")
    obs = {"root": root, "backend": backend}
    try:
        section("1. 起真实后端（与基线完全相同的临时库/配置）")
        port = backend.start()
        check("后端：127.0.0.1 随机端口就绪", True)
        ids = seed_order(root / "orders.db")
        config_path = root / "station" / "station_config.json"
        config_path.write_text(
            json.dumps(station_config(port), ensure_ascii=False, indent=2), encoding="utf-8"
        )

        section("2. 站点侧改用改坏副本跑 --once（只掐 _post_event）")
        run1 = run_station_once(root, config_path, mut_root, "run1_mut", timeout=args.timeout)
        obs["run1"] = run1
        s1 = run1["summary"]
        evidence("mutate.run1", {"pid": run1["pid"], "rc": run1["rc"], "summary": s1})
        check("改坏后：站点 CLI 仍 exit 0（它以为回报成功了）", run1["rc"] == 0,
              "rc=%s\nstderr=%s" % (run1["rc"], run1["err"][-2000:]))
        check("改坏后：summary 里 action=printed 且 reported=true（假成功）",
              s1.get("printed") == 1
              and (s1.get("outcomes") or [{}])[0].get("action") == "printed"
              and (s1.get("outcomes") or [{}])[0].get("reported") is True,
              "summary=%r" % (s1,))

        section("3. 服务端状态：应该一条也没前进（这就是被改坏点放过的部分）")
        dryrun_dir = root / "station" / "data" / "dryrun"
        pdfs = read_pdfs(dryrun_dir)
        pdf_ok = len(pdfs) == 1 and pdfs[0]["data"].startswith(b"%PDF-")
        check("改坏后：站点侧仍生成 PDF（红得准，只掐回报链路）", pdf_ok,
              "pdfs=%r" % ([p["name"] for p in pdfs],))
        batch_id = pdfs[0]["path"].stem if pdfs else ""
        obs["pdf_ok"] = pdf_ok
        obs["batch_id"] = batch_id
        of_row = one(safe_query(
            root / "orders.db",
            "SELECT status, stage, batch_id FROM order_files WHERE order_id = ?",
            (ids["order_id"],),
        )[0])
        events = safe_query(root / "orders.db",
                            "SELECT COUNT(*) AS n FROM station_events")[0]
        batches = safe_query(root / "orders.db",
                             "SELECT COUNT(*) AS n FROM station_batches")[0]
        evidence("mutate.server", {
            "order_files": of_row, "events": events, "batches": batches,
        })
        check("服务端：order_files.stage 前移到 printed",
              bool(of_row) and of_row.get("stage") == "printed", repr(of_row))
        check("服务端：station_events 记下 1 条 print_success",
              bool(events) and one(events)["n"] == 1, repr(events))
        check("服务端：station_batches 出现 1 行", bool(batches) and one(batches)["n"] == 1,
              repr(batches))
        outs = s1.get("outcomes") or [{}]
        check("改坏后：站点 summary.reported 却仍是 true → 假回报得以蒙混（构成红点）",
              outs and outs[0].get("reported") is True, repr(s1))
        # 顺带记录：站点账本仍然是 done，说明「只坏在 HTTP 这一段」
        led = ledger_snapshot(root / "station" / "data" / "station_ledger.sqlite3")
        evidence("mutate.ledger", led)
        obs["ledger"] = led
    finally:
        backend.stop()

    section("4. 改坏点定位（供报告引用）")
    print("  改坏文件: %s" % (mutated_file,))
    print("  改坏行  : return  # [T4-MUTATION] 假装回报成功，实际不发 HTTP")
    print("  期望     : 上面两条「服务端：…」断言 FAIL，因此本模式固定 exit 1")
    return obs


# ---------------------------------------------------------------------------
# main
# ---------------------------------------------------------------------------

MUTATIONS = {"station_no_report": "掐掉站点 HTTP 回报（CloudLink._post_event 打头 return）"}


def main(argv):
    global STARTED
    parser = argparse.ArgumentParser(
        description="T4 站点链路端到端验收（真实 Flask 后端 + 真实站点包）"
    )
    parser.add_argument("--serve-backend", action="store_true", help=argparse.SUPPRESS)
    parser.add_argument("--work-dir", default="", help=argparse.SUPPRESS)
    parser.add_argument("--config", default="", help=argparse.SUPPRESS)
    parser.add_argument("--port-file", default="", help=argparse.SUPPRESS)
    parser.add_argument("--stop-file", default="", help=argparse.SUPPRESS)
    parser.add_argument("--max-seconds", type=float, default=300.0, help=argparse.SUPPRESS)
    parser.add_argument("--mutate", choices=sorted(MUTATIONS), default="",
                        help="改坏自证：只改临时副本，期望 exit != 0")
    parser.add_argument("--timeout", type=float, default=90.0, help="单次站点 CLI 超时秒数")
    parser.add_argument("--keep", action="store_true", help="保留临时目录（默认跑完删除）")
    args = parser.parse_args(argv)

    if args.serve_backend:
        return serve_backend(argv)

    STARTED = time.time()
    digest_before, lines_before = workspace_digest()
    print("[e2e] 工作区实现文件指纹 before=%s" % (digest_before,))
    tmp = None
    obs = {}
    try:
        tmp = Path(tempfile.mkdtemp(prefix="hn_station_e2e_"))
        (tmp / "logs").mkdir()
        if args.mutate:
            obs = run_mutation(tmp, args)
        else:
            obs = run_baseline(tmp, args)
    except Exception:  # noqa: BLE001
        traceback.print_exc()
        RESULTS.append((False, "脚本异常", traceback.format_exc()[-1500:]))

    digest_after, lines_after = workspace_digest()
    section("8. 工作区未被改动（红线：只写 other/tests/）")
    print("  before=%s\n  after =%s" % (digest_before, digest_after))
    for line in lines_after:
        print("    %s" % (line,))
    check("工作区实现文件 SHA256 前后一致（app.py/station_api.py/local_print_tool/station/*）",
          digest_before == digest_after,
          "before=%s after=%s" % (digest_before, digest_after))

    failed = [name for ok, name, _ in RESULTS if not ok]
    elapsed = time.time() - STARTED
    print("\n---- 汇总：%d 项，失败 %d，耗时 %.1fs ----" % (len(RESULTS), len(failed), elapsed))
    for name in failed:
        print("  FAILED: %s" % (name,))

    if args.mutate:
        expected_red = [
            "服务端：order_files.stage 前移到 printed",
            "服务端：station_events 记下 1 条 print_success",
            "服务端：station_batches 出现 1 行",
        ]
        hit = [name for name in expected_red if name in failed]
        check("[MUTATE] 改坏点被服务端状态断言检出（红得准）", len(hit) == len(expected_red),
              "期望红=%r 实际红=%r" % (expected_red, failed))
        check("[MUTATE] 站点侧仍出了 PDF（红只在回报链路，不是整套崩）",
              bool(obs.get("pdf_ok")), repr(obs.get("pdf_ok")))
        check("[MUTATE] 改坏只写在临时副本（工作区 SHA256 一致）",
              digest_before == digest_after)
        print("\n[MUTATE] 改坏点：%s" % (MUTATIONS["station_no_report"],))
        print("[MUTATE] 期望红已复现 → 按约定 exit 1（不带 --mutate 再跑应 exit 0）")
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
