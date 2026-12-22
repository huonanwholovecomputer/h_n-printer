# -*- coding: utf-8 -*-
"""验收 · 本地 .wps（WPS Office 老格式）走 WPS COM 转 PDF

2026-12-15 现场：顾客发来 `1.wps`（WPS 自己的 OLE 复合文档格式），本工具原来只收
.doc/.docx，.wps 被静默挡在 allowed_types 外。实测 WPS COM `Documents.Open` 可直接打开
.wps 并 `ExportAsFixedFormat(17)` 导出合法 PDF（LibreOffice 也能读，作为兜底）。

本脚本覆盖（离线、不拉起 COM）：
  1. `COM_OFFICE_EXTS` / `UniversalConverter` / `_read_office_last_editor` 对 .wps 的判定；
  2. 转换链：本地 .wps 首选 WPS、**不调用 Word**；WPS 失败/产物无效 ⇒ 直接 LibreOffice；
     云端来源仍强制 LibreOffice（S1-04 不变量）；
  3. 缓存引擎后缀（`.wps` 与 .doc/.docx 同样按引擎隔离）；
  4. 源码接线：GUI allowed_types / 粘贴 / 文件对话框 / 引擎列 / 拖入 worker，以及
     agent_ops.ALLOWED_EXTS 与 GUI 保持一致。
"""
import os
import sys
import tempfile

sys.stdout.reconfigure(encoding="utf-8", errors="replace")
sys.stderr.reconfigure(encoding="utf-8", errors="replace")

REPO = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
LOCAL_TOOL = os.path.join(REPO, "local_print_tool")
sys.path.insert(0, LOCAL_TOOL)
os.chdir(LOCAL_TOOL)

import converter as cv  # noqa: E402
from cloud_client import cache_engine_for  # noqa: E402
import agent_ops  # noqa: E402

ok_all = True


def check(name, cond, detail=""):
    global ok_all
    if not cond:
        ok_all = False
    print(f"[{'PASS' if cond else 'FAIL'}] {name}" + (f"  -- {detail}" if detail else ""))


TMP = tempfile.mkdtemp(prefix="wps_native_")
WPS = os.path.join(TMP, "报告.wps")
with open(WPS, "wb") as f:
    f.write(b"\xd0\xcf\x11\xe0" + b"\x00" * 64)

# ─────────────────────────────────────────────────────────────
print("=== 1. 格式注册与作者识别 ===")
check(".wps 在 COM_OFFICE_EXTS 里", ".wps" in cv.COM_OFFICE_EXTS, str(cv.COM_OFFICE_EXTS))
check("UniversalConverter 注册了 .wps",
      cv.UniversalConverter().CONVERSION_MAP.get(".wps") is cv._convert_office_to_pdf)
check("_read_office_last_editor(.wps) == 'wps'",
      cv._read_office_last_editor(WPS) == "wps", repr(cv._read_office_last_editor(WPS)))
_was_sandbox = cv.office_sandbox_enabled()
cv.set_office_sandbox(True)
try:
    _sb_local = cv.should_sandbox(WPS, from_cloud=False)
    _sb_cloud = cv.should_sandbox(WPS, from_cloud=True)
finally:
    cv.set_office_sandbox(_was_sandbox)
check(".wps 本地文件进 COM 沙箱判定（与 .doc/.docx 同一道闸门）",
      _sb_local is True and _sb_cloud is False, f"local={_sb_local} cloud={_sb_cloud}")

# ─────────────────────────────────────────────────────────────
print("\n=== 2. 转换链：WPS 优先、跳过 Word、失败降级 LibreOffice ===")

_SEQ = [0]


def _run_chain(src, *, wps=None, lo=None, from_cloud=False, allow_cloud_com=False):
    prev = (cv._detect_word, cv._detect_wps, cv._find_libreoffice,
            cv._convert_via_word_com, cv._convert_via_wps_com,
            cv._convert_office_via_libreoffice)
    calls = []

    def _rec(name, fn):
        def _inner(f, o):
            calls.append(name)
            return fn(f, o)
        return _inner

    cv._detect_word = lambda: True
    cv._detect_wps = lambda: True
    cv._find_libreoffice = lambda: "fake-soffice"
    cv._convert_via_word_com = _rec("word", lambda f, o: open(o, "wb").write(b"%PDF-1.4 word"))
    cv._convert_via_wps_com = _rec("wps", wps or (lambda f, o: open(o, "wb").write(b"%PDF-1.4 wps")))
    cv._convert_office_via_libreoffice = _rec(
        "libreoffice", lo or (lambda f, o: open(o, "wb").write(b"%PDF-1.4 lo")))
    _SEQ[0] += 1
    out = os.path.join(TMP, "out_%d.pdf" % _SEQ[0])
    open(out, "wb").close()
    try:
        cv._convert_office_to_pdf(src, out, from_cloud=from_cloud,
                                  allow_cloud_com=allow_cloud_com)
        body = open(out, "rb").read() if os.path.isfile(out) else b""
    finally:
        (cv._detect_word, cv._detect_wps, cv._find_libreoffice,
         cv._convert_via_word_com, cv._convert_via_wps_com,
         cv._convert_office_via_libreoffice) = prev
    return calls, body


calls, body = _run_chain(WPS)
check("★ 本地 .wps 只调 WPS 且产物是 WPS 写的 PDF",
      calls == ["wps"] and body.startswith(b"%PDF-1.4 wps"), f"{calls} / {body[:20]!r}")

calls, body = _run_chain(WPS, wps=lambda f, o: None)
check("★ WPS 静默成功（0 字节）⇒ 直接降级 LibreOffice，不尝试 Word",
      calls == ["wps", "libreoffice"] and body.startswith(b"%PDF-1.4 lo"),
      f"{calls} / {body[:20]!r}")


def _boom(f, o):
    raise RuntimeError("模拟 WPS 失败")


calls, body = _run_chain(WPS, wps=_boom)
check("★ WPS 抛异常 ⇒ 直接降级 LibreOffice，不尝试 Word",
      calls == ["wps", "libreoffice"] and body.startswith(b"%PDF-1.4 lo"),
      f"{calls} / {body[:20]!r}")

calls, body = _run_chain(WPS, from_cloud=True)
check("★ 云端来源 .wps 仍强制 LibreOffice（S1-04）",
      calls == ["libreoffice"] and body.startswith(b"%PDF-1.4 lo"),
      f"{calls} / {body[:20]!r}")

calls, body = _run_chain(WPS, from_cloud=True, allow_cloud_com=True)
check("★ 管理员上传的云端 .wps 允许 WPS COM（阀门放行）",
      calls == ["wps"] and body.startswith(b"%PDF-1.4 wps"),
      f"{calls} / {body[:20]!r}")

# ─────────────────────────────────────────────────────────────
print("\n=== 3. 缓存按引擎隔离 ===")
check(".wps + wps ⇒ 带 _ewps 后缀", cache_engine_for(".wps", "wps") == "wps")
check(".wps + word ⇒ 带 _eword 后缀", cache_engine_for("D:/x/a.WPS", "word") == "word")
check(".wps + libreoffice ⇒ 无后缀（与 .doc/.docx 同口径）",
      cache_engine_for(".wps", "libreoffice") == "")

# ─────────────────────────────────────────────────────────────
print("\n=== 4. GUI / agent_ops 源码接线 ===")
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from _source_loader import read_gui_tree_text  # noqa: E402
_gui = read_gui_tree_text()

_start = _gui.index("def _add_files_to_table(")
# 取完整的 allowed_types 集合字面量
_seg2 = _gui[_gui.index("allowed_types = {", _start):]
_seg2 = _seg2[:_seg2.index("}") + 1]
check("GUI allowed_types 收 .wps", '".wps"' in _seg2, _seg2.replace("\n", " "))
import re  # noqa: E402
_gui_exts = set(re.findall(r'"(\.[a-z0-9]+)"', _seg2))
check("agent_ops.ALLOWED_EXTS 与 GUI allowed_types 集合完全相同",
      _gui_exts == agent_ops.ALLOWED_EXTS,
      f"only_gui={sorted(_gui_exts - agent_ops.ALLOWED_EXTS)} "
      f"only_ops={sorted(agent_ops.ALLOWED_EXTS - _gui_exts)}")
check("粘贴白名单（两处）都收 .wps",
      _gui.count('".pdf", ".doc", ".docx", ".wps", ".rtf", ".xls", ".xlsx", ".et"') >= 2)
check("文件对话框过滤器收 *.wps",
      "*.pdf *.doc *.docx *.wps *.rtf *.xls *.xlsx *.et" in _gui
      and "*.doc *.docx *.wps *.rtf);;" in _gui)
check("引擎列/可选引擎判定收 .wps（3 处）",
      _gui.count('ext in (".doc", ".docx", ".wps", ".rtf")') >= 5,
      str(_gui.count('ext in (".doc", ".docx", ".wps", ".rtf")')))
check("_resolve_engine 对 .wps 返回 job.engine（而非写死 libreoffice）",
      'if ext not in (".doc", ".docx", ".wps", ".rtf"):' in _gui)
check("_format_engine_label(.wps) 显示 WPS",
      'if ext == ".wps":\n        return "WPS"' in _gui)
check("拖入 worker 的引擎探测收 .wps",
      'if ext in (".doc", ".docx", ".wps", ".rtf") and get_available_engines is not None:' in _gui)

print("\n" + ("=" * 60))
print("结果：" + ("全部通过" if ok_all else "存在失败项"))
sys.exit(0 if ok_all else 1)
