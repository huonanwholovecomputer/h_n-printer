#!/usr/bin/env python
# -*- coding: utf-8 -*-
"""T3 站点骨架：单 worker 作业编排（方案 S：单面自动 + dry-run）。

一轮 ``run_once`` 的顺序（每一步都可重入）：
1. 启动时强制补发 outbox（上次断网遗留的事件，按 seq FIFO）；
2. 把上次崩溃遗留的非终态批次标记 ``aborted`` —— 按设计 §6.5，**不自动重打**；
3. HTTP 拉单；
4. 逐单：派生/读取 batch_id → 账本去重 → 渲染 dry-run PDF → 单事务
   「批次 DONE + print_success 入 outbox」→ 立即补发；
5. 收尾再补发一次（尊重 1/3/6s 退避）。

硬约束：T3 只做 dry-run。``config.dry_run=False`` 时 runner 拒绝任何批次，
不会 import spooler / PySide6，也不会碰真实打印机。

T3 假设（缺细节取最小自洽）：
- 服务端任务没有 ``batch_id`` 时，用 ``uuid5(NAMESPACE_URL, station|order|task|指纹)``
  稳定派生，保证同一任务跨轮询/重启得到同一个 batch_id；
- 服务端没有页数时按 1 页渲染，并在账本 note / 日志里写明（不猜真实页数）；
- ``copies`` 只放大 ``expected_sheets``，dry-run PDF 的页数仍等于任务页数；
- 双面任务（duplex=on/auto/manual/long-edge/short-edge）整单跳过并记日志，
  方案 S 不接双面单。
"""
from __future__ import annotations

import logging
import time
import uuid
from dataclasses import dataclass, field
from typing import Any, Callable, Mapping, Sequence

try:  # 作为 ``local_print_tool.station`` 包导入
    from . import protocol as P
    from .cloud_link import CloudError, CloudLink, FlushResult
    from .config import StationConfig
    from .ledger import BatchRecord, Ledger, LedgerError
    from .printer_dryrun import render_batch
except ImportError:  # pragma: no cover - 兼容直接以目录形态加载
    import protocol as P  # type: ignore[no-redef]
    from cloud_link import CloudError, CloudLink, FlushResult  # type: ignore[no-redef]
    from config import StationConfig  # type: ignore[no-redef]
    from ledger import BatchRecord, Ledger, LedgerError  # type: ignore[no-redef]
    from printer_dryrun import render_batch  # type: ignore[no-redef]

__all__ = [
    "IncomingTask",
    "OrderOutcome",
    "RunSummary",
    "StationRunner",
    "derive_batch_id",
]

LOG = logging.getLogger("hn_station.runner")

_DUPLEX_UNSUPPORTED = {
    "on",
    "true",
    "1",
    "auto",
    "manual",
    "long-edge",
    "short-edge",
    "long_edge",
    "short_edge",
    "duplex",
}


def _as_int(value: Any, default: int = 0) -> int:
    if isinstance(value, bool):
        return default
    if isinstance(value, int):
        return value
    if isinstance(value, float) and value.is_integer():
        return int(value)
    if isinstance(value, str) and value.strip().lstrip("+-").isdigit():
        try:
            return int(value.strip())
        except ValueError:
            return default
    return default


def _task_id_for_report(task_id: str) -> int | str:
    if task_id.lstrip("+-").isdigit():
        return int(task_id)
    return task_id


def derive_batch_id(
    station_id: str, order_id: str, task_id: str, fingerprint: str = ""
) -> str:
    """无服务端 batch_id 时的稳定派生；同输入必同输出。"""
    P.validate_station_id(station_id)
    seed = "hn-station|%s|%s|%s|%s" % (
        station_id,
        str(order_id),
        str(task_id),
        str(fingerprint),
    )
    batch_id = str(uuid.uuid5(uuid.NAMESPACE_URL, seed))
    P.validate_batch_id(batch_id)
    return batch_id


@dataclass(frozen=True)
class IncomingTask:
    batch_id: str
    task_id: str
    order_id: str
    pages: int
    copies: int
    duplex: str
    file_name: str
    download_url: str
    fingerprint: str
    raw: Mapping[str, Any] = field(repr=False, default_factory=dict)

    @property
    def expected_sheets(self) -> int:
        return max(1, self.pages) * max(1, self.copies)

    @property
    def supports_simplex(self) -> bool:
        return self.duplex.strip().lower() not in _DUPLEX_UNSUPPORTED

    @classmethod
    def from_order(cls, order: Mapping[str, Any], station_id: str) -> "IncomingTask":
        options = order.get("options")
        if not isinstance(options, Mapping):
            options = {}

        raw_task_id = order.get("task_id")
        if raw_task_id in (None, ""):
            raw_task_id = order.get("id")
        if raw_task_id in (None, ""):
            raw_task_id = order.get("order_id")
        task_id = str(raw_task_id if raw_task_id is not None else "")

        order_id = str(
            order.get("order_id")
            or order.get("order_number")
            or order.get("id")
            or task_id
            or ""
        )
        fingerprint = str(
            order.get("source_md5")
            or order.get("file_id")
            or order.get("download_url")
            or order.get("file")
            or ""
        )

        provided = order.get("batch_id")
        if isinstance(provided, str) and P.is_valid_batch_id(provided):
            batch_id = provided
        else:
            batch_id = derive_batch_id(station_id, order_id, task_id, fingerprint)

        pages = _as_int(
            order.get("page_count")
            or order.get("pages")
            or order.get("total_pages"),
            0,
        )
        copies = _as_int(order.get("copies") or options.get("copies"), 1)
        if copies <= 0:
            copies = 1
        copies = min(copies, 100)
        duplex = str(
            order.get("duplex") or options.get("duplex") or "off"
        ).strip().lower()
        file_name = str(order.get("file_name") or order.get("file") or "")
        download_url = str(order.get("download_url") or "")
        return cls(
            batch_id=batch_id,
            task_id=task_id,
            order_id=order_id,
            pages=max(1, pages),
            copies=copies,
            duplex=duplex,
            file_name=file_name,
            download_url=download_url,
            fingerprint=fingerprint,
            raw=dict(order),
        )


@dataclass(frozen=True)
class OrderOutcome:
    batch_id: str
    action: str
    detail: str = ""
    reported: bool = False


@dataclass
class RunSummary:
    polled: int = 0
    printed: int = 0
    skipped: int = 0
    repaired: int = 0
    failed: int = 0
    reports_sent: int = 0
    reports_pending: int = 0
    pull_error: str = ""
    outcomes: list[OrderOutcome] = field(default_factory=list)

    def as_dict(self) -> dict[str, Any]:
        return {
            "polled": self.polled,
            "printed": self.printed,
            "skipped": self.skipped,
            "repaired": self.repaired,
            "failed": self.failed,
            "reports_sent": self.reports_sent,
            "reports_pending": self.reports_pending,
            "pull_error": self.pull_error,
            "outcomes": [
                {
                    "batch_id": item.batch_id,
                    "action": item.action,
                    "detail": item.detail,
                    "reported": item.reported,
                }
                for item in self.outcomes
            ],
        }


class StationRunner:
    """单 worker；同一进程内顺序处理，不并发。"""

    def __init__(
        self,
        config: StationConfig,
        ledger: Ledger,
        cloud: CloudLink,
        *,
        sleep: Callable[[float], None] = time.sleep,
        renderer: Callable[[Ledger, str, StationConfig, int], Any] | None = None,
    ) -> None:
        self.config = config
        self.ledger = ledger
        self.cloud = cloud
        self._sleep = sleep
        self._renderer = renderer
        self._recovered = False
        self._startup_flushed = False

    # ------------------------------------------------------------------ 一轮
    def run_once(self, *, flush_force: bool = True) -> RunSummary:
        summary = RunSummary()
        if not self.config.dry_run:
            raise RuntimeError("T3 站点骨架只支持 dry_run=True；拒绝接真机")
        self.config.ensure_dirs()
        self._recover_unfinished_once()

        flush = self.cloud.flush_outbox(force=flush_force)
        summary.reports_sent += flush.sent
        summary.reports_pending = flush.pending
        if flush.last_error:
            LOG.warning("启动补发失败：%s", flush.last_error)

        try:
            result = self.cloud.pull()
        except CloudError as exc:
            summary.pull_error = str(exc)
            LOG.warning("拉单失败：%s", exc)
            return summary

        summary.polled = len(result.orders)
        if not result.take_orders:
            LOG.warning("云端 take_orders=false，本轮不领单")
            return summary

        for order in result.orders:
            try:
                task = IncomingTask.from_order(order, self.config.station_id)
            except (P.ProtocolError, ValueError, TypeError) as exc:
                summary.failed += 1
                summary.outcomes.append(
                    OrderOutcome(batch_id="", action="invalid", detail=str(exc))
                )
                LOG.error("任务字段非法：%s（%r）", exc, order)
                continue
            outcome = self._process_task(task)
            summary.outcomes.append(outcome)
            if outcome.action == "printed":
                summary.printed += 1
            elif outcome.action in ("skip", "unsupported"):
                summary.skipped += 1
            elif outcome.action == "repaired":
                summary.repaired += 1
            elif outcome.action == "failed":
                summary.failed += 1

        tail = self.cloud.flush_outbox(force=False)
        summary.reports_sent += tail.sent
        summary.reports_pending = tail.pending
        return summary

    def run_forever(
        self,
        *,
        stop_event: Any | None = None,
        max_rounds: int | None = None,
    ) -> int:
        """轮询；返回完成轮数。``stop_event`` 只需有 ``is_set()/wait(sec)``。"""
        state = P.RetryState(P.PULL_BACKOFF)
        rounds = 0
        while True:
            if stop_event is not None and stop_event.is_set():
                break
            summary = self.run_once(flush_force=not self._startup_flushed)
            self._startup_flushed = True
            rounds += 1
            if summary.pull_error:
                wait = state.record_failure()
                if wait is None:
                    wait = float(P.PULL_BACKOFF.max_delay or 180.0)
            else:
                state.reset()
                wait = float(self.config.poll_interval_seconds)
            if max_rounds is not None and rounds >= max_rounds:
                break
            if stop_event is not None:
                stop_event.wait(max(0.05, wait))
            else:
                self._sleep(max(0.05, wait))
        return rounds

    # ------------------------------------------------------------------ 恢复
    def _recover_unfinished_once(self) -> None:
        if self._recovered:
            return
        self._recovered = True
        for record in self.ledger.unfinished_batches():
            reason = (
                "重启恢复：批次停在 %s，按设计 §6.5 不自动重打，标记 aborted 等人工"
                % record.stage
            )
            try:
                self.ledger.mark_aborted(record.batch_id, reason)
            except LedgerError as exc:  # pragma: no cover - 账本异常时保持原状
                LOG.error("恢复批次 %s 失败：%s", record.batch_id, exc)
            else:
                LOG.warning("恢复：%s -> aborted（原状态 %s）", record.batch_id, record.stage)

    # ------------------------------------------------------------------ 单批
    def _process_task(self, task: IncomingTask) -> OrderOutcome:
        record = self.ledger.get_batch(task.batch_id)

        if record is not None:
            if self.ledger.is_printed(task.batch_id):
                return self._handle_done(record, task)
            if record.stage == P.BatchStage.ABORTED:
                return OrderOutcome(
                    batch_id=task.batch_id,
                    action="skip",
                    detail="账本 aborted，不自动重打",
                )
            return OrderOutcome(
                batch_id=task.batch_id,
                action="skip",
                detail="账本停在 %s，等人工处理" % record.stage,
            )

        if not task.supports_simplex:
            return OrderOutcome(
                batch_id=task.batch_id,
                action="unsupported",
                detail="方案 S 不接双面单（duplex=%s）" % task.duplex,
            )

        pages = max(1, task.pages)
        note = "T3 dry-run；页数来自任务字段" if task.pages > 0 else "T3 dry-run；页数缺失按 1 页"
        try:
            record, _created = self.ledger.begin_batch(
                task.batch_id,
                order_id=task.order_id,
                task_ids=(task.task_id,),
                expected_sheets=task.expected_sheets,
                page_count=pages,
                note=note,
            )
            if record.stage == P.BatchStage.ABORTED:
                return OrderOutcome(
                    batch_id=task.batch_id,
                    action="skip",
                    detail="账本 aborted，不自动重打",
                )
            if self.ledger.is_printed(task.batch_id):
                return self._handle_done(record, task)
            self.ledger.set_stage(task.batch_id, P.BatchStage.PRINTING_PASS1)
            try:
                path = self._render(task.batch_id, pages)
            except Exception as exc:
                return self._fail(task, "dry-run 渲染失败：%s" % exc)
            success = self._success_message(task, pages)
            self.ledger.finish_success(
                task.batch_id,
                dryrun_path=str(path),
                page_count=pages,
                sheets=task.expected_sheets,
                message=success,
                note=note,
            )
        except LedgerError as exc:
            LOG.error("批次 %s 账本失败：%s", task.batch_id, exc)
            try:
                if self.ledger.get_batch(task.batch_id) is not None:
                    self.ledger.mark_aborted(task.batch_id, "账本失败：%s" % exc)
            except LedgerError:
                pass
            return OrderOutcome(
                batch_id=task.batch_id, action="failed", detail=str(exc)
            )

        flush = self.cloud.flush_outbox(force=False)
        return OrderOutcome(
            batch_id=task.batch_id,
            action="printed",
            detail="dry-run %d 页 -> %s" % (pages, path),
            reported=flush.sent > 0 and flush.pending == 0,
        )

    def _handle_done(self, record: BatchRecord, task: IncomingTask) -> OrderOutcome:
        state = self.ledger.print_success_state(record.batch_id)
        if state == "sent":
            return OrderOutcome(
                batch_id=record.batch_id,
                action="skip",
                detail="账本 DONE 且 print_success 已发送，重启不重复出纸",
            )
        if state == "pending":
            flush = self.cloud.flush_outbox(force=True)
            return OrderOutcome(
                batch_id=record.batch_id,
                action="repaired",
                detail="账本 DONE，补发 print_success（pending）",
                reported=flush.sent > 0 and flush.pending == 0,
            )
        # state == missing：DONE 但回执丢了（只可能来自账本修复），补建一条同批次回执。
        pages = record.page_count or 1
        message = self._success_message(task, pages)
        try:
            self.ledger.enqueue_outbox(message, next_attempt_at=0.0)
        except LedgerError as exc:
            return OrderOutcome(
                batch_id=record.batch_id, action="failed", detail=str(exc)
            )
        flush = self.cloud.flush_outbox(force=True)
        return OrderOutcome(
            batch_id=record.batch_id,
            action="repaired",
            detail="账本 DONE 但缺少 print_success，已补建并补发",
            reported=flush.sent > 0 and flush.pending == 0,
        )

    def _render(self, batch_id: str, pages: int) -> Any:
        if self._renderer is not None:
            return self._renderer(self.ledger, batch_id, self.config, pages)
        path, _created = render_batch(
            self.ledger,
            batch_id,
            data_dir=self.config.data_dir_path,
            page_count=pages,
            title="T3 dry-run",
        )
        return path

    def _fail(self, task: IncomingTask, reason: str) -> OrderOutcome:
        message = P.build_push(
            P.Event.PRINT_FAIL,
            data={
                "task_id": _task_id_for_report(task.task_id),
                "batch_id": task.batch_id,
                "code": "DRYRUN_RENDER_FAILED",
                "message": reason[:300],
            },
            batch_id=task.batch_id,
            station_id=self.config.station_id,
        )
        try:
            self.ledger.finish_aborted(
                task.batch_id, reason, message=message, note="T3 dry-run 渲染失败"
            )
        except LedgerError as exc:
            LOG.error("批次 %s 记录失败：%s", task.batch_id, exc)
            return OrderOutcome(
                batch_id=task.batch_id, action="failed", detail="%s；账本：%s" % (reason, exc)
            )
        flush = self.cloud.flush_outbox(force=False)
        return OrderOutcome(
            batch_id=task.batch_id,
            action="failed",
            detail=reason,
            reported=flush.sent > 0 and flush.pending == 0,
        )

    def _success_message(self, task: IncomingTask, pages: int) -> P.Message:
        return P.build_push(
            P.Event.PRINT_SUCCESS,
            data={
                "task_id": _task_id_for_report(task.task_id),
                "batch_id": task.batch_id,
                "order_id": task.order_id,
                "page_count": int(pages),
                "sheets": task.expected_sheets,
                "dry_run": True,
                "file_name": task.file_name,
            },
            batch_id=task.batch_id,
            station_id=self.config.station_id,
        )
