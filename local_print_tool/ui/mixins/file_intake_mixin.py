# -*- coding: utf-8 -*-
"""MainWindow · 文件入口 Mixin（G11c）：复制合计 / 粘贴·拖放·添加文件 / 暂存批次 / 快捷键分发。

2026-12-22 单文件巨石拆分：自 gui.py MainWindow 纯搬运（方法体零改动）。
依赖契约：只依赖 self（MainWindow 实例状态）与 gui.py 模块级名字（经 _GUI.<name> 动态读取）。
"""
from __future__ import annotations

import os
import time
import paths
from PySide6.QtWidgets import QLineEdit, QComboBox, QAbstractSpinBox, QTextEdit, QPlainTextEdit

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

class FileIntakeMixin:
    """复制合计 / 粘贴·拖放·添加文件 / 暂存批次 / 快捷键分发。"""

    def _on_copy_total(self):
        """复制合计金额到剪贴板（含订单号）。无成员时禁止创建订单。"""
        if not self._has_members():
            self._show_no_member_hint()
            return
        jobs = self._get_current_jobs()
        if not jobs:
            return  # 标签页无文件时不复制价格（首页费等附加费不构成独立价格）
        # 2026-12-20：页数没确认完（统计中 / 转换失败）时，合计只是「≈ 估算价」，
        # 不能复制，更不能先取号把这份错价落成 reserved 预留单。按钮此时虽已灰掉，
        # 但 Ctrl+C 与旧版/外部调用仍会走到这里，所以闸门必须放在处理器里。
        if self._block_price_copy_if_unconfirmed(jobs, "复制价格"):
            return
        order_number = self._ensure_order_number()
        # v4.6：预留完整上报——复制价格后即把文件明细 + 备注 + 价格同步到后端（reserved 非空占位）。
        # 后续添加/修改文件再次复制价格会覆盖；离线时仅本地 -L 号，重连后由换号流程补报。
        if order_number and self._cloud_client and self._cloud_client.is_connected():
            self._upload_reserved_order(order_number)
        text = self._total_label.text()
        # 去掉"合计: "前缀和"≈ "前缀，保留 ¥ 符号
        amount = text.replace("合计: ", "").replace("≈ ", "").strip()
        try:
            # 验证是否为有效金额
            float(amount.replace("¥", ""))
            copy_text = amount
            if order_number:
                copy_text = f"{order_number} — {amount}"
            clipboard = _GUI.QApplication.clipboard()
            clipboard.setText(copy_text)
            if self._copy_total_btn:
                self._copy_total_btn.setText("已复制")
                if hasattr(self, "_is_dark_theme"):
                    from ui.icons import icon_color_for_theme, make_icon
                    self._copy_total_btn.setIcon(make_icon("check", icon_color_for_theme(self._is_dark_theme(), "success"), 15))
                self._copy_total_btn.setEnabled(False)
            if self._copy_total_timer:
                self._copy_total_timer.start(5000)
        except ValueError:
            pass  # 金额无效时不复制

    def _reset_copy_button(self):
        """恢复复制按钮为可点击状态（无文件或页数未确认时保持禁用）。"""
        if self._copy_total_timer and self._copy_total_timer.isActive():
            self._copy_total_timer.stop()
        jobs = self._get_current_jobs()
        has_jobs = bool(jobs)
        ready = has_jobs and not self._unknown_page_count_names(jobs)
        if self._copy_total_btn:
            self._copy_total_btn.setText("复制")
            self._copy_total_btn.setEnabled(ready)
            self._copy_total_btn.setToolTip(
                "页数统计完成后才能复制价格" if (has_jobs and not ready) else
                ("复制合计金额（含订单号，快捷键 Ctrl+C）" if ready else ""))
        if self._copy_detail_btn:
            self._copy_detail_btn.setText("复制计费明细")
            self._copy_detail_btn.setEnabled(ready)
            self._copy_detail_btn.setToolTip(
                "页数统计完成后才能复制计费明细" if (has_jobs and not ready) else
                ("复制计费明细（含订单号，快捷键 Ctrl+Shift+C）" if ready else ""))
        if hasattr(self, "_refresh_ui_icons"):
            self._refresh_ui_icons()

    def _on_toggle_detail(self, checked: bool):
        """展开/收起计费明细复制按钮。"""
        self._copy_detail_btn.setVisible(checked)
        self._detail_toggle_btn.setText("⏶" if checked else "⏷")
        self._detail_toggle_btn.setToolTip("隐藏计费明细" if checked else "展开计费明细")


    def _can_paste_files(self) -> bool:
        """检查剪贴板是否包含可粘贴的文件。"""
        allowed = {".pdf", ".doc", ".docx", ".wps", ".rtf", ".xls", ".xlsx", ".et",
                   ".ppt", ".pptx", ".dps",
                   ".csv", ".txt", ".md",
                   ".jpg", ".jpeg", ".png", ".bmp", ".gif", ".webp"}
        # 1. 来自文件管理器的 URL 列表
        # mimeData() 可能是 None（剪贴板无属主/远程会话/offscreen 平台）——不能直接解引用，
        # 否则右键菜单一弹就崩（本方法在 _build_table_context_menu 里无条件被调用）
        mime = _GUI.QApplication.clipboard().mimeData()
        if mime is not None and mime.hasUrls():
            for url in mime.urls():
                if url.isLocalFile():
                    path = url.toLocalFile()
                    ext = os.path.splitext(path)[1].lower()
                    if ext in allowed and os.path.isfile(path):
                        return True
        # 2. 纯文本路径
        text = _GUI.QApplication.clipboard().text().strip()
        if text:
            for line in text.splitlines():
                line = line.strip().strip('"').strip("'")
                ext = os.path.splitext(line)[1].lower()
                if ext in allowed:
                    return True
        return False

    def _clipboard_paths(self) -> list[str]:
        """剪贴板里的**全部**本地文件路径（文件管理器 URL + 纯文本路径，不按扩展名过滤）。

        S0-09：粘贴 `.html/.htm` 时要给明确拒绝文案，所以先把候选路径全部收上来，
        再由调用方区分「可添加的格式」与「已被永久删除的 HTML」。
        """
        paths: list[str] = []
        mime = _GUI.QApplication.clipboard().mimeData()
        if mime is not None and mime.hasUrls():
            for url in mime.urls():
                if url.isLocalFile():
                    path = url.toLocalFile()
                    if os.path.isfile(path):
                        paths.append(os.path.normpath(path))
        if not paths:
            text = _GUI.QApplication.clipboard().text().strip()
            for line in text.splitlines():
                line = line.strip().strip('"').strip("'")
                if line and os.path.isfile(line):
                    paths.append(os.path.normpath(line))
        return paths

    def _warn_html_unsupported(self, paths: list[str]):
        """S0-09 / D-2：往列表里加 `.html/.htm` 时给明确文案（不静默丢弃）。"""
        if not paths:
            return
        names = "、".join(os.path.basename(p) for p in paths[:5])
        if len(paths) > 5:
            names += f" 等 {len(paths)} 个文件"
        msg = f"{_GUI.HTML_UNSUPPORTED_MSG}\n\n已跳过: {names}"
        self._log("⛔ " + msg.replace("\n", " "))
        _GUI.QMessageBox.warning(self, "不支持 HTML 文件", msg)

    def _on_paste_files(self):
        """从剪贴板粘贴文件，支持文件管理器复制和纯文本路径。"""
        allowed = {".pdf", ".doc", ".docx", ".wps", ".rtf", ".xls", ".xlsx", ".et",
                   ".ppt", ".pptx", ".dps",
                   ".csv", ".txt", ".md",
                   ".jpg", ".jpeg", ".png", ".bmp", ".gif", ".webp"}
        files: list[str] = []
        # S0-09：HTML 已永久不支持 —— 单独收集，给明确提示而不是默默忽略
        html_paths = [
            p for p in self._clipboard_paths()
            if os.path.splitext(p)[1].lower() in (".html", ".htm")
        ]

        # 1. 优先处理文件管理器复制的 URL 列表（mimeData 可能为 None，同 _can_paste_files）
        mime = _GUI.QApplication.clipboard().mimeData()
        if mime is not None and mime.hasUrls():
            for url in mime.urls():
                if url.isLocalFile():
                    path = url.toLocalFile()
                    ext = os.path.splitext(path)[1].lower()
                    if ext in allowed and os.path.isfile(path):
                        files.append(os.path.normpath(path))

        # 2. 降级处理纯文本路径（每行一个）
        if not files:
            text = _GUI.QApplication.clipboard().text().strip()
            for line in text.splitlines():
                line = line.strip().strip('"').strip("'")
                if not line:
                    continue
                ext = os.path.splitext(line)[1].lower()
                if ext in allowed and os.path.isfile(line):
                    files.append(os.path.normpath(line))

        if files:
            self._add_files_to_table(files)
        if html_paths:
            self._warn_html_unsupported(html_paths)
        elif not files:
            _GUI.QMessageBox.information(self, "粘贴", "剪贴板中没有可识别的文件。\n\n"
                                    "请先在文件管理器中复制文件(Ctrl+C)，再来粘贴。\n"
                                    "支持格式: PDF, Word(.doc/.docx/.wps/.rtf), "
                                    "表格(.xls/.xlsx/.et), 演示文稿(.ppt/.pptx/.dps), "
                                    "文本(.txt/.md/.csv), 图片(.jpg/.png/.bmp等)")

    def _on_add_files(self):
        """通过文件对话框添加文件。"""
        file_filter = (
            "所有支持格式 (*.pdf *.doc *.docx *.wps *.rtf *.xls *.xlsx *.et *.csv *.txt *.md"
            " *.ppt *.pptx *.dps *.jpg *.jpeg *.png *.bmp *.gif *.webp);;"
            "PDF (*.pdf);;"
            "Word 文档 (*.doc *.docx *.wps *.rtf);;"
            "表格 (*.xls *.xlsx *.et);;"
            "演示文稿 (*.ppt *.pptx *.dps);;"
            "文本 (*.txt *.md *.csv);;"
            "图片 (*.jpg *.jpeg *.png *.bmp *.gif *.webp);;"
            "所有文件 (*.*)"
        )
        files, _ = _GUI.QFileDialog.getOpenFileNames(self, "添加文件", self._last_dir, file_filter)
        if not files:
            return
        self._last_dir = os.path.dirname(files[0])
        self._add_files_to_table(files)

    def _on_files_dropped(self, files: list[str]):
        """拖放文件到表格。"""
        self._add_files_to_table(files)

    def _add_files_to_table(self, files: list[str]):
        """添加文件到任务列表：主线程只做闸门 + 便宜过滤 + 排队，重活交给后台线程。

        2026-11-17 现场：往窗口里拖一批文件，界面整段假死 —— 复制工作副本（stage_file 是
        shutil.copy2）、PDF 逐页判朝向、栅格化末页查空白、解包 DOCX、算整文件 MD5，全都跑在
        dropEvent 的调用栈里（主线程）。文件一大就是几十秒点不动的窗口。

        现在这里只剩"看一眼后缀、记住是哪个标签页、把活排上队"，耗时与文件大小无关；
        复制与解析在 StageFilesWorker 里（见该类注释）。

        排队而不是拒绝：以前上一批没处理完就 return + 一句"请稍候"，用户再拖一次还是被弹回，
        文件就此丢掉。现在一律入 _staging_queue，按到达顺序一批批发出去。
        """
        if self._is_current_tab_frozen():
            self._log("🔒 该标签页已固定，不可添加文件")
            return
        self._cancel_undo_if_active()
        tab = self._config.tabs.get(self._current_tab)
        if tab is None:
            self._log(f"⚠ 标签页 {self._current_tab} 不存在，文件未添加")
            return
        # HTML/HTM 已移除；表格 (.xls/.xlsx/.et) 与演示文稿 (.ppt/.pptx/.dps) 均支持本地打印
        # （Office/WPS 自己的排版，见 xlsx_printer.py / ppt_printer.py）。
        allowed_types = {
            ".pdf", ".doc", ".docx", ".wps", ".rtf",
            ".xls", ".xlsx", ".et",
            ".ppt", ".pptx", ".dps",
            ".csv",
            ".txt", ".md",
            ".jpg", ".jpeg", ".png", ".bmp", ".gif", ".webp",
        }
        html_rejected: list[str] = []
        picked: list = []
        for f in files:
            if not f:
                continue
            src = os.path.abspath(f)
            if not os.path.isfile(src):
                self._log(f"⚠ 已跳过不存在的文件: {f}")
                continue
            ext = os.path.splitext(src)[1].lower()
            if ext in (".html", ".htm"):
                # S0-09 / D-2：HTML 打印支持**永久删除**。不静默 continue，收上来统一提示
                html_rejected.append(src)
                continue
            if ext not in allowed_types:
                continue
            # 从压缩包拖出来的文件住在解压软件的临时目录里，那个目录只活到这次拖放事件
            # 返回（2026-11-23 现场：Bandizip 的 %TEMP%\7zE…\x.docx，后台线程去复制时已经
            # 被删了，用户看到「工作副本不可用」）。所以必须在这里、事件还没返回时就用
            # staging.snatch() 同卷 rename 搬进暂存目录 —— rename 瞬时，和文件大小无关，
            # 不会把「拖放不卡主线程」又改回去。普通文件 snatch() 直接返回 ""。
            adopted = _GUI.staging.snatch(src)
            if adopted:
                src = adopted
            picked.append((src, ext, bool(adopted)))
        if html_rejected:
            # 拖入/粘贴/对话框选择 .html/.htm：明确告知不支持并给出替代路径
            self._warn_html_unsupported(html_rejected)
        if not picked:
            return
        self._staging_queue.append((tab, picked))
        if self._staging_worker is not None:
            self._log(f"⏳ 正在复制/解析上一批文件，这 {len(picked)} 个已排队"
                      "（界面照常可用）")
            return
        self._drain_staging_queue()

    # ── 添加文件：后台批次（复制/解析在线程里，见 StageFilesWorker）──────────────

    def _tab_key_of(self, tab) -> str:
        """标签页对象 → 现在的 key（空串 = 这个对象已不在配置里，即该页被删了）。

        异步结果只认**对象身份**：_renumber_tabs 重编号时是把 tab 对象原样搬到新 key
        （new_tabs[new_key] = old_tabs[old_key]），记 key 会挂到别人页上；记对象则天然跟着走。
        """
        for k, t in (self._config.tabs or {}).items():
            if t is tab:
                return k
        return ""

    @staticmethod
    def _release_adopted(items) -> None:
        """放弃一批还没交给 StageFilesWorker 的文件：把 snatch() 预占的副本交还清扫。"""
        for item in (items or []):
            try:
                if len(item) > 2 and item[2]:
                    _GUI.staging.unreserve(item[0])
            except Exception:
                pass

    def _drain_staging_queue(self) -> None:
        """把排队中的批次发出去（同一时刻只允许一个 StageFilesWorker 在跑）。"""
        if self._staging_worker is not None:
            return
        while self._staging_queue:
            tab, picked = self._staging_queue.pop(0)
            key = self._tab_key_of(tab)
            if not key:
                self._log("⚠ 目标标签页已被删除，这一批文件未添加")
                self._release_adopted(picked)
                continue
            jobs = list(tab.jobs or [])
            existing_paths = {getattr(j, "file_path", "") for j in jobs
                              if getattr(j, "file_path", "")}
            existing_sources = {os.path.normcase(os.path.abspath(j.source_path))
                                for j in jobs if getattr(j, "source_path", "")}
            todo = [item for item in picked
                    if item[0] not in existing_paths
                    and os.path.normcase(item[0]) not in existing_sources]
            # 被当作重复项丢掉的（含 snatch 搬好的副本）：把「使用中」预占还回去，
            # 否则那份副本永远清扫不到。
            self._release_adopted([item for item in picked if item not in todo])
            if not todo:
                self._log(f"ℹ 标签页 {key}: 这些文件已经在列表里，已跳过")
                continue
            self._start_staging_batch(tab, todo)
            return

    def _start_staging_batch(self, tab, todo) -> None:
        """开一批后台"复制 + 解析"（结果回 _apply_staged_files）。"""
        try:
            _opts = dict(self._config.default_task_options or {})
        except Exception:
            _opts = {}
        worker = _GUI.StageFilesWorker(todo, str(_opts.get("image_orientation") or "auto"))
        # 必须连到 self 的绑定方法（接收者是本窗口这个 QObject）—— 连 lambda 时没有接收者
        # 对象，Qt 会在**发射信号的线程**里直接执行它，等于把这些活又搬回了非 GUI 线程。
        worker.done.connect(self._on_stage_batch_done)
        worker.finished.connect(self._on_stage_worker_finished)
        self._staging_batch_tab = tab
        self._staging_worker = worker
        self._log(f"⏳ 正在复制/解析 {len(todo)} 个文件（后台进行，界面照常可用）…")
        worker.start()

    def _on_stage_batch_done(self, payload) -> None:
        """后台批次出结果（本槽在 GUI 线程执行，done 是跨线程的排队连接）。"""
        tab = self._staging_batch_tab
        self._staging_batch_tab = None
        if tab is None:
            return
        self._apply_staged_files(tab, payload)

    def _on_stage_worker_finished(self) -> None:
        """run() 已返回 ⇒ 可以安全丢引用、起下一批（QThread 运行中被销毁会直接崩）。"""
        worker = self._staging_worker
        self._staging_worker = None
        try:
            if worker is not None:
                worker.deleteLater()
        except Exception:
            pass
        self._drain_staging_queue()

    def _wait_staging_idle(self, timeout: float = 60.0) -> bool:
        """等"添加文件"的排队与在跑的批次全部落地（退出收尾与验收脚本共用）。"""
        deadline = time.time() + max(0.0, float(timeout))
        while self._staging_worker is not None or self._staging_queue:
            if time.time() >= deadline:
                return False
            _GUI.QApplication.processEvents()
            time.sleep(0.01)
        return True

    def _discard_staged(self, recs, why: str) -> None:
        """整批作废（页被删/被固定）：把预占的副本交还，别让它们永远躲过清扫。"""
        n = 0
        for rec in (recs or []):
            wp = str(rec.get("work_path") or "") if isinstance(rec, dict) else ""
            if isinstance(rec, dict) and rec.get("staged") and wp:
                try:
                    _GUI.staging.unreserve(wp)
                except Exception:
                    pass
                n += 1
        if n:
            self._log(f"⚠ {why}：{n} 个暂存副本已丢弃（未加入任务）")

    def _apply_staged_files(self, tab, payload) -> None:
        """后台批次落地：建 PrintJob、挂到**发起这批的标签页**、刷界面、起预转换。

        2026-12 兼容性修复（压缩包拖拽）仍然成立：任务只用暂存副本（rec["work_path"]），
        原件路径记在 job.source_path（界面显示与双击打开仍用原件）。
        """
        recs = payload if isinstance(payload, list) else []
        if not recs:
            return
        key = self._tab_key_of(tab)
        if not key:
            self._discard_staged(recs, "目标标签页已被删除")
            return
        if bool(getattr(tab, "frozen", False)):
            self._discard_staged(recs, f"标签页 {key} 已被固定")
            return
        try:
            custom = dict(self._config.default_task_options or {})
        except Exception:
            custom = {}
        jobs = list(tab.jobs or [])
        rows_before = len(jobs)
        existing_paths = {getattr(j, "file_path", "") for j in jobs
                          if getattr(j, "file_path", "")}
        existing_sources = {os.path.normcase(os.path.abspath(j.source_path))
                            for j in jobs if getattr(j, "source_path", "")}
        new_jobs: list = []
        to_unreserve: list[str] = []
        staged_count = 0
        try:
            for rec in recs:
                if not isinstance(rec, dict):
                    continue
                work_path = str(rec.get("work_path") or rec.get("src") or "")
                if rec.get("staged") and work_path:
                    to_unreserve.append(work_path)
                try:
                    if rec.get("error"):
                        self._log(f"⚠ {os.path.basename(str(rec.get('src') or ''))}："
                                  f"读属性失败，按默认值加入（{rec['error']}）")
                    if not work_path or not os.path.isfile(work_path):
                        # 压缩包拖出：解压软件的临时文件只活到拖放事件结束。正常路径已在
                        # _add_files_to_table 里被 staging.snatch() 抢先搬走，走到这里说明
                        # 搬也没搬成（被占用/跨卷失败），给一句能照做的提示。
                        self._log(f"⚠ 跳过 {os.path.basename(str(rec.get('src') or ''))}："
                                  "工作副本不可用（文件已不在原处；若来自压缩包拖拽，"
                                  "请先解压到文件夹再拖入）")
                        continue
                    src = str(rec.get("src") or "")
                    src_key = os.path.normcase(os.path.abspath(src)) if src else ""
                    if work_path in existing_paths or (src_key and src_key in existing_sources):
                        continue          # 已在列表（重复拖入 / 上一批刚刚加过）
                    ext = str(rec.get("ext") or os.path.splitext(work_path)[1]).lower()
                    is_image = ext in _GUI._IMAGE_EXTS
                    orientation = str(rec.get("orientation") or "")
                    _pc = int(rec.get("page_count") or 0)
                    _def_nup = _GUI.normalize_pages_per_sheet(custom.get("pages_per_sheet", 1))
                    _nup = _def_nup if (_def_nup > 1 and _GUI.nup_layout.nup_applies(work_path)) else 1
                    _eff_phys = _GUI.nup_page_count(_pc, _nup) if (_pc > 0 and _nup > 1) else _pc
                    _duplex_val = ("off" if (is_image or _eff_phys == 1)
                                   else (str(custom.get("duplex") or "on")))
                    _simplex_on = (bool(custom.get("simplex_enabled"))
                                   and bool(str(custom.get("simplex_pages") or "").strip())
                                   and _nup <= 1)
                    _def_cm = self._config.effective_default_color_mode()
                    _def_collate = bool(custom.get("collate", True))
                    job = _GUI.PrintJob(
                        file_path=work_path, copies=1,
                        source_path=src,  # 用户原件路径（显示/打开文件用；副本丢失时按此重建）
                        # 后台已经算好 MD5：预转换直接用它查缓存，别再在主线程整文件读一遍
                        source_md5=str(rec.get("md5") or ""),
                        # 「选项 → 默认任务参数…」只存**改过的键**（差量）。键不在 dict 里 = 该项
                        # 仍按原有逻辑推导/检测，所以没配过的人逐项行为与改动前完全一致：
                        # ● 双面：图片及单版文件仍强制单面（既有规矩），文本/PDF 才吃默认值；
                        duplex=_duplex_val,
                        # ● 双面模式：没配过就按页面方向推导（配置一次长边不会永久钉死长边）；
                        duplex_mode=(str(custom.get("duplex_mode") or "")
                                     or self._duplex_mode_for_orientation(orientation)),
                        page_count=_pc,
                        orientation=orientation,
                        engine=str(rec.get("engine") or "word"),
                        # ● 排除末尾空白页：blank_tail 只存**检测结果**（文件事实）。默认开启的
                        #   排除由 _auto_exclude_blank_tail 真正落到 page_range 上（2026-11-13）。
                        blank_tail=int(rec.get("blank_tail") or 0),
                        dpi=int(custom.get("dpi") or 0),  # 0 = 跟随全局 DPI
                        image_orientation=str(custom.get("image_orientation") or "auto"),
                        # ● 封面单独打印：与 UI 同一口径 —— 勾了但页范围是空的或启用了每版多页等于没勾；
                        simplex_enabled=_simplex_on,
                        simplex_pages=str(custom.get("simplex_pages") or "") if _simplex_on else "",
                        color_mode=_def_cm,
                        collate=_def_collate,
                        pages_per_sheet=_nup,
                    )
                    jobs.append(job)
                    new_jobs.append(job)
                    existing_paths.add(work_path)
                    if src_key:
                        existing_sources.add(src_key)
                    if rec.get("staged"):
                        staged_count += 1
                    # 本地默认「排除末尾空白页」（默认开启）：PDF 当场有页数就先排掉；Office
                    # 要等转换完成（_on_convert_finished）或缓存命中再走同一条路。
                    self._auto_exclude_blank_tail(job)
                except Exception as e:
                    _GUI.logger.warning(f"添加文件失败（已跳过该文件）: {work_path} → {e}",
                                   exc_info=True)
            if not new_jobs:
                return
            # 副本先被任务引用（tab.jobs），再在下面 finally 里交还清扫 —— 顺序反了就有
            # "刚复制好、还没人引用" 的空窗，一次清扫就能把它删掉。
            tab.jobs = jobs
        finally:
            for wp in to_unreserve:
                try:
                    _GUI.staging.unreserve(wp)
                except Exception:
                    pass
        if rows_before == 0:
            # 首次添加时间（2026-11 用户口径）：只有"加之前这一页是空的"才算首次 ——
            # 老配置里已有文件却没有这个字段时不补写，免得把"现在"当成几小时前的时刻。
            self._mark_tab_first_added(key)
        if key == self._current_tab:
            self._set_current_jobs(jobs)   # 含"两页别共享同一 list"守卫 + _save_config()
            self._rebuild_table()
            self._refresh_tab_display()
        else:
            self._save_config()
        _msg = f"标签页 {key}: 已添加 {len(new_jobs)} 个文件"
        if staged_count:
            _msg += f"（{staged_count} 个已复制到暂存副本，原件删除/移动不影响打印）"
        self._log(_msg)
        # 可撤销（Ctrl+Z）：只记这一批新增的行；5 分钟外的历史自动作废
        self._push_edit_history({
            "action": "add", "tab": key, "tab_obj": tab,
            "jobs": list(new_jobs),
            "rows": list(range(rows_before, rows_before + len(new_jobs))),
        })
        # 字体缺失检测（2026-10-31）：只对新加的这批排后台检查（查的是源文件，不是预转换 PDF）
        self._queue_font_checks(new_jobs, key)
        # 只为**本次新增**的行启动预转换（行号连续；别把 rows_before 之前的老行再渲染一遍）
        for off, job in enumerate(new_jobs):
            if os.path.splitext(job.file_path)[1].lower() != ".pdf":
                self._start_convert_worker(rows_before + off, job.file_path, job.engine,
                                           tab_key=key)


    def _on_shortcut_copy_total(self):
        """Ctrl+C：仅在非文本编辑状态下复制总价格。"""
        focused = _GUI.QApplication.focusWidget()
        if isinstance(focused, QLineEdit) or isinstance(focused, QTextEdit):
            return  # 让输入框正常处理 Ctrl+C
        self._on_copy_total()

    def _on_shortcut_copy_detail(self):
        """Ctrl+Shift+C：仅在非文本编辑状态下复制计费明细。"""
        focused = _GUI.QApplication.focusWidget()
        if isinstance(focused, QLineEdit) or isinstance(focused, QTextEdit):
            return
        self._on_copy_detail()

    def _on_shortcut_delete(self):
        """Delete 快捷键：仅在非文本编辑状态下删除任务。"""
        focused = _GUI.QApplication.focusWidget()
        if isinstance(focused, QLineEdit) or isinstance(focused, QTextEdit):
            return  # 让输入框正常处理 Delete 键
        self._on_remove_selected()

    def _on_shortcut_new_tab(self):
        """Ctrl+T / Ctrl+N 快捷键：新建标签页（等同点右上「＋」，不切走当前标签页的文件）。"""
        self._new_tab()

    def _on_shortcut_paste(self):
        """Ctrl+V 快捷键：非文本编辑时粘贴文件。"""
        focused = _GUI.QApplication.focusWidget()
        if isinstance(focused, QLineEdit) or isinstance(focused, QTextEdit):
            return  # 让输入框正常处理粘贴
        if self._can_paste_files():
            self._on_paste_files()
            return
        # S0-09 / D-2：只在剪贴板里是 HTML 时也要给明确文案（否则 Ctrl+V 毫无反应）
        html_paths = [
            p for p in self._clipboard_paths()
            if os.path.splitext(p)[1].lower() in (".html", ".htm")
        ]
        if html_paths:
            self._warn_html_unsupported(html_paths)

    def _on_shortcut_close_tab(self):
        """Ctrl+W 快捷键：关闭当前标签页（未打印的先确认，正在打印则硬拦）。"""
        self._close_current_tab()

    def _focus_takes_arrow_keys(self) -> bool:
        """焦点是否落在「←/→ 是编辑手势」的**文本类**控件上（光标移动 / 数字增减）。

        命中就放行给控件：否则操作员改不了页码范围、调不动份数、动不了备注光标。

        **下拉框（QComboBox）刻意不豁免**：① 方向键在下拉框里是"静默改值"——焦点若停在
        打印机下拉上，按一下 → 就把打印队列换掉了，比"切页没生效"危险得多；② 主窗口启动时
        第一个拿到焦点的控件就是打印机下拉，豁免它等于快捷键默认全失效。改下拉项仍可用
        点击/展开后选。表格是只读的（NoEditTriggers），方向键在那里只挪选中格 —— 也不豁免。

        焦点在**别的顶层窗口**（攒批队列、翻纸窗、标签页管理窗…）时同样不抢：那里的 ←/→
        是树的展开/收起、列表导航，而且切的是背后主窗口的标签页 —— 用户看不到因果。
        """
        focused = _GUI.QApplication.focusWidget()
        if focused is not None and focused.window() is not self:
            return True
        return isinstance(focused, (QLineEdit, QTextEdit, QPlainTextEdit,
                                    QAbstractSpinBox))

    def _focus_takes_ctrl_arrows(self) -> bool:
        """焦点是否落在「Ctrl+↑/↓ 有自己的含义」的控件上（输入框 / 数字框 / 下拉框）。

        与 `_focus_takes_arrow_keys` 的区别：那边豁免的是**裸方向键**，这里豁免的是
        **带 Ctrl 的方向键**。文本框里 Ctrl+↑/↓ 是"跳到开头/结尾"，数字框是"到最大/最小"，
        下拉框是"展开/收起" —— 抢过来操作员就改不了页码范围、份数、引擎。
        表格是只读的（NoEditTriggers），Ctrl+↑↓ 在那里只会挪选中格，照样抢。
        """
        focused = _GUI.QApplication.focusWidget()
        if focused is not None and focused.window() is not self:
            return True
        return isinstance(focused, (QLineEdit, QTextEdit, QPlainTextEdit,
                                    QAbstractSpinBox, QComboBox))

    def _on_shortcut_move_row(self, delta: int):
        """Ctrl+↑ / Ctrl+↓：选中块整体上移 / 下移一格（Phase 1，2026-12-01）。"""
        if self._focus_takes_ctrl_arrows():
            return          # 让输入框/数字框/下拉框自己处理 Ctrl+↑↓
        self._move_selected_block(int(delta))

    def _on_shortcut_copies(self, delta: int):
        """Ctrl+= / Ctrl+-：把**选中文件**的份数各自 +1 / −1（2026-12-11 用户需求）。

        口径：
        · 只作用于表格选区（用户原话「当选中某个或多个文件的时候」）—— 没选中就只记一句
          日志，不去偷偷改别的行；
        · **逐行各自 ±1**，不是把右侧面板那个数字套给整片选区：选区的份数本来就可能各不
          相同，套面板值等于把别人的 5 份静默改成 2 份（面板只显示第一行的值）；
        · 夹在 `COPIES_MIN`–`COPIES_MAX`（1–99，与右侧「份数」计数器同区间），到边界只提示；
        · 已锁定的标签页（🔒 打印完成）拒绝修改 —— 与面板上「份数」被灰掉是同一道闸门；
        · 焦点在**别的顶层窗口**（翻纸窗 / 攒批窗 / 设置窗…）时不抢键：那里按 Ctrl+= 不该
          改动背后主窗口的份数。
        """
        focused = _GUI.QApplication.focusWidget()
        if focused is not None and focused.window() is not self:
            return
        rows = self._selected_rows()
        if not rows:
            self._log("⚠ 没选中文件：Ctrl+= / Ctrl+- 改的是选中文件的份数")
            return
        if self._is_current_tab_frozen():
            self._log("🔒 当前标签页已锁定，份数不能改（要改请右键「➕ 添加到新标签页」）")
            return
        step = 1 if int(delta) >= 0 else -1
        limit = _GUI.COPIES_MAX if step > 0 else _GUI.COPIES_MIN
        jobs = self._get_current_jobs()
        changed, at_limit = [], 0
        for row in rows:
            if not (0 <= row < len(jobs)):
                continue
            job = jobs[row]
            old = max(_GUI.COPIES_MIN, min(_GUI.COPIES_MAX, int(getattr(job, "copies", 1) or 1)))
            new = max(_GUI.COPIES_MIN, min(_GUI.COPIES_MAX, old + step))
            if new == old:
                at_limit += 1
                continue
            job.copies = new
            changed.append(row)
        if not changed:
            if at_limit:      # 全部卡在边界（无有效行时什么都不说，别报个假数）
                self._log(f"{'➕' if step > 0 else '➖'} 选中的 {at_limit} 个文件都已经"
                          f"是 {limit} 份了，不能再{'加' if step > 0 else '减'}")
            return
        # 整行重画（份数/费用一起刷新），再重算合计；不整表重建 —— 那会清掉多选选区，
        # 连按几下快捷键就会断在第二次（与 _auto_apply_edit 同一条理由）。
        for row in changed:
            self._fill_table_row(row, jobs[row])
        self._update_total_cost()
        self._set_current_jobs(jobs)      # 落盘（与面板改份数同一条保存路径）
        # 右侧面板「份数」跟到选区第一行；blockSignals：这只是**显示**同步，不能反过来触发
        # _auto_apply_edit 把整片选区按面板值重写一遍。
        panel_row = rows[0]
        if hasattr(self, "_edit_copies") and 0 <= panel_row < len(jobs):
            self._edit_copies.blockSignals(True)
            self._edit_copies.setValue(
                max(_GUI.COPIES_MIN, min(_GUI.COPIES_MAX,
                                    int(getattr(jobs[panel_row], "copies", 1) or 1))))
            self._edit_copies.blockSignals(False)
        self._log(f"{'➕' if step > 0 else '➖'} 份数{'加' if step > 0 else '减'} 1："
                  f"{len(changed)} 个文件"
                  + (f"（另 {at_limit} 个已在 {limit} 份边界）" if at_limit else ""))

    def _on_shortcut_switch_tab(self, delta: int):
        """←/→ 快捷键：切换标签页。到两端即停，**最右侧不新建**（与「＋」按钮相反）。"""
        if self._focus_takes_arrow_keys():
            return  # 让输入框/下拉框/数字框自己处理方向键
        self._switch_tab(delta, create_at_end=False)
