# -*- coding: utf-8 -*-
"""验收 · 设备 token 签发：先经统一保存入口落盘，再回主线程切换（2026-12-28 Y12）

背景：旧实现 worker 线程直接 `config.save(path)`，绕过 MainWindow._save_config 的
_config_save_lock，可与主线程保存并发、把已轮换的新 token 写回旧值；服务端签发即让旧
token 失效，重启后就会鉴权失败。

最终口径（兼顾旧事故“窗口关掉也不丢”）：
  · worker 拿到新 token 后，先 `config.cloud_device_token = tok`，
    再调用 `MainWindow._save_config(sync_ui=False)`（唯一入口、内部持锁、不读 QWidget）；
  · 保存成功/失败后才 `token_issued.emit(...)`；主线程槽只做 UI 提示、切 client.device_token
    与重连，不再二次落盘；
  · 无 token 时不保存、不重连，只报错。
Run: python other/tests/verify_device_token_save_lock.py  (exit 0 = pass)
"""
from __future__ import annotations

import ast
import io
import os
import shutil
import sys
import tempfile
import threading
import time
from pathlib import Path

sys.stdout = io.TextIOWrapper(sys.stdout.buffer, encoding="utf-8", errors="replace",
                              line_buffering=True)

REPO = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
LOCAL_TOOL = os.path.join(REPO, "local_print_tool")
SANDBOX = tempfile.mkdtemp(prefix="hn_devtok_save_")
os.environ["APPDATA"] = SANDBOX
os.environ.setdefault("QT_QPA_PLATFORM", "offscreen")
sys.path.insert(0, LOCAL_TOOL)

from PySide6.QtWidgets import QApplication  # noqa: E402

app = QApplication.instance() or QApplication([])

import gui  # noqa: E402
from ui.settings import settings_pages  # noqa: E402

FAILED: list[str] = []
PASSED = 0


def check(name: str, cond: bool, detail: str = "") -> None:
    global PASSED
    if cond:
        PASSED += 1
    else:
        FAILED.append(name + (("  <- " + detail) if detail else ""))
        print("FAILED:", name, detail, flush=True)


def _method_source(src: str, cls_name: str, method_name: str) -> str:
    tree = ast.parse(src)
    for node in ast.walk(tree):
        if isinstance(node, ast.ClassDef) and node.name == cls_name:
            for sub in node.body:
                if isinstance(sub, (ast.FunctionDef, ast.AsyncFunctionDef)) and sub.name == method_name:
                    return ast.get_source_segment(src, sub) or ""
    return ""


# ---------------------------------------------------------------- static AST
src_path = Path(LOCAL_TOOL) / "ui" / "settings" / "settings_pages.py"
src = src_path.read_text(encoding="utf-8")
issue_src = _method_source(src, "CloudSettingsPage", "_issue_device_token")
slot_src = _method_source(src, "CloudSettingsPage", "_on_device_token_issued")
check("found _issue_device_token and _on_device_token_issued",
      bool(issue_src) and bool(slot_src))

issue_tree = ast.parse(issue_src)
save_calls = []
direct_save = []
assign_token = []
for n in ast.walk(issue_tree):
    if isinstance(n, ast.Call) and isinstance(n.func, ast.Attribute):
        if n.func.attr == "_save_config":
            sync_ui = None
            for kw in n.keywords:
                if kw.arg == "sync_ui":
                    try:
                        sync_ui = ast.literal_eval(kw.value)
                    except Exception:
                        sync_ui = "non-literal"
            save_calls.append(sync_ui)
        if n.func.attr == "save" and isinstance(n.func.value, ast.Attribute) \
                and n.func.value.attr == "_config":
            direct_save.append(n)
    if isinstance(n, ast.Assign):
        for t in ast.walk(n):
            if isinstance(t, ast.Attribute) and t.attr == "cloud_device_token":
                assign_token.append(n)
check("_issue_device_token saves via unified entry with sync_ui=False",
      any(v is False for v in save_calls), repr(save_calls))
check("_issue_device_token does not call PrinterConfig.save directly", not direct_save)
check("_issue_device_token assigns cloud_device_token in worker", bool(assign_token))
emit_calls = [n for n in ast.walk(issue_tree)
              if isinstance(n, ast.Call) and isinstance(n.func, ast.Attribute)
              and n.func.attr == "emit"
              and isinstance(n.func.value, ast.Attribute)
              and n.func.value.attr == "token_issued"]
check("_issue_device_token emits token_issued once", len(emit_calls) == 1)
save_at = issue_src.find("self._win._save_config(sync_ui=False)")
emit_at = issue_src.find("self.token_issued.emit(")
check("save happens before emit (window may close without losing token)",
      0 <= save_at < emit_at, f"save@{save_at} emit@{emit_at}")

slot_tree = ast.parse(slot_src)
slot_save = [n for n in ast.walk(slot_tree)
             if isinstance(n, ast.Call) and isinstance(n.func, ast.Attribute)
             and n.func.attr in ("save", "_save_config")]
check("_on_device_token_issued does not save again", not slot_save)


# ---------------------------------------------------------------- behavior
class _StubClient:
    def __init__(self, tok="new-tok", scopes=("print", "admin"), error=None):
        self.device_token = "old-tok"
        self.take_orders = False
        self._tok = tok
        self._scopes = list(scopes)
        self._error = error
        self.block = False
        self.entered = threading.Event()
        self.release = threading.Event()
        self.request_threads = []
        self.stop_calls = 0
        self.start_calls = 0

    def is_connected(self):
        return False

    def request_device_token(self, scopes=None):
        self.request_threads.append(threading.current_thread())
        if self.block:
            self.entered.set()
            self.release.wait(5.0)
        if self._error:
            raise RuntimeError(self._error)
        return self._tok, list(self._scopes)

    def stop(self):
        self.stop_calls += 1

    def start(self):
        self.start_calls += 1


class _StubWin:
    def __init__(self, client):
        self._config = gui.PrinterConfig()
        self._config.cloud_device_token = "old-tok"
        self._config_path = os.path.join(SANDBOX, "print_config.json")
        self._cloud_client = client
        self._theme_manager = None
        self._cloud_printer_state_cache = {}
        self.save_calls = []
        self.save_threads = []
        self.fail_save = False
        self.raise_save = False

    def _save_config(self, sync_ui=None):
        self.save_calls.append(sync_ui)
        self.save_threads.append(threading.current_thread())
        if self.raise_save:
            raise OSError("disk full")
        if self.fail_save:
            return False
        self._config.save(self._config_path)
        return True


def pump_until(pred, timeout=3.0):
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        app.processEvents()
        if pred():
            return True
        time.sleep(0.01)
    app.processEvents()
    return bool(pred())


main_thread = threading.main_thread()

client = _StubClient()
win = _StubWin(client)
page = settings_pages.CloudSettingsPage(win)
check("token request button enabled with cloud client", page.issue_btn.isEnabled())

client.block = True
page._issue_device_token()
check("background request started", client.entered.wait(3.0))
check("request runs off the GUI thread",
      bool(client.request_threads) and client.request_threads[0] is not main_thread)
check("button disabled while request is in flight", not page.issue_btn.isEnabled())
check("worker has not touched saved config token while in flight",
      win._config.cloud_device_token == "old-tok")
check("no save while request still in flight", win.save_calls == [])

client.release.set()
ok = pump_until(lambda: bool(win.save_calls)
                and win._config.cloud_device_token == "new-tok"
                and client.device_token == "new-tok" and client.start_calls == 1)
check("worker persisted token via unified entry", ok,
      f"saves={win.save_calls!r} token={win._config.cloud_device_token!r}")
check("save used unified entry with sync_ui=False", win.save_calls == [False],
      repr(win.save_calls))
check("save ran on the background request thread, not main",
      bool(win.save_threads) and win.save_threads[0] is client.request_threads[0]
      and win.save_threads[0] is not main_thread, repr(win.save_threads))
check("token stored in config and disk",
      win._config.cloud_device_token == "new-tok"
      and gui.PrinterConfig.load(win._config_path).cloud_device_token == "new-tok")
check("client switched token and reconnected",
      client.device_token == "new-tok" and client.stop_calls == 1 and client.start_calls == 1)
check("button re-enabled and status updated",
      page.issue_btn.isEnabled() and bool(page.device_tok_label.text()))

# Save failure (returns False): worker still reports warning, main switches/reconnects.
client2 = _StubClient(tok="tok-fail")
win2 = _StubWin(client2)
win2.fail_save = True
page2 = settings_pages.CloudSettingsPage(win2)
page2._issue_device_token()
pump_until(lambda: bool(win2.save_calls) and client2.stop_calls >= 1)
check("save failure uses unified entry", win2.save_calls == [False], repr(win2.save_calls))
check("save failure still switches in-memory token/client",
      win2._config.cloud_device_token == "tok-fail"
      and client2.device_token == "tok-fail"
      and client2.stop_calls == 1 and client2.start_calls == 1)
pump_until(lambda: page2.issue_btn.isEnabled())
check("save failure leaves button enabled and warning status",
      page2.issue_btn.isEnabled() and bool(page2.device_tok_label.text())
      and not page2.device_tok_label.text().startswith("✅"))

# Save exception: caught in worker, still switches/reconnects.
client3 = _StubClient(tok="tok-raise")
win3 = _StubWin(client3)
win3.raise_save = True
page3 = settings_pages.CloudSettingsPage(win3)
page3._issue_device_token()
pump_until(lambda: bool(win3.save_calls) and client3.stop_calls >= 1)
check("save exception uses unified entry and does not escape",
      win3.save_calls == [False] and page3.issue_btn.isEnabled()
      and client3.device_token == "tok-raise"
      and client3.stop_calls == 1 and client3.start_calls == 1)

# No token: do not save, do not reconnect, surface error.
client4 = _StubClient(tok="")
win4 = _StubWin(client4)
page4 = settings_pages.CloudSettingsPage(win4)
page4._issue_device_token()
pump_until(lambda: page4.issue_btn.isEnabled())
check("failed issue does not save or reconnect",
      win4.save_calls == [] and client4.stop_calls == 0 and client4.start_calls == 0)
check("failed issue leaves button enabled and an error status",
      page4.issue_btn.isEnabled() and bool(page4.device_tok_label.text()))

for p in (page, page2, page3, page4):
    try:
        p.deleteLater()
    except Exception:
        pass
app.processEvents()
shutil.rmtree(SANDBOX, ignore_errors=True)

print()
print("PASSED =", PASSED, " FAILED =", len(FAILED))
if FAILED:
    for f in FAILED:
        print(" -", f)
    sys.exit(1)
sys.exit(0)
