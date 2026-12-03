#!/usr/bin/env python
# -*- coding: utf-8 -*-
"""ink_coverage.py — 打印页墨量覆盖率采集（纯计算，不依赖打印机/Windows）。

口径（与 `docs/开发计划_覆盖率采集与理论页数耗材口径_2026-12-02.md` 一致）：
    页覆盖率 c_p = Σ(255 - v) / (255 · N)      v = 8bit 灰度像素值，N = 参与统计的像素数
    千分比 milli = round(c_p × 1000)，落库/上报都用整数千分比
    等效标准页 equiv5 = Σ(c_p) / 0.05          = Σ(milli) / 50
    文件均覆盖 avg = 各页 c_p 的算术平均（百分比，0~100）

设计要点：
  · 只做"灰度直方图"这一件事 —— 均值与旋转无关，所以调用方在旋转位图**之前**测；
  · `image.histogram()` 是 C 层实现，600dpi A4（约 35MB）单页 20~40ms；
  · 本模块不持有任何位图；调用方把 PIL Image 传进来，算完即弃（硬规矩 4）；
  · 空白占位页（手动双面补位、副本分隔页）不测覆盖率，只累计 blanks。

`CoverageCollector` 就是 `pdf_printer` 的 `coverage_sink`：可调用对象，
每面回调一次 `(page_index, copy_index, milli)`；空白占位页回调
`(None, copy_index, None)`。手工双面两趟共用一个 collector，靠
`(page_index, copy_index)` 去重，不会重复计页。
"""

from __future__ import annotations

import math
import uuid
from typing import Iterable, Optional

UNIT = 1000                    # 千分比
FIVE_PERCENT = 0.05            # 一个"等效标准页"的墨量
MAX_MILLI = UNIT


def _as_l(image) -> "object":
    """统一成 8bit 灰度图（"1" 模式先展开成 0/255，保证公式口径一致）。"""
    if image.mode == "L":
        return image
    return image.convert("L")


def coverage_milli(image, box: Optional[tuple[int, int, int, int]] = None) -> int:
    """一张 8bit（或 1bit/RGB）位图的墨量覆盖率，返回 0..1000 的千分比。

    box: PIL 裁剪框 (left, upper, right, lower)，None = 整张。
         统计区域为空/非法时返回 0（绝不抛异常 —— 采集永远不许影响打印）。
    """
    try:
        if image is None or int(getattr(image, "width", 0)) <= 0 \
                or int(getattr(image, "height", 0)) <= 0:
            return 0
        if box is not None:
            left, upper, right, lower = (int(v) for v in box)
            left = max(0, min(left, image.width))
            upper = max(0, min(upper, image.height))
            right = max(left, min(right, image.width))
            lower = max(upper, min(lower, image.height))
            if right <= left or lower <= upper:
                return 0
            image = image.crop((left, upper, right, lower))
        gray = _as_l(image)
        hist = gray.histogram()          # L 模式固定 256 个桶
        total = 0
        ink = 0
        for value, count in enumerate(hist):
            if count:
                total += count
                ink += (255 - value) * count
        if total <= 0:
            return 0
        return max(0, min(MAX_MILLI, int(round(ink * UNIT / (255.0 * total)))))
    except Exception:
        # 采集是旁路：任何异常都当成"这一页没测到"，由上层标 estimated/unmeasured
        return 0


def visible_image_box(
    image_size: tuple[int, int],
    draw_size: tuple[int, int],
    printable_size: tuple[int, int],
    rotated: bool = False,
) -> Optional[tuple[int, int, int, int]]:
    """把"居中贴图后被纸张裁掉的部分"换算成**原图**上的整数裁剪框。

    image_size: 渲染位图尺寸（旋转前）
    draw_size:  贴到纸张上的矩形尺寸（旋转后，即 GDI 的 draw_w/draw_h）
    printable_size: 可打印区像素
    rotated:    True 表示位图随后会整页转 90°（横向页铺满），此时位图宽对应 draw 高

    返回 None 表示整页都在纸张外（此时覆盖率按 0 计）。
    """
    try:
        iw, ih = int(image_size[0]), int(image_size[1])
        dw, dh = int(draw_size[0]), int(draw_size[1])
        pw, ph = int(printable_size[0]), int(printable_size[1])
        if iw <= 0 or ih <= 0 or dw <= 0 or dh <= 0 or pw <= 0 or ph <= 0:
            return None
        x0 = (pw - dw) // 2
        y0 = (ph - dh) // 2
        vx0, vy0 = max(0, x0), max(0, y0)
        vx1, vy1 = min(pw, x0 + dw), min(ph, y0 + dh)
        if vx1 <= vx0 or vy1 <= vy0:
            return None
        # 不可见边距（draw 坐标系）
        left = vx0 - x0
        right = (x0 + dw) - vx1
        top = vy0 - y0
        bottom = (y0 + dh) - vy1
        if rotated:
            sx = iw / float(dh)          # 位图宽 == draw 高
            sy = ih / float(dw)          # 位图高 == draw 宽
            box = (
                int(math.ceil(top * sx)),
                int(math.ceil(left * sy)),
                iw - int(math.ceil(bottom * sx)),
                ih - int(math.ceil(right * sy)),
            )
        else:
            sx = iw / float(dw)
            sy = ih / float(dh)
            box = (
                int(math.ceil(left * sx)),
                int(math.ceil(top * sy)),
                iw - int(math.ceil(right * sx)),
                ih - int(math.ceil(bottom * sy)),
            )
        if box[2] <= box[0] or box[3] <= box[1]:
            return None
        return box
    except Exception:
        return None


def equiv5_from_milli(pages: Iterable[int]) -> float:
    """Σ(千分比) / 50 → 等价于 5% 标准页的数量。"""
    return sum(int(p or 0) for p in pages) / float(UNIT * FIVE_PERCENT)


def avg_percent_from_milli(pages: Iterable[int]) -> float:
    """各页覆盖率的算术平均，百分比（0~100）。"""
    vals = [int(p or 0) for p in pages]
    if not vals:
        return 0.0
    return sum(vals) / float(len(vals)) / (UNIT / 100.0)


class CoverageCollector:
    """`pdf_printer` 的 `coverage_sink`：逐面收数，最后 `result()` 出一个 run。

    一个 run = 一次打印事件（普通单/一个合并作业/手动双面一整批）。
    同一 `(page_index, copy_index)` 只记第一次 —— 手动双面两趟共用它时，
    若某页意外两趟都出现，也不会把墨量翻倍。
    """

    def __init__(self, run_id: Optional[str] = None):
        self.run_id = str(run_id or uuid.uuid4().hex)
        self._milli: dict[tuple[int, int], int] = {}
        self._order: list[tuple[int, int]] = []
        self.blanks = 0
        self.source = "gdi"
        self.calls = 0

    # ── sink 接口 ────────────────────────────────────────────────
    def __call__(self, page_index, copy_index, milli) -> None:
        self.calls += 1
        if page_index is None:
            self.blanks += 1
            return
        key = (int(page_index), int(copy_index or 0))
        if key not in self._milli:
            self._order.append(key)
            self._milli[key] = max(0, min(MAX_MILLI, int(milli or 0)))
        # 重复（两趟/重试）保留第一次的测量值

    # ── 结果 ────────────────────────────────────────────────────
    @property
    def pages(self) -> list[int]:
        return [self._milli[k] for k in self._order]

    def result(self, source: Optional[str] = None) -> dict:
        pages = self.pages
        return {
            "run_id": self.run_id,
            "pages": pages,
            "blanks": int(self.blanks),
            "avg": round(avg_percent_from_milli(pages), 2),
            "equiv5": round(equiv5_from_milli(pages), 2),
            "source": str(source or self.source or "gdi"),
        }

    def split_by_sizes(self, sizes: list[int]) -> list[dict]:
        """按"各段内容页数"切分（合并作业：文件/副本段在合并 PDF 里首尾相接）。

        sizes 的合计必须 ≤ 已测内容页数；多出来的页（理论上不该有）忽略。
        每段用**同一个 run_id**，`seq` 标段号，便于后端把同一次打印的几份纸归在一起。
        """
        out: list[dict] = []
        cursor = 0
        pages = self.pages
        for seq, size in enumerate(sizes):
            n = max(0, int(size or 0))
            chunk = pages[cursor:cursor + n]
            cursor += n
            out.append({
                "run_id": self.run_id,
                "seq": seq,
                "pages": chunk,
                "blanks": 0,
                "avg": round(avg_percent_from_milli(chunk), 2),
                "equiv5": round(equiv5_from_milli(chunk), 2),
                "source": self.source,
            })
        return out

    def split_by_page_lists(self, page_lists: list[list[int]]) -> list[dict]:
        """按"每段包含哪些 PDF 页号"切分（手动双面：两趟的页号混在同一个 collector 里）。"""
        out: list[dict] = []
        for seq, pages_in in enumerate(page_lists):
            wanted = [int(p) for p in (pages_in or [])]
            chunk = [self._milli[(p, 0)] for p in wanted if (p, 0) in self._milli]
            out.append({
                "run_id": self.run_id,
                "seq": seq,
                "pages": chunk,
                "blanks": 0,
                "avg": round(avg_percent_from_milli(chunk), 2),
                "equiv5": round(equiv5_from_milli(chunk), 2),
                "source": self.source,
            })
        return out


def make_result(run_id: Optional[str], pages: Iterable[int],
                blanks: int = 0, source: Optional[str] = None) -> dict:
    """用已知页序列直接成型一条 run（合并作业按任务切分、人工兜底录入时用）。"""
    ps = [max(0, min(MAX_MILLI, int(p or 0))) for p in (pages or [])]
    return {
        "run_id": str(run_id or uuid.uuid4().hex),
        "pages": ps,
        "blanks": int(blanks or 0),
        "avg": round(avg_percent_from_milli(ps), 2),
        "equiv5": round(equiv5_from_milli(ps), 2),
        "source": str(source or "gdi"),
    }


def unmeasured(run_id: Optional[str] = None) -> dict:
    """没走 GDI 渲染（Sumatra/循环兜底/xlsx）时的占位结果。"""
    return {
        "run_id": str(run_id or uuid.uuid4().hex),
        "pages": [],
        "blanks": 0,
        "avg": 0.0,
        "equiv5": 0.0,
        "source": "unmeasured",
    }


def merge_results(results: Iterable[dict], run_id: Optional[str] = None) -> dict:
    """把同一个文件/订单的多个 run 合成上报用的汇总（不改各 run 自身的口径）。"""
    rs = [r for r in (results or []) if r]
    pages: list[int] = []
    blanks = 0
    unmeasured_n = 0
    for r in rs:
        pages.extend(int(p or 0) for p in (r.get("pages") or []))
        blanks += int(r.get("blanks") or 0)
        if str(r.get("source") or "") == "unmeasured":
            unmeasured_n += 1
    return {
        "run_id": str(run_id or (rs[0].get("run_id") if rs else uuid.uuid4().hex)),
        "pages": pages,
        "blanks": blanks,
        "avg": round(avg_percent_from_milli(pages), 2),
        "equiv5": round(equiv5_from_milli(pages), 2),
        "source": "unmeasured" if (rs and unmeasured_n == len(rs)) else "gdi",
    }
