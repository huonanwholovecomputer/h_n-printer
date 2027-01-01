# -*- coding: utf-8 -*-
"""「我提交的云端订单」追踪窗（非模态）。

只读 `/api/publisher/orders`（本机提交的内部单），后台线程轮询，2s/10s/60s 自适应。
取消在未出纸前可用；printing 时二次确认（纸可能已经出来）。
"""
from __future__ import annotations

from PySide6.QtCore import QThread, Qt, Signal
from PySide6.QtWidgets import (
    QAbstractItemView, QDialog, QHBoxLayout, QHeaderView, QLabel, QMessageBox, QPushButton,
    QTableWidget, QTableWidgetItem, QVBoxLayout,
)

from publisher_client import PublisherError
from publisher_worker import PollWorker
from window_state_guard import allow_maximize

STATUS_TEXT = {
    "scheduled": "等待下发文件",
    "downloading": "目标设备下载中",
    "waiting": "等待定时开始",
    "queued": "排队等待目标设备",
    "accepted": "已接单，准备打印",
    "printing": "打印中",
    "sent": "已完成",
    "failed": "失败",
    "timeout": "超时",
    "canceled": "已取消",
    "rejected": "已打回",
    "abandoned": "操作员放弃",
}
MODE_TEXT = {"now": "立即", "at": "指定时间", "countdown": "倒计时"}


class _CancelWorker(QThread):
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


class PublisherTrackerWindow(QDialog):
    def __init__(self, parent, client, store):
        super().__init__(parent)
        self.setWindowTitle("☁ 我提交的云端订单")
        self.resize(1060, 520)
        self.setMinimumSize(820, 380)
        self.setModal(False)
        allow_maximize(self)
        self.client = client
        self.store = store
        self._orders = []
        self._cancel_workers = []
        self._poll = PollWorker(client, store, hidden_getter=lambda: not self.isVisible())
        self._poll.orders_ready.connect(self._on_orders)
        self._poll.error.connect(self._on_error)
        self._poll.start()
        self._build_ui()

    def _build_ui(self):
        root = QVBoxLayout(self)
        self.lbl_tip = QLabel("只列出本机提交的内部单；到点/离线排队均不会自动改派设备。")
        self.lbl_tip.setWordWrap(True)
        root.addWidget(self.lbl_tip)

        from ui.helpers import _enable_smooth_scroll
        self.table = QTableWidget(0, 7)
        _enable_smooth_scroll(self.table)
        self.table.setHorizontalHeaderLabels(
            ["订单号", "目标设备", "开始方式", "预计开始", "状态", "金额", "操作"])
        self.table.horizontalHeader().setSectionResizeMode(0, QHeaderView.ResizeToContents)
        self.table.horizontalHeader().setSectionResizeMode(1, QHeaderView.Stretch)
        self.table.setEditTriggers(QAbstractItemView.NoEditTriggers)
        self.table.setSelectionBehavior(QAbstractItemView.SelectRows)
        root.addWidget(self.table)

        row = QHBoxLayout()
        btn_refresh = QPushButton("刷新")
        btn_refresh.clicked.connect(self._refresh_now)
        row.addWidget(btn_refresh)
        row.addStretch(1)
        btn_close = QPushButton("关闭")
        btn_close.clicked.connect(self.hide)
        row.addWidget(btn_close)
        root.addLayout(row)

    def _refresh_now(self):
        self._kick_poll()

    def _kick_poll(self):
        if not self._poll.isRunning():
            self._poll.start()

    def _on_orders(self, orders):
        self._orders = list(orders or [])
        self.table.setRowCount(len(self._orders))
        for r, o in enumerate(self._orders):
            status = str(o.get("status") or "")
            at = o.get("scheduled_at") or ""
            self._set(r, 0, o.get("order_number") or "#%s" % o.get("order_id"))
            self._set(r, 1, o.get("target_client_id") or "任意")
            self._set(r, 2, MODE_TEXT.get(o.get("schedule_mode") or "now", "立即"))
            self._set(r, 3, at or "—")
            self._set(r, 4, STATUS_TEXT.get(status, status) + (
                ("（%s）" % o.get("status_reason")) if o.get("status_reason") else ""))
            self._set(r, 5, "¥%.2f" % float(o.get("total_price") or 0))
            btn = QPushButton("取消")
            btn.setEnabled(status in ("scheduled", "downloading", "waiting", "queued",
                                      "accepted", "printing", "timeout"))
            btn.clicked.connect(lambda _=False, oid=o.get("order_id"), st=status:
                                self._on_cancel(oid, st))
            self.table.setCellWidget(r, 6, btn)
        self.lbl_tip.setText("共 %d 条；只列出本机提交的内部单。" % len(self._orders))

    def _set(self, r, c, text):
        it = QTableWidgetItem(str(text))
        it.setFlags(it.flags() & ~Qt.ItemIsEditable)
        self.table.setItem(r, c, it)

    def _on_cancel(self, order_id, status):
        if not order_id:
            return
        q = "确认取消订单 #%s？" % order_id
        if status == "printing":
            q += "\n\n目标设备可能已经开始打印：取消不一定能阻止出纸。"
        if QMessageBox.question(self, "取消订单", q) != QMessageBox.Yes:
            return
        w = _CancelWorker(self.client, order_id, self)
        w.done.connect(self._on_cancel_done)
        self._cancel_workers.append(w)
        w.start()

    def _on_cancel_done(self, ok, message):
        if not ok:
            QMessageBox.warning(self, "取消失败", message or "未知错误")

    def _on_error(self, message):
        self.lbl_tip.setText("轮询失败：%s" % message)

    def closeEvent(self, event):
        self._poll.stop()
        self._poll.wait(2000)
        super().closeEvent(event)
