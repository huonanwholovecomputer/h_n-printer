# -*- coding: utf-8 -*-
"""攒批队列弹窗：StackQueueDialog + 纸叠张数/页序文本辅助函数。

2026-12-22 单文件巨石拆分：自 gui.py 纯搬运。对外类名 / 行为不变。
依赖解析：gui.py 自定义的模块级名字 / 本地模块导入 / 测试会 monkeypatch 的名字通过 ``_GUI.<name>``
在调用时动态读取，保证测试 monkeypatch 与运行时重赋值语义等价；标准库与 PySide6 常规控件按需直接 import。
"""
from __future__ import annotations

import os
from PySide6.QtCore import Signal, Qt
from PySide6.QtGui import QColor
from PySide6.QtWidgets import QVBoxLayout, QHBoxLayout, QSplitter, QTreeWidget, QTreeWidgetItem, QHeaderView, QGroupBox, QLabel, QPushButton, QDialog, QAbstractItemView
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

def _stack_present_sheet_count(stack) -> int:
    """当前在叠张数（= 第 2 趟要送的纸数）。优先用账本的 present_sheet_count。

    兜底分支只为「账本还是旧版（没有 present_sheet_count）」时别让窗口/闸门崩掉：
    按每单的 plan_sheet_count() 累加，再退回 sheet_count。
    """
    try:
        v = getattr(stack, "present_sheet_count", None)
        if isinstance(v, int) and v >= 0:
            return v
    except Exception:
        pass
    total = 0
    for e in (getattr(stack, "entries", None) or []):
        fn = getattr(e, "plan_sheet_count", None)
        if callable(fn):
            try:
                total += max(0, int(fn()))
                continue
            except Exception:
                pass
        total += max(0, int(getattr(e, "sheet_count", 0) or 0))
    return total


def _stack_original_sheet_count(stack) -> int:
    """第 1 趟实际打出的**原始**张数（含之后被取走的）—— 对账口径的 T。

    优先用账本的 `original_sheets_count`（整叠求和的唯一真相；注意**是复数**，
    单数 `original_sheet_count` 是 StackEntry 上的字段，刻意不同名）。
    """
    try:
        v = getattr(stack, "original_sheets_count", None)
        if isinstance(v, int) and v >= 0:
            return v
    except Exception:
        pass
    total = 0
    for e in (getattr(stack, "entries", None) or []):
        fn = getattr(e, "original_sheet_value", None)
        if callable(fn):
            try:
                total += max(0, int(fn()))
                continue
            except Exception:
                pass
        total += max(0, int(getattr(e, "sheet_count", 0) or 0))
    return total


def _stack_resume_hazards(st) -> list:
    """启动续打前必须让操作员看见的风险（空列表 = 没有额外风险）。

    `DuplexStack.pass2_inflight` 是"这一叠开打过第 2 趟、但没走到结束路径"的
    崩溃痕迹（L2-2）：纸叠里可能混着只打了单面/打了背面的纸，**绝不能**按
    「还没打第 2 趟」整叠重打（重复出纸），必须先让人核对。
    """
    risks: list = []
    try:
        active = bool(st.pass2_inflight_active())
    except Exception:
        active = False
    if active:
        try:
            at = str((st.pass2_inflight or {}).get("at") or "")
        except Exception:
            at = ""
        risks.append(
            "上次第 2 趟可能只打了一半"
            + (f"（{at} 开打）" if at else "")
            + " —— 这一叠是在打第 2 趟的过程中被强杀/断电的，出纸槽里可能混着"
              "只打了单面或打了背面的纸。不能直接整叠重打（会重复出纸），"
              "请先人工核对出纸槽；确认纸叠作废就选「否」放弃后整单重打。")
    return risks


def _stack_entry_sheet_count(entry) -> int:
    """单**当前在叠**张数（撤走项不计）。"""
    fn = getattr(entry, "plan_sheet_count", None)
    if callable(fn):
        try:
            return max(0, int(fn()))
        except Exception:
            pass
    return max(0, int(getattr(entry, "sheet_count", 0) or 0))


def _stack_entry_ui_lines(entry) -> list:
    """一单的文件计划行（优先用账本的 entry.ui_lines()；旧账本时给一份只读兜底）。"""
    fn = getattr(entry, "ui_lines", None)
    if callable(fn):
        try:
            lines = fn()
            if isinstance(lines, list):
                return [dict(x) for x in lines if isinstance(x, dict)]
        except Exception as e:
            _GUI.logger.debug(f"攒批队列：ui_lines 读取失败（第 {getattr(entry, 'seq', '?')} 单）: {e}")
    out = []
    for i, fp in enumerate(getattr(entry, "file_plans", None) or []):
        if not isinstance(fp, dict):
            continue
        pages = list(fp.get("pages") or [])
        dup = bool(fp.get("duplex", True))
        out.append({
            "index": i,
            "label": str(fp.get("label", "") or f"第 {i + 1} 个文件"),
            "pages": pages,
            # 显示用：这份文件自己的页号（旧账本没有 file_pages ⇒ 回落合并页码）
            "file_pages": _GUI.duplex_stack.plan_own_pages(fp),
            "sheets": _GUI.duplex_stack.sheets_for(len(pages), dup),
            "second": "第 2 趟内容未知（账本版本较旧）",
            # 旧账本算不出"第 2 趟是否全空白" ⇒ 一律不许撤走（fail-closed：宁可不让点，
            # 也不能让人撤走一张第 2 趟还要内容的纸，那必然整叠错页）。
            "blank_second": False,
            "taken": False,
        })
    return out


class StackQueueDialog(QDialog):
    """🖐 攒批列表：攒批模式开启后**常驻**的左右两栏清单（2026-10-20 用户要求）。

    左栏「已攒」：已经打过第 1 趟、正等第 2 趟的文件 —— 每个文件一行，给出**具体页号**：
        第 1 趟打哪些页、第 2 趟打哪些页；该面没有内容就写 `[空]`（空白占位页）。
        ⚠ 页号是**这份文件自己**的页码（`file_pages`），不是它在整单合并 PDF 里的页码：
        账本里的 `pages` 是合并任务内的位置，显示出来会变成「三页文档测试.pdf：4 6 / [空] 5」，
        让人以为这个文件有 6 页（2026-10-25 用户反馈）。张数列仍是纸张数。
    右栏「等待打印」：因容量/装订方向/纸叠还没打完而**尚未入叠**的文件 —— 同样给页号，
        并写明排队原因。

    账（哪些纸已被取走）仍由 `duplex_stack` 裁决：本窗只是显示 + 「我已取走/放回」入口。
    **第 2 趟也从这里发起**（2026-10-20 用户要求）：点「▶ 开始打印第 2 趟」→ 主窗口弹数纸
    对话框（「进纸盒里应有 M 张，点是继续/点否取消」）→ 打整叠；「⏭ 放弃整叠」同样在这里。
    攒批不再复用「手动双面」那个窗（它只管单任务）。
    """

    toggle_requested = Signal(int, int, bool)    # (seq, plan_index, taken)
    # 同上，但一次一批：[(seq, plan_index, taken), ...]（2026-11-12 用户要求「允许拖动多选」）。
    # 为什么单开一条信号而不是连发 N 次 toggle_requested：主窗口那次处理里既有
    # 「打印机正忙」的告警弹窗、也有「账本拒绝」的告警弹窗 —— 连发 N 次就会把 N 个模态框
    # 叠在操作员脸上，而且每发一次都会重建一遍列表（选区当场丢掉）。批量版把「一次判定、
    # 一次落盘、一条日志、最多一个告警框、一次重绘」收在一起。
    toggle_many_requested = Signal(object)       # [(seq, plan_index, taken), ...]
    start_second_requested = Signal()            # ▶ 开始打印第 2 趟（主窗口先弹数纸确认）
    abandon_requested = Signal()                 # ⏭ 放弃整叠（半成品按失败收尾）
    refresh_requested = Signal()                 # 重新读一遍纸叠/排队（主窗口回填）
    # 关闭（「关闭」按钮 / 窗口 ×）：本窗**不自己隐藏**，交给主窗口决定 ——
    # 左栏还有没打第 2 趟的纸时，主窗口会先弹确认（保留 / 放弃整叠 / 取消）。
    close_requested = Signal()
    # 打印列表的行级操作（2026-11-23 用户需求）：(action, queue_id)
    #   "up"   / "top"   —— 排队中的本机批次前移一位 / 置顶
    #   "del"            —— 从队列里移出（不删文件）
    #   "resume_all"     —— 「▶ 继续队列」：把上次退出遗留的批次放行（queue_id 恒为 0）
    # 正在打印的那一行**没有 queue_id**，所以天然不可删/不可移（用户 2026-11-23 选定）。
    queue_action_requested = Signal(str, int)

    LEFT_COLS = ["文件", "第 1 趟", "第 2 趟", "张数", "状态"]
    RIGHT_COLS = ["文件", "第 1 趟", "第 2 趟", "张数 · 页数"]
    # 列宽只给「非文件」列：文件列一律 Stretch（文件名长短差别大，固定宽会把名字挤成省略号）
    LEFT_WIDTHS = [0, 108, 108, 52, 126]
    RIGHT_WIDTHS = [0, 92, 92, 124]
    # 「打印列表」= 打印机当前在处理 + 本机已经受理还没开打的任务（含非攒批的单子，旧名"本机队列"）。
    # 列宽只给「非内容」列：内容列一律 Stretch（文件名长短差别大）。
    LOCAL_COLS = ["状态", "来源", "内容", "张数", "预计完成"]
    # 状态列：最长那句是「第 1 趟进行中（攒批）」= 144 px，加缩进与内边距要给到 200 才不截断
    # （136px 会被截成「第 2 趟进行...」，把"哪一趟"这个最关键的信息吃掉）。
    LOCAL_WIDTHS = [200, 84, 0, 52, 92]

    # 完整口径说明（永远进 tooltip）；标题下那行只放**当前场景用得着**的一句。
    # 2026-11-01 之前这里是 4 行长文常驻，占了窗口最宝贵的高度，而且三种机型/模式下
    # 一字不差 —— 自动双面机的用户被迫读一整段"怎么攒批"。
    HINT_FULL = (
        "左栏＝已经攒进出纸槽的文件（第 1 趟已打，等第 2 趟）；右栏＝本机已经受理、"
        "但还没能开打的文件（出纸槽被当前纸叠独占 / 容量不允许）——"
        "不是云端排队列表，云端还没下发给本机的订单不会出现在这里；纸叠打完第 2 趟后"
        "它们会自动放行。页号按「第 1 趟 / 第 2 趟」分列，每个文件的页号按它自己算"
        "（不是整叠合并后的页码），[空] = 那一面没有内容，"
        "程序会送一张空白纸（不能跳过：漏一张，后面整叠错位）。\n"
        "下方「🖨 打印列表」＝打印机当前正在处理 + 本机已受理但还在排队的"
        "全部任务（不止攒批单：普通/云端自动/预约都算），空闲时自动隐藏。")
    # 「打印列表」在竖向分割里的**初始**占比（2026-11-01 用户要求 ≈40%：攒批两栏各三五行就够看，
    # 队列常常同时挂着"第 2 趟进行中 + 排队 N 个"，1/4 高度会挤成一堆）。
    # 只在操作员还没自己拖过竖分隔条时生效，拖过就一直沿用他的比例。
    QUEUE_RATIO = 0.40

    HINT_SHORT = {
        "both": "左栏＝已打出第 1 趟、等第 2 趟的纸；右栏＝本机已受理、还没能开打的文件。"
                "页号按每个文件自己算，[空]＝那一面没内容，会送一张空白纸。",
        "left": "左栏＝已打出第 1 趟、等第 2 趟的纸。"
                "页号按每个文件自己算，[空]＝那一面没内容，会送一张空白纸。",
        "right": "右栏＝本机已受理、还没能开打的文件（出纸槽被前一个任务独占，打完就放行）。",
        "local": "打印机正在处理 + 本机已受理、还在排队的所有任务"
                 "（不止攒批单：普通/云端自动/预约都算）。",
    }

    def __init__(self, parent=None):
        # 2026-11-17：parent 一律丢弃（见 _make_resident_tool_window）。
        super().__init__(None)
        self.setWindowTitle("🖐 攒批列表")
        _GUI._make_resident_tool_window(self)
        self.setMinimumSize(1180, 520)
        allow_maximize(self)
        self._stack = None
        self._busy = False
        self._sel = None
        # 左栏整片选区（2026-11-12）：每项都是 `_add_plan_row` 放进 UserRole 的那个 dict。
        # `_sel` 保留「选区里的第一项」，所有老调用方/验收脚本照旧读它。
        self._sel_multi: list = []
        # 「此刻这块东西有没有内容」的四个输入：render()/set_local_queue() 各自回填，
        # 再由 `_update_frame()` 统一决定标题/区块/按钮/提示/尺寸（同一个窗当两种东西用）。
        self._entries: list = []
        self._n_req = 0
        self._stack_mode = False
        self._stack_applicable = False
        self._printing_text = ""
        self._present = 0
        self._original = 0
        self._shape_sig = None
        self._hn_auto_size = None   # 上一次由「形状自适应」设定的尺寸；操作员拖过后不再自动缩
        # 左右两栏「内容指纹」（2026-11-12）：2 秒心跳会反复调 render()，内容没变时
        # 必须**不重建**树 —— 重建会清掉操作员的拖框/多选与滚动位置（用户反馈「选中
        # 的项 3-5 秒就被刷掉」）。见 `_fill_sig_for()`。
        self._fill_sig = None
        self._vsplit_user_moved = False   # 操作员自己拖过竖分隔条 ⇒ 之后不再自动改比例

        lay = QVBoxLayout(self)
        lay.setSpacing(6)

        self._summary = QLabel("")
        _sf = self._summary.font()
        _sf.setBold(True)
        _sf.setPointSize(_sf.pointSize() + 1)
        self._summary.setFont(_sf)
        self._summary.setWordWrap(True)
        lay.addWidget(self._summary)

        self._hint = QLabel("")
        self._hint.setWordWrap(True)
        self._hint.setStyleSheet("font-size: 11px; color: #5d6d7e;")
        self._hint.setToolTip(self.HINT_FULL)
        lay.addWidget(self._hint)

        self._note = QLabel("")
        self._note.setWordWrap(True)
        self._note.setStyleSheet("color: #e67e22;")
        lay.addWidget(self._note)

        # 两块攒批栏都空、但"攒批"此刻仍然有意义时，用**一行灰字**交代，不再摆两个空表格
        # （空表格既占高度又让人以为程序坏了）。
        self._empty_line = QLabel("")
        self._empty_line.setWordWrap(True)
        self._empty_line.setStyleSheet("color: #7f8c8d; font-size: 12px;")
        self._empty_line.setVisible(False)
        lay.addWidget(self._empty_line)

        split = QSplitter(Qt.Horizontal)
        self._split = split
        self._left_group = QGroupBox("🖐 已攒（第 1 趟已打，等第 2 趟）")
        _lg = QVBoxLayout(self._left_group)
        self._tree_left = self._make_tree(self.LEFT_COLS, self.LEFT_WIDTHS)
        _lg.addWidget(self._tree_left)
        self._right_group = QGroupBox("⏳ 等待打印（还没入叠）")
        _rg = QVBoxLayout(self._right_group)
        self._tree_right = self._make_tree(self.RIGHT_COLS, self.RIGHT_WIDTHS)
        _rg.addWidget(self._tree_right)
        split.addWidget(self._left_group)
        split.addWidget(self._right_group)
        split.setStretchFactor(0, 3)
        split.setStretchFactor(1, 2)
        split.setSizes([660, 500])

        # ── 第三块：打印列表（打印机忙时第二、第三个任务也要有总体队列视图）──
        # 数据全部由主窗口组装成纯结构后经 `set_local_queue()` 喂进来（对话框不摸 MainWindow）。
        # 空闲时整块 `setVisible(False)`（不占位置、不闪），有内容才显示。
        self._local_group = QGroupBox("🖨 打印列表")
        _lq = QVBoxLayout(self._local_group)
        self._tree_local = self._make_tree(self.LOCAL_COLS, self.LOCAL_WIDTHS, stretch_col=2)
        _lq.addWidget(self._tree_local)
        # ── 行级操作（2026-11-23 用户需求）──
        # 只有「排队中」的本机批次带 queue_id；正在打印 / 预约 / 补打那几行没有 id
        # ⇒ 这三个按钮自动变灰（用户定：正在打印的那一条不能删、不能移）。
        self._btn_q_resume = QPushButton("▶ 继续队列")
        self._btn_q_resume.setToolTip(
            "上次退出时还没开打的批次排在队列里等着 —— 点这里按顺序开始打")
        self._btn_q_resume.clicked.connect(
            lambda *_: self.queue_action_requested.emit("resume_all", 0))
        self._btn_q_up = QPushButton("⬆ 上移")
        self._btn_q_up.setToolTip("把选中的排队批次往前挪一位（越靠前越先打）")
        self._btn_q_up.clicked.connect(lambda *_: self._request_queue_action("up"))
        self._btn_q_top = QPushButton("⇧ 置顶")
        self._btn_q_top.setToolTip("把选中的排队批次排到下一个打")
        self._btn_q_top.clicked.connect(lambda *_: self._request_queue_action("top"))
        self._btn_q_del = QPushButton("🗑 移出队列")
        self._btn_q_del.setToolTip(
            "把选中的排队批次移出队列（文件仍留在原标签页里，不会删除）")
        self._btn_q_del.clicked.connect(lambda *_: self._request_queue_action("del"))
        _lqa = QHBoxLayout()
        _lqa.setContentsMargins(0, 0, 0, 0)
        for _b in (self._btn_q_resume, self._btn_q_up, self._btn_q_top, self._btn_q_del):
            # 改顺序 / 移出队列都是「替操作员做决定」的动作：一律不是默认按钮（回车不算数）
            _b.setAutoDefault(False)
            _b.setDefault(False)
            _lqa.addWidget(_b)
        _lqa.addStretch(1)
        _lq.addLayout(_lqa)
        self._tree_local.itemSelectionChanged.connect(
            lambda *_: self._update_queue_buttons())
        self._update_queue_buttons()
        self._local_group.setVisible(False)

        # 攒批两块与「打印列表」之间**用鼠标拖动分配高度**（2026-11-01 用户要求：队列有时很短、
        # 有时一长串，固定分割比永远不对）。两者一起塞进一个竖向 QSplitter。
        self._vsplit = QSplitter(Qt.Vertical)
        self._vsplit.setChildrenCollapsible(False)   # 拖到底也留一丝，不会再也抓不回来
        self._vsplit.setHandleWidth(7)               # 抓手够宽，窄窗口下也点得中
        self._vsplit.addWidget(split)
        self._vsplit.addWidget(self._local_group)
        self._vsplit.setStretchFactor(0, 3)
        self._vsplit.setStretchFactor(1, 2)
        # 拖过就记一笔：之后 `_reset_queue_ratio()` 一律让路，别把人家拖出来的高度抢回去。
        self._vsplit.splitterMoved.connect(lambda *_: setattr(self, "_vsplit_user_moved", True))
        self._vsplit.setSizes([330, 240])
        lay.addWidget(self._vsplit, 1)
        self._local_rows: list = []
        self._local_sig = None

        row = QHBoxLayout()
        self._btn_take = QPushButton("✓ 我已取走")
        self._btn_take.setEnabled(False)
        self._btn_take.clicked.connect(lambda *_: self._on_take_clicked())
        row.addWidget(self._btn_take)
        row.addStretch(1)
        self._btn_start = QPushButton("▶ 开始打印第 2 趟")
        self._btn_start.clicked.connect(lambda *_: self.start_second_requested.emit())
        self._btn_abandon = QPushButton("⏭ 放弃整叠")
        self._btn_abandon.setEnabled(False)
        self._btn_abandon.clicked.connect(lambda *_: self.abandon_requested.emit())
        self._btn_refresh = QPushButton("🔄 刷新")
        self._btn_refresh.clicked.connect(lambda *_: self.refresh_requested.emit())
        self._btn_close = QPushButton("关闭")
        self._btn_close.clicked.connect(lambda *_: self.close_requested.emit())
        row.addWidget(self._btn_start)
        row.addWidget(self._btn_abandon)
        row.addWidget(self._btn_refresh)
        row.addWidget(self._btn_close)
        lay.addLayout(row)
        # ★ 2026-11-16：不可逆动作按钮一律不是默认按钮（回车不替操作员做决定）。
        #   「✓ 我已取走」一按就把这几单按成品收尾（清单删除、不再打第 2 趟），
        #   「⏭ 放弃整叠」直接按失败收尾，「▶ 开始打印第 2 趟」会真的出纸 ——
        #   旧写法把默认按钮交给 Qt 的「显示那一刻第一个可用的 autoDefault」规则，
        #   窗口一冒出来回车就可能连点两次。口径见 safe_confirm.py。
        _GUI.safe_confirm.defuse_dialog_buttons(
            self._btn_take, self._btn_start, self._btn_abandon, self._btn_close)

        self._tree_left.itemSelectionChanged.connect(self._on_left_selection)

    def _make_tree(self, cols, widths, stretch_col: int = 0) -> "QTreeWidget":
        t = QTreeWidget()
        _GUI._enable_smooth_scroll(t)
        t.setHeaderLabels(cols)
        t.setRootIsDecorated(True)
        t.setAlternatingRowColors(True)
        t.setUniformRowHeights(False)
        t.setSelectionBehavior(QAbstractItemView.SelectRows)
        t.setEditTriggers(QAbstractItemView.NoEditTriggers)
        t.setWordWrap(False)                 # 页号一行放得下；太长靠 tooltip + 横向滚动
        # 多选（2026-11-12 用户要求「这里需要允许拖动多选」）：ExtendedSelection 才支持
        # 鼠标拖框（rubber band）/ Ctrl 点选 / Shift 连选；SelectRows 让整行都算命中区。
        # ⚠ `setDragEnabled(False)` 不是可选项：dragEnabled=True 时从左栏行内按住拖动会被
        # Qt 判成「内部拖动」（想拖走这一行），拖框手势根本起不来 —— 主文件表格 2026-10
        # 也是栽在这一点上（见 verify_multi_select_gui.py 的静态断言）。
        t.setSelectionMode(QAbstractItemView.ExtendedSelection)
        t.setDragEnabled(False)
        hdr = t.header()
        hdr.setStretchLastSection(False)
        hdr.setSectionResizeMode(stretch_col, QHeaderView.Stretch)
        # ⚠ 必须从 0 开始：只从 1 开始会让 `widths[0]` 永远不生效（第三块的「状态」列就是这么
        # 被默认 100px 截成「第 1 趟进行...」的）。stretch_col 由上面那行接管，这里跳过即可。
        for i in range(len(widths)):
            if i == stretch_col:
                continue
            hdr.setSectionResizeMode(i, QHeaderView.Interactive)
            t.setColumnWidth(i, widths[i])
        return t

    # ── 本机队列（第三块；主窗口组装好纯数据再喂进来）──

    def set_local_queue(self, rows=None):
        """刷新「🖨 打印列表」区（用户口径叫"打印列表"，旧名"本机队列"）。

        `rows` = list[dict]，每项 `{"state","source","content","sheets","eta","active"}`，
        `active=True` 表示"进行中"（含手动双面的「等待翻纸」，那一态算进行中而不是等待中）。
        空列表 ⇒ 整块隐藏（空闲不占地方）。内容没变就直接 return —— 这个 setter 由主窗口
        2 秒心跳调用，每 2 秒重建表格会闪，所以用签名比对（比对的是**渲染出来的文本**，
        不是对象 id，队列里换了个 job 对象但显示一样时同样不重建）。
        """
        rows = list(rows or [])
        sig = tuple(
            (str(r.get("state", "")), str(r.get("source", "")), str(r.get("content", "")),
             str(r.get("sheets", "")), str(r.get("eta", "")), bool(r.get("active")),
             int(r.get("queue_id") or 0), bool(r.get("resume")))
            for r in rows
        )
        if sig == self._local_sig:
            return
        self._local_sig = sig
        self._local_rows = rows
        self._tree_local.clear()
        if not rows:
            # 显隐交给 `_update_frame()` 统一裁决（它同时要看攒批两栏有没有内容）
            self._update_queue_buttons()
            self._update_frame()
            return
        n_active = sum(1 for r in rows if r.get("active"))
        n_wait = len(rows) - n_active
        self._local_group.setTitle(f"🖨 打印列表 —— 进行中 {n_active} / 等待中 {n_wait}")
        for r in rows:
            it = QTreeWidgetItem([
                str(r.get("state", "")), str(r.get("source", "")),
                str(r.get("content", "")), str(r.get("sheets", "")),
                str(r.get("eta", "")),
            ])
            it.setForeground(0, QColor("#c0392b" if r.get("active") else "#7f8c8d"))
            it.setToolTip(0, str(r.get("state", "")))
            it.setToolTip(1, str(r.get("source", "")))
            it.setToolTip(2, str(r.get("content", "")))
            if int(r.get("queue_id") or 0):
                # 可管理的排队批次：记住 id，供上移/置顶/移出队列
                it.setData(0, Qt.UserRole, int(r.get("queue_id") or 0))
                it.setToolTip(0, "排队中的本机批次：选中后可上移 / 置顶 / 移出队列")
            self._tree_local.addTopLevelItem(it)
        self._update_queue_buttons()
        self._update_frame()

    def local_queue_visible(self) -> bool:
        """本机队列区当前是否显示（测试与主窗口底栏读数共用；不用 isVisible，父窗没 show 时它恒为 False）。"""
        return not self._local_group.isHidden()

    # ── 打印列表的行级操作（2026-11-23）──

    def _selected_queue_id(self) -> int:
        """选中行对应的队列项 id（0 = 这一行不是可管理的排队批次）。"""
        try:
            it = self._tree_local.currentItem()
        except (AttributeError, RuntimeError):
            return 0
        if it is None:
            return 0
        try:
            return int(it.data(0, Qt.UserRole) or 0)
        except (TypeError, ValueError):
            return 0

    def _request_queue_action(self, action: str):
        qid = self._selected_queue_id()
        if qid <= 0:
            return
        self.queue_action_requested.emit(str(action), int(qid))

    def _update_queue_buttons(self):
        """按「当前选中行 + 是否有待确认批次」决定四个队列按钮的可用性。"""
        qid = self._selected_queue_id()
        for b in (getattr(self, "_btn_q_up", None), getattr(self, "_btn_q_top", None),
                  getattr(self, "_btn_q_del", None)):
            if b is not None:
                b.setEnabled(qid > 0)
        resume = getattr(self, "_btn_q_resume", None)
        if resume is not None:
            # `_local_rows` 只在第一次 `set_local_queue` 之后才存在 —— 构造时调到这里
            # 必须能容忍（否则建窗就 AttributeError，攒批列表整个打不开）。
            resume.setEnabled(any(bool(r.get("resume"))
                                  for r in (getattr(self, "_local_rows", None) or [])))

    # ── 渲染（可反复调用：常驻窗随纸叠/排队实时刷新）──

    def render(self, stack, busy: bool = False, note: str = "",
               wait_requests=None, printing_text: str = "",
               stack_mode: bool = False, stack_applicable: bool = False):
        """刷新攒批两块（纸叠 / 排队）。

        `stack_mode` / `stack_applicable` 只是**展示口径**：攒批此刻有没有意义，用来决定
        这个窗要不要自称「攒批列表」（2026-11-01）。两者默认 False ⇒ 老调用方（验收脚本 /
        预览脚本）行为不变：有纸叠就照常显示左右两栏。
        """
        self._stack = stack
        self._busy = bool(busy)
        self._stack_mode = bool(stack_mode)
        self._stack_applicable = bool(stack_applicable)
        self._printing_text = str(printing_text or "")
        entries = list(getattr(stack, "entries", None) or []) if stack is not None else []
        requests = list(wait_requests or [])
        self._entries = entries
        self._n_req = len(requests)
        present = _GUI._stack_present_sheet_count(stack) if entries else 0
        original = _GUI._stack_original_sheet_count(stack) if entries else 0
        self._present = present
        self._original = original

        hints = []
        if busy:
            hints.append("⏳ 打印机正在打（第 1 趟 / 整叠第 2 趟）—— 打完再改计划，现在先别动纸。")
        if getattr(stack, "tainted", False):
            hints.append(f"⚠ 本叠存疑：{getattr(stack, 'taint_reason', '') or '页序未经核对'}")
        if entries and present <= 0:
            hints.append("✅ 第 2 趟无内容：这一叠全是单面成品；点「开始第 2 趟」不出纸，按成品收尾。")
        if note:
            hints.append(note)
        self._note.setText("\n".join(hints))

        self._render_lists(entries, requests)
        n_files = sum(len(r.get("jobs") or []) for r in requests)
        self._left_group.setTitle(
            f"🖐 已攒（第 1 趟已打，等第 2 趟）—— {len(entries)} 单 / {present} 张")
        self._right_group.setTitle(
            f"⏳ 等待打印（还没入叠）—— {len(requests)} 个请求 / {n_files} 个文件")
        if entries and present <= 0:
            self._btn_start.setText("✅ 按成品收尾（第 2 趟无内容，不出纸）")
        else:
            self._btn_start.setText(
                f"▶ 开始打印第 2 趟（{len(entries)} 单 / {present} 张）"
                if entries else "▶ 开始打印第 2 趟")
        self._btn_start.setEnabled(not busy and bool(entries))
        self._btn_abandon.setEnabled(not busy and bool(entries))
        self._update_take_button()
        self._update_frame()

    # ── 形状 / 身份自适应：同一个窗既能当「攒批列表」当「打印列表」──

    def _has_local(self) -> bool:
        return bool(self._local_rows)

    def _update_frame(self):
        """按"此刻哪些东西真的有内容"决定标题 / 区块 / 按钮 / 提示 / 尺寸。

        2026-11-01 用户要求「三种机型/模式 × 单任务/多任务逐个模拟」后的定案：
        以前三种场景长得一模一样 —— 自动双面的机器上永远是两块空表格 + 4 行「已攒/等待」
        长文 + 三个灰死按钮，真正在打的那个任务挤在最下面一行，窗口还叫「攒批列表」。
        现在：
          · 攒批两块只在真有纸 / 真有排队时出现；攒批不适用（自动双面机）时整块收起；
          · 攒批开着但还没攒到东西 ⇒ 一行灰字交代，不摆空表格；
          · 打印列表有内容才出现，空则整块隐藏（原逻辑）；
          · 标题随内容拼：「🖐 攒批列表 · 🖨 打印列表」/ 只剩一个时只写一个；
          · 取走 / 开始第 2 趟 / 放弃整叠三个按钮只在真有纸叠时出现。
        """
        entries = list(self._entries)
        has_local = self._has_local()
        n_active = sum(1 for r in self._local_rows if r.get("active"))
        n_wait = len(self._local_rows) - n_active
        printing = self._printing_text
        present, original = self._present, self._original
        taken = max(0, original - present)

        stack_part = bool(entries) or self._n_req > 0        # 攒批两块真的有人用
        stack_relevant = stack_part or (self._stack_applicable and self._stack_mode)
        show_left = bool(entries)
        show_right = self._n_req > 0

        # 攒批两块都空时的一句话（空表格换成一句话）。
        # ⚠ 只在"攒批已经开着"或"整窗只剩这句话"时才说 —— 否则这个窗就是**打印列表**，
        # 别在队列视图里塞攒批宣传（2026-11-01：off_single/off_multi 就是这么被塞脏的）。
        empty_text = ""
        if not show_left and not show_right:
            if stack_relevant:
                empty_text = ("攒批模式已开启，但还没有攒进文件 —— 打第 1 趟时只打奇数面，"
                              "打完把整叠搬回进纸盒，再来这里点「开始打印第 2 趟」。")
            elif not has_local:
                if self._stack_applicable:
                    empty_text = ("攒批模式没开。打开后第 1 趟只打奇数面，"
                                  "人工把整叠搬回进纸盒，再点「开始打印第 2 趟」打偶数面。")
                else:
                    empty_text = ("这台打印机已确认支持自动双面，攒批不适用 —— "
                                  "双面由打印机自己翻面，这里只显示排队中的任务。")
        self._empty_line.setText(empty_text)
        self._empty_line.setVisible(bool(empty_text))

        self._left_group.setVisible(show_left)
        self._right_group.setVisible(show_right)
        self._split.setVisible(show_left or show_right)
        if show_left and show_right:
            self._split.setStretchFactor(0, 3)
            self._split.setStretchFactor(1, 2)
        elif show_left:
            self._split.setStretchFactor(0, 1)
            self._split.setStretchFactor(1, 0)
        elif show_right:
            self._split.setStretchFactor(0, 0)
            self._split.setStretchFactor(1, 1)
        self._local_group.setVisible(has_local)
        self._vsplit.setVisible(show_left or show_right or has_local)

        # 标题：有谁写谁
        words = []
        if stack_relevant:
            words.append("🖐 攒批列表")
        if has_local:
            words.append("🖨 打印列表")
        self.setWindowTitle(" · ".join(words) or "🖐 攒批列表")

        # 汇总句：有纸叠讲纸叠，只有队列就讲队列，都没有说一句老话
        if entries:
            self._summary.setText(
                f"🖐 攒批列表：本叠 {len(entries)} 单 / 已攒 {present} 张纸"
                f"（第 1 趟共 {original} 张 − 已取走 {taken} 张）"
                + (f" · {printing}" if printing else ""))
        elif stack_relevant:
            self._summary.setText("🖐 攒批列表：还没有攒进文件"
                                  + (f" · {printing}" if printing else ""))
        elif has_local:
            self._summary.setText(
                f"🖨 打印列表：进行中 {n_active} 个 / 等待中 {n_wait} 个"
                + (f" · {printing}" if printing else ""))
        else:
            self._summary.setText("🖐 攒批列表：还没有已攒的纸叠"
                                  + (f" · {printing}" if printing else ""))

        # 提示句：只讲当前看得见的那些（完整口径在 tooltip 里）
        if show_left and show_right:
            key = "both"
        elif show_left:
            key = "left"
        elif show_right:
            key = "right"
        elif has_local:
            key = "local"
        else:
            key = ""
        self._hint.setText(self.HINT_SHORT.get(key, ""))
        self._hint.setVisible(bool(key))

        # 三个"动纸"的按钮只在真有纸叠时出现（空纸叠时它们全是灰的死按钮，纯噪音）
        for btn in (self._btn_take, self._btn_start, self._btn_abandon):
            btn.setVisible(bool(entries))

        self._apply_shape()

    def _reset_queue_ratio(self):
        """把竖向分割重置成上方 ≈60% / 「打印列表」≈40%（2026-11-01 用户要求）。

        只在「打印列表」真有内容、且操作员还没自己拖过竖分隔条时动手 ——
        2 秒心跳会反复走 `_update_frame()`，抢比例的话操作员拖一下就弹回去。
        """
        if self._vsplit_user_moved or not self._has_local():
            return
        total = self._vsplit.height()
        if total <= 0:                       # 还没显示过（height=0），先按名义总高垫一份
            total = 560
        free = max(0, total - self._vsplit.handleWidth())
        low = int(round(free * self.QUEUE_RATIO))
        low = max(90, min(low, max(90, free - 90)))
        self._vsplit.setSizes([free - low, low])

    def _screen_cap_height(self) -> int:
        """窗口最小高度不许超过屏幕可用高度（1366×768 的小本子上别把按钮顶到屏幕外）。"""
        try:
            scr = _GUI.QApplication.primaryScreen()
            avail = scr.availableGeometry().height() if scr is not None else 0
        except Exception:
            avail = 0
        return max(360, avail - 120) if avail else 0

    def _apply_shape(self):
        """按在场区块数给窗口一个合适的**最小**尺寸（不再硬撑 1180×520 留一片空白）。

        只在形状真的变了时动手，且只在"明显比目标大"时才缩 —— 否则会抢操作员手动拉过的尺寸。
        """
        n_panes = sum(1 for g in (self._left_group, self._right_group)
                      if not g.isHidden())
        has_local = self._has_local()
        has_empty = bool(self._empty_line.text()) and not self._empty_line.isHidden()
        sig = (n_panes, int(has_local), int(has_empty))
        prev = self._shape_sig
        if sig == prev:
            return
        self._shape_sig = sig
        # 形状变了 ⇒ 重新按 6:4 分一次上下高度（操作员拖过的比例不碰）。
        # 延迟一拍再分：setMinimumSize 把窗口撑高之后分割条才有新高度，当场分还是按旧高度算。
        if has_local and not self._vsplit_user_moved:
            self._reset_queue_ratio()
            _GUI.QTimer.singleShot(0, self._reset_queue_ratio)
        # 两块攒批栏 + 打印列表同时在场是最挤的组合：520 高根本不够（上两栏各三五单、下队列
        # 还挂着"第 2 趟进行中 + 排队 N 个"），2026-11-01 用户要求加高到 700，并把队列
        # 初始占比提到 40%（见 QUEUE_RATIO）。
        if n_panes >= 2:
            w, h = (1180, 700) if has_local else (1180, 430)
        elif n_panes == 1:
            w, h = (980, 580) if has_local else (980, 340)
        else:
            w, h = (860, 320) if has_local else (760, 250)
        if has_empty:
            h += 30
        cap = self._screen_cap_height()
        if cap:
            h = min(h, cap)
        cur_before = (self.width(), self.height())
        self.setMinimumSize(w, h)
        # 已最大化的窗口只更新最小尺寸，绝不 resize 收回。非最大化时也只缩「上次由本函数
        # 自动摆出来的尺寸」：操作员手动拖大过的窗口不再被内容形状变化拽回名义尺寸。
        if self.isVisible() and not self.isMaximized():
            last = self._hn_auto_size
            auto_owned = (last is None
                          or (abs(cur_before[0] - last[0]) <= 8
                              and abs(cur_before[1] - last[1]) <= 8))
            if auto_owned:
                cur = (self.width(), self.height())
                if cur[0] > w + 40 or cur[1] > h + 40:
                    self._hn_auto_size = (w, h)
                    self.resize(w, h)
                else:
                    self._hn_auto_size = cur

    # ── 两栏重建闸门：内容没变就不重建（2 秒心跳会反复调 render）──

    @staticmethod
    def _entry_fill_sig(entry) -> tuple:
        """单条纸叠记录里**会改变左栏显示**的字段（其余属性变了不必重建）。"""
        try:
            lines = _GUI._stack_entry_ui_lines(entry)
        except Exception:
            lines = []
        sig_lines = []
        for ln in lines:
            sig_lines.append((
                int(ln.get("index", 0) or 0), str(ln.get("label", "") or ""),
                int(ln.get("sheets", 0) or 0), bool(ln.get("taken")),
                bool(ln.get("blank_second")), bool(ln.get("duplex", True)),
                tuple(int(x) for x in (ln.get("file_pages") or [])),
                tuple(int(x) for x in (ln.get("pages") or [])),
            ))
        return (int(getattr(entry, "seq", 0) or 0), str(getattr(entry, "state", "") or ""),
                str(getattr(entry, "title", "") or ""), int(getattr(entry, "page_count", 0) or 0),
                int(_GUI._stack_entry_sheet_count(entry)), tuple(sig_lines))

    @staticmethod
    def _job_fill_sig(job) -> tuple:
        return (str(getattr(job, "display_name", "") or ""),
                str(getattr(job, "file_path", "") or ""),
                int(getattr(job, "page_count", 0) or 0),
                int(getattr(job, "copies", 1) or 1),
                str(getattr(job, "duplex", "off") or "off"))

    def _fill_sig_for(self, entries, requests) -> tuple:
        left = tuple(self._entry_fill_sig(e) for e in entries)
        right = tuple((str(r.get("reason") or ""),
                       tuple(self._job_fill_sig(j)
                             for j in (r.get("jobs") or []) if j is not None))
                      for r in requests)
        return (left, right)

    def _left_selected_keys(self) -> list:
        """左栏当前选中的文件计划行，(seq, index) 列表（顶层汇总行不算）。"""
        keys = []
        for i in range(self._tree_left.topLevelItemCount()):
            top = self._tree_left.topLevelItem(i)
            for j in range(top.childCount()):
                ch = top.child(j)
                if not ch.isSelected():
                    continue
                data = ch.data(0, Qt.UserRole)
                if isinstance(data, dict):
                    keys.append((int(data.get("seq", 0) or 0), int(data.get("index", 0) or 0)))
        return keys

    def _restore_left_selection(self, keys) -> None:
        want = set(keys or [])
        if not want:
            return
        for i in range(self._tree_left.topLevelItemCount()):
            top = self._tree_left.topLevelItem(i)
            for j in range(top.childCount()):
                ch = top.child(j)
                data = ch.data(0, Qt.UserRole)
                if not isinstance(data, dict):
                    continue
                if (int(data.get("seq", 0) or 0), int(data.get("index", 0) or 0)) in want:
                    ch.setSelected(True)
        self._on_left_selection()      # 重建后同步 _sel_multi 与「✓ 我已取走」文案

    def _render_lists(self, entries, requests) -> None:
        """重建左右两栏 —— 但**内容指纹没变就不重建**。

        2026-11-12 用户反馈：这个窗每 3~5 秒自动刷新一次，拖框选中的几行随之被清掉，
        一次「批量取走」根本点不完。窗口是被 2 秒心跳驱动的（`_refresh_stack_queue` →
        `render()`），而纸叠/排队内容大多数时候没变 ⇒ 这里先比指纹：一样就原样保留整棵
        树（选区、拖框、滚动位置都不动）；真的变了才重建，并在重建后把选中的
        (seq, index)、滚动位置与折叠状态按位置还原。
        """
        sig = self._fill_sig_for(entries, requests)
        if sig == self._fill_sig and self._tree_left.topLevelItemCount() > 0:
            return
        self._sel = None
        self._sel_multi = []
        keep_sel = self._left_selected_keys()
        keep_scroll = self._tree_left.verticalScrollBar().value()
        keep_expanded = [self._tree_left.topLevelItem(i).isExpanded()
                         for i in range(self._tree_left.topLevelItemCount())]
        self._fill_left(entries)
        self._fill_right(requests)
        self._fill_sig = sig
        if keep_expanded and len(keep_expanded) == self._tree_left.topLevelItemCount():
            for i, expanded in enumerate(keep_expanded):
                self._tree_left.topLevelItem(i).setExpanded(expanded)
        self._restore_left_selection(keep_sel)
        self._tree_left.verticalScrollBar().setValue(keep_scroll)

    def _fill_left(self, entries: list):
        self._tree_left.clear()
        if not entries:
            it = QTreeWidgetItem(["（还没有攒进任何文件）", "", "", "", ""])
            it.setForeground(0, QColor("#7f8c8d"))
            self._tree_left.addTopLevelItem(it)
            return
        for entry in entries:
            try:
                self._add_entry(entry)
            except Exception as e:      # 一条坏数据不该让整窗空白
                _GUI.logger.debug(f"攒批列表：第 {getattr(entry, 'seq', '?')} 单渲染失败: {e}")
                bad = QTreeWidgetItem([f"⚠ 第 {getattr(entry, 'seq', '?')} 单显示失败："
                                       f"{type(e).__name__}: {e}", "", "", "", ""])
                self._tree_left.addTopLevelItem(bad)
        self._tree_left.expandAll()

    def _add_entry(self, entry):
        seq = int(getattr(entry, "seq", 0) or 0)
        title = str(getattr(entry, "title", "") or f"第 {seq} 单")
        page_count = int(getattr(entry, "page_count", 0) or 0)
        sheets = _GUI._stack_entry_sheet_count(entry)
        lines = _GUI._stack_entry_ui_lines(entry)
        st = str(getattr(entry, "state", "") or "")
        marks = []
        if st == _GUI.duplex_stack.STATE_FAILED:
            marks.append("第 1 趟失败 → 纸数存疑")
        elif st == _GUI.duplex_stack.STATE_PRINTING:
            marks.append("正在打第 1 趟")
        if lines and all(bool(ln.get("taken")) for ln in lines):
            marks.append("已全部取走")

        top = QTreeWidgetItem([
            f"#{seq} {title} · 本单 {page_count} 页 / 在叠 {sheets} 张", "", "",
            f"{sheets} 张", "；".join(marks)])
        _f = top.font(0)
        _f.setBold(True)
        top.setFont(0, _f)
        if marks and (st == _GUI.duplex_stack.STATE_FAILED or st == _GUI.duplex_stack.STATE_PRINTING):
            top.setForeground(4, QColor("#e67e22"))
        if not lines:
            top.addChild(QTreeWidgetItem(["（本单没有可识别的文件计划）", "", "", "", ""]))
        for ln in lines:
            self._add_plan_row(top, seq, entry, ln)
        self._tree_left.addTopLevelItem(top)
        top.setFirstColumnSpanned(True)   # 必须在插入之后设，否则 Qt 不生效

    def _add_plan_row(self, top, seq: int, entry, ln: dict):
        idx = int(ln.get("index", 0) or 0)
        label = str(ln.get("label", "") or f"第 {idx + 1} 个文件")
        # 页号一律按**这份文件自己**算（`file_pages`）：账本里的 `pages` 是合并 PDF 的页码，
        # 显示成「三页文档测试.pdf：4 6 / [空] 5」会让人以为这个文件有 6 页（2026-10-25 反馈）。
        pages = list(ln.get("file_pages") or []) or list(ln.get("pages") or [])
        duplex = bool(ln.get("duplex", True))
        taken = bool(ln.get("taken"))
        blank = bool(ln.get("blank_second"))
        sheets = int(ln.get("sheets", 0) or 0)
        p1, p2 = _GUI._file_pass_text(pages, duplex, str(getattr(entry, "first", "odd") or "odd"))
        status = ("✔ 已取走" if taken
                  else ("🔓 可整份取走" if blank else "🔒 第 2 趟还要用"))
        child = QTreeWidgetItem([f"📄 {label}", p1, p2, f"{sheets} 张", status])
        child.setData(0, Qt.UserRole, {"seq": int(seq), "index": idx,
                                       "taken": taken, "blank": blank})
        child.setToolTip(0, f"页号是「这份文件自己」的页码；它在纸叠里占 {sheets} 张纸")
        child.setToolTip(4, ("这份第 2 趟没有内容，可以整份取走"
                             if blank and not taken else
                             "已登记取走（不再计入第 2 趟的送纸数）" if taken else
                             "第 2 趟还要用这张纸，不能取走"))
        if pages:
            child.setToolTip(1, f"第 1 趟：{p1}（本文件页号）")
            child.setToolTip(2, f"第 2 趟：{p2}（逆序；[空] = 这一面没有内容）")
        if taken:
            _f = child.font(0)
            _f.setStrikeOut(True)
            # 这是**左栏**的行，列数取 LEFT_COLS（旧写 `self.COLS` 根本不存在 ⇒
            # 一标记「已取走」整单就渲染失败、整行消失；见 verify_stack_list_virtual.py）
            for c in range(len(self.LEFT_COLS)):
                child.setFont(c, _f)
                child.setForeground(c, QColor("#7f8c8d"))
        elif blank:
            child.setForeground(4, QColor("#8e44ad"))
        top.addChild(child)

    def _fill_right(self, wait_requests: list):
        self._tree_right.clear()
        if not wait_requests:
            it = QTreeWidgetItem(["（没有在等的文件）", "", "", ""])
            it.setForeground(0, QColor("#7f8c8d"))
            self._tree_right.addTopLevelItem(it)
            return
        for i, req in enumerate(wait_requests, 1):
            reason = str(req.get("reason") or "等当前纸叠打完第 2 趟")
            top = QTreeWidgetItem([f"{i}. ⏳ {reason}", "", "", ""])
            _f = top.font(0)
            _f.setBold(True)
            top.setFont(0, _f)
            jobs = [j for j in (req.get("jobs") or []) if j is not None]
            if not jobs:
                top.addChild(QTreeWidgetItem(["（请求为空）", "", "", ""]))
            for job in jobs:
                self._add_job_row(top, job)
            self._tree_right.addTopLevelItem(top)
            top.setFirstColumnSpanned(True)   # 必须在插入之后设，否则 Qt 不生效
        self._tree_right.expandAll()

    def _add_job_row(self, top, job):
        name = str(getattr(job, "display_name", "") or os.path.basename(
            str(getattr(job, "file_path", "") or "")) or "（未命名文件）")
        try:
            pages_n = int(getattr(job, "page_count", 0) or 0)
        except (TypeError, ValueError):
            pages_n = 0
        try:
            copies = max(1, int(getattr(job, "copies", 1) or 1))
        except (TypeError, ValueError):
            copies = 1
        duplex = (str(getattr(job, "duplex", "off") or "off") == "on")
        if pages_n <= 0:
            p1 = p2 = "页数未知"
            info = "? 张 · 页数未知（等分析）"
        else:
            p1, p2 = _GUI._file_pass_text(list(range(1, pages_n + 1)), duplex, "odd")
            info = (f"{_GUI.duplex_stack.sheets_for(pages_n, duplex, 1) * copies} 张 · "
                    f"{pages_n} 页" + (f"×{copies} 份" if copies > 1 else "")
                    + ("" if duplex else " · 单面"))
        child = QTreeWidgetItem([f"📄 {name}", p1, p2, info])
        child.setToolTip(0, name)
        child.setToolTip(1, f"第 1 趟：{p1}")
        child.setToolTip(2, f"第 2 趟：{p2}")
        top.addChild(child)

    # ── 「我已取走 / 放回」：只对「第 2 趟无内容」的计划开放 ──

    def _on_left_selection(self):
        # 左栏每一行（文件计划行）在 UserRole 里挂着 {"seq","index","taken","blank"}；
        # 顶层的「#单号 …」汇总行不带 data，多选时直接跳过（它不是一个可动纸的单位）。
        self._sel_multi = []
        seen = set()
        for it in self._tree_left.selectedItems():
            data = it.data(0, Qt.UserRole)
            if not isinstance(data, dict):
                continue
            key = (int(data.get("seq", 0) or 0), int(data.get("index", 0) or 0))
            if key in seen:          # 同一个计划行不会被选两次，双保险
                continue
            seen.add(key)
            self._sel_multi.append(data)
        self._sel = self._sel_multi[0] if self._sel_multi else None
        self._update_take_button()

    def _take_targets(self):
        """这次点按钮要动哪些纸：[(data, taken_flag), ...]。

        规则（多选后才有意义的取舍，见 `_update_take_button` 的文案）：
        - 只认 `blank`（第 2 趟没有内容）的行 —— 撤走第 2 趟还要用的纸一定串页，账本也会拒；
        - 选区里**有未取走的** ⇒ 这次是「取走」，已取走的跳过（拖动框选常常会带上已取走的行）；
        - 全是已取走的 ⇒ 这次是「放回」。
        """
        cands = [d for d in self._sel_multi if d.get("blank")]
        untaken = [d for d in cands if not d.get("taken")]
        if untaken:
            return [(d, True) for d in untaken]
        return [(d, False) for d in cands]

    def _update_take_button(self):
        targets = self._take_targets()
        if not targets:
            any_sel = bool(self._sel_multi)
            self._btn_take.setEnabled(False)
            self._btn_take.setText("✓ 我已取走")
            if not any_sel:
                self._btn_take.setToolTip("先在左栏选中文件（可拖框多选）")
            else:
                self._btn_take.setToolTip("选中里没有「第 2 趟无内容」的文件 —— "
                                          "这些纸第 2 趟还要用，不能取走")
            return
        n = len(targets)
        taken = bool(targets[0][1])
        self._btn_take.setEnabled(not self._busy)
        verb = "取走" if taken else "放回"
        self._btn_take.setText(("↩ 放回" if not taken else "✓ 我已取走")
                               + (f"（{n} 份）" if n > 1 else ""))
        skipped = len(self._sel_multi) - len(targets)
        tip = (f"一次{verb} {n} 份：取走后这些纸不再计入第 2 趟的送纸数"
               "（清单立即落盘，可撤销）" if taken else
               f"把 {n} 份放回第 2 趟的送纸计划")
        if skipped > 0:
            tip += f"；选中的另外 {skipped} 行这次不处理（第 2 趟还要用 / 已取走）"
        if self._busy:
            tip += "；打印机正在打（第 1 趟 / 整叠第 2 趟），打完才能改计划"
        self._btn_take.setToolTip(tip)

    def _on_take_clicked(self):
        targets = self._take_targets()
        if not targets:
            return
        changes = [(int(d["seq"]), int(d["index"]), bool(flag)) for d, flag in targets]
        if len(changes) == 1:
            seq, idx, flag = changes[0]
            self.toggle_requested.emit(seq, idx, flag)
        else:
            self.toggle_many_requested.emit(changes)

    # ── 关闭：**不自己隐藏**，交给主窗口裁决 ──
    # 为什么不让窗口自己 hide：左栏还有没打第 2 趟的纸时，关掉窗口/关掉攒批模式会让
    # 一整叠半成品与若干订单**离开视线**（旧写法只 hide，连一句提示都没有；操作员很容易
    # 以为"关掉就等于这叠不要了"，或者反过来以为"关掉订单就完成了"）。
    # 主窗口先弹三选确认（保留 / 放弃整叠=按失败收尾 / 取消），再决定 hide()。

    def showEvent(self, ev):
        """窗口真正显示出来之后，才拿得到真实的可用高度 —— 这里再按 40% 分一次。"""
        super().showEvent(ev)
        if self._hn_auto_size is None and not self.isMaximized() and not self.isFullScreen():
            # 记录首次显示时的基准尺寸：之后只有仍等于这个「自动尺寸」的窗口才允许被
            # 形状变化自动收缩；操作员手动拖大过的一律不再抢尺寸。
            self._hn_auto_size = (self.width(), self.height())
        if self._has_local() and not self._vsplit_user_moved:
            _GUI.QTimer.singleShot(0, self._reset_queue_ratio)
        # ★ 2026-11-16：焦点落窗口本身、不落按钮 —— 空格也不会替操作员点「我已取走」。
        _GUI.safe_confirm.focus_dialog_not_button(self)

    def closeEvent(self, ev):
        """点窗口 × / Esc：只发信号，是否真的隐藏由主窗口决定（它会调 hide()）。"""
        self.close_requested.emit()
        ev.ignore()


_EXPORT_NAMES = (
    "StackQueueDialog",
    "_stack_entry_sheet_count",
    "_stack_entry_ui_lines",
    "_stack_original_sheet_count",
    "_stack_present_sheet_count",
    "_stack_resume_hazards",
)
