#!/usr/bin/env python
# -*- coding: utf-8 -*-
"""站点 agent（方案 S：单面自动；dry-run 或真机打印）。

包内模块：
- :mod:`config`        站点配置 JSON 加载/保存与目录解析；
- :mod:`ledger`        SQLite 本地账本（batch 幂等 + outbox）；
- :mod:`cloud_link`    HTTP 拉单/回报 + 可注入传输层；
- :mod:`printer_dryrun` 最小合法 PDF 出纸替身（绝不碰真实打印机）；
- :mod:`printer_real`   真机打印适配（惰性 import converter / pdf_printer）；
- :mod:`job_runner`    单 worker 一轮/常驻编排；
- :mod:`protocol`      T1 协议（只读依赖，禁止修改）。

运行：``python -m local_print_tool.station --dry-run --once``（仓库根目录）。
"""
from __future__ import annotations

__version__ = "0.2.0-t4"

from .config import StationConfig, default_config_path, load_config, save_config
from .ledger import BatchRecord, Ledger, LedgerError, OutboxEntry

__all__ = [
    "BatchRecord",
    "Ledger",
    "LedgerError",
    "OutboxEntry",
    "StationConfig",
    "__version__",
    "default_config_path",
    "load_config",
    "save_config",
]
