# -*- coding: utf-8 -*-
"""「☁ 云端下单工作台」对话框（本地打印工具 → /api/publisher/*）。

双场景一体化重设计（2026-12）：
  1) 🖥 直发打印主机：面向小型 Windows 打印主机 / 常驻终端，默认优先选中非本机的在线主机
     并记住常用目标；默认「推入主机队列（人工控制出纸）」(auto_print=0)，可一键切自动出纸或定时；
     手动双面主机在人工控制模式下允许提交双面文件并给出翻纸提示。
  2) 📱 标准云端订单：对齐小程序/APP 下单能力，支持切换「接单（计入营收）/ 内部自打」、
     逐文件页码范围 / 封面单面 / 排除末尾空白页、附加服务（派送/加急/首页封面）、
     文件保留期、订单备注与实时预估金额。
  3) 内置「📋 已提交追踪」标签页：与新建提交合二为一，实时盯目标主机状态并支持取消。
"""
from __future__ import annotations

import os
import re
import time
from datetime import datetime, timedelta

from PySide6.QtCore import QSettings, QThread, QTime, QTimer, Qt, Signal
from PySide6.QtWidgets import (
    QAbstractItemView, QApplication, QComboBox, QDialog, QFileDialog, QFrame,
    QGridLayout, QHBoxLayout, QHeaderView, QLabel, QLineEdit, QMessageBox,
    QPushButton, QScrollArea, QSpinBox, QStackedWidget, QTableWidget,
    QTableWidgetItem, QTimeEdit, QVBoxLayout, QWidget,
)

from publisher_client import PublisherClient, PublisherError
from publisher_worker import DeviceLoadWorker, PollWorker, SubmitWorker
from theme_widgets import ThemedCheckBox, ThemedRadioButton
from window_state_guard import allow_maximize

ERROR_TEXT = {
    "OWNER_NOT_BOUND": "本机尚未绑定所有者：请在 收支清算 → 授权 页面绑定后再提交。",
    "DEVICE_TOKEN_REQUIRED": "本机没有独立设备令牌：请先在「选项 → 设置… → 云端连接」重新签发本机 token。",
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

OWNER_HINT = "接单计入营收对账；内部自打不计营收，纸张与耗材照常进台账。"
MANUAL_DUPLEX_HINT = ("目标主机需人工翻纸：推入队列后由主机端确认第 2 趟。")
OFFLINE_HINT = "目标主机当前离线：任务会排队，待其上线后推送，不会自动改派到其他设备。"

MAX_FILES = 20          # 一次提交的文件上限（服务端同口径）
DROP_HIGHLIGHT_QSS = "QTableWidget { border: 2px dashed #1976d2; }"

AT_DAY_LABELS = ("今天", "明天", "后天")
WEEK_CN = ("周一", "周二", "周三", "周四", "周五", "周六", "周日")
AT_MIN_LEAD_SECONDS = 60
AT_MAX_DAYS = 2

_IMAGE_EXTS = {".png", ".jpg", ".jpeg", ".bmp", ".webp", ".gif", ".tif", ".tiff"}

_TRACK_STATUS_TEXT = {
    "scheduled": "等待下发文件",
    "downloading": "目标主机下载中",
    "waiting": "等待定时开始",
    "queued": "排队等待主机",
    "accepted": "已进主机队列",
    "printing": "正在打印",
    "sent": "已完成",
    "failed": "失败",
    "timeout": "超时",
    "canceled": "已取消",
    "rejected": "已打回",
    "abandoned": "已放弃",
}
_TRACK_MODE_TEXT = {"now": "立即", "at": "指定时间", "countdown": "倒计时"}
_ADV_OPTIONS = (
    ("默认", "", 0),
    ("封面单面", "1", 0),
    ("去末尾空白", "", 1),
    ("封面单面+去空白", "1", 1),
)


def error_text(err) -> str:
    code = getattr(err, "code", "") or ""
    return ERROR_TEXT.get(code) or getattr(err, "message", str(err))


def local_paths_from_mime(mime) -> list:
    """拖放 MIME 里的本地路径（只认本地文件 URL）。"""
    if mime is None or not mime.hasUrls():
        return []
    out = []
    for url in mime.urls():
        try:
            if not url.isLocalFile():
                continue
            path = url.toLocalFile()
        except Exception:  # noqa: BLE001
            continue
        if path:
            out.append(path)
    return out


def path_key(path) -> str:
    """判定同一个文件用的归一化键（Windows 不区分大小写）。"""
    try:
        return os.path.normcase(os.path.abspath(str(path)))
    except (OSError, ValueError):
        return str(path)


def at_datetime(base_dt, day_index, hour, minute):
    """「今天/明天/后天 + 时:分」换算成绝对时间（服务器墙钟，秒归零）。"""
    days = max(0, min(AT_MAX_DAYS, int(day_index or 0)))
    return (base_dt + timedelta(days=days)).replace(
        hour=max(0, min(23, int(hour or 0))),
        minute=max(0, min(59, int(minute or 0))),
        second=0, microsecond=0,
    )


def day_option_labels(base_dt):
    """三个日期选项文案：今天（周一）/ 明天（周二）/ 后天（周三）。"""
    return ["%s（%s）" % (name, WEEK_CN[(base_dt + timedelta(days=i)).weekday()])
            for i, name in enumerate(AT_DAY_LABELS)]


def countdown_text(base_dt, seconds):
    """倒计时展示（服务器墙钟 + 秒数 → 文案）。"""
    seconds = max(0, int(seconds or 0))
    when = base_dt + timedelta(seconds=seconds)
    return ("预计 %s 开始（服务器时间）· 剩余 %02d:%02d:%02d"
            % (when.strftime("%Y-%m-%d %H:%M:%S"),
               seconds // 3600, (seconds % 3600) // 60, seconds % 60))


def probe_local_pages(path: str) -> int:
    """快速探测本地文件页数（图片=1，PDF 走 PyMuPDF，失败返回 0 不阻塞）。"""
    if not path or not os.path.isfile(path):
        return 0
    ext = os.path.splitext(path)[1].lower()
    if ext in _IMAGE_EXTS:
        return 1
    if ext == ".pdf":
        try:
            import fitz
            with fitz.open(path) as doc:
                return max(0, int(len(doc)))
        except Exception:
            return 0
    return 0


def _count_pages_in_range(page_range: str, total_pages: int) -> int:
    """与后端/移动端同口径的页码范围计数（空范围 = 全部页）。"""
    total = max(0, int(total_pages or 0))
    raw = str(page_range or "").strip()
    if not raw or total <= 0:
        return total
    picked = set()
    for part in re.split(r"[,，\s]+", raw):
        part = part.strip()
        if not part:
            continue
        if "-" in part:
            seg = part.split("-", 1)
            if seg[0].isdigit() and seg[1].isdigit():
                a, b = int(seg[0]), int(seg[1])
                if a > b:
                    a, b = b, a
                for p in range(max(1, a), min(total, b) + 1):
                    picked.add(p)
        elif part.isdigit():
            p = int(part)
            if 1 <= p <= total:
                picked.add(p)
    return len(picked) if picked else total


def _estimate_file_cost(page_count: int, copies: int, duplex: str,
                        page_range: str, simplex_pages: str,
                        simplex_price: float, duplex_price: float):
    """估算单文件有效页数、纸张张数与费用（与 pricing.json 同口径）。"""
    eff = _count_pages_in_range(page_range, page_count)
    c = max(1, int(copies or 1))
    if eff <= 0:
        return 0, 0, 0.0
    # 单页硬闸门（硬规矩 1）：1 页永远按单面计
    eff_dup = "off" if eff <= 1 else ("on" if duplex == "on" else "off")
    if eff_dup == "off":
        sheets = eff
        unit_cost = eff * simplex_price
    else:
        has_cover_simplex = bool(str(simplex_pages or "").strip())
        if has_cover_simplex and eff > 1:
            rem_pages = eff - 1
            dup_s = rem_pages // 2
            sin_s = 1 + (rem_pages % 2)
        else:
            dup_s = eff // 2
            sin_s = eff % 2
        sheets = dup_s + sin_s
        unit_cost = dup_s * duplex_price + sin_s * simplex_price
    return eff * c, sheets * c, round(unit_cost * c, 2)


class FileDropTable(QTableWidget):
    """文件表：支持从资源管理器把文件拖进来（等价于「＋ 添加文件…」）。"""

    filesDropped = Signal(list)
    dragActive = Signal(bool)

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


class _CancelOrderWorker(QThread):
    done = Signal(bool, str)

    def __init__(self, client, order_id, parent=None):
        super().__init__(parent)
        self.client = client
        self.order_id = order_id

    def run(self):
        try:
            self.client.cancel(self.order_id)
            self.done.emit(True, "")
        except PublisherError as e:
            self.done.emit(False, e.message)
        except Exception as e:  # noqa: BLE001
            self.done.emit(False, str(e))


class PublisherDialog(QDialog):
    """一体化云端下单工作台（新建提交 + 已提交追踪）。"""

    def __init__(self, parent, config, client_id, store, initial_files=None):
        super().__init__(parent)
        self.setWindowTitle("☁ 云端下单工作台")
        self.resize(1380, 880)
        self.setMinimumSize(1120, 640)
        allow_maximize(self)
        self.config = config
        self.client_id = client_id
        self.store = store
        self._theme_manager = getattr(parent, "_theme_manager", None)
        self._workers = []
        self._load_worker = None
        self._submit_worker = None
        self._poll_worker = None
        self._server_offset = 0
        self._server_now = None
        self._server_base = None
        self._server_tick_at = 0.0
        self._server_tz = ""
        self._devices = []
        self._devices_error = ""
        self._owner_name = ""
        self._owner_checked = False
        self._at_inited = False
        self._day_base_date = None
        self._scenario = "host"          # "host"（直发打印主机） | "standard"（标准云端订单）
        self._pricing = {
            "simplex_price": float(getattr(config, "price_simplex", 0.30) or 0.30),
            "duplex_price": float(getattr(config, "price_duplex", 0.40) or 0.40),
            "cover_page_price": 0.10,
            "delivery_locations": [],
            "delivery_percentages": {},
            "urgency_levels": ["低", "中", "高"],
            "urgency_prices": {"低": 0.0, "中": 0.08, "高": 0.15},
            "pickup_address": "",
        }
        self._tracked_orders = []
        self._track_filter = "all"
        self._fee_total = 0.0
        self._fee_extra = 0.0
        self._fee_unknown_cnt = 0
        self._fee_has_files = False
        self._last_order_sig = ("", "")

        self.client = PublisherClient(
            getattr(config, "cloud_api_url", ""),
            getattr(config, "cloud_device_token", "") or getattr(config, "cloud_token", ""),
            client_id,
        )
        self._build_ui()
        self._apply_scenario("host", init=True)
        self._add_files(initial_files or [])
        self._load_server()
        self._start_tracker_poll()
        QTimer.singleShot(300, self._resume_unfinished)

    # ---------------- UI ----------------
    def _build_ui(self):
        self.setAcceptDrops(True)
        root = QVBoxLayout(self)
        root.setContentsMargins(14, 12, 14, 12)
        root.setSpacing(10)

        # ---- 顶栏：视图切换 + 服务器时间 + 归属徽标 ----
        top = QHBoxLayout()
        top.setSpacing(8)
        self.btn_nav_new = QPushButton("📤 新建提交")
        self.btn_nav_new.setCheckable(True)
        self.btn_nav_new.setChecked(True)
        self.btn_nav_new.clicked.connect(lambda: self._switch_page(0))
        self.btn_nav_track = QPushButton("📋 已提交追踪")
        self.btn_nav_track.setCheckable(True)
        self.btn_nav_track.clicked.connect(lambda: self._switch_page(1))
        for b in (self.btn_nav_new, self.btn_nav_track):
            b.setMinimumHeight(32)
            b.setStyleSheet(
                "QPushButton { padding: 4px 14px; border-radius: 7px; font-weight: 600; }"
                "QPushButton:checked { background: #2563eb; color: #ffffff; border: 1px solid #2563eb; }"
            )
        top.addWidget(self.btn_nav_new)
        top.addWidget(self.btn_nav_track)
        top.addStretch(1)

        self.lbl_owner = QLabel("归属：" + (getattr(self.config, "cloud_owner_name", "") or "未绑定"))
        self.lbl_owner.setStyleSheet("padding: 3px 10px; border-radius: 6px; font-size: 12px;")
        top.addWidget(self.lbl_owner)

        self.lbl_server = QLabel("服务器时间：正在获取…")
        self.lbl_server.setStyleSheet("font-size: 12px; opacity: 0.85;")
        top.addWidget(self.lbl_server)

        btn_sync = QPushButton("↻")
        btn_sync.setFixedSize(28, 28)
        btn_sync.setToolTip("刷新服务器时间、在线主机列表与云端定价")
        btn_sync.clicked.connect(self._load_server)
        top.addWidget(btn_sync)
        root.addLayout(top)

        self._clock_timer = QTimer(self)
        self._clock_timer.setInterval(1000)
        self._clock_timer.timeout.connect(self._tick_server_clock)

        # ---- 主堆叠区：Page 0 新建提交 | Page 1 已提交追踪 ----
        self.stack = QStackedWidget()
        self.stack.addWidget(self._build_compose_page())
        self.stack.addWidget(self._build_tracker_page())
        root.addWidget(self.stack, 1)

        # ---- 底部状态与主操作栏 ----
        self.lbl_warn = QLabel("")
        self.lbl_warn.setWordWrap(True)
        self.lbl_warn.setStyleSheet("color: #e11d48; font-size: 12px;")
        root.addWidget(self.lbl_warn)

        foot = QHBoxLayout()
        foot.setSpacing(10)
        self.lbl_note = QLabel("提交只发送到云端目标主机；本机打印标签页保持不变。")
        self.lbl_note.setWordWrap(True)
        self.lbl_note.setStyleSheet("font-size: 12px; opacity: 0.85;")
        foot.addWidget(self.lbl_note, 1)

        self.btn_goto_track = QPushButton("查看追踪 →")
        self.btn_goto_track.setVisible(False)
        self.btn_goto_track.clicked.connect(lambda: self._switch_page(1))
        foot.addWidget(self.btn_goto_track)

        self.btn_submit = QPushButton("☁ 推入目标主机队列")
        self.btn_submit.setDefault(True)
        self.btn_submit.setMinimumHeight(34)
        self.btn_submit.setStyleSheet(
            "QPushButton { padding: 6px 20px; border-radius: 7px; font-weight: 700;"
            " background: #2563eb; color: #ffffff; border: 1px solid #2563eb; }"
            "QPushButton:hover { background: #1d4ed8; }"
            "QPushButton:disabled { opacity: 0.5; }"
        )
        self.btn_submit.clicked.connect(self._on_submit)
        foot.addWidget(self.btn_submit)

        b_close = QPushButton("关闭")
        b_close.setMinimumHeight(34)
        b_close.clicked.connect(self.reject)
        foot.addWidget(b_close)
        root.addLayout(foot)

    def _make_card(self, title: str):
        frame = QFrame()
        frame.setFrameShape(QFrame.StyledPanel)
        frame.setStyleSheet(
            "QFrame { border: 1px solid rgba(128,128,128,0.22); border-radius: 10px; }"
            "QFrame QLabel, QFrame QCheckBox, QFrame QRadioButton { border: none; }"
        )
        lay = QVBoxLayout(frame)
        lay.setContentsMargins(12, 10, 12, 10)
        lay.setSpacing(8)
        if title:
            hdr = QLabel(title)
            hdr.setStyleSheet("font-weight: 700; font-size: 13px; border: none;")
            lay.addWidget(hdr)
        return frame, lay

    def _build_compose_page(self) -> QWidget:
        page = QWidget()
        cols = QHBoxLayout(page)
        cols.setContentsMargins(0, 0, 0, 0)
        cols.setSpacing(12)

        # ============ 左栏：文件清单 + 实时计费 ============
        left_card, left = self._make_card("")
        left_hdr = QHBoxLayout()
        lbl_f_title = QLabel("📄 待提交文件（最多 %d 个）" % MAX_FILES)
        lbl_f_title.setStyleSheet("font-weight: 700; font-size: 13px; border: none;")
        left_hdr.addWidget(lbl_f_title)
        left_hdr.addStretch(1)
        self.lbl_count = QLabel("0 个文件（也可把文件拖到这里）")
        self.lbl_count.setStyleSheet("font-size: 12px; opacity: 0.8; border: none;")
        left_hdr.addWidget(self.lbl_count)
        left.addLayout(left_hdr)

        self.table = FileDropTable(0, 6)
        self.table.setHorizontalHeaderLabels(["文件名", "页数", "份数", "单/双面", "页码范围", "版式选项"])
        self.table.verticalHeader().setVisible(False)
        self.table.verticalHeader().setDefaultSectionSize(34)
        hh = self.table.horizontalHeader()
        hh.setSectionResizeMode(0, QHeaderView.Stretch)
        self.table.setColumnWidth(1, 48)
        self.table.setColumnWidth(2, 48)
        self.table.setColumnWidth(3, 82)
        self.table.setColumnWidth(4, 82)
        self.table.setColumnWidth(5, 128)
        self.table.setSelectionBehavior(QAbstractItemView.SelectRows)
        self.table.setSelectionMode(QAbstractItemView.ExtendedSelection)
        self.table.filesDropped.connect(self._add_paths)
        self.table.dragActive.connect(self._on_drag_active)
        self.table.itemChanged.connect(self._on_table_item_changed)
        left.addWidget(self.table, 1)

        fbar = QHBoxLayout()
        fbar.setSpacing(6)
        b_add = QPushButton("＋ 添加文件…")
        b_add.setToolTip("从文件对话框选择文件；直接把文件拖到列表里也可以添加")
        b_add.clicked.connect(self._on_add_clicked)
        b_del = QPushButton("－ 移除")
        b_del.clicked.connect(self._on_remove_clicked)
        b_up = QPushButton("↑ 上移")
        b_up.clicked.connect(lambda: self._move_selected(-1))
        b_down = QPushButton("↓ 下移")
        b_down.clicked.connect(lambda: self._move_selected(1))
        b_all_dup = QPushButton("全双面")
        b_all_dup.clicked.connect(lambda: self._batch_set_duplex("on"))
        b_all_sim = QPushButton("全单面")
        b_all_sim.clicked.connect(lambda: self._batch_set_duplex("off"))
        for b in (b_add, b_del, b_up, b_down):
            fbar.addWidget(b)
        fbar.addStretch(1)
        fbar.addWidget(b_all_dup)
        fbar.addWidget(b_all_sim)
        left.addLayout(fbar)

        # 底部实时统计与合计/复制条（与主窗口同口径）
        fee_bar = QHBoxLayout()
        fee_bar.setSpacing(6)
        self.lbl_fee_summary = QLabel("共 0 页 · 0 张纸")
        self.lbl_fee_summary.setStyleSheet("font-size: 12px; opacity: 0.85; border: none;")
        fee_bar.addWidget(self.lbl_fee_summary)
        fee_bar.addStretch(1)
        self.lbl_fee_total = QLabel("合计: ¥0.00")
        self.lbl_fee_total.setObjectName("totalCostLabel")
        self.lbl_fee_total.setAlignment(Qt.AlignRight | Qt.AlignVCenter)
        fee_bar.addWidget(self.lbl_fee_total)

        self.btn_copy_total = QPushButton("📋 复制")
        self.btn_copy_total.setFixedWidth(100)
        self.btn_copy_total.setEnabled(False)
        self.btn_copy_total.clicked.connect(self._on_copy_total)
        fee_bar.addWidget(self.btn_copy_total)

        self.btn_copy_detail = QPushButton("📋 复制计费明细")
        self.btn_copy_detail.setVisible(False)
        self.btn_copy_detail.setEnabled(False)
        self.btn_copy_detail.clicked.connect(self._on_copy_detail)
        fee_bar.addWidget(self.btn_copy_detail)

        self.btn_detail_toggle = QPushButton("⏷")
        self.btn_detail_toggle.setObjectName("detailToggleBtn")
        self.btn_detail_toggle.setCheckable(True)
        self.btn_detail_toggle.setToolTip("展开计费明细")
        self.btn_detail_toggle.toggled.connect(self._on_toggle_detail)
        fee_bar.addWidget(self.btn_detail_toggle)

        self._copy_total_timer = QTimer(self)
        self._copy_total_timer.setSingleShot(True)
        self._copy_total_timer.timeout.connect(self._reset_copy_buttons)
        left.addLayout(fee_bar)

        cols.addWidget(left_card, 11)

        # ============ 右栏：情景配置面板（可滚动，严禁横向溢出） ============
        from ui.helpers import _enable_smooth_scroll, _disable_spin_wheel
        scroll = QScrollArea()
        scroll.setWidgetResizable(True)
        scroll.setFrameShape(QFrame.NoFrame)
        scroll.setHorizontalScrollBarPolicy(Qt.ScrollBarAlwaysOff)
        _enable_smooth_scroll(scroll)
        scroll.setMinimumWidth(510)
        right_wrap = QWidget()
        right = QVBoxLayout(right_wrap)
        right.setContentsMargins(0, 0, 8, 0)
        right.setSpacing(10)

        # 情景切换胶囊
        sc_row = QHBoxLayout()
        sc_row.setSpacing(6)
        self.btn_mode_host = QPushButton("🖥 直发打印主机")
        self.btn_mode_host.setCheckable(True)
        self.btn_mode_host.setChecked(True)
        self.btn_mode_host.setToolTip("直接提交到你的小型 Windows 主机，由主机负责出纸控制")
        self.btn_mode_host.clicked.connect(lambda: self._apply_scenario("host"))
        self.btn_mode_std = QPushButton("📱 标准云端订单")
        self.btn_mode_std.setCheckable(True)
        self.btn_mode_std.setToolTip("像移动端一样提交完整云端订单（含附加服务、文件保留期与费用明细）")
        self.btn_mode_std.clicked.connect(lambda: self._apply_scenario("standard"))
        for b in (self.btn_mode_host, self.btn_mode_std):
            b.setMinimumHeight(32)
            b.setStyleSheet(
                "QPushButton { padding: 5px 12px; border-radius: 8px; font-weight: 600; }"
                "QPushButton:checked { background: #3b58e8; color: #ffffff; border: 1px solid #3b58e8; }"
            )
            sc_row.addWidget(b, 1)
        right.addLayout(sc_row)

        # Card 1：订单性质（两种模式都可自由切换计入营收/内部自打）
        c_kind, lk = self._make_card("订单性质")
        k_row = QHBoxLayout()
        self.rb_kind_receive = ThemedRadioButton("💰 接单（计入营收）", theme_manager=self._theme_manager)
        self.rb_kind_self = ThemedRadioButton("🏠 内部自打（不计营收）", theme_manager=self._theme_manager)
        self.rb_kind_self.setChecked(True)
        self.rb_kind_receive.toggled.connect(self._on_kind_changed)
        self.rb_kind_self.toggled.connect(self._on_kind_changed)
        k_row.addWidget(self.rb_kind_receive)
        k_row.addWidget(self.rb_kind_self)
        lk.addLayout(k_row)
        self.lbl_hint = QLabel(OWNER_HINT)
        self.lbl_hint.setWordWrap(True)
        self.lbl_hint.setStyleSheet("font-size: 11px; opacity: 0.78; border: none;")
        lk.addWidget(self.lbl_hint)
        right.addWidget(c_kind)

        # Card 2：目标设备
        c_tgt, lt = self._make_card("目标打印主机")
        self.cmb_target = QComboBox()
        self.cmb_target.setSizeAdjustPolicy(QComboBox.AdjustToMinimumContentsLengthWithIcon)
        self.cmb_target.setMinimumContentsLength(18)
        self.cmb_target.currentIndexChanged.connect(self._on_target_changed)
        lt.addWidget(self.cmb_target)
        self.lbl_target = QLabel("")
        self.lbl_target.setWordWrap(True)
        self.lbl_target.setStyleSheet("font-size: 11px; opacity: 0.82; border: none;")
        lt.addWidget(self.lbl_target)
        right.addWidget(c_tgt)

        # Card 3：出纸控制与开始方式
        c_when, lw = self._make_card("出纸控制与开始方式")
        self.chk_auto = ThemedCheckBox(
            "目标主机自动出纸（无障碍，无需主机人工确认）",
            theme_manager=self._theme_manager,
        )
        # 默认不勾选：推入目标主机队列由主机人工控制出纸（用户需求）
        self.chk_auto.setChecked(False)
        self.chk_auto.toggled.connect(self._on_auto_changed)
        lw.addWidget(self.chk_auto)

        self.lbl_auto_hint = QLabel("")
        self.lbl_auto_hint.setWordWrap(True)
        self.lbl_auto_hint.setStyleSheet("font-size: 11px; opacity: 0.78; border: none;")
        lw.addWidget(self.lbl_auto_hint)

        gw = QGridLayout()
        gw.setSpacing(6)
        self.rb_now = ThemedRadioButton("立即", theme_manager=self._theme_manager)
        self.rb_at = ThemedRadioButton("指定时间", theme_manager=self._theme_manager)
        self.rb_countdown = ThemedRadioButton("倒计时", theme_manager=self._theme_manager)
        self.rb_now.setChecked(True)
        for rb in (self.rb_now, self.rb_at, self.rb_countdown):
            rb.toggled.connect(self._on_mode_changed)
        gw.addWidget(self.rb_now, 0, 0)
        self.lbl_now = QLabel("提交后立即发送到目标主机。")
        self.lbl_now.setStyleSheet("font-size: 11px; opacity: 0.8; border: none;")
        gw.addWidget(self.lbl_now, 0, 1, 1, 2)

        gw.addWidget(self.rb_at, 1, 0)
        row_at = QHBoxLayout()
        row_at.setSpacing(6)
        self.cmb_day = QComboBox()
        self.cmb_day.setToolTip("只能选今天 / 明天 / 后天（按服务器日期）")
        self.cmb_day.setMinimumWidth(140)
        self.cmb_day.addItems(day_option_labels(datetime.now()))
        self.cmb_day.currentIndexChanged.connect(self._on_day_changed)
        self.cmb_day.setEnabled(False)
        row_at.addWidget(self.cmb_day, 1)
        self.time_at = QTimeEdit(QTime.currentTime())
        self.time_at.setDisplayFormat("HH:mm")
        self.time_at.setMinimumWidth(128)
        self.time_at.setEnabled(False)
        self.time_at.timeChanged.connect(self._on_at_time_changed)
        row_at.addWidget(self.time_at)
        gw.addLayout(row_at, 1, 1, 1, 2)

        self.lbl_at = QLabel("只能选今天 / 明天 / 后天；今天至少提前 1 分钟。")
        self.lbl_at.setWordWrap(True)
        self.lbl_at.setStyleSheet("font-size: 11px; opacity: 0.78; border: none;")
        gw.addWidget(self.lbl_at, 2, 1, 1, 2)

        gw.addWidget(self.rb_countdown, 3, 0)
        row_cd = QHBoxLayout()
        row_cd.setSpacing(8)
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
            _disable_spin_wheel(sp)
            sp.setMinimumWidth(114)
            sp.valueChanged.connect(self._refresh_countdown_label)
            sp.setEnabled(False)
            row_cd.addWidget(sp, 1)
        gw.addLayout(row_cd, 3, 1, 1, 2)

        self.lbl_countdown = QLabel("")
        self.lbl_countdown.setWordWrap(True)
        self.lbl_countdown.setStyleSheet("font-size: 11px; opacity: 0.78; border: none;")
        gw.addWidget(self.lbl_countdown, 4, 1, 1, 2)
        self.rb_countdown.toggled.connect(self._refresh_countdown_label)
        lw.addLayout(gw)
        right.addWidget(c_when)

        # Card 4：标准云端单附加服务与保留（直发主机模式下默认隐藏，切到标准单展开）
        self.card_std_opts, lstd = self._make_card("附加服务与文件保留")
        deliv_row = QHBoxLayout()
        self.chk_delivery = ThemedCheckBox("需要派送", theme_manager=self._theme_manager)
        self.chk_delivery.toggled.connect(self._on_service_changed)
        deliv_row.addWidget(self.chk_delivery)
        self.cmb_delivery_loc = QComboBox()
        self.cmb_delivery_loc.setSizeAdjustPolicy(QComboBox.AdjustToMinimumContentsLengthWithIcon)
        self.cmb_delivery_loc.setMinimumContentsLength(10)
        self.cmb_delivery_loc.setEnabled(False)
        self.cmb_delivery_loc.currentIndexChanged.connect(self._refresh_fee)
        deliv_row.addWidget(self.cmb_delivery_loc, 1)
        lstd.addLayout(deliv_row)

        urg_row = QHBoxLayout()
        urg_row.addWidget(QLabel("加急档位："))
        self.cmb_urgency = QComboBox()
        self.cmb_urgency.setSizeAdjustPolicy(QComboBox.AdjustToMinimumContentsLengthWithIcon)
        self.cmb_urgency.setMinimumContentsLength(8)
        self.cmb_urgency.currentIndexChanged.connect(self._refresh_fee)
        urg_row.addWidget(self.cmb_urgency, 1)
        self.chk_cover = ThemedCheckBox("首页封面（+¥0.10）", theme_manager=self._theme_manager)
        self.chk_cover.toggled.connect(self._refresh_fee)
        urg_row.addWidget(self.chk_cover)
        lstd.addLayout(urg_row)

        ret_row = QHBoxLayout()
        ret_row.addWidget(QLabel("文件保留："))
        self.cmb_retention = QComboBox()
        self.cmb_retention.setSizeAdjustPolicy(QComboBox.AdjustToMinimumContentsLengthWithIcon)
        self.cmb_retention.setMinimumContentsLength(10)
        self.cmb_retention.addItem("遵从服务器管理（默认）", "server")
        self.cmb_retention.addItem("打印完成后立即删除", "immediate")
        ret_row.addWidget(self.cmb_retention, 1)
        lstd.addLayout(ret_row)
        right.addWidget(self.card_std_opts)

        # Card 5：订单备注
        c_rem, lrem = self._make_card("订单备注")
        self.txt_remark = QLineEdit()
        self.txt_remark.setMaxLength(100)
        self.txt_remark.setPlaceholderText("可选：装订要求、给小型主机的提示或客户备注（最多 100 字）")
        lrem.addWidget(self.txt_remark)
        right.addWidget(c_rem)

        right.addStretch(1)
        scroll.setWidget(right_wrap)
        cols.addWidget(scroll, 10)

        self._populate_service_options()
        return page

    def _build_tracker_page(self) -> QWidget:
        page = QWidget()
        v = QVBoxLayout(page)
        v.setContentsMargins(0, 0, 0, 0)
        v.setSpacing(8)

        bar = QHBoxLayout()
        self.lbl_track_tip = QLabel("实时追踪本机发出的云端订单；进行中每 2 秒自动同步一次。")
        self.lbl_track_tip.setStyleSheet("font-size: 12px; opacity: 0.85;")
        bar.addWidget(self.lbl_track_tip, 1)

        self.cmb_track_filter = QComboBox()
        self.cmb_track_filter.addItem("全部订单", "all")
        self.cmb_track_filter.addItem("仅进行中", "active")
        self.cmb_track_filter.addItem("已结束", "done")
        self.cmb_track_filter.currentIndexChanged.connect(self._render_tracked_orders)
        bar.addWidget(self.cmb_track_filter)

        b_ref = QPushButton("↻ 立即刷新")
        b_ref.clicked.connect(self._refresh_tracker_now)
        bar.addWidget(b_ref)
        v.addLayout(bar)

        from ui.helpers import _enable_smooth_scroll
        self.track_table = QTableWidget(0, 8)
        _enable_smooth_scroll(self.track_table)
        self.track_table.setHorizontalHeaderLabels(
            ["订单号", "性质", "目标主机", "出纸方式", "状态", "金额", "备注", "操作"])
        self.track_table.verticalHeader().setVisible(False)
        self.track_table.verticalHeader().setDefaultSectionSize(34)
        th = self.track_table.horizontalHeader()
        th.setSectionResizeMode(0, QHeaderView.ResizeToContents)
        th.setSectionResizeMode(2, QHeaderView.Stretch)
        th.setSectionResizeMode(6, QHeaderView.Stretch)
        self.track_table.setEditTriggers(QAbstractItemView.NoEditTriggers)
        self.track_table.setSelectionBehavior(QAbstractItemView.SelectRows)
        v.addWidget(self.track_table, 1)
        return page

    # ---------------- 视图与情景切换 ----------------
    def _switch_page(self, idx: int):
        idx = 1 if idx else 0
        self.stack.setCurrentIndex(idx)
        self.btn_nav_new.setChecked(idx == 0)
        self.btn_nav_track.setChecked(idx == 1)
        self.btn_submit.setVisible(idx == 0)
        if idx == 1:
            self.btn_goto_track.setVisible(False)
            self._refresh_tracker_now()

    def _apply_scenario(self, mode: str, init: bool = False):
        self._scenario = "standard" if mode == "standard" else "host"
        is_std = self._scenario == "standard"
        self.btn_mode_host.setChecked(not is_std)
        self.btn_mode_std.setChecked(is_std)
        self.card_std_opts.setVisible(is_std)

        if not init:
            # 切到「标准云端订单」默认选中「接单（计入营收）」；切回「直发主机」不强覆盖用户的性质选择
            if is_std:
                self.rb_kind_receive.setChecked(True)
        self._update_auto_hint()
        self._refresh_submit_button()
        self._refresh_fee()
        self._refresh_hints()

    def _on_kind_changed(self):
        is_rev = self.rb_kind_receive.isChecked()
        if is_rev:
            self.lbl_hint.setText("标准接单：计入云端收益记录与收支对账（归属为本机绑定成员）。")
        else:
            self.lbl_hint.setText("内部自打：不计入营收，纸张与耗材照常进台账。")
        self._refresh_fee()

    def _on_auto_changed(self):
        self._update_auto_hint()
        self._refresh_submit_button()
        self._refresh_hints()

    def _update_auto_hint(self):
        if self.chk_auto.isChecked():
            self.lbl_auto_hint.setText("自动出纸：订单到达目标主机后自动开始打印，无需主机端点击。")
        else:
            self.lbl_auto_hint.setText("推入主机队列：订单发送到小型主机后停留在其标签页，由主机端人工控制出纸与翻纸。")

    def _refresh_submit_button(self):
        if self._scenario == "standard":
            self.btn_submit.setText("☁ 提交标准云端订单")
        elif self.chk_auto.isChecked() or self._mode() != "now":
            self.btn_submit.setText("☁ 提交并由主机自动出纸")
        else:
            self.btn_submit.setText("☁ 推入目标主机队列")

    def _on_service_changed(self):
        self.cmb_delivery_loc.setEnabled(self.chk_delivery.isChecked() and self.cmb_delivery_loc.count() > 0)
        self._refresh_fee()

    def _populate_service_options(self):
        p = self._pricing or {}
        self.cmb_delivery_loc.blockSignals(True)
        self.cmb_delivery_loc.clear()
        locs = list(p.get("delivery_locations") or [])
        pcts = p.get("delivery_percentages") or {}
        for loc in locs:
            pct = float(pcts.get(loc, 0) or 0)
            lbl = "%s（+%g%%）" % (loc, pct) if pct > 0 else "%s（免费）" % loc
            self.cmb_delivery_loc.addItem(lbl, loc)
        self.cmb_delivery_loc.setEnabled(self.chk_delivery.isChecked() and self.cmb_delivery_loc.count() > 0)
        self.cmb_delivery_loc.blockSignals(False)

        self.cmb_urgency.blockSignals(True)
        self.cmb_urgency.clear()
        levels = list(p.get("urgency_levels") or ["低", "中", "高"])
        uprices = p.get("urgency_prices") or {}
        for lv in levels:
            up = float(uprices.get(lv, 0) or 0)
            lbl = "%s（+¥%.2f）" % (lv, up) if up > 0 else "%s（免费）" % lv
            self.cmb_urgency.addItem(lbl, lv)
        self.cmb_urgency.blockSignals(False)

        cp = float(p.get("cover_page_price", 0.10) or 0.10)
        self.chk_cover.setText("首页封面（+¥%.2f）" % cp)

    # ---------------- 服务器 / 设备 / 定价 ----------------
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
        self.lbl_owner.setText("归属：%s" % (self._owner_name or "未绑定"))

        pr = payload.get("pricing")
        if isinstance(pr, dict) and pr:
            self._pricing.update(pr)
            self._populate_service_options()

        self._populate_devices()
        self._tick_server_clock()
        if not self._clock_timer.isActive():
            self._clock_timer.start()
        self._refresh_countdown_label()
        self._refresh_fee()
        self._refresh_hints()

    def _current_server_now(self):
        base = getattr(self, "_server_base", None)
        if base is None:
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
            text += "　偏差 %+ds" % self._server_offset
        self.lbl_server.setText(text)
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
        self.rb_at.setEnabled(False)
        if self.rb_at.isChecked():
            self.rb_now.setChecked(True)
        self._populate_devices()
        self._refresh_hints()

    def _last_target_id(self) -> str:
        try:
            return str(QSettings("HNPrint", "Publisher").value("last_target_client_id", "") or "")
        except Exception:
            return ""

    def _save_last_target_id(self, cid: str):
        try:
            QSettings("HNPrint", "Publisher").setValue("last_target_client_id", str(cid or ""))
        except Exception:
            pass

    def _populate_devices(self):
        self.cmb_target.blockSignals(True)
        self.cmb_target.clear()
        self.cmb_target.addItem("任意在线接单设备（仅立即单）", "")
        for d in self._devices:
            cid = d.get("client_id") or ""
            label = d.get("label") or d.get("device_name") or cid
            is_self = (cid == self.client_id)
            flags = ["本机"] if is_self else []
            flags.append("在线" if d.get("online") else "离线")
            if d.get("order_paused"):
                flags.append("⏸ 已暂停")
            if d.get("duplex") == "none":
                flags.append("仅单面")
            elif d.get("auto_duplex") is False:
                flags.append("🖐 手动双面")
            if int(d.get("sched_proto") or 0) >= 1:
                flags.append("⏱ 定时")
            self.cmb_target.addItem("%s（%s）" % (label, " · ".join(flags)), cid)

        # 智能默认目标：1) 上次记住的常用主机 → 2) 首台在线的非本机主机 → 3) 首台非本机主机 → 4) 首台设备
        saved = self._last_target_id()
        idx = 0
        if saved:
            for i in range(1, self.cmb_target.count()):
                if self.cmb_target.itemData(i) == saved:
                    idx = i
                    break
        if idx == 0:
            for i, d in enumerate(self._devices, start=1):
                if d.get("client_id") != self.client_id and d.get("online") and not d.get("order_paused"):
                    idx = i
                    break
        if idx == 0:
            for i, d in enumerate(self._devices, start=1):
                if d.get("client_id") != self.client_id:
                    idx = i
                    break
        if idx == 0 and self.cmb_target.count() > 1:
            idx = 1
        self.cmb_target.setCurrentIndex(idx)
        self.cmb_target.blockSignals(False)

    def _on_target_changed(self):
        cid = self.cmb_target.currentData() or ""
        if cid:
            self._save_last_target_id(cid)
        self._refresh_hints()

    def _selected_device(self):
        cid = self.cmb_target.currentData()
        for d in self._devices:
            if d.get("client_id") == cid:
                return d
        return None

    # ---------------- 文件列表 ----------------
    def _add_files(self, files):
        for f in files:
            self._append_file_row(dict(f))
        self._refresh_file_count()
        self._refresh_fee()

    def _append_file_row(self, f):
        self.table.blockSignals(True)
        try:
            r = self.table.rowCount()
            self.table.insertRow(r)
            path = str(f.get("path") or "")
            name = os.path.basename(path or str(f.get("file") or ""))
            pages = int(f.get("page_count") or 0)
            if pages <= 0 and path:
                pages = probe_local_pages(path)
                f["page_count"] = pages

            item_name = QTableWidgetItem(f.get("file") or name)
            item_name.setData(Qt.UserRole, f)
            item_name.setFlags(item_name.flags() & ~Qt.ItemIsEditable)
            item_name.setToolTip(path or name)
            self.table.setItem(r, 0, item_name)

            item_pages = QTableWidgetItem(str(pages) if pages > 0 else "—")
            item_pages.setData(Qt.UserRole, pages)
            item_pages.setFlags(item_pages.flags() & ~Qt.ItemIsEditable)
            item_pages.setTextAlignment(Qt.AlignCenter)
            self.table.setItem(r, 1, item_pages)

            item_copies = QTableWidgetItem(str(max(1, int(f.get("copies") or 1))))
            item_copies.setTextAlignment(Qt.AlignCenter)
            self.table.setItem(r, 2, item_copies)

            # 硬规矩 1：1 页文件强制单面
            dup_val = "off" if pages == 1 else (str(f.get("duplex") or "on"))
            cmb = QComboBox()
            cmb.addItem("双面", "on")
            cmb.addItem("单面", "off")
            cmb.setCurrentIndex(0 if dup_val == "on" else 1)
            if pages == 1:
                cmb.setEnabled(False)
                cmb.setToolTip("1 页文件自动单面")
            cmb.currentIndexChanged.connect(self._on_file_option_changed)
            self.table.setCellWidget(r, 3, cmb)

            if self.table.columnCount() > 4:
                item_range = QTableWidgetItem(str(f.get("page_range") or ""))
                item_range.setToolTip("留空为全部页；示例：1-5, 8")
                self.table.setItem(r, 4, item_range)

            if self.table.columnCount() > 5:
                cmb_adv = QComboBox()
                for lbl, sp, bte in _ADV_OPTIONS:
                    cmb_adv.addItem(lbl, (sp, bte))
                has_sp = bool(str(f.get("simplex_pages") or "").strip())
                has_bte = bool(int(f.get("blank_tail_exclude") or 0))
                adv_idx = 3 if (has_sp and has_bte) else (1 if has_sp else (2 if has_bte else 0))
                cmb_adv.setCurrentIndex(adv_idx)
                cmb_adv.currentIndexChanged.connect(self._on_file_option_changed)
                self.table.setCellWidget(r, 5, cmb_adv)
        finally:
            self.table.blockSignals(False)

    def _on_table_item_changed(self, _item):
        self._refresh_fee()
        self._refresh_hints()

    def _on_file_option_changed(self):
        self._refresh_fee()
        self._refresh_hints()

    def _batch_set_duplex(self, val: str):
        for r in range(self.table.rowCount()):
            cmb = self.table.cellWidget(r, 3)
            if isinstance(cmb, QComboBox) and cmb.isEnabled():
                cmb.setCurrentIndex(0 if val == "on" else 1)
        self._refresh_fee()
        self._refresh_hints()

    def _on_add_clicked(self):
        paths, _ = QFileDialog.getOpenFileNames(self, "选择要提交的文件", "", "所有文件 (*.*)")
        if paths:
            self._add_paths(paths)

    def _row_path_keys(self):
        keys = set()
        for r in range(self.table.rowCount()):
            item = self.table.item(r, 0)
            data = item.data(Qt.UserRole) if item is not None else None
            path = str((data or {}).get("path") or "")
            if path:
                keys.add(path_key(path))
        return keys

    def _add_paths(self, paths):
        """把本地路径加进文件表（拖放与「＋ 添加文件…」共用）。"""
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
        if hasattr(self, "lbl_fee_summary"):
            self._refresh_fee()
        if hasattr(self, "lbl_warn"):
            self._refresh_hints()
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
        QMessageBox.information(self, "添加文件", "\n".join(notes))

    def _on_drag_active(self, active):
        if active:
            self.table.setStyleSheet(DROP_HIGHLIGHT_QSS)
            self.lbl_count.setText("松开鼠标即可添加文件")
        else:
            self.table.setStyleSheet("")
            self._refresh_file_count()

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
        self._refresh_fee()
        self._refresh_hints()

    def _move_selected(self, delta):
        rows = sorted({i.row() for i in self.table.selectedIndexes()})
        if len(rows) != 1:
            return
        r = rows[0]
        nr = r + delta
        if nr < 0 or nr >= self.table.rowCount():
            return
        self.table.blockSignals(True)
        try:
            vals = self._snapshot_row(r)
            row_other = self._snapshot_row(nr)
            self._set_row_values(nr, vals)
            self._set_row_values(r, row_other)
            self.table.selectRow(nr)
        finally:
            self.table.blockSignals(False)

    def _snapshot_row(self, r):
        out = []
        for c in range(self.table.columnCount()):
            w = self.table.cellWidget(r, c)
            if isinstance(w, QComboBox):
                out.append(("combo", (w.currentData(), w.isEnabled())))
            else:
                it = self.table.item(r, c)
                out.append(("item", (it.text() if it else "", it.data(Qt.UserRole) if it else None)))
        return out

    def _set_row_values(self, r, vals):
        for c, (kind, val) in enumerate(vals):
            if kind == "combo":
                data_val, enabled = val
                w = self.table.cellWidget(r, c)
                if isinstance(w, QComboBox):
                    idx = w.findData(data_val)
                    w.setCurrentIndex(max(0, idx))
                    w.setEnabled(bool(enabled))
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
        self.lbl_count.setText("%d 个文件" % n if n else "0 个文件（也可把文件拖到这里）")

    def collect_files(self):
        out = []
        for r in range(self.table.rowCount()):
            it0 = self.table.item(r, 0)
            base = dict(it0.data(Qt.UserRole) or {}) if it0 is not None else {}
            base["path"] = base.get("path") or ""
            base["file"] = it0.text() if it0 is not None else ""
            it_p = self.table.item(r, 1)
            p_raw = it_p.data(Qt.UserRole) if it_p is not None else 0
            try:
                pages = int(p_raw) if p_raw is not None else int(it_p.text())
            except (TypeError, ValueError):
                pages = 0
            base["page_count"] = max(0, pages)
            try:
                base["copies"] = max(1, min(999, int(self.table.item(r, 2).text())))
            except (TypeError, ValueError, AttributeError):
                base["copies"] = 1
            cmb = self.table.cellWidget(r, 3)
            dup = cmb.currentData() if isinstance(cmb, QComboBox) else "on"
            # 硬规矩 1：1 页文件提交时生效双面恒为 off
            base["duplex"] = "off" if base["page_count"] == 1 else dup
            if self.table.columnCount() > 4:
                it_r = self.table.item(r, 4)
                base["page_range"] = str(it_r.text() if it_r is not None else "").strip()
            if self.table.columnCount() > 5:
                cmb_a = self.table.cellWidget(r, 5)
                adv = cmb_a.currentData() if isinstance(cmb_a, QComboBox) else ("", 0)
                if isinstance(adv, tuple) and len(adv) == 2:
                    base["simplex_pages"] = adv[0]
                    base["blank_tail_exclude"] = int(adv[1] or 0)
            base["sort_index"] = r
            out.append(base)
        return out

    def _refresh_fee(self):
        if not hasattr(self, "lbl_fee_summary"):
            return
        files = self.collect_files()
        p = self._pricing or {}
        sp = float(p.get("simplex_price", 0.30) or 0.30)
        dp = float(p.get("duplex_price", 0.40) or 0.40)
        tot_pages = 0
        tot_sheets = 0
        base_cost = 0.0
        unknown_cnt = 0
        for f in files:
            pg = int(f.get("page_count") or 0)
            if pg <= 0:
                unknown_cnt += 1
                continue
            ep, sh, cost = _estimate_file_cost(
                pg, f.get("copies") or 1, f.get("duplex") or "on",
                f.get("page_range") or "", f.get("simplex_pages") or "", sp, dp
            )
            tot_pages += ep
            tot_sheets += sh
            base_cost += cost
        base_cost = round(base_cost, 2)

        extra = 0.0
        if self._scenario == "standard":
            if self.chk_delivery.isChecked():
                loc = self.cmb_delivery_loc.currentData() or ""
                pct = float((p.get("delivery_percentages") or {}).get(loc, 0) or 0)
                extra += round(base_cost * pct / 100.0, 2)
            urg = self.cmb_urgency.currentData() or "低"
            extra += float((p.get("urgency_prices") or {}).get(urg, 0) or 0)
            if self.chk_cover.isChecked():
                extra += float(p.get("cover_page_price", 0.10) or 0.10)
        total = round(base_cost + extra, 2)

        sum_txt = "共 %d 页 · %d 张纸" % (tot_pages, tot_sheets)
        if unknown_cnt:
            sum_txt += "（另有 %d 份待测页）" % unknown_cnt
        if extra > 0:
            sum_txt += " · 含附加费 ¥%.2f" % extra
        self.lbl_fee_summary.setText(sum_txt)

        self._fee_total = total
        self._fee_extra = round(extra, 2)
        self._fee_unknown_cnt = unknown_cnt
        self._fee_has_files = bool(files)
        prefix = "≈ " if unknown_cnt else ""
        self.lbl_fee_total.setText("合计: %s¥%.2f" % (prefix, total))
        self._sync_copy_buttons()

    def _fee_fingerprint(self) -> str:
        """当前文件与计费选项指纹：用于判断已提交的单号是否仍对应当前清单。"""
        files = self.collect_files()
        parts = [
            "%s|%s|%s|%s|%s|%s" % (
                f.get("file") or "", f.get("page_count") or 0, f.get("copies") or 1,
                f.get("duplex") or "", f.get("page_range") or "", f.get("simplex_pages") or "",
            )
            for f in files
        ]
        if self._scenario == "standard":
            parts.append("std|%s|%s|%s|%s" % (
                int(self.chk_delivery.isChecked()),
                self.cmb_delivery_loc.currentData() or "",
                self.cmb_urgency.currentData() or "",
                int(self.chk_cover.isChecked()),
            ))
        return "\n".join(parts)

    def _current_order_number(self) -> str:
        order_no, sig = getattr(self, "_last_order_sig", ("", ""))
        if order_no and sig and sig == self._fee_fingerprint():
            return order_no
        return ""

    def _copy_ready(self) -> bool:
        return bool(getattr(self, "_fee_has_files", False)) and int(getattr(self, "_fee_unknown_cnt", 0)) == 0

    def _sync_copy_buttons(self):
        if not hasattr(self, "btn_copy_total"):
            return
        ready = self._copy_ready()
        has_files = bool(getattr(self, "_fee_has_files", False))
        cooling = bool(getattr(self, "_copy_total_timer", None) and self._copy_total_timer.isActive())
        if not ready:
            tip_t = "部分文件页数未确定，暂不可复制价格" if has_files else ""
            tip_d = "部分文件页数未确定，暂不可复制计费明细" if has_files else ""
            self.btn_copy_total.setEnabled(False)
            self.btn_copy_total.setToolTip(tip_t)
            self.btn_copy_detail.setEnabled(False)
            self.btn_copy_detail.setToolTip(tip_d)
        elif not cooling:
            self.btn_copy_total.setEnabled(True)
            self.btn_copy_total.setToolTip("复制合计金额")
            self.btn_copy_detail.setEnabled(True)
            self.btn_copy_detail.setToolTip("复制计费明细")

    def _reset_copy_buttons(self):
        if getattr(self, "_copy_total_timer", None) and self._copy_total_timer.isActive():
            self._copy_total_timer.stop()
        if hasattr(self, "btn_copy_total"):
            self.btn_copy_total.setText("📋 复制")
        if hasattr(self, "btn_copy_detail"):
            self.btn_copy_detail.setText("📋 复制计费明细")
        self._sync_copy_buttons()

    def _on_toggle_detail(self, checked: bool):
        self.btn_copy_detail.setVisible(checked)
        self.btn_detail_toggle.setText("⏶" if checked else "⏷")
        self.btn_detail_toggle.setToolTip("隐藏计费明细" if checked else "展开计费明细")

    def _format_copy_total_text(self) -> str:
        amount = "¥%.2f" % float(getattr(self, "_fee_total", 0.0))
        order_no = self._current_order_number()
        return ("%s — %s" % (order_no, amount)) if order_no else amount

    def _format_copy_detail_text(self) -> str:
        files = self.collect_files()
        if not files:
            return ""
        p = self._pricing or {}
        sp = float(p.get("simplex_price", 0.30) or 0.30)
        dp = float(p.get("duplex_price", 0.40) or 0.40)
        try:
            from printer_config import calc_cost as _calc_cost
        except Exception:
            _calc_cost = None

        lines = []
        order_no = self._current_order_number()
        if order_no:
            lines.append("订单号: %s" % order_no)
            lines.append("-" * 14)
        lines.append("计费明细")
        lines.append("-" * 14)
        base_total = 0.0
        for idx, f in enumerate(files, 1):
            pg = int(f.get("page_count") or 0)
            copies = max(1, int(f.get("copies") or 1))
            prange = str(f.get("page_range") or "").strip()
            spx = str(f.get("simplex_pages") or "").strip()
            eff = _count_pages_in_range(prange, pg)
            eff_dup = "off" if eff <= 1 else ("on" if f.get("duplex") == "on" else "off")
            if _calc_cost is not None and pg > 0:
                cost, formula = _calc_cost(pg, copies, eff_dup, sp, dp, prange, spx)
            else:
                _ep, sh, cost = _estimate_file_cost(pg, copies, eff_dup, prange, spx, sp, dp)
                formula = "%d张" % sh if sh > 0 else ""
            base_total += cost
            lines.append("%d. %s" % (idx, f.get("file") or os.path.basename(f.get("path") or "")))
            lines.append("   %dx %s 范围:%s" % (
                copies, "双面" if eff_dup == "on" else "单面", prange or "全部"
            ))
            if cost > 0:
                lines.append("   %s = ¥%.2f" % (formula, cost))
        extra = float(getattr(self, "_fee_extra", 0.0) or 0.0)
        if extra > 0:
            lines.append("附加服务费: ¥%.2f" % extra)
        lines.append("-" * 14)
        lines.append("💰合计: ¥%.2f" % (round(base_total, 2) + extra))
        return "\n".join(lines)

    def _on_copy_total(self):
        if not self._copy_ready():
            return
        text = self._format_copy_total_text()
        if not text:
            return
        QApplication.clipboard().setText(text)
        self.btn_copy_total.setText("✅ 已复制")
        self.btn_copy_total.setEnabled(False)
        self._copy_total_timer.start(5000)

    def _on_copy_detail(self):
        if not self._copy_ready():
            return
        text = self._format_copy_detail_text()
        if not text:
            return
        QApplication.clipboard().setText(text)
        self.btn_copy_detail.setText("✅ 已复制")
        self.btn_copy_detail.setEnabled(False)
        self._copy_total_timer.start(5000)

    # ---------------- 开始方式 / 预约 ----------------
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
        if scheduled:
            self.chk_auto.setChecked(True)
        self.chk_auto.setEnabled(not scheduled)
        if scheduled and self.cmb_target.currentData() == "" and self.cmb_target.count() > 1:
            self.cmb_target.setCurrentIndex(1)
        self._update_auto_hint()
        self._refresh_submit_button()
        self._refresh_at_label()
        self._refresh_countdown_label()
        self._refresh_hints()

    def _at_day_index(self):
        return max(0, min(AT_MAX_DAYS, self.cmb_day.currentIndex()))

    def _at_datetime(self):
        t = self.time_at.time()
        return at_datetime(self._current_server_now(), self._at_day_index(),
                           t.hour(), t.minute())

    def _refresh_day_options(self, force=False):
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
        self.lbl_countdown.setText(countdown_text(self._current_server_now(), secs))

    def _is_auto_print_intent(self) -> bool:
        if self._mode() != "now":
            return True
        chk = getattr(self, "chk_auto", None)
        if chk is None:
            return True
        return bool(chk.isChecked())

    def _refresh_hints(self):
        d = self._selected_device()
        target = self.cmb_target.currentData() or ""
        mode = self._mode()
        auto_on = self._is_auto_print_intent()
        warns = []
        info = []
        if self._devices_error:
            warns.append("设备列表获取失败：" + self._devices_error)
        if not target and mode != "now":
            warns.append("定时打印必须选择一台目标设备。")
        if not target and mode == "now":
            info.append("未指定具体主机：将交给任一在线接单设备。")
        if d is not None:
            if d.get("order_paused"):
                warns.append("目标设备当前已暂停接单。")
            if not d.get("online"):
                info.append(OFFLINE_HINT)
            if d.get("duplex") == "none":
                info.append("该目标声明仅支持单面出纸。")
            elif d.get("auto_duplex") is False:
                info.append(MANUAL_DUPLEX_HINT)
            if mode != "now" and int(d.get("sched_proto") or 0) < 1:
                warns.append("目标设备版本不支持定时打印，请升级目标设备或改选其他设备。")
            if self._any_duplex():
                if d.get("duplex") == "none":
                    warns.append(ERROR_TEXT["TARGET_NO_DUPLEX"])
                elif d.get("auto_duplex") is False and auto_on:
                    warns.append("目标设备为手动双面：自动出纸模式下不能无人翻纸；如需发往主机人工翻纸，请取消勾选「目标主机自动出纸」。")
        self.lbl_target.setText(("　".join(info)) if info else "")
        self.lbl_warn.setText(("　".join(warns)) if warns else "")

    def _any_duplex(self):
        return any(f.get("duplex") == "on" for f in self.collect_files())

    # ---------------- 校验 / 提交 ----------------
    def validate_submission(self):
        """返回错误文案列表（空 = 可提交）。不发网络请求，纯本地判据。"""
        errors = []
        if not getattr(self.config, "cloud_enabled", False):
            errors.append("云端未连接：请先在 文件 → 云端… 连接服务器。")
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
        auto_on = self._is_auto_print_intent()
        if mode != "now" and not target:
            errors.append(ERROR_TEXT["TARGET_REQUIRED"])
        if target:
            d = self._selected_device()
            if d is None:
                errors.append(ERROR_TEXT["TARGET_NOT_CLAIMING"])
            else:
                if not d.get("is_active", d.get("claiming", True)):
                    errors.append(ERROR_TEXT["TARGET_NOT_CLAIMING"])
                if d.get("order_paused"):
                    errors.append(ERROR_TEXT["TARGET_PAUSED"])
                if mode != "now" and int(d.get("sched_proto") or 0) < 1:
                    errors.append(ERROR_TEXT["TARGET_NO_SCHEDULE"])
                has_duplex = any(f.get("duplex") == "on" for f in files)
                # 无人站点声明 duplex='none' 或 自动出纸模式 + 非自动双面 → 拦住；
                # 推入小型 Windows 主机人工控制出纸（auto_print=0）时放行手动双面！
                if has_duplex and (d.get("duplex") == "none" or (d.get("auto_duplex") is False and auto_on)):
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

    def _build_submit_options(self) -> dict:
        mode = self._mode()
        auto_print = 1 if mode != "now" else (1 if self.chk_auto.isChecked() else 0)
        is_admin_print = 0 if self.rb_kind_receive.isChecked() else 1
        opts = {
            "target_client_id": self.cmb_target.currentData() or "",
            "mode": mode,
            "auto_print": auto_print,
            "is_admin_print": is_admin_print,
            "countdown_seconds": self._countdown_seconds() if mode == "countdown" else 0,
            "scheduled_at": (self._at_datetime().strftime("%Y-%m-%d %H:%M:%S")
                             if mode == "at" else ""),
            "retention_mode": (self.cmb_retention.currentData() or "server")
                              if self._scenario == "standard" else "server",
            "remark": self.txt_remark.text().strip()[:100],
        }
        if self._scenario == "standard":
            p = self._pricing or {}
            if self.chk_delivery.isChecked():
                loc = self.cmb_delivery_loc.currentData() or ""
                opts["delivery_enabled"] = 1
                opts["delivery_location"] = loc
                opts["delivery_percentage"] = float((p.get("delivery_percentages") or {}).get(loc, 0) or 0)
            urg = self.cmb_urgency.currentData() or "低"
            opts["urgency"] = urg
            opts["urgency_price"] = float((p.get("urgency_prices") or {}).get(urg, 0) or 0)
            if self.chk_cover.isChecked():
                opts["cover_page"] = 1
                opts["cover_page_price"] = float(p.get("cover_page_price", 0.10) or 0.10)
            if p.get("pickup_address"):
                opts["pickup_address"] = str(p.get("pickup_address") or "")
        return opts

    def _on_submit(self):
        errors = self.validate_submission()
        if errors:
            QMessageBox.warning(self, "无法提交", "\n".join(errors))
            return
        if self._submit_worker is not None and self._submit_worker.isRunning():
            QMessageBox.information(self, "提交中", "上一次提交还在进行，请稍候。")
            return
        files = self.collect_files()
        options = self._build_submit_options()
        sid, _key = self.store.create_submission(files, options)
        w = SubmitWorker(self.client, self.store, sid, self)
        w.progress.connect(self._on_progress)
        w.submitted.connect(self._on_submitted)
        w.failed.connect(self._on_submit_failed)
        self._submit_worker = w
        self._workers.append(w)
        self.btn_submit.setEnabled(False)
        self.btn_goto_track.setVisible(False)
        self.lbl_note.setText("正在上传文件并提交订单，请稍候…")
        w.start()

    def _on_progress(self, message):
        self.lbl_note.setText(message)

    def _on_submitted(self, sid, order_id):
        self.btn_submit.setEnabled(True)
        self.btn_goto_track.setVisible(True)
        order_no = ""
        try:
            sub = self.store.get_submission(sid) or {}
            order_no = str(sub.get("order_number") or "").strip()
        except Exception:
            order_no = ""
        if order_no:
            self._last_order_sig = (order_no, self._fee_fingerprint())
        self.lbl_note.setText("提交成功：订单 #%s 已发往目标主机，可切到「已提交追踪」实时查看。" % order_id)
        self._refresh_hints()
        self._refresh_tracker_now()
        QTimer.singleShot(600, self._resume_unfinished)

    def _on_submit_failed(self, sid, message):
        self.btn_submit.setEnabled(True)
        self.lbl_note.setText("提交失败：%s" % message)
        QMessageBox.warning(self, "提交失败", message)
        QTimer.singleShot(600, self._resume_unfinished)

    def _resume_unfinished(self):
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

    # ---------------- 内置追踪页 ----------------
    def _start_tracker_poll(self):
        if self._poll_worker is not None:
            return
        w = PollWorker(self.client, self.store, hidden_getter=lambda: not self.isVisible(), parent=self)
        w.orders_ready.connect(self._on_tracked_orders)
        w.error.connect(self._on_track_error)
        self._poll_worker = w
        self._workers.append(w)
        w.start()

    def _refresh_tracker_now(self):
        try:
            data = self.client.list_orders()
            self._on_tracked_orders(data.get("orders") or [])
        except Exception:
            pass

    def _on_tracked_orders(self, orders):
        self._tracked_orders = list(orders or [])
        active_set = {"scheduled", "downloading", "waiting", "queued", "accepted", "printing"}
        active_cnt = sum(1 for o in self._tracked_orders if o.get("status") in active_set)
        self.btn_nav_track.setText(
            "📋 已提交追踪 (%d)" % active_cnt if active_cnt > 0 else "📋 已提交追踪"
        )
        self._render_tracked_orders()

    def _render_tracked_orders(self):
        filt = self.cmb_track_filter.currentData() or "all"
        active_set = {"scheduled", "downloading", "waiting", "queued", "accepted", "printing"}
        rows = []
        for o in self._tracked_orders:
            st = str(o.get("status") or "")
            if filt == "active" and st not in active_set:
                continue
            if filt == "done" and st in active_set:
                continue
            rows.append(o)

        self.track_table.setRowCount(len(rows))
        for r, o in enumerate(rows):
            status = str(o.get("status") or "")
            mode_k = o.get("schedule_mode") or "now"
            auto_p = int(o.get("auto_print") or 0)
            way = _TRACK_MODE_TEXT.get(mode_k, "立即")
            if mode_k == "now":
                way += " · 自动出纸" if auto_p else " · 主机人工控"
            elif o.get("scheduled_at"):
                way += " " + str(o.get("scheduled_at"))[5:16]

            kind_txt = "内部自打" if o.get("is_admin_print") else "接单(营收)"
            tgt_txt = o.get("target_label") or o.get("received_label") or o.get("target_client_id") or "任意主机"
            st_txt = _TRACK_STATUS_TEXT.get(status, status)
            if o.get("status_reason"):
                st_txt += "（%s）" % o.get("status_reason")

            self._set_track_cell(r, 0, o.get("order_number") or "#%s" % o.get("order_id"))
            self._set_track_cell(r, 1, kind_txt)
            self._set_track_cell(r, 2, tgt_txt)
            self._set_track_cell(r, 3, way)
            self._set_track_cell(r, 4, st_txt)
            self._set_track_cell(r, 5, "¥%.2f" % float(o.get("total_price") or 0))
            self._set_track_cell(r, 6, o.get("remark") or "—")

            btn = QPushButton("取消")
            btn.setEnabled(status in ("scheduled", "downloading", "waiting", "queued",
                                      "accepted", "printing", "timeout"))
            btn.clicked.connect(lambda _=False, oid=o.get("order_id"), st=status:
                                self._on_cancel_order(oid, st))
            self.track_table.setCellWidget(r, 7, btn)

        self.lbl_track_tip.setText("共 %d 条记录（筛选后 %d 条）；本机发出的订单均在此实时追踪。"
                                   % (len(self._tracked_orders), len(rows)))

    def _set_track_cell(self, r, c, text):
        it = QTableWidgetItem(str(text))
        it.setFlags(it.flags() & ~Qt.ItemIsEditable)
        self.track_table.setItem(r, c, it)

    def _on_cancel_order(self, order_id, status):
        if not order_id:
            return
        q = "确认取消订单 #%s？" % order_id
        if status == "printing":
            q += "\n\n目标主机可能已经开始打印：取消不一定能阻止出纸。"
        if QMessageBox.question(self, "取消订单", q) != QMessageBox.Yes:
            return
        w = _CancelOrderWorker(self.client, order_id, self)
        w.done.connect(self._on_cancel_done)
        self._workers.append(w)
        w.start()

    def _on_cancel_done(self, ok, message):
        if not ok:
            QMessageBox.warning(self, "取消失败", message or "未知错误")
        else:
            self._refresh_tracker_now()

    def _on_track_error(self, message):
        self.lbl_track_tip.setText("追踪同步失败：%s" % message)

    def _open_tracker(self):
        """兼容旧调用入口：直接切换到内置追踪标签页。"""
        self._switch_page(1)

    def closeEvent(self, event):
        try:
            self._clock_timer.stop()
        except Exception:
            pass
        for w in list(self._workers):
            try:
                if w.isRunning():
                    w.stop()
                    w.wait(2500)
            except Exception:
                pass
        super().closeEvent(event)
