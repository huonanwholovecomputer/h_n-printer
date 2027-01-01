# -*- coding: utf-8 -*-
"""设置对话框：双面能力 / 打印速度 / 默认任务参数 / 打印缩放 / 空白页率拆单 / 大作业分块守卫。

2026-12-22 单文件巨石拆分：自 gui.py 纯搬运。对外类名 / 行为不变。
依赖解析：gui.py 自定义的模块级名字 / 本地模块导入 / 测试会 monkeypatch 的名字通过 ``_GUI.<name>``
在调用时动态读取，保证测试 monkeypatch 与运行时重赋值语义等价；标准库与 PySide6 常规控件按需直接 import。
"""
from __future__ import annotations

from datetime import datetime
from PySide6.QtCore import Signal
from PySide6.QtWidgets import QVBoxLayout, QHBoxLayout, QGroupBox, QLabel, QLineEdit, QComboBox, QDoubleSpinBox, QSpinBox, QPushButton, QDialog, QFormLayout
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

class PrinterDuplexCapabilityDialog(QDialog):
    """选项 → 打印机双面能力…：给**当前打印队列**盖一个三态能力章 + 手动双面参数。

    参数默认值是 HP LaserJet 1020 的实机校准结论（first=odd / 逆序 / 180° 补偿），
    换机型照抄会错 —— 对话框里写明了这一点，并要求填"校准人"留痕。
    """

    def __init__(self, printer_name: str, profile: _GUI.PrinterProfile | None = None,
                 verified_by: str = "", parent=None):
        super().__init__(parent)
        self._printer_name = printer_name or "(系统默认打印机)"
        prof = profile or _GUI.PrinterProfile()
        self.setWindowTitle("打印机双面能力")
        lock_resize(self)
        self.setMinimumWidth(620)

        lay = QVBoxLayout(self)

        head = QLabel(f"当前打印队列：<b>{self._printer_name}</b>")
        lay.addWidget(head)

        info = QLabel(
            "「未确认」时程序把双面请求<b>交给驱动</b>：若本机没有自动双面器"
            "（HP LaserJet 1018 / 1020 / 1022 属这类，<b>驱动会虚报支持</b>），"
            "实际走的是驱动自带的「双面打印说明」向导 —— 偶数页先打、提示翻纸、再打奇数页，"
            "且<b>可能先吐一张空白页</b>（单页文件尤其明显）。<br>"
            "选「不支持自动双面」后改用程序自己的两趟控制器：全程单面、只翻一次纸、"
            "第 2 趟自动做 180° 补偿，并支持「🖐 攒批模式」。<br>"
            "⚠ 三项手动参数是 <b>HP LaserJet 1020 的实机校准值</b>，换别的机型要重做校准"
            "（<code>tools/print_duplex_calibration.py \"队列名\" --save</code>），别照抄。")
        info.setWordWrap(True)
        lay.addWidget(info)

        cap_row = QHBoxLayout()
        cap_row.addWidget(QLabel("双面能力："))
        self._cap = QComboBox()
        _GUI._disable_combo_wheel(self._cap)
        self._cap.addItems(_GUI._CAP_ITEMS)
        self._cap.setCurrentIndex({None: 0, False: 1, True: 2}.get(
            prof.auto_duplex if isinstance(prof.auto_duplex, bool) else None, 0))
        self._cap.currentIndexChanged.connect(lambda _i: self._sync_enabled())
        cap_row.addWidget(self._cap, 1)
        lay.addLayout(cap_row)

        self._grp = QGroupBox("手动双面参数（仅「不支持自动双面」时生效）")
        gl = QVBoxLayout(self._grp)

        first_row = QHBoxLayout()
        first_row.addWidget(QLabel("第 1 趟："))
        self._first = QComboBox()
        _GUI._disable_combo_wheel(self._first)
        self._first.addItems(_GUI._FIRST_ITEMS)
        self._first.setCurrentIndex(1 if str(prof.first).lower() == "even" else 0)
        first_row.addWidget(self._first, 1)
        gl.addLayout(first_row)

        second_row = QHBoxLayout()
        second_row.addWidget(QLabel("第 2 趟顺序："))
        self._reverse = QComboBox()
        _GUI._disable_combo_wheel(self._reverse)
        self._reverse.addItems(["逆序（整叠原样搬回纸盘）", "正序（第 2 趟自己重排）"])
        self._reverse.setCurrentIndex(0 if prof.reverse_second else 1)
        second_row.addWidget(self._reverse, 1)
        gl.addLayout(second_row)

        self._rotate = _GUI.ThemedCheckBox("第 2 趟内容旋转 180°（补偿纸路径翻转，实测 HP 1020 需要）")
        self._rotate.setChecked(bool(prof.second_rotate_180))
        gl.addWidget(self._rotate)

        by_row = QHBoxLayout()
        by_row.addWidget(QLabel("校准人："))
        self._by = QLineEdit(prof.verified_by or verified_by or "")
        self._by.setPlaceholderText("谁做的实机校准（留痕用）")
        by_row.addWidget(self._by, 1)
        gl.addLayout(by_row)

        lay.addWidget(self._grp)

        self._cur = QLabel("")
        self._cur.setStyleSheet("font-size: 11px;")
        self._cur.setWordWrap(True)
        lay.addWidget(self._cur)
        self._show_current(prof)

        btns = QHBoxLayout()
        btns.addStretch(1)
        ok = QPushButton("保存")
        ok.clicked.connect(self.accept)
        cancel = QPushButton("取消")
        cancel.clicked.connect(self.reject)
        btns.addWidget(ok)
        btns.addWidget(cancel)
        lay.addLayout(btns)

        self._sync_enabled()

    def _sync_enabled(self):
        manual = self._cap.currentIndex() == 1
        self._grp.setEnabled(manual)
        self._by.setEnabled(self._cap.currentIndex() != 0)

    def _show_current(self, prof: _GUI.PrinterProfile):
        self._cur.setText(f"当前档案：{prof.summary()}")

    def values(self) -> dict:
        """对话框 → update_profile 的字段（未确认 = 清掉人工结论，回到驱动双面旧行为）。"""
        idx = self._cap.currentIndex()
        if idx == 0:
            return {"auto_duplex": None, "capability_source": "", "manual_duplex": False,
                    "verified_at": "", "verified_by": "", "note": "人工改回「未确认」"}
        manual = (idx == 1)
        by = self._by.text().strip()
        return {
            "auto_duplex": not manual,
            "capability_source": "manual",
            "manual_duplex": manual,
            "first": "even" if self._first.currentIndex() == 1 else "odd",
            "reverse_second": self._reverse.currentIndex() == 0,
            "second_rotate_180": bool(self._rotate.isChecked()),
            "verified_at": datetime.now().strftime("%Y-%m-%d %H:%M:%S"),
            "verified_by": by,
            "note": ("人工盖章：不支持自动双面，双面由程序分两趟 + 人工翻纸"
                     if manual else "人工盖章：支持自动双面（驱动一次成型）"),
        }


class PrintSpeedDialog(QDialog):
    """选项 → 打印速度…：**一个窗口装下所有与"第 1 趟耗时/翻纸放行"有关的设置**。

    2026-10-20 用户要求：
      ① 放行口径从「预估 − 5 秒」改成「预估 × 比例」（纸越多误差越大，固定秒数不合适）；
      ② 「启动/预热时间」机器量不出来、「人工翻页需要的时间」更是纯人工经验 ⇒ 都要能手动调；
      ③ 这些设置 + 原来的两点测速**放进同一个窗口**（入口改名「打印速度…」）。

    窗口内容：
      · 第 1 趟耗时模型：启动/预热（秒）、每张纸（秒）—— 0 = 该分量用自动学习值；
      · 完成回报门槛：放行比例（%）、人工翻页准备时间（秒）
        门槛 = 第 1 趟预估 × 比例 + 翻页准备时间
        （2026-11-25 起这两个数**又决定第 2 趟按钮何时解锁** —— 现场：确认完上一批后按钮
         立刻亮着，手还停在那个位置，顺手就把本批第 2 趟发出去了。到点只放开按钮，绝不自动发。
         另外它们仍用来判断打印机那句「打完了」可不可信：早于门槛的完成回报按假信号忽略，
         既不冻结计时也不写进学习样本。）
      · 窗口底部还有一块**只读结果区**：生效模型、自动学习值、按当前参数推算的典型张数、
        完成回报门槛、最近一次实测 —— 用户不用去翻日志就知道这些数字算出了什么。
      · 底部：打印测速（1 张 + 10 张空白页，写进速度样本）/ 恢复自动学习 / 保存 / 取消

    **能力适配（2026-11-02）**：这套参数唯一的使用者是 `ManualDuplexDialog` 的
    「第 1 趟预估 / 翻纸放行闸门」，只存在于「程序自己分两趟 + 人工翻纸」的路径上。
    机器若确认支持自动双面（`profile.auto_duplex is True`），双面由驱动一次成型、
    没有第 1 趟、也没有翻纸，这些设置**一个都不生效**（改数值、打 11 张纸测速都是空转）。
    所以窗口按能力三态改口：自动双面 ⇒ 只读说明窗（控件灰掉、保存变关闭、不写档案）；
    未确认 ⇒ 提示先去「选项 → 打印机双面能力…」盖章；人工翻纸 ⇒ 正常可调。
    """

    calibrate_requested = Signal()

    def __init__(self, parent=None, profile=None, queue_name: str = ""):
        super().__init__(parent)
        self.setWindowTitle("打印速度")
        lock_resize(self)
        self.setMinimumWidth(520)
        prof = profile or _GUI.PrinterProfile()
        self._prof = prof          # 结果区（_sync_result）要按档案里的实测样本现算
        # 能力三态：True=自动双面 / False=人工翻纸 / None=未确认
        cap = prof.auto_duplex if isinstance(prof.auto_duplex, bool) else None
        self._capability = cap
        lay = QVBoxLayout(self)

        if cap is True:
            head_txt = (f"打印队列：<b>{queue_name or '(系统默认打印机)'}</b><br>"
                        f"双面方式：{prof.summary()}")
        else:
            head_txt = (f"打印队列：<b>{queue_name or '(系统默认打印机)'}</b><br>"
                        f"当前模型：{prof.speed_summary()}")
            if cap is None:
                head_txt += f"<br>双面能力：{prof.summary()}"
        head = QLabel(head_txt)
        head.setWordWrap(True)
        lay.addWidget(head)

        # ── 能力横幅：把「这套设置对谁生效」写在最上面 ──
        if cap is True:
            banner_txt = ("本机已确认「支持自动双面」：双面由驱动一次成型 —— 没有「第 1 趟」、"
                          "也没有人工翻纸，所以下面这套设置对本机不生效"
                          "（改了不影响打印，只在这份档案切回人工翻纸机型时才用得上）。")
        elif cap is None:
            banner_txt = ("双面能力未确认：这套「第 1 趟耗时 / 翻纸放行」只对没有自动双面器、"
                          "必须人工翻纸的机型有效。若本机没有自动双面器，请先到"
                          "「选项 → 设置… → 打印机双面能力」盖章，否则双面会交给驱动程序自带的"
                          "「双面打印说明」向导。")
        else:
            banner_txt = ("本机按「人工翻纸」口径打双面（程序自己分两趟）："
                          "下面这套参数现在就生效。")
        banner = QLabel(banner_txt)
        banner.setWordWrap(True)
        banner.setStyleSheet("color: %s; font-size: 11px;"
                             % ("#7f8c8d" if cap is False else "#d68910"))
        self._banner = banner
        lay.addWidget(banner)

        # ── 下一单出纸闸门（2026-12-01，Phase 4）──
        # 单独一段、**任何机型都可调**：它跟"第 1 趟耗时模型"是两回事 —— 自动双面机型
        # 没有第 1 趟，但"上一单还在纸路上"恰恰只发生在它身上（见 _wait_prev_output_gate）。
        g0 = QGroupBox("下一单出纸闸门")
        v0 = QVBoxLayout(g0)
        self._next_gate = _GUI.ThemedCheckBox(
            "开始打印下一单之前，先确认上一单真的出完了")
        self._next_gate.setToolTip(
            "自动双面机型：上一单可能还在出纸。这时候把下一单的 PDF 发给驱动，"
            "它会当「同一个作业接着打」—— 纸从中间开始吐、序列错乱。\n"
            "开 = 每次开始打印前弹一个窗口，显示「上一单预计还要出多久」，"
            "你确认（或等倒计时归零）后才发车。\n"
            "人工翻纸机型本来就得操作员自己搬纸，闸门意义不大，可关。")
        self._next_gate.setChecked(bool(getattr(prof, "next_order_gate", False)))
        v0.addWidget(self._next_gate)
        self._gate_hint = QLabel("")
        self._gate_hint.setWordWrap(True)
        self._gate_hint.setStyleSheet("color: #7f8c8d; font-size: 11px;")
        v0.addWidget(self._gate_hint)
        lay.addWidget(g0)
        self._g_next_gate = g0
        if cap is True:
            # 自动双面机型：闸门**强制开**，开关置灰（关掉也照样拦，见 PrinterProfile.gate_effective）
            self._next_gate.setChecked(True)
            self._next_gate.setEnabled(False)
            self._gate_hint.setText(
                "本机已确认「支持自动双面」：闸门对本机「强制生效」（开关不可关）——"
                "这类机器上一单没出完时最容易把纸喂给同一作业。")
        elif cap is None:
            self._gate_hint.setText(
                "双面能力还没确认；先按当前开关走。自动双面机型会强制打开这道闸门。")
        else:
            self._gate_hint.setText(
                "本机按人工翻纸口径打印：操作员本来就得搬纸，闸门默认关掉即可。")

        # ── 第 1 趟耗时模型 ──
        g1 = QGroupBox("第 1 趟耗时模型（0 = 该分量仍用自动学习值）")
        f1 = QFormLayout(g1)
        self._a = QDoubleSpinBox()
        _GUI._disable_spin_wheel(self._a)
        self._a.setRange(0.0, 600.0)
        self._a.setDecimals(1)
        self._a.setSingleStep(0.5)
        self._a.setSuffix(" 秒")
        self._a.setValue(float(prof.speed_manual_a or 0.0))
        self._a.setToolTip("打印机从收到任务到第一张纸出来（含唤醒/预热）。"
                           "驱动量不准时（只回报「开始打印」）就手填，比如这台机器约 13 秒。")
        f1.addRow("启动 / 预热：", self._a)
        self._b = QDoubleSpinBox()
        _GUI._disable_spin_wheel(self._b)
        self._b.setRange(0.0, 600.0)
        self._b.setDecimals(2)
        self._b.setSingleStep(0.1)
        self._b.setSuffix(" 秒 / 张")
        self._b.setValue(float(prof.speed_manual_b or 0.0))
        self._b.setToolTip("第一张之后的每张纸走纸 + 成像耗时。"
                           "留 0 用实测拟合值；只有一种页数的样本时会退回默认斜率。")
        f1.addRow("每张纸：", self._b)
        lay.addWidget(g1)

        # ── 翻纸放行 ──
        g2 = QGroupBox("完成回报门槛（判断打印机那句「打完了」可不可信）")
        f2 = QFormLayout(g2)
        self._ratio = QSpinBox()
        _GUI._disable_spin_wheel(self._ratio)
        self._ratio.setRange(0, 100)
        self._ratio.setSingleStep(5)
        self._ratio.setSuffix(" %")
        self._ratio.setValue(int(round(float(prof.gate_ratio if prof.gate_ratio is not None
                                             else 0.5) * 100)))
        self._ratio.setToolTip("门槛 = 第 1 趟预估 × 这个比例 + 人工翻页准备时间。"
                               "比门槛更早到达的「完成」回报一律当假信号（HP LaserJet 1020 "
                               "这类机器只回报「开始打印」）。它不再决定第 2 趟何时能点 —— "
                               "按钮从窗口出现那刻起就能点，什么时候算打完由你按。")
        f2.addRow("放行比例：", self._ratio)
        self._ready = QDoubleSpinBox()
        _GUI._disable_spin_wheel(self._ready)
        self._ready.setRange(0.0, 3600.0)
        self._ready.setDecimals(0)
        self._ready.setSingleStep(5.0)
        self._ready.setSuffix(" 秒")
        self._ready.setValue(float(prof.flip_ready_sec or 0.0))
        self._ready.setToolTip("操作员从出纸槽把纸叠搬回进纸盒要多久（人工经验，机器量不出来）。"
                               "它现在加在「完成回报门槛」上，也在结果区里算进典型张数的对比。")
        f2.addRow("人工翻页准备时间：", self._ready)
        self._formula = QLabel("")
        self._formula.setWordWrap(True)
        self._formula.setStyleSheet("font-size: 11px;")
        f2.addRow("", self._formula)
        self._ratio.valueChanged.connect(self._sync_formula)
        self._ready.valueChanged.connect(self._sync_formula)
        self._sync_formula()
        lay.addWidget(g2)

        # ── 结果区（2026-11-13 用户要求：实际算出来的数要显示在窗口里）──
        self._result = QLabel("")
        self._result.setWordWrap(True)
        self._result.setStyleSheet("font-size: 11px; color: #7f8c8d;")
        lay.addWidget(self._result)
        for _w in (self._a, self._b, self._ratio, self._ready):
            _w.valueChanged.connect(self._sync_result)
        self._sync_result()
        self._g_model, self._g_gate = g1, g2   # 验收脚本据此检查能力适配（自动双面 ⇒ 整体灰掉）
        if cap is True:
            # 组标题自己也交代一句：自动双面的机器上，「第 1 趟 / 翻纸放行」根本不存在
            g1.setTitle(g1.title().replace("（0 = 该分量仍用自动学习值）",
                                           "· 仅人工翻纸机型用"))
            g2.setTitle(g2.title().replace("（判断打印机那句「打完了」可不可信）",
                                           "· 仅人工翻纸机型用"))

        # 这段「完成回报早于出纸」只对走人工翻纸的机组成立（驱动只回报「开始打印」），
        # 自动双面机型根本不用预估放行 ⇒ 不展示，免得把别家打印机的行为说成事实。
        note = None
        if cap is not True:
            note = QLabel("提示：这套预估只在「人工翻纸」时起作用，用途有两个 —— "
                          "①算窗口里那句「预计 mm:ss」；②判断打印机那句「打完了」可不可信"
                          "（本机若像 HP LaserJet 1020 只回报「开始打印」，早于门槛的回报一律"
                          "当假信号）。第 2 趟什么时候开始只由你点「▶ 继续打第 2 趟」决定。")
            note.setWordWrap(True)
            note.setStyleSheet("color: #7f8c8d; font-size: 11px;")
            lay.addWidget(note)
        self._note = note

        row = QHBoxLayout()
        self._btn_cal = QPushButton("▶ 打印测速（1 张 + 10 张空白页）")
        self._btn_cal.setToolTip("打 11 张纸（单面、不翻纸）自动计时，把样本写进本机档案")
        self._btn_cal.clicked.connect(lambda *_: self.calibrate_requested.emit())
        row.addWidget(self._btn_cal)
        self._btn_reset = QPushButton("恢复自动学习")
        self._btn_reset.setToolTip("清空手动填的启动/每张纸，回到自动学习的拟合值")
        self._btn_reset.clicked.connect(self._on_reset)
        row.addWidget(self._btn_reset)
        row.addStretch(1)
        ok = QPushButton("关闭" if cap is True else "保存")
        ok.setDefault(True)
        cancel = QPushButton("取消")
        if cap is True:
            # 只读说明窗：走 reject，连一次 update_profile 都不发生（灰掉的控件不回写配置）
            ok.setToolTip("本机是自动双面，这套设置对它不生效；关闭不会改动档案")
            ok.clicked.connect(self.reject)
        else:
            ok.clicked.connect(self.accept)
            cancel.clicked.connect(self.reject)
        row.addWidget(ok)
        row.addWidget(cancel)
        lay.addLayout(row)
        self._btn_save = ok
        if cap is True:
            # 「关闭」已经等价于取消，再摆一个「取消」只是噪音；hide 放在 addWidget 之后，
            # 免得布局在父窗口 show() 时又把它显示出来。
            cancel.hide()
        self._btn_cancel = cancel

        # ── 自动双面机型：整套参数没有消费者 ⇒ 全部停用（保留数值只为换机时不用重填）──
        if cap is True:
            for w in (g1, g2, self._btn_cal, self._btn_reset):
                w.setEnabled(False)
            self._btn_cal.setToolTip("本机自动双面：没有「第 1 趟」，测速结果没有用处")
            if note is not None:
                note.setEnabled(False)

    def _sync_formula(self):
        self._formula.setText(
            f"回报门槛 = 第 1 趟预估 × {self._ratio.value()}%"
            + (f" + {self._ready.value():.0f} 秒（人工翻页准备）"
               if self._ready.value() > 0 else "")
            + "；早于它的完成回报按假信号忽略（第 2 趟只认你点按钮）。")

    def _sync_result(self):
        """把「这几个数到底算出了什么」直接摆在窗口里（2026-11-13 用户要求）。

        四类参数各自的消费者只有一处：`PrinterProfile.estimate_first_pass` /
        `ManualDuplexDialog.flip_gate_at`。以前它们算出来的数只出现在下一批的计时文案里，
        操作员在窗口里改了半天也不知道改的是什么 ⇒ 这里现算给他看。
        """
        try:
            from printer_config import usable_speed_samples
        except Exception:                     # 老版本/被裁掉的档案模块：退回不分类
            def usable_speed_samples(samples):
                return list(samples or [])
        prof = getattr(self, "_prof", None) or _GUI.PrinterProfile()
        ma, mb = float(self._a.value()), float(self._b.value())
        fit_a, fit_b = _GUI.fit_print_speed(prof.speed_samples)
        eff_a = ma if ma > 0 else fit_a
        eff_b = mb if mb > 0 else fit_b
        used = len(usable_speed_samples(prof.speed_samples))
        ratio = float(self._ratio.value()) / 100.0
        ready = float(self._ready.value())

        def est(n):
            return eff_a + eff_b * n

        def gate(n):
            return est(n) * ratio + ready

        lines = [
            f"生效模型：启动 ≈{eff_a:.1f} 秒 + 每张 ≈{eff_b:.2f} 秒"
            + ("（含手动覆盖）" if (ma > 0 or mb > 0) else "（全部来自自动学习）"),
            (f"自动学习：启动 ≈{fit_a:.1f} 秒 + 每张 ≈{fit_b:.2f} 秒 · 用 {used} 条实测拟合"
             if used else "自动学习：还没有实测样本，正在用出厂默认值"),
            "按当前参数推算（第 1 趟打印）："
            + " · ".join(f"{n} 张 ≈ {_GUI.format_duration(est(n))}" for n in (1, 10, 26, 50)),
            (f"完成回报门槛（26 张）：≈ {_GUI.format_duration(gate(26))}"
             f"（= 预估 × {self._ratio.value()}% + {ready:.0f} 秒）：比它更早到的"
             "「打完了」回报按假信号忽略，不冻结计时、不进学习样本"),
        ]
        samples = [x for x in (prof.speed_samples or [])
                   if isinstance(x, (list, tuple)) and len(x) >= 2]
        if samples:
            try:
                n0, t0 = int(samples[-1][0]), float(samples[-1][1])
                lines.append(f"最近一次实测：{n0} 张 / {_GUI.format_duration(t0)}"
                             f"（这条也参与了上面的拟合）")
            except (TypeError, ValueError):
                pass
        lines.append("第 2 趟什么时候开始只由你点「▶ 继续打第 2 趟」决定 —— 这套参数不参与放行")
        self._result.setText("\n".join(lines))

    def _on_reset(self):
        self._a.setValue(0.0)
        self._b.setValue(0.0)
        try:
            self._sync_result()
        except Exception:
            pass

    def values(self) -> dict:
        return {
            "next_order_gate": bool(self._next_gate.isChecked()),
            "speed_manual_a": round(float(self._a.value()), 1),
            "speed_manual_b": round(float(self._b.value()), 2),
            "gate_ratio": round(float(self._ratio.value()) / 100.0, 2),
            "flip_ready_sec": round(float(self._ready.value()), 0),
        }


class DefaultTaskOptionsDialog(QDialog):
    """选项 → 默认任务参数…：表格与图片的全局打印默认值（2026-11-03 用户需求 #11b）。

    这一窗口配的是"所有任务的默认值"，不是某一个任务的参数：

      · 打印方式：单/双面、双面模式 —— 与任务面板同口径（单页硬闸门仍然优先，
        真正生效值由 `_effective_duplex()` 判，这里只是默认请求值）；
      · 页面：纸张大小（A4/A3/A5/Letter/Legal/B5）、方向、四边页边距、页眉页脚、
        水平/垂直居中 —— **只对表格与图片生效**（2026-11-13 用户口径）：表格由引擎按它
        排版，图片由工具缩放居中；Word/PDF 的纸张/方向/页边距写在文档里，用文档自己的；
      · 缩放与打印范围：无缩放 / 将工作表调整为一页 / 所有列一页 / 所有行一页 + 自定义
        百分比，活动工作表 / 整个工作簿 / 忽略打印区域；
      · 其它：DPI、图片方向、排除末尾空白页（默认开启，与移动端一致）、封面单独打印。

    语义（**别改**）：用户从没打开过这个窗口并保存 ⇒ `PrinterConfig.default_task_options`
    保持空 dict ⇒ xlsx 引擎拿到 print_options=None ⇒ 版式与改动前逐像素一致。保存时
    只存与出厂默认不同的差量；只有差量里真改过表格版式（纸张/方向/页边距/缩放/范围/
    工作表）才让 xlsx 接管（缺项按内置默认补齐），只改双面/DPI/空白页等不改变 Excel
    版式。纸张大小是例外：它有自己的标量字段 `paper_size`，常驻并默认 A4；是否真的套
    到打印上由 `effective_paper()` 按文件类型判定（表格/图片才套，Word/PDF 走文档
    自带的页面设置）。
    """

    def __init__(self, parent=None, options=None, paper_size: str = "",
                 theme_manager=None, printer_name: str = "",
                 printer_names=None, printer_color_overrides=None,
                 printer_color_caps=None):
        super().__init__(parent)
        self._theme_manager = theme_manager
        self.setWindowTitle("默认任务参数")
        lock_resize(self)
        self.setMinimumWidth(560)
        opts = _GUI.resolve_task_options(options or {})
        if paper_size:
            opts["paper"] = _GUI.normalize_paper_size(paper_size)
        lay = QVBoxLayout(self)

        # 按打印机队列记录的颜色覆盖（"" = 跟随全局默认）
        self._printer_color_caps = dict(printer_color_caps or {})
        _queues: list[str] = []
        _seen_q: set[str] = set()
        for _q in ([printer_name] + list(printer_names or [])
                   + list((printer_color_overrides or {}).keys())):
            _qs = str(_q or "").strip()
            if _qs and _qs not in _seen_q:
                _seen_q.add(_qs)
                _queues.append(_qs)
        self._printer_queues = _queues
        self._printer_color_overrides: dict[str, str] = {
            _q: _GUI.normalize_printer_color_mode((printer_color_overrides or {}).get(_q, ""))
            for _q in _queues
        }

        head = QLabel("这里是任务的默认打印参数：没有单独改过的任务都按这一份打印。"
                      "页面设置（纸张/方向/页边距）只对表格与图片生效，"
                      "Word/PDF 用文档自带的页面设置。")
        head.setWordWrap(True)
        head.setStyleSheet("font-size: 11px; color: #7f8c8d;")
        lay.addWidget(head)

        # ── ① 打印方式 ──
        g1 = QGroupBox("打印方式")
        f1 = QFormLayout(g1)
        self._duplex = _GUI._combo(["双面打印", "单面打印"])
        _GUI._disable_combo_wheel(self._duplex)
        self._duplex.setCurrentIndex(0 if opts["duplex"] == "on" else 1)
        self._duplex.setToolTip("默认按双面还是单面打印；单页文件仍强制单面（单页双面硬闸门）")
        f1.addRow("单/双面：", self._duplex)
        # 三态：自动 / 长边 / 短边。自动 = 按每个文件自己解析出的页面方向推导
        # （横 → 短边、竖/未知 → 长边）；选长边/短边才把这一单钉死。
        self._duplex_mode = _GUI._combo(["自动（按页面方向）", "长边翻转", "短边翻转"])
        _GUI._disable_combo_wheel(self._duplex_mode)
        self._duplex_mode.setCurrentIndex(
            {"long-edge": 1, "short-edge": 2}.get(str(opts["duplex_mode"] or ""), 0))
        self._duplex_mode.setToolTip(
            "双面时的翻转方向。自动 = 横向文件用短边翻转、纵向（或方向未知）用长边翻转；"
            "选长边/短边则不再按页面方向推导（单面打印时本项无效）")
        f1.addRow("双面模式：", self._duplex_mode)

        # 颜色模式（全局默认 + 按打印机队列自定义覆写）
        self._color_mode = _GUI._combo(list(_GUI.COLOR_MODE_LABELS))
        _GUI._disable_combo_wheel(self._color_mode)
        self._color_mode.setCurrentIndex(
            _GUI._index_of(_GUI.COLOR_MODE_VALUES, opts.get("color_mode", "grayscale")))
        self._color_mode.setToolTip(
            "所有新加入任务的默认颜色模式（出厂默认灰度）。\n"
            "灰度 / 纯黑白按黑白计费；彩色按彩打单价计费。")
        f1.addRow("默认颜色模式：", self._color_mode)

        self._printer_color_queue = None
        self._printer_color_mode = None
        self._printer_color_cap_label = None
        if self._printer_queues:
            _pm_row = QHBoxLayout()
            _pm_row.setSpacing(6)
            self._printer_color_queue = _GUI._combo(self._printer_queues)
            _GUI._disable_combo_wheel(self._printer_color_queue)
            self._printer_color_queue.setToolTip("选择要自定义默认颜色模式的打印队列")
            self._printer_color_mode = _GUI._combo(
                ["跟随全局默认"] + list(_GUI.COLOR_MODE_LABELS))
            _GUI._disable_combo_wheel(self._printer_color_mode)
            self._printer_color_mode.setToolTip(
                "仅对所选打印队列生效：设为「跟随全局默认」时使用上方默认颜色模式；\n"
                "可为彩色机单独设为彩色，或为某台黑白机设为纯黑白。")
            _pm_row.addWidget(self._printer_color_queue, 3)
            _pm_row.addWidget(self._printer_color_mode, 2)
            f1.addRow("按打印机颜色：", _pm_row)

            self._printer_color_cap_label = QLabel("")
            self._printer_color_cap_label.setWordWrap(True)
            self._printer_color_cap_label.setStyleSheet("font-size: 11px; color: #7f8c8d;")
            f1.addRow("", self._printer_color_cap_label)

            self._printer_color_queue.currentIndexChanged.connect(self._on_printer_color_queue_changed)
            self._printer_color_mode.currentIndexChanged.connect(self._on_printer_color_mode_changed)
            self._sync_printer_color_row()

        # 通用每版多页（N-up，仅 PDF / Word 系 / 纯文本生效）
        self._pages_per_sheet = _GUI._combo(list(_GUI.NUP_PANEL_LABELS))
        _GUI._disable_combo_wheel(self._pages_per_sheet)
        self._pages_per_sheet.setCurrentIndex(
            _GUI._index_of(_GUI.NUP_PANEL_VALUES, int(opts.get("pages_per_sheet") or 1)))
        self._pages_per_sheet.setToolTip(
            "新加入的 PDF / Word / 纯文本任务默认每版合并页数（默认 1 页正常打印）。\n"
            "图片、表格与演示文稿不受本项影响；每版多页大于 1 时自动停用封面单独打印。")
        f1.addRow("每版页数：", self._pages_per_sheet)

        # 多份对照（默认对照）
        self._collate = _GUI._combo(list(_GUI.COLLATE_LABELS))
        _GUI._disable_combo_wheel(self._collate)
        self._collate.setCurrentIndex(0 if opts.get("collate", True) else 1)
        self._collate.setToolTip(
            "打印多份且超过 1 版时的默认出纸顺序：对照 = 逐份成套（1,2,3 1,2,3）；\n"
            "非对照 = 逐页连续（1,1,1 2,2,2）。")
        f1.addRow("多份对照：", self._collate)
        lay.addWidget(g1)

        # ── ② 页面 ──
        g2 = QGroupBox("页面（仅对表格与图片生效）")
        f2 = QFormLayout(g2)
        self._paper = _GUI._combo(_GUI.PAPER_SIZES)
        _GUI._disable_combo_wheel(self._paper)
        self._paper.setCurrentIndex(_GUI._index_of(_GUI.PAPER_SIZES, opts["paper"]))
        self._paper.setToolTip("表格与图片按这个纸张出纸；Word/PDF 用文档自带的页面设置，"
                               "不受这一项影响。打印驱动不支持时只告警，不阻断出纸")
        f2.addRow("纸张大小：", self._paper)
        self._orientation = _GUI._combo(_GUI.ORIENTATION_LABELS)
        _GUI._disable_combo_wheel(self._orientation)
        self._orientation.setCurrentIndex(_GUI._index_of(_GUI.ORIENTATION_VALUES, opts["orientation"]))
        self._orientation.setToolTip("表格与图片的纸张方向；Word/PDF 用文档自带方向，"
                                     "图片任务仍可在任务参数里单独指定方向")
        f2.addRow("纸张方向：", self._orientation)

        self._margin_spins: dict = {}
        for key, label in (("margin_top_cm", "页边距 上："),
                           ("margin_bottom_cm", "页边距 下："),
                           ("margin_left_cm", "页边距 左："),
                           ("margin_right_cm", "页边距 右：")):
            sp = QDoubleSpinBox()
            sp.setRange(0.0, 20.0)
            sp.setDecimals(2)
            sp.setSingleStep(0.1)
            sp.setSuffix(" cm")
            sp.setValue(float(opts[key]))
            sp.setToolTip("表格版式的页边距；图片固定 10mm 居中，"
                          "Word/PDF 的排版由文档自己决定，都不受这一项影响")
            # 保留右侧 ▲/▼ 微调按钮（步进 0.1 cm），并禁止滚轮误改数值
            _GUI._disable_spin_wheel(sp)
            self._margin_spins[key] = sp
            f2.addRow(label, sp)

        self._header = QDoubleSpinBox()
        self._header.setRange(0.0, 10.0)
        self._header.setDecimals(2)
        self._header.setSingleStep(0.1)
        self._header.setSuffix(" cm")
        self._header.setValue(float(opts["header_cm"]))
        _GUI._disable_spin_wheel(self._header)
        f2.addRow("页眉：", self._header)
        self._footer = QDoubleSpinBox()
        self._footer.setRange(0.0, 10.0)
        self._footer.setDecimals(2)
        self._footer.setSingleStep(0.1)
        self._footer.setSuffix(" cm")
        self._footer.setValue(float(opts["footer_cm"]))
        _GUI._disable_spin_wheel(self._footer)
        f2.addRow("页脚：", self._footer)

        center_row = QHBoxLayout()
        self._center_h = _GUI.ThemedCheckBox("水平居中", theme_manager=theme_manager)
        self._center_h.setChecked(bool(opts["center_h"]))
        self._center_h.setToolTip("内容在纸张左右方向居中")
        center_row.addWidget(self._center_h)
        self._center_v = _GUI.ThemedCheckBox("垂直居中", theme_manager=theme_manager)
        self._center_v.setChecked(bool(opts["center_v"]))
        self._center_v.setToolTip("内容在纸张上下方向居中（默认关：顶齐更省纸）")
        center_row.addWidget(self._center_v)
        center_row.addStretch(1)
        f2.addRow("居中：", center_row)
        lay.addWidget(g2)

        # ── ③ 缩放与打印范围 ──
        g3 = QGroupBox("缩放与打印范围")
        f3 = QFormLayout(g3)
        self._fit = _GUI._combo(_GUI.FIT_LABELS)
        _GUI._disable_combo_wheel(self._fit)
        self._fit.setCurrentIndex(_GUI._index_of(_GUI.FIT_VALUES, opts["fit"]))
        self._fit.setToolTip("表格缩放方式：整页一页 / 所有列压一页 / 所有行压一页 / 不缩放")
        f3.addRow("缩放：", self._fit)
        self._scale = QSpinBox()
        _GUI._disable_spin_wheel(self._scale)
        self._scale.setRange(10, 400)
        self._scale.setSingleStep(5)
        self._scale.setSuffix(" %")
        self._scale.setValue(int(opts["scale"]))
        self._scale.setToolTip("自定义缩放百分比，只在「缩放」选「无缩放」时使用")
        f3.addRow("自定义缩放：", self._scale)
        self._range = _GUI._combo(_GUI.RANGE_LABELS)
        _GUI._disable_combo_wheel(self._range)
        self._range.setCurrentIndex(_GUI._index_of(_GUI.RANGE_VALUES, opts["print_range"]))
        self._range.setToolTip("表格打印范围；Word/PDF/图片不受这一项影响")
        f3.addRow("打印范围：", self._range)
        self._fit.currentIndexChanged.connect(self._sync_scale_enabled)
        self._sync_scale_enabled()
        lay.addWidget(g3)

        # ── ④ 其它 ──
        g4 = QGroupBox("其它")
        f4 = QFormLayout(g4)
        self._dpi = _GUI._combo(["跟随全局(默认)", "高速(200)", "标清(300)", "清晰(400)", "高清(600)"])
        _GUI._disable_combo_wheel(self._dpi)
        _dpi_choices = (0, 200, 300, 400, 600)
        self._dpi.setCurrentIndex(_GUI._index_of(_dpi_choices, int(opts["dpi"])))
        self._dpi.setToolTip("渲染 DPI；「跟随全局」= 用主界面上那个 DPI 设置")
        f4.addRow("DPI：", self._dpi)
        self._image_orientation = _GUI._combo(_GUI.IMAGE_ORIENT_LABELS)
        _GUI._disable_combo_wheel(self._image_orientation)
        self._image_orientation.setCurrentIndex(
            _GUI._index_of(_GUI.IMAGE_ORIENT_VALUES, opts["image_orientation"]))
        f4.addRow("图片方向：", self._image_orientation)
        self._blank_tail = _GUI.ThemedCheckBox("默认排除末尾空白页", theme_manager=theme_manager)
        self._blank_tail.setChecked(bool(opts["blank_tail"]))
        self._blank_tail.setToolTip("勾上后，加文件 / 转换完成时自动排掉末尾连续空白页，"
                                    "页数与费用一并重算；手动取消过的那一单不会再被自动排除")
        f4.addRow("", self._blank_tail)
        self._simplex = _GUI.ThemedCheckBox("默认封面单独打印", theme_manager=theme_manager)
        self._simplex.setChecked(bool(opts["simplex_enabled"]))
        self._simplex.setToolTip("勾上后，封面的那几页走单面，正文走双面")
        f4.addRow("", self._simplex)
        self._simplex_pages = QLineEdit(str(opts["simplex_pages"] or ""))
        self._simplex_pages.setPlaceholderText("单独打印的页，例如 1 或 1,16-23（留空=不启用）")
        f4.addRow("封面页：", self._simplex_pages)
        lay.addWidget(g4)

        # ── ⑤ Markdown 引擎（Phase 0.3）──
        # 口径（用户定的）：**缺什么就灰什么** —— 本机没装 wkhtmltopdf / 没浏览器 /
        # 没 pandoc 时，对应的下拉项直接置灰不可选，而不是留着让人选完再报错。
        g5 = QGroupBox("Markdown（.md 文件）")
        f5 = QFormLayout(g5)
        _md_entries, _md_missing = _GUI._md_engine_entries()
        try:
            from converter import MD_ENGINE_INSTALL_HINTS as _md_hints
        except Exception:
            _md_hints = {}
        self._md_values = [v for v, _label in _md_entries]
        self._md_engine = _GUI._combo([label for _v, label in _md_entries])
        _GUI._disable_combo_wheel(self._md_engine)
        for _i, (_val, _label) in enumerate(_md_entries):
            if _val in _md_missing:
                _item = self._md_engine.model().item(_i)
                if _item is not None:
                    _item.setEnabled(False)
                    _extra = _md_hints.get(_val, "")
                    _item.setToolTip(
                        f"本机未安装：{_GUI.MD_ENGINE_LABELS.get(_val, _val)}\n{_extra}\n安装完成后重启本工具即可启用。"
                        if _extra else f"本机没有可用的{_GUI.MD_ENGINE_LABELS.get(_val, _val)}")
        _want = opts.get("md_engine") or "auto"
        if _want in _md_missing or _want not in self._md_values:
            _want = "auto"
        self._md_engine.setCurrentIndex(_GUI._index_of(self._md_values, _want))
        self._md_engine.setToolTip(
            "Markdown 转 PDF 用的引擎。「自动」= 有 LaTeX 公式用无头浏览器、"
            "无公式优先 wkhtmltopdf（未安装时自动回落系统自带浏览器或内置兜底）；"
            "灰掉的项表示本机未安装该组件，悬停可看安装说明")
        f5.addRow("转换引擎：", self._md_engine)
        if _md_missing:
            _miss_names = "、".join(_GUI.MD_ENGINE_LABELS.get(v, v) for v in _md_missing)
            _guide_lines = [
                f"本机未安装：{_miss_names}（对应项已置灰；「自动」会自动回落到系统自带浏览器或内置兜底，仍可正常打印）。"
            ]
            for _mv in _md_missing:
                if _mv in _md_hints:
                    _guide_lines.append("• " + _md_hints[_mv])
            _guide_lines.append("安装完成后重启本工具即可启用。")
            _hint = QLabel("\n".join(_guide_lines))
            _hint.setWordWrap(True)
            _hint.setStyleSheet("font-size: 11px; color: #7f8c8d;")
            f5.addRow("", _hint)
        lay.addWidget(g5)

        # ── ⑥ 演示文稿（.ppt/.pptx）版式 ──
        # 2026-12 用户需求：讲义的具体配置项（每页张数/顺序/加框/隐藏页/打印内容）。
        # 只对演示文稿生效；默认「幻灯片」= 每页 1 张，与改动前 LO 的页数口径一致。
        g6 = QGroupBox("演示文稿（.ppt/.pptx）")
        f6 = QFormLayout(g6)
        self._ppt_layout = _GUI._combo(_GUI.PPT_LAYOUT_LABELS)
        _GUI._disable_combo_wheel(self._ppt_layout)
        self._ppt_layout.setCurrentIndex(
            _GUI._index_of(_GUI.PPT_LAYOUT_VALUES, str(opts.get("ppt_layout") or "slides")))
        self._ppt_layout.setToolTip(
            "演示文稿的打印板式：幻灯片（每页 1 张）/ 讲义（每页多张）/ 备注页 / 大纲。\n"
            "由 PowerPoint 或 WPS 演示原生导出；LibreOffice 兜底只支持整页幻灯片。")
        f6.addRow("打印内容：", self._ppt_layout)
        self._ppt_slides_per_page = _GUI._combo(_GUI.PPT_SLIDES_PER_PAGE_LABELS)
        _GUI._disable_combo_wheel(self._ppt_slides_per_page)
        self._ppt_slides_per_page.setCurrentIndex(_GUI._index_of(
            _GUI.PPT_SLIDES_PER_PAGE_VALUES, int(opts.get("ppt_slides_per_page") or 4)))
        self._ppt_slides_per_page.setToolTip("讲义每页放几张幻灯片（只在「打印内容 = 讲义」时生效）")
        f6.addRow("每页幻灯片数：", self._ppt_slides_per_page)
        self._ppt_handout_order = _GUI._combo(_GUI.PPT_ORDER_LABELS)
        _GUI._disable_combo_wheel(self._ppt_handout_order)
        self._ppt_handout_order.setCurrentIndex(_GUI._index_of(
            _GUI.PPT_ORDER_VALUES, str(opts.get("ppt_handout_order") or "horizontal")))
        self._ppt_handout_order.setToolTip(
            "讲义里幻灯片的排列顺序：水平 = 先左右再上下；垂直 = 先上下再左右（只在「讲义」时生效）")
        f6.addRow("讲义顺序：", self._ppt_handout_order)
        self._ppt_handout_orientation = _GUI._combo(_GUI.PPT_ORIENTATION_LABELS)
        _GUI._disable_combo_wheel(self._ppt_handout_orientation)
        self._ppt_handout_orientation.setCurrentIndex(_GUI._index_of(
            _GUI.PPT_ORIENTATION_VALUES, str(opts.get("ppt_handout_orientation") or "auto")))
        self._ppt_handout_orientation.setToolTip(
            "讲义/备注页/大纲的纸张方向：自动 = 遵循文件本身设置；纵向 / 横向 = 显式指定")
        f6.addRow("纸张方向：", self._ppt_handout_orientation)
        self._ppt_frame_slides = _GUI.ThemedCheckBox("幻灯片加框", theme_manager=theme_manager)
        self._ppt_frame_slides.setChecked(bool(opts.get("ppt_frame_slides")))
        self._ppt_frame_slides.setToolTip("给每张幻灯片加一圈边框（WPS 原生支持；PowerPoint 由本工具导出后补画）")
        f6.addRow("", self._ppt_frame_slides)
        self._ppt_print_hidden = _GUI.ThemedCheckBox("打印隐藏幻灯片", theme_manager=theme_manager)
        self._ppt_print_hidden.setChecked(bool(opts.get("ppt_print_hidden")))
        self._ppt_print_hidden.setToolTip("把文件里设为「隐藏」的幻灯片也导出（只对本次导出的临时副本取消隐藏）")
        f6.addRow("", self._ppt_print_hidden)
        self._ppt_layout.currentIndexChanged.connect(self._sync_ppt_enabled)
        self._sync_ppt_enabled()
        lay.addWidget(g6)
        self._groups = (g1, g2, g3, g4, g5, g6)

        row = QHBoxLayout()
        self._btn_reset = QPushButton("恢复默认")
        self._btn_reset.setToolTip("把这一窗口的所有项恢复成内置默认（保存后才生效）")
        self._btn_reset.clicked.connect(self._on_reset)
        row.addWidget(self._btn_reset)
        row.addStretch(1)
        btn_ok = QPushButton("保存")
        btn_ok.setDefault(True)
        btn_ok.clicked.connect(self.accept)
        row.addWidget(btn_ok)
        btn_cancel = QPushButton("取消")
        btn_cancel.clicked.connect(self.reject)
        row.addWidget(btn_cancel)
        lay.addLayout(row)
        self._btn_save, self._btn_cancel = btn_ok, btn_cancel

    def _sync_scale_enabled(self, *_args) -> None:
        """「无缩放」之外，自定义百分比没有消费者 ⇒ 灰掉（灰掉的控件不回写配置）。"""
        try:
            self._scale.setEnabled(_GUI.FIT_VALUES[max(0, self._fit.currentIndex())] == "none")
        except Exception:
            _GUI.logger.debug("同步缩放可用态失败", exc_info=True)

    def _sync_ppt_enabled(self, *_args) -> None:
        """演示文稿版式联动：每页张数/讲义顺序只在「讲义」时可用；纸张方向在讲义/备注页/大纲时可用。"""
        try:
            layout = _GUI.PPT_LAYOUT_VALUES[max(0, self._ppt_layout.currentIndex())]
            self._ppt_slides_per_page.setEnabled(layout == "handouts")
            self._ppt_handout_order.setEnabled(layout == "handouts")
            if hasattr(self, "_ppt_handout_orientation"):
                self._ppt_handout_orientation.setEnabled(layout in ("handouts", "notes", "outline"))
        except Exception:
            _GUI.logger.debug("同步演示文稿版式可用态失败", exc_info=True)

    def _sync_printer_color_row(self) -> None:
        if self._printer_color_queue is None or self._printer_color_mode is None:
            return
        idx = self._printer_color_queue.currentIndex()
        if idx < 0 or idx >= len(self._printer_queues):
            return
        q = self._printer_queues[idx]
        ov = self._printer_color_overrides.get(q, "")
        self._printer_color_mode.blockSignals(True)
        try:
            mode_idx = (1 + _GUI._index_of(_GUI.COLOR_MODE_VALUES, ov)) if ov else 0
            self._printer_color_mode.setCurrentIndex(mode_idx)
        finally:
            self._printer_color_mode.blockSignals(False)
        if self._printer_color_cap_label is not None:
            cap = self._printer_color_caps.get(q)
            cap_text = {True: "自动识别：彩色机", False: "自动识别：黑白机"}.get(cap, "自动识别：未知")
            ov_count = sum(1 for v in self._printer_color_overrides.values() if v)
            tail = f" · 已有 {ov_count} 台自定义" if ov_count else ""
            self._printer_color_cap_label.setText(f"{q}（{cap_text}{tail}）")

    def _on_printer_color_queue_changed(self, *_args) -> None:
        self._sync_printer_color_row()

    def _on_printer_color_mode_changed(self, idx: int) -> None:
        if self._printer_color_queue is None:
            return
        q_idx = self._printer_color_queue.currentIndex()
        if q_idx < 0 or q_idx >= len(self._printer_queues):
            return
        q = self._printer_queues[q_idx]
        if idx <= 0:
            self._printer_color_overrides[q] = ""
        else:
            pos = idx - 1
            self._printer_color_overrides[q] = (
                _GUI.COLOR_MODE_VALUES[pos] if 0 <= pos < len(_GUI.COLOR_MODE_VALUES) else "")
        self._sync_printer_color_row()

    def printer_color_overrides(self) -> dict:
        """返回对话框内所有打印队列的颜色模式覆写字典（"" 表示跟随全局默认）。"""
        return dict(self._printer_color_overrides)

    def _on_reset(self) -> None:
        try:
            d = _GUI.DEFAULT_TASK_OPTIONS
            self._duplex.setCurrentIndex(0 if d["duplex"] == "on" else 1)
            self._duplex_mode.setCurrentIndex(
                {"long-edge": 1, "short-edge": 2}.get(str(d["duplex_mode"] or ""), 0))
            self._color_mode.setCurrentIndex(
                _GUI._index_of(_GUI.COLOR_MODE_VALUES, str(d.get("color_mode") or "grayscale")))
            for _q in list(self._printer_color_overrides.keys()):
                self._printer_color_overrides[_q] = ""
            self._sync_printer_color_row()
            self._pages_per_sheet.setCurrentIndex(
                _GUI._index_of(_GUI.NUP_PANEL_VALUES, int(d.get("pages_per_sheet") or 1)))
            self._collate.setCurrentIndex(0 if d.get("collate", True) else 1)
            self._paper.setCurrentIndex(_GUI._index_of(_GUI.PAPER_SIZES, d["paper"]))
            self._orientation.setCurrentIndex(_GUI._index_of(_GUI.ORIENTATION_VALUES, d["orientation"]))
            for key, sp in self._margin_spins.items():
                sp.setValue(float(d[key]))
            self._header.setValue(float(d["header_cm"]))
            self._footer.setValue(float(d["footer_cm"]))
            self._center_h.setChecked(bool(d["center_h"]))
            self._center_v.setChecked(bool(d["center_v"]))
            self._fit.setCurrentIndex(_GUI._index_of(_GUI.FIT_VALUES, d["fit"]))
            self._scale.setValue(int(d["scale"]))
            self._range.setCurrentIndex(_GUI._index_of(_GUI.RANGE_VALUES, d["print_range"]))
            self._dpi.setCurrentIndex(_GUI._index_of((0, 200, 300, 400, 600), int(d["dpi"])))
            self._image_orientation.setCurrentIndex(
                _GUI._index_of(_GUI.IMAGE_ORIENT_VALUES, d["image_orientation"]))
            self._blank_tail.setChecked(bool(d["blank_tail"]))
            self._simplex.setChecked(bool(d["simplex_enabled"]))
            self._simplex_pages.setText(str(d["simplex_pages"] or ""))
            self._md_engine.setCurrentIndex(_GUI._index_of(self._md_values, d["md_engine"]))
            self._ppt_layout.setCurrentIndex(
                _GUI._index_of(_GUI.PPT_LAYOUT_VALUES, str(d["ppt_layout"])))
            self._ppt_slides_per_page.setCurrentIndex(_GUI._index_of(
                _GUI.PPT_SLIDES_PER_PAGE_VALUES, int(d["ppt_slides_per_page"])))
            self._ppt_handout_order.setCurrentIndex(
                _GUI._index_of(_GUI.PPT_ORDER_VALUES, str(d["ppt_handout_order"])))
            self._ppt_handout_orientation.setCurrentIndex(
                _GUI._index_of(_GUI.PPT_ORIENTATION_VALUES, str(d.get("ppt_handout_orientation", "auto"))))
            self._ppt_frame_slides.setChecked(bool(d["ppt_frame_slides"]))
            self._ppt_print_hidden.setChecked(bool(d["ppt_print_hidden"]))
            self._sync_scale_enabled()
            self._sync_ppt_enabled()
        except Exception:
            _GUI.logger.debug("恢复默认任务参数失败", exc_info=True)

    def values(self) -> dict:
        """窗口现值 → 一份完整的默认任务参数字典（键与 DEFAULT_TASK_OPTIONS 一致）。"""
        dpi_choices = (0, 200, 300, 400, 600)
        out = {
            "duplex": "on" if self._duplex.currentIndex() == 0 else "off",
            "duplex_mode": ("", "long-edge", "short-edge")[
                min(2, max(0, self._duplex_mode.currentIndex()))],
            "color_mode": _GUI.COLOR_MODE_VALUES[
                max(0, min(len(_GUI.COLOR_MODE_VALUES) - 1, self._color_mode.currentIndex()))],
            "pages_per_sheet": _GUI.NUP_PANEL_VALUES[
                max(0, min(len(_GUI.NUP_PANEL_VALUES) - 1, self._pages_per_sheet.currentIndex()))],
            "collate": self._collate.currentIndex() == 0,
            "paper": _GUI.PAPER_SIZES[max(0, self._paper.currentIndex())],
            "orientation": _GUI.ORIENTATION_VALUES[max(0, self._orientation.currentIndex())],
            "header_cm": round(float(self._header.value()), 2),
            "footer_cm": round(float(self._footer.value()), 2),
            "center_h": bool(self._center_h.isChecked()),
            "center_v": bool(self._center_v.isChecked()),
            "fit": _GUI.FIT_VALUES[max(0, self._fit.currentIndex())],
            "scale": int(self._scale.value()),
            "print_range": _GUI.RANGE_VALUES[max(0, self._range.currentIndex())],
            "dpi": dpi_choices[max(0, self._dpi.currentIndex())],
            "image_orientation": _GUI.IMAGE_ORIENT_VALUES[
                max(0, self._image_orientation.currentIndex())],
            "blank_tail": bool(self._blank_tail.isChecked()),
            "simplex_enabled": bool(self._simplex.isChecked()),
            "simplex_pages": self._simplex_pages.text().strip()[:200],
            "md_engine": self._md_values[max(0, self._md_engine.currentIndex())],
            "ppt_layout": _GUI.PPT_LAYOUT_VALUES[
                max(0, self._ppt_layout.currentIndex())],
            "ppt_slides_per_page": _GUI.PPT_SLIDES_PER_PAGE_VALUES[
                max(0, self._ppt_slides_per_page.currentIndex())],
            "ppt_handout_order": _GUI.PPT_ORDER_VALUES[
                max(0, self._ppt_handout_order.currentIndex())],
            "ppt_handout_orientation": _GUI.PPT_ORIENTATION_VALUES[
                max(0, self._ppt_handout_orientation.currentIndex())],
            "ppt_frame_slides": bool(self._ppt_frame_slides.isChecked()),
            "ppt_print_hidden": bool(self._ppt_print_hidden.isChecked()),
        }
        for key, sp in self._margin_spins.items():
            out[key] = round(float(sp.value()), 2)
        return _GUI.normalize_task_options(out)


class PrintScaleDialog(QDialog):
    """选项 → 打印缩放…：PDF 页面按多大比例画到纸上（2026-11-18 用户需求）。

    三档（与打印机驱动对话框里的「缩放」同语义，但由**我们**在渲染时落地，不靠驱动）：

      · 调整为可打印区域大小 —— 页面比可打印区大就等比缩小到刚好放下；比它小就原样
        （**只缩不放**，与本次改动之前的行为逐像素一致 ⇒ 老用户零感知）；
      · 实际大小（100%）—— 按纸的物理尺寸 1:1 画；超出可打印区的部分居中裁掉
        （喷墨/激光的物理不可打印边距之外的空白本来就印不出来）；
      · 自定义百分比 —— 10%–400%，100% 与「实际大小」等价，大于 100% 同样按居中裁剪。

    ⚠ 只管 PDF 光栅那一路（Word/PDF/图片最终都转成 PDF 再打）；表格由 Excel 版式自己
    缩放（默认任务参数里的那一组），两者不能叠加，否则同一个数字会被缩两次。
    """

    def __init__(self, parent=None, scale_mode: str = _GUI.SCALE_FIT,
                 scale_percent: int = _GUI.SCALE_PERCENT_DEFAULT, theme_manager=None):
        super().__init__(parent)
        self._theme_manager = theme_manager
        self.setWindowTitle("打印缩放")
        lock_resize(self)
        self.setMinimumWidth(480)
        mode, percent = _GUI.normalize_scale(scale_mode, scale_percent)
        lay = QVBoxLayout(self)

        head = QLabel("PDF / Word / 图片出纸时的缩放比例（表格由 Excel 版式自己缩放，"
                      "不受这一项影响）。")
        head.setWordWrap(True)
        head.setStyleSheet("font-size: 11px; color: #7f8c8d;")
        lay.addWidget(head)

        g = QGroupBox("缩放")
        f = QFormLayout(g)
        self._mode = _GUI._combo(_GUI.SCALE_MODE_LABELS)
        _GUI._disable_combo_wheel(self._mode)
        self._mode.setCurrentIndex(_GUI._index_of(_GUI.SCALE_MODE_VALUES, mode))
        self._mode.setToolTip("调整为可打印区域大小：超出时等比缩小、不放大（默认，"
                              "与改动前一致）；实际大小：1:1 画，超出的边居中裁掉；"
                              "自定义百分比：10%–400%")
        f.addRow("缩放方式：", self._mode)
        self._percent = QSpinBox()
        _GUI._disable_spin_wheel(self._percent)
        self._percent.setRange(_GUI.SCALE_PERCENT_MIN, _GUI.SCALE_PERCENT_MAX)
        self._percent.setSingleStep(5)
        self._percent.setSuffix(" %")
        self._percent.setValue(int(percent))
        self._percent.setToolTip("只在「自定义百分比」时使用；100% 等于实际大小，"
                                 "大于 100% 的超出部分会被居中裁掉")
        f.addRow("百分比：", self._percent)
        self._note = QLabel("")
        self._note.setWordWrap(True)
        self._note.setStyleSheet("font-size: 11px; color: #7f8c8d;")
        f.addRow("", self._note)
        lay.addWidget(g)

        hint = QLabel("手动双面的两趟、攒批整叠、首页封面与「半成品补救」补打都用同一套缩放"
                      "——同一张纸的正反面不会一大一小。")
        hint.setWordWrap(True)
        hint.setStyleSheet("font-size: 11px; color: #7f8c8d;")
        lay.addWidget(hint)

        row = QHBoxLayout()
        self._btn_reset = QPushButton("恢复默认")
        self._btn_reset.setToolTip("恢复成「调整为可打印区域大小」（保存后才生效）")
        self._btn_reset.clicked.connect(self._on_reset)
        row.addWidget(self._btn_reset)
        row.addStretch(1)
        btn_ok = QPushButton("保存")
        btn_ok.setDefault(True)
        btn_ok.clicked.connect(self.accept)
        row.addWidget(btn_ok)
        btn_cancel = QPushButton("取消")
        btn_cancel.clicked.connect(self.reject)
        row.addWidget(btn_cancel)
        lay.addLayout(row)
        self._btn_save, self._btn_cancel = btn_ok, btn_cancel

        self._mode.currentIndexChanged.connect(self._sync_percent_enabled)
        self._percent.valueChanged.connect(self._sync_percent_enabled)
        self._sync_percent_enabled()

    # ---- 现值 ----
    def _mode_value(self) -> str:
        return _GUI.SCALE_MODE_VALUES[max(0, self._mode.currentIndex())]

    def values(self) -> tuple[str, int]:
        """(scale_mode, scale_percent) —— 已被 normalize_scale 归一，可直接落配置。"""
        return _GUI.normalize_scale(self._mode_value(), int(self._percent.value()))

    def _sync_percent_enabled(self, *_args) -> None:
        """「自定义百分比」之外没有消费者 ⇒ 灰掉；灰掉的值不参与落盘（见 values）。"""
        try:
            self._percent.setEnabled(self._mode_value() == _GUI.SCALE_PERCENT)
            mode, percent = self.values()
            if mode == _GUI.SCALE_PERCENT:
                txt = f"按 {percent}% 打：比纸小的内容会留白，超出可打印区的部分居中裁掉。"
            elif mode == _GUI.SCALE_ACTUAL:
                txt = "按 100% 打：超出可打印区的部分居中裁掉（空白边距本来就印不出来）。"
            else:
                txt = "只有页面比可打印区大时才缩小，不会放大；整页都塞得进去。"
            self._note.setText(txt)
        except Exception:
            _GUI.logger.debug("同步缩放下拉失败", exc_info=True)

    def _on_reset(self) -> None:
        try:
            self._mode.setCurrentIndex(_GUI._index_of(_GUI.SCALE_MODE_VALUES, _GUI.SCALE_FIT))
            self._percent.setValue(_GUI.SCALE_PERCENT_DEFAULT)
            self._sync_percent_enabled()
        except Exception:
            _GUI.logger.debug("恢复默认打印缩放失败", exc_info=True)


class BlankSplitDialog(QDialog):
    """选项 → 空白页率拆单…：空白页率多高时把一单拆成两次打（2026-11-23 用户需求）。

    为什么要有它：一单里混着「整份只需要单面」和「需要双面」的文件时，单面文件每页各占
    一张纸、背面全空。空白页率 = 「有一面是空白的纸张数 / 这一单总张数」（口径见
    blank_split.py）。达到阈值就把这单拆成：先打只需单面的文件 → 操作员把这一叠取走 →
    再打需要双面的文件。

    **两种机型都支持**，收益不同（确认框文案也按机型分开，见 `blank_split.split_copy`）：
      · 人工翻纸（不支持自动双面）：单面那几份在「一次打完」里要陪着双面那叠走第 2 趟
        （那些槽位打的是空白占位页）⇒ 拆开就不白走这一趟，代价是取一次纸 + 翻一次纸，
        所以阈值低一些（默认 40%）；
      · 自动双面：双面由驱动/硬件一次成型、不用翻纸，也没有"白走第 2 趟"这回事 ⇒ 拆开
        只买「两叠分开、单面那叠先出来」，收益小一些，所以阈值高一些（默认 60%）。
    ⚠ 两种机型都**不省纸**：空白背面在拆与不拆时都存在（纸一张不多、一张不少）。
      别把文案写成"能省纸"（2026-11-23 用户当场指出口径）。
    2026-12-31：增加「空白页张数 ≥ N 张」绝对阈值 —— 比例与张数是「或」的关系，
    比例不够但总量够多（例：268 张里 60 张背面空 = 22%）照样触发。
    """

    def __init__(self, parent=None, ask: bool = True, threshold_manual: float = 0.40,
                 threshold_auto: float = 0.60, auto_duplex: bool = False,
                 min_blanks: int = 30, theme_manager=None):
        super().__init__(parent)
        self._theme_manager = theme_manager
        self.setWindowTitle("空白页率拆单")
        lock_resize(self)
        self.setMinimumWidth(520)
        lay = QVBoxLayout(self)

        head = QLabel("一单里混着「只需单面」和「需要双面」的文件时，单面文件各占一张纸、"
                      "背面全空。空白页率达到下面的比例阈值，或背面空白的张数达到下面的"
                      "张数阈值（满足一个就算），就把这一单拆成两次打："
                      "先打只需单面的文件 → 你把这叠取走 → 再打需要双面的文件。")
        head.setWordWrap(True)
        head.setStyleSheet("font-size: 11px; color: #7f8c8d;")
        lay.addWidget(head)

        g = QGroupBox("拆单条件")
        f = QFormLayout(g)
        self._ask = _GUI.ThemedCheckBox("达到阈值先问我（推荐）",
                                   theme_manager=theme_manager)
        self._ask.setChecked(bool(ask))
        self._ask.setToolTip("勾上：每次达到阈值都弹框，默认选「拆成两次」，可选「仍一次打完」；"
                             "不勾：达到阈值直接拆，不再问")
        f.addRow("问不问：", self._ask)

        self._th_manual = QSpinBox()
        _GUI._disable_spin_wheel(self._th_manual)
        self._th_manual.setRange(1, 100)
        self._th_manual.setSingleStep(5)
        self._th_manual.setSuffix(" %")
        self._th_manual.setValue(int(round(float(threshold_manual) * 100)))
        self._th_manual.setToolTip("不支持自动双面（需要手动翻纸）的机型：达到这个空白页率就拆。"
                                   "拆开后单面那叠不必白走第 2 趟（纸不省，省的是这一趟），"
                                   "所以阈值低一些")
        f.addRow("人工翻纸机型 ≥", self._th_manual)

        self._th_auto = QSpinBox()
        _GUI._disable_spin_wheel(self._th_auto)
        self._th_auto.setRange(1, 100)
        self._th_auto.setSingleStep(5)
        self._th_auto.setSuffix(" %")
        self._th_auto.setValue(int(round(float(threshold_auto) * 100)))
        self._th_auto.setToolTip("支持自动双面的机型：双面一次成型、不用翻纸，拆开只买「两叠"
                                 "分开、单面那叠先出来」（纸同样一张不多、一张不少），"
                                 "所以阈值高一些")
        f.addRow("自动双面机型 ≥", self._th_auto)

        self._min_blanks = QSpinBox()
        _GUI._disable_spin_wheel(self._min_blanks)
        self._min_blanks.setRange(0, 999)
        self._min_blanks.setSingleStep(5)
        self._min_blanks.setSuffix(" 张")
        try:
            _mb = max(0, min(999, int(min_blanks)))
        except (TypeError, ValueError):
            _mb = int(_GUI.blank_split.THRESHOLD_BLANKS)
        self._min_blanks.setValue(_mb)
        self._min_blanks.setToolTip("背面空白的纸张数达到这个数，就算比例没到也拆"
                                    "（0 = 不按张数触发）。比例与张数是「或」的关系。")
        f.addRow("或 空白页张数 ≥", self._min_blanks)

        self._note = QLabel("")
        self._note.setWordWrap(True)
        self._note.setStyleSheet("font-size: 11px; color: #7f8c8d;")
        f.addRow("", self._note)
        lay.addWidget(g)

        hint = QLabel("例：25 页单面 + 三个各 7~9 页的双面文件 ⇒ 38 张纸里有 27 张的背面是空的"
                      "（71%）。人工翻纸机型会拆成「先打那 25 张单面 → 取走 → 再打双面文件"
                      "（打完翻一次纸）」；自动双面机型同样拆，只是让单面那一叠先出来、"
                      "不用翻纸。两种机型纸都是一张不多、一张不少。"
                      "例：268 张里 60 张背面空（22%）—— 比例没到 40%，但张数够多也拆。"
                      "攒批整叠不适用这一项（整叠本来就要落机对账）。")
        hint.setWordWrap(True)
        hint.setStyleSheet("font-size: 11px; color: #7f8c8d;")
        lay.addWidget(hint)

        row = QHBoxLayout()
        self._btn_reset = QPushButton("恢复默认")
        self._btn_reset.setToolTip("40% / 60% / 30 张，且达到阈值先询问（保存后才生效）")
        self._btn_reset.clicked.connect(self._on_reset)
        row.addWidget(self._btn_reset)
        row.addStretch(1)
        btn_ok = QPushButton("保存")
        btn_ok.setDefault(True)
        btn_ok.clicked.connect(self.accept)
        row.addWidget(btn_ok)
        btn_cancel = QPushButton("取消")
        btn_cancel.clicked.connect(self.reject)
        row.addWidget(btn_cancel)
        lay.addLayout(row)
        self._btn_save, self._btn_cancel = btn_ok, btn_cancel

        self._auto_duplex = bool(auto_duplex)
        self._th_manual.valueChanged.connect(self._sync_note)
        self._th_auto.valueChanged.connect(self._sync_note)
        self._min_blanks.valueChanged.connect(self._sync_note)
        self._ask.toggled.connect(self._sync_note)
        self._sync_note()

    # ---- 现值 ----
    def values(self) -> tuple[bool, float, float, int]:
        """(ask, 人工翻纸阈值, 自动双面阈值, 空白页张数阈值) —— 前三个已归一成 0~1
        的小数，第四个是整数张数（0 = 不按张数触发），可直接落配置。"""
        def norm(v: int) -> float:
            try:
                x = float(v) / 100.0
            except Exception:
                return 0.40
            return min(1.0, max(0.01, x))
        return (bool(self._ask.isChecked()), norm(self._th_manual.value()),
                norm(self._th_auto.value()), max(0, min(999, int(self._min_blanks.value()))))

    def _sync_note(self, *_args) -> None:
        try:
            ask, th_manual, th_auto, mb = self.values()
            if self._auto_duplex:
                cur = "当前打印机是自动双面机型 —— 生效的是「自动双面机型」这一个阈值。"
            else:
                cur = "当前打印机需要手动翻纸 —— 生效的是「人工翻纸机型」这一个阈值。"
            cnt = ("空白页张数 ≥%d 张也算达到。" % mb) if mb > 0 else "按张数触发已关闭。"
            how = ("达到任一阈值会先弹框问一次（默认拆成两次）。"
                   if ask else "达到任一阈值直接拆，不再询问。")
            self._note.setText("%s\n%s\n%s" % (cur, cnt, how))
        except Exception:
            _GUI.logger.debug("同步空白页率拆单说明失败", exc_info=True)

    def _on_reset(self) -> None:
        try:
            self._ask.setChecked(True)
            self._th_manual.setValue(int(round(_GUI.blank_split.THRESHOLD_MANUAL * 100)))
            self._th_auto.setValue(int(round(_GUI.blank_split.THRESHOLD_AUTO * 100)))
            self._min_blanks.setValue(int(_GUI.blank_split.THRESHOLD_BLANKS))
            self._sync_note()
        except Exception:
            _GUI.logger.debug("恢复默认空白页率拆单失败", exc_info=True)


class BigJobGuardDialog(QDialog):
    """选项 → 设置 → 大作业保护：超大单怎么分批提交、什么时候拒打（2026-12-08 现场）。

    背景：220 页图文混排按「整单一个作业」提交时，HP LaserJet MFP M232 打出几十页后进
    「异常/已停止」，断电才恢复。这一页只管软件层能改、而且**不改画质**的两件事：

      · 分块提交：超过阈值面数就按每块 N 面、每块一个打印作业提交。单块作业体小、
        spooler 不积压；一块出问题不会把整单拖进错误态；块间留一点停顿让引擎走完纸。
      · 提交前查状态：打印机报卡纸/缺纸/门未关/离线（本地端口）时不往下发，避免
        70 单/小时的队列继续往堵住的口子加压。出纸中途才出错时只停后续分块，
        已经出来的纸按「部分出纸」记账（绝不整单重打）。

    ⚠ 手动双面（两趟翻纸）、攒批整叠、虚拟打印机**永远不分块** —— 这一条判在
      `pdf_printer.plan_job_chunks` 里，界面上不给开关，免得配置能把它改坏。
    """

    def __init__(self, parent=None, enabled: bool = True, threshold: int = 60,
                 chunk_sides: int = 40, pause_ms: int = 400, gate: bool = True,
                 theme_manager=None):
        super().__init__(parent)
        self._theme_manager = theme_manager
        self.setWindowTitle("大作业保护")
        lock_resize(self)
        self.setMinimumWidth(560)
        lay = QVBoxLayout(self)

        head = QLabel("超大单不再作为一个整作业提交：超过阈值就按块打印（一块的纸出完再发下一块），"
                      "提交前先看打印机状态。只影响「怎么送」，不改渲染分辨率、不改画质。")
        head.setWordWrap(True)
        head.setStyleSheet("font-size: 11px; color: #7f8c8d;")
        lay.addWidget(head)

        g = QGroupBox("分块提交")
        f = QFormLayout(g)
        self._enabled = _GUI.ThemedCheckBox("超过阈值的大单分块提交（推荐）",
                                       theme_manager=theme_manager)
        self._enabled.setChecked(bool(enabled))
        self._enabled.setToolTip("勾上：超过下面阈值的单会拆成若干个打印作业，一块的纸出完"
                                 "再发下一块（避免连着 StartDoc 让驱动把两个作业接着打）；"
                                 "不勾：整单一个作业（旧行为）")
        f.addRow("分块：", self._enabled)

        self._threshold = QSpinBox()
        _GUI._disable_spin_wheel(self._threshold)
        self._threshold.setRange(2, 5000)
        self._threshold.setSingleStep(10)
        self._threshold.setSuffix(" 面")
        self._threshold.setValue(max(2, int(threshold or 60)))
        self._threshold.setToolTip("整单面数超过它才分块（普通小单一个作业，行为完全不变）")
        f.addRow("超过多少面：", self._threshold)

        self._chunk = QSpinBox()
        _GUI._disable_spin_wheel(self._chunk)
        self._chunk.setRange(2, 400)
        self._chunk.setSingleStep(10)
        self._chunk.setSuffix(" 面/块")
        self._chunk.setValue(max(2, int(chunk_sides or 40)))
        self._chunk.setToolTip("每块最多多少面。双面会自动取偶数（否则跨块的正反面会配错），"
                               "手动双面/攒批/虚拟打印机不分块")
        f.addRow("每块多少面：", self._chunk)

        self._pause = QSpinBox()
        _GUI._disable_spin_wheel(self._pause)
        self._pause.setRange(0, 5000)
        self._pause.setSingleStep(100)
        self._pause.setSuffix(" ms")
        self._pause.setValue(max(0, int(pause_ms if pause_ms is not None else 400)))
        self._pause.setToolTip("上一块出完纸之后再额外多停一下（给引擎余量）；0 = 不等。"
                               "等上一块排空最长 180s，超时只记日志、不判失败")
        f.addRow("块间再停留：", self._pause)
        lay.addWidget(g)

        g2 = QGroupBox("提交前检查")
        f2 = QFormLayout(g2)
        self._gate = _GUI.ThemedCheckBox("打印机报错误/卡纸/缺纸/门未关时先不打（推荐）",
                                    theme_manager=theme_manager)
        self._gate.setChecked(bool(gate))
        self._gate.setToolTip("提交前读一次打印机状态位：「离线/不可用」只在 USB 等本地端口上"
                              "当作拒打理由（网络端口常因 SNMP 关闭误报，只记日志）")
        f2.addRow("状态检查：", self._gate)
        lay.addWidget(g2)

        hint = QLabel("例：220 面图文混排、每块 40 面 ⇒ 分 6 个作业依次提交（40/40/40/40/40/20），"
                      "每一块的纸出完才发下一块。已经出纸后才出错时只停后续分块，不会整单重打。"
                      "手动双面、攒批整叠、虚拟打印机永远不分块。")
        hint.setWordWrap(True)
        hint.setStyleSheet("font-size: 11px; color: #7f8c8d;")
        lay.addWidget(hint)

        row = QHBoxLayout()
        self._btn_reset = QPushButton("恢复默认")
        self._btn_reset.setToolTip("分块开、60 面起分、每块 40 面、停顿 400ms、查状态（保存后生效）")
        self._btn_reset.clicked.connect(self._on_reset)
        row.addWidget(self._btn_reset)
        row.addStretch(1)
        btn_ok = QPushButton("保存")
        btn_ok.setDefault(True)
        btn_ok.clicked.connect(self.accept)
        row.addWidget(btn_ok)
        btn_cancel = QPushButton("取消")
        btn_cancel.clicked.connect(self.reject)
        row.addWidget(btn_cancel)
        lay.addLayout(row)
        self._btn_save, self._btn_cancel = btn_ok, btn_cancel

        self._enabled.toggled.connect(self._sync_enabled)
        self._sync_enabled()

    # ---- 现值 ----
    def values(self) -> tuple[bool, int, int, int, bool]:
        """(分块开关, 起分阈值, 每块面数, 块间停顿 ms, 查不查状态)。"""
        return (bool(self._enabled.isChecked()), int(self._threshold.value()),
                int(self._chunk.value()), int(self._pause.value()),
                bool(self._gate.isChecked()))

    def _sync_enabled(self, *_args) -> None:
        """关掉分块时，三个分块参数灰掉 —— 灰掉的值不参与落盘（见 values 的调用方）。"""
        try:
            on = bool(self._enabled.isChecked())
            for w in (self._threshold, self._chunk, self._pause):
                w.setEnabled(on)
        except Exception:
            _GUI.logger.debug("同步大作业保护开关失败", exc_info=True)

    def _on_reset(self) -> None:
        try:
            self._enabled.setChecked(True)
            self._threshold.setValue(60)
            self._chunk.setValue(40)
            self._pause.setValue(400)
            self._gate.setChecked(True)
            self._sync_enabled()
        except Exception:
            _GUI.logger.debug("恢复默认大作业保护失败", exc_info=True)


_EXPORT_NAMES = (
    "BigJobGuardDialog",
    "BlankSplitDialog",
    "DefaultTaskOptionsDialog",
    "PrintScaleDialog",
    "PrintSpeedDialog",
    "PrinterDuplexCapabilityDialog",
)
