# -*- coding: utf-8 -*-
"""验收：表格引擎按"谁做的这份表"优先（2026-12-01，开发计划 Phase 0.2）。

现场依据：WPS 生成的表格交给 Excel 导出时，WPS 私有函数/区域会被重算成 `#NAME?`；
反过来 Excel 的动态数组、表格对象在 WPS 里也会掉。判据与 Word 那条完全同源 ——
`.xlsx` 是 OOXML 包，`docProps/app.xml` 的 `<Application>` 记的是**最后一次保存**的程序。

本脚本钉七组：
  ① `xlsx_printer._engine_chain()`：首选挪到链首，**其余引擎的相对顺序不变**（少一条兜底就是回归）
  ② `converter._read_xlsx_last_editor()`：WPS / Excel / 裸 ET 认得出；`Sheet` 这类词不会误判成 ET；
     `.xls`、缺 `docProps/app.xml`、坏 zip 一律 None
  ③ `converter._convert_office_to_pdf()` 真的把 hint 传下去（.xlsx 走 prefer，云端不放行仍不进 COM 分支）
  ④ `xlsx_printer.export_to_pdf()` 实际尝试顺序（假 COM）：首选在前、失败后仍逐级降级
  ⑤ 云端来源（from_cloud 且未放行）只尝试 LibreOffice，prefer 不生效
  ⑥ GUI `ConvertWorker.set_prefer_xlsx_engine()` 只收 wps/excel，其余当空；`_start_convert_worker`
     对表格文件注入、且**构造签名没被改**（老安全验收用正则钉死它）
  ⑦ WPS 引擎在导出前强制整簿重算（`CalculateFull`），失败不阻断（源码 + 假 COM 行为）

变异自证（改完跑一遍确认能红，别只跑绿）：
  · 把 `_engine_chain` 改成 `order + [prefer]`（塞到链尾）⇒ ①④ 红；
  · 删掉 `_export_with_com` 里的 `CalculateFull` ⇒ ⑦ 红；
  · 把 `_convert_office_to_pdf` 的 `prefer_engine=_xlsx_prefer` 去掉 ⇒ ③ 红。

运行：PYTHONPATH= python other/tests/verify_xlsx_engine_preference.py
"""

import logging
import os
import re
import sys
import tempfile
import zipfile

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.dirname(os.path.dirname(HERE))
LOCAL_TOOL = os.path.join(ROOT, "local_print_tool")
sys.path.insert(0, LOCAL_TOOL)
os.chdir(LOCAL_TOOL)

OK = 0
FAIL = 0


def check(name: str, cond: bool, detail: str = "") -> bool:
    global OK, FAIL
    if cond:
        OK += 1
        print(f"  PASS  {name}")
    else:
        FAIL += 1
        print(f"  FAIL  {name}" + (f"  -> {detail}" if detail else ""))
    return bool(cond)


class _LogCapture(logging.Handler):
    """收集指定 logger 的行（判据不改真实日志配置）。"""

    def __init__(self):
        super().__init__(level=logging.DEBUG)
        self.lines: list[str] = []

    def emit(self, record):
        try:
            self.lines.append(record.getMessage())
        except Exception:
            pass

    def text(self) -> str:
        return "\n".join(self.lines)


def _make_xlsx(path: str, application: str | None, *, with_app: bool = True) -> str:
    """造一个最小 .xlsx：只有 `docProps/app.xml` 对我们有意义。"""
    with zipfile.ZipFile(path, "w") as z:
        z.writestr("[Content_Types].xml",
                   '<?xml version="1.0"?><Types xmlns="http://schemas.openxmlformats.org/'
                   'package/2006/content-types"/>')
        if with_app and application is not None:
            z.writestr("docProps/app.xml",
                       '<?xml version="1.0" encoding="UTF-8" standalone="yes"?>'
                       '<Properties xmlns="http://schemas.openxmlformats.org/officeDocument/'
                       '2006/extended-properties"><Application>'
                       + application +
                       '</Application></Properties>')
    return path


def main() -> int:
    import converter
    import xlsx_printer as xp

    print("\n=== ① _engine_chain：首选在链首，其余相对顺序不变 ===")
    check("空 prefer ⇒ 与 ENGINE_ORDER 完全相同",
          xp._engine_chain("") == list(xp.ENGINE_ORDER), xp._engine_chain(""))
    check("None prefer ⇒ 与 ENGINE_ORDER 完全相同",
          xp._engine_chain(None) == list(xp.ENGINE_ORDER), xp._engine_chain(None))
    check("不认识的值（'LibreOffice'）⇒ 不动链",
          xp._engine_chain("LibreOffice") == list(xp.ENGINE_ORDER), xp._engine_chain("LibreOffice"))
    for _p, _rest in (("wps", ["excel", "libreoffice"]), ("excel", ["wps", "libreoffice"]),
                      ("libreoffice", ["excel", "wps"])):
        _chain = xp._engine_chain(_p)
        check(f"prefer={_p} ⇒ 链首 {_p}", _chain[:1] == [_p], _chain)
        check(f"prefer={_p} ⇒ 其余按原优先级 {_rest}", _chain[1:] == _rest, _chain)
        check(f"prefer={_p} ⇒ 仍是 3 个引擎（没丢兜底）", len(_chain) == 3, _chain)

    print("\n=== ② _read_xlsx_last_editor：按 app.xml 的 Application 判来源 ===")
    tmpdir = tempfile.mkdtemp(prefix="_vxep_")
    try:
        p_wps = _make_xlsx(os.path.join(tmpdir, "wps.xlsx"), "WPS 表格")
        p_et = _make_xlsx(os.path.join(tmpdir, "et.xlsx"), "ET")
        p_xls_wps = _make_xlsx(os.path.join(tmpdir, "xlsx_wps_lower.xlsx"), "wps spreadsheet")
        p_kingsoft = _make_xlsx(os.path.join(tmpdir, "kingsoft.xlsx"), "Kingsoft Office 表格")
        p_excel = _make_xlsx(os.path.join(tmpdir, "excel.xlsx"), "Microsoft Excel")
        p_sheet = _make_xlsx(os.path.join(tmpdir, "sheet.xlsx"), "Sheet")
        p_noapp = _make_xlsx(os.path.join(tmpdir, "noapp.xlsx"), None, with_app=False)
        p_empty = _make_xlsx(os.path.join(tmpdir, "empty.xlsx"), "")
        p_xls = os.path.join(tmpdir, "old.xls")
        with open(p_xls, "wb") as f:
            f.write(b"\xd0\xcf\x11\xe0\xa1\xb1\x1a\xe1")
        p_bad = os.path.join(tmpdir, "bad.xlsx")
        with open(p_bad, "wb") as f:
            f.write(b"not a zip at all")

        check("WPS 表格 ⇒ wps", converter._read_xlsx_last_editor(p_wps) == "wps",
              converter._read_xlsx_last_editor(p_wps))
        check("裸 ET ⇒ wps（整词匹配）", converter._read_xlsx_last_editor(p_et) == "wps",
              converter._read_xlsx_last_editor(p_et))
        check("小写 wps ⇒ wps（大小写不敏感）",
              converter._read_xlsx_last_editor(p_xls_wps) == "wps",
              converter._read_xlsx_last_editor(p_xls_wps))
        check("Kingsoft ⇒ wps", converter._read_xlsx_last_editor(p_kingsoft) == "wps",
              converter._read_xlsx_last_editor(p_kingsoft))
        check("Microsoft Excel ⇒ excel", converter._read_xlsx_last_editor(p_excel) == "excel",
              converter._read_xlsx_last_editor(p_excel))
        check("Application=Sheet ⇒ None（不得把 SHEET 里的 ET 当 WPS）",
              converter._read_xlsx_last_editor(p_sheet) is None,
              converter._read_xlsx_last_editor(p_sheet))
        check("缺 docProps/app.xml ⇒ None",
              converter._read_xlsx_last_editor(p_noapp) is None,
              converter._read_xlsx_last_editor(p_noapp))
        check("Application 为空 ⇒ None", converter._read_xlsx_last_editor(p_empty) is None,
              converter._read_xlsx_last_editor(p_empty))
        check(".xls（BIFF，没有 app.xml）⇒ None", converter._read_xlsx_last_editor(p_xls) is None,
              converter._read_xlsx_last_editor(p_xls))
        check("坏 zip ⇒ None（不抛）", converter._read_xlsx_last_editor(p_bad) is None,
              converter._read_xlsx_last_editor(p_bad))
        check("不存在的文件 ⇒ None（不抛）",
              converter._read_xlsx_last_editor(os.path.join(tmpdir, "nope.xlsx")) is None)
        check("_read_office_last_editor 对 .xlsx 走同一判据",
              converter._read_office_last_editor(p_excel) == "excel",
              converter._read_office_last_editor(p_excel))
        check("_read_office_last_editor 对 .xls 仍返回 None（返回值域不含 excel）",
              converter._read_office_last_editor(p_xls) is None)

        print("\n=== ③ _convert_office_to_pdf：把 hint 传给 xlsx_printer ===")
        _cap = _LogCapture()
        _xp_logger = logging.getLogger("converter")
        _xp_logger.addHandler(_cap)
        _xp_logger.setLevel(logging.DEBUG)

        _calls: list[dict] = []
        _orig_cx = converter._convert_xlsx_to_pdf
        converter._convert_xlsx_to_pdf = lambda *a, **kw: _calls.append({"a": a, "kw": kw})
        try:
            converter._convert_office_to_pdf(p_wps, os.path.join(tmpdir, "o1.pdf"))
            check("WPS 来源 ⇒ prefer_engine='wps'",
                  _calls and _calls[-1]["kw"].get("prefer_engine") == "wps", _calls)
            check("日志写明来源 = WPS 表格", "来源=WPS 表格" in _cap.text(), _cap.text()[-600:])
            check("日志写明回退链 = excel→libreoffice",
                  "excel→libreoffice" in _cap.text(), _cap.text()[-600:])

            converter._convert_office_to_pdf(p_excel, os.path.join(tmpdir, "o2.pdf"))
            check("Excel 来源 ⇒ prefer_engine='excel'",
                  _calls[-1]["kw"].get("prefer_engine") == "excel", _calls)
            check("日志写明来源 = Microsoft Excel",
                  "来源=Microsoft Excel" in _cap.text(), _cap.text()[-600:])
            check("日志写明回退链 = wps→libreoffice",
                  "wps→libreoffice" in _cap.text(), _cap.text()[-600:])

            converter._convert_office_to_pdf(p_noapp, os.path.join(tmpdir, "o3.pdf"))
            check("认不出来 ⇒ prefer_engine 为空串（旧链不变）",
                  _calls[-1]["kw"].get("prefer_engine") == "", _calls)

            _n_before = len(_calls)
            _lo_hit: list[str] = []
            _orig_lo = converter._convert_office_via_libreoffice
            converter._convert_office_via_libreoffice = lambda *a, **kw: _lo_hit.append("lo")
            try:
                converter._convert_office_to_pdf(p_wps, os.path.join(tmpdir, "o4.pdf"),
                                                 from_cloud=True)
            finally:
                converter._convert_office_via_libreoffice = _orig_lo
            check("云端来源未放行 ⇒ 不进 xlsx COM 分支（_convert_xlsx_to_pdf 不被调用）",
                  len(_calls) == _n_before, _calls)
            check("云端来源未放行 ⇒ 走 LibreOffice", bool(_lo_hit), _lo_hit)
        finally:
            converter._convert_xlsx_to_pdf = _orig_cx
            _xp_logger.removeHandler(_cap)

        print("\n=== ④ export_to_pdf：实际尝试顺序（假 COM） ===")
        _tried: list[str] = []
        _orig_avail = xp.engine_available
        _orig_com = xp._export_with_com
        _orig_lo2 = xp._export_with_libreoffice
        _orig_validate = xp.validate_xlsx
        _orig_strip = xp._strip_motw
        sentinel = object()
        xp.validate_xlsx = lambda _p: None
        xp._strip_motw = lambda _p: None
        xp._export_with_com = lambda eng, src, out, **kw: (
            _tried.append(eng), (_ for _ in ()).throw(RuntimeError(f"{eng} 假失败")))[1]
        xp._export_with_libreoffice = lambda *a, **kw: sentinel
        try:
            xp.engine_available = lambda e: e in ("excel", "wps")
            _tried.clear()
            try:
                xp.export_to_pdf(p_wps, os.path.join(tmpdir, "e1.pdf"), prefer_engine="wps")
            except xp.XlsxExportError as e:
                check("两个 COM 引擎都失败后抛 XlsxExportError", True, str(e))
            check("prefer=wps ⇒ 先试 wps 再试 excel", _tried[:2] == ["wps", "excel"], _tried)
            check("prefer=wps ⇒ 两个 COM 都试过（降级没丢）", len(_tried) == 2, _tried)

            _tried.clear()
            try:
                xp.export_to_pdf(p_excel, os.path.join(tmpdir, "e2.pdf"))
            except xp.XlsxExportError:
                pass
            check("不指定 prefer ⇒ 仍是旧链 excel→wps", _tried[:2] == ["excel", "wps"], _tried)

            print("\n=== ⑤ 云端来源：只走 LibreOffice，prefer 不生效 ===")
            _tried.clear()
            xp.engine_available = lambda e: True
            _res = xp.export_to_pdf(p_wps, os.path.join(tmpdir, "e3.pdf"),
                                    from_cloud=True, prefer_engine="wps")
            check("云端未放行 ⇒ 一次 COM 都没试", _tried == [], _tried)
            check("云端未放行 ⇒ 直接用 LibreOffice 的产物", _res is sentinel, type(_res))
        finally:
            xp.engine_available = _orig_avail
            xp._export_with_com = _orig_com
            xp._export_with_libreoffice = _orig_lo2
            xp.validate_xlsx = _orig_validate
            xp._strip_motw = _orig_strip

        print("\n=== ⑥ GUI ConvertWorker：setter 只收 wps/excel，构造签名不动 ===")
        os.environ.setdefault("QT_QPA_PLATFORM", "offscreen")
        import gui  # noqa: PLC0415 —— 只在需要 Qt 的段落 import

        w = gui.ConvertWorker(0, p_excel, "auto", "")
        check("默认不指定 prefer（空串）", w._prefer_xlsx_engine == "")
        w.set_prefer_xlsx_engine("wps")
        check("set 'wps' ⇒ wps", w._prefer_xlsx_engine == "wps")
        w.set_prefer_xlsx_engine(" Excel ")
        check("大小写/空白归一 ⇒ excel", w._prefer_xlsx_engine == "excel")
        for _bad in ("libreoffice", "word", "", None, ["wps"]):
            w.set_prefer_xlsx_engine("wps")
            w.set_prefer_xlsx_engine(_bad)
            check(f"非法值 {_bad!r} ⇒ 回落空串（不指定）", w._prefer_xlsx_engine == "")

        sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
        from _source_loader import read_gui_tree_text  # noqa: E402
        _src = read_gui_tree_text().replace("_GUI.", "")
        _sig = re.search(r"def __init__\(self, row: int, file_path: str, engine: str, "
                         r"source_md5: str = \"\",\s*\n?\s*from_cloud: bool = False, "
                         r"allow_cloud_com: bool = False\):", _src)
        check("ConvertWorker 构造签名末尾仍是 allow_cloud_com: bool = False（不许加参数）",
              _sig is not None)
        _start = _src[_src.find("def _start_convert_worker("):]
        _start = _start[:_start.find("\n    def ", 10)]
        check("_start_convert_worker 对表格文件注入 prefer",
              "set_prefer_xlsx_engine" in _start and '".xls", ".xlsx", ".et"' in _start)
        check("_run_convert 把 prefer 传给 export_to_pdf",
              "prefer_engine=self._prefer_xlsx_engine" in _src)

        print("\n=== ⑦ WPS 引擎导出前强制整簿重算（CalculateFull） ===")
        _xl_src = open(os.path.join(LOCAL_TOOL, "xlsx_printer.py"), encoding="utf-8").read()
        _block = _xl_src[_xl_src.find("def _export_with_com("):]
        _block = _block[:_block.find("\n    def ", 10)]
        check("_export_with_com 里对 wps 调 CalculateFull",
              'if engine == "wps"' in _block and "CalculateFull()" in _block)
        check("CalculateFull 包在 try/except 里（失败不阻断导出）",
              re.search(r"if engine == \"wps\":\s*\n\s*try:\s*\n\s*wb\.Application\.CalculateFull\(\)",
                        _block) is not None)
        check("CalculateFull 在 ExportAsFixedFormat 之前",
              _block.find("CalculateFull()") < _xl_src.find("ExportAsFixedFormat",
                                                            _xl_src.find("def _export_with_com(")))

        print("\n=== ⑧ 静态契约：三个入口仍透传 print_options（不许被 prefer 挤掉） ===")
        _conv_src = open(os.path.join(LOCAL_TOOL, "converter.py"), encoding="utf-8").read()
        check("_convert_xlsx_to_pdf 签名含 prefer_engine",
              re.search(r"def _convert_xlsx_to_pdf\([^)]*prefer_engine", _conv_src, re.S)
              is not None)
        check("_convert_xlsx_to_pdf 把 prefer_engine 传给 export_to_pdf",
              "prefer_engine=prefer_engine" in _conv_src)
        check("print_options 仍然一并透传",
              re.search(r"print_options=print_options,\s*\n\s*prefer_engine=\w+", _conv_src)
              is not None)
        check("export_to_pdf 签名含 prefer_engine",
              re.search(r"def export_to_pdf\([^)]*prefer_engine", _xl_src, re.S) is not None)
        check("云端锁定分支仍然只给 LibreOffice",
              'order = ["libreoffice"]' in _xl_src)
    finally:
        import shutil
        shutil.rmtree(tmpdir, ignore_errors=True)

    print(f"\n{'=' * 60}\n结果: PASS {OK} / FAIL {FAIL}")
    return 0 if FAIL == 0 else 1


if __name__ == "__main__":
    sys.exit(main())
