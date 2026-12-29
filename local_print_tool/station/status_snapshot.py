#!/usr/bin/env python
# -*- coding: utf-8 -*-
"""主机状态屏的只读数据层（不依赖 Tk，也不改站点任何文件）。

数据来源：`station_config.json`、账本 SQLite（只读）、`FAULT`、`station.alive`、
`logs/station.log` 末尾，以及可选的云端只读状态接口（token 只在请求头，不落盘/不打印）。
"""
from __future__ import annotations

import ctypes
import json
import os
import re
import sqlite3
import time
import urllib.error
import urllib.parse
import urllib.request
from datetime import datetime
from pathlib import Path
from typing import Any

try:  # 作为 local_print_tool.station 包导入
    from .config import StationConfig
except ImportError:  # pragma: no cover - 部署形态（station 目录直跑）
    from config import StationConfig  # type: ignore[no-redef]

# 站点 agent 每 ~5s 跑一轮；打印中由保活线程每 ~45s 续一次 alive。
ALIVE_STALE_SECONDS = 75.0
LOG_TAIL_BYTES = 24000
STAGE_LABELS = {
    "planned": "待打印",
    "printing_pass1": "打印第1趟",
    "awaiting_flip": "待人工翻纸",
    "printing_pass2": "打印第2趟",
    "done": "已完成",
    "aborted": "失败",
}
_STAGE_OK = {"done"}
_STAGE_BAD = {"aborted"}

# 上一次 GetSystemTimes 采样（纯只读进程内缓存，算两次刷新的差分 CPU%）
_LAST_SYS_TIMES: tuple[int, int, int] | None = None


def sample_system_resources() -> dict[str, Any]:
    """零依赖采集本机系统 CPU 利用率与物理内存占用（Windows ctypes；失败安全降级）。"""
    global _LAST_SYS_TIMES
    out: dict[str, Any] = {
        "ok": False,
        "cpu_pct": None,
        "mem_pct": None,
        "used_mb": 0,
        "total_mb": 0,
    }
    if os.name != "nt":
        return out
    try:
        from ctypes import wintypes

        kernel32 = ctypes.windll.kernel32

        class _FILETIME(ctypes.Structure):
            _fields_ = [("dwLowDateTime", wintypes.DWORD), ("dwHighDateTime", wintypes.DWORD)]

        class _MEMORYSTATUSEX(ctypes.Structure):
            _fields_ = [
                ("dwLength", wintypes.DWORD),
                ("dwMemoryLoad", wintypes.DWORD),
                ("ullTotalPhys", ctypes.c_uint64),
                ("ullAvailPhys", ctypes.c_uint64),
                ("ullTotalPageFile", ctypes.c_uint64),
                ("ullAvailPageFile", ctypes.c_uint64),
                ("ullTotalVirtual", ctypes.c_uint64),
                ("ullAvailVirtual", ctypes.c_uint64),
                ("ullAvailExtendedVirtual", ctypes.c_uint64),
            ]

        ms = _MEMORYSTATUSEX()
        ms.dwLength = ctypes.sizeof(_MEMORYSTATUSEX)
        if kernel32.GlobalMemoryStatusEx(ctypes.byref(ms)):
            total_mb = int(ms.ullTotalPhys // (1024 * 1024))
            used_mb = int((ms.ullTotalPhys - ms.ullAvailPhys) // (1024 * 1024))
            out["mem_pct"] = int(ms.dwMemoryLoad)
            out["used_mb"] = max(0, used_mb)
            out["total_mb"] = max(0, total_mb)
            out["ok"] = True

        idle, kern, user = _FILETIME(), _FILETIME(), _FILETIME()
        if kernel32.GetSystemTimes(ctypes.byref(idle), ctypes.byref(kern), ctypes.byref(user)):
            cur = (
                (idle.dwHighDateTime << 32) | idle.dwLowDateTime,
                (kern.dwHighDateTime << 32) | kern.dwLowDateTime,
                (user.dwHighDateTime << 32) | user.dwLowDateTime,
            )
            prev = _LAST_SYS_TIMES
            _LAST_SYS_TIMES = cur
            if prev is not None:
                d_idle = cur[0] - prev[0]
                d_tot = (cur[1] - prev[1]) + (cur[2] - prev[2])
                if d_tot > 0:
                    pct = (1.0 - float(d_idle) / float(d_tot)) * 100.0
                    out["cpu_pct"] = round(max(0.0, min(100.0, pct)), 1)
    except Exception:  # noqa: BLE001 —— 资源采集绝不能拖垮状态屏
        pass
    return out


def _fmt_clock(ts: float | None) -> str:
    if not ts:
        return "—"
    try:
        return datetime.fromtimestamp(float(ts)).strftime("%H:%M:%S")
    except (OverflowError, OSError, ValueError):
        return "—"


def _fmt_datetime(ts: float | None) -> str:
    if not ts:
        return "—"
    try:
        return datetime.fromtimestamp(float(ts)).strftime("%m-%d %H:%M:%S")
    except (OverflowError, OSError, ValueError):
        return "—"


def _age_text(seconds: float | None) -> str:
    if seconds is None:
        return "—"
    if seconds < 0:
        seconds = 0
    if seconds < 120:
        return "%d 秒前" % int(seconds)
    if seconds < 7200:
        return "%d 分钟前" % int(seconds // 60)
    return "%d 小时前" % int(seconds // 3600)


def _read_log_tail(path: Path) -> dict[str, Any]:
    out: dict[str, Any] = {"lines": [], "last_line": "", "last_log_at": None,
                           "last_log_age": None, "error": ""}
    try:
        with open(path, "rb") as handle:
            handle.seek(0, os.SEEK_END)
            size = handle.tell()
            handle.seek(max(0, size - LOG_TAIL_BYTES))
            raw = handle.read()
    except FileNotFoundError:
        return out
    except OSError as exc:
        out["error"] = str(exc)
        return out
    text = raw.decode("utf-8", errors="replace")
    lines = [ln.rstrip("\r") for ln in text.splitlines() if ln.strip()]
    # 从尾部 24KB 的中点开始可能是半行；第一条如果不是以日期开头就丢掉。
    if raw and size > LOG_TAIL_BYTES and lines:
        stamp = re.compile(r"^\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}")
        if not stamp.match(lines[0]):
            lines = lines[1:]
    out["lines"] = lines[-12:]
    if lines:
        out["last_line"] = lines[-1][:260]
        match = re.match(r"^(\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2})", lines[-1])
        if match:
            try:
                out["last_log_at"] = datetime.strptime(
                    match.group(1), "%Y-%m-%d %H:%M:%S"
                ).timestamp()
            except ValueError:
                pass
    return out


def _read_ledger(path: Path, now: float) -> dict[str, Any]:
    out: dict[str, Any] = {
        "ledger_ok": False, "ledger_error": "", "recent": [], "active": [],
        "today_done": 0, "today_failed": 0,
        "outbox_pending": 0, "outbox_last_error": "", "outbox_last_event": "",
    }
    if not path.is_file():
        return out
    uri = "file:" + urllib.parse.quote(path.resolve().as_posix(), safe="/:") + "?mode=ro"
    conn: sqlite3.Connection | None = None
    try:
        conn = sqlite3.connect(uri, uri=True, timeout=1.5)
        conn.row_factory = sqlite3.Row
        conn.execute("PRAGMA busy_timeout=1500")
        rows = conn.execute(
            "SELECT batch_id, stage, expected_sheets, counted_sheets, page_count,"
            " created_at, updated_at FROM batches ORDER BY updated_at DESC LIMIT 12"
        ).fetchall()
        start_of_day = datetime.fromtimestamp(now).replace(
            hour=0, minute=0, second=0, microsecond=0
        ).timestamp()
        recent: list[dict[str, Any]] = []
        active: list[dict[str, Any]] = []
        for row in rows:
            stage = str(row["stage"] or "")
            item = {
                "batch_id": str(row["batch_id"]),
                "batch_short": str(row["batch_id"])[:8],
                "stage": stage,
                "stage_label": STAGE_LABELS.get(stage, stage or "未知"),
                "expected_sheets": int(row["expected_sheets"] or 0),
                "counted_sheets": int(row["counted_sheets"] or 0),
                "page_count": int(row["page_count"] or 0),
                "updated_at": float(row["updated_at"] or 0),
                "time": _fmt_datetime(row["updated_at"]),
            }
            recent.append(item)
            if stage not in ("done", "aborted"):
                active.append(item)
        out["recent"] = recent
        out["active"] = active
        out["today_done"] = int(conn.execute(
            "SELECT COUNT(*) FROM batches WHERE stage = 'done' AND updated_at >= ?",
            (start_of_day,),
        ).fetchone()[0])
        out["today_failed"] = int(conn.execute(
            "SELECT COUNT(*) FROM batches WHERE stage = 'aborted' AND updated_at >= ?",
            (start_of_day,),
        ).fetchone()[0])
        out["outbox_pending"] = int(conn.execute(
            "SELECT COUNT(*) FROM outbox WHERE sent_at = 0"
        ).fetchone()[0])
        erow = conn.execute(
            "SELECT event_type, last_error FROM outbox WHERE sent_at = 0 AND last_error != ''"
            " ORDER BY seq DESC LIMIT 1"
        ).fetchone()
        if erow is not None:
            out["outbox_last_event"] = str(erow["event_type"] or "")
            out["outbox_last_error"] = str(erow["last_error"] or "")[:200]
        out["ledger_ok"] = True
    except sqlite3.Error as exc:
        out["ledger_error"] = str(exc)[:200]
    finally:
        if conn is not None:
            try:
                conn.close()
            except sqlite3.Error:
                pass
    return out


def build_status_snapshot(
    config_path: str | os.PathLike[str] | None = None,
    *,
    now: float | None = None,
) -> dict[str, Any]:
    """采集一次本机状态（纯本地、只读，不访问网络）。"""
    now = time.time() if now is None else float(now)
    snap: dict[str, Any] = {
        "config_ok": False, "error": "", "generated_at": now,
        "station_id": "", "dry_run": True, "printer_name": "", "paper": "",
        "station_name": "", "data_dir": "", "fault": "", "fault_age": None,
        "alive": False, "alive_age": None, "last_log_line": "",
        "last_log_at": None, "last_log_age": None,
        "ledger_ok": False, "ledger_error": "", "recent": [], "active": [],
        "today_done": 0, "today_failed": 0, "outbox_pending": 0,
        "outbox_last_error": "", "outbox_last_event": "",
    }
    try:
        cfg = StationConfig.load(config_path)
    except Exception as exc:  # noqa: BLE001 —— UI 需要把配置错误显示出来
        snap["error"] = "%s: %s" % (type(exc).__name__, exc)
        return snap

    data_dir = cfg.data_dir_path
    snap.update({
        "config_ok": True, "station_id": cfg.station_id,
        "station_name": cfg.station_name, "dry_run": bool(cfg.dry_run),
        "printer_name": cfg.printer_name, "paper": cfg.paper,
        "data_dir": str(data_dir),
    })

    alive_path = data_dir / "station.alive"
    try:
        mtime = alive_path.stat().st_mtime
        age = max(0.0, now - mtime)
        snap["alive_age"] = age
        snap["alive"] = age <= ALIVE_STALE_SECONDS
    except OSError:
        snap["alive"] = False

    fault_path = data_dir / "FAULT"
    try:
        snap["fault"] = fault_path.read_text(
            encoding="utf-8", errors="replace"
        ).strip()[:400]
        snap["fault_age"] = max(0.0, now - fault_path.stat().st_mtime)
    except FileNotFoundError:
        pass
    except OSError as exc:
        snap["fault"] = "无法读取 FAULT：%s" % exc

    log = _read_log_tail(data_dir / "logs" / "station.log")
    snap["last_log_line"] = log["last_line"]
    snap["last_log_at"] = log["last_log_at"]
    snap["last_log_age"] = (max(0.0, now - log["last_log_at"])
                            if log["last_log_at"] else None)

    snap.update(_read_ledger(cfg.ledger_path, now))
    snap["system"] = sample_system_resources()
    return snap


def check_printer_queue(printer_name: str) -> dict[str, Any]:
    """只打开/关闭队列句柄，不发打印作业。"""
    name = str(printer_name or "").strip()
    if not name:
        return {"exists": None, "message": "未设置打印机"}
    try:
        import win32print  # noqa: PLC0415

        handle = win32print.OpenPrinter(name)
        try:
            win32print.ClosePrinter(handle)
        except Exception:
            pass
        return {"exists": True, "message": "打印队列正常"}
    except Exception as exc:  # noqa: BLE001
        return {"exists": False, "message": "找不到打印队列（%s）" % str(exc)[:100]}


def fetch_cloud_state(cfg: StationConfig, *, timeout: float = 4.0) -> dict[str, Any]:
    """读云端 `/api/station/state`（只读）。失败返回 success=False，不抛异常。"""
    url = cfg.api_url.rstrip("/") + "/api/station/state?client_id=" + urllib.parse.quote(
        cfg.station_id
    )
    request = urllib.request.Request(url, headers={
        "Accept": "application/json",
        "X-Station-API": "1",
        "X-Printer-Token": cfg.token,
        "X-Station-Id": cfg.station_id,
        "User-Agent": "hn-station-status-ui/0.2",
    })
    try:
        with urllib.request.urlopen(request, timeout=timeout) as response:
            raw = response.read(1_000_000)
        obj = json.loads(raw.decode("utf-8", errors="replace"))
        if not isinstance(obj, dict) or not obj.get("success"):
            return {"success": False, "error": "云端返回失败：%s" % str(
                (obj or {}).get("message", "unknown") if isinstance(obj, dict) else "unknown"
            )[:160]}
        station = obj.get("station") if isinstance(obj.get("station"), dict) else {}
        status = str(obj.get("status") or station.get("status") or "")
        online = obj.get("online")
        if online is None:
            online = station.get("online")
        if online is None:
            online = status == "online"
        paused = bool(obj.get("paused") or status == "paused")
        take_orders = bool(obj.get("take_orders"))
        raw_claiming = obj.get("claiming")
        if raw_claiming is None:
            raw_claiming = station.get("claiming")
        if raw_claiming is None:
            # 兼容老后端未下发 claiming 字段：未暂停时 take_orders 等价于 claiming
            claiming = bool(take_orders) if not paused else None
        else:
            claiming = bool(raw_claiming)
        caps = obj.get("capabilities")
        if not isinstance(caps, dict):
            caps = station.get("capabilities") if isinstance(station.get("capabilities"), dict) else {}
        auto_start = obj.get("auto_start")
        if auto_start is None:
            auto_start = caps.get("auto_start", True)
        awaiting_flip = obj.get("awaiting_flip")
        if not isinstance(awaiting_flip, dict):
            awaiting_flip = None
        pending_commands = obj.get("pending_commands")
        if not isinstance(pending_commands, list):
            pending_commands = []
        queue_preview = obj.get("queue_preview")
        if not isinstance(queue_preview, list):
            queue_preview = []
        return {
            "success": True,
            "status": status,
            "online": bool(online),
            "paused": paused,
            "pause_reason": str(obj.get("pause_reason") or ""),
            "take_orders": take_orders,
            "claiming": claiming,
            "queue_depth": int(obj.get("queue_depth") or 0),
            "max_queue": int(obj.get("max_queue") or 0),
            "last_seen": str(obj.get("last_seen") or station.get("last_seen") or ""),
            "current": obj.get("current"),
            "stage": str(obj.get("stage") or ""),
            "capabilities": dict(caps),
            "auto_start": bool(auto_start),
            "station_name": str(station.get("name") or ""),
            "owner_name": str(station.get("owner_name") or ""),
            "location": str(station.get("location") or ""),
            "awaiting_flip": awaiting_flip,
            "pending_commands": pending_commands,
            "queue_preview": queue_preview,
        }
    except urllib.error.HTTPError as exc:
        return {"success": False, "error": "HTTP %s" % exc.code}
    except Exception as exc:  # noqa: BLE001 —— 状态屏不能因网络错误崩
        return {"success": False, "error": "%s: %s" % (type(exc).__name__, str(exc)[:120])}


def describe_status(
    snap: dict[str, Any], *, cloud: dict[str, Any] | None = None,
    printer: dict[str, Any] | None = None,
) -> dict[str, str]:
    """把快照折算成主状态卡片上的 level/title/detail（纯函数，便于测试）。"""
    if not snap.get("config_ok"):
        return {"level": "error", "title": "无法读取站点配置",
                "detail": str(snap.get("error") or "station_config.json 不存在或格式错误")}
    if not snap.get("alive"):
        ago = snap.get("alive_age")
        detail = ("最近一次心跳：%s。站点任务可能未运行，或正在网络退避重试。" % _age_text(ago)
                  if ago is not None else "还没有 station.alive 心跳文件。")
        if snap.get("fault"):
            detail += " 当前还留有 FAULT：%s" % str(snap["fault"])[:160]
        return {"level": "error", "title": "站点任务未在运行", "detail": detail}
    if snap.get("fault"):
        return {"level": "error", "title": "站点已停止领单 · 需要人工处理",
                "detail": "FAULT：%s。处理打印机/出纸槽后，管理员清除 FAULT 并重启任务。" %
                          str(snap["fault"])[:300]}
    active = snap.get("active") or []
    if active:
        current = active[0]
        stg = current.get("stage")
        if stg == "awaiting_flip":
            title = "待人工翻纸 · 等待第 2 趟确认"
        elif stg == "printing_pass2":
            title = "正在打印第 2 趟"
        elif stg == "printing_pass1":
            title = "正在打印"
        else:
            title = "正在准备打印任务"
        detail = "批次 %s · 共 %d 页 · 预计 %d 张（已计 %d 张）" % (
            current.get("batch_short", "?"), current.get("page_count", 0),
            current.get("expected_sheets", 0), current.get("counted_sheets", 0),
        )
        if snap.get("dry_run"):
            detail += " · 当前为演练模式，不出纸"
        return {"level": "warn" if stg == "awaiting_flip" else "info", "title": title, "detail": detail}

    cloud_ok = bool(cloud and cloud.get("success"))
    if snap.get("dry_run"):
        detail = "演练模式（dry_run=true）不会真实出纸。"
        if cloud_ok and not cloud.get("paused") and not cloud.get("take_orders"):
            detail += " 云端尚未允许本站接单。"
        return {"level": "warn", "title": "演练模式 · 运行正常", "detail": detail}
    if cloud_ok and cloud.get("paused"):
        reason = str(cloud.get("pause_reason") or "云端状态为 paused")
        return {"level": "warn", "title": "站点已暂停接单", "detail": reason[:240]}
    if cloud_ok and not cloud.get("online"):
        return {"level": "warn", "title": "云端看不到站点在线",
                "detail": "最近云端心跳已超时；等待下一轮 print/pull 心跳。"}
    if cloud_ok and not cloud.get("take_orders"):
        return {"level": "warn", "title": "在线 · 尚未启用接单",
                "detail": "云端尚未允许本站接单（take_orders=false），不会收到订单。"}
    if printer is not None and printer.get("exists") is False and not snap.get("dry_run"):
        return {"level": "error", "title": "找不到打印队列",
                "detail": str(printer.get("message") or snap.get("printer_name") or "")}
    return {"level": "ok", "title": "正常待机",
            "detail": "等待云端订单…" if cloud_ok else "云端状态暂时读取不到，站点仍在本地运行。"}
