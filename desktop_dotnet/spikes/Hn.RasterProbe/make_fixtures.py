"""Generate the raster probe PDFs with PyMuPDF (truth side).

Fixture A  probe_31p_a4.pdf — 31 pages, every page A4 595x842 pt, page 3 carries a
           recognisable paragraph plus pure-corner geometry so that an ink bounding box
           maps back to exact point coordinates.
Fixture B  probe_orientation.pdf — one true-landscape page (842x595 MediaBox) and one
           A4 portrait page carrying /Rotate 90. Used only to expose rotation-convention
           differences between renderers.

Usage: python make_fixtures.py <out-dir>
"""

import os
import sys

import pymupdf

# A4 in PDF points.
A4_W, A4_H = 595, 842

# Page-3 markers, in PDF points. Chosen so that ink bbox == (36, 36, 559, 806) exactly
# (filled rectangles, no stroke width ambiguity).
MARK_TL = (36, 36, 72, 72)
MARK_BR = (523, 770, 559, 806)
RED_BOX = (72, 700, 152, 780)      # pure red, tests R/B channel order
BLUE_BOX = (472, 600, 552, 680)    # pure blue, tests R/B channel order (kept clear of MARK_BR)


def add_markers(page, tag):
    """Corner geometry common to every page."""
    page.draw_rect(pymupdf.Rect(36, 36, 559, 806), color=(0, 0, 0), width=0.5)
    page.insert_text((80, 70), tag, fontsize=11, color=(0, 0, 0))


def build_main(path):
    doc = pymupdf.open()
    for i in range(31):
        page = doc.new_page(width=A4_W, height=A4_H)
        page.draw_rect(pymupdf.Rect(36, 36, 559, 806), color=(0.6, 0.6, 0.6), width=0.5)
        page.insert_text((80, 72), f"probe page {i + 1} / 31", fontsize=11)
        page.insert_text((80, 100), f"{i + 1}", fontsize=64, color=(0.75, 0.75, 0.75))
        if i == 2:  # page 3
            add_page3(page)
    doc.save(path)
    doc.close()


def add_page3(page):
    """Page 3: the page under test."""
    # pure-black corner blocks -> exact ink bbox
    page.draw_rect(pymupdf.Rect(*MARK_TL), color=None, fill=(0, 0, 0))
    page.draw_rect(pymupdf.Rect(*MARK_BR), color=None, fill=(0, 0, 0))

    # colour order probes
    page.draw_rect(pymupdf.Rect(*RED_BOX), color=None, fill=(1, 0, 0))
    page.draw_rect(pymupdf.Rect(*BLUE_BOX), color=None, fill=(0, 0, 1))

    # crosshair through the page centre (297.5, 421)
    page.draw_line(pymupdf.Point(297.5, 200), pymupdf.Point(297.5, 640), color=(0, 0, 0), width=1)
    page.draw_line(pymupdf.Point(120, 421), pymupdf.Point(475, 421), color=(0, 0, 0), width=1)
    page.draw_circle(pymupdf.Point(297.5, 421), 40, color=(0, 0, 0), width=1)

    page.insert_text((110, 150), "HN RASTER PROBE / PAGE 3 / 300 DPI", fontsize=20)
    body = [
        "The quick brown fox jumps over the lazy dog.",
        "ABCDEFGHIJKLMNOPQRSTUVWXYZ / abcdefghijklmnopqrstuvwxyz",
        "0123456789 !@#$%^&*() []{} <> /\\|~",
        "aligning glyph edges makes sub-pixel offsets visible",
    ]
    y = 190
    for line in body:
        page.insert_text((110, y), line, fontsize=13)
        y += 24

    page.insert_text((110, 660), "R", fontsize=26, color=(1, 0, 0))
    page.insert_text((130, 660), "G", fontsize=26, color=(0, 1, 0))
    page.insert_text((150, 660), "B", fontsize=26, color=(0, 0, 1))


def build_rounding(path):
    """Pages whose width*300/72 has a fractional part well above 0.5, so that floor(),
    round() and ceil() give different answers. 595 pt is 2479.17 and 842 pt is 3508.33 —
    both below .5, which makes floor and round indistinguishable on the main fixture."""
    doc = pymupdf.open()
    for w in (597, 598, 599):
        p = doc.new_page(width=w, height=842)
        p.draw_rect(pymupdf.Rect(10, 10, 20, 20), color=None, fill=(0, 0, 0))
        p.insert_text((40, 60), f"width {w} pt", fontsize=18)
    doc.save(path)
    doc.close()


def build_orientation(path):
    doc = pymupdf.open()

    # page 1: true landscape MediaBox, no /Rotate
    p1 = doc.new_page(width=A4_H, height=A4_W)  # 842 x 595
    p1.draw_rect(pymupdf.Rect(36, 36, A4_H - 36, A4_W - 36), color=(0, 0, 0), width=0.5)
    p1.insert_text((80, 90), "LANDSCAPE MediaBox 842x595, /Rotate 0", fontsize=18)
    p1.draw_rect(pymupdf.Rect(60, 450, 96, 486), color=None, fill=(0, 0, 0))    # top-left ink
    p1.draw_rect(pymupdf.Rect(A4_H - 96, A4_W - 486, A4_H - 60, A4_W - 450),
                 color=None, fill=(0, 0, 0))                                    # bottom-right ink

    # page 2: A4 portrait geometry with /Rotate 90
    p2 = doc.new_page(width=A4_W, height=A4_H)
    p2.draw_rect(pymupdf.Rect(36, 36, A4_W - 36, A4_H - 36), color=(0, 0, 0), width=0.5)
    p2.insert_text((80, 90), "PORTRAIT MediaBox 595x842, /Rotate 90", fontsize=18)
    p2.draw_rect(pymupdf.Rect(60, 450, 96, 486), color=None, fill=(0, 0, 0))
    p2.set_rotation(90)

    doc.save(path)
    doc.close()


def main():
    out = sys.argv[1] if len(sys.argv) > 1 else "."
    os.makedirs(out, exist_ok=True)

    main_pdf = os.path.join(out, "probe_31p_a4.pdf")
    ori_pdf = os.path.join(out, "probe_orientation.pdf")
    rounding_pdf = os.path.join(out, "probe_rounding.pdf")
    build_main(main_pdf)
    build_orientation(ori_pdf)
    build_rounding(rounding_pdf)

    # Truth numbers for page 3, printed exactly as the findings document expects to see them.
    doc = pymupdf.open(main_pdf)
    page = doc[2]
    rect = page.rect
    print(f"main={os.path.basename(main_pdf)} pages={doc.page_count}")
    print(f"page3.rect = {rect.x0},{rect.y0},{rect.x1},{rect.y1}")
    print(f"page3.rect.width={rect.width} height={rect.height}")
    print(f"page3.rotation={page.rotation}")
    for dpi in (72, 300):
        print(f"expected@{dpi}dpi round: {round(rect.width * dpi / 72)} x {round(rect.height * dpi / 72)}")
        print(f"expected@{dpi}dpi ceil : {_ceil(rect.width * dpi / 72)} x {_ceil(rect.height * dpi / 72)}")

    doc2 = pymupdf.open(ori_pdf)
    for i, p in enumerate(doc2):
        r = p.rect
        print(f"orientation p{i + 1}: rect={r.width}x{r.height} rotation={p.rotation} "
              f"mediabox={p.mediabox}")
    doc.close()
    doc2.close()


def _ceil(x):
    import math
    return math.ceil(x - 1e-9)


if __name__ == "__main__":
    main()
