# -*- coding: utf-8 -*-
"""MainWindow · 转换完成回调 Mixin（G11e）：放弃任务 / 进度与完成回调 / 复制详情 / 转换完成回调 / 清空·撤回·移除·开始打印。

2026-12-22 单文件巨石拆分：自 gui.py MainWindow 纯搬运（方法体零改动）。
依赖契约：只依赖 self（MainWindow 实例状态）与 gui.py 模块级名字（经 _GUI.<name> 动态读取）。
"""
from __future__ import annotations

import os
import shutil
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

class ConvertCallbackMixin:
    """放弃任务 / 进度与完成回调 / 复制详情 / 转换完成回调 / 清空·撤回·移除·开始打印。"""

    def _abandon_cloud_job(self, job) -> bool:
        """按 **order_id** 通知后端放弃这一个云端任务的订单；返回「是否已处理完」。

        为什么不能退而用 task_id：`order_files.id`（task_id）与 `orders.id` 各自自增，
        两张表里同号是常态 —— 把 task_id 填进 `abandon_order_to_server(order_id)`
        会把**另一位顾客的同号订单**整单标成「放弃打印」（他的纸还在队列里，就被判没打）。
        旧的五处 `elif job.task_id > 0: abandon_order_to_server(job.task_id)` 就是这个 bug。

        返回 False 只有一种情况：这不是云端任务、而是**本地预留订单**（只有 -L 单号），
        调用方接着用 `abandon_reserved_order()` 处理。
        """
        if not self._cloud_client:
            return True
        oid = int(getattr(job, 'order_id', 0) or 0)
        if oid > 0:
            self._cloud_client.abandon_order_to_server(oid)
            return True
        tid = int(getattr(job, 'task_id', 0) or 0)
        if tid > 0:
            self._log(
                f"⚠ 任务 #{tid} 只有 task_id、没有 order_id —— 放弃通知已跳过："
                "task_id 与 order_id 各自自增，拿 task_id 当 order_id 会把另一张订单"
                "整单标成「放弃打印」")
            return True
        order_number = str(getattr(job, 'order_number', '') or '')
        if order_number and "-L" not in order_number:
            return False        # 本地预留订单 → 由调用方 abandon_reserved_order()
        return True             # 本地单（无云端归属）：没有可放弃的东西

    def _abandon_jobs(self, jobs):
        """通知后端放弃未打印的云端任务（已完成的跳过）。"""
        if not self._cloud_client:
            return
        for job in jobs:
            if getattr(job, 'sent', False):
                continue
            # 半成品（只打了第 1 趟）：纸已经出来一半，报「放弃打印」会让云端/结算
            # 以为一张都没打。留给补救窗去补打或作废，那两处才决定它的最终状态。
            if str(getattr(job, 'remedy_pending', '') or '').strip():
                continue
            self._abandon_cloud_job(job)


    def _on_progress(self, current: int, total: int, status: str):
        """更新进度条。"""
        self._progress_bar.setMaximum(total)
        self._progress_bar.setValue(current)
        self._status_label.setText(status)
        # 2026-12-31：拆单常驻窗（/ 大作业分块窗）打印阶段同步刷新进度
        try:
            _sdlg = getattr(self, "_split_dialog", None)
            if _sdlg is not None and _sdlg.isVisible():
                _sdlg.set_progress(current, total)
        except Exception:
            pass

    def _on_pdf_cached(self, md5: str, cached_path: str, name: str, ext: str, page_count: int, orientation: str):
        """打印转换后的图片 PDF 补写缓存索引（文件已由 worker 写入，这里只补 meta，供后续缓存命中）。"""
        if not self._cloud_client:
            return
        try:
            # cached_path 即目标缓存文件路径，_save_pdf_to_cache 内 samefile 命中 → 跳过复制、只写索引
            self._cloud_client._save_pdf_to_cache(md5, cached_path, name, ext, page_count, orientation)
        except Exception as e:
            self._log(f"  → 图片 PDF 缓存索引写入失败: {e}")

    def _on_job_finished(self, idx: int, success: bool, message: str):
        """单个任务完成回调：上报云端 + 标记完成（新 UI 无表格行操作）。"""
        flat_jobs = getattr(self, '_flat_jobs', [])
        if 0 <= idx < len(flat_jobs):
            job = flat_jobs[idx]
            self._report_job_result(job, success, message)
            if success:
                self._upload_local_coverage(job)
            # 2026-11-19：本地单在云端没有 file_id，结算页的缩略图只能由本机渲染
            self._queue_order_thumb(job)


    # ──────── 复制详情 ────────

    def _price_detail_text(self, tab_key: str = "", create: bool = True) -> tuple[str, str]:
        """拼出「复制计费明细」那段原文，并（默认）确保这一页已有订单号 + reserved 预留单。

        返回 (文本, 订单号)。2026-11 从 `_on_copy_detail` 抽出来给两条调用方共用：
          · 界面按钮 `_on_copy_detail`（写剪贴板）
          · 智能助手 op `tabs.price_detail`（小印发价前落单；桥 print_price_detail 用它）
        文本格式被 tests/verify_copy_reserved_sync.py 与 verify_copy_price_*.js 逐字钉住，别改。
        create=False：只取已有单号、不取号也不上报（打印中的页用，免得把 sent 打回 reserved）。
        """
        tab_key = str(tab_key or self._current_tab)
        tab = self._config.tabs.get(tab_key)
        jobs = tab.jobs if tab else []
        if not jobs:
            return "", ""
        # 页数没确认完（统计中 / 损坏）⇒ 不拼「≈」估算明细、不取号、不上报预留单。
        # 界面按钮与助手 `tabs.price_detail` 都先各自提示/报错；这里再兜一层，防新调用方绕过。
        if self._price_copy_block_message(jobs):
            return "", ""
        if create:
            order_number = self._ensure_order_number(tab_key)
            # v4.6 同口径（与「复制」`_on_copy_total` 一致）：复制计费明细也算"确认下单"，
            # 同样把文件明细 + 备注 + 价格 + 附加服务同步到后端（reserved 非空占位）。
            # 缺这一步会出现：只点「复制计费明细」不点「复制」时，云端订单还是旧数据/空占位
            # （钉住：tests/verify_copy_reserved_sync.py）。
            if order_number and self._cloud_client and self._cloud_client.is_connected():
                self._upload_reserved_order(order_number, tab_key)
        else:
            order_number = next((str(j.order_number) for j in jobs
                                 if getattr(j, "order_number", "")), "")
        lines = []
        if order_number:
            lines.append(f"订单号: {order_number}")
            lines.append("-" * 14)
        lines.append("计费明细")
        lines.append("-" * 14)
        for i, job in enumerate(jobs, 1):
            cost, formula = self._calc_job_cost(job)
            display = job.display_name or os.path.basename(job.file_path)
            lines.append(f"{i}. {display}")
            _cm_tag = " 彩色" if _GUI.is_color_mode(getattr(job, "color_mode", "grayscale")) else ""
            _nup_v = _GUI.normalize_pages_per_sheet(getattr(job, "pages_per_sheet", 1))
            _nup_tag = f" 每版{_nup_v}页" if (_nup_v > 1 and _GUI.nup_layout.nup_applies(job.file_path or "")) else ""
            lines.append(f"   {job.copies}x {'双面' if job.duplex=='on' else '单面'}{_cm_tag}{_nup_tag} 范围:{job.page_range or '全部'}")
            if cost > 0:
                lines.append(f"   {formula} = ¥{cost:.2f}")
        total = sum(self._calc_job_cost(j)[0] for j in jobs)
        # 与界面合计（_update_total_cost）口径一致：附加服务费（派送/加急/首页）
        extra = tab.calc_extra_total(total, self._config) if tab else 0.0
        if extra > 0:
            lines.append(f"附加服务费: ¥{extra:.2f}")
        # 合计行：上方一条与抬头同款的分隔线 + 💰 前缀（2026-10-21 用户要求；与小程序/APP 的
        # 「💰合计」同口径）。钉住：tests/verify_copy_reserved_sync.py ③b
        lines.append("-" * 14)
        lines.append(f"💰合计: ¥{total + extra:.2f}")
        return "\n".join(lines), order_number

    def _on_copy_detail(self):
        """复制当前标签页的计费明细到剪贴板（含订单号）。无成员时禁止创建订单。"""
        if not self._has_members():
            self._show_no_member_hint()
            return
        if self._block_price_copy_if_unconfirmed(self._get_current_jobs(), "复制计费明细"):
            return
        text, _order_number = self._price_detail_text()
        if not text:
            return
        _GUI.QApplication.clipboard().setText(text)
        if self._copy_detail_btn:
            self._copy_detail_btn.setText("已复制")
            if hasattr(self, "_is_dark_theme"):
                from ui.icons import icon_color_for_theme, make_icon
                self._copy_detail_btn.setIcon(make_icon("check", icon_color_for_theme(self._is_dark_theme(), "success"), 15))
            self._copy_detail_btn.setEnabled(False)
        if self._copy_total_timer:
            self._copy_total_timer.start(5000)


    # ──────── 转换完成回调 ────────

    @staticmethod
    def _duplex_mode_for_orientation(orientation: str) -> str:
        """双面翻转轴按**页面方向**推导（短边流程的唯一推导入口，2026-11 需求 4）。

        横版内容（landscape）双面按**短边**翻，翻过来才是正的；竖版（portrait）按
        **长边**翻（默认值）。方向未知（"" / "mixed"）时保守取长边 —— 与历史行为一致，
        且 manual_duplex 的「长边才补偿第 2 趟 180°」口径匹配。

        云端/本地落单与转换完成后的复核都用这一个函数，别在别处再手写一遍三元表达式。
        """
        return "short-edge" if (orientation or "").strip().lower() == "landscape" else "long-edge"

    def _settle_pdf_ready(self, tab_key: str, target_row: int, *, page_count: int,
                          orientation: str, old_page_count: int,
                          old_orientation: str) -> bool:
        """PDF 刚到手（真正转换 / 缓存命中）⇒ 把**这一行**按新事实收尾；False = 已打回撤下。

        调用方只负责把 cached_pdf / page_count / orientation / blank_tail 写到 job 上，
        其余"因页数而变"的动作全在这里，两个入口共用这一份：

          页数变了 ⇒ 还原末尾空白页排除 → 云端每文件选项落地 → 本地默认排末尾空白页
          → 单页归一化 → 双面翻转轴复核 → 落盘
          → 表格（页数 / 方向 / 单/双面 / 费用）局部刷新 → 右侧「编辑选中任务」面板重画。

        为什么必须一份（2026-12-05 用户截图）：真转换与缓存命中是**同一个事实**的两个
        入口，原先各写一套，于是加功能总只补了一边 —— 2026-10-28 缓存命中漏了
        blank_tail（页数列一个 ⚠ 都没有），2026-12-05 漏了 `_set_duplex_cell`：命中缓存的
        .xls 页数/方向/费用都更新了，「单/双面」永远停在「检测中」，右侧面板也还按
        "页数未知"的样子亮着双面与「分两趟打印 · 中途需翻纸」。同一个事实只许一套收尾。
        """
        jobs = self._tab_jobs(tab_key)
        if not (0 <= target_row < len(jobs)):
            return False

        # 换引擎重转 / 重新命中缓存 ⇒ 页数可能变。旧的"排除范围"是按旧页数算出来的，
        # 对不上就是错页，所以先还原成排除前的范围再按新页数重标（默认开启时随后自动重排）。
        if (jobs[target_row].blank_undo_range is not None
                and int(page_count or 0) != int(old_page_count or 0)):
            jobs[target_row].page_range = jobs[target_row].blank_undo_range or ""
            jobs[target_row].blank_undo_range = None
            self._log(f"↩ 页数变化（{old_page_count}→{page_count}）："
                      f"已还原末尾空白页的排除，按当前开关重排")

        # ── 顾客勾的每文件开关：Word 文件到这里才第一次有 PDF ──
        # 落地时 page_count/blank_tail 都是 0 ⇒ 「排除末尾空白页」与「封面单独打印」当场
        # 做不了（原先就是这样被静默丢掉的）。这里补落地一次；幂等 guard 在
        # `_apply_cloud_file_options` 里（已排过 / 页数仍未知 ⇒ 不重复动作）。
        if not self._apply_cloud_file_options(jobs[target_row]):
            # 顾客填的封面页校验不合格 ⇒ 已打回并撤下该文件，这一行不用再更新
            return False

        # ── 本地默认「排除末尾空白页」（2026-11-13 默认开启）──
        # 云端单的排除由上面的顾客请求位负责；本地单按默认开关真正排掉。放在这里是因为
        # 下面的单页归一化马上要读 page_range（排完只剩 1 页 ⇒ 直接改单面）。
        if self._auto_exclude_blank_tail(jobs[target_row]) > 0:
            self._save_config()

        # ── 单页归一化：有效页数 == 1 的本地文件一律改单面（2026-10-17 现场事故）──
        # 现场：单页 docx 的 job.duplex="on"（print_config.json 里 page_count=1）→ 日志
        # 「正在打印 (份数:1, 双面:on)」→ 驱动弹 HP「双面打印说明」向导，打出一张空白页 +
        # 正式页。1 页纸物理上不可能双面（配对需要 2 页），请求双面只会多走一张空白纸。
        # 页数**未知(0) 不是 1 页**：`_count_pages_in_range("", 0) == 0`，绝不能归一化
        # （否则云端/还没分析出页数的文件会被误判成单面而丢掉双面）。
        # ⚠ 打印侧另有一道**硬闸门**（`PrintWorker._effective_duplex`，按真实 PDF 数页），
        #    覆盖云端订单 / 旧配置 / 手工改坏；这一道只负责让界面与配置先和事实一致。
        _single_page_norm = False
        _job = jobs[target_row]
        _is_img = (bool(_job.file_path)
                   and os.path.splitext(_job.file_path)[1].lower() in self.IMAGE_EXTS)
        if (not _is_img and _job.duplex == "on"
                and int(_GUI._count_pages_in_range(_job.page_range or "", _job.page_count or 0)) == 1):
            _job.duplex = "off"
            _single_page_norm = True
            self._log(f"  → {_job.display_name or os.path.basename(_job.file_path)} "
                      f"实际只打 1 页 → 自动改为单面"
                      f"（1 页双面物理上不可能，请求双面会让驱动多送一张空白纸）")

        # ── 翻转轴复核：真实 PDF 到手后，方向可能跟落地时的猜测不一样 ──
        # 落地时 `.doc` 完全没有方向（""）、`.docx` 只有 XML 粗判，duplex_mode 只能按
        # 「横=短边 / 其它=长边」先猜一把（`_duplex_mode_for_orientation`）。短边双面的
        # Word 没转 PDF 就下单，就是靠这一猜。转完才发现真方向 ⇒ 短边/长边必须按**新方向**
        # 再来一次，否则竖版正文被猜成横向 → 按短边翻，第 2 趟整页是歪的。
        # 只在"这一行还是自动推导值"时纠正：操作员在编辑面板显式选过的长/短边一律不动。
        _axis_fixed = False
        if (not _is_img) and orientation in ("portrait", "landscape"):
            _auto_before = self._duplex_mode_for_orientation(old_orientation)
            _cur_mode = str(getattr(_job, "duplex_mode", "") or "").strip().lower()
            if _cur_mode in ("", _auto_before):
                _auto_after = self._duplex_mode_for_orientation(orientation)
                if _auto_after != _cur_mode:
                    _job.duplex_mode = _auto_after
                    _axis_fixed = True
                    _ori_cn = "横" if orientation == "landscape" else "竖"
                    _axis_cn = "短边" if _auto_after == "short-edge" else "长边"
                    self._log(f"  → {_job.display_name or os.path.basename(_job.file_path)} "
                              f"实际是{_ori_cn}版 → 双面翻转轴改为「{_axis_cn}」"
                              + ("（横向内容按短边翻，第 2 趟不补偿 180°）"
                                 if _auto_after == "short-edge" else ""))

        self._save_config()

        # 仅当目标标签页是当前前台标签页时才更新表格（后台标签页表格不可见）
        if not tab_key or tab_key == self._current_tab:
            self._set_current_jobs(jobs)
            if target_row < self._table.rowCount():
                self._set_pages_cell(target_row, jobs[target_row])
                ori_map = {"portrait": "竖", "landscape": "横", "mixed": "混"}
                ori_text = ori_map.get(orientation, "")
                self._table.item(target_row, self.COL_ORIENT).setText(ori_text)
                # 页数一到，「单/双面」立刻按生效值刷新（Phase 0.4：不再只在
                # 「单页归一化 / 翻转轴复核」时才重画 —— 那样 1 页文件在转换完成前一直
                # 写着「检测中」，转完却又可能停在旧文案）。文案口径全在 _duplex_cell_text。
                self._set_duplex_cell(target_row, jobs[target_row])
                if _single_page_norm or _axis_fixed:
                    # 归一化改了 job.duplex / 复核改了 duplex_mode → 整行重画一次，
                    # 保证「份数/单双面/费用」同一次事件里都对齐（只改几格会留下
                    # "表格写着双面、实际按单面打"的假象）。
                    self._fill_table_row(target_row, jobs[target_row])
            self._recalc_row_cost(target_row)
            self._update_total_cost()
            # 转换完成 = 这一行的「页数/方向/末尾空白页」事实变了 → 编辑面板跟着重画一次。
            # （旧写法只处理「单页归一化」这一种情况，于是 Word 转完面板还停在未转换的样子。）
            self._refresh_edit_panel_after_convert(target_row)
        return True

    def _on_convert_finished(self, row: int, file_path: str, cached_pdf: str, page_count: int,
                             orientation: str, tab_key: str = ""):
        """后台 PDF 转换完成 → 按 file_path 匹配行并更新标签页数据、表格。

        多文件订单并发转换时行号可能错位，统一按 file_path 找行：
        row 处恰好匹配直接回写，否则扫描全部 job；找不到（文件已被删除）→ 丢弃结果并留日志。
        tab_key（2026-12）：目标标签页（无障碍后台创建时定位；空 = 当前前台标签页）。"""
        tab_key = tab_key or self._current_tab
        # 取消 ≠ 失败（2026-11）：清空标签页/退出时会一次性取消几十个 worker，它们都用
        # CONVERT_CANCELLED 报告。这种结果既不该留「转换失败」日志，也不该触发重试 ——
        # 行通常已经不在了，安静收场即可。
        if page_count == _GUI.CONVERT_CANCELLED:
            return
        # 按 file_path 匹配行
        jobs = self._tab_jobs(tab_key)
        target_row = None
        if row < len(jobs) and jobs[row].file_path == file_path:
            target_row = row
        else:
            for i, j in enumerate(jobs):
                if j.file_path == file_path:
                    target_row = i
                    break
        if target_row is None:
            # 文件已被删除（或结果落到了别的标签页）→ 丢弃这次结果。
            # 2026-11：以前这里是**完全静默**的，还会把刚转好的 PDF 删掉 —— 现场"页数一直
            # 不更新"就查无实据。现在留一条日志；只有临时文件才删，pdf_cache 里的产物留着
            # （下次加同一个文件还能命中，删了等于白转一次）。
            self._log(f"⚠ 转换结果无对应行，已忽略：{os.path.basename(file_path or '')}"
                      f"（标签页 {tab_key}）")
            if cached_pdf and os.path.isfile(cached_pdf):
                _in_cache = False
                try:
                    import paths as _paths_c
                    _in_cache = os.path.dirname(os.path.abspath(cached_pdf)).lower() == \
                        os.path.abspath(_paths_c.pdf_cache_dir()).lower()
                except Exception:
                    _in_cache = False
                if not _in_cache:
                    try:
                        os.remove(cached_pdf)
                    except OSError:
                        pass
            return
        if not cached_pdf:
            if (not tab_key or tab_key == self._current_tab) and target_row < self._table.rowCount():
                self._table.item(target_row, self.COL_PAGES).setText("?")
            # 2026-11：失败以前只体现成界面上一个 "?"，日志里一个字都没有。
            # 现在留痕 + 一次自动重试（多数失败是并发抢 Word 进程导致的瞬时失败）。
            self._log(f"⚠ 转换失败，页数未知：{os.path.basename(file_path or '')}"
                      f"（稍后自动重试一次）")
            self._schedule_convert_retry(file_path, tab_key)
            return

        jobs = self._tab_jobs(tab_key)
        old_pdf = jobs[target_row].cached_pdf
        if old_pdf and os.path.isfile(old_pdf) and old_pdf != cached_pdf:
            try:
                os.remove(old_pdf)
            except OSError:
                pass
        _old_page_count = int(jobs[target_row].page_count or 0)
        # 转换**前**的方向：`.doc` 落地时是 ""（完全未知），`.docx` 只有 XML 粗判 ——
        # 复核翻转轴时要靠它还原"当时自动推导出来的是什么值"。
        _old_orientation = str(jobs[target_row].orientation or "").strip().lower()
        jobs[target_row].cached_pdf = cached_pdf
        jobs[target_row].page_count = page_count
        jobs[target_row].orientation = orientation
        # 末尾空白页检测：只在**真实 PDF 到手**之后才谈得上（.doc/.docx 的页是转换出来的）。
        # 这里只标；排除动作有三个入口：本地默认开关（下面的 _auto_exclude_blank_tail）、
        # 云端顾客的要求（紧接着的 _apply_cloud_file_options）、操作员勾选。
        jobs[target_row].blank_tail = self._detect_blank_tail(cached_pdf)
        # 到这里「页数 / 方向 / 空白尾页」三件事已经是事实了 —— 剩下的收尾（顾客每文件
        # 选项、本地默认排空白页、单页归一化、翻转轴复核、表格与右侧面板刷新）与缓存命中
        # 走**同一份** `_settle_pdf_ready`，别再在这两个入口各写一套（2026-12-05 修的就是
        # 那样漏刷「单/双面」的 bug）。
        if not self._settle_pdf_ready(tab_key, target_row, page_count=page_count,
                                      orientation=orientation,
                                      old_page_count=_old_page_count,
                                      old_orientation=_old_orientation):
            return

        # 转换完成后存入 MD5 缓存（供后续同文件复用，避免重复转换）
        if cached_pdf and os.path.isfile(cached_pdf) and target_row < len(jobs):
            job = jobs[target_row]
            # 如果没有 source_md5，从源文件计算
            if not job.source_md5 and job.file_path and os.path.isfile(job.file_path):
                try:
                    job.source_md5 = self._cloud_client._compute_md5_file(job.file_path) if self._cloud_client else ""
                except Exception:
                    pass
            # 存入 MD5 缓存索引（docx 按转换引擎分开缓存，避免 WPS 文档被 Word 渲染的错误 PDF 被复用）
            if job.source_md5:
                _job_ext = os.path.splitext(job.file_path)[1].lower()
                if _job_ext in (".xls", ".xlsx", ".et"):
                    # 表格：产物已经由 ConvertWorker 直接落在「引擎身份」命名的缓存路径上
                    # （…_x{excel|wps|lo}.pdf），这里**只补索引条目**，不再搬家改名。
                    # 必须写索引：retention.sweep_pdf_cache 会把「磁盘上有、索引里没有」的
                    # PDF 当孤儿删掉，那样每单都要重跑一次 Excel（约 2 秒/单）。
                    try:
                        import paths as _paths
                        import xlsx_printer as _xp
                        _cdir = _paths.pdf_cache_dir()
                        _key = os.path.splitext(os.path.basename(cached_pdf))[0]
                        _tag = _key.rsplit("_x", 1)[-1] if "_x" in _key else ""
                        _xp.upsert_cache_index(_cdir, _key, {
                            "original_name": job.display_name or os.path.basename(job.file_path),
                            "source_ext": _job_ext,
                            "page_count": page_count,
                            "engine": _tag,
                            "created_at": datetime.now().strftime("%Y-%m-%d %H:%M:%S"),
                        })
                    except Exception as e:
                        self._log(f"  → 表格缓存索引写入失败: {e}")
                elif _job_ext in (".ppt", ".pptx", ".dps"):
                    # 演示文稿：产物已由 ConvertWorker 按 ppt_printer.cache_key（引擎 +
                    # 版式签名）落盘，这里**只补同一条带签名 key 的索引**，不再复制成
                    # 纯 <MD5>.pdf，也绝不写没有版式信息的云端索引（否则其它版式按 MD5
                    # 预查会命中错版 PDF）。临时文件（无 MD5 时转换）不进索引。
                    try:
                        import paths as _paths
                        import ppt_printer as _pp
                        _cdir = _paths.pdf_cache_dir()
                        _key = os.path.splitext(os.path.basename(cached_pdf))[0]
                        _in_cache_dir = (
                            os.path.dirname(os.path.abspath(cached_pdf)).lower()
                            == os.path.abspath(_cdir).lower())
                        if _in_cache_dir and _key.startswith(str(job.source_md5) + "_ppt"):
                            _tag = _key.rsplit("_ppt", 1)[-1].split("_o", 1)[0]
                            _pp.upsert_cache_index(_cdir, _key, {
                                "original_name": job.display_name or os.path.basename(job.file_path),
                                "source_ext": _job_ext,
                                "page_count": page_count,
                                "engine": _tag,
                                "created_at": datetime.now().strftime("%Y-%m-%d %H:%M:%S"),
                            })
                    except Exception as e:
                        self._log(f"  → 演示文稿缓存索引写入失败: {e}")
                elif self._cloud_client:
                    # 写侧判定必须与读侧同一口径（原先只看 engine：图片/PDF/TXT 的 job.engine
                    # 默认就是 "word" ⇒ 写成 _eword 后缀，而读侧只按 .docx 加后缀 ⇒ 永不命中）
                    _cache_engine = _GUI.cache_engine_for(job.file_path, getattr(job, 'engine', ''),
                                                     self._effective_md_engine(job))
                    try:
                        self._cloud_client._save_pdf_to_cache(
                            job.source_md5, cached_pdf,
                            job.display_name or os.path.basename(job.file_path),
                            os.path.splitext(job.file_path)[1].lower(),
                            page_count,
                            getattr(job, 'image_orientation', 'auto'),
                            _cache_engine,
                        )
                    except Exception as e:
                        self._log(f"  → MD5 缓存保存失败: {e}")
                else:
                    # 离线：直接更新 pdf_cache/index.json
                    try:
                        import json as _json
                        import paths as _paths
                        cache_dir = _paths.pdf_cache_dir()
                        idx_path = os.path.join(cache_dir, "index.json")
                        idx = {}
                        if os.path.exists(idx_path):
                            with open(idx_path, "r", encoding="utf-8") as _f:
                                idx = _json.load(_f)
                        idx[_GUI.pdf_cache_key(job.source_md5, getattr(job, 'image_orientation', 'auto'), _cache_engine)] = {
                            "original_name": job.display_name or os.path.basename(job.file_path),
                            "source_ext": os.path.splitext(job.file_path)[1].lower(),
                            "page_count": page_count,
                            "engine": _cache_engine,
                            "created_at": datetime.now().strftime("%Y-%m-%d %H:%M:%S"),
                        }
                        with open(idx_path, "w", encoding="utf-8") as _f:
                            _json.dump(idx, _f, ensure_ascii=False, indent=2)
                    except Exception as e:
                        self._log(f"  → 离线缓存保存失败: {e}")
                # 🛑 2026-11-02 现场事故（HN20261102-0005 打了三份、0006/0007 一页未打）：
                # 这里原来无条件调 `_set_current_jobs(jobs)`，而 `jobs` 是**目标标签页**
                # （tab_key）的列表对象 —— 后台标签页转换完成会把前台标签页的 jobs 整表
                # 替换成这份对象，两页从此共享同一个 list。随后在前台页点「开始打印」，
                # 打出来的是**另一个订单**的文件：08:18:35/38 两次 tab3 转换把 #956 的两个
                # 文件分别灌进 tab6/tab7 ⇒ #956 打了 3 份，#1943/#1944 从未打印。
                # 保存 source_md5 只需要把配置落盘，不需要（也绝不能）动当前页的 jobs。
                if not tab_key or tab_key == self._current_tab:
                    self._set_current_jobs(jobs)  # 保存 source_md5 到配置
                else:
                    self._save_config()

        # 转换完成后立刻保存副本到桌面
        if self._config.keep_temp_pdf and cached_pdf and os.path.isfile(cached_pdf):
            file_path = jobs[target_row].file_path if target_row < len(jobs) else ""
            original_base = os.path.splitext(os.path.basename(file_path))[0] if file_path else "document"
            desktop = os.path.join(os.path.expanduser("~"), "Desktop")
            dest_name = f"[转换]{original_base}.pdf"
            dest_path = os.path.join(desktop, dest_name)
            try:
                shutil.copy2(cached_pdf, dest_path)
                self._log(f"  → 转换副本已保存到桌面: {dest_name}")
            except OSError as e:
                self._log(f"  → 保存转换副本到桌面失败: {e}")

    def _cloud_new_tab_should_focus(self) -> bool:
        """云端新订单落地建标签页时，是否要把前台切到那个标签页（2026-10 用户要求）。

        判据只有两条 —— **当前标签页为空** 或 **已锁定（frozen）**：
          · 空标签页：没有任何正在准备的任务，切过去零打扰；
          · 已锁定：订单已开始打印、标签页已固定不可编辑，前台停在那里也没事可做
            （现场：打完一单标签页锁着，无障碍订单在后台悄悄建了标签页，操作员看不到）。
        当前标签页有未打印任务且未锁定时 **不切**（保持原行为：不抢正在编辑的前台）。
        """
        tab = self._config.tabs.get(self._current_tab)
        if tab is None:
            return True                     # 标签页已被删除/找不到 → 没有需要保护的前台
        if getattr(tab, "frozen", False):
            return True
        return len(getattr(tab, "jobs", None) or []) == 0

    def _focus_cloud_tab(self, key: str) -> None:
        """把前台切到云端订单标签页（与 `_switch_tab` 同口径）。

        切之前先结算旧标签页的「撤回清空」窗口（`_cancel_undo_if_active`）：撤回备份与
        5 秒定时器都按 `_current_tab` 索引，若切页时不清，备份会留在旧 key 上、
        定时器到期也弹不回来（被清空的云端任务永远不向后端放弃）。
        """
        if not key or key == self._current_tab:
            return
        self._cancel_undo_if_active()
        self._current_tab = key
        self._config.active_tab = key

    def _add_cloud_tasks_to_new_tab(self, tasks: list, switch_tab: bool = True) -> str | None:
        """将同一订单的多个云端任务添加到同一个新标签页，全部加入后再刷新显示。
        switch_tab=False（无障碍/预约自动打印）：默认在后台创建/追加、不切换当前标签页；
        但当前标签页为空或已锁定（`_cloud_new_tab_should_focus`）时仍会切过去。
        返回目标标签页 key（供后台打印定位 jobs；tasks 为空返回 None）。"""
        if not tasks:
            return None
        # 后台落地（switch_tab=False）也切前台的条件：当前标签页为空 / 已锁定。
        # 在这里统一决定，同一订单的多个文件走同一口径（不会中途换前台）。
        if not switch_tab and self._cloud_new_tab_should_focus():
            switch_tab = True
        target_key = None
        for task in tasks:
            target_key = self._add_cloud_task_to_new_tab(task, is_first=(task == tasks[0]),
                                                         switch_tab=switch_tab)
        # 全部任务加入后再刷新表格/显示（而非只对第一个刷新）→ 确保所有文件可见
        self._save_config()
        self._rebuild_table()
        self._refresh_tab_display()
        self._sync_edit_enabled(False)
        return target_key

    def _find_tab_for_order(self, order_id) -> str | None:
        """查找已包含指定云端订单任务的标签页 key；无则返回 None。
        用于多文件订单：即使文件下载完成时间分散（超过防抖窗口），也追加到同一标签页。"""
        if not order_id:
            return None
        for key, tab in self._config.tabs.items():
            if any(getattr(j, 'order_id', 0) == order_id for j in tab.jobs):
                return key
        return None

    def _add_cloud_task_to_new_tab(self, task: _GUI.CloudTask, is_first: bool = True,
                                   switch_tab: bool = True) -> str:
        """将云端任务添加到标签页并（默认）切换过去。同一订单已有标签页 → 追加到该标签页。
        switch_tab=False（无障碍/预约自动打印）：默认后台创建/追加、不切换当前标签页，
        除非当前标签页为空或已锁定（见 `_cloud_new_tab_should_focus`）。
        返回目标标签页 key。"""
        # 同一订单已有标签页 → 追加到它，而不是新建（防下载完成时间分散导致拆成多个标签页）
        existing_key = self._find_tab_for_order(task.order_id)
        if existing_key is not None:
            if switch_tab:
                self._focus_cloud_tab(existing_key)
            is_first = False
        if is_first:
            tab_keys = self._sorted_tab_keys(self._config.tabs)
            last_num = self._safe_int_key(tab_keys[-1]) if tab_keys else 0
            new_key = str(last_num + 1)
            # 用前端订单的附加服务覆盖默认值
            tab_settings = _GUI.TabSettings()
            tab_settings.delivery_enabled = task.delivery_enabled
            tab_settings.delivery_location = task.delivery_location
            tab_settings.urgency = task.urgency
            tab_settings.cover_page = task.cover_page
            tab_settings.cover_page_price = task.cover_page_price
            # v4.6：云端订单备注 → 标签页级备注（编辑面板显示，可修改后覆盖上报）
            tab_settings.remark = getattr(task, 'remark', '') or ''
            # ── 订单创建时间（#7）：云端订单的创建时间**以后端下发为准** ──
            # 顾客在小程序下单那一刻才是真实的下单时间；本地收到任务可能晚几分钟（重连、
            # 下载排队），用"收到任务的时刻"会让结算页的等待时长凭空变短。
            # 后端没给（旧版本）才留空，等第一次要号/开打时补写。
            _cloud_created = str(getattr(task, 'created_at', '') or '').strip()
            if _cloud_created:
                tab_settings.created_at = _cloud_created
            # v24.1：云端订单若由管理员在前端标记"管理员自行打印"→ 预勾选并沿用归属人；
            # 否则为顾客订单（不是管理员自行打印），归属人默认当前机位管理员。
            # v5.24：顾客订单标签页归属 = 下单用户绑定的成员名（bound_owner_name，后端反查
            # 收支清算成员绑定），不再回退到「第一个成员」；管理员自打订单沿用 task.owner_name。
            # v5.25：未绑定成员的普通用户订单 → 归属固定显示「普通用户」（非真实成员）。
            tab_settings.is_admin_print = bool(getattr(task, 'is_admin_print', False))
            task_owner = (getattr(task, 'bound_owner_name', '')
                          or getattr(task, 'owner_name', '') or '').strip()
            if task_owner:
                tab_settings.owner_name = task_owner
            elif not tab_settings.is_admin_print:
                tab_settings.owner_name = _GUI.FALLBACK_OWNER_NAME
            self._config.tabs[new_key] = tab_settings
            if switch_tab:
                self._focus_cloud_tab(new_key)
        else:
            # 追加到已存在的订单标签页（switch_tab=False 时 _current_tab 未切换，须显式用 existing_key）
            new_key = existing_key if existing_key is not None else self._current_tab

        # 追加到老标签页时补一次后端下发的创建时间（该字段是 2026-11 新增的，
        # 之前建的标签页 created_at 为空；订单创建时间仍只写一次，已有值不动）
        _ctab = self._config.tabs.get(new_key)
        if _ctab is not None and not getattr(_ctab, "created_at", ""):
            _cloud_created2 = str(getattr(task, 'created_at', '') or '').strip()
            if _cloud_created2:
                _ctab.created_at = _cloud_created2

        # 🔴-A2（2026-11-10 体检）：同一个 task 只能在一页里占一行。
        # 现场成因：预约单状态机（`_scheduled_state.json`）与配置文件（tabs + jobs）是两处
        # 各自落盘的，重启后两边都会恢复；`_load_scheduled_state()` 恢复出的 `tab_key` 是空的
        # ⇒ 到点走「建标签页」路径 → `_find_tab_for_order()` 命中**已经有一行的**旧页 →
        # 无条件 append ⇒ 同一文件两行、打印两遍、按两份收钱。这里按 task_id 认人。
        if task.task_id:
            _tkey = new_key
            for _j in (self._config.tabs[_tkey].jobs or []):
                if int(getattr(_j, "task_id", 0) or 0) == int(task.task_id):
                    self._log(
                        f"☁ 云端任务 #{task.task_id} 已在标签页 {_tkey}（重复下发/重启重放），"
                        f"不重复添加")
                    if switch_tab:
                        self._focus_cloud_tab(_tkey)
                    return _tkey

        ext = os.path.splitext(task.local_path)[1].lower() if task.local_path else ""
        image_exts = {".jpg", ".jpeg", ".png", ".bmp", ".gif", ".webp"}
        # 仅使用任务自带的 source_md5（后端 MD5 索引提供），不再主线程计算大文件 MD5（防 UI 冻结）；
        # 缺失时由 _start_convert_worker 在转换流程中计算
        source_md5 = getattr(task, 'source_md5', '') or ''

        page_count = 0; orientation = ""; cached_pdf = ""; blank_tail = 0
        need_convert = False

        # 0. 先确定 docx 转换引擎（缓存 key 需按引擎隔离，必须在查缓存之前计算；
        #    WPS 编辑的文档必须用 WPS 引擎渲染，避免 WPS 特殊布局被 Word 渲染出错）
        engine = "word"
        cache_engine = ""
        # Markdown：任务自带 md_engine（云端订单按文件选择）优先，空串跟随本机全局默认
        _task_md_engine = (_GUI.normalize_md_engine(getattr(task, "md_engine", ""), allow_empty=True)
                           or self._effective_md_engine())
        if ext in (".doc", ".docx", ".wps", ".rtf") and task.local_path:
            from converter import _read_office_last_editor, get_available_engines
            available = get_available_engines()
            # .doc 也按作者程序选引擎（WPS 生成的页脚文本框页码，Word 会丢数字）
            editor = _read_office_last_editor(task.local_path)
            preferred = "wps" if editor == "wps" else "word"
            for eng in ([preferred] + [e for e in ["word","wps","libreoffice"] if e != preferred]):
                if available.get(eng, False): engine = eng; break
        # 引擎后缀判定统一走 cache_engine_for（.doc/.docx + word/wps、.md + md_engine 才有后缀）
        if ext in (".doc", ".docx", ".wps", ".rtf") or ext in (".md", ".markdown", ".mdown", ".mkd"):
            cache_engine = _GUI.cache_engine_for(task.file_name, engine, _task_md_engine)

        # 1. 检查 PDF 缓存（MD5 索引；图片按方向、Word 文档按转换引擎分开缓存）
        #
        # ⚠ 2026-10-28 修的真实缺陷（现场 HN20261028-0002 撞上）：放行 COM 的文件**不能**采纳
        #   一份"引擎身份不明"的缓存 —— 页数分析路径恒用 LibreOffice 转换，历史上会把
        #   `.doc` 的产物写进打印缓存（当时 `.doc` 的 `cache_engine_for()` 恒返回 ""，
        #   不带引擎后缀），于是打印侧算出的 key 与它完全相同 ⇒ 永远命中那份 LO PDF ⇒
        #   管理员例外对 `.doc` 结构性失效（勾了自打也不会走 Word/WPS）。2026-11-25 起
        #   `.doc` 也按引擎隔离（`cache_engine_for` 返回 `_eword`/`_ewps`），这个洞被结构性地
        #   堵上：下面那个闸门只剩"算不出引擎身份"的窄情形才触发。
        _com_allowed = _GUI.cloud_word_com_allowed(getattr(task, 'uploader_is_admin', False))
        _cache_identity_known = bool(cache_engine)
        _skip_cache_for_com = (_com_allowed and ext in (".doc", ".docx")
                               and not _cache_identity_known)
        # 演示文稿/表格不走通用 MD5 预查：缓存 key 带引擎+版式签名，云端任务又没有每任务
        # 版式且引擎可能被锁 LibreOffice ⇒ 这里保守不命中，让后续按生效版式重转/查带签名缓存。
        if (source_md5 and self._cloud_client and not _skip_cache_for_com
                and ext not in (".ppt", ".pptx", ".dps", ".xls", ".xlsx", ".et")):
            cached_pdf, cached_meta = self._cloud_client._get_cached_pdf(
                source_md5, getattr(task, 'image_orientation', 'auto'), cache_engine)
            if cached_pdf and cached_meta:
                # 2026-11-24 P0-1：索引里的 0 是「下载时还没数页」的占位，不是真页数。
                # 原来见 0 就跳过 get_pdf_info、直接记「→ 0 页」，那 0 又进了报价。
                # 现在 <=0 一律回 PDF 本身数（同一把 get_pdf_info，不另立口径）。
                from cloud_client import resolve_cached_page_count as _rcpc
                page_count = _rcpc(cached_meta, cached_pdf)
                orientation = ""  # 缓存里可能没有 orientation，从 PDF 读取
                if page_count > 0:
                    from pdf_printer import get_pdf_info as _gpi
                    _info = _gpi(cached_pdf)
                    orientation = _info.get("orientation", "")
                    blank_tail = self._detect_blank_tail(cached_pdf)
                if int(page_count or 0) <= 0:
                    _GUI.logger.warning(
                        "云端缓存命中但页数为 0，将按 0 页计费上报: %s (MD5=%s)",
                        task.file_name, source_md5[:8])
                self._log(f"📦 缓存命中: {task.file_name} → {page_count} 页 (MD5={source_md5[:8]}...)"
                          + (f", 引擎={cache_engine}" if cache_engine else ""))
        if _skip_cache_for_com:
            self._log(f"  → 管理员上传：跳过无引擎身份的既有 PDF 缓存，按 {engine} 重新转换"
                      f"（避免复用分析路径留下的 LibreOffice 产物）")
            cached_pdf = ""

        # 2. 未命中缓存 → 从本地文件获取信息
        if page_count <= 0 and task.local_path and os.path.isfile(task.local_path):
            if ext == ".pdf":
                info = _GUI.get_pdf_info(task.local_path); page_count = info["page_count"]; orientation = info["orientation"]
                blank_tail = self._detect_blank_tail(task.local_path)
            elif ext in image_exts:
                # 显式方向（云端任务自带）优先：横图选"竖向"时 PDF 是竖版，列表也得显示竖版
                info = _GUI.get_image_info(task.local_path,
                                      str(getattr(task, "image_orientation", "") or "auto"))
                page_count = info["page_count"]; orientation = info["orientation"]
            elif ext == ".docx":
                orientation = _GUI.get_docx_orientation(task.local_path)

        is_image = ext in image_exts
        # 短边/长边只按**方向**推导（未知方向=长边）；转换完成后由 _on_convert_finished 复核
        duplex_mode = self._duplex_mode_for_orientation(orientation)

        # ── 云端下发的两个每文件选项（2026-11-02 用户需求）────────────────────────
        # 「排除末尾空白页」：顾客在小程序/APP 勾了 ⇒ 这里真排除（空白页判定只有本机有
        # PyMuPDF，后端没有），排除后**立刻回报** page_range_truncated，后端据此重算价格
        # （排除掉的空白页不收钱）。
        # 「封面单独打印」：所列页一页一张纸；填错 / 超页数 / 不在范围内 ⇒ **打回**，
        # 不能静默按整份双面打出去。
        # ⚠ 2026-11-09：Word 文件落地时**还没有 PDF**（page_count/blank_tail 都是 0），
        #   这两个动作当场做不了 ⇒ 请求记在 job 上（blank_tail_exclude / simplex_request），
        #   转换完成时由 `_apply_cloud_file_options` 再落地一次。页数已知（PDF/缓存命中）
        #   就在下面当场落地，路径与话术完全不变。
        simplex_raw = (getattr(task, "simplex_pages", "") or "").strip()
        job = _GUI.PrintJob(
            file_path=task.local_path or "",
            copies=task.copies if task.copies > 0 else 1,
            duplex="off" if is_image else (task.duplex or "on"),
            duplex_mode=duplex_mode,
            page_range=task.page_range or "",
            page_count=page_count,
            orientation=orientation,
            image_orientation=getattr(task, 'image_orientation', 'auto'),
            engine=engine,
            md_engine=_GUI.normalize_md_engine(getattr(task, "md_engine", ""), allow_empty=True),
            color_mode=_GUI.normalize_color_mode(getattr(task, "color_mode", "grayscale")),
            collate=bool(getattr(task, "collate", True)),
            pages_per_sheet=(
                _GUI.normalize_pages_per_sheet(getattr(task, "pages_per_sheet", 1))
                if _GUI.nup_layout.nup_applies(task.local_path or task.file_name or "") else 1
            ),
            task_id=task.task_id,
            order_id=task.order_id or 0,
            from_cloud=True,
            # 云端文件 ID：收尾时把「实际打印的 PDF」渲出的缩略图回传到这个文件上
            file_id=str(getattr(task, "file_id", "") or ""),
            source_md5=source_md5,
            blank_tail=blank_tail,
            blank_undo_range=None,
            simplex_enabled=False,
            simplex_pages="",
            # 顾客要求（待落地）：图片两项都无意义，与下面 is_image 判定同一口径
            blank_tail_exclude=bool(getattr(task, "blank_tail_exclude", False)) and not is_image,
            simplex_request="" if is_image else simplex_raw,
            display_name=task.file_name,  # 使用后端返回的原始文件名
            order_number=task.order_number,  # 云端订单号
            remark=getattr(task, 'remark', '') or '',  # 云端订单备注
            cached_pdf=cached_pdf,        # 使用缓存的 PDF（如有）
            # 2026-10-26 隐式规则：只有「管理员自打 + 管理员上传」才可能拿到 Word/WPS COM
            # 放行位；顾客订单/顾客上传的内容一律强制 LibreOffice。
            admin_self_print=bool(getattr(task, 'is_admin_print', False)),
            uploader_is_admin=bool(getattr(task, 'uploader_is_admin', False)),
        )
        if not is_image:
            # 页数已知时当场落地（空白页先排，封面页的"是否在范围内"要按新范围判）
            self._cloud_exclude_blank_tail(job, page_count)
            _sx_issue = self._cloud_apply_simplex(job)
            if _sx_issue:
                # 老口径：坏配置不建行（标签页里一行都不落），直接打回
                self._cloud_reject_task(task.task_id, task.order_number, _sx_issue)
                return new_key
        self._config.tabs[new_key].jobs.append(job)
        # 首次添加时间（2026-11 用户口径）：云端订单的文件落地到这一页 = 这一页第一次有文件。
        # 只在"刚 append 进去的是第一条"时写，同一订单后续文件不会改写它。
        if len(self._config.tabs[new_key].jobs) == 1:
            self._mark_tab_first_added(new_key)

        # Word 文件：缓存未命中时才启动转换（传真实行号，job 已 append；
        # 回调改为按 file_path 匹配，行号仅作快速路径提示；tab_key 定位目标标签页）
        # from_cloud=True（S1-04）：云端任务的文件默认强制 LibreOffice，不碰 COM。
        # allow_cloud_com（2026-10-28 口径）：只看**上传者是不是管理员**。
        if ext in (".doc", ".docx", ".wps", ".rtf") and task.local_path and not cached_pdf:
            row = len(self._config.tabs[new_key].jobs) - 1
            self._start_convert_worker(
                row, task.local_path, engine, tab_key=new_key, from_cloud=True,
                allow_cloud_com=_GUI.cloud_word_com_allowed(
                    getattr(task, 'uploader_is_admin', False)))
        # Markdown：缓存未命中（分析还没渲染过）→ 同样起转换补页数（引擎按任务 md_engine）
        if ext in (".md", ".markdown", ".mdown", ".mkd") and task.local_path and not cached_pdf:
            row = len(self._config.tabs[new_key].jobs) - 1
            self._start_convert_worker(
                row, task.local_path, engine, tab_key=new_key, from_cloud=True,
                allow_cloud_com=_GUI.cloud_word_com_allowed(
                    getattr(task, 'uploader_is_admin', False)))

        self._log(f"☁ 云端任务 #{task.task_id} 已添加到标签页 {new_key}")
        if self._cloud_client:
            self._cloud_client.accept_task(task.task_id)
        return new_key


    # ──────── 清空 / 撤回 / 移除 / 打印 ────────

    def _on_clear_list(self):
        """清空当前标签页 / 撤回清空（按钮双功能）。"""
        # 如果已经在撤回模式，则执行撤回
        if self._clear_undo_timer.isActive():
            self._on_undo_clear()
            return

        if self._is_current_tab_frozen():
            self._log("🔒 该标签页已固定，不可清空")
            return

        jobs = self._get_current_jobs()
        if not jobs:
            return
        self._cancel_all_convert_workers()
        # 不立即通知后端放弃：等撤回窗口(5s)过期或确认后才放弃，
        # 避免用户在 5 秒内点"撤回"后订单已被后端标记为放弃
        self._cleared_jobs_backup[self._current_tab] = list(jobs)
        # 订单时间也一起暂存：撤回时还原，不撤回就随这单一起作废（下一单新时间）
        _tab_cleared = self._config.tabs.get(self._current_tab)
        self._cleared_times_backup[self._current_tab] = (
            str(getattr(_tab_cleared, "created_at", "") or ""),
            str(getattr(_tab_cleared, "started_at", "") or ""),
            str(getattr(_tab_cleared, "first_added_at", "") or ""))
        self._reset_tab_order_times(self._current_tab)
        self._set_current_jobs([])
        # 清空 = 整页状态重置：之前的加/删历史对不上现在的列表了，一并丢掉
        self._forget_edit_history(self._current_tab)
        # 预约单指向该标签页 → 联动清理状态机（防到点打印空标签页/假打印）
        self._cleanup_scheduled_orders_for_tab(self._current_tab, reason="标签页已清空")
        self._rebuild_table()
        self._update_total_cost()
        self._refresh_tab_display()
        self._sync_edit_enabled(False)
        self._btn_clear.setText("撤回清空")
        self._btn_clear.setObjectName("btnUndo")
        self._btn_clear.style().unpolish(self._btn_clear)
        self._btn_clear.style().polish(self._btn_clear)
        if hasattr(self, "_refresh_ui_icons"):
            self._refresh_ui_icons()
        self._clear_undo_timer.start(5000)
        self._log(f"已清空标签页 {self._current_tab}（5秒内可撤回）")

    def _on_undo_clear(self):
        """撤回清空操作（按钮点击）。"""
        # 先取备份，再取消定时器（cancel 也会 pop，所以先取；时间戳同理）
        backup = self._cleared_jobs_backup.pop(self._current_tab, None)
        _times = self._cleared_times_backup.pop(self._current_tab, None)
        self._cancel_undo_if_active()
        if backup:
            self._set_current_jobs(backup)
            # 时间随任务一起还原：撤回 = 这单没被清掉，首次添加/创建/发起时间仍然是原来那一刻
            if _times:
                _tab_undo = self._config.tabs.get(self._current_tab)
                if _tab_undo is not None:
                    _tab_undo.created_at, _tab_undo.started_at = _times[0], _times[1]
                    if len(_times) > 2:      # 2026-11 新增「首次添加」，旧备份只有两个值
                        _tab_undo.first_added_at = _times[2]
            self._rebuild_table()
            self._update_total_cost()
            self._refresh_tab_display()
            self._log(f"已撤回标签页 {self._current_tab} 的清空操作")
        else:
            self._log("没有可撤回的清空操作")

    def _on_remove_selected(self):
        """移除表格中选中的行。"""
        if self._is_current_tab_frozen():
            self._log("🔒 该标签页已固定，不可移除文件")
            return
        rows = sorted(set(idx.row() for idx in self._table.selectedIndexes()), reverse=True)
        if not rows:
            return
        jobs = self._get_current_jobs()
        # 可撤销（Ctrl+Z）：先留一份「删了谁、原来在第几行」的账，删除成功后再入栈
        _removed_items = [(int(row), jobs[row]) for row in sorted(rows)
                          if 0 <= row < len(jobs)]
        _times_before = (str(getattr(self._config.tabs.get(self._current_tab), "created_at", "") or ""),
                         str(getattr(self._config.tabs.get(self._current_tab), "started_at", "") or ""),
                         str(getattr(self._config.tabs.get(self._current_tab), "first_added_at", "") or ""))
        # 通知后端放弃被移除的云端任务（已完成的跳过）
        for row in rows:
            if row < len(jobs):
                job = jobs[row]
                if getattr(job, 'sent', False):
                    continue
                self._abandon_cloud_job(job)
        # 取消被移除文件的转换 worker（防完成后回调写回已删除行/残留缓存）
        for row in rows:
            if row < len(jobs):
                self._cancel_convert_worker_for_path(jobs[row].file_path)
        for row in rows:
            if row < len(jobs):
                self._cancel_undo_if_active()
                del jobs[row]
        self._set_current_jobs(jobs)
        # 全删光了 ⇒ 这张订单结束（下次加文件是新单新时间；只剩部分文件时订单不变，时间保留）
        if not jobs:
            self._reset_tab_order_times()
        self._rebuild_table()
        self._update_total_cost()
        self._refresh_tab_display()
        self._sync_edit_enabled(False)
        # 可撤销（Ctrl+Z）：删了哪些、原来在第几行、当时的订单时间都记下（5 分钟内可还原）
        # 必须先入栈再清扫：清扫只删「没人引用」的暂存副本，历史里的任务要算引用，
        # 否则撤销回来的是一个指向已被删掉文件的空壳。
        if _removed_items:
            self._push_edit_history({
                "action": "remove", "tab": self._current_tab,
                "tab_obj": self._config.tabs.get(self._current_tab),
                "jobs": [job for _row, job in _removed_items],
                "rows": [row for row, _job in _removed_items],
                "times": _times_before,
            })
        # 被移除任务的暂存副本已无人引用 → 立即回收（仍被其他标签页/打印批次引用的会保留）
        self._sweep_staged_files("移除任务")

    def _on_start_print(self):
        """开始打印当前标签页的所有文件。"""
        if self._is_current_tab_frozen():
            _tab = self._config.tabs.get(self._current_tab)
            if not self._tab_manual_hold_startable(_tab):
                self._log("🔒 该标签页已固定，不能重复打印")
                return
            # ⏸ 预约单挂起等人工翻纸：锁着只是不许改单，人工开打必须放行
            # （2026-11-10 HN20261110-0005：日志让人点「开始打印」，程序自己拒绝）。
            self._log("▶ 预约单挂起后的人工开打：第 1 趟打完后会弹窗提示翻纸（第 2 趟）")
        jobs = self._get_current_jobs()
        if not jobs:
            self._log("当前标签页没有文件可以打印")
            return
        self._start_print_worker(list(jobs))

    def _refresh_config_jobs_from_table(self):
        """从表格同步任务列表到配置（已通过实时保存自动处理）。"""
        pass
