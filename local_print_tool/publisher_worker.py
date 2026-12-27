# -*- coding: utf-8 -*-
"""后台线程：上传+提交、轮询我提交的订单、拉设备列表。

GUI 线程只负责收集「提交意图」并交给 `SubmitWorker`；网络与 SQLite 都在这些线程里跑，
主窗口不会因为一个大文件上传而卡住。所有信号都由 Qt 排队回主线程。

断点续传（设计文档 §5.3）：
  · `upload_cache` 按 (client_id, md5) 命中 → 文件不重传；
  · 提交超时/5xx → **先按 client_request_id 回查**，查到就接管，查不到才按原键重试；
  · 业务 4xx（文件类型/配额/目标能力等）→ 直接失败，保留文案供用户修改后重试。
"""
from __future__ import annotations

import json
import os
import time

from PySide6.QtCore import QThread, Signal

from publisher_client import PublisherError, md5_file
from publisher_store import (
    STATE_FAILED, STATE_READY, STATE_SUBMITTED, STATE_SUBMITTING, STATE_TRACKING,
    STATE_UPLOADING,
)

MAX_SUBMIT_ATTEMPTS = 5
_RETRY_DELAYS = (2, 5, 10, 30, 30)


class SubmitWorker(QThread):
    """一次提交流程：逐文件上传（缓存命中跳过）→ 建单 → 落 order_id。"""

    progress = Signal(str)
    file_uploaded = Signal(str, str)     # submission_id, path
    submitted = Signal(str, int)         # submission_id, order_id
    failed = Signal(str, str)            # submission_id, message

    def __init__(self, client, store, submission_id, parent=None):
        super().__init__(parent)
        self.client = client
        self.store = store
        self.submission_id = submission_id
        self._stop = False

    def stop(self):
        self._stop = True

    def _fail(self, message):
        try:
            self.store.set_state(self.submission_id, STATE_FAILED, message)
        except Exception:
            pass
        self.failed.emit(self.submission_id, str(message))

    def run(self):
        try:
            self._run()
        except PublisherError as e:
            self._fail(e.message)
        except Exception as e:  # noqa: BLE001
            self._fail(f"提交失败：{e}")

    def _run(self):
        sub = self.store.get_submission(self.submission_id)
        if not sub:
            self._fail("本地提交记录不存在")
            return
        rows = self.store.list_files(self.submission_id)
        if not rows:
            self._fail("没有可提交的文件")
            return

        self.store.set_state(self.submission_id, STATE_UPLOADING)
        payload_opts = {}
        try:
            payload_opts = json.loads(sub.get("payload_json") or "{}")
        except Exception:
            payload_opts = {}
        retention = int(payload_opts.get("retention_hours") or 0)

        for row in rows:
            if self._stop:
                return
            path = row["path"]
            if not os.path.exists(path):
                self.store.set_file_state(self.submission_id, path, "failed",
                                          "文件已不存在，请重新选择")
                self._fail(f"文件已不存在：{os.path.basename(path)}")
                return
            md5 = row["md5"] or md5_file(path)
            size = row["size"] or os.path.getsize(path)
            cached = self.store.cache_get(self.client.client_id, md5)
            if cached and cached.get("file_id"):
                self.store.set_file_state(self.submission_id, path, "uploaded",
                                          file_id=cached["file_id"], md5=md5, size=size)
                self.progress.emit(f"复用已上传：{os.path.basename(path)}")
                self.file_uploaded.emit(self.submission_id, path)
                continue
            self.progress.emit(f"正在上传：{os.path.basename(path)}")
            resp = self.client.upload(path, os.path.basename(path),
                                      retention_hours=retention,
                                      target_client_id=sub.get("target_client_id") or "")
            file_id = resp.get("file_id") or ""
            if not file_id:
                raise PublisherError("服务器没有返回 file_id")
            page_count = int(resp.get("page_count") or row.get("page_count") or 0)
            self.store.cache_put(self.client.client_id, md5, file_id, size)
            self.store.set_file_state(self.submission_id, path, "uploaded",
                                      file_id=file_id, md5=md5, size=size,
                                      page_count=page_count)
            self.file_uploaded.emit(self.submission_id, path)

        if self._stop:
            return
        self.store.set_state(self.submission_id, STATE_READY)
        payload = self._build_payload(sub, payload_opts)
        self.store.set_state(self.submission_id, STATE_SUBMITTING)
        self.store.bump_attempts(self.submission_id)

        last_error = None
        for attempt in range(MAX_SUBMIT_ATTEMPTS):
            if self._stop:
                return
            try:
                resp = self.client.create_order(payload)
                break
            except PublisherError as e:
                last_error = e
                # 业务错误（400-499，429 除外）不重试：改参数前重试只会重复失败
                if 400 <= e.status < 500 and e.status != 429:
                    raise
                # 响应丢失/超时/5xx：先按幂等键回查，查到就是服务端已建单 → 直接接管
                adopted = self._try_adopt(sub)
                if adopted:
                    resp = adopted
                    break
                if attempt >= MAX_SUBMIT_ATTEMPTS - 1:
                    raise
                delay = _RETRY_DELAYS[min(attempt, len(_RETRY_DELAYS) - 1)]
                self.progress.emit(f"提交未确认（{last_error.message}），{delay}s 后按原键重试")
                for _ in range(delay * 4):
                    if self._stop:
                        return
                    time.sleep(0.25)
        else:
            raise last_error or PublisherError("提交失败")

        order_id = int(resp.get("order_id") or 0)
        if not order_id:
            raise PublisherError("服务器没有返回 order_id")
        self.store.mark_submitted(self.submission_id, order_id,
                                  resp.get("order_number") or "",
                                  resp.get("scheduled_ts") or 0,
                                  resp.get("server_ts") or 0)
        self.submitted.emit(self.submission_id, order_id)

    def _try_adopt(self, sub):
        """按 client_request_id 回查服务端：查到就返回原单（绝不换键重发）。"""
        try:
            data = self.client.list_orders(client_request_id=sub["client_request_id"])
        except PublisherError:
            return None
        orders = data.get("orders") or []
        return orders[0] if orders else None

    def _build_payload(self, sub, opts):
        files_opt = list(opts.get("files") or [])
        rows = self.store.list_files(self.submission_id)
        files = []
        for idx, row in enumerate(rows):
            fo = files_opt[idx] if idx < len(files_opt) else {}
            name = fo.get("file") or os.path.basename(row["path"])
            files.append({
                "file_id": row["file_id"],
                "file": name,
                "copies": int(fo.get("copies") or 1),
                "page_range": str(fo.get("page_range") or ""),
                "duplex": str(fo.get("duplex") or sub.get("duplex") or "on"),
                "simplex_pages": str(fo.get("simplex_pages") or ""),
                "blank_tail_exclude": 1 if fo.get("blank_tail_exclude") else 0,
                "image_orientation": str(fo.get("image_orientation") or "auto"),
                "sort_index": int(fo.get("sort_index", idx) or 0),
                "bundle_id": str(fo.get("bundle_id") or ""),
                "bundle_label": str(fo.get("bundle_label") or ""),
            })
        payload = {
            "client_request_id": sub["client_request_id"],
            "target_client_id": sub.get("target_client_id") or "",
            "schedule_mode": sub.get("mode") or "now",
            "scheduled_at": sub.get("scheduled_at") or "",
            "countdown_seconds": int(sub.get("countdown_seconds") or 0),
            "auto_print": int(sub.get("auto_print") or 0),
            "duplex": files[0]["duplex"] if files else "on",
            "files": files,
            "remark": str(opts.get("remark") or ""),
            "retention_mode": str(opts.get("retention_mode") or "server"),
        }
        if "is_admin_print" in opts and opts.get("is_admin_print") is not None:
            payload["is_admin_print"] = 1 if int(opts.get("is_admin_print")) else 0
        if opts.get("delivery_enabled"):
            payload["delivery_enabled"] = 1
            payload["delivery_location"] = str(opts.get("delivery_location") or "")
            payload["delivery_percentage"] = float(opts.get("delivery_percentage") or 0.0)
        if opts.get("urgency"):
            payload["urgency"] = str(opts.get("urgency") or "低")
            payload["urgency_price"] = float(opts.get("urgency_price") or 0.0)
        if opts.get("cover_page"):
            payload["cover_page"] = 1
            payload["cover_page_price"] = float(opts.get("cover_page_price") or 0.10)
        if opts.get("pickup_address"):
            payload["pickup_address"] = str(opts.get("pickup_address") or "")
        return payload


class PollWorker(QThread):
    """轮询「我提交的云端订单」；节奏按状态自适应（2s / 10s / 60s）。"""

    orders_ready = Signal(list)
    error = Signal(str)

    def __init__(self, client, store, hidden_getter=None, parent=None):
        super().__init__(parent)
        self.client = client
        self.store = store
        self._hidden_getter = hidden_getter or (lambda: False)
        self._stop = False

    def stop(self):
        self._stop = True

    def _sleep(self, seconds):
        for _ in range(max(1, int(seconds * 4))):
            if self._stop:
                return
            time.sleep(0.25)

    def run(self):
        while not self._stop:
            interval = 10
            try:
                data = self.client.list_orders()
                orders = data.get("orders") or []
                for o in orders:
                    try:
                        self.store.update_status(o.get("order_id"), o.get("status") or "",
                                                 o.get("scheduled_ts"))
                    except Exception:
                        pass
                self.orders_ready.emit(orders)
                active = {"scheduled", "downloading", "waiting", "queued",
                          "accepted", "printing"}
                interval = 2 if any(o.get("status") in active for o in orders) else 12
            except PublisherError as e:
                self.error.emit(e.message)
                interval = 15
            except Exception as e:  # noqa: BLE001
                self.error.emit(str(e))
                interval = 15
            if self._hidden_getter():
                interval = max(interval, 60)
            self._sleep(interval)


class DeviceLoadWorker(QThread):
    """打开对话框时并行取「服务器时间 + 接单设备列表」。"""

    loaded = Signal(dict)
    failed = Signal(str)

    def __init__(self, client, parent=None):
        super().__init__(parent)
        self.client = client

    def run(self):
        try:
            server = self.client.get_time()
        except PublisherError as e:
            self.failed.emit(e.message)
            return
        try:
            devices = self.client.claiming_devices()
        except PublisherError as e:
            # 时间拿到了、设备列表失败：把时间带回去，由 UI 决定是否允许提交
            self.loaded.emit({"server": server, "devices": [], "error": e.message})
            return
        me = None
        try:
            mine = self.client.devices()
            for d in (mine.get("devices") or []):
                if d.get("client_id") == self.client.client_id:
                    me = d
                    break
        except PublisherError:
            me = None
        pricing = None
        try:
            pr = self.client.pricing()
            pricing = pr.get("pricing") if isinstance(pr, dict) else None
            if pricing is None and isinstance(pr, dict) and "simplex_price" in pr:
                pricing = pr
        except PublisherError:
            pricing = None
        self.loaded.emit({"server": server, "devices": devices.get("devices") or [],
                          "me": me, "pricing": pricing})
