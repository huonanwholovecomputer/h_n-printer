# -*- coding: utf-8 -*-
"""验收脚本 · 2027-01-01 设置子系统平行审查修复回归。

覆盖：
  ① 默认任务参数页保存成功后推进版式基线（同窗口 A→B→A 不会漏掉缓存失效）；
  ② 关闭云端取消时，token/设备 token/字体开关/排程等任何字段都不被改写或落盘；
  ③ 打印速度页内保留「恢复自动学习」按钮；速度/能力两页支持底栏恢复本页默认并二次确认；
  ④ 能力保存后「空白页率拆单」页按新 auto_duplex 重建，不再显示旧机型说明；
  ⑤ 未选打印机时双面能力页表单禁用，不亮脏点、不假装可保存；
  ⑥ 打印缩放非自定义模式下灰掉的百分比不标脏、不回写；
  ⑦ 攒批列表最大化后不被 _fit_resident_window_on_screen/_apply_shape 打回；
     操作员手动拉大的非最大化尺寸也不再被 _apply_shape 缩回。
"""
import os
import shutil
import sys
import tempfile

try:
    sys.stdout.reconfigure(encoding="utf-8", errors="replace")
except Exception:
    pass

REPO = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
LOCAL_TOOL = os.path.join(REPO, "local_print_tool")
_TMP = tempfile.mkdtemp(prefix="hn_settings_fixes_")
os.environ["APPDATA"] = _TMP
os.environ.setdefault("QT_QPA_PLATFORM", "offscreen")
sys.path.insert(0, LOCAL_TOOL)
os.chdir(LOCAL_TOOL)

from PySide6.QtCore import QSize, Qt  # noqa: E402
from PySide6.QtWidgets import QApplication, QMessageBox, QPushButton  # noqa: E402

_app = QApplication.instance() or QApplication([])
import gui  # noqa: E402
import paths  # noqa: E402
import printer_config as pc  # noqa: E402
from ui.helpers import _fit_resident_window_on_screen  # noqa: E402
from types import SimpleNamespace  # noqa: E402

gui.QMessageBox.warning = staticmethod(lambda *a, **k: QMessageBox.Ok)
gui.QMessageBox.information = staticmethod(lambda *a, **k: QMessageBox.Ok)
gui.QMessageBox.question = staticmethod(lambda *a, **k: QMessageBox.Yes)

ok_all = True


def check(name, cond, detail=""):
    global ok_all
    if not cond:
        ok_all = False
    print(f"[{'PASS' if cond else 'FAIL'}] {name}" + (f"  -- {detail}" if detail else ""))


def _pick_queue(win, queue):
    win._printer_combo.addItem(queue, queue)
    win._printer_combo.setCurrentIndex(win._printer_combo.count() - 1)
    return queue


# ── ① 默认任务参数版式基线推进 ──────────────────────────────────────────
win = gui.MainWindow(config_path=paths.config_path())
win._cloud_client = None
_pick_queue(win, "QueueBaseline")
sw = gui.SettingsWindow(win)
sw.open_page("default_task")
dtp = sw._pages["default_task"]
base0 = gui.task_options_to_print_options(win._config.task_options())
dtp._dlg._margin_spins["margin_top_cm"].setValue(2.0)
sw._on_apply()
base1 = dtp._layout_before
check("改成 2.0cm 应用后，版式基线推进到 2.0cm（≠ 建页时 1.0cm）",
      base1 == gui.task_options_to_print_options(win._config.task_options())
      and base1 != base0, f"before={base0} after={base1}")
dtp._dlg._margin_spins["margin_top_cm"].setValue(1.0)
sw._on_apply()
base2 = dtp._layout_before
check("同窗口改回 1.0cm 再应用：基线再次推进，不会把旧 1.0cm 当成没改过",
      base2 == gui.task_options_to_print_options(win._config.task_options())
      and base2 == base0 and dtp.is_dirty() is False,
      f"base0={base0} base2={base2}")
sw._on_cancel()


# ── ② 关闭云端确认取消：任何字段都不落盘 ───────────────────────────────
win2 = gui.MainWindow(config_path=paths.config_path())
win2._cloud_client = None
win2._config.cloud_enabled = True
win2._config.cloud_api_url = "https://cloud.example.test"
win2._config.cloud_ws_url = "wss://cloud.example.test"
win2._config.cloud_token = "old-token"
win2._config.cloud_device_token = "old-device-token"
win2._config.cloud_font_auto_upload = False
win2._config.cloud_order_schedule = {"enabled": False}
win2._save_config(sync_ui=False)
sw2 = gui.SettingsWindow(win2)
sw2.open_page("cloud")
cp = sw2._pages["cloud"]
cp.cloud_switch.setChecked(False)
cp.token_input.setText("new-token")
cp.font_auto_upload.setChecked(True)
win2._confirm_cloud_off_and_wipe = lambda: False
check("前置：云端页已改脏", cp.is_dirty() is True)
res = sw2._save_all()
disk = pc.PrinterConfig.load(paths.config_path())
check("取消关闭云端 ⇒ 保存失败、页面保持脏",
      res is False and cp.is_dirty() is True)
check("取消关闭云端 ⇒ 内存与磁盘里的 token/设备 token/字体/开关全部原样",
      win2._config.cloud_enabled is True
      and win2._config.cloud_token == "old-token"
      and win2._config.cloud_device_token == "old-device-token"
      and win2._config.cloud_font_auto_upload is False
      and disk.cloud_enabled is True and disk.cloud_token == "old-token"
      and disk.cloud_device_token == "old-device-token"
      and disk.cloud_font_auto_upload is False,
      f"mem=({win2._config.cloud_enabled},{win2._config.cloud_token},"
      f"{win2._config.cloud_device_token},{win2._config.cloud_font_auto_upload}) "
      f"disk=({disk.cloud_enabled},{disk.cloud_token},{disk.cloud_device_token},"
      f"{disk.cloud_font_auto_upload})")
cp.cloud_switch.setChecked(True)
cp.take_orders_switch.setChecked(True)
check("总开关与接单都开 ⇒ 暂停提示不写「未启用接单」",
      "未启用接单" not in cp.pause_hint.text(), cp.pause_hint.text())
cp.cloud_switch.setChecked(False)
check("接单复选框开着但总开关关着 ⇒ 按有效值提示「未启用接单」",
      "未启用接单" in cp.pause_hint.text(), cp.pause_hint.text())
sw2._confirm_close = lambda: True
sw2._on_cancel()


# ── ③ 打印速度/能力页恢复本页默认 + 恢复自动学习按钮保留 ─────────────────
win3 = gui.MainWindow(config_path=paths.config_path())
win3._cloud_client = None
q = _pick_queue(win3, "QueueResetProbe")
win3._config.update_profile(
    q, auto_duplex=False, manual_duplex=True, capability_source="manual",
    first="even", reverse_second=False, second_rotate_180=False,
    verified_by="Tester", speed_manual_a=13.0, speed_manual_b=2.5,
    gate_ratio=0.75, flip_ready_sec=20.0, next_order_gate=True)
sw3 = gui.SettingsWindow(win3)
sw3.open_page("print_speed")
sp = sw3._pages["print_speed"]
_sp_btns = sp.findChildren(QPushButton)
check("打印速度页保留页内「恢复自动学习」按钮（不再被 _adopt_dialog_body 误删）",
      any(b is getattr(sp._dlg, "_btn_reset", None) for b in _sp_btns)
      and any(b is getattr(sp._dlg, "_btn_cal", None) for b in _sp_btns),
      str([type(b).__name__ for b in _sp_btns]))
check("速度页当前非默认 ⇒ 底栏恢复按钮可用", sw3._btn_reset.isEnabled() is True)
sw3._confirm_reset = lambda *a, **k: True
sw3._on_reset_page()
check("恢复速度页默认 ⇒ 手动 A/B、比例、准备时间、闸门都回模型默认，页面仍脏待保存",
      sp._dlg.values() == {"next_order_gate": False, "speed_manual_a": 0.0,
                           "speed_manual_b": 0.0, "gate_ratio": 0.5,
                           "flip_ready_sec": 0.0}
      and sp.is_dirty() is True and sw3._btn_reset.isEnabled() is False,
      f"vals={sp._dlg.values()} dirty={sp.is_dirty()} "
      f"enabled={sw3._btn_reset.isEnabled()}")
sw3.open_page("duplex")
cap = sw3._pages["duplex"]
check("能力页非默认 ⇒ 恢复按钮可用", sw3._btn_reset.isEnabled() is True)
cap._dlg._by.setText("Tester2")
sw3._on_reset_page()
cpv = cap._dlg.values()
check("恢复能力页默认 ⇒ 手动页序/逆序/旋转回默认，能力三态与校准人保留",
      cpv["manual_duplex"] is True and cpv["first"] == "odd"
      and cpv["reverse_second"] is True and cpv["second_rotate_180"] is True
      and cpv["verified_by"] == "Tester2" and cap._dlg._cap.currentIndex() == 1
      and cap.is_dirty() is True and sw3._btn_reset.isEnabled() is False,
      f"vals={cpv} cap_idx={cap._dlg._cap.currentIndex()} dirty={cap.is_dirty()}")
sw3._on_apply()
prof = win3._config.get_profile(q)
check("应用后两页默认值落盘（未改动的能力结论保留）",
      prof.speed_manual_a == 0.0 and prof.speed_manual_b == 0.0
      and prof.gate_ratio == 0.5 and prof.flip_ready_sec == 0.0
      and prof.next_order_gate is False and prof.first == "odd"
      and prof.reverse_second is True and prof.second_rotate_180 is True
      and prof.auto_duplex is False and prof.verified_by == "Tester2",
      f"a={prof.speed_manual_a} ratio={prof.gate_ratio} gate={prof.next_order_gate} "
      f"first={prof.first} rev={prof.reverse_second} rot={prof.second_rotate_180} "
      f"auto={prof.auto_duplex} by={prof.verified_by}")
check("应用后两页干净、恢复按钮保持置灰",
      sw3._pages["print_speed"].is_dirty() is False
      and sw3._pages["duplex"].is_dirty() is False
      and sw3._btn_reset.isEnabled() is False)
sw3._on_cancel()


# ── ④ 能力保存后空白页率拆单页按新机型重建 ─────────────────────────────
win4 = gui.MainWindow(config_path=paths.config_path())
win4._cloud_client = None
q4 = _pick_queue(win4, "QueueSplitProbe2")
win4._config.update_profile(q4, auto_duplex=False, manual_duplex=True)
sw4 = gui.SettingsWindow(win4)
sw4.open_page("blank_split")
bs_old = sw4._pages["blank_split"]
check("前置：手动翻纸机型说明正确", "需要手动翻纸" in bs_old._dlg._note.text(),
      bs_old._dlg._note.text())
sw4.open_page("duplex")
sw4._pages["duplex"]._dlg._cap.setCurrentIndex(2)   # 支持自动双面
sw4._on_apply()
bs_new = sw4._pages["blank_split"]
check("能力改为自动双面后，空白页率拆单页已重建并显示自动双面机型说明",
      bs_new is not bs_old and "自动双面机型" in bs_new._dlg._note.text()
      and "需要手动翻纸" not in bs_new._dlg._note.text()
      and bs_new.is_dirty() is False,
      bs_new._dlg._note.text())
sw4._on_cancel()


# ── ⑤ 未选打印机：能力页表单禁用且不亮脏点 ─────────────────────────────
win5 = gui.MainWindow(config_path=paths.config_path())
win5._cloud_client = None
win5._printer_combo.setCurrentIndex(0)       # （系统默认打印机）= 空队列名
win5._config.printer_name = ""
sw5 = gui.SettingsWindow(win5)
sw5.open_page("duplex")
cap5 = sw5._pages["duplex"]
check("未选打印机 ⇒ 能力页表单禁用、恢复按钮不显示",
      cap5._form is not None and cap5._form.isEnabled() is False
      and cap5.can_reset() is False and sw5._btn_reset.isHidden() is True)
cap5._dlg._first.setCurrentIndex(1)
check("未选打印机 ⇒ 即使控件被程序改值也不标脏、不点亮 ●/应用",
      cap5.is_dirty() is False and not sw5._nav.item(7).text().endswith("●")
      and sw5._btn_apply.isEnabled() is False,
      f"nav={sw5._nav.item(7).text()!r} apply={sw5._btn_apply.isEnabled()}")
sw5._on_cancel()


# ── ⑥ 打印缩放：灰掉的百分比不标脏、不回写 ─────────────────────────────
win6 = gui.MainWindow(config_path=paths.config_path())
win6._cloud_client = None
win6._config.scale_mode = "fit"
win6._config.scale_percent = 100
sw6 = gui.SettingsWindow(win6)
sw6.open_page("print_scale")
ps6 = sw6._pages["print_scale"]
ps6._dlg._percent.setValue(133)              # fit 模式下控件是灰的
check("fit 模式下改灰掉的百分比：页面不脏、应用保持禁用、值仍是已保存的 100",
      ps6.is_dirty() is False and sw6._btn_apply.isEnabled() is False
      and ps6.values()[1] == 100, f"dirty={ps6.is_dirty()} vals={ps6.values()}")
ps6._dlg._mode.setCurrentIndex(2)            # 切到自定义百分比
ps6._dlg._percent.setValue(133)
sw6._on_apply()
check("切自定义百分比后 133 正常落盘", win6._config.scale_percent == 133
      and win6._config.scale_mode == "percent")
ps6._dlg._mode.setCurrentIndex(0)            # 回 fit：旧 133 保留不动
ps6._dlg._percent.setValue(88)
sw6._on_apply()
check("再切回 fit：灰掉的 88 不覆盖已保存的 133",
      win6._config.scale_mode == "fit" and win6._config.scale_percent == 133,
      f"mode={win6._config.scale_mode} percent={win6._config.scale_percent}")
sw6._on_cancel()


# ── ⑧ 常规页默认值：两框都 False，未自启时静默禁用且清空 ───────────────
_old_status = gui.startup.status
gui.startup.status = lambda: {"enabled": False, "silent": False, "command": "",
                              "expected": "", "current": False}
try:
    stp = gui.StartupSettingsPage(SimpleNamespace(_theme_manager=None,
                                                  _log=lambda *a, **k: None))
    check("常规页默认：开机自启未勾、静默未勾，且静默复选框禁用",
          stp.values() == {"enabled": False, "silent": False}
          and stp._silent.isEnabled() is False and stp._silent.isChecked() is False,
          f"vals={stp.values()} enabled={stp._silent.isEnabled()} "
          f"checked={stp._silent.isChecked()}")
    stp._chk.setChecked(True)
    check("勾上自启 ⇒ 静默解除禁用且默认仍未勾",
          stp._silent.isEnabled() is True and stp._silent.isChecked() is False)
    stp._silent.setChecked(True)
    stp._chk.setChecked(False)
    check("取消自启 ⇒ 静默被禁用并清空，有效值回到两框 False",
          stp._silent.isEnabled() is False and stp.values() == {"enabled": False, "silent": False})
finally:
    gui.startup.status = _old_status


# ── ⑨ 底栏「已修改 N 项」逐字段累加每个小修改 ─────────────────────────
win7 = gui.MainWindow(config_path=paths.config_path())
win7._cloud_client = None
_pick_queue(win7, "QueueCountProbe")
sw7 = gui.SettingsWindow(win7)
sw7.open_page("blank_split")
bs7 = sw7._pages["blank_split"]
bs7._dlg._th_manual.setValue(50)
bs7._dlg._th_auto.setValue(70)
check("空白页率拆单改两个阈值 ⇒ 已修改 2 项（不是 1）",
      bs7.dirty_item_count() == 2 and "已修改 2 项" in sw7._hint.text(),
      f"count={bs7.dirty_item_count()} hint={sw7._hint.text()}")
bs7._dlg._min_blanks.setValue(20)
check("再改张数阈值 ⇒ 累加到 3 项",
      bs7.dirty_item_count() == 3 and "已修改 3 项" in sw7._hint.text(),
      f"count={bs7.dirty_item_count()} hint={sw7._hint.text()}")
sw7.open_page("big_job_guard")
bj7 = sw7._pages["big_job_guard"]
bj7._dlg._threshold.setValue(80)
bj7._dlg._pause.setValue(300)
check("大作业保护同时改阈值与停顿 ⇒ 该页按 2 项累加进总数",
      bj7.dirty_item_count() == 2 and "已修改 5 项" in sw7._hint.text(),
      f"bj={bj7.dirty_item_count()} hint={sw7._hint.text()}")
sw7.open_page("print_scale")
ps7 = sw7._pages["print_scale"]
ps7._dlg._mode.setCurrentIndex(2)
ps7._dlg._percent.setValue(150)
check("打印缩放同时改模式与百分比 ⇒ 按 2 项累加（总 7 项）",
      ps7.dirty_item_count() == 2 and "已修改 7 项" in sw7._hint.text(),
      f"scale={ps7.dirty_item_count()} hint={sw7._hint.text()}")
sw7._confirm_close = lambda: True
sw7._on_cancel()


# ── ⑦ 攒批列表最大化/手动尺寸不被内部逻辑收回 ─────────────────────────
from ui.dialogs.stack_queue_dialog import StackQueueDialog  # noqa: E402

dlg = StackQueueDialog()
dlg.show()
_app.processEvents()
dlg.showMaximized()
_app.processEvents()
check("前置：攒批列表可最大化", dlg.isMaximized() is True)
fit_moved = _fit_resident_window_on_screen(dlg)
check("最大化后 _fit_resident_window_on_screen 不动几何、不撤销最大化",
      fit_moved is False and dlg.isMaximized() is True,
      f"moved={fit_moved} max={dlg.isMaximized()}")
dlg._shape_sig = None
dlg._apply_shape()
check("最大化后形状变化 _apply_shape 只调最小尺寸，不打回普通窗口",
      dlg.isMaximized() is True)
dlg.showNormal()
_app.processEvents()
dlg.resize(1500, 900)
_app.processEvents()
manual_before = QSize(dlg.width(), dlg.height())
dlg._shape_sig = None
dlg._apply_shape()
check("操作员手动拉大的非最大化窗口，形状变化不再被缩回名义尺寸",
      QSize(dlg.width(), dlg.height()) == manual_before,
      f"before={manual_before} after=({dlg.width()},{dlg.height()})")
dlg.close()

print()
print("设置子系统审查修复回归:", "全部通过 ✅" if ok_all else "存在失败 ❌")
shutil.rmtree(_TMP, ignore_errors=True)
sys.exit(0 if ok_all else 1)
