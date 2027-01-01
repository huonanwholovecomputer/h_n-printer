# -*- coding: utf-8 -*-
"""半成品补救弹窗：DuplexRemedyDialog。

2026-12-22 单文件巨石拆分：自 gui.py 纯搬运。对外类名 / 行为不变。
依赖解析：gui.py 自定义的模块级名字 / 本地模块导入 / 测试会 monkeypatch 的名字通过 ``_GUI.<name>``
在调用时动态读取，保证测试 monkeypatch 与运行时重赋值语义等价；标准库与 PySide6 常规控件按需直接 import。
"""
from __future__ import annotations

from PySide6.QtCore import Signal, Qt
from PySide6.QtWidgets import QVBoxLayout, QHBoxLayout, QSplitter, QTableWidget, QTableWidgetItem, QHeaderView, QLabel, QPushButton, QTextEdit, QDialog, QAbstractItemView
from window_state_guard import allow_maximize


import sys as _sys
_GUI = _sys.modules.get("gui")
if _GUI is None or not hasattr(_GUI, "APP_VERSION"):
    _GUI = _sys.modules.get("__main__")
if _GUI is None or not hasattr(_GUI, "APP_VERSION"):
    class _GuiProxy:
        """gui 模块尚未注册进 sys.modules（例如测试只 exec gui.py 的 import 段）时延迟解析。"""
        def __getattr__(self, name):
            mod = _sys.modules.get("gui") or _sys.modules.get("__main__")
            return getattr(mod, name)
    _GUI = _GuiProxy()

class DuplexRemedyDialog(QDialog):
    """「⚠ 半成品补救…」：列出所有"第 1 趟已打、第 2 趟没打"的批次，让操作员补打或作废。

    为什么要有它（2026-11-10 用户现场要求）：
      翻纸窗上的「⏭ 跳过本任务」、倒计时归零、第 2 趟失败，都会让一批纸停在"只打了
      前一半（或后一半）"的状态。旧程序当场把任务判失败、把标签页冻结，之后**没有任何
      入口**能补打第 2 趟 —— 标签页已锁定，重打又会从头再打一遍第 1 趟，白费纸。
      本窗就是那个入口：

        · ▶ 补打第 2 趟 —— 只打第 2 趟（页序来自台账，与第一次打印走同一份 plan）；
        · 🖨 整单重打 —— 两趟重来（第 2 趟那一叠已经打残 / 纸已经混了就选它）；
        · ✖ 作废 —— 这份纸按失败收尾（订单回落 failed，本地单走 /api/local_order_status）。

    台账本身在 duplex_remedy.py（纯逻辑，可独立验收）；本窗只做展示与发信号，不碰打印。
    """

    pass2_requested = Signal(str)      # 记录 id
    reprint_requested = Signal(str)
    abandon_requested = Signal(str)

    def __init__(self, parent=None):
        super().__init__(parent)
        self.setWindowTitle("⚠ 半成品补救")
        self.resize(900, 580)
        self.setMinimumSize(720, 420)
        allow_maximize(self)
        self._records: dict[str, dict] = {}

        root = QVBoxLayout(self)
        hint = QLabel(
            "这里列出「第 1 趟已打出、第 2 趟还没打」的批次 —— 纸还在出纸槽里，"
            "别拿走、别混进别的纸。补打只会打第 2 趟，不会重打第 1 趟。")
        hint.setWordWrap(True)
        root.addWidget(hint)

        split = QSplitter(Qt.Horizontal)
        self._table = QTableWidget(0, 4)
        _GUI._enable_smooth_scroll(self._table)
        self._table.setHorizontalHeaderLabels(["时间", "状态", "张数", "订单"])
        self._table.setSelectionBehavior(QAbstractItemView.SelectRows)
        self._table.setSelectionMode(QAbstractItemView.SingleSelection)
        self._table.verticalHeader().setVisible(False)
        self._table.setEditTriggers(QAbstractItemView.NoEditTriggers)
        hh = self._table.horizontalHeader()
        hh.setSectionResizeMode(0, QHeaderView.ResizeToContents)
        hh.setSectionResizeMode(1, QHeaderView.ResizeToContents)
        hh.setSectionResizeMode(2, QHeaderView.ResizeToContents)
        hh.setSectionResizeMode(3, QHeaderView.Stretch)
        self._table.itemSelectionChanged.connect(self._on_select)
        split.addWidget(self._table)

        self._detail = QTextEdit(self)
        _GUI._enable_smooth_scroll(self._detail)
        self._detail.setReadOnly(True)
        self._detail.setPlaceholderText("选中左侧一条记录，这里会显示两趟页序与处理步骤。")
        split.addWidget(self._detail)
        split.setStretchFactor(0, 3)
        split.setStretchFactor(1, 4)
        root.addWidget(split, 1)

        row = QHBoxLayout()
        self._btn_pass2 = QPushButton("▶ 补打第 2 趟")
        self._btn_pass2.setToolTip("只打第 2 趟：按台账里的页序接着打，不会重打第 1 趟")
        self._btn_pass2.clicked.connect(self._emit_pass2)
        self._btn_reprint = QPushButton("🖨 整单重打")
        self._btn_reprint.setToolTip("两趟从头重来（需要白纸 + 再翻一次纸）；"
                                     "第 2 趟已经打残、纸已混了就选它")
        self._btn_reprint.clicked.connect(self._emit_reprint)
        self._btn_abandon = QPushButton("✖ 作废（按失败收尾）")
        self._btn_abandon.setToolTip("这份纸不要了：订单回落「失败」，台账记录归档")
        self._btn_abandon.clicked.connect(self._emit_abandon)
        self._btn_close = QPushButton("关闭")
        self._btn_close.clicked.connect(self.close)
        row.addWidget(self._btn_pass2)
        row.addWidget(self._btn_reprint)
        row.addWidget(self._btn_abandon)
        row.addStretch(1)
        row.addWidget(self._btn_close)
        root.addLayout(row)
        # ★ 2026-11-16：三个动作按钮都不是默认按钮 —— 「▶ 补打第 2 趟」一按就真的走纸，
        #   「🖨 整单重打」白打一遍第 1 趟，「✖ 作废」把订单按失败收尾。旧写法让 Qt
        #   在显示那一刻挑第一个可用的 autoDefault，回车/空格就会误触。见 safe_confirm.py。
        _GUI.safe_confirm.defuse_dialog_buttons(
            self._btn_pass2, self._btn_reprint, self._btn_abandon, self._btn_close)

    def showEvent(self, ev):
        # 焦点落窗口本身、不落按钮：回车/空格不替操作员执行补打或作废。
        super().showEvent(ev)
        _GUI.safe_confirm.focus_dialog_not_button(self)

    # ── 数据 ──

    def reload(self, records=None) -> None:
        """重新读台账并刷新列表（保留当前选中项）。空列表时按钮全禁用并提示。"""
        recs = _GUI.duplex_remedy.pending() if records is None else list(records)
        keep = self._current_id()
        self._records = {str(r.get("id")): r for r in recs if isinstance(r, dict)}
        self._table.blockSignals(True)
        self._table.setRowCount(0)
        for rec in recs:
            rid = str(rec.get("id"))
            row = self._table.rowCount()
            self._table.insertRow(row)
            cells = [str(rec.get("created_at") or ""),
                     _GUI.duplex_remedy.stage_label(rec),
                     str(int(rec.get("sheet_count") or 0)),
                     _GUI.duplex_remedy.order_text(rec)]
            for col, text in enumerate(cells):
                item = QTableWidgetItem(text)
                item.setData(Qt.UserRole, rid)
                self._table.setItem(row, col, item)
        self._table.blockSignals(False)
        if not recs:
            self._detail.setPlainText("没有待补救的半成品批次。")
            self._update_buttons(None)
            return
        target = 0
        if keep:
            for r in range(self._table.rowCount()):
                it = self._table.item(r, 0)
                if it is not None and it.data(Qt.UserRole) == keep:
                    target = r
                    break
        self._table.selectRow(target)
        self._on_select()

    def _current_id(self) -> str:
        it = self._table.currentItem()
        if it is None:
            return ""
        return str(it.data(Qt.UserRole) or "")

    def _current_record(self) -> dict | None:
        return self._records.get(self._current_id())

    def _on_select(self):
        rec = self._current_record()
        if rec is None:
            self._detail.setPlainText("没有待补救的半成品批次。")
            self._update_buttons(None)
            return
        self._detail.setPlainText(_GUI.duplex_remedy.describe(rec))
        self._update_buttons(rec)

    def _update_buttons(self, rec: dict | None):
        probs = _GUI.duplex_remedy.problems(rec) if rec is not None else ["没有待补救的批次"]
        can_print = rec is not None and not probs
        self._btn_pass2.setEnabled(can_print and str(rec.get("stage")) != _GUI.duplex_remedy.STAGE_PASS2_PARTIAL)
        self._btn_reprint.setEnabled(can_print)
        self._btn_abandon.setEnabled(rec is not None)
        if rec is None:
            return
        if probs:
            self._btn_pass2.setToolTip("这一条暂时不能补打：" + "；".join(probs))
            self._btn_reprint.setToolTip("这一条暂时不能重打：" + "；".join(probs))
        else:
            self._btn_pass2.setToolTip(
                "只打第 2 趟：按台账里的页序接着打，不会重打第 1 趟")
            self._btn_reprint.setToolTip(
                "两趟从头重来（需要白纸 + 再翻一次纸）；第 2 趟已经打残、纸已混了就选它")
        self._update_reason_hint(rec)

    def _update_reason_hint(self, rec: dict):
        """第 2 趟已经打残的批次不允许「补打第 2 趟」：那叠纸已经废了，只能整单重打。"""
        if str(rec.get("stage")) == _GUI.duplex_remedy.STAGE_PASS2_PARTIAL:
            self._btn_pass2.setToolTip(
                "第 2 趟已经打了一部分：这叠纸不能再补第 2 趟，请用「整单重打」或「作废」")

    def _emit_pass2(self):
        rid = self._current_id()
        if rid:
            self.pass2_requested.emit(rid)

    def _emit_reprint(self):
        rid = self._current_id()
        if rid:
            self.reprint_requested.emit(rid)

    def _emit_abandon(self):
        rid = self._current_id()
        if rid:
            self.abandon_requested.emit(rid)


_EXPORT_NAMES = (
    "DuplexRemedyDialog",
)
