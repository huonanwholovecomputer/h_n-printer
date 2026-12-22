# -*- coding: utf-8 -*-
"""双面/补救 Worker：DuplexFlushWorker / DuplexRemedyWorker / SpeedCalibrationWorker / _DeferManualDuplex。

2026-12-22 单文件巨石拆分：自 gui.py 纯搬运。对外类名 / 行为不变。
依赖解析：gui.py 自定义的模块级名字 / 本地模块导入 / 测试会 monkeypatch 的名字通过 ``_GUI.<name>``
在调用时动态读取，保证测试 monkeypatch 与运行时重赋值语义等价；标准库与 PySide6 常规控件按需直接 import。
"""
from __future__ import annotations

import os
import threading
from PySide6.QtCore import QThread, Signal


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

class SpeedCalibrationWorker(QThread):
    """打印速度两点标定：打 1 张 + 10 张**空白页**（单面，不需要翻纸）→ 交给档案拟合。

    为什么走独立线程：两趟加起来常有一两分钟，主线程不能卡（否则界面假死、翻纸窗也不刷新）。
    空白页只费纸不费碳粉，所以标定成本就是 11 张纸。"""

    log = Signal(str)
    done = Signal(bool, str, list)      # (ok, msg, samples=[(张数, 秒数), ...])

    def __init__(self, printer_name: str, small: int = 1, large: int = 10, parent=None):
        super().__init__(parent)
        self._printer = printer_name
        self._small = small
        self._large = large

    def run(self):
        try:
            from pdf_printer import measure_print_speed_two_point
            ok, msg, samples = measure_print_speed_two_point(
                self._printer, small=self._small, large=self._large,
                on_log=lambda m: self.log.emit(m))
            self.done.emit(bool(ok), msg, samples or [])
        except Exception as e:
            self.done.emit(False, f"测速异常：{type(e).__name__}: {e}", [])


class _DeferManualDuplex(Exception):
    """内部控制流：本任务要并入手动双面批次，**不在这里打印/收尾**。

    为什么用异常：任务准备（转换/缓存）的代码在 try 块里，而 `continue` 会连带跑 finally
    的临时文件清理（批次合并还需要那份 PDF）。用这个哨兵跳出 try 最省事、也最不容易改坏
    原有的转换/缓存/出错分支。"""


class DuplexFlushWorker(QThread):
    """攒批模式：把**整个纸叠**的第 2 趟一次性打完（一轮只翻一次纸的落地处）。

    输入是主线程拼好的整叠（`duplex_stack.DuplexStack`：各单合并 PDF 的加入顺序 +
    各单的文件计划）。本类只做三件事：把各单 PDF 合成一份整叠文档 → 用
    `manual_duplex.plan_passes` 重建整叠页序 → `pdf_printer.print_plan_pass(which=2)`
    打第 2 趟。

    ⚠ 页序与 180° 补偿都**不在这里重新定义**：一律走 manual_duplex（页序唯一真相）与
    print_plan_pass（第 2 趟旋转的唯一落点）。这两处一旦各写一遍就必然打错页/打颠倒。
    """

    progress = Signal(int, int, str)
    log_message = Signal(str)
    done = Signal(bool, str, int)     # (ok, message, 第 2 趟打印面数)

    def __init__(self, stack, batch_dir: str, printer_name: str,
                 dpi: int = 0, paper: str = "",
                 scale_mode: str = _GUI.SCALE_FIT,
                 scale_percent: int = _GUI.SCALE_PERCENT_DEFAULT, parent=None):
        super().__init__(parent)
        self._stack = stack
        self._batch_dir = batch_dir
        self._printer_name = printer_name
        self._dpi = int(dpi or 0)
        # 纸张大小：与 PrintWorker 同源（全局默认），整叠第 2 趟也必须用同一张纸
        self._paper = (paper or "").strip()
        # 打印缩放：整叠第 2 趟的各单第 1 趟是**同一套缩放**打出来的，第 2 趟必须照抄，
        # 否则正反面一张缩成 80%、一张原大（页面对不齐、装订边错位）。
        self._scale_mode, self._scale_percent = _GUI.pdf_printer.normalize_scale(
            scale_mode, scale_percent)
        # L2-1：第 2 趟是否已进入打印循环（异常路径据此判断「可能已出纸」）
        self._pass2_started = False
        # L2-2：取消标志（closeEvent 先 cancel 再 wait）
        self._cancel = False

    def cancel(self):
        """请求尽快停下（退出/放弃整叠时用）。

        ⚠ 只能停在**阶段之间**：`print_plan_pass` 里没有中断钩子，已经进打印循环的
        那一趟不可能从这里打断 —— 那种情况按"崩溃"处理（inflight 痕迹留给重启判据，
        见 `DuplexStack.pass2_inflight`）。
        """
        self._cancel = True

    def run(self):
        import pdf_printer as _pp
        try:
            if self._cancel:
                self.log_message.emit("⏹ 整叠第 2 趟已取消（还没开始，未出纸）")
                return
            pdfs = self._stack.entry_pdfs(self._batch_dir)
            if not pdfs:
                self.done.emit(False, "纸叠里没有可打的单", 0)
                return
            missing = [p for p in pdfs if not os.path.isfile(p)]
            if missing:
                self.done.emit(
                    False, f"整叠源文件缺失 {len(missing)} 个（{os.path.basename(missing[0])} 等），"
                           f"无法打第 2 趟 —— 纸还在出纸槽里，请人工处理", 0)
                return
            # 页序**先**算（纯逻辑）：撤走项已由账本从 build_plan() 里剔除（只吃 active_plans）。
            # ⚠ 合并 PDF 仍然要合并**全部**各单：页序里的绝对页码是按 entry.page_count 累计的
            #   偏移，少合并一份文档会让后面所有页码整体前移 ⇒ 第 2 趟打到别的页上。
            plan = self._stack.build_plan()
            slots = plan.pass_slots(2)
            total = len(slots)
            if total <= 0:
                # 防御性：正常路径已在主窗口拦住（在叠张数 == 0 → 直接按成品收尾）。
                # 这里绝不去跑打印循环（白抽纸），也不谎称打成功（半成品当成品 = 白收钱）。
                self.done.emit(False, "第 2 趟无内容（没有要送的纸，未打印）", 0)
                return
            merged = os.path.join(self._batch_dir, "merged_pass2.pdf")
            present = _GUI._stack_present_sheet_count(self._stack)
            _flags = [bool(x) for x in plan.pass_rotate(2)]
            _n_rot = sum(1 for x in _flags if x)
            self.log_message.emit(
                f"▶ 攒批第 2 趟：{self._stack.count} 单 / {present} 张纸，逐张纸补偿："
                f"转 180° {_n_rot} 面、不转 {len(_flags) - _n_rot} 面")
            if self._cancel:
                self.log_message.emit("⏹ 整叠第 2 趟已取消（合并 PDF 前，未出纸）")
                return
            ok, msg = _pp.merge_pdfs(pdfs, merged)
            if not ok:
                self.done.emit(False, f"整叠合并失败：{msg}", 0)
                return

            def _on_side(cur: int, _total: int):
                lbl = slots[cur - 1].label if 0 < cur <= total else ""
                self.progress.emit(cur, total, f"正在打第 2 趟(整叠): {lbl} ({cur}/{total}面)")

            # second_rotate_180=True = **不做整趟压平**，让计划里每张纸的 rotate_second 生效
            # （2026-10-27 起 `print_plan_pass` 从 `plan.pass_rotate()` 取 `rotate_slots`）。
            # 旧写法传 `bool(self._stack.rotate)`：整叠一个开关 ⇒ 长边/短边混排只能拆叠，
            # 而拆叠在攒批里等于"另一个订单永远排不上队"（2026-10-28 事故）。
            if self._cancel:
                self.log_message.emit("⏹ 整叠第 2 趟已取消（进打印循环前，未出纸）")
                return
            self._pass2_started = True
            ok2, msg2 = _GUI.print_plan_pass(
                plan, merged, self._printer_name, 2,
                second_rotate_180=True,
                progress_callback=_on_side, dpi=self._dpi, paper=self._paper,
                scale_mode=self._scale_mode, scale_percent=self._scale_percent)
            if not ok2:
                # PARTIAL_MARKER 必须留在消息**开头**：主窗口用 is_partial(msg) 判
                # 「第 2 趟到底出没出过纸」；把文案拼到 marker 前面会让 startswith
                # 失效，半成品被记成「第 1 趟已完成」（L2-1）。
                _p2 = _pp.is_partial(msg2)
                self.done.emit(
                    False,
                    ((_pp.PARTIAL_MARKER if _p2 else "")
                     + "整叠第 2 趟失败："
                     + (_pp.strip_partial(msg2) if _p2 else msg2)),
                    total)
                return
            self.done.emit(True, f"整叠第 2 趟完成（{self._stack.count} 单 / "
                                 f"{present} 张纸 / {total} 面）", total)
        except Exception as e:
            import pdf_printer as _ppx
            # 打印已经开始后抛异常 ⇒ 出了几张纸无从得知。宁可当「可能出过纸」
            # （人工核对/整单重打），也绝不能记成 pass1_done 让操作员照补第 2 趟。
            _p2x = bool(getattr(self, "_pass2_started", False))
            self.done.emit(
                False,
                ((_ppx.PARTIAL_MARKER if _p2x else "")
                 + f"整叠第 2 趟异常：{type(e).__name__}: {e}"),
                0)


class DuplexRemedyWorker(QThread):
    """补打半成品（`DuplexRemedyDialog` 的动作落地）。

    mode="pass2"   ：只打第 2 趟 —— 纸还在出纸槽里，操作员把纸叠原样插回纸盘 2；
    mode="reprint" ：两趟重来 —— 先打第 1 趟，再走一遍人工翻纸确认，最后打第 2 趟。

    ⚠ 页序与 180° 补偿一律来自 `duplex_remedy.build_plan()`（内部仍是
      `manual_duplex.plan_passes`）与 `pdf_printer.print_plan_pass()`。
      本类绝不自己算第 2 趟该打哪一页 —— 那是 2026-10-18 串页事故的复现配方。
    """

    progress = Signal(int, int, str)
    log_message = Signal(str)
    flip_required = Signal(str, int)
    done = Signal(bool, str, str)      # (ok, message, 记录 id)

    FLIP_TIMEOUT_SEC = _GUI.PrintWorker.FLIP_TIMEOUT_SEC
    FLIP_GRACE_SEC = 20

    def __init__(self, record: dict, mode: str = "pass2", printer_name: str = "",
                 paper: str = "", dpi: int = 0,
                 scale_mode: str | None = None,
                 scale_percent: int | None = None, parent=None):
        super().__init__(parent)
        self._rec = dict(record or {})
        self._rid = str(self._rec.get("id") or "")
        self._mode = "reprint" if str(mode).strip().lower() == "reprint" else "pass2"
        self._printer_name = (printer_name or str(self._rec.get("printer") or "")).strip()
        self._paper = (paper or str(self._rec.get("paper") or "")).strip()
        self._dpi = int(dpi or self._rec.get("dpi") or 0)
        # 打印缩放：**记录值优先**（补打的是当时那叠纸，必须与第 1 趟同一套缩放，
        # 否则背面比正面小/大一圈，页面对不齐）。调用方没给（None）才回落台账记录；
        # 注意 fit/100 是**有效值**，不能用 `or` 判空 —— 那会把显式传入的 fit 当成没给。
        _mode_in = scale_mode if scale_mode is not None else self._rec.get("scale_mode")
        _pct_in = scale_percent if scale_percent is not None else self._rec.get("scale_percent")
        self._scale_mode, self._scale_percent = _GUI.pdf_printer.normalize_scale(
            _mode_in, _pct_in)
        self._flip_event = threading.Event()
        self._flip_continue = False
        self._cancelled = False
        # 这一轮补救有没有真的往打印机送过面 —— 决定失败时 stage 要不要升级：
        # 第 2 趟只要开打过（哪怕只出了一张），这叠纸背面就不全了，
        # 再"补打第 2 趟"只会把背面重复印在错页上，只能整单重打或作废。
        self._printed_any = False

    def cancel(self):
        self._cancelled = True
        self._flip_event.set()

    def confirm_flip(self, cont: bool) -> None:
        self._flip_continue = bool(cont)
        self._flip_event.set()

    def _print_pass(self, plan, pdf: str, which: int):
        slots = plan.pass_slots(which)
        total = len(slots)

        def _on_side(cur: int, _total: int):
            # 第一面真的开始送印才算"动过这叠纸"：一次都没送出去就失败（驱动直接拒、
            # 队列没建起来）时不该升级 stage，否则会把「还能补第 2 趟」误锁成整单重打。
            self._printed_any = True
            lbl = slots[cur - 1].label if 0 < cur <= total else ""
            self.progress.emit(cur, total, f"正在补打第 {which} 趟: {lbl} ({cur}/{total}面)")

        self.log_message.emit(
            f"▶ 第 {which} 趟：{total} 面 / {plan.sheet_count} 张纸 → {self._printer_name or '(默认)'}")
        # second_rotate_180=True = 不做整趟压平，让计划里每张纸的 rotate_second 生效
        # （与 DuplexFlushWorker 同一口径；第 2 趟的旋转只由 print_plan_pass 落地）。
        return _GUI.print_plan_pass(
            plan, pdf, self._printer_name, which,
            second_rotate_180=True,
            progress_callback=_on_side, dpi=self._dpi,
            landscape_fill=bool(self._rec.get("landscape_fill", True)),
            paper=self._paper,
            scale_mode=self._scale_mode,
            scale_percent=self._scale_percent)

    def _ask_flip(self, plan) -> bool:
        p1 = " ".join("空白" if p is None else str(p) for p in plan.pass_pages(1))
        p2 = " ".join("空白" if p is None else str(p) for p in plan.pass_pages(2))
        text = (
            f"整单重打：第 1 趟已完成，出纸槽里应有 {plan.sheet_count} 张纸（{p1}）。\n\n"
            "1. 不改变方向，从出纸槽中取出纸叠。不要丢弃空白页面。\n"
            "2. 保持相同方向，将纸叠插入纸盘 2，使已打印面朝下。\n"
            "     （不要翻面、不要重排）\n"
            f"3. 点「继续打第 2 趟」——随后打印 {p2}。\n\n"
            "⚠ 翻纸期间不要让别的打印任务插进来：第 2 趟要接着这叠纸打，中间插单就会串页。"
        )
        # 与 PrintWorker._ask_operator_to_flip 同一条坑：整单重打的第 1 趟还在等出纸时
        # 操作员就可能已经在闸门到点后点了「继续」，这里不许把它抹掉。
        self.log_message.emit(f"⏸ 等待人工翻纸（最多 {self.FLIP_TIMEOUT_SEC // 60} 分钟）…")
        self.flip_required.emit(text, self.FLIP_TIMEOUT_SEC)
        if self._flip_event.is_set():
            if self._cancelled:
                return False
            self.log_message.emit(
                "▶ 翻纸已提前确认 —— 直接打第 2 趟" if self._flip_continue
                else "⏭ 翻纸已提前选择跳过 —— 本次重打中止（半成品记录保留）")
            return bool(self._flip_continue)
        if not self._flip_event.wait(self.FLIP_TIMEOUT_SEC + self.FLIP_GRACE_SEC):
            self.log_message.emit("⚠ 翻纸提示长时间无人确认 → 本次重打中止（半成品记录保留）")
            return False
        if self._cancelled:
            return False
        return bool(self._flip_continue)

    def _ask_pass2(self, plan) -> bool:
        """补打第 2 趟前的就位确认：纸必须在纸盘 2 里、且顺序与第 1 趟一致。

        没有这道确认就会"对着空纸盘打背面"：纸从出纸槽取出来后没人放回纸盘 2，
        打印机照样吐出 N 张背面页 —— 那就从"半成品"变成"半成品 + 一叠背面废纸"。
        所以补打与正常第 2 趟一样，必须由人点按钮放行。
        """
        p1 = " ".join("空白" if p is None else str(p) for p in plan.pass_pages(1))
        p2 = " ".join("空白" if p is None else str(p) for p in plan.pass_pages(2))
        text = (
            f"补打第 2 趟：这叠纸的第 1 趟已经打过了（{p1}，共 {plan.sheet_count} 张）。\n\n"
            "1. 把这叠纸从出纸槽取出 —— 不要翻面、不要重排、不要丢空白页。\n"
            "2. 原样放进纸盘 2：已打印的那一面朝下。\n"
            f"3. 点「▶ 继续打第 2 趟」——随后打印背面 {p2}。\n\n"
            "⚠ 顺序必须与第 1 趟完全一致：动过顺序就会串页，只能整单重打或作废。"
        )
        # 同上：补打的就位确认也可能被提前点掉（闸门到点就点），不许在这里抹掉。
        self.log_message.emit(f"⏸ 请把纸叠放进纸盘 2，然后点「继续打第 2 趟」（最多 {self.FLIP_TIMEOUT_SEC // 60} 分钟）…")
        self.flip_required.emit(text, self.FLIP_TIMEOUT_SEC)
        if self._flip_event.is_set():
            if self._cancelled:
                return False
            self.log_message.emit(
                "▶ 纸已就位（提前确认）—— 直接补打第 2 趟" if self._flip_continue
                else "⏭ 已取消本次补打（提前选择跳过）—— 半成品记录保留")
            return bool(self._flip_continue)
        if not self._flip_event.wait(self.FLIP_TIMEOUT_SEC + self.FLIP_GRACE_SEC):
            self.log_message.emit("⚠ 长时间无人确认 → 本次补打中止（半成品记录保留，随时可再试）")
            return False
        if self._cancelled:
            return False
        return bool(self._flip_continue)

    def run(self):
        rid = self._rid
        rec = self._rec
        if not self._printer_name:
            self.done.emit(False, "没有可用的打印机（记录里也没写）", rid)
            return
        if not _GUI.duplex_remedy.pdf_available(rec):
            self.done.emit(False, "半成品 PDF 已不存在 → 只能整单重打或作废", rid)
            return
        try:
            plan = _GUI.duplex_remedy.build_plan(rec)
        except Exception as e:
            self.done.emit(False, f"页序重建失败：{type(e).__name__}: {e}", rid)
            return
        pdf = str(rec.get("pdf") or "")
        try:
            if self._mode == "reprint":
                ok1, msg1 = self._print_pass(plan, pdf, 1)
                if not ok1:
                    self.done.emit(False, f"整单重打：第 1 趟失败：{msg1}", rid)
                    return
                w = _GUI.wait_for_output(self._printer_name, pages=plan.sheet_count)
                self.log_message.emit(
                    f"  → 第 1 趟出纸（队列 {w['queue_seconds']}s + 余量 {w['margin_seconds']}s）："
                    f"应有 {plan.sheet_count} 张纸")
                if self._cancelled:
                    self.done.emit(False, "已取消（第 1 趟已打出，纸叠是半成品）", rid)
                    return
                if not self._ask_flip(plan):
                    self.done.emit(False, "整单重打：翻纸未确认（第 1 趟已打出，纸叠是半成品）", rid)
                    return
            else:
                # 只补第 2 趟：纸还躺在出纸槽里，先让人把它放回纸盘 2 再打。
                if not self._ask_pass2(plan):
                    self.done.emit(False, "补打第 2 趟：未确认纸已放回纸盘 2 → 没有出纸（记录保留）", rid)
                    return
            ok2, msg2 = self._print_pass(plan, pdf, 2)
            if not ok2:
                self.done.emit(False, f"第 2 趟失败：{msg2}", rid)
                return
            _what = "整单重打完成" if self._mode == "reprint" else "补打第 2 趟完成"
            self.done.emit(True, f"{_what}（{plan.sheet_count} 张纸）", rid)
        except Exception as e:
            self.done.emit(False, f"补救异常：{type(e).__name__}: {e}", rid)


_EXPORT_NAMES = (
    "DuplexFlushWorker",
    "DuplexRemedyWorker",
    "SpeedCalibrationWorker",
    "_DeferManualDuplex",
)
