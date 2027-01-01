# -*- coding: utf-8 -*-
"""验收脚本 · 启动首帧显形守卫（2027-01-01 启动白屏一闪修复）

现场：每次启动主窗口先闪一整块纯白（录屏复现：窗口出现后连续 2~3 帧客户区纯白，
均值 225~240），约 0.2~0.5 秒后才出现深色界面（Windows 深色主题 + 跟随系统）。
根因：主窗口首次 show() 时 Windows 先映射出原生窗口，而 Qt 此刻才在算 443 个控件的
首次样式 / 布局 / 首帧绘制（实测首帧 Paint 处理完要 200~350ms），这段时间客户区
还没画过 —— 就是纯白。

修法（local_print_tool/startup_reveal.py）：首次 show 时先把不透明度设 0，等顶层窗口
首个 QEvent.Paint 处理完（QTimer.singleShot(0) 排到本轮绘制之后）再把不透明度恢复 1；
只生效一次，之后 hide()/show()（收进托盘再恢复）不再改透明度。

判据：
1. 接线：MainWindow.showEvent 调 arm_first_show(self)；模块里 0 → Paint → 1 齐全。
2. 行为（offscreen）：
   - show() 后、事件循环处理之前，只调了 setWindowOpacity(0.0)，还没恢复 1.0
     （透明阶段用户看不到未绘制的白底）；
   - 事件循环跑过首帧 Paint 后恢复 setWindowOpacity(1.0)；
   - 收进托盘再 show（第二次）不再置 0，透明度只动这一次；
   - 重复调用 arm_first_show 幂等，不会把已显形的窗口重新变透明。

    python other/tests/verify_startup_reveal.py     # exit 0 = 全绿
"""
import io
import os
import sys
import tempfile

sys.stdout = io.TextIOWrapper(sys.stdout.buffer, encoding="utf-8", errors="replace",
                              line_buffering=True)

REPO = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
LOCAL_TOOL = os.path.join(REPO, "local_print_tool")

_SANDBOX = tempfile.mkdtemp(prefix="hn_startup_reveal_")
os.environ["APPDATA"] = _SANDBOX
os.environ.setdefault("QT_QPA_PLATFORM", "offscreen")
sys.path.insert(0, LOCAL_TOOL)
os.chdir(LOCAL_TOOL)

PASS = 0
FAIL = 0


def check(label, cond, detail=""):
    global PASS, FAIL
    if cond:
        PASS += 1
        print(f"[PASS] {label}")
    else:
        FAIL += 1
        print(f"[FAIL] {label}  --  {detail}")


print("\n① 静态：源码齐全 + MainWindow.showEvent 接线")
_reveal_src = open(os.path.join(LOCAL_TOOL, "startup_reveal.py"), encoding="utf-8").read()
_ops_src = open(os.path.join(LOCAL_TOOL, "ui", "mixins", "ops_mixin.py"),
                encoding="utf-8").read()
check("首帧显形模块存在且定义 arm_first_show",
      "def arm_first_show(window)" in _reveal_src)
check("首次 show 先 setWindowOpacity(0.0)",
      "window.setWindowOpacity(0.0)" in _reveal_src)
check("盯住顶层窗口首个 QEvent.Paint",
      "event.type() == QEvent.Paint" in _reveal_src
      and "self._window" in _reveal_src)
check("Paint 处理完用 singleShot(0) 再恢复显形（不是 Paint 里同步改）",
      "QTimer.singleShot(0, self._reveal)" in _reveal_src
      and "win.setWindowOpacity(1.0)" in _reveal_src)
check("兜底定时器（首帧一直不来也不让窗口永远透明）",
      "_FALLBACK_REVEAL_MS" in _reveal_src and "filt._reveal" in _reveal_src)
check("MainWindow.showEvent 调 arm_first_show(self)",
      "from startup_reveal import arm_first_show" in _ops_src
      and "arm_first_show(self)" in _ops_src)
_seg = _ops_src[_ops_src.index("def showEvent(self, event):"):][:1400]
check("接线在 showEvent 内（先 super().showEvent 再装守卫，重复 show 由模块幂等兜住）",
      _seg.index("super().showEvent(event)") < _seg.index("arm_first_show(self)"))

print("\n② 行为：首次 show 透明 → 首帧 Paint 后显形 → 第二次 show 不再透明化")
from PySide6.QtWidgets import QApplication, QWidget  # noqa: E402

app = QApplication.instance() or QApplication([])

from startup_reveal import arm_first_show  # noqa: E402


class _Probe(QWidget):
    """和 MainWindow 一样在 showEvent 里装守卫；记录每次 setWindowOpacity 调用的值。"""

    def __init__(self):
        super().__init__()
        self.opacity_calls = []

    def setWindowOpacity(self, v):  # noqa: N802（Qt 命名）
        self.opacity_calls.append(round(float(v), 2))
        super().setWindowOpacity(v)

    def showEvent(self, event):  # noqa: N802
        super().showEvent(event)
        arm_first_show(self)


p = _Probe()
p.resize(240, 120)
p.show()
check("show() 后、事件循环处理前：已置 0.0 且尚未恢复 1.0（未绘制阶段不可见）",
      p.opacity_calls == [0.0] and p.isVisible(), str(p.opacity_calls))
check("show() 后窗口已可见（isVisible=True，不是被藏起来）", p.isVisible())
for _ in range(10):
    app.processEvents()
check("事件循环跑过首帧 Paint 后恢复 1.0（画完才显形）",
      p.opacity_calls == [0.0, 1.0] and p.windowOpacity() == 1.0,
      f"calls={p.opacity_calls} opacity={p.windowOpacity()}")

p.hide()
for _ in range(5):
    app.processEvents()
p.show()
for _ in range(5):
    app.processEvents()
check("收进托盘再 show（第二次）不再透明化：透明度只动过首次这一次",
      p.opacity_calls == [0.0, 1.0], str(p.opacity_calls))

arm_first_show(p)
for _ in range(5):
    app.processEvents()
check("重复调用 arm_first_show 幂等（已显形窗口不会重新变透明）",
      p.opacity_calls == [0.0, 1.0] and p.windowOpacity() == 1.0,
      str(p.opacity_calls))

p.close()

print(f"\n== 结果：PASS {PASS} / FAIL {FAIL} ==")
sys.exit(0 if FAIL == 0 else 1)
