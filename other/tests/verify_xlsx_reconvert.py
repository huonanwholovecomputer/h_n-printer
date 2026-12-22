# -*- coding: utf-8 -*-
"""验收脚本 · 表格版式「待应用」+ 手动重导 + 转换单飞（2026-12-01，offscreen，不碰真打印机）

用户口径（2026-12-01）：表格版式面板里的页边距/页眉页脚/纸张是**数字框与下拉**，
以前每改一下（`valueChanged` 就 `_auto_apply_edit`）就立刻作废旧 PDF、排队重导整表 ——
拖一次页边距就是几秒的转换、日志刷屏；用户「改完又改回去」还白转两遍。

现在改成两段式：
  · 改版式 ⇒ `job.render_dirty = True`（**不动** `cached_pdf`、不排队重导），
    页数列先标一个 `⟳` 说明"待应用"；
  · 真重导只发生在两个时刻：「⟳ 应用并重新转换」按钮、或下一次「开始打印」前
    （后者静默、不弹窗，导完自动续上这次打印，见 `_apply_render_dirty_gate`）；
  · 同一个文件在飞时再点按钮 ⇒ 不排队、不取消（取消会删掉正在打印要用的 PDF），
    只记一次 respin，等这一轮收尾再按最新参数跑一次（转换单飞）。

本脚本验的正是上面四条，全部用桩 worker（`gui.ConvertWorker` 换成计数假类），不跑真相���：

  ① 改 margin ⇒ `render_dirty=True`、`cached_pdf` 不变、**没有**起 worker、页数列带 ⟳；
  ② 点「⟳ 应用并重新转换」⇒ dirty 清零 + 起 1 个 worker；
  ③ 同文件在飞时再点 ⇒ inflight 仍 1、respin 记 1（不新建 worker）；
  ④ worker 完成 ⇒ respin 自动再跑**一次**、且只跑一次；
  ⑤ 打印前 dirty ⇒ 先静默重导（按钮显示"正在按新参数转换…"，**不弹任何框**）、
     转完自动继续打印；
  ⑥ 非表格文件改参数不受影响（不置 dirty、不拦截打印）；
  ⑦ 参数没真的变（`_after == _before`）⇒ 不置 dirty；
  ⑧ 静态断言：xlsx 分支里不许再出现 `render_changed.append(row)` / `cached_pdf=""`
     （变异自证：把它加回去必红 —— 这正是 2026-12-01 之前的老写法）。

    python other/tests/verify_xlsx_reconvert.py     # exit 0 = 全绿
"""
import io
import os
import sys
import tempfile

sys.stdout = io.TextIOWrapper(sys.stdout.buffer, encoding="utf-8", errors="replace",
                              line_buffering=True)

REPO = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
LOCAL_TOOL = os.path.join(REPO, "local_print_tool")

_SANDBOX = tempfile.mkdtemp(prefix="hn_xlsx_reconvert_")
os.environ["APPDATA"] = _SANDBOX                  # 用户数据目录 → 沙箱（不碰真实配置）
os.environ.setdefault("QT_QPA_PLATFORM", "offscreen")
sys.path.insert(0, LOCAL_TOOL)
os.chdir(LOCAL_TOOL)

from PySide6.QtCore import QItemSelectionModel  # noqa: E402
from PySide6.QtWidgets import QApplication  # noqa: E402

_app = QApplication.instance() or QApplication([])

import converter as _converter  # noqa: E402
# 引擎可用性探测会真的 Dispatch COM（离屏里慢、还会拉起 wps.exe 残留）→ 桩掉
_converter.get_available_engines = lambda: {"word": True, "wps": True, "libreoffice": True}

import gui  # noqa: E402
import paths  # noqa: E402
from printer_config import PrintJob, TabSettings  # noqa: E402

# 模态框：既记录（证明"没弹框"），也自动回"好"，绝不卡住离屏会话
DIALOGS: list[str] = []


def _dlg(kind):
    def _f(*a, **k):
        DIALOGS.append(kind)
        return gui.QMessageBox.Yes
    return staticmethod(_f)


gui.QMessageBox.question = _dlg("question")
gui.QMessageBox.warning = _dlg("warning")
gui.QMessageBox.information = _dlg("information")

ok_all = True


def check(name, cond, detail=""):
    global ok_all
    if not cond:
        ok_all = False
    print(f"[{'PASS' if cond else 'FAIL'}] {name}" + (f"  -- {detail}" if detail else ""))


def head(title):
    print(f"\n=== {title} ===")


# ============================================================
# 桩：把 ConvertWorker 换成只记账的假类（start() 不做事，isRunning() 可控）
# ============================================================
CREATED: list = []


class _Sig:
    """最小信号替身：只支持 connect / disconnect / emit。"""

    def __init__(self):
        self.slots = []

    def connect(self, fn):
        self.slots.append(fn)

    def disconnect(self):
        self.slots.clear()

    def emit(self, *args):
        for fn in list(self.slots):
            fn(*args)


class FakeConvertWorker:
    """签名必须与真实 ConvertWorker 一致（`tests/verify_office_automation_security.py`
    的正则也钉着它）；这里只需 `_file_path` / `isRunning` / `start` / `cancel` / `wait`。"""

    def __init__(self, row, file_path, engine, source_md5="", from_cloud=False,
                 allow_cloud_com=False):
        self.row = row
        self._file_path = file_path
        self.engine = engine
        self._running = False
        self._opts = None
        self.finished = _Sig()
        CREATED.append(self)

    def set_print_options(self, print_options=None):
        self._opts = dict(print_options) if isinstance(print_options, dict) else None

    def start(self):
        self._running = True

    def isRunning(self):
        return self._running

    def cancel(self):
        self._running = False

    def wait(self, ms=0):
        return True

    def terminate(self):
        self._running = False

    def complete(self, pdf="", pages=3):
        """模拟转换收尾：先置非运行，再发 finished（真实线程此时已退出）。"""
        self._running = False
        self.finished.emit(self.row, self._file_path, pdf or PDF1, pages, "portrait")


PDF1 = os.path.join(_SANDBOX, "converted.pdf")
with open(PDF1, "wb") as _f:
    _f.write(b"%PDF-1.4\n% fake\n")

gui.ConvertWorker = FakeConvertWorker

# ============================================================
# 主窗口 + 种子数据
# ============================================================
XLSX1 = os.path.join(_SANDBOX, "月报.xlsx")
with open(XLSX1, "wb") as _f:
    _f.write(b"not a real xlsx: \xe6\x9c\x88\xe6\x8a\xa5\n")   # 只认后缀，内容无关
DOCX1 = os.path.join(_SANDBOX, "说明.docx")
with open(DOCX1, "wb") as _f:
    _f.write(b"not a real docx\n")

win = gui.MainWindow(config_path=paths.config_path())
win.resize(1400, 900)
win.show()
_app.processEvents()
win._has_members = lambda: True          # 单元测试宿主：跳过"必须先加成员"的入口闸门


def seed(jobs):
    tab = TabSettings()
    tab.jobs = jobs
    win._config.tabs = {"1": tab}
    win._current_tab = "1"
    win._config.active_tab = "1"
    win._rebuild_table()
    win._refresh_tab_display()
    _app.processEvents()
    return jobs


def select_row(row=0):
    win._table.clearSelection()
    win._table.selectionModel().select(
        win._table.model().index(row, 0),
        QItemSelectionModel.Select | QItemSelectionModel.Rows)
    win._on_table_selection()
    _app.processEvents()


def xlsx_job(path=XLSX1, pages=3, **kw):
    return PrintJob(file_path=path, copies=1, duplex="on", duplex_mode="long-edge",
                    page_count=pages, engine="word", xlsx_options={},
                    display_name=os.path.basename(path), **kw)


def set_margin(delta=0.5):
    box = win._xlsx_margins["margin_left_cm"]
    box.setValue(box.value() + delta)
    _app.processEvents()


def reset_env():
    """每个用例之间清干净：inflight / respin / pending / 记账。"""
    CREATED.clear()
    DIALOGS.clear()
    win._convert_inflight.clear()
    win._convert_respin.clear()
    win._pending_start_after_reconvert = None
    win._pending_render_rows = {}          # 懒创建属性，这里直接建好再清
    win._render_scheduled = False


# ============================================================
# ① 改 margin ⇒ 只置 dirty，不重导
# ============================================================
head("① 改版式只置「待应用」，不重导、不作废旧 PDF")

reset_env()
jobs = seed([xlsx_job()])
select_row(0)
check("① 前置：表格任务被识别为表格（面板可见）",
      win._job_is_spreadsheet(jobs[0]) and win._xlsx_panel_shown is True,
      f"spreadsheet={win._job_is_spreadsheet(jobs[0])} shown={win._xlsx_panel_shown}")

_old_pdf = jobs[0].cached_pdf
set_margin(0.5)
check("① 改 margin ⇒ job.render_dirty 置位", jobs[0].render_dirty is True,
      f"render_dirty={jobs[0].render_dirty}")
check("① 改 margin ⇒ 旧 PDF 不被作废（cached_pdf 原样保留）",
      jobs[0].cached_pdf == _old_pdf, f"{jobs[0].cached_pdf!r}")
check("① 改 margin ⇒ 没有起任何转换 worker", len(CREATED) == 0,
      f"workers={len(CREATED)}")
_txt = win._table.item(0, gui.MainWindow.COL_PAGES).text()
_tip = win._table.item(0, gui.MainWindow.COL_PAGES).toolTip()
check("① 页数列带 ⟳ 标记（提示「待应用」）", "⟳" in _txt, f"{_txt!r}")
check("① 页数 tooltip 说明怎么重导", "重新转换" in _tip, f"{_tip[:80]!r}")

# ============================================================
# ② 点按钮 ⇒ dirty 清零 + 起 1 个 worker
# ============================================================
head("②「⟳ 应用并重新转换」⇒ 清零待应用标记并起 1 个转换")

DIALOGS.clear()
win._xlsx_reconvert_btn.click()
_app.processEvents()
check("② 点按钮 ⇒ dirty 清零", jobs[0].render_dirty is False,
      f"render_dirty={jobs[0].render_dirty}")
check("② 点按钮 ⇒ 起了 1 个转换 worker", len(CREATED) == 1, f"workers={len(CREATED)}")
check("② 点按钮 ⇒ inflight 登记 1 条", len(win._convert_inflight) == 1,
      f"inflight={len(win._convert_inflight)}")
check("② 点按钮 ⇒ 没弹任何框（静默重导）", not DIALOGS, f"dialogs={DIALOGS}")

# ============================================================
# ③ 同文件在飞再点 ⇒ inflight 仍 1、respin 记 1
# ============================================================
head("③ 在飞时再点 ⇒ 单飞：不新建 worker，只记一次 respin")

set_margin(0.5)                                   # 又改了一次版式
check("③ 在飞时再改 ⇒ dirty 重新置位", jobs[0].render_dirty is True)
win._xlsx_reconvert_btn.click()
_app.processEvents()
check("③ 点按钮 ⇒ 仍未新建 worker（inflight 抢占）", len(CREATED) == 1,
      f"workers={len(CREATED)}")
check("③ inflight 仍只有 1 条", len(win._convert_inflight) == 1,
      f"inflight={len(win._convert_inflight)}")
check("③ respin 记了 1 次", list(win._convert_respin.values()) == [1],
      f"respin={win._convert_respin}")
check("③ 在飞时被拦 ⇒ dirty 已清（不会永远挂着）", jobs[0].render_dirty is False)

# ============================================================
# ④ worker 完成 ⇒ respin 只再跑一次
# ============================================================
head("④ 第一轮收尾 ⇒ 按最新参数补跑一次，且只补一次")

CREATED[0].complete()
_app.processEvents()
check("④ 收尾后补跑了 1 个新 worker", len(CREATED) == 2, f"workers={len(CREATED)}")

CREATED[1].complete()
_app.processEvents()
check("④ 补跑的那一轮收尾 ⇒ 不再继续补跑（只跑一次）", len(CREATED) == 2,
      f"workers={len(CREATED)}")
check("④ respin 队列已清空", not win._convert_respin, f"respin={win._convert_respin}")

# 缓存命中也要能收尾（不产生 finished 信号）：这里只验 inflight 清空后不残留
check("④ 收尾后 inflight 为空", not win._convert_inflight, f"inflight={win._convert_inflight}")

# ============================================================
# ⑤ 打印前 dirty ⇒ 先静默重导、转完自动续打
# ============================================================
head("⑤ 开始打印前 dirty ⇒ 先静默重导（不弹框），转完自动继续")

reset_env()
jobs = seed([xlsx_job(pages=3)])
select_row(0)
set_margin(0.5)
check("⑤ 前置：打印前 dirty", jobs[0].render_dirty is True)
check("⑤ 前置：还没有 worker", len(CREATED) == 0)

_real_start = win._start_print_worker
_start_calls: list[dict] = []


def _spy_start(flat_jobs, tab_key=None, stack_entry=None, interactive=True):
    """第一次调用走**真方法**（验闸门本身），之后只记账（不真打印）。"""
    _start_calls.append({"n": len(flat_jobs), "tab_key": tab_key,
                         "stack_entry": stack_entry, "interactive": interactive})
    if len(_start_calls) == 1:
        return _real_start(flat_jobs, tab_key=tab_key, stack_entry=stack_entry,
                           interactive=interactive)
    return True


win._start_print_worker = _spy_start
try:
    _ret = win._start_print_worker([jobs[0]], tab_key="1")
    _app.processEvents()
    check("⑤ 打印请求被受理（返回 True，不是失败）", _ret is True, f"ret={_ret}")
    check("⑤ 打印请求被拦下：起了 1 个重导 worker", len(CREATED) == 1,
          f"workers={len(CREATED)}")
    check("⑤ 按钮显示「正在按新参数转换…」",
          "正在按新参数转换" in win._btn_start.text(), f"{win._btn_start.text()!r}")
    check("⑤ 按钮被禁用（防连点）", win._btn_start.isEnabled() is False)
    check("⑤ 记下了这次打印请求（等重导完续上）",
          isinstance(win._pending_start_after_reconvert, dict))
    check("⑤ 没弹任何确认框（无人值守不能卡）", not DIALOGS, f"dialogs={DIALOGS}")

    CREATED[0].complete()
    _app.processEvents()
    check("⑤ 重导收尾 ⇒ 自动续上这次打印（第二次调用）", len(_start_calls) == 2,
          f"calls={_start_calls}")
    check("⑤ 续打沿用原来的 tab_key / stack_entry / interactive",
          len(_start_calls) == 2
          and _start_calls[1]["tab_key"] == "1"
          and _start_calls[1]["stack_entry"] is None
          and _start_calls[1]["interactive"] is True,
          f"{_start_calls[-1]}")
    check("⑤ 续打后待办清空", win._pending_start_after_reconvert is None)
    check("⑤ 按钮文案已复位（不再是「正在转换」）",
          "正在按新参数转换" not in win._btn_start.text(),
          f"{win._btn_start.text()!r}")
finally:
    win._start_print_worker = _real_start

# ============================================================
# ⑥ 非表格文件不受影响
# ============================================================
head("⑥ 非表格文件：不置 dirty、不被打印闸门拦下")

reset_env()
jobs = seed([PrintJob(file_path=DOCX1, copies=1, duplex="on", page_count=2,
                      engine="word", display_name="说明.docx")])
select_row(0)
check("⑥ 前置：docx 不是表格", win._job_is_spreadsheet(jobs[0]) is False)
win._edit_copies.setValue(2)
_app.processEvents()
check("⑥ 改 docx 参数 ⇒ 不置 render_dirty", jobs[0].render_dirty is False,
      f"render_dirty={jobs[0].render_dirty}")
check("⑥ 改 docx 参数 ⇒ 没起转换 worker", len(CREATED) == 0, f"workers={len(CREATED)}")

# 就算 dirty 被误挂到 docx 上，闸门也只认表格文件（不许把 docx 打印拦下来）
_j = jobs[0]
_j.render_dirty = True
_blocked = win._apply_render_dirty_gate([_j], "1", None, True)
check("⑥ docx 上误挂 dirty 也不会被闸门拦下", _blocked is False, f"blocked={_blocked}")
check("⑥ 误挂的 dirty 不产生待续打记录", win._pending_start_after_reconvert is None)
_j.render_dirty = False

# ============================================================
# ⑦ 参数没真的变 ⇒ 不置 dirty
# ============================================================
head("⑦ 版式参数没变（_after == _before）⇒ 不置 dirty")

reset_env()
jobs = seed([xlsx_job(pages=3)])
select_row(0)
win._auto_apply_edit()          # 值没动，只是重放一次应用
_app.processEvents()
check("⑦ 参数没变 ⇒ render_dirty 仍 False", jobs[0].render_dirty is False,
      f"render_dirty={jobs[0].render_dirty}")
check("⑦ 参数没变 ⇒ 不起 worker", len(CREATED) == 0, f"workers={len(CREATED)}")

# ============================================================
# ⑧ 静态断言 + 变异自证
# ============================================================
head("⑧ 静态断言：xlsx 分支不许当场重导；字段必须是瞬态")

_src_path = os.path.join(LOCAL_TOOL, "gui.py")
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from _source_loader import read_gui_tree_text  # noqa: E402
_src = read_gui_tree_text().replace("_GUI.", "")

# 表格分支 = 「表格版式：只写表格文件」到「# 更新表格行显示」之间那段
_start = _src.find("# 表格版式：只写表格文件")
_end = _src.find("# 更新表格行显示", _start)
_branch = _src[_start:_end] if _start >= 0 and _end > _start else ""
check("⑧ 找到表格版式分支源码", bool(_branch), f"len={len(_branch)}")
check("⑧ 分支里置的是 render_dirty", "job.render_dirty = True" in _branch)
check("⑧ 变异自证：分支里**不许**再 render_changed.append(row)（老写法必红）",
      "render_changed.append(row)" not in _branch)
check("⑧ 变异自证：分支里**不许**再清了 cached_pdf（旧 PDF 要留着给打印用）",
      "cached_pdf" not in _branch)

import inspect  # noqa: E402

_pj_src = inspect.getsource(gui.PrintJob)
check("⑧ PrintJob 有 render_dirty 瞬态字段", "render_dirty" in _pj_src)
_td = gui.PrintJob(file_path=XLSX1).to_dict()
check("⑧ render_dirty 不进 to_dict()（重启后磁盘 PDF 就是当前版本）",
      "render_dirty" not in _td, f"keys={sorted(_td)[:6]}…")

# 按钮与曲线都在
check("⑧ 按钮 objectName = xlsxReconvertBtn",
      getattr(win._xlsx_reconvert_btn, "objectName")() == "xlsxReconvertBtn",
      win._xlsx_reconvert_btn.objectName())
check("⑧ 按钮进了 _xlsx_widgets（冻结页会跟着置灰）",
      win._xlsx_reconvert_btn in (win._xlsx_widgets or []))
check("⑧ 打印入口里调了闸门",
      "_apply_render_dirty_gate" in inspect.getsource(gui.MainWindow._start_print_worker))
check("⑧ 收尾槽调了续打", "_maybe_resume_pending_start" in _src)

# 冻结页不许重导
reset_env()
jobs = seed([xlsx_job(pages=3)])
select_row(0)
set_margin(0.5)
win._tab_frozen_state = getattr(win, "_tab_frozen_state", {})
_orig_frozen = win._is_current_tab_frozen
win._is_current_tab_frozen = lambda *a, **k: True
try:
    n = win._on_xlsx_reconvert_clicked()
    _app.processEvents()
    check("⑧ 冻结标签页点按钮 ⇒ 不重导（返回 0）", n == 0 and len(CREATED) == 0,
          f"n={n} workers={len(CREATED)}")
finally:
    win._is_current_tab_frozen = _orig_frozen

# ============================================================
print("\n" + ("=" * 60))
print("全部通过" if ok_all else "存在失败项")
sys.exit(0 if ok_all else 1)
