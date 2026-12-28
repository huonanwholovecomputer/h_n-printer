# -*- coding: utf-8 -*-
"""验收 · 空白页拆单：单面组张数只算真正被拆出去的单面块（Y10 回归）

场景（现场口径）：
  A（2 页单面，独立文件） + 集合 { S（2 页单面）, D（3 页双面） }
拆单按块切：集合里混着双面 D ⇒ 整个集合留在后面，先打的只有 A 的 2 张。
旧实现把全量 stat 的 `simplex_sheets`（A 2 + S 2 = 4）拿去提示/扣 `_tray_sheets`，
文案和台账都多算 2 张。本脚本锁住：
  ① `_blank_split_decision` 的全量 Stat 仍按全量算（阈值/决定不变），并额外给出
     单面组自己的 Stat（2 张）；
  ② 拆单日志的单面/其余张数按各自实际统计；
  ③ `_wait_split_pickup` 文案、回执 payload、出纸槽扣减都按单面组实际张数；
  ④ `run()` 传给 `_wait_split_pickup` 的是单面组 Stat（不是全量 Stat）。

用法：python other/tests/verify_blank_split_bundle_sheets.py（exit 0 = 全绿）
"""
import io
import os
import sys
import tempfile

sys.stdout = io.TextIOWrapper(sys.stdout.buffer, encoding="utf-8", errors="replace",
                              line_buffering=True)

REPO = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
LOCAL_TOOL = os.path.join(REPO, "local_print_tool")
_SANDBOX = tempfile.mkdtemp(prefix="hn_blank_split_bundle_")
os.environ["APPDATA"] = _SANDBOX
os.environ.setdefault("QT_QPA_PLATFORM", "offscreen")
sys.path.insert(0, LOCAL_TOOL)
os.chdir(LOCAL_TOOL)

from PySide6.QtWidgets import QApplication  # noqa: E402

_app = QApplication.instance() or QApplication([])

import fitz  # noqa: E402
import gui  # noqa: E402
from printer_config import PrintJob, PrinterProfile  # noqa: E402

ok_all = True


def check(name, cond, detail=""):
    global ok_all
    if not cond:
        ok_all = False
    print(f"[{'PASS' if cond else 'FAIL'}] {name}"
          + (f"  -- {detail}" if detail else ""))


def make_pdf(name, pages):
    p = os.path.join(_SANDBOX, name)
    doc = fitz.open()
    for _ in range(pages):
        doc.new_page()
    doc.save(p)
    doc.close()
    return p


MANUAL = PrinterProfile(auto_duplex=False, capability_source="manual", manual_duplex=True,
                        first="odd", reverse_second=True, second_rotate_180=True)

A = make_pdf("A_2p.pdf", 2)
S = make_pdf("S_2p.pdf", 2)
D = make_pdf("D_3p.pdf", 3)


def make_job(path, duplex="off", bundle_id="", page_count=0):
    j = PrintJob(file_path=path, duplex=duplex, duplex_mode="long-edge",
                 page_count=page_count, display_name=os.path.basename(path))
    j.bundle_id = bundle_id
    return j


def rec(idx, job, path):
    return {"idx": idx, "job": job, "path": path, "temp_pdf": None, "copies": 1,
            "dpi": 200, "ori": "portrait", "duplex": job.duplex, "sides": 1, "key": ()}


def make_worker():
    return gui.PrintWorker(
        jobs=[], printer_name="Fake Print", duplex_mode="long-edge",
        keep_temp_pdf=False, render_dpi=200, manual_duplex_profile=MANUAL,
        blank_split_interactive=True, blank_split_ask=False,
        blank_split_threshold=0.40)


# ============================================================
# 1) _blank_split_decision：全量 Stat 保留，单面组单独 summarize
# ============================================================
print("=== 1) 判定与统计：拆单按块，单面组只算 A 的 2 张 ===")
_w = make_worker()
_logs = []
_w.log_message.connect(_logs.append)
_rA = rec(0, make_job(A, "off", page_count=2), A)
_rS = rec(1, make_job(S, "off", bundle_id="B1", page_count=2), S)
_rD = rec(2, make_job(D, "on", bundle_id="B1", page_count=3), D)
_dec = _w._blank_split_decision([_rA, _rS, _rD], [])
check("★ 集合 {S,D} 整块留在后面，单面组只有 A",
      _dec is not None and [r["idx"] for r in _dec[0]] == [0]
      and _dec[1] == {1, 2},
      str(_dec and ([r["idx"] for r in _dec[0]], _dec[1])))
check("全量 Stat 仍按全量算：6 张 / 5 空 / 4 张单面 / 2 张双面（阈值判定不受影响）",
      _dec is not None
      and (_dec[2].sheets, _dec[2].blanks,
           _dec[2].simplex_sheets, _dec[2].duplex_sheets) == (6, 5, 4, 2),
      str(_dec and _dec[2]))
check("★ 单面组 Stat 只算真正先打的 A：2 张 / 2 空 / simplex_sheets=2",
      _dec is not None and len(_dec) >= 4
      and (_dec[3].sheets, _dec[3].blanks,
           _dec[3].simplex_sheets, _dec[3].duplex_labels) == (2, 2, 2, ()),
      str(_dec and (_dec[3] if len(_dec) >= 4 else "缺少第 4 项")))
_split_logs = [s for s in _logs if "⇄ 拆成两次打印" in s]
check("★ 拆单日志的单面张数按实际 2 张（不是全量 simplex_sheets=4）",
      any("（2 张）→ 取走" in s for s in _split_logs)
      and not any("（4 张）→ 取走" in s for s in _split_logs),
      str(_split_logs))
check("日志的「其余」也按剩下两份 S+D 的实际 4 张统计",
      any("2 个其余文件（4 张）" in s for s in _split_logs), str(_split_logs))


# ============================================================
# 2) _wait_split_pickup：文案 / payload / 出纸槽扣减都按 2 张
# ============================================================
print("\n=== 2) 取纸提示与 _tray_sheets 扣减 ===")
_pick = make_worker()
_pick._tray_sheets = 10
_events = []
_pick.split_pickup.connect(
    lambda p: (_events.append(p), _pick.confirm_split_pickup(True)))
_orig_pending = gui.count_pending_print_jobs
gui.count_pending_print_jobs = lambda *a, **k: -1   # 探测不了队列 ⇒ 不等，立刻弹取纸
try:
    _ok = _pick._wait_split_pickup(_dec[3], _dec[3].simplex_sheets, 1)
finally:
    gui.count_pending_print_jobs = _orig_pending
check("★ 回执 payload 的 sheets=2（不是全量 4）",
      _events and _events[0].get("sheets") == 2 and _events[0].get("files") == 1,
      str(_events))
check("取纸提示按单面组统计：共 2 张纸（不是全单 6 张）",
      _events and "共 2 张纸" in str(_events[0].get("hint") or ""),
      str(_events[0].get("hint") if _events else ""))
check("★ 已取走 ⇒ _tray_sheets 只扣 2 张：10 → 8（旧实现会扣成 6）",
      _ok is True and _pick._tray_sheets == 8,
      f"ok={_ok} tray={_pick._tray_sheets}")


# ============================================================
# 3) run()：传给 _wait_split_pickup 的是单面组 Stat
# ============================================================
print("\n=== 3) run() 串联：_wait_split_pickup 收到单面组 Stat ===")
_jobs = [make_job(A, "off", page_count=2),
         make_job(S, "off", bundle_id="B1", page_count=2),
         make_job(D, "on", bundle_id="B1", page_count=3)]
_run_w = gui.PrintWorker(
    jobs=_jobs, printer_name="Fake Print", duplex_mode="long-edge",
    keep_temp_pdf=False, render_dpi=200, manual_duplex_profile=MANUAL,
    blank_split_interactive=True, blank_split_ask=False,
    blank_split_threshold=0.40)
_pickup_calls = []
_run_logs = []
_run_w.log_message.connect(_run_logs.append)
_run_w._print_grouped = lambda recs, o, t: (o, t, len(recs), 0)
_run_w._print_manual_batch = lambda *a, **k: (True, "桩：手动双面批次打完", 0)
_run_w._wait_split_pickup = (
    lambda stat, sheets, files: (_pickup_calls.append((stat, sheets, files)) or True))
_orig_converter = gui.get_converter
gui.get_converter = lambda *a, **k: None
try:
    _run_w.run()
finally:
    gui.get_converter = _orig_converter
check("★ run() 只调用一次取纸，且传入 Stat.sheets=2 / simplex_sheets=2",
      len(_pickup_calls) == 1
      and _pickup_calls[0][0] is not None
      and (_pickup_calls[0][0].sheets, _pickup_calls[0][0].simplex_sheets) == (2, 2),
      str([(s.sheets, s.simplex_sheets) for s, _a, _b in _pickup_calls]))
check("★ run() 传给 _wait_split_pickup 的 sheets=2、files=1",
      len(_pickup_calls) == 1
      and _pickup_calls[0][1] == 2 and _pickup_calls[0][2] == 1,
      str(_pickup_calls and _pickup_calls[0][1:]))
check("run() 的日志同样写单面 2 张",
      any("（2 张）→ 取走" in s for s in _run_logs),
      [s for s in _run_logs if "拆成两次" in s])


print("\n" + ("=" * 60))
print("全部通过" if ok_all else "有失败项")
sys.exit(0 if ok_all else 1)
