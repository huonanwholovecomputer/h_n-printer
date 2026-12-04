#!/usr/bin/env python
# -*- coding: utf-8 -*-
"""T3 站点骨架最小 CLI（便于 e2e；不做面板、不做取件码）。

用法（仓库根目录）::

    python -m local_print_tool.station --init-config
    python -m local_print_tool.station --dry-run --once
    python -m local_print_tool.station --dry-run            # 常驻轮询

``--once`` 只跑一轮：启动补发 → 恢复遗留批次 → 拉单 → dry-run → 回报；
打印结果以 JSON 打到 stdout，进程退出码 0（网络失败也只是一轮失败，由下一轮重试）。
"""
from __future__ import annotations

import argparse
import json
import logging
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


def _configure_logging(level: str) -> None:
    logging.basicConfig(
        level=getattr(logging, level.upper(), logging.INFO),
        format="%(asctime)s %(levelname)s %(name)s %(message)s",
        force=True,
    )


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
    if not config.dry_run:
        print("T3 站点骨架只支持 dry_run=true；拒绝接真机", file=sys.stderr)
        return 2

    _configure_logging(config.log_level)
    config.ensure_dirs()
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
