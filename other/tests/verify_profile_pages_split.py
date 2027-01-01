# -*- coding: utf-8 -*-
"""验收脚本 · 设置窗「打印速度」与「打印机双面能力」两页真正分开（2027-01-01）

判定口径：
  ① 两页是两套独立表单：速度页只有速度模型 / 放行门槛 / 下一单闸门 / 打印测速，
     不出现双面能力下拉与手动页序控件；能力页只有能力三态与手动页序，不出现速度控件；
  ② 改哪一页就只点亮哪一页侧栏的 ●；切页不丢另一页未保存的填写；
  ③ 确认/应用同时保存两页，各写各的字段互不覆盖；
  ④ 能力页保存后，已建好的速度页按新档案重建：横幅、只读态、控件可用性跟新能力一致，
     不会停在旧能力的「未确认/人工翻纸」页面。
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
_TMP = tempfile.mkdtemp(prefix="hn_profile_split_")
os.environ["APPDATA"] = _TMP
os.environ.setdefault("QT_QPA_PLATFORM", "offscreen")
sys.path.insert(0, LOCAL_TOOL)
os.chdir(LOCAL_TOOL)

from PySide6.QtWidgets import (QApplication, QDoubleSpinBox, QMessageBox,  # noqa: E402
                               QPushButton)

_app = QApplication.instance() or QApplication([])
import gui  # noqa: E402
import paths  # noqa: E402

gui.QMessageBox.warning = staticmethod(lambda *a, **k: QMessageBox.Ok)
gui.QMessageBox.information = staticmethod(lambda *a, **k: QMessageBox.Ok)
gui.QMessageBox.question = staticmethod(lambda *a, **k: QMessageBox.Yes)

ok_all = True


def check(name, cond, detail=""):
    global ok_all
    if not cond:
        ok_all = False
    print(f"[{'PASS' if cond else 'FAIL'}] {name}" + (f"  -- {detail}" if detail else ""))


win = gui.MainWindow(config_path=paths.config_path())
win._cloud_client = None
win._printer_combo.addItem("QueueSplitProbe", "QueueSplitProbe")
win._printer_combo.setCurrentIndex(win._printer_combo.count() - 1)
win._config.update_profile(
    "QueueSplitProbe", auto_duplex=False, manual_duplex=True,
    capability_source="manual", first="odd", reverse_second=True)

sw = gui.SettingsWindow(win)

# ── ① 两页是两套独立表单 ────────────────────────────────────────────────
sw.open_page("print_speed")
speed_page = sw._pages["print_speed"]
sd = speed_page._dlg
check("速度页是 PrintSpeedDialog，带速度模型 / 门槛 / 闸门控件",
      isinstance(sd, gui.PrintSpeedDialog)
      and all(hasattr(sd, n) for n in ("_a", "_b", "_ratio", "_ready", "_next_gate")))
check("速度页不出现双面能力下拉与手动页序控件",
      not hasattr(sd, "_cap") and not hasattr(sd, "_first") and not hasattr(sd, "_reverse"))
_speed_btns = speed_page.findChildren(QPushButton)
check("速度页保留专属的「打印测速」按钮，底栏保存/取消已由设置窗接管",
      any(b is getattr(sd, "_btn_cal", None) for b in _speed_btns)
      and any(b is getattr(sd, "_btn_reset", None) for b in _speed_btns)
      and not any(b is getattr(sd, "_btn_save", None) for b in _speed_btns)
      and not any(b is getattr(sd, "_btn_cancel", None) for b in _speed_btns),
      str([type(b).__name__ for b in _speed_btns]))

sw.open_page("duplex")
cap_page = sw._pages["duplex"]
cd = cap_page._dlg
check("能力页是 PrinterDuplexCapabilityDialog，带能力三态与手动页序控件",
      isinstance(cd, gui.PrinterDuplexCapabilityDialog)
      and all(hasattr(cd, n) for n in ("_cap", "_first", "_reverse", "_rotate", "_by")))
check("能力页不出现速度模型 / 门槛输入框",
      not hasattr(cd, "_a") and not hasattr(cd, "_ratio")
      and len(cap_page.findChildren(QDoubleSpinBox)) == 0)
_cap_btns = cap_page.findChildren(QPushButton)
check("能力页没有速度页的「打印测速」按钮（按钮与页面身份一致）",
      not hasattr(cd, "_btn_cal") and not hasattr(cd, "calibrate_requested")
      and not any(b is getattr(sd, "_btn_cal", None) for b in _cap_btns)
      and not any(b is getattr(sd, "_btn_reset", None) for b in _cap_btns),
      str([type(b).__name__ for b in _cap_btns]))

# ── ② 脏点独立 + 切页保留未保存内容 ─────────────────────────────────────
sw.open_page("print_speed")
sd._a.setValue(13.0)
check("只改速度字段 ⇒ 只有「打印速度」亮 ●，能力页不脏",
      speed_page.is_dirty() is True and cap_page.is_dirty() is False
      and sw._nav.item(6).text().endswith("●")
      and not sw._nav.item(7).text().endswith("●"),
      f"nav6={sw._nav.item(6).text()!r} nav7={sw._nav.item(7).text()!r}")

sw.open_page("duplex")
cd._cap.setCurrentIndex(2)            # 人工确认：支持自动双面
check("再改能力字段 ⇒ 两页各自亮自己的 ●",
      sw._nav.item(6).text().endswith("●") and sw._nav.item(7).text().endswith("●"),
      f"nav6={sw._nav.item(6).text()!r} nav7={sw._nav.item(7).text()!r}")
sw.open_page("print_speed")
check("切回速度页，未保存的速度值还在", sd._a.value() == 13.0, f"{sd._a.value()}")
sw.open_page("duplex")
check("切回能力页，未保存的能力选择还在", cd._cap.currentIndex() == 2,
      f"{cd._cap.currentIndex()}")

# ── ③ 应用同时保存两页、互不覆盖 ────────────────────────────────────────
sw._on_apply()
prof = win._config.get_profile("QueueSplitProbe")
check("应用后两页的改动都落进同一份队列档案",
      prof.auto_duplex is True and prof.speed_manual_a == 13.0,
      f"auto={prof.auto_duplex} speed_a={prof.speed_manual_a}")
check("应用后两页都不脏、侧栏 ● 熄灭",
      sw._pages["duplex"].is_dirty() is False
      and sw._pages["print_speed"].is_dirty() is False
      and not sw._nav.item(6).text().endswith("●")
      and not sw._nav.item(7).text().endswith("●"),
      f"nav6={sw._nav.item(6).text()!r} nav7={sw._nav.item(7).text()!r}")

# ── ④ 能力保存后速度页必须按新档案重建 ─────────────────────────────────
new_speed = sw._pages["print_speed"]
nsd = new_speed._dlg
check("能力保存后速度页已重建为新档案快照（不是旧对象）",
      new_speed is not speed_page and new_speed.is_dirty() is False)
check("改为自动双面后，速度页横幅/只读态/控件全部跟随新能力",
      new_speed._readonly is True and nsd._capability is True
      and not nsd._a.isEnabled() and not nsd._ratio.isEnabled()
      and "自动双面" in nsd._banner.text() and "不生效" in nsd._banner.text(),
      f"readonly={new_speed._readonly} cap={nsd._capability} a_en={nsd._a.isEnabled()}")

sw.open_page("duplex")
cur_cap = sw._pages["duplex"]
cur_cd = cur_cap._dlg
cur_cd._cap.setCurrentIndex(1)        # 改回：人工确认不支持自动双面
sw.open_page("print_speed")
sw._on_apply()
latest = sw._pages["print_speed"]
lsd = latest._dlg
prof = win._config.get_profile("QueueSplitProbe")
check("改回人工翻纸后，速度页再次重建并恢复可调",
      latest is not new_speed and latest._readonly is False
      and lsd._capability is False and lsd._a.isEnabled()
      and "现在就生效" in lsd._banner.text()
      and prof.auto_duplex is False and prof.manual_duplex is True,
      f"readonly={latest._readonly} cap={lsd._capability} a_en={lsd._a.isEnabled()} "
      f"auto={prof.auto_duplex}")
check("能力页保存不覆盖之前已保存的速度字段",
      prof.speed_manual_a == 13.0, f"speed_a={prof.speed_manual_a}")

print()
print("设置窗两页分开验收:", "全部通过 ✅" if ok_all else "存在失败 ❌")
shutil.rmtree(_TMP, ignore_errors=True)
sys.exit(0 if ok_all else 1)
