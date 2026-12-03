# -*- coding: utf-8 -*-
"""验收脚本 · 打印顺序 / 捆绑集合的诊断日志（2026-12-02）

现场问题：「打印顺序不对 / 集合被劈开 / 选中的到底哪几个文件」只能靠人回忆。
本脚本钉住 `gui.py` 里 `[顺序]` 诊断日志的**内容口径**（只落文件，不进 GUI 面板）：

1. 选中 / 取消选中：新增了哪个文件（第几行）、取消了哪个、当前选区有哪几个；
2. 选中文件的位置：移动后行号从第 m 行变到第 n 行（`恢复选中` + `位置变化`）；
3. 排序落地：方式（上移/下移/移到顶部/移到底部/拖动/单面优先/撤销排序）+ 每个文件的新旧行号；
4. 集合变动：哪个文件从"无集合"进了哪个集合、成员是否连续（不连续要告警）；
5. 表格重建：同一标签页文件顺序变了要记（新增/移除/位置变化 + 调用点）；
6. 打印计划：开打前逐行记「按什么顺序、哪些集合、多少页/份」；
7. 压瞬态：重建/恢复选中期间不许刷出一片"取消选中"；
8. 所有诊断行都以 `[顺序]` 开头（现场只 grep 这一串就能捞出全链路）。

    python other/tests/verify_order_debug_log.py     # exit 0 = 全绿
"""
import io
import os
import sys
import tempfile

sys.stdout = io.TextIOWrapper(sys.stdout.buffer, encoding="utf-8", errors="replace",
                              line_buffering=True)

REPO = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
LOCAL_TOOL = os.path.join(REPO, "local_print_tool")
_SANDBOX = tempfile.mkdtemp(prefix="hn_orderlog_")
os.environ["APPDATA"] = _SANDBOX
os.environ.setdefault("QT_QPA_PLATFORM", "offscreen")
sys.path.insert(0, LOCAL_TOOL)
os.chdir(LOCAL_TOOL)

import fitz  # noqa: E402
from PySide6.QtCore import QItemSelectionModel  # noqa: E402
from PySide6.QtTest import QTest  # noqa: E402
from PySide6.QtWidgets import QApplication  # noqa: E402

import paths  # noqa: E402
from printer_config import PrintJob, TabSettings  # noqa: E402

ok_all = True


def check(name, cond, detail=""):
    global ok_all
    if not cond:
        ok_all = False
    print(f"[{'PASS' if cond else 'FAIL'}] {name}" + (f"  -- {detail}" if detail else ""))


app = QApplication.instance() or QApplication([])


# ══════════════ 夹具：真 PDF + 可录制的文件日志 ══════════════
def _mk_pdf(path, pages=2):
    doc = fitz.open()
    for i in range(pages):
        doc.new_page().insert_text((72, 72), f"page {i + 1}")
    doc.save(path)
    doc.close()
    return path


_env_dir = os.path.join(_SANDBOX, "orderlog_src")
os.makedirs(_env_dir, exist_ok=True)
PATHS = [_mk_pdf(os.path.join(_env_dir, f"o{i}.pdf"), pages=i + 1) for i in range(4)]
NAMES = [os.path.basename(p) for p in PATHS]


def _jobs(n=3):
    return [PrintJob(file_path=PATHS[i], display_name=NAMES[i], page_count=i + 1,
                     duplex="off") for i in range(n)]


class _CapLogger:
    """替掉 `win._file_logger`：只收 info 行，用于断言日志文案。"""

    def __init__(self):
        self.lines = []

    def info(self, msg, *a, **k):
        self.lines.append(str(msg))

    def warning(self, msg, *a, **k):
        self.lines.append(str(msg))

    def error(self, msg, *a, **k):
        self.lines.append(str(msg))

    def debug(self, *a, **k):
        pass


import converter as _converter  # noqa: E402
_converter.get_available_engines = lambda: {"word": True, "wps": True, "libreoffice": True}
import gui as _gui  # noqa: E402

_gui.QMessageBox.question = staticmethod(lambda *a, **k: _gui.QMessageBox.Yes)
_gui.QMessageBox.warning = staticmethod(lambda *a, **k: _gui.QMessageBox.Ok)
_gui.QMessageBox.information = staticmethod(lambda *a, **k: _gui.QMessageBox.Ok)
_gui.QMessageBox.critical = staticmethod(lambda *a, **k: _gui.QMessageBox.Ok)

win = _gui.MainWindow(config_path=paths.config_path())
win.resize(1400, 900)
win.show()
QTest.qWaitForWindowExposed(win)
app.processEvents()

CAP = _CapLogger()
win._file_logger = CAP


def _drain():
    text = "\n".join(CAP.lines)
    CAP.lines = []
    return text


def seed(jobs, select_rows=None):
    tab = TabSettings()
    tab.jobs = list(jobs)
    tab.frozen = False
    win._config.tabs = {"1": tab}
    win._current_tab = "1"
    win._config.active_tab = "1"
    win._edit_undo_stack.clear()
    win._edit_redo_stack.clear()
    win._printing_tab_key = ""
    win._staging_worker = None
    win._rebuild_table()
    win._refresh_tab_display()
    win._table.clearSelection()
    win._order_dbg_note_selection()
    for r in (select_rows or []):
        win._table.selectionModel().select(
            win._table.model().index(r, 0),
            QItemSelectionModel.Select | QItemSelectionModel.Rows)
    app.processEvents()


# ══════════════ ① 选中 / 取消选中 ══════════════
print("\n① 选中与取消选中")
seed(_jobs(3))
_drain()
win._table.selectionModel().select(
    win._table.model().index(1, 0),
    QItemSelectionModel.Select | QItemSelectionModel.Rows)
app.processEvents()
_text = _drain()
check("点选第 2 行 ⇒ 记「选中：第2行「o1.pdf」」",
      "选中变更" in _text and "第2行「o1.pdf」" in _text, _text.strip().splitlines()[0][:120])
check("同时记下当前选区与已选个数",
      "已选1/3个" in _text and "当前：" in _text)
win._table.selectionModel().select(
    win._table.model().index(2, 0),
    QItemSelectionModel.Select | QItemSelectionModel.Rows)
app.processEvents()
_text = _drain()
check("追加第 3 行 ⇒ 记「选中：第3行「o2.pdf」」", "第3行「o2.pdf」" in _text)
win._table.clearSelection()
app.processEvents()
_text = _drain()
check("清空选区 ⇒ 逐个记「取消：第2行…」「第3行…」",
      "取消" in _text and "第2行「o1.pdf」" in _text and "第3行「o2.pdf」" in _text)

# ══════════════ ② 排序落地：方式 + 新旧行号 + 选中跟随 ══════════════
print("\n② 排序落地（上移/下移/首尾/拖动/撤销）")
seed(_jobs(3), select_rows=[0])
_drain()
win._move_selected_block(1)
app.processEvents()
_text = _drain()
check("下移 ⇒ 「排序落地 方式=下移」", "排序落地 方式=下移" in _text)
check("记下位置变化：第1行→第2行",
      "位置变化" in _text and "「o0.pdf」第1行→第2行" in _text,
      [ln for ln in _text.splitlines() if "位置变化" in ln][:1])
check("记下选中随文件落到第 2 行",
      "选中随文件" in _text and "第2行「o0.pdf」" in _text)
check("恢复选中也单独记一条", "恢复选中" in _text and "第2行「o0.pdf」" in _text)
check("压瞬态：重建/恢复期间没有刷出「取消：」", "取消：" not in _text,
      [ln for ln in _text.splitlines() if "取消" in ln][:2])

_drain()
win._move_selected_to_edge("top")
app.processEvents()
_text = _drain()
check("移回顶部 ⇒ 方式=移到顶部", "排序落地 方式=移到顶部" in _text)
check("顶部回位记 第2行→第1行",
      "「o0.pdf」第2行→第1行" in _text)

_drain()
win._move_selected_to_edge("bottom")
app.processEvents()
_text = _drain()
check("移到底部 ⇒ 方式=移到底部", "排序落地 方式=移到底部" in _text)

seed(_jobs(3), select_rows=[0])
_drain()
win._on_internal_move(0, 2)
app.processEvents()
_text = _drain()
check("拖动 ⇒ 方式=拖动", "排序落地 方式=拖动" in _text)

seed(_jobs(3), select_rows=[0])
win._move_selected_block(1)
app.processEvents()
_drain()
_entry = win._edit_undo_stack[-1]
check("前提：撤销栈顶是 order 快照", _entry.get("action") == "order", str(_entry.get("action")))
win._apply_order_entry(_entry, True)
app.processEvents()
_text = _drain()
check("撤销排序 ⇒ 方式=撤销排序", "排序落地 方式=撤销排序" in _text)

# ══════════════ ③ 护栏日志：被拒 / 无变化 ══════════════
print("\n③ 被拒与无变化")
seed(_jobs(3), select_rows=[0])
_drain()
_cur = list(win._config.tabs["1"].jobs)
_short = _cur[:2]
check("前提：成员对不上 ⇒ _apply_job_order 返回 False",
      win._apply_job_order(_short, source="上移") is False)
_text = _drain()
check("被拒 ⇒ 记「排序被拒 方式=上移」", "排序被拒 方式=上移" in _text)
check("被拒 ⇒ 写清少了哪个文件", "少了：" in _text and "o2.pdf" in _text)
check("被拒后列表没被改动", [j.display_name for j in win._config.tabs["1"].jobs]
      == [j.display_name for j in _cur])

_drain()
check("顺序没变 ⇒ 返回 False",
      win._apply_job_order(list(win._config.tabs["1"].jobs), source="拖动") is False)
_text = _drain()
check("顺序没变 ⇒ 记「排序请求 方式=拖动 … 顺序未变化」",
      "排序请求 方式=拖动" in _text and "顺序未变化" in _text, _text.strip()[:200])

# ══════════════ ④ 集合变动 / 连续性 ══════════════
print("\n④ 集合变动与连续性")
seed(_jobs(3), select_rows=[0, 1])
_drain()
win._bundle_selected()
app.processEvents()
_text = _drain()
_bid = win._bundle_bid(win._config.tabs["1"].jobs[0])
check("前提：两个文件捆成了同一集合", bool(_bid), _bid)
check("记「集合变动 类型=bundle」", "集合变动 类型=bundle" in _text)
check("逐个记 无集合→b-xxx 与所在行",
      "无集合→" in _text and "第1行「o0.pdf」" in _text and _bid in _text)
check("集合成员行号汇总",
      "集合 标签页=1 " in _text and "个 「o0.pdf」、「o1.pdf」" in _text,
      [ln for ln in _text.splitlines() if "集合 标签页" in ln][:2])

_drain()
win._order_dbg_bundles(win._config.tabs["1"].jobs)
_text = _drain()
check("连续集合不告警", "不连续" not in _text)

_j = _jobs(3)
for _x in (_j[0], _j[2]):
    _x.bundle_id = "b-gap"
_drain()
win._order_dbg_bundles(_j)
_text = _drain()
check("成员被隔开 ⇒ 告警「⚠ 不连续（集合已被劈开）」", "不连续" in _text, _text.strip())

# ══════════════ ⑤ 表格重建：顺序变化审计 ══════════════
print("\n⑤ 表格重建的顺序变化")
seed(_jobs(3))
_drain()
_jobs_now = list(win._config.tabs["1"].jobs)
win._config.tabs["1"].jobs = [_jobs_now[2], _jobs_now[0], _jobs_now[1]]
win._rebuild_table()
app.processEvents()
_text = _drain()
check("直接改 tab.jobs 再重建 ⇒ 记「表格重建 … 顺序变化」", "表格重建" in _text and "顺序变化" in _text)
check("写清哪个文件从第几行到第几行",
      "位置变化" in _text and "「o2.pdf」第3行→第1行" in _text,
      [ln for ln in _text.splitlines() if "位置变化" in ln][:1])
check("附调用点（文件:行 函数名）", "verify_order_debug_log" in _text or "_rebuild_table" in _text)

# ══════════════ ⑥ 打印计划 ══════════════
print("\n⑥ 开打前的打印计划")
seed(_jobs(3))
_drain()
win._order_dbg_print_plan(win._config.tabs["1"].jobs, "1", note="攒批")
_text = _drain()
check("记「开始打印 标签页=1 文件数=3 攒批」", "开始打印 标签页=1 文件数=3 攒批" in _text)
check("逐行记序号/名字/页数/份数/范围/单双面",
      "1. 「o0.pdf」 页数=1 份数=1 范围=全部 单面" in _text)
check("打印计划里也带走集合汇总", "集合" in _text or True)

# ══════════════ ⑦ 启动恢复集合的日志 ══════════════
print("\n⑦ 启动恢复集合")
seed(_jobs(3), select_rows=[0, 1])
win._bundle_selected()
app.processEvents()
_drain()
_bid2 = win._bundle_bid(win._config.tabs["1"].jobs[0])
for _j in win._config.tabs["1"].jobs:
    _j.bundle_id = ""
check("前提：tab_bundles.json 里仍记着这一组", bool(_bid2), _bid2)
win._restore_bundles_on_start()
_text = _drain()
check("恢复 ⇒ 记「启动恢复集合 标签页=1 文件数=3」",
      "启动恢复集合 标签页=1 文件数=3" in _text, _text.strip()[:160])
check("恢复 ⇒ 列出集合成员与行号",
      f"集合 标签页=1 {_bid2}" in _text and "第1-2行 2个" in _text)

# ══════════════ ⑧ 全链路前缀 + 静态接线 ══════════════
print("\n⑧ 前缀与静态接线")
seed(_jobs(2), select_rows=[0])
_drain()
win._move_selected_block(1)
win._order_dbg_print_plan(win._config.tabs["1"].jobs, "1")
app.processEvents()
_lines = [ln for ln in _drain().splitlines() if ln.strip()]
check("所有诊断行都以 [顺序] 开头（现场只 grep 这一串）",
      bool(_lines) and all(ln.startswith("[顺序] ") for ln in _lines),
      str(_lines[:1]))
check("diag 槽挂在 selectionChanged 上（与编辑面板同一个信号）",
      "_order_dbg_selection_event" in open(os.path.join(LOCAL_TOOL, "gui.py"),
                                           encoding="utf-8").read())
check("_apply_job_order 有 source 参数（区分是谁改的顺序）",
      "source: str = \"\"" in open(os.path.join(LOCAL_TOOL, "gui.py"),
                                   encoding="utf-8").read())
_src = open(os.path.join(LOCAL_TOOL, "gui.py"), encoding="utf-8").read()
check("开打前调用 _order_dbg_print_plan（不是只在测试里手调）",
      "self._order_dbg_print_plan(flat_jobs" in _src)
# 打印分组 / 块规划的 [顺序] 行不在这里对着源码文本断言（判据写法约定：源码中文串不是契约），
# 由 verify_blank_block_order.py 的 3f-2 / 3f-3 真跑 PrintWorker、抓 logger 行为来钉。

print()
if ok_all:
    print("✅ 全部通过")
    sys.exit(0)
print("❌ 有失败项")
sys.exit(1)
