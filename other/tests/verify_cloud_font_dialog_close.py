# -*- coding: utf-8 -*-
"""Verify cloud-font dialogs never destroy a running QThread on close.

Close/reject/Esc wait briefly without freezing the event loop and defer the
actual close until every tracked worker has finished.  A stop requested while
a download is in flight must also prevent that row from being installed.
Run: python other/tests/verify_cloud_font_dialog_close.py  (exit 0 = pass)
"""
from __future__ import annotations

import io
import os
import shutil
import sys
import tempfile
import threading
import time
from pathlib import Path

sys.stdout = io.TextIOWrapper(sys.stdout.buffer, encoding="utf-8", errors="replace",
                              line_buffering=True)

REPO = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
LOCAL_TOOL = os.path.join(REPO, "local_print_tool")
SANDBOX = tempfile.mkdtemp(prefix="hn_font_close_")
os.environ["APPDATA"] = SANDBOX
os.environ.setdefault("QT_QPA_PLATFORM", "offscreen")
sys.path.insert(0, LOCAL_TOOL)

from PySide6.QtWidgets import QApplication  # noqa: E402

app = QApplication.instance() or QApplication([])

import cloud_font_dialog as cfd  # noqa: E402
import font_check  # noqa: E402

FAILED: list[str] = []
PASSED = 0


def check(name: str, cond: bool, detail: str = "") -> None:
    global PASSED
    if cond:
        PASSED += 1
    else:
        FAILED.append(name + (("  <- " + detail) if detail else ""))
        print("FAILED:", name, detail, flush=True)


def pump_until(pred, timeout=3.0):
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        app.processEvents()
        if pred():
            return True
        time.sleep(0.01)
    app.processEvents()
    return bool(pred())


# ---------------------------------------------------------------- static shape
src = (Path(LOCAL_TOOL) / "cloud_font_dialog.py").read_text(encoding="utf-8")
check("tracked dialog base exists", "class _TrackedDialog(QDialog):" in src)
check("close path requests cancellation and waits",
      "def _request_close(self, action):" in src
      and "self._stop_all_workers()" in src
      and "self._wait_for_workers(self.CLOSE_WAIT_MS)" in src)
check("reject and closeEvent both route through _request_close",
      "def reject(self):" in src and "self._request_close(\"reject\")" in src
      and "def closeEvent(self, event):" in src)
check("reload/install/report/upload workers are all tracked",
      src.count("self._track_worker(w)") >= 4)

# ---------------------------------------------------------------- fixtures
font_check.is_installed = lambda name: False


def catalog():
    return {
        "success": True, "source": "network", "etag": "e1",
        "fonts": [{
            "id": "f_test", "family": "TestFont", "full_name": "TestFont",
            "ps_name": "TestFont", "aliases": [], "status": "ok",
            "glyphs": 10, "size": 1024, "ext": ".ttf", "sha256": "0" * 64,
            "license": "unknown", "source_kind": "seed",
        }],
        "wants": [],
    }


class _SlowClient:
    def __init__(self, *, block_catalog=False, block_upload=False):
        self.configured = False
        self.block_catalog = block_catalog
        self.block_upload = block_upload
        self.catalog_started = threading.Event()
        self.catalog_release = threading.Event()
        self.upload_started = threading.Event()
        self.upload_release = threading.Event()
        self.upload_calls = []

    def catalog(self, force=False):
        if self.block_catalog:
            self.catalog_started.set()
            self.catalog_release.wait(5.0)
        return catalog()

    def upload(self, path, meta):
        self.upload_calls.append((path, meta))
        if self.block_upload:
            self.upload_started.set()
            self.upload_release.wait(5.0)
        return {"success": True, "message": "ok"}


# ---------------------------------------------------------------- 1. install: short wait
dl_started = threading.Event()
dl_release = threading.Event()
installed = []


def slow_downloader(font, dest_dir):
    dl_started.set()
    dl_release.wait(5.0)
    return os.path.join(SANDBOX, "f_test.ttf")


def fake_installer(paths, **kw):
    installed.append(list(paths))
    return {"installed": [{"name": "TestFont"}], "errors": []}


dlg = cfd.CloudFontDialog(None, names=["TestFont"], catalog=catalog(),
                          client=_SlowClient(), downloader=slow_downloader,
                          installer=fake_installer, download_dir=SANDBOX)
dlg.install_checked()
check("install worker started", dl_started.wait(3.0))
worker = dlg._install_worker
check("install worker is running before close", worker is not None and worker.isRunning())
t0 = time.monotonic()
dlg._on_close()
elapsed = time.monotonic() - t0
check("close waits briefly for a short worker (< close timeout)", elapsed < 1.0,
      f"elapsed={elapsed:.2f}")
check("long-running worker keeps dialog alive instead of accepting",
      dlg._close_done is False and worker.isRunning())
check("stop was requested for install worker", worker._stop.is_set())
dl_release.set()
check("dialog closes after worker finishes", pump_until(lambda: dlg._close_done))
check("deferred close accepted the dialog", dlg.result() == cfd.QDialog.DialogCode.Accepted,
      repr(dlg.result()))
check("cancelled download did not install", installed == [])
check("no tracked worker left running",
      all(not w.isRunning() for w in dlg._tracked_workers()))

# ---------------------------------------------------------------- 2. reload worker
client = _SlowClient(block_catalog=True)
dlg2 = cfd.CloudFontDialog(None, names=["TestFont"], catalog=None, client=client)
check("reload worker started in constructor", client.catalog_started.wait(3.0))
reload_worker = dlg2._workers[0] if dlg2._workers else None
check("reload worker tracked and running",
      reload_worker is not None and reload_worker.isRunning())
dlg2._on_close()
check("close deferred while reload worker is running",
      dlg2._close_done is False and reload_worker.isRunning())
check("close request kept dialog open (no accept)",
      dlg2.result() != cfd.QDialog.DialogCode.Accepted)
client.catalog_release.set()
check("dialog closes when reload worker finishes", pump_until(lambda: dlg2._close_done))
check("reload worker finished before close",
      not reload_worker.isRunning() and dlg2.result() == cfd.QDialog.DialogCode.Accepted)

# ---------------------------------------------------------------- 3. upload worker
client3 = _SlowClient(block_upload=True)
up = cfd.UploadFontsDialog(None, client=client3, catalog=catalog())
font_path = os.path.join(SANDBOX, "upload_test.ttf")
with open(font_path, "wb") as f:
    f.write(b"not-a-real-font")
up._files = [{
    "path": font_path, "family": "TestFont",
    "names": {1: "TestFont", 4: "TestFont", 6: "TestFont"},
    "size": 16, "subset": False, "wants": [],
}]
up.auth.setChecked(True)
up._sync_btn()
up._upload()
check("upload worker started", client3.upload_started.wait(3.0))
upload_worker = up._workers[0] if up._workers else None
check("upload worker tracked and running",
      upload_worker is not None and upload_worker.isRunning())
up.reject()
check("close/router leaves dialog alive while upload is running",
      up._close_done is False and upload_worker.isRunning())
client3.upload_release.set()
check("upload dialog closes after worker finishes", pump_until(lambda: up._close_done))
check("upload close path rejects dialog and worker stopped",
      up.result() == cfd.QDialog.DialogCode.Rejected
      and not upload_worker.isRunning())

shutil.rmtree(SANDBOX, ignore_errors=True)
print()
print("PASSED =", PASSED, " FAILED =", len(FAILED))
if FAILED:
    for f in FAILED:
        print(" -", f)
    sys.exit(1)
sys.exit(0)
