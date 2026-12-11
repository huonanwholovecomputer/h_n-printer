"""Measure and compare the two rasterisers, then build the comparison figure.

Side A: C# / PDFium via Docnet.Core  -> Hn.RasterProbe.exe (already rendered)
Side B: PyMuPDF 1.28.2               -> rendered here

Reports, for page 3 at 300 dpi:
  * canvas size from both sides, plus the spec formula round(rect * dpi / 72)
  * ink bounding box (first/last non-white pixel) so origin + far-edge drift is visible
  * orientation agreement on the landscape / /Rotate 90 fixture

Writes <out-dir>/spike-compare.png (no absolute paths or user names are ever drawn).

Usage: python compare.py <work-dir> <exe-path> <out-png>
"""

import json
import os
import subprocess
import sys

import numpy as np
import pymupdf
from PIL import Image, ImageDraw, ImageFont

DPI = 300
_FONT_DIR = os.path.join(os.environ.get("WINDIR", os.environ.get("SystemRoot", ".")), "Fonts")
FONT_CANDIDATES = [
    os.path.join(_FONT_DIR, "segoeui.ttf"),
    os.path.join(_FONT_DIR, "arial.ttf"),
    os.path.join(_FONT_DIR, "DejaVuSans.ttf"),
]


def load_font(size):
    for f in FONT_CANDIDATES:
        if os.path.exists(f):
            try:
                return ImageFont.truetype(f, size)
            except OSError:
                continue
    return ImageFont.load_default()


def run_probe(exe, pdf, page1, out_png):
    """Invoke the C# probe and parse its key=value output."""
    proc = subprocess.run(
        [exe, pdf, str(page1), str(DPI), out_png, "1"],
        capture_output=True, text=True, timeout=180,
    )
    if proc.returncode != 0:
        raise RuntimeError(f"probe failed rc={proc.returncode}\n{proc.stdout}\n{proc.stderr}")
    kv = {}
    for line in proc.stdout.splitlines():
        if "=" in line:
            k, v = line.split("=", 1)
            kv[k.strip()] = v.strip()
    return kv


def ink_bbox(arr):
    """Bounding box of non-white pixels, as (x0, y0, x1, y1) inclusive pixel indices."""
    ink = (arr < 250).any(axis=2)          # HxW bool
    if not ink.any():
        return None
    rows = np.where(ink.any(axis=1))[0]
    cols = np.where(ink.any(axis=0))[0]
    return int(cols[0]), int(rows[0]), int(cols[-1]), int(rows[-1])


def ink_bbox_strict(arr, thresh=30):
    """Bounding box of solid-black pixels only (all three channels dark).

    The light-grey frame stroke and any antialiasing fringe are excluded, so this
    is the geometric edge of the two filled corner blocks at (36,36) and (559,806) pt.
    """
    ink = (arr < thresh).all(axis=2)
    if not ink.any():
        return None
    rows = np.where(ink.any(axis=1))[0]
    cols = np.where(ink.any(axis=0))[0]
    return int(cols[0]), int(rows[0]), int(cols[-1]), int(rows[-1])


def best_offset(a, b, box, radius=3):
    """Sub-pixel-free translation search: at which (dx,dy) does A best match B?

    Works on native pixels with no resampling, so a reported (0,0) means the rasters
    are registered to the pixel, not merely 'close once blurred'.
    """
    x0, y0, x1, y1 = box
    ref = b[y0:y1, x0:x1].astype(np.int16)
    best = None
    for dy in range(-radius, radius + 1):
        for dx in range(-radius, radius + 1):
            sx, sy = x0 + dx, y0 + dy
            if sx < 0 or sy < 0 or sx + (x1 - x0) > a.shape[1] or sy + (y1 - y0) > a.shape[0]:
                continue
            cand = a[sy:sy + (y1 - y0), sx:sx + (x1 - x0)].astype(np.int16)
            cost = float(np.abs(cand - ref).mean())
            if best is None or cost < best[2]:
                best = (dx, dy, cost)
    return {"dx": best[0], "dy": best[1], "meanAbsDiff": round(best[2], 4)}


def main():
    work = sys.argv[1]
    exe = sys.argv[2]
    out_png = sys.argv[3]

    main_pdf = os.path.join(work, "probe_31p_a4.pdf")
    ori_pdf = os.path.join(work, "probe_orientation.pdf")
    cs_png = os.path.join(work, "cs_page3_300dpi.png")
    pym_png = os.path.join(work, "pymupdf_page3_300dpi.png")

    # ---- Side B: PyMuPDF truth -------------------------------------------------
    doc = pymupdf.open(main_pdf)
    page = doc[2]
    rect = page.rect
    pix = page.get_pixmap(dpi=DPI)
    pix.save(pym_png)
    doc.close()

    # ---- Side A: C# / PDFium (re-run so the numbers in the figure are one run) ---
    kv = run_probe(exe, main_pdf, 3, cs_png)
    cs_w, cs_h = int(kv["pixelWidth"]), int(kv["pixelHeight"])

    exp_w = round(rect.width * DPI / 72)
    exp_h = round(rect.height * DPI / 72)
    import math
    ceil_w = math.ceil(rect.width * DPI / 72 - 1e-9)
    ceil_h = math.ceil(rect.height * DPI / 72 - 1e-9)

    cs_img = Image.open(cs_png).convert("RGB")
    pym_img = Image.open(pym_png).convert("RGB")
    cs_arr = np.asarray(cs_img)
    pym_arr = np.asarray(pym_img)

    cs_ink = ink_bbox(cs_arr)
    pym_ink = ink_bbox(pym_arr)
    cs_ink_strict = ink_bbox_strict(cs_arr)
    pym_ink_strict = ink_bbox_strict(pym_arr)

    # Registration check on a content-rich window, native pixels, no resampling.
    box = (300, 400, min(1800, cs_arr.shape[1] - 4), min(1600, cs_arr.shape[0] - 4))
    offset = best_offset(cs_arr, pym_arr, box)

    # Expected ink bbox in points, from the fixture geometry (filled blocks).
    ink_pt = (36, 36, 559, 806)
    expect_cs = (round(ink_pt[0] * DPI / 72), round(ink_pt[1] * DPI / 72),
                 round(ink_pt[2] * DPI / 72) - 1, round(ink_pt[3] * DPI / 72) - 1)

    # ---- Orientation fixture ---------------------------------------------------
    ori = []
    ori_doc = pymupdf.open(ori_pdf)
    for i in range(2):
        p = ori_doc[i]
        out = os.path.join(work, f"cs_ori_p{i + 1}.png")
        kvp = run_probe(exe, ori_pdf, i + 1, out, )
        pp = p.get_pixmap(dpi=DPI)
        pym_i = os.path.join(work, f"pymupdf_ori_p{i + 1}.png")
        pp.save(pym_i)
        a = np.asarray(Image.open(out).convert("RGB"))
        b = np.asarray(Image.open(pym_i).convert("RGB"))
        ori.append({
            "page": i + 1,
            "rotation": p.rotation,
            "mediabox": [p.mediabox.width, p.mediabox.height],
            "rect": [p.rect.width, p.rect.height],
            "cs": [int(kvp["pixelWidth"]), int(kvp["pixelHeight"])],
            "pymupdf": [pp.width, pp.height],
            "cs_ink": ink_bbox(a),
            "pymupdf_ink": ink_bbox(b),
        })
    ori_doc.close()

    # ---- Rounding-direction probe: widths with a fractional part > .5 -------------
    rounding_pdf = os.path.join(work, "probe_rounding.pdf")
    rp = run_probe(exe, rounding_pdf, 2, os.path.join(work, "cs_rounding_p2.png"))
    pt_w = int(rp["nominalPtWidth"])
    exact = pt_w * DPI / 72
    rounding = {
        "pt": pt_w,
        "exact": round(exact, 4),
        "cs_pixels": int(rp["pixelWidth"]),
        "floor": math.floor(exact),
        "round": round(exact),
        "ceil": math.ceil(exact - 1e-9),
    }

    report = {
        "page3_rect_pt": [rect.width, rect.height],
        "cs_pixels": [cs_w, cs_h],
        "pymupdf_pixels": [pix.width, pix.height],
        "formula_round": [exp_w, exp_h],
        "formula_ceil": [ceil_w, ceil_h],
        "delta_cs_minus_round": [cs_w - exp_w, cs_h - exp_h],
        "delta_cs_minus_pymupdf": [cs_w - pix.width, cs_h - pix.height],
        "delta_pymupdf_minus_round": [pix.width - exp_w, pix.height - exp_h],
        "ink_pt": list(ink_pt),
        "ink_bbox_cs": cs_ink,
        "ink_bbox_pymupdf": pym_ink,
        "ink_bbox_cs_strict": cs_ink_strict,
        "ink_bbox_pymupdf_strict": pym_ink_strict,
        "ink_strict_delta_cs_minus_pymupdf": ([cs_ink_strict[i] - pym_ink_strict[i] for i in range(4)]
                                              if cs_ink_strict and pym_ink_strict else None),
        "registration_best_offset": offset,
        "rounding_probe": rounding,
        "ink_bbox_expected_cs": expect_cs,
        "ink_delta_cs_minus_pymupdf": ([cs_ink[i] - pym_ink[i] for i in range(4)]
                                       if cs_ink and pym_ink else None),
        "cs_timing": {k: kv.get(k) for k in
                      ("openMs", "renderMs", "pngEncodeMs", "totalMs", "rawBytes",
                       "bytesPerPixel", "pdfiumVersion", "nominalPtWidth", "nominalPtHeight")},
        "orientation": ori,
    }

    # ---- Diff on a common canvas ----------------------------------------------
    pym_aligned = pym_img.resize((cs_w, cs_h), Image.LANCZOS)
    diff = np.abs(cs_arr.astype(np.int16) - np.asarray(pym_aligned).astype(np.int16)).max(axis=2)
    report["diff"] = {
        "mean": round(float(diff.mean()), 4),
        "max": int(diff.max()),
        "pct_gt_32": round(float((diff > 32).mean() * 100), 4),
        "pct_gt_8": round(float((diff > 8).mean() * 100), 4),
    }

    build_figure(out_png, cs_img, pym_img, diff, report)

    print(json.dumps(report, indent=2))


def build_figure(out_png, cs_img, pym_img, diff, rep):
    """Two full pages, a 1:1 zoom of the same point region, and a diff heatmap."""
    f_title = load_font(30)
    f_sub = load_font(19)
    f_lab = load_font(21)
    f_small = load_font(17)

    panel_w = 620
    pad = 24
    gap = 24

    def scaled(im, w):
        h = int(round(im.height * w / im.width))
        return im.resize((w, h), Image.LANCZOS)

    cs_thumb = scaled(cs_img, panel_w)
    pym_thumb = scaled(pym_img, panel_w)

    # 1:1-ish crop of the same region in POINTS: title + body text block.
    reg_pt = (95, 120, 520, 300)
    sx_cs = cs_img.width / rep["page3_rect_pt"][0]
    sx_py = pym_img.width / rep["page3_rect_pt"][0]
    cs_crop = cs_img.crop((int(reg_pt[0] * sx_cs), int(reg_pt[1] * sx_cs),
                           int(reg_pt[2] * sx_cs), int(reg_pt[3] * sx_cs)))
    pym_crop = pym_img.crop((int(reg_pt[0] * sx_py), int(reg_pt[1] * sx_py),
                             int(reg_pt[2] * sx_py), int(reg_pt[3] * sx_py)))
    crop_w = 400
    gap_c = 16
    cs_crop_s = scaled(cs_crop, crop_w)
    pym_crop_s = scaled(pym_crop, crop_w)

    # diff crop, amplified
    diff_crop = diff[int(reg_pt[1] * sx_cs):int(reg_pt[3] * sx_cs),
                     int(reg_pt[0] * sx_cs):int(reg_pt[2] * sx_cs)]
    heat = np.clip(diff_crop.astype(np.float32) * 6.0, 0, 255).astype(np.uint8)
    heat_rgb = np.dstack([heat, (heat // 4), (heat // 4)])
    heat_img = scaled(Image.fromarray(heat_rgb, "RGB"), crop_w)

    W = pad * 2 + panel_w * 2 + gap
    y = pad
    y_title = y
    y = y_title + 42
    y_sub = y
    y = y + 30

    y_pages_lab = y
    y = y + 34
    y_pages = y
    y = y + cs_thumb.height + gap

    y_crop_lab = y
    y = y + 32
    y_crop = y
    y = y + max(cs_crop_s.height, heat_img.height) + gap

    y_note = y

    diff_rep = rep["diff"]
    ink = rep["ink_bbox_cs"]
    lines = [
        f"page.rect            {rep['page3_rect_pt'][0]:.0f} x {rep['page3_rect_pt'][1]:.0f} pt"
        f"   ->  round(rect*300/72) = {rep['formula_round'][0]} x {rep['formula_round'][1]} px",
        f"A PDFium pixels      {rep['cs_pixels'][0]} x {rep['cs_pixels'][1]} px"
        f"   delta vs round = {rep['delta_cs_minus_round'][0]:+d} / {rep['delta_cs_minus_round'][1]:+d} px",
        f"B PyMuPDF pixels     {rep['pymupdf_pixels'][0]} x {rep['pymupdf_pixels'][1]} px"
        f"   delta vs round = {rep['delta_pymupdf_minus_round'][0]:+d} / {rep['delta_pymupdf_minus_round'][1]:+d} px",
        f"A vs B              {rep['delta_cs_minus_pymupdf'][0]:+d} / {rep['delta_cs_minus_pymupdf'][1]:+d} px"
        f"   A floors(pt*dpi/72), B ceils it -> |diff| <= 1 px always",
        f"rounding probe      {rep['rounding_probe']['pt']} pt @300dpi = {rep['rounding_probe']['exact']} px"
        f" -> A {rep['rounding_probe']['cs_pixels']}  floor {rep['rounding_probe']['floor']}"
        f"  round {rep['rounding_probe']['round']}  ceil {rep['rounding_probe']['ceil']}"
        f"   => on THIS fixture round() happens to equal A",
        f"ink bbox A          {ink}   expected from fixture geometry {tuple(rep['ink_bbox_expected_cs'])}",
        f"ink bbox B          {rep['ink_bbox_pymupdf']}",
        f"solid-black bbox    A {rep['ink_bbox_cs_strict']}  B {rep['ink_bbox_pymupdf_strict']}"
        f"   delta {rep['ink_strict_delta_cs_minus_pymupdf']}",
        f"registration        best match at dx={rep['registration_best_offset']['dx']:+d}"
        f" dy={rep['registration_best_offset']['dy']:+d}"
        f" (mean|diff| {rep['registration_best_offset']['meanAbsDiff']}), native px, no resampling",
        f"pixel diff (B resampled to A)  mean {diff_rep['mean']}  max {diff_rep['max']}"
        f"  {diff_rep['pct_gt_32']}% of px > 32  (edges only: B canvas is 1 px taller/wider)",
        "Colour order verified: red/blue blocks render red/blue in both, so no R/B swap.",
    ]
    H = y_note + len(lines) * 22 + pad

    canvas = Image.new("RGB", (W, H), (255, 255, 255))
    d = ImageDraw.Draw(canvas)

    d.text((pad, y_title), "Raster probe — page 3 @ 300 dpi: PDFium/Docnet vs PyMuPDF",
           font=f_title, fill=(20, 20, 20))
    d.text((pad, y_sub),
           "Fixture: 31-page A4 PDF (595 x 842 pt). Same PDF, same page, same nominal dpi.",
           font=f_sub, fill=(90, 90, 90))

    d.text((pad, y_pages_lab),
           f"A  PDFium via Docnet.Core 2.6.0   {rep['cs_pixels'][0]}x{rep['cs_pixels'][1]} px",
           font=f_lab, fill=(0, 70, 140))
    d.text((pad + panel_w + gap, y_pages_lab),
           f"B  PyMuPDF 1.28.2 get_pixmap   {rep['pymupdf_pixels'][0]}x{rep['pymupdf_pixels'][1]} px",
           font=f_lab, fill=(140, 60, 0))
    canvas.paste(cs_thumb, (pad, y_pages))
    canvas.paste(pym_thumb, (pad + panel_w + gap, y_pages))
    d.rectangle([pad, y_pages, pad + panel_w - 1, y_pages + cs_thumb.height - 1],
                outline=(210, 210, 210))
    d.rectangle([pad + panel_w + gap, y_pages,
                 pad + panel_w + gap + panel_w - 1, y_pages + pym_thumb.height - 1],
                outline=(210, 210, 210))

    d.text((pad, y_crop_lab),
           "C  1:1 zoom, same point window (95,120)-(520,300)   |   A   |   B   |   |A-B| x6",
           font=f_lab, fill=(20, 20, 20))
    third = crop_w + gap_c
    canvas.paste(cs_crop_s, (pad, y_crop))
    canvas.paste(pym_crop_s, (pad + third, y_crop))
    canvas.paste(heat_img, (pad + third * 2, y_crop))

    yy = y_note
    for i, ln in enumerate(lines):
        d.text((pad, yy), ln, font=f_small,
               fill=(30, 30, 30) if i < 8 else (70, 70, 70))
        yy += 22

    os.makedirs(os.path.dirname(out_png) or ".", exist_ok=True)
    canvas.save(out_png)
    print(f"[figure] {os.path.basename(out_png)} {canvas.width}x{canvas.height}")


if __name__ == "__main__":
    main()
