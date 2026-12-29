# -*- coding: utf-8 -*-
"""nup_layout.py — 通用「每版打印 N 页」（N-up：1/2/4/6/8/16 页）矢量拼版模块。

对 PDF / Word 系 / 纯文本通用（演示文稿走自带多拼，表格走 Excel 缩放，图片单页不适用）。
基于 PyMuPDF `show_pdf_page` 做**无损矢量拼版**，不在内存里持有光栅位图（严守逐页 O(1) 内存约束）。

网格约定（对齐 Word「每版打印 N 页」）：
  - 1 页：原样，不拼版
  - 2 页：竖版源页 → 横向纸 2×1（左右并排）；横版源页 → 纵向纸 1×2（上下叠放）
  - 4 页：2×2（保持源页方向）
  - 6 页：竖版源页 → 横向纸 3×2；横版源页 → 纵向纸 2×3
  - 8 页：竖版源页 → 横向纸 4×2；横版源页 → 纵向纸 2×4
  - 16 页：4×4（保持源页方向）
"""
from __future__ import annotations

import hashlib
import logging
import os
import tempfile

logger = logging.getLogger(__name__)

NUP_CHOICES = (1, 2, 4, 6, 8, 16)
NUP_LABELS = (
    "每版打印 1 页",
    "每版打印 2 页",
    "每版打印 4 页",
    "每版打印 6 页",
    "每版打印 8 页",
    "每版打印 16 页",
)
# 适用通用 N-up 的文件后缀（PDF / Word 系 / 文本类）
NUP_EXTS = (".pdf", ".doc", ".docx", ".wps", ".rtf", ".txt", ".csv", ".md")


def normalize_pages_per_sheet(value) -> int:
    """将每版页数归一到 {1, 2, 4, 6, 8, 16}；非法值一律回落 1。"""
    try:
        n = int(value)
    except (TypeError, ValueError):
        return 1
    return n if n in NUP_CHOICES else 1


def nup_applies(file_path_or_ext: str) -> bool:
    """该文件格式是否适用通用「每版打印 N 页」。"""
    s = str(file_path_or_ext or "").strip().lower()
    if not s:
        return False
    ext = s if (s.startswith(".") and s.count(".") == 1) else os.path.splitext(s)[1].lower()
    return ext in NUP_EXTS


def nup_page_count(source_pages: int, pages_per_sheet: int = 1) -> int:
    """源有效页数 → N-up 拼版后的物理版面数（= ceil(source_pages / N)）。"""
    m = max(0, int(source_pages or 0))
    if m <= 0:
        return 0
    n = normalize_pages_per_sheet(pages_per_sheet)
    if n <= 1:
        return m
    return (m + n - 1) // n


def nup_grid(pages_per_sheet: int, source_landscape: bool = False) -> tuple[int, int, bool]:
    """返回 (cols, rows, target_landscape)。"""
    n = normalize_pages_per_sheet(pages_per_sheet)
    if n == 2:
        return (1, 2, False) if source_landscape else (2, 1, True)
    if n == 4:
        return (2, 2, bool(source_landscape))
    if n == 6:
        return (2, 3, False) if source_landscape else (3, 2, True)
    if n == 8:
        return (2, 4, False) if source_landscape else (4, 2, True)
    if n == 16:
        return (4, 4, bool(source_landscape))
    return (1, 1, bool(source_landscape))


def nup_cache_key(source_id: str, pages_per_sheet: int, page_range: str = "") -> str:
    """生成 N-up 拼版 PDF 缓存键（含页码范围哈希，避免不同页码范围串缓存）。"""
    n = normalize_pages_per_sheet(pages_per_sheet)
    base = str(source_id or "").strip()
    if not base or n <= 1:
        return base
    rng = str(page_range or "").strip()
    if rng:
        rhash = hashlib.md5(rng.encode("utf-8")).hexdigest()[:8]
        return f"{base}_nup{n}_r{rhash}"
    return f"{base}_nup{n}"


def build_nup_pdf(
    src_pdf: str,
    out_pdf: str,
    pages_per_sheet: int,
    *,
    page_indices: list[int] | None = None,
    margin_pt: float = 12.0,
    gap_pt: float = 6.0,
) -> str:
    """将源 PDF 按 N-up 矢量拼版生成新 PDF（原子写盘），返回输出路径。

    Args:
        src_pdf: 源 PDF 路径（只读，绝不修改）。
        out_pdf: 目标 PDF 路径。
        pages_per_sheet: 2 / 4 / 6 / 8 / 16（为 1 时直接返回 src_pdf，不生成副本）。
        page_indices: 0-based 源页索引列表（None 表示全部页）。
        margin_pt: 纸张四周安全边距（pt）。
        gap_pt: 子页之间的间距（pt）。
    """
    n = normalize_pages_per_sheet(pages_per_sheet)
    if n <= 1:
        return src_pdf

    import fitz  # PyMuPDF

    if not os.path.isfile(src_pdf):
        raise FileNotFoundError(f"源 PDF 不存在: {src_pdf}")

    src_doc = fitz.open(src_pdf)
    dst_doc = fitz.open()
    tmp_path = ""
    try:
        total = len(src_doc)
        if total <= 0:
            raise ValueError(f"源 PDF 无页面: {src_pdf}")
        if page_indices is None:
            indices = list(range(total))
        else:
            indices = [int(i) for i in page_indices if 0 <= int(i) < total]
        if not indices:
            raise ValueError("N-up 拼版没有可用页面")

        first_rect = src_doc[indices[0]].rect
        src_w, src_h = float(first_rect.width or 595.0), float(first_rect.height or 842.0)
        src_landscape = src_w > src_h
        cols, rows, target_landscape = nup_grid(n, src_landscape)

        short_side, long_side = min(src_w, src_h), max(src_w, src_h)
        sheet_w, sheet_h = (long_side, short_side) if target_landscape else (short_side, long_side)

        inner_w = max(10.0, sheet_w - 2.0 * margin_pt - gap_pt * (cols - 1))
        inner_h = max(10.0, sheet_h - 2.0 * margin_pt - gap_pt * (rows - 1))
        cell_w = inner_w / cols
        cell_h = inner_h / rows

        for start in range(0, len(indices), n):
            group = indices[start:start + n]
            dst_page = dst_doc.new_page(width=sheet_w, height=sheet_h)
            for slot, src_idx in enumerate(group):
                r = slot // cols
                c = slot % cols
                x0 = margin_pt + c * (cell_w + gap_pt)
                y0 = margin_pt + r * (cell_h + gap_pt)
                rect = fitz.Rect(x0, y0, x0 + cell_w, y0 + cell_h)
                dst_page.show_pdf_page(rect, src_doc, src_idx, keep_proportion=True)

        out_abs = os.path.abspath(out_pdf)
        os.makedirs(os.path.dirname(out_abs) or ".", exist_ok=True)
        fd, tmp_path = tempfile.mkstemp(dir=os.path.dirname(out_abs) or ".", suffix=".tmp.pdf")
        os.close(fd)
        dst_doc.save(tmp_path, deflate=True)
        dst_doc.close()
        dst_doc = None
        os.replace(tmp_path, out_abs)
        tmp_path = ""
        return out_abs
    finally:
        try:
            src_doc.close()
        except Exception:
            pass
        if dst_doc is not None:
            try:
                dst_doc.close()
            except Exception:
                pass
        if tmp_path and os.path.isfile(tmp_path):
            try:
                os.remove(tmp_path)
            except OSError:
                pass
