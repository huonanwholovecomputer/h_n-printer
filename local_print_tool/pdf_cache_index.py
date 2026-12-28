# -*- coding: utf-8 -*-
"""pdf_cache/index.json 的共享锁与原子写（2026-12-28 审查 G2）。

`xlsx_printer.upsert_cache_index` / `ppt_printer.upsert_cache_index` 与
`CloudClient` 的缓存索引读写以前各用各的锁（或没锁）、临时文件都叫 `index.json.tmp`，
GUI 线程与云下载/分析后台线程并发时会互相覆盖条目或写坏临时文件。这里统一成：
同一缓存目录一把可重入锁 + 每次写用唯一临时文件原子替换。
"""
from __future__ import annotations

import json
import os
import tempfile
import threading

_LOCKS: dict[str, threading.RLock] = {}
_LOCKS_GUARD = threading.Lock()


def lock_for(cache_dir: str) -> threading.RLock:
    """同一缓存目录共享一把可重入锁（不同实例/模块调用都拿到同一把）。"""
    key = os.path.normcase(os.path.abspath(str(cache_dir or ".")))
    with _LOCKS_GUARD:
        lock = _LOCKS.get(key)
        if lock is None:
            lock = threading.RLock()
            _LOCKS[key] = lock
        return lock


def _index_path(cache_dir: str) -> str:
    return os.path.join(cache_dir, "index.json")


def read_index(cache_dir: str) -> dict:
    """读索引（锁内）；缺失/损坏/非 dict 返回 {}。"""
    with lock_for(cache_dir):
        path = _index_path(cache_dir)
        if not os.path.isfile(path):
            return {}
        try:
            with open(path, "r", encoding="utf-8") as f:
                loaded = json.load(f)
        except (OSError, ValueError, UnicodeDecodeError):
            return {}
        return loaded if isinstance(loaded, dict) else {}


def write_index(cache_dir: str, index: dict) -> None:
    """原子写索引（锁内 + 唯一临时文件 + fsync + os.replace）。"""
    with lock_for(cache_dir):
        os.makedirs(cache_dir, exist_ok=True)
        path = _index_path(cache_dir)
        fd, tmp = tempfile.mkstemp(dir=cache_dir, prefix=".index-", suffix=".tmp")
        try:
            with os.fdopen(fd, "w", encoding="utf-8") as f:
                json.dump(index if isinstance(index, dict) else {}, f,
                          ensure_ascii=False, indent=2)
                f.flush()
                os.fsync(f.fileno())
            os.replace(tmp, path)
        except Exception:
            try:
                if os.path.exists(tmp):
                    os.remove(tmp)
            except OSError:
                pass
            raise


def upsert(cache_dir: str, key: str, meta: dict) -> None:
    """在共享锁内“重读 → 改一条 → 原子写回”，不丢其它线程刚写的条目。"""
    if not cache_dir or not key:
        return
    with lock_for(cache_dir):
        idx = read_index(cache_dir)
        idx[key] = dict(meta or {})
        write_index(cache_dir, idx)
