# -*- coding: utf-8 -*-
"""字体 Worker：FontCheckWorker / CloudAutoInstallWorker / CloudAutoUploadWorker。

2026-12-22 单文件巨石拆分：自 gui.py 纯搬运。对外类名 / 行为不变。
依赖解析：gui.py 自定义的模块级名字 / 本地模块导入 / 测试会 monkeypatch 的名字通过 ``_GUI.<name>``
在调用时动态读取，保证测试 monkeypatch 与运行时重赋值语义等价；标准库与 PySide6 常规控件按需直接 import。
"""
from __future__ import annotations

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

class FontCheckWorker(QThread):
    """后台查一批文件用到的字体、本机缺哪些（2026-10-31 用户需求）。

    为什么不能在主线程查：
      · .docx 解 zip 读 XML 约 10 ms，很快；
      · .pdf 第一次要 `import fitz`（约 0.9 s，PyMuPDF 导入慢），热了以后 16 ms/份。
    一次拖 20 个 PDF 进来就可能是十几秒 ⇒ 一律后台跑，查完回主线程刷新那一行。
    任何异常都吞掉并当作"查不出"（`missing=[]`）：查字体绝不能变成打印的前置故障。
    """

    # (file_path, 本机缺的字体名列表, 查的时候的系统字体指纹, PDF 里没嵌入字形的字体名,
    #  文件里被写成列表的字体名 —— `黑体;黑体` 这种 Word 认不出的名字)
    checked = Signal(str, list, str, list, list)

    def __init__(self, file_paths: list[str], fingerprint: str, parent=None):
        super().__init__(parent)
        self._paths = list(file_paths or [])
        self._fp = fingerprint or ""
        self._cancelled = False

    def cancel(self):
        """协作式取消（退出/关窗时用；不 terminate）。"""
        self._cancelled = True

    def run(self):
        for p in self._paths:
            if self._cancelled:
                return
            missing: list = []
            nonembedded: list = []
            bad_names: list = []
            try:
                _rep = _GUI.font_check.check_file(p)
                missing = list(_rep.get("missing") or [])
                nonembedded = list(_rep.get("nonembedded") or [])
                # 写坏的字体名（`黑体;黑体`）—— 不属于"没装"，装这个名字的字体救不了；
                # 但是转换前 converter 会在副本上修成单名，所以修好后的族名会照常算进 missing。
                bad_names = list(_rep.get("bad_font_names") or [])
            except Exception:
                _GUI.logger.debug("字体检查失败: %s", p, exc_info=True)
            if self._cancelled:
                return
            try:
                self.checked.emit(p, missing, self._fp, nonembedded, bad_names)
            except RuntimeError:
                return          # 窗口已销毁


# ── 云端字体库：设置里的「缺字体时自动从云端装」（默认关）──────────────
class CloudAutoInstallWorker(QThread):
    """后台把「本机缺、云端有、可一键装」的字体装掉（设置项默认关）。

    走 CloudFontDialog.install_rows 的同一条串行路径（下载 → sha256 → font_install），
    只是不弹窗。任何异常都吞掉并当作"没装成"：自动装字体绝不能变成加文件的故障。
    """

    done = Signal(object)

    def __init__(self, rows: list, cloud, parent=None):
        super().__init__(parent)
        self._rows = list(rows or [])
        self._cloud = cloud
        self._cancelled = False

    def cancel(self):
        self._cancelled = True

    def run(self):
        res = {"installed": [], "failed": [], "cancelled": 0}
        try:
            keys = [r.get("key") for r in self._rows if r.get("key")]
            res = _GUI.cloud_font_dialog.install_rows(
                self._rows, keys, self._cloud,
                download_dir=_GUI.font_cloud.default_download_dir(),
                should_stop=lambda: self._cancelled,
            )
        except Exception as e:
            _GUI.logger.debug("云端字体自动安装失败", exc_info=True)
            res["error"] = str(e) or e.__class__.__name__
        try:
            self.done.emit(res)
        except RuntimeError:
            return          # 窗口已销毁


class CloudAutoUploadWorker(QThread):
    """后台把「云端在等、本机装着」的用户字体传上去（设置项默认关）。

    只扫当前用户字体目录 —— 系统字体一律不传（不变量④）。每个文件独立成败，
    失败只记一句日志；上传只是「给别的机器补货」，绝不能影响本机打印。
    """

    done = Signal(object)

    def __init__(self, items: list, cloud, parent=None):
        super().__init__(parent)
        self._items = list(items or [])
        self._cloud = cloud

    def run(self):
        res = {"uploaded": [], "skipped": [], "failed": []}
        for path, meta in self._items:
            try:
                out = self._cloud.upload(path, meta) or {}
            except Exception as e:
                res["failed"].append((path, str(e) or e.__class__.__name__))
                continue
            name = str(meta.get("family") or meta.get("full_name") or "")
            if out.get("success"):
                (res["skipped"] if out.get("dedup") else res["uploaded"]).append((path, name))
            else:
                res["failed"].append((path, str(out.get("message") or "上传失败")))
        try:
            self.done.emit(res)
        except RuntimeError:
            return          # 窗口已销毁


_EXPORT_NAMES = (
    "CloudAutoInstallWorker",
    "CloudAutoUploadWorker",
    "FontCheckWorker",
)
