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
check("打印内容四档：幻灯片 / 讲义 / 备注页 / 大纲",
      win._ppt_layout.count() == 4
      and [win._ppt_layout.itemText(i) for i in range(4)] == list(_gui.PPT_LAYOUT_LABELS))
check("每页幻灯片数六档：1/2/3/4/6/9",
      win._ppt_spp.count() == 6
      and [win._ppt_spp.itemText(i) for i in range(6)] == list(_gui.PPT_SLIDES_PER_PAGE_LABELS))
check("讲义顺序两档：水平 / 垂直", win._ppt_order.count() == 2)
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
check("默认值：幻灯片 / 每页 4 张 / 水平 / 不加框 / 不隐藏",
      win._ppt_layout.currentIndex() == 0 and win._ppt_spp.currentIndex() == 3
      and win._ppt_order.currentIndex() == 0 and not win._ppt_frame.isChecked()
      and not win._ppt_hidden.isChecked())
check("打印内容=幻灯片 时 每页张数/讲义顺序 灰掉（不写回无关键）",
      not win._ppt_spp.isEnabled() and not win._ppt_order.isEnabled())

print("\n=== ③ 改版式 → 写 job.ppt_options + render_dirty（不立即重导） ===")
win._ppt_layout.setCurrentIndex(1)   # 讲义
app.processEvents()
check("切到讲义：每页张数/顺序变可用",
      win._ppt_spp.isEnabled() and win._ppt_order.isEnabled())
check("job.ppt_options 写入 handouts 一套（其余补默认）",
      tab.jobs[0].ppt_options.get("layout") == "handouts"
      and tab.jobs[0].ppt_options.get("slides_per_page") == 4
      and tab.jobs[0].ppt_options.get("handout_order") == "horizontal")
check("改版式只置 render_dirty（不立刻清缓存/重导）",
      tab.jobs[0].render_dirty is True and not tab.jobs[0].cached_pdf)
win._ppt_spp.setCurrentIndex(4)      # 6 张
win._ppt_order.setCurrentIndex(1)    # 垂直
win._ppt_frame.click()
app.processEvents()
check("每页 6 张 / 垂直 / 加框 都写进 job.ppt_options",
      tab.jobs[0].ppt_options.get("slides_per_page") == 6
      and tab.jobs[0].ppt_options.get("handout_order") == "vertical"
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
                           "handout_order": "vertical", "frame_slides": True,
                           "print_hidden": True}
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

print("\n" + "=" * 60)
print("演示文稿版式面板验收: " + ("全部通过 ✅" if ok_all else "存在失败 ❌"))
sys.exit(0 if ok_all else 1)
