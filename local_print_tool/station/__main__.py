#!/usr/bin/env python
# -*- coding: utf-8 -*-
"""站点 agent CLI（方案 S 单面自动；dry-run / 真机打印，不做面板、不做取件码）。

用法（仓库根目录）::

    python -m local_print_tool.station --init-config
    python -m local_print_tool.station --dry-run --once
    python -m local_print_tool.station --once               # 真机打印一轮（配置 dry_run=false）
    python -m local_print_tool.station                      # 常驻轮询

``--once`` 只跑一轮：启动补发 → 恢复遗留批次 → 拉单 → dry-run → 回报；
打印结果以 JSON 打到 stdout，进程退出码 0（网络失败也只是一轮失败，由下一轮重试）。
"""
from __future__ import annotations

import argparse
import json
import logging
import logging.handlers
import os
import sys
from pathlib import Path

try:  # 作为包运行：python -m local_print_tool.station
    from .cloud_link import CloudLink
    from .config import (
        DEFAULT_API_URL,
        DEFAULT_STATION_ID,
        DEFAULT_TOKEN,
        StationConfig,
        default_config_path,
    )
    from .job_runner import StationRunner
    from .ledger import Ledger
except ImportError:  # pragma: no cover - 直接以脚本运行
    from cloud_link import CloudLink  # type: ignore[no-redef]
    from config import (  # type: ignore[no-redef]
        DEFAULT_API_URL,
        DEFAULT_STATION_ID,
        DEFAULT_TOKEN,
        StationConfig,
        default_config_path,
    )
    from job_runner import StationRunner  # type: ignore[no-redef]
    from ledger import Ledger  # type: ignore[no-redef]

__all__ = ["build_parser", "main"]


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(
        prog="python -m local_print_tool.station",
        description="HN 常驻站点 T3 骨架（方案 S 单面自动 + dry-run）",
    )
    parser.add_argument(
        "--config",
        default="",
        help="站点配置 JSON 路径（默认 local_print_tool/station/station_config.json）",
    )
    parser.add_argument(
        "--dry-run",
        action="store_true",
        help="强制 dry_run=true；T3 未接真机，缺省也会拒绝 dry_run=false",
    )
    parser.add_argument(
        "--once", action="store_true", help="只跑一轮（拉单/出 PDF/回报）后退出"
    )
    parser.add_argument(
        "--check",
        action="store_true",
        help="只校验配置/依赖/打印队列后退出（不联网、不领单、不打印）",
    )
    parser.add_argument(
        "--init-config",
        action="store_true",
        help="生成默认配置后退出（已存在时需配 --force）",
    )
    parser.add_argument("--force", action="store_true", help="--init-config 覆盖已有配置")
    parser.add_argument("--station-id", default="", help="--init-config 时的站点 ID")
    parser.add_argument("--token", default="", help="--init-config 时的设备 token")
    parser.add_argument("--api-url", default="", help="--init-config 时的服务端地址")
    parser.add_argument("--data-dir", default="", help="--init-config 时的数据目录")
    parser.add_argument(
        "--log-level",
        default="",
        help="覆盖配置里的日志级别（DEBUG/INFO/WARNING/ERROR/CRITICAL）",
    )
    return parser


def _configure_logging(level: str, logs_dir: Path | None = None) -> None:
    level_no = getattr(logging, level.upper(), logging.INFO)
    fmt = logging.Formatter("%(asctime)s %(levelname)s %(name)s %(message)s")
    handlers: list[logging.Handler] = [logging.StreamHandler()]
    if logs_dir is not None:
        try:
            logs_dir.mkdir(parents=True, exist_ok=True)
            fh = logging.handlers.TimedRotatingFileHandler(
                str(logs_dir / "station.log"),
                when="midnight",
                interval=1,
                backupCount=7,
                encoding="utf-8",
                delay=True,
            )
            fh.setFormatter(fmt)
            handlers.append(fh)
        except OSError as exc:
            # 日志落盘失败不能反过来把站点主流程打断；stderr 仍有一条
            print("站点文件日志不可用（仅 stderr）：%s" % exc, file=sys.stderr)
    for handler in handlers:
        handler.setFormatter(fmt)
    logging.basicConfig(level=level_no, handlers=handlers, force=True)


class _SingleInstanceLock:
    """最小单实例锁：锁住 ``<data_dir>/station.lock`` 的首字节。

    进程崩溃时由操作系统释放，不依赖“退出时删除锁文件”，避免 N100 断电后
    留下一个永远起不来的站点。T3 只用于 dry-run，但锁本身与打印无关。
    """

    def __init__(self, path: Path) -> None:
        self.path = path
        self._handle = None

    def acquire(self) -> bool:
        self.path.parent.mkdir(parents=True, exist_ok=True)
        handle = open(self.path, "a+b")
        try:
            handle.seek(0)
            if handle.read(1) == b"":
                handle.write(b"1")
                handle.flush()
                os.fsync(handle.fileno())
            handle.seek(0)
            if os.name == "nt":
                import msvcrt

                msvcrt.locking(handle.fileno(), msvcrt.LK_NBLCK, 1)
            else:  # pragma: no cover - 项目运行在 Windows，保留 POSIX 兜底
                import fcntl

                fcntl.flock(handle.fileno(), fcntl.LOCK_EX | fcntl.LOCK_NB)
        except OSError:
            handle.close()
            return False
        self._handle = handle
        return True

    def release(self) -> None:
        handle = self._handle
        if handle is None:
            return
        self._handle = None
        try:
            if os.name == "nt":
                import msvcrt

                handle.seek(0)
                msvcrt.locking(handle.fileno(), msvcrt.LK_UNLCK, 1)
            else:  # pragma: no cover
                import fcntl

                fcntl.flock(handle.fileno(), fcntl.LOCK_UN)
        except OSError:
            pass
        finally:
            handle.close()


def main(argv: list[str] | None = None) -> int:
    # pythonw 下 sys.stdout/sys.stderr 是 None；pdf_printer / converter 里有 print，
    # 直接写会把真实打印打死。任务计划用 pythonw，必须先把标准流兜住。
    if sys.stdout is None:
        sys.stdout = open(os.devnull, "w", encoding="utf-8")
    if sys.stderr is None:
        sys.stderr = open(os.devnull, "w", encoding="utf-8")
    args = build_parser().parse_args(argv)
    path = Path(args.config) if args.config else default_config_path()

    if args.init_config:
        if path.exists() and not args.force:
            print("配置文件已存在：%s（覆盖请加 --force）" % path, file=sys.stderr)
            return 2
        config = StationConfig(
            station_id=args.station_id or DEFAULT_STATION_ID,
            station_name="T3 dry-run station",
            api_url=args.api_url or DEFAULT_API_URL,
            token=args.token or DEFAULT_TOKEN,
            dry_run=True,
            data_dir=args.data_dir or "data",
        )
        try:
            written = config.save(path)
        except (ValueError, OSError) as exc:
            print("生成配置失败：%s" % exc, file=sys.stderr)
            return 2
        print("已写入配置：%s" % written)
        return 0

    if not path.exists():
        print(
            "配置文件不存在：%s\n先运行：python -m local_print_tool.station --init-config"
            % path,
            file=sys.stderr,
        )
        return 2

    try:
        config = StationConfig.load(path)
    except (ValueError, OSError) as exc:
        print("配置加载失败：%s" % exc, file=sys.stderr)
        return 2
    if args.dry_run:
        config.dry_run = True
    if args.log_level:
        config.log_level = args.log_level.upper()

    try:
        config.ensure_dirs()
    except OSError as exc:
        print("数据目录不可用：%s" % exc, file=sys.stderr)
        return 2

    if args.check:
        result: dict[str, object] = {
            "ok": True,
            "dry_run": bool(config.dry_run),
            "printer_name": config.printer_name,
            "paper": config.paper,
            "data_dir": str(config.data_dir_path),
        }
        if not config.dry_run:
            try:
                try:
                    from .printer_real import RealPrinter
                except ImportError:  # 脚本直跑部署形态
                    from printer_real import RealPrinter  # type: ignore[no-redef]

                ok, detail = RealPrinter(config.printer_name, config.paper).check_ready()
            except Exception as exc:  # noqa: BLE001
                ok, detail = False, "%s: %s" % (type(exc).__name__, exc)
            result["ok"] = bool(ok)
            result["detail"] = detail
        print(json.dumps(result, ensure_ascii=False))
        return 0 if result["ok"] else 1

    _configure_logging(config.log_level, config.logs_dir)
    lock = _SingleInstanceLock(config.data_dir_path / "station.lock")
    if not lock.acquire():
        print("已有站点实例在运行：%s" % lock.path, file=sys.stderr)
        return 1
    ledger = None
    cloud = None
    try:
        ledger = Ledger(config.ledger_path, station_id=config.station_id)
        cloud = CloudLink(config, ledger)
        runner = StationRunner(config, ledger, cloud)
        if args.once:
            summary = runner.run_once(flush_force=True)
            print(
                json.dumps(summary.as_dict(), ensure_ascii=False, indent=2),
                flush=True,
            )
            return 0
        runner.run_forever()
        return 0
    except KeyboardInterrupt:
        print("已停止（KeyboardInterrupt）", file=sys.stderr)
        return 0
    except Exception as exc:  # 启动失败明确退出码，不静默吞
        logging.getLogger("hn_station").exception("站点运行失败：%s", exc)
        return 1
    finally:
        if cloud is not None:
            cloud.close()
        if ledger is not None:
            ledger.close()
        lock.release()


if __name__ == "__main__":  # pragma: no cover
    raise SystemExit(main())
