# -*- coding: utf-8 -*-
"""启动首帧显形守卫：先全透明显示，首帧真正画完再显形（2027-01-01 白屏一闪修复）。

现象：主窗口首次 show() 时，Windows 会先映射出原生窗口，而 Qt 还要把 443 个控件
做首次样式 polish / 布局 / 整窗首帧绘制，实测这段要 0.2~0.5 秒。这段时间客户区
是还没画过的纯白 —— 系统是深色主题时界面本来是全深色，启动先闪一整块白屏非常刺眼
（录屏复现：窗口出现后连续 2~3 帧整窗白色，之后才变成深色界面）。

对策：第一次 show 时把窗口不透明度设成 0（窗口照常可见、可激活，只是透明），装一个
一次性事件过滤器盯住顶层窗口的第一个 QEvent.Paint；Paint 处理完（首帧已画进
backing store 并提交）后用 QTimer.singleShot(0, ...) 把不透明度恢复 1。之后
hide()/show()（收进托盘再恢复）不再动透明度（第二次 show 只要约 20ms，不会闪）。
实测透明阶段窗口已经被激活（active=True），所以显形时不抢焦点、不调用
raise_/activateWindow。

本次实测（本机深色主题）：
  · 修复前：亮帧 1~3 帧（整窗 #ffffff，均值 225~240）
  · 修复后：0 亮帧，窗口出现时已经是画好的深色界面
"""

from __future__ import annotations

import logging

from PySide6.QtCore import QEvent, QObject, QTimer

logger = logging.getLogger(__name__)

# 挂上守卫的标记（值为过滤器对象本身；只要它还在，本窗口就不再次透明化）
_ARMED_ATTR = "_hn_first_show_reveal_filter"

# 兜底：极端情况下首帧 Paint 一直不来（平台/驱动异常），也不能让窗口永远透明看不见
_FALLBACK_REVEAL_MS = 4000


class _FirstShowReveal(QObject):
    """首次 show 期间装在顶层窗口上的事件过滤器：首帧 Paint 之后把窗口显形。"""

    def __init__(self, window):
        super().__init__(window)
        self._window = window
        self._paint_seen = False
        self._done = False

    def eventFilter(self, obj, event):  # noqa: N802（Qt 命名）
        if (obj is self._window and not self._paint_seen
                and event.type() == QEvent.Paint):
            self._paint_seen = True
            # 必须是 0ms 定时器而不是直接 setWindowOpacity：要等本轮 Paint 事件
            # 分发结束（子控件同一轮画完、backing store 提交）之后再显形。
            QTimer.singleShot(0, self._reveal)
        return False

    def _reveal(self):
        if self._done:
            return
        self._done = True
        win = self._window
        try:
            win.setWindowOpacity(1.0)
        except RuntimeError:        # 窗口已销毁
            return
        except Exception as e:
            logger.debug("恢复主窗口不透明度失败（忽略）: %s", e)
        try:
            win.removeEventFilter(self)
        except RuntimeError:
            pass
        except Exception:
            pass
        self.deleteLater()


def arm_first_show(window) -> None:
    """窗口第一次显示时调用：透明显示，首帧画完后显形。

    只生效一次：后续 hide()/show() 不再动透明度。窗口为空 / 设置失败时安静退化
    （保持不透明，行为与改动前一致），绝不把窗口留在透明状态。
    """
    if window is None or getattr(window, _ARMED_ATTR, None) is not None:
        return
    try:
        window.setWindowOpacity(0.0)
    except Exception as e:
        try:
            window.setWindowOpacity(1.0)
        except Exception:
            pass
        logger.debug("首帧显形守卫未启用（忽略）: %s", e)
        return

    filt = _FirstShowReveal(window)
    try:
        setattr(window, _ARMED_ATTR, filt)
        window.installEventFilter(filt)
    except Exception as e:
        # 过滤器没装上就别把窗口留在透明态：立刻恢复不透明并允许以后重试
        try:
            setattr(window, _ARMED_ATTR, None)
        except Exception:
            pass
        try:
            window.setWindowOpacity(1.0)
        except Exception:
            pass
        logger.debug("首帧显形过滤器安装失败（已恢复不透明）: %s", e)
        return
    QTimer.singleShot(_FALLBACK_REVEAL_MS, filt._reveal)
