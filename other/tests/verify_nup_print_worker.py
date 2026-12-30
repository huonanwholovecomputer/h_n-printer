# -*- coding: utf-8 -*-
"""验收 · PrintWorker 的 N-up 实际打印链路（4.9.3 发布阻断回归）

2026-12-30 发布 4.9.3 前发现：print_worker 仍按旧接口调用 build_nup_pdf
（传 pages_per_sheet / out_path / selected_pages 并按二元组解包），但当前
nup_layout.build_nup_pdf 的契约是 (src_pdf, out_pdf, pages_per_sheet, *,
page_indices=...) -> str。结果任何 N-up 任务在打印阶段都会抛 TypeError 不出纸；
verify_nup_layout.py 只直接测拼版函数，没有覆盖 Worker 调用链。

本脚本用真实 PDF + Oh 真 PrintWorker.run()（只桩掉打印机提交）验证：
  1. 10 页 4-up 整份 → 交给打印机的是 3 页 PDF，1-10 页全部保留；
  2. 10 页 4-up + 页码范围 2-9 → 交给打印机的是 2 页 PDF，只含 2-9 页，
     且不会把原页码范围再传给打印机二次截断；
  3. 4 页 4-up 请求双面 → 折成 1 个物理页，单页硬闸门把 duplex 降为 off。
"""
from __future__ import annotations

import os
import shutil
import sys
import tempfile

ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
LOCAL_TOOL = os.path.join(ROOT, "local_print_tool")
SANDBOX = tempfile.mkdtemp(prefix="hn_nup_worker_")
os.environ["APPDATA"] = SANDBOX
os.environ.setdefault("QT_QPA_PLATFORM", "offscreen")
os.environ["HN_NO_ENGINE_PROBE"] = "1"
sys.path.insert(0, LOCAL_TOOL)
os.chdir(LOCAL_TOOL)

from PySide6.QtWidgets import QApplication  # noqa: E402

_app = QApplication.instance() or QApplication([])

import fitz  # noqa: E402
import gui  # noqa: E402
from printer_config import PrintJob  # noqa: E402

fails: list[str] = []


def check(name: str, cond: bool, detail="") -> None:
    if not cond:
        fails.append(name)
    print(f"[{'PASS' if cond else 'FAIL'}] {name}" + (f"  -- {detail}" if detail and not cond else ""))


def make_pdf(path: str, pages: int) -> None:
    doc = fitz.open()
    try:
        for i in range(1, pages + 1):
            page = doc.new_page(width=595, height=842)
            page.insert_text((72, 100), f"PAGE-{i:02d}", fontsize=24)
        doc.save(path)
    finally:
        doc.close()


src = os.path.join(SANDBOX, "src10.pdf")
make_pdf(src, 10)

captured: dict = {}


def fake_print_pdf(**kwargs):
    captured.update(kwargs)
    doc = fitz.open(kwargs["pdf_path"])
    try:
        captured["pages"] = len(doc)
        captured["text"] = "\n".join(page.get_text() for page in doc)
    finally:
        doc.close()
    return True, "ok"


saved = {name: getattr(gui, name) for name in (
    "get_converter", "wait_for_output", "count_pending_print_jobs", "print_pdf")}
try:
    gui.get_converter = lambda: object()
    gui.wait_for_output = lambda *a, **k: {
        "drained": True, "queue_seconds": 0.0, "margin_seconds": 0.0, "detail": ""}
    gui.count_pending_print_jobs = lambda *a, **k: -1
    gui.print_pdf = fake_print_pdf

    def run_case(pages_per_sheet=4, page_range="", duplex="off", page_count=10):
        captured.clear()
        job = PrintJob(
            file_path=src, copies=1, duplex=duplex, duplex_mode="long-edge",
            page_range=page_range, page_count=page_count,
            pages_per_sheet=pages_per_sheet, display_name=os.path.basename(src))
        worker = gui.PrintWorker(
            jobs=[job], printer_name="Fake Print", duplex_mode="long-edge",
            keep_temp_pdf=False, render_dpi=200)
        logs: list[str] = []
        finished: list[tuple] = []
        all_finished: list[tuple] = []
        worker.log_message.connect(logs.append)
        worker.job_finished.connect(lambda i, ok, msg: finished.append((i, ok, msg)))
        worker.all_finished.connect(lambda ok, fail: all_finished.append((ok, fail)))
        worker.run()
        return captured.copy(), finished, all_finished, logs, int(worker._tray_sheets)

    cap, fin, allf, logs, tray = run_case()
    check("① 4-up 整份：任务成功完成", fin == [(0, True, "ok")] and allf == [(1, 0)],
          f"finished={fin} all={allf} logs={logs[-3:]}")
    check("① 4-up 整份：10 页折成 3 个物理页交给打印机", cap.get("pages") == 3,
          f"pages={cap.get('pages')}")
    check("① 4-up 整份：1-10 页一页不少",
          all(f"PAGE-{i:02d}" in cap.get("text", "") for i in range(1, 11)),
          repr(cap.get("text", ""))[:120])
    check("① 4-up 整份：打印阶段不再重复传页码范围", cap.get("page_range") == "",
          repr(cap.get("page_range")))
    check("① 4-up 整份：出纸槽台账记 3 张（不是原始 10 页）", tray == 3,
          f"tray={tray}")

    cap, fin, allf, logs, tray = run_case(page_range="2-9")
    check("② 4-up + 页码范围 2-9：任务成功且只生成 2 个物理页",
          fin == [(0, True, "ok")] and cap.get("pages") == 2,
          f"finished={fin} pages={cap.get('pages')} logs={logs[-3:]}")
    check("② 页码范围只拼入选中的 2-9 页",
          all(f"PAGE-{i:02d}" in cap.get("text", "") for i in range(2, 10))
          and "PAGE-01" not in cap.get("text", "")
          and "PAGE-10" not in cap.get("text", ""),
          repr(cap.get("text", ""))[:160])
    check("② 拼版已应用范围，不再把 2-9 传给打印层二次截断",
          cap.get("page_range") == "", repr(cap.get("page_range")))
    check("② 出纸槽台账记 2 张（页码范围与拼版都生效）", tray == 2, f"tray={tray}")

    cap, fin, allf, logs, tray = run_case(page_range="1-4", duplex="on", page_count=4)
    check("③ 4 页 4-up 请求双面：折成 1 个物理页后触发单页硬闸门（duplex=off）",
          fin == [(0, True, "ok")] and cap.get("pages") == 1 and cap.get("duplex") == "off",
          f"finished={fin} pages={cap.get('pages')} duplex={cap.get('duplex')!r}")
    check("③ 单页硬闸门仍保留全部 4 页内容",
          all(f"PAGE-{i:02d}" in cap.get("text", "") for i in range(1, 5)),
          repr(cap.get("text", ""))[:120])
    check("③ 单页 4-up 出纸槽台账记 1 张（不是原始 4 页）", tray == 1, f"tray={tray}")
finally:
    for name, value in saved.items():
        setattr(gui, name, value)
    shutil.rmtree(SANDBOX, ignore_errors=True)

print(f"\nSummary: {len(fails)} failures")
sys.exit(1 if fails else 0)
