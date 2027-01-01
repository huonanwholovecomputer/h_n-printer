# -*- coding: utf-8 -*-
"""验收脚本 · 子窗口最大化分档（2027-01-01 用户要求）

用户口径：Python 版某些子窗口需要支持最大化，不能一律强制收回窗口大小；
但双面打印指示器（手动双面翻纸窗）、大订单拆单/大作业分块指示窗等小弹窗不允许放大。

判定口径（与 C# 侧 ResizeMode 分档一致）：
  ① 大尺寸功能窗显式 allow_maximize(self)：带原生最大化按钮，守卫放行最大化；
  ② 小弹窗不调用 allow_maximize：没有最大化按钮，强行最大化会被守卫还原且几何不变；
  ③ 放行最大化不等于放行最小化：大窗被强行最小化仍还原；
  ④ 静态分档表逐类钉住，防止新加大窗漏标或小弹窗被误放行。
"""
import io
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
_TMP = tempfile.mkdtemp(prefix="hn_maximize_policy_")
os.environ["APPDATA"] = _TMP
os.environ.setdefault("QT_QPA_PLATFORM", "offscreen")
sys.path.insert(0, LOCAL_TOOL)
os.chdir(LOCAL_TOOL)

from PySide6.QtCore import Qt  # noqa: E402
from PySide6.QtTest import QTest  # noqa: E402
from PySide6.QtWidgets import QApplication  # noqa: E402

_app = QApplication.instance() or QApplication([])
import window_state_guard as wsg  # noqa: E402

wsg.install(_app)
import gui  # noqa: E402
from ui.dialogs.cloud_dialogs import CloudTaskListWindow, OfflineOrdersDialog  # noqa: E402
from ui.dialogs.duplex_remedy_dialog import DuplexRemedyDialog  # noqa: E402
from ui.dialogs.stack_queue_dialog import StackQueueDialog  # noqa: E402
from ui.dialogs.split_print_dialog import SplitPrintDialog  # noqa: E402

ok_all = True


def check(name, cond, detail=""):
    global ok_all
    if not cond:
        ok_all = False
    print(f"[{'PASS' if cond else 'FAIL'}] {name}" + (f"  -- {detail}" if detail else ""))


def _class_src(rel, cls_name):
    with io.open(os.path.join(LOCAL_TOOL, rel), encoding="utf-8", errors="replace") as f:
        src = f.read()
    start = src.find(f"class {cls_name}(")
    if start < 0:
        return ""
    end = src.find("\nclass ", start + 1)
    return src[start:end] if end > 0 else src[start:]


# ── ① 静态分档表 ────────────────────────────────────────────────────────
print("=== ① 静态分档表 ===")
ALLOWED = {
    "ui/settings/settings_window.py": ["SettingsWindow"],
    "ui/dialogs/stack_queue_dialog.py": ["StackQueueDialog"],
    "ui/dialogs/cloud_dialogs.py": ["CloudTaskListWindow", "OfflineOrdersDialog"],
    "ui/dialogs/duplex_remedy_dialog.py": ["DuplexRemedyDialog"],
    "ui/dialogs/external_print_dialog.py": ["ExternalPrintDialog"],
    "log_manager_dialog.py": ["LogManagerDialog"],
    "cloud_font_dialog.py": ["CloudFontDialog", "UploadFontsDialog"],
    "publisher_dialog.py": ["PublisherDialog"],
    "publisher_tracker.py": ["PublisherTrackerWindow"],
    "pause_schedule_dialog.py": ["PauseScheduleDialog"],
}
DENIED = {
    "ui/dialogs/manual_duplex_dialog.py": ["ManualDuplexDialog", "PrevOrderDialog"],
    "ui/dialogs/split_print_dialog.py": ["SplitPrintDialog"],
    "ui/dialogs/external_print_dialog.py": ["ExternalPagesPromptDialog"],
    "ui/dialogs/misc_dialogs.py": ["FontHelpDialog", "UpdateChannelDialog"],
    "pause_schedule_dialog.py": ["_RuleDialog"],
    "ui/settings/setting_dialogs.py": [
        "PrinterDuplexCapabilityDialog", "PrintSpeedDialog", "DefaultTaskOptionsDialog",
        "PrintScaleDialog", "BlankSplitDialog", "BigJobGuardDialog",
    ],
}
for rel, names in ALLOWED.items():
    for name in names:
        body = _class_src(rel, name)
        check(f"大尺寸功能窗 {name} 显式放行最大化（{rel}）",
              bool(body) and "allow_maximize(self)" in body)
for rel, names in DENIED.items():
    for name in names:
        body = _class_src(rel, name)
        check(f"小弹窗 {name} 不允许最大化（{rel}）",
              bool(body) and "allow_maximize(self)" not in body)

# 小弹窗同时锁死普通拖拽放大：去掉原生可缩放边框（MSWindowsFixedSizeDialogHint）
LOCKED = {
    "ui/dialogs/manual_duplex_dialog.py": ["ManualDuplexDialog", "PrevOrderDialog"],
    "ui/dialogs/split_print_dialog.py": ["SplitPrintDialog"],
    "ui/dialogs/external_print_dialog.py": ["ExternalPagesPromptDialog"],
    "ui/dialogs/misc_dialogs.py": ["FontHelpDialog", "UpdateChannelDialog"],
    "pause_schedule_dialog.py": ["_RuleDialog"],
    "ui/settings/setting_dialogs.py": [
        "PrinterDuplexCapabilityDialog", "PrintSpeedDialog", "DefaultTaskOptionsDialog",
        "PrintScaleDialog", "BlankSplitDialog", "BigJobGuardDialog",
    ],
}
for rel, names in LOCKED.items():
    for name in names:
        body = _class_src(rel, name)
        check(f"小弹窗 {name} 构造期调用 lock_resize（禁止拖边/贴边放大）",
              bool(body) and "lock_resize(self)" in body)
with io.open(os.path.join(LOCAL_TOOL, "gui.py"), encoding="utf-8", errors="replace") as _f:
    _gui_src = _f.read()
check("标签页管理与退出确认两个动态 QDialog 也锁死拖拽放大",
      _gui_src.count("_lock_dialog_resize(dlg)") >= 2)


# ── ② 放行的大窗：带最大化按钮，最大化后保持最大化 ──────────────────────
print("=== ② 放行的大功能窗 ===")
allowed_reps = [
    ("云端任务列表", CloudTaskListWindow()),
    ("离线未同步订单", OfflineOrdersDialog()),
    ("半成品补救", DuplexRemedyDialog()),
    ("攒批/打印列表", StackQueueDialog()),
]
for label, d in allowed_reps:
    check(f"{label}带原生最大化按钮且被守卫放行",
          bool(d.windowFlags() & Qt.WindowMaximizeButtonHint)
          and wsg.allows_maximize(d) is True
          and not (d.windowFlags() & Qt.MSWindowsFixedSizeDialogHint))

bad_state = lambda d: d.windowState().value & wsg._BAD_STATES  # noqa: E731
big = allowed_reps[0][1]
big.show()
QTest.qWait(80)
big.showMaximized()
QTest.qWait(100)
check("放行的大窗最大化后保持最大化（不再被强制收回）",
      big.isMaximized() and big.isVisible(),
      f"state={big.windowState().value}")
big.setWindowState(Qt.WindowMinimized)
QTest.qWait(100)
check("放行最大化不等于放行最小化：大窗最小化仍被还原",
      not big.isMinimized() and bad_state(big) == 0,
      f"state={big.windowState().value}")
big.close()
for _label, d in allowed_reps[1:]:
    d.close()
QTest.qWait(30)


# ── ③ 小弹窗：无最大化按钮，强行最大化被还原且几何不变 ──────────────────
print("=== ③ 小弹窗不允许放大 ===")
small_reps = [
    ("手动双面翻纸窗（双面打印指示器）", gui.ManualDuplexDialog()),
    ("拆单/分块指示窗（大订单拆单）", SplitPrintDialog()),
]
for label, d in small_reps:
    check(f"{label}没有最大化按钮、未被打上放行标记、且带固定边框标志（禁止拖拽放大）",
          not (d.windowFlags() & Qt.WindowMaximizeButtonHint)
          and wsg.allows_maximize(d) is False
          and bool(d.windowFlags() & Qt.MSWindowsFixedSizeDialogHint))
    d.show()
    QTest.qWait(80)
    geo_before = d.geometry()
    d.showMaximized()
    QTest.qWait(100)
    check(f"{label}强行最大化被守卫生效：状态回普通、几何不变",
          not d.isMaximized() and bad_state(d) == 0 and d.geometry() == geo_before,
          f"state={d.windowState().value} geo={d.geometry().getRect()}")
    d.close()
    QTest.qWait(20)

print()
print("==== 子窗口最大化分档验收:", "全部通过 ✅" if ok_all else "存在失败 ❌")
shutil.rmtree(_TMP, ignore_errors=True)
sys.exit(0 if ok_all else 1)
