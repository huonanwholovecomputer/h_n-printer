# -*- coding: utf-8 -*-
"""云端「重新签发本机 token」卡在「⏳ 正在签发…」的验收（2026-12-02 现场）。

现场：设置 → 云端 → 点「🔑 重新签发本机 token」，沙漏文案一直不结束、按钮一直灰。
根因不是网络卡住：后台线程拿到结果后用 ``QTimer.singleShot(0, _done)`` 把回调
排回 GUI，而 ``threading.Thread`` 没有 Qt 事件循环 ⇒ 回调永远不会执行。
信号 ``Signal.emit`` 才是线程安全的回程通道。

本脚本钉四件事：
  ① 签发/接单提示的结果一律经 Signal 回 GUI，worker 里不许再出现 QTimer.singleShot；
  ② 签发结果在回来之前就把 token 落盘（明文只返回一次，窗口关掉也不能丢）；
  ③ 死掉的本机 token 不能再把「重新签发」堵死（401/403 时用全局 token 重试一次）；
  ④ 全仓审计：凡是 threading.Thread(target=...) 指到的函数，都不许用 QTimer.singleShot。

退出码 0 = 全绿。
"""
from __future__ import annotations

import ast
import os
import sys
import threading
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
GUI = ROOT / "local_print_tool" / "gui.py"
CC = ROOT / "local_print_tool" / "cloud_client.py"

FAILS: list[str] = []


def chk(name: str, ok: bool, detail: str = "") -> None:
    print(f"{'PASS' if ok else 'FAIL'}  {name}" + (f"    [{detail}]" if detail and not ok else ""))
    if not ok:
        FAILS.append(name)


def _seg(src: str, node) -> str:
    try:
        return ast.get_source_segment(src, node) or ""
    except Exception:
        return ""


def _has_singleshot(fn_node) -> bool:
    """函数体里是否**真的调用**了 QTimer.singleShot。

    只认 AST 里的调用，不认注释/文档字符串 —— 改动的注释里常会提到
    ``QTimer.singleShot``（说明历史 bug），那是文字不是行为。
    """
    if fn_node is None:
        return False
    for n in ast.walk(fn_node):
        if isinstance(n, ast.Call):
            f = n.func
            if (isinstance(f, ast.Attribute) and f.attr == "singleShot"
                    and isinstance(f.value, ast.Name) and f.value.id == "QTimer"):
                return True
    return False


def _cls(tree, name):
    for n in ast.walk(tree):
        if isinstance(n, ast.ClassDef) and n.name == name:
            return n
    return None


def _method(cls, name):
    if cls is None:
        return None
    for n in cls.body:
        if isinstance(n, (ast.FunctionDef, ast.AsyncFunctionDef)) and n.name == name:
            return n
    return None


def _signal_assigns(cls) -> dict[str, str]:
    out: dict[str, str] = {}
    if cls is None:
        return out
    for n in cls.body:
        if isinstance(n, ast.Assign) and isinstance(n.value, ast.Call):
            fn = n.value.func
            is_signal = ((isinstance(fn, ast.Name) and fn.id == "Signal")
                         or (isinstance(fn, ast.Attribute) and fn.attr == "Signal"))
            if is_signal:
                for t in n.targets:
                    if isinstance(t, ast.Name):
                        out[t.id] = ast.unparse(n.value).replace("_GUI.", "")
    return out


def main() -> int:
    sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
    from _source_loader import read_gui_tree_text  # noqa: E402
    gui_src = read_gui_tree_text()
    cc_src = CC.read_text(encoding="utf-8")
    gui_tree = ast.parse(gui_src)
    page = _cls(gui_tree, "CloudSettingsPage")

    print("== A. 回程通道：签发结果 / 接单提示都走 Signal ==")
    sigs = _signal_assigns(page)
    chk("A1 CloudSettingsPage 有 token_issued 信号", "token_issued" in sigs, str(sigs))
    chk("A2 token_issued 带 (token, scopes, error) 三参数",
        sigs.get("token_issued", "").replace(" ", "") == "Signal(str,list,str)",
        sigs.get("token_issued", ""))
    chk("A3 CloudSettingsPage 有 claim_hint_ready 信号",
        sigs.get("claim_hint_ready", "").replace(" ", "") == "Signal(object)",
        sigs.get("claim_hint_ready", ""))

    init_node = _method(page, "__init__")
    init_src = _seg(gui_src, init_node)
    chk("A4 __init__ 把 token_issued 接到槽", "self.token_issued.connect(" in init_src)
    chk("A5 __init__ 把 claim_hint_ready 接到槽", "self.claim_hint_ready.connect(" in init_src)

    issue_src = _seg(gui_src, _method(page, "_issue_device_token"))
    chk("A6 签发 worker 里没有 QTimer.singleShot",
        not _has_singleshot(_method(page, "_issue_device_token")),
        "worker 线程没有 Qt 事件循环，回调会被丢掉")
    chk("A7 签发结果经信号回 GUI", "self.token_issued.emit(" in issue_src)

    slot_src = _seg(gui_src, _method(page, "_on_device_token_issued"))
    chk("A8 有 _on_device_token_issued 槽", bool(slot_src))
    chk("A9 槽里先恢复按钮（失败/关闭窗口后不能永久灰着）",
        "self.issue_btn.setEnabled(True)" in slot_src)
    chk("A10 成功路径切换 client.device_token 并重连",
        "client.device_token = tok" in slot_src and "client.stop()" in slot_src
        and "client.start()" in slot_src)

    claim_src = _seg(gui_src, _method(page, "_refresh_claim_hint"))
    chk("A11 接单提示 worker 里没有 QTimer.singleShot",
        not _has_singleshot(_method(page, "_refresh_claim_hint")))
    chk("A12 接单提示经信号回 GUI", "self.claim_hint_ready.emit(" in claim_src)
    hint_slot = _seg(gui_src, _method(page, "_on_claim_hint_ready"))
    chk("A13 接单提示槽回填缓存并刷新文案",
        "_cloud_printer_state_cache" in hint_slot and "_fill_claim_hint()" in hint_slot)

    print("\n== B. token 明文只返回一次：先落盘，再通知界面 ==")
    save_at = issue_src.find("self._win._save_config(sync_ui=False)")
    emit_at = issue_src.find("self.token_issued.emit(")
    chk("B1 worker 里先通过统一保存入口写 token", save_at >= 0, issue_src[:200])
    chk("B2 落盘发生在 emit 之前（窗口关掉也不丢）", 0 <= save_at < emit_at,
        f"save@{save_at} emit@{emit_at}")

    print("\n== C. 死 token 不再堵死「重新签发」 ==")
    cc_tree = ast.parse(cc_src)
    cc_cls = _cls(cc_tree, "CloudClient")
    req_src = _seg(cc_src, _method(cc_cls, "request_device_token"))
    chk("C1 401/403 且在用本机 token 时重试",
        "(401, 403)" in req_src and "self.device_token" in req_src)
    chk("C2 重试用的是全局迁移 token（有 admin scope）", "_post(self.token)" in req_src)
    chk("C3 auth_token 回退口径没被改坏（既有验收钉住的锚点）",
        "return auth_headers(self.auth_token)" in cc_src)

    print("\n== D. 全仓审计：threading.Thread 的目标函数不许用 QTimer.singleShot ==")
    parent: dict = {}
    for n in ast.walk(gui_tree):
        for c in ast.iter_child_nodes(n):
            parent[c] = n

    def _enclosing(node, kinds):
        cur = parent.get(node)
        while cur is not None and not isinstance(cur, kinds):
            cur = parent.get(cur)
        return cur

    module_funcs: dict[str, list] = {}
    for n in gui_tree.body:
        if isinstance(n, (ast.FunctionDef, ast.AsyncFunctionDef)):
            module_funcs.setdefault(n.name, []).append(n)

    bad: list[str] = []
    seen: set = set()
    for n in ast.walk(gui_tree):
        if not isinstance(n, ast.Call):
            continue
        fn = n.func
        if not (isinstance(fn, ast.Attribute) and fn.attr == "Thread"):
            continue
        target = next((kw.value for kw in n.keywords if kw.arg == "target"), None)
        if target is None:
            continue
        encl_fn = _enclosing(n, (ast.FunctionDef, ast.AsyncFunctionDef))
        encl_cls = _enclosing(n, (ast.ClassDef,))
        cands: list = []
        label = ""
        if (isinstance(target, ast.Attribute) and isinstance(target.value, ast.Name)
                and target.value.id == "self"):
            label = f"self.{target.attr}"
            m = _method(encl_cls, target.attr)
            cands = [m] if m is not None else []
        elif isinstance(target, ast.Name):
            label = target.id
            if encl_fn is not None:
                cands = [d for d in getattr(encl_fn, "body", [])
                         if isinstance(d, (ast.FunctionDef, ast.AsyncFunctionDef))
                         and d.name == label]
            if not cands:
                cands = module_funcs.get(label, [])
        for c in cands:
            key = (id(c), label)
            if key in seen:
                continue
            seen.add(key)
            if _has_singleshot(c):
                bad.append(f"{label}@L{c.lineno}")
    chk("D1 没有线程目标函数依赖 QTimer.singleShot", not bad, ", ".join(bad))

    print("\n== E. Qt 行为探针：跨线程只能靠信号（off-screen） ==")
    try:
        os.environ.setdefault("QT_QPA_PLATFORM", "offscreen")
        from PySide6.QtCore import QObject, QEventLoop, QTimer, Slot, Signal  # noqa: F401
        from PySide6.QtWidgets import QApplication

        app = QApplication.instance() or QApplication([])

        class _Sender(QObject):
            sig = Signal(str)

        class _Sink(QObject):
            def __init__(self):
                super().__init__()
                self.got: list[str] = []

            @Slot(str)
            def take(self, v: str) -> None:
                self.got.append(v)

        s = _Sender()
        sink = _Sink()
        s.sig.connect(sink.take)
        t = threading.Thread(target=lambda: s.sig.emit("hi"), daemon=True)
        t.start()
        t.join(2.0)
        loop = QEventLoop()
        QTimer.singleShot(200, loop.quit)
        loop.exec()
        chk("E1 普通线程 emit 的信号能回到 GUI 线程", sink.got == ["hi"], str(sink.got))

        # 说明用（不判红）：同一个线程里 QTimer.singleShot 排的回调收不到
        single_hit: list[int] = []
        threading.Thread(
            target=lambda: QTimer.singleShot(0, lambda: single_hit.append(1)),
            daemon=True).start()
        loop2 = QEventLoop()
        QTimer.singleShot(200, loop2.quit)
        loop2.exec()
        print(f"INFO  worker 线程里的 QTimer.singleShot 回调是否执行：{bool(single_hit)}"
              "（False = 现场根因）")
    except Exception as e:          # noqa: BLE001
        print(f"SKIP   Qt 探针不可用：{e}")

    print("\n== F. 运行态：点「重新签发」能自己结束沙漏（off-screen） ==")
    try:
        import shutil
        import tempfile
        import time as _time
        import types

        sys.path.insert(0, str(ROOT / "local_print_tool"))
        from PySide6.QtWidgets import QApplication
        import gui as _gui
        from printer_config import PrinterConfig

        app = QApplication.instance() or QApplication([])

        class _Client:
            def __init__(self):
                self.device_token = ""
                self.take_orders = False
                self.stopped = 0
                self.started = 0
                self.fail = False

            def is_connected(self):
                return True

            def get_printer_devices(self):
                return {"devices": [{"is_active": False}]}

            def request_device_token(self, scopes=None, label=""):
                _time.sleep(0.05)
                if self.fail:
                    raise RuntimeError("模拟 403 token 无效")
                return "NEWTOK", ["print", "admin"]

            def stop(self):
                self.stopped += 1

            def start(self):
                self.started += 1

        tmp = tempfile.mkdtemp(prefix="hn_tokui_")
        try:
            cfg = PrinterConfig()
            cfg.cloud_enabled = True
            client = _Client()
            cfg_path = os.path.join(tmp, "print_config.json")

            def _save_cfg(sync_ui=None):
                cfg.save(cfg_path)
                return True

            win = types.SimpleNamespace(
                _theme_manager=None, _config=cfg, _cloud_client=client,
                _cloud_printer_state_cache={},
                _config_path=cfg_path, _save_config=_save_cfg)
            page = _gui.CloudSettingsPage(win)
            app.processEvents()

            page._issue_device_token()
            deadline = _time.time() + 3.0
            while _time.time() < deadline and not page.device_tok_label.text().startswith("✅"):
                app.processEvents()
                _time.sleep(0.02)
            txt = page.device_tok_label.text()
            chk("F1 成功后沙漏被结果替换", txt.startswith("✅"), txt)
            chk("F2 新 token 切到 client.device_token", client.device_token == "NEWTOK")
            chk("F3 按钮恢复可点", page.issue_btn.isEnabled())
            chk("F4 触发一次重连", client.stopped == 1 and client.started == 1,
                f"stop={client.stopped} start={client.started}")
            try:
                saved = Path(win._config_path).read_text(encoding="utf-8")
            except OSError:
                saved = ""
            chk("F5 token 已落盘（明文只此一次，不能丢）", "NEWTOK" in saved)

            client.fail = True
            page._issue_device_token()
            deadline = _time.time() + 3.0
            while _time.time() < deadline and not page.device_tok_label.text().startswith("❌"):
                app.processEvents()
                _time.sleep(0.02)
            t2 = page.device_tok_label.text()
            chk("F6 失败也必须结束沙漏并给出原因", t2.startswith("❌"), t2)
            chk("F7 失败后按钮同样恢复", page.issue_btn.isEnabled())
        finally:
            shutil.rmtree(tmp, ignore_errors=True)
    except Exception as e:          # noqa: BLE001
        print(f"SKIP  运行态探针不可用：{e}")

    print()
    if FAILS:
        print(f"结果：失败 {len(FAILS)} 项 → {FAILS}")
        return 1
    print("结果：全部通过")
    return 0


if __name__ == "__main__":
    sys.exit(main())
