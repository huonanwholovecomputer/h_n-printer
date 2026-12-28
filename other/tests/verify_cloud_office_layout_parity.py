# -*- coding: utf-8 -*-
"""验收 · 云端 Office 页数分析与打印兜底使用同一份生效版式（Y14 回归）

问题：管理员上传（allow_cloud_com=True）的 .xlsx / .pptx 在页数分析时只调
`converter.convert(...)`，没带 print_options / ppt_options；打印兜底转换却先
`resolve_xlsx_print_options` / `resolve_ppt_print_options` 再传。分析按 COM 默认
（活动表 / 每页 1 张），打印按用户默认版式（整簿 / 讲义 4 张）⇒ 计费页数与出纸不一致。

本脚本用假 converter 截获实际参数，钉住管理员上传场景下 xlsx / pptx 各一例：
  ① 共享解析 `resolve_office_layout_options` 的返回值；
  ② 页数分析 `_analyze_and_report_page_count` 传给 converter 的版式 == 打印兜底；
  ③ 打印兜底 `PrintWorker.run`（未命中缓存）传给 converter 的版式 == 分析；
  ④ 分析侧对 xlsx / pptx 不走纯 MD5 通用缓存（PPT 既有隔离不破，xlsx 同口径跳过）；
  ⑤ GUI 启动/修改默认任务参数时把同一份 default_task_options 注入 CloudClient。

用法：python other/tests/verify_cloud_office_layout_parity.py（exit 0 = 全绿）
"""
import io
import os
import sys
import tempfile

sys.stdout = io.TextIOWrapper(sys.stdout.buffer, encoding="utf-8", errors="replace",
                              line_buffering=True)

REPO = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
LOCAL_TOOL = os.path.join(REPO, "local_print_tool")
_SANDBOX = tempfile.mkdtemp(prefix="hn_office_layout_parity_")
os.environ["APPDATA"] = _SANDBOX
os.environ.setdefault("QT_QPA_PLATFORM", "offscreen")
sys.path.insert(0, LOCAL_TOOL)
os.chdir(LOCAL_TOOL)

from PySide6.QtWidgets import QApplication  # noqa: E402

_app = QApplication.instance() or QApplication([])

import fitz  # noqa: E402
import cloud_client as cc  # noqa: E402
import converter  # noqa: E402
import gui  # noqa: E402
import printer_config as pc  # noqa: E402

ok_all = True


def check(name, cond, detail=""):
    global ok_all
    if not cond:
        ok_all = False
    print(f"[{'PASS' if cond else 'FAIL'}] {name}"
          + (f"  -- {detail}" if detail else ""))


# 只在「全局默认任务参数」里显式配过版式键，且带非版式噪声键验证过滤。
DEFAULTS = {
    "paper": "A3",
    "orientation": "landscape",
    "margin_left_cm": 2.5,
    "margin_top_cm": 1.5,
    "print_range": "workbook",
    "ppt_layout": "handouts",
    "ppt_slides_per_page": 6,
    "ppt_handout_order": "vertical",
    "duplex": "off",          # 非版式噪声：不应进 print_options / ppt_options
    "dpi": 300,
}
EXPECT_XLSX = pc.resolve_xlsx_print_options(DEFAULTS, {})
EXPECT_PPT = pc.resolve_ppt_print_options(DEFAULTS, {})


def make_pdf(pages=2):
    path = tempfile.mktemp(suffix=".pdf", dir=_SANDBOX)
    doc = fitz.open()
    for _ in range(pages):
        doc.new_page()
    doc.save(path)
    doc.close()
    return path


class FakeConverter:
    """记录 convert() 收到的参数，并返回一份真 PDF 供页数读取。"""

    def __init__(self):
        self.calls = []

    def convert(self, file_path, **kwargs):
        self.calls.append((file_path, dict(kwargs)))
        return make_pdf(2)


def check_layout(label, ext, got):
    """断言 converter 收到的版式 == 打印兜底/分析共享解析的期望值。"""
    if ext in (".xls", ".xlsx", ".et"):
        check(f"{label}：converter 收到 print_options == 全局默认解析结果",
              got.get("print_options") == EXPECT_XLSX,
              f"got={got.get('print_options')} want={EXPECT_XLSX}")
        check(f"{label}：没有误传 ppt_options", "ppt_options" not in got, str(got))
    else:
        check(f"{label}：converter 收到 ppt_options == 全局默认解析结果",
              got.get("ppt_options") == EXPECT_PPT,
              f"got={got.get('ppt_options')} want={EXPECT_PPT}")
        check(f"{label}：没有误传 print_options", "print_options" not in got, str(got))
    check(f"{label}：管理员上传放行 COM（allow_cloud_com=True）",
          got.get("allow_cloud_com") is True, str(got.get("allow_cloud_com")))
    check(f"{label}：from_cloud=True（云端来源不漂移）",
          got.get("from_cloud") is True, str(got.get("from_cloud")))


# ============================================================
# 1) 共享解析函数
# ============================================================
print("=== 1) resolve_office_layout_options ===")
_xo, _po = pc.resolve_office_layout_options(".xlsx", DEFAULTS, {}, {})
check("★ xlsx → print_options 完整一份，ppt_options=None",
      _xo == EXPECT_XLSX and _po is None, f"xo={_xo} po={_po}")
_xo2, _po2 = pc.resolve_office_layout_options("deck.pptx", DEFAULTS, {}, {})
check("★ pptx → ppt_options 完整一份，print_options=None",
      _xo2 is None and _po2 == EXPECT_PPT, f"xo={_xo2} po={_po2}")
_xo3, _po3 = pc.resolve_office_layout_options(".docx", DEFAULTS, {}, {})
check("docx 不解析版式（None, None）", _xo3 is None and _po3 is None)
check("默认版式里不含非版式噪声键（duplex/dpi）",
      "duplex" not in EXPECT_XLSX and "dpi" not in EXPECT_XLSX
      and "duplex" not in EXPECT_PPT and "dpi" not in EXPECT_PPT)


# ============================================================
# 2) 页数分析：管理员上传 xlsx / pptx
# ============================================================
print("\n=== 2) 页数分析：管理员上传 Office ===")


class _FakeResp:
    headers = {}

    def raise_for_status(self):
        pass

    def iter_content(self, chunk_size=65536):
        yield b"fake-office-bytes"


for ext, fname in ((".xlsx", "book.xlsx"), (".pptx", "deck.pptx")):
    fake = FakeConverter()
    orig_get_converter = converter.get_converter
    orig_http_get = cc.http_requests.get
    converter.get_converter = lambda _f=fake: _f
    cc.http_requests.get = lambda *a, **k: _FakeResp()
    client = cc.CloudClient(api_url="", ws_url="", token="",
                            client_id=f"layout-parity-{ext[1:]}",
                            default_task_options=DEFAULTS)
    _cache_calls = []
    client._get_cached_pdf = (
        lambda *a, **k: (_cache_calls.append((a, k)) or (None, None)))
    reports = []
    client._report_page_count = lambda *a, **k: reports.append((a, k))
    try:
        client._analyze_and_report_page_count(
            "fid_" + ext[1:], "http://127.0.0.1:9/never", fname,
            source_md5="a" * 32, allow_cloud_com=True)
    finally:
        converter.get_converter = orig_get_converter
        cc.http_requests.get = orig_http_get
    check(f"[{ext}] 分析确实调用 converter.convert 一次",
          len(fake.calls) == 1, str(len(fake.calls)))
    if fake.calls:
        check_layout(f"分析 {ext}", ext, fake.calls[0][1])
    check(f"[{ext}] 分析按真实 PDF 回报 2 页",
          len(reports) == 1 and reports[0][0][2] == 2,
          str(reports))
    check(f"[{ext}] 分析跳过纯 MD5 通用缓存（走带版式签名的口径）",
          _cache_calls == [], str(_cache_calls))
    check(f"[{ext}] CloudClient 持有注入的默认任务参数",
          client.default_task_options == DEFAULTS)


# ============================================================
# 3) 打印兜底：未命中缓存时从任务/全局默认解析
# ============================================================
print("\n=== 3) 打印兜底：PrintWorker.run ===")
for ext, fname in ((".xlsx", "book.xlsx"), (".pptx", "deck.pptx")):
    src = os.path.join(_SANDBOX, "src_" + ext[1:] + ext)
    with open(src, "wb") as f:
        f.write(b"fake-office-source")
    job = pc.PrintJob(
        file_path=src, copies=1, duplex="off", duplex_mode="long-edge",
        page_count=1, display_name=fname, from_cloud=True,
        uploader_is_admin=True, task_id=88001)
    worker = gui.PrintWorker(
        jobs=[job], printer_name="Fake Print", duplex_mode="long-edge",
        keep_temp_pdf=False, render_dpi=200, blank_split_interactive=False)
    worker.set_default_task_options(DEFAULTS)
    fake = FakeConverter()
    _grouped = []
    worker._print_grouped = (
        lambda recs, o, t: (_grouped.append(len(recs)) or (o, t, len(recs), 0)))
    orig_get_converter = gui.get_converter
    gui.get_converter = lambda _f=fake: _f
    try:
        worker.run()
    finally:
        gui.get_converter = orig_get_converter
    check(f"[{ext}] 打印兜底确实调用 converter.convert 一次",
          len(fake.calls) == 1, str(len(fake.calls)))
    if fake.calls:
        check_layout(f"打印兜底 {ext}", ext, fake.calls[0][1])
    check(f"[{ext}] 转换成功后进入正常打印分组",
          _grouped == [1], str(_grouped))


# ============================================================
# 4) 静态接线：同一份默认参数注入 CloudClient / 配置变更同步
# ============================================================
print("\n=== 4) 静态接线 ===")
cc_src = open(os.path.join(LOCAL_TOOL, "cloud_client.py"), encoding="utf-8").read()
pw_src = open(os.path.join(LOCAL_TOOL, "ui", "workers", "print_worker.py"),
              encoding="utf-8").read()
sync_src = open(os.path.join(LOCAL_TOOL, "ui", "mixins", "cloud_sync_mixin.py"),
                encoding="utf-8").read()
opts_src = open(os.path.join(LOCAL_TOOL, "ui", "mixins", "manual_duplex_mixin.py"),
                encoding="utf-8").read()
check("printer_config 提供共享解析 resolve_office_layout_options",
      "def resolve_office_layout_options" in open(
          os.path.join(LOCAL_TOOL, "printer_config.py"), encoding="utf-8").read())
check("打印兜底调用共享解析并保留 _layout_kwargs 透传",
      "resolve_office_layout_options(" in pw_src
      and '_layout_kwargs["ppt_options"] = _po' in pw_src)
check("云端分析调用共享解析并把版式 kwargs 传给 converter.convert",
      "resolve_office_layout_options(" in cc_src
      and "_LayoutAwareConverter" in cc_src)
check("台账/分析对 xlsx/pptx 都跳过纯 MD5 通用缓存",
      "_PPT_PDF_EXTS" in cc_src and "_XLSX_PDF_EXTS" in cc_src
      and "if not _ppt_ext and not _xlsx_ext:" in cc_src
      and "if _ppt_ext or _xlsx_ext:" in cc_src)
check("GUI 创建 CloudClient 时注入同一份 default_task_options",
      "default_task_options=self._config.default_task_options" in sync_src)
check("默认任务参数保存后同步到 CloudClient",
      "set_default_task_options(" in opts_src)

print("\n" + ("=" * 60))
print("全部通过" if ok_all else "有失败项")
sys.exit(0 if ok_all else 1)
