# -*- coding: utf-8 -*-
"""验收 · 拆单打印常驻窗（2026-12-31 用户要求：一个窗口跑完整段拆单流程）。

覆盖：
  1) SplitPrintDialog 状态机（空白页拆单四阶段 + 大作业分块两阶段）：
     按钮回执 / 「以后不再问」 / 关窗语义 / 打印中关窗无效 / 进度更新；
  2) MainWindow 接线（拿真方法 + 假宿主）：blank_split_ask / split_pickup /
     split_stage 全部驱动**同一个**窗口对象，progress 同步到该窗口；
  3) PrintWorker：big_job_interactive 开关、_big_job_kwargs 是否挂回调、
     _big_chunk_gate 的确认 / 取消 / 非交互直放行 / 拆单子批次不抢窗；
  4) 静态：拆单询问与取纸不再弹 QMessageBox。

    python other/tests/verify_split_print_window.py     # exit 0 = 全绿
"""
import io
import os
import sys
import tempfile
import threading
import time

sys.stdout = io.TextIOWrapper(sys.stdout.buffer, encoding="utf-8", errors="replace",
                              line_buffering=True)

REPO = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
LOCAL_TOOL = os.path.join(REPO, "local_print_tool")
_SANDBOX = tempfile.mkdtemp(prefix="hn_split_window_")
os.environ["APPDATA"] = _SANDBOX
os.environ.setdefault("QT_QPA_PLATFORM", "offscreen")
sys.path.insert(0, LOCAL_TOOL)
os.chdir(LOCAL_TOOL)

from PySide6.QtWidgets import QApplication  # noqa: E402

_app = QApplication.instance() or QApplication([])

import gui  # noqa: E402
import blank_split  # noqa: E402
from printer_config import PrinterConfig  # noqa: E402

ok_all = True


def check(name, cond, detail=""):
    global ok_all
    if not cond:
        ok_all = False
    print(f"[{'PASS' if cond else 'FAIL'}] {name}" + (f"  -- {detail}" if detail else ""))


def _has(widget, text):
    return text in widget.text()


def _cleanup(*dialogs):
    for d in dialogs:
        try:
            d.finish()
            d.deleteLater()
        except Exception:
            pass


# ── 素材：与「空白页率 22%（268 张里 60 张背面空）」同一口径 ──
_stat = blank_split.summarize([
    blank_split.FileEntry("simplex_60p.pdf", tuple(range(1, 61)), duplex=False),
    blank_split.FileEntry("duplex_416p.pdf", tuple(range(1, 417))),
])
ASK = {
    "hint": blank_split.describe(_stat, 0.40, 30), "threshold": 0.40, "min_blanks": 30,
    "sheets": _stat.sheets, "blanks": _stat.blanks, "percent": _stat.percent,
    "singles": len(_stat.simplex_labels), "duplex": len(_stat.duplex_labels),
    "manual_duplex": True,
}
PICKUP = {"sheets": 60, "files": 1, "manual_duplex": True}
TOTAL_SIDES = 476

print("=== 1) SplitPrintDialog 状态机 ===")
_dialogs = []

# 1a) 询问 → 拆成两次（勾「以后不再问」）
d1 = gui.SplitPrintDialog()
_dialogs.append(d1)
_got1 = []
d1.split_choice.connect(lambda c, r: _got1.append((c, r)))
d1.show_blank_ask(ASK)
d1.show()
_app.processEvents()
check("初始态：blank / ask，主副按钮与「以后不再问」可见、主按钮可点",
      d1.current_mode() == "blank" and d1.current_stage() == "ask"
      and d1._btn_primary.isEnabled() and not d1._btn_primary.isHidden()
      and d1._btn_secondary.isEnabled() and not d1._btn_secondary.isHidden()
      and not d1._remember.isHidden())
check("询问态文案带齐 268 张 / 60 张背面空 / 22% 与两个阈值",
      _has(d1._detail, "268") and _has(d1._detail, "60")
      and _has(d1._detail, "22%") and _has(d1._detail, "张数 ≥30 张"), d1._detail.text())
check("询问态主按钮文案：拆成两次（推荐）", _has(d1._btn_primary, "拆成两次（推荐）"))
d1._remember.setChecked(True)
d1._btn_primary.click()
check("★ 点「拆成两次（推荐）」⇒ split_choice('split', remember=True)",
      _got1 == [("split", True)], str(_got1))
check("点过之后按钮置灰（防重复回执）", not d1._btn_primary.isEnabled())

# 1b) 询问 → 仍一次打完
d2 = gui.SplitPrintDialog()
_dialogs.append(d2)
_got2 = []
d2.split_choice.connect(lambda c, r: _got2.append((c, r)))
d2.show_blank_ask(ASK)
d2.show()
_app.processEvents()
d2._btn_secondary.click()
check("★ 点「仍一次打完」⇒ split_choice('whole', False) 且窗口收起",
      _got2 == [("whole", False)] and d2.isHidden(), str(_got2))

# 1c) 询问态关窗 = 仍一次打完（旧 QMessageBox 语义）
d3 = gui.SplitPrintDialog()
_dialogs.append(d3)
_got3 = []
d3.split_choice.connect(lambda c, r: _got3.append((c, r)))
d3.show_blank_ask(ASK)
d3.show()
_app.processEvents()
d3.close()
_app.processEvents()
check("★ 询问态关窗（X / Esc）⇒ 仍一次打完，绝不擅自拆单",
      _got3 == [("whole", False)] and d3.isHidden(), str(_got3))

# 1d) 打印单面组：窗口常驻 + 进度 + 关窗无效
d4 = gui.SplitPrintDialog()
_dialogs.append(d4)
_split4, _pick4 = [], []
d4.split_choice.connect(lambda c, r: _split4.append((c, r)))
d4.pickup_choice.connect(lambda t: _pick4.append(t))
d4.show_blank_ask(ASK)
d4.show()
_app.processEvents()
d4._btn_primary.click()
d4.show_blank_printing("simplex", {"files": 1, "sheets": 60})
_app.processEvents()
check("★ 打印第 1/2 批：窗口常驻、进度条可见、主按钮禁用并显示「正在打印」",
      d4.current_stage() == "printing_simplex"
      and _has(d4._status, "正在打印第 1/2 批：只需单面的文件")
      and not d4._btn_primary.isEnabled() and not d4._progress_box.isHidden()
      and _has(d4._btn_primary, "正在打印，请稍候"))
d4.set_progress(34, TOTAL_SIDES)
check("进度同步：已送 34 / 476 面",
      d4._progress.maximum() == TOTAL_SIDES and d4._progress.value() == 34
      and _has(d4._progress_text, "34 / 476"))
d4.close()
_app.processEvents()
check("★ 打印中关窗无效：窗口还在、阶段不变、不发任何回执",
      d4.isVisible() and d4.current_stage() == "printing_simplex"
      and len(_split4) == 1 and _pick4 == [], str((_split4, _pick4)))

# 1e) 取纸确认 → 已取走；同一窗口切到第 2/2 批
d4.show_blank_pickup(PICKUP)
_app.processEvents()
check("★ 取纸确认在同一个窗口：stage=pickup、进度条收起、主按钮=已取走开始打印双面文件",
      d4.current_stage() == "pickup" and d4._progress_box.isHidden()
      and _has(d4._btn_primary, "已取走，开始打印双面文件")
      and not d4._btn_primary.isHidden() and d4._btn_primary.isEnabled(),
      d4._btn_primary.text())
check("取纸副按钮：还没取走，照打", _has(d4._btn_secondary, "还没取走，照打"))
d4._btn_primary.click()
check("★ 点「已取走，开始打印双面文件」⇒ pickup_choice(True)", _pick4 == [True], str(_pick4))
d4.show_blank_printing("rest", {"files": 1, "sheets": 208})
_app.processEvents()
check("★ 同一窗口切到第 2/2 批（需要双面的文件）",
      d4.current_stage() == "printing_rest"
      and _has(d4._status, "正在打印第 2/2 批：需要双面的文件")
      and not d4._progress_box.isHidden())

# 1f) 取纸确认 → 还没取走；关窗 = 照打
d5 = gui.SplitPrintDialog()
_dialogs.append(d5)
_pick5 = []
d5.pickup_choice.connect(lambda t: _pick5.append(t))
d5.show_blank_pickup(PICKUP)
d5.show()
_app.processEvents()
d5._btn_secondary.click()
check("点「还没取走，照打」⇒ pickup_choice(False)", _pick5 == [False], str(_pick5))
d6 = gui.SplitPrintDialog()
_dialogs.append(d6)
_pick6 = []
d6.pickup_choice.connect(lambda t: _pick6.append(t))
d6.show_blank_pickup(PICKUP)
d6.show()
_app.processEvents()
d6.close()
_app.processEvents()
check("取纸态关窗 ⇒ pickup_choice(False)（照打、不扣台账）",
      _pick6 == [False] and d6.isHidden(), str(_pick6))

# 1g) 大作业分块：打印中 → 出完等确认下一块
d7 = gui.SplitPrintDialog()
_dialogs.append(d7)
_chunks7 = []
d7.chunk_continue.connect(lambda g: _chunks7.append(g))
d7.show_big_job_printing({"index": 1, "total": 6, "sides": 40, "all_sides": 220})
d7.show()
_app.processEvents()
check("★ 大作业分块：标题 / 步骤条 / 正在打印第 1 / 6 块 / 主按钮禁用",
      d7.current_mode() == "big_job" and d7.current_stage() == "big_printing"
      and _has(d7._title, "大作业分块打印") and _has(d7._steps, "第1块")
      and _has(d7._status, "正在打印第 1 / 6 块")
      and not d7._btn_primary.isEnabled() and not d7._progress_box.isHidden())
d7.set_progress(18, 220)
check("大作业进度同步：18 / 220 面",
      d7._progress.value() == 18 and d7._progress.maximum() == 220)
d7.show_big_job_wait({"index_done": 1, "total": 6, "next_index": 2,
                      "sides_done": 40, "next_sides": 40, "all_sides": 220,
                      "drained": True})
_app.processEvents()
check("★ 第 1 块出完：同一窗切 big_wait，主按钮可点=开始打印第 2 / 6 块，副按钮隐藏",
      d7.current_stage() == "big_wait" and d7._btn_primary.isEnabled()
      and _has(d7._btn_primary, "开始打印第 2 / 6 块")
      and d7._btn_secondary.isHidden()
      and _has(d7._status, "第 1 / 6 块已出完"), d7._btn_primary.text())
d7.close()
_app.processEvents()
check("★ 等确认下一块时关窗无效：窗口还在、未发 chunk_continue",
      d7.isVisible() and _chunks7 == [], str(_chunks7))
d7._btn_primary.click()
check("★ 点「开始打印第 2 / 6 块」⇒ chunk_continue(True)，按钮随即置灰",
      _chunks7 == [True] and not d7._btn_primary.isEnabled(), str(_chunks7))
d7.finish()
check("finish() 收窗（stage=done，隐藏）",
      d7.isHidden() and d7.current_stage() == "done")
check("关掉的窗口可复用（同一对象再开 ask）",
      (d7.show_blank_ask(ASK) or True) and d7.current_stage() == "ask")


print("\n=== 2) MainWindow 接线：所有拆单信号驱动同一个窗口 ===")


class _FakeWorker:
    def __init__(self):
        self.calls = []

    def confirm_blank_split(self, choice, remember=False):
        self.calls.append(("blank_split", choice, bool(remember)))

    def confirm_split_pickup(self, taken=True):
        self.calls.append(("pickup", bool(taken)))

    def confirm_big_job_chunk(self, go=True):
        self.calls.append(("chunk", bool(go)))


class _Host:
    _ensure_split_dialog = gui.MainWindow._ensure_split_dialog
    _show_split_dialog = gui.MainWindow._show_split_dialog
    _hide_split_dialog = gui.MainWindow._hide_split_dialog
    _on_blank_split_ask = gui.MainWindow._on_blank_split_ask
    _on_split_pickup = gui.MainWindow._on_split_pickup
    _on_split_stage = gui.MainWindow._on_split_stage
    _on_split_dialog_choice = gui.MainWindow._on_split_dialog_choice
    _on_split_dialog_pickup = gui.MainWindow._on_split_dialog_pickup
    _on_split_dialog_chunk = gui.MainWindow._on_split_dialog_chunk
    _on_progress = gui.MainWindow._on_progress

    def __init__(self):
        self._worker = _FakeWorker()
        self._config = PrinterConfig()
        self._split_dialog = None
        self.saved = 0
        self.logs = []
        # _on_progress 需要的三个控件替身
        self._progress_bar = _Bar()
        self._status_label = _Label()

    def _place_resident_window(self, dlg):
        pass

    def _save_config(self):
        self.saved += 1

    def _log(self, s):
        self.logs.append(s)


class _Bar:
    def __init__(self):
        self.maximum = self.value = 0

    def setMaximum(self, v):
        self.maximum = v

    def setValue(self, v):
        self.value = v


class _Label:
    def __init__(self):
        self.text = ""

    def setText(self, s):
        self.text = s


h = _Host()
h._on_blank_split_ask(ASK)
_app.processEvents()
_hd = h._split_dialog
check("★ blank_split_ask → 建一个常驻窗并显示在 ask 阶段",
      _hd is not None and _hd.isVisible() and _hd.current_stage() == "ask")
_hd._remember.setChecked(True)
_hd._btn_primary.click()
check("★ 窗口「拆成两次 + 记住」→ worker.confirm_blank_split('split', True) + 落盘",
      h._worker.calls[-1] == ("blank_split", "split", True)
      and h._config.blank_split_ask is False and h.saved == 1, str(h._worker.calls))
h._on_split_stage({"mode": "blank", "stage": "printing_simplex",
                   "files": 1, "sheets": 60})
_app.processEvents()
check("★ printing_simplex 阶段更新到同一个窗口（不新建、不弹新框）",
      h._split_dialog is _hd and _hd.current_stage() == "printing_simplex"
      and _hd.isVisible())
h._on_progress(34, TOTAL_SIDES, "正在打印")
check("_on_progress 同步拆单窗进度条（34 / 476）",
      _hd._progress.value() == 34 and _hd._progress.maximum() == TOTAL_SIDES)
h._on_split_pickup(PICKUP)
_app.processEvents()
check("★ split_pickup → 同一窗口切取纸确认，stage=pickup",
      h._split_dialog is _hd and _hd.current_stage() == "pickup")
_hd._btn_primary.click()
check("★ 取纸窗主按钮 → worker.confirm_split_pickup(True)",
      h._worker.calls[-1] == ("pickup", True), str(h._worker.calls))
h._on_split_stage({"mode": "blank", "stage": "printing_rest",
                   "files": 1, "sheets": 208})
_app.processEvents()
check("★ printing_rest → 同一窗口切第 2/2 批",
      _hd.current_stage() == "printing_rest" and h._split_dialog is _hd)
h._on_split_stage({"mode": "blank", "stage": "aborted"})
check("aborted 阶段 → 收窗（集合被捆住等原因不拆）", _hd.isHidden())

# 大作业分块：同一个窗口对象切 big_job 模式
h._on_split_stage({"mode": "big_job", "stage": "printing",
                   "index": 1, "total": 6, "sides": 40, "all_sides": 220})
_app.processEvents()
check("★ 大作业 printing 复用同一个窗口对象（mode=big_job）",
      h._split_dialog is _hd and _hd.isVisible() and _hd.current_mode() == "big_job"
      and _hd.current_stage() == "big_printing")
h._on_split_stage({"mode": "big_job", "stage": "waiting_next",
                   "index_done": 1, "total": 6, "next_index": 2,
                   "sides_done": 40, "next_sides": 40, "all_sides": 220,
                   "drained": True})
_app.processEvents()
check("★ 大作业 waiting_next → 同窗等确认", _hd.current_stage() == "big_wait")
_hd._btn_primary.click()
check("★ 大作业窗主按钮 → worker.confirm_big_job_chunk(True)",
      h._worker.calls[-1] == ("chunk", True), str(h._worker.calls))
h._on_split_stage({"mode": "big_job", "stage": "done"})
check("大作业 done → 收窗", _hd.isHidden())

# 窗口更新抛异常时必须放行（大作业不能卡死在等确认）
h._worker.calls.clear()
_orig_wait = _hd.show_big_job_wait


def _boom(_p):
    raise RuntimeError("窗口更新失败")


_hd.show_big_job_wait = _boom
h._on_split_stage({"mode": "big_job", "stage": "waiting_next",
                   "index_done": 2, "total": 6, "next_index": 3,
                   "sides_done": 40, "next_sides": 40, "all_sides": 220})
check("★ 窗口更新异常 fail-open：回执 worker 继续下一块（不卡死打印）",
      h._worker.calls and h._worker.calls[-1] == ("chunk", True), str(h._worker.calls))
_hd.show_big_job_wait = _orig_wait
_hd.finish()
_hd.deleteLater()
h._split_dialog = None


print("\n=== 3) PrintWorker：大作业分块回调开关与回执 ===")
_w = gui.PrintWorker(jobs=[], printer_name="Fake Print", duplex_mode="long-edge",
                     keep_temp_pdf=False, render_dpi=200,
                     blank_split_interactive=False, big_job_interactive=True)
_kw = _w._big_job_kwargs()
check("★ 交互式 worker：_big_job_kwargs 带 on_chunk_start / chunk_gate",
      callable(_kw.get("on_chunk_start")) and callable(_kw.get("chunk_gate")))
_w._on_big_chunk_start({"index": 2, "total": 3, "sides": 40, "all_sides": 120})
_stages = []
_w.split_stage.connect(lambda p: _stages.append(dict(p or {})))
_w._on_big_chunk_start({"index": 2, "total": 3, "sides": 40, "all_sides": 120})
check("★ chunk start → split_stage(mode=big_job, stage=printing) 带块号/面数",
      bool(_stages) and _stages[-1].get("mode") == "big_job"
      and _stages[-1].get("stage") == "printing" and _stages[-1].get("index") == 2
      and _stages[-1].get("total") == 3 and _stages[-1].get("sides") == 40
      and _stages[-1].get("all_sides") == 120, str(_stages[-1:]))
_w._emit_big_job_done()
check("_emit_big_job_done → split_stage(big_job, done)",
      bool(_stages) and _stages[-1].get("stage") == "done", str(_stages[-1:]))

# 等待确认：信号直连槽里点确认 ⇒ 立刻放行
_w2 = gui.PrintWorker(jobs=[], printer_name="Fake Print", duplex_mode="long-edge",
                      keep_temp_pdf=False, render_dpi=200,
                      blank_split_interactive=False, big_job_interactive=True)
_st2 = []


def _on_stage2(p):
    _st2.append(dict(p or {}))
    if p and p.get("stage") == "waiting_next":
        _w2.confirm_big_job_chunk(True)


_w2.split_stage.connect(_on_stage2)
_go2 = _w2._big_chunk_gate({"index_done": 1, "total": 3, "next_index": 2,
                            "sides_done": 40, "next_sides": 40, "all_sides": 120,
                            "drained": True})
check("★ _big_chunk_gate：发 waiting_next（带下一块面数）→ 确认后返回 True",
      _go2 is True and len(_st2) == 1
      and _st2[0].get("stage") == "waiting_next" and _st2[0].get("index_done") == 1
      and _st2[0].get("next_index") == 2 and _st2[0].get("next_sides") == 40,
      str(_st2))

# 等待确认时取消 ⇒ 返回 False（停止后续分块）
_w3 = gui.PrintWorker(jobs=[], printer_name="Fake Print", duplex_mode="long-edge",
                      keep_temp_pdf=False, render_dpi=200,
                      blank_split_interactive=False, big_job_interactive=True)
_st3 = []
_w3.split_stage.connect(lambda p: _st3.append(dict(p or {})))
_res3 = {}


def _run_gate3():
    _res3["go"] = _w3._big_chunk_gate({"index_done": 1, "total": 3, "next_index": 2,
                                       "sides_done": 40, "next_sides": 40,
                                       "all_sides": 120})


_th3 = threading.Thread(target=_run_gate3, daemon=True)
_th3.start()
_deadline = time.time() + 3.0
while not _st3 and time.time() < _deadline:
    _app.processEvents()
    time.sleep(0.01)
check("等确认时发出 waiting_next 阶段信号", bool(_st3) and _st3[0].get("stage") == "waiting_next",
      str(_st3[:1]))
_w3.cancel()
_th3.join(2.0)
_app.processEvents()
check("★ 等确认时主窗取消 ⇒ _big_chunk_gate 返回 False（停止后续分块）",
      _res3.get("go") is False, str(_res3))

# 非交互（自动/无人值守）：不挂回调，直接放行，保持旧行为
_w4 = gui.PrintWorker(jobs=[], printer_name="Fake Print", duplex_mode="long-edge",
                      keep_temp_pdf=False, render_dpi=200,
                      blank_split_interactive=False, big_job_interactive=False)
_kw4 = _w4._big_job_kwargs()
check("★ 非交互 worker（自动/预约/助手）：不挂分块窗口回调、_big_chunk_gate 立即放行",
      "chunk_gate" not in _kw4 and "on_chunk_start" not in _kw4
      and _w4._big_chunk_gate({"index_done": 1, "total": 3, "next_index": 2}) is True)

# 空白页拆单流程进行中：其子批次不另开大作业分块窗
_w5 = gui.PrintWorker(jobs=[], printer_name="Fake Print", duplex_mode="long-edge",
                      keep_temp_pdf=False, render_dpi=200,
                      blank_split_interactive=True, big_job_interactive=True)
_w5._split_active = True
check("空白页拆单流程进行中：_big_job_kwargs 不挂分块回调（同一个窗口不被抢）",
      "chunk_gate" not in _w5._big_job_kwargs())


print("\n=== 4) 静态：拆单询问 / 取纸不再弹 QMessageBox ===")
import inspect  # noqa: E402

_src_ask = inspect.getsource(gui.MainWindow._on_blank_split_ask)
_src_pick = inspect.getsource(gui.MainWindow._on_split_pickup)
check("★ 拆单询问 / 取纸走 SplitPrintDialog，不再用 QMessageBox",
      "QMessageBox" not in _src_ask and "QMessageBox" not in _src_pick
      and "show_blank_ask" in _src_ask and "show_blank_pickup" in _src_pick)
check("★ 取纸 / 大作业确认分别调 confirm_split_pickup / confirm_big_job_chunk",
      "confirm_split_pickup" in inspect.getsource(gui.MainWindow._on_split_dialog_pickup)
      and "confirm_big_job_chunk" in inspect.getsource(gui.MainWindow._on_split_dialog_chunk))

_cleanup(*_dialogs)

print()
print("全部通过" if ok_all else "有失败项")
sys.exit(0 if ok_all else 1)
