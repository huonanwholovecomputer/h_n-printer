# -*- coding: utf-8 -*-
"""把「拆单打印常驻窗」每个阶段的界面离屏渲染成 PNG（不碰打印机、不启动主窗口）。

**必须套真实主题**：与 main.py 一样初始化 ThemeManager（styles_dark.qss / styles_light.qss），
窗口才会和现场 PySide6 界面长得一样（深色主题 = VS Code Dark Modern 配色，浅色主题同名）。
以前没套 QSS 渲染出来的是一张默认 Qt 控件的"白板"，不是应用里的样子（2026-12-31 用户指出）。

用法（本机 Python312）：
    python other/tools/render_split_dialogs.py

输出：
  截图展示/拆单打印窗口/*.png              —— 深色主题（主套图）
  截图展示/拆单打印窗口/浅色主题/*.png      —— 浅色主题同名 6 张

覆盖：
  01 空白页拆单 · 询问（拆成两次 / 仍一次打完 / 以后不再问）
  02 空白页拆单 · 正在打印第 1/2 批（单面组）
  03 空白页拆单 · 单面组出完，同一窗口确认取走 → 开始打印双面文件
  04 空白页拆单 · 正在打印第 2/2 批（双面组）
  05 大作业分块 · 正在打印第 1 / 6 块
  06 大作业分块 · 第 1 块出完，同一窗口确认开始打印第 2 / 6 块
"""
import os
import sys
import tempfile

REPO = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
LOCAL_TOOL = os.path.join(REPO, "local_print_tool")
_SANDBOX = tempfile.mkdtemp(prefix="hn_split_shot_")
os.environ["APPDATA"] = _SANDBOX
os.environ.setdefault("QT_QPA_PLATFORM", "offscreen")
sys.path.insert(0, LOCAL_TOOL)
os.chdir(LOCAL_TOOL)

from PySide6.QtWidgets import QApplication  # noqa: E402
from PySide6.QtGui import QFontDatabase  # noqa: E402

app = QApplication.instance() or QApplication([])
# Qt 6 不自带字体，offscreen 下没有系统中文字体会全成豆腐块 ⇒ 先挂系统字体
for cand in (r"C:\Windows\Fonts\msyh.ttc", r"C:\Windows\Fonts\msyhbd.ttc",
             r"C:\Windows\Fonts\simhei.ttf", r"C:\Windows\Fonts\Deng.ttf"):
    if os.path.exists(cand):
        QFontDatabase.addApplicationFont(cand)

import blank_split  # noqa: E402
import gui  # noqa: E402
from theme_manager import ThemeManager  # noqa: E402


def _read(path):
    with open(path, "r", encoding="utf-8") as f:
        return f.read()


_DARK_QSS = _read(os.path.join(LOCAL_TOOL, "styles_dark.qss"))
_LIGHT_QSS = _read(os.path.join(LOCAL_TOOL, "styles_light.qss"))
_theme = ThemeManager(os.path.join(_SANDBOX, "theme_settings.json"))
_theme.init(app, _DARK_QSS, _LIGHT_QSS)

OUT = os.path.join(REPO, "截图展示", "拆单打印窗口")

# 与「空白页率 22%（268 张里 60 张背面空）」那张截图同一单：
# 60 页单面 = 60 张、背面全空；416 页双面 = 208 张、无空白背面 ⇒ 268 张里 60 张背面空。
_stat = blank_split.summarize([
    blank_split.FileEntry("课程设计报告_60页单面.pdf", tuple(range(1, 61)), duplex=False),
    blank_split.FileEntry("实验报告_416页双面.pdf", tuple(range(1, 417))),
])
_hint = blank_split.describe(_stat, 0.40, 30)
ASK = {
    "hint": _hint, "threshold": 0.40, "min_blanks": 30,
    "sheets": _stat.sheets, "blanks": _stat.blanks, "percent": _stat.percent,
    "singles": len(_stat.simplex_labels), "duplex": len(_stat.duplex_labels),
    "manual_duplex": True,
}
TOTAL_SIDES = 60 + 416          # 单面组 60 面 + 双面组 416 面


def _new_dialog():
    return gui.SplitPrintDialog(theme_manager=_theme)


def _fake_elapsed(dlg, text):
    """截图脚本不等真实时钟：直接写一个示例「已用 mm:ss」，让窗口像打印进行中。"""
    dlg._elapsed.setText("已用 " + text)


def _shot(dlg, path):
    dlg._timer.stop()          # 保留脚本写好的示例「已用」时间，不被真实时钟覆盖
    dlg.show()
    app.processEvents()
    dlg.adjustSize()
    app.processEvents()
    dlg.grab().save(path)
    print(os.path.basename(path), dlg.size().width(), dlg.size().height(), flush=True)
    dlg.hide()
    dlg.deleteLater()


def _render_theme(theme_mode: str, out_dir: str) -> None:
    _theme.set_mode(theme_mode)
    app.processEvents()
    os.makedirs(out_dir, exist_ok=True)

    # 01 询问
    d = _new_dialog()
    d.show_blank_ask(ASK)
    _shot(d, os.path.join(out_dir, "01_空白页拆单_询问.png"))

    # 02 正在打印单面组（第 1/2 批）
    d = _new_dialog()
    d.show_blank_printing("simplex", {"files": 1, "sheets": 60})
    d.set_progress(34, TOTAL_SIDES)
    _fake_elapsed(d, "00:18")
    _shot(d, os.path.join(out_dir, "02_空白页拆单_打印单面组.png"))

    # 03 单面组出完，同一窗口确认取走
    d = _new_dialog()
    d.show_blank_ask(ASK)          # 真实流程里窗口从询问就在
    d.show_blank_printing("simplex", {"files": 1, "sheets": 60})
    d.set_progress(60, TOTAL_SIDES)
    d.show_blank_pickup({"sheets": 60, "files": 1, "manual_duplex": True})
    _shot(d, os.path.join(out_dir, "03_空白页拆单_取走确认.png"))

    # 04 正在打印双面组（第 2/2 批）
    d = _new_dialog()
    d.show_blank_printing("rest", {"files": 1, "sheets": 208})
    d.set_progress(196, TOTAL_SIDES)
    _fake_elapsed(d, "01:42")
    _shot(d, os.path.join(out_dir, "04_空白页拆单_打印双面组.png"))

    # 05 大作业分块：正在打印第 1 / 6 块（220 面 / 每块 ≤40 面）
    d = _new_dialog()
    d.show_big_job_printing({"index": 1, "total": 6, "sides": 40, "all_sides": 220})
    d.set_progress(18, 220)
    _fake_elapsed(d, "00:12")
    _shot(d, os.path.join(out_dir, "05_大作业分块_第1块打印中.png"))

    # 06 大作业分块：第 1 块出完，同一窗口确认开始第 2 / 6 块
    d = _new_dialog()
    d.show_big_job_printing({"index": 1, "total": 6, "sides": 40, "all_sides": 220})
    d.set_progress(40, 220)
    d.show_big_job_wait({"index_done": 1, "total": 6, "next_index": 2,
                         "sides_done": 40, "next_sides": 40, "all_sides": 220,
                         "drained": True})
    _shot(d, os.path.join(out_dir, "06_大作业分块_第1块出完_待确认第2块.png"))


_render_theme("dark", OUT)
_render_theme("light", os.path.join(OUT, "浅色主题"))

print("done ->", OUT, flush=True)
