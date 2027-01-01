# -*- coding: utf-8 -*-
"""验收脚本 · 安装包下载码专属窗口（对齐 C# 的大号下载码展示，2027-01-01）。

判定口径：
  ① 不再是普通消息框：下载码用大号（≥28px）加粗等宽字体居中显示；
  ② 有效期/状态/说明分区显示，复制按钮只在有码时可用，复制写入剪贴板并刷新状态；
  ③ 读取失败如实显示「取不到下载码」+ 原因，复制保持禁用；
  ④ 「读取下载码」可重新读取刷新；窗口属于小弹窗：禁拖拽放大 + 禁最大化；
  ⑤ 主窗口帮助菜单改走 _GUI.DownloadCodeDialog，读取经 _fetch_download_code_result。
"""
import os
import shutil
import sys
import tempfile

try:
    sys.stdout.reconfigure(encoding="utf-8", errors="replace")
except Exception:
    pass

REPO = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
LOCAL_TOOL = os.path.join(REPO, "local_print_tool")
_TMP = tempfile.mkdtemp(prefix="hn_dlcode_dlg_")
os.environ["APPDATA"] = _TMP
os.environ.setdefault("QT_QPA_PLATFORM", "offscreen")
sys.path.insert(0, LOCAL_TOOL)
os.chdir(LOCAL_TOOL)

from PySide6.QtCore import Qt  # noqa: E402
from PySide6.QtWidgets import QApplication  # noqa: E402

app = QApplication.instance() or QApplication([])
import gui  # noqa: E402

ok_all = True


def check(name, cond, detail=""):
    global ok_all
    if not cond:
        ok_all = False
    print(f"[{'PASS' if cond else 'FAIL'}] {name}" + (f"  -- {detail}" if detail else ""))


logs = []
calls = []


def fetch_ok():
    calls.append(1)
    if len(calls) == 1:
        return {"success": True, "code": "ABCD-EFGH", "mode": "permanent"}
    return {"success": True, "code": "WXYZ-1234", "expires_at": "2027-01-02 12:00:00"}


dlg = gui.DownloadCodeDialog(None, fetch_callback=fetch_ok,
                             log_callback=lambda: logs.append("copied"))
check("窗口标题为「安装包下载码」", dlg.windowTitle() == "安装包下载码")
check("下载码用大号（≥28px）加粗字体居中显示",
      dlg.code_label.text() == "ABCD-EFGH"
      and dlg.code_label.font().pixelSize() >= 28
      and dlg.code_label.font().bold() is True
      and dlg.code_label.alignment() & Qt.AlignHCenter,
      f"text={dlg.code_label.text()!r} px={dlg.code_label.font().pixelSize()} "
      f"bold={dlg.code_label.font().bold()}")
check("有效期单独显示且「永久」口径正确",
      dlg.validity_label.text() == "永不过期" and dlg.btn_copy.isEnabled() is True)
check("状态说明已读取；可用说明保留更新入口",
      "已读取当前安装包下载码" in dlg.status_label.text()
      and "检查更新" in dlg.availability_label.text())
check("小弹窗锁死拖拽放大、没有最大化按钮",
      bool(dlg.windowFlags() & Qt.MSWindowsFixedSizeDialogHint)
      and not (dlg.windowFlags() & Qt.WindowMaximizeButtonHint))
dlg._on_copy()
check("复制下载码写入剪贴板并更新状态、回调日志",
      QApplication.clipboard().text() == "ABCD-EFGH"
      and "已复制下载码：ABCD-EFGH" in dlg.status_label.text()
      and logs == ["copied"],
      f"clip={QApplication.clipboard().text()!r} logs={logs}")
dlg.btn_refresh.click()
check("「读取下载码」可重新读取并刷新大号码与有效期",
      len(calls) == 2 and dlg.code_label.text() == "WXYZ-1234"
      and dlg.validity_label.text() == "有效期至 2027-01-02 12:00:00",
      f"calls={len(calls)} code={dlg.code_label.text()!r} "
      f"valid={dlg.validity_label.text()!r}")
dlg.close()

dlg2 = gui.DownloadCodeDialog(None, fetch_callback=lambda: {
    "success": False, "message": "HTTP 403 无权限"})
check("取不到下载码：大号文字改为「取不到下载码」、原因写在状态行、复制禁用",
      dlg2.code_label.text() == "取不到下载码"
      and "HTTP 403 无权限" in dlg2.status_label.text()
      and dlg2.btn_copy.isEnabled() is False
      and "超级管理员" in dlg2.availability_label.text(),
      f"{dlg2.code_label.text()!r} / {dlg2.status_label.text()!r}")
dlg2.close()

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from _source_loader import read_gui_tree_text  # noqa: E402
_src = read_gui_tree_text()
check("主窗口帮助入口改走 _GUI.DownloadCodeDialog（不再用 QMessageBox 塞普通字号）",
      "_GUI.DownloadCodeDialog(" in _src and "def _fetch_download_code_result(self)" in _src
      and "clipboard().setText(code)" not in _src)

print()
print("安装包下载码窗口验收:", "全部通过 ✅" if ok_all else "存在失败 ❌")
shutil.rmtree(_TMP, ignore_errors=True)
sys.exit(0 if ok_all else 1)
