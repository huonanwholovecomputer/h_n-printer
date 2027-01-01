# -*- coding: utf-8 -*-
"""SettingsWindow：选项 → 设置… 统一设置窗口。

2026-12-22 单文件巨石拆分：自 gui.py 纯搬运。对外类名 / 行为不变。
依赖解析：gui.py 自定义的模块级名字 / 本地模块导入 / 测试会 monkeypatch 的名字通过 ``_GUI.<name>``
在调用时动态读取，保证测试 monkeypatch 与运行时重赋值语义等价；标准库与 PySide6 常规控件按需直接 import。
"""
from __future__ import annotations

from PySide6.QtCore import Qt, QSize
from PySide6.QtWidgets import (QWidget, QFrame, QVBoxLayout, QHBoxLayout, QLabel,
                               QPushButton, QDialog, QScrollArea, QListWidget,
                               QStackedWidget, QAbstractButton, QAbstractSpinBox,
                               QComboBox, QLineEdit, QPlainTextEdit, QTextEdit)
from ui.icons import icon_color_for_theme, make_icon
from window_state_guard import allow_maximize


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

    _DEFAULT_HINT = "保存前会备份为 print_config.json.bak，再原子写入；未改动的项不写回。"
    _NAV_ICONS = {
        "startup": "general",
        "cloud": "cloud",
        "default_task": "task",
        "print_scale": "zoom",
        "blank_split": "split",
        "big_job_guard": "shield",
        "print_speed": "gauge",
        "duplex": "printer",
    }
    _NAV_TIPS = {
        "startup": "开机启动/登录后启动与设备信息",
        "cloud": "启用云端、服务器地址、令牌、接单开关、暂停接单时段",
        "default_task": "默认份数、单双面、页码范围、装订方向、Markdown 引擎",
        "print_scale": "纸张大小、缩放模式、缩放百分比",
        "blank_split": "手动双面/自动双面空白率阈值与拆单前询问",
        "big_job_guard": "大作业分块面数/触发阈值/块间停顿/打印机健康闸门",
        "print_speed": "按打印队列记录速度样本与首趟预估",
        "duplex": "按打印队列的人工/探测双面能力（含验证）",
    }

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
        self._applied_note = ""
        self.setWindowTitle("设置")
        self.setModal(True)
        self.resize(1020, 780)
        self.setMinimumSize(880, 560)
        allow_maximize(self)
        dark = self._is_dark()
        hover_border = "rgba(127, 127, 127, 0.26)" if dark else "rgba(127, 127, 127, 0.18)"
        nav_selected_bg = "rgba(79, 193, 255, 0.16)" if dark else "#eff6ff"
        nav_selected_fg = "#4fc1ff" if dark else "#2563eb"
        self.setStyleSheet("""
            QWidget#settingsSidebar {
                background: rgba(127, 127, 127, 0.045);
                border: 1px solid %(hover)s;
                border-radius: 6px;
            }
            QListWidget#settingsNav { background: transparent; border: none; outline: none; }
            QListWidget#settingsNav::item { padding: 7px 10px; border-radius: 6px; margin: 0 0 3px 0; }
            QListWidget#settingsNav::item:selected {
                background: %(sel_bg)s;
                color: %(sel_fg)s;
                font-weight: 600;
            }
            QListWidget#settingsNav::item:hover { background: rgba(127, 127, 127, 0.09); }
            QLabel#settingsBrand { font-size: 18px; font-weight: 600; }
            QLabel#settingsSubtitle { color: #8b909e; font-size: 12px; }
            QLabel#settingsTitle { font-size: 17px; font-weight: 600; }
            QLabel#settingsHint { color: #8b909e; font-size: 12px; }
        """ % {"hover": hover_border, "sel_bg": nav_selected_bg, "sel_fg": nav_selected_fg})

        root = QVBoxLayout(self)
        root.setContentsMargins(12, 12, 12, 12)
        root.setSpacing(0)

        header = QVBoxLayout()
        header.setContentsMargins(0, 0, 0, 10)
        header.setSpacing(4)
        brand = QLabel("设置")
        brand.setObjectName("settingsBrand")
        header.addWidget(brand)
        subtitle = QLabel(
            "左侧 8 大分类；只保存你实际改动且启用的项；未改动的旧值会原样保留在 print_config.json 中。")
        subtitle.setObjectName("settingsSubtitle")
        subtitle.setWordWrap(True)
        header.addWidget(subtitle)
        root.addLayout(header)

        mid = QHBoxLayout()
        mid.setContentsMargins(0, 0, 0, 0)
        mid.setSpacing(0)

        side = QWidget()
        side.setObjectName("settingsSidebar")
        side.setFixedWidth(224)
        side_box = QVBoxLayout(side)
        side_box.setContentsMargins(6, 6, 6, 6)
        side_box.setSpacing(0)
        self._nav = QListWidget()
        self._nav.setObjectName("settingsNav")
        self._nav.setFrameShape(QFrame.NoFrame)
        self._nav.setHorizontalScrollBarPolicy(Qt.ScrollBarAlwaysOff)
        self._nav.setIconSize(QSize(15, 15))
        self._nav.setSpacing(0)
        _GUI._enable_smooth_scroll(self._nav)
        for key, cls in _GUI._SETTINGS_PAGES:
            self._nav.addItem(cls.title)
            item = self._nav.item(self._nav.count() - 1)
            item.setToolTip(self._NAV_TIPS.get(key, ""))
        for row in range(self._nav.count()):
            self._nav.item(row).setSizeHint(QSize(0, 36))
        self._nav.currentRowChanged.connect(self._on_nav_changed)
        side_box.addWidget(self._nav, 1)
        mid.addWidget(side)

        body = QWidget()
        body_box = QVBoxLayout(body)
        body_box.setContentsMargins(10, 0, 0, 0)
        body_box.setSpacing(0)
        self._title = QLabel("")
        self._title.setObjectName("settingsTitle")
        self._title.hide()
        body_box.addWidget(self._title)
        self._stack = QStackedWidget()
        body_box.addWidget(self._stack, 1)
        mid.addWidget(body, 1)
        root.addLayout(mid, 1)

        foot = QHBoxLayout()
        foot.setContentsMargins(0, 10, 0, 0)
        foot.setSpacing(8)
        self._btn_reset = QPushButton("恢复本页默认")
        self._btn_reset.setToolTip(
            "把当前分类页的控件恢复为默认值（不立即写盘，点「确认」或「应用」才生效）；当前页已是默认值时不可用")
        self._btn_reset.setIconSize(QSize(14, 14))
        self._btn_reset.clicked.connect(self._on_reset_page)
        self._hint = QLabel("")
        self._hint.setObjectName("settingsHint")
        self._hint.setWordWrap(True)
        self._hint.setMinimumWidth(0)
        self._btn_confirm = QPushButton("确认")
        self._btn_confirm.setObjectName("settingsSave")
        self._btn_confirm.setDefault(True)
        self._btn_confirm.setToolTip("保存所有页中改动过的设置项并关闭设置")
        self._btn_confirm.clicked.connect(self._on_confirm)
        self._btn_cancel = QPushButton("取消")
        self._btn_cancel.setToolTip("放弃尚未应用的改动并关闭设置")
        self._btn_cancel.clicked.connect(self._on_cancel)
        self._btn_apply = QPushButton("应用")
        self._btn_apply.setToolTip("保存所有页中改动过的设置项并立即生效，不关闭设置")
        self._btn_apply.clicked.connect(self._on_apply)
        foot.addWidget(self._btn_reset)
        foot.addWidget(self._hint, 1)
        foot.addWidget(self._btn_confirm)
        foot.addWidget(self._btn_cancel)
        foot.addWidget(self._btn_apply)
        root.addLayout(foot)

        self._refresh_nav_icons()
        try:
            tm = getattr(win, "_theme_manager", None)
            if tm is not None and hasattr(tm, "theme_changed"):
                tm.theme_changed.connect(lambda *_a: self._refresh_nav_icons())
        except Exception:
            _GUI.logger.debug("设置窗口主题信号接线失败（忽略）", exc_info=True)
        self._nav.setCurrentRow(0)

    def _is_dark(self) -> bool:
        try:
            fn = getattr(self._win, "_is_dark_theme", None)
            if callable(fn):
                return bool(fn())
        except Exception:
            pass
        try:
            tm = getattr(self._win, "_theme_manager", None)
            return getattr(tm, "effective_theme", "") == getattr(_GUI, "MODE_DARK", "dark")
        except Exception:
            return False

    def _refresh_nav_icons(self) -> None:
        """按主题与选中态重着色侧栏图标（选中项用强调色，其余用默认前景色）。"""
        try:
            dark = self._is_dark()
            row_sel = self._nav.currentRow()
            for row, key in enumerate(self._nav_keys):
                item = self._nav.item(row)
                if item is None:
                    continue
                name = self._NAV_ICONS.get(key)
                if not name:
                    continue
                role = "accent" if row == row_sel else "default"
                item.setIcon(make_icon(name, icon_color_for_theme(dark, role), 15))
            self._btn_reset.setIcon(
                make_icon("undo", icon_color_for_theme(dark, "default"), 14))
        except Exception:
            _GUI.logger.debug("刷新设置窗口图标失败（忽略）", exc_info=True)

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
        self._watch_page_changes(page)
        frame = self._wrap_page(page)
        self._frames[key] = frame
        self._stack.addWidget(frame)
        return page

    def _watch_page_changes(self, page: QWidget) -> None:
        """表单任意控件值变化 ⇒ 实时刷新侧栏脏点与底栏按钮（恢复默认可用性等）。"""
        def _hook(sig) -> None:
            try:
                sig.connect(self._on_page_edited)
            except Exception:
                _GUI.logger.debug("设置页信号接线失败（忽略）", exc_info=True)

        if hasattr(page, "edited"):
            _hook(page.edited)
        for w in page.findChildren(QAbstractButton):
            if w.isCheckable():
                _hook(w.toggled)
        for w in page.findChildren(QAbstractSpinBox):
            _hook(w.valueChanged)
        for w in page.findChildren(QComboBox):
            _hook(w.currentIndexChanged)
        for w in page.findChildren(QLineEdit):
            _hook(w.textChanged)
        for w in page.findChildren(QTextEdit):
            _hook(w.textChanged)
        for w in page.findChildren(QPlainTextEdit):
            _hook(w.textChanged)

    def _on_page_edited(self, *_args) -> None:
        try:
            self._applied_note = ""
            self._refresh_nav_texts()
        except Exception:
            _GUI.logger.debug("刷新设置页状态失败（忽略）", exc_info=True)

    def _recreate_page(self, key: str) -> None:
        """丢弃旧页面并按最新配置重建（只用于已保存干净的关联页，防止跨页状态过期）。"""
        old_page = self._pages.get(key)
        old_frame = self._frames.get(key)
        if old_page is None or old_frame is None:
            return
        if old_page.is_dirty():
            return                      # 有未保存编辑：宁可留着旧页面也不能吞掉内容
        cls = dict(_GUI._SETTINGS_PAGES).get(key)
        if cls is None:
            return
        try:
            page = cls(self._win)
        except Exception:
            _GUI.logger.exception(f"重建设置页「{key}」失败（忽略）")
            return
        was_current = self._stack.currentWidget() is old_frame
        idx = self._stack.indexOf(old_frame)
        frame = self._wrap_page(page)
        self._pages[key] = page
        self._frames[key] = frame
        self._watch_page_changes(page)
        if idx >= 0:
            self._stack.insertWidget(idx, frame)
            self._stack.removeWidget(old_frame)
            if was_current:
                self._stack.setCurrentWidget(frame)
                self._title.setText(page.title)
            old_frame.setParent(None)
            old_frame.deleteLater()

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
            self._refresh_nav_icons()
            self._refresh_footer()
        except Exception:
            _GUI.logger.exception("切换设置页失败")

    def _refresh_footer(self) -> None:
        page = self._current_page()
        dirty_items = sum(
            p.dirty_item_count() for p in self._pages.values() if p.can_save())
        can_reset = bool(page is not None and page.can_reset())
        self._btn_reset.setVisible(can_reset)
        self._btn_reset.setEnabled(bool(can_reset and not page.is_default()))
        self._btn_apply.setEnabled(dirty_items > 0)
        if page is None:
            self._hint.setText("")
            return
        if dirty_items > 0:
            self._hint.setText(
                f"已修改 {dirty_items} 项；只保存这些修改项（保存前备份为 print_config.json.bak）。")
        elif self._applied_note:
            self._hint.setText(self._applied_note)
        else:
            self._hint.setText(self._DEFAULT_HINT)

    def _refresh_nav_texts(self) -> None:
        titles = {key: cls.title for key, cls in _GUI._SETTINGS_PAGES}
        for row, key in enumerate(self._nav_keys):
            page = self._pages.get(key)
            dirty = bool(page is not None and page.is_dirty())
            self._nav.item(row).setText(titles.get(key, key) + ("  ●" if dirty else ""))
        self._refresh_footer()

    # ── 按钮 ──
    def _confirm_reset(self, page, key: str = "") -> bool:
        box = _GUI.QMessageBox(self)
        box.setIcon(_GUI.QMessageBox.Question)
        box.setWindowTitle("恢复本页默认")
        if key in ("print_speed", "duplex"):
            queue = (getattr(page, "_queue", "")
                     or getattr(self._win._config, "printer_name", "")
                     or "(系统默认打印机)")
            box.setText(
                f"恢复本页默认会把打印队列「{queue}」在「{page.title}」页填写/标定的内容"
                "替换为模型默认值（自动双面人工结论保留不变）。")
            box.setInformativeText(
                "这些改动尚未写盘，恢复后仍需点「确认」或「应用」才会保存。是否继续？")
            btn_ok = box.addButton("恢复默认", _GUI.QMessageBox.AcceptRole)
            btn_cancel = box.addButton("取消", _GUI.QMessageBox.RejectRole)
            box.setDefaultButton(btn_cancel)
            box.exec()
            return box.clickedButton() is btn_ok
        if page.is_dirty():
            box.setText(f"恢复本页默认会把「{page.title}」里已填写的内容替换为内置默认值。")
            box.setInformativeText(
                "本页尚未应用的填写/修改会被默认值替换；这些改动尚未写盘，"
                "恢复后还需点「确认」或「应用」才会保存。是否继续？")
        else:
            box.setText(f"恢复本页默认会把「{page.title}」里已填写的内容替换为内置默认值。")
            box.setInformativeText(
                "本页当前设置与默认值不同，这些改动尚未写盘，"
                "恢复后还需点「确认」或「应用」才会保存。是否继续？")
        btn_ok = box.addButton("恢复默认", _GUI.QMessageBox.AcceptRole)
        btn_cancel = box.addButton("取消", _GUI.QMessageBox.RejectRole)
        box.setDefaultButton(btn_cancel)
        box.exec()
        return box.clickedButton() is btn_ok

    def _on_reset_page(self) -> None:
        page = self._current_page()
        if page is None or not page.can_reset() or page.is_default():
            return
        # 「默认任务参数」与按队列标定的打印速度/双面能力页面恢复前必须二次确认（与 C# 一致）；
        # 其余页只回默认、不落盘。
        cur_key = next((k for k, p in self._pages.items() if p is page), "")
        if cur_key in ("default_task", "print_speed", "duplex") and not self._confirm_reset(page, cur_key):
            return
        try:
            page.reset()
        except Exception as e:
            _GUI.logger.exception("恢复设置默认值失败")
            _GUI.QMessageBox.warning(self, "设置", f"恢复默认失败：{type(e).__name__}: {e}")
            return
        self._applied_note = ""
        self._refresh_nav_texts()

    def _on_confirm(self) -> None:
        """确认：保存所有未保存的改动，成功后关闭设置窗口；失败则保持打开。"""
        if not self._save_all():
            return
        super().accept()

    def _on_cancel(self) -> None:
        """取消：有未保存修改先走确认弹窗，确认丢弃后再关闭（与 Esc/X 同一口径）。"""
        if not self._confirm_close():
            return
        super().reject()

    def _on_apply(self) -> None:
        """应用：保存所有未保存的改动，窗口保持打开。"""
        self._save_all()

    def _save_all(self) -> bool:
        # 顺序即依赖顺序：**云端固定放最后** —— 它的开关一变就要断开重连、甚至弹重启确认，
        # 排在中间会把后面的页晾在那儿（用户点了「保存并关闭」，结果只存了一半）。
        keys = [k for k, _c in _GUI._SETTINGS_PAGES if k != "cloud"] + ["cloud"]
        applied = 0
        startup_applied = False
        saved_keys: list[str] = []
        for key in keys:
            page = self._pages.get(key)
            if page is None or not page.is_dirty() or not page.can_save():
                continue
            count = page.dirty_item_count()
            try:
                ok = page.save()
            except Exception as e:
                _GUI.logger.exception(f"保存设置页「{key}」失败")
                _GUI.QMessageBox.warning(self, "设置", f"保存失败：{type(e).__name__}: {e}")
                self._applied_note = ""
                if "duplex" in saved_keys:
                    for _dep_key in ("print_speed", "blank_split"):
                        self._recreate_page(_dep_key)
                self._refresh_nav_texts()
                return False
            if not ok:
                # 前面已成功保存的页已经清脏：刷新侧栏 ● / 底栏计数，别让界面继续显示旧状态。
                self._applied_note = ""
                if "duplex" in saved_keys:
                    for _dep_key in ("print_speed", "blank_split"):
                        self._recreate_page(_dep_key)
                self._refresh_nav_texts()
                return False
            page.mark_saved()
            saved_keys.append(key)
            if key == "startup":
                startup_applied = True
            else:
                applied += count
        # 双面能力刚保存后，依赖当前队列 auto_duplex 的两个页（打印速度的横幅/只读态/闸门，
        # 空白页率拆单的「生效阈值」说明）仍拿着旧档案快照，这里重建它们；未保存的页会先
        # 在本轮按注册表顺序保存，不会丢内容。
        if "duplex" in saved_keys:
            for _dep_key in ("print_speed", "blank_split"):
                self._recreate_page(_dep_key)
        if applied > 0:
            extra = "（含开机启动）" if startup_applied else ""
            self._applied_note = f"已应用 {applied} 项{extra}并即时生效；旧配置已备份为 .bak。"
        elif startup_applied:
            self._applied_note = "已应用开机启动设置（不写 print_config.json）。"
        else:
            self._applied_note = "没有需要应用的修改。"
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
