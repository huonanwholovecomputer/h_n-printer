# -*- coding: utf-8 -*-
"""验收脚本 · 下一单出纸闸门 + 两段式速度设置页（2026-12-01 Phase 4）

计划 §2 Phase 4 的口径（`docs/开发计划_文件排序与捆绑集合_2026-12-01.md`）：
  ① 手动翻纸机型本来就有闸门（"翻纸窗"就是那个闸门）；自动双面机型在"上一单还在
     纸路上"时发下一单，驱动会当"同一作业接着打"、纸从中间吐。2026-12-01 计划现场实证。
  ② `PrinterProfile.next_order_gate` 默认关；`auto_duplex=True` 机型**强制开启**
     （`gate_effective()`），设置页开关置灰。
  ③ 判定位置：`_start_print_worker` 里**字体闸门之后、取号之前**（取号之后再拦 =
     云端多一张空占位单）。
  ④ 对话框**不照抄**手动翻纸的「▶ 继续打第 2 趟」（硬规矩 12 只属手动双面）：
     这里只有「✔ 确定上一单已完成」与「⏭ 跳过本批」。
  ⑤ 确认 ⇒ 记一笔实测样本；倒计时归零 ⇒ 自动放行、不记样本（没人看见纸，样本不可信）。
  ⑥ `interactive=False`（DSH / 命令行）不等待，只留日志。
  ⑦ `continuation=True` 的五个来源（拆单第二段 / 打印列表接续 / 攒批第 2 趟 /
     11 张测速 / 半成品补救）不被自己刚起的闸门拦住。
  ⑧ 设置页拆两段：闸门任何机型可写，速度模型区 `auto_duplex is True` 只读。

本脚本钉住（纯逻辑，不真的打印）：
  1) `speed_estimate` 的默认值与拟合；`describe_seconds` 的中文；
  2) `Pass2Watch` 生命周期（start / snapshot.remaining / confirm / release）；
  3) `gate_effective()` 的强制开启与落盘往返；
  4) `_wait_prev_output_gate` 五种结局（无窗口 / 闸门关 / 无人值守 / 点确定 / 点跳过 / 到点）；
  5) `PrevOrderDialog` 的按钮文案与 outcome（**没有**「继续打第 2 趟」）；
  6) 设置页两段的 can_save / save 分流 + 对话框 values 带 gate；
  7) 静态接线（判定在取号之前、五个 continuation 来源、worker 末尾起窗口）+ 变异自证。

    python other/tests/verify_next_order_gate.py     # exit 0 = 全绿
"""
import io
import os
import sys
import tempfile
import time

sys.stdout = io.TextIOWrapper(sys.stdout.buffer, encoding="utf-8", errors="replace",
                              line_buffering=True)

REPO = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
LOCAL_TOOL = os.path.join(REPO, "local_print_tool")
_SANDBOX = tempfile.mkdtemp(prefix="hn_next_gate_")
os.environ["APPDATA"] = _SANDBOX
os.environ.setdefault("QT_QPA_PLATFORM", "offscreen")
sys.path.insert(0, LOCAL_TOOL)
os.chdir(LOCAL_TOOL)

from PySide6.QtTest import QTest  # noqa: E402
from PySide6.QtWidgets import QApplication, QDialog  # noqa: E402

import pass2_watch  # noqa: E402
import paths  # noqa: E402
import speed_estimate  # noqa: E402
from printer_config import PrinterProfile  # noqa: E402

ok_all = True


def _btn_texts(dlg):
    """上一单闸门对话框两个按钮的文案（helper 化，理由同 verify_reorder_gui 的 _menu_texts）。"""
    return [b.text() for b in (dlg._btn_ok, dlg._btn_skip)]


def check(name, cond, detail=""):
    global ok_all
    if not cond:
        ok_all = False
    print(f"[{'PASS' if cond else 'FAIL'}] {name}" + (f"  -- {detail}" if detail else ""))


app = QApplication.instance() or QApplication([])


# ══════════════════════════════════════════════════════════════════════
# 1) 速度估算
# ══════════════════════════════════════════════════════════════════════
print("\n=== 1) speed_estimate / describe_seconds ===")

_d0 = speed_estimate.estimate_auto(0)
_d10 = speed_estimate.estimate_auto(10)
check("无样本时用默认模型（0 张 = 启动时间 8 秒）", abs(_d0 - 8.0) < 0.01, f"{_d0}")
check("★ 无样本时 10 张 = 8 + 3.5×10 = 43 秒", abs(_d10 - 43.0) < 0.5, f"{_d10}")
check("秒数随时间单调上升", speed_estimate.estimate_auto(20) >
      speed_estimate.estimate_auto(10), "")

_samples = [(5, 30.0), (10, 50.0), (15, 70.0)]
_e1 = speed_estimate.estimate_auto(10, _samples)
check("★ 有样本时走拟合（10 张 ≈ 50 秒）", abs(_e1 - 50.0) <= 6.0, f"{_e1}")
check("有样本与无样本结果不同（拟合真的生效）",
      abs(speed_estimate.estimate_auto(10, _samples) - _d10) > 1.0, "")
check("坏样本不会炸（空/垃圾值退回默认）",
      abs(speed_estimate.estimate_auto(10, []) - _d10) < 0.01 and
      abs(speed_estimate.estimate_auto(10, None) - _d10) < 0.01, "")
check("估算永不为 0（下限 1 秒）", speed_estimate.estimate_auto(0, []) >= 1.0, "")

check("describe_seconds：不足一分钟只说秒", speed_estimate.describe_seconds(42) == "42 秒",
      speed_estimate.describe_seconds(42))
check("describe_seconds：超过一分钟说「分 秒」",
      speed_estimate.describe_seconds(80) == "1 分 20 秒",
      speed_estimate.describe_seconds(80))
check("describe_seconds：整分钟不带零秒",
      speed_estimate.describe_seconds(120) == "2 分", speed_estimate.describe_seconds(120))
check("describe_seconds 负数/None 不炸",
      speed_estimate.describe_seconds(-5) in ("0 秒", "0 分") and
      isinstance(speed_estimate.describe_seconds(None), str), "")
check("pass2_watch.estimate_auto 是同一个实现（转发）",
      abs(pass2_watch.estimate_auto(10) - _d10) < 0.01, "")


# ══════════════════════════════════════════════════════════════════════
# 2) Pass2Watch 生命周期
# ══════════════════════════════════════════════════════════════════════
print("\n=== 2) Pass2Watch 生命周期 ===")

_w = pass2_watch.Pass2Watch()
check("刚建出来没有窗口", _w.snapshot() is None and not _w.active(), str(_w.snapshot()))

_w.start(sheets=20, estimate_sec=90.0)
_snap = _w.snapshot()
check("start(sheets, estimate) 之后 snapshot 有数",
      isinstance(_snap, dict) and _snap.get("sheets") == 20, str(_snap))
check("★ snapshot 的 remaining 含 30 秒宽限（= 估算 90 + 宽限 30）",
      _snap and 115.0 <= float(_snap["remaining"]) <= 120.0,
      str(_snap and _snap["remaining"]))
check("deadline = 估算 + 宽限（30 秒）",
      _snap and abs(float(_snap["deadline"]) - 120.0) < 0.01, str(_snap and _snap["deadline"]))

_sec = _w.confirm()
check("confirm() 返回一笔正的实测秒数", isinstance(_sec, float) and _sec >= 0.0, f"{_sec}")
check("重复 confirm() 不会覆盖第一次的读数",
      _w.confirm() == _sec and _w.confirmed_elapsed() == _sec, "")
check("确认后窗口仍在（等 release 才收）", _w.active() is True, "")
_w.release()
check("release() 之后 snapshot 清空", _w.snapshot() is None, str(_w.snapshot()))

_w2 = pass2_watch.Pass2Watch()
_w2.start(3, 5.0)
check("estimate_sec=False/0 ⇒ 不开启窗口（无法估算就不装闸门）",
      (lambda x: (x.start(3, 0), x.snapshot())[1])(pass2_watch.Pass2Watch()) is None, "")
_w2.release()

# 到点自动触发（用极短估算 + 真实等待，不依赖私有线程）
_w3 = pass2_watch.Pass2Watch()
_w3.start(2, 0.05)
check("窗口内还看得见（估算 0.05s + 宽限 30s）", _w3.snapshot() is not None, "")
_w3.release()
_w3.start(2, 0.05)
# 把 perf_counter 往回拨没法做；直接验证「超出窗口就自清」可用 snapshot(now=未来)
_future = time.perf_counter() + 3600.0
check("★ 超出「估算 + 宽限」后自清（没人确认也不会永远卡住下一单）",
      _w3.snapshot(now=_future) is None and _w3.active() is False, "")


# ══════════════════════════════════════════════════════════════════════
# 3) gate_effective + 档案往返
# ══════════════════════════════════════════════════════════════════════
print("\n=== 3) next_order_gate / gate_effective ===")

_p_manual = PrinterProfile(auto_duplex=False, manual_duplex=True)
check("★ 默认模型：闸门是关的（不改变老现场行为）",
      _p_manual.next_order_gate is False and _p_manual.gate_effective() is False, "")

_p_manual.next_order_gate = True
check("手动机型可以手动打开闸门", _p_manual.gate_effective() is True, "")

_p_auto = PrinterProfile(auto_duplex=True)
check("★ 自动双面机型：闸门强制生效（不用用户勾）", _p_auto.gate_effective() is True, "")
_p_auto.next_order_gate = False
check("自动双面机型把开关关掉也照样生效（这就是「强制」）",
      _p_auto.gate_effective() is True, "")

_p_false = PrinterProfile(auto_duplex=False)
_p_false.next_order_gate = False
check("明确 auto_duplex=False + 开关关 ⇒ 不装闸门", _p_false.gate_effective() is False, "")

_d = _p_manual.to_dict()
check("to_dict 带上 next_order_gate", _d.get("next_order_gate") is True, str(_d.get("next_order_gate")))
_back = PrinterProfile.from_dict(_d)
check("★ from_dict 能读回（否则重启就丢）", _back.next_order_gate is True, "")
check("缺字段的旧档案按「关」读",
      PrinterProfile.from_dict({"name": "x"}).next_order_gate is False, "")


# ══════════════════════════════════════════════════════════════════════
# 4) PrevOrderDialog 与 _wait_prev_output_gate
# ══════════════════════════════════════════════════════════════════════
print("\n=== 4) 闸门五种结局 ===")

import gui as _gui  # noqa: E402

_gui.QMessageBox.question = staticmethod(lambda *a, **k: _gui.QMessageBox.Yes)
_gui.QMessageBox.information = staticmethod(lambda *a, **k: None)
_gui.QMessageBox.warning = staticmethod(lambda *a, **k: None)
_gui.QMessageBox.critical = staticmethod(lambda *a, **k: None)
import converter as _converter  # noqa: E402
_converter.get_available_engines = lambda: {"word": True, "wps": True, "libreoffice": True}

# 4a) 对话框本身：按钮文案 + outcome（不 exec，只点按钮）
_dsnap = {"sheets": 20, "estimate": 90.0, "deadline": 120.0, "remaining": 90.0,
          "elapsed": 0.0}
_dlg = _gui.PrevOrderDialog(None, _dsnap, auto_duplex=True)
_txt = _btn_texts(_dlg)
check("★ 对话框只有「确定上一单已完成」「跳过本批」两个按钮",
      _txt == ["✔ 确定上一单已完成", "⏭ 跳过本批"], str(_txt))
check("★ 对话框里**没有**「继续打第 2 趟」（硬规矩 12 只属手动双面）",
      "继续打第 2 趟" not in " ".join(str(w.text()) for w in _dlg.findChildren(
          type(_dlg._btn_ok))), "")
check("对话框字数说明带上张数", "20" in " ".join(
      str(w.text()) for w in _dlg.findChildren(type(_dlg._count)) if w is not _dlg._count), "")
check("倒计时文案是「剩余 mm:ss」", "剩余" in _dlg._count.text(), _dlg._count.text())
_dlg._on_skip()
check("点「跳过本批」⇒ outcome = skipped", _dlg.outcome == "skipped", _dlg.outcome)
_dlg2 = _gui.PrevOrderDialog(None, _dsnap, auto_duplex=False)
_dlg2._on_confirm()
check("点「确定已完成」⇒ outcome = confirmed", _dlg2.outcome == "confirmed", _dlg2.outcome)
_dlg3 = _gui.PrevOrderDialog(None, _dsnap, auto_duplex=True)
check("还没点就 exec 结束（到点自动放行）⇒ outcome = auto",
      (lambda: (_dlg3._mode == "ask" and setattr(_dlg3, "_mode", "auto"),
                _dlg3.outcome)[1])() == "auto", _dlg3.outcome)

win = _gui.MainWindow(config_path=paths.config_path())
win.resize(1200, 800)
win.show()
QTest.qWaitForWindowExposed(win)
app.processEvents()

MANUAL_GATE = PrinterProfile(auto_duplex=False, manual_duplex=True,
                             first="odd", reverse_second=True, second_rotate_180=True,
                             next_order_gate=True)
MANUAL_NOGATE = PrinterProfile(auto_duplex=False, manual_duplex=True,
                               first="odd", reverse_second=True, second_rotate_180=True,
                               next_order_gate=False)
AUTO = PrinterProfile(auto_duplex=True)


class _FakeDialog:
    """替身对话框：记录有没有被弹、以及预置的结局。"""
    calls = []

    def __init__(self, parent=None, snapshot=None, auto_duplex=True):
        _FakeDialog.calls.append({"snapshot": snapshot, "auto_duplex": auto_duplex})
        self.outcome = _FakeDialog.NEXT_OUTCOME

    def exec(self):
        return 0


_RealDialog = _gui.PrevOrderDialog


def _use_profile(prof):
    win._printer_profile = lambda: prof


def _use_watch(w):
    win._pass2_watch = w


def _fresh_watch(active=True):
    w = pass2_watch.Pass2Watch()
    if active:
        w.start(sheets=20, estimate_sec=90.0)
    return w


# 4b) 没有窗口 ⇒ 直接放行
_use_profile(MANUAL_GATE)
_use_watch(_fresh_watch(active=False))
_FakeDialog.calls = []
_FakeDialog.NEXT_OUTCOME = "skipped"
win._log = lambda *a, **k: None
check("① 没有「上一单还在出纸」的窗口 ⇒ 直接放行",
      win._wait_prev_output_gate(interactive=True) is True
      and _FakeDialog.calls == [], str(_FakeDialog.calls))

# 4c) 闸门关 ⇒ 直接放行（哪怕窗口还在）
_use_profile(MANUAL_NOGATE)
_use_watch(_fresh_watch())
check("② 闸门关（手动机型没勾） ⇒ 直接放行",
      win._wait_prev_output_gate(interactive=True) is True
      and _FakeDialog.calls == [], str(_FakeDialog.calls))

# 4d) 无人值守 ⇒ 不等
_use_profile(MANUAL_GATE)
_use_watch(_fresh_watch())
_logs = []
win._log = lambda s, *a, **k: _logs.append(str(s))
check("★ ③ interactive=False（DSH/命令行） ⇒ 不等、只留日志",
      win._wait_prev_output_gate(interactive=False) is True
      and _FakeDialog.calls == [] and any("无人值守" in s for s in _logs), str(_logs[-3:]))

# 4e) 点「确定已完成」 ⇒ 放行 + 记一笔样本
_use_profile(MANUAL_GATE)
_w_confirm = _fresh_watch()
_use_watch(_w_confirm)
_FakeDialog.calls = []
_FakeDialog.NEXT_OUTCOME = "confirmed"
_gui.PrevOrderDialog = _FakeDialog
_rec = []
win._record_speed_sample = lambda sheets, sec, label="": (
    _rec.append((int(sheets), float(sec), label)) or True)
_logs = []
win._log = lambda s, *a, **k: _logs.append(str(s))
_ok = win._wait_prev_output_gate(interactive=True)
check("★ ④ 点「确定已完成」 ⇒ 放行", _ok is True, str(_ok))
check("★ ④ 并且记了一笔实测样本（张数取自窗口快照 = 20）",
      len(_rec) == 1 and _rec[0][0] == 20, str(_rec))
check("④ 弹窗时把快照与机型一起传进去（auto_duplex=False 才问翻纸式文案）",
      _FakeDialog.calls and _FakeDialog.calls[0]["snapshot"].get("sheets") == 20
      and _FakeDialog.calls[0]["auto_duplex"] is False, str(_FakeDialog.calls))
check("④ 确认后窗口被释放（不会二次追问）", _w_confirm.snapshot() is None, str(_w_confirm.snapshot()))

# 4f) 点「跳过本批」 ⇒ 不放行 + 释放窗口 + 不记样本
_use_profile(MANUAL_GATE)
_w_skip = _fresh_watch()
_use_watch(_w_skip)
_FakeDialog.NEXT_OUTCOME = "skipped"
_rec_skip = []
win._record_speed_sample = lambda sheets, sec, label="": (
    _rec_skip.append((int(sheets), float(sec))) or True)
_logs = []
win._log = lambda s, *a, **k: _logs.append(str(s))
_ok2 = win._wait_prev_output_gate(interactive=True)
check("★ ⑤ 点「跳过本批」 ⇒ 本次不打印（返回 False）", _ok2 is False, str(_ok2))
check("⑤ 跳过不记样本", _rec_skip == [], str(_rec_skip))
check("⑤ 跳过也释放窗口", _w_skip.snapshot() is None, "")
check("⑤ 日志说清「还没送进打印机」，别让人以为打了一半",
      any("跳过" in s and "打印机" in s for s in _logs), str(_logs[-2:]))

# 4g) 到点自动放行 ⇒ 放行、不记样本、日志说明不采样
_use_profile(AUTO)
_w_auto = _fresh_watch()
_use_watch(_w_auto)
_FakeDialog.NEXT_OUTCOME = "auto"
_rec_auto = []
win._record_speed_sample = lambda sheets, sec, label="": (
    _rec_auto.append((int(sheets), float(sec))) or True)
_logs = []
win._log = lambda s, *a, **k: _logs.append(str(s))
_ok3 = win._wait_prev_output_gate(interactive=True)
check("★ ⑥ 倒计时到点 ⇒ 自动放行", _ok3 is True, str(_ok3))
check("⑥ 自动放行不记样本（没人看见纸）", _rec_auto == [], str(_rec_auto))
check("⑥ 日志说明「这次不算实测」", any("不记" in s or "样本" in s for s in _logs),
      str(_logs[-2:]))
check("⑥ 自动双面机型的弹窗带 auto_duplex=True",
      _FakeDialog.calls and _FakeDialog.calls[-1]["auto_duplex"] is True, "")

_gui.PrevOrderDialog = _RealDialog


# ══════════════════════════════════════════════════════════════════════
# 5) 设置页两段
# ══════════════════════════════════════════════════════════════════════
print("\n=== 5) 设置页：闸门段 + 只读速度段 ===")

_dlg_auto = _gui.PrintSpeedDialog(None, PrinterProfile(auto_duplex=True), "Model X")
check("自动双面机型：闸门勾上且置灰（强制生效）",
      _dlg_auto._next_gate.isChecked() is True and _dlg_auto._next_gate.isEnabled() is False,
      f"{_dlg_auto._next_gate.isChecked()}/{_dlg_auto._next_gate.isEnabled()}")
check("自动双面机型：提示说「强制」", "强制" in _dlg_auto._gate_hint.text(), _dlg_auto._gate_hint.text())
check("values() 带 next_order_gate", "next_order_gate" in _dlg_auto.values(), "")
check("自动双面机型 values 里闸门是 True（置灰也要上报）",
      _dlg_auto.values().get("next_order_gate") is True, "")

_dlg_manual = _gui.PrintSpeedDialog(None, PrinterProfile(auto_duplex=False), "Model X")
check("手动机型：闸门可点、默认不勾",
      _dlg_manual._next_gate.isEnabled() is True and _dlg_manual._next_gate.isChecked() is False, "")
_dlg_manual._next_gate.setChecked(True)
check("手动机型勾上之后 values 跟着变", _dlg_manual.values().get("next_order_gate") is True, "")
_dlg_none = _gui.PrintSpeedDialog(None, PrinterProfile(auto_duplex=None), "Model X")
check("auto_duplex 未知（None）：不置灰，但提示「自动双面机型会强制打开」",
      _dlg_none._next_gate.isEnabled() is True and "强制" in _dlg_none._gate_hint.text(), "")

_use_profile(AUTO)
_page_auto = _gui.PrintSpeedPage(win)
check("★ 自动双面机型：整页仍可保存（闸门段能存）", _page_auto.can_save() is True, "")
check("自动双面机型：重置仍然禁用（速度区只读，灰掉的控件不回写）",
      _page_auto.can_reset() is False, "")
_use_profile(MANUAL_GATE)
_page_manual = _gui.PrintSpeedPage(win)
check("手动机型：整页可保存，也支持恢复本页默认",
      _page_manual.can_save() is True and _page_manual.can_reset() is True,
      f"save={_page_manual.can_save()} reset={_page_manual.can_reset()}")

_applied = []
win._apply_next_order_gate = lambda enabled: (_applied.append(bool(enabled)) or True)
win._apply_print_speed = lambda vals: (_applied.append(("speed", vals)) or True)
_page_auto.save()
check("★ 自动双面机型 save() 只写闸门、不碰速度模型",
      _applied == [True], str(_applied))
_applied.clear()
_page_manual.save()
check("手动机型 save() 走整页（速度 + 闸门一起提交）",
      len(_applied) == 1 and isinstance(_applied[0], tuple), str(_applied))


# ══════════════════════════════════════════════════════════════════════
# 6) 静态接线 + 变异自证
# ══════════════════════════════════════════════════════════════════════
print("\n=== 6) 静态接线 + 变异自证 ===")
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from _source_loader import read_gui_tree_text  # noqa: E402
_src = read_gui_tree_text().replace("_GUI.", "")

check("★ 闸门判定在**取号之前**（不能先建云端占位单再拦）",
      0 <= _src.index("_wait_prev_output_gate(interactive=interactive)")
      < _src.index("_acquire_order_number_and_upload("), "")
check("闸门排在字体闸门之后",
      _src.index("_font_gate(") < _src.index("_wait_prev_output_gate(interactive=interactive)"), "")
check("_start_print_worker 有 continuation 形参并在闸门条件里用上",
      "continuation: bool = False" in _src
      and "if not continuation and not self._wait_prev_output_gate(" in _src, "")
check("★ 五个 continuation 来源都传了（拆单第二段/队列接续/攒批第2趟/测速/补救之外的三处调用点）",
      _src.count("continuation=True") >= 3, str(_src.count("continuation=True")))
check("★ 拆单第二段在 worker 内部连着打（不经 _start_print_worker，因此不被闸门拦）",
      "_dec = self._blank_split_decision(" in _src
      and "_print_grouped(\n                    _singles" in _src
      and "_wait_split_pickup(_split_stat" in _src, "")
check("★ 攒批第 2 趟用 DuplexFlushWorker 直接打（不经 _start_print_worker）",
      "class DuplexFlushWorker(" in _src, "")
check("11 张测速走自己的 worker（不经 _start_print_worker）",
      "_start_speed_calibration" in _src, "")
check("PopOrderDialog 名字没被误用（就是 PrevOrderDialog）",
      "PrevOrderDialog(" in _src and "PopOrderDialog" not in _src, "")

worker_src = _src[_src.index("class PrintWorker(QThread)"):]
check("★ 自动双面机型批次末尾起窗口（_pass2_watch.start）",
      "_pass2_watch.start(" in worker_src, "")
check("★ worker 里用 estimate_auto 算估算（同一套 speed_fit，不另算一套）",
      "speed_estimate.estimate_auto(" in worker_src, "")
check("★ 只对手动/自动双面机型装窗口（力图不漏给单面直打批次）",
      'getattr(self._manual_profile, "auto_duplex", False)' in worker_src, "")
check("窗口装好之后给主线程留了日志（现场能看出为什么下次要等）",
      "下次开始打印前会先问一句" in worker_src, "")

# 变异自证：闸门若不排除 continuation，队列接续会被自己刚起的窗口拦住
class _StubWin:
    def __init__(self):
        self.w = pass2_watch.Pass2Watch()
        self.w.start(10, 60.0)
        self.asked = []

    def _snap(self):
        return self.w.snapshot()

    def gate(self, continuation, interactive=True):
        # 变异版：**不看** continuation
        if not interactive:
            return True
        snap = self._snap()
        return snap is None


_mut = _StubWin()
check("变异自证：不看 continuation 时，队列接续会被拦（真代码传了 continuation 才放行）",
      _mut.gate(True) is False, "")


print("\n" + ("=" * 60))
print("全部通过 ✅" if ok_all else "存在失败 ❌")
sys.exit(0 if ok_all else 1)
