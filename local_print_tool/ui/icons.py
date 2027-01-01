# -*- coding: utf-8 -*-
"""ui/icons.py — 极简单色线性矢量图标（零外部依赖，随深浅主题实时着色）。

绘制规格：16×16 逻辑像素（2x HiDPI 渲染）、统一 1.6px 圆角描边、无彩色填充，
用于替代界面按钮/标签中的花哨 OS Emoji，保持桌面端克制、统一的工具感。
"""
from __future__ import annotations

import math
import re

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


_PATH_TOKEN_RE = re.compile(r"[A-Za-z]|-?\d*\.?\d+(?:[eE][-+]?\d+)?")


def _draw_svg_path(p: QPainter, d: str) -> None:
    """把绝对坐标 SVG/WPF 路径数据画成 QPainterPath。

    只支持本项目图标几何用到的 M/L/H/V/C/Q/A/Z（大写绝对命令；与
    ``Themes/Icons.xaml`` 的 Geometry 字符串逐字同源，方便两端保持一致）。
    """
    tokens = _PATH_TOKEN_RE.findall(d)
    path = QPainterPath()
    i = 0
    cmd = ""

    def _num() -> float:
        nonlocal i
        v = float(tokens[i])
        i += 1
        return v

    while i < len(tokens):
        tok = tokens[i]
        if tok.isalpha():
            cmd = tok
            i += 1
            if cmd in ("Z", "z"):
                path.closeSubpath()
                continue
        if cmd == "M":
            path.moveTo(_num(), _num())
            cmd = "L"
        elif cmd == "L":
            path.lineTo(_num(), _num())
        elif cmd == "H":
            cur = path.currentPosition()
            path.lineTo(_num(), cur.y())
        elif cmd == "V":
            cur = path.currentPosition()
            path.lineTo(cur.x(), _num())
        elif cmd == "C":
            c1x, c1y, c2x, c2y, ex, ey = (_num() for _ in range(6))
            path.cubicTo(c1x, c1y, c2x, c2y, ex, ey)
        elif cmd == "Q":
            cx, cy, ex, ey = (_num() for _ in range(4))
            path.quadTo(cx, cy, ex, ey)
        elif cmd == "A":
            rx, ry, rot, large, sweep, ex, ey = (_num() for _ in range(7))
            x1, y1 = path.currentPosition().x(), path.currentPosition().y()
            if rx == 0 or ry == 0:
                path.lineTo(ex, ey)
                continue
            # 端点参数化 → 圆心参数化（rot 恒为 0，本项目全是圆弧/椭圆弧）
            dx, dy = (x1 - ex) / 2.0, (y1 - ey) / 2.0
            lam = (dx * dx) / (rx * rx) + (dy * dy) / (ry * ry)
            if lam > 1.0:
                s = math.sqrt(lam)
                rx *= s
                ry *= s
            den = rx * rx * dy * dy + ry * ry * dx * dx
            num = rx * rx * ry * ry - rx * rx * dy * dy - ry * ry * dx * dx
            coef = math.sqrt(max(0.0, num / den)) if den > 0 else 0.0
            if bool(large) == bool(sweep):
                coef = -coef
            cxp = coef * (rx * dy / ry)
            cyp = coef * (-ry * dx / rx)
            cx = cxp + (x1 + ex) / 2.0
            cy = cyp + (y1 + ey) / 2.0
            ux, uy = (dx - cxp) / rx, (dy - cyp) / ry
            vx, vy = (-dx - cxp) / rx, (-dy - cyp) / ry
            theta = math.atan2(uy, ux)
            delta = math.atan2(ux * vy - uy * vx, ux * vx + uy * vy)
            if not sweep and delta > 0:
                delta -= 2 * math.pi
            elif sweep and delta < 0:
                delta += 2 * math.pi
            rect = QRectF(cx - rx, cy - ry, 2 * rx, 2 * ry)
            # Qt 角度逆时针为正、屏幕 y 向下 ⇒ SVG 的数学角取负
            path.arcTo(rect, -math.degrees(theta), -math.degrees(delta))
        else:
            i += 1
    p.drawPath(path)


def _draw_glyph(p: QPainter, name: str) -> None:
    """在 24×24 虚拟坐标系中绘制单色线性图标。"""
    if name == "refresh":
        # 与 WPF Themes/Icons.xaml 的 IconRefresh 同一套几何：
        # 顺时针 270° 圆环（从 3 点钟经底部绕到 12 点钟）+ 右上方转角箭头。
        #   M 20,12 A 8,8 0 1 1 12,4 C 14.24,4 16.38,4.89 17.99,6.44 L 20,8.44
        #   M 20,4 L 20,8.44 L 15.56,8.44
        # Qt 角度逆时针为正，屏幕坐标 y 向下 ⇒ 顺时针 270° 写作 sweep=-270。
        ring = QRectF(4, 4, 16, 16)
        path = QPainterPath()
        path.arcMoveTo(ring, 0)
        path.arcTo(ring, 0, -270)
        path.cubicTo(QPointF(14.24, 4), QPointF(16.38, 4.89), QPointF(17.99, 6.44))
        path.lineTo(20, 8.44)
        path.moveTo(20, 4)
        path.lineTo(20, 8.44)
        path.lineTo(15.56, 8.44)
        p.drawPath(path)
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
    # ── 设置窗口侧栏 8 个分类（与 Themes/Icons.xaml 同一套几何）──
    elif name == "general":
        _draw_svg_path(p, "M 12,6 A 6,6 0 1 0 12,18 A 6,6 0 1 0 12,6 Z "
                          "M 12,9.4 A 2.6,2.6 0 1 0 12,14.6 A 2.6,2.6 0 1 0 12,9.4 Z "
                          "M 18,12 L 20.3,12 M 16.24,16.24 L 17.87,17.87 "
                          "M 12,18 L 12,20.3 M 7.76,16.24 L 6.13,17.87 "
                          "M 6,12 L 3.7,12 M 7.76,7.76 L 6.13,6.13 "
                          "M 12,6 L 12,3.7 M 16.24,7.76 L 17.87,6.13")
    elif name == "cloud":
        _draw_svg_path(p, "M 16.4,19.2 L 10,19.2 A 6.6,6.6 0 1 1 16.22,10.4 "
                          "L 16.4,10.4 A 4.4,4.4 0 1 1 16.4,19.2 Z")
    elif name == "task":
        _draw_svg_path(p, "M 7,3.8 H 17 Q 19,3.8 19,5.8 V 18.2 Q 19,20.2 17,20.2 "
                          "H 7 Q 5,20.2 5,18.2 V 5.8 Q 5,3.8 7,3.8 Z "
                          "M 8.5,8.5 H 15.5 M 8.5,12 H 15.5 M 8.5,15.5 H 13")
    elif name == "zoom":
        _draw_svg_path(p, "M 10.6,4.3 A 6.3,6.3 0 1 0 10.6,16.9 A 6.3,6.3 0 1 0 10.6,4.3 Z "
                          "M 15.05,15.05 L 20.2,20.2 M 7.9,10.6 H 13.3 M 10.6,7.9 V 13.3")
    elif name == "split":
        _draw_svg_path(p, "M 10,4 H 6.5 Q 4,4 4,6.5 V 17.5 Q 4,20 6.5,20 H 10 "
                          "M 14,4 H 17.5 Q 20,4 20,6.5 V 17.5 Q 20,20 17.5,20 H 14 "
                          "M 12,6 V 8.2 M 12,10.8 V 13.2 M 12,15.8 V 18")
    elif name == "shield":
        _draw_svg_path(p, "M 12,3 L 20,6 L 20,12 C 20,16.5 16.5,20 12,21 "
                          "C 7.5,20 4,16.5 4,12 L 4,6 Z M 8.5,12 L 11,14.5 L 15.5,9.5")
    elif name == "gauge":
        _draw_svg_path(p, "M 4.38,17.8 A 8.8,8.8 0 1 1 19.62,17.8 M 12,13.4 L 16.1,9.3")
    elif name == "printer":
        _draw_svg_path(p, "M 7,8 L 7,4 L 17,4 L 17,8 M 7,17 L 5,17 Q 3,17 3,15 "
                          "L 3,10 Q 3,8 5,8 L 19,8 Q 21,8 21,10 L 21,15 Q 21,17 19,17 "
                          "L 17,17 M 7,14 L 17,14 L 17,20 L 7,20 Z")
