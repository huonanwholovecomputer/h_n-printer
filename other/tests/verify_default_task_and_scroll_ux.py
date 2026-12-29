# -*- coding: utf-8 -*-
"""Behavioral verification: default task options (color per-printer / N-up / collate),
spinbox wheel guard + stepper buttons (+/-0.1), and smooth scroll across dialogs.
"""
import io
import os
import sys
import tempfile

sys.stdout = io.TextIOWrapper(sys.stdout.buffer, encoding="utf-8", errors="replace",
                              line_buffering=True)

REPO = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
LOCAL_TOOL = os.path.join(REPO, "local_print_tool")
_TMP = tempfile.mkdtemp(prefix="hn_dt_scroll_")
os.environ["APPDATA"] = _TMP
os.environ.setdefault("QT_QPA_PLATFORM", "offscreen")
sys.path.insert(0, LOCAL_TOOL)
os.chdir(LOCAL_TOOL)

from PySide6.QtCore import QPoint, QPointF, Qt  # noqa: E402
from PySide6.QtGui import QWheelEvent  # noqa: E402
from PySide6.QtWidgets import QApplication, QAbstractSpinBox, QScrollArea  # noqa: E402

app = QApplication.instance() or QApplication([])

import gui  # noqa: E402
import paths  # noqa: E402
import printer_config as pc  # noqa: E402

gui.QMessageBox.question = staticmethod(lambda *a, **k: gui.QMessageBox.Yes)
gui.QMessageBox.warning = staticmethod(lambda *a, **k: gui.QMessageBox.Ok)
gui.QMessageBox.information = staticmethod(lambda *a, **k: gui.QMessageBox.Ok)

fails = []


def check(name, cond, detail=""):
    if not cond:
        fails.append(name)
    print(f"[{'PASS' if cond else 'FAIL'}] {name}" + (f"  -- {detail}" if detail else ""))


# 1. Config & per-printer default color mode precedence
cfg = pc.PrinterConfig()
cfg.printer_name = "MonoPrinterA"
check("DEFAULT_TASK_OPTIONS defaults: grayscale, nup=1, collate=True",
      pc.DEFAULT_TASK_OPTIONS["color_mode"] == "grayscale"
      and pc.DEFAULT_TASK_OPTIONS["pages_per_sheet"] == 1
      and pc.DEFAULT_TASK_OPTIONS["collate"] is True)
check("effective_default_color_mode defaults to grayscale",
      cfg.effective_default_color_mode() == "grayscale")
cfg.default_task_options = {"color_mode": "bw"}
check("global default_task_options color_mode applies when no per-printer override",
      cfg.effective_default_color_mode("MonoPrinterA") == "bw")
cfg.update_profile("ColorPrinterB", default_color_mode="color")
check("per-printer override takes precedence over global default",
      cfg.effective_default_color_mode("ColorPrinterB") == "color"
      and cfg.effective_default_color_mode("MonoPrinterA") == "bw")

cfg_path = os.path.join(_TMP, "cfg_rt.json")
cfg.save(cfg_path)
cfg2 = pc.PrinterConfig.load(cfg_path)
check("per-printer default_color_mode survives save/load round-trip",
      cfg2.get_profile("ColorPrinterB").default_color_mode == "color"
      and cfg2.effective_default_color_mode("ColorPrinterB") == "color")

# 2. SettingsWindow -> DefaultTaskOptionsPage UI, dirty tracking, save & reset
win = gui.MainWindow(config_path=paths.config_path())
win._cloud_client = None
win.show()
QApplication.processEvents()
check("initial window focus lands on print list table (_table), not printer combo",
      win.focusWidget() is win._table and win.focusWidget() is not win._printer_combo,
      f"focus={type(win.focusWidget()).__name__ if win.focusWidget() else None}")
win._config.printer_name = "QueueMono"
win._config.update_profile("QueueColor", supports_color=True)
win._config.update_profile("QueueMono", supports_color=False)

sw = gui.SettingsWindow(win)
sw.resize(860, 560)
sw.show()
sw.open_page("default_task")
QApplication.processEvents()

page = sw._current_page()
dlg = page._dlg
frame = sw._frames["default_task"]
check("SettingsWindow _nav and default_task QScrollArea have smooth scroll installed",
      getattr(sw._nav, "_hn_smooth_scroll_installed", False) is True
      and isinstance(frame, QScrollArea)
      and getattr(frame, "_hn_smooth_scroll_installed", False) is True)

check("DefaultTaskOptionsPage starts clean", page.is_dirty() is False)
# Change per-printer override for QueueColor -> color
q_idx = dlg._printer_queues.index("QueueColor")
dlg._printer_color_queue.setCurrentIndex(q_idx)
dlg._printer_color_mode.setCurrentIndex(3)  # 0=follow, 1=grayscale, 2=bw, 3=color
dlg._pages_per_sheet.setCurrentIndex(2)     # 4-up
dlg._collate.setCurrentIndex(1)             # uncollated
check("changing per-printer color / N-up / collate marks page dirty", page.is_dirty() is True)

sw._on_save_page()
check("saving writes per-printer default_color_mode and global N-up / collate",
      win._config.get_profile("QueueColor").default_color_mode == "color"
      and win._config.default_task_options.get("pages_per_sheet") == 4
      and win._config.default_task_options.get("collate") is False
      and page.is_dirty() is False,
      str((win._config.get_profile("QueueColor").default_color_mode, win._config.default_task_options)))

# Reset clears per-printer overrides and restores global defaults
dlg._on_reset()
check("reset restores color_mode=grayscale, nup=1, collate=True, overrides empty",
      dlg.values()["color_mode"] == "grayscale"
      and dlg.values()["pages_per_sheet"] == 1
      and dlg.values()["collate"] is True
      and all(v == "" for v in dlg.printer_color_overrides().values()))

# 3. Spinbox stepper buttons (+/- 0.1) & wheel guard (no value change on spinbox or its lineEdit)
cm_spins = [dlg._margin_spins[k] for k in ("margin_top_cm", "margin_bottom_cm",
                                           "margin_left_cm", "margin_right_cm")] + [dlg._header, dlg._footer]
check("all 6 cm spinboxes show UpDownArrows (no hidden button QSS) with singleStep=0.1",
      all(sp.buttonSymbols() == QAbstractSpinBox.UpDownArrows
          and "up-button" not in (sp.styleSheet() or "")
          and abs(sp.singleStep() - 0.1) < 1e-9 for sp in cm_spins))

sp_test = dlg._margin_spins["margin_right_cm"]
sp_test.setValue(0.50)
sp_test.stepUp()
check("stepUp increments margin by +0.10 cm", abs(sp_test.value() - 0.60) < 1e-6, f"{sp_test.value()}")
sp_test.stepDown()
check("stepDown decrements margin by -0.10 cm", abs(sp_test.value() - 0.50) < 1e-6, f"{sp_test.value()}")

# Focus the spinbox lineEdit and fire wheel events onto BOTH spinbox and its lineEdit
sp_test.setFocus()
QApplication.processEvents()
vbar = frame.verticalScrollBar()
vbar.setValue(0)
for target_w in (sp_test, sp_test.lineEdit()):
    ev = QWheelEvent(QPointF(8, 8), QPointF(target_w.mapToGlobal(QPoint(8, 8))),
                     QPoint(0, 0), QPoint(0, -120), Qt.NoButton, Qt.NoModifier,
                     Qt.NoScrollPhase, False)
    QApplication.sendEvent(target_w, ev)
QApplication.processEvents()
check("wheel over focused spinbox and its lineEdit does NOT modify value",
      abs(sp_test.value() - 0.50) < 1e-6, f"got={sp_test.value()}")

# Also verify all other spinboxes in SettingsWindow pages have wheel guard installed
all_spins_guarded = True
unguarded = []
for key in ("print_scale", "blank_split", "big_job_guard", "print_speed"):
    sw.open_page(key)
    p = sw._current_page()
    for sp in p.findChildren(QAbstractSpinBox):
        if not getattr(sp, "_hn_spin_wheel_disabled", False):
            all_spins_guarded = False
            unguarded.append((key, sp.objectName() or type(sp).__name__))
check("every spinbox across all SettingsWindow pages has wheel guard installed",
      all_spins_guarded, str(unguarded))

# 4. File intake inherits per-printer color_mode, N-up (eligible only), and collate
import fitz  # noqa: E402
pdf_path = os.path.join(_TMP, "sample_4p.pdf")
doc = fitz.open()
for i in range(4):
    doc.new_page().insert_text((72, 72), f"p{i + 1}")
doc.save(pdf_path)
doc.close()

img_path = os.path.join(_TMP, "sample.png")
from PIL import Image  # noqa: E402
Image.new("RGB", (64, 64), (255, 0, 0)).save(img_path)

win._queue_font_checks = lambda *a, **k: None
win._config.printer_name = "QueueColor"
win._config.update_profile("QueueColor", default_color_mode="color")
win._config.default_task_options = {"color_mode": "grayscale", "pages_per_sheet": 2, "collate": False}
win._add_files_to_table([pdf_path, img_path])
win._wait_staging_idle(30.0)

jobs = win._get_current_jobs()
pdf_job = next((j for j in jobs if j.file_path.lower().endswith(".pdf")), None)
img_job = next((j for j in jobs if j.file_path.lower().endswith(".png")), None)
check("new PDF inherits per-printer color_mode=color, pages_per_sheet=2, collate=False",
      pdf_job is not None and pdf_job.color_mode == "color"
      and pdf_job.pages_per_sheet == 2 and pdf_job.collate is False,
      str((getattr(pdf_job, "color_mode", None), getattr(pdf_job, "pages_per_sheet", None),
           getattr(pdf_job, "collate", None))))
check("new image inherits per-printer color_mode=color but keeps pages_per_sheet=1",
      img_job is not None and img_job.color_mode == "color"
      and img_job.pages_per_sheet == 1,
      str((getattr(img_job, "color_mode", None), getattr(img_job, "pages_per_sheet", None))))

# 5. Markdown file exposes 4 rendering engines in right-hand panel & triggers reconvert
md_path = os.path.join(_TMP, "notes.md")
with open(md_path, "w", encoding="utf-8") as f:
    f.write("# Hello\n\nTest markdown\n")

md_job = pc.PrintJob(file_path=md_path, page_count=1, duplex="off")
win._set_current_jobs([md_job])
win._rebuild_table()
reconv_calls = []
orig_reconv = win._restart_convert_for_engine_change
win._restart_convert_for_engine_change = lambda items: (reconv_calls.extend(items), len(items))[1]
try:
    win._table.selectRow(0)
    QApplication.processEvents()
    check("selecting .md shows engine selector with 4 Markdown engines",
          not win._edit_engine.isHidden() and win._edit_engine.isEnabled()
          and win._engine_dropdown_kind == "md"
          and win._edit_engine.count() == 4,
          f"hidden={win._edit_engine.isHidden()} kind={win._engine_dropdown_kind} cnt={win._edit_engine.count()}")
    # Switch from auto (0) to browser (2)
    win._edit_engine.setCurrentIndex(2)
    QApplication.processEvents()
    check("switching .md engine updates job.md_engine='browser' and triggers reconvert",
          win._get_current_jobs()[0].md_engine == "browser"
          and len(reconv_calls) == 1
          and win._table.item(0, win.COL_ENGINE).text() != "—",
          f"md_eng={win._get_current_jobs()[0].md_engine!r} cell={win._table.item(0, win.COL_ENGINE).text()!r} calls={reconv_calls}")
finally:
    win._restart_convert_for_engine_change = orig_reconv

# 6. Markdown converter automatic fallback chain: wkhtmltopdf -> browser -> reportlab
import converter as _conv  # noqa: E402
from unittest import mock  # noqa: E402

out_fb = os.path.join(_TMP, "md_fallback.pdf")
seen_fb = []
with mock.patch.object(_conv, "_convert_html_to_pdf", side_effect=RuntimeError("no wk")), \
     mock.patch.object(_conv, "_convert_html_via_browser",
                       side_effect=lambda h, o, math=False: seen_fb.append(("browser", math))), \
     mock.patch.object(_conv, "_convert_txt_to_pdf",
                       side_effect=lambda p, o: seen_fb.append(("txt", p))):
    _conv._convert_markdown_to_pdf(md_path, out_fb, "auto")
check("auto plain .md falls back wkhtmltopdf -> browser when wkhtmltopdf missing",
      seen_fb == [("browser", False)], str(seen_fb))

seen_fb.clear()
with mock.patch.object(_conv, "_convert_html_to_pdf", side_effect=RuntimeError("no wk")), \
     mock.patch.object(_conv, "_convert_html_via_browser", side_effect=RuntimeError("no edge")), \
     mock.patch.object(_conv, "_convert_txt_to_pdf",
                       side_effect=lambda p, o: seen_fb.append(("txt", p))):
    _conv._convert_markdown_to_pdf(md_path, out_fb, "auto")
check("auto plain .md falls back to built-in reportlab when both wkhtmltopdf and browser missing",
      seen_fb == [("txt", md_path)], str(seen_fb))

seen_fb.clear()
with mock.patch.object(_conv, "_convert_html_to_pdf", side_effect=RuntimeError("no wk")), \
     mock.patch.object(_conv, "_convert_html_via_browser", side_effect=RuntimeError("no edge")), \
     mock.patch.object(_conv, "_convert_txt_to_pdf",
                       side_effect=lambda p, o: seen_fb.append(("txt", p))):
    _conv._convert_markdown_to_pdf(md_path, out_fb, "browser")
check("browser mode falls back to reportlab when browser and wkhtmltopdf both fail",
      seen_fb == [("txt", md_path)], str(seen_fb))

page.mark_saved()
sw.close()
win._set_current_jobs([])
win.close()

print(f"\nSummary: {len(fails)} failures")
sys.exit(1 if fails else 0)
