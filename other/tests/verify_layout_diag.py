# -*- coding: utf-8 -*-
"""验收脚本 · 布局取证（layout_diag）在开机自启路径上的接线与安全性

需求（2026-12-01）：用户现场「开机自启 + 后台静默 → 首次从托盘恢复，窗口渲染错乱」。
本轮不改渲染逻辑，先加**只读**取证：启动完成 / 收进托盘 / 恢复前 / 恢复后（立即、+0ms、
+800ms）各记一次窗口、屏幕、DPI、主题与关键子控件几何，写日志供下次复现定位。

本脚本钉住六件事：
1. 默认不启用（进程参数没有 --start-minimized、环境变量也没设）⇒ snapshot() 恒返回 None，
   不产生任何日志 —— 普通启动零开销。
2. HN_LAYOUT_DIAG=1 可强制启用；启用后快照含 window / own_screen / screens / env / children，
   且窗口几何、DPR、屏幕可用区都在。
3. 传入非 QWidget（或控件已被销毁）时只记 warning，绝不抛异常 —— 诊断不能拖垮打印。
4. `main.py` 的接线：`--start-minimized` 分支在 `_minimize_to_tray()` 之后、`show()` 之后
   各调一次快照，且快照模块在 MainWindow 构造之后才导入（不影响启动）。
5. `gui.py` 的接线：`_minimize_to_tray()` 末尾有一次「转入托盘」；`_restore_from_tray()`
   里「恢复前 / 恢复后·立即 / +0ms / +800ms」四次都在 raise/activate 之后不阻塞。
6. 两个文件都能通过 py_compile（防止只改了一处引号）。

    python other/tests/verify_layout_diag.py     # exit 0 = 全绿
"""
import ast
import io
import logging
import os
import py_compile
import sys
import tempfile

sys.stdout = io.TextIOWrapper(sys.stdout.buffer, encoding="utf-8", errors="replace",
                              line_buffering=True)

REPO = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
LOCAL_TOOL = os.path.join(REPO, "local_print_tool")
sys.path.insert(0, LOCAL_TOOL)

PASS = 0
FAIL = 0


def ok(cond, label, detail=""):
    global PASS, FAIL
    if cond:
        PASS += 1
        print(f"  PASS {label}")
    else:
        FAIL += 1
        print(f"  FAIL {label}  {detail}")


class _Capture(logging.Handler):
    def __init__(self):
        super().__init__()
        self.lines = []

    def emit(self, record):
        self.lines.append(record.getMessage())


def main():
    print("== 1. 默认关闭 ==")
    saved_argv = list(sys.argv)
    sys.argv = ["main.py"]
    os.environ.pop("HN_LAYOUT_DIAG", None)
    import layout_diag
    layout_diag._ENABLED = None
    ok(layout_diag.enabled() is False, "无 --start-minimized 且无环境变量 ⇒ 不启用")
    ok(layout_diag.snapshot(None, "x") is None, "禁用时 snapshot 返回 None")

    print("== 2. 启用后快照内容 ==")
    os.environ["HN_LAYOUT_DIAG"] = "1"
    layout_diag._ENABLED = None
    ok(layout_diag.enabled() is True, "HN_LAYOUT_DIAG=1 ⇒ 强制启用")
    os.environ.setdefault("QT_QPA_PLATFORM", "offscreen")
    from PySide6.QtWidgets import QApplication, QMainWindow, QTableWidget, QLabel, QPushButton
    app = QApplication.instance() or QApplication([])
    win = QMainWindow()
    win.resize(1100, 740)
    win._table = QTableWidget(3, 8, win)
    win._blank_rate_label = QLabel("空白页率 0%", win)
    win._btn_start = QPushButton("开始打印", win)
    win._tabs = QTableWidget(0, 1, win)   # 只要 count() 可用即可
    cap = _Capture()
    layout_diag.logger.addHandler(cap)
    layout_diag.logger.setLevel(logging.INFO)
    try:
        data = layout_diag.snapshot(win, "恢复前")
        ok(isinstance(data, dict) and data.get("tag") == "恢复前", "返回 dict 且带 tag")
        w = data.get("window") or {}
        ok(w.get("geometry") and w["geometry"][2] >= 1000, "窗口 geometry 被记录", str(w.get("geometry")))
        ok(w.get("dpr") is not None, "devicePixelRatio 被记录", str(w.get("dpr")))
        ok((data.get("own_screen") or {}).get("available"), "所在屏幕 availableGeometry 有值")
        ok(isinstance(data.get("screens"), list) and data["screens"], "多屏列表非空")
        ch = data.get("children") or {}
        ok(set(ch) >= {"_table", "_blank_rate_label", "_btn_start", "_tabs"},
           "关键子控件几何全部在快照里", str(sorted(ch)))
        ok(any("布局快照[恢复前]" in ln for ln in cap.lines), "日志行可被日志系统拿到")
        ok("class" in (w or {}) and w.get("class") == "QMainWindow", "窗口类名正确")
    finally:
        layout_diag.logger.removeHandler(cap)

    print("== 3. 异常安全 ==")
    try:
        r = layout_diag.snapshot(object(), "垃圾对象")
        ok(r is None or isinstance(r, dict), "非 QWidget 不抛异常（返回 None 或残缺 dict）")
    except Exception as e:
        ok(False, "非 QWidget 不抛异常", repr(e))
    try:
        layout_diag.snapshot("not a widget", "字符串")
        ok(True, "传字符串不抛异常")
    except Exception as e:
        ok(False, "传字符串不抛异常", repr(e))

    print("== 4. main.py 接线 ==")
    main_src = open(os.path.join(LOCAL_TOOL, "main.py"), encoding="utf-8").read()
    tree = ast.parse(main_src)
    # 快照只应在 MainWindow 构造之后 import（前面没有 layout_diag）
    ok("from layout_diag import snapshot as _layout_snapshot" in main_src,
       "导入 snapshot 的别名")
    ok(main_src.index("window = MainWindow(") < main_src.index("from layout_diag import snapshot"),
       "快照导入在窗口构造之后")
    idx_min = main_src.index("window._minimize_to_tray()")
    idx_tray_snap = main_src.index('_layout_snapshot(window, "收进托盘·从未 show")')
    ok(idx_min < idx_tray_snap < main_src.index("以 --start-minimized 启动"),
       "收进托盘后、日志前记录快照")
    idx_show_ok = main_src.index('_layout_snapshot(window, "直接 show")')
    ok(idx_show_ok > main_src.index("window.show()"), "直接显示路径 show 之后记录")
    ok('_layout_snapshot(window, "启动完成·show 之前")' in main_src, "构造完成即记录一次")

    print("== 5. gui.py 接线 ==")
    sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
    from _source_loader import read_gui_tree_text  # noqa: E402
    gui_src = read_gui_tree_text().replace("_GUI.", "")
    seg = gui_src[gui_src.index("def _minimize_to_tray(self):"):][:1500]
    ok('_diag(self, "转入托盘")' in seg, "_minimize_to_tray 末尾取证")
    seg2 = gui_src[gui_src.index("def _restore_from_tray(self):"):][:3000]
    for tag in ("恢复前", "恢复后·立即", "恢复后·下一轮事件", "恢复后·+800ms"):
        ok(f'"{tag}"' in seg2, f"_restore_from_tray 含「{tag}」")
    ok('_diag_later("恢复后·下一轮事件")' in seg2 and '_diag_later("恢复后·+800ms")' in seg2,
       "延迟快照走 _diag_later（自毁窗口不抛异常）")
    ok("QTimer.singleShot(0" in seg2 and "QTimer.singleShot(800" in seg2, "延迟快照用 QTimer")
    ok(seg2.index("activateWindow()") < seg2.index('_diag(self, "恢复后·立即")'),
       "恢复后才记录「恢复后·立即」")
    # 快照必须包在 try 里（托盘/退出路径都要能继续）
    ok(seg2.count("except Exception") >= 2, "恢复路径的取证有异常兜底")

    print("== 6. 语法 ==")
    for fn in ("layout_diag.py", "main.py", "gui.py"):
        p = os.path.join(LOCAL_TOOL, fn)
        try:
            py_compile.compile(p, cfile=os.path.join(tempfile.mkdtemp(), fn + "c"),
                               doraise=True)
            ok(True, f"{fn} 可编译")
        except Exception as e:
            ok(False, f"{fn} 可编译", repr(e))

    sys.argv = saved_argv
    print(f"\n== 结果：PASS {PASS} / FAIL {FAIL} ==")
    return 0 if FAIL == 0 else 1


if __name__ == "__main__":
    sys.exit(main())
