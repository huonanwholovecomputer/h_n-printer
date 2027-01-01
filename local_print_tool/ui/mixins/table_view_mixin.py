# -*- coding: utf-8 -*-
"""MainWindow · 表格视图 Mixin（G8b）：表格重建与行操作（行渲染 / 页数·双面文案 / 空白页率 / 价格与预估 / 表格选择与编辑面板刷新 / 表格右键菜单 / 预览 PDF / 行级局部刷新）。

2026-12-22 单文件巨石拆分：自 gui.py MainWindow 纯搬运（方法体零改动）。
依赖契约：只依赖 self（MainWindow 实例状态）与 gui.py 模块级名字（经 _GUI.<name> 动态读取）。
"""
from __future__ import annotations

import os
import subprocess
from PySide6.QtCore import Qt, QItemSelectionModel
from PySide6.QtWidgets import QTableWidgetItem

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

class TableViewMixin:
    """表格重建与行操作（行渲染 / 文案 / 选择与编辑面板 / 右键菜单 / 预览）。"""

    # ──────── 表格重建与行操作 ────────

    def _rebuild_table(self):
        """用当前标签页的 jobs 重建表格。"""
        # 顺序排查（2026-12-02）：重建前后对比文件序列，顺序变了就记一条（附调用点）。
        # 重建期间 selectionChanged 会连发（清空 + 逐行重填），用 suppress 压掉瞬态，
        # 结束再把"此刻真实选中"记为基线，免得下一次用户点选要跟一个假状态比。
        _prev_order = getattr(self, "_order_dbg_table_sig", None)
        self._order_dbg_suppress = int(getattr(self, "_order_dbg_suppress", 0) or 0) + 1
        try:
            self._table.setRowCount(0)
            # 表格换了主人（切页/新建/拖入/云端重建都会走这里）⇒ 编辑面板立刻"无主"。
            # 只 setRowCount(0) 是不可靠的：本来就没选中行时它**不发** selectionChanged，
            # 面板就会保留上一个标签页的范围文本（2026-11-02 用户报的"已锁定标签页里
            # 出现第二个标签页的 2-31"）。所以这里显式清一刀。
            self._clear_edit_panel()
            self._sync_edit_enabled(False)
            # 集合索引必须在填行**之前**建好：`_fill_table_row` 靠它判断"这一行是不是集合首行"
            self._refresh_bundle_index()
            for job in self._get_current_jobs():
                self._add_table_row(job)
            self._update_total_cost()
            # 重建后立刻同步「此刻能不能拖动排序」（冻结/在飞/排队/云端单会变）
            self._sync_reorder_enabled()
        finally:
            self._order_dbg_suppress = max(
                0, int(getattr(self, "_order_dbg_suppress", 1) or 1) - 1)
            try:
                self._order_dbg_table_sig = (str(self._current_tab or ""),
                                             tuple(self._get_current_jobs() or ()))
            except Exception:
                self._order_dbg_table_sig = None
            self._order_dbg_note_selection()
        self._order_dbg_table_changed(_prev_order)

    def _add_table_row(self, job: _GUI.PrintJob):
        """添加一行到表格。"""
        row = self._table.rowCount()
        self._table.insertRow(row)
        self._fill_table_row(row, job)

    @staticmethod
    def _detect_blank_tail(pdf_path: str) -> int:
        """末尾连续空白页页数（0 = 没有 / 读不出来）。

        只对 PDF 生效、只往回扫末尾几页（见 pdf_printer.detect_trailing_blank_pages），
        任何异常一律 0 —— 检测不可用绝不能妨碍加文件/打印（fail-open）。
        """
        if not pdf_path or not str(pdf_path).lower().endswith(".pdf"):
            return 0
        try:
            if not os.path.isfile(pdf_path):
                return 0
            return int(_GUI.detect_trailing_blank_pages(pdf_path) or 0)
        except Exception:
            return 0

    # ── 云端顾客勾的每文件选项：**后置落地**（2026-11-09 现场）──────────────────
    # 根因：Word 文件落地时还没有 PDF ⇒ `page_count` 与 `blank_tail` 都是 0，
    # `_add_cloud_task_to_new_tab` 的两段条件（页数 >1 才排空白页、页数 >0 才校封面页）
    # 一律不成立，顾客的要求被**静默丢掉** —— 勾了「排除末尾空白页」，Word 文件照样把
    # 末尾空白页打出来（用户就是这么报的）。所以请求要记在 job 上，等转换完成
    # （`_on_convert_finished` 拿到真实 PDF）再由 `_apply_cloud_file_options` 落地一次。
    # PDF 上传 / 命中缓存的落地那一刻就已处理完，这两个方法里的 guard 保证幂等。
    def _cloud_exclude_blank_tail(self, job, total_pages: int = 0) -> int:
        """把顾客勾的「排除末尾空白页」落到 page_range，返回排掉页数。

        排除**只落到 page_range 上**（`split_tail_blank`），不新建"要少打几页"的第二口径：
        有效页数/计费/单页硬闸门/手动双面配对都只认 `_count_pages_in_range`。
        已排过（blank_undo_range 非 None）或页数/空白页还不知道时不动作（幂等）。
        """
        if not bool(getattr(job, "blank_tail_exclude", False)):
            return 0
        if getattr(job, "blank_undo_range", None) is not None:
            return 0
        total = int(total_pages or getattr(job, "page_count", 0) or 0)
        tail = int(getattr(job, "blank_tail", 0) or 0)
        if total <= 1 or tail <= 0:
            return 0
        orig = getattr(job, "page_range", "") or ""
        new_range, cut = _GUI.split_tail_blank(orig, total, tail)
        if cut <= 0:
            return 0
        job.blank_undo_range = orig
        job.page_range = new_range
        _label = getattr(job, "order_number", "") or ("#" + str(getattr(job, "task_id", 0) or 0))
        self._log(f"✂ 云端订单 {_label}：按顾客要求排除末尾 {cut} 页空白页"
                  f"（{orig or '全部'} → {new_range or '全部'}）")
        # 空白页判定只有本机有（PyMuPDF），后端据此重算价格 —— 排掉的空白页不收钱。
        if self._cloud_client and int(getattr(job, "task_id", 0) or 0) > 0:
            try:
                self._cloud_client.report_page_range_truncated(
                    job.task_id, orig or "", new_range or "", total)
            except Exception as e:
                _GUI.logger.warning(f"回报 page_range_truncated 失败 (task={job.task_id}): {e}")
        return cut

    def _cloud_apply_simplex(self, job) -> str:
        """把顾客填的「封面单独打印」校验后落到 job，返回打回原因（"" = 通过 / 待定）。

        判据与话术同 `check_simplex_pages`（与后端逐字一致）。页数未知（Office 还没转换）
        返回 "" 且保留 `simplex_request`，等转换完成再校验；单面订单里该项无意义，直接丢弃。
        """
        raw = (getattr(job, "simplex_request", "") or "").strip()
        if not raw:
            return ""
        if int(getattr(job, "task_id", 0) or 0) <= 0:
            job.simplex_request = ""
            return ""
        if (getattr(job, "duplex", "on") or "on") != "on":
            job.simplex_request = ""
            return ""
        total = int(getattr(job, "page_count", 0) or 0)
        if total <= 0:
            return ""
        norm, issue = _GUI.check_simplex_pages(getattr(job, "page_range", "") or "", total, raw)
        if issue:
            return issue
        job.simplex_enabled = bool(norm)
        job.simplex_pages = norm
        job.simplex_request = ""
        if norm:
            _label = getattr(job, "order_number", "") or ("#" + str(getattr(job, "task_id", 0) or 0))
            self._log(f"🖨 云端订单 {_label}：已按顾客要求把第 {norm} 页改为单面打印")
        return ""

    def _apply_cloud_file_options(self, job) -> bool:
        """落地/转换完成后处理顾客的两个每文件开关，返回 False = 已打回（调用方别再动该行）。

        唯一后置落地点：`_add_cloud_task_to_new_tab`（页数已知时）与 `_on_convert_finished`
        （页数刚回来时）都调它 —— 后者正是原先漏掉的那一步。
        """
        if job is None or int(getattr(job, "task_id", 0) or 0) <= 0:
            return True
        ext = os.path.splitext(getattr(job, "file_path", "") or "")[1].lower()
        if ext in self.IMAGE_EXTS:
            # 图片单页渲染，两项都无意义（与落地时同一判据）
            job.blank_tail_exclude = False
            job.simplex_request = ""
            return True
        self._cloud_exclude_blank_tail(job)
        issue = self._cloud_apply_simplex(job)
        if issue:
            self._reject_cloud_job(job, issue)
            return False
        return True

    def _cloud_reject_task(self, task_id: int, order_number: str, reason: str) -> None:
        """云端任务打回：留痕 + 报失败 + 拒单（话术与落地路径同一套）。"""
        self._log(f"⛔ 云端订单 {order_number or ('#' + str(task_id))} 打回：{reason}")
        if self._cloud_client:
            try:
                self._cloud_client.report_fail(task_id, reason)
                self._cloud_client.reject_task(task_id)
            except Exception as e:
                _GUI.logger.warning(f"打回上报失败 (task={task_id}): {e}")

    def _reject_cloud_job(self, job, reason: str) -> None:
        """转换完成后才发现顾客配置不合格 ⇒ 打回并**从本页撤下该文件**。

        绝不能让错配置出纸（顾客以为封面单面、实际配在双面里），也不能像落地时那样
        "一行都不建"——文件已经进了标签页，只能撤下来（同页其它文件不受影响）。
        """
        self._cloud_reject_task(int(getattr(job, "task_id", 0) or 0),
                               getattr(job, "order_number", "") or "", reason)
        for key, tab in list(self._config.tabs.items()):
            keep = [j for j in tab.jobs if j is not job]
            if len(keep) == len(tab.jobs):
                continue
            tab.jobs = keep
            self._save_config()
            if key == self._current_tab:
                self._rebuild_table()
            self._refresh_tab_display()
            try:
                self._cleanup_orphan_pdf_cache([job])
            except Exception:
                pass
            self._log(f"  → 已从标签页 {key} 撤下该文件（同页其它文件不受影响）")
            return

    def _set_blank_tail_excluded(self, rows, exclude: bool) -> int:
        """把选中的行「排除 / 恢复」末尾空白页，返回实际改动的行数。

        排除**落到 page_range 上**（printer_config.split_tail_blank），不新增"要少打几页"
        这种第二口径：有效页数、计费、单页硬闸门、手动双面配对全都只认 page_range ⇒
        「2 页（1 页内容 + 1 页空白）」排完自动变成「单面 1 页」，不会再多走一张空白纸。
        """
        if self._is_current_tab_frozen():
            return 0
        jobs = self._get_current_jobs()
        touched: list[int] = []
        for r in rows:
            if not (0 <= r < len(jobs)) or r >= self._table.rowCount():
                continue
            job = jobs[r]
            tail = int(getattr(job, "blank_tail", 0) or 0)
            if tail <= 0:
                continue
            if exclude:
                if getattr(job, "blank_undo_range", None) is not None:
                    continue
                new_range, dropped = _GUI.split_tail_blank(
                    getattr(job, "page_range", "") or "", int(job.page_count or 0), tail)
                if dropped <= 0:
                    continue
                job.blank_undo_range = getattr(job, "page_range", "") or ""
                job.page_range = new_range
                # 操作员显式要排 ⇒ 之前的手动否决作废（重新转换时按默认自动排），
                # 免得"恢复过一次"永久焊死默认开关。
                job.blank_tail_optout = False
            else:
                if getattr(job, "blank_undo_range", None) is None:
                    continue
                job.page_range = job.blank_undo_range or ""
                job.blank_undo_range = None
                # 人工恢复 = 否决顾客的「排除末尾空白页」：清掉请求位，否则换引擎重转
                # 又会被 `_apply_cloud_file_options` 自动排一次，操作员改了等于白改。
                job.blank_tail_exclude = False
                # 同时也是否决了「默认排除末尾空白页」（2026-11-13 默认开启）：
                # 记下来，之后转换完成/缓存命中都不再自动排（_auto_exclude_blank_tail）。
                job.blank_tail_optout = True
            touched.append(r)

        if not touched:
            return 0

        self._save_config()
        for r in touched:
            self._fill_table_row(r, jobs[r])      # 只重画改动行：保住选区
        self._update_total_cost()
        # 面板里的「页码范围」必须跟着变：否则控件还显示旧值，操作员接着改别的参数时
        # 会被 `_auto_apply_edit` 把旧范围**写回去**（等于撤销了刚才的排除）。
        self._on_table_selection()
        if any(int(getattr(jobs[r], "task_id", 0) or 0) > 0 for r in touched):
            self._log("⚠ 云端订单：金额由后端结算，本次排除只影响出纸、不改已定价格")
        self._log(("⚠ 已排除末尾空白页：" if exclude else "↩ 已恢复末尾空白页：")
                  + f"{len(touched)} 个文件（页数/费用已重算）")
        return len(touched)

    def _on_blank_tail_toggled(self, checked: bool):
        """「排除末尾空白页」勾选框 → 作用于整片选区（与其它面板控件同一口径）。"""
        rows = sorted(set(idx.row() for idx in self._table.selectedIndexes()))
        if not rows:
            return
        if self._set_blank_tail_excluded(rows, bool(checked)) == 0:
            # 一个都没改（选区里没有可排的空白页 / 已经排过 / 标签页冻结）⇒ 勾选态回滚到事实
            self._on_table_selection()

    def _auto_exclude_blank_tail(self, job) -> int:
        """按「默认排除末尾空白页」把一份**本地**文件真正排掉末尾空白页，返回排掉页数。

        三个入口调它：加文件（PDF 当场知道页数）、转换完成（Office 到这里才有真实 PDF）、
        缓存命中（同样是有 PDF 的入口）。云端单不在这里处理 —— 顾客的请求位由
        `_apply_cloud_file_options` 落地；两者互不覆盖（云端只看 blank_tail_exclude）。

        为什么不再像旧代码那样只写 `blank_tail=1`：那会把"检测到的空白页数"伪造成 1，
        既不真排除，又让行内「排除末尾空白页（1 页）」可点 ⇒ 误删真实末页。排除必须落到
        page_range（有效页数/计费/单页闸门的唯一口径），检测结果仍留在 blank_tail 里显示。

        操作员手动「↩ 恢复」过的单（blank_tail_optout=True）绝不再自动排 —— 否则重转一次
        又把末尾空白页排掉，操作员的否决等于白做。
        """
        if job is None:
            return 0
        if int(getattr(job, "task_id", 0) or 0) > 0:
            return 0                       # 云端单：顾客请求位负责，别抢
        if int(getattr(job, "page_count", 0) or 0) <= 0:
            return 0
        if bool(getattr(job, "blank_tail_optout", False)):
            return 0
        if getattr(job, "blank_undo_range", None) is not None:
            return 0
        try:
            enabled = bool(self._config.task_options().get("blank_tail"))
        except Exception:
            _GUI.logger.debug("读取默认任务参数失败（跳过自动排除空白页）", exc_info=True)
            return 0
        if not enabled:
            return 0
        total = int(getattr(job, "page_count", 0) or 0)
        tail = int(getattr(job, "blank_tail", 0) or 0)
        if total <= 1 or tail <= 0:
            return 0
        orig = getattr(job, "page_range", "") or ""
        new_range, cut = _GUI.split_tail_blank(orig, total, tail)
        if cut <= 0:
            return 0
        job.blank_undo_range = orig
        job.page_range = new_range
        _name = (getattr(job, "display_name", "")
                 or os.path.basename(getattr(job, "file_path", "") or ""))
        self._log(f"✂ 已按默认排除末尾 {cut} 页空白页：{_name}"
                  f"（{orig or '全部'} → {new_range or '全部'}）")
        return cut

    @staticmethod
    def _pages_effective(job) -> tuple:
        """(有效打印页数, 文件整份页数)；页数未知 = (0, 0)。

        有效页数按**页码范围**折算，算的是 `printer_config._count_pages_in_range` ——
        与计费、单页硬闸门、后端 `_file_range_stats` 同一份算法（本项目只允许一处口径）。
        范围为空/非法时退回整份。"""
        total = int(getattr(job, "page_count", 0) or 0)
        if total <= 0:
            return 0, 0
        try:
            eff = int(_GUI._count_pages_in_range(getattr(job, "page_range", "") or "", total))
        except (TypeError, ValueError):
            eff = total
        if eff <= 0:
            eff = total
        return eff, total

    def _pages_cell_text(self, job) -> str:
        """「页数」列文案 = **有效打印页数**；与整份页数不同时括号注明（口径同结算页「1页 (共2页)」）。

        为什么不是整份页数：2026-10-27 现场把页码范围改成 1、费用已按 1 张算（¥0.30），
        表格却仍写着 2 ⇒ 被判成「页码范围没生效、卡住了」。整份页数照样看得见（选范围要看它），
        只是不再冒充「这次要打几页」。"""
        eff, total = self._pages_effective(job)
        _dirty = bool(getattr(job, "render_dirty", False))
        _pend = " ⟳" if _dirty else ""
        if total <= 0:
            return "?" + _pend
        tail = int(getattr(job, "blank_tail", 0) or 0)
        mark = "" if tail <= 0 else (" ⚠" if getattr(job, "blank_undo_range", None) is None
                                     else " ⚠已排")
        if getattr(job, "simplex_enabled", False) and (getattr(job, "simplex_pages", "") or "").strip():
            mark += " ·封面单面"
        _nup = _GUI.normalize_pages_per_sheet(getattr(job, "pages_per_sheet", 1))
        if _nup > 1 and _GUI.nup_layout.nup_applies(getattr(job, "file_path", "") or ""):
            mark += f" ·{_nup}合1"
        if eff == total:
            return str(total) + mark + _pend
        return f"{eff} (共 {total} 页)" + mark + _pend

    def _pages_cell_tip(self, job) -> str:
        """「页数」格悬停说明：文件共几页 · 页码范围 · 实际打印几页。"""
        eff, total = self._pages_effective(job)
        _dirty_tip = ("\n⟳ 版式已改，还没重新导出：点「表格版式 / 演示文稿版式」面板里的「⟳ 应用并重新转换」，"
                      "或直接开始打印（打印前会自动按新参数重导一次）。")
        if bool(getattr(job, "render_dirty", False)):
            _dirty_part = _dirty_tip
        else:
            _dirty_part = ""
        if total <= 0:
            return "页数未知（转换/分析完成后自动补上）" + _dirty_part
        rng = (getattr(job, "page_range", "") or "").strip()
        base = (f"文件共 {total} 页" + (f"（页码范围 {rng}）" if rng else "")
                if eff == total else
                f"文件共 {total} 页 · 页码范围 {rng}（实际打印 {eff} 页）")
        tail = int(getattr(job, "blank_tail", 0) or 0)
        if getattr(job, "simplex_enabled", False) and (getattr(job, "simplex_pages", "") or "").strip():
            base += (f"\n封面单独打印：第 {job.simplex_pages} 页各占一张纸、背面留空"
                     f"（其余页两页一张纸，一次翻纸打两趟）。")
        if tail <= 0:
            return base + _dirty_part
        if getattr(job, "blank_undo_range", None) is not None:
            return base + f"\n⚠ 末尾有 {tail} 页空白：已排除（不收那一页的钱）。" \
                          f"取消勾选「排除末尾空白页」可恢复。" + _dirty_part
        return base + f"\n⚠ 末尾有 {tail} 页空白（打出来就是白纸）。" \
                      f"勾选「排除末尾空白页」可排掉并重算价格。" + _dirty_part


    def _set_pages_cell(self, row: int, job) -> None:
        """只重写「页数」一格（页数后补 / 缓存命中时用；别整行重画，会丢选区）。"""
        item = self._table.item(row, self.COL_PAGES)
        if item is None:
            return
        item.setText(self._pages_cell_text(job))
        item.setToolTip(self._pages_cell_tip(job))

    def _duplex_cell_text(self, job) -> tuple[str, str]:
        """「单/双面」列的文案与 tooltip —— 表格行与局部刷新共用的**唯一真相**。

        生效口径与打印线程的 `PrintWorker._effective_duplex` 同一套规则：有效页数 == 1
        ⇒ 单页硬闸门按单面打。2026-11-01 现场：「它明明是单张的，但是它显示的单双面配置
        却是双面短边翻转」—— 1 页的横向 PDF 建 job 时按方向自动选了 short-edge，表格照抄
        `job.duplex` 就显示「双面(短边)」，可实际会按单面打。

        2026-12-01（Phase 0.4）：页数还不知道时**不画「双面」** —— 先显示「检测中」，
        等页数一到（`_on_convert_finished` 写回 page_count 后调 `_set_duplex_cell`）
        再按生效值刷新。否则 1 页文件会在转换完之前一直写着「双面(长边)」，看着就像要翻面。
        """
        _ext = os.path.splitext(str(getattr(job, "file_path", "") or ""))[1].lower()
        if _ext in self.IMAGE_EXTS:
            return "—", ""
        _asked_on = (getattr(job, "duplex", "off") or "off") == "on"
        if int(getattr(job, "page_count", 0) or 0) <= 0:
            return ("检测中",
                    "页数统计完成后确定；只有 1 页时会自动按单面打印（不会翻面）")
        # 与右侧面板「单/双面」的灰化判据同源：都走 _job_is_single_page（同一份
        # _count_pages_in_range 口径）—— 面板灰着、表格写「单面」，两边不许各算一套。
        if self._job_is_single_page(job):
            if _asked_on:
                return ("单面",
                        "这一份按单面打印（不是双面）。\n"
                        "有效页数只有 1 页：一张纸的正反两面凑不出一对，双面请求\n"
                        "会让驱动先吐一张空白纸，所以打印线程一律降成单面。\n"
                        "价格也按「1 张单面」算。多页文件才会真的双面。")
            return "单面", ""
        if _asked_on:
            _dm = "长边" if (getattr(job, "duplex_mode", "") or "") != "short-edge" else "短边"
            return f"双面({_dm})", ""
        return "单面", ""

    def _set_duplex_cell(self, row: int, job) -> None:
        """只重写「单/双面」一格（页数一到就按生效值刷新；整行重画会丢选区）。"""
        item = self._table.item(row, self.COL_DUPLEX)
        if item is None:
            return
        _text, _tip = self._duplex_cell_text(job)
        item.setText(_text)
        item.setToolTip(_tip)

    def _fill_table_row(self, row: int, job: _GUI.PrintJob):
        """按 job 的当前值重写第 row 行的全部单元格（新建行与「参数改完就地重画」共用）。

        ⚠ 编辑面板改参数后**必须**走这里。原先只调 `_recalc_row_cost()`（只重画「费用」列），
        于是「份数」那一格停在旧值 —— 面板写着 2 份、表格里还写着 1 份，操作员会以为自己
        没点到（2026-10 现场截图报的 bug：2 个文件都被改成 2 份，费用列已按 ×2 算，份数列仍是 1）。
        """
        ext = os.path.splitext(job.file_path)[1].lower()
        image_exts = self.IMAGE_EXTS
        is_image = ext in image_exts

        display = job.display_name or os.path.basename(job.file_path)
        name_item = QTableWidgetItem(display)
        name_item.setData(Qt.UserRole, job.file_path)  # 存储完整路径
        _tip = job.file_path
        _src = getattr(job, 'source_path', '')
        if _src and _src != job.file_path:
            # 列表任务用的是暂存副本（原件删掉/移动也不影响打印）→ 提示里给原件路径
            _tip = f"{_src}\n（打印使用暂存副本，原件删除/移动不影响打印）"
        name_item.setToolTip(_tip)
        # 三类"缺"都先过 _font_name_list：与详情窗/闸门同一口径（2026-12-03 起它会丢掉
        # 「整串不可见字符」的垃圾名，否则行上 ⚠️ 还在、详情窗却说 0 个文件有提示）。
        _miss = _GUI._font_name_list(getattr(job, "missing_fonts", []))        # 本机没装：装上就能救
        _ne = _GUI._font_name_list(getattr(job, "nonembedded_fonts", []))      # 文件没嵌入：装字体救不了
        _bad = _GUI._font_name_list(getattr(job, "bad_font_names", []))        # 名字写坏了：装这个名字也救不了
        try:
            _ne_all_ok = bool(_ne) and not _miss and not _bad and all(
                _GUI.font_check.is_installed(str(n)) for n in _ne if str(n).strip())
        except Exception:
            _ne_all_ok = False
        if _ne_all_ok:
            # 2026-11-18 现场：用户装好 SimSun 后，这一行还是黄的 ⚠️ —— 看着就像「装了没生效」。
            # 文件里没带字形、可本机字体都在 ⇒ 打印时用系统字形，纸面与原件一致，没有要修的东西：
            # 文件名照常显示（不加标记，免得又像"缺字体"），说明只留在 tooltip 里。
            name_item.setText(display)
            name_item.setToolTip(_tip + "\n\n" + "\n\n".join(self._font_tip_blocks(job)))
        elif _miss or _ne or _bad:
            # 只提示、不拦：真正的拦截放在打印前（_font_gate 弹一次确认）—— 行上标黄是为了
            # 让操作员在点「开始打印」之前就看见，而不是打完才发现字形不对。
            # 这里**不读文件**（每行都查会拖慢整表重画）：结论全部来自后台线程回写的字段。
            # 文案见 _font_tip_blocks：三类"缺"分段写，各自说清「怎么办」。
            # 2026-11-25：_bad（`黑体;黑体` 这种写坏的名字）也要标黄 —— 转换前虽会修副本，
            # 但源文件仍是坏的、别处打开会回落默认字体，操作员得在开打前知道。
            name_item.setText(f"⚠️ {display}")
            name_item.setToolTip(_tip + "\n\n" + "\n\n".join(self._font_tip_blocks(job)))
            _bg, _fg = self._font_theme_colors()
            name_item.setBackground(_bg)
            name_item.setForeground(_fg)
        # ── 集合（捆绑）标记（2026-12-01 Phase 2）──
        # 不靠底纹（底纹会被选中色盖掉，而且和"缺字体"的黄色底撞车）：首行加 🧷 + 加粗，
        # 成员行用全角空格微缩进，左侧再挂一条 3px 色条图标（深浅主题各一色）。
        _bid = self._bundle_bid(job)
        if _bid:
            _grp = list(self._bundle_groups.get(_bid) or [])
            if len(_grp) >= _GUI.tab_bundles.MIN_MEMBERS:
                _base = name_item.text()
                _is_head = _grp[0] == id(job)
                name_item.setText(("🧷 " + _base) if _is_head else ("\u3000\u3000" + _base))
                try:
                    name_item.setIcon(self._bundle_marker_icon(_bid))
                except Exception:
                    pass
                if _is_head:
                    _f = name_item.font()
                    _f.setBold(True)
                    name_item.setFont(_f)
                name_item.setToolTip(name_item.toolTip()
                                     + self._bundle_tip(self._get_current_jobs(), _bid))
        self._table.setItem(row, self.COL_FILE, name_item)

        copies_item = QTableWidgetItem(str(job.copies))
        copies_item.setTextAlignment(Qt.AlignCenter)
        self._table.setItem(row, self.COL_COPIES, copies_item)

        # 单/双面：一律显示**生效值**，不是请求值。文案与 tooltip 的**唯一真相**在
        # `_duplex_cell_text()`（2026-12-01 计划 Phase 0.4 抽出来的）—— 表格行、转换完成后的
        # 局部刷新都走它，别在这里再写一套。
        duplex_text, duplex_tip = self._duplex_cell_text(job)
        duplex_item = QTableWidgetItem(duplex_text)
        duplex_item.setTextAlignment(Qt.AlignCenter)
        if duplex_tip:
            duplex_item.setToolTip(duplex_tip)
        self._table.setItem(row, self.COL_DUPLEX, duplex_item)

        # 图片：页码范围无意义
        if is_image:
            range_text = "—"
        else:
            range_text = job.page_range or "全部"
        range_item = QTableWidgetItem(range_text)
        range_item.setTextAlignment(Qt.AlignCenter)
        self._table.setItem(row, self.COL_RANGE, range_item)

        # 页数 = 有效打印页数（按页码范围折算）；整份页数不同时括号注明，见 _pages_cell_text
        pages_item = QTableWidgetItem(self._pages_cell_text(job))
        pages_item.setTextAlignment(Qt.AlignCenter)
        pages_item.setToolTip(self._pages_cell_tip(job))
        self._table.setItem(row, self.COL_PAGES, pages_item)

        # 方向
        # 图片：面板「图片方向」显式选了横/竖就以它为准 —— 那一档是**请求**方向，
        #   转换完成后 job.orientation 才跟上（重转要几百毫秒）。只读 job.orientation 的话，
        #   改完方向的那一瞬间列表还写着旧方向，用户以为没生效（2026-11-06 现场）。
        #   未显式指定（auto）时仍按转换结果（EXIF 修正后的宽高比）显示。
        ori_map = {"portrait": "竖", "landscape": "横", "mixed": "混"}
        _ori = job.orientation
        if is_image and (getattr(job, "image_orientation", "auto") or "auto") in ("landscape", "portrait"):
            _ori = job.image_orientation
        ori_text = ori_map.get(_ori, "")
        ori_item = QTableWidgetItem(ori_text)
        ori_item.setTextAlignment(Qt.AlignCenter)
        if is_image and _ori != job.orientation:
            ori_item.setToolTip("已按面板「图片方向」改为该方向，正在重新生成 PDF…")
        self._table.setItem(row, self.COL_ORIENT, ori_item)

        # 打印引擎（Word 文档、演示文稿、Markdown 均显示所选引擎；其余格式显示 "—"）
        is_word_file = ext in (".doc", ".docx", ".wps", ".rtf")
        is_ppt_file = ext in (".ppt", ".pptx", ".dps")
        is_md_file = ext in (".md", ".markdown")
        if is_word_file:
            eng_labels = {"word": "Word", "wps": "WPS", "libreoffice": "LibreOffice"}
            eng_text = eng_labels.get(job.engine, "Word")
            eng_tip = "Word: Microsoft Word | WPS: WPS Office | LibreOffice: 兜底"
        elif is_ppt_file:
            ppt_eng = self._resolve_engine(job)
            ppt_labels = {"powerpoint": "PowerPoint", "wps": "WPS 演示", "libreoffice": "LibreOffice"}
            eng_text = ppt_labels.get(ppt_eng, "PowerPoint")
            eng_tip = ("WPS 演示 / LibreOffice（.dps 为 WPS 演示格式，不支持 PowerPoint）"
                       if ext == ".dps"
                       else "PowerPoint: Microsoft PowerPoint | WPS 演示: WPS Office | LibreOffice: 兜底")
        elif is_md_file:
            md_eng = self._effective_md_engine(job)
            md_labels = {
                "auto": "自动",
                "wkhtmltopdf": "wkhtmltopdf",
                "browser": "浏览器",
                "pandoc": "Pandoc",
            }
            eng_text = md_labels.get(md_eng, md_eng)
            eng_tip = ("Markdown 渲染引擎：自动（有公式用浏览器）| wkhtmltopdf | "
                       "无头浏览器（Edge / Chrome）| Pandoc")
        else:
            eng_text = "—"
            eng_tip = "仅 Word 文档、演示文稿与 Markdown(.md) 支持选择转换引擎"
        eng_item = QTableWidgetItem(eng_text)
        eng_item.setTextAlignment(Qt.AlignCenter)
        eng_item.setToolTip(eng_tip)
        self._table.setItem(row, self.COL_ENGINE, eng_item)

        # 费用
        cost, formula = self._calc_job_cost(job)
        if cost > 0:
            cost_text = f"{formula}=¥{cost:.2f}"
        elif job.page_count <= 0:
            cost_text = "?"
        else:
            cost_text = "¥0.00"
        cost_item = QTableWidgetItem(cost_text)
        cost_item.setTextAlignment(Qt.AlignCenter)
        cost_item.setData(Qt.UserRole, cost)
        cost_item.setToolTip(cost_text)
        self._table.setItem(row, self.COL_COST, cost_item)

    def _calc_job_cost(self, job) -> tuple[float, str]:
        """按当前配置单价计算单个任务的费用与公式（统一透传颜色模式与多页合一）。"""
        nup = _GUI.normalize_pages_per_sheet(getattr(job, "pages_per_sheet", 1))
        if nup > 1 and not _GUI.nup_layout.nup_applies(getattr(job, "file_path", "") or ""):
            nup = 1
        return _GUI.calc_cost(
            job.page_count, job.copies, job.duplex,
            self._config.simplex_price, self._config.duplex_price,
            job.page_range, _GUI.job_simplex_pages(job),
            color_mode=getattr(job, "color_mode", _GUI.COLOR_MODE_DEFAULT),
            color_simplex_price=getattr(self._config, "color_simplex_price", 0.4),
            color_duplex_price=getattr(self._config, "color_duplex_price", 0.6),
            pages_per_sheet=nup,
        )

    def _recalc_row_cost(self, row: int):
        """重新计算指定行的费用。"""
        name_item = self._table.item(row, self.COL_FILE)
        if not name_item:
            return
        jobs = self._get_current_jobs()
        if row >= len(jobs):
            return
        job = jobs[row]
        cost, formula = self._calc_job_cost(job)
        if cost > 0:
            cost_text = f"{formula}=¥{cost:.2f}"
        elif job.page_count <= 0:
            cost_text = "?"
        else:
            cost_text = "¥0.00"
        cost_item = self._table.item(row, self.COL_COST)
        if cost_item:
            cost_item.setText(cost_text)
            cost_item.setData(Qt.UserRole, cost)
            cost_item.setToolTip(cost_text)
        self._update_total_cost()

    def _job_blank_entry(self, job):
        """一个任务 → `blank_split.FileEntry`（页数未知 ⇒ None）。

        口径只此一份：列表底部的空白页率常显、「单面文件优先打印」按钮、worker 里的
        真判定（`_blank_split_entry` 走 PDF 实页数）都用同一套摊纸规则。
        """
        n_pages = int(getattr(job, "page_count", 0) or 0)
        if n_pages <= 0:
            return None
        try:
            sel = [i + 1 for i in _GUI.pdf_printer._parse_page_range(
                str(job.page_range or ""), n_pages)]
        except Exception:
            sel = list(range(1, n_pages + 1))
        if not sel:
            return None
        dup = (str(job.duplex or "off") == "on") and len(sel) > 1
        sx = []
        if dup:
            try:
                # 「封面单独打印」的页各占一张纸、背面必然空白 ⇒ 必须从双面配对里摘出来，
                # 否则摊纸按整份双面算（31 页里 2 页单面会少算一张纸，空白面也跟着少记）。
                # 解析复用 printer_config.simplex_page_set（与 _job_simplex_pages / 页序同一口径）。
                if getattr(job, "simplex_enabled", False):
                    sx = sorted(_GUI.simplex_page_set(str(job.page_range or ""), n_pages,
                                                 getattr(job, "simplex_pages", "") or "")
                                & set(sel))
            except Exception:
                sx = []
            if sx and set(sel) <= set(sx):
                dup = False  # 整份都设成单面页 ⇒ 一张背面都不打
        return _GUI.blank_split.FileEntry(
            label=job.display_name or os.path.basename(str(job.file_path or "")),
            pages=tuple(sel),
            duplex=dup,
            simplex_pages=tuple(sx) if dup else (),
            copies=max(1, int(getattr(job, "copies", 1) or 1)),
            block_id=str(getattr(job, "bundle_id", "") or ""),
        )

    def _blank_rate_stat(self, jobs):
        """按当前列表估「空白页率」（不读盘：只用页数 + 页码范围 + 单双面参数）。

        与 worker 里的真判定同一口径（`blank_split.summarize`），只是不探测尾部空白页、
        不读 PDF 实际页数 —— 列表里的「页数」列就是它用的那个数，两边一致。
        页数还不知道的文件跳过（它还没参与打印，先算进去只会得出假比例）。
        """
        entries = []
        for job in jobs or []:
            entry = self._job_blank_entry(job)
            if entry is not None:
                entries.append(entry)
        if not entries:
            return None
        try:
            return _GUI.blank_split.summarize(entries)
        except Exception:
            _GUI.logger.debug("空白页率估算失败", exc_info=True)
            return None

    def _update_blank_rate(self, jobs=None):
        """刷新底部「空白页率 N%（X 张里 Y 张背面空）」常显（没有空白面就整块隐藏）。"""
        label = getattr(self, "_blank_rate_label", None)
        if label is None:
            return
        try:
            if jobs is None:
                jobs = self._get_current_jobs()
            stat = self._blank_rate_stat(jobs)
        except Exception:
            stat = None
        if stat is None or stat.sheets <= 0 or stat.blanks <= 0:
            label.setText("")
            label.setVisible(False)
            return
        try:
            auto = bool(getattr(self._printer_profile(), "auto_duplex", False))
            th = float(self._config.blank_split_threshold(auto))
            mb = int(self._config.blank_split_min_blanks_value())
        except Exception:
            auto, th = False, _GUI.blank_split.THRESHOLD_MANUAL
            mb = int(_GUI.blank_split.THRESHOLD_BLANKS)
        pct = float(stat.percent)
        # 与 worker 判定同一个入口（比例达标 **或** 空白张数达标）
        # （2026-12-31 用户补充绝对张数阈值：268 张里 60 张背面空 = 22% 也要建议拆）
        suggest = bool(_GUI.blank_split.should_split(stat, th, mb))
        text = "空白页率 %.0f%%（%d 张里 %d 张背面空）" % (pct, stat.sheets, stat.blanks)
        if suggest:
            text = "⚠ " + text + " · 建议拆单"
        label.setText(text)
        cond = "%s ≥%.0f%%" % ("自动双面机型" if auto else "人工翻纸机型", th * 100.0)
        if mb > 0:
            cond += " 或 空白页 ≥%d 张" % mb
        label.setToolTip(
            "按当前列表估算：一共要出 %d 张纸，其中 %d 张只有一面有内容（背面空白）。\n"
                                      "拆单条件：%s（「选项 → 设置… → 空白页率拆单」可改）。\n"
            "%s"
            % (stat.sheets, stat.blanks, cond,
               # 自动双面机型没有"翻纸"这回事（2026-12-01 Phase 3）：它的收益是"单面那叠先
               # 出来、先取走"，所以提示改成推荐按钮，而不是"点开始打印会先问"。
               ("已达拆单条件：建议点下面的「单面文件优先打印」—— 把单面文件排到最前、"
                "捆成一块，打完先取走。" if auto else
                "已达拆单条件：点「开始打印」会先问要不要拆成两次打。")
               if suggest else "没到拆单条件：默认一次打完；不想拆可以在那个选项里把阈值调高。"))
        label.setVisible(True)

    def _on_simplex_first(self) -> bool:
        """「单面文件优先打印」：把整份单面的文件排到最前，≥2 个时捆成一个集合。

        2026-12-01 Phase 3 用户口径：一单里单面文件多时，与其每次打印都靠拆单确认框，
        不如在列表里直接把它们挪到前面 —— 先出的是成品（背面不留空），操作员一眼就能
        取走，不用等双面那叠。

        判据与 `blank_split` **同源**（`_job_blank_entry` → `FileEntry.needs_back_side`）：
        · 页数未知的文件不算单面（不知道它要几张纸，硬挪到最前可能把双面件顶到后面）；
        · 集合里混着双面文件的，整块不动（不许为了"优先"把集合劈开）。
        """
        if self._is_current_tab_frozen():
            self._log("⚠ 标签页已固定（这一单正在打印），不能调整打印顺序")
            return False
        why = self._reorder_block_reason()
        if why:
            self._log(f"⚠ {why}")
            return False
        jobs = self._get_current_jobs()
        if len(jobs) < 2:
            self._log("ℹ 至少要有两个文件才谈得上「单面优先」")
            return False
        try:
            need_back = {}
            for job in jobs:
                entry = self._job_blank_entry(job)
                need_back[id(job)] = True if entry is None else bool(entry.needs_back_side)
        except Exception:
            _GUI.logger.debug("单面优先：判定失败", exc_info=True)
            self._log("⚠ 没能算出哪些文件是单面，这次没有调整")
            return False
        bid_of = {id(j): self._bundle_bid(j) for j in jobs}
        mixed = {}
        for job in jobs:
            bid = bid_of[id(job)]
            if bid:
                mixed[bid] = bool(mixed.get(bid)) or need_back[id(job)]
        simplex = [j for j in jobs
                   if not need_back[id(j)] and not (bid_of[id(j)] and mixed.get(bid_of[id(j)]))]
        if len(simplex) < _GUI.tab_bundles.MIN_MEMBERS:
            self._log("ℹ 这一单里能整份单面打印的文件不足 2 个，不用调整顺序")
            return False
        picked = {id(j) for j in simplex}
        rest = [j for j in jobs if id(j) not in picked]
        new_jobs = simplex + rest
        if [id(j) for j in new_jobs] == [id(j) for j in jobs]:
            # 顺序本来就对：只补"要不要捆起来"这一半（已捆在同一块就不动）
            _bids = {bid_of[id(j)] for j in simplex}
            if len(_bids) == 1 and "" not in _bids:
                self._log("ℹ 单面文件已经排在最前面，而且本来就是一块")
                return False
        before_bids = dict(bid_of)
        order_before = [id(j) for j in jobs]
        new_bid = _GUI.tab_bundles.new_id(
            _GUI.tab_bundles.colors_in_use(self._bundles, str(getattr(self, "_current_tab", "") or "")))
        for job in simplex:
            job.bundle_id = new_bid
        after_bids = {id(j): self._bundle_bid(j) for j in jobs}
        self._order_dbg(f"单面优先 选出单面文件 {len(simplex)}个（新集合 {new_bid}）："
                        + self._order_dbg_join(
                            [self._order_dbg_item(j, i) for i, j in enumerate(jobs)
                             if id(j) in picked]))
        # 顺序不单独记历史：否则一次点击压两条（order + bundle），Ctrl+Z 只能退一半。
        # 顺序快照并进下面那条集合历史，撤销时“顺序 + 集合”一起还原。
        changed_order = (self._apply_job_order(new_jobs, kind="order", before=None,
                                               record=False, source="单面优先") if
                         [id(j) for j in new_jobs] != [id(j) for j in jobs] else True)
        if changed_order:
            self._commit_bundle_change(
                new_jobs, "bundle", before_bids, after_bids,
                order_before=order_before,
                log_text=(f"🧷 已把 {len(simplex)} 个单面文件排到最前并捆成一个集合"
                          f"（Ctrl+Z 可撤销）"))
            self._update_blank_rate(new_jobs)
            return True
        self._log("⚠ 排序没有落地（列表已经变了），这次没有调整")
        return False

    def _print_estimate_stat(self, jobs):
        """按当前列表估「这一单要出几张纸 + 大概打多久」→ (张数, 秒数, 有无未知页, 趟数)。

        口径全部复用打印侧，不在 GUI 里另算一套：
          · 张数：`duplex_stack.estimate_jobs_sheets` —— 双面 n 页 ⌈n/2⌉ 张、单面 n 页 n 张、
            份数照乘；勾了「封面单独打印」的页按段重算（与攒批入叠/页序同一条算式）。
          · 趟数：本机要人工翻纸（`_uses_manual_duplex_job`）⇒ 整单两趟（第 1 趟正面、
            第 2 趟背面，两趟各走一遍纸）；否则一趟。
          · 秒数：`PrinterProfile.estimate_first_pass`（本机实测样本拟合的「启动 + 每张×张数」），
            两趟时 ×2 再加档案里的「人工翻页准备时间」（flip_ready_sec）。
        不读盘、不含首页封面与 Word→PDF 转换；页数未知的文件按 1 页兜底（与入叠口径一致，
        宁可低估），返回的第三项置 True 让 UI 标「≈」。
        """
        jobs = [j for j in (jobs or []) if j is not None]
        if not jobs:
            return None
        try:
            sheets, unknown = _GUI.duplex_stack.estimate_jobs_sheets(
                jobs,
                count_selected=_GUI._count_pages_in_range,
                simplex_of=self._job_simplex_pages,
                # pages_of 收的是「单个 job → 实际要打的页列表」，不是 selected_pages
                # 的 (range, total) 两参签名 —— 与攒批入叠 / 攒批列表那两处同一个 lambda，
                # 传错会让「封面单独打印」静默退回整份双面的粗算（31 页混排少算一张纸）。
                pages_of=lambda j: _GUI.selected_pages(getattr(j, "page_range", "") or "",
                                                  int(getattr(j, "page_count", 0) or 0)),
            )
        except Exception:
            _GUI.logger.debug("耗纸张数估算失败", exc_info=True)
            return None
        sheets = int(sheets or 0)
        if sheets <= 0:
            return None
        p = self._printer_profile()
        passes = 2 if any(self._uses_manual_duplex_job(j) for j in jobs) else 1
        try:
            seconds = float(p.estimate_first_pass(sheets)) * passes
            if passes == 2:
                seconds += max(0.0, float(getattr(p, "flip_ready_sec", 0.0) or 0.0))
        except Exception:
            _GUI.logger.debug("打印耗时估算失败", exc_info=True)
            return None
        return sheets, float(seconds), bool(unknown), int(passes)

    def _update_print_estimate(self, jobs=None):
        """刷新底部「耗纸：N张；预估时间：X分Y秒」常显（没有文件就整块隐藏）。"""
        label = getattr(self, "_print_estimate_label", None)
        if label is None:
            return
        try:
            if jobs is None:
                jobs = self._get_current_jobs()
            stat = self._print_estimate_stat(jobs)
        except Exception:
            stat = None
        if not stat:
            label.setText("")
            label.setVisible(False)
            return
        sheets, seconds, unknown, passes = stat
        label.setText("耗纸：%s%d张；预估时间：%s"
                      % ("≈" if unknown else "", sheets, _GUI._format_cn_duration(seconds)))
        try:
            p = self._printer_profile()
            a, b = p.speed_fit()
            manual_speed = bool(p.speed_is_manual)
            flip = max(0.0, float(getattr(p, "flip_ready_sec", 0.0) or 0.0))
            one_pass = float(p.estimate_first_pass(sheets))
        except Exception:
            a = b = 0.0
            manual_speed, flip, one_pass = False, 0.0, 0.0
        tip = ["这单一共要出 %d 张纸（含份数）：双面 2 页一张、单面每页一张，"
               "勾了「封面单独打印」的页按段重算。" % sheets]
        if passes == 2:
            tip.append("本机不支持自动双面 ⇒ 整单两趟：第 1 趟正面、第 2 趟背面，"
                       "两趟都要把纸走一遍。")
            tip.append("耗时 ≈ %s × 2 趟 + 翻页准备 %s ≈ %s。"
                       % (_GUI._format_cn_duration(one_pass), _GUI._format_cn_duration(flip),
                          _GUI._format_cn_duration(seconds)))
        else:
            tip.append("耗时 ≈ %s（一趟打完）。" % _GUI._format_cn_duration(seconds))
        tip.append("速度取自本机档案的实测样本：启动 ≈%.0f秒 + 每张 ≈%.1f秒%s。"
                   % (a, b, "（手动覆盖）" if manual_speed else ""))
        tip.append("不含首页封面、也不含 Word/Excel → PDF 的转换时间；"
                   "页数未知的文件按 1 页保守估。")
        if passes == 2 and self._stack_mode_on():
            tip.append("攒批模式下本单先只打第 1 趟，第 2 趟等整叠一起补 —— "
                       "上面两趟是这单自己打完的总时长。")
        label.setToolTip("\n".join(tip))
        label.setVisible(True)

    def _update_total_cost(self):
        """更新合计费用标签（含附加服务）。"""
        jobs = self._get_current_jobs()
        base_total = 0.0
        all_known = True
        for job in jobs:
            cost, _ = self._calc_job_cost(job)
            base_total += cost
            if job.page_count <= 0:
                all_known = False
        tab = self._config.tabs.get(self._current_tab)
        extra = tab.calc_extra_total(base_total, self._config) if tab else 0.0
        total = base_total + extra
        prefix = "≈ " if not all_known else ""
        self._total_label.setText(f"合计: {prefix}¥{total:.2f}")
        # 标签页无文件 / 页数尚未全部确定时不支持复制价格/明细（复制冷却期内保持禁用）。
        # 2026-12-20：有文件还在统计页数（或损坏件页数永远为 0）时合计带「≈」，复制会取号
        # 并落 reserved 预留单 —— 估算价不能当正式报价发出去，所以这里也按 all_known 灰掉；
        # 快捷键/助手入口另由 `_block_price_copy_if_unconfirmed` / `_price_copy_block_message` 兜底。
        _copy_ready = bool(jobs) and all_known
        if not _copy_ready:
            if self._copy_total_btn:
                self._copy_total_btn.setEnabled(False)
                self._copy_total_btn.setToolTip(
                    "页数统计完成后才能复制价格" if jobs else "")
            if self._copy_detail_btn:
                self._copy_detail_btn.setEnabled(False)
                self._copy_detail_btn.setToolTip(
                    "页数统计完成后才能复制计费明细" if jobs else "")
        elif not (self._copy_total_timer and self._copy_total_timer.isActive()):
            if self._copy_total_btn:
                self._copy_total_btn.setEnabled(True)
                self._copy_total_btn.setToolTip("复制合计金额（含订单号，快捷键 Ctrl+C）")
            if self._copy_detail_btn:
                self._copy_detail_btn.setEnabled(True)
                self._copy_detail_btn.setToolTip(
                    "复制计费明细（含订单号，快捷键 Ctrl+Shift+C）")
        # 底部「空白页率」常显跟着同一批 jobs 走（加删文件 / 改单双面 / 切标签页都会重算）
        self._update_blank_rate(jobs)
        # 「耗纸 / 预估打印时间」同理（同一批 jobs，同一个刷新点，别再各挂一套信号）
        self._update_print_estimate(jobs)

    def _reveal_in_explorer(self, path: str) -> bool:
        """在资源管理器里打开所在文件夹，**并把这个文件选中**（右键菜单「打开文件位置」）。

        旧实现是 `os.startfile(os.path.dirname(p))` —— 只开目录，文件还得自己在一屏几十个
        文件里找（2026-11-01 用户现场）。Explorer 的 `/select,` 能直接高亮定位。
        两个坑：① 必须把 `/select,"路径"` 拼成**一个**参数字符串交给 explorer，分开传会被
        当成两个目标（反而打开"文档"库）；② explorer.exe 找不到目标时会自己打开"此电脑"
        并返回成功，所以这里先自己校验文件存在。
        失败一律退回"只打开目录"（fail-open：这个菜单永远不该点了没反应）。
        """
        p = os.path.abspath(str(path or ""))
        if not p or not os.path.isfile(p):
            return False
        try:
            if os.name == "nt":
                subprocess.Popen(f'explorer /select,"{p}"')
                return True
        except Exception as e:
            _GUI.logger.debug(f"资源管理器 /select 失败，回退为打开目录: {e}")
        try:
            os.startfile(os.path.dirname(p))
            return True
        except Exception as e:
            _GUI.logger.debug(f"打开文件所在目录也失败（{p}）: {e}")
            return False

    def _job_user_path(self, row: int, default: str = "") -> str:
        """返回该行任务对应的「用户可见路径」：优先原件（source_path），否则列表使用的路径。
        列表任务用的是暂存副本，双击打开/打开文件位置都应指向用户自己那份文件。"""
        try:
            jobs = self._get_current_jobs()
            if 0 <= row < len(jobs):
                src = getattr(jobs[row], 'source_path', '') or ''
                if src and os.path.isfile(src):
                    return src
                return jobs[row].file_path or default
        except Exception:
            pass
        return default

    def _open_jobs_default(self, rows) -> tuple[int, list[str]]:
        """用系统默认程序打开这些行对应的文件（优先原件），返回 (成功数, 打不开的名字)。

        双击某一行、回车打开整片选区都走这里 —— 两处必须是**同一口径**（同一份原件路径、
        同样的失败兜底），否则会出现「双击能开、回车打不开」这种说不清的怪现象。
        只读操作：不看标签页是否已锁定，也不碰任何打印状态（双击本来就能开）。
        """
        jobs = self._get_current_jobs()
        opened, failed = 0, []
        for row in rows:
            if not (0 <= row < len(jobs)):
                continue
            name_item = self._table.item(row, self.COL_FILE)
            fallback = (name_item.data(Qt.UserRole) if name_item is not None else "") or ""
            path = self._job_user_path(row, fallback)
            label = os.path.basename(str(path or "")) or f"第 {row + 1} 行"
            if not path or not os.path.isfile(path):
                failed.append(label)
                continue
            try:
                os.startfile(path)
            except Exception as e:      # 没有关联程序 / 权限 / 文件被占用
                _GUI.logger.warning(f"用默认程序打开文件失败（{path}）: {e}")
                failed.append(label)
                continue
            opened += 1
        return opened, failed

    def _on_table_open_selected(self):
        """回车：用默认程序打开**选中的全部文件**（多选逐个打开），与双击同一口径。"""
        rows = self._selected_rows()
        if not rows:
            return
        opened, failed = self._open_jobs_default(rows)
        if opened > 1:
            self._log(f"📂 已用默认程序打开 {opened} 个文件")
        if failed:
            self._log("⚠ 有文件没能打开（找不到原文件，或系统没有关联的打开方式）："
                      + "、".join(failed[:5]) + ("…" if len(failed) > 5 else ""))

    def _on_table_double_click(self, row: int, col: int):
        """双击表格行 → 用默认程序打开文件（优先原件，而非暂存副本）。"""
        self._open_jobs_default([row])

    def _job_is_image(self, job) -> bool:
        """该任务是不是图片（图片单页、没有页码与双面的概念）。"""
        ext = os.path.splitext(getattr(job, 'file_path', '') or '')[1].lower()
        return ext in self.IMAGE_EXTS

    def _job_is_word(self, job) -> bool:
        """该任务是不是 Word 文档（.doc/.docx/.wps/.rtf —— 只有它们能选 PDF 转换引擎）。"""
        ext = os.path.splitext(getattr(job, 'file_path', '') or '')[1].lower()
        return ext in (".doc", ".docx", ".wps", ".rtf")

    def _job_is_markdown(self, job) -> bool:
        """该任务是不是 Markdown 文档（.md/.markdown —— 可选自动 / wkhtmltopdf / 浏览器 / Pandoc）。"""
        ext = os.path.splitext(getattr(job, 'file_path', '') or '')[1].lower()
        return ext in (".md", ".markdown")

    def _selection_jobs(self, jobs, rows) -> list:
        """选区内的任务对象（按行号升序，越界忽略）。"""
        return [jobs[r] for r in rows if 0 <= r < len(jobs)]

    def _job_physical_pages(self, job) -> int:
        """该任务折算页码范围与每版多页（N-up）后的实际版数；页数未知返回 0。"""
        eff = _GUI._count_pages_in_range(getattr(job, 'page_range', '') or "",
                                         getattr(job, 'page_count', 0) or 0)
        if eff <= 0:
            return 0
        nup = _GUI.normalize_pages_per_sheet(getattr(job, 'pages_per_sheet', 1))
        if nup > 1 and _GUI.nup_layout.nup_applies(getattr(job, 'file_path', '') or ''):
            return _GUI.nup_page_count(eff, nup)
        return eff

    def _job_is_single_page(self, job) -> bool:
        """该任务实际只打 1 版（整份 1 页、页码范围恰好 1 页，或 N-up 拼版后恰好 1 版）。

        页数未知（page_count=0 且没填范围）不算单页 —— 保持「未知就允许双面」的旧行为，
        交由打印侧按真实页数处理。"""
        eff = _GUI._count_pages_in_range(getattr(job, 'page_range', '') or "",
                                         getattr(job, 'page_count', 0) or 0)
        if eff <= 0:
            return False
        nup = _GUI.normalize_pages_per_sheet(getattr(job, 'pages_per_sheet', 1))
        if nup > 1 and _GUI.nup_layout.nup_applies(getattr(job, 'file_path', '') or ''):
            eff = _GUI.nup_page_count(eff, nup)
        return eff == 1

    def _job_nup_applies(self, job) -> bool:
        """该文件是否支持通用「每版多页」（PDF / Word 系 / 纯文本）。"""
        return _GUI.nup_layout.nup_applies(getattr(job, 'file_path', '') or '')

    def _sync_collate_availability(self, jobs=None, rows=None) -> bool:
        """「对照」下拉的动态显隐与可用性：仅在份数 > 1 且选区含多版文件时显示。"""
        lbl = getattr(self, "_label_collate", None)
        cb = getattr(self, "_edit_collate", None)
        if lbl is None or cb is None:
            return False
        if jobs is None:
            jobs = self._get_current_jobs()
        if rows is None:
            rows = self._selected_rows()
        sel = self._selection_jobs(jobs, rows)
        copies = int(self._edit_copies.value()) if hasattr(self, "_edit_copies") else 1
        # 多份且选区至少有一个文件不是单页/图片（物理版数 > 1 或页数未知）才需要对照
        has_multi_side = any(
            (not self._job_is_image(j)) and (self._job_physical_pages(j) != 1)
            for j in sel
        )
        show = bool(sel) and copies > 1 and has_multi_side
        frozen = self._is_current_tab_frozen()
        lbl.setVisible(show)
        cb.setVisible(show)
        lbl.setEnabled(show and not frozen)
        cb.setEnabled(show and not frozen)
        self._collate_usable = show
        return show and not frozen

    def _update_color_hint(self) -> None:
        """选中彩色模式且当前打印机为黑白机时给出友好提示（不拦下单/计费）。"""
        hint = getattr(self, "_edit_color_hint", None)
        cb = getattr(self, "_edit_color_mode", None)
        if hint is None or cb is None:
            return
        idx = int(cb.currentIndex())
        mode = _GUI.COLOR_MODE_VALUES[idx] if 0 <= idx < len(_GUI.COLOR_MODE_VALUES) else "grayscale"
        if not cb.isVisible() or mode != "color":
            hint.setText("")
            hint.setVisible(False)
            return
        pname = (getattr(self._config, "printer_name", "") or "").strip()
        supports = None
        try:
            prof = self._printer_profile()
            supports = getattr(prof, "supports_color", None)
        except Exception:
            supports = None
        if supports is None and pname:
            cache = getattr(self, "_printer_color_caps", None)
            if cache is None:
                cache = self._printer_color_caps = {}
            if pname not in cache:
                try:
                    cache[pname] = _GUI.probe_printer_color_support(pname)
                except Exception:
                    cache[pname] = None
            supports = cache.get(pname)
        if supports is False:
            hint.setText("当前打印机为黑白机：将按彩打计费，并自动以灰度平滑出纸")
            hint.setVisible(True)
        else:
            hint.setText("")
            hint.setVisible(False)

    def _selection_traits(self, jobs, rows) -> tuple:
        """整片选区的共用特征 → (是否多选, 是否含图片, 是否含单页文件)。

        编辑面板是「一片选区共用」的，所以可用性必须按**全部**选中行判定（任一行不适用即禁用）。
        只按选区第一行判会出两种错位（2026-10 现场报的 bug）：① 选区里有单页文件，
        「单/双面」「双面模式」却亮着 —— 单页文件双面无意义；② 多选时「页码范围」亮着 ——
        同一个范围对页数不同的文件根本没有共同含义（还会被批量写进每一个文件）。
        """
        sel = self._selection_jobs(jobs, rows)
        return (len(sel) > 1,
                any(self._job_is_image(j) for j in sel),
                any(self._job_is_single_page(j) for j in sel))

    def _sync_duplex_mode_availability(self, duplex_usable: bool | None = None) -> bool:
        """「双面模式」（长/短边翻转）的可用性与显隐：**只有真的选了双面**才显示并可用。

        单面打印时纸只有一面，翻转方式没有任何物理意义 —— 不适用时直接隐藏并禁用，
        并且**每次「单/双面」切换后都要重算**（见 _auto_apply_edit）。

        返回是否可用，调用方据此决定要不要把下拉的值写回 job（禁用/隐藏的不写）。
        """
        if not hasattr(self, '_edit_duplex_mode'):
            return False
        if duplex_usable is None:
            duplex_usable = bool(getattr(self, '_duplex_usable', True))
        usable = bool(duplex_usable) and self._edit_duplex.currentIndex() == 0
        frozen = self._is_current_tab_frozen()
        label = getattr(self, '_label_duplex_mode', None)
        if label is not None:
            label.setVisible(usable)
            label.setEnabled(usable and not frozen)
        self._edit_duplex_mode.setVisible(usable)
        self._edit_duplex_mode.setEnabled(usable and not frozen)
        return usable and not frozen

    def _sync_simplex_availability(self) -> bool:
        """「封面单独打印」的动态显隐与可用性：仅单选、可双面、未开启每版多页且当前选「双面打印」时显示。"""
        chk = getattr(self, "_edit_simplex", None)
        pages_w = getattr(self, "_edit_simplex_pages", None)
        if chk is None or pages_w is None:
            return False
        nup_cb = getattr(self, "_edit_nup", None)
        nup_val = 1
        if nup_cb is not None and bool(getattr(self, "_nup_usable", False)):
            _nidx = int(nup_cb.currentIndex())
            if 0 <= _nidx < len(_GUI.NUP_PANEL_VALUES):
                nup_val = int(_GUI.NUP_PANEL_VALUES[_nidx])
        applicable = (
            bool(getattr(self, "_range_usable", False))
            and bool(getattr(self, "_duplex_usable", False))
            and nup_val <= 1
            and self._edit_duplex.currentIndex() == 0
        )
        frozen = self._is_current_tab_frozen()
        chk.setVisible(applicable)
        chk.setEnabled(applicable and not frozen)
        show_pages = applicable and chk.isChecked()
        pages_w.setVisible(show_pages)
        pages_w.setEnabled(show_pages and not frozen)
        return applicable and not frozen

    def _refresh_edit_panel_after_convert(self, row: int) -> None:
        """PDF 转换完成 → 按这一行的最新事实重画右侧「编辑选中任务」面板。

        为什么需要：转换期间面板显示的是**转换前**的事实 —— 页数还不知道（按 1 页口径），
        于是「单/双面」被灰成单面、「排除末尾空白页」因为只剩 1 页而不可点、页码范围也没有
        总页数可校验。转换完成后表格已经更新，面板却还停在那种「未转换」的样子
        （2026-11-01 用户截图：选中的 docx 转完了，右侧面板仍是转换前状态）。

        旧写法只在「单页归一化」（双面请求被自动改成单面）那一种分支里才调
        `_on_table_selection()`，所以普通 Word 文件转换完成后永远等不到刷新。

        这里只读 job 重画面板（`_on_table_selection` 不写回配置），并且：
          · 选区已经不在这一行 → 什么都不做（面板显示的是别的行）；
          · 标签页已冻结（打印后固定）→ 面板本来就不该再动；
          · 用户此刻正把光标停在页码范围输入框里 → 把没提交的文本原样放回去，
            别把他刚敲的 "3-5" 冲掉。
        """
        try:
            if row not in set(self._selected_rows()):
                return
            if self._is_current_tab_frozen():
                return
            keep_range = ""
            editing_range = False
            widget = getattr(self, '_edit_page_range', None)
            focus = _GUI.QApplication.focusWidget()
            if widget is not None and focus is not None:
                editing_range = widget.isAncestorOf(focus)
                if editing_range:
                    keep_range = widget.get_ranges()
            self._on_table_selection()
            if editing_range and widget is not None:
                widget.set_ranges(keep_range)
        except Exception as e:      # 面板刷新失败绝不能把「转换已完成」这件事带崩
            try:
                _GUI.logger.warning(f"转换完成后面板刷新失败（不影响转换结果）: {e}")
            except Exception:
                pass

    def _on_table_selection(self):
        """选中行变化 → 同步编辑面板（多选时面板显示选区第一行，改动作用于全部选中行）。"""
        rows = set(idx.row() for idx in self._table.selectedIndexes())
        # 多选提示：让操作员一眼看出「这一改会作用到几个文件」
        grp = getattr(self, '_edit_group', None)
        if grp is not None:
            grp.setTitle(f"编辑选中任务（{len(rows)} 个文件）" if len(rows) > 1
                         else "编辑选中任务")
        if not rows:
            self._clear_edit_panel()
            self._sync_edit_enabled(False)
            return
        # 标签页已固定时**照旧**按选中行刷新面板（只读展示），最后统一禁用；
        # 旧写法在这里直接 return ⇒ 面板保留上一个标签页的内容（2026-11-02 用户报的
        # 「已锁定标签页里出现第二个标签页的 2-31」就是这么来的）。
        frozen = self._is_current_tab_frozen()
        row = min(rows)
        jobs = self._get_current_jobs()
        if row >= len(jobs):
            self._clear_edit_panel()
            self._sync_edit_enabled(False)
            return
        job = jobs[row]
        self._sync_edit_enabled(not frozen)

        # 文件类型/页数判定（供下方同步与禁用逻辑共用）
        ext = os.path.splitext(job.file_path)[1].lower() if job.file_path else ""
        is_img = ext in self.IMAGE_EXTS
        is_word = ext in (".doc", ".docx", ".wps", ".rtf")
        # 单页判定：整份 1 页 或 页码范围有效页数恰好 1 页 → 双面打印物理上即单面输出
        single_page = _GUI._count_pages_in_range(job.page_range or "", job.page_count or 0) == 1
        # 整片选区的共用可用性（多选/含图片/含单页 → 见 _selection_traits 说明）
        multi, any_img, any_single = self._selection_traits(jobs, sorted(rows))
        duplex_usable = (not any_img) and (not any_single)
        range_usable = (not multi) and (not any_img)
        # 记下"这份选区到底能不能双面 / 能不能选页码范围"：供动态显隐与双面提示共用
        self._duplex_usable = duplex_usable
        self._range_usable = range_usable
        empty_hint = getattr(self, "_edit_empty_hint", None)
        if empty_hint is not None:
            empty_hint.setVisible(False)
        for _w in (getattr(self, "_label_copies", None), self._edit_copies,
                   getattr(self, "_label_color_mode", None), getattr(self, "_edit_color_mode", None),
                   getattr(self, "_label_dpi", None), self._edit_dpi):
            if _w is not None:
                _w.setVisible(True)
        # 颜色模式：所有文件类型均可切换
        _cm_cb = getattr(self, "_edit_color_mode", None)
        if _cm_cb is not None:
            _cm = _GUI.normalize_color_mode(getattr(job, "color_mode", _GUI.COLOR_MODE_DEFAULT))
            _cm_cb.blockSignals(True)
            _cm_cb.setCurrentIndex(_GUI._index_of(_GUI.COLOR_MODE_VALUES, _cm))
            _cm_cb.blockSignals(False)
        # 每版多页（N-up）：仅 PDF / Word 系 / 纯文本整片选区均适用时显示
        _sel_jobs_for_nup = self._selection_jobs(jobs, sorted(rows))
        _nup_usable = bool(_sel_jobs_for_nup) and all(self._job_nup_applies(j) for j in _sel_jobs_for_nup)
        self._nup_usable = _nup_usable
        _nup_lbl = getattr(self, "_label_nup", None)
        _nup_cb = getattr(self, "_edit_nup", None)
        if _nup_lbl is not None and _nup_cb is not None:
            _nup_val = _GUI.normalize_pages_per_sheet(getattr(job, "pages_per_sheet", 1))
            _nup_cb.blockSignals(True)
            _nup_cb.setCurrentIndex(_GUI._index_of(_GUI.NUP_PANEL_VALUES, _nup_val))
            _nup_cb.blockSignals(False)
            _nup_lbl.setVisible(_nup_usable)
            _nup_cb.setVisible(_nup_usable)
            _nup_lbl.setEnabled(_nup_usable and not frozen)
            _nup_cb.setEnabled(_nup_usable and not frozen)
        # 对照（仅 copies > 1 且含多版文件时显示）
        _col_cb = getattr(self, "_edit_collate", None)
        if _col_cb is not None:
            _col_cb.blockSignals(True)
            _col_cb.setCurrentIndex(0 if bool(getattr(job, "collate", True)) else 1)
            _col_cb.blockSignals(False)
        # 打印缩放（2026-11-18 用户口径）：只有选中的全是 PDF/Word 才适用；其余格式直接隐藏
        _sel_jobs_for_scale = self._selection_jobs(jobs, sorted(rows))
        self._scale_row_visible = (
            bool(jobs) and all(self._job_scale_applies(j) for j in _sel_jobs_for_scale))
        self._set_scale_edit_enabled(
            (not frozen) and bool(jobs)
            and all(self._job_scale_applies(j) for j in self._selection_jobs(jobs, sorted(rows))))

        # 同步编辑控件
        self._edit_copies.blockSignals(True)
        self._edit_copies.setValue(job.copies)
        self._edit_copies.blockSignals(False)
        self._sync_collate_availability(jobs, sorted(rows))
        self._update_color_hint()

        self._edit_duplex.blockSignals(True)
        self._edit_duplex.setCurrentIndex(0 if job.duplex == "on" else 1)
        self._edit_duplex.blockSignals(False)

        self._edit_duplex_mode.blockSignals(True)
        self._edit_duplex_mode.setCurrentIndex(0 if job.duplex_mode != "short-edge" else 1)
        self._edit_duplex_mode.blockSignals(False)

        self._edit_page_range.set_total_pages(job.page_count)
        self._edit_page_range.set_ranges(job.page_range)

        # 封面单独打印：仅单选、可双面且当前为双面打印时显示；范围外单面页由打印侧求交忽略
        self._edit_simplex.blockSignals(True)
        self._edit_simplex.setChecked(bool(getattr(job, "simplex_enabled", False)))
        self._edit_simplex.blockSignals(False)
        self._edit_simplex_pages.set_total_pages(job.page_count)
        self._edit_simplex_pages.set_ranges(getattr(job, "simplex_pages", "") or "")
        self._sync_simplex_availability()

        # 末尾空白页勾选框：仅单选且检测到末尾空白页（或已排除待恢复）时显示
        _tail = int(getattr(job, "blank_tail", 0) or 0)
        _has_blank_undo = getattr(job, "blank_undo_range", None) is not None
        self._edit_blank_tail.blockSignals(True)
        self._edit_blank_tail.setChecked(_has_blank_undo)
        self._edit_blank_tail.blockSignals(False)
        _blank_show = range_usable and (_tail > 0 or _has_blank_undo)
        self._edit_blank_tail.setVisible(_blank_show)
        self._edit_blank_tail.setEnabled(_tail > 0 and range_usable)
        self._edit_blank_tail.setText(
            f"排除末尾空白页（{_tail} 页）" if _tail > 0 else "排除末尾空白页")
        self._edit_blank_tail.setToolTip(
            (f"文件末尾有 {_tail} 页空白（打出来就是白纸）。\n"
             "勾上 = 从本次打印里排掉并重算费用；再点一次恢复。") if _tail > 0 else
            "未检测到末尾空白页（或页数还没分析出来）")

        # 转换引擎（动态刷新）：
        # · 仅 Word 系 → Word / WPS / LibreOffice
        # · 仅演示文稿系 → PowerPoint / WPS 演示 / LibreOffice（含 .dps 时禁用 PowerPoint）
        # · 仅 Markdown 系 → 自动（有公式用浏览器）/ wkhtmltopdf / 无头浏览器 / Pandoc（缺失项置灰）
        # · 其余格式（PDF / 图片 / 表格 / 纯文本）或跨类混选 → 隐藏整行
        sel_jobs = self._selection_jobs(jobs, sorted(rows))
        word_jobs = [j for j in sel_jobs if self._job_is_word(j)]
        ppt_jobs = [j for j in sel_jobs if self._job_is_presentation(j)]
        md_jobs = [j for j in sel_jobs if self._job_is_markdown(j)]
        if word_jobs and not ppt_jobs and not md_jobs:
            self._engine_dropdown_kind = "word"
            engines = {(getattr(j, 'engine', '') or 'word') for j in word_jobs}
            mixed = len(engines) > 1
            items = list(_GUI.ENGINE_CHOICE_LABELS) + ([_GUI.ENGINE_MIXED_LABEL] if mixed else [])
            self._edit_engine.blockSignals(True)
            self._edit_engine.clear()
            self._edit_engine.addItems(items)
            self._edit_engine.setCurrentIndex(
                len(items) - 1 if mixed else _GUI.ENGINE_INDEX_OF.get(word_jobs[0].engine, 0))
            self._edit_engine.blockSignals(False)
            self._edit_engine.setToolTip(_GUI.ENGINE_MIXED_TIP if mixed else "")
            self._refresh_engine_availability()
            engine_show = True
        elif ppt_jobs and not word_jobs and not md_jobs:
            self._engine_dropdown_kind = "ppt"
            engines = {self._resolve_engine(j) for j in ppt_jobs}
            mixed = len(engines) > 1
            has_dps = any(
                os.path.splitext(getattr(j, "file_path", "") or "")[1].lower() == ".dps"
                for j in ppt_jobs)
            items = list(_GUI.PPT_ENGINE_CHOICE_LABELS) + ([_GUI.ENGINE_MIXED_LABEL] if mixed else [])
            self._edit_engine.blockSignals(True)
            self._edit_engine.clear()
            self._edit_engine.addItems(items)
            first_eng = self._resolve_engine(ppt_jobs[0])
            self._edit_engine.setCurrentIndex(
                len(items) - 1 if mixed else _GUI.PPT_ENGINE_INDEX_OF.get(first_eng, 0))
            self._edit_engine.blockSignals(False)
            self._edit_engine.setToolTip(_GUI.PPT_ENGINE_MIXED_TIP if mixed else "")
            self._refresh_ppt_engine_availability(has_dps=has_dps)
            engine_show = True
        elif md_jobs and not word_jobs and not ppt_jobs:
            self._engine_dropdown_kind = "md"
            md_entries, md_missing = _GUI._md_engine_entries()
            self._md_engine_dropdown_values = [v for v, _lbl in md_entries]
            engines = {self._effective_md_engine(j) for j in md_jobs}
            mixed = len(engines) > 1
            items = [lbl for _v, lbl in md_entries] + ([_GUI.ENGINE_MIXED_LABEL] if mixed else [])
            self._edit_engine.blockSignals(True)
            self._edit_engine.clear()
            self._edit_engine.addItems(items)
            model = self._edit_engine.model()
            try:
                from converter import MD_ENGINE_INSTALL_HINTS as _md_hints
            except Exception:
                _md_hints = {}
            for _i, (_val, _lbl) in enumerate(md_entries):
                _it = model.item(_i) if model is not None else None
                if _it is not None:
                    _avail = _val not in md_missing
                    _it.setEnabled(_avail)
                    if not _avail:
                        _extra = _md_hints.get(_val, "")
                        _it.setToolTip(
                            f"本机未安装：{_lbl}\n{_extra}\n安装后重启本工具即可启用。"
                            if _extra else f"本机未安装或不可用：{_lbl}")
            first_md = self._effective_md_engine(md_jobs[0])
            cur_idx = (len(items) - 1 if mixed
                       else _GUI._index_of(self._md_engine_dropdown_values, first_md))
            self._edit_engine.setCurrentIndex(cur_idx)
            self._edit_engine.blockSignals(False)
            _md_base_tip = (
                "选中了使用不同 Markdown 渲染引擎的文件；选择任一引擎将统一切换并重新渲染"
                if mixed else
                "切换 Markdown 渲染引擎后将立即重新渲染 PDF（各引擎缓存独立隔离）")
            if md_missing:
                _miss_tip_lines = [
                    _md_base_tip,
                    "未安装项已置灰（不影响「自动」使用，缺失时自动回落）：",
                ]
                for _mv in md_missing:
                    if _mv in _md_hints:
                        _miss_tip_lines.append("• " + _md_hints[_mv])
                _miss_tip_lines.append("安装完成后重启本工具即可启用。")
                self._edit_engine.setToolTip("\n".join(_miss_tip_lines))
            else:
                self._edit_engine.setToolTip(_md_base_tip)
            engine_show = True
        else:
            self._engine_dropdown_kind = ""
            self._edit_engine.blockSignals(True)
            self._edit_engine.clear()
            self._edit_engine.addItems([_GUI._format_engine_label(ext)])
            self._edit_engine.setCurrentIndex(0)
            self._edit_engine.blockSignals(False)
            self._edit_engine.setToolTip("")
            engine_show = False

        dpi_map = {0: 0, 200: 1, 300: 2, 400: 3, 600: 4}
        self._edit_dpi.blockSignals(True)
        self._edit_dpi.setCurrentIndex(dpi_map.get(job.dpi, 0))
        self._edit_dpi.blockSignals(False)

        # 按文件类型/状态动态显隐 + 同步可用性（不适用于当前格式/状态的控件直接隐藏）：
        self._label_duplex.setVisible(duplex_usable)
        self._edit_duplex.setVisible(duplex_usable)
        self._label_duplex.setEnabled(duplex_usable)
        self._edit_duplex.setEnabled(duplex_usable)
        self._sync_duplex_mode_availability(duplex_usable)
        self._label_range.setVisible(range_usable)
        self._edit_page_range.setVisible(range_usable)
        self._label_range.setEnabled(range_usable)
        self._edit_page_range.setEnabled(range_usable)
        self._label_engine.setVisible(engine_show)
        self._edit_engine.setVisible(engine_show)
        self._label_engine.setEnabled(engine_show)
        self._edit_engine.setEnabled(engine_show)
        if not duplex_usable:
            self._edit_duplex.blockSignals(True)
            self._edit_duplex.setCurrentIndex(1)  # 单面（仅状态归位；控件已隐藏禁用，不会写回）
            self._edit_duplex.blockSignals(False)
        if any_img:
            # 图片页码无意义 → 清空范围输入
            self._edit_page_range.blockSignals(True)
            self._edit_page_range.set_ranges("")
            self._edit_page_range.blockSignals(False)

        # 双面能力提示（"分两趟打印 · 中途需翻纸"）跟着选区的可用性收起/恢复
        self._update_duplex_label()

        # 图片方向（仅选区含图片时显示）：auto=自动 / landscape=横向 / portrait=竖向
        img_ori_map = {"auto": 0, "landscape": 1, "portrait": 2}
        first_img_job = next((j for j in sel_jobs if self._job_is_image(j)), job)
        self._edit_img_orientation.blockSignals(True)
        self._edit_img_orientation.setCurrentIndex(
            img_ori_map.get(getattr(first_img_job, 'image_orientation', 'auto'), 0))
        self._edit_img_orientation.blockSignals(False)
        self._label_img_orientation.setVisible(any_img)
        self._edit_img_orientation.setVisible(any_img)
        self._edit_img_orientation.setEnabled(any_img)
        self._label_img_orientation.setEnabled(any_img)

        # 表格版式面板（仅表格文件出现）：显隐/填值/启停都按**整片选区**判定
        self._sync_xlsx_panel(jobs, sorted(rows), frozen)
        # 演示文稿版式面板（仅 ppt/pptx 出现）：同一套显隐/填值/启停规则
        self._sync_ppt_panel(jobs, sorted(rows), frozen)

        if frozen:
            # 冻结标签页只读：上面已经按事实刷新过内容（不写回、不改任务），这里整体禁用。
            # 注意顺序 —— _sync_edit_enabled(False) 会把「选中文件」标签改成"未选中任务"，
            # 所以它必须排在下面重设文件标签之前。
            self._sync_edit_enabled(False)

        # 更新选中文件标签（云端任务显示原始文件名；路径软换行避免长临时路径撑宽面板）
        # 本地任务用暂存副本打印 → 路径显示用户原件，便于核对
        shown_name = job.display_name or os.path.basename(job.file_path)
        shown_path = getattr(job, 'source_path', '') or job.file_path
        self._selected_file_label.setText(
            f"{_GUI._soft_wrap_text(shown_name)}\n"
            f"{_GUI._soft_wrap_text(shown_path)}"
        )
        self._selected_file_label.setVisible(True)

    def _clear_edit_panel(self):
        """把编辑面板里的页输入清空（表格没有选中行 = 面板无主时用）。

        为什么需要它：面板是**纯视图**，唯一真值是 `job.page_range` / `job.simplex_pages`；
        `_sync_edit_enabled(False)` 只负责置灰、**不清文本**，于是"上一个持有者"的页码范围
        会一直挂在面板上，和表格那一列（读真值）自相矛盾 —— 这就是用户看到的
        "已锁定标签页里出现第二个标签页的 2-31"。
        `set_ranges()` 不触发 `rangesChanged`，所以清空不会反向写回任何任务。
        """
        for w in (getattr(self, "_edit_page_range", None),
                  getattr(self, "_edit_simplex_pages", None)):
            if w is None:
                continue
            try:
                w.set_ranges("")
            except Exception:
                pass
        chk = getattr(self, "_edit_simplex", None)
        if chk is not None:
            try:
                chk.blockSignals(True)
                chk.setChecked(False)
            except Exception:
                pass
            finally:
                try:
                    chk.blockSignals(False)
                except Exception:
                    pass
        pages_w = getattr(self, "_edit_simplex_pages", None)
        if pages_w is not None:
            try:
                pages_w.setVisible(False)
            except Exception:
                pass
        # 表格版式面板：没有选中任务 ⇒ 整块收起（否则上一个持有者的版式会挂在面板上）
        self._xlsx_panel_shown = False
        for w in (getattr(self, "_xlsx_sep_top", None),
                  getattr(self, "_xlsx_box", None),
                  getattr(self, "_xlsx_sep_bottom", None)):
            if w is not None:
                try:
                    w.setVisible(False)
                except Exception:
                    pass
        # 演示文稿版式面板：同样整块收起
        self._ppt_panel_shown = False
        for w in (getattr(self, "_ppt_sep_top", None),
                  getattr(self, "_ppt_box", None),
                  getattr(self, "_ppt_sep_bottom", None)):
            if w is not None:
                try:
                    w.setVisible(False)
                except Exception:
                    pass
        # 无选中任务：隐藏所有按文件生效的参数项，仅展示空态提示
        # ⚠ _duplex_usable 保持 True：无选区时由上方 setVisible(False) 隐藏提示，
        #   避免空窗口切换打印机或直接调用 _update_duplex_label() 时把能力提示吞掉。
        self._engine_dropdown_kind = ""
        self._duplex_usable = True
        self._range_usable = False
        self._collate_usable = False
        self._nup_usable = False
        for w in (getattr(self, "_label_copies", None), getattr(self, "_edit_copies", None),
                  getattr(self, "_label_collate", None), getattr(self, "_edit_collate", None),
                  getattr(self, "_label_duplex", None), getattr(self, "_edit_duplex", None),
                  getattr(self, "_edit_duplex_hint", None),
                  getattr(self, "_label_duplex_mode", None), getattr(self, "_edit_duplex_mode", None),
                  getattr(self, "_label_color_mode", None), getattr(self, "_edit_color_mode", None),
                  getattr(self, "_edit_color_hint", None),
                  getattr(self, "_label_nup", None), getattr(self, "_edit_nup", None),
                  getattr(self, "_edit_simplex", None), getattr(self, "_edit_simplex_pages", None),
                  getattr(self, "_label_range", None), getattr(self, "_edit_page_range", None),
                  getattr(self, "_edit_blank_tail", None),
                  getattr(self, "_label_engine", None), getattr(self, "_edit_engine", None),
                  getattr(self, "_label_dpi", None), getattr(self, "_edit_dpi", None),
                  getattr(self, "_label_img_orientation", None), getattr(self, "_edit_img_orientation", None)):
            if w is not None:
                try:
                    w.setVisible(False)
                except Exception:
                    pass
        empty_hint = getattr(self, "_edit_empty_hint", None)
        if empty_hint is not None:
            try:
                empty_hint.setVisible(True)
            except Exception:
                pass
        # 没有选中任务 ⇒ 缩放行隐藏且不可点
        self._scale_row_visible = False
        self._set_scale_edit_enabled(False)

    def _sync_edit_enabled(self, enabled: bool):
        """统一启用/禁用编辑面板所有控件。"""
        if not hasattr(self, '_edit_widgets') or not self._edit_widgets:
            return
        for w in self._edit_widgets:
            w.setEnabled(enabled)
        if not enabled:
            self._set_scale_edit_enabled(False)
            self._selected_file_label.setText("")
            self._selected_file_label.setVisible(False)

    # ── 打印缩放（右侧面板那一行 + 选项菜单对话框，2026-11-18 用户需求）────────
    def _scale_panel_values(self) -> tuple[str, int]:
        """面板两个控件当前值 → 归一后的 (mode, percent)。纯读，不写任何状态。"""
        idx = int(self._edit_scale_mode.currentIndex())
        mode = _GUI.SCALE_MODE_VALUES[idx] if 0 <= idx < len(_GUI.SCALE_MODE_VALUES) else _GUI.SCALE_FIT
        percent = int(self._edit_scale_percent.value())
        return _GUI.normalize_scale(mode, percent)

    def _sync_scale_edit(self):
        """配置 → 面板（启动、菜单对话框保存后都走这里；屏蔽信号避免回写）。"""
        if not hasattr(self, "_edit_scale_mode"):
            return
        mode, percent = self._config.print_scale()
        idx = _GUI.SCALE_MODE_VALUES.index(mode) if mode in _GUI.SCALE_MODE_VALUES else 0
        self._edit_scale_mode.blockSignals(True)
        self._edit_scale_mode.setCurrentIndex(idx)
        self._edit_scale_mode.blockSignals(False)
        self._edit_scale_percent.blockSignals(True)
        self._edit_scale_percent.setValue(int(percent))
        self._edit_scale_percent.blockSignals(False)
        self._sync_scale_percent_state()

    # 打印缩放只对"有页面尺寸概念"的文稿有意义：PDF / Word 系文档走 GDI 光栅，放大缩小
    # 是像素级的；图片按原幅面走，表格由 Excel 的 Zoom/FitToPages 自己缩放 —— 这一项对它们
    # 没有可调的东西。用户口径（2026-11-18）：「没选中文件时灰色不可用；选中 PDF、Word
    # 类型才可用，其余灰色不可用」。
    _SCALE_EXTS = (".pdf", ".doc", ".docx", ".docm", ".wps", ".rtf", ".odt")

    def _job_scale_applies(self, job) -> bool:
        """该文件是否吃「打印缩放」这一项（PDF / Word 系）。"""
        ext = os.path.splitext(getattr(job, "file_path", "") or "")[1].lower()
        return ext in self._SCALE_EXTS

    def _set_scale_edit_enabled(self, enabled: bool):
        """整行（下拉 + 百分比）的显隐与可用性：只有选中 PDF/Word 时显示并可调。"""
        if not hasattr(self, "_edit_scale_mode"):
            return
        self._scale_row_usable = bool(enabled)
        show = bool(getattr(self, "_scale_row_visible", False))
        self._label_scale.setVisible(show)
        row_w = getattr(self, "_scale_row_widget", None)
        if row_w is not None:
            row_w.setVisible(show)
        self._label_scale_hint.setVisible(show)
        self._label_scale.setEnabled(self._scale_row_usable)
        self._edit_scale_mode.setEnabled(self._scale_row_usable)
        self._sync_scale_percent_state()

    def _sync_scale_percent_state(self):
        """百分比框只在「自定义百分比」档可用；提示行按当前档位讲清这一档会发生什么。"""
        if not hasattr(self, "_edit_scale_mode"):
            return
        usable = bool(getattr(self, "_scale_row_usable", True))
        idx = int(self._edit_scale_mode.currentIndex())
        mode = _GUI.SCALE_MODE_VALUES[idx] if 0 <= idx < len(_GUI.SCALE_MODE_VALUES) else _GUI.SCALE_FIT
        self._edit_scale_percent.setEnabled(usable and mode == _GUI.SCALE_PERCENT)
        # 通知统一在下面拼成一句：全局设置（下一批生效），表格不吃这一项
        if mode == _GUI.SCALE_FIT:
            tip = "超出才缩，小页面不放大（默认）"
        elif mode == _GUI.SCALE_ACTUAL:
            tip = "按 100% 物理尺寸，超出部分居中裁掉"
        else:
            tip = f"按 {int(self._edit_scale_percent.value())}% 出纸（10–400）"
        if usable:
            self._label_scale_hint.setText(f"{tip}；全局设置，下一批生效，表格不受影响")
        else:
            # 灰着的时候要说清"为什么不能点"，否则用户以为功能没做（2026-11-18 反馈）
            self._label_scale_hint.setText(f"{tip}（选中 PDF / Word 文件后可调）")
        self._edit_scale_mode.setToolTip(
            "把页面按多大比例画到纸上：\n"
            "调整为可打印区域大小 = 超出才缩、小页面不放大（默认，与旧版行为一致）\n"
            "实际大小 = 100% 物理尺寸，超出可打印区的部分左右/上下居中裁掉\n"
            "自定义百分比 = 10–400%，100% 等同于实际大小\n"
            "这是全局设置（所有文件同一口径）；表格由 Excel 版式自己缩放，不叠加。\n"
            "只有选中 PDF / Word 文件时才可调（图片按原幅面走，表格有 Excel 自己的缩放）。")
        self._edit_scale_percent.setToolTip("自定义缩放百分比（10–400）")

    def _on_scale_edit_changed(self, *_args):
        """面板里改了缩放 → 写全局配置并落盘（与「选项 → 打印缩放…」同一份配置）。

        注意：**不写回选中的 job** —— 缩放是打印级别的参数，合并打印时一批只有一个值；
        写成逐文件参数会让"同一张纸正反面尺度不同"，那是比"没地方调"更糟的现场。
        """
        try:
            if self._is_current_tab_frozen():
                return
            if not getattr(self, "_scale_row_usable", False):
                # 灰着的控件不回写配置（没选中 / 图片 / 表格时这一行没有可调的意义）
                return
            mode, percent = self._scale_panel_values()
            self._sync_scale_percent_state()
            if (mode, percent) == self._config.print_scale():
                return
            self._config.scale_mode = mode
            self._config.scale_percent = int(percent)
            self._save_config()
            self._log(f"🔍 打印缩放已设为：{_GUI.describe_scale(mode, percent)}（下一批打印生效）")
        except Exception as e:
            # 槽内异常在 PySide6 6.11 会直接崩进程，必须自己兜住
            _GUI.logger.exception("保存打印缩放失败")
            _GUI.QMessageBox.warning(self, "打印缩放",
                                f"保存失败：{type(e).__name__}: {e}")
            self._sync_scale_edit()

    # ── 表格版式面板（2026-11 用户需求 #10）──────────────────────────────────
    # 面板**只收集参数**：真正改 PageSetup 的是表格引擎（转换时写临时副本），本工具从不动
    # 用户那份 xlsx。参数存 `PrintJob.xlsx_options`（空 = 跟随「选项 → 默认任务参数」）。
    def _job_is_spreadsheet(self, job) -> bool:
        """该任务是不是表格文件（.xls/.xlsx/.et）。"""
        fp = getattr(job, "file_path", "") or ""
        return os.path.splitext(fp)[1].lower() in (".xls", ".xlsx", ".et")

    def _spreadsheet_jobs(self, jobs, rows) -> list:
        """选区里的表格任务（按行号升序）。"""
        return [j for j in self._selection_jobs(jobs, rows) if self._job_is_spreadsheet(j)]

    def _effective_md_engine(self, job=None) -> str:
        """Markdown 引擎生效值：任务自带 md_engine 优先，否则跟随「默认任务参数」下拉。

        2026-12 起每个任务可带 `md_engine`（云端订单按文件指定引擎；空串 = 跟随全局）。
        缓存读/写/打印/转换必须走这同一份口径，否则会跨引擎误命中。
        """
        try:
            opts = self._config.task_options() or {}
        except Exception:  # noqa: BLE001
            opts = {}
        if job is not None:
            return _GUI.effective_md_engine(job, opts)
        return _GUI.normalize_md_engine(opts.get("md_engine"), allow_empty=False)

    def _effective_xlsx_options(self, job) -> dict:
        """该任务实际生效的表格版式（任务自己的 > 全局默认），归一后的完整 dict。"""
        base = self._config.task_options()
        merged = dict(base)
        own = getattr(job, "xlsx_options", {}) or {}
        if isinstance(own, dict):
            for k in list(base.keys()):
                if k in own:
                    merged[k] = own[k]
        return _GUI.normalize_task_options(merged)

    def _xlsx_panel_values(self) -> dict:
        """面板控件当前值 → 表格引擎认的那一组键（纯读，不写任何状态）。

        与 `printer_config.task_options_to_print_options` 同一套键名（15 个，含 `worksheet`
        与 2026-11-06 重新加回的 `selection`），这样写进 `job.xlsx_options` 的东西能原样喂给
        `export_to_pdf(print_options=...)`。
        """
        margins = {}
        for key, sp in (getattr(self, "_xlsx_margins", None) or {}).items():
            margins[key] = round(float(sp.value()), 2)
        print_range = _GUI.XLSX_RANGE_VALUES[
            _GUI._index_of(_GUI.XLSX_RANGE_LABELS, self._xlsx_range.currentText())]
        opts = {
            "paper": self._xlsx_paper.currentText().strip() or _GUI.DEFAULT_PAPER_SIZE,
            "orientation": _GUI.ORIENTATION_VALUES[
                _GUI._index_of(_GUI.ORIENTATION_LABELS, self._xlsx_orientation.currentText())],
            "header_cm": round(float(self._xlsx_header.value()), 2),
            "footer_cm": round(float(self._xlsx_footer.value()), 2),
            "center_h": bool(self._xlsx_center_h.isChecked()),
            "center_v": bool(self._xlsx_center_v.isChecked()),
            "fit": _GUI.FIT_VALUES[_GUI._index_of(_GUI.FIT_LABELS, self._xlsx_fit.currentText())],
            "scale": int(self._xlsx_scale.value()),
            "print_range": print_range,
            # 只有选了「选定区域」才把地址落进任务：其它档位留着上一条地址只会让缓存 key
            # 无谓地变来变去（引擎也只在 selection 档读它）。
            "selection": (str(self._xlsx_selection.text()).strip()
                          if print_range == "selection" else ""),
            # 用 itemData 而不是 currentText：第一项（跟随）的文案是给人看的，数据是 ""
            "worksheet": str(self._xlsx_worksheet.currentData() or ""),
        }
        opts.update(margins)
        return _GUI.task_options_to_print_options(opts)

    def _sync_xlsx_worksheet_items(self, job, wanted: str = ""):
        """把「工作表」下拉填成**这个文件里真实存在**的表名，并选中 `wanted`（任务里存的选择）。

        列表来源是文件本身（`xlsx_printer.list_worksheet_names`，解 zip 读表名，不启动
        Excel）；读不出表名（.xls 老格式 / 加密 / 损坏 / 文件已被移走）时只留「跟随」一项 ——
        宁可让用户看到"这项没得选"，也不要摆一堆猜的表名。

        为什么以 `sheet_jobs[0]` 的文件为准：`_sync_xlsx_panel` 本来就是"按选区第一个表格
        任务填值"（其它版式项同一条规则）；多选不同文件时面板只可能显示一份列表，这里不
        另起一套规则。

        存着的表名不在列表里（文件改名/删表）时**仍然显示出来**并标注"已没有这张表"：
        否则面板会跳回"跟随"，用户以为选择还在，实际导出时引擎按旧名字回退到活动工作表 ——
        这就是"选了 A 却打 B"的静默错版，必须让他看见。
        """
        combo = getattr(self, "_xlsx_worksheet", None)
        if combo is None:
            return
        wanted = str(wanted or "")
        names: list[str] = []
        fp = str(getattr(job, "file_path", "") or "")
        if fp:
            try:
                import xlsx_printer as _xp      # 延迟 import：gui 顶部不引引擎（既有口径）
                names = list(_xp.list_worksheet_names(fp) or [])
            except Exception as e:  # noqa: BLE001 —— 列不出表名不该挡住面板
                _GUI.logger.debug(f"表格版式：读取工作表名失败（{fp}）: {e}")
        stale = bool(wanted) and wanted not in names
        combo.blockSignals(True)                 # 只展示，不触发写回
        try:
            combo.clear()
            combo.addItem(_GUI.XLSX_WORKSHEET_FOLLOW_LABEL, "")
            for name in names:
                combo.addItem(name, name)
            if stale:
                combo.addItem(f"{wanted}（文件里已没有这张表）", wanted)
            idx = combo.findData(wanted) if wanted else 0
            combo.setCurrentIndex(idx if idx >= 0 else 0)
        finally:
            combo.blockSignals(False)

    @staticmethod
    def _set_form_row_visible(form, field_widget, visible: bool) -> None:
        """隐藏/显示 QFormLayout 的整行（标签 + 控件），不留孤立标签或多余空行。"""
        if form is None or field_widget is None:
            return
        try:
            form.setRowVisible(field_widget, bool(visible))
            return
        except Exception:
            pass
        try:
            lbl = form.labelForField(field_widget)
            if lbl is not None:
                lbl.setVisible(bool(visible))
        except Exception:
            pass
        try:
            field_widget.setVisible(bool(visible))
        except Exception:
            pass

    def _sync_xlsx_scale_enabled(self):
        """「自定义缩放」只在缩放方式选「无缩放」时显示并可用（其余档位直接隐藏）。"""
        try:
            _scale = getattr(self, "_xlsx_scale", None)
            if _scale is None:
                return
            _fit_none = (self._xlsx_fit.currentIndex() == 0)   # FIT_VALUES[0] == "none"
            _shown = bool(getattr(self, "_xlsx_panel_shown", False))
            self._set_form_row_visible(getattr(self, "_xform", None), _scale, _shown and _fit_none)
            # 面板整体被灰掉（冻结标签页 / 没有表格选中）时，缩放也不能单独亮着
            _panel_on = bool(_shown and self._xlsx_fit.isEnabled())
            _scale.setEnabled(_fit_none and _panel_on)
        except Exception:
            _GUI.logger.debug("表格版式：自定义缩放可用性刷新失败", exc_info=True)

    def _on_xlsx_fit_changed(self, *_args):
        """缩放方式切换 → 自定义百分比的显隐/可用性跟着变，再把面板值落到任务上。"""
        try:
            self._sync_xlsx_scale_enabled()
        except Exception:
            _GUI.logger.debug("表格版式：缩放联动失败", exc_info=True)
        self._auto_apply_edit()

    def _sync_xlsx_selection_enabled(self):
        """「选定区域」仅在打印范围=选定区域时显示；「工作表」在打印范围=整个工作簿时隐藏。"""
        try:
            edit = getattr(self, "_xlsx_selection", None)
            if edit is None:
                return
            _cur_range = self._xlsx_range.currentIndex()
            _is_selection = (_cur_range == _GUI._index_of(_GUI.XLSX_RANGE_VALUES, "selection"))
            _is_workbook = (_cur_range == _GUI._index_of(_GUI.XLSX_RANGE_VALUES, "workbook"))
            _shown = bool(getattr(self, "_xlsx_panel_shown", False))
            _xform = getattr(self, "_xform", None)
            self._set_form_row_visible(_xform, edit, _shown and _is_selection)
            # 面板整体被灰掉（冻结标签页 / 没有表格选中）时，地址框也不能单独亮着
            _panel_on = bool(_shown and self._xlsx_range.isEnabled())
            edit.setEnabled(_is_selection and _panel_on)
            ws_combo = getattr(self, "_xlsx_worksheet", None)
            if ws_combo is not None:
                self._set_form_row_visible(_xform, ws_combo, _shown and not _is_workbook)
                ws_combo.setEnabled(_panel_on and not _is_workbook)
            self._mark_xlsx_selection_state()
        except Exception:
            _GUI.logger.debug("表格版式：选定区域可用性刷新失败", exc_info=True)

    def _xlsx_default_selection_address(self, job) -> str:
        """这个表格任务的文件「默认选定区域」地址（读不出 ⇒ ""）。

        读的是**文件自己**（打印区域 → 已用区域 → 上次保存的选区），由
        `xlsx_printer.default_selection_area` 解 zip 拿到，不启动 Excel/WPS：面板要即时
        响应，起一个 COM 实例得几秒、还会抢用户正开着的文档。工作表取面板上选的那张
        （「跟随」时传 ""，引擎自己跟活动表），这样预填的地址与真正要导出的那张表对得上。
        """
        try:
            fp = str(getattr(job, "file_path", "") or "")
            if not fp:
                return ""
            import xlsx_printer as _xp      # 延迟 import：gui 顶部不引引擎（既有口径）
            combo = getattr(self, "_xlsx_worksheet", None)
            sheet = str(combo.currentData() or "") if combo is not None else ""
            return str(_xp.default_selection_area(fp, sheet) or "")
        except Exception as e:  # noqa: BLE001 —— 预填失败不该挡住面板
            _GUI.logger.debug(f"表格版式：读取默认选定区域失败: {e}")
            return ""

    def _prefill_xlsx_selection(self) -> bool:
        """「选定区域」地址框空着时，用文件默认区域填上；返回是否真的填了。

        2026-11-07 用户要求：打印范围切到「选定区域」时输入框不能是空白 —— 空白让人
        无从下手（得自己回想 Excel 里到底写到哪一格），而文件里本来就存着这个信息。

        三条边界，都是"不许帮倒忙"：
          · 只填空框：用户手填的、小印助手经接口填的一律不动（那是他的决定）；
          · **只填第一行的表格文件**：面板本来就按选区第一个任务显示值，预填同一条规则
            （多选不同文件时预填也只会落到第一份文件的区域上，随后 `_auto_apply_edit`
            会把它写到整片选区 —— 与手填地址的行为完全一致，用户看得见也能改）；
          · 读不出（.xls 老格式/加密/空表）就保持空白，绝不拿"看着像"的区域顶替。
        """
        try:
            edit = getattr(self, "_xlsx_selection", None)
            if edit is None or not edit.isEnabled():
                return False
            if str(edit.text()).strip():
                return False                     # 已有值：绝不覆盖
            if not bool(getattr(self, "_xlsx_panel_shown", False)):
                return False
            sheet_jobs = self._spreadsheet_jobs(self._get_current_jobs(), self._selected_rows())
            if not sheet_jobs:
                return False
            area = self._xlsx_default_selection_address(sheet_jobs[0])
            if not area:
                return False
            edit.blockSignals(True)              # 预填只落值，不触发一次额外的写回
            try:
                edit.setText(area)
            finally:
                edit.blockSignals(False)
            self._mark_xlsx_selection_state()
            return True
        except Exception:
            _GUI.logger.debug("表格版式：选定区域预填失败", exc_info=True)
            return False

    def _on_xlsx_range_changed(self, *_args):
        """打印范围切换 → 选定区域地址框的可用性跟着变，再把面板值落到任务上。"""
        try:
            self._sync_xlsx_selection_enabled()
        except Exception:
            _GUI.logger.debug("表格版式：打印范围联动失败", exc_info=True)
        # 切到「选定区域」且框还空着 → 预填文件自己的默认区域（2026-11-07 用户要求）。
        # 必须在 _auto_apply_edit 之前：填进去的值要和这一轮其它面板值一起写进任务，
        # 否则会先落一次空 selection（白清缓存、白重渲染），再补一次带地址的。
        try:
            if self._xlsx_range.currentIndex() == _GUI._index_of(_GUI.XLSX_RANGE_VALUES, "selection"):
                self._prefill_xlsx_selection()
        except Exception:
            _GUI.logger.debug("表格版式：选定区域预填失败", exc_info=True)
        self._auto_apply_edit()

    def _mark_xlsx_selection_state(self):
        """地址不合法时给输入框红边（只提示、不拦输入；引擎那边同样会记「未生效」）。

        Excel 的 PrintArea 写非法地址会抛错并被逐项记账成 False，用户在日志里才看得到；
        面板这一层先给个肉眼可见的提示，避免「填了没生效」还得翻日志。
        """
        try:
            edit = getattr(self, "_xlsx_selection", None)
            if edit is None:
                return
            text = edit.text().strip()
            if not text:
                edit.setStyleSheet("")
                return
            try:
                import xlsx_printer as _xp      # 延迟 import：与面板其它地方同一口径
                ok = _xp.is_selection_address(text)
            except Exception:  # noqa: BLE001 —— 判不了就别乱涂红
                ok = True
            edit.setStyleSheet("" if ok else "QLineEdit { border: 1px solid #e64553; }")
        except Exception:
            _GUI.logger.debug("表格版式：选定区域地址校验提示失败", exc_info=True)

    def _on_xlsx_selection_edited(self, *_args):
        """地址框文本变化 → 只刷新合法性提示（写回在 editingFinished，别每敲一字就存盘）。"""
        self._mark_xlsx_selection_state()

    def _on_xlsx_selection_committed(self):
        """地址框编辑完成（失焦/回车）→ 校验提示 + 落到选中任务。"""
        self._mark_xlsx_selection_state()
        self._auto_apply_edit()

    def _on_xlsx_follow_default(self):
        """「跟随默认」：清掉这些任务自己的版式设置，改用全局默认（标记待应用）。"""
        try:
            if self._is_current_tab_frozen():
                return
            rows = self._selected_rows()
            jobs = self._get_current_jobs()
            sheet_rows = [r for r in rows
                          if r < len(jobs) and self._job_is_spreadsheet(jobs[r])]
            if not sheet_rows:
                return
            _changed = []
            for r in sheet_rows:
                job = jobs[r]
                if dict(getattr(job, "xlsx_options", {}) or {}):
                    job.xlsx_options = {}
                    job.render_dirty = True       # 旧版式的 PDF 待作废（0.1：不当场重导）
                    _changed.append(r)
            self._set_current_jobs(jobs)
            self._on_table_selection()       # 面板重填成"跟随默认"后的值
            if _changed:
                for _r in _changed:
                    if 0 <= _r < len(jobs):
                        try:
                            self._fill_table_row(_r, jobs[_r])
                        except Exception:
                            _GUI.logger.debug("重画待应用行失败", exc_info=True)
                self._log(f"⟳ 已回到默认版式（{len(_changed)} 个表格待重新导出）："
                          f"点「⟳ 应用并重新转换」或直接开始打印")
        except Exception as e:
            _GUI.logger.debug(f"表格版式：恢复默认失败: {e}", exc_info=True)

    def _on_xlsx_reconvert_clicked(self):
        """「⟳ 应用并重新转换」：按当前版式重导表格，刷新页数/方向/费用（2026-12-01）。"""
        try:
            if self._is_current_tab_frozen():
                self._log("⚠ 标签页已固定（这一单正在打印），不能再改版式")
                return 0
            jobs = self._get_current_jobs()
            _dirty = [r for r, j in enumerate(jobs)
                      if getattr(j, "render_dirty", False) and self._job_is_spreadsheet(j)]
            rows = _dirty or [r for r in self._selected_rows()
                              if r < len(jobs) and self._job_is_spreadsheet(jobs[r])]
            if not rows:
                self._log("表格版式没有改动，不需要重新转换")
                return 0
            started = self._restart_convert_for_render_change({self._current_tab: set(rows)})
            if not started:
                self._log("⚠ 没有启动重新转换（文件路径缺失或已在转换中）")
            return started
        except Exception as e:
            _GUI.logger.debug(f"表格版式：重新转换失败: {e}", exc_info=True)
            return 0

    def _sync_xlsx_panel(self, jobs=None, rows=None, frozen: bool = False):
        """按选区同步表格版式面板：显隐 / 填值 / 启停（填值不写回，灰着的不写回）。"""
        try:
            if not hasattr(self, "_xlsx_box"):
                return
            if jobs is None:
                jobs = self._get_current_jobs()
            if rows is None:
                rows = self._selected_rows()
            sheet_jobs = self._spreadsheet_jobs(jobs, rows)
            show = bool(sheet_jobs)
            # 记一份"面板此刻该不该出现"的状态：`isVisible()` 在主窗口还没 show、或父控件被
            # 折叠时是 False，靠它判"能不能写回"会误判（该写的没写 / 不该写的写了）。
            self._xlsx_panel_shown = show
            for w in (self._xlsx_sep_top, self._xlsx_box, self._xlsx_sep_bottom):
                w.setVisible(show)
            # 这块的出现/消失会改变面板内容的最小宽度 ⇒ 面板最小宽度跟着重算，
            # 否则最窄时（或非表格文件时）纵向滚动条/横向滚动条判断会对不上。
            self._sync_edit_panel_min_width()
            if not show:
                return
            opts = self._effective_xlsx_options(sheet_jobs[0])
            # 依次载入（每个控件都 blockSignals：只展示，不触发写回）
            for key, sp in (self._xlsx_margins or {}).items():
                sp.blockSignals(True)
                sp.setValue(float(opts.get(key, 1.0) or 0.0))
                sp.blockSignals(False)
            for widget, key, lo, hi in ((self._xlsx_header, "header_cm", 0.0, 10.0),
                                        (self._xlsx_footer, "footer_cm", 0.0, 10.0)):
                widget.blockSignals(True)
                widget.setValue(max(lo, min(hi, float(opts.get(key, 0.0) or 0.0))))
                widget.blockSignals(False)
            self._xlsx_paper.blockSignals(True)
            self._xlsx_paper.setCurrentIndex(
                _GUI._index_of(_GUI.PAPER_SIZES, str(opts.get("paper", _GUI.DEFAULT_PAPER_SIZE))))
            self._xlsx_paper.blockSignals(False)
            self._xlsx_orientation.blockSignals(True)
            self._xlsx_orientation.setCurrentIndex(
                _GUI._index_of(_GUI.ORIENTATION_VALUES, str(opts.get("orientation", "portrait"))))
            self._xlsx_orientation.blockSignals(False)
            self._xlsx_center_h.blockSignals(True)
            self._xlsx_center_h.setChecked(bool(opts.get("center_h", True)))
            self._xlsx_center_h.blockSignals(False)
            self._xlsx_center_v.blockSignals(True)
            self._xlsx_center_v.setChecked(bool(opts.get("center_v", False)))
            self._xlsx_center_v.blockSignals(False)
            self._xlsx_fit.blockSignals(True)
            self._xlsx_fit.setCurrentIndex(_GUI._index_of(_GUI.FIT_VALUES, str(opts.get("fit", "cols"))))
            self._xlsx_fit.blockSignals(False)
            self._xlsx_scale.blockSignals(True)
            self._xlsx_scale.setValue(int(max(10, min(400, int(opts.get("scale", 100) or 100)))))
            self._xlsx_scale.blockSignals(False)
            self._xlsx_range.blockSignals(True)
            self._xlsx_range.setCurrentIndex(
                _GUI._index_of(_GUI.XLSX_RANGE_VALUES, str(opts.get("print_range", "active"))))
            self._xlsx_range.blockSignals(False)
            # 选定区域地址（"A1:F20" / "Sheet1!A1:F20"）：只展示，不写回；可用性见
            # _sync_xlsx_selection_enabled（选了「选定区域」才亮）。
            self._xlsx_selection.blockSignals(True)
            self._xlsx_selection.setText(str(opts.get("selection") or ""))
            self._xlsx_selection.blockSignals(False)
            # 工作表：先把列表重填成这个文件里真实存在的表（含已存但已不存在的旧名字），
            # 再选中任务存的那张。blockSignals 保证只展示、不触发写回。
            self._sync_xlsx_worksheet_items(sheet_jobs[0], str(opts.get("worksheet") or ""))

            _enable = not frozen
            for w in (getattr(self, "_xlsx_widgets", None) or []):
                w.setEnabled(_enable)
            self._sync_xlsx_scale_enabled()
            self._sync_xlsx_selection_enabled()
        except Exception as e:
            _GUI.logger.debug(f"表格版式面板同步失败: {e}", exc_info=True)

    # ── 演示文稿版式面板（2026-12 用户需求：打印板式与讲义配置）────────────────
    # 与表格版式同一套范式：面板只收集参数，真正的导出由 ppt_printer 在**临时副本**上做，
    # 用户源文件一个字节都不动；任务自己的 ppt_options 为空 = 跟随全局默认。
    def _job_is_presentation(self, job) -> bool:
        """该任务是不是演示文稿文件（.ppt/.pptx/.dps）。"""
        fp = getattr(job, "file_path", "") or ""
        return os.path.splitext(fp)[1].lower() in (".ppt", ".pptx", ".dps")

    def _presentation_jobs(self, jobs, rows) -> list:
        """选区里的演示文稿任务（按行号升序）。"""
        return [j for j in self._selection_jobs(jobs, rows) if self._job_is_presentation(j)]

    def _effective_ppt_options(self, job) -> dict:
        """该任务实际生效的演示文稿版式（任务自己的 > 全局默认），归一后的完整 dict。

        返回的是 **task_options 口径**（ppt_layout / ppt_slides_per_page / …），
        与 `_effective_xlsx_options` 一致；转成引擎口径用 `task_options_to_ppt_options`。
        """
        base = self._config.task_options()
        merged = dict(base)
        own = getattr(job, "ppt_options", {}) or {}
        if isinstance(own, dict):
            for k, v in own.items():
                if k in _GUI.PPT_OPTION_KEYS:
                    merged["ppt_" + k] = v
        return _GUI.normalize_task_options(merged)

    def _ppt_panel_values(self) -> dict:
        """面板控件当前值 → ppt_printer 认的那一组键（纯读，不写任何状态）。

        UI 合并「幻灯片」与「讲义」：面板选「幻灯片」且每页 1 张 → layout="slides"；
        面板选「幻灯片」且每页 2/3/4/6/9 张 → layout="handouts"。
        """
        panel_layout = _GUI.PPT_LAYOUT_PANEL_VALUES[
            _GUI._index_of(_GUI.PPT_LAYOUT_PANEL_LABELS, self._ppt_layout.currentText())]
        spp = _GUI.PPT_SLIDES_PER_PAGE_VALUES[_GUI._index_of(
            _GUI.PPT_SLIDES_PER_PAGE_LABELS, self._ppt_spp.currentText())]
        order = _GUI.PPT_ORDER_VALUES[_GUI._index_of(_GUI.PPT_ORDER_LABELS, self._ppt_order.currentText())]
        ori_cb = getattr(self, "_ppt_orientation", None)
        orientation = (_GUI.PPT_ORIENTATION_VALUES[
            _GUI._index_of(_GUI.PPT_ORIENTATION_LABELS, ori_cb.currentText())]
            if ori_cb is not None else "auto")
        if panel_layout == "slides":
            layout = "slides" if int(spp) == 1 else "handouts"
        else:
            layout = panel_layout
        return {
            "layout": layout,
            "slides_per_page": int(spp),
            "handout_order": order,
            "handout_orientation": orientation,
            "frame_slides": bool(self._ppt_frame.isChecked()),
            "print_hidden": bool(self._ppt_hidden.isChecked()),
        }

    def _sync_ppt_controls(self):
        """版式动态显隐与可用性（PowerPoint 风格合并幻灯片/讲义）：
        · 幻灯片 + 1 张：显示「每页幻灯片数」「加框」「打印隐藏幻灯片」，隐藏「排列顺序」「纸张方向」；
        · 幻灯片 + 2/3 张：显示「每页幻灯片数」「纸张方向」「加框」「打印隐藏幻灯片」，隐藏「排列顺序」；
        · 幻灯片 + 4/6/9 张：显示「每页幻灯片数」「排列顺序」「纸张方向」「加框」「打印隐藏幻灯片」；
        · 备注页：隐藏「每页幻灯片数」「排列顺序」，显示「纸张方向」「加框」「打印隐藏幻灯片」；
        · 大纲：仅显示「纸张方向」，隐藏其余项。
        """
        try:
            panel_layout = _GUI.PPT_LAYOUT_PANEL_VALUES[
                _GUI._index_of(_GUI.PPT_LAYOUT_PANEL_LABELS, self._ppt_layout.currentText())]
            spp = int(_GUI.PPT_SLIDES_PER_PAGE_VALUES[_GUI._index_of(
                _GUI.PPT_SLIDES_PER_PAGE_LABELS, self._ppt_spp.currentText())])
            _shown = bool(getattr(self, "_ppt_panel_shown", False))
            _panel_on = bool(_shown and self._ppt_layout.isEnabled())
            _is_slides = (panel_layout == "slides")
            _show_order = _is_slides and (spp in (4, 6, 9))
            _show_ori = (_is_slides and spp > 1) or (panel_layout in ("notes", "outline"))
            _slide_opts = panel_layout in ("slides", "notes")
            _pform = getattr(self, "_pform", None)
            self._set_form_row_visible(_pform, self._ppt_spp, _shown and _is_slides)
            self._set_form_row_visible(_pform, self._ppt_order, _shown and _show_order)
            ori_cb = getattr(self, "_ppt_orientation", None)
            if ori_cb is not None:
                self._set_form_row_visible(_pform, ori_cb, _shown and _show_ori)
                ori_cb.setEnabled(_panel_on and _show_ori)
            self._set_form_row_visible(_pform, self._ppt_frame, _shown and _slide_opts)
            self._set_form_row_visible(_pform, self._ppt_hidden, _shown and _slide_opts)
            self._ppt_spp.setEnabled(_panel_on and _is_slides)
            self._ppt_order.setEnabled(_panel_on and _show_order)
            self._ppt_frame.setEnabled(_panel_on and _slide_opts)
            self._ppt_hidden.setEnabled(_panel_on and _slide_opts)
        except Exception:
            _GUI.logger.debug("演示文稿版式：联动刷新失败", exc_info=True)

    def _on_ppt_layout_changed(self, *_args):
        """打印内容切换 → 同步子控件显隐，再把面板值落到任务上。"""
        try:
            self._sync_ppt_controls()
        except Exception:
            _GUI.logger.debug("演示文稿版式：联动失败", exc_info=True)
        self._auto_apply_edit()

    def _on_ppt_spp_changed(self, *_args):
        """每页幻灯片数切换 → 动态显隐排列顺序（4/6/9 张）与纸张方向（>1 张），再落到任务上。"""
        try:
            self._sync_ppt_controls()
        except Exception:
            _GUI.logger.debug("演示文稿版式：每页张数联动失败", exc_info=True)
        self._auto_apply_edit()

    def _on_ppt_follow_default(self):
        """「跟随默认」：清掉这些任务自己的演示文稿版式，改用全局默认。"""
        try:
            if self._is_current_tab_frozen():
                return
            rows = self._selected_rows()
            jobs = self._get_current_jobs()
            ppt_rows = [r for r in rows
                        if r < len(jobs) and self._job_is_presentation(jobs[r])]
            if not ppt_rows:
                return
            _changed = []
            for r in ppt_rows:
                job = jobs[r]
                if dict(getattr(job, "ppt_options", {}) or {}):
                    job.ppt_options = {}
                    job.render_dirty = True
                    _changed.append(r)
            self._set_current_jobs(jobs)
            self._on_table_selection()
            if _changed:
                for _r in _changed:
                    if 0 <= _r < len(jobs):
                        try:
                            self._fill_table_row(_r, jobs[_r])
                        except Exception:
                            _GUI.logger.debug("重画待应用行失败", exc_info=True)
                self._log(f"⟳ 已回到默认演示文稿版式（{len(_changed)} 个待重新导出）："
                          f"点「⟳ 应用并重新转换」或直接开始打印")
        except Exception as e:
            _GUI.logger.debug(f"演示文稿版式：恢复默认失败: {e}", exc_info=True)

    def _on_ppt_reconvert_clicked(self):
        """「⟳ 应用并重新转换」：按当前演示文稿版式重导，刷新页数/方向/费用。"""
        try:
            if self._is_current_tab_frozen():
                self._log("⚠ 标签页已固定（这一单正在打印），不能再改版式")
                return 0
            jobs = self._get_current_jobs()
            _dirty = [r for r, j in enumerate(jobs)
                      if getattr(j, "render_dirty", False) and self._job_is_presentation(j)]
            rows = _dirty or [r for r in self._selected_rows()
                              if r < len(jobs) and self._job_is_presentation(jobs[r])]
            if not rows:
                self._log("演示文稿版式没有改动，不需要重新转换")
                return 0
            started = self._restart_convert_for_render_change({self._current_tab: set(rows)})
            if not started:
                self._log("⚠ 没有启动重新转换（文件路径缺失或已在转换中）")
            return started
        except Exception as e:
            _GUI.logger.debug(f"演示文稿版式：重新转换失败: {e}", exc_info=True)
            return 0

    def _sync_ppt_panel(self, jobs=None, rows=None, frozen: bool = False):
        """按选区同步演示文稿版式面板：显隐 / 填值 / 启停（填值不写回，灰着的不写回）。"""
        try:
            if not hasattr(self, "_ppt_box"):
                return
            if jobs is None:
                jobs = self._get_current_jobs()
            if rows is None:
                rows = self._selected_rows()
            ppt_jobs = self._presentation_jobs(jobs, rows)
            show = bool(ppt_jobs)
            self._ppt_panel_shown = show
            for w in (self._ppt_sep_top, self._ppt_box, self._ppt_sep_bottom):
                w.setVisible(show)
            self._sync_edit_panel_min_width()
            if not show:
                return
            opts = self._effective_ppt_options(ppt_jobs[0])
            _raw_layout = str(opts.get("ppt_layout", "slides"))
            _panel_layout = "slides" if _raw_layout in ("slides", "handouts") else _raw_layout
            _shown_spp = 1 if _raw_layout == "slides" else int(opts.get("ppt_slides_per_page") or 4)
            self._ppt_layout.blockSignals(True)
            self._ppt_layout.setCurrentIndex(
                _GUI._index_of(_GUI.PPT_LAYOUT_PANEL_VALUES, _panel_layout))
            self._ppt_layout.blockSignals(False)
            self._ppt_spp.blockSignals(True)
            self._ppt_spp.setCurrentIndex(_GUI._index_of(
                _GUI.PPT_SLIDES_PER_PAGE_VALUES, _shown_spp))
            self._ppt_spp.blockSignals(False)
            self._ppt_order.blockSignals(True)
            self._ppt_order.setCurrentIndex(_GUI._index_of(
                _GUI.PPT_ORDER_VALUES, str(opts.get("ppt_handout_order", "horizontal"))))
            self._ppt_order.blockSignals(False)
            ori_cb = getattr(self, "_ppt_orientation", None)
            if ori_cb is not None:
                ori_cb.blockSignals(True)
                ori_cb.setCurrentIndex(_GUI._index_of(
                    _GUI.PPT_ORIENTATION_VALUES, str(opts.get("ppt_handout_orientation", "auto"))))
                ori_cb.blockSignals(False)
            self._ppt_frame.blockSignals(True)
            self._ppt_frame.setChecked(bool(opts.get("ppt_frame_slides", False)))
            self._ppt_frame.blockSignals(False)
            self._ppt_hidden.blockSignals(True)
            self._ppt_hidden.setChecked(bool(opts.get("ppt_print_hidden", False)))
            self._ppt_hidden.blockSignals(False)
            _enable = not frozen
            for w in (getattr(self, "_ppt_widgets", None) or []):
                w.setEnabled(_enable)
            self._sync_ppt_controls()
        except Exception as e:
            _GUI.logger.debug(f"演示文稿版式面板同步失败: {e}", exc_info=True)

    def _on_simplex_toggled(self, checked: bool):
        """「封面单独打印」勾选框 → 显隐页列表 + 落盘到选中任务。

        为什么勾上时默认填 "1"：这个功能 99% 的用法就是"第 1 页封面单面"（2026-11-02
        用户原话）。留一个空列表会让"勾了但没生效"变成静默失败 —— 勾上就是"要单面打第 1 页"，
        想改别的页直接覆盖即可。
        """
        rows = sorted(set(idx.row() for idx in self._table.selectedIndexes()))
        if not rows or self._is_current_tab_frozen():
            self._on_table_selection()      # 回滚到事实（冻结/无选区时不允许改）
            return
        if checked:
            if not self._edit_simplex_pages.get_ranges().strip():
                self._edit_simplex_pages.set_ranges("1")
            self._edit_simplex_pages.setVisible(True)
        else:
            self._edit_simplex_pages.setVisible(False)
        self._auto_apply_edit()

    def _on_remark_edited(self):
        """备注编辑 → 写入当前标签页（订单级）并保存（≤100 字）。
        不依赖选中任务、不依赖是否有文件；冻结（打印后固定）标签页锁定。
        同时同步到该标签页全部 job.remark（封面页/上报按 job 读取的兼容层）。"""
        if self._is_current_tab_frozen():
            return
        text = self._edit_remark.toPlainText()[:100]
        if self._edit_remark.toPlainText() != text:
            self._edit_remark.blockSignals(True)
            self._edit_remark.setPlainText(text)
            self._edit_remark.blockSignals(False)
        tab = self._config.tabs.get(self._current_tab)
        if not tab:
            return
        if tab.remark != text:
            tab.remark = text
        # 同步到 job（封面/上报读取 job.remark 的兼容层）
        changed = any(getattr(j, 'remark', '') != text for j in tab.jobs)
        if changed:
            for j in tab.jobs:
                j.remark = text
        if tab.remark != text or changed:
            self._save_config()

    def _load_remark_editor(self, tab=None):
        """加载当前标签页备注到编辑框（标签页级字段）；冻结或云端订单时锁定编辑。
        标签页切换 / 云端任务到达 / 打印完成冻结时调用。
        备注区高度由垂直分隔条（v_splitter）拖拽控制，不在此处做固定高度自适应。"""
        if not hasattr(self, '_edit_remark'):
            return
        tab = tab if tab is not None else self._config.tabs.get(self._current_tab)
        is_frozen = tab.frozen if tab else False
        # 云端订单的备注来自下单方：任务添加到标签页后即锁定只读，不允许本地修改
        is_cloud = self._is_cloud_order_tab(tab)
        locked = is_frozen or is_cloud
        self._label_remark.setEnabled(not locked)
        self._label_remark.setText(
            "订单备注（选填，最多 100 字；云端订单自动同步）" if not is_cloud
            else "云端订单备注（来自下单方，只读）")
        self._edit_remark.setEnabled(not locked)
        remark = tab.remark if tab else ""
        if self._edit_remark.toPlainText() != remark:
            self._edit_remark.blockSignals(True)
            self._edit_remark.setPlainText(remark)
            self._edit_remark.blockSignals(False)

    def _auto_apply_edit(self):
        """编辑面板参数变更 → 自动应用到选中的行并保存。

        多选（Ctrl/Shift/拖框）时**整片选区一起应用**：面板显示的是选区第一行的值，
        改一次作用到全部选中行 —— 否则会「看着 3 个文件被选中却只改了 1 个」（多选是
        本版新开的入口，这里必须同一口径，不然就是个静默的半成品操作）。

        但**灰着的控件一律不写回**：双面（选区含图片/单页文件）与页码范围（多选）会被
        `_on_table_selection` 禁用，此时面板往往是被迫显示第一行的值 —— 照写下去等于
        改了用户根本没点过的参数（见下方 duplex_editable / range_editable）。
        """
        if self._is_current_tab_frozen():
            return
        rows = sorted(set(idx.row() for idx in self._table.selectedIndexes()))
        if not rows:
            return
        jobs = self._get_current_jobs()

        # 控件值只读一次（下面所有选中行共用同一组值）
        copies = self._edit_copies.value()
        duplex_on = self._edit_duplex.currentIndex() == 0
        duplex_mode = "short-edge" if self._edit_duplex_mode.currentIndex() == 1 else "long-edge"
        _cm_cb = getattr(self, "_edit_color_mode", None)
        _cm_idx = int(_cm_cb.currentIndex()) if _cm_cb is not None else 0
        color_mode = (_GUI.COLOR_MODE_VALUES[_cm_idx]
                      if 0 <= _cm_idx < len(_GUI.COLOR_MODE_VALUES) else _GUI.COLOR_MODE_DEFAULT)
        _col_cb = getattr(self, "_edit_collate", None)
        collate_val = (int(_col_cb.currentIndex()) == 0) if _col_cb is not None else True
        _nup_cb = getattr(self, "_edit_nup", None)
        _nup_idx = int(_nup_cb.currentIndex()) if _nup_cb is not None else 0
        pages_per_sheet = (_GUI.NUP_PANEL_VALUES[_nup_idx]
                           if 0 <= _nup_idx < len(_GUI.NUP_PANEL_VALUES) else 1)
        nup_editable = bool(getattr(self, "_nup_usable", False))
        collate_editable = bool(getattr(self, "_collate_usable", False))
        img_ori = {0: "auto", 1: "landscape", 2: "portrait"}.get(
            self._edit_img_orientation.currentIndex(), "auto")
        ranges_valid = self._edit_page_range.is_valid()
        ranges_str = ",".join(
            inp.text().strip() for inp in self._edit_page_range._inputs
            if inp.text().strip()) if ranges_valid else ""
        engine_kind = getattr(self, "_engine_dropdown_kind", "")
        md_engine_sel = None
        if engine_kind == "word":
            engine = _GUI.ENGINE_BY_INDEX.get(self._edit_engine.currentIndex())
        elif engine_kind == "ppt":
            engine = _GUI.PPT_ENGINE_BY_INDEX.get(self._edit_engine.currentIndex())
        elif engine_kind == "md":
            engine = None
            _md_vals = getattr(self, "_md_engine_dropdown_values", None) or list(_GUI.TASK_OPTION_MD_ENGINES)
            _idx_md = self._edit_engine.currentIndex()
            if 0 <= _idx_md < len(_md_vals):
                md_engine_sel = _md_vals[_idx_md]
        else:
            engine = None   # 混合项 / 只读标签 / 已隐藏
        dpi_map = {0: 0, 1: 200, 2: 300, 3: 400, 4: 600}
        dpi = dpi_map.get(self._edit_dpi.currentIndex(), 0)
        # 封面单独打印：**灰着的不写回**（多选/图片/冻结时控件是灰的，面板值没有共同含义）
        simplex_on = bool(self._edit_simplex.isChecked())
        simplex_valid = self._edit_simplex_pages.is_valid()
        simplex_str = ",".join(
            inp.text().strip() for inp in self._edit_simplex_pages._inputs
            if inp.text().strip()) if simplex_valid else ""
        # 表格版式（2026-11）：面板在显示且没被灰掉时才读——灰着的不写回。
        # 用 `_xlsx_panel_shown`（_sync_xlsx_panel 写的状态）而不是 isVisible()，理由见那里。
        _xlsx_visible = bool(getattr(self, "_xlsx_panel_shown", False))
        xlsx_new = self._xlsx_panel_values() if _xlsx_visible else None
        xlsx_default = _GUI.task_options_to_print_options(self._config.task_options())
        # 演示文稿版式（2026-12）：与表格同一规则 —— 面板显示且没被灰掉时才读。
        _ppt_visible = bool(getattr(self, "_ppt_panel_shown", False))
        ppt_new = self._ppt_panel_values() if _ppt_visible else None
        ppt_default = _GUI.task_options_to_ppt_options(self._config.task_options())

        applied = []
        # 转换引擎被改过的行（行号, 旧引擎）：循环结束后按新引擎重新转 PDF。
        # 只记**真的变了**的行 —— 改份数/双面也会走到这里，不记就会每次面板变动都重转一遍。
        engine_switched: list[tuple[int, str]] = []
        # 2026-11-06：改了「会进 PDF 的渲染参数」的行（图片方向 / 表格版式）。
        # 旧写法只把 cached_pdf 清空、等下次打印才重渲染，于是表格里的页数/方向/费用
        # 一直停在旧值（用户现场：「右侧面板改了图片方向，文件列表的方向没变，但打印是对的」）。
        render_changed: list[int] = []
        # 控件可用性按**整片选区**判定（与 _on_table_selection / _selection_traits 同一口径）：
        # · 选区里有图片/单页文件 → 双面控件是灰的 ⇒ **绝不能**按面板值写 duplex：面板此时被迫
        #   显示「单面」，照写会把同批的多页文件静默改成单面（改了用户没点过的参数）。
        # · 多选 → 页码范围整体禁用 ⇒ 不写 page_range（同一个范围对页数不同的文件没有共同含义）。
        multi, any_img, any_single = self._selection_traits(jobs, rows)
        duplex_editable = not (any_img or any_single)
        # 「双面模式」还要看**面板当前选的是不是双面**：单面打印 ⇒ 灰掉（没有翻转方式可言），
        # 且用户刚在「单/双面」上切换过值 ⇒ 必须在这里立刻重算，否则会停在
        # 「单面打印 + 长边翻转亮着」的矛盾状态（2026-10-23 用户截图）。返回值 = 下拉可用，
        # 灰着时它的值**不写回**（与图片/单页文件同一口径：灰着的不碰）。
        mode_editable = self._sync_duplex_mode_availability(duplex_editable)
        # 提示行（分两趟打印 · 中途需翻纸）与「封面单独打印」同理随「单/双面」收起/恢复
        self._update_duplex_label()
        range_editable = not multi
        self._range_usable = range_editable and not any_img
        # 封面单独打印的显隐与可用性跟着「单/双面」与「页码范围」联动
        simplex_editable = self._sync_simplex_availability()
        # 引擎：只有下拉真的停在某个具体引擎且与选区文件类型匹配时才写回
        sel_jobs_apply = self._selection_jobs(jobs, rows)
        engine_editable = (
            engine_kind == "word" and engine is not None
            and any(self._job_is_word(j) for j in sel_jobs_apply))
        ppt_engine_editable = (
            engine_kind == "ppt" and engine is not None
            and any(self._job_is_presentation(j) for j in sel_jobs_apply))
        md_engine_editable = (
            engine_kind == "md" and md_engine_sel is not None
            and any(self._job_is_markdown(j) for j in sel_jobs_apply))
        for row in rows:
            if row >= len(jobs):
                continue
            job = jobs[row]
            applied.append(row)

            job.copies = copies
            job.color_mode = color_mode
            if collate_editable:
                job.collate = bool(collate_val)
            if nup_editable and self._job_nup_applies(job):
                job.pages_per_sheet = int(pages_per_sheet)

            # 页码范围（RangeListWidget 仅校验通过才发 rangesChanged；
            # 此处再校验一次，非法输入时不写入，保留原值，避免被其他控件联动覆盖）
            if ranges_valid and range_editable:
                job.page_range = ranges_str

            # 图片/单页文件（含 N-up 拼版后仅 1 版）：双面无意义，固定单面（避免被禁用的双面控件残留值误写）
            is_img = bool(job.file_path) and os.path.splitext(job.file_path)[1].lower() in self.IMAGE_EXTS
            single_page = self._job_is_single_page(job)
            if is_img or single_page:
                job.duplex = "off"
            elif duplex_editable:
                job.duplex = "on" if duplex_on else "off"
                # 双面模式下拉**灰着**（当前选的是单面打印）⇒ 不写回：翻转方式与单面无关，
                # 各文件原来的值原样保留（下次改回双面时还是它自己那一档）。
                if mode_editable:
                    job.duplex_mode = duplex_mode
            # else：双面控件灰着（选区含图片/单页）→ 这一行的双面设置原样保留

            # 封面单独打印（2026-11-02）：只有"这份文件确实按双面打"时才有意义 ——
            # 单面文件本来就是一页一张纸。取消勾选只关开关、**保留已填的页**，
            # 再勾回来还是原来那几页（与「排除末尾空白页」的 blank_undo_range 同思路）。
            _sx_editable = simplex_editable and job.duplex == "on"
            job.simplex_enabled = bool(simplex_on and _sx_editable and simplex_valid)
            if simplex_str and _sx_editable:
                job.simplex_pages = simplex_str

            # 图片方向（仅图片可用）：方向变了 ⇒ 旧 PDF 作废 + 按新方向重转。
            # 只清 cached_pdf 不够：列表里的「方向/页数/费用」都是转换结果回写的，
            # 不重转就一直显示旧方向（2026-11-06 用户现场），故记进 render_changed。
            if is_img:
                if img_ori != getattr(job, 'image_orientation', 'auto'):
                    job.image_orientation = img_ori
                    job.cached_pdf = ""   # 旧方向 PDF 失效
                    render_changed.append(row)

            # 引擎（Word / 演示文稿 / Markdown 各自按对应引擎表写回；其余格式不写回）
            _job_ext = os.path.splitext(job.file_path)[1].lower() if job.file_path else ""
            is_word = _job_ext in (".doc", ".docx", ".wps", ".rtf")
            is_ppt = _job_ext in (".ppt", ".pptx", ".dps")
            is_md = _job_ext in (".md", ".markdown")
            if is_word and engine_editable:
                if (job.engine or "") != engine:
                    # 引擎换了 ⇒ 已转好的 PDF 是旧引擎的产物，必须作废重转（见下方方法）
                    engine_switched.append((row, job.engine or ""))
                job.engine = engine
            elif is_ppt and ppt_engine_editable:
                if not (_job_ext == ".dps" and engine == "powerpoint"):
                    _old_ppt_eng = self._resolve_engine(job)
                    if _old_ppt_eng != engine:
                        engine_switched.append((row, _old_ppt_eng))
                    job.engine = engine
            elif is_md and md_engine_editable:
                _old_md_eng = self._effective_md_engine(job)
                if _old_md_eng != md_engine_sel:
                    engine_switched.append((row, _old_md_eng))
                job.md_engine = md_engine_sel

            # DPI
            job.dpi = dpi

            # 表格版式：只写表格文件（同一片选区里混着 docx 时别把版式塞给它们）。
            # 值恰好等于全局默认 ⇒ 存 {}（继续"跟随默认"，将来改默认它也跟着走）。
            # 版式真的变了 ⇒ **只置 render_dirty，不当场重转**（2026-12-01 用户需求）：
            # 页边距是可拖的数字框，拖一次就作废旧 PDF 重导一次整表 ⇒ 大表几秒一次、
            # 日志刷屏；更要命的是用户"改完再改回去"要白转两遍。真正的重导交给
            # 「⟳ 应用并重新转换」按钮，或下一次「开始打印」前静默补一次
            # （见 `_apply_render_dirty_gate`），页数列先用 ⟳ 标记提示"待应用"。
            if xlsx_new is not None and self._job_is_spreadsheet(job):
                _before = _GUI.task_options_to_print_options(self._effective_xlsx_options(job))
                job.xlsx_options = {} if xlsx_new == xlsx_default else dict(xlsx_new)
                _after = _GUI.task_options_to_print_options(self._effective_xlsx_options(job))
                if _after != _before:
                    job.render_dirty = True
            # 演示文稿版式：只写演示文稿文件；值等于全局默认 ⇒ 存 {}（继续跟随默认）；
            # 版式真的变了 ⇒ 只置 render_dirty，等「⟳ 应用并重新转换」或打印前闸门重导。
            if ppt_new is not None and self._job_is_presentation(job):
                _before = _GUI.task_options_to_ppt_options(self._effective_ppt_options(job))
                job.ppt_options = {} if ppt_new == ppt_default else dict(ppt_new)
                _after = _GUI.task_options_to_ppt_options(self._effective_ppt_options(job))
                if _after != _before:
                    job.render_dirty = True

        # 更新表格行显示：**整行重画**（份数/单双面/页码范围/引擎/费用）。
        # 只调 _recalc_row_cost() 会留下「面板 2 份、表格 1 份」的错位（2026-10 现场报的 bug）；
        # 也不能整表 _rebuild_table()：那会清掉选区，多选连点几下「+」就断在第二次。
        for row in applied:
            self._fill_table_row(row, jobs[row])
        self._update_total_cost()
        # 份数/N-up/颜色改动后，立刻同步「对照」「双面」「封面单面」「黑白机彩打提示」的动态显隐
        _m2, _img2, _single2 = self._selection_traits(jobs, rows)
        _dup_u2 = (not _img2) and (not _single2)
        self._duplex_usable = _dup_u2
        self._label_duplex.setVisible(_dup_u2)
        self._edit_duplex.setVisible(_dup_u2)
        self._label_duplex.setEnabled(_dup_u2)
        self._edit_duplex.setEnabled(_dup_u2)
        self._sync_duplex_mode_availability(_dup_u2)
        self._sync_simplex_availability()
        self._sync_collate_availability(jobs, rows)
        self._update_color_hint()
        # 实时保存配置
        self._set_current_jobs(jobs)
        # 引擎切换 ⇒ 按新引擎重新转换（必须在 `_set_current_jobs` 之后：重转回调按
        # file_path 找行，配置先落地才不会把旧 job 写回去）
        if engine_switched:
            self._restart_convert_for_engine_change(engine_switched)
        # 图片方向改了 ⇒ 按新方向重转（页数、方向列、费用都靠它更新）。
        # 表格版式**不在这里**：它只置 `render_dirty`，等按钮或「开始打印」再重导（0.1）。
        if render_changed:
            self._schedule_render_reconvert(render_changed)

    def _schedule_render_reconvert(self, rows, tab_key: str = "") -> None:
        """把「渲染参数变了、需要按新参数重转 PDF」的行排到本轮事件处理结束之后。

        为什么延后一拍（2026-11-06）：这些改动都发生在控件回调里（`_auto_apply_edit`、
        「跟随默认」、「默认任务参数」），当场起转换线程会 ① 与同一个回调里还没跑完的
        `_set_current_jobs` / `_fill_table_row` 抢同一行；② 连点几下「方向/版式」就为
        同一个文件起好几次转换（每个 ConvertWorker 都要拉一次 COM/导出）。延到事件循环
        下一轮后，本轮所有写回都已落盘，多次改动还会合并成一次重转。

        `tab_key` 缺省 = 当前前台标签页；别的标签页的行也能排（转换回调按 tab_key 回写）。
        """
        tk = tab_key or self._current_tab
        pend = dict(getattr(self, "_pending_render_rows", None) or {})
        bucket = set(pend.get(tk) or ())
        for r in (rows or []):
            if isinstance(r, int):
                bucket.add(int(r))
        if bucket:
            pend[tk] = bucket
        self._pending_render_rows = pend
        if getattr(self, "_render_scheduled", False):
            return
        self._render_scheduled = True
        _GUI.QTimer.singleShot(0, self._flush_render_reconvert)

    def _flush_render_reconvert(self) -> int:
        """`_schedule_render_reconvert` 的落地实现：把攒下的行合并成一次重转。"""
        self._render_scheduled = False
        pend = dict(getattr(self, "_pending_render_rows", None) or {})
        self._pending_render_rows = {}
        if not pend:
            return 0
        try:
            return self._restart_convert_for_render_change(pend)
        except Exception:
            _GUI.logger.debug("按新渲染参数重转失败", exc_info=True)
            return 0

    def _restart_convert_for_render_change(self, pending) -> int:
        """改完「进 PDF 的渲染参数」（图片方向 / 表格版式）后按新参数重转。

        `pending`：`{标签页: {行号}}`（前台页由 `_auto_apply_edit` 填，全局默认参数变化时
        才会一次带上多个标签页）。与 `_restart_convert_for_engine_change` 同一形态，
        区别在作废判据：这两类参数都参与缓存 key（图片方向进
        `pdf_cache_key(source_md5, image_orientation, engine)`；表格版式则把 print_options
        一起喂进 xlsx 的缓存查询），新参数 ⇒ 新文件名 ⇒
        `_start_convert_worker` 不会命中旧产物，所以不必像引擎那样判断要不要删文件；
        旧产物留着，改回去还能免重转命中。

        返回真正发起重转的文件数。
        """
        started = 0
        for tab_key in sorted(pending):
            jobs = self._tab_jobs(tab_key)
            _is_current = (tab_key == self._current_tab)
            for row in sorted(pending[tab_key]):
                if not (0 <= row < len(jobs)):
                    continue
                job = jobs[row]
                # 「待应用」标记在这里清掉：调用方（按钮 / 打印前闸门）已经把这批参数
                # 交给转换线程了。失败也不留着 —— 留着会让下一次「开始打印」又排一次
                # 重导、把页面永远卡在"正在转换"；失败由 `_on_convert_finished` 的
                # "页数未知 + 自动重试一次"那条路兜住。
                job.render_dirty = False
                path = getattr(job, "file_path", "") or ""
                if not path:
                    continue
                # 页数归零：重转期间「开始打印」按页数闸门等新结果；前台页顺手重画该行
                # （非前台页的表不是当前这张表，碰 `_fill_table_row` 会写错行）。
                # 图片恒为 1 页，方向改了页数也不会变 ⇒ 不归零，免得列表闪一下 "?"。
                if os.path.splitext(path)[1].lower() not in self.IMAGE_EXTS:
                    job.page_count = 0
                if _is_current:
                    try:
                        self._fill_table_row(row, job)
                    except Exception:
                        _GUI.logger.debug("重画待重转行失败", exc_info=True)
                _from_cloud = _GUI.job_is_from_cloud(job)
                try:
                    self._start_convert_worker(
                        row, path, self._resolve_engine(job),
                        tab_key=tab_key,
                        from_cloud=_from_cloud,
                        allow_cloud_com=bool(_from_cloud and self._cloud_com_allowed(job)),
                    )
                except Exception:
                    _GUI.logger.debug("按新参数重转启动失败: %s", path, exc_info=True)
                    self._log(f"⚠ 重新渲染失败: {os.path.basename(path)}")
                    continue
                started += 1
        if started:
            self._update_total_cost()
            self._log(f"🔄 渲染参数已改，正在重新转换 {started} 个文件")
        return started

    def _apply_render_dirty_gate(self, flat_jobs, tab_key: str, stack_entry,
                                 interactive: bool) -> bool:
        """「表格版式改过但还没重导」⇒ 先静默重导，导完自动续上这次打印（2026-12-01）。

        为什么不在改版式那一刻重导（0.1 之前的口径）：页边距是**可拖的数字框**，拖一次
        就作废旧 PDF 重导一次整表，大表几秒一次、日志刷屏；用户"改完又改回去"等于白转
        两遍。现在只在两个"真的要它生效"的时刻重导：面板上的「⟳ 应用并重新转换」按钮、
        或者这里 —— 用户点「开始打印」的那一刻。

        行为：不弹窗（这台机器要能无人值守）、记下这次打印请求（`_pending_start_after_
        reconvert`），按钮文案变「⏳ 正在按新参数转换…」，转换收尾时由
        `_maybe_resume_pending_start` 自动重新发起。返回 True = 已拦下（调用方按"已受理"
        返回 True，不要再当真去打印）。
        """
        _dirty = [j for j in (flat_jobs or [])
                  if getattr(j, "render_dirty", False)
                  and (self._job_is_spreadsheet(j) or self._job_is_presentation(j))]
        if not _dirty:
            return False
        self._pending_start_after_reconvert = {
            "jobs": list(flat_jobs), "tab_key": tab_key,
            "stack_entry": stack_entry, "interactive": bool(interactive),
        }
        rows = set()
        _tab_jobs = self._tab_jobs(tab_key) or []
        for j in _dirty:
            for i, k in enumerate(_tab_jobs):
                if k is j:
                    rows.add(i)
                    break
            else:
                # 行号对不上（理论不该发生）：不能让它把打印永久挂住，标记就地清掉
                j.render_dirty = False
                _GUI.logger.warning("版式待应用但行号对不上，已忽略: %s",
                               getattr(j, "file_path", ""))
        self._log(f"⟳ {len(_dirty)} 个文件的版式改过还没重导，正在按新参数重新导出"
                  f"（导出完自动开始打印）")
        try:
            self._btn_start.setEnabled(False)
            self._btn_start.setText("⏳ 正在按新参数转换…")
        except (AttributeError, RuntimeError):
            pass
        started = self._restart_convert_for_render_change({tab_key: rows}) if rows else 0
        if not started:
            # 一个都没启动（路径缺失/行号对不上）：不能让打印永远挂着，放开重来。
            self._pending_start_after_reconvert = None
            self._restore_start_button()
            return False
        return True

    def _maybe_resume_pending_start(self) -> None:
        """被 `_apply_render_dirty_gate` 拦下的那次打印：重导完成后自动续上。"""
        pend = getattr(self, "_pending_start_after_reconvert", None)
        if not pend:
            return
        if getattr(self, "_closing", False):
            self._pending_start_after_reconvert = None
            return
        jobs = [j for j in (pend.get("jobs") or []) if j is not None]
        if any(getattr(j, "render_dirty", False) for j in jobs):
            return                      # 还有没派出去的
        for j in jobs:                  # 还有在飞的
            _fp = getattr(j, "file_path", "") or ""
            for _k, _w in list(self._convert_inflight.items()):
                if _k[1] != _fp:
                    continue
                try:
                    if _w.isRunning():
                        return
                except RuntimeError:
                    continue
        self._pending_start_after_reconvert = None
        self._restore_start_button()
        try:
            self._log("▶ 版式重导完成，继续开始打印")
            self._start_print_worker(
                pend.get("jobs") or [], tab_key=pend.get("tab_key") or None,
                stack_entry=pend.get("stack_entry"),
                interactive=bool(pend.get("interactive", True)))
        except Exception:
            _GUI.logger.debug("续上被拦下的打印失败", exc_info=True)

    def _restore_start_button(self) -> None:
        """把「⏳ 正在按新参数转换…」恢复成标签页该有的文案/可用性（冻结、排队都算进去）。"""
        try:
            self._refresh_tab_display()
        except (AttributeError, RuntimeError):
            pass
        except Exception:
            _GUI.logger.debug("恢复开始打印按钮失败", exc_info=True)


    def _selected_rows(self) -> list[int]:
        """表格当前选中的行号（升序、去重）。多选时含全部选中行。"""
        return sorted({idx.row() for idx in self._table.selectedIndexes()})

    def _selected_jobs(self) -> list:
        """选中的任务对象（行号 → job）。越界行跳过。"""
        jobs = self._get_current_jobs()
        return [jobs[r] for r in self._selected_rows() if 0 <= r < len(jobs)]

    def _restore_selection(self, selected_ids) -> None:
        """按 `id(job)` 恢复选区（表格重建后调用；已经不在列表里的 id 跳过）。

        为什么按对象身份而不是行号：移动之后行号必然变了，只有对象本身没变 ——
        用行号恢复会把选区送到"另一个文件"上（多选时尤其明显）。
        """
        sm = self._table.selectionModel()
        model = self._table.model()
        if sm is None or model is None:
            return
        wanted = set(selected_ids or ())
        # 恢复过程会逐行 select ⇒ 每次都是一次 selectionChanged。不压掉的话日志里会先
        # 刷一片"取消选中"再刷一片"选中"，真正有用的只剩最后那句；这里压掉瞬态，
        # 结束时统一记一条「恢复选中」（行号已经是移动后的新位置）。
        self._order_dbg_suppress = int(getattr(self, "_order_dbg_suppress", 0) or 0) + 1
        try:
            sm.clearSelection()
            jobs = self._get_current_jobs()
            first_row = -1
            for r, job in enumerate(jobs):
                if id(job) in wanted:
                    if first_row < 0:
                        first_row = r
                    sm.select(model.index(r, 0),
                              QItemSelectionModel.Select | QItemSelectionModel.Rows)
            if first_row >= 0:
                # 当前行落到块首：接着按 ↑↓ 是"从块首继续走"，与用户直觉一致
                sm.setCurrentIndex(model.index(first_row, 0), QItemSelectionModel.NoUpdate)
        finally:
            self._order_dbg_suppress = max(
                0, int(getattr(self, "_order_dbg_suppress", 1) or 1) - 1)
            self._order_dbg_note_selection()
        self._order_dbg_restored(wanted)
