# -*- coding: utf-8 -*-
"""L2-4：补救台账落盘失败（save 返回 False）不许被吞掉。

体检结论：duplex_remedy.add() 里 `save(recs)` 的返回值被丢弃 ⇒ 补救计划没落盘，
add() 照样返回一条"看起来成功"的记录，调用方把 id 写进 job.remedy_pending；
下次启动读台账找不到这条 ⇒ 「半成品补救」窗里没有它、纸却已经算"记过了"。

判据（实现改坏就红）：
  · add() 不看 save() 返回值 → ①-a/①-b 红
  · _keep_stack_stall() 不检查 add() 结果 → ③ 红
  · _on_stack_flush_done() 在没落盘时仍写 remedy_pending → ④-b 红

跑法：
    PYTHONPATH= PYTHONIOENCODING=utf-8 PYTHONUTF8=1 \
        C:/Users/Administrator/AppData/Local/Programs/Python/Python312/python.exe \
        other/tests/verify_remedy_save_failure.py
"""
import os
import sys
import tempfile

_SANDBOX = tempfile.mkdtemp(prefix="hn_remedy_save_")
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
import duplex_remedy  # noqa: E402


def make_pdf(path, pages):
    from reportlab.pdfgen import canvas as _canvas
    c = _canvas.Canvas(path, pagesize=(595, 842))
    for i in range(pages):
        c.setFont("Helvetica", 20)
        c.drawString(72, 700, f"page {i + 1}")
        c.showPage()
    c.save()
    return path


def mk_entry(seq, title, pdf, n_pages, state, task_id=0):
    return duplex_stack.StackEntry(
        seq=seq, title=title, tab_key="1", order_id=0,
        order_number=f"HN{seq:04d}", page_count=n_pages,
        sheet_count=(n_pages + 1) // 2, state=state, rotate=True,
        created_at="2026-11-17 10:00:00", pdf=os.path.basename(pdf),
        file_plans=[{"label": title, "pages": list(range(1, n_pages + 1)),
                     "duplex": True, "second_rotate": True}],
        tasks=[{"task_id": task_id, "display_name": title, "file_path": "",
                "copies": 1, "duplex": "on", "page_range": "",
                "page_count": n_pages, "tab_key": "1"}],
    )


print("── ① 纯逻辑：save() 失败 ⇒ add() 不得假装成功 ──")
_real_save = duplex_remedy.save
try:
    duplex_remedy.save = lambda recs: False
    before = len(duplex_remedy.pending())
    rec = duplex_remedy.add(duplex_remedy.make_record(
        stage=duplex_remedy.STAGE_PASS1_DONE, reason="单元测试",
        printer="Fake Print", sheet_count=1, total_sides=2,
        items=[{"task_id": 1}], file_plans=[]))
    after = len(duplex_remedy.pending())
    check("①-a save() 返回 False 时 add() 返回空（不能给调用方一个假 id）",
          not rec or not rec.get("id"), rec)
    check("①-b 台账里没有多出这条（磁盘上确实没写）", after == before,
          f"{before} -> {after}")
    check("①-c add() 读不到它（get 返回 None）",
          duplex_remedy.get("") is None and duplex_remedy.get(
              (rec or {}).get("id") or "") is None)
finally:
    duplex_remedy.save = _real_save

print("── ② 正向对照：save() 正常时 add() 照常成功（防「一律返回空」的假修复）──")
rec_ok = duplex_remedy.add(duplex_remedy.make_record(
    stage=duplex_remedy.STAGE_PASS1_DONE, reason="正向对照",
    printer="Fake Print", sheet_count=1, total_sides=2, items=[{"task_id": 2}],
    file_plans=[]))
check("②-a 有 id", isinstance(rec_ok, dict) and bool(rec_ok.get("id")), rec_ok)
check("②-b 能从盘上读回", bool(duplex_remedy.get((rec_ok or {}).get("id") or "")))

print("── ③ 运行期：_keep_stack_stall 在 save 失败时返回 None ──")
win = gui.MainWindow(config_path=paths.config_path())
win._cloud_client = None
win._log = lambda *a, **k: None
win._config.printer_name = "Fake Print"
st = duplex_stack.DuplexStack(capacity=90, printer_name="Fake Print")
st.new_batch("savefail1")
bdir = duplex_stack.batch_dir(paths.duplex_stack_dir(), st.batch_id)
os.makedirs(bdir, exist_ok=True)
p1 = make_pdf(os.path.join(bdir, "entry_0001.pdf"), 2)
p2 = make_pdf(os.path.join(bdir, "entry_0002.pdf"), 2)
e1 = mk_entry(1, "A", p1, 2, duplex_stack.STATE_PRINTING, task_id=11)
e2 = mk_entry(2, "B", p2, 2, duplex_stack.STATE_PRINTING, task_id=12)
st.add(e1)
st.add(e2)
win._stack = st
before3 = len(duplex_remedy.pending())
try:
    duplex_remedy.save = lambda recs: False
    rec3 = win._keep_stack_stall([e1, e2], bdir, "攒批第 2 趟失败：boom")
finally:
    duplex_remedy.save = _real_save
check("③-a 返回 None（调用方据此退回「按失败收尾」，不得写 remedy_pending）",
      rec3 is None, rec3)
check("③-b 台账没有多出记录", len(duplex_remedy.pending()) == before3,
      f"{before3} -> {len(duplex_remedy.pending())}")

print("── ④ 运行期：没落盘 ⇒ 收尾不写 remedy_pending，任务按失败上报 ──")
job = gui.PrintJob(file_path="", display_name="A", copies=1)
job.task_id = 11
win._config.tabs["1"] = gui.TabSettings(jobs=[job])
win._config.tabs["1"].frozen = False
reported = []
win._report_job_result = lambda j, ok, msg, **k: reported.append((ok, msg))
warn = []
gui.QMessageBox.warning = staticmethod(lambda *a, **k: warn.append(
    tuple(str(x) for x in a if isinstance(x, str))))
win._stack = st
win._stack_flush_snapshot = [e1, e2]
win._stack_flush_worker = None
try:
    duplex_remedy.save = lambda recs: False
    win._on_stack_flush_done(False, pdf_printer.PARTIAL_MARKER + "整叠第 2 趟失败：boom", 0)
    crashed = None
except Exception as e:  # noqa: BLE001
    crashed = f"{type(e).__name__}: {e}"
finally:
    duplex_remedy.save = _real_save
check("④-a 收尾不抛异常", crashed is None, crashed)
check("④-b 没有给任务写一个盘上不存在的 remedy_pending",
      not str(getattr(job, "remedy_pending", "") or "").strip(),
      getattr(job, "remedy_pending", ""))
check("④-c 退回「按失败上报」（没证据就别让任务停在补救状态）",
      any(ok is False for ok, _m in reported), reported)

print("── ⑤ 静态兜底：add() 检查了 save() 的返回值 ──")
_src = open(os.path.join(LOCAL_TOOL, "duplex_remedy.py"), "r", encoding="utf-8").read()
_blk = _src.split("def add(", 1)[1].split("\ndef ", 1)[0]
check("⑤-a add() 里 save() 的结果被用来判定成败",
      ("if not save(" in _blk) or ("saved = save(" in _blk and "if not saved" in _blk),
      _blk[-400:])

print("── ⑥ 运行期：worker 的 add() 返回 {} ⇒ 兜底占位记录、不得汇总成全部成功 ──")
from printer_config import PrintJob, PrinterProfile  # noqa: E402
from reportlab.lib.pagesizes import A4  # noqa: E402
from reportlab.pdfgen import canvas as _canvas  # noqa: E402

_pdf6 = os.path.join(_SANDBOX, "r3_stall.pdf")
_c = _canvas.Canvas(_pdf6, pagesize=A4)
for _i in range(4):
    _c.drawString(72, 760, f"page {_i + 1}")
    _c.showPage()
_c.save()
_MANUAL = PrinterProfile(
    auto_duplex=False, capability_source="manual", manual_duplex=True,
    first="odd", reverse_second=True, second_rotate_180=True,
    verified_at="2026-12-28 20:00:00", verified_by="R3")

_orig_print = {n: getattr(gui, n) for n in
               ("print_pdf", "print_plan_pass", "wait_for_output", "get_converter",
                "count_pending_print_jobs")}
_orig_ask = gui.PrintWorker._ask_operator_to_flip
_orig_wait_pass1 = gui.PrintWorker._wait_pass1_output
_orig_wait_prev = gui.PrintWorker._wait_prev_pass2_gate
try:
    gui.print_pdf = lambda **kw: (True, "桩：单次提交")
    gui.print_plan_pass = lambda plan, path, printer, which, **kw: (
        True, f"桩：第 {which} 趟")
    gui.wait_for_output = lambda *a, **k: {
        "drained": True, "queue_seconds": 0.0, "margin_seconds": 0.0}
    gui.get_converter = lambda: object()
    gui.count_pending_print_jobs = lambda printer="": 0
    gui.PrintWorker._wait_pass1_output = lambda self, pages, timeout=120.0: {
        "drained": True, "queue_seconds": 0.0, "interrupted": False, "detail": ""}
    gui.PrintWorker._ask_operator_to_flip = lambda self, *a, **k: False
    gui.PrintWorker._wait_prev_pass2_gate = lambda self: (True, "")

    _job = PrintJob(file_path=_pdf6, copies=1, duplex="on", duplex_mode="long-edge",
                    page_count=4, display_name="r3.pdf")
    _w = gui.PrintWorker(
        jobs=[_job], printer_name="Fake Print", duplex_mode="long-edge",
        keep_temp_pdf=False, render_dpi=200, manual_duplex_profile=_MANUAL)
    _got = {"stalled": [], "finished": [], "all": [], "logs": []}
    _w.log_message.connect(_got["logs"].append)
    _w.job_stalled.connect(
        lambda idx, msg, rec: _got["stalled"].append((idx, msg, rec)))
    _w.job_finished.connect(
        lambda idx, ok, msg: _got["finished"].append((idx, ok, msg)))
    _w.all_finished.connect(lambda s, f: _got["all"].append((s, f)))
    try:
        duplex_remedy.save = lambda recs: False
        _w.run()
    finally:
        duplex_remedy.save = _real_save
    _rec6 = (_got["stalled"] or [(0, "", {})])[0][2] or {}
    check("⑥-a add() 返回 {} 时仍发 job_stalled（占位记录 id 为空，不是 None）",
          len(_got["stalled"]) == 1 and isinstance(_rec6, dict)
          and not _rec6.get("id") and _got["finished"] == [],
          f"stalled={_got['stalled']} finished={_got['finished']}")
    check("⑥-b 兜底占位记录带 reason/stage/fallback（可识别、可人工核对）",
          bool(_rec6.get("reason")) and bool(_rec6.get("stage"))
          and bool(_rec6.get("fallback")),
          _rec6)
    check("⑥-c 合批 PDF 已复制到兜底目录（finally 没删）",
          bool(_rec6.get("fallback")) and os.path.isfile(str(_rec6.get("fallback"))),
          _rec6.get("fallback"))
    check("⑥-d 日志明确写出台账记录失败 + 人工核对",
          any("半成品台账记录失败" in s for s in _got["logs"])
          and any("人工核对" in s for s in _got["logs"]),
          _got["logs"][-4:])

    _win3 = gui.MainWindow(config_path=paths.config_path())
    _win3._cloud_client = None
    _win3._config.printer_name = "Fake Print"
    _win3._flat_jobs = [_job]
    _win3._stack_pending_ctx = {}
    _win3._batch_stalled = False
    _win3._remedy_action = None
    _win3._remedy_dialog = None
    _win3._log = lambda *a, **k: None
    _win3._save_config = lambda *a, **k: None
    _win3._drain_auto_print_retry = lambda: None
    _win3._drain_stack_entry_queue = lambda: None
    _win3._drain_stack_wait_queue = lambda: None
    _msg6 = _got["stalled"][0][1] if _got["stalled"] else ""
    _win3._on_job_stalled(0, _msg6, _rec6)
    check("⑥-e rid='' 时也置 _batch_stalled=True，且不写不存在的 remedy_pending",
          bool(getattr(_win3, "_batch_stalled", False))
          and not str(getattr(_job, "remedy_pending", "") or ""),
          (getattr(_win3, "_batch_stalled", None),
           getattr(_job, "remedy_pending", None)))
    _warn6 = []
    _orig_warn6 = gui.QMessageBox.warning
    gui.QMessageBox.warning = staticmethod(
        lambda *a, **k: _warn6.append(tuple(str(x) for x in a if isinstance(x, str))))
    try:
        _win3._on_all_finished(0, 0)
    finally:
        gui.QMessageBox.warning = _orig_warn6
    check("⑥-f 汇总文案不得出现「全部成功」/「已完成打印并回报成功」",
          "全部成功" not in _win3._status_label.text()
          and "已完成打印并回报成功" not in _win3._status_label.text()
          and "半成品" in _win3._status_label.text(),
          _win3._status_label.text())
    check("⑥-g 收尾弹窗走半成品分支（不是无条件成功）",
          bool(_warn6) and any("半成品" in " ".join(x) for x in _warn6), _warn6[:2])
finally:
    for _k, _v in _orig_print.items():
        setattr(gui, _k, _v)
    gui.PrintWorker._ask_operator_to_flip = _orig_ask
    gui.PrintWorker._wait_pass1_output = _orig_wait_pass1
    gui.PrintWorker._wait_prev_pass2_gate = _orig_wait_prev

print()
print(f"PASS {len(_ok)}  FAIL {len(_fail)}")
if _fail:
    print("存在失败 ❌")
    sys.exit(1)
print("全部通过 ✅")
