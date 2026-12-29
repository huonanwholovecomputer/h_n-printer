# -*- coding: utf-8 -*-
"""Behavioral verification for collate / uncollate across single-sided, auto-duplex,
manual duplex (physical paper simulation), and duplex stack."""
from __future__ import annotations

import os
import sys
import tempfile

ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
LOCAL_TOOL = os.path.join(ROOT, "local_print_tool")
sys.path.insert(0, LOCAL_TOOL)

import pdf_printer as pp  # noqa: E402
import manual_duplex as md  # noqa: E402
import duplex_stack as ds  # noqa: E402

fails: list[str] = []


def check(name: str, cond: bool, detail: str = "") -> None:
    if cond:
        print(f"[PASS] {name}")
    else:
        fails.append(f"{name}: {detail}")
        print(f"[FAIL] {name}" + (f" ({detail})" if detail else ""))


# 1. pdf_printer.build_render_sequence (0-based page indices, None = blank pad)
seq_s_col = pp.build_render_sequence([0, 1, 2], copies=3, duplex="off", collate=True)
seq_s_uncol = pp.build_render_sequence([0, 1, 2], copies=3, duplex="off", collate=False)
check("simplex collated: [0,1,2, 0,1,2, 0,1,2]",
      seq_s_col == [0, 1, 2, 0, 1, 2, 0, 1, 2], str(seq_s_col))
check("simplex uncollated: [0,0,0, 1,1,1, 2,2,2]",
      seq_s_uncol == [0, 0, 0, 1, 1, 1, 2, 2, 2], str(seq_s_uncol))

# Auto-duplex even pages (4 pages, 2 copies)
seq_de_col = pp.build_render_sequence([0, 1, 2, 3], copies=2, duplex="on", collate=True)
seq_de_uncol = pp.build_render_sequence([0, 1, 2, 3], copies=2, duplex="on", collate=False)
check("duplex even collated: [0,1,2,3, 0,1,2,3]",
      seq_de_col == [0, 1, 2, 3, 0, 1, 2, 3], str(seq_de_col))
check("duplex even uncollated (sheet-paired): [0,1,0,1, 2,3,2,3]",
      seq_de_uncol == [0, 1, 0, 1, 2, 3, 2, 3], str(seq_de_uncol))

# Auto-duplex odd pages (3 pages, 2 copies): sheet 0=(0,1), sheet 1=(2,blank)
seq_do_col = pp.build_render_sequence([0, 1, 2], copies=2, duplex="on", collate=True)
seq_do_uncol = pp.build_render_sequence([0, 1, 2], copies=2, duplex="on", collate=False)
check("duplex odd collated pads between copies: [0,1,2,None, 0,1,2]",
      seq_do_col == [0, 1, 2, None, 0, 1, 2], str(seq_do_col))
check("duplex odd uncollated pads non-final trailing sheet copies: [0,1,0,1, 2,None,2]",
      seq_do_uncol == [0, 1, 0, 1, 2, None, 2], str(seq_do_uncol))

# 2. manual_duplex: collated vs uncollated physical simulation
def simulate_physical_stack(plan: md.PrintPlan) -> list[tuple[int | None, int | None]]:
    """Simulate face-down output tray, flip/reinsert as one stack, and pass 2."""
    sheets = [[slot.page, None] for slot in plan.first_pass]
    # Face-down reverse_second: pass 2 prints top-to-bottom of inverted stack -> reversed order
    order2 = list(reversed(sheets)) if plan.reverse_second else sheets
    for sh, slot in zip(order2, plan.second_pass):
        sh[1] = slot.page
    return [(s[0], s[1]) for s in sheets]


fp = md.FilePlan("doc.pdf", [1, 2, 3, 4], duplex=True, color_mode="color")
plan_col = md.plan_passes([fp], copies=2, collate=True)
plan_uncol = md.plan_passes([fp], copies=2, collate=False)

phys_col = simulate_physical_stack(plan_col)
phys_uncol = simulate_physical_stack(plan_uncol)
check("manual duplex collated stack: (1,2),(3,4),(1,2),(3,4)",
      phys_col == [(1, 2), (3, 4), (1, 2), (3, 4)], str(phys_col))
check("manual duplex uncollated stack: (1,2),(1,2),(3,4),(3,4)",
      phys_uncol == [(1, 2), (1, 2), (3, 4), (3, 4)], str(phys_uncol))
check("manual duplex preserves color_mode on every slot of pass 1 & pass 2",
      all(c == "color" for c in plan_uncol.pass_color_modes(1))
      and all(c == "color" for c in plan_uncol.pass_color_modes(2)))

# Odd pages uncollated manual duplex (3 pages, 2 copies)
fp_odd = md.FilePlan("odd.pdf", [1, 2, 3], duplex=True, color_mode="bw")
plan_odd_uncol = md.plan_passes([fp_odd], copies=2, collate=False)
phys_odd_uncol = simulate_physical_stack(plan_odd_uncol)
check("manual duplex odd uncollated stack: (1,2),(1,2),(3,None),(3,None)",
      phys_odd_uncol == [(1, 2), (1, 2), (3, None), (3, None)], str(phys_odd_uncol))

# 3. duplex_stack persists color_mode inside file_plans
with tempfile.TemporaryDirectory(prefix="hn_dstack_") as td:
    st = ds.DuplexStack(printer_name="TestPrinter")
    st.add(ds.StackEntry.from_dict({
        "seq": 1,
        "pdf": "entry_001.pdf",
        "page_count": 4,
        "sheet_count": 2,
        "state": ds.STATE_DONE,
        "file_plans": [
            {"label": "a.pdf", "pages": [1, 2], "duplex": True, "color_mode": "color"},
            {"label": "b.pdf", "pages": [3, 4], "duplex": True, "color_mode": "bw"},
        ],
    }))
    ds.save_manifest(td, st)
    st2 = ds.load_manifest(td)
    fps = st2.file_plans()
    check("duplex_stack reloads color_mode per FilePlan",
          len(fps) == 2 and fps[0].color_mode == "color" and fps[1].color_mode == "bw",
          str([(x.label, x.color_mode) for x in fps]))
    plan2 = st2.build_plan()
    check("duplex_stack build_plan carries color_mode into pass 2",
          set(plan2.pass_color_modes(2)) == {"color", "bw"},
          str(plan2.pass_color_modes(2)))

print(f"\nSummary: {len(fails)} failures")
sys.exit(1 if fails else 0)
