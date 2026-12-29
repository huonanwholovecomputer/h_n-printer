# -*- coding: utf-8 -*-
"""Behavioral verification for universal N-up imposition (nup_layout.py),
page count reduction, single-page hard gate, and cost alignment."""
from __future__ import annotations

import os
import sys
import tempfile

import fitz

ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
LOCAL_TOOL = os.path.join(ROOT, "local_print_tool")
BACKEND = os.path.join(ROOT, "mobile_apps", "printer-backend")
os.environ.setdefault("HN_NO_DEVICE_TOKEN_ROTATE", "1")

sys.path.insert(0, LOCAL_TOOL)
import nup_layout as nl  # noqa: E402
import printer_config as pc  # noqa: E402

fails: list[str] = []


def check(name: str, cond: bool, detail: str = "") -> None:
    if cond:
        print(f"[PASS] {name}")
    else:
        fails.append(f"{name}: {detail}")
        print(f"[FAIL] {name}" + (f" ({detail})" if detail else ""))


# 1. Applicability & grid math
check("nup_applies allows PDF/Word/Text and excludes PPT/XLSX/Image",
      nl.nup_applies("a.pdf") and nl.nup_applies("b.docx") and nl.nup_applies("c.txt")
      and not nl.nup_applies("d.pptx") and not nl.nup_applies("e.xlsx") and not nl.nup_applies("f.png"))

for nup, expected_pages in ((1, 10), (2, 5), (4, 3), (6, 2), (8, 2), (16, 1)):
    got = nl.nup_page_count(10, nup)
    check(f"nup_page_count(10, {nup}) == {expected_pages}", got == expected_pages, f"got={got}")

# 2. Real PyMuPDF vector N-up imposition
with tempfile.TemporaryDirectory(prefix="hn_nup_") as td:
    src_pdf = os.path.join(td, "src_10p.pdf")
    doc = fitz.open()
    for i in range(1, 11):
        pg = doc.new_page(width=595, height=842)
        pg.insert_text((72, 120), f"PAGE-{i:02d}", fontsize=28)
    doc.save(src_pdf)
    doc.close()

    for nup, expected_phys in ((2, 5), (4, 3), (6, 2), (8, 2), (16, 1)):
        out_pdf = os.path.join(td, f"out_{nup}up.pdf")
        res_path = nl.build_nup_pdf(src_pdf, out_pdf, nup)
        od = fitz.open(res_path)
        try:
            phys = len(od)
            check(f"build_nup_pdf({nup}-up) produces {expected_phys} pages",
                  os.path.isfile(res_path) and phys == expected_phys, f"phys={phys}")
            text_all = "\n".join(p.get_text() for p in od)
            check(f"build_nup_pdf({nup}-up) preserves vector text for pages 1 & 10",
                  "PAGE-01" in text_all and "PAGE-10" in text_all,
                  f"len={len(od)} text_sample={text_all[:80]!r}")
        finally:
            od.close()

    # Range subset: pages 2,3,4,5 (0-based [1,2,3,4]) at 4-up -> 1 physical page (single-page hard gate!)
    out_sub = os.path.join(td, "out_sub_4up.pdf")
    sub_path = nl.build_nup_pdf(src_pdf, out_sub, 4, page_indices=[1, 2, 3, 4])
    od = fitz.open(sub_path)
    try:
        sub_phys = len(od)
        check("build_nup_pdf with page_indices=[1,2,3,4] @ 4-up produces 1 physical page",
              sub_phys == 1, f"phys={sub_phys}")
        t = od[0].get_text()
        check("subset N-up contains only selected pages (2..5, not 1 or 6)",
              "PAGE-02" in t and "PAGE-05" in t and "PAGE-01" not in t and "PAGE-06" not in t, t)
    finally:
        od.close()

# 3. Pricing alignment between local calc_cost and backend calculate_price
sys.path.insert(0, BACKEND)
import app as backend_app  # noqa: E402

cases = [
    (4, 1, "on", "", "grayscale", 4),   # 4p @ 4-up = 1 physical -> simplex 0.30
    (8, 1, "on", "", "grayscale", 4),   # 8p @ 4-up = 2 physical -> 1 duplex 0.40
    (10, 2, "on", "", "color", 4),      # 10p @ 4-up = 3 physical -> (1*0.6 + 1*0.4)*2 = 2.00
    (12, 1, "off", "1-6", "color", 2),  # 6p @ 2-up = 3 physical simplex -> 3*0.4 = 1.20
]
for pc_n, copies, dup, rng, cm, nup in cases:
    loc_cost, _ = pc.calc_cost(pc_n, copies, dup, 0.3, 0.4, rng,
                               color_mode=cm, color_simplex_price=0.4, color_duplex_price=0.6,
                               pages_per_sheet=nup)
    be_per = backend_app.calculate_price(pc_n, dup, rng, prices=(0.3, 0.4),
                                         color_mode=cm, color_prices=(0.4, 0.6),
                                         pages_per_sheet=nup)
    be_cost = round(be_per * copies, 2)
    check(f"local vs backend N-up cost match ({pc_n}p,{copies}x,{dup},{rng},{cm},{nup}up)",
          abs(loc_cost - be_cost) < 1e-9, f"local={loc_cost} backend={be_cost}")

print(f"\nSummary: {len(fails)} failures")
sys.exit(1 if fails else 0)
