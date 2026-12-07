# -*- coding: utf-8 -*-
"""「☁ 提交到云端设备…」对话框（本地打印工具 → /api/publisher/*）。

设计口径见 docs/本地打印工具_云端订单提交_设计方案_2026-12-07.md §5.2：
  · 目标设备是**硬选择**（必须启用接单；定时单必须明确目标）；
  · 立即 / 指定时间 / 倒计时三种开始方式，后两种强制无障碍；
  · 内部单：不计营收，归属 = 设备绑定所有者（服务端盖章，客户端只展示）；
  · 提交只写本地 outbox，再由 worker 上传/建单；本机标签页保持不变。
"""
from __future__ import annotations

import os
import time
from datetime import datetime, timedelta

from PySide6.QtCore import QDateTime, Qt, QTimer
from PySide6.QtWidgets import (
    QAbstractItemView, QComboBox, QDateTimeEdit, QDialog, QFileDialog,
    QGridLayout, QGroupBox, QHBoxLayout, QHeaderView, QLabel, QMessageBox,
    QPushButton, QSpinBox, QTableWidget, QTableWidgetItem, QVBoxLayout,
)

from publisher_client import PublisherClient
from publisher_worker import DeviceLoadWorker, SubmitWorker
from theme_widgets import ThemedCheckBox, ThemedRadioButton

ERROR_TEXT = {
    "OWNER_NOT_BOUND": "本机尚未绑定所有者：请在 收支清算 → 授权 页面绑定后再提交。",
    "DEVICE_TOKEN_REQUIRED": "本机没有独立设备令牌：请先在 云端连接设置 重新签发本机 token。",
    "TARGET_REQUIRED": "定时打印必须选择一台目标设备。",
    "TARGET_NOT_CLAIMING": "目标设备未启用接单，不能作为下单目标。",
    "TARGET_NO_SCHEDULE": "目标设备版本不支持定时打印，请升级目标设备或改选其他设备。",
    "TARGET_PAUSED": "目标设备当前已暂停接单或处于故障态。",
    "TARGET_NO_DUPLEX": "目标设备声明仅支持单面，本订单含双面文件，不能提交。",
    "SCHEDULE_IN_PAST": "预约时间已过或太近：至少需要提前 1 分钟。",
    "SCHEDULE_TOO_FAR": "预约时间最远只能选 7 天内。",
    "SCHEDULE_INVALID": "预约时间格式不正确。",
    "COUNTDOWN_RANGE": "倒计时需在 1 秒到 7 天之间。",
    "FILE_NOT_OWNED": "文件归属校验失败：请重新选择并上传。",
    "QUOTA_EXCEEDED": "本机上传配额已满：请先在服务器清理旧文件。",
    "RATE_LIMITED": "操作过于频繁，请稍后再试。",
    "NETWORK_TIMEOUT": "网络超时：请检查云端连接后重试。",
    "NETWORK_ERROR": "网络错误：请检查云端连接后重试。",
}

OWNER_HINT = "内部单：不计入营收，纸张与耗材照常进台账。"
MANUAL_DUPLEX_HINT = ("目标设备需人工翻纸：第 1 趟自动完成，第 2 趟仍需有人点确认"
                      "（不会因为无障碍而自动放行）。")
OFFLINE_HINT = "目标设备当前离线：任务会排队，待其上线后自动开始，不会改派到其他设备。"


def error_text(err) -> str:
    code = getattr(err, "code", "") or ""
    return ERROR_TEXT.get(code) or getattr(err, "message", str(err))


def countdown_text(base_dt, seconds):
    """倒计时展示（纯函数：服务器墙钟 + 秒数 → 文案）。"""
    seconds = max(0, int(seconds or 0))
    when = base_dt + timedelta(seconds=seconds)
    return ("预计 %s 开始（服务器时间）· 剩余 %02d:%02d:%02d"
            % (when.strftime("%Y-%m-%d %H:%M:%S"),
               seconds // 3600, (seconds % 3600) // 60, seconds % 60))


class PublisherDialog(QDialog):
    def __init__(self, parent, config, client_id, store, initial_files=None):
        super().__init__(parent)
        self.setWindowTitle("☁ 提交到云端设备")
        self.resize(940, 620)
        self.config = config
        self.client_id = client_id
        self.store = store
        self._theme_manager = getattr(parent, "_theme_manager", None)
        self._workers = []
        self._load_worker = None
        self._server_offset = 0
        self._server_now = None
        # 实时走秒：以「拿到的服务器墙钟 + monotonic 经过时间」推算，不每秒打网络
        self._server_base = None
        self._server_tick_at = 0.0
        self._server_tz = ""
        self._devices = []
        self._devices_error = ""
        self._owner_name = ""
        self._owner_checked = False
        self._submit_worker = None

        self.client = PublisherClient(
            getattr(config, "cloud_api_url", ""),
            getattr(config, "cloud_device_token", "") or getattr(config, "cloud_token", ""),
            client_id,
        )
        self._build_ui()
        self._add_files(initial_files or [])
        self._load_server()
        # 上次没走完的提交（断网/崩溃/关工具）：按原幂等键自动续传，不产生第二单。
        QTimer.singleShot(300, self._resume_unfinished)

    # ---------------- UI ----------------
    def _build_ui(self):
        root = QVBoxLayout(self)

        self.lbl_server = QLabel("服务器时间：正在获取…")
        self._clock_timer = QTimer(self)
        self._clock_timer.setInterval(1000)
        self._clock_timer.timeout.connect(self._tick_server_clock)
        self.lbl_owner = QLabel("归属："
                                + (getattr(self.config, "cloud_owner_name", "") or "未绑定"))
        self.lbl_hint = QLabel(OWNER_HINT)
        self.lbl_hint.setWordWrap(True)
        root.addWidget(self.lbl_server)
        root.addWidget(self.lbl_owner)
        root.addWidget(self.lbl_hint)

        # 文件表
        box_files = QGroupBox("文件（最多 20 个）")
        v = QVBoxLayout(box_files)
        self.table = QTableWidget(0, 4)
        self.table.setHorizontalHeaderLabels(["文件名", "页数", "份数", "单/双面"])
        self.table.horizontalHeader().setSectionResizeMode(0, QHeaderView.Stretch)
        self.table.setSelectionBehavior(QAbstractItemView.SelectRows)
        self.table.setSelectionMode(QAbstractItemView.ExtendedSelection)
        v.addWidget(self.table)

        row = QHBoxLayout()
        b_add = QPushButton("＋ 添加文件…")
        b_add.clicked.connect(self._on_add_clicked)
        b_del = QPushButton("－ 移除")
        b_del.clicked.connect(self._on_remove_clicked)
        b_up = QPushButton("↑ 上移")
        b_up.clicked.connect(lambda: self._move_selected(-1))
        b_down = QPushButton("↓ 下移")
        b_down.clicked.connect(lambda: self._move_selected(1))
        for b in (b_add, b_del, b_up, b_down):
            row.addWidget(b)
        row.addStretch(1)
        self.lbl_count = QLabel("0 个文件")
        row.addWidget(self.lbl_count)
        v.addLayout(row)
        root.addWidget(box_files)

        # 目标设备
        box_target = QGroupBox("目标设备")
        gt = QGridLayout(box_target)
        gt.addWidget(QLabel("提交到："), 0, 0)
        self.cmb_target = QComboBox()
        self.cmb_target.currentIndexChanged.connect(self._refresh_hints)
        gt.addWidget(self.cmb_target, 0, 1, 1, 2)
        self.lbl_target = QLabel("")
        self.lbl_target.setWordWrap(True)
        gt.addWidget(self.lbl_target, 1, 0, 1, 3)
        root.addWidget(box_target)

        # 开始方式
        box_when = QGroupBox("开始方式")
        gw = QGridLayout(box_when)
        self.rb_now = ThemedRadioButton("立即开始", theme_manager=self._theme_manager)
        self.rb_at = ThemedRadioButton("指定时间", theme_manager=self._theme_manager)
        self.rb_countdown = ThemedRadioButton("倒计时", theme_manager=self._theme_manager)
        self.rb_now.setChecked(True)
        for rb in (self.rb_now, self.rb_at, self.rb_countdown):
            rb.toggled.connect(self._on_mode_changed)
        gw.addWidget(self.rb_now, 0, 0)

        self.lbl_now = QLabel("提交后立即交给目标设备。")
        gw.addWidget(self.lbl_now, 0, 1, 1, 3)

        gw.addWidget(self.rb_at, 1, 0)
        self.dt_at = QDateTimeEdit(QDateTime.currentDateTime().addSecs(600))
        self.dt_at.setCalendarPopup(True)
        self.dt_at.setDisplayFormat("yyyy-MM-dd HH:mm")
        self.dt_at.setEnabled(False)
        gw.addWidget(self.dt_at, 1, 1)
        self.lbl_at = QLabel("按服务器时间理解；至少提前 1 分钟，最远 7 天。")
        gw.addWidget(self.lbl_at, 1, 2, 1, 2)

        gw.addWidget(self.rb_countdown, 2, 0)
        row2 = QHBoxLayout()
        self.sp_days = QSpinBox()
        self.sp_days.setRange(0, 7)
        self.sp_days.setSuffix(" 天")
        self.sp_hours = QSpinBox()
        self.sp_hours.setRange(0, 23)
        self.sp_hours.setSuffix(" 时")
        self.sp_mins = QSpinBox()
        self.sp_mins.setRange(0, 59)
        self.sp_mins.setSuffix(" 分")
        self.sp_mins.setValue(5)
        for sp in (self.sp_days, self.sp_hours, self.sp_mins):
            sp.valueChanged.connect(self._refresh_countdown_label)
            sp.setEnabled(False)
            row2.addWidget(sp)
        row2.addStretch(1)
        gw.addLayout(row2, 2, 1)
        self.lbl_countdown = QLabel("")
        gw.addWidget(self.lbl_countdown, 2, 2, 1, 2)
        self.rb_countdown.toggled.connect(self._refresh_countdown_label)
        root.addWidget(box_when)

        self.chk_auto = ThemedCheckBox(
            "无障碍打印（目标设备自动开始，无需人工确认）",
            theme_manager=self._theme_manager)
        self.chk_auto.setChecked(True)
        root.addWidget(self.chk_auto)

        self.lbl_warn = QLabel("")
        self.lbl_warn.setWordWrap(True)
        self.lbl_warn.setStyleSheet("color: #b00020;")
        root.addWidget(self.lbl_warn)

        self.lbl_note = QLabel("提交只发送到云端目标设备；本机标签页保持不变，"
                               "除非你另外点本机打印。")
        self.lbl_note.setWordWrap(True)
        root.addWidget(self.lbl_note)

        btns = QHBoxLayout()
        self.btn_track = QPushButton("☁ 我提交的云端订单…")
        self.btn_track.clicked.connect(self._open_tracker)
        btns.addWidget(self.btn_track)
        btns.addStretch(1)
        self.btn_submit = QPushButton("提交")
        self.btn_submit.setDefault(True)
        self.btn_submit.clicked.connect(self._on_submit)
        btns.addWidget(self.btn_submit)
        b_close = QPushButton("关闭")
        b_close.clicked.connect(self.reject)
        btns.addWidget(b_close)
        root.addLayout(btns)

    # ---------------- 服务器/设备 ----------------
    def _load_server(self):
        if self._load_worker is not None and self._load_worker.isRunning():
            return
        self.lbl_server.setText("服务器时间：正在获取…")
        w = DeviceLoadWorker(self.client, self)
        w.loaded.connect(self._on_server_loaded)
        w.failed.connect(self._on_server_failed)
        self._load_worker = w
        w.start()

    def _on_server_loaded(self, payload):
        server = payload.get("server") or {}
        self._server_offset = int(self.client.clock_offset or 0)
        try:
            self._server_now = datetime.strptime(server.get("server_time") or "",
                                                 "%Y-%m-%d %H:%M:%S")
        except ValueError:
            self._server_now = datetime.now()
        self._server_base = self._server_now
        self._server_tick_at = time.monotonic()
        self._server_tz = server.get("tz") or ""
        self.dt_at.setMinimumDateTime(QDateTime(self._server_now + timedelta(minutes=1)))
        self.dt_at.setMaximumDateTime(QDateTime(self._server_now + timedelta(days=7)))
        self._devices = list(payload.get("devices") or [])
        self._devices_error = payload.get("error") or ""
        me = payload.get("me")
        if isinstance(me, dict):
            self._owner_name = str(me.get("owner_name") or "").strip()
            self._owner_checked = True
        self.lbl_owner.setText("归属：%s · 内部单（不计营收）" % (self._owner_name or "未绑定"))
        self._populate_devices()
        self._tick_server_clock()
        if not self._clock_timer.isActive():
            self._clock_timer.start()
        self._refresh_countdown_label()
        self._refresh_hints()

    def _current_server_now(self):
        """当前服务器墙钟：拿到的服务器时间 + 本机单调时钟经过的秒数。"""
        base = getattr(self, "_server_base", None)
        if base is None:
            # 兼容测试/未同步状态：退回最近一次拿到的时间（没有就用本机时钟）
            return getattr(self, "_server_now", None) or datetime.now()
        elapsed = max(0.0, time.monotonic() - float(getattr(self, "_server_tick_at", 0.0)))
        return base + timedelta(seconds=elapsed)

    def _tick_server_clock(self):
        if getattr(self, "_server_base", None) is None:
            return
        now = self._current_server_now()
        text = "服务器时间：%s（%s）" % (now.strftime("%Y-%m-%d %H:%M:%S"),
                                       getattr(self, "_server_tz", "") or "")
        if abs(self._server_offset) > 60:
            text += "　本机时钟与服务器相差 %+d 秒，已按服务器时间显示" % self._server_offset
        self.lbl_server.setText(text)
        if self.rb_countdown.isChecked():
            self._refresh_countdown_label()

    def _on_server_failed(self, message):
        self.lbl_server.setText("服务器时间：获取失败（%s）" % message)
        self._server_base = None
        if getattr(self, "_clock_timer", None) is not None:
            self._clock_timer.stop()
        self._devices_error = message
        # 拿不到服务器时间就不让用户选「指定时间」：at 的合法性只有服务器说了算
        self.rb_at.setEnabled(False)
        if self.rb_at.isChecked():
            self.rb_now.setChecked(True)
        self._populate_devices()
        self._refresh_hints()

    def _populate_devices(self):
        self.cmb_target.blockSignals(True)
        self.cmb_target.clear()
        self.cmb_target.addItem("任意接单设备（仅立即单）", "")
        for d in self._devices:
            cid = d.get("client_id") or ""
            label = d.get("label") or d.get("device_name") or cid
            flags = []
            flags.append("在线" if d.get("online") else "离线")
            if d.get("auto_duplex") is False:
                flags.append("🖐 需人工翻纸")
            if int(d.get("sched_proto") or 0) >= 1:
                flags.append("⏱ 支持定时")
            self.cmb_target.addItem("%s（%s）" % (label, "，".join(flags)), cid)
        # 默认选中本机（若本机在接单列表里），否则第一台具体设备
        idx = 1 if self.cmb_target.count() > 1 else 0
        for i in range(1, self.cmb_target.count()):
            if self.cmb_target.itemData(i) == self.client_id:
                idx = i
                break
        self.cmb_target.setCurrentIndex(idx)
        self.cmb_target.blockSignals(False)

    def _selected_device(self):
        cid = self.cmb_target.currentData()
        for d in self._devices:
            if d.get("client_id") == cid:
                return d
        return None

    # ---------------- 文件 ----------------
    def _add_files(self, files):
        for f in files:
            self._append_file_row(dict(f))
        self._refresh_file_count()

    def _append_file_row(self, f):
        r = self.table.rowCount()
        self.table.insertRow(r)
        name = os.path.basename(str(f.get("path") or f.get("file") or ""))
        item_name = QTableWidgetItem(f.get("file") or name)
        item_name.setData(Qt.UserRole, f)
        item_name.setFlags(item_name.flags() & ~Qt.ItemIsEditable)
        self.table.setItem(r, 0, item_name)
        item_pages = QTableWidgetItem(str(int(f.get("page_count") or 0)))
        item_pages.setFlags(item_pages.flags() & ~Qt.ItemIsEditable)
        self.table.setItem(r, 1, item_pages)
        item_copies = QTableWidgetItem(str(int(f.get("copies") or 1)))
        self.table.setItem(r, 2, item_copies)
        cmb = QComboBox()
        cmb.addItem("双面", "on")
        cmb.addItem("单面", "off")
        cmb.setCurrentIndex(0 if str(f.get("duplex") or "on") == "on" else 1)
        self.table.setCellWidget(r, 3, cmb)

    def _on_add_clicked(self):
        paths, _ = QFileDialog.getOpenFileNames(self, "选择要提交的文件", "", "所有文件 (*.*)")
        for p in paths:
            if p:
                self._append_file_row({"path": p, "file": os.path.basename(p)})
        self._refresh_file_count()

    def _on_remove_clicked(self):
        rows = sorted({i.row() for i in self.table.selectedIndexes()}, reverse=True)
        for r in rows:
            self.table.removeRow(r)
        self._refresh_file_count()

    def _move_selected(self, delta):
        rows = sorted({i.row() for i in self.table.selectedIndexes()})
        if len(rows) != 1:
            return
        r = rows[0]
        nr = r + delta
        if nr < 0 or nr >= self.table.rowCount():
            return
        vals = []
        for c in range(self.table.columnCount()):
            w = self.table.cellWidget(r, c)
            if isinstance(w, QComboBox):
                vals.append(("combo", w.currentData()))
            else:
                it = self.table.item(r, c)
                vals.append(("item", (it.text() if it else "", it.data(Qt.UserRole)
                                      if it else None)))
        row_other = [(("combo", self.table.cellWidget(nr, c).currentData())
                      if isinstance(self.table.cellWidget(nr, c), QComboBox)
                      else ("item", (self.table.item(nr, c).text() if self.table.item(nr, c) else "",
                                     self.table.item(nr, c).data(Qt.UserRole)
                                     if self.table.item(nr, c) else None)))
                     for c in range(self.table.columnCount())]
        self._set_row_values(nr, vals)
        self._set_row_values(r, row_other)
        self.table.selectRow(nr)

    def _set_row_values(self, r, vals):
        for c, (kind, val) in enumerate(vals):
            if kind == "combo":
                w = self.table.cellWidget(r, c)
                if isinstance(w, QComboBox):
                    idx = w.findData(val)
                    w.setCurrentIndex(max(0, idx))
            else:
                text, data = val
                it = self.table.item(r, c)
                if it is None:
                    it = QTableWidgetItem()
                    self.table.setItem(r, c, it)
                it.setText(str(text or ""))
                if data is not None:
                    it.setData(Qt.UserRole, data)

    def _refresh_file_count(self):
        self.lbl_count.setText("%d 个文件" % self.table.rowCount())

    def collect_files(self):
        out = []
        for r in range(self.table.rowCount()):
            base = dict(self.table.item(r, 0).data(Qt.UserRole) or {})
            base["path"] = base.get("path") or ""
            base["file"] = self.table.item(r, 0).text()
            try:
                base["copies"] = max(1, min(999, int(self.table.item(r, 2).text())))
            except (TypeError, ValueError):
                base["copies"] = 1
            cmb = self.table.cellWidget(r, 3)
            base["duplex"] = cmb.currentData() if isinstance(cmb, QComboBox) else "on"
            try:
                base["page_count"] = int(self.table.item(r, 1).text())
            except (TypeError, ValueError):
                base["page_count"] = 0
            base["sort_index"] = r
            out.append(base)
        return out

    # ---------------- 模式 ----------------
    def _mode(self):
        if self.rb_at.isChecked():
            return "at"
        if self.rb_countdown.isChecked():
            return "countdown"
        return "now"

    def _on_mode_changed(self):
        mode = self._mode()
        self.dt_at.setEnabled(mode == "at")
        for sp in (self.sp_days, self.sp_hours, self.sp_mins):
            sp.setEnabled(mode == "countdown")
        scheduled = mode != "now"
        self.chk_auto.setChecked(True if scheduled else self.chk_auto.isChecked())
        self.chk_auto.setEnabled(not scheduled)
        if scheduled and self.cmb_target.currentData() == "" and self.cmb_target.count() > 1:
            self.cmb_target.setCurrentIndex(1)
        self._refresh_countdown_label()
        self._refresh_hints()

    def _countdown_seconds(self):
        return (self.sp_days.value() * 86400 + self.sp_hours.value() * 3600
                + self.sp_mins.value() * 60)

    def _refresh_countdown_label(self):
        if not self.rb_countdown.isChecked():
            self.lbl_countdown.setText("")
            return
        secs = self._countdown_seconds()
        base = self._current_server_now()
        self.lbl_countdown.setText(countdown_text(base, secs))

    def _refresh_hints(self):
        d = self._selected_device()
        target = self.cmb_target.currentData() or ""
        mode = self._mode()
        warns = []
        info = []
        if self._devices_error:
            warns.append("设备列表获取失败：" + self._devices_error)
        if not target and mode != "now":
            warns.append("定时打印必须选择一台目标设备。")
        if target and self.cmb_target.currentText().startswith("任意"):
            info.append("将交给任一在线接单设备。")
        if d is not None:
            if not d.get("online"):
                info.append(OFFLINE_HINT)
            if d.get("auto_duplex") is False:
                info.append(MANUAL_DUPLEX_HINT)
            if mode != "now" and int(d.get("sched_proto") or 0) < 1:
                warns.append("目标设备版本不支持定时打印，请升级目标设备或改选其他设备。")
            if d.get("auto_duplex") is False and self._any_duplex():
                warns.append("目标设备需人工翻纸：含双面文件时第 2 趟仍需有人点确认。")
        self.lbl_target.setText(("　".join(info)) if info else "")
        self.lbl_warn.setText(("　".join(warns)) if warns else "")

    def _any_duplex(self):
        return any(f.get("duplex") == "on" for f in self.collect_files())

    # ---------------- 校验 / 提交 ----------------
    def validate_submission(self):
        """返回错误文案列表（空 = 可提交）。不发网络请求，纯本地判据。"""
        errors = []
        if not getattr(self.config, "cloud_enabled", False):
            errors.append("云端未连接：请先在 文件 → 云端设置 连接服务器。")
        if not (self.client.token and self.client.client_id):
            errors.append("本机没有设备令牌：请重新签发本机 token。")
        if getattr(self, "_owner_checked", False) and not self._owner_name:
            errors.append(ERROR_TEXT["OWNER_NOT_BOUND"])
        if getattr(self, "_devices_error", "") and not getattr(self, "_devices", []):
            errors.append("设备列表获取失败：请检查云端连接后重试。")
        files = self.collect_files()
        if not files:
            errors.append("请至少选择一个文件。")
        if len(files) > 20:
            errors.append("一次最多提交 20 个文件。")
        for f in files:
            if not f.get("path") or not os.path.exists(f["path"]):
                errors.append("文件已不存在，请重新选择：%s" % (f.get("file") or ""))
        mode = self._mode()
        target = self.cmb_target.currentData() or ""
        if mode != "now" and not target:
            errors.append(ERROR_TEXT["TARGET_REQUIRED"])
        if target:
            d = self._selected_device()
            if d is None:
                errors.append(ERROR_TEXT["TARGET_NOT_CLAIMING"])
            else:
                if not d.get("is_active", d.get("claiming", True)):
                    errors.append(ERROR_TEXT["TARGET_NOT_CLAIMING"])
                if mode != "now" and int(d.get("sched_proto") or 0) < 1:
                    errors.append(ERROR_TEXT["TARGET_NO_SCHEDULE"])
                if d.get("auto_duplex") is False and any(f.get("duplex") == "on" for f in files):
                    errors.append(ERROR_TEXT["TARGET_NO_DUPLEX"])
        if mode == "at":
            when = self.dt_at.dateTime().toPython()
            base = self._current_server_now()
            if when <= base + timedelta(seconds=60):
                errors.append(ERROR_TEXT["SCHEDULE_IN_PAST"])
            elif when > base + timedelta(days=7):
                errors.append(ERROR_TEXT["SCHEDULE_TOO_FAR"])
        if mode == "countdown":
            secs = self._countdown_seconds()
            if not (1 <= secs <= 604800):
                errors.append(ERROR_TEXT["COUNTDOWN_RANGE"])
        return errors

    def _on_submit(self):
        errors = self.validate_submission()
        if errors:
            QMessageBox.warning(self, "无法提交", "\n".join(errors))
            return
        if self._submit_worker is not None and self._submit_worker.isRunning():
            QMessageBox.information(self, "提交中", "上一次提交还在进行，请稍候。")
            return
        files = self.collect_files()
        mode = self._mode()
        options = {
            "target_client_id": self.cmb_target.currentData() or "",
            "mode": mode,
            "auto_print": 1 if mode != "now" else (1 if self.chk_auto.isChecked() else 0),
            "countdown_seconds": self._countdown_seconds() if mode == "countdown" else 0,
            "scheduled_at": (self.dt_at.dateTime().toPython().strftime("%Y-%m-%d %H:%M:%S")
                             if mode == "at" else ""),
            "retention_mode": "server",
            "remark": "",
        }
        sid, _key = self.store.create_submission(files, options)
        w = SubmitWorker(self.client, self.store, sid, self)
        w.progress.connect(self._on_progress)
        w.submitted.connect(self._on_submitted)
        w.failed.connect(self._on_submit_failed)
        self._submit_worker = w
        self._workers.append(w)
        self.btn_submit.setEnabled(False)
        self.lbl_note.setText("正在上传并提交，请稍候…")
        w.start()

    def _on_progress(self, message):
        self.lbl_note.setText(message)

    def _on_submitted(self, sid, order_id):
        self.btn_submit.setEnabled(True)
        self.lbl_note.setText("提交成功：订单 #%s 已进入追踪。" % order_id)
        self._refresh_hints()
        QTimer.singleShot(600, self._resume_unfinished)

    def _on_submit_failed(self, sid, message):
        self.btn_submit.setEnabled(True)
        self.lbl_note.setText("提交失败：%s" % message)
        QMessageBox.warning(self, "提交失败", message)
        QTimer.singleShot(600, self._resume_unfinished)

    def _resume_unfinished(self):
        """续传上次未完成的提交（一次一个）；全部失败也要停下来，等用户处理。"""
        if self._submit_worker is not None and self._submit_worker.isRunning():
            return
        try:
            rows = self.store.list_unfinished()
        except Exception:
            return
        if not rows:
            return
        row = rows[0]
        self.lbl_note.setText("正在续传上次未完成的提交（%s），共 %d 个…"
                              % (row.get("order_number") or row.get("id", "")[:8], len(rows)))
        w = SubmitWorker(self.client, self.store, row["id"], self)
        w.progress.connect(self._on_progress)
        w.submitted.connect(self._on_submitted)
        w.failed.connect(self._on_submit_failed)
        self._submit_worker = w
        self._workers.append(w)
        w.start()

    def closeEvent(self, event):
        try:
            self._clock_timer.stop()
        except Exception:
            pass
        for w in list(self._workers):
            try:
                if w.isRunning():
                    w.stop()
                    w.wait(5000)
            except Exception:
                pass
        super().closeEvent(event)

    def _open_tracker(self):
        try:
            from publisher_tracker import PublisherTrackerWindow
            win = getattr(self, "_tracker", None)
            if win is None:
                win = PublisherTrackerWindow(self, self.client, self.store)
                self._tracker = win
            win.show()
            win.raise_()
            win.activateWindow()
        except Exception as e:  # noqa: BLE001
            QMessageBox.warning(self, "无法打开追踪窗口", str(e))
