#!/usr/bin/env python
# -*- coding: utf-8 -*-
"""站点单 worker 作业编排（方案 S：单面自动；支持 dry-run 与真实打印）。

一轮 ``run_once`` 的顺序（每一步都可重入）：
1. 启动时强制补发 outbox（上次断网遗留的事件，按 seq FIFO）；
2. 把上次崩溃遗留的非终态批次标记 ``aborted`` —— 按设计 §6.5，**不自动重打**；
3. HTTP 拉单；
4. 逐单：派生/读取 batch_id → 账本去重 → 渲染 dry-run PDF → 单事务
   「批次 DONE + print_success 入 outbox」→ 立即补发；
5. 收尾再补发一次（尊重 1/3/6s 退避）。

两条链路严格隔离：
- ``dry_run=True``：保持 T3 行为（最小 PDF 替身，不 import 打印/转换模块）；
- ``dry_run=False``：T4 真机单面打印（下载源文件 → MD5 → 转 PDF → 页数/张数 →
  ``pdf_printer.print_pdf`` → 账本 + print_success/print_fail）。打印/转换模块
  只在真实链路的调用点惰性 import；缺配置或依赖时该任务明确失败，不静默降级成
  dry-run。

T3 假设（缺细节取最小自洽）：
- 服务端任务没有 ``batch_id`` 时，用 ``uuid5(NAMESPACE_URL, station|order|task|指纹)``
  稳定派生，保证同一任务跨轮询/重启得到同一个 batch_id；
- 服务端没有页数时按 1 页渲染，并在账本 note / 日志里写明（不猜真实页数）；
- ``copies`` 只放大 ``expected_sheets``，dry-run PDF 的页数仍等于任务页数；
- 双面任务（duplex=on/auto/manual/long-edge/short-edge）整单跳过并记日志，
  方案 S 不接双面单。
"""
from __future__ import annotations

import hashlib
import logging
import os
import threading
import time
import uuid
from dataclasses import dataclass, field
from pathlib import Path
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

# 站点真实打印接受的源文件扩展名（与 converter.UniversalConverter.CONVERSION_MAP
# 的 doc/pdf/图片/文本集合一致；.html/.htm 已永久移除，不在白名单）。
_REAL_SUFFIXES = frozenset({
    ".pdf", ".doc", ".docx", ".wps", ".rtf", ".xls", ".xlsx", ".et",
    ".ppt", ".pptx", ".txt", ".csv", ".md",
    ".jpg", ".jpeg", ".png", ".bmp", ".gif", ".webp", ".tif", ".tiff",
})
_PARTIAL_PREFIXES = ("[部分出纸]", "[已出纸]")


def _is_partial_message(message: str) -> bool:
    text = str(message or "").strip()
    return text.startswith(_PARTIAL_PREFIXES)


def _safe_suffix(file_name: str) -> str:
    suffix = Path(str(file_name or "")).suffix.lower()
    return suffix if suffix in _REAL_SUFFIXES else ""


class _RealPrintError(RuntimeError):
    """真实打印准备阶段的可分类失败（写进 print_fail 的 code）。"""

    def __init__(self, code: str, message: str) -> None:
        super().__init__(message)
        self.code = str(code or "PREPARE_FAILED")
        self.message = str(message or "")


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
    source_md5: str = ""
    page_range: str = ""
    image_orientation: str = "auto"
    uploader_is_admin: bool = False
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
        page_range = str(
            order.get("page_range") or options.get("page_range") or ""
        )
        image_orientation = str(
            order.get("image_orientation")
            or options.get("image_orientation")
            or "auto"
        ).strip().lower()
        if image_orientation not in ("auto", "portrait", "landscape"):
            image_orientation = "auto"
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
            source_md5=str(order.get("source_md5") or "").strip(),
            page_range=page_range,
            image_orientation=image_orientation,
            uploader_is_admin=order.get("uploader_is_admin") is True,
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
        printer: Any | None = None,
        keepalive_interval: float = 45.0,
    ) -> None:
        self.config = config
        self.ledger = ledger
        self.cloud = cloud
        self._sleep = sleep
        self._renderer = renderer
        # 真实打印后端（测试注入 FakePrinter）；None 时在第一次真打时才构建
        # RealPrinter —— dry-run 路径绝不 import 它。
        self._printer = printer
        self._keepalive_interval = max(0.05, float(keepalive_interval))
        self._state_sent_at: float | None = None
        self._fault_reason = ""
        self._recovered = False
        self._startup_flushed = False

    # ------------------------------------------------------------------ 一轮
    def run_once(self, *, flush_force: bool = True) -> RunSummary:
        summary = RunSummary()
        self.config.ensure_dirs()
        self._touch_alive()
        self._recover_unfinished_once()
        if not self.config.dry_run:
            self._load_fault_flag()
            self._maybe_station_state()
            if self._fault_reason:
                summary.pull_error = "站点处于 fault，已停止领单：%s" % self._fault_reason
                LOG.error("%s（处理完成后删除 %s 并重启任务）",
                          summary.pull_error, self._fault_path)
                return summary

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
            if self._fault_reason:
                # 打印级失败已置 fault：本轮不再处理后续任务（默认一次只领一单）
                break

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
        aborted_ids: list[str] = []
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
                aborted_ids.append(record.batch_id)
        if aborted_ids and not self.config.dry_run:
            # 真机出现「不确定有没有出纸」的遗留批次：除了 batch 本身永不自动重打，
            # 整个站点也要停下来等人工核对纸盘，不能继续领下一单往上叠。
            self._write_fault(
                "重启恢复发现 %d 个未完成批次已 aborted（%s），需人工核对打印机/出纸槽"
                % (len(aborted_ids), ",".join(aborted_ids[:4]))
            )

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

        if not self.config.dry_run:
            return self._process_real_task(task)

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

    # ------------------------------------------------------------------ 真实打印（T4 方案 S）
    @property
    def _fault_path(self) -> Path:
        return self.config.data_dir_path / "FAULT"

    def _touch_alive(self) -> None:
        """给主机状态屏的轻量心跳（不是云端心跳；失败不影响站点）。"""
        try:
            (self.config.data_dir_path / "station.alive").write_text(
                "%.3f\n" % time.time(), encoding="ascii"
            )
        except OSError:
            pass

    def _load_fault_flag(self) -> None:
        previous = self._fault_reason
        try:
            text = self._fault_path.read_text(encoding="utf-8", errors="replace").strip()
        except FileNotFoundError:
            text = ""
        except OSError as exc:
            text = "无法读取 FAULT 标记：%s" % exc
        self._fault_reason = text[:400]
        if previous and not self._fault_reason:
            # 人工清掉了 FAULT：下次心跳立刻把云端站点状态改回 online
            self._state_sent_at = None

    def _write_fault(self, reason: str) -> None:
        """进入站点级 fault：写本地 FAULT 文件（重启后仍停），并停止领新单。

        FAULT 里只写 batch_id/阶段，不写顾客文件名；人工清理打印机并核对出纸槽后
        删除该文件再重启任务，才能恢复领单（ledger 里 aborted 的批次仍不会自动重打）。
        """
        reason = str(reason or "打印级失败，待人工处理")[:400]
        self._fault_reason = reason
        self._state_sent_at = None
        try:
            self.config.data_dir_path.mkdir(parents=True, exist_ok=True)
            tmp = self._fault_path.with_name("FAULT.tmp")
            with open(tmp, "w", encoding="utf-8", newline="\n") as handle:
                handle.write(reason + "\n")
                handle.flush()
                os.fsync(handle.fileno())
            os.replace(tmp, self._fault_path)
            LOG.error("站点进入 fault：%s（处理完打印队列/出纸槽后删除 %s）",
                      reason, self._fault_path)
        except OSError as exc:
            LOG.error("写入 FAULT 标记失败（仍在本进程停领单）：%s", exc)

    def _send_station_state_now(self) -> bool:
        data: dict[str, Any] = {"paused": False}
        if self._fault_reason:
            data = {"paused": True, "reason": self._fault_reason[:200]}
        message = P.build_push(
            P.Event.STATION_STATE,
            data=data,
            station_id=self.config.station_id,
        )
        try:
            self.cloud.send_now(message)
        except Exception as exc:  # noqa: BLE001 —— 心跳失败只记日志，不阻断打印
            LOG.warning("站点状态心跳发送失败：%s", exc)
            return False
        return True

    def _maybe_station_state(self) -> None:
        if self.config.dry_run:
            return
        now = time.monotonic()
        if (
            self._state_sent_at is not None
            and now - self._state_sent_at < float(P.HEARTBEAT_INTERVAL)
        ):
            return
        if self._send_station_state_now():
            self._state_sent_at = now

    def _printer_backend(self) -> Any:
        if self._printer is None:
            try:  # noqa: PLC0415 —— 仅真机路径；兼容脚本直跑（__main__.py）与包导入
                from .printer_real import RealPrinter
            except ImportError:  # pragma: no cover - 部署形态（station 目录直跑）
                from printer_real import RealPrinter  # type: ignore[no-redef]

            self._printer = RealPrinter(self.config.printer_name, self.config.paper)
        return self._printer

    def _process_real_task(self, task: IncomingTask) -> OrderOutcome:
        """方案 S 真机链路：准备（下载/转换）→ 单面打印 → DONE/ABORTED + 回执。"""
        try:
            record, created = self.ledger.begin_batch(
                task.batch_id,
                order_id=task.order_id,
                task_ids=(task.task_id,),
                expected_sheets=0,
                page_count=0,
                note="T4 真实打印：准备中",
            )
        except LedgerError as exc:
            LOG.error("批次 %s 账本登记失败：%s", task.batch_id, exc)
            return OrderOutcome(
                batch_id=task.batch_id, action="failed", detail="账本登记失败：%s" % exc
            )
        if record.stage == P.BatchStage.ABORTED:
            return OrderOutcome(
                batch_id=task.batch_id, action="skip", detail="账本 aborted，不自动重打"
            )
        if self.ledger.is_printed(task.batch_id):
            return self._handle_done(record, task)
        if not created:
            return OrderOutcome(
                batch_id=task.batch_id,
                action="skip",
                detail="账本停在 %s，等人工处理" % record.stage,
            )

        if bool(task.raw.get("cover_page")):
            return self._fail_real(
                task, "UNSUPPORTED_OPTION", "方案 S 暂不支持首页信息页（cover_page=true）"
            )

        try:
            backend = self._printer_backend()
            source_path, suffix, digest = self._download_source(task)
            pdf_path, total_pages, effective_pages, sheets = self._prepare_pdf(
                task, backend, source_path, suffix, digest
            )
            note = "T4 单面：有效 %d 页 × %d 份 = %d 张" % (
                effective_pages,
                task.copies,
                sheets,
            )
            self.ledger.set_plan(
                task.batch_id,
                expected_sheets=sheets,
                page_count=total_pages,
                note=note,
            )
            self.ledger.set_stage(task.batch_id, P.BatchStage.PRINTING_PASS1)
        except _RealPrintError as exc:
            return self._fail_real(task, exc.code, exc.message)
        except LedgerError as exc:
            return self._fail_real(task, "LEDGER_FAILED", "账本登记失败：%s" % exc)
        except Exception as exc:  # noqa: BLE001 —— 准备阶段任何异常都必须显式失败
            return self._fail_real(
                task,
                "PREPARE_FAILED",
                "打印准备失败：%s: %s" % (type(exc).__name__, exc),
            )

        # 从这里开始才可能出纸：失败一律不自动重打。
        try:
            ok, message = self._print_with_keepalive(task, backend, pdf_path)
        except Exception as exc:  # noqa: BLE001
            ok, message = False, "打印调用异常：%s: %s" % (type(exc).__name__, exc)
        if not ok:
            partial = _is_partial_message(message)
            if partial:
                reason = (
                    "打印失败（可能已有部分页面出纸，必须人工核对，禁止自动重打）：%s"
                    % str(message)[:220]
                )
                self._write_fault(
                    "PARTIAL_PRINT 批次 %s：%s" % (task.batch_id, str(message)[:220])
                )
                return self._fail_real(task, "PARTIAL_PRINT", reason)
            self._write_fault(
                "PRINT_FAILED 批次 %s：%s" % (task.batch_id, str(message)[:220])
            )
            return self._fail_real(task, "PRINT_FAILED", "打印失败：%s" % str(message)[:260])

        success = self._success_message(task, total_pages, sheets=sheets, dry_run=False)
        note = "T4 单面：%d 页（有效 %d）× %d 份 = %d 张" % (
            total_pages,
            effective_pages,
            task.copies,
            sheets,
        )
        try:
            self.ledger.finish_success(
                task.batch_id,
                dryrun_path=str(pdf_path),
                page_count=total_pages,
                sheets=sheets,
                message=success,
                note=note,
            )
        except LedgerError as exc:
            # 纸可能已经出来了：绝不能再写 print_fail 诱导云端重打。
            LOG.error("批次 %s 完成写入失败（纸可能已出）：%s", task.batch_id, exc)
            self._write_fault(
                "完成落账失败（纸可能已出）批次 %s：%s" % (task.batch_id, exc)
            )
            try:
                self.ledger.mark_aborted(
                    task.batch_id, "T4 完成落账失败（纸可能已出，禁止自动重打）：%s" % exc
                )
            except LedgerError:
                pass
            return OrderOutcome(
                batch_id=task.batch_id,
                action="failed",
                detail="账本完成写入失败（需人工核对是否已出纸）：%s" % exc,
            )

        flush = self.cloud.flush_outbox(force=False)
        return OrderOutcome(
            batch_id=task.batch_id,
            action="printed",
            detail="真机单面：%d 页（有效 %d）× %d 份 = %d 张 -> %s"
            % (total_pages, effective_pages, task.copies, sheets, pdf_path),
            reported=flush.sent > 0 and flush.pending == 0,
        )

    def _download_source(self, task: IncomingTask) -> tuple[Path, str, str]:
        suffix = _safe_suffix(task.file_name)
        if not suffix:
            raise _RealPrintError(
                "UNSUPPORTED_FILE", "不支持或缺少可打印的文件扩展名（文件未进入下载）"
            )
        expected_md5 = str(task.source_md5 or "").strip().lower()
        if len(expected_md5) != 32 or any(
            ch not in "0123456789abcdef" for ch in expected_md5
        ):
            raise _RealPrintError("MD5_MISSING", "任务缺少合法的 source_md5，拒绝无校验下载")
        try:
            data = self.cloud.download_bytes(task.download_url)
        except Exception as exc:  # noqa: BLE001
            raise _RealPrintError("DOWNLOAD_FAILED", "下载失败：%s" % exc) from exc
        actual_md5 = hashlib.md5(data).hexdigest()
        if actual_md5 != expected_md5:
            raise _RealPrintError(
                "MD5_MISMATCH",
                "文件 MD5 不匹配（期望 %s…，实际 %s…）"
                % (expected_md5[:8], actual_md5[:8]),
            )
        path = self.config.files_dir / (expected_md5 + suffix)
        tmp = path.with_name(path.name + ".part")
        try:
            with open(tmp, "wb") as handle:
                handle.write(data)
                handle.flush()
                os.fsync(handle.fileno())
            os.replace(tmp, path)
        except OSError as exc:
            try:
                os.remove(tmp)
            except OSError:
                pass
            raise _RealPrintError("FILE_WRITE_FAILED", "源文件落盘失败：%s" % exc) from exc
        return path, suffix, expected_md5

    def _prepare_pdf(
        self,
        task: IncomingTask,
        backend: Any,
        source_path: Path,
        suffix: str,
        digest: str,
    ) -> tuple[Path, int, int, int]:
        """把源文件转成 PDF，返回 (pdf_path, 总页数, 生效页数, 预期张数)。"""
        final_pdf = source_path if suffix == ".pdf" else (
            self.config.files_dir / (digest + ".pdf")
        )
        pdf_path = final_pdf
        tmp_pdf = None
        if suffix != ".pdf":
            tmp_pdf = self.config.files_dir / (digest + ".part.pdf")
            try:
                backend.convert(
                    source_path,
                    tmp_pdf,
                    allow_cloud_com=bool(task.uploader_is_admin),
                    image_orientation=task.image_orientation,
                )
            except Exception as exc:  # noqa: BLE001
                try:
                    os.remove(tmp_pdf)
                except OSError:
                    pass
                raise _RealPrintError("CONVERT_FAILED", "转换失败：%s" % exc) from exc
            pdf_path = tmp_pdf

        try:
            total_pages = int(backend.page_count(pdf_path))
            if total_pages <= 0:
                raise _RealPrintError("PDF_INVALID", "PDF 无有效页面（转换产物为空或损坏）")
            indices = backend.page_indices(task.page_range, total_pages)
            if not isinstance(indices, (list, tuple)) or not indices:
                raise _RealPrintError("PAGE_RANGE_EMPTY", "页码范围无有效页")
            valid: set[int] = set()
            for raw in indices:
                if isinstance(raw, bool):
                    continue
                try:
                    idx = int(raw)
                except (TypeError, ValueError):
                    continue
                if 0 <= idx < total_pages:
                    valid.add(idx)
            if not valid:
                raise _RealPrintError("PAGE_RANGE_EMPTY", "页码范围无有效页")
            copies = max(1, min(100, int(task.copies)))
            effective_pages = len(valid)
            sheets = effective_pages * copies
        except _RealPrintError:
            if tmp_pdf is not None:
                try:
                    os.remove(tmp_pdf)
                except OSError:
                    pass
            raise
        except Exception as exc:  # noqa: BLE001
            if tmp_pdf is not None:
                try:
                    os.remove(tmp_pdf)
                except OSError:
                    pass
            raise _RealPrintError("PDF_INVALID", "PDF 页数/页码范围解析失败：%s" % exc) from exc

        if tmp_pdf is not None:
            try:
                os.replace(tmp_pdf, final_pdf)
            except OSError as exc:
                raise _RealPrintError("FILE_WRITE_FAILED", "PDF 落盘失败：%s" % exc) from exc
            pdf_path = final_pdf
        return pdf_path, total_pages, effective_pages, sheets

    def _print_with_keepalive(
        self, task: IncomingTask, backend: Any, pdf_path: Path
    ) -> tuple[bool, str]:
        """打印期间由后台线程每 ~45s 发 print_keepalive + station_state。

        50 页的打印可能超过 5 分钟；不发保活会被云端孤儿回收回 queued 重派。
        心跳失败只记日志，不影响打印（结果仍由 print_pdf 决定）。
        """
        stop = threading.Event()

        def pulse() -> None:
            self._touch_alive()
            try:
                self.cloud.send_now(
                    P.build_push(
                        P.Event.PRINT_KEEPALIVE,
                        data={"task_id": _task_id_for_report(task.task_id)},
                        batch_id=task.batch_id,
                        station_id=self.config.station_id,
                    )
                )
            except Exception as exc:  # noqa: BLE001
                LOG.warning("print_keepalive 发送失败：%s", exc)
            # 同时刷新 stations.last_seen；设备在线心跳由云端在收到站点事件时刷新
            self._send_station_state_now()

        pulse()

        def loop() -> None:
            while not stop.wait(self._keepalive_interval):
                pulse()

        thread = threading.Thread(
            target=loop, daemon=True, name="hn-station-keepalive"
        )
        thread.start()
        try:
            ok, message = backend.print_pdf(
                pdf_path,
                copies=max(1, min(100, int(task.copies))),
                page_range=task.page_range or "",
                orientation=(
                    task.image_orientation
                    if task.image_orientation in ("portrait", "landscape")
                    else ""
                ),
            )
        finally:
            stop.set()
            thread.join(timeout=2.0)
        return bool(ok), str(message or "")

    def _fail_real(self, task: IncomingTask, code: str, reason: str) -> OrderOutcome:
        """真实打印失败统一出口：账本 aborted + print_fail（outbox 同事务）。

        注意：`PARTIAL_PRINT` 也会走到这里，但 code/message 会明说“可能已部分出纸，
        必须人工核对”；本地账本 aborted 永久阻止自动重打同一 batch。
        """
        reason = str(reason or "未知错误")
        code_text = ("%s: %s" % (code, reason))[:180]
        message = P.build_push(
            P.Event.PRINT_FAIL,
            data={
                "task_id": _task_id_for_report(task.task_id),
                "batch_id": task.batch_id,
                "order_id": task.order_id,
                "code": code_text,
                "message": reason[:300],
            },
            batch_id=task.batch_id,
            station_id=self.config.station_id,
        )
        try:
            self.ledger.finish_aborted(
                task.batch_id, reason, message=message, note=code_text
            )
        except LedgerError as exc:
            LOG.error("批次 %s 失败落账失败：%s", task.batch_id, exc)
            return OrderOutcome(
                batch_id=task.batch_id,
                action="failed",
                detail="%s；账本：%s" % (reason[:240], exc),
            )
        flush = self.cloud.flush_outbox(force=False)
        return OrderOutcome(
            batch_id=task.batch_id,
            action="failed",
            detail=reason[:300],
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
        message = self._success_message(
            task,
            pages,
            sheets=(record.counted_sheets or task.expected_sheets)
            if not self.config.dry_run
            else None,
            dry_run=self.config.dry_run,
        )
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

    def _success_message(
        self,
        task: IncomingTask,
        pages: int,
        *,
        sheets: int | None = None,
        dry_run: bool | None = None,
    ) -> P.Message:
        is_dry = self.config.dry_run if dry_run is None else bool(dry_run)
        data: dict[str, Any] = {
            "task_id": _task_id_for_report(task.task_id),
            "batch_id": task.batch_id,
            "order_id": task.order_id,
            "page_count": int(pages),
            "sheets": int(task.expected_sheets if sheets is None else sheets),
            "dry_run": is_dry,
            "file_name": task.file_name,
        }
        if not is_dry:
            # 真实打印附带实际生效配置（station_api 目前只消费 task_id/status/stage，
            # 这些字段留给后续与 app.on_print_success 对齐；不影响现有云端契约）。
            data["copies"] = max(1, min(100, int(task.copies)))
            data["duplex"] = "off"
            data["page_range"] = task.page_range or ""
            data["is_admin_print"] = bool(task.raw.get("is_admin_print", False))
            owner = task.raw.get("owner_name")
            if isinstance(owner, str) and owner.strip():
                data["owner_name"] = owner.strip()
        return P.build_push(
            P.Event.PRINT_SUCCESS,
            data=data,
            batch_id=task.batch_id,
            station_id=self.config.station_id,
        )
