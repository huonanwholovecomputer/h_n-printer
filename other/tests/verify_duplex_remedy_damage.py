# -*- coding: utf-8 -*-
"""验收 · 补救台账损坏不得被静默当成「已结清」并清掉 remedy_pending（Y8）。

覆盖：load_status 区分 missing/empty/ok/corrupt、损坏时 logger.warning、
strict=True 抛异常、损坏后 damaged 粘性；GUI 对账在损坏时保留 job 标记、
启动时能感知并告警。
"""
import io
import json
import logging
import os
import subprocess
import sys
import tempfile
import types

sys.stdout = io.TextIOWrapper(sys.stdout.buffer, encoding="utf-8", errors="replace",
                              line_buffering=True)

REPO = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
LOCAL_TOOL = os.path.join(REPO, "local_print_tool")
_SANDBOX = tempfile.mkdtemp(prefix="hn_remedy_damage_")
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


class FakeStatusBar:
    def __init__(self):
        self.messages = []

    def showMessage(self, *a, **k):
        self.messages.append(a)


class Host:
    _BOUND = (
        "_reconcile_remedy_marks", "_check_duplex_remedy_startup",
        "_find_remedy_matches", "_find_jobs_for_remedy",
        "_refresh_remedy_action_text",
    )

    def __init__(self):
        self._config = PrinterConfig()
        self._remedy_action = None
        self._status_bar = FakeStatusBar()
        self.logs = []
        self.saves = []
        for name in self._BOUND:
            setattr(self, name,
                    types.MethodType(getattr(gui.MainWindow, name), self))
        self._log = self.logs.append
        self._save_config = lambda *a, **k: self.saves.append(1)
        self._is_startup_interactive = lambda: False


def write_empty_manifest():
    os.makedirs(os.path.dirname(R.manifest_path()), exist_ok=True)
    with open(R.manifest_path(), "w", encoding="utf-8") as f:
        json.dump({"version": 1, "records": []}, f)


def bad_files():
    d = os.path.dirname(R.manifest_path())
    return [n for n in os.listdir(d) if ".bad-" in n] if os.path.isdir(d) else []


def make_host_with_mark(mark):
    host = Host()
    job = PrintJob(file_path="/x/a.pdf", display_name="a.pdf", copies=1)
    job.remedy_pending = mark
    host._config.tabs["1"] = TabSettings(jobs=[job])
    return host, job


print("=== A. load_status distinguishes missing / empty / ok / corrupt ===")
manifest = R.manifest_path()
if os.path.isfile(manifest):
    os.remove(manifest)
check("A1 missing file -> load [] and state missing, not damaged",
      R.load() == [] and R.load_status().get("state") == R.LOAD_MISSING
      and R.load_status().get("damaged") is False,
      R.load_status())

write_empty_manifest()
check("A2 empty valid manifest -> state empty, not missing, not damaged",
      R.load() == [] and R.load_status().get("state") == R.LOAD_EMPTY
      and R.load_status().get("damaged") is False,
      R.load_status())

rec = R.add(R.make_record(
    stage=R.STAGE_PASS1_DONE, reason="unit", printer="Fake Print",
    sheet_count=1, total_sides=2, file_plans=[], items=[]))
check("A3 valid manifest with record -> state ok, not damaged",
      bool(rec) and len(R.load()) == 1
      and R.load_status().get("state") == R.LOAD_OK
      and R.load_status().get("damaged") is False,
      R.load_status())

print("=== C. reconcile: missing/empty ledger clears marks normally ===")
if os.path.isfile(manifest):
    os.remove(manifest)
host, job = make_host_with_mark("rid-missing")
_n = host._reconcile_remedy_marks()
check("C1 missing ledger clears stale mark (legit absent file)",
      _n == 1 and job.remedy_pending == "" and bool(host.saves),
      (_n, job.remedy_pending, host.saves))

write_empty_manifest()
host, job = make_host_with_mark("rid-empty")
_n = host._reconcile_remedy_marks()
check("C2 truly empty ledger clears stale mark",
      _n == 1 and job.remedy_pending == "" and bool(host.saves),
      (_n, job.remedy_pending, host.saves))

print("=== B. corrupt manifest -> logger.warning + backup + sticky damaged ===")
class _Capture(logging.Handler):
    def __init__(self):
        super().__init__()
        self.records = []

    def emit(self, record):
        self.records.append(record)


cap = _Capture()
old_level = R.logger.level
R.logger.addHandler(cap)
R.logger.setLevel(logging.WARNING)
try:
    with open(manifest, "w", encoding="utf-8") as f:
        f.write('{"version": 1, "records": [')
    _out = R.load()
finally:
    R.logger.removeHandler(cap)
    R.logger.setLevel(old_level)
check("B1 corrupt manifest returns [] (no exception thrown to callers)",
      _out == [], _out)
check("B2 logger.warning emitted on corrupt load",
      any(r.levelno >= logging.WARNING for r in cap.records),
      [r.levelno for r in cap.records])
check("B3 corrupt manifest renamed to .bad-* backup",
      bool(bad_files()) and not os.path.isfile(manifest), bad_files())
_st = R.load_status()
check("B4 load_status reports corrupt + damaged + backup",
      _st.get("state") == R.LOAD_CORRUPT and _st.get("damaged") is True
      and bool(_st.get("backup")), _st)
_again = R.load()
check("B5 damaged flag stays sticky when renamed manifest now reads as missing",
      _again == [] and R.load_status().get("state") == R.LOAD_MISSING
      and R.load_status().get("damaged") is True
      and R.ledger_damaged() is True, R.load_status())

_child = subprocess.run(
    [sys.executable, "-c",
     "import json, duplex_remedy as R; R.load(); print(json.dumps(R.load_status()))"],
    cwd=LOCAL_TOOL, capture_output=True, text=True, encoding="utf-8",
    env={**os.environ, "APPDATA": _SANDBOX, "PYTHONPATH": ""}, timeout=60)
try:
    _child_status = json.loads(_child.stdout.strip().splitlines()[-1])
except Exception:
    _child_status = {}
check("B5b fresh process still treats existing .bad backup as damaged",
      _child.returncode == 0 and _child_status.get("damaged") is True
      and bool(_child_status.get("backup")), f"{_child.stdout} {_child.stderr}")

with open(manifest, "w", encoding="utf-8") as f:
    f.write('{"version": 1, "records": [')
try:
    R.load(strict=True)
    _strict_raised = False
    _strict_exc = None
except R.RemedyLedgerError as e:
    _strict_raised = True
    _strict_exc = e
check("B6 load(strict=True) raises RemedyLedgerError with backup path",
      _strict_raised and bool(getattr(_strict_exc, "backup", "")),
      repr(_strict_exc))

print("=== D. reconcile: corrupt ledger preserves remedy_pending ===")
with open(manifest, "w", encoding="utf-8") as f:
    f.write('{"version": 1, "records": [')
host, job = make_host_with_mark("rid-corrupt")
_saves_before = len(host.saves)
_n = host._reconcile_remedy_marks()
check("D1 corrupt ledger does NOT clear job.remedy_pending",
      job.remedy_pending == "rid-corrupt", job.remedy_pending)
check("D2 corrupt ledger reconcile does not save a cleared config",
      len(host.saves) == _saves_before, host.saves)
check("D3 damaged status is observable and logged",
      R.ledger_damaged() is True
      and any("remedy_pending" in str(x) for x in host.logs),
      host.logs)

print("=== E. startup surfaces damaged ledger ===")
with open(manifest, "w", encoding="utf-8") as f:
    f.write('{"version": 1, "records": [')
host, job = make_host_with_mark("rid-startup")
_saves_before = len(host.saves)
host._check_duplex_remedy_startup()
_logtxt = " ".join(str(x) for x in host.logs)
check("E1 startup log mentions damaged ledger / backup path",
      ".bad-" in _logtxt or "duplex_pending" in _logtxt, host.logs[:3])
check("E2 startup shows a user-visible status message",
      len(host._status_bar.messages) >= 1, host._status_bar.messages)
check("E3 startup does not clear remedy_pending",
      job.remedy_pending == "rid-startup" and len(host.saves) == _saves_before,
      (job.remedy_pending, host.saves))
check("E4 startup keeps damaged flag sticky",
      R.ledger_damaged() is True and R.load_status().get("damaged") is True,
      R.load_status())

print("\n" + ("PASS" if ok_all else "FAIL"))
sys.exit(0 if ok_all else 1)
