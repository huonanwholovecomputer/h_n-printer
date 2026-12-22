# -*- coding: utf-8 -*-
"""MainWindow · 无障碍自动打印 Mixin（G9b）：自动打印重试队列 / 无障碍自动建页与自动打印 / 预约打印。

2026-12-22 单文件巨石拆分：自 gui.py MainWindow 纯搬运（方法体零改动）。
依赖契约：只依赖 self（MainWindow 实例状态）与 gui.py 模块级名字（经 _GUI.<name> 动态读取）。
"""
from __future__ import annotations

import json
import os
import threading
import time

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

class AutoPrintMixin:
    """无障碍自动打印重试队列 / 无障碍打印 / 预约打印。"""

    # ──────── 无障碍自动打印重试队列（排空 / 自驱动抽水）────────

    def _drain_auto_print_retry(self) -> bool:
        """排空无障碍自动打印重试队列的**队首**：能启动 / 已无意义才出队，否则留队。

        2026-11-02 从 `_on_all_finished` 里原样搬出来（判断逻辑一字未改），因为入队原因
        不止"打印机忙"：**页数还没统计完**（`_pending_page_count_stats` 返回非空）同样会让
        `_start_print_worker` 返回 False 而入队 —— 但那时上一批打印早就打完了，没人再来
        调这个排空函数，订单只能干等到"下一次随便哪一批收尾"才被带出来。
        现场 HN20261102-0023（无障碍 / auto_print=1 / schedule_mode=now / 5 个文件）：
        13:38:01 入队（3 个 Office 文件还在转 PDF 数页数），13:40:00 才被上一批的收尾带出来
        —— 白等 2 分钟，看着像"无障碍单没自动开打"。现在 `_pump_auto_print_retry()`
        每 2 秒自己驱动一次，不必再等别人收尾。

        返回 True = 队首已出队（开打了 / 本来就没用了）；False = 队列空或本次没能启动。
        """
        # 🔴 2026-11-12 现场（HN20261112-0023 超时 + 进程直接崩掉）：
        # `_start_print_worker` 里的「取订单号」会 `QApplication.processEvents` 跑**嵌套事件循环**
        # （最长 ORDER_NUMBER_WAIT_S），期间 `_on_all_finished` / 2 秒抽水定时器完全可能再进来一次。
        # 旧代码在嵌套那次已经弹出队首后，外层接着 `pop(0)` ⇒ `IndexError: pop from empty list`；
        # 它抛在 Qt 槽里等于整个进程被判死（PySide6 会 abort），打印中的作业再也不会回报结果，
        # 云端 3 分钟后把这单标成 timeout —— 结算页里看不到它是"果"，进程崩在这里才是"因"。
        # 两道锁：① 重入闸门（嵌套那次直接退让，由外层统一收尾）；② 出队只认「队首还是我这条」。
        if getattr(self, "_auto_retry_draining", False):
            return False
        self._auto_retry_draining = True
        try:
            return self._drain_auto_print_retry_once()
        finally:
            self._auto_retry_draining = False

    def _drain_auto_print_retry_once(self) -> bool:
        """`_drain_auto_print_retry` 的实际逻辑（外层已持 `_auto_retry_draining` 闸门）。"""
        _before = len(self._auto_print_retry)
        if self._auto_print_retry:
            item = self._auto_print_retry[0]     # 先看队首：确认能启动才出队（防启动失败静默丢单）
            tab_key = item.get("tab_key", "")
            order_id = item.get("order_id", 0)
            tab = self._config.tabs.get(tab_key) if tab_key else None
            if tab is None and order_id:
                # P1（审计 2026-12）：tab_key 可能因标签页重编号/删除而失效 ——
                # 按订单号反查真正的标签页兜底，绝不按旧 key 猜（否则会打错订单）。
                found = self._find_tab_key_by_order_id(order_id)
                if found:
                    tab_key = found
                    tab = self._config.tabs[found]
                    self._log(f"⚡ 补打订单 #{order_id}: 标签页已重编号，按订单号定位到标签页 {tab_key}")
            # 同一订单还有文件在防抖窗口里等入页 ⇒ 先别打（这条覆盖 `_on_all_finished`
            # 直接调进来的路径，它不经过 `_pump_auto_print_retry` 的预检）。
            if self._auto_print_order_still_collecting(order_id):
                self._arm_auto_print_retry_timer()
                return False
            if tab is not None and tab.jobs:
                # 半成品（remedy_pending）不算"未打印"：重打会把第 1 趟再出一遍，
                # 纸叠里多一套单面纸，补第 2 趟必然串页。它们由「半成品补救」窗接管。
                pending = [j for j in tab.jobs
                           if not getattr(j, 'sent', False)
                           and not str(getattr(j, 'remedy_pending', '') or '').strip()]
                _stalled_only = (not pending) and any(
                    str(getattr(j, 'remedy_pending', '') or '').strip() for j in tab.jobs)
                if _stalled_only:
                    self._pop_retry_head(item)
                    self._log(f"⚠ 补打订单 #{order_id} 只剩半成品（第 1 趟已打出），"
                              f"改由 选项 → ⚠ 半成品补救… 处理，本次不重打")
                elif pending:
                    self._log(f"⚡ 打印机空闲，补打订单 #{order_id}（标签页 {tab_key}，{len(pending)} 个未打印文件）")
                    if self._start_print_worker(pending, tab_key=tab_key,
                                                interactive=False, continuation=True):
                        self._pop_retry_head(item)
                    else:
                        # 🔴-B4-3：旧写法"先 pop 再启动"，启动失败（刚好又忙 / 正在取号）
                        # 就**静默丢单**，订单永远不打也不上报。改为留在队首，下次补打再试。
                        self._log(f"⚠ 补打订单 #{order_id} 本次未能启动（打印机忙/取号中），"
                                  f"保留在重试队列等待下次")
                else:
                    self._pop_retry_head(item)
                    self._log(f"⚠ 重试订单 #{order_id} 标签页 {tab_key} 已全部打印完成，跳过补打")
            else:
                self._pop_retry_head(item)
                self._log(f"⚠ 重试订单 #{order_id} 标签页 {tab_key or '(已删除)'} 已无文件，跳过补打")
        # 队列里还有下一单 → 继续自驱动（本次没启动成功也靠它再试，绝不静默留在队列里）
        if self._auto_print_retry:
            self._arm_auto_print_retry_timer()
        return len(self._auto_print_retry) < _before

    def _pop_retry_head(self, item: dict) -> bool:
        """只有「队首还是我这一条」时才出队，返回是否真的弹出了。

        2026-11-12 现场：`_start_print_worker` 会在取订单号时跑嵌套事件循环，另一条路径
        （`_on_all_finished` / 抽水定时器）可能在它返回前就把同一条队首处理掉了；
        外层再 `pop(0)` 就是 `IndexError: pop from empty list` —— 在 Qt 槽里=进程被杀。
        按对象身份核对，既治好崩溃，也保证同一单不会被两条路径各打一次。
        """
        try:
            if self._auto_print_retry and self._auto_print_retry[0] is item:
                self._auto_print_retry.pop(0)
                return True
        except (AttributeError, RuntimeError):
            pass
        return False

    def _auto_print_order_downloads_pending(self, order_id) -> list:
        """该订单是否还有文件没下载完（任务已收到、状态仍是 pending/downloading）。

        2026-11-23 现场 HN20261122-0024（成员C / 3 个文件 / 全双面 / 需人工翻纸）：
        #3216/#3217/#3218 三个任务同时推送，但下载完成时间差 30 秒（22:00:33 / 22:01:03 /
        22:01:08）。旧逻辑只要第一个文件 ready 就起 8 秒防抖，到点只拿这 1 个文件建标签页
        并开打，另两个 30 秒后才就绪、又各自建页 ⇒ 同一订单被劈成两批（多翻一次纸）。
        本机唯一能判断「整单到齐」的依据就是这里：`_cloud_tasks` 里同订单还有没 ready 的任务。
        返回这部分任务（非空 = 先别抢跑）；超过 AUTO_PRINT_ORDER_SETTLE_MS 则放行并留日志。
        """
        if not order_id:
            return []
        try:
            waiting = [
                t for t in (getattr(self, "_cloud_tasks", None) or {}).values()
                if getattr(t, "order_id", None) == order_id
                and getattr(t, "status", "") in ("pending", "downloading")
                and getattr(t, "task_id", 0) not in self._processed_cloud_tasks
            ]
        except (AttributeError, RuntimeError):
            return []
        if not waiting:
            try:
                self._auto_print_settle_since.pop(order_id, None)
            except (AttributeError, RuntimeError):
                pass
            return []
        now = time.monotonic()
        try:
            since = self._auto_print_settle_since.get(order_id)
            if since is None:
                self._auto_print_settle_since[order_id] = now
                self._log(f"⚡ 订单 #{order_id}：还有 {len(waiting)} 个文件没下载完，"
                          f"等齐再一次性建页开打（最多等 {_GUI.AUTO_PRINT_ORDER_SETTLE_MS // 60000} 分钟）")
            elif (now - since) * 1000.0 >= _GUI.AUTO_PRINT_ORDER_SETTLE_MS:
                self._auto_print_settle_since.pop(order_id, None)
                self._log(f"⚠ 订单 #{order_id}：等文件下载超过 {_GUI.AUTO_PRINT_ORDER_SETTLE_MS // 60000} 分钟，"
                          f"先用已就绪的文件开打")
                return []
        except (AttributeError, RuntimeError, TypeError):
            pass
        return waiting

    def _auto_print_order_still_collecting(self, order_id) -> bool:
        """同一订单是否还有文件在收集（防抖队列里等批量入页，或还没下载完）。

        2026-11-18 现场 HN20261118-0051（订单 #1451 / 3 个文件 / 全双面 / 需人工翻纸）：
        21:11:58 第一个文件就绪并起 8 秒防抖，21:12:06 防抖到期时只有它一个文件；
        21:12:07 就绪的第二个文件把防抖重置到 21:12:17 —— 可中间 21:12:09 重试队列的抽水
        看到「标签页里已经有 job」就开打了，于是这单被劈成两批：先 1 个文件 6 张纸，
        另 2 个文件 5 张纸等下一轮收尾再打，整单多翻一次纸、spooler 里多两个作业。

        2026-11-23 HN20261122-0024 补上另一半：文件**还没下载完**时根本不在防抖队列里，
        只查 `_auto_print_queue` 会漏（现场第一个文件到点就开打，另两个还在下载）。

        抽水 / 排空都必须先问这一句：**同一订单还在收集文件就别抢跑**，等防抖把其余文件
        并进同一标签页（`_find_tab_for_order` 会复用）后由 `_process_auto_print_order`
        一次性开打（它取的本来就是「该标签页里所有未 sent 的 job」）。
        """
        if not order_id:
            return False
        try:
            if self._auto_print_queue.get(order_id):
                return True
        except (AttributeError, RuntimeError):
            return False
        return bool(self._auto_print_order_downloads_pending(order_id))

    def _pump_auto_print_retry(self) -> None:
        """定时抽水：能打就打；此刻打不了（打印中 / 页数还在统计）就 2 秒后再来一次。

        与 `_on_all_finished` 里那次排空的区别：那边是"上一批刚打完"的事件驱动，这边是
        定时驱动 —— 专门覆盖"入队时打印机本来就空着、只是页数还没统计完"的情形
        （2026-11-02 现场，见 `_drain_auto_print_retry` 的 docstring）。
        预检放在这里（而不是让 `_start_print_worker` 反复返回 False）：它有副作用 ——
        会在日志里刷「⏳ 还有 N 个文件正在统计页数」「已有打印任务正在进行」。
        """
        if not getattr(self, "_auto_print_retry", None):
            return
        try:
            if ((self._worker is not None and self._worker.isRunning())
                    or (self._stack_flush_worker is not None and self._stack_flush_worker.isRunning())
                    or self._print_starting):
                self._arm_auto_print_retry_timer()     # 打印机正忙 / 正在取号：下次 tick 再说
                return
            # 攒批模式（第 1 趟堆在出纸槽里等第 2 趟）期间绝不插新单 ——
            # 「出纸槽独占」是攒批四铁律之一：插进去的纸会和整叠混在一起，第 2 趟页序全乱。
            # 旧实现里重试队列只在批次收尾排空，天然避开了攒批；现在定时器自己驱动，
            # 必须显式让路（`docs/攒批模式.md`）。
            if (getattr(self, "_stack_pending_ctx", None)
                    or getattr(getattr(self, "_stack", None), "entries", None)):
                self._arm_auto_print_retry_timer()
                return
        except (AttributeError, RuntimeError):
            pass
        # 队首那单还有文件在转 PDF 数页数 → 等它们统计完（避免刷屏日志，也避免按 0 页上报）
        item = self._auto_print_retry[0]
        tab_key = item.get("tab_key", "")
        order_id = item.get("order_id", 0)
        # 同一订单还在防抖收集文件（其余文件马上会并进同一标签页）⇒ 别抢跑，见
        # `_auto_print_order_still_collecting`（2026-11-18 HN20261118-0051 被劈成两批）。
        if self._auto_print_order_still_collecting(order_id):
            self._arm_auto_print_retry_timer()
            return
        tab = self._config.tabs.get(tab_key) if tab_key else None
        if tab is None and order_id:
            found = self._find_tab_key_by_order_id(order_id)
            if found:
                tab = self._config.tabs.get(found)
        pending = [j for j in (tab.jobs if tab is not None else [])
                   if not getattr(j, 'sent', False)]
        if pending and self._pending_page_count_stats(pending):
            self._arm_auto_print_retry_timer()
            return
        self._log(f"⚡ 自动打印重试队列：订单 #{order_id} 现在可以开打"
                  f"（不再等下一批收尾，见 2026-11-02 现场）")
        self._drain_auto_print_retry()
        if self._auto_print_retry:
            self._arm_auto_print_retry_timer()

    def _arm_auto_print_retry_timer(self, delay_ms: int = 2000) -> None:
        """`delay_ms` 后抽水一次（单次定时器；已经在跑就不重置，避免无限延后）。"""
        try:
            timer = getattr(self, "_auto_print_retry_timer", None)
            if timer is not None and timer.isActive():
                return
            if timer is None:
                timer = _GUI.QTimer(self)
                timer.setSingleShot(True)
                timer.timeout.connect(self._pump_auto_print_retry)
                self._auto_print_retry_timer = timer
            timer.start(int(delay_ms))
        except (AttributeError, RuntimeError):
            pass


    # ──────── 无障碍打印（自动建标签页 + 自动打印）────────

    def _enqueue_auto_print_task(self, task: _GUI.CloudTask):
        """将无障碍打印任务加入队列，按订单分组，防抖后批量处理。"""
        if not task.order_id:
            self._log(f"⚠ 无障碍任务 #{task.task_id} 缺少 order_id，跳过")
            return
        if _GUI._is_orders_paused(self):
            if self._cloud_client:
                self._cloud_client.defer_task_ids([task.task_id])
                self._cloud_client.drop_pending_task(task.task_id)
            self._cloud_tasks.pop(task.task_id, None)
            self._log(f"⏸ 暂停接单中，无障碍任务 #{task.task_id} 已退回云端排队: {task.file_name}")
            return
        # 🔴-B4-1 幂等守卫（必须在**重置防抖之前**）：重复的 ready 事件不得再入队，
        # 更不得反复重置防抖。`_processed_cloud_tasks` 覆盖"已处理完"，
        # `_enqueued_cloud_tasks` 覆盖"已入队但还没处理"这段窗口（数秒）。
        if (task.task_id in self._processed_cloud_tasks
                or task.task_id in self._enqueued_cloud_tasks):
            return
        oid = task.order_id
        self._enqueued_cloud_tasks.add(task.task_id)
        if oid not in self._auto_print_queue:
            self._auto_print_queue[oid] = []
        self._auto_print_queue[oid].append(task)
        self._log(f"⚡ 无障碍任务 #{task.task_id} 已加入队列（订单 #{oid}，"
                  f"共 {len(self._auto_print_queue[oid])} 个文件）")

        # 同一订单的后续文件只**延长**同一只定时器（旧写法每次 new QTimer(self) 后
        # 只 stop 旧实例、不回收 ⇒ 既泄漏又让"重置防抖"语义含糊）。
        timer = self._auto_print_timers.get(oid)
        if timer is None:
            timer = _GUI.QTimer(self)
            timer.setSingleShot(True)
            timer.timeout.connect(lambda o=oid: self._process_auto_print_order(o))
            self._auto_print_timers[oid] = timer
        timer.start(_GUI.AUTO_PRINT_DEBOUNCE_MS)

    def _process_auto_print_order(self, order_id: int):
        """防抖定时器触发：收集该订单全部就绪任务，创建标签页并自动开始打印。"""
        # 2026-11-23 现场 HN20261122-0024：防抖到期时同订单还有文件在下载（另两个 task
        # 30 秒后才 ready）⇒ 此时建页开打会把整单劈成两批。先不 pop、只续 timer，
        # 等齐（或超过 AUTO_PRINT_ORDER_SETTLE_MS）再进来一次性建页。
        if self._auto_print_order_downloads_pending(order_id):
            timer = self._auto_print_timers.get(order_id)
            if timer is None:
                timer = _GUI.QTimer(self)
                timer.setSingleShot(True)
                timer.timeout.connect(lambda o=order_id: self._process_auto_print_order(o))
                self._auto_print_timers[order_id] = timer
            timer.start(_GUI.AUTO_PRINT_DEBOUNCE_MS)
            return
        if _GUI._is_orders_paused(self):
            _tasks = self._auto_print_queue.pop(order_id, [])
            _tm = self._auto_print_timers.pop(order_id, None)
            if _tm is not None:
                try:
                    _tm.stop()
                except Exception:
                    pass
            _ids = []
            for t in _tasks:
                self._enqueued_cloud_tasks.discard(t.task_id)
                if t.task_id not in self._processed_cloud_tasks:
                    _ids.append(t.task_id)
                self._cloud_tasks.pop(t.task_id, None)
            if self._cloud_client and _ids:
                self._cloud_client.defer_task_ids(_ids)
                for tid in _ids:
                    self._cloud_client.drop_pending_task(tid)
            self._log(f"⏸ 暂停接单中，订单 #{order_id} 的 {len(_ids)} 个自动打印任务已退回云端排队")
            return

        tasks = self._auto_print_queue.pop(order_id, [])
        self._auto_print_timers.pop(order_id, None)
        # 出队即解除"已入队"守卫，随后由 _processed_cloud_tasks 接管（见 _enqueue_auto_print_task）
        for t in tasks:
            self._enqueued_cloud_tasks.discard(t.task_id)
        if not tasks:
            return

        # 过滤掉未就绪的任务
        ready_tasks = [t for t in tasks if t.status == "ready"]
        if not ready_tasks:
            self._log(f"⚡ 订单 #{order_id}: 无就绪文件，跳过自动打印")
            return

        self._log(f"⚡ 无障碍打印：订单 #{order_id} 共 {len(ready_tasks)} 个文件，自动创建标签页并开始打印")

        # 标记为已处理（防重复）
        for t in ready_tasks:
            self._mark_processed_task(t.task_id)

        # 自动创建标签页（2026-12：后台创建；当前标签页为空或已锁定时会把前台切过去，
        # 见 `_cloud_new_tab_should_focus`。返回目标标签页 key）
        tab_key = self._add_cloud_tasks_to_new_tab(ready_tasks, switch_tab=False)
        if not tab_key:
            self._log(f"⚠ 无障碍打印：订单 #{order_id} 未能创建标签页，跳过")
            return

        # **无障碍打印 = 顾客明确要求「不用人管、自动打」⇒ 直接开打，不再挂起等人点**
        # （2026-10-20 用户要求：旧实现遇到「本机需人工翻纸」的订单会挂起，要操作员先点
        # 「开始打印」才肯打第 1 趟；顾客勾了无障碍却还要人去点一下，等于无障碍失效）。
        # 2026-10-18 当初挂起的理由是「作业会超过后端 3 分钟反馈窗口 ⇒ 顾客先看到打印失败」——
        # 这条现在由 `print_keepalive` 兜住了：作业进行中每 60 秒刷新 locked_at
        # （见「打印中保活」，覆盖在飞/纸叠/排队任务），所以直接开打不会误判失败。
        # 仍保留的只有**第 2 趟的人工翻纸确认**（翻纸窗会弹出来等操作员）——那是物理限制，
        # 不是「要不要开始」。预约打印（到点自动打）不在此列：那条仍按 `_fire_scheduled_print`
        # 挂起等人（它可能在没人值守的时段到点，语义与「顾客此刻要打印」不同）。
        jobs = [j for j in self._tab_jobs(tab_key) if not getattr(j, 'sent', False)]
        if jobs and self._manual_flip_required_for(jobs):
            self._log(f"⚡ 无障碍打印订单 #{order_id}：含双面文件且本机需人工翻纸 —— "
                      f"按无障碍要求直接开始第 1 趟（第 2 趟仍会弹窗等翻纸确认）")

        # 通知后端已接受（后端权威校验订单是否仍有效；已取消 → 409 拒绝）
        if ready_tasks[0].order_id and self._cloud_client:
            result = self._cloud_client.accept_order_to_server(ready_tasks[0].order_id)
            if result == "canceled":
                # 订单已被用户取消（cancel 通知尚未到达本机，处于通知窗口期）：
                # 撤回该订单已加入标签页的任务，跳过自动打印
                oid = ready_tasks[0].order_id
                self._log(f"⚡ 订单 #{oid} 已被取消，撤回标签页 {tab_key}，跳过自动打印")
                tab = self._config.tabs.get(tab_key)
                if tab is not None:
                    keep = [j for j in tab.jobs if getattr(j, 'order_id', 0) != oid]
                    if len(keep) != len(tab.jobs):
                        tab.jobs = keep
                        self._save_config()
                        self._rebuild_table()
                        self._refresh_tab_display()
                        self._sync_edit_enabled(False)
                return

        # 自动开始打印（启动失败时不静默丢弃 → 入重试队列，由抽水定时器自己重试）。
        # 只打印未完成（sent=False）的 job：追加到已有标签页时，已打印过的文件不重打
        if jobs:
            self._log(f"⚡ 自动开始打印标签页 {tab_key}（{len(jobs)} 个文件）")
            if not self._start_print_worker(list(jobs), tab_key=tab_key, interactive=False):
                # 🔴-B4-3：`jobs` 是"标签页里所有未 sent 的文件"（含上一批已进重试队列的）。
                # 旧写法无条件 append ⇒ 同一订单会出现多条条目、task_ids 互相重叠 ⇒
                # 补打时同一 task_id 被打两次（现场：#1062 上报"打印成功"两次）。
                # 改为按 order_id 合并：同一订单在重试队列里只保留一条，task_ids 取并集。
                tids = [t.task_id for t in ready_tasks]
                # 入队原因不止"打印机忙"：**页数还没统计完**（Office 正在转 PDF）同样会让
                # `_start_print_worker` 返回 False。旧文案把两种原因一律写成"打印机正忙"，
                # 2026-11-02 排查 HN20261102-0023 时就是这么被带偏的（见 `_drain_auto_print_retry`）。
                _why = ("页数还没统计完（Office 正在转 PDF）"
                        if self._pending_page_count_stats(list(jobs)) else "打印机正忙")
                for it in self._auto_print_retry:
                    if it.get("order_id") == order_id:
                        for tid in tids:
                            if tid not in it["task_ids"]:
                                it["task_ids"].append(tid)
                        it["tab_key"] = tab_key
                        self._log(f"⚡ {_why}，订单 #{order_id} 已在重试队列中，"
                                  f"本批文件已并入（共 {len(it['task_ids'])} 个文件）")
                        break
                else:
                    self._auto_print_retry.append({
                        "order_id": order_id,
                        "tab_key": tab_key,
                        "task_ids": tids,
                    })
                    self._log(f"⚡ {_why}，订单 #{order_id} 已加入重试队列"
                              f"（队列会自己重试，不必等下一批收尾）")
                # 队列自己驱动排空：不再依赖"下一批打印收尾"这个可能永远不来/来得太晚的事件
                self._arm_auto_print_retry_timer()
        else:
            # jobs 是"该标签页里还没 sent 的文件"，为空 ⇒ 文件都在、只是都已经打完并回报过。
            # 旧文案写「无文件，跳过」，与"标签页里其实有文件"的事实不符。
            self._log(f"⚠ 无障碍打印：标签页 {tab_key} 已无待打印文件"
                      f"（该单文件都已打印完成），跳过")


    # ──────── 无障碍打印预约单（指定时间/倒计时 → 到点自动打印，冻结等待）────────

    @staticmethod
    def _fmt_sched(ts: int) -> str:
        """epoch 秒 → "MM-DD HH:MM:SS" 本地时间（用于预约倒计时日志）。"""
        try:
            from datetime import datetime as _dt
            return _dt.fromtimestamp(ts).strftime("%m-%d %H:%M:%S")
        except Exception:
            return str(ts)

    def _sched_now(self, st) -> int:
        """预约状态机的「现在」= 本机时钟 + 与服务器的偏差（旧后端/无偏差时就是本机时钟）。"""
        return _GUI.sched_now(st)

    def _register_scheduled_task(self, task: _GUI.CloudTask):
        """预约单任务到达：登记到状态机，按订单防抖后评估。"""
        oid = task.order_id
        if not oid:
            self._log(f"⚠ 预约任务 #{task.task_id} 缺少 order_id，跳过")
            return
        if oid in self._cloud_canceled_orders:
            self._log(f"⏰ 预约单 #{oid} 已被用户取消，忽略迟到文件 {task.file_name}")
            return
        st = self._scheduled_orders.setdefault(oid, {
            "target_ts": 0, "ready": {}, "pending": {},
            "timer": None, "print_timer": None,
            "frozen": False, "delayed_sent": False, "printed": False,
            "printed_ts": 0, "tab_key": None, "retry_count": 0,
            # queued：文件已全部下载到本地、但还没到点（不进标签页，见 _evaluate_scheduled_order）
            "queued": False,
            # 本机时钟 - 服务器时钟的偏差（秒）；旧后端不带 server_ts 时恒 0
            "clock_offset": 0,
        })
        if st["printed"]:
            self._log(f"⏰ 预约单 #{oid} 已开始打印，迟到的文件 {task.file_name} 将不再自动打印")
        if task.task_id not in st["pending"] and task.task_id not in st["ready"]:
            st["pending"][task.task_id] = task
        # 注：目标时间取自任务 scheduled_ts（后端下发，本机 epoch 直接可比较）。
        # 2026-12-07：服务端随任务下发 server_ts ⇒ 记下本机与服务器的时钟偏差，
        # 预约到点/倒计时一律用校准后的 `_sched_now()`（本机时钟偏快不再提前打）。
        _server_ts = int(getattr(task, "server_ts", 0) or 0)
        if _server_ts:
            _off = _server_ts - int(time.time())
            st["clock_offset"] = _off
            if abs(_off) > 300 and not st.get("clock_logged"):
                st["clock_logged"] = True
                self._log("⏰ 本机时钟与服务器相差 %+d 秒，已按服务器时间执行" % _off)
        ts = getattr(task, "scheduled_ts", 0) or 0
        if ts and (not st["target_ts"] or ts < st["target_ts"]):
            st["target_ts"] = ts
        self._log(f"⏰ 预约单 #{oid}: 收到文件 {task.file_name}"
                  + (f"，目标 {self._fmt_sched(ts)}" if ts else ""))
        self._restart_scheduled_debounce(oid)
        self._save_scheduled_state()
        self._sync_scheduled_queue_window()

    def _update_scheduled_task(self, task: _GUI.CloudTask):
        """预约单任务状态更新（下载完成/出错）。"""
        oid = task.order_id
        st = self._scheduled_orders.get(oid)
        if not st:
            return
        if task.status == "error":
            self._mark_processed_task(task.task_id)
            st["pending"].pop(task.task_id, None)
            st["ready"].pop(task.task_id, None)
            self._log(f"⏰ 预约单 #{oid} 文件下载失败: {task.error_message}")
            if self._cloud_client:
                self._cloud_client.report_fail(task.task_id, f"下载失败: {task.error_message}")
                self._cloud_client.reject_task(task.task_id)
            self._cloud_tasks.pop(task.task_id, None)
            # 🔴-A3（2026-11-10 体检）：一份文件下载失败不许把**整单**扔掉。
            # 旧写法直接 `_cleanup_scheduled_order(...)` ⇒ 这一单在同一页里的其它文件
            # 连状态机带标签页一起消失（顾客付了钱、机器空转、日志只有一行「下载失败」）。
            # 现在：失败的那份单独回报失败并打回，其余照打；确实一份都不剩才收尾。
            if not st["pending"] and not st["ready"]:
                self._cleanup_scheduled_order(oid, reason="文件下载失败（本单已无剩余可打文件）")
                return
            _left = len(st["ready"]) + len(st["pending"])
            self._log(f"⏰ 预约单 #{oid}: 失败的是这一份，其余 {_left} 份照常打印"
                      f"（失败已单独回报）")
            self._save_scheduled_state()
            self._sync_scheduled_queue_window()
            if not st["printed"]:
                self._restart_scheduled_debounce(oid)
            return
        if task.status == "ready":
            st["pending"].pop(task.task_id, None)
            st["ready"][task.task_id] = task
            total = len(st["pending"]) + len(st["ready"])
            self._log(f"⏰ 预约单 #{oid}: 文件 {task.file_name} 已就绪"
                      + (f"（{len(st['ready'])}/{total}）" if st["pending"] else ""))
            if not st["printed"]:
                self._restart_scheduled_debounce(oid)
            self._save_scheduled_state()
            self._sync_scheduled_queue_window()

    def _restart_scheduled_debounce(self, order_id: int):
        """重启预约单 3s 防抖（新任务到达/就绪都会重置，静默后评估）。"""
        st = self._scheduled_orders.get(order_id)
        if not st:
            return
        old = st["timer"]
        if old:
            old.stop()
        t = _GUI.QTimer(self)
        t.setSingleShot(True)
        t.timeout.connect(lambda o=order_id: self._evaluate_scheduled_order(o))
        t.start(3000)
        st["timer"] = t

    def _evaluate_scheduled_order(self, order_id: int):
        """预约单评估：全部就绪才排入到点打印；到点未齐则冻结等待。"""
        st = self._scheduled_orders.get(order_id)
        if not st or st["printed"]:
            return
        now = self._sched_now(st)
        ready_tasks = list(st["ready"].values())
        pending = st["pending"]

        if pending:
            # 仍有文件未下载完成 → 取消已排的打印，等待；到点则冻结
            if st["print_timer"]:
                st["print_timer"].stop()
                st["print_timer"] = None
            if st["target_ts"] and now >= st["target_ts"] and not st["frozen"] and not st["delayed_sent"]:
                self._freeze_scheduled_order(order_id, pending)
            return

        # 全部就绪
        if not ready_tasks:
            return
        # 🔴-B2 兜底：tab_key 指向的标签页已被删除、或被重编号后的**另一个**标签页接管
        # → 丢弃旧 key（否则会把别的订单的文件当本单打印），按 ready 重建标签页。
        if st["tab_key"] and not self._scheduled_tab_still_owns(order_id, st["tab_key"]):
            self._log(f"⚠ 预约单 #{order_id}: 标签页 {st['tab_key']} 已失效，重新建立标签页")
            st["tab_key"] = None
        if not st["tab_key"] and not st.get("queued"):
            # 🛑 2026-11-02 用户纠正：**未到点的预约单不进标签页**。
            # 只把文件下载到本地 + 在「云端任务列表」里显示「预约中」；到点由
            # `_fire_scheduled_print` 现建标签页并立刻锁定。
            # （旧实现此刻就建页 ⇒ 未到点的单子摆在工作区里，被误点「开始打印」
            #   就会提前打出去；关掉工具还会被当成「放弃订单」上报后端。）
            # 注意：预约单不走 accept_order（会误把父订单标成 accepted），
            # 后端状态由 file_ready → waiting、start_printing → printing 驱动。
            st["queued"] = True
            self._log(f"⏰ 预约单 #{order_id}: 全部 {len(ready_tasks)} 个文件已下载到本地"
                      f"（未到点，不进标签页；到点自动建页并锁定）")
            for t in ready_tasks:
                self._mark_processed_task(t.task_id)
            self._save_scheduled_state()
            self._sync_scheduled_queue_window(force_show=True)

        if st["frozen"]:
            # 文件已全部就绪但仍在冻结：正常路径等后端 start_print 重设目标并解冻。
            # 🔴-B3：后端只在 file_ready 那一瞬清 schedule_frozen（且要求"同一刻全部就绪"），
            # 最后一次 file_ready 早于冻结置位时两侧会**永久冻结** —— 订单文件已齐，
            # 却每秒被跳过、永不打印。因此无论在线/离线都要排本地自恢复定时器：
            # 到点仍未被后端解冻 → 按已齐文件自行解冻打印（并留日志，不静默）。
            if not st["print_timer"]:
                if self._cloud_connected:
                    self._log(f"⏰ 预约单 #{order_id}: 文件已齐但仍冻结，"
                              f"{_GUI.SCHEDULED_SELF_HEAL_S}s 后本地自恢复打印")
                else:
                    self._log(f"⏰ 预约单 #{order_id}: 断网自恢复，"
                              f"{_GUI.SCHEDULED_SELF_HEAL_S}s 后开始打印")
                self._start_scheduled_print_timer(
                    order_id, now + _GUI.SCHEDULED_SELF_HEAL_S)
            return

        # 未冻结 → 排入到点打印倒计时
        target = st["target_ts"] or now
        self._start_scheduled_print_timer(order_id, target)

    def _freeze_scheduled_order(self, order_id: int, pending: dict):
        """到点文件未就绪 → 本地冻结 + 上报后端（冻结等待，文件齐后继续）。"""
        st = self._scheduled_orders.get(order_id)
        if not st:
            return
        st["frozen"] = True
        st["delayed_sent"] = True
        self._log(f"⏰ 预约单 #{order_id}: 到点仍有 {len(pending)} 个文件未就绪，冻结等待")
        self._save_scheduled_state()
        if self._cloud_client:
            self._cloud_client.report_download_delayed(order_id, list(pending.keys()))

    def _on_bring_to_front_request(self):
        """单实例：收到新实例启动的通知 → 恢复窗口并置于前台。"""
        from single_instance import check_front_request
        if not check_front_request(self._front_event):
            return
        # 恢复最小化/收进托盘的状态 + 置顶激活（Windows 前台锁由本进程自身线程触发，可正常抢前台）
        # 注意：4.6.0 起窗口可能是 hide() 收进托盘的，只 showNormal() 叫不回来 ——
        # 统一走 _restore_from_tray（内部先 show() 再清最小化位）。
        self._restore_from_tray()
        self._log("🪟 检测到重复启动，已将本窗口置于前台")

    def _check_scheduled_timeouts(self):
        """每秒检查：
        - 预约单到点仍有文件未下载完 → 冻结上报（不必等下载完成事件）
        - 已打印完成的预约单保留 1 小时后清理（防迟到文件二次打印期间需保留状态）"""
        now = int(time.time())
        for order_id, st in list(self._scheduled_orders.items()):
            _sched_now = self._sched_now(st)
            if st["printed"]:
                # 打印完成已超 1 小时 → 清理（迟到文件窗口已过）
                if st["printed_ts"] and now - st["printed_ts"] > 3600:
                    self._cleanup_scheduled_order(order_id)
                continue
            if not st["pending"]:
                # 🔴-B3 兜底：冻结且文件已齐 —— 原来这里直接 continue，一旦错过那一次
                # debounce 评估（`_evaluate_scheduled_order` 的 frozen 分支）就**永久冻死**。
                # 每秒检查时补排本地自恢复定时器（`not st["print_timer"]` 保证只排一次）。
                if st["frozen"] and st["ready"] and not st["print_timer"]:
                    self._log(f"⏰ 预约单 #{order_id}: 冻结中且文件已齐，"
                              f"{_GUI.SCHEDULED_SELF_HEAL_S}s 后本地自恢复打印")
                    self._start_scheduled_print_timer(
                        order_id, _sched_now + _GUI.SCHEDULED_SELF_HEAL_S)
                continue
            if (st["target_ts"] and _sched_now >= st["target_ts"]
                    and not st["frozen"] and not st["delayed_sent"]):
                self._freeze_scheduled_order(order_id, st["pending"])

        # 价格巡检：来源文件（兜底缓存 / 云端改价标记 / 本地 print_data.json）一变就立即重同步；
        # 另外保留周期校验——云端 60s 一次（别的设备改价）、本地 300s 一次兜底。
        self._maybe_resync_pricing()
        self._pricing_check_counter += 1
        if self._pricing_check_counter >= (60 if self._config.cloud_enabled else 300):
            self._pricing_check_counter = 0
            try:
                threading.Thread(
                    target=self._sync_pricing, kwargs={"from_thread": True}, daemon=True
                ).start()
            except Exception:
                pass

    def _start_scheduled_print_timer(self, order_id: int, target_ts: int):
        """在 target_ts（已过则立即）触发预约单打印。"""
        st = self._scheduled_orders.get(order_id)
        if not st or st["printed"]:
            return
        old = st["print_timer"]
        if old:
            old.stop()
        now = self._sched_now(st)
        delay = max(0, target_ts - now)
        t = _GUI.QTimer(self)
        t.setSingleShot(True)
        t.timeout.connect(lambda o=order_id: self._fire_scheduled_print(o))
        if delay > 0:
            t.start(delay * 1000)
            self._log(f"⏰ 预约单 #{order_id}: 已排入 {self._fmt_sched(target_ts)} 自动打印")
        else:
            t.start(0)
            self._log(f"⏰ 预约单 #{order_id}: 目标时间已过，立即打印")
        st["print_timer"] = t

    def _fire_scheduled_print(self, order_id: int):
        """预约单到点：确认文件全部就绪后开始打印。打印机正忙则 10s 后重试，保证打出来。"""
        st = self._scheduled_orders.get(order_id)
        if not st or st["printed"]:
            return
        if st["pending"]:
            # 到点仍有文件未就绪 → 冻结（正常情况下不会走到：就绪后才排入倒计时）
            if not st["delayed_sent"]:
                self._freeze_scheduled_order(order_id, st["pending"])
            return
        ready_tasks = list(st["ready"].values())
        if not ready_tasks:
            self._cleanup_scheduled_order(order_id, reason="无就绪文件")
            return
        if _GUI._is_orders_paused(self):
            if not st.get("pause_deferred"):
                st["pause_deferred"] = True
                self._log(f"⏸ 暂停接单中，预约单 #{order_id} 延后到恢复接单后再评估打印")
            old = st.get("print_timer")
            if old is not None:
                try:
                    old.stop()
                except Exception:
                    pass
            t = _GUI.QTimer(self)
            t.setSingleShot(True)
            t.timeout.connect(lambda o=order_id: self._fire_scheduled_print(o))
            t.start(30000)
            st["print_timer"] = t
            return
        st["pause_deferred"] = False

        # 🔴-B3：本地自恢复触发（后端始终未发 start_print 解冻）→ 自行解冻并打印。
        # 走到这里 pending 必为空（上面已判），文件齐全，打印是完整的。
        if st["frozen"]:
            st["frozen"] = False
            self._log(f"⏰ 预约单 #{order_id}: 后端未解冻，本地自恢复打印（文件已全部就绪）")

        # 确保标签页存在（2026-12：后台创建/定位；当前标签页为空或已锁定时切过去，
        # 见 `_cloud_new_tab_should_focus`）
        # 🔴-B2 兜底：同 _evaluate_scheduled_order —— tab_key 失效即丢弃重建，
        # 绝不按残留的旧 key 去取 jobs（那会把别的订单的文件打印出来）。
        if st["tab_key"] and not self._scheduled_tab_still_owns(order_id, st["tab_key"]):
            self._log(f"⚠ 预约单 #{order_id}: 标签页 {st['tab_key']} 已失效，重新建立标签页")
            st["tab_key"] = None
        if not st["tab_key"]:
            # 到点才建标签页（未到点不进标签页，见 `_evaluate_scheduled_order`），
            # 建完立刻锁定：这一页只属于这一单，不允许再编辑/追加别的文件。
            for t in ready_tasks:
                self._mark_processed_task(t.task_id)
            st["tab_key"] = self._add_cloud_tasks_to_new_tab(ready_tasks, switch_tab=False)
            if not st["tab_key"]:
                self._log(f"⚠ 预约单 #{order_id}: 到点建标签页失败，10s 后重试")
                self._start_scheduled_print_timer(order_id, int(time.time()) + 10)
                return
            self._lock_scheduled_tab(order_id, st["tab_key"])
            self._save_scheduled_state()
            self._sync_scheduled_queue_window()

        # 打印机正忙 → 10s 后重试（最多 60 次 ≈ 10 分钟），保证预约单不丢
        if self._worker and self._worker.isRunning():
            retry = st.get("retry_count", 0) + 1
            st["retry_count"] = retry
            if retry > 60:
                # 重试超限：上报后端失败并清理状态机（不静默丢弃）
                self._log(f"⚠ 预约单 #{order_id}: 打印机持续忙碌，放弃自动打印，请手动在标签页打印")
                self._report_scheduled_failure(
                    order_id, ready_tasks, "打印机持续忙碌，预约打印重试超限")
                self._cleanup_scheduled_order(order_id, reason="打印机持续忙碌，重试超限")
                return
            self._log(f"⏰ 预约单 #{order_id}: 打印机正忙，10s 后重试（第 {retry} 次）")
            old = st["print_timer"]
            if old:
                old.stop()
            t = _GUI.QTimer(self)
            t.setSingleShot(True)
            t.timeout.connect(lambda o=order_id: self._fire_scheduled_print(o))
            t.start(10000)
            st["print_timer"] = t
            return

        self._log(f"⚡ 无障碍预约打印：订单 #{order_id} 共 {len(ready_tasks)} 个文件，开始打印")
        jobs = [j for j in self._tab_jobs(st["tab_key"]) if not getattr(j, 'sent', False)]
        # 到点才建页 ⇒ Word/Office 文件的转换（数页数）此刻才启动，必须等它转完再打：
        # 否则会拿着 page_count=0 去算价/上报，甚至把「正在统计页数」当成空单。
        _pending_stat = self._pending_page_count_stats(jobs)
        if _pending_stat:
            retry = st.get("retry_count", 0) + 1
            st["retry_count"] = retry
            if retry > 60:
                self._log(f"⚠ 预约单 #{order_id}: 文件转换持续未完成，放弃自动打印并上报失败")
                self._report_scheduled_failure(
                    order_id, ready_tasks, "预约打印：文件转换超时")
                self._cleanup_scheduled_order(order_id, reason="文件转换超时")
                return
            self._log(f"⏳ 预约单 #{order_id}: 还有 {len(_pending_stat)} 个文件在转换/统计页数，"
                      f"3s 后重试（第 {retry} 次）")
            self._start_scheduled_print_timer(order_id, int(time.time()) + 3)
            return
        if jobs and self._hold_for_manual_duplex(jobs, st["tab_key"],
                                                 f"预约打印订单 #{order_id}"):
            # 不支持自动双面 + 含双面文件 → 挂起等人工（重试没意义：需要人翻纸）。
            # 不置 printed、不上报失败：订单保持待打印，等人工点「开始打印」。
            self._log(f"⏰ 预约单 #{order_id}: 本机已挂起等人工翻纸"
                      f"（不自动重试、不回报失败；需人工点「开始打印」）")
            self._cleanup_scheduled_order(order_id, reason="需人工翻纸，转为人工打印")
            return
        if jobs:
            if not self._start_print_worker(list(jobs), tab_key=st["tab_key"], interactive=False):
                # 恰好此刻打印机变忙 → 不置 printed，10s 后重试（防丢失）
                self._log(f"⏰ 预约单 #{order_id}: 打印机正忙，10s 后重试")
                self._start_scheduled_print_timer(order_id, int(time.time()) + 10)
                return
            # 确认打印已启动后才置 printed（防假打印：忙时/空标签页不再标记成功）
            st["printed"] = True
            st["printed_ts"] = int(time.time())
            # 打完了就从持久化里摘掉（重启后不该再把它当"待打印的预约单"恢复）
            self._save_scheduled_state()
        else:
            # 标签页无文件（可能被清空/删除，或已被手动打完）→ 不置 printed、不上报。
            # P1（审计 2026-12）：原实现把 retry_count 重置为 0 —— 直接绕过 60 次上限，
            # 每 10 秒空转**永不停**，订单既不打印也不上报，永久卡死在状态机里。
            # 改为与「打印机忙」共用同一重试计数与上限，超限上报失败并结束状态机。
            retry = st.get("retry_count", 0) + 1
            st["retry_count"] = retry
            if retry > 60:
                self._log(f"⚠ 预约单 #{order_id}: 标签页 {st['tab_key']} 持续无待打印文件，"
                          f"放弃自动打印并上报失败（已重试 {retry - 1} 次）")
                self._report_scheduled_failure(
                    order_id, ready_tasks, "预约打印：标签页持续无待打印文件")
                self._cleanup_scheduled_order(order_id, reason="标签页持续无文件，重试超限")
                return
            self._log(f"⚠ 无障碍预约打印：标签页 {st['tab_key']} 无文件，"
                      f"订单 #{order_id} 保持待重试（第 {retry} 次）")
            self._start_scheduled_print_timer(order_id, int(time.time()) + 10)

    def _report_scheduled_failure(self, order_id: int, tasks: list, reason: str):
        """预约单放弃自动打印时统一上报后端失败（绝不静默丢弃）。"""
        if not self._cloud_client:
            return
        for t in tasks or []:
            try:
                self._cloud_client.report_fail(t.task_id, reason)
            except Exception as e:
                _GUI.logger.warning(f"预约单 #{order_id} 失败上报异常 (task={getattr(t, 'task_id', '?')}): {e}")

    def _lock_scheduled_tab(self, order_id: int, tab_key: str):
        """预约单到点建好的标签页立刻锁定：这一页只属于这一单，不许编辑/追加文件。"""
        tab = self._config.tabs.get(tab_key)
        if not tab:
            return
        tab.frozen = True
        self._save_config()
        try:
            self._refresh_tab_display()
        except Exception:
            pass
        self._log(f"🔒 标签页 {tab_key} 已固定（预约单 #{order_id} 到点自动锁定）")

    # ── 预约单持久化（2026-11-02 现场事故）──────────────────────────────────
    # 为什么必须落盘：后端 `fetch_and_lock_task` 只重推 **queued** 状态的任务，已 accept 的
    # 预约单重启后不会再来一次（#951 就是这么消失的：00:04 收到、00:06 重启后无影无踪）。
    # 关工具/崩溃后重开，未打印的预约单必须自己从本地恢复，到点照样打出来。

    def _scheduled_state_path(self) -> str:
        return os.path.join(_GUI.paths.get_app_data_dir(), ".scheduled_orders.json")

    @staticmethod
    def _scheduled_task_state(task: _GUI.CloudTask) -> dict:
        """把 CloudTask 摊平成可 JSON 化的 dict。

        ⚠ 不能直接用 `to_dict()`：它只导出 20 个字段，**丢掉** auto_print / schedule_mode /
        scheduled_ts / remark / source / urgency / cover_page 等 —— 重启后预约单会退化成
        「立即打印」单（甚至丢掉备注和加急标记）。
        """
        d = {}
        try:
            d = dict(task.to_dict())
        except Exception:
            d = {}
        for attr in ("task_id", "order_id", "order_number", "file_name", "copies",
                     "duplex", "page_range", "download_url", "created_at",
                     "local_path", "status", "error_message", "source_md5",
                     "image_orientation", "delivery_enabled", "delivery_location",
                     "urgency", "cover_page", "cover_page_price", "owner_name",
                     "is_admin_print", "uploader_is_admin", "bound_owner_name",
                     "remark", "source", "auto_print", "schedule_mode",
                     "scheduled_at", "scheduled_ts", "schedule_frozen",
                     "retention_hours"):
            try:
                d[attr] = getattr(task, attr)
            except Exception:
                pass
        return d

    def _save_scheduled_state(self):
        """把未打印的预约单写盘（已打印的不写：打印过就是终态，重启后不该再打一遍）。"""
        try:
            data = {}
            for oid, st in self._scheduled_orders.items():
                if st.get("printed"):
                    continue
                ready = [self._scheduled_task_state(t) for t in st["ready"].values()]
                pending = [self._scheduled_task_state(t) for t in st["pending"].values()]
                if not ready and not pending:
                    continue
                data[str(oid)] = {
                    "target_ts": int(st.get("target_ts") or 0),
                    # 时钟偏差必须一起落盘：重启后若丢失，本机时钟偏移又会重新生效
                    "clock_offset": int(st.get("clock_offset") or 0),
                    "tasks": ready,
                    "pending": pending,
                    "queued": bool(st.get("queued")),
                    "frozen": bool(st.get("frozen")),
                    # 🔴-A2（2026-11-10）：标签页归属必须一起落盘。丢了它，重启后到点会重走
                    # 「建标签页」流程，把已经落地成表格行的文件再 append 一遍（同一文件两行、
                    # 打两遍、按两份收钱）。读取时仍要用 `_scheduled_tab_still_owns()` 复核。
                    "tab_key": str(st.get("tab_key") or ""),
                }
            path = self._scheduled_state_path()
            if not data:
                if os.path.isfile(path):
                    os.remove(path)
                return
            tmp = path + ".tmp"
            with open(tmp, "w", encoding="utf-8") as f:
                json.dump(data, f, ensure_ascii=False, indent=2)
            os.replace(tmp, path)
        except Exception as e:
            _GUI.logger.error(f"保存预约单状态失败: {e}")

    def _load_scheduled_state(self):
        """启动时恢复未打印的预约单（本地文件已不存在的任务跳过并记日志）。"""
        if not self._cloud_client:
            # 云端未启用：没有 CloudClient 就建不了标签页、取不了 PDF 缓存。
            # 文件原样留着，下次启用云端后仍会恢复（绝不在这里删盘）。
            return
        path = self._scheduled_state_path()
        if not os.path.isfile(path):
            return
        try:
            with open(path, "r", encoding="utf-8") as f:
                data = json.load(f)
        except Exception as e:
            _GUI.logger.error(f"读取预约单状态失败（忽略并删除）: {e}")
            try:
                os.remove(path)
            except OSError:
                pass
            return
        restored = 0
        for oid_s, item in (data or {}).items():
            try:
                oid = int(oid_s)
            except (TypeError, ValueError):
                continue
            if not oid or oid in self._scheduled_orders:
                continue
            st = {
                "target_ts": int(item.get("target_ts") or 0), "ready": {}, "pending": {},
                "timer": None, "print_timer": None,
                "frozen": bool(item.get("frozen")), "delayed_sent": False,
                "printed": False, "printed_ts": 0,
                # 旧状态文件没有该字段 ⇒ 0（行为与改动前一致）
                "clock_offset": int(item.get("clock_offset") or 0),
                # 🔴-A2：恢复标签页归属（旧版本状态文件里没有这个字段 ⇒ 空串 ⇒ 到点重建，
                # 但重建路径已有 task_id 去重兜底，不会再落两行）
                "tab_key": (str(item.get("tab_key") or "") or None),
                "retry_count": 0,
                "queued": bool(item.get("queued")),
            }
            for src_key, bucket in (("tasks", "ready"), ("pending", "pending")):
                for td in item.get(src_key) or []:
                    try:
                        t = _GUI.CloudTask(dict(td))
                    except Exception as e:
                        _GUI.logger.warning(f"恢复预约单 #{oid} 的任务失败: {e}")
                        continue
                    t.local_path = td.get("local_path") or ""
                    t.status = td.get("status") or "ready"
                    if not t.task_id:
                        continue
                    if t.local_path and not os.path.isfile(t.local_path):
                        self._log(f"⚠ 预约单 #{oid}: 本地文件已不存在，跳过 {t.file_name}")
                        continue
                    st[bucket][t.task_id] = t
            if not st["ready"] and not st["pending"]:
                continue
            self._scheduled_orders[oid] = st
            restored += 1
            self._log(f"♻ 已恢复预约单 #{oid}：{len(st['ready'])} 个文件就绪"
                      + (f"，目标 {self._fmt_sched(st['target_ts'])}" if st["target_ts"] else ""))
        if restored:
            self._log(f"♻ 共恢复 {restored} 个未打印的预约单（关工具/崩溃都不会丢单）")
            for oid in list(self._scheduled_orders.keys()):
                self._evaluate_scheduled_order(oid)
        self._sync_scheduled_queue_window()

    def _sync_scheduled_queue_window(self, force_show: bool = False):
        """预约状态变化 → 刷新「🖨 打印列表」里的「等待中（预约）」行。

        未到点的预约单**只**在这里显示（不进标签页）；到点建页开打后由
        `_fire_scheduled_print` 再刷一次，把这行从队列里摘掉。
        `force_show=True`（有新单落队列时）把常驻窗叫出来 —— 用户要看得见它在排队。
        """
        try:
            self._sync_local_queue()
            if force_show:
                # 复用既有可见性裁决：操作员主动收起的窗口不会被强行弹回来
                self._sync_stack_list_visible()
        except Exception as e:      # 定时器/信号路径绝不能抛
            _GUI.logger.debug(f"预约队列刷新失败: {type(e).__name__}: {e}")

    def _on_cloud_start_print(self, order_id: int, scheduled_ts: int, task_ids: list,
                              server_ts: int = 0):
        """后端 start_print：到点兜底 / 冻结解除后重设目标。本地已自触发则幂等跳过。"""
        if not order_id:
            return
        if _GUI._is_orders_paused(self):
            _GUI.logger.info("暂停接单中，忽略预约单 #%s 的开始打印指令", order_id)
            return
        st = self._scheduled_orders.get(order_id)
        if not st:
            self._explain_ignored_start_print(order_id, task_ids)
            return
        if st["printed"]:
            return
        if server_ts:
            st["clock_offset"] = int(server_ts) - int(time.time())
        if scheduled_ts:
            st["target_ts"] = scheduled_ts
        st["frozen"] = False
        self._save_scheduled_state()      # 目标时间可能被后端改了，落盘保命
        if st["pending"]:
            # 仍有文件未就绪 → 继续等待（全部就绪后重新评估）
            self._restart_scheduled_debounce(order_id)
        else:
            self._evaluate_scheduled_order(order_id)

    def _explain_ignored_start_print(self, order_id: int, task_ids: list):
        """后端 start_print 落空时讲清「为什么没打」，同一单 10 分钟只讲一次。

        为什么需要这一段（2026-11-10 现场 HN20261110-0005）：预约单到点遇到**手动双面机型**
        时本机是故意挂起的 —— `_hold_for_manual_duplex()` 亮 ⏸、不回报失败，随后
        `_cleanup_scheduled_order(..., "需人工翻纸，转为人工打印")` 把预约状态机结束了。
        此后服务端每 30 秒重发一次兜底 start_print（子任务还停在 waiting），而这台机器
        已经没有状态机可驱动，只能丢弃。旧实现丢得完全无声：日志里只有「收到开始打印指令」
        反复出现、没有任何结果，现场看起来就是「开始打印指令失效」，还容易误判成后端没发。
        这里只把真实原因写清楚，**不改变行为**：绝不因为收到兜底指令就自动开打 ——
        双面单必须有人翻纸，自动开打会把纸打废（`_hold_for_manual_duplex` 的整个理由）。
        """
        now = time.time()
        if now - self._start_print_ignored_ts.get(order_id, 0.0) < 600:
            return      # 服务端还在每 30 秒重发，同一单 10 分钟讲一次就够
        self._start_print_ignored_ts[order_id] = now
        tids = {int(t) for t in (task_ids or []) if t}
        hit_jobs = []
        pending_hold = False
        for tab in self._config.tabs.values():
            for j in tab.jobs:
                jt = getattr(j, "task_id", 0) or 0
                jo = getattr(j, "order_id", 0) or 0
                if (jt and jt in tids) or (jo and jo == order_id):
                    hit_jobs.append(j)
                    if (not getattr(j, "sent", False)
                            and getattr(tab, "manual_duplex_pending", False)):
                        pending_hold = True
        if not hit_jobs:
            self._log(f"☁ 预约单 #{order_id} 收到开始打印指令，但本机已无这单的任务"
                      f"（可能已人工打印 / 已取消 / 已清理）—— 指令忽略")
        elif all(getattr(j, "sent", False) for j in hit_jobs):
            self._log(f"☁ 预约单 #{order_id} 收到开始打印指令，但本机这单已经打完并回报成功"
                      f" —— 忽略迟到的指令")
        elif pending_hold:
            self._log(f"☁ 预约单 #{order_id} 收到开始打印指令，但本单已转为人工打印："
                      f"含双面文件、当前打印机不支持自动双面，本机挂起等人工点「开始打印」并翻纸"
                      f" —— 自动指令不会再开打（服务端仍在重发，落空即忽略）")
        else:
            self._log(f"☁ 预约单 #{order_id} 收到开始打印指令，但本机这单不在预约队列里"
                      f"（状态机已结束）—— 需要人工点「开始打印」")

    def _cleanup_scheduled_order(self, order_id: int, reason: str = ""):
        """清理预约单状态机（失败/取消/超时未使用）。已打印的订单保留状态防迟到文件二次打印。"""
        st = self._scheduled_orders.pop(order_id, None)
        if not st:
            return
        for t in (st["timer"], st["print_timer"]):
            if t:
                t.stop()
        if reason:
            self._log(f"⏰ 预约单 #{order_id} 已结束: {reason}")
        # 结束（打印完成/放弃/撤单）→ 从持久化里摘掉，重启后不该再打一遍
        self._save_scheduled_state()
        self._sync_scheduled_queue_window()

    def _cleanup_scheduled_orders_for_tab(self, tab_key: str, reason: str = "标签页已清空"):
        """清空/删除标签页时，联动清理指向该标签页的预约单状态机条目。"""
        for oid, st in list(self._scheduled_orders.items()):
            if st.get("tab_key") == tab_key:
                self._cleanup_scheduled_order(oid, reason=reason)

    def _purge_canceled_print_state(self, order_id: int, task_ids) -> dict:
        """撤单时把本机**还会把这一单打出来**的状态全部清掉（D5 第 12 条）。

        为什么必须"真清"而不只是弹窗提示：订单被顾客取消后，本机有四个入口还记得它 ——
        ① 标签页里的 job（手动双面挂起的单子正等着人工点「开始打印」）；② `_auto_print_retry`
        补打队列（打印机忙时暂存、之后自动补打）；③ `_stack_wait` 攒批排队（纸叠打完自动放行）；
        ④ 预约单状态机（到点自触发）。旧实现只弹一句"建议删除对应标签页" —— 只要操作员在
        挂起状态点一次「开始打印」，或队列/预约自动放行，就会把**已经取消的订单**打出来：
        白费纸，顾客那边还是"已取消"，收不到钱。

        清理粒度：只剔除属于该订单/这些 task_id 的项，**不整页丢弃** —— 同一个标签页里可能
        还混着别的订单（补打队列/纸叠排队同理，所以队列项按 task_ids 过滤而不是按 tab_key）。
        返回各处的清理计数，供调用方给出"已清理什么"的事实文案。
        """
        tids = {t for t in (task_ids or []) if t}
        removed = {"jobs": 0, "tabs": 0, "retry": 0, "wait": 0, "entry": 0,
                   "scheduled": 0}

        def _task_hit(job) -> bool:
            """这条 job 是否属于被取消的订单（按 task_id 优先，其次 order_id）。"""
            jt = getattr(job, "task_id", 0) or 0
            if jt and jt in tids:
                return True
            return bool(order_id) and (getattr(job, "order_id", 0) or 0) == order_id

        # ① 标签页任务：只删未完成（未 sent）的；已打出去的留着（删不删都不会再出纸）
        empty_tabs = []
        for key, tab in list(self._config.tabs.items()):
            keep = [j for j in tab.jobs if getattr(j, "sent", False) or not _task_hit(j)]
            if len(keep) != len(tab.jobs):
                removed["jobs"] += len(tab.jobs) - len(keep)
                tab.jobs = keep
                if not any(not getattr(j, "sent", False) for j in tab.jobs):
                    # 该页已无待打印内容 ⇒ 撤掉"挂起等人翻纸"的 ⏸（否则标记永远挂着）
                    tab.manual_duplex_pending = False
                if not tab.jobs:
                    empty_tabs.append(key)
        if empty_tabs:
            removed["tabs"] = len(empty_tabs)
            self._remove_tabs(empty_tabs, reason="云端订单已取消")

        # ② 补打队列（按订单/任务过滤；整页丢会把同页别的订单一起废掉）
        before = len(self._auto_print_retry)
        self._auto_print_retry[:] = [
            it for it in self._auto_print_retry
            if not ((order_id and it.get("order_id") == order_id)
                    or (tids & set(it.get("task_ids") or ())))
        ]
        removed["retry"] = before - len(self._auto_print_retry)

        # ③ 纸叠排队（等纸叠打完再放行的请求；同一个请求里可能混着别的订单的文件）
        new_wait = []
        for req in self._stack_wait:
            jobs = list(req.get("jobs") or [])
            keep = [j for j in jobs if not _task_hit(j)]
            removed["wait"] += len(jobs) - len(keep)
            if keep:
                req["jobs"] = keep
                new_wait.append(req)
        self._stack_wait[:] = new_wait

        # ③b 排队等第 1 趟的攒批单（2026-10-21）：同样要按订单剔，否则上一单打完
        # 它会被自动接着打出来 —— 已取消的订单会白费纸、顾客那边还是「已取消」。
        new_entry_wait = []
        for req in self._stack_entry_wait:
            jobs = list(req.get("jobs") or [])
            keep = [j for j in jobs if not _task_hit(j)]
            removed["entry"] += len(jobs) - len(keep)
            if keep:
                req["jobs"] = keep
                new_entry_wait.append(req)
        self._stack_entry_wait[:] = new_entry_wait

        # ④ 预约单状态机（到点会自触发；调用方可能已清过，这里兜底）
        if order_id and self._scheduled_orders.pop(order_id, None) is not None:
            removed["scheduled"] = 1
            self._save_scheduled_state()      # 撤单后重启不该再把它打出来

        # ⑤ 半成品补救台账（2026-11-10）：顾客撤单后那些"等着补第 2 趟"的半成品
        # 已经没有补救价值（补出来也没人要），直接归档成 abandoned —— 否则补救窗
        # 会一直挂着已取消的单，而它的 job 已经在①里被删掉，谁都点不动。
        removed["remedy"] = 0
        try:
            for _rec in _GUI.duplex_remedy.pending():
                _hit = False
                for _it in (_rec.get("items") or []):
                    if not isinstance(_it, dict):
                        continue
                    _t = int(_it.get("task_id") or 0)
                    _o = int(_it.get("order_id") or 0)
                    if (_t and _t in tids) or (order_id and _o == order_id):
                        _hit = True
                        break
                if _hit:
                    _GUI.duplex_remedy.abandon(str(_rec.get("id") or ""),
                                          note=f"云端订单 #{order_id} 已取消")
                    removed["remedy"] += 1
        except Exception as _e:
            self._log(f"⚠ 半成品台账清理失败：{type(_e).__name__}: {_e}")

        if any(removed.values()):
            self._save_config()
            self._rebuild_table()
            self._refresh_tab_display()
            self._sync_edit_enabled(False)
            if removed["wait"] or removed["entry"]:
                self._sync_stack_button()
            if removed["entry"]:
                self._refresh_stack_queue()
            # 撤单后这些任务不再被引用 → 暂存副本按引用回收（避免越堆越多）
            self._sweep_staged_files("云端订单已取消")
            self._log(f"🧹 已清理订单 #{order_id} 的待打印状态：标签页任务 {removed['jobs']} 个"
                      f" / 空标签页 {removed['tabs']} 个 / 补打队列 {removed['retry']} 条"
                      f" / 纸叠排队 {removed['wait']} 个"
                      f" / 待打攒批单 {removed['entry']} 个"
                      f" / 预约单 {removed['scheduled']} 个"
                      f" / 半成品补救 {removed.get('remedy', 0)} 批")
            if removed.get("remedy"):
                self._refresh_remedy_action_text()
                _dlg = getattr(self, "_remedy_dialog", None)
                if _dlg is not None:
                    try:
                        _dlg.reload()
                    except (AttributeError, RuntimeError):
                        pass
        return removed

    def _on_cloud_order_canceled(self, order_id: int, task_ids: list, fix_status: str = ""):
        """云端订单**不可再打印** → 通知任务列表窗口更新状态，若正在打印则立即取消。

        `fix_status` 非空 = 管理员在结算页**人工订正**为终态（canceled/abandoned/rejected，
        后端 reason="manual_fix"）—— 与「顾客主动取消」走同一套清理（订单确实不该出纸），
        只有文案按来源区分，别把人工订正说成「被用户取消」。默认值 "" 保证既有两参调用不破。
        """
        fix_label = _GUI.order_status_label_cn(fix_status) if fix_status else ""
        reason = (f"已被人工订正为「{fix_label}」" if fix_label else "已被用户取消")
        # ⚠ 这里**不再自己写一行日志**：cloud_client 收到 order_canceled 时已经发过同一条
        #   status_message（「☁ 订单 #N 已被用户取消」/「…已被人工订正为「X」，本机相关
        #   任务已停止」），两边各写一遍会让同一时刻出现两条一模一样的行（人工订正时是
        #   只差后缀的两行），现场读成"取消通知发了两遍"（2026-10-28 订单 #822 现场）。
        self._cloud_canceled_orders.add(order_id)  # 拒收该订单迟到的 print_task/状态更新（防乱序复活）
        if self._cloud_task_window:
            self._cloud_task_window.mark_canceled(order_id, task_ids)
        # 预约单被取消 → 清理预约状态机（停掉到点倒计时）
        if order_id in self._scheduled_orders:
            self._cleanup_scheduled_order(order_id, reason=reason)

        # 检查当前打印的任务是否包含被取消的 task_id → 立即终止打印
        cancel_current_print = False
        if self._worker and self._worker.isRunning():
            for job in self._worker._jobs:
                if job.task_id in task_ids or job.order_id == order_id:
                    cancel_current_print = True
                    break
        if cancel_current_print:
            # 「已自动取消」没说清**取消的是什么**（订单？打印作业？云端状态？）——
            # 这里只中止本机这次打印作业；订单本身不可再打印的原因见上一行日志。
            self._log(f"☁ 订单 #{order_id} 正在本机打印 → 已中止本机打印作业"
                      f"（订单{reason}）")
            self._worker.cancel()

        # D5 第 12 条：**真的清掉**还会把它打出来的状态（标签页任务 / 补打队列 / 纸叠排队 /
        # 预约单），而不是只弹一句"建议删除对应标签页" —— 手动双面挂起的订单要靠人工点
        # 「开始打印」，补打队列与纸叠排队也会自动放行，留着任务就会把已取消订单打出来。
        purged = self._purge_canceled_print_state(order_id, task_ids)
        if any(purged.values()):
            detail = []
            if purged["jobs"]:
                detail.append(f"标签页任务 {purged['jobs']} 个")
            if purged["tabs"]:
                detail.append(f"空标签页 {purged['tabs']} 个")
            if purged["retry"]:
                detail.append(f"补打队列 {purged['retry']} 条")
            if purged["wait"]:
                detail.append(f"纸叠排队 {purged['wait']} 个文件")
            if purged.get("entry"):
                detail.append(f"待打攒批单 {purged['entry']} 个文件")
            if purged["scheduled"]:
                detail.append(f"预约单 {purged['scheduled']} 个")
            _GUI.QMessageBox.information(
                self, ("任务已订正" if fix_label else "任务已取消"),
                f"订单 #{order_id} {reason}，本机待打印的该订单任务已自动清理："
                + "、".join(detail) + "\n（不会再被打出来）",
            )

    def _on_cloud_order_accepted(self, tasks: list):
        """用户从云端任务列表窗口确认添加订单中的全部任务到同一个新标签页。"""
        if not tasks:
            return
        if not self._has_members():
            # 云端订单同样需要归属成员（谁打印的），无成员时禁止接收
            self._show_no_member_hint()
            return
        for task in tasks:
            self._mark_processed_task(task.task_id)
        tab_key = self._add_cloud_tasks_to_new_tab(tasks)
        # 通知后端：订单已接受（后端权威校验订单是否仍有效；已取消 → 409 拒绝）
        if tasks[0].order_id and self._cloud_client:
            result = self._cloud_client.accept_order_to_server(tasks[0].order_id)
            if result == "canceled" and tab_key:
                # 订单已被用户取消（cancel 通知尚未到达本机，添加发生在通知窗口期）：
                # 撤回该订单已加入标签页的任务，防止打印已取消订单
                oid = tasks[0].order_id
                self._log(f"☁ 订单 #{oid} 已被取消，撤回标签页 {tab_key} 中该订单的任务")
                tab = self._config.tabs.get(tab_key)
                if tab is not None:
                    keep = [j for j in tab.jobs if getattr(j, 'order_id', 0) != oid]
                    if len(keep) != len(tab.jobs):
                        tab.jobs = keep
                        self._save_config()
                        self._rebuild_table()
                        self._refresh_tab_display()
                        self._sync_edit_enabled(False)
                from PySide6.QtWidgets import QMessageBox
                QMessageBox.warning(
                    self, "订单已取消",
                    f"订单 #{oid} 已被用户取消，无法添加，已撤回相关任务。")

    def _on_cloud_order_rejected(self, tasks: list):
        """用户从云端任务列表窗口打回订单中的任务。"""
        for task in tasks:
            self._mark_processed_task(task.task_id)
        if tasks and tasks[0].order_id and self._cloud_client:
            self._cloud_client.reject_order_to_server(tasks[0].order_id)
        for task in tasks:
            self._cloud_tasks.pop(task.task_id, None)
