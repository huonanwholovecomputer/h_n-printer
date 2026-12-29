# -*- coding: utf-8 -*-
"""验收 · 演示文稿「演示文稿版式」右侧面板（offscreen，不启动 Office）

需求（2026-12 用户）：「做一下 PowerPoint 和 WPS PPT 的适配。重点应该是这个打印板式和
讲义的具体配置项？」—— 面板提供：打印内容、每页幻灯片数、讲义顺序、幻灯片加框、
打印隐藏幻灯片；「应用并重新转换」/「跟随默认」；与表格版式同一套「改版式不立即重导、
打印前自动补一次」的闸门。

用法：PYTHONPATH= PYTHONUTF8=1 <python> other/tests/verify_ppt_panel.py
"""
import io
import os
import sys
import tempfile

sys.stdout = io.TextIOWrapper(sys.stdout.buffer, encoding="utf-8", errors="replace",
                              line_buffering=True)

REPO = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
LOCAL_TOOL = os.path.join(REPO, "local_print_tool")

_SANDBOX = tempfile.mkdtemp(prefix="hn_pptpanel_")
os.environ["APPDATA"] = _SANDBOX                 # 用户数据目录 → 沙箱（别碰真实配置）
os.environ.setdefault("QT_QPA_PLATFORM", "offscreen")
os.environ["HN_NO_ENGINE_PROBE"] = "1"           # 不探测/启动 Office
sys.path.insert(0, LOCAL_TOOL)
os.chdir(LOCAL_TOOL)

import paths  # noqa: E402
from PySide6.QtWidgets import QApplication, QFrame  # noqa: E402

app = QApplication.instance() or QApplication([])

import converter as _converter  # noqa: E402
_converter.get_available_engines = lambda: {"word": True, "wps": True, "libreoffice": True}
import gui as _gui  # noqa: E402

_gui.QMessageBox.question = staticmethod(lambda *a, **k: _gui.QMessageBox.Yes)
_gui.QMessageBox.warning = staticmethod(lambda *a, **k: _gui.QMessageBox.Ok)
_gui.QMessageBox.information = staticmethod(lambda *a, **k: _gui.QMessageBox.Ok)

from gui import MainWindow  # noqa: E402
from printer_config import PrintJob, resolve_ppt_print_options  # noqa: E402

ok_all = True


def check(name, cond, extra=""):
    global ok_all
    if not cond:
        ok_all = False
        print(f"❌ {name}" + (f"  [{extra}]" if extra else ""))
    else:
        print(f"✅ {name}")


print("\n=== ① 面板结构 ===")
win = MainWindow(config_path=paths.config_path())
tab_key = win._current_tab
tab = win._config.tabs[tab_key]
tab.jobs = [
    PrintJob(file_path=r"C:\tmp\a.pptx", page_count=3),
    PrintJob(file_path=r"C:\tmp\b.docx", page_count=2),
    PrintJob(file_path=r"C:\tmp\c.ppt", page_count=4),
]
win._set_current_jobs(tab.jobs)
win._rebuild_table()

check("有上下两条 QFrame HLine 分隔线",
      isinstance(win._ppt_sep_top, QFrame) and isinstance(win._ppt_sep_bottom, QFrame)
      and win._ppt_sep_top.frameShape() == QFrame.HLine
      and win._ppt_sep_bottom.frameShape() == QFrame.HLine)
_gl = win._ppt_box.parentWidget().layout()
_idx_top = _gl.indexOf(win._ppt_sep_top)
_idx_box = _gl.indexOf(win._ppt_box)
_idx_bot = _gl.indexOf(win._ppt_sep_bottom)
check("顺序是 上分隔线 → 面板 → 下分隔线", _idx_top < _idx_box < _idx_bot,
      f"{_idx_top}/{_idx_box}/{_idx_bot}")
check("打印内容三档：幻灯片 / 备注页 / 大纲（讲义合并到幻灯片+每页张数）",
      win._ppt_layout.count() == 3
      and [win._ppt_layout.itemText(i) for i in range(3)] == list(_gui.PPT_LAYOUT_PANEL_LABELS))
check("每页幻灯片数六档：1/2/3/4/6/9",
      win._ppt_spp.count() == 6
      and [win._ppt_spp.itemText(i) for i in range(6)] == list(_gui.PPT_SLIDES_PER_PAGE_LABELS))
check("讲义顺序两档：水平 / 垂直", win._ppt_order.count() == 2)
check("纸张方向三档：自动 / 纵向 / 横向", win._ppt_orientation.count() == 3)
check("加框 / 隐藏页都是 ThemedCheckBox",
      isinstance(win._ppt_frame, _gui.ThemedCheckBox)
      and isinstance(win._ppt_hidden, _gui.ThemedCheckBox))
check("有「应用并重新转换」与「跟随默认」按钮",
      win._ppt_reconvert_btn is not None and win._ppt_follow_btn is not None)

print("\n=== ② 显隐：仅选区含演示文稿时出现 ===")
win._table.clearSelection()
win._table.selectRow(1)   # docx
app.processEvents()
check("选 docx：演示文稿面板不显示", win._ppt_panel_shown is False)
win._table.clearSelection()
win._table.selectRow(0)   # pptx
app.processEvents()
check("选 pptx：演示文稿面板显示", win._ppt_panel_shown is True)
check("默认值：幻灯片 / 每页 1 张 / 水平 / 自动方向 / 不加框 / 不隐藏",
      win._ppt_layout.currentIndex() == 0 and win._ppt_spp.currentIndex() == 0
      and win._ppt_order.currentIndex() == 0 and win._ppt_orientation.currentIndex() == 0
      and not win._ppt_frame.isChecked() and not win._ppt_hidden.isChecked())
check("打印内容=幻灯片(1 张) 时 每页张数可用，排列顺序与纸张方向隐藏",
      win._ppt_spp.isEnabled() and not win._ppt_spp.isHidden()
      and win._ppt_order.isHidden() and win._ppt_orientation.isHidden())

print("\n=== ③ 改版式 → 写 job.ppt_options + render_dirty（不立即重导） ===")
win._ppt_spp.setCurrentIndex(3)      # 每页 4 张 → 自动映射为 handouts
app.processEvents()
check("选每页 4 张：排列顺序与纸张方向变可见且可用",
      win._ppt_spp.isEnabled() and win._ppt_order.isEnabled() and not win._ppt_order.isHidden()
      and win._ppt_orientation.isEnabled() and not win._ppt_orientation.isHidden())
check("job.ppt_options 写入 handouts 一套（其余补默认）",
      tab.jobs[0].ppt_options.get("layout") == "handouts"
      and tab.jobs[0].ppt_options.get("slides_per_page") == 4
      and tab.jobs[0].ppt_options.get("handout_order") == "horizontal"
      and tab.jobs[0].ppt_options.get("handout_orientation") == "auto")
check("改版式只置 render_dirty（不立刻清缓存/重导）",
      tab.jobs[0].render_dirty is True and not tab.jobs[0].cached_pdf)
win._ppt_spp.setCurrentIndex(4)      # 6 张
win._ppt_order.setCurrentIndex(1)    # 垂直
win._ppt_orientation.setCurrentIndex(2)  # 横向
win._ppt_frame.click()
app.processEvents()
check("每页 6 张 / 垂直 / 横向 / 加框 都写进 job.ppt_options",
      tab.jobs[0].ppt_options.get("slides_per_page") == 6
      and tab.jobs[0].ppt_options.get("handout_order") == "vertical"
      and tab.jobs[0].ppt_options.get("handout_orientation") == "landscape"
      and tab.jobs[0].ppt_options.get("frame_slides") is True)

print("\n=== ④ 多选：只写演示文稿任务，docx 不动 ===")
win._table.clearSelection()
win._table.selectAll()
app.processEvents()
win._ppt_spp.setCurrentIndex(2)   # 3 张（值变了才会触发写回）
app.processEvents()
check("多选混合：只有 pptx / ppt 得到 ppt_options，docx 保持空",
      bool(tab.jobs[0].ppt_options) and bool(tab.jobs[2].ppt_options)
      and not tab.jobs[1].ppt_options)
win._table.clearSelection()
win._table.selectRow(0)
app.processEvents()

print("\n=== ⑤ 跟随默认 / 持久化 ===")
win._on_ppt_follow_default()
app.processEvents()
check("跟随默认：job.ppt_options 清空且仍标 render_dirty",
      tab.jobs[0].ppt_options == {} and tab.jobs[0].render_dirty is True)
# 再设一套，验 to_dict/from_dict 往返
tab.jobs[0].ppt_options = {"layout": "handouts", "slides_per_page": 2,
                           "handout_order": "vertical", "handout_orientation": "auto",
                           "frame_slides": True, "print_hidden": True}
j2 = PrintJob.from_dict(tab.jobs[0].to_dict())
check("PrintJob.ppt_options 持久化往返不丢",
      j2.ppt_options == tab.jobs[0].ppt_options, str(j2.ppt_options))
check("resolve_ppt_print_options：任务覆盖优先",
      resolve_ppt_print_options({}, tab.jobs[0].ppt_options)["slides_per_page"] == 2)

print("\n=== ⑥ 冻结标签页：面板禁用、不写回 ===")
tab.frozen = True
before = dict(tab.jobs[0].ppt_options)
win._on_table_selection()
app.processEvents()
check("冻结后演示文稿面板控件被禁用",
      not win._ppt_layout.isEnabled() and not win._ppt_frame.isEnabled())
win._ppt_layout.blockSignals(True)
win._ppt_layout.setCurrentIndex(3)
win._ppt_layout.blockSignals(False)
win._auto_apply_edit()
app.processEvents()
check("冻结后 _auto_apply_edit 不改 job.ppt_options",
      dict(tab.jobs[0].ppt_options) == before)
tab.frozen = False
win._on_table_selection()

print("\n=== ⑦ 打印前待应用闸门覆盖演示文稿 ===")
tab.jobs[0].render_dirty = True
_orig_gate_restart = win._restart_convert_for_render_change
calls = []


def _spy_restart(pending):
    calls.append(pending)
    return 1


win._restart_convert_for_render_change = _spy_restart
try:
    gate = win._apply_render_dirty_gate([tab.jobs[0]], tab_key, None, True)
finally:
    win._restart_convert_for_render_change = _orig_gate_restart
    win._pending_start_after_reconvert = None
check("_apply_render_dirty_gate 对 dirty 的演示文稿拦下并重导",
      gate is True and len(calls) == 1, f"gate={gate} calls={calls}")
tab.jobs[0].render_dirty = False

print("\n=== ⑧ 默认任务参数对话框：演示文稿组 ===")
dlg = _gui.DefaultTaskOptionsDialog(None, options={}, paper_size="A4")
v = dlg.values()
check("默认值输出 ppt_* 五项",
      (v["ppt_layout"], v["ppt_slides_per_page"], v["ppt_handout_order"],
       v["ppt_frame_slides"], v["ppt_print_hidden"]) == ("slides", 4, "horizontal", False, False),
      str({k: v[k] for k in v if k.startswith("ppt_")}))
dlg._ppt_layout.setCurrentIndex(1)
app.processEvents()
check("对话框：切到讲义后每页张数可用", dlg._ppt_slides_per_page.isEnabled())
dlg._ppt_slides_per_page.setCurrentIndex(1)   # 2 张
dlg._ppt_frame_slides.setChecked(True)
v2 = dlg.values()
check("对话框：值能写回 ppt_* 键",
      v2["ppt_layout"] == "handouts" and v2["ppt_slides_per_page"] == 2
      and v2["ppt_frame_slides"] is True)
dlg._on_reset()
check("对话框：恢复默认回到幻灯片", dlg.values()["ppt_layout"] == "slides")
dlg.close()

print("\n=== ⑨ 本地文件入口：拖入 / 粘贴 / 文件对话框 / 智能助手 / 引擎标签 ===")
import shutil as _shutil  # noqa: E402
from PySide6.QtCore import QMimeData, QUrl  # noqa: E402
import agent_ops as _agent_ops  # noqa: E402

_in_dir = os.path.join(_SANDBOX, "ppt_intake")
os.makedirs(_in_dir, exist_ok=True)
_fixture_pptx = os.path.join(REPO, "other", "tests", "fixtures", "ppt_sample_2slides.pptx")
_drop_pptx = os.path.join(_in_dir, "drop_deck.pptx")
_drop_ppt = os.path.join(_in_dir, "drop_legacy.ppt")
_paste_url_pptx = os.path.join(_in_dir, "paste_url.pptx")
_paste_txt_ppt = os.path.join(_in_dir, "paste_txt.ppt")
_dlg_pptx = os.path.join(_in_dir, "dialog_deck.pptx")
_ops_pptx = os.path.join(_in_dir, "agent_deck.pptx")
for _dst in (_drop_pptx, _paste_url_pptx, _dlg_pptx, _ops_pptx):
    if os.path.isfile(_fixture_pptx):
        _shutil.copy2(_fixture_pptx, _dst)
    else:
        with open(_dst, "wb") as _f:
            _f.write(b"PK\x05\x06" + b"\x00" * 18)
for _dst in (_drop_ppt, _paste_txt_ppt):
    with open(_dst, "wb") as _f:
        _f.write(b"\xd0\xcf\x11\xe0\xa1\xb1\x1a\xe1" + b"\x00" * 64)

_convert_calls = []
_orig_start_conv = win._start_convert_worker
_orig_queue_fonts = win._queue_font_checks
win._start_convert_worker = lambda row, fp, eng, tab_key=None: _convert_calls.append(
    (row, os.path.basename(fp), eng, tab_key))
win._queue_font_checks = lambda *a, **k: None

try:
    # 1) 拖入 .pptx 与 .ppt
    _intake_tab_key = win._new_tab()
    win._on_files_dropped([_drop_pptx, _drop_ppt])
    win._wait_staging_idle(10.0)
    _dropped_sources = [os.path.normcase(os.path.abspath(j.source_path))
                        for j in win._get_current_jobs()]
    check("拖入 .pptx 与 .ppt 都能进入文件列表",
          os.path.normcase(os.path.abspath(_drop_pptx)) in _dropped_sources
          and os.path.normcase(os.path.abspath(_drop_ppt)) in _dropped_sources,
          str(_dropped_sources))
    check("拖入后已为 .pptx / .ppt 触发预转换",
          len(_convert_calls) >= 2, str(_convert_calls))

    # 引擎标签：选中刚拖入的 .pptx 行，右侧灰色引擎框显示 PowerPoint（不再是 —）
    check("_format_engine_label(.ppt/.pptx) 返回 PowerPoint",
          _gui._format_engine_label(".ppt") == "PowerPoint"
          and _gui._format_engine_label(".pptx") == "PowerPoint")
    win._table.clearSelection()
    win._table.selectRow(0)
    app.processEvents()
    check("选中 .pptx 行时引擎框显示 PowerPoint",
          win._edit_engine.currentText() == "PowerPoint",
          repr(win._edit_engine.currentText()))

    # 2) 剪贴板 URL 粘贴 .pptx
    _cb = app.clipboard()
    _mime = QMimeData()
    _mime.setUrls([QUrl.fromLocalFile(_paste_url_pptx)])
    _cb.setMimeData(_mime)
    check("剪贴板含 .pptx URL 时 _can_paste_files 为 True", win._can_paste_files() is True)
    win._on_paste_files()
    win._wait_staging_idle(10.0)
    _after_url = [os.path.normcase(os.path.abspath(j.source_path))
                  for j in win._get_current_jobs()]
    check("剪贴板 URL 粘贴 .pptx 进入列表",
          os.path.normcase(os.path.abspath(_paste_url_pptx)) in _after_url,
          str(_after_url))

    # 3) 剪贴板纯文本路径粘贴 .ppt
    _cb.setText(_paste_txt_ppt)
    check("剪贴板含 .ppt 文本路径时 _can_paste_files 为 True", win._can_paste_files() is True)
    win._on_paste_files()
    win._wait_staging_idle(10.0)
    _after_txt = [os.path.normcase(os.path.abspath(j.source_path))
                  for j in win._get_current_jobs()]
    check("剪贴板文本路径粘贴 .ppt 进入列表",
          os.path.normcase(os.path.abspath(_paste_txt_ppt)) in _after_txt,
          str(_after_txt))

    # 4) 文件对话框过滤与选择
    _seen_filters = []
    _orig_open_dlg = _gui.QFileDialog.getOpenFileNames
    try:
        def _fake_open_dlg(parent, caption, directory, flt):
            _seen_filters.append(flt)
            return ([_dlg_pptx], "")
        _gui.QFileDialog.getOpenFileNames = staticmethod(_fake_open_dlg)
        win._on_add_files()
        win._wait_staging_idle(10.0)
    finally:
        _gui.QFileDialog.getOpenFileNames = _orig_open_dlg
    _flt = _seen_filters[0] if _seen_filters else ""
    _first_flt = _flt.split(";;", 1)[0]
    check("文件对话框「所有支持格式」含 *.ppt/*.pptx/*.dps 且有独立「演示文稿」项",
          "*.ppt" in _first_flt and "*.pptx" in _first_flt and "*.dps" in _first_flt
          and "演示文稿 (*.ppt *.pptx *.dps);;" in _flt,
          _flt)
    _after_dlg = [os.path.normcase(os.path.abspath(j.source_path))
                  for j in win._get_current_jobs()]
    check("文件对话框选择的 .pptx 进入列表",
          os.path.normcase(os.path.abspath(_dlg_pptx)) in _after_dlg,
          str(_after_dlg))

    # 5) 智能助手接口 files.add 支持 .ppt/.pptx + ppt_options
    check("agent_ops.ALLOWED_EXTS 包含 .ppt 与 .pptx",
          {".ppt", ".pptx"} <= _agent_ops.ALLOWED_EXTS)
    _ops = _agent_ops.AgentOps(win)
    _res = _ops("files.add", {
        "new_tab": True,
        "paths": [_ops_pptx],
        "options": {"ppt_options": {"layout": "handouts", "slides_per_page": 6}},
    })
    _ops_jobs = win._get_current_jobs()
    check("agent_ops files.add 可加入 .pptx 并落盘 ppt_options",
          len(_ops_jobs) == 1
          and os.path.normcase(os.path.abspath(_ops_jobs[0].source_path))
              == os.path.normcase(os.path.abspath(_ops_pptx))
          and _ops_jobs[0].ppt_options.get("layout") == "handouts"
          and _ops_jobs[0].ppt_options.get("slides_per_page") == 6,
          f"res={_res} jobs={len(_ops_jobs)}")
finally:
    win._start_convert_worker = _orig_start_conv
    win._queue_font_checks = _orig_queue_fonts

print("\n=== ⑩ 演示文稿引擎切换 & WPS 原生格式 (.dps) ===")
import ppt_printer as _pp  # noqa: E402
_OLE = b"\xd0\xcf\x11\xe0\xa1\xb1\x1a\xe1" + b"\x00" * 64
_dps_file = os.path.join(_in_dir, "wps_deck.dps")
_dpt_file = os.path.join(_in_dir, "wps_tpl.dpt")
with open(_dps_file, "wb") as _f:
    _f.write(_OLE)
with open(_dpt_file, "wb") as _f:
    _f.write(_OLE)

check(".dps 属于 ppt_printer.PPT_EXTS 且作者引擎为 wps",
      ".dps" in _pp.PPT_EXTS and _pp.author_engine(_dps_file) == "wps")
check(".dpt 模板不在 agent_ops.ALLOWED_EXTS 中",
      ".dpt" not in _agent_ops.ALLOWED_EXTS and ".pot" not in _agent_ops.ALLOWED_EXTS
      and ".dps" in _agent_ops.ALLOWED_EXTS)

# .dps 导出链跳过 PowerPoint，直走 WPS 演示 → LibreOffice；云端强制 LibreOffice
_prev_pp_hooks = (_pp.engine_available, _pp._export_with_com, _pp._export_with_libreoffice)
try:
    def _run_dps_export(*, from_cloud=False, wps_fail=False):
        _seq = []
        def _fake_com(eng, src, out, **kw):
            _seq.append(eng)
            if eng == "wps" and wps_fail:
                raise RuntimeError("sim wps fail")
            with open(out, "wb") as f:
                f.write(b"%PDF-1.4 " + eng.encode())
            return _pp.ExportResult(engine=eng, pdf_path=out)
        def _fake_lo(src, out, **kw):
            _seq.append("libreoffice")
            with open(out, "wb") as f:
                f.write(b"%PDF-1.4 lo")
            return _pp.ExportResult(engine="libreoffice", pdf_path=out, fallback=True)
        _pp.engine_available = lambda e: True
        _pp._export_with_com = _fake_com
        _pp._export_with_libreoffice = _fake_lo
        _out = os.path.join(_in_dir, f"dps_{int(from_cloud)}_{int(wps_fail)}.pdf")
        _res = _pp.export_to_pdf(_dps_file, _out, from_cloud=from_cloud)
        return _seq, _res.engine

    _seq1, _eng1 = _run_dps_export()
    check(".dps 本地导出跳过 PowerPoint 直接走 WPS 演示",
          _seq1 == ["wps"] and _eng1 == "wps", f"{_seq1}/{_eng1}")
    _seq2, _eng2 = _run_dps_export(wps_fail=True)
    check(".dps 的 WPS 失败后直接降级 LibreOffice（不尝试 PowerPoint）",
          _seq2 == ["wps", "libreoffice"] and _eng2 == "libreoffice", f"{_seq2}/{_eng2}")
    _seq3, _eng3 = _run_dps_export(from_cloud=True)
    check(".dps 云端来源仍强制 LibreOffice",
          _seq3 == ["libreoffice"] and _eng3 == "libreoffice", f"{_seq3}/{_eng3}")

    # find_cached_pdf 按显式 engine 隔离，不误命中旧引擎缓存
    _cdir = os.path.join(_SANDBOX, "ppt_eng_cache")
    os.makedirs(_cdir, exist_ok=True)
    _md5_demo = "1" * 32
    _p_pp = os.path.join(_cdir, _pp.cache_key(_md5_demo, "", "powerpoint", None) + ".pdf")
    _p_wps = os.path.join(_cdir, _pp.cache_key(_md5_demo, "", "wps", None) + ".pdf")
    with open(_p_pp, "wb") as f:
        f.write(b"%PDF-1.4 pp")
    check("切到 WPS 引擎查缓存时不误命中 PowerPoint 产物",
          _pp.find_cached_pdf(_md5_demo, "", cache_dir=_cdir, engine="wps") is None
          and _pp.find_cached_pdf(_md5_demo, "", cache_dir=_cdir, engine="powerpoint") == _p_pp)
    with open(_p_wps, "wb") as f:
        f.write(b"%PDF-1.4 wps")
    check("WPS 缓存存在后 find_cached_pdf(engine='wps') 精准命中 WPS 产物",
          _pp.find_cached_pdf(_md5_demo, "", cache_dir=_cdir, engine="wps") == _p_wps)

    # GUI 切换 PPT 引擎（PowerPoint → WPS 演示）并触发重转；.dps 禁用 PowerPoint 项
    _pp.engine_available = lambda e: True
    _eng_tab_key = win._new_tab()
    _eng_tab = win._config.tabs[_eng_tab_key]
    _eng_tab.jobs = [
        PrintJob(file_path=_drop_pptx, source_path=_drop_pptx, page_count=3, engine="powerpoint"),
        PrintJob(file_path=_dps_file, source_path=_dps_file, page_count=4, engine="wps"),
    ]
    win._set_current_jobs(_eng_tab.jobs)
    win._rebuild_table()
    _reconvert_log = []
    _orig_eng_reconv = win._restart_convert_for_engine_change
    win._restart_convert_for_engine_change = lambda pairs: (_reconvert_log.extend(pairs) or len(pairs))
    try:
        win._table.clearSelection()
        win._table.selectRow(0)
        app.processEvents()
        check("选中 .pptx：引擎下拉显示 3 项（PowerPoint / WPS 演示 / LibreOffice）且可用",
              not win._edit_engine.isHidden() and win._edit_engine.isEnabled()
              and [win._edit_engine.itemText(i) for i in range(win._edit_engine.count())]
                  == list(_gui.PPT_ENGINE_CHOICE_LABELS))
        win._edit_engine.setCurrentIndex(1)   # 切到 WPS 演示
        app.processEvents()
        check("切换 .pptx 到 WPS 演示：写回 job.engine='wps'、刷表格列并触发重转",
              _eng_tab.jobs[0].engine == "wps"
              and win._table.item(0, win.COL_ENGINE).text() == "WPS 演示"
              and len(_reconvert_log) == 1,
              f"eng={_eng_tab.jobs[0].engine} cell={win._table.item(0, win.COL_ENGINE).text()!r} log={_reconvert_log}")

        # 选中 .dps：默认 WPS 演示，PowerPoint 项禁用
        win._table.clearSelection()
        win._table.selectRow(1)
        app.processEvents()
        _pp_item = win._edit_engine.model().item(0)
        _wps_item = win._edit_engine.model().item(1)
        check("选中 .dps：默认 WPS 演示，PowerPoint 项禁用、WPS 演示项可用",
              win._edit_engine.currentIndex() == 1
              and _pp_item is not None and not _pp_item.isEnabled()
              and _wps_item is not None and _wps_item.isEnabled(),
              f"idx={win._edit_engine.currentIndex()}")
    finally:
        win._restart_convert_for_engine_change = _orig_eng_reconv
finally:
    (_pp.engine_available, _pp._export_with_com, _pp._export_with_libreoffice) = _prev_pp_hooks

# .dps 拖入能进列表，.dpt 模板被过滤
win._start_convert_worker = lambda *a, **k: None
win._queue_font_checks = lambda *a, **k: None
try:
    win._new_tab()
    win._on_files_dropped([_dps_file, _dpt_file])
    win._wait_staging_idle(10.0)
    _dps_sources = [os.path.normcase(os.path.abspath(j.source_path)) for j in win._get_current_jobs()]
    check("拖入 .dps 进入列表，模板 .dpt 不收",
          os.path.normcase(os.path.abspath(_dps_file)) in _dps_sources
          and os.path.normcase(os.path.abspath(_dpt_file)) not in _dps_sources,
          str(_dps_sources))
finally:
    win._start_convert_worker = _orig_start_conv
    win._queue_font_checks = _orig_queue_fonts

print("\n=== ⑪ 任务参数面板全格式・全状态动态显隐 ===")
_dyn_tab_key = win._new_tab()
_dyn_tab = win._config.tabs[_dyn_tab_key]
_dyn_tab.jobs = [
    PrintJob(file_path=r"C:\tmp\d_slides.pptx", page_count=5, duplex="on", engine="powerpoint"),
    PrintJob(file_path=r"C:\tmp\d_img.png", page_count=1, duplex="off"),
    PrintJob(file_path=r"C:\tmp\d_multi.pdf", page_count=6, duplex="on"),
    PrintJob(file_path=r"C:\tmp\d_one.pdf", page_count=1, duplex="off"),
    PrintJob(file_path=r"C:\tmp\d_tail.pdf", page_count=4, duplex="on", blank_tail=1),
    PrintJob(file_path=r"C:\tmp\d_word.docx", page_count=4, duplex="on", engine="word"),
    PrintJob(file_path=r"C:\tmp\d_sheet.xlsx", page_count=3, duplex="on"),
]
win._set_current_jobs(_dyn_tab.jobs)
win._rebuild_table()

# 0) 未选中任何文件
win._table.clearSelection()
app.processEvents()
check("无选中文件：显示空态提示，隐藏份数/双面/引擎/缩放/图片方向",
      not win._edit_empty_hint.isHidden()
      and win._edit_copies.isHidden()
      and win._edit_duplex.isHidden()
      and win._edit_engine.isHidden()
      and win._label_scale.isHidden()
      and win._edit_img_orientation.isHidden())

# 1) 演示文稿合并版式各状态动态显隐
win._table.selectRow(0)
app.processEvents()
check("PPT·幻灯片(1 张)：显示每页张数/加框/隐藏页/引擎；隐藏排列顺序/纸张方向/图片方向/缩放/末尾空白页",
      not win._ppt_spp.isHidden() and win._ppt_order.isHidden() and win._ppt_orientation.isHidden()
      and not win._ppt_frame.isHidden() and not win._ppt_hidden.isHidden()
      and win._edit_img_orientation.isHidden() and win._label_scale.isHidden()
      and win._edit_blank_tail.isHidden() and not win._edit_engine.isHidden())

win._ppt_spp.setCurrentIndex(1)      # 2 张：显示纸张方向，隐藏排列顺序
app.processEvents()
check("PPT·幻灯片(2 张)：显示每页张数/纸张方向/加框/隐藏页；隐藏排列顺序",
      not win._ppt_spp.isHidden() and win._ppt_order.isHidden()
      and not win._ppt_orientation.isHidden()
      and not win._ppt_frame.isHidden() and not win._ppt_hidden.isHidden())

win._ppt_spp.setCurrentIndex(3)      # 4 张：显示排列顺序与纸张方向
app.processEvents()
check("PPT·幻灯片(4 张)：显示每页张数/排列顺序/纸张方向/加框/隐藏页",
      not win._ppt_spp.isHidden() and not win._ppt_order.isHidden()
      and not win._ppt_orientation.isHidden()
      and not win._ppt_frame.isHidden() and not win._ppt_hidden.isHidden())

win._ppt_layout.setCurrentIndex(1)   # 备注页
app.processEvents()
check("PPT·备注页：隐藏每页张数/排列顺序；显示纸张方向/加框/隐藏页",
      win._ppt_spp.isHidden() and win._ppt_order.isHidden()
      and not win._ppt_orientation.isHidden()
      and not win._ppt_frame.isHidden() and not win._ppt_hidden.isHidden())

win._ppt_layout.setCurrentIndex(2)   # 大纲
app.processEvents()
check("PPT·大纲：隐藏每页张数/排列顺序/加框/隐藏页；显示纸张方向",
      win._ppt_spp.isHidden() and win._ppt_order.isHidden()
      and not win._ppt_orientation.isHidden()
      and win._ppt_frame.isHidden() and win._ppt_hidden.isHidden())

# 2) 图片
win._table.clearSelection()
win._table.selectRow(1)
app.processEvents()
check("图片：显示图片方向/份数/DPI；隐藏双面/双面模式/封面/页码/引擎/缩放/末尾空白",
      not win._edit_img_orientation.isHidden()
      and not win._edit_copies.isHidden() and not win._edit_dpi.isHidden()
      and win._edit_duplex.isHidden() and win._edit_duplex_mode.isHidden()
      and win._edit_simplex.isHidden() and win._edit_page_range.isHidden()
      and win._edit_engine.isHidden() and win._label_scale.isHidden()
      and win._edit_blank_tail.isHidden())

# 3) 多页 PDF：双面 ↔ 单面 动态显隐
win._table.clearSelection()
win._table.selectRow(2)
app.processEvents()
check("多页 PDF（双面）：显示双面/双面模式/封面/页码/缩放；隐藏引擎/图片方向/末尾空白",
      not win._edit_duplex.isHidden() and not win._edit_duplex_mode.isHidden()
      and not win._edit_simplex.isHidden() and not win._edit_page_range.isHidden()
      and not win._label_scale.isHidden()
      and win._edit_engine.isHidden() and win._edit_img_orientation.isHidden()
      and win._edit_blank_tail.isHidden())
win._edit_duplex.setCurrentIndex(1)  # 切到单面打印
app.processEvents()
check("多页 PDF 切到单面打印：双面模式与封面单独打印立即隐藏",
      win._edit_duplex_mode.isHidden() and win._edit_simplex.isHidden())

# 4) 单页 PDF
win._table.clearSelection()
win._table.selectRow(3)
app.processEvents()
check("单页 PDF：隐藏双面/双面模式/封面；显示页码/缩放",
      win._edit_duplex.isHidden() and win._edit_duplex_mode.isHidden()
      and win._edit_simplex.isHidden() and not win._edit_page_range.isHidden()
      and not win._label_scale.isHidden())

# 5) 含末尾空白页的 PDF
win._table.clearSelection()
win._table.selectRow(4)
app.processEvents()
check("检测到末尾空白页的 PDF：显示「排除末尾空白页」",
      not win._edit_blank_tail.isHidden() and win._edit_blank_tail.isEnabled())

# 6) Word 文档
win._table.clearSelection()
win._table.selectRow(5)
app.processEvents()
check("Word 文档：显示引擎与缩放；隐藏图片方向",
      not win._edit_engine.isHidden() and not win._label_scale.isHidden()
      and win._edit_img_orientation.isHidden())

# 7) 表格文件（缩放 / 选定区域 / 工作表 动态显隐）
win._table.clearSelection()
win._table.selectRow(6)
app.processEvents()
check("表格（默认 cols/active）：隐藏自定义缩放/选定区域/引擎/缩放/图片方向；显示工作表",
      win._xlsx_scale.isHidden() and win._xlsx_selection.isHidden()
      and not win._xlsx_worksheet.isHidden()
      and win._edit_engine.isHidden() and win._label_scale.isHidden()
      and win._edit_img_orientation.isHidden())
win._xlsx_fit.setCurrentIndex(0)     # 无缩放
app.processEvents()
check("表格切到无缩放：自定义缩放显示", not win._xlsx_scale.isHidden())
win._xlsx_range.setCurrentIndex(3)   # 选定区域
app.processEvents()
check("表格切到选定区域：选定区域显示", not win._xlsx_selection.isHidden())
win._xlsx_range.setCurrentIndex(1)   # 整个工作簿
app.processEvents()
check("表格切到整个工作簿：工作表与选定区域隐藏",
      win._xlsx_worksheet.isHidden() and win._xlsx_selection.isHidden())

# 8) 混选 Word + PPT：引擎隐藏；多选隐藏页码范围与封面
win._table.clearSelection()
win._table.selectRow(0)
win._table.selectRow(5)
# 使用 ExtendedSelection 显式选中第 0 行和第 5 行
from PySide6.QtCore import QItemSelectionModel  # noqa: E402
win._table.selectionModel().select(
    win._table.model().index(0, 0),
    QItemSelectionModel.Select | QItemSelectionModel.Rows)
app.processEvents()
check("混选 Word + PPT：隐藏引擎、页码范围、封面",
      win._edit_engine.isHidden() and win._edit_page_range.isHidden()
      and win._edit_simplex.isHidden())

print("\n" + "=" * 60)
print("演示文稿版式面板验收: " + ("全部通过 ✅" if ok_all else "存在失败 ❌"))
sys.exit(0 if ok_all else 1)
