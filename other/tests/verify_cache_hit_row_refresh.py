# -*- coding: utf-8 -*-
"""验收脚本 · 缓存命中的文件必须与「真正转换」走同一条收尾（2026-12-05 现场 bug）

现场（用户截图 v4.8.0）：把一份打过一次的 .xls 再拖进来，日志照常打出
    📦 缓存命中: <文件名>.xls → 1 页 (MD5=a498afa5...)
列表里「页数 / 方向 / 费用」都更新了，可是：

  ① 「单/双面」列永远停在「检测中」 —— `_duplex_cell_text` 只有在 page_count>0 时才给
     生效值，而缓存命中分支回写页数后**没有**调 `_set_duplex_cell`；
  ② 右侧「编辑选中任务」面板还停在"页数未知"的样子 —— 双面亮着、还挂着
     「分两趟打印 · 中途需翻纸」，1 页文件看着就像要翻面（没调
     `_refresh_edit_panel_after_convert`）；
  ③ 1 页文件的双面请求没有归一化成单面 —— `_on_convert_finished` 有这一步，缓存命中没有。

根因是同一个：**真转换**与**缓存命中**是"PDF 到手"这同一个事实的两个入口，原先各写一套
收尾，于是每加一项都只补了一边（2026-10-28 漏 blank_tail、2026-12-05 漏单/双面）。

本脚本钉住：
  ① 两个入口收尾后，「单/双面」列 / 页数 / 方向 / 费用 / 右侧面板逐项一致；
  ② 1 页命中缓存 ⇒ 单/双面显示「单面」、job.duplex 归一化成 off、面板双面控件灰掉；
  ③ .xls 走的是同一条路（现场就是这个格式）；
  ④ 变异自证：把 `_set_duplex_cell` 换成空实现 ⇒ ★ 断言必须变红（证明测的是真调用）。

    python tests/verify_cache_hit_row_refresh.py     # exit 0 = 全绿
"""
import hashlib
import io
import os
import shutil
import sys
import tempfile

sys.stdout = io.TextIOWrapper(sys.stdout.buffer, encoding="utf-8", errors="replace",
                              line_buffering=True)

REPO = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
LOCAL_TOOL = os.path.join(REPO, "local_print_tool")

_SANDBOX = tempfile.mkdtemp(prefix="hn_cache_refresh_")
os.environ["APPDATA"] = _SANDBOX                  # 用户数据目录 → 沙箱（不碰真实配置）
os.environ.setdefault("QT_QPA_PLATFORM", "offscreen")
sys.path.insert(0, LOCAL_TOOL)
os.chdir(LOCAL_TOOL)

from PySide6.QtCore import QItemSelectionModel  # noqa: E402
from PySide6.QtWidgets import QApplication  # noqa: E402

_app = QApplication.instance() or QApplication([])

import converter as _converter  # noqa: E402
# 引擎可用性探测会真的 Dispatch Word/WPS COM（离屏里慢且会拉起 wps.exe 残留）→ 桩掉
_converter.get_available_engines = lambda: {"word": True, "wps": True, "libreoffice": True}

import gui  # noqa: E402
import paths  # noqa: E402
import xlsx_printer  # noqa: E402
from cloud_client import cache_engine_for, pdf_cache_key  # noqa: E402
from printer_config import PrintJob, TabSettings  # noqa: E402

# offscreen 下没人能回答模态框 → 一律自动回「是/好」
gui.QMessageBox.question = staticmethod(lambda *a, **k: gui.QMessageBox.Yes)
gui.QMessageBox.warning = staticmethod(lambda *a, **k: gui.QMessageBox.Ok)
gui.QMessageBox.information = staticmethod(lambda *a, **k: gui.QMessageBox.Ok)

ok_all = True


def check(name, cond, detail=""):
    global ok_all
    if not cond:
        ok_all = False
    print(f"[{'PASS' if cond else 'FAIL'}] {name}" + (f"  -- {detail}" if detail else ""))


def section(title):
    print(f"\n=== {title} ===")


def method_body(src: str, header: str) -> str:
    """按缩进切出一个方法体（从 header 所在行到第一个缩进 <= 它的非空行为止）。"""
    i = src.find(header)
    if i < 0:
        return ""
    line_start = src.rfind("\n", 0, i) + 1
    base = len(src[line_start:i]) - len(src[line_start:i].lstrip())
    out = []
    pos = src.find("\n", i) + 1
    while 0 <= pos < len(src):
        end = src.find("\n", pos)
        line = src[pos:] if end < 0 else src[pos:end]
        if line.strip() and (len(line) - len(line.lstrip())) <= base:
            break
        out.append(line)
        if end < 0:
            break
        pos = end + 1
    return "\n".join(out)


from reportlab.lib.pagesizes import A4  # noqa: E402
from reportlab.pdfgen import canvas  # noqa: E402


def make_pdf(name: str, pages: int) -> str:
    path = os.path.join(_SANDBOX, name)
    c = canvas.Canvas(path, pagesize=A4)
    for i in range(pages):
        c.drawString(72, 760, f"{name} page {i + 1}")
        c.showPage()
    c.save()
    return path


PDF1 = make_pdf("one_page.pdf", 1)
PDF2 = make_pdf("two_pages.pdf", 2)
check("测试素材：1 页 / 2 页真 PDF",
      os.path.getsize(PDF1) > 300 and os.path.getsize(PDF2) > 300)

win = gui.MainWindow(config_path=paths.config_path())
win.resize(1400, 900)
win.show()
_app.processEvents()


def seed(jobs):
    tab = TabSettings()
    tab.jobs = jobs
    win._config.tabs = {"1": tab}
    win._current_tab = "1"
    win._config.active_tab = "1"
    win._rebuild_table()
    win._refresh_tab_display()
    _app.processEvents()
    return jobs


def select_row(row: int):
    win._table.clearSelection()
    win._table.selectionModel().select(
        win._table.model().index(row, 0),
        QItemSelectionModel.Select | QItemSelectionModel.Rows)
    _app.processEvents()
    win._on_table_selection()
    _app.processEvents()


def put_cache(src_path: str, pdf_path: str, engine: str = "word") -> tuple[str, str]:
    """把一份 PDF 冒充成"上一次转换留下的缓存"，返回 (源文件 MD5, 缓存 PDF 路径)。"""
    md5 = hashlib.md5(open(src_path, "rb").read()).hexdigest()
    cdir = paths.pdf_cache_dir()
    os.makedirs(cdir, exist_ok=True)
    key = pdf_cache_key(md5, "auto",
                        cache_engine_for(src_path, engine, win._effective_md_engine()))
    dst = os.path.join(cdir, key + ".pdf")
    shutil.copy2(pdf_path, dst)
    return md5, dst


def make_src(name: str, body: bytes) -> str:
    path = os.path.join(_SANDBOX, name)
    with open(path, "wb") as f:
        f.write(body)
    return path


def row_state(row: int, job) -> dict:
    """一行 + 右侧面板的"可见事实"（两个入口收尾后必须逐项相等）。"""
    item = lambda col: (win._table.item(row, col).text()
                        if win._table.item(row, col) is not None else "")
    return {
        "duplex_cell": item(win.COL_DUPLEX),
        "pages_cell": item(win.COL_PAGES),
        "orient_cell": item(win.COL_ORIENT),
        "cost_cell": item(win.COL_COST),
        "job_duplex": job.duplex,
        "job_duplex_mode": job.duplex_mode,
        "job_page_count": job.page_count,
        "job_blank_tail": job.blank_tail,
        "panel_total_pages": win._edit_page_range._total_pages,
        "panel_duplex_enabled": win._edit_duplex.isEnabled(),
    }


# ══════════════════════════════════════════════════════════════════
# ① 2 页文件命中缓存：单/双面列 + 右侧面板都要跟上
# ══════════════════════════════════════════════════════════════════
section("① 缓存命中（2 页）→ 单/双面列与右侧面板按生效值刷新")

DOCX2 = make_src("缓存命中_两页.docx", b"PK\x03\x04 fake docx body: cache-hit 2p")
_md5_2, _cached_2 = put_cache(DOCX2, PDF2)
jobs = seed([PrintJob(file_path=DOCX2, copies=1, duplex="on", duplex_mode="long-edge",
                      page_count=0, engine="word", display_name="缓存命中_两页.docx")])
select_row(0)
check("① 缓存命中前：单/双面列是「检测中」（页数未知）",
      win._table.item(0, win.COL_DUPLEX).text() == "检测中",
      repr(win._table.item(0, win.COL_DUPLEX).text()))
check("① 缓存命中前：面板总页数 0、双面可用（= 用户截图里那种「未转换」样子）",
      win._edit_page_range._total_pages == 0 and win._edit_duplex.isEnabled() is True,
      f"total={win._edit_page_range._total_pages} duplex_enabled={win._edit_duplex.isEnabled()}")

win._start_convert_worker(0, DOCX2, "word")
_app.processEvents()
_job2 = jobs[0]
check("★ ① 缓存命中后：单/双面列立刻变成「双面(长边)」（不再停在「检测中」）",
      win._table.item(0, win.COL_DUPLEX).text() == "双面(长边)",
      repr(win._table.item(0, win.COL_DUPLEX).text()))
check("① 缓存命中后：页数 / 方向 / 费用也更新（这几格本来就是好的，别回退）",
      win._pages_cell_text(_job2) == "2"
      and win._table.item(0, win.COL_ORIENT).text() == "竖"
      and "¥" in win._table.item(0, win.COL_COST).text(),
      f"pages={win._pages_cell_text(_job2)!r} "
      f"orient={win._table.item(0, win.COL_ORIENT).text()!r} "
      f"cost={win._table.item(0, win.COL_COST).text()!r}")
check("★ ① 缓存命中后：面板总页数跟到 2（不是仍停在 0）",
      win._edit_page_range._total_pages == 2, str(win._edit_page_range._total_pages))

# ══════════════════════════════════════════════════════════════════
# ② 1 页文件命中缓存：双面请求归一化成单面（单页硬闸门）
# ══════════════════════════════════════════════════════════════════
section("② 缓存命中（1 页 + 请求双面）→ 生效值「单面」，请求值归一化成 off")

DOCX1 = make_src("缓存命中_一页.docx", b"PK\x03\x04 fake docx body: cache-hit 1p")
_md5_1, _cached_1 = put_cache(DOCX1, PDF1)
jobs = seed([PrintJob(file_path=DOCX1, copies=1, duplex="on", duplex_mode="long-edge",
                      page_count=0, engine="word", display_name="缓存命中_一页.docx")])
select_row(0)
win._start_convert_worker(0, DOCX1, "word")
_app.processEvents()
_job1 = jobs[0]
check("★ ② 1 页命中缓存 ⇒ 单/双面列「单面」",
      win._table.item(0, win.COL_DUPLEX).text() == "单面",
      repr(win._table.item(0, win.COL_DUPLEX).text()))
check("★ ② 1 页命中缓存 ⇒ job.duplex 被归一化成 off（与真转换同一口径）",
      _job1.duplex == "off", str(_job1.duplex))
check("② 费用按「1 张单面」计价",
      f"1张×{win._config.simplex_price:.2f}" in win._table.item(0, win.COL_COST).text(),
      repr(win._table.item(0, win.COL_COST).text()))
check("★ ② 面板：1 页 ⇒ 双面控件灰掉（不再亮着「分两趟打印 · 中途需翻纸」）",
      win._edit_duplex.isEnabled() is False, str(win._edit_duplex.isEnabled()))

# ══════════════════════════════════════════════════════════════════
# ③ .xls 命中缓存（现场那个格式）
# ══════════════════════════════════════════════════════════════════
section("③ .xls 命中缓存（用户现场）→ 同一条收尾")

XLS = make_src("表格附件.xls", b"\xd0\xcf\x11\xe0\xa1\xb1\x1a\xe1 fake xls body")
jobs = seed([PrintJob(file_path=XLS, copies=1, duplex="on", duplex_mode="long-edge",
                      page_count=0, engine="word", display_name="表格附件.xls")])
select_row(0)
_orig_find = xlsx_printer.find_cached_pdf
xlsx_printer.find_cached_pdf = lambda *a, **k: _cached_1      # 冒充 Excel 上一次的产物
try:
    win._start_convert_worker(0, XLS, "word")
    _app.processEvents()
finally:
    xlsx_printer.find_cached_pdf = _orig_find
_jobx = jobs[0]
check("③ 前提：确实吃的是缓存（cached_pdf 指向那份 PDF）",
      _jobx.cached_pdf == _cached_1, repr(_jobx.cached_pdf))
check("★ ③ .xls 命中缓存 ⇒ 单/双面列不再是「检测中」",
      win._table.item(0, win.COL_DUPLEX).text() == "单面",
      repr(win._table.item(0, win.COL_DUPLEX).text()))
check("★ ③ .xls 命中缓存 ⇒ 1 页双面请求同样归一化成单面",
      _jobx.duplex == "off", str(_jobx.duplex))

# ══════════════════════════════════════════════════════════════════
# ④ 两个入口同一口径：真转换 vs 缓存命中，收尾结果逐项相等
# ══════════════════════════════════════════════════════════════════
section("④ 真转换 ⟷ 缓存命中：同一份事实必须收出同一行")

DOCX_C = make_src("真转换.docx", b"PK\x03\x04 fake docx body: real convert")
jobs = seed([PrintJob(file_path=DOCX_C, copies=1, duplex="on", duplex_mode="long-edge",
                      page_count=0, engine="word", display_name="真转换.docx")])
select_row(0)
win._on_convert_finished(0, DOCX_C, PDF2, 2, "portrait", "")
_app.processEvents()
_state_conv = row_state(0, jobs[0])

DOCX_H = make_src("命中缓存.docx", b"PK\x03\x04 fake docx body: cache hit")
put_cache(DOCX_H, PDF2)                      # 同一份 2 页 PDF 冒充缓存产物
jobs = seed([PrintJob(file_path=DOCX_H, copies=1, duplex="on", duplex_mode="long-edge",
                      page_count=0, engine="word", display_name="命中缓存.docx")])
select_row(0)
win._start_convert_worker(0, DOCX_H, "word")
_app.processEvents()
_state_hit = row_state(0, jobs[0])

_diff = {k: (_state_conv[k], _state_hit[k]) for k in _state_conv
         if _state_conv[k] != _state_hit[k]}
check("★ ④ 两个入口的「单/双面 · 页数 · 方向 · 费用 · 页数归一化 · 面板」逐项一致",
      not _diff, f"不一致：{_diff}")
check("★ ④ 真转换那一行也没被这次抽公共收尾改坏（2 页仍按双面长边）",
      _state_conv["duplex_cell"] == "双面(长边)" and _state_conv["job_duplex"] == "on",
      str(_state_conv))

# ══════════════════════════════════════════════════════════════════
# ⑤ 变异自证：把 _set_duplex_cell 换空实现 ⇒ 缓存命中的行又停在「检测中」
# ══════════════════════════════════════════════════════════════════
section("⑤ 变异自证：★ 断言确实依赖收尾里的那次 _set_duplex_cell")

DOCX_M = make_src("变异.docx", b"PK\x03\x04 fake docx body: mutation")
put_cache(DOCX_M, PDF2)
jobs = seed([PrintJob(file_path=DOCX_M, copies=1, duplex="on", duplex_mode="long-edge",
                      page_count=0, engine="word", display_name="变异.docx")])
select_row(0)
_orig_set_duplex = gui.MainWindow._set_duplex_cell
gui.MainWindow._set_duplex_cell = lambda self, row, job: None
try:
    win._start_convert_worker(0, DOCX_M, "word")
    _app.processEvents()
finally:
    gui.MainWindow._set_duplex_cell = _orig_set_duplex
check("★ ⑤ 变异后缓存命中的行确实停在「检测中」（证明 ① 的断言读的就是那次刷新）",
      win._table.item(0, win.COL_DUPLEX).text() == "检测中",
      repr(win._table.item(0, win.COL_DUPLEX).text()))

# ══════════════════════════════════════════════════════════════════
# ⑥ 静态：两个入口共用同一份收尾，缓存命中分支不许自己再写一套
# ══════════════════════════════════════════════════════════════════
section("⑥ 静态：缓存命中与真转换共用一个收尾（防止下次又只补一边）")

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from _source_loader import read_gui_tree_text  # noqa: E402
_SRC = read_gui_tree_text().replace("_GUI.", "")
_START = method_body(_SRC, "def _start_convert_worker(")
_CONV = method_body(_SRC, "def _on_convert_finished(")
_SETTLE = method_body(_SRC, "def _settle_pdf_ready(")
check("★ ⑥ 存在公共收尾 `_settle_pdf_ready`", bool(_SETTLE))
check("★ ⑥ 缓存命中分支（_start_convert_worker）调它",
      "_settle_pdf_ready(" in _START)
check("★ ⑥ 真转换分支（_on_convert_finished）也调它",
      "_settle_pdf_ready(" in _CONV)
check("★ ⑥ 缓存命中分支不再自己刷页数/费用（一套口径，别再复制一遍）",
      "_set_pages_cell(" not in _START and "_recalc_row_cost(" not in _START,
      f"pages={_START.count('_set_pages_cell(')} cost={_START.count('_recalc_row_cost(')}")
check("⑥ 公共收尾里仍然是无条件刷面板（旧「只在单页归一化时刷」的特例门不许回来）",
      "self._refresh_edit_panel_after_convert(target_row)" in _SETTLE)

print("\n" + ("=" * 60))
print("结果：" + ("全部通过" if ok_all else "存在失败项"))
try:
    win.close()
except Exception:
    pass
sys.exit(0 if ok_all else 1)
