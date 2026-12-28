# -*- coding: utf-8 -*-
"""
print_watch.py — 外部打印监视（A 档最小版：只检测 + 记账，不阻断出纸）

现场问题：操作员/顾客直接用 Word 等**任意软件**向打印机发作业，绕过本工具 ⇒ 收不到钱。
本模块订阅本机 spooler 的作业事件，把"不是本工具提交的"作业记进账本，界面弹出来让人记账。

三条必须记住的现场事实（2026 实测，别照文档推）：

  ① 本工具自己的作业也必须先排除。做法是**自己提交时给文档名加 SELF_TAG 前缀**
     （pdf_printer.print_pdf 的 StartDoc 前一行），否则自家每一单都会被当成外部打印
     再记一次账（同一笔钱收两遍）。
  ② win32print **没有** FindFirstPrinterChangeNotification，只有 ctypes.WinDLL("winspool.drv")
     里那一个；非提权进程可以订阅，空闲队列 WaitForSingleObject 返回 258(WAIT_TIMEOUT) 即句柄有效。
     实测：pPrinterName=NULL 的"整机订阅"模式返回 INVALID_HANDLE_VALUE(err=6)，**必须按队列名订阅**。
  ③ HP LaserJet 1020 这类主机型驱动的 spooler **从不产生 307（文档完成/页数）**事件，
     只有 800/801/805/842，而且 JOB_INFO_2.TotalPages 常为 0 ⇒ 页数只能三级回落
     （TotalPages → PagesPrinted → 未知），未知时由界面人工补录。
     同机上的 HP MFP M232 能出 307 —— 两种情形都得活，所以下面不假设任何事件一定到来。

设计约束：
  · 监视线程里**绝不碰 Qt**（回调只把 ExternalPrint 交出去，GUI 用 Signal 转发到主线程）。
  · 重活（判定/落盘/去重）全在纯函数与 ExternalPrintStore 里，可离线验收。
  · "拿作业列表"抽成可注入的 enum_jobs(printer)，ctypes 订阅只负责唤醒。
"""

from __future__ import annotations

import csv
import json
import logging
import os
import shutil
import tempfile
import threading
import time
from dataclasses import dataclass, asdict, fields as dataclass_fields
from datetime import datetime
from typing import Any, Callable, Iterable, Optional

from printer_config import calc_cost

try:  # Windows 专属；非 Windows 机器 import 本模块也不能炸（验收可能不在 Windows 跑）
    import ctypes as _ctypes
    from ctypes import wintypes as _wintypes
except Exception:  # pragma: no cover - 仅非 Windows
    _ctypes = None  # type: ignore[assignment]
    _wintypes = None  # type: ignore[assignment]

logger = logging.getLogger(__name__)

# 本工具提交的作业文档名前缀（排除自家作业的唯一依据，见模块头 ①）
SELF_TAG = "HN|"

EXTERNAL_PRINTS_FILENAME = "external_prints.json"
MAX_ENTRIES = 2000                      # 账本上限：超出丢最旧（超出部分早已结账走人）

STATUS_NEW = "new"
STATUS_CONFIRMED = "confirmed"
STATUS_IGNORED = "ignored"
VALID_STATUSES = (STATUS_NEW, STATUS_CONFIRMED, STATUS_IGNORED)

# 收支清算「订单明细」里的人工状态订正（**订单状态**，与上面的监视状态是两回事）：
# 监视状态回答「这条作业算不算一笔账」，订单状态回答「这笔账算不算已打印完成」——
# 结算页的收益/用量口径只认子任务 status='sent'，所以订正成 failed 等状态就等于不计这笔钱。
# 只放**终态**，且必须与云端后端 MANUAL_FIX_STATUSES、settlement.html ORDER_FIXABLE_STATUSES
# 是同一份清单（改成排队中/打印中会被推送与预约调度重新捡起来打印）；
# other/tests/verify_order_status_edit.py 与 verify_external_prints_settlement.py 会红。
# v7.19：timeout 也在内（超时单只有操作员知道到底出没出纸；页面菜单也列出它，
# 账本这层不认的话点下来就是 ValueError）。
MANUAL_STATUSES = ("sent", "failed", "abandoned", "canceled", "rejected", "timeout")

# 结算页「类型」列的人工归类（接单 / 自打）。只有两种，且与云端 MANUAL_FIX_ORDER_TYPES
# （mobile_apps/printer-backend/app.py）和前端 ORDER_FIXABLE_TYPES 同一份清单：
# 自打（self）= 不计入收益，改错就是账目错，所以它和状态共用同一把 🔒。
MANUAL_ORDER_TYPES = ("receive", "self")

SOURCE_AUTO = "auto"                    # 驱动/spooler 自己报的页数
SOURCE_CONFIRMED = "confirmed"          # 人工补录
SOURCE_UNKNOWN = "unknown"              # 谁也报不出来（1020 打满页数时的常态）

DUPLEX_ON, DUPLEX_OFF, DUPLEX_UNKNOWN = "on", "off", ""
COLOR_UNKNOWN, COLOR_MONO, COLOR_COLOR = 0, 1, 2

# 一条作业在队列里挂这么久还没被扫到，多半是卡住的陈年行（重启后 spooler 残留），
# 记进账本只会把昨天的账重复记一遍 ⇒ 判 stale 只记日志不记账。
STALE_AFTER_SEC = 48 * 3600

# ── 假脱机（spooling）阶段的两个字段都不可信，必须先跳过、下一轮再看 ──
#
# 2026-10-30 实测（HP LaserJet 1020，本工具自己的 GDI 作业）：
#   Status=0x0008（SPOOLING）时  pDocument='本地下层文档'  TotalPages=0  Size=0
#   Status=0x2010（PRINTING|RETAINED）时  pDocument='HN|hn_selftag_probe3.pdf'  TotalPages=3
# ⇒ 作业刚进队的那 1 秒里，spooler 还没有我们在 StartDoc 里给的文档名，页数也没落地。
# 判「是不是自家作业」只认文档名（SELF_TAG），这个时间窗里过滤必然失效 ——
# 现场后果是 2026-10-30 13:09:14 与 14:04:41 两条自家作业被记成外部打印（重复收费 0.90 元）。
# 所以：还在 SPOOLING 的作业本轮不判，等它进 PRINTING 再扫（名字/页数那时才是真的）。
JOB_STATUS_SPOOLING = 0x0008

# Windows 给「没有文档名的作业」的占位串（中文/英文系统各一份）。出现它说明名字还没落地，
# 或确实是某个老程序没调 StartDoc 名字 —— 前者靠 SPOOLING 位挡住，后者照记（页数人工补）。
PLACEHOLDER_TITLES = frozenset({
    "本地下层文档",
    "Local Downlevel Document",
})

# PRINTER_CHANGE_* 位（winspool.h）。只用与"作业"有关的三位：新增/修改（页数在修改里过来）/删除。
PRINTER_CHANGE_ADD_JOB = 0x00000100
PRINTER_CHANGE_SET_JOB = 0x00000200
PRINTER_CHANGE_DELETE_JOB = 0x00000400
WATCH_FLAGS = PRINTER_CHANGE_ADD_JOB | PRINTER_CHANGE_SET_JOB | PRINTER_CHANGE_DELETE_JOB

WAIT_SLICE_MS = 2000                    # 单次等待上限：到点也照扫一遍（事件可能永远不来，见模块头 ③）

CSV_HEADERS = ["时间", "打印机", "文档", "用户", "页数", "页数来源",
               "单双面", "彩色", "份数", "金额", "状态"]

STATUS_LABELS = {STATUS_NEW: "待处理", STATUS_CONFIRMED: "已确认", STATUS_IGNORED: "已忽略"}
SOURCE_LABELS = {SOURCE_AUTO: "自动", SOURCE_CONFIRMED: "人工", SOURCE_UNKNOWN: "未知"}


# ══════════════════════════════════════════════════════════════════
# 自家作业标记
# ══════════════════════════════════════════════════════════════════

def tag_self_title(title: str) -> str:
    """给本工具提交的作业文档名加前缀（幂等：已经带前缀不再叠一层）。"""
    text = str(title or "")
    return text if text.startswith(SELF_TAG) else SELF_TAG + text


def is_self_title(title: str) -> bool:
    return str(title or "").startswith(SELF_TAG)


def is_spooling(job: Any) -> bool:
    """作业是否还在假脱机阶段（此时文档名与页数都还没落地，见 JOB_STATUS_SPOOLING）。

    `Status` 缺字段/不是整数 ⇒ 当作"不在假脱机"，保持旧行为（宁可多记一条让人忽略，
    也不能因为读不到状态位就永远不记账 —— 那才是真漏钱）。
    """
    return bool(_as_int(job_get(job, "Status"), 0) & JOB_STATUS_SPOOLING)


def is_placeholder_title(title: str) -> bool:
    """是不是 Windows「无文档名作业」的占位串（本地下层文档 / Local Downlevel Document）。"""
    return str(title or "").strip() in PLACEHOLDER_TITLES


# TTL 内登记的作业名也按自家作业跳过（见 note_self_job 的注释解释代价）
SELF_TITLE_TTL_SEC = 20 * 60

_self_title_lock = threading.Lock()
_self_title_until: dict[str, float] = {}


def note_self_job(title: str, ttl: Optional[float] = None) -> None:
    """登记「本工具即将提交的作业名」，TTL 内按自家作业跳过。

    存在的唯一理由：**SumatraPDF 兜底路径**（原生 GDI 失败才降级过去）是它自己起 StartDoc，
    作业名取自 PDF 文件名，我们插不进 SELF_TAG 前缀 —— 不登记就会被当成外部打印再收一遍钱。
    代价必须写清楚：TTL 内若有外部程序打印**同名**文件，会被当成自家作业漏记。
    因此跳过时留日志（"跳过自家作业"），不是静默丢弃；TTL 也刻意短（20 分钟）。
    """
    text = str(title or "").strip()
    if not text:
        return
    until = time.time() + float(SELF_TITLE_TTL_SEC if ttl is None else ttl)
    with _self_title_lock:
        _self_title_until[text] = until
        base = os.path.basename(text)
        if base:
            _self_title_until[base] = until


def recent_self_titles() -> set[str]:
    """未过期的自家作业名（顺带清掉过期项，注册表不会无限长）。

    **每轮扫描都要重取**：Sumatra 兜底是运行中临时登记的，构造监视器时算一次会漏掉它。
    """
    now = time.time()
    with _self_title_lock:
        for key in [k for k, until in _self_title_until.items() if until <= now]:
            _self_title_until.pop(key, None)
        return set(_self_title_until)


# ══════════════════════════════════════════════════════════════════
# JOB_INFO_2 取值（dict 是 pywin32 的形状，属性访问留给测试里的假对象）
# ══════════════════════════════════════════════════════════════════

def job_get(job: Any, key: str, default: Any = None) -> Any:
    """取作业字段：优先 dict 键，其次对象属性（两种都容错，缺键不抛）。"""
    if isinstance(job, dict):
        return job.get(key, default)
    return getattr(job, key, default)


def _as_int(value: Any, default: int = 0) -> int:
    try:
        if value is None:
            return default
        # 🟠 2026-11-19 实机（HP LaserJet 1020 + pywin32，源码版探针实测）：EnumJobs 的
        # `Submitted` 给的是 **pywintypes.datetime**，不是 int —— 直接 int() 抛 TypeError，
        # 于是 submitted 恒为 0，作业身份退化成 (printer, job_id)：JobId 一旦在 spooler
        # 会话间撞号（11-18 现场 12/13 与 11-13 历史撞号），整批打印就被当 duplicate 静默
        # 丢掉。datetime（含 pywintypes.datetime 子类）走 timestamp()，其余仍按数字解析。
        if hasattr(value, "timestamp"):
            return int(float(value.timestamp()))
        return int(value)
    except (TypeError, ValueError, OSError, OverflowError):
        return default


def devmode_of(job: Any) -> Any:
    """pDevMode → DEVMODE（dict 或 pywin32 的 PyDEVMODE 对象）；没有就返回 {}。

    ⚠ 真机上 pywin32 的 EnumJobs(level 2) / GetPrinter(level 2) 给的是 **PyDEVMODEW 对象**
    （属性访问），**不是 dict** —— 2026-10-28 实测：只认 dict 的写法让单双面/彩色/份数在实机上
    永远是「待确认/未知」（日志四条检测全是"待确认"，账本里的值全是人工补录的），而验收脚本的
    假作业是 dict，所以从没红过。两种形状都得认。
    """
    dm = job_get(job, "pDevMode")
    if dm is None:
        return {}
    if isinstance(dm, dict):
        return dm
    # PyDEVMODE 之类"带属性的 DEVMODE"：只认它确实长得像 DEVMODE（别把裸指针当对象用）
    if any(hasattr(dm, key) for key in ("Duplex", "Color", "Copies")):
        return dm
    return {}


def devmode_get(dm: Any, key: str, default: Any = None) -> Any:
    """从 DEVMODE 取一个字段：dict 走键、PyDEVMODE 走属性，取不到/读崩都给 default。"""
    if isinstance(dm, dict):
        return dm.get(key, default)
    try:
        return getattr(dm, key, default)
    except Exception:
        return default


def devmode_debug(job: Any) -> str:
    """一行诊断：原始 DEVMODE 的形状 + 三个关键字段。

    现场只有这一行能区分"驱动没写"与"我们没读"——两者在界面上都显示「待确认」。
    """
    dm = job_get(job, "pDevMode")
    if dm is None:
        return "pDevMode=None"
    shape = "dict" if isinstance(dm, dict) else type(dm).__name__
    return (f"pDevMode={shape} Duplex={devmode_get(dm, 'Duplex')!r} "
            f"Color={devmode_get(dm, 'Color')!r} Copies={devmode_get(dm, 'Copies')!r}")


def normalize_duplex(pages: int, duplex: str) -> str:
    """页数已知且只剩 1 页 ⇒ 一律按单面。

    1 页物理上只有一个面可印，驱动收下 Duplex=2 也是空操作 —— 与打印管线「有效页数 == 1 一律按单面」
    的单页硬闸门同一条口径（pdf_printer 三层闸门里的最外层）。**页数未知(<=0)时不动**：那是真不知道，
    不是 1 页，绝不猜。
    """
    if _as_int(pages, 0) == 1 and str(duplex or "") == DUPLEX_ON:
        return DUPLEX_OFF
    return str(duplex or "")


def duplex_mode_of(job: Any) -> str:
    """DEVMODE.Duplex → calc_cost 认的 "on"/"off"；**取不到就返回 ""，绝不猜**。

    为什么不能猜：Duplex=2/3 是双面（2 页 1 张，按 duplex_price 计），1 是单面
    （1 页 1 张，按 simplex_price 计）。猜错的后果是把双面单按单面收（顾客少付）
    或反过来（多收钱），两者都比"显示待确认"更坏。
    """
    dm = devmode_of(job)
    raw = devmode_get(dm, "Duplex")
    if raw is None:
        return DUPLEX_UNKNOWN
    value = _as_int(raw, 0)
    if value == 1:
        return DUPLEX_OFF
    if value in (2, 3):
        return DUPLEX_ON
    return DUPLEX_UNKNOWN


def color_of(job: Any) -> int:
    """DEVMODE.Color：1 单色 / 2 彩色，其余（缺键/怪值）= 未知。"""
    dm = devmode_of(job)
    raw = devmode_get(dm, "Color")
    if raw is None:
        return COLOR_UNKNOWN
    value = _as_int(raw, 0)
    return value if value in (COLOR_MONO, COLOR_COLOR) else COLOR_UNKNOWN


def copies_of(job: Any) -> int:
    dm = devmode_of(job)
    n = _as_int(devmode_get(dm, "Copies"), 0)
    return n if n > 0 else 1


def decide_pages(job: Any) -> tuple[int, str]:
    """页数三级回落：TotalPages → PagesPrinted → 未知（0）。返回 (pages, source)。

    1020 这类主机型驱动 TotalPages 常为 0；PagesPrinted 是"已印面数"，在作业还在队列里
    时可能只到一半 —— 但它比 0 有用得多，且作业被 DELETE 事件扫到时通常已是终值。
    两个都为 0 时**不许拿 1 页糊过去**：交给界面人工补录（source="unknown"）。
    """
    total = _as_int(job_get(job, "TotalPages"), 0)
    if total > 0:
        return total, SOURCE_AUTO
    printed = _as_int(job_get(job, "PagesPrinted"), 0)
    if printed > 0:
        return printed, SOURCE_AUTO
    return 0, SOURCE_UNKNOWN


def job_detected_at(job: Any, now: Optional[datetime] = None) -> str:
    """检测时刻（本地时间 ISO 秒）。优先用 spooler 的 Submitted，让同一作业每次扫到都同一时刻
    —— 账本按 (printer, job_id, detected_at) 去重，时刻漂移就会重复记账。"""
    now = now or datetime.now()
    submitted = _as_int(job_get(job, "Submitted"), 0)
    if submitted > 0:
        try:
            return datetime.fromtimestamp(submitted).strftime("%Y-%m-%d %H:%M:%S")
        except (OverflowError, OSError, ValueError):
            pass
    return now.strftime("%Y-%m-%d %H:%M:%S")


def printer_of(job: Any, fallback: str = "") -> str:
    name = str(job_get(job, "pPrinterName", "") or "").strip()
    return name or str(fallback or "").strip()


# ══════════════════════════════════════════════════════════════════
# 数据模型
# ══════════════════════════════════════════════════════════════════

@dataclass
class ExternalPrint:
    job_id: int = 0
    printer: str = ""
    document: str = ""
    user: str = ""
    pages: int = 0
    pages_source: str = SOURCE_UNKNOWN
    duplex: str = DUPLEX_UNKNOWN          # "on"/"off"/""（"" = DEVMODE 里没有或不认识，待人工确认）
    # v7.19（L1-4）：「封面单独打印」的页（如 "1,3"），这些页双面模式下也各占 1 张单面纸。
    # spooler 拿不到这个信息（它只知道总页数与单双面），由操作员在结算页补录后回写；
    # 默认 "" = 老口径（整份按单双面摊纸），旧账本行读进来也不会崩。
    simplex_pages: str = ""
    color: int = COLOR_UNKNOWN
    copies: int = 1
    size_bytes: int = 0
    detected_at: str = ""
    # spooler 的 Submitted（unix 秒；0 = 老账本行或驱动没填）。JobId 只在一次 spooler 会话内
    # 唯一 —— spooler 重启/打印机重连后从 1 重新编号，所以「作业身份」必须带上它。
    # 2026-11-18 现场：昨夜外部打印的两单拿到 JobId 12/13，与 11-13 的两条历史行撞号，
    # 被当 duplicate 静默丢弃（账本一整天没进一条，日志连一行都没有）。
    submitted: int = 0
    printer_virtual: bool = False
    status: str = STATUS_NEW
    # 人工订正过的**订单状态**（"" = 没订正过，展示时按 sent 处理）。
    # 与 status 正交：status 管监视流程（待处理/已确认/已忽略），这里管结算口径。
    manual_status: str = ""
    manual_status_by: str = ""            # 标记人（结算页成员名单里的名字）
    manual_status_at: str = ""            # 订正时间（服务器本地时间，ISO 秒级）
    # 结算页对**外部监视单**的人工归类（2026-11-13 用户要求：本地监视的任务也要能调
    # 「用户」「类型」两列）。与 manual_status 正交：那一个管结算状态，这两个管
    #「这单记在谁名下」（账本里没有账号，只存展示名）与「接单 / 自打」。
    manual_owner: str = ""
    manual_type: str = ""                 # "receive"/"self"，"" = 没调过（按接单算）

    def key(self) -> tuple[str, int, str]:
        return (self.printer, int(self.job_id), self.detected_at)

    def job_key(self) -> tuple[str, int]:
        return (self.printer, int(self.job_id))

    def identity(self) -> tuple[str, int, int]:
        """作业身份（去重口径）：(printer, job_id, submitted)。

        JobId 不是作业身份 —— spooler 重启后从 1 重新编号，撞上历史行就会被当 duplicate
        静默丢掉。老账本行没有 submitted（读进来是 0），因此老行永远不会挡住新作业
        （新作业的 Submitted 是真实 unix 秒，> 0）。
        """
        return (self.printer, int(self.job_id), int(self.submitted or 0))

    def to_dict(self) -> dict:
        return asdict(self)

    @classmethod
    def from_dict(cls, data: Any) -> Optional["ExternalPrint"]:
        """坏行返回 None（跳过），绝不让一整份账本因一条脏数据读不出来。"""
        if not isinstance(data, dict):
            return None
        names = {f.name for f in dataclass_fields(cls)}
        kwargs = {k: v for k, v in data.items() if k in names}
        try:
            item = cls(**kwargs)
        except (TypeError, ValueError):
            return None
        item.job_id = _as_int(item.job_id, 0)
        item.pages = _as_int(item.pages, 0)
        item.copies = _as_int(item.copies, 0) or 1
        item.size_bytes = _as_int(item.size_bytes, 0)
        item.printer = str(item.printer or "")
        item.document = str(item.document or "")
        item.user = str(item.user or "")
        item.detected_at = str(item.detected_at or "")
        item.submitted = _as_int(item.submitted, 0)
        item.pages_source = str(item.pages_source or SOURCE_UNKNOWN)
        if item.pages_source not in (SOURCE_AUTO, SOURCE_CONFIRMED, SOURCE_UNKNOWN):
            item.pages_source = SOURCE_UNKNOWN
        item.duplex = str(item.duplex or DUPLEX_UNKNOWN)
        if item.duplex not in (DUPLEX_ON, DUPLEX_OFF, DUPLEX_UNKNOWN):
            item.duplex = DUPLEX_UNKNOWN
        # 单面页串只做字符串兜底：计价时由 calc_cost 走同一份解析（不在这里再写一份）
        item.simplex_pages = str(item.simplex_pages or "")
        # 旧账本里「1 页 + 双面」的历史记录同样按单面显示（写入路径已在 build_external/_mutate 归一）
        item.duplex = normalize_duplex(item.pages, item.duplex)
        if item.color not in (COLOR_UNKNOWN, COLOR_MONO, COLOR_COLOR):
            item.color = COLOR_UNKNOWN
        if item.status not in VALID_STATUSES:
            item.status = STATUS_NEW
        # 订正状态只认白名单里的终态：账本被手改/旧版本写入脏值时一律当「没订正过」，
        # 绝不让一个来路不明的状态流到结算口径里
        item.manual_status = str(item.manual_status or "")
        if item.manual_status not in MANUAL_STATUSES:
            item.manual_status = ""
        item.manual_status_by = str(item.manual_status_by or "")
        item.manual_status_at = str(item.manual_status_at or "")
        # 人工归类的脏值同样兜底：账本被手改/旧版本写入时不能让它流进结算口径
        item.manual_owner = str(item.manual_owner or "").strip()
        item.manual_type = str(item.manual_type or "")
        if item.manual_type not in MANUAL_ORDER_TYPES:
            item.manual_type = ""
        item.printer_virtual = bool(item.printer_virtual)
        return item


# ══════════════════════════════════════════════════════════════════
# 金额（与 print_config 的计费同口径，单价一律由调用方从配置对象传进来）
# ══════════════════════════════════════════════════════════════════

def amount_for(item: ExternalPrint, simplex_price: float, duplex_price: float) -> Optional[float]:
    """外部打印的金额。**None = 算不出来**（页数未知或单双面未确认），不是 0。

    口径与 print_config.calc_cost 完全一致（按张计费：单面 1 页 1 张 × simplex_price；
    双面 2 页 1 张 × duplex_price + 余数 1 张 × simplex_price），所以这里直接调它，
    不另写一份。单价必须由调用方从 PrinterConfig 取（config.simplex_price / duplex_price）——
    硬编码默认值会让"配置改了价、账本金额不跟着变"。
    v7.19（L1-4）：simplex_pages 必须透传 —— 否则「封面单独打印」的单会被当成整份双面，
    账面金额低于实际出纸（page_range 外部打印拿不到，整份即全部页，正好留空）。
    """
    pages = _as_int(getattr(item, "pages", 0), 0)
    if pages <= 0 or str(getattr(item, "duplex", "") or "") not in (DUPLEX_ON, DUPLEX_OFF):
        return None
    copies = _as_int(getattr(item, "copies", 1), 1) or 1
    cost, _formula = calc_cost(pages, copies, str(item.duplex),
                               simplex_price=float(simplex_price),
                               duplex_price=float(duplex_price),
                               simplex_pages=str(getattr(item, "simplex_pages", "") or ""))
    return round(float(cost), 2)


def auto_confirmable(item: ExternalPrint) -> bool:
    """页数与单双面都拿到了 ⇒ 可以直接记为「已确认」，不必等人点「标记已处理」。

    2026-10-29 用户口径：能自动拿到准确页数和单双面就自动记账，只有拿不到时才弹补录框、
    再由人工在账本里点。判据与 amount_for 是同一件事的两面 —— 金额算得出来就说明这笔账
    没有歧义，人工确认只是重复劳动；缺一个就返回 False，照旧走人工。
    不看 pages_source：人工补录的页数同样算"准确"（那更准）。
    """
    pages = _as_int(getattr(item, "pages", 0), 0)
    return pages > 0 and str(getattr(item, "duplex", "") or "") in (DUPLEX_ON, DUPLEX_OFF)


def duplex_label(duplex: str) -> str:
    return {DUPLEX_ON: "双面", DUPLEX_OFF: "单面"}.get(str(duplex or ""), "待确认")


def color_label(color: int) -> str:
    return {COLOR_MONO: "黑白", COLOR_COLOR: "彩色"}.get(int(color or 0), "未知")


# ══════════════════════════════════════════════════════════════════
# 判定：这条作业要不要记账
# ══════════════════════════════════════════════════════════════════

_virtual_check_cached: Optional[Callable[[str], bool]] = None


def _default_virtual_check(printer: str) -> bool:
    """虚拟打印机判定复用 pdf_printer.is_virtual_printer（唯一真相，别在本模块另写一份）。

    延迟导入原因：pdf_printer 会拉起 PyMuPDF/PIL/win32print（重），而 print_watch 又要被
    pdf_printer 反向导入（tag_self_title）—— 模块级互相 import 就成环了。
    导入失败一律当"真实打印机"：多记一条账本行可以人工忽略，漏记就是漏了钱。
    """
    global _virtual_check_cached
    if _virtual_check_cached is None:
        try:
            from pdf_printer import is_virtual_printer as _ivp
            _virtual_check_cached = _ivp
        except Exception as e:            # pragma: no cover - 依赖缺失/循环导入
            logger.warning(f"外部打印监视：拿不到虚拟打印机判定（{e}），按真实打印机处理")
            _virtual_check_cached = lambda _name: False
    return bool(_virtual_check_cached(printer))


def should_record(job: Any, self_titles: Iterable[str] = (), now: Optional[datetime] = None,
                  *, known_keys: Iterable[tuple] = (),
                  virtual_check: Optional[Callable[[str], bool]] = None,
                  printer: str = "") -> tuple[bool, str]:
    """纯函数：这条作业要不要记账。返回 (要不要记, 原因)。

    原因取值：ok / self（自家作业）/ virtual（虚拟打印机）/ duplicate（已在账本）/
             stale（陈年残留）/ no_id（没有 JobId）/ spooling（还在假脱机，本轮先不判）。

    self_titles 是"本工具提交过的文档名"集合（调用方传 pdf_printer 实际用的标题）；
    正常情况下 SELF_TAG 前缀已经足够，这一份是给"标题被驱动改写/旧版没加前缀"兜底的。

    spooling：见 JOB_STATUS_SPOOLING —— 这一阶段 pDocument 还是「本地下层文档」占位串、
    TotalPages 还是 0，判自家/判页数都会错，所以**本轮先跳过**，等作业进 PRINTING 再判。

    known_keys 是账本里的**作业身份**三元组 (printer, job_id, submitted)（老调用方只给
    二元组时按旧口径兜底，见函数体的 submitted<=0 分支）。
    """
    now = now or datetime.now()
    job_id = _as_int(job_get(job, "JobId"), 0)
    if job_id <= 0:
        return False, "no_id"
    if is_spooling(job):
        return False, "spooling"
    title = str(job_get(job, "pDocument", "") or "")
    if is_self_title(title) or (title and title in set(self_titles or ())):
        return False, "self"
    name = printer_of(job, printer)
    check = virtual_check or _default_virtual_check
    try:
        if name and check(name):
            return False, "virtual"
    except Exception as e:                # 判定本身出错不能把整条作业吞掉
        logger.warning(f"外部打印监视：虚拟打印机判定异常（{name}）: {e}")
    known = set(known_keys or ())
    submitted = _as_int(job_get(job, "Submitted"), 0)
    # 去重按**作业身份**判：(printer, job_id, submitted)。只比 (printer, job_id) 会被
    # spooler 重启后的 JobId 复用骗到（历史行挡住新作业 ⇒ 静默漏记，2026-11-18 现场）。
    if (name, job_id, submitted) in known:
        return False, "duplicate"
    if submitted <= 0 and (name, job_id) in known:
        # 驱动没给 Submitted（拿不到真实身份）时退回旧口径：宁可漏记也不能同一作业记两遍
        return False, "duplicate"
    if submitted > 0:
        try:
            if (now - datetime.fromtimestamp(submitted)).total_seconds() > STALE_AFTER_SEC:
                return False, "stale"
        except (OverflowError, OSError, ValueError):
            pass
    return True, "ok"


def build_external(job: Any, now: Optional[datetime] = None, *,
                   printer: str = "", virtual: Optional[bool] = None,
                   self_titles: Iterable[str] = (),
                   virtual_check: Optional[Callable[[str], bool]] = None) -> ExternalPrint:
    """JOB_INFO_2 → ExternalPrint（页数走三级回落，字段缺一个也不抛）。"""
    name = printer_of(job, printer)
    pages, source = decide_pages(job)
    if virtual is None:
        check = virtual_check or _default_virtual_check
        try:
            virtual = bool(name) and bool(check(name))
        except Exception:
            virtual = False
    return ExternalPrint(
        job_id=_as_int(job_get(job, "JobId"), 0),
        printer=name,
        document=str(job_get(job, "pDocument", "") or ""),
        user=str(job_get(job, "pUserName", "") or ""),
        pages=pages,
        pages_source=source,
        duplex=normalize_duplex(pages, duplex_mode_of(job)),   # 1 页 ⇒ 单面（与单页硬闸门同口径）
        color=color_of(job),
        copies=copies_of(job),
        size_bytes=_as_int(job_get(job, "Size"), 0),
        detected_at=job_detected_at(job, now),
        submitted=_as_int(job_get(job, "Submitted"), 0),
        printer_virtual=bool(virtual),
        status=STATUS_NEW,
    )


# ══════════════════════════════════════════════════════════════════
# 账本
# ══════════════════════════════════════════════════════════════════

def default_store_path() -> str:
    """账本默认位置：与 print_config.json **同一个目录**（%APPDATA%\\HN打印工具\\）。

    刻意与 printer_config 走同一份 paths 推导：换用户/换 APPDATA 时两处不会分家。
    """
    try:
        import paths as _paths                 # local_print_tool/paths.py（printer_config 用的同一份）
        return os.path.join(os.path.dirname(_paths.config_path()), EXTERNAL_PRINTS_FILENAME)
    except Exception as e:                     # pragma: no cover - 只在国内路径推导失败时走到
        logger.warning(f"外部打印监视：路径推导失败（{e}），回落 %APPDATA%")
        base = os.environ.get("APPDATA") or os.path.expanduser("~")
        return os.path.join(base, "HN打印工具", EXTERNAL_PRINTS_FILENAME)


def _atomic_write_json(path: str, data: Any) -> None:
    """同目录临时文件 + os.replace：写一半断电也不会留下半截 JSON。"""
    directory = os.path.dirname(path) or "."
    os.makedirs(directory, exist_ok=True)
    fd, tmp_path = tempfile.mkstemp(dir=directory, suffix=".tmp")
    try:
        with os.fdopen(fd, "w", encoding="utf-8") as f:
            json.dump(data, f, ensure_ascii=False, indent=2)
        os.replace(tmp_path, path)
    except Exception:
        try:
            os.remove(tmp_path)
        except OSError:
            pass
        raise


_STORE_LOCKS: dict[str, threading.RLock] = {}
_STORE_LOCKS_GUARD = threading.Lock()


def _shared_store_lock(path: str) -> threading.RLock:
    """同一账本路径共用一个可重入锁（跨 ExternalPrintStore 实例）。"""
    key = os.path.normcase(os.path.abspath(str(path or "")))
    with _STORE_LOCKS_GUARD:
        lock = _STORE_LOCKS.get(key)
        if lock is None:
            lock = threading.RLock()
            _STORE_LOCKS[key] = lock
        return lock


class ExternalPrintStore:
    """外部打印账本（%APPDATA%\\HN打印工具\\external_prints.json）。

    测试一律传临时路径 —— 本类**绝不**在构造时自己决定写到真实 %APPDATA%。
    """

    def __init__(self, path: str = ""):
        self.path = str(path or "") or default_store_path()
        self._items: list[ExternalPrint] = []
        self._loaded = False
        # 2026-12-28 审查 Y9：同一账本文件可能被多个实例同时写（主窗口/监视线程 + stats_server
        # 每个 HTTP 请求新建实例）。锁必须按账本路径共享，否则 A 的旧快照会整份覆盖 B 新追加的行。
        self._lock = _shared_store_lock(self.path)

    # ── 读 ──

    def load(self, force: bool = False) -> list[ExternalPrint]:
        with self._lock:
            if self._loaded and not force:
                return list(self._items)
            self._items = self._read_file()
            self._loaded = True
            return list(self._items)

    def _read_file(self) -> list[ExternalPrint]:
        if not os.path.exists(self.path):
            return []
        try:
            with open(self.path, "r", encoding="utf-8") as f:
                raw = json.load(f)
        except (OSError, ValueError, UnicodeDecodeError) as e:
            # 坏文件留证据（.corrupt 副本）但**不阻塞监视**：读不出来就当空账本继续记账，
            # 下一轮写盘会生成干净文件。半截 JSON（断电/并发写）是最常见的现场形态。
            logger.warning(f"外部打印账本损坏，已保留 .corrupt 副本并从空账本继续: {e}")
            try:
                shutil.copy2(self.path, self.path + ".corrupt")
            except OSError:
                pass
            return []
        if isinstance(raw, dict) and isinstance(raw.get("items"), list):
            raw = raw["items"]       # 兼容手工整理成 {"items": [...]} 的形态
        if not isinstance(raw, list):
            logger.warning("外部打印账本根节点不是列表，当作空账本")
            return []
        items: list[ExternalPrint] = []
        seen: set[tuple[str, int, str]] = set()
        for row in raw:
            item = ExternalPrint.from_dict(row)
            if item is None or item.key() in seen:
                continue
            seen.add(item.key())
            items.append(item)
        return items[-MAX_ENTRIES:]

    def items(self) -> list[ExternalPrint]:
        return self.load()

    def __len__(self) -> int:
        return len(self.load())

    def known_job_keys(self) -> set[tuple[str, int, int]]:
        """账本里已有的**作业身份**集合（见 ExternalPrint.identity）。

        为什么不是 (printer, job_id)：JobId 是 spooler 会话内的序号，重启后从 1 重新编号，
        历史行会挡住新作业（2026-11-18 漏记两单的真凶）。带 submitted 后，老账本行
        （submitted=0）不会与任何新作业相撞。
        """
        return {item.identity() for item in self.load()}

    def has(self, printer: str, job_id: int, submitted: Optional[int] = None) -> bool:
        """该作业是否已记账。给 submitted 时按完整身份判，否则只比 (printer, job_id)。"""
        name, jid = str(printer or ""), _as_int(job_id, 0)
        if submitted is None:
            return any(k[0] == name and k[1] == jid for k in self.known_job_keys())
        return (name, jid, _as_int(submitted, 0)) in self.known_job_keys()

    # ── 写 ──

    def add(self, item: ExternalPrint) -> bool:
        """追加一条；重复键返回 False（同一作业被多个事件扫到只记一次）。"""
        if not isinstance(item, ExternalPrint):
            raise TypeError("ExternalPrintStore.add() 只接受 ExternalPrint")
        with self._lock:
            # 共享锁下强制重读：别的实例/进程刚追加的行不能被本实例的旧缓存覆盖
            items = self.load(force=True)
            if any(x.key() == item.key() for x in items):
                return False
            items.append(item)
            if len(items) > MAX_ENTRIES:
                del items[:len(items) - MAX_ENTRIES]
            self._items = items
            self._loaded = True
            self.save()
            return True

    def update(self, item: ExternalPrint) -> bool:
        """按 key 整条替换（补录页数/改状态后落盘）。找不到返回 False。"""
        if isinstance(item, ExternalPrint):
            item.duplex = normalize_duplex(item.pages, item.duplex)   # 与 _mutate 同一条规则
        with self._lock:
            items = self.load(force=True)
            for i, old in enumerate(items):
                if old.key() == item.key():
                    items[i] = item
                    self._items = items
                    self.save()
                    return True
            return False

    def set_pages(self, index: int, pages: int) -> Optional[ExternalPrint]:
        """人工补录页数：pages_source 转 confirmed（来源列要能看出是人填的）。"""
        return self._mutate(index, pages=_as_int(pages, 0), pages_source=SOURCE_CONFIRMED)

    def set_status(self, index: int, status: str) -> Optional[ExternalPrint]:
        if status not in VALID_STATUSES:
            raise ValueError(f"未知状态: {status}")
        return self._mutate(index, status=status)

    def set_manual_status(self, index: int, status: str, by: str = "",
                          at: str = "") -> Optional[ExternalPrint]:
        """结算页「订单明细」的状态订正：只写 manual_status*，**不碰**监视状态 status。

        摄入路径（PrintJobWatcher 扫到已处理作业）只写 status，订正只写 manual_status，
        两条写路径互不覆盖：下次监视刷新不会把人工订正刷掉。
        """
        if status not in MANUAL_STATUSES:
            raise ValueError(f"不允许订正为: {status}")
        return self._mutate(index, manual_status=status,
                            manual_status_by=str(by or "").strip(),
                            manual_status_at=str(at or ""))

    def set_manual_meta(self, index: int, owner: Optional[str] = None,
                        order_type: Optional[str] = None) -> Optional[ExternalPrint]:
        """结算页「用户 / 类型」两列的订正：只写 manual_owner / manual_type。

        与 set_manual_status 同构（都只写 manual_* 字段、都走 _mutate 的原子落地），
        所以监视进程下次摄入新作业时不会把人工归类刷掉。
        """
        changes: dict = {}
        if owner is not None:
            changes["manual_owner"] = str(owner or "").strip()[:32]
        if order_type is not None:
            if str(order_type) not in MANUAL_ORDER_TYPES:
                raise ValueError(f"不允许的类型: {order_type}")
            changes["manual_type"] = str(order_type)
        if not changes:
            return None
        return self._mutate(index, **changes)

    def _mutate(self, index: int, **changes) -> Optional[ExternalPrint]:
        with self._lock:
            items = self.load(force=True)
            if not (0 <= int(index) < len(items)):
                return None
            item = items[int(index)]
            for key, value in changes.items():
                setattr(item, key, value)
            # 页数改成 1 之后单双面跟着归一（补录 1 页的作业不该还挂着「双面」）
            item.duplex = normalize_duplex(item.pages, item.duplex)
            items[int(index)] = item
            self._items = items
            self.save()
            return item

    def clear(self) -> None:
        with self._lock:
            self._items = []
            self._loaded = True
            self.save()

    def save(self) -> None:
        with self._lock:
            _atomic_write_json(self.path, [item.to_dict() for item in self._items])

    # ── 导出 ──

    def to_csv(self, path: str, simplex_price: Optional[float] = None,
               duplex_price: Optional[float] = None) -> int:
        """导出 CSV（utf-8-sig，Excel 直接打开不乱码）。返回导出行数。

        金额列按传入单价现算（同样是 calc_cost 口径）；单价没传就留空 ——
        宁可空着也不拿硬编码默认价糊一个金额给对账的人。
        """
        items = self.load()
        directory = os.path.dirname(str(path or "")) or "."
        os.makedirs(directory, exist_ok=True)
        with open(path, "w", encoding="utf-8-sig", newline="") as f:
            writer = csv.writer(f)
            writer.writerow(CSV_HEADERS)
            for item in items:
                if simplex_price is None or duplex_price is None:
                    amount = ""
                else:
                    value = amount_for(item, simplex_price, duplex_price)
                    amount = "" if value is None else f"{value:.2f}"
                writer.writerow([
                    item.detected_at, item.printer, item.document, item.user,
                    item.pages if item.pages > 0 else "",
                    SOURCE_LABELS.get(item.pages_source, item.pages_source),
                    duplex_label(item.duplex), color_label(item.color),
                    item.copies, amount, STATUS_LABELS.get(item.status, item.status),
                ])
        return len(items)


# ══════════════════════════════════════════════════════════════════
# Spooler 访问（ctypes 订阅 + win32print 枚举）
# ══════════════════════════════════════════════════════════════════

class SpoolerApi:
    """winspool.drv 的最小封装（ctypes）。

    为什么不用 win32print：pywin32 **没有** FindFirstPrinterChangeNotification，只有 ctypes
    里那个；而 EnumJobs(level 2) 用 pywin32 的 dict 形状最省事 ⇒ 两条路各用其长。
    所有 ctypes 只在方法里碰：导入本模块不拉 winspool，非 Windows 机器也能 import。
    """

    def __init__(self):
        import ctypes
        from ctypes import wintypes
        self._ctypes = ctypes
        self._w = wintypes
        self._dll = ctypes.WinDLL("winspool.drv", use_last_error=True)
        self._k32 = ctypes.WinDLL("kernel32.dll", use_last_error=True)
        self._dll.OpenPrinterW.restype = wintypes.BOOL
        self._dll.OpenPrinterW.argtypes = [wintypes.LPWSTR, ctypes.POINTER(wintypes.HANDLE), ctypes.c_void_p]
        self._dll.ClosePrinter.argtypes = [wintypes.HANDLE]
        self._dll.ClosePrinter.restype = wintypes.BOOL
        self._dll.FindFirstPrinterChangeNotification.restype = wintypes.HANDLE
        self._dll.FindFirstPrinterChangeNotification.argtypes = [
            wintypes.HANDLE, wintypes.DWORD, wintypes.DWORD, ctypes.c_void_p]
        self._dll.FindClosePrinterChangeNotification.argtypes = [wintypes.HANDLE]
        self._dll.FindClosePrinterChangeNotification.restype = wintypes.BOOL
        self._k32.WaitForSingleObject.argtypes = [wintypes.HANDLE, wintypes.DWORD]
        self._k32.WaitForSingleObject.restype = wintypes.DWORD
        self._invalid = ctypes.c_void_p(-1).value

    def open(self, printer_name: str):
        handle = self._w.HANDLE()
        if not self._dll.OpenPrinterW(str(printer_name or ""), self._ctypes.byref(handle), None):
            raise OSError(self._ctypes.get_last_error(), f"OpenPrinter({printer_name}) 失败")
        return handle

    def close(self, handle) -> None:
        try:
            self._dll.ClosePrinter(handle)
        except Exception:
            pass

    def subscribe(self, handle, flags: int = WATCH_FLAGS):
        notif = self._dll.FindFirstPrinterChangeNotification(handle, int(flags), 0, None)
        if not notif or notif == self._invalid:
            raise OSError(self._ctypes.get_last_error(), "FindFirstPrinterChangeNotification 失败")
        return notif

    def unsubscribe(self, notif) -> None:
        try:
            self._dll.FindClosePrinterChangeNotification(notif)
        except Exception:
            pass

    def wait(self, notif, timeout_ms: int) -> int:
        """返回 WAIT_OBJECT_0(0)/WAIT_TIMEOUT(258)/…；事件只是"该扫一遍了"的提示。"""
        return int(self._k32.WaitForSingleObject(notif, int(timeout_ms)))


class _SYSTEMTIME(_ctypes.Structure if _ctypes else object):
    """ctypes.wintypes 没有 SYSTEMTIME（win32 里也没导出），自己声明一份。"""


class _JOB_INFO_1W(_ctypes.Structure if _ctypes else object):
    """winspool 的 JOB_INFO_1W（EnumJobs level 1）—— 兜底枚举用，只取要用的字段。

    2026-11-19 装机版现场：`win32print.EnumJobs(level=2)` 会把 `Submitted` 的 SYSTEMTIME
    转成 `pywintypes.datetime`，这一步要 import win32timezone。打包漏收 win32timezone ⇒
    每轮都抛 `ModuleNotFoundError: No module named 'win32timezone'`，整只监视「在跑却
    永远扫不到作业」（白天还因为日志没接 root 而完全看不见）。

    兜底故意用 **level 1**：它字段少、布局已实测对得上（`Submitted` 自己解 SYSTEMTIME，
    不碰 win32timezone），page/status/文档名这些判定必需的信息一样不少；只少了 pDevMode
    （单双面/份数会回落成「待确认」，由界面人工补录）——比整只监视瘫掉好得多。
    """


if _ctypes:
    _U16 = _wintypes.WORD if hasattr(_wintypes, "WORD") else _ctypes.c_ushort
    _SYSTEMTIME._fields_ = [
        ("wYear", _U16), ("wMonth", _U16), ("wDayOfWeek", _U16), ("wDay", _U16),
        ("wHour", _U16), ("wMinute", _U16), ("wSecond", _U16), ("wMilliseconds", _U16),
    ]
    _JOB_INFO_1W._fields_ = [
        ("JobId", _wintypes.DWORD),
        ("pPrinterName", _wintypes.LPWSTR),
        ("pMachineName", _wintypes.LPWSTR),
        ("pUserName", _wintypes.LPWSTR),
        ("pDocument", _wintypes.LPWSTR),
        ("pDatatype", _wintypes.LPWSTR),
        ("pStatus", _wintypes.LPWSTR),
        ("Status", _wintypes.DWORD),
        ("Priority", _wintypes.DWORD),
        ("Position", _wintypes.DWORD),
        ("TotalPages", _wintypes.DWORD),
        ("PagesPrinted", _wintypes.DWORD),
        ("Submitted", _SYSTEMTIME),
    ]


def _systemtime_to_epoch(st) -> int:
    """SYSTEMTIME（spooler 给的是 **UTC**）→ epoch 秒；字段缺失/非法一律 0。"""
    try:
        import calendar
        return int(calendar.timegm((int(st.wYear), int(st.wMonth), int(st.wDay),
                                    int(st.wHour), int(st.wMinute), int(st.wSecond), 0, 0, 0)))
    except Exception:
        return 0


def _ctypes_enum_jobs(printer: str) -> list[dict]:
    """EnumJobs(level 1) 的 ctypes 兜底 —— 只读，不依赖 pywin32 的 datetime 转换。"""
    if not _ctypes:
        return []
    try:
        import ctypes
        winspool = ctypes.WinDLL("winspool.drv", use_last_error=True)
        winspool.OpenPrinterW.argtypes = [ctypes.c_wchar_p, ctypes.POINTER(ctypes.c_void_p), ctypes.c_void_p]
        winspool.OpenPrinterW.restype = ctypes.c_int
        winspool.EnumJobsW.argtypes = [ctypes.c_void_p, ctypes.c_ulong, ctypes.c_ulong, ctypes.c_ulong,
                                       ctypes.c_void_p, ctypes.c_ulong,
                                       ctypes.POINTER(ctypes.c_ulong), ctypes.POINTER(ctypes.c_ulong)]
        winspool.EnumJobsW.restype = ctypes.c_int
        winspool.ClosePrinter.argtypes = [ctypes.c_void_p]
        winspool.ClosePrinter.restype = ctypes.c_int
        handle = ctypes.c_void_p()
        if not winspool.OpenPrinterW(str(printer or ""), ctypes.byref(handle), None):
            logger.warning(f"外部打印监视：ctypes 兜底打开打印机失败（{printer}）: {ctypes.get_last_error()}")
            return []
        try:
            need = ctypes.c_ulong(0)
            returned = ctypes.c_ulong(0)
            # 先探所需字节数（EnumJobs 会以 ERROR_INSUFFICIENT_BUFFER 失败并回填 need）
            winspool.EnumJobsW(handle, 0, 99, 1, None, 0, ctypes.byref(need), ctypes.byref(returned))
            if not need.value:
                return []
            buf = ctypes.create_string_buffer(need.value)
            returned = ctypes.c_ulong(0)
            if not winspool.EnumJobsW(handle, 0, 99, 1, buf, need.value,
                                      ctypes.byref(need), ctypes.byref(returned)):
                logger.warning(f"外部打印监视：ctypes 兜底枚举失败（{printer}）: {ctypes.get_last_error()}")
                return []
            jobs: list[dict] = []
            raw = ctypes.cast(buf, ctypes.POINTER(_JOB_INFO_1W))
            for i in range(int(returned.value)):
                j = raw[i]
                jobs.append({
                    "JobId": int(j.JobId),
                    "pPrinterName": str(j.pPrinterName or ""),
                    "pUserName": str(j.pUserName or ""),
                    "pDocument": str(j.pDocument or ""),
                    "Status": int(j.Status),
                    "TotalPages": int(j.TotalPages),
                    "PagesPrinted": int(j.PagesPrinted),
                    "Submitted": _systemtime_to_epoch(j.Submitted),
                })
            return jobs
        finally:
            try:
                winspool.ClosePrinter(handle)
            except Exception:
                pass
    except Exception as e:
        logger.warning(f"外部打印监视：ctypes 兜底异常（{printer}）: {e}")
        return []


def default_enum_jobs(printer: str) -> list[dict]:
    """EnumJobs(level 2) —— 只读，不发作业、不暂停/删除任何作业（红线）。

    pywin32 走主路径；它失败（最常见：打包漏收 win32timezone）时退回 ctypes 兜底，
    保证「看得见本机打印」不被一个漏收的包整体废掉。
    """
    import win32print
    handle = None
    try:
        handle = win32print.OpenPrinter(str(printer or ""))
        jobs = win32print.EnumJobs(handle, 0, 99, 2) or []
        return [job for job in jobs if isinstance(job, dict)]
    except Exception as e:
        logger.warning(f"外部打印监视：枚举作业失败（{printer}）: {e}（改用 ctypes 兜底）")
        fallback = _ctypes_enum_jobs(str(printer or ""))
        if fallback:
            logger.info(f"外部打印监视：{printer} ctypes 兜底枚举成功（{len(fallback)} 个作业）")
        return fallback
    finally:
        if handle is not None:
            try:
                win32print.ClosePrinter(handle)
            except Exception:
                pass


class _EnumFailureTracker:
    """EnumPrinters（spooler RPC）连续失败的节流 + 恢复记账（2026-11-24 日志体检 P1-2）。

    现场（2026-11-23 22:54:58–22:56:24）：spooler 的 RPC 不可用，`EnumPrinters` 抛 1722，
    每 2 秒一条 warning，88 秒打了 44 条；之后恢复时**一条都没留**，日志直接跳到 23:28。
    读日志的人既看不出中断持续多久，也看不出有没有恢复。

    为什么不交给 `_loop` 的 errors 计数器：那个计数器只包 `scan_once` 里的异常，
    而本函数在内部把异常吞成 `[]` 返回 ⇒ 扫描"成功"、计数器永远是 0、恢复话术永不触发。
    所以节流必须在这里做，状态也在这里存。

    `now_fn` 可注入，验收脚本用假时钟把 5 分钟阈值压成毫秒级。
    """

    ESCALATE_AFTER_S = 300.0     # 连续失败超过 5 分钟 ⇒ 升级成"要操作员去看服务"

    def __init__(self, now_fn: Callable[[], float] = time.monotonic):
        self._now = now_fn
        self.failures = 0
        self.since = 0.0
        self.escalated = False

    def note_failure(self, exc: BaseException) -> None:
        if self.failures == 0:
            self.since = self._now()
            logger.warning(f"外部打印监视：枚举打印机失败: {exc}"
                           " —— 出纸对账暂停，恢复正常时会再记一条")
        self.failures += 1
        if not self.escalated and self._now() - self.since >= self.ESCALATE_AFTER_S:
            self.escalated = True
            logger.warning(
                f"🔴 出纸对账不可用已超过 {self.ESCALATE_AFTER_S:.0f}s"
                f"（累计失败 {self.failures} 次）—— 请检查 Print Spooler 服务是否在跑")

    def note_success(self) -> None:
        if not self.failures:
            return
        dur = max(0.0, self._now() - self.since)
        logger.warning(f"外部打印监视已恢复（中断 {dur:.0f}s，累计失败 {self.failures} 次）")
        self.failures = 0
        self.since = 0.0
        self.escalated = False


_enum_failures = _EnumFailureTracker()


def default_list_printers() -> list[str]:
    """本机全部队列（本地 + 连接）。虚拟打印机不在这里过滤 —— 交给 should_record 记日志。"""
    import win32print
    try:
        flags = win32print.PRINTER_ENUM_LOCAL | win32print.PRINTER_ENUM_CONNECTIONS
        names = [str(row[2]) for row in win32print.EnumPrinters(flags) if len(row) > 2 and row[2]]
    except Exception as e:
        _enum_failures.note_failure(e)
        return []
    _enum_failures.note_success()
    return names


# ══════════════════════════════════════════════════════════════════
# 监视器
# ══════════════════════════════════════════════════════════════════

class PrintJobWatcher:
    """后台线程订阅 spooler 作业事件，把外部作业交给 on_external 回调。

    回调在**监视线程**里执行：它绝不许碰 Qt 控件（GUI 侧用 QObject 的 Signal 转发到主线程）。
    扫描逻辑（scan_once/consider）与线程、ctypes 全解耦，验收脚本可离线直接调。
    """

    def __init__(self, store: Optional[ExternalPrintStore] = None, *,
                 enum_jobs: Optional[Callable[[str], list]] = None,
                 printers: Optional[Iterable[str]] = None,
                 on_external: Optional[Callable[[ExternalPrint], None]] = None,
                 on_log: Optional[Callable[[str], None]] = None,
                 self_titles: Iterable[str] = (),
                 virtual_check: Optional[Callable[[str], bool]] = None,
                 spooler: Any = None,
                 wait_ms: int = WAIT_SLICE_MS):
        self.store = store if store is not None else ExternalPrintStore()
        self.enum_jobs = enum_jobs or default_enum_jobs
        self._printers = [str(p) for p in (printers or []) if str(p or "").strip()]
        self.on_external = on_external
        self.on_log = on_log
        # self_titles 可以是静态集合，也可以是**取名字的可调用对象**（GUI 传 recent_self_titles，
        # 让运行中才登记的 Sumatra 兜底作业名也能生效）。
        if callable(self_titles):
            self._self_titles_fn = self_titles
            self.self_titles = set()
        else:
            self._self_titles_fn = None
            self.self_titles = {str(t) for t in (self_titles or ()) if str(t or "")}
        self.virtual_check = virtual_check
        self._spooler = spooler
        self.wait_ms = max(int(wait_ms or 0), 0)

        self._thread: Optional[threading.Thread] = None
        self._stopping = threading.Event()
        self._lifecycle = threading.RLock()
        self._handles: list[tuple[str, Any, Any]] = []      # (队列名, 通知句柄, 打印机句柄)
        self._virtual_logged: set[str] = set()

    # ── 生命周期 ──

    def is_running(self) -> bool:
        thread = self._thread
        return bool(thread and thread.is_alive())

    def list_printers(self) -> list[str]:
        return list(self._printers) if self._printers else default_list_printers()

    def start(self) -> bool:
        with self._lifecycle:
            if self.is_running():
                return True
            try:
                if self._spooler is None:
                    self._spooler = SpoolerApi()
            except Exception as e:
                self._emit_log(f"⚠ 外部打印监视启动失败：拿不到 winspool（{e}）")
                return False
            names = self.list_printers()
            if not names:
                self._emit_log("⚠ 外部打印监视：没有可监视的打印队列")
                return False
            opened = 0
            for name in names:
                try:
                    handle = self._spooler.open(name)
                    notif = self._spooler.subscribe(handle, WATCH_FLAGS)
                except Exception as e:
                    self._emit_log(f"⚠ 外部打印监视：订阅「{name}」失败（{e}）")
                    continue
                self._handles.append((name, notif, handle))
                opened += 1
            if not opened:
                self._emit_log("⚠ 外部打印监视：所有队列都订阅失败，未启动")
                self._close_handles()
                return False
            self._stopping.clear()
            self._thread = threading.Thread(target=self._loop, name="hn-external-print-watch",
                                            daemon=True)
            self._thread.start()
            self._emit_log(f"👀 外部打印监视已启动（{opened} 个队列）")
            return True

    def stop(self, timeout: float = 5.0) -> bool:
        with self._lifecycle:
            self._stopping.set()
            thread, self._thread = self._thread, None
            clean = True
            if thread is not None and thread.is_alive():
                thread.join(timeout=max(float(timeout), 0.0))
                clean = not thread.is_alive()
                if not clean:
                    self._emit_log("⚠ 外部打印监视线程未在超时内退出（句柄仍会被关闭）")
            self._close_handles()
            if thread is not None:
                self._emit_log("👀 外部打印监视已停止")
            return clean

    def _close_handles(self) -> None:
        for _name, notif, handle in self._handles:
            try:
                self._spooler.unsubscribe(notif)
            except Exception:
                pass
            try:
                self._spooler.close(handle)
            except Exception:
                pass
        self._handles = []

    # ── 线程体 ──

    def _loop(self) -> None:
        # 事件只是唤醒信号：1020 从不产生 307、有时连 ADD_JOB 都晚到，所以到点也照扫一遍。
        #
        # 🟠 2026-11-19：这条路以前**出错等于没出错** —— 这里只写 logger.warning，而
        # `logging.getLogger(__name__)` 在装机版里根本没挂到 logs/YYYY-MM-DD.log（GUI 只给
        # "hn_local_tool" 挂过文件 handler，basicConfig 只到 stdout）。结果"监视在跑、却一条
        # 也没记"这种事故在日志里一点痕迹都没有。现在异常要**数出来并发到界面上**（节流：
        # 第 1 次 + 之后每 30 次一条），恢复时也报一声，现场一眼能看出是监视坏了还是没人打印。
        errors = 0
        while not self._stopping.is_set():
            try:
                self._wait_once()
            except Exception as e:
                logger.warning(f"外部打印监视：等待事件出错: {e}")
                self._stopping.wait(1.0)
            if self._stopping.is_set():
                break
            try:
                self.scan_once()
                if errors:
                    self._emit_log(f"✅ 外部打印监视恢复正常（此前连续异常 {errors} 次）")
                    errors = 0
            except Exception as e:
                errors += 1
                logger.warning(f"外部打印监视：扫描出错: {e}")
                if errors == 1 or errors % 30 == 0:
                    self._emit_log(
                        f"⚠ 外部打印监视扫描异常（连续第 {errors} 次）：{e}"
                        " —— 这一轮没扫到任何作业，本机打印可能正在漏记")
                self._stopping.wait(1.0)

    def _wait_once(self) -> None:
        if not self._handles:
            self._stopping.wait(max(self.wait_ms, 0) / 1000.0)
            return
        # 第一个句柄阻塞等，其余只做非阻塞查询（队列通常只有 1~2 个，够用且不引入
        # WaitForMultipleObjects 的 64 句柄上限问题）。
        for index, (_name, notif, _handle) in enumerate(list(self._handles)):
            self._spooler.wait(notif, self.wait_ms if index == 0 else 0)

    # ── 扫描 ──

    def scan_once(self, now: Optional[datetime] = None) -> int:
        """扫一遍所有被监视队列，返回本轮新记下的条数（可在无线程环境下直接调用）。"""
        now = now or datetime.now()
        added = 0
        for printer in self.list_printers():
            try:
                jobs = self.enum_jobs(printer) or []
            except Exception as e:
                logger.warning(f"外部打印监视：取「{printer}」作业列表失败: {e}")
                continue
            for job in jobs:
                # 单个坏作业（驱动字段畸形、DEVMODE 解析炸）不许拖垮整轮扫描：以前一个
                # 异常会让这一队列后面的作业全部跳过，而日志里只有一行看不见的 warning。
                try:
                    item = self.consider(printer, job, now)
                except Exception as e:
                    logger.warning(
                        f"外部打印监视：作业解析失败（{printer} / "
                        f"{job_get(job, 'JobId', '?')}）: {e}")
                    continue
                if item is not None:
                    added += 1
        return added

    def _current_self_titles(self) -> set[str]:
        """本轮要排除的自家作业名 = 静态集合 + 运行中登记的（recent_self_titles）。"""
        titles = set(self.self_titles)
        fn = getattr(self, "_self_titles_fn", None)
        if fn is not None:
            try:
                titles |= {str(t) for t in (fn() or ()) if str(t or "")}
            except Exception as e:
                # 取不到就按"没有登记"处理：多记一条可人工忽略，漏记就是漏钱
                logger.warning(f"外部打印监视：取自家作业名失败（本轮按无登记处理）: {e}")
        return titles

    def consider(self, printer: str, job: Any, now: Optional[datetime] = None,
                 store: Optional[ExternalPrintStore] = None) -> Optional[ExternalPrint]:
        """单条作业的判定 + 记账 + 回调（测试直接调它，不必起线程）。"""
        store = store or self.store
        now = now or datetime.now()
        self_titles = self._current_self_titles()
        ok, reason = should_record(job, self_titles, now,
                                   known_keys=store.known_job_keys(),
                                   virtual_check=self.virtual_check, printer=printer)
        if not ok:
            if reason == "duplicate":
                self._maybe_fill_pages(printer, job, store)
            else:
                self._log_skip(printer, job, reason)
            return None
        item = build_external(job, now, printer=printer, virtual=False,
                              self_titles=self_titles,
                              virtual_check=self.virtual_check)
        # 页数与单双面都读到了 ⇒ 直接记为「已确认」（2026-10-29 用户口径：不要再等人点）。
        # 账本里的「标记已忽略」保留：唯一拿不到的就是"这篇纸到底出没出"（拔 USB / 队列取消
        # 也照样能被扫到），那种只能事后人工撤销，不能因为自动化连撤销入口一起没有。
        auto_done = auto_confirmable(item)
        if auto_done:
            item.status = STATUS_CONFIRMED
        if not store.add(item):
            return None
        self._emit_log(f"🧾 检测到外部打印：{item.printer} / {item.document or '(无文档名)'} / "
                       f"{item.pages if item.pages > 0 else '页数未知'} 页")
        # 原始 DEVMODE 一行：现场只有它能区分"驱动没写"与"我们没读"（两者界面上都是待确认）
        self._emit_log(f"🧾 外部打印解析：{devmode_debug(job)}")
        if auto_done:
            self._emit_log("🧾 已自动记账：页数与单双面都已读到（无需人工确认；若实际没出纸，"
                           "在「外部打印账本」里点「标记已忽略」即可）")
        callback = self.on_external
        if callback:
            try:
                callback(item)
            except Exception as e:
                logger.warning(f"外部打印监视：on_external 回调异常: {e}")
        return item

    def _maybe_fill_pages(self, printer: str, job: Any,
                          store: ExternalPrintStore) -> None:
        """已记过的作业后来报出页数 → 把数字补进那条记录（页数来源仍是 auto）。

        为什么值得多这一手：1020 这类主机型驱动在 ADD_JOB 时 TotalPages/PagesPrinted 都是 0
        （只能人工补），但能出 307 / 会填 TotalPages 的机型（同机的 MFP M232）是作业跑起来后
        才报的。不补的话，同一台机器上"本来能自动"的每一单也要人点一遍提示框。
        只对**同一条记录**填空，绝不新增第二条（去重口径不受影响），也不覆盖人工补过的值。
        """
        pages, source = decide_pages(job)
        if pages <= 0:
            return
        # 按完整身份找那条记录：只用 (printer, job_id) 会把新作业的页数写进撞号的历史行
        ident = (str(printer or ""), _as_int(job_get(job, "JobId"), 0),
                 _as_int(job_get(job, "Submitted"), 0))
        for item in store.load():
            if item.identity() != ident or item.pages > 0:
                continue
            item.pages = pages
            item.pages_source = source
            if item.status == STATUS_NEW and auto_confirmable(item):
                # 页数是作业跑起来之后才报的（MFP M232 那类机型）：补上就满足自动记账条件，
                # 不必再等人点一次（2026-10-29 用户口径）。已确认/已忽略的状态一概不动。
                item.status = STATUS_CONFIRMED
                store.update(item)
                self._emit_log(f"🧾 外部打印页数补全并自动记账："
                               f"{item.document or '(无文档名)'} → {pages} 页")
                return
            store.update(item)
            self._emit_log(f"🧾 外部打印页数补全：{item.document or '(无文档名)'} → {pages} 页")
            return

    def _log_skip(self, printer: str, job: Any, reason: str) -> None:
        if reason == "virtual":
            # 虚拟打印机只记一行日志（不记账）：见到过"有人往 Print to PDF 发东西"这件事本身
            # 对现场排查有用，但它不出纸、不能收费。每个队列只记一次，免得刷屏。
            if printer not in self._virtual_logged:
                self._virtual_logged.add(printer)
                self._emit_log(f"ℹ 外部打印监视：跳过虚拟打印机「{printer}」（不出纸，不记账）")
            return
        if reason == "duplicate":
            return                       # 同一作业每轮都会扫到，不刷日志
        title = str(job_get(job, "pDocument", "") or "")
        if reason == "self":
            logger.debug(f"外部打印监视：跳过自家作业「{title}」")
        elif reason == "stale":
            self._emit_log(f"ℹ 外部打印监视：跳过陈年残留作业「{title}」（{printer}）")
        else:
            logger.debug(f"外部打印监视：跳过作业「{title}」（{reason}）")

    def _emit_log(self, message: str) -> None:
        logger.info(message)
        callback = self.on_log
        if callback:
            try:
                callback(message)
            except Exception:
                pass
