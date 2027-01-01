# -*- coding: utf-8 -*-
"""云端弹窗：云端任务列表窗口 / 离线未同步订单窗口。

2026-12-22 单文件巨石拆分：自 gui.py 纯搬运。对外类名 / 行为不变。
依赖解析：gui.py 自定义的模块级名字 / 本地模块导入 / 测试会 monkeypatch 的名字通过 ``_GUI.<name>``
在调用时动态读取，保证测试 monkeypatch 与运行时重赋值语义等价；标准库与 PySide6 常规控件按需直接 import。
"""
from __future__ import annotations

import time
from PySide6.QtCore import Signal, Qt
from PySide6.QtGui import QColor
from PySide6.QtWidgets import QWidget, QVBoxLayout, QHBoxLayout, QTableWidget, QTableWidgetItem, QHeaderView, QLabel, QSpinBox, QPushButton, QDialog, QAbstractItemView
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

class CloudTaskListWindow(QDialog):
    """统一的云端任务列表窗口，按订单分组管理待确认的云端打印任务。
    非模态，支持批量操作、取消响应和自动关闭。"""

    # 信号：emit 订单中所有任务的列表
    order_accepted = Signal(list)   # list[CloudTask] — 用户确认添加某订单
    order_rejected = Signal(list)   # list[CloudTask] — 用户打回某订单

    def __init__(self, parent=None):
        super().__init__(parent)
        self.setWindowTitle("☁ 云端任务列表")
        self.resize(1020, 660)
        self.setMinimumSize(940, 480)
        self.setModal(False)
        allow_maximize(self)
        self.setAttribute(Qt.WA_DeleteOnClose, False)

        # order_id → {"order_number": str, "tasks": [CloudTask], "status": str, "canceled_at": float|None}
        self._pending_orders: dict[int, dict] = {}
        self._auto_close_seconds = 300
        self._auto_close_timer = _GUI.QTimer(self)
        self._auto_close_timer.setSingleShot(True)
        self._auto_close_timer.timeout.connect(self._on_auto_close)

        self._cancel_remove_timer = _GUI.QTimer(self)
        self._cancel_remove_timer.setInterval(1000)
        self._cancel_remove_timer.timeout.connect(self._check_canceled_expiry)

        self._setup_ui()

    def _setup_ui(self):
        layout = QVBoxLayout(self)
        layout.setSpacing(8)
        layout.setContentsMargins(12, 10, 12, 10)

        # ── 自动关闭设置行 ──
        auto_row = QHBoxLayout()
        auto_row.addWidget(QLabel("自动关闭：待确认任务清空后"))
        self._auto_minutes = QSpinBox()
        _GUI._disable_spin_wheel(self._auto_minutes)
        _GUI._hide_spin_buttons(self._auto_minutes)  # 与主界面输入框一致：隐藏加减箭头
        self._auto_minutes.setRange(0, 60)
        self._auto_minutes.setValue(5)
        self._auto_minutes.setSuffix(" 分钟")
        self._auto_minutes.setFixedWidth(100)
        self._auto_minutes.valueChanged.connect(self._on_auto_close_changed)
        auto_row.addWidget(self._auto_minutes)
        self._auto_seconds = QSpinBox()
        _GUI._disable_spin_wheel(self._auto_seconds)
        _GUI._hide_spin_buttons(self._auto_seconds)  # 与主界面输入框一致：隐藏加减箭头
        self._auto_seconds.setRange(0, 59)
        self._auto_seconds.setValue(0)
        self._auto_seconds.setSuffix(" 秒")
        self._auto_seconds.setFixedWidth(80)
        self._auto_seconds.valueChanged.connect(self._on_auto_close_changed)
        auto_row.addWidget(self._auto_seconds)
        auto_row.addWidget(QLabel("后自动关闭"))
        auto_row.addStretch()
        self._countdown_label = QLabel("")
        self._countdown_label.setObjectName("countdownLabel")
        self._countdown_label.setAlignment(Qt.AlignRight | Qt.AlignVCenter)
        auto_row.addWidget(self._countdown_label)
        layout.addLayout(auto_row)

        # 倒计时刷新定时器（每 1 秒更新右侧剩余时间）
        self._countdown_timer = _GUI.QTimer(self)
        self._countdown_timer.setInterval(1000)
        self._countdown_timer.timeout.connect(self._update_countdown)

        # ── 表格：订单号 | 文件数 | 总页数 | 成员 | 来源 | 备注 | 状态 | 操作 ──
        from PySide6.QtWidgets import QTableWidget as _QTW, QTableWidgetItem as _QTWI
        self._table = _QTW()
        self._table.setColumnCount(8)
        self._table.setHorizontalHeaderLabels(
            ["订单号", "文件数", "总页数", "成员", "来源", "备注", "状态", "操作"])
        self._table.setSelectionBehavior(QAbstractItemView.SelectRows)
        self._table.setSelectionMode(QAbstractItemView.SingleSelection)
        self._table.setEditTriggers(QAbstractItemView.NoEditTriggers)
        self._table.verticalHeader().setVisible(False)
        self._table.verticalHeader().setDefaultSectionSize(38)
        hh = self._table.horizontalHeader()
        hh.setSectionResizeMode(0, QHeaderView.ResizeToContents)
        hh.setSectionResizeMode(1, QHeaderView.ResizeToContents)
        hh.setSectionResizeMode(2, QHeaderView.ResizeToContents)
        hh.setSectionResizeMode(3, QHeaderView.ResizeToContents)
        hh.setSectionResizeMode(4, QHeaderView.ResizeToContents)
        hh.setSectionResizeMode(5, QHeaderView.Stretch)   # 备注列自适应撑开
        hh.setSectionResizeMode(6, QHeaderView.ResizeToContents)
        hh.setSectionResizeMode(7, QHeaderView.ResizeToContents)
        layout.addWidget(self._table, 1)

        # ── 按钮行 ──
        btn_row = QHBoxLayout()
        btn_row.setSpacing(8)

        self._accept_all_btn = QPushButton("📥 全部添加到新标签页")
        self._accept_all_btn.clicked.connect(self._on_accept_all)
        btn_row.addWidget(self._accept_all_btn)

        self._reject_all_btn = QPushButton("↩ 全部打回")
        self._reject_all_btn.setObjectName("cloudRejectBtn")
        self._reject_all_btn.clicked.connect(self._on_reject_all)
        btn_row.addWidget(self._reject_all_btn)

        btn_row.addStretch()

        close_btn = QPushButton("关闭")
        close_btn.clicked.connect(self._on_close)
        btn_row.addWidget(close_btn)
        # ★ 2026-11-16：「📥 全部添加到新标签页」「↩ 全部打回」都不是默认按钮。
        #   旧场景：回车先在确认框里点了「是」，随即又把窗口里这个按钮点掉 ——
        #   两下回车就把一整批订单建了标签页 / 打回。见 safe_confirm.py。
        _GUI.safe_confirm.defuse_dialog_buttons(
            self._accept_all_btn, self._reject_all_btn, close_btn)

        layout.addLayout(btn_row)

    def showEvent(self, ev):
        # 焦点落窗口本身、不落按钮：回车/空格不替操作员批量添加或打回。
        super().showEvent(ev)
        _GUI.safe_confirm.focus_dialog_not_button(self)

    # ── 公共 API ──

    def add_task(self, task: _GUI.CloudTask):
        """添加一个待确认的云端任务，按订单分组。"""
        oid = task.order_id or task.task_id  # 无 order_id 时按 task_id 自分组
        if oid not in self._pending_orders:
            self._pending_orders[oid] = {
                "order_number": task.order_number or f"#{oid}",
                "tasks": [],
                "status": "pending",
                "canceled_at": None,
            }
        entry = self._pending_orders[oid]
        # 去重
        if any(t.task_id == task.task_id for t in entry["tasks"]):
            return
        entry["tasks"].append(task)
        if entry["status"] != "canceled":
            entry["status"] = "pending"
        self._cancel_auto_close()
        self._rebuild_table()
        if not self.isVisible():
            self.show()
            self._cancel_remove_timer.start()

    def mark_canceled(self, order_id: int, task_ids: list[int]):
        """标记指定订单为已取消（响应 F6 取消推送）。"""
        if order_id in self._pending_orders:
            entry = self._pending_orders[order_id]
            if entry["status"] == "pending":
                entry["status"] = "canceled"
                entry["canceled_at"] = time.time()
        self._rebuild_table()
        self._check_auto_close()

    def _rebuild_table(self):
        """刷新表格：按订单分组显示。"""
        from PySide6.QtWidgets import QTableWidgetItem as _QTWI
        self._table.setRowCount(0)
        for oid, entry in self._pending_orders.items():
            tasks = entry["tasks"]
            status = entry["status"]
            file_count = len(tasks)
            total_pages = sum(getattr(t, 'page_count', 0) or 0 for t in tasks) * sum(max(1, t.copies) for t in tasks) if tasks else 0
            # 简化：总页数暂不计算（CloudTask无page_count），显示文件数即可
            total_cost = 0  # 后续可从任务详情获取

            row = self._table.rowCount()
            self._table.insertRow(row)

            # 订单号
            self._table.setItem(row, 0, _QTWI(entry["order_number"]))

            # 文件数
            self._table.setItem(row, 1, _QTWI(str(file_count)))

            # 总页数（暂无精确数据，显示 "—"）
            self._table.setItem(row, 2, _QTWI("—"))

            # 成员（顾客订单 = 下单用户绑定的成员名；管理员自行打印 = 归属人）
            first_task = tasks[0] if tasks else None
            member = ""
            if first_task is not None:
                member = (getattr(first_task, 'bound_owner_name', '') or ''
                          or getattr(first_task, 'owner_name', '') or '')
            self._table.setItem(row, 3, _QTWI(member or "—"))

            # 来源（wechat/app/local）
            src = (getattr(first_task, 'source', '') or '') if first_task is not None else ''
            src_text = {"wechat": "小程序", "app": "APP", "local": "本地"}.get(src, src or "—")
            self._table.setItem(row, 4, _QTWI(src_text))

            # 备注（截断显示，悬停显示全文）
            remark = (getattr(first_task, 'remark', '') or '').strip() if first_task is not None else ""
            if remark:
                remark_item = _QTWI(remark if len(remark) <= 16 else remark[:16] + "…")
                remark_item.setToolTip(remark)
            else:
                remark_item = _QTWI("—")
            self._table.setItem(row, 5, remark_item)

            # 状态
            status_text = {"pending": "待确认", "canceled": "已取消", "accepted": "已添加", "rejected": "已打回"}
            status_item = _QTWI(status_text.get(status, status))
            if status == "canceled":
                status_item.setForeground(QColor("#999"))
            self._table.setItem(row, 6, status_item)

            # 操作按钮
            if status == "pending":
                btn_widget = QWidget()
                btn_layout = QHBoxLayout(btn_widget)
                btn_layout.setContentsMargins(0, 0, 0, 0)
                btn_layout.setSpacing(4)

                accept_btn = QPushButton("📥 添加")
                accept_btn.setFixedSize(70, 26)
                accept_btn.setStyleSheet("font-size:11px; padding:0;")
                accept_btn.clicked.connect(lambda checked=False, ts=tasks: self._on_accept_order(ts))
                btn_layout.addWidget(accept_btn)

                reject_btn = QPushButton("↩ 打回")
                reject_btn.setFixedSize(70, 26)
                reject_btn.setStyleSheet("font-size:11px; padding:0;")
                reject_btn.clicked.connect(lambda checked=False, ts=tasks: self._on_reject_order(ts))
                btn_layout.addWidget(reject_btn)

                self._table.setCellWidget(row, 7, btn_widget)
            elif status == "canceled":
                info_btn = QPushButton("✕ 已取消")
                info_btn.setFixedSize(80, 26)
                info_btn.setStyleSheet("font-size:11px; padding:0;")
                info_btn.setEnabled(False)
                self._table.setCellWidget(row, 7, info_btn)
            else:
                self._table.setItem(row, 7, _QTWI("—"))

        has_pending = any(e["status"] == "pending" for e in self._pending_orders.values())
        self._accept_all_btn.setEnabled(has_pending)
        self._reject_all_btn.setEnabled(has_pending)

    # ── 单订单操作 ──

    def _on_accept_order(self, tasks: list):
        """确认添加某订单的全部文件 → 直接从列表移除（用户已接管，无需保留「已添加」行）。"""
        oid = tasks[0].order_id or tasks[0].task_id
        self._pending_orders.pop(oid, None)
        self.order_accepted.emit(tasks)
        self._rebuild_table()
        self._check_auto_close()

    def _on_reject_order(self, tasks: list):
        """打回某订单的全部文件 → 直接从列表移除。"""
        oid = tasks[0].order_id or tasks[0].task_id
        self._pending_orders.pop(oid, None)
        self.order_rejected.emit(tasks)
        self._rebuild_table()
        self._check_auto_close()

    # ── 批量操作 ──

    def _on_accept_all(self):
        pending_orders = [(oid, e) for oid, e in self._pending_orders.items() if e["status"] == "pending"]
        if not pending_orders:
            return
        reply = _GUI.QMessageBox.question(
            self, "全部添加", f"将为 {len(pending_orders)} 个订单各创建一个新标签页，确定吗？",
            _GUI.QMessageBox.Yes | _GUI.QMessageBox.No, _GUI.QMessageBox.No,
        )
        if reply != _GUI.QMessageBox.Yes:
            return
        for oid, entry in pending_orders:
            self._pending_orders.pop(oid, None)
            self.order_accepted.emit(entry["tasks"])
        self._rebuild_table()
        self._check_auto_close()

    def _on_reject_all(self):
        pending_orders = [(oid, e) for oid, e in self._pending_orders.items() if e["status"] == "pending"]
        if not pending_orders:
            return
        reply = _GUI.QMessageBox.question(
            self, "全部打回", f"将打回 {len(pending_orders)} 个待确认订单，确定吗？",
            _GUI.QMessageBox.Yes | _GUI.QMessageBox.No, _GUI.QMessageBox.No,
        )
        if reply != _GUI.QMessageBox.Yes:
            return
        for oid, entry in pending_orders:
            self._pending_orders.pop(oid, None)
            self.order_rejected.emit(entry["tasks"])
        self._rebuild_table()
        self._check_auto_close()

    # ── 自动关闭 ──

    def _on_auto_close_changed(self):
        self._auto_close_seconds = self._auto_minutes.value() * 60 + self._auto_seconds.value()

    def _update_countdown(self):
        """每 1 秒刷新右侧倒计时文本（读取自动关闭定时器剩余时间）。"""
        remaining_ms = self._auto_close_timer.remainingTime()
        if remaining_ms < 0:
            self._countdown_timer.stop()
            self._countdown_label.setText("")
            return
        total = (remaining_ms + 999) // 1000  # 向上取整，避免闪现 00:00
        if total <= 0:
            self._countdown_timer.stop()
            self._countdown_label.setText("")
            return
        mm, ss = divmod(total, 60)
        self._countdown_label.setText(f"剩余 {mm:02d}:{ss:02d}")

    def _start_auto_close(self):
        """启动自动关闭倒计时（含右侧剩余时间显示）。"""
        self._auto_close_timer.start(self._auto_close_seconds * 1000)
        self._countdown_timer.start()
        self._update_countdown()

    def _check_auto_close(self):
        has_pending = any(e["status"] == "pending" for e in self._pending_orders.values())
        all_done = not has_pending and len(self._pending_orders) > 0
        if all_done:
            if not self._auto_close_timer.isActive():
                self._start_auto_close()
        else:
            self._cancel_auto_close()

    def _cancel_auto_close(self):
        # 只要还有待确认订单就无条件停掉倒计时并清空文字，
        # 否则手动关闭窗口后再来新订单时旧倒计时会残留。
        self._auto_close_timer.stop()
        self._countdown_timer.stop()
        self._countdown_label.setText("")
        self._pending_orders = {
            oid: e for oid, e in self._pending_orders.items()
            if e["status"] == "pending"
        }
        if not self._pending_orders:
            self._start_auto_close()

    def _on_auto_close(self):
        self._countdown_timer.stop()
        self._countdown_label.setText("")
        if not any(e["status"] == "pending" for e in self._pending_orders.values()):
            self._cancel_remove_timer.stop()
            self.hide()

    def _check_canceled_expiry(self):
        now = time.time()
        changed = False
        for oid, entry in list(self._pending_orders.items()):
            if entry["status"] == "canceled" and entry["canceled_at"]:
                if now - entry["canceled_at"] > 5:
                    del self._pending_orders[oid]
                    changed = True
        if changed:
            self._rebuild_table()
            self._check_auto_close()

    # ── 关闭 ──

    def _on_close(self):
        pending_orders = [(oid, e) for oid, e in self._pending_orders.items() if e["status"] == "pending"]
        if pending_orders:
            reply = _GUI.QMessageBox.question(
                self, "关闭窗口",
                f"还有 {len(pending_orders)} 个未确认的订单，关闭将全部打回。\n确定关闭吗？",
                _GUI.QMessageBox.Yes | _GUI.QMessageBox.No, _GUI.QMessageBox.No,
            )
            if reply != _GUI.QMessageBox.Yes:
                return
            for oid, entry in pending_orders:
                entry["status"] = "rejected"
                self.order_rejected.emit(entry["tasks"])
        self._cancel_remove_timer.stop()
        self._auto_close_timer.stop()
        self._countdown_timer.stop()
        self._countdown_label.setText("")
        self.hide()

    def closeEvent(self, event):
        self._on_close()
        event.ignore()


class OfflineOrdersDialog(QDialog):
    """「离线未同步订单」窗口：列出本地离线库里 `synced=0` 的订单，并提供手动重试。

    为什么需要它（S1-09 现场问题）：离线期间打的单只写在本地 `offline_orders` 表里，
    云端**没有**这张单 —— 结算页自然看不到、金额也不会入账。旧实现只有一条日志、且
    重试 5 次后该行会被**永久跳过**，等于订单静默消失。现在：
      · 状态列明确写「⏳ 离线未同步 / ⚠ 云端拒收」，**绝不**显示成「已完成」；
      · 永不放弃重试（指数退避），也可在这里点「重试上传」立刻再来一次；
      · 表格下方给出"还差几张单没上云"的总结与最近失败原因。
    """

    retry_requested = Signal(str)   # 订单号（空串 = 全部）

    def __init__(self, parent=None):
        super().__init__(parent)
        self.setWindowTitle("📴 离线未同步订单")
        self.resize(880, 540)
        self.setMinimumSize(720, 420)
        allow_maximize(self)
        self._rows: list[dict] = []

        root = QVBoxLayout(self)
        self._hint = QLabel(
            "下列订单只存在本机，云端还没有它们（结算页也就看不到）。"
            "联网后会自动补报（失败按 1.5× 指数退避，永不放弃）；也可以现在就手动重试。")
        self._hint.setWordWrap(True)
        root.addWidget(self._hint)

        self._table = QTableWidget(0, 5)
        _GUI._enable_smooth_scroll(self._table)
        self._table.setHorizontalHeaderLabels(["订单号", "创建时间", "金额", "状态", "最近失败原因"])
        self._table.setSelectionBehavior(QAbstractItemView.SelectRows)
        self._table.setEditTriggers(QAbstractItemView.NoEditTriggers)
        self._table.verticalHeader().setVisible(False)
        hdr = self._table.horizontalHeader()
        hdr.setSectionResizeMode(0, QHeaderView.ResizeToContents)
        hdr.setSectionResizeMode(1, QHeaderView.ResizeToContents)
        hdr.setSectionResizeMode(2, QHeaderView.ResizeToContents)
        hdr.setSectionResizeMode(3, QHeaderView.ResizeToContents)
        hdr.setSectionResizeMode(4, QHeaderView.Stretch)
        root.addWidget(self._table, 1)
        self._table.itemSelectionChanged.connect(self._on_selection_changed)

        self._summary = QLabel("")
        root.addWidget(self._summary)

        btns = QHBoxLayout()
        self._retry_selected_btn = QPushButton("🔄 重试选中")
        self._retry_selected_btn.clicked.connect(self._on_retry_selected)
        self._retry_all_btn = QPushButton("🔄 全部重试")
        self._retry_all_btn.clicked.connect(lambda: self.retry_requested.emit(""))
        refresh_btn = QPushButton("刷新")
        refresh_btn.clicked.connect(self.reload)
        close_btn = QPushButton("关闭")
        close_btn.clicked.connect(self.close)
        btns.addWidget(self._retry_selected_btn)
        btns.addWidget(self._retry_all_btn)
        btns.addStretch(1)
        btns.addWidget(refresh_btn)
        btns.addWidget(close_btn)
        root.addLayout(btns)
        # ★ 2026-11-16：「🔄 重试选中」「🔄 全部重试」都不是默认按钮 —— 它们会真的
        #   重新投单打印。见 safe_confirm.py。
        _GUI.safe_confirm.defuse_dialog_buttons(
            self._retry_selected_btn, self._retry_all_btn, refresh_btn, close_btn)

    def showEvent(self, ev):
        # 焦点落窗口本身、不落按钮：回车/空格不替操作员重试投单。
        super().showEvent(ev)
        _GUI.safe_confirm.focus_dialog_not_button(self)

    # ── 数据 ──

    @staticmethod
    def status_text(row: dict) -> str:
        """状态列文案（**不许**把未同步单写成「已完成」）。"""
        st = str(row.get("status") or "")
        retries = int(row.get("retry_count") or 0)
        if st == "rejected":
            return "⚠ 云端拒收（需处理）"
        if retries > 0:
            return f"⏳ 离线未同步（已重试 {retries} 次）"
        return "⏳ 离线未同步"

    def set_rows(self, rows: list[dict]):
        """填充表格（rows 来自 OfflineSync.list_unsynced_orders）。"""
        self._rows = list(rows or [])
        self._table.setRowCount(len(self._rows))
        for i, r in enumerate(self._rows):
            vals = [
                str(r.get("order_number") or ""),
                str(r.get("created_at") or ""),
                f"¥{float(r.get('total_price') or 0):.2f}",
                self.status_text(r),
                str(r.get("last_error") or ""),
            ]
            for col, v in enumerate(vals):
                self._table.setItem(i, col, QTableWidgetItem(v))
        n = len(self._rows)
        if n == 0:
            self._summary.setText("✅ 没有离线未同步订单（本地库里的订单都已上报云端）")
        else:
            rejected = sum(1 for r in self._rows if str(r.get("status") or "") == "rejected")
            extra = f"，其中 {rejected} 条被云端拒收（需人工处理）" if rejected else ""
            self._summary.setText(f"共 {n} 条离线未同步订单{extra}（云端尚未入账）")
        self._retry_all_btn.setEnabled(n > 0)
        self._retry_selected_btn.setEnabled(False)

    def reload(self):
        """从本地库重新读一遍（窗口打开期间/手动点刷新时用）。"""
        sync = getattr(self, "_offline_sync", None)
        if sync is None:
            self.set_rows([])
            return
        try:
            self.set_rows(sync.list_unsynced_orders())
        except Exception as e:
            _GUI.logger.warning(f"读取离线未同步订单失败: {e}")
            self.set_rows([])

    def set_offline_sync(self, sync):
        self._offline_sync = sync

    # ── 交互 ──

    def _on_selection_changed(self):
        row = self._table.currentRow()
        self._retry_selected_btn.setEnabled(0 <= row < len(self._rows))

    def _on_retry_selected(self):
        row = self._table.currentRow()
        if row < 0 or row >= len(self._rows):
            return
        num = str(self._rows[row].get("order_number") or "")
        if num:
            self.retry_requested.emit(num)


_EXPORT_NAMES = (
    "CloudTaskListWindow",
    "OfflineOrdersDialog",
)
