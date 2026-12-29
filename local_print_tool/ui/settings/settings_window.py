# -*- coding: utf-8 -*-
"""SettingsWindow：选项 → 设置… 统一设置窗口。

2026-12-22 单文件巨石拆分：自 gui.py 纯搬运。对外类名 / 行为不变。
依赖解析：gui.py 自定义的模块级名字 / 本地模块导入 / 测试会 monkeypatch 的名字通过 ``_GUI.<name>``
在调用时动态读取，保证测试 monkeypatch 与运行时重赋值语义等价；标准库与 PySide6 常规控件按需直接 import。
"""
from __future__ import annotations

from PySide6.QtCore import Qt, QSize
from PySide6.QtWidgets import QWidget, QFrame, QVBoxLayout, QHBoxLayout, QLabel, QPushButton, QDialog, QScrollArea, QListWidget, QStackedWidget


import sys as _sys
_GUI = _sys.modules.get("gui")
if _GUI is None or not hasattr(_GUI, "APP_VERSION"):
    _GUI = _sys.modules.get("__main__")
if _GUI is None or not hasattr(_GUI, "APP_VERSION"):
    class _GuiProxy:
        """gui 模块尚未注册进 sys.modules（例如测试只 exec gui.py 的 import 段）时延迟解析。"""
        def __getattr__(self, name):
            mod = _sys.modules.get("gui") or _sys.modules.get("__main__")
            return getattr(mod, name)
    _GUI = _GuiProxy()

class SettingsWindow(QDialog):
    """选项 → 设置…：参考 Windows 设置布局的统一设置窗口（左侧分类 / 右侧表单）。"""

    def __init__(self, win):
        # 父窗口的选择和原来「云端连接设置」同一个道理：主窗口在托盘里/最小化时
        # 做成独立窗口，否则模态框会挂在看不见的父窗上，抢不到前台就等于程序假死。
        standalone = (not win.isVisible()) or win.isMinimized()
        super().__init__(None if standalone else win)
        if standalone:
            self.setWindowIcon(win.windowIcon())
        self._win = win
        self._pages: dict[str, _GUI.SettingsPage] = {}
        self._frames: dict[str, QScrollArea] = {}   # key → 外面那层滚动区（QStackedWidget 的直接页面）
        self._nav_keys = [key for key, _cls in _GUI._SETTINGS_PAGES]
        self.setWindowTitle("设置")
        self.setModal(True)
        self.resize(1020, 780)
        self.setMinimumSize(880, 560)
        self.setStyleSheet("""
            QWidget#settingsSidebar {
                background: rgba(127, 127, 127, 0.06);
                border-right: 1px solid rgba(127, 127, 127, 0.16);
            }
            QListWidget#settingsNav { background: transparent; border: none; outline: none; }
            QListWidget#settingsNav::item { padding: 8px 12px; border-radius: 6px; margin: 1px 0; }
            QListWidget#settingsNav::item:selected {
                background: rgba(59, 130, 246, 0.14);
                color: #3b82f6;
                font-weight: 600;
            }
            QListWidget#settingsNav::item:hover { background: rgba(127, 127, 127, 0.10); }
            QLabel#settingsBrand { font-size: 18px; font-weight: 700; padding: 0 8px 8px 8px; }
            QLabel#settingsTitle { font-size: 17px; font-weight: 600; }
            QLabel#settingsHint { color: #8b909e; font-size: 12px; }
        """)

        root = QHBoxLayout(self)
        root.setContentsMargins(0, 0, 0, 0)
        root.setSpacing(0)

        side = QWidget()
        side.setObjectName("settingsSidebar")
        side.setFixedWidth(224)
        side_box = QVBoxLayout(side)
        side_box.setContentsMargins(12, 16, 12, 16)
        side_box.setSpacing(8)
        brand = QLabel("设置")
        brand.setObjectName("settingsBrand")
        side_box.addWidget(brand)
        self._nav = QListWidget()
        self._nav.setObjectName("settingsNav")
        self._nav.setFrameShape(QFrame.NoFrame)
        self._nav.setHorizontalScrollBarPolicy(Qt.ScrollBarAlwaysOff)
        _GUI._enable_smooth_scroll(self._nav)
        for key, cls in _GUI._SETTINGS_PAGES:
            self._nav.addItem(cls.title)
        for row in range(self._nav.count()):
            self._nav.item(row).setSizeHint(QSize(0, 36))
        self._nav.currentRowChanged.connect(self._on_nav_changed)
        side_box.addWidget(self._nav, 1)
        root.addWidget(side)

        body = QWidget()
        body_box = QVBoxLayout(body)
        body_box.setContentsMargins(24, 20, 24, 16)
        body_box.setSpacing(16)
        self._title = QLabel("")
        self._title.setObjectName("settingsTitle")
        body_box.addWidget(self._title)
        self._stack = QStackedWidget()
        body_box.addWidget(self._stack, 1)

        foot = QHBoxLayout()
        foot.setSpacing(8)
        self._btn_reset = QPushButton("恢复本页默认")
        self._btn_reset.clicked.connect(self._on_reset_page)
        self._hint = QLabel("")
        self._hint.setObjectName("settingsHint")
        self._btn_save = QPushButton("保存本页")
        self._btn_save.setObjectName("settingsSave")
        self._btn_save.clicked.connect(self._on_save_page)
        self._btn_close = QPushButton("关闭")
        self._btn_close.clicked.connect(self._on_close)
        foot.addWidget(self._btn_reset)
        foot.addWidget(self._hint)
        foot.addStretch(1)
        foot.addWidget(self._btn_save)
        foot.addWidget(self._btn_close)
        body_box.addLayout(foot)

        root.addWidget(body, 1)
        self._nav.setCurrentRow(0)

    # ── 页面 ──
    def _wrap_page(self, page: QWidget) -> QScrollArea:
        scroll = QScrollArea()
        scroll.setWidgetResizable(True)
        scroll.setFrameShape(QFrame.NoFrame)
        scroll.setHorizontalScrollBarPolicy(Qt.ScrollBarAlwaysOff)
        _GUI._enable_smooth_scroll(scroll)
        scroll.setWidget(page)
        return scroll

    def _ensure_page(self, key: str) -> _GUI.SettingsPage | None:
        page = self._pages.get(key)
        if page is not None:
            return page
        cls = dict(_GUI._SETTINGS_PAGES).get(key)
        if cls is None:
            return None
        try:
            page = cls(self._win)
        except Exception as e:
            _GUI.logger.exception(f"创建设置页「{key}」失败")
            _GUI.QMessageBox.warning(self, "设置", f"打开这一页失败：{type(e).__name__}: {e}")
            return None
        self._pages[key] = page
        frame = self._wrap_page(page)
        self._frames[key] = frame
        self._stack.addWidget(frame)
        return page

    def open_page(self, key: str) -> None:
        """切到某一页（菜单/旧入口集中打开设置窗口时用）。"""
        try:
            row = self._nav_keys.index(key)
        except ValueError:
            row = 0
        if row == self._nav.currentRow():
            self._on_nav_changed(row)      # 同一行不会再发 currentRowChanged，手动刷一次
        else:
            self._nav.setCurrentRow(row)

    def _current_page(self) -> _GUI.SettingsPage | None:
        widget = self._stack.currentWidget()
        if widget is None:
            return None
        inner = widget.widget() if isinstance(widget, QScrollArea) else widget
        return inner if isinstance(inner, _GUI.SettingsPage) else None

    def _on_nav_changed(self, row: int) -> None:
        try:
            if row < 0 or row >= len(self._nav_keys):
                return
            key = self._nav_keys[row]
            page = self._ensure_page(key)
            if page is None:
                return
            frame = self._frames.get(key)
            if frame is not None:
                self._stack.setCurrentWidget(frame)
            self._title.setText(page.title)
            self._refresh_footer()
        except Exception:
            _GUI.logger.exception("切换设置页失败")

    def _refresh_footer(self) -> None:
        page = self._current_page()
        if page is None:
            self._btn_reset.setEnabled(False)
            self._btn_save.setEnabled(False)
            self._hint.setText("")
            return
        self._btn_reset.setEnabled(page.can_reset())
        self._btn_save.setEnabled(page.can_save())
        self._hint.setText("本页有未保存的改动" if page.is_dirty() else "")

    def _refresh_nav_texts(self) -> None:
        titles = {key: cls.title for key, cls in _GUI._SETTINGS_PAGES}
        for row, key in enumerate(self._nav_keys):
            page = self._pages.get(key)
            dirty = bool(page is not None and page.is_dirty())
            self._nav.item(row).setText(titles.get(key, key) + ("  ●" if dirty else ""))
        self._refresh_footer()

    # ── 按钮 ──
    def _on_reset_page(self) -> None:
        page = self._current_page()
        if page is None or not page.can_reset():
            return
        try:
            page.reset()
        except Exception as e:
            _GUI.logger.exception("恢复设置默认值失败")
            _GUI.QMessageBox.warning(self, "设置", f"恢复默认失败：{type(e).__name__}: {e}")
            return
        self._refresh_nav_texts()

    def _on_save_page(self) -> None:
        page = self._current_page()
        if page is None or not page.can_save():
            return
        try:
            ok = page.save()
        except Exception as e:
            _GUI.logger.exception("保存设置页失败")
            _GUI.QMessageBox.warning(self, "设置", f"保存失败：{type(e).__name__}: {e}")
            return
        if ok:
            page.mark_saved()
        self._refresh_nav_texts()

    def _save_all(self) -> bool:
        # 顺序即依赖顺序：**云端固定放最后** —— 它的开关一变就要断开重连、甚至弹重启确认，
        # 排在中间会把后面的页晾在那儿（用户点了「保存并关闭」，结果只存了一半）。
        keys = [k for k, _c in _GUI._SETTINGS_PAGES if k != "cloud"] + ["cloud"]
        for key in keys:
            page = self._pages.get(key)
            if page is None or not page.is_dirty() or not page.can_save():
                continue
            try:
                ok = page.save()
            except Exception as e:
                _GUI.logger.exception(f"保存设置页「{key}」失败")
                _GUI.QMessageBox.warning(self, "设置", f"保存失败：{type(e).__name__}: {e}")
                return False
            if not ok:
                return False
            page.mark_saved()
        self._refresh_nav_texts()
        return True

    def _confirm_close(self) -> bool:
        dirty = [p for p in self._pages.values() if p.is_dirty() and p.can_save()]
        if not dirty:
            return True
        names = "、".join(p.title for p in dirty)
        box = _GUI.QMessageBox(self)
        box.setIcon(_GUI.QMessageBox.Question)
        box.setWindowTitle("设置")
        box.setText(f"还有 {len(dirty)} 页设置没保存：{names}")
        box.setInformativeText("要保存这些改动再关闭吗？")
        btn_save = box.addButton("保存并关闭", _GUI.QMessageBox.AcceptRole)
        box.addButton("不保存", _GUI.QMessageBox.DestructiveRole)
        btn_back = box.addButton("取消", _GUI.QMessageBox.RejectRole)
        box.setDefaultButton(btn_save)
        box.exec()
        hit = box.clickedButton()
        if hit is btn_back or hit is None:
            return False
        if hit is btn_save:
            return self._save_all()
        return True

    # ── 生命周期 ──
    def _on_close(self) -> None:
        if self._confirm_close():
            super().accept()

    def reject(self) -> None:            # Esc / 右上角关闭 都要走脏检查
        if self._confirm_close():
            super().reject()

    def closeEvent(self, event) -> None:
        # QDialog 的默认 closeEvent 会 reject()；这里自己接管，但**必须把 exec 循环收掉**：
        # 只 accept 事件不结束模态循环，窗口虽然藏起来了，exec() 还在跑 —— 托盘菜单点不动、
        # 主窗口也点不动，现场看起来就是"整个程序卡死"。
        if self._confirm_close():
            event.accept()
            super().accept()
        else:
            event.ignore()


_EXPORT_NAMES = (
    "SettingsWindow",
)
