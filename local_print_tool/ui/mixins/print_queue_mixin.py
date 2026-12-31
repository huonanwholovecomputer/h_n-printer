# -*- coding: utf-8 -*-
"""MainWindow · 打印队列 Mixin（G11d）：忙闲判定 / 打印队列落盘·恢复·排空 / _start_print_worker 调度 / 订单号收尾 / 全部完成回调 / 关于·自检·日志。

2026-12-22 单文件巨石拆分：自 gui.py MainWindow 纯搬运（方法体零改动）。
依赖契约：只依赖 self（MainWindow 实例状态）与 gui.py 模块级名字（经 _GUI.<name> 动态读取）。
"""
from __future__ import annotations

import os
import threading
import time
from datetime import datetime
from PySide6.QtCore import QEventLoop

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

class PrintQueueMixin:
    """忙闲判定 / 打印队列落盘·恢复·排空 / _start_print_worker 调度 / 订单号收尾 / 全部完成 / 关于·自检·日志。"""

    # ──────── 打印队列：「打印机忙」不再丢活（2026-11-23 用户需求）────────

    def _print_busy_state(self) -> str:
        """打印机此刻被谁占着（"" = 空闲）。只用于日志/队列文案，不做闸门判定。

        三个占用者缺一不可（旧实现在 `_start_print_worker` 里各写一段，判定口径是同一个）：
          · `_worker`：在飞的批次（含手动双面两趟）；
          · `_stack_flush_worker`：攒批第 2 趟打的是**整叠第 1 趟的输出**，与新单共用同一台
            打印机 —— 只看 `_worker` 会让新单与整叠第 2 趟并发塞进驱动，页序全乱（🔴-3）；
          · `_remedy_worker`：补救打的是纸盘里那叠半成品，中间插单必然串页。
        队列项只会在三者都空闲时才被放行（`_drain_print_queue` 同一判据）。
        """
        for attr, label in (("_worker", "打印批次"),
                            ("_stack_flush_worker", "整叠第 2 趟"),
                            ("_remedy_worker", "半成品补打")):
            w = getattr(self, attr, None)
            try:
                if w is not None and w.isRunning():
                    return label
            except (AttributeError, RuntimeError):
                continue
        return ""

    def _queue_index_of_tab(self, tab_key: str) -> int:
        """该标签页在打印队列里的位置（1-based，0 = 不在队列里）。"""
        key = tab_key or ""
        if not key:
            return 0
        for i, it in enumerate(getattr(self, "_print_queue", None) or []):
            if (it.get("tab") or "") == key:
                return i + 1
        return 0

    def _enqueue_print_batch(self, jobs: list, tab_key: str, busy: str = "") -> bool:
        """打印机被占着时：把这一批排进打印队列（返回 True = 已受理）。

        为什么不再直接拒绝：现场一次只打一单，操作员盯着这一单等它打完，中间那段时间
        程序只会回一句「已有打印任务正在进行」，活只能等打完再点一次（2026-11-23
        用户原话：「队列总是会因为打印正在进行就无法加入队列」）。
        同一标签页重复点 = 按当前文件清单更新排队内容（文件可能刚改过）。
        """
        jobs = [j for j in (jobs or []) if j is not None]
        if not jobs:
            self._log("打印列表：这一批没有可打印的文件")
            return False
        key = tab_key or ""
        pos = self._queue_index_of_tab(key)
        if pos:
            item = self._print_queue[pos - 1]
            item["jobs"] = jobs
            item["created"] = time.time()
            item["resume"] = False
            self._log(f"⏳ 已按当前文件清单更新排队内容（打印列表第 {pos} 位，"
                      f"{len(jobs)} 个文件）")
        else:
            self._print_queue_seq += 1
            self._print_queue.append({
                "id": self._print_queue_seq, "tab": key, "created": time.time(),
                "resume": False, "jobs": jobs,
            })
            self._log(f"⏳ 打印机正忙（{busy or '有任务在打'}）—— 这一批 {len(jobs)} 个文件"
                      f"已加入打印列表（第 {len(self._print_queue)} 位，前面打完自动接上）")
        self._save_print_queue()
        try:
            self._refresh_tab_display()     # 标签页徽标切到 ⏳「已排队」
        except (AttributeError, RuntimeError):
            pass
        self._sync_local_queue()
        return True

    def _save_print_queue(self) -> None:
        """把打印队列落到配置（关窗/重启后还在）。jobs 走 PrintJob.to_dict。"""
        try:
            self._config.print_queue = [
                {"id": int(it.get("id") or 0),
                 "tab": str(it.get("tab") or ""),
                 "created": float(it.get("created") or 0.0),
                 "resume": bool(it.get("resume")),
                 "jobs": [j.to_dict() for j in (it.get("jobs") or []) if j is not None]}
                for it in (getattr(self, "_print_queue", None) or [])
            ]
        except Exception as e:
            _GUI.logger.warning(f"整理打印队列失败: {type(e).__name__}: {e}")
            return
        try:
            self._save_config(sync_ui=False)
        except Exception as e:
            _GUI.logger.warning(f"保存打印队列失败: {type(e).__name__}: {e}")

    def _restore_print_queue(self) -> int:
        """启动时恢复上次没开打的队列，**一律标 resume**：要操作员点「▶ 继续队列」才开打。

        开机就自己出纸是不行的：打印机可能没开、出纸槽里可能还压着上一批的纸。
        """
        items = list(getattr(self._config, "print_queue", None) or [])
        restored = 0
        for it in items:
            if not isinstance(it, dict):
                continue
            try:
                jobs = [_GUI.PrintJob.from_dict(d) for d in (it.get("jobs") or [])
                        if isinstance(d, dict)]
            except Exception as e:
                _GUI.logger.warning(f"恢复打印队列项失败: {type(e).__name__}: {e}")
                continue
            jobs = [j for j in jobs if j is not None]
            if not jobs:
                continue
            try:
                qid = int(it.get("id") or 0)
            except (TypeError, ValueError):
                qid = 0
            if qid <= 0 or any(q.get("id") == qid for q in self._print_queue):
                self._print_queue_seq += 1
                qid = self._print_queue_seq
            self._print_queue_seq = max(self._print_queue_seq, qid)
            self._print_queue.append({
                "id": qid, "tab": str(it.get("tab") or ""),
                "created": float(it.get("created") or 0.0),
                "resume": True, "jobs": jobs,
            })
            restored += 1
        if restored:
            self._log(f"🕘 打印列表：已恢复上次退出时还没开打的 {restored} 个批次"
                      f"（在「🖨 打印列表」里点「▶ 继续队列」才开始打）")
            self._sync_local_queue()
        return restored

    def _drain_print_queue(self, reason: str = "", force: bool = False) -> bool:
        """打印机空下来时把队首那一批接上（「前面打完自动接上」的唯一入口）。

        force=False 时跳过 resume 项（上次退出遗留、还没得到操作员许可的批次）。
        """
        q = getattr(self, "_print_queue", None) or []
        if not q:
            return False
        if self._print_queue_draining or self._print_starting or getattr(self, "_closing", False):
            return False
        if self._print_busy_state():
            return False
        # 所属标签页已被删除 ⇒ 这一批无处可打（文件行随标签页一起没了），别卡在队首
        _dropped = False
        while q and (q[0].get("tab") or "") and (q[0].get("tab") not in self._config.tabs):
            gone = q.pop(0)
            _dropped = True
            self._log(f"🗑 打印列表：丢弃 1 个所属标签页已删除的批次"
                      f"（{len(gone.get('jobs') or [])} 个文件）")
        if _dropped:
            self._save_print_queue()
            self._sync_local_queue()
        if not q:
            return False
        item = q[0]
        if item.get("resume") and not force:
            return False
        self._print_queue_draining = True
        try:
            q.pop(0)
            self._save_print_queue()
            self._sync_local_queue()
            _jobs = list(item.get("jobs") or [])
            self._log(f"▶ 打印列表继续（{reason or '打印机空闲'}）：开始打队列里的这一批"
                      f"（{len(_jobs)} 个文件，后面还剩 {len(q)} 个）")
            ok = self._start_print_worker(_jobs, tab_key=item.get("tab") or None,
                                          interactive=True, continuation=True)
        finally:
            self._print_queue_draining = False
        if not ok:
            # 没开起来（字体闸门取消/无成员/页数还没统计完…）⇒ 原样放回队首，别把活弄丢
            q.insert(0, item)
            self._save_print_queue()
            self._sync_local_queue()
            self._log("⚠ 打印列表里的这一批没能开始（已放回第 1 位，改好后再点「▶ 继续队列」）")
        return ok

    def _on_queue_action(self, action: str, qid: int = 0):
        """打印列表的行级操作：上移 / 置顶 / 移出队列 / 继续队列（主线程槽）。"""
        try:
            action = str(action or "")
            q = getattr(self, "_print_queue", None) or []
            if action in ("start", "resume_all"):
                if not q:
                    return
                for it in q:
                    it["resume"] = False
                self._save_print_queue()
                self._sync_local_queue()
                self._log(f"▶ 打印列表：按操作员要求开始打（{len(q)} 个批次在队列里）")
                self._drain_print_queue("操作员点了「继续队列」", force=True)
                return
            idx = -1
            for i, it in enumerate(q):
                if int(it.get("id") or 0) == int(qid or 0):
                    idx = i
                    break
            if idx < 0:
                self._log("⚠ 打印列表：这一项已经不在列表里了（可能是刚开打，已自动刷新）")
                self._sync_local_queue()
                return
            item = q[idx]
            n_jobs = len(item.get("jobs") or [])
            if action == "up":
                if idx == 0:
                    self._log("打印列表：这一项已经在最前面了")
                    return
                q[idx - 1], q[idx] = q[idx], q[idx - 1]
                self._log(f"⬆ 打印列表：已前移一位（现在第 {idx} 位，{n_jobs} 个文件）")
            elif action == "top":
                if idx == 0:
                    self._log("打印列表：这一项已经在最前面了")
                    return
                q.insert(0, q.pop(idx))
                self._log(f"⇧ 打印列表：已置顶（第 1 位，{n_jobs} 个文件）")
            elif action == "del":
                q.pop(idx)
                self._log(f"🗑 打印列表：已移出 1 个排队批次（原第 {idx + 1} 位，"
                          f"{n_jobs} 个文件）—— 文件仍在原标签页里，没有删")
                # 副本若已无任何引用，顺手回收（仍被标签页/批次引用的会被保留）
                self._sweep_staged_files("队列项移出")
            else:
                return
            self._save_print_queue()
            self._sync_local_queue()
        except Exception as e:
            _GUI.logger.warning(f"打印列表操作失败: {type(e).__name__}: {e}")

    def _wait_prev_output_gate(self, interactive: bool = True) -> bool:
        """开始打印前的「上一单出纸闸门」：上一单可能还在出纸 ⇒ 先问一句（2026-12-01）。

        Returns: True = 可以开始；False = 操作员点了「跳过本批」（本单不打）。
        """
        try:
            prof = self._printer_profile()
        except Exception:
            _GUI.logger.debug("读取打印机档案失败（闸门按关闭处理）", exc_info=True)
            return True
        try:
            if not prof.gate_effective():
                return True
        except Exception:
            return True
        w = getattr(self, "_pass2_watch", None)
        if w is None:
            return True
        try:
            snap = w.snapshot()
        except Exception:
            _GUI.logger.debug("上一单出纸窗口读取失败（放行）", exc_info=True)
            return True
        if not snap:
            return True
        sheets = int(snap.get("sheets", 0) or 0)
        remaining = float(snap.get("remaining", 0.0) or 0.0)
        if not interactive:
            # 无人值守（云端自动开始 / 预约 / 空闲补打）：等不起，也绝不能把队列堵死。
            self._log(f"⏳ 上一单（{sheets} 张）可能还在出纸（还剩约 {int(remaining)}s）"
                      f" —— 无人值守，直接开始下一单")
            return True

        self._log(f"⏳ 上一单（{sheets} 张）可能还在出纸（还剩约 {int(remaining)}s）"
                  f" → 先问操作员，本单暂不发送")
        dlg = _GUI.PrevOrderDialog(self, snap,
                              auto_duplex=bool(getattr(prof, "auto_duplex", False)))
        try:
            dlg.exec()
        except Exception:
            _GUI.logger.exception("上一单出纸闸门对话框异常（按放行处理）")
            return True
        outcome = getattr(dlg, "outcome", "")
        if outcome == "confirmed":
            sec = 0.0
            try:
                sec = float(w.confirm() or 0.0)
            except Exception:
                _GUI.logger.debug("确认上一单出纸失败", exc_info=True)
            try:
                w.release()
            except Exception:
                pass
            self._log(f"✔ 已确认上一单出完了（{sheets} 张 · 已用 {sec:.1f}s）"
                      f" → 记入速度样本，本单开打")
            try:
                self._record_speed_sample(sheets, sec, label="（下一单闸门）")
            except Exception:
                _GUI.logger.debug("写速度样本失败（忽略）", exc_info=True)
            return True
        if outcome == "auto":
            try:
                w.release()
            except Exception:
                pass
            self._log("⏳ 上一单出纸窗口到点，自动放行（这一趟不记速度样本：没人看见纸）")
            return True
        # skipped / 关窗：本单不打
        try:
            w.release()
        except Exception:
            pass
        self._log("⏭ 操作员跳过：本单不打印（还没有任何一页送进打印机）")
        return False

    def _start_print_worker(self, flat_jobs: list, tab_key: str | None = None,
                            stack_entry: tuple | None = None,
                            interactive: bool = True,
                            continuation: bool = False) -> bool:
        """用给定的任务列表启动打印 Worker。返回 True=已启动，False=忙/被取消。
        tab_key：打印批次所属标签页（2026-12 无障碍后台打印用，默认当前前台标签页）。
        stack_entry：(seq, 本单输出 PDF, rotate) —— 攒批模式的"第 1 趟单"，见 _start_stack_entry。
        interactive：能否弹确认框（字体缺失闸门用）。**自动打印线必须传 False** ——
                     云端自动开始 / 无障碍预约 / 空闲补打是无人值守的，弹窗会把队列堵死。
        continuation：这一批是**上一批的续篇**（拆单第二段 / 打印列表接续 / 攒批第 2 趟 /
                     11 张测速 / 半成品补救）。续篇不能过「上一单出纸闸门」—— 它本来就在等
                     前面那一批，再拦一次就永远不会开始（2026-12-01 Phase 4）。"""
        # 排队归属：调用方没指定就归前台标签页（与下面 target_key 同一口径）。`_stack_gate`
        # 的排队分支要用它记录归属 —— 旧写法把 None 原样传下去，`_stack_wait` 里全是
        # tab_key=""，界面就没法判断"这一页在排队"，排队期间按标签页过滤已删文件也失效。
        # getattr 兜底：单测会用只带几个属性的宿主对象直接调本方法。
        tab_key = tab_key or getattr(self, "_current_tab", "") or ""
        if not self._has_members():
            # 无成员禁止创建订单（订单必须归属某个成员）
            self._show_no_member_hint()
            return False

        # ── 半成品闸门（2026-11-10）──────────────────────────────────────────
        # 这批文件里有「只打了第 1 趟」的任务（翻纸被跳过/超时、第 2 趟失败）。
        # 直接重打会把第 1 趟**再出一遍**：纸叠里就多出一套只有单面的纸，
        # 之后补打第 2 趟必然串页，等于把一次半成品变成两次。唯一出路是补救窗。
        _stalled_jobs = [j for j in flat_jobs
                         if str(getattr(j, "remedy_pending", "") or "").strip()]
        if _stalled_jobs:
            _names = "、".join(
                (getattr(j, "display_name", "") or os.path.basename(getattr(j, "file_path", "") or ""))
                for j in _stalled_jobs[:3])
            _msg = (f"⚠ 有 {len(_stalled_jobs)} 个任务只打了第 1 趟（{_names}），不能直接重打"
                    f" —— 请用 选项 → ⚠ 半成品补救… 补打第 2 趟")
            self._log(_msg)
            try:
                self._status_bar.showMessage(_msg, 10000)
            except (AttributeError, RuntimeError):
                pass
            return False

        # ── 表格版式「待应用」闸门（2026-12-01 用户需求）──────────────────────
        # 版式改过、还没重导：先按新参数静默重导，导完自动续上这次打印。
        # 位置讲究：必须在攒批分流与"忙"判断**之前** —— 否则这一单会带着旧版式的
        # PDF 进队列/进攒批，等真打印时版式已经错了。返回 True = 已受理（不是失败）。
        if self._apply_render_dirty_gate(flat_jobs, tab_key, stack_entry, interactive):
            return True

        # ── 攒批模式下的入口分流（必须在"忙"判断之前：排队不算"启动失败"）──
        if stack_entry is None:
            gate = self._stack_gate(flat_jobs, tab_key)
            if gate == "parked":
                return True          # 已受理（排队），调用方不要再当"忙"去重试
            if gate == "entry":
                return self._start_stack_entry(flat_jobs, tab_key or self._current_tab)

        _busy = self._print_busy_state()
        if _busy:
            if stack_entry is None:
                # 忙 ≠ 丢活（2026-11-23 用户需求）：排进「🖨 打印列表」，前面打完自动接上。
                # 攒批第 1 趟（stack_entry 非空）不走这里 —— 它有自己的 _stack_entry_wait。
                return self._enqueue_print_batch(flat_jobs, tab_key, _busy)
            self._log(f"⚠️ 正在{_busy}，不能启动新的打印任务")
            return False
        if self._print_starting:
            self._log("⏳ 正在获取订单号/上报订单，请稍候…")
            return False

        # 打印前兜底：暂存副本若被外部清理（磁盘清理/杀软/手工删 %APPDATA%），
        # 从用户原件（source_path）重建副本；两者都没了才交给 Worker 报「文件不存在」
        for j in flat_jobs:
            _fp = getattr(j, 'file_path', '') or ''
            if not _fp or os.path.isfile(_fp):
                continue
            _src = getattr(j, 'source_path', '') or ''
            if _src and os.path.isfile(_src):
                _new = _GUI.staging.stage_file(_src)
                if _new and os.path.isfile(_new):
                    j.file_path = _new
                    self._log(f"♻ 暂存副本缺失，已从原文件重建: {os.path.basename(_src)}")
                    continue
            self._log(f"⚠ 文件不可用（原件与暂存副本均缺失）: "
                      f"{j.display_name or os.path.basename(_fp) or _fp}")

        # 打印前校验页码范围：页数已知且范围非法 → 弹一次确认框（确认后按全部页打印）
        invalid_warned = False
        for j in flat_jobs:
            if j.page_count > 0 and j.page_range and j.page_range.strip():
                from printer_config import _parse_range_parts
                if not _parse_range_parts(j.page_range, j.page_count):
                    if not invalid_warned:
                        invalid_warned = True
                        reply = _GUI.QMessageBox.question(
                            self, "页码范围无效",
                            f"文件「{j.display_name or os.path.basename(j.file_path)}」的页码范围无效。\n"
                            f"将按全部页打印，是否继续？",
                            _GUI.QMessageBox.Yes | _GUI.QMessageBox.No, _GUI.QMessageBox.No,
                        )
                        if reply != _GUI.QMessageBox.Yes:
                            self._log("🛑 用户取消打印：页码范围无效")
                            return False
                    self._log(f"⚠ 文件「{j.display_name or os.path.basename(j.file_path)}」页码范围无效，将打印全部页")

        # ── 字体缺失闸门（2026-10-31 用户需求）──────────────────────────────
        # 位置讲究：必须在"冻结标签页 / 取号 / 上报订单"**之前** —— 用户在这里点取消，
        # 这一单要原样退出；放后面会留下一张已冻结、已上报、实际没打的订单（现场最怕这个）。
        if not self._font_gate(flat_jobs, interactive=interactive):
            self._print_starting = False
            try:
                self._btn_start.setEnabled(True)
            except (AttributeError, RuntimeError):
                pass
            return False

        # ── 上一单出纸闸门（2026-12-01，Phase 4）──────────────────────────────
        # 位置讲究：字体闸门之后、冻结/取号/上报之前 —— 操作员在这里点了「⏭ 跳过本批」，
        # 这一单必须**原样退出**（没冻结、没取号、没上报，一个字节都没进打印机）。
        # continuation=True 的续篇直接放行（见形参说明）。
        if not continuation and not self._wait_prev_output_gate(interactive=interactive):
            self._print_starting = False
            try:
                self._btn_start.setEnabled(True)
            except (AttributeError, RuntimeError):
                pass
            return False

        self._flat_jobs = flat_jobs
        self._batch_stalled = False      # 新批次：上一次的"半成品"说法不能留到这次
        self._sync_ui_to_config()        # 打印批次所属标签页：默认前台；无障碍后台打印时显式指定（冻结/附加服务/回报据此定位）
        target_key = tab_key or self._current_tab
        self._printing_tab_key = target_key

        # ── 页数守卫：页数还没统计完就**不许开始打印**（2026-10-30 现场 bug）─────────
        # 现场 HN20261030-0021：Word/TXT 刚拖进列表（后台 ConvertWorker 还在转 PDF 数页数）
        # 就点了「开始打印」⇒ 下面几步照常把标签页冻结、按钮禁用，然后用 page_count=0
        # 算出 0 元价格、把一份**页数不全**的订单上报给云端 —— 价格卡住、云端订单也不完整。
        # 所以停在这里：不冻结、不取号、不上报、不打，等统计线程结束再让用户点一次。
        # 按钮此处本来就还没被禁用，显式 setEnabled(True) 只为兜住"上游分支提前禁用"的情形，
        # 绝不能让「开始打印」永久灰掉（这台机器常常无人值守）。
        _pending_stat = self._pending_page_count_stats(flat_jobs)
        if _pending_stat:
            _names = "、".join(_pending_stat[:3])
            _more = f" 等 {len(_pending_stat)} 个文件" if len(_pending_stat) > 3 else ""
            _msg = (f"⏳ 还有 {len(_pending_stat)} 个文件正在统计页数"
                    f"（{_names}{_more}），统计完再点开始打印")
            self._log(_msg)
            try:
                self._status_bar.showMessage(_msg, 8000)
            except (AttributeError, RuntimeError):
                pass
            self._print_starting = False   # 本单没开始，别把取号标记留成脏状态
            try:
                self._btn_start.setEnabled(True)
            except (AttributeError, RuntimeError):
                pass
            return False
        # 页数 0 但**没有**在跑的统计线程（文件损坏 / 转换彻底失败）：页数就是数不出来。
        # 仍然允许开打（否则这单永远打不出去），但明确告知会按 0 页计费上报 ——
        # 只用日志 + 状态栏，不弹模态框：这台机器要能无人值守，不能被一个对话框卡住整条流程。
        _unknown_pages = [j for j in flat_jobs
                          if int(getattr(j, "page_count", 0) or 0) <= 0]
        if _unknown_pages:
            _msg = (f"⚠ 有 {len(_unknown_pages)} 个文件页数未知，将按 0 页计费上报"
                    f"（文件可能损坏或转换失败；云端可人工订正）")
            self._log(_msg)
            try:
                self._status_bar.showMessage(_msg, 8000)
            except (AttributeError, RuntimeError):
                pass

        # 立即冻结标签页 — 一旦开始打印，订单即已固定，不允许任何编辑
        tab = self._config.tabs.get(target_key)
        if tab:
            tab.frozen = True
        # ── 订单创建 / 打印发起时间（2026-11 用户需求 #7）────────────────────
        # created_at 在这里**兜底**写入（正常情况下复制合计/取号那一刻就写过了），
        # 且 _mark_order_created 只在空值时写 —— 已存在的时间戳一律原样保留，
        # 否则"打完一单再来一次"会把同一张订单的创建时间不断往后推。
        created_at = self._mark_order_created(target_key)
        # 打印发起 = 第一次真正开打的时刻（重打/续打不刷新）
        self._mark_print_started(target_key)
        self._save_config()
        self._refresh_tab_display()
        self._log(f"🔒 标签页 {target_key} 已固定，打印完成后不可编辑")
        # 诊断日志：这一单**按什么顺序、哪些集合**打（纸序问题的第一现场；只落文件）
        self._order_dbg_print_plan(flat_jobs, target_key,
                                   note=("攒批" if stack_entry else ""))
        # 立即禁用「开始打印」按钮：取号/上报的等待窗口内用户也能看到打印已开始
        self._btn_start.setEnabled(False)

        # 构造文件数据（在线/离线共用）
        files_data = []
        total = 0.0
        _order_fields = self._order_file_order_fields(flat_jobs, target_key)
        for _pos, j in enumerate(flat_jobs):
            cost = self._calc_job_cost(j)[0]
            total += cost
            _phys_pages = self._job_physical_pages(j)
            files_data.append({
                "file_name": j.display_name or os.path.basename(j.file_path),
                "copies": j.copies,
                "page_count": j.page_count,
                "cost": round(cost, 2),
                # 单双面标记与实际一致：有效打印版数=1（整份 1 页 / 范围 1 页 / N-up 后 1 版）→ 单面
                "duplex": j.duplex if _phys_pages > 1 else "off",
                "page_range": j.page_range,
                "color_mode": _GUI.normalize_color_mode(getattr(j, "color_mode", "grayscale")),
                "collate": bool(getattr(j, "collate", True)),
                "pages_per_sheet": _GUI.normalize_pages_per_sheet(getattr(j, "pages_per_sheet", 1)),
                **_order_fields[_pos],
            })
        # 附加服务：与界面合计（_update_total_cost）口径一致，从标签页读设置（后台打印读目标标签页）
        tab = self._config.tabs.get(target_key)
        tab_extra = tab.calc_extra_total(total, self._config) if tab else 0.0
        total_price = round(total + tab_extra, 2)
        extra_fields = {
            "delivery_enabled": bool(tab.delivery_enabled) if tab else self._config.delivery_enabled,
            "delivery_location": (tab.delivery_location if tab else self._config.delivery_location),
            "urgency": (tab.urgency if tab else self._config.urgency),
            "cover_page": bool(tab.cover_page) if tab else self._config.cover_page,
            "cover_page_price": (tab.cover_page_price if tab else self._config.cover_page_price),
        }

        # 获取订单号并上传：在线直接上报后端，离线暂存本地数据库
        # 注意：如果标签页已有订单号（用户之前点击了"复制"），则复用该订单号，
        # 避免重复调用 /api/next_order_number 导致订单号浪费。
        # 网络操作放后台线程 + processEvents 保活事件循环，期间云端推送/下载完成信号不被冻结。
        online = self._cloud_client and self._cloud_client.is_connected()
        order_number, uploaded = self._acquire_order_number_and_upload(
            flat_jobs, files_data, total_price, extra_fields, tab, created_at, online,
        )
        if self._closing:
            # 取号/上报等待期间窗口被关闭（closeEvent 已清理）→ 中止本次打印启动
            self._log("⚠️ 窗口已关闭，已取消本次打印启动")
            return False

        # 将订单号写回 jobs（重要：确保封面页等后续流程能读到订单号）
        for j in flat_jobs:
            j.order_number = order_number

        try:
            self._save_config(sync_ui=False)
        except Exception as e:
            _GUI.logger.warning(f"保存配置失败: {e}")

        # 刷新左下角订单号显示（用户可能未点击"复制"直接点击"开始打印"）
        self._refresh_tab_display()

        self._btn_start.setEnabled(False)
        self._progress_bar.setValue(0)

        # 封面页配置：标签页有独立附加服务设置则读标签页，否则读全局（与计费/上传口径一致）
        cover_page_enabled = bool(tab.cover_page) if tab else self._config.cover_page
        cover_page_config = {
            "simplex_price": self._config.simplex_price,
            "duplex_price": self._config.duplex_price,
            "color_simplex_price": getattr(self._config, "color_simplex_price", 0.4),
            "color_duplex_price": getattr(self._config, "color_duplex_price", 0.6),
            "delivery_enabled": bool(tab.delivery_enabled) if tab else self._config.delivery_enabled,
            "delivery_location": (tab.delivery_location if tab else self._config.delivery_location),
            "delivery_percentages": self._config.delivery_percentages,
            "urgency": (tab.urgency if tab else self._config.urgency),
            "urgency_prices": self._config.urgency_prices,
            "cover_page_price": (tab.cover_page_price if tab else self._config.cover_page_price),
            "pickup_address": self._config.pickup_address,
            "order_number": order_number,
            "created_at": created_at,
        }

        _st_seq, _st_pdf, _st_rot = (stack_entry or (0, "", True))
        # 「上一批第 2 趟可能还在出纸」的计时器：主窗持有、跨 worker 存活（第 2 趟一提交
        # 就返回，worker 收工时纸还在出）。攒批单（stack_entry）只打第 1 趟，不碰它。
        if getattr(self, "_pass2_watch", None) is None:
            self._pass2_watch = _GUI.pass2_watch.Pass2Watch()
        worker = _GUI.PrintWorker(
            jobs=flat_jobs,
            printer_name=self._config.printer_name,
            duplex_mode=self._config.duplex_mode,
            keep_temp_pdf=self._config.keep_temp_pdf,
            render_dpi=self._config.render_dpi,
            cover_page=cover_page_enabled,
            cover_page_config=cover_page_config,
            manual_duplex_profile=self._printer_profile(),
            stack_mode=bool(stack_entry),
            stack_out_pdf=_st_pdf,
            stack_seq=int(_st_seq or 0),
            stack_rotate=bool(_st_rot),
            stack_more_pending=lambda: bool(getattr(self, "_stack_entry_wait", None)),
            # 纸张大小：跨文件类型的全局默认（配置里没有这个键的老配置 ⇒ A4）
            paper=self._config.paper_size,
            # 打印缩放：全局默认（选项 → 打印缩放…）；两趟/封面/整叠都从这一份传下去
            scale_mode=self._config.scale_mode,
            scale_percent=self._config.scale_percent,
            pass2_watch=getattr(self, "_pass2_watch", None),
            # 空白页率拆单（2026-11-23 用户需求）：阈值按机型取（自动双面 60% / 人工翻纸 40%）。
            # 2026-12-31：改成跟随 interactive —— 自动打印/预约/助手这类无人值守调用传的是
            # False，绝不能弹出要人点的拆单窗把队列卡死（文档口径本来就是无人值守只记日志）。
            blank_split_interactive=bool(interactive),
            # 2026-12-01 Phase 3：自动双面机型**不弹**拆单确认框 —— 它没有翻纸这回事，
            # "拆开"只买到「两叠分开」，收益由列表里的「单面文件优先打印」按钮更早拿到
            # （那个是操作员主动排好的，还能撤销）。人工翻纸机型维持"先问一句"。
            blank_split_ask=(bool(getattr(self._config, "blank_split_ask", True))
                             and not bool(getattr(self._printer_profile(), "auto_duplex", False))),
            blank_split_threshold=self._config.blank_split_threshold(
                bool(getattr(self._printer_profile(), "auto_duplex", False))),
            # 2026-12-31：比例不够但空白张数够多也拆（0 = 关掉按张数触发）
            blank_split_min_blanks=self._config.blank_split_min_blanks_value(),
            # 墨量覆盖率（老配置没有这个键 ⇒ 开）
            coverage_enabled=bool(getattr(self._config, "coverage_enabled", True)),
            # 大作业保护（2026-12-08）：超过阈值的大单分块提交 + 提交前查打印机状态
            big_job_guard=self._config.big_job_guard(),
            # 2026-12-31：大作业分块窗口（逐块确认）同样只给人工交互的打印；自动路径
            # 由 pdf_printer 的旧行为「块间自动继续」跑完。
            big_job_interactive=bool(interactive),
        )
        # 现场兜底转换（PrintWorker.run 未命中缓存时）也要按任务 md_engine 转换
        worker.set_md_engine_default(self._effective_md_engine())
        # 兜底转换时表格/演示文稿的版式解析（任务自己的 xlsx_options/ppt_options > 全局默认）
        worker.set_default_task_options(self._config.default_task_options or {})
        worker.progress.connect(self._on_progress)
        worker.log_message.connect(self._log)
        worker.job_finished.connect(self._on_job_finished)
        # 「半成品」：第 1 趟打出、第 2 趟没打（跳过/超时/失败）。**不是失败**，
        # 由补救窗接手续打 —— 见 DuplexRemedyDialog / duplex_remedy。
        worker.job_stalled.connect(self._on_job_stalled)
        # 首页（封面）没打出来：整批照打，但这一单缺第一页 —— 不能只留一行日志
        worker.cover_failed.connect(self._on_cover_failed)
        worker.all_finished.connect(self._on_all_finished)
        worker.pdf_cached.connect(self._on_pdf_cached)
        worker.flip_required.connect(self._on_flip_required)
        # 空白页率拆单：问一句要不要拆 / 单面那叠打完等操作员取走（2026-11-23 用户需求）
        worker.blank_split_ask.connect(self._on_blank_split_ask)
        worker.split_pickup.connect(self._on_split_pickup)
        # 2026-12-31：拆单常驻窗（打印单面组 / 取走确认 / 打印双面组 / 大作业分块）阶段更新
        worker.split_stage.connect(self._on_split_stage)
        worker.duplex_announce.connect(
            self._on_stack_announce if stack_entry else self._on_duplex_announce)
        worker.duplex_finished.connect(self._on_duplex_finished)
        worker.duplex_plan.connect(self._on_duplex_plan)
        # 本批订单号 → 翻纸窗顶部（2026-12-02 用户要求；攒批不走这个窗，收了也只存着）
        worker.duplex_order.connect(self._on_duplex_order)
        # v7.28：手动双面「走到哪一趟」→ 云端显示层（结算页状态标签用）
        worker.duplex_stage.connect(self._on_duplex_stage)
        # 「上一个任务还在出纸」→ 常驻窗的等待态（不计时）。攒批第 1 趟不发这个信号
        # （`_print_stack_pass1` 只发 duplex_announce，且那边的收件人是 _on_stack_announce）。
        worker.duplex_waiting.connect(self._on_duplex_waiting)
        worker.duplex_speed_sample.connect(self._on_duplex_speed_sample)
        # 上一批第 2 趟可能还在出纸（2026-11-12）：确认态 + 那笔实测（只有确认过才发）。
        worker.duplex_pass2_watch.connect(self._on_duplex_pass2_watch)
        worker.duplex_pass2_sample.connect(self._on_duplex_pass2_sample)
        # 闸门放行、但本批没有手动双面批次接手窗口（单面直打/攒批）→ 把确认态窗口收掉
        worker.duplex_gate_passed.connect(self._on_duplex_gate_passed)
        if stack_entry:
            worker.stack_entry_planned.connect(self._on_stack_entry_planned)
            worker.stack_entry_done.connect(self._on_stack_entry_done)
            worker.stack_entry_drained.connect(self._on_stack_entry_drained)
        self._worker = worker
        worker.start()

        # 攒批单已开打：出纸槽从此被这一叠独占（_stack_gate 据此把别的请求排队）
        if stack_entry:
            self._tick_keepalive(force=True)

        # 人工已开始打印 → 清掉"需人工翻纸"挂起标记（⏸ 标记由自动打印挂起时置位）
        if tab is not None and getattr(tab, "manual_duplex_pending", False):
            tab.manual_duplex_pending = False
            self._save_config()
            self._refresh_tab_display()

        # 上报"开始打印"信号：打印批次实际启动 → 后端用服务器时钟记录 print_started_at（幂等，仅首次）。
        # 覆盖手动 / 无障碍自动 / 预约三类云端订单（task_id≠0）。
        # 只发信号不带时间戳——本机时钟可能不准，跨设备相减会得出错误的等待时长；
        # 时间由后端统一写入，等待时长由后端 calc_wait_seconds() 下发 wait_seconds。
        cloud_tasks: dict[int, list[int]] = {}
        for j in flat_jobs:
            tid = getattr(j, 'task_id', 0)
            oid = getattr(j, 'order_id', 0)
            if tid and oid:
                cloud_tasks.setdefault(oid, []).append(tid)
        if cloud_tasks and self._cloud_client:
            for oid, tids in cloud_tasks.items():
                self._cloud_client.report_start_printing(oid, tids)
        return True

    def _order_file_order_fields(self, jobs, tab_key: str) -> list[dict]:
        """每个文件上报给云端的「顺序 + 集合」字段（Phase 5）。

        顺序 = 列表当前顺序的下标（`sort_index`），集合 = `job.bundle_id` + 显示名。
        集合是**独立文件** `tab_bundles.json` 里的权威数据（旧版客户端不会抹它），
        这里只读不写；读不到就返回空，云端按 `sort_index` 排序、不分组。
        为什么要上报：结算页订单明细、移动端订单详情都按云端的 `sort_index` 渲染，
        不上报就会被按插入 id 排 —— 现场"我明明调了顺序，账单里还是乱的"。
        """
        labels: dict = {}
        try:
            for _b in _GUI.tab_bundles.bundles_for(self._bundles, str(tab_key)):
                labels[str(_b.get("id", "") or "")] = str(_b.get("label", "") or "")
        except Exception:
            labels = {}
        out = []
        for _idx, _j in enumerate(jobs):
            _bid = str(getattr(_j, "bundle_id", "") or "")
            out.append({
                "sort_index": _idx,
                "bundle_id": _bid,
                "bundle_label": labels.get(_bid, "") if _bid else "",
            })
        return out

    def _cache_local_order_locally(self, order_number: str, files_data, total_price,
                                   created_at: str, tab, *, reason: str = "") -> bool:
        """把「还没换到云端号」的订单先落进本地离线库（防丢单）。

        2026-11-04 现场（L0006~L0009）：在线但**取号失败**时走 -L 临时号，旧代码不写离线库，
        只靠"标签页里那批 job"在重连后换号；用户把已完成的标签页删掉（很常见），
        换号的路就断了 —— 这四单至今没有云端记录，`offline_orders` 里也是空的（结算页缺单）。
        所以任何 -L 兜底都必须立刻落一份本地副本：换号失败还有补报这条路，删标签页也不丢。
        已经是云端号（不含 -L）时什么都不做（幂等，重复调用只存一次）。
        """
        num = str(order_number or "").strip()
        if not num or self._offline_sync is None:
            return False
        _up = num.upper()
        if "-L" not in _up and not _up.startswith("LOCAL-"):
            return False
        try:
            if self._offline_sync.find_pending_by_number(num):
                return False           # 同一个号已经存过
            self._offline_sync.save_order_offline(
                order_number=num,
                files_data=files_data,
                total_price=total_price,
                created_at=created_at,
                owner_name=(tab.owner_name if tab else ""),
                is_admin_print=bool(tab.is_admin_print) if tab else True,
                remark=(tab.remark if tab else ''),
                # 取号幂等键跟着这张单落库（2026-11-19 HN20261119-0040/0041）：离线行以前
                # 没有键，重启后换号只能空手去取号 ⇒ 后端必然发一个新号 ⇒ 同一批纸两条订单。
                request_id=(self._order_request_id(tab) if tab is not None else ""),
            )
            self._log(f"📴 本地单已缓存（{reason or '取号未成功'}）：{num} "
                      f"({len(files_data)} 个文件，换到云端号后自动补报)")
            try:
                self._refresh_offline_badge()
            except Exception:
                pass
            return True
        except Exception as e:
            self._log(f"⚠️ 本地单缓存失败({num}): {e}")
            return False

    def _acquire_order_number_and_upload(
        self, flat_jobs, files_data, total_price, extra_fields, tab, created_at, online,
    ) -> tuple[str, bool]:
        """获取订单号并上报云端（打印启动前）。

        网络请求（GET 取号 / POST 上报）放后台线程执行，主线程用
        QApplication.processEvents 保活事件循环（沿用 closeEvent 的等待模式），
        期间界面不冻结、云端推送/下载完成等信号正常处理。
        返回 (order_number, uploaded)。
        """
        existing_order = ""
        for j in flat_jobs:
            if j.order_number:
                existing_order = j.order_number
                break
        # 这一批是不是**云端订单**（带 task_id = 来自小程序/APP）：是的话它的来源/明细归云端
        # 订单自身维护，**不能**再走 /api/local_orders（那会把 source 改写成 'local'）。
        is_cloud_order = any(int(getattr(j, "task_id", 0) or 0) > 0 for j in flat_jobs)

        # 离线/未配置云端：无网络，本地临时号 + 本地库缓存（快速，主线程直接执行）
        if not online or not self._cloud_client or not (self._cloud_client.api_url and self._cloud_client.auth_token):
            order_number = existing_order or self._generate_local_order_number_l()
            if not existing_order:
                self._log(f"📋 离线模式：已生成本地订单号 {order_number}")
                if self._offline_sync:
                    try:
                        self._offline_sync.save_order_offline(
                            order_number=order_number,
                            files_data=files_data,
                            total_price=total_price,
                            created_at=created_at,
                            owner_name=(tab.owner_name if tab else ""),
                            is_admin_print=bool(tab.is_admin_print) if tab else True,
                            remark=(tab.remark if tab else ''),
                            request_id=(self._order_request_id(tab) if tab is not None else ""),
                        )
                        self._log(f"📴 离线未同步：任务只在本地（离线模式），联网后自动上传 "
                                  f"({len(files_data)} 个文件)")
                        # S1-09：这张单只在本地库里 —— 状态栏角标立刻显示「📴 离线未同步」，
                        # 不要再让它看起来像"已完成"（结算页上没有它）
                        self._refresh_offline_badge()
                    except Exception as e:
                        self._log(f"⚠️ 离线缓存失败: {e}")
            return order_number, False

        self._print_starting = True
        # 取号幂等键（在线取号前生成并落盘）：响应丢包 → 重连换号时拿回同一个号，
        # 不留下空的「已预留」占位单（2026-10-25 现场，见 _order_request_id）。
        req_id = self._order_request_id(tab)
        try:
            result: dict = {}

            def _net():
                try:
                    result.update(self._acquire_order_number_and_upload_net(
                        existing_order, files_data, total_price, extra_fields, tab,
                        created_at, is_cloud_order=is_cloud_order, request_id=req_id))
                except Exception as e:
                    result["order_number"] = ""
                    result["uploaded"] = False
                    self._cloudConnSyncLog.emit(f"⚠️ 订单号获取/上报异常: {e}")

            threading.Thread(target=_net, daemon=True).start()
            # S1-09：取号等待 30s → ORDER_NUMBER_WAIT_S（4s）。超时就用本地临时号开打，
            # 出纸不因为"云端取号慢"被拦住；连线后由换号流程把 -L 换成正式号并补报。
            deadline = time.time() + _GUI.ORDER_NUMBER_WAIT_S
            while "order_number" not in result and time.time() < deadline:
                _GUI.QApplication.processEvents(QEventLoop.ExcludeUserInputEvents)
                time.sleep(0.02)
            if self._closing:
                # 等待期间窗口被关闭（closeEvent 已清理标签页）→ 中止，不再启动打印
                return "", False
            if "order_number" not in result:
                # 超时兜底：本地临时号，连线后自动换正式号。
                # 措辞注意（2026-11-24 日志体检）：这里**真的只是等超了**，不代表云端拒绝；
                # 后台线程照常跑完，它的结果（HTTP 状态码 / token 无效）会单独留一行。
                # 旧文案只写「超时」，现场读日志的人会以为网络慢，看不出其实是 403。
                self._log(f"⚠️ 订单号获取超时（>{_GUI.ORDER_NUMBER_WAIT_S}s），"
                          f"先用本地临时号；后台取号结果稍后见本日志")
                result["order_number"] = self._generate_local_order_number_l()
                # 兜底单必须落本地库：否则用户删掉这个已完成的标签页，这单就再没有换号的路
                self._cache_local_order_locally(
                    result["order_number"], files_data, total_price, created_at, tab,
                    reason="取号超时")
                # 🔴 2026-11-19 现场（成员D那单 HN20261119-0040/0041）：主线程超时放弃之后，
                # 后台取号线程**照样会跑完**并拿着云端号上报 /api/local_orders —— 于是同一次
                # 物理打印有了两个身份：云端 0040（后台线程晚到的）+ 离线库 L0060（主线程兜底的），
                # 重启后换号流程把 L0060 换成 0041 又上报一次 ⇒ 结算页两张一模一样的订单。
                # 现在晚到的云端号要**接管**这个本地临时号（改名离线库 + jobs），换号流程因此
                # 不会再申请第二个号，补报也只落在同一个号上（后端幂等）。
                self._watch_late_order_number(result, result["order_number"], flat_jobs, tab)
            else:
                # 取号失败时 net 分支也会回 -L 临时号（见 _acquire_order_number_and_upload_net），
                # 这里统一补一次本地落库（已是云端号时该函数自己跳过）
                self._cache_local_order_locally(
                    result.get("order_number") or "", files_data, total_price,
                    created_at, tab, reason="取号失败")
            return result.get("order_number") or "", bool(result.get("uploaded", False))
        finally:
            self._print_starting = False

    def _watch_late_order_number(self, result: dict, fallback: str, jobs, tab):
        """盯着「取号超时之后才姗姗来迟的云端号」，来了就接管本地临时号。

        背景（2026-11-19 现场 HN20261119-0040/0041：成员D那单被记了两次）：
        主线程只等 4 秒就退回 -L 临时号开打并落离线库，可后台取号线程**不会被取消**，
        它稍后拿到云端号并照样 POST /api/local_orders —— 同一次物理打印因此有了两个身份。
        重启后换号流程把离线库里那条 -L 换成「另一个新号」再报一次 ⇒ 结算页出现两张
        完全相同的订单。所以这里把晚到的云端号当作**改名**信号，而不是第二张单。
        """
        watch = getattr(self, "_late_number_watch", None)
        timer = getattr(self, "_late_number_timer", None)
        if watch is None:
            watch = []
            self._late_number_watch = watch
        if timer is None:
            timer = _GUI.QTimer(self)
            timer.setInterval(1000)
            timer.timeout.connect(self._poll_late_order_numbers)
            self._late_number_timer = timer
        # 上一轮全部出队后定时器已停：这里必须重新 start，否则第二次「取号超时」再没人看着
        # （watch 列表在、timer 停着 = 永远等不到接管，重复单原地复发）。
        if not timer.isActive():
            timer.start()
        watch.append({
            "result": result,
            "fallback": str(fallback or ""),
            "jobs": list(jobs or []),
            "tab": tab,
            # 90 秒还没等到就不等了（网络恢复后换号流程会把离线行换成正式号，那条路仍然稳）
            "until": time.time() + 90.0,
        })

    def _poll_late_order_numbers(self):
        """主线程定时器：检查后台取号线程是否在超时之后拿到了云端号。"""
        watch = list(getattr(self, "_late_number_watch", []) or [])
        if not watch:
            timer = getattr(self, "_late_number_timer", None)
            if timer is not None:
                timer.stop()
            return
        now = time.time()
        keep = []
        for item in watch:
            fallback = item.get("fallback") or ""
            cloud = str((item.get("result") or {}).get("order_number") or "")
            upper = cloud.upper()
            late = bool(cloud) and cloud != fallback and "-L" not in upper \
                and not upper.startswith("LOCAL-")
            if late:
                self._adopt_late_order_number(fallback, cloud,
                                              item.get("jobs") or [], item.get("tab"))
                continue
            if now < float(item.get("until") or 0):
                keep.append(item)
        self._late_number_watch = keep
        if not keep:
            timer = getattr(self, "_late_number_timer", None)
            if timer is not None:
                timer.stop()

    def _adopt_late_order_number(self, fallback: str, cloud: str, jobs, tab):
        """把本地临时号换成晚到的云端号（离线库 + jobs + 标签页），不留第二个身份。"""
        fallback = str(fallback or "")
        cloud = str(cloud or "")
        if not fallback or not cloud or fallback == cloud:
            return
        touched = 0
        for j in list(jobs or []):
            cur = str(getattr(j, "order_number", "") or "")
            if cur in ("", fallback):
                j.order_number = cloud
                touched += 1
        if tab is not None:
            for j in list(getattr(tab, "jobs", []) or []):
                if str(getattr(j, "order_number", "") or "") in ("", fallback):
                    j.order_number = cloud
                    touched += 1
        try:
            if self._offline_sync:
                self._offline_sync.rename_order_number(fallback, cloud)
                if tab is not None:
                    self._offline_sync.set_request_id(cloud, self._order_request_id(tab))
        except Exception as e:
            _GUI.logger.warning(f"晚到云端号改名失败（{fallback} → {cloud}）: {e}")
        try:
            _GUI.order_thumbs.rename_order(fallback, cloud)   # 缩略图目录跟着换号（2026-11-21）
            # 换号完成后若已连云端，在单条后台线程里顺序读盘并补传本机已生成的缩略图：
            # 1) 不在 GUI 主线程做磁盘读取与 PIL 缩放；2) 避免大订单并发起数十条线程撞 nginx limit_conn。
            _client = getattr(self, "_cloud_client", None)
            if _client and getattr(_client, "_connected", False):
                _names = []
                _seen = set()
                for _j in list(jobs or []):
                    if getattr(_j, "file_id", None):
                        continue
                    _nm = str(getattr(_j, "display_name", "") or os.path.basename(getattr(_j, "file_path", "") or "")).strip()
                    if not _nm or _nm in _seen:
                        continue
                    _seen.add(_nm)
                    _names.append(_nm)
                if _names:
                    def _late_thumb_worker(_c=_client, _num=cloud, _todo=tuple(_names)):
                        for _fn in _todo:
                            try:
                                _pages = _GUI.order_thumbs.load_pages(_num, _fn)
                                if _pages:
                                    _c.upload_order_thumb_pages(_num, _fn, _pages, label=f"{_num}/{_fn}")
                            except Exception as _e:  # noqa: BLE001
                                _GUI.logger.debug("晚到云端号补传缩略图失败（可忽略）%s/%s: %s", _num, _fn, _e)
                    threading.Thread(target=_late_thumb_worker, name="hn-late-thumb-up", daemon=True).start()
        except Exception as e:  # noqa: BLE001
            _GUI.logger.warning(f"晚到云端号改名时缩略图目录没跟上（{fallback} → {cloud}）: {e}")
        try:
            self._save_config(sync_ui=False)
        except Exception as e:
            _GUI.logger.warning(f"晚到云端号保存配置失败: {e}")
        self._log(f"📋 晚到的云端号已接管本地临时号：{fallback} → {cloud}"
                  f"（{touched} 个任务；这一单不会再报第二次）")
        try:
            self._refresh_offline_badge()
        except Exception:
            pass
        try:
            self._tabDisplayRefresh.emit()
        except Exception:
            pass

    def _acquire_order_number_and_upload_net(
        self, existing_order, files_data, total_price, extra_fields, tab, created_at,
        is_cloud_order: bool = False, request_id: str = "",
    ) -> dict:
        """后台线程：云端取号 + 订单上报（网络部分）。

        不直接操作 GUI：日志经 _cloudConnSyncLog 信号回主线程。
        仅在线路径使用（离线路径由 _acquire_order_number_and_upload 主线程处理）。
        `is_cloud_order`：本批任务是云端订单（带 task_id）→ **不**再走 /api/local_orders，
        否则后端会把那行订单的 source 改写成 'local'（现场：小程序订单变「本地」）。
        `request_id`：取号幂等键（见 `_order_request_id`）——响应丢了也能拿回同一个号。
        """
        client = self._cloud_client
        api_url = client.api_url if client else ""
        # S1-01：一律用**本机设备 token**（`auth_token`＝device_token 优先、缺失才回退全局 token）。
        # 2026-11-04 服务端轮换了全局 TOKEN（旧值 403「token 无效」），这里若还读 `client.token`，
        # 每一单取号都会 403 → 退化成 -L 本地号，只能等下次启动换号才上云（现场 2026-11-04/05
        # 全天如此）。换号路径 gui.py:12973 早已用 auth_token，所以同一接口在那里能成功。
        token = client.auth_token if client else ""
        order_number = ""
        uploaded = False

        def _upload(num: str) -> bool:
            # 本地临时号不是云端号（云端没有这一行）：按它上报只会造出一条"号长得像本地号"
            # 的订单，重连换号时再建一条 ⇒ 重复/错账。调用方本该先取号（见下方 existing_order
            # 分支），这里是最后一道兜底。
            _up = str(num or "").upper()
            if not _up or "-L" in _up or _up.startswith("LOCAL-"):
                self._cloudConnSyncLog.emit(
                    f"ℹ 本地临时号 {num or '(空)'}：不上报 /api/local_orders（等换号后同步流程补报）")
                return False
            try:
                resp = _GUI.http_requests.post(
                    f"{api_url}/api/local_orders",
                    headers=_GUI.auth_headers(token, client.client_id),
                    json={
                        "order_number": num,
                        "status": "sent",
                        "total_price": total_price,
                        "files": files_data,
                        "created_at": created_at,
                        # 接收设备（多设备接单）：本机 client_id，后端据此记录订单「接单设备」
                        "client_id": client.client_id,
                        # 订单归属（v24）：谁处理了这笔订单 + 是否管理员自行打印
                        "owner_name": (tab.owner_name if tab else _GUI.DEFAULT_OWNER_NAME),
                        "is_admin_print": bool(tab.is_admin_print) if tab else True,
                        # 订单备注（标签页级，覆盖后端）
                        "remark": (tab.remark if tab else ''),
                        # 附加服务上报（与计费口径一致）
                        **extra_fields,
                    },
                    timeout=10,
                )
                if resp.ok and resp.json().get("success"):
                    self._cloudConnSyncLog.emit(f"📋 订单已上报云端: {num} ({len(files_data)} 个文件)")
                    return True
                # 2026-11-24 日志体检：这里原来只 emit 到同步面板，日志文件里查不到状态码，
                # 于是服务端那 48 次 POST /api/local_orders 403（token 无效）在本地完全无痕。
                # logger.warning 一行保底：状态码 + 正文摘要，便于和服务端 journald 对账。
                _GUI.logger.warning(
                    "订单上报云端失败: %s → HTTP %s %s",
                    num, getattr(resp, "status_code", "?"),
                    str(getattr(resp, "text", "") or "")[:200])
                self._cloudConnSyncLog.emit(f"⚠️ 订单上报云端失败: {resp.text[:200] if resp.text else '无响应'}")
            except Exception as e:
                _GUI.logger.warning("订单上报云端异常: %s → %s: %s", num, type(e).__name__, e)
                self._cloudConnSyncLog.emit(f"⚠️ 订单上报云端失败: {e}")
            return False

        if existing_order:
            # 复用已有的订单号（来自之前的"复制"操作），在线时直接上传。
            # 🔴 但**云端订单**绝不能再上报到 /api/local_orders：那会把后端那行小程序/APP
            #   订单的 source 改写成 'local'（2026-10-18 现场：小程序订单打印后在结算页
            #   显示「本地」）。云端单的完成/失败由 print_success / print_failed（按 task_id）
            #   回报，这里跳过即可。
            #   `existing_order` 由调用方按"第一个带 order_number 的 job"选出；本层拿不到
            #   jobs 列表，故由调用方把"是不是云端单"判好传进来（`is_cloud_order`）。
            if is_cloud_order:
                self._cloudConnSyncLog.emit(
                    f"ℹ 云端订单 {existing_order}：本机不再重复上报本地订单"
                    f"（来源由云端订单自身维护，避免被改写成「本地」）")
                return {"order_number": existing_order, "uploaded": False}
            # 本地临时号（-L / LOCAL-，上一轮取号失败/离线留下的）**不是云端号**：
            # 按它上报会在云端建出一条怪号订单，随后换号流程还会再建一条。
            # 所以当作"还没有订单号"重新取号 —— 带同一把取号键（request_id）时，
            # 服务端会把上次丢包时已建好的占位单号还回来，正好把那份空预留写满。
            _existing_upper = str(existing_order).upper()
            if "-L" in _existing_upper or _existing_upper.startswith("LOCAL-"):
                self._cloudConnSyncLog.emit(
                    f"ℹ 本地临时号 {existing_order} 尚未换成云端号：先取号再上报"
                    f"（不按本地号建单）")
                existing_order = ""
            else:
                self._cloudConnSyncLog.emit(f"📋 复用已有订单号: {existing_order}")
                return {"order_number": existing_order, "uploaded": _upload(existing_order)}

        # 在线：从后端获取全局唯一订单号（同时后端创建 reserved 占位记录）——
        # 预留即带当前标签页归属，避免上报失败时占位单无归属
        # request_id：取号幂等键。响应丢包时服务端其实已经建好占位单，凭这把钥匙重试能拿回
        # **同一个号**（否则每次重试都新建占位单 → 云端一堆空的「已预留」）。
        # token 走请求头（S0-06：query 里的 token 会进 nginx 访问日志）；params 只放业务字段。
        _params = self._current_owner_params()
        if request_id:
            _params["request_id"] = request_id
        try:
            resp = _GUI.http_requests.get(
                f"{api_url}/api/next_order_number",
                headers=_GUI.auth_headers(token, getattr(client, "client_id", "")),
                params=_params,
                timeout=5,
            )
            if resp.ok:
                data = resp.json()
                if data.get("success"):
                    order_number = data.get("order_number", "")
                else:
                    # 200 但业务失败（token 失效/设备未授权/后台限流…）以前完全静默，
                    # 现场只能从"怎么又变成 -L 了"反推。留一行原文便于事后定位。
                    _GUI.logger.warning(
                        f"取号被云端拒绝（HTTP {resp.status_code}）："
                        f"{str(data.get('message') or data)[:200]}")
                    self._cloudConnSyncLog.emit(
                        f"⚠ 云端拒绝发号：{str(data.get('message') or '未知原因')[:80]}")
            else:
                # 非 2xx：状态码 + 响应正文前 200 字（502/网关错误常带 HTML）
                _GUI.logger.warning(
                    f"取号失败：HTTP {resp.status_code} {str(getattr(resp, 'text', '') or '')[:200]}")
                # 401/403 = 凭据问题，不是网络问题：不给提示的话现场只会看到"每单都变 -L"，
                # 而 token 失效要靠人点「重新签发本机 token」才能恢复（2026-11-04 轮换现场）。
                _hint = ""
                if resp.status_code in (401, 403):
                    _hint = "，token 已失效：设置里点「🔑 重新签发本机 token」"
                self._cloudConnSyncLog.emit(
                    f"⚠ 云端发号失败：HTTP {resp.status_code}{_hint}（将用本地临时号先打）")
        except Exception as e:
            _GUI.logger.warning(f"获取云端订单号失败: {e}")
            self._cloudConnSyncLog.emit(f"⚠ 云端发号异常：{e}（将用本地临时号先打）")

        if not order_number:
            # 获取订单号失败，回退到本地临时号（-L，连线后自动换正式号）
            order_number = self._generate_local_order_number_l()
            # 这一单会先落本地离线库（见 _cache_local_order_locally）——不许静默丢
            _GUI.logger.info(f"取号失败，改用本地临时号 {order_number}（换到云端号后自动补报）")

        # 上传订单信息到后端（将 reserved 占位更新为 sent）
        return {"order_number": order_number, "uploaded": _upload(order_number)}

    def _on_all_finished(self, success_count: int, fail_count: int):
        """全部任务完成。标签页已固定，不允许再次打印或编辑。"""
        _finished_worker = self._worker
        self._worker = None
        # 2026-12-31：拆单/大作业分块常驻窗跟着整批收尾（放在任何 QMessageBox 之前，
        # 免得两个置顶窗叠在一起；宿主测试桩没有这个属性时 getattr 兜底为 None）。
        try:
            _sdlg = getattr(self, "_split_dialog", None)
            if _sdlg is not None:
                _sdlg.finish()
        except Exception:
            pass
        # 判据不能只看 `_stack_pending_ctx`：旧写法在"攒批单第 1 趟还在打时点了第二单"
        # 的情况下 ctx 会被覆盖/清空（那次启动被忙检查拒绝），于是本方法把第 1 趟的结束
        # 当成普通批次，报出「全部 0 个任务已完成打印并回报成功」。worker 自己知道它是不是
        # 攒批单（`_stack_mode`），作为兜底判据（2026-10-21）。
        _ctx = getattr(self, "_stack_pending_ctx", None) or {}
        _was_stack = (
            bool(_ctx)
            or bool(getattr(_finished_worker, "_stack_mode", False)))
        _unentered = getattr(self, "_stack_entry_unentered_fail", None)
        if _was_stack:
            _seq = int(_ctx.get("seq") or 0) if isinstance(_ctx, dict) else 0
            _entry = self._stack.find(_seq) if _seq else None
            # R4：攒批第 1 趟在入叠前失败（合并 PDF 失败 / 异常）⇒ 纸叠里没有这个 seq，
            # worker 已把本批任务按失败收尾并计入 fail_count（fail_count==0 时这里补发）。
            # 已入叠后的失败仍由 stack_entry_done 标记，fail_count 保持 0、entry 存在，
            # 不能误把它当普通失败批次（会把半成品任务重复判失败）。
            if _entry is None and (fail_count > 0 or _unentered):
                _msg = "攒批第 1 趟未入叠"
                if isinstance(_unentered, dict) and _unentered.get("message"):
                    _msg = str(_unentered.get("message"))
                self._stack_pending_ctx = {}
                self._stack_entry_unentered_fail = None
                if fail_count == 0:
                    for _i in range(len(getattr(self, "_flat_jobs", None) or [])):
                        self._on_job_finished(_i, False, _msg)
                        fail_count += 1
                _was_stack = False
            else:
                self._stack_entry_unentered_fail = None
        was_stack_entry = _was_stack
        self._all_printed = (fail_count == 0
                             and not getattr(self, "_batch_stalled", False))
        # 打印批次结束：清除后台打印上下文（下次打印回到前台标签页语义）
        self._printing_tab_key = ""

        if was_stack_entry:
            # ── 攒批单的第 1 趟结束（不是整批完成！）──
            # 本单的任务**不能**在这里收尾：纸只是打了一半，第 2 趟还没打。
            # 真正的收尾在 _finish_stack_entries（整叠第 2 趟打完/放弃时）。
            self._stack_pending_ctx = {}
            self._all_printed = False
            self._status_label.setText(
                f"🖐 攒批中：已堆 {self._stack.count} 单 / {self._stack.total_sheets} 张纸"
                f"（第 2 趟待确认）")
            if self._stack.entries:
                self._log(f"🖐 攒批第 1 趟结束：整叠 {self._stack.count} 单 / "
                          f"{self._stack.total_sheets}/{self._stack.capacity} 张纸")
                self._refresh_stack_dialog()
            self._sync_stack_button()
            self._tick_keepalive(force=True)
            # 打印机空闲了 → 若有被容量/方向挡住的请求排队，提示操作员先打第 2 趟
            if self._stack_wait:
                blocked = len(self._stack_wait)
                self._log(f"⏸ 还有 {blocked} 个打印请求在等这一叠打完第 2 趟"
                          f"（出纸槽 {self._stack.total_sheets}/{self._stack.capacity} 张）")
                if self._stack.total_sheets >= self._stack.capacity:
                    self._log("⚠ 出纸槽已达容量上限：请点「▶ 开始第 2 趟」腾空出纸槽")
            # 打印机刚从第 1 趟空出来 → 把排队等着"接着打第 1 趟"的新单顺次放行
            self._drain_stack_entry_queue()
            return

        total = success_count + fail_count
        status = "✅ 全部成功" if fail_count == 0 else f"⚠️ 成功 {success_count} / 失败 {fail_count}"
        # 🟡-E4：首页（封面）没打出来时，整批的「成功」是真的（文件都出来了），
        # 但这一单缺一页纸 —— 不能只在日志里留一句。这里把它带进收尾结论。
        _cover_notes = list(getattr(self, "_cover_failed_notes", []) or [])
        if _cover_notes:
            status += f"／⚠️ 首页未打出 {len(_cover_notes)} 次"
            self._log("⚠ 首页（封面）没打出来：" + "；".join(_cover_notes[-3:])
                      + " —— 其余文件已照常打印，请人工补打这一页")
            self._cover_failed_notes = []
        if getattr(self, "_batch_stalled", False):
            # 「跳过」不是失败：这批里有一单只出了第 1 趟的纸，既没打错也没打完。
            # 所以不能报「全部成功」（纸只有一半），也不能报「失败」（纸打了一半）。
            try:
                _pend = int(_GUI.duplex_remedy.pending_count())
            except Exception:
                _pend = 0
            status = f"⚠️ 有半成品待补救（待处理 {_pend} 批）"
            self._log("⚠ 本批有任务只打了第 1 趟 → 已记入「半成品补救」："
                      "选项 → ⚠ 半成品补救… 里补打第 2 趟 / 整单重打 / 作废")
        self._status_label.setText(f"🔒 已完成：{status}（共 {total} 个任务）")
        # 普通批次刚打完：纸已经进了出纸槽、但操作员未必马上拿走。记下时刻，攒批第 1 趟
        # 在 STACK_TRAY_SETTLE_SEC 内不往这一槽里堆新纸（2026-11-02 事故，见该常量注释）。
        # 攒批单的第 1 趟不走这里（上面已 return）—— 那些纸本来就是要留在槽里的。
        self._last_tray_risk_ts = time.time()

        if getattr(self, "_batch_stalled", False):
            # 半成品优先提示：纸还在出纸槽里，别把它当"打完了"收走或接着用这一槽。
            _GUI.QMessageBox.warning(
                self, "打印完成（有半成品）",
                f"全部 {total} 个任务处理完毕。\n成功: {success_count}\n失败: {fail_count}\n\n"
                f"⚠️ 其中有批次只打了第 1 趟（第 2 趟没打）：纸还在出纸槽里，"
                f"已记入「半成品补救」。\n请用 选项 → ⚠ 半成品补救… 补打第 2 趟"
                f"（或整单重打 / 作废）。\n\n"
                f"⚠️ 该标签页已锁定，不可编辑。如需重试失败文件，请新建标签页。\n详情请查看日志。"
            )
        elif fail_count > 0:
            _GUI.QMessageBox.warning(
                self, "打印完成（有错误）",
                f"全部 {total} 个任务处理完毕。\n成功: {success_count}\n失败: {fail_count}\n\n"
                f"⚠️ 该标签页已锁定，不可编辑。如需重试失败文件，请新建标签页。\n详情请查看日志。"
            )
        else:
            self._log(f"🔒 全部 {total} 个任务已完成打印并回报成功！标签页已锁定。")
            if _cover_notes:
                _GUI.QMessageBox.warning(
                    self, "打印完成（缺首页）",
                    f"全部 {total} 个任务处理完毕。\n\n"
                    f"⚠️ 其中 {len(_cover_notes)} 次「首页（封面）」没打出来，"
                    f"这些单的纸缺第一页：\n"
                    + "\n".join(f"· {_n}" for _n in _cover_notes[-5:])
                    + "\n\n其余文件已照常打印 —— 需要的话请人工补打首页。"
                )

        # 无障碍自动打印重试队列：打印机空闲后补打忙时丢弃的订单（只打未完成的，已打的不重打）
        # 2026-12：补打保持后台（不切换前台标签页），与无障碍订单「后台创建标签页」一致
        self._drain_auto_print_retry()

        # 打印机空闲了 → 先接着打排队等第 1 趟的攒批单（连续堆纸），
        # 再放行攒批期间被挡住的其它排队请求（纸叠已打完时才会真的开打）
        self._drain_stack_entry_queue()
        self._drain_stack_wait_queue()

        # 打印列表（2026-11-23 用户需求）：这一批打完了 ⇒ 队首那一批顺次开打。
        # 放进 singleShot：本方法还在收尾（信号、状态栏、按钮态刚改），直接递归启动会和
        # 外层状态打架；600 ms 也留给操作员"看见这一批打完了"的时间。
        if getattr(self, "_print_queue", None):
            _GUI.QTimer.singleShot(600, lambda: self._drain_print_queue("上一批打完"))


    def _on_about(self):
        """关于对话框。"""
        _GUI.QMessageBox.about(
            self, "关于 HN 本地打印工具",
            f"<h3>HN 本地打印工具 v{_GUI.APP_VERSION}</h3>"
            "<p>本地文件一键打印工具，支持多种文件格式。</p>"
            "<p>支持拖放添加、自动计费、浅色/深色主题切换。</p>"
            "<hr>"
            "<p><b>维护公告</b></p>"
            f"<p>{_GUI.PYTHON_EOL_NOTICE}</p>"
            "<hr>"
            "<p>核心流程：文件 → PDF → Windows 原生 GDI 打印</p>"
            "<p>外部工具（可选）：LibreOffice | wkhtmltopdf | SumatraPDF</p>"
            "<p>技术：PySide6 + PyMuPDF + PyPDF2 + python-docx</p>"
            "<hr>"
            "<p><b>⚠ 仅用于学习用途</b></p>"
            "<p>GitHub: <a href='https://github.com/huonanwholovecomputer/h_n-printer'>"
            "github.com/huonanwholovecomputer/h_n-printer</a></p>"
        )

    def _on_self_check(self):
        """自检：检查外部工具和 COM 引擎状态。"""
        from converter import _find_libreoffice, _find_wkhtmltopdf, get_available_engines
        from converter import _warm_word_running, _warm_wps_running
        from pdf_printer import _find_sumatra_pdf

        def _status_icon(ok: bool) -> str:
            return "✅" if ok else "❌"

        def _status_text(ok: bool, detail: str = "") -> str:
            icon = _status_icon(ok)
            if ok:
                return f"{icon} <span style='color:#4a9;font-weight:bold'>可用</span> {detail}"
            else:
                return f"{icon} <span style='color:#c55;font-weight:bold'>不可用</span> {detail}"

        rows = []

        # ── 外部工具 ──
        lo = _find_libreoffice()
        rows.append(("LibreOffice<br><small>(Office→PDF)</small>",
                     _status_text(lo is not None, f"<small>{lo or ''}</small>")))

        wk = _find_wkhtmltopdf()
        rows.append(("wkhtmltopdf<br><small>(Markdown→PDF；HTML 已不支持)</small>",
                     _status_text(wk is not None, f"<small>{wk or ''}</small>")))

        sumatra = _find_sumatra_pdf()
        rows.append(("SumatraPDF<br><small>(备用打印)</small>",
                     _status_text(sumatra is not None, f"<small>{sumatra or ''}</small>")))

        # ── COM 引擎 ──
        engines = get_available_engines()
        word_ok = engines.get("word", False)
        wps_ok = engines.get("wps", False)
        lo_ok = engines.get("libreoffice", False)

        ww = " (已预热)" if _warm_word_running else ""
        wps_w = " (已预热)" if _warm_wps_running else ""

        rows.append(("<hr><b>COM 引擎</b>", ""))
        rows.append(("Microsoft Word COM", _status_text(word_ok, ww)))
        rows.append(("WPS Office COM", _status_text(wps_ok, wps_w)))
        rows.append(("LibreOffice 无头模式", _status_text(lo_ok)))

        # ── 云端 Word 引擎（2026-10-26 晚：隐式规则，没有开关）──
        rows.append(("<hr><b>云端 Word 引擎</b>", ""))
        rows.append(("放行规则",
                     "<span style='color:#4a9;font-weight:bold'>顾客内容强制 LibreOffice</span>"
                     "<br><small>云端 .doc/.docx 一律用 LibreOffice（不执行宏）⇒ 打顾客 Word/Excel 需装 "
                     "LibreOffice</small>"))
        rows.append(("管理员自打",
                     "<span style='color:#e67e22;font-weight:bold'>允许 Word/WPS COM</span>"
                     "<br><small>仅「订单类型=自打 <b>且</b> 文件由管理员上传」；COM 已禁用宏/弹窗/外链更新，"
                     "Word/WPS 都不可用时自动降级 LibreOffice</small>"))

        # ── 系统打印机 ──
        printers = _GUI.list_system_printers()
        printer_count = len(printers)
        printer_ok = printer_count > 0
        printer_detail = f"共 {printer_count} 台"
        rows.append(("<hr><b>系统打印机</b>", ""))
        rows.append(("打印机", _status_text(printer_ok, printer_detail)))

        # 构建 HTML 表格
        html = "<style>td{padding:3px 8px;}</style>"
        html += "<table>"
        for label, status in rows:
            html += f"<tr><td>{label}</td><td>{status}</td></tr>"
        html += "</table>"

        _GUI.QMessageBox.information(self, "自检", html)

    def _on_show_log_manager(self):
        """日志管理窗口：设备日志按「文件列表 → 选中 → 分片拉取」，实现见 log_manager_dialog。

        2026-12-03 现场：旧的「收集所有在线设备日志」让设备把日志尾部整包塞进一个
        Socket.IO 帧，超过服务端 256KB 上限就被 engineio 拆连接（用户看到的是"一拉日志
        就掉线"）。新窗口先列文件再按 48KB 分片拉，且网络/磁盘 IO 全在后台线程 +
        QTimer 消费，不再用 processEvents 忙等（那个会把界面卡死 30 秒）。
        """
        try:
            from log_manager_dialog import LogManagerDialog
        except Exception as e:                      # noqa: BLE001 - 缺文件不该崩主界面
            _GUI.QMessageBox.warning(self, "日志管理", f"日志管理窗口加载失败：{e}")
            return
        dlg = LogManagerDialog(self, lambda: self._cloud_client, self._log_dir,
                               log_cb=self._log)
        dlg.exec()

    def _on_shortcuts(self):
        """快捷键说明对话框。"""
        _GUI.QMessageBox.information(
            self, "快捷键",
            "<table cellspacing='8'>"
            "<tr><td><b>Ctrl+C</b></td><td>复制合计金额</td></tr>"
            "<tr><td><b>Ctrl+Shift+C</b></td><td>复制计费明细</td></tr>"
            "<tr><td><b>Delete</b> / <b>Ctrl+D</b></td><td>删除选中文件</td></tr>"
            "<tr><td><b>Ctrl+Z</b></td>"
            "<td>撤销添加/删除文件（只认 5 分钟内的操作；输入框里是文本撤销）</td></tr>"
            "<tr><td><b>Ctrl+Y</b></td>"
            "<td>反撤销（恢复刚才被撤销的添加/删除）</td></tr>"
            "<tr><td><b>Ctrl+V</b></td><td>粘贴文件</td></tr>"
            "<tr><td><b>Ctrl+T</b> / <b>Ctrl+N</b></td><td>新建标签页</td></tr>"
            "<tr><td><b>Ctrl+W</b></td><td>关闭当前标签页（未打印的先确认）</td></tr>"
            "<tr><td><b>Ctrl+Enter</b></td>"
            "<td>开始打印（等同右下角「▶ 开始打印」）</td></tr>"
            "<tr><td><b>Ctrl+Shift+T</b></td><td>标签页管理窗口（等同点标签页那个数字）</td></tr>"
            "<tr><td><b>←</b> / <b>→</b></td>"
            "<td>切换标签页（到两端即停，最右侧不新建；输入框里有焦点时是编辑光标）</td></tr>"
            "<tr><td><b>回车</b></td>"
            "<td>用默认程序打开选中的文件（等同双击那一行；多选时逐个打开）</td></tr>"
            "<tr><td><b>Ctrl+=</b> / <b>Ctrl++</b></td>"
            "<td>选中文件的份数各 +1（连按可连加；到 99 份停住）</td></tr>"
            "<tr><td><b>Ctrl+-</b></td>"
            "<td>选中文件的份数各 −1（到 1 份停住）</td></tr>"
            "</table>"
        )

    def _on_theme_changed(self):
        """主题菜单项点击回调。"""
        action = self.sender()
        if action and self._theme_manager:
            mode = action.data()
            self._theme_manager.set_mode(mode)

    def _log(self, msg: str):
        """追加日志到界面文本框（自动滚动到底部）并写入文件。"""
        ts = datetime.now().strftime("%H:%M:%S")
        plain = f"[{ts}] {msg}"
        # 写入界面（QSS 支持 HTML 彩色渲染，含/不含 <span> 都只追加一次）
        self._log_text.append(plain)
        self._log_text.verticalScrollBar().setValue(
            self._log_text.verticalScrollBar().maximum()
        )
        # 写入文件（纯文本，去掉 HTML 标签）
        import re
        plain_msg = re.sub(r'<[^>]+>', '', msg)
        self._file_logger.info(plain_msg)

    def _log_info(self, tag: str, msg: str):
        """信息日志：[标签] ℹ 消息"""
        self._log(f'<span style="color:#888">[{tag}]</span> <span style="color:#ccc">ℹ {msg}</span>')
        self._file_logger.info(f"[{tag}] {msg}")

    def _log_ok(self, tag: str, msg: str):
        """成功日志：[标签] ✓ 消息"""
        self._log(f'<span style="color:#888">[{tag}]</span> <span style="color:#4caf50">✓ {msg}</span>')
        self._file_logger.info(f"[{tag}] ✓ {msg}")

    def _log_warn(self, tag: str, msg: str):
        """警告日志：[标签] ⚠ 消息"""
        self._log(f'<span style="color:#888">[{tag}]</span> <span style="color:#ff9800">⚠ {msg}</span>')
        self._file_logger.warning(f"[{tag}] {msg}")

    def _log_error(self, tag: str, msg: str):
        """错误日志：[标签] ✗ 消息"""
        self._log(f'<span style="color:#888">[{tag}]</span> <span style="color:#f44336">✗ {msg}</span>')
        self._file_logger.error(f"[{tag}] {msg}")
