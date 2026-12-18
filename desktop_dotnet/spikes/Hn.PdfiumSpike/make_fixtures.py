# -*- coding: utf-8 -*-
"""P1-00 渲染 Spike 的样本生成器（只用开发机 Python 生成 .pdf 夹具；产品运行不依赖它）。

用法：python make_fixtures.py <输出目录>
"""
import os
import sys

import pymupdf
from PIL import Image
from reportlab.lib.pagesizes import A4
from reportlab.pdfbase import pdfmetrics
from reportlab.pdfbase.ttfonts import TTFont
from reportlab.pdfgen import canvas


def make_mixed_sizes(out):
    doc = pymupdf.open()
    for w, h in ((595.276, 841.89), (841.89, 595.276), (400, 600)):
        page = doc.new_page(width=w, height=h)
        page.insert_text((40, 60), f"size {w:.1f} x {h:.1f}", fontsize=14)
    doc.save(os.path.join(out, "mixed_sizes.pdf"))
    doc.close()


def make_encrypted(out):
    doc = pymupdf.open()
    page = doc.new_page(width=595, height=842)
    page.insert_text((50, 80), "encrypted sample", fontsize=16)
    doc.save(
        os.path.join(out, "encrypted.pdf"),
        encryption=pymupdf.PDF_ENCRYPT_AES_256,
        user_pw="spike-user-pw",
        owner_pw="spike-owner-pw",
    )
    doc.close()


def make_corrupt(out):
    with open(os.path.join(out, "corrupt.pdf"), "wb") as f:
        f.write(b"%PDF-1.7\nnot a real pdf body " * 8 + b"\x00\xff" * 32)
    with open(os.path.join(out, "not_pdf.txt"), "wb") as f:
        f.write(b"plain text, not a pdf\n")


def make_text_pages(out):
    doc = pymupdf.open()
    for i in range(100):
        page = doc.new_page(width=595.276, height=841.89)
        page.insert_text((50, 80), f"Page {i + 1} - pure black text sample", fontsize=12, color=(0, 0, 0))
        for row in range(12):
            page.insert_text(
                (50, 110 + row * 18),
                "The quick brown fox jumps over the lazy dog 0123456789 " * 2,
                fontsize=9,
                color=(0, 0, 0),
            )
    doc.save(os.path.join(out, "hundred_pages.pdf"))
    doc.close()


def make_gray_table(out):
    doc = pymupdf.open()
    page = doc.new_page(width=595.276, height=841.89)
    page.draw_rect(pymupdf.Rect(40, 40, 555, 180), color=None, fill=(0.85, 0.85, 0.85))
    page.insert_text((60, 90), "gray background table header", fontsize=18, color=(0, 0, 0))
    for i in range(6):
        page.draw_rect(pymupdf.Rect(40, 180 + i * 40, 555, 220 + i * 40), color=(0.6, 0.6, 0.6), fill=None, width=0.7)
        page.insert_text((60, 205 + i * 40), f"row {i} light gray border", fontsize=10, color=(0.3, 0.3, 0.3))
    doc.save(os.path.join(out, "gray_table.pdf"))
    doc.close()


def make_color_and_image(out):
    doc = pymupdf.open()
    page = doc.new_page(width=595.276, height=841.89)
    page.insert_text((50, 80), "red colored text", fontsize=22, color=(1, 0, 0))
    doc.save(os.path.join(out, "color_text.pdf"))
    doc.close()

    img = Image.new("L", (600, 400))
    px = img.load()
    for y in range(400):
        for x in range(600):
            px[x, y] = (x * 255) // 600
    img_path = os.path.join(out, "gradient.png")
    img.save(img_path)
    doc = pymupdf.open()
    page = doc.new_page(width=595.276, height=841.89)
    page.insert_image(pymupdf.Rect(40, 40, 560, 400), filename=img_path)
    doc.save(os.path.join(out, "image_page.pdf"))
    doc.close()


def make_cad_lines(out):
    doc = pymupdf.open()
    page = doc.new_page(width=1190.55, height=841.89)  # A3 横向图纸
    shape = page.new_shape()
    # 430 条 0 宽细线：横/竖/斜网格 + 圆，模拟 CAD 图纸
    for i in range(140):
        x = 40 + i * 8
        shape.draw_line(pymupdf.Point(x, 40), pymupdf.Point(x, 800))
        shape.draw_line(pymupdf.Point(40, 40 + i * 5.4), pymupdf.Point(1150, 40 + i * 5.4))
    for i in range(150):
        a = 40 + (i * 7) % 1100
        shape.draw_line(pymupdf.Point(a, 40), pymupdf.Point(1150 - (i * 3) % 1000, 800))
    for i in range(12):
        shape.draw_circle(pymupdf.Point(150 + i * 80, 420), 25 + i * 3)
    shape.finish(color=(0, 0, 0), width=0)  # 0 宽 stroke（hairline）
    shape.commit()
    page.insert_text((60, 60), "CAD 0-width hairline sample (430+ zero-width strokes)", fontsize=12, color=(0, 0, 0))
    # PyMuPDF 的 width=0 会省略 w 运算符（默认 1.0）；直接往内容流里写真正的 `0 w`
    for xref in page.get_contents():
        stream = doc.xref_stream(xref)
        if b"\nS\n" in stream:
            doc.update_stream(xref, stream.replace(b"\nS\n", b"\n0 w\nS\n", 1))
    doc.save(os.path.join(out, "cad_zero_width_lines.pdf"))
    doc.close()


def make_font_samples(out):
    simhei = r"C:\Windows\Fonts\simhei.ttf"
    if os.path.exists(simhei):
        pdfmetrics.registerFont(TTFont("SimHeiSpike", simhei))
        c = canvas.Canvas(os.path.join(out, "fonts_embedded_cjk.pdf"), pagesize=A4)
        c.setFont("SimHeiSpike", 20)
        c.drawString(72, 760, "中文字体嵌入测试：打印系统")
        c.showPage()
        c.save()

    # 非嵌入 CID 字体（类似 iText STSong-Light / UniGB-UCS2-H）
    try:
        from reportlab.pdfbase.cidfonts import UnicodeCIDFont

        pdfmetrics.registerFont(UnicodeCIDFont("STSong-Light"))
        c = canvas.Canvas(os.path.join(out, "fonts_nonembedded_cjk.pdf"), pagesize=A4)
        c.setFont("STSong-Light", 20)
        c.drawString(72, 760, "非嵌入宋体测试")
        c.showPage()
        c.save()
    except Exception as exc:  # noqa: BLE001
        print("WARN nonembedded cjk font sample skipped:", exc)

    c = canvas.Canvas(os.path.join(out, "fonts_base14.pdf"), pagesize=A4)
    c.setFont("Helvetica", 18)
    c.drawString(72, 760, "Base14 Helvetica text")
    c.showPage()
    c.save()


def main():
    out = os.path.abspath(sys.argv[1] if len(sys.argv) > 1 else "spike-fixtures")
    os.makedirs(out, exist_ok=True)
    make_mixed_sizes(out)
    make_encrypted(out)
    make_corrupt(out)
    make_text_pages(out)
    make_gray_table(out)
    make_color_and_image(out)
    make_cad_lines(out)
    make_font_samples(out)
    for name in sorted(os.listdir(out)):
        p = os.path.join(out, name)
        if os.path.isfile(p):
            print(f"{name}\t{os.path.getsize(p)}")


if __name__ == "__main__":
    main()
