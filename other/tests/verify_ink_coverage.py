#!/usr/bin/env python
# -*- coding: utf-8 -*-
"""tests/verify_ink_coverage.py — 墨量覆盖率引擎验收（P0，计划 2026-12-02）

钉住的口径（`docs/开发计划_覆盖率采集与理论页数耗材口径_2026-12-02.md` §2/§4）：
  A. 公式：c_p = Σ(255−v)/(255·N)，千分比 = round(c×1000)。纯白 0‰、满黑 1000‰、
     5% 灰 ≈50‰、10% 灰 ≈98‰、半页黑 500‰（把 255−v 写成 v 或除以 1000 的变异会红）。
  B. 旋转不变：同一张图转 90° 后覆盖率不变（证明"在旋转前测"安全）。
  C. 裁剪：只统计真正落在纸上的像素（缩放 >100% 时两侧被裁掉的不算墨）；
     旋转 90° 的整页铺满也要把裁剪框换到旋转前的坐标上。
  D. 1bit 抖动图：PIL "1" 模式按 0/255 展开后口径与 8bit 一致。
  E. 汇总：equiv5 = Σ(milli)/50（把 /0.05 写成 ×0.05 会红）、avg 按页等权、
     空白占位页只进 blanks、同一 (页,份) 两趟重复只计一次。
  F. 切分：合并作业按段内容页数切、手动双面按页号列表切，run_id 保持同一次打印。
  G. 性能：1000×1400 单页 <50ms（600dpi A4 约 20–40ms 的量级）。

跑法：python tests/verify_ink_coverage.py     （退出码 0 = 全绿）
"""
import contextlib
import ctypes
import os
import sys
import tempfile
import time
import types

HERE = os.path.dirname(os.path.abspath(__file__))
LOCAL_TOOL = os.path.join(os.path.dirname(os.path.dirname(HERE)), "local_print_tool")
sys.path.insert(0, LOCAL_TOOL)

import fitz                                 # noqa: E402
from PIL import Image, ImageWin             # noqa: E402

import ink_coverage as ic                   # noqa: E402
import pdf_printer as pp                    # noqa: E402

FAILS = []
OKS = 0


def check(name, cond, detail=""):
    global OKS
    if cond:
        OKS += 1
        print(f"[PASS] {name}" + (f"  -- {detail}" if detail else ""))
    else:
        FAILS.append(name)
        print(f"[FAIL] {name}" + (f"  -- {detail}" if detail else ""))


def _near(got, want, tol):
    return abs(float(got) - float(want)) <= tol


# ── A. 基本公式 ──────────────────────────────────────────────
W, H = 1000, 1400
white = Image.new("L", (W, H), 255)
black = Image.new("L", (W, H), 0)
gray5 = Image.new("L", (W, H), 242)          # 13/255 ≈ 5.10%
gray10 = Image.new("L", (W, H), 230)         # 25/255 ≈ 9.80%

check("纯白 = 0‰", ic.coverage_milli(white) == 0, f"got {ic.coverage_milli(white)}")
check("满黑 = 1000‰", ic.coverage_milli(black) == 1000, f"got {ic.coverage_milli(black)}")
_v5 = ic.coverage_milli(gray5)
check("5% 灰 ≈ 50‰（255−v 方向正确）", _near(_v5, 51, 2), f"got {_v5}")
_v10 = ic.coverage_milli(gray10)
check("10% 灰 ≈ 98‰", _near(_v10, 98, 2), f"got {_v10}")
# 把 255−v 写成 v 的变异：5% 灰会得到 ≈949‰
check("公式变异自证：5% 灰不得是 950‰", not _near(_v5, 949, 30), f"got {_v5}")

half = Image.new("L", (W, H), 255)
half.paste(0, (0, 0, W // 2, H))
check("左半页黑 = 500‰", _near(ic.coverage_milli(half), 500, 1),
      f"got {ic.coverage_milli(half)}")

# RGB 图按亮度转 L
rgb_black = Image.new("RGB", (200, 200), (0, 0, 0))
check("RGB 满黑 = 1000‰", ic.coverage_milli(rgb_black) == 1000)

# ── B. 旋转不变 ──────────────────────────────────────────────
asym = Image.new("L", (300, 500), 255)
asym.paste(0, (0, 0, 300, 120))              # 顶部 24% 满黑
_asym0 = ic.coverage_milli(asym)
_asym90 = ic.coverage_milli(asym.transpose(Image.Transpose.ROTATE_90))
check("旋转 90° 覆盖率不变", _asym0 == _asym90, f"{_asym0} vs {_asym90}")

# ── C. 裁剪框 ────────────────────────────────────────────────
frame = Image.new("L", (2000, 2000), 255)
frame.paste(0, (0, 0, 2000, 200))            # 四边黑框 200px
frame.paste(0, (0, 1800, 2000, 2000))
frame.paste(0, (0, 0, 200, 2000))
frame.paste(0, (1800, 0, 2000, 2000))
_full = ic.coverage_milli(frame)
check("黑边框整图 ≈ 360‰", _near(_full, 360, 4), f"got {_full}")
_crop = ic.coverage_milli(frame, (200, 200, 1800, 1800))
check("裁掉四边黑框（纸外像素不计墨）= 0‰", _crop == 0, f"got {_crop}")

box = ic.visible_image_box((1000, 500), (1200, 500), (1000, 500), rotated=False)
check("未旋转：超宽 200px → 左右各裁 ~83px",
      box == (84, 0, 916, 500), f"got {box}")
box_r = ic.visible_image_box((500, 1200), (1200, 500), (1000, 500), rotated=True)
check("旋转 90°：裁剪框换到旋转前的纵向坐标",
      box_r == (0, 100, 500, 1100), f"got {box_r}")
check("整页在纸内 → 返回整图框",
      ic.visible_image_box((100, 100), (100, 100), (200, 200)) == (0, 0, 100, 100))
check("非法尺寸 → None", ic.visible_image_box((0, 10), (10, 10), (10, 10)) is None)
check("非法裁剪框 → 0‰（绝不抛）", ic.coverage_milli(white, (50, 50, 10, 10)) == 0)

# ── D. 1bit 抖动 ────────────────────────────────────────────
dither = Image.new("L", (200, 200), 255)
for x in range(0, 200, 2):
    dither.paste(0, (x, 0, x + 1, 200))      # 隔列黑 = 50%
check("1bit 抖动（50% 像素为黑）≈ 500‰",
      _near(ic.coverage_milli(dither.convert("1")), 500, 1),
      f"got {ic.coverage_milli(dither.convert('1'))}")

# ── E. 汇总口径 ─────────────────────────────────────────────
col = ic.CoverageCollector("run-fixed")
col(0, 0, 100)
col(1, 0, 200)
col(None, 0, None)
col(0, 0, 999)                               # 重复（两趟）：只认第一次
r = col.result()
check("collector 页序与去重", r["pages"] == [100, 200], f"got {r['pages']}")
check("空白占位页只进 blanks", r["blanks"] == 1, f"got {r['blanks']}")
check("equiv5 = Σmilli/50", _near(r["equiv5"], 6.0, 1e-6), f"got {r['equiv5']}")
check("avg 按页等权（百分比）", _near(r["avg"], 15.0, 1e-6), f"got {r['avg']}")
check("run_id 固定", r["run_id"] == "run-fixed")

col2 = ic.CoverageCollector()
col2(0, 0, 100)
col2(0, 1, 100)                              # 第 2 份（份号不同）必须保留
check("多份同一页不丢", len(col2.result()["pages"]) == 2)

# ── F. 切分 ────────────────────────────────────────────────
sizes = [2, 1]
parts = ic.CoverageCollector("r1")
for i, m in enumerate([10, 20, 30]):
    parts(i, 0, m)
ps = parts.split_by_sizes(sizes)
check("按段页数切分（2+1）", [p["pages"] for p in ps] == [[10, 20], [30]],
      f"got {[p['pages'] for p in ps]}")
check("切分保持同一 run_id", {p["run_id"] for p in ps} == {"r1"})
check("切分段号 seq", [p["seq"] for p in ps] == [0, 1])

pc = ic.CoverageCollector("r2")
pc(0, 0, 50)
pc(3, 0, 70)
pc(5, 0, 90)
pl = pc.split_by_page_lists([[0, 5], [3], [9]])
check("按页号列表切分", [p["pages"] for p in pl] == [[50, 90], [70], []],
      f"got {[p['pages'] for p in pl]}")

u = ic.unmeasured()
check("unmeasured 占位", u["source"] == "unmeasured" and u["pages"] == [])

merged = ic.merge_results([{"pages": [100], "blanks": 1, "source": "gdi"},
                           {"pages": [], "blanks": 0, "source": "unmeasured"}])
check("merge_results 保留全部页", merged["pages"] == [100] and merged["blanks"] == 1)

# ── G. 性能 ────────────────────────────────────────────────
timing_img = Image.new("L", (1000, 1400), 128)
t0 = time.perf_counter()
for _ in range(10):
    ic.coverage_milli(timing_img)
avg_ms = (time.perf_counter() - t0) * 1000 / 10
check("1000×1400 单页 <50ms", avg_ms < 50, f"{avg_ms:.1f}ms")

# ── H. 源码头：测量点在旋转之前、受 sink 开关保护 ───────────────
src = open(os.path.join(LOCAL_TOOL, "pdf_printer.py"), encoding="utf-8").read()
_i_measure = src.find("_cov_milli = ink_coverage.coverage_milli")
_i_rot = src.find("if angle:\n                img = img.transpose(_rot90)")
check("测量点在 90° 旋转之前", 0 < _i_measure < _i_rot,
      f"measure={_i_measure}, rotate={_i_rot}")
check("测量受 coverage_sink is not None 守卫",
      src.rfind("\n            if coverage_sink is not None:",
                max(0, _i_measure - 1200), _i_measure) > 0)
check("print_pdf 暴露 coverage_sink 参数", "coverage_sink=None" in src)
check("print_plan_pass 透传 coverage_sink", src.count("coverage_sink=coverage_sink") >= 1)

# ── I. 真管线：假 DC 里跑一遍渲染循环，sink 必须收到真页号/真覆盖率 ──
print("\n=== I. 真管线：插入 pdf_printer 逐面循环，sink 收到真实测量值 ===")

CAP_W, CAP_H = 4736, 6824          # HP LaserJet 1020 实测可打印区（600dpi A4）


class _FakeDC:
    def __init__(self, hdc, native_dpi=600, printable=(CAP_W, CAP_H)):
        self.hdc, self.native_dpi, self.printable = hdc, native_dpi, printable

    def GetDeviceCaps(self, cap):
        return {88: self.native_dpi, 90: self.native_dpi,
                8: self.printable[0], 10: self.printable[1]}.get(cap, 0)

    def CreatePrinterDC(self, *a):
        pass

    def GetHandleOutput(self):
        return self.hdc

    def StartDoc(self, *a):
        pass

    def EndDoc(self):
        pass

    def StartPage(self):
        pass

    def EndPage(self):
        pass

    def AbortDoc(self):
        pass

    def DeleteDC(self):
        pass


@contextlib.contextmanager
def fake_printer():
    saved = {k: sys.modules.get(k) for k in ("win32print", "win32ui")}
    gdi = ctypes.WinDLL("gdi32", use_last_error=True)
    gdi.CreateCompatibleDC.restype = ctypes.c_void_p
    gdi.CreateCompatibleDC.argtypes = [ctypes.c_void_p]
    gdi.DeleteDC.argtypes = [ctypes.c_void_p]
    hdc = gdi.CreateCompatibleDC(None)
    wpr = types.ModuleType("win32print")
    wpr.GetDefaultPrinter = lambda: "HN-COVERAGE-PROBE(无设备)"
    wui = types.ModuleType("win32ui")
    wui.CreateDC = lambda: _FakeDC(hdc)
    sys.modules["win32print"] = wpr
    sys.modules["win32ui"] = wui
    try:
        yield
    finally:
        for k, v in saved.items():
            if v is None:
                sys.modules.pop(k, None)
            else:
                sys.modules[k] = v
        gdi.DeleteDC(hdc)


def _two_page_pdf(path):
    """第 1 页整页满黑（覆盖率应为 1000‰），第 2 页纯白（0‰）。"""
    doc = fitz.open()
    p1 = doc.new_page(width=595.276, height=841.89)
    p1.draw_rect(fitz.Rect(0, 0, 595.276, 841.89), color=None, fill=(0, 0, 0))
    doc.new_page(width=595.276, height=841.89)
    doc.save(path)
    doc.close()


tmp = tempfile.mkdtemp(prefix="hn_ink_cov_")
pdf2 = os.path.join(tmp, "two_pages.pdf")
_two_page_pdf(pdf2)

col = ic.CoverageCollector("real-run")
with fake_printer():
    ok, msg = pp.print_pdf(pdf2, printer_name="HN-COVERAGE-PROBE(无设备)",
                           copies=1, duplex="off", dpi=150, coverage_sink=col)
res = col.result()
check("真管线打印成功", ok, msg)
check("真管线收到 2 个内容页", len(res["pages"]) == 2, f"got {res['pages']}")
if len(res["pages"]) == 2:
    check("满黑页 ≈ 1000‰（真渲染 + 真 1bit 路径）", _near(res["pages"][0], 1000, 1),
          f"got {res['pages'][0]}")
    check("纯白页 = 0‰", res["pages"][1] == 0, f"got {res['pages'][1]}")
check("真管线 avg 按两页等权", _near(res["avg"], 50.0, 0.5), f"got {res['avg']}")
check("真管线 equiv5 = 1000/50 = 20", _near(res["equiv5"], 20.0, 0.02),
      f"got {res['equiv5']}")

col_b = ic.CoverageCollector("blank-run")
with fake_printer():
    ok_b, msg_b = pp.print_pdf(pdf2, printer_name="HN-COVERAGE-PROBE(无设备)",
                               copies=1, duplex="off", dpi=150,
                               pages_override=[0, None], coverage_sink=col_b)
res_b = col_b.result()
check("空白占位页：打印成功", ok_b, msg_b)
check("空白占位页不计入 pages", res_b["pages"] == [1000], f"got {res_b['pages']}")
check("空白占位页进 blanks", res_b["blanks"] == 1, f"got {res_b['blanks']}")

# sink=None 时不测（零开销口径）：把测量函数换成探针，确认整条路一次都没调用
_meas_calls = []
_orig_measure = ic.coverage_milli


def _probe_measure(*a, **k):
    _meas_calls.append(1)
    return _orig_measure(*a, **k)


ic.coverage_milli = _probe_measure
try:
    with fake_printer():
        ok_n, msg_n = pp.print_pdf(pdf2, printer_name="HN-COVERAGE-PROBE(无设备)",
                                   copies=1, duplex="off", dpi=150)
finally:
    ic.coverage_milli = _orig_measure
check("sink 缺省（None）仍正常打印", ok_n, msg_n)
check("sink 缺省时测量函数一次都没调用（零开销）", _meas_calls == [], f"calls={len(_meas_calls)}")

print()
print(f"通过 {OKS} 项，失败 {len(FAILS)} 项")
if FAILS:
    print("失败项：" + "、".join(FAILS))
sys.exit(1 if FAILS else 0)
