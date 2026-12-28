# -*- coding: utf-8 -*-
"""R4：攒批第 1 趟在入叠前失败，任务不能被吞、标签页不能挂死。

覆盖：
  ① `_print_stack_pass1` 合并 PDF 失败（返回 False）/ 合并抛异常（异常兜底）：
     还没有发 `stack_entry_planned`，主线程纸叠里找不到 seq ⇒ worker.run() 必须对
     deferred 中每个任务发 `job_finished(False, 原因)`、累计 fail_count，并让
     all_finished 带上非零失败数（主线程据此走普通失败收尾，而非「攒批中」早退）。
  ② 已经发过 `stack_entry_planned` 后第 1 趟才失败：仍走原 `stack_entry_done`
     机制，**不能**误发 job_finished 把已入叠任务判失败。
  ③ 主窗口：未入叠失败（fail_count>0 且 seq 不在纸叠里 / `stack_entry_done`
     找不到 entry）走普通失败收尾并清掉攒批上下文；已入叠后的失败保持攒批分支。

跑法：
    PYTHONPATH= PYTHONIOENCODING=utf-8 QT_QPA_PLATFORM=offscreen \
        python other/tests/verify_stack_entry_preplan_failure.py
"""
import os
import shutil
import sys
import tempfile
import types

_SANDBOX = tempfile.mkdtemp(prefix="hn_stack_preplan_")
os.environ["APPDATA"] = _SANDBOX
os.environ.setdefault("QT_QPA_PLATFORM", "offscreen")

REPO = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
LOCAL_TOOL = os.path.join(REPO, "local_print_tool")
sys.path.insert(0, LOCAL_TOOL)
os.chdir(LOCAL_TOOL)

_ok = []
_fail = []


def check(name, cond, detail=""):
    if cond:
        _ok.append(name)
        print(f"  [PASS] {name}")
    else:
        _fail.append(name)
        print(f"  [FAIL] {name}" + (f"  ← {detail}" if detail else ""))


from PySide6.QtWidgets import QApplication  # noqa: E402

_app = QApplication.instance() or QApplication([])

import gui  # noqa: E402
import paths  # noqa: E402
import pdf_printer  # noqa: E402
import duplex_stack  # noqa: E402
from printer_config import PrintJob, PrinterProfile, TabSettings  # noqa: E402
from reportlab.lib.pagesizes import A4  # noqa: E402
from reportlab.pdfgen import canvas  # noqa: E402


def make_pdf(name, pages):
    path = os.path.join(_SANDBOX, name)
    c = canvas.Canvas(path, pagesize=A4)
    for i in range(pages):
        c.drawString(72, 760, f"{name} page {i + 1}")
        c.showPage()
    c.save()
    return path


PDF4 = make_pdf("preplan4.pdf", 4)
PDF2 = make_pdf("preplan2.pdf", 2)
MANUAL = PrinterProfile(
    auto_duplex=False, capability_source="manual", manual_duplex=True,
    first="odd", reverse_second=True, second_rotate_180=True,
    verified_at="2026-12-28 20:00:00", verified_by="R4",
    stack_capacity=90)


def make_job(path, name, task_id=0):
    return PrintJob(file_path=path, copies=1, duplex="on", duplex_mode="long-edge",
                    page_range="", page_count=0, task_id=task_id, order_id=task_id,
                    display_name=name)


def new_rec():
    return {"planned": [], "entry_done": [], "finished": [], "all": [], "logs": [],
            "stalled": []}


def connect(w, rec):
    w.log_message.connect(rec["logs"].append)
    w.stack_entry_planned.connect(rec["planned"].append)
    w.stack_entry_done.connect(
        lambda seq, ok, msg, n: rec["entry_done"].append((seq, ok, msg, n)))
    w.job_finished.connect(
        lambda idx, ok, msg: rec["finished"].append((idx, ok, msg)))
    w.job_stalled.connect(
        lambda idx, msg, r: rec["stalled"].append((idx, msg, r)))
    w.all_finished.connect(lambda s, f: rec["all"].append((s, f)))


def make_worker(jobs, out_pdf, seq=1):
    return gui.PrintWorker(
        jobs=jobs, printer_name="Fake Print", duplex_mode="long-edge",
        keep_temp_pdf=False, render_dpi=200, manual_duplex_profile=MANUAL,
        stack_mode=True, stack_out_pdf=out_pdf, stack_seq=seq,
        stack_rotate=True)


_orig = {n: getattr(gui, n) for n in
         ("print_pdf", "print_plan_pass", "wait_for_output", "get_converter",
          "count_pending_print_jobs")}
_orig_merge = pdf_printer.merge_pdfs
_orig_start = gui.PrintWorker.start


def _stub_no_print():
    def _boom(*a, **k):
        raise AssertionError("测试不应触达真打印入口")
    gui.print_pdf = _boom
    gui.print_plan_pass = _boom
    gui.wait_for_output = _boom
    gui.get_converter = lambda: object()
    gui.count_pending_print_jobs = lambda printer="": 0


try:
    print("── ① 合并 PDF 失败（返回 False）→ deferred 每个任务 job_finished(False) ──")
    _stub_no_print()
    pdf_printer.merge_pdfs = lambda paths, out: (False, "桩：合并失败")
    jobs = [make_job(PDF4, "A.pdf", 11), make_job(PDF2, "B.pdf", 12)]
    rec = new_rec()
    w = make_worker(jobs, os.path.join(_SANDBOX, "entry_0001.pdf"))
    connect(w, rec)
    w.run()
    check("①-a 没有发 stack_entry_planned（确实没入叠）",
          rec["planned"] == [], rec["planned"])
    check("①-b 两个 deferred 任务都收到 job_finished(False, 原因)",
          len(rec["finished"]) == 2
          and all(ok is False for _i, ok, _m in rec["finished"])
          and all("合并失败" in _m for _i, _ok, _m in rec["finished"]),
          rec["finished"])
    check("①-c all_finished 累计失败数=2（不是 (0,0)）",
          rec["all"] and rec["all"][-1] == (0, 2), rec["all"])
    check("①-d 没有把失败的未入叠任务发成 job_stalled",
          rec["stalled"] == [], rec["stalled"])
    check("①-e stack_entry_done 若发也只允许失败且不声明成功",
          all(ok is False for _s, ok, _m, _n in rec["entry_done"]),
          rec["entry_done"])

    print("── ② 合并抛异常（异常兜底，仍未入叠）→ 同样按失败收尾 ──")
    def _merge_boom(paths, out):
        raise RuntimeError("桩：合并异常")
    pdf_printer.merge_pdfs = _merge_boom
    jobs2 = [make_job(PDF2, "C.pdf", 21)]
    rec2 = new_rec()
    w2 = make_worker(jobs2, os.path.join(_SANDBOX, "entry_0002.pdf"), seq=2)
    connect(w2, rec2)
    w2.run()
    check("②-a 异常前未发 planned", rec2["planned"] == [], rec2["planned"])
    check("②-b 异常分支的 stack_entry_done 记为 False（没有假成功）",
          rec2["entry_done"] and rec2["entry_done"][-1][1] is False,
          rec2["entry_done"])
    check("②-c 任务仍收到 job_finished(False) 且 fail_count=1",
          len(rec2["finished"]) == 1 and rec2["finished"][0][1] is False
          and rec2["all"][-1] == (0, 1),
          (rec2["finished"], rec2["all"]))

    print("── ③ 已入叠后第 1 趟失败（plan_ok=False）→ 只走 stack_entry_done ──")
    def _merge_copy(paths, out):
        shutil.copyfile(paths[0], out)
        return True, "桩：已合并"
    pdf_printer.merge_pdfs = _merge_copy
    gui.print_plan_pass = lambda plan, path, printer, which, **kw: (
        False, "桩：第 1 趟失败")
    jobs3 = [make_job(PDF4, "D.pdf", 31)]
    rec3 = new_rec()
    w3 = make_worker(jobs3, os.path.join(_SANDBOX, "entry_0003.pdf"), seq=3)
    connect(w3, rec3)
    w3.run()
    check("③-a 已发 stack_entry_planned（已入叠）",
          len(rec3["planned"]) == 1 and rec3["planned"][0].get("seq") == 3,
          rec3["planned"])
    check("③-b 只发 stack_entry_done(False)，禁止误发 job_finished 把已入叠任务判失败",
          len(rec3["finished"]) == 0 and rec3["entry_done"]
          and rec3["entry_done"][-1][1] is False,
          (rec3["finished"], rec3["entry_done"]))
    check("③-c 已入叠失败仍保持 all_finished=(0,0)（不累计普通失败）",
          rec3["all"][-1] == (0, 0), rec3["all"])
    check("③-d 已入叠失败不发 job_stalled、也不假报成功",
          rec3["stalled"] == [] and not any(
              ok for _i, ok, _m in rec3["finished"]),
          rec3["stalled"])

    print("── ④ 主窗口：未入叠失败走普通失败收尾并清掉攒批上下文 ──")
    _win = gui.MainWindow(config_path=paths.config_path())
    _win._cloud_client = None
    _win._log = lambda *a, **k: None
    _win._save_config = lambda *a, **k: None
    _win._sync_stack_button = lambda: None
    _win._refresh_stack_dialog = lambda: None
    _win._drain_auto_print_retry = lambda: None
    _win._drain_stack_entry_queue = lambda: None
    _win._drain_stack_wait_queue = lambda: None
    _win._tick_keepalive = lambda **k: None
    _win._config.printer_name = "Fake Print"
    _win._stack = duplex_stack.DuplexStack(capacity=90, printer_name="Fake Print")
    _job4 = make_job(PDF2, "E.pdf", 41)
    _win._config.tabs["1"] = TabSettings(jobs=[_job4])
    _win._flat_jobs = [_job4]
    _win._stack_pending_ctx = {"seq": 7, "tab_key": "1"}
    _win._stack_entry_unentered_fail = None
    _win._worker = types.SimpleNamespace(_stack_mode=True)
    _reported = []
    _win._report_job_result = (
        lambda job, ok, msg, **k: _reported.append((ok, msg)))
    _warns4 = []
    _orig_warn = gui.QMessageBox.warning
    gui.QMessageBox.warning = staticmethod(
        lambda *a, **k: _warns4.append(tuple(str(x) for x in a if isinstance(x, str))))
    try:
        _win._on_all_finished(0, 1)
    finally:
        gui.QMessageBox.warning = _orig_warn
    check("④-a 失败批次不再早退成「攒批中」（状态是失败收尾）",
          "失败 1" in _win._status_label.text()
          and "攒批中" not in _win._status_label.text()
          and not getattr(_win, "_all_printed", True),
          _win._status_label.text())
    check("④-b 攒批上下文已清空，不会挂住下一单",
          not getattr(_win, "_stack_pending_ctx", None),
          getattr(_win, "_stack_pending_ctx", None))
    check("④-c 未入叠失败不会被误写成 job_stalled / remedy_pending",
          not getattr(_job4, "remedy_pending", ""), _job4.remedy_pending)

    print("── ⑤ 主窗口：stack_entry_done 找不到 entry 的失败也按未入叠失败处理 ──")
    _job5 = make_job(PDF2, "F.pdf", 51)
    _win._config.tabs["1"].jobs = [_job5]
    _win._flat_jobs = [_job5]
    _win._stack_pending_ctx = {"seq": 8, "tab_key": "1"}
    _win._stack_entry_unentered_fail = None
    _win._worker = types.SimpleNamespace(_stack_mode=True)
    _reported5 = []
    _win._report_job_result = (
        lambda job, ok, msg, **k: _reported5.append((ok, msg)))
    _win._on_stack_entry_done(8, False, "桩：合并 PDF 失败", 0)
    check("⑤-a 找不到 entry 的失败点被记录，没有动纸叠/没有 taint",
          bool(getattr(_win, "_stack_entry_unentered_fail", None))
          and _win._stack.count == 0,
          getattr(_win, "_stack_entry_unentered_fail", None))
    _warns5 = []
    gui.QMessageBox.warning = staticmethod(
        lambda *a, **k: _warns5.append(tuple(str(x) for x in a if isinstance(x, str))))
    try:
        _win._on_all_finished(0, 0)
    finally:
        gui.QMessageBox.warning = _orig_warn
    check("⑤-b 未入叠失败即使 fail_count=0 也补发任务失败并走普通失败文案",
          len(_reported5) == 1 and _reported5[0][0] is False
          and "失败 1" in _win._status_label.text()
          and "攒批中" not in _win._status_label.text(),
          (_reported5, _win._status_label.text()))

    print("── ⑥ 主窗口：已入叠后的失败仍保持攒批分支（不误判失败） ──")
    _job6 = make_job(PDF2, "G.pdf", 61)
    _win._config.tabs["1"].jobs = [_job6]
    _win._flat_jobs = [_job6]
    _entry6 = duplex_stack.StackEntry(
        seq=9, title="G", tab_key="1", page_count=2, sheet_count=1,
        state=duplex_stack.STATE_PRINTING, pdf="entry_0009.pdf",
        file_plans=[{"label": "G.pdf", "pages": [1, 2], "duplex": True}],
        tasks=[{"task_id": 0, "display_name": "G.pdf", "file_path": PDF2}])
    _win._stack.add(_entry6)
    _win._stack_pending_ctx = {"seq": 9, "tab_key": "1"}
    _win._stack_entry_unentered_fail = None
    _win._worker = types.SimpleNamespace(_stack_mode=True)
    _reported6 = []
    _win._report_job_result = (
        lambda job, ok, msg, **k: _reported6.append((ok, msg)))
    _win._on_all_finished(0, 0)
    check("⑥-a 已入叠的 (0,0) 仍进入攒批分支（显示攒批中、不报任务失败）",
          "攒批中" in _win._status_label.text()
          and "失败" not in _win._status_label.text()
          and _reported6 == [],
          (_win._status_label.text(), _reported6))
    check("⑥-b 纸叠里的该单没有被当成未入叠失败",
          _win._stack.find(9) is _entry6
          and not getattr(_win, "_stack_entry_unentered_fail", None),
          (_win._stack.find(9), getattr(_win, "_stack_entry_unentered_fail", None)))
finally:
    pdf_printer.merge_pdfs = _orig_merge
    for _k, _v in _orig.items():
        setattr(gui, _k, _v)
    gui.PrintWorker.start = _orig_start

print()
print(f"PASS {len(_ok)}  FAIL {len(_fail)}")
if _fail:
    print("存在失败 ❌")
    sys.exit(1)
print("全部通过 ✅")
