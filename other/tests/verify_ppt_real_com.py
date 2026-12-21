# -*- coding: utf-8 -*-
"""验收 · 演示文稿（.ppt/.pptx）打印板式走**真的** PowerPoint / WPS 演示 COM

为什么单独一支：verify_ppt_print_options.py 全是假 COM，证明得了"参数传对了"，
证明不了"PowerPoint / WPS 真的按这个版式导出了讲义"。本脚本用真引擎导 PDF，
用页数 / 页面尺寸 / 边框描边 / 源文件 md5 判结果（只导 PDF，不打印、不碰打印机队列）。

判据（每个可用引擎分别跑；引擎不可用则跳过该引擎）：
  ① 默认（print_options=None）⇒ 每页 1 张幻灯片：2 页、720×540pt；
  ② 讲义 4 张水平 / 2 张垂直 ⇒ 1 页、540×720pt（Office 的讲义页尺寸）；
  ③ 备注页：PowerPoint ⇒ 2 页；WPS 不支持备注页（应抛错，由链降到 PowerPoint）；
  ④ 大纲 ⇒ 1 页；
  ⑤ 幻灯片加框：PowerPoint 由本模块导出后补画边框；WPS 由 PrintOptions.FrameSlides 原生
     生效 —— 两种引擎都必须让 PDF 里出现描边（drawings 增加）；
  ⑥ 源文件 md5 不变（只读打开临时副本，绝不改用户文件）。

默认套件里跳过（`run_all.ENV_REQUIRED`）；要跑：

    python other/tests/verify_ppt_real_com.py
    python other/tests/run_all.py --only verify_ppt_real_com --all
"""
import hashlib
import io
import os
import sys
import tempfile

sys.stdout = io.TextIOWrapper(sys.stdout.buffer, encoding="utf-8", errors="replace",
                              line_buffering=True)

# 套件默认给所有脚本设了 HN_NO_ENGINE_PROBE=1（防误杀用户正开着的 Office）。
# 本脚本就是要真引擎 —— 必须在 import ppt_printer 之前把它改回来；
# 引擎用 DispatchEx 起**独立实例**，绝不复用用户已打开的 PowerPoint / WPS。
os.environ["HN_NO_ENGINE_PROBE"] = "0"

REPO = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
sys.path.insert(0, os.path.join(REPO, "local_print_tool"))

if os.name != "nt":
    print("[HN-SKIP] 非 Windows，没有 PowerPoint / WPS COM")
    sys.exit(0)
try:
    import win32com.client  # noqa: F401, PLC0415
except Exception as e:  # noqa: BLE001
    print(f"[HN-SKIP] 没有 pywin32（{type(e).__name__}: {e}）")
    sys.exit(0)

import pymupdf  # noqa: E402
import ppt_printer as P  # noqa: E402

ok = True


def check(name, cond, detail=""):
    global ok
    if not cond:
        ok = False
    print("[%s] %s%s" % ("PASS" if cond else "FAIL", name,
                        ("  -- " + str(detail)) if detail else ""))


FIXTURE = os.path.join(REPO, "other", "tests", "fixtures", "ppt_sample_2slides.pptx")
if not os.path.isfile(FIXTURE):
    print(f"[HN-SKIP] 缺测试样本 {FIXTURE}")
    sys.exit(0)

SRC_MD5 = hashlib.md5(open(FIXTURE, "rb").read()).hexdigest()
TMP = tempfile.mkdtemp(prefix="hn_ppt_real_")

engines = [e for e in ("powerpoint", "wps") if P.engine_available(e)]
if not engines:
    print("[HN-SKIP] 本机没有 PowerPoint / WPS 演示")
    sys.exit(0)

print("可用引擎:", ", ".join(P.engine_label(e) for e in engines))


def _export(engine, tag, opts):
    out = os.path.join(TMP, f"{engine}_{tag}.pdf")
    res = P.export_to_pdf(FIXTURE, out, print_options=opts, prefer_engine=engine)
    return res, out


def _info(path):
    d = pymupdf.open(path)
    info = {
        "pages": d.page_count,
        "rect": (round(d[0].rect.width), round(d[0].rect.height)),
        "drawings": len(d[0].get_drawings()),
        "strokes": sum(1 for x in d[0].get_drawings()
                       if x.get("color") is not None and x.get("fill") is None),
    }
    d.close()
    return info


for eng in engines:
    label = P.engine_label(eng)
    print(f"\n=== {label} ===")

    # ① 默认：每页一张幻灯片
    res, out = _export(eng, "slides", None)
    i = _info(out)
    check(f"{label}: 默认导出走该引擎", res.engine == eng, res.engine)
    check(f"{label}: 默认 2 页 / 720×540pt", i["pages"] == 2 and i["rect"] == (720, 540), i)

    # ② 讲义 4 张水平 / 2 张垂直
    res, out = _export(eng, "h4", {"layout": "handouts", "slides_per_page": 4,
                                   "handout_order": "horizontal"})
    i = _info(out)
    check(f"{label}: 讲义 4 张水平 → 1 页 540×720pt",
          i["pages"] == 1 and i["rect"] == (540, 720), i)
    check(f"{label}: 讲义 4 张 options_honored", res.options_honored, res.options_applied)

    res, out = _export(eng, "h2v", {"layout": "handouts", "slides_per_page": 2,
                                    "handout_order": "vertical"})
    i = _info(out)
    check(f"{label}: 讲义 2 张垂直 → 1 页 540×720pt",
          i["pages"] == 1 and i["rect"] == (540, 720), i)

    # ③ 备注页 / ④ 大纲
    if eng == "powerpoint":
        res, out = _export(eng, "notes", {"layout": "notes"})
        i = _info(out)
        check(f"{label}: 备注页 → 2 页", i["pages"] == 2, i)
        res, out = _export(eng, "outline", {"layout": "outline"})
        i = _info(out)
        check(f"{label}: 大纲 → 1 页", i["pages"] == 1, i)
    else:
        try:
            _export(eng, "notes_direct", {"layout": "notes"})
            # 直接调用 _export_with_com 才应抛错；export_to_pdf 会降级到 PowerPoint
            r = P._export_with_com("wps", FIXTURE, os.path.join(TMP, "wps_notes_x.pdf"),
                                   print_options={"layout": "notes"})
            check("WPS 直接导出备注页应抛错", False, str(r))
        except P.PptExportError as e:
            check("WPS 备注页明确报不支持（由引擎链降级）", "备注页" in str(e), str(e))

    # ⑤ 加框：无框 vs 有框，PDF 里必须有描边
    res0, out0 = _export(eng, "h4_noframe", {"layout": "handouts", "slides_per_page": 4})
    res1, out1 = _export(eng, "h4_frame", {"layout": "handouts", "slides_per_page": 4,
                                           "frame_slides": True})
    i0, i1 = _info(out0), _info(out1)
    check(f"{label}: 加框 → options_honored 且 PDF 出现描边",
          res1.options_honored and i1["strokes"] >= 1 and i1["strokes"] > i0["strokes"],
          f"noframe={i0} frame={i1} applied={res1.options_applied}")

    # 源文件 md5 不变
    check(f"{label}: 源文件 md5 不变",
          hashlib.md5(open(FIXTURE, "rb").read()).hexdigest() == SRC_MD5)

print("\n" + "=" * 60)
print("演示文稿真 COM · 验收: " + ("全部通过 ✅" if ok else "存在失败 ❌"))
sys.exit(0 if ok else 1)
