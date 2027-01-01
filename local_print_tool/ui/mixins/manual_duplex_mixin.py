# -*- coding: utf-8 -*-
"""MainWindow · 手动双面 Mixin（G10a）：半成品补救 / 手动双面编排 / 空白页率拆单。

2026-12-22 单文件巨石拆分：自 gui.py MainWindow 纯搬运（方法体零改动）。
依赖契约：只依赖 self（MainWindow 实例状态）与 gui.py 模块级名字（经 _GUI.<name> 动态读取）。
"""
from __future__ import annotations

import os
import queue
import threading
import time
from datetime import datetime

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

class ManualDuplexMixin:
    """半成品补救 / 手动双面编排 / 空白页率拆单。"""

    # ──────── 手动双面「半成品补救」（2026-11-10）────────
    # 背景：翻纸窗上的「⏭ 跳过本任务」、倒计时归零、关窗，原先一律把整批判"失败"。
    # 但纸其实已经印了第 1 趟（单面），程序一走了之 ⇒ 这叠纸变成没人管的半成品：
    # 客户拿到的是"只有一半内容"的东西，而程序/云端/结算都以为"没打"。
    # 现在的口径：**跳过不等于失败**，等于「这单只完成了一半」——
    #   ① 把半成品 PDF + 页序 + 归属写进 duplex_remedy 台账（重启也在）；
    #   ② 任务挂 `remedy_pending`，禁止被当作普通未完成任务重打（重打会把第 1 趟
    #      再出一遍，纸叠里多一套单面纸，之后补第 2 趟必然串页）；
    #   ③ 由本窗口的「⚠ 半成品补救…」接手：补打第 2 趟 / 整单重打 / 作废。
    def _on_cover_failed(self, msg: str):
        """首页（封面）没打出来：留痕、上状态栏、攒进批次收尾结论（🟡-E4）。

        以前这里只在日志里打一行「✗ 首页打印失败」，整批照样报「全部成功」——
        纸里少一页，收单的人只有翻日志才知道。这一页是单面单独打的一张，
        丢了不会让后面的文件错位，所以不必整批失败，但必须让人看见。
        """
        text = str(msg or "").strip() or "首页（封面）没打出来"
        self._log("⚠ 首页（封面）没打出来：" + text)
        try:
            self.statusBar().showMessage("⚠ 首页没打出来：这一单缺封面，请人工补打", 30000)
        except (AttributeError, RuntimeError):
            pass
        notes = getattr(self, "_cover_failed_notes", None)
        if not isinstance(notes, list):
            notes = []
            self._cover_failed_notes = notes
        notes.append(text)
        # 只留最近 20 条，避免长时间运行后无限增长
        if len(notes) > 20:
            del notes[:-20]

    def _on_job_stalled(self, idx: int, message: str, record):
        """某个任务「只打了第 1 趟」：不判失败，挂到补救台账上等人补打。"""
        flat_jobs = getattr(self, '_flat_jobs', [])
        job = flat_jobs[idx] if 0 <= idx < len(flat_jobs) else None
        rid = str((record or {}).get("id") or "") if isinstance(record, dict) else ""
        # 哪怕台账没写成（rid == ""）也必须记住「本批有半成品」：
        # _on_all_finished 靠它禁止汇总成「全部成功」（纸只打了一半）。
        self._batch_stalled = True
        if job is not None and rid:
            job.remedy_pending = rid
            self._save_config()
        self._log(f"⚠ 半成品：{message}")
        if rid:
            self._log(f"→ 已记入「半成品补救」（{rid}）：纸先别动，"
                      f"选项 → ⚠ 半成品补救… 里可以补打第 2 趟")
        else:
            self._log("⚠ 没拿到半成品记录 —— 这单只能人工重打或作废")
        dlg = getattr(self, '_remedy_dialog', None)
        if dlg is not None:
            try:
                dlg.reload()
            except (AttributeError, RuntimeError):
                pass
        self._refresh_remedy_action_text()

    def _refresh_remedy_action_text(self):
        """菜单项文案带上待处理数（0 时不带括号，免得天天盯着一个"（0）"）。"""
        act = getattr(self, '_remedy_action', None)
        if act is None:
            return
        try:
            n = int(_GUI.duplex_remedy.pending_count())
        except Exception:
            n = 0
        try:
            act.setText(f"⚠ 半成品补救…（{n}）(&R)" if n else "⚠ 半成品补救…(&R)")
        except (AttributeError, RuntimeError):
            pass

    def _open_duplex_remedy_dialog(self):
        dlg = getattr(self, '_remedy_dialog', None)
        if dlg is None:
            dlg = _GUI.DuplexRemedyDialog(self)
            dlg.pass2_requested.connect(self._on_remedy_pass2)
            dlg.reprint_requested.connect(self._on_remedy_reprint)
            dlg.abandon_requested.connect(self._on_remedy_abandon)
            self._remedy_dialog = dlg
        dlg.reload()
        dlg.show()
        dlg.raise_()
        dlg.activateWindow()

    def _find_remedy_matches(self, rec: dict) -> list:
        """按台账 items 逐条找回 job → [(item, job_or_None), ...]。

        items 只存了快照（tab_key + 名字/路径），job 对象重启后是新造的 ⇒ 必须按
        同一套标识重新定位：优先 tab_key 那一页，找不到再搜全部标签页（页号被重排/
        改名也能找回）；每个 job 最多被领一次（同一单多份文件不会重复回报）。
        """
        out = []
        if not isinstance(rec, dict):
            return out
        tabs = self._config.tabs or {}
        used: set[int] = set()
        for it in (rec.get("items") or []):
            if not isinstance(it, dict):
                continue
            tk = str(it.get("tab_key") or "")
            fp = str(it.get("file_path") or "")
            nm = str(it.get("display_name") or "")
            try:
                tid = int(it.get("task_id") or 0)
            except (TypeError, ValueError):
                tid = 0
            try:
                oid = int(it.get("order_id") or 0)
            except (TypeError, ValueError):
                oid = 0
            own = tabs.get(tk) if tk in tabs else None
            cand_tabs = ([own] if own is not None else []) + [
                t for t in tabs.values() if t is not own]
            hit = None
            for tab in cand_tabs:
                for job in (getattr(tab, "jobs", None) or []):
                    if id(job) in used:
                        continue
                    if tid and int(getattr(job, "task_id", 0) or 0) == tid:
                        hit = job
                        break
                    if fp and str(getattr(job, "file_path", "") or "") == fp:
                        hit = job
                        break
                    if nm and (str(getattr(job, "display_name", "") or "") == nm):
                        hit = job
                        break
                if hit is not None:
                    break
            if hit is not None and (oid == 0 or int(getattr(hit, "order_id", 0) or 0) in (0, oid)):
                used.add(id(hit))
                out.append((it, hit))
            else:
                out.append((it, None))
        return out

    def _find_jobs_for_remedy(self, rec: dict) -> list:
        """按台账 items 找回**当前还在列表里**的那些任务（可能已被删/被取消）。"""
        return [job for _it, job in self._find_remedy_matches(rec) if job is not None]

    def _report_remedy_item_fallback(self, item: dict, ok: bool, message: str) -> bool:
        """找不到原 job 时按台账 items 快照收尾（口径同攒批 `_finish_stack_entries`）。

        · 云端任务（task_id>0）：直接 report_success / report_fail，订单不会吊在旧状态；
        · 本地单失败：走 /api/local_order_status（含离线 -L 单的 print_failed 标记）；
        · 本地单成功：没有可写的云端状态（启动打印时已上报 sent），只留日志。
        返回 True 表示已经做过一次回报/收尾（用于日志计数，不代表网络成功）。
        """
        if not isinstance(item, dict):
            return False
        try:
            tid = int(item.get("task_id") or 0)
        except (TypeError, ValueError):
            tid = 0
        if tid:
            client = self._cloud_client
            if client is None:
                return False
            if ok:
                cfg = {
                    "copies": int(item.get("copies") or 1),
                    "duplex": item.get("duplex") or "off",
                    "page_range": item.get("page_range") or "",
                    "page_count": int(item.get("page_count") or 0),
                    "is_admin_print": bool(item.get("is_admin_print", False)),
                }
                if item.get("owner_name"):
                    cfg["owner_name"] = item.get("owner_name")
                client.report_success(tid, cfg)
            else:
                client.report_fail(tid, message)
            return True
        order_number = str(item.get("order_number") or "").strip()
        if not ok and order_number:
            self._report_local_order_failed(order_number, message)
            return True
        return False

    def _remedy_busy_reason(self) -> str:
        """补救也要用同一台打印机与同一个出纸槽，忙的时候不能插队。"""
        # 线程已经结束、对象却没被清掉（done 信号丢失等极端情况）→ 就地清掉，
        # 否则"另一个补救补打还在跑"会永久挡住所有补救（2026-11-17 现场症状 ②）。
        _rw = self._remedy_worker
        if _rw is not None and not _rw.isRunning():
            self._remedy_worker = None
            self._remedy_mode = ""
        if self._worker is not None and self._worker.isRunning():
            return "有打印任务正在进行"
        if self._stack_flush_worker is not None and self._stack_flush_worker.isRunning():
            return "整叠第 2 趟正在打印（出纸槽被那一叠独占）"
        if self._remedy_worker is not None and self._remedy_worker.isRunning():
            return ("另一轮补救还没结束 —— 若它正停在等纸就位，请到「手动双面打印」窗点"
                    "「⏭ 取消本次补打」，然后再回来重试")
        if self._print_starting:
            return "正在取号/上报订单"
        return ""

    def _start_remedy_worker(self, rid: str, mode: str = "pass2") -> bool:
        rec = _GUI.duplex_remedy.get(rid)
        if not rec:
            _GUI.QMessageBox.information(self, "半成品补救",
                                    "这条记录已经不在了（可能已补打完或被作废）。")
            self._refresh_remedy_action_text()
            return False
        if mode != "reprint" and rec.get("stage") == _GUI.duplex_remedy.STAGE_PASS2_PARTIAL:
            _GUI.QMessageBox.warning(
                self, "半成品补救",
                "这条记录的第 2 趟已经打了一部分 —— 这叠纸不能再补第 2 趟。\n\n"
                "请用「🖨 整单重打」（重打两趟）或「✖ 作废（按失败收尾）」。")
            return False
        problems = _GUI.duplex_remedy.problems(rec)
        if problems:
            _GUI.QMessageBox.warning(self, "半成品补救",
                                "这条记录现在补不了：\n\n" +
                                "\n".join(f"· {p}" for p in problems))
            return False
        why = self._remedy_busy_reason()
        if why:
            _GUI.QMessageBox.information(self, "半成品补救", f"现在不能补打：{why}。稍后再试。")
            return False
        if not self._has_members():
            self._show_no_member_hint()
            return False
        # 先把常驻窗强制切到「补救」态，再起线程：顺序不能反 —— worker 的 flip_required
        # 一到就要靠这个状态被 set_flippable() 认出来。不切的话窗口会停在上一轮留下的
        # pass2/done 态，界面永远不出现（现场"补救卡死"的直接原因，2026-11-17）。
        _what = "整单重打" if mode == "reprint" else "补打第 2 趟"
        try:
            _dlg = self._ensure_duplex_dialog()
            # 补救态也要交代是哪一单（2026-12-02 用户要求）：号码从台账记录里的
            # items[].order_number 取；老记录没记号 ⇒ 空串 ⇒ 那一行藏掉。
            _dlg.set_order_number("、".join(self._remedy_order_numbers(rec)))
            _dlg.begin_remedy(
                f"正在准备{_what}……出纸槽和纸盘都留给这一叠，别插别的打印任务。",
                what=_what, sheets=int(rec.get("sheet_count") or 0),
                estimate_sec=0.0, timeout_sec=_GUI.DuplexRemedyWorker.FLIP_TIMEOUT_SEC)
            self._show_duplex_dialog(_dlg)
        except (AttributeError, RuntimeError, TypeError):
            pass
        worker = _GUI.DuplexRemedyWorker(
            rec, mode=mode,
            printer_name=(self._config.printer_name or ""),
            # 纸张以记录里那一批的 effective paper 为准（表格/图片才有纸，Word/PDF 为空 ⇒
            # 驱动默认纸）。这里不再用全局 paper_size，否则补救一趟又会把 A4 压给 Word/PDF。
            paper="",
            dpi=int(self._config.render_dpi or 0),
            # 缩放：**不传**（None）—— 让 worker 用台账记录里那一批的值，补打才是原样复现。
            parent=self)
        worker.progress.connect(self._on_progress)
        worker.log_message.connect(self._log)
        worker.flip_required.connect(self._on_remedy_flip_required)
        worker.done.connect(self._on_remedy_done)
        self._remedy_worker = worker
        self._remedy_mode = "reprint" if mode == "reprint" else "pass2"
        worker.start()
        self._log(f"▶ 开始补救：{'整单重打' if self._remedy_mode == 'reprint' else '补打第 2 趟'}"
                  f"（{_GUI.duplex_remedy.summary_line(rec)}）")
        # v7.28：结算页立刻显示「第 N 趟中」，而不是一直挂着「第 2 趟被跳过」
        _stage = "pass1" if self._remedy_mode == "reprint" else "pass2"
        for _num in self._remedy_order_numbers(rec):
            self._report_order_stage(
                _num, _stage,
                f"半成品补救：{'整单重打第 1 趟中' if _stage == 'pass1' else '补打第 2 趟中'}")
        self._refresh_remedy_action_text()
        return True

    def _on_remedy_flip_required(self, text: str, timeout_sec: int):
        """补救 worker 也要人工确认放纸 —— 复用那个常驻翻纸窗（同一个按钮）。"""
        self._on_flip_required(text, timeout_sec)

    def _on_remedy_progress(self, cur: int, total: int, text: str):
        self._on_progress(cur, total, text)

    def _on_remedy_log(self, text: str):
        self._log(text)

    def _on_remedy_done(self, ok: bool, message: str, rid: str):
        _w = self._remedy_worker
        _printed_any = bool(getattr(_w, "_printed_any", False))
        self._remedy_worker = None
        self._remedy_mode = ""
        # 线程还在 run() 的收尾里（done 是 run() 里 emit 的）—— 等它真的退出再放行新打印，
        # 否则"补救刚结束"的瞬间新单能挤进打印机，页序就串了。
        if _w is not None:
            try:
                _w.wait(5000)
            except (RuntimeError, AttributeError):
                pass
        # 常驻窗必须收回到「结束」态（= 一定调 finish_remedy，里面把 _mode 置回 done）：
        # 不收的话下一轮补救的 set_flippable() 会被态势守卫挡掉、界面永远不出现，
        # 操作员看到的就是"补救状态卡住、再也启动不了下一个补救"（2026-11-17 现场）。
        try:
            self._ensure_duplex_dialog().finish_remedy(("✓ " if ok else "✗ ") + str(message or ""))
        except (AttributeError, RuntimeError, TypeError):
            pass
        self._log(("✓ " if ok else "✗ ") + message)
        rec = _GUI.duplex_remedy.get(rid) if rid else None
        matches = self._find_remedy_matches(rec) if rec else []
        jobs = [job for _it, job in matches if job is not None]
        if ok:
            _GUI.duplex_remedy.resolve(rid, note=message)
            for job in jobs:
                job.remedy_pending = ""
            if jobs:
                self._save_config()
            # 补救完成的这一单现在才算真的打完：走正常成功回报
            # （云端的 print_success 覆盖任何终态；本地单本来就是 sent）。
            for _it, job in matches:
                if job is not None:
                    self._report_job_result(job, True, message)
                    self._log(f"✓ 任务已补完：{getattr(job, 'display_name', '') or ''}")
                elif self._report_remedy_item_fallback(_it, True, message):
                    self._log(f"✓ 已按台账快照回报云端任务：{_it.get('task_id')}")
                elif not int(_it.get("task_id") or 0):
                    self._log(f"⚠ 补救成功：本地任务记录不在列表里"
                              f"（{_it.get('display_name') or _it.get('order_number') or '—'}），"
                              f"无法自动标成已完成（启动打印时已上报 sent）")
            # v7.28：补打成功 ⇒ 清掉「第 N 趟被跳过」的中间态；若这一单曾被判 failed
            # （操作员作废后又反悔补打），restore=true 把它修回 sent（结算页回到「已完成」）。
            for _num in self._remedy_order_numbers(rec):
                self._report_order_stage(_num, "", "半成品补救补打成功", restore=True)
        else:
            # 没打完就保持 pending（纸还是半成品），只记一次尝试与原因；
            # 不判失败 —— 判失败会把"打了前一半"的单记成"没打"。
            _stage = str((rec or {}).get("stage") or "")
            if _printed_any and _stage != _GUI.duplex_remedy.STAGE_PASS2_PARTIAL:
                # 这一轮补救已经往这叠纸上送过面 → 背面不再完整，补第 2 趟已无意义
                _stage = _GUI.duplex_remedy.STAGE_PASS2_PARTIAL
            _GUI.duplex_remedy.mark_stalled(rid, reason=message, stage=_stage)
            self._log("→ 半成品记录保留，随时可以再试（或整单重打 / 作废）")
            # v7.28：补给云端一个明确的「第二趟失败」，结算页别停在「第二趟中」
            for _num in self._remedy_order_numbers(rec):
                self._report_order_stage(
                    _num, "pass2_failed", f"第二趟补救失败：{str(message or '')[:80]}")
        self._refresh_remedy_action_text()
        dlg = getattr(self, '_remedy_dialog', None)
        if dlg is not None:
            try:
                dlg.reload()
            except (AttributeError, RuntimeError):
                pass
        try:
            self._status_bar.showMessage(message, 12000)
        except (AttributeError, RuntimeError):
            pass

    def _on_remedy_pass2(self, rid: str):
        self._start_remedy_worker(rid, mode="pass2")

    def _remedy_order_numbers(self, rec) -> list:
        """半成品台账记录里涉及哪些订单号（补打成功/作废时要把阶段报回去）。"""
        nums: list = []
        for it in ((rec or {}).get("items") or []):
            try:
                num = str((it or {}).get("order_number") or "").strip()
            except Exception:
                num = ""
            if num and num not in nums:
                nums.append(num)
        return nums

    def _on_remedy_reprint(self, rid: str):
        rec = _GUI.duplex_remedy.get(rid)
        if not rec:
            return
        if _GUI.QMessageBox.question(
                self, "整单重打",
                f"整单重打会把这一单的第 1 趟重新打一遍（{rec.get('sheet_count', 0)} 张纸），"
                "然后等人工翻纸再打第 2 趟。\n\n"
                "出纸槽里现有的那叠半成品纸请先收走，否则新旧两叠会混在一起。\n\n"
                "继续？", _GUI.QMessageBox.Yes | _GUI.QMessageBox.No, _GUI.QMessageBox.No) != _GUI.QMessageBox.Yes:
            return
        self._start_remedy_worker(rid, mode="reprint")

    def _on_remedy_abandon(self, rid: str):
        rec = _GUI.duplex_remedy.get(rid)
        if not rec:
            return
        if _GUI.QMessageBox.question(
                self, "作废半成品",
                "作废后这一单按「失败」收尾（云端/结算会显示失败），台账记录归档。\n\n"
                "只在这个半成品已经没用（客户取消了 / 纸已丢弃）时才作废。继续？",
                _GUI.QMessageBox.Yes | _GUI.QMessageBox.No, _GUI.QMessageBox.No) != _GUI.QMessageBox.Yes:
            return
        matches = self._find_remedy_matches(rec)
        jobs = [job for _it, job in matches if job is not None]
        _GUI.duplex_remedy.abandon(rid, note="操作员在「半成品补救」窗作废")
        for job in jobs:
            job.remedy_pending = ""
        if jobs:
            self._save_config()
        # v7.28 用户要求：失败原因要写清是**哪一趟**没完成（不能只说「手动双面未完成」）
        _msg = "手动双面未完成：第二趟被跳过（第 1 趟已打出，操作员作废半成品）"
        for job in jobs:
            self._report_job_result(job, False, _msg)
        _n_fallback = 0
        for _it, job in matches:
            if job is None and self._report_remedy_item_fallback(_it, False, _msg):
                _n_fallback += 1
        # 结算页状态列显示「第二趟被跳过」（status 仍是 failed，金额口径不变）
        for _num in self._remedy_order_numbers(rec):
            self._report_order_stage(
                _num, "pass2_skipped",
                "第二趟被跳过（第 1 趟已打出，操作员在「半成品补救」窗作废）")
        self._log(f"✖ 已作废半成品 {rid}（{len(jobs) + _n_fallback} 个任务按失败收尾）")
        self._refresh_remedy_action_text()
        dlg = getattr(self, '_remedy_dialog', None)
        if dlg is not None:
            try:
                dlg.reload()
            except (AttributeError, RuntimeError):
                pass

    def _reconcile_remedy_marks(self) -> int:
        """重启对账：job 上的 `remedy_pending` 与台账必须一致。

        台账里已经没有（已被补打/作废/清理）的标记要清掉 —— 否则那单会永远被
        半成品闸门挡住、既打不出也删不掉。反向也补：台账还 pending 但 job 丢了标记，
        就按 items 重新标上（补打完成时才知道该给哪几个任务报成功）。
        """
        try:
            alive = {str(r.get("id") or "") for r in _GUI.duplex_remedy.pending()}
            _status_fn = getattr(_GUI.duplex_remedy, "load_status", None)
            _ledger = _status_fn() if callable(_status_fn) else {}
        except Exception:
            return 0
        _damaged = bool((_ledger or {}).get("damaged"))
        fixed = 0
        for tab in (self._config.tabs or {}).values():
            for job in (getattr(tab, "jobs", None) or []):
                mark = str(getattr(job, "remedy_pending", "") or "")
                if mark and mark not in alive and not _damaged:
                    job.remedy_pending = ""
                    fixed += 1
        if _damaged:
            self._log("⚠ 半成品补救台账损坏：保留所有任务的 remedy_pending 标记"
                      "（不把台账当成已结清；已备份原文件为 .bad-*）")
        for rid in alive:
            rec = _GUI.duplex_remedy.get(rid)
            if not rec:
                continue
            for job in self._find_jobs_for_remedy(rec):
                if str(getattr(job, "remedy_pending", "") or "") != rid:
                    job.remedy_pending = rid
                    fixed += 1
        if fixed:
            self._save_config()
            self._log(f"🔧 半成品补救：已校正 {fixed} 个任务的补救标记")
        return fixed

    def _check_duplex_remedy_startup(self):
        """启动时检查上次留下的半成品：不查就没人知道出纸槽里/纸盘里还有一堆半成品。"""
        try:
            _GUI.duplex_remedy.prune()
            recs = _GUI.duplex_remedy.pending()
        except Exception as e:
            self._log(f"⚠ 半成品台账读取失败：{type(e).__name__}: {e}")
            return
        _status_fn = getattr(_GUI.duplex_remedy, "load_status", None)
        _ledger = _status_fn() if callable(_status_fn) else {}
        if (_ledger or {}).get("damaged"):
            _backup = str((_ledger or {}).get("backup") or "")
            self._log("⚠ 半成品补救台账损坏，原文件已备份"
                      + (f"为 {_backup}" if _backup else "")
                      + "；为防止半成品被当成已结清重打，本次不会清除任何 remedy_pending"
                        "，请人工核对纸叠/路径后再处理")
            try:
                self._status_bar.showMessage(
                    "⚠ 半成品补救台账损坏：已保留任务的补救标记，请人工核对后再处理台账",
                    30000)
            except (AttributeError, RuntimeError):
                pass
        self._reconcile_remedy_marks()
        self._refresh_remedy_action_text()
        if not recs:
            return
        n = len(recs)
        self._log(f"⚠ 有 {n} 个批次只打了第 1 趟（半成品），纸别丢：选项 → ⚠ 半成品补救…")
        try:
            self._status_bar.showMessage(
                f"⚠ 有 {n} 个半成品批次待补救（选项 → ⚠ 半成品补救…）", 20000)
        except (AttributeError, RuntimeError):
            pass
        if not self._is_startup_interactive():
            return
        if _GUI.QMessageBox.question(
                self, "半成品补救",
                f"上次有 {n} 个批次只打了第 1 趟（翻纸被跳过/超时/第 2 趟失败），"
                "这些纸还在出纸槽或纸盘里。\n\n现在打开「半成品补救」处理吗？",
                _GUI.QMessageBox.Yes | _GUI.QMessageBox.No, _GUI.QMessageBox.No) == _GUI.QMessageBox.Yes:
            self._open_duplex_remedy_dialog()

    def _is_startup_interactive(self) -> bool:
        """无人值守/自动化跑的时候别弹模态框（会堵死队列）。"""
        return not bool(getattr(self, '_automation_busy', False))


    def _report_job_result(self, job, success: bool, message: str,
                           tab_key: str = "", owner_name: str = "",
                           is_admin_print: bool | None = None):
        """一个任务的收尾：标记完成 + 上报云端（成功/失败）。

        攒批模式要复用：第 2 趟打完时整叠的每个任务一起收尾，那时它们早已不在
        `self._flat_jobs` 里（那是另一次 worker 的列表），也不该按"当前前台标签页"
        猜归属 —— 所以归属/管理员标记由调用方显式传入（标签页可能已被删/改名）。
        """
        task_id = getattr(job, 'task_id', 0)
        if success:
            # 打印成功 → 标记已完成并立即持久化，异常退出重载后仍保留，退出时不再放弃
            job.sent = True
            # 真实打印完成时刻：离线单重连后「换号补报」要用它当 created_at
            # （否则后端把补报时刻当成打印时间，见 PrintJob.finished_at）。
            if not getattr(job, "finished_at", ""):
                job.finished_at = datetime.now().strftime("%Y-%m-%d %H:%M:%S")
            self._save_config()
        if not task_id:
            # 本地单（来源=本地，没有云端 task_id）：它的 `sent` 是**打印启动那一刻**由
            # /api/local_orders 写下的（幂等：重复上报直接跳过）⇒ 失败必须单独回落，否则结算页
            # 把没打出来的单记「已完成」并计入收益（2026-10-23 现场：缺纸中断 + 攒批放弃整叠）。
            if not success:
                self._report_local_order_failed(job, message)
            return
        if not self._cloud_client:
            return
        if success:
            # 归属标记（v24）：云端订单为顾客订单，由打印它的管理员盖章（订单号右侧下拉选择）。
            # 2026-12：后台打印（无障碍）时 _printing_tab_key 指向实际标签页，不用前台标签页
            if not owner_name and is_admin_print is None:
                tab = self._config.tabs.get(
                    tab_key or getattr(self, "_printing_tab_key", "") or self._current_tab)
                if tab:
                    owner_name = (tab.owner_name or "").strip()
                    is_admin_print = bool(tab.is_admin_print)
            # 上报实际打印配置（本地可能修改过份数/双面/范围/页数），后端同步 order_files
            # 单双面标记与实际一致：有效打印页数=1 时（整份 1 页 / 范围恰好选 1 页）物理上即单面打印
            eff_pages = _GUI._count_pages_in_range(job.page_range or "", job.page_count or 0)
            report_cfg = {
                "copies": job.copies,
                "duplex": job.duplex if eff_pages > 1 else "off",
                "page_range": job.page_range or "",
                "page_count": job.page_count or 0,
            }
            if owner_name:
                report_cfg["owner_name"] = owner_name
            # v24.1：归属标记随打印回报（管理员可在机位勾选/取消），后端同步 orders
            report_cfg["is_admin_print"] = bool(is_admin_print)
            # 墨量覆盖率（2026-12-02）：本次真实打印的逐页灰度均值；无测量时后端会跳过。
            _covr = getattr(job, "coverage", None)
            if isinstance(_covr, dict) and _covr.get("run_id"):
                report_cfg["coverage"] = _covr
            self._cloud_client.report_success(task_id, report_cfg)
        else:
            self._cloud_client.report_fail(task_id, message)

    def _upload_local_coverage(self, job) -> None:
        """本地单：打印成功后把本次覆盖率补报给云端（2026-12-02 覆盖率计划 P1）。

        走独立端点 `/api/local_order_metrics`，**不重发** `/api/local_orders`（那会改订单
        状态/金额）。只报"真测到页"的 run；未测（Sumatra/xlsx）不报，后端算估算值。
        失败只记日志：覆盖率是统计口径，绝不能影响打印成功路径。
        """
        try:
            cov = getattr(job, "coverage", None)
            if not isinstance(cov, dict) or not cov.get("pages"):
                return
            if int(getattr(job, "task_id", 0) or 0):
                return                      # 云端单走 report_success 的 coverage 字段
            num = str(getattr(job, "order_number", "") or "").strip()
            if not num or "-L" in num.upper() or num.startswith("LOCAL-"):
                return                      # 本地临时号云端没有这行
            client = self._cloud_client
            api_url = (getattr(client, "api_url", "") or "").rstrip("/")
            if not client or not api_url:
                return
            name = (job.display_name or os.path.basename(job.file_path or ""))
            printed_at = str(getattr(job, "finished_at", "") or "")
            if not printed_at:
                printed_at = time.strftime("%Y-%m-%d %H:%M:%S")
            payload = {
                "order_number": num,
                "client_id": getattr(client, "client_id", "") or "",
                "files": [{
                    "file_name": name,
                    "page_count": int(getattr(job, "page_count", 0)
                                      or len(cov.get("pages") or [])),
                    "copies": max(1, int(getattr(job, "copies", 1) or 1)),
                    "run_id": str(cov.get("run_id") or ""),
                    "printed_at": printed_at,
                    "cov_milli": ",".join(str(int(x)) for x in (cov.get("pages") or [])),
                    "source": str(cov.get("source") or "gdi"),
                }],
            }
            resp = _GUI.http_requests.post(
                f"{api_url}/api/local_order_metrics",
                headers=_GUI.auth_headers(getattr(client, "auth_token", ""),
                                     getattr(client, "client_id", "")),
                json=payload, timeout=5)
            if not (resp.ok and (resp.json() or {}).get("success")):
                _GUI.logger.warning("覆盖率上报失败: %s → HTTP %s %s", num,
                               getattr(resp, "status_code", "?"),
                               str(getattr(resp, "text", "") or "")[:200])
        except Exception as e:
            _GUI.logger.warning("覆盖率上报异常: %s: %s", type(e).__name__, e)

    def _report_local_order_failed(self, job, message: str = ""):
        """本地单打印失败 → 把云端那笔「已完成」回落成「失败」（后台线程，不挡 GUI）。

        为什么必须有这条路（2026-10-23 现场，HN20261023-0013）：
          本地单的 `status='sent'` 是**打印启动那一刻**由 `/api/local_orders` 写下的
          （单据化 + 幂等：重复上报直接跳过），这条链路**没有失败分支** —— 缺纸中断、操作员
          在 Windows 里取消作业、攒批「放弃整叠」，订单在结算页仍是「已完成」，金额还进了收益。
          云端单不受影响：它们由 print_success / print_failed 按 task_id 回报。

        走向新接口 `/api/local_order_status`（只允许 failed，且只认本地单）：后端把父单与
        全部子任务一起改成 failed，人工订正过的终态（已取消/放弃打印/被打回）不覆盖。

        离线/取号失败时的 `-L` 临时号跳过（云端没有这笔单，换正式号后由同步流程补报；
        离线期间的失败目前**不会**补报——离线库没有状态列，这一点已知并记录在文档里）。
        """
        # job 可以是 PrintJob，也可以是台账快照里的订单号字符串（原 job 已找不到时）。
        if isinstance(job, str):
            order_number = job.strip()
        else:
            order_number = str(getattr(job, "order_number", "") or "").strip()
        client = self._cloud_client
        if not order_number or client is None:
            return
        upper = order_number.upper()
        if "-L" in upper or upper.startswith("LOCAL-"):
            # 🔴-B9（2026-11-10 体检）：离线单（-L 号）此时云端还没有这笔单，报不上去；
            # 但"没打出来"这件事必须留痕 —— 否则重连补报会按"已完成"落地（没出纸却记账）。
            # 记到离线库的 print_failed 列，换号补报成功后再回落成 failed。
            if self._offline_sync is not None:
                try:
                    self._offline_sync.mark_print_failed(order_number, message)
                    self._log(f"📴 离线订单 {order_number} 本地打印失败已记下："
                              "重连补报后会自动回落成「失败」")
                except Exception as e:
                    _GUI.logger.warning(f"标记离线订单打印失败失败: {e}")
            return
        api_url = (client.api_url or "").rstrip("/")
        # S1-01：本机设备 token 优先（全局 token 2026-11-04 轮换后已失效，见取号处注释）
        token = client.auth_token or ""
        if not api_url or not token:
            return
        payload = {
            "order_number": order_number,
            "status": "failed",
            "reason": str(message or "")[:200],
            "client_id": getattr(client, "client_id", "") or "",
        }

        def _net():
            try:
                resp = _GUI.http_requests.post(
                    f"{api_url}/api/local_order_status",
                    headers=_GUI.auth_headers(token), json=payload, timeout=10)
                try:
                    body = resp.json()
                except Exception:
                    body = {}
                if resp.ok and body.get("success"):
                    changed = body.get("changed", False)
                    self._cloudConnSyncLog.emit(
                        f"📋 本地订单 {order_number} → 失败"
                        f"（{str(message or '')[:40]}）"
                        + ("" if changed else "：云端已是终态/无需改动"))
                else:
                    self._cloudConnSyncLog.emit(
                        f"⚠️ 本地订单 {order_number} 失败状态回落未成功: "
                        f"{(body.get('message') if isinstance(body, dict) else '') or resp.text[:120]}")
            except Exception as e:
                self._cloudConnSyncLog.emit(
                    f"⚠️ 本地订单 {order_number} 失败状态回落异常: {e}")

        threading.Thread(target=_net, daemon=True).start()

    # ── 手动双面中间态上报（v7.28，2026-11-19 用户要求）────────────────────
    # 需求原话：「对于不支持自动双面的打印机，其订单状态需要有『第一趟中』『第二趟中』
    # 『第二趟等待中』三个中间状态，而且任何一个阶段被跳过，都需要在失败原因中写详细的
    # 失败阶段」。落地方式：本地工具在两趟之间把阶段报给云端，云端只写**显示层**列
    # （orders.duplex_stage / duplex_note），订单 status 与金额/页数口径一个字都不动
    # （硬规矩 7：结算只认 sent；硬规矩 13：跳过不是失败）。半成品补救补打成功后发
    # restore=True 把这一单从 failed 修回 sent。
    DUPLEX_STAGE_LABELS_ZH = {
        "pass1": "第一趟中", "pass2_wait": "第二趟等待中", "pass2": "第二趟中",
        "pass1_skipped": "第一趟被跳过", "pass2_skipped": "第二趟被跳过",
        "pass2_failed": "第二趟失败",
    }

    def _report_order_stage(self, order_number: str, stage: str, reason: str = "",
                            restore: bool = False) -> None:
        """把一个本地单的手动双面阶段报给云端（后台线程，失败只写日志）。

        · `-L` / `LOCAL-` 临时号跳过：云端还没有这笔单，换号补报后阶段已经过期；
        · 只在「手动双面（无自动双面器）」路径上调用，攒批模式不报（那边有自己的出纸槽台账）；
        · `restore=True` + `stage=''` ⇒ 半成品补救补打成功，把 failed 修回 sent。
        """
        order_number = str(order_number or "").strip()
        client = self._cloud_client
        if not order_number or client is None:
            return
        upper = order_number.upper()
        if "-L" in upper or upper.startswith("LOCAL-"):
            return
        api_url = (client.api_url or "").rstrip("/")
        token = client.auth_token or ""
        if not api_url or not token:
            return
        payload = {
            "order_number": order_number,
            "stage": str(stage or ""),
            "reason": str(reason or "")[:200],
        }
        if restore:
            payload["restore"] = True

        def _net():
            try:
                resp = _GUI.http_requests.post(
                    f"{api_url}/api/local/order_stage",
                    headers=_GUI.auth_headers(token), json=payload, timeout=10)
                try:
                    body = resp.json()
                except Exception:
                    body = {}
                if not (resp.ok and isinstance(body, dict) and body.get("success")):
                    _msg = ((body.get("message") if isinstance(body, dict) else "")
                            or resp.text[:120])
                    _GUI.logger.warning(
                        f"手动双面阶段上报未成功: {order_number} {stage or '(清空)'} → {_msg}")
            except Exception as e:
                _GUI.logger.warning(f"手动双面阶段上报异常: {order_number} {stage or '(清空)'} → {e}")

        threading.Thread(target=_net, daemon=True).start()

    def _on_duplex_stage(self, payload):
        """PrintWorker.duplex_stage 信号 → 逐个订单上报（只写显示层，不改订单状态）。"""
        if not isinstance(payload, dict):
            return
        stage = str(payload.get("stage") or "")
        reason = str(payload.get("reason") or "")
        orders = payload.get("orders") or []
        if not isinstance(orders, (list, tuple)):
            return
        for num in orders:
            self._report_order_stage(str(num or ""), stage, reason)
        if stage:
            _label = self.DUPLEX_STAGE_LABELS_ZH.get(stage, stage)
            self._log(f"🖨 手动双面阶段：{_label}" + (f"（{reason}）" if reason else ""))


    # ──────── 手动双面（无自动双面器的机型：程序自己分两趟 + 人工翻纸）────────

    def _printer_profile(self) -> _GUI.PrinterProfile:
        """当前打印队列的档案（print_config.json 的 printer_profiles；没登记返回默认/未确认）。"""
        return self._config.get_profile(self._config.printer_name)

    # ── 双面能力：未确认就明说 + 给用户一个自己盖章的入口（2026-10-17 事故防呆）──

    def _warn_if_duplex_capability_unknown(self, force: bool = False):
        """当前队列的双面能力没盖章时，在日志里明确写出后果（同一队列同一状态只说一次）。

        为什么必须说出来：能力"未确认"时程序按**旧行为**把双面请求交给驱动，而
        HP LaserJet 1018/1020/1022 这类无自动双面器的机型**驱动会虚报支持**
        （实测本机「HP LaserJet 1020」USB005 队列报 DC_DUPLEX=1 / 接受 Duplex=2），
        实际弹出的是**驱动程序自带**的手动双面向导（「双面打印说明」：偶数页先打 →
        提示整叠搬回 → 再打奇数页）——2026-10-17 现场就是这样：单页文件先吐一张空白页
        再打正式页，而且**完全没走**程序自己的两趟控制器。日志里不说，用户永远不知道
        该去盖这个章。

        虚拟打印机（Print to PDF / XPS / OneNote / Adobe PDF…）不出纸，双面对它是空操作，
        不提示（否则天天刷日志，真问题会被淹掉）。切队列时会重判一次。
        """
        try:
            queue = (self._config.printer_name or "").strip()
            if not queue:
                return
            from pdf_printer import is_virtual_printer
            if is_virtual_printer(queue):
                return
            prof = self._printer_profile()
            if prof.auto_duplex is not None:
                self._duplex_warned = ""       # 盖章后复位：以后再回到未确认还能再提示
                return
            if not force and getattr(self, "_duplex_warned", "") == queue:
                return                          # 同一队列同一状态只说一次（切回来才再说）
            self._duplex_warned = queue
            self._log(f"⚠ 打印机「{queue}」的双面能力未确认：含双面文件的作业按驱动双面提交。"
                      f"若本机没有自动双面器（HP LaserJet 1018/1020/1022 这类驱动会虚报支持），"
                      f"实际走的是驱动程序自带的「双面打印说明」向导（偶数页先打 → 提示翻纸 → "
                      f"再打奇数页），单页文件还可能先吐一张空白页。"
                      f"请用「选项 → 设置… → 打印机双面能力」盖章，改用程序自己的两趟控制器"
                      f"（全程单面、只翻一次纸、第 2 趟自动 180° 补偿）。")
        except Exception as e:      # 启动早期/半初始化的验收环境都要能安全调用
            _GUI.logger.debug(f"双面能力提示失败（忽略）: {e}")

    def _on_default_task_options(self):
        """旧入口（菜单已并入「设置」）：打开「设置 → 默认任务参数」。"""
        try:
            win = _GUI.SettingsWindow(self)
            win.open_page("default_task")
            win.exec()
        except Exception:
            _GUI.logger.exception("打开默认任务参数失败")
            _GUI.QMessageBox.warning(self, "默认任务参数", "打开设置窗口失败，详见日志。")

    def _apply_default_task_options(self, vals: dict, layout_before: dict | None = None,
                                    ppt_layout_before: dict | None = None,
                                    printer_color_overrides: dict | None = None) -> bool:
        """把「默认任务参数」页的值写进配置并落盘（原 _on_default_task_options 的保存体）。

        两件事分开存、各自独立生效（见 printer_config 的 DEFAULT_TASK_OPTIONS 注释）：
          · `paper_size`：标量，打印时经 `effective_paper()` 只套给**表格/图片**批次
            （PrintWorker → print_pdf/print_plan_pass 的 paper=）；Word/PDF 一律 paper=""
            用文档自带的页面设置。默认 A4；
          · `default_task_options`：版式项，给 xlsx 引擎的 print_options，也是新增文件的初值
            （DPI / 图片方向 / 排除末尾空白页 / 封面单独打印）；**空 = 从未配置**，
            引擎走旧行为（不传 print_options、新任务字段仍按原逻辑推导），
            所以"没动过的人升级后看不出差别"。

        `layout_before` 是**打开这一页之前**的版式快照（`task_options_to_print_options`）：
        用它判断这次到底有没有改到"会进 PDF"的那几个键。不传就按当前配置算（＝判据相等，
        不会触发重渲染）—— 单独调这个函数（例如验收脚本）时不会误伤队列。
        """
        try:
            if layout_before is None:
                layout_before = _GUI.task_options_to_print_options(self._config.task_options())
            if ppt_layout_before is None:
                ppt_layout_before = _GUI.task_options_to_ppt_options(self._config.task_options())
            self._config.paper_size = _GUI.normalize_paper_size(vals.get("paper"))
            # 只存**与出厂默认不同**的键（差量），不存整份：
            #   · 空 dict = 从未配置 = 引擎接到 None = 旧行为，这是"没动过的人升级后看不出差别"的依据；
            #   · 稀疏存储还能保住"没配过的键=按文件自动推导"（例如 duplex_mode 是按页面方向推的、
            #     blank_tail 是按 PDF 末尾检测的）。存整份等于把这些自动推导一律钉死成默认值。
            self._config.default_task_options = {
                k: v for k, v in vals.items() if _GUI.DEFAULT_TASK_OPTIONS.get(k) != v
            }
            # 按打印机队列保存自定义默认颜色模式（只写变动项，不创建空档案）
            if isinstance(printer_color_overrides, dict):
                for _pq, _pcm in printer_color_overrides.items():
                    _pqs = str(_pq or "").strip()
                    if not _pqs:
                        continue
                    _norm_cm = _GUI.normalize_printer_color_mode(_pcm)
                    _has_prof = _pqs in (self._config.printer_profiles or {})
                    if _norm_cm or _has_prof:
                        _cur_cm = _GUI.normalize_printer_color_mode(
                            getattr(self._config.get_profile(_pqs), "default_color_mode", ""))
                        if _norm_cm != _cur_cm:
                            self._config.update_profile(_pqs, default_color_mode=_norm_cm)
            # 版式默认值（纸张/方向/页边距/缩放/范围/选哪张表…）变了 ⇒ 队列里「跟随默认」
            # 的表格文件**必须按新版式重导**。旧代码只改配置、缓存 PDF 原样留着，于是
            # 「改了页边距/纸张，打出来还是老版式」，列表里的页数/方向也停在旧值
            # （2026-11-06 用户要求全面检查这类"改了配置但没重渲染"的问题）。
            _stale: dict[str, set] = {}
            _stale_ppt: dict[str, set] = {}
            try:
                if _GUI.task_options_to_print_options(self._config.task_options()) != layout_before:
                    for _tk, _tab in (self._config.tabs or {}).items():
                        if getattr(_tab, "frozen", False):
                            continue          # 冻结页是已上报订单的账目快照，一律不动
                        for _i, _job in enumerate(getattr(_tab, "jobs", []) or []):
                            if not self._job_is_spreadsheet(_job):
                                continue
                            if dict(getattr(_job, "xlsx_options", {}) or {}):
                                continue      # 自己有版式：跟自己的走，不受全局默认影响
                            _job.cached_pdf = ""
                            _job.page_count = 0
                            _stale.setdefault(_tk, set()).add(_i)
            except Exception:
                _GUI.logger.debug("表格版式默认值变化后作废旧 PDF 失败", exc_info=True)
            # 演示文稿版式默认值（打印内容/讲义张数/顺序/加框/隐藏页）变了 ⇒ 队列里
            # 「跟随默认」的演示文稿同样必须重导（与表格版式同一条口径）。
            try:
                if _GUI.task_options_to_ppt_options(self._config.task_options()) != ppt_layout_before:
                    for _tk, _tab in (self._config.tabs or {}).items():
                        if getattr(_tab, "frozen", False):
                            continue
                        for _i, _job in enumerate(getattr(_tab, "jobs", []) or []):
                            if not self._job_is_presentation(_job):
                                continue
                            if dict(getattr(_job, "ppt_options", {}) or {}):
                                continue      # 自己有版式：跟自己的走，不受全局默认影响
                            _job.cached_pdf = ""
                            _job.page_count = 0
                            _stale_ppt.setdefault(_tk, set()).add(_i)
            except Exception:
                _GUI.logger.debug("演示文稿版式默认值变化后作废旧 PDF 失败", exc_info=True)
            self._save_config()
            # 云端页数分析也要按同一份版式换算（管理员上传的表格/演示文稿）⇒ 配置
            # 一改就同步到正在跑的 CloudClient，避免分析与打印兜底各用一套默认。
            try:
                if getattr(self, "_cloud_client", None) is not None:
                    self._cloud_client.set_default_task_options(
                        self._config.default_task_options or {})
            except Exception:
                _GUI.logger.debug("同步默认任务参数到 CloudClient 失败", exc_info=True)
            # 双面模式也念出来：旧版在这里只念「双面/单面」，用户看不出翻转轴被钉成了什么，
            # 而"横向文件走了长边翻转"正是这个字段的现场问题（2026-12-02）。
            _dm_label = {"long-edge": "长边翻转", "short-edge": "短边翻转"}.get(
                str(vals.get("duplex_mode") or ""), "自动（按页面方向）")
            _cm_label = _GUI.COLOR_MODE_LABELS[
                _GUI._index_of(_GUI.COLOR_MODE_VALUES, vals.get("color_mode", "grayscale"))]
            _nup_val = _GUI.normalize_pages_per_sheet(vals.get("pages_per_sheet", 1))
            _nup_part = f"／每版{_nup_val}页" if _nup_val > 1 else ""
            _col_part = "／非对照" if not vals.get("collate", True) else ""
            self._log(f"⚙ 默认任务参数已保存：纸张 {self._config.paper_size}"
                      f"／{'双面' if vals.get('duplex') == 'on' else '单面'}"
                      f"·{_dm_label}"
                      f"／{_cm_label}{_nup_part}{_col_part}"
                      f"／{_GUI.ORIENTATION_LABELS[_GUI._index_of(_GUI.ORIENTATION_VALUES, vals.get('orientation'))]}"
                      f"／页边距 {vals.get('margin_left_cm')}cm（下一批打印生效）")
            for _tk, _rows in sorted(_stale.items()):
                self._schedule_render_reconvert(_rows, tab_key=_tk)
            for _tk, _rows in sorted(_stale_ppt.items()):
                self._schedule_render_reconvert(_rows, tab_key=_tk)
            return True
        except Exception as e:
            # 槽内异常在 PySide6 6.11 会直接崩进程，必须自己兜住
            _GUI.logger.exception("保存默认任务参数失败")
            _GUI.QMessageBox.warning(self, "默认任务参数",
                                f"保存失败：{type(e).__name__}: {e}")
            return False

    def _on_print_scale_options(self):
        """旧入口（菜单已并入「设置」）：打开「设置 → 打印缩放」。"""
        try:
            win = _GUI.SettingsWindow(self)
            win.open_page("print_scale")
            win.exec()
        except Exception:
            _GUI.logger.exception("打开打印缩放设置失败")
            _GUI.QMessageBox.warning(self, "打印缩放", "打开设置窗口失败，详见日志。")

    def _apply_print_scale(self, mode: str, percent: int) -> bool:
        """把「打印缩放」页的值写回配置（原 _on_print_scale_options 的保存体）。

        只管渲染那一路（`pdf_printer.plan_page_raster` 的缩放因子）：Word/PDF/图片
        最终都转成 PDF 再光栅化，所以都吃这一项；表格由 Excel 版式自己缩放，不叠加。
        值存在 `PrinterConfig.scale_mode/scale_percent`，随 print_config.json 落盘，
        **下一批打印生效**（已经在打的那一批不会中途换缩放）。
        """
        try:
            self._config.scale_mode = mode
            self._config.scale_percent = int(percent)
            self._save_config()
            self._sync_scale_edit()   # 右侧面板那一行跟着变（两个入口一份配置）
            self._log(f"🔍 打印缩放已设为：{_GUI.describe_scale(mode, percent)}（下一批打印生效）")
            return True
        except Exception as e:
            # 槽内异常在 PySide6 6.11 会直接崩进程，必须自己兜住
            _GUI.logger.exception("保存打印缩放失败")
            _GUI.QMessageBox.warning(self, "打印缩放",
                                f"保存失败：{type(e).__name__}: {e}")
            return False

    def _on_blank_split_options(self):
        """旧入口（菜单已并入「设置」）：打开「设置 → 空白页率拆单」。"""
        try:
            win = _GUI.SettingsWindow(self)
            win.open_page("blank_split")
            win.exec()
        except Exception:
            _GUI.logger.exception("打开空白页率拆单设置失败")
            _GUI.QMessageBox.warning(self, "空白页率拆单", "打开设置窗口失败，详见日志。")

    def _apply_blank_split(self, ask: bool, th_manual: float, th_auto: float,
                           min_blanks=None) -> bool:
        """把「空白页率拆单」页的值写回配置（原 _on_blank_split_options 的保存体）。

        只管**判定与问法**：一单里「整份单面」和「双面」文件混排时，单面文件各占一张纸、
        背面全空；空白页率达到这里的阈值就拆成「先打单面组 → 操作员取走 → 再打双面组」。
        2026-12-31 起还可按空白页张数触发（与比例是「或」关系；`min_blanks=None` =
        保持原值，兼容只传三个参数的旧调用方）。真数纸的是 blank_split.py（与打印同一套
        页序），这里只存两个比例阈值 + 一个张数阈值 + 一个询问开关。值随
        print_config.json 落盘，**下一批打印生效**。
        """
        auto_pairs = bool(getattr(self._printer_profile(), "auto_duplex", False))
        try:
            self._config.blank_split_ask = bool(ask)
            self._config.blank_split_threshold_manual = float(th_manual)
            self._config.blank_split_threshold_auto = float(th_auto)
            if min_blanks is not None:
                self._config.blank_split_min_blanks = max(0, min(999, int(min_blanks)))
            self._save_config()
            now = self._config.blank_split_threshold(auto_pairs)
            mb = self._config.blank_split_min_blanks_value()
            self._log(
                "🔲 空白页率拆单已设为：人工翻纸 ≥%.0f%% / 自动双面 ≥%.0f%% / "
                "或空白页 ≥%d 张，%s（下一批打印生效）"
                % (self._config.blank_split_threshold_manual * 100,
                   self._config.blank_split_threshold_auto * 100,
                   mb,
                   "达到拆单条件先询问" if self._config.blank_split_ask
                   else "达到拆单条件直接拆"))
            _GUI.logger.debug("空白页率拆单：当前机型阈值 %.2f / 张数阈值 %d",
                              now, mb)
            return True
        except Exception as e:
            # 槽内异常在 PySide6 6.11 会直接崩进程，必须自己兜住
            _GUI.logger.exception("保存空白页率拆单设置失败")
            _GUI.QMessageBox.warning(self, "空白页率拆单",
                                f"保存失败：{type(e).__name__}: {e}")
            return False

    def _apply_big_job_guard(self, chunk_sides: int, threshold: int,
                             pause_ms: int, gate: bool) -> bool:
        """把「大作业保护」页的值写回配置（2026-12-08 现场）。

        `chunk_sides=0` = 关闭分块（恢复「整单一个作业」）。两个值都夹到合法范围：
        块大小 0~400、起分阈值 0~100000、停顿 0~5000ms。值随 print_config.json 落盘，
        **下一批打印生效**（已经在打的那一批不会中途改块大小）。
        口径（双面偶数切、手动双面/攒批/虚拟打印机不分块）全在 pdf_printer 那一层，
        这里只存四个数字 + 一个开关。
        """
        try:
            self._config.big_job_chunk_sides = max(0, min(400, int(chunk_sides)))
            self._config.big_job_chunk_threshold = max(0, min(100000, int(threshold)))
            self._config.big_job_chunk_pause_ms = max(0, min(5000, int(pause_ms)))
            self._config.printer_health_gate = bool(gate)
            self._save_config()
            _cs, _th, _pm, _gate = self._config.big_job_guard()
            if _cs <= 0:
                self._log("🧱 大作业保护：已关闭分块（整单一个打印作业）；"
                          + ("提交前查打印机状态" if _gate else "不查打印机状态")
                          + "（下一批打印生效）")
            else:
                self._log(f"🧱 大作业保护：超过 {_th} 面按每块 {_cs} 面提交、块间停顿 {_pm}ms；"
                          + ("提交前查打印机状态" if _gate else "不查打印机状态")
                          + "（下一批打印生效）")
            return True
        except Exception as e:
            # 槽内异常在 PySide6 6.11 会直接崩进程，必须自己兜住
            _GUI.logger.exception("保存大作业保护设置失败")
            _GUI.QMessageBox.warning(self, "大作业保护",
                                f"保存失败：{type(e).__name__}: {e}")
            return False

    def _on_printer_duplex_capability(self):
        """旧入口（菜单已并入「设置」）：打开「设置 → 打印机双面能力」。

        人工结论（capability_source="manual"）**优先于自动探测且不被探测覆盖** ——
        这正是老机型（驱动虚报支持）唯一可靠的判据来源。
        """
        queue = (self._config.printer_name or "").strip()
        if not queue:
            _GUI.QMessageBox.information(self, "打印机双面能力",
                                    "请先在顶栏选择一台打印机，再设置它的双面能力。")
            return
        try:
            win = _GUI.SettingsWindow(self)
            win.open_page("duplex")
            win.exec()
        except Exception:
            _GUI.logger.exception("打开打印机双面能力设置失败")
            _GUI.QMessageBox.warning(self, "打印机双面能力", "打开设置窗口失败，详见日志。")

    def _apply_duplex_capability(self, queue: str, values: dict, push: bool = True) -> bool:
        """把对话框结果写进该队列档案并落盘（读写都在 printer_config 层，GUI 不另开口子）。

        `push=True`（默认）时顺手把这次人工结论上报云端（`/api/printer/capability`），
        这样别的设备/重装后的本机不用再盖一遍章 —— 见 `capability_sync.py` 顶部说明。
        云端回填本机档案时传 `push=False`（避免"本地写 → 上报 → 云端写 → 再下发"的回声）。
        """
        try:
            self._config.update_profile(queue, **values)
        except Exception as e:
            self._log(f"⚠ 打印能力档案写入失败：{type(e).__name__}: {e}")
            _GUI.QMessageBox.warning(self, "打印机双面能力", f"档案写入失败：{e}")
            return False
        self._save_config()
        # 能力变了 ⇒ 攒批入口显隐、「双面（手动翻纸）」文案、无人值守挂起判据都要立刻跟变
        self._duplex_warned = ""
        try:
            self._set_stack_checkbox(self._stack_mode_on())
            self._sync_stack_button()
            self._update_duplex_label()
        except Exception as e:
            _GUI.logger.debug(f"能力变更后的 UI 刷新失败（忽略）: {e}")
        try:
            self._log(f"🖨 打印机双面能力已更新：{queue} → {self._config.get_profile(queue).summary()}")
        except Exception:
            _GUI.logger.debug("打印双面能力日志输出失败（忽略）", exc_info=True)
        if push:
            self._report_printer_capabilities_to_cloud()
        return True

    # ── 双面能力：云端记录 ⇄ 本地配置（2026-12-08 现场：1020 被驱动虚报成"支持自动双面"）──

    def _printer_capability_identity(self, queue: str) -> tuple:
        """队列 → (驱动名, 端口名)（给云端存描述；取不到就空串，绝不影响同步）。"""
        try:
            return _GUI.pdf_printer.printer_identity(queue)
        except Exception:
            return ("", "")

    def _report_printer_capabilities_to_cloud(self) -> None:
        """把本机在役打印队列的双面能力上报云端（后台线程，主线程绝不阻塞在 HTTP 上）。"""
        client = getattr(self, "_cloud_client", None)
        if client is None or not getattr(self, "_cloud_connected", False):
            return
        try:
            items = _GUI.capability_sync.build_report(
                self._config.printer_profiles or {},
                current_queue=(self._config.printer_name or ""),
                identity=self._printer_capability_identity,
            )
        except Exception:
            _GUI.logger.debug("组装双面能力上报失败（忽略）", exc_info=True)
            return
        if not items:
            return
        threading.Thread(target=self._report_caps_worker, args=(client, items),
                         daemon=True, name="printer-caps-report").start()

    def _report_caps_worker(self, client, items) -> None:
        try:
            ok, data = client.report_printer_capabilities(items)
            if ok:
                _GUI.logger.info(f"☁ 已上报 {len(items)} 个打印队列的双面能力")
            else:
                _GUI.logger.debug(f"双面能力上报未成功（忽略）: {str((data or {}).get('message', ''))[:120]}")
        except Exception:
            _GUI.logger.debug("双面能力上报线程失败（忽略）", exc_info=True)

    def _apply_cloud_capabilities(self, state: dict) -> int:
        """（主线程）把云端已盖章的双面能力回填到本机 `printer_profiles.json`。

        只采纳 `source="manual"` 的结论、只改能力四件套（见 capability_sync.plan_updates）；
        本机更新的章不会被云端旧章翻案。没有任何需要改的条目时连落盘都不做。
        """
        caps = (state or {}).get("capabilities")
        if not isinstance(caps, dict) or not caps:
            return 0
        sig = _GUI.capability_sync.caps_signature(caps)
        if sig == getattr(self, "_cloud_caps_sig", None):
            return 0
        try:
            updates = _GUI.capability_sync.plan_updates(caps, self._config.printer_profiles or {})
        except Exception:
            _GUI.logger.debug("云端能力解析失败（忽略）", exc_info=True)
            return 0
        self._cloud_caps_sig = sig
        if not updates:
            return 0
        applied = []
        for u in updates:
            try:
                self._config.update_profile(u["queue"], **u["values"])
                applied.append(u["queue"])
            except Exception:
                _GUI.logger.debug(f"云端能力回填失败（{u.get('queue')}）", exc_info=True)
        if not applied:
            return 0
        self._save_config()
        self._duplex_warned = ""
        try:
            self._set_stack_checkbox(self._stack_mode_on())
            self._sync_stack_button()
            self._update_duplex_label()
        except Exception:
            _GUI.logger.debug("云端能力回填后的 UI 刷新失败（忽略）", exc_info=True)
        for queue in applied:
            try:
                self._log(f"☁ 云端双面能力已写入本机：{queue} → "
                          f"{self._config.get_profile(queue).summary()}")
            except Exception:
                pass
        return len(applied)

    def _manual_flip_required_for(self, jobs) -> bool:
        """这批任务是否"必须人工翻纸"：本机不支持自动双面 **且** 含双面文件。

        用于拦住无人值守路径（无障碍自动打印 / 预约到点）——那种场景没人翻纸，
        自动开打只会打出半成品（只印了第 1 趟）或静默单面。"""
        prof = self._printer_profile()
        if not (prof.auto_duplex is False and prof.manual_duplex):
            return False
        return any((getattr(j, "duplex", "off") or "off") == "on" for j in jobs)

    def _hold_for_manual_duplex(self, jobs, tab_key: str, reason: str) -> bool:
        """无人值守路径（**目前只剩「预约到点」**）遇到"需人工翻纸"的订单 → 挂起。

        返回 True = 已挂起（调用方必须直接 return，不要再去启动打印）。
        为什么不静默改单面：顾客按双面付了钱，改单面是少收费 + 多费纸；
        为什么不入重试队列：重试也没有人翻纸，只会每 10s 空转。改为在标签页亮 ⏸ 标记，
        订单保持未打印（不回报失败），等人工点「开始打印」。

        ⚠ **无障碍打印已不走这里**（2026-10-20 用户要求）：顾客勾了无障碍就是要「直接开始」，
        所以 `_process_auto_print_order` 会直接 accept + 打第 1 趟，翻纸窗照旧弹出等第 2 趟确认。
        别把这条再塞回无障碍路径。"""
        if not self._manual_flip_required_for(jobs):
            return False
        tab = self._config.tabs.get(tab_key)
        if tab is not None:
            tab.manual_duplex_pending = True
            self._save_config()
        self._log(f"⏸ {reason}：含双面文件，而当前打印机「{self._config.printer_name}」"
                  f"不支持自动双面（需人工翻纸）—— 本机已挂起（不回报失败），"
                  f"请人工点「开始打印」（第 1 趟打完后会弹窗提示翻纸）")
        self._refresh_tab_display()
        return True

    # ── 手动双面常驻翻纸窗（对齐 HP 官方：打印一开始就在，不是打完才弹）──

    def _ensure_duplex_dialog(self) -> _GUI.ManualDuplexDialog:
        dlg = getattr(self, "_duplex_dialog", None)
        if dlg is None:
            # 不传 parent：本窗必须是独立顶层窗（见 _make_resident_tool_window）
            dlg = _GUI.ManualDuplexDialog()
            dlg.continue_requested.connect(self._on_duplex_continue)
            dlg.skip_requested.connect(self._on_duplex_skip)
            # 纯时间放行（2026-11-09）：闸门到点时若窗口被关了/最小化了，这里把它重新立起来
            dlg.flip_gate_opened.connect(lambda: self._show_duplex_dialog(dlg))
            # 确认态（上一个任务第 2 趟可能还在出纸）：操作员按「✔ 确定上一个任务已完成」
            dlg.prev_pass2_confirmed.connect(self._on_prev2_confirmed)
            self._duplex_dialog = dlg
            # 翻纸窗是置顶常驻窗：它盖着的 QMessageBox 会**永久空白**（见 _MsgBoxAboveFlipWindow
            # 顶部现场记录）。装一个应用级事件过滤器，翻纸窗可见时给消息框补置顶。
            if getattr(self, "_msgbox_topmost_guard", None) is None:
                _app = _GUI.QApplication.instance()
                if _app is not None:
                    _guard = _GUI._MsgBoxAboveFlipWindow(self)
                    _app.installEventFilter(_guard)
                    self._msgbox_topmost_guard = _guard
        return dlg

    def _show_duplex_dialog(self, dlg: _GUI.ManualDuplexDialog):
        """把常驻窗立到最前：置顶 + 抢焦点 + 任务栏闪烁（否则操作员注意不到打印机在等着）。"""
        try:
            if dlg.isMinimized():
                dlg.showNormal()
            else:
                dlg.show()
            self._place_resident_window(dlg)
            _GUI._fit_resident_window_on_screen(dlg)      # 已被拖到够不着的位置 ⇒ 下次显示拉回来
            dlg.raise_()
            dlg.activateWindow()
            _GUI.QApplication.alert(self, 0)          # 任务栏闪烁，叫回操作员
        except Exception:
            pass

    # ── 脱离主窗口后的三件配套事（见 _make_resident_tool_window）──

    def _place_resident_window(self, dlg):
        """常驻窗第一次显示时摆到主窗口正中（只摆一次，之后尊重操作员拖到的位置）。

        脱离 owner 后系统不再按父窗口帮我们摆位，不摆的话它会落在屏幕左上角/系统默认位置，
        看起来像「程序乱弹窗」。主窗口收在托盘里（不可见）时不动它 —— 没有可参照的中心，
        硬摆反而会把它抖到别的屏幕上。

        ⚠ 摆完必须夹进屏幕（_fit_resident_window_on_screen）：主窗口靠上/比屏幕还高时，
        中心减半个窗高算出来的 y 是负数，标题栏会被推到屏幕外 —— 窗口看着像无边框，而且
        拖不动（原生窗口只有标题栏能拖）。2026-11-24 现场就是这么来的。
        """
        if getattr(dlg, "_hn_placed", False):
            return
        try:
            if not self.isVisible():
                return
            if dlg.isMaximized() or dlg.isFullScreen():
                dlg._hn_placed = True
                return
            owner_geo = self.frameGeometry()
            fg = dlg.frameGeometry()
            dlg.move(owner_geo.center().x() - fg.width() // 2,
                     owner_geo.center().y() - fg.height() // 2)
            _GUI._fit_resident_window_on_screen(dlg)
            dlg._hn_placed = True
        except Exception:
            pass

    def _raise_resident_windows(self):
        """主窗口被激活时，把常驻窗抬到主窗口之上（只 raise，不抢焦点）。

        原来是 Windows 的 owner 规则帮我们维持这个层次；脱离之后没人管，主界面一激活就会盖住
        攒批列表，而它们又是工具窗（没有任务栏按钮），操作员再也点不回来。翻纸窗本身置顶、
        不受影响；攒批列表靠这里维持「主界面看得见，它也看得见」。
        """
        for attr in ("_duplex_dialog", "_split_dialog", "_stack_queue_dialog"):
            dlg = getattr(self, attr, None)
            if dlg is None:
                continue
            try:
                if dlg.isVisible():
                    dlg.raise_()
            except (RuntimeError, AttributeError):
                pass

    def _close_resident_windows(self):
        """真退出前收掉两个常驻窗（hide + deleteLater，不走 close()）。

        为什么不 close()：ManualDuplexDialog.closeEvent 把「关窗」解释成跳过本任务
        （_mode ∈ pass1/flip/flip_gate ⇒ 记跳过），退出时绝不能因为收窗口就把一整批纸判成
        跳过/失败；只 hide 就已经能让「最后一个窗口关闭」成立，剩下交给进程退出。
        为什么必须收：它们已经不是主窗口的子对象，主窗口关掉不会带走它们 —— 托盘不可用时
        setQuitOnLastWindowClosed 没被置 False，留一个可见窗口在那儿事件循环就不退（进程僵着）。

        ⚠ 收完必须把引用清成 None（2026-12-01 现场）：closeEvent 先收窗、后问
        「攒批 / 打印中 / 未打印标签页」，三条取消路径都从 `event.ignore()` 直接 return，
        进程继续活着。属性里若留着已 deleteLater 的壳子，`_ensure_*` 的「None 才新建」
        就永远返回那个死对象 —— 2 秒心跳的 `_sync_stack_list_visible` 每轮抛
        `RuntimeError: libshiboken: Internal C++ object (StackQueueDialog) already deleted`
        （12-01 22:14~22:18 写了 137 条），翻纸窗也再也立不起来（现场 HN20261201-0049
        第 1 趟打完 1 张纸，操作员拿不到「继续打第 2 趟」）。清空后 `_ensure_*` 才能重建。
        """
        for attr in ("_duplex_dialog", "_split_dialog", "_stack_queue_dialog"):
            dlg = getattr(self, attr, None)
            setattr(self, attr, None)      # 死引用一律就地清掉，见上
            if dlg is None:
                continue
            try:
                dlg.hide()
                dlg.deleteLater()
            except (RuntimeError, AttributeError):
                pass

    def _restore_after_cancelled_exit(self):
        """退出被取消（`event.ignore()` 之后）：把 closeEvent 早期拆掉的东西装回去。

        为什么需要（2026-12-01 现场）：closeEvent 先收常驻窗、停外部打印监视与智能
        助手接口，然后才问「攒批 / 打印中进行 / 未打印标签页」；操作员在问答里选「否（先
        打完）/ 取消（继续打印）/ 去到这个标签页」时从 `event.ignore()` 直接 return，进程
        照旧跑 —— 于是
          · 外部打印监视与助手接口（127.0.0.1:10056）此后再也不会自己起来：外部作业全漏账，
            智能助手控制口整段消失；
          · 两个常驻窗已被 hide + deleteLater，攒批列表不出现，翻纸窗不出现 = 第 2 趟没人
            能确认（纸会一直躺在出纸槽里，等 10 分钟闸门）。
        这里按各自开关恢复：监视看 `external_watch_enabled`，助手接口看
        `agent_api.is_enabled()`；两个常驻窗不预建（建了会当场弹出来），交给
        `_ensure_*` 按需重建（`_close_resident_windows` 已把死引用清空）。
        """
        try:
            self._restore_external_watch()
        except Exception as e:
            _GUI.logger.warning(f"取消退出后恢复外部打印监视失败: {e}")
        try:
            self._start_agent_api(announce=False)
        except Exception as e:
            _GUI.logger.warning(f"取消退出后恢复智能助手接口失败: {e}")
        self._log("↩ 已取消退出：外部打印监视 / 智能助手接口已恢复，常驻提示窗按需重新出现")

    # ── 拆单打印常驻窗（2026-12-31 用户要求：拆单触发的所有确认/进度共用一个窗口）──

    def _ensure_split_dialog(self):
        """按需建拆单常驻窗（独立顶层窗，置顶；与手动翻纸窗同一套常驻窗管理）。"""
        dlg = getattr(self, "_split_dialog", None)
        if dlg is None:
            dlg = _GUI.SplitPrintDialog(
                theme_manager=getattr(self, "_theme_manager", None))
            dlg.split_choice.connect(self._on_split_dialog_choice)
            dlg.pickup_choice.connect(self._on_split_dialog_pickup)
            dlg.chunk_continue.connect(self._on_split_dialog_chunk)
            self._split_dialog = dlg
        return dlg

    def _show_split_dialog(self, dlg):
        """把拆单常驻窗立到最前（置顶 + 抢焦点 + 任务栏闪烁），与翻纸窗同一套。"""
        try:
            if dlg.isMinimized():
                dlg.showNormal()
            else:
                dlg.show()
            self._place_resident_window(dlg)
            _GUI._fit_resident_window_on_screen(dlg)
            dlg.raise_()
            dlg.activateWindow()
            _GUI.QApplication.alert(self, 0)
        except Exception:
            pass

    def _hide_split_dialog(self):
        """收起拆单常驻窗（整单结束 / 交给手动双面窗 / 拆单被取消时）。"""
        dlg = getattr(self, "_split_dialog", None)
        if dlg is None:
            return
        try:
            dlg.finish()
        except (RuntimeError, AttributeError):
            self._split_dialog = None

    def _on_split_dialog_choice(self, choice: str, remember: bool = False) -> None:
        """拆单窗的「拆成两次 / 仍一次打完」→ 回执 worker（记住不再问时顺手落盘）。"""
        try:
            if choice == "split" and remember:
                try:
                    self._config.blank_split_ask = False
                    self._save_config()
                    self._log("✓ 已记住：以后达到拆单条件直接拆成两次，不再询问")
                except Exception:
                    _GUI.logger.debug("保存「空白页拆单不再询问」失败", exc_info=True)
            if self._worker is not None:
                self._worker.confirm_blank_split(choice, remember=bool(remember))
            else:
                self._log("⚠ 打印线程已结束，这次拆单选择没有生效")
        except Exception:
            _GUI.logger.exception("处理拆单窗口选择失败")

    def _on_split_dialog_pickup(self, taken: bool = True) -> None:
        """拆单窗的「已取走，开始打印双面文件 / 还没取走，照打」→ 回执 worker。"""
        try:
            self._log("✓ 已确认取走单面组，开始打印双面文件" if taken
                      else "⚠ 单面组还没取走：仍继续打印双面文件（取纸时注意别混叠）")
            if self._worker is not None:
                self._worker.confirm_split_pickup(bool(taken))
        except Exception:
            _GUI.logger.exception("处理单面组取纸回执失败")

    def _on_split_dialog_chunk(self, go: bool = True) -> None:
        """大作业分块窗的「开始打印下一块 / 停止后续分块」→ 回执 worker。"""
        try:
            if self._worker is not None:
                self._worker.confirm_big_job_chunk(bool(go))
            else:
                self._log("⚠ 打印线程已结束，这次分块确认没有生效")
        except Exception:
            _GUI.logger.exception("处理大作业分块回执失败")

    def _on_split_stage(self, payload=None) -> None:
        """worker 的拆单常驻窗阶段更新（拆单子批 / 大作业分块共用同一个窗口）。"""
        p = payload if isinstance(payload, dict) else {}
        mode = str(p.get("mode") or "blank")
        stage = str(p.get("stage") or "")
        if stage in ("aborted", "done"):
            self._hide_split_dialog()
            return
        dlg = self._ensure_split_dialog()
        try:
            if mode == "blank":
                if stage in ("printing_simplex", "printing_rest"):
                    dlg.show_blank_printing(
                        "simplex" if stage == "printing_simplex" else "rest", p)
                    self._show_split_dialog(dlg)
            elif mode == "big_job":
                if stage == "printing":
                    dlg.show_big_job_printing(p)
                    self._show_split_dialog(dlg)
                elif stage == "waiting_next":
                    dlg.show_big_job_wait(p)
                    self._show_split_dialog(dlg)
        except Exception:
            _GUI.logger.exception("更新拆单打印窗口失败")
            # 窗口画不出来也不能把 worker 卡死：放行（大作业继续下一块）
            if mode == "big_job" and stage == "waiting_next" and self._worker is not None:
                try:
                    self._worker.confirm_big_job_chunk(True)
                except Exception:
                    pass

    def _on_duplex_plan(self, sheets: int, estimate_sec: float):
        """批次开始播报「第 1 趟几张纸 / 预计多久」——常驻窗据此计时并按超时变色。"""
        self._duplex_plan_info = (int(sheets or 0), float(estimate_sec or 0.0))

    def _on_duplex_order(self, text: str):
        """本批正在打印的订单号（2026-12-02 用户要求）→ 翻纸窗顶部那一行。

        窗口是常驻复用的，所以号码跟着批次走：先存下来（窗口可能还没建，等
        announce/announce_waiting 建窗时再补上去），已有窗口就当场刷新。
        空串（取号失败 / 旧批次）⇒ 那一行藏掉，不留「订单号：」空壳。
        """
        self._duplex_order_text = str(text or "").strip()
        dlg = getattr(self, "_duplex_dialog", None)
        if dlg is None:
            return
        try:
            dlg.set_order_number(self._duplex_order_text)
        except (AttributeError, RuntimeError):
            # 测试桩/旧对象没有这个方法：号码已经存下，建窗时照样会补上，不必打断批次
            pass

    def _on_duplex_waiting(self, text: str):
        """上一个任务的纸还在出 → 常驻窗先立起来，但**不计时**（等队列排空才从 0 起跑）。

        为什么要单独一态：计时起点若早于真正开始送纸的时刻，操作员看到的就是
        「已用 02:07 / 预计 00:42（超出 85 秒）」而实际只有 6 张纸 —— 数据是假的，
        预警颜色也跟着假。攒批第 1 趟不走这个窗（`_print_stack_pass1` 不发本信号）。"""
        self._hide_split_dialog()
        dlg = self._ensure_duplex_dialog()
        sheets, est = getattr(self, "_duplex_plan_info", (0, 0.0))
        try:
            prof = self._printer_profile()
            dlg.announce_waiting(text, sheets=sheets, estimate_sec=est,
                                 gate_ratio=prof.gate_ratio, gate_extra=prof.flip_ready_sec)
            dlg.set_speed_hint(prof.speed_summary())
        except Exception:
            dlg.announce_waiting(text, sheets=sheets, estimate_sec=est)
        try:
            # 窗口可能是刚建出来的（duplex_order 先到、当时还没有窗口）⇒ 这里补一次号码
            dlg.set_order_number(getattr(self, "_duplex_order_text", ""))
        except (AttributeError, RuntimeError):
            pass
        self._show_duplex_dialog(dlg)

    def _on_duplex_announce(self, text: str):
        """批次真的开打（上一批次已结束/队列已排空）→ 常驻窗切「正在打印第 1 趟」，计时从 0 起。"""
        # 2026-12-31：空白页拆单的第 2 批（双面组）从这里交给手动双面常驻窗继续显示，
        # 两个置顶常驻窗不能同时盖在屏幕上。
        self._hide_split_dialog()
        dlg = self._ensure_duplex_dialog()
        sheets, est = getattr(self, "_duplex_plan_info", (0, 0.0))
        try:
            prof = self._printer_profile()
            dlg.announce(text, sheets=sheets, estimate_sec=est,
                         gate_ratio=prof.gate_ratio, gate_extra=prof.flip_ready_sec)
            dlg.set_speed_hint(prof.speed_summary())
        except Exception:
            dlg.announce(text, sheets=sheets, estimate_sec=est)
        try:
            # 新批次的订单号（duplex_order 先到；窗口可能是这次才建出来的）
            dlg.set_order_number(getattr(self, "_duplex_order_text", ""))
        except (AttributeError, RuntimeError):
            pass
        self._show_duplex_dialog(dlg)

    def _on_duplex_speed_sample(self, sheets: int, seconds: float):
        """第 1 趟**实测**（程序侧权威值，与操作员按不按按钮无关）→ 两用：

        ① 常驻窗按它标注「打印实测」（**不冻结计时**：第 1 趟何时结束由操作员点「继续」决定）；
        ② 写进本机打印队列档案自动学习（真实作业就是最好的样本，零额外用纸；
           异常样本由 add_speed_sample 内部丢弃）。

        ⚠ 这笔"实测"可能是**打印机提前回报的假数据**（主机型打印机只回报"数据送进端口"，
        不回报"纸打完"）：早于翻纸闸门（预估 × 放行比例 + 翻页准备时间；算出 <1 秒则不设闸门）的一律不采信 ——
        既不冻结计时（真实用时还在走，见 ManualDuplexDialog.is_early_signal），也不写进
        速度样本（写进去会把预估带塌到几秒，连带闸门自己一起失效：2026-10-18~19 现场）。"""
        dlg = getattr(self, "_duplex_dialog", None)
        try:
            early = bool(dlg is not None and dlg.is_early_signal(seconds))
        except Exception:
            early = False
        if early:
            self._log(f"  ⚠ 第 1 趟回报 {float(seconds):.1f}s（{int(sheets)} 张）早于预估闸门"
                      f"（预估 {_GUI.format_duration(dlg._pass1_est)}）—— 打印机只回报「开始打印」，"
                      f"这笔实测不可信：不冻结计时、不写速度样本")
            return
        # ① 只把这一笔记进窗口做**并列显示**，**不冻结计时**（2026-11-13 用户现场：
        #    还没点「继续」，计时却停在 01:58 —— 那是这笔打印实测，不是第 1 趟结束）。
        #    第 1 趟何时结束只由操作员点击决定；他搬纸那段时间也算进去（见 note_pass1_measured）。
        try:
            if dlg is not None:
                dlg.note_pass1_measured(seconds)
        except Exception:
            pass
        # ② 学习（与第 2 趟实测共用同一套写入，见 _record_speed_sample）
        self._record_speed_sample(sheets, seconds)

    def _record_speed_sample(self, sheets: int, seconds: float, label: str = "") -> bool:
        """把一笔实测耗时写进本机打印队列档案（第 1 趟 / 第 2 趟共用同一条口径）。

        label 只进日志（例如「（第 2 趟）」）。`add_speed_sample` 内部的物理下限会丢掉
        不可能的样本；成功才落盘并重算 a/b（日志格式与历史保持一致，验收按它断言）。
        """
        try:
            prof = self._printer_profile()
            if not prof.add_speed_sample(sheets, seconds):
                self._log(f"  ⚠ 速度样本被丢弃（物理上不可能：{int(sheets)} 张 "
                          f"{float(seconds):.1f}s{label}；打印机提前回报时就是这样）")
                return False
            self._config.update_profile(self._config.printer_name,
                                        speed_samples=prof.speed_samples)
            self._save_config()
            a, b = prof.speed_fit()
            self._log(f"  📈 已记入速度样本（第 {len(prof.speed_samples)} 条{label}）："
                      f"启动 ≈{a:.0f}s + 每张 ≈{b:.1f}s")
            return True
        except Exception as e:
            self._log(f"⚠ 速度样本写入失败（不影响打印）：{type(e).__name__}: {e}")
            return False

    def _on_duplex_pass2_watch(self, text: str, sheets: int, estimate_sec: float,
                               elapsed_sec: float):
        """上一批的**第 2 趟**可能还在出纸 → 常驻窗切「确认态」，问操作员一句（2026-11-12）。

        与 `_on_duplex_announce` 的区别：这里**不能**走 `announce()` —— 那会把计时从 0
        起跑、显示成"本批第 1 趟"，正是当年"计时起点早于送纸"的老 bug。这里走
        `announce_prev_pass2()`：显示的是上一批第 2 趟的已用/预计，按钮叫
        「✔ 确定上一个任务已完成」。

        放行比例（2026-11-23）：`prof.gate_ratio` 必须传下去 —— 确认按钮不到
        「上一批第 2 趟预估 × 比例」是禁用态（防误触），这里的接线就是那条比例的来源
        （与 `_on_duplex_announce` / `_on_duplex_waiting` 同一个档案字段）。
        """
        dlg = self._ensure_duplex_dialog()
        try:
            prof = self._printer_profile()
            dlg.announce_prev_pass2(text, sheets=int(sheets or 0),
                                    estimate_sec=float(estimate_sec or 0.0),
                                    elapsed_sec=float(elapsed_sec or 0.0),
                                    gate_ratio=prof.gate_ratio)
            dlg.set_speed_hint(prof.speed_summary())
        except Exception:
            dlg.announce_prev_pass2(text, sheets=int(sheets or 0),
                                    estimate_sec=float(estimate_sec or 0.0),
                                    elapsed_sec=float(elapsed_sec or 0.0))
        self._show_duplex_dialog(dlg)

    def _on_prev2_confirmed(self):
        """操作员按「✔ 确定上一个任务已完成」= 认定上一批第 2 趟的纸出齐了。

        计时器挂在 MainWindow 上（跨 worker 存活），所以这一步就是 `Pass2Watch.confirm()`：
        worker 的闸门看到事件后往下走，并**自己取走**这笔实测（发 duplex_pass2_sample）。
        这里只补一句日志，不动档案（避免两处各写一次样本）。
        """
        w = getattr(self, "_pass2_watch", None)
        sec = 0.0
        try:
            if w is not None:
                sec = float(w.confirm() or 0.0)
        except Exception:
            sec = 0.0
        self._log(f"  ✔ 已确认上一个任务的第 2 趟打完了（第 2 趟已用 "
                  f"{_GUI.format_duration(sec)}）→ 本批第 1 趟马上开始")

    def _on_duplex_pass2_sample(self, sheets: int, seconds: float):
        """上一批第 2 趟的实测（**只有操作员亲手确认过才发**）→ 写进同一份速度档案。

        ⚠ 这里绝不能调 `dlg` 的冻结计时：那是**新批次**的窗口，它自己的第 1 趟
        计时刚要起跑，被冻在 0 会让操作员看到"已用 00:00"。第 2 趟的实测只影响学习。
        """
        self._log(f"  📏 上一批第 2 趟实测：{int(sheets)} 张 {float(seconds):.1f}s"
                  "（操作员确认出纸已齐）")
        self._record_speed_sample(sheets, seconds, label="（第 2 趟）")

    def _speed_settings_block_reason(self) -> str:
        """打开「打印速度」窗 / 开始测速前的统一闸门（返回 "" = 可以）。

        两件事必须拦：① 打印机正忙（正在打）；② 出纸槽里还有没打第 2 趟的攒批纸叠 ——
        测速要打 11 张纸，插进那一叠会让整叠第 2 趟的逆序配对整体错位（铁律①）。
        """
        if self._worker is not None and self._worker.isRunning():
            return "打印机正忙"
        if self._stack_open_for_business():
            return "攒批未完成"
        return ""

    def _on_calibrate_speed(self):
        """旧入口（菜单已并入「设置」）：打开「设置 → 打印速度」。

        方法名保持不变：`other/tests/verify_stack_gate_exclusive.py` ④ 直接调它验
        「出纸槽里有未完成的手动双面纸叠时必须被拒」—— 那道闸门放在**打开窗口之前**
        （与旧行为一致：旧版连窗口都不给开，因为整窗都是测速/放行的参数）。
        自动双面机型不拦：那一页是只读说明，进得去也改不了东西。
        """
        try:
            if self._printer_profile().auto_duplex is not True:
                reason = self._speed_settings_block_reason()
                if reason == "打印机正忙":
                    _GUI.QMessageBox.information(self, "打印机正忙",
                                            "当前有打印任务在进行，请等它结束后再调整速度设置。")
                    return
                if reason == "攒批未完成":
                    # 🔴-3 旁路之三：测速会打出 11 张纸，插进未完成的攒批纸叠会让整叠乱序。
                    # 窗口里的「打印测速」按钮走同一道闸门（`_start_speed_calibration`）。
                    _GUI.QMessageBox.information(
                        self, "攒批未完成",
                        "出纸槽里还有未完成的手动双面纸叠（第 2 趟还没打）。" + chr(10) + chr(10) +
                        "测速会打出 11 张纸，插进这一叠会让整叠的逆序配对报废。" + chr(10) +
                        "请先处理完纸叠（打完第 2 趟 / 放弃整叠）再测速。")
                    self._log("🕐 测速被拒：出纸槽里有未完成的手动双面纸叠")
                    return
            win = _GUI.SettingsWindow(self)
            win.open_page("print_speed")
            win.exec()
        except Exception:
            _GUI.logger.exception("打开打印速度设置失败")
            _GUI.QMessageBox.warning(self, "打印速度", "打开设置窗口失败，详见日志。")

    def _apply_next_order_gate(self, enabled: bool) -> bool:
        """只写「下一单出纸闸门」开关（自动双面机型上设置页的速度段是只读的）。"""
        try:
            self._config.update_profile(self._config.printer_name,
                                        next_order_gate=bool(enabled))
            self._save_config()
        except Exception as e:
            _GUI.logger.exception("保存下一单出纸闸门失败")
            _GUI.QMessageBox.warning(self, "下一单出纸闸门",
                                f"保存失败：{type(e).__name__}: {e}")
            return False
        try:
            prof = self._printer_profile()
            self._log(f"🖨 下一单出纸闸门：{'开' if enabled else '关'}"
                      + ("（自动双面机型强制生效，开关只影响存档显示）"
                         if prof.auto_duplex is True else ""))
        except Exception:
            _GUI.logger.debug("闸门日志输出失败（忽略）", exc_info=True)
        return True

    def _apply_print_speed(self, vals: dict) -> bool:
        """把「打印速度」页的值写进当前队列档案（原 _on_calibrate_speed 的保存体）。"""
        try:
            self._config.update_profile(self._config.printer_name, **vals)
            self._save_config()
        except Exception as e:
            _GUI.logger.exception("保存打印速度设置失败")
            _GUI.QMessageBox.warning(self, "打印速度",
                                f"保存失败：{type(e).__name__}: {e}")
            return False
        try:
            a, b = self._printer_profile().speed_fit()
            ratio = int(round(vals["gate_ratio"] * 100))
            extra = vals["flip_ready_sec"]
            self._log(f"🕐 打印速度设置已保存：启动 {vals['speed_manual_a']:.0f}s"
                      f"（{'手动' if vals['speed_manual_a'] else '自动'}）+ 每张 "
                      f"{vals['speed_manual_b']:.1f}s"
                      f"（{'手动' if vals['speed_manual_b'] else '自动'}）"
                      f" → 当前模型 启动 ≈{a:.0f}s + 每张 ≈{b:.1f}s；"
                      f"翻纸放行 = 预估 {ratio}%"
                      + (f" + {extra:.0f}s" if extra else "")
                      + "（下一批打印生效）")
        except Exception:
            _GUI.logger.debug("打印速度日志输出失败（忽略）", exc_info=True)
        return True

    def _start_speed_calibration(self):
        """「打印速度」窗里的「▶ 打印测速」：打 1 张 + 10 张空白页自动计时，写进本机档案。

        预估平时靠"每次真实打印自动采样"越用越准，但刚装好时没有样本；两点标定把这件事提前
        （11 张纸、单面、不需要人翻纸，远程也能做）。"""
        prof = self._printer_profile()
        if prof.auto_duplex is True:
            # 自动双面机型上「第 1 趟耗时」没有消费者：这 11 张纸测出来的模型永远不会被用到。
            _GUI.QMessageBox.information(
                self, "不需要测速",
                "本机已确认「支持自动双面」：双面由驱动一次成型，没有「第 1 趟」、"
                "也没有人工翻纸 ——" + chr(10) +
                "这套预估对本机没有用处，不用打这 11 张纸。")
            return
        reason = self._speed_settings_block_reason()
        if reason == "打印机正忙":
            _GUI.QMessageBox.information(self, "现在不能测速", "打印机正忙，等它结束后再测速。")
            return
        if reason == "攒批未完成":
            _GUI.QMessageBox.information(
                self, "现在不能测速",
                "出纸槽里还有未完成的手动双面纸叠（第 2 趟还没打）——" + chr(10) +
                "测速会打出 11 张纸，插进这一叠会让整叠的逆序配对报废。" + chr(10) +
                "请先处理完纸叠再测速。")
            return
        cur = getattr(self, "_speed_cal_worker", None)
        if cur is not None and cur.isRunning():
            _GUI.QMessageBox.information(self, "测速进行中", "上一次测速还没结束，请稍候。")
            return
        queue = self._config.printer_name or "(系统默认打印机)"
        reply = _GUI.QMessageBox.question(
            self, "打印测速",
            f"将对「{queue}」打印 <b>1 张 + 10 张空白页</b>（单面，共 11 张纸；"
            f"空白页不费碳粉，也不需要翻纸）。" + chr(10) + chr(10) +
            f"用来测出「启动开销 + 每张纸耗时」，之后翻纸窗就能显示第 1 趟的预计耗时。" + chr(10) +
            f"请确认纸盒有纸，然后点「开始」。",
            _GUI.QMessageBox.Ok | _GUI.QMessageBox.Cancel, _GUI.QMessageBox.Cancel)
        if reply != _GUI.QMessageBox.Ok:
            return
        w = _GUI.SpeedCalibrationWorker(self._config.printer_name)
        w.log.connect(self._log)
        w.done.connect(self._on_speed_calibration_done)
        self._speed_cal_worker = w
        self._log(f"🕐 开始测速：{queue} —— 打 1 张 + 10 张空白页（单面）")
        w.start()

    def _on_speed_calibration_done(self, ok: bool, msg: str, samples: list):
        try:
            if ok and samples:
                prof = self._printer_profile()
                recorded = 0
                for item in samples:
                    try:
                        if prof.add_speed_sample(int(item[0]), float(item[1])):
                            recorded += 1
                    except (TypeError, ValueError, IndexError):
                        continue
                if recorded == 0:
                    # 别谎报成功：这台机器只回报"开始打印"，测出来的秒数小于物理下限，
                    # 一条也进不了档案（否则「已写进档案」是假话，用户以为标定过了）。
                    self._log(f"⚠ 测速数值被判为不可信（{msg}）—— 打印机的出纸回报早于实机"
                              f"出纸，未写入档案，仍用默认/既有模型")
                    _GUI.QMessageBox.warning(
                        self, "测速结果不可信",
                        f"{msg}\n\n但这台打印机只回报「开始打印」就返回（主机型打印机"
                        f"不回报「纸打完」），量出来的秒数低于物理下限，一条都没写进档案。\n\n"
                        f"第 1 趟预估继续用默认/既有模型（翻纸按钮按它等到点才放行），没有副作用。")
                    return
                self._config.update_profile(self._config.printer_name,
                                            speed_samples=prof.speed_samples)
                self._save_config()
                a, b = prof.speed_fit()
                self._log(f"🕐 测速完成：启动 ≈{a:.0f}s + 每张 ≈{b:.1f}s（{prof.speed_summary()}）")
                _GUI.QMessageBox.information(
                    self, "测速完成",
                    f"{msg}\n\n得到：启动 ≈{a:.0f} 秒 + 每张 ≈{b:.1f} 秒\n"
                    f"已写进「{self._config.printer_name}」的档案，翻纸窗按它预估第 1 趟耗时。")
            else:
                self._log(f"⚠ 测速失败：{msg}")
                _GUI.QMessageBox.warning(self, "测速失败", msg or "未取得有效数据，请重试。")
        finally:
            self._speed_cal_worker = None

    def _on_duplex_finished(self, text: str):
        dlg = getattr(self, "_duplex_dialog", None)
        if dlg is not None:
            dlg.finish(text)

    def _on_duplex_gate_passed(self):
        """上一批第 2 趟的闸门放行、本批又不会走手动双面批次（单面直打 / 攒批）。

        2026-11-22 现场：闸门现在在**所有**路径之前（见 `PrintWorker.run`），但只有手动
        双面/攒批批次会发 `duplex_announce` 接管常驻窗。单面单确认完之后没人接手，窗口就
        一直停在「✔ 已确认，正在开始…」盖在屏幕上 —— 操作员以为程序卡住了。这里把它收掉。
        """
        dlg = getattr(self, "_duplex_dialog", None)
        if dlg is not None:
            dlg.finish_prev2()

    def _on_flip_required(self, text: str, timeout_sec: int):
        """Worker 打完第 1 趟 → 常驻窗切到"可翻纸"（启用按钮 + 倒计时）。"""
        dlg = self._ensure_duplex_dialog()
        dlg.set_flippable(text, timeout_sec)
        self._show_duplex_dialog(dlg)

    def _on_duplex_continue(self):
        """单任务翻纸窗的「▶」：把"已翻纸"回执给 worker。

        ⚠ 这个窗**只管单任务**。攒批不走它：第 2 趟由「攒批列表」的
        「▶ 开始打印第 2 趟」→ `_on_stack_flush`（数纸对话框）发起。
        补救补打（DuplexRemedyWorker）复用同一个窗与同一个按钮 ⇒ 优先回执给它。
        """
        if self._remedy_worker is not None and self._remedy_worker.isRunning():
            self._remedy_worker.confirm_flip(True)
            self._log("▶ 已确认纸叠就位，继续补打第 2 趟")
            return
        if self._worker is not None:
            self._worker.confirm_flip(True)
        self._log("▶ 已确认翻纸，继续打第 2 趟")

    def _on_duplex_skip(self):
        """单任务：跳过本任务（攒批的「放弃整叠」在攒批列表上，不走这里）。"""
        if self._remedy_worker is not None and self._remedy_worker.isRunning():
            self._remedy_worker.confirm_flip(False)
            self._log("⏭ 已取消本次补打：半成品记录还在，随时可以再试")
            return
        if self._worker is not None:
            self._worker.confirm_flip(False)
        self._log("⏭ 已选择跳过：第 1 趟的纸是半成品，请人工处理（会自动记入「半成品补救」）")


    # ──────── 空白页率拆单（2026-11-23 用户需求；2026-12-31 统一常驻窗）────────
    # 口径与阈值只有一份：blank_split.py。所有拆单触发的弹窗（询问 / 单面组取纸确认）
    # 与单面组打印期间的进度指示，共用同一个常驻窗 SplitPrintDialog；大作业分块也走
    # 这个窗（见模块 docstring）。这里只做「把 worker 信号转成窗口状态」与「把窗口
    # 按钮回执转回 worker.confirm_*」。旧 QMessageBox 弹窗已全部删除（2026-12-31）。
    def _on_blank_split_ask(self, payload=None):
        """Worker 问：这一单空白页率偏高，要不要拆成两次打？（同一个拆单常驻窗）"""
        dlg = self._ensure_split_dialog()
        try:
            dlg.show_blank_ask(payload if isinstance(payload, dict) else {})
            self._show_split_dialog(dlg)
        except Exception:
            _GUI.logger.exception("显示空白页拆单窗口失败")
            # 窗口画不出来也绝不能让 worker 永远等：按「仍一次打完」回执
            if self._worker is not None:
                try:
                    self._worker.confirm_blank_split("whole", remember=False)
                except Exception:
                    pass

    def _on_split_pickup(self, payload=None):
        """单面组打完：在同一个拆单常驻窗里请操作员确认取走、开始打印双面文件。"""
        dlg = self._ensure_split_dialog()
        try:
            dlg.show_blank_pickup(payload if isinstance(payload, dict) else {})
            self._show_split_dialog(dlg)
        except Exception:
            _GUI.logger.exception("显示单面组取纸确认失败")
            if self._worker is not None:
                try:
                    self._worker.confirm_split_pickup(True)
                except Exception:
                    pass
