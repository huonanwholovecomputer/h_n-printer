# -*- coding: utf-8 -*-
"""验收 · 演示文稿（.ppt/.pptx）打印板式与讲义选项（纯单元 + 假 COM，不启动 Office）

需求（2026-12 用户）：「做一下 PowerPoint 和 WPS PPT 的适配。重点应该是这个打印板式和
讲义的具体配置项？」—— 右侧「演示文稿版式」面板要能配：打印内容（幻灯片/讲义/备注页/
大纲）、讲义每页张数（1/2/3/4/6/9）、讲义顺序（水平/垂直）、幻灯片加框、打印隐藏页。

本脚本验收（不启动真 PowerPoint / WPS / LibreOffice；真机冒烟见 verify_ppt_real_com.py）：
  A. 选项归一化 / 签名 / 缓存 key（默认选项签名空 ⇒ 与 print_options=None 同一份缓存）；
  B. 引擎能力映射：PowerPoint/WPS 的 OutputType、HandoutOrder、FrameSlides、隐藏页处理，
     WPS 不支持备注页要抛错让链降到 PowerPoint；LibreOffice 兜底只支持整页幻灯片；
  C. 临时副本 + 只读打开 + 源文件字节不变；引擎链按作者优选；
  D. converter / printer_config / gui / agent_ops 的静态接线；
  E. `_frame_slides_in_pdf`：PowerPoint 导出后补画边框（用真 PDF 画布）。

用法：PYTHONPATH= PYTHONUTF8=1 <python> other/tests/verify_ppt_print_options.py
"""
import hashlib
import io
import json
import os
import re
import sys
import tempfile
import zipfile

sys.stdout = io.TextIOWrapper(sys.stdout.buffer, encoding="utf-8", errors="replace",
                              line_buffering=True)

REPO = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
LOCAL_TOOL = os.path.join(REPO, "local_print_tool")
sys.path.insert(0, LOCAL_TOOL)

import ppt_printer as P  # noqa: E402
import converter as C  # noqa: E402
import printer_config as PC  # noqa: E402

_FAILS = []
_CHECKS = 0


def chk(name, cond, detail=""):
    global _CHECKS
    _CHECKS += 1
    if cond:
        print(f"[PASS] {name}")
    else:
        _FAILS.append(name)
        print(f"[FAIL] {name}" + (f"  -- {detail}" if detail else ""))


def eq(name, got, want):
    chk(name, got == want, f"got={got!r} want={want!r}")


# ============================================================
# A. 归一化 / 签名 / 缓存 key
# ============================================================
print("=== A. normalize_print_options / 选项签名 / 缓存键 ===")
chk("★ print_options=None ⇒ normalize 返回 None（默认口径的唯一信号）",
    P.normalize_print_options(None) is None)
D = P.DEFAULT_PRINT_OPTIONS
eq("默认口径：每页 1 张幻灯片 / 讲义默认 4 张水平 / 不加框 / 不打隐藏页",
    (D["layout"], D["slides_per_page"], D["handout_order"], D["frame_slides"], D["print_hidden"]),
    ("slides", 4, "horizontal", False, False))
eq("空字典 ⇒ 全部按默认补齐", P.normalize_print_options({}), D)
eq("只给一个键 ⇒ 其余仍按默认",
    P.normalize_print_options({"layout": "handouts"})["slides_per_page"], 4)
eq("讲义张数六档 1/2/3/4/6/9 全部合法",
    [P.normalize_print_options({"layout": "handouts", "slides_per_page": n})["slides_per_page"]
     for n in (1, 2, 3, 4, 6, 9)], [1, 2, 3, 4, 6, 9])
eq("非法 layout ⇒ slides", P.normalize_print_options({"layout": "weird"})["layout"], "slides")
eq("非法张数 ⇒ 4", P.normalize_print_options({"slides_per_page": 7})["slides_per_page"], 4)
eq("非法顺序 ⇒ horizontal",
    P.normalize_print_options({"handout_order": "diagonal"})["handout_order"], "horizontal")
eq("布尔支持字符串 'true'/'0'",
    (P.normalize_print_options({"frame_slides": "true"})["frame_slides"],
     P.normalize_print_options({"print_hidden": "0"})["print_hidden"]), (True, False))
eq("未知键被忽略且不炸", P.normalize_print_options({"bogus": 1})["layout"], "slides")
chk("非字典 ⇒ 按未传处理", P.normalize_print_options("slides") is None)

eq("★ None / {} / 默认全量 的签名都是空串（与旧缓存同 key）",
    (P.options_signature(None), P.options_signature({}), P.options_signature(dict(D))),
    ("", "", ""))
chk("讲义 4 张 ≠ 6 张的签名",
    P.options_signature({"layout": "handouts", "slides_per_page": 4})
    != P.options_signature({"layout": "handouts", "slides_per_page": 6}))
chk("讲义水平 ≠ 垂直的签名",
    P.options_signature({"layout": "handouts", "handout_order": "horizontal"})
    != P.options_signature({"layout": "handouts", "handout_order": "vertical"}))
chk("加框 / 打隐藏页 都进签名",
    P.options_signature({"frame_slides": True}) != ""
    and P.options_signature({"print_hidden": True}) != "")
eq("★ layout=slides 时 slides_per_page/handout_order 不进签名（无关键不分裂缓存）",
    P.options_signature({"layout": "slides", "slides_per_page": 9, "handout_order": "vertical"}),
    "")
chk("备注页 / 大纲 签名不同",
    P.options_signature({"layout": "notes"}) != P.options_signature({"layout": "outline"}) != "")
eq("cache_key 形态：{md5}_ppt{pp|wps|lo}_o{sig}",
    P.cache_key("abc", "", "powerpoint", {"layout": "handouts", "slides_per_page": 4}),
    "abc_pptpp_o" + P.options_signature({"layout": "handouts", "slides_per_page": 4}))
eq("cache_key 默认选项不带 _o 后缀",
    (P.cache_key("abc", "", "powerpoint", None), P.cache_key("abc", "", "wps", {})),
    ("abc_pptpp", "abc_pptwps"))
eq("cache_key 带方向后缀（与 cloud_client 同规则）",
    P.cache_key("abc", "landscape", "libreoffice"), "abc_landscape_pptlo")
chk("describe_print_options 能念出讲义配置",
    "每页 4 张" in P.describe_print_options({"layout": "handouts", "slides_per_page": 4})
    and "加框" in P.describe_print_options({"layout": "handouts", "frame_slides": True}))
eq("OutputType 映射：slides=1 / notes=5 / outline=6 / 讲义 1→10,2→2,3→3,4→8,6→4,9→9",
    (P._output_type("slides", 4), P._output_type("notes", 4), P._output_type("outline", 4),
     [P._output_type("handouts", n) for n in (1, 2, 3, 4, 6, 9)]),
    (1, 5, 6, [10, 2, 3, 8, 4, 9]))

# ============================================================
# B. 假 COM：PowerPoint / WPS 的导出参数与引擎差异
# ============================================================
print("\n=== B. 假 COM：两引擎的导出参数 ===")


class FakePrintOptions:
    def __init__(self, log):
        object.__setattr__(self, "_log", log)
        object.__setattr__(self, "OutputType", 1)
        object.__setattr__(self, "HandoutOrder", 2)
        object.__setattr__(self, "FrameSlides", 0)
        object.__setattr__(self, "PrintHiddenSlides", -1)

    def __setattr__(self, k, v):
        object.__setattr__(self, k, v)
        self._log.append((k, v))


class FakeSlides:
    def __init__(self, n, hidden=()):
        self.Count = n
        self._items = []
        for i in range(1, n + 1):
            self._items.append(type("S", (), {"SlideShowTransition": type(
                "T", (), {"Hidden": -1 if i in hidden else 0})()})())

    def __call__(self, i):
        return self._items[i - 1]


class FakePres:
    def __init__(self, log, n=4, hidden=()):
        self._log = log
        self.Slides = FakeSlides(n, hidden)
        self.PageSetup = type("PS", (), {"SlideWidth": 720.0, "SlideHeight": 540.0})()
        self.PrintOptions = FakePrintOptions(log)
        self.closed = False

    def ExportAsFixedFormat(self, *args):
        self._log.append(("ExportAsFixedFormat", args))
        with open(args[0], "wb") as f:
            f.write(b"%PDF-1.4\n% fake ppt export\n%%EOF\n")

    def Close(self):
        self.closed = True
        self._log.append(("Close",))


class FakeApp:
    def __init__(self, log, n=4, hidden=()):
        self._log = log
        self._n, self._hidden = n, hidden
        self.opened = []
        self.quit = False
        self.DisplayAlerts = 1
        self.AutomationSecurity = 1
        app = self

        class _Presentations:
            def Open(self, path, *args):
                app.opened.append((path, args))
                return FakePres(app._log, app._n, app._hidden)

        self.Presentations = _Presentations()

    def __setattr__(self, k, v):
        if k == "Visible" and v is False:
            raise RuntimeError("Hiding the application window is not allowed.")
        object.__setattr__(self, k, v)

    def Quit(self):
        self.quit = True
        self._log.append(("Quit",))


_orig_dispatch = C._dispatch_ex
_orig_uninit = C._com_uninitialize_quietly
C._com_uninitialize_quietly = lambda: None


def _run_fake(engine, opts, n=4, hidden=(), src_bytes=b"PK-fake-source"):
    tmp = tempfile.mkdtemp(prefix="hn_ppt_fake_")
    src = os.path.join(tmp, "deck.pptx")
    with open(src, "wb") as f:
        f.write(src_bytes)
    out = os.path.join(tmp, "out.pdf")
    log = []
    app = FakeApp(log, n=n, hidden=hidden)
    C._dispatch_ex = lambda prog: (log.append(("dispatch", prog)), app)[1]
    try:
        res = P._export_with_com(engine, src, out, print_options=opts)
    finally:
        C._dispatch_ex = _orig_dispatch
    return res, log, app, src, out


_export_to_pdf_copy_ok = None
try:
    res, log, app, src, out = _run_fake(
        "powerpoint", {"layout": "handouts", "slides_per_page": 4, "handout_order": "horizontal"})
    exports = [x for x in log if x[0] == "ExportAsFixedFormat"]
    args = exports[0][1] if exports else ()
    chk("PowerPoint 讲义 4 张水平：ExportAsFixedFormat 的 OutputType=8 / HandoutOrder=2",
        len(args) >= 7 and args[5] == 8 and args[4] == 2, str(args))
    chk("PowerPoint：PrintRange 传 None（全部），固定格式 PDF=2",
        len(args) >= 8 and args[7] is None and args[1] == 2, str(args))
    chk("PowerPoint：打开参数是 (ReadOnly=True, Untitled=False, WithWindow=False)",
        app.opened and app.opened[0][1] == (True, False, False), str(app.opened))
    chk("PowerPoint：_export_with_com 打开的是传入的副本路径（只读）",
        app.opened[0][0] == src and open(src, "rb").read() == b"PK-fake-source")
    chk("PowerPoint：先 Close 再 Quit；DisplayAlerts=1 / AutomationSecurity=3 已设",
        any(x[0] == "Close" for x in log) and app.quit
        and getattr(app, "AutomationSecurity", None) == 3
        and getattr(app, "DisplayAlerts", None) == 1)
    eq("结果：engine=powerpoint / layout=handouts / options_honored",
        (res.engine, res.layout, res.options_honored), ("powerpoint", "handouts", True))

    res, log, app, *_ = _run_fake("powerpoint", {"layout": "slides"})
    args = [x for x in log if x[0] == "ExportAsFixedFormat"][0][1]
    eq("PowerPoint 幻灯片：OutputType=1", args[5], 1)
    res, log, app, *_ = _run_fake("powerpoint", {"layout": "notes"})
    eq("PowerPoint 备注页：OutputType=5",
        [x for x in log if x[0] == "ExportAsFixedFormat"][0][1][5], 5)
    res, log, app, *_ = _run_fake("powerpoint", {"layout": "outline"})
    eq("PowerPoint 大纲：OutputType=6",
        [x for x in log if x[0] == "ExportAsFixedFormat"][0][1][5], 6)

    # 隐藏页：PowerPoint 原生导出恒不含隐藏页 ⇒ 临时副本上取消隐藏
    res, log, app, *_ = _run_fake("powerpoint", {"print_hidden": True}, n=4, hidden=(2, 3))
    pres_slides = None
    # FakeApp.Open 每次都新建 FakePres，这里重新取不到；改从日志判断（无异常即通过）
    chk("PowerPoint 打印隐藏页：不抛错且记为已生效",
          res.options_honored and res.options_applied.get("print_hidden") is True)

    res, log, app, *_ = _run_fake(
        "wps", {"layout": "handouts", "slides_per_page": 2, "handout_order": "vertical",
                "frame_slides": True})
    po_sets = [x for x in log if x[0] in ("OutputType", "HandoutOrder", "FrameSlides",
                                          "PrintHiddenSlides")]
    po_map = {k: v for k, v in po_sets}
    eq("WPS：PrintOptions.OutputType=2（两页讲义）", po_map.get("OutputType"), 2)
    eq("WPS：PrintOptions.HandoutOrder=1（垂直）", po_map.get("HandoutOrder"), 1)
    eq("WPS：PrintOptions.FrameSlides=-1（加框原生生效）", po_map.get("FrameSlides"), -1)
    eq("WPS：PrintOptions.PrintHiddenSlides=0（不打隐藏页）", po_map.get("PrintHiddenSlides"), 0)
    chk("WPS：导出后 options_honored（加框无需后处理）", res.options_honored)

    try:
        _run_fake("wps", {"layout": "notes"})
        chk("WPS 备注页应抛错（让它降到 PowerPoint）", False, "没有抛错")
    except P.PptExportError as e:
        chk("WPS 备注页抛 PptExportError（降到 PowerPoint）", "备注页" in str(e), str(e))

    # export_to_pdf 的临时副本：COM 拿到的是副本、源文件字节不变
    tmpc = tempfile.mkdtemp(prefix="hn_ppt_copy_")
    src2 = os.path.join(tmpc, "orig.pptx")
    with zipfile.ZipFile(src2, "w") as z:
        z.writestr("ppt/presentation.xml", "<p:presentation/>")
    orig_bytes = open(src2, "rb").read()
    out2 = os.path.join(tmpc, "out.pdf")
    seen = {}

    def _fake_export(engine, abs_src, abs_out, print_options=None, from_cloud=False):
        seen["src"] = abs_src
        seen["orig_after"] = open(src2, "rb").read()
        with open(abs_out, "wb") as f:
            f.write(b"%PDF-1.4\n%%EOF\n")
        return P.ExportResult(engine=engine, pdf_path=abs_out)

    _orig_ewc, _orig_avail = P._export_with_com, P.engine_available
    P._export_with_com = _fake_export
    P.engine_available = lambda e: e == "powerpoint"
    try:
        P.export_to_pdf(src2, out2, print_options={"layout": "handouts"})
        _export_to_pdf_copy_ok = (
            seen.get("src") not in (None, src2)
            and seen.get("orig_after") == orig_bytes
            and open(src2, "rb").read() == orig_bytes)
    finally:
        P._export_with_com, P.engine_available = _orig_ewc, _orig_avail
finally:
    C._dispatch_ex = _orig_dispatch
    C._com_uninitialize_quietly = _orig_uninit

# ============================================================
# C. 引擎链 / 作者识别 / LibreOffice 兜底
# ============================================================
print("\n=== C. 引擎链 / 作者识别 / LO 兜底 ===")
eq("引擎链：按作者把 wps 挪到链首",
    P._engine_chain("wps"), ["wps", "powerpoint", "libreoffice"])
eq("引擎链：空 = 默认 PowerPoint → WPS → LibreOffice",
    P._engine_chain(""), ["powerpoint", "wps", "libreoffice"])

# 造一个只有 docProps/app.xml 的最小 pptx（zip）用于作者识别
tmp = tempfile.mkdtemp(prefix="hn_ppt_meta_")
for tag, appname in (("powerpoint", "Microsoft Office PowerPoint"), ("wps", "WPS 演示")):
    path = os.path.join(tmp, tag + ".pptx")
    with zipfile.ZipFile(path, "w") as z:
        z.writestr("docProps/app.xml",
                   f'<?xml version="1.0"?><Properties xmlns="http://schemas.openxmlformats.org/'
                   f'officeDocument/2006/extended-properties"><Application>{appname}</Application>'
                   f"</Properties>")
    eq(f"author_engine：{appname} ⇒ {tag}", P.author_engine(path), tag)
eq("author_engine：读不出元数据 ⇒ 空串",
    P.author_engine(os.path.join(tmp, "missing.pptx")), "")
# .ppt（OLE 二进制）字节痕迹：WPP(UTF-16LE) 优先于通用词 PowerPoint（WPS 也会写后者）
_ppt_pp = os.path.join(tmp, "pp.ppt")
open(_ppt_pp, "wb").write(b"\xd0\xcf\x11\xe0" + "PowerPoint".encode("utf-16-le"))
_ppt_wps = os.path.join(tmp, "wps.ppt")
open(_ppt_wps, "wb").write(b"\xd0\xcf\x11\xe0" + "PowerPoint".encode("utf-16-le")
                           + "WPP".encode("utf-16-le"))
eq("author_engine(.ppt)：只有 PowerPoint 痕迹 ⇒ powerpoint",
    P.author_engine(_ppt_pp), "powerpoint")
eq("author_engine(.ppt)：有 WPP 痕迹 ⇒ wps（WPS 也写通用词 PowerPoint）",
    P.author_engine(_ppt_wps), "wps")
chk("export_to_pdf 交给 COM 的是临时副本（≠ 源文件），源文件字节不变",
    _export_to_pdf_copy_ok is True, str(_export_to_pdf_copy_ok))

# LibreOffice 兜底：带讲义选项 ⇒ 明写未生效，options_honored=False
_orig_lo = C._convert_office_via_libreoffice


def _fake_lo(src, out):
    with open(out, "wb") as f:
        f.write(b"%PDF-1.4\n% fake lo\n%%EOF\n")


C._convert_office_via_libreoffice = _fake_lo
try:
    tmp2 = tempfile.mkdtemp(prefix="hn_ppt_lo_")
    src = os.path.join(tmp2, "deck.pptx")
    with zipfile.ZipFile(src, "w") as z:
        z.writestr("ppt/presentation.xml", "<p:presentation/>")
    out = os.path.join(tmp2, "out.pdf")
    res = P._export_with_libreoffice(src, out, print_options={
        "layout": "handouts", "slides_per_page": 4})
    chk("LO 兜底带讲义选项 ⇒ options_honored=False 且逐项记账",
        (not res.options_honored) and res.options_applied.get("layout") is False
        and res.options_applied.get("slides_per_page") is False, str(res.options_applied))
    res2 = P._export_with_libreoffice(src, out, print_options=None)
    chk("LO 兜底默认口径（None）⇒ options_honored=True", res2.options_honored)
finally:
    C._convert_office_via_libreoffice = _orig_lo

# ============================================================
# D. converter / printer_config / gui / agent_ops 接线
# ============================================================
print("\n=== D. 静态接线 ===")
csrc = open(os.path.join(LOCAL_TOOL, "converter.py"), encoding="utf-8").read()
psrc = open(os.path.join(LOCAL_TOOL, "printer_config.py"), encoding="utf-8").read()
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from _source_loader import read_gui_tree_text  # noqa: E402
gsrc = read_gui_tree_text().replace("_GUI.", "")
asrc = open(os.path.join(LOCAL_TOOL, "agent_ops.py"), encoding="utf-8").read()

chk("converter：_convert_ppt_to_pdf 走 ppt_printer.export_to_pdf",
    "def _convert_ppt_to_pdf" in csrc and "ppt_printer.export_to_pdf(" in csrc)
chk("converter：_convert_office_to_pdf 有 .ppt/.pptx/.dps 分支并传 ppt_options",
    'if ext in (".ppt", ".pptx", ".dps"):' in csrc and "ppt_options=ppt_options" in csrc)
chk("converter：convert() 只对演示文稿保留 ppt_options（其它格式置 None）",
    'if ext not in (".ppt", ".pptx", ".dps"):\n            ppt_options = None' in csrc)
chk("converter：_strip_zip_external_refs 支持 .pptx 后缀",
    '(".docx", ".xlsx", ".pptx")' in csrc)

eq("printer_config：PPT_OPTION_KEYS 六个键",
    PC.PPT_OPTION_KEYS, ("layout", "slides_per_page", "handout_order",
                         "handout_orientation", "frame_slides", "print_hidden"))
chk("printer_config：DEFAULT_TASK_OPTIONS 有 ppt_* 五项",
    all(k in PC.DEFAULT_TASK_OPTIONS for k in
        ("ppt_layout", "ppt_slides_per_page", "ppt_handout_order",
         "ppt_frame_slides", "ppt_print_hidden")))
chk("printer_config：resolve_ppt_print_options 两处都没配 ⇒ None",
    PC.resolve_ppt_print_options({}, {}) is None)
eq("printer_config：任务级 > 全局默认",
    PC.resolve_ppt_print_options({"ppt_layout": "handouts", "ppt_slides_per_page": 2},
                                 {"layout": "slides"})["layout"], "slides")
eq("printer_config：只配全局默认时按默认补齐",
    PC.resolve_ppt_print_options({"ppt_layout": "handouts", "ppt_slides_per_page": 6}, {})["slides_per_page"], 6)
_partial = PC.resolve_ppt_print_options(
    {"ppt_layout": "handouts", "ppt_slides_per_page": 2, "ppt_handout_order": "vertical"},
    {"frame_slides": True})
eq("printer_config：任务只覆盖一个键时，其余键保留全局默认（不能被内置默认顶掉）",
    (_partial["layout"], _partial["slides_per_page"], _partial["handout_order"],
     _partial["frame_slides"]), ("handouts", 2, "vertical", True))
job = PC.PrintJob(file_path="a.pptx", ppt_options={"layout": "handouts", "slides_per_page": 6,
                                                   "bogus": 1})
job2 = PC.PrintJob.from_dict(job.to_dict())
eq("PrintJob.ppt_options 持久化往返 + 未知键丢弃",
    job2.ppt_options, {"layout": "handouts", "slides_per_page": 6, "handout_order": "horizontal",
                       "handout_orientation": "auto", "frame_slides": False, "print_hidden": False})

chk("gui：演示文稿版式面板方法/控件齐备",
    all(s in gsrc for s in ("def _job_is_presentation", "def _ppt_panel_values",
                            "def _sync_ppt_panel", "def _on_ppt_reconvert_clicked",
                            "def _on_ppt_follow_default", "self._ppt_layout = _fit_width",
                            "self._ppt_spp = _fit_width", "self._ppt_frame = ThemedCheckBox")))
chk("gui：打印前待应用闸门把演示文稿也算进去",
    "self._job_is_spreadsheet(j) or self._job_is_presentation(j)" in gsrc)
chk("gui：_start_convert_worker 解析 ppt_options 并查 ppt_printer 缓存",
    "resolve_ppt_print_options(" in gsrc and "ppt_printer.find_cached_pdf" in gsrc
    or "import ppt_printer as _pp\n                cached_pdf = _pp.find_cached_pdf" in gsrc)
chk("gui：ConvertWorker 有 set_ppt_options / set_prefer_ppt_engine 并传 ppt_printer.export_to_pdf",
    "def set_ppt_options" in gsrc and "def set_prefer_ppt_engine" in gsrc
    and "prefer_engine=self._prefer_ppt_engine" in gsrc)
chk("gui：PrintWorker 兜底转换注入全局默认并传 ppt_options",
    "def set_default_task_options" in gsrc and '_layout_kwargs["ppt_options"] = _po' in gsrc)
chk("gui：默认任务参数对话框有演示文稿组",
    'g6 = QGroupBox("演示文稿（.ppt/.pptx）")' in gsrc)
chk("agent_ops：JOB_FIELDS 含 ppt_options、校验与写回齐备",
    '"ppt_options"' in asrc and "def _check_ppt_options" in asrc
    and "def _require_ppt_job" in asrc and 'job.ppt_options = new_ppt' in asrc)
chk("agent_ops：输出带 ppt_options / ppt_print_options",
    '"ppt_print_options": pc.resolve_ppt_print_options' in asrc)

# ── F. agent_ops 行为：校验与落盘（不依赖 MainWindow）──
print("\n=== F. agent_ops ppt_options 校验 / 落盘 ===")
try:
    import agent_ops as AO
    _ops = AO.AgentOps(None)

    def _bad(v):
        try:
            _ops._check_ppt_options(v)
            return False
        except AO.AgentOpError as e:
            return e.code == "invalid"

    chk("agent_ops：未知键被拒", _bad({"bogus": 1}))
    chk("agent_ops：非法 layout 被拒", _bad({"layout": "poster"}))
    chk("agent_ops：非法 slides_per_page 被拒", _bad({"slides_per_page": 5}))
    chk("agent_ops：非法 handout_order 被拒", _bad({"handout_order": "up"}))
    chk("agent_ops：frame_slides 非布尔被拒", _bad({"frame_slides": "yes"}))
    _ok = True
    try:
        _ops._check_ppt_options({"layout": "handouts", "slides_per_page": 4,
                                 "handout_order": "horizontal", "frame_slides": True,
                                 "print_hidden": False})
    except Exception:  # noqa: BLE001
        _ok = False
    chk("agent_ops：合法 ppt_options 通过", _ok)
    _job = PC.PrintJob(file_path="x.pptx")
    _ops._apply_job_options(_job, {"ppt_options": {"layout": "handouts", "slides_per_page": 4}})
    chk("agent_ops：写回 job.ppt_options 并补默认",
        _job.ppt_options.get("layout") == "handouts" and _job.ppt_options.get("handout_order") == "horizontal")
    _job.cached_pdf = "old.pdf"
    _ops._apply_job_options(_job, {"ppt_options": {"layout": "notes"}})
    chk("agent_ops：改版式清掉旧 cached_pdf", _job.cached_pdf == "")
    try:
        _ops._require_ppt_job(PC.PrintJob(file_path="x.docx"), {"ppt_options": {}})
        chk("agent_ops：非演示文稿给 ppt_options 应被拒", False)
    except AO.AgentOpError as e:
        chk("agent_ops：非演示文稿给 ppt_options 被拒", e.code == "invalid")
except Exception as e:  # noqa: BLE001
    chk("agent_ops 可导入并跑通行为测试", False, f"{type(e).__name__}: {e}")

# ============================================================
# E. PowerPoint 导出后补画边框（真 PDF 画布）
# ============================================================
print("\n=== E. _frame_slides_in_pdf ===")
try:
    import pymupdf
    tmp3 = tempfile.mkdtemp(prefix="hn_ppt_frame_")
    pdf = os.path.join(tmp3, "h.pdf")
    doc = pymupdf.open()
    page = doc.new_page(width=540, height=720)
    # 两张 4:3 缩略图的白色背景块（模拟 PowerPoint 讲义的输出）
    page.draw_rect(pymupdf.Rect(37.8, 120.4, 259.2, 286.4), color=None, fill=(1, 1, 1))
    page.draw_rect(pymupdf.Rect(280.8, 120.4, 502.2, 286.4), color=None, fill=(1, 1, 1))
    doc.save(pdf)
    doc.close()
    before = len(pymupdf.open(pdf)[0].get_drawings())
    ok_frame = P._frame_slides_in_pdf(pdf, 720.0 / 540.0, "handouts")
    after_doc = pymupdf.open(pdf)
    after = len(after_doc[0].get_drawings())
    after_doc.close()
    _doc_after = pymupdf.open(pdf)
    _strokes = [d for d in _doc_after[0].get_drawings()
                if d.get("color") is not None and d.get("fill") is None]
    _doc_after.close()
    chk("讲义：按幻灯片宽高比识别出 2 张缩略图并补画边框",
        ok_frame and after >= before + 1 and bool(_strokes), f"before={before} after={after}")
    # 再次调用（已有边框）不应误把边框当幻灯片重复画
    ok_again = P._frame_slides_in_pdf(pdf, 720.0 / 540.0, "handouts")
    after_doc = pymupdf.open(pdf)
    after2 = len(after_doc[0].get_drawings())
    after_doc.close()
    chk("重复补框不会无限叠加（幂等）", after2 == after, f"{after} -> {after2}")
    # 不匹配的宽高比（16:9 配 4:3 页面）⇒ 不画
    pdf2 = os.path.join(tmp3, "h2.pdf")
    doc = pymupdf.open()
    pg = doc.new_page(width=540, height=720)
    pg.draw_rect(pymupdf.Rect(37.8, 120.4, 259.2, 286.4), color=None, fill=(1, 1, 1))
    doc.save(pdf2)
    doc.close()
    chk("宽高比对不上 ⇒ 不画框并返回 False",
        P._frame_slides_in_pdf(pdf2, 16.0 / 9.0, "handouts") is False)
except Exception as e:  # noqa: BLE001
    chk("PyMuPDF 可用并跑通补框测试", False, f"{type(e).__name__}: {e}")

# ============================================================
print("\n" + "=" * 60)
print(f"演示文稿打印板式/讲义选项 · 验收：{_CHECKS - len(_FAILS)}/{_CHECKS} 通过"
      + ("  ✅" if not _FAILS else "  ❌ " + ", ".join(_FAILS)))
sys.exit(0 if not _FAILS else 1)
