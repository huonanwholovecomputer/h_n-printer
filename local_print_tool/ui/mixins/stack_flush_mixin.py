# -*- coding: utf-8 -*-
"""MainWindow · 攒批第 2 趟收尾 Mixin（G10c）：整叠第 2 趟开打 / 出纸收尾 / 放弃与关窗 / 落机对账 / 保活与闸门。

2026-12-22 单文件巨石拆分：自 gui.py MainWindow 纯搬运（方法体零改动）。
依赖契约：只依赖 self（MainWindow 实例状态）与 gui.py 模块级名字（经 _GUI.<name> 动态读取）。
"""
from __future__ import annotations

import os
import tempfile
import time
import paths

import sys as _sys
_GUI = _sys.modules.get("gui")
if _GUI is None or not hasattr(_GUI, "APP_VERSION"):
    _GUI = _sys.modules.get("__main__")
if _GUI is None or not hasattr(_GUI, "APP_VERSION"):
    class _GuiProxy:
        """gui 模块尚未注册进 sys.modules 时延迟解析。"""
        def __getattr__(self, name):
            mod = _sys.modules.get("gui") or _sys.modules.get("__main__")
            return getattr(mod, name)
    _GUI = _GuiProxy()

class StackFlushMixin:
    """整叠第 2 趟开打 / 收尾 / 放弃与关窗 / 落机对账 / 保活与闸门。"""

    def _on_stack_flush(self):
        """人工确认已把整叠搬回进纸盒 → 打整个纸叠的第 2 趟。"""
        if self._stack_flush_worker is not None and self._stack_flush_worker.isRunning():
            return                      # 已经在打：窗口归 worker 管，别动它
        if self._stack_busy():
            self._log("⚠ 打印机正在忙（还有第 1 趟在打），等它结束再打第 2 趟")
            self._refresh_stack_queue()   # 列表按钮回到可点状态（别停在假的"打印中"）
            return
        if not self._stack.entries:
            self._log("🖐 纸叠是空的（没有待打第 2 趟的单），第 2 趟不启动")
            self._refresh_stack_queue()
            return
        present = self._stack_present_sheets()
        slots = self._stack_second_pass_slots()
        if present <= 0 or slots == 0:
            # 第 2 趟无内容（整叠全是单面成品 / 含内容的项已被裁掉）：**根本不启动打印循环**
            # —— 否则只会白抽一遍纸，而且 done 回调会把成品当半成品。
            self._finish_empty_stack_second_pass()
            return
        # L2-5：口径对账 —— 「出纸槽占用数 present」必须等于「第 2 趟实际要送的槽位 slots」。
        # present_sheet_count 把第 1 趟失败的单也算在内（duplex_stack.py:744-771 不排除
        # STATE_FAILED），而 build_plan() 只送 active 单的背面（duplex_stack.py:892-935
        # 跳过 STATE_FAILED）⇒ 有失败单时 present > slots：进纸盒里到底几张、哪几张属于
        # 这叠无法确认，继续打就是整叠错位（第 2 趟打到别人的纸 / 漏页）。这里必须拦，
        # 不能只告警继续 —— 错位的纸是物理损失，没有"事后对账"能补回来。
        if slots > 0 and present != slots:
            _failed_n = sum(1 for e in self._stack.entries
                            if str(getattr(e, "state", "") or "") == _GUI.duplex_stack.STATE_FAILED)
            _manifest = _GUI.duplex_stack.manifest_path(self._stack_batch_dir())
            self._log(f"🛑 拒绝启动整叠第 2 趟：口径对不上 —— 出纸槽占用 {present} 张"
                      f"（含第 1 趟失败 {_failed_n} 单），但第 2 趟只该送 {slots} 张；"
                      f"进纸盒里到底有几张无法确认，先人工核对清单：{_manifest}")
            _GUI.QMessageBox.warning(
                self, "第 2 趟页数对不上，已拒绝启动",
                f"出纸槽按台账应有 {present} 张（含第 1 趟失败 {_failed_n} 单的纸），\n"
                f"但第 2 趟只该送 {slots} 张 —— 两者不一致，说明有单的第 1 趟没打全。\n\n"
                f"继续打会整叠错位（第 2 趟打到别人的纸或漏页），所以这次不启动。\n"
                f"请先人工核对出纸槽里的纸；必要时用「⚠ 半成品补救」整单重打。\n\n"
                f"清单：{_manifest}")
            self._refresh_stack_queue()
            return
        # 落机对账闸门：启动 worker **之前**必须确认进纸盒里就是这 M 张（见方法注释）
        if not self._stack_reconcile_gate():
            self._refresh_stack_queue()   # 点了「否」= 这次不打，纸叠原样保留、按钮照旧可用
            return
        bdir = self._stack_batch_dir()
        self._log(f"▶ 开始打整叠第 2 趟：{self._stack.count} 单 / "
                  f"{present} 张纸（第 1 趟共 {self._stack_original_sheets()} 张，"
                  f"已取走 {self._stack_taken_sheets()} 张；"
                  f"{'长边旋转 180° 补偿' if self._stack.rotate else '短边不旋转'}）")
        # 冻结本次要收尾的整叠：第 2 趟期间即使有别的 entry 混进 _stack.entries，
        # 也不会被 _on_stack_flush_done 当成成品一起收尾（半成品当成品 = 白收钱 + 账目错）
        self._stack_flush_snapshot = list(self._stack.entries)
        # 整叠第 2 趟物理上只有一个 DEVMODE：各单第 1 趟的纸张**全部一致**才沿用它，
        # 混合/未知一律走驱动默认纸（各单的 paper 由 `_print_stack_pass1` 按
        # "整单是否全是表格/图片"写进清单，见 `PrintWorker._paper_for`）。
        _papers = {str(getattr(e, "paper", "") or "") for e in self._stack.entries}
        _mixed_papers = len(_papers) > 1
        _flush_paper = _papers.pop() if len(_papers) == 1 else ""
        if _mixed_papers:
            self._log("⚠ 整叠各单第 1 趟的纸张不一致（表格/图片与 Word/PDF 混排）"
                      " —— 第 2 趟按驱动默认纸打印，请确认纸盒里是同一规格的纸")
        w = _GUI.DuplexFlushWorker(self._stack, bdir, self._config.printer_name,
                              dpi=self._config.render_dpi)
        # 纸张大小用属性赋值而不是构造关键字，因为验收脚本里的 DuplexFlushWorker 桩
        # 只认 (stack, batch_dir, printer_name, dpi)；真实类在 __init__ 里总会建好
        # self._paper（默认 "" = 沿用打印机默认纸）。缩放同理：整叠第 2 趟必须与各单
        # 第 1 趟同一套缩放（正反面一张缩、一张不缩 ⇒ 页面对不齐）。
        if hasattr(w, "_paper"):
            w._paper = _flush_paper
        if hasattr(w, "_scale_mode"):
            w._scale_mode, w._scale_percent = self._config.print_scale()
        w.progress.connect(self._on_progress)
        w.log_message.connect(self._log)
        w.done.connect(self._on_stack_flush_done)
        self._stack_flush_worker = w
        self._progress_bar.setValue(0)
        # L2-2：第 2 趟开打**之前**落 inflight 痕迹并落盘 —— 顺序不能反（先 start 再落盘
        # 的话"start 之后、落盘之前"被强杀就丢掉痕迹，重启仍会整叠重打 = 重复出纸）。
        try:
            self._stack.mark_pass2_inflight()
            _GUI.duplex_stack.save_manifest(bdir, self._stack)
        except Exception as _e_inf:
            self._log(f"⚠ 第 2 趟 inflight 痕迹落盘失败（{type(_e_inf).__name__}: {_e_inf}）"
                      " —— 崩溃后无法识别「上次第 2 趟可能只打了一半」，请留意")
        w.start()
        self._refresh_stack_queue()       # 列表立刻切到「正在打整叠第 2 趟」+ 按钮禁用

    def _finish_stack_progress(self, text: str = ""):
        """整叠处理完毕（放弃 / 第 2 趟失败 / 无第 2 趟内容）→ 进度条打到 100%。

        攒批单的进度分母是「纸张数 × 2」（两趟都要打），只打完第 1 趟自然停在 50%；但这一叠
        既然不再处理了，半格进度会让人以为还在进行中（2026-10-23 用户截图：放弃整叠之后
        进度条停在 50%）。这里把它收成满格，状态栏写明结局（`text` 为空时只动进度条）。
        """
        bar = getattr(self, "_progress_bar", None)
        if bar is not None:
            bar.setMaximum(100)
            bar.setValue(100)
        label = getattr(self, "_status_label", None)
        if text and label is not None:
            label.setText(text)

    def _keep_stack_stall(self, entries: list, bdir: str, reason: str,
                          stage: str = "") -> dict | None:
        """把「整叠第 2 趟失败」的半成品落进「半成品补救」台账；返回记录，失败返回 None。

        留的是什么：整叠合并 PDF 的副本（各单 PDF 按加入顺序再拼一遍，页号偏移与
        `duplex_stack.file_plans()` 完全一致）+ 每单的任务快照 + 页序参数。补救窗据此
        只补第 2 趟（`plan_passes` 重建页序，不另算一套配对）。

        为什么不让它返回 None 就静默失败：返回 None 时调用方会退回旧口径（按失败上报 +
        删批次目录）。那条路对顾客是"钱收了、纸没有"，所以失败时至少要留一行日志说明。

        任何异常都吞掉并返回 None —— 补救台账是**附加**能力，不能因为它坏了就连累收尾。
        """
        try:
            import pdf_printer as _pp
            pdfs = list(self._stack.entry_pdfs(bdir))
            missing = [p for p in pdfs if not os.path.isfile(p)]
            if not pdfs or missing:
                self._log(f"⚠ 攒批半成品台账：各单 PDF 不全（缺 {len(missing)} 份）"
                          " → 只能按失败收尾")
                return None
            rid = _GUI.duplex_remedy.make_id([r.get("id") for r in _GUI.duplex_remedy.load_all()])
            merged = os.path.join(
                tempfile.gettempdir(),
                f"hn_stack_stall_{os.getpid()}_{int(time.time() * 1000)}.pdf")
            _mok, _mmsg = _pp.merge_pdfs(pdfs, merged)
            if not _mok:
                self._log(f"⚠ 攒批半成品台账：合并 PDF 失败（{_mmsg}）→ 只能按失败收尾")
                return None
            pdf_copy = _GUI.duplex_remedy.keep_pdf(merged, rid)
            try:
                os.remove(merged)
            except OSError:
                pass
            if not pdf_copy:
                self._log("⚠ 攒批半成品台账：半成品 PDF 没能存进台账目录"
                          " → 只能按失败收尾")
                return None
            plan = self._stack.build_plan()
            items = []
            for _e in entries:
                for _t in (_e.tasks or []):
                    if not isinstance(_t, dict):
                        continue
                    _it = dict(_t)
                    _it.setdefault("tab_key", str(getattr(_e, "tab_key", "") or ""))
                    items.append(_it)
            _papers = {str(getattr(_e, "paper", "") or "") for _e in entries}
            _file_plans = self._stack.file_plans()
            # 2026-12-28 审查：本叠已逐文件记录 second_rotate，补救台账不能再写 fixed。
            # 只有整份清单都没有逐文件标志（旧清单）时才退回整叠固定值；有逐文件标志时
            # 用 per_file，缺失的那几条由 second_rotate_180 兜底。
            _has_plan_rotate = any(
                getattr(_fp, "second_rotate", None) is not None for _fp in _file_plans)
            _rotate_fallback = (True if getattr(self._stack, "rotate", None) is None
                                else bool(self._stack.rotate))
            rec = _GUI.duplex_remedy.make_record(
                # stage 由调用方按「第 2 趟有没有真出过纸」判（见 _on_stack_flush_done）；
                # 没给就按 reason 里的 PARTIAL_MARKER 兜底 —— 有 marker = 真出过纸
                # （pdf_printer.py:21-45），这叠只能整单重打。
                stage=(stage or (_GUI.duplex_remedy.STAGE_PASS2_PARTIAL
                                 if _pp.is_partial(reason)
                                 else _GUI.duplex_remedy.STAGE_PASS1_DONE)),
                reason=reason,
                printer=self._config.printer_name,
                # 补救要按"原样"补第 2 趟：各单纸张一致才沿用，混合走驱动默认纸
                paper=(_papers.pop() if len(_papers) == 1 else ""),
                scale_mode=self._config.print_scale()[0],
                scale_percent=self._config.print_scale()[1],
                rotate_mode=(_GUI.duplex_remedy.ROTATE_PER_FILE if _has_plan_rotate
                             else _GUI.duplex_remedy.ROTATE_FIXED),
                rotate=_rotate_fallback,
                first=self._stack.first,
                reverse_second=self._stack.reverse_second,
                second_rotate_180=_rotate_fallback,
                sheet_count=plan.sheet_count,
                total_sides=plan.total_sides,
                file_plans=_file_plans,
                items=items,
                pdf=pdf_copy,
            )
            rec["id"] = rid
            saved = _GUI.duplex_remedy.add(rec)
            if not saved or not str(saved.get("id") or ""):
                self._log("⚠ 攒批半成品台账：写入失败 → 只能按失败收尾")
                return None
            return saved
        except Exception as e:
            self._log(f"⚠ 攒批半成品台账记录失败（{type(e).__name__}: {e}）→ 只能按失败收尾")
            return None

    def _clear_stack_pass2_inflight(self, reason: str = "") -> None:
        """清掉「这一叠正在打第 2 趟」的痕迹并立刻落盘（L2-2）。

        调用点只有三处：第 2 趟收尾（成功/失败）、取消/退出。必须落盘，否则
        下次启动会误报「上次第 2 趟可能只打了一半」；反过来漏清则更糟：
        操作员会按"半成品"处理一叠其实已经打完的纸。
        """
        try:
            st = getattr(self, "_stack", None)
            if st is None or not getattr(st, "pass2_inflight", None):
                return
            st.clear_pass2_inflight()
            bdir = self._stack_batch_dir()
            if bdir and os.path.isdir(bdir):
                _GUI.duplex_stack.save_manifest(bdir, st)
        except Exception as e:
            self._log(f"⚠ 清除第 2 趟 inflight 痕迹失败（{type(e).__name__}: {e}）")

    def _cancel_stack_flush(self, timeout_ms: int = 8000) -> bool:
        """先请求整叠第 2 趟停下、再等线程（L2-2）；返回 True = 线程确实结束。

        旧写法只 `wait(8000)` 然后直接放弃：worker 还可能在打印循环里，进程退出时
        QThread 被销毁 —— 既没有"取消"语义，也没机会清掉 inflight 痕迹。
        等不到（已进 spooler 的那一趟停不下）就**保留**痕迹：那正是"上次第 2 趟
        可能只打了一半"该被认出来的现场。
        """
        w = getattr(self, "_stack_flush_worker", None)
        if w is None:
            return True
        try:
            w.cancel()
        except Exception as e:
            self._log(f"⚠ 请求整叠第 2 趟取消失败（{type(e).__name__}: {e}）")
        ended = True
        try:
            if w.isRunning():
                self._log("⏳ 等待整叠第 2 趟打印线程结束…")
                ended = bool(w.wait(int(timeout_ms)))
        except Exception as e:
            self._log(f"⚠ 等待整叠第 2 趟线程失败（{type(e).__name__}: {e}）")
            ended = False
        if ended:
            self._clear_stack_pass2_inflight("已取消/退出")
            self._log("⏹ 整叠第 2 趟线程已结束（第 2 趟 inflight 痕迹已清）")
        else:
            self._log("⚠ 整叠第 2 趟线程没在超时内停下 —— 清单保留 inflight 痕迹，"
                      "下次启动会提示「上次第 2 趟可能只打了一半」，请人工核对出纸槽")
        return ended

    def _on_stack_flush_done(self, ok: bool, msg: str, sides: int):
        """整叠第 2 趟结束（成功/失败）→ 统一收尾所有单的任务。

        **这里是整叠唯一的收尾落点**（第 2 趟成功/失败、放弃整叠、"第 2 趟无内容"都汇到
        这里）——收尾口径只此一处，少一条分支就少一类"两份口径"的 bug。
        因此"逐单判成品"也放在这里（见下），不要在别处再开一条 `_finish_stack_entries` 调用。
        """
        try:
            self._stack_flush_worker = None
            # L2-2：第 2 趟走到结束路径（成功/失败）⇒ 清掉 inflight 痕迹并落盘。
            # 不等 discard_batch：失败时目录会保留（证据），痕迹不清下次启动会误报。
            self._clear_stack_pass2_inflight()
            # 用第 2 趟开始时的快照收尾（而非当下的 _stack.entries）：第 2 趟期间混进来的
            # 新单只打了第 1 趟，绝不能按成品 report_success（🔴-3 的第二道防线）
            entries = list(self._stack_flush_snapshot or self._stack.entries)
            self._stack_flush_snapshot = []
            if ok:
                self._log(f"✅ {msg}")
            else:
                self._log(f"✗ {msg}")
                self._log("⚠ 整叠第 2 趟未正常完成：出纸槽里的纸可能是半成品，请人工核对")
            final_msg = (msg if ok else
                         f"攒批第 2 趟失败：{msg} —— 整叠是半成品，请人工处理")
            empty_pass2 = (self._stack_second_pass_slots() == 0)
            bdir = self._stack_batch_dir()
            # 🔴-B1（2026-11-10 体检）：第 2 趟失败**不再删证据、不再判失败**。
            # 旧写法失败与成功走同一段收尾：`_finish_stack_entries(entries, False, …)` 之后
            # 无条件 `discard_batch(bdir)` —— 把整叠清单与各单 PDF 当场删掉，然后按失败上报
            # 云端（云端重推 ⇒ 已出过的纸再出一遍）。纸在出纸槽里、PDF 已经没了、
            # 也没有任何补打入口：手动双面那条路径早有 `_keep_stall`，攒批这条反而是"毁尸灭迹"。
            # 现在失败先落「半成品补救」台账（整叠合并件 + 每单任务快照），清单与批次目录都留着，
            # 由补救窗决定补打第 2 趟 / 整单重打 / 作废。
            _stalled_rec = None
            if not ok:
                # 🔴-B1（L2-1）：stage 不许再硬编码「第 1 趟已完成」。
                # print_pdf 只在 StartPage 真执行过之后才给消息加 PARTIAL_MARKER
                # （pdf_printer.py:21-45）⇒ 有 marker = 第 2 趟真的出过纸，纸叠作废，
                # 只能整单重打（pass2_partial）；没 marker = 一张都没出，纸叠完好，
                # 仍然可以只补第 2 趟（pass1_done）。
                # 判据用**原始信号 msg**，不用 final_msg：后者是给人看的文案。
                _p2_partial = _GUI.pdf_printer.is_partial(msg)
                _stalled_rec = self._keep_stack_stall(
                    entries, bdir, str(final_msg),
                    stage=(_GUI.duplex_remedy.STAGE_PASS2_PARTIAL if _p2_partial
                           else _GUI.duplex_remedy.STAGE_PASS1_DONE))
            if _stalled_rec is not None:
                self._log("⚠ 整叠是半成品 —— 已记入「半成品补救」"
                          f"（{_stalled_rec.get('id')}）：清单与各单 PDF 都留着，"
                          "可稍后「补打第 2 趟」或「整单重打」")
                for _entry in entries:
                    _used: set[int] = set()
                    for _t in (_entry.tasks or []):
                        _job = self._find_job_for_stack_task(_entry, _t, used=_used)
                        if _job is not None:
                            _used.add(id(_job))
                            _job.remedy_pending = str(_stalled_rec.get("id") or "")
                self._save_config()
            elif ok and empty_pass2:
                self._finish_stack_entries_split(entries, final_msg)
            else:
                self._finish_stack_entries(entries, ok, final_msg)
            self._stack.clear()
            if _stalled_rec is None:
                _GUI.duplex_stack.discard_batch(bdir)
            self._sync_stack_button()
            # 这一叠到此为止（成功/失败都不再有第 2 趟进度）→ 进度条收满格
            self._finish_stack_progress(
                "" if ok else f"⏹ 攒批未完成：{str(msg)[:70]}")
            if not ok:
                # 🔴-B1：落了台账的那一叠**没有**按失败上报 —— 文案不能再这么说，
                # 否则操作员会以为订单已经判死、去重下单（其实是可补救的）。
                if _stalled_rec is not None:
                    _GUI.QMessageBox.warning(
                        self, "攒批第 2 趟失败（已留证据，可补救）",
                        f"{msg}\n\n出纸槽/纸盘里的纸可能是半成品，请人工核对。\n"
                        f"这一叠没有按失败上报：清单和各单 PDF 都留着，"
                        f"请用 选项 → ⚠ 半成品补救… 选择「补打第 2 趟 / 整单重打 / 作废」。")
                else:
                    _GUI.QMessageBox.warning(
                        self, "攒批第 2 趟失败",
                        f"{msg}\n\n出纸槽/纸盘里的纸可能是半成品，请人工核对后再处理。\n"
                        f"相关打印任务已按失败上报（未标记完成）。")
        finally:
            self._drain_stack_wait_queue()
            # 打印列表（2026-11-23）：整叠第 2 趟收尾（成功/失败/放弃）之后，队首的下一批开打。
            if getattr(self, "_print_queue", None):
                _GUI.QTimer.singleShot(600, lambda: self._drain_print_queue("整叠第 2 趟收尾"))

    def _on_stack_abandon(self, interactive: bool = True):
        """放弃整叠：第 1 趟的纸已是半成品，撤销不了；按失败收尾并清掉清单。

        `interactive=False`：调用方**已经问过**了（关闭列表 / 关攒批模式的三选确认里
        选了「放弃整叠」），别再弹第二个 Yes/No 框 —— 双重确认会让人以为第一次没生效。
        """
        if not self._stack.entries:
            self._refresh_stack_queue()
            return
        n, sheets = self._stack.count, self._stack_present_sheets()
        if interactive:
            reply = _GUI.QMessageBox.question(
                self, "放弃整叠",
                f"当前纸叠有 {n} 个打印任务 / {sheets} 张纸（只打了第 1 趟）。\n\n"
                f"放弃后这些任务不会标记完成、也不会打第 2 趟，"
                f"出纸槽里的纸需要人工处理（可自行丢回纸盘再用或作废）。\n\n确定放弃吗？",
                _GUI.QMessageBox.Yes | _GUI.QMessageBox.No, _GUI.QMessageBox.No)
            if reply != _GUI.QMessageBox.Yes:
                self._log("🖐 已取消「放弃整叠」—— 纸叠原样保留，可以继续打第 2 趟")
                self._refresh_stack_queue()
                return
        entries = list(self._stack.entries)
        bdir = self._stack_batch_dir()
        self._log(f"⏭ 放弃整叠：{n} 单 / {sheets} 张纸（半成品）")
        self._finish_stack_entries(entries, False,
                                   "攒批被人工放弃（只打了第 1 趟，纸是半成品）")
        # 放弃 = 这一叠处理完了：进度条不能停在「第 1 趟打完的 50%」（用户截图反馈），
        # 状态栏同时写明结局，免得被读成"还在打印"
        self._finish_stack_progress(f"⏹ 已放弃整叠：{n} 单 / {sheets} 张纸按失败收尾")
        self._stack.clear()
        self._stack_flush_snapshot = []
        _GUI.duplex_stack.discard_batch(bdir)
        self._sync_stack_button()
        # 排队等第 1 趟的攒批单：整叠已被放弃 ⇒ 一并取消（不是打了一半的纸，
        # 文件仍在各自标签页里，操作员可重新点「开始打印」）。
        if self._stack_entry_wait:
            n_q = len(self._stack_entry_wait)
            self._stack_entry_wait.clear()
            self._log(f"🖐 放弃整叠：另有 {n_q} 个排队等第 1 趟的攒批单已取消"
                      f"（文件还在对应标签页，可重新点「开始打印」）")
        self._refresh_stack_queue()
        self._drain_stack_wait_queue()

    def _confirm_stack_close(self, purpose: str = "关闭攒批列表") -> str:
        """纸叠还没打第 2 趟时，"关闭列表 / 关掉攒批模式"必须先让人明确三选。

        返回 `"keep"`（保留纸叠，只收起窗口或关模式）/ `"abandon"`（放弃整叠：这些单
        全部按失败收尾，不可撤销）/ `""`（取消，什么都不做）。

        为什么不能只给「是/否」（2026-10-21 用户提问）：两种意图都要有出口 ——
        ① 我只是想把这个窗收起来，纸和订单都还在（绝不能让订单失败）；
        ② 我不打算打第 2 趟了，这叠纸作废（这时订单必须按失败收尾，否则永远挂在 printing）。
        旧实现两条路都不通：关窗口只是 hide（没有任何提示，订单既不失败也看不到），
        关模式则被"打印机正忙"直接堵死。
        """
        n = self._stack.count
        sheets = self._stack_present_sheets()
        original = self._stack_original_sheets()
        taken = max(0, original - sheets)
        box = _GUI.QMessageBox(self)
        box.setWindowTitle(purpose)
        box.setIcon(_GUI.QMessageBox.Warning)
        box.setText(
            f"这一叠还有 {n} 单 / {sheets} 张纸只打了第 1 趟，还欠整叠的第 2 趟"
            f"（第 1 趟共 {original} 张"
            + (f"，已取走 {taken} 张" if taken else "") + "）。\n\n"
            f"「保留」= 只收起窗口{ '/关掉攒批模式' if '模式' in purpose else '' }："
            f"纸叠清单和这 {n} 个订单都留着，程序会继续给云端保活（不会判失败）；"
            f"之后点底部「🖐 攒批 …」还能打开列表、打第 2 趟。\n\n"
            f"「放弃整叠」= 这 {n} 单全部按失败收尾（只有第 1 趟的纸是半成品，需要人工"
            f"处理），云端会收到打印失败、顾客可能重下单 —— 不可撤销。\n\n"
            f"（直接关程序也不会判失败：清单保留，下次启动会问你是否续打第 2 趟。）")
        b_keep = box.addButton("保留（纸叠与订单都留着）", _GUI.QMessageBox.AcceptRole)
        b_abandon = box.addButton(f"放弃整叠（{n} 单全部按失败收尾）",
                                  _GUI.QMessageBox.DestructiveRole)
        b_cancel = box.addButton("取消（保持原样）", _GUI.QMessageBox.RejectRole)
        box.setDefaultButton(b_keep)
        # 三个选项的文案都长（且「放弃」不可撤销）→ 必须完整显示，见 _fit_message_box_buttons
        _GUI._fit_message_box_buttons(box)
        box.exec()
        clicked = box.clickedButton()
        if clicked is b_abandon:
            self._log(f"🖐 {purpose}：人工选择「放弃整叠」（{n} 单 → 按失败收尾）")
            return "abandon"
        if clicked is b_keep:
            self._log(f"🖐 {purpose}：人工选择「保留」—— 纸叠与 {n} 个订单都留着，"
                      f"第 2 趟随时可打")
            return "keep"
        self._log(f"🖐 {purpose}：已取消（{n} 单 / {sheets} 张纸仍在等第 2 趟）")
        return ""

    def _on_stack_list_close_requested(self):
        """攒批列表的「关闭」/窗口 ×：有没打第 2 趟的纸时先确认，再决定隐藏/放弃。"""
        dlg = getattr(self, "_stack_queue_dialog", None)
        if dlg is None:
            return
        if not getattr(self._stack, "entries", None):
            self._stack_list_user_closed = True
            dlg.hide()
            return
        choice = self._confirm_stack_close("关闭攒批列表")
        if choice == "":
            return
        self._stack_list_user_closed = True
        dlg.hide()
        if choice == "abandon":
            self._on_stack_abandon(interactive=False)
            return
        # 保留：给一条不挡操作的提示（状态栏），别让"关掉窗"被读成"这叠不要了"
        note = (f"🖐 攒批列表已收起：{self._stack.count} 单 / "
                f"{self._stack_present_sheets()} 张纸仍在等第 2 趟 —— 点底部「🖐 攒批」可再打开")
        self._log(note)
        bar = getattr(self, "_status_bar", None)
        if bar is not None:
            bar.showMessage(note, 6000)

    def _entry_is_finished_product(self, entry) -> bool:
        """整单文件计划全部被取走 ⇒ 这一单"第 1 趟即成品"（第 2 趟无内容）。

        只在第 1 趟**正常收尾**（STATE_DONE）时成立：第 1 趟失败/状态未知的单连纸数都不确定，
        不能因为有人点了「取走」就当成品（那等于把半成品报成功、白收钱）。
        """
        if str(getattr(entry, "state", "") or "") != _GUI.duplex_stack.STATE_DONE:
            return False
        fn = getattr(entry, "active_plans", None)
        if callable(fn):
            try:
                return not (fn() or [])
            except Exception:
                return False
        return False

    def _finish_stack_entries_split(self, entries: list, final_msg: str):
        """「第 2 趟无内容」时的逐单收尾：成品按成功、其余按失败。

        为什么要拆（独立审查用真实状态复现过两条路径的差异）：整叠只剩"第 1 趟失败"的单、
        操作员又点了「我已取走」时，旧写法无条件 `ok=True` ⇒ 把**半成品报成功**
        （白收钱、云端不再重推）。启动续打那条路径一直是逐单判的，两条路径口径必须一致。

        ⚠ 只在这一态下调用（`_on_stack_flush_done` 里用"第 2 趟槽位数 == 0"把关）：
        正常打完的整叠里，单的 state 可能是普通态，逐单拆会把它们全判成"非成品"而误报失败。
        """
        product = [e for e in entries if self._entry_is_finished_product(e)]
        rest = [e for e in entries if e not in product]
        if product and rest:
            self._log(f"🖐 其中 {len(product)} 单是成品（纸已被取走）、"
                      f"{len(rest)} 单第 1 趟未正常收尾 —— 分别按成品/失败收尾")
        if product:
            self._finish_stack_entries(
                product, True, "第 1 趟即成品（该单的纸已被操作员取走，无需第 2 趟）")
        if rest:
            self._finish_stack_entries(
                rest, False, "第 2 趟无内容，但该单第 1 趟未正常收尾（纸数存疑）")

    def _finish_stack_entries(self, entries: list, ok: bool, message: str):
        """整叠收尾：按各单登记的任务快照统一"标记完成 + 回报云端"。

        ⚠ 第 1 趟结束时**绝不**调用这里（铁律②）：只打到第 1 趟的纸是半成品，
        置 sent / 报 print_success 会把半成品当成品（顾客付了双面的钱、结算也会错）。
        """
        done_tasks: set[int] = set()
        for entry in entries or []:
            # 「纸还在不在」的收尾口径：整单纸已被操作员取走 = 这一单已是成品。
            # 同叠**别的**单第 2 趟失败/被放弃，不该把成品的单连坐成失败 ——
            # 报失败会让云端重推（重复打印），而顾客手上那几张纸早就打好了。
            product_only = self._entry_is_finished_product(entry)
            entry_ok = bool(ok or product_only)
            entry_msg = (message if entry_ok == ok else
                         "第 1 趟即成品（该单的纸已被操作员取走，无需第 2 趟）")
            # 🔴-B2（2026-11-10 体检）：第 1 趟**打失败**的单不许被整叠的成功顺带报成功。
            # 旧写法 `entry_ok = bool(ok or product_only)`：只要整叠第 2 趟成功，里面混着的
            # 失败单也会 report_success —— 顾客那边显示"已完成"，实际那一单的纸是废纸/没出，
            # 而且云端以为打完了、不会再重推（钱收了、纸没有）。
            if str(getattr(entry, "state", "") or "") == _GUI.duplex_stack.STATE_FAILED:
                entry_ok = False
                entry_msg = ("第 1 趟打印失败（这一单的纸没有正常出纸/只出了一部分），"
                             "整叠第 2 趟不包含它 —— 请重打这一单")
            used_ids: set[int] = set()   # 同一单里两份任务绝不许落到同一个 job 上（2026-11-11）
            for t in (entry.tasks or []):
                tid = int(t.get("task_id") or 0)
                if tid and tid in done_tasks:
                    continue
                if tid:
                    done_tasks.add(tid)
                job = self._find_job_for_stack_task(entry, t, used=used_ids)
                if job is not None:
                    # 占住它：下一个任务换别的 job（以前按整单路径集合比，两个文件都命中第一个）
                    used_ids.add(id(job))
                    self._report_job_result(job, entry_ok, entry_msg, tab_key=entry.tab_key,
                                            owner_name=t.get("owner_name", ""),
                                            is_admin_print=bool(t.get("is_admin_print", False)))
                elif tid and self._cloud_client:
                    # 本地已找不到这个 job（标签页被删/重编号）→ 只回报云端，
                    # 不能让订单永远停在 printing（后端 3 分钟后会判失败）
                    if entry_ok:
                        self._cloud_client.report_success(tid, {
                            "copies": int(t.get("copies") or 1),
                            "duplex": t.get("duplex") or "off",
                            "page_range": t.get("page_range") or "",
                            "page_count": int(t.get("page_count") or 0),
                            "is_admin_print": bool(t.get("is_admin_print", False)),
                            **({"owner_name": t.get("owner_name")} if t.get("owner_name") else {}),
                        })
                    else:
                        self._cloud_client.report_fail(tid, entry_msg)
                elif not tid:
                    # 本地单（没有云端 task_id）找不到 job ⇒ 没有第二条路能把它标成「已完成」。
                    # 2026-11-10 现场（HN20261109-0008/0009）：第 2 趟明明打完了，只因为入叠时
                    # 记的 tab_key 对不上，找不到 job 就一声不响地跳过 —— 退出时仍弹
                    # 「还有没打印完的文件」，并把这几张已经出槽的纸按「放弃打印」上报。
                    # 纸已经出来了就不能让程序装作没打：这里必须留痕（能补救的只有人工核对）。
                    self._log(f"⚠ 攒批收尾：整叠里这一份（{t.get('display_name') or '未命名'}）"
                              f"在标签页 {entry.tab_key or '（空）'} 里找不回任务记录 —— "
                              f"纸已经打出来了，但这一单没法自动标成「已完成」；"
                              f"请别直接退程序（退出会把它当「放弃打印」上报），"
                              f"先在新标签页里核对该文件，必要时手工补打")
        self._tick_keepalive(force=True)

    def _find_job_for_stack_task(self, entry, task: dict, used: set | None = None):
        """按 task_id / 文件路径把纸叠清单里的任务找回成活的 PrintJob（找不到返回 None）。

        2026-11-10 现场（HN20261109-0008/0009）：攒批第 2 趟**打完了**，两单的纸都出槽了，
        但退出时仍被判「没打印完成」并当成放弃上报 —— 因为收尾时按 `entry.tab_key` 去那一页里
        找 job，号一错（标签页重编号 / ctx 丢号 / 该页被清空重建）就**一个都找不到**，
        而本地单没有 task_id 可以兜底找回，于是 `sent` 永远是假：纸出来了、账没结、退出还报放弃。

        所以查找要**逐级放宽**，并且最后一级找不到时由调用方留痕（绝不静默）：
          ① task_id（云端单最可靠）；
          ② 入叠时记下的那一页里按 file_path 比；
          ③ 全部标签页按 file_path 比（号错了也能找回来）；
          ④ 全部标签页按显示名比（暂存副本被重建、路径变了，但人看到的还是同一份文件）。
        """
        tid = int(task.get("task_id") or 0)
        used = used if used is not None else set()

        def _free(job) -> bool:
            """这一份还能不能领：同一单里已经领过的 job 不许再来一次（2026-11-11）。"""
            return job is not None and id(job) not in used

        def _iter_jobs():
            """先本单那一页、后全部标签页（号错了也能找回来）。"""
            own = self._config.tabs.get(getattr(entry, "tab_key", "") or "")
            tabs = ([own] if own is not None else []) + [
                t for t in self._config.tabs.values() if t is not own]
            for tab in tabs:
                for job in (getattr(tab, "jobs", None) or []):
                    yield job

        if tid:
            for job in _iter_jobs():
                if int(getattr(job, "task_id", 0) or 0) == tid and _free(job):
                    return job
        # ① 逐份记下的文件路径（2026-11-11 起清单里就有；旧清单没有这一项）
        tpath = str(task.get("file_path") or "")
        if tpath:
            for job in _iter_jobs():
                if (getattr(job, "file_path", "") or "") == tpath and _free(job):
                    return job
        # ② 逐份记下的显示名（暂存副本被重建、路径变了，人看到的还是同一份文件）
        name = str(task.get("display_name") or "").strip()
        if name:
            for job in _iter_jobs():
                shown = str(getattr(job, "display_name", "") or
                            os.path.basename(getattr(job, "file_path", "") or "")).strip()
                if shown and shown == name and _free(job):
                    return job
        # ③ 退回"入叠那一页记下的全部路径"（旧清单只有这一层）。⚠ 必须带 used 过滤、
        #    并优先还没置 sent 的那一个：以前这里对整单的每个任务都返回同一个 job，
        #    多文件单只有第一份被标成已完成，其余的退出时被当成"没打印完"。
        keys = {k[1] for k in (entry.job_keys or []) if len(k) > 1 and k[1]}
        if keys:
            cands = [job for job in _iter_jobs()
                     if (getattr(job, "file_path", "") or "") in keys and _free(job)]
            if cands:
                for job in cands:
                    if not getattr(job, "sent", False):
                        return job
                return cands[0]
        return None

    # ── 打印中保活（后端 3 分钟反馈超时 / 5 分钟孤儿回退的解药）──

    def _collect_keepalive_tasks(self) -> set[int]:
        """所有"正在打、即将打、已堆进纸叠"的云端子任务 id。

        每 60 秒重算一次（而不是维护增量集合）：少一处状态同步就少一类"忘了清导致
        永远保活"的 bug —— 保活一旦漏停，后端 3 分钟超时兜底就形同虚设。
        """
        ids: set[int] = set()

        def _grab(jobs):
            for j in jobs or []:
                try:
                    tid = int(getattr(j, "task_id", 0) or 0)
                except (TypeError, ValueError):
                    continue
                if tid:
                    ids.add(tid)

        worker = getattr(self, "_worker", None)
        _grab(getattr(worker, "_jobs", None))
        _grab(getattr(self, "_flat_jobs", None))
        for entry in self._stack.entries:
            for t in (entry.tasks or []):
                try:
                    tid = int(t.get("task_id") or 0)
                except (TypeError, ValueError):
                    continue
                if tid:
                    ids.add(tid)
        for req in self._stack_wait:
            _grab(req.get("jobs"))
        for req in getattr(self, "_stack_entry_wait", None) or []:
            _grab(req.get("jobs"))
        for item in self._auto_print_retry:
            for tid in (item.get("task_ids") or []):
                try:
                    tid = int(tid)
                except (TypeError, ValueError):
                    continue
                if tid:
                    ids.add(tid)
        return ids

    def _tick_keepalive(self, force: bool = False):
        """作业进行中每 60 秒刷新后端 locked_at（见 cloud_client.report_keepalive）。

        为什么需要：`check_printing_timeout` 对已 accept 的子任务按 locked_at 起算 3 分钟
        判失败、`recover_orphaned_printing_tasks` 把超 5 分钟的 printing 回退 queued 重推
        （→ 重复打印）；而手动双面/攒批一次作业远超 3 分钟。

        🔴-A5（2026-11-10 体检）：**只要还在作业里就必须按节奏重申**，不能「集合没变就不发」。
        旧写法只在「保活任务集合变化」时发一次 —— 一单手动双面（第 1 趟打完等人翻纸，动辄
        十分钟）集合一直不变 ⇒ 60 秒后不再刷新 locked_at ⇒ 后端 3 分钟判失败、5 分钟把它当
        孤儿回退 queued 重推 ⇒ 已经出过的纸再出一遍、订单来回翻转。
        现在的口径：集合变化 ⇒ 立刻发；集合没变 ⇒ 每 `_KEEPALIVE_RESEND_SEC` 秒重申一次
        （定时器本来就是 60 秒一跳，所以实际上等于「作业期间每分钟一次」）。
        force=True 时无论如何发一次（重连/开打/收尾这些关键时刻）。
        """
        try:
            ids = self._collect_keepalive_tasks()
        except Exception:
            return
        if not ids:
            self._keepalive_last = ()
            self._keepalive_last_ts = 0.0
            return
        key = tuple(sorted(ids))
        now = time.time()
        _last_ts = float(getattr(self, "_keepalive_last_ts", 0.0) or 0.0)
        if (not force and key == tuple(self._keepalive_last)
                and (now - _last_ts) < self._KEEPALIVE_RESEND_SEC):
            return
        client = getattr(self, "_cloud_client", None)
        if client is None:
            return
        try:
            if client.report_keepalive(list(ids)):
                self._keepalive_last = key
                self._keepalive_last_ts = now
        except Exception as e:
            _GUI.logger.debug("保活发送失败: %s", e)

    def _stack_open_for_business(self) -> bool:
        """出纸槽是否已被一叠纸独占（含"正在打某一单的第 1 趟"这段窗口）。"""
        return self._stack_has_work() or bool(getattr(self, "_stack_pending_ctx", None))

    def _stack_gate(self, flat_jobs: list, tab_key: str | None) -> str:
        """攒批模式的入口分流：返回 "normal"（照旧打印）/ "parked"（已排队）/ "entry"（作为新单入叠）。

        ① **整叠第 2 趟已开始**（flush worker 存在）→ 出纸槽与进纸盒都被整叠独占，
           任何请求（含手动双面）一律排队 —— 插进去会让逆序配对报废，且
           `_on_stack_flush_done` 的 entries 快照会把这单连在一起当成品收尾（铁律①②）；
        ② 攒批开启 + 本请求含需手动双面的文件 → 试图入叠（容量/装订方向由账本判定）；
        ③ 其余请求：**只要纸叠非空**就排队 —— 出纸槽被独占，任何别的输出插进去都会
           让整叠第 2 趟的逆序错位串页（铁律①）。
        """
        jobs = list(flat_jobs or [])
        if not jobs:
            return "normal"
        # ① 第 2 趟已开始（在飞 / 待收尾）：整叠已被搬回进纸盒或正在翻面打印。
        #    ⚠ 不能把整个 `_stack_open_for_business()` 判断提到这里 —— 它包含"纸叠里
        #    已堆着第 1 趟的纸"这个**多单攒批的正常中间态**，提前会让攒批永远只能收 1 单。
        if self._stack_flush_worker is not None:
            # 说清是"正在打"还是"刚打完在收尾"（旧文案写成「正在打（或待收尾）」，
            # 把代码里**能分辨**的两种状态糊在一起，现场没法判断该等还是该动纸）。
            _flushing = self._stack_flush_worker.isRunning()
            self._park_print_request(
                jobs, tab_key,
                "整叠第 2 趟" + ("正在打" if _flushing else "刚打完、正在收尾")
                + "——出纸槽与进纸盒都被这一叠独占")
            return "parked"
        if self._stack_mode_on() and any(self._uses_manual_duplex_job(j) for j in jobs):
            ok, reason, _sheets, _unknown = self._admit_stack_entry(jobs)
            if ok:
                return "entry"
            self._park_print_request(jobs, tab_key, reason)
            return "parked"
        if self._stack_open_for_business():
            self._park_print_request(
                jobs, tab_key,
                "出纸槽里有未完成的手动双面纸叠（第 2 趟还没打）——插进去会串页")
            return "parked"
        return "normal"

    def _pending_page_count_stats(self, flat_jobs: list) -> list:
        """哪些文件「页数还没数出来、而且统计/转换线程正在跑」——返回它们的显示名。

        判据只有两条，缺一不可：
        ① `page_count <= 0`（页数还没写回列表）；
        ② `self._convert_workers` 里有**同一个文件**的线程 `isRunning()`。

        只看 ① 是不够的：文件损坏/加密/转换彻底失败时页数会**永远**是 0，线程早已结束。
        那种情况下把用户永久挡在「开始打印」外面比按 0 页上报更糟（无人值守的机器会一直不出纸），
        所以"线程还在跑"才是等待的理由 —— 它意味着几秒后页数就会出现。
        """
        paths, names = set(), []
        for j in flat_jobs:
            try:
                if int(getattr(j, "page_count", 0) or 0) > 0:
                    continue
            except (TypeError, ValueError):
                continue
            raw = str(getattr(j, "file_path", "") or "")
            fp = os.path.normcase(os.path.abspath(raw)) if raw else ""
            if not fp:
                continue
            paths.add(fp)
            names.append((fp, getattr(j, "display_name", "") or os.path.basename(raw)))
        if not paths:
            return []
        alive = set()
        for w in list(getattr(self, "_convert_workers", None) or []):
            try:
                if not w.isRunning():
                    continue
                wraw = str(getattr(w, "_file_path", "") or "")
                if not wraw:
                    continue
                wfp = os.path.normcase(os.path.abspath(wraw))
            except (RuntimeError, TypeError, ValueError):
                continue
            if wfp in paths:
                alive.add(wfp)
        return [name for fp, name in names if fp in alive]

    def _unknown_page_count_names(self, flat_jobs: list) -> list:
        """哪些文件的页数还不知道（page_count <= 0，统计线程可能还在跑，也可能已失败）。"""
        names = []
        for j in flat_jobs:
            try:
                known = int(getattr(j, "page_count", 0) or 0) > 0
            except (TypeError, ValueError):
                known = False
            if known:
                continue
            raw = str(getattr(j, "file_path", "") or "")
            names.append(getattr(j, "display_name", "") or os.path.basename(raw) or raw)
        return names

    def _price_copy_block_message(self, flat_jobs: list, action: str = "复制价格") -> str:
        """复制价格 / 计费明细前的页数闸门：页数全部确定才放行，返回拦下原因（"" = 放行）。

        与 `_pending_page_count_stats` 的打印守卫不同：这里不要求统计线程还在跑。
        复制价格会取号并落 reserved 预留单，损坏件（页数永远为 0、线程早已结束）同样不能
        把「≈ ¥0.00」的估算价当正式报价发出去；打印仍按原口径允许并提示按 0 页计费。
        """
        pending = self._pending_page_count_stats(flat_jobs)
        if pending:
            names = "、".join(pending[:3])
            more = f" 等 {len(pending)} 个文件" if len(pending) > 3 else ""
            return (f"⏳ 还有 {len(pending)} 个文件正在统计页数"
                    f"（{names}{more}），统计完再{action}")
        unknown = self._unknown_page_count_names(flat_jobs)
        if unknown:
            names = "、".join(unknown[:3])
            more = f" 等 {len(unknown)} 个文件" if len(unknown) > 3 else ""
            return (f"⚠ 有 {len(unknown)} 个文件页数未知"
                    f"（{names}{more}，文件可能损坏或转换失败），"
                    f"价格暂无法确定，暂时不能{action}")
        return ""

    def _block_price_copy_if_unconfirmed(self, flat_jobs: list, action: str = "复制价格") -> bool:
        """命中页数闸门 ⇒ 日志 + 状态栏提示并返回 True（不弹模态框、不取号、不上报）。"""
        msg = self._price_copy_block_message(flat_jobs, action)
        if not msg:
            return False
        self._log(msg)
        try:
            self._status_bar.showMessage(msg, 8000)
        except (AttributeError, RuntimeError):
            pass
        return True
