"""verify_big_job_guard.py — 「大作业保护（分块提交 + 提交前状态闸门）」验收。

背景（2026-12-08 现场）：一张单报了 220 页图文混排，整单只走一个 StartDoc、600dpi
单色 1bit（每页约 4.35MB 光栅）；HP LaserJet MFP M232-M237（PCLm-S、USB001）打出几十页
后进「异常/已停止」，断电才恢复。软件侧不改画质的两条保护都落在 pdf_printer：

  ① 超过阈值的大单按块提交（每块一个 StartDoc/EndDoc，块间停顿）；
  ② 提交前查 GetPrinter 状态位，硬错误就不下发（已出纸则只停后续分块）。

判定（退出码 0 = 通过）：
  ① plan_job_chunks 纯逻辑：阈值/块大小/双面偶数切/不分块场景/覆盖完整；
  ② describe_status_bits 纯逻辑：本地端口 vs 网络端口的「离线」取舍、只拦硬错误；
  ③ 真实管线（伪 win32 设备层 + 内存 DC，不出纸）：
     · 20 面 / 每块 6 面 → 4 个 StartDoc、4 个 EndDoc、20 页；
     · 双面时每块（除最后一块）面数为偶数；
     · pages_override（手动双面/攒批）→ 永远 1 个作业；
     · 虚拟打印机 → 永远 1 个作业；
     · chunk_sides=0 → 1 个作业（关闭 = 旧行为）；
     · 块间停顿真的发生。
  ④ 状态闸门：
     · 首块前就报卡纸 → 返回失败、一句都没出（StartDoc=0）；
     · 打到第二块才报卡纸 → 已出纸 ⇒ PARTIAL 标记（上层不会整单重打）；
     · USB 端口报「离线」→ 拒打；网络端口报「离线」→ 只警告、照打。

用法：python other/tests/verify_big_job_guard.py
"""

from __future__ import annotations

import contextlib
import ctypes
import os
import sys
import tempfile
import time
import types

sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "..", "local_print_tool"))

import fitz

import pdf_printer as pp

FAILS = []


def check(name: str, cond: bool, detail: str = ""):
    if cond:
        print(f"  ✓ {name}" + (f"  [{detail}]" if detail else ""))
    else:
        print(f"  ✗ {name}" + (f"  [{detail}]" if detail else ""))
        FAILS.append(name)


# ============================================================
# ① plan_job_chunks 纯逻辑
# ============================================================
print("[1] plan_job_chunks 纯逻辑")

spans = pp.plan_job_chunks(220, "off", chunk_sides=40, threshold=60)
check("220 面 / 每块 40 / 阈值 60 → 6 块", len(spans) == 6, str(spans))
check("块面数 40/40/40/40/40/20", [e - s for s, e in spans] == [40, 40, 40, 40, 40, 20], str(spans))
check("段首尾相接、覆盖 0..220",
      spans[0][0] == 0 and spans[-1][1] == 220
      and all(spans[i][1] == spans[i + 1][0] for i in range(len(spans) - 1)), str(spans))

spans = pp.plan_job_chunks(60, "off", chunk_sides=40, threshold=60)
check("刚好等于阈值 → 不分块", spans == [(0, 60)], str(spans))

spans = pp.plan_job_chunks(61, "off", chunk_sides=40, threshold=60)
check("超过阈值 1 面就开始分块", len(spans) == 2 and spans[1] == (40, 61), str(spans))

spans = pp.plan_job_chunks(220, "on", chunk_sides=41, threshold=60)
_par = [e - s for s, e in spans]
check("双面 + 奇数块大小 → 自动取偶数（40）", all(n % 2 == 0 for n in _par[:-1]), str(_par))
check("双面分块仍然覆盖整单", sum(_par) == 220, str(_par))

check("split_allowed=False（手动双面/攒批/虚拟打印机）→ 一整块",
      pp.plan_job_chunks(220, "off", chunk_sides=40, threshold=60, split_allowed=False) == [(0, 220)])
check("chunk_sides=0 → 关闭分块", pp.plan_job_chunks(220, "off", chunk_sides=0) == [(0, 220)])
check("total<=0 → 空列表", pp.plan_job_chunks(0) == [])
check("块大小大于整单 → 不分块", pp.plan_job_chunks(30, "off", chunk_sides=40, threshold=10) == [(0, 30)])
check("坏参数不抛异常（'abc' 回落默认）",
      bool(pp.plan_job_chunks(100, "off", chunk_sides="abc", threshold="abc")))

# ============================================================
# ② describe_status_bits 纯逻辑
# ============================================================
print("[2] 状态位判据")
JAM, OFFLINE, LB, PUNT, PRINTING = 0x00000008, 0x00000080, 0x00000010, 0x00080000, 0x00000400

check("卡纸（USB）→ 拦", pp.describe_status_bits(JAM, "USB001")["blocking"] == ["卡纸"])
check("缺纸（USB）→ 拦", pp.describe_status_bits(LB, "USB001")["blocking"] == ["缺纸"])
check("离线（USB001）→ 拦（本地端口可信）",
      pp.describe_status_bits(OFFLINE, "USB001")["blocking"] == ["离线"])
check("离线（WSD 网络端口）→ 只警告，不拦",
      pp.describe_status_bits(OFFLINE, "WSD-abc")["blocking"] == [])
check("网络端口的离线进 warnings",
      any("离线" in w for w in pp.describe_status_bits(OFFLINE, "IP_192.168.0.9")["warnings"]))
check("正在打印（0x400）→ 不拦", pp.describe_status_bits(PRINTING, "USB001")["blocking"] == [])
check("页面过于复杂（PAGE_PUNT）→ 只警告（纸可能已经出了）",
      pp.describe_status_bits(PUNT, "USB001")["blocking"] == []
      and any("页面过于复杂" in w for w in pp.describe_status_bits(PUNT, "USB001")["warnings"]))
check("状态 0 → 不拦", pp.describe_status_bits(0, "USB001")["blocking"] == [])
check("坏状态值不抛", pp.describe_status_bits("abc", "USB001")["blocking"] == [])

# ============================================================
# ③ 真实管线（伪 win32 + 内存 DC，不出纸）
# ============================================================
print("[3] 真实管线（分块）")

PRINTER = "HN-BIGJOB-PROBE(无设备)"


class _Rec:
    def __init__(self):
        self.pages = 0
        self.startdoc = 0
        self.enddoc = 0
        self.abortdoc = 0
        self.titles = []


class _DM:
    """最小 DEVMODE 替身（只带 pdf_printer 读写的几个字段）。"""

    def __init__(self):
        self.Color = 1          # DMCOLOR_MONOCHROME
        self.Duplex = 1
        self.Fields = 0
        self.Orientation = 1
        self.PaperSize = 9


class _FakeDC:
    def __init__(self, rec, hdc, dpi, printable):
        self._rec, self._hdc, self._dpi, self._pr = rec, hdc, dpi, printable

    def CreatePrinterDC(self, name):
        pass

    def GetHandleOutput(self):
        return self._hdc

    def GetDeviceCaps(self, which):
        # win32con：LOGPIXELSX=88 / LOGPIXELSY=90 / HORZRES=8 / VERTRES=10
        return {88: self._dpi, 90: self._dpi, 8: self._pr[0], 10: self._pr[1]}[which]

    def StartDoc(self, title):
        self._rec.startdoc += 1
        self._rec.titles.append(title)

    def StartPage(self):
        self._rec.pages += 1

    def EndPage(self):
        pass

    def EndDoc(self):
        self._rec.enddoc += 1

    def AbortDoc(self):
        self._rec.abortdoc += 1

    def DeleteDC(self):
        pass


@contextlib.contextmanager
def fake_printer(*, native_dpi=600, printable=(600, 800), status_plan=None,
                 port="USB001", devmode=True, enum_plan=None):
    """伪设备层：win32print / win32ui / win32gui 全套替身，打印只记数、不出纸。

    status_plan：每次 **get_printer_status** 依次取一个 Status（取完用最后一个），用来模拟
    「第一块正常、第二块时机器已经报卡纸」。
    enum_plan：每次 EnumJobs 依次返回的队列长度（取完用最后一个）；None = 不提供 EnumJobs
    （模拟探测不了 → 等队列排空走 fail-open，不拖慢用例）。
    """
    saved = {k: sys.modules.get(k) for k in ("win32print", "win32ui", "win32gui")}
    rec = _Rec()
    plan = list(status_plan or [0])
    checks = {"n": 0}

    gdi = ctypes.WinDLL("gdi32", use_last_error=True)
    gdi.CreateCompatibleDC.restype = ctypes.c_void_p
    gdi.CreateCompatibleDC.argtypes = [ctypes.c_void_p]
    gdi.DeleteDC.argtypes = [ctypes.c_void_p]
    hdc = gdi.CreateCompatibleDC(None)

    def _info(_handle, _level):
        # 只有「查状态」这一条路消耗 status_plan；DEVMODE/能力探测的 GetPrinter 不算
        # （否则计划会被 _get_printer_devmode 提前吃掉，测不出"打到第 N 块才坏"）。
        if sys._getframe(1).f_code.co_name == "get_printer_status":
            idx = min(checks["n"], len(plan) - 1)
            checks["n"] += 1
            status = int(plan[idx])
        else:
            status = 0
        return {
            "pDriverName": "HP LaserJet MFP M232-M237 PCLm-S",
            "pPortName": port,
            "pDevMode": _DM() if devmode else None,
            "Status": status,
        }

    wpr = types.ModuleType("win32print")
    wpr.GetDefaultPrinter = lambda: PRINTER
    wpr.OpenPrinter = lambda name: name
    wpr.ClosePrinter = lambda handle: None
    wpr.GetPrinter = _info
    wpr.DocumentProperties = lambda *a, **k: 1
    wpr.DeviceCapabilities = lambda *a, **k: 1        # 有自动双面
    if enum_plan is not None:
        _eq = {"n": 0}
        _eq_plan = list(enum_plan)

        def _enum_jobs(_h, _first, _count, level=1, **_kw):
            # 只有 level 1（等队列排空用的条数）消耗 enum_plan；
            # level 2 是作业体积观测（spool_probe），这里给空队列 = 拿不到体积。
            if int(level) >= 2:
                return []
            idx = min(_eq["n"], len(_eq_plan) - 1)
            _eq["n"] += 1
            return [object()] * int(_eq_plan[idx])

        wpr.EnumJobs = _enum_jobs

    wui = types.ModuleType("win32ui")
    wui.CreateDC = lambda: _FakeDC(rec, hdc, native_dpi, printable)

    wgui = types.ModuleType("win32gui")
    wgui.ResetDC = lambda h, dm: 1

    sys.modules["win32print"], sys.modules["win32ui"], sys.modules["win32gui"] = wpr, wui, wgui
    try:
        yield rec
    finally:
        for k, v in saved.items():
            if v is None:
                sys.modules.pop(k, None)
            else:
                sys.modules[k] = v
        gdi.DeleteDC(hdc)


def make_pdf(path, pages):
    doc = fitz.open()
    for i in range(pages):
        page = doc.new_page(width=595, height=842)
        page.insert_text((50, 80), f"big job guard probe page {i + 1}", fontsize=10.4)
    doc.save(path)
    doc.close()


def run(pdf_path, *, status_plan=None, port="USB001", devmode=True,
        enum_plan=None, **kw):
    pp._DUPLEX_CAP_CACHE.clear()
    pp._IDENTITY_CACHE.clear()
    with fake_printer(status_plan=status_plan, port=port, devmode=devmode,
                      enum_plan=enum_plan) as rec:
        ok, msg = pp.print_pdf(pdf_path, printer_name=PRINTER, **kw)
    return ok, msg, rec


tmp = tempfile.mkdtemp(prefix="hn_bigjob_")
pdf20 = os.path.join(tmp, "p20.pdf")
pdf21 = os.path.join(tmp, "p21.pdf")
pdf10 = os.path.join(tmp, "p10.pdf")
make_pdf(pdf20, 20)
make_pdf(pdf21, 21)
make_pdf(pdf10, 10)

ok, msg, rec = run(pdf20, duplex="off", chunk_sides=6, chunk_threshold=5, chunk_pause_ms=0)
check("20 面 / 每块 6 面：打印成功", ok, msg)
check("20 面 / 每块 6 面 → 4 个 StartDoc", rec.startdoc == 4, f"startdoc={rec.startdoc}")
check("每块都 EndDoc（4 个）", rec.enddoc == 4, f"enddoc={rec.enddoc}")
check("20 页一面不少", rec.pages == 20, f"pages={rec.pages}")
check("作业名带块号（[1/4]…）", any("[1/4]" in t for t in rec.titles), str(rec.titles[:2]))
check("成功消息里注明分了 4 块", "分 4 块提交" in msg, msg)

ok, msg, rec = run(pdf21, duplex="on", chunk_sides=7, chunk_threshold=5, chunk_pause_ms=0)
check("双面 21 面：打印成功", ok, msg)
check("双面 21 面 / 每块 7→6 面 → 4 个作业", rec.startdoc == 4, f"startdoc={rec.startdoc}")
check("双面 21 面：21 页", rec.pages == 21, f"pages={rec.pages}")

ok, msg, rec = run(pdf10, duplex="off", pages_override=list(range(10)),
                   chunk_sides=4, chunk_threshold=2)
check("pages_override（手动双面/攒批）不用分块：1 个作业",
      ok and rec.startdoc == 1, f"startdoc={rec.startdoc} msg={msg}")
check("pages_override 10 面全送", rec.pages == 10, f"pages={rec.pages}")

_orig_virtual = pp.is_virtual_printer
try:
    pp.is_virtual_printer = lambda *a, **k: True
    ok, msg, rec = run(pdf20, duplex="off", chunk_sides=6, chunk_threshold=5)
    check("虚拟打印机不用分块（否则会弹多个另存为）：1 个作业",
          ok and rec.startdoc == 1, f"startdoc={rec.startdoc} msg={msg}")
finally:
    pp.is_virtual_printer = _orig_virtual

ok, msg, rec = run(pdf20, duplex="off", chunk_sides=0, chunk_threshold=5)
check("chunk_sides=0 → 关闭分块（旧行为）：1 个作业",
      ok and rec.startdoc == 1, f"startdoc={rec.startdoc} msg={msg}")

_t0 = time.time()
ok, msg, rec = run(pdf20, duplex="off", chunk_sides=5, chunk_threshold=4, chunk_pause_ms=80)
_elapsed = time.time() - _t0
check("块间停顿真的发生（4 块 ≈ 3×80ms）",
      ok and _elapsed >= 0.20, f"{_elapsed:.3f}s, startdoc={rec.startdoc}")

_t0 = time.time()
ok, msg, rec = run(pdf20, duplex="off", chunk_sides=5, chunk_threshold=4,
                   chunk_pause_ms=0, enum_plan=[1, 1, 0, 0, 0, 0, 0, 0])
_elapsed2 = time.time() - _t0
check("块间等上一块排空（队列 1,1,0 → 真等了两轮才发下一块）",
      ok and _elapsed2 >= 0.5, f"{_elapsed2:.2f}s, startdoc={rec.startdoc}")

pp._DUPLEX_CAP_CACHE.clear()
pp._IDENTITY_CACHE.clear()
with fake_printer(enum_plan=[2]):
    _r = pp.wait_print_queue_drained(PRINTER, timeout_s=0.2, poll_s=0.05)
check("等队列排空：一直不空 → timeout（调用方只记日志，不判失败）",
      _r["timeout"] and not _r["drained"], str(_r))
with fake_printer(enum_plan=[2]):
    _r = pp.wait_print_queue_drained(PRINTER, timeout_s=5, poll_s=0.05,
                                     should_stop=lambda: True)
check("等队列排空：操作员取消 → stopped", _r["stopped"], str(_r))
with fake_printer():
    _r = pp.wait_print_queue_drained(PRINTER, timeout_s=0.2, poll_s=0.05)
check("等队列排空：探测不了（无 EnumJobs）→ fail-open，不干等",
      _r["unknown"] and _r["seconds"] < 0.15, str(_r))

_flags = {"n": 0}


def _stop_after_first_boundary():
    _flags["n"] += 1
    return _flags["n"] > 1          # 第 2 个块边界时"操作员取消"


ok, msg, rec = run(pdf20, duplex="off", chunk_sides=5, chunk_threshold=4,
                   chunk_pause_ms=0, should_stop=_stop_after_first_boundary)
check("操作员取消 → 停止后续分块，并按部分出纸记账",
      (not ok) and pp.is_partial(msg) and rec.startdoc == 2,
      f"startdoc={rec.startdoc} msg={msg}")

# 2026-12-31：大作业分块窗口回调（on_chunk_start 报每块开始；chunk_gate 块边界等确认）
_starts, _gates = [], []


def _gate_ok(info):
    _gates.append(dict(info))
    return True


ok, msg, rec = run(pdf20, duplex="off", chunk_sides=5, chunk_threshold=4,
                   chunk_pause_ms=0, on_chunk_start=_starts.append,
                   chunk_gate=_gate_ok)
check("分块回调：4 块 → on_chunk_start 4 次、chunk_gate 3 次（只在块间）",
      ok and [i["index"] for i in _starts] == [1, 2, 3, 4]
      and [g["index_done"] for g in _gates] == [1, 2, 3]
      and all(g["next_index"] == g["index_done"] + 1 for g in _gates),
      f"starts={len(_starts)} gates={len(_gates)} msg={msg}")
check("chunk_gate 带齐窗口所需字段（总块数 / 面数 / 总面数）",
      bool(_gates) and _gates[0].get("total") == 4 and _gates[0].get("sides_done") == 5
      and _gates[0].get("next_sides") == 5 and _gates[0].get("all_sides") == 20,
      str(_gates[:1]))

_gate_n = {"n": 0}


def _gate_stop_at_second(info):
    _gate_n["n"] += 1
    return _gate_n["n"] == 1          # 第 1 个块边界放行；第 2 个块边界停止


ok, msg, rec = run(pdf20, duplex="off", chunk_sides=5, chunk_threshold=4,
                   chunk_pause_ms=0, chunk_gate=_gate_stop_at_second)
check("chunk_gate 返回 False ⇒ 停止后续分块，已出纸按部分出纸记账",
      (not ok) and pp.is_partial(msg) and rec.startdoc == 2,
      f"startdoc={rec.startdoc} msg={msg}")


def _gate_boom(info):
    raise RuntimeError("窗口回调异常")


ok, msg, rec = run(pdf20, duplex="off", chunk_sides=5, chunk_threshold=4,
                   chunk_pause_ms=0, chunk_gate=_gate_boom)
check("chunk_gate 抛异常 ⇒ fail-open 继续打印（窗口挂了也不能卡死打印）",
      ok and rec.startdoc == 4, f"startdoc={rec.startdoc} msg={msg}")

# ============================================================
# ④ 状态闸门
# ============================================================
print("[4] 提交前状态闸门")

ok, msg, rec = run(pdf20, duplex="off", chunk_sides=6, chunk_threshold=5,
                   health_gate=True, status_plan=[JAM])
check("首块前就报卡纸 → 打印失败", not ok, msg)
check("首块前就报卡纸 → 一个作业都没提交（没浪费纸）", rec.startdoc == 0, f"startdoc={rec.startdoc}")
check("失败原因说得清（未出纸/停止下发）",
      "未出纸" in msg and "停止下发" in msg, msg)
check("闸门拒绝后不降级到循环/Sumatra（否则等于绕过闸门）",
      "[循环打印]" not in msg and "份打印失败" not in msg, msg)

ok, msg, rec = run(pdf20, duplex="off", chunk_sides=6, chunk_threshold=5,
                   health_gate=True, status_plan=[0, 0, JAM])
check("打到第 3 块时机器报卡纸 → 失败", not ok, msg)
check("已出纸的部分按「部分出纸」标记（上层不会整单重打）", pp.is_partial(msg), msg)
check("只提交了前两块（后面不再往堵住的队列里加）",
      rec.startdoc == 2 and rec.enddoc == 2, f"startdoc={rec.startdoc} enddoc={rec.enddoc}")
check("已经出来的 12 页有据可查", rec.pages == 12, f"pages={rec.pages}")

ok, msg, rec = run(pdf20, duplex="off", chunk_sides=6, chunk_threshold=5,
                   health_gate=True, status_plan=[OFFLINE], port="WSD-79207dcb")
check("网络端口报「离线」→ 只警告、照常打印",
      ok and rec.startdoc == 4, f"startdoc={rec.startdoc} msg={msg}")

ok, msg, rec = run(pdf20, duplex="off", chunk_sides=6, chunk_threshold=5,
                   health_gate=True, status_plan=[OFFLINE], port="USB001")
check("USB 端口报「离线」→ 拒打（本地端口可信）",
      (not ok) and rec.startdoc == 0, f"startdoc={rec.startdoc} msg={msg}")

ok, msg, rec = run(pdf20, duplex="off", chunk_sides=6, chunk_threshold=5,
                   health_gate=False, status_plan=[JAM])
check("关掉状态闸门 → 照打（配置可回退）",
      ok and rec.startdoc == 4, f"startdoc={rec.startdoc} msg={msg}")

print()
if FAILS:
    print(f"✗ 失败 {len(FAILS)} 项：" + "；".join(FAILS))
    sys.exit(1)
print("全部通过 ✅（分块口径 / 状态位判据 / 真实管线 / 闸门与部分出纸）")
