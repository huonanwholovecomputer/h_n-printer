#!/usr/bin/env python
# -*- coding: utf-8 -*-
"""T3 站点骨架：本地账本（SQLite，WAL + synchronous=FULL）。

设计来源：docs/常驻打印终端_设计方案_2026-12-04.md §6.4 / §6.5 / §8.5。

职责：
- 以 ``batch_id`` 为主键幂等落盘；同一批次重复领取不会重置状态；
- 状态机：``planned -> printing_pass1 -> done``（单面自动；失败 -> ``aborted``）；
- outbox 与批次终态在 **同一个 SQLite 事务** 里提交，避免「已出纸但没记账」；
- 重启后 ``is_printed()`` 直接判定，不重复出 PDF / 不重复回报。

T3 只实现方案 S（AUTO_SIMPLEX）：不写 pass2 / awaiting_flip，但状态词表全部取自
``protocol.BatchStage``，不另起一套。表结构比设计稿多出 ``dryrun_path`` / ``page_count``
两列，用于 dry-run 与崩溃恢复；设计稿的 checksum 列留到 T3+ 接下载/转换时再加。
"""
from __future__ import annotations

import json
import os
import sqlite3
import time
from dataclasses import dataclass, field
from pathlib import Path
from typing import Any, Iterable, Mapping, Sequence

try:  # 作为 ``local_print_tool.station`` 包导入
    from . import protocol as P
except ImportError:  # pragma: no cover - 兼容直接以目录形态加载
    import protocol as P  # type: ignore[no-redef]

_SCHEMA = """
CREATE TABLE IF NOT EXISTS batches (
    batch_id        TEXT PRIMARY KEY,
    station_id      TEXT NOT NULL DEFAULT '',
    order_id        TEXT NOT NULL DEFAULT '',
    task_ids        TEXT NOT NULL DEFAULT '[]',
    stage           TEXT NOT NULL,
    expected_sheets INTEGER NOT NULL DEFAULT 0,
    counted_sheets  INTEGER NOT NULL DEFAULT 0,
    page_count      INTEGER NOT NULL DEFAULT 0,
    dryrun_path     TEXT NOT NULL DEFAULT '',
    created_at      REAL NOT NULL,
    updated_at      REAL NOT NULL,
    note            TEXT NOT NULL DEFAULT ''
);
CREATE INDEX IF NOT EXISTS idx_batches_stage ON batches(stage);

CREATE TABLE IF NOT EXISTS outbox (
    seq            INTEGER PRIMARY KEY AUTOINCREMENT,
    event_id       TEXT NOT NULL UNIQUE,
    batch_id       TEXT NOT NULL DEFAULT '',
    event_type     TEXT NOT NULL,
    payload        TEXT NOT NULL,
    created_at     REAL NOT NULL,
    attempts       INTEGER NOT NULL DEFAULT 0,
    next_attempt_at REAL NOT NULL DEFAULT 0,
    sent_at        REAL NOT NULL DEFAULT 0,
    last_error     TEXT NOT NULL DEFAULT ''
);
CREATE INDEX IF NOT EXISTS idx_outbox_pending ON outbox(sent_at, next_attempt_at, seq);
CREATE INDEX IF NOT EXISTS idx_outbox_batch ON outbox(batch_id, event_type);
"""


class LedgerError(RuntimeError):
    """账本一致性错误（不是网络错误，调用方应停机或人工介入）。"""


@dataclass(frozen=True)
class BatchRecord:
    batch_id: str
    station_id: str
    order_id: str
    task_ids: tuple[str, ...]
    stage: str
    expected_sheets: int
    counted_sheets: int
    page_count: int
    dryrun_path: str
    created_at: float
    updated_at: float
    note: str = ""

    @property
    def terminal(self) -> bool:
        return self.stage in P.BATCH_TERMINAL_STAGES

    @property
    def in_flight(self) -> bool:
        return self.stage in P.BATCH_IN_FLIGHT_STAGES


@dataclass(frozen=True)
class OutboxEntry:
    seq: int
    event_id: str
    batch_id: str
    event_type: str
    payload: str
    created_at: float
    attempts: int
    next_attempt_at: float
    last_error: str = ""


def _json_task_ids(value: str) -> tuple[str, ...]:
    try:
        parsed = json.loads(value)
    except (TypeError, ValueError):
        return ()
    if not isinstance(parsed, list):
        return ()
    return tuple(str(item) for item in parsed)


class Ledger:
    """单连接 SQLite 账本；供单 worker 顺序调用（T3 不在多线程间共享）。"""

    def __init__(self, path: str | os.PathLike[str], *, station_id: str = "") -> None:
        self.path = Path(path)
        self.station_id = station_id
        if station_id:
            P.validate_station_id(station_id)
        self.path.parent.mkdir(parents=True, exist_ok=True)
        self._conn: sqlite3.Connection | None = sqlite3.connect(
            str(self.path), timeout=30.0, isolation_level=""
        )
        self._conn.row_factory = sqlite3.Row
        self._conn.execute("PRAGMA journal_mode=WAL")
        self._conn.execute("PRAGMA synchronous=FULL")
        self._conn.execute("PRAGMA busy_timeout=30000")
        self._conn.execute("PRAGMA foreign_keys=ON")
        self._conn.executescript(_SCHEMA)
        self._conn.execute("PRAGMA user_version=1")
        self._conn.commit()

    # ------------------------------------------------------------------ 基础
    def _db(self) -> sqlite3.Connection:
        if self._conn is None:
            raise LedgerError("账本已关闭")
        return self._conn

    def close(self) -> None:
        if self._conn is None:
            return
        conn, self._conn = self._conn, None
        try:
            conn.execute("PRAGMA wal_checkpoint(TRUNCATE)")
        except sqlite3.Error:
            pass
        conn.close()

    def __enter__(self) -> "Ledger":
        return self

    def __exit__(self, exc_type, exc, tb) -> None:
        self.close()

    # ------------------------------------------------------------------ 批次
    def get_batch(self, batch_id: str) -> BatchRecord | None:
        row = self._db().execute(
            "SELECT * FROM batches WHERE batch_id = ?", (batch_id,)
        ).fetchone()
        return self._row_to_batch(row) if row is not None else None

    def begin_batch(
        self,
        batch_id: str,
        *,
        order_id: str = "",
        task_ids: Sequence[Any] = (),
        expected_sheets: int = 0,
        page_count: int = 0,
        station_id: str = "",
        note: str = "",
    ) -> tuple[BatchRecord, bool]:
        """幂等登记批次。返回 ``(record, created)``。

        已存在时校验 order_id / task_ids 没有被另一个批次复用；不一致直接抛
        ``LedgerError``（宁停不混打）。该 INSERT 在返回前已提交（WAL + FULL）。
        """
        P.validate_batch_id(batch_id)
        tids = tuple(str(item) for item in task_ids)
        now = time.time()
        db = self._db()
        with db:
            cur = db.execute(
                "INSERT OR IGNORE INTO batches("
                " batch_id, station_id, order_id, task_ids, stage, expected_sheets,"
                " counted_sheets, page_count, dryrun_path, created_at, updated_at, note"
                ") VALUES (?, ?, ?, ?, ?, ?, 0, ?, '', ?, ?, ?)",
                (
                    batch_id,
                    station_id or self.station_id,
                    str(order_id),
                    json.dumps(list(tids), ensure_ascii=False),
                    P.BatchStage.PLANNED,
                    max(0, int(expected_sheets)),
                    max(0, int(page_count)),
                    now,
                    now,
                    note,
                ),
            )
            created = cur.rowcount == 1
        record = self.get_batch(batch_id)
        if record is None:  # 理论上不可能
            raise LedgerError("批次登记后读不到：%s" % batch_id)
        if not created:
            if record.stage == P.BatchStage.ABORTED:
                return record, False
            if record.order_id and str(order_id) and record.order_id != str(order_id):
                raise LedgerError(
                    "batch_id 被不同订单复用：%s（账本 %s / 本次 %s）"
                    % (batch_id, record.order_id, order_id)
                )
            if record.task_ids and tids and record.task_ids != tids:
                raise LedgerError(
                    "batch_id 被不同任务列表复用：%s（账本 %r / 本次 %r）"
                    % (batch_id, record.task_ids, tids)
                )
        return record, created

    def set_stage(self, batch_id: str, stage: str, *, note: str | None = None) -> BatchRecord:
        if stage not in P.BATCH_STAGES:
            raise LedgerError("未知批次状态：%r" % (stage,))
        record = self.get_batch(batch_id)
        if record is None:
            raise LedgerError("批次不存在：%s" % batch_id)
        if record.stage == stage:
            return record
        if record.stage in P.BATCH_TERMINAL_STAGES:
            raise LedgerError("终态批次不可再迁移：%s %s -> %s" % (batch_id, record.stage, stage))
        with self._db():
            self._db().execute(
                "UPDATE batches SET stage = ?, updated_at = ?, note = ? WHERE batch_id = ?",
                (stage, time.time(), record.note if note is None else note, batch_id),
            )
        return self.get_batch(batch_id)  # type: ignore[return-value]

    def set_plan(
        self,
        batch_id: str,
        *,
        expected_sheets: int,
        page_count: int,
        note: str | None = None,
    ) -> BatchRecord:
        """转换完成后、出纸前补齐「预期张数 / 单份页数」。

        T4 必须等真正看到 PDF 才知道页数（拉单响应没有 page_count）；
        终态批次拒绝改动，保持账本只能向前。
        """
        record = self.get_batch(batch_id)
        if record is None:
            raise LedgerError("批次不存在：%s" % batch_id)
        if record.stage in P.BATCH_TERMINAL_STAGES:
            raise LedgerError("终态批次不可再改计划：%s %s" % (batch_id, record.stage))
        sheets = max(0, int(expected_sheets))
        pages = max(0, int(page_count))
        if sheets <= 0 or pages <= 0:
            raise LedgerError("计划张数/页数必须 > 0：%s" % batch_id)
        with self._db():
            self._db().execute(
                "UPDATE batches SET expected_sheets = ?, page_count = ?, updated_at = ?,"
                " note = ? WHERE batch_id = ?",
                (
                    sheets,
                    pages,
                    time.time(),
                    record.note if note is None else note,
                    batch_id,
                ),
            )
        return self.get_batch(batch_id)  # type: ignore[return-value]

    def is_printed(self, batch_id: str) -> bool:
        """该 batch_id 是否已经出过纸（DONE）。

        只要账本阶段是 DONE 就视为已出纸，**不**依赖 PDF 文件是否还在：文件被清理
        不应导致自动重打。验收（B）的变异点就在这里。
        """
        record = self.get_batch(batch_id)
        return bool(record and record.stage == P.BatchStage.DONE)

    def mark_aborted(self, batch_id: str, reason: str) -> BatchRecord:
        record = self.get_batch(batch_id)
        if record is None:
            raise LedgerError("批次不存在：%s" % batch_id)
        if record.stage == P.BatchStage.DONE:
            raise LedgerError("已完成的批次不能标记 aborted：%s" % batch_id)
        if record.stage == P.BatchStage.ABORTED:
            return record
        with self._db():
            self._db().execute(
                "UPDATE batches SET stage = ?, updated_at = ?, note = ? WHERE batch_id = ?",
                (P.BatchStage.ABORTED, time.time(), reason[:500], batch_id),
            )
        return self.get_batch(batch_id)  # type: ignore[return-value]

    def finish_success(
        self,
        batch_id: str,
        *,
        dryrun_path: str,
        page_count: int,
        sheets: int,
        message: P.Message,
        note: str = "",
    ) -> BatchRecord:
        """把批次置 DONE 并写入 print_success outbox —— 同一事务，崩溃不留半套账。"""
        self._validate_outbox_message(message, expect_batch_id=batch_id)
        if message.type != P.Event.PRINT_SUCCESS:
            raise LedgerError("finish_success 只接受 print_success 事件")
        db = self._db()
        with db:
            row = db.execute(
                "SELECT stage, created_at FROM batches WHERE batch_id = ?", (batch_id,)
            ).fetchone()
            if row is None:
                raise LedgerError("批次不存在：%s" % batch_id)
            if row["stage"] == P.BatchStage.ABORTED:
                raise LedgerError("aborted 批次不能写成功：%s" % batch_id)
            db.execute(
                "UPDATE batches SET stage = ?, counted_sheets = ?, page_count = ?,"
                " dryrun_path = ?, updated_at = ?, note = ? WHERE batch_id = ?",
                (
                    P.BatchStage.DONE,
                    max(0, int(sheets)),
                    max(0, int(page_count)),
                    str(dryrun_path),
                    time.time(),
                    note[:500],
                    batch_id,
                ),
            )
            self._insert_outbox(db, message, created_at=time.time())
        return self.get_batch(batch_id)  # type: ignore[return-value]

    def finish_aborted(
        self,
        batch_id: str,
        reason: str,
        *,
        message: P.Message | None = None,
        note: str = "",
    ) -> BatchRecord:
        """把批次置 ABORTED；可选地同事务写入 print_fail 事件。"""
        if message is not None:
            self._validate_outbox_message(message, expect_batch_id=batch_id)
            if message.type != P.Event.PRINT_FAIL:
                raise LedgerError("finish_aborted 只接受 print_fail 事件")
        db = self._db()
        with db:
            row = db.execute(
                "SELECT stage FROM batches WHERE batch_id = ?", (batch_id,)
            ).fetchone()
            if row is None:
                raise LedgerError("批次不存在：%s" % batch_id)
            if row["stage"] == P.BatchStage.DONE:
                raise LedgerError("DONE 批次不能改 aborted：%s" % batch_id)
            db.execute(
                "UPDATE batches SET stage = ?, updated_at = ?, note = ? WHERE batch_id = ?",
                (P.BatchStage.ABORTED, time.time(), (note or reason)[:500], batch_id),
            )
            if message is not None:
                self._insert_outbox(db, message, created_at=time.time())
        return self.get_batch(batch_id)  # type: ignore[return-value]

    def unfinished_batches(self) -> list[BatchRecord]:
        rows = self._db().execute(
            "SELECT * FROM batches WHERE stage NOT IN (?, ?) ORDER BY created_at ASC",
            (P.BatchStage.DONE, P.BatchStage.ABORTED),
        ).fetchall()
        return [self._row_to_batch(row) for row in rows]

    def _row_to_batch(self, row: sqlite3.Row) -> BatchRecord:
        return BatchRecord(
            batch_id=str(row["batch_id"]),
            station_id=str(row["station_id"]),
            order_id=str(row["order_id"]),
            task_ids=_json_task_ids(str(row["task_ids"])),
            stage=str(row["stage"]),
            expected_sheets=int(row["expected_sheets"]),
            counted_sheets=int(row["counted_sheets"]),
            page_count=int(row["page_count"]),
            dryrun_path=str(row["dryrun_path"]),
            created_at=float(row["created_at"]),
            updated_at=float(row["updated_at"]),
            note=str(row["note"]),
        )

    # ------------------------------------------------------------------ outbox
    def _validate_outbox_message(
        self, message: P.Message, *, expect_batch_id: str | None = None
    ) -> None:
        if not isinstance(message, P.Message):
            raise LedgerError("outbox 只接受 protocol.Message")
        P.validate_message(message, require_station_id=True)
        if expect_batch_id is not None and message.batch_id != expect_batch_id:
            raise LedgerError(
                "事件 batch_id 与账本不一致：%s != %s" % (message.batch_id, expect_batch_id)
            )

    def enqueue_outbox(
        self, message: P.Message, *, next_attempt_at: float = 0.0
    ) -> bool:
        """先落盘再发送。返回 True 表示新插入，False 表示 event_id 已存在。"""
        self._validate_outbox_message(message)
        db = self._db()
        with db:
            return self._insert_outbox(
                db, message, created_at=time.time(), next_attempt_at=next_attempt_at
            )

    def _insert_outbox(
        self,
        db: sqlite3.Connection,
        message: P.Message,
        *,
        created_at: float,
        next_attempt_at: float = 0.0,
    ) -> bool:
        payload = P.encode(message)
        cur = db.execute(
            "INSERT OR IGNORE INTO outbox("
            " event_id, batch_id, event_type, payload, created_at, attempts,"
            " next_attempt_at, sent_at, last_error"
            ") VALUES (?, ?, ?, ?, ?, 0, ?, 0, '')",
            (
                message.message_id,
                message.batch_id,
                message.type,
                payload,
                created_at,
                float(next_attempt_at),
            ),
        )
        inserted = cur.rowcount == 1
        if not inserted:
            row = db.execute(
                "SELECT payload FROM outbox WHERE event_id = ?", (message.message_id,)
            ).fetchone()
            if row is not None and str(row["payload"]) != payload:
                raise LedgerError("event_id 冲突且 payload 不一致：%s" % message.message_id)
        return inserted

    def get_outbox(self, event_id: str) -> OutboxEntry | None:
        row = self._db().execute(
            "SELECT * FROM outbox WHERE event_id = ?", (event_id,)
        ).fetchone()
        return self._row_to_outbox(row) if row is not None else None

    def pending_outbox(self, *, limit: int = 100) -> list[OutboxEntry]:
        """所有未发送事件，按 seq 严格 FIFO（含尚未到重试时间的）。"""
        rows = self._db().execute(
            "SELECT * FROM outbox WHERE sent_at = 0 ORDER BY seq ASC LIMIT ?",
            (max(1, int(limit)),),
        ).fetchall()
        return [self._row_to_outbox(row) for row in rows]

    def mark_outbox_sent(self, event_id: str) -> None:
        with self._db():
            self._db().execute(
                "UPDATE outbox SET sent_at = ?, last_error = ''"
                " WHERE event_id = ? AND sent_at = 0",
                (time.time(), event_id),
            )

    def mark_outbox_attempt(self, event_id: str, error: str, next_attempt_at: float) -> None:
        with self._db():
            self._db().execute(
                "UPDATE outbox SET attempts = attempts + 1, last_error = ?,"
                " next_attempt_at = ? WHERE event_id = ? AND sent_at = 0",
                ((error or "")[:500], float(next_attempt_at), event_id),
            )

    def outbox_pending_count(self) -> int:
        row = self._db().execute(
            "SELECT COUNT(*) AS n FROM outbox WHERE sent_at = 0"
        ).fetchone()
        return int(row["n"]) if row is not None else 0

    def outbox_sent_count(self) -> int:
        row = self._db().execute(
            "SELECT COUNT(*) AS n FROM outbox WHERE sent_at > 0"
        ).fetchone()
        return int(row["n"]) if row is not None else 0

    def print_success_state(self, batch_id: str) -> str:
        """返回 ``missing`` / ``pending`` / ``sent``（只看该批次的 print_success）。"""
        row = self._db().execute(
            "SELECT sent_at FROM outbox WHERE batch_id = ? AND event_type = ?"
            " ORDER BY seq DESC LIMIT 1",
            (batch_id, P.Event.PRINT_SUCCESS),
        ).fetchone()
        if row is None:
            return "missing"
        return "sent" if float(row["sent_at"]) > 0 else "pending"

    def has_print_success(self, batch_id: str) -> bool:
        return self.print_success_state(batch_id) != "missing"

    def _row_to_outbox(self, row: sqlite3.Row) -> OutboxEntry:
        return OutboxEntry(
            seq=int(row["seq"]),
            event_id=str(row["event_id"]),
            batch_id=str(row["batch_id"]),
            event_type=str(row["event_type"]),
            payload=str(row["payload"]),
            created_at=float(row["created_at"]),
            attempts=int(row["attempts"]),
            next_attempt_at=float(row["next_attempt_at"]),
            last_error=str(row["last_error"]),
        )


__all__ = [
    "BatchRecord",
    "Ledger",
    "LedgerError",
    "OutboxEntry",
]
