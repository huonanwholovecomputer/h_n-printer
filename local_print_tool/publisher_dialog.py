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

from PySide6.QtCore import QTime, QTimer, Qt, Signal
from PySide6.QtWidgets import (
    QAbstractItemView, QComboBox, QDialog, QFileDialog,
    QGridLayout, QGroupBox, QHBoxLayout, QHeaderView, QLabel, QMessageBox,
    QPushButton, QSpinBox, QTableWidget, QTableWidgetItem, QTimeEdit, QVBoxLayout,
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

MAX_FILES = 20          # 一次提交的文件上限（服务端同口径，校验清单里也用它）
DROP_HIGHLIGHT_QSS = "QTableWidget { border: 2px dashed #1976d2; }"

# 「指定时间」只给今天/明天/后天（与移动端同口径：分钟级预约，日历控件多余）
AT_DAY_LABELS = ("今天", "明天", "后天")
WEEK_CN = ("周一", "周二", "周三", "周四", "周五", "周六", "周日")   # 对应 weekday()
AT_MIN_LEAD_SECONDS = 60        # 至少提前 1 分钟（服务端同判据）
AT_MAX_DAYS = 2                 # 只能选到后天


def error_text(err) -> str:
    code = getattr(err, "code", "") or ""
    return ERROR_TEXT.get(code) or getattr(err, "message", str(err))


def local_paths_from_mime(mime) -> list:
    """拖放 MIME 里的本地路径（文件和文件夹都收下，交给调用方判断）。

    只认「本地文件 URL」：网页上的链接/纯文本一律不收（本对话框只提交本机文件）。
    """
    if mime is None or not mime.hasUrls():
        return []
    out = []
    for url in mime.urls():
        try:
            if not url.isLocalFile():
                continue
            path = url.toLocalFile()
        except Exception:  # noqa: BLE001 - 坏 URL 不该把整个拖放打断
            continue
        if path:
            out.append(path)
    return out


def path_key(path) -> str:
    """判定「同一个文件」用的键（Windows 不区分大小写，同一文件可能被拖两次）。"""
    try:
        return os.path.normcase(os.path.abspath(str(path)))
    except (OSError, ValueError):
        return str(path)


def at_datetime(base_dt, day_index, hour, minute):
    """「今天/明天/后天 + 时:分」换算成绝对时间（纯函数，base 必须是**服务器**墙钟）。

    秒与微秒一律归零：预约是分钟级的，带秒的 `scheduled_at` 只会让服务端多一条
    无意义的边界判断。day_index / hour / minute 越界一律钳到合法范围。
    """
    days = max(0, min(AT_MAX_DAYS, int(day_index or 0)))
    when = (base_dt + timedelta(days=days)).replace(
        hour=max(0, min(23, int(hour or 0))),
        minute=max(0, min(59, int(minute or 0))),
        second=0, microsecond=0)
    return when


def day_option_labels(base_dt):
    """三个日期选项文案：今天（周一）/ 明天（周二）/ 后天（周三）。

    星期按 base（服务器日期）算：对话框开着过了零点，标签必须跟着换。
    """
    return ["%s（%s）" % (name, WEEK_CN[(base_dt + timedelta(days=i)).weekday()])
            for i, name in enumerate(AT_DAY_LABELS)]


class FileDropTable(QTableWidget):
    """文件表：支持从资源管理器把文件拖进来（等价于「＋ 添加文件…」）。

    这里只认手势、把路径抛出去；去重 / 20 个上限 / 跳过文件夹都在
    `PublisherDialog._add_paths` 里做 —— 选择文件和拖放共用同一条路，
    免得两处行为不一致。
    """

    filesDropped = Signal(list)
    dragActive = Signal(bool)      # True = 有文件悬停在上方（画虚线框），False = 离开

    def __init__(self, *args, **kwargs):
        super().__init__(*args, **kwargs)
        self.setAcceptDrops(True)
        self.viewport().setAcceptDrops(True)

    def dragEnterEvent(self, event):
        if local_paths_from_mime(event.mimeData()):
            event.acceptProposedAction()
            self.dragActive.emit(True)
        else:
            event.ignore()

    def dragMoveEvent(self, event):
        if local_paths_from_mime(event.mimeData()):
            event.acceptProposedAction()
        else:
            event.ignore()

    def dragLeaveEvent(self, event):
        self.dragActive.emit(False)
        super().dragLeaveEvent(event)

    def dropEvent(self, event):
        paths = local_paths_from_mime(event.mimeData())
        self.dragActive.emit(False)
        if not paths:
            event.ignore()
            return
        event.acceptProposedAction()
        self.filesDropped.emit(paths)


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
        self._at_inited = False          # 「指定时间」是否已按服务器时间给过默认值
        self._day_base_date = None       # 日期选项对应的服务器日期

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
        # 整窗都能接住拖进来的文件：拖到文件表外的空白/按钮上也算（表格自己也接）
        self.setAcceptDrops(True)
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
        box_files = QGroupBox("文件（最多 %d 个）" % MAX_FILES)
        v = QVBoxLayout(box_files)
        self.table = FileDropTable(0, 4)
        self.table.setHorizontalHeaderLabels(["文件名", "页数", "份数", "单/双面"])
        self.table.horizontalHeader().setSectionResizeMode(0, QHeaderView.Stretch)
        self.table.setSelectionBehavior(QAbstractItemView.SelectRows)
        self.table.setSelectionMode(QAbstractItemView.ExtendedSelection)
        # 拖放添加文件：与「＋ 添加文件…」同一处理入口（_add_paths）
        self.table.filesDropped.connect(self._add_paths)
        self.table.dragActive.connect(self._on_drag_active)
        v.addWidget(self.table)

        row = QHBoxLayout()
        b_add = QPushButton("＋ 添加文件…")
        b_add.clicked.connect(self._on_add_clicked)
        b_add.setToolTip("从文件对话框选择文件；直接把文件拖到上面的列表里也可以添加")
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
        # 「指定时间」= 今天/明天/后天 + 时:分（与移动端同口径；不用日历控件：
        # 这里最多只能约到后天，摆一个能翻几个月的日历只是让人多按几次）
        row_at = QHBoxLayout()
        row_at.setSpacing(6)
        self.cmb_day = QComboBox()
        self.cmb_day.setToolTip("只能选今天 / 明天 / 后天（按服务器日期）")
        self.cmb_day.addItems(day_option_labels(datetime.now()))
        self.cmb_day.currentIndexChanged.connect(self._on_day_changed)
        self.cmb_day.setEnabled(False)
        row_at.addWidget(self.cmb_day)
        self.time_at = QTimeEdit(QTime.currentTime())
        self.time_at.setDisplayFormat("HH:mm")
        self.time_at.setEnabled(False)
        self.time_at.timeChanged.connect(self._on_at_time_changed)
        row_at.addWidget(self.time_at)
        gw.addLayout(row_at, 1, 1)
        self.lbl_at = QLabel("只能选今天 / 明天 / 后天；今天至少提前 1 分钟。")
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
        # 日期选项按服务器日期重算（本机时区/时钟可能与服务器差一天），并给一个默认时间
        self._refresh_day_options(force=True)
        if not getattr(self, "_at_inited", False):
            self._reset_at_defaults()
        else:
            self._refresh_at_label()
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
        # 对话框开着跨过零点 / 所选时间已过：选项与绝对时间都跟着服务器走
        self._refresh_day_options()
        if self._mode() == "at":
            self._refresh_at_label()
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
        if paths:
            self._add_paths(paths)

    def _row_path_keys(self):
        """列表里已有文件的键集合（拖放/选择时据此去重）。"""
        keys = set()
        for r in range(self.table.rowCount()):
            item = self.table.item(r, 0)
            data = item.data(Qt.UserRole) if item is not None else None
            path = str((data or {}).get("path") or "")
            if path:
                keys.add(path_key(path))
        return keys

    def _add_paths(self, paths):
        """把本地路径加进文件表（拖放与「＋ 添加文件…」共用）。

        规则：只收存在的普通文件（文件夹跳过并说明）、同一文件不重复加、
        最多 MAX_FILES 个。被跳过的情况一次说清，不静默丢。
        """
        keys = self._row_path_keys()
        added = dirs = missing = dups = overflow = 0
        for raw in list(paths or []):
            path = os.path.normpath(str(raw or "").strip())
            if not path:
                continue
            if os.path.isdir(path):
                dirs += 1
                continue
            if not os.path.isfile(path):
                missing += 1
                continue
            key = path_key(path)
            if key in keys:
                dups += 1
                continue
            if self.table.rowCount() >= MAX_FILES:
                overflow += 1
                continue
            self._append_file_row({"path": path, "file": os.path.basename(path)})
            keys.add(key)
            added += 1
        self._refresh_file_count()
        notes = []
        if dirs:
            notes.append("跳过 %d 个文件夹：请拖入具体文件（可一次多选）。" % dirs)
        if missing:
            notes.append("跳过 %d 个找不到的路径。" % missing)
        if dups:
            notes.append("跳过 %d 个已在列表里的文件。" % dups)
        if overflow:
            notes.append("一次最多 %d 个文件：%d 个没有加入。" % (MAX_FILES, overflow))
        if notes:
            self._report_add_note(notes)
        return added

    def _report_add_note(self, notes):
        """把「哪些没加进来、为什么」告诉用户（单独一个方法，便于验收替换掉弹窗）。"""
        QMessageBox.information(self, "添加文件", "\n".join(notes))

    def _on_drag_active(self, active):
        """拖放悬停反馈：列表画虚线框 + 计数位提示「松开即可添加」。"""
        if active:
            self.table.setStyleSheet(DROP_HIGHLIGHT_QSS)
            self.lbl_count.setText("松开鼠标即可添加文件")
        else:
            self.table.setStyleSheet("")
            self._refresh_file_count()

    # ---------------- 整窗拖放（文件表之外也能接） ----------------
    def dragEnterEvent(self, event):
        if local_paths_from_mime(event.mimeData()):
            event.acceptProposedAction()
            self._on_drag_active(True)
        else:
            event.ignore()

    def dragMoveEvent(self, event):
        if local_paths_from_mime(event.mimeData()):
            event.acceptProposedAction()
        else:
            event.ignore()

    def dragLeaveEvent(self, event):
        self._on_drag_active(False)
        super().dragLeaveEvent(event)

    def dropEvent(self, event):
        paths = local_paths_from_mime(event.mimeData())
        self._on_drag_active(False)
        if not paths:
            event.ignore()
            return
        event.acceptProposedAction()
        self._add_paths(paths)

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
        n = self.table.rowCount()
        # 空表时顺带提示「可以拖进来」：否则没人会想到这张表能接拖放
        self.lbl_count.setText("%d 个文件" % n if n else "0 个文件（也可把文件拖到这里）")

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
        at_ok = mode == "at"
        self.cmb_day.setEnabled(at_ok)
        self.time_at.setEnabled(at_ok)
        for sp in (self.sp_days, self.sp_hours, self.sp_mins):
            sp.setEnabled(mode == "countdown")
        scheduled = mode != "now"
        self.chk_auto.setChecked(True if scheduled else self.chk_auto.isChecked())
        self.chk_auto.setEnabled(not scheduled)
        if scheduled and self.cmb_target.currentData() == "" and self.cmb_target.count() > 1:
            self.cmb_target.setCurrentIndex(1)
        self._refresh_at_label()
        self._refresh_countdown_label()
        self._refresh_hints()

    # ---------------- 指定时间（今天 / 明天 / 后天 + 时:分） ----------------
    def _at_day_index(self):
        return max(0, min(AT_MAX_DAYS, self.cmb_day.currentIndex()))

    def _at_datetime(self):
        """当前「指定时间」对应的服务器绝对时间（校验与提交都只认这一个口径）。"""
        t = self.time_at.time()
        return at_datetime(self._current_server_now(), self._at_day_index(),
                           t.hour(), t.minute())

    def _refresh_day_options(self, force=False):
        """按服务器日期重算三个选项的星期文案；同一天内不重建（别打断用户选择）。"""
        base = self._current_server_now()
        today = base.date()
        if not force and getattr(self, "_day_base_date", None) == today:
            return
        self._day_base_date = today
        keep = self._at_day_index()
        self.cmb_day.blockSignals(True)
        self.cmb_day.clear()
        self.cmb_day.addItems(day_option_labels(base))
        self.cmb_day.setCurrentIndex(min(keep, self.cmb_day.count() - 1))
        self.cmb_day.blockSignals(False)

    def _reset_at_defaults(self):
        """服务器时间到手后给个默认值：10 分钟后（跨天就自动落到明天）。"""
        base = self._current_server_now()
        target = base + timedelta(minutes=10)
        days = max(0, min(AT_MAX_DAYS, (target.date() - base.date()).days))
        self.cmb_day.blockSignals(True)
        self.cmb_day.setCurrentIndex(days)
        self.cmb_day.blockSignals(False)
        self.time_at.blockSignals(True)
        self.time_at.setTime(QTime(target.hour, target.minute))
        self.time_at.blockSignals(False)
        self._at_inited = True
        self._refresh_at_label()

    def _on_day_changed(self):
        self._bump_at_time_into_future()
        self._refresh_at_label()
        self._refresh_hints()

    def _on_at_time_changed(self):
        self._refresh_at_label()
        self._refresh_hints()

    def _bump_at_time_into_future(self):
        """切回「今天」而所选时刻已过（或太近）→ 顺手挪到 5 分钟后，别让用户先撞红字。

        只在用户切日期时做；用户手改时间一律尊重（校验会告诉他太近）。
        """
        base = self._current_server_now()
        if self._at_day_index() != 0:
            return
        if self._at_datetime() > base + timedelta(seconds=AT_MIN_LEAD_SECONDS):
            return
        target = base + timedelta(minutes=5)
        days = (target.date() - base.date()).days
        if days > 0:
            self.cmb_day.blockSignals(True)
            self.cmb_day.setCurrentIndex(min(days, AT_MAX_DAYS))
            self.cmb_day.blockSignals(False)
        self.time_at.blockSignals(True)
        self.time_at.setTime(QTime(target.hour, target.minute))
        self.time_at.blockSignals(False)

    def _refresh_at_label(self):
        """把「今天/明天/后天 + 时:分」翻成绝对的服务器时间显示出来。"""
        if self._mode() != "at":
            self.lbl_at.setText("只能选今天 / 明天 / 后天；今天至少提前 1 分钟。")
            return
        when = self._at_datetime()
        text = "按服务器时间 %s 开始" % when.strftime("%Y-%m-%d %H:%M")
        if when <= self._current_server_now() + timedelta(seconds=AT_MIN_LEAD_SECONDS):
            text += "（太近了：至少提前 1 分钟）"
        self.lbl_at.setText(text)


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
        if len(files) > MAX_FILES:
            errors.append("一次最多提交 %d 个文件。" % MAX_FILES)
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
            when = self._at_datetime()
            base = self._current_server_now()
            if when <= base + timedelta(seconds=AT_MIN_LEAD_SECONDS):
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
            "scheduled_at": (self._at_datetime().strftime("%Y-%m-%d %H:%M:%S")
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
