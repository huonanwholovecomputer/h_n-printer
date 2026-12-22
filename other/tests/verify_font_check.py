# -*- coding: utf-8 -*-
"""钉住「字体缺失检测」（2026-10-31 用户需求）：查源文件用到的字体、本机缺哪些、
表格标黄、打印前确认、装完字体后缓存必须作废重转。

现场来由（2026-10-31 HN20261031-0005）：用户拖进来的 `.docx` 用了 `方正书宋_GBK` /
`方正黑体_GBK`，这台机器没装 ⇒ Word **静默替换**成宋体，打出来字宽和换行全变了，
而控制台、界面、价格全都没提过一个字。用户要求：① 自动检出并标黄 ⚠️；
② 打印开始前弹一次确认；③ 他中途把字体装上以后，程序要自己重新转 PDF。

本脚本钉住的判据（每一条都能红）：
  ① 归一：子集前缀 `ABCDEF+`、大小写、空格/竖排 `@`、中英别名（宋体 ⟷ SimSun）要认同一件事；
  ② 误报过滤：主题引用 `+mn-lt`、PDF 匿名资源名 `F1`/`C2_0`/`TT0`、语言标签 `zh-CN`、
     空/占位名 —— 都不许当成"缺字体"（否则每个文件都报警，等于没报）；
  ③ 家族+字重回退：`等线 Light` 在 `等线` 已装时不算缺（中文 Word 文档几乎人人中招）；
  ④ `.docx` 真解析：fontTable 的 `w:font w:name` 与正文字体都要抓出来；
  ⑤ `.pdf` 真解析：14 标准字体（Helvetica 等）、内嵌字体、Type3 都不算缺；
  ⑥ `check_epoch` 记账：首次不判"变过"（否则升级后首启把所有缓存清一遍），
     之后新增/移除字体要报出来；
  ⑦ `purge_pdf_cache` 只删 `*.pdf`/`*.pdf.tmp`，**索引 json 必须留着**；
  ⑧ `PrintJob` 往返：`missing_fonts`/`font_checked`/`font_fp` 存得下、读得回；
  ⑨ 打印前闸门：缺字体时弹确认，点「否」必须**返回 False**（调用方据此不冻结、不取号、不上报）；
  ⑨b 未嵌入字形但本机**装着** ⇒ 闸门与表格行同一口径（不标黄、不弹、不拦），只记一行日志
      （2026-11-22 现场：行上没标黄，点开始打印反而弹「字体缺失」）；
  ⑩ 自动打印线（云端自动开始/无障碍预约/空闲补打/攒批放行）传 `interactive=False` 时
     **绝不弹模态**，只记日志 —— 那台机器要能无人值守，弹窗会把整条队列堵到第二天。

全程不出纸：本脚本不 import 打印流程的任何会真打的东西，也不碰真实打印机。
"""
from __future__ import annotations

import io
import os
import sys
import tempfile
import types
import zipfile

sys.stdout = io.TextIOWrapper(sys.stdout.buffer, encoding="utf-8", errors="replace",
                              line_buffering=True)

REPO = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
LOCAL_TOOL = os.path.join(REPO, "local_print_tool")
sys.path.insert(0, LOCAL_TOOL)

# %APPDATA% 先指向临时沙箱：字体指纹状态文件、PDF 缓存都别写到真实用户目录里
_SANDBOX = tempfile.mkdtemp(prefix="hn_font_check_")
os.environ["APPDATA"] = _SANDBOX
os.environ.setdefault("QT_QPA_PLATFORM", "offscreen")

import font_check  # noqa: E402
import printer_config  # noqa: E402

FAILED: list[str] = []
PASSED = 0


def check(name: str, cond: bool, detail: str = "") -> None:
    global PASSED
    if cond:
        PASSED += 1
        print(f"  ✅ {name}")
    else:
        FAILED.append(f"{name}{(' — ' + detail) if detail else ''}")
        print(f"  ❌ {name}{(' — ' + detail) if detail else ''}")


_W_NS = 'xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main"'


def _make_docx(path: str, fonts: list[str], body_fonts: list[str],
               body_extra: str = "", styles_xml: str = "", theme_xml: str = "") -> None:
    """造一个最小的 .docx（fontTable / document.xml 的 rFonts，可选 styles.xml 与 theme1.xml）。"""
    ft = "".join(f'<w:font w:name="{f}"/>' for f in fonts)
    rpr = "".join(f'<w:rFonts w:ascii="{f}" w:eastAsia="{f}"/>' for f in body_fonts)
    parts = {
        "word/fontTable.xml":
            '<?xml version="1.0" encoding="UTF-8" standalone="yes"?>'
            f'<w:fonts {_W_NS}>{ft}</w:fonts>',
        "word/document.xml":
            '<?xml version="1.0" encoding="UTF-8" standalone="yes"?>'
            f'<w:document {_W_NS}><w:body>'
            f'<w:p><w:pPr><w:rPr>{rpr}</w:rPr></w:pPr><w:r><w:t>x</w:t></w:r></w:p>'
            '<w:p><w:pPr><w:rPr><w:lang w:eastAsia="zh-CN"/></w:rPr></w:pPr></w:p>'
            f'{body_extra}'
            '</w:body></w:document>',
    }
    if styles_xml:
        parts["word/styles.xml"] = (
            '<?xml version="1.0" encoding="UTF-8" standalone="yes"?>'
            f'<w:styles {_W_NS}>{styles_xml}</w:styles>')
    if theme_xml:
        parts["word/theme/theme1.xml"] = theme_xml
    with zipfile.ZipFile(path, "w", zipfile.ZIP_DEFLATED) as z:
        for name, data in parts.items():
            z.writestr(name, data)


# Word 从默认模板起稿时的主题字体：majorFont=Aptos Display / minorFont=Aptos
_THEME_XML = (
    '<?xml version="1.0" encoding="UTF-8" standalone="yes"?>'
    '<a:theme xmlns:a="http://schemas.openxmlformats.org/drawingml/2006/main"><a:themeElements>'
    '<a:fontScheme name="Office">'
    '<a:majorFont><a:latin typeface="Aptos Display"/><a:ea typeface=""/></a:majorFont>'
    '<a:minorFont><a:latin typeface="Aptos"/><a:ea typeface=""/></a:minorFont>'
    '</a:fontScheme></a:themeElements></a:theme>'
)


def _make_pdf(path: str, text: str = "hello") -> None:
    import fitz
    doc = fitz.open()
    page = doc.new_page()
    page.insert_text((72, 72), text, fontname="helv", fontsize=12)
    doc.save(path)
    doc.close()


def _make_nonembedded_pdf(path: str, basefont: str = "STSong-Light",
                          pages: int = 1) -> None:
    """造一份**没有嵌入字形**的 Type0/CID 字体 PDF —— 就是 2026-10-31 那张成绩单的样子。

    iText 5.5 那类生成器只写 `BaseFont=STSong-Light` + `Encoding=UniGB-UCS2-H`，不给 FontFile
    字体程序 ⇒ 文件里只有字体名、没有轮廓，谁渲染谁替（查看器有自己的东方字体包，我们走
    MuPDF 光栅化就被换成内置无衬线兜底字形 —— 现场"屏幕宋体、纸上雅黑"的根因）。

    `pages>1` 时每页各带一份字体资源（xref 不同、名字相同）—— 2026-11-22 现场就是这样：
    SimSun 在第 0、4 页各有一份非嵌入资源，旧代码把同名报了两遍。
    """
    import fitz
    doc = fitz.open()
    for _ in range(max(1, int(pages))):
        page = doc.new_page()
        fd = doc.get_new_xref()
        doc.update_object(fd, f"<</Type/FontDescriptor/FontName/{basefont}/Flags 4"
                              "/FontBBox[0 -200 1000 900]/ItalicAngle 0"
                              "/Ascent 880/Descent -120/CapHeight 700/StemV 80>>")
        cid = doc.get_new_xref()
        doc.update_object(cid, f"<</Type/Font/Subtype/CIDFontType0/BaseFont/{basefont}"
                               "/CIDSystemInfo<</Registry(Adobe)/Ordering(GB1)/Supplement(4)>>"
                               f"/FontDescriptor {fd} 0 R/DW 1000>>")
        fnt = doc.get_new_xref()
        doc.update_object(fnt, f"<</Type/Font/Subtype/Type0/BaseFont/{basefont}"
                               f"/Encoding/UniGB-UCS2-H/DescendantFonts[{cid} 0 R]>>")
        # 整块写 Resources（`Resources/Font/...` 走不通：新页的 Resources 是间接对象）
        doc.xref_set_key(page.xref, "Resources", f"<</Font<</F1 {fnt} 0 R>>>>")
    doc.save(path, garbage=1, deflate=True)
    doc.close()


print("① 归一：子集前缀 / 大小写 / 空格 / 竖排 @ / 中英别名")
_inst = font_check._norm("宋体")
check("宋体 与 SimSun 归一成同一件事",
      _inst == font_check._norm("SimSun") or font_check.is_installed("SimSun"))
check("子集前缀 ABCDEF+ 被剥掉",
      font_check._norm("ABCDEF+SimSun") == font_check._norm("SimSun"),
      font_check._norm("ABCDEF+SimSun"))
check("空格与竖排 @ 被清掉",
      font_check._norm("@Microsoft  YaHei") == font_check._norm("Microsoft YaHei"))
# 2026-11-18：文件没嵌字形时分两种下场 —— 中文族名用系统字形，西文一律内置等价字形
# （system_fonts 只给 MuPDF 装了 CJK 回调）。这条判据供 gui 的文案分派使用。
check("uses_system_glyphs：西文族名（含 PS 名）不做系统字形替换",
      font_check.uses_system_glyphs("TimesNewRomanPS-BoldMT") is False
      and font_check.uses_system_glyphs("Arial-BoldMT") is False
      and font_check.uses_system_glyphs("ArialMT") is False)
check("uses_system_glyphs：中文/日韩族名（含 PS 变体）走系统字形",
      font_check.uses_system_glyphs("SimSun") is True
      and font_check.uses_system_glyphs("STSong-Light-UniGB-UCS2-H") is True
      and font_check.uses_system_glyphs("Microsoft YaHei") is True)
check("uses_system_glyphs：扩展区专用族退回内置兜底",
      font_check.uses_system_glyphs("SimSun-ExtB") is False)
check("uses_system_glyphs：空名/垃圾名不判成系统字形",
      font_check.uses_system_glyphs("") is False
      and font_check.uses_system_glyphs("F1") is False)

print("② 误报过滤：主题引用 / 匿名资源名 / 语言标签 / 占位符")
for junk in ("+mn-lt", "+mj-ea", "F1", "C2_0", "TT0", "zh-CN", "en-US", "", "-"):
    check(f"「{junk or '(空)'}」不算真字体名", not font_check._is_real_font(junk))
check("真字体名照常通过", font_check._is_real_font("方正书宋_GBK"))
check("语言标签 zh-CN 不进 missing", font_check.missing_fonts(["zh-CN"]) == [])

print("③ 家族 + 字重回退")
if font_check.is_installed("等线") or font_check.is_installed("DengXian"):
    check("等线 Light 在等线已装时不算缺", font_check.missing_fonts(["等线 Light"]) == [])
else:
    print("  ⏭ 本机没装「等线」，跳过该回退判据")
check("家族名 + 字重但整族没装 → 仍算缺",
      font_check.missing_fonts(["假字体族XY Light"]) == ["假字体族XY Light"])

print("④ .docx 真解析")
tmp = tempfile.mkdtemp(prefix="fc_")
docx = os.path.join(tmp, "t.docx")
_make_docx(docx, ["宋体", "测试缺字体XY", "Helvetica"], ["宋体", "测试缺字体XY"])
used, ok = font_check.fonts_in_docx(docx)
check("能解析 .docx", ok is True and bool(used), str(used))
check("正文写的字体被抓到", "测试缺字体XY" in used, str(used))
check("正文字体被抓到", "宋体" in used, str(used))
check("w:lang 的 zh-CN 没被当成字体", "zh-CN" not in used, str(used))
check("只在 fontTable 里登记的字体不算用到（模板残留）", "Helvetica" not in used, str(used))
_rep = font_check.check_file(docx)
check("check_file 报出缺的那个字体", _rep["missing"] == ["测试缺字体XY"], str(_rep["missing"]))
check("check_file 给出指纹", bool(_rep.get("fingerprint")))

print("④b 现场复现：正文只有宋体/楷体，不许报主题字体 Aptos（2026-11-01）")
_real = os.path.join(tmp, "theme.docx")
_make_docx(_real, ["Aptos", "Aptos Display", "宋体", "楷体"], ["宋体", "楷体"],
           theme_xml=_THEME_XML)
_u, _ok = font_check.fonts_in_docx(_real)
check("Aptos / Aptos Display 不算正文用到", _ok and "Aptos" not in _u and "Aptos Display" not in _u, str(_u))
check("正文显式写的宋体/楷体照常报", "宋体" in _u and "楷体" in _u, str(_u))
check("这份文件的 missing 是空（不再误报）", font_check.check_file(_real)["missing"] == [],
      str(font_check.check_file(_real)["missing"]))

print("④c 样式里写的字体：只有被正文点名用到的才算")
_STYLES = (
    '<w:docDefaults><w:rPrDefault><w:rPr>'
    '<w:rFonts w:asciiTheme="minorHAnsi" w:eastAsiaTheme="minorEastAsia"/>'
    '</w:rPr></w:rPrDefault></w:docDefaults>'
    '<w:style w:type="paragraph" w:styleId="BodyCN"><w:name w:val="正文"/>'
    '<w:rPr><w:rFonts w:ascii="仿宋" w:eastAsia="仿宋"/></w:rPr></w:style>'
    '<w:style w:type="paragraph" w:styleId="ChildCN"><w:name w:val="正文缩进"/>'
    '<w:basedOn w:val="BodyCN"/><w:rPr><w:b/></w:rPr></w:style>'
    '<w:style w:type="paragraph" w:styleId="NeverUsed"><w:name w:val="标题 1"/>'
    '<w:rPr><w:rFonts w:ascii="本模板没用到的字体ZZ" w:eastAsia="本模板没用到的字体ZZ"/></w:rPr>'
    '</w:style>'
)
_sty = os.path.join(tmp, "styles.docx")
_make_docx(_sty, ["仿宋", "本模板没用到的字体ZZ", "Aptos"], [],
           body_extra='<w:p><w:pPr><w:pStyle w:val="ChildCN"/></w:pPr><w:r><w:t>y</w:t></w:r></w:p>',
           styles_xml=_STYLES, theme_xml=_THEME_XML)
_u2, _ok2 = font_check.fonts_in_docx(_sty)
check("样式（沿 basedOn 链）里写的字体被抓到", _ok2 and "仿宋" in _u2, str(_u2))
check("没被正文点名的样式字体不算", "本模板没用到的字体ZZ" not in _u2, str(_u2))
check("docDefaults 只写主题引用时不报主题字体", "Aptos" not in _u2, str(_u2))

print("④d 2026-11-04 现场：整篇靠主题字体排（Office 365 新模板，fontTable 里还有一堆没用过的）")
# 真实文件的样子：正文/样式没有一个显式字体名，全是 w:asciiTheme="minorHAnsi"；
# fontTable 里却登记着 Aptos / Aptos Display / Arial / Times New Roman（模板残留）。
_DD_THEME = (
    '<w:docDefaults><w:rPrDefault><w:rPr>'
    '<w:rFonts w:asciiTheme="minorHAnsi" w:hAnsiTheme="minorHAnsi" w:eastAsiaTheme="minorEastAsia"/>'
    '</w:rPr></w:rPrDefault></w:docDefaults>'
)
_theme_only = os.path.join(tmp, "theme_only.docx")
_make_docx(_theme_only, ["Aptos", "Aptos Display", "Arial", "Times New Roman"], [],
           styles_xml=_DD_THEME, theme_xml=_THEME_XML,
           body_extra='<w:p><w:pPr><w:rPr><w:rFonts w:hint="eastAsia"/></w:rPr></w:pPr>'
                      '<w:r><w:t>正文</w:t></w:r></w:p>')
_u3, _ok3 = font_check.fonts_in_docx(_theme_only)
check("主题引用解析成真名（minorHAnsi → Aptos）", _ok3 and _u3 == ["Aptos"], str(_u3))
check("没用过的 Aptos Display / Arial / Times New Roman 不算正文用到",
      all(x not in _u3 for x in ("Aptos Display", "Arial", "Times New Roman")), str(_u3))
check("这份文件不再误报缺字体", font_check.check_file(_theme_only)["missing"] == [],
      str(font_check.check_file(_theme_only)["missing"]))

print("④e Word 自带云字体豁免（Aptos 族）；豁免不能一刀切")
check("Aptos 全族不算缺（Word 转出的 PDF 里嵌的就是它）",
      font_check.missing_fonts(["Aptos", "Aptos Display", "Aptos Mono", "Aptos Light"]) == [],
      str(font_check.missing_fonts(["Aptos", "Aptos Display"])))
check("豁免只针对 Word 自带字族，别的字照报",
      font_check.missing_fonts(["Aptos", "假字体族XY"]) == ["假字体族XY"],
      str(font_check.missing_fonts(["Aptos", "假字体族XY"])))
_THEME_MISS = (
    '<?xml version="1.0" encoding="UTF-8" standalone="yes"?>'
    '<a:theme xmlns:a="http://schemas.openxmlformats.org/drawingml/2006/main"><a:themeElements>'
    '<a:fontScheme name="Office">'
    '<a:majorFont><a:latin typeface="缺字体族主题XY"/><a:ea typeface=""/></a:majorFont>'
    '<a:minorFont><a:latin typeface="缺字体族主题XY"/><a:ea typeface=""/></a:minorFont>'
    '</a:fontScheme></a:themeElements></a:theme>'
)
_theme_miss = os.path.join(tmp, "theme_miss.docx")
_make_docx(_theme_miss, ["宋体"], [], styles_xml=_DD_THEME, theme_xml=_THEME_MISS)
check("主题字体是真缺的照样报（解析主题不是把嘴堵上）",
      font_check.check_file(_theme_miss)["missing"] == ["缺字体族主题XY"],
      str(font_check.check_file(_theme_miss)["missing"]))

_ft_only = os.path.join(tmp, "ft_only.docx")
_make_docx(_ft_only, ["仅登记字体QQ"], [])
check("正文读不出字体名时退回 fontTable（免得不吭声）",
      "仅登记字体QQ" in font_check.fonts_in_docx(_ft_only)[0],
      str(font_check.fonts_in_docx(_ft_only)))

print("④f 2026-11-25 现场：文件把字体名写成了列表（黑体;黑体）")
# 真实文件（eaf27bdc….docx）：115 处 w:eastAsia="黑体;黑体"。Word 拿它当**一个**字体名去
# 匹配，永远匹配不上 ⇒ 转换时静默回落宋体（本机实测转出来的 PDF 里只剩 SimSun）。
# 现在转换前 converter._repair_docx_font_names 会把副本里的名字修成单名（黑体;黑体 → 黑体），
# 所以「修好后的族名」才是文档实际要用的字体：它本机没装，才是真缺（装上确实能救）；
# 写坏的原值只用于提示，不进 fonts、也不进 missing。
_broken = os.path.join(tmp, "broken_names.docx")
_make_docx(_broken, ["宋体"], ["黑体;黑体", "宋体;宋体", "宋体"])
_u4, _ok4 = font_check.fonts_in_docx(_broken)
check("写坏的原值不进「用到的字体」，但修好后的单名要进去",
      _ok4 and "黑体;黑体" not in _u4 and "黑体" in _u4 and "宋体" in _u4, str(_u4))
check("半角分号被拆成单个族名", font_check.split_family_list("黑体;黑体") == ["黑体"],
      str(font_check.split_family_list("黑体;黑体")))
check("全角分号同样拆", font_check.split_family_list("宋体；黑体") == ["宋体", "黑体"],
      str(font_check.split_family_list("宋体；黑体")))
check("没有分隔符的原样返回", font_check.split_family_list("宋体") == ["宋体"])
check("正常名字不判成写坏", font_check.is_broken_family_name("宋体") is False)
check("写坏的名字判得出来", font_check.is_broken_family_name("黑体;黑体") is True)
check("primary_family_name 取第一个族名（不按 _norm 去重）",
      font_check.primary_family_name("黑体;黑体") == "黑体"
      and font_check.primary_family_name("宋体;宋体") == "宋体",
      str(font_check.primary_family_name("宋体;宋体")))
check("全角分隔时 primary_family_name 同样只取第一个",
      font_check.primary_family_name("宋体；黑体") == "宋体")
check("没有分隔符时 primary_family_name 原样返回",
      font_check.primary_family_name("宋体") == "宋体")
_repb = font_check.check_file(_broken)
check("check_file 单独带出 bad_font_names",
      _repb.get("bad_font_names") == ["黑体;黑体", "宋体;宋体"],
      str(_repb.get("bad_font_names")))
check("修好后的族本机都装着 ⇒ 不算缺", _repb.get("missing") == [],
      str(_repb.get("missing")))
check("同一份文件里正常用到的宋体照常进 fonts",
      "宋体" in _repb.get("fonts"), str(_repb.get("fonts")))
check("名字写坏但整篇没有其它字体 ⇒ 不会退到 fontTable 把模板字体报成缺",
      font_check.check_file(_broken).get("missing") == [])
# 修好后的族本机没装 → 照常报缺（装上确实能救，这跟「装黑体;黑体」是两回事）
_broken2 = os.path.join(tmp, "broken_uninstalled.docx")
_make_docx(_broken2, ["缺字体AA"], ["缺字体AA;缺字体AA"])
_repb2 = font_check.check_file(_broken2)
check("修好后的族本机没装 ⇒ 进 fonts 并照常报 missing",
      "缺字体AA" in (_repb2.get("fonts") or [])
      and _repb2.get("missing") == ["缺字体AA"], str(_repb2))
check("这份文件同时仍列着写坏的原值",
      _repb2.get("bad_font_names") == ["缺字体AA;缺字体AA"],
      str(_repb2.get("bad_font_names")))

print("④g 2026-11-30 现场：网页转 docx 把 CSS 变量抄进字体名（var(--typography-fontFamily-hea）")
# 《长安七坐标-西安红色地标打卡导览手册.docx》：1628 处字体名属性里 1588 处是
# var(--typography-fontFamily-hea / ...-bod（被生成器截到 31 字符）。Word 当成字体名，
# 永远匹配不上 ⇒ 整篇回落默认字体；不是缺字体，装什么也救不了，更不该上报云端需求。
_cssv = os.path.join(tmp, "css_var_names.docx")
_make_docx(_cssv, [], ["var(--typography-fontFamily-hea", "var(--typography-fontFamily-bod"])
_repc = font_check.check_file(_cssv)
check("CSS 变量名不当成缺字体", _repc.get("missing") == [], str(_repc.get("missing")))
check("CSS 变量名不进「用到的字体」", _repc.get("fonts") == [], str(_repc.get("fonts")))
check("CSS 变量名照原样进 bad_font_names",
      _repc.get("bad_font_names") == ["var(--typography-fontFamily-hea",
                                     "var(--typography-fontFamily-bod"],
      str(_repc.get("bad_font_names")))
check("is_css_var_family_name 认得出截断的 var(--… 形态",
      font_check.is_css_var_family_name("var(--typography-fontFamily-hea") is True
      and font_check.is_css_var_family_name("--typography-fontFamily-body") is True
      and font_check.is_css_var_family_name("fontFamily-heading") is True)
check("真字体名不会被误判成 CSS 变量",
      font_check.is_css_var_family_name("宋体") is False
      and font_check.is_css_var_family_name("Times New Roman") is False
      and font_check.is_css_var_family_name("等线") is False)
check("CSS 变量名不上报云端需求",
      font_check.wants_of(["var(--typography-fontFamily-hea",
                           "var(--typography-fontFamily-bod"]) == [])

print("④h 2026-12-03 现场：字体名是纯不可见字符（\"ˎ̥\" = U+02CE + U+0325）")
# 金工实习报告封面及格式.docx 的 w:rFonts 写成 "ˎ̥"（修饰字母 U+02CE + 组合附加符号 U+0325）。
# 它 strip() 不掉、也不在 _JUNK_NAMES 里 ⇒ 曾被当成真字体名：详情窗里是一条**空白条目**，
# 表格标 ⚠️，还上报成了云端字体需求（云端永远等不到这个字体）。
_INVIS = "\u02ce\u0325"
check("has_visible_text：纯不可见名判为不可见",
      font_check.has_visible_text(_INVIS) is False
      and font_check.has_visible_text("\u200b\u0325 ") is False
      and font_check.has_visible_text("") is False)
check("has_visible_text：真字体名照常可见",
      font_check.has_visible_text("宋体") is True
      and font_check.has_visible_text("Times New Roman") is True
      and font_check.has_visible_text("@微软雅黑") is True)
check("不可见名不算真字体名", not font_check._is_real_font(_INVIS))
check("不可见名不报缺",
      font_check.missing_fonts([_INVIS, "宋体"]) == [],
      str(font_check.missing_fonts([_INVIS])))
check("不可见名不上报云端需求", font_check.wants_of([_INVIS]) == [])
_inv = os.path.join(tmp, "invisible_name.docx")
_make_docx(_inv, ["宋体"], ["宋体", _INVIS])
_repi = font_check.check_file(_inv)
check("不可见名不进 fonts", _repi.get("fonts") == ["宋体"], str(_repi.get("fonts")))
check("不可见名不报 missing", _repi.get("missing") == [], str(_repi.get("missing")))
check("不可见名也不进 bad_font_names（它是垃圾，不是「写坏的族名」）",
      _repi.get("bad_font_names") == [], str(_repi.get("bad_font_names")))

print("⑤ .pdf 真解析")
if not font_check.is_installed("Helvetica") and "helvetica" not in font_check._ALWAYS_OK:
    print("  ⏭ 标准字体表异常，跳过")
pdf = os.path.join(tmp, "t.pdf")
_make_pdf(pdf)
_used, _miss, _ok = font_check.fonts_in_pdf(pdf)
check("能解析 .pdf", _ok is True, str(_used))
check("Helvetica（14 标准字体）不算缺", _miss == [], str(_miss))

# 非嵌入字体：这是"PDF 也会出问题"的唯一情形，必须能和"本机没装"区分开
ne_pdf = os.path.join(tmp, "nonembedded.pdf")
_make_nonembedded_pdf(ne_pdf)
_rep_ne = font_check.check_file(ne_pdf)
check("没嵌入字形的 Type0 字体被判为「缺」",
      _rep_ne.get("missing") == ["STSong-Light"], str(_rep_ne.get("missing")))
check("check_file 同时标明它是「没嵌入」（不是本机没装）",
      "STSong-Light" in (_rep_ne.get("nonembedded") or []),
      str(_rep_ne.get("nonembedded")))
check("pdf_nonembedded_fonts 同口径",
      "STSong-Light" in font_check.pdf_nonembedded_fonts(ne_pdf),
      str(font_check.pdf_nonembedded_fonts(ne_pdf)))
# PDF 不存在「字体名写成列表」这种坏法（PS 名里不会有分号），但键必须一律在：
# GUI 用 .get 读，别的调用方若直接下标取值，缺键就是 KeyError。
check("PDF 的 check_file 也带 bad_font_names 键（空列表）",
      font_check.check_file(ne_pdf).get("bad_font_names") == [],
      str(font_check.check_file(ne_pdf).get("bad_font_names")))

# 2026-11-22 现场：同一字体在几页各有一份非嵌入资源（xref 不同、名字相同）⇒ 只报一次。
# 旧代码按 (xref, 名字) 去重，于是「SimSun、SimSun」在弹框/日志/tooltip 里列两遍。
_dedup_pdf = os.path.join(tmp, "nonembedded_twopage.pdf")
_make_nonembedded_pdf(_dedup_pdf, "SimSun", pages=2)
_dd_ne = font_check.pdf_nonembedded_fonts(_dedup_pdf)
check("同名未嵌入字体（两页两份资源）只报一次",
      _dd_ne == ["SimSun"], str(_dd_ne))
check("check_file 的 nonembedded 也去重",
      font_check.check_file(_dedup_pdf).get("nonembedded") == ["SimSun"],
      str(font_check.check_file(_dedup_pdf).get("nonembedded")))

print("⑥ check_epoch 记账")
_st = os.path.join(tmp, "epoch.json")
_r1 = font_check.check_epoch(state_path=_st, record=True)
check("首次没有记录 ⇒ 不判「变过」（否则升级首启清空全部缓存）", _r1["changed"] is False, str(_r1))
_r2 = font_check.check_epoch(state_path=_st, record=True)
check("指纹没变 ⇒ changed=False", _r2["changed"] is False, str(_r2))
_state = font_check.read_epoch_state(_st)
_state["fingerprint"] = "deadbeefdeadbeef"
_state["names"] = ["宋体"]
font_check.write_epoch_state(_state, _st)
_r3 = font_check.check_epoch(state_path=_st, record=True)
check("指纹变了 ⇒ changed=True", _r3["changed"] is True, str(_r3))
check("报出新增字体", bool(_r3["added_names"]) and "宋体" not in _r3["added_names"],
      str(_r3["added_names"])[:120])

print("⑦ purge_pdf_cache 只删 PDF、留索引")
_cdir = os.path.join(tmp, "pdf_cache")
os.makedirs(_cdir, exist_ok=True)
for _n in ("a.pdf", "b.pdf.tmp", "_index.json", "keep.txt"):
    with open(os.path.join(_cdir, _n), "w", encoding="utf-8") as f:
        f.write("x")
_purged = font_check.purge_pdf_cache(cache_dir=_cdir)
check("删掉 2 个 PDF/临时文件", _purged == 2, str(_purged))
check("索引 json 还在", os.path.isfile(os.path.join(_cdir, "_index.json")))
check("其它文件不动", os.path.isfile(os.path.join(_cdir, "keep.txt")))

print("⑧ PrintJob 往返")
_j = printer_config.PrintJob(file_path=docx, copies=1, missing_fonts=["测试缺字体XY"],
                             font_checked=True, font_fp="abcd1234")
_d = _j.to_dict()
check("to_dict 带 missing_fonts", _d.get("missing_fonts") == ["测试缺字体XY"], str(_d.get("missing_fonts")))
_j2 = printer_config.PrintJob.from_dict(_d)
check("from_dict 还原 missing_fonts", _j2.missing_fonts == ["测试缺字体XY"], str(_j2.missing_fonts))
check("from_dict 还原 font_checked/font_fp",
      _j2.font_checked is True and _j2.font_fp == "abcd1234")
check("脏数据不炸（非字符串项被丢掉）",
      printer_config.PrintJob.from_dict(
          {"file_path": docx, "missing_fonts": ["ok字体", 3, None, ""]}).missing_fonts == ["ok字体"])
# 2026-12-03：修复前落盘的 print_config.json 里可能还留着 "ˎ̥" 这种不可见名，读回来必须丢掉，
# 否则重启后详情窗照样是一条空白条目（解析侧已不再产出，但旧数据不会自己消失）。
check("from_dict 丢掉不可见字体名",
      printer_config.PrintJob.from_dict(
          {"file_path": docx, "missing_fonts": ["ok字体", "\u02ce\u0325"]}).missing_fonts == ["ok字体"],
      str(printer_config.PrintJob.from_dict(
          {"file_path": docx, "missing_fonts": ["ok字体", "\u02ce\u0325"]}).missing_fonts))

# 两种"缺"必须分开存（2026-11-01 现场：混成一个字段，行 tooltip 只能说一句含糊话）
_jne = printer_config.PrintJob(file_path=ne_pdf, copies=1,
                               nonembedded_fonts=["STSong-Light"], font_checked=True)
_dne = _jne.to_dict()
check("to_dict 带 nonembedded_fonts", _dne.get("nonembedded_fonts") == ["STSong-Light"],
      str(_dne.get("nonembedded_fonts")))
check("from_dict 还原 nonembedded_fonts",
      printer_config.PrintJob.from_dict(_dne).nonembedded_fonts == ["STSong-Light"])
check("nonembedded_fonts 脏数据同样被过滤",
      printer_config.PrintJob.from_dict(
          {"file_path": ne_pdf, "nonembedded_fonts": ["ok字体", 3, None, ""]}).nonembedded_fonts == ["ok字体"])
check("默认两个列表互不共享（可变默认值的坑）",
      printer_config.PrintJob(file_path=docx).nonembedded_fonts == [])

# 第三类（2026-11-25）：文件里字体名被写成列表 —— 单独存，持久化要往返得回来。
_jbad = printer_config.PrintJob(file_path=docx, copies=1,
                                bad_font_names=["黑体;黑体"], font_checked=True)
_dbad = _jbad.to_dict()
check("to_dict 带 bad_font_names", _dbad.get("bad_font_names") == ["黑体;黑体"],
      str(_dbad.get("bad_font_names")))
check("from_dict 还原 bad_font_names",
      printer_config.PrintJob.from_dict(_dbad).bad_font_names == ["黑体;黑体"])
check("bad_font_names 脏数据同样被过滤",
      printer_config.PrintJob.from_dict(
          {"file_path": docx, "bad_font_names": ["黑体;黑体", 3, None, ""]}).bad_font_names
      == ["黑体;黑体"])
check("旧配置没有该键 ⇒ 默认空列表（不炸）",
      printer_config.PrintJob.from_dict({"file_path": docx}).bad_font_names == [])

print("⑨⑩ 打印前闸门（缺字体弹确认 / 自动线不弹）")
try:
    import gui  # noqa: E402
    _has_gui = True
except Exception as _e:      # 没装 PySide6 的环境跳过这一段（其余判据仍然有效）
    _has_gui = False
    print(f"  ⏭ 无法 import gui（{type(_e).__name__}: {_e}），跳过闸门行为测试")

if _has_gui:
    class _Stub:
        """只借 MainWindow 的字体相关方法（不构造真窗口：那要 QApplication + 显示器）。"""
        _font_gate = gui.MainWindow._font_gate
        _font_sync_epoch = gui.MainWindow._font_sync_epoch
        _font_theme_colors = gui.MainWindow._font_theme_colors
        _font_tip_blocks = gui.MainWindow._font_tip_blocks

        def __init__(self):
            self.logs: list[str] = []
            self._config = types.SimpleNamespace(tabs={})
            self._current_tab = "1"
            self._theme_manager = None
            self._font_epoch_fp = ""

        def _log(self, msg):
            self.logs.append(str(msg))

    _asked: list[tuple] = []

    def _fake_question(parent, title, text, *a, **kw):
        _asked.append((title, text))
        return _Stub.answer

    _orig_q = gui.QMessageBox.question
    gui.QMessageBox.question = staticmethod(_fake_question)
    try:
        _gate_job = printer_config.PrintJob(file_path=docx, copies=1, page_count=1)
        _stub = _Stub()

        _Stub.answer = gui.QMessageBox.No
        _asked.clear()
        _r = _stub._font_gate([_gate_job], interactive=True)
        check("缺字体 + 点「否」⇒ 返回 False（不许开打）", _r is False, str(_r))
        check("确实弹了一次确认框", len(_asked) == 1, str(len(_asked)))
        check("弹框文案里点名了缺的字体",
              bool(_asked) and "测试缺字体XY" in _asked[0][1], str(_asked[:1]))
        check("取消时写了「用户取消打印」日志",
              any("取消打印" in m for m in _stub.logs), str(_stub.logs[-2:]))

        _Stub.answer = gui.QMessageBox.Yes
        _asked.clear()
        _stub2 = _Stub()
        _r2 = _stub2._font_gate([_gate_job], interactive=True)
        check("缺字体 + 点「是」⇒ 返回 True（继续打）", _r2 is True, str(_r2))
        # 刻意不记住上次的「是」：每次开打都是新决定 —— 用户可能是先放弃去装字体、
        # 也可能装了一半就想先打。命中已查结果时只是不重复扫盘，框照弹。
        _asked.clear()
        check("同一批再开打仍会确认一次（不复用上次的「是」）",
              _stub2._font_gate([_gate_job], interactive=True) is True and len(_asked) == 1,
              str(len(_asked)))

        # PDF 未嵌入字体 ≠ 本机没装：弹框必须讲对，否则用户会去「装字体」然后发现没用
        _ne_job = printer_config.PrintJob(file_path=ne_pdf, copies=1, page_count=1)
        _asked.clear()
        _Stub.answer = gui.QMessageBox.Yes
        _stub_ne = _Stub()
        _r_ne = _stub_ne._font_gate([_ne_job], interactive=True)
        _txt = _asked[0][1] if _asked else ""
        check("PDF 未嵌入字体：照样弹确认（不是静默开打）",
              _r_ne is True and len(_asked) == 1, f"r={_r_ne} asked={len(_asked)}")
        check("弹框讲的是「没把字体嵌进文件」，不是「本机没装」",
              "没有把字体嵌进文件" in _txt and "本机没有安装的字体" not in _txt, _txt[:160])
        check("弹框里点名了那个字体和 PDF 文件名",
              "STSong-Light" in _txt and "nonembedded.pdf" in _txt, _txt[:160])
        check("弹框标题分得清是「PDF 没嵌字形」还是「本机缺字体」",
              bool(_asked) and _asked[0][0] == "PDF 没有嵌入字体", str(_asked[:1])[:80])

        # 没嵌入 + 本机没装 ⇒ 照拦（跟 missing_fonts 有没有被清空无关，判据看 is_installed）
        _asked.clear()
        _ne_job2 = printer_config.PrintJob(file_path=ne_pdf, copies=1, page_count=1,
                                           missing_fonts=[])
        _stub_ne2 = _Stub()
        _r_ne2 = _stub_ne2._font_gate([_ne_job2], interactive=True)
        check("PDF 没嵌字形且本机没装：即使 missing_fonts 已为空也照样弹确认",
              len(_asked) == 1 and "没有把字体嵌进文件" in (_asked[0][1] if _asked else ""),
              f"asked={len(_asked)}")

        # 2026-11-22 现场：没嵌字形但本机装着（SimSun，system_fonts 会按本机字形渲染）
        # ⇒ 表格行按设计不标黄，闸门也不许弹。两处必须同一口径，否则又成了
        # 「行上没事、点开始打印反而被拦」（用户现场就是这么被问住的）。
        _ne_ok_pdf = os.path.join(tmp, "nonembedded_installed.pdf")
        _make_nonembedded_pdf(_ne_ok_pdf, "SimSun")
        _asked.clear()
        _stub_ok = _Stub()
        _ok_job = printer_config.PrintJob(file_path=_ne_ok_pdf, copies=1, page_count=1)
        _r_ok = _stub_ok._font_gate([_ok_job], interactive=True)
        check("PDF 没嵌字形但本机已装 ⇒ 不弹框、直接放行",
              _r_ok is True and not _asked, f"r={_r_ok} asked={len(_asked)}")
        check("不弹框时仍记一行「没嵌字形但本机装着」日志",
              any("本机装着" in m for m in _stub_ok.logs), str(_stub_ok.logs[:2]))
        check("本机已装未嵌入字体 ⇒ missing_fonts 为空（这不是缺字体）",
              _ok_job.missing_fonts == [], str(_ok_job.missing_fonts))
        check("本机已装未嵌入字体 ⇒ nonembedded_fonts 仍回写（tooltip 要讲清）",
              _ok_job.nonembedded_fonts == ["SimSun"], str(_ok_job.nonembedded_fonts))

        # 自动线：interactive=False 时一个框都不许弹
        _asked.clear()
        _stub3 = _Stub()
        _auto_job = printer_config.PrintJob(file_path=docx, copies=1, page_count=1)
        _r3 = _stub3._font_gate([_auto_job], interactive=False)
        check("自动打印线不弹模态、直接放行", _r3 is True and len(_asked) == 0,
              f"r={_r3} asked={len(_asked)}")
        check("自动线仍把缺字体写进日志",
              any("测试缺字体XY" in m for m in _stub3.logs), str(_stub3.logs[:2]))

        # 没有缺字体时：任何情况下都不弹、直接放行
        _ok_docx = os.path.join(tmp, "clean.docx")
        _make_docx(_ok_docx, ["宋体"], ["宋体"])
        _asked.clear()
        _stub4 = _Stub()
        _clean = printer_config.PrintJob(file_path=_ok_docx, copies=1, page_count=1)
        check("不缺字体 ⇒ 不弹框直接放行",
              _stub4._font_gate([_clean], interactive=True) is True and not _asked)
    finally:
        gui.QMessageBox.question = _orig_q

    # ⑩b 回写与日志：两种"缺"必须分开说 —— 这正是 2026-11-01 现场反馈的歧义点
    class _StubRow(_Stub):
        _on_font_checked = gui.MainWindow._on_font_checked

        def __init__(self, jobs):
            super().__init__()
            self._config = types.SimpleNamespace(tabs={"1": types.SimpleNamespace(jobs=jobs)})
            self._current_tab = "1"
            self.rows = []

        def _fill_table_row(self, idx, job):
            self.rows.append((idx, job))

    _both = printer_config.PrintJob(file_path=ne_pdf, copies=1)
    _sr = _StubRow([_both])
    _sr._on_font_checked(ne_pdf, ["测试缺字体XY"], "fpX", ["STSong-Light"])
    check("回写：本机没装的进 missing_fonts、未嵌入的进 nonembedded_fonts",
          _both.missing_fonts == ["测试缺字体XY"]
          and _both.nonembedded_fonts == ["STSong-Light"],
          f"{_both.missing_fonts} / {_both.nonembedded_fonts}")
    check("回写后只重画命中那一行", len(_sr.rows) == 1 and _sr.rows[0][0] == 0, str(_sr.rows))
    _logtxt = "\n".join(_sr.logs)
    check("日志把「文件没嵌入」与「本机没装」分成两条",
          "没把字体嵌进文件" in _logtxt and "用到本机没有的字体" in _logtxt, _logtxt[:240])
    check("未嵌入那条讲清「装了会自动用它、没装用内置字形」",
          "本机装了这个字体会自动用它渲染" in _logtxt, _logtxt[:240])

    # 关键：字体已经装好（missing 为空）时，未嵌入这件事照样得报 —— 否则用户以为没事了
    _ne_only = printer_config.PrintJob(file_path=ne_pdf, copies=1)
    _sr2 = _StubRow([_ne_only])
    _sr2._on_font_checked(ne_pdf, [], "fpY", ["STSong-Light"])
    check("missing 为空时仍报「没把字体嵌进文件」",
          any("没把字体嵌进文件" in m for m in _sr2.logs), str(_sr2.logs))
    check("missing 为空时不再说「本机没有的字体」",
          not any("用到本机没有的字体" in m for m in _sr2.logs), str(_sr2.logs))
    check("missing 为空时 nonembedded_fonts 仍被写上",
          _ne_only.nonembedded_fonts == ["STSong-Light"], str(_ne_only.nonembedded_fonts))

    # ⑩c 行 tooltip 文案（纯字符串）：两种"缺"各写一段，各说清该怎么办
    _tip_both = "\n\n".join(_Stub()._font_tip_blocks(_both))
    check("tooltip 里两种原因各占一段",
          "这份 PDF 生成时没把字体嵌进文件" in _tip_both
          and "本机没装这些字体" in _tip_both, _tip_both[:240])
    check("tooltip 点名了两个字体名",
          "STSong-Light" in _tip_both and "测试缺字体XY" in _tip_both, _tip_both[:240])
    # 2026-11-18：中文/日韩族名才「装了就用它渲染」，西文一律内置等价字形 ——
    # 文案分派只有 font_check.uses_system_glyphs 一处，断言用模块常量别写死整句。
    check("未嵌入那段说明「本机装了就照常渲染」并把重新导出列为最稳出路",
          gui.FONT_NOTE_SYSTEM_GLYPH in _tip_both
          and "重新导出「嵌入字体」的 PDF" in _tip_both)
    # 2026-11-02：出路从「重新添加这个文件」改成右键「🔄 重新转换」——
    # 因为重加文件走的是同一份转换缓存 + 同一份进程内字体缓存，
    # 人装了字体也不会重判（`font_check.refresh_installed()` 才真的重枚举）。
    # 2026-11-15 现场：用户要「字体名能复制 + 字体文件能一键装」⇒ 出路多了一条
    # 「🖋 字体缺失详情…」，重新转换退成备选，两条都得在。
    check("本机没装那段给出路：字体缺失详情…（复制名字/装文件）+ 重新转换",
          "🖋 字体缺失详情…" in _tip_both and "重新转换" in _tip_both
          and "重新添加这个文件" not in _tip_both, _tip_both[:240])
    check("本机没装那段提醒子集/改名字体装上也救不了别的文件",
          "子集" in _tip_both, _tip_both[:240])
    check("未嵌入那段不再吓唬人（页数/位置/分页不受影响要说）",
          "页数、位置、分页不受影响" in _tip_both)
    _tip_ne = "\n\n".join(_Stub()._font_tip_blocks(_ne_only))
    check("只有未嵌入时，tooltip 不出现「本机没装」误诊",
          "本机没装这些字体" not in _tip_ne
          and gui.FONT_NOTE_SYSTEM_GLYPH in _tip_ne, _tip_ne[:240])
    # 2026-11-18 现场：装好 SimSun 后行 tooltip 照旧说「没装 ⇒ 用内置字形代替」，
    # 用户以为装了个寂寞。逐个名字标出本机装没装，全都装了就用 ℹ 抬头。
    _tip_ne_ok = "\n\n".join(_Stub()._font_tip_blocks(
        printer_config.PrintJob(file_path=ne_pdf, copies=1, nonembedded_fonts=["Arial"])))
    check("未嵌入但本机已装 ⇒ 抬头是 ℹ，并说清「这不是本机没装」",
          "ℹ" in _tip_ne_ok and "这不是「本机没装」" in _tip_ne_ok, _tip_ne_ok[:200])
    check("未嵌入但本机已装 ⇒ 点名那个字体并标「本机已装」",
          "· Arial（本机已装" in _tip_ne_ok, _tip_ne_ok[:200])
    check("未嵌入但本机已装 ⇒ 西文按内置等价字形说（不说系统字形）",
          gui.FONT_NOTE_BUILTIN_GLYPH in _tip_ne_ok
          and gui.FONT_NOTE_SYSTEM_GLYPH not in _tip_ne_ok, _tip_ne_ok[:260])
    check("未嵌入但本机已装 ⇒ 明确说不用再装一遍",
          "不用再装一遍" in _tip_ne_ok, _tip_ne_ok[:240])
    _tip_ne_no = "\n\n".join(_Stub()._font_tip_blocks(
        printer_config.PrintJob(file_path=ne_pdf, copies=1, nonembedded_fonts=["假字体族XY"])))
    check("未嵌入且本机没装 ⇒ 仍用 ⚠ 并逐个标「本机也没装」",
          "⚠" in _tip_ne_no and "本机也没装" in _tip_ne_no, _tip_ne_no[:200])
    _tip_miss = "\n\n".join(_Stub()._font_tip_blocks(
        printer_config.PrintJob(file_path=docx, copies=1, missing_fonts=["测试缺字体XY"])))
    check("只有本机没装时，tooltip 不出现「没嵌入」误诊",
          "没把字体嵌进文件" not in _tip_miss and "本机没装这些字体" in _tip_miss, _tip_miss[:240])
    check("不缺字体时 tooltip 为空（不标黄、不加提示）",
          _Stub()._font_tip_blocks(printer_config.PrintJob(file_path=docx, copies=1)) == [])

    # 2026-11-25 现场（eaf27bdc….docx）：文件把字体名写成了「黑体;黑体」。Word 拿它当**一个**
    # 名字匹配，永不命中 ⇒ 静默回落宋体。转换前会修副本，所以文案说「打印时自动修正」，
    # 但仍要单独一段、不能混进「本机没装」。
    _tip_bad = "\n\n".join(_Stub()._font_tip_blocks(
        printer_config.PrintJob(file_path=docx, copies=1,
                                bad_font_names=["黑体;黑体", "宋体;宋体"])))
    check("只有字体名写坏时，tooltip 有独立一段并照原样点名",
          "文件里的字体名写坏了" in _tip_bad and "· 黑体;黑体" in _tip_bad, _tip_bad[:260])
    check("写坏那段不误诊成「本机没装」或「没嵌入字形」",
          "本机没装这些字体" not in _tip_bad
          and "没把字体嵌进文件" not in _tip_bad, _tip_bad[:260])
    check("写坏那段说清打印时会自动修正副本（修成「黑体」再交给 Word）",
          "自动修正" in _tip_bad and "修成「黑体」" in _tip_bad, _tip_bad[:400])
    check("写坏那段也说清「装黑体;黑体」这个名字的字体救不了",
          "装「黑体;黑体」" in _tip_bad and "救不了" in _tip_bad, _tip_bad[:400])
    check("写坏那段给出路：Word 里全选重选字体后另存 / 让对方重导",
          "全选" in _tip_bad and "另存" in _tip_bad, _tip_bad[:400])

    # 2026-11-30 现场：《长安七坐标》docx 的字体名是网页 CSS 变量（var(--typography-fontFamily-hea）。
    # 它不是字体、装不上，也不能说成「会自动修正副本」—— 文案与 tooltip 都要另说一套。
    _css_job = printer_config.PrintJob(
        file_path=_cssv, copies=1,
        bad_font_names=["var(--typography-fontFamily-hea", "var(--typography-fontFamily-bod"])
    _tip_css = gui.font_help_text([_css_job])
    check("详情窗把 CSS 变量放在「名字写坏了」一段并点名",
          "文件里的字体名写坏了" in _tip_css and "var(--typography-fontFamily-hea" in _tip_css,
          _tip_css[:600])
    check("详情窗说清 CSS 变量不是字体名、装不上",
          "CSS 变量" in _tip_css and "不是字体名" in _tip_css and "救不了" in _tip_css,
          _tip_css[:800])
    check("只有 CSS 变量时不谎称「装了就修好」或「自动修正副本」",
          "本机没装（装上就能救）" not in _tip_css and "自动修正副本" not in _tip_css,
          _tip_css[:600])
    check("只有 CSS 变量时也不出现「怎么补字体」四步（没什么可装的）",
          "怎么补字体" not in _tip_css, _tip_css[:600])
    _tip_css_tip = "\n\n".join(_Stub()._font_tip_blocks(_css_job))
    check("行 tooltip 单独一段说明 CSS 变量，不说「会自动修正副本」",
          "CSS 变量" in _tip_css_tip and "自动修正" not in _tip_css_tip, _tip_css_tip[:600])
    check("行 tooltip 仍不把它算作「本机没装」",
          "本机没装这些字体" not in _tip_css_tip, _tip_css_tip[:400])

    print("⑪ GUI 接线（源码级断言：这些位置漏一处，功能等于没做）")
    sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
    from _source_loader import read_gui_tree_text  # noqa: E402
    _src = read_gui_tree_text().replace("_GUI.", "")
    check("_start_print_worker 有 interactive 参数", "interactive: bool = True" in _src)
    check("闸门在 _start_print_worker 里被调用",
          "self._font_gate(flat_jobs, interactive=interactive)" in _src)
    check("闸门之后才是冻结标签页（取消不留下已冻结的空单）",
          _src.index("self._font_gate(flat_jobs, interactive=interactive)")
          < _src.index("tab.frozen = True", _src.index("self._font_gate(flat_jobs")))
    _auto_sites = _src.count("interactive=False")
    check("自动打印线都传了 interactive=False（≥4 处）", _auto_sites >= 4, str(_auto_sites))
    check("_fill_table_row 里有缺字体标黄分支", 'name_item.setText(f"⚠️ {display}")' in _src)
    check("只差「文件没带字形」而本机字体都装了 ⇒ 不标黄不加标记（说明只留在 tooltip）",
          "_ne_all_ok" in _src and "name_item.setText(display)" in _src)
    check("行 tooltip 走 _font_tip_blocks（文案只留一份，别内联复制）",
          "join(self._font_tip_blocks(job))" in _src)
    check("启动时会初始化字体检测", "self._init_font_check()" in _src)
    # 加文件已改成后台暂存（2026-11-17 StageFilesWorker）：排队检查仍在同一条链上，
    # 只是落地动作搬进了 _apply_staged_files —— 两个方法里的调用都算数。
    _af_src = _src.split("def _add_files_to_table(", 1)[1].split("\n    def _drain_staging_queue(", 1)[0]
    _af_src += _src.split("def _apply_staged_files(", 1)[1].split("\n    def ", 1)[0]
    check("加文件后排队检查", "self._queue_font_checks(" in _af_src)
    check("字体变了会作废 PDF 缓存", "font_check.purge_pdf_cache()" in _src)

    check("打印前闸门走 selective（只清引用、不删 PDF）",
          "self._font_sync_epoch(selective=True)" in _src)
    _gate_body = _src.split("def _font_gate(", 1)[1].split("\n    def ", 1)[0]
    check("打印前闸门里**不调** purge_pdf_cache（2026-11-11 现场：删了 34 份 PDF ⇒ 预览失效）",
          "purge_pdf_cache" not in _gate_body)
    # 2026-11-22：行上不标黄（_ne_all_ok）与闸门不弹必须是同一个判据，否则又会出现
    # 「表格说没事、点开始打印被拦」。闸门里那道判据必须查 is_installed。
    check("闸门与表格行同一口径：未嵌入字体先过 is_installed 才拦",
          "_ne_bad" in _gate_body and "font_check.is_installed(n)" in _gate_body,
          _gate_body[:0] or "见 _font_gate")

    # 2026-11-25 第三类（文件里字体名写成列表）：信号要带、job 要存、行要标黄、
    # 闸门要放行（拦了也没用，Word 照样按回落字体打出来），详情窗的复制清单**不**列这些名字。
    check("FontCheckWorker 把 bad_font_names 一起 emit（5 个参数）",
          "Signal(str, list, str, list, list)" in _src
          and 'get("bad_font_names")' in _src)
    check("_on_font_checked 收 bad_names 并回写 job.bad_font_names",
          "bad_names: list | None = None" in _src
          and "job.bad_font_names = [str(x) for x in (bad_names or [])" in _src)
    check("_font_help_names 返回三元组（本机没装 / 没嵌入 / 名字写坏）",
          "return miss, ne, bad" in _src)
    check("表格行把「名字写坏」也标黄",
          "elif _miss or _ne or _bad:" in _src)
    check("闸门不把「名字写坏」放进拦截清单（只记一行 ℹ 日志）",
          "_broken" in _gate_body and "不拦打印" in _gate_body)
    check("详情窗复制清单刻意不含写坏的名字",
          "miss, ne, _bad" in _src)
    # 旧版本按回落字体转出来的缓存 PDF 不能拿去打：界面说「自动修正」、纸面仍是宋体。
    _stale = printer_config.PrintJob(file_path=os.path.join(tmp, "坏名.docx"), copies=1,
                                     bad_font_names=["黑体;黑体"])
    _stale.cached_pdf = os.path.join(tmp, "old.pdf")
    check("写坏名的 docx 会把旧缓存 PDF 引用作废（打印时按修好的副本现转）",
          gui.drop_stale_pdf_for_broken_fonts(_stale) is True and _stale.cached_pdf == "",
          repr(_stale.cached_pdf))
    _fresh = printer_config.PrintJob(file_path=os.path.join(tmp, "坏名.docx"), copies=1,
                                     bad_font_names=["黑体;黑体"])
    check("没有缓存引用时什么都不做（返回 False）",
          gui.drop_stale_pdf_for_broken_fonts(_fresh) is False)
    _clean = printer_config.PrintJob(file_path=os.path.join(tmp, "正常.docx"), copies=1)
    _clean.cached_pdf = os.path.join(tmp, "keep.pdf")
    check("没写坏名字的正常文件：缓存引用原样保留",
          gui.drop_stale_pdf_for_broken_fonts(_clean) is False
          and _clean.cached_pdf.endswith("keep.pdf"))
    _doc = printer_config.PrintJob(file_path=os.path.join(tmp, "坏名.doc"), copies=1,
                                   bad_font_names=["黑体;黑体"])
    _doc.cached_pdf = os.path.join(tmp, "old2.pdf")
    check("只对 .docx 生效（.doc 不做这种修复）",
          gui.drop_stale_pdf_for_broken_fonts(_doc) is False and _doc.cached_pdf.endswith("old2.pdf"))
    check("_on_font_checked 与 _font_gate 都接上了作废旧缓存",
          _src.count("drop_stale_pdf_for_broken_fonts(") >= 3)

    # ⑫ selective 的行为级验收：只清"用到变更字体"那几个，其余 cached_pdf 一动不动，
    #    并且**一个 PDF 文件都不删**（删文件 = 预览失效，2026-11-11 现场）。
    print("⑫ selective 作废：只清引用、不删文件")
    _tabs = {}
    _hit = printer_config.PrintJob(file_path=docx, copies=1, page_count=1)
    _hit.cached_pdf = os.path.join(_SANDBOX, "hit.pdf")
    _hit.missing_fonts = ["华文琥珀"]
    _miss = printer_config.PrintJob(file_path=docx, copies=1, page_count=1)
    _miss.cached_pdf = os.path.join(_SANDBOX, "miss.pdf")
    _miss.missing_fonts = ["别的字体"]
    _tab = types.SimpleNamespace(jobs=[_hit, _miss])
    _tabs["1"] = _tab

    _sel = _Stub()
    _sel._config = types.SimpleNamespace(tabs=_tabs)
    _calls = {"purge": 0}
    _orig_epoch = font_check.check_epoch
    _orig_purge = font_check.purge_pdf_cache
    font_check.check_epoch = lambda *a, **k: {
        "fingerprint": "fp-x", "changed": True,
        "added_names": ["华文琥珀"], "removed_names": []}
    font_check.purge_pdf_cache = lambda *a, **k: (_calls.__setitem__("purge", _calls["purge"] + 1) or 0)
    try:
        _changed = _sel._font_sync_epoch(selective=True)
    finally:
        font_check.check_epoch = _orig_epoch
        font_check.purge_pdf_cache = _orig_purge
    check("selective 返回 True（确实变了）", _changed is True, str(_changed))
    check("selective 一次 purge_pdf_cache 都不调（绝不删 PDF 文件）",
          _calls["purge"] == 0, str(_calls))
    check("用到变更字体的文件：cached_pdf 被清空（下次按新字体重转）",
          _hit.cached_pdf == "", repr(_hit.cached_pdf))
    check("没用到变更字体的文件：cached_pdf 原样保留（预览照常可用）",
          _miss.cached_pdf.endswith("miss.pdf"), repr(_miss.cached_pdf))
    check("两个文件的 font_checked 都重置（下次打印前按新指纹重查）",
          _hit.font_checked is False and _miss.font_checked is False)

# ⑬ 转换前自动修字体名（2026-11-25 用户批准「行，那就处理」）：源文件不动，只修副本。
#    现场 eaf27bdc….docx 里 115 处 `w:eastAsia="黑体;黑体"`，Word 认不出 ⇒ 整篇回落宋体；
#    修成 `黑体` 再交给 Word 才按原设计渲染。这里只测 docx 字节层面的行为，不调 Word/COM。
print("⑬ 转换前自动修字体名（只改副本，源文件不动）")
try:
    import hashlib  # noqa: E402

    import converter  # noqa: E402
    _conv_ok = True
except Exception as _exc:  # noqa: BLE001 —— converter 顶层有惰性 COM，缺依赖时整段跳过
    _conv_ok = False
    print(f"  ⏭ import converter 失败，跳过：{_exc}")
if _conv_ok:
    def _sha(p: str) -> str:
        with open(p, "rb") as _f:
            return hashlib.sha256(_f.read()).hexdigest()

    _cdocx = os.path.join(tmp, "conv_broken.docx")
    _make_docx(_cdocx, ["宋体"], ["黑体;黑体", "宋体;宋体", "宋体"])
    _sha_before = _sha(_cdocx)
    _fixed, _nfix = converter._repair_docx_font_names(_cdocx)
    check("写成列表的名字被修（计数 ≥1）", _nfix >= 1, str(_nfix))
    check("返回的是新副本，不是源路径", bool(_fixed) and _fixed != _cdocx, str(_fixed))
    check("源文件一个字节都没变", _sha(_cdocx) == _sha_before)
    with zipfile.ZipFile(_fixed) as _z:
        _cxml = _z.read("word/document.xml").decode("utf-8", "replace")
        check("副本仍是能正常打开的 docx", _z.testzip() is None)
    check("副本里不再有「黑体;黑体」", "黑体;黑体" not in _cxml, _cxml[:300])
    check("副本里换成单名「黑体」", "黑体" in _cxml and "宋体;宋体" not in _cxml)
    # 没有分隔符的文件：原样返回、不产生临时文件
    _cplain = os.path.join(tmp, "conv_plain.docx")
    _make_docx(_cplain, ["宋体"], ["宋体"])
    _fp2, _n2 = converter._repair_docx_font_names(_cplain)
    check("没有坏名字 ⇒ 原样返回、计数 0", _fp2 == _cplain and _n2 == 0, f"{_fp2} / {_n2}")
    # _prepare_office_src 串起来：坏名 ⇒ 返回可直接交给转换器的临时副本
    _prep, _tmpp = converter._prepare_office_src(_cdocx)
    check("_prepare_office_src 返回修好的临时副本",
          bool(_tmpp) and _prep == _tmpp and _tmpp != _cdocx, f"{_prep} / {_tmpp}")
    with zipfile.ZipFile(_prep) as _z2:
        _pxml = _z2.read("word/document.xml").decode("utf-8", "replace")
    check("_prepare_office_src 的产物里已是单名", "黑体;黑体" not in _pxml)
    check("_prepare_office_src 同样不动源文件", _sha(_cdocx) == _sha_before)
    _prep2, _tmpp2 = converter._prepare_office_src(_cplain)
    check("没问题时 _prepare_office_src 原样返回、无临时文件",
          _prep2 == _cplain and _tmpp2 == "", f"{_prep2} / {_tmpp2}")
    for _p in (_fixed, _tmpp):
        try:
            os.remove(_p)
        except OSError:
            pass

print("")
if FAILED:
    print(f"❌ 失败 {len(FAILED)} 条 / 通过 {PASSED} 条")
    for f in FAILED:
        print(f"   - {f}")
    sys.exit(1)
print(f"✅ 全部通过（{PASSED} 条判据）")
sys.exit(0)
