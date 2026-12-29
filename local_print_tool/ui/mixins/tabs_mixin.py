# -*- coding: utf-8 -*-
"""标签页 Mixin（G8a）：标签页切换 / 关闭当前标签页 / 标签页管理窗口。

2026-12-22 单文件巨石拆分：自 gui.py MainWindow 纯搬运（方法体零改动）。
依赖契约：只依赖 self（MainWindow 实例状态）与 gui.py 模块级名字（经 _GUI.<name> 动态读取）。
"""
from __future__ import annotations

import os
import queue
from PySide6.QtCore import QThread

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

class TabsMixin:
    """标签页切换 / 关闭当前标签页 / 标签页管理窗口。"""

    # ──────── 标签页切换 ────────

    def _new_tab(self) -> str:
        """新建一个空标签页并切换过去（「＋」按钮、标签页管理窗、Ctrl+T/Ctrl+N 共用）。

        取号走 `_next_tab_key()`（唯一取号入口），避免与已有标签页撞号。
        副作用与「在最后一页点 ＋」完全一致：取消撤回状态、落盘、重建表格、刷新页签。"""
        self._cancel_undo_if_active()
        new_key = self._next_tab_key()
        self._config.tabs[new_key] = self._make_new_tab()
        self._current_tab = new_key
        self._config.active_tab = new_key
        self._save_config()
        self._rebuild_table()
        self._refresh_tab_display()
        self._sync_edit_enabled(False)
        self._log(f"📑 新建标签页 {new_key}")
        return new_key

    def _switch_tab(self, delta: int, create_at_end: bool = True):
        """切换标签页。delta: -1 上一页, +1 下一页。

        `create_at_end`（默认 True = 「＋」按钮的口径）：已在最后一页再往后 ⇒ 新建标签页。
        ←/→ 快捷键传 False ⇒ 到最后一页就停住，**不**新建（方向键是连按的键）。
        """
        tab_keys = self._sorted_tab_keys(self._config.tabs)
        if not tab_keys:
            self._config.tabs = {"1": self._make_new_tab()}
            tab_keys = ["1"]

        try:
            idx = tab_keys.index(self._current_tab)
        except ValueError:
            idx = 0

        # 切换标签页时取消撤回状态（备份属于旧标签页）
        self._cancel_undo_if_active()

        new_idx = idx + delta
        if new_idx < 0:
            return

        if new_idx >= len(tab_keys):
            # 在最后一页点 + → 新建标签；←/→ 传 create_at_end=False ⇒ 停住不动
            if create_at_end:
                self._new_tab()
            return

        self._current_tab = tab_keys[new_idx]
        self._config.active_tab = self._current_tab
        self._save_config()
        self._rebuild_table()
        self._refresh_tab_display()
        self._sync_edit_enabled(False)

        # F3: 向左切换后，删除序号更大的空标签页
        if delta < 0:
            self._cleanup_empty_tabs(after_key=self._current_tab)

    def _goto_tab(self, key: str, bring_to_front: bool = True) -> bool:
        """切到**指定**标签页（退出确认框「去到这个标签页」的落点）。

        `_switch_tab()` 只认 ±1，这里要按 key 直达；key 不在配置里（刚好被清理/重编号）
        就返回 False，调用方不必再管。

        `bring_to_front`（2026-11-18 用户要求）：程序主动把操作员切到某一页，就是要他
        看这一页 —— 默认置前，最小化 / 收在托盘 / 被别的程序盖住都叫得回来（走
        `_bring_main_window_to_front()`）。助手批量操作（agent_ops）显式传 False，
        免得它在后台连切几次把焦点从用户手上抢走。
        """
        key = str(key or "")
        if key not in self._config.tabs:
            return False
        if bring_to_front:
            # 即使目标就是当前页也要置前：调用方的意图是"让人看见这一页"
            self._bring_main_window_to_front()
        if key == self._current_tab:
            return True
        self._cancel_undo_if_active()      # 撤回备份属于旧标签页（与 _switch_tab 同口径）
        self._current_tab = key
        self._config.active_tab = key
        self._save_config()
        self._rebuild_table()
        self._refresh_tab_display()
        self._sync_edit_enabled(False)
        return True

    def _has_empty_tabs_except_current(self) -> bool:
        """检查是否存在非当前标签页的空标签页。"""
        for key, tab in self._config.tabs.items():
            if key != self._current_tab and len(tab.jobs) == 0:
                return True
        return False

    def _renumber_tabs(self):
        """删除标签页后重新从 1 开始编号。更新 _current_tab 指向同一标签的新 key。"""
        old_current = self._current_tab
        old_tabs = self._config.tabs
        sorted_keys = self._sorted_tab_keys(old_tabs)
        new_tabs = {}
        new_current = "1"
        new_idx = 1
        key_map = {}
        for old_key in sorted_keys:
            new_key = str(new_idx)
            key_map[old_key] = new_key
            new_tabs[new_key] = old_tabs[old_key]
            if old_key == old_current:
                new_current = new_key
            new_idx += 1
        self._config.tabs = new_tabs
        self._current_tab = new_current
        self._config.active_tab = new_current
        # 预约单状态机中的 tab_key 同步重映射（key 已重新编号）
        for st in self._scheduled_orders.values():
            old_key = st.get("tab_key")
            if old_key and old_key in key_map:
                st["tab_key"] = key_map[old_key]
        # P1（审计 2026-12）：自动打印重试队列的 tab_key 也必须同步重映射。
        # 原实现漏了这一处 —— 队列里残留旧 key，标签页删除/重编号后旧 key 可能
        # 恰好对上**另一个**标签页，补打时会把别的订单的文件打出来（计费错误）。
        self._remap_auto_print_retry(key_map)
        # 2026-11-10 现场（HN20261109-0008 / -0009）：纸叠清单里也记着 tab_key，
        # 标签页删除/重编号后旧 key 一个都对不上 ⇒ 第 2 趟打完仍判「没打印完」。
        self._remap_stack_tab_keys(key_map)

    def _remap_stack_tab_keys(self, key_map: dict) -> int:
        """标签页重编号后同步「纸叠清单 + 攒批排队 + 进行中上下文」里的 tab_key。

        纸已经在出纸槽里的时候，标签页被删/被重编号是常态（清空一页、删一页，编号从 1 重排）。
        纸叠清单里的 `tab_key` 是收尾时找回 `PrintJob` 的第一把钥匙：钥匙对不上，
        整叠第 2 趟明明打完了，也会因为 `sent` 没被置真而判成「未打印完成」，
        退出时还会把这叠纸按「放弃打印」上报（2026-11-09 晚现场就是这么丢的账）。

        映射不到的（那一页真的被删了）置空 —— 收尾会退到按文件路径/显示名兜底，
        **绝不保留旧 key 去撞重新编号后的另一页**（否则会把别人的单标成完成）。
        """
        changed = 0
        for entry in (getattr(self._stack, "entries", None) or []):
            old_key = str(getattr(entry, "tab_key", "") or "")
            if not old_key:
                continue
            new_key = key_map.get(old_key, "")
            if new_key != old_key:
                entry.tab_key = new_key
                changed += 1
        for item in list(getattr(self, "_stack_wait", None) or []) + \
                list(getattr(self, "_stack_entry_wait", None) or []):
            old_key = str(item.get("tab_key") or "")
            if old_key and old_key in key_map:
                item["tab_key"] = key_map[old_key]
        ctx = getattr(self, "_stack_pending_ctx", None) or {}
        if ctx:
            old_key = str(ctx.get("tab_key") or "")
            if old_key and old_key in key_map:
                ctx["tab_key"] = key_map[old_key]
        cur_tab = str(getattr(self, "_printing_tab_key", "") or "")
        if cur_tab and cur_tab in key_map:
            self._printing_tab_key = key_map[cur_tab]
        if changed:
            try:
                bdir = self._stack_batch_dir()
                if bdir and os.path.isdir(bdir):
                    _GUI.duplex_stack.save_manifest(bdir, self._stack)
            except Exception as e:
                self._log(f"⚠ 纸叠清单重编号后写盘失败（{type(e).__name__}: {e}）"
                          f" —— 崩溃续打可能读不到新的归属页")
            self._log(f"🔧 标签页重编号：已同步纸叠清单里 {changed} 单的归属页")
        return changed

    def _remap_auto_print_retry(self, key_map: dict) -> None:
        """标签页重编号后同步重映射 `_auto_print_retry` 队列中的 tab_key。

        映射不到的（标签页已被删除）置空，补打时按 order_id 反查标签页兜底，
        **绝不保留旧 key 去撞别的标签页**。
        """
        for item in self._auto_print_retry:
            old_key = item.get("tab_key")
            if not old_key:
                continue
            item["tab_key"] = key_map.get(old_key, "")

    def _drop_auto_print_retry_for_tab(self, tab_key: str) -> None:
        """标签页被删除/清空 → 丢弃指向它的补打队列项（防按旧 key 打到别的订单）。"""
        if not tab_key:
            return
        before = len(self._auto_print_retry)
        self._auto_print_retry[:] = [
            it for it in self._auto_print_retry if it.get("tab_key") != tab_key
        ]
        dropped = before - len(self._auto_print_retry)
        if dropped:
            self._log(f"🗑 已丢弃 {dropped} 条指向已删除标签页 {tab_key} 的补打队列项")

    def _find_tab_key_by_order_id(self, order_id: int) -> str:
        """按订单号反查当前标签页 key（标签页重编号/删除后定位补打目标用）。"""
        if not order_id:
            return ""
        for key, tab in self._config.tabs.items():
            for job in (tab.jobs or []):
                if getattr(job, "order_id", 0) == order_id:
                    return key
        return ""

    def _cleanup_empty_tabs(self, after_key: str | None = None):
        """删除空标签页。after_key 不为 None 时仅删除 key > after_key 的标签页。"""
        removed = []
        for key in self._sorted_tab_keys(self._config.tabs):
            if key == self._current_tab:
                continue
            if after_key is not None and self._safe_int_key(key) <= self._safe_int_key(after_key):
                continue
            tab = self._config.tabs.get(key)
            if tab and len(tab.jobs) == 0:
                removed.append(key)
        for key in removed:
            del self._config.tabs[key]
            self._log(f"🗑 已删除空标签页 {key}")
            # 预约单指向该标签页 → 联动清理状态机（防到点打印空标签页）
            self._cleanup_scheduled_orders_for_tab(key, reason="标签页已删除")
            self._drop_auto_print_retry_for_tab(key)
        if removed:
            self._renumber_tabs()
            self._save_config()
            self._refresh_tab_display()

    def _abandon_tab_jobs(self, tab_entry, skip=()) -> list:
        """通知后端放弃该标签页中**未打印**的云端任务/本地预留订单，返回其全部 jobs。

        归属/自打标记随放弃请求一起上报：否则后端只能按缺省值补记，会把「接单打印」
        的订单误盖章成「自打」（类型列与收益分类都按此字段）。金额传**整单合计**
        （不是本文件的价）：后端只认第一次命中的那笔，逐文件上报会让订单额变成
        第一个文件的价。
        """
        jobs = list(getattr(tab_entry, "jobs", None) or [])
        if not jobs or not self._cloud_client:
            return jobs
        # skip：这些 job **不**放弃（攒批纸叠里"只打了第 1 趟"的任务 —— 与 closeEvent 同一条口径，
        # 放弃了第 2 趟就再也报不成功）。按对象身份匹配，同一订单在别的标签页的副本不受影响。
        skip_ids = {id(j) for j in (skip or ())}
        for job in jobs:
            if id(job) in skip_ids:
                continue
            if getattr(job, 'sent', False):
                continue
            if self._abandon_cloud_job(job):
                continue
            if job.order_number and "-L" not in job.order_number:
                self._cloud_client.abandon_reserved_order(
                    job.order_number, self._tab_total_price(tab_entry),
                    owner_name=(tab_entry.owner_name or ""),
                    is_admin_print=bool(tab_entry.is_admin_print))
        return jobs

    def _remove_tabs(self, keys, reason: str = "删除标签页", skip_jobs=()) -> list:
        """删除一批标签页（**一次**重编号，避免逐个删除导致 key 漂移），
        并做全部联动清理：后端放弃通知 / 预约单状态机 / 补打队列 / 孤儿 PDF 缓存。
        返回**实际删除**的 key 列表（按输入顺序）。

        🔴-B2：原「标签页管理」对话框里的三个删除入口只做了
        `del self._config.tabs[key]` + `_renumber_tabs()`，漏了 `_scheduled_orders`
        与 `_auto_print_retry` 的联动清理。被删标签页的 key 不在重编号的 key_map 里
        ⇒ 预约单 `st["tab_key"]` 保留旧值，而重编号后该数字 key 已被**另一个**标签页
        接管 ⇒ 到点会把那个订单的文件打出来，并把归属/计费挂到别人的标签页快照上
        （白费纸 + 账目串单）。

        联动清理必须在 `_renumber_tabs()` **之前**（否则旧 key 已被新标签页占用）。
        UI 刷新由调用方负责。
        """
        removed_keys = []
        all_jobs = []
        for key in list(keys):
            tab_entry = self._config.tabs.get(key)
            if tab_entry is None:
                continue
            all_jobs.extend(self._abandon_tab_jobs(tab_entry, skip=skip_jobs))
            del self._config.tabs[key]
            removed_keys.append(key)
        if not removed_keys:
            return []
        for key in removed_keys:
            self._cleanup_scheduled_orders_for_tab(key, reason="标签页已删除")
            self._drop_auto_print_retry_for_tab(key)
            self._forget_edit_history(key)   # 撤销历史不跟着已删的标签页走
        self._cleanup_orphan_pdf_cache(all_jobs)
        self._renumber_tabs()
        self._save_config()
        self._log(f"🗑 已删除标签页 {'、'.join(removed_keys)}（{reason}）")
        return removed_keys

    def _clear_all_tabs(self, reason: str = "清空全部标签页") -> None:
        """清空全部标签页并重置为单个空标签页（含预约单/补打队列联动清理）。

        同 `_remove_tabs`：原实现只重置了 `_config.tabs`，`_scheduled_orders` /
        `_auto_print_retry` 里残留的旧 key 会被重置后的「1」号标签页接管 ⇒ 到点
        自动打印时打到**另一个**订单。必须先清掉全部旧 key 的联动项再重置。
        """
        self._remove_tabs(list(self._config.tabs.keys()), reason=reason)
        self._config.tabs = {"1": self._make_new_tab()}
        self._current_tab = "1"
        self._config.active_tab = "1"
        self._save_config()

    # ──────── 关闭当前标签页（Ctrl+W，2026-10-27）────────
    # 口径（用户拍板）：① 全部已打印完成 → 静默关闭（与退出时"全部完成即自动清理"同一条）；
    # ② 还有未打印的文件 → 先确认，写明有几个文件没打印；③ 只剩一个标签页 → 不删页，
    # 只清空它的文件（"至少保留一个标签页"仍成立）；④ 本页的文件正在打印 → 硬拦。

    def _tab_jobs_in_flight(self, key: str) -> list:
        """该标签页里正被在跑的打印线程持有的任务（Ctrl+W 的硬拦判据）。

        按 **job 对象身份** 比对，不用 task_id：同一订单可能被复制进别的标签页，
        按 task_id 比会连带拦掉别的页。整叠第 2 趟打的是开打前就并好的批次 PDF、
        不再引用标签页里的 job（归属/管理员标记在开打前已定格）⇒ 不受删页影响，
        所以这里只判 self._worker（普通批次与攒批单的第 1 趟都由它持有 job 对象）。
        """
        worker = getattr(self, "_worker", None)
        if worker is None:
            return []
        try:
            if not worker.isRunning():
                return []
        except Exception:
            return []
        held = {id(j) for j in (getattr(worker, "_jobs", None) or [])}
        if not held:
            return []
        return [j for j in self._tab_jobs(key) if id(j) in held]

    def _drop_parked_requests_for_tab(self, key: str, jobs: list) -> int:
        """摘掉**已受理但被纸叠挡在队里**、属于该标签页的打印请求，返回摘掉的文件数。

        _stack_entry_wait 的放行处会自己按标签页现存 job 过滤（_drain_stack_entry_queue），
        但 _stack_wait 不会 —— 不摘掉，关页后纸叠一打完它照样把这一单印出来，
        与刚才"放弃打印"的确认自相矛盾（白费纸）。
        """
        ids = {id(j) for j in (jobs or [])}
        if not ids:
            return 0
        dropped = 0
        for queue in (getattr(self, "_stack_wait", None),
                      getattr(self, "_stack_entry_wait", None)):
            if not queue:
                continue
            for req in list(queue):
                before = len(req.get("jobs") or [])
                if req.get("tab_key") == key:
                    queue.remove(req)
                    dropped += before
                    continue
                kept = [j for j in (req.get("jobs") or []) if id(j) not in ids]
                if len(kept) != before:
                    dropped += before - len(kept)
                    if kept:
                        req["jobs"] = kept
                    else:
                        queue.remove(req)
        return dropped

    def _close_current_tab(self):
        """关闭当前标签页（Ctrl+W 的落点）。四条口径见本节开头。"""
        key = self._current_tab
        tab = self._config.tabs.get(key)
        if tab is None:
            return

        in_flight = self._tab_jobs_in_flight(key)
        if in_flight:
            self._log(f"🛑 Ctrl+W 被拒：标签页 {key} 有 {len(in_flight)} 个文件正在打印")
            _GUI.QMessageBox.warning(
                self, "正在打印",
                f"标签页 {key} 里还有 {len(in_flight)} 个文件正在打印。\n\n"
                "打完再关 —— 打印过程中删除标签页会立刻向后端报「放弃」，"
                "而纸已经/正在出纸槽里，账与纸会对不上。",
            )
            return

        only_one = len(self._config.tabs) <= 1
        jobs = list(tab.jobs or [])
        if only_one and not jobs:
            self._log(f"⌨ Ctrl+W：只剩一个空标签页 {key}，无需关闭")
            return

        # 攒批纸叠里"只打了第 1 趟"的任务：删页**不放弃**它们的订单（与 closeEvent 同一条
        # 理由 —— 那不是"没打"而是"打了一半"，放弃了第 2 趟就再也报不成功）。
        stack_task_ids = {int(t.get("task_id") or 0)
                          for e in (getattr(self._stack, "entries", None) or [])
                          for t in (e.tasks or [])}
        stack_task_ids.discard(0)
        keep_jobs = [j for j in jobs if not getattr(j, "sent", False)
                     and int(getattr(j, "task_id", 0) or 0) in stack_task_ids]

        unsent = [j for j in jobs if not getattr(j, "sent", False)]
        if unsent:
            todo = "清空这个标签页的文件" if only_one else "删除这个标签页"
            msg = (f"标签页 {key} 里有 {len(unsent)} 个文件还没打印完"
                   f"（整个标签页共 {len(jobs)} 个文件）。\n\n")
            if keep_jobs:
                msg += (f"其中 {len(keep_jobs)} 个已经在出纸槽的攒批纸叠里（只打了第 1 趟）："
                        f"删页不会放弃它们的订单，打完第 2 趟照常回报成功。\n\n")
            msg += (f"「是」= 放弃这些未打印的任务并{todo}（删了无法恢复）\n"
                    f"「否」= 不删，返回继续")
            reply = _GUI.QMessageBox.question(self, "放弃打印？", msg,
                                         _GUI.QMessageBox.Yes | _GUI.QMessageBox.No, _GUI.QMessageBox.No)
            if reply != _GUI.QMessageBox.Yes:
                self._log(f"↩ 已取消关闭标签页 {key}")
                return

        self._cancel_undo_if_active()

        if only_one:
            # 只剩这一个标签页：不删页，只清空它的文件
            self._cancel_all_convert_workers()
            abandoned = self._abandon_tab_jobs(tab, skip=keep_jobs)
            tab.jobs = []
            tab.frozen = False
            # Ctrl+W 清空这一页 = 这条线到此为止（确认框里也写了「删了无法恢复」）
            # ⇒ 撤销历史一并丢掉，别让 Ctrl+Z 把刚放弃的任务又静悄悄塞回来。
            self._forget_edit_history(key)
            # 文件已清空 ⇒ 这张订单到此为止：创建/发起时间一起作废，下一单重新计时
            self._reset_tab_order_times(key)
            self._cleanup_scheduled_orders_for_tab(key, reason="标签页已清空")
            self._drop_auto_print_retry_for_tab(key)
            self._cleanup_orphan_pdf_cache(abandoned)
            self._save_config()
            self._rebuild_table()
            self._refresh_tab_display()
            self._sync_edit_enabled(False)
            self._sweep_staged_files("清空标签页")
            self._log(f"⌨ Ctrl+W：只剩一个标签页，已清空其文件（标签页 {key} 保留）")
            return

        # 先切到相邻标签页（右侧优先，没有就左侧）再删：_renumber_tabs 顺着 _current_tab
        # 重映射 key，删完再切会落到 1 号页而不是邻居。
        keys = self._sorted_tab_keys(self._config.tabs)
        try:
            idx = keys.index(key)
        except ValueError:
            idx = 0
        neighbor = keys[idx + 1] if idx + 1 < len(keys) else (keys[idx - 1] if idx > 0 else "")
        if neighbor:
            self._current_tab = neighbor
            self._config.active_tab = neighbor
        dropped = self._drop_parked_requests_for_tab(key, jobs)
        if dropped:
            self._log(f"⏸ 已摘掉 {dropped} 个排队等放行的文件（标签页 {key} 已关闭）")
        if not self._remove_tabs([key], reason="Ctrl+W 关闭标签页", skip_jobs=keep_jobs):
            return
        self._rebuild_table()
        self._refresh_tab_display()
        self._sync_edit_enabled(False)
        self._sweep_staged_files("关闭标签页")
        if dropped:
            self._sync_stack_button()
            self._refresh_stack_dialog()

    def _scheduled_tab_still_owns(self, order_id: int, tab_key: str) -> bool:
        """预约单的 `tab_key` 是否仍指向**该订单自己的**标签页。

        🔴-B2 兜底：标签页重编号后，数字 key 可能被另一个标签页接管
        （`st["tab_key"]` 残留旧值），此时按 tab_key 直接取 jobs 会把**别的订单**
        的文件打印出来。消费前必须校验归属。
        """
        if not tab_key:
            return False
        tab = self._config.tabs.get(tab_key)
        if tab is None:
            return False
        for job in (tab.jobs or []):
            if getattr(job, "order_id", 0) == order_id:
                return True
        return False

    def _on_cleanup_empty_tabs(self):
        """F4: 点击"删除空标签页"按钮。"""
        if not self._has_empty_tabs_except_current():
            return
        self._cleanup_empty_tabs()

    def _update_duplex_label(self):
        """按当前打印机档案标注双面选项：不支持自动双面时写明「手动翻纸」。

        只在**人工确认过**（档案 auto_duplex=False + manual_duplex=True）时才改文案 —— 能力
        未确认的机器保持原样，避免凭空吓唬用户（未确认时走驱动双面，与旧版行为一致）。

        提示行还要看**当前选区能不能双面**（`_duplex_usable`，由 _on_table_selection 记下）：
        选中图片/单页文件时双面控件整体灰掉、物理上也不会双面，此时提示跟着收起 ——
        否则面板会一边灰着「单面」一边写着「分两趟打印」。

        同理，面板上**已经选着「单面打印」**时也收起（2026-10-23 用户截图反馈：单面打印下面
        还挂着「分两趟打印 · 中途需翻纸」，与旁边灰掉的「双面模式」一样自相矛盾）。这句话讲的
        是「双面要分两趟」，只有真选了双面才有意义；选了双面它立刻出现，不需要常驻。
        """
        if not hasattr(self, '_edit_duplex'):
            return
        try:
            prof = self._printer_profile()
        except Exception:
            return
        manual = (prof.auto_duplex is False and prof.manual_duplex)
        want = "双面（手动翻纸）" if manual else "双面打印"
        if self._edit_duplex.itemText(0) != want:
            self._edit_duplex.setItemText(0, want)
        if hasattr(self, '_edit_duplex_hint'):
            show = bool(manual and getattr(self, '_duplex_usable', True)
                        and not self._edit_duplex.isHidden()
                        and self._edit_duplex.currentIndex() == 0)   # 索引 0 = 双面且控件可见
            if show:
                # 文案必须**极短**（默认窗口下编辑面板视口只有 ~178px，见 task-7 复核：
                # 之前那句 27 字在里面恒为 3 行，是面板里视觉最重的一块）；正上方下拉已经
                # 写着「双面（手动翻纸）」，这里只补它没说的两件事：分两趟、中途要翻纸。
                # 完整三步说明放 tooltip（不占版面，鼠标停上去就有）。
                self._edit_duplex_hint.setText("分两趟打印 · 中途需翻纸")
                self._edit_duplex.setToolTip(
                    "本机无自动双面器（能力已人工确认）：双面由程序自己分两趟打印（全程单面）。\n"
                    "第 1 趟出纸后弹窗提示你把纸叠原样搬回纸盘、点「继续打第 2 趟」；\n"
                    "第 2 趟内容会自动做 180° 补偿，成品叠最上面是第 1 页。")
            else:
                self._edit_duplex_hint.setText("")
                self._edit_duplex.setToolTip("")
            self._edit_duplex_hint.setVisible(show)

    def _tab_queued_reason(self, tab_key: str) -> str:
        """该标签页在攒批排队里的等待原因（"" = 没排队）。

        两个队列都要看：`_stack_entry_wait`（等上一单第 1 趟出纸/托盘）与 `_stack_wait`
        （等纸叠打完第 2 趟）。**排队不是冻结**：这一单还没取号/上报，文件仍可增删，
        所以界面只做「已排队」显示，不锁标签页（见 `_queue_stack_entry` 的重复点更新）。
        """
        key = tab_key or ""
        # 打印列表（2026-11-23）：本页那一批已排进队列、等前面的批次打完
        _qpos = self._queue_index_of_tab(key) if key else 0
        if _qpos:
            _left = _qpos - 1
            return (f"打印列表第 {_qpos} 位" +
                    (f"（前面还有 {_left} 个批次）" if _left else "（下一个就是它）"))
        for req in (getattr(self, "_stack_entry_wait", None) or []):
            if (req.get("tab_key") or "") == key:
                return str(req.get("reason") or "等待上一单打完")
        for req in (getattr(self, "_stack_wait", None) or []):
            if (req.get("tab_key") or "") == key:
                return str(req.get("reason") or "等待纸叠打完第 2 趟")
        return ""

    def _set_tab_state_badge(self, is_frozen: bool, needs_flip: bool,
                             queued: bool = False) -> None:
        """（主线程）刷新标签页状态徽标（两处）：

          · 标签页选择器徽标 `_tab_state_badge`：空 = 正常 / 🔒 / ⏳ 排队 / ⏸
          · 附加服务行徽标 `_tab_scope_badge`：📑 正常 / 🔒 / ⏳ / ⏸（它是这一行的图标位，
            正常态也占位显示 📑，与旧外观一致）

        **只改文字与提示，绝不改宽度、不 setVisible(False)** —— 两个徽标都是固定槽位，
        状态切换不能改变 −/＋ 按钮或同行下拉框的位置（原因见文件顶部 TAB_* 常量）。
        构造阶段控件可能尚未创建 → 各自静默跳过。
        """
        if is_frozen:
            icon, tip = "🔒", _GUI.TAB_FROZEN_HINT
        elif queued:
            icon, tip = "⏳", _GUI.TAB_QUEUED_HINT
        elif needs_flip:
            icon, tip = "⏸", _GUI.TAB_FLIP_HINT
        else:
            icon, tip = "", ""

        badge = getattr(self, "_tab_state_badge", None)
        if badge is not None:
            badge.setText(icon)
            badge.setToolTip(tip)

        scope_badge = getattr(self, "_tab_scope_badge", None)
        if scope_badge is not None:
            scope_badge.setText(icon or "📑")   # 正常态用 📑 占位，槽位不留空
            scope_badge.setToolTip(tip)

    def _refresh_tab_display(self):
        """刷新标签页数字显示和按钮状态。"""
        tab = self._config.tabs.get(self._current_tab)
        is_frozen = tab.frozen if tab else False
        needs_flip = bool(getattr(tab, "manual_duplex_pending", False)) if tab else False
        # 排队中（等上一单出纸 / 等纸叠第 2 趟）：这一单还没取号、没上报，**不是冻结**，
        # 但必须让人看见「已受理」—— 旧行为是点完按钮后界面毫无变化，被读成"点了没反应"
        # （2026-11-12 现场反馈）。显示态由队列实时推导，不落盘。
        queued_reason = "" if is_frozen else self._tab_queued_reason(self._current_tab)

        # 数字标签**只放数字**，宽度在 _setup_file_table 里定死；状态走独立徽标。
        # 旧写法 `🔒{n}` + setFixedWidth(52/44/36) 会让 ＋ 按钮随状态左右挪，已废弃。
        self._tab_label.setText(self._current_tab)
        self._set_tab_state_badge(is_frozen, needs_flip, bool(queued_reason))

        if hasattr(self, '_tab_scope_label') and self._tab_scope_label:
            # 可见文字**只有「标签页 N」**（宽度固定）：状态走左侧徽标，
            # ⏸/🔒 的说明走 tooltip —— 不再拼进文字里推走同行的下拉框。
            self._tab_scope_label.setText(f"标签页 {self._current_tab}")
            self._tab_scope_label.setToolTip(
                _GUI.TAB_QUEUED_HINT if queued_reason
                else (_GUI.TAB_FLIP_HINT if (needs_flip and not is_frozen) else ""))

        tab_keys = self._sorted_tab_keys(self._config.tabs)
        try:
            idx = tab_keys.index(self._current_tab)
        except ValueError:
            idx = 0

        # 更新按钮启用状态
        self._tab_btn_minus.setEnabled(idx > 0)
        # F4: 存在空标签页（不含当前）时启用按钮
        if hasattr(self, '_tab_btn_cleanup_empty') and self._tab_btn_cleanup_empty:
            self._tab_btn_cleanup_empty.setEnabled(self._has_empty_tabs_except_current())

        # 冻结时禁用打印和清空按钮（_setup_file_table 阶段按钮尚未创建）
        # ⏸ 唯一例外：预约单因「手动双面需人工翻纸」挂起时，程序自己叫用户点「开始打印」，
        # 就不能再把按钮灰掉（2026-11-10 HN20261110-0005 死路）。
        _hold_start = bool(is_frozen and self._tab_manual_hold_startable(tab))
        if hasattr(self, '_btn_start'):
            if queued_reason:
                # 排队可见态：按钮**保持可点**。同一页再点一次 = 按当前文件清单更新排队内容
                # （`_queue_stack_entry` 的去重分支）；灰掉的话这一单就只能删文件重来。
                self._btn_start.setEnabled(True)
                self._btn_start.setText("⏳ 已排队")
                self._btn_start.setToolTip(
                    f"本页已排队：{queued_reason}\n"
                    "打完会自动开始，不用重复点；排队期间改过文件，就再点一次这里按新清单"
                    "更新排队内容（快捷键 Ctrl+Enter）")
            else:
                self._btn_start.setEnabled(not is_frozen or _hold_start)
                self._btn_start.setText("▶ 开始打印")
                self._btn_start.setToolTip(
                    "这一页是预约单挂起等人工翻纸：点这里开始打第 1 趟（打完会提示翻纸）"
                    if _hold_start else "开始打印当前标签页（快捷键 Ctrl+Enter）")
        if hasattr(self, '_btn_clear'):
            self._btn_clear.setEnabled(not is_frozen)

        # 同步当前标签页的附加服务设置到 UI 控件
        self._sync_tab_settings_to_ui(tab)

        if hasattr(self, '_order_number_label') and self._order_number_label:
            tb_jobs = tab.jobs if tab else []
            order_num = ""
            for j in tb_jobs:
                if j.order_number:
                    order_num = j.order_number
                    break
            self._order_number_label.setText(f"{order_num}" if order_num else "未分配订单号")

        # 备注框：随标签页刷新加载订单备注（首个非空）；冻结时锁定编辑
        self._load_remark_editor(tab)

        # 首次添加 / 打印发起时间（#7）：只读展示，数据源是 TabSettings 的持久化字段
        self._refresh_tab_time_labels(tab)

        # 打印机能力标注（双面是否=手动翻纸）随标签页/打印机变化同步
        self._update_duplex_label()

        # 冻结/排队/在飞都会变化 ⇒ 拖动排序的可用态跟着这一处一起刷（单一落点）
        self._sync_reorder_enabled()

    def _refresh_tab_time_labels(self, tab=None) -> None:
        """刷新标签页工具条右侧的「首次添加 / 打印发起」两个只读标签。

        ⚠ 处于 _setup_file_table 可见之前的一次 _refresh_tab_display 调用里，标签还没建好
        （它们建在 _setup_file_table 尾部、紧接着就是 refresh）—— 用 hasattr 挡一下，
        否则启动即 AttributeError（PySide6 6.11 在 __init__ 里抛会直接崩，没有 traceback）。
        """
        if not getattr(self, "_tab_time_labels_ready", False):
            return
        try:
            if tab is None:
                tab = self._config.tabs.get(self._current_tab)
            first = str(getattr(tab, "first_added_at", "") or "") if tab else ""
            started = str(getattr(tab, "started_at", "") or "") if tab else ""
            self._tab_created_label.set_variants(_GUI._order_time_variants("首次添加：", first))
            self._tab_created_label.setEnabled(bool(first.strip()))
            self._tab_started_label.set_variants(_GUI._order_time_variants("打印发起：", started))
            self._tab_started_label.setEnabled(bool(started.strip()))
            self._tab_created_label.setToolTip(
                "首次添加：" + (first or " — ") +
                "\n本标签页第一次添加文件的时刻。一经写入不可变：后面再拖文件、"
                "重打、换号补报都不会改写它；清空列表（文件删光）后清零，下一单重新计时。")
            self._tab_started_label.setToolTip(
                "打印发起：" + (started or " — ") +
                "\n本标签页订单第一次真正开始打印的时刻（重打/续打不再刷新）。")
        except Exception as e:                     # 槽内异常会崩进程，宁可不刷也不能抛
            _GUI.logger.debug(f"刷新订单时间标签失败: {e}")

    def _get_current_jobs(self) -> list[_GUI.PrintJob]:
        """返回当前标签页的任务列表。"""
        tab = self._config.tabs.get(self._current_tab)
        return tab.jobs if tab else []

    def _tab_jobs(self, key: str = "") -> list[_GUI.PrintJob]:
        """返回指定标签页的任务列表（key 空 = 当前前台标签页）。
        2026-12：无障碍后台打印时，转换/打印回调按目标标签页定位，不再依赖前台切换。"""
        tab = self._config.tabs.get(key or self._current_tab)
        return tab.jobs if tab else []

    def _is_current_tab_frozen(self) -> bool:
        """检查当前标签页是否已固定（打印后锁定，不可编辑）。"""
        tab = self._config.tabs.get(self._current_tab)
        return tab.frozen if tab else False

    def _tab_manual_hold_startable(self, tab) -> bool:
        """⏸ 挂起等人工翻纸的标签页虽然已锁定（🔒），也必须允许人工点「开始打印」。

        为什么必须留这道口子（2026-11-10 现场 HN20261110-0005）：预约单到点会在
        `_lock_scheduled_tab()` 里先把标签页冻住，紧接着 `_hold_for_manual_duplex()`
        又把它挂起、并在日志里写「请人工点「开始打印」」—— 而 `_on_start_print()` 开头
        就是「已固定 ⇒ 不能重复打印」，按钮也是灰的。程序让人去做一件它自己会拒绝的事，
        这一单只能靠「复制文件到新标签页」才打得出来。挂起态必须可开打。
        """
        if tab is None or not bool(getattr(tab, "manual_duplex_pending", False)):
            return False
        try:
            return any(not bool(getattr(j, "sent", False)) for j in (tab.jobs or []))
        except Exception:
            return False

    def _set_current_jobs(self, jobs: list[_GUI.PrintJob]):
        """设置当前标签页的任务列表并保存配置。

        🛑 2026-11-02 现场事故（HN20261102-0005 打了三份、0006/0007 一页未打）：
        两个标签页**共用同一个 jobs 列表对象**时，在前台页点「开始打印」打出来的是
        另一页的文件。根因在 `_on_convert_finished` 尾部把后台标签页的列表对象整表赋给
        前台页（那里已加守卫）。这里再补一道硬防御：传进来的列表若正被**别的**标签页
        持有，一律复制一份再存 —— 宁可在日志里喊一声，也绝不让两页共享同一份文件清单。
        """
        if isinstance(jobs, list):
            for key, other in self._config.tabs.items():
                if key != self._current_tab and other.jobs is jobs:
                    _GUI.logger.error(
                        f"标签页 {self._current_tab} 与 {key} 试图共享同一份任务列表对象，"
                        f"已复制一份隔离（调用方传错了列表，请查调用栈）")
                    jobs = list(jobs)
                    break
        if self._current_tab in self._config.tabs:
            self._config.tabs[self._current_tab].jobs = jobs
        self._save_config()

    def _get_tab(self, key: str):
        """获取标签页设置对象。"""
        return self._config.tabs.get(key)

    def _is_gui_thread(self) -> bool:
        """当前是否运行在 GUI 主线程（QObject.thread() 即该对象的归属线程）。"""
        try:
            return QThread.currentThread() is self.thread()
        except Exception:
            return True  # 判定失败时按主线程处理（保持旧行为，不丢 UI 同步）
