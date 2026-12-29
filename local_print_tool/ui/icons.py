# -*- coding: utf-8 -*-
"""ui/icons.py — 极简单色线性矢量图标（零外部依赖，随深浅主题实时着色）。

绘制规格：16×16 逻辑像素（2x HiDPI 渲染）、统一 1.6px 圆角描边、无彩色填充，
用于替代界面按钮/标签中的花哨 OS Emoji，保持桌面端克制、统一的工具感。
"""
from __future__ import annotations

from PySide6.QtCore import QPointF, QRectF, Qt
from PySide6.QtGui import QColor, QIcon, QPainter, QPainterPath, QPen, QPixmap

_ICON_CACHE: dict[tuple[str, str, int], QIcon] = {}


def icon_color_for_theme(is_dark: bool, role: str = "default") -> str:
    """按主题与语义角色返回克制的单色描边色值。"""
    if role == "on_primary":
        return "#ffffff"
    if role == "accent":
        return "#4fc1ff" if is_dark else "#2563eb"
    if role == "muted":
        return "#9d9d9d" if is_dark else "#71717a"
    if role == "warning":
        return "#cca700" if is_dark else "#b45309"
    if role == "success":
        return "#23d18b" if is_dark else "#15803d"
    return "#cccccc" if is_dark else "#3f3f46"


def make_icon(name: str, color: str, size: int = 15) -> QIcon:
    """生成并缓存指定名称与颜色的 2x HiDPI 单色线性 QIcon。"""
    key = (name, color, size)
    cached = _ICON_CACHE.get(key)
    if cached is not None:
        return cached

    dpr = 2
    px = size * dpr
    pm = QPixmap(px, px)
    pm.setDevicePixelRatio(dpr)
    pm.fill(Qt.transparent)

    p = QPainter(pm)
    try:
        p.setRenderHint(QPainter.Antialiasing, True)
        scale = size / 24.0
        p.scale(scale, scale)
        pen = QPen(QColor(color), 1.9, Qt.SolidLine, Qt.RoundCap, Qt.RoundJoin)
        p.setPen(pen)
        p.setBrush(Qt.NoBrush)
        _draw_glyph(p, name)
    finally:
        p.end()

    ic = QIcon(pm)
    _ICON_CACHE[key] = ic
    return ic


def _draw_glyph(p: QPainter, name: str) -> None:
    """在 24×24 虚拟坐标系中绘制单色线性图标。"""
    if name == "refresh":
        path = QPainterPath()
        path.arcMoveTo(QRectF(4, 4, 16, 16), 35)
        path.arcTo(QRectF(4, 4, 16, 16), 35, 295)
        p.drawPath(path)
        p.drawLine(QPointF(16.5, 4.5), QPointF(19.6, 5.2))
        p.drawLine(QPointF(19.6, 5.2), QPointF(18.8, 8.3))
    elif name == "trash":
        p.drawLine(QPointF(4, 6.5), QPointF(20, 6.5))
        p.drawLine(QPointF(9, 4), QPointF(15, 4))
        path = QPainterPath()
        path.moveTo(6.5, 6.5)
        path.lineTo(7.4, 19.5)
        path.quadTo(7.5, 20.5, 8.5, 20.5)
        path.lineTo(15.5, 20.5)
        path.quadTo(16.5, 20.5, 16.6, 19.5)
        path.lineTo(17.5, 6.5)
        p.drawPath(path)
        p.drawLine(QPointF(10, 10.5), QPointF(10, 16.5))
        p.drawLine(QPointF(14, 10.5), QPointF(14, 16.5))
    elif name == "copy":
        p.drawRoundedRect(QRectF(9, 9, 11, 11), 2.0, 2.0)
        path = QPainterPath()
        path.moveTo(6, 15)
        path.lineTo(5.5, 15)
        path.quadTo(4, 15, 4, 13.5)
        path.lineTo(4, 5.5)
        path.quadTo(4, 4, 5.5, 4)
        path.lineTo(13.5, 4)
        path.quadTo(15, 4, 15, 5.5)
        path.lineTo(15, 6)
        p.drawPath(path)
    elif name == "folder_plus":
        path = QPainterPath()
        path.moveTo(3.5, 7)
        path.quadTo(3.5, 5, 5.5, 5)
        path.lineTo(9.5, 5)
        path.lineTo(11.5, 7.5)
        path.lineTo(18.5, 7.5)
        path.quadTo(20.5, 7.5, 20.5, 9.5)
        path.lineTo(20.5, 17.5)
        path.quadTo(20.5, 19.5, 18.5, 19.5)
        path.lineTo(5.5, 19.5)
        path.quadTo(3.5, 19.5, 3.5, 17.5)
        path.closeSubpath()
        p.drawPath(path)
        p.drawLine(QPointF(12, 11), QPointF(12, 16))
        p.drawLine(QPointF(9.5, 13.5), QPointF(14.5, 13.5))
    elif name == "clear":
        p.drawLine(QPointF(6.5, 6.5), QPointF(17.5, 17.5))
        p.drawLine(QPointF(17.5, 6.5), QPointF(6.5, 17.5))
    elif name == "undo":
        path = QPainterPath()
        path.moveTo(9, 7)
        path.lineTo(5, 11)
        path.lineTo(9, 15)
        p.drawPath(path)
        arc = QPainterPath()
        arc.moveTo(5.5, 11)
        arc.lineTo(14.5, 11)
        arc.cubicTo(18.5, 11, 19.5, 13.5, 19.5, 15.5)
        arc.cubicTo(19.5, 18, 17.5, 19, 14.5, 19)
        arc.lineTo(11, 19)
        p.drawPath(arc)
    elif name == "cloud_upload":
        path = QPainterPath()
        path.moveTo(7, 17.5)
        path.cubicTo(4, 17.5, 3, 14.5, 4.5, 12.5)
        path.cubicTo(5.2, 11.4, 6.4, 11, 7.2, 11)
        path.cubicTo(7.8, 7.5, 11, 5.5, 14.2, 6.5)
        path.cubicTo(16.6, 7.2, 18, 9.2, 18, 11.2)
        path.cubicTo(20, 11.5, 21, 13.3, 20.5, 15.2)
        path.cubicTo(20, 16.8, 18.6, 17.5, 17, 17.5)
        p.drawPath(path)
        p.drawLine(QPointF(12, 19), QPointF(12, 12))
        p.drawLine(QPointF(9.5, 14.5), QPointF(12, 12))
        p.drawLine(QPointF(14.5, 14.5), QPointF(12, 12))
    elif name == "check":
        p.drawLine(QPointF(5.5, 12.5), QPointF(10, 17))
        p.drawLine(QPointF(10, 17), QPointF(18.5, 7.5))
    elif name == "sliders":
        p.drawLine(QPointF(4, 7), QPointF(20, 7))
        p.drawLine(QPointF(4, 17), QPointF(20, 17))
        p.drawEllipse(QPointF(9, 7), 2.2, 2.2)
        p.drawEllipse(QPointF(15, 17), 2.2, 2.2)
