r"""verify_spool_probe.py — 「打印作业体积观测」验收（只读，2026-12-08）。

背景：M232 打 220 页图文混排那次的「单作业约 950MB」一直只是推算。spooler 的
JOB_INFO_2.Size 就是 spool 文件的真实字节数，`EnumJobs(level 2)` 不需要提权就能读；
比去读 `C:\Windows\System32\spool\PRINTERS\*.SPL`（目录默认只对提升的 Administrators /
SYSTEM 放行，实测非提权直接 Access denied）靠谱得多。

判定（退出码 0 = 通过）：
  ① normalize_job：键名/类型/缺失字段都收敛得住（真机键名是 JobId/pDocument/Size 这套）；
  ② pick_job：精确名 → 前缀名（驱动截断）→ 退回 JobId 最大；空队列/没有体积都返回 {}；
  ③ read_jobs：伪 EnumJobs 正常返回；EnumJobs 抛异常 / 没 win32print → []（fail-open）；
  ④ describe_probe：MB、MB/面、驱动回报页数都写对；没体积返回空串（调用方据此不打日志）；
  ⑤ 真实管线（伪设备层 + 内存 DC，不出纸）：打完一块后 on_log 收到 📏 那行，
    成功消息里带「作业体合计 X MB」；观测不可用时什么都不加（绝不因观测失败改变打印结果）。

用法：python other/tests/verify_spool_probe.py
"""

from __future__ import annotations

import contextlib
import ctypes
import os
import sys
import tempfile
import types

sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "..", "local_print_tool"))

import fitz

import pdf_printer as pp
import spool_probe as sp

FAILS = []


def check(name: str, cond: bool, detail: str = ""):
    if cond:
        print(f"  ✓ {name}" + (f"  [{detail}]" if detail else ""))
    else:
        print(f"  ✗ {name}" + (f"  [{detail}]" if detail else ""))
        FAILS.append(name)


# ============================================================
# ① normalize_job
# ============================================================
print("[1] JOB_INFO_2 归一")
j = sp.normalize_job({"JobId": 7, "pDocument": "HN|a.pdf", "Size": 4_404_019,
                      "PagesPrinted": 2, "TotalPages": 220, "Status": 0x400})
check("键名照真机那套读出来", j["job_id"] == 7 and j["document"] == "HN|a.pdf",
      str(j))
check("Size 原样保留（字节）", j["size"] == 4_404_019, str(j["size"]))
check("页数两栏分开", (j["pages_printed"], j["total_pages"]) == (2, 220), str(j))
check("缺字段不抛（None / 空 dict / 怪值）",
      sp.normalize_job({})["size"] == 0
      and sp.normalize_job({"Size": "abc"})["size"] == 0
      and sp.normalize_job({"pDocument": None})["document"] == "")

# ============================================================
# ② pick_job
# ============================================================
print("[2] 挑作业")
_a = {"job_id": 3, "document": "HN|a.pdf", "size": 100}
_b = {"job_id": 9, "document": "HN|b.pdf [2/3]", "size": 200}
check("精确同名优先（不按 id）", sp.pick_job([_b, _a], "HN|a.pdf") is _a)
check("驱动截断名字也能认（前缀匹配）",
      sp.pick_job([_a, _b], "HN|b.pdf [2/3] 很长很长") .get("job_id") == 9)
check("名字对不上 → 退回 JobId 最大的那条", sp.pick_job([_a, _b], "HN|zzz") is _b)
check("空队列 → {}（调用方只是不打日志）", sp.pick_job([], "HN|a.pdf") == {})
check("不传标题也能挑（退回最新）", sp.pick_job([_a, _b], "") is _b)

# ============================================================
# ③ read_jobs（伪 win32print）
# ============================================================
print("[3] 读队列（fail-open）")


@contextlib.contextmanager
def fake_win32print(jobs=None, boom=False):
    saved = sys.modules.get("win32print")
    mod = types.ModuleType("win32print")
    mod.GetDefaultPrinter = lambda: "HN-SPOOL-PROBE(无设备)"

    def _open(name):
        return name

    def _enum(handle, first, count, level):
        if boom:
            raise OSError("队列探测失败")
        return list(jobs or [])

    mod.OpenPrinter = _open
    mod.ClosePrinter = lambda h: None
    mod.EnumJobs = _enum
    sys.modules["win32print"] = mod
    try:
        yield
    finally:
        if saved is None:
            sys.modules.pop("win32print", None)
        else:
            sys.modules["win32print"] = saved


with fake_win32print([{"JobId": 5, "pDocument": "HN|x.pdf", "Size": 1234,
                       "PagesPrinted": 1, "TotalPages": 3}]):
    _jobs = sp.read_jobs("HN-SPOOL-PROBE(无设备)")
    _hit = sp.probe_job_size("HN-SPOOL-PROBE(无设备)", "HN|x.pdf")
check("正常路径读回一条并归一", len(_jobs) == 1 and _jobs[0]["size"] == 1234, str(_jobs))
check("probe_job_size 直接给出体积", _hit.get("size") == 1234, str(_hit))

with fake_win32print(boom=True):
    check("EnumJobs 抛异常 → []（绝不影响打印）",
          sp.read_jobs("HN-SPOOL-PROBE(无设备)") == [])

_saved = sys.modules.pop("win32print", None)
try:
    check("没有 pywin32 → []", sp.read_jobs("x") == [])
finally:
    if _saved is not None:
        sys.modules["win32print"] = _saved

# ============================================================
# ④ describe_probe
# ============================================================
print("[4] 文案")
_line = sp.describe_probe({"size": 4 * 1024 * 1024, "pages_printed": 2, "total_pages": 2}, 2)
check("MB + 每面 + 驱动回报都在", "4.0 MB" in _line and "2.00 MB/面" in _line
      and "2/2 面" in _line, _line)
check("没体积就返回空串（调用方不打日志）",
      sp.describe_probe({"size": 0}, 5) == "" and sp.describe_probe({}, 5) == "")
check("文案里没有 Markdown 星号", "*" not in sp.describe_probe({"size": 1024}, 1))

# ============================================================
# ⑤ 真实管线（伪 win32 + 内存 DC，不出纸）
# ============================================================
print("[5] 真实管线：打完一块顺手量体积")

PRINTER = "HN-SPOOL-PROBE(无设备)"
SIZE_PER_SIDE = 4_404_019          # ≈4.2MB，A4@600dpi 单色 1bit 一页的量级


class _Rec:
    def __init__(self):
        self.pages = 0
        self.startdoc = 0
        self.enddoc = 0


class _DM:
    def __init__(self):
        self.Color = 1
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
        return {88: self._dpi, 90: self._dpi, 8: self._pr[0], 10: self._pr[1]}[which]

    def StartDoc(self, title):
        self._rec.startdoc += 1

    def StartPage(self):
        self._rec.pages += 1

    def EndPage(self):
        pass

    def EndDoc(self):
        self._rec.enddoc += 1

    def AbortDoc(self):
        pass

    def DeleteDC(self):
        pass


@contextlib.contextmanager
def fake_printer(*, level2_jobs=None):
    saved = {k: sys.modules.get(k) for k in ("win32print", "win32ui", "win32gui")}
    rec = _Rec()
    gdi = ctypes.WinDLL("gdi32", use_last_error=True)
    gdi.CreateCompatibleDC.restype = ctypes.c_void_p
    gdi.CreateCompatibleDC.argtypes = [ctypes.c_void_p]
    gdi.DeleteDC.argtypes = [ctypes.c_void_p]
    hdc = gdi.CreateCompatibleDC(None)

    def _info(_h, _l):
        return {"pDriverName": "HP LaserJet MFP M232-M237 PCLm-S", "pPortName": "USB001",
                "pDevMode": _DM() if False else None, "Status": 0}

    wpr = types.ModuleType("win32print")
    wpr.GetDefaultPrinter = lambda: PRINTER
    wpr.OpenPrinter = lambda name: name
    wpr.ClosePrinter = lambda h: None
    wpr.GetPrinter = _info
    wpr.DeviceCapabilities = lambda *a, **k: 1
    if level2_jobs is not None:
        wpr.EnumJobs = lambda handle, first, count, level: (
            list(level2_jobs) if int(level) >= 2 else [])
    wui = types.ModuleType("win32ui")
    wui.CreateDC = lambda: _FakeDC(rec, hdc, 600, (600, 800))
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
        page.insert_text((50, 80), f"spool probe page {i + 1}", fontsize=10.4)
    doc.save(path)
    doc.close()


tmp = tempfile.mkdtemp(prefix="hn_spool_")
pdf2 = os.path.join(tmp, "probe2.pdf")
make_pdf(pdf2, 2)

_logs: list[str] = []
_orig_virtual = pp.is_virtual_printer
pp.is_virtual_printer = lambda *a, **k: False
try:
    pp._DUPLEX_CAP_CACHE.clear()
    pp._IDENTITY_CACHE.clear()
    with fake_printer(level2_jobs=[{"JobId": 11, "pDocument": "HN|probe2.pdf",
                                    "Size": SIZE_PER_SIDE * 2,
                                    "PagesPrinted": 0, "TotalPages": 2, "Status": 0x400}]) as rec:
        ok, msg = pp.print_pdf(pdf2, printer_name=PRINTER, duplex="off",
                               chunk_sides=0, health_gate=False,
                               on_log=lambda s: _logs.append(str(s)))
finally:
    pp.is_virtual_printer = _orig_virtual

check("打印成功", ok, msg)
check("日志里有 📏 作业体那行", any("📏" in s and "作业体" in s for s in _logs),
      str(_logs[:2]))
check("体积按面数算对（2 面 ≈ 8.4 MB）",
      any("8.4 MB" in s and "2 面" in s for s in _logs), str(_logs[:2]))
check("成功消息里带作业体合计", "作业体合计" in msg and "MB" in msg, msg)

# 观测不可用（没有 EnumJobs）⇒ 一句都不加，打印照旧成功
_logs2: list[str] = []
pp._DUPLEX_CAP_CACHE.clear()
pp._IDENTITY_CACHE.clear()
pp.is_virtual_printer = lambda *a, **k: False
try:
    with fake_printer(level2_jobs=None) as rec:
        ok2, msg2 = pp.print_pdf(pdf2, printer_name=PRINTER, duplex="off",
                                 chunk_sides=0, health_gate=False,
                                 on_log=lambda s: _logs2.append(str(s)))
finally:
    pp.is_virtual_printer = _orig_virtual
check("观测不到体积时打印照旧成功", ok2, msg2)
check("观测不到就不打 📏 行、消息也不加合计",
      not any("📏" in s for s in _logs2) and "作业体合计" not in msg2,
      f"{_logs2} / {msg2}")

print()
if FAILS:
    print(f"✗ 失败 {len(FAILS)} 项：" + "；".join(FAILS))
    sys.exit(1)
print("全部通过 ✅（归一 / 挑作业 / fail-open / 文案 / 真实管线体积记录）")
