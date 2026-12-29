#!/usr/bin/env python
# -*- coding: utf-8 -*-
"""站点配置加载 / 保存。

设计来源：docs/常驻打印终端_设计方案_2026-12-04.md §6.2 / §10.4。
本模块只依赖标准库与 ``protocol``，不联网、不碰打印机、不依赖 PySide6。

配置 JSON 示例（``--init-config`` 生成）::

    {
      "station_id": "STATION-T3-DRYRUN",
      "station_name": "T3 dry-run station",
      "api_url": "http://127.0.0.1:5000",
      "token": "CHANGE-ME-LOCAL-TOKEN",
      "dry_run": true,
      "data_dir": "data",
      "poll_interval_seconds": 5.0,
      "http_timeout_seconds": 10.0,
      "max_tasks_per_poll": 1,
      "pull_path": "/api/pull_queued_orders",
      "event_path": "/api/station/event",
      "allow_remote": false,
      "log_level": "INFO",
      "printer_name": "",
      "paper": "A4"
    }

路径约定：
- ``data_dir`` 若为相对路径，相对 **配置文件所在目录** 解析；
- ``files/`` 预留给后续下载/转换（T3 不写）；
- ``dryrun/`` 放 dry-run PDF；
- ``logs/`` 预留，T3 只写 stderr（避免测试临时目录被日志句柄占用）；
- 账本文件固定为 ``<data_dir>/station_ledger.sqlite3``。
"""
from __future__ import annotations

import ipaddress
import json
import os
from dataclasses import dataclass, field
from pathlib import Path
from typing import Any
from urllib.parse import urlparse

try:  # 作为 ``local_print_tool.station`` 包导入
    from . import protocol as P
except ImportError:  # pragma: no cover - 兼容直接以目录形态加载
    import protocol as P  # type: ignore[no-redef]

DEFAULT_CONFIG_NAME = "station_config.json"
DEFAULT_STATION_ID = "STATION-T3-DRYRUN"
DEFAULT_TOKEN = "CHANGE-ME-LOCAL-TOKEN"
DEFAULT_API_URL = "http://127.0.0.1:5000"

_LOG_LEVELS = frozenset({"DEBUG", "INFO", "WARNING", "ERROR", "CRITICAL"})
_PAPERS = frozenset({"", "A4", "A3", "A5", "LETTER", "LEGAL", "B5"})
_DUPLEX_MODES = frozenset({"none", "auto", "manual"})


def default_config_path() -> Path:
    """默认配置：``local_print_tool/station/station_config.json``。"""
    return Path(__file__).resolve().parent / DEFAULT_CONFIG_NAME


def _as_str(obj: dict[str, Any], key: str, default: str = "") -> str:
    value = obj.get(key, default)
    if not isinstance(value, str):
        raise ValueError("配置项 %s 必须是字符串" % key)
    return value


def _as_bool(obj: dict[str, Any], key: str, default: bool) -> bool:
    value = obj.get(key, default)
    if not isinstance(value, bool):
        raise ValueError("配置项 %s 必须是布尔值 true/false" % key)
    return value


def _as_float(obj: dict[str, Any], key: str, default: float) -> float:
    value = obj.get(key, default)
    if isinstance(value, bool) or not isinstance(value, (int, float)):
        raise ValueError("配置项 %s 必须是数字" % key)
    return float(value)


def _as_int(obj: dict[str, Any], key: str, default: int) -> int:
    value = obj.get(key, default)
    if isinstance(value, bool) or not isinstance(value, int):
        raise ValueError("配置项 %s 必须是整数" % key)
    return int(value)


def _is_loopback_host(host: str) -> bool:
    host = (host or "").strip().lower()
    if host in ("localhost", "localhost."):
        return True
    if host.startswith("[") and host.endswith("]"):
        host = host[1:-1]
    if host == "::1":
        return True
    try:
        return ipaddress.ip_address(host).is_loopback
    except ValueError:
        return False


@dataclass
class StationConfig:
    """站点配置。字段名与设计方案的 config JSON 保持一致。"""

    station_id: str = ""
    station_name: str = ""
    api_url: str = DEFAULT_API_URL
    token: str = ""
    dry_run: bool = True
    data_dir: str = "data"
    poll_interval_seconds: float = 5.0
    http_timeout_seconds: float = 10.0
    max_tasks_per_poll: int = 1
    pull_path: str = "/api/pull_queued_orders"
    event_path: str = "/api/station/event"
    allow_remote: bool = False
    log_level: str = "INFO"
    # 真机打印（dry_run=False）必填：Windows 打印队列名（Get-Printer 的 Name）。
    # 名字错/被删时 print_pdf 会明确失败，绝不猜默认打印机。
    printer_name: str = ""
    # 纸张大小；空串 = 沿用驱动默认。方案 S 默认 A4。
    paper: str = "A4"
    # 站点双面能力（none=仅单面 / auto=自动双面 / manual=手动双面两趟）；默认 none 兼容旧配置。
    duplex_mode: str = "none"
    # 出纸启动方式（True=无人值守自动出纸 / False=需主机或手机端人工点「开始出纸」）。
    auto_start: bool = True
    # 手动双面第 2 趟 180° 旋转补偿（HP 1020 实测为 True）。
    second_rotate_180: bool = True
    # 运行时由 load()/save() 填充；不写进 JSON（避免机器相关的绝对路径扩散）。
    config_path: str = field(default="", repr=False, compare=False)

    # ------------------------------------------------------------------ 路径
    @property
    def data_dir_path(self) -> Path:
        raw = Path(os.path.expanduser(self.data_dir))
        if not raw.is_absolute():
            base = Path(self.config_path).resolve().parent if self.config_path else Path.cwd()
            raw = base / raw
        return raw.resolve()

    @property
    def files_dir(self) -> Path:
        return self.data_dir_path / "files"

    @property
    def dryrun_dir(self) -> Path:
        return self.data_dir_path / "dryrun"

    @property
    def logs_dir(self) -> Path:
        return self.data_dir_path / "logs"

    @property
    def ledger_path(self) -> Path:
        return self.data_dir_path / "station_ledger.sqlite3"

    def ensure_dirs(self) -> None:
        for path in (self.data_dir_path, self.files_dir, self.dryrun_dir, self.logs_dir):
            path.mkdir(parents=True, exist_ok=True)

    # ------------------------------------------------------------------ JSON
    def to_dict(self) -> dict[str, Any]:
        return {
            "station_id": self.station_id,
            "station_name": self.station_name,
            "api_url": self.api_url,
            "token": self.token,
            "dry_run": self.dry_run,
            "data_dir": self.data_dir,
            "poll_interval_seconds": self.poll_interval_seconds,
            "http_timeout_seconds": self.http_timeout_seconds,
            "max_tasks_per_poll": self.max_tasks_per_poll,
            "pull_path": self.pull_path,
            "event_path": self.event_path,
            "allow_remote": self.allow_remote,
            "log_level": self.log_level,
            "printer_name": self.printer_name,
            "paper": self.paper,
            "duplex_mode": self.duplex_mode,
            "auto_start": self.auto_start,
            "second_rotate_180": self.second_rotate_180,
        }

    @classmethod
    def from_dict(cls, obj: Any, *, config_path: str = "") -> "StationConfig":
        if not isinstance(obj, dict):
            raise ValueError("配置顶层必须是 JSON 对象")
        cfg = cls(
            station_id=_as_str(obj, "station_id"),
            station_name=_as_str(obj, "station_name"),
            api_url=_as_str(obj, "api_url", DEFAULT_API_URL),
            token=_as_str(obj, "token"),
            dry_run=_as_bool(obj, "dry_run", True),
            data_dir=_as_str(obj, "data_dir", "data"),
            poll_interval_seconds=_as_float(obj, "poll_interval_seconds", 5.0),
            http_timeout_seconds=_as_float(obj, "http_timeout_seconds", 10.0),
            max_tasks_per_poll=_as_int(obj, "max_tasks_per_poll", 1),
            pull_path=_as_str(obj, "pull_path", "/api/pull_queued_orders"),
            event_path=_as_str(obj, "event_path", "/api/station/event"),
            allow_remote=_as_bool(obj, "allow_remote", False),
            log_level=_as_str(obj, "log_level", "INFO"),
            printer_name=_as_str(obj, "printer_name", ""),
            paper=_as_str(obj, "paper", "A4"),
            duplex_mode=_as_str(obj, "duplex_mode", "none"),
            auto_start=_as_bool(obj, "auto_start", True),
            second_rotate_180=_as_bool(obj, "second_rotate_180", True),
        )
        cfg.config_path = str(Path(config_path).resolve()) if config_path else ""
        return cfg

    @classmethod
    def load(cls, path: str | os.PathLike[str] | None = None) -> "StationConfig":
        target = Path(path) if path is not None else default_config_path()
        target = target.resolve()
        try:
            text = target.read_text(encoding="utf-8-sig")
        except FileNotFoundError as exc:
            raise FileNotFoundError("配置文件不存在：%s" % target) from exc
        try:
            obj = json.loads(text)
        except json.JSONDecodeError as exc:
            raise ValueError("配置文件不是合法 JSON（%s）：%s" % (target, exc)) from exc
        cfg = cls.from_dict(obj, config_path=str(target))
        cfg.validate()
        return cfg

    def save(self, path: str | os.PathLike[str] | None = None) -> Path:
        target = Path(path) if path is not None else (
            Path(self.config_path) if self.config_path else default_config_path()
        )
        if not target.is_absolute():
            target = (Path.cwd() / target).resolve()
        self.validate()
        target.parent.mkdir(parents=True, exist_ok=True)
        text = json.dumps(self.to_dict(), ensure_ascii=False, indent=2) + "\n"
        tmp = target.with_name(target.name + ".tmp")
        with open(tmp, "w", encoding="utf-8", newline="\n") as handle:
            handle.write(text)
            handle.flush()
            os.fsync(handle.fileno())
        os.replace(tmp, target)
        self.config_path = str(target.resolve())
        return target

    # ------------------------------------------------------------------ 校验
    def validate(self) -> None:
        P.validate_station_id(self.station_id)
        if not self.token.strip():
            raise ValueError("token 不能为空")
        parsed = urlparse(self.api_url)
        if parsed.scheme not in ("http", "https"):
            raise ValueError("api_url 必须是 http:// 或 https:// 地址")
        if not parsed.hostname:
            raise ValueError("api_url 缺少主机名")
        if parsed.query or parsed.fragment:
            raise ValueError("api_url 不允许带 query/fragment")
        if not self.allow_remote and not _is_loopback_host(parsed.hostname):
            raise ValueError(
                "T3 默认只允许回环地址（127.0.0.1 / localhost / ::1）；"
                "生产部署请显式把 allow_remote 设为 true"
            )
        if not self.data_dir.strip():
            raise ValueError("data_dir 不能为空")
        if not (0.05 <= self.poll_interval_seconds <= 3600.0):
            raise ValueError("poll_interval_seconds 必须在 0.05..3600 之间")
        if not (0.1 <= self.http_timeout_seconds <= 300.0):
            raise ValueError("http_timeout_seconds 必须在 0.1..300 之间")
        if not (1 <= self.max_tasks_per_poll <= 100):
            raise ValueError("max_tasks_per_poll 必须在 1..100 之间")
        for label, value in (("pull_path", self.pull_path), ("event_path", self.event_path)):
            if not value.startswith("/") or "://" in value or "?" in value:
                raise ValueError("%s 必须是以 / 开头的纯路径" % label)
        level = self.log_level.strip().upper()
        if level not in _LOG_LEVELS:
            raise ValueError("log_level 必须是 %s 之一" % "/".join(sorted(_LOG_LEVELS)))
        self.log_level = level
        self.printer_name = self.printer_name.strip()
        self.paper = self.paper.strip().upper()
        if self.paper not in _PAPERS:
            raise ValueError("paper 必须是 %s 之一" % "/".join(sorted(x for x in _PAPERS if x)))
        self.duplex_mode = self.duplex_mode.strip().lower() or "none"
        if self.duplex_mode not in _DUPLEX_MODES:
            raise ValueError("duplex_mode 必须是 none/auto/manual 之一")
        self.auto_start = bool(self.auto_start)
        self.second_rotate_180 = bool(self.second_rotate_180)
        if not self.dry_run and not self.printer_name:
            raise ValueError(
                "dry_run=false（真机打印）必须配置 printer_name（Windows 打印队列名）；"
                "先在主机上确认 Get-Printer 的 Name，不要留空赌默认打印机"
            )


def load_config(path: str | os.PathLike[str] | None = None) -> StationConfig:
    """``StationConfig.load`` 的函数式别名。"""
    return StationConfig.load(path)


def save_config(
    config: StationConfig, path: str | os.PathLike[str] | None = None
) -> Path:
    """``StationConfig.save`` 的函数式别名。"""
    return config.save(path)


__all__ = [
    "DEFAULT_API_URL",
    "DEFAULT_CONFIG_NAME",
    "DEFAULT_STATION_ID",
    "DEFAULT_TOKEN",
    "StationConfig",
    "default_config_path",
    "load_config",
    "save_config",
]
