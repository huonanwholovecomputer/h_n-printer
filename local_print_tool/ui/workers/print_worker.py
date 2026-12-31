# -*- coding: utf-8 -*-
"""打印 Worker：PrintWorker —— 统一 PDF 打印流程（GDI 优先）、手动双面两趟、攒批第 2 趟、大作业分块与出纸等待、失败记账与补救台账。

2026-12-22 单文件巨石拆分：自 gui.py 纯搬运。对外类名 / 行为不变。
依赖解析：gui.py 自定义的模块级名字 / 本地模块导入 / 测试会 monkeypatch 的名字通过 ``_GUI.<name>``
在调用时动态读取，保证测试 monkeypatch 与运行时重赋值语义等价；标准库与 PySide6 常规控件按需直接 import。
"""
from __future__ import annotations

import os
import shutil
import tempfile
import threading
import time
import pass2_watch
import paths
from typing import Optional
from PySide6.QtCore import QThread, Signal

import sys as _sys
_GUI = _sys.modules.get("gui")
if _GUI is None or not hasattr(_GUI, "APP_VERSION"):
    _GUI = _sys.modules.get("__main__")
if _GUI is None or not hasattr(_GUI, "APP_VERSION"):
    class _GuiProxy:
        """gui 模块尚未注册进 sys.modules（例如测试只 exec gui.py 的 import 段）时延迟解析。"""
        def __getattr__(self, name):
            mod = _sys.modules.get("gui") or _sys.modules.get("__main__")
            return getattr(mod, name)
    _GUI = _GuiProxy()

class PrintWorker(QThread):
    """
    后台打印工作线程。
    顺序处理任务列表中的每个文件：转换 → 打印 → 清理。
    通过信号与主界面通信。
    """

    # 信号定义
    progress = Signal(int, int, str)          # (current, total, status_text)
    log_message = Signal(str)                  # 日志消息
    job_finished = Signal(int, bool, str)      # (job_index, success, message)
    # 手动双面「半成品」：(job_index, 说明, 台账记录)。**不是失败**，不推进失败计数。
    # 第 1 趟的纸已经实打实出来了（跳过 / 翻纸超时 / 第 2 趟失败），只是还差第 2 趟；
    # 批次已经连同页序、合并 PDF 落进 duplex_remedy 台账，由主线程在「⚠ 半成品补救…」
    # 里补打第 2 趟或作废。判 failure 会让订单进终态 failed（本地单甚至不可回滚），
    # 而纸其实还能救 —— 2026-11-10 用户明确要求：「跳过」不能这么草率。
    job_stalled = Signal(int, str, object)
    all_finished = Signal(int, int)            # (success_count, fail_count)
    error_occurred = Signal(str)               # 全局错误
    # 首页（封面）没打出来：纸里少一页，必须在界面上留痕（🟡-E4，2026-11-10）
    cover_failed = Signal(str)
    # 图片转换后缓存信号：worker 只写 PDF 文件，主线程补索引
    # (source_md5, cached_path, name, ext, page_count, image_orientation)
    pdf_cached = Signal(str, str, str, str, int, str)
    # 手动双面：第 1 趟打完 → 请求主线程弹「请翻纸」提示（(说明文字, 超时秒)）。
    # 主线程用 worker.confirm_flip(True/False) 回执；worker 在此期间阻塞等待。
    flip_required = Signal(str, int)
    # 手动双面常驻窗：批次开始就发一次（主线程立刻显示窗口，而不是打完才弹一堆东西出来），
    # 批次结束（成功/失败/跳过）再发一次让主线程收尾关闭。
    duplex_announce = Signal(str)
    duplex_finished = Signal(str)
    # 手动双面「走到哪一趟」（2026-11-19 用户要求）：payload = {stage, reason, orders}
    #   stage: pass1 / pass2_wait / pass2 / pass1_skipped / pass2_skipped / pass2_failed / ''
    #   只在云端订单上有意义（本地 -L 单由离线库自己管）；主线程据此 POST
    #   /api/local/order_stage，写的是**显示层**字段（orders.duplex_stage / duplex_note），
    #   订单 status 与金额口径一个字都不动。
    duplex_stage = Signal(object)
    # 第 1 趟的「张数 + 预计秒数」（2026-10）：常驻窗据此显示计时器并按超时变色。
    duplex_plan = Signal(int, float)
    # 本批正在打印的「订单号」（2026-12-02 用户要求）：常驻翻纸窗顶部要能看见这一批是哪一单
    # （一次翻纸连着打好几单、云端单与本地 -L 临时单混在一起时，光看文件名分不清）。
    # payload = 订单号文本（一批多个订单用「、」连接）；空串 = 不知道 ⇒ 那一行隐藏。
    # 发在 duplex_waiting / duplex_announce 之前，窗口一出现就带着号；攒批第 1 趟不发
    # （攒批不走这个窗，见 _on_stack_announce）。
    duplex_order = Signal(str)
    # 上一个任务的纸还在出（打印队列没排空）→ 常驻窗进「等待上一个任务」态：立窗但**不计时**。
    # 队列排空之后才发 duplex_announce，第 1 趟计时从那一刻从 0 起跑。
    duplex_waiting = Signal(str)
    # 第 1 趟**实测**（张数, 秒数）→ 主线程写进该打印队列的档案，自动学习出纸速度
    # （T(n) ≈ a + b·n 的 a/b），下次预估更准。零额外用纸。
    duplex_speed_sample = Signal(int, float)
    # 「上一个任务的第 2 趟可能还在出纸」（2026-11-12）：新批次要开打第 1 趟时，若上一批
    # 第 2 趟还在预估窗口内，把这些信息交给常驻窗问操作员一句。
    # payload = (说明文案, 上一批张数, 上一批预估秒数, 上一批已用秒数)
    duplex_pass2_watch = Signal(str, int, float, float)
    # 上一批第 2 趟的**实测**（张数, 秒数）：只在操作员亲手按了「确定上一个任务已完成」时
    # 才发（到点自动放行不发 —— 那个数字没人看见纸，不可信）。写进同一份速度档案。
    duplex_pass2_sample = Signal(int, float)
    # 上一批第 2 趟的闸门放行了，但本批**没有手动双面批次**（单面直打 / 攒批）——
    # 不会有 `duplex_announce` 来接管常驻窗，请主线程把停在「已确认」态的窗口收掉
    # （2026-11-22 现场：确认后窗口一直盖在屏幕上，像卡住了）。
    duplex_gate_passed = Signal()
    # ── 攒批模式（多任务合并翻纸，2026-10）──
    # 本单第 1 趟**已排好页序、即将开打**时发射（payload=dict）：
    # 主线程据此把这一单落进纸叠清单（**打印前**就落盘，崩溃后才知道纸槽里有什么）。
    stack_entry_planned = Signal(object)
    # 本单第 1 趟结束：(seq, ok, message, 第 1 趟槽位数)
    stack_entry_done = Signal(int, bool, str, int)
    # 本单第 1 趟**物理出纸**完成：(seq, 张数, 实测秒数)。
    # 只有"后面还排着别的单"时才会发——那时 worker 不阻塞等出纸（见 stack_more_pending）。
    stack_entry_drained = Signal(int, int, float)
    # ── 空白页率拆单（2026-11-23 用户需求，口径见 blank_split.py）──
    # payload = dict：{hint, stat, threshold, sheets, blanks, percent, singles, duplex,
    #                  manual_duplex} —— manual_duplex=True 表示本机双面要人翻纸；
    # 确认框的「怎么做/好处/代价」按它选文案（自动双面机型没有翻纸这回事，见
    # blank_split.split_copy）。主线程弹确认框 →
    # worker.confirm_blank_split("split"/"whole", remember=…)；
    # worker 在此期间阻塞等待（与 flip_required 同一套回执范式）。
    blank_split_ask = Signal(object)
    # payload = dict：{hint, sheets, files, manual_duplex} —— 单面那一叠已打完，请操作员取走；
    # 主线程回执 worker.confirm_split_pickup(taken=True/False)；taken=False 照打不误。
    split_pickup = Signal(object)
    # 拆单常驻窗的阶段更新（2026-12-31 用户要求：整段拆单打印共用一个窗口）：
    #   blank 模式：{mode:"blank", stage:"printing_simplex"|"printing_rest", files, sheets}
    #   big_job 模式：{mode:"big_job", stage:"printing"|"waiting_next", index, total, ...}
    #   stage:"aborted" / "done" 仅用于让主线程收起窗口。
    # 询问与取纸确认仍走上面的 blank_split_ask / split_pickup（不改旧回执协议）。
    split_stage = Signal(object)

    def __init__(
        self,
        jobs: list[_GUI.PrintJob],
        printer_name: str,
        duplex_mode: str,
        keep_temp_pdf: bool,
        render_dpi: int = 0,
        cover_page: bool = False,
        cover_page_config: dict | None = None,
        manual_duplex_profile: _GUI.PrinterProfile | None = None,
        stack_mode: bool = False,
        stack_out_pdf: str = "",
        stack_seq: int = 0,
        stack_rotate: bool = True,
        stack_more_pending=None,
        paper: str = "",
        scale_mode: str = _GUI.SCALE_FIT,
        scale_percent: int = _GUI.SCALE_PERCENT_DEFAULT,
        pass2_watch=None,
        blank_split_interactive: bool = False,
        blank_split_ask: bool = True,
        blank_split_threshold: float = _GUI.blank_split.THRESHOLD_MANUAL,
        blank_split_min_blanks: int = _GUI.blank_split.THRESHOLD_BLANKS,
        coverage_enabled: bool = True,
        big_job_guard: tuple[int, int, int, bool] | None = None,
        big_job_interactive: bool = False,
        parent=None,
    ):
        super().__init__(parent)
        self._jobs = jobs
        self._printer_name = printer_name
        self._duplex_mode = duplex_mode
        self._keep_temp_pdf = keep_temp_pdf
        self._render_dpi = render_dpi
        self._cover_page = cover_page
        self._cover_page_config = cover_page_config or {}
        self._converter: Optional[_GUI.UniversalConverter] = None
        self._cancelled = False
        # 2026-12：任务级 md_engine 为空时跟随的全局默认（MainWindow 注入）
        self._md_engine_default: str = ""
        # 2026-12：兜底转换（缓存未命中）时用的全局版式默认（MainWindow 注入）——
        # 表格/演示文稿的 print_options 都从「任务自己的 xlsx_options/ppt_options >
        # 这份全局默认」解析，与 _start_convert_worker 同一口径。
        self._default_task_options: dict = {}
        # 手动双面（无自动双面器的机型）：档案来自 print_config.json 的 printer_profiles，
        # 人工确认过 auto_duplex=False 且 manual_duplex=True 才启用；否则一切照旧（驱动双面）。
        self._manual_profile = manual_duplex_profile
        # 攒批模式：本单**只打第 1 趟**，合并后的 PDF 写到 stack_out_pdf（批次目录里），
        # 第 2 趟由主线程在整叠上一次性打（gui.DuplexFlushWorker）。见 duplex_stack.py。
        self._stack_mode = bool(stack_mode)
        self._stack_out_pdf = stack_out_pdf or ""
        self._stack_seq = int(stack_seq or 0)
        self._stack_rotate = bool(stack_rotate)
        # 纸张大小（2026-11 用户需求 #11c）：全局默认（打印配置 paper_size，默认 A4），
        # 逐趟透传给 pdf_printer 的 paper= —— Word / PDF / 图片 都按同一纸张出纸。
        # 空串 = 沿用打印机默认（旧行为，仅当调用方没给值时）。
        self._paper = (paper or "").strip()
        # 打印缩放（2026-11-18 用户需求）：全局默认在「选项 → 打印缩放…」里配，
        # 逐趟透传给 pdf_printer 的 scale_mode= / scale_percent=（fit = 只缩不放，旧行为）。
        # 手动双面两趟、攒批整叠、封面、补救补打都用同一套值（同一张纸的正反面不能一大一小）。
        self._scale_mode, self._scale_percent = _GUI.pdf_printer.normalize_scale(
            scale_mode, scale_percent)
        # 「后面还排着别的单吗」回调（主线程给的无参可调用对象，worker 线程里只读一个 bool）。
        # 为真时攒批第 1 趟**不阻塞等物理出纸**：打完立刻收工、让下一单的第 1 趟马上进打印
        # 队列（spooler 按提交顺序出纸，连续几单的第 1 趟本来就该叠在一起）。2026-11-02 用户
        # 要求「允许提前把任务发送到打印机队列」，否则每单都要等上一单真打完才开下一单。
        self._stack_more_pending = stack_more_pending
        # 「上一批第 2 趟可能还在出纸」的计时器（主线程持有，跨 worker 存活）：
        # 第 2 趟一提交就 start()，下一个批次开打第 1 趟之前 snapshot() 问一句。
        # None = 不启用（脚本/旧调用方），一切照旧。
        self._pass2_watch = pass2_watch
        # ── 空白页率拆单（2026-11-23 用户需求；口径/阈值见 blank_split.py）──
        # 一单里「整份单面」和「双面」文件混排时，单面文件各占一张纸、背面全空（第 2 趟
        # 往那些槽位打空白占位页）。空白页率达到阈值 ⇒ 拆成两次：先打单面组 → 操作员把
        # 那一叠取走 → 再打双面组。支持/不支持自动双面的机型都走这条（用户要求），差别
        # 只在阈值（人工翻纸默认 40% / 自动双面默认 60%）与每个组怎么打。
        # blank_split_interactive=False ⇒ 不与界面交互（脚本/旧调用方）：达到阈值就直接拆，
        # 不弹框、不等取纸（日志留痕）。为 True 才发 blank_split_ask / split_pickup。
        self._blank_split_interactive = bool(blank_split_interactive)
        self._blank_split_ask = bool(blank_split_ask)     # 「超过阈值时先问一句」
        self._blank_threshold = float(blank_split_threshold or _GUI.blank_split.THRESHOLD_MANUAL)
        # 2026-12-31：按张数触发的绝对阈值（比例不够但空白张数够多也拆）；0 = 关掉
        try:
            self._blank_min_blanks = max(0, int(blank_split_min_blanks))
        except (TypeError, ValueError):
            self._blank_min_blanks = int(_GUI.blank_split.THRESHOLD_BLANKS)
        # 墨量覆盖率（2026-12-02 覆盖率计划 P1）：GDI 逐面渲染时顺手测灰度均值。
        # False ⇒ 一律不给 pdf_printer 传 sink（零测量开销）。采集异常绝不外抛。
        self._coverage_enabled = bool(coverage_enabled)
        # 大作业保护（2026-12-08）：(每块面数, 起分阈值, 块间停顿ms, 查不查打印机状态)。
        # 原样透传给 pdf_printer.print_pdf —— 口径（双面偶数切、手动双面/攒批不分块、
        # 虚拟打印机不分块）全部在那一层，这里只负责把配置带过去。
        self._big_job_guard = tuple(big_job_guard or (
            _GUI.pdf_printer.BIG_JOB_CHUNK_SIDES, _GUI.pdf_printer.BIG_JOB_CHUNK_THRESHOLD,
            _GUI.pdf_printer.BIG_JOB_CHUNK_PAUSE_MS, _GUI.pdf_printer.BIG_JOB_HEALTH_GATE))
        # 2026-12-31：大作业分块窗口只在人工交互的打印里启用（自动/无人值守路径必须
        # 保持「块间自动继续」，不能等一个没人点的按钮）。GUI 的 _start_print_worker
        # 按 interactive 传进来；直接构造 PrintWorker 的旧调用方默认 False = 旧行为。
        self._big_job_interactive = bool(big_job_interactive)
        self._big_job_active = False          # 本单是否已经有分块窗口在显示
        self._split_active = False            # 空白页拆单流程进行中（其子批次不再另开分块窗）
        self._chunk_event = threading.Event()
        self._chunk_reply = False
        # 回执：worker 发信号 → 主线程弹框 → confirm_blank_split()/confirm_split_pickup()
        self._split_ask_event = threading.Event()
        self._split_ask_reply = ""
        self._split_ask_remember = False
        self._pickup_event = threading.Event()
        self._pickup_taken = True
        # 翻纸回执：worker 发信号 → 主线程弹窗 → confirm_flip() 置事件
        self._flip_event = threading.Event()
        self._flip_continue = False
        # 出纸槽张数台账（本轮打印累计）：手动双面**批次之前**的直打作业（单面文件、
        # 首页）会先落在托盘里、压在本批下面。翻纸文案必须把它算进去，否则操作员照
        # "应有 N 张"永远数不够（判据失效），或者照"取出纸叠"把**整叠**搬进纸盘 2 ——
        # 多出来的纸就留在纸盘里、被后续作业当白纸用掉（文件静默丢失，零日志零报错）。
        # 现场：2026-10-15 订单 HN20261015-0008（照片先直打 + 申请书手动双面）。
        self._tray_sheets = 0
        # 手动双面走到哪一趟（只读展示用，**不参与任何打印判定**）：由
        # `_print_manual_batch` 在打第 1 趟 / 等翻纸 / 打第 2 趟前后写成
        # "第 1 趟进行中" / "等待翻纸" / "第 2 趟进行中"，批次结束清空。
        # 「🖨 本机队列」用它区分无自动双面机型的两趟（翻纸等待算**进行中**，
        # 不是排队）；自动双面机型整批只有一个作业，这里一直是空串。
        self._pass_state = ""
        # 本批落进补救台账的记录（dict）—— `_print_manual_batch` 在"跳过/超时/第 2 趟失败"
        # 时写入，run() 据此发 `job_stalled` 而不是 `job_finished(False)`。每批开始清空。
        self._stalled_record = None
        # 本轮打印已生成 N-up 拼版 PDF 的路径集合（页码范围与多页合一均已落在该 PDF 上）
        self._nup_applied_paths: set[str] = set()

    def set_md_engine_default(self, md_engine):
        """注入全局默认 Markdown 引擎（任务未自带 md_engine 时使用）。"""
        _e = str(md_engine or "").strip().lower()
        self._md_engine_default = _e if _e in _GUI.TASK_OPTION_MD_ENGINES else "auto"

    def set_default_task_options(self, options):
        """注入全局「默认任务参数」（表格/演示文稿兜底转换时解析版式用）。"""
        self._default_task_options = dict(options) if isinstance(options, dict) else {}

    def _effective_md_engine(self, job) -> str:
        """本任务实际生效的 Markdown 引擎：任务自带 > 全局默认 > auto。"""
        own = _GUI.normalize_md_engine(getattr(job, "md_engine", ""), allow_empty=True)
        if own:
            return own
        return self._md_engine_default or "auto"

    def _paper_for(self, jobs) -> str:
        """这批 job 出纸时该用的纸张；只要有一个成员不吃页面设置就返回 ""（驱动默认纸）。

        「默认任务参数 → 页面」的纸张只对**表格与图片**生效（2026-11-13 用户口径）；
        Word/PDF 有文档自带的页面设置，不能让全局 A4 去压它们的版面。合并作业 / 手动
        双面一趟 / 攒批一叠物理上都只有一个 DEVMODE，所以按**整批**判：混合批次走驱动
        默认纸。封面页不走这里（那是工具自绘的 A4 页，仍用全局纸）。
        """
        paths = [getattr(j, "file_path", "") or "" for j in (jobs or []) if j is not None]
        return _GUI.effective_paper(self._paper, paths)

    # 翻纸提示的超时（秒）：主线程的弹窗自带倒计时，这里只多留一点余量兜底，
    # 保证 GUI 万一没响应时 worker 也不会永久挂住。
    FLIP_TIMEOUT_SEC = 600
    FLIP_GRACE_SEC = 30

    def cancel(self):
        self._cancelled = True
        self.log_message.emit("[取消] 用户取消了打印任务")
        # 正在等翻纸回执时也要立刻放行，否则取消后还卡在等事件上
        self._flip_event.set()
        # 正在等「开始打印下一块」回执时同样立刻放行（取消 = 停止后续分块）
        self._chunk_reply = False
        self._chunk_event.set()

    def confirm_flip(self, cont: bool) -> None:
        """主线程回执：是否继续打第 2 趟（线程安全；可被主线程任意时刻调用）。"""
        self._flip_continue = bool(cont)
        self._flip_event.set()

    # ── 空白页率拆单的回执（主线程调用；与 confirm_flip 同一套范式）──
    def confirm_blank_split(self, choice: str, remember: bool = False) -> None:
        """主线程回执：这一单要不要拆成两次（"split" = 拆 / "whole" = 仍一次打完）。

        remember=True ⇒ 用户勾了「以后不再问」：本批之后由主线程写配置（worker 不落盘）。
        """
        self._split_ask_reply = str(choice or "").strip().lower()
        self._split_ask_remember = bool(remember)
        self._split_ask_event.set()

    def confirm_split_pickup(self, taken: bool = True) -> None:
        """主线程回执：单面那一叠操作员有没有取走（taken=False 也照打，只是不抹台账）。"""
        self._pickup_taken = bool(taken)
        self._pickup_event.set()

    def confirm_big_job_chunk(self, go: bool = True) -> None:
        """主线程回执：大作业分块窗口里操作员是否点了「开始打印下一块」（2026-12-31）。"""
        self._chunk_reply = bool(go)
        self._chunk_event.set()

    def _cloud_com_allowed(self, job) -> bool:
        """该云端任务是否允许走 Word/WPS COM（唯一判定点）。

        2026-10-28 起只看一条（判定本体在 `printer_config.cloud_word_com_allowed`）：
        **文件是否由管理员上传**。订单类型（`admin_self_print`）不再参与 —— 它是可变的
        结算位，拿它决定"要不要执行宏"是错的（现场 HN20261028-0002：管理员下单但类型是
        「接单」⇒ 旧规则强制 LO）。
        任务缺失字段（旧数据/旧后端）按 False 处理 —— 宁可按最严的 LibreOffice 走。
        """
        return _GUI.cloud_word_com_allowed(getattr(job, "uploader_is_admin", False))

    def _effective_nup(self, job: _GUI.PrintJob) -> int:
        """本任务实际生效的每版页数（不支持的格式一律返回 1）。"""
        nup = _GUI.normalize_pages_per_sheet(getattr(job, "pages_per_sheet", 1))
        if nup > 1 and _GUI.nup_layout.nup_applies(getattr(job, "file_path", "") or ""):
            return nup
        return 1

    def _job_color_mode(self, job: _GUI.PrintJob) -> str:
        """本任务的颜色模式（grayscale / bw / color）。"""
        return _GUI.normalize_color_mode(getattr(job, "color_mode", _GUI.COLOR_MODE_DEFAULT))

    def _job_collate(self, job: _GUI.PrintJob) -> bool:
        """本任务是否对照打印（True=1,2,3 1,2,3；False=1,1,1 2,2,2）。"""
        return bool(getattr(job, "collate", True))

    def _effective_pages(self, job: _GUI.PrintJob, print_path: str = "") -> int:
        """本任务**实际会打印**的有效版数（单页硬闸门的判据）；0 = 确实未知。

        若 print_path 已是本轮生成的 N-up 拼版 PDF，其页数本身就是折算范围与拼版后的物理版数；
        否则按原始 PDF 页数折算 page_range 与 pages_per_sheet。
        """
        if print_path and print_path in self._nup_applied_paths:
            try:
                _c = int(_GUI.count_pdf_pages(print_path) or 0)
                if _c > 0:
                    return _c
            except Exception:
                pass
        n = int(getattr(job, "page_count", 0) or 0)
        if n <= 1:
            for _p in (print_path, getattr(job, "cached_pdf", ""),
                       getattr(job, "file_path", "")):
                try:
                    if _p and os.path.isfile(_p) and str(_p).lower().endswith(".pdf"):
                        _c = int(_GUI.count_pdf_pages(_p) or 0)
                        if _c > 0:
                            n = _c
                            break
                except Exception:
                    continue
        if n <= 0:
            return 0
        try:
            eff = int(_GUI._count_pages_in_range(getattr(job, "page_range", "") or "", n))
        except Exception:
            eff = n
        nup = self._effective_nup(job)
        if eff > 0 and nup > 1:
            return _GUI.nup_page_count(eff, nup)
        return eff

    def _effective_duplex(self, job: _GUI.PrintJob, n_pages: int = 0) -> str:
        """本次实际该请求的双面模式：有效页数 == 1 ⇒ "off"（单页硬闸门，2026-10-17 事故）。

        现场：单页 docx 的 job.duplex="on" → 驱动弹 HP「双面打印说明」向导，打出一张
        空白页 + 正式页。1 页纸物理上不可能双面（配对需要 2 页），请求双面只会让驱动
        多走一张空白纸。放在**打印线程**里做硬闸门，才盖得住云端订单 / 旧配置 / 手工
        改坏的 job.duplex（主线程 `_on_convert_finished` 的归一化只在**转换完成那一刻**
        写一次：云端任务与本地文件都走那里，但旧配置里早就存在的 job、或没经过转换的
        PDF 直打，都不经过它）。
        页数未知(0) 不当作 1 页：保持请求原样（宁可交给驱动，也不能把多页文件误降单面）。
        """
        eff = int(n_pages or 0) or self._effective_pages(job)
        if eff == 1:
            return "off"
        if ((getattr(job, "duplex", "off") or "off") == "on"
                and self._simplex_covers_all(job)):
            # 「封面单独打印」把**所有**要打的页都选成单面 = 纯单面：没有一张纸能配成
            # 双面，硬走两趟只会第 2 趟整趟空白（白走纸、白翻一次）。交给驱动的单面
            # 路径，合并作业也按单面成段（否则驱动会把相邻两页挤到一张纸上）。
            return "off"
        return "on" if (getattr(job, "duplex", "off") or "off") == "on" else "off"

    def _driver_pairs_pages(self) -> bool:
        """本次双面请求会不会由**打印机硬件**把两页配到一张纸的两面。

        只影响一件事：合并作业里要不要在文件/副本之间补空白页（见 `_print_merged_group`）。
        · 档案明确 auto_duplex=False（无自动双面器）→ 驱动不会真双面（双面作业已走程序
          自己的两趟，或走驱动自带的手动向导弹窗），配对由那边负责；这里**不补**，
          补了只会白出空白纸；
        · 能力未确认 → 按"会双面"处理（与 `_sheets_of_job` 的出纸槽口径一致：宁可按会
          双面估算，也不要漏算配对）；
        · 虚拟打印机（Print to PDF / XPS / OneNote…）→ 不出纸、双面是空操作，页面根本
          不会两两配对，不补（否则导出的 PDF 里会多出空白页）。
        """
        p = self._manual_profile
        if p is not None and p.auto_duplex is False:
            return False
        try:
            from pdf_printer import is_virtual_printer
            if is_virtual_printer(self._printer_name):
                return False
        except Exception:
            pass
        return True

    def _simplex_pages_of(self, job: _GUI.PrintJob) -> set[int]:
        """「封面单独打印」勾选的**单面页**（1-based，已与页码范围求交）。

        开启每版多页（N-up）时封面单面不适用，返回空集。
        """
        if self._effective_nup(job) > 1:
            return set()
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

    def _simplex_covers_all(self, job: _GUI.PrintJob) -> bool:
        """「封面单独打印」把**本单所有要打的页**都标成单面（= 等价于纯单面）。

        这种情况必须按纯单面打：没有一张纸能凑出双面，硬走两趟只会第 2 趟整趟空白
        （白走一遍纸、白翻一次纸）。31 页的文件勾了「1-31」就是这种边界，操作员填错
        或"干脆全部单面"都会撞上。
        """
        if (getattr(job, "duplex", "off") or "off") != "on":
            return False
        sx = self._simplex_pages_of(job)
        if not sx:
            return False
        n = int(getattr(job, "page_count", 0) or 0)
        if n <= 0:
            return False
        try:
            sel = set(_GUI.selected_pages(getattr(job, "page_range", "") or "", n))
        except Exception:
            sel = set()
        if not sel:
            sel = set(range(1, n + 1))
        return bool(sel) and sx >= sel

    def _uses_manual_duplex(self, job: _GUI.PrintJob) -> bool:
        """该任务是否要走"程序自己分两趟 + 人工翻纸"。

        单页硬闸门（2026-10-17 现场事故）：有效页数 == 1 ⇒ **不是**手动双面 —— 1 页要靠
        一张空白占位纸才能凑成"一张纸的两面"，等于白走一趟纸、白翻一次纸；直接单面打
        一张更快也不会错。页数未知(0) 不当成 1 页（保持旧行为）。
        判据只用 job.page_count（**不解析 PDF**）：run() 里在 print_path 就绪后由
        `_print_one_job` 按真实 PDF 兜底，这里不该为判页数去读盘。
        （2026-10-18 曾试过在这里"页数未知时现数 PDF"：`verify_incident_single_page_duplex`
        的 G1/G2 是**故意**把"页数读不出来 + 手动档案 ⇒ 仍尝试两趟"钉死的——数不出来时
        宁可交给 `_print_one_job` 兜底，也不在这里替用户改判，已改回。）

        「封面单独打印」（2026-11-02）：勾了单面页后，一张纸的两面不再是"相邻两页"——
        驱动自己配对只会把封面和下一页配成一张纸。**只有程序自己分两趟**才能保证
        「第 1 页单面、第 2-31 页双面」这类混排的空白占位页落在正确的槽位上，所以
        只要存在"部分页单面"就一律走两趟（与机型无关：这类打印本来就要人工翻一次纸）。
        """
        p = self._manual_profile
        _eff0 = int(_GUI._count_pages_in_range(getattr(job, "page_range", "") or "",
                                                int(getattr(job, "page_count", 0) or 0)))
        _nup0 = self._effective_nup(job)
        if _eff0 > 0 and _nup0 > 1:
            _eff0 = _GUI.nup_page_count(_eff0, _nup0)
        if _eff0 == 1:
            return False
        if job.duplex == "on" and self._simplex_pages_of(job):
            # 全部页都是单面 ⇒ 等价纯单面（见 `_simplex_covers_all`）：交给正常单面路径
            return not self._simplex_covers_all(job)
        return bool(job.duplex == "on" and p is not None
                    and p.auto_duplex is False and p.manual_duplex)

    def _manual_flip_machine(self) -> bool:
        """本机双面是不是靠**人翻纸** —— 决定拆单文案说「要不要翻纸」。

        只看机型、不看这一单怎么打：拆单确认框讲的"接下来会发生什么"是机器行为，
        不是这一单的页序细节。档案明确 `auto_duplex=False` 且 `manual_duplex=True` 才算
        人工翻纸；档案缺失（能力未确认）按"驱动双面"处理 —— 与 `_uses_manual_duplex`
        的兜底一致（宁可说"不用翻纸"，也不要在自动双面机上教操作员翻纸，
        2026-11-23 用户现场指出）。
        """
        p = self._manual_profile
        return bool(p is not None and p.auto_duplex is False and p.manual_duplex)

    def _estimate_first_pass(self, sheets: int) -> float:
        """第 1 趟预估秒数（档案里实测样本 → a + b·n；没样本就是保守默认值）。

        sheets 用**槽位数**（含空白占位页）：空白页也要走纸，不能不算。"""
        p = self._manual_profile
        if p is None:
            return 0.0
        try:
            return float(p.estimate_first_pass(sheets))
        except Exception:
            return 0.0

    def _wait_pass1_output(self, pages: int, timeout: float = 120.0) -> dict:
        """第 1 趟送完后等纸出完 —— **操作员一点「继续」就立刻结束等待**。

        2026-11-11 用户口径：第 1 趟什么时候算打完由操作员决定，不由系统打印队列决定。
        所以这里不再是原来那句死等 `pdf_printer.wait_for_output()`（它会一直堵到 spooler
        排空/超时，打印机离线时还要白等到超时），改成 0.2 秒粒度轮询，三个出口：

          · 队列空了            → drained=True（正常路径；`queue_seconds` 就是第 1 趟出纸耗时）
          · 操作员点了继续/跳过  → interrupted=True，立刻返回（按他的表态走，不再等）
          · 探测不了/等待超时    → drained=False（detail 里写原因，由调用方决定怎么提示）

        返回 {"drained","queue_seconds","interrupted","detail"}。
        """
        t0 = time.perf_counter()
        try:
            _timeout = max(1.0, float(timeout))
        except (TypeError, ValueError):
            _timeout = 120.0
        deadline = t0 + _timeout
        detail = ""
        while True:
            if self._cancelled:
                return {"drained": False, "queue_seconds": time.perf_counter() - t0,
                        "interrupted": True, "detail": "cancelled"}
            if self._flip_event.is_set():
                return {"drained": False, "queue_seconds": time.perf_counter() - t0,
                        "interrupted": True, "detail": "operator"}
            # 只读探测（count_pending_print_jobs 内部 OpenPrinter/EnumJobs/ClosePrinter，
            # 不发、不删、不暂停任何作业）。返回 -1 = 探测不了（打印机离线/换了默认队列）
            # —— 与旧口径一致：**不为一次探测失败干等**，直接当"没排空"返回。
            pending = _GUI.count_pending_print_jobs(self._printer_name)
            if pending == 0:
                return {"drained": True, "queue_seconds": time.perf_counter() - t0,
                        "interrupted": False, "detail": ""}
            if pending < 0:
                return {"drained": False, "queue_seconds": time.perf_counter() - t0,
                        "interrupted": False, "detail": "EnumJobs 探测失败（打印机离线？）"}
            if time.perf_counter() >= deadline:
                return {"drained": False, "queue_seconds": time.perf_counter() - t0,
                        "interrupted": False,
                        "detail": f"等 {int(pages or 0)} 张纸超时（{_timeout:.0f}s 队列没排空）"}
            time.sleep(0.2)

    def _ask_operator_to_flip(self, plan, tray_foreign: int = 0, warn: str = "") -> bool:
        """请操作员翻纸：发信号 → 等主线程回执。超时/取消/跳过都返回 False。

        tray_foreign：本轮打印在**本批之前**已落进出纸槽、还压在本批下面的张数
        （直打的单面文件 / 首页 / 上一批）。>0 时文案必须把"槽里总数"与"只翻最上面
        N 张"说清楚 —— 否则操作员照"从出纸槽中取出纸叠"整叠搬进纸盘 2，多出来的纸
        就永远出不来了（被后续作业当白纸用掉，且全程无任何日志）。
        warn：出纸核对没通过时（队列没排空 / 卡纸）追加的醒目提示 —— 这时"应有 N 张"
        本身就不确定，必须让操作员先数清再翻（🟡6）。
        """
        if self._cancelled:
            return False
        first_pages = " ".join("空白" if p is None else str(p) for p in plan.pass_pages(1))
        second_pages = " ".join("空白" if p is None else str(p) for p in plan.pass_pages(2))
        n = int(plan.sheet_count)
        foreign = max(0, int(tray_foreign or 0))
        if foreign <= 0:
            # 出纸槽里只有本批的纸 —— 保持原文案（最常见的情形，一个字都不改）
            head = (f"第 1 趟已完成：出纸槽里应有 {n} 张纸"
                    f"（本趟打的是 {first_pages}）—— 数够再点继续。\n\n")
            step1 = "  1. 不改变方向，从出纸槽中取出纸叠。不要丢弃空白页面。\n"
        else:
            head = (f"第 1 趟已完成：出纸槽里共应有 {n + foreign} 张纸 —— 最上面 {n} 张是"
                    f"本批的（本趟打的是 {first_pages}），下面 {foreign} 张是本次一起打出的"
                    f"其它文件，不属于本批、不要一起搬走。\n\n")
            step1 = (f"  1. 不改变方向，从出纸槽中只取出最上面 {n} 张"
                     f"（下面那 {foreign} 张留在出纸槽里）。不要丢弃空白页面。\n")
        text = (
            head
            + "请按下面三步操作（原文来自 HP 驱动「双面打印说明」弹窗）：\n"
            + step1
            + "  2. 保持相同方向，将纸叠插入纸盘 2，使已打印面朝下。\n"
            + "     （不要翻面、不要重排）\n"
            + f"  3. 点「继续打第 2 趟」——随后打印 {second_pages}。\n\n"
            + "⚠ 翻纸期间不要让别的打印任务插进来（其它程序的手动打印、本工具别的任务都算）：\n"
            + "   第 2 趟要接着这叠纸打，中间插单就会串页。"
        )
        if warn:
            # 出纸核对没通过（队列没排空/卡纸/缺纸）：纸数本身不确定，先让人数清
            text = f"⚠ {warn}\n\n" + text
        # ⚠ 这里绝不能重置 `_flip_continue`、也不能 clear 事件：翻纸窗的「▶ 继续打第 2 趟」
        # 早在放行比例解锁那一刻就可点（2026-11-25 起先灰后亮）—— 操作员的回答会比它先到。
        # 2026-11-10 现场：14:54:13 点了「继续」，本函数立刻把回答抹成 False，而事件已被
        # set ⇒ wait() 秒返回、按「跳过」处理：纸刚出槽就被判成半成品（日志里
        # 「⏸ 等待人工翻纸」紧接「⚠ 本批是半成品」）。
        self.log_message.emit(f"⏸ 等待人工翻纸（最多 {self.FLIP_TIMEOUT_SEC // 60} 分钟）…")
        self.flip_required.emit(text, self.FLIP_TIMEOUT_SEC)
        if self._flip_event.is_set():
            # 已经回答过了（第 1 趟还在等出纸时就点了继续/跳过）：不再等，按那个回答走。
            if self._cancelled:
                return False
            self.log_message.emit(
                "▶ 翻纸已提前确认（点「继续」时本趟还在等出纸）—— 直接打第 2 趟"
                if self._flip_continue else
                "⏭ 翻纸已提前选择跳过 —— 本批按半成品处理，可稍后补救")
            return bool(self._flip_continue)
        if not self._flip_event.wait(self.FLIP_TIMEOUT_SEC + self.FLIP_GRACE_SEC):
            self.log_message.emit("⚠ 翻纸提示长时间无人确认，按「跳过本任务」处理")
            return False
        if self._cancelled:
            return False
        return bool(self._flip_continue)

    def _job_copy_pages(self, job: _GUI.PrintJob, print_path: str) -> list[list[int]]:
        """本任务**每一份**要打的页码（1-based，已应用页码范围）→ [[p…], [p…]]。"""
        try:
            n = int(_GUI.count_pdf_pages(print_path) or 0)
        except Exception:
            n = 0
        if n <= 0:
            return []
        try:
            import pdf_printer as _pp
            _rng = "" if (print_path in self._nup_applied_paths) else (getattr(job, "page_range", "") or "")
            sel = [i + 1 for i in _pp._parse_page_range(_rng, n)]
        except Exception:
            sel = []
        if not sel:
            sel = list(range(1, n + 1))
        return [list(sel) for _ in range(max(1, int(getattr(job, "copies", 1) or 1)))]

    @staticmethod
    def _merge_selected(items: list[tuple[str, list[int]]], out_path: str,
                        blank_after: Optional[list[bool]] = None) -> tuple[bool, str]:
        """按 [(pdf路径, 要取的 1-based 页码…)] 的顺序合并成一份 PDF（每份各占一段）。

        ⚠ 必须按**顺序**逐份 insert：`fitz.Select` 的页码顺序不被保留，靠它表达"两份"
        或"副本重复"都不可靠。这正是"一个作业打完整个订单"的落点：合成一份文档后
        只调一次 `print_pdf` ⇒ 只有一个打印作业，打印机连续成像、中间没有作业边界。

        blank_after：与 items 等长的布尔表，True = 这一段的**末尾补一张空白页**（尺寸取该段
        最后一页）。自动双面时页数为奇数的文件/副本必须补：驱动按"前一页/后一页 = 一张纸
        的两面"连续配对，不补的话下一段第 1 页会印在**这张纸的背面**（顾客拿到的文件背面
        印着下一个文件 = 串页，2026-10-21 现场）。空白页直接写进合并件，GDI / Sumatra /
        循环三条打印路径都会把它当成一页打出去。
        """
        try:
            import fitz
        except Exception as e:
            return False, f"合并 PDF 需要 PyMuPDF: {e}"
        pads = list(blank_after or [])
        pad_n = 0
        try:
            doc = fitz.open()
            try:
                for seg_i, (path, pages) in enumerate(items or []):
                    src = fitz.open(path)
                    try:
                        total = len(src)
                        # 空白页要盖住**这一张纸的背面** ⇒ 尺寸跟该段最后一页一致
                        last_rect = src[0].rect if total else fitz.Rect(0, 0, 595, 842)
                        for p in pages or []:
                            if 1 <= int(p) <= total:
                                last_rect = src[int(p) - 1].rect
                                doc.insert_pdf(src, from_page=int(p) - 1, to_page=int(p) - 1)
                    finally:
                        src.close()
                    if seg_i < len(pads) and pads[seg_i]:
                        doc.new_page(width=last_rect.width, height=last_rect.height)
                        pad_n += 1
                doc.save(out_path)
            finally:
                doc.close()
        except Exception as e:
            try:
                if os.path.isfile(out_path):
                    os.remove(out_path)
            except OSError:
                pass
            return False, f"合并 PDF 失败: {type(e).__name__}: {e}"
        extra = f"（含 {pad_n} 张文件间空白页）" if pad_n else ""
        return True, (f"已合并 {len(items or [])} 份 PDF{extra} → "
                      f"{os.path.basename(out_path)}")

    def _keep_partial_group(self, group: list[dict], merged: str,
                            merged_ids: set, reason: str) -> Optional[dict]:
        """合并作业"打了一部分就失败"→ 落「半成品补救」台账（返回记录，失败返回 None）。

        为什么不复用 `_keep_stall`：那个是手动双面批次的（有 `PrintPlan`、能重建两趟页序）。
        合并作业是**一整组单面/双面文件打成一个作业**，失败点在中间，哪几张纸出来了、
        是哪个文件的，程序无法可靠还原 —— 所以这里记 `STAGE_PASS2_PARTIAL`（"这叠纸不能
        再补打"），只保留 PDF 证据与任务快照，补救窗对它会**禁用「补打第 2 趟」**、
        只留「整单重打 / 作废」。硬凑一份页序去"补打"反而是猜。
        """
        try:
            rid = _GUI.duplex_remedy.make_id([r.get("id") for r in _GUI.duplex_remedy.load_all()])
            pdf_copy = ""
            if merged and os.path.isfile(merged):
                pdf_copy = _GUI.duplex_remedy.keep_pdf(str(merged), rid)
            items = []
            for _rec in group:
                if _rec.get("idx") not in merged_ids:
                    continue
                _job = _rec.get("job")
                items.append({
                    "idx": _rec.get("idx"),
                    "tab_key": str(getattr(_job, "tab_key", "") or ""),
                    "task_id": int(getattr(_job, "task_id", 0) or 0),
                    "order_id": int(getattr(_job, "order_id", 0) or 0),
                    "order_number": str(getattr(_job, "order_number", "") or ""),
                    "display_name": str(getattr(_job, "display_name", "") or ""),
                    "file_path": str(getattr(_job, "file_path", "") or ""),
                    "copies": int(getattr(_job, "copies", 1) or 1),
                    "duplex": str(getattr(_job, "duplex", "off") or "off"),
                    "page_range": str(getattr(_job, "page_range", "") or ""),
                    "page_count": int(getattr(_job, "page_count", 0) or 0),
                })
            rec = _GUI.duplex_remedy.make_record(
                stage=_GUI.duplex_remedy.STAGE_PASS2_PARTIAL,
                reason="合并作业打了一部分后失败：" + str(reason)[:300],
                printer=self._printer_name,
                paper=self._paper_for([r.get("job") for r in group
                                       if r.get("idx") in merged_ids]),
                dpi=self._render_dpi,
                scale_mode=self._scale_mode,
                scale_percent=self._scale_percent,
                items=items,
                pdf=pdf_copy,
            )
            rec["id"] = rid
            saved = _GUI.duplex_remedy.add(rec)
            return saved or None
        except Exception as e:
            self.log_message.emit(f"  ⚠ 半成品台账记录失败（{type(e).__name__}: {e}）")
            return None

    def _print_grouped(self, recs, offset_sides: int, total_sides: int):
        """把 recs 按「连续同参数」分组直打 → (offset_sides, total_sides, 成功数, 失败数)。

        这就是阶段 2a 的本体。抽成方法是因为「空白页率拆单」要把它**调用两遍**（先打
        单面组、取走，再打其余文件）—— 状态一律从参数进、从返回值出，别留在循环里。
        """
        ok_n = fail_n = 0
        if not recs:
            return offset_sides, total_sides, ok_n, fail_n
        groups: list[list[dict]] = []
        for rec in recs:
            if (groups and rec["idx"] == groups[-1][-1]["idx"] + 1
                    and rec["key"] == groups[-1][-1]["key"]):
                groups[-1].append(rec)
            else:
                groups.append([rec])
        for gi, grp in enumerate(groups, 1):
            # 诊断日志（只落文件）：分组边界 = 纸序的边界，现场"顺序不对"多半是这里合错了组
            try:
                _names = "、".join(
                    str((r.get("job") and getattr(r["job"], "display_name", "")) or "")
                    or os.path.basename(str(r.get("path") or "")) for r in grp)
                _GUI.logger.info(f"[顺序] 打印分组 第{gi}/{len(groups)}组 "
                            f"idx {grp[0]['idx']}-{grp[-1]['idx']} "
                            f"参数={str(grp[0].get('key'))[:120]}：{_names}")
            except Exception:
                pass
            # 逐文件结果（不是整组一个）：组里可能有"读不出页数"被排除在合并之外的文件，
            # 它们必须被单独报成败 —— 整组一个结果会让它们被静默丢掉却报成功。
            res, pad_sides = self._print_merged_group(grp, offset_sides, total_sides)
            if pad_sides:
                # 自动双面在**文件分界**补的空白页也是真实送进打印机的一面 ⇒ 进度分母
                # 同步加（多份之间的分隔页已由各任务 `estimate_print_sides` 计入，别重复加）。
                # 不加的话状态栏会出现 "12/11 面" 这种读数（进度条被 Qt 夹住，但数字不对），
                # 而且后面几组的偏移会整体偏小。
                total_sides += int(pad_sides)
            for rec in grp:
                ok_g, msg_g = res.get(rec["idx"], (False, "打印结果缺失（内部错误）"))
                if ok_g:
                    ok_n += 1
                    # 这份纸已经落在出纸槽里了 → 记进台账：后面的手动双面批次翻纸时要靠它
                    # 算清"槽里到底有几张"（算少了操作员就会把不属于本批的纸一起搬走）
                    self._tray_sheets += self._sheets_of_job(
                        rec["job"], rec["copies"], rec["path"],
                        pages_override=int(rec.get("print_pages") or 0))
                else:
                    fail_n += 1
                self.job_finished.emit(rec["idx"], ok_g, msg_g)
            # 进度分母按"这一组实际打了多少面"推进（成功那几份的面数之和）。
            # ⚠ 这里**不夹上限**：夹了就再也回不去，预估值累计略超时进度会提前顶到 100%；
            #   `emit` 的那两处各自 min() 一次即可（纯观感）。
            offset_sides += sum(
                int(r.get("sides") or 0) for r in grp
                if res.get(r["idx"], (False, ""))[0]) + int(pad_sides or 0)
        if ok_n:
            self._arm_prev_output_watch(recs)
        return offset_sides, total_sides, ok_n, fail_n

    def _arm_prev_output_watch(self, recs: list) -> None:
        """★ 2026-12-01（Phase 4）：本批的纸已经全交给驱动了，但**还在纸路上走**。

        自动双面机型尤其明显：一个作业几十张，spooler 回报"打完"时纸常常只出来一半。
        这时候把下一单的 PDF 再发进去，驱动会把它当"同一个作业接着打" —— 纸从中间吐、
        页序错乱（2026-12-01 计划里现场实证）。

        所以这里给**下一次**开始打印留一个窗口：`_wait_prev_output_gate()` 在那头问一句。
        只按估计时间装窗口、不阻塞本线程（纸还在出，blocked 住没有任何好处）。
        手动翻纸机型不装：它的闸门是翻纸窗本身（硬规矩 12），多一个窗口只是多一次点击。
        """
        watch = getattr(self, "_pass2_watch", None)
        if watch is None or not recs:
            return
        try:
            if not bool(getattr(self._manual_profile, "auto_duplex", False)):
                return
            sheets = sum(
                self._sheets_of_job(
                    r["job"], r.get("copies", 1), r.get("path") or "",
                    pages_override=int(r.get("print_pages") or 0))
                for r in recs if r.get("path"))
            if sheets <= 0:
                return
            _samples = list(getattr(self._manual_profile, "speed_samples", None) or [])
            est = _GUI.speed_estimate.estimate_auto(sheets, _samples, auto_duplex=True)
            watch.start(int(sheets), float(est))
            self.log_message.emit(
                f"  ⏳ 已记下「这一单还在出纸」的时间窗（{int(sheets)} 张 ≈ {est:.0f}s）："
                f"下次开始打印前会先问一句")
        except Exception as e:      # 纯辅助，绝不因为估不出时间就影响打印
            _GUI.logger.debug(f"记录上一单出纸窗口失败（忽略）: {e}")

    def _print_merged_group(self, group: list[dict],
                            base_offset: int, total_sides: int) -> tuple[dict, int]:
        """把**连续同参数**的若干文件合并成**一个打印作业**打出去。

        返回 `({idx: (ok, msg)}, 额外面数)` —— 第一个是**逐文件**的结果（不是整组
        一个结果）。调用方按它逐条 `job_finished`。为什么不返回整组结果：组里可能有
        "读不出页数"的文件被排除在合并之外（见下），它们必须被单独打印、单独报成败；
        整组一个结果会让它们**被静默丢掉却报成功**（云端把那张单标 sent、顾客永远拿不到
        纸 —— 独立审查用 `[坏件, 2页, 3页]` 复现过）。
        第二个数是**比 `estimate_print_sides` 多出来的面数** = 文件与文件之间补的空白页
        （`estimate_print_sides` 只算了同一文件的多份之间的分隔页）。调用方要把它
        算进进度分母 —— 空白页也是真实送进打印机的一面。

        group 里每项：{idx, job, path, temp_pdf, copies, dpi, ori, duplex, sides, key}。
        日志与 progress 都按"这份文件第几面"报，界面上看不出与"每文件一个作业"的区别 ——
        区别只在打印机侧：**只有一个 StartDoc**，中间不再停下来重建设备上下文。

        **读不出页数的文件不参与合并、退回各自单打**（`_job_copy_pages` 返回 []）：
        用 `job.page_count` 兜底去"取页"会合出空文档、把 duplex 静默降成单面。

        **自动双面时必须补文件间空白页**（2026-10-21 现场「串页」）：驱动把一份文档的
        连续页两两配到一张纸的两面，页数为奇数的文件最后一张纸背面会接着印**下一个文件**
        的第 1 页 ⇒ 顾客拿到的文件背面是别人的内容、也没法按文件分开。所以每个"页数为奇数
        且后面还有内容"的文件/副本段尾补一张空白页（见 `_merge_selected`）。只在双面真由
        硬件配对时补（`_driver_pairs_pages`）；单面作业、无自动双面器的机型、虚拟打印机都不补。

        失败粒度：合并后的作业失败 = 参与合并的那几个文件一起失败（各自 report 各自的
        task_id）；被排除在外、单独打印的那几个各自报各自的成败。
        """
        merged: Optional[str] = None
        try:
            mergeable: list[dict] = []
            solo: list[dict] = []
            names: list[str] = []
            for rec in group:
                job, path = rec["job"], rec["path"]
                names.append(job.display_name or os.path.basename(job.file_path) or
                             f"#{rec['idx'] + 1}")
                if not path or not os.path.isfile(path):
                    return ({r["idx"]: (False, f"文件不存在: {getattr(r['job'], 'file_path', '')}")
                             for r in group}, 0)
                per = self._job_copy_pages(job, path)
                if not per:
                    # 读不出页数（损坏/加密）→ 不合并这一份，交回 `_print_one_job` 按真实
                    # PDF 兜底（它才是"1 页硬闸门"与大页数口径的裁决点）
                    solo.append(rec)
                    continue
                mergeable.append({**rec, "copies_pages": per})

            if len(mergeable) < 2:
                # 只有一份可合并（或都不可合并）→ 合并没有收益，直接逐份单打（保持旧行为）
                return self._print_solo_group(group, base_offset, total_sides), 0
            if (not bool(mergeable[0].get("collate", True))) and any(int(r.get("copies") or 1) > 1 for r in mergeable):
                # 非对照多份（1,1,1 2,2,2）需要 print_pdf 原生按非对照展开，直接走逐份单打
                return self._print_solo_group(group, base_offset, total_sides), 0

            # ── 合并段：每个文件的**每一份**各占一段（份数已在 `_job_copy_pages` 里重复）──
            segs: list[tuple[dict, list[int]]] = [
                (rec, pages) for rec in mergeable for pages in rec["copies_pages"]]
            # 空白页只补在"这一段后面还有内容"的位置：最后一段的背面本来就是空白，不用补。
            # 判据用**这一段实际要打几页**（页码范围/份数都已体现），不是 job.page_count。
            eff_duplex = str(mergeable[0].get("duplex") or "off")
            pad = bool(eff_duplex == "on" and self._driver_pairs_pages())
            blank_after = [
                bool(pad and len(pages) % 2 == 1 and i < len(segs) - 1)
                for i, (_rec, pages) in enumerate(segs)
            ]
            pads = sum(1 for b in blank_after if b)
            # 进度口径：`estimate_print_sides` **已经**把"同一个文件的多份之间"那张空白页
            # 算进分母了（奇数页 + 双面 + 多份），但**文件与文件之间**那一张没算。
            # 所以额外面数只数"文件分界"这一种：本组里页数为奇数、且后面还有文件的作业，
            # 每个多 1 面。直接拿 pads 加会重复计（多份 + 多文件时进度条反而打不满）。
            extra_sides = 0
            if pad:
                extra_sides = sum(
                    1 for rec in mergeable[:-1]
                    if rec["copies_pages"] and len(rec["copies_pages"][0]) % 2 == 1)
            paths: list[tuple[str, list[int]]] = [
                (rec["path"], pages) for rec, pages in segs]
            task_ref: list = []
            for i, (rec, pages) in enumerate(segs):
                task_ref.extend([(rec["idx"], rec["job"])] * len(pages))
                if blank_after[i]:
                    task_ref.append(None)     # 文件间空白页：进度文案要认得它（不是文件）
            merged = os.path.join(
                tempfile.gettempdir(),
                f"hn_merged_{os.getpid()}_{int(time.time() * 1000)}.pdf")
            ok_m, msg_m = self._merge_selected(paths, merged, blank_after)
            if not ok_m:
                return {r["idx"]: (False, msg_m) for r in group}, 0
            merged_ids = {rec["idx"] for rec in mergeable}
            head = "、".join(rec["job"].display_name or os.path.basename(rec["job"].file_path)
                            for rec in mergeable[:4])
            if len(mergeable) > 4:
                head += f" 等 {len(mergeable)} 个文件"
            self.log_message.emit(
                f"  → 合并打印 {len(mergeable)} 个文件为一个打印作业（少中断）：{head}")
            if pads:
                self.log_message.emit(
                    f"  ⚙ 自动双面：在 {pads} 处文件/副本分界补了空白页"
                    f"（页数为奇数的段后面补一张，否则下一份从这张纸背面接着印 = 串页）")
            n_merged = int(_GUI.count_pdf_pages(merged) or 0)
            if n_merged and n_merged != len(task_ref):
                self.log_message.emit(
                    f"  ⚠ 合并页数不符：实际 {n_merged} 页 / 各任务合计 {len(task_ref)} 面"
                    f"—— 已按实际页数打印，请核对页码范围与份数")
            _cov = self._new_coverage()
            ok, msg = _GUI.print_pdf(
                pdf_path=merged,
                printer_name=self._printer_name,
                copies=1,                      # 各文件的份数已经合并进 merged 了
                # 双面用**逐文件算好的生效值**（1 页文件 ⇒ off，不会被合并件页数带偏），
                # 组内所有文件这个值必然相同（它就是分组键的一项）
                duplex=eff_duplex,
                duplex_mode=str(mergeable[0]["key"][1] or self._duplex_mode),
                page_range="",                 # 已按各文件页码范围抽好页
                # 方向只影响日志/DEVMODE 文案（逐页按自己尺寸渲染），取**真正参与合并**的第一项
                orientation=str(mergeable[0].get("ori") or ""),
                progress_callback=self._group_progress_callback(
                    task_ref, base_offset, total_sides + extra_sides),
                dpi=int(group[0]["dpi"] or 0),
                paper=self._paper_for([r.get("job") for r in mergeable]),
                scale_mode=self._scale_mode,
                scale_percent=self._scale_percent,
                color_mode=str(mergeable[0].get("color_mode") or _GUI.COLOR_MODE_DEFAULT),
                coverage_sink=_cov,
                **self._big_job_kwargs(),
            )
            self._emit_big_job_done()
            if ok:
                self.log_message.emit(f"  ✓ {msg}")
            else:
                # 🔴-B6（2026-11-10 体检）：合并作业打了一半失败 —— 这是"纸已经出来一部分"
                # 的事实，绝不能再让上层/云端当成"什么都没打"去整组重打（已出的页会再出一遍）。
                _partial = _GUI.pdf_printer.is_partial(msg)
                self.log_message.emit(
                    f"  ✗ 打印失败: {_GUI.pdf_printer.strip_partial(msg) if _partial else msg}")
                if _partial:
                    _prec = self._keep_partial_group(group, merged, merged_ids, str(msg))
                    self.log_message.emit(
                        "  ⚠ 这一组已经打出了前面几页（纸在出纸槽里）—— 不会自动整组重打；"
                        + ("已记入「半成品补救」：请人工核对纸张后决定「整单重打」或「作废」"
                           if _prec is not None else
                           "半成品台账没记上，请人工核对该组文件已出纸多少再决定"))
            out = {i: (ok, msg) for i in merged_ids}
            # 覆盖率：一个合并作业只测出一条页序列，按"段"切回各文件（同一 run_id + seq）。
            # 失败不挂（打了一半的页不代表整份文件的覆盖率）。
            if ok and _cov is not None:
                try:
                    _pos = 0
                    _per: dict[int, list[int]] = {}
                    _blank_per: dict[int, int] = {}
                    for _i, (_rec, _pgs) in enumerate(segs):
                        _n = len(_pgs)
                        _chunk = _cov.pages[_pos:_pos + _n]
                        _pos += _n
                        _per.setdefault(_rec["idx"], []).extend(_chunk)
                        if blank_after[_i]:
                            _blank_per[_rec["idx"]] = _blank_per.get(_rec["idx"], 0) + 1
                    for _rec in mergeable:
                        _jb = _rec.get("job")
                        if _jb is None:
                            continue
                        _pp = _per.get(_rec["idx"], [])
                        if _pp:
                            _jb.coverage = _GUI.ink_coverage.make_result(
                                _cov.run_id, _pp, _blank_per.get(_rec["idx"], 0), "gdi")
                        else:
                            _jb.coverage = _GUI.ink_coverage.unmeasured(_cov.run_id)
                except Exception:
                    pass
            if solo:
                # 读不出页数的那些**单独打、单独报**（绝不能因为"没并进合并件"就当它成功了）。
                # ⚠ 必须**单独包一层 try**：合并件此刻已经把纸打出来了，若这里抛异常又被外层
                #   `except` 接住，会把**已经成功的 merged_ids 一起改写成失败** ⇒ 云端判失败
                #   重推 ⇒ 重复打印（独立审查用"桩抛异常"复现过）。异常只波及 solo 那几项。
                self.log_message.emit(
                    f"  ⚠ 其中 {len(solo)} 个文件读不出页数，不参与合并、按原样单独打印")
                try:
                    out.update(self._print_solo_group(solo, base_offset, total_sides))
                except Exception as e:
                    for rec in solo:
                        out[rec["idx"]] = (
                            False, f"单独打印异常：{type(e).__name__}: {e}")
            # 空白页只在这一组合并作业真的送出去之后才算"打过的面"；
            # 返回的是**额外面数**（文件分界补的那几张），多份之间的分隔页已在各任务
            # 自己的 `estimate_print_sides` 里，不能再算一遍。
            return out, (extra_sides if ok else 0)
        except Exception as e:
            return ({r["idx"]: (False, f"合并打印异常：{type(e).__name__}: {e}")
                     for r in group}, 0)
        finally:
            if merged:
                try:
                    if os.path.isfile(merged):
                        os.remove(merged)
                except OSError:
                    pass
            # 合并用的临时件由各文件自己的转换件兜着 —— 这里只清**本组**的转换件
            # （缓存件 _cleanup_temp_pdf 自己会跳过）
            for rec in group:
                self._cleanup_temp_pdf(rec["job"], rec.get("temp_pdf"))

    def _print_solo_group(self, group: list[dict],
                          base_offset: int, total_sides: int) -> dict:
        """逐份单打（合并无收益、或某份读不出页数时的**退路**）→ {idx: (ok, msg)}。

        **逐文件**返回：一个文件失败不该让同组其它文件连坐（它们各自有自己的 task_id 与
        云端回报），所以这里不返回"整组成败"。
        """
        out: dict = {}
        off = base_offset
        for rec in group:
            job, path = rec["job"], rec["path"]
            ok, msg = self._print_one_job(
                path, job, int(rec["copies"]), str(rec.get("ori") or ""),
                int(rec["dpi"] or 0),
                self._solo_progress_callback(rec, off, total_sides),
                task_ref=None)
            out[rec["idx"]] = (ok, msg)
            if ok:
                off += int(rec.get("sides") or 0)
        return out

    def _solo_progress_callback(self, rec: dict, base_offset: int, total_all: int):
        """单份打印的进度回调（页面在此份内部编号）。"""
        name = rec["job"].display_name or os.path.basename(rec["job"].file_path or "")

        def _on_side(page_seq: int, _task_total: int = 0):
            if self._cancelled:
                return
            self.progress.emit(base_offset + int(page_seq or 0), total_all,
                               f"正在打印: {name} ({page_seq}面)")
        return _on_side

    def _group_progress_callback(self, task_ref: list,
                                 base_offset: int, total_all: int):
        """合并作业的进度回调：把"第 k 面"映射回**是哪个文件的第几面**。

        task_ref 里的 `None` 是自动双面补的**文件间空白页**（没有归属文件）—— 文案要
        说清楚它是什么，不能拿前一份文件名凑数，否则日志里看起来像"这个文件多打了一面"。
        """
        def _on_side(page_seq: int, _task_total: int = 0):
            if self._cancelled:
                return
            idx = ""
            if 0 < int(page_seq or 0) <= len(task_ref):
                ref = task_ref[int(page_seq) - 1]
                if ref is None:
                    idx = " （文件间空白页）"
                else:
                    _i, _j = ref
                    idx = f" ({_j.display_name or os.path.basename(_j.file_path or '')})"
            self.progress.emit(base_offset + int(page_seq or 0), total_all,
                               f"正在打印: {page_seq}/{len(task_ref)}面{idx}")
        return _on_side

    # ── 墨量覆盖率（2026-12-02 覆盖率计划 P1）────────────────────────────
    # 口径唯一：测量只发生在 pdf_printer._print_pdf_native 的逐面循环里；这里只负责
    # ① 开一个 collector ② 打完把结果挂回 job.coverage ③ 合并作业按任务切分。
    def _new_coverage(self):
        """按配置开一个 collector；关掉/构造失败一律 None（绝不打断打印）。"""
        if not getattr(self, "_coverage_enabled", True):
            return None
        try:
            return _GUI.ink_coverage.CoverageCollector()
        except Exception:
            return None

    def _attach_coverage(self, job, collector, source: str | None = None) -> None:
        """把 collector 的结果挂到 job 上；一次都没测到 ⇒ source=unmeasured。"""
        if job is None or collector is None:
            return
        try:
            if getattr(collector, "calls", 0) <= 0:
                job.coverage = _GUI.ink_coverage.unmeasured(collector.run_id)
            else:
                job.coverage = collector.result(source)
        except Exception:
            try:
                job.coverage = _GUI.ink_coverage.unmeasured()
            except Exception:
                pass

    def _big_job_kwargs(self) -> dict:
        """大作业保护的四个参数 + 取消/日志回调（口径全在 pdf_printer，这里只是搬运）。

        手动双面/攒批走 `pages_override`，那条路在 pdf_printer 里**永远不分块**；
        这里照传不误（由那一层判定），免得两个地方各写一套条件。
        """
        _cs, _th, _pm, _gate = self._big_job_guard
        kw = {"chunk_sides": int(_cs), "chunk_threshold": int(_th),
              "chunk_pause_ms": int(_pm), "health_gate": bool(_gate),
              "should_stop": lambda: bool(self._cancelled),
              "on_log": self.log_message.emit}
        # 2026-12-31：只有人工交互的打印才挂分块窗口回调（自动/无人值守路径按旧行为
        # 「块间自动继续」，绝不能卡在一个没人点的按钮上）。空白页拆单流程进行中也不挂：
        # 它自己的常驻窗已经在显示进度，其内部子批次不再另开一个分块窗（同一个窗口）。
        if self._big_job_interactive and not self._split_active:
            kw["on_chunk_start"] = self._on_big_chunk_start
            kw["chunk_gate"] = self._big_chunk_gate
        return kw

    def _on_big_chunk_start(self, info) -> None:
        """大作业分块开始一块（在打印线程里被 pdf_printer 回调）→ 更新常驻窗。"""
        if not self._big_job_interactive or self._cancelled:
            return
        p = dict(info or {})
        self._big_job_active = True
        try:
            self.split_stage.emit({
                "mode": "big_job", "stage": "printing",
                "index": int(p.get("index") or 1),
                "total": int(p.get("total") or 1),
                "sides": int(p.get("sides") or 0),
                "all_sides": int(p.get("all_sides") or 0),
            })
        except Exception:
            _GUI.logger.debug("大作业分块窗口更新失败（忽略）", exc_info=True)

    def _big_chunk_gate(self, info) -> bool:
        """块边界：第 k 块出完 → 通知常驻窗切「等确认」并**等操作员点开始下一块**。

        与 `_ask_blank_split` 同一套回执范式：worker 发信号 → 主线程更新窗口 → 操作员点击
        → `confirm_big_job_chunk(go)` 置事件 → 本方法返回 → pdf_printer 继续/停止。
        取消（`_cancelled`）视同「不继续」；没有交互窗口的调用方根本不会挂这个回调。
        """
        if not self._big_job_interactive:
            return True
        if self._cancelled:
            return False
        p = dict(info or {})
        self._chunk_reply = False
        self._chunk_event.clear()
        try:
            self.split_stage.emit({
                "mode": "big_job", "stage": "waiting_next",
                "index_done": int(p.get("index_done") or 1),
                "total": int(p.get("total") or 1),
                "next_index": int(p.get("next_index") or 2),
                "sides_done": int(p.get("sides_done") or 0),
                "next_sides": int(p.get("next_sides") or 0),
                "all_sides": int(p.get("all_sides") or 0),
                "drained": bool(p.get("drained")),
            })
        except Exception:
            _GUI.logger.debug("大作业分块等待窗口更新失败（忽略）", exc_info=True)
            return True
        while True:
            if self._chunk_event.wait(0.2):
                break
            if self._cancelled:
                return False
        return bool(self._chunk_reply and not self._cancelled)

    def _emit_big_job_done(self) -> None:
        """一次 print_pdf 返回后：若它开过分块窗口，发 done 让窗口收起（2026-12-31）。"""
        if not self._big_job_active:
            return
        self._big_job_active = False
        try:
            self.split_stage.emit({"mode": "big_job", "stage": "done"})
        except Exception:
            pass

    def _print_one_job(self, print_path: str, job: _GUI.PrintJob, copies: int, orientation: str,
                       dpi: int, job_progress, duplex: str | None = None,
                       duplex_mode: str | None = None, page_range: str | None = None,
                       task_ref: list | None = None) -> tuple[bool, str]:
        """打一个任务（**一次提交**）：支持自动双面的机器走驱动双面，其余走单面。

        手动双面的任务不会走到这里：它们在 run() 里被"并入手动双面批次"，由
        `_print_manual_batch` 一次性打完（**整批只翻一次纸**）。

        `duplex/duplex_mode/page_range` 显式给出时**覆盖** job 上的值（合并作业用，见下）。
        `task_ref`：合并作业时给出"第 k 面属于哪个任务"（`_print_merged_group` 传）。
        仅用于**校验**合并后的页数确实等于各任务页数之和 —— 对不上说明页码/份数口径出错，
        宁可只记日志（页面已按顺序排好，打印本身仍然正确），也不静默忽略。
        """
        # 单页硬闸门（2026-10-17 现场事故）：按**真实 PDF** 数出的有效页数 == 1 ⇒ 传 "off"。
        # 这一道盖的是主线程归一化管不到的情形（云端订单 / 旧配置 / 手工改坏）；
        # 1 页请求双面会让驱动弹手动双面向导、多送一张空白纸走一趟。
        _eff_pages = self._effective_pages(job, print_path)
        _duplex = self._effective_duplex(job, _eff_pages)
        if _duplex != (getattr(job, "duplex", "off") or "off"):
            self.log_message.emit(
                f"  ⚠ 有效页数 {_eff_pages} 页 → 本次按单面打印"
                f"（1 页双面物理上不可能，请求双面会让驱动多走一张空白纸）")
        if task_ref:
            try:
                _real = int(_GUI.count_pdf_pages(print_path) or 0)
                if _real != len(task_ref):
                    self.log_message.emit(
                        f"  ⚠ 合并页数不符：实际 {_real} 页 / 各任务合计 {len(task_ref)} 面"
                        f"—— 已按实际页数打印，请核对页码范围与份数")
            except Exception:
                pass
        # ⚠ 合并路径**必须**显式给出 duplex/duplex_mode/page_range：
        #   · 合并件已经按各文件的页码范围抽好页（再传 page_range 会二次截断，还可能让
        #     "1 页硬闸门"按第一份的页码范围误判）；
        #   · 各文件的份数已经体现在合并件里 ⇒ copies 恒为 1。
        if duplex is None:
            duplex = _duplex
        if duplex_mode is None:
            duplex_mode = getattr(job, "duplex_mode", "") or self._duplex_mode
        if page_range is None:
            page_range = ("" if (print_path in self._nup_applied_paths)
                          else (getattr(job, "page_range", "") or ""))
        _cov = self._new_coverage()
        _ok, _msg = _GUI.print_pdf(
            pdf_path=print_path,
            printer_name=self._printer_name,
            copies=copies,
            duplex=duplex,
            duplex_mode=duplex_mode,
            page_range=page_range,
            orientation=orientation,
            progress_callback=job_progress,
            dpi=dpi,
            paper=self._paper_for([job]),
            scale_mode=self._scale_mode,
            scale_percent=self._scale_percent,
            collate=self._job_collate(job),
            color_mode=self._job_color_mode(job),
            coverage_sink=_cov,
            **self._big_job_kwargs(),
        )
        self._emit_big_job_done()
        self._attach_coverage(job, _cov)
        return _ok, _msg

    def _rotate_for_job(self, job: _GUI.PrintJob) -> bool:
        """本任务第 2 趟要不要旋转 180°：纸路径实测值 × 装订方向（长边补偿/短边不补偿）。"""
        p = self._manual_profile
        return _GUI.manual_duplex.rotate_second_for(
            p.second_rotate_180 if p else True,
            job.duplex_mode or self._duplex_mode,
        )

    def _pairs_pages(self, item) -> bool:
        """这一项在批次里会不会**真的双面配对**（== `_print_manual_batch` 里 `dup` 的判据）。

        item: (idx, job, print_path, temp_pdf)。单页文件（单页硬闸门）与 duplex=off 的单面
        文件每页各占一张纸、背面留空 ⇒ 不配对，装订方向对它也没有意义。
        """
        job = item[1]
        return (((getattr(job, "duplex", "off") or "off") == "on")
                and self._effective_pages(job, item[2]) > 1)

    def _sheets_of_job(self, job: _GUI.PrintJob, copies: int, print_path: str = "",
                       pages_override: int = 0) -> int:
        """本任务会往出纸槽里放几张纸（台账用：翻纸文案要说清"槽里共几张"）。

        单面 n 页 = n 张；双面 n 页 = ceil(n/2) 张 —— 但**只有驱动真的替我们双面时**
        才算半张：本机档案明确 auto_duplex=False 时驱动不会双面，每页还是各占一张纸，
        照 ceil 算会**少算**。能力未知（没有档案）时按"会双面"算 —— 宁可少报
        （操作员数到的只多不少），也不要多报（多报会让"数够再翻"永远数不够）。

        页数未知（云端任务还没分析出来）时**现数一遍实际打印的那个 PDF**，与 run()
        预估进度用的口径一致 —— 否则会按 1 页估，台账少算、文案又把人带偏。
        """
        n_pages = max(1, int(pages_override or job.page_count or 0))
        _pages_precomputed = int(pages_override or 0) > 0
        _nup_applied = bool(print_path and print_path in self._nup_applied_paths)
        if _nup_applied and not _pages_precomputed:
            try:
                _actual = int(_GUI.count_pdf_pages(print_path) or 0)
                if _actual > 0:
                    n_pages = _actual
            except Exception:
                pass
        elif job.page_count <= 0:
            for _p in (print_path, job.file_path, job.cached_pdf):
                try:
                    if _p and os.path.isfile(_p) and str(_p).lower().endswith(".pdf"):
                        n_pages = max(1, _GUI.count_pdf_pages(_p))
                        break
                except Exception:
                    pass
        if _nup_applied or _pages_precomputed:
            n_sel = n_pages
        else:
            try:
                n_sel = _GUI._count_pages_in_range(job.page_range or "", n_pages) or n_pages
            except Exception:
                n_sel = n_pages
        p = self._manual_profile
        driver_duplex = bool(p is None or p.auto_duplex)
        # 「封面单独打印」⇒ 本单由程序自己分两趟（见 `_uses_manual_duplex`），驱动不配对：
        # 每页各占一张纸，照 ceil(n/2) 算会少报一半。
        if (job.duplex or "off") == "on" and self._simplex_pages_of(job):
            driver_duplex = False
        return _GUI.duplex_stack.sheets_for(
            n_sel, (job.duplex or "off") == "on" and driver_duplex,
            max(1, int(copies or 1)))

    def _batch_sheets_of(self, rec: dict) -> int:
        """这个"本来要直打"的文件并进手动双面批次后占几张纸（单面 = 每页一张）。"""
        job = rec.get("job")
        path = str(rec.get("path") or "")
        n = 0
        try:
            n = int(_GUI.count_pdf_pages(path) or 0)
        except Exception:
            n = 0
        if n <= 0:
            n = max(1, int(getattr(job, "page_count", 0) or 1))
        if path in self._nup_applied_paths:
            n_sel = n
        else:
            try:
                n_sel = _GUI._count_pages_in_range(getattr(job, "page_range", "") or "", n) or n
            except Exception:
                n_sel = n
        # 单面文件 = 每页各占一张纸（背面留空），与 `manual_duplex.build_sheets` 一致
        return _GUI.duplex_stack.sheets_for(n_sel, False,
                                       max(1, int(getattr(job, "copies", 1) or 1)))

    def _can_join_manual_batch(self, rec: dict) -> bool:
        """"本来要直打"的文件能否并进本单的手动双面批次（整单一个作业）。

        2026-10-26 现场（HN20261026-0014）：一个订单里 3 页双面 + 1 页 + 2 页双面，
        spooler 里出现「单页文档测试.pdf」和「hn_duplex_batch_xxx.pdf」两个作业 ——
        1 页文件被单页硬闸门判成单面直打、于是另起一个作业。既然本单反正要翻一次纸，
        就把它并进同一份页序（`FilePlan(duplex=False)`：一张纸、背面留空）。

        三条全满足才并，任何一条不满足就留在 `pending` 按原样直打 —— 宁可多一个作业
        边界，也不能把文件打错/打丢：
        ① **页数读得出来**：批次是按"合并件的页码"排两趟的，读不出页数就取不到页，
           还可能把整批带失败（坏件仍走 `_print_merged_group` 的单独直打 + 单独报成败）；
        ② **DPI 与批次一致**：两趟只有一个渲染 DPI（`print_plan_pass` 不接逐文件 DPI），
           文件自己设过别的 DPI 就不能并进来；
        ③ 文件还在（转换失败的在准备阶段就报过成败，不会走到这里）。
        """
        job = rec.get("job")
        path = str(rec.get("path") or "")
        if job is None or not path or not os.path.isfile(path):
            return False
        try:
            if int(_GUI.count_pdf_pages(path) or 0) <= 0:
                return False
        except Exception:
            return False
        try:
            if int(getattr(job, "dpi", 0) or 0) not in (0, int(self._render_dpi or 0)):
                return False
        except Exception:
            return False
        return True

    def _cleanup_temp_pdf(self, job: _GUI.PrintJob, temp_pdf: Optional[str]) -> None:
        """清理转换出的临时 PDF（keep_temp_pdf 时先复制一份到桌面）。缓存的 PDF 不删。"""
        if not temp_pdf or not os.path.isfile(temp_pdf):
            return
        if self._keep_temp_pdf:
            original_base = os.path.splitext(os.path.basename(job.file_path))[0]
            dest_path = os.path.join(os.path.expanduser("~"), "Desktop", f"[转换]{original_base}.pdf")
            try:
                shutil.copy2(temp_pdf, dest_path)
                self.log_message.emit(f"  → 转换副本已保存到桌面: {os.path.basename(dest_path)}")
            except OSError as e:
                self.log_message.emit(f"  → 保存转换副本到桌面失败: {e}")
        try:
            os.remove(temp_pdf)
        except OSError as e:
            self.log_message.emit(f"  → 清理临时 PDF 失败: {e}")

    @staticmethod
    def _fmt_pages(seq) -> str:
        return " ".join("〔空白〕" if x is None else str(x) for x in seq)

    @staticmethod
    def _rotate_summary(plan) -> str:
        """第 2 趟的 180° 补偿摘要（整批同向 / 长短短混排两种说法）。

        混排是**正常**的：同一单里横向文件按 short-edge（不转）、竖版按 long-edge（转 180°），
        操作员动作不变（整叠原样放回），只是第 2 趟的每一面各转各的。
        """
        slots = list(getattr(plan, "second_pass", []) or [])
        rot = [bool(getattr(s, "rotate", False)) for s in slots]
        n_rot, n_all = sum(rot), len(rot)
        if n_all == 0 or n_rot == n_all:
            return "第 2 趟内容全部旋转 180° 补偿" if n_rot else "第 2 趟内容不旋转"
        if n_rot == 0:
            return "第 2 趟内容不旋转"
        return f"第 2 趟按各文件装订方向逐面补偿：转 180° {n_rot} 面、不转 {n_all - n_rot} 面"

    def _duplex_announce_text(self, items, plan, rotate: bool, tray_foreign: int = 0,
                              singles: Optional[list[str]] = None) -> str:
        names = "、".join((j.display_name or os.path.basename(j.file_path)) for _i, j, _p, _t in items)
        foreign = max(0, int(tray_foreign or 0))
        warn = ""
        if foreign > 0:
            # 常驻窗在第 1 趟**打印期间**就显示 → 操作员能提前知道槽里还有别的纸
            warn = ("\n⚠ 出纸槽里已经压着本次一起打出的 "
                    f"{foreign} 张纸（单面文件/首页，不属于本批）：翻纸时只取本批的 "
                    f"{plan.sheet_count} 张（在最上面），别把下面的一起搬进纸盘 2。")
        # 单面文件（duplex=off / 有效页数只有 1 页）也并进同一批：每页各占一张纸、
        # 背面留空 ⇒ 第 2 趟对应槽位打空白页（只走纸不打墨）。文案要说清，否则操作员
        # 看到"第 2 趟有空白页"会以为程序算错了。
        extra = ""
        if singles:
            extra = ("\n其中 " + str(len(singles)) + " 个是单面文件（每页各占一张纸、背面留空，"
                     "第 2 趟对应槽位是空白占位页）：" + "、".join(singles))
        return (
            f"本批 {len(items)} 个文件需手动双面：{names}"
            + extra + "\n"
            f"共 {plan.sheet_count} 张纸 —— 程序自己分两趟打（全程单面），中途只需翻一次纸。\n\n"
            f"第 1 趟（现在打）：{self._fmt_pages(plan.pass_pages(1))}\n"
            f"第 2 趟（翻纸后打）：{self._fmt_pages(plan.pass_pages(2))}\n"
            f"（{self._rotate_summary(plan)}）"
            + warn
        )

    @staticmethod
    def _duplex_order_text_of(items) -> str:
        """本批涉及哪些订单号（去重、按出现顺序，多个用「、」连）—— 翻纸窗顶部那一行。

        items: [(idx, job, print_path, temp_pdf)]。云端单是 `HN<日期>-<序号>`，本地临时单是
        `HN<日期>-L<序号>`，**都照原样显示**（别把 -L 过滤掉：操作员当场比对的可能就是他
        手上那张本地单）。没号 / 空批 ⇒ 空串（窗口据此隐藏那一行）。
        """
        nums: list[str] = []
        for it in items or []:
            try:
                _job = it[1]
            except (TypeError, IndexError):
                continue
            num = str(getattr(_job, "order_number", "") or "").strip()
            if num and num not in nums:
                nums.append(num)
        return "、".join(nums)

    def _wait_previous_output(self, pending: int = 0) -> dict:
        """等**上一个任务**的纸出完（打印队列排空）再开打本批第 1 趟。

        为什么要等：第 1 趟计时的起点必须晚于/等于真正开始送纸的时刻。上一单第 2 趟的纸
        还在出时起跑，计时就把别人的出纸时间算进了本单（现场：6 张纸「已用 02:07」而预估
        只有 42 秒），连同翻纸闸门、预警颜色一起带偏。

        队列本来就是空的（前面没有任何作业）⇒ 调用方压根不会进这里，这里也再兜一次：
        pending<=0 立刻返回，**一秒都不多等**（单任务零延迟）。

        等不到（队列卡住 / 打印机离线）⇒ 停在 QUEUE_GATE_TIMEOUT_SEC（120 秒，与
        wait_for_output 同一条上限），按既有「队列没排空」口径继续，由调用方写日志说明。

        Returns: {"waited": 秒, "drained": bool, "detail": str}（只进日志，不进计时/样本）
        """
        out = {"waited": 0.0, "drained": True, "detail": ""}
        try:
            if int(pending or 0) <= 0:
                return out
        except (TypeError, ValueError):
            return out
        t0 = time.perf_counter()
        # pages=0 ⇒ 余量只取 settle：这里等的是"队列排空 + 一点点出纸余量"，
        # 不是给本批算张数（本批的张数在 wait_for_output(pages=n1) 那一处）。
        w = _GUI.wait_for_output(self._printer_name, pages=0, timeout=_GUI.QUEUE_GATE_TIMEOUT_SEC)
        out["waited"] = round(time.perf_counter() - t0, 1)
        out["drained"] = bool(w.get("drained", False))
        out["detail"] = str(w.get("detail", "") or "")
        return out

    def _wait_prev_pass2_gate(self) -> tuple[bool, str]:
        """上一批的第 2 趟可能还在出纸：先问操作员一句，再开打本批第 1 趟（2026-11-12）。

        背景见 `pass2_watch.py`：第 2 趟是"一次提交进 spooler 就返回"，worker 早已收工、
        窗口也关了，纸还在打印机里出。这时新批次接着打第 1 趟，两批纸就会在出纸槽里
        叠成一摞（上一批的尾巴 + 本批的开头）⇒ 翻纸、页序、出纸槽计数全串。

        Returns: (proceed, msg)
          · (True, "")   → 照常开打第 1 趟（不在窗口内 / 操作员确认了 / 窗口到点）；
          · (False, msg) → 操作员在确认态里点了「跳过本任务」（本批还没送过一页纸）。
        """
        w = self._pass2_watch
        if w is None:
            return True, ""
        snap = w.snapshot()
        if not snap:
            return True, ""
        sheets = int(snap.get("sheets", 0) or 0)
        est = float(snap.get("estimate", 0.0) or 0.0)
        elapsed = float(snap.get("elapsed", 0.0) or 0.0)
        remaining = float(snap.get("remaining", 0.0) or 0.0)
        txt = (
            f"上一批（{sheets} 张）的第 2 趟可能还在出纸：已用 {_GUI.format_duration(elapsed)}"
            f" / 预计 {_GUI.format_duration(est)}。\n"
            "先看一眼出纸槽：上一批第 2 趟的纸都出齐了，就按「✔ 确定上一个任务已完成」——"
            "按了之后本批第 1 趟才开打，这一趟的耗时也会记进本机的出纸速度学习。\n"
            f"不按的话，{_GUI.format_duration(int(remaining))} 后也会自动开始（到点就不再等）；"
            "那样两批纸会叠在一起，翻纸时容易串页。"
        )
        self._pass_state = "等待上一批第 2 趟"
        self.log_message.emit(
            f"⏳ 上一批第 2 趟可能还在出纸（{sheets} 张 · 已用 {_GUI.format_duration(elapsed)} / "
            f"预计 {_GUI.format_duration(est)}）→ 先问操作员，本批第 1 趟暂不送纸")
        self.duplex_pass2_watch.emit(txt, sheets, est, elapsed)
        deadline = time.perf_counter() + max(0.0, remaining)
        try:
            while True:
                if self._cancelled:
                    w.release()
                    self.log_message.emit("  → 批次已取消：本批第 1 趟不再等上一批")
                    return False, "已取消：本批还没开始打印"
                if w.is_confirmed():
                    sec = float(w.confirmed_elapsed() or 0.0)
                    w.release()
                    self.log_message.emit(
                        f"✔ 已确认上一批第 2 趟打完了（{sheets} 张 · 已用 "
                        f"{_GUI.format_duration(sec)}）→ 记入速度样本，本批第 1 趟开打")
                    self.duplex_pass2_sample.emit(sheets, sec)
                    return True, ""
                if self._flip_event.is_set() and not self._flip_continue:
                    # 确认态里点的是「⏭ 跳过本任务」：本批一个字节都还没送进打印机，
                    # 直接按取消收尾（不写补救台账 —— 没有半成品纸）。
                    w.release()
                    self.log_message.emit("⏭ 操作员跳过：本批还没开始打印，已取消")
                    return False, "已跳过：本批还没开始打印"
                if time.perf_counter() >= deadline:
                    w.release()
                    self.log_message.emit(
                        f"⏳ 上一批第 2 趟的窗口到点（{_GUI.format_duration(est)} + 宽限），"
                        "没人确认也照常开始；这一趟不记速度样本（没人看见纸）")
                    return True, ""
                time.sleep(0.2)
        finally:
            self._pass_state = ""

    def _print_manual_batch(self, items, rotate: Optional[bool] = None, base_offset: int = 0,
                            total_sides: int = 0) -> tuple[bool, str, int]:
        """把本单的文件合并成**一批**：一次翻纸、两趟打完。

        items: [(idx, job, print_path, temp_pdf)]
        rotate: 整批统一的第 2 面 180° 补偿。**None（生产路径）= 每个文件按自己的装订方向**
                逐面补偿**（同一批里长边/短边可以混排，整批仍只翻一次纸）；给 bool 则整批
                统一用它（旧口径，历史验收脚本仍按它调用）。
        返回 (ok, msg, 物理面数)；物理面数用于推进进度条。

        **整单一个作业（2026-10-26 用户现场）**：本批不只装"需手动双面"的文件 —— 同一单里
        的 1 页文件 / duplex=off 的单面文件也并进来（按 `FilePlan(duplex=False)`：每页各占
        一张纸、背面留空 ⇒ 第 2 趟对应槽位是空白占位页）。这样 spooler 里一个订单只有
        「第 1 趟 / 第 2 趟」两个作业；旧写法要把单面文件先单独直打一遍，同一个订单就多出
        一个作业边界（现场 HN20261026-0014：3 页双面 + 1 页 + 2 页双面 = 3 个作业）。
        页序与配对仍**只由** `manual_duplex.plan_passes` 决定（与攒批模式同一条语义）。

        ⚠ 并进来的前提是它们**由本批自己打出来**（纸按计划插在纸叠中间）。**不要**改成
        "先单独直打、再在批次末尾补一张空白占位页"：2026-10-18 试过，占位页落在**堆顶**、
        真直打纸在**堆底**，第 2 趟的送纸窗口（槽位数 = 第 1 趟打出的张数）**永远取不到那张
        纸** ⇒ 直打纸照旧留着、还白打一张空白。独立审查用真纸堆物理模型复现过。
        """
        import pdf_printer as _pp
        # 「封面单独打印」让**自动双面机型**也走这条"程序自己分两趟"的路（勾选框是通用
        # 功能，不限于手动双面机型）。这类机器可能没有手动双面档案 ⇒ 用 PrinterProfile
        # 的默认参数（first=odd / 逆序 / 第 2 趟转 180°），它本来就是按 LaserJet 1020 的
        # 实测语义定的，对"整叠原样放回、face-down 出纸"的机器都成立。
        p = self._manual_profile or _GUI.PrinterProfile()
        # 本批的补救记录从头清空：上一批的半成品绝不能串进这一批的收尾判据
        self._stalled_record = None
        # 🟡-E3：台账写失败时要把合批 PDF 留在固定目录，那一次 finally 不能删它
        self._keep_merged_pdf = False
        # 本批的翻纸回执从头清空：这样"第 1 趟还在打时操作员就点了跳过"的预置答案能生效
        self._flip_continue = False
        self._flip_event.clear()
        # v7.28（2026-11-19 用户要求）：「这一单的手动双面走到哪一趟」上报给云端。
        #   需求原话：不支持自动双面的打印机要有「第一趟中 / 第二趟中 / 第二趟等待中」
        #   三个中间状态，任何阶段被跳过都要在失败原因里写清是哪一趟。
        #   实现：只发**显示层**字段（云端 orders.duplex_stage / duplex_note），
        #   订单 status、金额、页数口径全都不动（硬规矩 7/13）。
        _stage_orders: list[str] = []
        for _si, _sj, _sp, _st in items:
            _sn = str(getattr(_sj, "order_number", "") or "").strip()
            if _sn and _sn not in _stage_orders:
                _stage_orders.append(_sn)

        def _stage(stage: str, reason: str = "") -> None:
            """上报手动双面阶段（stage='' 表示这一单的双面流程结束）。"""
            if not _stage_orders:
                return
            try:
                self.duplex_stage.emit({"stage": stage, "reason": reason,
                                        "orders": list(_stage_orders)})
            except Exception:
                pass
        # 本批只有一个 DEVMODE：整批都是表格/图片才套用全局纸张，混合批次走驱动默认纸
        # （Word/PDF 用自己的页面设置，见 `_paper_for`）。第 1/2 趟与半成品台账同源。
        _batch_paper = self._paper_for([it[1] for it in items])
        # 诊断日志（只落文件）：合批的纸序就是 items 的顺序，第 2 趟按这个顺序取纸
        try:
            _GUI.logger.info(f"[顺序] 手动双面合批 文件数={len(items)} 整批旋转={rotate}")
            for _pos, (_idx, _job, _p, _t) in enumerate(items, 1):
                _nm = (str(getattr(_job, "display_name", "") or "")
                       or os.path.basename(str(_p or "")))
                _GUI.logger.info(f"[顺序]   {_pos}. idx={_idx}「{_nm}」"
                            f"页数={getattr(_job, 'page_count', 0)} "
                            f"份数={getattr(_job, 'copies', 1)} "
                            f"范围={getattr(_job, 'page_range', '') or '全部'}")
        except Exception:
            pass
        merged = os.path.join(tempfile.gettempdir(),
                              f"hn_duplex_batch_{os.getpid()}_{int(time.time() * 1000)}.pdf")
        try:
            ok, mmsg = _pp.merge_pdfs([it[2] for it in items], merged)
            if not ok:
                return False, f"手动双面批次：{mmsg}", 0

            # 合并后的页码是**同一份文档**的连续页码：每个文件按自己的页码范围取页，再整体偏移
            file_plans, off = [], 0
            _item_pages: list[list[int]] = []
            singles: list[str] = []
            mixed: list[str] = []
            for _idx, job, path, _t in items:
                n = _GUI.count_pdf_pages(path)
                if n <= 0:
                    n = max(1, job.page_count)
                _rng_m = "" if (path in self._nup_applied_paths) else (job.page_range or "")
                sel = [i + 1 for i in _pp._parse_page_range(_rng_m, n)]
                if not sel:
                    sel = list(range(1, n + 1))
                label = job.display_name or os.path.basename(job.file_path) or f"#{_idx + 1}"
                dup = ((getattr(job, "duplex", "off") or "off") == "on") and len(sel) > 1
                sx = self._simplex_pages_of(job) & set(sel)
                if not dup:
                    sx = set()          # 整份都单面：勾选框无意义，别把日志/页面文案写歪
                if not dup and label not in singles:
                    singles.append(label)
                elif sx and len(sx) < len(sel) and label not in mixed:
                    mixed.append(label)
                # 这份文件的第 2 面转不转，按**它自己**的装订方向算（横向文件是 short-edge、
                # 竖版是 long-edge），而不是整批一个开关 —— 这是"整单只翻一次纸"的前提。
                file_rot = (bool(rotate) if rotate is not None
                            else self._rotate_for_job(job))
                _cm = self._job_color_mode(job)
                _one_copy = _GUI.manual_duplex.file_plans_for_pages(
                    label, [off + x for x in sel], dup,
                    [off + x for x in sorted(sx)], file_rot, color_mode=_cm)
                file_plans.extend(_GUI.manual_duplex.expand_plans_for_copies(
                    _one_copy, max(1, int(job.copies or 1)), collate=self._job_collate(job)))
                _item_pages.append([off + x for x in sel])
                off += n

            plan = _GUI.manual_duplex.plan_passes(file_plans, copies=1, first=p.first,
                                             reverse_second=p.reverse_second,
                                             second_rotate_180=p.second_rotate_180)
            n1 = len(plan.first_pass)
            # 本轮**本批之前**已经落在出纸槽里、还压在本批下面的张数（没并进来的文件 /
            # 首页 / 上一批）。翻纸文案与"取出哪几张"都要靠它 —— 见 _ask_operator_to_flip。
            tray_foreign = max(0, int(getattr(self, "_tray_sheets", 0) or 0))

            # ── 半成品落台账（2026-11-10 用户要求）──
            # 第 1 趟的纸已经出来了，只是第 2 趟还没打（跳过 / 翻纸超时 / 第 2 趟失败）。
            # 旧写法在这里 `return False`，整批任务当场判失败：纸废了、订单进终态、本地单
            # 连回滚通道都没有，之后程序再没有任何入口能接着打第 2 趟。
            # 现在改成：合并 PDF 复制进台账目录 + 页序/纸张/打印机/任务快照一起落盘，
            # run() 发 job_stalled（不报失败），操作员在「⚠ 半成品补救…」里补打第 2 趟。
            # ⚠ 页序不在这里另算 —— 补打时由 duplex_remedy.build_plan() 再走一遍
            #   manual_duplex.plan_passes（与本次同一份 plan，见 file_plans 原样落盘）。
            def _keep_stall(reason: str, stage: str):
                def _fallback(detail: str):
                    # 台账写不进去也不能把「纸已经打了」这件事藏起来，更不能按失败上报
                    # （云端会以为一张都没打，重推时整单再出一遍）。取舍：
                    #   · 不写台账、但把合批 PDF 复制到一个固定目录并留在记录里；
                    #   · 上层照常发 job_stalled（**不** job_finished(False)）⇒ 云端不会被误导；
                    #   · 不设 remedy_pending（没有台账行可补打），操作员按日志里的路径人工重打。
                    _fallback_pdf = ""
                    try:
                        import shutil as _shutil
                        _fb_dir = os.path.join(_GUI.paths.get_app_data_dir(), "duplex_pending_pdf")
                        os.makedirs(_fb_dir, exist_ok=True)
                        _fallback_pdf = os.path.join(
                            _fb_dir,
                            f"stall-fallback-{time.strftime('%Y%m%d-%H%M%S')}.pdf")
                        _shutil.copyfile(merged, _fallback_pdf)
                        self._keep_merged_pdf = True     # finally 里不要删
                    except Exception:
                        _fallback_pdf = ""
                    self.log_message.emit(
                        f"  ⚠ 半成品台账记录失败（{detail}）"
                        f" → 不按失败上报（避免云端重推后整单再出一遍）；"
                        + (f"合批 PDF 已留到：{_fallback_pdf}" if _fallback_pdf
                           else "合批 PDF 也没能留下（磁盘满/无权限）"))
                    self.log_message.emit(
                        "  → 这一批的纸是半成品：请人工核对纸叠后重打（这一单不会被自动重推）")
                    self._stalled_record = {
                        "id": "", "reason": reason, "stage": stage,
                        "fallback": _fallback_pdf,
                    }
                    return self._stalled_record
                try:
                    rid = _GUI.duplex_remedy.make_id(
                        [r.get("id") for r in _GUI.duplex_remedy.load_all()])
                    pdf_copy = _GUI.duplex_remedy.keep_pdf(merged, rid)
                    rec = _GUI.duplex_remedy.make_record(
                        stage=stage, reason=reason, printer=self._printer_name,
                        paper=_batch_paper, dpi=self._render_dpi,
                        scale_mode=self._scale_mode,
                        scale_percent=self._scale_percent,
                        rotate_mode=(_GUI.duplex_remedy.ROTATE_FIXED if rotate is not None
                                     else _GUI.duplex_remedy.ROTATE_PER_FILE),
                        rotate=bool(rotate), first=p.first,
                        reverse_second=p.reverse_second,
                        second_rotate_180=p.second_rotate_180,
                        landscape_fill=bool(getattr(p, "landscape_fill", True)),
                        tray_foreign=tray_foreign, sheet_count=plan.sheet_count,
                        total_sides=plan.total_sides, file_plans=file_plans,
                        items=self._stack_entry_meta(items), pdf=pdf_copy)
                    rec["id"] = rid
                    rec = _GUI.duplex_remedy.add(rec)
                    # add() 在落盘失败时返回 {}（L2-4）；空 dict 不是「记录」，不能
                    # 当成功继续走正常收尾（否则 job_stalled 带空记录、无人置
                    # _batch_stalled，整批最后被报成「全部成功」）。与异常走同一兜底：
                    # 保留合批 PDF + 生成可识别占位记录，让上层仍发 job_stalled。
                    if not rec or not str(rec.get("id") or ""):
                        return _fallback("补救台账写入失败（add 未返回记录 id）")
                    self._stalled_record = rec
                    self.log_message.emit(f"  ⚠ 本批是半成品：{reason}")
                    self.log_message.emit(
                        f"  → 已记入「半成品补救」（{plan.sheet_count} 张纸、第 2 趟待打）"
                        f"：选项 → ⚠ 半成品补救…（补打第 2 趟 / 整单重打 / 作废）")
                    if not pdf_copy:
                        self.log_message.emit(
                            "  ⚠ 半成品 PDF 没能存进台账目录 —— 只能整单重打，无法只补第 2 趟")
                    return rec
                except Exception as e:
                    return _fallback(f"{type(e).__name__}: {e}")

            self.log_message.emit(
                f"  → 手动双面批次：{len(items)} 个文件"
                f"{f'（含 {len(singles)} 个单面文件，各占一张纸、背面留空）' if singles else ''}"
                f"{f'（含 {len(mixed)} 个封面单独打印文件：所列页各占一张纸、其余页两两配对）' if mixed else ''}"
                f" → {plan.sheet_count} 张纸，"
                f"一次翻纸打两趟（{p.first}/{'逆序' if p.reverse_second else '正序'}/"
                f"{self._rotate_summary(plan)}）")
            self.log_message.emit(f"     第 1 趟: {self._fmt_pages(plan.pass_pages(1))}")
            self.log_message.emit(f"     第 2 趟: {self._fmt_pages(plan.pass_pages(2))}")
            self.duplex_plan.emit(plan.sheet_count, self._estimate_first_pass(plan.sheet_count))
            # ★ 上一批的第 2 趟可能还在出纸（2026-11-12 用户现场）：先问操作员一句再送纸。
            #   放在 duplex_plan 之后、真正开打之前 —— 确认态里要能看到本批的张数/预估。
            _p2_ok, _p2_msg = self._wait_prev_pass2_gate()
            if not _p2_ok:
                return False, _p2_msg, 0
            # 订单号要在窗口出现之前送到（2026-12-02 用户要求：翻纸窗显示正在打印的订单号）。
            # 位置放在上一批第 2 趟确认**之后**：确认态问的是上一批，那一行此时留着上一批的
            # 号才对；确认完轮到本批，这里才换成新号。
            self.duplex_order.emit(self._duplex_order_text_of(items))
            _announce_txt = self._duplex_announce_text(items, plan, rotate, tray_foreign, singles)
            # ★ 上一个任务还在出纸（打印队列没排空）⇒ 常驻窗先进「等待」态、**不计时**；
            #   队列排空才发 duplex_announce → 第 1 趟计时从 0 起跑。等待时长因此既不进
            #   第 1 趟用时（_t_pass1 在它之后才取），也不进速度样本（否则斜率被带成负数、
            #   闸门自失效 —— 2026-10-18 踩过的坑）。队列本来就空则一秒都不多等。
            _pending = _GUI.count_pending_print_jobs(self._printer_name)
            if _pending > 0:
                self.duplex_waiting.emit(_announce_txt)
                self.log_message.emit(
                    f"  ⏸ 打印队列里还有 {_pending} 个作业（上一个任务还在出纸）：等它排空再开始"
                    f"本单第 1 趟 —— 这段等待不计入第 1 趟用时")
                _gate = self._wait_previous_output(_pending)
                if _gate.get("drained", True):
                    self.log_message.emit(
                        f"  ▶ 上一个任务已结束（等了 {_gate['waited']:.1f}s）→ 本单第 1 趟开始，"
                        f"计时从 0 起跑")
                else:
                    self.log_message.emit(
                        f"  ⚠ 等待上一个任务超时（{_gate['waited']:.1f}s 队列没排空"
                        + (f"：{_gate['detail']}" if _gate.get("detail") else "")
                        + "）→ 按既有「队列没排空」口径继续，等待时长不计入第 1 趟用时")
            self.duplex_announce.emit(_announce_txt)

            def _cb(base: int, slots):
                def _on_side(cur: int, _total: int):
                    lbl, _pg = slots[cur - 1] if 0 < cur <= len(slots) else ("", None)
                    self.progress.emit(base + cur, total_sides,
                                       f"正在打印: {lbl} ({cur}/{len(slots)}面)")
                return _on_side

            map1 = [(s.label, s.page) for s in plan.first_pass]
            map2 = [(s.label, s.page) for s in plan.second_pass]

            # 传给渲染层的"整趟默认"：rotate 显式给了就照它（旧口径），否则用档案里
            # 纸路径实测值 —— 逐面表（plan.pass_rotate）才是真正生效的那一份。
            _rot_arg = bool(rotate) if rotate is not None else bool(p.second_rotate_180)
            # 覆盖率：两趟共用一个 collector（PDF 页号在两趟之间不重叠，同页重复只记第一次）
            _cov = self._new_coverage()
            _t_pass1 = time.perf_counter()
            self._pass_state = "第 1 趟进行中"
            _stage("pass1", f"第 1 趟打印中（{plan.sheet_count} 张纸）")
            ok1, msg1 = _GUI.print_plan_pass(plan, merged, self._printer_name, 1,
                                        second_rotate_180=_rot_arg,
                                        progress_callback=_cb(base_offset, map1),
                                        landscape_fill=bool(getattr(p, "landscape_fill", True)),
                                        paper=_batch_paper,
                                        scale_mode=self._scale_mode,
                                        scale_percent=self._scale_percent,
                                        coverage_sink=_cov)
            if not ok1:
                # 🔴-B5（2026-11-10 体检）：第 1 趟**失败**时也要推台账 —— 驱动可能已经
                # 送出/弹出前几页（一部分纸在槽里、一部分没出），而这一支原来直接 return，
                # 后面的批次就以为槽是空的 → 翻纸时把别人的纸算成本批的，整叠错位。
                # 宁可多算（下次提示「下面还有 N 张」），不能少算。
                self._tray_sheets = max(int(getattr(self, "_tray_sheets", 0) or 0),
                                        tray_foreign + n1)
                self.log_message.emit(
                    f"  ⚠ 第 1 趟没打完（{msg1}）—— 出纸槽里可能有 {n1} 张里的前几张，"
                    "请清掉再重打")
                # L2-3（2026-11-17 审计）：驱动**真出过纸**时（PARTIAL_MARKER /
                # MID_PRINT_MARKER = StartPage 已执行，见 pdf_printer.py:21-45），出纸槽里
                # 可能已经压着本批前几张。只发日志再按失败 return，主线程和重启后的程序
                # 都以为槽是空的 —— 下一批翻纸就把别人的纸算成本批的（整叠错位）。
                # 这叠纸前几张的页序不可信 ⇒ 不能补打第 2 趟，只能整单重打/作废
                # ⇒ 记 stage=pass2_partial（补救窗对它的按钮正好是这两个）。
                # 一张都没出（无 marker）不记：纸叠没被动过，按普通失败上报重打即可。
                if _pp.is_partial(msg1):
                    _stage("pass1_skipped",
                           f"第 1 趟中途失败（{_pp.strip_partial(msg1)}），纸叠页序不可信")
                    _rec1 = _keep_stall(
                        f"手动双面第 1 趟中途失败: {_pp.strip_partial(msg1)}",
                        _GUI.duplex_remedy.STAGE_PASS2_PARTIAL)
                    _rid1 = str((_rec1 or {}).get("id") or "")
                    if _rid1:
                        return False, (f"手动双面第 1 趟中途失败: {msg1}"
                                       f"（出纸槽里可能已有本批前几张纸）—— 已记入"
                                       f"「半成品补救」：这叠纸页序不可信，不能补打第 2 趟，"
                                       f"请整单重打或作废"), n1
                    if _rec1 is not None:
                        return False, (f"手动双面第 1 趟中途失败: {msg1}"
                                       f"（出纸槽里可能已有本批前几张纸）—— 半成品台账没写成，"
                                       f"合批 PDF 已尽量留档，请人工核对后整单重打"), n1
                _stage("pass1_skipped", f"第 1 趟失败（{msg1}）")
                return False, f"手动双面第 1 趟失败: {msg1}", n1
            # 第 1 趟的纸已经压进出纸槽了：台账往前推 —— 下一批（长短边混排拆出的第 2 批）
            # 翻纸时就该把这一批的纸算成"槽里已有的"
            self._tray_sheets = tray_foreign + plan.sheet_count
            if self._cancelled:
                # 第 1 趟已出纸、第 2 趟不打了 ⇒ 用户口径里的「第二趟被跳过」
                _stage("pass2_skipped",
                       f"第二趟被跳过（第 1 趟已打出 {plan.sheet_count} 张纸，操作员取消）")
                _rec = _keep_stall(f"已取消（第 1 趟已打出 {plan.sheet_count} 张纸）",
                                   _GUI.duplex_remedy.STAGE_PASS1_DONE)
                if _rec is not None:
                    if str((_rec or {}).get("id") or ""):
                        return False, (f"已取消：第 1 趟已打出 {plan.sheet_count} 张纸，"
                                       f"第 2 趟未打 —— 已记入「半成品补救」，可稍后补打"), n1
                    return False, (f"已取消：第 1 趟已打出 {plan.sheet_count} 张纸，"
                                   f"第 2 趟未打 —— 半成品台账没写成，合批 PDF 已尽量留档，"
                                   f"请人工核对后重打"), n1
                return False, "已取消", n1

            # 第 1 趟的数据已经全交给打印队列了。**纸出完没有由操作员判断**：他一点
            # 「继续打第 2 趟」就算第 1 趟结束（2026-11-11 用户要求；旧口径是死等 spooler
            # 排空，打印机离线时还会白等到超时）。这个等待随时可被那次点击打断，只承担两件事：
            #   ① 给「应有 N 张纸」一个事后诊断（数不够就先别翻）；
            #   ② 量一笔**不掺操作员手速**的第 1 趟用时（写速度样本）。
            # ⚠ 超时按本批张数缩放（2026-11-22 现场 HN20261122-0041）：固定 120s 对 32 张
            #   纸（预估 186s）必然先到点 —— 程序在纸还在出的时候就宣布「第 1 趟已打完 32 张纸」
            #   并弹「可能没全出来」，操作员随后一点「继续」，第 2 趟就压在还在出的纸后面。
            #   改成「预估 × 1.2 + 30s，且不低于 120s」：正常批次按自己的预估等，
            #   打印机真卡住时操作员仍可随时点「继续」（点击优先，见硬规矩 12）。
            _p1_est = self._estimate_first_pass(n1)
            _p1_timeout = max(120.0, float(_p1_est) * 1.2 + 30.0)
            w = self._wait_pass1_output(n1, timeout=_p1_timeout)
            # 🟡6：队列没排空 = 纸不一定全出来了（离线/卡纸/缺纸）。以前这里只把这条事实
            # 用在不写速度样本上，翻纸提示照旧说"应有 N 张，数够再翻" —— 操作员数不够 N 张
            # 时没有任何退路（照翻就串页，不翻只能干等超时）。现在把不确定直接摆到提示窗上。
            _drained = bool(w.get("drained", False))
            _interrupted = bool(w.get("interrupted", False))
            _drain_warn = ""
            if _interrupted:
                self.log_message.emit(
                    f"  ▶ 操作员先点了「继续」（第 1 趟送出口 {w.get('queue_seconds', 0.0):.1f}s）"
                    " —— 第 1 趟到此为止，不再等打印队列排空")
            elif not _drained:
                _drain_warn = (
                    f"打印队列 {w.get('queue_seconds', 0)}s 内没有排空（打印机离线 / 卡纸 / 缺纸？）"
                    f" —— 第 1 趟的 {plan.sheet_count} 张纸可能没全出来：先数清再翻；"
                    f"少一张就点「跳过」，这一批会记入「半成品补救」，等纸补齐后再补打第 2 趟")
                self.log_message.emit("  ⚠ " + _drain_warn)
            if tray_foreign > 0:
                self.log_message.emit(
                    f"  → 第 1 趟出纸（队列 {w['queue_seconds']:.1f}s）："
                    f"出纸槽里共应有 {plan.sheet_count + tray_foreign} 张纸 —— 最上面 "
                    f"{plan.sheet_count} 张是本批的，下面 {tray_foreign} 张不要动")
            else:
                self.log_message.emit(
                    f"  → 第 1 趟出纸（队列 {w['queue_seconds']:.1f}s）："
                    f"出纸槽里应有 {plan.sheet_count} 张纸，请数够再翻")
            # 第 1 趟实测 = 送完数据 → 队列排空（`_wait_pass1_output` 量到的 queue_seconds）。
            # 不掺操作员手速（他从"纸出齐"到点「继续」的时间不计入），也不再扣静置余量
            # （那个余量随 wait_for_output 一起退了）。异常样本由 add_speed_sample 内部丢弃。
            _elapsed1 = float(w.get("queue_seconds", 0.0) or 0.0)
            if _elapsed1 > 0:
                _est1 = self._estimate_first_pass(n1)
                self.log_message.emit(
                    f"  ⏱ 第 1 趟实测 {_elapsed1:.1f}s（{n1} 张，预估 {_est1:.1f}s）"
                    f"（是否写进速度样本由主线程按物理可信度判定，见紧跟着的一条）")
                if _drained:
                    # 一个信号两个用途：① 主线程写档案自动学习；② 常驻窗按这个权威值冻结计时
                    # （界面自己那个时钟只做兜底：信号没到（异常路径）时它照样能冻结）
                    self.duplex_speed_sample.emit(int(n1), float(_elapsed1))
                elif _interrupted:
                    self.log_message.emit(
                        "  ⚠ 操作员先点了「继续」（队列还没排空）→ 这段时长代表不了纸出完，"
                        "本次实测不写进速度样本")
                else:
                    # 队列 120s 内没排空 = 这段"实测"里混着我们的出纸等待超时，不是打印机耗时；
                    # 写进档案会把预估拉长到十几秒/张（打印机离线/卡纸时尤其明显）。
                    self.log_message.emit(
                        "  ⚠ 出纸等待超时（队列没排空）→ 本次实测不写进速度样本")

            self._pass_state = "等待翻纸"
            # 「第二趟等待中」：第 1 趟的纸已经在槽里，就等操作员翻纸点「继续」
            _stage("pass2_wait",
                   f"第一趟已打完 {plan.sheet_count} 张纸，等待翻纸")
            if not self._ask_operator_to_flip(plan, tray_foreign, warn=_drain_warn):
                if self._cancelled:
                    _reason = f"已取消（第 1 趟已打出 {plan.sheet_count} 张纸）"
                else:
                    _reason = "翻纸未确认/被跳过（第 1 趟已打出，第 2 趟未打）"
                # 用户要求：阶段被跳过必须在失败原因里写清是**哪一趟**被跳过
                _stage("pass2_skipped",
                       f"第二趟被跳过（第 1 趟已打出 {plan.sheet_count} 张纸，"
                       f"第 2 趟未打，纸是半成品）")
                _rec = _keep_stall(_reason, _GUI.duplex_remedy.STAGE_PASS1_DONE)
                if _rec is not None:
                    if str((_rec or {}).get("id") or ""):
                        return False, (f"手动双面未完成：第 1 趟已打出（{plan.sheet_count} 张纸、"
                                       f"{self._fmt_pages(plan.pass_pages(1))}），第 2 趟未打印 —— "
                                       f"已记入「半成品补救」，纸留在出纸槽里别动，稍后补打第 2 趟"), n1
                    return False, (f"手动双面未完成：第 1 趟已打出（{plan.sheet_count} 张纸、"
                                   f"{self._fmt_pages(plan.pass_pages(1))}），第 2 趟未打印 —— "
                                   f"半成品台账没写成，合批 PDF 已尽量留档，请人工核对后重打"), n1
                return False, (f"手动双面未完成：第 1 趟已打出（{plan.sheet_count} 张纸、"
                               f"{self._fmt_pages(plan.pass_pages(1))}），第 2 趟未打印 —— "
                               f"纸叠是半成品，请人工处理"), n1

            self._pass_state = "第 2 趟进行中"
            _stage("pass2", f"第二趟打印中（{plan.sheet_count} 张纸）")
            # ★ 第 2 趟的纸还会出一会儿，但 print_plan_pass 提交完就返回、worker 随即收工
            #   （2026-11-12）：从这里起跑「上一批第 2 趟可能还在出纸」的计时，下一个批次
            #   开打第 1 趟之前会拿它拦一下（见 _wait_prev_pass2_gate / pass2_watch.py）。
            if self._pass2_watch is not None:
                try:
                    self._pass2_watch.start(plan.sheet_count,
                                            self._estimate_first_pass(plan.sheet_count))
                except Exception as _e:      # 计时器坏了绝不能影响真打印
                    self.log_message.emit(f"  ⚠ 第 2 趟计时器启动失败（继续打印）：{_e}")
            ok2, msg2 = _GUI.print_plan_pass(plan, merged, self._printer_name, 2,
                                        second_rotate_180=_rot_arg,
                                        progress_callback=_cb(base_offset + n1, map2),
                                        landscape_fill=bool(getattr(p, "landscape_fill", True)),
                                        paper=_batch_paper,
                                        scale_mode=self._scale_mode,
                                        scale_percent=self._scale_percent,
                                        coverage_sink=_cov)
            if not ok2:
                _stage("pass2_failed",
                       f"第二趟失败（{msg2}），纸是半成品，已记入半成品补救")
                _rec = _keep_stall(f"第 2 趟失败: {msg2}",
                                   _GUI.duplex_remedy.STAGE_PASS2_PARTIAL)
                if _rec is not None:
                    if str((_rec or {}).get("id") or ""):
                        return False, (f"手动双面第 2 趟失败: {msg2}（第 1 趟已打出，第 2 趟只打了"
                                       f"一部分）—— 已记入「半成品补救」：纸叠不能再补第 2 趟，"
                                       f"请整单重打或作废"), plan.total_sides
                    return False, (f"手动双面第 2 趟失败: {msg2}（第 1 趟已打出，第 2 趟只打了"
                                   f"一部分）—— 半成品台账没写成，合批 PDF 已尽量留档，"
                                   f"请人工核对后整单重打"), plan.total_sides
                return False, f"手动双面第 2 趟失败: {msg2}（第 1 趟已打出）", plan.total_sides
            # 两趟都打完 ⇒ 清掉中间态，结算页回到「已完成」
            _stage("")
            if _cov is not None:
                try:
                    for (_idx, _job, _p, _t), _ch in zip(
                            items, _cov.split_by_page_lists(_item_pages)):
                        _job.coverage = (_ch if _ch["pages"]
                                         else _GUI.ink_coverage.unmeasured(_cov.run_id))
                except Exception:
                    pass
            return True, (f"手动双面完成（{len(items)} 个文件 / {plan.sheet_count} 张纸 / 2 趟，"
                          f"只翻一次纸）"), plan.total_sides
        finally:
            self._pass_state = ""
            self.duplex_finished.emit("手动双面批次结束")
            try:
                # 🟡-E3：台账写失败时合批 PDF 已复制到固定目录（记录里带路径），这里别删
                if not getattr(self, "_keep_merged_pdf", False) and os.path.isfile(merged):
                    os.remove(merged)
            except OSError:
                pass
            self._keep_merged_pdf = False
            for _idx, job, _path, temp_pdf in items:
                self._cleanup_temp_pdf(job, temp_pdf)

    def _stack_entry_meta(self, items) -> list[dict]:
        """本单各任务的快照（回报云端 + 把 job 找回来都用它，崩溃后清单里也留一份）。"""
        meta = []
        for idx, job, _path, _t in items:
            meta.append({
                "idx": int(idx),
                "task_id": int(getattr(job, "task_id", 0) or 0),
                "order_id": int(getattr(job, "order_id", 0) or 0),
                "order_number": getattr(job, "order_number", "") or "",
                "display_name": (job.display_name or os.path.basename(job.file_path or "")),
                "file_path": job.file_path or "",
                "copies": max(1, int(getattr(job, "copies", 1) or 1)),
                "duplex": (getattr(job, "duplex", "off") or "off"),
                "page_range": getattr(job, "page_range", "") or "",
                "page_count": int(getattr(job, "page_count", 0) or 0),
            })
        return meta

    def _print_stack_pass1(self, items, cover_pdf: str, base_offset: int,
                           total_sides: int) -> tuple[bool, str, int]:
        """攒批模式：把本单（**整单**，含单面文件与封面页）打成第 1 趟，纸留在出纸槽里。

        与 `_print_manual_batch` 的差别就一条：**不等翻纸、不打第 2 趟**。
        第 1 趟出纸后本单就算"堆进纸叠"了，打印机立刻空出来收下一单
        （多任务合并的本质：多个任务的第 1 趟连续打，人工最后统一确认一次）。
        第 2 趟由主线程在整个纸叠上一次性打（DuplexFlushWorker）。

        为什么单面文件与封面页也在本单里：攒批期间出纸槽被这一叠**独占**，中间插进任何
        别的输出（哪怕是一张封面页）都会让整叠第 2 趟的逆序错位串页。它们在页序里各自
        占独立一张纸（FilePlan(duplex=False)），第 2 趟对应槽位是空白占位页（只走纸不打墨）。
        """
        import pdf_printer as _pp
        self._stack_entry_planned_emitted = False
        p = self._manual_profile
        if p is None:
            return False, "攒批模式需要打印机档案（手动双面参数）", 0
        if not self._stack_out_pdf:
            return False, "攒批模式缺少本单输出路径", 0

        paths: list[str] = []
        plans: list[dict] = []
        _stack_item_pages: list[list[int]] = []
        off = 0
        if cover_pdf and os.path.isfile(cover_pdf):
            # 封面页 = 独立单面纸：第 1 趟打它本身，第 2 趟给一个空白槽（消耗这张纸的背面）
            paths.append(cover_pdf)
            plans.append({"label": "封面页", "pages": [1], "file_pages": [1],
                          "duplex": False})
            off = 1
        try:
            for idx, job, path, _t in items:
                n = _GUI.count_pdf_pages(path)
                if n <= 0:
                    n = max(1, int(job.page_count or 1))
                _rng_s = "" if (path in self._nup_applied_paths) else (job.page_range or "")
                sel = [i + 1 for i in _pp._parse_page_range(_rng_s, n)]
                if not sel:
                    sel = list(range(1, n + 1))
                label = job.display_name or os.path.basename(job.file_path) or f"#{idx + 1}"
                dup = ((getattr(job, "duplex", "off") or "off") == "on" and len(sel) > 1)
                sx = self._simplex_pages_of(job) & set(sel)
                if not dup:
                    sx = set()          # 整份都单面：勾选框无意义
                paths.append(path)
                _rot = self._rotate_for_job(job)
                _cm = self._job_color_mode(job)
                _one_copy = _GUI.manual_duplex.file_plans_for_pages(
                    label, [off + x for x in sel], dup,
                    [off + x for x in sorted(sx)], _rot, color_mode=_cm)
                _expanded = _GUI.manual_duplex.expand_plans_for_copies(
                    _one_copy, max(1, int(job.copies or 1)), collate=self._job_collate(job))
                for _fp in _expanded:
                    plans.append({
                        "label": _fp.label,
                        "pages": list(_fp.pages),
                        "second_rotate": bool(_rot),
                        "file_pages": [x - off for x in _fp.pages],
                        "duplex": bool(_fp.duplex),
                        "color_mode": _fp.color_mode,
                    })
                _stack_item_pages.append([off + x for x in sel])
                off += n

            ok, mmsg = _pp.merge_pdfs(paths, self._stack_out_pdf)
            if not ok:
                _msg = f"攒批本单合并失败：{mmsg}"
                self.stack_entry_done.emit(self._stack_seq, False, _msg, 0)
                return False, _msg, 0

            file_plans = [_GUI.manual_duplex.FilePlan(fp["label"], list(fp["pages"]), bool(fp["duplex"]),
                                                 second_rotate=fp.get("second_rotate"),
                                                 color_mode=str(fp.get("color_mode", "") or ""))
                          for fp in plans]
            plan = _GUI.manual_duplex.plan_passes(file_plans, copies=1, first=p.first,
                                            reverse_second=p.reverse_second)
            n1 = len(plan.first_pass)
            self.log_message.emit(
                f"  → 攒批第 {self._stack_seq} 单：{len(items)} 个文件"
                + ("＋封面页" if cover_pdf else "")
                + f" → {plan.sheet_count} 张纸（本趟打第 1 面；第 2 趟等整叠一起打）")
            self.log_message.emit(f"     本单第 1 趟: {self._fmt_pages(plan.pass_pages(1))}")
            self.duplex_plan.emit(plan.sheet_count, self._estimate_first_pass(plan.sheet_count))
            self.duplex_announce.emit(
                f"🖐 攒批模式：正在打第 {self._stack_seq} 单的第 1 趟。\n"
                f"本单 {len(items)} 个文件"
                + ("＋封面页" if cover_pdf else "")
                + f"，{plan.sheet_count} 张纸。打完这一单程序不会停下来等翻纸 ——"
                  f"会直接开始下一单的第 1 趟，直到人工点「开始第 2 趟」。\n"
                  f"本单第 1 趟页序：{self._fmt_pages(plan.pass_pages(1))}\n"
                  f"⚠ 攒批期间出纸槽被这一叠独占：请勿在打印机上手动打印别的东西。")

            # **打印前**先把这一单报给主线程落进纸叠清单并写盘 —— 这样进程被杀/崩溃重启后，
            # 才知道出纸槽里那叠纸是由哪几单拼成的、第 2 趟该怎么打。
            # 纸张按本单成员判（整叠第 2 趟只有一个 DEVMODE，主线程会取"各单一致才用"）。
            _stack_paper = self._paper_for([it[1] for it in items])
            meta = self._stack_entry_meta(items)
            self.stack_entry_planned.emit({
                "seq": self._stack_seq,
                "pdf": os.path.basename(self._stack_out_pdf),
                "file_plans": plans,
                "page_count": int(off),
                "sheet_count": int(plan.sheet_count),
                "pass1_pages": list(plan.pass_pages(1)),
                "pass2_pages": list(plan.pass_pages(2)),
                # 本单打印时用的 first 约定（账本拿去判"这一份第 2 趟有没有内容"）
                "first": p.first,
                "rotate": bool(self._stack_rotate),
                "paper": _stack_paper,
                "items": meta,
                "state": _GUI.duplex_stack.STATE_PRINTING,
            })
            self._stack_entry_planned_emitted = True

            def _cb(base: int, slots):
                def _on_side(cur: int, _total: int):
                    lbl, _pg = slots[cur - 1] if 0 < cur <= len(slots) else ("", None)
                    self.progress.emit(base + cur, total_sides,
                                       f"正在打印(攒批): {lbl} ({cur}/{len(slots)}面)")
                return _on_side

            map1 = [(s.label, s.page) for s in plan.first_pass]
            _cov = self._new_coverage()
            _t_pass1 = time.perf_counter()
            ok1, msg1 = _GUI.print_plan_pass(plan, self._stack_out_pdf, self._printer_name, 1,
                                        second_rotate_180=self._stack_rotate,
                                        progress_callback=_cb(base_offset, map1),
                                        landscape_fill=bool(getattr(p, "landscape_fill", True)),
                                        paper=_stack_paper,
                                        scale_mode=self._scale_mode,
                                        scale_percent=self._scale_percent,
                                        coverage_sink=_cov)
            if self._cancelled:
                self.stack_entry_done.emit(self._stack_seq, False, "已取消", n1)
                return False, "已取消", n1
            if not ok1:
                self.stack_entry_done.emit(self._stack_seq, False,
                                           f"攒批第 1 趟失败: {msg1}", n1)
                return False, f"攒批第 1 趟失败: {msg1}", n1

            # 覆盖率（第 1 趟）：按文件切回各自 run。第 2 趟由整叠那里另测（同一 PDF 的
            # 另一批页），两边 run_id 不同，云端按 (order,file,run_id) 各存一行。
            if _cov is not None:
                try:
                    for _m, (_idx, _job, _p, _t), _ch in zip(
                            meta, items, _cov.split_by_page_lists(_stack_item_pages)):
                        _job.coverage = (_ch if _ch["pages"]
                                         else _GUI.ink_coverage.unmeasured(_cov.run_id))
                        _m["coverage"] = _job.coverage
                except Exception:
                    pass

            if self._stack_more_ahead():
                # 后面还排着别的单 ⇒ **不在这里等物理出纸**：立刻把这一单交出去，
                # 让下一单的第 1 趟马上进打印队列（spooler 按提交顺序出纸，连续几单的
                # 第 1 趟本来就该叠在一起）。出纸这件事交给守护线程盯着回报。
                # 现场诉求（2026-11-02）：攒批下同时点多个订单时，每单都要等上一单真的
                # 打完（含 120s 出纸等待 + 余量）才开下一单，打印机空转等"打完信号"。
                self.log_message.emit(
                    f"  → 攒批第 {self._stack_seq} 单第 1 趟已送入打印队列（{n1} 张）——"
                    f" 后面还排着别的单，直接接着打，出纸由后台核对")
                self.stack_entry_done.emit(self._stack_seq, True,
                                           f"第 1 趟完成（{plan.sheet_count} 张纸已堆入出纸槽）", n1)
                self._spawn_stack_drain_watch(int(n1), _t_pass1)
                return True, (f"攒批第 {self._stack_seq} 单第 1 趟已入队"
                              f"（{plan.sheet_count} 张）"), n1

            w = _GUI.wait_for_output(self._printer_name, pages=n1)
            self.log_message.emit(
                f"  → 攒批第 {self._stack_seq} 单第 1 趟出纸（{n1} 张，排队 {w['queue_seconds']}s "
                f"+ 余量 {w['margin_seconds']}s）—— 纸留在出纸槽里，别动")
            if not w.get("drained"):
                # 队列 120s 内没排空（打印机离线/卡纸/队列卡住）：纸到底出了几张，
                # 程序**看不见**。照旧按"第 1 趟已出纸"记账（与旧口径一致，不擅自判失败），
                # 但必须把不确定性说出来 —— 否则"6 张纸已堆入出纸槽"会被读成事实。
                self.log_message.emit(
                    f"  ⚠ 打印队列 {w['queue_seconds']}s 内没有排空（打印机离线/卡纸/"
                    f"队列卡住？）—— 本单纸数只能人工核对；点「开始第 2 趟」前务必数清"
                    f"进纸盒里的纸")
            _elapsed1 = time.perf_counter() - _t_pass1 - float(w.get("margin_seconds", 0.0) or 0.0)
            if _elapsed1 > 0 and w.get("drained", True):
                # 队列没排空时这段"实测"混着 120s 出纸等待超时，不是打印机耗时 → 不写样本
                self.duplex_speed_sample.emit(int(n1), float(_elapsed1))
            self.stack_entry_done.emit(self._stack_seq, True,
                                       f"第 1 趟完成（{plan.sheet_count} 张纸已堆入出纸槽）", n1)
            self.stack_entry_drained.emit(int(self._stack_seq), int(n1),
                                          float(max(0.0, _elapsed1)))
            return True, f"攒批第 {self._stack_seq} 单第 1 趟完成（{plan.sheet_count} 张）", n1
        except Exception as e:
            # 任何异常都必须报一次 entry_done：主线程靠它解除"出纸槽被独占"的占位，
            # 否则 _stack_pending_ctx 永远挂着 → 之后所有打印请求都排队（看起来像死锁）。
            msg = f"攒批第 1 趟异常：{type(e).__name__}: {e}"
            self.log_message.emit(f"  ✗ {msg}")
            self.stack_entry_done.emit(self._stack_seq, False, msg, 0)
            return False, msg, 0
        finally:
            # 源 PDF 已合并进批次目录内的本单 PDF → 临时转换件可以清了
            # （缓存件 _cleanup_temp_pdf 自己会跳过；keep_temp_pdf 时它先存桌面副本）。
            for _idx, job, _path, temp_pdf in items:
                self._cleanup_temp_pdf(job, temp_pdf)
            if cover_pdf and os.path.isfile(cover_pdf):
                try:
                    os.remove(cover_pdf)
                except OSError:
                    pass

    def _stack_more_ahead(self) -> bool:
        """后面是否还排着别的攒批单（主线程给的只读回调；没给就当没有）。"""
        fn = self._stack_more_pending
        if fn is None:
            return False
        try:
            return bool(fn())
        except Exception:
            return False

    def _spawn_stack_drain_watch(self, n1: int, t_pass1: float):
        """后台盯"本单第 1 趟什么时候真的出完纸"，不占打印 worker。

        「提前入队」模式下 worker 打完就返回（好让下一单立刻进打印队列），物理出纸只能
        另开一个守护线程等；等到了再回报实测出纸速度（自动学习用）与"纸已落槽"。
        这是旁路记账：任何异常都必须吞掉，绝不能影响打印主流程。
        """
        seq = int(self._stack_seq)
        printer = self._printer_name

        def _watch():
            w = {"drained": False, "queue_seconds": 0.0, "margin_seconds": 0.0}
            try:
                w = _GUI.wait_for_output(printer, pages=n1) or w
            except Exception:
                pass
            try:
                self.log_message.emit(
                    f"  → 攒批第 {seq} 单第 1 趟出纸完成（{n1} 张，排队 "
                    f"{w.get('queue_seconds', 0)}s + 余量 {w.get('margin_seconds', 0)}s）"
                    f"—— 纸留在出纸槽里，别动")
                if not w.get("drained"):
                    self.log_message.emit(
                        f"  ⚠ 打印队列 {w.get('queue_seconds', 0)}s 内没有排空（打印机离线/"
                        f"卡纸/队列卡住？）—— 本单纸数只能人工核对；点「开始第 2 趟」前"
                        f"务必数清进纸盒里的纸")
                elapsed = (time.perf_counter() - t_pass1
                           - float(w.get("margin_seconds", 0.0) or 0.0))
                if elapsed > 0 and w.get("drained", True):
                    self.duplex_speed_sample.emit(int(n1), float(elapsed))
                self.stack_entry_drained.emit(seq, int(n1), float(max(0.0, elapsed)))
            except Exception as e:
                # 旁路记账不能影响打印，但也不能一声不吭（🟡6）：以前这里全吞，
                # 现场"纸数对不上"时日志里既没有成功也没有失败，只剩一个空洞。
                try:
                    self.log_message.emit(
                        f"  ⚠ 攒批第 {seq} 单的出纸核对异常（{type(e).__name__}: {e}）"
                        f"—— 本单纸数只能人工核对")
                except Exception:
                    pass

        try:
            threading.Thread(target=_watch, name=f"stack-drain-{seq}",
                             daemon=True).start()
        except Exception as e:
            try:
                self.log_message.emit(
                    f"  ⚠ 攒批第 {seq} 单的出纸核对线程没能启动（{type(e).__name__}: {e}）"
                    f"—— 出纸张数请人工核对")
            except Exception:
                pass

    # ── 空白页率拆单（2026-11-23 用户需求；口径与阈值见 blank_split.py）──────────
    def _split_pages_of(self, job, path: str) -> list[int]:
        """本任务**实际会打的页号**（1-based，按文档顺序）；读不出来 ⇒ []（= 退出判定）。"""
        import pdf_printer as _pp     # 与本文件其他页号计算处一致（模块级别名只在局部）
        try:
            n = self._effective_pages(job, path)
            if n <= 0:
                return []
            return [i + 1 for i in _pp._parse_page_range(
                str(getattr(job, "page_range", "") or ""), n)]
        except Exception:
            return []

    def _blank_split_entry(self, job, path: str, copies: int = 1):
        """某任务 → (FileEntry, 是否需要背面)；读不出页数 ⇒ (None, False)。"""
        pages = self._split_pages_of(job, path)
        if not pages:
            return None, False
        try:
            eff = self._effective_duplex(job, len(pages))
        except Exception:
            eff = "off"
        dup = (eff == "on") and len(pages) > 1
        sx = tuple(sorted(self._simplex_pages_of(job) & set(pages))) if dup else ()
        label = (job.display_name or os.path.basename(path or job.file_path or "")
                 or "未命名")
        return _GUI.blank_split.FileEntry(
            label=label, pages=tuple(pages), duplex=dup, simplex_pages=sx,
            copies=max(1, int(copies or 1)),
            # 集合（捆绑）id：拆单/块规划按块走，同块成员不许被劈到两段里去（Phase 3）
            block_id=str(getattr(job, "bundle_id", "") or "")), dup

    def _apply_block_order(self, pending: list, deferred: list) -> list:
        """按「块」重排本批待打文件（2026-12-01 Phase 3；只动顺序，不改页序/纸数）。

        块 = 一个集合（捆绑）的成员，或者一个普通文件自己。两条目的：
          ① 集合的成员在打印顺序里挨在一起 —— 否则"整块"只在列表里成立，纸叠上是散的；
          ② 单面块尽量排到前面 —— 单面块打完就是成品，可以先取走，不用等双面那叠。
        排序口径只有一份：`blank_split.plan_blocks`（单面块整体置顶，块与块之间保持列表
        原序；双面块保持原相对顺序）。读不出页数就原样不动：宁可顺序不变，也不要瞎排。
        """
        recs = list(pending or ())
        if len(recs) < 2:
            return recs
        entries = []
        by_entry: dict = {}
        for rec in recs:
            entry, _dup = self._blank_split_entry(
                rec["job"], rec["path"], rec.get("copies") or 1)
            if entry is None:
                return recs
            entries.append(entry)
            by_entry[id(entry)] = rec
        blocks = _GUI.blank_split.blocks_from(entries)
        # 只有"单面块和双面块混在一起"时才值得重排：全单面或全双面时按页数再排一遍，
        # 对纸面结果毫无影响，却会打乱"连续同参数合并成一个作业"的机会（Phase 4 前实测：
        # 合并段从 1 段退化成 2 段）。宁可不动，也不要白拆作业。
        if len({b.simplex_only for b in blocks}) < 2:
            return recs
        planned = _GUI.blank_split.plan_blocks(None, blocks)
        ordered: list = []
        for block in planned:
            ordered.extend(by_entry[id(e)] for e in block.entries if id(e) in by_entry)
        if len(ordered) != len(recs):
            return recs
        if [id(r) for r in ordered] != [id(r) for r in recs]:
            self.log_message.emit(f"  ▤ 块规划：{_GUI.blank_split.describe_plan(planned)}")
            # 诊断日志（只落文件）：块规划改了纸序，前后各记一遍名字序列
            try:
                def _nm(rec):
                    _job = rec.get("job")
                    return (str(getattr(_job, "display_name", "") or "")
                            or os.path.basename(str(rec.get("path") or "")))
                _GUI.logger.info("[顺序] 块规划重排（单面块整体提前；块内保持列表顺序，集合不劈开）")
                _GUI.logger.info("[顺序]   重排前：" + "、".join(_nm(r) for r in recs))
                _GUI.logger.info("[顺序]   重排后：" + "、".join(_nm(r) for r in ordered))
            except Exception:
                pass
        return ordered

    def _ask_blank_split(self, stat, hint: str) -> tuple[str, bool]:
        """worker → 主线程弹确认框（阻塞等回执）；被取消 ⇒ ("", False)。

        `manual_duplex` 一起发过去：确认框的「怎么做 / 好处 / 代价」按机型选文案
        （自动双面机型没有翻纸这回事，见 `blank_split.split_copy`）。
        """
        self._split_ask_reply = ""
        self._split_ask_remember = False
        self._split_ask_event.clear()
        self.blank_split_ask.emit({
            "hint": hint,
            "threshold": float(self._blank_threshold),
            "min_blanks": int(self._blank_min_blanks),
            "sheets": int(stat.sheets),
            "blanks": int(stat.blanks),
            "percent": float(stat.percent),
            "singles": len(stat.simplex_labels),
            "duplex": len(stat.duplex_labels),
            "manual_duplex": self._manual_flip_machine(),
        })
        while True:
            if self._split_ask_event.wait(0.2):
                break
            if self._cancelled:
                return "", False
        return (self._split_ask_reply or ""), bool(self._split_ask_remember)

    def _blank_split_decision(self, pending: list, deferred: list):
        """空白页率判定：None = 不拆；否则 (单面组 recs, 其余任务号集合, 全量 Stat, 单面组 Stat)。

        「单面组」= 生效双面值为 off 的文件（整份只用正面）。「其余」= 需要背面的文件
        （双面 / 混排）+ 已经在 deferred 里的手动双面批次文件。**两边都得有**才谈得上拆
        （只有一组时拆了也不会少打一张纸）。

        跳过判定：无界面交互（`blank_split_interactive=False`，无人值守/自动化调用 ——
        没人取纸，拆了只是把一单劈成两段）、攒批模式（整叠的第 2 趟是全叠一次打，拆单会
        把纸叠顺序打乱）、已取消、有文件读不出页数（宁可不拆，也不要在不知道纸数的情况下
        把订单劈成两半）。
        """
        if self._cancelled or self._stack_mode:
            return None
        if not pending and not deferred:
            return None
        entries: list = []
        owners: list = []          # 与 entries 一一对应：("p", idx) / ("d", idx)
        all_ids: set = set()
        for rec in pending:
            entry, dup = self._blank_split_entry(
                rec["job"], rec["path"], rec.get("copies") or 1)
            if entry is None:
                return None
            entries.append(entry)
            owners.append(("p", rec["idx"]))
            all_ids.add(rec["idx"])
        for idx, job, path, _temp in deferred:
            entry, _dup = self._blank_split_entry(job, path, 1)
            if entry is None:
                return None
            entries.append(entry)
            owners.append(("d", idx))
            all_ids.add(idx)
        stat = _GUI.blank_split.summarize(entries)
        if not _GUI.blank_split.should_split(
                stat, self._blank_threshold, self._blank_min_blanks):
            return None
        if not self._manual_flip_machine():
            # 自动双面机型**不拆单**（2026-12-01 Phase 3 口径）：它没有"翻纸"这回事，
            # 拆开只买到「两叠分开」；而"单面先出、先取走"这件事已经交给列表底部的
            # 「单面文件优先打印」按钮（操作员主动排好、可撤销）。打印路径保持一单一次。
            self.log_message.emit(
                "  ℹ 自动双面机型：本单不拆（要「单面先出」请用列表底部的"
                "「单面文件优先打印」按钮）")
            return None
        hint = _GUI.blank_split.describe(
            stat, self._blank_threshold, self._blank_min_blanks)
        manual = self._manual_flip_machine()
        self.log_message.emit(
            f"  ℹ 空白页率检查：{hint} 达到拆单条件 ⇒ 建议拆成两次打印"
            f"（{_GUI.blank_split.mode_label(manual)}机型）")
        if not self._blank_split_interactive:
            # 没有界面 = 机器前没有人等着取纸。拆单的全部目的就是「先打单面 → 操作员
            # 把这叠取走 → 再打双面」；无人值守时拆了只会把一单变成两段没人接手的打印，
            # 还把出纸槽台账搞乱 ⇒ 只记日志，本单照旧一次打完（GUI 一定传 True）。
            self.log_message.emit("  → 无界面交互：不拆单，本单仍一次打完")
            return None
        if self._blank_split_ask:
            reply, remember = self._ask_blank_split(stat, hint)
            if self._cancelled:
                self.split_stage.emit({"mode": "blank", "stage": "aborted"})
                return None
            if reply != "split":
                self.log_message.emit("  → 按操作员选择：这一单仍一次打完（不拆）")
                self.split_stage.emit({"mode": "blank", "stage": "aborted"})
                return None
            if remember:
                self.log_message.emit("  → 已记住：以后达到拆单条件直接拆，不再询问")
        # ── 按**块**切分（2026-12-01 Phase 3）──
        # 只把「整块都不需要背面」的块放进单面组：集合里混着一个双面文件时，整块都留在
        # 后面那一段 —— 劈开集合等于让纸叠里那几份散开，用户捆它就是为了不让它散。
        owner_of = {id(e): own for e, own in zip(entries, owners)}
        single_ids: set = set()
        for block in _GUI.blank_split.blocks_from(entries):
            if not block.simplex_only:
                continue
            for e in block.entries:
                _own = owner_of.get(id(e))
                if _own is not None:
                    single_ids.add(_own[1])
        if not single_ids or len(single_ids) >= len(all_ids):
            self.log_message.emit(
                "  → 单面文件都捆在带双面的集合里（或本来就只有一类）⇒ 这一单不拆"
                "（集合不劈开，见「文件集合」口径）")
            self.split_stage.emit({"mode": "blank", "stage": "aborted"})
            return None
        singles = [rec for rec in pending if rec["idx"] in single_ids]
        rest_ids = all_ids - single_ids
        # 单面组只含 `single_ids` 对应的 entries：全量 stat 里的 `simplex_sheets` 会把
        # 混在「带双面的集合」里、没被拆出去的单面文件也算进去（例：A 2 张 + 集合
        # {S 2 张单面, D 3 页双面} 实际只先打 A 的 2 张，全量 stat 却是 4 张）⇒ 取纸
        # 提示/扣账/日志必须用这组自己的 summarize()。
        _single_stat = _GUI.blank_split.summarize(
            [e for e, own in zip(entries, owners) if own[1] in single_ids])
        _rest_stat = _GUI.blank_split.summarize(
            [e for e, own in zip(entries, owners) if own[1] not in single_ids])
        self.log_message.emit(
            f"  ⇄ 拆成两次打印：先打 {len(singles)} 个只需单面的文件"
            f"（{_single_stat.simplex_sheets} 张）→ 取走 → 再打 "
            f"{len(_rest_stat.simplex_labels) + len(_rest_stat.duplex_labels)} 个"
            f"其余文件（{_rest_stat.sheets} 张）"
            + ("；双面那叠打完要翻一次纸" if manual else "；自动双面，不用翻纸"))
        return singles, rest_ids, stat, _single_stat

    def _wait_split_output(self, sheets: int) -> dict:
        """单面组**真的出纸**之后再请操作员取纸（队列排空 + 一小段出纸余量）。

        为什么要等：`print_pdf` 只等到"驱动把作业收下"，主机型打印机（LaserJet 1020 一类）
        的 spooler 作业在数据写进端口后就消失，纸还在以 14ppm 往外吐。这时弹「已经打完
        （约 25 张），正落在出纸槽里」，操作员跑过去只会抽到三四张，剩下的被他一并带走 ——
        后面双面那叠就乱了。判据与手动双面的翻纸提示同一条（`pdf_printer.wait_for_output`）。

        探测不了队列（`count_pending_print_jobs` 返回 <0：没有 win32print / 假打印机 /
        非 Windows）就**不等**：宁可弹一句「请取走」，也不要为一个不知道的打印机干等两分钟。
        """
        try:
            pending = int(_GUI.count_pending_print_jobs(self._printer_name))
        except Exception:
            pending = -1
        if pending < 0:
            return {"drained": False, "queue_seconds": 0.0, "margin_seconds": 0.0,
                    "skipped": True}
        # pages 只用来估算"出纸余量"（每张 1s、上限 4s），不是硬等；
        # cancel_check 让操作员点「取消」时不必等到 timeout 才响应。
        return _GUI.wait_for_output(self._printer_name, pages=int(sheets),
                               timeout=_GUI.QUEUE_GATE_TIMEOUT_SEC,
                               margin_per_page=1.0, margin_max=4.0, settle=1.5,
                               cancel_check=lambda: bool(self._cancelled))

    def _wait_split_pickup(self, stat, sheets: int, files: int) -> bool:
        """单面组打完 → 等操作员把那一叠取走（画面点击即放行）。False = 被取消。"""
        if not self._blank_split_interactive:
            self.log_message.emit(
                "  ℹ 单面那几份文件已打完，接着打双面文件（无界面交互，不等取纸）")
            return True
        # 先等这一叠真的落到出纸槽（否则弹框写着"已打完"，人过去只剩三四张）
        self._wait_split_output(sheets)
        if self._cancelled:
            return False
        manual = self._manual_flip_machine()
        self._pickup_taken = True
        self._pickup_event.clear()
        self.split_pickup.emit({
            "hint": _GUI.blank_split.describe(
                stat, self._blank_threshold, self._blank_min_blanks),
            "sheets": int(sheets),
            "files": int(files),
            "manual_duplex": manual,
        })
        while True:
            if self._pickup_event.wait(0.2):
                break
            if self._cancelled:
                return False
        if self._pickup_taken:
            # 纸被搬走了 ⇒ 出纸槽台账扣掉这一叠（否则后面手动双面的翻纸文案会多算）
            self._tray_sheets = max(0, int(self._tray_sheets) - int(sheets))
            self.log_message.emit("  ✓ 单面那一叠已取走，继续打双面文件")
        else:
            self.log_message.emit("  ⚠ 单面那一叠还压在出纸槽里（未取走），继续打双面文件")
        return True

    def run(self):
        """线程主函数：统一 PDF 打印流程（GDI 优先），精确到每面的进度条。"""
        # 本轮打印的出纸槽台账归零（批次之前的直打作业会往上累加，见 _sheets_of_job）
        self._tray_sheets = 0
        try:
            self._converter = _GUI.get_converter()
            task_count = len(self._jobs)
            success_count = 0
            fail_count = 0

            # 预计算总面数（用于精确进度条）
            job_sides: list[int] = []
            for job in self._jobs:
                # page_count 未知（云端任务/未分析）时，PDF 就**现数**一遍：
                # 否则手动双面的面数会按 1 页估，进度分母偏小 → 进度条冲过 100%。
                n_pages = max(1, job.page_count)
                if job.page_count <= 0 and (job.file_path or "").lower().endswith(".pdf"):
                    try:
                        n_pages = max(1, _GUI.count_pdf_pages(job.file_path))
                    except Exception:
                        n_pages = 1
                if self._stack_mode or self._uses_manual_duplex(job):
                    # 攒批 / 手动双面都走两趟：物理面数 = 纸张数 × 2。张数一律用页序模块
                    # 的同一套摊纸规则（单面文件每页一张纸、封面单独打印的页也各占一张纸），
                    # 用 sheets_for/ceil 在混排时会少算 ⇒ 进度条冲过 100%。
                    _sel = _GUI.selected_pages(job.page_range or "", n_pages) or list(range(1, n_pages + 1))
                    _dup = (job.duplex or "off") == "on"
                    _sx = (self._simplex_pages_of(job) & set(_sel)) if _dup else set(_sel)
                    sides = _GUI.manual_duplex.count_sheets(_sel, _sx) * max(1, job.copies) * 2
                else:
                    # 单双面口径必须与真正打印时一致（`_effective_duplex`）：1 页文件按单面算，
                    # 否则"1 页 + 多份 + 双面"会把 `estimate_print_sides` 里的副本分隔页也算
                    # 进去（实测 1 页 ×2 份 估 3 面、实际只打 2 面），进度条永远到不了 100%。
                    sides = _GUI.estimate_print_sides(
                        n_pages, max(1, job.copies), self._effective_duplex(job), job.page_range,
                    )
                job_sides.append(sides)
            total_sides = sum(job_sides)
            if total_sides <= 0:
                total_sides = 1
        except Exception as e:
            # 初始化/预估失败 → 发射失败信号，保证 all_finished 最终发出、UI 不卡死
            self.log_message.emit(f"✗ 打印初始化失败: {e}")
            self.error_occurred.emit(f"打印初始化失败: {e}")
            self.all_finished.emit(0, len(self._jobs))
            return

        self.progress.emit(0, total_sides, f"共 {task_count} 个任务, 预估 {total_sides} 面")
        self.log_message.emit(f"共 {task_count} 个任务待处理")

        # ── 上一批第 2 趟可能还在出纸：**任何路径**送纸之前都先问一句（2026-11-22 现场）──
        # 闸门原来只写在 `_print_manual_batch` 里 —— 手动双面批次会问，单面直打 / 攒批
        # 压根不查 `_pass2_watch`。现场 HN20261122-0041（32 张，第 2 趟还在出）之后，
        # 0042（11 页单面）一点「开始打印」就直接送纸，两批纸叠在出纸槽里。
        # 放在 run() 最前面：首页、单面直打、攒批第 1 趟、手动双面批次都从这一刻起才可能送纸。
        # 闸门只读计时器；操作员点「确定上一个任务已完成」或窗口到点才放行。
        if self._pass2_watch is not None:
            _p2_ok, _p2_msg = self._wait_prev_pass2_gate()
            if not _p2_ok:
                # 一张纸都没送：按「本批未开始」收尾（与批次中途取消同一口径：判失败、
                # 不写速度样本），并把常驻窗从确认态收掉，免得一直盖在屏幕上。
                self.log_message.emit(f"  ⏹ 本批未开始：{_p2_msg}")
                self.duplex_finished.emit(f"⏹ 本批未开始打印：{_p2_msg}")
                for _rest_idx, _rest_job in enumerate(self._jobs):
                    self.job_finished.emit(
                        _rest_idx, False, _p2_msg or "已取消：本批还没开始打印")
                    fail_count += 1
                self.all_finished.emit(success_count, fail_count)
                return
            # 本批没有手动双面批次（单面直打 / 攒批）⇒ 不会有 duplex_announce 来接管窗口，
            # 让主线程现在就把「已确认」态的窗口收掉；有手动双面批次的稍后 announce 自己立窗。
            if not any(self._uses_manual_duplex(j) for j in self._jobs):
                self.duplex_gate_passed.emit()

        # ── 打印首页 (Cover Page) ──
        # 攒批模式：首页**不在这里单独打** —— 出纸槽被这一叠独占，单独打一张首页会插进
        # 纸叠中间，让整叠第 2 趟的逆序错位、串页。改为把它并进本单的第 1 趟页序
        # （占独立一张纸、背面留空），由 _print_stack_pass1 负责合并与清理。
        cover_pdf_path: Optional[str] = None
        cover_consumed = False   # True = 首页已交给攒批单（不走这里的删除）
        if self._cover_page:
            self.log_message.emit("📋 正在生成打印首页...")
            try:
                from printer_config import generate_cover_page_pdf

                cover_pdf_path = os.path.join(
                    tempfile.gettempdir(),
                    f"hn_cover_{os.getpid()}_{int(time.time())}.pdf"
                )
                cfg_dict = self._cover_page_config
                order_number = cfg_dict.get("order_number", "")
                created_at = cfg_dict.get("created_at", "")

                # 构建临时的 PrinterConfig 用于生成首页
                config = _GUI.PrinterConfig()
                config.simplex_price = cfg_dict.get("simplex_price", 0.2)
                config.duplex_price = cfg_dict.get("duplex_price", 0.3)
                config.color_simplex_price = cfg_dict.get("color_simplex_price", 0.4)
                config.color_duplex_price = cfg_dict.get("color_duplex_price", 0.6)
                config.delivery_enabled = cfg_dict.get("delivery_enabled", False)
                config.delivery_location = cfg_dict.get("delivery_location", "")
                config.delivery_percentages = cfg_dict.get("delivery_percentages", {})
                config.urgency = cfg_dict.get("urgency", "低")
                config.urgency_prices = cfg_dict.get("urgency_prices", {})
                config.cover_page = True
                config.cover_page_price = cfg_dict.get("cover_page_price", 0.10)
                config.pickup_address = cfg_dict.get("pickup_address", "")

                ok = generate_cover_page_pdf(
                    cover_pdf_path, config, self._jobs,
                    order_number=order_number,
                    created_at=created_at,
                )
                if ok and os.path.isfile(cover_pdf_path):
                    if self._stack_mode:
                        cover_consumed = True
                        self.log_message.emit(
                            "📋 首页并入攒批第 1 趟（不单独打——单独打会插进纸叠中间导致串页）")
                    else:
                        # 打印首页（单面、1份、无页码范围）
                        self.log_message.emit("📋 正在打印首页...")
                        cover_ok, cover_msg = _GUI.print_pdf(
                            pdf_path=cover_pdf_path,
                            printer_name=self._printer_name,
                            copies=1,
                            duplex="off",
                            duplex_mode="long-edge",
                            page_range="",
                            orientation="portrait",
                            progress_callback=None,
                            dpi=self._render_dpi,
                            paper=self._paper,
                            scale_mode=self._scale_mode,
                            scale_percent=self._scale_percent,
                            **self._big_job_kwargs(),
                        )
                        if cover_ok:
                            self.log_message.emit(f"  ✓ 首页: {cover_msg}")
                            # 首页也是单独一张纸、压在随后那个手动双面批次下面
                            self._tray_sheets += 1
                        else:
                            self.log_message.emit(f"  ✗ 首页打印失败: {cover_msg}")
                            self.cover_failed.emit(f"首页打印失败：{cover_msg}")
                else:
                    self.log_message.emit("  ✗ 首页生成失败")
                    self.cover_failed.emit("首页生成失败（首页配置或模板出错）")
            except Exception as e:
                self.log_message.emit(f"  ✗ 首页生成异常: {e}")
                self.cover_failed.emit(f"首页生成异常：{type(e).__name__}: {e}")
            finally:
                # 清理临时首页 PDF（攒批模式除外：它还要被合并进本单）
                if cover_pdf_path and os.path.isfile(cover_pdf_path) and not cover_consumed:
                    try:
                        os.remove(cover_pdf_path)
                    except OSError:
                        pass

        offset_sides = 0
        # ── 两阶段打印（2026-10-18）──
        # 阶段 1：逐文件把 PDF 准备好（转换 / 缓存命中），并分流：
        #   · 需手动双面的文件 → deferred（阶段 2 并成"一次翻纸"的一批，两趟）
        #   · 其余 → pending（阶段 2 把**连续同参数**的文件合并成**一个打印作业**；
        #     本单只要有需手动双面的文件，它们随后也会被并进**同一批**，见"整单并批"）
        # 阶段 2 打印为什么重要（用户现场反馈）：旧写法**一个文件 = 一个打印作业**
        # （每次 print_pdf 都 CreateDC → StartDoc → 逐页渲染 → EndDoc → DeleteDC），
        # 7 个文件就是 7 次作业边界；主机型打印机（LaserJet 1020）在两个作业之间要重做
        # 设备上下文与 DEVMODE 下发、spooler 还要收尾并回传状态 ⇒ 每个文件之间"停一下"。
        # 合并后同一段连续同参数文件共用一个作业，打印机连续成像、中间不留作业边界。
        # ⚠ 一个作业只能有一套 DEVMODE（双面/双面模式/份数/DPI）⇒ 只有这些**全部相同**
        #    的连续文件才并；不同参数自动断成新作业（同订单里混单双面 = 2 个作业，而不是 7 个）。
        #    手动双面的机型上这条限制被"整单并批"绕开：两趟本来就是多份小作业的一方，
        #    单面文件按 FilePlan(duplex=False) 并入同一份页序即可。
        deferred: list[tuple[int, _GUI.PrintJob, str, Optional[str]]] = []
        pending: list[dict] = []     # 阶段 2 待合并打印的项（按 _jobs 顺序）
        for idx, job in enumerate(self._jobs):
            if self._cancelled:
                # 取消：剩余任务按失败处理，保证 job_finished/all_finished 完整发射、UI 不卡死
                for rest_idx in range(idx, len(self._jobs)):
                    self.job_finished.emit(rest_idx, False, "已取消")
                    fail_count += 1
                self.log_message.emit(f"[取消] 已中止剩余 {len(self._jobs) - idx} 个任务")
                break

            file_name = os.path.basename(job.file_path)
            self.progress.emit(offset_sides, total_sides, f"正在处理: {file_name}")
            self.log_message.emit(f"[{idx + 1}/{task_count}] {file_name}")

            ext = os.path.splitext(job.file_path)[1].lower()
            copies = max(1, job.copies)
            temp_pdf: Optional[str] = None
            defer = self._stack_mode or self._uses_manual_duplex(job)   # 需手动双面 → 并批，稍后统一两趟

            try:
                if not os.path.isfile(job.file_path):
                    raise FileNotFoundError(f"文件不存在: {job.file_path}")

                # 1. 确定打印用的 PDF 路径
                if ext == ".pdf":
                    print_path = job.file_path
                    self.log_message.emit(f"  → 已是 PDF，跳过转换")
                elif job.cached_pdf and os.path.isfile(job.cached_pdf):
                    print_path = job.cached_pdf
                    self.log_message.emit(f"  → 使用缓存的 PDF")
                else:
                    self.log_message.emit(f"  → 正在转换为 PDF...")
                    # S1-04：云端任务（task_id>0，文件是顾客上传的）⇒ 强制 LibreOffice，
                    # 绝不在打印路径上给 Word/WPS 执行宏的机会；本地任务保持原三引擎降级链。
                    # 2026-10-26 隐式规则：仅当该任务确为「管理员自打 + 管理员上传」时，
                    # 才允许走 COM（仍带宏/弹窗/外链硬化）。
                    _from_cloud = _GUI.job_is_from_cloud(job)
                    _allow_cloud_com = _from_cloud and self._cloud_com_allowed(job)
                    # 2026-12：兜底转换也要按任务/全局版式解析（否则重启后 cached_pdf 为空，
                    # 这里会按引擎默认版式重转，用户选的表格/演示文稿版式静默失效）。
                    _layout_kwargs = {}
                    try:
                        _xo, _po = _GUI.resolve_office_layout_options(
                            ext, self._default_task_options,
                            getattr(job, "xlsx_options", {}) or {},
                            getattr(job, "ppt_options", {}) or {})
                        if _xo:
                            _layout_kwargs["print_options"] = _xo
                        elif _po:
                            _layout_kwargs["ppt_options"] = _po
                        if ext in (".ppt", ".pptx", ".dps"):
                            _j_eng = str(getattr(job, "engine", "") or "").strip().lower()
                            if _j_eng in ("powerpoint", "wps", "libreoffice"):
                                if not (ext == ".dps" and _j_eng == "powerpoint"):
                                    _layout_kwargs["ppt_engine"] = _j_eng
                    except Exception as _e:  # noqa: BLE001 —— 版式解析失败不阻断转换
                        _GUI.logger.warning("兜底转换解析版式失败（按默认版式）: %s", _e)
                    temp_pdf = self._converter.convert(
                        job.file_path, image_orientation=getattr(job, 'image_orientation', 'auto'),
                        from_cloud=_from_cloud, allow_cloud_com=_allow_cloud_com,
                        md_engine=self._effective_md_engine(job), **_layout_kwargs)
                    print_path = temp_pdf
                    self.log_message.emit(f"  → 转换完成: {os.path.basename(temp_pdf)}")

                # 1.5 图片转换后写入方向缓存（方案A：同图同方向免重复下载/转换）。
                # worker 只写 PDF 文件，索引由主线程补（meta 为空时 GUI 缓存命中不采纳）。
                if temp_pdf and os.path.isfile(temp_pdf) and job.source_md5:
                    _ext_i = os.path.splitext(job.file_path)[1].lower()
                    if _ext_i in (".jpg", ".jpeg", ".png", ".bmp", ".gif", ".webp", ".tiff", ".tif"):
                        try:
                            _key = _GUI.pdf_cache_key(job.source_md5, getattr(job, 'image_orientation', 'auto'))
                            import paths as _paths
                            _cdir = _paths.pdf_cache_dir()
                            os.makedirs(_cdir, exist_ok=True)
                            _dest = os.path.join(_cdir, _key + ".pdf")
                            if not os.path.exists(_dest):
                                shutil.copy2(temp_pdf, _dest)
                            _pg = _GUI.get_pdf_info(temp_pdf).get("page_count", 0)
                            self.pdf_cached.emit(
                                job.source_md5, _dest,
                                job.display_name or os.path.basename(job.file_path),
                                _ext_i, _pg, getattr(job, 'image_orientation', 'auto'))
                        except Exception:
                            pass

                # 1.6 通用每版多页（N-up）：对 PDF / Word 系 / 纯文本做矢量多页合一拼版
                _nup = self._effective_nup(job)
                if _nup > 1 and print_path and os.path.isfile(print_path):
                    import pdf_printer as _pp_nup
                    _src_total = int(_GUI.count_pdf_pages(print_path) or 0)
                    _sel_0b = None
                    if _src_total > 0 and (job.page_range or "").strip():
                        _sel_0b = _pp_nup._parse_page_range(job.page_range, _src_total)
                    _nup_out = os.path.join(
                        tempfile.gettempdir(),
                        f"hn_nup_{os.getpid()}_{idx}_{int(time.time() * 1000)}.pdf")
                    _nup_pdf = _GUI.nup_layout.build_nup_pdf(
                        print_path, _nup_out, _nup,
                        page_indices=(list(_sel_0b) if _sel_0b else None))
                    _nup_pages = int(_GUI.count_pdf_pages(_nup_pdf) or 0)
                    if _nup_pages <= 0:
                        raise RuntimeError("每版多页拼版未生成可打印页面")
                    # 旧 temp_pdf 若不是 cached_pdf，立刻释放以免泄露
                    if temp_pdf and temp_pdf != job.cached_pdf and os.path.isfile(temp_pdf):
                        try:
                            os.remove(temp_pdf)
                        except OSError:
                            pass
                    temp_pdf = _nup_pdf
                    print_path = _nup_pdf
                    self._nup_applied_paths.add(_nup_pdf)
                    self.log_message.emit(f"  → 每版 {_nup} 页拼版完成：共 {_nup_pages} 版")
                    if defer and not self._stack_mode and _nup_pages == 1:
                        defer = False

                # 2. 分流（见上方两阶段说明）
                # 单页硬闸门·**转换件补判**（2026-10-17 现场事故）：job.page_count 未知(0) 时
                # 上面的 defer 按"未知不当成 1 页"判成了"要两趟"；但转换出来的 PDF 此刻就在
                # 手上、页数可数 —— 数出来确实只有 1 页的就地纠正回"单面直打"，免得给它配一张
                # 空白占位纸、白翻一次纸（正是事故的浪费形态）。
                # ⚠ 只对"原件不是 PDF"（= print_path 是转换件）生效：原件本身就是 PDF 的情形由
                #   `_uses_manual_duplex`（按 job.page_count）与 `_print_one_job`（按真实 PDF）裁决
                #   ——既有验收把「1 页 PDF 参与手动双面合批」钉成了既有行为，不能在这里推翻。
                if (defer and not self._stack_mode
                        and int(getattr(job, "page_count", 0) or 0) <= 0
                        and not str(job.file_path or "").lower().endswith(".pdf")
                        and self._effective_pages(job, print_path) == 1):
                    self.log_message.emit(
                        "  ⚠ 转换后实际只打 1 页 → 不配双面配对（省一张空白占位纸）"
                        "；若本单还有别的双面文件，它稍后会并进同一批次（各占一张纸）")
                    defer = False
                if defer:
                    # 手动双面：不在这里打 —— 并入批次，等本批所有文件都准备好后**一次翻纸**打完
                    deferred.append((idx, job, print_path, temp_pdf))
                    self.log_message.emit(
                        f"  ⏳ 已并入手动双面批次（本批第 {len(deferred)} 个文件）")
                    continue
                effective_dpi = job.dpi if job.dpi > 0 else self._render_dpi
                # 打印方向以实际 PDF 页面为准：图片转换/方向设置后 job.orientation 可能过时
                # （EXIF 竖拍照片原始像素是横的；image_orientation 显式设置后 job.orientation 仍是旧值）
                _pdf_ori = ""
                try:
                    if print_path and os.path.isfile(print_path):
                        _pdf_ori = _GUI.get_pdf_info(print_path).get("orientation", "")
                except Exception:
                    _pdf_ori = ""
                eff_ori = _pdf_ori if _pdf_ori in ("portrait", "landscape") else (job.orientation or "")
                # 合并分组键：一个作业只能有一套 DEVMODE（**实际生效的**双面 / 模式 / 份数 /
                # DPI），**外加页码范围**。
                # ⚠ 双面必须用 `_effective_duplex`（= 真实 PDF 页数判过的值），**不能**用
                #   `job.duplex` 原始请求：1 页文件请求双面时生效值是 "off"（单页硬闸门），
                #   用原始请求会让两个 1 页文件合成一个 `duplex=on` 的作业 ——
                #   手动双面机型被驱动硬拒（整组失败）、自动双面机型两页挤一张纸。
                #   这是 2026-10-17 那场事故的同一状态，别再绕过闸门。
                #   （合并提交时就传这个生效值，不再按合并件页数重算：N 个单页文件合起来
                #    当然 >1 页，但每一份仍是单面。）
                # ⚠ 页码范围必须进键：否则"只打第 2 页"的文件会被并进"打全部"的那一段，
                #   结果把它整份打出来（多打纸、还多收费）。不同页码范围各自成段即可。
                # ⚠ 方向**不进键**：渲染是逐页按自己尺寸做的，同一作业里混竖横是安全的；
                #   它只影响日志文案，按第一项带过去即可。
                _eff_duplex = self._effective_duplex(job, self._effective_pages(job, print_path))
                _cm = self._job_color_mode(job)
                _col = self._job_collate(job)
                _eff_range = "" if (print_path in self._nup_applied_paths) else str(getattr(job, "page_range", "") or "")
                pending.append({
                    "idx": idx, "job": job, "path": print_path, "temp_pdf": temp_pdf,
                    "copies": copies, "dpi": effective_dpi, "ori": eff_ori,
                    "duplex": _eff_duplex,
                    "color_mode": _cm,
                    "collate": _col,
                    "sides": job_sides[idx] if idx < len(job_sides) else 1,
                    "print_pages": self._effective_pages(job, print_path),
                    "key": (_eff_duplex, str(job.duplex_mode or ""),
                            copies, effective_dpi, _eff_range, _cm, _col),
                })
            except Exception as e:
                self.log_message.emit(f"  ✗ 错误: {e}")
                fail_count += 1
                self.job_finished.emit(idx, False, str(e))
                # 准备阶段就失败（文件丢失 / 转换失败）：临时件此刻无人再引用，就地清掉
                if temp_pdf:
                    self._cleanup_temp_pdf(job, temp_pdf)

        # ── 空白页率拆单（2026-11-23 用户需求；口径与阈值见 blank_split.py）──
        # 一单里「整份单面」和「双面」文件混排时，单面文件各占一张纸、背面永远空着。
        # 空白页率达到阈值 ⇒ 先打单面组 → 操作员把那一叠取走 → 再打双面组。两段各自是一个
        # 打印作业：这是用户 2026-11-23 明确要求的（与「整单只出一个作业」的旧口径冲突时
        # 以本条为准，但只在达到阈值、且操作员确认/已勾「不再问」时才走）。
        # ⚠ 必须排在「整单并批」**之前**：并批会把单面文件搬进 deferred，之后就分不出来了。
        # ⚠ 块规划必须排在**一切**打印计划之前（拆单 / 整单并批 / _print_grouped）：
        #   它决定的是"谁先出纸"，之后再排就只是在这两段内部换顺序了（Phase 3）。
        if (pending or deferred) and not self._cancelled:
            pending = self._apply_block_order(pending, deferred)
            _dec = self._blank_split_decision(pending, deferred)
            if _dec:
                _singles, _rest_ids, _full_split_stat, _split_stat = _dec
                # 2026-12-31：拆单常驻窗从这一刻开始显示「正在打印第 1 批（单面组）」，
                # 不再像以前那样打印期间没有任何窗口、出完纸才弹一个取纸框。
                self._split_active = True
                self.split_stage.emit({
                    "mode": "blank", "stage": "printing_simplex",
                    "files": len(_singles), "sheets": int(_split_stat.simplex_sheets),
                    "batch": 1, "batches": 2,
                })
                offset_sides, total_sides, _ok_s, _fail_s = self._print_grouped(
                    _singles, offset_sides, total_sides)
                success_count += _ok_s
                fail_count += _fail_s
                pending = [rec for rec in pending if rec["idx"] in _rest_ids]
                deferred = [it for it in deferred if it[0] in _rest_ids]
                if not self._cancelled:
                    self._wait_split_pickup(_split_stat, _split_stat.simplex_sheets,
                                            len(_singles))
                    if not self._cancelled:
                        self.split_stage.emit({
                            "mode": "blank", "stage": "printing_rest",
                            "files": len(_rest_ids),
                            "sheets": max(0, int(_full_split_stat.sheets)
                                          - int(_split_stat.sheets)),
                            "batch": 2, "batches": 2,
                        })

        # ── 整单并批（2026-10-26 用户现场）──
        # 本单既然要翻一次纸，就别让"单面 / 1 页"文件另起一个作业：现场 HN20261026-0014
        # 一个订单 3 个文件（3 页双面 + 1 页 + 2 页双面）在 spooler 里出现
        # 「单页文档测试.pdf」+「hn_duplex_batch_xxx.pdf」两个作业（第 2 趟再一个）。
        # 用户口径：同一个订单应当只出「第 1 趟 / 第 2 趟」两个作业。
        # 做法与攒批模式同一条语义：这些文件按 `FilePlan(duplex=False)` 并入同一份页序
        # （每页各占一张纸、背面留空 ⇒ 第 2 趟对应槽位打空白占位页），页序仍只由
        # `manual_duplex.plan_passes` 决定。**不能**改成"先直打、再补空白占位页"（2026-10-18
        # 试过：占位页在堆顶、真直打纸在堆底，第 2 趟永远取不到那张纸）。
        if deferred and not self._stack_mode and pending and not self._cancelled:
            moved = [rec for rec in pending if self._can_join_manual_batch(rec)]
            if moved:
                # 集合成员要一起动（Phase 2/3 口径）：只并"整块都能并"的块。
                # 反过来说，块里已经有一半在 deferred 里（双面文件）时，把剩下那半也并
                # 进来才叫"整块连续"——那正是并批想达到的效果，不能拦。
                _can_join = {rec["idx"] for rec in moved}
                _pend_of: dict[str, list[int]] = {}
                for rec in pending:
                    _bid = str(getattr(rec.get("job"), "bundle_id", "") or "")
                    if _bid:
                        _pend_of.setdefault(_bid, []).append(rec["idx"])
                _partial = {bid for bid, idxs in _pend_of.items()
                            if 0 < len([i for i in idxs if i in _can_join]) < len(idxs)}
                if _partial:
                    moved = [rec for rec in moved
                             if str(getattr(rec.get("job"), "bundle_id", "") or "") not in _partial]
                    self.log_message.emit(
                        f"  ⚠ {len(_partial)} 个集合里有的文件并不进本单批次"
                        f" ⇒ 整块留在直打段（集合不劈开）")
                moved_ids = {rec["idx"] for rec in moved}
                pending = [rec for rec in pending if rec["idx"] not in moved_ids]
                for rec in moved:
                    job = rec["job"]
                    name = job.display_name or os.path.basename(job.file_path or "")
                    # 面数按"两趟各走一遍"重算（它现在也占一整张纸、第 2 趟要再走一次）
                    new_sides = self._batch_sheets_of(rec) * 2
                    old_sides = int(rec.get("sides") or 0)
                    if new_sides > old_sides:
                        total_sides += new_sides - old_sides
                    self.log_message.emit(
                        f"  ⏳ 并入本单同一批次（不另起打印作业）：{name}"
                        f" —— 单面文件各占一张纸、背面留空")
                    deferred.append((rec["idx"], job, rec["path"], rec.get("temp_pdf")))
                # 页序按本单原来的文件顺序（不是"先双面后单面"）：成品叠顺序才对
                deferred.sort(key=lambda it: it[0])
                # ⚠ 只有**全部**都并进来时才能说"队列里只剩两个作业"：留下的那些会先直打成
                #   另一个作业（翻纸文案同时会说"只取最上面 N 张"）。日志谎报作业数会把现场
                #   判断带偏（2026-10-26 独立审查指出）。
                _tail = ("打印队列里只有「第 1 趟 / 第 2 趟」两个作业"
                         if not pending else
                         f"另有 {len(pending)} 个文件并不进来（先单独直打，见下）")
                self.log_message.emit(
                    f"  → 整单同一个批次：{len(deferred)} 个文件 / 一次翻纸 —— {_tail}")

        # ── 阶段 2a：把**连续同参数**的直打文件合并成一个打印作业 ──
        if pending:
            offset_sides, total_sides, _ok_g, _fail_g = self._print_grouped(
                pending, offset_sides, total_sides)
            success_count += _ok_g
            fail_count += _fail_g

        # ── 攒批模式：本单只打第 1 趟，纸堆进出纸槽；第 2 趟等整叠一起打 ──
        if deferred and self._stack_mode:
            if self._cancelled:
                self.duplex_finished.emit("攒批本单已取消")
                for _idx, job, _p, temp_pdf in deferred:
                    self.job_finished.emit(_idx, False, "已取消")
                    fail_count += 1
                    self._cleanup_temp_pdf(job, temp_pdf)
                if cover_consumed and cover_pdf_path and os.path.isfile(cover_pdf_path):
                    try:
                        os.remove(cover_pdf_path)
                    except OSError:
                        pass
            else:
                ok_s, msg_s, sides_s = self._print_stack_pass1(
                    deferred, cover_pdf_path if cover_consumed else "",
                    offset_sides, total_sides)
                # 本单的任务**不在这里**报完成：第 1 趟只是半成品，sent/report_success 要等
                # 第 2 趟打完（由主线程在整叠打完时统一收尾 —— 见 _finish_stack_entries）。
                offset_sides += sides_s
                self.log_message.emit(f"  {'✓' if ok_s else '✗'} {msg_s}")
                if not ok_s and not getattr(self, "_stack_entry_planned_emitted", False):
                    # 第 1 趟在入叠前就失败（如合并 PDF 失败）：stack_entry_planned 没发过，
                    # 主线程的纸叠里没有这个 seq，stack_entry_done 也标记不到任何 entry。
                    # 这一批的 deferred 任务既没成功也没人收尾 → 在这里按失败上报，累计
                    # fail_count，并把非零失败计数交给 all_finished 让主线程走普通失败分支
                    # （否则 _on_all_finished 会当攒批成功早退，任务被吞、标签页一直挂着）。
                    for _idx, _job, _p, _temp_pdf in deferred:
                        self.job_finished.emit(_idx, False, msg_s)
                        fail_count += 1
                    self.log_message.emit(
                        f"  ✗ 攒批第 {self._stack_seq} 单未入叠："
                        f"{len(deferred)} 个任务按失败收尾")
            self.progress.emit(offset_sides, total_sides, "本单第 1 趟完成")
            self.all_finished.emit(success_count, fail_count)
            self.log_message.emit(
                "========== 攒批本单第 1 趟结束（等待整叠第 2 趟）=========="
            )
            return

        # ── 手动双面批次：本单的文件（含并进来的单面/1 页文件）合并成**一次翻纸**打完 ──
        if deferred:
            if self._cancelled:
                for _idx, job, _p, temp_pdf in deferred:
                    self.job_finished.emit(_idx, False, "已取消")
                    fail_count += 1
                    self._cleanup_temp_pdf(job, temp_pdf)
            else:
                # 已发过 job_finished 的任务号：异常兜底时只补发**没报过的**，避免重复回报
                # （重复回报会让主线程把同一个任务结算两次）。
                reported: set[int] = set()
                try:
                    # 按装订方向分组：同批必须用同一个旋转补偿（长边补偿 180°、短边不补偿）。
                    # 一般整批同向 → 一批一次翻纸；长短边混排才拆成两批（翻两次，并记日志）。
                    # 单面文件（第 2 趟背面全空白）的旋转补偿没有意义 ⇒ 跟**主方向**走，
                    # 不能让它的 duplex_mode 把整单多拆出一次翻纸。
                    # ⚠ "主方向"必须由**第一个真的会双面配对**的文件决定，不能取"第一批"：
                    #   单面文件排在首位时会先建出一批，后面的双面文件方向不同就另起一批
                    #   ⇒ 多翻一次纸，而那一批的第 2 趟全是空白页（纯白走一遍纸）。
                    #   2026-10-26 独立审查用 `[1页(short-edge), 3页双面(long-edge)]` 复现过。
                    # ── 整单只翻一次纸（2026-10-27 用户现场 HN20261027-0004）──
                    # 旧写法按装订方向分组，横向文件（short-edge）与竖版文件（long-edge）
                    # 各成一批 ⇒ 一个订单被劈成两次打印、翻两次纸；第二批还得在出纸槽里
                    # "只取最上面 N 张"，操作员看不懂就直接跳过（那次整单判失败）。
                    # 现在不再拆批：操作员的动作完全相同（整叠原样放回），长/短边只差
                    # "这一面内容转不转" ⇒ 由 manual_duplex 逐面补偿，一次翻纸打完。
                    dirs = {self._rotate_for_job(it[1]) for it in deferred if self._pairs_pages(it)}
                    if len(dirs) > 1:
                        self.log_message.emit(
                            "ℹ 本批文件装订方向不同（横向/竖版混排）：按各自方向逐面补偿，"
                            "仍然只翻一次纸")
                    # ⚠ 本批**已包含本单全部文件**（单面/1 页文件按 FilePlan(duplex=False)
                    # 并进来）。只有"并不进来"的（读不出页数、逐文件 DPI 不同）才会先在
                    # 上面直打、压在出纸槽下面 —— 那种情况翻纸文案会说"只取最上面 N 张"。
                    # **不要**改成"先直打、再补空白占位页"：2026-10-18 试过，占位页落在
                    # 堆顶、真直打纸在堆底，第 2 趟永远取不到那张纸。
                    ok_b, msg_b, sides_b = self._print_manual_batch(
                        deferred, None, offset_sides, total_sides)
                    # 半成品（跳过 / 翻纸超时 / 第 2 趟失败）：任务**不判失败**、不进失败计数。
                    # 纸已经打出来了，只是还差第 2 趟；判失败会把订单打进终态（本地单连回滚
                    # 通道都没有），而这一批是可以补打的。改发 job_stalled，由主线程把 job 标成
                    # `remedy_pending` 并挂进「⚠ 半成品补救…」。
                    stalled = getattr(self, "_stalled_record", None)
                    for _idx, _job, _p, _t in deferred:
                        reported.add(_idx)
                        if stalled is not None:
                            self.job_stalled.emit(_idx, msg_b, stalled)
                        else:
                            self.job_finished.emit(_idx, ok_b, msg_b)
                            if ok_b:
                                success_count += 1
                            else:
                                fail_count += 1
                    if stalled is not None:
                        self.log_message.emit(f"  ⚠ {msg_b}")
                    else:
                        self.log_message.emit(f"  {'✓' if ok_b else '✗'} {msg_b}")
                    offset_sides += sides_b
                except Exception as e:
                    # ── **总兜底**：异常绝不能逃出 run() ──
                    # 逃出去之后 job_finished / all_finished 一个都不发，主线程收不到收尾
                    # 信号 ⇒ 标签页永久停在"打印中"（用户只能重启工具），而日志里只剩
                    # traceback、没有可读原因。宁可整批判失败，也要把信号发全。
                    emsg = f"手动双面批次异常：{type(e).__name__}: {e}"
                    self.log_message.emit(f"  ✗ {emsg}")
                    for _idx, _job, _p, temp_pdf in deferred:
                        if _idx in reported:
                            continue
                        reported.add(_idx)
                        fail_count += 1
                        self.job_finished.emit(_idx, False, emsg)
                        # 兜底清理（批次自己的 finally 已经清过；这里防"还没进批次就炸"）
                        self._cleanup_temp_pdf(_job, temp_pdf)

        self.progress.emit(total_sides, total_sides, "全部完成")
        self.all_finished.emit(success_count, fail_count)
        self.log_message.emit(
            f"========== 打印完毕：成功 {success_count}，失败 {fail_count} =========="
        )


_EXPORT_NAMES = (
    "PrintWorker",
)
