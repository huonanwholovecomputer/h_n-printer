# -*- coding: utf-8 -*-
"""MainWindow · 转换 worker Mixin（G11b）：转换 worker 调度与重试 / 引擎解析 / 订单号与预留上传。

2026-12-22 单文件巨石拆分：自 gui.py MainWindow 纯搬运（方法体零改动）。
依赖契约：只依赖 self（MainWindow 实例状态）与 gui.py 模块级名字（经 _GUI.<name> 动态读取）。
"""
from __future__ import annotations

import json
import os
import threading
import time
import uuid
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

class ConvertWorkerMixin:
    """转换 worker 调度与重试 / 引擎解析 / 订单号与预留上传。"""

    def _find_job_row_by_file_path(self, file_path: str) -> int | None:
        """按 file_path 在当前标签页查找任务行号，找不到返回 None。"""
        jobs = self._get_current_jobs()
        for i, j in enumerate(jobs):
            if j.file_path == file_path:
                return i
        return None

    def _cloud_com_allowed(self, job) -> bool:
        """该云端任务是否允许走 Word/WPS COM（MainWindow 侧入口，与 PrintWorker 同口径）。

        唯一判据是文件是否由管理员上传（`printer_config.cloud_word_com_allowed`）；
        `_start_convert_worker` 会用目标标签页里的真实任务重新判定来源，所以
        MainWindow 也必须有这个方法 —— 否则无障碍自动打印在启动转换时抛
        AttributeError，而任务此时已被记为「已处理」，订单会永远卡在打印中。
        """
        return _GUI.cloud_word_com_allowed(getattr(job, "uploader_is_admin", False))

    def _start_convert_worker(self, row: int, file_path: str, engine: str, tab_key: str = "",
                              from_cloud: bool = False, allow_cloud_com: bool = False):
        """启动后台 PDF 转换线程。先检查 MD5 缓存，命中则跳过转换。

        MD5 一律从 file_path 计算（不再依赖 jobs[row].source_md5 ——
        多文件订单并发转换时行号可能错位，会读到别的文件的 MD5）。
        仅当任务上已有相同 file_path 的 source_md5 时复用，避免重复计算大文件。
        tab_key（2026-12）：目标标签页（无障碍后台创建时定位 job；空 = 当前前台标签页）。
        from_cloud（S1-04）：云端任务 ⇒ Office 文档强制 LibreOffice，不走 Word/WPS COM。
        allow_cloud_com（2026-10-26 隐式规则）：仅「管理员自打 + 管理员上传」才 True。"""
        # 2026-11：**在这里就把目标标签页钉死**。以前空 tab_key 的含义是"等回调时再取当前
        # 前台标签页"，于是用户只要在转换途中切页或点「＋ 新建标签页」（现场 21:33:12 就干了），
        # 晚到的结果就会按**别的标签页**去找行：找不到 ⇒ 静默丢弃 + 删掉刚转好的 PDF ⇒
        # 原来那一行的页数永远停在 "?"。转换属于"发起它的那个标签页"，取页时机不能延后。
        # （other/tests/verify_convert_robustness.py 数字：改动前 13 个文件全丢、缓存全删。）
        tab_key = tab_key or self._current_tab
        # ── 来源兜底（2026-12 安全修复）：调用方漏传/传错来源也不能洗白云端文件 ──
        # 按目标标签页里的**真实任务**重新判定：云端内容一律 from_cloud=True，
        # COM 放行位只由 `uploader_is_admin` 决定；本地任务一律恢复本地语义。
        # 这样自动重试、右键重转、复制到新标签页、换引擎等入口即使漏传参数，
        # 也不可能把顾客文档送进 Word/WPS/Excel COM。
        _job_ref = None
        for _j in self._tab_jobs(tab_key):
            if getattr(_j, "file_path", "") == file_path:
                _job_ref = _j
                break
        if _job_ref is not None:
            if _GUI.job_is_from_cloud(_job_ref):
                from_cloud = True
                allow_cloud_com = self._cloud_com_allowed(_job_ref)
            else:
                from_cloud = False
                allow_cloud_com = False
        # ── 单飞（2026-12-01 用户需求）────────────────────────────────────────
        # 同一个文件的同一个标签页同时只跑一个转换线程。以前每点一下就起一个：拖动
        # 表格版式的数字框、连点「应用并重新转换」时两个 COM 实例抢同一份源文件、
        # 抢同一个缓存文件名，最后落到列表上的是谁先跑完的版本（版式随机）。
        # 在飞时**不排队、也不取消**（取消会把正在打印要用的 PDF 删掉），只记一次
        # respin：这一轮结束时由 `_on_convert_worker_done` 按**最新**参数再跑一次。
        _ck = (tab_key, file_path)
        _running = self._convert_inflight.get(_ck)
        if _running is not None:
            try:
                _alive = _running.isRunning()
            except RuntimeError:
                _alive = False
            if _alive:
                self._convert_respin[_ck] = int(self._convert_respin.get(_ck, 0)) + 1
                self._log(f"⏳ 正在转换 {os.path.basename(file_path)}，"
                          f"这一轮结束后再按新参数来一次")
                return
        # 计算源文件 MD5 并检查 PDF 缓存
        source_md5 = ""
        image_orientation = "auto"
        jobs = self._tab_jobs(tab_key)
        if row < len(jobs) and jobs[row].source_md5 and jobs[row].file_path == file_path:
            source_md5 = jobs[row].source_md5
        if row < len(jobs) and jobs[row].file_path == file_path:
            image_orientation = getattr(jobs[row], 'image_orientation', 'auto')
        if not source_md5 and os.path.isfile(file_path):
            try:
                if self._cloud_client:
                    source_md5 = self._cloud_client._compute_md5_file(file_path)
                else:
                    import hashlib
                    m = hashlib.md5()
                    with open(file_path, "rb") as f:
                        for chunk in iter(lambda: f.read(65536), b""):
                            m.update(chunk)
                    source_md5 = m.hexdigest()
            except Exception:
                source_md5 = ""
        # 检查本地 PDF 缓存（图片按方向后缀、docx 按转换引擎分开、表格按表格引擎分开）
        _ext_of_file = os.path.splitext(file_path)[1].lower()
        # ── 表格版式（2026-11 用户需求 #10）──────────────────────────────────
        # 只有表格文件才有 print_options；任务自己存过 xlsx_options 就用它，否则用
        # 「选项 → 默认任务参数」那套全局默认；两处都没配过 ⇒ None ⇒ 引擎完全不碰
        # PageSetup（与改动前逐像素一致）。**读缓存也带上它**：版式不同 ⇒ 缓存 key 不同，
        # 否则改完页边距打印会命中按旧版式导出的那份 PDF（版式静默不生效）。
        _print_options = None
        if _ext_of_file in (".xls", ".xlsx", ".et"):
            try:
                _job_for_opts = jobs[row] if (row < len(jobs)
                                              and jobs[row].file_path == file_path) else None
                _print_options = _GUI.resolve_xlsx_print_options(
                    self._config.default_task_options,
                    getattr(_job_for_opts, "xlsx_options", {}) if _job_for_opts else {})
            except Exception as e:
                # 🟡12：这里以前只有 logger.debug —— 用户设的缩放/选定的表格区域解析失败后
                # 就"按不传处理"，打印出来跟设置不一样，界面上一个字都没有。
                _GUI.logger.warning(f"解析表格版式失败，本文件按「不传版式」处理（缩放/区域设置不会生效）: {e}",
                               exc_info=True)
                try:
                    self._log(
                        f"  ⚠ 表格版式解析失败（{os.path.basename(file_path)}）："
                        f"这一份会按「不传版式」打印，你在选项里设的缩放/区域不会生效（{e}）")
                except Exception:
                    pass
                _print_options = None
        # ── 演示文稿版式（2026-12）────────────────────────────────────────────
        # 与表格同一口径：任务自己的 ppt_options > 全局默认 > None（每页一张幻灯片）。
        # 读缓存也带上它（版式不同 ⇒ 缓存 key 不同，不会命中旧版式的 PDF）。
        _ppt_options = None
        if _ext_of_file in (".ppt", ".pptx", ".dps"):
            try:
                _job_for_ppt = jobs[row] if (row < len(jobs)
                                             and jobs[row].file_path == file_path) else None
                _ppt_options = _GUI.resolve_ppt_print_options(
                    self._config.default_task_options,
                    getattr(_job_for_ppt, "ppt_options", {}) if _job_for_ppt else {})
            except Exception as e:
                _GUI.logger.warning(f"解析演示文稿版式失败，本文件按默认版式处理: {e}",
                               exc_info=True)
                try:
                    self._log(
                        f"  ⚠ 演示文稿版式解析失败（{os.path.basename(file_path)}）："
                        f"这一份会按默认（每页一张幻灯片）打印（{e}）")
                except Exception:
                    pass
                _ppt_options = None
        _ppt_engine = ""
        if _ext_of_file in (".ppt", ".pptx", ".dps"):
            if _job_ref is not None:
                _ppt_engine = self._resolve_engine(_job_ref)
            elif engine in ("powerpoint", "wps", "libreoffice"):
                _ppt_engine = engine
            if _ext_of_file == ".dps" and _ppt_engine == "powerpoint":
                _ppt_engine = "wps"
        if source_md5:
            # 引擎后缀判定统一走 cache_engine_for（写/读/打印三侧同一口径）
            _cache_engine = _GUI.cache_engine_for(
                file_path, engine, self._effective_md_engine(_job_ref))
            if _ext_of_file in (".ppt", ".pptx", ".dps"):
                # 演示文稿：缓存 key 带演示引擎身份（PowerPoint / WPS 演示 / LibreOffice
                # 版式不同）与选项签名；按当前任务的演示引擎查缓存，避免切换引擎后命中旧产物。
                import paths as _paths_p
                import ppt_printer as _pp
                cached_pdf = _pp.find_cached_pdf(source_md5, image_orientation,
                                                 cache_dir=_paths_p.pdf_cache_dir(),
                                                 print_options=_ppt_options,
                                                 engine=_ppt_engine)
                cached_meta = {}
            elif _ext_of_file in (".xls", ".xlsx", ".et"):
                # 表格：缓存 key 带表格引擎身份（Excel / WPS / LibreOffice 版式不同），
                # 由 xlsx_printer 按「当前可用引擎」优先级探测；只认当前仍可用引擎的产物。
                import paths as _paths_x
                import xlsx_printer as _xp
                cached_pdf = _xp.find_cached_pdf(source_md5, image_orientation,
                                                 cache_dir=_paths_x.pdf_cache_dir(),
                                                 print_options=_print_options)
                cached_meta = {}
            elif self._cloud_client:
                cached_pdf, cached_meta = self._cloud_client._get_cached_pdf(
                    source_md5, image_orientation, _cache_engine)
            else:
                # 离线：直接检查 pdf_cache 目录
                import paths as _paths
                cache_dir = _paths.pdf_cache_dir()
                cached_pdf = os.path.join(
                    cache_dir, _GUI.pdf_cache_key(source_md5, image_orientation, _cache_engine) + ".pdf")
                cached_meta = {}
                if not _GUI._pdf_cache_usable(cached_pdf):
                    # 坏/空/半截的缓存不能当命中：删掉再走一次真正的转换（🟡7）
                    if os.path.isfile(cached_pdf):
                        try:
                            self._log("⚠ 离线缓存不可用（空文件 / 不是 PDF / 转换中途断了），"
                                      f"已删除并重新转换：{os.path.basename(cached_pdf)}")
                        except Exception:
                            pass
                        try:
                            os.remove(cached_pdf)
                        except OSError:
                            pass
                    cached_pdf = None
            if cached_pdf:
                from pdf_printer import get_pdf_info as _gpi
                info = _gpi(cached_pdf)
                page_count = info.get("page_count", cached_meta.get("page_count", 0))
                orientation = info.get("orientation", "")
                # 2026-11-24 P0-1：缓存命中却数出 0 页时留 WARNING（原来只有 INFO 一行，
                # 而 0 页会一路进报价）。这里**不替它编页数**，只把可追溯性补上。
                if int(page_count or 0) <= 0:
                    _GUI.logger.warning(
                        "缓存命中但页数为 0，将按 0 页计费上报: %s (MD5=%s, info=%s)",
                        os.path.basename(file_path), source_md5[:8],
                        {k: v for k, v in (info or {}).items() if k in ("page_count", "pages")})
                self._log(f"📦 缓存命中: {os.path.basename(file_path)} → {page_count} 页 (MD5={source_md5[:8]}...)")
                # 按 file_path 在目标标签页匹配行回写（不依赖调用方传入的 row，防多文件订单行错位写错行）
                jobs = self._tab_jobs(tab_key)
                match_row = None
                for i, j in enumerate(jobs):
                    if j.file_path == file_path:
                        match_row = i
                        break
                if match_row is not None:
                    _old_pages = int(jobs[match_row].page_count or 0)
                    _old_ori = str(jobs[match_row].orientation or "").strip().lower()
                    jobs[match_row].source_md5 = source_md5
                    jobs[match_row].cached_pdf = cached_pdf
                    jobs[match_row].page_count = page_count
                    jobs[match_row].orientation = orientation
                    # 末尾空白页检测必须**同样覆盖缓存命中**：.doc/.docx 的 PDF 一旦进了
                    # pdf_cache，后续添加走的就是这条路，而 _on_convert_finished 只覆盖
                    # "真正转换这一次" ⇒ 漏了这里就是"页数出得来、⚠ 永远不出现"
                    # （2026-10-28 现场：三个文件全部"缓存命中 → 2 页"、一个 ⚠ 都没有）。
                    jobs[match_row].blank_tail = self._detect_blank_tail(cached_pdf)
                    # 缓存命中 = PDF 到手，与「真正转换」是同一个事实 ⇒ 收尾也必须同一份：
                    # 页数/方向/单双面/费用/右侧面板一次刷新到位。原先这里手写了一遍
                    # 子集，加功能总只补 _on_convert_finished 那一边 —— 2026-10-28 漏了
                    # blank_tail、2026-12-05 漏了「单/双面」：命中缓存的 .xls 页数/方向/
                    # 费用都更新了，那一格却永远停在「检测中」（用户截图报的就是这一处）。
                    self._settle_pdf_ready(tab_key, match_row, page_count=page_count,
                                           orientation=orientation,
                                           old_page_count=_old_pages,
                                           old_orientation=_old_ori)
                # 缓存命中 ⇒ 不会有 finished 信号，被拦下的那次打印要在这里续上
                # （否则「开始打印」停在"正在按新参数转换…"上再没人叫醒它）。
                if getattr(self, "_pending_start_after_reconvert", None):
                    _GUI.QTimer.singleShot(0, self._maybe_resume_pending_start)
                return
        # 缓存未命中 → 启动转换线程（同 file_path 的旧 worker 先取消，防重复写缓存）
        self._cancel_convert_worker_for_path(file_path)
        worker = _GUI.ConvertWorker(row, file_path, engine, source_md5, from_cloud=from_cloud,
                               allow_cloud_com=allow_cloud_com)
        # 表格版式：构造签名不动（老安全验收用正则钉死它），转换前单独注入
        if _print_options:
            worker.set_print_options(_print_options)
        # 演示文稿版式 / 首选引擎：同样用 setter（构造签名不动）
        if _ppt_options:
            worker.set_ppt_options(_ppt_options)
        if _ext_of_file in (".ppt", ".pptx", ".dps"):
            if _ppt_engine in ("powerpoint", "wps", "libreoffice"):
                worker.set_prefer_ppt_engine(_ppt_engine)
                _GUI.logger.debug(f"演示文稿首选引擎: {_ppt_engine} ({os.path.basename(file_path)})")
            else:
                try:
                    from converter import _read_office_last_editor  # noqa: PLC0415
                    _prefer_ppt = _read_office_last_editor(file_path) or ""
                    if _prefer_ppt in ("wps", "powerpoint"):
                        worker.set_prefer_ppt_engine(_prefer_ppt)
                        _GUI.logger.debug(f"演示文稿首选引擎: {_prefer_ppt} ({os.path.basename(file_path)})")
                except Exception as _e:  # noqa: BLE001
                    _GUI.logger.debug(f"演示文稿来源识别失败（走既有引擎链）: {_e}")
        # Markdown 引擎（Phase 0.3）：同样用 setter（构造签名不动）。非 md 文件不注入，
        # worker 侧默认空串 = auto（与改动前逐字节一致）。
        if os.path.splitext(file_path)[1].lower() in (".md", ".markdown", ".mdown", ".mkd"):
            _md_eng = self._effective_md_engine(_job_ref)
            worker.set_md_engine(_md_eng)
            _GUI.logger.debug(f"Markdown 引擎: {_md_eng} ({os.path.basename(file_path)})")
        # 表格首选引擎（2026-12-01）：按"谁做的这份表"选，见 ConvertWorker.set_prefer_xlsx_engine。
        # 真正的判定与日志在 converter（`_convert_office_to_pdf` 的 xlsx 分支）——
        # 这里只是把同一个 hint 提前交给 worker，让 GUI 侧的调用路径与 agent 侧一致。
        if os.path.splitext(file_path)[1].lower() in (".xls", ".xlsx", ".et"):
            try:
                from converter import _read_office_last_editor  # noqa: PLC0415
                _prefer = _read_office_last_editor(file_path) or ""
                if _prefer in ("wps", "excel"):
                    worker.set_prefer_xlsx_engine(_prefer)
                    _GUI.logger.debug(f"表格首选引擎: {_prefer} ({os.path.basename(file_path)})")
            except Exception as _e:  # noqa: BLE001 —— 认不出来就走既有链
                _GUI.logger.debug(f"表格来源识别失败（走既有引擎链）: {_e}")
        worker.finished.connect(
            lambda r, fp, pdf, pc, ori, tk=tab_key: self._on_convert_finished(r, fp, pdf, pc, ori, tk))
        # 单飞登记 + 收尾（连接顺序要紧：主回写先连，收尾后连 ⇒ 收尾进来时这一行的
        # 页数 / cached_pdf / 方向已经是这一轮的新值，respin 才不会拿旧参数再转一遍）。
        self._convert_inflight[(tab_key, file_path)] = worker
        worker.finished.connect(
            lambda *_a, _tk=tab_key, _fp=file_path: self._on_convert_worker_done(_tk, _fp))
        self._convert_workers.append(worker)
        worker.start()

    def _on_convert_worker_done(self, tab_key: str, file_path: str) -> None:
        """转换线程收尾（2026-12-01 单飞）：清登记 → 补跑 respin → 续上被拦下的打印。

        连在 `ConvertWorker.finished` 上，排在 `_on_convert_finished` 之后执行，
        所以这里读到的行状态已经是这一轮的结果。"""
        _key = (tab_key, file_path)
        self._convert_inflight.pop(_key, None)
        if self._convert_respin.pop(_key, 0):
            try:
                self._restart_convert_for_path(tab_key, file_path)
            except Exception:
                _GUI.logger.debug("单飞 respin 重转失败: %s", file_path, exc_info=True)
        self._maybe_resume_pending_start()

    def _restart_convert_for_path(self, tab_key: str, file_path: str) -> int:
        """按**当前**任务参数把某个文件重新转换一次（单飞 respin 用）。"""
        jobs = self._tab_jobs(tab_key)
        for i, j in enumerate(jobs):
            if getattr(j, "file_path", "") != file_path:
                continue
            _from_cloud = int(getattr(j, "task_id", 0) or 0) > 0
            self._start_convert_worker(
                i, j.file_path, self._resolve_engine(j), tab_key=tab_key,
                from_cloud=_from_cloud,
                allow_cloud_com=bool(_from_cloud and self._cloud_com_allowed(j)))
            return 1
        return 0

    def _cancel_convert_worker_for_path(self, file_path: str):
        """取消并等待指定 file_path 的转换 worker（协作式取消，2s 超时后 terminate 兜底）。"""
        self._convert_workers = [w for w in self._convert_workers if w.isRunning()]
        for w in self._convert_workers:
            if getattr(w, '_file_path', '') == file_path:
                try:
                    w.finished.disconnect()
                except Exception:
                    pass
                if w.isRunning():
                    w.cancel()
                    if not w.wait(2000):
                        w.terminate()
                        w.wait(100)
        # 单飞登记要一起清：finished 已被 disconnect，收尾槽不会再跑。respin 也一并丢掉
        # —— 调用方紧接着就会用最新参数重新起一个线程，并不欠这一轮。
        for _key in [k for k, _w in list(self._convert_inflight.items()) if k[1] == file_path]:
            self._convert_inflight.pop(_key, None)
            self._convert_respin.pop(_key, 0)

    def _schedule_convert_retry(self, file_path: str, tab_key: str = "",
                                delay_ms: int = 1500) -> bool:
        """转换失败后自动重试一次（2026-11）。

        为什么要重试：批量添加时多个 Word 实例同时抢内存/字体缓存/Normal.dotm，
        个别文件会瞬时失败 —— 同样的文件单独转一次就成功。改动前这种失败在界面上
        只是留一个 "?"，操作员只能手工重加，日志里还查不到原因。

        约束：同一路径**最多重试 1 次**（`self._convert_retries` 计数，进程内），
        免得真正损坏的文件把界面拖进无限重转；打印进行中不重试（别跟打印抢 Word）；
        重试前再确认这一行还在、页数仍然未知。返回是否排上了定时器。
        """
        if not file_path:
            return False
        _key = os.path.normcase(os.path.abspath(file_path))
        if self._convert_retries.get(_key, 0) >= 1:
            return False
        self._convert_retries[_key] = self._convert_retries.get(_key, 0) + 1
        _tk = tab_key or self._current_tab
        _max_defer = 20          # 打印中最多让路 20 次（×1.5s ≈ 30s），之后记一条日志放弃

        def _do(attempt: int = 1):
            try:
                if self._worker is not None and self._worker.isRunning():
                    # 打印中先让路：重试要起 Word，别跟正在出纸的作业抢引擎。
                    # 以前这里直接 return，等于把这次重试**静默丢掉**（页数就永远 "?"）。
                    if attempt < _max_defer:
                        _GUI.QTimer.singleShot(delay_ms, lambda: _do(attempt + 1))
                    else:
                        self._log(f"⚠ 打印占用转换引擎，已跳过重试："
                                  f"{os.path.basename(file_path)}（页数仍未知，可右键重新转换）")
                    return
                jobs = self._tab_jobs(_tk)
            except Exception:
                return
            for i, j in enumerate(jobs):
                try:
                    if os.path.normcase(os.path.abspath(j.file_path or "")) != _key:
                        continue
                except (TypeError, ValueError):
                    continue
                if int(j.page_count or 0) > 0:
                    return          # 已经被别的路径补上了
                self._log(f"🔁 重试转换：{os.path.basename(j.file_path)}")
                # 云端来源必须原样带上：重试漏传 = 顾客文档自动进 COM（H-1 绕过）。
                _j_cloud = _GUI.job_is_from_cloud(j)
                self._start_convert_worker(
                    i, j.file_path, j.engine, tab_key=_tk,
                    from_cloud=_j_cloud,
                    allow_cloud_com=bool(_j_cloud and self._cloud_com_allowed(j)))
                return

        _GUI.QTimer.singleShot(delay_ms, _do)
        return True

    def _force_reconvert_rows(self, rows) -> int:
        """右键「🔄 重新转换」：丢掉转换缓存 + 重新枚举本机字体 + 强制重转 PDF 并重查字体。

        为什么需要这个入口（2026-11-02 现场）：用户装上缺的字体、把文件**重新添加**一遍，
        ⚠ 提示照旧。三处缓存叠在一起，谁都拦得住这一次重查：
        ① `font_check.installed_fonts()` 是**进程内快照**，中途装的字体（HKCU 那类）不枚举；
        ② 字体指纹因此没变 ⇒ `_queue_font_checks` 的 `font_fp == fp` 判据直接跳过；
        ③ 转换产物还在 `pdf_cache` ⇒ 重新添加也走"缓存命中"分支，**PDF 根本不会重转**
           （.docx 的字形/换行仍是装字体之前的排版）。
        ⇒ 这里三样一起清：重新枚举字体 → 删掉这份文件的缓存 PDF → 重转 → 用新指纹重排队检查。

        返回真正发起重转的文件数（查不了字体的格式照样重转，只是不会重查字体）。
        """
        jobs = self._get_current_jobs()
        rows = sorted({r for r in (rows or [])
                       if isinstance(r, int) and 0 <= r < len(jobs)})
        if not rows:
            return 0
        if self._is_current_tab_frozen():
            # 冻结标签页是已上报订单的账目快照，重转会改页数/费用，一律不做
            self._log("🔒 标签页已锁定（订单已上报），不能重新转换")
            return 0
        # ① 重新枚举本机字体（唯一的真相更新点：后面的指纹/检查都以它为准）
        try:
            from PySide6.QtGui import QFontDatabase as _QFD
            _fp = _GUI.font_check.refresh_installed(_QFD.families())
        except Exception:
            _GUI.logger.debug("重新枚举字体失败", exc_info=True)
            try:
                _fp = _GUI.font_check.refresh_installed()
            except Exception:
                _fp = ""
        redone = 0
        for row in rows:
            job = jobs[row]
            path = getattr(job, "file_path", "") or ""
            if not path:
                continue
            # ② 删缓存 PDF（别的标签页还在引用同一份缓存时别删，删了那单会重转）
            self._purge_job_pdf_cache(job)
            # ③ 字体状态清零 ⇒ 下面的 _queue_font_checks 必然重排队（不再被 font_fp 挡住）
            job.font_checked = False
            job.font_fp = ""
            job.missing_fonts = []
            job.nonembedded_fonts = []
            job.bad_font_names = []
            try:
                self._fill_table_row(row, job)   # 先把 ⚠ 擦掉，重查出来会再亮
            except Exception:
                _GUI.logger.debug("擦除字体检出标记失败", exc_info=True)
            redone += 1
        if not redone:
            return 0
        try:
            self._save_config()
        except Exception:
            _GUI.logger.debug("保存配置失败", exc_info=True)
        self._log(f"🔄 正在重新转换 {redone} 个文件"
                  f"（已清转换缓存、重新枚举字体，字体指纹={(_fp or '?')[:8]}）")
        # ④ 强制重转：缓存已删 ⇒ _start_convert_worker 必然走 ConvertWorker
        for row in rows:
            job = jobs[row]
            path = getattr(job, "file_path", "") or ""
            if not path:
                continue
            try:
                _j_cloud = _GUI.job_is_from_cloud(job)
                self._start_convert_worker(row, path, self._resolve_engine(job),
                                           tab_key=self._current_tab,
                                           from_cloud=_j_cloud,
                                           allow_cloud_com=bool(
                                               _j_cloud and self._cloud_com_allowed(job)))
            except Exception:
                _GUI.logger.debug("重新转换启动失败: %s", path, exc_info=True)
                self._log(f"⚠ 重新转换失败: {os.path.basename(path)}")
        # ⑤ 字体重查（新指纹 ⇒ 一定重排队；查不了的格式这里会被标成已查）
        try:
            self._queue_font_checks([jobs[r] for r in rows], tab_key=self._current_tab)
        except Exception:
            _GUI.logger.debug("字体重查排队失败", exc_info=True)
        return redone

    def _purge_job_pdf_cache(self, job) -> bool:
        """删掉这个任务引用的缓存 PDF（只在 `pdf_cache` 目录内、且没有别的任务引用时删）。

        返回是否真的删了。索引文件（.json）一律不动：它只是"哪些 key 存在"的旁路缓存，
        真入口是 `find_cached_pdf` 查文件，删 PDF 就足以让下一次转换重新生成。
        """
        path = getattr(job, "cached_pdf", "") or ""
        try:
            job.cached_pdf = ""
        except Exception:
            pass
        if not path or not os.path.isfile(path):
            return False
        try:
            import paths as _paths
            _cache_dir = os.path.normcase(os.path.realpath(_paths.pdf_cache_dir()))
        except Exception:
            return False
        _real = os.path.normcase(os.path.realpath(path))
        if not _real.startswith(_cache_dir + os.sep):
            # 不在 pdf_cache 里（例如用户直接拖进来的 PDF 原件）⇒ 绝不能删
            return False
        for tab in (getattr(self._config, "tabs", None) or {}).values():
            for other in (getattr(tab, "jobs", None) or []):
                if other is job:
                    continue
                if os.path.normcase(os.path.realpath(getattr(other, "cached_pdf", "") or "")) == _real:
                    return False   # 还有别的任务在用它
        try:
            os.remove(path)
            return True
        except Exception:
            _GUI.logger.debug("删除缓存 PDF 失败: %s", path, exc_info=True)
            return False

    def _cancel_all_convert_workers(self):
        """终止所有正在进行的 PDF 转换线程（协作式取消，2s 超时后 terminate 兜底）。"""
        for w in self._convert_workers:
            if w.isRunning():
                try:
                    w.finished.disconnect()
                except Exception:
                    pass
                w.cancel()
                if not w.wait(2000):
                    w.terminate()
                    w.wait(100)
        self._convert_workers.clear()
        # 单飞登记 / respin 一起清（finished 已 disconnect，收尾槽不会再来）
        self._convert_inflight.clear()
        self._convert_respin.clear()

    def _resolve_engine(self, job: _GUI.PrintJob) -> str:
        """
        返回最终使用的引擎名。
        演示文稿（.ppt/.pptx/.dps）使用 powerpoint / wps / libreoffice（.dps 跳过 powerpoint）；
        Word 文件（.doc/.docx/.wps/.rtf）使用 job.engine（已在拖入时自动检测好，或用户手动选择）；
        其余文件固定使用 LibreOffice。
        """
        ext = os.path.splitext(job.file_path)[1].lower()
        if ext in (".ppt", ".pptx", ".dps"):
            eng = str(getattr(job, "engine", "") or "").strip().lower()
            if ext == ".dps":
                return eng if eng in ("wps", "libreoffice") else "wps"
            return eng if eng in ("powerpoint", "wps", "libreoffice") else "powerpoint"
        if ext not in (".doc", ".docx", ".wps", ".rtf"):
            return "libreoffice"
        return job.engine

    def _refresh_ppt_engine_availability(self, has_dps: bool = False):
        """查询演示文稿引擎可用性，灰度不可用的下拉选项（.dps 额外禁用 PowerPoint）。"""
        import ppt_printer as _pp
        model = self._edit_engine.model()
        if model is None:
            return
        n = model.rowCount()
        if n <= 1:
            return
        for idx, eng in _GUI.PPT_ENGINE_BY_INDEX.items():
            if idx >= n:
                continue
            item = model.item(idx)
            if item is None:
                continue
            if has_dps and eng == "powerpoint":
                item.setEnabled(False)
                item.setToolTip("Microsoft PowerPoint 不支持 .dps 格式，请使用 WPS 演示或 LibreOffice")
                continue
            ok = bool(_pp.engine_available(eng))
            item.setEnabled(ok)
            label = _GUI.PPT_ENGINE_CHOICE_LABELS[idx]
            item.setToolTip("" if ok else f"{label} 未安装，不可用")
        mixed_item = model.item(len(_GUI.PPT_ENGINE_CHOICE_LABELS))
        if mixed_item is not None:
            mixed_item.setEnabled(True)
            mixed_item.setToolTip(_GUI.PPT_ENGINE_MIXED_TIP)

    def _refresh_engine_availability(self):
        """查询引擎可用性，灰度不可用的下拉选项。

        下拉有两种内容，别搞混（2026-10 收拾）：
        ① 引擎选择（「Word / WPS / LibreOffice」+ 可能的「混合（各自保留）」）—— 按可用性灰度前 3 项；
        ② **单项只读标签**（「直接打印 / 图片渲染 / reportlab / …」，选中的文件都不是 Word）——
           它不是引擎选项，**不能**拿 Word 的可用性去灰它（旧写法按索引 0 灰 ⇒ Word 没装时
           连「直接打印」这种只读标签都被灰掉）。
        该方法在启动与每次重建下拉后调用（重建会把灰度状态冲掉，所以在 _on_table_selection 里补调）。
        """
        from converter import get_available_engines
        model = self._edit_engine.model()
        if model is None:
            return
        n = model.rowCount()
        if n <= 1:
            item = model.item(0)
            if item is not None:
                item.setEnabled(True)
                item.setToolTip("")
            return
        available = get_available_engines()
        for idx, eng in _GUI.ENGINE_BY_INDEX.items():     # 注意方向：字典是「索引 → 引擎名」
            if idx >= n:
                continue
            item = model.item(idx)
            if item is None:
                continue
            ok = available.get(eng, False)
            item.setEnabled(ok)
            item.setToolTip("" if ok else f"{eng.upper()} 未安装，不可用")
        # 「混合（各自保留）」不是引擎，永远可选（它本来就只想显示真相）
        mixed_item = model.item(len(_GUI.ENGINE_CHOICE_LABELS))
        if mixed_item is not None:
            mixed_item.setEnabled(True)
            mixed_item.setToolTip(_GUI.ENGINE_MIXED_TIP)

    def _check_word_engine_available(self) -> bool:
        """检查是否至少有一个 Word 引擎可用（用于阻止无引擎打印）。"""
        from converter import get_available_engines
        available = get_available_engines()
        return available.get("word", False) or available.get("wps", False) or available.get("libreoffice", False)


    def _current_owner_params(self, tab_key: str = "") -> dict:
        """指定标签页的归属参数（tab_key 空 = 当前页），供预留/上报随请求传给后端。
        建单前已校验存在成员（_has_members），owner_name 恒为真实成员；空值兜底由后端处理。"""
        tab = self._config.tabs.get(tab_key or self._current_tab)
        return {
            "owner_name": (tab.owner_name if tab else "") or "",
            "is_admin_print": "1" if (bool(tab.is_admin_print) if tab else True) else "0",
        }

    def _generate_local_order_number_l(self) -> str:
        """生成本地临时订单号 HN{date}-L{seq:04d}（离线/云端取号失败时使用，连线后自动换正式号）。"""
        from datetime import date
        today = date.today().strftime("%Y%m%d")
        self._config.last_order_number += 1
        return f"HN{today}-L{self._config.last_order_number:04d}"

    def _order_request_id(self, tab) -> str:
        """本标签页订单的**取号幂等键**（第一次需要时生成，随标签页持久化）。

        为什么需要（2026-10-25 现场）：`/api/next_order_number` 在服务端**一调用就建 reserved
        占位单**；当响应在 TLS 层丢包时客户端并不知道号已经分配，只能按超时回落本地临时号，
        十几分钟后重连换号时又会申请到一个新号 ⇒ 云端留下一个永远空的「已预留」订单
        （现场 HN20261025-0003，0 文件 ¥0.00）。带着同一个 request_id 重试后，后端会把
        那份占位单的号原样还回来，订单信息写进同一行，空预留单不再产生。

        键按**标签页**生成（一个标签页 = 一张订单）；复制到新标签页会得到新的 TabSettings
        （新键），不会把两张单的取号串在一起。
        """
        if tab is None:
            return ""
        rid = (getattr(tab, "order_req_id", "") or "").strip()
        if not rid:
            rid = uuid.uuid4().hex
            tab.order_req_id = rid
            # 落盘：进程重启/掉电后重试仍用同一把钥匙（否则又会申请到新号）
            try:
                self._save_config(sync_ui=False)
            except Exception as e:
                _GUI.logger.debug(f"保存取号幂等键失败（不影响取号）: {e}")
        return rid

    def _mark_order_created(self, tab_key: str = "", when: str = "") -> str:
        """记录并返回本标签页订单的**创建时间**；已有值原样返回（**不可覆盖**）。

        #7 契约：订单创建时间 = 本标签页**第一次生成订单号**的时刻，落 TabSettings.created_at
        （持久化，重启后仍在）。之后无论复制合计、换号补报、离线补报、重打，都只读不写 ——
        结算页的时间趋势和"下单→打印"耗时才有唯一口径。
        ⚠ 2026-11 起工具条左边显示的是「首次添加」（first_added_at，见 _mark_tab_first_added），
        这个 created_at 不再出现在界面上，但**照旧记录并上报云端**，语义一点没变。
        返回空串只在标签页不存在时（极端情况），调用方仍可继续用空值上报。
        """
        try:
            key = tab_key or self._current_tab
            tab = self._config.tabs.get(key)
            if tab is None:
                return when or ""
            exists = str(getattr(tab, "created_at", "") or "")
            if exists:
                return exists
            tab.created_at = (when or _GUI._now_stamp())
            return tab.created_at
        except Exception as e:              # 槽内异常会崩进程（6.11），这里只降级
            _GUI.logger.debug(f"记录订单创建时间失败: {e}")
            return when or ""

    def _mark_tab_first_added(self, tab_key: str = "", when: str = "") -> str:
        """记录并返回本标签页**第一次添加文件**的时刻；已有值原样返回（不覆盖）。

        2026-11 用户改口径：工具条左边那个标签原来显示「订单创建」（created_at），
        但订单号是点「开始打印」才要的，和「打印发起」基本同一秒，看不出信息量。
        现在它显示这个 `first_added_at` —— 该标签页第一次把文件加进来的时刻，
        也就是"这一单什么时候开始的"。

        ⚠ created_at 不动：它仍是第一次生成订单号的时刻，是云端账期/等待时长的锚点
        （见 verify_created_at_immutable.py），只是不再显示在工具条上。

        只在**之前是空页**时由调用方写入：老配置里有文件但没有这个字段 ⇒ 留空显示「—」，
        不拿"现在"伪造一个过去的时间（中间可能有几小时）。
        """
        try:
            key = tab_key or self._current_tab
            tab = self._config.tabs.get(key)
            if tab is None:
                return when or ""
            exists = str(getattr(tab, "first_added_at", "") or "")
            if exists:
                return exists
            tab.first_added_at = (when or _GUI._now_stamp())
            return tab.first_added_at
        except Exception as e:              # 槽内异常会崩进程（6.11），这里只降级
            _GUI.logger.debug(f"记录首次添加时间失败: {e}")
            return when or ""

    def _mark_print_started(self, tab_key: str = "", when: str = "") -> str:
        """记录并返回本标签页**第一次真正开始打印**的时刻；已有值不覆盖（重打不刷新）。"""
        try:
            key = tab_key or self._current_tab
            tab = self._config.tabs.get(key)
            if tab is None:
                return when or ""
            exists = str(getattr(tab, "started_at", "") or "")
            if exists:
                return exists
            tab.started_at = (when or _GUI._now_stamp())
            return tab.started_at
        except Exception as e:
            _GUI.logger.debug(f"记录打印发起时间失败: {e}")
            return when or ""

    def _reset_tab_order_times(self, tab_key: str = "") -> None:
        """清空标签页（或把文件删光）时把首次添加/订单创建/打印发起时间一并清掉。

        #7 契约的配套：一个标签页在同一时刻只属于一张订单。不清的话，
        「清空 → 再拖文件 → 取到新订单号」会沿用上一单的 created_at，
        界面上显示"创建时间"比新单早得多，上报给后端的 created_at 也是错的
        （结算页的"下单→打印"耗时跟着失真）。所以清空 = 这单结束了，
        时间和单号一起作废；下一单从零开始计时（「首次添加」同理）。
        """
        try:
            tab = self._config.tabs.get(tab_key or self._current_tab)
            if tab is None:
                return
            tab.created_at = ""
            tab.started_at = ""
            tab.first_added_at = ""
        except Exception as e:              # 槽内异常会崩进程（6.11），这里只降级
            _GUI.logger.debug(f"清空标签页订单时间失败: {e}")

    def _ensure_order_number(self, tab_key: str = "") -> str:
        """确保指定标签页有订单号（tab_key 空 = 当前页）。连线时从后端获取，离线时生成本地临时号（-L 前缀）。

        2026-11：参数化 —— 智能助手发价前也要落单（agent op `tabs.price_detail` → 桥
        `print_price_detail`）。取号逻辑只有这一份，别在助手/桥里再写一遍。
        """
        tab_key = str(tab_key or self._current_tab)
        tab = self._config.tabs.get(tab_key)
        jobs = tab.jobs if tab else []
        if not jobs:
            return ""
        for j in jobs:
            if j.order_number:
                return j.order_number
        # 已固定的标签页不再申请新订单号
        if tab is not None and getattr(tab, "frozen", False):
            return ""
        # 尝试从后端获取（网络放后台线程 + processEvents 保活事件循环，
        # 避免同步 GET 冻结主线程导致云端推送/下载完成等信号延迟处理）
        online = self._cloud_client and self._cloud_client.is_connected()
        if online and self._cloud_client.api_url and self._cloud_client.auth_token:
            # 取号幂等键：这次请求的响应万一丢包，重连换号时还会用同一把钥匙拿回同一个号
            _req_id = self._order_request_id(tab)
            _params = dict(self._current_owner_params(tab_key))
            if _req_id:
                _params["request_id"] = _req_id
            result: dict = {}

            def _net():
                # 2026-11-24 日志体检：这一支原来 `except Exception: result[...]=""` 全吞，
                # 非 2xx 也直接置空 —— 服务端 7 天里对 /api/next_order_number 记了 110 次
                # 403（body `{"success":false,"message":"token 无效"}`），本地日志一条都没留，
                # 现场只看得到「订单号获取超时（>4s）」，两端无法对齐。口径对齐
                # `_acquire_order_number_and_upload_net` 里的 23720/23727 两处。
                try:
                    resp = _GUI.http_requests.get(
                        f"{self._cloud_client.api_url}/api/next_order_number",
                        headers=_GUI.auth_headers(self._cloud_client.auth_token),
                        params=_params,
                        timeout=5,
                    )
                    if resp.ok:
                        data = resp.json()
                        if data.get("success"):
                            result["order_number"] = data.get("order_number", "")
                        else:
                            result["order_number"] = ""
                            _GUI.logger.warning(
                                f"取号被云端拒绝（HTTP {resp.status_code}，"
                                f"req={str(_req_id)[:8] or '-'}）："
                                f"{str(data.get('message') or data)[:200]}")
                    else:
                        result["order_number"] = ""
                        _GUI.logger.warning(
                            f"取号失败：HTTP {resp.status_code}"
                            f"（req={str(_req_id)[:8] or '-'}）"
                            f" {str(getattr(resp, 'text', '') or '')[:200]}")
                except Exception as e:
                    result["order_number"] = ""
                    _GUI.logger.warning(f"取号异常（req={str(_req_id)[:8] or '-'}）: {e}")

            threading.Thread(target=_net, daemon=True).start()
            # S1-09：取号等待 ≤ 5s（原 6s），超时直接回落本地 -L 临时号
            deadline = time.time() + _GUI.ORDER_NUMBER_WAIT_S
            while "order_number" not in result and time.time() < deadline:
                _GUI.QApplication.processEvents(QEventLoop.ExcludeUserInputEvents)
                time.sleep(0.02)
            order_number = result.get("order_number", "")
            if self._closing:
                return ""  # 等待期间窗口被关闭，中止
            if order_number:
                # 单号写回**这一页**（不是"当前页"）：2026-11 起助手可对后台页发价，
                # 等待期间用户切走也不能丢号（旧实现只在仍在前台时写回，后台页就白建一张单）。
                for j in jobs: j.order_number = order_number
                # 订单创建时间（#7）：第一次拿到正式号的那一刻，写一次就不再变
                self._mark_order_created(tab_key)
                if tab_key == self._current_tab:
                    self._set_current_jobs(jobs)
                    self._refresh_tab_display()
                else:
                    self._save_config(sync_ui=False)
                self._log(f"📋 已分配订单号: {order_number}")
                return order_number
        # 离线：生成本地临时号（统一 -L 格式，连线后自动换正式号）
        order_number = self._generate_local_order_number_l()
        for j in jobs:
            j.order_number = order_number
        # 离线号也是"订单第一次生成"⇒ 同样写创建时间（换正式号时**不改**它）
        self._mark_order_created(tab_key)
        if tab_key == self._current_tab:
            self._set_current_jobs(jobs)
            self._refresh_tab_display()
        else:
            self._save_config(sync_ui=False)
        self._log(f"📋 已分配本地订单号: {order_number}（连线后将自动同步）")
        return order_number

    def _sync_local_orders_to_cloud(self):
        """连线后：将所有本地临时订单号（-L / 遗留 LOCAL-*）同步为云端正式订单号并上报。
        覆盖两处来源：① 标签页 jobs（当前/历史队列）；② 本地离线库 offline_orders
        （含标签页已清理的孤儿单）。换号后在离线库同步改名并标记已同步，防止 OfflineSync
        以旧号重复上传；随后用新号走 /api/local_orders 上报（reserved → sent）。"""
        if not self._cloud_client or not self._cloud_client.is_connected():
            return
        if not (self._cloud_client.api_url and self._cloud_client.auth_token):
            return
        candidates: dict[str, dict] = {}  # old_number → {"owner_name", "is_admin_print", "request_id"}
        # ① 标签页 jobs
        for key, tab in self._config.tabs.items():
            for job in tab.jobs:
                num = job.order_number or ""
                if num and (("-L" in num) or num.startswith("LOCAL-")) and num not in candidates:
                    candidates[num] = {
                        "owner_name": (tab.owner_name or ""),
                        "is_admin_print": bool(tab.is_admin_print),
                        # 这个本地号当初是"云端取号响应丢了"才回落的吗？带上同一把钥匙，
                        # 后端会把当初已经建好的占位单号还给我们（否则又申请一个新号，
                        # 云端就留下一个永远空的「已预留」订单）。老的/离线的标签页没有键。
                        "request_id": (getattr(tab, "order_req_id", "") or ""),
                    }
        # ② 本地离线库（含标签页已清理的孤儿单）
        if self._offline_sync:
            for row in (self._offline_sync.list_pending_orders(like="%-L%")
                        + self._offline_sync.list_pending_orders(like="LOCAL-%")):
                num = row[1] or ""
                if num and num not in candidates:
                    candidates[num] = {
                        "owner_name": (row[5] or ""),
                        "is_admin_print": bool(row[6]),
                        # 这张单当初取号用的幂等键（离线行现在会存）——带上它，后端把上次
                        # 已经建好的占位号还给我们，同一批纸不会再拿一个新号（0040/0041 重复单）
                        "request_id": (self._offline_sync.request_id_of(num)
                                       if self._offline_sync else ""),
                    }
        if not candidates:
            return
        replacements = {}  # old_number → new_number
        for old_num, meta in candidates.items():
            try:
                _params = {
                    "owner_name": meta["owner_name"] or _GUI.DEFAULT_OWNER_NAME,
                    "is_admin_print": "1" if meta["is_admin_print"] else "0",
                }
                if meta.get("request_id"):
                    _params["request_id"] = meta["request_id"]
                resp = _GUI.http_requests.get(
                    f"{self._cloud_client.api_url}/api/next_order_number",
                    headers=_GUI.auth_headers(self._cloud_client.auth_token),
                    params=_params,
                    timeout=5,
                )
                if resp.ok and resp.json().get("success"):
                    new_num = resp.json().get("order_number", "")
                    if new_num:
                        replacements[old_num] = new_num
            except Exception:
                pass
        if not replacements:
            return
        # 替换所有本地号为云端号（job 为可变对象，就地修改即可）
        for key, tab in self._config.tabs.items():
            for job in tab.jobs:
                if job.order_number in replacements:
                    job.order_number = replacements[job.order_number]
        # 本地订单号换云端号（本方法在后台线程执行）→ 不读 UI 控件
        self._save_config(sync_ui=False)
        # 离线库同步改名（保持待同步；孤儿单靠它找到新号）
        if self._offline_sync:
            for old_num, new_num in replacements.items():
                self._offline_sync.rename_order_number(old_num, new_num)
        # 本机缩略图目录跟着订单号走：不跟的话离线单换号后结算页就找不到图了（2026-11-21）
        for old_num, new_num in replacements.items():
            try:
                _GUI.order_thumbs.rename_order(old_num, new_num)
            except Exception:  # noqa: BLE001  改名失败只影响缩略图，不许中断补报
                pass
        # 后台线程内不直接操作 Qt 控件：换号刷新/日志经信号回主线程
        self._tabDisplayRefresh.emit()
        self._cloudConnSyncLog.emit(f"📋 已同步 {len(replacements)} 个本地订单号到云端: {' '.join(replacements.values())}")
        # 上报到后端（新号 → reserved 占位更新为 sent）
        for old_num, new_num in replacements.items():
            meta = candidates[old_num]
            try:
                order_jobs = []
                for tab2 in self._config.tabs.values():
                    for j in tab2.jobs:
                        if j.order_number == new_num:
                            order_jobs.append(j)
                payload = None
                if order_jobs:
                    # 备注取所属标签页（订单级）
                    _remark = next((t2.remark for t2 in self._config.tabs.values()
                                    if t2.remark and any(j.order_number == new_num for j in t2.jobs)), '')
                    # created_at（#7 契约）：**优先用订单所属标签页的创建时间** ——
                    # 那是订单第一次生成订单号的时刻，写一次就不再变；换号补报只是"把号换成
                    # 正式号"，绝不是"订单在这一刻才诞生"。
                    # 旧实现拿 PrintJob.finished_at 当 created_at（2026-11-02 HN20261102-0011
                    # 的修法），方向是对的但口径仍错：它记的是**打完**的时刻，不是下单时刻，
                    # 明细页会显示"下单即完成"。finished_at 只在标签页已清理（孤儿单）时兜底，
                    # 再不行才回落到"现在"。
                    _tab_created = next((str(t2.created_at) for t2 in self._config.tabs.values()
                                         if getattr(t2, "created_at", "")
                                         and any(j.order_number == new_num for j in t2.jobs)), "")
                    _created_at = _tab_created or next(
                        (getattr(j, "finished_at", "") for j in order_jobs
                         if getattr(j, "finished_at", "")), "")
                    payload = {
                        "order_number": new_num,
                        # v4.6：按本地是否已打印决定上报状态——仅复制价格未打印 → reserved（非空占位）；
                        # 已打印完成 → sent（覆盖）。避免"离线复制价格未打印"被重连误标为已完成。
                        "status": "sent" if any(getattr(j, 'sent', False) for j in order_jobs) else "reserved",
                        "remark": _remark,
                        "total_price": sum(self._calc_job_cost(j)[0] for j in order_jobs),
                        "files": [{
                            "file_name": j.display_name or os.path.basename(j.file_path),
                            "copies": j.copies,
                            "page_count": j.page_count,
                            "cost": self._calc_job_cost(j)[0],
                            "duplex": j.duplex,
                            "page_range": j.page_range,
                            "color_mode": _GUI.normalize_color_mode(getattr(j, "color_mode", "grayscale")),
                            "collate": bool(getattr(j, "collate", True)),
                            "pages_per_sheet": _GUI.normalize_pages_per_sheet(getattr(j, "pages_per_sheet", 1)),
                        } for j in order_jobs],
                        "created_at": _created_at or datetime.now().strftime("%Y-%m-%d %H:%M:%S"),
                    }
                elif self._offline_sync:
                    # 孤儿单：标签页已清理，从离线库行构造 payload
                    row = self._offline_sync.find_pending_by_number(new_num)
                    if row:
                        payload = self._build_files_payload_from_db_row(row)
                if payload:
                    payload["owner_name"] = meta["owner_name"] or _GUI.DEFAULT_OWNER_NAME
                    payload["is_admin_print"] = meta["is_admin_print"]
                    # 接单设备：换号补报原先是**唯一**漏掉 client_id 上报路径（HN20261102-0011）。
                    # 2026-11-03 又栽了一次同类（HN20261103-0014/0035/0036，旧客户端没带
                    # client_id）：payload 字段 + 会话级 `X-Client-Id` 头双写，后端头兜底。
                    payload["client_id"] = self._local_client_id()
                    resp = _GUI.http_requests.post(
                        f"{self._cloud_client.api_url}/api/local_orders",
                        headers=_GUI.auth_headers(self._cloud_client.auth_token,
                                             self._local_client_id()),
                        json=payload,
                        timeout=10,
                    )
                    if resp.ok and resp.json().get("success"):
                        if self._offline_sync:
                            self._offline_sync.mark_synced(new_num)
                            # 🔴-B9：这一单在本地其实打印失败过 → 补报成功后立刻回落成 failed
                            # （/api/local_orders 只认"已完成"，没有失败分支）
                            if self._offline_sync.is_print_failed(new_num):
                                self._report_order_failed_after_sync(new_num)
                        # 离线单补报成功：把本机已存缩略图顺带回传云端，供跨电脑与移动端查看
                        try:
                            seen_fns = set()
                            for fitem in (payload.get("files") or []):
                                fn = str((fitem or {}).get("file_name") or "").strip()
                                if not fn or fn in seen_fns:
                                    continue
                                seen_fns.add(fn)
                                pages = _GUI.order_thumbs.load_pages(new_num, fn)
                                if pages:
                                    self._cloud_client.upload_order_thumb_pages(
                                        new_num, fn, pages, label=f"{new_num}/{fn}"
                                    )
                        except Exception as e:
                            _GUI.logger.debug("离线单缩略图回传失败（可忽略）: %s %s", new_num, e)
                    else:
                        # 🟡-E2：换号补报失败原来被 `except Exception: pass` 吞掉 ——
                        # 界面上这单还是"已换号"，云端却从没收到。至少要留一行能查的话。
                        # 2026-11-24：再补一条 logger.warning（带状态码），同步面板不是日志文件。
                        _GUI.logger.warning(
                            "换号补报失败: %s → HTTP %s %s",
                            new_num, getattr(resp, "status_code", "?"),
                            str(getattr(resp, "text", "") or "")[:200])
                        self._cloudConnSyncLog.emit(
                            f"⚠ 换号补报失败（{new_num}）：HTTP "
                            f"{getattr(resp, 'status_code', '?')} "
                            f"{str(getattr(resp, 'text', '') or '')[:120]}"
                            " —— 订单仍留在离线库里，稍后会自动重试")
            except Exception as e:
                _GUI.logger.warning("换号补报异常: %s → %s: %s", new_num, type(e).__name__, e)
                self._cloudConnSyncLog.emit(
                    f"⚠ 换号补报异常（{new_num}）：{type(e).__name__}: {e}"
                    " —— 订单仍留在离线库里，稍后会自动重试")
    def _report_order_failed_after_sync(self, order_number: str):
        """离线单换号补报成功后，按「本地其实没打出来」回落成 failed（后台线程内调用）。"""
        client = self._cloud_client
        num = str(order_number or "").strip()
        if client is None or not num:
            return
        api_url = (client.api_url or "").rstrip("/")
        token = client.auth_token or ""
        if not api_url or not token:
            return

        def _net():
            try:
                resp = _GUI.http_requests.post(
                    f"{api_url}/api/local_order_status",
                    headers=_GUI.auth_headers(token, self._local_client_id()),
                    json={"order_number": num, "status": "failed",
                          "reason": "离线期间本地打印失败（重连补报后自动回落）",
                          "client_id": self._local_client_id()},
                    timeout=10,
                )
                ok = bool(resp.ok and resp.json().get("success"))
                self._cloudConnSyncLog.emit(
                    (f"☁ 离线单 {num} 已回落为「失败」（本地实际没打出来）" if ok else
                     f"⚠ 离线单 {num} 回落失败：HTTP {getattr(resp, 'status_code', 0)}"))
            except Exception as e:
                self._cloudConnSyncLog.emit(f"⚠ 离线单 {num} 回落失败：{e}")

        threading.Thread(target=_net, daemon=True).start()

    @staticmethod
    def _build_files_payload_from_db_row(row) -> dict:
        """把离线库行（id, order_number, files_json, total_price, created_at, owner_name, is_admin_print, remark）
        构造成 /api/local_orders 的 payload（孤儿单换号上报用）。"""
        dbid, num, files_json, total_price, created_at, owner_name, is_admin_print, remark = row
        files = []
        try:
            for f in json.loads(files_json) or []:
                if not isinstance(f, dict):
                    continue
                files.append({
                    "file_name": f.get("file_name", ""),
                    "copies": int(f.get("copies", 1) or 1),
                    "page_count": int(f.get("page_count", 0) or 0),
                    "cost": float(f.get("cost", 0) or 0),
                    "duplex": f.get("duplex", "on"),
                    "page_range": f.get("page_range", ""),
                    "color_mode": f.get("color_mode", "grayscale") or "grayscale",
                    "collate": bool(f.get("collate", True)),
                    "pages_per_sheet": int(f.get("pages_per_sheet", 1) or 1),
                })
        except Exception:
            files = []
        return {
            "order_number": num,
            # 离线库行均为打印启动时缓存（已完成打印）→ 上报 sent；备注一并携带
            "status": "sent",
            "remark": str(remark or "")[:100],
            "total_price": float(total_price or 0),
            "files": files,
            "created_at": created_at or "",
        }

    def _tab_total_price(self, tab) -> float:
        """标签页全部任务的合计金额（含附加服务费），按本机配置单价计算。

        放弃预留单时补记的必须是**整单金额**：早先是「每个文件各上报一次」，
        后端只认第一次命中的那笔 → 订单额被写成第一个文件的价
        （实测 HN20261011-0001 订单额 ¥6.30、文件合计 ¥7.40）。
        单价必须显式传：calc_cost 的默认单价是历史遗留值 0.2/0.3。
        """
        if not tab:
            return 0.0
        total = 0.0
        for j in (getattr(tab, "jobs", None) or []):
            cost, _ = _GUI.calc_cost(
                j.page_count, j.copies, j.duplex,
                self._config.simplex_price, self._config.duplex_price,
                getattr(j, "page_range", "") or "",
                simplex_pages=_GUI.job_simplex_pages(j),
                color_mode=getattr(j, "color_mode", "grayscale") or "grayscale",
                color_simplex_price=getattr(self._config, "color_simplex_price", 0.4),
                color_duplex_price=getattr(self._config, "color_duplex_price", 0.6),
                pages_per_sheet=getattr(j, "pages_per_sheet", 1) or 1,
            )
            total += cost
        try:
            total += tab.calc_extra_total(total, self._config) or 0.0
        except Exception:
            pass
        return round(total, 2)

    def _upload_reserved_order(self, order_number: str, tab_key: str = ""):
        """后台线程：以 reserved 状态上报指定标签页完整订单信息（tab_key 空 = 当前页）。

        v4.6：复制价格后即把订单同步到后端，"已预留"不再是空占位；后续添加/修改文件
        再次复制价格会覆盖（后端按 order_number 删旧插新），保证后端信息与本地一致。
        2026-11：参数化以支持智能助手对后台标签页发价（agent op `tabs.price_detail`）。"""
        tab_key = str(tab_key or self._current_tab)
        tab = self._config.tabs.get(tab_key)
        jobs = tab.jobs if tab else []
        client = self._cloud_client
        if not jobs or not tab or not client:
            return
        # 云端订单（任何 job 带 task_id）→ 它的来源/明细由云端订单自己维护，
        # 不能借 /api/local_orders 把 source 改写成 'local'（2026-10-18 现场：小程序订单
        # 打印后变「本地」）。后端也有同一道闸门（热部署即生效），这里是客户端侧的第一道。
        if any(int(getattr(j, "task_id", 0) or 0) > 0 for j in jobs):
            return
        # 本地临时号（-L / LOCAL-）不是云端号：云端没有这一行，上传只会造出一条"号长得像
        # 本地号"的订单，随后换号流程还会再建一条（重复/错账）。等换号后由同步流程补报。
        _upper_num = str(order_number or "").upper()
        if "-L" in _upper_num or _upper_num.startswith("LOCAL-"):
            _GUI.logger.debug(f"预留上报跳过本地临时号: {order_number}")
            return
        files_data = []
        total = 0.0
        _order_fields = self._order_file_order_fields(jobs, tab_key)
        for _pos, j in enumerate(jobs):
            cost = self._calc_job_cost(j)[0]
            total += cost
            _phys_pages = self._job_physical_pages(j)
            files_data.append({
                "file_name": j.display_name or os.path.basename(j.file_path),
                "copies": j.copies,
                "page_count": j.page_count,
                "cost": round(cost, 2),
                "duplex": j.duplex if _phys_pages > 1 else "off",
                "page_range": j.page_range,
                "color_mode": _GUI.normalize_color_mode(getattr(j, "color_mode", "grayscale")),
                "collate": bool(getattr(j, "collate", True)),
                "pages_per_sheet": _GUI.normalize_pages_per_sheet(getattr(j, "pages_per_sheet", 1)),
                **_order_fields[_pos],
            })
        tab_extra = tab.calc_extra_total(total, self._config) if tab else 0.0
        total_price = round(total + tab_extra, 2)
        remark = (tab.remark or '')
        # 订单创建时间（#7）：**只认本标签页的创建时间**，绝不拿 PrintJob.finished_at 或
        # "现在"顶上 —— reserved 上报会在复制金额、补报、同步时反复触发，一旦用了可变的
        # 时间源，同一张订单的 created_at 会随每次上报漂移（旧实现在换号补报里就犯过这个错）。
        # 标签页还没有创建时间（老配置/极端路径）时补写一次，随后固定。
        created_at = self._mark_order_created(tab_key)
        payload = {
            "order_number": order_number,
            "status": "reserved",
            "created_at": created_at,
            "total_price": total_price,
            "files": files_data,
            "owner_name": (tab.owner_name or ""),
            "is_admin_print": bool(tab.is_admin_print),
            "remark": remark,
            # 接收设备（多设备接单）：本机 client_id，后端据此记录订单「接单设备」
            "client_id": client.client_id,
            "delivery_enabled": bool(tab.delivery_enabled),
            "delivery_location": tab.delivery_location or "",
            "urgency": tab.urgency or "低",
            "cover_page": bool(tab.cover_page),
            "cover_page_price": (tab.cover_page_price if tab else self._config.cover_page_price),
        }
        api_url = client.api_url or ""
        # S1-01：本机设备 token 优先（全局 token 2026-11-04 轮换后已失效，见取号处注释）
        token = client.auth_token or ""

        def _net():
            try:
                resp = _GUI.http_requests.post(
                    f"{api_url}/api/local_orders",
                    headers=_GUI.auth_headers(token, getattr(client, "client_id", "")),
                    json=payload, timeout=10,
                )
                if resp.ok and resp.json().get("success"):
                    self._cloudConnSyncLog.emit(
                        f"📋 预留订单已同步云端: {order_number} ({len(files_data)} 个文件)")
                else:
                    self._cloudConnSyncLog.emit(
                        f"⚠️ 预留订单同步失败: {resp.text[:120] if resp.text else '无响应'}")
            except Exception as e:
                self._cloudConnSyncLog.emit(f"⚠️ 预留订单同步失败: {e}")

        threading.Thread(target=_net, daemon=True).start()

    def _restart_convert_for_engine_change(self, rows_with_old_engine) -> int:
        """转换引擎被改过 → 作废旧 PDF 并按新引擎重新转换。

        为什么必须重转（2026-11-04 用户需求）：引擎只决定「转 PDF 那一步」由谁排版，
        而 PDF 在文件落地时就已经转好、挂在 `job.cached_pdf` 上。只改 `job.engine`
        不碰这份产物 ⇒ 面板写着 Word、实际打印的还是 WPS 转出来的那份；页数/方向/费用
        也全停在旧引擎的排版上（`.doc` 更硬：它的缓存 key 不带引擎后缀，再查一次缓存
        还会把旧 PDF 命中回来）。

        `rows_with_old_engine`：[(行号, 旧引擎)]，只含**真的换了引擎**的行 —— 改份数/
        双面等参数不会走到这里，否则每点一次面板都要重转一遍全部文件。

        返回真正发起重转的文件数。
        """
        jobs = self._get_current_jobs()
        pending = sorted({(int(r), str(old or "")) for r, old in (rows_with_old_engine or [])
                          if isinstance(r, int) and 0 <= r < len(jobs)})
        if not pending:
            return 0
        labels = {"word": "Word", "wps": "WPS", "libreoffice": "LibreOffice",
                  "powerpoint": "PowerPoint",
                  "auto": "自动", "wkhtmltopdf": "wkhtmltopdf",
                  "browser": "无头浏览器", "pandoc": "Pandoc"}
        started = 0
        for row, old_engine in pending:
            job = jobs[row]
            path = getattr(job, "file_path", "") or ""
            if not path:
                continue
            new_engine = self._resolve_engine(job)
            # ① 旧产物：新引擎会命中同一文件名时**必须删文件**，否则 _start_convert_worker
            #    又走缓存命中分支，等于没重转（判定见 _invalidate_pdf_for_engine）。
            self._invalidate_pdf_for_engine(job, old_engine, new_engine)
            # ② 页数归零：旧页数是旧引擎排版出来的。重转期间「开始打印」必须等新页数
            #    （_pending_page_count_stats：页数 0 + 线程仍在跑 ⇒ 拦住并提示），否则
            #    用户此刻点打印，PrintWorker 会拿「没有缓存的这一行」自己转一次，
            #    走的是自动降级链，未必是刚选的那个引擎。
            job.page_count = 0
            job.blank_tail = 0
            try:
                self._fill_table_row(row, job)
            except Exception:
                _GUI.logger.debug("引擎切换后重画行失败", exc_info=True)
            # ③ 按新引擎重转（云端任务能不能用 Office COM 仍由 ConvertWorker 内的 S1-04 闸门判定）
            _from_cloud = _GUI.job_is_from_cloud(job)
            try:
                self._start_convert_worker(
                    row, path, new_engine, tab_key=self._current_tab,
                    from_cloud=_from_cloud,
                    allow_cloud_com=bool(_from_cloud and self._cloud_com_allowed(job)))
                started += 1
            except Exception:
                _GUI.logger.debug("引擎切换后重新转换启动失败: %s", path, exc_info=True)
                self._log(f"⚠ 切换引擎后重新转换失败: {os.path.basename(path)}")
        if started:
            try:
                self._update_total_cost()
            except Exception:
                _GUI.logger.debug("重转后刷新合计失败", exc_info=True)
            def _eng_key_of(j):
                _e = os.path.splitext(getattr(j, "file_path", "") or "")[1].lower()
                if _e in (".md", ".markdown"):
                    return self._effective_md_engine(j)
                return self._resolve_engine(j)
            _names = "/".join(sorted({labels.get(_eng_key_of(jobs[r]), "?")
                                      for r, _old in pending}))
            self._log(f"🔄 转换引擎已改为「{_names}」，正在重新转换 {started} 个文件")
        return started

    def _invalidate_pdf_for_engine(self, job, old_engine: str, new_engine: str) -> bool:
        """作废这个任务引用的缓存 PDF（切引擎时用）。返回是否真的删了文件。

        判定方式：按**新引擎**重算一次缓存文件名 ——
        · 与旧 `cached_pdf` 同名 ⇒ 新引擎的下一次缓存查询会直接命中这份旧产物，必须删文件
          （LibreOffice、图片、表格是"一份源文件一个 key"，不带引擎身份）；
        · 不同名 ⇒ `.doc` / `.docx` 的 `_eword`/`_ewps` 分引擎缓存。只清引用、留文件：切回
          原引擎时还能直接命中，不必再开一次 Word/WPS。
        （2026-11-25 前 `.doc` 属于上面那类"不带引擎身份"的；现在它也按引擎隔离 ——
        WPS 生成的 .doc 页码是页脚文本框，Word 渲染会丢数字。）
        算不出 key（没有 MD5 / 路径异常）时按"会命中"处理 —— 宁可多转一次，也不能把旧引擎
        的排版当成新引擎的产物打出去。
        """
        cached = getattr(job, "cached_pdf", "") or ""
        if not cached or not os.path.isfile(cached):
            job.cached_pdf = ""
            return False
        _md5 = getattr(job, "source_md5", "") or ""
        _ext_inv = os.path.splitext(getattr(job, "file_path", "") or "")[1].lower()
        _same_key = True
        if _md5:
            try:
                if _ext_inv in (".ppt", ".pptx", ".dps"):
                    import ppt_printer as _pp
                    _ppt_opts = _GUI.resolve_ppt_print_options(
                        self._config.default_task_options,
                        getattr(job, "ppt_options", {}) or {})
                    _expected = _pp.cache_key(
                        _md5, getattr(job, "image_orientation", "auto") or "",
                        new_engine, _ppt_opts) + ".pdf"
                else:
                    _expected = _GUI.pdf_cache_key(
                        _md5,
                        getattr(job, "image_orientation", "auto") or "",
                        _GUI.cache_engine_for(getattr(job, "file_path", "") or "", new_engine,
                                         self._effective_md_engine(job))) + ".pdf"
                _same_key = (os.path.normcase(os.path.basename(cached))
                             == os.path.normcase(_expected))
            except Exception:
                _same_key = True
        if not _same_key:
            job.cached_pdf = ""
            return False
        _GUI.logger.debug("引擎切换（%s→%s）：删除旧引擎产物 %s",
                     old_engine or "?", new_engine, os.path.basename(cached))
        return self._purge_job_pdf_cache(job)
