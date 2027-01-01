"""
gui.py — PySide6 主界面 MainWindow + 打印工作线程 PrintWorker
HN 本地打印工具 — 支持浅色/深色双主题
"""

from __future__ import annotations

import json
import copy
import logging
import math
import os
import queue
import shutil
import subprocess
import tempfile
import threading
import time
import uuid
import requests as http_requests
import traceback
from dataclasses import dataclass, field
from datetime import datetime, timedelta
from typing import Optional

from PySide6.QtCore import (
    QThread,
    Signal,
    Qt,
    QTimer,
    QObject,
    QEvent,
    QEventLoop,
    QElapsedTimer,
    QPropertyAnimation,
    QEasingCurve,
    QUrl,
    QItemSelectionModel,
    QSize,
)
from PySide6.QtGui import (
    QAction,
    QFont,
    QFontDatabase,
    QColor,
    QIcon,
    QPixmap,
    QPainter,
    QPen,
    QShortcut,
    QKeySequence,
    QDesktopServices,
)
from PySide6.QtWidgets import (
    QApplication,
    QMainWindow,
    QWidget,
    QFrame,
    QVBoxLayout,
    QHBoxLayout,
    QLayout,
    QSplitter,
    QTableWidget,
    QTableWidgetItem,
    QTreeWidget,
    QTreeWidgetItem,
    QHeaderView,
    QGroupBox,
    QLabel,
    QLineEdit,
    QComboBox,
    QDoubleSpinBox,
    QSpinBox,
    QAbstractSpinBox,
    QSizePolicy,
    QPushButton,
    QProgressBar,
    QTextEdit,
    QPlainTextEdit,
    QDialog,
    QFileDialog,
    QMessageBox,
    QMenuBar,
    QMenu,
    QAbstractItemView,
    QScrollArea,
    QListWidget,
    QStackedWidget,
    QAbstractScrollArea,
    QStatusBar,
    QStyleFactory,
    QStyle,
    QStyleOptionButton,
    QCheckBox,
    QFormLayout,
    QDialogButtonBox,
)

from printer_config import PrinterConfig, PrintJob, TabSettings, calc_cost, _count_pages_in_range, DEFAULT_OWNER_NAME, PLACEHOLDER_OWNER_NAMES, FALLBACK_OWNER_NAME, PrinterProfile, format_duration, fit_print_speed, cloud_word_com_allowed, job_is_from_cloud, split_tail_blank, simplex_page_set, selected_pages, job_simplex_pages, check_simplex_pages
import order_schedule as _order_schedule
# 默认任务参数（2026-11 用户需求 #11b/#10）：纸张/页边距/缩放/打印范围的跨引擎默认值。
# 归一与折叠逻辑全在 printer_config 里（纯函数、可单测），gui 只负责界面与透传。
from printer_config import (DEFAULT_TASK_OPTIONS, DEFAULT_PAPER_SIZE, PAPER_SIZES, XLSX_OPTION_KEYS,
                            PPT_OPTION_KEYS,
                            COLOR_MODES, COLOR_MODE_DEFAULT,
                            normalize_color_mode, is_color_mode,
                            normalize_printer_color_mode, effective_default_color_mode,
                            NUP_CHOICES, normalize_pages_per_sheet, nup_page_count,
                            normalize_paper_size, normalize_task_options,
                            TASK_OPTION_MD_ENGINES,
                            normalize_md_engine, effective_md_engine,
                            resolve_task_options, resolve_xlsx_print_options,
                            resolve_ppt_print_options,
                            resolve_office_layout_options,
                            task_options_to_print_options,
                            task_options_to_ppt_options,
                            _coerce_ppt_options,
                            PAGE_SETUP_EXTS, page_setup_applies, effective_paper)
from converter import (get_converter, UniversalConverter, set_office_sandbox,
                       MD_ENGINE_LABELS)
from pdf_printer import (print_pdf, list_system_printers, get_pdf_info, get_docx_orientation,
                         get_image_info, estimate_print_sides, estimate_manual_duplex_sides,
                         print_plan_pass, wait_for_output, count_pdf_pages,
                         detect_trailing_blank_pages,
                         probe_printer_color_support,
                         SCALE_ACTUAL, SCALE_FIT, SCALE_PERCENT,
                         SCALE_PERCENT_DEFAULT, SCALE_PERCENT_MAX, SCALE_PERCENT_MIN,
                         describe_scale, normalize_scale)
import nup_layout  # 通用多页合一拼版（PDF / Word / 纯文本：每版 2/4/6/8/16 页）
import manual_duplex  # 手动双面两趟页序引擎（无自动双面器的机型；页序唯一真相）
import duplex_stack  # 攒批模式（多任务合并翻纸）的纸叠账本（纯逻辑，见 duplex_stack.py）
import blank_split  # 「空白页率」判定与拆单口径（2026-11-23 用户需求，见 blank_split.py）
import duplex_remedy  # 手动双面「半成品」补救台账：跳过/超时/第 2 趟失败后补打第 2 趟（见 duplex_remedy.py）
import pdf_printer  # L2-1：stage 判据用 is_partial / PARTIAL_MARKER（模块级；也修好 4480 处的 NameError）
import ink_coverage  # 墨量覆盖率：逐面灰度均值 → 等效标准页（2026-12-02 覆盖率计划）
import safe_confirm  # 危险确认统一口径：默认按钮永不是「执行」（见 safe_confirm.py）
import print_watch   # 外部打印监视（绕过本工具的作业：只检测+记账，不阻断，见 print_watch.py）
import order_thumbs  # 本地订单首页缩略图（结算页"略缩图"；本地单没有云端 file_id，见 order_thumbs.py）
import pass2_watch   # 「上一批第 2 趟可能还在出纸」的跨批次计时（插单会串页，见 pass2_watch.py）
import startup       # 开机自启（HKCU Run 键，无管理员权限；见 startup.py）
import capability_sync  # 双面能力 云端⇄本地 同步决策（纯逻辑；见 capability_sync.py）
from theme_manager import ThemeManager, MODE_SYSTEM, MODE_LIGHT, MODE_DARK, MODE_LABELS
from cloud_client import (CloudClient, CloudTask, cache_engine_for, pdf_cache_key,
                          order_status_label_cn, auth_headers)
from stats_server import StatsServer, load_local_data_file, clear_local_data_files
from offline_sync import OfflineSync
import staging  # 添加文件的「工作副本」暂存（压缩包拖拽兼容，详见 staging.py）
import retention  # 本地副本生命周期：保留期清理 / 攒批 .keep 过期 / 启动扫描（见 retention.py）
import tab_bundles  # 标签页内的「集合」（捆绑）：独立文件持久化，见 tab_bundles.py（2026-12-01 Phase 2）
import speed_estimate  # 「这一单还要出多久」的估算（下一单闸门用，见 speed_estimate.py）
import paths    # 用户数据目录（攒批批次目录 duplex_stack_dir 在这里）
import pricing_cache  # 云端定价的本地兜底缓存（离线/断网时按云端最后一版计价，见 pricing_cache.py）
import font_check  # 字体缺失检测（查源文件用到的字体、本机缺哪些，见 font_check.py）
import font_cloud  # 云端字体库客户端：清单缓存/匹配/排队上报/下载校验（见 font_cloud.py）
import cloud_font_dialog  # ☁ 云端字体库窗口（列表/一键装/上传向导，见 cloud_font_dialog.py）
import font_install  # 字体文件安装：拷进用户字体目录 + 写 HKCU 注册表 + WM_FONTCHANGE（见 font_install.py）
import agent_api  # 智能助手（DSH）控制接口的传输层：回环 HTTP + 令牌 + 线程到主线程的泵
import agent_ops  # 控制接口的 op 实现（建页/加文件/改参数/打印，复用既有入口与计费口径）

logger = logging.getLogger(__name__)

# 应用版本号（与 HN打印工具.spec 引用的 version_info.txt 保持一致，升级时两处同步递增）
APP_VERSION = "4.9.3"

# Python 版停止维护公告（4.9.2 起在桌面端主界面与「关于」对话框常驻展示，
# 同时写入 GitHub Release 说明与更新清单 notes；期限自 2026-12-29 起一个月）
PYTHON_EOL_NOTICE = (
    "维护公告：Python 版（master 分支）将于 2027-01-29 终止维护。"
    "此后桌面端发布版本切换为 C# 版，C# 分支（refactor/csharp-desktop）将设为默认分支。"
)

# 冻结预约单的本地自恢复等待秒数（🔴-B3）：后端只在 file_ready 那一瞬清 schedule_frozen，
# 最后一次 file_ready 早于冻结置位时两侧会**永久冻结** ⇒ 到点后仍冻结就由本机自行解冻打印。
# 提为模块级常量便于验收脚本把它临时调成 0（否则测试要真等 30 秒）。
SCHEDULED_SELF_HEAL_S = 30


def sched_now(st, local_ts=None):
    """预约状态机的「现在」= 本机时钟 + 与服务器的偏差（旧后端/无偏差时就是本机时钟）。

    模块级纯函数，方便验收脚本直接钉住「时钟偏快不提前打」；MainWindow._sched_now 复用。
    """
    try:
        base = int(local_ts if local_ts is not None else time.time())
    except (TypeError, ValueError):
        base = int(time.time())
    try:
        return base + int((st or {}).get("clock_offset", 0) or 0)
    except (TypeError, ValueError):
        return base


# 云端取号（/api/next_order_number + /api/local_orders 上报）在主线程等待的上限（秒）。
# S1-09：旧值是 **30 秒** —— "连着但慢"（TCP 半开、代理抖动、云端 502 后重试）时，
# 点「开始打印」会冻结 30 秒（期间靠 processEvents 保活，界面基本不可用）。
# 现在 4 秒（3–5 s 区间）就放弃等待、**直接用本地 -L 临时号开打**（连线后由换号流程补报），
# 取号慢不该拦住出纸。⚠ 别调回 30：这是现场"卡 30 秒不打印"的直接原因。
ORDER_NUMBER_WAIT_S = 4

# 同时进行的 PDF 转换线程上限（2026-11 现场：一次拖入 28 个文件 = 28 个 Word 实例一起跑）。
# 每个 .doc/.docx 转换都会拉起一个自己的 WINWORD.EXE（converter 用 DispatchEx 私有实例），
# 并发一多就抢内存、抢字体缓存、抢 Normal.dotm，个别文件能卡几十秒甚至直接失败 ——
# 现场表现就是"转换完成了但那一行的页数一直没补上"。Word 本来就是串行干活的，
# 限成小并发 + 排队，总耗时几乎不变，稳定性差很多。见 `_convert_slots()`。
CONVERT_CONCURRENCY = 3

# 「这次转换是被取消的」哨兵页数（2026-11）。取消 != 失败：取消不该在日志里留「转换失败」，
# 也不该触发自动重试 —— 用户在清空标签页/退出时取消的转换会有几十个，别自己刷自己。
# ConvertWorker 用 -1 报告取消，`_on_convert_finished` 见到就静默返回。
CONVERT_CANCELLED = -1

# 转换并发闸门（进程内所有 ConvertWorker 共用一个）。懒建是为了让验收脚本能用
# 环境变量 HN_CONVERT_CONCURRENCY 把上限调小来验证"确实限住了"。
_CONVERT_SLOTS: "threading.Semaphore | None" = None


def _convert_slots() -> threading.Semaphore:
    """取（必要时创建）全局转换并发闸门。上限 = HN_CONVERT_CONCURRENCY（1~8）或 CONVERT_CONCURRENCY。"""
    global _CONVERT_SLOTS
    if _CONVERT_SLOTS is None:
        n = CONVERT_CONCURRENCY
        try:
            n = max(1, min(8, int(os.environ.get("HN_CONVERT_CONCURRENCY") or n)))
        except (TypeError, ValueError):
            pass
        _CONVERT_SLOTS = threading.Semaphore(n)
    return _CONVERT_SLOTS

# 无障碍自动打印的防抖窗口（毫秒）。同一订单的文件是**逐个下载完成**推送的，间隔可达数秒；
# 原来的 3000ms 会被"击穿"——每批先到的文件立即被当成整单处理并把队列 pop 清空
# （🔴-B4-2 现场实测：订单 #535 的 11 个文件分 7 批打印、同一订单号被上报 4 次）。
# 这是客户端能做的缓解；**更彻底的判据**是「本机已收到但还没 ready 的同订单任务」
# （`_auto_print_order_downloads_pending` + AUTO_PRINT_ORDER_SETTLE_MS，2026-11-23 见下）。
AUTO_PRINT_DEBOUNCE_MS = 8000

# 无障碍订单「等齐再打」的上限（毫秒）：同一订单的文件下载完成时间可能相差几十秒
# （2026-11-23 现场 HN20261122-0024：3 个文件同时推送，ready 分别是 22:00:33 / 22:01:03 /
# 22:01:08 —— 第一个文件就绪 8 秒后防抖到期，只拿 Turtle 一个文件建页开打，剩下两个
# 实验报告 30 秒后才到，于是同一订单被劈成两批、多翻一次纸、多建一个首页）。
# 本地能看到的「整单到齐」证据只有：本机已收到但还没 ready 的同订单任务
# （`_auto_print_order_downloads_pending`）。等它们全部 ready 再一次性建页开打；
# 文件一直下不下来也不能无限等 —— 超过这个上限就按已就绪的文件先打。
AUTO_PRINT_ORDER_SETTLE_MS = 180000

# ---- 标签页选择器几何口径（2026-10）----
# 需求：**无论有没有状态图标，−/＋ 按钮的位置都不许动**。
# 旧实现的 🔒/⏸ 是数字标签里的**文字前缀**，且随状态把标签宽度在 36/44/52 之间来回改：
# 标签一宽，右边的 ＋ 就被推着挪 8~16px（用户要按的位置会跑）。
# 新机制：数字标签只显示数字、宽度恒定；状态由**独立徽标**承担，徽标槽位恒定占位
# （无状态时只清空文字，既不 setVisible(False)——隐藏控件会被布局跳过同样挪位，
# 也不改宽度）。⇒ 加减按钮的几何与状态完全无关。
TAB_SWITCH_BTN = 32     # − / ＋ 按钮：圆角正方形（QSS 的 min/max 同值，改动需同步两处）
TAB_NUM_WIDTH = 36      # 数字标签：固定宽度，只放数字
TAB_BADGE_WIDTH = 24    # 状态徽标（🔒 已固定 / ⏸ 待人工翻纸 / 空）固定宽度
# 附加服务行左侧的「[徽标]标签页 N」同样按固定宽度处理（旧写法把 ⏸ 的说明拼进这一个标签，
# 文字一长就把右边的 派送/地点/优先级/首页 整排推走 —— 与加减按钮同一类隐患）。
# 78px：实测 12px 粗体下「标签页 12」= 72px（余量 ≥4px 由验收脚本按真实字体度量把关）。
TAB_SCOPE_WIDTH = 78

# 标签页状态的说明文案（唯一真相）：徽标/标签的 tooltip 用它，
# **不再拼进可见文字**（可见文字一长就会推走同行控件）。
TAB_FROZEN_HINT = "该标签页已固定（打印完成），不可再编辑。\n如需重打，请新建标签页。"
TAB_FLIP_HINT = ("本标签页有双面文件，而当前打印机不支持自动双面：\n"
                 "预约打印到点不会自动开始，需要人工点「开始打印」并在中途翻纸。\n"
                 "（无障碍打印不在此列：顾客要求的就是无人值守，会直接开始第 1 趟。）")
# 排队中（等上一单出纸 / 等纸叠打完第 2 趟）：**不是冻结** —— 这一单还没取号、没上报，
# 文件仍可增删，所以按钮只换文案、不 disable（同一页再点一次=按当前清单更新排队内容）。
TAB_QUEUED_HINT = ("本标签页已排队：等上一单打完/出纸槽清空后会自动开始，不用重复点。\n"
                   "排队期间仍可增删文件 —— 改完再点一次「开始打印」即可更新排队内容。")


# ============================================================
# 辅助工具
# ============================================================

# 优先级档位业务顺序（低→中→高）：主界面下拉与价格同步统一按此排序，
# 不依赖接口/配置文件的键顺序（后端 jsonify 会按 Unicode 排序，如 中→低→高）。
URGENCY_ORDER = ("低", "中", "高")


def _sort_urgency_keys(keys) -> list:
    """把优先级档位键按 低→中→高 排序；未知档位按原顺序追加在后。"""
    keys = list(keys)
    known = [k for k in URGENCY_ORDER if k in keys]
    rest = [k for k in keys if k not in URGENCY_ORDER]
    return known + rest


# ==================== 通用控件：滚轮转发过滤器 / 时间变体标签 / 计数控件 / 范围列表控件。（迁至 ui.widgets.common_widgets） ====================
from ui.widgets import common_widgets as _ui_common_widgets
globals().update({_n: getattr(_ui_common_widgets, _n) for _n in _ui_common_widgets._EXPORT_NAMES})



# ==================== 纯 UI 辅助函数：滚轮拦截 / 截断文件名 / 平滑滚动 / 窗口贴屏 / client_id / 对话框 body 接管等。（迁至 ui.helpers） ====================
from ui import helpers as _ui_helpers
from window_state_guard import lock_resize as _lock_dialog_resize
globals().update({_n: getattr(_ui_helpers, _n) for _n in _ui_helpers._EXPORT_NAMES})


# 「纯输入框」的按键隐藏规则：控件级 QSS，只把这一只数字框的上下箭头压成 0 宽。
# **别改用 setButtonSymbols(QAbstractSpinBox.NoButtons)**：Qt 的 QStyleSheetStyle 在
# 「应用了主题 QSS + NoButtons」时把编辑区算成 1px（CC_SpinBox/SC_SpinBoxEditField 返回
# width=1，lineEdit 也跟着 1px），数值永远画不出来 —— 2026-11-06 用户现场：默认任务参数
# 窗口的页边距/页眉/页脚六格整片空白，看着像卡死。与 QSS 里的 padding 无关（去掉 padding
# 照样 1px），只跟「有 QSS + NoButtons」这个组合有关。
# 保留 UpDownArrows + 按钮宽高为 0：编辑区按正常宽度算，键盘步进/校验语义不变，
# 主题其余样式仍从 app 级 QSS 继承（不能用全局规则，否则「自定义缩放」等该带箭头的也会被压平）。
_NO_BUTTONS_QSS = (
    "QAbstractSpinBox::up-button, QAbstractSpinBox::down-button,"
    "QAbstractSpinBox::up-arrow, QAbstractSpinBox::down-arrow"
    " { width: 0px; height: 0px; border: none; background: transparent; }")


def _order_time_variants(prefix: str, value: str) -> list[str]:
    """把时间戳展开成**由长到短**的候选文案：窄窗口退化为"省略秒"而不是裁掉数字。

    返回 `[完整, 去秒, 仅日期]`（无值时只有 "前缀 —"）。
    """
    val = str(value or "").strip()
    if not val:
        return [f"{prefix} —"]
    out = [f"{prefix} {val}"]
    if len(val) >= 19 and val[10] in " T":
        out.append(f"{prefix} {val[:16]}")      # 省略秒
        out.append(f"{prefix} {val[:10]}")      # 只剩日期
    elif len(val) >= 10:
        out.append(f"{prefix} {val[:10]}")
    return out


# ThemedCheckBox 已抽到 theme_widgets.py（硬规矩 8：新增复选框一律用它；
# 独立子窗口模块也要能 import，从 gui.py 拿会形成循环依赖）。
from theme_widgets import ThemedCheckBox  # noqa: E402  (放在 Qt/主题 import 之后)


# ── PDF 转换引擎下拉（编辑面板）─────────────────────────────────────────────
# 前 3 项是真实引擎（index ↔ 引擎名一一对应）；第 4 项只在「选区里的 Word 文件引擎不一致」时
# 出现，选中它 = **不写回**（各自保留原设置）。只读标签（「直接打印/图片渲染/…」）是另一回事，
# 它只有一个 item，且下拉整体禁用。
def _is_orders_paused(win) -> bool:
    """当前窗口是否处于「暂停接单」时段（兼容只带少量方法的测试桩窗口）。"""
    fn = getattr(win, "_pause_state_now", None)
    if callable(fn):
        try:
            return bool(fn().paused)
        except Exception:
            return False
    cfg = getattr(win, "_config", None)
    try:
        return bool(_order_schedule.evaluate_pause_state(
            getattr(cfg, "cloud_order_schedule", {}) if cfg is not None else {}).paused)
    except Exception:
        return False


ENGINE_BY_INDEX = {0: "word", 1: "wps", 2: "libreoffice"}   # 索引 → 引擎名
ENGINE_INDEX_OF = {v: k for k, v in ENGINE_BY_INDEX.items()}  # 引擎名 → 索引（别把两者搞反）
ENGINE_CHOICE_LABELS = ["Word", "WPS", "LibreOffice"]
ENGINE_MIXED_LABEL = "混合（各自保留）"
ENGINE_MIXED_TIP = "选中的 Word 文档引擎不一致，当前各自保留原设置；选一个具体引擎可统一改掉"

PPT_ENGINE_BY_INDEX = {0: "powerpoint", 1: "wps", 2: "libreoffice"}
PPT_ENGINE_INDEX_OF = {v: k for k, v in PPT_ENGINE_BY_INDEX.items()}
PPT_ENGINE_CHOICE_LABELS = ["PowerPoint", "WPS 演示", "LibreOffice"]
PPT_ENGINE_MIXED_TIP = "选中的演示文稿引擎不一致，当前各自保留原设置；选一个具体引擎可统一改掉"

# S0-09 / D-2（2026-10-23）：HTML 打印支持**永久删除**（转换器已不注册 .html/.htm，
# 且本机转换器禁止本地文件访问、禁用 JS）。拒绝文案只维护这一份，拖入/粘贴/对话框共用。
HTML_UNSUPPORTED_MSG = "本工具已不支持 HTML 文件，请另存为 PDF/DOCX 后打印"

# 份数区间（1–99）：右侧「份数」计数器 CounterWidget、Ctrl+= / Ctrl+- 快捷键、写回
# `job.copies` 的钳制都用这一组常量 —— 三处各写一个数字迟早对不上（现场表现就是
# 快捷键能加到 100，而面板收不回来）。
COPIES_MIN = 1
COPIES_MAX = 99


# ============================================================
# 自定义计数器控件
# ============================================================



# ============================================================
# 动态页码范围输入组件
# ============================================================

# 页码范围一行输入的**跨度上限**（仅在总页数未知时用于兜底）。
# 为什么需要：`_parse_range` 原先用 `set(range(start, end + 1))` 且**完全无上限**，
# 手输 "1-999999999" 会直接申请 30+ GB（表 + int 对象）→ MemoryError / 界面卡死
# （2026-10 审查 🔴-1）。跨度是"页码"不是"循环次数"——1 万页以上的一行输入在真实
# 文档里不存在，超过即按上限截断（只影响集合内容，不影响"格式是否合法"的判定）。
_RANGE_SPAN_CAP = 10000


# ==================== 手动双面弹窗：ManualDuplexDialog / PrevOrderDialog / _MsgBoxAboveFlipWindow。（迁至 ui.dialogs.manual_duplex_dialog） ====================
from ui.dialogs import manual_duplex_dialog as _ui_manual_duplex_dialog
globals().update({_n: getattr(_ui_manual_duplex_dialog, _n) for _n in _ui_manual_duplex_dialog._EXPORT_NAMES})

# ==================== 拆单打印常驻窗：SplitPrintDialog（空白页拆单 / 大作业分块共用，迁至 ui.dialogs.split_print_dialog） ====================
from ui.dialogs import split_print_dialog as _ui_split_print_dialog
globals().update({_n: getattr(_ui_split_print_dialog, _n) for _n in _ui_split_print_dialog._EXPORT_NAMES})


# ── 攒批队列：账本可视化 + 「我已取走」对账入口（2026-10）──────────────────────
#
# 为什么需要它：账本原先只记「第 1 趟该打什么」，从不记「纸还在不在」。用户打完一趟把纸
# 拿走（例如一个 3 页**单面**文件，第 2 趟三个槽位全是空白占位），程序仍按老计划去数进纸盒
# → 日志「没有待打的第二趟的纸叠」；更糟的是之后又混进含双面内容的单，整个纸叠第 2 趟错位
# 串页。本窗把「攒了哪些单 / 哪几页 / 第 2 趟要打什么 / 哪些纸已被取走」常驻展示，
# 撤走/放回一律由账本裁决（界面不自己判断），并把清单立即落盘。
#
# 物理事实（文案必须遵守）：出纸槽 face-down、后出的纸在**上面**。整叠不翻面搬回进纸盒后，
# 进纸盒从最上面取纸 ⇒ 第 2 趟取纸顺序 = 第 1 趟印刷顺序的逆序
# ⇒「进纸盒里最上面那几张」= 程序计划里**最后几个槽位**。若操作员抽走的不是程序登记的那些
# 纸，第 2 趟必然错位 —— 所以只有「**按本单的 first 约定算下来、第 2 趟全为空白占位**」的项
# 允许撤走（单面文件的纸 / 双面末张的空白槽），且开打前必须对数。


# ==================== 攒批队列弹窗：StackQueueDialog + 纸叠张数/页序文本辅助函数。（迁至 ui.dialogs.stack_queue_dialog） ====================
from ui.dialogs import stack_queue_dialog as _ui_stack_queue_dialog
globals().update({_n: getattr(_ui_stack_queue_dialog, _n) for _n in _ui_stack_queue_dialog._EXPORT_NAMES})


# ══════════════════════════════════════════════════════════════════════════════
# 打印机双面能力（人工盖章）—— 2026-10-17 现场事故的闭环入口
# ══════════════════════════════════════════════════════════════════════════════
# 为什么需要用户能自己盖章：能力"未确认"时程序按**旧行为**把双面请求交给驱动 —— 而
# HP LaserJet 1018/1020/1022 这类**没有自动双面器**的机型，驱动会虚报支持自动双面
# （DC_DUPLEX=1 且接受 Duplex=2，实测本机 USB005 队列 confidence=medium 报 true），
# 于是双面请求走的是**驱动程序自带的手动双面向导**（「双面打印说明」：偶数页先打 →
# 提示整叠搬回 → 再打奇数页）。现场后果：单页文件被驱动多吐一张空白页（2026-10-17
# 17:48，订单 HN20261017-0002），而且全程没走程序自己那套两趟控制器（manual_duplex）。
#
# 此前唯一能建档案的入口是命令行（tools/print_duplex_calibration.py），而档案又被旧版
# 客户端的整体落盘清空过一次（根因见 printer_config.py 顶部）⇒ 用户"明明校准过"却
# 发现双面又回到官方工具。所以补这个图形入口：
#   · 人工结论 capability_source="manual"，**不被后续自动探测覆盖**（apply_probe 保证）；
#   · 与打印机档案同一份数据（printer_config 层读写，GUI 不另开口子）。
CAP_ASK = "未确认（先按驱动双面提交）"
CAP_MANUAL = "不支持自动双面 —— 由程序分两趟 + 人工翻纸"
CAP_AUTO = "支持自动双面（驱动一次成型）"
_CAP_ITEMS = [CAP_ASK, CAP_MANUAL, CAP_AUTO]

_FIRST_ITEMS = ["奇数页先打（成品叠最上面是第 1 页）", "偶数页先打（镜像观感）"]


# ==================== 设置对话框：双面能力 / 打印速度 / 默认任务参数 / 打印缩放 / 空白页率拆单 / 大作业分块守卫。（迁至 ui.settings.setting_dialogs） ====================
from ui.settings import setting_dialogs as _ui_setting_dialogs
globals().update({_n: getattr(_ui_setting_dialogs, _n) for _n in _ui_setting_dialogs._EXPORT_NAMES})


# ── 默认任务参数 / xlsx 任务面板共用的下拉文案 ────────────────────────────────
# 两个入口（选项 → 默认任务参数…、右侧任务参数面板的表格模块）必须说同一套话、排同一个
# 顺序，否则"将所有列调整为一页"在两处显示成两个说法，用户会以为是两回事。
# 顺序与 printer_config 的 TASK_OPTION_FITS / TASK_OPTION_RANGES 逐位对应。
FIT_LABELS = ("无缩放", "将工作表调整为一页", "将所有列调整为一页", "将所有行调整为一页")
FIT_VALUES = ("none", "sheet", "cols", "rows")
# 打印范围：两个入口共用前三档文案。2026-11-06 按用户要求把小印智能助手的场景加回
# 「选定区域」—— 但它只出现在**表格任务面板**（不是全局默认参数）：Excel 的选区是会话内
# 高亮状态、不存进文件，无人值守 COM 拿不到，所以地址必须由调用方显式给出（面板输入框 /
# 小印的 xlsx_options.selection），引擎只负责把它写进临时副本的 PrintArea。
RANGE_LABELS = ("活动工作表", "整个工作簿", "忽略打印区域")
RANGE_VALUES = ("active", "workbook", "ignore_area")
XLSX_RANGE_LABELS = RANGE_LABELS + ("选定区域",)
XLSX_RANGE_VALUES = RANGE_VALUES + ("selection",)
# 「工作表」下拉的第一项（= 不选表）。它不是 RANGE_VALUES 那种枚举，而是"文件里现有哪些表"
# 的动态列表的第一项；文案里**不放**文件名，因为文件名已经显示在任务行上，重复只会把
# QComboBox 撑宽。
XLSX_WORKSHEET_FOLLOW_LABEL = "跟随文件"
IMAGE_ORIENT_LABELS = ("自动方向", "横向", "竖向")
IMAGE_ORIENT_VALUES = ("auto", "landscape", "portrait")

# ── 演示文稿版式（2026-12 用户需求：打印板式与讲义配置）─────────────────────
# 与 ppt_printer.DEFAULT_PRINT_OPTIONS 同一套键名；文案按右侧面板的宽度尽量短。
PPT_LAYOUT_LABELS = ("幻灯片", "讲义", "备注页", "大纲")
PPT_LAYOUT_VALUES = ("slides", "handouts", "notes", "outline")
# 右侧面板合并「幻灯片/讲义」：选「幻灯片」直接显示每页幻灯片数（1=整页幻灯片，>1=讲义）
PPT_LAYOUT_PANEL_LABELS = ("幻灯片", "备注页", "大纲")
PPT_LAYOUT_PANEL_VALUES = ("slides", "notes", "outline")
PPT_SLIDES_PER_PAGE_LABELS = ("1 张", "2 张", "3 张", "4 张", "6 张", "9 张")
PPT_SLIDES_PER_PAGE_VALUES = (1, 2, 3, 4, 6, 9)
PPT_ORDER_LABELS = ("水平", "垂直")
PPT_ORDER_VALUES = ("horizontal", "vertical")
PPT_ORIENTATION_LABELS = ("自动", "纵向", "横向")
PPT_ORIENTATION_VALUES = ("auto", "portrait", "landscape")

# ── 颜色模式 / 对照 / 通用每版多页（2026-12 收官功能包）────────────────────────
COLOR_MODE_LABELS = ("灰度", "纯黑白", "彩色")
COLOR_MODE_VALUES = ("grayscale", "bw", "color")
COLLATE_LABELS = ("对照（1,2,3 1,2,3）", "非对照（1,1,1 2,2,2）")
NUP_PANEL_LABELS = ("每版 1 页（正常）", "每版 2 页", "每版 4 页", "每版 6 页", "每版 8 页", "每版 16 页")
NUP_PANEL_VALUES = (1, 2, 4, 6, 8, 16)

# ── 打印缩放（选项 → 打印缩放…，2026-11-18 用户需求）────────────────────────────
# 与上面那套 xlsx 的「缩放」（FIT_LABELS，Excel 版式自己的 Zoom/FitToPages）**不是一回事**：
# 这里说的是"PDF 页面按多大比例画到纸上"，Word/PDF/图片都吃这一项；表格不受影响。
SCALE_MODE_LABELS = ("调整为可打印区域大小（超出时缩小，不放大）",
                     "实际大小（100%）",
                     "自定义百分比")
SCALE_MODE_VALUES = (SCALE_FIT, SCALE_ACTUAL, SCALE_PERCENT)
# 右侧「任务参数」面板那一行用的是短文案（面板可以被拖到 ~180px，长句会被省略号吃掉）
SCALE_PANEL_LABELS = ("适合可打印区", "实际大小（100%）", "自定义百分比")
ORIENTATION_LABELS = ("纵向", "横向")
ORIENTATION_VALUES = ("portrait", "landscape")


def _md_engine_entries() -> tuple[list[tuple[str, str]], list[str]]:
    """Markdown 引擎下拉项 + 本机缺失的引擎清单（Phase 0.3，「缺什么就灰什么」）。

    返回 `([(value, label), ...], [缺失的 value, ...])`。探测失败一律**按缺失处理**
    （灰掉比"选完才发现跑不起来"好）；`auto` 永远可用。
    """
    try:
        from converter import MD_ENGINE_LABELS, _find_headless_browser, _find_pandoc, _find_wkhtmltopdf  # noqa: PLC0415
        labels = dict(MD_ENGINE_LABELS)
    except Exception:  # noqa: BLE001 —— converter 不可用时只留 auto
        return [("auto", "自动（有公式用浏览器）")], ["wkhtmltopdf", "browser", "pandoc"]
    entries = [(v, labels.get(v, v)) for v in ("auto", "wkhtmltopdf", "browser", "pandoc")]
    missing: list[str] = []
    try:
        if not _find_wkhtmltopdf():
            missing.append("wkhtmltopdf")
    except Exception:  # noqa: BLE001
        missing.append("wkhtmltopdf")
    try:
        if not _find_headless_browser():
            missing.append("browser")
    except Exception:  # noqa: BLE001
        missing.append("browser")
    try:
        if not _find_pandoc():
            missing.append("pandoc")
    except Exception:  # noqa: BLE001
        missing.append("pandoc")
    return entries, missing


# ══════════════════════════════════════════════════════════════════════════
# 设置窗口（选项 → 设置…）
#
# 2026-11-27 用户要求：云端连接 / 默认任务参数 / 打印缩放 / 空白页率拆单 /
# 打印速度 / 打印机双面能力 / 开机自启 七项设置不再各弹一个框，统一收进一个
# 独立窗口，参考 Windows 设置：左侧分类列表、右侧表单。
#
# 两条实现原则：
#   ① 老对话框**不重写** —— 把它们的 layout 内容整体搬进普通 QWidget 当页面
#      （_adopt_dialog_body），对话框对象只留作「无头控制器」（values() / _on_reset()
#      读的是它自己的控件）。五个老设置框的表单、校验、归一逻辑一行不改，行为和
#      以前单独弹窗完全一致；也避开了「把 QDialog 当子控件塞进去」的坑
#      （那样 Esc/Enter 仍会触发 accept()/reject()，把那一页 hide 掉）。
#   ② 保存是**按页**的（和原来每个对话框的「保存」语义一致）：切页不丢改动；
#      关窗时若还有没保存的页，一次性问「保存并关闭 / 不保存 / 取消」。
# ══════════════════════════════════════════════════════════════════════════

_SETTINGS_DEAD_BUTTONS = ("保存", "取消", "关闭")


# ==================== 设置页：SettingsPage 体系（启动 / 云端 / 默认任务 / 缩放 / 空白页率 / 大作业守卫 / 速度 / 双面能力）。（迁至 ui.settings.settings_pages） ====================
from ui.settings import settings_pages as _ui_settings_pages
globals().update({_n: getattr(_ui_settings_pages, _n) for _n in _ui_settings_pages._EXPORT_NAMES})


_SETTINGS_PAGES = (
    ("startup", StartupSettingsPage),
    ("cloud", CloudSettingsPage),
    ("default_task", DefaultTaskOptionsPage),
    ("print_scale", PrintScalePage),
    ("blank_split", BlankSplitPage),
    ("big_job_guard", BigJobGuardPage),
    ("print_speed", PrintSpeedPage),
    ("duplex", DuplexCapabilityPage),
)


# ==================== SettingsWindow：选项 → 设置… 统一设置窗口。（迁至 ui.settings.settings_window） ====================
from ui.settings import settings_window as _ui_settings_window
globals().update({_n: getattr(_ui_settings_window, _n) for _n in _ui_settings_window._EXPORT_NAMES})


# ============================================================
# 打印工作线程
# ============================================================



# 等「上一个任务的纸出完」的上限（秒）：与 wait_for_output 的既有上限一致 —— 等不到
# （队列卡住 / 打印机离线）就按既有「队列没排空」口径继续，绝不把整个流程吊死。
QUEUE_GATE_TIMEOUT_SEC = 120.0

# 攒批第 1 趟开打前的「出纸槽静默期」（秒）：上一单刚出完纸，得给操作员时间把它拿走。
# 2026-11-02 事故（订单 HN20261102-0003 判失败）：它的 2 张纸 08:19:08 刚交给 spooler，
# 08:19:12 攒批第 1 趟就开打 —— 那 2 张还躺在出纸槽里，被整叠压住；08:21 人工翻纸时
# 连它们一起翻面，背面印上了别人的内容（整单作废，用户 08:32 重传了一遍）。
# 攒批的"出纸槽独占"（铁律①）只认内部账本 `_stack.count`，从不问物理槽里有没有刚出的纸
# ⇒ 用 spooler 队列 + 这个静默期把缺口补上（只拦"作为新单入叠"，普通打印不受影响）。
STACK_TRAY_SETTLE_SEC = 60.0


def count_pending_print_jobs(printer_name: str = "") -> int:
    """打印队列里还有几个作业（**只读**：不发、不删、不暂停任何作业）。

    用途：判断「上一个任务是不是还在出纸」。返回 -1 = 探测不了（没有 win32print /
    队列名不存在）—— 调用方一律当作"没有上一个任务"，绝不因为探测失败凭空等两分钟。
    """
    try:
        import win32print
        printer = printer_name or win32print.GetDefaultPrinter()
        handle = win32print.OpenPrinter(printer)
        try:
            try:
                jobs = win32print.EnumJobs(handle, 0, -1, 1) or []
            except TypeError:          # 个别 pywin32 版本不接受 -1 表示"全部"
                jobs = win32print.EnumJobs(handle, 0, 9999, 1) or []
        finally:
            win32print.ClosePrinter(handle)
        return len(jobs)
    except Exception:
        return -1


# ==================== 字体 Worker：FontCheckWorker / CloudAutoInstallWorker / CloudAutoUploadWorker。（迁至 ui.workers.font_workers） ====================
from ui.workers import font_workers as _ui_font_workers
globals().update({_n: getattr(_ui_font_workers, _n) for _n in _ui_font_workers._EXPORT_NAMES})


# ── 字体缺失详情（2026-11-15 用户需求）────────────────────────────────────
# 现场：用户按提示去网上找字体，可提示里的名字只能看不能抄（行 tooltip 一挪走就没了），
# 而且「本机没装」和「PDF 没嵌入」两种缺混在一句话里 —— 不知道该搜谁、装了到底有没有用。
# 这里给一份可整段复制的清单 + 一条装字体的捷径（拷进当前用户的字体目录）。


# 「PDF 没嵌字形」这一条其实有两种下场（2026-11-18 用户现场：Times/Arial 全装齐了，
# 详情窗却把「打印时用系统字形渲染」贴在这几个西文名后面，还跟着四步「怎么补字体」，
# 看起来像"装了却没替换"）：
#   · 中文/日韩字体 —— system_fonts 装了 MuPDF 的 CJK 回调，本机装了同名族就用本机字形；
#   · 拉丁字体（Times/Arial/...）—— 不接管，走 MuPDF 内置等价字形，装不装纸面都一样。
# 分派判据只有 font_check.uses_system_glyphs() 一处，别再写死一句话。
FONT_NOTE_SYSTEM_GLYPH = "打印时用系统字形渲染"
FONT_NOTE_BUILTIN_GLYPH = "西文不做字形替换，打印用内置等价字形（笔画略有差别，页数/分页不变）"


def _font_name_list(raw) -> list:
    """一列字体名 → 显示用清单：去空、去不可见名、同名只留一次（旧配置里存过重复）。

    2026-12-03 现场：`金工实习报告封面及格式.docx` 的 `w:rFonts` 写成 `"ˎ̥"`（U+02CE + U+0325，
    两个组合附加符号）⇒ 详情窗里是一条**空白条目**，还上报成了云端字体需求。解析侧
    （`font_check._is_real_font`）已经不再产出这种名字，这里再兜一层：修复前落盘的旧配置、
    以及以后任何新的坏名字写法，都不能再渲染成空白行。
    """
    return list(dict.fromkeys(
        str(x) for x in (raw or [])
        if str(x).strip() and font_check.has_visible_text(str(x))))


def _font_help_names(job) -> tuple:
    """(本机没装的名字, PDF 里没嵌入字形的名字, 文件里写坏的名字)。

    同名只留一次（旧配置里存过重复）。第三类 `黑体;黑体` 是**文件自己写坏**的：
    Word 拿它当一个字体名去匹配，永不命中 ⇒ 静默回落默认字体；装「黑体;黑体」这个名字
    的字体救不了（不存在这个名字）。转换前 converter 会在副本上把它修成「黑体」，
    所以第一类里会同时出现修好后的族名 —— 那个是文档真正要用、缺了才该装的。
    """
    miss = _font_name_list(getattr(job, "missing_fonts", []))
    ne = _font_name_list(getattr(job, "nonembedded_fonts", []))
    bad = _font_name_list(getattr(job, "bad_font_names", []))
    return miss, ne, bad


def drop_stale_pdf_for_broken_fonts(job) -> bool:
    """文件字体名写坏了 ⇒ 旧版本转出来的缓存 PDF 用的是「回落字体」那一份，不能再用。

    2026-11-25：升级前 `黑体;黑体` 会被 Word 当不存在的名字、整篇回落宋体，那份 PDF 已经进了
    `pdf_cache`；升级后如果还命中它，界面说「打印时会自动修正」，纸面却仍是宋体。
    这里只清**内存引用**、不删文件：PrintWorker 见 `cached_pdf` 为空会按修好的副本现转
    （`→ 正在转换为 PDF...`），转完写回的就是修好的那份 ⇒ 下一次自然命中正确缓存。
    只对 `.docx` 生效（.doc 是二进制、不做这种修复，见 converter）。

    返回 True = 确实清掉了一份旧引用（调用方据此记日志）。
    """
    try:
        if not [x for x in (getattr(job, "bad_font_names", []) or []) if str(x).strip()]:
            return False
        if not getattr(job, "cached_pdf", ""):
            return False
        _fp = str(getattr(job, "file_path", "") or "")
        if os.path.splitext(_fp)[1].lower() != ".docx":
            return False
        job.cached_pdf = ""
        return True
    except Exception:
        logger.debug("作废旧缓存（字体名写坏）失败", exc_info=True)
        return False


def _cloud_annot(name: str, cloud_map: dict | None) -> str:
    """字体名后面的云端标记（2026-11-29 云端字体库）。没有清单就返回空串。"""
    m = (cloud_map or {}).get(name)
    if not m:
        return ""
    st = m.get("status")
    font = m.get("font") or {}
    size = int(font.get("size") or 0)
    if st == font_cloud.AVAILABLE:
        return "    ☁ 云端有，可一键装（%s）" % (
            "%.1f MB" % (size / 1024.0 / 1024.0) if size >= 1024 * 1024
            else ("%.0f KB" % (size / 1024.0) if size else "大小未知"))
    if st == font_cloud.SUBSET:
        g = int(font.get("glyphs") or 0)
        return "    ☁ 云端只有子集（%s 字形），装上也救不了别的文件" % (g or "少量")
    if st == font_cloud.MISMATCH:
        return "    ☁ 云端有同名文件但实为「%s」，不能装" % (font.get("family") or "别的字体")
    if st == font_cloud.MISSING:
        return "    ☁ 云端还没有，已上报（等别的设备）"
    if st == font_cloud.EXEMPT:
        return "    ☁ Word 云字体，不需要安装"
    return ""


# ==================== 杂项弹窗：字体帮助窗口 + 帮助文本 / 更新通道选择窗口。（迁至 ui.dialogs.misc_dialogs） ====================
from ui.dialogs import misc_dialogs as _ui_misc_dialogs
globals().update({_n: getattr(_ui_misc_dialogs, _n) for _n in _ui_misc_dialogs._EXPORT_NAMES})


# ==================== 打印 Worker：PrintWorker —— 统一 PDF 打印流程（GDI 优先）、手动双面两趟、攒批第 2 趟、大作业分块与出纸等待、失败记账与补救台账。（迁至 ui.workers.print_worker） ====================
from ui.workers import print_worker as _ui_print_worker
globals().update({_n: getattr(_ui_print_worker, _n) for _n in _ui_print_worker._EXPORT_NAMES})



# ==================== 半成品补救弹窗：DuplexRemedyDialog。（迁至 ui.dialogs.duplex_remedy_dialog） ====================
from ui.dialogs import duplex_remedy_dialog as _ui_duplex_remedy_dialog
globals().update({_n: getattr(_ui_duplex_remedy_dialog, _n) for _n in _ui_duplex_remedy_dialog._EXPORT_NAMES})


def _pdf_cache_usable(path: str) -> bool:
    """pdf_cache 里那份 PDF 能不能当真命中用（🟡7，2026-11-10 体检）。

    离线分支原来只写 `os.path.isfile(cached_pdf)`：转换中途断电/磁盘满会留下
    0 字节或半截文件，于是「缓存命中」把一页都没写成的文件拿去打印/报页数 ——
    在线分支（cloud_client._get_cached_pdf）和 Excel 分支都会验 %PDF 头并自愈，
    这里对齐同一条判据：存在、不算太小、开头是 %PDF-。
    """
    try:
        if not path or not os.path.isfile(path):
            return False
        if os.path.getsize(path) < 1024:
            return False
        with open(path, "rb") as f:
            return f.read(5) == b"%PDF-"
    except OSError:
        return False


# ==================== 转换 Worker：ConvertWorker / StageFilesWorker。（迁至 ui.workers.convert_workers） ====================
from ui.workers import convert_workers as _ui_convert_workers
globals().update({_n: getattr(_ui_convert_workers, _n) for _n in _ui_convert_workers._EXPORT_NAMES})



def _cleanup_temp(path: str | None) -> None:
    if path and os.path.isfile(path):
        try:
            os.remove(path)
        except OSError:
            pass


# ============================================================
# 添加文件的「重活」：复制工作副本 / 读页数与末页空白 / 方向与引擎探测
# ============================================================

# 图片后缀（与 _add_files_to_table 的 allowed_types 保持一致）
_IMAGE_EXTS = frozenset({".jpg", ".jpeg", ".png", ".bmp", ".gif", ".webp"})


def _file_md5(path: str) -> str:
    """整文件 MD5（64KB 分块，不占内存）。失败返回空串 —— 缓存只是加速，算不出来照旧转换。"""
    try:
        import hashlib
        m = hashlib.md5()
        with open(path, "rb") as f:
            for chunk in iter(lambda: f.read(65536), b""):
                m.update(chunk)
        return m.hexdigest()
    except Exception as e:
        logger.warning(f"计算 MD5 失败（不影响打印，只是用不上转换缓存）: {path} → {e}")
        return ""


# ============================================================
# ============================================================
# DropTableWidget — 支持拖放文件
# ============================================================

# ==================== DropTableWidget：支持文件拖放排序的表格控件。（迁至 ui.widgets.drop_table） ====================
from ui.widgets import drop_table as _ui_drop_table
globals().update({_n: getattr(_ui_drop_table, _n) for _n in _ui_drop_table._EXPORT_NAMES})



# ============================================================
# 外部打印监视（A 档最小版：只检测 + 记账，不阻断出纸）
# ============================================================

# ==================== 外部打印弹窗：外部打印桥 / 页数补录提示 / 外部打印账本窗口。（迁至 ui.dialogs.external_print_dialog） ====================
from ui.dialogs import external_print_dialog as _ui_external_print_dialog
globals().update({_n: getattr(_ui_external_print_dialog, _n) for _n in _ui_external_print_dialog._EXPORT_NAMES})


# ============================================================
# CloudTaskListWindow — 云端任务列表窗口（v7：替代单任务弹窗）
# ============================================================

# ==================== 云端弹窗：云端任务列表窗口 / 离线未同步订单窗口。（迁至 ui.dialogs.cloud_dialogs） ====================
from ui.dialogs import cloud_dialogs as _ui_cloud_dialogs
globals().update({_n: getattr(_ui_cloud_dialogs, _n) for _n in _ui_cloud_dialogs._EXPORT_NAMES})



# ============================================================
# S1-09：离线未同步订单窗口
# ============================================================



# ============================================================
# 发现新版本：左 COS 加速通道 / 右 GitHub Release
# ============================================================



# ============================================================
# 主窗口
# ============================================================


def repair_landscape_duplex_modes(tabs) -> int:
    """一次性修复：把「横版 + 双面 + 不是短边」的既有 job 改成短边翻转。

    为什么需要（2026-12-02 现场）：旧版把「默认任务参数」**整份**落盘，里面带着与出厂默认
    同值的 `duplex_mode="long-edge"`；加文件逻辑是「配置里有值就优先」，于是「按页面方向
    推导」被永久短路 —— 横向 2 页 PDF 落成「双面(长边)」，第 2 趟背面方向就是错的。
    配置侧的迁移（`PrinterConfig.load`）只管**以后**新增的文件；已经躺在标签页里的 job
    是历史值，只能就地改。只在迁移标记触发的那一次启动里调用。

    边界：冻结标签页（已上报订单的账目快照）**一个字段都不许动**；单面、竖版、方向未知、
    已经是短边的行都不动。操作员之后仍可在编辑面板里改回长边。

    返回改了多少行（供日志）。抽成模块级函数是为了能被验收脚本直接驱动（不用起整个窗口）。
    """
    fixed = 0
    try:
        for tab in (tabs or {}).values():
            if getattr(tab, "frozen", False):
                continue
            for job in (getattr(tab, "jobs", None) or []):
                if (str(getattr(job, "duplex", "off")) == "on"
                        and str(getattr(job, "orientation", "") or "").lower() == "landscape"
                        and str(getattr(job, "duplex_mode", "") or "") != "short-edge"):
                    job.duplex_mode = "short-edge"
                    fixed += 1
    except Exception:
        logger.warning("启动修复：横向文件的双面模式改写失败", exc_info=True)
    return fixed


# ==================== 双面/补救 Worker：DuplexFlushWorker / DuplexRemedyWorker / SpeedCalibrationWorker / _DeferManualDuplex。（迁至 ui.workers.duplex_workers） ====================
from ui.workers import duplex_workers as _ui_duplex_workers
globals().update({_n: getattr(_ui_duplex_workers, _n) for _n in _ui_duplex_workers._EXPORT_NAMES})
from ui.mixins.ops_mixin import OpsMixin
from ui.mixins.font_mixin import FontMixin
from ui.mixins.tabs_mixin import TabsMixin
from ui.mixins.table_order_mixin import TableOrderMixin
from ui.mixins.table_view_mixin import TableViewMixin
from ui.mixins.cloud_sync_mixin import CloudSyncMixin
from ui.mixins.auto_print_mixin import AutoPrintMixin
from ui.mixins.manual_duplex_mixin import ManualDuplexMixin
from ui.mixins.duplex_stack_mixin import DuplexStackMixin
from ui.mixins.stack_flush_mixin import StackFlushMixin
from ui.mixins.ui_build_mixin import UiBuildMixin
from ui.mixins.convert_worker_mixin import ConvertWorkerMixin
from ui.mixins.file_intake_mixin import FileIntakeMixin
from ui.mixins.print_queue_mixin import PrintQueueMixin
from ui.mixins.convert_callback_mixin import ConvertCallbackMixin

class MainWindow(OpsMixin, FontMixin, TabsMixin, TableViewMixin, TableOrderMixin, CloudSyncMixin, AutoPrintMixin, ManualDuplexMixin, DuplexStackMixin, StackFlushMixin, UiBuildMixin, ConvertWorkerMixin, FileIntakeMixin, PrintQueueMixin, ConvertCallbackMixin, QMainWindow):
    """HN 本地打印工具 — 主窗口"""

    # 表格列索引常量
    COL_FILE, COL_COPIES, COL_DUPLEX, COL_RANGE, COL_PAGES, COL_ORIENT, COL_ENGINE, COL_COST = range(8)

    # 图片扩展名（含 tiff/tif：小程序允许上传，本地工具需同样识别为图片 → 双面/页码范围无意义）
    IMAGE_EXTS = {".jpg", ".jpeg", ".png", ".bmp", ".gif", ".webp", ".tiff", ".tif"}

    # 连线后同步的网络操作统一放到后台线程，避免阻塞 UI；结果/日志经信号回主线程
    _cloudConnSyncLog = Signal(str)   # 后台同步网络 → 主线程 _log 的安全通道
    _ownerComboRefreshed = Signal()   # 成员名单同步完成 → 主线程刷新归属下拉
    _tabDisplayRefresh = Signal()     # 后台同步中换号完成后 → 主线程刷新标签页显示
    _configSaveFailed = Signal(str)   # 配置写盘失败（任意线程）→ 主线程提示（体检 🔴18）
    _pricingSynced = Signal()         # 打印价格同步完成（可能来自后台线程）→ 主线程刷新 UI
    _offlineStateChanged = Signal()   # 本地订单库变了（可能来自后台同步线程）→ 主线程刷角标/明细窗
    _updateCheckDone = Signal(object) # 自更新后台线程 → 主线程结果 (kind, manifest, manual)
    _updateProgress = Signal(int, int) # 更新下载进度（已下载, 总大小）→ 主线程进度弹窗

    def __init__(self, config_path: str = "print_config.json", theme_manager: ThemeManager | None = None):
        super().__init__()
        self._config_path = config_path
        self._config = PrinterConfig.load(config_path)
        # ── 集合（捆绑，2026-12-01 计划 Phase 2）──
        # 权威存储在**独立文件** `tab_bundles.json`（同目录）：旧版客户端整体落盘
        # print_config.json 时会抹掉它不认识的键，集合是用户手工整理的成果，不能陪葬。
        # `_bundle_groups` 是「集合 id → 成员 job 的 id() 列表」的内存索引（按当前页列表序），
        # 只用于表格显示与"首行/成员"判定，`_fill_table_row` 读它，别处不要各自遍历列表。
        self._bundles: dict = tab_bundles.load(self._config_path)
        self._bundle_groups: dict[str, list[int]] = {}
        self._restore_bundles_on_start()
        # P1（审计 2026-12）：配置落盘锁。后台线程（价格同步/成员名单同步/本地订单上传）
        # 与主线程会并发写同一份 print_config.json，save() 的 tmp+os.replace 只保证
        # 单次写不撕裂，不保证并发调用不互相覆盖，故在此串行化。
        self._config_save_lock = threading.Lock()
        # 体检 🔴18：配置写盘失败的提示通道必须在**构造期**就接上（以前挂在
        # _setup_cloud_client 里，云端没启用时这条路根本不存在，失败就彻底无声）。
        self._config_save_fail_ts: float = 0.0
        self._configSaveFailed.connect(self._on_config_save_failed)
        self._worker: Optional[PrintWorker] = None
        # ── 打印队列（2026-11-23 用户需求）──
        # 打印机正忙时点「开始打印」不再被拒绝：这一批排进「🖨 打印列表」，前面打完自动接上。
        # 队列项持有**同一批 PrintJob 对象**（不复制 —— 打印收尾要把 order_number/sent 写回
        # 标签页的那几行）。落盘形态见 printer_config.PrinterConfig.print_queue。
        self._print_queue: list[dict] = []
        self._print_queue_seq = 0
        self._print_queue_draining = False
        # 「添加文件」的后台批次（复制工作副本 / 解析文件属性，见 StageFilesWorker）：
        # 同一时刻只有一个在跑，其余按标签页排队 —— 主线程一段都不许再同步复制文件。
        self._staging_worker = None
        self._staging_queue: list = []
        self._staging_batch_tab = None
        # ── 手动双面「半成品补救」（2026-11-10）──
        # 翻纸被跳过/超时/第 2 趟失败时，这一单的纸只出了一半；这里保存补打线程、
        # 常驻补救窗、菜单项与"本批出现过半成品"标记（用来把收尾文案从
        # 「全部完成」改成「N 个批次待补救」，避免骗自己说全打完了）。
        self._remedy_worker: Optional[DuplexRemedyWorker] = None
        self._remedy_dialog: Optional[DuplexRemedyDialog] = None
        self._remedy_action = None
        self._batch_stalled = False
        self._pending_jobs: list[PrintJob] = []
        self._theme_manager = theme_manager
        self._last_dir = self._config.last_dir
        self._copy_total_btn: Optional[QPushButton] = None
        self._copy_total_timer: Optional[QTimer] = None
        self._all_printed = False  # 是否已完成全部打印

        # ── 顺序/集合/选中的诊断日志状态（2026-12-02）──
        # 见 `_order_dbg_*`：`_order_dbg_suppress` 在表格重建/恢复选区期间压掉瞬态
        # selectionChanged（否则一次重建会连发十几条"取消选中"，真变化反而淹没）；
        # `_order_dbg_prev_sel` 是上一次选中快照（算新增/取消/位置变化）；
        # `_order_dbg_table_sig` 是上一次表格的 (标签页, 文件对象序列)，用来看"文件位置变了"。
        self._order_dbg_suppress = 0
        self._order_dbg_prev_sel = []      # 空列表 = "还没有选中"，第一次点选才算新增
        self._order_dbg_table_sig = None

        # ── 文件日志 ──
        # 日志目录统一在 %APPDATA%\HN打印工具\logs（安装覆盖不丢日志）
        import paths as _paths
        self._log_dir = _paths.logs_dir()
        os.makedirs(self._log_dir, exist_ok=True)
        self._file_logger = logging.getLogger("hn_local_tool")
        self._file_logger.setLevel(logging.DEBUG)
        if not self._file_logger.handlers:
            # 按天分文件（2026-10-28 用户要求）：logs/2026-10-28.log，跨午夜自动落到新文件。
            # 文件命名、「读日志尾部」「清理 30 天以上」都在 daily_log 一处（同一个模块）。
            # keep_days=30：2026-10-30 用户要求，30 天以上的日文件在启动/跨天换文件时自动删。
            import daily_log

            def _on_logs_pruned(gone, _win=self):
                # 在 Handler 的锁内被调用 ⇒ 不能直接写 GUI（会重入日志）；延迟到事件循环再落一行。
                try:
                    QTimer.singleShot(0, lambda: _win._log(
                        f"🧹 日志清理：删除 {len(gone)} 个超过 "
                        f"{daily_log.KEEP_LOG_DAYS} 天的日志文件"))
                except Exception:
                    pass

            _handler = daily_log.make_handler(self._log_dir, keep_days=daily_log.KEEP_LOG_DAYS,
                                              on_prune=_on_logs_pruned)
            # 2026-11-19：把 handler 也挂到 root 之后，这两个模块的 INFO 会**写两遍** ——
            # 它们本来就把同一条文案通过回调镜像进 GUI（`_emit_log` / cloud_client 的日志
            # 回调 → `_log` → "hn_local_tool"），root 再落一次档案就重复了。只放行它们的
            # WARNING 及以上（那才是这次要补上的、以前一条都进不了文件的部分）。
            class _MirrorDupFilter(logging.Filter):
                _MIRRORED = frozenset({"print_watch", "cloud_client"})

                def filter(self, record):   # noqa: D102
                    if record.levelno < logging.WARNING:
                        if str(record.name).split(".", 1)[0] in self._MIRRORED:
                            return False
                    return True

            _handler.addFilter(_MirrorDupFilter())
            self._file_logger.addHandler(_handler)
            # 🟠 2026-11-19（"外部打印监视在跑却一条也不记"的排障坑）：文件 handler 只挂在
            # "hn_local_tool" 上，而 main.py 的 basicConfig 只到 stdout —— 于是
            # print_watch / cloud_client / offline_sync 这些 `logging.getLogger(__name__)`
            # 的模块日志**一次都没进过日志文件**（当天日志里 WARNING/ERROR 是 0 行，真出事了
            # 现场什么也看不到）。这里把同一个 handler 也挂到 root：模块 WARNING 直落文件；
            # "hn_local_tool" 自身不再向 root 传播（否则同一行会被写两遍）。
            try:
                _root = logging.getLogger()
                if _handler not in _root.handlers:
                    _root.addHandler(_handler)
                    if _root.level == logging.WARNING or _root.level == logging.NOTSET:
                        _root.setLevel(logging.INFO)
                    self._file_logger.propagate = False
            except Exception as e:
                logger.debug(f"挂载 root 日志 handler 失败: {e}")
        # 2026-11-01 用户要求：每次启动都把当前版本号写进日志文件 —— 自更新/覆盖安装之后
        # 想确认「今天这一整天跑的到底是哪个版本」，直接翻 logs/YYYY-MM-DD.log 第一行就够。
        self._file_logger.info(f"HN 本地打印工具启动 · 版本 v{APP_VERSION}")

        # ── 云端直连自检 ──
        # 本机若开着 Clash/mihomo 之类代理（HTTP_PROXY/HTTPS_PROXY/ALL_PROXY 或系统代理），
        # 打印工具的云端流量会默认走代理：代理节点/规则异常时表现为「TCP 连上但收不到数据」，
        # 长连接还会在代理重载配置时被掐掉（长期挂后台尤其明显）。此处把云端主机登记进
        # 本进程 NO_PROXY 直连，并留一行日志便于事后判断断连是不是代理造成的。
        try:
            import net_direct
            net_direct.ensure_direct(self._config.cloud_api_url, self._config.cloud_ws_url)
            info = net_direct.describe(self._config.cloud_api_url)
            if info:
                self._file_logger.info("☁ 云端直连: " + info)
        except Exception as e:
            self._file_logger.warning(f"云端直连自检失败（不影响启动）: {e}")

        # ── 启动清理：上次会话遗留的"已完成订单"标签页 ──
        # 全部 job 均已打印成功（sent=True）的标签页在正常退出时已由 closeEvent 自动清理；
        # 此处兜底覆盖进程崩溃/强杀场景，避免已完成订单越积越多。
        tabs = self._config.tabs
        if tabs:
            kept_tabs = {}
            removed_count = 0
            for key, tab in tabs.items():
                jobs = tab.jobs or []
                if jobs and all(getattr(j, 'sent', False) for j in jobs):
                    removed_count += 1
                    continue  # 已完成订单 → 启动即清理
                kept_tabs[key] = tab
            if removed_count:
                self._config.tabs = kept_tabs if kept_tabs else {"1": self._make_new_tab()}
                if self._config.active_tab not in self._config.tabs:
                    self._config.active_tab = next(iter(self._config.tabs))
                self._save_config(sync_ui=False)
                self._file_logger.info("启动清理：已移除 %d 个已完成订单标签页", removed_count)

        # ── 启动修复：旧版"整份落盘"的默认任务参数把横向文件钉成了长边翻转 ──
        # （2026-12-02 现场：横向 2 页 PDF 显示「双面(长边)」→ 第 2 趟背面方向不对）
        # 配置侧迁移在 PrinterConfig.load 里做（把 duplex_mode 恢复成"自动"），但已经
        # 躺在标签页里的 job 是历史值，只能就地改：**横版 + 双面 + 不是短边** ⇒ 短边。
        # 只动未锁定的标签页（冻结页 = 已上报订单快照，任何字段都不许改），且只做一次
        # （迁移标记随配置落盘）；操作员之后仍可在编辑面板改回长边。
        if getattr(self._config, "duplex_mode_migrated_now", False):
            self._config.duplex_mode_migrated_now = False
            _fixed = repair_landscape_duplex_modes(self._config.tabs)
            if _fixed:
                self._file_logger.info("启动修复：%d 个横向文件的双面模式改为短边翻转"
                                       "（旧配置把长边翻转钉死了）", _fixed)
                try:
                    self._log(f"ℹ 已把 {_fixed} 个横向文件的双面模式改为「短边翻转」"
                              f"（旧版默认参数把长边钉死了；需要长边可在编辑面板改回）")
                except Exception:
                    pass
                self._save_config(sync_ui=False)

        # ── 启动迁移：旧版遗留在 %TEMP% 的云端任务文件 → 暂存目录 ──
        # 必须早于 CloudClient.start()（它会清掉 %TEMP% 下 24h 以上的 hn_cloud_*，
        # 那正是"列表里还有任务、文件却没了"的旧隐患）
        try:
            self._adopt_legacy_cloud_files()
        except Exception as e:
            self._file_logger.warning("接管旧版云端临时文件失败: %s", e)

        # ── 标签页系统 ──
        # 确保 tabs 中至少有一个标签
        if not self._config.tabs:
            self._config.tabs = {"1": self._make_new_tab()}
        self._current_tab = self._config.active_tab or "1"
        if self._current_tab not in self._config.tabs:
            self._current_tab = next(iter(self._config.tabs.keys()))
        # 撤回备份（每个标签独立）
        self._cleared_jobs_backup: dict[str, list[PrintJob]] = {}
        # 清空时一并暂存的订单时间（created_at, started_at）—— 供 5 秒内「撤回清空」还原
        self._cleared_times_backup: dict[str, tuple[str, str]] = {}
        # 撤销/反撤销（Ctrl+Z / Ctrl+Y，2026-11-18 用户需求）：只记「添加文件」「删除文件」
        # 两种结构变化，每条带时间戳；只允许撤销 5 分钟内的修改（`EDIT_UNDO_TIMEOUT`）。
        self._edit_undo_stack: list[dict] = []
        self._edit_redo_stack: list[dict] = []
        # 已处理的云端任务 ID（防重复弹窗；跨重启持久化，防重启后重复打印）
        self._processed_cloud_tasks: set[int] = self._load_processed_tasks()
        # 无障碍自动打印：启动失败（打印机忙 / 页数还没统计完）时暂存的重试队列，
        # 由 `_pump_auto_print_retry` 自己每 2 秒驱动排空（不再等下一批收尾）
        self._auto_print_retry: list[dict] = []
        # 2026-11-02 现场 HN20261102-0023：这个队列原来**只在** `_on_all_finished`（上一批
        # 打完的收尾）里被排空。可入队原因还有"页数还没统计完"——那时上一批早就打完了，
        # 队列就没人问津，无障碍单要干等到下一次随便哪一批收尾（现场白等 2 分钟）。
        # 于是加一个自己驱动的抽水定时器（单次定时器，见 `_arm_auto_print_retry_timer`）。
        self._auto_print_retry_timer: QTimer | None = None
        # 重入闸门（2026-11-12）：`_start_print_worker` 取订单号时会 processEvents 跑嵌套
        # 事件循环，`_on_all_finished` / 抽水定时器可能在这期间再调一次排空 ⇒ 旧代码外层
        # 再 pop(0) 就是 `pop from empty list`，Qt 槽里抛异常直接杀掉进程（订单永不回报）。
        self._auto_retry_draining: bool = False
        # 已进入无障碍队列的 task_id（🔴-B4-1 幂等守卫）：`_processed_cloud_tasks` 只在
        # **真正处理后**才写，"下载完成 → 防抖到期"之间存在数秒窗口，期间任何重复
        # task_updated(ready)（SocketIO 重推 / HTTP 兜底 / 状态队列重放）都会再次入队并
        # **反复重置防抖**（订单可能永远等不到处理）。处理完成时从这里移除。
        self._enqueued_cloud_tasks: set[int] = set()
        # ── 攒批模式（多任务合并翻纸，2026-10）──
        # 一叠正在累积的手动双面第 1 趟纸张（见 duplex_stack.py）。开关落在
        # config.duplex_stack_mode；本对象只在内存里，清单另存 %APPDATA%\...\duplex_stack\<batch>\。
        self._stack = duplex_stack.DuplexStack(
            capacity=self._printer_profile().stack_capacity,
            warn_after_sec=self._printer_profile().stack_warn_after_sec,
            printer_name=self._config.printer_name)
        # 攒批期间被挡住的打印请求（出纸槽被这一叠独占，插进来就会串页）：
        # [{"jobs": [...], "tab_key": str, "reason": str}]
        self._stack_wait: list[dict] = []
        # 已受理、等**上一单第 1 趟**打完就接着打的攒批单（2026-10-21）：
        # [{"jobs": [...], "tab_key": str}]。与 `_stack_wait` 分开：那个要等整叠第 2 趟
        # 打完才放行，而这个只要打印机从第 1 趟空出来就立刻接上（攒批"连续堆第 1 趟"的本意）。
        self._stack_entry_wait: list[dict] = []
        # 操作员**主动**收起过攒批列表吗（2026-10-21）：收起后不许被 _sync_stack_list_visible
        # 反复弹回来（否则"关掉"这个动作根本无效）；点底部 🖐 / 切开关 / 有新单一叠时清零。
        self._stack_list_user_closed: bool = False
        self._stack_flush_worker: DuplexFlushWorker | None = None
        # 第 2 趟开始那一刻的整叠快照（_on_stack_flush 冻结 → _on_stack_flush_done 按它收尾）：
        # 防止第 2 趟期间混进新单后被一起当成品 report_success（🔴-3 的第二道防线）
        self._stack_flush_snapshot: list = []
        self._stack_pending_ctx: dict = {}   # 正在打第 1 趟的那一单的上下文（见 _start_stack_entry）
        # 「提前入队」在飞的攒批第 1 趟：{seq: 提交时刻}。2026-11-02 用户要求——攒批下连续
        # 打多单时，不要"等上一单真打完才开下一单"，打完就交给 spooler，下一单立刻接着送。
        # 这些作业在本叠自己的队列里，出纸顺序由 spooler 保证，所以 `_stack_tray_busy_reason`
        # 允许"队列里剩的都是本叠自己的第 1 趟"这一段（见那边注释）。出纸完成时移除。
        self._stack_inflight: dict[int, float] = {}
        # 出纸槽里「刚出来、还没被拿走」的纸（2026-11-02 事故的闸门，见 _stack_tray_busy_reason）：
        # `_last_tray_risk_ts` = 最近一次普通批次打完的时刻；排队重试用 `_stack_entry_retry_timer`。
        self._last_tray_risk_ts: float = 0.0
        self._stack_entry_retry_timer = QTimer(self)
        self._stack_entry_retry_timer.setSingleShot(True)
        self._stack_entry_retry_timer.timeout.connect(self._drain_stack_entry_queue)
        # 打印中保活：作业进行中每 60 秒刷新后端 locked_at（见 _tick_keepalive）
        self._keepalive_timer = QTimer(self)
        self._keepalive_timer.setInterval(60_000)
        self._keepalive_timer.timeout.connect(self._tick_keepalive)
        self._keepalive_timer.start()

        # 攒批模式状态变化 → 上报云端（移动端实时显示「攒批中 / 攒批未开」+ 能否远程切换）；
        # 2 秒比对一次，**变化才发**（不刷屏、不打扰服务端）。2026-10
        self._last_stack_sig = None
        self._stack_state_timer = QTimer(self)
        self._stack_state_timer.setInterval(2_000)
        self._stack_state_timer.timeout.connect(self._stack_state_tick)
        self._stack_state_timer.start()
        self._keepalive_last: tuple = ()     # 上次实际发送的任务集合（变了才立刻补发一次）
        # 🔴-A5：同一集合也按这个间隔重申保活（服务端 3 分钟没动静就判失败，45 秒留足余量）
        self._keepalive_last_ts: float = 0.0
        self._KEEPALIVE_RESEND_SEC: float = 45.0
        # 无障碍后台打印：当前打印批次所属的标签页 key（后台创建时不切换前台；
        # 打印启动/回报/冻结据此定位标签页，空 = 前台标签页）
        self._printing_tab_key: str = ""
        # 打印机消失/改名提示只弹一次（避免每次刷新都弹窗）
        self._printer_missing_warned: bool = False

        # ── 云端客户端 ──
        self._cloud_client: CloudClient | None = None
        self._stats_server: StatsServer | None = None  # 收支清算统计 HTTP 服务器
        # 智能助手（DSH）控制接口：回环 HTTP + 令牌，op 全在主线程由 _agent_api_timer 泵执行
        # （见 agent_api.py / agent_ops.py）。默认启用，可在「选项 → 智能助手接口」关掉。
        self._agent_api: agent_api.AgentApiServer | None = None
        self._agent_ops: agent_ops.AgentOps | None = None
        self._agent_api_timer = QTimer(self)
        self._agent_api_timer.setInterval(40)
        self._agent_api_timer.timeout.connect(self._pump_agent_api)
        self._cloud_tasks: dict[int, CloudTask] = {}  # task_id → CloudTask
        self._cloud_task_window: CloudTaskListWindow | None = None
        self._offline_sync: OfflineSync | None = None  # 初始化在 _init_cloud_client 之后
        self._offline_dialog = None                    # 「离线未同步订单」窗口（懒创建）
        # 无障碍打印：按订单收集自动任务，防抖后批量创建标签页并自动开始打印
        self._auto_print_queue: dict[int, list[CloudTask]] = {}  # order_id → tasks
        self._auto_print_timers: dict[int, QTimer] = {}          # order_id → debounce timer
        # 2026-11-23 现场 HN20261122-0024：订单级「等文件下载完」的起点（order_id → monotonic），
        # 只用来给 `_auto_print_order_downloads_pending` 算是否已等满 AUTO_PRINT_ORDER_SETTLE_MS。
        self._auto_print_settle_since: dict[int, float] = {}
        # 无障碍打印预约单（指定时间/倒计时）：到点才自动打印的状态机
        # order_id → {
        #   "target_ts": int,          # 预约起点 epoch（来自任务 scheduled_ts）
        #   "ready": {},               # task_id → CloudTask（已下载完成）
        #   "pending": {},             # task_id → CloudTask（已到达，下载中）
        #   "timer": QTimer | None,    # 3s 防抖（到达/就绪静默后评估）
        #   "print_timer": QTimer | None,  # 到点打印倒计时
        #   "frozen": bool,            # 到点文件未就绪已冻结
        #   "delayed_sent": bool,      # 已上报 download_delayed
        #   "printed": bool,           # 已开始打印（防重）
        #   "tab_key": str | None,     # 已创建的标签页
        # }
        self._scheduled_orders: dict[int, dict] = {}
        # 后端 start_print 落空时的「讲原因」节流：order_id -> 上次讲的时间戳。
        # 后端对停在 waiting 的子任务每 30 秒重发一次兜底指令（见 app.process_scheduled_orders），
        # 而本机可能早就把这条预约结束了（最常见：手动双面机型，到点挂起等人工翻纸，
        # 见 _hold_for_manual_duplex）。同一单 10 分钟只讲一次，否则日志会被刷屏。
        self._start_print_ignored_ts: dict[int, float] = {}
        # 本会话被用户取消的订单 ID（P2-9）：push 与 cancel 并发时 socket 事件可能乱序，
        # 迟到的 print_task 不得重新注册预约状态机/自动打印队列，防止打印已取消订单
        self._cloud_canceled_orders: set[int] = set()
        self._cloud_connected: bool = False  # 云端连接状态（预约冻结自恢复判断用）
        # 接单状态缓存（后端 printer_state 推送）：is_active/active_owner_name/active_device_name
        self._cloud_printer_state_cache: dict = {}
        # 上一次采纳过的"云端双面能力表"签名（同一份推送不重复写盘，见 _apply_cloud_capabilities）
        self._cloud_caps_sig = None
        # 成员名单刷新防抖：下拉反复 Show（用户快速点开/关闭）不并发叠加请求
        self._owner_refresh_last_ts: float = 0.0
        self._owner_refresh_inflight: bool = False
        # 2026-12：暂停接单时间段（仅 COM 转换）—— 每 5 秒评估一次，状态变化才上报/记日志。
        # 在途打印批次不打断；新任务由服务端拦截 + 本地二次闸门兜底。
        self._pause_state = _order_schedule.evaluate_pause_state(
            getattr(self._config, "cloud_order_schedule", {}))
        self._last_pause_sig = None
        self._last_pause_logged_sig = None
        self._pause_tick_timer = QTimer(self)
        self._pause_tick_timer.setInterval(5000)
        self._pause_tick_timer.timeout.connect(self._tick_order_pause)
        self._pause_tick_timer.start()
        self._scheduled_check_timer = QTimer(self)
        self._scheduled_check_timer.setInterval(1000)
        self._scheduled_check_timer.timeout.connect(self._check_scheduled_timeouts)
        self._scheduled_check_timer.start()
        # 单实例置前通知：新实例启动时经命名事件通知本实例，把窗口置于前台（500ms 轮询）
        from single_instance import get_front_event, check_front_request
        self._front_event = get_front_event()
        if self._front_event:
            self._front_timer = QTimer(self)
            self._front_timer.timeout.connect(self._on_bring_to_front_request)
            self._front_timer.start(500)
        # 价格周期校验：借每秒定时器节流（每 60s 一次云端 / 300s 一次本地），与云端 pricing.json
        # 比对；价格来源文件一变（_maybe_resync_pricing 的 mtime 巡检）就立即重同步，不靠轮询。
        # 网络请求在后台线程执行（_sync_pricing(from_thread=True)），不卡界面
        self._pricing_check_counter: int = 0
        self._pricing_changed_flag: bool = False  # _sync_pricing 发现价格变化 → 主线程打日志
        self._pricing_source: str = ""            # 本次价格的来源（日志里说清楚是云端/缓存/本地）
        self._pricing_watch_mtime: dict = {}       # 价格来源文件的 mtime 基线（变了就重同步）
        self._pricing_resync_at: float = 0.0       # 上次因文件变化重同步的时刻（3s 冷却）
        # 打印启动守卫：取号/上报期间禁止再次触发开始打印（防止 processEvents 等待窗口内的重入）
        self._print_starting: bool = False
        # 窗口关闭守卫：打印启动的 processEvents 等待期间窗口可能被关闭，置位后中止后续流程
        self._closing: bool = False
        # 真退出走完 closeEvent 的收尾了吗（_quit_app 用它判断 close() 是否被模态窗吞掉）
        self._close_done: bool = False
        # 后台常驻（4.6.0）：关窗口 = 收回托盘，只有这条标志置位时才真的走退出流程。
        # 置位入口只有三个：文件 → 退出、托盘 → 退出、更新安装前的自动退出（_quit_app）。
        self._force_quit: bool = False

        self.setWindowTitle(f"HN 本地打印工具 v{APP_VERSION}")
        # 设置窗口图标
        icon_path = os.path.join(os.path.dirname(os.path.abspath(__file__)), "HN_printer.png")
        if os.path.isfile(icon_path):
            self.setWindowIcon(QIcon(icon_path))
        # 首次打开的主窗口尺寸与 C# 版 MainWindow.xaml 对齐：1220×900，最小 1060×700。
        self.setMinimumSize(1060, 700)
        self.resize(1220, 900)

        self._setup_ui()
        # 系统托盘（4.6.0 后台常驻）：必须建在 _setup_ui 之后 —— 右键菜单要镜像
        # 文件菜单里的「外部打印监视」QAction（那边的勾选态是唯一真相）。
        self._setup_tray()
        self._load_config_to_ui()
        # S2-03：Office 转换沙箱开关（配置默认 False；环境变量 HN_OFFICE_SANDBOX 可强制覆盖）
        try:
            set_office_sandbox(bool(self._config.conversion_sandbox))
        except Exception as e:
            logger.warning(f"应用转换沙箱开关失败: {e}")
        self._init_cloud_client()
        # 云端字体库（P1）：启动时报一次「本机装着哪些云端字体」；自动上传开关开了
        # 再把本机用户字体补上去（都延迟到界面画完，失败了也只进日志）。
        QTimer.singleShot(4500, self._report_cloud_font_holds)
        QTimer.singleShot(8000, self._auto_upload_wanted_fonts)
        # 恢复上次会话未打印的预约单（后端只重推 queued 任务，已 accept 的预约单重启后
        # 不会再来一次 —— 不自己恢复就是静默丢单，见 2026-11-02 #951）
        try:
            self._load_scheduled_state()
        except Exception as e:
            logger.error(f"恢复预约单失败: {e}")

        # ── 启动日志：让日志区启动即有内容 ──
        # （打包版默认不内置服务器地址/令牌，未配云端时也明确提示用户，避免误以为日志功能异常）
        if not self._config.cloud_enabled:
            self._log("ℹ 云端功能未启用：以本地模式运行，打印订单一律记入本地数据库。如需云端，请在「文件 → 云端…」勾选「启用云端功能」。")
        elif self._config.cloud_token:
            self._log(f"☁ 云端已配置 {self._config.cloud_api_url}，正在连接...")
        else:
            self._log("ℹ 云端已启用但未配置令牌。请通过「文件 → 云端…」填写服务器地址/令牌。")
        self._log("✅ HN 本地打印工具已启动")

        # ── 启动恢复：上次退出时还没开打的打印队列（2026-11-23）──
        # 必须早于下面的暂存副本清扫：队列项的副本要算进「仍被引用」。
        try:
            self._restore_print_queue()
        except Exception as e:
            logger.warning(f"恢复打印队列失败: {e}")

        # ── 启动清理：上次会话遗留的暂存副本（工作副本） ──
        # 正常退出时已按引用清空；此处兜底覆盖崩溃/强杀遗留（副本较新时留 10 分钟宽限，
        # 避免误删刚复制好、还挂在崩溃前配置里的副本）
        try:
            _n, _bytes = staging.cache_size()
            if _n:
                self._file_logger.info("暂存副本目录：%d 个文件 / %.1f MB", _n, _bytes / 1048576)
            self._sweep_staged_files("启动清理", min_age_seconds=600)
        except Exception as e:
            logger.warning(f"启动清理暂存副本失败: {e}")

        # ── 启动扫描：本地副本保留期（S1-03 / DS-06）──
        # 旧实现只在"写新缓存/移除任务"等事件上清理，进程重启后不跑一次 ⇒ 顾客文件可长期驻留。
        # 这里按服务端下发的保留期（缺省 24h、夹在 1..168h）扫一遍 file_cache，并解除超过 30 天
        # 的攒批 `.keep` 人工保留标记；仍被任务引用的副本不动（任务结束后的按引用清扫回收）。
        try:
            _hours = (self._cloud_client.cache_retention_hours
                      if getattr(self, "_cloud_client", None)
                      else retention.DEFAULT_RETENTION_HOURS)
            _rep = retention.startup_sweep(
                file_cache_root=staging.staging_root(),
                keep_paths=self._staged_reference_paths(),
                stack_root=paths.duplex_stack_dir(),
                hours=_hours,
            )
            _fc = _rep["file_cache"]
            if _fc.removed:
                self._log(f"🧹 已清理 {_fc.removed} 个超过保留期（{_fc.hours}h）的本地副本"
                          f"（{_fc.mb:.1f} MB）" + ("；另有 %d 个仍被任务引用、已保留"
                                                   % _fc.skipped_referenced
                                                   if _fc.skipped_referenced else ""))
            elif _fc.skipped_referenced:
                self._log(f"ℹ 有 {_fc.skipped_referenced} 个本地副本超过保留期但仍在任务列表中，"
                          f"任务结束或清除后自动回收")
            for _b in _rep["keep_expired"]:
                self._log(f"⚠ 攒批批次 {_b} 的「人工保留」标记已超过 "
                          f"{retention.KEEP_MARKER_MAX_DAYS} 天，已自动解除（批次文件未删）")
            try:
                _th_rm = order_thumbs.prune_expired(_hours)
                if _th_rm:
                    self._log(f"🧹 已清理 {_th_rm} 个超过保留期（{_hours}h）的本地订单缩略图目录")
            except Exception:
                pass
        except Exception as e:
            logger.warning(f"启动清理本地副本失败: {e}")

        # 云端未启用时也要扫一遍 PDF 缓存（没有 CloudClient，就没有 start() 里的那次扫描）
        if not getattr(self, "_cloud_client", None):
            try:
                _pdf_rep = retention.sweep_pdf_cache_dir(
                    paths.pdf_cache_dir(), hours=retention.DEFAULT_RETENTION_HOURS)
                if _pdf_rep.removed:
                    self._log(f"🧹 已清理 {_pdf_rep.removed} 个超过保留期的 PDF 缓存")
            except Exception as e:
                logger.warning(f"启动清理 PDF 缓存失败: {e}")

        # ── 字体缺失检测（2026-10-31）：登记本机字体 + 装/删字体后作废转换缓存 + 给已有任务排队查 ──
        self._init_font_check()
        # ── 云端字体库（2026-11-29 P0）：清单里有「上次之后新增」的字体才在状态栏说一次；
        #    只读本地缓存（12h），没配云端/没缓存时静默。不弹模态、不打断启动。
        QTimer.singleShot(2600, self._show_cloud_font_notice)

        # ── 自更新：启动 4 秒后后台检查更新（不阻塞 UI，发现新版本才弹窗）──
        #    S1-02 改动 4（2026-10-23）：启动检查**只提示**——不自动下载、不生成 update.cmd、
        #    不静默安装。真正的下载/安装只能由用户在「帮助 → 检查更新」后明确点「立即更新」触发
        #    （见 _on_update_check_result 的 manual 分支与 updater.prepare_update(user_confirmed=True)）。
        self._update_checking: bool = False
        self._update_check_quiet: bool = False
        self._update_pending_version: str = ""
        self._updateCheckDone.connect(self._on_update_check_result)
        QTimer.singleShot(4000, lambda: self._start_update_check(manual=False))
        # 2026-11-03：桌面工具是**常驻进程**，只在启动时查一次 ⇒ 起床后一直收不到发布。
        # 现场：DESKTOP-REDACTED 从 4.6.0 起数天没升（08:20 提示过 4.6.1，点「稍后」后
        # 再也不查），补报路径一直是旧的、丢接单设备。改为每 2 小时静默复检一次：
        # 只更新「帮助 → 检查更新 ⬆ 有新版本 vX」菜单标记 + 日志，不弹窗、不打断打印。
        self._updateRecheckTimer = QTimer(self)
        self._updateRecheckTimer.setInterval(2 * 60 * 60 * 1000)
        self._updateRecheckTimer.timeout.connect(
            lambda: self._start_update_check(manual=False, quiet=True))
        self._updateRecheckTimer.start()

        # ── 攒批续打：上次退出/崩溃时出纸槽里还留着一叠没打第 2 趟的纸 ──
        # 放到启动末尾（UI/日志就绪）再问，避免弹窗盖住启动日志。
        QTimer.singleShot(1200, self._check_pending_stack_on_startup)
        # 攒批列表**常驻**（2026-10-20 用户要求）：模式开着就自己出现；不抢焦点
        QTimer.singleShot(1500, self._sync_stack_list_visible)

        # ── 双面能力未确认就明说（2026-10-17 事故防呆：不盖章 ⇒ 会走驱动程序自带的
        #    手动双面向导，单页文件可能先吐一张空白页）。同一队列同一状态只提示一次。
        #    _duplex_warned 可能已被构造期 _refresh_printer_list 的切换回调用过，别清空
        #    （否则同一队列会连打两条一模一样的提示）。
        if not hasattr(self, "_duplex_warned"):
            self._duplex_warned = ""
        self._warn_if_duplex_capability_unknown()



    # ---- 标签页 key 安全排序 ----

    @staticmethod
    def _sorted_tab_keys(tabs: dict) -> list[str]:
        """安全排序标签页 key，非数字 key 按字符串自然顺序排末尾。"""
        numeric = []
        non_numeric = []
        for k in tabs.keys():
            try:
                numeric.append((int(k), k))
            except (ValueError, TypeError):
                non_numeric.append(k)
        numeric.sort(key=lambda x: x[0])
        return [k for _, k in numeric] + sorted(non_numeric)

    @staticmethod
    def _safe_int_key(key: str, default: int = 0) -> int:
        """安全地将标签页 key 转为 int，无法转换时返回 default。"""
        try:
            return int(key)
        except (ValueError, TypeError):
            return default

    def _next_tab_key(self) -> str:
        """下一个可用标签页 key = 现有最大数字 key + 1（新建标签页的唯一取号入口）。

        「在最后一页点 ＋」新建、以及「添加到新标签页」（把文件复制到新标签页）都走这里，
        避免两处各自算号算出同一个 key 把已有标签页顶掉。"""
        tab_keys = self._sorted_tab_keys(self._config.tabs)
        return str((self._safe_int_key(tab_keys[-1]) if tab_keys else 0) + 1)


    def _save_config(self, sync_ui: bool | None = None):
        """实时保存配置到 JSON 文件。

        sync_ui：是否先把 UI 控件状态同步回 config。默认 None = 自动判定，
        **仅当在 GUI 主线程调用时**才读控件。

        P1（审计 2026-12）：价格同步线程（_sync_pricing）、成员名单同步、
        本地订单上传等**后台线程**此前也直接调用本方法，而 _sync_ui_to_config()
        会读 `QComboBox.currentData()` 等 QWidget —— 从非 GUI 线程调用 QWidget
        方法属未定义行为（间歇性崩溃源），且与主线程并发写配置文件存在竞态。
        后台线程请传 sync_ui=False（纯 config 落盘），仅主线程可读控件。

        D5 第 14 条：本方法（含 `_config_save_lock`）是**唯一的落盘入口** ——
        GUI 各处不要再直接写 `self._config.save(...)`：那会绕开锁，与后台线程
        （价格同步/成员同步/本地订单上传）并发写同一个 JSON，可能写出半截文件
        （历史上真有 10 处直调；已全部收敛到这里，sync_ui=False 表示纯落盘、不读控件）。
        """
        try:
            if sync_ui is None:
                sync_ui = self._is_gui_thread()
            if sync_ui:
                self._sync_ui_to_config()
            with self._config_save_lock:
                self._config.save(self._config_path)
            # 集合（捆绑）落盘挂在同一个入口上：内容没变时 `_save_bundles` 自己会跳过写盘，
            # 所以这里不用再关心"哪些动作该存集合"（加文件/移动/删除/复制/清空都能覆盖）。
            self._save_bundles()
            return True
        except Exception as e:
            logger.warning(f"自动保存配置失败: {e}")
            # 2026-11-10（体检 🔴18）：这里以前只 warning + return False，而 48 处调用点
            # 没有一处检查返回值 ⇒ 改价格/改档案/改标签页写盘失败时界面显示已改、磁盘还是
            # 旧值，重启回旧值且毫无提示。现在改成：失败必须让人看见（状态栏红字 + 日志），
            # 并按 60 秒限频，避免后台同步每 10 秒刷一次把状态栏占死。
            try:
                self._configSaveFailed.emit(str(e))
            except Exception:
                pass
            return False

    def _check_config_load_errors(self) -> None:
        """配置读坏了 → 启动时把「已退回默认值」告诉用户（体检 🟡8）。

        `PrinterConfig.load()` 遇到坏 JSON 会改名成 .corrupt-<ts> 再返回默认配置：
        价格、打印机、纸张、双面档案全变回默认。以前只写一条 logger.warning，
        界面上完全没有痕迹 —— 操作员只会觉得「今天打印价格不对」。
        """
        try:
            import printer_config as _pc
            notes = list(getattr(_pc, "CONFIG_LOAD_ERRORS", []) or [])
            if not notes:
                return
            try:
                _pc.CONFIG_LOAD_ERRORS.clear()      # 只讲一次
            except Exception:
                pass
            _recovered = any("已从备份恢复" in str(n) for n in notes)
            self._log("⚠ 配置文件有问题，本次启动" +
                      ("已从备份恢复：" if _recovered else "已改用默认配置："))
            for n in notes[:5]:
                self._log("   · " + str(n))
            if len(notes) > 5:
                self._log(f"   · …另有 {len(notes) - 5} 条")
            try:
                self.statusBar().showMessage(
                    ("⚠ 配置读取异常，已从备份恢复（请顺手核对价格/打印机）" if _recovered
                     else "⚠ 配置已退回默认值（价格/打印机可能不对，请核对后重新保存）"), 30000)
            except Exception:
                pass
            _detail = "\n".join(str(n) for n in notes[:8])
            if _recovered:
                QMessageBox.warning(
                    self, "配置读取异常",
                    "启动时读不出配置文件，已用同目录的 print_config.json.bak"
                    "（上一份可用配置）恢复。\n"
                    "价格、打印机、纸张、云端地址应当都还在；建议顺手核对一眼。\n\n"
                    f"{_detail}\n\n"
                    "损坏的原文件已经另存为 .corrupt-<时间戳>（与配置文件同目录），需要的话可以找回来。"
                )
            else:
                QMessageBox.warning(
                    self, "配置被重置了",
                    "启动时读不出配置文件，已改用默认配置：价格、打印机、纸张设置都回到了默认值。\n\n"
                    f"{_detail}\n\n"
                    "损坏的原文件已经另存为 .corrupt-<时间戳>（与配置文件同目录），需要的话可以找回来。"
                )
        except Exception as e:
            try:
                logger.warning(f"检查配置读取错误失败: {e}")
            except Exception:
                pass

    def _on_config_save_failed(self, detail: str) -> None:
        """配置写盘失败 → 主线程提示（限频 60 秒，一次故障只提醒一次）。"""
        import time as _time
        now = _time.time()
        if now - float(getattr(self, "_config_save_fail_ts", 0.0) or 0.0) < 60.0:
            return
        self._config_save_fail_ts = now
        msg = (f"⚠ 配置没能写进磁盘（{detail}）—— 界面上改的设置，重启后会回到旧值。"
               f"请检查磁盘空间/权限：{self._config_path}")
        try:
            self._log(msg)
        except Exception:
            pass
        try:
            self.statusBar().showMessage("⚠ 配置未能保存（重启会丢设置）", 15000)
        except Exception:
            pass

    def _cleanup_orphan_pdf_cache(self, abandoned_jobs: list):
        """放弃订单后清理不再被任何活跃任务引用的 PDF 缓存。
        遍历 abandoned_jobs 中每个 job 的 source_md5，
        若其他标签页中无任务引用同一 MD5，则从 pdf_cache 中删除。"""
        if not self._cloud_client or not abandoned_jobs:
            return
        abandoned_md5s = {j.source_md5 for j in abandoned_jobs if j.source_md5}
        if not abandoned_md5s:
            return
        # 收集所有仍在活跃标签页中引用的 MD5
        active_md5s = set()
        for tab_entry in self._config.tabs.values():
            for job in (tab_entry.jobs if tab_entry.jobs else []):
                if job.source_md5:
                    active_md5s.add(job.source_md5)
        for md5 in abandoned_md5s:
            if md5 not in active_md5s:
                self._cloud_client.remove_cached_pdf(md5)

    # ──────── 标签页管理窗口 ────────

    def _show_tab_manager(self):
        """弹出标签页管理窗口，可查看各标签页信息、新建和删除标签页。

        两个入口：点标签页那个数字（鼠标）、或 Ctrl+Shift+T（全局快捷键，2026-10-30）。
        **重入守卫**：窗口是模态 `exec()`，连按快捷键/连点数字时如果每次再建一个，
        模态窗会一层层叠起来 —— 按 Esc 只关掉最上面那层，操作员会以为"关不掉"。
        已经开着就把旧窗抬到最前、直接返回。
        """
        _open = getattr(self, "_tab_manager_dialog", None)
        if _open is not None:
            try:
                if _open.isVisible():
                    _open.raise_()
                    _open.activateWindow()
                    return
            except RuntimeError:      # 底层 C++ 对象已被销毁（旧窗关掉后残留的引用）
                pass
            self._tab_manager_dialog = None
        dlg = QDialog(self)
        self._tab_manager_dialog = dlg
        dlg.setWindowTitle("📑 标签页管理")
        _lock_dialog_resize(dlg)
        dlg.setMinimumWidth(500)
        dlg.setMinimumHeight(350)
        dlg.setModal(True)

        layout = QVBoxLayout(dlg)
        layout.setSpacing(10)
        layout.setContentsMargins(16, 14, 16, 14)

        # 说明
        layout.addWidget(QLabel("<b>所有标签页</b> · 点击数字可切换，选择后可删除"))

        # 表格
        from PySide6.QtWidgets import QTableWidget as _QTW, QTableWidgetItem as _QTWI
        table = _QTW()
        table.setColumnCount(6)
        table.setHorizontalHeaderLabels(["标签", "文件数", "总页数", "合计费用", "来源", "订单号"])
        table.setSelectionBehavior(QAbstractItemView.SelectRows)
        table.setSelectionMode(QAbstractItemView.SingleSelection)
        table.setEditTriggers(QAbstractItemView.NoEditTriggers)
        table.verticalHeader().setVisible(False)
        hh = table.horizontalHeader()
        hh.setSectionResizeMode(0, QHeaderView.ResizeToContents)
        hh.setSectionResizeMode(1, QHeaderView.ResizeToContents)
        hh.setSectionResizeMode(2, QHeaderView.ResizeToContents)
        hh.setSectionResizeMode(3, QHeaderView.Stretch)
        hh.setSectionResizeMode(4, QHeaderView.ResizeToContents)
        hh.setSectionResizeMode(5, QHeaderView.ResizeToContents)

        tab_keys = []

        def _rebuild_dialog_table():
            """重建对话框内的标签页表格。"""
            nonlocal tab_keys
            tab_keys = self._sorted_tab_keys(self._config.tabs)
            table.setRowCount(0)
            for key in tab_keys:
                tb = self._config.tabs.get(key)
                jobs = tb.jobs if tb else []
                file_count = len(jobs)
                total_pages = sum(j.page_count * j.copies for j in jobs)
                total_cost = sum(calc_cost(
                    j.page_count, j.copies, j.duplex,
                    self._config.simplex_price, self._config.duplex_price,
                    j.page_range, job_simplex_pages(j),
                    color_mode=getattr(j, "color_mode", COLOR_MODE_DEFAULT),
                    color_simplex_price=getattr(self._config, "color_simplex_price", 0.4),
                    color_duplex_price=getattr(self._config, "color_duplex_price", 0.6),
                    pages_per_sheet=getattr(j, "pages_per_sheet", 1),
                )[0] for j in jobs)
                has_cloud = any(j.task_id > 0 for j in jobs)
                source = "☁ 云端" if has_cloud else ("📂 本地" if file_count > 0 else "空")
                # 取第一个非空订单号（云端任务有，本地任务在复制时生成）
                order_num = ""
                for j in jobs:
                    if j.order_number:
                        order_num = j.order_number
                        break
                if file_count > 0 and not order_num:
                    order_num = "未分配"
                elif file_count == 0:
                    order_num = "--"

                row = table.rowCount()
                table.insertRow(row)
                marker = ""
                if key == self._current_tab:
                    marker += " ★"
                if tb and tb.frozen:
                    marker += " 🔒"
                elif self._tab_queued_reason(key):
                    # 排队中（未冻结、仍可编辑）：与主界面徽标同一判据，跨标签页也能看见
                    marker += " ⏳"
                table.setItem(row, 0, _QTWI(f"标签 {key}{marker}"))
                table.setItem(row, 1, _QTWI(str(file_count)))
                table.setItem(row, 2, _QTWI(str(total_pages)))
                table.setItem(row, 3, _QTWI(f"¥{total_cost:.2f}"))
                table.setItem(row, 4, _QTWI(source))
                table.setItem(row, 5, _QTWI(order_num))

            # 更新"删除所有已完成订单"按钮状态
            try:
                has_frozen = any(t.frozen for t in self._config.tabs.values())
                del_frozen_btn.setEnabled(has_frozen)
            except NameError:
                pass  # 首次调用时按钮尚未创建

        _rebuild_dialog_table()

        # 双击切换标签页，右键删除
        table.setContextMenuPolicy(Qt.CustomContextMenu)

        def _on_double_click(row, col):
            if 0 <= row < len(tab_keys):
                key = tab_keys[row]
                if key != self._current_tab:
                    # 统一走 _goto_tab（同一套切页副作用 + 把主窗口置前，2026-11-18）；
                    # 这里原来是手抄的一份，置前逻辑漏了就会"切了页但窗口还在后面"。
                    self._goto_tab(key)
                dlg.accept()  # 切换后关闭标签页管理器
        table.cellDoubleClicked.connect(_on_double_click)

        def _on_context_menu(pos):
            item = table.itemAt(pos)
            if item is None:
                return
            row = item.row()
            table.selectRow(row)
            menu = QMenu(dlg)
            del_action = menu.addAction(f"🗑 删除标签页 {tab_keys[row]}")
            del_action.triggered.connect(lambda: _delete_one_tab(tab_keys[row]))
            menu.exec(table.viewport().mapToGlobal(pos))
        table.customContextMenuRequested.connect(_on_context_menu)

        layout.addWidget(table, 1)

        # 按钮行
        btn_row = QHBoxLayout()
        btn_row.setSpacing(8)

        new_btn = QPushButton("＋ 新建标签页")
        new_btn.clicked.connect(lambda: (
            self._new_tab(),
            _rebuild_dialog_table(),
        ))
        btn_row.addWidget(new_btn)

        def _delete_one_tab(key):
            """删除单个标签页"""
            if len(tab_keys) <= 1:
                QMessageBox.warning(dlg, "无法删除", "至少保留一个标签页。")
                return
            tab_entry = self._config.tabs.get(key)
            jobs = tab_entry.jobs if tab_entry else []
            if jobs:
                reply = QMessageBox.question(
                    dlg, "确认删除",
                    f"标签页 {key} 中有 {len(jobs)} 个文件，删除后无法恢复。\n确定删除吗？",
                    QMessageBox.Yes | QMessageBox.No, QMessageBox.No,
                )
                if reply != QMessageBox.Yes:
                    return
            # 删除 + 全部联动清理（后端放弃通知 / 预约单 / 补打队列 / 孤儿缓存）
            if not self._remove_tabs([key], reason="删除标签页"):
                return
            self._rebuild_table()
            self._refresh_tab_display()
            self._sync_edit_enabled(False)
            self._sweep_staged_files("删除标签页")
            _rebuild_dialog_table()

        def _delete_all_tabs():
            """删除全部标签页并重置为仅标签页 1"""
            total = sum(len(t.jobs) for t in self._config.tabs.values())
            if total > 0:
                reply = QMessageBox.question(
                    dlg, "确认清空全部",
                    f"将删除全部 {len(self._config.tabs)} 个标签页（共 {total} 个文件），"
                    "重置为单个空标签页。\n\n确定清空吗？",
                    QMessageBox.Yes | QMessageBox.No, QMessageBox.No,
                )
                if reply != QMessageBox.Yes:
                    return
            # 清空全部 + 全部联动清理（后端放弃通知 / 预约单 / 补打队列 / 孤儿缓存）
            self._clear_all_tabs("清空全部标签页")
            self._rebuild_table()
            self._refresh_tab_display()
            self._sync_edit_enabled(False)
            self._sweep_staged_files("清空全部标签页")
            _rebuild_dialog_table()

        def _cleanup_empty_in_dialog():
            """在标签页管理器中删除空标签页。"""
            removed = []
            for key in self._sorted_tab_keys(self._config.tabs):
                if key == self._current_tab:
                    continue
                tab_entry = self._config.tabs.get(key)
                if tab_entry and len(tab_entry.jobs) == 0:
                    removed.append(key)
            if not removed:
                return
            self._remove_tabs(removed, reason="删除空标签页")
            self._rebuild_table()
            self._refresh_tab_display()
            self._sync_edit_enabled(False)
            _rebuild_dialog_table()

        def _delete_all_frozen_tabs():
            """删除所有已完成（已固定）的标签页并重新编号。"""
            frozen_keys = [k for k, t in self._config.tabs.items() if t.frozen]
            if not frozen_keys:
                QMessageBox.information(dlg, "提示", "没有已完成的订单。")
                return
            reply = QMessageBox.question(
                dlg, "确认删除",
                f"将删除 {len(frozen_keys)} 个已完成订单的标签页，删除后无法恢复。\n确定删除吗？",
                QMessageBox.Yes | QMessageBox.No, QMessageBox.No,
            )
            if reply != QMessageBox.Yes:
                return
            self._remove_tabs(frozen_keys, reason="删除已完成订单")
            self._rebuild_table()
            self._refresh_tab_display()
            self._sync_edit_enabled(False)
            self._sweep_staged_files("删除已完成订单")
            _rebuild_dialog_table()

        cleanup_empty_btn = QPushButton("🗑 删除空标签页")
        cleanup_empty_btn.clicked.connect(_cleanup_empty_in_dialog)
        btn_row.addWidget(cleanup_empty_btn)

        del_frozen_btn = QPushButton("🗑 删除所有已完成订单")
        del_frozen_btn.setObjectName("cloudRejectBtn")
        del_frozen_btn.clicked.connect(_delete_all_frozen_tabs)
        btn_row.addWidget(del_frozen_btn)

        del_all_btn = QPushButton("✕ 清空全部标签页")
        del_all_btn.setObjectName("cloudRejectBtn")
        del_all_btn.clicked.connect(_delete_all_tabs)
        btn_row.addWidget(del_all_btn)

        btn_row.addStretch()

        close_btn = QPushButton("关闭")
        close_btn.clicked.connect(dlg.accept)
        btn_row.addWidget(close_btn)

        layout.addLayout(btn_row)
        try:
            dlg.exec()
        finally:
            # 无论正常关闭、Esc 还是异常退出，都必须把重入标记清掉 ——
            # 留着旧引用会让下一次 Ctrl+Shift+T 被守卫误判成"已经开着"直接 return。
            if getattr(self, "_tab_manager_dialog", None) is dlg:
                self._tab_manager_dialog = None


        # jobs 已通过表格实时维护并保存到 tabs 中


    # ---- 关闭事件 ----

    def _unfinished_tabs_info(self) -> list:
        """退出前盘点：哪些标签页还有**没打印完成**的文件。

        返回 `[{"key","files","total","order_number","owner_name"}...]`（按标签页顺序）。
        files = 未打印文件数（job.sent 为假）；total = 该页文件总数（含已打印）。
        只列 files > 0 的页 —— 全部打完的页不该出现在退出提示里。
        """
        out = []
        for key in self._sorted_tab_keys(self._config.tabs):
            tab = self._config.tabs.get(key)
            if tab is None:
                continue
            jobs = list(tab.jobs or [])
            if not jobs:
                continue
            pending = [j for j in jobs if not getattr(j, "sent", False)]
            if not pending:
                continue
            order_number = ""
            for j in jobs:
                if getattr(j, "order_number", ""):
                    order_number = str(j.order_number)
                    break
            out.append({
                "key": str(key),
                "files": len(pending),
                "total": len(jobs),
                "order_number": order_number,
                "owner_name": str(getattr(tab, "owner_name", "") or ""),
            })
        return out

    def _unfinished_tabs_text(self, info: list) -> str:
        """未打印标签页确认框的正文（单页 / 多页两套口径，纯文本便于单测）。"""
        keys = [it["key"] for it in info]
        pending_total = sum(int(it["files"]) for it in info)
        tab_total = len(self._config.tabs)
        if len(info) == 1:
            it = info[0]
            who = ""
            if it.get("order_number"):
                who = f"（订单 {it['order_number']}）"
            elif it.get("owner_name"):
                who = f"（{it['owner_name']}）"
            head = (f"标签页 {it['key']}{who} 还有 {it['files']} 个文件没有打印完成"
                    f"（该页共 {it['total']} 个文件）。")
            goto_hint = f"去到这个标签页 = 不退出，并切换到标签页 {it['key']}"
        else:
            head = (f"有 {len(info)} 个标签页还有没打印完的文件：标签页 "
                    f"{'、'.join(keys)}（共 {pending_total} 个文件）。")
            goto_hint = "打开标签页管理器 = 不退出，并打开标签页管理器逐页查看"
        lines = [
            head,
            "",
            f"确定 = 清空全部 {tab_total} 个标签页并退出"
            "（未打印的文件不会保留；这些云端订单会被标记为已放弃）",
            "取消 = 不退出，回到程序继续操作",
            goto_hint,
        ]
        return "\n".join(lines)

    def _build_unfinished_tabs_dialog(self, info: list):
        """构造（不弹出）退出前「还有未打印文件」的确认框。

        返回 `(dlg, buttons, decision)`：
        - buttons 的键是 goto（单页）/ manager（多页）/ ok / cancel；
        - decision = {"value": "cancel"}，按钮点下去就写进它（同时 accept/reject 窗口）。
        把「造窗」和「弹窗」拆开，验收脚本才能在离屏环境下检查文案、点按钮、断言分支，
        不必真的 exec() 一个模态窗把进程卡住。
        """
        single = len(info) == 1
        dlg = QDialog(self)
        dlg.setWindowTitle("存在未完成的任务")
        _lock_dialog_resize(dlg)
        dlg.setMinimumWidth(460)
        dlg.setModal(True)

        layout = QVBoxLayout(dlg)
        layout.setSpacing(12)

        text = QLabel(self._unfinished_tabs_text(info))
        text.setWordWrap(True)
        text.setObjectName("unfinishedTabsText")
        layout.addWidget(text)

        box = QDialogButtonBox(dlg)
        if single:
            b_other = box.addButton("去到这个标签页", QDialogButtonBox.ActionRole)
            b_other.setObjectName("unfinishedGotoBtn")
        else:
            b_other = box.addButton("打开标签页管理器", QDialogButtonBox.ActionRole)
            b_other.setObjectName("unfinishedManagerBtn")
        b_ok = box.addButton("确定", QDialogButtonBox.AcceptRole)
        b_ok.setObjectName("unfinishedOkBtn")
        b_cancel = box.addButton("取消", QDialogButtonBox.RejectRole)
        b_cancel.setObjectName("unfinishedCancelBtn")
        layout.addWidget(box)

        other_choice = "goto" if single else "manager"
        buttons = {other_choice: b_other, "ok": b_ok, "cancel": b_cancel}
        decision = {"value": "cancel"}

        def _pick(choice: str, accept: bool):
            def _slot():
                decision["value"] = choice
                if accept:
                    dlg.accept()
                else:
                    dlg.reject()
            return _slot

        b_other.clicked.connect(_pick(other_choice, True))
        b_ok.clicked.connect(_pick("quit", True))
        b_cancel.clicked.connect(_pick("cancel", False))
        return dlg, buttons, decision

    def _interactive_ui_available(self) -> bool:
        """当前 Qt 平台能不能真的弹出「有人点」的按钮。

        `offscreen` / `minimal` 是验收脚本与批量探针的无头平台：没有真人点按钮，
        模态 exec() 只会把进程卡死（历史上这一步是被桩掉的 QMessageBox.question 直接答「是」）。
        所以无头平台按「确认退出」处理，与旧行为一致；生产（windows）永远走真弹窗。
        """
        try:
            name = str(QApplication.platformName() or "").lower()
        except Exception:
            return False
        return name not in ("offscreen", "minimal")

    def _keep_interrupt_stall(self, jobs: list, tray_sheets: int = 0) -> str:
        """「取消打印并退出」时把正在打的这批落进「半成品补救」台账，返回记录 id（失败返回 ""）。

        这里只能记 stage=`pass2_partial`：进程马上就要被杀掉，哪几张纸真的出来了、
        已经打到第几面，只有出纸槽知道。所以不给"补打第 2 趟"的承诺，只保留
        「这叠纸是半成品」的事实 + 任务快照，让人决定整单重打还是作废。
        """
        try:
            items = []
            for _j in (jobs or []):
                _fc = str(getattr(_j, "file_path", "") or "")
                if not _fc and not int(getattr(_j, "task_id", 0) or 0):
                    continue
                items.append({
                    "tab_key": str(getattr(_j, "tab_key", "") or ""),
                    "task_id": int(getattr(_j, "task_id", 0) or 0),
                    "order_id": int(getattr(_j, "order_id", 0) or 0),
                    "order_number": str(getattr(_j, "order_number", "") or ""),
                    "display_name": str(getattr(_j, "display_name", "") or ""),
                    "file_path": _fc,
                    "copies": int(getattr(_j, "copies", 1) or 1),
                    "duplex": str(getattr(_j, "duplex", "off") or "off"),
                    "page_range": str(getattr(_j, "page_range", "") or ""),
                    "page_count": int(getattr(_j, "page_count", 0) or 0),
                })
            if not items:
                return ""
            _n = max(0, int(tray_sheets or 0))
            rid = duplex_remedy.make_id([r.get("id") for r in duplex_remedy.load_all()])
            rec = duplex_remedy.make_record(
                stage=duplex_remedy.STAGE_PASS2_PARTIAL,
                reason=(f"打印过程中选择「取消打印并退出」（出纸槽里可能已有 {_n} 张纸）"
                        if _n else
                        "打印过程中选择「取消打印并退出」（可能已有纸出来）"),
                printer=self._config.printer_name,
                # 这批可能混合文件类型：整批判，只有全是表格/图片才沿用全局纸张
                paper=effective_paper(
                    self._config.paper_size,
                    [str(getattr(_j, "file_path", "") or "") for _j in (jobs or [])]),
                dpi=int(self._config.render_dpi or 0),
                scale_mode=self._config.print_scale()[0],
                scale_percent=self._config.print_scale()[1],
                tray_foreign=_n,
                items=items,
                pdf="",
            )
            rec["id"] = rid
            if not duplex_remedy.add(rec):
                return ""
            self._log(f"⚠ 已把这批未打完的任务记入「半成品补救」（{rid}）："
                      "纸先别动，重启后到 选项 → ⚠ 半成品补救… 处理")
            return rid
        except Exception as e:
            self._log(f"⚠ 半成品补救台账记录失败（{type(e).__name__}: {e}）")
            return ""

    def _ask_unfinished_tabs(self, info: list) -> str:
        """弹出确认框，返回 "goto" / "manager" / "quit"（= 确定）/ "cancel"。

        关窗（Esc / 右上角 ✕）按取消处理 —— 退出是不可逆动作，默认必须是「不退出」。
        """
        if not info:
            return "quit"
        if not self._interactive_ui_available():
            self._log("🖥 无头（离屏）环境没有可点按钮：未打印提醒按「确定」处理")
            return "quit"
        dlg, _buttons, decision = self._build_unfinished_tabs_dialog(info)
        try:
            dlg.exec()
        finally:
            try:
                dlg.deleteLater()
            except Exception:
                pass
        return decision["value"]

    def closeEvent(self, event):
        """关闭窗口时检查未完成任务，确认后保存并退出。"""
        # ── 4.6.0 后台常驻：点窗口右上角 X = 收进系统托盘，**不是**退出 ──
        # 收进托盘期间云端接单、外部打印监视、预约出纸都要继续跑，所以这里既不置
        # _closing（打印启动 processEvents 的守卫），也不碰下面任何收尾逻辑。
        # 真退出只有 _quit_app 一条路（文件→退出 / 托盘→退出 / 更新安装前），它会先
        # 把 _force_quit 置位再 close() —— 所以本分支绝不能碰 _closing 之外的退出状态。
        # 托盘不可用时 _tray 为 None，这里直接落回旧行为：关窗即退出。
        if not self._force_quit and getattr(self, "_tray", None) is not None:
            event.ignore()
            self._minimize_to_tray()
            return
        self._closing = True  # 打印启动等待（processEvents）期间检测到关窗 → 中止启动流程
        # 退出前最后看一眼「取号超时后晚到的云端号」：如果后台线程刚上报成功、1 秒定时器
        # 还没轮到，这一单就会以离线库里的 -L 临时号留在本地，下次启动换号又报一次（0040/0041）。
        try:
            self._poll_late_order_numbers()
        except Exception as e:
            logger.debug(f"退出前接管晚到订单号失败: {e}")
        # 两个常驻提示窗已不是主窗口的子对象（见 _make_resident_tool_window）：不会随主窗口关闭
        # 被销毁，必须在这里显式收掉，否则会留下孤岛窗口（没有托盘时事件循环不退出）。
        self._close_resident_windows()
        # 「添加文件」的后台批次：QThread 在运行中被销毁会直接崩，而且它复制出来的暂存副本
        # 这会儿还只是 staging.reserve 占着、没挂到任何任务上 —— 必须等它落地（一般 <1 秒，
        # 拖一批大文件最多等 30 秒），超时则叫停线程；半截 .part 由 stage_file 下次自己清。
        if not self._wait_staging_idle(30.0):
            _sw = self._staging_worker
            logger.warning("退出前仍有「添加文件」后台线程在跑，已强制叫停")
            if _sw is not None:
                try:
                    _sw.cancel()
                    _sw.wait(2000)
                except Exception:
                    pass
        # 外部打印监视：退出前停线程 + 关 spooler 通知句柄（别指望进程退出时的隐式清理）
        self._stop_external_watch()
        # 智能助手接口：同理由我们自己关掉（HTTP 线程是 daemon，但端口要立刻放出来）
        self._stop_agent_api()
        # ── 预约单（未到点）：关工具**不算放弃**（2026-11-02 用户要求）──
        # 新流程下未到点的预约单根本不在标签页里，下面那段"退出即放弃"的逻辑碰不到它们；
        # 状态已落盘（.scheduled_orders.json），重启后自动恢复、到点照打。
        _kept_sched = [oid for oid, st in (getattr(self, "_scheduled_orders", None) or {}).items()
                       if not st.get("printed")]
        if _kept_sched:
            try:
                self._save_scheduled_state()
            except Exception as e:
                logger.warning(f"退出前保存预约单状态失败: {e}")
            self._log(f"⏰ 预约单 {'、'.join('#' + str(o) for o in _kept_sched)} 未到点，已保留"
                      f"（关闭工具不算放弃；重启后继续，到点自动建页并锁定）")
        # 关闭云端任务列表窗口
        if self._cloud_task_window and self._cloud_task_window.isVisible():
            self._cloud_task_window.close()

        # ── 攒批：出纸槽里还有整叠的第 2 趟没打 ──
        # 退出**不清掉**批次清单：纸还在出纸槽里、任务都是半成品，留着清单下次启动才能续打。
        # 同时要把这一叠的任务从"退出即放弃"的名单里摘出来（它们不是"没打"，
        # 而是"打了一半"——放弃会让后端把订单标成 abandoned，第 2 趟就再也报不成功了）。
        if self._stack.entries or (self._stack_flush_worker is not None
                                   and self._stack_flush_worker.isRunning()):
            self._log("🖐 退出前检测到未完成的攒批纸叠")
            self._ensure_visible_for_close_dialog()
            reply = QMessageBox.question(
                self, "攒批还没打完第 2 趟",
                f"出纸槽里有 {self._stack.count} 个打印任务 / {self._stack.total_sheets} 张纸"
                f"（只打了第 1 趟，还欠整叠的第 2 趟）。\n\n"
                f"「是」= 保留清单并退出 —— 下次启动会问你是否续打第 2 趟\n"
                f"「否」= 返回程序先把第 2 趟打完\n\n"
                f"⚠ 退出时请不要动出纸槽里的纸，否则续打会对不上页。",
                QMessageBox.Yes | QMessageBox.No, QMessageBox.No,
            )
            if reply != QMessageBox.Yes:
                event.ignore()
                self._closing = False
                self._force_quit = False  # 用户改主意不退了：别让 _quit_app 误判成"已经退出"
                # 上面已经收了常驻窗、停了外部打印监视/助手接口 —— 不退出就得装回去
                self._restore_after_cancelled_exit()
                return
            # L2-2：先 cancel 再 wait（旧写法只 wait 后直接放弃，QThread 可能还在
            # 打印循环里；等不到就保留 inflight 痕迹，让下次启动提示人工核对）
            if self._stack_flush_worker is not None:
                self._cancel_stack_flush(8000)

        # 打印进行中 → 询问用户：等待完成 / 取消打印 / 继续打印
        if self._worker is not None and self._worker.isRunning():
            self._ensure_visible_for_close_dialog()
            reply = QMessageBox.question(
                self, "打印正在进行",
                "当前仍有打印任务正在进行。\n\n"
                "「是」= 等待打印完成后退出\n"
                "「否」= 取消打印并退出\n"
                "「取消」= 继续打印，不退出",
                QMessageBox.Yes | QMessageBox.No | QMessageBox.Cancel,
                QMessageBox.Cancel,
            )
            if reply == QMessageBox.Cancel:
                event.ignore()
                self._closing = False  # 用户选择不退出，恢复打印启动流程
                self._force_quit = False  # 同上：取消退出时复位真退出标志
                self._restore_after_cancelled_exit()
                return
            if reply == QMessageBox.No:
                # 取消打印并退出：置取消标志 + 等待线程结束（5s 超时后 terminate 兜底）
                self._log("🛑 用户选择取消打印并退出")
                # 🔴-B5（2026-11-10 体检）：**先留证据，再杀人。**
                # 旧写法 `cancel()` + 断开 `all_finished` + 5 秒后 `terminate()`，然后一路
                # `_abandon_jobs` 把这些单按"放弃打印"报给云端 —— 可纸已经在出纸槽里了
                # （手动双面第 1 趟 / 攒批第 1 趟 / 合并作业打到一半），云端标 abandoned 后
                # 设备再报成功也救不回半成品，操作员也没有任何"从哪一叠接着打"的入口。
                # 现在：把这批正在打的任务记进「半成品补救」台账（stage=pass2_partial：
                # 已经出过纸，不能再补第 2 趟，只能整单重打或作废），并给 job 打 remedy_pending，
                # 下面那段放弃逻辑就会跳过它们（云端不标 abandoned，纸留给人处理）。
                try:
                    _w = self._worker
                    _snap = list(getattr(_w, "_jobs", None) or [])
                    _tray = int(getattr(_w, "_tray_sheets", 0) or 0)
                    _rid = self._keep_interrupt_stall(_snap, _tray)
                    if _rid:
                        for _j in _snap:
                            _j.remedy_pending = _rid
                        self._save_config()
                except Exception as e:
                    self._log(f"⚠ 退出前记录半成品失败（{type(e).__name__}: {e}）")
                self._worker.cancel()
                try:
                    self._worker.all_finished.disconnect(self._on_all_finished)
                except Exception:
                    pass
                if not self._worker.wait(5000):
                    self._worker.terminate()
                    self._worker.wait(100)
                self._worker = None
            else:
                # 等待打印完成后再退出（轮询 + 处理事件，界面保持响应）
                self._log("⏳ 正在等待打印完成，完成后自动退出...")
                while self._worker is not None and self._worker.isRunning():
                    QApplication.processEvents()
                    time.sleep(0.05)

        # 检查所有标签页是否有未完成的文件
        total_files = 0
        for key, tab in self._config.tabs.items():
            total_files += len(tab.jobs)

        if total_files > 0:
            # 全部订单是否均已打印完成（每个 job 均 sent=True）
            all_completed = all(
                getattr(job, 'sent', False)
                for tab in self._config.tabs.values()
                for job in tab.jobs
            )
            if all_completed:
                # 全部订单已完成 → 不阻挡关闭、无需确认，直接自动清理（含 PDF 缓存）
                self._log("🗑 所有订单均已打印完成，退出时自动清理已完成订单")
                cache_jobs = []
                for tab in self._config.tabs.values():
                    cache_jobs.extend(tab.jobs)
                # 已清空但撤回窗口未过的备份任务：即使主标签页全部完成，未打印的云端任务仍需放弃
                for backup_jobs in self._cleared_jobs_backup.values():
                    for job in backup_jobs:
                        if getattr(job, 'sent', False):
                            continue
                        self._abandon_cloud_job(job)
                self._config.tabs = {"1": self._make_new_tab()}
                self._config.active_tab = "1"
                self._current_tab = "1"
                self._cleanup_orphan_pdf_cache(cache_jobs)
            else:
                # 2026-11-04 用户要求：退出提示要说清「哪一页 / 几页」并给出直达入口。
                # 单页 → 「去到这个标签页」；多页 → 「打开标签页管理器」；两边都有 确定/取消。
                self._ensure_visible_for_close_dialog()
                _unfinished = self._unfinished_tabs_info()
                # 一次性消费：本次没退成（下面任何一处 ignore）就作废，下次关窗照常问，
                # 不能因为「上次在更新框里确认过」就跳过未打印订单的确认（会静默 abandon）。
                _install_confirmed = bool(getattr(self, "_update_install_confirmed", False))
                self._update_install_confirmed = False
                if _install_confirmed:
                    # 更新窗口里已经问过「确定带着未打印的标签页退出并安装」，别问第二遍
                    _choice = "quit"
                else:
                    _choice = self._ask_unfinished_tabs(_unfinished)
                if _choice != "quit":
                    event.ignore()
                    self._closing = False  # 用户选择不退出，恢复打印启动流程
                    self._force_quit = False  # 同上：取消退出时复位真退出标志
                    # 「去到这个标签页 / 打开管理器 / 取消」都是取消退出：装回常驻窗与两个服务
                    self._restore_after_cancelled_exit()
                    if _choice == "goto" and _unfinished:
                        self._goto_tab(_unfinished[0]["key"])
                    elif _choice == "manager":
                        self._show_tab_manager()
                    return
                # 用户确认退出 → 通知后端放弃未打印的云端任务 + 本地预留订单，然后清空
                # （已打印完成的 job 跳过，避免误放弃已完成订单）
                # 攒批纸叠里的任务更要跳过：它们不是"没打"，而是"打了一半"——
                # 放弃会让后端把订单标成 abandoned，续打第 2 趟时就再也报不成功了。
                _stack_task_ids = {int(t.get("task_id") or 0)
                                   for e in self._stack.entries for t in (e.tasks or [])}
                _stack_task_ids.discard(0)
                all_abandoned = []
                for key, tab in self._config.tabs.items():
                    for job in tab.jobs:
                        if getattr(job, 'sent', False):
                            continue  # 已打印完成，不放弃
                        if int(getattr(job, 'task_id', 0) or 0) in _stack_task_ids:
                            continue  # 攒批纸叠里的一单：半成品，保留订单等续打第 2 趟
                        if str(getattr(job, 'remedy_pending', '') or '').strip():
                            # 🔴-B5：打印到一半被强行取消的单（已记「半成品补救」）——
                            # 纸在出纸槽里，绝不按"放弃打印"上报（云端一标 abandoned，
                            # 之后设备真打出来也救不回；而这里本来就是"再打一遍"的先决条件）
                            continue
                        all_abandoned.append(job)
                        if self._abandon_cloud_job(job):
                            continue
                        if job.order_number and "-L" not in job.order_number and self._cloud_client:
                            # 本地预留订单（仅获取了订单号但未提交打印）→ 标记为放弃，并补记价格
                            # 金额传整单合计（不是本文件的价）+ 归属/自打标记
                            self._cloud_client.abandon_reserved_order(
                                job.order_number, self._tab_total_price(tab),
                                owner_name=(tab.owner_name if tab else ""),
                                is_admin_print=(bool(tab.is_admin_print) if tab else None))
                # 已清空但撤回窗口未过的备份任务同样放弃（用户确认退出=确认清空）
                for backup_jobs in self._cleared_jobs_backup.values():
                    for job in backup_jobs:
                        if getattr(job, 'sent', False):
                            continue
                        all_abandoned.append(job)
                        self._abandon_cloud_job(job)
                self._config.tabs = {"1": self._make_new_tab()}
                self._config.active_tab = "1"
                self._current_tab = "1"
                self._cleanup_orphan_pdf_cache(all_abandoned)

        try:
            # 删除所有空标签页并重新编号（确保下次启动从 1 开始）
            self._cleanup_empty_tabs()
            self._renumber_tabs()
            self._sync_ui_to_config()
            self._save_config(sync_ui=False)
            self._log(f"配置已自动保存至: {self._config_path}")
        except Exception as e:
            logger.warning(f"自动保存配置失败: {e}")

        # 退出时清理暂存副本（工作副本）：此时标签页已清空/重建，配置里不再引用任何副本；
        # 仍在打印的批次由 _staged_reference_paths 兜住（打印线程已在上方停止/等待）
        try:
            # 先结束还在跑的转换线程，避免它们继续读即将被清理的暂存副本
            self._cancel_all_convert_workers()
            self._sweep_staged_files("退出清理")
        except Exception as e:
            logger.warning(f"退出清理暂存副本失败: {e}")

        # 断开云端连接
        if self._cloud_client:
            self._cloud_client.stop()

        # 停止收支清算统计服务器
        if self._stats_server:
            self._stats_server.stop()

        # 更新安装：所有「确认退出」都过了，这才是真正拉起安装器的位置。
        # 必须放最后：早一步，用户改主意/点「稍后安装」时安装器已经在等主进程退出，
        # update.cmd 的等待循环有上限，到点会在程序还活着的时候静默安装。
        self._run_pending_update_install()

        # 走到这里说明「确认退出」的收尾确实跑完了（_quit_app 据此判断 close() 是否生效）
        # 运行标记：这次是正常退出 —— 下次启动不再报「上一次没有正常退出」
        try:
            from run_state import end_run

            end_run(paths.get_app_data_dir())
        except Exception as e:
            logger.warning(f"清除运行标记失败: {e}")
        self._close_done = True
        super().closeEvent(event)
