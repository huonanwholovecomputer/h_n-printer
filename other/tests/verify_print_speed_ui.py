# -*- coding: utf-8 -*-
"""「帮助 → 打印速度…」验收（2026-10-20 用户要求）。

两件事必须钉住：
  ① 放行口径从「预估 − 5 秒」改成「预估 × 比例（默认 50%） + 人工翻页准备时间」；
  ② 「启动/预热」「每张纸」「人工翻页准备时间」都能在**同一个窗口**里手动调，
     原来的两点测速收进该窗口当按钮（入口名「打印速度…」）。

跑法：PYTHONPATH= PYTHONUTF8=1 python tests/verify_print_speed_ui.py   （exit 0 即全绿）
"""
import os
import sys
import tempfile

try:
    sys.stdout.reconfigure(encoding="utf-8", errors="replace")
except Exception:
    pass

REPO = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
LOCAL_TOOL = os.path.join(REPO, "local_print_tool")
_TMP = tempfile.mkdtemp(prefix="hn_speedui_")
os.environ["APPDATA"] = _TMP
os.environ.setdefault("QT_QPA_PLATFORM", "offscreen")
sys.path.insert(0, LOCAL_TOOL)
os.chdir(LOCAL_TOOL)

from PySide6.QtWidgets import QApplication, QDialog  # noqa: E402

_app = QApplication.instance() or QApplication([])

import gui  # noqa: E402
import printer_config as pc  # noqa: E402

ok_all = True


def check(name, cond, detail=""):
    global ok_all
    if not cond:
        ok_all = False
    print(f"[{'PASS' if cond else 'FAIL'}] {name}" + (f"  -- {detail}" if detail else ""))


sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from _source_loader import read_gui_tree_text  # noqa: E402
SRC = read_gui_tree_text()
PC_SRC = open(os.path.join(LOCAL_TOOL, "printer_config.py"), encoding="utf-8").read()

# ══════════════════════════════════════════════════════════════════════
print("=== ① 窗口把四类设置装在一起 ===")
prof = pc.PrinterProfile(speed_manual_a=13.0, speed_manual_b=6.9,
                         gate_ratio=0.75, flip_ready_sec=20.0)
dlg = gui.PrintSpeedDialog(None, prof, "HP LaserJet 1020")
vals = dlg.values()
check("启动/预热、每张纸、放行比例、人工翻页准备时间四个值都从档案读进控件",
      {k: v for k, v in vals.items() if k != "next_order_gate"} ==
      {"speed_manual_a": 13.0, "speed_manual_b": 6.9,
       "gate_ratio": 0.75, "flip_ready_sec": 20.0}, str(vals))
check("★ 2026-12-01（Phase 4）：窗口还带「下一单出纸闸门」（默认关）",
      vals.get("next_order_gate") is False and dlg._g_next_gate is not None, str(vals))
check("公式文案随比例/准备时间实时更新（把「放行时刻 = …」写清）",
      "75%" in dlg._formula.text() and "20 秒" in dlg._formula.text(),
      dlg._formula.text())
dlg._ratio.setValue(50)
check("改比例后公式跟着变", "50%" in dlg._formula.text(), dlg._formula.text())
dlg._on_reset()
check("「恢复自动学习」把两个分量清零（比例/翻页时间不动）",
      dlg.values()["speed_manual_a"] == 0.0 and dlg.values()["speed_manual_b"] == 0.0
      and dlg.values()["gate_ratio"] == 0.5 and dlg.values()["flip_ready_sec"] == 20.0,
      str(dlg.values()))
check("窗口里有一键测速按钮（原入口收进来了）",
      hasattr(dlg, "_btn_cal") and "测速" in dlg._btn_cal.text())
check("测速按钮通过信号交给主窗口（窗口自己不打纸）",
      dlg.__class__.calibrate_requested is not None
      and "dialog.calibrate_requested.connect(self._on_calibrate_requested)" in SRC
      and "self._win._start_speed_calibration()" in SRC)
dlg.close()

# ══════════════════════════════════════════════════════════════════════
print("\n=== ①b 结果区：实际算出来的数要摆在窗口里（2026-11-13 用户要求）===")
# 用户原话：「这些预填的数字在实际的时间计算过程中有什么作用呢？实际计算出的数字是不是
# 应该在打印速度界面中显示出来呢？」⇒ 窗口底部必须现算给他看：生效模型 / 自动学习 /
# 典型张数的第 1 趟预估 / 完成回报门槛 / 最近一次实测。
prof_r = pc.PrinterProfile(speed_manual_a=7.0, speed_manual_b=5.6,
                           gate_ratio=0.6, flip_ready_sec=5.0,
                           speed_samples=[[26, 118.0], [10, 60.0]])
dr = gui.PrintSpeedDialog(None, prof_r, "HP LaserJet 1020")
txt = dr._result.text()
check("结果区给出「生效模型」（手动填的值优先，一眼看出是手动还是自动）",
      "7.0 秒" in txt and "5.60 秒" in txt and "含手动覆盖" in txt, txt)
check("结果区同时给出自动学习的拟合值与参与拟合的样本条数",
      "自动学习" in txt and "2 条实测" in txt, txt)
check("结果区按当前参数推算典型张数（26 张 = 7.0 + 5.60×26 ≈ 02:32）",
      "26 张 ≈ 02:32" in txt and "10 张 ≈ 01:03" in txt, txt)
check("结果区给出完成回报门槛（26 张：02:32 × 60% + 5 秒 ≈ 01:36）",
      "完成回报门槛" in txt and "01:36" in txt and "26 张" in txt, txt)
check("结果区给出最近一次实测（档案里最后一条样本：10 张 / 01:00）",
      "最近一次实测：10 张 / 01:00" in txt, txt)
check("结果区说清「第 2 趟只认你点按钮」（这套参数不参与放行）",
      "只由你点" in txt and "不参与放行" in txt, txt)
dr._ratio.setValue(100)
check("改比例后结果区实时重算（门槛按 100% 走）",
      "× 100%" in dr._result.text() and dr._result.text() != txt, dr._result.text())
dr._a.setValue(0.0)
check("把启动清零 ⇒ 生效模型里的启动分量退回自动学习的拟合值（每张纸仍是手填的 5.60）",
      "启动 ≈23.8 秒" in dr._result.text()
      and "每张 ≈5.60 秒" in dr._result.text()
      and "含手动覆盖" in dr._result.text(), dr._result.text())
dr.close()

# ══════════════════════════════════════════════════════════════════════
print("\n=== ② 菜单入口与保存链路 ===")
check("「打印速度」已并入「选项 → 设置…」（旧入口仍保留）",
      "settings_action.triggered.connect(self._open_settings)" in SRC
      and 'QAction("打印速度校准…"' not in SRC
      and "def _on_calibrate_speed(self):" in SRC)
check("保存写进本机档案（update_profile + _save_config，下一批生效）",
      "self._config.update_profile(self._config.printer_name, **vals)" in SRC
      and "（下一批打印生效）" in SRC)
check("原来的测速逻辑抽成 _start_speed_calibration（窗口按钮调它）",
      "def _start_speed_calibration(self):" in SRC
      and "SpeedCalibrationWorker(self._config.printer_name)" in SRC)
check("打印机的忙 / 攒批纸叠未完成两道闸门都在（窗口与测速共用）",
      "def _speed_settings_block_reason(self)" in SRC
      and '"打印机正忙"' in SRC and '"攒批未完成"' in SRC)
check("攒批未完成 ⇒ 点入口就被拒（测速会打 11 张纸，插进纸叠会让整叠错位）",
      "🕐 测速被拒：出纸槽里有未完成的手动双面纸叠" in SRC)

# ══════════════════════════════════════════════════════════════════════
print("\n=== ③ 放行闸门按档案比例算（不是写死 5 秒） ===")
p50 = pc.PrinterProfile(gate_ratio=0.5, flip_ready_sec=0.0)
p100 = pc.PrinterProfile(gate_ratio=1.0, flip_ready_sec=30.0)
check("默认 50%：预估 100 秒 ⇒ 50 秒放行",
      abs(p50.gate_unlock_seconds(100.0) - 50.0) < 1e-6)
check("可调成 100% + 30 秒（= 打完再给 30 秒翻页）：100 ⇒ 130 秒",
      abs(p100.gate_unlock_seconds(100.0) - 130.0) < 1e-6)
check("窗口对话返回的 dict 能直接喂给 update_profile（键名与档案字段一致）",
      set(dlg.values().keys()) == {"speed_manual_a", "speed_manual_b",
                                   "gate_ratio", "flip_ready_sec", "next_order_gate"}
      and set(dlg.values().keys()) <= set(pc.PrinterProfile._FIELDS))

# ══════════════════════════════════════════════════════════════════════
print("\n=== ④ 主窗口把档案参数传进翻纸窗 ===")
check("announce 带上 gate_ratio / gate_extra（窗口据此算闸门）",
      "gate_ratio=prof.gate_ratio, gate_extra=prof.flip_ready_sec" in SRC)
# 2026-11-11：第 2 趟放行改成"只认操作员点击"，翻纸窗里那套"按预估 X% 放行、还有 N 秒"
# 的闸门文案已经删了（`_paint_flip_gate` 整个方法不存在）。这里的判据随之改成
# "闸门参数还在档案里、还能在「选项 → 打印速度…」里调，但不再决定放行"。
check("翻纸窗不再宣传按百分比自动放行（2026-11-11 起由操作员点按钮决定）",
      '按「预估 {_ratio}%' not in SRC and "放行比例与人工翻页时间可在「选项 → 打印速度…」里调" not in SRC)
check("预估/翻页准备时间仍由档案提供（gate_ratio / flip_ready_sec 仍可调，只当参考信息）",
      "gate_ratio=prof.gate_ratio, gate_extra=prof.flip_ready_sec" in SRC
      and "def gate_unlock_seconds(" in PC_SRC)

# ══════════════════════════════════════════════════════════════════════
print("\\n=== ⑤ 能力适配：自动双面机型不能把这套设置当成可调项（2026-11-02） ===")
auto = pc.PrinterProfile(auto_duplex=True, capability_source="manual",
                         manual_duplex=False, verified_at="2026-10-30 19:55:00",
                         speed_manual_a=13.0, gate_ratio=0.75, flip_ready_sec=20.0)
d2 = gui.PrintSpeedDialog(None, auto, "HP LaserJet MFP M232-M237")
check("自动双面 ⇒ 横幅说明「没有第 1 趟 / 翻纸放行、设置不生效」",
      "自动双面" in d2._banner.text() and "不生效" in d2._banner.text(),
      d2._banner.text())
check("自动双面 ⇒ 两个设置组整体灰掉（第 1 趟耗时模型 / 翻纸放行）",
      not d2._g_model.isEnabled() and not d2._g_gate.isEnabled())
check("自动双面 ⇒ 测速 / 恢复自动学习灰掉（11 张纸测一个没人用的模型）",
      not d2._btn_cal.isEnabled() and not d2._btn_reset.isEnabled()
      and "没有用处" in d2._btn_cal.toolTip())
check("自动双面 ⇒ 「保存」变「关闭」",
      d2._btn_save.text() == "关闭" and d2._btn_save.isEnabled())
_accepted = []
d2.accepted.connect(lambda: _accepted.append(1))
d2._btn_save.click()
check("点「关闭」只走 reject（accept 才会触发主窗口 update_profile + 落盘）",
      not _accepted, str(_accepted))
check("自动双面 ⇒ 不再展示「完成回报早于出纸」（那句只对人工翻纸机型成立）",
      d2._note is None)
# 可见性要在 show() 之后判：布局在父窗口显示时可能把子控件重新显示出来
d2.show()
_app.processEvents()
check("自动双面 ⇒ 「取消」不给（「关闭」已经等价于取消，不摆两个按钮）",
      not d2._btn_cancel.isVisible())
d2.close()

un = pc.PrinterProfile(auto_duplex=None)
d3 = gui.PrintSpeedDialog(None, un, "HP LaserJet MFP M232-M237")
check("未确认 ⇒ 横幅提示先去「选项 → 设置… → 打印机双面能力」盖章",
      "未确认" in d3._banner.text()
      and "选项 → 设置… → 打印机双面能力" in d3._banner.text(),
      d3._banner.text())
check("未确认 ⇒ 控件仍可调（盖章后可能就是要人工翻纸的机型）",
      d3._g_gate.isEnabled() and d3._btn_cal.isEnabled()
      and d3._btn_save.text() == "保存")
d3.close()

man = pc.PrinterProfile(auto_duplex=False, manual_duplex=True, capability_source="manual")
d4 = gui.PrintSpeedDialog(None, man, "HP LaserJet 1020")
check("人工翻纸 ⇒ 横幅说明现在就生效，控件全开",
      "现在就生效" in d4._banner.text() and d4._g_gate.isEnabled()
      and d4._btn_cal.isEnabled() and d4._btn_save.text() == "保存")
d4.show()
_app.processEvents()
check("人工翻纸 ⇒ 仍然有「取消」（真的能撤销这次的改动）",
      d4._btn_cancel.isVisible())
d4.close()

# ══════════════════════════════════════════════════════════════════════
print("\\n=== ⑥ 主窗口入口：自动双面机型走只读说明窗 + 拒绝打 11 张纸 ===")
from PySide6.QtWidgets import QLabel, QMessageBox  # noqa: E402
QMessageBox.information = staticmethod(lambda *a, **kw: QMessageBox.Ok)
QMessageBox.warning = staticmethod(lambda *a, **kw: QMessageBox.Ok)
QMessageBox.question = staticmethod(lambda *a, **kw: QMessageBox.Yes)

import paths  # noqa: E402

# 自动双面机型：设置窗里这一页照样按只读说明页构造（不能静默无反应），但不许回写档案
win = gui.MainWindow(config_path=paths.config_path())
win._cloud_client = None
win._printer_profile = lambda: pc.PrinterProfile(auto_duplex=True,
                                                capability_source="manual")
saved = []
win._config.update_profile = lambda *a, **kw: saved.append((a, kw))
page = gui.PrintSpeedPage(win)
_heads = [lbl.text() for lbl in page.findChildren(QLabel) if "打印队列：" in lbl.text()]
check("自动双面 ⇒ 仍建出说明页（不静默无反应），队列名带过去",
      isinstance(page._dlg, gui.PrintSpeedDialog) and bool(_heads), str(_heads[:1]))
check("★ 自动双面 ⇒ 闸门段可保存（页拆两段：闸门任何机型可写）", page.can_save() is True)
check("自动双面 ⇒ 速度区仍只读（重置/测速不开放）", page.can_reset() is False)
check("★ 自动双面 ⇒ save() 只写闸门字段，不碰速度样本", page.save() is True
      and len(saved) == 1 and "next_order_gate" in saved[0][1]
      and "speed_samples" not in saved[0][1], str(saved))

print("\n" + "=" * 56)
print("打印速度窗口验收:", "全部通过 ✅" if ok_all else "存在失败 ❌")
import shutil  # noqa: E402
shutil.rmtree(_TMP, ignore_errors=True)
sys.exit(0 if ok_all else 1)
