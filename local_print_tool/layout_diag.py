# -*- coding: utf-8 -*-
"""布局取证 · 开机自启（--start-minimized）+ 托盘恢复后的「渲染错乱」现场留证

背景（2026-12-01 用户现场）：开机自启 + 后台静默（只留托盘、主窗从未 show 过）之后
第一次从托盘恢复，窗口出现大面积黑块 / 控件错位；同一台机器手动启动（main.py 不带
--start-minimized）渲染正常。怀疑与「窗口在隐藏态完成构造与布局 → 首次 show 时 DPI /
尺寸状态没有重算」有关。

本模块**只读**：把窗口、屏幕、DPI、主题、关键子控件的几何写进日志，绝不改任何状态、
绝不阻塞、绝不弹窗。默认只在启动参数含 --start-minimized 时启用；日常排查可设
环境变量 HN_LAYOUT_DIAG=1 强制打开。

用法：
    from layout_diag import snapshot
    snapshot(window, "恢复前")

日志形如：
    布局快照[恢复前] {"tag": "恢复前", "qt": "6.11.1", ...}
"""

from __future__ import annotations

import json
import logging
import os
import sys

logger = logging.getLogger("layout_diag")

# None = 尚未判定；True/False = 已判定（进程内只算一次）
_ENABLED: bool | None = None


def enabled() -> bool:
    """本次启动是否需要留证。

    --start-minimized 是自启路径的专属参数；HN_LAYOUT_DIAG=1 供手动复现用。
    """
    global _ENABLED
    if _ENABLED is None:
        try:
            _ENABLED = ("--start-minimized" in sys.argv[1:]
                        or os.environ.get("HN_LAYOUT_DIAG", "").strip() == "1")
        except Exception:
            _ENABLED = False
    return bool(_ENABLED)


def _rect(r) -> list[int] | None:
    try:
        return [int(r.x()), int(r.y()), int(r.width()), int(r.height())]
    except Exception:
        return None


def _point(p) -> list[int] | None:
    try:
        return [int(p.x()), int(p.y())]
    except Exception:
        pass
    try:  # QSize / QPointF 之类没有 x()/y() 的
        return [int(p.width()), int(p.height())]
    except Exception:
        return None


def _dpi(x, y) -> list[float] | None:
    try:
        return [round(float(x), 1), round(float(y), 1)]
    except Exception:
        return None


def _screen_snapshot(screen) -> dict:
    if screen is None:
        return {}
    data: dict = {}
    try:
        data["name"] = screen.name()
        data["geometry"] = _rect(screen.geometry())
        data["available"] = _rect(screen.availableGeometry())
        data["dpr"] = round(float(screen.devicePixelRatio()), 3)
        data["logical_dpi"] = _dpi(screen.logicalDotsPerInchX(),
                                   screen.logicalDotsPerInchY())
        data["physical_dpi"] = _dpi(screen.physicalDotsPerInchX(),
                                    screen.physicalDotsPerInchY())
        data["physical_size"] = [int(screen.physicalSize().width()),
                                 int(screen.physicalSize().height())]
        data["refresh_hz"] = round(float(screen.refreshRate()), 2)
    except Exception as e:  # 诊断自己绝不能抛
        data["error"] = str(e)
    return data


def _child_snapshot(win) -> dict:
    """关键子控件的几何 —— 判断是「整体布局错」还是「某一块没排上」。"""
    out: dict = {}
    for name in ("_table", "_blank_rate_label", "_btn_start", "_btn_clear", "_tabs"):
        w = getattr(win, name, None)
        if w is None:
            continue
        try:
            entry = {
                "class": type(w).__name__,
                "visible": bool(w.isVisible()),
                "geometry": _rect(w.geometry()),
                "size_hint": _point(w.sizeHint()),
                "min_size": _point(w.minimumSize()),
                "font_px": int(w.font().pixelSize()) if w.font().pixelSize() > 0 else None,
                "font_pt": round(float(w.font().pointSizeF()), 2),
            }
            if hasattr(w, "count"):          # QTableWidget / QTabWidget 的"条数"
                try:
                    entry["count"] = int(w.count())
                except Exception:
                    pass
            out[name] = entry
        except Exception as e:
            out[name] = {"error": str(e)}
    return out


def snapshot(win, tag: str) -> dict | None:
    """记录一次布局快照（禁用时直接返回 None）。任何异常都只记 warning，不影响主流程。"""
    if not enabled():
        return None
    data: dict = {"tag": tag}
    try:
        from PySide6.QtCore import qVersion
        from PySide6.QtWidgets import QApplication

        app = QApplication.instance()
        if app is not None:
            data["qt"] = qVersion()
            data["platform"] = app.platformName()
            try:
                data["style"] = app.style().objectName()
            except Exception:
                data["style"] = ""
            try:
                f = app.font()
                data["app_font"] = [f.family(), round(float(f.pointSizeF()), 2)]
            except Exception:
                pass
            try:
                data["qss_chars"] = len(app.styleSheet() or "")
            except Exception:
                pass
            try:
                data["screens"] = [_screen_snapshot(s) for s in app.screens()]
            except Exception:
                pass

        data["env"] = {k: os.environ[k] for k in (
            "QT_SCALE_FACTOR", "QT_SCREEN_SCALE_FACTORS", "QT_AUTO_SCREEN_SCALE_FACTOR",
            "QT_ENABLE_HIGHDPI_SCALING", "QT_QPA_PLATFORM") if k in os.environ}

        if win is not None:
            w: dict = {}
            try:
                w["class"] = type(win).__name__
                w["visible"] = bool(win.isVisible())
                w["is_minimized"] = bool(win.isMinimized())
                w["is_maximized"] = bool(win.isMaximized())
                w["window_state"] = int(win.windowState().value)
                w["geometry"] = _rect(win.geometry())
                w["frame_geometry"] = _rect(win.frameGeometry())
                w["size_hint"] = _point(win.sizeHint())
                w["minimum_size"] = _point(win.minimumSize())
                w["layout"] = type(win.layout()).__name__ if win.layout() is not None else None
                try:
                    w["dpr"] = round(float(win.devicePixelRatioF()), 3)
                except Exception:
                    w["dpr"] = None
                try:
                    w["screen_name"] = win.screen().name() if win.screen() is not None else ""
                except Exception:
                    w["screen_name"] = ""
                try:
                    w["font_px"] = int(win.font().pixelSize()) if win.font().pixelSize() > 0 else None
                    w["font_pt"] = round(float(win.font().pointSizeF()), 2)
                except Exception:
                    pass
                data["window"] = w
                data["own_screen"] = _screen_snapshot(win.screen())
            except Exception as e:
                data["window"] = {"error": str(e)}

            try:
                data["children"] = _child_snapshot(win)
            except Exception:
                pass

        logger.info("布局快照[%s] %s", tag, json.dumps(data, ensure_ascii=False, default=str))
        return data
    except Exception as e:  # 诊断永不影响打印
        logger.warning("布局快照[%s] 失败（忽略）: %s", tag, e)
        return None
