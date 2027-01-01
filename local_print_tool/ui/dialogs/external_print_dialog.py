# -*- coding: utf-8 -*-
"""外部打印弹窗：外部打印桥 / 页数补录提示 / 外部打印账本窗口。

2026-12-22 单文件巨石拆分：自 gui.py 纯搬运。对外类名 / 行为不变。
依赖解析：gui.py 自定义的模块级名字 / 本地模块导入 / 测试会 monkeypatch 的名字通过 ``_GUI.<name>``
在调用时动态读取，保证测试 monkeypatch 与运行时重赋值语义等价；标准库与 PySide6 常规控件按需直接 import。
"""
from __future__ import annotations

import os
from PySide6.QtCore import Signal, Qt, QObject
from PySide6.QtWidgets import QVBoxLayout, QHBoxLayout, QTableWidget, QTableWidgetItem, QHeaderView, QLabel, QComboBox, QSpinBox, QSizePolicy, QPushButton, QDialog, QAbstractItemView
from window_state_guard import allow_maximize, lock_resize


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

class ExternalPrintBridge(QObject):
    """监视线程 → 主线程的唯一通道。

    监视线程（print_watch.PrintJobWatcher）里**绝不碰 Qt**：它只调 emit。本对象在主线程创建，
    跨线程 emit 走 Qt 的排队连接 ⇒ 槽函数在主线程执行（与 cloud_client 的写法同一套）。
    """

    detected = Signal(object)      # ExternalPrint — 检测到一条外部打印
    logged = Signal(str)           # 一行日志：起停 / 虚拟打印机跳过 / 陈年残留…


class ExternalPagesPromptDialog(QDialog):
    """页数（或单双面）未确认时的**非模态**补录提示。

    为什么非模态：出纸现场不能被人点掉一个弹窗卡住 —— 模态框会连带攒批翻纸窗、云端接单
    一起停摆。所以 show() 就走、60 秒自动关，也可以直接关掉、事后到「外部打印账本」里补。
    这是 1020 拿不到页数时**给操作员的唯一兜底**（见 print_watch 模块头 ③）。
    """

    AUTO_CLOSE_MS = 60000

    def __init__(self, item, parent=None, simplex_price: float = 0.0, duplex_price: float = 0.0,
                 on_submit=None):
        super().__init__(parent)
        self._item = item
        self._simplex = float(simplex_price)
        self._duplex = float(duplex_price)
        self._on_submit = on_submit

        self.setWindowTitle("外部打印：补录页数")
        self.setWindowModality(Qt.NonModal)
        lock_resize(self)
        self.setMinimumWidth(460)

        lay = QVBoxLayout(self)
        head = QLabel(f"检测到<b>绕过本工具</b>的打印作业：<br>"
                      f"打印机：{item.printer}<br>"
                      f"文档：{item.document or '(无文档名)'}　用户：{item.user or '(未知)'}<br>"
                      f"时间：{item.detected_at}")
        head.setWordWrap(True)
        lay.addWidget(head)

        hint = QLabel("这项作业的页数或单双面没能自动读到（主机型驱动如 HP LaserJet 1020 不回报页数）。"
                      "请按纸数填一下并确认单双面 —— 保存后到「外部打印账本」点「标记已处理」才计入合计；"
                      "不填就先留着，之后仍可在账本里补。")
        hint.setWordWrap(True)
        hint.setStyleSheet("font-size: 11px;")
        lay.addWidget(hint)

        row = QHBoxLayout()
        row.addWidget(QLabel("实际页数："))
        self._pages = QSpinBox()
        _GUI._disable_spin_wheel(self._pages)
        self._pages.setRange(0, 9999)
        self._pages.setValue(int(item.pages or 0))
        self._pages.setSpecialValueText("未知")
        self._pages.valueChanged.connect(lambda _v: self._refresh_amount())
        row.addWidget(self._pages, 1)

        row.addWidget(QLabel("单双面："))
        self._duplex_box = QComboBox()
        self._duplex_box.addItem("待确认", "")
        self._duplex_box.addItem("单面", _GUI.print_watch.DUPLEX_OFF)
        self._duplex_box.addItem("双面", _GUI.print_watch.DUPLEX_ON)
        idx = {_GUI.print_watch.DUPLEX_OFF: 1, _GUI.print_watch.DUPLEX_ON: 2}.get(item.duplex, 0)
        self._duplex_box.setCurrentIndex(idx)
        self._duplex_box.currentIndexChanged.connect(lambda _i: self._refresh_amount())
        row.addWidget(self._duplex_box, 1)
        lay.addLayout(row)

        self._amount = QLabel("")
        lay.addWidget(self._amount)

        btns = QHBoxLayout()
        btns.addStretch(1)
        save = QPushButton("保存")
        save.clicked.connect(self._on_save)
        later = QPushButton("稍后补")
        later.clicked.connect(self.close)
        btns.addWidget(save)
        btns.addWidget(later)
        lay.addLayout(btns)

        self._refresh_amount()
        _GUI.QTimer.singleShot(self.AUTO_CLOSE_MS, self.close)

    def _current_duplex(self) -> str:
        return str(self._duplex_box.currentData() or "")

    def _refresh_amount(self):
        preview = _GUI.print_watch.ExternalPrint(job_id=self._item.job_id, pages=self._pages.value(),
                                            duplex=self._current_duplex(),
                                            copies=self._item.copies)
        value = _GUI.print_watch.amount_for(preview, self._simplex, self._duplex)
        self._amount.setText("预估金额：" + ("待确认（页数或单双面还没定）" if value is None
                                          else f"¥{value:.2f}"))

    def _on_save(self):
        if self._on_submit is not None:
            try:
                self._on_submit(self._item, self._pages.value(), self._current_duplex())
            except Exception as e:
                _GUI.logger.warning(f"外部打印补录失败: {e}")
        self.close()


class ExternalPrintDialog(QDialog):
    """「选项 → 外部打印账本…」：外部打印清单 + 补录页数 / 标记已处理 / 导出 CSV / 清空。"""

    COLUMNS = ["时间", "打印机", "文档", "用户", "页数", "单双面", "彩色", "金额", "来源", "状态"]

    def __init__(self, store, simplex_price: float = 0.0, duplex_price: float = 0.0, parent=None):
        super().__init__(parent)
        self._store = store
        self._simplex = float(simplex_price)
        self._duplex = float(duplex_price)
        self._row_index: list[int] = []        # 表格行 → 账本下标（账本按时间正序，表格新在上）

        self.setWindowTitle("🧾 外部打印账本")
        self.resize(960, 580)
        self.setMinimumSize(780, 460)
        allow_maximize(self)

        root = QVBoxLayout(self)
        tip = QLabel("下列作业是「绕过本工具」直接发到打印机的（Word 等任意软件）。"
                     "程序只检测和记账、不阻断出纸。页数与单双面都自动读到的会直接记为「已确认」并计钱；"
                     "显示「待处理」的是没读全的，补录页数后点「标记已处理」才计入合计。")
        tip.setWordWrap(True)
        root.addWidget(tip)

        # 空态：占住表格那片空间并**居中**（旧写法把标签顶在上沿，表格一隐藏就剩一大块空白，
        # 汇总行还被顶到窗口中间 —— 2026-10-28 用户截图）。只有它可见时才吃掉拉伸空间。
        self._empty = QLabel("🧾\n\n还没有检测到外部打印\n"
                             "勾选「选项 → 外部打印监视」后，绕过本工具的作业会出现在这里")
        self._empty.setWordWrap(True)
        self._empty.setAlignment(Qt.AlignCenter)
        self._empty.setSizePolicy(QSizePolicy.Expanding, QSizePolicy.Expanding)
        self._empty.setStyleSheet("color: #888; font-size: 13px;")
        root.addWidget(self._empty, 1)

        self._table = QTableWidget(0, len(self.COLUMNS))
        _GUI._enable_smooth_scroll(self._table)
        self._table.setHorizontalHeaderLabels(self.COLUMNS)
        self._table.setSelectionBehavior(QAbstractItemView.SelectRows)
        self._table.setEditTriggers(QAbstractItemView.NoEditTriggers)
        self._table.verticalHeader().setVisible(False)
        hdr = self._table.horizontalHeader()
        for col in range(len(self.COLUMNS)):
            hdr.setSectionResizeMode(col, QHeaderView.ResizeToContents)
        hdr.setSectionResizeMode(2, QHeaderView.Stretch)     # 文档名撑开
        root.addWidget(self._table, 1)

        self._summary = QLabel("")
        root.addWidget(self._summary)

        btns = QHBoxLayout()
        self._btn_pages = QPushButton("补录页数…")
        self._btn_pages.setToolTip("改选中行的实际页数（来源列会标成「人工」），金额按配置单价重算")
        self._btn_pages.clicked.connect(self._on_edit_pages)
        self._btn_done = QPushButton("标记已处理")
        self._btn_done.setToolTip("人工确认这笔确实出纸了（页数与单双面自动读到的作业无需再点）；"
                                  "只有已确认的记录才计入「已确认金额合计」")
        self._btn_done.clicked.connect(self._on_mark_done)
        self._btn_ignore = QPushButton("标记已忽略")
        self._btn_ignore.setToolTip("没出纸（队列里取消了 / 打印失败 / 只是试打）：留档但永不计入合计"
                                    "（自动记账的发现没出纸，也在这里撤销）")
        self._btn_ignore.clicked.connect(self._on_mark_ignored)
        self._btn_csv = QPushButton("导出 CSV…")
        self._btn_csv.clicked.connect(self._on_export_csv)
        self._btn_clear = QPushButton("清空")
        self._btn_clear.clicked.connect(self._on_clear)
        close_btn = QPushButton("关闭")
        close_btn.clicked.connect(self.close)
        btns.addWidget(self._btn_pages)
        btns.addWidget(self._btn_done)
        btns.addWidget(self._btn_ignore)
        btns.addWidget(self._btn_csv)
        btns.addStretch(1)
        btns.addWidget(self._btn_clear)
        btns.addWidget(close_btn)
        root.addLayout(btns)

        self._table.itemSelectionChanged.connect(self._sync_buttons)
        self.reload()

    # ── 数据 ──

    def set_prices(self, simplex_price: float, duplex_price: float):
        self._simplex = float(simplex_price)
        self._duplex = float(duplex_price)
        self.reload()

    def _amount_text(self, item) -> str:
        value = _GUI.print_watch.amount_for(item, self._simplex, self._duplex)
        return "待确认" if value is None else f"{value:.2f}"

    def reload(self):
        items = self._store.load()
        ordered = list(reversed(items))          # 最新的在最上面
        self._row_index = [len(items) - 1 - i for i in range(len(ordered))]
        self._table.setRowCount(len(ordered))
        total = 0.0
        pending_total = 0.0
        unknown = 0
        pending = 0
        for row, item in enumerate(ordered):
            cells = [item.detected_at, item.printer, item.document, item.user,
                     f"{item.pages} 页" if item.pages > 0 else "未确认",
                     _GUI.print_watch.duplex_label(item.duplex),
                     _GUI.print_watch.color_label(item.color),
                     self._amount_text(item),
                     _GUI.print_watch.SOURCE_LABELS.get(item.pages_source, item.pages_source),
                     _GUI.print_watch.STATUS_LABELS.get(item.status, item.status)]
            for col, text in enumerate(cells):
                self._table.setItem(row, col, QTableWidgetItem(str(text)))
            value = _GUI.print_watch.amount_for(item, self._simplex, self._duplex)
            # 只有「已处理」才计入合计：待处理 = 还没人确认这张纸真的出来了
            # （2026-10-28 现场：拔掉 USB 后发起的作业从没出纸，却被算进了合计）
            if value is not None and item.status == _GUI.print_watch.STATUS_CONFIRMED:
                total += value
            elif value is not None and item.status == _GUI.print_watch.STATUS_NEW:
                pending_total += value
            if item.pages <= 0:
                unknown += 1
            if item.status == _GUI.print_watch.STATUS_NEW:
                pending += 1
        empty = not ordered
        self._empty.setVisible(empty)
        self._table.setVisible(not empty)
        self._summary.setVisible(not empty)     # 空态不显示「共 0 条 …」，免得悬在中间
        self._summary.setText(
            f"共 {len(ordered)} 条｜已确认金额合计 ¥{total:.2f}"
            f"｜待处理 {pending} 条"
            + (f"（¥{pending_total:.2f}，未计入）" if pending else "")
            + (f"｜页数未确认 {unknown} 条（需人工补录）" if unknown else ""))
        self._sync_buttons()

    def _current_index(self):
        row = self._table.currentRow()
        if row < 0 or row >= len(self._row_index):
            return None
        return self._row_index[row]

    def _current_item(self):
        idx = self._current_index()
        return None if idx is None else self._store.load()[idx]

    def _sync_buttons(self):
        has_row = self._current_index() is not None
        item = self._current_item() if has_row else None
        status = getattr(item, "status", "")
        for btn in (self._btn_pages,):
            btn.setEnabled(has_row)
        # 已经处理/忽略的行不必再点一次（按钮灰掉，状态一眼看得懂）
        self._btn_done.setEnabled(has_row and status != _GUI.print_watch.STATUS_CONFIRMED)
        self._btn_ignore.setEnabled(has_row and status != _GUI.print_watch.STATUS_IGNORED)
        self._btn_csv.setEnabled(True)
        self._btn_clear.setEnabled(True)

    # ── 操作 ──

    def _on_edit_pages(self):
        item = self._current_item()
        idx = self._current_index()
        if item is None or idx is None:
            return
        from PySide6.QtWidgets import QInputDialog
        dlg = QInputDialog(self)
        dlg.setWindowTitle("补录页数")
        dlg.setLabelText(f"「{item.document or item.printer}」实际印了几页？")
        dlg.setInputMode(QInputDialog.InputMode.IntInput)
        dlg.setIntRange(1, 9999)
        dlg.setIntValue(max(int(item.pages or 1), 1))
        dlg.setIntStep(1)
        lock_resize(dlg)
        ok = dlg.exec() == QInputDialog.DialogCode.Accepted
        value = int(dlg.intValue())
        if not ok or value <= 0:
            return
        self._store.set_pages(idx, value)
        self.reload()

    def _on_mark_done(self):
        idx = self._current_index()
        if idx is None:
            return
        self._store.set_status(idx, _GUI.print_watch.STATUS_CONFIRMED)
        self.reload()

    def _on_mark_ignored(self):
        idx = self._current_index()
        if idx is None:
            return
        self._store.set_status(idx, _GUI.print_watch.STATUS_IGNORED)
        self.reload()

    def _on_export_csv(self):
        default = os.path.join(os.path.expanduser("~"), "外部打印账本.csv")
        path, _sel = _GUI.QFileDialog.getSaveFileName(self, "导出外部打印账本", default, "CSV 文件 (*.csv)")
        if not path:
            return
        try:
            n = self._store.to_csv(path, self._simplex, self._duplex)
        except Exception as e:
            _GUI.QMessageBox.warning(self, "导出失败", f"写 CSV 失败：{e}")
            return
        _GUI.QMessageBox.information(self, "已导出", f"共 {n} 条已写入：\n{path}")

    def _on_clear(self):
        if _GUI.QMessageBox.question(self, "清空账本",
                                "清空后这些外部打印记录就没了（建议先导出 CSV）。确定清空？",
                                _GUI.QMessageBox.Yes | _GUI.QMessageBox.No, _GUI.QMessageBox.No) \
                != _GUI.QMessageBox.Yes:
            return
        self._store.clear()
        self.reload()


_EXPORT_NAMES = (
    "ExternalPagesPromptDialog",
    "ExternalPrintBridge",
    "ExternalPrintDialog",
)
