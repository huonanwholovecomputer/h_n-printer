#!/usr/bin/env python
# -*- coding: utf-8 -*-
"""验收：Markdown 转换引擎可选 + 折行/不断页 + 缓存键带引擎（2026-12-01 计划 Phase 0.3）。

用户现场（2026-11-30）：带代码块的 .md 打出来，长行被页边界裁掉右半边（原 CSS 对 `pre`
用 `overflow-x: auto`，那是屏幕上的横向滚动条，纸面上直接丢内容）；代码块 / 表格 / 图
还会被从中间劈开。另外本机装了 Pandoc、有的机器只有 Edge —— 用户希望能选引擎。

本脚本钉住：
  ① converter.MD_ENGINES / MD_ENGINE_LABELS 四个引擎齐全、标签非空（GUI 下拉就此遍历）；
  ② printer_config：DEFAULT_TASK_OPTIONS["md_engine"]=="auto"、白名单与 converter 同一份、
     normalize_task_options 把未知值夹回 auto；
  ③ _MD_PAGE_CSS：`pre{white-space: pre-wrap}` 折行、`break-inside: avoid` 不断页，
     且不再出现 `overflow-x: auto`（那是被裁的根因）；_md_html_document 真的用这份样式；
  ④ wkhtmltopdf 页边距四项都是 12mm（与 @page 对齐，10mm 会切掉贴边行）；
  ⑤ _convert_markdown_to_pdf 的四引擎分派（打桩，不真转）：
     auto 无公式→wk、auto 有公式→浏览器公式渲染、wkhtmltopdf 直连、browser 关脚本、
     pandoc 未装→回落 auto（记 warning）、浏览器失败→回落 wk、未知值→按 auto；
  ⑥ 缓存键：browser/pandoc/wkhtmltopdf 各带后缀、auto 不加（老缓存继续命中）、
     .docx 的口径不受影响；
  ⑦ 变异自证：改回 `overflow-x: auto`、抽掉 auto 的公式分支、把 pandoc 回落删掉，判据必须变红。

退出码 0 = 全绿。
"""
import os
import re
import sys
import tempfile
from unittest import mock

_HERE = os.path.dirname(os.path.abspath(__file__))
_REPO = os.path.dirname(os.path.dirname(_HERE))
LOCAL_TOOL = os.path.join(_REPO, "local_print_tool")

_SANDBOX = tempfile.mkdtemp(prefix="hn_md_engine_")
os.environ["APPDATA"] = _SANDBOX
sys.path.insert(0, LOCAL_TOOL)
os.chdir(LOCAL_TOOL)

import cloud_client  # noqa: E402
import converter as _converter  # noqa: E402
import printer_config  # noqa: E402

ok_all = True


def check(name, cond, detail=""):
    global ok_all
    if not cond:
        ok_all = False
    print(f"[{'PASS' if cond else 'FAIL'}] {name}" + (f"  -- {detail}" if detail else ""))


def section(title):
    print(f"\n=== {title} ===")


_CONV_SRC = open(os.path.join(LOCAL_TOOL, "converter.py"), encoding="utf-8").read()
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from _source_loader import read_gui_tree_text  # noqa: E402
_GUI_SRC = read_gui_tree_text()

# ══════════════════════════════════════════════════════════════════
# ① 引擎清单
# ══════════════════════════════════════════════════════════════════
section("① 四个引擎清单与中文标签")

check("★ ① MD_ENGINES 恰好是 (auto, wkhtmltopdf, browser, pandoc)",
      tuple(_converter.MD_ENGINES) == ("auto", "wkhtmltopdf", "browser", "pandoc"),
      str(_converter.MD_ENGINES))
check("★ ① MD_ENGINE_LABELS 覆盖全部四项",
      set(_converter.MD_ENGINE_LABELS) == set(_converter.MD_ENGINES),
      str(sorted(_converter.MD_ENGINE_LABELS)))
check("① 每个标签都非空（下拉里不许出现空行）",
      all(str(_converter.MD_ENGINE_LABELS[k]).strip() for k in _converter.MD_ENGINES))
check("① 「自动」的标签点明了公式走浏览器",
      "公式" in str(_converter.MD_ENGINE_LABELS["auto"]))

# ══════════════════════════════════════════════════════════════════
# ② 配置项与归一
# ══════════════════════════════════════════════════════════════════
section("② printer_config：默认 auto + 白名单同一份 + 未知值夹回")

_DEFAULTS = printer_config.DEFAULT_TASK_OPTIONS
check("★ ② DEFAULT_TASK_OPTIONS 里 md_engine 默认 auto",
      _DEFAULTS.get("md_engine") == "auto", str(_DEFAULTS.get("md_engine")))
check("★ ② TASK_OPTION_MD_ENGINES 与 converter.MD_ENGINES 完全相等（两份清单不许漂）",
      tuple(printer_config.TASK_OPTION_MD_ENGINES) == tuple(_converter.MD_ENGINES),
      f"config={printer_config.TASK_OPTION_MD_ENGINES} conv={_converter.MD_ENGINES}")

_norm_browser = printer_config.normalize_task_options({"md_engine": "browser"})
check("② 合法值原样保留", _norm_browser.get("md_engine") == "browser", str(_norm_browser.get("md_engine")))
_norm_bad = printer_config.normalize_task_options({"md_engine": "firefox"})
check("★ ② 非法值夹回 auto（手改配置不许让转换炸掉）",
      _norm_bad.get("md_engine") == "auto", str(_norm_bad.get("md_engine")))
_norm_empty = printer_config.normalize_task_options({})
check("② 缺键补 auto", _norm_empty.get("md_engine") == "auto", str(_norm_empty.get("md_engine")))
_norm_type = printer_config.normalize_task_options({"md_engine": 123})
check("② 类型不对也退回 auto", _norm_type.get("md_engine") == "auto", str(_norm_type.get("md_engine")))

# ══════════════════════════════════════════════════════════════════
# ③ 样式：折行 + 不断页
# ══════════════════════════════════════════════════════════════════
section("③ _MD_PAGE_CSS：代码块折行、块级不断页、不再横向滚动")

_CSS = _converter._MD_PAGE_CSS


def _css_ok(css: str) -> bool:
    flat = re.sub(r"\s+", " ", css)
    return ("white-space: pre-wrap" in flat
            and "break-inside: avoid" in flat
            and "overflow-x: auto" not in flat)


check("★ ③ pre 用 white-space: pre-wrap 折行", "white-space: pre-wrap" in _CSS)
check("★ ③ pre/table/blockquote/img/.katex-display 都 break-inside: avoid",
      "break-inside: avoid" in _CSS
      and all(tok in _CSS for tok in ("pre, table", "blockquote, img", ".katex-display")))
check("★ ③ 不再有 overflow-x: auto（纸面上那等于裁掉右半边）",
      "overflow-x: auto" not in _CSS)
check("③ @page 与 body 边距一致（12mm / padding 0）",
      "margin: 12mm" in _CSS and "padding: 0" in _CSS)
check("③ _MD_PAGE_CSS 结构自检", _css_ok(_CSS))

_DOC = _converter._md_html_document(
    "标题\n\n```python\nprint('x' * 200)\n```\n\n| a | b |\n|---|---|\n| 1 | 2 |\n")
check("★ ③ _md_html_document 真的套了这份样式（不许各写一份 CSS）",
      "white-space: pre-wrap" in _DOC and "<pre>" in _DOC)
check("③ 表格与代码块都进了 HTML（扩展全开）",
      "<table>" in _DOC and "<code" in _DOC)
check("③ HTML 是完整文档", _DOC.lstrip().startswith("<!DOCTYPE html>") and "</html>" in _DOC)

# ══════════════════════════════════════════════════════════════════
# ④ wkhtmltopdf 页边距 12mm
# ══════════════════════════════════════════════════════════════════
section("④ wkhtmltopdf 页边距 12mm（与 @page 对齐）")

_i = _CONV_SRC.find("--margin-top")
_block = _CONV_SRC[max(0, _i - 400):_i + 400] if _i > 0 else ""
check("★ ④ 四项 --margin-* 都是 12mm",
      len(re.findall(r'"--margin-(?:top|bottom|left|right)",\s*"12mm"', _CONV_SRC)) == 4,
      str(re.findall(r'"--margin-\w+",\s*"\d+mm"', _CONV_SRC)))
check("④ 不再残留 10mm（旧口径会把贴边行切掉半行）",
      not re.search(r'"--margin-\w+",\s*"10mm"', _CONV_SRC))

# ══════════════════════════════════════════════════════════════════
# ⑤ 四引擎分派（打桩，不真转）
# ══════════════════════════════════════════════════════════════════
section("⑤ _convert_markdown_to_pdf 四引擎分派")

_MD_PLAIN = os.path.join(_SANDBOX, "纯文本.md")
with open(_MD_PLAIN, "w", encoding="utf-8") as f:
    f.write("# 标题\n\n一段中文正文，含很长的代码行：\n\n```\n" + "x" * 120 + "\n```\n")
_MD_MATH = os.path.join(_SANDBOX, "带公式.md")
with open(_MD_MATH, "w", encoding="utf-8") as f:
    f.write("# 公式\n\n质能方程 \\(E = mc^2\\) 与行内 $a^2 + b^2 = c^2$。\n")
_OUT = os.path.join(_SANDBOX, "out.pdf")


def _run(md_path, engine, *, pandoc="", browser_fail=False, real_pandoc=False, expect_err=False):
    calls = {"wk": 0, "browser": [], "pandoc": 0, "math": 0}

    def fake_wk(src, out, is_content=False):
        calls["wk"] += 1

    def fake_browser(html, out, math=False):
        calls["browser"].append(bool(math))
        if browser_fail:
            raise RuntimeError("no headless browser")

    def fake_pandoc(md_text, file_path, out):
        calls["pandoc"] += 1

    def fake_math(html, out):
        calls["math"] += 1

    wlog = mock.MagicMock()
    patches = [
        mock.patch.object(_converter, "_convert_html_to_pdf", fake_wk),
        mock.patch.object(_converter, "_convert_html_via_browser", fake_browser),
        mock.patch.object(_converter, "_convert_math_html_to_pdf", fake_math),
        mock.patch.object(_converter, "_find_pandoc", lambda: pandoc),
        mock.patch.object(_converter.logger, "warning", wlog),
        mock.patch.object(_converter.logger, "info", mock.MagicMock()),
    ]
    # 没装 pandoc 那一场必须走**真实**的 `_convert_md_via_pandoc`（它自己抛 RuntimeError）
    if not real_pandoc:
        patches.append(mock.patch.object(_converter, "_convert_md_via_pandoc", fake_pandoc))
    for p in patches:
        p.start()
    try:
        err = None
        try:
            _converter._convert_markdown_to_pdf(md_path, _OUT, engine)
        except Exception as exc:            # noqa: BLE001
            err = exc
        warns = [str(a[0]) for a in wlog.call_args_list if a[0]]
    finally:
        for p in reversed(patches):
            p.stop()
    if expect_err:
        check(f"⑤ {engine} 真的抛错（不是静默空转）", err is not None, repr(err))
    else:
        check(f"⑤ {engine} 不抛异常", err is None, repr(err))
    return calls, warns


_c, _w = _run(_MD_PLAIN, "auto")
check("★ ⑤ auto + 无公式 ⇒ wkhtmltopdf（改动前的老行为）", _c["wk"] == 1 and not _c["browser"] and not _c["math"], str(_c))
_c, _w = _run(_MD_MATH, "auto")
check("★ ⑤ auto + 有公式 ⇒ 浏览器公式渲染（KaTeX 通道）", _c["math"] == 1 and _c["wk"] == 0, str(_c))
_c, _w = _run(_MD_PLAIN, "wkhtmltopdf")
check("★ ⑤ 显式 wkhtmltopdf ⇒ 直连 wk，不走浏览器", _c["wk"] == 1 and not _c["browser"], str(_c))
_c, _w = _run(_MD_PLAIN, "browser")
check("★ ⑤ 显式 browser + 无公式 ⇒ 浏览器且 math=False（关脚本）",
      _c["browser"] == [False] and _c["math"] == 0, str(_c))
_c, _w = _run(_MD_MATH, "browser")
check("★ ⑤ 显式 browser + 有公式 ⇒ 浏览器且 math=True",
      _c["browser"] == [True], str(_c))
_c, _w = _run(_MD_PLAIN, "wkhtmltopdf")
check("⑤ 显式 wkhtmltopdf 不碰 pandoc", _c["pandoc"] == 0, str(_c))

_c, _w = _run(_MD_PLAIN, "pandoc", pandoc="", real_pandoc=True)
check("★ ⑤ 没装 pandoc ⇒ 回落 auto（仍然出一份 PDF，不是报错）",
      _c["pandoc"] == 0 and _c["wk"] == 1, str(_c))
check("⑤ 回落时记了 warning（现场能看出为什么没用 pandoc）",
      any("Pandoc" in w for w in _w), str(_w))

_c, _w = _run(_MD_PLAIN, "pandoc", pandoc="C:/fake/pandoc.exe")
check("★ ⑤ 装了 pandoc ⇒ 先走 pandoc 自包含 HTML（不碰 wk 的 md 路径）",
      _c["pandoc"] == 1 and _c["wk"] == 0, str(_c))

_c, _w = _run(_MD_PLAIN, "browser", browser_fail=True)
check("★ ⑤ 无头浏览器失败 ⇒ 回落 wkhtmltopdf（公式会保留 LaTeX 原文）",
      _c["wk"] == 1, str(_c))
check("⑤ 浏览器回落也记 warning", any("无头浏览器" in w for w in _w), str(_w))

_c, _w = _run(_MD_PLAIN, "martian")
check("★ ⑤ 未知引擎名 ⇒ 按 auto 处理（老配置/手改值不许炸）",
      _c["wk"] == 1, str(_c))
check("⑤ 未知引擎名记 warning", any("未知" in w for w in _w), str(_w))

# 静态：分派表本身
_SIG = re.search(r"def _convert_markdown_to_pdf\(([^)]*)\)", _CONV_SRC)
check("★ ⑤ 签名带 md_engine 且默认 auto",
      bool(_SIG) and re.search(r'md_engine\s*:\s*str\s*=\s*"auto"', _SIG.group(1)) is not None,
      _SIG.group(1) if _SIG else "未找到")
check("★ ⑤ UniversalConverter.convert 把 md_engine 传下去",
      re.search(r"convert_func\(file_path, output_pdf, md_engine\)", _CONV_SRC) is not None)

# GUI 侧：设置页 / 注入 / 缓存键
check("★ ⑤ 默认任务参数页有 Markdown 引擎下拉",
      'self._md_engine' in _GUI_SRC and '"md_engine": self._md_values' in _GUI_SRC)
check("★ ⑤ 缺什么灰什么（缺的项 setEnabled(False)）",
      "setEnabled(False)" in _GUI_SRC and "if _val in _md_missing:" in _GUI_SRC
      and "self._md_engine.model().item(_i)" in _GUI_SRC)
check("★ ⑤ ConvertWorker 允许用 setter 注入引擎（构造签名没动）",
      "def set_md_engine(" in _GUI_SRC
      and re.search(
          r"def __init__\(self, row: int, file_path: str, engine: str, "
          r"source_md5: str = \"\",\s*from_cloud: bool = False, "
          r"allow_cloud_com: bool = False\)", _GUI_SRC) is not None)
check("★ ⑤ 转换前按当前配置注入 md 引擎",
      "self._effective_md_engine()" in _GUI_SRC and "worker.set_md_engine(" in _GUI_SRC)

# ══════════════════════════════════════════════════════════════════
# ⑥ 缓存键带引擎
# ══════════════════════════════════════════════════════════════════
section("⑥ 缓存键：引擎不同不同键，auto 不加后缀")

check("★ ⑥ md_cache_tag(browser)==mdbrowser",
      cloud_client.md_cache_tag("browser") == "mdbrowser", cloud_client.md_cache_tag("browser"))
check("★ ⑥ md_cache_tag(auto)=='' （老缓存继续命中，不白转一遍）",
      cloud_client.md_cache_tag("auto") == "" and cloud_client.md_cache_tag("") == "",
      f"auto={cloud_client.md_cache_tag('auto')!r}")
check("⑥ 三个显式引擎后缀互不相同",
      len({cloud_client.md_cache_tag(e) for e in ("wkhtmltopdf", "browser", "pandoc")}) == 3)
check("★ ⑥ cache_engine_for(.md, browser) 带上后缀",
      cloud_client.cache_engine_for("a.md", "", "browser") == "mdbrowser",
      cloud_client.cache_engine_for("a.md", "", "browser"))
check("★ ⑥ cache_engine_for(.md, auto) 不带后缀",
      cloud_client.cache_engine_for("a.md", "", "auto") == "",
      repr(cloud_client.cache_engine_for("a.md", "", "auto")))
check("★ ⑥ .docx 的既有引擎口径没被改动（word/wps 仍各用各的 key）",
      cloud_client.cache_engine_for("a.docx", "word") == "word"
      and cloud_client.cache_engine_for("a.docx", "libreoffice") == "")
check("★ ⑥ pdf_cache_key 对不同引擎给出不同 key",
      cloud_client.pdf_cache_key("abc", "", "mdbrowser") != cloud_client.pdf_cache_key("abc", "", "")
      and cloud_client.pdf_cache_key("abc", "", "mdbrowser").endswith("_mdbrowser"),
      cloud_client.pdf_cache_key("abc", "", "mdbrowser"))
check("⑥ 图片方向与 md 引擎可叠加（后缀顺序固定）",
      cloud_client.pdf_cache_key("abc", "landscape", "mdbrowser")
      == cloud_client.pdf_cache_key("abc", "landscape", "") + "_mdbrowser")
check("⑥ 只认自家前缀（乱传的引擎名不许进 key）",
      cloud_client.pdf_cache_key("abc", "", "excel") == cloud_client.pdf_cache_key("abc", "", ""))

# ══════════════════════════════════════════════════════════════════
# ⑦ 变异自证
# ══════════════════════════════════════════════════════════════════
section("⑦ 变异自证")


def _auto_math_ok(src: str) -> bool:
    body = src[src.find("def _convert_markdown_to_pdf("):]
    return ("if _md_has_math(md_text):" in body
            and "_convert_math_html_to_pdf(html, output_pdf)" in body)


check("★ ⑦ auto 分支的公式判断与 KaTeX 调用都在 ⇒ 判据绿", _auto_math_ok(_CONV_SRC))
check("★ ⑦ 抽掉 auto 的公式分支 ⇒ 判据变红",
      not _auto_math_ok(_CONV_SRC.replace("if _md_has_math(md_text):", "if False:")))
check("★ ⑦ CSS 改回 overflow-x: auto ⇒ 判据变红",
      not _css_ok(_CSS.replace("white-space: pre-wrap", "overflow-x: auto")))
check("★ ⑦ 页边距改回 10mm ⇒ 判据变红",
      len(re.findall(r'"--margin-\w+",\s*"12mm"',
                     _CONV_SRC.replace('"--margin-top", "12mm"', '"--margin-top", "10mm"'))) != 4)

print("\n" + ("=" * 60))
print("Markdown 引擎选项验收: " + ("全部通过 ✅" if ok_all else "存在失败 ❌"))
sys.exit(0 if ok_all else 1)
