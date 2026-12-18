# -*- coding: utf-8 -*-
"""P1-00 影子对照的 Python oracle（只读开发机脚本，不进入产品路径）：

用 PyMuPDF + Pillow 复算 `_page_needs_dither` 与 600dpi 灰度指标，
与 Hn.PdfiumSpike（直接 P/Invoke PDFium）的输出比对。

用法：python compare_oracle.py <fixturesDir>
"""
import os
import sys

import fitz
from PIL import Image

MONO_THRESHOLD = 136
MONO_MIN_LINE_WIDTH = 1.6


def _is_blackish(color):
    if color is None:
        return True
    vals = list(color)[:3]
    return bool(vals) and all(float(v) <= 0.02 for v in vals)


def page_needs_dither(page):
    try:
        if page.get_images(full=False):
            return True
    except Exception:
        pass
    try:
        for block in page.get_text("dict").get("blocks", []):
            for line in block.get("lines", []):
                for span in line.get("spans", []):
                    if int(span.get("color", 0) or 0) != 0:
                        return True
    except Exception:
        pass
    try:
        for d in page.get_drawings():
            if d.get("fill") is not None and not _is_blackish(d.get("fill")):
                return True
            if d.get("color") is not None and not _is_blackish(d.get("color")):
                return True
    except Exception:
        pass
    return False


def metrics(pdf, pno, min_line_width=0.0):
    doc = fitz.open(pdf)
    page = doc[pno]
    old = None
    if min_line_width:
        old = float((fitz.TOOLS.show_aa_level() or {}).get("graphics_min_line_width") or 0.0)
        fitz.TOOLS.set_graphics_min_line_width(float(min_line_width))
    try:
        pix = page.get_pixmap(dpi=600, colorspace=fitz.csGRAY, alpha=False)
        img = Image.frombytes("L", (pix.width, pix.height), pix.samples)
    finally:
        if min_line_width:
            fitz.TOOLS.set_graphics_min_line_width(old)
    hist = img.histogram()
    total = sum(hist)
    ink = sum((255 - v) * c for v, c in enumerate(hist))
    coverage = int(round(ink * 1000 / (255.0 * total)))
    hard = sum(hist[:MONO_THRESHOLD])
    dom = None
    try:
        dom = int(page.get_text("dict").get("blocks", [{}])[0].get("lines", [{}])[0].get("spans", [{}])[0].get("color", -1)) if page.get_text("dict").get("blocks") else None
    except Exception:
        pass
    return dict(width=pix.width, height=pix.height, coverage=coverage,
                hard_pct=100.0 * hard / total, needs=page_needs_dither(page), dom=dom,
                drawings=len(page.get_drawings()))


def main():
    root = os.path.abspath(sys.argv[1])
    samples = [
        ("hundred_pages.pdf", 0, 0.0),
        ("gray_table.pdf", 0, 0.0),
        ("color_text.pdf", 0, 0.0),
        ("image_page.pdf", 0, 0.0),
        ("cad_zero_width_lines.pdf", 0, 0.0),
        ("cad_zero_width_lines.pdf", 0, MONO_MIN_LINE_WIDTH),
    ]
    for name, pno, mlw in samples:
        m = metrics(os.path.join(root, name), pno, mlw)
        tag = f"{name} mlw={mlw}"
        print(
            f"ORACLE {tag} {m['width']}x{m['height']} coverageMilli={m['coverage']} "
            f"hardBlackPct={m['hard_pct']:.3f} needsDither={m['needs']} drawings={m['drawings']}"
        )


if __name__ == "__main__":
    main()
