# -*- coding: utf-8 -*-
"""运行标记：判断「上一次是不是正常退出」。

现场（2026-12-02）：某台机器的 print_config.json 被外部截成 0 字节，客户端重启后
整体退回出厂默认值（云端地址变成模板占位值 your-server.com，云端一直连不上）。
日志里其实已经能看出「19:44 那次之后没有退出清理」，但当时没人知道该往哪看。

这里落一个极小的标记文件（%APPDATA%\\HN打印工具\\run_state.json）：

  · 启动时写入（pid / 启动时间 / 版本）；
  · 正常退出时删除；
  · 下次启动发现它还在 ⇒ 上一次没有正常退出（崩溃 / 断电 / 被任务管理器强杀），
    由 main.py 写一条 WARNING，让日志自己把两件事连起来。

标记文件刻意**独立于 print_config.json**：配置被写坏的时候，它还能说实话。
"""
from __future__ import annotations

import json
import logging
import os
import tempfile
from datetime import datetime

logger = logging.getLogger(__name__)

MARKER_NAME = "run_state.json"


def marker_path(data_dir: str) -> str:
    """标记文件路径（data_dir = %APPDATA%\\HN打印工具）。"""
    return os.path.join(data_dir, MARKER_NAME)


def read_marker(data_dir: str) -> dict | None:
    """读上一次留下的标记；没有/读不出/结构不对 ⇒ None。"""
    path = marker_path(data_dir)
    try:
        with open(path, "r", encoding="utf-8") as f:
            data = json.load(f)
        return data if isinstance(data, dict) else None
    except FileNotFoundError:
        return None
    except Exception as e:
        logger.warning(f"运行标记读取失败（按「上次未正常退出」处理）: {e}")
        # 文件在、但读不出 ⇒ 也算"没正常退出"的证据，返回一个占位 dict
        return {"started_at": "", "pid": "", "unreadable": True}


def _write_marker(path: str, payload: dict) -> None:
    """原子写（tmp + os.replace），失败向上抛。"""
    os.makedirs(os.path.dirname(path) or ".", exist_ok=True)
    fd, tmp = tempfile.mkstemp(dir=os.path.dirname(path) or ".", suffix=".tmp")
    try:
        with os.fdopen(fd, "w", encoding="utf-8") as f:
            json.dump(payload, f, ensure_ascii=False)
        os.replace(tmp, path)
    except Exception:
        try:
            os.remove(tmp)
        except OSError:
            pass
        raise


def begin_run(data_dir: str, version: str = "") -> dict | None:
    """启动时调用：先读上次的标记（返回给调用方报警），再写入「本次运行中」的标记。

    返回：上一次留下的标记 dict（= 上次没正常退出）；首次启动/上次正常退出 ⇒ None。
    """
    previous = read_marker(data_dir)
    payload = {
        "pid": os.getpid(),
        "started_at": datetime.now().strftime("%Y-%m-%d %H:%M:%S"),
        "version": str(version or ""),
        "argv0": os.path.abspath(os.sys.argv[0]) if os.sys.argv else "",
    }
    _write_marker(marker_path(data_dir), payload)
    return previous


def end_run(data_dir: str) -> None:
    """正常退出时调用：删掉标记。删不掉只记日志，不影响退出。"""
    path = marker_path(data_dir)
    try:
        os.remove(path)
    except FileNotFoundError:
        pass
    except Exception as e:
        logger.warning(f"清除运行标记失败: {e}")
