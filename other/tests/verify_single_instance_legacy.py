#!/usr/bin/env python
# -*- coding: utf-8 -*-
"""隔离探针 · 单实例锁必须检查旧名互斥体（Y4）

背景：旧版（无 SID 后缀）进程持有 `Local\\HN_Print_Tool_SingleInstance_Mutex` 时，
新版如果只在自己带 SID 的新锁“已存在”时才检查旧名，新锁新建成功就会直接返回 True
⇒ 新旧两个进程同时跑，抢 print_config.json / 攒批清单 / pdf_cache。

本脚本用**每次运行唯一的测试互斥体名**（模块常量临时替换，不碰真实单实例锁名），
实际调用 `single_instance.acquire()` 验证：
  1. 旧名互斥体被持有时，acquire 必须返回 False（即使新锁是新建成功）；
  2. 旧名不存在时，探测旧名临时建出的句柄必须立刻关闭（否则后续重试/回退会误判）；
  3. 新锁已存在（另一个新版实例在跑）时仍返回 False；通知置前被调用一次；
  4. acquire 失败时不留下任何新锁句柄，允许下一次重试/启动。

    python other/tests/verify_single_instance_legacy.py   # exit 0 = 全绿
"""
from __future__ import annotations

import os
import sys
import uuid
from contextlib import contextmanager

sys.stdout.reconfigure(encoding="utf-8", errors="replace")
sys.stderr.reconfigure(encoding="utf-8", errors="replace")

if os.name != "nt":
    print("[HN-SKIP] 单实例命名互斥体只在 Windows 上生效")
    sys.exit(0)

REPO = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
LOCAL_TOOL = os.path.join(REPO, "local_print_tool")
sys.path.insert(0, LOCAL_TOOL)

import single_instance as si  # noqa: E402

failures: list[str] = []


def check(name: str, cond: bool, detail: str = "") -> None:
    if not cond:
        failures.append(name)
    print(f"[{'PASS' if cond else 'FAIL'}] {name}" + (f" -- {detail}" if detail else ""))


def close_handle(handle) -> None:
    if handle:
        si._kernel32.CloseHandle(handle)


def reset_globals() -> None:
    """只清理本测试进程里 acquire 留下的句柄/记录，不动真实进程状态。"""
    for attr in ("_mutex_handle", "_front_event"):
        handle = getattr(si, attr, None)
        if handle:
            si._kernel32.CloseHandle(handle)
            setattr(si, attr, None)
    si._MUTEX_NAME = ""
    si._EVENT_NAME = ""


def hold_mutex(name: str):
    """创建并持有命名互斥体；返回 (handle, GetLastError 值)。"""
    handle = si._kernel32.CreateMutexW(None, False, name)
    return handle, si._kernel32.GetLastError()


@contextmanager
def patched_names(legacy_name: str, mutex_names: list[str], event_names: list[str]):
    """把单实例模块的命名/通知函数临时替换为本次探针专用值，退出时还原。"""
    saved = (
        si._LEGACY_MUTEX_NAME, si._LEGACY_EVENT_NAME,
        list(si._MUTEX_NAMES), list(si._EVENT_NAMES), si._notify_front,
    )
    notified: list[str] = []

    def _record_notify() -> None:
        notified.append("front")

    reset_globals()
    si._LEGACY_MUTEX_NAME = legacy_name
    si._LEGACY_EVENT_NAME = legacy_name.replace("Mutex", "Event")
    si._MUTEX_NAMES = list(mutex_names)
    si._EVENT_NAMES = list(event_names)
    si._notify_front = _record_notify
    try:
        yield notified
    finally:
        reset_globals()
        (si._LEGACY_MUTEX_NAME, si._LEGACY_EVENT_NAME,
         si._MUTEX_NAMES, si._EVENT_NAMES, si._notify_front) = saved


def main() -> int:
    print("=== 静态：Global→Local 回退 / SID / 旧名常量保持 ===")
    check("命名空间顺序为 Global 然后 Local（Global 失败才回退 Local）",
          len(si._MUTEX_NAMES) == 2
          and si._MUTEX_NAMES[0].startswith("Global\\")
          and si._MUTEX_NAMES[1].startswith("Local\\"),
          repr(si._MUTEX_NAMES))
    check("名字带用户 SID（同一用户跨会话互斥）且保留旧名常量",
          si._SID_SUFFIX in si._MUTEX_NAMES[0]
          and si._LEGACY_MUTEX_NAME == "Local\\HN_Print_Tool_SingleInstance_Mutex")
    src = open(os.path.join(LOCAL_TOOL, "single_instance.py"),
               encoding="utf-8").read()
    check("降级放行策略保留（两个命名空间都建不出来才 return True）",
          "所有命名空间都创建失败" in src and src.count("return True") >= 2)

    tag = f"{os.getpid()}_{uuid.uuid4().hex[:8]}"
    legacy_name = f"Local\\HN_SI_Probe_Legacy_{tag}"
    mutex_names = [f"Global\\HN_SI_Probe_Mutex_G_{tag}",
                   f"Local\\HN_SI_Probe_Mutex_L_{tag}"]
    event_names = [f"Global\\HN_SI_Probe_Event_G_{tag}",
                   f"Local\\HN_SI_Probe_Event_L_{tag}"]

    print("\n=== 1. 旧名互斥体被旧版进程持有 → 新版 acquire 必须 False ===")
    legacy_handle, legacy_err = hold_mutex(legacy_name)
    check("探针先成功持有旧名互斥体（新建成功，不是已存在）",
          bool(legacy_handle) and legacy_err != si.ERROR_ALREADY_EXISTS,
          f"handle={legacy_handle!r} err={legacy_err}")
    try:
        with patched_names(legacy_name, mutex_names, event_names) as notified:
            result = si.acquire(retries=2, retry_delay=0.01)
            check("★ 持旧名互斥体时 acquire 返回 False", result is False,
                  f"result={result!r}")
            check("失败时不持有任何新锁句柄（_mutex_handle 为空）",
                  not si._mutex_handle, repr(si._mutex_handle))
            check("按 retry 语义耗尽后通知既有实例置前一次",
                  len(notified) == 1, f"notify={len(notified)}")
            leaked = []
            for name in mutex_names:
                probe, err = hold_mutex(name)
                if err == si.ERROR_ALREADY_EXISTS:
                    leaked.append(name)
                close_handle(probe)
            check("失败路径没有残留新锁句柄（下一次 acquire 不被自己挡住）",
                  not leaked, repr(leaked))
    finally:
        close_handle(legacy_handle)

    print("\n=== 2. 旧名不存在 → acquire True，且自建旧名句柄立刻关闭 ===")
    tag2 = f"{os.getpid()}_{uuid.uuid4().hex[:8]}"
    legacy2 = f"Local\\HN_SI_Probe_Legacy_{tag2}"
    mutexes2 = [f"Global\\HN_SI_Probe_Mutex_G_{tag2}",
                f"Local\\HN_SI_Probe_Mutex_L_{tag2}"]
    events2 = [f"Global\\HN_SI_Probe_Event_G_{tag2}",
               f"Local\\HN_SI_Probe_Event_L_{tag2}"]
    with patched_names(legacy2, mutexes2, events2) as notified:
        ok = si.acquire(retries=1, retry_delay=0.01)
        check("旧名不存在且新锁可建 → acquire True", ok is True, repr(ok))
        check("成功持有新锁并记录生效命名",
              bool(si._mutex_handle) and si._MUTEX_NAME in mutexes2,
              f"name={si._MUTEX_NAME!r}")
        check("成功创建置前通知事件", bool(si._front_event))
        probe, err = hold_mutex(legacy2)
        check("★ 探测旧名时自建的旧名句柄已关闭（不留给后续检查误判）",
              bool(probe) and err != si.ERROR_ALREADY_EXISTS,
              f"handle={probe!r} err={err}")
        close_handle(probe)
        check("成功路径没有误通知置前", not notified, repr(notified))

    print("\n=== 3. 新锁已被另一个新版实例持有 → acquire 仍 False ===")
    tag3 = f"{os.getpid()}_{uuid.uuid4().hex[:8]}"
    legacy3 = f"Local\\HN_SI_Probe_Legacy_{tag3}"
    mutexes3 = [f"Global\\HN_SI_Probe_Mutex_G_{tag3}",
                f"Local\\HN_SI_Probe_Mutex_L_{tag3}"]
    events3 = [f"Global\\HN_SI_Probe_Event_G_{tag3}",
               f"Local\\HN_SI_Probe_Event_L_{tag3}"]
    held_handles = []
    for name in mutexes3:
        handle, err = hold_mutex(name)
        if handle and err != si.ERROR_ALREADY_EXISTS:
            held_handles.append(handle)
    check("探针至少持有一个新锁命名（模拟已有新版实例）", bool(held_handles))
    try:
        with patched_names(legacy3, mutexes3, events3) as notified:
            result3 = si.acquire(retries=1, retry_delay=0.01)
            check("新锁已存在时 acquire 返回 False", result3 is False, repr(result3))
            check("新锁冲突同样触发通知置前一次", len(notified) == 1,
                  f"notify={len(notified)}")
            check("失败后不持有新锁句柄", not si._mutex_handle)
    finally:
        for handle in held_handles:
            close_handle(handle)

    print()
    if failures:
        print(f"存在失败项 ❌ {len(failures)} 项：" + "、".join(failures))
        return 1
    print("全部通过 ✅ 单实例旧名互斥体检查（Y4）")
    return 0


if __name__ == "__main__":
    sys.exit(main())
