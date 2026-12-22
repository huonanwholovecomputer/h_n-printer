# -*- coding: utf-8 -*-
"""验收脚本 · 空启动（--start-minimized）时**不许按未排版控件的高度定尺寸**

现场（2026-12-01 18:18，v4.8.0 开机自启）：托盘恢复后主窗画面错乱 —— 顶栏「打印机」一行
还在，但「单面/双面/DPI」整行被拖到下方 268px 处，中间夹一串 40x240 的黑条，表格被压成
62px 高，右侧面板截断，且怎么点都不自愈。日志里「恢复后」的窗口 size_hint 从 1122 涨到
2015（最小高度 465 → 1358，+893）。

根因（本脚本钉住的那一条）：
`_setup_top_bar()` 里 `QTimer.singleShot(0, _normalize_spin_heights)` 拿
`self._printer_combo.height()` 去 `setFixedHeight` 四个小下拉框（DPI / 派送 / 优先级 / 首页）。
正常启动时那一刻窗口已经 show 并排版，量到 29px；但 `--start-minimized` 路径（main.py：
构造 → 直接收进托盘，从未 show）里事件循环一起来就执行，此时 `height()` 还是 QWidget 的
默认 640x480 里的 **480**，于是四个下拉框被永久钉成 480 高：
  +442（第一行 480-38）+451（第二行 480-29）= +893  ← 与日志里 +893px 完全吻合
整个 pane 的最小高度从 350 涨到 1243，装不进 720 高的窗口 ⇒ 表格被挤压、顶栏错位、
屏幕上出现 480 高的黑条（就是那几个下拉框）。fixed 高度不可逆，所以永不自愈。

判据：
1. 静态：`_normalize_input_heights()` 存在、带 `isVisible()` / `sizeHint()` 兜底、
   200px 上限，且**不再**出现 `combo_h = self._printer_combo.height()` 这种盲采信；
   `showEvent` 里补一次校正（静默启动 → 恢复后与直接启动外观一致）。
2. 行为（真 MainWindow + offscreen）：构造后**不 show**，让 singleShot(0) 在「未排版」
   状态下执行 —— 四个下拉框的固定高度必须仍是 29 级别（<=60），窗口最小高度不得被顶爆；
   show() 之后表格高度正常、四个下拉框与打印机下拉框等高。

    python other/tests/verify_startup_hidden_layout.py     # exit 0 = 全绿
"""
import io
import os
import sys
import tempfile

sys.stdout = io.TextIOWrapper(sys.stdout.buffer, encoding="utf-8", errors="replace",
                              line_buffering=True)

REPO = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
LOCAL_TOOL = os.path.join(REPO, "local_print_tool")

_SANDBOX = tempfile.mkdtemp(prefix="hn_hiddenstart_")
os.environ["APPDATA"] = _SANDBOX
os.environ.setdefault("QT_QPA_PLATFORM", "offscreen")
sys.path.insert(0, LOCAL_TOOL)
os.chdir(LOCAL_TOOL)

PASS = 0
FAIL = 0


def check(label, cond, detail=""):
    global PASS, FAIL
    if cond:
        PASS += 1
        print(f"[PASS] {label}")
    else:
        FAIL += 1
        print(f"[FAIL] {label}  --  {detail}")


sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from _source_loader import read_gui_tree_text  # noqa: E402
SRC = read_gui_tree_text().replace("_GUI.", "")

print("\n① 静态接线：量高度必须先确认「已排版」")
check("`_normalize_input_heights()` 独立成方法（可被 showEvent 复用）",
      "def _normalize_input_heights(self, attempt: int = 0) -> None:" in SRC)
check("不再盲采信未排版控件的 height()（旧写法 combo_h = self._printer_combo.height() 已消失）",
      "combo_h = self._printer_combo.height()" not in SRC)
check("未排版/离谱值退回 sizeHint + isVisible 判定",
      "if not combo.isVisible() or combo_h <= 0 or combo_h > 200:" in SRC
      and "combo_h = hint_h" in SRC)
check("单次校正有 200px 上限（480 那种默认几何永远进不来）",
      "if combo_h <= 0 or combo_h > 200:" in SRC)
check("_setup_top_bar 仍以 singleShot(0) 触发，但走方法而不是内联闭包",
      "QTimer.singleShot(0, self._normalize_input_heights)" in SRC)
check("showEvent 里补一次校正（静默启动恢复后与直接启动一致）",
      "def showEvent(self, event):" in SRC
      and SRC.count("QTimer.singleShot(0, self._normalize_input_heights)") >= 2)

print("\n② 行为：未 show 状态下跑一遍 singleShot(0)（就是 --start-minimized 的那一拍）")
from PySide6.QtWidgets import QApplication  # noqa: E402

app = QApplication.instance() or QApplication([])

import gui as _gui  # noqa: E402

_gui.QMessageBox.question = staticmethod(lambda *a, **k: _gui.QMessageBox.Yes)
_gui.QMessageBox.warning = staticmethod(lambda *a, **k: _gui.QMessageBox.Ok)
_gui.QMessageBox.information = staticmethod(lambda *a, **k: _gui.QMessageBox.Ok)

from gui import MainWindow  # noqa: E402
import paths  # noqa: E402

win = MainWindow(config_path=paths.config_path())

# 关键：**不 show**。这正是 main.py 里 `--start-minimized` 的状态，事件循环已经在跑，
# singleShot(0) 会把未排版的高度读出来。
for _ in range(60):
    app.processEvents()

targets = [("DPI", win._render_dpi_combo), ("派送", win._delivery_onoff_combo),
           ("优先级", win._urgency_combo), ("首页", win._cover_page_onoff_combo)]

hidden_probe = win._printer_combo.height()
check("前提成立：未 show 时 _printer_combo.height() 就是 QWidget 默认的 480（陷阱本身）",
      hidden_probe >= 400 or hidden_probe <= 60,
      f"height={hidden_probe}（>=400 表示复现了陷阱；<=60 表示构造时已排版）")

bad = [(n, c.minimumHeight(), c.maximumHeight()) for n, c in targets
       if c.minimumHeight() > 60 or c.maximumHeight() > 60]
check("四个下拉框没有被钉成 480 高", not bad, str(bad))

mh = win.minimumSizeHint().height()
check("窗口最小高度没被顶爆（健康 ~465，错乱时 1358）", mh <= 800, f"minimumSizeHint.h={mh}")

print("\n③ 行为：真正 show 之后表格高度正常、四个下拉框与打印机下拉框等高")
win.resize(1400, 900)
win.show()
for _ in range(40):
    app.processEvents()

table_h = win._table.height()
check("表格高度正常（错乱时只有 62）", table_h >= 150, f"_table.height()={table_h}")

printer_h = win._printer_combo.height()
mis = [(n, c.height()) for n, c in targets if abs(c.height() - printer_h) > 2]
check("四个下拉框与「打印机」下拉框等高", not mis, f"printer={printer_h} 偏差={mis}")

check("显示后窗口 hint 回到正常量级（错乱时 2015）", win.sizeHint().height() <= 1400,
      f"sizeHint.h={win.sizeHint().height()}")

print(f"\n== 结果：PASS {PASS} / FAIL {FAIL} ==")
sys.exit(0 if FAIL == 0 else 1)
