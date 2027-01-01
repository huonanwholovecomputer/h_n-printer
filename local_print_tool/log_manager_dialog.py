"""日志管理窗口：按「设备 → 日志文件 → 片段」拉日志，不再一把梭。

为什么要有这个窗口（2026-12-03 现场，成员B那台机器）：
    旧的「收集在线设备日志」是让设备把本机日志尾部整体塞进一个 Socket.IO 帧。
    服务端 engineio 的 `max_http_buffer_size` 是 262144 字节，而 python-socketio
    把中文序列化成 `\\uXXXX`（一字 6 字节）⇒ 165KB 中文日志约 1MB JSON ⇒ 服务端抛
    `packet is too large` 并**拆掉整条连接**，操作员看到的就是「一拉日志工具就掉线」。
    日志累积到 15MB 之后，尾部 200KB 也照样超帧，所以必须改成：
      ① 先列日志文件清单（log_files）；
      ② 选中某个文件，按 48KB 分片读（log_chunk），循环到 eof；
      ③ 每帧都由设备端 `daily_log.clip_for_json` 收口，保证 JSON ≤ 160KB。
    本机（自己）的日志不需要走网络，直接在本地读，秒出。

线程模型（硬要求）：所有 HTTP 与磁盘 IO 都在后台线程里跑，结果经 queue 交给
`QTimer` 在 UI 线程消费。**禁止** `QApplication.processEvents` 忙等 —— 旧实现那样
等 30 秒，窗口画不出来也关不掉，看着就像"工具掉了"。
"""

from __future__ import annotations

import os
import queue
import threading
from datetime import datetime
from typing import Callable, Optional

from PySide6.QtCore import Qt, QTimer
from PySide6.QtGui import QTextCursor
from PySide6.QtWidgets import (
    QAbstractItemView, QApplication, QComboBox, QDialog, QFileDialog, QHBoxLayout,
    QHeaderView, QLabel, QMessageBox, QPlainTextEdit, QProgressBar, QPushButton,
    QTableWidget, QTableWidgetItem, QVBoxLayout, QWidget,
)
from window_state_guard import allow_maximize

import daily_log

# 单个文件最多拉这么多（15MB 正常够用；防手滑把几百 MB 的文件拖进内存）
MAX_PULL_BYTES = 64 * 1024 * 1024
# 预览区只保留最后这么多字符（完整内容照样存盘，UI 不跟着一起卡）
PREVIEW_TAIL_CHARS = 400 * 1024
# 分片大小：与 cloud_client.LOG_CHUNK_BYTES 一致
CHUNK_BYTES = 48 * 1024


def _human(n: int) -> str:
    """字节数转人话（1.2 MB / 356 KB）。"""
    try:
        n = float(n)
    except (TypeError, ValueError):
        return "?"
    for unit in ("B", "KB", "MB", "GB"):
        if n < 1024 or unit == "GB":
            return f"{n:.0f} {unit}" if unit == "B" else f"{n:.1f} {unit}"
        n /= 1024
    return f"{n:.1f} GB"


def _fmt_time(ts) -> str:
    try:
        return datetime.fromtimestamp(int(ts)).strftime("%Y-%m-%d %H:%M")
    except (TypeError, ValueError, OSError):
        return ""


class LogManagerDialog(QDialog):
    """日志管理窗口（设备日志按文件/按分片拉取 + 后端日志 + 本机操作）。"""

    def __init__(self, parent: Optional[QWidget], get_cloud: Callable[[], object],
                 log_dir: str, log_cb: Optional[Callable[[str], None]] = None):
        super().__init__(parent)
        self._get_cloud = get_cloud
        self._log_dir = log_dir
        self._log_cb = log_cb
        self._queue: "queue.Queue[tuple]" = queue.Queue()
        self._busy = False
        self._cancel = threading.Event()
        self._buf: list[str] = []
        self._shown_chars = 0
        self._total_chars = 0
        self._total_bytes = 0
        self._files: list[dict] = []

        self.setWindowTitle("日志管理")
        self.setModal(True)
        self.resize(900, 580)
        self.setMinimumSize(700, 460)
        allow_maximize(self)
        self._build_ui()

        self._timer = QTimer(self)
        self._timer.setInterval(80)
        self._timer.timeout.connect(self._drain_queue)
        self._timer.start()

        self._refresh_devices()

    # ── UI ──────────────────────────────────────────────────────────────
    def _build_ui(self):
        root = QVBoxLayout(self)
        root.setSpacing(8)
        root.setContentsMargins(12, 12, 12, 12)

        # 页头（对齐 C# LogsWindow：大标题 + 摘要说明）
        header = QVBoxLayout()
        header.setSpacing(4)
        title = QLabel("日志管理")
        title.setStyleSheet("font-size: 18px; font-weight: 600;")
        header.addWidget(title)
        self._summary = QLabel(
            "设备日志按天分文件（一个文件可能十几 MB）。先刷新文件列表，选中一个文件再拉取；"
            "「最后 N KB」只取尾部，排查打印问题通常够用。本机日志直接读本地，不走网络。")
        self._summary.setWordWrap(True)
        self._summary.setStyleSheet("color:#8a8a8a;")
        header.addWidget(self._summary)
        root.addLayout(header)

        # 设备行
        dev_row = QHBoxLayout()
        dev_row.addWidget(QLabel("设备："))
        self._dev_combo = QComboBox()
        self._dev_combo.setMinimumWidth(280)
        self._dev_combo.currentIndexChanged.connect(lambda _i: self._refresh_files())
        dev_row.addWidget(self._dev_combo, 1)
        self._btn_dev_refresh = QPushButton("🔄 刷新设备")
        self._btn_dev_refresh.clicked.connect(self._refresh_devices)
        dev_row.addWidget(self._btn_dev_refresh)
        self._dev_state = QLabel("")
        self._dev_state.setMinimumWidth(90)
        dev_row.addWidget(self._dev_state)
        root.addLayout(dev_row)

        # 拉取控制行（左：刷新/范围/拉取/停止；云端与本机后端日志保留原入口）
        pull_row = QHBoxLayout()
        self._btn_files = QPushButton("刷新文件列表")
        self._btn_files.clicked.connect(self._refresh_files)
        pull_row.addWidget(self._btn_files)
        pull_row.addWidget(QLabel("读取范围："))
        self._range = QComboBox()
        self._range.addItems(["最后 64 KB", "最后 512 KB", "最后 4 MB", "全部（从开头）"])
        self._range.setCurrentIndex(1)
        pull_row.addWidget(self._range)
        self._btn_pull = QPushButton("拉取选中文件")
        self._btn_pull.clicked.connect(self._pull_selected)
        pull_row.addWidget(self._btn_pull)
        self._btn_stop = QPushButton("⏹ 停止")
        self._btn_stop.setEnabled(False)
        self._btn_stop.clicked.connect(self._stop_pull)
        pull_row.addWidget(self._btn_stop)
        pull_row.addStretch(1)
        root.addLayout(pull_row)

        # 主体：左右布局（左＝日志文件列表，右＝日志正文预览；借鉴 C# LogsWindow）
        from ui.helpers import _enable_smooth_scroll
        content = QHBoxLayout()
        content.setSpacing(8)

        left_panel = QWidget()
        left_panel.setObjectName("logFilesPanel")
        left_panel.setFixedWidth(300)
        left_lay = QVBoxLayout(left_panel)
        left_lay.setContentsMargins(0, 0, 0, 0)
        left_lay.setSpacing(0)
        # 左栏仿 C# ListBox：每项两行显示（文件名 + 时间/大小），不截断文件名
        self._table = QTableWidget(0, 1)
        _enable_smooth_scroll(self._table)
        self._table.setHorizontalHeaderLabels(["日志文件"])
        self._table.horizontalHeader().setVisible(False)
        self._table.verticalHeader().setVisible(False)
        self._table.verticalHeader().setDefaultSectionSize(48)
        self._table.setSelectionBehavior(QAbstractItemView.SelectRows)
        self._table.setSelectionMode(QAbstractItemView.SingleSelection)
        self._table.setEditTriggers(QAbstractItemView.NoEditTriggers)
        self._table.horizontalHeader().setSectionResizeMode(0, QHeaderView.Stretch)
        self._table.itemSelectionChanged.connect(self._on_selection_changed)
        left_lay.addWidget(self._table, 1)
        content.addWidget(left_panel)

        right_panel = QWidget()
        right_panel.setObjectName("logPreviewPanel")
        right_lay = QVBoxLayout(right_panel)
        right_lay.setContentsMargins(0, 0, 0, 0)
        right_lay.setSpacing(0)
        self._preview = QPlainTextEdit()
        _enable_smooth_scroll(self._preview)
        self._preview.setReadOnly(True)
        self._preview.setLineWrapMode(QPlainTextEdit.NoWrap)
        self._preview.setStyleSheet("font-family:Consolas,'Cascadia Mono',monospace;")
        right_lay.addWidget(self._preview, 1)
        content.addWidget(right_panel, 1)
        root.addLayout(content, 1)

        # 进度条（细条，放在内容区与操作区之间）
        self._progress = QProgressBar()
        self._progress.setRange(0, 100)
        self._progress.setTextVisible(True)
        self._progress.setFormat("%p%")
        self._progress.setMaximumHeight(16)
        root.addWidget(self._progress)

        # 预览操作
        prev_row = QHBoxLayout()
        self._btn_save = QPushButton("💾 另存为…")
        self._btn_save.clicked.connect(self._save_as)
        prev_row.addWidget(self._btn_save)
        self._btn_copy = QPushButton("📋 复制全部")
        self._btn_copy.clicked.connect(self._copy_all)
        prev_row.addWidget(self._btn_copy)
        self._btn_clear_prev = QPushButton("🧹 清空预览")
        self._btn_clear_prev.clicked.connect(self._clear_preview)
        prev_row.addWidget(self._btn_clear_prev)
        self._size_label = QLabel("0 字节")
        self._size_label.setStyleSheet("color:#8a8a8a;")
        prev_row.addWidget(self._size_label)
        prev_row.addStretch()
        root.addLayout(prev_row)

        # 后端日志 + 本机操作
        bottom = QHBoxLayout()
        self._btn_srv = QPushButton("📥 后端 server 日志")
        self._btn_srv.setToolTip("读后端 logs/server.log；该文件常年为空，后端会自动回落到 journalctl")
        self._btn_srv.clicked.connect(lambda: self._fetch_backend("server"))
        bottom.addWidget(self._btn_srv)
        self._btn_fe = QPushButton("📥 后端 frontend 日志")
        self._btn_fe.clicked.connect(lambda: self._fetch_backend("frontend"))
        bottom.addWidget(self._btn_fe)
        bottom.addSpacing(16)
        self._btn_open = QPushButton("📂 打开本地日志目录")
        self._btn_open.clicked.connect(self._open_local_dir)
        bottom.addWidget(self._btn_open)
        self._btn_clear_local = QPushButton("🗑 清空本地日志")
        self._btn_clear_local.clicked.connect(self._clear_local_logs)
        bottom.addWidget(self._btn_clear_local)
        bottom.addStretch()
        self._btn_close = QPushButton("关闭")
        self._btn_close.clicked.connect(self.accept)
        bottom.addWidget(self._btn_close)
        root.addLayout(bottom)

        # 最底部状态行
        self._status = QLabel("就绪")
        self._status.setWordWrap(True)
        self._status.setStyleSheet("color:#8a8a8a;")
        root.addWidget(self._status)

    # ── 通用：后台任务 + 队列 ───────────────────────────────────────────
    def _emit(self, kind: str, **payload):
        self._queue.put((kind, payload))

    def _start(self, fn: Callable[[], None]):
        """在后台线程跑 fn；fn 里用 self._emit 投递结果。"""
        threading.Thread(target=self._guard, args=(fn,), daemon=True).start()

    def _guard(self, fn: Callable[[], None]):
        try:
            fn()
        except Exception as e:                      # noqa: BLE001 - 统一回 UI
            self._emit("error", text=f"{type(e).__name__}: {e}")
        finally:
            self._emit("finish")

    def _drain_queue(self):
        # 每轮最多处理 200 条，避免一次拉太多分片把 UI 卡住
        for _ in range(200):
            try:
                kind, payload = self._queue.get_nowait()
            except queue.Empty:
                return
            handler = getattr(self, f"_on_{kind}", None)
            if handler:
                try:
                    handler(payload)
                except RuntimeError:
                    return                          # 窗口已销毁
            if kind == "finish":
                self._set_busy(False)

    def _set_busy(self, busy: bool):
        self._busy = busy
        for w in (self._btn_dev_refresh, self._btn_files, self._btn_pull,
                  self._btn_srv, self._btn_fe, self._btn_clear_local):
            w.setEnabled(not busy)
        self._btn_stop.setEnabled(busy)
        self._dev_combo.setEnabled(not busy)
        self._range.setEnabled(not busy)

    def _stop_pull(self):
        self._cancel.set()
        self._status.setText("⏹ 正在停止…")

    # ── 云端连接辅助 ────────────────────────────────────────────────────
    def _cloud(self):
        try:
            return self._get_cloud()
        except Exception:
            return None

    def _cloud_ready(self) -> bool:
        c = self._cloud()
        return bool(c and getattr(c, "api_url", "") and getattr(c, "auth_token", ""))

    def _api(self, path: str) -> str:
        c = self._cloud()
        return f"{c.api_url}{path}"

    def _headers(self) -> dict:
        from cloud_client import auth_headers          # 延迟导入：避免本模块拖起整个客户端
        c = self._cloud()
        try:
            return auth_headers(c.auth_token, getattr(c, "client_id", ""))
        except Exception:
            return auth_headers(c.auth_token)

    def _self_client_id(self) -> str:
        c = self._cloud()
        return str(getattr(c, "client_id", "") or "") if c else ""

    def _selected(self) -> tuple[str, str]:
        """返回 (kind, client_id)；kind ∈ {"self", "remote"}。"""
        data = self._dev_combo.currentData()
        if not data:
            return "self", ""
        return str(data[0]), str(data[1])

    # ── 设备列表 ────────────────────────────────────────────────────────
    def _refresh_devices(self):
        self._dev_combo.clear()
        self._dev_combo.addItem("本机（当前这台工具）", ("self", self._self_client_id()))
        self._dev_state.setText("本机")
        if not self._cloud_ready():
            self._status.setText("云端未连接：只能看本机日志")
            self._refresh_files()
            return
        self._status.setText("⏳ 正在获取在线设备…")

        def _net():
            self._emit("devices", items=self._get_devices())

        self._start(_net)

    def _get_devices(self) -> tuple[list[dict], str]:
        import requests
        try:
            resp = requests.get(self._api("/api/log/devices"), headers=self._headers(), timeout=10)
        except Exception as e:                      # noqa: BLE001
            return [], f"获取设备列表失败: {e}"
        if not resp.ok:
            return [], f"获取设备列表失败: HTTP {resp.status_code}"
        try:
            data = resp.json()
        except ValueError:
            return [], "获取设备列表失败: 返回不是 JSON"
        if not data.get("success"):
            return [], str(data.get("message") or "获取设备列表失败")
        return list(data.get("devices") or []), ""

    def _on_devices(self, p: dict):
        items = p.get("items") or ([], "")
        devices, err = items if isinstance(items, tuple) else (items, "")
        self._dev_combo.clear()
        self._dev_combo.addItem("本机（当前这台工具）", ("self", self._self_client_id()))
        for d in devices:
            cid = str(d.get("client_id") or "")
            if not cid or cid == self._self_client_id():
                continue                    # 自己放在第一项，不重复列
            name = d.get("device_name") or cid
            mark = "🟢 在线" if d.get("online") else "⚫ 离线"
            proto = int(d.get("log_proto") or 0)
            suffix = "" if proto >= 2 else "（待升级）"
            label = f"{name}  {mark}{suffix}  {cid}"
            self._dev_combo.addItem(label, ("remote", cid))
        if err:
            self._status.setText(f"⚠ {err}（只能看本机日志）")
        else:
            self._status.setText(f"已获取 {self._dev_combo.count()} 个设备（含本机）")
        self._refresh_files()

    def _on_selection_changed(self):
        row = self._table.currentRow()
        if 0 <= row < len(self._files):
            f = self._files[row]
            self._status.setText(f"已选中 {f['name']}（{_human(f.get('size', 0))}）")

    # ── 文件清单 ────────────────────────────────────────────────────────
    def _refresh_files(self):
        kind, cid = self._selected()
        self._table.setRowCount(0)
        self._files = []
        if kind == "self":
            self._fill_files(daily_log.list_log_files(self._log_dir), "")
            return
        if not self._cloud_ready():
            self._status.setText("云端未连接，无法列远端文件")
            return
        self._status.setText("⏳ 正在列远端日志文件…")

        def _net():
            self._emit("files", items=self._browse_list(cid))

        self._start(_net)

    def _browse_list(self, cid: str) -> tuple[list[dict], str]:
        import requests
        try:
            resp = requests.post(self._api("/api/log/browse"), headers=self._headers(),
                                 json={"client_id": cid, "action": "list"}, timeout=20)
        except Exception as e:                      # noqa: BLE001
            return [], f"列文件失败: {e}"
        if not resp.ok:
            return [], f"列文件失败: HTTP {resp.status_code}"
        try:
            data = resp.json()
        except ValueError:
            return [], "列文件失败: 返回不是 JSON"
        if not data.get("success"):
            return [], str(data.get("message") or "列文件失败")
        return list(data.get("files") or []), ""

    def _on_files(self, p: dict):
        items = p.get("items") or ([], "")
        files, err = items if isinstance(items, tuple) else (items, "")
        self._fill_files(files, err)

    def _fill_files(self, files: list, err: str):
        # 按修改时间倒序（最新的排最前；文件可能很多，别让人翻）
        self._files = sorted(files, key=lambda f: (f.get("mtime") or 0), reverse=True)
        self._table.setRowCount(len(self._files))
        for i, f in enumerate(self._files):
            name = str(f.get("name") or "")
            detail = f"{_fmt_time(f.get('mtime'))}  {_human(f.get('size', 0))}"
            item = QTableWidgetItem(f"{name}\n{detail}")
            item.setToolTip(name)
            self._table.setItem(i, 0, item)
        try:
            kind, _cid = self._selected()
            total = sum(int(f.get("size") or 0) for f in self._files)
            if kind == "self":
                self._summary.setText(
                    f"日志目录：{self._log_dir}（共 {len(self._files)} 个文件，{_human(total)}）")
            else:
                self._summary.setText(
                    f"设备：{self._dev_combo.currentText()}（共 {len(self._files)} 个文件，"
                    f"{_human(total)}）")
        except Exception:
            pass
        if self._files:
            self._table.selectRow(0)
            if err:
                self._status.setText(f"⚠ {err}（显示的是上一次的清单）")
            else:
                self._status.setText(f"共 {len(self._files)} 个日志文件")
        else:
            self._status.setText(err or "该设备没有日志文件")

    # ── 拉取 ────────────────────────────────────────────────────────────
    def _range_bytes(self) -> int:
        return [64 * 1024, 512 * 1024, 4 * 1024 * 1024, -1][self._range.currentIndex()]

    def _pull_selected(self):
        if self._busy:
            return
        row = self._table.currentRow()
        if not (0 <= row < len(self._files)):
            self._status.setText("⚠ 先在列表里选一个日志文件")
            return
        f = self._files[row]
        name, size = str(f.get("name") or ""), int(f.get("size") or 0)
        want = self._range_bytes()
        # 「最后 N KB」→ 从 size-N 起读；「全部」→ 从 0 起
        offset = 0 if want < 0 else max(0, size - want)
        kind, cid = self._selected()
        self._clear_preview()
        self._cancel.clear()
        self._set_busy(True)
        self._progress.setValue(0)
        total_span = (size - offset) if size >= offset else 0
        self._status.setText(f"⏳ 正在拉取 {name}（从 {_human(offset)} 起，共 {_human(total_span)}）…")

        def _work():
            if kind == "self":
                self._pull_local(name, offset, total_span)
            else:
                self._pull_remote(cid, name, offset, total_span)

        self._start(_work)

    def _pull_local(self, name: str, offset: int, total_span: int):
        pulled = 0
        while not self._cancel.is_set() and pulled < MAX_PULL_BYTES:
            res = daily_log.read_slice(self._log_dir, name, offset, max_bytes=CHUNK_BYTES)
            if not res.get("ok"):
                self._emit("error", text=str(res.get("error") or "读取失败"))
                return
            text = res.get("content") or ""
            self._emit("chunk", text=text, done=bool(res.get("eof")))
            pulled += int(res.get("bytes") or 0)
            nxt = int(res.get("next_offset") or 0)
            if res.get("eof") or nxt <= offset:
                break
            offset = nxt
            if total_span:
                self._emit("progress", value=min(100, int(pulled * 100 / total_span)))
        self._emit("done_text", text=f"✓ 已拉取 {_human(pulled)}")

    def _pull_remote(self, cid: str, name: str, offset: int, total_span: int):
        import requests
        pulled = 0
        while not self._cancel.is_set() and pulled < MAX_PULL_BYTES:
            try:
                resp = requests.post(
                    self._api("/api/log/browse"), headers=self._headers(),
                    json={"client_id": cid, "action": "read", "name": name,
                          "offset": offset, "max_bytes": CHUNK_BYTES},
                    timeout=30)
            except Exception as e:                  # noqa: BLE001
                self._emit("error", text=f"拉取中断: {e}")
                return
            try:
                data = resp.json()
            except ValueError:
                data = {}
            if not data.get("success"):
                self._emit("error", text=str(data.get("message") or f"HTTP {resp.status_code}"))
                return
            text = data.get("content") or ""
            note = "（该分片被裁剪）" if data.get("truncated") else ""
            self._emit("chunk", text=text, done=bool(data.get("eof")), note=note)
            pulled += int(data.get("bytes") or 0)
            nxt = int(data.get("next_offset") or 0)
            if data.get("eof") or nxt <= offset:
                break
            offset = nxt
            if total_span:
                self._emit("progress", value=min(100, int(pulled * 100 / total_span)))
        if self._cancel.is_set():
            self._emit("done_text", text=f"⏹ 已停止（已拉取 {_human(pulled)}）")
        else:
            self._emit("done_text", text=f"✓ 已拉取 {_human(pulled)}")

    def _on_chunk(self, p: dict):
        text = p.get("text") or ""
        if not text:
            return
        self._buf.append(text)
        self._total_chars += len(text)
        self._total_bytes += len(text.encode("utf-8", "replace"))
        self._preview.moveCursor(QTextCursor.End)
        self._preview.insertPlainText(text)
        self._shown_chars += len(text)
        if self._shown_chars > PREVIEW_TAIL_CHARS * 2:
            tail = "".join(self._buf)[-PREVIEW_TAIL_CHARS:]
            self._preview.setPlainText(tail)
            self._preview.moveCursor(QTextCursor.End)
            self._shown_chars = len(tail)
        self._size_label.setText(f"已缓存 {_human(self._total_bytes)} / {self._total_chars} 字符")

    def _on_progress(self, p: dict):
        self._progress.setValue(int(p.get("value") or 0))

    def _on_done_text(self, p: dict):
        self._progress.setValue(100)
        self._status.setText(str(p.get("text") or "完成"))
        if self._log_cb:
            self._log_cb(f"📋 日志管理：{p.get('text', '')}")

    def _on_error(self, p: dict):
        text = str(p.get("text") or "未知错误")
        self._status.setText(f"✗ {text}")
        if self._log_cb:
            self._log_cb(f"📋 日志管理失败：{text}")

    # ── 预览操作 ────────────────────────────────────────────────────────
    def _current_text(self) -> str:
        return "".join(self._buf)

    def _clear_preview(self):
        self._buf = []
        self._shown_chars = 0
        self._total_chars = 0
        self._total_bytes = 0
        self._preview.clear()
        self._size_label.setText("0 字节")
        self._progress.setValue(0)

    def _save_as(self):
        text = self._current_text()
        if not text:
            self._status.setText("⚠ 预览是空的，先拉取一段日志")
            return
        default = os.path.join(self._log_dir,
                               f"pulled_{datetime.now().strftime('%Y%m%d_%H%M%S')}.log")
        path, _ = QFileDialog.getSaveFileName(self, "保存日志", default, "日志文件 (*.log *.txt)")
        if not path:
            return
        try:
            with open(path, "w", encoding="utf-8", errors="replace") as f:
                f.write(text)
            self._status.setText(f"✓ 已保存到 {path}")
            if self._log_cb:
                self._log_cb(f"📋 已保存日志：{path}")
        except OSError as e:
            self._status.setText(f"✗ 保存失败: {e}")

    def _copy_all(self):
        text = self._current_text()
        if not text:
            return
        QApplication.clipboard().setText(text)
        self._status.setText(f"✓ 已复制 {len(text)} 字符到剪贴板")

    # ── 后端日志 ────────────────────────────────────────────────────────
    def _fetch_backend(self, log_type: str):
        if self._busy:
            return
        if not self._cloud_ready():
            self._status.setText("⚠ 云端未连接，无法拉取后端日志")
            return
        self._set_busy(True)
        self._status.setText(f"⏳ 正在拉取后端 {log_type} 日志…")
        self._clear_preview()

        def _net():
            self._emit("backend", items=self._backend(log_type))

        self._start(_net)

    def _backend(self, log_type: str) -> tuple[str, str, str]:
        import requests
        try:
            resp = requests.get(self._api("/api/log/fetch"), headers=self._headers(),
                                params={"type": log_type}, timeout=20)
        except Exception as e:                      # noqa: BLE001
            return "", log_type, f"拉取失败: {e}"
        if not resp.ok:
            return "", log_type, f"拉取失败: HTTP {resp.status_code}"
        try:
            data = resp.json()
        except ValueError:
            return "", log_type, "拉取失败: 返回不是 JSON"
        return str(data.get("content") or ""), log_type, str(data.get("source") or "file")

    def _on_backend(self, p: dict):
        items = p.get("items") or ("", "", "")
        content, log_type, source_or_err = items
        if not content:
            self._progress.setValue(100)
            self._status.setText(f"后端 {log_type}: {source_or_err or '无记录'}")
            return
        dest = os.path.join(self._log_dir, f"remote_{log_type}.log")
        try:
            with open(dest, "w", encoding="utf-8") as f:
                f.write(content)
        except OSError as e:
            self._status.setText(f"✗ 写入本地失败: {e}")
            return
        self._clear_preview()
        self._on_chunk({"text": content})
        self._progress.setValue(100)
        tag = "（journald）" if source_or_err == "journald" else ""
        self._status.setText(f"✓ 后端 {log_type}: {_human(len(content.encode('utf-8')))}{tag}"
                             f"，已存 {dest}")

    # ── 本机日志操作 ────────────────────────────────────────────────────
    def _open_local_dir(self):
        try:
            if os.path.isdir(self._log_dir):
                os.startfile(self._log_dir)         # noqa: S606 - 打开资源管理器
            else:
                self._status.setText("⚠ 本地日志目录还不存在")
        except OSError as e:
            self._status.setText(f"✗ 打开目录失败: {e}")

    def _clear_local_logs(self):
        if QMessageBox.question(self, "清空本地日志",
                                "确定把本机所有 .log 文件截断为 0 字节吗？\n"
                                "（正在写入的当天文件也能截断，清空后无法恢复）") != QMessageBox.Yes:
            return
        cleared = failed = 0
        for fname in os.listdir(self._log_dir):
            if not fname.endswith(".log"):
                continue
            try:
                with open(os.path.join(self._log_dir, fname), "w", encoding="utf-8"):
                    pass
                cleared += 1
            except OSError:
                failed += 1
        msg = f"✓ 已清空 {cleared} 个本地日志文件"
        if failed:
            msg += f"（{failed} 个失败）"
        self._status.setText(msg)
        if self._log_cb:
            self._log_cb("📋 已清空本地日志")
        if self._selected()[0] == "self":
            self._refresh_files()
