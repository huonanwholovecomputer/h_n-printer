# -*- coding: utf-8 -*-
"""验收脚本 · 弹窗不允许被强制最小化 / 最大化

用户现场（2026-12-02）：
  「本地打印工具的各个弹窗在被强制最小化或者强制最大化之后会出现显示问题。」
  截图：把「自检」提示框强制最小化后，它缩成屏幕底部一个约 250×40 的小悬浮标题条
  （只剩标题和 ✕，没有任务栏按钮、没有还原入口）；强制最大化时 QMessageBox / 手动双面
  翻纸窗铺满整屏，标题留在左上、按钮被推到右下，中间整片空白。

判定口径：
  ① 守卫装在 QApplication 上，只拦 QDialog 的 WindowMinimized / WindowMaximized；
  ② 普通对话框、QMessageBox、Qt.Tool 常驻窗被强制最小化/最大化后都必须回到 normal，
     且几何回到进入该状态之前的 normalGeometry；
  ③ QMainWindow（主窗口）完全不受影响 —— other/tests/verify_tab_jump_brings_front.py:177
     还在测 `win.showMinimized()`；
  ④ 反向对照：卸载守卫后同样的最小化必须**停住**（证明是守卫在起作用，不是 offscreen
     平台自己恢复了）；
  ⑤ 变异自证：把守卫的状态掩码清零后，最小化也必须停住（证明掩码判断是承重的）；
  ⑥ main.py 确实在 QApplication 之后、MainWindow 之前安装了守卫。

    python other/tests/verify_dialog_window_state.py     # exit 0 = 全绿
"""
import io
import os
import re
import sys

sys.stdout = io.TextIOWrapper(sys.stdout.buffer, encoding="utf-8", errors="replace",
                              line_buffering=True)

REPO = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
LOCAL_TOOL = os.path.join(REPO, "local_print_tool")
sys.path.insert(0, LOCAL_TOOL)

os.environ.setdefault("QT_QPA_PLATFORM", "offscreen")

from PySide6.QtCore import Qt  # noqa: E402
from PySide6.QtTest import QTest  # noqa: E402
from PySide6.QtWidgets import (  # noqa: E402
    QApplication,
    QDialog,
    QLabel,
    QMainWindow,
    QMessageBox,
    QPushButton,
    QVBoxLayout,
)

app = QApplication.instance() or QApplication([])

import window_state_guard as wsg  # noqa: E402

OK_ALL = True


def check(name, cond, detail=""):
    global OK_ALL
    if not cond:
        OK_ALL = False
    print(f"[{'PASS' if cond else 'FAIL'}] {name}" + (f"  -- {detail}" if detail else ""))


def pump(ms=60):
    """等定时器 + 事件队列走完（守卫用 QTimer.singleShot(0) 还原）。"""
    QTest.qWait(ms)


def read(rel):
    with io.open(os.path.join(REPO, rel), encoding="utf-8", errors="replace") as f:
        return f.read()


def make_dialog(title="守卫探针", tool=False, stays_on_top=False):
    dlg = QDialog()
    dlg.setWindowTitle(title)
    lay = QVBoxLayout(dlg)
    lay.addWidget(QLabel("内容"))
    lay.addWidget(QPushButton("确定"))
    if tool:
        dlg.setWindowFlag(Qt.Tool, True)
    if stays_on_top:
        dlg.setWindowFlag(Qt.WindowStaysOnTopHint, True)
    dlg.resize(420, 260)
    return dlg


def bad_state(dlg):
    return dlg.windowState().value & wsg._BAD_STATES


def force_and_check(dlg, state, label):
    """强制进入 state → 等守卫还原 → 断言回到 normal 且几何没变。"""
    geo_before = dlg.geometry()
    dlg.setWindowState(state)
    pump()
    check(f"{label}：状态回到普通窗口", bad_state(dlg) == 0,
          f"state={dlg.windowState().value}")
    check(f"{label}：几何回到进入前的 normalGeometry", dlg.geometry() == geo_before,
          f"geo={dlg.geometry().getRect()}")
    check(f"{label}：窗口仍可见", dlg.isVisible())


# ─────────────────────── ① 静态接线 ───────────────────────
print("=== ① 静态接线 ===")
main_src = read("local_print_tool/main.py")
guard_src = read("local_print_tool/window_state_guard.py")

check("main.py 在 QApplication(sys.argv) 之后安装 window_state_guard",
      re.search(r"app\s*=\s*QApplication\(sys\.argv\)[\s\S]{0,900}?"
                r"from window_state_guard import install", main_src) is not None)
check("main.py 的安装早于 MainWindow 构造",
      (main_src.find("from window_state_guard import install")
       < main_src.find("from gui import MainWindow")) if
      ("from window_state_guard import install" in main_src
       and "from gui import MainWindow" in main_src) else False)
check("守卫只对 QDialog 生效（源码有 isinstance(obj, QDialog)）",
      "isinstance(obj, QDialog)" in guard_src)
check("守卫同时监听 WindowStateChange 与 Show",
      "QEvent.WindowStateChange" in guard_src and "QEvent.Show" in guard_src)

# ─────────────────────── ② 普通对话框 ───────────────────────
print("=== ② 普通对话框 ===")
guard = wsg.install(app)
check("安装返回守卫对象", isinstance(guard, wsg._DialogWindowStateGuard))
check("install 幂等（第二次返回同一对象）", wsg.install(app) is guard)

dlg = make_dialog("普通对话框")
dlg.show()
pump(80)
check("普通对话框正常显示", dlg.isVisible() and bad_state(dlg) == 0)
force_and_check(dlg, Qt.WindowMinimized, "普通对话框被强制最小化")
force_and_check(dlg, Qt.WindowMaximized, "普通对话框被强制最大化")
force_and_check(dlg, Qt.WindowMinimized, "普通对话框再次被强制最小化")
dlg.close()
pump(20)

# ─────────────────────── ③ QMessageBox（现场主角）───────────────────────
print("=== ③ QMessageBox ===")
box = QMessageBox(QMessageBox.Information, "自检", "这是自检内容。", QMessageBox.Ok)
box.show()
pump(80)
check("QMessageBox 正常显示", box.isVisible() and bad_state(box) == 0)
force_and_check(box, Qt.WindowMinimized, "QMessageBox 被强制最小化")
force_and_check(box, Qt.WindowMaximized, "QMessageBox 被强制最大化")
box.close()
pump(20)

# ─────────────────────── ④ Qt.Tool 常驻窗 ───────────────────────
print("=== ④ Qt.Tool 常驻窗（翻纸窗/攒批列表同款）===")
tool_dlg = make_dialog("常驻工具窗", tool=True, stays_on_top=True)
tool_dlg.show()
pump(80)
check("Qt.Tool 常驻窗正常显示", tool_dlg.isVisible() and bad_state(tool_dlg) == 0)
check("Qt.Tool 常驻窗没有任务栏按钮的窗口样式（仅确认是 Tool）",
      bool(tool_dlg.windowFlags() & Qt.Tool))
force_and_check(tool_dlg, Qt.WindowMinimized, "Qt.Tool 常驻窗被强制最小化")
force_and_check(tool_dlg, Qt.WindowMaximized, "Qt.Tool 常驻窗被强制最大化")
tool_dlg.close()
pump(20)

# ─────────────────────── ⑤ 初始就以最大化显示 ───────────────────────
print("=== ⑤ 初始最大化显示的对话框 ===")
dlg_max = make_dialog("初始最大化对话框")
dlg_max.showMaximized()
pump(100)
check("showMaximized() 的对话框也被还原为普通窗口", bad_state(dlg_max) == 0,
      f"state={dlg_max.windowState().value}")
check("showMaximized() 的对话框仍可见", dlg_max.isVisible())
dlg_max.close()
pump(20)

# ─────────────────────── ⑤b 显式放行的大功能窗可以最大化 ───────────────────────
print("=== ⑤b 显式放行的大功能窗 ===")
allowed = make_dialog("大功能窗")
check("未调 allow_maximize 前不算放行", wsg.allows_maximize(allowed) is False)
wsg.allow_maximize(allowed)
check("allow_maximize 打上放行标记", wsg.allows_maximize(allowed) is True)
check("allow_maximize 加上原生最大化按钮",
      bool(allowed.windowFlags() & Qt.WindowMaximizeButtonHint))
allowed.show()
pump(80)
allowed.showMaximized()
pump(80)
check("放行的大功能窗最大化后保持最大化（不再被强制收回）",
      allowed.isMaximized(), f"state={allowed.windowState().value}")
allowed.showNormal()
pump(60)
allowed.setWindowState(Qt.WindowMinimized)
pump(80)
check("放行最大化不等于放行最小化：最小化仍被还原为普通窗口",
      not allowed.isMinimized() and bad_state(allowed) == 0,
      f"state={allowed.windowState().value}")
allowed.close()
pump(20)

# ─────────────────────── ⑥ 主窗口不受影响 ───────────────────────
print("=== ⑥ QMainWindow 不受影响 ===")
win = QMainWindow()
win.setWindowTitle("主窗口探针")
win.resize(640, 480)
win.show()
pump(60)
win.showMinimized()
pump(60)
check("主窗口仍可最小化", win.isMinimized(), f"state={win.windowState().value}")
win.showMaximized()
pump(60)
check("主窗口仍可最大化", win.isMaximized(), f"state={win.windowState().value}")
win.close()
pump(20)

# ─────────────────────── ⑦ 反向对照：卸载守卫 ───────────────────────
print("=== ⑦ 反向对照：卸载守卫后必须停住 ===")
wsg.uninstall(app)
ctrl = make_dialog("无守卫对照")
ctrl.show()
pump(60)
ctrl.setWindowState(Qt.WindowMinimized)
pump(80)
check("卸载守卫后最小化确实停住（证明断言能红）", ctrl.isMinimized(),
      f"state={ctrl.windowState().value}")
ctrl.setWindowState(Qt.WindowNoState)
pump(40)
ctrl.close()
pump(20)
guard = wsg.install(app)

# ─────────────────────── ⑧ 变异自证：掩码清零 ───────────────────────
print("=== ⑧ 变异自证：状态掩码清零 ===")
saved_mask = wsg._BAD_STATES
try:
    wsg._BAD_STATES = 0
    mutant = make_dialog("变异对照")
    mutant.show()
    pump(60)
    mutant.setWindowState(Qt.WindowMinimized)
    pump(80)
    check("掩码清零后最小化停住（证明掩码判断承重）", mutant.isMinimized(),
          f"state={mutant.windowState().value}")
    mutant.setWindowState(Qt.WindowNoState)
    pump(40)
    mutant.close()
    pump(20)
finally:
    wsg._BAD_STATES = saved_mask

# 复原后守卫必须继续工作
post = make_dialog("复原后探针")
post.show()
pump(60)
post.setWindowState(Qt.WindowMaximized)
pump(80)
check("掩码复原后守卫继续生效", bad_state(post) == 0)
post.close()
pump(20)

print()
print("=== 结果 ===")
print("全绿" if OK_ALL else "有失败项")
sys.exit(0 if OK_ALL else 1)
