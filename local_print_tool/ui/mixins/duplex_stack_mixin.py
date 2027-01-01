# -*- coding: utf-8 -*-
"""MainWindow · 攒批 Mixin（G10b）：攒批启动续打 / 攒批模式（忙闲·云端上报·远程控制·队列窗·本机队列）。

2026-12-22 单文件巨石拆分：自 gui.py MainWindow 纯搬运（方法体零改动）。
依赖契约：只依赖 self（MainWindow 实例状态）与 gui.py 模块级名字（经 _GUI.<name> 动态读取）。
"""
from __future__ import annotations

import os
import queue
import time
from datetime import datetime, timedelta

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

class DuplexStackMixin:
    """攒批启动续打 / 攒批模式（忙闲判定·云端上报·远程控制·队列窗·本机队列）。"""

    # ---- 攒批：启动续打 ----

    def _check_pending_stack_on_startup(self):
        """启动时扫描批次目录：有"欠第 2 趟"的遗留清单就询问是否续打。"""
        try:
            root = _GUI.paths.duplex_stack_dir()
            found = _GUI.duplex_stack.find_pending_batch(root)
        except Exception as e:
            _GUI.logger.warning(f"扫描攒批批次目录失败: {e}")
            return
        if not found:
            return
        bdir, st = found
        if not st.entries:
            _GUI.duplex_stack.discard_batch(bdir)
            return
        # 对账口径：M = 第 2 趟要送（= 进纸盒里应有），T = 第 1 趟原始张数，R = 已取走。
        # ⚠ `load_manifest` **会**返回 M==0（全部取走）的清单 —— 那一叠纸已经是成品，
        #   但"谁被取走"只记在清单里，所以必须让操作员看见并确认，不能静默丢弃/当成待续打。
        present = _GUI._stack_present_sheet_count(st)
        original = _GUI._stack_original_sheet_count(st)
        taken = max(0, original - present)
        # 成品单（第 1 趟正常收尾且计划全被取走）与"异常单"要分开：M==0 时只收成品，
        # 第 1 趟失败/状态未知的单**绝不能**当成品报成功（那是把半成品收钱）。
        finished = [e for e in st.entries if self._entry_is_finished_product(e)]
        remaining = [e for e in st.entries if e not in finished]
        if present <= 0:
            self._log(f"🖐 发现一叠已全部取走的攒批纸叠：{st.count} 单 / 第 1 趟共 {original} 张"
                      f"（其中成品单 {len(finished)} 个）—— 第 2 趟无内容")
            if not finished:
                # 全部不是成品（第 1 趟都没正常收尾）：纸数不明，**必须让操作员明确三选**
                # （旧写法只弹一个"知道了"，随后就自动按失败回报 + 删清单 —— 文案说"人工核对
                #  后决定"、行为却是程序替用户决定了，而且保留选项根本没有）。
                box = _GUI.QMessageBox(self)
                box.setWindowTitle("上次的攒批只剩异常单")
                box.setIcon(_GUI.QMessageBox.Warning)
                box.setText(
                    f"磁盘上还有一叠攒批清单（{st.count} 单，第 1 趟共 {original} 张），"
                    f"但每一单的第 1 趟都没有正常收尾，且纸已被标记取走。\n\n"
                    f"无法确认顾客是否真的拿到了纸，请人工核对后再选。\n\n"
                    f"清单：{_GUI.duplex_stack.manifest_path(bdir)}")
                b_prod = box.addButton("按成品收尾（标记完成、上报成功）", _GUI.QMessageBox.AcceptRole)
                b_fail = box.addButton("按失败收尾（放弃这几单）", _GUI.QMessageBox.DestructiveRole)
                b_keep = box.addButton("先保留、稍后处理（不清清单）", _GUI.QMessageBox.RejectRole)
                box.setDefaultButton(b_keep)
                # 同样是三选长文案：按钮被压扁就剩中间几个字（见 _fit_message_box_buttons）
                _GUI._fit_message_box_buttons(box)
                box.exec()
                clicked = box.clickedButton()
                if clicked is b_prod:
                    self._log(f"✅ 人工确认：按成品收尾（{st.count} 单 / 第 1 趟共 {original} 张）")
                    self._finish_stack_entries_offline(
                        st, ok=True,
                        message="第 1 趟即成品（人工核对后确认，纸已被取走）")
                    _GUI.duplex_stack.mark_keep(bdir, False)
                    _GUI.duplex_stack.discard_batch(bdir)
                    return
                if clicked is b_fail:
                    self._log(f"⏭ 人工确认：按失败收尾（{st.count} 单）")
                    self._finish_stack_entries_offline(
                        st, ok=False,
                        message="攒批遗留：第 1 趟未正常收尾且纸已被取走，人工判失败")
                    _GUI.duplex_stack.mark_keep(bdir, False)
                    _GUI.duplex_stack.discard_batch(bdir)
                    return
                _GUI.duplex_stack.mark_keep(bdir, True)
                self._log("⏸ 保留这叠（已打「人工保留」标记，后续启动不会再自动清理它）："
                          f"{_GUI.duplex_stack.manifest_path(bdir)}")
                return
            reply = _GUI.QMessageBox.question(
                self, "上次的攒批已全部取走",
                f"这一叠纸的第 1 趟共打出 {original} 张，现在全部被标记为【已取走】"
                + (f"（另有 {len(remaining)} 单状态异常）" if remaining else "")
                + f"；{st.count} 个打印任务的第 1 趟：\n\n"
                + "\n".join(st.describe_lines()) + "\n\n"
                f"第 2 趟没有任何内容要打 —— 这些纸在第 1 趟就是成品。\n\n"
                f"「是」= 按成品收尾（这几单标记完成、上报成功、清单删除、不出纸）\n"
                f"「否」= 人工核对后先不动清单（保留下来，稍后再处理）",
                _GUI.QMessageBox.Yes | _GUI.QMessageBox.No, _GUI.QMessageBox.No)
            if reply != _GUI.QMessageBox.Yes:
                _GUI.duplex_stack.mark_keep(bdir, True)
                self._log("⏸ 保留这叠已全部取走的清单（已打「人工保留」标记，"
                          "后续启动不会再自动清理它）—— 人工核对后可在攒批队列窗里收尾："
                          f"{_GUI.duplex_stack.manifest_path(bdir)}")
                return
            self._log(f"✅ 按成品收尾：{len(finished)} 单（第 1 趟即成品）/ {original} 张")
            self._finish_stack_entries_offline(
                st, ok=True, message="第 1 趟即成品（该单的纸已被操作员取走，无需第 2 趟）")
            _GUI.duplex_stack.mark_keep(bdir, False)
            _GUI.duplex_stack.discard_batch(bdir)
            return
        self._log(f"🖐 发现未完成的攒批纸叠：{st.count} 单 / 进纸盒应有 {present} 张"
                  f"（第 1 趟共 {original} 张"
                  + (f"，已取走 {taken} 张" if taken else "") + "）"
                  f"（{st.created_at or '时间未知'}）")
        _hazards = _GUI._stack_resume_hazards(st)
        uncertain = (bool(_hazards)
                     or any(e.state != _GUI.duplex_stack.STATE_DONE for e in st.entries)
                     or st.tainted)
        detail = "\n".join(st.describe_lines())
        warn = "".join(f"\n\n⚠ {_h}" for _h in _hazards)
        warn += ("\n\n⚠ 清单里有单的第 1 趟没有正常收尾（或进程是被强杀的），"
                 "出纸槽里的纸到底有几张无法确定 —— 若页数对不上，"
                 "打第 2 趟会整叠错位，请人工核对后选择「否」放弃。" if uncertain else "")
        reply = _GUI.QMessageBox.question(
            self, "上次的攒批还没打第 2 趟",
            f"进纸盒里应有 {present} 张纸（第 1 趟共 {original} 张"
            + (f" − 已取走 {taken} 张" if taken else "")
            + f"；{st.count} 个打印任务的第 1 趟）：\n\n"
            f"{detail}{warn}\n\n"
            f"「是」= 续打第 2 趟（请先数够这 {present} 张，确认纸盘 2 里放着的就是这一整叠）\n"
            f"「否」= 放弃这一叠（按失败收尾，清单会被删除，纸请人工处理）",
            _GUI.QMessageBox.Yes | _GUI.QMessageBox.No, _GUI.QMessageBox.No)
        if reply != _GUI.QMessageBox.Yes:
            self._log(f"⏭ 放弃上次遗留的攒批纸叠（{st.count} 单 / 在叠 {present} 张）")
            self._finish_stack_entries_offline(st)
            _GUI.duplex_stack.discard_batch(bdir)
            return
        # 续打：恢复整叠并直接排入第 2 趟（顺手清掉其它遗留批次目录 —— 但"人工保留"的不动）
        _GUI.duplex_stack.mark_keep(bdir, False)      # 已在处理这一叠了，标记可以撤了
        _GUI.duplex_stack.keep_only_batch(root, bdir)
        self._stack = st
        # batch_id 必须与磁盘上那个目录名一致：_stack_batch_dir() 靠它拼路径，
        # 不一致就会去一个不存在的目录里找各单 PDF（第 2 趟直接失败）。
        self._stack.batch_id = os.path.basename(bdir)
        self._stack.printer_name = self._config.printer_name
        self._sync_stack_button()
        # 攒批不再复用「手动双面」窗：恢复后把攒批列表叫出来，第 2 趟从列表按钮发起。
        # 「🖨 打印列表自动弹出」关掉时**不叫出来**（用户明确不要自动弹），只把入口
        # 指给操作员 —— 这一叠还等着第 2 趟，别让人以为没恢复。
        if self._print_list_auto_show():
            dlg = self._ensure_stack_queue_dialog()
            self._refresh_stack_queue()
            self._show_stack_queue_dialog(dlg)
            self._log("🖐 已恢复上次的攒批纸叠，点「▶ 开始打印第 2 趟」继续（清单："
                      f"{_GUI.duplex_stack.manifest_path(bdir)}）")
        else:
            self._refresh_stack_queue()
            self._log("🖐 已恢复上次的攒批纸叠（清单："
                      f"{_GUI.duplex_stack.manifest_path(bdir)}）；"
                      "「🖨 打印列表自动弹出」已关 ⇒ 点底部「🖐 攒批 …」打开列表，"
                      "再点「▶ 开始打印第 2 趟」继续")

    def _finish_stack_entries_offline(self, st, ok: bool = False, message: str = ""):
        """收尾一个**没有活的 job 对象**的遗留纸叠（只有清单快照）。

        逐条按 task_id 回报后端：不报的话订单会一直停在 printing，
        直到后端 3 分钟/5 分钟超时机制判失败 —— 那期间顾客看到的是"正在打印"。

        `ok=False`（默认，= 放弃半成品）：按失败回报，理由沿用旧文案。
        `ok=True`（= 第 1 趟即成品，纸已被操作员取走）：按**成功**回报。
        ⚠ 两个关键闸门（少一个就会把半成品当成品收钱）：
          · `ok=True` 时只认 `_entry_is_finished_product()` 的单 —— 第 1 趟失败/状态未知的
            单一律仍按失败回报；
          · `page_count <= 0` 的一律仍按失败回报（页数未知 = 这单根本没打成、"第 1 趟即成品"
            这个说法就不成立）。
        """
        if not self._cloud_client:
            return
        for entry in st.entries:
            # ⚠ 每单算一次"这单能不能算成品"；下面每个任务按**只读**方式用它，
            #   绝不在任务循环里改写它（改写会串到同一单的下一个任务上）。
            entry_product = bool(ok) and self._entry_is_finished_product(entry)
            for t in (entry.tasks or []):
                tid = int(t.get("task_id") or 0)
                if not tid:
                    continue
                # 页数未知 = 这单根本没打成，"第 1 趟即成品"的说法不成立 → 该任务按失败回报
                task_ok = entry_product and int(t.get("page_count") or 0) > 0
                try:
                    if task_ok:
                        self._cloud_client.report_success(tid, {
                            "copies": int(t.get("copies") or 1),
                            "duplex": t.get("duplex") or "off",
                            "page_range": t.get("page_range") or "",
                            "page_count": int(t.get("page_count") or 0),
                            "is_admin_print": bool(t.get("is_admin_print", False)),
                            **({"owner_name": t.get("owner_name")} if t.get("owner_name") else {}),
                        })
                    else:
                        self._cloud_client.report_fail(
                            tid, message or "攒批纸叠被放弃（只打了第 1 趟，纸是半成品）")
                except Exception as e:
                    _GUI.logger.warning(f"遗留攒批任务 #{tid} 收尾上报异常: {e}")


    # ──────── 攒批模式（多任务合并翻纸，2026-10）────────
    #
    # 目标场景：无自动双面器的机型（HP LaserJet 1020）+ **大量小订单**。
    # 旧行为是"一个打印任务翻一次纸"，每个订单都要人跑到机器前；
    # 攒批模式把连续多个订单的第 1 趟连续打进同一叠（出纸槽），人工**一次性**确认后
    # 统一打第 2 趟 —— 一轮只翻一次纸。台账在 duplex_stack.py（纯逻辑）。
    #
    # 三条铁律（都在下面代码里落地，改这里前先读一遍）：
    # ① **出纸槽独占**：攒批期间除"攒批单的第 1 趟"以外的任何输出都会插进纸叠中间，
    #    让第 2 趟的逆序整体错位串页 ⇒ 其余打印请求一律排队（_park_print_request）。
    # ② **第 1 趟不算完成**：第 1 趟只是半成品，绝不置 job.sent / 绝不上报 print_success，
    #    否则后端与本地都会把半成品当成品（正确性 + 结算都错）。收尾统一在 _finish_stack_entries。
    # ③ **超时不自动跳过**：第 2 趟必须人把整叠搬回进纸盒才可能打；超时只变红预警。
    # ④ **每一张纸都要走第 2 趟**（2026-10-18 现场）：进纸盒里剩下的纸，**即使那一面是空白，
    #    也必须喂一遍**。绝不能"跳过空白槽位"来省纸 —— 跳过的那张纸会**留在进纸口**，
    #    下一次打印的第一张就是它（内容打到别人的纸上，且顾客的纸少了）。
    #    想少喂纸只有一条合法路径：操作员**真的把纸拿走**，并在「攒批队列」窗里登记
    #    「已取走」（`stack.toggle_taken`）—— 登记之后那张纸不再属于这一叠。

    def _stack_applicable(self) -> bool:
        """攒批模式对**当前打印机**是否适用：只对「不支持自动双面、双面需人工翻纸」的机型开放。

        自动双面的机器一次成型，多任务合并翻纸纯属多余 ⇒ 这类机型**不显示攒批入口**、也不接受
        开启（2026-10 用户要求）。判据 = 档案 auto_duplex is False（等价于 PrinterProfile.
        needs_manual_duplex；这里按属性直取，兼容验收脚本里那种只有 auto_duplex/manual_duplex
        两个属性的轻量桩）。与移动端设备列表同口径 —— 那边也只给 auto_duplex === false 的设备
        渲染攒批徽标与远程开关，服务端 _stack_needs_manual_flip 再拦一次。
        """
        try:
            return getattr(self._printer_profile(), "auto_duplex", None) is False
        except Exception as e:      # 定时器/半初始化的验收环境都要能安全调用
            _GUI.logger.debug(f"攒批适用性判定失败（按不适用处理）: {e}")
            return False

    def _stack_inapplicable_reason(self) -> str:
        """攒批**为什么**不适用（给日志 / 弹窗 / 移动端回报的同一句口径）。

        「不适用」有两种完全不同的原因，旧写法糊成一句「支持自动双面（或双面能力未确认）」，
        读日志的人无从判断"该去盖章"还是"本来就无需求"。这里按档案三态如实分说：
          · auto_duplex is True  → 机器确实支持自动双面，攒批对它是多余的；
          · 其余（None / 读不到）→ 能力未确认，攒批只对已确认需人工翻纸的机型开放。
        """
        queue = (self._config.printer_name or "（系统默认打印机）")
        try:
            ad = getattr(self._printer_profile(), "auto_duplex", None)
        except Exception:
            ad = None
        if ad is True:
            return f"「{queue}」已确认支持自动双面（双面一次成型，不需要攒批）"
        return (f"「{queue}」的双面能力未确认（攒批只对「已确认不支持自动双面、"
                f"双面需人工翻纸」的机型开放；请先用「选项 → 设置… → 打印机双面能力」盖章）")

    def _stack_mode_on(self) -> bool:
        """攒批模式**当前是否真的生效**：配置开着 + 当前打印机确实需要攒批。

        配置里的 duplex_stack_mode 只是用户的偏好（换回需人工翻纸的老机型时自动恢复），
        自动双面的机器上它既不显示也不生效（2026-10 用户要求）。
        """
        return bool(getattr(self._config, "duplex_stack_mode", False)) and self._stack_applicable()

    def _set_stack_checkbox(self, checked: bool):
        """同步/回滚攒批复选框的显示态（屏蔽信号，避免再触发一次切换）。"""
        chk = getattr(self, "_chk_stack_mode", None)
        if chk is None:
            return
        chk.blockSignals(True)
        chk.setChecked(bool(checked))
        chk.blockSignals(False)

    # ── 攒批模式：忙闲判定 + 云端上报 + 远程控制（2026-10）────────────────────────
    # 移动端可以看/改本机的「🖐 攒批模式」，硬前提是**打印机空闲**。
    # 忙 = 正在打印（普通批次 / 攒批第 1 趟 / 整叠第 2 趟）或 有活等在那儿
    # （出纸槽里还有没打第 2 趟的纸叠 / 攒批排队 / 自动打印补打队列）。
    # 本地勾选框与移动端下发走**同一道闸门**（_stack_busy_reason），两侧都拦、提示同样口径。

    def _stack_busy_reason(self, skip_entries: bool = False) -> str:
        """攒批模式能否改动的前置：返回 "" = 空闲可改；非空 = 忙的原因（给用户看）。

        全部 getattr 兜底 + 整体 try：本方法会被 2 秒定时器调用，而 GUI 验收脚本里存在
        「MainWindow 只初始化了一半」的场景 —— 不能因为缺一个属性就把异常抛进 Qt 事件循环。

        `skip_entries=True`：忽略"出纸槽里还有一叠等第 2 趟"这一条。只给**关闭**攒批模式
        用（那时会先弹三选确认：保留纸叠照样可以关模式）；其余调用方保持默认口径。
        """
        try:
            worker = getattr(self, "_worker", None)
            if worker is not None and worker.isRunning():
                return "正在打印"
            flush = getattr(self, "_stack_flush_worker", None)
            if flush is not None and flush.isRunning():
                return "正在打印整叠的第 2 趟"
            stack = getattr(self, "_stack", None)
            if (not skip_entries) and stack is not None and getattr(stack, "entries", None):
                return (f"出纸槽里有 {stack.total_sheets} 张纸还没打第 2 趟"
                        f"（{stack.count} 单，等人工翻纸）")
            wait = getattr(self, "_stack_wait", None) or []
            if wait:
                return f"有 {len(wait)} 个打印请求在排队等这一叠打完"
            entry_wait = getattr(self, "_stack_entry_wait", None) or []
            if entry_wait:
                return (f"有 {len(entry_wait)} 个攒批单在排队等上一单的第 1 趟打完"
                        f"（随后会自动接着打）")
            retry = getattr(self, "_auto_print_retry", None) or []
            if retry:
                return f"有 {len(retry)} 个订单在补打队列里等打印机空出来"
        except Exception as e:      # 定时器路径绝不能抛；异常时按"空闲"放行（设备端还会再自查）
            _GUI.logger.debug(f"攒批忙闲判定失败（按空闲处理）: {e}")
        return ""

    def _report_stack_state(self, note: str = "", request_id: str = "",
                            intent_applied: bool | None = None):
        """把本机攒批模式 + 忙闲报给云端（移动端据此显示状态、判断能否远程切换）。

        `request_id`/`intent_applied`（2026-11 需求 2）只在答复"离线期望"时才给：
        True=期望已生效，False=这次没执行（云端保留期望下次再试），默认 None=常规心跳。
        """
        cc = getattr(self, "_cloud_client", None)
        if cc is None or not hasattr(cc, "report_stack_state"):
            return
        args = (self._stack_mode_on(), bool(self._stack_busy_reason()), note)
        try:
            cc.report_stack_state(*args, request_id=request_id, intent_applied=intent_applied)
        except TypeError:
            # 兼容只有 3 参签名的旧客户端 / 验收脚本里的 stub（新字段它们不认识）
            try:
                cc.report_stack_state(*args)
            except Exception as e:
                _GUI.logger.debug(f"上报攒批状态失败: {e}")
        except Exception as e:
            _GUI.logger.debug(f"上报攒批状态失败: {e}")

    def _stack_state_tick(self):
        """定时（2s）比对攒批模式 + 忙闲，**变化才上报** —— 移动端状态随之实时刷新。

        顺带做一道**防呆兜底**：排队里还有请求、纸叠是空的、也没在打印 ⇒ 这些请求现在
        一定放得出去（准入只看容量），不必等某个"纸叠收尾"事件来叫醒它们。
        2026-10-28 现场就是缺这一步：请求被停在队列里，而那张纸叠是**空的**，
        永远不会有收尾事件 ⇒ 点了「开始打印」不出纸、也关不掉攒批模式。
        """
        try:
            sig = (self._stack_mode_on(), self._stack_busy_reason())
            if sig != getattr(self, "_last_stack_sig", None):
                self._last_stack_sig = sig
                self._report_stack_state()
        except Exception as e:      # 定时器路径绝不能抛
            _GUI.logger.debug(f"攒批状态心跳失败: {e}")
        # 兜底放行（见文档串）：只在"有排队 + 纸叠空 + 没在打"时动，条件不成立就什么都不做
        try:
            queued = bool(getattr(self, "_stack_wait", None)
                          or getattr(self, "_stack_entry_wait", None))
            # `_stack_flush_worker is None`：整叠第 2 趟刚打完、正在收尾的那一小段里
            # 新请求仍该排队（出纸槽还是那一叠），别在收尾前抢跑。
            if (queued and not self._stack_busy() and not self._stack.entries
                    and self._stack_flush_worker is None):
                self._flush_stack_queues_as_normal()
        except Exception as e:
            _GUI.logger.debug(f"攒批排队兜底放行失败: {e}")
        # 本机队列（第三块）：复用这个 2 秒心跳刷新，**不新起定时器**；内容没变时
        # 对话框内部按签名早退，不会每 2 秒重建表格闪一下。
        # 底栏读数（🖨 打印中 N · 排队 M）也要跟着走：只在状态变化时才刷的
        # `_sync_stack_button()` 在"一直打"的不变状态里不会动，读秒就会冻住。
        # ⚠ 这两步都在事件循环里碰常驻窗（`_sync_stack_list_visible` 直接摸对话框对象），
        #   而退出流程已经 hide + deleteLater 过它们、取消退出又会让事件循环活下来
        #   （2026-12-01：每 2 秒一条 `StackQueueDialog already deleted` 刷了 137 条）。
        #   定时器路径绝不能抛 —— 降级成 debug，心跳下一轮照跑。
        try:
            self._sync_local_queue()
            self._sync_stack_button()
        except Exception as e:
            _GUI.logger.debug(f"攒批心跳刷新失败: {e}")

    def _on_remote_stack_mode(self, enable: bool, by: str = "",
                              intent_request_id: str | None = None):
        """（主线程）移动端下发的攒批模式切换。执行前**再自查一次**适用性与忙闲。

        适用性与服务端 `_stack_needs_manual_flip` 同口径：只对「不支持自动双面、需人工翻纸」的
        机型放行 —— 服务端镜像可能过期（用户刚把打印机换成自动双面的那台），设备端必须自己再拦一次。

        2026-11 需求 2：`intent_request_id is not None` ⇒ 这是**离线时期望值的上线补发**
        （云端 `set_stack_mode` 带 reason=offline_intent）。这种指令先跟本地
        `duplex_stack_mode` 比对：一致就只回报（intent_applied=True），不一致才走既有切换
        路径（忙闸门一个字不改，拒绝时回报 intent_applied=False，云端保留期望下次再试）。
        """
        want = bool(enable)
        intent = intent_request_id is not None
        rid = intent_request_id or ""
        tag = "[stack_intent] " if intent else ""
        if want and not self._stack_applicable():
            why = self._stack_inapplicable_reason()
            self._log(f"{tag}📱 移动端请求开启「🖐 攒批模式」被拒：{why}")
            self._report_stack_state(f"未执行：{why}", request_id=rid,
                                     intent_applied=False if intent else None)
            return
        if intent and bool(getattr(self._config, "duplex_stack_mode", False)) == want:
            # 本地配置已经是期望值 —— 这条补发唯一要做的事就是让云端知道"落地了"
            self._log(f"[stack_intent] 云端期望攒批={'开' if want else '关'}，"
                      f"本地配置一致 → 无需切换，回报已生效")
            self._report_stack_state(
                f"已与云端一致（本地攒批模式{'已开' if want else '已关'}）",
                request_id=rid, intent_applied=True)
            return
        has_entries = bool(getattr(getattr(self, "_stack", None), "entries", None))
        if (not want) and (not has_entries) and (not self._stack_busy()):
            # 与本地开关同口径：只剩排队的请求不算"忙"，关掉后立刻按普通打印放行
            self._log(f"{tag}📱 移动端关闭「🖐 攒批模式」{f'（操作者：{by}）' if by else ''}")
            self._apply_stack_mode(False, source="移动端", request_id=rid, intent=intent)
            self._flush_stack_queues_as_normal()
            return
        busy = self._stack_busy_reason()
        if busy:
            if intent:
                self._log(f"[stack_intent] 设备忙（{busy}），暂不切换，云端会保留期望下次再试")
            else:
                self._log(f"📱 移动端请求{'开启' if want else '关闭'}「🖐 攒批模式」被拒："
                          f"打印机正忙（{busy}）")
            self._report_stack_state(f"打印机正忙（{busy}），未执行", request_id=rid,
                                     intent_applied=False if intent else None)
            return
        if want == self._stack_mode_on():
            self._log(f"{tag}📱 移动端请求的攒批模式与当前一致，无需改动")
            self._report_stack_state(f"状态未变（已是{'开启' if want else '关闭'}）",
                                     request_id=rid,
                                     intent_applied=True if intent else None)
            return
        who = f"（操作者：{by}）" if by else ""
        self._log(f"{tag}📱 移动端{'开启' if want else '关闭'}「🖐 攒批模式」{who}")
        self._apply_stack_mode(want, source="移动端", request_id=rid, intent=intent)

    def _on_remote_stack_intent(self, enable: bool, by: str = "", request_id: str = ""):
        """（主线程）云端补发的「离线期望」→ 转给统一入口，带上 request_id 以便回报配对。"""
        self._on_remote_stack_mode(enable, by, intent_request_id=request_id or "offline")

    @staticmethod
    def _stack_pending_from_state(state) -> tuple | None:
        """从 printer_state / register 回包中取"云端待落地的攒批期望"。

        返回 (enable, by, request_id)；没有待落地期望 → None。
        兼容两种字段名（`stack_pending` / `stack_intent`）与两种形态：
        bool（只有开/关）或 dict（{"enable"/"mode", "by", "request_id"}）。
        顺序即优先级：先看 stack_pending，再兜底 stack_intent。
        """
        if not isinstance(state, dict):
            return None
        for key in ("stack_pending", "stack_intent", "stack_mode_pending"):
            if key not in state:
                continue
            raw = state.get(key)
            if raw is None or raw is False:
                continue
            if isinstance(raw, dict):
                if raw.get("enable") is None and raw.get("mode") is None:
                    continue
                return (bool(raw.get("enable", raw.get("mode"))),
                        str(raw.get("by") or ""), str(raw.get("request_id") or ""))
            return (bool(raw), str(state.get("stack_pending_by") or ""),
                    str(state.get("stack_pending_request_id") or ""))
        return None

    def _reconcile_stack_intent(self, state=None):
        """连接建立后 / 收到接单状态时，把云端"离线期望"对账一次（2026-11 需求 2）。

        不新造 HTTP 轮询：期望值只会跟着 `printer_state`（或 register 回包）到设备，
        服务端没推就什么都不做（它会在连通后用 `set_stack_mode reason=offline_intent` 补发）。
        同一条期望只处理一次（`_stack_intent_sig`）：心跳反复推同一个 stack_pending 时
        不会每 2 秒刷一遍日志、也不会把"设备忙被拒"变成死循环；断开连接时清空该记号，
        重连后允许再试一次。
        """
        try:
            if state is None:
                # 没带参数（连接建立时调用）→ 用缓存/客户端记着的最后一份接单状态
                state = getattr(self, "_cloud_printer_state_cache", None)
            if state is None:
                state = getattr(getattr(self, "_cloud_client", None), "last_printer_state", None)
            pending = self._stack_pending_from_state(state)
            if pending is None:
                # 没有待落地期望：什么都不做。记号**不**在这里清 —— 服务端清掉期望后
                # 同一个 request_id 不该再被处理一遍；重连（connection_changed(False)）
                # 或换一个新 request_id 才会重新尝试。
                return
            enable, by, rid = pending
            sig = (bool(enable), rid or by)
            if sig == getattr(self, "_stack_intent_sig", None):
                return          # 同一条期望已经处理过
            self._stack_intent_sig = sig
            local = bool(getattr(self._config, "duplex_stack_mode", False))
            self._log(f"[stack_intent] 上线对账：云端期望攒批={'开' if enable else '关'}"
                      f"{f'（操作者：{by}）' if by else ''}，本地={'开' if local else '关'}"
                      f" → {'一致，直接回报' if local == bool(enable) else '需要切换'}")
            self._on_remote_stack_mode(enable, by, intent_request_id=rid or "reconcile")
        except Exception as e:     # 信号/定时器路径绝不能抛
            _GUI.logger.debug(f"[stack_intent] 上线对账失败: {e}")

    def _uses_manual_duplex_job(self, job) -> bool:
        """单个任务是否要"程序自己分两趟 + 人工翻纸"（与 PrintWorker._uses_manual_duplex 同口径）。

        单页硬闸门（2026-10-17 现场事故）：有效页数 == 1 ⇒ False —— 1 页文件双面没有
        意义（配对需要 2 页），进了手动双面批次/攒批单只会白配一张空白占位纸。它照旧
        按单面直打（攒批模式下若同单里还有真正的双面文件，仍随整单入叠，见
        `_print_stack_pass1`）。页数未知(0) 不当成 1 页（旧行为不变）。"""
        p = self._printer_profile()
        if self._job_is_single_page(job):
            return False
        if (getattr(job, "duplex", "off") or "off") == "on" and self._job_simplex_pages(job):
            # 「封面单独打印」：相邻两页不再配对，只有程序自己分两趟才对得上纸（同
            # PrintWorker._uses_manual_duplex 的口径）。
            return True
        return bool((getattr(job, "duplex", "off") or "off") == "on"
                    and p.auto_duplex is False and p.manual_duplex)

    def _job_simplex_pages(self, job) -> set[int]:
        """任务勾选「封面单独打印」时要单面打的页（与页码范围求交后的集合）。"""
        if not getattr(job, "simplex_enabled", False):
            return set()
        n = int(getattr(job, "page_count", 0) or 0)
        if n <= 0:
            return set()
        try:
            return _GUI.simplex_page_set(getattr(job, "page_range", "") or "", n,
                                    getattr(job, "simplex_pages", "") or "")
        except Exception:
            return set()

    def _stack_has_work(self) -> bool:
        """是否有纸叠正在累积 / 正在打第 2 趟（该状态下出纸槽被独占）。"""
        return bool(self._stack.entries) or self._stack_flush_worker is not None

    def _stack_busy(self) -> bool:
        return bool((self._worker is not None and self._worker.isRunning())
                    or (self._stack_flush_worker is not None
                        and self._stack_flush_worker.isRunning()))

    def _sync_stack_button(self):
        """刷新攒批控件的显隐/显示态（换打印机、开关切换、纸叠变化都要调）。

        · 复选框：**只对「不支持自动双面、需人工翻纸」的机型显示** —— 自动双面的机器不需要攒批
          （隐藏时显示态归零；配置里的偏好留着，换回需翻纸的机型自动恢复）；
        · 底部入口：**只在有纸叠（等第 2 趟的纸）时出现**，文字带 `N张/M单（已取走 R）`；
          空纸叠一律隐藏（2026-10-21 用户要求）—— 列表窗随模式常驻，再挂一个光秃秃的
          「🖐 攒批」只会被读成"第二个开关"，点了也只是把已经开着的窗抬到最前；
        · 攒批列表：模式开启时**常驻**（2026-10-20 用户要求，见 `_sync_stack_list_visible`）。
        """
        applicable = self._stack_applicable()
        chk = getattr(self, "_chk_stack_mode", None)
        if chk is not None:
            chk.setVisible(applicable)
            self._set_stack_checkbox(self._stack_mode_on())
        # 攒批列表跟着刷（开关切换 / 纸叠变化 / 取走与放回 / 排队变化都要立刻对上）——
        # 存在才刷；该不该出现由 _sync_stack_list_visible 决定（不抢焦点）。
        self._sync_stack_list_visible()
        btn = getattr(self, "_btn_stack", None)
        if btn is None:
            return
        stack = getattr(self, "_stack", None)
        entries = bool(getattr(stack, "entries", None)) if stack is not None else False
        # 本机队列读数（打印机忙时第二/第三个任务也要看得见；空纸叠 + 空队列才隐藏）
        try:
            _active, _waiting = self._local_queue_counts()
        except Exception:
            _active, _waiting = 0, 0
        if entries:
            present = _GUI._stack_present_sheet_count(stack)
            taken = max(0, _GUI._stack_original_sheet_count(stack) - present)
            btn.setText(f"🖐 攒批 {present}张/{stack.count}单"
                        + (f"（已取走 {taken}）" if taken else "")
                        + (f" · 🖨 打印中 {_active} · 排队 {_waiting}"
                           if (_active or _waiting) else ""))
            btn.setVisible(True)
        elif _active or _waiting:
            # 空纸叠但本机还有活：入口保留，读数就是"打印机在忙什么"
            btn.setText(f"🖨 打印中 {_active} · 排队 {_waiting}")
            btn.setVisible(True)
        else:
            # 空纸叠不占位：列表窗是常驻的，这个入口只在真有纸压进出纸槽时才需要
            btn.setText("🖐 攒批列表")
            btn.setVisible(False)

    def _on_stack_mode_toggled(self, checked: bool):
        """本地勾选框：先过**适用性**与**忙闲**两道闸门，再真正切换（2026-10）。

        适用性 = 当前打印机确实需要攒批（不支持自动双面）；不适用时复选框本就不显示，
        真被点到也只提示、绝不回写（与移动端下发、服务端 _stack_needs_manual_flip 同口径）。

        **关闭时若纸叠还没打第 2 趟**（2026-10-21 用户要求）：不再像旧版那样直接回滚 +
        一句"打印机正忙"，而是弹三选确认 ——「保留纸叠并关掉模式」/「放弃整叠（按失败收尾）」
        /「取消」。旧行为把"关模式"整件事堵死，用户根本没法选择；而一句忙提示也说不清
        "关掉会不会把订单弄失败"（事实是：保留就不失败，放弃才失败）。
        正在打印 / 有排队 / 有补打队列时仍然硬拦（那是真的忙，不是"有一叠在等翻纸"）。
        """
        want = bool(checked)
        if want and not self._stack_applicable():
            self._set_stack_checkbox(False)
            # 两种"不适用"的原因完全不同 —— 统一走 `_stack_inapplicable_reason()`
            # （与移动端被拒时的日志/回报同一句口径），不再把两种原因糊成一句。
            why = self._stack_inapplicable_reason()
            self._log(f"⚠ 攒批模式不适用：{why}")
            msg = (why + "\n\n攒批（多任务合并翻纸）只对「无自动双面器、双面需人工翻纸」"
                          "的机型有意义。")
            from PySide6.QtWidgets import QMessageBox
            QMessageBox.information(self, "攒批模式", msg)
            return
        if want == self._stack_mode_on():
            return
        has_entries = bool(getattr(getattr(self, "_stack", None), "entries", None))
        if (not want) and has_entries:
            other = self._stack_busy_reason(skip_entries=True)
            if other:
                self._set_stack_checkbox(self._stack_mode_on())
                self._log(f"⚠ 打印机正忙（{other}）—— 空闲后才能关闭「🖐 攒批模式」")
                from PySide6.QtWidgets import QMessageBox
                QMessageBox.information(self, "攒批模式",
                                        f"打印机正忙（{other}）。\n\n空闲后才能关闭攒批模式。")
                return
            choice = self._confirm_stack_close("关闭攒批模式")
            if choice == "":
                self._set_stack_checkbox(self._stack_mode_on())
                self._log("🖐 已取消关闭攒批模式 —— 纸叠原样保留，可以继续打第 2 趟")
                return
            # 先关模式再决定纸叠：关掉后新请求不会再入叠；不这样的话，下面"放弃整叠"
            # 顺手放行排队请求时，那单会跟着进一叠新模式已经关掉的纸叠。
            self._apply_stack_mode(False, source="本地")
            if choice == "abandon":
                self._on_stack_abandon(interactive=False)
            else:
                self._log(f"🖐 攒批模式已关闭，但纸叠保留（{self._stack.count} 单 / "
                          f"{self._stack_present_sheets()} 张纸仍未打第 2 趟）——"
                          f"列表里随时可以继续")
            return
        # 关闭模式时，"只剩排队中的请求"（纸叠空、也没在打）**不能**当成"打印机正忙"把人
        # 锁死：2026-10-28 现场就是这么被卡住的 —— 点了「开始打印」不出纸，想关攒批又被
        # 拒绝，只能强关程序。关掉后立刻把这些请求按普通流程打出去（顺序不变、不丢单）。
        if (not want) and (not has_entries) and (not self._stack_busy()):
            self._apply_stack_mode(False, source="本地")
            self._flush_stack_queues_as_normal()
            return
        busy = self._stack_busy_reason()
        if busy:
            # 回滚勾选（不触发信号）并提示原因 —— 与移动端下发同口径的拦截
            self._set_stack_checkbox(self._stack_mode_on())
            verb = "开启" if want else "关闭"
            self._log(f"⚠ 打印机正忙（{busy}）—— 空闲后才能{verb}「🖐 攒批模式」")
            from PySide6.QtWidgets import QMessageBox
            QMessageBox.information(self, "攒批模式",
                                    f"打印机正忙（{busy}）。\n\n空闲后才能{verb}攒批模式。")
            return
        self._apply_stack_mode(want, source="本地")

    def _apply_stack_mode(self, enable: bool, source: str = "本地",
                          request_id: str = "", intent: bool = False):
        """真正切换攒批模式（本地勾选框与移动端指令共用）：落盘 + 同步 UI + 上报云端。

        调用方已保证 `_stack_applicable()`（当前机型确实需要攒批）—— 本方法只管落盘与显示。
        `request_id`/`intent`（2026-11 需求 2）：这条切换是在答复云端"离线期望"时回带 id，
        并回报 intent_applied=True（云端据此清掉待落地期望）。
        """
        enable = bool(enable)
        self._config.duplex_stack_mode = enable
        self._save_config()
        self._set_stack_checkbox(enable)
        # 开关是**明示**操作：允许列表重新出现（操作员之前的"收起"到此为止）
        self._stack_list_user_closed = False
        if enable:
            self._log("🖐 攒批模式已开启：需手动双面的打印请求不再各自翻纸，"
                      "第 1 趟连续堆进出纸槽，人工一次性确认后打整叠第 2 趟")
            prof = self._printer_profile()
            if not getattr(prof, "manual_duplex", False):
                self._log(f"⚠ 打印机「{self._config.printer_name}」已确认不支持自动双面，"
                          f"但还没有手动双面档案（两趟页序）——攒批对它暂不生效"
                          f"（普通打印照旧；请先用实机校准建好该队列的手动双面参数）")
            self._log(f"   出纸槽容量阈值 {self._stack.capacity} 张，"
                      f"第 2 趟等待 {self._stack.warn_after_sec // 60} 分钟后变红预警（不自动跳过）")
        else:
            self._log("🖐 攒批模式已关闭（普通打印照旧）")
            if self._stack.entries:
                self._log(f"⚠ 但出纸槽里还有 {self._stack.total_sheets} 张纸的攒批未打第 2 趟 ——"
                          f"在打完/放弃这一叠之前，其它打印请求仍会排队")
        self._sync_stack_button()
        self._refresh_stack_dialog()
        # 立刻上报 + 刷新变化基线（不等下一次 tick）
        self._last_stack_sig = (self._stack_mode_on(), self._stack_busy_reason())
        self._report_stack_state(
            f"攒批模式已{'开启' if enable else '关闭'}"
            + ("（来自移动端）" if source == "移动端" else ""),
            request_id=request_id,
            intent_applied=True if intent else None)

    def _on_stack_button(self):
        """点底部「🖐 攒批 N张/M单」：叫出**攒批列表**（常驻窗；模式开启时它本就在）。

        列表左侧＝已攒的文件（第 1 趟已打、等第 2 趟），右侧＝还在排队的文件 —— 见
        `StackQueueDialog`。**第 2 趟也从这个列表发起**（底部「▶ 开始打印第 2 趟」→
        数纸确认 → 打整叠；「⏭ 放弃整叠」同处），攒批不再复用「手动双面」窗。

        入口**只在有纸叠时出现**（2026-10-21 用户要求，`_sync_stack_button`），所以从界面
        点进来的这一刻一定有纸；它此刻的实质作用就两件：① 把操作员**主动收起**过的列表
        重新叫出来（`_stack_list_user_closed` 清零，否则不再自动弹回）；② 在日志里报一句
        「几单 / 第 2 趟要送多少张」。下面的空纸叠分支是防御（理论上点不到）。
        """
        if self._stack_busy():
            # 第 1 趟/整叠第 2 趟正在打：**日志要说清正在打哪一趟**（现场据此判断
            # "还要等多久 / 现在能不能动纸"），列表照样打开（按钮由 render 置灰）。
            _flushing = (self._stack_flush_worker is not None
                         and self._stack_flush_worker.isRunning())
            self._log("🖐 打印机正在打"
                      + ("整叠第 2 趟" if _flushing else "某一单的第 1 趟")
                      + "，打完再决定下一步（列表里可看进度，按钮已置灰）")
        dlg = self._ensure_stack_queue_dialog()
        self._stack_list_user_closed = False     # 明示点入口 ⇒ 让它出现
        self._refresh_stack_queue()
        self._show_stack_queue_dialog(dlg)
        if not self._stack.entries:
            # 防御分支：入口在空纸叠时已隐藏（2026-10-21），正常点不到这里 —— 真被程序内部
            # 调到也照旧把列表打开（右栏「等待打印」还有内容可看）+ 一条轻提示，
            # 绝不静默什么都不做。
            note = ("🖐 攒批列表：当前没有已攒的纸叠（攒批模式：已开启）"
                    if self._stack_mode_on() else
                    "🖐 攒批列表：当前没有已攒的纸叠（攒批模式未开启）")
            self._log(note)
            bar = getattr(self, "_status_bar", None)
            if bar is not None:
                # showMessage 只**临时覆盖**左侧普通部件，不动 `_status_label` 的进度文案
                bar.showMessage(note, 4000)
            return
        self._log(f"🖐 攒批列表：{self._stack.count} 单 / 第 2 趟要送 "
                  f"{self._stack_present_sheets()} 张纸"
                  + (f"（第 1 趟共 {self._stack_original_sheets()} 张，"
                     f"已取走 {self._stack_taken_sheets()} 张）"
                     if self._stack_taken_sheets() else ""))

    def _stack_detail_text(self) -> str:
        present = self._stack_present_sheets()
        original = self._stack_original_sheets()
        taken = max(0, original - present)
        lines = []
        if present <= 0:
            lines.append("✅ 第 2 趟无内容：这一叠全部是单面成品（第 1 趟已打完），"
                         "点「开始第 2 趟」不会出纸 —— 直接按成品收尾。")
        else:
            lines.append(f"出纸槽里应有 {present} 张纸"
                         f"（{self._stack.count} 个打印任务的第 1 趟"
                         + (f"；第 1 趟共 {original} 张，已取走 {taken} 张" if taken else "")
                         + "）：")
        lines.extend(self._stack.describe_lines())
        lines.append("")
        lines.append("翻纸三步（原文来自 HP 驱动「双面打印说明」弹窗）：")
        lines.append("  1. 不改变方向，从出纸槽中取出整叠纸（不要丢弃空白页面）。")
        lines.append("  2. 保持相同方向，把整叠插入纸盘 2，使已打印面朝下（不翻面、不重排）。")
        lines.append("  3. 点「开始第 2 趟」——程序会先要你核对张数，再按各单的逆序打完整叠。")
        lines.append("⚠ 进纸盒里的纸必须与上面登记的张数一致：少一张/多一张都会让整叠错位"
                     "（后面每一张的背面都会串到别的页上）。")
        if self._stack.tainted:
            lines.append("")
            lines.append(f"⚠ 本叠存疑：{self._stack.taint_reason}")
        if self._stack_wait:
            lines.append("")
            lines.append(f"⏸ 另有 {len(self._stack_wait)} 个打印请求在排队等这一叠打完：")
            for req in self._stack_wait[:5]:
                lines.append(f"  · {req.get('reason', '')}")
        return "\n".join(lines)

    def _new_stack_batch(self) -> str:
        """开一批新纸叠目录（清单 + 各单合并 PDF），并清理上一批的残留。"""
        root = _GUI.paths.duplex_stack_dir()
        batch_id = self._stack.new_batch()
        bdir = _GUI.duplex_stack.batch_dir(root, batch_id)
        os.makedirs(bdir, exist_ok=True)
        self._stack.printer_name = self._config.printer_name
        prof = self._printer_profile()
        self._stack.first = prof.first or _GUI.manual_duplex.FIRST_ODD
        self._stack.reverse_second = bool(prof.reverse_second)
        # 容量/预警阈值也按当前档案刷新：一叠一个新批次，改档案后新批次即生效
        self._stack.capacity = _GUI.duplex_stack.clamp_capacity(prof.stack_capacity)
        self._stack.warn_after_sec = _GUI.duplex_stack.clamp_warn_after(prof.stack_warn_after_sec)
        _GUI.duplex_stack.save_manifest(bdir, self._stack)
        return bdir

    def _stack_batch_dir(self) -> str:
        if not self._stack.batch_id:
            return ""
        return _GUI.duplex_stack.batch_dir(_GUI.paths.duplex_stack_dir(), self._stack.batch_id)

    def _park_print_request(self, flat_jobs: list, tab_key: str | None, reason: str) -> bool:
        """把一次打印请求排队，等当前纸叠打完再放行（出纸槽独占，见铁律①）。"""
        if not flat_jobs:
            return True
        key = tab_key or ""
        for req in self._stack_wait:
            # 同一标签页的**同一批 job 对象**已经排在队里 ⇒ 不再压第二条。旧写法没有这道
            # 去重：现场连点两次「开始打印」就排了两条（2026-10-28 13:34:55 / 13:35:22），
            # 一旦真被放行，同一批文件会打两遍 —— 白花纸和白花钱。
            if (req.get("tab_key") or "") == key and req.get("_job_ids") == {id(j) for j in flat_jobs}:
                req["reason"] = reason
                self._log("⏸ 这一单已经在排队等纸叠打完（同一批文件），不用重复点")
                self._refresh_tab_display()
                self._refresh_stack_dialog()
                return True
        self._stack_wait.append({
            "jobs": list(flat_jobs),
            "tab_key": key,
            "reason": reason,
            "_job_ids": {id(j) for j in flat_jobs},
        })
        names = "、".join((j.display_name or os.path.basename(j.file_path or ""))
                          for j in flat_jobs[:3])
        more = f" 等 {len(flat_jobs)} 个文件" if len(flat_jobs) > 3 else ""
        self._log(f"⏸ 已排队（等当前纸叠打完第 2 趟）：{reason} —— {names}{more}")
        self._sync_stack_button()
        self._refresh_tab_display()   # 按钮「⏳ 已排队」+ 标签页徽标立刻可见
        self._refresh_stack_dialog()
        return True

    def _drain_stack_wait_queue(self):
        """纸叠打完（或放弃）后，把排队的请求依次放行。

        只放到"纸叠重新开始累积"或队列空为止：一旦又收了一单进叠，
        出纸槽再次被独占，后面的继续排队（容量/方向也在这里再次判定）。
        """
        _sig_before = [(r.get("tab_key"), id(r)) for r in self._stack_wait]
        guard = 0
        while self._stack_wait and not self._stack_busy() and guard < 200:
            guard += 1
            req = self._stack_wait[0]
            if not self._can_start_request_now(req.get("jobs") or []):
                break
            self._stack_wait.pop(0)
            jobs = [j for j in (req.get("jobs") or []) if not getattr(j, "sent", False)]
            if not jobs:
                continue
            self._log(f"▶ 纸叠已处理完，放行排队请求（{len(jobs)} 个文件）")
            if not self._start_print_worker(list(jobs), tab_key=req.get("tab_key") or None,
                                            interactive=False, continuation=True):
                # 启动失败（如打印机忙/取号中）→ 放回队首，下次再试
                self._stack_wait.insert(0, req)
                break
        # 排队可能刚被放行/丢弃 → 按钮与徽标要跟着回到真实状态（别停在「⏳ 已排队」）。
        # 只在队列**真的变了**时刷：本方法会被 2 秒兜底心跳反复调用，无条件刷新会把
        # 正在输入的备注框按旧值回写一遍（`_load_remark_editor` 只在文字不同时覆盖）。
        if [(r.get("tab_key"), id(r)) for r in self._stack_wait] != _sig_before:
            self._refresh_tab_display()

    def _flush_stack_queues_as_normal(self) -> int:
        """把攒批排队里的请求按**普通打印**放行（关掉攒批模式、或纸叠已空时的兜底）。

        两类队列都收：「等上一单第 1 趟」的 `_stack_entry_wait` 原样搬进 `_stack_wait`，
        再走同一个 drain —— 顺序不变、不丢单。攒批模式已关 / 纸叠已空时 `_stack_gate` 会
        判 "normal"，这些请求就按普通流程打出去（不再进叠）。返回放行了几条。
        """
        entries = list(getattr(self, "_stack_entry_wait", None) or [])
        if entries:
            try:
                self._stack_entry_wait.clear()
            except AttributeError:
                self._stack_entry_wait = []
            self._stack_wait.extend(entries)
        before = len(self._stack_wait)
        # 这里**刻意不打日志**：本方法也可能被 2 秒定时器反复调用，而真正放行时
        # `_drain_stack_wait_queue` 自己会为每个请求写一条 —— 在这里再写就成了刷屏。
        self._drain_stack_wait_queue()
        return before

    def _can_start_request_now(self, jobs: list) -> bool:
        """这批请求现在能不能开打（不实际启动，只看纸叠准入）。

        空叠永远能开；非空叠只有"需手动双面且装订方向一致且容量够"的单能接着堆，
        其余一律继续排队。
        """
        if not jobs:
            return True
        needs_flip = any(self._uses_manual_duplex_job(j) for j in jobs)
        if not needs_flip:
            return self._can_start_request_now_bypass(jobs)
        return self._admit_stack_entry(jobs)[0]

    def _can_start_request_now_bypass(self, jobs: list) -> bool:
        """不需手动双面的请求（单面/自动双面）：纸叠非空就不能放行。

        空叠时它们照旧直接打（正常路径）；一旦纸叠开始累积，出纸槽被这一叠独占，
        它们的纸会插进纸叠中间把第 2 趟的逆序整体顶错（铁律①）。
        """
        return not self._stack.entries

    def _request_rotate(self, jobs: list) -> tuple[bool, bool, str]:
        """本请求的第 2 趟旋转补偿 → (是否可用, 名义旋转值, 说明)。

        ⚠ 别把"旋转值"当成功标志用：`rotate=False`（短边不补偿）是**合法值**。

        ⚠ **混排长短边不再算"不可用"**（2026-10-28）：第 2 趟的 180° 早就是逐张纸的
        （`FilePlan.second_rotate` → `print_plan_pass` 的 rotate_slots），一叠里长边/短边
        可以混排。旧实现把混排判成"不可用"→ 请求被丢进排队的死胡同：纸叠是空的，
        没有任何收尾事件能放行它（2026-10-28 现场：点「开始打印」不出纸、还关不掉攒批）。
        返回值里的 rotate 只作"本叠名义方向"（日志/旧清单兜底），不参与裁决。
        """
        duplex_jobs = [j for j in jobs if self._uses_manual_duplex_job(j)]
        if not duplex_jobs:
            return True, True, ""
        vals = {self._rotate_for_job(j) for j in duplex_jobs}
        note = ("本单混排长边/短边装订：第 2 趟按各文件自己的装订方向逐张纸补偿"
                if len(vals) > 1 else "")
        return True, bool(next(iter(vals))), note

    def _rotate_for_job(self, job) -> bool:
        """本任务第 2 趟要不要旋转 180°：纸路径实测值 × 装订方向（与 worker 同口径）。"""
        p = self._printer_profile()
        return _GUI.manual_duplex.rotate_second_for(
            p.second_rotate_180 if p else True,
            getattr(job, "duplex_mode", "") or self._config.duplex_mode)

    def _admit_stack_entry(self, jobs: list) -> tuple[bool, str, int, bool]:
        """判断这批请求能不能作为新的一单收进当前纸叠。

        返回 (能否, 原因, 估算张数, 是否有页数未知的文件)。
        """
        ok_rot, rotate, rot_reason = self._request_rotate(jobs)
        if not ok_rot:                      # 现在恒为 True（保留分支给未来强约束）
            return False, rot_reason, 0, False
        sheets, unknown = _GUI.duplex_stack.estimate_jobs_sheets(
            jobs, _GUI._count_pages_in_range,
            simplex_of=self._job_simplex_pages,
            pages_of=lambda j: _GUI.selected_pages(getattr(j, "page_range", "") or "",
                                              int(getattr(j, "page_count", 0) or 0)))
        adm = self._stack.admit(sheets, rotate, unknown)
        if adm.ok:
            return True, "", sheets, unknown
        return False, adm.message(self._stack), sheets, unknown

    def _stack_tray_busy_reason(self) -> str:
        """攒批第 1 趟能不能开打：出纸槽里有没有「刚出来、还没被拿走」的纸。

        为什么必须有这道闸门（2026-11-02 事故）：`_stack_open_for_business()` 只看内部账本
        `_stack.count` —— 账本空就认为出纸槽可用。但上一单（普通打印 / 无障碍补打）刚把纸
        吐进槽里、操作员还没拿走时账本同样是空的 ⇒ 攒批第 1 趟的纸直接盖在它上面，人工
        翻纸时一起翻过去，那几张纸的背面就印上了别人的内容（HN20261102-0003 整单作废）。

        两条判据：① spooler 里还有作业（纸还在出）；② 普通批次刚打完不到
        `STACK_TRAY_SETTLE_SEC`（纸出来了，但未必已被拿走）。
        返回 "" = 可以开打；否则返回给人看的原因（调用方排队 + 定时重试，绝不静默丢单）。
        """
        # 主窗口的打印机名在配置里（`_config.printer_name`），不是 `_printer_name`
        # —— 别照抄 Worker 的属性名，否则非 GUI 构造的窗口会 AttributeError。
        _queue = getattr(getattr(self, "_config", None), "printer_name", "") or ""
        _pending = _GUI.count_pending_print_jobs(_queue)
        if _pending > 0:
            # 「提前入队」豁免（2026-11-02 用户要求）：攒批下连续打多单时，前面几单的第 1 趟
            # 已经交给 spooler 但纸还在出（`_stack_inflight` 记着），队列里剩下的**全是本叠
            # 自己的作业**——出纸顺序由 spooler 保证，本来就该连着堆进同一个出纸槽，没有
            # "盖在别人纸上"的风险。只有出现 `_pending > 在飞数`（= 混进了外部作业）时才挡。
            _inflight = 0
            try:
                _now = time.time()
                for _seq, _ts in list(getattr(self, "_stack_inflight", {}).items()):
                    if 0 <= _now - float(_ts) < 900.0:
                        _inflight += 1
            except Exception:
                _inflight = 0
            if not (_inflight > 0 and _pending <= _inflight):
                return f"打印队列里还有 {_pending} 个作业（上一单的纸还在出）"
        try:
            _age = time.time() - float(getattr(self, "_last_tray_risk_ts", 0.0) or 0.0)
        except (TypeError, ValueError):
            _age = float(_GUI.STACK_TRAY_SETTLE_SEC) + 1.0
        if 0 <= _age < _GUI.STACK_TRAY_SETTLE_SEC:
            return (f"上一单 {int(_age)} 秒前刚打完，纸可能还在出纸槽里"
                    f"（需静默 {int(_GUI.STACK_TRAY_SETTLE_SEC)} 秒）")
        return ""

    def _start_stack_entry(self, flat_jobs: list, tab_key: str) -> bool:
        """把这一批任务作为**新的一单**打进纸叠（只打第 1 趟）。

        打印机还在打上一单的第 1 趟时，这一单**排队**而不是被拒（2026-10-21 现场 bug）：
        攒批模式的本意就是"多个任务的第 1 趟连续堆进同一叠"，操作员在上一单还没出完纸时
        点第二单是完全正常的动作。旧写法在这里被 `_start_print_worker` 的忙检查硬拒
        （「已有打印任务正在进行」），而且**在忙检查之前**就覆盖/清空了
        `_stack_pending_ctx` —— 上一单打完时主窗口会把它误判成"普通打印批次"，报出
        「全部 0 个任务已完成打印并回报成功」。现在：忙 → 入 `_stack_entry_wait`，
        上一单第 1 趟一结束由 `_drain_stack_entry_queue` 自动接着打。
        """
        ok_rot, rotate, rot_reason = self._request_rotate(flat_jobs)
        if not ok_rot:
            return self._park_print_request(flat_jobs, tab_key, rot_reason)
        if self._stack_flush_worker is not None and self._stack_flush_worker.isRunning():
            # 整叠第 2 趟在飞：出纸槽与进纸盒都被整叠独占（`_stack_gate` 一般已拦，
            # 这里兜底）→ 等整叠打完再放行，不能插进去。
            return self._park_print_request(
                flat_jobs, tab_key, "整叠第 2 趟正在打——打完整叠再排")
        busy_worker = self._worker is not None and self._worker.isRunning()
        if busy_worker or self._print_starting:
            return self._queue_stack_entry(
                flat_jobs, tab_key,
                "上一单的第 1 趟还在打" if busy_worker else "正在启动上一单的打印")
        # 打印机空闲 ≠ 出纸槽干净：上一单的纸可能还在槽里（2026-11-02 事故）⇒ 排队 + 5 秒重试，
        # 不能让本单第 1 趟盖在别人的纸上（本单不丢，操作员不用重复点）。
        _tray = self._stack_tray_busy_reason()
        if _tray:
            _queued = self._queue_stack_entry(flat_jobs, tab_key, _tray)
            if _queued:
                self._stack_entry_retry_timer.start(5000)
            return _queued
        return self._begin_stack_entry(flat_jobs, tab_key, rotate)

    def _queue_stack_entry(self, flat_jobs: list, tab_key: str, reason: str) -> bool:
        """打印机正忙时的"新的一单"：先受理排队，第 1 趟空出来立刻接着打（不丢请求）。"""
        if not flat_jobs:
            return True
        if not self._has_members():
            self._show_no_member_hint()
            return False
        key = tab_key or ""
        for req in self._stack_entry_wait:
            if (req.get("tab_key") or "") == key:
                # 同一标签页重复点：只更新文件清单，不排第二份（否则同一单打两遍）
                req["jobs"] = list(flat_jobs)
                self._log("⏸ 这一单已在排队，等上一单第 1 趟打完自动接着打"
                          "（已按当前文件清单更新，不用重复点）")
                self._refresh_tab_display()
                self._refresh_stack_dialog()
                return True
        self._stack_entry_wait.append({
            "jobs": list(flat_jobs),
            "tab_key": key,
            "reason": f"{reason}，打完自动接着打",
        })
        names = "、".join((j.display_name or os.path.basename(j.file_path or ""))
                          for j in flat_jobs[:3])
        more = f" 等 {len(flat_jobs)} 个文件" if len(flat_jobs) > 3 else ""
        self._log(f"⏸ 攒批排队：{reason} —— 本单等它打完自动接着打（不用重复点）："
                  f"{names}{more}")
        self._sync_stack_button()
        self._refresh_tab_display()   # 按钮「⏳ 已排队」+ 标签页徽标立刻可见
        self._refresh_stack_dialog()
        return True

    def _drain_stack_entry_queue(self):
        """上一单第 1 趟结束、打印机空出来的瞬间：把排队等着的新单接着打。

        只放到"又开始打"或队列空为止（`_stack_busy()` 变 True 即停）。容量/装订方向
        在这里**重新判一次**：排队期间纸叠可能又长高了，放不下的转进 `_stack_wait`
        （等整叠第 2 趟打完再放行），绝不硬塞进叠里。
        """
        _sig_before = [(r.get("tab_key"), id(r)) for r in self._stack_entry_wait]
        guard = 0
        while self._stack_entry_wait and not self._stack_busy() and guard < 50:
            guard += 1
            req = self._stack_entry_wait.pop(0)
            jobs = [j for j in (req.get("jobs") or []) if not getattr(j, "sent", False)]
            # 排队期间操作员可能把文件从标签页里移除了（这一单还没冻结）—— 移除即"别打它"，
            # 不能在标签页里看不见了还照旧印出来（打印前是唯一能收敛的时机）。
            tab = self._config.tabs.get(req.get("tab_key") or "")
            if tab is not None:
                alive = {id(j) for j in (getattr(tab, "jobs", None) or [])}
                kept = [j for j in jobs if id(j) in alive]
                if len(kept) != len(jobs):
                    self._log(f"⏸ 排队的攒批单里有 {len(jobs) - len(kept)} 个文件"
                              f"已从标签页移除，不再打印")
                jobs = kept
            if not jobs:
                continue
            # 打印机空出来了 ≠ 出纸槽干净（2026-11-02 事故）：上一单的纸可能还在槽里，
            # 这时开打第 1 趟会把本单盖在别人的纸上 ⇒ 放回队首，5 秒后再试（本单不丢）。
            _tray = self._stack_tray_busy_reason()
            if _tray:
                self._stack_entry_wait.insert(0, req)
                self._log(f"⏸ 攒批排队：{_tray} —— 5 秒后自动重试（本单不丢）")
                self._stack_entry_retry_timer.start(5000)
                break
            ok, reason, _sheets, _unknown = self._admit_stack_entry(jobs)
            if not ok:
                self._park_print_request(jobs, req.get("tab_key") or None, reason)
                continue
            self._log(f"▶ 上一单第 1 趟结束，接着打排队的攒批单（{len(jobs)} 个文件）")
            if not self._begin_stack_entry(jobs, req.get("tab_key") or "", self._request_rotate(jobs)[1]):
                self._log("⚠ 排队的攒批单启动失败，已移出队列"
                          "（文件还在对应标签页，可重新点「开始打印」）")
                break
        if not self._stack_entry_wait:
            # 队列空了就别再空转（否则 5 秒后还会被定时器白唤醒一次）
            self._stack_entry_retry_timer.stop()
        # 排队可能刚被消费/转走/丢弃 → 按钮与徽标要跟着回到真实状态（别停在「⏳ 已排队」）。
        # 只在队列真的变了时刷：托盘忙时本方法每 5 秒重试一次，无条件刷新会把正在输入的
        # 备注框按旧值回写一遍。
        if [(r.get("tab_key"), id(r)) for r in self._stack_entry_wait] != _sig_before:
            self._refresh_tab_display()

    def _begin_stack_entry(self, flat_jobs: list, tab_key: str, rotate: bool) -> bool:
        """真正启动一单第 1 趟（`_stack_pending_ctx` 只在这里写，失败就地回滚）。"""
        batch_dir = self._stack_batch_dir() or self._new_stack_batch()
        seq = self._stack.next_seq()
        out_pdf = os.path.join(batch_dir, f"entry_{seq:04d}.pdf")

        # 归属/管理员标记在开打前定格（标签页之后可能被删/改名，第 2 趟收尾时要原样回报）
        tab = self._config.tabs.get(tab_key or self._current_tab)
        self._stack_pending_ctx = {
            "seq": int(seq),
            "tab_key": tab_key or self._current_tab or "",
            "owner_name": (tab.owner_name or "").strip() if tab else "",
            "is_admin_print": bool(tab.is_admin_print) if tab else False,
            "order_id": next((int(getattr(j, "order_id", 0) or 0) for j in flat_jobs
                              if getattr(j, "order_id", 0)), 0),
            "order_number": next((getattr(j, "order_number", "") for j in flat_jobs
                                  if getattr(j, "order_number", "")), ""),
        }
        self._stack_entry_unentered_fail = None
        # 第 1 趟**永远不转**（180° 补偿只针对"翻纸后的那一面"）；这里原本写"第 1 趟旋转 180°"
        # 是错的，会让排查的人以为第 1 趟内容被转过。
        self._log(f"🖐 攒批：本单作为第 {seq} 单开打第 1 趟"
                  f"（第 2 趟{'旋转 180° 补偿' if rotate else '不旋转'}；"
                  f"本叠已有 {self._stack.total_sheets}/{self._stack.capacity} 张）")

        if not self._start_print_worker(flat_jobs, tab_key=tab_key,
                                        stack_entry=(seq, out_pdf, rotate)):
            self._stack_pending_ctx = {}
            return False
        return True

    def _on_stack_entry_planned(self, payload: dict):
        """worker 排好本单页序、即将开打 → 落进纸叠清单并写盘（**打印前**落盘）。"""
        payload = dict(payload or {})
        seq = int(payload.get("seq") or 0)
        ctx = getattr(self, "_stack_pending_ctx", {}) or {}
        if isinstance(getattr(self, "_stack_pending_ctx", None), dict):
            self._stack_pending_ctx.setdefault("seq", seq)
        self._stack_entry_unentered_fail = None
        items = payload.get("items") or []
        title = ctx.get("order_number") or ""
        if not title:
            names = [it.get("display_name") or "" for it in items[:2]]
            title = "、".join([n for n in names if n]) or f"{len(items)} 个文件"
        if len(items) > 2:
            title += f" 等 {len(items)} 个文件"
        entry = _GUI.duplex_stack.StackEntry(
            seq=seq,
            title=title,
            tab_key=ctx.get("tab_key", ""),
            order_id=int(ctx.get("order_id") or 0),
            order_number=ctx.get("order_number", ""),
            page_count=int(payload.get("page_count") or 0),
            sheet_count=int(payload.get("sheet_count") or 0),
            state=payload.get("state") or _GUI.duplex_stack.STATE_PRINTING,
            rotate=bool(payload.get("rotate", True)),
            created_at=_GUI.duplex_stack.now_text(),
            pdf=payload.get("pdf", ""),
            paper=str(payload.get("paper") or ""),
            first=str(payload.get("first") or _GUI.duplex_stack.manual_duplex.FIRST_ODD),
            file_plans=list(payload.get("file_plans") or []),
            pass1_pages=list(payload.get("pass1_pages") or []),
            pass2_pages=list(payload.get("pass2_pages") or []),
            tasks=[{
                "task_id": int(it.get("task_id") or 0),
                "order_id": int(it.get("order_id") or 0),
                "owner_name": ctx.get("owner_name", ""),
                "is_admin_print": bool(ctx.get("is_admin_print", False)),
                "copies": int(it.get("copies") or 1),
                "duplex": it.get("duplex") or "off",
                "page_range": it.get("page_range") or "",
                "page_count": int(it.get("page_count") or 0),
                "display_name": it.get("display_name") or "",
                # 2026-11-11：逐份记下路径/页数用的就是这一份 —— 收尾时按它精确找回 job。
                # 以前只有 entry.job_keys（整张单的全部路径），多文件单的每个任务都会命中
                # 同一个 job，剩下的那份永远不置 sent ⇒ 退出时被当成"没打印完"。
                "file_path": it.get("file_path") or "",
            } for it in items],
            job_keys=[(it.get("task_id") or 0, it.get("file_path") or "") for it in items],
        )
        # 第 1 趟实际打出的**原始**张数（含之后被操作员取走的）：入叠这一刻定格。
        # 之后 toggle_taken 会把 sheet_count 收缩成"当前在叠张数"，T/R 对账口径就靠它
        # （账本的 original_sheet_value() 缺省回落 sheet_count，所以要在这里写实）。
        try:
            entry.original_sheet_count = int(payload.get("sheet_count") or 0)
        except (AttributeError, TypeError):
            pass
        self._stack.add(entry)
        _GUI.duplex_stack.save_manifest(self._stack_batch_dir(), self._stack)
        self._log(f"🖐 攒批第 {seq} 单已入叠：{title} —— {entry.sheet_count} 张纸"
                  f"（整叠 {self._stack.total_sheets}/{self._stack.capacity} 张 / "
                  f"{self._stack.count} 单）")
        # 有新单入叠 ⇒ 纸叠状态实质变了，让列表重新露面（之前"主动收起"到此为止）
        self._stack_list_user_closed = False
        self._sync_stack_button()
        # 立刻给后端发一次保活：本单可能已经被 accept，3 分钟反馈窗口现在就要开始顺延
        self._tick_keepalive(force=True)

    def _on_stack_entry_done(self, seq: int, ok: bool, message: str, sheets: int):
        """本单第 1 趟结束（成功/失败）。失败时整叠页序存疑，只标记、不自动放弃。"""
        entry = self._stack.find(seq)
        if entry is None and not ok:
            # 第 1 趟在 stack_entry_planned 之前就失败（合并 PDF 失败 / 计划抛异常等）：
            # 纸叠里没有这一单，不能按已入叠失败去 taint；任务由 worker 在 run() 里按
            # 失败收尾并计入 fail_count。这里留一份“未入叠失败”的标记，供
            # _on_all_finished 走普通失败收尾（不把任务和标签页挂死在“攒批中”）。
            self._stack_entry_unentered_fail = {
                "seq": int(seq or 0), "message": str(message or "")}
        if ok:
            # 「提前入队」：作业已交 spooler，纸可能还没出完 → 记在飞清单里。`_stack_tray_busy_reason`
            # 看到"队列里剩的都是本叠自己的第 1 趟"就放行，让下一单立刻接着送。
            try:
                self._stack_inflight[int(seq)] = time.time()
            except Exception:
                pass
        if entry is not None:
            entry.state = _GUI.duplex_stack.STATE_DONE if ok else _GUI.duplex_stack.STATE_FAILED
            if not ok:
                entry.note = message
                self._stack.taint(f"第 {seq} 单（{entry.title}）第 1 趟未正常完成：{message}")
            _GUI.duplex_stack.save_manifest(self._stack_batch_dir(), self._stack)
        if entry is None and not ok:
            self._log(f"  ✗ 攒批第 {seq} 单未入叠：{message} —— 本单任务按失败收尾")
        else:
            self._log(f"  {'✓' if ok else '✗'} 攒批第 {seq} 单第 1 趟：{message}")
            if not ok:
                self._log("⚠ 出纸槽里的纸状态未知（可能只出了一部分）——"
                          "请人工核对后再决定「开始第 2 趟」还是「放弃整叠」")
        self._sync_stack_button()
        self._refresh_stack_dialog()

    def _on_stack_entry_drained(self, seq: int, sheets: int, elapsed: float):
        """本单第 1 趟**物理出纸**完成（「提前入队」模式下由 worker 的守护线程回报）。

        这里只做出纸记账：从在飞清单移除、刷新攒批列表、把出纸队列里排着的下一单接上。
        实测出纸速度样本由 worker 自己发（`duplex_speed_sample`），不在这里重发，
        避免同一趟记两次样本。
        """
        try:
            self._stack_inflight.pop(int(seq), None)
        except Exception:
            pass
        if elapsed > 0:
            self._log(f"  → 攒批第 {seq} 单第 1 趟出纸完成（{sheets} 张，实测 {elapsed:.1f}s）")
        try:
            self._sync_stack_button()
            self._refresh_stack_dialog()
        except Exception:
            pass
        # 出纸完了 ⇒ 队列里下一单可以立刻接着送（本叠自己的第 1 趟本来就该连着堆）。
        try:
            self._drain_stack_entry_queue()
        except Exception:
            pass

    def _refresh_stack_dialog(self):
        """按当前纸叠状态刷新**攒批列表**（切第 1 趟/第 2 趟结束后都走这里）。"""
        self._refresh_stack_queue()

    def _on_stack_announce(self, text: str):
        """接住 worker 的「本单第 1 趟开打」播报 —— **只刷列表 + 记日志，不弹窗、不计时**。

        2026-10-20 用户要求：攒批第 1 趟不该再借「手动双面」那个窗（它一出现就在跑第 1 趟
        计时/预估），也不该弹出来打断操作。第 1 趟的进度在主窗口进度条与攒批列表里看；
        第 2 趟由列表的「▶ 开始打印第 2 趟」+ 数纸对话框发起。
        """
        try:
            self._log(f"🖐 攒批第 1 趟开打：{text}")
        except Exception:
            pass
        self._refresh_stack_queue()

    # ── 攒批队列窗（账本可视化 / 撤走-放回 / 落机对账）────────────────────────────

    def _stack_present_sheets(self) -> int:
        """当前在叠张数（= 第 2 趟要送的纸数）。"""
        return _GUI._stack_present_sheet_count(getattr(self, "_stack", None))

    def _stack_original_sheets(self) -> int:
        """第 1 趟实际打出的原始张数（含之后被取走的）。"""
        return _GUI._stack_original_sheet_count(getattr(self, "_stack", None))

    def _stack_taken_sheets(self) -> int:
        """已被操作员取走、不再计入第 2 趟的张数（T − M）。"""
        return max(0, self._stack_original_sheets() - self._stack_present_sheets())

    def _stack_active_count(self) -> int:
        """还有在叠文件计划的单数（整单被取走的不算）。"""
        fn = getattr(self._stack, "active_entries", None)
        if callable(fn):
            try:
                return len(fn())
            except Exception:
                pass
        return self._stack.count

    def _stack_second_pass_slots(self) -> int:
        """第 2 趟实际要送的纸数（撤走项已被账本剔除）。算不出来时 -1（当"未知"）。"""
        try:
            return len(self._stack.build_plan().pass_slots(2))
        except Exception as e:
            _GUI.logger.debug(f"攒批第 2 趟槽位计算失败（按未知处理）: {e}")
            return -1

    def _ensure_stack_queue_dialog(self) -> _GUI.StackQueueDialog:
        dlg = getattr(self, "_stack_queue_dialog", None)
        if dlg is None:
            # 不传 parent：本窗必须是独立顶层窗（见 _make_resident_tool_window）
            dlg = _GUI.StackQueueDialog()
            dlg.toggle_requested.connect(self._on_stack_taken_toggle)
            dlg.toggle_many_requested.connect(self._on_stack_taken_toggle_many)
            dlg.start_second_requested.connect(self._on_stack_flush)
            # 用 lambda 转发：_on_stack_abandon 多了一个 interactive 参数（默认 True），
            # 零参信号直接连到带默认值的方法上虽然多数情况能跑，但别依赖 PySide 的签名推断。
            dlg.abandon_requested.connect(lambda *_: self._on_stack_abandon())
            dlg.refresh_requested.connect(self._refresh_stack_queue)
            dlg.close_requested.connect(self._on_stack_list_close_requested)
            # 打印列表的行级操作（上移 / 置顶 / 移出队列 / 继续队列），2026-11-23
            dlg.queue_action_requested.connect(self._on_queue_action)
            self._stack_queue_dialog = dlg
        return dlg

    def _show_stack_queue_dialog(self, dlg: _GUI.StackQueueDialog, activate: bool = True):
        """把攒批列表立到最前（非模态：不挡主界面，操作员可以一边看一边搬纸）。

        activate=False：只让它出现，不抢焦点/不抬到最前（攒批模式开启时**常驻**自动出现
        用这个 —— 不能因为开个开关就把正在编辑的表格抢走焦点）。
        """
        try:
            if dlg.isMinimized():
                dlg.showNormal()
            else:
                dlg.show()
            self._place_resident_window(dlg)
            _GUI._fit_resident_window_on_screen(dlg)      # 已被拖到够不着的位置 ⇒ 下次显示拉回来
            if activate:
                dlg.raise_()
                dlg.activateWindow()
        except Exception:
            pass

    def _stack_now_printing_text(self) -> str:
        """列表标题里那句「现在在打什么」（攒批列表常驻，操作员一眼要看到进度）。"""
        try:
            flush = getattr(self, "_stack_flush_worker", None)
            if flush is not None and flush.isRunning():
                return "正在打整叠第 2 趟"
            w = getattr(self, "_worker", None)
            if w is not None and w.isRunning() and getattr(w, "_stack_mode", False):
                n = len(getattr(self, "_stack_entry_wait", None) or [])
                return ("正在打某单的第 1 趟"
                        + (f"（后面还有 {n} 单等着接着打）" if n else ""))
            if getattr(self, "_stack_entry_wait", None):
                return f"{len(self._stack_entry_wait)} 个请求等上一单第 1 趟打完接着打"
            if getattr(self, "_stack_wait", None):
                return f"{len(self._stack_wait)} 个请求在排队等这一叠打完"
        except Exception as e:      # 定时器/半初始化环境都要能安全调用
            _GUI.logger.debug(f"攒批列表进度文案失败: {e}")
        return ""

    def _refresh_stack_queue(self):
        """刷新常驻攒批列表（存在才刷；**不**抢焦点、不强制弹出）。"""
        dlg = getattr(self, "_stack_queue_dialog", None)
        if dlg is None:
            return
        try:
            # 右栏「等待打印」两来源：① 等整叠第 2 趟打完才放行的 `_stack_wait`；
            # ② 已接单、等上一单第 1 趟一结束就自动接着打的 `_stack_entry_wait`。
            wait_requests = (list(getattr(self, "_stack_entry_wait", []) or [])
                             + list(getattr(self, "_stack_wait", []) or []))
            dlg.render(self._stack, busy=self._stack_busy(),
                       wait_requests=wait_requests,
                       printing_text=self._stack_now_printing_text(),
                       # 只影响展示：攒批此刻有没有意义（决定这块窗自称「攒批列表」还是
                       # 只剩「打印列表」，以及左右两栏/动纸按钮要不要出现）。
                       stack_mode=self._stack_mode_on(),
                       stack_applicable=self._stack_applicable())
        except Exception as e:      # 定时器/半初始化环境都要能安全调用
            _GUI.logger.debug(f"攒批列表刷新失败: {type(e).__name__}: {e}")
        # 第三块「本机队列」跟着一起刷（同一份窗口、同一个 2 秒心跳；不新起定时器）
        self._sync_local_queue()

    # ── 本机队列（StackQueueDialog 第三块）：主窗口组装纯数据 → `set_local_queue` ──
    # 口径：**队列内容只在这里组装**，对话框不摸 MainWindow 的任何状态（与
    # `_sync_stack_button` / `StackQueueDialog.render` 同一分工）。2 秒心跳
    # `_stack_state_tick()` 调用 `_sync_local_queue()`，内容没变时对话框内部早退不重建。

    def _local_queue_source(self, jobs) -> str:
        """这批任务的来源：预约 / 云端自动 / 本机点击（按 job 上的归属字段判定）。"""
        jobs = list(jobs or [])
        sched = getattr(self, "_scheduled_orders", None) or {}

        def _val(item, name, default=0):
            # jobs 是 PrintJob；台账任务快照是 dict —— 两种都认，别再因空列表误判来源。
            if isinstance(item, dict):
                return item.get(name, default)
            return getattr(item, name, default)

        for j in jobs:
            try:
                oid = int(_val(j, "order_id", 0) or 0)
            except Exception:
                oid = 0
            if oid and oid in sched:
                return "预约"
        for j in jobs:
            try:
                if int(_val(j, "task_id", 0) or 0) > 0:
                    return "云端自动"
            except Exception:
                pass
        return "本机点击"

    def _stack_entries_source(self, entries) -> str:
        """纸叠（StackEntry）的来源：任务快照在 entry.tasks，不在不存在的 entry.jobs。

        先尽量找回活的 job（旧写法恒取 getattr(e, "jobs", None)
        ⇒ 永远空列表 ⇒ 云端单/预约单全显示「本机点击」）；找不到 job 时退回入口的
        tasks 快照本身（含 task_id/order_id）；旧清单连 tasks 都没有时按 tab_key 找
        当前标签页里的 jobs，仍找不到就只剩 entry.order_id 可判预约。
        """
        hints = []
        tabs = getattr(self._config, "tabs", None) or {}
        for e in entries or []:
            tasks = [t for t in (getattr(e, "tasks", None) or []) if isinstance(t, dict)]
            if tasks:
                used: set[int] = set()
                for t in tasks:
                    job = None
                    try:
                        job = self._find_job_for_stack_task(e, t, used=used)
                    except Exception:
                        job = None
                    if job is not None:
                        used.add(id(job))
                        hints.append(job)
                    else:
                        hints.append(t)
                continue
            tk = str(getattr(e, "tab_key", "") or "")
            tab = tabs.get(tk) if tk else None
            found = list(getattr(tab, "jobs", None) or []) if tab is not None else []
            if found:
                hints.extend(found)
            else:
                hints.append({"task_id": 0, "order_id": getattr(e, "order_id", 0) or 0})
        return self._local_queue_source(hints)

    def _local_queue_content(self, jobs) -> str:
        """「内容」列：单个文件给文件名，多个给「N 个文件」。"""
        jobs = list(jobs or [])
        if not jobs:
            return "—"
        if len(jobs) > 1:
            return f"{len(jobs)} 个文件"
        j = jobs[0]
        name = (getattr(j, "display_name", "")
                or os.path.basename(getattr(j, "file_path", "") or ""))
        return name or "1 个文件"

    def _local_queue_sheets(self, jobs) -> tuple:
        """(张数, 显示文本) —— 张数走 duplex_stack 的唯一估算口径。

        页数未知（云端 Word 还没分析出来 / 刚加进列表还没转完）时返回 `≈N`，
        一个张数都算不出来时给「—」。
        """
        try:
            sheets, unknown = _GUI.duplex_stack.estimate_jobs_sheets(
                list(jobs or []), _GUI._count_pages_in_range,
                simplex_of=self._job_simplex_pages,
                pages_of=lambda j: _GUI.selected_pages(getattr(j, "page_range", "") or "",
                                                  int(getattr(j, "page_count", 0) or 0)))
        except Exception:
            return 0, "—"
        sheets = int(sheets or 0)
        if sheets <= 0:
            return 0, "—"
        return sheets, (f"≈{sheets}" if unknown else str(sheets))

    def _local_queue_speed(self) -> tuple:
        """(启动秒, 每张纸秒) —— 与手动双面窗/闸门同一个两参数速度模型。"""
        try:
            prof = self._printer_profile()
            samples = getattr(prof, "speed_samples", None)
        except Exception:
            samples = None
        return _GUI.fit_print_speed(samples)

    def _local_queue_eta_text(self, secs: float) -> str:
        """把「还要多少秒」折成 `03:20 · 14:32`；算不出来就给「—」。"""
        try:
            secs = float(secs)
        except Exception:
            return "—"
        if secs <= 0:
            return "—"
        try:
            when = datetime.now() + timedelta(seconds=secs)
            return f"{_GUI.format_duration(secs)} · {when.strftime('%H:%M')}"
        except Exception:
            return "—"

    def _local_queue_rows(self) -> list:
        """「本机队列」的全部行（纯数据，对话框只管画）。

        顺序 = **进行中在前、等待中在后**（操作员先看"现在在打什么"）。数据源全是主窗口
        自己的状态，不新开定时器、不碰对话框：
          · 整叠第 2 趟在飞 → `_stack_flush_worker`；
          · 在飞的批次 → `_worker`（手动双面用 `_pass_state` 区分两趟，翻纸等待算**进行中**）；
          · 打完第 1 趟、等人工翻纸的纸叠 → `_stack.entries` + 无 worker；
          · 等待中 → `_stack_entry_wait`（等上一单第 1 趟）/ `_stack_wait`（等纸叠打完）/
            `_auto_print_retry`（补打）/ `_scheduled_orders`（预约未到点）。
        """
        rows: list = []
        a, b = self._local_queue_speed()

        def _eta_of(sheets: int) -> float:
            return (a + b * sheets) if sheets > 0 else 0.0

        # ── ① 进行中：整叠第 2 趟 ──
        flush = getattr(self, "_stack_flush_worker", None)
        flush_running = False
        try:
            flush_running = bool(flush is not None and flush.isRunning())
        except Exception:
            flush_running = False
        stack = getattr(self, "_stack", None)
        entries = list(getattr(stack, "entries", None) or [])
        if flush_running:
            present = _GUI._stack_present_sheet_count(stack) if entries else 0
            rows.append({
                "state": "第 2 趟进行中", "source": "本机点击",
                "content": (f"整叠 {len(entries)} 单 / {present} 张纸（翻完纸打第 2 趟）"
                            if entries else "整叠第 2 趟"),
                "sheets": str(present) if present else "—",
                "eta": self._local_queue_eta_text(_eta_of(present)),
                "active": True,
            })

        # ── ② 进行中：在飞的批次（普通 / 攒批第 1 趟 / 手动双面两趟）──
        w = getattr(self, "_worker", None)
        worker_running = False
        try:
            worker_running = bool(w is not None and w.isRunning())
        except Exception:
            worker_running = False
        worker_sheets = 0
        if worker_running:
            jobs = list(getattr(w, "_jobs", None) or [])
            worker_sheets, sheets_text = self._local_queue_sheets(jobs)
            pass_state = str(getattr(w, "_pass_state", "") or "")
            if bool(getattr(w, "_stack_mode", False)):
                state = "第 1 趟进行中（攒批）"
            elif pass_state:
                state = pass_state          # 第 1 趟进行中 / 等待翻纸 / 第 2 趟进行中
            else:
                state = "进行中"
            rows.append({
                "state": state, "source": self._local_queue_source(jobs),
                "content": self._local_queue_content(jobs),
                "sheets": sheets_text,
                # 手动双面的「等待翻纸」要人动手，估时没有意义
                "eta": ("—" if state == "等待翻纸"
                        else self._local_queue_eta_text(_eta_of(worker_sheets))),
                "active": True,
            })

        # ── ③ 进行中：第 1 趟打完、纸叠在等人工翻纸（翻纸等待态算进行中）──
        if entries and not flush_running and not worker_running:
            present = _GUI._stack_present_sheet_count(stack)
            rows.append({
                "state": "等待翻纸",
                "source": self._stack_entries_source(entries),
                "content": f"整叠 {len(entries)} 单 / {present} 张纸（翻纸后打第 2 趟）",
                "sheets": str(present) if present else "—",
                "eta": "—",
                "active": True,
            })

        # ── ④ 等待中：本机排队（攒批第 1 趟排队 / 等纸叠打完 / 补打 / 预约）──
        running_secs = _eta_of(worker_sheets)
        if flush_running:
            running_secs += _eta_of(_GUI._stack_present_sheet_count(stack) if entries else 0)

        def _add_waiting(state: str, jobs, sheets_text=None, source: str = "",
                         content: str = "", eta_override: str = "",
                         queue_id: int = 0, resume: bool = False) -> None:
            nonlocal running_secs
            sheets, stext = self._local_queue_sheets(jobs)
            if sheets_text is not None:
                stext = sheets_text
                sheets = 0
            running_secs += _eta_of(sheets)
            rows.append({
                "state": state,
                "source": source or self._local_queue_source(jobs),
                "content": content or self._local_queue_content(jobs),
                "sheets": stext,
                "eta": eta_override or self._local_queue_eta_text(running_secs),
                "active": False,
                # 只有「本机手工批次」的排队行带 id（对话框据此决定哪几行能删/能前移）
                "queue_id": int(queue_id or 0) or None,
                "resume": bool(resume),
            })

        # ── ③b 排队中：本机手工「开始打印」的批次（2026-11-23 用户需求）──
        # 排在 ④ 其他等待之前 —— 它们是操作员亲手排的、马上就会开打的那几批。
        for i, it in enumerate(list(getattr(self, "_print_queue", None) or [])):
            _jobs = list(it.get("jobs") or [])
            _resume = bool(it.get("resume"))
            _add_waiting(
                f"排队中（第 {i + 1} 位）" + ("· 待确认" if _resume else ""),
                _jobs, source="本机点击",
                content=(self._local_queue_content(_jobs)
                         + ("（等操作员点「▶ 继续队列」）" if _resume else "")),
                queue_id=int(it.get("id") or 0),
                resume=_resume,
            )

        for req in (getattr(self, "_stack_entry_wait", None) or []):
            _add_waiting("等待中", req.get("jobs"))
        for req in (getattr(self, "_stack_wait", None) or []):
            _add_waiting("等待中", req.get("jobs"))
        for item in (getattr(self, "_auto_print_retry", None) or []):
            tids = list(item.get("task_ids") or [])
            _add_waiting(
                "等待中（补打）", [], sheets_text="—", source="云端自动",
                content=(f"订单 #{item.get('order_id', '?')} · {len(tids)} 个文件"
                         if tids else f"订单 #{item.get('order_id', '?')}"))
        _now_ts = int(time.time())
        for oid, st in (getattr(self, "_scheduled_orders", None) or {}).items():
            try:
                if st.get("printed"):
                    continue
                n_files = len(st.get("ready") or {}) + len(st.get("pending") or {})
                ts = int(st.get("target_ts") or 0)
                if ts > 0:
                    _left = ts - _now_ts
                    _when = datetime.fromtimestamp(ts).strftime("%H:%M")
                    if _left > 0:
                        _mm, _ss = divmod(_left, 60)
                        _hh, _mm = divmod(_mm, 60)
                        _span = (f"{_hh} 小时 {_mm} 分" if _hh else
                                 (f"{_mm} 分 {_ss} 秒" if _mm else f"{_ss} 秒"))
                        eta = f"预约 {_when}（还剩 {_span}）"
                    else:
                        eta = f"预约 {_when}（已到点）"
                else:
                    eta = "—"
                tab_key = st.get("tab_key")
                if tab_key and (worker_running or flush_running):
                    continue        # 已经在打了：由上面「进行中」那几行显示
                state = "等待中（预约）" if not tab_key else "等待中（预约·已建页）"
            except Exception:
                continue
            rows.append({
                "state": state, "source": "预约",
                "content": f"预约单 #{oid} · {n_files} 个文件",
                "sheets": "—", "eta": eta, "active": False,
            })
        return rows

    def _local_queue_counts(self) -> tuple:
        """(进行中, 等待中) —— 底栏读数与窗口可见性共用同一个口径。"""
        try:
            rows = self._local_queue_rows()
        except Exception as e:
            _GUI.logger.debug(f"本机队列统计失败: {type(e).__name__}: {e}")
            return 0, 0
        active = sum(1 for r in rows if r.get("active"))
        return active, len(rows) - active

    def _sync_local_queue(self):
        """把「本机队列」推给常驻窗（空 ⇒ 整块隐藏；不新建窗口）。"""
        try:
            rows = self._local_queue_rows()
            dlg = getattr(self, "_stack_queue_dialog", None)
            if dlg is None:
                if not rows:
                    return              # 空闲：连锁窗都不必造
                dlg = self._ensure_stack_queue_dialog()
            dlg.set_local_queue(rows)
        except Exception as e:      # 定时器路径绝不能抛
            _GUI.logger.debug(f"本机队列刷新失败: {type(e).__name__}: {e}")

    def _print_list_auto_show(self) -> bool:
        """「🖨 打印列表」窗口是否自动弹出（主界面「🖨 打印列表自动弹出」开关）。

        默认 True ⇒ 与 2026-11 之前完全一致（有纸叠 / 有任务在打时自己出现）。
        用户关掉后只禁「自动出现」这一件事：窗口仍可点底部入口手动打开，
        空闲后也仍然自动收起；不参与打印 / 攒批 / 排队任何闸门。
        """
        return bool(getattr(self._config, "print_list_auto_show", True))

    def _on_print_list_auto_toggled(self, checked: bool):
        """主界面「🖨 打印列表自动弹出」开关：纯显示偏好，当场生效并落盘。"""
        want = bool(checked)
        self._config.print_list_auto_show = want
        self._save_config()
        # 这是**明示**操作：把"操作员主动收起"的标记清掉，让下面的裁决立刻按新设置生效
        # （否则重新打开开关后，还得等下一次状态变化窗口才回来）。
        self._stack_list_user_closed = False
        if want:
            self._log("🖨 打印列表：已开启自动弹出（有任务 / 纸叠时自己出现）")
        else:
            dlg = getattr(self, "_stack_queue_dialog", None)
            if dlg is not None and dlg.isVisible():
                dlg.hide()              # 当场收起：开关的反馈必须立刻可见
            self._log("🖨 打印列表：已关闭自动弹出 —— 要看队列时点底部"
                      "「🖨 打印中 N · 排队 M」或「🖐 攒批 …」打开")
        self._sync_stack_list_visible()

    def _sync_stack_list_visible(self):
        """攒批模式开启 ⇒ 攒批列表**常驻**（2026-10-20 用户要求）；关闭 ⇒ 收起。

        两条额外口径（2026-10-21 用户提问后补）：
          · **只要还有没打第 2 趟的纸叠，窗口就必须在场** —— 即使攒批模式刚被关掉
            （纸还在出纸槽里、订单还是半成品，让人看不见只会被彻底忘掉）；
          · 操作员**主动**关掉的窗口不在这里强行弹回来（`_stack_list_user_closed`）——
            旧写法每次 `_sync_stack_button()` 都会把它重新 show 出来，"关闭"形同虚设；
            点底部 🖐、切开关、有新单入叠时清标记（那些场景确实该让它出现）。

        第三条（2026-11 用户需求）：主界面「🖨 打印列表自动弹出」关掉 ⇒ 本方法**绝不**
        主动 show，只保留"没内容了自动收起"；窗口显隐交给操作员（底部
        「🖨 打印中 N · 排队 M」/「🖐 攒批 …」是手动入口）。开着（默认）时与旧行为一致。
        """
        dlg = getattr(self, "_stack_queue_dialog", None)
        mode_on = self._stack_mode_on()
        has_entries = bool(getattr(getattr(self, "_stack", None), "entries", None))
        # 「本机队列」有内容时窗口也要在场（2026-10-30 用户要求）：自动双面机型上
        # `_stack_applicable()` 恒 False、纸叠永远为空，攒批那一套根本不会出现 ——
        # 可"打印机忙时第二个/第三个任务要有总体队列"恰恰主要是自动双面机的场景。
        try:
            has_local = bool(self._local_queue_rows())
        except Exception:
            has_local = False
        # 「🖨 打印列表自动弹出」关掉 ⇒ 绝不主动 show（用户 2026-11：每次打印都弹一下很烦）。
        # 只留"没内容了自动收起"；已经手动打开着的窗口照旧实时刷新（内容不能停在旧状态）。
        if not self._print_list_auto_show():
            if not mode_on and not has_entries and not has_local:
                if dlg is not None and dlg.isVisible():
                    dlg.hide()
                return
            if dlg is not None and dlg.isVisible():
                self._refresh_stack_queue()
            return
        if not mode_on and not has_entries and not has_local:
            if dlg is not None and dlg.isVisible():
                dlg.hide()
            return
        if not has_entries and not has_local and not self._stack_applicable():
            return
        dlg = self._ensure_stack_queue_dialog()
        self._refresh_stack_queue()
        if getattr(self, "_stack_list_user_closed", False):
            return                    # 操作员主动收起的：不抢着弹回来
        if not dlg.isVisible():
            self._show_stack_queue_dialog(dlg, activate=False)

    def _on_stack_taken_toggle(self, seq: int, plan_index: int, taken: bool):
        """队列窗的「✓ 我已取走 / ↩ 放回」：**账本裁决** → 落盘清单 → 刷新按钮与窗口。

        为什么不由界面自己判断：撤走一张第 2 趟还要内容的纸，进纸盒就少一张，整叠第 2 趟
        的逆序配对整体前移 ⇒ 每一张的背面都串到别的页上。这个闸门只能由账本按文件计划算
        （`toggle_taken` 会拒绝并给出原因），界面照单执行 + 如实显示原因。
        """
        stack = getattr(self, "_stack", None)
        if stack is None or not getattr(stack, "entries", None):
            return
        verb = "取走" if taken else "放回"
        if self._stack_busy():
            reason = "打印机正在打（第 1 趟 / 整叠第 2 趟）—— 打完再改计划"
            self._log(f"⚠ 不能{verb}：{reason}")
            _GUI.QMessageBox.warning(self, "攒批队列", f"不能{verb}：{reason}")
            self._refresh_stack_queue()
            return
        fn = getattr(stack, "toggle_taken", None)
        if not callable(fn):
            reason = "当前账本版本不支持撤走（duplex_stack.toggle_taken 缺失）"
            self._log(f"⚠ 不能{verb}：{reason}")
            _GUI.QMessageBox.warning(self, "攒批队列", f"不能{verb}：{reason}")
            self._refresh_stack_queue()
            return
        try:
            ok, reason = fn(int(seq), int(plan_index), bool(taken))
        except Exception as e:
            ok, reason = False, f"{type(e).__name__}: {e}"
        if not ok:
            self._log(f"⚠ 第 {seq} 单不能{verb}：{reason}")
            _GUI.QMessageBox.warning(self, "攒批队列",
                                f"第 {seq} 单不能{verb}：\n\n{reason}")
            self._refresh_stack_queue()
            return
        # **立即落盘**：撤走/放回是"纸还在不在"的唯一真相，崩溃续打时必须带上
        bdir = self._stack_batch_dir()
        if bdir:
            _GUI.duplex_stack.save_manifest(bdir, self._stack)
        self._log(f"🖐 {verb}：第 {seq} 单的第 {int(plan_index) + 1} 个文件 —— "
                  f"第 2 趟要送 {self._stack_present_sheets()} 张纸"
                  f"（第 1 趟共 {self._stack_original_sheets()} 张，"
                  f"已取走 {self._stack_taken_sheets()} 张）")
        self._sync_stack_button()        # 内含队列窗刷新
        self._refresh_stack_queue()

    def _on_stack_taken_toggle_many(self, changes):
        """同上，但一次处理整片选区（2026-11-12：左栏支持拖动多选后，「✓ 我已取走」要对
        选中的所有「第 2 趟无内容」文件生效）。

        与单条版的差别只在**收口**：判定/落盘/日志/重绘各只做一次，告警最多弹一个框。
        账本裁决（`duplex_stack.toggle_taken`）照旧逐个走 —— 一张纸一张纸地改，
        账本自己的拒绝理由一条都不吞，只是汇总成一句告诉操作员哪些没成。
        """
        stack = getattr(self, "_stack", None)
        if stack is None or not getattr(stack, "entries", None):
            return
        pairs = []
        for item in (changes or []):
            try:
                seq, idx, taken = item
                pairs.append((int(seq), int(idx), bool(taken)))
            except Exception:
                continue
        if not pairs:
            return
        verb = "取走" if any(t for _, _, t in pairs) else "放回"
        fn = getattr(stack, "toggle_taken", None)
        if self._stack_busy() or not callable(fn):
            reason = ("打印机正在打（第 1 趟 / 整叠第 2 趟）—— 打完再改计划"
                      if self._stack_busy() else
                      "当前账本版本不支持撤走（duplex_stack.toggle_taken 缺失）")
            self._log(f"⚠ 不能批量{verb}：{reason}")
            _GUI.QMessageBox.warning(self, "攒批队列", f"不能批量{verb}：{reason}")
            self._refresh_stack_queue()
            return
        ok_n, fails = 0, []
        for seq, idx, taken in pairs:
            try:
                ok, why = fn(seq, idx, taken)
            except Exception as e:
                ok, why = False, f"{type(e).__name__}: {e}"
            if ok:
                ok_n += 1
            else:
                fails.append(f"第 {seq} 单的第 {idx + 1} 个文件：{why}")
        if ok_n:
            # **立即落盘**：撤走/放回是"纸还在不在"的唯一真相，崩溃续打时必须带上
            bdir = self._stack_batch_dir()
            if bdir:
                _GUI.duplex_stack.save_manifest(bdir, self._stack)
            self._log(f"🖐 批量{verb} {ok_n} 份文件"
                      + (f"（{len(fails)} 份被账本拒绝）" if fails else "")
                      + f" —— 第 2 趟要送 {self._stack_present_sheets()} 张纸"
                      f"（第 1 趟共 {self._stack_original_sheets()} 张，"
                      f"已取走 {self._stack_taken_sheets()} 张）")
        self._sync_stack_button()        # 内含队列窗刷新
        self._refresh_stack_queue()
        if fails:
            more = f"\n… 另有 {len(fails) - 3} 份" if len(fails) > 3 else ""
            _GUI.QMessageBox.warning(self, "攒批队列",
                                f"有 {len(fails)} 份没能{verb}：\n\n"
                                + "\n".join(fails[:3]) + more)

    def _stack_reconcile_gate(self) -> bool:
        """落机对账闸门：开打第 2 趟**之前**让人数够进纸盒里的纸。

        物理事实：出纸槽 face-down、后出的纸在上面；整叠不翻面搬回进纸盒后，进纸盒从
        **最上面**取纸 ⇒ 第 2 趟取纸顺序 = 第 1 趟印刷顺序的逆序。**少一张/多一张，后面
        每一张的背面都会串到别的页上**（整叠错位）—— 所以张数必须由人确认，不能默认相信
        "纸还在那儿"，更不能拿老计划直接开打。

        返回 False = 用户取消（不打第 2 趟，纸叠原样保留、任务继续挂着，不会误报成功）。
        """
        present = self._stack_present_sheets()
        original = self._stack_original_sheets()
        taken = max(0, original - present)
        active = self._stack_active_count()
        text = (f"<b>请数清楚进纸盒里现在有多少张纸：应是 {present} 张</b>"
                f"（第 1 趟共 {original} 张 − 已取走 {taken} 张）。\n\n")
        if taken:
            text += (f"已登记取走 {taken} 张：这些纸不要放进进纸盒"
                     f"（它们已是成品，不在第 2 趟的送纸计划里）。\n\n")
        text += ("⚠ 少一张/多一张都会让整叠错位：整叠的第 2 趟按逆序配对，进纸盒里张数不对，"
                 "后面每一张的背面都会串到别的页上。\n\n")
        text += (f"本叠 {self._stack.count} 单"
                 + (f"（其中 {self._stack.count - active} 单已全部取走）"
                    if active < self._stack.count else "")
                 + "：\n" + "\n".join(self._stack.describe_lines())
                 + "\n\n点「是」= 继续打印整叠的第 2 趟；点「否」= 取消（不出纸，纸叠原样保留）。")
        reply = _GUI.QMessageBox.question(self, "开始打印第 2 趟：先数清楚纸数", text,
                                     _GUI.QMessageBox.Yes | _GUI.QMessageBox.No, _GUI.QMessageBox.No)
        if reply != _GUI.QMessageBox.Yes:
            self._log(f"🛑 第 2 趟已取消（未确认进纸盒里的 {present} 张纸）—— 纸叠原样保留，"
                      f"任务继续挂着（不会误报完成）")
            return False
        self._log(f"✓ 已核对进纸盒：{present} 张（第 1 趟共 {original} 张 − 已取走 {taken} 张）")
        return True

    def _finish_empty_stack_second_pass(self):
        """第 2 趟**无内容**（整叠的纸都被取走 / 全是单面成品）→ 不启动打印循环，直接收尾。

        ⚠ 只有"第 2 趟无内容"才能走这里：还有内容的单绝不能跳过第 2 趟（那等于把半成品
        当成品收钱）。因此调用方已用 present_sheet_count==0 / build_plan() 槽位==0 双判。

        逐单判成品（第 1 趟失败的绝不当成品）**不在本方法里做**，而是统一在
        `_on_stack_flush_done` 里判 —— 那里是整叠唯一的收尾落点，口径只此一处。
        """
        entries = list(self._stack.entries)
        self._log(f"🖐 第 2 趟无内容：{len(entries)} 单没有背面要打 / 纸已被取走"
                  f" —— 不打印、不抽纸，直接收尾")
        self._stack_flush_snapshot = entries
        self._on_stack_flush_done(True, "第 2 趟无内容（没有背面要打，不出纸）", 0)
