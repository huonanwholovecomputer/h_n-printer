# -*- coding: utf-8 -*-
"""
xlsx_printer.py — 表格文件（.xls / .xlsx）→ PDF：**默认让 Excel/WPS 自己排版**

默认口径（`print_options=None`，也是既有 GUI 的调用方式）：用户的工作流不是"在工具里再排版
一次"，而是先在 Excel 里设好「边距 0.5cm / 页眉页脚 0 / 水平居中 / 调整所有列到一页」再按
Ctrl+P。所以默认**必须完全复现 Excel 自己的打印结果**，唯一可靠路径就是 Excel/WPS COM 的
`ExportAsFixedFormat`：缩放/页边距/打印区域/分页全由文件自己（Excel/WPS 解释）决定，这条路径
上代码**不得**写任何 PageSetup（一改就与用户看到的预览不一致，也会让旧缓存对不上）。

显式口径（只有调用方**显式传入 `print_options` 字典**时才发生）：把它当作"本次打印的期望
版式"，在导出前逐项写进 `PageSetup`（纸张 / 方向 / 页边距 / 页眉页脚 / 居中 / 缩放或
「调整为 N 页」/ 打印区域）。三条铁律：

  1. **只写在临时副本上**：`export_to_pdf` 本来就把源文件复制进 tempfile 目录再交 COM，
     PageSetup 只作用于那份副本；工作簿以 `ReadOnly=True` 打开、`Close(SaveChanges=False)`，
     用户源文件的字节一个都不变（`tests/verify_xlsx_print_options.py` 用 md5 守这条）。
  2. **只写受支持的属性，逐项记账**：每一项单独 try/except，失败记进
     `ExportResult.options_applied` 并在日志里点名「X 设置未生效（该引擎/版本不支持）」。
     Excel 与 WPS 的 `PageSetup` 覆盖面不同（WPS 缺 FitToPages* / PrintArea 的某些组合），
     绝不允许"设了但没生效却一声不响"。
  3. **选项进缓存键**：改页边距必须换一份缓存，否则会命中旧 PDF。`cache_key(...,
     print_options=…)` 追加 `_o{选项签名}`；`print_options=None` 时 key 逐字符与旧版相同，
     旧缓存照常命中（升级不动存量缓存）。

选项字典（全部可选；缺省按 GUI 打印选项面板的默认值补齐，见 `DEFAULT_PRINT_OPTIONS`，
由 `normalize_print_options` 归一化）：
`paper`(A4/A3/A5/Letter/Legal/B5 → PaperSize 9/8/11/1/5/13；含 GUI 面板的 A5，
不让它静默退化成 A4)、`orientation`(portrait/landscape)、
`margin_top_cm`/`margin_bottom_cm`/`margin_left_cm`/`margin_right_cm`(cm，内部 ×72/2.54 转 pt)、
`header_cm`/`footer_cm`、`center_h`/`center_v`(bool)、`fit`(none/sheet/cols/rows)、
`scale`(10–400)、`print_range`(active/workbook/ignore_area/selection)、
`selection`(选定区域的 A1 地址，可带工作表前缀，如 `A1:F20` / `Sheet1!A1:F20` /
`'我的表'!A1:F20` / `A1:B2,D5:E9`；只在 `print_range="selection"` 时生效)、
`worksheet`(要打印的工作表名；"" = 跟随文件上次保存的活动工作表)。

`print_range="selection"` 由调用方**显式给出**区域地址（GUI 面板 / 小印智能助手）。
Excel 的「选定区域」是会话内的临时状态、不存进文件，无人值守 COM 打开时拿不到——所以这里
从 `selection` 键取值，写 `PageSetup.PrintArea`；地址为空/不合法时**不写 PrintArea**、
记 warning 并把该项记为未生效（`options_honored=False`），绝不拿 UsedRange 顶替，也不清掉
文件自带的打印区域。`selection` 里写明了工作表、`worksheet` 又没选时，按前者的表导出。
地址框**预填**什么由调用方决定：GUI 面板在框为空时用 `default_selection_area(文件, 表名)`
取文件自己的默认区域（打印区域 → 已用区域 → 上次保存的选区）填进去，让人能直接打或顺手改。
那只是**建议值**，落不落进 `PageSetup.PrintArea` 仍只看 `selection` 键 —— 本模块不猜当前选区。
`print_range="workbook"` 是唯一会用 `Workbook.ExportAsFixedFormat` 导全部工作表的取值
（默认仍是「活动工作表」，见下）。

指定了 `worksheet` 时，导出前用 `_select_worksheet` 切到那张表（找不到就回退活动工作表并
记 warning）；不指定时行为与旧版逐字节相同。`print_range="workbook"` 时忽略该键。

引擎优先级：Excel → WPS(表格) → LibreOffice 兜底。兜底会**明写日志**「版式可能与 Excel
不一致」—— LibreOffice 不认 Excel 的全部排版语义（分页/窄边距/缩放常有偏差），它只是
"装不上 Excel 时别让用户白跑一趟"的最后一档。LibreOffice **不接受** `print_options`：
带选项降级时日志里会额外写一句「页边距/缩放/打印范围设置未生效」，不允许假装生效。

导出粒度（默认）= **活动工作表**（Excel 打印对话框的默认范围「打印活动工作表」）：
`Workbook.ExportAsFixedFormat` 会导出**全部**工作表，实测一个两工作表的工作簿导出 17 页，
而用户手里的参照 PDF 只有 5 页（正是活动工作表那一张）⇒ 默认导 `wb.ActiveSheet`。
日志里写清导出的 sheet 名与工作簿里一共几个 sheet，让人能核对"为什么只打了这几页"。

缓存身份：同一个 xlsx 用 Excel 与用 LibreOffice 导出的版式不同，**不能混用缓存**。
key 形态 `{md5}[_方向]_x{engine}[_o{选项签名}]`（`_xexcel` / `_xwps` / `_xlo`），读侧按引擎
优先级探测**当前仍可用的**引擎产物（Excel 卸载后就跳过 `_xexcel` 旧的，重新用 WPS 转）。

安全（S1-04 同一口径）：
  · 本地文件：Excel/WPS COM，实例用 `DispatchEx` 私有进程 + 打开前硬化
    （Visible=False / DisplayAlerts=False / AutomationSecurity=3 禁宏 / EnableEvents=False /
    AskToUpdateLinks=False），工作簿 ReadOnly=True 打开、Close(SaveChanges=False)，
    **绝不修改用户源文件**；
  · 云端顾客文件：不给 COM 机会（宏/外链），直接 LibreOffice —— 与 Word/PDF 同一条线；
  · 只退出**我们自己启动**的实例（`owned=True` 才 Quit）。默认恒 DispatchEx 私有实例；
    走 `GetActiveObject` 复用用户已开的 Excel 只在显式打开 `HN_XLSX_REUSE_EXCEL=1` 时发生，
    那时 `owned=False`，**永不 Quit**（绝不关用户正在编辑的 Excel）。

只有在 Excel/WPS 都装不上、又没装 LibreOffice 时才失败；错误信息写清缺什么。
"""

from __future__ import annotations

import ctypes
import contextvars
import hashlib
import json
import logging
import os
import posixpath
import re
import shutil
import tempfile
import threading
import time
import zipfile
from dataclasses import dataclass, field
from xml.etree import ElementTree

# 2026-12：云端来源经 contextvar 传给 _export_with_com，保持两参数/options-only 的调用形状
# （旧测试桩只接受 (engine, src, out)）。
_XLSX_FROM_CLOUD = contextvars.ContextVar("hn_xlsx_from_cloud", default=False)


class xlsx_source_scope:
    def __init__(self, from_cloud: bool):
        self._from_cloud = bool(from_cloud)
        self._token = None

    def __enter__(self):
        self._token = _XLSX_FROM_CLOUD.set(self._from_cloud)
        return self

    def __exit__(self, exc_type, exc, tb):
        if self._token is not None:
            _XLSX_FROM_CLOUD.reset(self._token)
        return False

logger = logging.getLogger(__name__)

# 本模块负责的扩展名（.xls = BIFF 老格式；.et = WPS 表格老格式 OLE，两者都只能交给
# Excel/WPS/LO，其中 .et 只有 WPS 表格能正确打开，导出时跳过 Excel）
XLSX_EXTS = (".xls", ".xlsx", ".et")

# 引擎顺序 = 与 Excel 自己打印的一致性排序。LibreOffice 只是兜底。
ENGINE_ORDER = ("excel", "wps", "libreoffice")

ENGINE_LABELS = {
    "excel": "Microsoft Excel",
    "wps": "WPS 表格",
    "libreoffice": "LibreOffice",
}

# PDF 缓存 key 里的引擎身份后缀（不同引擎版式不同，绝不能共用一份缓存）
CACHE_TAGS = {"excel": "excel", "wps": "wps", "libreoffice": "lo"}

# 各引擎的 COM ProgID（Excel 表格 / WPS 表格；WPS 的 ET.Application 老版本，本机没有）
_PROGIDS = {"excel": "Excel.Application", "wps": "KET.Application"}

# 复用用户已开实例的开关（默认关闭：见模块 docstring 的 2026-10-24 事故）
_REUSE_ENV = "HN_XLSX_REUSE_EXCEL"

# Quit() 之后等进程真正退出多久（Excel 的关闭是异步的；实测正常 <1s，等不到就强制收尾）
_EXIT_WAIT_S = 3.0

# 引擎对应的进程映像名（强制收尾前的保险：PID 会被复用，只认这些名字）
_APP_IMAGES = {
    "excel": ("excel.exe",),
    "wps": ("wps.exe", "et.exe", "ket.exe"),
    "libreoffice": ("soffice.exe", "soffice.bin"),
}

# 引擎可用性探测缓存（只查注册表/文件系统，**不启动 COM**）
_probe_cache: dict[str, bool | None] = {"excel": None, "wps": None, "libreoffice": None}
_probe_lock = threading.Lock()

# xlCalculationManual 之类不碰：公式必须照 Excel 打开时的口径算好再导出


class XlsxExportError(RuntimeError):
    """表格导出失败（密码保护 / 文件损坏 / 引擎全不可用）。信息面向使用者。"""


@dataclass(frozen=True)
class ExportResult:
    """一次表格导出的结果。"""
    engine: str                 # excel | wps | libreoffice
    pdf_path: str
    sheet: str = ""             # 实际导出的工作表名（活动工作表）
    sheet_count: int = 0        # 工作簿里一共有几个工作表（>1 时日志会提示只打了活动表）
    fallback: bool = False      # 是否走了兜底引擎（LibreOffice）
    hardened: dict = field(default_factory=dict)   # 逐项硬化结果（没有 COM 时为空）
    elapsed: float = 0.0
    # 本次生效的页面设置（归一化后的字典；没传 print_options 时为空 = 旧行为）
    print_options: dict = field(default_factory=dict)
    # 逐项记账 {属性名: 是否真的写进去了}；LibreOffice 兜底为本引擎不支持 ⇒ 空
    options_applied: dict = field(default_factory=dict)

    @property
    def engine_label(self) -> str:
        return engine_label(self.engine)

    @property
    def cache_tag(self) -> str:
        return CACHE_TAGS.get(self.engine, "")

    @property
    def options_honored(self) -> bool:
        """请求了 print_options 时，是否每一项都真的生效（没请求 → True）。"""
        if not self.print_options:
            return True
        return bool(self.options_applied) and all(self.options_applied.values())


# ============================================================
# 小工具
# ============================================================

def _engine_probe_disabled() -> bool:
    """`HN_NO_ENGINE_PROBE=1` ⇒ 探测一律"不可用"（与 converter 同一道硬闸门）。

    测试/CI 用它保证任何脚本都不会启动或附着 Office。converter 里已有同名实现，
    这里不 import 它（避免 import 环），行为保持逐字一致。
    """
    return (os.environ.get("HN_NO_ENGINE_PROBE") or "").strip().lower() in (
        "1", "true", "yes", "on")


def ext_of(path_or_ext: str) -> str:
    """取扩展名（小写含点）；也接受裸扩展名（".xlsx"）。"""
    s = str(path_or_ext or "")
    if s.startswith(".") and s.count(".") == 1:
        return s.lower()
    return os.path.splitext(s)[1].lower()


def is_xlsx(path_or_ext: str) -> bool:
    """是不是本模块负责的表格文件。"""
    return ext_of(path_or_ext) in XLSX_EXTS


def engine_label(engine: str) -> str:
    return ENGINE_LABELS.get(str(engine or ""), str(engine or ""))


# ============================================================
# 工作表名清单（GUI 的「工作表」下拉框用；不启动 Office、不加新依赖）
# ============================================================

_SHEET_NAME_CACHE: dict = {}
_SHEET_NAME_LOCK = threading.Lock()
_SHEET_NAME_CACHE_MAX = 64
_WORKBOOK_XML_MAX_BYTES = 4 * 1024 * 1024   # workbook.xml 正常只有几 KB；超限当异常文件


def list_worksheet_names(file_path: str, include_hidden: bool = False) -> list[str] | None:
    """只读一个表格文件里有哪些工作表 → 名字列表（按工作簿里的标签顺序）；读不出返回 None。

    为什么自己拆 zip 而不用 openpyxl：openpyxl **不是**本项目的依赖（requirements.txt 里没有，
    门店干净机器装上也没有），为了填一个下拉框引入新依赖不划算。xlsx/xlsm 本质是 zip，
    表名清单就在 `xl/workbook.xml` 的 <sheets> 里，用标准库 zipfile + ElementTree 读几 KB
    即可 —— 更快的是不启动 Excel/WPS（COM 起一个实例要好几秒，下拉框撑不住）。

    为什么默认跳过隐藏表：Excel 的打印范围下拉框里也不列隐藏表，且隐藏表**无法**
    `Activate()`（会抛 1004）。列出来让用户选，等于给他一个"选了却回退到别的表"的坑。

    `.xls`（BIFF 老二进制）不是 zip：返回 None —— 面板只显示「跟随文件的活动工作表」，
    引擎那条路径与改动前完全一致（老格式照样能打，只是不能选表）。

    结果按 (绝对路径, 修改时间纳秒, 大小) 缓存：面板每次刷新选区都会问一遍表名，
    同一份文件反复解 zip 没必要；文件一改（mtime/大小变）自然换新条目。
    """
    path = str(file_path or "")
    if not path or not is_xlsx(path) or not os.path.isfile(path):
        return None
    try:
        st = os.stat(path)
        key = (os.path.abspath(path), int(getattr(st, "st_mtime_ns", 0)),
               int(st.st_size), bool(include_hidden))
    except OSError as e:
        logger.debug(f"读表名清单：取文件信息失败 {path}: {e}")
        return None
    with _SHEET_NAME_LOCK:
        cached = _SHEET_NAME_CACHE.get(key)
        if cached is not None:
            return list(cached)
    names: list[str] | None = None
    try:
        with zipfile.ZipFile(path) as zf:
            try:
                info = zf.getinfo("xl/workbook.xml")
            except KeyError:
                # .xls 换了扩展名 / 加密文件 / 残缺包：当作读不出，回退旧行为
                logger.debug(f"读表名清单：{os.path.basename(path)} 里没有 xl/workbook.xml")
                return None
            if info.file_size > _WORKBOOK_XML_MAX_BYTES:
                logger.debug(f"读表名清单：xl/workbook.xml 过大（{info.file_size} 字节），跳过")
                return None
            root = ElementTree.fromstring(zf.read("xl/workbook.xml"))
        found: list[str] = []
        # 命名空间前缀各版本可能不同（有的引擎写 x:sheet），所以按本地名比，别写死 URI
        for el in root.iter():
            if not isinstance(el.tag, str) or el.tag.rsplit("}", 1)[-1] != "sheet":
                continue
            name = el.get("name")
            if not name:
                continue
            state = str(el.get("state") or "").strip().lower()
            hidden = state in ("hidden", "veryhidden")
            if hidden and not include_hidden:
                continue
            found.append(name)
        names = found
    except (OSError, zipfile.BadZipFile, ElementTree.ParseError) as e:
        logger.debug(f"读表名清单失败（{os.path.basename(path)}）: {e}")
        return None
    except Exception as e:  # noqa: BLE001 —— 任何解析异常都不该挡住用户选文件
        logger.debug(f"读表名清单异常（{os.path.basename(path)}）: {e}")
        return None
    with _SHEET_NAME_LOCK:
        if len(_SHEET_NAME_CACHE) >= _SHEET_NAME_CACHE_MAX:
            _SHEET_NAME_CACHE.clear()   # 简单粗暴：条目极少，整批丢比精细 LRU 划算
        _SHEET_NAME_CACHE[key] = list(names)
    return names


def progid_available(prog_id: str, use_cache: bool = True) -> bool:
    """只查注册表判断 COM ProgID 是否注册（不启动 COM，毫秒级）。"""
    global _probe_cache
    key = str(prog_id or "")
    if not key:
        return False
    if _engine_probe_disabled():
        return False
    with _probe_lock:
        if use_cache and key in _probe_cache and _probe_cache[key] is not None:
            return bool(_probe_cache[key])
    ok = False
    try:
        import winreg  # noqa: PLC0415
        with winreg.OpenKey(winreg.HKEY_CLASSES_ROOT, key + r"\CLSID") as k:
            clsid, _ = winreg.QueryValueEx(k, "")
        if clsid:
            # CLSID 存在还不够：真正的服务器注册在 CLSID\{...}\LocalServer32
            try:
                with winreg.OpenKey(winreg.HKEY_CLASSES_ROOT,
                                    r"CLSID\%s\LocalServer32" % clsid):
                    pass
                ok = True
            except OSError:
                ok = True   # 至少 ProgID→CLSID 是通的（部分版本用 InprocServer32）
    except OSError:
        ok = False
    except Exception:  # noqa: BLE001 —— 非 Windows / 权限问题一律当不可用
        ok = False
    with _probe_lock:
        _probe_cache[key] = ok
    return ok


def engine_available(engine: str) -> bool:
    """某引擎当前是否可用（Excel/WPS 查注册表；LibreOffice 查可执行文件）。"""
    eng = str(engine or "")
    if eng in _PROGIDS:
        return progid_available(_PROGIDS[eng])
    if eng == "libreoffice":
        with _probe_lock:
            if _probe_cache.get("libreoffice") is not None:
                return bool(_probe_cache["libreoffice"])
        ok = False
        if not _engine_probe_disabled():
            try:
                import converter  # noqa: PLC0415 —— 延迟 import，避免与 converter 形成环
                ok = converter._find_libreoffice() is not None
            except Exception:  # noqa: BLE001
                ok = False
        with _probe_lock:
            _probe_cache["libreoffice"] = ok
        return ok
    return False


def live_engines() -> list[str]:
    """当前可用引擎，按优先级排序（用于缓存探测与降级链）。"""
    return [e for e in ENGINE_ORDER if engine_available(e)]


def reset_probe_cache() -> None:
    """清空引擎探测缓存（测试/装完 Office 后重新探测用）。"""
    with _probe_lock:
        for k in _probe_cache:
            _probe_cache[k] = None


# ============================================================
# 页面设置选项（print_options）—— 只有显式传入时才碰 PageSetup
# ============================================================

# 纸张名 → Excel `PageSetup.PaperSize` 常量
# （xlPaperA4=9 / A3=8 / A5=11 / Letter=1 / Legal=5 / B5=13）
# A5 是 GUI 面板也会给出的取值（printer_config.PAPER_SIZES），必须有映射：
# 少一项就会静默回退 A4，用户选 A5 打出 A4 —— 这类"设了没生效"正是契约禁止的。
PAPER_SIZES = {"A4": 9, "A3": 8, "A5": 11, "Letter": 1, "Legal": 5, "B5": 13}

# 方向 → `PageSetup.Orientation`（xlPortrait=1 / xlLandscape=2）
ORIENTATIONS = {"portrait": 1, "landscape": 2}

# 缩放口径：none = 固定百分比；sheet/cols/rows = 「调整为 N 页」的各维度
FIT_MODES = ("none", "sheet", "cols", "rows")

# 打印范围：active = 活动工作表（默认，与旧行为一致，尊重文件里已有的打印区域）；
# workbook = 全部工作表；ignore_area = 清空 PrintArea（按已用区域整张打）。
# selection = 只打 `selection` 给出的 A1 区域（地址由调用方显式提供，2026-11-06 由小印智能
# 助手的需求重新加回）。注意：Excel 的「选定区域」是会话内状态、不存进文件，无人值守 COM
# 拿不到；旧实现（2026-11-03 删除）是拿 UsedRange 顶替 ⇒ 等于 active 还覆盖文件打印区域。
# 现在的契约是"地址必须由调用方给出"，拿不到就记未生效，绝不再猜。
PRINT_RANGES = ("active", "workbook", "ignore_area", "selection")

# cm → pt：PageSetup 的 *Margin 单位是磅，1 inch = 72 pt
CM_TO_PT = 72.0 / 2.54

# 归一化默认值（Lead 2026-11-03 定稿，与 GUI 打印选项面板默认值同一份口径）：
# A4 纵向；页边距四边 1cm；页眉/页脚 0；水平居中开、垂直居中关；
# 缩放「将所有列调整为一页」(fit=cols)；打印范围「活动工作表」。
# 注意：`scale` 只在 fit="none" 时才生效（fit≠none 时 COM 走 FitToPages*，Zoom=False）。
# worksheet："" = 跟随文件上次保存的活动工作表（默认）；非空 = 导出前激活那张表。
DEFAULT_PRINT_OPTIONS = {
    "paper": "A4",
    "orientation": "portrait",
    "margin_top_cm": 1.0,
    "margin_bottom_cm": 1.0,
    "margin_left_cm": 1.0,
    "margin_right_cm": 1.0,
    "header_cm": 0.0,
    "footer_cm": 0.0,
    "center_h": True,
    "center_v": False,
    "fit": "cols",
    "scale": 100,
    "print_range": "active",
    "selection": "",
    "worksheet": "",
}

_MARGIN_MIN_CM = 0.0
_MARGIN_MAX_CM = 20.0          # 超过 A4 短边的"边距"没有意义，钳住防 COM 抛错
_SCALE_MIN, _SCALE_MAX = 10, 400   # Excel 允许的缩放百分比范围

_TRUE_WORDS = {"1", "true", "yes", "on", "y", "是", "开", "打开"}
_FALSE_WORDS = {"0", "false", "no", "off", "n", "否", "关", "关闭", ""}


def _choice_name(value, table: dict, default: str, field_name: str) -> str:
    """把取值按不区分大小写对到 table 的规范名；对不上就回退默认并打日志。"""
    if value is None:
        return default
    text = str(value).strip()
    if not text:
        return default
    for name in table:
        if name.lower() == text.lower():
            return name
    logger.warning(f"print_options[{field_name}]={value!r} 不是支持的取值（{sorted(table)}），回退 {default}")
    return default


def _as_cm(value, default: float, field_name: str) -> float:
    """页边距：转 float、钳 0–20cm、保留 2 位（保证选项签名可复现）。"""
    if value is None:
        return default
    try:
        num = float(value)
    except (TypeError, ValueError):
        logger.warning(f"print_options[{field_name}]={value!r} 不是数字，回退 {default:g}cm")
        return default
    if num != num or num in (float("inf"), float("-inf")):   # NaN / inf
        logger.warning(f"print_options[{field_name}]={value!r} 不是有限数，回退 {default:g}cm")
        return default
    return round(max(_MARGIN_MIN_CM, min(_MARGIN_MAX_CM, num)), 2)


def _as_scale(value) -> int:
    if value is None:
        return DEFAULT_PRINT_OPTIONS["scale"]
    try:
        num = int(round(float(value)))
    except (TypeError, ValueError):
        logger.warning(f"print_options[scale]={value!r} 不是数字，回退 100")
        return 100
    return max(_SCALE_MIN, min(_SCALE_MAX, num))


def _as_bool(value, default: bool = False, field_name: str = "") -> bool:
    """真值解析：字符串 "false"/"0"/"关" 必须得 False（`bool("false")` 是 True，坑）。"""
    if value is None:
        return default
    if isinstance(value, bool):
        return value
    if isinstance(value, (int, float)):
        return bool(value)
    text = str(value).strip().lower()
    if text in _TRUE_WORDS:
        return True
    if text in _FALSE_WORDS:
        return False
    logger.warning(f"print_options[{field_name}]={value!r} 无法当布尔值，回退 {default}")
    return default


def _as_sheet_name(value) -> str:
    """工作表名：非字符串/空白 → `""`（= 跟随文件上次保存的活动工作表）。

    这里**不**校验"表是否真的存在"：本模块拿到 options 时还没打开工作簿，而且文件可能被
    改名/删表，只有 `_activate_worksheet` 在打开之后才判得准。名字原样保留，对不上时由
    那一步回退活动工作表并记 warning —— 绝不在这里把用户的选择悄悄抹成默认。
    长度上限 120（Excel 表名上限 31，这里只为防止异常配置串无限增长）。
    """
    if not isinstance(value, str):
        return ""
    return value.strip()[:120]


# 选定区域的 A1 地址：单元格 / 区域 / 整列 / 整行（可多段，逗号分隔）。
# 不在这里校验行列上限（XFD / 1048576）：越界地址交给 Excel 自己拒绝并记「PrintArea 未生效」，
# 这里只挡明显不是地址的字符串（如「选中区域」「C:\a.xlsx」「今天的数据」）。
_ADDRESS_PART_RE = re.compile(
    r"(?:"
    r"\$?[A-Za-z]{1,3}\$?\d+(?::\$?[A-Za-z]{1,3}\$?\d+)?"   # A1 / A1:F20
    r"|\$?[A-Za-z]{1,3}:\$?[A-Za-z]{1,3}"                  # A:F
    r"|\$?\d+:\$?\d+"                                      # 1:20
    r")"
)


def split_selection_ref(raw) -> tuple[str, str]:
    """把「选定区域」拆成 `(工作表名, A1 地址)`；没有表名前缀时工作表名为 `""`。

    支持名称框/文件里最常见的写法：`A1:F20`、`Sheet1!A1:F20`、`'我的 表'!A1:F20`、
    `'[Book1.xlsx]Sheet1'!A1:F20`、`A1:B2,D5:E9`。表名里的 `''` 是 Excel 的转义写法
    （真名含一个单引号）；`[...]` 前缀是「工作簿名」，不是表名，剥掉。
    地址原样返回（含 `$`），是否合法由 `is_selection_address` 判。
    """
    text = str(raw or "").strip()
    if not text:
        return "", ""
    sheet, sep, addr = text.rpartition("!")
    if not sep:
        return "", text
    sheet = sheet.strip()
    if len(sheet) >= 2 and sheet.startswith("'") and sheet.endswith("'"):
        sheet = sheet[1:-1].replace("''", "'")
    if sheet.startswith("[") and "]" in sheet:
        sheet = sheet.split("]", 1)[1]
    return sheet.strip(), addr.strip()


def is_selection_address(raw) -> bool:
    """`raw` 是否是合法的「选定区域」写法（可带表名前缀、可多段）。空串 ⇒ False。"""
    _sheet, addr = split_selection_ref(raw)
    if not addr:
        return False
    parts = [p.strip() for p in addr.split(",")]
    return bool(parts) and all(p and _ADDRESS_PART_RE.fullmatch(p) for p in parts)


def _as_selection(value) -> str:
    """选定区域地址归一化：去空白、规整逗号/感叹号两侧空格、限长；**不校验合法性**。

    不合法（或为空）时保留原样，让引擎在真正写 `PrintArea` 时记 warning + 该项未生效 ——
    归一化阶段把值悄悄丢掉，用户只会看到"设了没反应"，这是本项目明令禁止的。
    """
    if value is None:
        return ""
    if isinstance(value, bool) or not isinstance(value, (str, int, float)):
        logger.warning(f"print_options[selection]={value!r} 不是地址字符串，按未设置处理")
        return ""
    text = str(value).strip()
    if not text:
        return ""
    text = re.sub(r"\s*,\s*", ",", text)
    text = re.sub(r"\s*!\s*", "!", text)
    if len(text) > 300:
        logger.warning(f"print_options[selection] 超长（{len(text)} 字符），截断到 300")
        text = text[:300].strip()
    return text


def normalize_print_options(print_options) -> dict | None:
    """把 `print_options` 归一化成一份可复现的字典；**None 原样返回 None**。

    返回 None 是唯一的"走旧路径"信号：调用方完全不碰 PageSetup，缓存 key 也不加选项后缀，
    因此 `None` 与旧版逐字节一致、旧缓存仍命中。非 dict 的误传（字符串/True…）打 warning
    后同样返回 None —— 宁可退回旧行为，也不猜用户想改什么。
    """
    if print_options is None:
        return None
    if not isinstance(print_options, dict):
        logger.warning(f"print_options 不是字典（{type(print_options).__name__}），按未传处理（不改版式）")
        return None
    raw = print_options
    known = set(DEFAULT_PRINT_OPTIONS)
    unknown = sorted(str(k) for k in raw if k not in known)
    if unknown:
        logger.debug(f"print_options 忽略未知键: {', '.join(unknown)}")
    norm = {
        "paper": _choice_name(raw.get("paper"), PAPER_SIZES, DEFAULT_PRINT_OPTIONS["paper"], "paper"),
        "orientation": _choice_name(raw.get("orientation"), ORIENTATIONS,
                                    DEFAULT_PRINT_OPTIONS["orientation"], "orientation"),
        "margin_top_cm": _as_cm(raw.get("margin_top_cm"), DEFAULT_PRINT_OPTIONS["margin_top_cm"], "margin_top_cm"),
        "margin_bottom_cm": _as_cm(raw.get("margin_bottom_cm"), DEFAULT_PRINT_OPTIONS["margin_bottom_cm"], "margin_bottom_cm"),
        "margin_left_cm": _as_cm(raw.get("margin_left_cm"), DEFAULT_PRINT_OPTIONS["margin_left_cm"], "margin_left_cm"),
        "margin_right_cm": _as_cm(raw.get("margin_right_cm"), DEFAULT_PRINT_OPTIONS["margin_right_cm"], "margin_right_cm"),
        "header_cm": _as_cm(raw.get("header_cm"), DEFAULT_PRINT_OPTIONS["header_cm"], "header_cm"),
        "footer_cm": _as_cm(raw.get("footer_cm"), DEFAULT_PRINT_OPTIONS["footer_cm"], "footer_cm"),
        "center_h": _as_bool(raw.get("center_h"), DEFAULT_PRINT_OPTIONS["center_h"], "center_h"),
        "center_v": _as_bool(raw.get("center_v"), DEFAULT_PRINT_OPTIONS["center_v"], "center_v"),
        "fit": _choice_name(raw.get("fit"), {k: k for k in FIT_MODES},
                            DEFAULT_PRINT_OPTIONS["fit"], "fit"),
        "scale": _as_scale(raw.get("scale")),
        "print_range": _choice_name(raw.get("print_range"), {k: k for k in PRINT_RANGES},
                                    DEFAULT_PRINT_OPTIONS["print_range"], "print_range"),
        "selection": _as_selection(raw.get("selection")),
        "worksheet": _as_sheet_name(raw.get("worksheet")),
    }
    if norm["print_range"] == "selection":
        if not norm["selection"]:
            logger.warning("print_options 打印范围选了「选定区域」但没给 selection 地址："
                           "本次按文件已有打印区域导出，该设置记为未生效")
        elif not is_selection_address(norm["selection"]):
            logger.warning(f"print_options[selection]={norm['selection']!r} 不是合法的 A1 区域"
                           "（例 A1:F20 / Sheet1!A1:F20 / A1:B2,D5:E9）：该项记为未生效")
    return norm


def options_signature(print_options) -> str:
    """选项签名的稳定短哈希（8 位十六进制）；None/空字典 ⇒ `""`（旧 key 形态）。

    `worksheet` / `selection` 为空时从签名里剔掉：这两个键是后加的，剔掉才能让"从没选过
    工作表/区域"的任务缓存 key 与旧版逐字符相同 —— 升级不该让存量 PDF 缓存全部作废重转。
    """
    if not print_options:
        return ""
    try:
        payload_options = print_options
        if isinstance(print_options, dict):
            payload_options = {k: v for k, v in print_options.items()
                               if not (k in ("worksheet", "selection") and not v)}
        payload = json.dumps(payload_options, sort_keys=True, ensure_ascii=False,
                             separators=(",", ":"))
    except (TypeError, ValueError):
        logger.warning("print_options 无法序列化，缓存 key 不加选项签名")
        return ""
    return hashlib.md5(payload.encode("utf-8")).hexdigest()[:8]


def describe_print_options(options: dict | None) -> str:
    """一行人话（日志用），例如 `A4 纵向 边距 上/下 1cm 左/右 1cm 所有列调整为一页`。"""
    if not options:
        return "（默认，不改版式）"
    orient = "纵向" if options.get("orientation") == "portrait" else "横向"
    fit = options.get("fit")
    if fit == "none":
        fit_text = f"缩放 {options.get('scale')}%"
    else:
        fit_text = {"sheet": "调整为 1 页宽×1 页高", "cols": "调整为 1 页宽",
                    "rows": "调整为 1 页高"}.get(str(fit), f"调整为 {fit}")
    range_text = {"active": "活动表", "workbook": "整个工作簿",
                  "ignore_area": "忽略打印区域（按已用区域）",
                  "selection": "选定区域"}.get(str(options.get("print_range")),
                                               str(options.get("print_range")))
    if options.get("print_range") == "selection" and options.get("selection"):
        range_text = f"{range_text} {options.get('selection')}"
    sheet_text = ""
    if options.get("worksheet"):
        sheet_text = f"，工作表「{options.get('worksheet')}」"
    return (
        f"{options.get('paper')} {orient}，边距 上/下 {options.get('margin_top_cm')!s}/"
        f"{options.get('margin_bottom_cm')!s}cm 左/右 {options.get('margin_left_cm')!s}/"
        f"{options.get('margin_right_cm')!s}cm，页眉/页脚 {options.get('header_cm')!s}/"
        f"{options.get('footer_cm')!s}cm，{fit_text}，打印范围={range_text}"
        f"{sheet_text}"
    )


# ============================================================
# 文件「默认选定区域」地址（GUI 地址框预填用；只解 zip，不启动 Office）
# ============================================================

# 用户 2026-11-07 需求：打印范围切到「选定区域」时，地址框不能是空白 —— 要显示这个表格文件
# 默认的区域，让人能直接按它打、也能在它上面改。和 `list_worksheet_names` 同一个理由：面板
# 要即时响应，绝不能为了一次预填去起 Excel/WPS 实例（几秒起，还会抢用户的文档）。
#
# 读法（按可信度排序，逐级回退）：
#   ① 文件自带的打印区域 definedName `_xlnm.Print_Area`（按 localSheetId 对上目标表）——
#      这是文件作者亲手划定的「要打印的那块」，最接近"文档默认的选定区域"；
#   ② 工作表 XML 的 `<dimension ref="A1:F20">`——Excel/WPS 保存时都会写，即「已用区域」；
#   ③ sheetViews 里最后保存的选区 `<selection sqref="A1:F20">`（前两级都读不出时兜底）。
# 三条都只读文件、不改文件；读不出（.xls 老格式 / 加密 / 残缺包 / 空表）返回 ""，面板保持
# 空白 —— **引擎口径一点没变**：地址为空就不写 PrintArea、记为未生效、绝不拿 UsedRange 顶替。
# 本函数只负责把建议值显示出来，是否真的写进 PageSetup 仍由 print_options["selection"] 决定。
_DEFAULT_AREA_CACHE: dict = {}
_DEFAULT_AREA_LOCK = threading.Lock()
_DEFAULT_AREA_CACHE_MAX = 64
_SHEET_XML_MAX_BYTES = 16 * 1024 * 1024   # 单张工作表 XML 正常几十~几百 KB；超限当异常文件


def _read_package_xml(zf: "zipfile.ZipFile", name: str, max_bytes: int):
    """读包内一个 XML 部件 → 根节点；不存在/过大/解析失败 ⇒ None（记 debug，不抛）。"""
    try:
        info = zf.getinfo(name)
    except KeyError:
        return None
    if info.file_size > max_bytes:
        logger.debug(f"读默认区域：{name} 过大（{info.file_size} 字节），跳过")
        return None
    try:
        return ElementTree.fromstring(zf.read(name))
    except (ElementTree.ParseError, OSError, RuntimeError) as e:
        logger.debug(f"读默认区域：解析 {name} 失败: {e}")
        return None


def _local_tag(el) -> str:
    """元素/属性的本地名（去掉 `{namespace}` 前缀）。"""
    tag = getattr(el, "tag", "")
    return tag.rsplit("}", 1)[-1] if isinstance(tag, str) else ""


def _split_area_list(text) -> "list[str]":
    """按**引号感知**的逗号拆多块区域：`'a,b'!A1:B2,C3:D4` → ["'a,b'!A1:B2", "C3:D4"]。"""
    parts: "list[str]" = []
    buf: "list[str]" = []
    quoted = False
    for ch in str(text or ""):
        if ch == "'":
            quoted = not quoted
            buf.append(ch)
        elif ch == "," and not quoted:
            parts.append("".join(buf))
            buf = []
        else:
            buf.append(ch)
    parts.append("".join(buf))
    return [p.strip() for p in parts if p.strip()]


def _clean_area_text(raw) -> str:
    """Excel 写法的区域 → 输入框里的写法（`$A$1:$F$20` → `A1:F20`）；取不出合法地址 ⇒ ""。

    绝对引用符号 `$` 在「打印区域」语境里没有意义，去掉更好读也更好改；多块区域用逗号连。
    """
    addrs: "list[str]" = []
    for part in _split_area_list(raw):
        _sheet, addr = split_selection_ref(part)
        addr = str(addr or "").replace("$", "").strip()
        if addr:
            addrs.append(addr)
    text = ",".join(addrs)
    return text if is_selection_address(text) else ""


def _workbook_sheet_index(zf: "zipfile.ZipFile", wb) -> "list[tuple[str, str]]":
    """workbook.xml（+ 它的 rels）→ [(工作表名, 包内 XML 路径)]，顺序与 Excel 标签一致。"""
    rels: "dict[str, str]" = {}
    rel_root = _read_package_xml(zf, "xl/_rels/workbook.xml.rels", _WORKBOOK_XML_MAX_BYTES)
    if rel_root is not None:
        for el in rel_root.iter():
            if _local_tag(el) != "Relationship":
                continue
            rid = str(el.get("Id") or "")
            target = str(el.get("Target") or "")
            if not rid or not target:
                continue
            path = target if target.startswith("/") else "/xl/" + target
            rels[rid] = posixpath.normpath(path).lstrip("/")
    sheets: "list[tuple[str, str]]" = []
    for el in wb.iter():
        if _local_tag(el) != "sheet":
            continue
        name = str(el.get("name") or "")
        rid = ""
        for key, value in el.attrib.items():
            if str(key).rsplit("}", 1)[-1] == "id":      # r:id（relationships 命名空间）
                rid = str(value or "")
                break
        sheets.append((name, rels.get(rid, "")))
    return sheets


def _active_sheet_index(wb) -> int:
    """文件上次保存的活动工作表下标（workbookView/@activeTab）；读不出 ⇒ 0。"""
    for el in wb.iter():
        if _local_tag(el) == "workbookView":
            try:
                return max(0, int(el.get("activeTab") or 0))
            except (TypeError, ValueError):
                return 0
    return 0


def _print_area_by_sheet(wb) -> "tuple[dict[int, str], str]":
    """workbook.xml 里的打印区域定义 → ({工作表下标: 区域原文}, 工作簿级区域原文)。"""
    per_sheet: "dict[int, str]" = {}
    workbook_wide = ""
    for el in wb.iter():
        if _local_tag(el) != "definedName":
            continue
        name = str(el.get("name") or "").strip()
        if not name.lower().replace("_xlnm.", "").endswith("print_area"):
            continue
        value = "".join(el.itertext()).strip()
        if not value:
            continue
        scope = el.get("localSheetId")
        try:
            idx = int(scope) if scope not in (None, "") else -1
        except (TypeError, ValueError):
            idx = -1
        if idx < 0:
            workbook_wide = workbook_wide or value
        else:
            per_sheet.setdefault(idx, value)     # 同表多条定义时取第一条（Excel 也只用一条）
    return per_sheet, workbook_wide


def _print_area_text(value, target_name: str) -> str:
    """打印区域原文 → 输入框写法；区域写的是**别的表**（跨表定义）就宁可不填。"""
    kept: "list[str]" = []
    for part in _split_area_list(value):
        sheet, addr = split_selection_ref(part)
        if sheet and target_name and sheet.strip().casefold() != target_name.strip().casefold():
            logger.debug(f"读默认区域：打印区域写在别的表上（{sheet!r}），忽略")
            return ""
        clean = _clean_area_text(addr)
        if not clean:
            return ""
        kept.append(clean)
    return ",".join(kept)


def _sheet_default_area(zf: "zipfile.ZipFile", sheet_path: str) -> str:
    """工作表 XML 里的「已用区域」(dimension) 或最后保存的选区 (selection/@sqref)。"""
    if not sheet_path:
        return ""
    root = _read_package_xml(zf, sheet_path, _SHEET_XML_MAX_BYTES)
    if root is None:
        return ""
    dim = ""
    for el in root.iter():
        if _local_tag(el) == "dimension":
            dim = _clean_area_text(el.get("ref"))
            if dim:                     # dimension 在 XML 最前面，命中就不必再扫
                return dim
    for el in root.iter():
        if _local_tag(el) == "selection":
            sqref = _clean_area_text(str(el.get("sqref") or "").replace(" ", ","))
            if sqref:
                return sqref
    return ""


def _resolve_default_area(zf: "zipfile.ZipFile", wb, worksheet: str) -> str:
    """打印区域 → 已用区域 → 保存的选区；目标表取 worksheet，找不到就跟活动表。"""
    sheets = _workbook_sheet_index(zf, wb)
    if not sheets:
        return ""
    names = [name for name, _path in sheets]
    wanted = str(worksheet or "").strip()
    target = -1
    if wanted:
        for i, name in enumerate(names):
            if name == wanted:
                target = i
                break
    if target < 0:                       # 没指定 / 表名对不上（改名、删表）⇒ 跟活动表
        target = _active_sheet_index(wb)
    target = max(0, min(target, len(sheets) - 1))
    per_sheet, workbook_wide = _print_area_by_sheet(wb)
    area = _print_area_text(per_sheet.get(target) or workbook_wide, names[target])
    if area:
        return area
    return _sheet_default_area(zf, sheets[target][1])


def default_selection_area(file_path: str, worksheet: str = "") -> str:
    """这个表格文件「默认的选定区域」地址（A1 写法，如 `A1:F20`）；读不出 ⇒ ""。

    给 GUI 的「选定区域」输入框预填用（2026-11-07 用户要求：切到该档不许还空着）。只解 zip、
    不启动任何 Office 实例，毫秒级；结果按 (路径, mtime, 大小, 表名) 缓存 64 条，同一份文件
    反复切换打印范围不会重复解析。`.xls` 老格式不是 zip ⇒ 返回 ""（填不了，但引擎照旧能用
    用户手填的地址）。

    优先级：文件自带打印区域 → 工作表已用区域(dimension) → 上次保存的选区(sqref) → ""。
    返回值可能与文件的**实际分页**不完全一致（打印区域只是声明，单元格里可以有内容在区域外），
    所以它只是预填值：用户看一眼就能改成想要的范围，引擎也只在 selection 键非空时才写
    PageSetup.PrintArea。
    """
    path = str(file_path or "")
    if not path or not is_xlsx(path) or not os.path.isfile(path):
        return ""
    try:
        stat = os.stat(path)
        key = (os.path.abspath(path), int(getattr(stat, "st_mtime_ns", 0)),
               int(stat.st_size), str(worksheet or ""))
    except OSError as e:
        logger.debug(f"读默认区域：取文件信息失败 {path}: {e}")
        return ""
    with _DEFAULT_AREA_LOCK:
        if key in _DEFAULT_AREA_CACHE:
            return _DEFAULT_AREA_CACHE[key]
    value = ""
    try:
        with zipfile.ZipFile(path) as zf:
            wb = _read_package_xml(zf, "xl/workbook.xml", _WORKBOOK_XML_MAX_BYTES)
            if wb is not None:
                value = _resolve_default_area(zf, wb, worksheet)
    except (OSError, zipfile.BadZipFile) as e:
        logger.debug(f"读默认区域失败（{os.path.basename(path)}）: {e}")
    except Exception as e:                                     # noqa: BLE001
        logger.debug(f"读默认区域异常（{os.path.basename(path)}）: {e}")
    with _DEFAULT_AREA_LOCK:
        if len(_DEFAULT_AREA_CACHE) >= _DEFAULT_AREA_CACHE_MAX:
            _DEFAULT_AREA_CACHE.clear()   # 与工作表名缓存同口径：条目极少，整批丢更划算
        _DEFAULT_AREA_CACHE[key] = value
    return value


# ============================================================
# PDF 缓存 key（含引擎身份 + 页面设置签名）
# ============================================================

def cache_key(source_md5: str, image_orientation: str = "", engine: str = "",
              print_options=None) -> str:
    """表格文件的 PDF 缓存 key：`{md5}[_方向]_x{引擎}[_o{选项签名}]`。

    方向后缀规则与 `cloud_client.pdf_cache_key` **同一真相**（延迟 import，取不到时按
    同一条规则本地实现）；引擎后缀用表格专用的 `_x…`，不与 docx 的 `_e…` 混用，
    也就不会被 `_purge_stale_engine_entries`（只清非 docx 的 `_eword/_ewps`）误删。

    `print_options` 非 None 时追加 `_o{签名}`：改页边距/缩放/打印区域必须换一份缓存，
    否则会命中按旧版式导出的 PDF。传 None 时 key 与旧版**逐字符相同**，存量缓存照常命中。
    """
    md5 = str(source_md5 or "")
    if not md5:
        return ""
    try:
        from cloud_client import pdf_cache_key  # noqa: PLC0415
        base = pdf_cache_key(md5, image_orientation)
    except Exception:  # noqa: BLE001
        base = md5
        if image_orientation in ("landscape", "portrait"):
            base = f"{base}_{image_orientation}"
    tag = CACHE_TAGS.get(str(engine or ""), "")
    if tag:
        base = f"{base}_x{tag}"
    sig = options_signature(normalize_print_options(print_options))
    return f"{base}_o{sig}" if sig else base


def find_cached_pdf(source_md5: str, image_orientation: str = "",
                    cache_dir: str = "", print_options=None) -> str | None:
    """按引擎优先级找一份**当前仍可用引擎**产出的缓存 PDF；没有则 None。

    只探测可用引擎：Excel 卸载后 `_xexcel` 的旧产物不能再用（版式与现有引擎不一致），
    直接跳过并让上层重新转换。文件头必须是 %PDF（半截/损坏的缓存视为未命中）。
    `print_options` 参与 key：带选项时只命中"同一套选项"导出的那份，不会拿到旧版式。
    """
    if not source_md5:
        return None
    cdir = cache_dir
    if not cdir:
        try:
            import paths as _paths  # noqa: PLC0415
            cdir = _paths.pdf_cache_dir()
        except Exception:  # noqa: BLE001
            return None
    for eng in live_engines():
        path = os.path.join(cdir, cache_key(source_md5, image_orientation, eng, print_options) + ".pdf")

        if not os.path.isfile(path):
            continue
        try:
            with open(path, "rb") as f:
                if not f.read(5).startswith(b"%PDF"):
                    logger.warning(f"表格缓存损坏（非 PDF 头），忽略: {path}")
                    continue
        except OSError:
            continue
        return path
    return None


def upsert_cache_index(cache_dir: str, key: str, meta: dict) -> None:
    """把一条索引写进 `pdf_cache/index.json`（共享锁 + 原子写，见 pdf_cache_index）。

    为什么必须写：`retention.sweep_pdf_cache` 会把"磁盘上有、索引里没有"的 .pdf 当孤儿删掉。
    按引擎身份命名的缓存文件如果不在索引里，下次启动就被清空 ⇒ 每单都重转（Excel 一单 2 秒）。
    2026-12-28 审查 G2：与 CloudClient 的读写共用同一把目录锁，不再用同名 `index.json.tmp`。
    """
    if not cache_dir or not key:
        return
    try:
        import pdf_cache_index as _pci  # noqa: PLC0415
        _pci.upsert(cache_dir, key, meta)
    except Exception as e:  # noqa: BLE001
        logger.warning(f"写入 pdf_cache 索引失败: {e}")

# ============================================================
# 文件预检（密码保护 / 损坏 / 受保护视图）
# ============================================================

def _strip_motw(path: str) -> bool:
    """删掉临时副本上的「来自 Internet」标记（Zone.Identifier ADS）。

    云端/下载来的表格带 MOTW ⇒ Excel 会把它放进**受保护视图**打开，COM 侧看不到文档
    （`Workbooks.Open` 拿不到可导出的 Workbook，或导出空文件）。我们操作的永远是自己的
    临时副本，剥掉标记不改变任何内容，只是不让 Excel 把我们的副本关进沙箱。
    """
    if os.name != "nt":
        return False
    try:
        ok = bool(ctypes.windll.kernel32.DeleteFileW(f"{path}:Zone.Identifier"))
        if ok:
            logger.info("已清除临时副本的「来自 Internet」标记（避免受保护视图）")
        return ok
    except Exception as e:  # noqa: BLE001
        logger.debug(f"清除 Zone.Identifier 失败（可忽略）: {e}")
        return False


def _read_head(path: str, size: int = 65536) -> bytes:
    try:
        with open(path, "rb") as f:
            return f.read(size)
    except OSError:
        return b""


def validate_xlsx(file_path: str) -> None:
    """转换前预检：**明确**的失败信息，而不是让 Excel 弹一个看不见的对话框挂死。

    覆盖三种真实情况：
      · 密码保护（Excel「用密码进行加密」）→ OOXML 被包成 OLE 复合文档，内含
        `EncryptedPackage` 流；COM 打开会索要密码，而 DisplayAlerts=False 下没人能输密码；
      · 文件损坏 / 根本不是表格 → xlsx 的 zip 结构或 `xl/workbook.xml` 不成立；
      · 0 字节空文件（下载半途、U 盘拔出）。
    """
    name = os.path.basename(file_path)
    try:
        size = os.path.getsize(file_path)
    except OSError as e:
        raise XlsxExportError(f"表格文件读不到：{name}（{e}）") from e
    if size == 0:
        raise XlsxExportError(f"表格文件是空的（0 字节），无法打印：{name}")

    head = _read_head(file_path)
    if b"EncryptedPackage" in head or "EncryptedPackage".encode("utf-16-le") in head:
        raise XlsxExportError(
            f"表格文件已加密（密码保护），无法打印：{name}\n"
            "请用 Excel 打开 → 文件 → 信息 → 保护工作簿 → 用密码进行加密 → 清空密码并保存后重试。")

    if head[:2] == b"PK":   # OOXML（xlsx）
        try:
            with zipfile.ZipFile(file_path) as zf:
                names = set(zf.namelist())
        except zipfile.BadZipFile as e:
            raise XlsxExportError(
                f"表格文件已损坏（zip 结构无法解析），请用 Excel 另存为新文件后重试：{name}（{e}）") from e
        except OSError as e:
            raise XlsxExportError(f"表格文件读不到：{name}（{e}）") from e
        if "xl/workbook.xml" not in names:
            raise XlsxExportError(
                f"这不是有效的 xlsx 工作簿（缺 xl/workbook.xml），可能是改了后缀的文件：{name}")
        return

    if head[:8] == b"\xd0\xcf\x11\xe0\xa1\xb1\x1a\xe1":   # OLE 复合文档
        # .xls 老格式正常就该是 OLE；.xlsx 却是 OLE ⇒ 多半是"改了后缀的 xls"或加密包
        # （加密包上面已按 EncryptedPackage 拦掉）。交给 Excel 自己判断即可。
        return

    raise XlsxExportError(
        f"这不是有效的表格文件（既不是 xlsx 的 zip 结构，也不是 xls 的 OLE 结构）：{name}")


# ============================================================
# COM：实例 / 硬化 / 导出
# ============================================================

def _attach_existing(prog_id: str):
    """附着用户**已经打开**的实例（只在 HN_XLSX_REUSE_EXCEL=1 时用）。失败返回 None。"""
    try:
        import win32com.client  # noqa: PLC0415
        return win32com.client.GetActiveObject(prog_id)
    except Exception as e:  # noqa: BLE001
        logger.info(f"没有可复用的已开实例（{prog_id}）: {e}")
        return None


def _reuse_existing_enabled() -> bool:
    return (os.environ.get(_REUSE_ENV) or "").strip().lower() in ("1", "true", "yes", "on")


def _pid_of_app(app) -> int:
    """拿 Excel/WPS 实例自己的进程号（`app.Hwnd` 在 Visible=False 时仍然有效）。

    拿不到就返回 0 —— 收尾逻辑会退化成"只 Quit，不确认"，绝不猜一个 PID 去 kill。
    """
    try:
        import win32process  # noqa: PLC0415
        hwnd = int(app.Hwnd)
        if not hwnd:
            return 0
        _tid, pid = win32process.GetWindowThreadProcessId(hwnd)
        return int(pid)
    except Exception as e:  # noqa: BLE001
        logger.debug(f"取 COM 实例 PID 失败（不影响导出）: {e}")
        return 0


def _pid_image_name(pid: int) -> str:
    """进程映像文件名（小写，如 `excel.exe`）；取不到返回 ""。

    强制收尾前的最后一道保险：PID 会被系统复用，只有"还活着 + 进程名仍是 Excel/WPS"
    才能认定那是我们启动的那个实例。
    """
    if pid <= 0:
        return ""
    _PROCESS_QUERY_LIMITED_INFORMATION = 0x1000
    try:
        kernel32 = ctypes.windll.kernel32
        handle = kernel32.OpenProcess(_PROCESS_QUERY_LIMITED_INFORMATION, False, int(pid))
        if not handle:
            return ""
        try:
            buf = ctypes.create_unicode_buffer(1024)
            size = ctypes.c_ulong(len(buf))
            if not kernel32.QueryFullProcessImageNameW(handle, 0, buf, ctypes.byref(size)):
                return ""
            return os.path.basename(buf.value).lower()
        finally:
            kernel32.CloseHandle(handle)
    except Exception:  # noqa: BLE001
        return ""


def _pid_alive(pid: int) -> bool:
    """进程是否还在（不依赖 psutil；进程不存在/无权访问都按"已退出"处理）。"""
    if pid <= 0:
        return False
    _PROCESS_QUERY_LIMITED_INFORMATION = 0x1000
    _STILL_ACTIVE = 259
    try:
        kernel32 = ctypes.windll.kernel32
        handle = kernel32.OpenProcess(_PROCESS_QUERY_LIMITED_INFORMATION, False, int(pid))
        if not handle:
            return False
        try:
            code = ctypes.c_ulong()
            if not kernel32.GetExitCodeProcess(handle, ctypes.byref(code)):
                return False
            return code.value == _STILL_ACTIVE
        finally:
            kernel32.CloseHandle(handle)
    except Exception:  # noqa: BLE001
        return False


def _terminate_pid(pid: int) -> bool:
    """强制结束**我们确认是自己启动的**那个进程（只在 Quit 后仍存活时用）。"""
    if pid <= 0:
        return False
    _PROCESS_TERMINATE = 0x0001
    try:
        kernel32 = ctypes.windll.kernel32
        handle = kernel32.OpenProcess(_PROCESS_TERMINATE, False, int(pid))
        if not handle:
            return False
        try:
            return bool(kernel32.TerminateProcess(handle, 1))
        finally:
            kernel32.CloseHandle(handle)
    except Exception:  # noqa: BLE001
        return False


def _wait_pid_exit(pid: int, timeout: float = _EXIT_WAIT_S) -> bool:
    """等进程退出：Excel 的 Quit 是异步的（实测要 1~3s），不做这步就会误判"残留"。"""
    if pid <= 0:
        return True
    deadline = time.time() + max(0.0, timeout)
    while time.time() < deadline:
        if not _pid_alive(pid):
            return True
        time.sleep(0.2)
    return not _pid_alive(pid)


def _dispatch_app(engine: str) -> tuple[object, bool]:
    """取一个 COM Application 实例，返回 `(app, owned)`。

    `owned=True` 才允许 Quit。默认恒用 converter 的 `_dispatch_ex`（DispatchEx **私有**
    进程）：2026-10-24 的事故就是 `Dispatch` 附着了用户正在编辑的 Word、随后 Quit 把它关掉。
    复用已开实例必须显式开 `HN_XLSX_REUSE_EXCEL=1`，那时 owned=False ⇒ 我们**永不 Quit**，
    也绝不 Close 用户的其它工作簿。
    """
    prog_id = _PROGIDS[engine]
    if _reuse_existing_enabled():
        app = _attach_existing(prog_id)
        if app is not None:
            logger.info(f"表格引擎: 复用用户已打开的 {prog_id}（owned=False，绝不 Quit）")
            return app, False
    import converter  # noqa: PLC0415
    return converter._dispatch_ex(prog_id), True


def _harden_excel(app, label: str) -> dict[str, bool]:
    """打开工作簿**之前**收紧实例：不弹窗、不执行宏、不更新外链、不重算导致卡顿。

    逐项 try + 日志（属性在某个 Excel/WPS 版本上不存在时不谎报成功）。取值口径与
    `converter._harden_office_com_app` 一致，另加 Excel 专有的 EnableEvents / Interactive /
    AskToUpdateLinks：
      · EnableEvents=False —— 工作簿里的 Workbook_Open 类事件不再回调（VBA 已在
        AutomationSecurity=3 下被禁用，这里再堵一层 COM 事件）；
      · Interactive=False —— 不允许任何用户交互（模态框直接失败而不是挂住）；
      · AskToUpdateLinks=False —— 打开时不问"是否更新链接"（外链不出网）。
    """
    applied: dict[str, bool] = {}
    settings = (
        ("Visible=False", "Visible", False),
        ("DisplayAlerts=False", "DisplayAlerts", False),
        ("EnableEvents=False", "EnableEvents", False),
        ("Interactive=False", "Interactive", False),
        ("AskToUpdateLinks=False", "AskToUpdateLinks", False),
        ("AutomationSecurity=3", "AutomationSecurity", 3),   # 3 = 禁用所有宏，不提示
    )
    for name, attr, value in settings:
        try:
            setattr(app, attr, value)
            applied[name] = True
        except Exception as e:  # noqa: BLE001
            applied[name] = False
            logger.warning(f"{label}: {name} 未生效（该版本 COM 无此属性）: {e}")
    if all(applied.values()):
        logger.info(f"{label} COM 安全设置已生效: {', '.join(applied)}")
    else:
        logger.info(f"{label} COM 安全设置（部分属性该版本不支持）: "
                    + ", ".join(f"{k}={'✓' if v else '✗'}" for k, v in applied.items()))
    return applied


_USER_APP_ATTRS = ("Visible", "DisplayAlerts", "EnableEvents", "Interactive",
                   "AskToUpdateLinks", "AutomationSecurity")


def _snapshot_user_app(app) -> dict:
    """复用用户已开的 Excel/WPS（owned=False）前快照会被 `_harden_excel` 改掉的全局属性。"""
    state = {}
    for attr in _USER_APP_ATTRS:
        try:
            state[attr] = getattr(app, attr)
        except Exception:  # noqa: BLE001 —— 版本不支持该属性
            pass
    return state


def _restore_user_app(app, state: dict, label: str) -> None:
    """恢复用户实例的窗口/交互状态（2026-12-28 审查 G3：复用开关曾把用户 Excel 改坏不还原）。"""
    for attr, value in (state or {}).items():
        try:
            setattr(app, attr, value)
        except Exception as e:  # noqa: BLE001
            logger.warning(f"{label}: 恢复用户实例属性 {attr} 失败: {e}")


def _open_workbook(app, abs_src: str):
    """以只读方式打开工作簿（绝不修改源文件；不让 Excel 索要密码/弹只读建议）。"""
    wb = None
    try:
        wb = app.Workbooks.Open(
            abs_src,
            UpdateLinks=0,               # 0 = 不更新任何外部链接（打开动作本身不出网）
            ReadOnly=True,               # 只读：源文件一个字节都不会被改
            IgnoreReadOnlyRecommended=True,
            Notify=False,                # 已被占用时不要"等对方释放"的通知（会挂住）
            Password="",                 # 空密码：加密文件立刻失败，而不是弹密码框
        )
    except TypeError:
        # 某些 WPS 版本的 Workbooks.Open 不接受这些关键字 ⇒ 退回最小参数集，
        # 只保留「不更新链接 + 只读」这两条硬要求。
        wb = app.Workbooks.Open(abs_src, 0, True)
    return wb


def _export_worksheet_pdf(ws, abs_out: str) -> None:
    """把**一个工作表**导出成 PDF（Excel 打印对话框默认范围「打印活动工作表」）。

    `Excel.Worksheet.ExportAsFixedFormat(Type, Filename, Quality, IncludeDocProperties,
    IgnorePrintAreas, From, To, OpenAfterPublish, FixedFormatExtClassPtr)`：
      · Type=0        = xlTypePDF
      · Quality=0     = 标准质量（不降分辨率）
      · IgnorePrintAreas=False —— **尊重用户在 Excel 里设的打印区域**（这是"复现 Excel
        打印结果"的一部分，代码不得覆盖）
      · OpenAfterPublish=False —— 不要弹 PDF 阅读器
      · From/To 不传 —— 不擅自把"全部页"改成某个区间，页范围由用户的页面设置决定
    """
    try:
        ws.ExportAsFixedFormat(
            Type=0, Filename=abs_out, Quality=0,
            IncludeDocProperties=True, IgnorePrintAreas=False, OpenAfterPublish=False)
    except TypeError:
        # 老 WPS 不认关键字参数：位置参数顺序同上（From/To 省略）
        ws.ExportAsFixedFormat(0, abs_out, 0, True, False)


def _export_workbook_pdf(wb, abs_out: str) -> None:
    """把**整个工作簿**导出成 PDF（只有 `print_options["print_range"]=="workbook"` 走这里）。

    导出参数与 `_export_worksheet_pdf` 完全一致（Type=0 / Quality=0 /
    IgnorePrintAreas=False 尊重各表自己的打印区域 / OpenAfterPublish=False），只是对象从
    Worksheet 换成 Workbook —— 顺序是 Excel 打印对话框的「打印整个工作簿」。
    """
    try:
        wb.ExportAsFixedFormat(
            Type=0, Filename=abs_out, Quality=0,
            IncludeDocProperties=True, IgnorePrintAreas=False, OpenAfterPublish=False)
    except TypeError:
        # 老 WPS 不认关键字参数：位置参数顺序同上（From/To 省略）
        wb.ExportAsFixedFormat(0, abs_out, 0, True, False)
    except AttributeError as e:
        # 有些 WPS 版本只有 Worksheet.ExportAsFixedFormat，没有 Workbook 级：别让用户看到
        # 一句没头没脑的 AttributeError —— 明说"整本导出不支持"以及怎么绕。
        raise XlsxExportError(
            "该引擎的 Workbook 不支持整本导出（ExportAsFixedFormat）："
            "请把打印范围改成「活动工作表」，或换 Excel 重试"
            f"（原始错误: {e}）") from e


def _apply_print_options_on_sheet(ws, options: dict, label: str = "") -> dict[str, bool]:
    """把一套归一化选项写进**一个**工作表的 `PageSetup`；返回 `{属性名: 是否生效}`。

    每项单独 try/except：Excel 与 WPS 的 PageSetup 覆盖面不同（WPS 缺 FitToPages* 的某些
    组合、PrintArea 赋值偶发不支持），一项失败不能让整次导出失败，但必须逐项记账 + 打日志，
    绝不允许「设了却没生效」无声通过。
    """
    applied: dict[str, bool] = {}
    try:
        ps = ws.PageSetup
    except Exception as e:  # noqa: BLE001
        logger.warning(f"{label}: 取不到 PageSetup，本轮页面设置整体未生效: {e}")
        return {"PageSetup": False}
    if ps is None:
        logger.warning(f"{label}: PageSetup 为空，本轮页面设置整体未生效")
        return {"PageSetup": False}

    def put(name: str, value) -> None:
        try:
            setattr(ps, name, value)
            applied[name] = True
        except Exception as e:  # noqa: BLE001
            applied[name] = False
            logger.warning(f"{label}: PageSetup.{name} 设置未生效（该引擎/版本不支持）: {e}")

    # 纸张 / 方向
    put("PaperSize", PAPER_SIZES[options["paper"]])
    put("Orientation", ORIENTATIONS[options["orientation"]])

    # 页边距：cm → pt（Excel 的 PageSetup.*Margin 单位是磅）
    put("TopMargin", round(options["margin_top_cm"] * CM_TO_PT, 4))
    put("BottomMargin", round(options["margin_bottom_cm"] * CM_TO_PT, 4))
    put("LeftMargin", round(options["margin_left_cm"] * CM_TO_PT, 4))
    put("RightMargin", round(options["margin_right_cm"] * CM_TO_PT, 4))
    put("HeaderMargin", round(options["header_cm"] * CM_TO_PT, 4))
    put("FooterMargin", round(options["footer_cm"] * CM_TO_PT, 4))

    # 居中
    put("CenterHorizontally", bool(options["center_h"]))
    put("CenterVertically", bool(options["center_v"]))

    # 缩放：fit="none" ⇒ 固定百分比；其余 ⇒ FitToPages*（Zoom=False 即"自动缩放"）。
    # 先关 FitToPages* 再设 Zoom，反过来在某些版本会被忽略。
    fit = options["fit"]
    if fit == "none":
        put("FitToPagesWide", False)
        put("FitToPagesTall", False)
        put("Zoom", int(options["scale"]))
    else:
        put("Zoom", False)
        put("FitToPagesWide", 1 if fit in ("sheet", "cols") else False)
        put("FitToPagesTall", 1 if fit in ("sheet", "rows") else False)

    # 打印区域：active/workbook 保持文件里已有的（尊重用户设置）；ignore_area 清空；
    # selection 写调用方给出的 A1 地址（地址为空/非法时**不写**，记本次未生效 ——
    # 绝不拿 UsedRange 顶替、也不清掉文件自带的打印区域）。
    print_range = options["print_range"]
    if print_range == "ignore_area":
        put("PrintArea", "")
    elif print_range == "selection":
        _sel_sheet, area = split_selection_ref(options.get("selection"))
        if not options.get("selection"):
            applied["PrintArea"] = False
            logger.warning(f"{label}: 打印范围选了「选定区域」，但没有区域地址，未写 PrintArea"
                           "（仍按文件已有的打印区域导出）")
        elif not is_selection_address(options.get("selection")):
            applied["PrintArea"] = False
            logger.warning(f"{label}: 选定区域 {options.get('selection')!r} 不是合法的 A1 区域，"
                           "未写 PrintArea（仍按文件已有的打印区域导出）")
        else:
            put("PrintArea", area)
    return applied


def _find_worksheet(wb, name: str):
    """按表名在已打开的工作簿里找 Worksheet 对象；找不到/名字为空 → None。

    先试 `Worksheets(name)` 的按名索引（COM 原生、支持「2024」「1-2月」这类名字），
    再退回遍历 `Name` 比较（个别引擎的按名索引对空格/引号会抛错；Excel 表名本身不区分
    大小写，所以比较时忽略大小写）。
    """
    key = str(name or "").strip()
    if not key:
        return None
    for coll_attr in ("Worksheets", "Sheets"):
        try:
            coll = getattr(wb, coll_attr)
        except Exception:  # noqa: BLE001
            continue
        try:
            return coll(key)
        except Exception:  # noqa: BLE001 —— 按名索引不到就退到遍历
            pass
        try:
            count = int(coll.Count)
        except Exception:  # noqa: BLE001
            count = 0
        for i in range(1, count + 1):
            try:
                obj = coll.Item(i) if hasattr(coll, "Item") else coll(i)
            except Exception:  # noqa: BLE001
                continue
            try:
                if str(obj.Name).strip().lower() == key.lower():
                    return obj
            except Exception:  # noqa: BLE001
                continue
    return None


def _select_worksheet(wb, name: str, label: str = ""):
    """选中要打印的工作表 → `(sheet, activated)`；没指定/找不到 → `(None, False)`。

    为什么要真的 `Activate()`：紧跟其后的 `_apply_print_options`（取 `wb.ActiveSheet`）与
    `_export_worksheet_pdf(ws)` 都以"当前活动表"为准，不切过去就会变成"按表 2 的版式导表 1"。
    切表还能让 `ExportResult.sheet` / 日志里的表名与用户选的一致。

    找不到这张表（文件改名/删表/配置被手改）：回退活动工作表 + 记 warning，**不能**静默。
    找到但引擎拒绝激活（隐藏表会抛 1004，只读状态偶尔也会）：仍然返回该表对象，调用方把
    版式与导出都直接落到它身上 —— Excel 允许对隐藏表 `ExportAsFixedFormat`，不需要它变成
    活动表。这条路上日志要明确"这一点是猜的"吗？不用：版式与导出目标同一张表，结果正确。
    """
    key = str(name or "").strip()
    if not key:
        return None, False
    ws = _find_worksheet(wb, key)
    if ws is None:
        logger.warning(f"{label}: 工作簿里没有名为「{key}」的工作表，回退活动工作表"
                       f"（文件可能改名/删表了，请在表格版式里重选）")
        return None, False
    try:
        ws.Activate()
        return ws, True
    except Exception as e:  # noqa: BLE001
        logger.warning(f"{label}: 无法激活工作表「{key}」（隐藏表或引擎限制），"
                       f"改为直接导出该表、版式也写到它身上: {e}")
        return ws, False


def _apply_print_options(wb, options: dict, label: str = "", target=None) -> dict[str, bool]:
    """在**临时副本**的工作簿上应用页面设置；返回逐项记账（多表时任一失败即 False）。

    写哪些表：`print_range=="workbook"` 时要导出全部工作表 ⇒ 全部写；否则只写参与导出的
    那张表 —— 有 `target`（用户在面板里选了工作表）就写它，没选就写活动工作表，与
    `_export_with_com` 的导出粒度同一真相。集合取不到 `Worksheets` 时退回 `Sheets`
    （老 WPS），再取不到就只写活动工作表。
    """
    sheets: list = []
    if options.get("print_range") == "workbook":
        coll = None
        try:
            coll = wb.Worksheets
        except Exception:  # noqa: BLE001
            try:
                coll = wb.Sheets
            except Exception as e:  # noqa: BLE001
                logger.warning(f"{label}: 取不到工作表集合，页面设置只作用于活动工作表: {e}")
        if coll is not None:
            try:
                count = int(coll.Count)
            except Exception:  # noqa: BLE001
                count = 0
            for i in range(1, count + 1):
                try:
                    sheets.append(coll.Item(i) if hasattr(coll, "Item") else coll(i))
                except Exception as e:  # noqa: BLE001
                    logger.warning(f"{label}: 取第 {i} 个工作表失败（跳过它的页面设置）: {e}")
    elif target is not None:
        sheets = [target]
    if not sheets:
        try:
            sheets = [wb.ActiveSheet]
        except Exception as e:  # noqa: BLE001
            logger.warning(f"{label}: 取不到活动工作表，页面设置未生效: {e}")
            return {"ActiveSheet": False}

    applied: dict[str, bool] = {}
    for ws in sheets:
        sheet_name = ""
        try:
            sheet_name = str(ws.Name)
        except Exception:  # noqa: BLE001
            sheet_name = ""
        one = _apply_print_options_on_sheet(ws, options, f"{label}「{sheet_name}」" if sheet_name else label)
        for k, ok in one.items():
            # 汇总时去掉工作表前缀：多表里任一表写失败即记 False（options_honored 据此为 False）
            applied[k] = applied.get(k, True) and ok
    return applied


def _export_with_com(engine: str, abs_src: str, abs_out: str,
                     print_options=None, from_cloud: bool | None = None) -> ExportResult:
    """用 Excel / WPS 的 COM 导出工作表（或整本）。失败抛异常（由调用方决定是否降级）。

    `print_options` 为 None 时**完全不碰 PageSetup**（与旧版逐字节一致的路径）；非 None 时
    只写进此时 COM 打开的临时副本（`export_to_pdf` 复制出来的那份），源文件不动。
    """
    if from_cloud is None:
        from_cloud = bool(_XLSX_FROM_CLOUD.get())
    import pythoncom  # noqa: PLC0415

    options = normalize_print_options(print_options)
    label = engine_label(engine)
    t0 = time.time()
    pythoncom.CoInitialize()   # P1 口径：与 converter 一致，finally 无条件配对反初始化
    app = None
    owned = False
    pid = 0
    wb = None
    user_state: dict = {}
    applied: dict[str, bool] = {}
    try:
        app, owned = _dispatch_app(engine)
        pid = _pid_of_app(app)
        if not owned:
            # 复用的用户实例：先把会被 _harden_excel 改掉的属性存起来，finally 无条件恢复
            user_state = _snapshot_user_app(app)
        applied = _harden_excel(app, label)
        # 2026-12 审计 M-3：云端内容遇到缺 AutomationSecurity=3 的老 WPS/Excel 必须 fail-closed
        # （由调用方降级到 LibreOffice），不能退化成只靠本机信任中心。
        if from_cloud and not applied.get("AutomationSecurity=3"):
            raise XlsxExportError(
                f"{label} 不支持 AutomationSecurity=3，拒绝打开云端表格（fail-closed）")

        if os.path.exists(abs_out):
            try:
                os.remove(abs_out)
            except OSError:
                pass

        wb = _open_workbook(app, abs_src)
        try:
            sheet_count = int(wb.Sheets.Count)
        except Exception:  # noqa: BLE001
            sheet_count = 0
        # WPS 引擎专属：强制整簿重算一次（2026-12-01）。现场依据：WPS 生成的表格在 Excel
        # 里被重算成 `#NAME?` 的根因是**公式缓存值来自 WPS**；用 WPS 自己导出时不重算，
        # 打印的就可能是缓存值（含 `_xlfn.` 私有函数）。CalculateFull 失败（含老版本没有
        # 该方法）绝不阻断导出 —— 只记日志，后面照常 ExportAsFixedFormat。
        if engine == "wps":
            try:
                wb.Application.CalculateFull()
                logger.info(f"{label}: 已强制整簿重算（CalculateFull，WPS）")
            except Exception as _e:  # noqa: BLE001
                logger.debug(f"{label}: CalculateFull 不可用（忽略）: {_e}")
        ws = wb.ActiveSheet
        sheet_name = ""
        try:
            sheet_name = str(ws.Name)
        except Exception:  # noqa: BLE001
            sheet_name = ""

        options_applied: dict[str, bool] = {}
        whole_book = bool(options) and options.get("print_range") == "workbook"
        # 用户选了具体工作表（且不是"整个工作簿"）⇒ 先切过去：下面的 PageSetup 写入与
        # ExportAsFixedFormat 都认"当前活动表"，切过去这两步才落到同一张表上。
        # 整簿导出时忽略该键（打全部表，切换哪张都没有意义）。
        target_ws = None
        want_sheet = ""
        if options is not None and not whole_book:
            want_sheet = options.get("worksheet") or ""
            # 「选定区域」可以自带表名前缀（Sheet1!A1:F20 / '我的表'!A1:F20）。工作表没选时
            # 就用它；两边都写了又不一致时以工作表选择为准，但必须明确警告（不许悄悄二选一）。
            if options.get("print_range") == "selection":
                sel_sheet, _sel_addr = split_selection_ref(options.get("selection"))
                if sel_sheet and not want_sheet:
                    want_sheet = sel_sheet
                    logger.info(f"{label}: 选定区域写明了工作表「{sel_sheet}」，按该表导出")
                elif sel_sheet and want_sheet.strip().lower() != sel_sheet.strip().lower():
                    logger.warning(
                        f"{label}: 选定区域写的是「{sel_sheet}」表，但工作表选的是「{want_sheet}」；"
                        f"按「{want_sheet}」导出，区域地址仍取选定区域（请把两处统一）")
            target_ws, _activated = _select_worksheet(wb, want_sheet, label)
            if target_ws is not None:
                ws = target_ws
                try:
                    sheet_name = str(ws.Name)
                except Exception:  # noqa: BLE001
                    sheet_name = str(want_sheet or "")
        elif whole_book and options is not None and options.get("selection"):
            logger.warning(f"{label}: 打印范围是「整个工作簿」，选定区域 {options.get('selection')!r} 被忽略")
        if options is not None:
            logger.info(f"{label} 应用页面设置（只作用于临时副本）: {describe_print_options(options)}")
            options_applied = _apply_print_options(wb, options, label, target=target_ws)
            failed = sorted(k for k, ok in options_applied.items() if not ok)
            if failed:
                logger.warning(
                    f"{label} 以下页面设置未生效（该引擎/版本不支持，导出的 PDF 可能与设定不符）: "
                    f"{', '.join(failed)}")

        if whole_book:
            _export_workbook_pdf(wb, abs_out)
            sheet_name = f"全部 {sheet_count} 个工作表" if sheet_count else "全部工作表"
        else:
            _export_worksheet_pdf(ws, abs_out)

        if not os.path.isfile(abs_out) or os.path.getsize(abs_out) <= 0:
            raise XlsxExportError(f"{label} 报告成功但没有生成 PDF: {os.path.basename(abs_src)}")
        if sheet_count > 1 and not whole_book and target_ws is None:
            logger.warning(
                f"{label} 导出的是活动工作表「{sheet_name}」（该工作簿共 {sheet_count} 个工作表）。"
                f"Excel 默认打印范围就是活动工作表；要打别的表请在表格版式里选「工作表」，"
                f"或显式传 print_options={{'print_range': 'workbook'}} 导整本。"
                f" ({os.path.basename(abs_src)})")
        logger.info(
            f"{label} → PDF 完成: sheet=「{sheet_name}」({sheet_count} 个工作表)，"
            f"耗时 {time.time() - t0:.2f}s")
        return ExportResult(engine=engine, pdf_path=abs_out, sheet=sheet_name,
                            sheet_count=sheet_count,
                            fallback=(engine == "libreoffice"),
                            hardened=applied, elapsed=time.time() - t0,
                            print_options=dict(options or {}),
                            options_applied=dict(options_applied))
    finally:
        if wb is not None:
            try:
                wb.Close(SaveChanges=False)   # 绝不把任何改动写回用户文件
            except Exception as e:  # noqa: BLE001
                logger.debug(f"{label}: 关闭工作簿失败（忽略）: {e}")
        if app is not None and owned:
            # 只退我们自己启动的实例；复用的用户实例 owned=False ⇒ 绝不 Quit
            try:
                app.Quit()
            except Exception as e:  # noqa: BLE001
                logger.debug(f"{label}: Quit 失败（忽略）: {e}")
            # Quit 是异步的；也见过 Quit 抛错/被 Excel 忽略而留下僵尸进程的情形
            # （10:28 与 10:31 两次验收各漏 1 个 EXCEL.EXE /automation -Embedding）。
            # 这里只针对**我们自己刚启动的那个 PID** 做确认与收尾，绝不碰用户已开的 Excel。
            if not _wait_pid_exit(pid):
                _img = _pid_image_name(pid)
                if _img in _APP_IMAGES.get(engine, ()):
                    logger.warning(
                        f"{label} 实例退出超时（PID {pid} / {_img}），强制结束我们自己启动的实例"
                        f"（Quit 未被 Excel 执行）")
                    if not _terminate_pid(pid) or not _wait_pid_exit(pid, timeout=3.0):
                        logger.warning(f"{label} 实例仍存活（PID {pid}），请手工检查任务管理器")
                else:
                    logger.warning(
                        f"{label} 实例退出超时（PID {pid} / {_img or '进程名未知'}），"
                        f"进程名对不上，不做强制结束，请手工检查任务管理器")
        elif app is not None and not owned:
            _restore_user_app(app, user_state, label)
            logger.info(f"表格引擎: 复用的用户实例不做 Quit（owned=False）")
        try:
            import converter  # noqa: PLC0415
            converter._com_uninitialize_quietly()
        except Exception:  # noqa: BLE001
            pass


def _export_with_libreoffice(abs_src: str, abs_out: str, print_options=None) -> ExportResult:
    """LibreOffice 兜底：**版式可能与 Excel 不一致**（日志里明写，别让人以为是同一结果）。

    LibreOffice 不认 `print_options`：带选项降级时必须再补一句「设置未生效」，
    否则用户会以为页边距/缩放真的按面板生效了。
    """
    options = normalize_print_options(print_options)
    logger.warning(
        "LibreOffice 兜底，版式可能与 Excel 不一致（缩放/页边距/分页的解释不同；"
        "并且 LibreOffice 导出的是全部工作表，Excel 默认只打活动工作表）。"
        f" ({os.path.basename(abs_src)})")
    if options is not None:
        logger.warning(
            "LibreOffice 不接受页边距/缩放/打印范围设置：print_options 设置未生效，"
            f"本次 PDF 不是按面板版式导出的（{describe_print_options(options)}）。"
            "若必须按此版式出纸，请安装 Microsoft Excel 或 WPS。"
            f" ({os.path.basename(abs_src)})")
        if options.get("worksheet"):
            logger.warning(
                f"LibreOffice 不支持指定工作表：本次仍导出全部工作表，"
                f"「{options.get('worksheet')}」这个选择没有生效"
                f" ({os.path.basename(abs_src)})")
        if options.get("print_range") == "selection":
            logger.warning(
                f"LibreOffice 不支持「选定区域」：本次仍按文件已有打印区域导出，"
                f"{options.get('selection')!r} 这个区域没有生效"
                f" ({os.path.basename(abs_src)})")
    import converter  # noqa: PLC0415
    converter._convert_office_via_libreoffice(abs_src, abs_out)
    if not os.path.isfile(abs_out) or os.path.getsize(abs_out) <= 0:
        raise XlsxExportError(f"LibreOffice 没有生成 PDF: {os.path.basename(abs_src)}")
    # 2026-12-28 审查 G1：LO 退出码 0 但产物损坏/非 PDF 时也必须视为失败并继续降级，
    # 与 COM 分支（export_to_pdf 的 `_verify_product(out)`）同口径。
    _verify_product(abs_out)
    return ExportResult(engine="libreoffice", pdf_path=abs_out, fallback=True,
                        print_options=dict(options or {}), options_applied={})


# ============================================================
# 对外唯一入口
# ============================================================

def _engine_chain(prefer_engine: str = "") -> list[str]:
    """本次导出的引擎尝试顺序：首选（按来源识别出来）在前，其余按既有优先级。

    2026-12-01：WPS 生成的表格交给 Excel 会把 WPS 私有公式/区域重算成 `#NAME?`，反之
    Excel 的动态数组在 WPS 里也会掉 ⇒ 首选引擎由 `converter._read_xlsx_last_editor` 从
    `docProps/app.xml` 认出来。**首选放在链首、其余照旧降级**（组内的相对顺序不变）：
    首选不可用/失败时行为与改动前逐项一致，不会因为"来源认出来了"就少一条兜底。
    """
    order = list(ENGINE_ORDER)
    prefer = str(prefer_engine or "")
    if prefer and prefer in order:
        order = [prefer] + [e for e in order if e != prefer]
    return order


def export_to_pdf(file_path: str, output_pdf: str | None = None, *,
                  from_cloud: bool = False, allow_cloud_com: bool = False,
                  prefer_engine: str = "", print_options=None,
                  engine: str = "") -> ExportResult:
    """表格文件 → PDF（默认 Excel 自己排版；显式 print_options 才按面板版式）。

    Args:
        file_path: 源文件（.xls/.xlsx/.et）。**只读**打开，绝不修改它。
        output_pdf: 输出路径；None ⇒ 临时文件（调用方负责删除）。
        from_cloud: 文件来自云端（顾客上传）。True 且未放行 ⇒ **只用 LibreOffice**
            （不给 COM 任何宏/外链执行机会，与 Word/PDF 同一条 S1-04 口径）。
        allow_cloud_com: 「管理员上传」放行位（口径见 printer_config.cloud_word_com_allowed）。
        prefer_engine: 指定首选引擎（"excel"/"wps"/"libreoffice"），其余仍按优先级降级。
        print_options: **显式**的页面设置字典（见模块 docstring）。None ⇒ 与旧版逐字节一致的
            行为，完全不碰 PageSetup、缓存 key 也不带选项后缀；非 None ⇒ 归一化后只写进
            临时副本，LibreOffice 兜底会明写「设置未生效」。
        engine: `prefer_engine` 的兼容别名（GUI 调用方两个名字都用过）。

    Returns:
        ExportResult（engine / pdf_path / sheet / sheet_count / fallback / hardened / elapsed /
        print_options / options_applied；`options_honored` 判断设置是否真的全部生效）

    Raises:
        XlsxExportError: 预检失败（加密/损坏/空文件）或所有引擎都失败。
    """
    if not os.path.isfile(file_path):
        raise XlsxExportError(f"文件不存在: {file_path}")
    if not is_xlsx(file_path):
        raise XlsxExportError(f"不是表格文件（xls/xlsx）: {file_path}")

    options = normalize_print_options(print_options)
    prefer = str(prefer_engine or engine or "")

    created_temp = False
    out = output_pdf
    if not out:
        fd, out = tempfile.mkstemp(suffix=".pdf", prefix="_xlsx_")
        os.close(fd)
        created_temp = True
    out = os.path.abspath(out)

    validate_xlsx(file_path)

    # 工作副本：COM 打开期间不加锁用户文件；同时剥掉 MOTW（受保护视图）。
    # print_options 的 PageSetup 也只写在这份副本上 ⇒ 源文件字节不变。
    temp_input = ""
    prepared_clean = ""
    try:
        ext = os.path.splitext(file_path)[1]
        fd, temp_input = tempfile.mkstemp(suffix=ext, prefix="_xlsx_src_")
        os.close(fd)
        shutil.copy2(file_path, temp_input)
        _strip_motw(temp_input)
        src = temp_input
        # 2026-12 审计 M-2：表格同样剥离外部引用（.xlsx 是 zip；.xls/.et 是 OLE 无法改）
        if ext_of(file_path) == ".xlsx":
            try:
                import converter  # noqa: PLC0415
                _clean, _n = converter._strip_zip_external_refs(src, ".xlsx")
                if _clean != src:
                    prepared_clean = _clean
                    src = _clean
                    logger.info(
                        f"已剥离 {_n} 处表格外部引用（转换过程不访问外网）"
                        f" ({os.path.basename(file_path)})")
            except Exception as _e:  # noqa: BLE001 —— 加固失败不阻断转换
                logger.warning(f"剥离表格外部引用失败，按原文件转换: {_e}")

        cloud_locked = bool(from_cloud) and not allow_cloud_com
        src_format = ext_of(file_path)
        if cloud_locked:
            order = ["libreoffice"]
            logger.info("引擎选择: LibreOffice（云端来源强制，跳过 Excel/WPS COM 以杜绝宏执行）"
                        f" ({os.path.basename(file_path)})")
        elif src_format == ".et":
            # .et 是 WPS 表格自己的老格式：Excel 打不开，跳过它直接 WPS 表格 → LibreOffice
            order = ["wps", "libreoffice"]
            logger.info("表格引擎链: WPS 表格 → LibreOffice（.et 为 WPS 表格原生格式，跳过 Excel）"
                        f" ({os.path.basename(file_path)})")
        else:
            order = _engine_chain(prefer)
            if prefer and prefer in ENGINE_ORDER:
                logger.info(f"表格引擎链: {' → '.join(engine_label(e) for e in order)}"
                            f"（首选 {engine_label(prefer)}，按来源识别）"
                            f" ({os.path.basename(file_path)})")

        errors: list[str] = []
        for eng in order:
            if not engine_available(eng):
                logger.info(f"表格引擎 {engine_label(eng)} 不可用，跳过")
                continue
            try:
                if eng == "libreoffice":
                    # 旧调用形态（不传 print_options=None）保持不变：老测试桩/老调用方兼容
                    if options is None:
                        return _export_with_libreoffice(src, out)
                    return _export_with_libreoffice(src, out, print_options=options)
                logger.info(f"引擎选择: {engine_label(eng)}（原生导出版式，与 Excel 打印一致）"
                            f" ({os.path.basename(file_path)})")
                with xlsx_source_scope(from_cloud):
                    if options is None:
                        res = _export_with_com(eng, src, out)
                    else:
                        res = _export_with_com(eng, src, out, print_options=options)
                _verify_product(out)
                return res
            except Exception as e:  # noqa: BLE001 —— 逐级降级，最后一档才报错
                errors.append(f"{engine_label(eng)}: {e}")
                logger.warning(f"{engine_label(eng)} 导出失败，降级到下一引擎: {e}")
                if os.path.isfile(out):
                    try:
                        os.remove(out)
                    except OSError:
                        pass

        if not errors:
            raise XlsxExportError(
                "没有可用的表格转换引擎：Microsoft Excel / WPS / LibreOffice 都没找到。\n"
                "请安装 Microsoft Excel 或 WPS Office（推荐，版式与用户预览一致），"
                "或安装 LibreOffice 作为兜底。")
        raise XlsxExportError("表格转 PDF 失败（已依次尝试 Excel / WPS / LibreOffice）：\n"
                              + "\n".join(f"  · {e}" for e in errors))
    finally:
        if temp_input and os.path.isfile(temp_input):
            try:
                os.remove(temp_input)
            except OSError:
                pass
        if prepared_clean and os.path.isfile(prepared_clean):
            try:
                os.remove(prepared_clean)
            except OSError:
                pass
        if created_temp and out and os.path.isfile(out):
            # 失败路径：调用方拿不到 result，删掉半成品
            try:
                if not _looks_like_pdf(out):
                    os.remove(out)
            except OSError:
                pass


def _looks_like_pdf(path: str) -> bool:
    try:
        with open(path, "rb") as f:
            return f.read(5).startswith(b"%PDF")
    except OSError:
        return False


def _verify_product(path: str) -> None:
    """产物校验：存在 + 非空 + %PDF 头（与 converter._pdf_product_ok 同一口径）。"""
    if not _looks_like_pdf(path):
        raise XlsxExportError(f"导出的 PDF 无效（空 / 不存在 / 非 PDF）: {path}")


def export_and_cache_tag(file_path: str, output_pdf: str | None = None, *,
                         from_cloud: bool = False, allow_cloud_com: bool = False,
                         prefer_engine: str = "", print_options=None,
                         engine: str = "") -> tuple[str, ExportResult]:
    """`export_to_pdf` 的便捷形式：返回 `(pdf_path, result)`（省得调用方取 .pdf_path）。"""
    res = export_to_pdf(file_path, output_pdf, from_cloud=from_cloud,
                        allow_cloud_com=allow_cloud_com, prefer_engine=prefer_engine,
                        print_options=print_options, engine=engine)
    return res.pdf_path, res
