# -*- coding: utf-8 -*-
"""「提交云端订单」本地 outbox（SQLite，WAL）。

为什么需要它（设计文档 §4.1.2 / §5.3）：提交要先上传 N 个文件再建单，中间任何一步都可能
断网/崩溃。没有落盘记录就会出现「响应丢了不知道建没建单 → 重发一次 → 出两份纸」。
把「本地 UUID / 幂等键 / 已拿到的 file_id」先写下来，重启后按原键续传、续查。

不依赖 Qt；所有方法各自开关连接（SQLite WAL 下并发读写安全），供 worker 线程串行调用。
"""
from __future__ import annotations

import json
import os
import sqlite3
import time
import uuid

STATE_DRAFT = "draft"
STATE_UPLOADING = "uploading"
STATE_READY = "ready"
STATE_SUBMITTING = "submitting"
STATE_SUBMITTED = "submitted"
STATE_TRACKING = "tracking"
STATE_DONE = "done"
STATE_FAILED = "failed"
STATE_CANCELED = "canceled"

UNFINISHED_STATES = (STATE_DRAFT, STATE_UPLOADING, STATE_READY, STATE_SUBMITTING)
ACTIVE_STATES = UNFINISHED_STATES + (STATE_SUBMITTED, STATE_TRACKING)
TERMINAL_STATES = (STATE_DONE, STATE_FAILED, STATE_CANCELED)

_SCHEMA = """
CREATE TABLE IF NOT EXISTS upload_cache (
  client_id   TEXT NOT NULL,
  md5         TEXT NOT NULL,
  file_id     TEXT NOT NULL,
  size        INTEGER NOT NULL,
  uploaded_at TEXT NOT NULL,
  PRIMARY KEY (client_id, md5)
);
CREATE TABLE IF NOT EXISTS submissions (
  id                TEXT PRIMARY KEY,
  client_request_id TEXT NOT NULL UNIQUE,
  target_client_id  TEXT NOT NULL DEFAULT '',
  mode              TEXT NOT NULL,
  scheduled_at      TEXT NOT NULL DEFAULT '',
  countdown_seconds INTEGER NOT NULL DEFAULT 0,
  auto_print        INTEGER NOT NULL DEFAULT 1,
  payload_json      TEXT NOT NULL,
  state             TEXT NOT NULL,
  order_id          INTEGER,
  order_number      TEXT NOT NULL DEFAULT '',
  scheduled_ts      INTEGER NOT NULL DEFAULT 0,
  server_ts         INTEGER NOT NULL DEFAULT 0,
  attempts          INTEGER NOT NULL DEFAULT 0,
  last_error        TEXT NOT NULL DEFAULT '',
  created_at        TEXT NOT NULL,
  updated_at        TEXT NOT NULL
);
CREATE TABLE IF NOT EXISTS submission_files (
  submission_id TEXT NOT NULL,
  path          TEXT NOT NULL,
  md5           TEXT NOT NULL,
  size          INTEGER NOT NULL,
  file_id       TEXT NOT NULL DEFAULT '',
  page_count    INTEGER NOT NULL DEFAULT 0,
  state         TEXT NOT NULL,
  error         TEXT NOT NULL DEFAULT '',
  PRIMARY KEY (submission_id, path)
);
CREATE INDEX IF NOT EXISTS idx_submissions_state ON submissions(state, updated_at);
CREATE INDEX IF NOT EXISTS idx_submissions_order ON submissions(order_id);
"""


def default_db_path():
    base = os.environ.get("APPDATA") or os.path.expanduser("~")
    folder = os.path.join(base, "HN打印工具")
    os.makedirs(folder, exist_ok=True)
    return os.path.join(folder, "publisher.db")


def _now():
    return time.strftime("%Y-%m-%d %H:%M:%S")


class PublisherStore:
    def __init__(self, path=None):
        self.path = path or default_db_path()
        os.makedirs(os.path.dirname(self.path) or ".", exist_ok=True)
        conn = self._conn()
        try:
            conn.execute("PRAGMA journal_mode = WAL")
            conn.executescript(_SCHEMA)
            conn.commit()
        finally:
            conn.close()

    def _conn(self):
        conn = sqlite3.connect(self.path, timeout=15)
        conn.row_factory = sqlite3.Row
        return conn

    # ---------- 提交单 ----------
    def create_submission(self, files, options, client_request_id=None):
        """落盘一次「提交意图」。files: [{path,page_count,copies,duplex,...}]。

        返回 (submission_id, client_request_id)。幂等键在这里生成并**永久保存**：
        之后无论重试多少次都复用它，服务端据此返回原单而不是新建。
        """
        sid = uuid.uuid4().hex
        key = client_request_id or uuid.uuid4().hex
        opts = dict(options or {})
        # 每文件选项快照（不含 file_id —— 那是上传成功后才有的）：崩溃重启后按它重建
        # 提交 payload，不用再问用户。
        opts["files"] = [
            {k: v for k, v in dict(f).items() if k in (
                "path", "file", "copies", "duplex", "page_range", "simplex_pages",
                "blank_tail_exclude", "image_orientation", "sort_index",
                "bundle_id", "bundle_label")}
            for f in files
        ]
        now = _now()
        conn = self._conn()
        try:
            conn.execute(
                """INSERT INTO submissions (id, client_request_id, target_client_id, mode,
                       scheduled_at, countdown_seconds, auto_print, payload_json, state,
                       created_at, updated_at)
                   VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)""",
                (sid, key, str(opts.get("target_client_id") or ""),
                 str(opts.get("mode") or "now"), str(opts.get("scheduled_at") or ""),
                 int(opts.get("countdown_seconds") or 0),
                 1 if opts.get("auto_print", 1) else 0,
                 json.dumps({k: v for k, v in opts.items() if k != "files"},
                            ensure_ascii=False),
                 STATE_DRAFT, now, now),
            )
            # 每文件选项单独落一份（payload_json 只放订单级；这里放文件级）
            conn.execute("UPDATE submissions SET payload_json = ? WHERE id = ?",
                         (json.dumps(opts, ensure_ascii=False), sid))
            for f in files:
                p = os.path.abspath(str(f.get("path") or ""))
                try:
                    size = os.path.getsize(p)
                except OSError:
                    size = 0
                conn.execute(
                    """INSERT OR REPLACE INTO submission_files
                       (submission_id, path, md5, size, file_id, page_count, state, error)
                       VALUES (?, ?, '', ?, '', ?, 'pending', '')""",
                    (sid, p, size, int(f.get("page_count") or 0)),
                )
            conn.commit()
        finally:
            conn.close()
        return sid, key

    def get_submission(self, sid):
        conn = self._conn()
        try:
            row = conn.execute("SELECT * FROM submissions WHERE id = ?", (sid,)).fetchone()
            return dict(row) if row else None
        finally:
            conn.close()

    def get_by_order_id(self, order_id):
        conn = self._conn()
        try:
            row = conn.execute("SELECT * FROM submissions WHERE order_id = ? ORDER BY id DESC LIMIT 1",
                               (int(order_id),)).fetchone()
            return dict(row) if row else None
        finally:
            conn.close()

    def get_by_key(self, key):
        conn = self._conn()
        try:
            row = conn.execute("SELECT * FROM submissions WHERE client_request_id = ?",
                               (str(key),)).fetchone()
            return dict(row) if row else None
        finally:
            conn.close()

    def list_unfinished(self):
        conn = self._conn()
        try:
            rows = conn.execute(
                "SELECT * FROM submissions WHERE state IN (?,?,?,?) ORDER BY updated_at ASC",
                UNFINISHED_STATES).fetchall()
            return [dict(r) for r in rows]
        finally:
            conn.close()

    def list_tracking(self, limit=50):
        conn = self._conn()
        try:
            rows = conn.execute(
                "SELECT * FROM submissions WHERE state IN (?,?,?,?,?,?)"
                " ORDER BY updated_at DESC LIMIT ?",
                (STATE_SUBMITTED, STATE_TRACKING, STATE_DONE, STATE_FAILED,
                 STATE_CANCELED, STATE_SUBMITTING) + (int(limit),)).fetchall()
            return [dict(r) for r in rows]
        finally:
            conn.close()

    # ---------- 子文件 ----------
    def list_files(self, sid):
        conn = self._conn()
        try:
            rows = conn.execute(
                "SELECT * FROM submission_files WHERE submission_id = ? ORDER BY rowid ASC",
                (sid,)).fetchall()
            return [dict(r) for r in rows]
        finally:
            conn.close()

    def set_file_state(self, sid, path, state, error="", file_id="", md5="", size=None,
                       page_count=None):
        conn = self._conn()
        try:
            conn.execute(
                """UPDATE submission_files SET state = ?, error = ?,
                       file_id = CASE WHEN ? != '' THEN ? ELSE file_id END,
                       md5 = CASE WHEN ? != '' THEN ? ELSE md5 END,
                       size = COALESCE(?, size),
                       page_count = COALESCE(?, page_count)
                   WHERE submission_id = ? AND path = ?""",
                (state, error, file_id, file_id, md5, md5, size, page_count,
                 sid, os.path.abspath(path)),
            )
            conn.execute("UPDATE submissions SET updated_at = ? WHERE id = ?", (_now(), sid))
            conn.commit()
        finally:
            conn.close()

    # ---------- 上传缓存 ----------
    def cache_get(self, client_id, md5):
        conn = self._conn()
        try:
            row = conn.execute(
                "SELECT file_id, size FROM upload_cache WHERE client_id = ? AND md5 = ?",
                (client_id, md5)).fetchone()
            return dict(row) if row else None
        finally:
            conn.close()

    def cache_put(self, client_id, md5, file_id, size):
        conn = self._conn()
        try:
            conn.execute(
                "INSERT OR REPLACE INTO upload_cache (client_id, md5, file_id, size, uploaded_at)"
                " VALUES (?, ?, ?, ?, ?)",
                (client_id, md5, file_id, int(size or 0), _now()))
            conn.commit()
        finally:
            conn.close()

    # ---------- 状态推进 ----------
    def set_state(self, sid, state, last_error=""):
        conn = self._conn()
        try:
            conn.execute(
                "UPDATE submissions SET state = ?, last_error = ?, updated_at = ? WHERE id = ?",
                (state, str(last_error or "")[:500], _now(), sid))
            conn.commit()
        finally:
            conn.close()

    def bump_attempts(self, sid):
        conn = self._conn()
        try:
            conn.execute("UPDATE submissions SET attempts = attempts + 1, updated_at = ?"
                         " WHERE id = ?", (_now(), sid))
            conn.commit()
        finally:
            conn.close()

    def mark_submitted(self, sid, order_id, order_number="", scheduled_ts=0, server_ts=0):
        conn = self._conn()
        try:
            conn.execute(
                """UPDATE submissions SET state = ?, order_id = ?, order_number = ?,
                       scheduled_ts = ?, server_ts = ?, last_error = '', updated_at = ?
                   WHERE id = ?""",
                (STATE_SUBMITTED, int(order_id), str(order_number or ""),
                 int(scheduled_ts or 0), int(server_ts or 0), _now(), sid))
            conn.commit()
        finally:
            conn.close()

    def update_status(self, order_id, status, scheduled_ts=None):
        state = STATE_TRACKING
        if status in ("sent",):
            state = STATE_DONE
        elif status in ("failed", "timeout", "canceled", "rejected", "abandoned"):
            state = STATE_CANCELED if status == "canceled" else STATE_FAILED
        conn = self._conn()
        try:
            if scheduled_ts is not None:
                conn.execute("UPDATE submissions SET state = ?, scheduled_ts = ?, updated_at = ?"
                             " WHERE order_id = ?", (state, int(scheduled_ts or 0), _now(),
                                                     int(order_id)))
            else:
                conn.execute("UPDATE submissions SET state = ?, updated_at = ? WHERE order_id = ?",
                             (state, _now(), int(order_id)))
            conn.commit()
        finally:
            conn.close()

    def cleanup(self, days=7):
        cutoff = time.strftime("%Y-%m-%d %H:%M:%S",
                               time.localtime(time.time() - max(1, int(days)) * 86400))
        conn = self._conn()
        try:
            old = conn.execute(
                "SELECT id FROM submissions WHERE state IN (?,?,?) AND updated_at < ?",
                TERMINAL_STATES + (cutoff,)).fetchall()
            for row in old:
                conn.execute("DELETE FROM submission_files WHERE submission_id = ?", (row["id"],))
                conn.execute("DELETE FROM submissions WHERE id = ?", (row["id"],))
            conn.commit()
            return len(old)
        finally:
            conn.close()
