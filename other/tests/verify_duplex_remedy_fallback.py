# -*- coding: utf-8 -*-
"""验收 · 半成品补救成功/作废时原 job 找不到也要按台账快照收尾（Y7）。

复用真实 MainWindow mixin 方法 + 桩云端客户端，不真打印、不联网。
"""
import io
import os
import sys
import tempfile
import types

sys.stdout = io.TextIOWrapper(sys.stdout.buffer, encoding="utf-8", errors="replace",
                              line_buffering=True)

REPO = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
LOCAL_TOOL = os.path.join(REPO, "local_print_tool")
_SANDBOX = tempfile.mkdtemp(prefix="hn_remedy_fallback_")
os.environ["APPDATA"] = _SANDBOX
os.environ.setdefault("QT_QPA_PLATFORM", "offscreen")
sys.path.insert(0, LOCAL_TOOL)
os.chdir(LOCAL_TOOL)

from PySide6.QtWidgets import QApplication  # noqa: E402

_app = QApplication.instance() or QApplication([])

import gui  # noqa: E402
import duplex_remedy as R  # noqa: E402
from printer_config import PrinterConfig, PrintJob, TabSettings  # noqa: E402

ok_all = True


def check(name, cond, detail=""):
    global ok_all
    if not cond:
        ok_all = False
    print(f"[{'PASS' if cond else 'FAIL'}] {name}" + (f"  -- {detail}" if detail else ""))


class FakeClient:
    api_url = "https://example.invalid"
    auth_token = "tok"
    client_id = "cid-test"

    def __init__(self):
        self.success = []
        self.fail = []

    def report_success(self, tid, cfg):
        self.success.append((tid, dict(cfg)))

    def report_fail(self, tid, msg):
        self.fail.append((tid, msg))


class FakeStatusBar:
    def __init__(self):
        self.messages = []

    def showMessage(self, *a, **k):
        self.messages.append(a)


class Host:
    """只装配被测 mixin 方法需要的属性（不创建 QWidget）。"""

    _BOUND = (
        "_on_remedy_done", "_on_remedy_abandon", "_find_remedy_matches",
        "_find_jobs_for_remedy", "_report_remedy_item_fallback",
        "_report_job_result", "_remedy_order_numbers",
        "_refresh_remedy_action_text", "_reconcile_remedy_marks",
        "_check_duplex_remedy_startup",
    )

    def __init__(self, client):
        self._config = PrinterConfig()
        self._cloud_client = client
        self._remedy_worker = None
        self._remedy_mode = ""
        self._remedy_dialog = None
        self._remedy_action = None
        self._current_tab = "1"
        self._printing_tab_key = ""
        self._status_bar = FakeStatusBar()
        self.logs = []
        self.saves = []
        self.stages = []
        self.local_fail = []
        for name in self._BOUND:
            setattr(self, name,
                    types.MethodType(getattr(gui.MainWindow, name), self))
        self._log = self.logs.append
        self._save_config = lambda *a, **k: self.saves.append(1)
        self._report_order_stage = (
            lambda num, stage, reason="", restore=False:
            self.stages.append((num, stage, bool(restore))))
        self._report_local_order_failed = (
            lambda job_or_num, msg="": self.local_fail.append(
                (job_or_num if isinstance(job_or_num, str)
                 else getattr(job_or_num, "order_number", ""), msg)))
        self._ensure_duplex_dialog = lambda: None


def item(tid=0, order_number="", name="a.pdf", **extra):
    base = {
        "tab_key": "1", "task_id": tid, "order_id": 0,
        "order_number": order_number, "display_name": name,
        "file_path": f"/x/{name}", "copies": 1, "duplex": "on",
        "page_range": "", "page_count": 2, "is_admin_print": False,
    }
    base.update(extra)
    return base


def add_record(items):
    rec = R.make_record(
        stage=R.STAGE_PASS1_DONE, reason="unit", printer="Fake Print",
        sheet_count=1, total_sides=2, file_plans=[], items=items)
    return R.add(rec)


_orig_question = gui.QMessageBox.question
gui.QMessageBox.question = staticmethod(lambda *a, **k: gui.QMessageBox.Yes)

print("=== A. remedy success, job gone -> cloud report_success by snapshot ===")
client = FakeClient()
host = Host(client)
rec = add_record([
    item(tid=501, order_number="HN-501", owner_name="owner-x",
         is_admin_print=True, copies=2, page_count=4, duplex="on"),
    item(tid=0, order_number="HN-LOCAL-1", name="b.pdf"),
])
host._on_remedy_done(True, "done-msg", rec["id"])
check("A1 cloud task reported exactly once from item snapshot",
      len(client.success) == 1 and client.success[0][0] == 501,
      client.success)
_cfg = client.success[0][1] if client.success else {}
check("A2 snapshot config keeps copies/duplex/page_count/owner/is_admin",
      _cfg.get("copies") == 2 and _cfg.get("duplex") == "on"
      and _cfg.get("page_count") == 4
      and _cfg.get("owner_name") == "owner-x"
      and _cfg.get("is_admin_print") is True, _cfg)
check("A3 local-success item does not call local failure endpoint",
      host.local_fail == [], host.local_fail)
check("A4 ledger record resolved",
      (R.get(rec["id"]) or {}).get("state") == R.STATE_RESOLVED,
      (R.get(rec["id"]) or {}).get("state"))

print("=== B. remedy success, job found -> no duplicate cloud report ===")
client = FakeClient()
host = Host(client)
job = PrintJob(file_path="/x/a.pdf", display_name="a.pdf", copies=1,
               duplex="on", page_range="", page_count=2, task_id=501,
               order_id=91)
host._config.tabs["1"] = TabSettings(jobs=[job])
rec = add_record([item(tid=501, order_number="HN-501")])
job.remedy_pending = rec["id"]
host._on_remedy_done(True, "done-msg", rec["id"])
check("B1 job path reports cloud success once (fallback not doubled)",
      len(client.success) == 1 and client.success[0][0] == 501,
      client.success)
check("B2 job marked sent and remedy_pending cleared",
      job.sent is True and job.remedy_pending == "",
      (job.sent, job.remedy_pending))

print("=== C. remedy abandon, job gone -> cloud fail + local_order_status ===")
client = FakeClient()
host = Host(client)
rec = add_record([
    item(tid=502, order_number="HN-502"),
    item(tid=0, order_number="HN-LOCAL-2", name="b.pdf"),
])
host._on_remedy_abandon(rec["id"])
check("C1 cloud task reported failed once from snapshot",
      len(client.fail) == 1 and client.fail[0][0] == 502
      and bool(client.fail[0][1]), client.fail)
check("C2 local order routed to local_order_status failure path",
      len(host.local_fail) == 1
      and host.local_fail[0][0] == "HN-LOCAL-2"
      and bool(host.local_fail[0][1]), host.local_fail)
_stages = {(n, s) for n, s, _r in host.stages}
check("C3 order stage pass2_skipped still reported for both orders",
      ("HN-502", "pass2_skipped") in _stages
      and ("HN-LOCAL-2", "pass2_skipped") in _stages, host.stages)
check("C4 ledger record abandoned",
      (R.get(rec["id"]) or {}).get("state") == R.STATE_ABANDONED,
      (R.get(rec["id"]) or {}).get("state"))

print("=== D. remedy abandon, job found -> no duplicate fail report ===")
client = FakeClient()
host = Host(client)
job = PrintJob(file_path="/x/c.pdf", display_name="c.pdf", copies=1,
               duplex="on", page_range="", page_count=2, task_id=503,
               order_id=92)
host._config.tabs["1"] = TabSettings(jobs=[job])
rec = add_record([item(tid=503, order_number="HN-503", name="c.pdf")])
job.remedy_pending = rec["id"]
host._on_remedy_abandon(rec["id"])
check("D1 job path reports cloud fail once (fallback not doubled)",
      len(client.fail) == 1 and client.fail[0][0] == 503, client.fail)
check("D2 local fallback untouched when job found",
      host.local_fail == [], host.local_fail)
check("D3 job remedy_pending cleared", job.remedy_pending == "",
      job.remedy_pending)

gui.QMessageBox.question = _orig_question
print("\n" + ("PASS" if ok_all else "FAIL"))
sys.exit(0 if ok_all else 1)
