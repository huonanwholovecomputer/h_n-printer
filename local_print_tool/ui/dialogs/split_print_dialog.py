# -*- coding: utf-8 -*-
"""拆单打印常驻窗：SplitPrintDialog（2026-12-31 用户要求）。

用户口径：空白页拆单的所有弹窗（询问 / 取纸确认）必须统一到同一个窗口里，而且拆单
打印的全过程都要有打印指示窗口（以前打印单面组时没有任何窗口，直到出纸完成才弹一个
QMessageBox 请人确认取走）。大作业分块（超大订单按面自动分块）也按这套思路，用同一个
窗口逐块指示并确认开始下一块。

一个窗口、两种模式、按阶段切换：

    blank 模式（空白页拆单）
      ask             询问要不要拆（拆成两次推荐 / 仍一次打完 / 以后不再问）
      printing_simplex 正在打印第 1/2 批（只需单面的文件）—— 窗口常驻 + 进度
      pickup          单面组已全部出纸，等操作员确认取走 → 开始打印第 2 批
      printing_rest   正在打印第 2/2 批（需要双面的文件）；进入手动双面流程后
                      由「手动双面打印」常驻窗接手翻纸
    big_job 模式（大作业分块）
      big_printing    正在打印第 k/N 块（本块多少面）
      big_wait        第 k 块纸已出完，等操作员点「开始打印第 k+1/N 块」

本窗口只发信号（split_choice / pickup_choice / chunk_continue），由主窗口转给
worker.confirm_*；不直接持有 worker，方便单独渲染/验收。

关窗语义（与旧 QMessageBox 保持一致，绝不擅自开始打印）：
  · ask 阶段关窗 / Esc ⇒ 等同于「仍一次打完」；
  · pickup 阶段关窗 / Esc ⇒ 等同于「还没取走，照打」；
  · 打印中 / 等下一块确认（big_wait）关窗无效 —— 不能用关窗代替确认或取消。
"""
from __future__ import annotations

import sys as _sys

from PySide6.QtCore import Signal, Qt, QElapsedTimer, QTimer
from PySide6.QtWidgets import (QVBoxLayout, QHBoxLayout, QLabel, QPushButton, QProgressBar,
                               QDialog, QWidget)
from window_state_guard import lock_resize

_GUI = _sys.modules.get("gui")
if _GUI is None or not hasattr(_GUI, "APP_VERSION"):
    _GUI = _sys.modules.get("__main__")
if _GUI is None or not hasattr(_GUI, "APP_VERSION"):
    class _GuiProxy:
        """gui 模块尚未注册进 sys.modules（测试只 exec import 段）时延迟解析。"""
        def __getattr__(self, name):
            mod = _sys.modules.get("gui") or _sys.modules.get("__main__")
            return getattr(mod, name)
    _GUI = _GuiProxy()


# 步骤条图标（配色按当前主题在 _theme_colors() 里取：绿=完成 / 蓝=进行中 / 橙=等待 / 灰=未到）
_STEP_ICON = {"done": "√", "active": "●", "wait": "◆", "todo": "○"}


class SplitPrintDialog(QDialog):
    """拆单打印常驻提示窗（空白页拆单 / 大作业分块 共用，见模块 docstring）。"""

    split_choice = Signal(str, bool)     # (choice: "split" / "whole", remember)
    pickup_choice = Signal(bool)         # taken: True=已取走；False=还没取走，照打
    chunk_continue = Signal(bool)        # True=开始打印下一块；False=停止后续分块

    def __init__(self, parent=None, theme_manager=None):
        # 2026-11-17 常驻窗口径：parent 只为兼容旧调用保留，一律丢弃（独立顶层窗，
        # 点它不会把主窗口一起抬到最前）。与 ManualDuplexDialog 同一套。
        super().__init__(None)
        self.setWindowTitle("拆单打印")
        self.setWindowFlag(Qt.WindowStaysOnTopHint, True)
        _GUI._make_resident_tool_window(self)
        lock_resize(self)
        self.setFixedWidth(640)
        self._theme_manager = theme_manager

        self._mode = "idle"       # idle / blank / big_job
        self._stage = "idle"      # ask / printing_simplex / pickup / printing_rest / big_printing / big_wait / done
        self._busy = False        # 已发出回执、等待 worker 下一步（防重复点击）
        self._payload = {}
        self._next_chunk = 0

        lay = QVBoxLayout(self)
        lay.setContentsMargins(18, 14, 18, 14)
        lay.setSpacing(8)

        self._title = QLabel("")
        self._title.setObjectName("splitPrintTitle")
        lay.addWidget(self._title)

        self._steps = QLabel("")
        self._steps.setObjectName("splitPrintSteps")
        self._steps.setTextFormat(Qt.RichText)
        self._steps.setWordWrap(True)
        self._steps.setTextInteractionFlags(Qt.TextSelectableByMouse)
        lay.addWidget(self._steps)

        self._status = QLabel("")
        self._status.setObjectName("splitPrintStatus")
        self._status.setWordWrap(True)
        self._status.setTextInteractionFlags(Qt.TextSelectableByMouse)
        lay.addWidget(self._status)

        self._detail = QLabel("")
        self._detail.setObjectName("splitPrintDetail")
        self._detail.setWordWrap(True)
        self._detail.setTextInteractionFlags(Qt.TextSelectableByMouse)
        lay.addWidget(self._detail)

        self._why = QLabel("")
        self._why.setObjectName("splitPrintWhy")
        self._why.setWordWrap(True)
        self._why.hide()
        lay.addWidget(self._why)

        self._progress_box = QWidget(self)
        self._progress_box.setObjectName("splitPrintProgressBox")
        _pl = QVBoxLayout(self._progress_box)
        _pl.setContentsMargins(0, 2, 0, 2)
        _pl.setSpacing(3)
        self._progress = QProgressBar()
        self._progress.setObjectName("splitPrintProgress")
        self._progress.setRange(0, 1000)
        self._progress.setValue(0)
        self._progress.setTextVisible(False)
        _pl.addWidget(self._progress)
        self._progress_text = QLabel("")
        self._progress_text.setObjectName("splitPrintProgressText")
        self._progress_text.setWordWrap(True)
        _pl.addWidget(self._progress_text)
        self._progress_box.hide()
        lay.addWidget(self._progress_box)

        self._elapsed = QLabel("")
        self._elapsed.setObjectName("splitPrintElapsed")
        self._elapsed.hide()
        lay.addWidget(self._elapsed)

        self._hint = QLabel("")
        self._hint.setObjectName("splitPrintHint")
        self._hint.setWordWrap(True)
        self._hint.hide()
        lay.addWidget(self._hint)

        self._remember = _GUI.ThemedCheckBox("以后不再问：达到拆单条件直接拆",
                                             theme_manager=theme_manager)
        self._remember.setObjectName("splitPrintRemember")
        self._remember.hide()
        lay.addWidget(self._remember)

        row = QHBoxLayout()
        row.addStretch(1)
        self._btn_secondary = QPushButton("")
        self._btn_secondary.setObjectName("splitPrintSecondaryBtn")
        self._btn_secondary.setAutoDefault(False)
        self._btn_secondary.clicked.connect(self._on_secondary)
        row.addWidget(self._btn_secondary)
        self._btn_primary = QPushButton("")
        self._btn_primary.setObjectName("splitPrintPrimaryBtn")
        self._btn_primary.setAutoDefault(False)
        self._btn_primary.clicked.connect(self._on_primary)
        row.addWidget(self._btn_primary)
        lay.addLayout(row)

        self._t0 = QElapsedTimer()
        self._timer = QTimer(self)
        self._timer.setInterval(500)
        self._timer.timeout.connect(self._tick)
        self._apply_theme()
        if theme_manager is not None:
            try:
                theme_manager.theme_changed.connect(self._apply_theme)
            except Exception:
                pass

    # ── 只读状态（验收 / 渲染用）────────────────────────────────────────────

    def current_mode(self) -> str:
        return self._mode

    def current_stage(self) -> str:
        return self._stage

    # ── 主题（深/浅配色与 QSS 一致；无 theme_manager 时按浅色兜底）──────────────

    def _is_dark(self) -> bool:
        tm = getattr(self, "_theme_manager", None)
        try:
            return bool(tm is not None and getattr(tm, "effective_theme", "") == "dark")
        except Exception:
            return False

    def _theme_colors(self) -> dict:
        if self._is_dark():
            return {"done": "#23d18b", "active": "#4da3ff", "wait": "#f5c76a",
                    "todo": "#8a8a8a", "muted": "#9aa0a6", "hint": "#f5c76a",
                    "title": "#e8e8e8"}
        return {"done": "#27ae60", "active": "#2980b9", "wait": "#e67e22",
                "todo": "#95a5a6", "muted": "#7f8c8d", "hint": "#e67e22",
                "title": "#1f2328"}

    def _apply_theme(self, *_args) -> None:
        """主题切换 / 初始化：更新字号与配色（app 级 QSS 管按钮与背景）。"""
        try:
            c = self._theme_colors()
            self._title.setStyleSheet(
                "font-size: 18px; font-weight: 600; color: %s;" % c["title"])
            self._status.setStyleSheet(
                "font-size: 15px; font-weight: 600; color: %s;" % c["title"])
            self._steps.setStyleSheet("font-size: 13px;")
            self._why.setStyleSheet(
                "color: %s; font-size: 12px;" % c["muted"])
            self._progress_text.setStyleSheet(
                "color: %s; font-size: 12px;" % c["muted"])
            self._elapsed.setStyleSheet(
                "color: %s; font-size: 12px;" % c["muted"])
            self._hint.setStyleSheet("color: %s; font-size: 12px;" % c["hint"])
            self._render_steps_for_state()
        except Exception:
            pass

    def _render_steps_for_state(self) -> None:
        try:
            st = self._stage
            if st in ("ask", "printing_simplex", "pickup", "printing_rest"):
                self._steps.setText(self._blank_steps_html(st))
            elif st == "big_printing":
                p = self._payload or {}
                total = max(1, int(p.get("total") or 1))
                idx = max(1, int(p.get("index") or 1))
                self._steps.setText(self._chunk_steps_html(total, idx - 1, idx))
            elif st == "big_wait":
                p = self._payload or {}
                done = max(1, int(p.get("index_done") or 1))
                total = max(1, int(p.get("total") or 1))
                nxt = max(done + 1, int(p.get("next_index") or (done + 1)))
                self._steps.setText(self._chunk_steps_html(total, done, 0, waiting=nxt))
        except Exception:
            pass

    # ── 公共状态切换 ────────────────────────────────────────────────────────

    def _blank_steps_html(self, active_stage: str) -> str:
        order = ["ask", "printing_simplex", "pickup", "printing_rest"]
        labels = ["确认拆单", "打印单面组", "取走并确认", "打印双面组"]
        cur = order.index(active_stage) if active_stage in order else -1
        items = []
        for i, (name, key) in enumerate(zip(labels, order)):
            state = "done" if i < cur else ("active" if i == cur else "todo")
            items.append((name, state))
        return self._steps_html(items)

    def _chunk_steps_html(self, total: int, done_upto: int, active: int,
                          waiting: int = 0) -> str:
        """分块步骤条：块数少就逐块列 ✓/▶/⏸/○；块多（>8）只列摘要，避免一行放不下。"""
        total = max(0, int(total or 0))
        if total <= 8:
            items = []
            for i in range(1, total + 1):
                if i <= done_upto:
                    state = "done"
                elif waiting and i == waiting:
                    state = "wait"
                elif i == active:
                    state = "active"
                else:
                    state = "todo"
                items.append((f"第{i}块", state))
            return self._steps_html(items)
        parts = [("共 %d 块" % total, "done")]
        if done_upto:
            parts.append(("已完成 %d 块" % done_upto, "done"))
        if active:
            parts.append(("正在第 %d 块" % active, "active"))
        if waiting:
            parts.append(("第 %d 块待确认" % waiting, "wait"))
        return self._steps_html(parts)

    def _steps_html(self, items) -> str:
        colors = self._theme_colors()
        bits = []
        for text, state in items:
            color = colors.get(state, colors["todo"])
            icon = _STEP_ICON.get(state, _STEP_ICON["todo"])
            weight = "bold" if state in ("active", "wait") else "normal"
            bits.append("<span style='color:%s; font-weight:%s'>%s %s</span>"
                        % (color, weight, icon, text))
        return "　".join(bits)

    def _relayout(self) -> None:
        try:
            self.layout().activate()
            self.adjustSize()
        except Exception:
            pass

    def _start_clock(self) -> None:
        try:
            self._t0.restart()
            self._elapsed.show()
            self._timer.start()
            self._tick()
        except Exception:
            pass

    def _stop_clock(self) -> None:
        try:
            self._timer.stop()
            self._elapsed.hide()
        except Exception:
            pass

    def _tick(self) -> None:
        try:
            if not self._t0.isValid():
                return
            sec = self._t0.elapsed() / 1000.0
            try:
                text = _GUI.format_duration(int(sec))
            except Exception:
                text = "%02d:%02d" % (int(sec) // 60, int(sec) % 60)
            self._elapsed.setText("已用 %s" % text)
        except Exception:
            pass

    def _set_busy(self, text: str) -> None:
        """点了按钮之后：主按钮置灰并换成过渡文案，副按钮收起，防止重复发回执。"""
        self._busy = True
        self._btn_primary.setText(text)
        self._btn_primary.setEnabled(False)
        self._btn_primary.setDefault(False)
        self._btn_secondary.hide()
        self._remember.hide()

    # ── 空白页拆单：四个阶段 ────────────────────────────────────────────────

    def show_blank_ask(self, payload: dict | None = None) -> None:
        """询问要不要拆（替代旧「空白页率偏高」QMessageBox）。"""
        p = dict(payload or {})
        self._mode = "blank"
        self._stage = "ask"
        self._busy = False
        self._payload = p
        manual = bool(p.get("manual_duplex", True))
        hint = str(p.get("hint") or "")
        try:
            percent = float(p.get("percent") or 0.0)
        except (TypeError, ValueError):
            percent = 0.0
        sheets = int(p.get("sheets") or 0)
        blanks = int(p.get("blanks") or 0)
        singles = int(p.get("singles") or 0)
        duplex = int(p.get("duplex") or 0)

        self.setWindowTitle("空白页拆单打印")
        self._title.setText("空白页拆单打印")
        self._steps.setText(self._blank_steps_html("ask"))
        self._status.setText("这一单要拆成两次打印吗？")
        head = _GUI.blank_split.ask_head(hint, percent, sheets, blanks)
        self._detail.setText("%s\n只需单面的文件 %d 个，需要双面的文件 %d 个。"
                             % (head, singles, duplex))
        try:
            how, good, cost = _GUI.blank_split.split_copy(manual)
        except Exception:
            how = good = cost = ""
        self._why.setText("\n".join(t for t in (how, good, cost) if t))
        self._why.show()
        self._hint.setText("确认后先打印只需单面的那一批；这一叠全部出纸后，"
                           "会在这个窗口请你确认取走，再开始打印双面文件。")
        self._hint.show()
        self._remember.setChecked(False)
        self._remember.show()
        self._progress_box.hide()
        self._stop_clock()
        self._btn_primary.setText("拆成两次（推荐）")
        self._btn_primary.setEnabled(True)
        self._btn_primary.show()
        self._btn_secondary.setText("仍一次打完")
        self._btn_secondary.setEnabled(True)
        self._btn_secondary.show()
        self._btn_primary.setDefault(True)
        self._btn_secondary.setDefault(False)
        self._relayout()

    def show_blank_printing(self, phase: str, payload: dict | None = None) -> None:
        """正在打印某一批：phase = "simplex"（第 1/2 批）或 "rest"（第 2/2 批）。

        窗口从确认拆单/取纸之后**一直留在这里**显示进度，不再出现"打印单面组时没窗口"
        的空档（2026-12-31 用户现场）。
        """
        p = dict(payload or {})
        rest = str(phase or "") == "rest"
        self._mode = "blank"
        self._stage = "printing_rest" if rest else "printing_simplex"
        self._busy = False
        self._payload = p
        files = int(p.get("files") or 0)
        sheets = int(p.get("sheets") or 0)

        self.setWindowTitle("空白页拆单打印")
        self._title.setText("空白页拆单打印")
        self._steps.setText(self._blank_steps_html(self._stage))
        if rest:
            self._status.setText("正在打印第 2/2 批：需要双面的文件")
            self._hint.setText("正在打印，请稍候；需要人工翻纸时由「手动双面打印」"
                               "常驻窗接手，翻纸确认不会丢。")
        else:
            self._status.setText("正在打印第 1/2 批：只需单面的文件")
            self._hint.setText("正在打印，请稍候；这一叠全部出纸后会在这个窗口请你确认取走，"
                               "再开始打印双面文件。")
        self._detail.setText("%d 个文件 · 共 %d 张纸" % (files, sheets))
        self._why.hide()
        self._hint.show()
        self._remember.hide()
        self._progress_box.show()
        self._progress.setRange(0, 1000)
        self._progress.setValue(0)
        self._progress_text.setText("已送 0 / — 面")
        self._start_clock()
        self._btn_primary.setText("正在打印，请稍候…")
        self._btn_primary.setEnabled(False)
        self._btn_primary.show()
        self._btn_primary.setDefault(False)
        self._btn_secondary.hide()
        self._relayout()

    def show_blank_pickup(self, payload: dict | None = None) -> None:
        """单面组已全部出纸：等操作员取走并确认开始第 2 批（替代旧「单面文件已打完」框）。"""
        p = dict(payload or {})
        manual = bool(p.get("manual_duplex", True))
        sheets = int(p.get("sheets") or 0)
        files = int(p.get("files") or 0)
        self._mode = "blank"
        self._stage = "pickup"
        self._busy = False
        self._payload = p

        self.setWindowTitle("空白页拆单打印")
        self._title.setText("空白页拆单打印")
        self._steps.setText(self._blank_steps_html("pickup"))
        self._status.setText("单面组已打完，请把这一叠取走")
        try:
            pk = _GUI.blank_split.pickup_copy(manual)
        except Exception:
            pk = "请把这一叠取走，再点「已取走，开始打印双面文件」。"
        self._detail.setText(
            "只需单面的 %d 个文件已经打完（约 %d 张），正落在出纸槽里。\n%s"
            % (files, sheets, pk))
        self._why.hide()
        self._hint.setText("点「已取走，开始打印双面文件」后才会开始第 2 批；"
                           "不取也能继续打，只是双面那几份会压在上面，取纸时容易混。")
        self._hint.show()
        self._remember.hide()
        self._progress_box.hide()
        self._stop_clock()
        self._btn_primary.setText("已取走，开始打印双面文件")
        self._btn_primary.setEnabled(True)
        self._btn_primary.show()
        self._btn_primary.setDefault(True)
        self._btn_secondary.setText("还没取走，照打")
        self._btn_secondary.setEnabled(True)
        self._btn_secondary.show()
        self._btn_secondary.setDefault(False)
        self._relayout()

    # ── 大作业分块：同一窗口，逐块确认 ──────────────────────────────────────

    def show_big_job_printing(self, payload: dict | None = None) -> None:
        """大作业分块：正在打印第 k/N 块。"""
        p = dict(payload or {})
        self._mode = "big_job"
        self._stage = "big_printing"
        self._busy = False
        self._payload = p
        idx = max(1, int(p.get("index") or 1))
        total = max(1, int(p.get("total") or 1))
        sides = int(p.get("sides") or 0)
        all_sides = int(p.get("all_sides") or 0)

        self.setWindowTitle("大作业分块打印")
        self._title.setText("大作业分块打印")
        self._steps.setText(self._chunk_steps_html(total, idx - 1, idx))
        self._status.setText("正在打印第 %d / %d 块（本块 %d 面）" % (idx, total, sides))
        if all_sides > 0:
            self._detail.setText(
                "整单共 %d 面，超过阈值后自动分为 %d 块；一块的纸出完、落进出纸槽后"
                "才会发下一块。" % (all_sides, total))
        else:
            self._detail.setText("一块的纸出完、落进出纸槽后才会发下一块。")
        self._why.hide()
        self._hint.setText("正在打印，请稍候；本块出完后会在本窗口由你确认是否开始下一块。")
        self._hint.show()
        self._remember.hide()
        self._progress_box.show()
        self._progress.setRange(0, 1000)
        self._progress.setValue(0)
        self._progress_text.setText("已送 0 / — 面")
        self._start_clock()
        self._btn_primary.setText("正在打印，请稍候…")
        self._btn_primary.setEnabled(False)
        self._btn_primary.show()
        self._btn_primary.setDefault(False)
        self._btn_secondary.hide()
        self._relayout()

    def show_big_job_wait(self, payload: dict | None = None) -> None:
        """大作业分块：第 k 块纸已出完，等操作员确认开始第 k+1 块。"""
        p = dict(payload or {})
        self._mode = "big_job"
        self._stage = "big_wait"
        self._busy = False
        self._payload = p
        done = max(1, int(p.get("index_done") or 1))
        total = max(1, int(p.get("total") or 1))
        nxt = max(done + 1, int(p.get("next_index") or (done + 1)))
        sides_done = int(p.get("sides_done") or 0)
        next_sides = int(p.get("next_sides") or 0)
        self._next_chunk = nxt

        self.setWindowTitle("大作业分块打印")
        self._title.setText("大作业分块打印")
        self._steps.setText(self._chunk_steps_html(total, done, 0, waiting=nxt))
        self._status.setText("第 %d / %d 块已出完（%d 面）" % (done, total, sides_done))
        self._detail.setText(
            "这一块的纸已全部落进出纸槽。确认纸叠正常后，再开始打印下一块"
            "（第 %d / %d 块，%d 面）。" % (nxt, total, next_sides))
        self._why.hide()
        self._hint.setText("点下面的按钮才会开始下一块，不会自动继续。")
        self._hint.show()
        self._remember.hide()
        self._stop_clock()
        self._btn_primary.setText("开始打印第 %d / %d 块" % (nxt, total))
        self._btn_primary.setEnabled(True)
        self._btn_primary.show()
        self._btn_primary.setDefault(False)
        self._btn_secondary.hide()
        self._relayout()

    # ── 进度 / 收尾 ─────────────────────────────────────────────────────────

    def set_progress(self, current: int, total: int, status: str = "") -> None:
        """主窗口 _on_progress 转进来：只刷新打印阶段的进度条（其它阶段忽略）。"""
        if self._stage not in ("printing_simplex", "printing_rest", "big_printing"):
            return
        try:
            tot = max(1, int(total or 0))
            cur = max(0, min(int(current or 0), tot))
            self._progress.setRange(0, tot)
            self._progress.setValue(cur)
            self._progress_text.setText("已送 %d / %d 面" % (cur, tot))
        except Exception:
            pass

    def finish(self, text: str = "") -> None:
        """整单结束 / 被取消：停表并收窗（不销毁，下一批复用）。"""
        self._stop_clock()
        self._busy = False
        self._mode = "idle"
        self._stage = "done"
        self.hide()

    # ── 按钮 / 关窗 ─────────────────────────────────────────────────────────

    def _on_primary(self) -> None:
        try:
            if self._busy:
                return
            st = self._stage
            if st == "ask":
                rem = bool(self._remember.isChecked())
                self._set_busy("正在开始打印第 1 批…")
                self.split_choice.emit("split", rem)
            elif st == "pickup":
                self._set_busy("正在开始打印第 2 批…")
                self.pickup_choice.emit(True)
            elif st == "big_wait":
                nxt = int(self._next_chunk or 0)
                self._set_busy("正在开始打印第 %d 块…" % nxt if nxt else "正在开始打印下一块…")
                self.chunk_continue.emit(True)
        except Exception:
            try:
                _GUI.logger.exception("拆单窗口主按钮处理失败")
            except Exception:
                pass

    def _on_secondary(self) -> None:
        try:
            if self._busy:
                return
            st = self._stage
            if st == "ask":
                self._busy = True
                self.hide()
                self.split_choice.emit("whole", False)
            elif st == "pickup":
                self._set_busy("继续打印第 2 批（未取走）…")
                self.pickup_choice.emit(False)
        except Exception:
            try:
                _GUI.logger.exception("拆单窗口副按钮处理失败")
            except Exception:
                pass

    def _handle_user_close(self) -> bool:
        """关窗语义：返回 True = 已接受关闭（hide）；False = 忽略（打印/等待确认中）。"""
        if self._stage in ("printing_simplex", "printing_rest", "big_printing",
                           "big_wait"):
            return False
        if self._busy:
            return False
        if self._stage == "ask":
            self._busy = True
            self.hide()
            self.split_choice.emit("whole", False)
            return True
        if self._stage == "pickup":
            self._busy = True
            self.hide()
            self.pickup_choice.emit(False)
            return True
        return True

    def closeEvent(self, ev):       # noqa: N802（Qt 命名）
        try:
            if self._handle_user_close():
                ev.accept()
            else:
                ev.ignore()
        except Exception:
            ev.accept()

    def reject(self) -> None:       # Esc 键 = 关窗（不直接隐含 accept/开始打印）
        try:
            if self._handle_user_close():
                self.hide()
        except Exception:
            pass


_EXPORT_NAMES = (
    "SplitPrintDialog",
)
