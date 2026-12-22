# -*- coding: utf-8 -*-
"""验收 · 本地 .csv / .et / .rtf 支持 + 模板格式（.wpt/.dot/.ett/.xlt）明确不收

2026-12-15 用户问：WPS 另存为里的 .wpt/.dot/.rtf/.et/.ett/.xlt 以及 csv 要不要支持。
结论：
  · `.csv`：converter 早就有 reportlab 转换、云端/移动端也收，只有本地 GUI 白名单漏了 ⇒ 补上；
  · `.et`（WPS 表格老格式，OLE；Excel 打不开，WPS 表格 COM 实测可直接打开并导出 PDF）⇒ 本地支持，
    固定 WPS 表格 → LibreOffice、跳过 Excel；
  · `.rtf`（通用富文本）⇒ 本地作为 Word 一族支持（按作者程序 Word/WPS，云端强制 LibreOffice）；
  · `.wpt/.dot/.ett/.xlt` 是**模板**（常常只是空壳/占位），不是给人直接打印的成品文档 ⇒ 不收。

本脚本离线运行（不拉起 COM）：
  1. converter 注册表 / 作者程序判定 / 引擎链（.rtf 本地 Word 优先；.et 表格 WPS 优先且跳过 Excel；
     云端来源仍强制 LibreOffice）；
  2. 真实 CSV → PDF（reportlab）；
  3. 缓存引擎隔离（.rtf）与表格页面设置（.et）；
  4. GUI / agent_ops 白名单、过滤器、表格分支、模板格式不在白名单。
"""
import os
import re
import sys
import tempfile

sys.stdout.reconfigure(encoding="utf-8", errors="replace")
sys.stderr.reconfigure(encoding="utf-8", errors="replace")

REPO = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
LOCAL_TOOL = os.path.join(REPO, "local_print_tool")
sys.path.insert(0, LOCAL_TOOL)
os.chdir(LOCAL_TOOL)

import converter as cv  # noqa: E402
import xlsx_printer as xp  # noqa: E402
import printer_config as pc  # noqa: E402
import agent_ops  # noqa: E402
from cloud_client import cache_engine_for  # noqa: E402

ok_all = True


def check(name, cond, detail=""):
    global ok_all
    if not cond:
        ok_all = False
    print(f"[{'PASS' if cond else 'FAIL'}] {name}" + (f"  -- {detail}" if detail else ""))


TMP = tempfile.mkdtemp(prefix="extra_office_")


def _make(name: str, payload: bytes = b"x") -> str:
    p = os.path.join(TMP, name)
    with open(p, "wb") as f:
        f.write(payload)
    return p


OLE = b"\xd0\xcf\x11\xe0\xa1\xb1\x1a\xe1" + b"\x00" * 64

# ─────────────────────────────────────────────────────────────
print("=== 1. 格式注册与作者程序 ===")
_cmap = cv.UniversalConverter().CONVERSION_MAP
check(".csv 走 CSV 转换", _cmap.get(".csv") is cv._convert_csv_to_pdf)
check(".et 走 Office 分支（表格引擎）", _cmap.get(".et") is cv._convert_office_to_pdf)
check(".rtf 走 Office 分支（Word 一族）", _cmap.get(".rtf") is cv._convert_office_to_pdf)
check(".rtf 在 COM_OFFICE_EXTS 里", ".rtf" in cv.COM_OFFICE_EXTS, str(cv.COM_OFFICE_EXTS))
check(".et 在 xlsx_printer.XLSX_EXTS 里", ".et" in xp.XLSX_EXTS, str(xp.XLSX_EXTS))
_et = _make("a.et", OLE)
_rtf = _make("a.rtf", b"{\\rtf1 hello}")
check("_read_office_last_editor(.et) == 'wps'",
      cv._read_office_last_editor(_et) == "wps", repr(cv._read_office_last_editor(_et)))
check("表格页面设置覆盖 .et",
      pc.page_setup_applies("a.et") is True and pc.page_setup_applies("a.xlsx") is True)
check("xlsx_printer.validate_xlsx 接受 OLE 的 .et",
      (xp.validate_xlsx(_et) is None))

# ─────────────────────────────────────────────────────────────
print("\n=== 2. 表格引擎链：.et 固定 WPS → LibreOffice（跳过 Excel），云端强制 LO ===")

_prev_xp = (xp.engine_available, xp._export_with_com, xp._export_with_libreoffice)


def _run_et_export(*, from_cloud=False, allow_cloud_com=False, wps_fail=False):
    calls = []

    def _fake_com(eng, src, out, **kw):
        calls.append(eng)
        if eng == "wps" and wps_fail:
            raise RuntimeError("模拟 WPS 表格失败")
        with open(out, "wb") as f:
            f.write(b"%PDF-1.4 " + eng.encode())
        return xp.ExportResult(engine=eng, pdf_path=out)

    def _fake_lo(src, out, **kw):
        calls.append("libreoffice")
        with open(out, "wb") as f:
            f.write(b"%PDF-1.4 lo")
        return xp.ExportResult(engine="libreoffice", pdf_path=out, fallback=True)

    xp.engine_available = lambda e: True
    xp._export_with_com = _fake_com
    xp._export_with_libreoffice = _fake_lo
    out = os.path.join(TMP, "et_out_%d.pdf" % (len(calls) + os.getpid() % 100000))
    try:
        res = xp.export_to_pdf(_et, out, from_cloud=from_cloud,
                               allow_cloud_com=allow_cloud_com)
        return calls, res.engine, open(out, "rb").read()[:20]
    finally:
        (xp.engine_available, xp._export_with_com, xp._export_with_libreoffice) = _prev_xp


_calls, _eng, _head = _run_et_export()
check("★ .et 本地只调 WPS 表格（不尝试 Excel）",
      _calls == ["wps"] and _head.startswith(b"%PDF-1.4 wps"), f"{_calls} / {_head!r}")
_calls, _eng, _head = _run_et_export(wps_fail=True)
check("★ .et 的 WPS 失败 ⇒ 直接降级 LibreOffice（不尝试 Excel）",
      _calls == ["wps", "libreoffice"] and _head.startswith(b"%PDF-1.4 lo"),
      f"{_calls} / {_head!r}")
_calls, _eng, _head = _run_et_export(from_cloud=True)
check("★ 云端来源 .et 仍强制 LibreOffice",
      _calls == ["libreoffice"] and _head.startswith(b"%PDF-1.4 lo"), f"{_calls} / {_head!r}")
_calls, _eng, _head = _run_et_export(from_cloud=True, allow_cloud_com=True)
check("★ 管理员上传的云端 .et 允许 WPS 表格 COM（阀门放行）",
      _calls == ["wps"] and _head.startswith(b"%PDF-1.4 wps"), f"{_calls} / {_head!r}")

# ─────────────────────────────────────────────────────────────
print("\n=== 3. .rtf 引擎链：本地 Word 优先、云端强制 LO ===")


def _run_rtf(*, word_ok=True, from_cloud=False, allow_cloud_com=False):
    prev = (cv._detect_word, cv._detect_wps, cv._find_libreoffice,
            cv._convert_via_word_com, cv._convert_via_wps_com,
            cv._convert_office_via_libreoffice)
    calls = []

    def _rec(name, fn):
        def _inner(f, o):
            calls.append(name)
            return fn(f, o)
        return _inner

    def _word(f, o):
        if not word_ok:
            raise RuntimeError("模拟 Word 失败")
        open(o, "wb").write(b"%PDF-1.4 word")

    cv._detect_word = lambda: True
    cv._detect_wps = lambda: True
    cv._find_libreoffice = lambda: "fake-soffice"
    cv._convert_via_word_com = _rec("word", _word)
    cv._convert_via_wps_com = _rec("wps", lambda f, o: open(o, "wb").write(b"%PDF-1.4 wps"))
    cv._convert_office_via_libreoffice = _rec(
        "libreoffice", lambda f, o: open(o, "wb").write(b"%PDF-1.4 lo"))
    out = os.path.join(TMP, "rtf_out_%d.pdf" % (len(calls) + os.getpid() % 100000))
    open(out, "wb").close()
    try:
        cv._convert_office_to_pdf(_rtf, out, from_cloud=from_cloud,
                                  allow_cloud_com=allow_cloud_com)
        body = open(out, "rb").read()
    finally:
        (cv._detect_word, cv._detect_wps, cv._find_libreoffice,
         cv._convert_via_word_com, cv._convert_via_wps_com,
         cv._convert_office_via_libreoffice) = prev
    return calls, body


_calls, _body = _run_rtf()
check("★ 本地 .rtf 首选 Word", _calls == ["word"] and _body.startswith(b"%PDF-1.4 word"),
      f"{_calls} / {_body[:20]!r}")
_calls, _body = _run_rtf(word_ok=False)
check("★ .rtf 的 Word 失败 ⇒ 降级 WPS", _calls == ["word", "wps"],
      f"{_calls} / {_body[:20]!r}")
_calls, _body = _run_rtf(from_cloud=True)
check("★ 云端来源 .rtf 仍强制 LibreOffice", _calls == ["libreoffice"],
      f"{_calls} / {_body[:20]!r}")
_calls, _body = _run_rtf(from_cloud=True, allow_cloud_com=True)
check("★ 管理员上传的云端 .rtf 允许 Word COM（阀门放行）",
      _calls == ["word"] and _body.startswith(b"%PDF-1.4 word"),
      f"{_calls} / {_body[:20]!r}")

# ─────────────────────────────────────────────────────────────
print("\n=== 4. CSV 真实转换 ===")
_csv = _make("数据.csv", "姓名,数量,备注\n张三,3,第一行\n李四,5,第二行\n王五,8,第三行\n".encode("utf-8-sig"))
_csv_out = os.path.join(TMP, "csv_out.pdf")
cv._convert_csv_to_pdf(_csv, _csv_out)
_csv_body = open(_csv_out, "rb").read()
check("★ CSV 经 reportlab 生成合法 PDF",
      len(_csv_body) > 1000 and _csv_body[:5] == b"%PDF-", f"{len(_csv_body)} bytes")

# ─────────────────────────────────────────────────────────────
print("\n=== 5. 缓存引擎隔离 ===")
check(".rtf + wps ⇒ 带 _ewps", cache_engine_for(".rtf", "wps") == "wps")
check(".rtf + libreoffice ⇒ 无后缀", cache_engine_for(".rtf", "libreoffice") == "")
check(".wps / .doc 既有口径不变",
      cache_engine_for(".wps", "wps") == "wps" and cache_engine_for(".doc", "word") == "word")

# ─────────────────────────────────────────────────────────────
print("\n=== 6. GUI / agent_ops 白名单与接线 ===")
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from _source_loader import read_gui_tree_text  # noqa: E402
_gui = read_gui_tree_text()
_start = _gui.index("def _add_files_to_table(")
_seg2 = _gui[_gui.index("allowed_types = {", _start):]
_seg2 = _seg2[:_seg2.index("}") + 1]
_gui_exts = set(re.findall(r'"(\.[a-z0-9]+)"', _seg2))
check("GUI allowed_types 收 .csv / .et / .rtf",
      {".csv", ".et", ".rtf"} <= _gui_exts, str(sorted({".csv", ".et", ".rtf"} - _gui_exts)))
check("GUI 不收模板格式 .wpt/.dot/.ett/.xlt",
      not ({".wpt", ".dot", ".ett", ".xlt"} & _gui_exts),
      str(sorted({".wpt", ".dot", ".ett", ".xlt"} & _gui_exts)))
check("agent_ops.ALLOWED_EXTS 与 GUI allowed_types 完全一致",
      _gui_exts == agent_ops.ALLOWED_EXTS,
      f"only_gui={sorted(_gui_exts - agent_ops.ALLOWED_EXTS)} "
      f"only_ops={sorted(agent_ops.ALLOWED_EXTS - _gui_exts)}")
check("模板格式不在 agent_ops.ALLOWED_EXTS",
      not ({".wpt", ".dot", ".ett", ".xlt"} & agent_ops.ALLOWED_EXTS))
check("粘贴白名单收 .csv / .et / .rtf",
      _gui.count('".pdf", ".doc", ".docx", ".wps", ".rtf", ".xls", ".xlsx", ".et"') >= 2
      and _gui.count('".csv", ".txt", ".md"') >= 2)
check("文件对话框过滤器收 *.csv / *.et / *.rtf",
      "*.wps *.rtf *.xls *.xlsx *.et *.csv *.txt *.md" in _gui
      and "*.doc *.docx *.wps *.rtf);;" in _gui
      and "*.xls *.xlsx *.et);;" in _gui
      and "*.txt *.md *.csv);;" in _gui)
check("表格分支（ConvertWorker/暂存/面板/预览/打印选项）都收 .et",
      _gui.count('if ext in (".xls", ".xlsx", ".et"):') >= 2
      and 'if _ext_of_file in (".xls", ".xlsx", ".et"):' in _gui
      and 'if _job_ext in (".xls", ".xlsx", ".et"):' in _gui
      and 'if os.path.splitext(file_path)[1].lower() in (".xls", ".xlsx", ".et"):' in _gui,
      str(_gui.count('if ext in (".xls", ".xlsx", ".et"):')))
check("_format_engine_label(.et) 有独立分支（WPS 表格）",
      'if ext == ".et":\n        return "' in _gui)
check("Word 一族（含 .rtf）的本地条件已同步",
      _gui.count('ext in (".doc", ".docx", ".wps", ".rtf")') >= 5,
      str(_gui.count('ext in (".doc", ".docx", ".wps", ".rtf")')))
check("agent_ops 的表格选项白名单收 .et",
      'XLSX_EXTS = (".xls", ".xlsx", ".et")' in open(
          os.path.join(LOCAL_TOOL, "agent_ops.py"), encoding="utf-8").read())
with open(os.path.join(LOCAL_TOOL, "xlsx_printer.py"), encoding="utf-8") as f:
    _xsrc = f.read()
check("xlsx_printer 源码里 .et 的引擎顺序跳过 Excel",
      'elif src_format == ".et":' in _xsrc
      and 'order = ["wps", "libreoffice"]' in _xsrc)
check("ConvertWorker 直转 COM 分支对新增 Word 格式仍受 from_cloud/allow 闸门保护",
      '(ext in (".doc", ".docx", ".wps", ".rtf") and self._engine != "libreoffice"' in _gui
      and _gui.count('and (not self._from_cloud or self._allow_cloud_com)') >= 2)

print("\n" + ("=" * 60))
print("结果：" + ("全部通过" if ok_all else "存在失败项"))
sys.exit(0 if ok_all else 1)
