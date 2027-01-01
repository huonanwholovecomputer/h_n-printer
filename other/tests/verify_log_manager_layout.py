# -*- coding: utf-8 -*-
"""验收脚本 · 日志管理窗左右布局（参照 C# LogsWindow，2027-01-01）。"""
import os
import shutil
import sys
import tempfile
import time

try:
    sys.stdout.reconfigure(encoding="utf-8", errors="replace")
except Exception:
    pass

REPO = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
LOCAL_TOOL = os.path.join(REPO, "local_print_tool")
TMP = tempfile.mkdtemp(prefix="hn_loglayout_")
os.environ["APPDATA"] = TMP
os.environ.setdefault("QT_QPA_PLATFORM", "offscreen")
sys.path.insert(0, LOCAL_TOOL)
os.chdir(LOCAL_TOOL)

from PySide6.QtWidgets import QApplication  # noqa: E402

app = QApplication.instance() or QApplication([])
from log_manager_dialog import LogManagerDialog  # noqa: E402

ok_all = True


def check(name, cond, detail=""):
    global ok_all
    if not cond:
        ok_all = False
    print(f"[{'PASS' if cond else 'FAIL'}] {name}" + (f"  -- {detail}" if detail else ""))


log_dir = os.path.join(TMP, "logs")
os.makedirs(log_dir, exist_ok=True)
for i, name in enumerate(("2027-01-01.log", "desktop-2027-01-01.log", "2026-12-31.log")):
    path = os.path.join(log_dir, name)
    with open(path, "w", encoding="utf-8") as f:
        f.write("示例日志行\n" * 60)
    ts = time.time() - i * 3600
    os.utime(path, (ts, ts))

dlg = LogManagerDialog(None, lambda: None, log_dir)
dlg.show()
for _ in range(10):
    app.processEvents()

check("窗口尺寸与最小尺寸对齐 C#：900×580 / min 700×460",
      dlg.width() == 900 and dlg.height() == 580
      and dlg.minimumWidth() == 700 and dlg.minimumHeight() == 460,
      f"{dlg.width()}x{dlg.height()} min {dlg.minimumWidth()}x{dlg.minimumHeight()}")
check("左侧文件列表 300px，位于右侧正文预览左边（左右布局）",
      dlg._table.parentWidget().width() == 300
      and dlg._table.mapTo(dlg, dlg._table.rect().topLeft()).x()
      < dlg._preview.mapTo(dlg, dlg._preview.rect().topLeft()).x(),
      f"left={dlg._table.parentWidget().width()} "
      f"x_table={dlg._table.mapTo(dlg, dlg._table.rect().topLeft()).x()} "
      f"x_preview={dlg._preview.mapTo(dlg, dlg._preview.rect().topLeft()).x()}")
check("左侧列表仿 C# ListBox：隐藏表头、单列两行（文件名 + 时间/大小）",
      dlg._table.columnCount() == 1 and dlg._table.isColumnHidden(0) is False
      and dlg._table.horizontalHeader().isVisible() is False
      and dlg._table.rowCount() == 3
      and "2027-01-01.log" in dlg._table.item(0, 0).text()
      and "\n" in dlg._table.item(0, 0).text()
      and ("KB" in dlg._table.item(0, 0).text() or " B" in dlg._table.item(0, 0).text()),
      repr(dlg._table.item(0, 0).text()) if dlg._table.rowCount() else "empty")
check("页头摘要显示日志目录与文件数/总大小",
      "日志目录：" in dlg._summary.text() and "共 3 个文件" in dlg._summary.text()
      and "KB" in dlg._summary.text(), dlg._summary.text())
check("Python 特有的设备/云端入口全部保留：设备下拉、刷新设备、范围、拉取、停止、后端日志",
      all(hasattr(dlg, a) for a in ("_dev_combo", "_btn_dev_refresh", "_range",
                                    "_btn_pull", "_btn_stop", "_btn_srv", "_btn_fe",
                                    "_btn_clear_local", "_btn_open")))
check("窗口仍是大尺寸功能窗（可最大化）且没有固定边框标志",
      bool(dlg.windowFlags() & __import__("PySide6.QtCore", fromlist=["Qt"]).Qt.WindowMaximizeButtonHint)
      and not (dlg.windowFlags() & __import__("PySide6.QtCore", fromlist=["Qt"]).Qt.MSWindowsFixedSizeDialogHint))

dlg.close()
print()
print("日志管理窗左右布局验收:", "全部通过 ✅" if ok_all else "存在失败 ❌")
shutil.rmtree(TMP, ignore_errors=True)
sys.exit(0 if ok_all else 1)
