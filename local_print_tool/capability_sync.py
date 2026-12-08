# -*- coding: utf-8 -*-
"""打印机双面能力：本地 `printer_profiles.json` ⇄ 云端设备记录的同步决策（纯逻辑）。

## 为什么要有这个模块（2026-12-08 现场）

现场那台设备（多打印机）同时装着两台打印机：
`HP LaserJet MFP M232-M237`（真自动双面）和 `HP LaserJet 1020`（无自动双面器，只有驱动
自己的「手动双面」向导）。凌晨那单 `HN20261208-0004` 打到 1020 上时，本机档案里没有这台
队列的章，工具只好信驱动 —— 1020 的驱动 `DC_DUPLEX=1` 且接受 `Duplex=2`（虚报），
于是按"自动双面"提交，实际走的是**驱动程序自带**的双面向导，而不是本工具的两趟控制器。

能力是**打印队列（机型）**的属性，不能一台电脑一个布尔值；而且人工盖的章必须能被云端记住、
再下发回任何一台重装/新装的本地工具 —— 否则每次换机器都要在设备本机再盖一次。

## 两条链路（与后端 app.py 的口径一致：manual > probe > unknown）

1. **本地 → 云端** `build_report()`：把本机**所有能说清楚的队列**（当前在役队列 + 已建档队列）
   连能力带来源一起上报。人工章发 `source="manual"`，自动探测发 `source="probe"`。
2. **云端 → 本地** `plan_updates()`：云端解析出的人工结论（`source="manual"`）写回本地档案，
   标成 `capability_source="manual"`、`verified_by="云端：<谁>"`。这样 1020 在云端被盖成
   「不支持」之后，任何一台设备上的本地工具都会自动改走两趟控制器，不必逐台手点。

## 边界（写死在这里，别放宽）

* **只同步人工结论**：`probe` 一律不写回本地 —— 驱动虚报的 true 正是这次事故的根因，
  把它当成"云端记录"写进本地档案，等于用一个撒谎的记忆覆盖另一个。
* **本地更新的章不被云端旧章覆盖**：本地 `verified_at` 不早于云端时才保留本地。
* **只改能力四件套**（`auto_duplex`/`capability_source`/`manual_duplex`/`verified_*`），
  第 1 趟页序参数（`first`/`reverse_second`/`second_rotate_180`）与速度样本一概不动 ——
  那是**本机实测**出来的，云端没有也不该有。
* 队列名一律按 `strip()` 后的键比对（档案键就是打印队列名）。
"""
from __future__ import annotations

from datetime import datetime

MANUAL = "manual"
PROBE = "probe"

# 云端同步写入时用的来源标记前缀：出问题一眼看得出"这条不是本机盖的章"
CLOUD_BY_PREFIX = "云端"
CLOUD_NOTE = "云端记录同步：由已盖章的设备上报，本机自动采纳（可在「打印机双面能力」里改回）"


def _queue_key(name) -> str:
    return str(name or "").strip()


def _now() -> str:
    return datetime.now().strftime("%Y-%m-%d %H:%M:%S")


def _strip_cloud_prefix(by: str) -> str:
    """把"云端：云端：张三"这类回填链条剥回原始确认者（否则每同步一轮就多一层前缀）。"""
    s = str(by or "").strip()
    head = CLOUD_BY_PREFIX + "："
    while s.startswith(head):
        s = s[len(head):].strip()
    return s


def build_report(profiles: dict, current_queue: str = "", identity=None) -> list:
    """本地档案 → 云端 `capabilities` 批量上报体。

    Args:
        profiles: {队列名: PrinterProfile}（`PrinterConfig.printer_profiles`）
        current_queue: 当前顶栏选中的队列（没有档案也上报一条 `auto_duplex=None`，
            让云端至少知道"这台设备在役的是哪台打印机"）
        identity: 可选的 `callable(queue) -> (driver, port)`，取不到返回 ("", "")；
            传 None 就不带驱动/端口描述（本模块不 import pywin32，便于脱离 Windows 单测）

    Returns:
        [{"queue", "auto_duplex", "source", "driver", "port", "by", "at"}, ...]
        最多 32 条（后端同口径上限），按队列名去重。
    """
    out: dict = {}
    for queue, prof in (profiles or {}).items():
        q = _queue_key(queue)
        if not q:
            continue
        verdict = getattr(prof, "auto_duplex", None)
        source = ""
        if getattr(prof, "capability_source", "") == MANUAL and isinstance(verdict, bool):
            source = MANUAL
        elif isinstance(verdict, bool):
            source = PROBE
        if not source:
            continue
        item = {
            "queue": q,
            "auto_duplex": bool(verdict),
            "source": source,
            # 回填来的章带"云端："前缀；上报时剥回原始确认者，避免云端存成"云端：云端：张三"
            "by": _strip_cloud_prefix(getattr(prof, "verified_by", ""))[:30],
            "at": str(getattr(prof, "verified_at", "") or ""),
        }
        driver, port = _identity(identity, q)
        if driver:
            item["driver"] = driver
        if port:
            item["port"] = port
        out[q] = item
    # 当前在役队列没档案也要报：只带队列名 + "未确认"，绝不带 auto_duplex=False
    # （未确认 ≠ 确认不支持，后者会让他人设备误以为必须翻纸）
    q = _queue_key(current_queue)
    if q and q not in out:
        item = {"queue": q, "auto_duplex": None, "source": PROBE, "by": "", "at": ""}
        driver, port = _identity(identity, q)
        if driver:
            item["driver"] = driver
        if port:
            item["port"] = port
        out[q] = item
    return list(out.values())[:32]


def _identity(identity, queue: str) -> tuple:
    if not callable(identity):
        return ("", "")
    try:
        driver, port = identity(queue)
        return (str(driver or "")[:120], str(port or "")[:120])
    except Exception:
        return ("", "")


def plan_updates(cloud_caps: dict, profiles: dict) -> list:
    """云端能力表 → 要写回本地的档案更新（`[{"queue", "values"}]`，空表 = 不用动）。

    Args:
        cloud_caps: `printer_state`/`/api/printer/devices` 里的 `capabilities`：
            {队列名: {"auto_duplex": bool|None, "source": "manual|probe|unknown",
                      "verified_by": str, "verified_at": str}}
        profiles: 本机现有档案 {队列名: PrinterProfile}

    Returns:
        [{"queue": 队列名, "values": update_profile 的 kwargs}, ...]
    """
    if not isinstance(cloud_caps, dict):
        return []
    profiles = profiles or {}
    updates: list = []
    for raw_queue, cap in cloud_caps.items():
        q = _queue_key(raw_queue)
        if not q or not isinstance(cap, dict):
            continue
        verdict = cap.get("auto_duplex")
        if not isinstance(verdict, bool):
            continue
        # 只采纳人工结论（云端 manual 层 = 有人真的看过这台机器）
        if str(cap.get("source") or "") != MANUAL:
            continue
        local = profiles.get(q)
        if local is not None:
            if getattr(local, "capability_source", "") == MANUAL:
                if getattr(local, "auto_duplex", None) is verdict:
                    continue                      # 结论一致，不需要改（保留本机的确认者/时间）
                local_at = str(getattr(local, "verified_at", "") or "")
                cloud_at = str(cap.get("verified_at", "") or "")
                if local_at and cloud_at and local_at >= cloud_at:
                    continue                      # 本机的章更新 ⇒ 云端旧章不许翻案
        by = str(cap.get("verified_by", "") or "").strip()[:30]
        values = {
            "auto_duplex": verdict,
            "capability_source": MANUAL,
            "manual_duplex": (not verdict),      # 不支持自动双面 ⇒ 走程序自己的两趟控制器
            "verified_at": str(cap.get("verified_at", "") or "") or _now(),
            "verified_by": (f"{CLOUD_BY_PREFIX}：{by}" if by else CLOUD_BY_PREFIX),
            "note": CLOUD_NOTE,
        }
        updates.append({"queue": q, "values": values})
    return updates


def caps_signature(cloud_caps: dict) -> tuple:
    """云端能力表的内容签名（GUI 用来避免同一次推送反复写盘）。"""
    if not isinstance(cloud_caps, dict):
        return ()
    return tuple(sorted(
        (str(q), str((c or {}).get("source", "")), str((c or {}).get("auto_duplex")),
         str((c or {}).get("verified_at", "")))
        for q, c in cloud_caps.items() if isinstance(c, dict)))
