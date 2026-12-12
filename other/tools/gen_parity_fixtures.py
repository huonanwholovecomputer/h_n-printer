#!/usr/bin/env python
"""gen_parity_fixtures.py — 生成 T2 parity 夹具（Python 真值 oracle）。

为什么要有它：C# 桌面端要重写 `local_print_tool/manual_duplex.py` 与
`printer_config.py` 里的页序/计费/页码口径。验收不能靠另一套手写的期望值，
必须由**真实 Python 模块**算出来冻结成 JSON，C# 侧逐条对齐（T3 逐 case 吃）。

铁律：
  · 这里**不许出现手算的期望值** —— 每个 expected 都是调用真实模块的返回值；
  · 输出必须确定性：无时间戳、无随机、无环境相关字段，case 按 id 排序，
    json.dump(ensure_ascii=False, indent=2, sort_keys=False) + 末尾 LF，
    同一份代码重复生成逐字节一致（`other/tests/verify_parity_fixtures.py` 负责比对）。

schema（root 冻结，字段名不要改）：

  公共外层 {"schema":"parity.v1","kind":"<文件名去.json>","source":[...],
            "caseCount":N,"cases":[...]}

  六份夹具：
    duplex_plans.json   manual_duplex.plan_passes（+ file_plans_for_pages 封面拆单入口）
    sheet_counts.json   manual_duplex.count_sheets + charge_units
    pricing.json        printer_config.calc_cost
    effective_pages.json printer_config._count_pages_in_range + selected_pages
    job_chunks.json     pdf_printer.plan_job_chunks（硬规矩 19）
    flip_gates.json     gui.ManualDuplexDialog 的放行闸门四个方法（硬规矩 12）

封面拆单入口（input 用 `fromPages` 取代 `files`）的 case，`plan_passes` 一律用
**模块默认参数**：copies=1、first="odd"、reverse_second=True、second_rotate_180=True
（与 31 页特殊 case 的文字要求一致）。`fromPages.secondRotate` 是 FilePlan.second_rotate（null = 按默认）。

用法::

    $env:PYTHONUTF8=1; python other/tools/gen_parity_fixtures.py
    python other/tools/gen_parity_fixtures.py --out <目录>
"""

from __future__ import annotations

import argparse
import json
import logging
import sys
from pathlib import Path

REPO_ROOT = Path(__file__).resolve().parents[2]
PKG_DIR = REPO_ROOT / "local_print_tool"
if str(PKG_DIR) not in sys.path:
    sys.path.insert(0, str(PKG_DIR))

import manual_duplex  # noqa: E402
import pdf_printer  # noqa: E402  （只取 plan_job_chunks 纯函数；模块导入不碰打印机）
import printer_config  # noqa: E402

# 仅 flip_gates 一份夹具要 import gui：放行闸门的唯一真相是
# `ManualDuplexDialog.flip_gate_at / _pass2_gate_at / _pass2_gate_wait / _prev2_confirm_gate`。
# 这些方法只读实例属性，所以用 `__new__` 造一个「无控件」的对话框实例来取真值，
# 不创建 QApplication、不显示窗口；导入本身在无显示环境实测 0.4s（PySide6 已在依赖里）。
import gui  # noqa: E402

# printer_config 会为"非法页码片段已忽略"打 warning（本进程里是预期行为，不是故障），
# 只压这一层日志，避免验收输出被刷屏；不改模块本身。
logging.getLogger("printer_config").setLevel(logging.ERROR)

FIXTURE_DIR = REPO_ROOT / "other" / "tests" / "fixtures" / "parity"
SCHEMA = "parity.v1"

# 封面拆单（fromPages）分支固定使用的 plan_passes 参数（= 模块默认值）。
FROMPAGES_PASS_DEFAULTS = {
    "copies": 1,
    "first": "odd",
    "reverse_second": True,
    "second_rotate_180": True,
}


# ───────────────────────────── 公共工具 ─────────────────────────────

def _dump(path: Path, payload: dict) -> int:
    """确定性写盘：UTF-8、LF、indent=2、末尾换行。返回字节数。"""
    path.parent.mkdir(parents=True, exist_ok=True)
    text = json.dumps(payload, ensure_ascii=False, indent=2, sort_keys=False) + "\n"
    with path.open("w", encoding="utf-8", newline="\n") as fh:
        fh.write(text)
    return len(text.encode("utf-8"))


def _file_in(label: str, pages, duplex: bool, second_rotate=None) -> dict:
    return {
        "label": label,
        "pages": [int(p) for p in pages],
        "duplex": bool(duplex),
        "secondRotate": second_rotate,
    }


def _plan_expected(plan: manual_duplex.PrintPlan) -> dict:
    """由真实 PrintPlan 摊出冻结 schema 的 expected（不手抄任何页序）。"""
    return {
        "sheets": [
            {
                "label": sh.label,
                "a": sh.side_a,
                "b": sh.side_b,
                "rot": bool(sh.rotate_second),
            }
            for sh in plan.sheets
        ],
        "firstPass": [
            {
                "label": slot.label,
                "page": slot.page,
                "sheet": slot.sheet_index,
                "rot": bool(slot.rotate),
            }
            for slot in plan.first_pass
        ],
        "secondPass": [
            {
                "label": slot.label,
                "page": slot.page,
                "sheet": slot.sheet_index,
                "rot": bool(slot.rotate),
            }
            for slot in plan.second_pass
        ],
        "sheetCount": plan.sheet_count,
        "blankSlotsFirst": plan.blank_slots_first,
        "blankSlotsSecond": plan.blank_slots_second,
    }


def _finish(kind: str, source: list[str], cases: list[dict]) -> dict:
    cases.sort(key=lambda c: c["id"])
    ids = [c["id"] for c in cases]
    assert len(ids) == len(set(ids)), f"{kind}: 有重复 id"
    return {
        "schema": SCHEMA,
        "kind": kind,
        "source": list(source),
        "caseCount": len(cases),
        "cases": cases,
    }


# ───────────────────────── (a) duplex_plans.json ─────────────────────────

def _duplex_case(case_id: str, files_in: list[dict], copies: int, first: str,
                 reverse_second: bool, second_rotate_180: bool) -> dict:
    fps = [
        manual_duplex.FilePlan(f["label"], f["pages"], f["duplex"], f["secondRotate"])
        for f in files_in
    ]
    plan = manual_duplex.plan_passes(
        fps,
        copies=copies,
        first=first,
        reverse_second=reverse_second,
        second_rotate_180=second_rotate_180,
    )
    expected = _plan_expected(plan)
    if plan.notes:                      # 空批次 / 整批单面 的提示要一起冻住
        expected["notes"] = list(plan.notes)
    return {
        "id": case_id,
        "input": {
            "files": files_in,
            "copies": copies,
            "first": first,
            "reverseSecond": bool(reverse_second),
            "secondRotate180": bool(second_rotate_180),
        },
        "expected": expected,
    }


def _from_pages_case(case_id: str, pages, simplex_pages, duplex: bool = True) -> dict:
    """封面拆单入口：file_plans_for_pages → plan_passes（模块默认参数）。"""
    pl = [int(p) for p in pages]
    sx = [int(p) for p in simplex_pages]
    file_plans = manual_duplex.file_plans_for_pages(
        "a.pdf", pl, duplex=duplex, simplex_pages=sx, second_rotate=None
    )
    plan = manual_duplex.plan_passes(file_plans, **FROMPAGES_PASS_DEFAULTS)
    expected = _plan_expected(plan)
    expected["filePlans"] = [
        {
            "label": fp.label,
            "pages": list(fp.pages),
            "duplex": bool(fp.duplex),
            "secondRotate": fp.second_rotate,
        }
        for fp in file_plans
    ]
    if plan.notes:
        expected["notes"] = list(plan.notes)
    return {
        "id": case_id,
        "input": {
            "fromPages": {
                "label": "a.pdf",
                "pages": pl,
                "duplex": bool(duplex),
                "simplexPages": sx,
                "secondRotate": None,
            }
        },
        "expected": expected,
    }


def build_duplex_plans() -> dict:
    cases: list[dict] = []

    # 全交叉网格：n=1..12 × duplex × copies 1/2/3 × first odd/even ×
    #            reverseSecond × secondRotate180（12×2×3×2×2×2 = 576）
    for n in range(1, 13):
        pages = list(range(1, n + 1))
        for duplex in (True, False):
            tag = "duplex" if duplex else "simplex"
            for copies in (1, 2, 3):
                for first in ("odd", "even"):
                    for rev in (True, False):
                        for rot in (True, False):
                            case_id = (f"grid_p{n:02d}_{tag}_c{copies}_{first}"
                                       f"_rev{int(rev)}_rot{int(rot)}")
                            cases.append(_duplex_case(
                                case_id,
                                [_file_in("a.pdf", pages, duplex)],
                                copies, first, rev, rot,
                            ))

    # 特殊 case（前缀 special_）
    # 31 页封面拆单：第 1 页单面 + 16..23 单面、其余双面。
    # 期望 20 张纸（1 单面 + [2..15] 双面 7 张 + [16..23] 单面 8 张 + [24..31] 双面 4 张）
    # —— 但这里的期望值仍由真实模块算出，下面只是断言注释里的数字对得上。
    cover_split_31 = _from_pages_case(
        "special_cover_split_31",
        list(range(1, 32)),
        [1] + list(range(16, 24)),
        duplex=True,
    )
    assert cover_split_31["expected"]["sheetCount"] == 20, cover_split_31["expected"]["sheetCount"]
    cases.append(cover_split_31)

    cases.append(_from_pages_case(
        "special_cover_split_12", list(range(1, 13)), [1, 6, 7], duplex=True))
    cases.append(_from_pages_case(
        "special_cover_split_5_head_tail", list(range(1, 6)), [1, 5], duplex=True))
    # 单面页全在范围外 → 退回"一条双面计划"的老口径
    cases.append(_from_pages_case(
        "special_cover_split_out_of_range", list(range(1, 7)), [9, 10], duplex=True))

    # 段尾落单：3 / 5 / 7 页双面（奇数尾）
    for n in (3, 5, 7):
        cases.append(_duplex_case(
            f"special_odd_tail_{n}",
            [_file_in("a.pdf", list(range(1, n + 1)), True)],
            1, "odd", True, True,
        ))

    # 空页码范围 → 0 张纸 + notes 非空
    empty = _duplex_case(
        "special_empty_pages",
        [_file_in("a.pdf", [], True)],
        1, "odd", True, True,
    )
    assert empty["expected"]["sheetCount"] == 0 and empty["expected"].get("notes")
    cases.append(empty)

    # 多文件混排：双面 5 页 + 单面 4 页，copies=2
    cases.append(_duplex_case(
        "special_multi_file_mixed",
        [_file_in("a.pdf", list(range(1, 6)), True),
         _file_in("b.pdf", list(range(1, 5)), False)],
        2, "odd", True, True,
    ))

    # 纯单面批次 → 触发「整批都是单面文件」提示（notes 一起冻结）
    all_simplex = _duplex_case(
        "special_all_simplex_batch",
        [_file_in("a.pdf", list(range(1, 5)), False)],
        1, "odd", True, True,
    )
    assert all_simplex["expected"].get("notes")
    cases.append(all_simplex)

    return _finish(
        "duplex_plans",
        [
            "manual_duplex.plan_passes",
            "manual_duplex.file_plans_for_pages",
            "manual_duplex.build_sheets",
        ],
        cases,
    )


# ───────────────────────── (b) sheet_counts.json ─────────────────────────

def _sheet_count_case(case_id: str, pages, simplex_pages) -> dict:
    pl = [int(p) for p in pages]
    sx = [int(p) for p in simplex_pages]
    sheet_count = manual_duplex.count_sheets(pl, sx)
    duplex_sheets, single_sheets = manual_duplex.charge_units(pl, sx)
    # 张数守恒：页序口径摊出来的纸 = 计费单元之和
    assert sheet_count == duplex_sheets + single_sheets, (
        case_id, sheet_count, duplex_sheets, single_sheets)
    return {
        "id": case_id,
        "input": {"pages": pl, "simplexPages": sx},
        "expected": {
            "sheetCount": sheet_count,
            "duplexSheets": duplex_sheets,
            "singleSheets": single_sheets,
        },
    }


def build_sheet_counts() -> dict:
    cases: list[dict] = []

    # 纯双面 n=1..12
    for n in range(1, 13):
        cases.append(_sheet_count_case(f"sc_duplex_n{n:02d}", list(range(1, n + 1)), []))

    # 纯单面 n=1..12（把所有页都列为单面页）
    for n in range(1, 13):
        pages = list(range(1, n + 1))
        cases.append(_sheet_count_case(f"sc_simplex_n{n:02d}", pages, pages))

    # 混排：单面页落在首 / 中 / 尾
    mixed = [
        (list(range(1, 7)), [1]),
        (list(range(1, 7)), [3]),
        (list(range(1, 7)), [6]),
        (list(range(1, 7)), [1, 3, 6]),
        (list(range(1, 8)), [4]),
        (list(range(1, 9)), [1, 2, 7, 8]),
        (list(range(1, 13)), [1, 6, 7, 12]),
        (list(range(2, 7)), [1]),          # simplex 落在范围外 → 全双面
        (list(range(1, 6)), [1]),          # 段尾落单（2..5 = 2 张双面）
        (list(range(1, 6)), [1, 5]),
        (list(range(1, 7)), [1, 2]),
        (list(range(1, 4)), []),
    ]
    for i, (pages, sx) in enumerate(mixed):
        slug = "-".join(str(p) for p in sx) or "none"
        cases.append(_sheet_count_case(f"sc_mix{i:02d}_n{len(pages):02d}_s{slug}", pages, sx))

    # 边界
    cases.append(_sheet_count_case("sc_edge_simplex_outside", list(range(1, 6)), [9, 99]))
    cases.append(_sheet_count_case("sc_edge_simplex_all", list(range(1, 5)), [1, 2, 3, 4]))
    cases.append(_sheet_count_case("sc_edge_simplex_zero_and_neg", list(range(1, 7)), [0, -3, 20]))
    cases.append(_sheet_count_case("sc_edge_pages_empty", [], []))
    cases.append(_sheet_count_case("sc_edge_pages_empty_with_simplex", [], [1, 2]))

    return _finish(
        "sheet_counts",
        [
            "manual_duplex.count_sheets",
            "manual_duplex.charge_units",
            "manual_duplex.split_simplex_runs",
        ],
        cases,
    )


# ───────────────────────── (c) pricing.json ─────────────────────────

_PRICING_PRICES = [(0.2, 0.3, "A"), (0.15, 0.25, "B")]
_PRICING_RANGES = ["", "1-3,5", "3-5", "23-4", "1-999"]
_PRICING_SIMPLEX = ["", "1", "1,16-23"]


def _pricing_case(duplex: str, page_count: int, copies: int, range_idx: int,
                  simplex_idx: int, price_idx: int) -> dict:
    simplex_price, duplex_price, price_tag = _PRICING_PRICES[price_idx]
    page_range = _PRICING_RANGES[range_idx]
    simplex_pages = _PRICING_SIMPLEX[simplex_idx]
    cost, formula = printer_config.calc_cost(
        page_count,
        copies,
        duplex,
        simplex_price=simplex_price,
        duplex_price=duplex_price,
        page_range=page_range,
        simplex_pages=simplex_pages,
    )
    case_id = (f"pr_{duplex}_p{page_count}_c{copies}"
               f"_r{range_idx}_s{simplex_idx}_px{price_tag}")
    return {
        "id": case_id,
        "input": {
            "pageCount": int(page_count),
            "copies": int(copies),
            "duplex": duplex,
            "simplexPrice": simplex_price,
            "duplexPrice": duplex_price,
            "pageRange": page_range,
            "simplexPages": simplex_pages,
        },
        "expected": {"cost": round(cost, 6), "formula": formula},
    }


def build_pricing() -> dict:
    seen: set[tuple] = set()
    cases: list[dict] = []

    def add(duplex, page_count, copies, range_idx, simplex_idx, price_idx):
        key = (duplex, page_count, copies, range_idx, simplex_idx, price_idx)
        if key in seen:
            return
        seen.add(key)
        cases.append(_pricing_case(*key))

    # 主干：duplex × pageCount 1..12 × copies 1/2/3 × 空范围；再叠 4 种非空范围
    for duplex in ("on", "off"):
        for n in range(1, 13):
            for copies in (1, 2, 3):
                add(duplex, n, copies, 0, 0, 0)
                for range_idx in (1, 2, 3, 4):
                    add(duplex, n, copies, range_idx, 0, 0)

    # 混排「一部分页单面」：simplexPages 空 / "1" / "1,16-23"
    for duplex in ("on", "off"):
        for n in (5, 12):
            for copies in (1, 2):
                for range_idx in (0, 1, 3, 4):
                    for simplex_idx in (1, 2):
                        add(duplex, n, copies, range_idx, simplex_idx, 0)

    # 第二组单价 0.15/0.25（确认算式文本没有写死两位以外的假设）
    for duplex in ("on", "off"):
        for n in range(1, 13):
            for copies in (1, 2):
                for range_idx in (0, 2):
                    add(duplex, n, copies, range_idx, 0, 1)
    add("on", 12, 2, 1, 2, 1)
    add("off", 12, 2, 1, 2, 1)

    # pageCount <= 0 → (0.0, "")
    add("on", 0, 1, 0, 0, 0)
    add("off", 0, 1, 0, 0, 0)
    add("on", -3, 2, 0, 0, 1)

    return _finish(
        "pricing",
        [
            "printer_config.calc_cost",
            "printer_config.selected_pages",
            "printer_config.simplex_page_set",
            "manual_duplex.charge_units",
        ],
        cases,
    )


# ──────────────────── (d) effective_pages.json ────────────────────

_EFFECTIVE_RANGES = [
    "",                     # 空串 = 全部
    "   ",                  # 纯空白 = 全部
    "5",                    # 单页
    "1-3",                  # 连续范围
    "1-3,5",                # 逗号混排
    "1、3，5；7",            # 全角分隔符
    "0-3",                  # 下界越界
    "1-999",                # 上界越界
    "5-3",                  # 倒序（长度 1 的起页）
    "23-4",                 # 智能拆分 2 + 3-4
    "abc",                  # 非法
    "1-2-x",                # 非法（一半）
]


def build_effective_pages() -> dict:
    cases: list[dict] = []
    for total in (1, 5, 12, 100):
        for i, page_range in enumerate(_EFFECTIVE_RANGES):
            count = printer_config._count_pages_in_range(page_range, total)
            pages = sorted(printer_config.selected_pages(page_range, total))
            cases.append({
                "id": f"ep_r{i:02d}_t{total:03d}",
                "input": {"pageRange": page_range, "totalPages": total},
                "expected": {"count": count, "pages": pages},
            })
    return _finish(
        "effective_pages",
        [
            "printer_config._count_pages_in_range",
            "printer_config.selected_pages",
            "printer_config._parse_range_parts",
        ],
        cases,
    )


# ─────────────────── (f) flip_gates.json（硬规矩 12 的算术）───────────────────

def _flip_num(value) -> str:
    """把数值压进 case id（确定性；None 写 null）。"""
    if value is None:
        return "null"
    return f"{float(value):g}"


def _bare_dialog():
    """无 Qt 控件的对话框实例：这些方法只读属性，取真值不需要 QApplication。"""
    return gui.ManualDuplexDialog.__new__(gui.ManualDuplexDialog)


def _flip_case(case_id: str, estimate, ratio, extra, timeout, seen, deadline) -> dict:
    gate = gui.ManualDuplexDialog.flip_gate_at(estimate, ratio, extra)

    dlg = _bare_dialog()
    dlg._flip_gate_at = gate
    dlg._flip_timeout = int(timeout)
    effective = dlg._pass2_gate_at()

    dlg._mode = "pass1"
    dlg._pass1_seen = lambda: float(seen)     # 替掉时钟读数，取真实 wait 公式
    wait = dlg._pass2_gate_wait()

    prev2 = None
    if deadline is not None:
        p = _bare_dialog()
        p._pass1_est = float(estimate or 0.0)
        p._gate_ratio = 0.5 if ratio is None else float(ratio)
        p._prev_deadline = float(deadline)
        prev2 = p._prev2_confirm_gate()

    return {
        "id": case_id,
        "input": {
            "estimate": float(estimate or 0.0),
            "ratio": None if ratio is None else float(ratio),
            "extra": float(extra or 0.0),
            "flipTimeout": int(timeout),
            "seenSeconds": float(seen),
            "prevDeadline": None if deadline is None else float(deadline),
        },
        "expected": {
            "gate": gate,
            "effectiveGate": effective,
            "wait": wait,
            "prev2Gate": prev2,
        },
    }


def build_flip_gates() -> dict:
    """放行闸门真值（硬规矩 12）—— 吃 gui.ManualDuplexDialog 的四个真实方法。"""
    cases: list[dict] = []
    estimates = (0, 0.5, 1, 2, 5, 10, 12.6, 29, 30, 40, 51, 60, 100, 300, 600, 1000)
    ratios = (None, 0.0, 0.25, 0.5, 0.6, 1.0, 1.5, -0.5)
    extras = (0.0, 5.0, -3.0)

    for est in estimates:
        for ratio in ratios:
            for extra in extras:
                cid = (f"fg_e{_flip_num(est)}_r{_flip_num(ratio)}"
                       f"_x{_flip_num(extra)}_t600_s0")
                cases.append(_flip_case(cid, est, ratio, extra, 600, 0.0, None))

    # 超时钳制 × 已用秒数（含「差 0.1 秒仍灰」「到点放开」两个界值）
    for est, ratio, extra in ((40, 0.6, 5.0), (100, 0.5, 0.0), (12.6, 0.6, 0.0),
                              (600, 0.5, 0.0), (1000, 1.0, 0.0), (0, 0.5, 0.0)):
        gate = gui.ManualDuplexDialog.flip_gate_at(est, ratio, extra)
        for timeout in (600, 60, 29, 0):
            # 去重：gate = 0 时 gate/2、gate-0.1、gate、gate+1 会塌成同一组界值。
            for seen in sorted({0.0, gate / 2.0, max(0.0, gate - 0.1), gate, gate + 1.0}):
                cid = (f"fgt_e{_flip_num(est)}_r{_flip_num(ratio)}_x{_flip_num(extra)}"
                       f"_t{timeout}_s{_flip_num(seen)}")
                cases.append(_flip_case(cid, est, ratio, extra, timeout, seen, None))

    # 上一批第 2 趟确认闸门：不加翻页准备、且钳在自动放行时刻之前 1 秒
    for est in (12.6, 40, 51, 100, 600):
        for ratio in (None, 0.6):
            for deadline in (10.0, 70.0, 1000.0):
                cid = (f"fgp_e{_flip_num(est)}_r{_flip_num(ratio)}_d{_flip_num(deadline)}")
                cases.append(_flip_case(cid, est, ratio, 0.0, 60, 0.0, deadline))

    return _finish(
        "flip_gates",
        [
            "gui.ManualDuplexDialog.flip_gate_at",
            "gui.ManualDuplexDialog._pass2_gate_at",
            "gui.ManualDuplexDialog._pass2_gate_wait",
            "gui.ManualDuplexDialog._prev2_confirm_gate",
        ],
        cases,
    )


def build_job_chunks() -> dict:
    """大作业分块（硬规矩 19）—— 直接吃 pdf_printer.plan_job_chunks 的真实返回值。"""
    combos: list[tuple[int, str, int, int, bool]] = []
    for total in (0, 1, 39, 40, 41, 59, 60, 61, 100, 400):
        for duplex in ("off", "on"):
            for split_allowed in (True, False):
                combos.append((total, duplex, pdf_printer.BIG_JOB_CHUNK_SIDES,
                               pdf_printer.BIG_JOB_CHUNK_THRESHOLD, split_allowed))
    combos += [
        (61, "on", 41, 60, True),       # 奇数块在双面下取偶 ⇒ 40
        (80, "on", 3, 0, True),         # 奇数 3 ⇒ 2
        (80, "off", 3, 0, True),        # 单面不取偶
        (61, "on", 0, 60, True),        # chunk=0 关闭分块
        (61, "on", -5, 60, True),       # 夹到 0 ⇒ 关闭
        (61, "on", 500, 60, True),      # 夹到 400 ⇒ 单块
        (500, "on", 400, 60, True),
        (61, "on", 40, -1, True),       # 阈值夹到 0
        (61, "on", 40, 1000000, True),  # 阈值夹到上限 ⇒ 单块
        (40, "on", 40, 60, True),       # chunk == total ⇒ 单块（先判后取偶）
        (41, "on", 41, 60, True),       # chunk == total 且奇数 ⇒ 单块，不取偶
        (60, "on", 40, 60, True),       # total == threshold ⇒ 单块
        (61, "off", 40, 60, True),
    ]

    cases: list[dict] = []
    seen: set[tuple] = set()
    for total, duplex, chunk, threshold, split_allowed in combos:
        key = (total, duplex, chunk, threshold, split_allowed)
        if key in seen:
            continue
        seen.add(key)
        spans = pdf_printer.plan_job_chunks(
            total,
            duplex=duplex,
            chunk_sides=chunk,
            threshold=threshold,
            split_allowed=split_allowed,
        )
        case_id = (
            f"jc_t{total:03d}_{duplex}_"
            f"{'split' if split_allowed else 'nosplit'}_c{chunk}_th{threshold}"
        )
        cases.append({
            "id": case_id,
            "input": {
                "totalSides": total,
                "duplex": duplex,
                "chunkSides": chunk,
                "threshold": threshold,
                "splitAllowed": split_allowed,
            },
            "expected": {"spans": [[int(start), int(end)] for start, end in spans]},
        })
    return _finish(
        "job_chunks",
        ["pdf_printer.plan_job_chunks", "pdf_printer._clamp_int"],
        cases,
    )


# ───────────────────────────── 入口 ─────────────────────────────

def generate_all(out_dir: Path | str | None = None) -> dict[str, dict]:
    """生成全部夹具到 out_dir（默认 other/tests/fixtures/parity）。返回 {kind: 摘要}。"""
    target = Path(out_dir) if out_dir is not None else FIXTURE_DIR
    builders = {
        "duplex_plans": build_duplex_plans,
        "sheet_counts": build_sheet_counts,
        "pricing": build_pricing,
        "effective_pages": build_effective_pages,
        "job_chunks": build_job_chunks,
        "flip_gates": build_flip_gates,
    }
    summary: dict[str, dict] = {}
    for kind, builder in builders.items():
        payload = builder()
        assert payload["caseCount"] == len(payload["cases"])
        path = target / f"{kind}.json"
        size = _dump(path, payload)
        summary[kind] = {
            "path": path,
            "bytes": size,
            "caseCount": payload["caseCount"],
        }

    total = sum(item["caseCount"] for item in summary.values())
    assert len(summary) >= 4, f"夹具份数不足: {len(summary)}"
    assert total >= 200, f"总用例不足 200: {total}"
    return summary


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description="生成 T2 parity 夹具（真实模块计算）")
    parser.add_argument("--out", default=None, help="输出目录（默认 other/tests/fixtures/parity）")
    args = parser.parse_args(argv)

    summary = generate_all(args.out)
    total = sum(item["caseCount"] for item in summary.values())
    for kind, item in summary.items():
        print(f"  {kind:16s} caseCount={item['caseCount']:4d}  bytes={item['bytes']:7d}  "
              f"-> {item['path']}")
    print(f"共 {len(summary)} 份夹具、{total} 条用例")
    return 0


if __name__ == "__main__":
    sys.exit(main())
