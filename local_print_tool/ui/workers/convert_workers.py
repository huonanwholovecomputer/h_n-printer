# -*- coding: utf-8 -*-
"""转换 Worker：ConvertWorker / StageFilesWorker。

2026-12-22 单文件巨石拆分：自 gui.py 纯搬运。对外类名 / 行为不变。
依赖解析：gui.py 自定义的模块级名字 / 本地模块导入 / 测试会 monkeypatch 的名字通过 ``_GUI.<name>``
在调用时动态读取，保证测试 monkeypatch 与运行时重赋值语义等价；标准库与 PySide6 常规控件按需直接 import。
"""
from __future__ import annotations

import os
from PySide6.QtCore import QThread, Signal

from converter import get_converter
from pdf_printer import get_pdf_info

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

class ConvertWorker(QThread):
    """
    后台线程：将 Word 文件转为 PDF。
    不阻塞 UI，转换完成后通过信号返回结果。
    """
    # (row, file_path, cached_pdf, page_count, orientation)
    # file_path 用于回调按文件匹配行，避免多文件订单行号错位
    finished = Signal(int, str, str, int, str)

    def __init__(self, row: int, file_path: str, engine: str, source_md5: str = "",
                 from_cloud: bool = False, allow_cloud_com: bool = False):
        super().__init__()
        self._row = row
        self._file_path = file_path
        self._engine = engine
        self._source_md5 = source_md5
        # S1-04：文件来自云端（顾客上传，内容不可信）⇒ 转换绝不走 Word/WPS COM（宏执行路径），
        # 强制 LibreOffice。默认 False = 用户本地文件，保持原三引擎降级链（零回归）。
        self._from_cloud = bool(from_cloud)
        # 2026-10-26 隐式规则：管理员自打 + 管理员上传时由调用方置 True，
        # 允许云端 Word 走 COM（仍带硬化）。默认 False = 顾客文件永远强制 LibreOffice。
        self._allow_cloud_com = bool(allow_cloud_com)
        # 表格版式（2026-11 用户需求 #10）：None = **不碰 PageSetup**（旧行为，Excel 自己排版）。
        # 只有用户在右侧表格面板里动过（或全局默认任务参数配过）才会是 dict。
        # 注意：**故意不放进构造参数表** —— tests/verify_office_automation_security.py
        # 用正则钉死了上面那行签名（云端必须传 from_cloud/allow_cloud_com），
        # 末尾多一个参数就会打红那条安全验收。用 set_print_options() 注入。
        self._print_options: dict | None = None
        # 2026-12-01：表格引擎首选（"wps"/"excel"/"" = 不指定）。**同样不放进构造签名**
        # （同一个安全验收正则钉着末尾参数），由 `set_prefer_xlsx_engine()` 注入。
        # 取值来自"谁做的这份表"（converter._read_office_last_editor 读 app.xml 的
        # `<Application>`）：WPS 生成的表格在 Excel 里会把 WPS 私有公式重算成 `#NAME?`。
        # 空串 = 走 xlsx_printer 既有链（Excel → WPS → LibreOffice），行为与改动前一致。
        self._prefer_xlsx_engine: str = ""
        # 演示文稿版式（2026-12）：None = 每页一张幻灯片（默认）；由 set_ppt_options() 注入。
        self._ppt_options: dict | None = None
        # 演示文稿首选引擎（"wps"/"powerpoint"/""）——同样由 setter 注入（构造签名不动）。
        self._prefer_ppt_engine: str = ""
        # 2026-12-01（Phase 0.3）：Markdown 引擎（converter.MD_ENGINES）。**同样不放进
        # 构造签名**，由 `set_md_engine()` 注入。空串 = auto（改动前的老行为）。
        self._md_engine: str = ""
        self._cancelled = False

    def set_print_options(self, print_options):
        """注入表格版式参数（None/空 dict = 完全不碰版式）。必须在 start() 之前调用。"""
        _opts = dict(print_options) if isinstance(print_options, dict) else None
        self._print_options = _opts or None

    def set_prefer_xlsx_engine(self, prefer_engine):
        """注入表格首选引擎（"wps"/"excel"；其它一律当空 = 不指定）。必须在 start() 之前调用。"""
        _p = str(prefer_engine or "").strip().lower()
        self._prefer_xlsx_engine = _p if _p in ("wps", "excel") else ""

    def set_ppt_options(self, ppt_options):
        """注入演示文稿版式参数（None/空 dict = 每页一张幻灯片）。必须在 start() 之前调用。"""
        _opts = dict(ppt_options) if isinstance(ppt_options, dict) else None
        self._ppt_options = _opts or None

    def set_prefer_ppt_engine(self, prefer_engine):
        """注入演示文稿首选引擎（"powerpoint"/"wps"/"libreoffice"；其它一律当空 = 不指定）。"""
        _p = str(prefer_engine or "").strip().lower()
        self._prefer_ppt_engine = _p if _p in ("powerpoint", "wps", "libreoffice") else ""

    def set_md_engine(self, md_engine):
        """注入 Markdown 引擎（"auto"/"wkhtmltopdf"/"browser"/"pandoc"）。

        必须在 start() 之前调用；非法值当 auto（宁可慢一点也要出纸，不静默失败）。
        """
        _e = str(md_engine or "").strip().lower()
        self._md_engine = _e if _e in ("auto", "wkhtmltopdf", "browser", "pandoc") else ""

    def cancel(self):
        """协作式取消：置标志，run() 各阶段检查后优雅退出（替代 terminate 强杀）。"""
        self._cancelled = True

    def run(self):
        """线程入口：先排队抢一个转换槽位，再真正转换（并发上限见 `_convert_slots()`）。

        2026-11 现场（一次拖入 28 个文件）：改动前 28 个 worker 同时各拉一个
        WINWORD.EXE，个别文件转换卡住/失败 ⇒ 那一行的页数永远补不上。限并发后
        排队等槽位的线程仍可协作式取消（不会把"清空标签页"卡住 2 秒以上）。"""
        if self._cancelled:
            self.finished.emit(self._row, self._file_path, "", _GUI.CONVERT_CANCELLED, "")
            return
        slot = _GUI._convert_slots()
        while not slot.acquire(timeout=0.1):
            if self._cancelled:
                self.finished.emit(self._row, self._file_path, "", _GUI.CONVERT_CANCELLED, "")
                return
        try:
            self._run_convert()
        finally:
            slot.release()

    def _run_convert(self):
        from converter import (_convert_via_word_com, _convert_via_wps_com, get_converter,
                               _pdf_product_ok, _prepare_office_src, office_source_scope)
        from pdf_printer import get_pdf_info
        import paths as _paths

        # PDF 缓存目录（与 cloud_client.py 共用 %APPDATA%\HN打印工具\pdf_cache）
        cache_dir = _paths.pdf_cache_dir()
        os.makedirs(cache_dir, exist_ok=True)
        temp_pdf: str | None = None
        try:
            ext = os.path.splitext(self._file_path)[1].lower()
            if self._cancelled:
                self.finished.emit(self._row, self._file_path, "", _GUI.CONVERT_CANCELLED, "")
                return
            if ext in (".xls", ".xlsx", ".et"):
                # 2026-11-02：表格交给 Excel/WPS 自己排版（Worksheet.ExportAsFixedFormat），
                # 与用户在 Excel 里按「打印」得到的结果一致；代码**不得**改写页边距/缩放/
                # 打印区域（见 xlsx_printer.py 模块说明）。
                # 产物按「引擎身份」命名落盘：Excel / WPS / LibreOffice 的版式不同，
                # 同一条缓存记录不能混用（缓存 key = md5 + _x{excel|wps|lo}）。
                import xlsx_printer as _xp
                if self._source_md5:
                    _tmp_out = os.path.join(
                        cache_dir, f".xlsx_{self._source_md5[:8]}_{os.getpid()}.pdf")
                else:
                    import tempfile as _tf
                    _fd, _tmp_out = _tf.mkstemp(suffix=".pdf", prefix="_xlsx_")
                    os.close(_fd)
                try:
                    _res = _xp.export_to_pdf(self._file_path, _tmp_out,
                                             from_cloud=self._from_cloud,
                                             allow_cloud_com=self._allow_cloud_com,
                                             # 版式：None ⇒ 引擎完全不碰 PageSetup（旧行为）
                                             print_options=self._print_options,
                                             # 首选引擎："" ⇒ 既有链（来源识别在 converter 里
                                             # 也会做一次，这里显式传是为了让缓存/日志口径一致）
                                             prefer_engine=self._prefer_xlsx_engine)
                except Exception:
                    # 失败不留半成品在 pdf_cache（.xlsx_*.pdf 会被当成孤儿文件）
                    if os.path.isfile(_tmp_out):
                        try:
                            os.remove(_tmp_out)
                        except OSError:
                            pass
                    raise
                if self._source_md5:
                    # 缓存 key 必须带上版式签名（xlsx_printer.cache_key 支持 _o{签名}）：
                    # 同一份表格按两套页边距各导一次是两份不同的 PDF，共用一个 key 会拿错版。
                    _target = os.path.join(
                        cache_dir,
                        _xp.cache_key(self._source_md5, "", _res.engine,
                                      self._print_options) + ".pdf")
                    os.replace(_res.pdf_path, _target)
                    temp_pdf = _target
                else:
                    temp_pdf = _res.pdf_path
            elif ext in (".ppt", ".pptx", ".dps"):
                # 2026-12：演示文稿交给 PowerPoint / WPS 演示原生导出（讲义/备注/大纲/
                # 加框/隐藏页）；云端顾客文件由 ppt_printer 强制 LibreOffice。
                # 产物按「引擎身份 + 版式签名」落盘（PowerPoint / WPS / LO 的版式不同）。
                import ppt_printer as _pp
                if self._source_md5:
                    _tmp_out = os.path.join(
                        cache_dir, f".ppt_{self._source_md5[:8]}_{os.getpid()}.pdf")
                else:
                    import tempfile as _tf
                    _fd, _tmp_out = _tf.mkstemp(suffix=".pdf", prefix="_ppt_")
                    os.close(_fd)
                try:
                    _res = _pp.export_to_pdf(
                        self._file_path, _tmp_out,
                        from_cloud=self._from_cloud,
                        allow_cloud_com=self._allow_cloud_com,
                        print_options=self._ppt_options,
                        prefer_engine=self._prefer_ppt_engine)
                except Exception:
                    if os.path.isfile(_tmp_out):
                        try:
                            os.remove(_tmp_out)
                        except OSError:
                            pass
                    raise
                if self._source_md5:
                    _target = os.path.join(
                        cache_dir,
                        _pp.cache_key(self._source_md5, "", _res.engine,
                                      self._ppt_options) + ".pdf")
                    os.replace(_res.pdf_path, _target)
                    temp_pdf = _target
                else:
                    temp_pdf = _res.pdf_path
            elif (ext in (".doc", ".docx", ".wps", ".rtf") and self._engine != "libreoffice"
                    and (not self._from_cloud or self._allow_cloud_com)):
                # ⚠ 云端来源默认在上一行就被挡住（S1-04）：走 else 分支交给
                #   converter.convert(from_cloud=True) ⇒ LibreOffice，绝不给 Word/WPS 机会。
                #   只有「管理员自打 + 管理员上传」才会带 allow_cloud_com 进来。
                # 直接以 MD5 命名存入 pdf_cache（`.doc` / `.docx` 缓存 key 含引擎后缀：防止
                # WPS 文档（含 WPS 生成的 .doc 页脚文本框页码）被 Word 引擎转换的错误 PDF 被复用；
                # 若无 MD5 则用临时文件）
                if self._source_md5:
                    # 引擎后缀判定统一走 cache_engine_for（与读侧/索引侧同一口径）
                    _eng_key = _GUI.cache_engine_for(self._file_path, self._engine,
                                                self._md_engine)
                    temp_pdf = os.path.join(
                        cache_dir, _GUI.pdf_cache_key(self._source_md5, "", _eng_key) + ".pdf")
                else:
                    import tempfile as _tf
                    fd, temp_pdf = _tf.mkstemp(suffix=".pdf", prefix="_conv_")
                    os.close(fd)
                if self._cancelled:
                    self.finished.emit(self._row, self._file_path, "", 0, "")
                    return
                # 2026-12 审计 M-1：直调 COM 以前绕过了 `_sanitize_office_refs`。这里先做
                # 同一套外部引用剥离（临时副本，源文件不动），再交给 COM；云端来源标记
                # 原样传入，供 WPS/Word 在缺 AutomationSecurity 时 fail-closed。
                _clean_src, _clean_tmp = _prepare_office_src(self._file_path)
                try:
                    with office_source_scope(self._from_cloud):
                        if self._engine == "wps":
                            _convert_via_wps_com(_clean_src, temp_pdf)
                        else:
                            _convert_via_word_com(_clean_src, temp_pdf)
                finally:
                    if _clean_tmp and os.path.isfile(_clean_tmp):
                        try:
                            os.remove(_clean_tmp)
                        except OSError:
                            pass
                # 2026-11-10（体检 🔴16）：COM 会「静默成功」——不抛异常，但写出来的是
                # 0 字节 / 半截 / 根本不是 PDF。上面这条直转分支以前写完就当真，只读页数；
                # 读失败也只 warning + emit(0)、**不删文件** ⇒ 坏 PDF 永久占据这个缓存 key，
                # 之后每次打印都命中它，谁也不会有第二次转换机会。
                # 产物校验复用 converter 的同一份实现（链内外各写一套迟早漂移）。
                if not _pdf_product_ok(temp_pdf):
                    _GUI.logger.warning("docx 直转产物无效（空 / 非 PDF），已丢弃并降级 LibreOffice：%s",
                                   os.path.basename(self._file_path))
                    try:
                        if temp_pdf and os.path.isfile(temp_pdf):
                            os.remove(temp_pdf)
                    except OSError:
                        pass
                    raise RuntimeError("docx 直转产物无效（空 / 非 PDF）")
            else:
                converter = get_converter()
                # md_engine（Phase 0.3）只对 Markdown 生效；空串 = auto（旧行为）
                temp_pdf = converter.convert(self._file_path, from_cloud=self._from_cloud,
                                             allow_cloud_com=self._allow_cloud_com,
                                             md_engine=self._md_engine or "auto")
        except Exception:
            # Word/WPS 引擎失败，降级到 LibreOffice
            # 2026-11：这条降级以前是**完全静默**的，失败只体现在界面上那个 "?" ——
            # 现场出了问题连日志都查不到。现在两级失败都留痕。
            _GUI.logger.warning("PDF 转换失败，降级 LibreOffice：%s",
                           os.path.basename(self._file_path), exc_info=True)
            if (ext in (".doc", ".docx", ".wps", ".rtf") and self._engine != "libreoffice"
                    and (not self._from_cloud or self._allow_cloud_com)):
                try:
                    if temp_pdf and os.path.isfile(temp_pdf):
                        os.remove(temp_pdf)
                except OSError:
                    pass
                try:
                    converter = get_converter()
                    temp_pdf = converter.convert(self._file_path, from_cloud=self._from_cloud,
                                                 allow_cloud_com=self._allow_cloud_com)
                except Exception:
                    _GUI.logger.warning("PDF 转换彻底失败：%s",
                                   os.path.basename(self._file_path), exc_info=True)
                    self.finished.emit(self._row, self._file_path, "", 0, "")
                    return
            else:
                _GUI.logger.warning("PDF 转换彻底失败：%s",
                               os.path.basename(self._file_path), exc_info=True)
                self.finished.emit(self._row, self._file_path, "", 0, "")
                return
        if self._cancelled:
            self.finished.emit(self._row, self._file_path, "", _GUI.CONVERT_CANCELLED, "")
            return

        # 2026-11：这一步以前在 try 之外 —— 它一抛异常，run() 就直接炸掉，
        # `finished` 永不 emit ⇒ 那一行永远停在 "?"，而且连线程异常都没有日志。
        try:
            info = get_pdf_info(temp_pdf)
        except Exception:
            _GUI.logger.warning("PDF 已转换但读不出页数：%s",
                           os.path.basename(self._file_path), exc_info=True)
            # 2026-11-10（体检 🔴16）：读不出页数的产物同样会永久占着缓存 key。
            # 只在「确实不是一份像样的 PDF」时删（%PDF 头 + 非空），
            # 免得把「PyMuPDF 恰好读不了、但打印机能吃」的文件当垃圾清掉。
            try:
                if temp_pdf and os.path.isfile(temp_pdf) and not _pdf_product_ok(temp_pdf):
                    os.remove(temp_pdf)
            except OSError:
                pass
            self.finished.emit(self._row, self._file_path, "", 0, "")
            return
        self.finished.emit(self._row, self._file_path, temp_pdf, info["page_count"], info["orientation"])


class StageFilesWorker(QThread):
    """把「添加文件」里最重的几段搬出主线程：复制工作副本 + 读文件属性（含 MD5）。

    2026-11-17 现场：往窗口里拖一批文件，界面整段假死 —— 复制 N 份副本（stage_file 是
    shutil.copy2）、PDF 逐页判朝向（PyPDF2）、栅格化末页查空白（PyMuPDF）、DOCX 解包、
    算整文件 MD5，全都跑在 dropEvent 的调用栈里（主线程）。文件一大就是几十秒点不动。

    这里只做"文件里的事"，**绝不碰任何 Qt 对象**（在 QThread 里动控件是未定义行为）：
    结果经 done 信号交回主线程（MainWindow 的槽 ⇒ 自动排队到 GUI 线程），由
    _apply_staged_files 建 PrintJob、刷表格、起预转换。

    ⚠ 副本在**复制前**就先 staging.reserve() 占位、挂到任务上再由主线程 unreserve()：
    否则"复制完 → 还没挂上任务"的空窗里，只要触发一次清扫（加/删文件、退出、定时保留期
    清理都会触发）就能把刚复制好的副本删掉，任务当场变成"文件不存在"。
    """

    done = Signal(object)

    def __init__(self, items, image_orientation: str = "auto", parent=None):
        super().__init__(parent)
        # [(src, ext, adopted), ...]，主线程已做过存在性/后缀过滤；adopted=True 表示
        # src 是 snatch() 在拖放事件里就搬进暂存目录的副本（已 reserve，只等这里记账）。
        self._items = list(items)
        self._image_orientation = image_orientation or "auto"
        self._cancelled = False

    def cancel(self) -> None:
        """退出时叫停（主线程仍会等 run() 返回；半截 .part 由 stage_file 下次自己清）。"""
        self._cancelled = True

    def run(self) -> None:
        try:
            # .doc / .docx 都要看「谁生成的」再选引擎：WPS 生成的 .doc 页码是页脚文本框，
            # Word 渲染会丢后面的位数（2026-11-25 现场：12/13 → 1），必须走 WPS。
            from converter import _read_office_last_editor, get_available_engines
        except Exception:                  # 引擎探测不可用 ⇒ 一律按 word（与旧行为一致）
            _read_office_last_editor = None
            get_available_engines = None
        available = None
        engines_probed = False
        out: list = []
        for item in self._items:
            src, ext = item[0], item[1]
            adopted = bool(item[2]) if len(item) > 2 else False
            if self._cancelled:
                break
            rec = {
                "src": src, "ext": ext, "work_path": src, "staged": False,
                "page_count": 0, "orientation": "", "blank_tail": 0,
                "engine": "word", "md5": "", "error": "",
            }
            reserved = ""
            try:
                # ① 复制工作副本（原件之后被删/临时目录被清理都不影响打印）
                if not _GUI.staging.is_staged(src):
                    try:
                        reserved = _GUI.staging.staged_path_for(src)
                        _GUI.staging.reserve(reserved)
                    except Exception:
                        reserved = ""
                work_path = _GUI.staging.stage_file(src)
                if work_path != src:
                    rec["staged"] = True
                    if reserved and (os.path.normcase(os.path.abspath(work_path))
                                     != os.path.normcase(os.path.abspath(reserved))):
                        # 复用了一份同源旧副本 ⇒ 改占真正要用的那一份
                        _GUI.staging.unreserve(reserved)
                        _GUI.staging.reserve(work_path)
                elif reserved:
                    _GUI.staging.unreserve(reserved)
                if adopted:
                    # snatch() 已经在拖放事件内搬好并 reserve() 了这份副本：这里只记账，
                    # 交给 _apply_staged_files 末尾统一 unreserve。
                    rec["staged"] = True
                rec["work_path"] = work_path
                # ② 文件属性（预转换要用 MD5 查缓存；PDF 要页数/朝向/末页空白）
                if ext != ".pdf":
                    rec["md5"] = _GUI._file_md5(work_path)
                if ext == ".pdf":
                    info = _GUI.get_pdf_info(work_path) or {}
                    rec["page_count"] = int(info.get("page_count") or 0)
                    rec["orientation"] = str(info.get("orientation") or "")
                    try:
                        rec["blank_tail"] = int(_GUI.detect_trailing_blank_pages(work_path) or 0)
                    except Exception:
                        rec["blank_tail"] = 0
                elif ext == ".docx":
                    rec["orientation"] = _GUI.get_docx_orientation(work_path) or ""
                elif ext in _GUI._IMAGE_EXTS:
                    info = _GUI.get_image_info(work_path, self._image_orientation) or {}
                    rec["page_count"] = int(info.get("page_count") or 0)
                    rec["orientation"] = str(info.get("orientation") or "")
                # ③ Office 转换引擎（只探测 exe/注册表，绝不 Dispatch COM ⇒ 可离线跑）
                if ext in (".doc", ".docx", ".wps", ".rtf") and get_available_engines is not None:
                    if not engines_probed:
                        available = get_available_engines() or {}
                        engines_probed = True
                    try:
                        editor = _read_office_last_editor(work_path) if _read_office_last_editor else None
                    except Exception:
                        editor = None
                    preferred = "wps" if editor == "wps" else "word"
                    for eng in [preferred] + [e for e in ("word", "wps", "libreoffice")
                                              if e != preferred]:
                        if available.get(eng, False):
                            rec["engine"] = eng
                            break
                elif ext in (".ppt", ".pptx", ".dps"):
                    try:
                        import ppt_printer as _pp
                        editor = _pp.author_engine(work_path)
                    except Exception:
                        _pp = None
                        editor = "wps" if ext == ".dps" else ""
                    if ext == ".dps":
                        candidates = ["wps", "libreoffice"]
                        rec["engine"] = "wps"
                    else:
                        preferred = "wps" if editor == "wps" else "powerpoint"
                        candidates = [preferred] + [e for e in ("powerpoint", "wps", "libreoffice")
                                                    if e != preferred]
                        rec["engine"] = preferred
                    if _pp is not None:
                        for eng in candidates:
                            try:
                                if _pp.engine_available(eng):
                                    rec["engine"] = eng
                                    break
                            except Exception:
                                pass
            except Exception as e:
                rec["error"] = f"{type(e).__name__}: {e}"
                _GUI.logger.warning(f"添加文件时读属性失败（按默认值加入）: {src} → {e}",
                               exc_info=True)
            out.append(rec)
        self.done.emit(out)


_EXPORT_NAMES = (
    "ConvertWorker",
    "StageFilesWorker",
)
