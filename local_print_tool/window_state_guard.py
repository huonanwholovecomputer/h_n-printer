# -*- coding: utf-8 -*-
"""弹窗窗口状态守卫：默认不允许被强制最小化 / 最大化，大尺寸功能窗按需放行最大化。

现场（2026-12-02）：
  操作员把「自检」提示框（QMessageBox，父窗口是主界面）强制最小化后，它缩成屏幕底部
  一个约 250×40 的小悬浮标题条 —— 只剩「自检」和 ✕，没有任务栏按钮，也没有任何还原
  入口，看起来就是「弹窗坏了」。同一套操作（Win+↑ / ShowWindow(SW_MAXIMIZE) / 窗口
  右键菜单）把提示框或「手动双面翻纸窗」强制最大化后，窗口铺满整屏：标题留在左上角、
  按钮被推到右下角，中间整片空白，同样没法用。

为什么不在每个弹窗里改布局：
  本地工具有 40 多个 QDialog（设置、攒批列表、翻纸窗、补打窗、字体窗、各种提示框……），
  它们的设计尺寸都是「内容需要多大就多大」；最大化本身对这些窗口没有意义，逐窗加
  stretch / 最大宽度只会把同一件事抄 40 遍，而且新加的弹窗还会漏。Windows 对普通
  对话框本来就不提供最小化/最大化按钮（实测 QDialog 风格位只有 WS_THICKFRAME +
  WS_SYSMENU，没有 WS_MINIMIZEBOX / WS_MAXIMIZEBOX），现在这些状态都是被热键或
  外部 ShowWindow 强行塞进来的 —— 在应用层统一挡住即可。

做法：
   在 QApplication 上装一个事件过滤器，只处理 **QDialog** 的 WindowStateChange / Show：
   一旦发现 WindowMinimized（以及未被放行的 WindowMaximized），就在下一个事件循环
   tick（QTimer 0ms）里 showNormal() 还原到进入该状态前的普通几何（Qt 会保留
   normalGeometry），必要时再激活窗口。QMainWindow（主窗口）与原生文件对话框不在此列，
   主窗口的最小化/最大化行为完全不变 —— other/tests/verify_tab_jump_brings_front.py:177
   还在测 `win.showMinimized()`，守卫绝不能把它一起拦掉。

   2027-01-01 用户口径：**大尺寸功能窗需要支持最大化**（设置、攒批列表、云端任务、
   字体库、日志管理、下单工作台、离线单、半成品补救、外部打印账本、暂停接单时段等），
   不能像以前那样一律强制收回窗口大小；而双面打印指示器（手动双面翻纸窗）、大订单/空白页
   拆单与大作业分块指示窗、页数选择、字体详情、更新提示等**小弹窗仍然不允许放大**。
   逐窗在构造期调 ``allow_maximize(self)``：给窗口加上原生最大化按钮（
   WindowMaximizeButtonHint）并打上放行标记；守卫只对这些窗口放行 WindowMaximized。
   最小化仍然对所有 QDialog 禁止（弹窗缩成小标题条没有还原入口）。

已知边界：
  - Windows 的「贴边分屏」（Aero Snap 左右半屏）不是窗口状态位，只是普通 resize，
    不在此守卫范围内；弹窗被拖成半屏时布局仍会拉伸，但不会出现「小悬浮条 / 整屏空白」。
  - 原生 QFileDialog（Windows 文件选择框）由系统绘制，状态位不一定回到 QDialog 对象；
    它是系统标准对话框，即使最小化也能从任务栏找回，不需要本守卫。
  - 强制最小化的一瞬间仍可能看到一帧标题条动画，随后立即还原；这是「拦截而不是阻止」
    的固有代价，换来的是不改 40 多个弹窗的布局、也不依赖热键的具体触发方式。
"""

from __future__ import annotations

import logging

from PySide6.QtCore import QEvent, QObject, QTimer, Qt
from PySide6.QtWidgets import QApplication, QDialog

logger = logging.getLogger(__name__)

# 装在 QApplication 上的守卫对象（用 Python 动态属性挂，避免 QVariant 包装 QObject）
_GUARD_ATTR = "_hn_dialog_window_state_guard"
_ALLOW_MAXIMIZE_PROP = "_hn_allow_maximize"
_FIXED_SIZE_PROP = "_hn_fixed_size_dialog"

_BAD_STATES = Qt.WindowMinimized.value | Qt.WindowMaximized.value
_MAXIMIZED = Qt.WindowMaximized.value


def allow_maximize(window) -> None:
    """标记该对话框属于大尺寸功能窗：允许最大化，并加上原生最大化按钮。"""
    try:
        window.setProperty(_ALLOW_MAXIMIZE_PROP, True)
        window.setWindowFlag(Qt.WindowMaximizeButtonHint, True)
    except Exception:
        pass


def allows_maximize(window) -> bool:
    """该对话框是否被显式放行最大化（只有调过 allow_maximize 的窗口才为真）。"""
    try:
        return bool(window.property(_ALLOW_MAXIMIZE_PROP))
    except Exception:
        return False


def lock_resize(window) -> None:
    """小弹窗禁止操作员拖边/贴边/纵向最大化放大：去掉原生可缩放边框。

    Qt 的 MSWindowsFixedSizeDialogHint 会让 Windows 去掉 WS_THICKFRAME（没有可拖拽的
    缩放边框），但程序自身仍可 resize/adjustSize —— 动态内容的翻纸窗/拆单窗按内容
    变化重设尺寸不受影响；WindowStateChange 守卫继续兜住热键强制最大化。
    """
    try:
        window.setProperty(_FIXED_SIZE_PROP, True)
        window.setWindowFlag(Qt.MSWindowsFixedSizeDialogHint, True)
    except Exception:
        pass


def _blocked_mask(dlg: QDialog) -> int:
    mask = _BAD_STATES
    if allows_maximize(dlg):
        mask &= ~_MAXIMIZED
    return mask


class _DialogWindowStateGuard(QObject):
    """应用级事件过滤器：把被强行最小化/最大化的 QDialog 拉回普通窗口。"""

    def __init__(self, app: QApplication):
        super().__init__(app)
        self._app = app
        self._pending: set[int] = set()

    def eventFilter(self, obj, event):  # noqa: N802（Qt 命名）
        try:
            if isinstance(obj, QDialog) and event.type() in (
                QEvent.WindowStateChange,
                QEvent.Show,
            ):
                self._schedule_restore(obj)
        except Exception as e:  # 纯显示兜底：守卫自己绝不能把弹窗流程弄崩
            logger.debug("弹窗窗口状态守卫异常（忽略）: %s", e)
        return False

    # ── 内部 ──────────────────────────────────────────────────────────────

    def _schedule_restore(self, dlg: QDialog) -> None:
        if QApplication.closingDown():
            return
        try:
            if not dlg.isVisible():
                return
            state = dlg.windowState().value
        except RuntimeError:  # 窗口在事件派发途中被销毁
            return
        if not (state & _blocked_mask(dlg)):
            return

        key = id(dlg)
        if key in self._pending:
            return

        self._pending.add(key)
        # 必须等当前这次原生状态变更走完再还原：在 WindowStateChange 处理函数里同步
        # 调 showNormal()，Windows 可能接着把「最小化」补完，窗口仍停在小标题条上。
        QTimer.singleShot(0, lambda d=dlg, k=key: self._restore(d, k))

    def _restore(self, dlg: QDialog, key: int) -> None:
        self._pending.discard(key)
        if QApplication.closingDown():
            return
        try:
            if not dlg.isVisible():
                return
            state = dlg.windowState().value
            mask = _blocked_mask(dlg)
            if not (state & mask):
                return          # 已经自己恢复了（或用户又点回来了），不抢

            was_active = dlg.isActiveWindow()
            dlg.showNormal()    # 回到进入最小化/最大化之前的 normalGeometry
            if dlg.windowState().value & mask:
                # 极少数平台 showNormal() 不落地：直接清状态位再试一次
                dlg.setWindowState(Qt.WindowNoState)

            if was_active:
                dlg.raise_()
                dlg.activateWindow()
            logger.debug("弹窗被强制最小化/最大化，已还原：%s", type(dlg).__name__)
        except RuntimeError:    # 窗口已销毁
            pass
        except Exception as e:
            logger.debug("还原弹窗窗口状态失败（忽略）: %s", e)


def install(app: QApplication | None = None) -> _DialogWindowStateGuard | None:
    """安装守卫（幂等）。返回守卫对象；没有 QApplication 时返回 None。"""
    app = app or QApplication.instance()
    if app is None:
        return None

    guard = getattr(app, _GUARD_ATTR, None)
    if isinstance(guard, _DialogWindowStateGuard):
        return guard

    guard = _DialogWindowStateGuard(app)
    app.installEventFilter(guard)
    setattr(app, _GUARD_ATTR, guard)
    logger.debug("已安装弹窗窗口状态守卫（QDialog 禁止被最小化/最大化）")
    return guard


def uninstall(app: QApplication | None = None) -> None:
    """卸载守卫（主要给验收脚本做反向对照，生产入口不需要调用）。"""
    app = app or QApplication.instance()
    if app is None:
        return
    guard = getattr(app, _GUARD_ATTR, None)
    if not isinstance(guard, _DialogWindowStateGuard):
        return
    app.removeEventFilter(guard)
    try:
        delattr(app, _GUARD_ATTR)
    except AttributeError:
        pass
    guard.deleteLater()
