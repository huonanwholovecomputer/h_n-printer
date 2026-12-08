"""spool_probe.py — 打印作业体积观测（**只读**，2026-12-08）。

用途：回答「这一单往 spooler 里塞了多少字节」。现场诊断（M232 打 220 页图文混排后
进错误态）里那条「单作业约 950MB 光栅/EMF」一直只是推算 —— 打印时顺手读一下
spooler 里本作业的 `JOB_INFO_2.Size` 就能把它变成实测值。

为什么不直接读 `C:\\Windows\\System32\\spool\\PRINTERS\\*.SPL`：
  · 那个目录默认只对**提升后的 Administrators** / SYSTEM 放行，普通用户（工具平时的进程）
    直接 Access denied；为看一眼体积去提权不值得，也不安全；
  · spooler 的 `EnumJobs(level 2)` / `GetJob(level 2)` 本来就把同一个字节数拆成
    `Size` 字段返回，**不需要任何权限**，工具里 `print_watch` 已经在这条通道上。

⚠ 口径边界（别拿这个数当「端口字节」）：
  · `Size` = spool 文件（EMF 作业体）的大小，一页 1bit 位图 ≈ 4.35MB（A4@600dpi）；
  · 驱动把 EMF 回放成 PCLm-S 后**还要压缩**，真正推到 USB 端口的字节是另一个数，
    只能用一个 `FILE:` / 本地端口队列打同一份文件来量（见 docs 里的零纸张验证方案）。
  · 作业打完（或 spool 文件被清掉）后就再也读不到，所以只能在**打印过程中/刚 EndDoc**
    时采样。

只读红线：本模块只 OpenPrinter + EnumJobs/GetJob + ClosePrinter，绝不 SetJob /
Pause / Cancel / Delete 任何作业。
"""

from __future__ import annotations

import logging

logger = logging.getLogger(__name__)


def _num(value, default: int = 0) -> int:
    try:
        return int(value or 0)
    except (TypeError, ValueError):
        return int(default)


def normalize_job(info) -> dict:
    """把一条 JOB_INFO_2（pywin32 的 dict / 普通映射）收敛成统一形状。

    ⚠ 真机上 pywin32 给的键名就是 `JobId` / `pDocument` / `Size` / `PagesPrinted` 这套
    首字母大写的名字（见 print_watch.py 里同一批字段的注释），不要按 Python 习惯写 snake_case。
    """
    get = info.get if hasattr(info, "get") else (lambda _k, _d=None: None)
    return {
        "job_id": _num(get("JobId", 0)),
        "document": str(get("pDocument", "") or ""),
        "size": _num(get("Size", 0)),
        "pages_printed": _num(get("PagesPrinted", 0)),
        "total_pages": _num(get("TotalPages", 0)),
        "status": _num(get("Status", 0)),
    }


def pick_job(jobs: list[dict], title: str = "") -> dict:
    """从队列里挑出「本作业」；挑不到返回 {}。

    顺序：① 作业名完全相等；② 作业名前缀（驱动可能把名字截断）；③ 什么都不匹配时退回
    `JobId` 最大的那条 —— 我们是在 EndDoc 之后立刻采样，最新提交的那条就是自己
    （店里同一时刻只有一个工具在往队列里发作业）。拿不到就返回 {}，调用方只是不打日志。
    """
    if not jobs:
        return {}
    t = (title or "").strip()
    if t:
        for job in jobs:
            if job.get("document") == t:
                return job
        for job in jobs:
            if str(job.get("document") or "").startswith(t):
                return job
    return max(jobs, key=lambda j: j.get("job_id", 0))


def read_jobs(printer_name: str = "") -> list[dict]:
    """读队列里全部作业的 JOB_INFO_2（**只读**）。失败/没有 pywin32 → 返回 []。"""
    try:
        import win32print
    except ImportError:
        return []
    try:
        printer = printer_name or win32print.GetDefaultPrinter()
        handle = win32print.OpenPrinter(printer)
        try:
            try:
                raw = win32print.EnumJobs(handle, 0, -1, 2) or []
            except TypeError:          # 个别 pywin32 版本不接受 -1 表示"全部"
                raw = win32print.EnumJobs(handle, 0, 9999, 2) or []
        finally:
            win32print.ClosePrinter(handle)
        return [normalize_job(j) for j in raw]
    except Exception as e:             # noqa: BLE001 —— 观测失败绝不影响打印
        logger.debug(f"读取 spooler 作业体积失败（忽略）: {e}")
        return []


def probe_job_size(printer_name: str = "", title: str = "") -> dict:
    """本作业的 spool 体积与驱动回报页数；读不到返回 {}。"""
    return pick_job(read_jobs(printer_name), title)


def describe_probe(job: dict, sides: int = 0) -> str:
    """给日志/界面看的一行（拿不到体积返回空串，调用方据此不打日志）。

    ⚠ 不许出现 Markdown 星号（界面文案硬规矩）。
    """
    try:
        size = int((job or {}).get("size") or 0)
    except (TypeError, ValueError):
        size = 0
    if size <= 0:
        return ""
    mb = size / (1024 * 1024)
    n = max(1, int(sides or 0))
    line = f"作业体 {mb:.1f} MB"
    if sides:
        line += f"（{int(sides)} 面，{mb / n:.2f} MB/面）"
    printed = int((job or {}).get("pages_printed") or 0)
    total = int((job or {}).get("total_pages") or 0)
    if printed or total:
        line += f"；驱动回报已印 {printed}/{total or '?'} 面"
    return line
