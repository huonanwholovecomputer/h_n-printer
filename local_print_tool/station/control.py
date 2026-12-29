#!/usr/bin/env python
# -*- coding: utf-8 -*-
"""HN 常驻站点 · 主机控制台业务操作层（无 Tk 依赖，可独立单测）。

职责边界：
- 本模块只执行「人工操作指令」：启停接单、暂停/恢复、能力申报与所有者绑定、
  同级打印指令（start_print / flip_confirm / flip_skip）、本机配置修改与 FAULT 清理。
- 不碰后台 `station` 打印守护进程的内存状态，不直接操作打印作业或账本写锁；
  所有云端操作与移动端管理页走同一套云端 API，确保双端状态同步。
- token 只放在请求头，绝不写进返回值、异常文案或日志。
"""
from __future__ import annotations

import json
import os
import urllib.error
import urllib.request
import uuid
from dataclasses import dataclass, field
from pathlib import Path
from typing import Any

try:  # 作为 local_print_tool.station 包导入
    from .config import StationConfig
    from .status_snapshot import check_printer_queue
except ImportError:  # pragma: no cover - 部署形态（station 目录直跑）
    from config import StationConfig  # type: ignore[no-redef]
    from status_snapshot import check_printer_queue  # type: ignore[no-redef]

DUPLEX_CHOICES = (
    ("none", "仅单面（拒接双面单）"),
    ("auto", "自动双面（无人值守）"),
    ("manual", "手动双面（第 2 趟人工翻纸）"),
)
DUPLEX_VALUES = frozenset(k for k, _ in DUPLEX_CHOICES)
PAPER_CHOICES = ("A4", "A3", "A5", "B5", "LETTER", "LEGAL", "")
CONTROL_COMMANDS = frozenset({
    "start_print",
    "flip_confirm",
    "flip_skip",
    "pause",
    "resume",
})


@dataclass(frozen=True)
class ControlResult:
    ok: bool
    message: str
    code: str = ""
    status: int = 0
    data: dict[str, Any] = field(default_factory=dict)


def _sanitize_text(text: str, secret: str) -> str:
    out = str(text or "")
    sec = str(secret or "").strip()
    if sec and sec in out:
        out = out.replace(sec, "***")
    return out


def _post_json(
    cfg: StationConfig,
    path: str,
    payload: dict[str, Any],
    *,
    station_api: bool = False,
    timeout: float = 6.0,
) -> ControlResult:
    url = cfg.api_url.rstrip("/") + path
    body = json.dumps(payload, ensure_ascii=False).encode("utf-8")
    headers = {
        "Accept": "application/json",
        "Content-Type": "application/json; charset=utf-8",
        "X-Printer-Token": cfg.token,
        "X-Client-Id": cfg.station_id,
        "User-Agent": "hn-station-console/0.3",
    }
    if station_api:
        headers["X-Station-API"] = "1"
        headers["X-Station-Id"] = cfg.station_id

    req = urllib.request.Request(url, data=body, headers=headers, method="POST")
    try:
        with urllib.request.urlopen(req, timeout=float(timeout)) as resp:
            status = int(resp.status)
            raw = resp.read(1_000_000)
    except urllib.error.HTTPError as exc:
        status = int(exc.code)
        try:
            raw = exc.read(500_000)
        except Exception:
            raw = b""
        obj = _try_json(raw)
        code = str(obj.get("code") or "")
        msg = str(obj.get("message") or ("HTTP %d" % status))
        return ControlResult(
            ok=False,
            message=_sanitize_text(msg, cfg.token),
            code=code,
            status=status,
            data={},
        )
    except Exception as exc:  # noqa: BLE001
        return ControlResult(
            ok=False,
            message=_sanitize_text("网络错误：%s" % exc, cfg.token),
            code="NETWORK_ERROR",
            status=0,
            data={},
        )

    obj = _try_json(raw)
    if not isinstance(obj, dict):
        return ControlResult(
            ok=False,
            message="服务端返回格式异常（HTTP %d）" % status,
            code="BAD_RESPONSE",
            status=status,
            data={},
        )
    ok = bool(obj.get("success"))
    msg = str(obj.get("message") or ("操作成功" if ok else "操作失败"))
    code = str(obj.get("code") or "")
    return ControlResult(
        ok=ok,
        message=_sanitize_text(msg, cfg.token),
        code=code,
        status=status,
        data=obj,
    )


def _try_json(raw: bytes) -> dict[str, Any]:
    if not raw:
        return {}
    try:
        parsed = json.loads(raw.decode("utf-8", errors="replace"))
        return parsed if isinstance(parsed, dict) else {}
    except ValueError:
        return {}


# ------------------------------------------------------------------ 云端控制动作


def set_claiming(
    cfg: StationConfig,
    enable: bool,
    *,
    timeout: float = 6.0,
) -> ControlResult:
    """启用或关闭站点云端接单（直接影响 /api/claiming_devices 与工作台下拉列表）。"""
    if enable:
        res = _post_json(
            cfg,
            "/api/printer/claim",
            {
                "client_id": cfg.station_id,
                "device_name": cfg.station_name or cfg.station_id,
            },
            station_api=False,
            timeout=timeout,
        )
        if res.ok:
            return ControlResult(
                ok=True,
                message="已启用接单：工作台与移动端现在可选择本站",
                status=res.status,
                data=res.data,
            )
        return res

    res = _post_json(
        cfg,
        "/api/printer/release",
        {"client_id": cfg.station_id},
        station_api=False,
        timeout=timeout,
    )
    if res.ok:
        return ControlResult(
            ok=True,
            message="已停止接单：本站已从接单列表中移除",
            status=res.status,
            data=res.data,
        )
    return res


def pause_station(
    cfg: StationConfig,
    reason: str = "",
    *,
    mode: str = "soft",
    timeout: float = 6.0,
) -> ControlResult:
    """暂停接单（保留在接单列表中，但停止领取新任务）。"""
    clean_mode = str(mode or "soft").strip().lower()
    if clean_mode not in ("soft", "hard"):
        clean_mode = "soft"
    res = _post_json(
        cfg,
        "/api/station/pause",
        {
            "station_id": cfg.station_id,
            "reason": str(reason or "").strip()[:200],
            "mode": clean_mode,
        },
        station_api=True,
        timeout=timeout,
    )
    if res.ok:
        note = ("（%s）" % str(reason).strip()[:40]) if str(reason or "").strip() else ""
        return ControlResult(
            ok=True,
            message="站点已暂停接单%s" % note,
            status=res.status,
            data=res.data,
        )
    return res


def resume_station(cfg: StationConfig, *, timeout: float = 6.0) -> ControlResult:
    """恢复接单（清除暂停态；故障态需另行处理 FAULT）。"""
    res = _post_json(
        cfg,
        "/api/station/resume",
        {"station_id": cfg.station_id},
        station_api=True,
        timeout=timeout,
    )
    if res.ok:
        return ControlResult(
            ok=True,
            message="站点已恢复接单",
            status=res.status,
            data=res.data,
        )
    return res


def bind_owner(
    cfg: StationConfig,
    owner_name: str,
    *,
    timeout: float = 6.0,
) -> ControlResult:
    """绑定站点所有者（与收支清算成员名对齐）。"""
    name = str(owner_name or "").strip()[:30]
    return _post_json(
        cfg,
        "/api/printer/bind_owner",
        {"client_id": cfg.station_id, "owner_name": name},
        station_api=False,
        timeout=timeout,
    )


def register_station(
    cfg: StationConfig,
    *,
    name: str | None = None,
    owner_name: str | None = None,
    location: str | None = None,
    duplex: str | None = None,
    auto_start: bool | None = None,
    max_queue: int | None = None,
    sync_owner_binding: bool = True,
    timeout: float = 6.0,
) -> ControlResult:
    """向云端申报站点档案与打印能力（/api/station/register）。"""
    body: dict[str, Any] = {"station_id": cfg.station_id}
    final_name = (cfg.station_name or cfg.station_id) if name is None else str(name).strip()
    if final_name:
        body["name"] = final_name[:64]
    if owner_name is not None:
        body["owner_name"] = str(owner_name).strip()[:64]
    if location is not None:
        body["location"] = str(location).strip()[:128]
    if max_queue is not None:
        try:
            mq = int(max_queue)
        except (TypeError, ValueError):
            return ControlResult(ok=False, message="队列上限必须是整数", code="INVALID_ARG")
        if not (1 <= mq <= 100):
            return ControlResult(ok=False, message="队列上限必须在 1..100 之间", code="INVALID_ARG")
        body["max_queue"] = mq

    caps: dict[str, Any] = {}
    if duplex is not None:
        dup = str(duplex).strip().lower()
        if dup not in DUPLEX_VALUES:
            return ControlResult(
                ok=False,
                message="双面能力必须是 none / auto / manual",
                code="INVALID_ARG",
            )
        caps["duplex"] = dup
    if auto_start is not None:
        caps["auto_start"] = bool(auto_start)
        body["auto_start"] = bool(auto_start)
    if caps:
        body["capabilities"] = caps

    res = _post_json(cfg, "/api/station/register", body, station_api=True, timeout=timeout)
    if not res.ok:
        return res

    # 可选同步设备表的所有者绑定（让工作台与结算页立即显示「XX的设备」）
    owner_warn = ""
    if sync_owner_binding and owner_name is not None:
        bres = bind_owner(cfg, owner_name, timeout=timeout)
        if not bres.ok:
            owner_warn = "（所有者同步失败：%s）" % bres.message
    return ControlResult(
        ok=True,
        message="站点档案与能力已同步到云端%s" % owner_warn,
        status=res.status,
        data=res.data,
    )


def send_station_command(
    cfg: StationConfig,
    command: str,
    *,
    task_id: int = 0,
    order_id: int = 0,
    batch_id: str = "",
    reason: str = "",
    source: str = "host_ui",
    cmd_id: str = "",
    timeout: float = 6.0,
) -> ControlResult:
    """下发主机与手机端同级的云端站点指令（/api/station/command）。"""
    cmd = str(command or "").strip().lower()
    if cmd not in CONTROL_COMMANDS:
        return ControlResult(ok=False, message="不支持的指令类型：%s" % cmd, code="INVALID_COMMAND")
    cid = str(cmd_id or "").strip() or ("cmd-" + uuid.uuid4().hex[:16])
    payload: dict[str, Any] = {
        "station_id": cfg.station_id,
        "command": cmd,
        "cmd_id": cid,
        "source": str(source or "host_ui").strip()[:32],
    }
    if task_id:
        payload["task_id"] = int(task_id)
    if order_id:
        payload["order_id"] = int(order_id)
    if batch_id:
        payload["batch_id"] = str(batch_id).strip()[:128]
    if reason:
        payload["reason"] = str(reason).strip()[:200]
    res = _post_json(cfg, "/api/station/command", payload, station_api=True, timeout=timeout)
    if res.ok:
        dup = bool(res.data.get("duplicate"))
        labels = {
            "start_print": "已下发「开始出纸」指令",
            "flip_confirm": "已确认翻纸，下发「继续打第 2 趟」指令",
            "flip_skip": "已下发「跳过第 2 趟（进补救）」指令",
            "pause": "已下发暂停指令",
            "resume": "已下发恢复指令",
        }
        msg = labels.get(cmd, "指令已发送")
        if dup:
            msg += "（已有同指令在执行，已自动去重）"
        return ControlResult(ok=True, message=msg, status=res.status, data=res.data)
    return res


# ------------------------------------------------------------------ 本地配置与运维动作


def list_windows_printers() -> list[str]:
    """枚举本机已安装的 Windows 打印队列名（按字母排序，无 win32print 返回空）。"""
    try:
        import win32print  # noqa: PLC0415

        flags = win32print.PRINTER_ENUM_LOCAL | win32print.PRINTER_ENUM_CONNECTIONS
        raw = win32print.EnumPrinters(flags)
        names = sorted({str(item[2]).strip() for item in raw if len(item) > 2 and item[2]})
        return [n for n in names if n]
    except Exception:  # noqa: BLE001
        return []


def update_local_config(
    config_path: str | os.PathLike[str] | None,
    *,
    dry_run: bool | None = None,
    printer_name: str | None = None,
    paper: str | None = None,
    station_name: str | None = None,
    duplex_mode: str | None = None,
    auto_start: bool | None = None,
    verify_printer_on_real: bool = True,
) -> ControlResult:
    """原子更新 station_config.json；切到真机时强校验打印队列名。"""
    try:
        cfg = StationConfig.load(config_path)
    except Exception as exc:  # noqa: BLE001
        return ControlResult(ok=False, message="读取配置失败：%s" % exc, code="CONFIG_READ_ERROR")

    changed = False
    if dry_run is not None and bool(dry_run) != bool(cfg.dry_run):
        cfg.dry_run = bool(dry_run)
        changed = True
    if printer_name is not None:
        pname = str(printer_name).strip()
        if pname != cfg.printer_name:
            cfg.printer_name = pname
            changed = True
    if paper is not None:
        pp = str(paper).strip().upper()
        if pp != cfg.paper:
            cfg.paper = pp
            changed = True
    if station_name is not None:
        sname = str(station_name).strip()[:64]
        if sname != cfg.station_name:
            cfg.station_name = sname
            changed = True
    if duplex_mode is not None:
        dm = str(duplex_mode).strip().lower()
        if dm != cfg.duplex_mode:
            cfg.duplex_mode = dm
            changed = True
    if auto_start is not None and bool(auto_start) != bool(cfg.auto_start):
        cfg.auto_start = bool(auto_start)
        changed = True

    try:
        cfg.validate()
    except ValueError as exc:
        return ControlResult(ok=False, message=str(exc), code="CONFIG_INVALID")

    printer_warn = ""
    if not cfg.dry_run and verify_printer_on_real:
        chk = check_printer_queue(cfg.printer_name)
        if chk.get("exists") is False:
            return ControlResult(
                ok=False,
                message="真机校验失败：%s" % (chk.get("message") or cfg.printer_name),
                code="PRINTER_NOT_FOUND",
            )
        if chk.get("exists") is None:
            printer_warn = "（未检测到打印机）"

    try:
        saved = cfg.save(config_path)
    except Exception as exc:  # noqa: BLE001
        return ControlResult(ok=False, message="保存配置失败：%s" % exc, code="CONFIG_SAVE_ERROR")

    note = "配置已保存（如切换了运行模式或打印机，重启站点后台任务后生效）" if changed else "本地配置无变更"
    return ControlResult(
        ok=True,
        message=note + printer_warn,
        data={"config_path": str(saved), "changed": changed, "dry_run": cfg.dry_run},
    )


def clear_fault_file(cfg: StationConfig) -> ControlResult:
    """清除 <data_dir>/FAULT 故障锁文件（需由 UI 二次确认后调用）。"""
    fault_path = cfg.data_dir_path / "FAULT"
    if not fault_path.exists():
        return ControlResult(ok=True, message="当前没有 FAULT 故障标记")
    try:
        fault_path.unlink()
    except OSError as exc:
        return ControlResult(ok=False, message="清除 FAULT 失败：%s" % exc, code="FAULT_CLEAR_FAILED")
    return ControlResult(
        ok=True,
        message="已清除 FAULT 标记（若站点任务已退出，请重启站点后台任务）",
        data={"path": str(fault_path)},
    )


def read_recent_logs(cfg: StationConfig, *, max_lines: int = 120) -> list[str]:
    """读取最近站点日志（只读，最多读尾部 128 KB）。"""
    path = cfg.logs_dir / "station.log"
    if not path.is_file():
        return []
    try:
        with open(path, "rb") as handle:
            handle.seek(0, os.SEEK_END)
            size = handle.tell()
            handle.seek(max(0, size - 131072))
            raw = handle.read()
    except OSError:
        return []
    text = raw.decode("utf-8", errors="replace")
    lines = [ln.rstrip("\r") for ln in text.splitlines() if ln.strip()]
    return lines[-max(1, int(max_lines)):]


__all__ = [
    "CONTROL_COMMANDS",
    "ControlResult",
    "DUPLEX_CHOICES",
    "DUPLEX_VALUES",
    "PAPER_CHOICES",
    "bind_owner",
    "clear_fault_file",
    "list_windows_printers",
    "pause_station",
    "read_recent_logs",
    "register_station",
    "resume_station",
    "send_station_command",
    "set_claiming",
    "update_local_config",
]
