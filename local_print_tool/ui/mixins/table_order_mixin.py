# -*- coding: utf-8 -*-
"""MainWindow · 表格顺序 Mixin（G8c）：顺序/集合/选中诊断日志 / 文件顺序拖动·右键·Ctrl+↑↓ / 集合（捆绑）/ 暂存副本清理 / 撤销与反撤销。

2026-12-22 单文件巨石拆分：自 gui.py MainWindow 纯搬运（方法体零改动）。
依赖契约：只依赖 self（MainWindow 实例状态）与 gui.py 模块级名字（经 _GUI.<name> 动态读取）。
"""
from __future__ import annotations

import json
import os
import tempfile
import time
import traceback
import paths
from PySide6.QtCore import Qt, QItemSelectionModel
from PySide6.QtGui import QColor, QIcon, QPixmap
from PySide6.QtWidgets import QLineEdit, QTextEdit, QPlainTextEdit, QMenu
from converter import UniversalConverter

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

class TableOrderMixin:
    """顺序诊断日志 / 文件顺序与捆绑 / 暂存副本 / 撤销反撤销。"""

    # ──────── 顺序/集合/选中的诊断日志（2026-12-02）────────
    # 现场排查「打印顺序不对 / 集合被劈开 / 选中的到底是哪几个文件」时，只看 GUI 日志
    # 分不清行号与前后变化，所以这里统一写 `[顺序]` 前缀，**只落文件**
    # （%APPDATA%\HN打印工具\logs\YYYY-MM-DD.log）：一次多选会连发十几条，塞进面板
    # 会把真正的错误顶上去。任何一条日志失败都不许影响排序/选中本身。
    _ORDER_DBG_MAX_ITEMS = 20

    def _order_dbg(self, msg: str) -> None:
        """写一条顺序诊断日志（`[顺序]` 前缀，只进文件，不进 GUI 面板）。"""
        try:
            self._file_logger.info(f"[顺序] {msg}")
        except Exception:
            pass        # 诊断日志绝不能让排序/选中本身失败

    @staticmethod
    def _order_dbg_name(job) -> str:
        """诊断日志里的文件名（显示名优先，空则路径基名）。"""
        try:
            return (str(getattr(job, "display_name", "") or "").strip()
                    or os.path.basename(str(getattr(job, "file_path", "") or ""))
                    or "未命名")
        except Exception:
            return "未命名"

    def _order_dbg_item(self, job, row: int) -> str:
        """`第N行「名字」〔集合 b-xxx〕`（行号 1-based，给操作员看的行号）。"""
        bid = self._bundle_bid(job)
        return (f"第{int(row) + 1}行「{self._order_dbg_name(job)}」"
                + (f"〔集合 {bid}〕" if bid else ""))

    def _order_dbg_join(self, items) -> str:
        """把若干项拼成一行；过多时截断（全选 100 个文件也不至于刷出整屏）。"""
        items = list(items or ())
        if not items:
            return "（无）"
        cap = int(self._ORDER_DBG_MAX_ITEMS)
        text = "；".join(items[:cap])
        if len(items) > cap:
            text += f"；…（共 {len(items)} 项）"
        return text

    def _order_dbg_selection_snapshot(self) -> list:
        """当前选中的 `[(id(job), row, name, bundle_id)]`（行号升序）。"""
        try:
            jobs = self._get_current_jobs()
            rows = self._selected_rows()
        except Exception:
            return []
        out = []
        for r in rows:
            if 0 <= r < len(jobs):
                job = jobs[r]
                out.append((id(job), r, self._order_dbg_name(job), self._bundle_bid(job)))
        return out

    def _order_dbg_note_selection(self) -> None:
        """记下"此刻的选中"作为下一次比较的基线（不写日志）。"""
        try:
            self._order_dbg_prev_sel = self._order_dbg_selection_snapshot()
        except Exception:
            self._order_dbg_prev_sel = None

    def _order_dbg_restored(self, wanted) -> None:
        """记录一次「重建/移动后恢复选中」的结果（选中跟随文件，行号可能已经变了）。"""
        try:
            wanted = set(wanted or ())
            if not wanted:
                return
            jobs = self._get_current_jobs()
            rows = self._selected_rows()
            got = [self._order_dbg_item(jobs[r], r) for r in rows if 0 <= r < len(jobs)]
            self._order_dbg(f"恢复选中 标签页={self._current_tab} "
                            f"要求{len(wanted)}个 实际{len(got)}个："
                            f"{self._order_dbg_join(got)}")
        except Exception:
            _GUI.logger.debug("顺序日志：恢复选中记录失败", exc_info=True)

    def _order_dbg_selection_event(self, *_args) -> None:
        """选中/取消选中事件（挂在 `selectionChanged` 上的独立诊断槽）。

        只记录「这次操作变了什么」：新增了哪几个文件（第几行）、取消了哪几个、
        当前选区是哪几个、以及**还选着的文件行号有没有变**（重建/移动后）。
        """
        try:
            if int(getattr(self, "_order_dbg_suppress", 0) or 0) > 0:
                return              # 表格重建/恢复选中的瞬态事件：压掉
            cur = self._order_dbg_selection_snapshot()
            prev = getattr(self, "_order_dbg_prev_sel", None)
            self._order_dbg_prev_sel = cur
            if prev is None:
                return              # 启动后第一次：只建基线，不刷"新增全部"
            prev_by_id = {item[0]: item for item in prev}
            cur_by_id = {item[0]: item for item in cur}
            added = [item for jid, item in cur_by_id.items() if jid not in prev_by_id]
            removed = [item for jid, item in prev_by_id.items() if jid not in cur_by_id]
            moved = []
            for jid, item in cur_by_id.items():
                old = prev_by_id.get(jid)
                if old is not None and int(old[1]) != int(item[1]):
                    moved.append(f"「{item[2]}」第{int(old[1]) + 1}行→第{int(item[1]) + 1}行")
            if not added and not removed and not moved:
                return
            try:
                total = len(self._get_current_jobs())
            except Exception:
                total = 0
            parts = [f"选中变更 标签页={self._current_tab} 已选{len(cur)}/{total}个"]
            if added:
                parts.append("选中：" + self._order_dbg_join(
                    [f"第{int(item[1]) + 1}行「{item[2]}」"
                     + (f"〔集合 {item[3]}〕" if item[3] else "") for item in added]))
            if removed:
                parts.append("取消：" + self._order_dbg_join(
                    [f"第{int(item[1]) + 1}行「{item[2]}」"
                     + (f"〔集合 {item[3]}〕" if item[3] else "") for item in removed]))
            if moved:
                parts.append("位置变化：" + self._order_dbg_join(moved))
            if cur:
                parts.append("当前：" + self._order_dbg_join(
                    [f"第{int(item[1]) + 1}行「{item[2]}」"
                     + (f"〔集合 {item[3]}〕" if item[3] else "") for item in cur]))
            self._order_dbg(" | ".join(parts))
        except Exception:
            _GUI.logger.debug("顺序日志：选中事件记录失败", exc_info=True)

    def _order_dbg_bundles(self, jobs, tab_key: str = "") -> None:
        """把每个集合的成员行号/名字/是否连续写进日志（不连续 = 集合已被劈开）。"""
        try:
            where = (f"标签页={tab_key} " if tab_key else "")
            groups: dict = {}
            for i, job in enumerate(jobs or ()):
                bid = self._bundle_bid(job)
                if bid:
                    groups.setdefault(bid, []).append((i, job))
            for bid, members in groups.items():
                rows = [int(i) for i, _j in members]
                contiguous = (rows[-1] - rows[0] + 1 == len(rows)) if rows else True
                names = "、".join(f"「{self._order_dbg_name(j)}」" for _i, j in members)
                self._order_dbg(
                    f"  集合 {where}{bid}：第{rows[0] + 1}-{rows[-1] + 1}行 {len(rows)}个 {names}"
                    + ("" if contiguous else " ⚠ 不连续（集合已被劈开）"))
        except Exception:
            _GUI.logger.debug("顺序日志：集合检查失败", exc_info=True)

    def _order_dbg_print_plan(self, jobs, tab_key: str, note: str = "") -> None:
        """打印开始前把「这一单按什么顺序打」逐行写进日志（纸序问题的第一现场）。"""
        try:
            jobs = list(jobs or ())
            self._order_dbg(f"开始打印 标签页={tab_key} 文件数={len(jobs)}"
                            + (f" {note}" if note else ""))
            for pos, job in enumerate(jobs, 1):
                dup = str(getattr(job, "duplex", "off") or "off")
                dup_txt = "双面" if dup != "off" else "单面"
                rng = str(getattr(job, "page_range", "") or "") or "全部"
                bid = self._bundle_bid(job)
                self._order_dbg(
                    f"  {pos}. 「{self._order_dbg_name(job)}」 页数={job.page_count} "
                    f"份数={job.copies} 范围={rng} {dup_txt}"
                    + (f" 集合={bid}" if bid else ""))
            self._order_dbg_bundles(jobs)
        except Exception:
            _GUI.logger.debug("顺序日志：打印计划记录失败", exc_info=True)

    def _order_dbg_table_changed(self, prev) -> None:
        """表格重建后核对：同一标签页的文件顺序有没有变（变了就是"文件位置变化"）。"""
        try:
            if not prev:
                return
            key = str(getattr(self, "_current_tab", "") or "")
            if str(prev[0] or "") != key:
                return              # 换标签页不是"顺序变化"
            old = list(prev[1] or ())
            jobs = list(self._get_current_jobs() or ())
            old_ids = [id(j) for j in old]
            new_ids = [id(j) for j in jobs]
            if old_ids == new_ids:
                return
            old_set = set(old_ids)
            new_set = set(new_ids)
            added = [self._order_dbg_item(j, i) for i, j in enumerate(jobs)
                     if id(j) not in old_set]
            removed = [self._order_dbg_item(j, i) for i, j in enumerate(old)
                       if id(j) not in new_set]
            common = old_set & new_set
            moved = []
            old_pos = {jid: i for i, jid in enumerate(old_ids)}
            for i, job in enumerate(jobs):
                jid = id(job)
                if jid in common and old_pos.get(jid) != i:
                    moved.append(f"「{self._order_dbg_name(job)}」"
                                 f"第{old_pos[jid] + 1}行→第{i + 1}行")
            if not added and not removed and not moved:
                return
            where = ""
            try:
                import traceback
                frames = traceback.extract_stack(limit=8)
                if len(frames) >= 3:
                    fr = frames[-3]
                    where = f"{os.path.basename(fr.filename)}:{fr.lineno} {fr.name}"
            except Exception:
                pass
            parts = [f"表格重建 标签页={key} 顺序变化 {len(old)}→{len(jobs)}个"
                     + (f"（{where}）" if where else "")]
            if added:
                parts.append("新增：" + self._order_dbg_join(added))
            if removed:
                parts.append("移除：" + self._order_dbg_join(removed))
            if moved:
                parts.append("位置变化：" + self._order_dbg_join(moved))
            self._order_dbg(" | ".join(parts))
        except Exception:
            _GUI.logger.debug("顺序日志：表格重建审计失败", exc_info=True)

    # ──────── 文件顺序：拖动 / 右键 / Ctrl+↑↓ / 撤销（Phase 1，2026-12-01）────────
    def _reorder_block_reason(self) -> str:
        """整页此刻能不能改顺序；返回空串 = 可以（拒绝原因直接给操作员看）。

        口径来自 docs/开发计划_文件排序与捆绑集合_2026-12-01.md §0.2：
        「打印中 / 排队中 / 冻结 / 云端单：整页禁止排序与捆绑」，与"已锁定不可编辑"同一条。
        云端单另有一条硬理由（§0.1.11）：顺序与集合在移动端定稿，本地改了这里也不会
        回写云端，两边立刻分叉 —— Phase 5 接通一致性之前一律只读。
        """
        key = str(self._current_tab or "")
        tab = self._config.tabs.get(key)
        if tab is None:
            return "当前没有打开的标签页"
        if bool(getattr(tab, "frozen", False)):
            return "这一单已经锁定（已提交打印），顺序是订单快照"
        if str(getattr(self, "_printing_tab_key", "") or "") == key:
            return "这一单正在打印"
        try:
            if self._queue_index_of_tab(key) > 0:
                return "这一单已经在打印队列里排队"
        except Exception:
            pass
        jobs = list(getattr(tab, "jobs", []) or [])
        # 「云端单」：任一文件来自云端（task_id/order_id 非 0）。
        # 为什么整页禁而不是只禁那几行：打印顺序是一整页的事，剩下几行挪来挪去也改不了
        # 云端那一单的纸序，只会让人以为"排了却没生效"。
        if any(int(getattr(j, "task_id", 0) or 0) > 0
               or int(getattr(j, "order_id", 0) or 0) > 0 for j in jobs):
            return "云端订单的顺序在移动端定稿，本地不能改"
        try:
            if getattr(self, "_staging_worker", None) is not None:
                return "文件还在添加中，等加完再排"
        except Exception:
            pass
        return ""

    @staticmethod
    def _move_jobs(jobs, selected_ids, target_index):
        """把选中块整体挪到 `target_index`（**按原列表下标**解释 = 插到该下标那个文件之前）。

        规则见 docs/开发计划_文件排序与捆绑集合_2026-12-01.md §0.1.3：

          · 不连续选中先按现有顺序聚合成**一整块**（块内相对顺序不变），再整体挪；
          · 落点落在块内部 ⇒ 结果把块插回原位（块永远不被拆开、永远不移出块外）；
          · `target_index` 按原列表下标理解（0 = 最顶，len(jobs) = 最底），内部扣掉
            "本来就排在落点之前的选中项"，再插进"移除选中后"的列表。

        入参一律不改，返回新列表；`selected_ids` 为空/找不到时原样返回（`list()` 副本）。

        2026-12-01 Phase 2（集合）：集合是**整体**，这里再加两条：
          · 选中了集合里任意一个成员 ⇒ 同集合的成员一起走（`bundle_id` 相同即同组）；
          · 落点若落在**别的**集合中间 ⇒ 顶到那个集合之后（绝不把别人的集合劈成两段）。
        """
        selected_ids = set(selected_ids or ())
        items = list(jobs or [])
        # 先把选区扩成"整集合"
        _bids = {str(getattr(j, "bundle_id", "") or "") for j in items if id(j) in selected_ids}
        _bids.discard("")
        if _bids:
            selected_ids |= {id(j) for j in items
                             if str(getattr(j, "bundle_id", "") or "") in _bids}
        idx = [i for i, j in enumerate(items) if id(j) in selected_ids]
        if not idx:
            return items
        picked = set(idx)
        block = [items[i] for i in idx]
        rest = [j for i, j in enumerate(items) if i not in picked]
        try:
            tgt = int(target_index)
        except (TypeError, ValueError):
            tgt = 0
        tgt = max(0, min(tgt, len(items)))
        # 落点落在别的集合内部 ⇒ 顶到那个集合之后
        for _bid in {str(getattr(j, "bundle_id", "") or "") for j in items} - _bids - {""}:
            _pos = [i for i, j in enumerate(items)
                    if str(getattr(j, "bundle_id", "") or "") == _bid]
            if _pos and _pos[0] < tgt <= _pos[-1]:
                tgt = _pos[-1] + 1
        tgt = max(0, min(tgt, len(items)))
        pos = tgt - sum(1 for i in idx if i < tgt)
        pos = max(0, min(pos, len(rest)))
        return rest[:pos] + block + rest[pos:]

    def _apply_job_order(self, new_jobs, kind: str = "order", before=None,
                         record: bool = True, source: str = "") -> bool:
        """把排好的新顺序落地（**唯一入口**：拖动 / 右键 / Ctrl+↑↓ / 撤销都走这里）。

        校验只允许"同一批对象换顺序"：长度或成员只要变了一个，就拒绝并记日志 ——
        排序代码算错绝不能顺手把文件列表改了（列表丢了就再也找不回来）。
        `source` 只进诊断日志（"这次是谁改的顺序"），不影响任何行为。
        """
        src = str(source or "")
        tab = self._config.tabs.get(self._current_tab)
        if tab is None:
            return False
        old = list(getattr(tab, "jobs", []) or [])
        new_jobs = [j for j in (new_jobs or []) if j is not None]
        if len(new_jobs) != len(old) or {id(j) for j in new_jobs} != {id(j) for j in old}:
            self._log("⚠ 排序结果与当前文件列表对不上，已忽略（列表没有改动）")
            old_set = {id(j) for j in old}
            new_set = {id(j) for j in new_jobs}
            missing = [self._order_dbg_name(j) for j in old if id(j) not in new_set]
            extra = [self._order_dbg_name(j) for j in new_jobs if id(j) not in old_set]
            self._order_dbg(
                f"排序被拒 方式={src or '未知'} 类型={kind} "
                f"结果{len(new_jobs)}个/当前{len(old)}个 | "
                f"少了：{self._order_dbg_join(missing)} | "
                f"多了：{self._order_dbg_join(extra)}")
            return False
        before_ids = [id(j) for j in (old if before is None else before)]
        after_ids = [id(j) for j in new_jobs]
        if before_ids == after_ids:
            self._order_dbg(f"排序请求 方式={src or '未知'} 类型={kind} "
                            f"顺序未变化（文件数 {len(old)}）")
            return False        # 顺序没变：不写配置、不记历史（否则 Ctrl+Z 要按很多下才动）
        old_pos = {id(j): i for i, j in enumerate(old)}
        keep = {id(j) for j in self._selected_jobs()}
        self._set_current_jobs(list(new_jobs))
        self._rebuild_table()
        self._restore_selection(keep)
        self._update_total_cost()
        self._sync_edit_enabled(bool(keep))
        # ── 诊断日志：改了谁、从哪里到哪里、选中的文件跟着落到哪一行 ──
        moved = [f"「{self._order_dbg_name(j)}」第{old_pos[id(j)] + 1}行→第{i + 1}行"
                 for i, j in enumerate(new_jobs) if old_pos.get(id(j)) != i]
        self._order_dbg(f"排序落地 方式={src or '未知'} 类型={kind} "
                        f"文件数={len(new_jobs)} 标签页={self._current_tab}")
        self._order_dbg("  位置变化：" + self._order_dbg_join(moved))
        kept = [self._order_dbg_item(j, i) for i, j in enumerate(new_jobs)
                if id(j) in keep]
        if kept:
            self._order_dbg("  选中随文件：" + self._order_dbg_join(kept))
        self._order_dbg_bundles(new_jobs)
        if record:
            self._push_edit_history({"action": str(kind or "order"),
                                     "tab": str(self._current_tab),
                                     "tab_obj": tab,
                                     "jobs": list(new_jobs),
                                     "order_before": before_ids,
                                     "order_after": after_ids})
        return True

    def _move_selected_block(self, delta: int) -> bool:
        """选中块整体上移 / 下移一格（右键「⬆ 上移 / ⬇ 下移」与 Ctrl+↑↓ 同一个落点）。"""
        reason = self._reorder_block_reason()
        if reason:
            self._log(f"↕ 不能调整顺序：{reason}")
            return False
        rows = self._selected_rows()
        if not rows:
            self._log("↕ 先选中要移动的文件")
            return False
        _partial = self._bundle_reason_for_partial(rows)
        if _partial:
            self._log(f"↕ {_partial}")
            return False
        jobs = self._get_current_jobs()
        ids = {id(jobs[r]) for r in rows if 0 <= r < len(jobs)}
        first, last = rows[0], rows[-1]
        if delta < 0:
            if first <= 0:
                return False        # 已经在最顶上：静默（连按到底不该刷一屏日志）
            target = first - 1
        else:
            if last >= len(jobs) - 1:
                return False
            target = last + 2       # 「插到下一行的后面」= 原下标 last+2 之前
        return self._apply_job_order(self._move_jobs(jobs, ids, target),
                                     source=("上移" if delta < 0 else "下移"))

    def _move_selected_to_edge(self, which: str) -> bool:
        """选中块整体移到最顶 / 最底（右键「⤒ 移到顶部 / ⤓ 移到底部」）。"""
        reason = self._reorder_block_reason()
        if reason:
            self._log(f"↕ 不能调整顺序：{reason}")
            return False
        rows = self._selected_rows()
        if not rows:
            self._log("↕ 先选中要移动的文件")
            return False
        _partial = self._bundle_reason_for_partial(rows)
        if _partial:
            self._log(f"↕ {_partial}")
            return False
        jobs = self._get_current_jobs()
        ids = {id(jobs[r]) for r in rows if 0 <= r < len(jobs)}
        target = 0 if str(which) == "top" else len(jobs)
        return self._apply_job_order(self._move_jobs(jobs, ids, target),
                                     source=("移到顶部" if str(which) == "top" else "移到底部"))

    def _on_internal_move(self, row: int, target_index: int) -> None:
        """表格内部拖动松手：把选中块插到 `target_index`（下标已换算好上下半）。"""
        reason = self._reorder_block_reason()
        if reason:
            self._log(f"↕ 不能调整顺序：{reason}")
            return
        rows = self._selected_rows()
        if not rows:
            return
        if int(target_index) < 0:
            return
        _partial = self._bundle_reason_for_partial(rows)
        if _partial:
            self._log(f"↕ {_partial}")
            return
        jobs = self._get_current_jobs()
        ids = {id(jobs[r]) for r in rows if 0 <= r < len(jobs)}
        self._apply_job_order(self._move_jobs(jobs, ids, int(target_index)), source="拖动")

    def _sync_reorder_enabled(self) -> None:
        """把「此刻能不能改顺序」同步给表格（拖动被禁用时不会进移动模式、不留插入线）。"""
        try:
            self._table.set_reorder_enabled(not self._reorder_block_reason())
        except (AttributeError, RuntimeError):
            pass
        # 「单面文件优先打印」按钮同理：它也改顺序（还要捆绑），五态下一律置灰，
        # 原因由 `_on_simplex_first` 再兜一遍（按钮被别处调用时也不会改错）。
        try:
            _btn = getattr(self, "_btn_simplex_first", None)
            if _btn is not None:
                _why = self._reorder_block_reason()
                _btn.setEnabled(not _why)
                _btn.setToolTip(
                    ("把整份只需单面的文件排到列表最前面，2 个以上时捆成一个集合"
                     "（Ctrl+Z 可撤销）。\n"
                     "页数还不知道的文件、以及混着双面文件的集合不参与（不劈开集合）。")
                    + (f"\n现在不能用：{_why}" if _why else ""))
        except (AttributeError, RuntimeError):
            pass

    # ══════════════════════════════════════════════════════════════════════
    # 集合（捆绑）—— 2026-12-01 计划 Phase 2
    # ══════════════════════════════════════════════════════════════════════
    # 口径：
    # · 运行期唯一真相是 `PrintJob.bundle_id`，`tab.jobs` 的列表序就是集合内顺序；
    #   落盘走 `tab_bundles.py`（独立文件 `tab_bundles.json` 为权威）。
    # · 集合成员在列表里**永远连续**：捆绑时先把不连续的选区聚成一块，移动时整块走，
    #   落点若落在别的集合中间就顶到那个集合之后（绝不允许把别人的集合劈成两段）。
    # · 计费不受影响：单价/份数/附加费只看每个文件自己的字段，集合只是一层"分组"。

    def _restore_bundles_on_start(self) -> None:
        """启动时把 `tab_bundles.json` 里的集合回填到 `job.bundle_id`。

        以独立文件为权威（`print_config.json` 里的 `bundle_id` 只是镜像）：旧版客户端整体
        落盘会把不认识的键抹掉，靠独立文件把集合救回来。读失败 ⇒ 空集合，不影响启动。
        """
        try:
            filled = 0
            restored = []
            for key, tab in (self._config.tabs or {}).items():
                added = _GUI.tab_bundles.apply_to_jobs(self._bundles, str(key),
                                                  list(getattr(tab, "jobs", []) or []))
                if added:
                    restored.append(str(key))
                filled += added
            if filled:
                _GUI.logger.info(f"集合：从 tab_bundles.json 恢复 {filled} 个文件的分组")
                # 集合是“打印顺序”的一部分：启动时恢复了哪些集合、在几行，写进诊断日志
                for key in restored:
                    tab = self._config.tabs.get(key)
                    jobs = list(getattr(tab, "jobs", []) or [])
                    self._order_dbg(f"启动恢复集合 标签页={key} 文件数={len(jobs)} "
                                    f"恢复文件数={sum(1 for j in jobs if self._bundle_bid(j))}")
                    self._order_dbg_bundles(jobs, tab_key=key)
        except Exception as e:
            _GUI.logger.warning(f"集合恢复失败（按无集合启动）: {e}")

    def _bundle_bid(self, job) -> str:
        """这个文件所属集合的 id（空串 = 普通文件）。"""
        try:
            return str(getattr(job, "bundle_id", "") or "")
        except Exception:
            return ""

    def _bundle_members(self, jobs, bid: str) -> list:
        """在 `jobs` 里取某集合的成员（按列表序，取**全部**成员）。

        注意：这是纯 id 过滤，**不校验连续**。所有「保持集合连续」的移动/捆绑入口
        （`_move_jobs` 的落点规则、`_bundle_reason_for_partial`）已经保证成员挨着；
        这里再按"只取连续一段"去截断，反而会在索引过期时把成员数算少。
        """
        bid = str(bid or "")
        if not bid:
            return []
        return [j for j in (jobs or []) if self._bundle_bid(j) == bid]

    def _refresh_bundle_index(self) -> None:
        """重建「集合 id → 成员 id() 列表」索引（表格显示与首行判定读它）。

        只覆盖**当前前台标签页**：表格里只可能是这一页的行。后台标签页的集合靠
        `job.bundle_id` 自己带着，切过去时再重建。
        """
        groups: dict[str, list[int]] = {}
        try:
            for job in self._get_current_jobs() or []:
                bid = self._bundle_bid(job)
                if bid:
                    groups.setdefault(bid, []).append(id(job))
        except Exception:
            groups = {}
        self._bundle_groups = groups
        # 集合 id → 颜色：从 store 读一次（顺带让 tab_bundles 把旧数据的颜色补进缓存）。
        # 表格每画一行都查色条，不能每行都去解析整个 store。
        colors: dict[str, str] = {}
        try:
            for entry in _GUI.tab_bundles.bundles_for(
                    self._bundles, str(getattr(self, "_current_tab", "") or "")):
                bid = str(entry.get("id") or "")
                color = _GUI.tab_bundles.normalize_color(entry.get("color"))
                if bid and color:
                    colors[bid] = color
        except Exception:
            colors = {}
        self._bundle_colors = colors

    def _bundle_row_span(self, jobs, bid: str) -> tuple[int, int]:
        """某集合在 `jobs` 里占的行区间 `(首行, 末行)`；不存在 ⇒ `(-1, -1)`。"""
        pos = [i for i, j in enumerate(jobs or []) if self._bundle_bid(j) == str(bid or "")]
        if not pos:
            return (-1, -1)
        return (pos[0], pos[-1])

    def _bundle_color(self, bid: str) -> str:
        """集合 id 的颜色（内存缓存优先，其次 rebuild 时从 store 读的那份）。"""
        try:
            return (_GUI.tab_bundles.color_of(bid)
                    or (getattr(self, "_bundle_colors", {}) or {}).get(str(bid or ""), ""))
        except Exception:
            return ""

    def _bundle_strip_color(self, bid: str = "") -> "QColor":
        """集合左侧色条颜色。

        有 `bid` 且这个集合带颜色 ⇒ 用它自己的颜色（2026-12-02：不同集合不同色）；
        没有颜色（旧数据/颜色坏了）⇒ 沿用主题蓝，保持加颜色之前的观感。
        """
        rgb = _GUI.tab_bundles.color_rgb(self._bundle_color(bid)) if bid else None
        try:
            dark = bool(self._theme_manager
                        and self._theme_manager.effective_theme == _GUI.MODE_DARK)
        except Exception:
            dark = False
        if rgb:
            try:
                # 深色主题下 #2E7D32 这种深色 3px 竖条几乎看不见 ⇒ 提亮一档（色相不变，
                # 组与组之间照样拉得开）。
                color = QColor(*rgb)
                return color.lighter(135) if dark else color
            except Exception:
                pass
        return QColor("#4FC3F7") if dark else QColor("#1565C0")

    def _bundle_marker_icon(self, bid: str = ""):
        """集合行的左侧色条图标（3×14 实心竖条；按颜色缓存，不给每行重画位图）。"""
        color = self._bundle_strip_color(bid)
        key = color.name()
        cache = getattr(self, "_bundle_icon_cache", None)
        if cache is None:
            cache = {}
            self._bundle_icon_cache = cache
        icon = cache.get(key)
        if icon is not None:
            return icon
        pix = QPixmap(3, 14)
        pix.fill(color)
        icon = QIcon(pix)
        cache[key] = icon
        return icon

    def _bundle_tip(self, jobs, bid: str) -> str:
        """集合行的 tooltip：说清它是什么、什么颜色、怎么解开、为什么整体移动。"""
        members = self._bundle_members(jobs, bid)
        color_line = ""
        name = _GUI.tab_bundles.color_name(self._bundle_color(bid))
        if name:
            color_line = f"标签颜色：{name}\n"
        return (f"\n\n🧷 集合 · {len(members)} 个文件\n"
                f"{color_line}"
                "整块移动、整块打印；空白页率拆单也不会把它切开。\n"
                "右键选中其中任意一个 →「解绑集合」即可拆开。")

    def _bundle_blockers(self, rows: list[int]) -> str:
        """「为什么现在不能捆绑」；返回空串 = 可以捆。"""
        rows = [int(r) for r in (rows or [])]
        if not rows:
            return "先选中至少 2 个文件"
        if len(rows) < _GUI.tab_bundles.MIN_MEMBERS:
            return "至少选 2 个文件才能捆成集合"
        reason = self._reorder_block_reason()
        if reason:
            return reason
        jobs = self._get_current_jobs()
        picked = [jobs[r] for r in rows if 0 <= r < len(jobs)]
        if len(picked) < _GUI.tab_bundles.MIN_MEMBERS:
            return "选中的文件里有一半已经不在列表里了"
        for job in picked:
            if self._bundle_bid(job):
                return "选中的文件里有已经捆绑过的（先「解绑集合」再捆）"
        return ""

    def _save_bundles(self, tab_key: str = "") -> None:
        """把内存里的集合关系同步到 `tab_bundles.json`（只在真有变化时写盘）。

        `_save_config()` 末尾会调它：绑定/解绑/移动/删除/复制/清空撤回/切页/退出都能覆盖，
        又不会在每次改份数时平白写一次文件（内容没变就不写）。
        """
        try:
            if getattr(self, "_bundles", None) is None:
                # 构造期极早的 save（_bundles 还没建立）⇒ 先按空集合起步，别让保存链断掉
                self._bundles = {"version": _GUI.tab_bundles.BUNDLES_VERSION, "tabs": {}}
            keys = [str(tab_key or "")] if tab_key else list((self._config.tabs or {}).keys())
            changed = False
            before = json.dumps(self._bundles.get("tabs") or {}, ensure_ascii=False, sort_keys=True)
            for key in keys:
                tab = self._config.tabs.get(str(key))
                if tab is None:
                    # 标签页被关掉 ⇒ 它的集合也从文件里消失（列表都没了，留着只会串到新页面）
                    if str(key) in (self._bundles.get("tabs") or {}):
                        self._bundles["tabs"].pop(str(key), None)
                        changed = True
                    continue
                _GUI.tab_bundles.sync_jobs(self._bundles, str(key), list(getattr(tab, "jobs", []) or []))
            after = json.dumps(self._bundles.get("tabs") or {}, ensure_ascii=False, sort_keys=True)
            if changed or before != after:
                _GUI.tab_bundles.save(self._config_path, self._bundles)
        except Exception as e:
            _GUI.logger.warning(f"集合落盘失败（只在内存里）: {e}")

    def _bundle_selected(self) -> bool:
        """把选中（≥2 个）文件捆成一个集合；不连续的选区先聚成一块。"""
        rows = self._selected_rows()
        reason = self._bundle_blockers(rows)
        if reason:
            self._log(f"🧷 不能捆绑：{reason}")
            return False
        key = self._current_tab
        tab = self._config.tabs.get(key)
        if tab is None:
            return False
        jobs = list(getattr(tab, "jobs", []) or [])
        order_before = [id(j) for j in jobs]
        ids = {id(jobs[r]) for r in rows if 0 <= r < len(jobs)}
        before = {id(j): self._bundle_bid(j) for j in jobs}
        first = min(rows)
        if max(rows) - first + 1 != len(rows):
            # 不连续：先聚成一块（落在首个选中位置之后，与排序的聚合口径一致），再捆。
            # 注意：这一步**会改列表顺序**，快照必须在移动之前抓（order_before），
            # 否则撤销时回不到原样（2026-12-02 实测：撤销只解绑、顺序永远回不去）。
            jobs = self._move_jobs(jobs, ids, first)
            self._set_current_jobs(list(jobs))
            try:
                self._order_dbg(
                    f"捆绑聚块 方式=捆绑 不连续 {len(ids)}个 第{first + 1}行 → "
                    f"第{[i for i, j in enumerate(jobs) if id(j) in ids][0] + 1}行")
                self._order_dbg("  聚块后：" + self._order_dbg_join(
                    [self._order_dbg_item(j, i) for i, j in enumerate(jobs)
                     if id(j) in ids]))
            except Exception:
                _GUI.logger.debug("顺序日志：捆绑聚块记录失败", exc_info=True)
        block = [j for j in jobs if id(j) in ids]
        if len(block) < _GUI.tab_bundles.MIN_MEMBERS:
            self._log("🧷 不能捆绑：选中的文件里有一半已经不在列表里了")
            return False
        bid = _GUI.tab_bundles.new_id(_GUI.tab_bundles.colors_in_use(self._bundles, str(key or "")))
        for job in block:
            job.bundle_id = bid
        return self._commit_bundle_change(jobs, "bundle", before,
                                          {id(j): self._bundle_bid(j) for j in jobs},
                                          order_before=order_before,
                                          log_text=f"🧷 已把 {len(block)} 个文件捆成集合")

    def _unbundle_selected(self) -> int:
        """把选区内涉及的所有集合**整体**解绑（右键落在成员上 = 作用于整组）。"""
        reason = self._reorder_block_reason()
        if reason:
            self._log(f"🧷 不能解绑：{reason}")
            return 0
        rows = self._selected_rows()
        tab = self._config.tabs.get(self._current_tab)
        if tab is None or not rows:
            return 0
        jobs = list(getattr(tab, "jobs", []) or [])
        bids = {self._bundle_bid(jobs[r]) for r in rows if 0 <= r < len(jobs)}
        bids.discard("")
        if not bids:
            self._log("🧷 选中的文件不在任何集合里")
            return 0
        before = {id(j): self._bundle_bid(j) for j in jobs}
        freed = 0
        for job in jobs:
            if self._bundle_bid(job) in bids:
                job.bundle_id = ""
                freed += 1
        if not freed:
            return 0
        self._commit_bundle_change(jobs, "unbundle", before,
                                   {id(j): self._bundle_bid(j) for j in jobs},
                                   f"🧷 已解绑 {freed} 个文件（{len(bids)} 个集合）")
        return len(bids)

    def _commit_bundle_change(self, jobs: list, kind: str, before: dict, after: dict,
                              log_text: str = "", order_before: list | None = None) -> bool:
        """落地一次「成员关系」改动：写配置 → 重建表格 → 恢复选中 → 记一条可撤销历史。

        `order_before`：改动**之前**的 job id 顺序（不连续选区捆绑会先聚块 ⇒ 顺序也变了）。
        传进来就一起记进历史，撤销时顺序与集合同时回退；不传视为顺序没变。
        """
        key = self._current_tab
        keep = [id(j) for j in jobs if before.get(id(j), "") != after.get(id(j), "")]
        order_after = [id(j) for j in jobs]
        order_before_ids = list(order_before) if order_before else list(order_after)
        moved = 0
        try:
            _old_pos = {jid: i for i, jid in enumerate(order_before_ids)}
            moved = sum(1 for i, jid in enumerate(order_after)
                        if jid in _old_pos and _old_pos[jid] != i)
        except Exception:
            moved = 0
        # ── 诊断日志：哪个文件从"无集合"进了哪个集合（或反过来），各自在第几行 ──
        try:
            changed_bids: list[str] = []
            detail = []
            for i, job in enumerate(jobs):
                old_bid = str(before.get(id(job), "") or "")
                new_bid = str(after.get(id(job), "") or "")
                if old_bid == new_bid:
                    continue
                for bid in (old_bid, new_bid):
                    if bid and bid not in changed_bids:
                        changed_bids.append(bid)
                detail.append(f"「{self._order_dbg_name(job)}」第{i + 1}行 "
                              f"{old_bid or '无集合'}→{new_bid or '无集合'}")
            self._order_dbg(f"集合变动 类型={kind} 标签页={key} "
                            f"集合 {len(changed_bids)}个 涉及文件 {len(keep)}个 "
                            f"顺序变动 {moved}处"
                            + (f"（{log_text}）" if log_text else ""))
            for line in detail:
                self._order_dbg("  " + line)
        except Exception:
            _GUI.logger.debug("顺序日志：集合变动记录失败", exc_info=True)
        self._set_current_jobs(list(jobs))
        self._rebuild_table()
        self._restore_selection(keep)
        self._update_total_cost()
        self._sync_edit_enabled(bool(jobs))
        self._order_dbg_bundles(jobs, tab_key=key)
        if log_text:
            self._log(log_text)
        self._push_edit_history({
            "action": str(kind or "bundle"),
            "tab": key,
            "tab_obj": self._config.tabs.get(key),
            "jobs": list(jobs),
            "bundle_before": dict(before),
            "bundle_after": dict(after),
            "order_before": order_before_ids,
            "order_after": order_after,
            "rows": list(self._selected_rows()),
        })
        return True

    def _apply_bundle_entry(self, entry: dict, invert: bool = False) -> bool:
        """撤销/反撤销一次捆绑或解绑：`bundle_id` 与**顺序**一起回退。

        为什么带顺序：不连续选区捆绑时要先聚块，那一步会改列表顺序；只回退 id 的话
        Ctrl+Z 之后顺序永远回不到原样（2026-12-02 实测）。老历史没有 order_* 快照，
        就只回退集合、顺序不动（与旧行为一致）。
        """
        key = str(entry.get("tab") or "")
        if not self._goto_tab(key):
            self._log(f"🧷 标签页 {key} 已经不见了，无法撤销")
            return False
        tab = self._config.tabs.get(key)
        if tab is None:
            return False
        snap = entry.get("bundle_before" if invert else "bundle_after") or {}
        jobs = list(getattr(tab, "jobs", []) or [])
        present = {id(j) for j in jobs}
        if not any(jid in present for jid in snap):
            self._log("🧷 这些文件已经不在列表里了，无法撤销")
            return False
        # ① 顺序：只有目标快照与当前清单**完全一一对应**时才重排（多一个少一个都会套错）
        target = [jid for jid in
                  (entry.get("order_before" if invert else "order_after") or [])
                  if jid in present]
        order_now = [id(j) for j in jobs]
        order_moved = 0
        if len(target) == len(jobs) and set(target) == present:
            _pos = {jid: i for i, jid in enumerate(target)}
            jobs.sort(key=lambda j: _pos[id(j)])
            order_moved = sum(1 for i, jid in enumerate([id(j) for j in jobs])
                              if order_now[i] != jid)
        # ② 集合成员关系
        touched = []
        detail = []
        for i, job in enumerate(jobs):
            if id(job) not in snap:
                continue
            bid = str(snap[id(job)] or "")
            old = self._bundle_bid(job)
            if old != bid:
                job.bundle_id = bid
                touched.append(id(job))
                detail.append(f"「{self._order_dbg_name(job)}」第{i + 1}行 "
                              f"{old or '无集合'}→{bid or '无集合'}")
        if not touched and not order_moved:
            return True
        self._set_jobs_of_tab(key, jobs)
        self._order_dbg(("集合撤销" if not invert else "集合反撤销")
                        + f" 标签页={key} 文件 {len(touched)}个 顺序回退 {order_moved}处")
        for line in detail:
            self._order_dbg("  " + line)
        self._order_dbg_bundles(jobs, tab_key=key)
        self._log(("↶ 已撤销" if not invert else "↶ 已反撤销")
                  + f"集合改动（{len(touched)} 个文件"
                  + (f"，顺序回退 {order_moved} 处" if order_moved else "")
                  + f"，标签页 {key}）")
        return True

    def _bundle_reason_for_partial(self, rows: list[int]) -> str:
        """选区只覆盖某个集合的一部分 ⇒ 拒绝移动（否则会把集合劈成两段）。"""
        jobs = self._get_current_jobs()
        picked = {self._bundle_bid(jobs[r]) for r in rows if 0 <= r < len(jobs)}
        picked.discard("")
        for bid in picked:
            members = {i for i, j in enumerate(jobs) if self._bundle_bid(j) == bid}
            if not members.issubset(set(int(r) for r in rows)):
                return "选中的文件只属于集合的一部分（要动就整块选，或先「解绑集合」）"
        return ""

    def _select_only_row(self, row: int) -> None:
        """把选区替换成「只选中这一行」。

        为什么不用 `self._table.selectRow()`：它走视图的选择命令，**右键时用户还按着
        Ctrl/Shift**（多选完没松手）的那一瞬，ClearAndSelect 会被当成「追加」⇒ 选区里混进
        旧的行，菜单就对着不是用户点的选区弹出来。直连 selectionModel 永远是「替换」，
        与按键状态无关（实测：按住修饰键时 selectRow 会把旧选区留下）。
        """
        model = self._table.model()
        sm = self._table.selectionModel()
        if model is None or sm is None:
            return
        sm.select(model.index(row, 0),
                  QItemSelectionModel.ClearAndSelect | QItemSelectionModel.Rows)

    def _on_table_context_menu(self, pos):
        """表格右键菜单（支持多选：Ctrl/Shift/拖框选中的多行一起操作）。"""
        self._build_table_context_menu(pos).exec(self._table.viewport().mapToGlobal(pos))

    def _build_table_context_menu(self, pos) -> QMenu:
        """构造表格右键菜单（**不弹出**，由调用方决定何时 exec）。

        拆出来是为了可验收：验收脚本要能直接检查菜单项文案与启用态，而 exec() 是模态阻塞的。
        """
        menu = QMenu(self)
        # 标签页已固定（订单锁定）：除只读/复制类操作外一律禁用（删除标签页走标签页管理器）
        frozen = self._is_current_tab_frozen()
        # 检查是否点击在有效行上
        item = self._table.itemAt(pos)
        clicked_row = item.row() if item is not None else -1
        # 多选保留：右键落在**已选中**的行上时保持整片选区；落在未选中行上才只选该行
        # （旧写法无条件 selectRow ⇒ 右键一下就把多选压成一行，批量操作永远只剩一个文件）
        if clicked_row >= 0 and clicked_row not in self._selected_rows():
            self._select_only_row(clicked_row)
        rows = self._selected_rows()
        if rows:
            n = len(rows)
            # ── 文件顺序（Phase 1，2026-12-01）：四种移动方式里的右键那一份 ──
            # 口径：冻结 / 打印中 / 排队中 / 云端单一律灰，并把「为什么」写进 tooltip
            # （灰着不给理由是最容易被追问的地方）。已经在最顶/最底的那两项也灰。
            _why = self._reorder_block_reason()
            _njobs = len(self._get_current_jobs())
            _first, _last = rows[0], rows[-1]
            _reorder = []

            def _add_move(text, tip):
                act = menu.addAction(text)
                act.setEnabled(not _why)
                act.setToolTip(_why or tip)
                _reorder.append(act)
                return act

            _up = _add_move("⬆ 上移 (Ctrl+↑)", "整块向上挪一个位置（选中不连续时先聚成一块）")
            _up.setEnabled(not _why and _first > 0)
            _up.triggered.connect(lambda checked=False: self._move_selected_block(-1))
            _down = _add_move("⬇ 下移 (Ctrl+↓)",
                              "整块向下挪一个位置（选中不连续时先聚成一块）")
            _down.setEnabled(not _why and _last < _njobs - 1)
            _down.triggered.connect(lambda checked=False: self._move_selected_block(1))
            _top = _add_move("⤒ 移到顶部", "把选中的文件整块挪到最前面（先打印）")
            _top.setEnabled(not _why and _first > 0)
            _top.triggered.connect(lambda checked=False: self._move_selected_to_edge("top"))
            _bottom = _add_move("⤓ 移到底部", "把选中的文件整块挪到最后面（最后打印）")
            _bottom.setEnabled(not _why and _last < _njobs - 1)
            _bottom.triggered.connect(lambda checked=False:
                                      self._move_selected_to_edge("bottom"))
            menu.addSeparator()
            # ── 集合（Phase 2，2026-12-01）──
            # 捆绑只在"选中 ≥2 个、都还没捆绑、本页可编辑"时亮；解绑只要选区里碰到集合就亮。
            _bundle_why = self._bundle_blockers(rows)
            _bundle_action = menu.addAction(
                f"🧷 捆绑成集合（{n} 个文件）" if n > 1 else "🧷 捆绑成集合")
            _bundle_action.setEnabled(not _bundle_why)
            _bundle_action.setToolTip(
                _bundle_why or "把这几个文件打成一捆：整块移动、整块打印（顺序不变）")
            _bundle_action.triggered.connect(lambda checked=False: self._bundle_selected())
            _jobs_sel = self._get_current_jobs()
            _sel_bids = {self._bundle_bid(_jobs_sel[r]) for r in rows if 0 <= r < len(_jobs_sel)}
            _sel_bids.discard("")
            _unbundle_action = menu.addAction("🔗 解绑集合")
            _unbundle_why = (self._reorder_block_reason() if _sel_bids
                             else "选中的文件不在任何集合里")
            _unbundle_action.setEnabled(not _unbundle_why)
            _unbundle_action.setToolTip(
                _unbundle_why or "把选区涉及的集合整体拆开（右键落在任意成员上都作用于整组）")
            _unbundle_action.triggered.connect(lambda checked=False: self._unbundle_selected())
            menu.addSeparator()
            # 移除选中（标签页已固定时禁用）
            remove_action = menu.addAction(
                f"🗑 移除选中（{n} 个文件）" if n > 1 else "🗑 移除选中")
            remove_action.setEnabled(not frozen)
            remove_action.triggered.connect(self._on_remove_selected)
            # 添加到新标签页（复制，原订单不动）：冻结标签页唯一的"把这几个文件再打一单"出口。
            # 菜单项**始终显示**，只在标签页已锁定（🔒 打印完成）时可用 —— 未锁定标签页里
            # 文件本来就能直接改/删，不需要复制出去（灰掉让用户知道这个功能存在、条件是什么）。
            move_action = menu.addAction(
                f"➕ 添加到新标签页（{n} 个文件）" if n > 1 else "➕ 添加到新标签页")
            move_action.setEnabled(frozen)
            move_action.setToolTip(
                "把选中的文件复制一份到新标签页重新处理\n"
                "（原标签页与已上报订单原样保留，不受影响）"
                if frozen else
                "灰色：仅对已锁定的标签页（🔒 打印完成）可用。\n"
                "当前标签页未锁定，文件可直接编辑/移除，无需复制到新标签页。")
            move_action.triggered.connect(
                lambda checked=False, rs=list(rows): self._add_rows_to_new_tab(rs))
            # 末尾空白页（2026-10-28）：只对"检测到末尾有空白页"的行出现 —— 默认不排，
            # 这里给批量入口（单个文件走编辑面板的勾选框）。
            _jobs_now = self._get_current_jobs()
            _blank_rows = [r for r in rows if r < len(_jobs_now)
                           and int(getattr(_jobs_now[r], "blank_tail", 0) or 0) > 0]
            _pending = [r for r in _blank_rows
                        if getattr(_jobs_now[r], "blank_undo_range", None) is None]
            _excluded = [r for r in _blank_rows
                         if getattr(_jobs_now[r], "blank_undo_range", None) is not None]
            if _pending or _excluded:
                menu.addSeparator()
            if _pending:
                _blk = menu.addAction(
                    f"⚠ 排除末尾空白页（{len(_pending)} 个文件）" if len(_pending) > 1
                    else "⚠ 排除末尾空白页")
                _blk.setEnabled(not frozen)
                _blk.setToolTip("把文件末尾那张空白页从本次打印里排掉，页数/费用同步重算")
                _blk.triggered.connect(
                    lambda checked=False, rs=list(_pending):
                    self._set_blank_tail_excluded(rs, True))
            if _excluded:
                _rst = menu.addAction(
                    f"↩ 恢复末尾空白页（{len(_excluded)} 个文件）" if len(_excluded) > 1
                    else "↩ 恢复末尾空白页")
                _rst.setEnabled(not frozen)
                _rst.triggered.connect(
                    lambda checked=False, rs=list(_excluded):
                    self._set_blank_tail_excluded(rs, False))
            # 重新转换（2026-11-02）：装完缺的字体后**强制**重转一遍并重查字体。
            # 为什么不能只靠"重新添加文件"：转换缓存与字体指纹都会命中，见 _force_reconvert_rows。
            reconvert_action = menu.addAction(
                f"🔄 重新转换（{n} 个文件，重新检测字体）" if n > 1
                else "🔄 重新转换（重新检测字体）")
            reconvert_action.setEnabled(not frozen)
            reconvert_action.setToolTip(
                "丢掉这份文件的转换缓存、重新枚举本机字体，再重转一遍 PDF\n"
                "（刚装上缺的字体时用它，⚠ 提示会按新的字体状态重判）"
                if not frozen else
                "灰色：已锁定的标签页是订单快照，重转会改页数与费用。\n"
                "要重打请用「➕ 添加到新标签页」。")
            reconvert_action.triggered.connect(
                lambda checked=False, rs=list(rows): self._force_reconvert_rows(rs))
            # 字体缺失详情（2026-11-15 用户需求）：名字要能一键复制（方便去搜下载），
            # 下载好的字体文件也要能直接装 —— 手动装字体是最容易出岔子的一步（UAC/HKCU）。
            _fh_rows = [r for r in rows if r < len(_jobs_now)
                        and (getattr(_jobs_now[r], "missing_fonts", None)
                             or getattr(_jobs_now[r], "nonembedded_fonts", None)
                             or getattr(_jobs_now[r], "bad_font_names", None))]
            font_help_action = menu.addAction(
                f"🖋 字体缺失详情（{len(_fh_rows)} 个文件）" if len(_fh_rows) > 1
                else "🖋 字体缺失详情…")
            font_help_action.setEnabled(bool(_fh_rows))
            if not _fh_rows:
                font_help_action.setToolTip(
                    "这些文件当前没有字体提示。\n"
                    "等行上出现 ⚠ 字体提示后，再用这里复制字体名 / 安装字体文件。")
            else:
                font_help_action.setToolTip(
                    "把缺的字体名整段复制（方便去网上搜下载），也能直接装 .ttf/.otf 文件\n"
                    "（装进当前用户，不需要管理员），装完在窗里点「已装好，重新检查」")
            font_help_action.triggered.connect(
                lambda checked=False, rs=list(_fh_rows): self._open_font_help(rs))
            menu.addSeparator()
            # 预览转换好的 PDF（2026-11-09 用户需求）：只读操作，锁定标签页也照常可用。
            # 灰度只用便宜判据（有缓存产物 / 原件就是 PDF / 页数已知 ⇒ 曾转换成功）；
            # 真正的缓存查找放到点击时 —— 那要算 MD5，不能在每次右键时对每行都做。
            _pv_rows = [r for r in rows if r < len(_jobs_now)
                        and self._preview_pdf_available(_jobs_now[r])]
            _pv_n = len(_pv_rows)
            preview_action = menu.addAction(
                f"👁 预览 PDF（{n} 个文件）" if n > 1 else "👁 预览 PDF")
            preview_action.setEnabled(_pv_n > 0)
            if _pv_n == 0:
                preview_action.setToolTip(
                    "灰色：这份文件还没有转换好的 PDF。\n"
                    "如果页数显示「?」，说明正在转换或转换失败 —— 等转换完成，"
                    "或用右键「🔄 重新转换」后再试。")
            elif _pv_n < n:
                preview_action.setToolTip(
                    f"用系统默认程序打开转换好的 PDF（选中的 {n} 个里 {_pv_n} 个已转换完成）。\n"
                    "其余的还在转换、或没有可用的 PDF；源文件不受影响")
            else:
                preview_action.setToolTip(
                    "用系统默认程序打开这份文件转换好的 PDF\n"
                    "（就是排好版式、真正要打印的那份；源文件不受影响）")
            preview_action.triggered.connect(
                lambda checked=False, rs=list(rows): self._preview_pdf_rows(rs))
            # 打开文件位置（只读，始终可用）
            anchor_row = clicked_row if clicked_row >= 0 else rows[0]
            name_item = self._table.item(anchor_row, self.COL_FILE)
            if name_item:
                fp = self._job_user_path(anchor_row, name_item.data(Qt.UserRole) or "")
                open_action = menu.addAction("📂 打开文件位置")
                open_action.setToolTip("在资源管理器中打开所在文件夹，并把这个文件选中")
                open_action.triggered.connect(lambda checked=False, p=fp:
                                              self._reveal_in_explorer(p))
                menu.addSeparator()

        # 粘贴（标签页已固定时禁用）
        paste_action = menu.addAction("📋 粘贴")
        paste_action.setEnabled(self._can_paste_files() and not frozen)
        paste_action.triggered.connect(self._on_paste_files)

        return menu

    def _preview_pdf_available(self, job: _GUI.PrintJob) -> bool:
        """这份任务此刻有没有可预览的 PDF（**便宜判据**，右键构造菜单时每行都要算）。

        ① 本会话已经转换好的 cached_pdf 还在；
        ② 原件本身就是 PDF（不需要转换）；
        ③ 页数已知（>0）⇒ 它成功转过一次；重启后 cached_pdf 是空的（不持久化），
           点击时再按缓存 key 把产物找回来（见 _preview_pdf_source）；
        ④ 源文件**可转换**（md/txt/csv/Office/图片…）但那三种都不成立 —— 2026-11-13
           用户现场：md 的页数云端永远分析不出来（页数分析只覆盖 pdf/doc/docx），
           所以第一次打印之前「预览 PDF」一直是灰的，看着就像"md 不支持预览"。
           现在点下去先现转一份（`_preview_queue_convert`），转完自动打开。
        """
        cached = getattr(job, "cached_pdf", "") or ""
        if cached and os.path.isfile(cached):
            return True
        src = getattr(job, "file_path", "") or ""
        if src and os.path.splitext(src)[1].lower() == ".pdf" and os.path.isfile(src):
            return True
        if int(getattr(job, "page_count", 0) or 0) > 0:
            return True
        # ④ 还没转换过，但这份源文件**可以**转换 ⇒ 允许点（点击时现转，见 _preview_pdf_rows）
        return self._preview_pdf_convertible(job)

    def _preview_pdf_convertible(self, job: _GUI.PrintJob) -> bool:
        """这份源文件能不能「现转一份 PDF」给我们看（转换器认得的扩展名 + 文件还在）。

        与 `_preview_pdf_available` 分开写：那个回答"现在就能打开吗"，这个回答"值得让用户
        等几秒吗"。扩展名一律问 `UniversalConverter.CONVERSION_MAP`，不另外维护白名单
        （多维护一份就会跟转换器漂移：能打却不能预览）。
        """
        src = getattr(job, "file_path", "") or ""
        if not src or not os.path.isfile(src):
            return False
        ext = os.path.splitext(src)[1].lower()
        if not ext:
            return False
        exts = getattr(self, "_preview_convertible_exts_cache", None)
        if exts is None:
            try:
                from converter import UniversalConverter
                # CONVERSION_MAP 是**实例**属性（__init__ 里 _init_conversion_map 才填）
                # —— 直接读类属性会拿到空表，判据就永远 False（这个坑当场踩过）。
                exts = frozenset(UniversalConverter().CONVERSION_MAP.keys())
            except Exception:  # noqa: BLE001
                _GUI.logger.debug("取转换器扩展名表失败", exc_info=True)
                exts = frozenset()
            self._preview_convertible_exts_cache = exts
        return ext in exts

    def _preview_pdf_source(self, job: _GUI.PrintJob) -> str:
        """返回这份任务「转换好的 PDF」的路径；没有就返回 ""。只读，不改 job 状态。

        重启后 cached_pdf 为空（不持久化），这里按与 _start_convert_worker **同一套**
        缓存 key（方向后缀 / 引擎后缀 / 表格版式）去 pdf_cache 里找回来 —— 否则
        「重启后想先看一眼再打印」永远是灰的。
        """
        cached = getattr(job, "cached_pdf", "") or ""
        if cached and os.path.isfile(cached):
            return cached
        src = getattr(job, "file_path", "") or ""
        if not src or not os.path.isfile(src):
            return ""
        ext = os.path.splitext(src)[1].lower()
        if ext == ".pdf":
            return src
        source_md5 = getattr(job, "source_md5", "") or ""
        if not source_md5:
            try:
                if self._cloud_client:
                    source_md5 = self._cloud_client._compute_md5_file(src)
                else:
                    import hashlib
                    m = hashlib.md5()
                    with open(src, "rb") as f:
                        for chunk in iter(lambda: f.read(65536), b""):
                            m.update(chunk)
                    source_md5 = m.hexdigest()
            except Exception:
                _GUI.logger.debug("预览 PDF：计算源文件 MD5 失败 %s", src, exc_info=True)
                return ""
        if not source_md5:
            return ""
        try:
            import paths as _paths
            image_orientation = getattr(job, "image_orientation", "auto") or "auto"
            if ext in (".xls", ".xlsx", ".et"):
                import xlsx_printer as _xp
                _print_options = _GUI.resolve_xlsx_print_options(
                    self._config.default_task_options,
                    getattr(job, "xlsx_options", {}) or {})
                return (_xp.find_cached_pdf(source_md5, image_orientation,
                                            cache_dir=_paths.pdf_cache_dir(),
                                            print_options=_print_options) or "")
            if ext in (".ppt", ".pptx", ".dps"):
                import ppt_printer as _pp
                _ppt_options = _GUI.resolve_ppt_print_options(
                    self._config.default_task_options,
                    getattr(job, "ppt_options", {}) or {})
                return (_pp.find_cached_pdf(source_md5, image_orientation,
                                            cache_dir=_paths.pdf_cache_dir(),
                                            print_options=_ppt_options,
                                            engine=self._resolve_engine(job)) or "")
            _cache_engine = _GUI.cache_engine_for(src, self._resolve_engine(job),
                                             self._effective_md_engine(job))
            path = os.path.join(_paths.pdf_cache_dir(),
                                _GUI.pdf_cache_key(source_md5, image_orientation,
                                              _cache_engine) + ".pdf")
            return path if os.path.isfile(path) else ""
        except Exception:
            _GUI.logger.debug("预览 PDF：查找转换产物失败 %s", src, exc_info=True)
            return ""

    def _preview_pdf_rows(self, rows) -> int:
        """右键「预览 PDF」：用系统默认程序打开这些行转换好的 PDF，返回实际打开的文件数。

        打不开的（还在转换 / 转换失败 / 缓存被清理）不弹窗打断批量操作，只记一行日志；
        一个都没打开时才弹提示说清下一步。同一份 PDF 只开一个窗口（多行可能同源）。
        """
        jobs = self._get_current_jobs()
        rows = sorted({r for r in (rows or [])
                       if isinstance(r, int) and 0 <= r < len(jobs)})
        opened = 0
        missing: list[str] = []
        queued: list[str] = []
        seen_paths: set[str] = set()
        for row in rows:
            job = jobs[row]
            src = getattr(job, "file_path", "") or ""
            name = (getattr(job, "display_name", "") or os.path.basename(src) or "?")
            path = self._preview_pdf_source(job)
            if not path:
                # 2026-11-13：页数未知（md/txt/csv 这类云端不分析页数的）以前一律当"没有
                # 产物"，现场表现就是「md 不支持预览 PDF」。可转换的源文件现在现转一份。
                if self._preview_queue_convert(row, job, name):
                    queued.append(name)
                else:
                    missing.append(name)
                continue
            key = os.path.normcase(os.path.abspath(path))
            if key in seen_paths:      # 同一份 PDF（多行内容相同）只开一个窗口
                opened += 1
                continue
            seen_paths.add(key)
            try:
                os.startfile(path)
                opened += 1
            except Exception as e:
                _GUI.logger.debug("预览 PDF：打开失败 %s", path, exc_info=True)
                self._log(f"⚠ 预览 PDF 失败：{name}（{e}）")
                missing.append(name)
        if opened:
            msg = f"👁 预览 PDF：已用默认程序打开 {opened} 个"
            if missing:
                msg += f"；{len(missing)} 个没有可用的 PDF"
            if queued:
                msg += f"；{len(queued)} 个正在转换"
            self._log(msg)
        elif queued:
            pass
        elif missing:
            _GUI.QMessageBox.information(
                self, "预览 PDF",
                "还没有可预览的转换产物：\n"
                + "、".join(missing[:5]) + ("…" if len(missing) > 5 else "")
                + "\n\n如果页数显示「?」，说明 PDF 正在转换或转换失败；\n"
                  "等转换完成后再试，或用右键「🔄 重新转换」。")
        return opened

    def _preview_queue_convert(self, row: int, job: _GUI.PrintJob, name: str) -> bool:
        """「预览 PDF」发现还没有产物时，现转一份；转完自动用默认程序打开。

        走的是**和打印同一条**转换链路（`_start_convert_worker` ⇒ ConvertWorker ⇒ 沙箱），
        不另写一套 —— 否则预览看到的版式可能和真正打出来的不是同一份。返回 True = 已排队。
        """
        if not self._preview_pdf_convertible(job):
            return False
        src = getattr(job, "file_path", "") or ""
        key = os.path.normcase(os.path.abspath(src))
        pending = getattr(self, "_preview_convert_pending", None)
        if pending is None:
            pending = {}
            self._preview_convert_pending = pending
        pending[key] = name
        try:
            before = len(self._convert_workers)
            _from_cloud = _GUI.job_is_from_cloud(job)
            self._start_convert_worker(
                row, src, self._resolve_engine(job), tab_key=self._current_tab,
                from_cloud=_from_cloud,
                allow_cloud_com=bool(_from_cloud and self._cloud_com_allowed(job)))
            if len(self._convert_workers) > before:
                # 额外挂一个槽：转完直接打开（不动 _on_convert_finished 的既有语义）
                self._convert_workers[-1].finished.connect(self._preview_convert_finished)
        except Exception as e:  # noqa: BLE001
            pending.pop(key, None)
            _GUI.logger.debug("预览 PDF：发起转换失败 %s", src, exc_info=True)
            self._log(f"⚠ 预览 PDF：转换没能启动（{name}）：{e}")
            return False
        # 每条都留一行：用户点了「预览 PDF」却几秒没动静时，日志里得能看出"它在转"，
        # 而不是像旧版那样只弹一句"还没有可预览的转换产物"。
        self._log(f"⏳ 正在转换用于预览的 PDF：{name}（转好会自动打开）")
        return True

    def _preview_convert_finished(self, row: int, file_path: str, cached_pdf: str,
                                  page_count: int, orientation: str) -> None:
        """现转的预览产物好了（由 `_preview_queue_convert` 挂上来的额外槽）。"""
        pending = getattr(self, "_preview_convert_pending", None)
        if not pending:
            return
        key = os.path.normcase(os.path.abspath(file_path or ""))
        name = pending.pop(key, "")
        if not name:
            return
        if not cached_pdf or not os.path.isfile(cached_pdf):
            self._log(f"⚠ 预览 PDF 转换失败：{name}")
            return
        try:
            os.startfile(cached_pdf)
            self._log(f"👁 预览 PDF：已用默认程序打开 {name}")
        except Exception as e:  # noqa: BLE001
            _GUI.logger.debug("预览 PDF：打开失败 %s", cached_pdf, exc_info=True)
            self._log(f"⚠ 预览 PDF 失败：{name}（{e}）")

    def _add_rows_to_new_tab(self, rows) -> str | None:
        """把选中行**复制**到新标签页并切换过去（原标签页原样不动）。

        为什么需要（2026-10 现场「订单打印出错」的补救路径）：标签页打印完成后即冻结
        （🔒），文件既不能改也不能移除 —— 但现场经常要「把其中某个文件单独再打一单」。
        冻结标签页是已完成订单的账目快照（已回报后端、参与收支清算），只能读不能改，
        所以这里做**复制**：新标签页拿到一份彼此独立的 job。

        · 参数照抄：份数 / 单双面 / 双面翻转方向 / 页码范围 / 引擎 / DPI / 图片方向 / 页数 /
          引擎缓存 PDF（有缓存则新标签页可秒打，不必重新转换）；
        · 订单身份清零：task_id / order_id / order_number / sent / remark 全部重置
          → 新标签页是一张**全新的本地订单**，打印时重新取号、重新计费；
        · 文件不复制：两个标签页共用同一份暂存副本，引用计数（_staged_reference_paths）
          保证只要还有一个标签页引用它，副本就不会被清扫掉。

        返回新标签页 key；没有可用文件（全被跳过）时返回 None。
        """
        jobs = self._get_current_jobs()
        rows = sorted({r for r in rows if isinstance(r, int) and 0 <= r < len(jobs)})
        if not rows:
            return None
        src_key = self._current_tab
        new_jobs: list[_GUI.PrintJob] = []
        skipped: list[str] = []
        for row in rows:
            job = jobs[row]
            # 文件兜底：暂存副本被外部删掉时按原件重建（与打印前兜底同一手段）
            file_path = job.file_path or ""
            if not (file_path and os.path.isfile(file_path)):
                src = getattr(job, 'source_path', '') or ""
                rebuilt = _GUI.staging.stage_file(src) if src and os.path.isfile(src) else ""
                if rebuilt and os.path.isfile(rebuilt):
                    file_path = rebuilt
                else:
                    skipped.append(job.display_name or os.path.basename(job.file_path or "?"))
                    continue
            cached = getattr(job, 'cached_pdf', '') or ""
            new_jobs.append(_GUI.PrintJob(
                file_path=file_path,
                copies=job.copies,
                duplex=job.duplex,
                duplex_mode=job.duplex_mode,
                page_range=job.page_range,
                page_count=job.page_count,
                # 「封面单独打印」是**页参数**（和 page_range 一样只对这份文件成立），
                # 复制到新标签页必须带走：否则新单会把封面和正文配到一张纸上。
                simplex_enabled=bool(getattr(job, 'simplex_enabled', False)),
                simplex_pages=getattr(job, 'simplex_pages', '') or "",
                orientation=job.orientation,
                engine=job.engine,
                md_engine=_GUI.normalize_md_engine(getattr(job, "md_engine", ""), allow_empty=True),
                color_mode=_GUI.normalize_color_mode(getattr(job, "color_mode", "grayscale")),
                collate=bool(getattr(job, "collate", True)),
                pages_per_sheet=_GUI.normalize_pages_per_sheet(getattr(job, "pages_per_sheet", 1)),
                cached_pdf=cached if (cached and os.path.isfile(cached)) else "",
                dpi=getattr(job, 'dpi', 0),
                image_orientation=getattr(job, 'image_orientation', 'auto'),
                source_md5=getattr(job, 'source_md5', ''),
                source_path=getattr(job, 'source_path', ''),
                display_name=job.display_name,
                # ── 检测结果照抄（同一个文件，结论不会变；页数未知的下面会重测）──
                # 2026-11-01 现场 bug：以前这几项没传 ⇒ 复制到新标签页后末尾空白页的
                # ⚠ 消失、右侧「排除末尾空白页（N 页）」灰掉，而 page_range（如 1-5）
                # 照抄 —— 于是末尾空白页会被**悄悄打出来**，操作员完全看不出来。
                blank_tail=int(getattr(job, 'blank_tail', 0) or 0),
                blank_undo_range=getattr(job, 'blank_undo_range', None),
                # 人工否决「默认排除末尾空白页」也照抄 —— 否则复制一页就把它又排上了
                blank_tail_optout=bool(getattr(job, 'blank_tail_optout', False)),
                missing_fonts=list(getattr(job, 'missing_fonts', []) or []),
                nonembedded_fonts=list(getattr(job, 'nonembedded_fonts', []) or []),
                bad_font_names=list(getattr(job, 'bad_font_names', []) or []),
                font_checked=bool(getattr(job, 'font_checked', False)),
                # 字体指纹照抄：换了系统字体后指纹对不上会自动重查（见 font_check.py）
                font_fp=getattr(job, 'font_fp', ''),
                # 集合身份先照抄（下面拿到新标签页 key 后立刻换成新 id；照抄这一步只是
                # 让 `new_ids_for_copy` 知道"这份文件原本属于哪个集合"）
                bundle_id=str(getattr(job, 'bundle_id', '') or ''),
                # ── 订单身份清零：新标签页 = 新订单（绝不继承旧单的号/云端 ID/完成标记）──
                task_id=0,
                order_id=0,
                order_number="",
                remark="",
                sent=False,
                # 内容来源**不清零**：订单号可以清零，云端来源不能洗白。
                from_cloud=_GUI.job_is_from_cloud(job),
                uploader_is_admin=bool(getattr(job, "uploader_is_admin", False)),
            ))
        if not new_jobs:
            self._log(f"⚠ 选中的 {len(rows)} 个文件都已丢失（暂存副本与原件都不在），未创建新标签页")
            return None

        # 页数未知的 PDF（后端对云端 Word 返回 0 的常见情况）→ 复制时补一次，别让新标签页
        # 顶着「页数 ?」进打印（计费/预览都按 0 页算）。非 PDF 交给下面的预转换线程补。
        for job in new_jobs:
            if job.page_count > 0 or not job.file_path:
                continue
            if os.path.splitext(job.file_path)[1].lower() != ".pdf":
                continue
            try:
                info = _GUI.get_pdf_info(job.file_path)
                job.page_count = info.get("page_count", 0)
                job.orientation = info.get("orientation", "") or job.orientation
            except Exception as e:
                _GUI.logger.debug(f"复制到新标签页时读取 PDF 页数失败: {e}")

        # 末尾空白页：在这个文件上**重新检测一次**（不继承旧结果）。
        # 2026-11-01 现场 bug 的第二半：新标签页只要没跑检测就必然没有 ⚠。
        # 重测而不是纯照抄，是因为旧标签页可能是修复前建的（blank_tail 记错了），
        # 而 one-page 栅格化最多 8 页、几毫秒的事，宁可以这次的结果为准。
        # ⚠ 只写 blank_tail（文件事实）；真正的排除统一由 `_auto_exclude_blank_tail`
        # 按当前的「默认排除末尾空白页」开关落地（2026-11-13，默认开启）；
        # 操作员手动恢复过的单会带 blank_tail_optout，复制后也不会被重排。
        for job in new_jobs:
            path = getattr(job, 'file_path', '') or ''
            if not path or os.path.splitext(path)[1].lower() != ".pdf":
                continue
            if job.page_count <= 0:
                continue        # 连页数都不知道，检测没有意义（blank_tail 只用于末尾 N 页）
            try:
                tail = int(self._detect_blank_tail(path) or 0)
            except Exception as e:
                _GUI.logger.debug(f"复制到新标签页时重测末尾空白页失败: {e}")
                tail = int(getattr(job, 'blank_tail', 0) or 0)
            job.blank_tail = max(0, min(tail, job.page_count))
            if job.blank_tail <= 0:
                # 没检出空白页 ⇒ 没有"已排除"可言（别留一个点了没反应的恢复态）
                job.blank_undo_range = None
            # 默认开启时复制出来的新单也要真排（2026-11-13）；已排过的/人工否决过的
            # 由 _auto_exclude_blank_tail 自己跳过，不会重复裁。
            self._auto_exclude_blank_tail(job)

        new_key = self._next_tab_key()
        # ── 集合（2026-12-01 Phase 2）：复制到新页要给**新集合 id** ──
        # 复用旧 id 会让两页共用一个集合身份：一页解绑/删成员，另一页的集合跟着散（而且
        # `tab_bundles.json` 里同一个 id 挂在两个标签页下，启动恢复时会互相认领）。
        try:
            if any(self._bundle_bid(j) for j in new_jobs):
                _map = _GUI.tab_bundles.new_ids_for_copy(self._bundles, new_key, new_jobs)
                for job in new_jobs:
                    _bid = self._bundle_bid(job)
                    if _bid:
                        job.bundle_id = _map.get(_bid, "")
        except Exception as e:
            _GUI.logger.warning(f"复制到新标签页时重建集合 id 失败（按无集合处理）: {e}")
            for job in new_jobs:
                job.bundle_id = ""
        new_tab = self._make_new_tab()
        new_tab.jobs = new_jobs
        self._config.tabs[new_key] = new_tab

        # 首次添加时间（2026-11-16 用户现场）：这条路不经过"添加文件"那个入口
        # （_on_files_added 的 rows_before == 0 分支），所以工具条上的「首次添加」一直停在
        # 占位符「—」—— 用户看到的就是"这一页明明有文件，时间却不知道"。
        # 文件是**刚刚**复制进来的 ⇒ 首次添加 = 此刻；绝不继承源标签页的 first_added_at
        # （那属于上一张单的开始时刻，会让这一单看起来早了几小时）。
        self._mark_tab_first_added(new_key)

        # 换标签页 = 撤回备份属于旧标签页（与 _switch_tab 同一口径）
        self._cancel_undo_if_active()
        self._current_tab = new_key
        self._config.active_tab = new_key
        self._save_config()
        self._rebuild_table()
        self._refresh_tab_display()
        self._sync_edit_enabled(False)

        # 非 PDF 文件补一次预转换：命中 PDF 缓存则只是把缓存路径/页数接回来
        # （cached_pdf 不写进配置，重启后为空；这一步保证新标签页也能走缓存打印）
        for i, job in enumerate(new_jobs):
            ext = os.path.splitext(job.file_path)[1].lower()
            if ext != ".pdf" and not job.cached_pdf:
                _j_cloud = _GUI.job_is_from_cloud(job)
                self._start_convert_worker(
                    i, job.file_path, job.engine, tab_key=new_key,
                    from_cloud=_j_cloud,
                    allow_cloud_com=bool(_j_cloud and self._cloud_com_allowed(job)))

        msg = (f"➕ 已把 {len(new_jobs)} 个文件复制到新标签页 {new_key}"
               f"（原标签页 {src_key} 不变，新标签页打印时重新计费）")
        if skipped:
            msg += f"；{len(skipped)} 个文件已丢失被跳过：{'、'.join(skipped[:3])}"
        self._log(msg)
        return new_key


    # ──────── 暂存副本（工作副本）引用与清理 ────────
    # 添加文件时每个原件都会复制一份到 %APPDATA%\HN打印工具\file_cache（staging.py），
    # 云端任务的下载文件也落在这里（cloud_<task_id>\），只要还有任务引用副本就不能删；
    # 任务被移除/清空/打印完成后由下面两个方法回收。

    def _cloud_kept_paths(self) -> list[str]:
        """尚未变成列表任务、但仍需要文件的云端任务路径（下载中/待确认/预约待打印）。

        云端文件下载完成到用户点「接受」之间不挂在任何 job 上，如果这段时间触发清理
        （用户移除任务/清空列表/退出）就会把刚下好的文件删掉 → 接受后打印报文件不存在。
        这里把这些「半路任务」的文件路径一并算作引用。"""
        paths: list[str] = []
        for task in (getattr(self, '_cloud_tasks', None) or {}).values():
            p = getattr(task, 'local_path', '') or ''
            if p:
                paths.append(p)
        client = getattr(self, '_cloud_client', None)
        if client is not None:
            try:
                for task in client.get_pending_tasks():
                    p = getattr(task, 'local_path', '') or ''
                    if p:
                        paths.append(p)
            except Exception:
                pass
        # 预约单状态机：ready/pending 里的任务可能已从 _cloud_tasks 摘除，文件仍要用
        for entry in (getattr(self, '_scheduled_orders', None) or {}).values():
            if not isinstance(entry, dict):
                continue
            for key in ("ready", "pending"):
                for task in (entry.get(key) or {}).values():
                    p = getattr(task, 'local_path', '') or ''
                    if p:
                        paths.append(p)
        return paths

    def _staged_reference_paths(self) -> set[str]:
        """收集仍被引用的暂存副本路径：全部标签页任务 + 撤回备份 + 打印批次 + 未落地的云端任务
        + 撤销/反撤销历史（5 分钟内删掉的文件要能原地放回来）。"""
        refs: list[str] = []
        # 顺手把过期的撤销历史丢掉 —— 过期条目里的文件就可以被清扫了
        try:
            self._prune_edit_history()
        except Exception:
            pass
        for tab in self._config.tabs.values():
            for job in (tab.jobs or []):
                if getattr(job, 'file_path', ''):
                    refs.append(job.file_path)
        for jobs in self._cleared_jobs_backup.values():
            for job in (jobs or []):
                if getattr(job, 'file_path', ''):
                    refs.append(job.file_path)
        for stack in (getattr(self, '_edit_undo_stack', None),
                      getattr(self, '_edit_redo_stack', None)):
            for entry in (stack or []):
                for job in (entry.get("jobs") or []):
                    if getattr(job, 'file_path', ''):
                        refs.append(job.file_path)
        for job in (getattr(self, '_flat_jobs', None) or []):
            if getattr(job, 'file_path', ''):
                refs.append(job.file_path)
        # 打印队列里还没开打的批次（2026-11-23）：它们的副本必须活到真正开打那一刻，
        # 否则清扫/保留期扫描会把「排在队里的活」的文件删掉。
        for item in (getattr(self, '_print_queue', None) or []):
            for job in (item.get("jobs") or []):
                if getattr(job, 'file_path', ''):
                    refs.append(job.file_path)
        worker = getattr(self, '_worker', None)
        for job in (getattr(worker, '_jobs', None) or []):
            if getattr(job, 'file_path', ''):
                refs.append(job.file_path)
        refs.extend(self._cloud_kept_paths())
        out = set()
        for p in refs:
            try:
                out.add(os.path.normcase(os.path.abspath(p)))
            except (OSError, ValueError):
                continue
        return out

    def _adopt_legacy_cloud_files(self) -> int:
        """把旧版本遗留在 %TEMP%\\hn_cloud_* 的云端任务文件收进暂存目录。

        旧版下载到系统临时目录：临时目录被清理、或旧版「启动清理 24h 以上 hn_cloud_*」
        都会删掉仍在列表里的任务文件 → 打印报文件不存在。升级后首次启动把这些文件复制
        一份到暂存目录并改指副本（必须早于 CloudClient.start() 的旧临时文件清理）。"""
        adopted = 0
        try:
            temp_root = os.path.normcase(os.path.abspath(tempfile.gettempdir()))
        except Exception:
            return 0
        for tab in self._config.tabs.values():
            for job in (tab.jobs or []):
                fp = getattr(job, 'file_path', '') or ''
                if not fp or _GUI.staging.is_staged(fp):
                    continue
                try:
                    norm = os.path.normcase(os.path.abspath(fp))
                except (OSError, ValueError):
                    continue
                if not norm.startswith(temp_root + os.sep):
                    continue
                if not os.path.basename(fp).startswith("hn_cloud_"):
                    continue
                if not os.path.isfile(fp):
                    continue
                new_path = _GUI.staging.stage_file(fp)
                if new_path and new_path != fp and os.path.isfile(new_path):
                    job.file_path = new_path
                    adopted += 1
        if adopted:
            try:
                self._save_config(sync_ui=False)
            except Exception as e:
                _GUI.logger.warning(f"接管旧版云端临时文件后保存配置失败: {e}")
            self._file_logger.info("已接管 %d 个旧版云端临时文件到暂存目录", adopted)
        return adopted

    def _sweep_staged_files(self, reason: str = "", min_age_seconds: float = 0.0) -> int:
        """清理不再被任何任务引用的暂存副本，返回删除数量。"""
        try:
            removed = _GUI.staging.sweep(self._staged_reference_paths(),
                                    min_age_seconds=min_age_seconds)
        except Exception as e:
            _GUI.logger.warning(f"清理暂存副本失败: {e}")
            return 0
        if removed:
            self._log(f"🧹 已清理 {removed} 个暂存文件副本" + (f"（{reason}）" if reason else ""))
        return removed

    def _on_undo_expired(self):
        """撤回超时 → 确认清空，通知后端放弃被清空的云端任务。"""
        jobs = self._cleared_jobs_backup.pop(self._current_tab, [])
        # 清空已确认：暂存的时间戳作废（下一单重新计时，不沿用这单的创建时间）
        self._cleared_times_backup.pop(self._current_tab, None)
        self._abandon_jobs(jobs)
        self._restore_clear_button()
        if jobs:
            # 撤回窗口已过 = 清空确认 → 这些任务的暂存副本可以回收
            self._sweep_staged_files("清空已确认")

    def _restore_clear_button(self):
        """恢复清空按钮正常样式。"""
        self._btn_clear.setText("清空列表")
        self._btn_clear.setStyleSheet("")
        self._btn_clear.setObjectName("")
        self._btn_clear.style().unpolish(self._btn_clear)
        self._btn_clear.style().polish(self._btn_clear)
        if hasattr(self, "_refresh_ui_icons"):
            self._refresh_ui_icons()

    def _cancel_undo_if_active(self):
        """新增任务时取消撤回状态 → 确认清空，通知后端放弃被清空的云端任务。"""
        if self._clear_undo_timer.isActive():
            self._clear_undo_timer.stop()
        jobs = self._cleared_jobs_backup.pop(self._current_tab, [])
        # 撤回已取消（用户直接加了新文件）= 清空确认，暂存时间戳同样作废
        self._cleared_times_backup.pop(self._current_tab, None)
        self._abandon_jobs(jobs)
        self._restore_clear_button()
        if jobs:
            # 撤回已取消 = 清空确认 → 回收这些任务的暂存副本
            self._sweep_staged_files("清空已确认")

    # ──────── 撤销 / 反撤销（Ctrl+Z / Ctrl+Y，2026-11-18 用户需求）────────
    # 只记「添加文件」「删除文件」两种结构变化：改份数/页码/双面这些是字段级实时编辑，
    # 各自有回退逻辑，再套一层撤销栈只会让 Ctrl+Z 变得不可预料。
    # 只允许撤销 5 分钟内的修改（`EDIT_UNDO_TIMEOUT`）：更早的操作多半已经开打/离开工位，
    # 让人按一次 Ctrl+Z 把半小时前的文件清单改回去，比不能撤销更危险。
    EDIT_UNDO_TIMEOUT = 300.0
    EDIT_UNDO_LIMIT = 60

    def _prune_edit_history(self) -> None:
        """把超过 5 分钟的历史丢掉（撤销与反撤销都按这个窗口作废）。"""
        cutoff = time.time() - float(self.EDIT_UNDO_TIMEOUT)
        for stack in (self._edit_undo_stack, self._edit_redo_stack):
            stack[:] = [e for e in stack if float(e.get("ts") or 0.0) >= cutoff]

    def _push_edit_history(self, entry: dict) -> None:
        """记一条可撤销的结构变化。新操作 ⇒ 反撤销栈作废（与文本编辑器的口径一致）。"""
        try:
            self._prune_edit_history()
            entry["ts"] = time.time()
            self._edit_undo_stack.append(entry)
            if len(self._edit_undo_stack) > self.EDIT_UNDO_LIMIT:
                del self._edit_undo_stack[:-self.EDIT_UNDO_LIMIT]
            self._edit_redo_stack.clear()
        except Exception as e:              # 记账失败绝不能影响加文件/删文件本身
            _GUI.logger.warning(f"记录撤销历史失败: {e}")

    def _forget_edit_history(self, tab_key: str = "") -> None:
        """丢掉某标签页的历史（清空列表、关闭标签页这类「整页状态重置」之后用）。"""
        key = str(tab_key or self._current_tab)
        for stack in (self._edit_undo_stack, self._edit_redo_stack):
            stack[:] = [e for e in stack if str(e.get("tab") or "") != key]

    def _edit_entry_block_reason(self, entry: dict, action: str = "") -> str:
        """这条历史按 `action`（add/remove/order）现在还能不能应用；返回空串 = 可以。"""
        action = action or str(entry.get("action") or "")
        key = str(entry.get("tab") or "")
        tab = self._config.tabs.get(key)
        if tab is None:
            return f"标签页 {key} 已被关闭"
        if entry.get("tab_obj") is not None and entry.get("tab_obj") is not tab:
            # 标签页被删过又重编号（1→2），旧条目对不上具体那个页面了
            return "标签页已经重建，旧历史对不上了"
        if bool(getattr(tab, "frozen", False)):
            return f"标签页 {key} 已锁定（已提交打印）"
        jobs = list(getattr(tab, "jobs", []) or [])
        targets = list(entry.get("jobs") or [])
        for job in targets:
            if bool(getattr(job, "sent", False)):
                return "有文件已经打印/提交，不能撤销"
        present = [any(j is job for j in jobs) for job in targets]
        if action == "order":
            # 排序撤销只换顺序、不增删对象：任何一个文件已经不在列表里就说明中间被删过，
            # 旧快照对不上现在的清单（硬套回去会凭空多出/少掉文件）。
            if not all(present):
                return "有文件已经不在列表里了"
            return ""
        if action in ("bundle", "unbundle"):
            # 捆绑/解绑同样只改 `bundle_id`、不增删对象
            if not all(present):
                return "有文件已经不在列表里了"
            return ""
        if action == "remove" and not all(present):
            return "有文件已经不在列表里了"
        if action == "add" and all(present):
            return "这些文件已经在列表里了"
        return ""

    def _apply_edit_entry(self, entry: dict, invert: bool = False) -> bool:
        """应用一条历史（`invert=True` = 撤销时执行它的相反动作）。"""
        action = str(entry.get("action") or "")
        if action == "order":
            return self._apply_order_entry(entry, invert)
        if action in ("bundle", "unbundle"):
            return self._apply_bundle_entry(entry, invert)
        if invert:
            action = "remove" if action == "add" else "add"
        reason = self._edit_entry_block_reason(entry, action)
        if reason:
            verb = "撤销" if invert else "反撤销"
            self._log(f"↶ 不能{verb}：{reason}")
            return False
        key = str(entry.get("tab") or "")
        if not self._goto_tab(key):
            self._log(f"↶ 标签页 {key} 已经不见了，无法撤销")
            return False
        tab = self._config.tabs.get(key)
        if tab is None:
            return False
        jobs_now = list(getattr(tab, "jobs", []) or [])
        if action == "remove":
            targets = list(entry.get("jobs") or [])
            kept = [j for j in jobs_now if not any(j is t for t in targets)]
            if len(kept) == len(jobs_now):
                self._log("↶ 这些文件已经不在列表里了，无法撤销")
                return False
            for job in targets:
                try:
                    # 云端/预留订单要报「放弃」：撤销一次添加 = 这一单不打了，
                    # 不报的话顾客那头一直挂在"打印中"（与手动移除同一套动作）。
                    if not getattr(job, "sent", False):
                        self._abandon_cloud_job(job)
                except Exception as e:
                    _GUI.logger.warning(f"撤销添加时放弃订单失败: {e}", exc_info=True)
                try:
                    self._cancel_convert_worker_for_path(job.file_path)
                except Exception:
                    pass
            self._set_jobs_of_tab(key, kept)
            # 撤销「添加」后暂存副本先留着（反撤销要把它放回来），过期由清扫按年龄回收
            self._sweep_staged_files("撤销添加", min_age_seconds=self.EDIT_UNDO_TIMEOUT + 30)
            self._log(f"↶ 已撤销添加 {len(targets)} 个文件（标签页 {key}）")
            return True
        if action == "add":
            targets = [j for j in (entry.get("jobs") or [])
                       if not any(j is k for k in jobs_now)]
            if not targets:
                self._log("↶ 这些文件已经在列表里了")
                return False
            rows = list(entry.get("rows") or [])
            pairs = sorted(zip(rows, targets), key=lambda p: int(p[0] or 0))
            jobs = list(jobs_now)
            for row, job in pairs:
                pos = max(0, min(int(row or 0), len(jobs)))
                jobs.insert(pos, job)
            self._set_jobs_of_tab(key, jobs)
            times = entry.get("times")
            if times:
                cur = self._config.tabs.get(key)
                if cur is not None and not (getattr(cur, "created_at", "")
                                            or getattr(cur, "started_at", "")
                                            or getattr(cur, "first_added_at", "")):
                    # 删光时订单时间被作废过 ⇒ 撤销把同一单的时间还回去
                    cur.created_at = str(times[0] or "")
                    cur.started_at = str(times[1] or "")
                    cur.first_added_at = str(times[2] or "")
                    self._save_config()
            self._log(f"↶ 已撤销删除 {len(targets)} 个文件（标签页 {key}）")
            return True
        return False

    def _apply_order_entry(self, entry: dict, invert: bool) -> bool:
        """撤销 / 反撤销一次排序（快照是 `id(job)` 序列，对象本身不变）。"""
        reason = self._edit_entry_block_reason(entry, "order")
        if reason:
            self._log(f"↶ 不能{'撤销' if invert else '反撤销'}：{reason}")
            return False
        key = str(entry.get("tab") or "")
        if not self._goto_tab(key):
            self._log(f"↶ 标签页 {key} 已经不见了，无法撤销")
            return False
        tab = self._config.tabs.get(key)
        if tab is None:
            return False
        snap = list(entry.get("order_before" if invert else "order_after") or [])
        jobs_now = list(getattr(tab, "jobs", []) or [])
        by_id = {id(j): j for j in jobs_now}
        if len(snap) != len(jobs_now) or any(i not in by_id for i in snap):
            self._log("↶ 文件列表已经变了，不能撤销这次排序")
            return False
        self._apply_job_order([by_id[i] for i in snap], record=False,
                              source=("撤销排序" if invert else "反撤销排序"))
        self._log(f"↶ 已{'撤销' if invert else '反撤销'}排序（标签页 {key}）")
        return True

    def _set_jobs_of_tab(self, key: str, jobs: list) -> None:
        """把任务列表写回指定标签页并刷新界面（撤销/反撤销专用入口）。"""
        tab = self._config.tabs.get(key)
        if tab is None:
            return
        if key == self._current_tab:
            # 走既有入口：含「两页别共享同一份 list」守卫 + _save_config()
            self._set_current_jobs(list(jobs))
        else:
            tab.jobs = list(jobs)
            self._save_config()
        if not jobs:
            self._reset_tab_order_times(key)
        if key == self._current_tab:
            self._rebuild_table()
            self._update_total_cost()
            self._refresh_tab_display()
            self._sync_edit_enabled(False)

    def _on_shortcut_undo(self):
        """Ctrl+Z：撤销最近一次「添加文件 / 删除文件 / 移动顺序」（只认 5 分钟内）。"""
        focused = _GUI.QApplication.focusWidget()
        if isinstance(focused, (QLineEdit, QTextEdit, QPlainTextEdit)):
            return                      # 输入框里 Ctrl+Z 是文本撤销，别抢
        try:
            self._prune_edit_history()
            if not self._edit_undo_stack:
                self._log("↶ 没有可撤销的操作（只记录 5 分钟内的添加/删除/排序/捆绑）")
                return
            entry = self._edit_undo_stack.pop()
            if not self._apply_edit_entry(entry, invert=True):
                return
            self._edit_redo_stack.append(entry)
        except Exception as e:
            _GUI.logger.exception("撤销失败")
            self._log(f"↶ 撤销失败：{e}")

    def _on_shortcut_redo(self):
        """Ctrl+Y：反撤销（恢复刚才被撤销的添加 / 删除 / 排序）。"""
        focused = _GUI.QApplication.focusWidget()
        if isinstance(focused, (QLineEdit, QTextEdit, QPlainTextEdit)):
            return
        try:
            self._prune_edit_history()
            if not self._edit_redo_stack:
                self._log("↷ 没有可反撤销的操作（只记录 5 分钟内的添加/删除/排序/捆绑）")
                return
            entry = self._edit_redo_stack.pop()
            if not self._apply_edit_entry(entry, invert=False):
                return
            self._edit_undo_stack.append(entry)
        except Exception as e:
            _GUI.logger.exception("反撤销失败")
            self._log(f"↷ 反撤销失败：{e}")
