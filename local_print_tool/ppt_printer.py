# -*- coding: utf-8 -*-
"""
ppt_printer.py — 演示文稿（.ppt / .pptx）→ PDF：PowerPoint / WPS 演示原生导出 + 讲义版式

背景（2026-12 用户需求：把 PowerPoint 适配一下，重点是打印板式与讲义的配置项）：
  演示文稿的「打印板式」是 Office 自己的语义 —— 整页幻灯片 / 讲义（每页 1/2/3/4/6/9 张、
  水平或垂直顺序、幻灯片加框）/ 备注页 / 大纲。LibreOffice 只能把每张幻灯片导成一页，
  不认这些版式；PowerPoint 与 WPS 演示的 COM 接口（`Presentation.ExportAsFixedFormat`）
  能原生导出讲义/备注/大纲的 PDF。所以：

  · 默认（`print_options=None`）→ **每页一张幻灯片**（OutputType=1），与改动前 LO 的页数
    口径一致，但版式/字体/动画效果由 PowerPoint/WPS 原生渲染，比 LO 更接近用户在 Office
    里看到的画面；
  · 显式 `print_options`（右侧「演示文稿版式」面板）→ 按选项导出讲义/备注/大纲，或给
    幻灯片加框、打印隐藏页；
  · 引擎链：PowerPoint → WPS 演示 → LibreOffice 兜底。首选引擎按「谁做的这份演示文稿」
    （.pptx 的 docProps/app.xml `<Application>`；.ppt 扫字节痕迹）挪到链首：WPS 演示
    保存的 pptx 用 PowerPoint 打开常出现字体/占位符错位，反之亦然；
  · LibreOffice 兜底**只支持整页幻灯片**：带版式选项降级时明写「设置未生效」，并把
    `options_applied` 逐项记 False（`options_honored` 为 False）。

引擎能力差异（本机 PowerPoint 16 / WPS 12 实测，必须如实记账，不许"设了当没设"）：
  ┌────────────────────┬──────────────┬──────────────┬─────────────────────────────┐
  │ 选项               │ PowerPoint   │ WPS 演示     │ 说明                        │
  ├────────────────────┼──────────────┼──────────────┼─────────────────────────────┤
  │ 幻灯片/讲义/大纲   │ 原生支持     │ 原生支持     │ OutputType                  │
  │ 讲义每页张数       │ 原生支持     │ 原生支持     │ 1/2/3/4/6/9                 │
  │ 讲义顺序（水平/垂直）│ 原生支持   │ 原生支持     │ HandoutOrder                │
  │ 备注页             │ 原生支持     │ **不支持**   │ WPS OutputType=5 抛 E_FAIL， │
  │                    │              │              │ 自动降到 PowerPoint/LO      │
  │ 打印隐藏幻灯片     │ 临时副本取消隐藏后导出（原生导出恒不含隐藏页） │ 由 PrintOptions.PrintHiddenSlides 控制 │
  │ 幻灯片加框         │ ExportAsFixedFormat 忽略该参数 ⇒ 导出后由本模块给每个幻灯片缩略图补画边框 │ PrintOptions.FrameSlides 原生生效 │
  └────────────────────┴──────────────┴──────────────┴─────────────────────────────┘
  · 颜色模式 / 批注 / 高质量 / 逐份打印：`ExportAsFixedFormat` 不认（实测改
    PrintOptions.PrintColorType 后 PDF 像素不变；本店打印机为黑白激光），本模块不提供
    这些"设了也不生效"的开关。
  · 纸张：讲义/备注页导出的 PDF 页面固定为 7.5×10 英寸（540×720pt，Office 的讲义页
    尺寸），与打印机纸张无关；真正出纸时由既有打印管线的「打印缩放」适配到可打印区
    （默认 fit），等价于 PowerPoint 打印对话框的「根据纸张调整大小」。

安全（与 xlsx_printer / S1-04 同一口径）：
  · 本地文件：PowerPoint/WPS 用 `DispatchEx` 私有进程 + 打开前硬化（Visible=False、
    DisplayAlerts 关、AutomationSecurity=3 禁宏）；演示文稿只读打开、临时副本操作、
    Close 不保存 ⇒ 用户源文件字节不变；
  · 云端顾客文件：不给 COM 机会（宏/外链），强制 LibreOffice；只有「管理员上传」的
    放行位（allow_cloud_com）才走与本地相同的 COM 链，且缺 AutomationSecurity=3 时
    fail-closed 降级；
  · 只退出自己启动的实例（owned=True），并确认 PID 真正退出。

缓存身份：`{md5}[_方向]_ppt{pp|wps|lo}[_o{选项签名}]`（与 docx 的 `_e…`、表格的 `_x…`
区分开）。选项签名只看**该版式真正用到的键**（例如 layout=slides 时 slides_per_page /
handout_order 不进签名）；全默认选项的签名是空串 ⇒ 与 print_options=None 共用同一份缓存。
"""

from __future__ import annotations

import hashlib
import json
import logging
import os
import shutil
import tempfile
import threading
import time
import zipfile
from dataclasses import dataclass, field
from xml.etree import ElementTree

logger = logging.getLogger(__name__)

# 本模块负责的扩展名（.dps 为 WPS 演示原生格式，OLE 复合文档）
PPT_EXTS = (".ppt", ".pptx", ".dps")

ENGINE_ORDER = ("powerpoint", "wps", "libreoffice")
ENGINE_LABELS = {
    "powerpoint": "Microsoft PowerPoint",
    "wps": "WPS 演示",
    "libreoffice": "LibreOffice",
}
# 缓存 key 里的引擎身份后缀（不同引擎版式不同，绝不能共用一份缓存）
CACHE_TAGS = {"powerpoint": "pp", "wps": "wps", "libreoffice": "lo"}
# 各引擎的 COM ProgID
_PROGIDS = {"powerpoint": "PowerPoint.Application", "wps": "KWPP.Application"}
# 强制收尾前的保险：只结束「进程名对得上」的自家实例
_APP_IMAGES = {
    "powerpoint": ("powerpoint.exe", "powerpnt.exe"),
    "wps": ("wps.exe", "wpp.exe", "wpsoffice.exe"),
}

_probe_cache: dict[str, bool | None] = {"powerpoint": None, "wps": None, "libreoffice": None}
_probe_lock = threading.Lock()


class PptExportError(RuntimeError):
    """演示文稿导出失败（加密/损坏/引擎全不可用/该引擎不支持所选版式）。"""


@dataclass(frozen=True)
class ExportResult:
    """一次演示文稿导出的结果。"""
    engine: str                  # powerpoint | wps | libreoffice
    pdf_path: str
    slide_count: int = 0         # 源演示文稿里的幻灯片总数（含隐藏页）
    layout: str = "slides"       # 实际导出的版式
    fallback: bool = False       # 是否走了兜底引擎（LibreOffice）
    hardened: dict = field(default_factory=dict)   # 逐项硬化结果（没有 COM 时为空）
    elapsed: float = 0.0
    print_options: dict = field(default_factory=dict)  # 归一化后的选项（没传时为空）
    options_applied: dict = field(default_factory=dict)  # {选项: 是否真的生效}

    @property
    def engine_label(self) -> str:
        return engine_label(self.engine)

    @property
    def cache_tag(self) -> str:
        return CACHE_TAGS.get(self.engine, "")

    @property
    def options_honored(self) -> bool:
        """请求了版式选项时，是否每一项都真的生效（没请求 → True）。"""
        if not self.print_options:
            return True
        return bool(self.options_applied) and all(self.options_applied.values())


# ============================================================
# 选项：打印内容 / 讲义配置
# ============================================================

LAYOUTS = ("slides", "handouts", "notes", "outline")
LAYOUT_LABELS = {
    "slides": "幻灯片（每页 1 张）",
    "handouts": "讲义（每页多张）",
    "notes": "备注页",
    "outline": "大纲",
}
SLIDES_PER_PAGE = (1, 2, 3, 4, 6, 9)
HANDOUT_ORDERS = ("horizontal", "vertical")
HANDOUT_ORDER_LABELS = {"horizontal": "水平（先左右）", "vertical": "垂直（先上下）"}
HANDOUT_ORIENTATIONS = ("auto", "portrait", "landscape")
HANDOUT_ORIENTATION_LABELS = {"auto": "自动", "portrait": "纵向", "landscape": "横向"}

DEFAULT_PRINT_OPTIONS = {
    "layout": "slides",
    "slides_per_page": 4,          # 只在 layout=handouts 时生效；默认 4 张（与用户截图一致）
    "handout_order": "horizontal",
    "handout_orientation": "auto",  # auto | portrait | landscape（讲义/备注页/大纲方向）
    "frame_slides": False,
    "print_hidden": False,
}

# PpPrintOutputType（PowerPoint / WPS 同一套枚举）
_OUTPUT_SLIDES = 1
_OUTPUT_HANDOUTS = {1: 10, 2: 2, 3: 3, 4: 8, 6: 4, 9: 9}
_OUTPUT_NOTES = 5
_OUTPUT_OUTLINE = 6
# PpPrintHandoutOrder
_ORDER_HORIZONTAL = 2
_ORDER_VERTICAL = 1


def ext_of(path_or_ext: str) -> str:
    """取扩展名（小写含点）；也接受裸扩展名（".pptx"）。"""
    s = str(path_or_ext or "")
    if s.startswith(".") and s.count(".") == 1:
        return s.lower()
    return os.path.splitext(s)[1].lower()


def is_ppt(path_or_ext: str) -> bool:
    return ext_of(path_or_ext) in PPT_EXTS


def engine_label(engine: str) -> str:
    return ENGINE_LABELS.get(str(engine or ""), str(engine or ""))


def _coerce_bool(value, default: bool) -> bool:
    if isinstance(value, bool):
        return value
    if isinstance(value, (int, float)):
        return bool(value)
    if isinstance(value, str):
        raw = value.strip().lower()
        if raw in ("1", "true", "yes", "on", "是"):
            return True
        if raw in ("0", "false", "no", "off", "否", ""):
            return False
    return bool(default)


def normalize_print_options(print_options) -> dict | None:
    """把 `print_options` 归一化成完整一份；**None 原样返回 None**（默认口径）。

    None = 不传选项（每页一张幻灯片）；{} 或部分键 = 用 `DEFAULT_PRINT_OPTIONS` 补齐。
    非法取值回退默认并记 warning（配置被手改/接口传错不炸）。
    """
    if print_options is None:
        return None
    if not isinstance(print_options, dict):
        logger.warning(
            f"演示文稿 print_options 不是字典（{type(print_options).__name__}），按未传处理")
        return None
    raw = print_options
    unknown = sorted(set(raw) - set(DEFAULT_PRINT_OPTIONS))
    if unknown:
        logger.debug(f"演示文稿 print_options 忽略未知键: {', '.join(map(str, unknown))}")

    layout = str(raw.get("layout") or DEFAULT_PRINT_OPTIONS["layout"]).strip().lower()
    if layout not in LAYOUTS:
        logger.warning(
            f"print_options[layout]={raw.get('layout')!r} 不是支持的取值（{LAYOUTS}），回退 slides")
        layout = DEFAULT_PRINT_OPTIONS["layout"]

    spp = raw.get("slides_per_page", DEFAULT_PRINT_OPTIONS["slides_per_page"])
    try:
        spp = int(spp)
    except (TypeError, ValueError):
        spp = -1
    if spp not in SLIDES_PER_PAGE:
        logger.warning(
            f"print_options[slides_per_page]={raw.get('slides_per_page')!r} 不是支持的取值"
            f"（{SLIDES_PER_PAGE}），回退 {DEFAULT_PRINT_OPTIONS['slides_per_page']}")
        spp = DEFAULT_PRINT_OPTIONS["slides_per_page"]

    order = str(raw.get("handout_order")
                or DEFAULT_PRINT_OPTIONS["handout_order"]).strip().lower()
    if order not in HANDOUT_ORDERS:
        logger.warning(
            f"print_options[handout_order]={raw.get('handout_order')!r} 不是支持的取值"
            f"（{HANDOUT_ORDERS}），回退 horizontal")
        order = DEFAULT_PRINT_OPTIONS["handout_order"]

    handout_ori = str(raw.get("handout_orientation")
                      or DEFAULT_PRINT_OPTIONS["handout_orientation"]).strip().lower()
    if handout_ori not in HANDOUT_ORIENTATIONS:
        logger.warning(
            f"print_options[handout_orientation]={raw.get('handout_orientation')!r} 不是支持的取值"
            f"（{HANDOUT_ORIENTATIONS}），回退 auto")
        handout_ori = DEFAULT_PRINT_OPTIONS["handout_orientation"]

    return {
        "layout": layout,
        "slides_per_page": spp,
        "handout_order": order,
        "handout_orientation": handout_ori,
        "frame_slides": _coerce_bool(raw.get("frame_slides"),
                                     DEFAULT_PRINT_OPTIONS["frame_slides"]),
        "print_hidden": _coerce_bool(raw.get("print_hidden"),
                                     DEFAULT_PRINT_OPTIONS["print_hidden"]),
    }


def _effective_options(options: dict | None) -> dict:
    """某套版式**真正用到**的键（用于签名/记账）：无关的键不参与，免得缓存无谓分裂。"""
    norm = normalize_print_options(options) or dict(DEFAULT_PRINT_OPTIONS)
    out = {"layout": norm["layout"]}
    if norm["layout"] == "handouts":
        out["slides_per_page"] = norm["slides_per_page"]
        if norm["slides_per_page"] in (4, 6, 9):
            out["handout_order"] = norm["handout_order"]
        else:
            out["handout_order"] = norm["handout_order"]
    if norm["layout"] in ("handouts", "notes", "outline"):
        ori = norm.get("handout_orientation", "auto")
        if ori in ("portrait", "landscape"):
            out["handout_orientation"] = ori
    if norm["layout"] in ("slides", "handouts", "notes"):
        out["frame_slides"] = bool(norm["frame_slides"])
        out["print_hidden"] = bool(norm["print_hidden"])
    return out


def options_signature(print_options) -> str:
    """选项签名的稳定短哈希（8 位十六进制）；默认选项/None ⇒ `""`（与旧缓存同 key）。"""
    try:
        eff = _effective_options(print_options)
        base = _effective_options(None)
        if eff == base:
            return ""
        payload = json.dumps(eff, sort_keys=True, ensure_ascii=False, separators=(",", ":"))
    except (TypeError, ValueError):
        logger.warning("演示文稿 print_options 无法序列化，缓存 key 不加选项签名")
        return ""
    return hashlib.md5(payload.encode("utf-8")).hexdigest()[:8]


def describe_print_options(options: dict | None) -> str:
    """一行人话（日志用）。"""
    if not options:
        return "默认（每页 1 张幻灯片）"
    norm = normalize_print_options(options) or dict(DEFAULT_PRINT_OPTIONS)
    parts = [LAYOUT_LABELS.get(norm["layout"], norm["layout"])]
    if norm["layout"] == "handouts":
        parts.append(f"每页 {norm['slides_per_page']} 张")
        parts.append("水平" if norm["handout_order"] == "horizontal" else "垂直")
    ori = norm.get("handout_orientation", "auto")
    if norm["layout"] in ("handouts", "notes", "outline") and ori in ("portrait", "landscape"):
        parts.append("纵向" if ori == "portrait" else "横向")
    if norm["layout"] in ("slides", "handouts", "notes"):
        if norm["frame_slides"]:
            parts.append("幻灯片加框")
        if norm["print_hidden"]:
            parts.append("打印隐藏幻灯片")
    return " / ".join(parts)


# ============================================================
# 引擎探测（只查注册表/文件系统，不启动 COM）
# ============================================================

def _engine_probe_disabled() -> bool:
    return (os.environ.get("HN_NO_ENGINE_PROBE") or "").strip().lower() in (
        "1", "true", "yes", "on")


def progid_available(prog_id: str, use_cache: bool = True) -> bool:
    """只查注册表判断 COM ProgID 是否注册（不启动 COM，毫秒级）。"""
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
    """某引擎当前是否可用（PowerPoint/WPS 查注册表；LibreOffice 查可执行文件）。"""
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
    return [e for e in ENGINE_ORDER if engine_available(e)]


def reset_probe_cache() -> None:
    with _probe_lock:
        for k in _probe_cache:
            _probe_cache[k] = None


# ============================================================
# 缓存 key（引擎身份 + 选项签名）
# ============================================================

def cache_key(source_md5: str, image_orientation: str = "", engine: str = "",
              print_options=None) -> str:
    """演示文稿的 PDF 缓存 key：`{md5}[_方向]_ppt{pp|wps|lo}[_o{选项签名}]`。"""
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
        base = f"{base}_ppt{tag}"
    sig = options_signature(print_options)
    return f"{base}_o{sig}" if sig else base


def find_cached_pdf(source_md5: str, image_orientation: str = "",
                    cache_dir: str = "", print_options=None,
                    engine: str = "") -> str | None:
    """按引擎优先级找一份**当前仍可用引擎**产出的缓存 PDF；没有则 None。

    `engine` 非空（如 "powerpoint" / "wps" / "libreoffice"）时只查该引擎的产物，
    避免用户手动切换演示文稿引擎后误命中旧引擎缓存。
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
    want = str(engine or "").strip().lower()
    if want in ENGINE_ORDER:
        engines = [want] if engine_available(want) else []
    else:
        engines = live_engines()
    for eng in engines:
        path = os.path.join(
            cdir, cache_key(source_md5, image_orientation, eng, print_options) + ".pdf")
        if not os.path.isfile(path):
            continue
        try:
            with open(path, "rb") as f:
                if not f.read(5).startswith(b"%PDF"):
                    logger.warning(f"演示文稿缓存损坏（非 PDF 头），忽略: {path}")
                    continue
        except OSError:
            continue
        return path
    return None


def upsert_cache_index(cache_dir: str, key: str, meta: dict) -> None:
    """把一条索引写进 `pdf_cache/index.json`（共享锁 + 原子写，见 pdf_cache_index）。

    为什么必须写：`retention.sweep_pdf_cache` 会把“磁盘上有、索引里没有”的 PDF
    当孤儿删掉。演示文稿的产物按 `cache_key`（引擎 + 版式签名）命名，索引也必须写
    **同一个带签名 key**，绝不能写纯 MD5 或无版式的条目 —— 否则云端按 MD5 预查
    会命中错版式，或者缓存活不过一次保留期清理。
    """
    if not cache_dir or not key:
        return
    try:
        import pdf_cache_index as _pci  # noqa: PLC0415
        _pci.upsert(cache_dir, key, meta)
    except Exception as e:  # noqa: BLE001
        logger.warning("写入 pdf_cache 索引失败: %s", e)

# ============================================================
# 元数据：谁做的这份演示文稿（选首选引擎）
# ============================================================

def read_pptx_application(file_path: str) -> str:
    """读 .pptx 的 `docProps/app.xml` → `<Application>` 文本；读不出返回 ""。"""
    try:
        with zipfile.ZipFile(file_path) as zf:
            raw = zf.read("docProps/app.xml")
        root = ElementTree.fromstring(raw)
        for el in root.iter():
            if isinstance(el.tag, str) and el.tag.rsplit("}", 1)[-1] == "Application":
                return str(el.text or "").strip()
    except Exception:  # noqa: BLE001
        return ""
    return ""


def pptx_author_engine(file_path: str) -> str:
    """按 `docProps/app.xml` 的 Application 判断作者引擎 → "wps" / "powerpoint" / ""。"""
    app = read_pptx_application(file_path).lower()
    if not app:
        return ""
    if "wps" in app or "kingsoft" in app:
        return "wps"
    if "powerpoint" in app or "microsoft office" in app:
        return "powerpoint"
    return ""


def _read_ppt_last_editor(file_path: str) -> str:
    """扫 .ppt（OLE 二进制）的字节痕迹判断作者引擎 → "wps" / "powerpoint" / ""。

    与 converter._read_doc_last_editor 同一思路：ASCII 与 UTF-16LE 两种编码都扫。
    实测 WPS 另存的 .ppt 也会写通用词 "PowerPoint"，所以 WPP（UTF-16LE）/WPS Office/
    Kingsoft 痕迹优先于 PowerPoint；都认不出返回 ""（调用方走默认引擎链）。
    """
    try:
        if not os.path.isfile(file_path) or os.path.getsize(file_path) <= 0:
            return ""
    except OSError:
        return ""

    def _variants(marker: str) -> list[bytes]:
        out: list[bytes] = []
        for form in (marker, marker.lower(), marker.upper()):
            for enc in ("ascii", "utf-16-le"):
                b = form.encode(enc)
                if b not in out:
                    out.append(b)
        return out

    # 2026-12 实测：WPS 另存的 .ppt 里没有 "WPS"/"Kingsoft" 字样，只有 UTF-16LE 的
    # "WPP"（WPS Presentation）；而 PowerPoint 与 WPS 都会写通用词 "PowerPoint"
    # （WPS 的文件里也有）⇒ WPP 痕迹优先，其次才看 PowerPoint。ASCII 的 "WPP" 太容易
    # 误命中二进制，只认 UTF-16LE。
    wps_pats = [b for m in ("WPS Office", "Kingsoft") for b in _variants(m)]
    wps_pats.append("WPP".encode("utf-16-le"))
    ppt_pats = [b for m in ("Microsoft PowerPoint", "Microsoft Office PowerPoint",
                            "PowerPoint") for b in _variants(m)]
    found_wps = found_ppt = False
    overlap = max(len(b) for b in wps_pats + ppt_pats) + 2
    try:
        with open(file_path, "rb") as f:
            tail = b""
            while True:
                chunk = f.read(1 << 20)
                if not chunk:
                    break
                buf = tail + chunk
                if not found_ppt and any(p in buf for p in ppt_pats):
                    found_ppt = True
                if not found_wps and any(p in buf for p in wps_pats):
                    found_wps = True
                tail = buf[-overlap:] if len(buf) > overlap else buf
    except OSError:
        return ""
    if found_wps:
        return "wps"
    return "powerpoint" if found_ppt else ""


def author_engine(file_path: str) -> str:
    """这份演示文稿的作者引擎（"powerpoint" / "wps" / ""）—— 用来选首选引擎。"""
    ext = ext_of(file_path)
    if ext == ".dps":
        return "wps"
    if ext == ".pptx":
        return pptx_author_engine(file_path)
    if ext == ".ppt":
        return _read_ppt_last_editor(file_path)
    return ""


# ============================================================
# 小工具（与 xlsx_printer 同一套实现：进程/PID/临时副本）
# ============================================================

def _read_head(path: str, size: int = 65536) -> bytes:
    try:
        with open(path, "rb") as f:
            return f.read(size)
    except OSError:
        return b""


def validate_ppt(file_path: str) -> None:
    """转换前预检：0 字节 / 加密 / 明显不是演示文稿 → 明确报错，不让 COM 弹密码框挂死。"""
    name = os.path.basename(file_path)
    try:
        size = os.path.getsize(file_path)
    except OSError as e:
        raise PptExportError(f"演示文稿读不到：{name}（{e}）") from e
    if size == 0:
        raise PptExportError(f"演示文稿是空的（0 字节），无法打印：{name}")
    head = _read_head(file_path)
    if b"EncryptedPackage" in head or "EncryptedPackage".encode("utf-16-le") in head:
        raise PptExportError(
            f"演示文稿已加密（密码保护），无法打印：{name}\n"
            "请用 PowerPoint / WPS 打开 → 文件 → 信息 → 保护演示文稿 → 用密码进行加密 → "
            "清空密码并保存后重试。")
    ext = ext_of(file_path)
    if ext == ".pptx":
        if head[:2] != b"PK":
            raise PptExportError(f"文件不是有效的 .pptx（不是 zip 包）：{name}")
        try:
            with zipfile.ZipFile(file_path) as zf:
                names = set(zf.namelist())
                if "ppt/presentation.xml" not in names:
                    raise PptExportError(
                        f"文件里没有 ppt/presentation.xml，不是有效的演示文稿：{name}")
        except zipfile.BadZipFile as e:
            raise PptExportError(f"文件已损坏（zip 结构不成立）：{name}") from e
    elif ext in (".ppt", ".dps"):
        if not head.startswith(b"\xd0\xcf\x11\xe0\xa1\xb1\x1a\xe1"):
            raise PptExportError(f"文件不是有效的 {ext}（OLE 复合文档头不成立）：{name}")


def _verify_product(path: str) -> None:
    """产物校验：存在 + 非空 + %PDF 头（与 converter._pdf_product_ok 同一口径）。"""
    try:
        ok = (bool(path) and os.path.isfile(path) and os.path.getsize(path) > 0
              and open(path, "rb").read(5).startswith(b"%PDF"))
    except OSError:
        ok = False
    if not ok:
        raise PptExportError(f"导出的 PDF 无效（空 / 不存在 / 非 PDF）: {path}")


def _strip_motw(path: str) -> bool:
    """删掉临时副本上的「来自 Internet」标记（Zone.Identifier ADS），避免受保护视图。"""
    if os.name != "nt":
        return False
    try:
        import ctypes  # noqa: PLC0415
        ok = bool(ctypes.windll.kernel32.DeleteFileW(f"{path}:Zone.Identifier"))
        if ok:
            logger.info("已清除演示文稿临时副本的「来自 Internet」标记（避免受保护视图）")
        return ok
    except Exception as e:  # noqa: BLE001
        logger.debug(f"清除 Zone.Identifier 失败（可忽略）: {e}")
        return False


# ============================================================
# PowerPoint / WPS 演示 COM 导出
# ============================================================

def _harden_presentation_app(app, label: str) -> dict[str, bool]:
    """打开演示文稿前收紧实例：不弹窗、禁宏。逐项 try + 日志，不谎报成功。"""
    applied: dict[str, bool] = {}
    # DisplayAlerts：PowerPoint 的枚举 PpAlertLevel（ppAlertsNone=1 / ppAlertsAll=2），
    # 不是 Word/Excel 的 msoFalse=0 —— 传 False 在 PowerPoint 上可能被拒，统一用 1。
    for name, attr, value in (
            ("Visible=False", "Visible", False),
            ("DisplayAlerts=ppAlertsNone", "DisplayAlerts", 1),
            ("AutomationSecurity=3", "AutomationSecurity", 3)):
        try:
            setattr(app, attr, value)
            applied[name] = True
        except Exception as e:  # noqa: BLE001
            applied[name] = False
            if attr == "Visible" and "PowerPoint" in label:
                # PowerPoint 不允许把应用窗口隐藏（"Hiding the application window is not
                # allowed"）。我们用 WithWindow=False 打开演示文稿，本来就不会显示窗口；
                # 这条不是缺陷，记 debug 即可（不刷 WARNING，也不谎报已生效）。
                logger.debug(f"{label}: Visible=False 被拒绝（PowerPoint 的已知限制；"
                             "WithWindow=False 打开演示文稿，不显示窗口）")
            else:
                logger.warning(f"{label}: {name} 未生效（该版本 COM 无此属性）: {e}")
    if all(applied.values()):
        logger.info(f"{label} COM 安全设置已生效: {', '.join(applied)}")
    else:
        logger.info(f"{label} COM 安全设置（部分属性该版本不支持）: "
                    + ", ".join(f"{k}={'✓' if v else '✗'}" for k, v in applied.items()))
    return applied


def _pid_of_app(app) -> int:
    """拿 PowerPoint/WPS 实例自己的进程号（HWND 在隐藏窗口下仍有效）；失败返回 0。"""
    try:
        import win32process  # noqa: PLC0415
        hwnd = int(getattr(app, "HWND", 0) or getattr(app, "Hwnd", 0) or 0)
        if not hwnd:
            return 0
        _tid, pid = win32process.GetWindowThreadProcessId(hwnd)
        return int(pid)
    except Exception as e:  # noqa: BLE001
        logger.debug(f"取演示文稿 COM 实例 PID 失败（不影响导出）: {e}")
        return 0


def _pid_image_name(pid: int) -> str:
    """进程映像文件名（小写）；取不到返回 ""。"""
    if pid <= 0:
        return ""
    _PROCESS_QUERY_LIMITED_INFORMATION = 0x1000
    try:
        import ctypes  # noqa: PLC0415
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
    if pid <= 0:
        return False
    _PROCESS_QUERY_LIMITED_INFORMATION = 0x1000
    _STILL_ACTIVE = 259
    try:
        import ctypes  # noqa: PLC0415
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
    if pid <= 0:
        return False
    _PROCESS_TERMINATE = 0x0001
    try:
        import ctypes  # noqa: PLC0415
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


def _wait_pid_exit(pid: int, timeout: float = 4.0) -> bool:
    if pid <= 0:
        return True
    deadline = time.time() + max(0.0, timeout)
    while time.time() < deadline:
        if not _pid_alive(pid):
            return True
        time.sleep(0.2)
    return not _pid_alive(pid)


def _output_type(layout: str, slides_per_page: int) -> int:
    if layout == "slides":
        return _OUTPUT_SLIDES
    if layout == "handouts":
        return _OUTPUT_HANDOUTS.get(int(slides_per_page), _OUTPUT_HANDOUTS[4])
    if layout == "notes":
        return _OUTPUT_NOTES
    return _OUTPUT_OUTLINE


def _frame_slides_in_pdf(pdf_path: str, slide_aspect: float, layout: str) -> bool:
    """给 PowerPoint 导出的 PDF 补画「幻灯片加框」（ExportAsFixedFormat 忽略该参数）。

    PowerPoint 导出的讲义/备注页把每张幻灯片缩略图画成一块与幻灯片同比例的矩形区域
    （通常是白色背景填充，可带任意底色）—— `page.get_drawings()` 里能按宽高比找出这些
    矩形；整页幻灯片（layout=slides）则整页就是一张幻灯片，直接沿页边画框。
    画框只追加矢量描边，不改原有内容；返回是否至少画了 1 个框。
    """
    try:
        import pymupdf  # noqa: PLC0415
    except Exception:  # noqa: BLE001 —— 老版本只有 fitz
        try:
            import fitz as pymupdf  # noqa: PLC0415
        except Exception:  # noqa: BLE001
            logger.warning("幻灯片加框：本机没有 PyMuPDF，无法给 PowerPoint 导出的 PDF 补画边框")
            return False
    if slide_aspect <= 0 or layout not in ("slides", "handouts", "notes"):
        return False
    tmp = pdf_path + ".framed.pdf"
    drawn = 0
    try:
        doc = pymupdf.open(pdf_path)
        try:
            for page in doc:
                rects: list = []
                if layout == "slides":
                    r = pymupdf.Rect(page.rect)
                    rects = [pymupdf.Rect(r.x0 + 0.75, r.y0 + 0.75, r.x1 - 0.75, r.y1 - 0.75)]
                else:
                    page_area = abs(page.rect) or 1.0
                    seen: set = set()
                    for d in page.get_drawings():
                        if d.get("fill") is None:
                            continue
                        try:
                            r = pymupdf.Rect(d["rect"])
                        except Exception:  # noqa: BLE001
                            continue
                        if r.width < 20 or r.height < 20:
                            continue
                        if abs(r) > 0.85 * page_area:
                            continue
                        ratio = r.width / r.height if r.height else 0
                        if not ratio or abs(ratio - slide_aspect) / slide_aspect > 0.04:
                            continue
                        key = (round(r.x0, 1), round(r.y0, 1),
                               round(r.x1, 1), round(r.y1, 1))
                        if key in seen:
                            continue
                        seen.add(key)
                        rects.append(r)
                if not rects:
                    continue
                # 幂等：已经画过框的 PDF（同一份导出被再次处理）不重复叠加。
                # 描边路径（color 有值、fill 为空）里的 're' 项就是上一次画的边框。
                existing: list = []
                for d in page.get_drawings():
                    if d.get("color") is None or d.get("fill") is not None:
                        continue
                    for it in d.get("items") or []:
                        if it and it[0] == "re":
                            existing.append(pymupdf.Rect(it[1]))
                todo = []
                for r in rects:
                    tr = pymupdf.Rect(r.x0 + 0.6, r.y0 + 0.6, r.x1 - 0.6, r.y1 - 0.6)
                    if any(abs(tr.x0 - e.x0) < 1.0 and abs(tr.y0 - e.y0) < 1.0
                           and abs(tr.x1 - e.x1) < 1.0 and abs(tr.y1 - e.y1) < 1.0
                           for e in existing):
                        continue
                    todo.append(tr)
                if not todo:
                    continue
                shape = page.new_shape()
                for tr in todo:
                    shape.draw_rect(tr)
                shape.finish(color=(0, 0, 0), width=0.75, fill=None)
                shape.commit()
                drawn += len(todo)
            if drawn:
                doc.save(tmp, garbage=0)
        finally:
            doc.close()
        if drawn and os.path.isfile(tmp):
            os.replace(tmp, pdf_path)
            logger.info(f"已为 PowerPoint 导出的 PDF 补画幻灯片边框（{drawn} 个）")
        return bool(drawn)
    except Exception as e:  # noqa: BLE001
        logger.warning(f"幻灯片加框失败（PDF 按无框导出）: {e}")
        return False
    finally:
        if os.path.isfile(tmp):
            try:
                os.remove(tmp)
            except OSError:
                pass


def _export_with_com(engine: str, abs_src: str, abs_out: str,
                     print_options=None, from_cloud: bool = False) -> ExportResult:
    """用 PowerPoint / WPS 演示的 COM 导出 PDF。失败抛异常（调用方决定降级）。"""
    import pythoncom  # noqa: PLC0415
    import converter  # noqa: PLC0415

    options = normalize_print_options(print_options)
    effective = _effective_options(options)   # 真正用到的键（含默认）
    label = engine_label(engine)
    t0 = time.time()
    pythoncom.CoInitialize()
    app = None
    pid = 0
    pres = None
    hardened: dict[str, bool] = {}
    try:
        app = converter._dispatch_ex(_PROGIDS[engine])
        pid = _pid_of_app(app)
        hardened = _harden_presentation_app(app, label)
        if from_cloud and not hardened.get("AutomationSecurity=3"):
            raise PptExportError(
                f"{label} 不支持 AutomationSecurity=3，拒绝打开云端演示文稿（fail-closed）")

        if os.path.exists(abs_out):
            try:
                os.remove(abs_out)
            except OSError:
                pass

        # 只读打开临时副本；WithWindow=False 不弹窗、不抢用户前台
        pres = app.Presentations.Open(abs_src, True, False, False)
        try:
            slide_count = int(pres.Slides.Count)
        except Exception:  # noqa: BLE001
            slide_count = 0
        try:
            slide_w = float(pres.PageSetup.SlideWidth)
            slide_h = float(pres.PageSetup.SlideHeight)
        except Exception:  # noqa: BLE001
            slide_w = slide_h = 0.0
        slide_aspect = (slide_w / slide_h) if (slide_w > 0 and slide_h > 0) else 0.0

        layout = effective["layout"]
        spp = int(effective.get("slides_per_page", DEFAULT_PRINT_OPTIONS["slides_per_page"]))
        order = effective.get("handout_order", DEFAULT_PRINT_OPTIONS["handout_order"])
        handout_ori = str(effective.get("handout_orientation") or "auto")
        frame = bool(effective.get("frame_slides", False))
        hidden = bool(effective.get("print_hidden", False))
        applied: dict[str, bool] = {}

        if engine == "wps" and layout == "notes":
            # WPS 的 ExportAsFixedFormat 对 OutputType=5 抛 E_FAIL（本机 12.1 实测）
            raise PptExportError("WPS 演示不支持导出备注页（请用 PowerPoint，或改用其他版式）")

        if layout in ("handouts", "notes", "outline") and handout_ori in ("portrait", "landscape"):
            try:
                # msoOrientationVertical=1 / msoOrientationHorizontal=2
                pres.PageSetup.NotesOrientation = 1 if handout_ori == "portrait" else 2
                applied["handout_orientation"] = True
            except Exception as e:  # noqa: BLE001
                applied["handout_orientation"] = False
                logger.warning(f"{label}: PageSetup.NotesOrientation 设置失败: {e}")

        po = None
        try:
            po = pres.PrintOptions
        except Exception as e:  # noqa: BLE001
            logger.warning(f"{label}: 取不到 PrintOptions（将只靠 ExportAsFixedFormat 参数）: {e}")

        ot = _output_type(layout, spp)
        order_code = (_ORDER_HORIZONTAL if order == "horizontal" else _ORDER_VERTICAL)
        hidden_code = -1 if hidden else 0

        # WPS 的导出实现读的是 PrintOptions.OutputType / HandoutOrder / FrameSlides /
        # PrintHiddenSlides（实测：只传 ExportAsFixedFormat 参数不生效）。PowerPoint 的
        # OutputType / HandoutOrder 由导出参数控制，FrameSlides / PrintColorType 参数被忽略。
        po_set = {"OutputType": False, "HandoutOrder": False,
                  "FrameSlides": False, "PrintHiddenSlides": False}
        if po is not None:
            try:
                po.OutputType = ot
                po_set["OutputType"] = True
            except Exception as e:  # noqa: BLE001
                logger.warning(f"{label}: PrintOptions.OutputType={ot} 设置失败: {e}")
            if layout == "handouts":
                try:
                    po.HandoutOrder = order_code
                    po_set["HandoutOrder"] = True
                except Exception as e:  # noqa: BLE001
                    logger.warning(f"{label}: PrintOptions.HandoutOrder 设置失败: {e}")
            try:
                po.FrameSlides = -1 if frame else 0
                po_set["FrameSlides"] = True
            except Exception as e:  # noqa: BLE001
                logger.warning(f"{label}: PrintOptions.FrameSlides 设置失败: {e}")
            try:
                po.PrintHiddenSlides = hidden_code
                po_set["PrintHiddenSlides"] = True
            except Exception as e:  # noqa: BLE001
                logger.warning(f"{label}: PrintOptions.PrintHiddenSlides 设置失败: {e}")

        # 逐项记账：WPS 的导出靠 PrintOptions（setter 失败就记 False，不假装生效）；
        # PowerPoint 的 OutputType/HandoutOrder 由导出参数控制（参数传了即算生效）。
        if engine == "wps":
            applied["layout"] = bool(po_set["OutputType"])
        else:
            applied["layout"] = True
        if layout == "handouts":
            if engine == "wps":
                applied["slides_per_page"] = bool(po_set["OutputType"])
                applied["handout_order"] = bool(po_set["OutputType"] and po_set["HandoutOrder"])
            else:
                applied["slides_per_page"] = True
                applied["handout_order"] = True

        # 隐藏页：PowerPoint 导出恒不含隐藏页（PrintHiddenSlides 参数/属性都不起作用）⇒
        # 在**临时副本**里把隐藏页取消隐藏再导出（源文件不动）；WPS 由 PrintOptions 控制。
        if layout in ("slides", "handouts", "notes"):
            if engine == "powerpoint":
                _unhide_failed = False
                if hidden:
                    unhidden = 0
                    for i in range(1, slide_count + 1):
                        try:
                            sl = pres.Slides(i)
                            if int(sl.SlideShowTransition.Hidden) != 0:
                                sl.SlideShowTransition.Hidden = 0
                                unhidden += 1
                        except Exception as e:  # noqa: BLE001
                            _unhide_failed = True
                            logger.warning(f"PowerPoint: 取消第 {i} 页隐藏失败（打印隐藏页可能不完整）: {e}")
                    if unhidden:
                        logger.info(f"PowerPoint: 已临时取消 {unhidden} 张隐藏幻灯片（仅本次导出的副本）")
                applied["print_hidden"] = (not hidden) or (not _unhide_failed)
            else:
                applied["print_hidden"] = (not hidden) or bool(po_set["PrintHiddenSlides"])
            # 幻灯片加框：PowerPoint 的导出接口忽略 FrameSlides（像素级实测无差异）⇒ 导出后
            # 由 _frame_slides_in_pdf 补画（下面改写结果）；WPS 由 PrintOptions.FrameSlides 原生生效。
            if engine == "wps":
                applied["frame_slides"] = (not frame) or bool(po_set["FrameSlides"])
            else:
                applied["frame_slides"] = not frame

        try:
            pres.ExportAsFixedFormat(
                abs_out, 2, 2,                     # Path, ppFixedFormatTypePDF
                -1 if frame else 0,                # FrameSlides
                order_code, ot,                    # HandoutOrder, OutputType
                hidden_code,                       # PrintHiddenSlides
                None, 1, "",                       # PrintRange(None=全部), RangeType(ppPrintAll), SlideShowName
                False, True, True, True, False)    # IncludeDocProperties, KeepIRMSettings, DocStructureTags,
                                                   # BitmapMissingFonts, UseISO19005_1
        except Exception as e:
            raise PptExportError(f"{label} ExportAsFixedFormat 失败: {e}") from e

        if not os.path.isfile(abs_out) or os.path.getsize(abs_out) <= 0:
            raise PptExportError(f"{label} 报告成功但没有生成 PDF: {os.path.basename(abs_src)}")

        if engine == "powerpoint" and layout in ("slides", "handouts", "notes") and frame:
            ok_frame = _frame_slides_in_pdf(abs_out, slide_aspect, layout)
            applied["frame_slides"] = bool(ok_frame)
            if not ok_frame:
                logger.warning(
                    "PowerPoint: 幻灯片加框未生效（未能在导出的 PDF 里识别出幻灯片区域）")

        logger.info(
            f"{label} → PDF 完成: {describe_print_options(options)}，"
            f"幻灯片 {slide_count} 张，耗时 {time.time() - t0:.2f}s")
        return ExportResult(
            engine=engine, pdf_path=abs_out, slide_count=slide_count,
            layout=layout, fallback=(engine == "libreoffice"), hardened=hardened,
            elapsed=time.time() - t0, print_options=dict(options or {}),
            options_applied={k: bool(v) for k, v in applied.items()})
    finally:
        if pres is not None:
            try:
                pres.Close()   # SaveChanges=False（Close 不带参数 = 不保存）
            except Exception as e:  # noqa: BLE001
                logger.debug(f"{label}: 关闭演示文稿失败（忽略）: {e}")
        if app is not None:
            try:
                app.Quit()
            except Exception as e:  # noqa: BLE001
                logger.debug(f"{label}: Quit 失败（忽略）: {e}")
            if not _wait_pid_exit(pid):
                _img = _pid_image_name(pid)
                if _img in _APP_IMAGES.get(engine, ()):
                    logger.warning(
                        f"{label} 实例退出超时（PID {pid} / {_img}），强制结束我们自己启动的实例")
                    if not _terminate_pid(pid) or not _wait_pid_exit(pid, timeout=3.0):
                        logger.warning(f"{label} 实例仍存活（PID {pid}），请手工检查任务管理器")
                else:
                    logger.warning(
                        f"{label} 实例退出超时（PID {pid} / {_img or '进程名未知'}），"
                        "进程名对不上，不做强制结束，请手工检查任务管理器")
        try:
            converter._com_uninitialize_quietly()
        except Exception:  # noqa: BLE001
            pass


def _export_with_libreoffice(abs_src: str, abs_out: str, print_options=None) -> ExportResult:
    """LibreOffice 兜底：只导出整页幻灯片；带版式选项时明写「设置未生效」。"""
    options = normalize_print_options(print_options)
    eff = _effective_options(options)
    base = _effective_options(None)
    applied = {k: (v == base.get(k)) for k, v in eff.items()}
    if not all(applied.values()):
        logger.warning(
            "LibreOffice 兜底只支持整页幻灯片：演示文稿版式/讲义设置未生效，"
            f"本次按每页 1 张幻灯片导出（{describe_print_options(options)}）。"
            "若必须按此版式出纸，请安装 Microsoft PowerPoint 或 WPS Office。"
            f" ({os.path.basename(abs_src)})")
    import converter  # noqa: PLC0415
    converter._convert_office_via_libreoffice(abs_src, abs_out)
    if not os.path.isfile(abs_out) or os.path.getsize(abs_out) <= 0:
        raise PptExportError(f"LibreOffice 没有生成 PDF: {os.path.basename(abs_src)}")
    return ExportResult(engine="libreoffice", pdf_path=abs_out, fallback=True,
                        print_options=dict(options or {}),
                        options_applied={k: bool(v) for k, v in applied.items()})


def _engine_chain(prefer_engine: str = "") -> list[str]:
    order = list(ENGINE_ORDER)
    prefer = str(prefer_engine or "")
    if prefer and prefer in order:
        order = [prefer] + [e for e in order if e != prefer]
    return order


def export_to_pdf(file_path: str, output_pdf: str | None = None, *,
                  from_cloud: bool = False, allow_cloud_com: bool = False,
                  prefer_engine: str = "", print_options=None,
                  engine: str = "") -> ExportResult:
    """演示文稿 → PDF（PowerPoint → WPS 演示 → LibreOffice 兜底）。

    Args:
        file_path: 源文件（.ppt/.pptx）。**只读**打开，绝不修改它。
        output_pdf: 输出路径；None ⇒ 临时文件（调用方负责删除）。
        from_cloud: 文件来自云端（顾客上传）。True 且未放行 ⇒ **只用 LibreOffice**。
        allow_cloud_com: 「管理员上传」放行位。
        prefer_engine: 首选引擎（"powerpoint"/"wps"/"libreoffice"），其余仍按优先级降级。
        print_options: 版式字典（见模块 docstring）；None ⇒ 每页一张幻灯片（默认）。
        engine: `prefer_engine` 的兼容别名。
    """
    if not os.path.isfile(file_path):
        raise PptExportError(f"文件不存在: {file_path}")
    if not is_ppt(file_path):
        raise PptExportError(f"不是演示文稿文件（ppt/pptx/dps）: {file_path}")

    options = normalize_print_options(print_options)
    prefer = str(prefer_engine or engine or "")

    created_temp = False
    out = output_pdf
    if not out:
        fd, out = tempfile.mkstemp(suffix=".pdf", prefix="_ppt_")
        os.close(fd)
        created_temp = True
    out = os.path.abspath(out)

    validate_ppt(file_path)

    temp_input = ""
    prepared_clean = ""
    try:
        ext = os.path.splitext(file_path)[1].lower()
        fd, temp_input = tempfile.mkstemp(suffix=ext, prefix="_ppt_src_")
        os.close(fd)
        shutil.copy2(file_path, temp_input)
        _strip_motw(temp_input)
        src = temp_input
        if ext == ".pptx":
            try:
                import converter  # noqa: PLC0415
                _clean, _n = converter._strip_zip_external_refs(src, ".pptx")
                if _clean != src:
                    prepared_clean = _clean
                    src = _clean
                    logger.info(
                        f"已剥离 {_n} 处演示文稿外部引用（转换过程不访问外网）"
                        f" ({os.path.basename(file_path)})")
            except Exception as _e:  # noqa: BLE001 —— 加固失败不阻断转换
                logger.warning(f"剥离演示文稿外部引用失败，按原文件转换: {_e}")

        cloud_locked = bool(from_cloud) and not allow_cloud_com
        src_format = ext_of(file_path)
        if cloud_locked:
            order = ["libreoffice"]
            logger.info("引擎选择: LibreOffice（云端来源强制，跳过 PowerPoint/WPS COM 以杜绝宏执行）"
                        f" ({os.path.basename(file_path)})")
        elif src_format == ".dps":
            # .dps 是 WPS 演示原生格式：Microsoft PowerPoint 打不开，跳过它直接 WPS 演示 → LibreOffice
            order = ["libreoffice", "wps"] if prefer == "libreoffice" else ["wps", "libreoffice"]
            logger.info(f"演示文稿引擎链: {' → '.join(engine_label(e) for e in order)}"
                        f"（.dps 为 WPS 演示原生格式，跳过 PowerPoint）"
                        f" ({os.path.basename(file_path)})")
        else:
            order = _engine_chain(prefer)
            if prefer and prefer in ENGINE_ORDER:
                logger.info(f"演示文稿引擎链: {' → '.join(engine_label(e) for e in order)}"
                            f"（首选 {engine_label(prefer)}）"
                            f" ({os.path.basename(file_path)})")

        errors: list[str] = []
        for eng in order:
            if not engine_available(eng):
                logger.info(f"演示文稿引擎 {engine_label(eng)} 不可用，跳过")
                continue
            try:
                if eng == "libreoffice":
                    res = _export_with_libreoffice(src, out, print_options=options)
                else:
                    logger.info(f"引擎选择: {engine_label(eng)}（原生导出，演示文稿版式）"
                                f" ({os.path.basename(file_path)})")
                    res = _export_with_com(eng, src, out, print_options=options,
                                           from_cloud=bool(from_cloud and not cloud_locked))
                _verify_product(out)
                if res.print_options and not res.options_honored:
                    failed = [k for k, ok in res.options_applied.items() if not ok]
                    logger.warning(
                        f"演示文稿版式未全部生效（{res.engine_label}）："
                        f"{', '.join(failed) or '该引擎不支持所选版式'}")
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
            raise PptExportError(
                "没有可用的演示文稿转换引擎：Microsoft PowerPoint / WPS 演示 / LibreOffice 都没找到。\n"
                "请安装 Microsoft PowerPoint 或 WPS Office（推荐，版式与用户预览一致），"
                "或安装 LibreOffice 作为兜底。")
        raise PptExportError("演示文稿转 PDF 失败（已依次尝试 PowerPoint / WPS 演示 / LibreOffice）：\n"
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
                with open(out, "rb") as f:
                    _is_pdf = f.read(5).startswith(b"%PDF")
                if not _is_pdf:
                    os.remove(out)
            except OSError:
                pass
