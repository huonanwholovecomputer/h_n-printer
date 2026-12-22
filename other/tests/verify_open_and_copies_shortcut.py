# -*- coding: utf-8 -*-
"""验收脚本 · 回车打开文件 + Ctrl+= / Ctrl+- 改份数（2026-12-11 用户需求）

需求原话：
1. 「本地打印工具中，选中某一个文件之后，按下回车需要能够以默认方式打开该文件，和鼠标
    双击是一致的。选中多个文件也允许回车打开。」
2. 「当选中某个或多个文件的时候，使用键盘快捷键 Ctrl+=(+) 进行份数的 +1，
    使用 Ctrl+-(_) 进行份数的 -1。」

本脚本钉住这些事：

① 静态接线：表格类里接住回车并发 `openRequested`（不是全局 QShortcut —— 那会把输入框
   里的回车也吃掉）；Ctrl+Enter 仍走「开始打印」；新建的份数快捷键全部
   ApplicationShortcut、全部落到 `_on_shortcut_copies`；帮助 → 快捷键表列了这三条。
② 真实按键（QTest 走 Qt 的键盘事件/QShortcut 派发路径）：
   · 单选/多选回车 ⇒ 逐个用默认程序打开（默认程序被打桩，绝不真拉窗口）；
   · 打开的是**原件**（source_path 优先），文件没了只记日志不崩；
   · 多次选中时回车打开**全部选中行**，而双击只开被双击的那一行（两条路径口径一致）；
   · Ctrl+Enter 不触发打开（那是开始打印）。
③ Ctrl+= / Ctrl+-：
   · 一次只给每个选中文件各 ±1（不是把面板值套给整片选区）；
   · 主键盘按 Shift+= 打出的「+」（Qt 报 Key_Plus+Shift）、小键盘「+」、减号、下划线
     都要能命中 —— 只登记 "Ctrl+=" 时真实按键大概率没反应；
   · 1–99 边界停住并提示；
   · 已锁定标签页拒绝改份数；没选中文件只提示；
   · 焦点在别的顶层窗口（翻纸窗/设置窗…）时不抢键；
   · 改完立即落盘（重新读配置文件能看到新份数）。

全程离屏：os.startfile 被打桩（只记路径），不出纸、不碰真实 %APPDATA%。

    python other/tests/verify_open_and_copies_shortcut.py     # exit 0 = 全绿
"""
import io
import json
import os
import re
import sys
import tempfile

sys.stdout = io.TextIOWrapper(sys.stdout.buffer, encoding="utf-8", errors="replace",
                              line_buffering=True)

REPO = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
LOCAL_TOOL = os.path.join(REPO, "local_print_tool")

_SANDBOX = tempfile.mkdtemp(prefix="hn_open_copies_")
os.environ["APPDATA"] = _SANDBOX                 # 用户数据目录 → 沙箱（别碰真实配置）
os.environ.setdefault("QT_QPA_PLATFORM", "offscreen")
sys.path.insert(0, LOCAL_TOOL)
os.chdir(LOCAL_TOOL)

from PySide6.QtCore import Qt, QItemSelectionModel  # noqa: E402
from PySide6.QtGui import QShortcut  # noqa: E402
from PySide6.QtTest import QTest  # noqa: E402
from PySide6.QtWidgets import QApplication, QDialog, QLineEdit  # noqa: E402

app = QApplication.instance() or QApplication([])

import converter as _converter  # noqa: E402
_converter.get_available_engines = lambda: {"word": True, "wps": True, "libreoffice": True}

import gui as _gui  # noqa: E402
import paths  # noqa: E402
import printer_config  # noqa: E402
from printer_config import PrintJob, TabSettings  # noqa: E402

_gui.QMessageBox.question = staticmethod(lambda *a, **k: _gui.QMessageBox.Yes)
_gui.QMessageBox.warning = staticmethod(lambda *a, **k: _gui.QMessageBox.Ok)
_gui.QMessageBox.information = staticmethod(lambda *a, **k: _gui.QMessageBox.Ok)

ok_all = True


def check(name, cond, detail=""):
    global ok_all
    if not cond:
        ok_all = False
    print(f"[{'PASS' if cond else 'FAIL'}] {name}" + (f"  -- {detail}" if detail else ""))


sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from _source_loader import read_gui_tree_text  # noqa: E402
SRC = read_gui_tree_text().replace("_GUI.", "")

# ============================================================
print("\n=== ① 静态接线（源码口径） ===")
# ============================================================
check("表格类新增 openRequested 信号（回车不是全局快捷键）",
      "openRequested = Signal()" in SRC)
check("DropTableWidget.keyPressEvent 认主键盘/小键盘回车",
      "def keyPressEvent(self, event):" in SRC
      and "event.key() in (Qt.Key_Return, Qt.Key_Enter)" in SRC)
check("Ctrl/Alt/Meta+回车放行给上层（Ctrl+Enter 仍是开始打印）",
      "not (event.modifiers()\n" in SRC
      and "(Qt.ControlModifier | Qt.AltModifier | Qt.MetaModifier)" in SRC)
check("没有把回车注册成全局 QShortcut（否则输入框里的回车也会被吃）",
      not any(f'QShortcut(QKeySequence("{_s}"), self)' in SRC
              for _s in ("Return", "Enter", "Return, Enter")))
check("回车信号接在表格上、只接一处、落到 _on_table_open_selected",
      SRC.count("self._table.openRequested.connect(self._on_table_open_selected)") == 1)
check("双击路径没被改掉（仍走 cellDoubleClicked）",
      "self._table.cellDoubleClicked.connect(self._on_table_double_click)" in SRC)
check("双击与回车共用同一套打开逻辑（_open_jobs_default）",
      "def _open_jobs_default(self, rows)" in SRC
      and SRC.count("self._open_jobs_default(") == 2,
      str(SRC.count("self._open_jobs_default(")))

_block = SRC[SRC.index("self._shortcuts_copies = []"):]
_block = _block[:_block.index("self._shortcuts_copies.append(_sc)")]
_seq_pairs = [
    ("Ctrl+=", 1), ("Ctrl++", 1), ("Ctrl+Shift+=", 1), ("Ctrl+Shift++", 1),
    ("Ctrl+-", -1), ("Ctrl+Shift+-", -1), ("Ctrl+_", -1), ("Ctrl+Shift+_", -1),
]
for _seq, _delta in _seq_pairs:
    check(f"注册了份数快捷键 {_seq}（{_delta:+d}）",
          f'("{_seq}", {_delta})' in _block)
check("份数快捷键都是 ApplicationShortcut（焦点在表格/输入框都生效）",
      _block.count("_sc.setContext(Qt.ApplicationShortcut)") == 1)
_i_loop = SRC.index("self._shortcuts_copies = []")
_i_conn = SRC.index("lambda d=_cp_delta: self._on_shortcut_copies(d)")
_i_app = SRC.index("self._shortcuts_copies.append(_sc)")
check("份数快捷键都指向 _on_shortcut_copies（不另写第二份改份数逻辑）",
      0 < _i_loop < _i_conn < _i_app < _i_loop + 1500)
check("份数区间常量只有一份（1–99），面板计数器也用它",
      "COPIES_MIN = 1" in SRC and "COPIES_MAX = 99" in SRC
      and "CounterWidget(COPIES_MIN, COPIES_MAX)" in SRC
      and "CounterWidget(1, 99)" not in SRC)
check("既有键盘验收的口径未被打破：QShortcut(QKeySequence(_seq), self) 仍只出现 2 次",
      SRC.count("QShortcut(QKeySequence(_seq), self)") == 2,
      str(SRC.count("QShortcut(QKeySequence(_seq), self)")))
# ============================================================
print("\n=== ② 真实按键：回车打开（offscreen MainWindow） ===")
# ============================================================
win = _gui.MainWindow(config_path=paths.config_path())
win.resize(1400, 900)
win.show()
win.activateWindow()
QTest.qWaitForWindowExposed(win)
app.processEvents()

# 帮助 → 快捷键弹窗：真调一次，截获 QMessageBox.information 的正文（不再比对源码字符串）
_help_seen = []
_gui.QMessageBox.information = staticmethod(
    lambda *a, **k: (_help_seen.append(a), _gui.QMessageBox.Ok)[1])
win._on_shortcuts()
_help_html = _help_seen[0][2] if _help_seen and len(_help_seen[0]) > 2 else ""
check("帮助 → 快捷键表里有回车 / Ctrl+= / Ctrl+- 三行",
      "<b>回车</b>" in _help_html
      and "<b>Ctrl+=</b> / <b>Ctrl++</b>" in _help_html
      and "<b>Ctrl+-</b>" in _help_html
      and "份数各 +1" in _help_html and "份数各 −1" in _help_html)
_gui.QMessageBox.information = staticmethod(lambda *a, **k: _gui.QMessageBox.Ok)


def make_file(name: str) -> str:
    p = os.path.join(_SANDBOX, name)
    with open(p, "wb") as f:
        f.write(b"%PDF-1.4\n% verify open\n")
    return p


PA = make_file("回车开A.pdf")
PB = make_file("回车开B.pdf")
PC = make_file("回车开C.pdf")

# os.startfile 打桩：只记路径，绝不真拉默认程序（离屏/无人值守也不能弹窗）
opened = []
_orig_startfile = getattr(os, "startfile", None)
_gui.os.startfile = lambda p: opened.append(os.path.abspath(str(p)))


def make_job(path, copies=1, source_path=""):
    return PrintJob(file_path=path, copies=copies, duplex="off", page_count=1,
                    orientation="portrait", engine="word",
                    source_path=source_path, display_name=os.path.basename(path))


def seed(jobs, frozen=False):
    tab = TabSettings()
    tab.jobs = jobs
    tab.frozen = frozen
    win._config.tabs = {"1": tab}
    win._current_tab = "1"
    win._config.active_tab = "1"
    win._rebuild_table()
    win._refresh_tab_display()
    app.processEvents()


def sel_rows():
    return sorted({i.row() for i in win._table.selectedIndexes()})


def select_rows(rows):
    win._table.clearSelection()
    sm = win._table.selectionModel()
    for r in rows:
        sm.select(win._table.model().index(r, 0),
                  QItemSelectionModel.Select | QItemSelectionModel.Rows)
    app.processEvents()


_logs = []
_orig_log = win._log
win._log = lambda m, *a, **k: (_logs.append(str(m)), _orig_log(m, *a, **k))


def press(key, mods=Qt.NoModifier, target=None):
    """默认把按键发给表格的 **viewport** —— 真实焦点就在它上面（Qt 会把键事件转给表格类），
    比直接发给 table 更接近现场；份数快捷键则显式 target=win（ApplicationShortcut）。"""
    QTest.keyClick(target if target is not None else win._table.viewport(), key, mods)
    app.processEvents()


seqs = {}
for sc in win.findChildren(QShortcut):
    seqs.setdefault(sc.key().toString(), []).append(sc)
for _seq, _ in _seq_pairs:
    check(f"窗口上能找到 {_seq} 的 QShortcut", _seq in seqs,
          "" if _seq in seqs else str(sorted(seqs)))
check("既有快捷键没被挤掉（Ctrl+C / Ctrl+T / Ctrl+W / Ctrl+Return 仍在）",
      all(k in seqs for k in ("Ctrl+C", "Ctrl+T", "Ctrl+W", "Ctrl+Return")), str(sorted(seqs)))

# ── 单选回车 ──
seed([make_job(PA), make_job(PB), make_job(PC)])
select_rows([1])
opened.clear()
win._table.setFocus()
app.processEvents()
check("（前置）焦点确实在表格上（真实键盘回车就是这么进来的）",
      QApplication.focusWidget() is win._table, f"focus={QApplication.focusWidget()!r}")
press(Qt.Key_Return)
check("单选第 2 行 + 回车 ⇒ 用默认程序打开第 2 行那个文件", opened == [PB], str(opened))

# ── 多选回车（连号）──
select_rows([0, 1, 2])
opened.clear()
press(Qt.Key_Return)
check("★ 多选 3 行 + 回车 ⇒ 三个文件逐个打开", opened == [PA, PB, PC], str(opened))
check("多选回车只记一条汇总日志", any("已用默认程序打开 3 个文件" in m for m in _logs),
      str(_logs[-2:]))

# ── 多选回车（不连续）──
select_rows([0, 2])
opened.clear()
press(Qt.Key_Return)
check("不连续多选（0、2）+ 回车 ⇒ 只开这两行", opened == [PA, PC], str(opened))

# ── 小键盘回车 ──
select_rows([2])
opened.clear()
press(Qt.Key_Enter, Qt.KeypadModifier)
check("小键盘回车同样打开选中的文件", opened == [PC], str(opened))

# ── 原件优先（source_path 存在时打开原件，不是暂存副本）──
P_SRC = make_file("用户原件.pdf")
seed([make_job(PA, source_path=P_SRC)])
select_rows([0])
opened.clear()
press(Qt.Key_Return)
check("打开的是用户原件（source_path），与双击同一口径",
      opened == [P_SRC], str(opened))

# ── 文件没了：不崩、不调用默认程序、日志说清楚 ──
seed([make_job(os.path.join(_SANDBOX, "已经删掉的文件.pdf")), make_job(PB)])
select_rows([0, 1])
opened.clear()
_logs.clear()
press(Qt.Key_Return)
check("原文件不存在 ⇒ 跳过它、照常打开还能打开的那个",
      opened == [PB], str(opened))
check("打不开的文件在日志里点名（不是静默吞掉）",
      any("没能打开" in m and "已经删掉的文件.pdf" in m for m in _logs),
      str(_logs[-2:]))

# ── 无选中：回车什么都不做（也不该崩）──
seed([make_job(PA)])
win._table.clearSelection()
app.processEvents()
opened.clear()
press(Qt.Key_Return)
check("没选中文件时回车不打开任何东西", opened == [], str(opened))

# ── 已锁定标签页：回车照旧能开（双击本来就能开，口径必须一致）──
seed([make_job(PA)], frozen=True)
select_rows([0])
opened.clear()
press(Qt.Key_Return)
check("已锁定标签页里回车仍能打开文件（与双击一致，不是编辑动作）",
      opened == [PA], str(opened))

# ── Ctrl+Enter 仍是「开始打印」，不是打开 ──
seed([make_job(PA), make_job(PB)])
select_rows([0, 1])
opened.clear()
calls = []
win._start_print_worker = lambda flat_jobs=None, *a, **k: (
    calls.append(len(flat_jobs or [])), True)[1]
win._table.setFocus()
app.processEvents()
press(Qt.Key_Return, Qt.ControlModifier, target=win)
check("★ Ctrl+Enter 不触发回车打开（那是开始打印）", opened == [], str(opened))
check("★ Ctrl+Enter 仍启动打印且只启动一次", calls == [2], f"calls={calls}")

# ============================================================
print("\n=== ③ 双击只剩「被双击的那一行」（口径不被回车带歪） ===")
# ============================================================
seed([make_job(PA), make_job(PB), make_job(PC)])
select_rows([0, 1, 2])
opened.clear()
win._on_table_double_click(1, 0)
app.processEvents()
check("多选状态下双击第 2 行：只开第 2 行（不跟着整片选区开）",
      opened == [PB], str(opened))

# ============================================================
print("\n=== ④ Ctrl+= / Ctrl+- 改份数 ===")
# ============================================================
seed([make_job(PA), make_job(PB), make_job(PC)])
select_rows([0, 1, 2])
app.processEvents()
press(Qt.Key_Equal, Qt.ControlModifier, target=win)
copies = [j.copies for j in win._config.tabs["1"].jobs]
check("★ 选中 3 个 + Ctrl+= ⇒ 每个文件份数各 +1（1 → 2）", copies == [2, 2, 2], str(copies))
cells = [win._table.item(i, _gui.MainWindow.COL_COPIES).text() for i in range(3)]
check("份数列立刻跟着变（不是只改数据不刷新表格）", cells == ["2", "2", "2"], str(cells))
check("右侧面板「份数」跟到选区第一行", win._edit_copies.value() == 2,
      str(win._edit_copies.value()))
check("改份数后选区仍在（连按不会断在第二次）", sel_rows() == [0, 1, 2], str(sel_rows()))

press(Qt.Key_Equal, Qt.ControlModifier, target=win)
copies = [j.copies for j in win._config.tabs["1"].jobs]
check("再按一次 ⇒ 3 份（按住可连加的语义）", copies == [3, 3, 3], str(copies))

press(Qt.Key_Minus, Qt.ControlModifier, target=win)
copies = [j.copies for j in win._config.tabs["1"].jobs]
check("Ctrl+- ⇒ 每个文件份数各 −1（3 → 2）", copies == [2, 2, 2], str(copies))

# ── 逐行各自 ±1：不是把面板值套给整片选区 ──
seed([make_job(PA, copies=1), make_job(PB, copies=5), make_job(PC, copies=3)])
select_rows([0, 1, 2])
press(Qt.Key_Equal, Qt.ControlModifier, target=win)
copies = [j.copies for j in win._config.tabs["1"].jobs]
check("★ 份数各不相同：各自 +1（1/5/3 → 2/6/4），不按面板值拉平",
      copies == [2, 6, 4], str(copies))
check("面板显示的是选区第一行的新份数", win._edit_copies.value() == 2,
      str(win._edit_copies.value()))

# ── 只改选中行 ──
seed([make_job(PA, copies=1), make_job(PB, copies=4), make_job(PC, copies=2)])
select_rows([0, 2])
press(Qt.Key_Equal, Qt.ControlModifier, target=win)
copies = [j.copies for j in win._config.tabs["1"].jobs]
check("只给选中的行 +1（未选中的第 2 行保持 4 份）", copies == [2, 4, 3], str(copies))

# ── 真实键盘上「+」「−」的各种送法都要能命中 ──
# 主键盘 Ctrl+Shift+= 打出的加号：Qt 报 Key_Plus + Ctrl|Shift（实测匹配不到 "Ctrl++"，
# 必须单独登记 "Ctrl+Shift++" —— 这就是要登记好几条序列的原因）
seed([make_job(PA, copies=1)])
select_rows([0])
press(Qt.Key_Plus, Qt.ControlModifier | Qt.ShiftModifier, target=win)
check("主键盘 Ctrl+Shift+=（打出的「+」）⇒ +1",
      win._config.tabs["1"].jobs[0].copies == 2,
      str(win._config.tabs["1"].jobs[0].copies))
press(Qt.Key_Plus, Qt.ControlModifier | Qt.KeypadModifier, target=win)
check("小键盘「+」⇒ 再 +1", win._config.tabs["1"].jobs[0].copies == 3,
      str(win._config.tabs["1"].jobs[0].copies))
press(Qt.Key_Equal, Qt.ControlModifier | Qt.ShiftModifier, target=win)
check("Ctrl+Shift+等号（部分布局报 Key_Equal+Shift）⇒ +1",
      win._config.tabs["1"].jobs[0].copies == 4,
      str(win._config.tabs["1"].jobs[0].copies))
press(Qt.Key_Minus, Qt.ControlModifier | Qt.ShiftModifier, target=win)
check("主键盘 Ctrl+Shift+-（打出的「_」）⇒ −1",
      win._config.tabs["1"].jobs[0].copies == 3,
      str(win._config.tabs["1"].jobs[0].copies))
press(Qt.Key_Minus, Qt.ControlModifier | Qt.KeypadModifier, target=win)
check("小键盘「−」⇒ −1", win._config.tabs["1"].jobs[0].copies == 2,
      str(win._config.tabs["1"].jobs[0].copies))

# ============================================================
print("\n=== ⑤ 边界与护栏 ===")
# ============================================================
seed([make_job(PA, copies=99), make_job(PB, copies=50)])
select_rows([0, 1])
_logs.clear()
press(Qt.Key_Equal, Qt.ControlModifier, target=win)
copies = [j.copies for j in win._config.tabs["1"].jobs]
check("★ 99 份封顶：已满的那个不动，另一个照常 +1", copies == [99, 51], str(copies))
check("到边界的那一个在日志里点出来", any("已在 99 份边界" in m for m in _logs),
      str(_logs[-2:]))

seed([make_job(PA, copies=99)])
select_rows([0])
_logs.clear()
press(Qt.Key_Equal, Qt.ControlModifier, target=win)
check("全都在 99 份时只提示、不越界",
      win._config.tabs["1"].jobs[0].copies == 99 and any("99 份" in m for m in _logs),
      str(win._config.tabs["1"].jobs[0].copies))

seed([make_job(PA, copies=1)])
select_rows([0])
_logs.clear()
press(Qt.Key_Minus, Qt.ControlModifier, target=win)
check("1 份下限：Ctrl+- 不会掉到 0",
      win._config.tabs["1"].jobs[0].copies == 1 and any("1 份" in m for m in _logs),
      str(win._config.tabs["1"].jobs[0].copies))

# ── 已锁定标签页拒绝改份数 ──
seed([make_job(PA, copies=3)], frozen=True)
select_rows([0])
_logs.clear()
press(Qt.Key_Equal, Qt.ControlModifier, target=win)
check("★ 已锁定标签页：份数不变（与面板份数被灰掉同一道闸门）",
      win._config.tabs["1"].jobs[0].copies == 3, str(win._config.tabs["1"].jobs[0].copies))
check("锁定标签页按快捷键会说明原因", any("已锁定" in m for m in _logs), str(_logs[-2:]))

# ── 没选中文件 ──
seed([make_job(PA, copies=2)])
win._table.clearSelection()
app.processEvents()
_logs.clear()
press(Qt.Key_Equal, Qt.ControlModifier, target=win)
check("没选中文件：份数不变，只提示",
      win._config.tabs["1"].jobs[0].copies == 2 and any("没选中文件" in m for m in _logs),
      str(_logs[-2:]))

# ── 焦点在文本框里也生效（Ctrl+= 不是文本框的编辑键）──
seed([make_job(PA, copies=1)])
select_rows([0])
win._edit_page_range.setFocus()
app.processEvents()
press(Qt.Key_Equal, Qt.ControlModifier, target=win)
check("焦点在「页码范围」输入框：Ctrl+= 仍改选中文件的份数（不避让文本控件）",
      win._config.tabs["1"].jobs[0].copies == 2,
      str(win._config.tabs["1"].jobs[0].copies))

# ── 焦点在别的顶层窗口：不抢键 ──
dlg = QDialog(win)
dlg_edit = QLineEdit(dlg)
dlg.resize(300, 120)
dlg.show()
dlg_edit.setFocus()
app.processEvents()
_fw = QApplication.focusWidget()
check("（前置）焦点确实落在弹窗里的输入框上",
      _fw is dlg_edit and _fw.window() is dlg,
      f"focus={_fw!r}")
press(Qt.Key_Equal, Qt.ControlModifier, target=win)
check("★ 焦点在别的顶层窗口（设置/翻纸窗）时 Ctrl+= 不改背后列表的份数",
      win._config.tabs["1"].jobs[0].copies == 2,
      str(win._config.tabs["1"].jobs[0].copies))
dlg.close()
app.processEvents()
# 关掉弹窗后把焦点/激活态还给主窗（离屏环境下 Qt 不会自己还；否则紧接着的按键会被
# 「焦点在别的顶层窗口 ⇒ 不抢键」那道护栏挡掉，看起来像快捷键失效）
win.activateWindow()
win._table.setFocus()
app.processEvents()

# ============================================================
print("\n=== ⑥ 改完立刻落盘（重启后份数还在） ===")
# ============================================================
seed([make_job(PA, copies=1), make_job(PB, copies=2)])
select_rows([0, 1])
press(Qt.Key_Equal, Qt.ControlModifier, target=win)
press(Qt.Key_Equal, Qt.ControlModifier, target=win)
saved = printer_config.PrinterConfig.load(win._config_path)
saved_jobs = saved.tabs["1"].jobs
check("★ 配置文件里已经是新份数（不靠内存凑数）",
      [j.copies for j in saved_jobs] == [3, 4],
      str([j.copies for j in saved_jobs]))

# 直接看落盘的 JSON（确认真的写了文件，不只是 load 到内存对象）
with open(win._config_path, encoding="utf-8") as f:
    _raw = json.load(f)
_tab_jobs = ((_raw.get("tabs") or {}).get("1") or {}).get("jobs") or []
check("配置 JSON 里每个任务的 copies 已更新",
      sorted(int(j.get("copies") or 0) for j in _tab_jobs) == [3, 4],
      str([j.get("copies") for j in _tab_jobs]))

# ============================================================
print("\n=== ⑦ 收尾 ===")
# ============================================================
if _orig_startfile is not None:
    _gui.os.startfile = _orig_startfile
check("窗口上没有「裸回车」QShortcut（输入框里的回车仍归控件自己）",
      not any(sc.key().toString() in ("Return", "Enter", "Return, Enter")
              for sc in win.findChildren(QShortcut)))
check("回车没有注册成全局 QShortcut（走表格 keyPressEvent）",
      'QShortcut(QKeySequence("Return"), self)' not in SRC
      and 'QShortcut(QKeySequence("Enter"), self)' not in SRC)
win.close()
print("\n" + ("✅ 全部通过" if ok_all else "❌ 存在失败项"))
sys.exit(0 if ok_all else 1)
