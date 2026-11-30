# -*- coding: utf-8 -*-
"""主题化小控件（从 gui.py 抽出，避免 gui ↔ 子窗口循环 import）。

目前只有 ThemedCheckBox：新增复选框一律用它（硬规矩 8），所以它必须能被独立
窗口模块 import，而不是只能从 gui.py 拿。
"""
from __future__ import annotations

from PySide6.QtCore import Qt
from PySide6.QtGui import QColor, QFont, QPainter
from PySide6.QtWidgets import QCheckBox, QStyle, QStyleOptionButton, QWidget

from theme_manager import ThemeManager, MODE_DARK


class ThemedCheckBox(QCheckBox):
    """主题适配复选框：方框由 QSS 绘制，勾选态的对勾由 paintEvent 直接用字符绘制。

    免图片资源：勾选后叠加绘制 "✓"（U+2713）字符，颜色随主题（深色主题深色勾 / 浅色主题白色勾），
    字体渲染与界面文字一致，任意 DPI 都清晰。
    """

    def __init__(self, text: str = "", parent: QWidget | None = None,
                 theme_manager: ThemeManager | None = None):
        super().__init__(text, parent)
        self._theme_manager = theme_manager

    def paintEvent(self, event):
        super().paintEvent(event)
        if not self.isChecked():
            return
        opt = QStyleOptionButton()
        self.initStyleOption(opt)
        rect = self.style().subElementRect(QStyle.SE_CheckBoxIndicator, opt, self)
        if rect.isEmpty():
            return
        dark = self._theme_manager is not None and self._theme_manager.effective_theme == MODE_DARK
        if not self.isEnabled():
            color = QColor("#6e6e6e") if dark else QColor("#9ca0b0")
        else:
            color = QColor("#ffffff")
        painter = QPainter(self)
        try:
            painter.setRenderHint(QPainter.Antialiasing, True)
            f = QFont(self.font())
            f.setPixelSize(max(8, int(rect.height() * 0.72)))
            f.setBold(True)
            painter.setFont(f)
            painter.setPen(color)
            painter.drawText(rect, Qt.AlignCenter, "✓")
        finally:
            painter.end()
