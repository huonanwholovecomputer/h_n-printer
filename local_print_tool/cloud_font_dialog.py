# -*- coding: utf-8 -*-
"""☁ 云端字体库 —— 列表、一键安装、缺字体上报、上传向导（2026-11-29 设计稿 P0）。

设计口径（别改）：
  · 只列「能救本机打印」的东西；status=subset（PDF 抽的子集）和 status=mismatch
    （文件名对得上但内容冒充）**永远不可一键安装**，但要在行内写清原因 —— 用户看得见
    为什么灰着，才不会反复点。
  · 默认勾选 = 本机没装 + status=ok + 云端 available；子集/冒充默认不勾、且不参与 Ctrl+A。
  · 安装是串行的：华文三件套每个 20 MB，7 台机器同时下载会把办公室宽带打满。每行独立
    成败，取消不回滚已经装好的（汇总里写「已装 N，取消 M」）。
  · 断网时展示 12 小时缓存，安装按钮禁用 —— 不拿旧清单去猜字节。
"""
from __future__ import annotations

import hashlib
import logging
import os
import threading
import time

from PySide6.QtCore import QCoreApplication, QEventLoop, QThread, QTimer, Qt, Signal
from PySide6.QtGui import QColor, QFont, QKeySequence, QShortcut
from PySide6.QtWidgets import (QAbstractItemView, QComboBox, QDialog, QFileDialog,
                               QHBoxLayout, QHeaderView, QLabel, QLineEdit,
                               QMessageBox, QProgressBar, QPushButton, QTableWidget,
                               QTableWidgetItem, QVBoxLayout, QWidget)

import font_check
import font_cloud
import font_install
from theme_widgets import ThemedCheckBox
from window_state_guard import allow_maximize

logger = logging.getLogger(__name__)

# 行状态 → (图标, 短标签, 颜色)
_STATUS_STYLE = {
    font_cloud.AVAILABLE: ("⬇", "可下载", "#2f6fd0"),
    font_cloud.SUBSET: ("◐", "只有子集", "#b7791f"),
    font_cloud.MISMATCH: ("⚠", "名字对不上", "#c05621"),
    font_cloud.MISSING: ("⌛", "云端还没有", "#6b7280"),
    font_cloud.EXEMPT: ("☁", "Word 云字体", "#6b7280"),
    font_cloud.UNFIXABLE: ("✗", "无法修复", "#c53030"),
    "installed": ("✅", "本机已装", "#2f855a"),
    "failed": ("✗", "失败", "#c53030"),
}

FILTERS = (
    ("all", "全部"),
    ("missing", "本机缺的"),
    ("installable", "可一键装"),
    ("installed", "已装"),
)

# 排序组：本机缺的可装 → 只有子集 → 冒充 → 云端没有 → 已装（设计稿 7.2）
_GROUP = {
    font_cloud.AVAILABLE: 0,
    font_cloud.SUBSET: 1,
    font_cloud.MISMATCH: 2,
    font_cloud.MISSING: 3,
    font_cloud.EXEMPT: 3,
    font_cloud.UNFIXABLE: 3,
    "installed": 4,
    "failed": 5,
}


# ── 纯逻辑（验收脚本直接断言，不建窗口）────────────────────────────────────
def format_size(n) -> str:
    try:
        n = int(n or 0)
    except (TypeError, ValueError):
        return "—"
    if n <= 0:
        return "—"
    if n >= 1024 * 1024:
        return "%.1f MB" % (n / 1024.0 / 1024.0)
    if n >= 1024:
        return "%.0f KB" % (n / 1024.0)
    return "%d B" % n


def build_rows(names, catalog: dict, installed=None) -> list:
    """把「本机缺的名字」+ 云端清单变成表格行（纯函数）。

    names 为 None 时用清单里所有字体（帮助菜单点进来，本机没有缺失也能逛）。
    行字段：raw/key/status/font/installable/reason/installed/checked/family/size/
            source/glyphs/reason_text。
    """
    installed = installed or font_check.is_installed
    cat = catalog or {}
    if names is None:
        names = []
        for f in cat.get("fonts") or []:
            if isinstance(f, dict):
                names.append(str(f.get("family") or f.get("full_name") or ""))
        for w in cat.get("wants") or []:
            if isinstance(w, dict):
                names.append(str(w.get("raw") or w.get("key") or ""))
    matched = font_cloud.FontCloud("", "").match_names(names, cat)
    rows = []
    for m in matched:
        f = m.get("font") or {}
        family = str(f.get("family") or m.get("raw") or "")
        is_installed = False
        try:
            is_installed = bool(family and installed(family)) or bool(m.get("raw") and installed(m["raw"]))
        except Exception:
            is_installed = False
        status = m.get("status") or font_cloud.MISSING
        if is_installed and status == font_cloud.AVAILABLE:
            status = "installed"
        installable = bool(m.get("installable")) and not is_installed
        icon, label, color = _STATUS_STYLE.get(status, ("•", status, "#6b7280"))
        reason = m.get("reason") or label
        if status == "installed":
            reason = "本机已经装了这个字体，不用再下"
        elif status == font_cloud.AVAILABLE:
            reason = "名字对得上，可一键安装"
        rows.append({
            "raw": m.get("raw") or family,
            "key": m.get("key") or "",
            "status": status,
            "font": f,
            "installable": installable,
            "reason": reason,
            "reason_text": "%s %s" % (icon, reason),
            "icon": icon,
            "label": label,
            "color": color,
            "installed": is_installed,
            "checked": installable,
            "family": family,
            "size": int(f.get("size") or 0),
            "size_text": format_size(f.get("size")),
            "source": "种子" if str(f.get("source_kind") or "") == "seed" else ("用户上传" if f else "—"),
            "glyphs": int(f.get("glyphs") or 0),
            "font_id": str(f.get("id") or ""),
        })
    rows.sort(key=lambda r: (_GROUP.get(r["status"], 9), r["family"].lower()))
    return rows


def default_checks(rows) -> set:
    """默认勾选：只有「本机没装 + available + installable」才勾。子集/冒充绝不默认勾。"""
    return {r["key"] for r in (rows or [])
            if r.get("installable") and not r.get("installed")
            and r.get("status") == font_cloud.AVAILABLE}


def filter_rows(rows, mode: str = "all", search: str = "", only_installable: bool = False) -> list:
    q = (search or "").strip().lower()
    out = []
    for r in rows or []:
        if mode == "missing" and r.get("installed"):
            continue
        if mode == "installable" and not r.get("installable"):
            continue
        if mode == "installed" and not r.get("installed"):
            continue
        if only_installable and not r.get("installable"):
            continue
        if q:
            f = r.get("font") or {}
            aliases = f.get("aliases") if isinstance(f.get("aliases"), list) else []
            hay = " ".join([str(r.get("family") or ""), str(r.get("raw") or ""),
                            str(r.get("key") or ""), str(f.get("full_name") or ""),
                            str(f.get("ps_name") or "")]
                           + [str(a) for a in aliases]).lower()
            if q not in hay:
                continue
        out.append(r)
    return out


def install_rows(rows, keys, client, *, download_dir: str = "", installer=None,
                 downloader=None, on_result=None, should_stop=None) -> dict:
    """串行下载 + 安装选中行。返回 {installed:[], failed:[], cancelled:int}。

    installer/downloader 可注入（验收脚本用假下载器 + font_install.plan_install 断言目标
    路径），默认走 font_install.install() 与 FontCloud.download()。
    """
    installer = installer or (lambda paths, **kw: font_install.install(paths, **kw))
    keys = set(keys or ())
    targets = [r for r in (rows or []) if r.get("key") in keys and r.get("installable")
               and not r.get("installed") and r.get("font")]
    res = {"installed": [], "failed": [], "cancelled": 0}
    for r in targets:
        if should_stop is not None and should_stop():
            res["cancelled"] += 1
            continue
        try:
            if downloader is not None:
                path = downloader(r["font"], download_dir)
            else:
                path = client.download(r["font"], download_dir)
            # 关闭窗口时已请求取消：下载刚返回也不再安装，取消不回滚已装好的行。
            if should_stop is not None and should_stop():
                res["cancelled"] += 1
                continue
            rep = installer([path])
            ok = bool(rep.get("installed"))
            err = ""
            if not ok:
                errs = rep.get("errors") or rep.get("skipped") or []
                err = str(errs[0]) if errs else "安装失败（可能已被占用）"
            if ok:
                res["installed"].append((r["key"], r["family"]))
            else:
                res["failed"].append((r["key"], r["family"], err))
            if on_result:
                on_result(r, ok, err)
        except Exception as e:
            msg = str(e) or e.__class__.__name__
            res["failed"].append((r["key"], r["family"], msg))
            if on_result:
                on_result(r, False, msg)
    return res


class _Worker(QThread):
    """把网络动作挪出 UI 线程；结果用信号回主线程。"""

    done = Signal(object)

    def __init__(self, fn, parent=None, cancel_event=None):
        super().__init__(parent)
        self._fn = fn
        self._cancel = cancel_event if cancel_event is not None else threading.Event()

    def stop(self):
        self._cancel.set()

    def cancelled(self) -> bool:
        return self._cancel.is_set()

    def run(self):
        try:
            self.done.emit(self._fn())
        except Exception as e:  # 绝不让子线程异常吞掉界面
            self.done.emit(e)


class _InstallWorker(QThread):
    row_done = Signal(object, bool, str)
    all_done = Signal(object)

    def __init__(self, rows, keys, client, download_dir, installer=None, downloader=None, parent=None):
        super().__init__(parent)
        self._args = (rows, keys, client, download_dir)
        self._installer = installer
        self._downloader = downloader
        self._stop = threading.Event()

    def stop(self):
        self._stop.set()

    def run(self):
        try:
            res = install_rows(self._args[0], self._args[1], self._args[2],
                               download_dir=self._args[3],
                               installer=self._installer, downloader=self._downloader,
                               on_result=lambda r, ok, msg: self.row_done.emit(r, ok, msg),
                               should_stop=self._stop.is_set)
        except Exception as e:  # 绝不让子线程异常逃出 QThread.run
            res = {"installed": [], "failed": [], "cancelled": 0,
                   "error": str(e)}
        self.all_done.emit(res)


class _TrackedDialog(QDialog):
    """跟踪所有后台 QThread；关闭时先请求取消，等待/延迟到线程结束再销毁。

    2026-12 审查：worker 以 self 为 parent，旧 ``_on_close`` 只 stop() 就 accept()，
    窗口随即被销毁时 QThread 仍在运行 → ``QThread: Destroyed while thread is
    still running``。这里统一处理拒绝/关闭/Esc/按钮四种出口：先请求取消，
    在不冻结界面的前提下等待一小段（泵事件 + 分片 wait）；仍未结束就挂起关闭、
    等所有 worker 的 finished 信号到齐后再真正 accept/reject。
    """

    CLOSE_WAIT_MS = 300

    def __init__(self, parent=None):
        super().__init__(parent)
        self._workers = []
        self._pending_close = None
        self._close_done = False
        self._finishing_close = False

    def _track_worker(self, worker):
        self._workers.append(worker)
        worker.finished.connect(lambda _w=worker: self._on_worker_finished(_w))
        return worker

    def _tracked_workers(self):
        return list(self._workers)

    def _running_workers(self):
        out = []
        for w in self._tracked_workers():
            try:
                if w.isRunning():
                    out.append(w)
            except RuntimeError:
                pass
        return out

    def _stop_all_workers(self):
        for w in self._tracked_workers():
            try:
                if not w.isRunning():
                    continue
                stop = getattr(w, "stop", None)
                if callable(stop):
                    stop()
            except (RuntimeError, AttributeError):
                pass

    def _on_worker_finished(self, worker):
        self._workers = [w for w in self._workers if w is not worker]
        self._maybe_finish_close()

    def _wait_for_workers(self, timeout_ms=None):
        """泵事件 + 分片 wait，最多等 timeout_ms；返回是否已全部结束。"""
        if timeout_ms is None:
            timeout_ms = self.CLOSE_WAIT_MS
        deadline = time.monotonic() + max(0, int(timeout_ms)) / 1000.0
        while True:
            if not self._running_workers():
                return True
            try:
                QCoreApplication.processEvents(QEventLoop.ExcludeUserInputEvents)
            except Exception:
                pass
            if self._close_done:
                return True
            workers = self._running_workers()
            if not workers:
                return True
            remaining = deadline - time.monotonic()
            if remaining <= 0:
                return False
            for w in workers:
                try:
                    w.wait(max(1, int(min(25, remaining * 1000))))
                except (RuntimeError, TypeError, AttributeError):
                    pass
            time.sleep(0.01)
            if time.monotonic() >= deadline:
                return not self._running_workers()

    def _request_close(self, action):
        if self._close_done or self._finishing_close:
            return True
        self._pending_close = action
        self._stop_all_workers()
        # 先泵一轮事件：已完成但信号还在排队的 done/finished 先跑完。
        try:
            QCoreApplication.processEvents(QEventLoop.ExcludeUserInputEvents)
        except Exception:
            pass
        if self._close_done:
            return True
        if not self._running_workers():
            self._finish_close()
            return True
        self._wait_for_workers(self.CLOSE_WAIT_MS)
        if self._close_done:
            return True
        if not self._running_workers():
            self._finish_close()
            return True
        self._on_close_waiting()
        return False

    def _maybe_finish_close(self):
        if self._close_done or self._finishing_close:
            return
        if self._pending_close is None or self._running_workers():
            return
        self._finish_close()

    def _finish_close(self):
        if self._close_done or self._finishing_close:
            return
        self._finishing_close = True
        action = self._pending_close or "reject"
        self._pending_close = None
        try:
            if action == "accept":
                QDialog.accept(self)
            else:
                QDialog.reject(self)
            self._close_done = True
        finally:
            self._finishing_close = False

    def _on_close_waiting(self):
        """子类钩子：关闭被延后时禁用可触发新后台任务的控件。"""

    def accept(self):
        self._request_close("accept")

    def reject(self):
        self._request_close("reject")

    def closeEvent(self, event):
        if self._request_close("reject"):
            event.accept()
        else:
            event.ignore()


class CloudFontDialog(_TrackedDialog):
    """云端字体库主窗。"""

    def __init__(self, parent=None, names=None, client=None, catalog=None,
                 theme_manager=None, download_dir="", installer=None, downloader=None):
        super().__init__(parent)
        self.setWindowTitle("☁ 云端字体库")
        self.resize(1020, 660)
        self.setMinimumSize(760, 480)
        allow_maximize(self)
        self._names = list(names) if names is not None else None
        self._client = client or font_cloud.FontCloud("", "")
        self._theme_manager = theme_manager
        self._catalog = catalog or {}
        self._download_dir = download_dir or font_cloud.default_download_dir()
        self._installer = installer
        self._downloader = downloader
        self._rows = []
        self._updating = False
        self._install_worker = None
        self.installed_any = False
        self.recheck_requested = False
        self._offline = False

        self._build_ui()
        if catalog is not None:
            self._set_catalog(catalog)
        else:
            self.reload(force=False)

    # ── 界面 ────────────────────────────────────────────────────────────
    def _build_ui(self):
        lay = QVBoxLayout(self)
        self.head = QLabel("正在读取云端清单…")
        self.head.setWordWrap(True)
        lay.addWidget(self.head)

        bar = QHBoxLayout()
        bar.addWidget(QLabel("筛选"))
        self.filter_combo = QComboBox()
        for key, label in FILTERS:
            self.filter_combo.addItem(label, key)
        self.filter_combo.currentIndexChanged.connect(lambda *_: self._rebuild())
        bar.addWidget(self.filter_combo)
        self.search_edit = QLineEdit()
        self.search_edit.setPlaceholderText("搜索字体名（Ctrl+F）")
        self.search_edit.textChanged.connect(lambda *_: self._rebuild())
        bar.addWidget(self.search_edit, 1)
        self.only_installable = ThemedCheckBox("只看可一键装", theme_manager=self._theme_manager)
        self.only_installable.toggled.connect(lambda *_: self._rebuild())
        bar.addWidget(self.only_installable)
        self.btn_reload = QPushButton("⟳ 刷新云端清单")
        self.btn_reload.clicked.connect(lambda: self.reload(force=True))
        bar.addWidget(self.btn_reload)
        lay.addLayout(bar)

        from ui.helpers import _enable_smooth_scroll
        self.table = QTableWidget(0, 5)
        _enable_smooth_scroll(self.table)
        self.table.setHorizontalHeaderLabels(["", "字体名", "大小", "状态说明", "来源"])
        self.table.verticalHeader().setVisible(False)
        self.table.setSelectionBehavior(QAbstractItemView.SelectRows)
        self.table.setEditTriggers(QAbstractItemView.NoEditTriggers)
        self.table.itemChanged.connect(self._on_item_changed)
        self.table.cellDoubleClicked.connect(self._on_double_click)
        hh = self.table.horizontalHeader()
        hh.setSectionResizeMode(0, QHeaderView.Fixed)
        self.table.setColumnWidth(0, 34)
        hh.setSectionResizeMode(1, QHeaderView.Interactive)
        self.table.setColumnWidth(1, 260)
        hh.setSectionResizeMode(2, QHeaderView.Fixed)
        self.table.setColumnWidth(2, 90)
        hh.setSectionResizeMode(3, QHeaderView.Stretch)
        hh.setSectionResizeMode(4, QHeaderView.Fixed)
        self.table.setColumnWidth(4, 90)
        lay.addWidget(self.table, 1)

        self.empty_label = QLabel("")
        self.empty_label.setWordWrap(True)
        self.empty_label.setAlignment(Qt.AlignCenter)
        self.empty_label.setStyleSheet("color:#6b7280;padding:18px;")
        lay.addWidget(self.empty_label, 1)

        row = QHBoxLayout()
        self.btn_check_all = QPushButton("全选可装")
        self.btn_check_all.clicked.connect(self.check_all_installable)
        row.addWidget(self.btn_check_all)
        self.btn_install = QPushButton("⬇ 安装选中的")
        self.btn_install.clicked.connect(self.install_checked)
        row.addWidget(self.btn_install)
        self.btn_report = QPushButton("☁ 上报缺失")
        self.btn_report.clicked.connect(self.report_missing)
        row.addWidget(self.btn_report)
        self.btn_upload = QPushButton("⬆ 上传字体…")
        self.btn_upload.clicked.connect(self.open_upload)
        row.addWidget(self.btn_upload)
        row.addStretch(1)
        self.btn_close = QPushButton("关闭")
        self.btn_close.clicked.connect(self._on_close)
        row.addWidget(self.btn_close)
        lay.addLayout(row)

        self.progress = QProgressBar()
        self.progress.setVisible(False)
        lay.addWidget(self.progress)
        self.status = QLabel("")
        self.status.setWordWrap(True)
        lay.addWidget(self.status)

        self._shortcuts = []
        for seq, slot in (("Ctrl+F", self._focus_search),
                          ("Ctrl+A", self.check_all_installable),
                          ("Return", self.install_checked),
                          ("Enter", self.install_checked),
                          ("Esc", self._on_close)):
            sc = QShortcut(QKeySequence(seq), self)
            sc.activated.connect(slot)
            self._shortcuts.append(sc)

    def _focus_search(self):
        self.search_edit.setFocus()
        self.search_edit.selectAll()

    # ── 数据 ────────────────────────────────────────────────────────────
    def _set_catalog(self, catalog: dict):
        self._catalog = catalog or {}
        src = self._catalog.get("source") or "network"
        self._offline = src == "stale"
        names = self._names
        if names is None and self._catalog.get("fonts"):
            names = []
            for f in self._catalog.get("fonts") or []:
                names.append(str(f.get("family") or ""))
            for w in self._catalog.get("wants") or []:
                names.append(str(w.get("raw") or ""))
        self._rows = build_rows(names, self._catalog, installed=font_check.is_installed)
        self._rebuild()
        self._update_head()
        self._auto_report_missing()
        self.btn_install.setEnabled(not self._offline and any(
            r["installable"] and r["checked"] and not r["installed"] for r in self._rows))
        if self._offline:
            age = int(self._catalog.get("age") or 0)
            self.status.setText("📴 当前离线，显示 %.0f 小时前的缓存；联网后才能下载安装。" % (age / 3600.0)
                             if age else "📴 当前离线，显示上次缓存；联网后才能下载安装。")

    def _auto_report_missing(self) -> None:
        """打开窗口看到「云端还没有」就自动入队（60s 防抖批量上报，见设计稿 6.2）。

        首次打开弹窗时用户已经在等字体了，不该再让他点一次「上报缺失」；手动按钮保留
        给「上报失败后再试」。子集/冒充也算需求：别的设备手里可能有完整版。
        """
        client = self._client
        if client is None or not getattr(client, "configured", False):
            return
        missing = [r["raw"] for r in self._rows
                   if r["status"] in (font_cloud.MISSING, font_cloud.SUBSET,
                                      font_cloud.MISMATCH)]
        if not missing:
            return
        try:
            client.enqueue_wants(missing, file="")
            client.schedule_flush()
        except Exception:
            logger.debug("自动上报缺失字体失败", exc_info=True)

    def _update_head(self):
        rows = self._rows
        avail = sum(1 for r in rows if r["status"] == font_cloud.AVAILABLE and not r["installed"])
        waiting = sum(1 for r in rows if r["status"] == font_cloud.MISSING)
        done = sum(1 for r in rows if r["installed"])
        if not rows:
            self.head.setText("云端还没有这些字体。已自动上报，等任意一台装着它的设备上线后就会出现在这里。")
        else:
            parts = []
            if avail:
                parts.append("云端能提供 %d 个" % avail)
            if waiting:
                parts.append("另有 %d 个在等别人上传" % waiting)
            if done:
                parts.append("%d 个本机已装" % done)
            self.head.setText("本机缺 %d 个字体：%s。勾选后可一键安装。"
                              % (len(rows), "，".join(parts) if parts else "都已在云端"))

    def reload(self, force: bool = False):
        if self._pending_close is not None:
            return
        self.status.setText("正在读取云端清单…")
        self.btn_reload.setEnabled(False)
        client = self._client
        w = _Worker(lambda: client.catalog(force=force), self)
        w.done.connect(self._on_catalog)
        self._track_worker(w)
        w.start()

    def _on_catalog(self, result):
        if self._pending_close is None:
            self.btn_reload.setEnabled(True)
        if isinstance(result, Exception):
            self.status.setText("读取失败：%s" % result)
            return
        if not result.get("success"):
            self.status.setText(str(result.get("message") or "云端清单不可用"))
            self._set_catalog(result)
            return
        self._set_catalog(result)

    def _rebuild(self):
        mode = self.filter_combo.currentData() or "all"
        rows = filter_rows(self._rows, mode, self.search_edit.text(), self.only_installable.isChecked())
        self._updating = True
        try:
            self.table.setRowCount(0)
            for r in rows:
                i = self.table.rowCount()
                self.table.insertRow(i)
                chk = QTableWidgetItem("")
                chk.setFlags(Qt.ItemIsEnabled | Qt.ItemIsUserCheckable)
                chk.setCheckState(Qt.Checked if r["checked"] else Qt.Unchecked)
                if not r["installable"]:
                    chk.setFlags(Qt.ItemIsEnabled)
                chk.setToolTip(r["reason"] if not r["installable"] else "勾选后安装")
                self.table.setItem(i, 0, chk)
                name = QTableWidgetItem(r["family"] or r["raw"])
                name.setData(Qt.UserRole, r["key"])
                if not r["installable"]:
                    name.setForeground(QColor("#9ca0b0"))
                self.table.setItem(i, 1, name)
                size = QTableWidgetItem(r["size_text"])
                size.setTextAlignment(Qt.AlignRight | Qt.AlignVCenter)
                self.table.setItem(i, 2, size)
                st = QTableWidgetItem(r["reason_text"])
                st.setForeground(QColor(r["color"]))
                st.setToolTip(r["reason"])
                self.table.setItem(i, 3, st)
                self.table.setItem(i, 4, QTableWidgetItem(r["source"]))
        finally:
            self._updating = False
        self.empty_label.setVisible(not rows)
        self.table.setVisible(bool(rows))
        if not rows and self._rows:
            self.empty_label.setText("当前筛选下没有字体。清除搜索或切回「全部」。")
        elif not rows and not self._rows:
            self.empty_label.setText("云端还没有这些字体。已自动上报，等任意一台装着它的设备上线后就会出现在这里。")
        self.status.setText("共 %d 个字体（显示 %d 个）" % (len(self._rows), len(rows)))

    def _row_by_key(self, key):
        for r in self._rows:
            if r["key"] == key:
                return r
        return None

    def _on_item_changed(self, item):
        if self._updating or item.column() != 0:
            return
        name = self.table.item(item.row(), 1)
        if name is None:
            return
        r = self._row_by_key(name.data(Qt.UserRole))
        if r is None:
            return
        if not r["installable"]:
            return
        r["checked"] = item.checkState() == Qt.Checked
        self.btn_install.setEnabled(any(x["installable"] and x["checked"] for x in self._rows))

    def checked_keys(self) -> set:
        return {r["key"] for r in self._rows if r["checked"] and r["installable"]}

    def check_all_installable(self):
        keys = {r["key"] for r in self._rows if r["installable"] and not r["installed"]}
        for r in self._rows:
            if r["installable"]:
                r["checked"] = r["key"] in keys
        self._rebuild()

    # ── 安装 ────────────────────────────────────────────────────────────
    def install_checked(self):
        if self._pending_close is not None:
            return
        keys = self.checked_keys()
        if not keys:
            self.status.setText("先勾选可一键安装的字体。")
            return
        if self._offline:
            self.status.setText("当前离线，无法下载。联网后再试。")
            return
        self.progress.setVisible(True)
        self.progress.setRange(0, len(keys))
        self.progress.setValue(0)
        self.btn_install.setEnabled(False)
        self.btn_check_all.setEnabled(False)
        self._done_count = 0
        self._cancelled = 0
        w = _InstallWorker(self._rows, keys, self._client, self._download_dir,
                           installer=self._installer, downloader=self._downloader, parent=self)
        w.row_done.connect(self._on_row_done)
        w.all_done.connect(self._on_install_done)
        self._install_worker = w
        self._track_worker(w)
        w.start()

    def _on_row_done(self, row, ok, msg):
        self._done_count = getattr(self, "_done_count", 0) + 1
        self.progress.setValue(self._done_count)
        r = self._row_by_key(row.get("key"))
        if r is None:
            return
        if ok:
            r["installed"] = True
            r["status"] = "installed"
            r["installable"] = False
            r["checked"] = False
            r["reason"] = "安装成功"
            r["reason_text"] = "✅ 已装好"
            r["color"] = "#2f855a"
            self.installed_any = True
        else:
            r["status"] = "failed"
            r["reason"] = msg or "失败"
            r["reason_text"] = "✗ %s" % (msg or "失败")
            r["color"] = "#c53030"
        self._rebuild()

    def _on_install_done(self, res):
        self._install_worker = None
        self.progress.setVisible(False)
        if self._pending_close is None:
            self.btn_install.setEnabled(True)
            self.btn_check_all.setEnabled(True)
        n = len(res.get("installed") or [])
        m = len(res.get("failed") or [])
        c = int(res.get("cancelled") or 0)
        parts = ["已装 %d 个" % n]
        if m:
            parts.append("失败 %d 个" % m)
        if c:
            parts.append("取消 %d 个" % c)
        self.status.setText("，".join(parts) + "。已装的字体重新检查后即可打印。")
        if n:
            font_check.refresh_installed()
            try:
                font_check.purge_pdf_cache()
            except Exception:
                pass
            self.recheck_requested = True
        self._rebuild()

    def _on_double_click(self, row, col):
        item = self.table.item(row, 1)
        if item is None:
            return
        r = self._row_by_key(item.data(Qt.UserRole))
        if r is None or not r["installable"]:
            return
        r["checked"] = True
        self.install_checked()

    # ── 上报 / 上传 ─────────────────────────────────────────────────────
    def report_missing(self):
        if self._pending_close is not None:
            return
        missing = [r["raw"] for r in self._rows
                   if r["status"] in (font_cloud.MISSING, font_cloud.SUBSET, font_cloud.MISMATCH)]
        if not missing:
            self.status.setText("没有需要上报的字体。")
            return
        client = self._client

        def work():
            return client.report_wants(missing, flush=True)

        w = _Worker(work, self)
        w.done.connect(self._on_reported)
        self._track_worker(w)
        w.start()
        self.status.setText("正在上报 %d 个缺失字体…" % len(missing))

    def _on_reported(self, res):
        if isinstance(res, Exception):
            self.status.setText("上报失败：%s" % res)
            return
        if res.get("ok"):
            self.status.setText("已上报（本次发送 %d 个，队列剩 %d 个）。别的设备装上后这里会出现。"
                                % (int(res.get("sent") or 0), int(res.get("remaining") or 0)))
        else:
            self.status.setText("已存到本地队列（剩 %d 个），联网后自动补发。"
                                % int(res.get("remaining") or 0))

    def open_upload(self):
        dlg = UploadFontsDialog(self, client=self._client, catalog=self._catalog,
                                theme_manager=self._theme_manager)
        dlg.exec()
        if dlg.uploaded_any:
            self.reload(force=True)

    def _on_close(self):
        self._request_close("accept")

    def _tracked_workers(self):
        out = super()._tracked_workers()
        w = getattr(self, "_install_worker", None)
        if w is not None and all(x is not w for x in out):
            out.append(w)
        return out

    def _on_worker_finished(self, worker):
        if getattr(self, "_install_worker", None) is worker:
            self._install_worker = None
        super()._on_worker_finished(worker)

    def _on_close_waiting(self):
        try:
            self.status.setText("正在等待后台任务结束…")
            for b in (self.btn_reload, self.btn_install, self.btn_check_all,
                      self.btn_report, self.btn_upload, self.btn_close):
                b.setEnabled(False)
        except RuntimeError:
            pass


class UploadFontsDialog(_TrackedDialog):
    """上传向导：只允许「我自己设备之间同步」，系统字体不列（设计稿 7.3）。"""

    def __init__(self, parent=None, client=None, catalog=None, theme_manager=None):
        super().__init__(parent)
        self.setWindowTitle("☁ 上传字体（仅自己设备之间同步）")
        self.resize(820, 560)
        allow_maximize(self)
        self._client = client or font_cloud.FontCloud("", "")
        self._catalog = catalog or {}
        self._theme_manager = theme_manager
        self._files = []
        self.uploaded_any = False
        self._build_ui()

    def _build_ui(self):
        lay = QVBoxLayout(self)
        tip = QLabel("只上传你自己安装的字体（%LOCALAPPDATA%\\Microsoft\\Windows\\Fonts 里的）。\n"
                     "系统自带字体不列、也不上传；云端只在你自己的设备之间同步，不对外分发。")
        tip.setWordWrap(True)
        lay.addWidget(tip)
        row = QHBoxLayout()
        btn = QPushButton("选择字体文件…")
        btn.clicked.connect(self._pick)
        row.addWidget(btn)
        row.addStretch(1)
        lay.addLayout(row)
        from ui.helpers import _enable_smooth_scroll
        self.table = QTableWidget(0, 4)
        _enable_smooth_scroll(self.table)
        self.table.setHorizontalHeaderLabels(["字体名", "大小", "子集判定", "能补的需求"])
        self.table.horizontalHeader().setSectionResizeMode(0, QHeaderView.Stretch)
        self.table.horizontalHeader().setSectionResizeMode(3, QHeaderView.Stretch)
        self.table.verticalHeader().setVisible(False)
        lay.addWidget(self.table, 1)
        self.auth = ThemedCheckBox("我确认这些字体只用于我自己设备之间的同步，不对外分发",
                                   theme_manager=self._theme_manager)
        self.auth.toggled.connect(self._sync_btn)
        lay.addWidget(self.auth)
        self.status = QLabel("")
        self.status.setWordWrap(True)
        lay.addWidget(self.status)
        row2 = QHBoxLayout()
        row2.addStretch(1)
        self.btn_upload = QPushButton("⬆ 开始上传")
        self.btn_upload.setEnabled(False)
        self.btn_upload.clicked.connect(self._upload)
        row2.addWidget(self.btn_upload)
        b = QPushButton("关闭")
        b.clicked.connect(self.reject)
        self.btn_close = b
        row2.addWidget(b)
        lay.addLayout(row2)

    def _pick(self):
        paths, _ = QFileDialog.getOpenFileNames(self, "选择字体文件", "",
                                                "字体文件 (*.ttf *.otf *.ttc *.otc)")
        if not paths:
            return
        self._files = []
        self.table.setRowCount(0)
        for p in paths:
            if not p.lower().endswith(font_install.FONT_EXTS):
                continue
            if origin_is_system(p):
                self.status.setText("已跳过系统字体目录里的文件（系统字体不参与同步）。")
                continue
            try:
                names = font_install.read_name_table(p)
            except Exception:
                names = {}
            family = str(names.get(1) or names.get(4) or os.path.basename(p))
            size = os.path.getsize(p)
            subset = font_install.is_subset_candidate(p)
            wants = self._matching_wants(p, family, names)
            self._files.append({"path": p, "family": family, "names": names,
                                "size": size, "subset": bool(subset), "wants": wants})
            i = self.table.rowCount()
            self.table.insertRow(i)
            self.table.setItem(i, 0, QTableWidgetItem(family))
            self.table.setItem(i, 1, QTableWidgetItem(format_size(size)))
            self.table.setItem(i, 2, QTableWidgetItem("是（<120 KB，可能是子集）" if subset else "否"))
            self.table.setItem(i, 3, QTableWidgetItem("、".join(wants) if wants else "—"))
        self._sync_btn()
        if any(f["subset"] for f in self._files):
            self.status.setText("有文件看起来是子集（从 PDF 抽出来的），上传后别人装了也可能仍缺字。")

    def _matching_wants(self, path, family, names) -> list:
        keys = set()
        for v in (family, names.get(4), names.get(6)):
            if v:
                keys.update(font_cloud._candidates(font_cloud._key(str(v))))
        out = []
        for w in self._catalog.get("wants") or []:
            if isinstance(w, dict) and str(w.get("key") or "") in keys:
                out.append(str(w.get("raw") or w.get("key")))
        return out[:8]

    def _sync_btn(self):
        self.btn_upload.setEnabled(bool(self._files) and self.auth.isChecked())

    def _upload(self):
        if self._pending_close is not None:
            return
        if not self.auth.isChecked():
            self.status.setText("请先勾选「仅自己设备之间同步」的授权。")
            return
        self.btn_upload.setEnabled(False)
        files = list(self._files)
        client = self._client
        cancel_event = threading.Event()

        def work():
            results = []
            for f in files:
                if cancel_event.is_set():
                    break
                try:
                    sha = hashlib.sha256(open(f["path"], "rb").read()).hexdigest()
                except OSError as e:
                    results.append((f["family"], False, "读文件失败：%s" % e))
                    continue
                if cancel_event.is_set():
                    break
                aliases = []
                for v in (f["family"], f["names"].get(4), f["names"].get(6)):
                    if v:
                        aliases.extend(font_cloud._candidates(font_cloud._key(str(v))))
                seen, al = set(), []
                for a in aliases:
                    if a and a not in seen:
                        seen.add(a)
                        al.append(a)
                meta = {"sha256": sha, "family": f["family"],
                        "full_name": str(f["names"].get(4) or f["family"]),
                        "ps_name": str(f["names"].get(6) or ""),
                        "aliases": al[:8], "glyphs": 0, "variable": False,
                        "status": "subset" if f["subset"] else "ok",
                        "license": "unknown", "want_keys": f["wants"], "source": "manual"}
                res = client.upload(f["path"], meta)
                if cancel_event.is_set():
                    break
                ok = bool(res.get("success"))
                msg = str(res.get("message") or "")
                if ok and res.get("dedup"):
                    msg = "云端已有（同一文件，已跳过传输）"
                results.append((f["family"], ok, msg))
            return results

        w = _Worker(work, self, cancel_event=cancel_event)
        w.done.connect(self._on_uploaded)
        self._track_worker(w)
        w.start()
        self.status.setText("正在上传 %d 个文件…" % len(files))

    def _on_uploaded(self, results):
        if isinstance(results, Exception):
            self.status.setText("上传失败：%s" % results)
            if self._pending_close is None:
                self.btn_upload.setEnabled(True)
            return
        ok = sum(1 for _f, o, _m in results if o)
        self.uploaded_any = ok > 0
        lines = ["%s：%s" % (fam, ("✓ " + (msg or "已上传")) if o else ("✗ " + (msg or "失败")))
                 for fam, o, msg in results]
        self.status.setText("上传完成：成功 %d / %d。\n%s" % (ok, len(results), "\n".join(lines[:8])))
        if self._pending_close is None:
            self.btn_upload.setEnabled(True)

    def _on_close_waiting(self):
        try:
            self.status.setText("正在等待上传任务结束…")
            self.btn_upload.setEnabled(False)
            self.btn_close.setEnabled(False)
        except RuntimeError:
            pass


def origin_is_system(path: str) -> bool:
    """粗略判断：不在用户字体目录 ⇒ 可能来自系统字体目录，按子集/不可传处理。"""
    try:
        p = os.path.normcase(os.path.abspath(path))
        windir = os.path.normcase(os.path.abspath(os.environ.get("WINDIR", r"C:\Windows")))
        local = os.path.normcase(os.path.abspath(os.environ.get("LOCALAPPDATA", "")))
        if p.startswith(os.path.join(windir, "fonts")):
            return True
        if local and p.startswith(os.path.join(local, "Microsoft", "Windows", "Fonts")):
            return False
    except Exception:
        pass
    return False
