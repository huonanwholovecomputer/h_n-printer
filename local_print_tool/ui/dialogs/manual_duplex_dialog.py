# -*- coding: utf-8 -*-
"""手动双面弹窗：ManualDuplexDialog / PrevOrderDialog / _MsgBoxAboveFlipWindow。

2026-12-22 单文件巨石拆分：自 gui.py 纯搬运。对外类名 / 行为不变。
依赖解析：gui.py 自定义的模块级名字 / 本地模块导入 / 测试会 monkeypatch 的名字通过 ``_GUI.<name>``
在调用时动态读取，保证测试 monkeypatch 与运行时重赋值语义等价；标准库与 PySide6 常规控件按需直接 import。
"""
from __future__ import annotations

import time
from PySide6.QtCore import Signal, Qt, QObject, QEvent, QElapsedTimer
from PySide6.QtWidgets import QVBoxLayout, QHBoxLayout, QLabel, QPushButton, QDialog
from window_state_guard import lock_resize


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

class ManualDuplexDialog(QDialog):
    """手动双面**常驻**提示窗（对齐 HP 官方工具：打印一开始就在，而不是打完才弹）。

    HP 驱动的手动双面向导从打印开始就常驻在屏幕上，操作员不必等弹窗、也不会被突然弹出的
    窗口打断；我们照做，用状态机切换同一个窗口：
      ① 批次开始 → 窗口出现：「正在打印第 1 趟」；继续按钮**到放行比例才可点**
         （2026-11-25；此前是"窗口出现那刻就可点"，现场在确认完上一批后误触）。
         点击那一刻 = 第 1 趟结束、计时就地冻结；到点也不自动发第 2 趟，
         也不等打印机/worker 回报 flip_required —— 主机型只报「数据送进端口」。
         「上一个任务还在出纸」（announce_waiting）期间同样禁用。
      ② 第 1 趟出纸 → 「可翻纸」：倒计时 + 出纸张数提示（到点后按钮可点，状态不变）
      ③ 点了继续 → 「正在打印第 2 趟」（按钮禁用，防重复点）
      ④ 批次结束 → 自动收起
    **关窗 = 跳过**（绝不因为关窗就擅自把第 2 趟打了）。
    """

    continue_requested = Signal()   # 操作员确认已翻纸 → 继续第 2 趟
    skip_requested = Signal()       # 操作员跳过本任务（或超时/关窗）
    flip_gate_opened = Signal()     # 闸门按**时间**到点放行（不依赖打印机的回报）→ 主窗把本窗立起来
    prev_pass2_confirmed = Signal()  # 操作员确认「上一个任务的第 2 趟打完了」（2026-11-12，见 announce_prev_pass2）
    # ⚠ 本窗**只管单任务**手动双面。攒批（多任务合并翻纸）不走这个窗口：第 1 趟不弹窗、
    #   不计时，第 2 趟由「攒批列表」的「▶ 开始打印第 2 趟」+ 落机对账对话框发起
    #   （2026-10-20 用户要求：攒批第一趟弹这个窗、还从第一趟就开始计时，完全是复用旧窗导致的误伤）。

    def __init__(self, parent=None):
        # 2026-11-17：parent 只为兼容老调用保留，一律丢弃（见 _make_resident_tool_window）：
        # 只要它还是主窗口的子窗，点它就会把主界面一起抬到最前。
        super().__init__(None)
        self.setWindowTitle("手动双面打印")
        self.setWindowFlag(Qt.WindowStaysOnTopHint, True)
        _GUI._make_resident_tool_window(self)
        lock_resize(self)
        self.setMinimumWidth(600)
        self._mode = "idle"
        self._left = 0

        lay = QVBoxLayout(self)
        self._title = QLabel("手动双面打印（本机无自动双面器）")
        _f = self._title.font()
        _f.setPointSize(_f.pointSize() + 1)
        _f.setBold(True)
        self._title.setFont(_f)
        lay.addWidget(self._title)

        # 2026-12-02 用户要求：这个常驻窗必须交代**正在打的是哪一单**（一次翻纸可能连着
        # 打好几单 —— 云端单、本地临时单混在一起，光看文件名分不清谁是谁）。号码由 worker
        # 的 duplex_order 信号按批次送进来；空串 = 不知道（取号失败/旧批次）⇒ 整行藏掉，
        # 不留「订单号：」这种空壳（操作员会以为号丢了）。
        self._order = QLabel("")
        self._order.setObjectName("duplexOrderLabel")
        _of = self._order.font()
        _of.setBold(True)
        self._order.setFont(_of)
        self._order.setWordWrap(True)
        self._order.setTextInteractionFlags(Qt.TextSelectableByMouse)
        self._order.hide()
        lay.addWidget(self._order)

        self._status = QLabel("")
        self._status.setWordWrap(True)
        _sf = self._status.font()
        _sf.setBold(True)
        self._status.setFont(_sf)
        lay.addWidget(self._status)

        # 第 1 趟计时器（2026-10）：从窗口出现开始正计时，和"预计耗时"比：
        # 绿=在预估内（含 30 秒宽容带）／黄=超出 30 秒以上／红=超出 1 分钟以上。
        # 实时变色本身就是预警 —— 打一半就变红通常意味着缺纸/卡纸/打印机离线。
        self._pass1 = QLabel("")
        _pf = self._pass1.font()
        _pf.setBold(True)
        _pf.setPointSize(_pf.pointSize() + 2)
        self._pass1.setFont(_pf)
        self._pass1.setTextInteractionFlags(Qt.TextSelectableByMouse)
        # 2026-11-13：文案里多了「打印实测 + 等你翻纸已 …」之后会超出一行，允许换行，
        # 否则窗口最小宽 600px 时右半句被裁掉（截图里就裁过）。
        self._pass1.setWordWrap(True)
        lay.addWidget(self._pass1)

        self._pass1_hint = QLabel("")
        self._pass1_hint.setStyleSheet("font-size: 11px;")
        self._pass1_hint.setWordWrap(True)
        lay.addWidget(self._pass1_hint)

        self._detail = QLabel("")
        self._detail.setWordWrap(True)
        self._detail.setTextInteractionFlags(Qt.TextSelectableByMouse)
        lay.addWidget(self._detail)

        self._countdown = QLabel("")
        self._countdown.setStyleSheet("color: #e67e22;")
        # 2026-11-23：确认态的倒计时那行要同时交代「还要多久才允许按确认」（放行比例闸门），
        # 一行放不下，允许换行，否则窗口最小宽 600 时后半句被裁掉。
        self._countdown.setWordWrap(True)
        lay.addWidget(self._countdown)

        row = QHBoxLayout()
        row.addStretch(1)
        self._btn_go = QPushButton("▶ 继续打第 2 趟")
        self._btn_go.setEnabled(False)
        self._btn_go.clicked.connect(self._on_go)
        self._btn_skip = QPushButton("⏭ 跳过本任务")
        self._btn_skip.clicked.connect(self._on_skip)
        row.addWidget(self._btn_go)
        row.addWidget(self._btn_skip)
        lay.addLayout(row)

        # ★ 2026-11-16 现场（用户报「回车/空格会误触跳过」）：立窗那一刻「▶ 继续打第 2 趟」
        #   还是禁用态，Qt 于是把唯一可点的「⏭ 跳过本任务」选成**默认按钮**并获得焦点；
        #   之后 announce() 把继续按钮使能，Qt **不会**把默认按钮改回来 —— 操作员随手一回车
        #   或空格，整批就被判跳过（纸白打、订单记失败）。两个按钮因此都不是默认按钮，
        #   窗口显示时焦点也不落在任何按钮上：回车/空格一律不替操作员做决定
        #   （硬规矩 12：第 2 趟只认操作员点击）。Tab 仍可到按钮（键盘可用性不丢）。
        for _b in (self._btn_go, self._btn_skip):
            _b.setAutoDefault(False)
            _b.setDefault(False)
        self.setFocusPolicy(Qt.StrongFocus)

        self._timer = _GUI.QTimer(self)
        self._timer.timeout.connect(self._tick)

        # 第 1 趟计时器（与上面那个"翻纸确认倒计时"是两个独立计时器，别混）
        self._t0 = QElapsedTimer()
        self._pass1_sheets = 0
        self._pass1_est = 0.0
        self._pass1_final = 0.0
        self._pass1_done = False       # 用显式标志，别拿 0.0 当"还没冻结"（0 秒也是合法结果）
        # 2026-11-15：冻结值恒为「操作员点继续」那一刻的界面时钟。这个标志只记录"是点击
        # 冻结的"，**不再**用来放行 worker 实测覆盖数字 —— 那条通道正是现场"计时回退"的来源。
        self._pass1_frozen_by_gate = False
        # 本批至今**显示过**的最大已用秒数：冻结时用它做单调保护。时钟要是被中途 restart /
        # 主线程卡顿拖慢了，已经显示过的数字也不许倒退（2026-11-15 用户现场报的就是"回退"）。
        self._pass1_seen_max = 0.0
        # 2026-11-13：worker 报来的「打印实测」（数据全送出去 / 队列排空的程序侧耗时）。
        # 只用来 ①写速度样本 ②在计时文案里并列显示 —— **不冻结计时**，第 1 趟何时结束
        # 只由操作员点「继续」决定（他要走过去把纸叠搬回进纸盒，这段也算第 1 趟）。
        self._pass1_measured = 0.0
        self._pass1_timer = _GUI.QTimer(self)
        self._pass1_timer.timeout.connect(self._pass1_tick)
        # 「批次结束 → 稍候自动关窗」的定时器。用可取消的 QTimer 而不是 singleShot：
        # 第 2 趟的纸还在出时下一个任务就可能起来（2026-11-12），那时必须能把
        # 上一批排下的关窗动作停掉，否则"确认态"窗口刚立起来就被 1.5 秒前的定时器关掉。
        self._close_timer = _GUI.QTimer(self)
        self._close_timer.setSingleShot(True)
        self._close_timer.timeout.connect(self.close)

        # 翻纸放行闸门（2026-10-19）：第 1 趟**回报**了、但按预估还没打完时，按钮先不放行。
        self._speed_hint = ""          # 预估依据那句话（set_speed_hint 设置，闸门文案要保留它）
        self._flip_gate_at = 0.0       # 闸门时刻（第 1 趟第几秒，0 = 无闸门）
        self._flip_text = ""           # 翻纸说明（闸门期间先存着，到点再铺到详情里）
        self._flip_timeout = 0         # 翻纸确认超时（同上）
        self._flip_reported = False     # 打印机的"第 1 趟回报"到没到（只影响文案，不影响放行）
        # 放行策略（来自打印队列档案：「选项 → 打印速度…」可调）
        self._gate_ratio = self.FLIP_GATE_RATIO
        self._gate_extra = 0.0

        # 「上一个任务的第 2 趟可能还在出纸」确认态（2026-11-12）：见 announce_prev_pass2。
        # 这里记的是**上一批**第 2 趟的计时，不是本批第 1 趟（本批还没开打）。
        self._prev_base = 0.0            # 立窗那一刻，上一批第 2 趟已经用掉的秒数
        self._prev_t0 = QElapsedTimer()  # 本窗在这个态里又走了多久（无效 = 不在这个态）
        self._prev_deadline = 0.0        # 到点自动放行（没人确认也不再等）
        # 「✔ 确定上一个任务已完成」的放行时刻（2026-11-23 用户要求：防误触）：
        # 上一批第 2 趟的第几秒才允许按 = 预估 × 放行比例（钳在自动放行时刻之内）。
        # 0 = 不设闸门（没有预估 / 比例设成 0）。
        self._prev_gate_at = 0.0
        # 操作员按「✔ 确定上一个任务已完成」的时刻（2026-11-22）。Announce() 紧接着会把
        # 同一位置的同一个按钮变成可点的「▶ 继续打第 2 趟」——操作员连点两下时，第二下会
        # 落在它上面，worker 立刻当成「第 1 趟打完了」⇒ 第 2 趟秒发（现场串页）。
        # 这个时刻用来在 `_on_go` 里吃掉"确认后的双击尾击"。
        self._prev2_confirmed_at = 0.0

        # 补救态（2026-11-17 现场）：补救（半成品补打 / 整单重打）用的计时与文案与正常批次
        # 不是一回事 —— 正常批次的「第 1 趟计时」从 announce() 起跑，而补救路径根本不走
        # announce()，于是窗口从头到尾停在「第 1 趟用时 00:00」（用户现场报的就是这个）。
        # 这里单独记「本次补打真正送印已用」，起表时刻 = 操作员点「▶ 开始补打」那一下。
        self._remedy_t0 = QElapsedTimer()   # 无效 = 本轮还没开始送纸
        self._remedy_what = ""              # 这一轮补救叫什么（补打第 2 趟 / 整单重打）

    # ── 第 1 趟计时/预估 ──

    PASS1_GREEN = "#27ae60"      # 在预估内（含宽容带）
    PASS1_YELLOW = "#e67e22"     # 超出预估 30 秒以上
    PASS1_RED = "#e74c3c"        # 超出预估 1 分钟以上
    PASS1_GRACE_SEC = 30         # 宽容带：冷机首张出纸波动可达 10~20 秒，30 秒内不报警

    # ── 「▶ 继续打第 2 趟」的放行闸门（2026-10-19 现场；2026-10-20 改成比例放行）──
    # 主机型打印机（LaserJet 1020）**只回报「数据送进端口」，不回报「纸打完」**：换原生
    # 1:1 渲染策略后，第 1 趟的"完成回报"从 60~70 秒塌到 1~2 秒（实测 16 张纸 2.1 秒），
    # 纸还在出，窗口就说"第 1 趟已打完"了。打印机行为干涉不了，但**按钮不能信它**。
    #
    # 2026-10-20 用户反馈：旧口径「预估 − 5 秒」不合适 —— **纸越多，预估误差越大**，
    # 固定 5 秒在大批量上要么太保守（白等）、要么偏早。改为**按比例放行**：
    #     放行时刻 = 第 1 趟预估 × gate_ratio（默认 50%） + flip_ready_sec（人工翻页准备时间）
    # 两个参数都进「选项 → 打印速度…」由操作员调（`PrinterProfile.gate_ratio/flip_ready_sec`）。
    FLIP_GATE_RATIO = 0.5         # 默认：预估完成 50% 后允许点「继续打第 2 趟」
    FLIP_GATE_MIN_SEC = 1.0       # 算出来 < 1 秒的闸门没有意义，直接放行
    # ★ 2026-11-11 用户第四次定口径（现场：打印机断电+USB 连着时点了打印，进程卡死；
    #   同时「第 2 趟」的按钮在等系统打印队列）：
    #   「第一趟的打印结束信号应该由我决定，我什么时候按下开始第二趟什么时候就是第一趟
    #     结束了，而不是由系统打印队列决定。」
    #   ⇒ 放行条件只有一个：**操作员点「▶ 继续打第 2 趟」**。时间预估退成参考信息
    #     （`flip_gate_at` 保留，只用于文案/旧验收），worker 的 `flip_required`（= 第 1 趟
    #     数据全送出去了）只负责把"10 分钟无人确认就按跳过处理"的倒计时起跑。
    #   历史：a574885 "收到回报立刻放行" → 4754c3b 加时间闸门 → 2026-11-09 改成"只按时间
    #   预估放行" → 2026-11-11 改成"只按操作员点击"。别再改回信号驱动或定时放行。
    #   验收见 `other/tests/verify_manual_duplex_gui.py` 的「操作员放行」段。
    FLIP_WAIT_DEFAULT_SEC = 600   # worker 等翻纸回执的默认上限（PrintWorker.FLIP_TIMEOUT_SEC）

    @classmethod
    def flip_gate_at(cls, estimate: float, ratio: float | None = None,
                     extra: float = 0.0) -> float:
        """「▶ 继续打第 2 趟」最早可在第 1 趟第几秒启用（0 = 不设闸门）。

        闸门时刻 = 预估 × ratio + extra（extra = 人工翻页准备时间，默认 0）：
        ratio 默认 50%（用户口径「预估时间完成 50% 之后允许点击」），可在
        「选项 → 打印速度…」里改。预估为空/0 或算出 < 1 秒 ⇒ 不设闸门。"""
        est = float(estimate or 0.0)
        if est <= 0:
            return 0.0
        try:
            r = float(cls.FLIP_GATE_RATIO if ratio is None else ratio)
        except (TypeError, ValueError):
            r = cls.FLIP_GATE_RATIO
        r = min(max(r, 0.0), 1.0)
        try:
            x = max(0.0, float(extra or 0.0))
        except (TypeError, ValueError):
            x = 0.0
        gate = est * r + x
        return gate if gate >= cls.FLIP_GATE_MIN_SEC else 0.0

    @staticmethod
    def pass1_color(elapsed: float, estimate: float) -> str:
        """计时器颜色：绿=在预估内(+30s 宽容带) / 黄=超出 30 秒以上 / 红=超出 1 分钟以上。"""
        if estimate <= 0:
            return _GUI.ManualDuplexDialog.PASS1_GREEN
        delta = float(elapsed) - float(estimate)
        if delta <= _GUI.ManualDuplexDialog.PASS1_GRACE_SEC:
            return _GUI.ManualDuplexDialog.PASS1_GREEN
        if delta <= 60:
            return _GUI.ManualDuplexDialog.PASS1_YELLOW
        return _GUI.ManualDuplexDialog.PASS1_RED

    def _elapsed_sec(self) -> float:
        """第 1 趟的**实时**已用秒数（独立于"冻结值"：提前回报时计时必须继续走）。

        单独抽成一个方法是为了让验收脚本能把它换成任意时刻（不然要真等几十秒）。"""
        return self._t0.elapsed() / 1000.0

    def _pass1_seen(self) -> float:
        """本批至今**显示过**的最大已用秒数 —— 第 1 趟计时永远不许倒退。

        2026-11-15 用户现场：点了「继续打第 2 趟」之后计时看起来"回退"了。根因是同一个数
        有两个来源（界面时钟 / 程序实测），谁后到谁说了算。现在数字只有一个来源，这里再做
        单调保护：只要某一秒已经画到界面上过，后面无论时钟被 restart 还是主线程卡顿，
        读数都不会比它小（换批次时由 _apply_batch_params 归零）。
        """
        try:
            now = float(self._elapsed_sec())
        except (TypeError, ValueError):
            now = 0.0
        now = max(0.0, now)
        if now > self._pass1_seen_max:
            self._pass1_seen_max = now
        return self._pass1_seen_max

    def is_early_signal(self, seconds: float) -> bool:
        """这笔"第 1 趟实测"是不是**早于闸门**的提前回报（打印机只回报"开始打印"）？

        是的话：① 不拿它冻结界面计时（真实用时还在走）；② **不写进速度样本** ——
        16 张 2 秒这种数据一旦入库，两参数拟合立刻反向，预估塌到 10 秒以内，
        上面这道闸门自己就失效了（现场 2026-10-18~19 就是这么塌的）。"""
        gate = self.flip_gate_at(getattr(self, "_pass1_est", 0.0),
                                 getattr(self, "_gate_ratio", None),
                                 getattr(self, "_gate_extra", 0.0))
        if gate <= 0:
            return False
        try:
            return float(seconds) < gate
        except (TypeError, ValueError):
            return False

    def _pass1_text(self, elapsed: float, *, final: bool = False,
                    measured: float = 0.0) -> str:
        """第 1 趟计时文案 —— 这里必须分清两个「用时」，别再混成一个数。

        ★ 2026-11-13 用户现场：「第一趟的打印貌似还是会接受到打印的完成信号，然后计时终止了
        ……用户的点击代表着用户已经把纸张转移到入纸口，这一步包含了移动花费的时间。」
          · 打印实测 measured：worker 报的「数据全送出去 / 队列排空」的程序侧耗时
            （速度样本只学它，绝不掺操作员手速 —— 否则模型越学越短）；
          · 界面用时 elapsed：从第 1 趟开打走到**现在**。操作员点「继续」才算这一趟结束，
            其中包含他从出纸槽把纸叠搬回进纸盒的时间（真实的人工节拍，正是用户要计的那段）。
        未点继续时两者并列显示；点继续后把「翻纸移动」折进括号，一眼看得出差在哪。
        """
        est = getattr(self, "_pass1_est", 0.0)
        measured = float(measured or 0.0)
        head = f"⏱ 第 1 趟{'用时' if final else '已用'} {_GUI.format_duration(elapsed)}"
        if est > 0:
            head += f" / 预计 {_GUI.format_duration(est)}"
        basis = measured if measured > 0 else float(elapsed)
        if est > 0 and basis > est:
            head += f"（超出 {int(basis - est)} 秒）"
        moving = max(0.0, float(elapsed) - measured) if measured > 0 else 0.0
        if measured > 0 and final and moving >= 1.0:
            head += (f"（打印实测 {_GUI.format_duration(measured)}"
                     f" + 翻纸移动 {_GUI.format_duration(moving)}）")
        elif measured > 0 and not final:
            head += (f" · 打印实测 {_GUI.format_duration(measured)}，"
                     f"等你翻纸已 {_GUI.format_duration(moving)}（纸出齐就点继续）")
        return head

    def _pass1_tick(self):
        """每 0.5 秒刷新；第 1 趟已冻结（_pass1_done）就停在那里，不再继续走。

        ★ 2026-11-11（用户第四次定口径，见 `FLIP_GATE_RATIO` 上方注释）：第 2 趟按钮
        **不等打印机的完成回报** —— 第 1 趟什么时候算打完由操作员看纸判定。
        ★ 2026-11-25（用户第六次定口径，现场误触）：光"能点"还不够 —— 没到放行比例那一下
        是误触，所以这里每跳都调 `_refresh_pass2_gate()` 开关按钮（到点只放开，不自己发）。
        """
        if self._mode in ("remedy", "remedy_pass2"):
            self._remedy_tick()
            return
        if self._mode == "prev2":
            # 确认态（2026-11-12）：显示的是**上一批第 2 趟**的已用/预计 —— 本批第 1 趟
            # 还没开打，绝不能拿本批的计时去显示（那正是现场"计时起点早于送纸"的老 bug）。
            # 到点也不由界面放行：放行/到期由 worker 的闸门自己处理（pass2_watch），
            # 这里只报"还剩多久会自动开始"。
            elapsed = self._prev2_elapsed()
            self._pass1.setText(self._prev2_text(elapsed))
            self._pass1.setStyleSheet(f"color: {self.pass1_color(elapsed, self._pass1_est)};")
            left = int(max(0.0, self._prev_deadline - elapsed))
            # 2026-11-23：确认按钮也按放行比例放行（防误触）—— 每跳刷新一次开关，
            # 到点自动变可点；没到点就在下一行交代"还要多久才允许按"，别让人以为是坏了。
            self._prev2_refresh_gate(elapsed)
            wait = self._prev2_gate_wait(elapsed)
            if wait > 0:
                pct = int(round(float(getattr(self, "_gate_ratio",
                                              self.FLIP_GATE_RATIO) or 0.0) * 100))
                self._countdown.setText(
                    f"🔒 放行比例 {pct}%：还要 {_GUI.format_duration(int(wait + 0.999))}"
                    " 才允许按「确定上一个任务已完成」（上一批多半还在出纸，防误触）"
                    f" · 还有 {_GUI.format_duration(left)} 就自动开始本批")
            else:
                self._countdown.setText(
                    f"⏳ 还有 {_GUI.format_duration(left)} 就自动开始本批（到点就不再等 —— "
                    "两批纸叠在一起会串页，纸出齐了就早点按上面的按钮）")
            return
        if self._mode == "waiting":
            return      # 等待上一个任务：本态计时器应当是停的，万一被 tick 也绝不许显示「已用」
        # 冻结后就用冻结值（= 操作员点击那一刻）；冻结前走 _pass1_seen()（带单调保护，
        # 时钟被中途 restart / 主线程卡顿也不许让读数倒退）。
        elapsed = self._pass1_final if self._pass1_done else self._pass1_seen()
        measured = float(getattr(self, "_pass1_measured", 0.0) or 0.0)
        self._pass1.setText(self._pass1_text(elapsed, final=self._pass1_done,
                                            measured=measured))
        # 配色按「打印实测」判（2026-11-13）：操作员站在出纸槽前搬纸的那几十秒，
        # 不该把计时染成"超出预估"的红色 —— 那段时间是人工节拍，不是打印机慢。
        basis = measured if (measured > 0 and not self._pass1_done) else elapsed
        self._pass1.setStyleSheet(f"color: {self.pass1_color(basis, self._pass1_est)};")
        # ★ 2026-11-11 起这里**不再**按时间自动放行（原来到点就直接切「可翻纸」）：
        #   第 2 趟什么时候开始只由操作员点按钮决定，见 `announce()` 里的用户口径。
        #   计时器继续走，直到操作员点「继续」才冻结。
        # ★ 2026-11-25：只**锁按钮**（到放行比例才可点），绝不在这里 emit 第 2 趟。
        self._refresh_pass2_gate()

    def note_pass1_measured(self, seconds: float):
        """记下 worker 报来的**打印实测**（第 1 趟数据全送出去 / 打印队列排空的耗时）。

        ★ 2026-11-13 起这里**不再冻结计时**（用户现场：还没点「继续」，计时就停在 01:58）：
        那一笔只代表"纸打完了"，第 1 趟的结束时刻仍是操作员点「继续」那一下 —— 他要走过去
        把纸叠搬回进纸盒，这段时间（翻纸移动）也属于第 1 趟的真实节拍。冻结交给 `_on_go`。
        这一笔的用处只有两个：①写速度样本（不掺手速）②在计时文案里并列显示。
        """
        try:
            v = float(seconds)
        except (TypeError, ValueError):
            return
        if v <= 0:
            return
        self._pass1_measured = v
        self._pass1_tick()

    def freeze_pass1(self, seconds: float | None = None):
        """冻结第 1 趟计时 —— 数字只有一个真相：**操作员点「继续」那一刻的界面时钟**。

        ★ 2026-11-15 用户现场（第 5 次定口径，版本表见 docs/手动双面.md）：点了「继续打
        第 2 趟」之后计时器像是"回退"了（冻结出 04:45，比预估 04:52 还小）。查下来那一笔
        确实就是「点击 − 开打」，但这条通道本来允许 worker 报来的"队列排空"实测把数字改小
        （_pass1_frozen_by_gate 放行），谁后到谁说了算 —— 同一个数一会儿一个样。
        用户定死：「需要采用我点击时的时间才对」。所以：
          · 显示的数字永远是点击那一刻的界面时钟（带单调保护，见 _pass1_seen）；
          · 程序实测（队列排空 = 纸打完了）只进 _pass1_measured，在文案里做括号拆分
            「（打印实测 X + 翻纸移动 Y）」，**绝不再改数字**。
        理由：操作员的点击才代表"他把纸叠搬回进纸盒"这一整段结束；队列排空只是纸出来了，
        两者差的正是他走上走下那几十秒 —— 那是真实的人工节拍，不该被实测抹掉。
        传 seconds 时它只当"实测值"用（worker 信号没到时的兜底标注），不参与数字。"""
        try:
            measured = float(seconds) if seconds is not None else 0.0
        except (TypeError, ValueError):
            measured = 0.0
        # 实测只做标注：这一步与"冻结"无关，所以放在冻结判断之前 —— 哪怕计时早就按
        # 操作员点击冻结了，这一笔也照样补进括号里（显示的数字不动）。
        refreshed = False
        if measured > 0 and float(getattr(self, "_pass1_measured", 0.0) or 0.0) <= 0:
            self._pass1_measured = measured
            refreshed = True
        if self._pass1_done:
            # 已经冻结过就**一个字节都不许改**：冻结值 = 操作员点击那一刻，是终值。
            if refreshed:
                self._pass1_tick()
            return
        self._pass1_done = True
        self._pass1_frozen_by_gate = False
        self._pass1_timer.stop()
        self._pass1_final = self._pass1_seen()      # 点击时刻（含单调保护，不许倒退）
        self._pass1_tick()

    def _pass1_freeze(self):
        """内部用：界面时钟兜底冻结（保留最终用时，供操作员核对）；重复调用无副作用。"""
        self.freeze_pass1(None)

    def _freeze_pass1_at_gate(self):
        """按操作员点击冻结计时 —— 「▶ 继续打第 2 趟」被按下的那一刻就是第 1 趟的终点。

        这是**主路径**（_on_go 里调用），不是"纯时间放行"：2026-11-11 起第 2 趟按钮只认
        操作员点击（硬规矩 12），没有任何时间闸门会自动走到这里。
        `_pass1_frozen_by_gate=True` 只是给这条来路留个标记（日志/排查用）；
        2026-11-15 起它**不再**放行 worker 的实测覆盖数字 —— 冻结值就是终值，
        实测只在括号里做标注，见 freeze_pass1() 的说明。
        """
        if self._pass1_done:
            return
        self._pass1_done = True
        self._pass1_frozen_by_gate = True
        self._pass1_final = self._pass1_seen()      # 点击时刻，带单调保护
        self._pass1_timer.stop()
        self._pass1_tick()

    # ── 状态切换（全部由 worker 信号 / 本窗按钮驱动）──

    def set_order_number(self, order_number: str) -> None:
        """在窗口顶部显示**本批正在打印的订单号**（2026-12-02 用户要求）。

        order_number：云端号 `HN<日期>-<序号>` 或本地临时号 `HN<日期>-L<序号>`；一批里
        并了多个订单时由调用方用「、」连好再传进来。空串 = 不知道（取号失败 / 旧批次 /
        补救台账里没记）⇒ 整行隐藏，**不**留「订单号：」空壳。

        常驻窗是复用的，所以这个号码必须跟着批次走：每次 announce/announce_waiting/
        begin_remedy 之前都会由主线程重新写一遍（见 MainWindow._on_duplex_order）。
        """
        text = str(order_number or "").strip()
        self._order.setText(f"订单号：{text}" if text else "")
        self._order.setVisible(bool(text))

    def _apply_batch_params(self, sheets, estimate_sec, gate_ratio, gate_extra):
        """本批的张数/预估/放行策略（announce 与 announce_waiting 共用同一份，别两处各写一套）。"""
        if gate_ratio is not None:
            try:
                self._gate_ratio = min(max(float(gate_ratio), 0.0), 1.0)
            except (TypeError, ValueError):
                self._gate_ratio = self.FLIP_GATE_RATIO
        try:
            self._gate_extra = max(0.0, float(gate_extra or 0.0))
        except (TypeError, ValueError):
            self._gate_extra = 0.0
        self._pass1_sheets = int(sheets or 0)
        self._pass1_est = float(estimate_sec or 0.0)
        self._pass1_final = 0.0
        self._pass1_done = False
        self._pass1_frozen_by_gate = False
        self._pass1_measured = 0.0
        self._pass1_seen_max = 0.0        # 单调保护：换批次才归零
        self._flip_reported = False
        self._flip_gate_at = 0.0
        self._left = 0                  # 翻纸确认倒计时：本批还没开始（闸门到点才起算）
        # 上一批「第 2 趟确认态」的参数（announce_prev_pass2 会在本函数之后重设）
        self._prev_base = 0.0
        self._prev_deadline = 0.0
        self._prev_gate_at = 0.0        # 确认按钮放行时刻，同样由 announce_prev_pass2 重算
        self._prev_t0.invalidate()
        # 「放行比例还没到」的 tooltip 只属于确认态那套文案（2026-11-23）：这里统一清掉，
        # 否则换回第 1 趟/补打时，「▶ 继续打第 2 趟」上会挂着"还要 mm:ss 才允许按"的说明。
        self._btn_go.setToolTip("")

    def announce_waiting(self, text: str, sheets: int = 0, estimate_sec: float = 0.0,
                         gate_ratio: float | None = None, gate_extra: float = 0.0):
        """批次已排好、但**上一个任务还在出纸**：窗口先立起来，这一态**不计时**。

        用户现场：常驻窗显示「⏱ 第 1 趟已用 02:07 / 预计 00:42（超出 85 秒）」，而 6 张纸
        本来只该花 42 秒 —— 上一单第 2 趟的纸还在出，新单的计时已经起跑了。计时起点必须
        晚于/等于真正开始送纸的时刻，所以：

          · 等待态**不显示**「已用 / 预计」、不变色（没在打，凭什么计时）；
          · 「▶ 继续打第 2 趟」保持禁用；
          · 只有打印队列真的排空（`PrintWorker._wait_previous_output`）之后，worker 才发
            duplex_announce → `announce()` 把计时从 0 重新起跑。
        """
        self._timer.stop()
        self._pass1_timer.stop()
        self._close_timer.stop()
        self._apply_batch_params(sheets, estimate_sec, gate_ratio, gate_extra)
        self._mode = "waiting"
        self._flip_text = text
        self._flip_timeout = 0
        self._status.setText("⏸ 请等待上一个任务完成…（上一批的纸还在出）")
        self._detail.setText(text)
        self._countdown.setText("")
        self._countdown.setStyleSheet("color: #e67e22;")
        self._countdown.setToolTip("")
        self._pass1.setText("")             # 等待态不给秒数
        self._pass1.setStyleSheet("")       # 也不给颜色
        self._btn_go.setText("▶ 继续打第 2 趟（等上一个任务结束）")
        self._btn_go.setEnabled(False)
        self._btn_skip.setText("⏭ 跳过本任务")
        self._btn_skip.setEnabled(True)

    def announce(self, text: str, sheets: int = 0, estimate_sec: float = 0.0,
                 gate_ratio: float | None = None, gate_extra: float = 0.0):
        """批次开始（= **真的**要开打第 1 趟了）：窗口先立起来，第 1 趟计时从这一刻起。

        ⚠ 只在「上一批次已结束 / 打印队列已排空」之后由 worker 调用 —— 等待期走
        announce_waiting，否则计时起点又会早于真正开始送纸的时刻。

        gate_ratio / gate_extra：本机档案的放行策略（预估百分比 + 人工翻页准备秒数）。"""
        self._timer.stop()
        self._close_timer.stop()
        self._mode = "pass1"
        # ★ 2026-11-26 现场（常驻窗「⏱ 第 1 趟已用 02:57」，可本批开打才 17 秒）：`_t0` **必须**
        #   在任何"读已用秒数"的步骤之前归零。`_apply_batch_params` 之后的
        #   `_refresh_pass2_gate()` 会经 `_pass2_gate_wait()` 调 `_pass1_seen()` —— 那一刻
        #   `_t0` 还是**上一批的时钟**（从上一批 announce 起一直走到现在，没人停过它），
        #   采样值会被 `_pass1_seen_max` 的单调保护记成**本批**的下限：此后 `_t0` 怎么
        #   restart 都没用，读数永久停在上一批的时长上（现场 15:56:53 上一批 announce →
        #   15:59:50 本批 announce = 02:57，还配上「超出 164 秒」红字）；更糟的是它同时把
        #   放行比例锁顶穿（gate − 177 < 0 ⇒ 第 2 趟按钮一出现就是亮的，2026-11-25 的防误触
        #   锁当场失效）。所以先 restart（归零）→ 再算闸门/铺文案。
        self._t0.restart()
        self._apply_batch_params(sheets, estimate_sec, gate_ratio, gate_extra)
        self._status.setText(
            "① 正在送第 1 趟…（程序自己分两趟，中途只需要翻一次纸）—— "
            "纸数够、出齐就点「继续打第 2 趟」：这一趟打没打完由你说了算，程序不等打印队列")
        self._detail.setText(text)
        self._countdown.setText("")
        # ★ 2026-11-11 用户口径（这一处已经来回改过多次，动它之前先读下面这段注释）：
        #   「第一趟的打印结束信号应该由我决定，我什么时候按下开始第二趟什么时候就是
        #     第一趟结束了，而不是由系统打印队列决定。」
        #   ⇒ 第 1 趟何时结束**只认这次点击**；既不等打印机的完成回报（更早的口径），
        #     也不等打印队列排空（2026-11-09 口径），到点也不许程序自己发第 2 趟。
        # ★ 2026-11-25 用户现场（第 6 次，误触）：上一批刚点完「确定上一个任务已完成」，
        #   本批窗口里同一个位置立刻又是一颗亮着的「▶ 继续打第 2 趟」—— 手还停在那儿，
        #   一下就把本批第 2 趟发出去了（第 1 趟还没出纸）。⇒ 按钮**按放行比例上锁**：
        #   要到「预估 × gate_ratio（+ 人工翻页准备秒数）」才允许按（`_refresh_pass2_gate`）。
        #   这只锁"能不能按"，到点也只放开按钮，绝不自己发第 2 趟 —— 上面 2026-11-11 的
        #   「谁按谁说了算」没有被推翻（见 docs/手动双面.md 版本表）。
        self._btn_go.setText("▶ 继续打第 2 趟（纸出齐就点）")
        self._flip_gate_at = self.flip_gate_at(self._pass1_est,
                                              getattr(self, "_gate_ratio", None),
                                              getattr(self, "_gate_extra", 0.0))
        self._refresh_pass2_gate()
        self._btn_skip.setText("⏭ 跳过本任务")
        self._btn_skip.setEnabled(True)
        # ★ 第 1 趟计时从**真正开始送纸**这一刻起（不是"窗口出现"那一刻）：上一批次没结束时
        #   走的是 announce_waiting（不计时），等队列排空才来这里 → 从 0 起跑（`_t0.restart()`
        #   已经提到本函数开头，见上面那条注释：必须先归零，读数才不会被上一批的时长污染）。
        self._flip_text = text
        self._flip_timeout = 0
        self._pass1_tick()
        self._pass1_timer.start(500)

    # ── 「上一个任务的第 2 趟可能还在出纸」确认态（2026-11-12）──

    def _prev2_elapsed(self) -> float:
        """上一批第 2 趟的"已用"秒数 = 立窗那一刻的已用 + 本窗开了多久。"""
        base = max(0.0, float(getattr(self, "_prev_base", 0.0) or 0.0))
        if self._prev_t0.isValid():
            return base + self._prev_t0.elapsed() / 1000.0
        return base

    def _prev2_text(self, elapsed: float) -> str:
        est = float(getattr(self, "_pass1_est", 0.0) or 0.0)
        head = f"⏱ 上一批第 2 趟 已用 {_GUI.format_duration(elapsed)}"
        if est > 0:
            head += f" / 预计 {_GUI.format_duration(est)}"
        if est > 0 and elapsed > est:
            head += f"（超出 {int(elapsed - est)} 秒）"
        return head

    def _prev2_confirm_gate(self) -> float:
        """「✔ 确定上一个任务已完成」最早在第几秒允许按（0 = 不设闸门）。

        ★ 2026-11-23 用户要求：这个按钮也要和第 2 趟打印**同一套放行比例**，不到比例
        不允许点击，防误触（现场 24 张那批第 2 趟才开始出纸 3 秒，就有人按了确认：
        还在出纸的那批被当成打完了 ⇒ 本批第 1 趟紧跟着往下压纸，两批叠成一摞；
        顺带还把"3 秒打完 24 张"写进第 2 趟速度学习，预估被压坏）。

        公式与 `_flip_gate_for_now` 同源（`flip_gate_at` = 预估 × 放行比例），两处差别：
          · **不加 `_gate_extra`**：那是「人工翻页准备时间」，确认上一批有没有出完并没有
            翻页动作，加上去只会让确认按钮白白晚放开；
          · 钳制方向相反：第 2 趟按钮钳在"等翻纸超时"之内，这里钳在 worker 的**自动放行
            时刻**（预估 + 宽限）之内 —— 闸门绝不能晚于自动开始本批那一刻，否则按钮永远
            按不动，把"没人值守也能过"这条路堵死。
        """
        gate = self.flip_gate_at(getattr(self, "_pass1_est", 0.0),
                                 getattr(self, "_gate_ratio", None))
        if gate <= 0:
            return 0.0
        cap = float(getattr(self, "_prev_deadline", 0.0) or 0.0)
        if cap > 0:
            gate = min(gate, max(0.0, cap - 1.0))
        return gate

    def _prev2_gate_wait(self, elapsed: float | None = None) -> float:
        """离"允许按确认"还剩几秒（<=0 ⇒ 已放行 / 本就不设闸门）。"""
        gate = float(getattr(self, "_prev_gate_at", 0.0) or 0.0)
        if gate <= 0:
            return 0.0
        e = self._prev2_elapsed() if elapsed is None else max(0.0, float(elapsed))
        return max(0.0, gate - e)

    def _prev2_refresh_gate(self, elapsed: float | None = None) -> None:
        """按放行比例开/关「✔ 确定上一个任务已完成」（2026-11-23，防误触）。

        只作用于确认态：`announce()` 里那个「▶ 继续打第 2 趟」另有自己的放行比例锁
        （2026-11-25，`_refresh_pass2_gate`），两条锁各管各的按钮。
        """
        if self._mode != "prev2":
            return
        wait = self._prev2_gate_wait(elapsed)
        want = wait <= 0
        if self._btn_go.isEnabled() != want:
            self._btn_go.setEnabled(want)
        if want:
            self._btn_go.setToolTip("")
            return
        now = self._prev2_elapsed() if elapsed is None else max(0.0, float(elapsed))
        pct = int(round(float(getattr(self, "_gate_ratio", self.FLIP_GATE_RATIO) or 0.0) * 100))
        left = int(max(0.0, float(getattr(self, "_prev_deadline", 0.0) or 0.0) - now))
        self._btn_go.setToolTip(
            f"放行比例 {pct}%：上一批第 2 趟预计 {_GUI.format_duration(self._pass1_est)}，"
            f"要到第 {_GUI.format_duration(self._prev_gate_at)} 才允许按（防误触）。"
            f"也可以等 {_GUI.format_duration(left)} 后自动开始本批 — 那一趟不记实测。")

    def announce_prev_pass2(self, text: str, sheets: int = 0, estimate_sec: float = 0.0,
                            elapsed_sec: float = 0.0, gate_ratio: float | None = None):
        """新批次要开始第 1 趟，可**上一个任务的第 2 趟可能还在出纸** → 先拦住问一句。

        为什么会有这个态（2026-11-12 用户现场）：手动双面的第 2 趟是"一次提交进 spooler
        就返回"，worker 早已结束、窗口也关了，纸还在打印机里一张张出。这时又启动一个
        任务，两批纸就在出纸槽里叠成一摞（上一批第 2 趟的尾巴 + 新任务第 1 趟），
        翻纸、页序、出纸槽计数全部串掉。

        所以窗口切成"确认态"：
          · 「已用 / 预计」显示的是**上一批第 2 趟**的时间（本批第 1 趟还没开打）；
          · 按钮变成「✔ 确定上一个任务已完成」——点了才算上一批第 2 趟打完：这一刻
            既放行本批第 1 趟，也把上一批第 2 趟的实测耗时交给速度学习
            （`pass2_watch.Pass2Watch.confirm` → `duplex_pass2_sample`）；
          · 到点（预估 + 宽限）没人按也放行：云端自动单/无人值守不能被这一步卡死，
            但那一趟**不记**实测（没人看见纸，那个数字不可信）；
          · 确认按钮也走**放行比例**（2026-11-23 用户要求，见 `_prev2_confirm_gate`）：
            不到「预估 × 比例」按钮禁用，防误触（按太早点下去会把还在出纸的那批当成
            打完了，本批第 1 趟紧跟着压纸，两批叠成一摞）。
        """
        self._timer.stop()
        self._pass1_timer.stop()
        self._close_timer.stop()
        self._apply_batch_params(sheets, estimate_sec, gate_ratio, 0.0)
        self._prev_base = max(0.0, float(elapsed_sec or 0.0))
        self._prev_t0.start()
        self._prev_deadline = max(0.0, float(self._pass1_est) + _GUI.pass2_watch.GRACE_SEC)
        self._prev_gate_at = self._prev2_confirm_gate()      # 必须排在 _prev_deadline 之后
        self._mode = "prev2"
        self._flip_text = text
        self._flip_timeout = 0
        self._status.setText("⏳ 上一个打印任务的第 2 趟可能正在进行中…")
        self._detail.setText(text)
        self._btn_go.setText("✔ 确定上一个任务已完成")
        self._prev2_refresh_gate()          # 放行比例没到就禁用（窗口一出现就该是灰的）
        self._btn_skip.setText("⏭ 跳过本任务")
        self._btn_skip.setEnabled(True)
        self._pass1_tick()
        self._pass1_timer.start(500)

    def set_speed_hint(self, text: str):
        """预估依据（"启动 ≈8s + 每张 ≈3.5s · 基于最近 N 次实测"）——鼠标悬停/小字显示。

        原文留一份（`_speed_hint`）：闸门期间的提示要在这句后面**追加**一句"为什么还不能翻"，
        到点后再还原，别把预估依据冲掉。"""
        self._speed_hint = text or ""
        self._pass1_hint.setText(self._speed_hint)
        self._pass1.setToolTip(self._speed_hint)

    def _flip_gate_for_now(self) -> float:
        """本批的"继续打第 2 趟"放行时刻（0 = 不设闸门）。

        与 `set_flippable` 走同一条公式（`flip_gate_at`），差别只在钳制用的超时值：
        信号还没到时 `_flip_timeout` 是 0，就按 worker 的默认等待上限钳；
        闸门绝不能把操作员拖到 worker 的「等翻纸」超时之后（超时按"半成品失败"收尾、纸白打）。
        """
        gate = self.flip_gate_at(getattr(self, "_pass1_est", 0.0),
                                 getattr(self, "_gate_ratio", None),
                                 getattr(self, "_gate_extra", 0.0))
        if gate > 0:
            cap = float(self._flip_timeout or self.FLIP_WAIT_DEFAULT_SEC)
            gate = min(gate, cap)
        return gate

    # ── 第 2 趟按钮的「放行比例」锁（2026-11-25 用户现场：确认完上一批后误触）──

    def _pass2_gate_at(self) -> float:
        """本批第 2 趟按钮的**生效**放行时刻（已钳进 worker 的等翻纸超时之内；0 = 不锁）。

        为什么必须钳：`_flip_gate_at` 是"预估 × 比例 + 翻页准备"，大活（几百张）算出来会
        超过 worker 的 10 分钟等待上限 —— 那时 worker 已经按「跳过」判半成品（纸白打），
        按钮才刚亮。宁可提前 30 秒松手：超时前的最后半分钟操作员点下去仍然算数。
        """
        gate = float(getattr(self, "_flip_gate_at", 0.0) or 0.0)
        if gate <= 0:
            return 0.0
        cap = float(self._flip_timeout or self.FLIP_WAIT_DEFAULT_SEC) - 30.0
        if cap > 0:
            gate = min(gate, cap)
        return gate

    def _pass2_gate_wait(self) -> float:
        """「▶ 继续打第 2 趟」距离放行还差几秒（<=0 = 已放行 / 本态不设锁）。

        只对 pass1 / flip / flip_gate 三个态生效：waiting（本批还没送纸）、prev2（显示的是
        **上一批**的计时）、remedy（补救，纸几小时前就打完了）、pass2/done（已经翻过去了）
        一概不锁。闸门时刻由 `announce()` 用 `flip_gate_at()` 算好存进 `_flip_gate_at`。
        """
        if self._mode not in ("pass1", "flip", "flip_gate"):
            return 0.0
        gate = self._pass2_gate_at()
        if gate <= 0:
            return 0.0
        return max(0.0, gate - self._pass1_seen())

    def _refresh_pass2_gate(self) -> None:
        """按放行比例开/关第 2 趟按钮 + 写「还要多久」提示 —— **到点只放开按钮**。

        2026-11-25 用户口径：没到放行时刻（本机 60%）按钮不许是亮的，否则上一批刚确认完、
        手还停在那个位置上，一下就把本批第 2 趟发出去了。到点后按钮变可点，但仍然要操作员
        自己按 —— 绝不在这里 emit continue_requested。
        """
        if self._mode not in ("pass1", "flip", "flip_gate"):
            return
        wait = self._pass2_gate_wait()
        want = wait <= 0
        if self._btn_go.isEnabled() != want:
            self._btn_go.setEnabled(want)
        if want:
            self._btn_go.setToolTip("")
        else:
            pct = int(round(float(getattr(self, "_gate_ratio", self.FLIP_GATE_RATIO) or 0.0) * 100))
            gate = self._pass2_gate_at()
            self._btn_go.setToolTip(
                f"放行比例 {pct}%：第 1 趟预计 {_GUI.format_duration(self._pass1_est)}，"
                f"要到第 {_GUI.format_duration(gate)} 才允许按（上一批的纸可能还没出完，防误触）。"
                "到点也只放开按钮，第 2 趟仍要你自己点。")
        self._render_pass2_countdown(wait)

    def _render_pass2_countdown(self, wait: float | None = None) -> None:
        """第 2 趟按钮下面那行提示：锁着写锁、放开后写翻纸超时（两个定时器共用一处）。

        ⚠ 必须由这里统一渲染：`_tick()`（1 秒的翻纸超时）和 `_pass1_tick()`（0.5 秒的
        第 1 趟计时）都会写这一行，各写各的就会互相冲掉（现场看到"提示一闪一闪"）。
        """
        if wait is None:
            wait = self._pass2_gate_wait()
        if wait > 0:
            pct = int(round(float(getattr(self, "_gate_ratio", self.FLIP_GATE_RATIO) or 0.0) * 100))
            self._countdown.setText(
                f"🔒 放行比例 {pct}%：还要 {_GUI.format_duration(int(wait + 0.999))} 才允许按"
                "「继续打第 2 趟」（第 1 趟还在出纸，防误触）")
            self._countdown.setStyleSheet("color: #e67e22;")
            return
        if self._mode == "flip":
            self._countdown.setText(
                f"⏳ 还有 {self._left // 60} 分 {self._left % 60} 秒（超时按跳过处理）")
            return
        self._countdown.setText("")

    def set_flippable(self, text: str, timeout_sec: int):
        """worker 报告"第 1 趟的数据全送进打印队列了" —— 起跑"10 分钟无人确认=跳过"倒计时。

        ★ 这个回报**既不是放行的必要条件，也不是充分条件**（2026-11-11 口径）：按钮能不能
        按只由 `announce()` 算好的放行比例决定（2026-11-25），第 1 趟何时结束由操作员点
        「继续」决定；回报到了只负责把倒计时起跑（也补一句"数据已全部送出"的措辞）。
        守卫：`flip`（已可翻）/`pass2`（已点继续）/`skipped`/`done` 一律不改状态 ——
        否则迟到的回报会把「③ 正在打印第 2 趟」拉回可翻纸，重复 emit continue_requested
        （第 2 趟会被打两遍）。
        """
        if self._mode in ("remedy", "remedy_pass2"):
            # 补救：按钮在 begin_remedy() 那一刻就已可点，这里只把 worker 的正式就位说明铺上去。
            # 绝不能走 _open_flip_gate() —— 那套文案是「② 第 1 趟的数据已全部送进打印队列」，
            # 而补救时第 1 趟是几小时前打的，写出来只会误导（2026-11-17 现场）。
            self._flip_text = text
            self._detail.setText(text)
            try:
                self._flip_timeout = max(1, int(timeout_sec))
            except (TypeError, ValueError):
                pass
            return
        # idle/waiting 只是"兜底入口"（正常流程 announce 先到）；pass2/skipped/done 一律拒绝，
        # 否则迟到的回报会把已经打完第 2 趟的窗口拉回可翻纸。
        if self._mode not in ("idle", "waiting", "pass1", "flip_gate", "flip"):
            return
        self._flip_text = text
        self._flip_timeout = max(1, int(timeout_sec))
        self._flip_reported = True
        if self._mode == "flip":
            # 时间闸门已经放行了：只补上真实超时值（若默认 600 还一动不动），不改状态/不重开
            if self._left >= self.FLIP_WAIT_DEFAULT_SEC - 1:
                self._left = max(1, int(self._flip_timeout))
            return
        # 2026-11-11 起没有"闸门"这一态了：worker 说"第 1 趟的数据全送进打印队列了"，
        # 这里只把"10 分钟无人确认 ⇒ 按跳过处理"的倒计时起跑；按钮的可点与否只看
        # `announce()` 按放行比例算好的闸门（2026-11-25），第 1 趟何时结束仍由操作员点击决定。
        self._open_flip_gate()

    def _open_flip_gate(self):
        """允许翻纸：起跑翻纸确认倒计时（10 分钟无人确认 ⇒ 按跳过处理）。

        ⚠ 这里**不冻结第 1 趟计时**：第 1 趟什么时候算结束 = 操作员点「继续」那一刻
        （2026-11-11 口径），冻结在 `_on_go` 里做（用 `_freeze_pass1_at_gate`）。
        2026-11-15 起冻结值就是终值：worker 的实测只做括号标注，不再覆盖它。
        """
        # ⚠ 这里**不清 `_flip_gate_at`**（2026-11-25）：那个闸门是 `announce()` 按放行比例
        #   算好的，本轮它管的是"第 2 趟按钮什么时候允许按"；回报到了只起跑超时倒计时。
        # ⚠ 计时**不在这里冻结**：第 1 趟什么时候算结束 = 操作员点「继续」那一刻
        #   （2026-11-11 口径）。冻结交给 `_on_go`（用 `_freeze_pass1_at_gate`），
        #   冻结值即终值（2026-11-15），worker 实测只在括号里标注。
        self._status.setText(
            "② 第 1 趟的数据已全部送进打印队列 —— 请确认纸已出齐、翻纸，"
            "然后点「继续打第 2 趟」")
        if self._speed_hint:
            self._pass1_hint.setText(
                f"{self._speed_hint}\n（这台打印机只回报「开始打印」、不回报「打完」："
                "纸出齐没出齐由你看；按钮要到放行比例才解锁，锁着时点不动）")
        self._btn_go.setText("▶ 继续打第 2 趟")
        self._mode = "flip"
        self._detail.setText(self._flip_text)
        self._refresh_pass2_gate()      # 没到放行比例仍然是灰的（2026-11-25）
        self._left = max(1, int(self._flip_timeout or self.FLIP_WAIT_DEFAULT_SEC))
        self._tick()
        self._timer.start(1000)
        # 操作员可能在按钮亮起来之前就把窗关了/最小化了；这里自己通知主窗把窗立起来
        # （不依赖 worker 的 flip_required —— 2026-11-11 起按钮不等那个回报）。
        self.flip_gate_opened.emit()

    def finish(self, text: str = ""):
        """批次结束：收起窗口（稍候自动关，避免一直盖在屏幕上）。"""
        # 2026-11-12：上一个批次的 `duplex_finished` 是跨线程排队来的，可能晚一步才到 ——
        # 那时窗口已经被下一个批次的「等上一批第 2 趟」确认态接管了。这时如果照常按
        # done 收起并 1.5 秒后自动关闭，操作员根本没机会按「确定上一个任务已完成」。
        if self._mode in ("prev2", "prev2_confirmed"):
            return
        self._timer.stop()
        if self._pass1_timer.isActive() and not self._pass1_done:
            self._pass1_freeze()      # 异常路径（第 1 趟失败/取消）也要留下最终用时
        self._pass1_timer.stop()
        self._mode = "done"
        self._status.setText(text or "手动双面批次已结束")
        self._countdown.setText("")
        self._flip_gate_at = 0.0
        self._btn_go.setEnabled(False)
        self._btn_skip.setText("关闭")
        self._btn_skip.setEnabled(True)
        self._close_timer.start(1500)

    def finish_prev2(self, text: str = ""):
        """「等上一批第 2 趟」的确认态收尾（2026-11-22）：闸门放行后把窗收掉。

        为什么不能直接 `finish()`：`finish()` 在 prev2 / prev2_confirmed 会早退（那是为了
        防"上一批迟到的 duplex_finished 把确认窗关掉"），而这里恰恰是**确认之后**要收窗。
        只认确认态：若下一个批次的 `announce()` 已经接管（mode 变成 pass1/flip），这里
        一个键都不碰 —— 那是新批次自己的窗口，不能替它收。
        """
        if self._mode not in ("prev2", "prev2_confirmed"):
            return
        self._mode = "done"
        self.finish(text or "✔ 上一个任务已确认完成，本批开始打印")

    # ── 补救（半成品补打 / 整单重打）态（2026-11-17）──
    #
    # 现场两个症状：① 补救窗的计时器一直不动（永远 00:00）；② 补救结束后窗不肯收，
    # 下一轮补救被「另一个补救补打还在跑」永久挡住。根因两条：
    #   ① 补救只调 set_flippable()，从不走 announce() —— announce() 里才有起表那一行
    #      （_t0.restart + _pass1_timer.start），所以计时器压根没跑；
    #   ② 补救跑完没人调 finish()，窗口永远停在 pass2 态（按钮全灰）；而下一轮补救的
    #      set_flippable() 又被"态势守卫"挡掉（mode 不是 idle/waiting/pass1/flip）⇒
    #      界面永远不出现，那一轮 worker 干等到 10 分钟超时，期间所有补救都被忙判据挡住。
    # 修法：补救自己一套状态 remedy（等纸就位）→ remedy_pass2（正在补打），计时只记
    # 「本次补打送印已用」，收尾一律走 finish_remedy()（一定把状态放回 done）。

    def begin_remedy(self, text: str, what: str = "补打第 2 趟", sheets: int = 0,
                     estimate_sec: float = 0.0, timeout_sec: int = 0):
        """补救起手式：不管窗口上一轮停在什么状态，一律强制切到「等纸就位」。

        必须由主线程在补救 worker 启动**之前**调用：worker 的 flip_required 一到，
        set_flippable() 才认得出这是补救（见那里的 remedy 分支），否则又回到"界面不出现"。
        """
        self._timer.stop()
        self._pass1_timer.stop()
        self._close_timer.stop()
        self._apply_batch_params(sheets, estimate_sec, None, 0.0)
        self._remedy_what = str(what or "补打第 2 趟")
        self._remedy_t0.invalidate()
        self._mode = "remedy"
        self._flip_text = text
        try:
            self._flip_timeout = max(1, int(timeout_sec or self.FLIP_WAIT_DEFAULT_SEC))
        except (TypeError, ValueError):
            self._flip_timeout = self.FLIP_WAIT_DEFAULT_SEC
        self._status.setText(
            f"① {self._remedy_what}：按下面说明把纸放好，然后点「▶ 开始{self._remedy_what}」")
        self._detail.setText(text)
        self._countdown.setText("")
        self._pass1.setText("")          # 还没送纸，不给秒数（也不给颜色）
        self._pass1.setStyleSheet("")
        self._btn_go.setText(f"▶ 开始{self._remedy_what}")
        self._btn_go.setEnabled(True)    # 补救没有第 1 趟要等：纸早就打完了，按钮直接可点
        self._btn_skip.setText("⏭ 取消本次补打")
        self._btn_skip.setEnabled(True)

    def _remedy_elapsed(self) -> float:
        """本轮补打真正送印到现在的秒数（还没开始送纸时是 0）。"""
        if not self._remedy_t0.isValid():
            return 0.0
        return max(0.0, self._remedy_t0.elapsed() / 1000.0)

    def _remedy_tick(self):
        """补打计时刷新：只记「点开始 → 现在」的送印耗时，别再拿"第 1 趟"的名义写。"""
        if self._mode != "remedy_pass2" or not self._remedy_t0.isValid():
            return
        self._pass1.setText(
            f"⏱ {self._remedy_what}已用 {_GUI.format_duration(self._remedy_elapsed())}")
        self._pass1.setStyleSheet(f"color: {self.PASS1_GREEN};")

    def finish_remedy(self, text: str = ""):
        """补救收尾：停表 + 写结果 + 稍候自动关窗，**并且一定把状态放回 done**。

        这一步是第二个症状的正解：窗口不回到 done，下一轮补救的 set_flippable() 就被
        态势守卫挡掉、界面永远不出现（操作员只看到"卡住了"）。
        """
        self._timer.stop()
        self._pass1_timer.stop()
        started = self._remedy_t0.isValid()      # 本轮到底有没有真的送过纸
        elapsed = self._remedy_elapsed()
        self._remedy_t0.invalidate()
        self._mode = "done"
        self._status.setText(text or f"{self._remedy_what or '补救'}已结束")
        if started:
            self._pass1.setText(
                f"⏱ {self._remedy_what or '补救'}用时 {_GUI.format_duration(elapsed)}")
            self._pass1.setStyleSheet(f"color: {self.PASS1_GREEN};")
        else:
            self._pass1.setText("")
        self._countdown.setText("")
        self._flip_gate_at = 0.0
        self._btn_go.setText("▶ 继续打第 2 趟")
        self._btn_go.setEnabled(False)
        self._btn_skip.setText("关闭")
        self._btn_skip.setEnabled(True)
        self._close_timer.start(1500)

    def _tick(self):
        if self._mode != "flip":
            return
        self._left -= 1
        if self._left <= 0:
            self._timer.stop()
            self._countdown.setText("⏳ 长时间无人确认 → 按「跳过本任务」处理")
            self._on_skip()
            return
        # 2026-11-25：翻纸超时那一行也走统一渲染 —— 没到放行比例时按钮是锁着的，
        # 这一行要写"还要多久才解锁"，不能在这里直接把 10 分钟倒计时铺上去。
        self._render_pass2_countdown()

    def _on_go(self):
        if self._mode == "prev2":
            # 这一按**不是**"第 1 趟打完了"，而是"上一个任务的第 2 趟确实出完纸了"
            # （2026-11-12）：本批第 1 趟由 worker 收到确认后自己发起。绝不能再 emit
            # continue_requested —— 那会让 worker 以为翻纸了、直接去打上一批的第 2 趟。
            # 放行比例守卫（2026-11-23，防误触）：按钮此时本来就是禁用态，这里再挡一道，
            # 是为了挡住程序化点击/键盘（以及将来谁把按钮改回常亮时不会静默失效）。
            if self._prev2_gate_wait() > 0:
                self._prev2_refresh_gate()
                self._pass1_tick()
                return
            self._pass1_timer.stop()
            self._prev_t0.invalidate()
            self._mode = "prev2_confirmed"
            self._prev2_confirmed_at = time.monotonic()
            self._status.setText("▶ 已确认上一个任务的第 2 趟打完了 —— 本批马上开始第 1 趟…")
            self._countdown.setText("")
            self._btn_go.setText("✔ 已确认，正在开始…")
            self._btn_go.setEnabled(False)
            self._btn_skip.setEnabled(False)
            self.prev_pass2_confirmed.emit()
            return
        if self._mode == "remedy":
            # 补救开打：点击这一刻才真的往打印机送纸（纸已就位）⇒ 补打计时从 0 起跑。
            # 补救没有"本批第 1 趟"，所以上面那套 _freeze_pass1_at_gate 一概不碰。
            self._mode = "remedy_pass2"
            self._status.setText(f"③ 正在{self._remedy_what}…（请勿再动纸叠）")
            self._countdown.setText("")
            self._btn_go.setText("打印中…")
            self._btn_go.setEnabled(False)
            self._btn_skip.setEnabled(False)
            self._pass1_done = False
            self._remedy_t0.start()
            self._remedy_tick()
            self._pass1_timer.start(500)
            self.continue_requested.emit()
            return
        # 「第 1 趟结束」的判据就是这一次点击（2026-11-11 用户口径）——所以 pass1 态
        # （第 1 趟还在送数据/纸还在出）也允许点，点了就立刻往下走第 2 趟。
        if self._mode not in ("pass1", "flip", "flip_gate"):
            return
        # 放行比例锁（2026-11-25）：没到点按钮本来就是灰的，这里再挡一道程序化点击/键盘，
        # 也挡"确认完上一批后那一下顺手点击"（那时新批的第 1 趟还没出纸）。
        if self._pass2_gate_wait() > 0:
            self._refresh_pass2_gate()
            return
        # 双击尾击保护（2026-11-22 现场）：确认「✔ 确定上一个任务已完成」之后，announce()
        # 会把同一位置的同一个按钮换成可点的「▶ 继续打第 2 趟」。操作员连点两下时，第二下
        # 落在新按钮上 ⇒ 第 1 趟还没出纸就被判"打完了"→ 第 2 趟秒发、与上一批的纸串在一起。
        # 确认后极短时间里（0.8s）来的点击一律当双击尾击吃掉；过了这个窗口照常可点。
        if (time.monotonic() - float(getattr(self, "_prev2_confirmed_at", 0.0))) < 0.8:
            return
        self._timer.stop()
        if not self._pass1_done:
            # 用 `_freeze_pass1_at_gate`：点击那一刻即第 1 趟终点，冻结值就是终值；
            # worker 的实测（duplex_speed_sample）只做括号标注，不再改数字（2026-11-15）。
            self._freeze_pass1_at_gate()
        self._mode = "pass2"
        self._status.setText("③ 正在打印第 2 趟…（请勿再动纸叠）")
        self._countdown.setText("")
        self._btn_go.setText("第 2 趟打印中…")
        self._btn_go.setEnabled(False)
        self._btn_skip.setEnabled(False)
        self.continue_requested.emit()

    def _on_skip(self):
        if self._mode == "skipped":
            return
        if self._mode == "done":      # 结束态下这个按钮就是"关闭"
            self.close()
            return
        # 注意：**第 1 趟还没打完时点跳过也要上报**（预置答案）—— worker 走到"等翻纸"那一步时
        # 会立刻收到 False 而不必等到超时（事件在批次开始时已清空，见 _print_manual_batch）。
        self._timer.stop()
        self._mode = "skipped"
        self._status.setText("⏭ 已跳过：第 1 趟打出的纸是半成品，请人工处理")
        self._btn_go.setEnabled(False)
        self._btn_skip.setEnabled(False)
        self.skip_requested.emit()

    def showEvent(self, ev):
        # ★ 2026-11-16：窗口显示时焦点落在窗口本身，**不落在任何一个按钮**上。
        #   立窗那一刻「▶ 继续打第 2 趟」还是禁用态，若放任 Qt 自己安排焦点，它会挑中
        #   「⏭ 跳过本任务」——之后使能继续按钮也不会改回来，操作员随手空格/回车就整批跳过。
        #   见 __init__ 里那段说明。
        super().showEvent(ev)
        self.setFocus(Qt.OtherFocusReason)

    def closeEvent(self, ev):
        # 还没点「继续」就关窗 → 视为跳过（不能让关窗把第 2 趟放过去）。
        # "pass1" 也算：按钮到放行比例就解锁（第 1 趟可能还在出纸），关窗同样是一次明确的
        # "我不打第 2 趟了"表态，必须记跳过（否则 worker 会一直等到 10 分钟超时）。
        # ⚠ "prev2"（等上一个任务第 2 趟出完）**不算跳过**：这时本批一个字节都还没送进
        #   打印机，关窗只表示"别再问我了"。worker 仍按到期（预估 + 宽限）自动放行，
        #   绝不能因为关个窗口就把一整批纸判成失败/半成品。
        # "remedy"（补救等你把纸放回纸盘 2）同样算取消：关窗 = 我不补了，worker 收到 False
        # 立刻收手、记录保留。"remedy_pass2" 不算 —— 那时纸已经在印，关窗只是收窗口
        # （与 "pass2" 同一口径，绝不因为收窗把正在印的补救判掉）。
        if self._mode in ("pass1", "flip", "flip_gate", "remedy"):
            self._on_skip()
        super().closeEvent(ev)


class PrevOrderDialog(QDialog):
    """「上一单还在出纸，确定要开始下一单吗？」（2026-12-01，Phase 4）。

    为什么需要它
    ------------
    自动双面机型上，一单的 PDF 提交进 spooler 就"完成"了，可纸还在机器里一张张往外走。
    这时把下一单发进去，驱动会当成**同一个作业接着打**：纸从中间开始吐、两份内容混在一摞，
    页序、出纸槽计数、订单归属全乱（现场叫"串页"）。

    两条出路
    --------
    - 「✔ 确定上一单已完成」：操作员看过出纸槽 = 上一单真的出完了 ⇒ 这笔耗时可信，
      写进本机速度样本（`Pass2Watch.confirm()` 返回的 seconds 只认第一次）。
    - 「⏭ 跳过本批」：本单先不打（一个字节都还没送进打印机，不产生半成品纸）。

    **到点自动放行**（`Pass2Watch` 的窗口 = 预估 + 宽限）：无人值守的云端单不能被这一步
    卡死；但到点放行**不记样本** —— 没人看见纸，那不是真实出纸时间。

    ⚠ 硬规矩 12：这里**不许**出现「▶ 继续打第 2 趟」那种按钮，第 2 趟只认手动翻纸窗。
    """

    def __init__(self, parent=None, snapshot: dict | None = None,
                 auto_duplex: bool = True):
        super().__init__(parent)
        snap = dict(snapshot or {})
        self.setWindowTitle("上一单还在出纸")
        lock_resize(self)
        self.setMinimumWidth(460)
        self._sheets = int(snap.get("sheets", 0) or 0)
        self._estimate = float(snap.get("estimate", 0.0) or 0.0)
        self._deadline = float(snap.get("deadline", 0.0) or 0.0)
        self._remaining = max(0.0, float(snap.get("remaining", 0.0) or 0.0))
        self._mode = "ask"          # ask / confirmed / skipped / auto
        self._auto_duplex = bool(auto_duplex)

        lay = QVBoxLayout(self)
        head = QLabel("🖨 上一单可能还在出纸 —— 现在开下一单，纸会叠在一起")
        head.setWordWrap(True)
        head.setStyleSheet("font-size: 14px; font-weight: 600;")
        lay.addWidget(head)

        why = QLabel(
            (f"本机是自动双面机型：上一单（{self._sheets} 张）已经把数据交出去了，"
             f"纸还在机器里走。" if self._auto_duplex else
             f"上一单（{self._sheets} 张）的纸可能还在出。")
            + "\n现在发下一单，驱动会当成同一批接着打 —— 两份内容会在出纸槽里混成一摞，"
              "页序和计数都会乱。")
        why.setWordWrap(True)
        why.setStyleSheet("color: #8a8f98; font-size: 12px;")
        lay.addWidget(why)

        self._count = QLabel()
        self._count.setAlignment(Qt.AlignCenter)
        self._count.setStyleSheet("font-size: 30px; font-weight: 700; color: #d68910;")
        lay.addWidget(self._count)

        self._hint = QLabel(
            "看一眼出纸槽：上一单的纸都出齐了就点「✔ 确定上一单已完成」，"
            "这一单才开始发。到点会自动放行（但那次不算实测样本）。")
        self._hint.setWordWrap(True)
        self._hint.setStyleSheet("color: #8a8f98; font-size: 11px;")
        lay.addWidget(self._hint)

        row = QHBoxLayout()
        self._btn_ok = QPushButton("✔ 确定上一单已完成")
        self._btn_ok.clicked.connect(self._on_confirm)
        self._btn_skip = QPushButton("⏭ 跳过本批")
        self._btn_skip.clicked.connect(self._on_skip)
        for _b in (self._btn_ok, self._btn_skip):
            # 与翻纸窗同一口径：不许回车/空格替操作员做决定（硬规矩 12 的精神）
            _b.setAutoDefault(False)
            _b.setDefault(False)
        row.addStretch(1)
        row.addWidget(self._btn_ok)
        row.addWidget(self._btn_skip)
        lay.addLayout(row)
        self.setFocusPolicy(Qt.StrongFocus)

        self._timer = _GUI.QTimer(self)
        self._timer.setInterval(200)
        self._timer.timeout.connect(self._tick)
        self._refresh()

    # ── 倒计时 ──────────────────────────────────────────────────────────
    def _mmss(self, sec: float) -> str:
        s = int(max(0.0, float(sec)))
        return f"{s // 60:02d}:{s % 60:02d}"

    def _refresh(self):
        self._count.setText(f"剩余 {self._mmss(self._remaining)}")

    def _tick(self):
        self._remaining = max(0.0, self._remaining - self._timer.interval() / 1000.0)
        self._refresh()
        if self._remaining <= 0:
            self._mode = "auto"
            self._timer.stop()
            self.accept()

    def exec(self) -> int:
        self._timer.start()
        return super().exec()

    def showEvent(self, ev):
        super().showEvent(ev)
        self.setFocus(Qt.OtherFocusReason)

    def closeEvent(self, ev):
        # 关窗 = 「我不等了，但也没确认」：按跳过处理（本单不打，绝不静默发车）
        if self._mode == "ask":
            self._mode = "skipped"
        super().closeEvent(ev)

    # ── 按钮 ────────────────────────────────────────────────────────────
    def _on_confirm(self):
        self._mode = "confirmed"
        self._timer.stop()
        self.accept()

    def _on_skip(self):
        self._mode = "skipped"
        self._timer.stop()
        self.reject()

    @property
    def outcome(self) -> str:
        return self._mode


class _MsgBoxAboveFlipWindow(QObject):
    """翻纸常驻窗可见期间，让 QMessageBox **真的画出来**（2026-10-25 现场 bug）。

    现场：LaserJet 1020 上「跳过本任务」之后，批次失败的「打印完成（有错误）」提示框是一个
    **纯白空窗口** —— 标题栏正常（深色、带 HN 图标），内容区全白，没有文字、没有 OK 按钮。
    操作员只能盲点关闭，看不到「成功 0 / 失败 1、纸是半成品」这些关键信息。

    复现与根因（本机真显示器上稳定复现三次）：翻纸窗是 `Qt.WindowStaysOnTopHint` 常驻窗
    （批次一开始就立在最前），而提示框（QMessageBox，父子关系挂在主窗口下）是在它**完全遮住**
    的位置被创建的 ⇒ Win32 层的首次 paint 从未发生；1.5 秒后翻纸窗自动关闭、提示框露出来时，
    DWM 里仍是一片空白，之后 `repaint()` 也不会恢复（Qt 的 backing store 其实有内容 ——
    `grab()` 能拿到完整文字与按钮，屏幕就是不画）。
    对照组：① 把提示框自己也设成置顶 → 正常；② 先收起翻纸窗再弹 → 正常；③ 翻纸窗不可见时
    弹 → 正常。所以只要**创建/显示那一刻不被完全遮挡**就不会白。

    修法（本类）：应用级事件过滤器 —— 翻纸窗可见期间，任何 QMessageBox 显示时补一个置顶标志
    （它本来就是模态框，理应盖在最上面）；翻纸窗不在场时什么都不做（零回归，也不影响正常
    提示框的层级）。实测：同一个「打印完成（有错误）」框在翻纸窗还开着时也能正常显示文字与
    按钮，翻纸窗随后自动关闭，提示框留在最前等操作员点确定。
    """

    def __init__(self, owner: "MainWindow"):
        super().__init__(owner)
        self._owner = owner

    def eventFilter(self, obj, ev):       # noqa: N802（Qt 命名）
        try:
            if ev.type() == QEvent.Show and isinstance(obj, _GUI.QMessageBox):
                _top = [getattr(self._owner, _a, None)
                        for _a in ("_duplex_dialog", "_split_dialog")]
                _top_visible = any(_d is not None and _d is not obj and _d.isVisible()
                                   for _d in _top)
                if (_top_visible
                        and not (obj.windowFlags() & Qt.WindowStaysOnTopHint)):
                    wh = obj.windowHandle()
                    if wh is not None:
                        # 在 Show 事件里改的是**平台窗口**的标志（不重排 Qt 控件、不重新 show，
                        # 不会把键盘焦点从消息框上抢走）
                        wh.setFlag(Qt.WindowStaysOnTopHint, True)
                        _GUI.logger.debug("常驻提示窗可见：提示框补置顶标志（避免被完全遮挡后画不出来）")
        except Exception as e:      # 纯显示兜底：绝不能因为这里异常让消息框弹不出来
            _GUI.logger.debug(f"提示框置顶守卫失败（忽略）: {e}")
        return False


_EXPORT_NAMES = (
    "ManualDuplexDialog",
    "PrevOrderDialog",
    "_MsgBoxAboveFlipWindow",
)
