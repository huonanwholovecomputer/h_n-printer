# -*- coding: utf-8 -*-
"""暂停接单时间段设置对话框（仅 COM 转换模式）。

纯界面层：所有判定/时间计算都在 `order_schedule.py`；本模块只负责收集用户输入、
展示实时状态与下一次状态变化，并在点「保存」时把归一后的配置交回调用方。
"""
from __future__ import annotations

from datetime import datetime, timedelta

from PySide6.QtCore import Qt, QTime
from PySide6.QtWidgets import (
    QCheckBox, QDialog, QDialogButtonBox, QGridLayout, QGroupBox, QHBoxLayout,
    QLabel, QLineEdit, QMessageBox, QPushButton, QTableWidget, QTableWidgetItem,
    QTimeEdit, QVBoxLayout, QWidget, QHeaderView,
)

import order_schedule as _os
from theme_widgets import ThemedCheckBox
from window_state_guard import allow_maximize, lock_resize


def _days_text(days) -> str:
    days = sorted({int(d) for d in (days or []) if str(d).isdigit()})
    if not days:
        return "从不"
    if len(days) == 7:
        return "每天"
    names = ["周一", "周二", "周三", "周四", "周五", "周六", "周日"]
    if days == [1, 2, 3, 4, 5]:
        return "周一至周五"
    if days == [6, 7]:
        return "周六、周日"
    return "、".join(names[d - 1] for d in days)


class _RuleDialog(QDialog):
    """新增 / 编辑单条时段。"""

    def __init__(self, parent, rule: dict | None = None):
        super().__init__(parent)
        self.setWindowTitle("编辑暂停时段" if rule else "添加暂停时段")
        lock_resize(self)
        self.setMinimumWidth(420)
        box = QVBoxLayout(self)
        form = QGridLayout()
        form.addWidget(QLabel("名称："), 0, 0)
        self.name_edit = QLineEdit(str((rule or {}).get("name") or ""))
        self.name_edit.setPlaceholderText("如：夜间不接单")
        form.addWidget(self.name_edit, 0, 1)

        form.addWidget(QLabel("启用："), 1, 0)
        self.enabled_cb = ThemedCheckBox("启用该时段", theme_manager=getattr(parent, "_tm", None))
        self.enabled_cb.setChecked(bool((rule or {}).get("enabled", True)))
        form.addWidget(self.enabled_cb, 1, 1)

        form.addWidget(QLabel("星期："), 2, 0)
        day_box = QWidget()
        day_lay = QHBoxLayout(day_box)
        day_lay.setContentsMargins(0, 0, 0, 0)
        day_lay.setSpacing(4)
        self.day_cbs = []
        chosen = set((rule or {}).get("days") or [1, 2, 3, 4, 5, 6, 7])
        for idx, nm in enumerate(["一", "二", "三", "四", "五", "六", "日"], start=1):
            cb = ThemedCheckBox(nm, theme_manager=getattr(parent, "_tm", None))
            cb.setChecked(idx in chosen)
            self.day_cbs.append(cb)
            day_lay.addWidget(cb)
        form.addWidget(day_box, 2, 1)

        form.addWidget(QLabel("开始："), 3, 0)
        self.start_edit = QTimeEdit()
        self.start_edit.setDisplayFormat("HH:mm")
        start = str((rule or {}).get("start") or "22:30")
        self.start_edit.setTime(QTime(int(start[:2]), int(start[3:5])))
        form.addWidget(self.start_edit, 3, 1)

        form.addWidget(QLabel("结束："), 4, 0)
        self.end_edit = QTimeEdit()
        self.end_edit.setDisplayFormat("HH:mm")
        end = str((rule or {}).get("end") or "08:00")
        self.end_edit.setTime(QTime(int(end[:2]), int(end[3:5])))
        form.addWidget(self.end_edit, 4, 1)
        hint = QLabel("开始晚于结束表示跨午夜（结束时刻按次日算）；开始等于结束表示该日全天。")
        hint.setWordWrap(True)
        hint.setStyleSheet("color: #8a8f98; font-size: 12px;")
        form.addWidget(hint, 5, 0, 1, 2)
        box.addLayout(form)

        buttons = QDialogButtonBox(QDialogButtonBox.Ok | QDialogButtonBox.Cancel)
        buttons.accepted.connect(self._on_ok)
        buttons.rejected.connect(self.reject)
        box.addWidget(buttons)

    def _on_ok(self):
        if not self.name_edit.text().strip():
            QMessageBox.warning(self, "名称不能为空", "请给这个暂停时段起一个名字。")
            return
        if not any(cb.isChecked() for cb in self.day_cbs):
            QMessageBox.warning(self, "未选择星期", "请至少选择一天；不选任何一天的规则永远不生效。")
            return
        self.accept()

    def rule(self) -> dict:
        days = [i + 1 for i, cb in enumerate(self.day_cbs) if cb.isChecked()]
        return {
            "id": "",
            "name": self.name_edit.text().strip()[:60],
            "enabled": bool(self.enabled_cb.isChecked()),
            "days": days,
            "start": self.start_edit.time().toString("HH:mm"),
            "end": self.end_edit.time().toString("HH:mm"),
        }


class PauseScheduleDialog(QDialog):
    """暂停接单时间段设置（模态）。构造时传入配置副本，保存后由 `result_config()` 取回。"""

    def __init__(self, win, schedule_cfg, take_orders: bool = False):
        super().__init__(win)
        self._win = win
        self._tm = getattr(win, "_theme_manager", None)
        self.setWindowTitle("暂停接单时间段设置（仅作 COM 转换）")
        self.resize(800, 640)
        self.setMinimumSize(680, 520)
        allow_maximize(self)
        self._schedule = _os.normalize_schedule(schedule_cfg)
        self._take_orders = bool(take_orders)

        outer = QVBoxLayout(self)

        # ── 顶部实时状态卡 ──
        self.status_label = QLabel("")
        self.status_label.setWordWrap(True)
        self.status_label.setStyleSheet("font-size: 14px; font-weight: bold;")
        outer.addWidget(self.status_label)
        self.next_label = QLabel("")
        self.next_label.setWordWrap(True)
        self.next_label.setStyleSheet("color: #8a8f98; font-size: 12px;")
        outer.addWidget(self.next_label)

        quick = QHBoxLayout()
        self.btn_pause30 = QPushButton("立即暂停 30 分钟")
        self.btn_pause60 = QPushButton("暂停 1 小时")
        self.btn_pause_manual = QPushButton("暂停至手动恢复")
        self.btn_resume = QPushButton("恢复接单")
        self.btn_pause30.clicked.connect(lambda: self._quick_pause(minutes=30))
        self.btn_pause60.clicked.connect(lambda: self._quick_pause(minutes=60))
        self.btn_pause_manual.clicked.connect(lambda: self._quick_pause(minutes=None))
        self.btn_resume.clicked.connect(self._quick_resume)
        for b in (self.btn_pause30, self.btn_pause60, self.btn_pause_manual, self.btn_resume):
            quick.addWidget(b)
        outer.addLayout(quick)
        self.resume_hint = QLabel("")
        self.resume_hint.setWordWrap(True)
        self.resume_hint.setStyleSheet("color: #8a8f98; font-size: 12px;")
        outer.addWidget(self.resume_hint)

        # ── 定时规则 ──
        gb = QGroupBox("定时暂停时段")
        gl = QVBoxLayout(gb)
        self.enabled_cb = ThemedCheckBox(
            "启用定时暂停接单（暂停期间仍可提供云端转换服务，订单可在移动端提交并排队）",
            theme_manager=self._tm)
        self.enabled_cb.setChecked(bool(self._schedule.get("enabled", True)))
        gl.addWidget(self.enabled_cb)
        from ui.helpers import _enable_smooth_scroll
        self.table = QTableWidget(0, 5)
        _enable_smooth_scroll(self.table)
        self.table.setHorizontalHeaderLabels(["启用", "名称", "星期", "时间段", "操作"])
        self.table.verticalHeader().setVisible(False)
        self.table.setSelectionBehavior(QTableWidget.SelectionBehavior.SelectRows)
        hh = self.table.horizontalHeader()
        hh.setSectionResizeMode(1, QHeaderView.ResizeMode.Stretch)
        hh.setSectionResizeMode(2, QHeaderView.ResizeMode.ResizeToContents)
        hh.setSectionResizeMode(3, QHeaderView.ResizeMode.ResizeToContents)
        hh.setSectionResizeMode(4, QHeaderView.ResizeMode.ResizeToContents)
        gl.addWidget(self.table, 1)
        add_row = QHBoxLayout()
        self.btn_add = QPushButton("＋ 添加时间段")
        self.btn_add.clicked.connect(self._on_add_rule)
        self.btn_preset_night = QPushButton("预设：夜间 22:30~08:00")
        self.btn_preset_night.clicked.connect(self._on_preset_night)
        self.btn_preset_noon = QPushButton("预设：午休 12:30~14:00（工作日）")
        self.btn_preset_noon.clicked.connect(self._on_preset_noon)
        add_row.addWidget(self.btn_add)
        add_row.addWidget(self.btn_preset_night)
        add_row.addWidget(self.btn_preset_noon)
        add_row.addStretch(1)
        gl.addLayout(add_row)
        note = QLabel(
            "暂停接单期间：本机不接收新的打印任务，订单留在云端排队；"
            "仍可作为云端转换服务接收管理员文档的 COM / 页数分析请求。"
            "正在出纸的批次会正常打完，不会中途停纸。")
        note.setWordWrap(True)
        note.setStyleSheet("color: #8a8f98; font-size: 12px;")
        gl.addWidget(note)
        outer.addWidget(gb, 1)

        buttons = QDialogButtonBox(QDialogButtonBox.Save | QDialogButtonBox.Cancel)
        buttons.button(QDialogButtonBox.Save).setText("保存")
        buttons.button(QDialogButtonBox.Cancel).setText("取消")
        buttons.accepted.connect(self._on_save)
        buttons.rejected.connect(self.reject)
        outer.addWidget(buttons)

        self._refresh()

    # ── 规则表 ──
    def _refresh(self) -> None:
        """重画规则表，并按当前配置重算状态卡/下一次变化。"""
        rules = self._schedule.get("rules") or []
        self.table.setRowCount(0)
        for idx, rule in enumerate(rules):
            self.table.insertRow(idx)
            cb = ThemedCheckBox("", theme_manager=self._tm)
            cb.setChecked(bool(rule.get("enabled", True)))
            cb.setToolTip("启用/停用该时段")
            wrap = QWidget()
            wl = QHBoxLayout(wrap)
            wl.setContentsMargins(0, 0, 0, 0)
            wl.addWidget(cb)
            wl.setAlignment(Qt.AlignmentFlag.AlignCenter)
            self.table.setCellWidget(idx, 0, wrap)
            self.table.setItem(idx, 1, QTableWidgetItem(rule.get("name") or "未命名时段"))
            self.table.setItem(idx, 2, QTableWidgetItem(_days_text(rule.get("days"))))
            self.table.setItem(idx, 3, QTableWidgetItem(
                f"{rule.get('start')} ~ {rule.get('end')}"))
            ops = QWidget()
            ol = QHBoxLayout(ops)
            ol.setContentsMargins(0, 0, 0, 0)
            b_edit = QPushButton("编辑")
            b_del = QPushButton("删除")
            b_edit.clicked.connect(lambda _=False, i=idx: self._on_edit_rule(i))
            b_del.clicked.connect(lambda _=False, i=idx: self._on_delete_rule(i))
            ol.addWidget(b_edit)
            ol.addWidget(b_del)
            self.table.setCellWidget(idx, 4, ops)
        # 表里第一列的勾选状态在保存时回写
        self._sync_enabled_from_table()
        self._refresh_status()

    def _sync_enabled_from_table(self) -> None:
        rules = self._schedule.get("rules") or []
        for idx, rule in enumerate(rules):
            wrap = self.table.cellWidget(idx, 0)
            if wrap is None:
                continue
            cb = wrap.findChild(QCheckBox)
            if cb is not None:
                rule["enabled"] = bool(cb.isChecked())

    def _refresh_status(self) -> None:
        self._schedule["enabled"] = bool(self.enabled_cb.isChecked())
        now = datetime.now()
        st = _os.evaluate_pause_state(self._schedule, now)
        if st.paused:
            when = st.until_text or "手动恢复"
            self.status_label.setText(
                f"当前状态：暂停接单（仅作转换）· 命中「{st.rule_name or '定时规则'}」· 预计 {when} 恢复")
        elif st.source == "force_resume":
            self.status_label.setText(
                f"当前状态：正常接单（本时段临时恢复，{st.until_text or '到期'}后按规则）")
        else:
            self.status_label.setText("当前状态：正常接单")
        nxt, nst, changed = _os.next_transition(self._schedule, now)
        if nxt is not None and changed:
            self.next_label.setText(
                f"下一次状态变化：{nxt.strftime('%m-%d %H:%M')} → "
                + ("暂停接单" if nst.paused else "恢复接单"))
        else:
            self.next_label.setText("下一次状态变化：未来 8 天内无（规则未启用或手动暂停至手动恢复）")
        if st.paused:
            if st.source == "schedule":
                self.btn_resume.setText("本时段临时恢复接单")
                self.btn_resume.setEnabled(True)
                self.resume_hint.setText(
                    "「本时段临时恢复接单」只在当前时段内有效，时段结束后会重新按规则暂停；"
                    "不需要时点它即可恢复接单。")
            else:
                self.btn_resume.setText("立即恢复接单")
                self.btn_resume.setEnabled(True)
                self.resume_hint.setText("当前为手动暂停；点「立即恢复接单」会清除手动暂停。")
            self.btn_pause30.setEnabled(False)
            self.btn_pause60.setEnabled(False)
            self.btn_pause_manual.setEnabled(False)
        else:
            self.btn_resume.setText("恢复接单")
            self.btn_resume.setEnabled(False)
            self.btn_pause30.setEnabled(True)
            self.btn_pause60.setEnabled(True)
            self.btn_pause_manual.setEnabled(True)
            self.resume_hint.setText("")

    # ── 快捷操作 ──
    def _quick_pause(self, minutes):
        self._sync_enabled_from_table()
        self._schedule = _os.set_manual_pause(
            self._schedule, minutes=minutes, reason="手动暂停接单")
        self.enabled_cb.setChecked(bool(self._schedule.get("enabled", True)))
        self._refresh()

    def _quick_resume(self):
        self._sync_enabled_from_table()
        self._schedule = _os.set_manual_resume(self._schedule)
        self._refresh()

    # ── 规则增删改 ──
    def _on_add_rule(self):
        self._sync_enabled_from_table()
        dlg = _RuleDialog(self)
        if dlg.exec() == QDialog.DialogCode.Accepted:
            rule = dlg.rule()
            rule = _os.normalize_schedule({"rules": [rule]})["rules"][0]
            self._schedule.setdefault("rules", []).append(rule)
            self._refresh()

    def _on_edit_rule(self, idx: int):
        self._sync_enabled_from_table()
        rules = self._schedule.get("rules") or []
        if not (0 <= idx < len(rules)):
            return
        dlg = _RuleDialog(self, rules[idx])
        if dlg.exec() == QDialog.DialogCode.Accepted:
            new_rule = dlg.rule()
            new_rule["id"] = rules[idx].get("id") or ""
            rules[idx] = _os.normalize_schedule({"rules": [new_rule]})["rules"][0]
            self._refresh()

    def _on_delete_rule(self, idx: int):
        self._sync_enabled_from_table()
        rules = self._schedule.get("rules") or []
        if 0 <= idx < len(rules):
            rules.pop(idx)
            self._refresh()

    def _on_preset_night(self):
        self._sync_enabled_from_table()
        rule = _os.normalize_schedule({"rules": [{
            "name": "夜间不接单", "enabled": True, "days": [1, 2, 3, 4, 5, 6, 7],
            "start": "22:30", "end": "08:00"}]})["rules"][0]
        self._schedule.setdefault("rules", []).append(rule)
        self._refresh()

    def _on_preset_noon(self):
        self._sync_enabled_from_table()
        rule = _os.normalize_schedule({"rules": [{
            "name": "午休暂停", "enabled": True, "days": [1, 2, 3, 4, 5],
            "start": "12:30", "end": "14:00"}]})["rules"][0]
        self._schedule.setdefault("rules", []).append(rule)
        self._refresh()

    def _on_save(self):
        self._sync_enabled_from_table()
        self._schedule["enabled"] = bool(self.enabled_cb.isChecked())
        self._schedule = _os.normalize_schedule_for_save(self._schedule)
        self.accept()

    def result_config(self) -> dict:
        return _os.normalize_schedule(self._schedule)
