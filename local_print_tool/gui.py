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
                            normalize_paper_size, normalize_task_options,
                            TASK_OPTION_MD_ENGINES,
                            normalize_md_engine, effective_md_engine,
                            resolve_task_options, resolve_xlsx_print_options,
                            resolve_ppt_print_options,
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
                         SCALE_ACTUAL, SCALE_FIT, SCALE_PERCENT,
                         SCALE_PERCENT_DEFAULT, SCALE_PERCENT_MAX, SCALE_PERCENT_MIN,
                         describe_scale, normalize_scale)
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
APP_VERSION = "4.9.1"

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
PPT_SLIDES_PER_PAGE_LABELS = ("1 张", "2 张", "3 张", "4 张", "6 张", "9 张")
PPT_SLIDES_PER_PAGE_VALUES = (1, 2, 3, 4, 6, 9)
PPT_ORDER_LABELS = ("水平", "垂直")
PPT_ORDER_VALUES = ("horizontal", "vertical")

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

class MainWindow(QMainWindow):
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
        self.setMinimumSize(900, 650)
        self.resize(1100, 720)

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
            self._log("ℹ 云端功能未启用：以本地模式运行，打印订单一律记入本地数据库。如需云端，请在「文件 → 云端连接设置」勾选「启用云端功能」。")
        elif self._config.cloud_token:
            self._log(f"☁ 云端已配置 {self._config.cloud_api_url}，正在连接...")
        else:
            self._log("ℹ 云端已启用但未配置令牌。请通过「文件 → 云端连接设置」填写服务器地址/令牌。")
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

    def _init_font_check(self) -> None:
        """启动时的字体检测初始化（2026-10-31 用户需求）。

        ① 把 Qt 认到的字族补进 font_check 的已装集合（GDI/注册表之外的兜底）；
        ② 字体集合变过就作废 PDF 缓存（见 _font_sync_epoch）；
        ③ 给上次退出时留下的任务排一次检查（它们的 font_checked 是旧指纹，可能已过期）。

        不弹任何框：启动阶段弹模态会卡住整条启动流程，这里只记日志。
        """
        self._font_check_worker = None
        self._font_check_queue = []
        self._font_epoch_fp = ""
        try:
            font_check.set_installed(QFontDatabase.families())
        except Exception:
            logger.debug("QFontDatabase.families() 失败", exc_info=True)
        self._font_sync_epoch()
        try:
            _all = []
            for _tab in (self._config.tabs or {}).values():
                _all.extend(getattr(_tab, "jobs", None) or [])
            if _all:
                self._queue_font_checks(_all)
        except Exception:
            logger.debug("排队字体检查失败", exc_info=True)

    def _font_sync_epoch(self, selective: bool = False) -> bool:
        """比对系统字体指纹：装/删过字体就作废转换缓存与所有检查结果。返回 True=变了。

        selective=True（打印前闸门用）：**只清内存里的 cached_pdf 引用，绝不删 PDF 文件**。
        2026-11-11 现场：18:22:14 点「开始打印」→ 这里发现新装了字体「华文琥珀」→
        `purge_pdf_cache()` 把 pdf_cache 里 34 份 PDF（含刚预览过的那两个表格）全删了 ⇒
        ① 预览立刻失效（弹「还没有可预览的转换产物」）；② 打印路径只能把三个文件重转一遍。
        现在只清"确实用到新增/移除字体"那些文件的 cached_pdf（它们本来就该按新字体重排），
        其余原样保留 ⇒ 预览随时可用，重转产物落回同一个 key 覆盖旧文件。

        为什么必须作废：Word 遇到缺字体是**静默替换**的，用户中途装上 `方正书宋_GBK` 后，
        缓存里那份 PDF 还是拿宋体排的版 —— 不重转就等于"装了字体也没用"。
        只删 PDF 不删索引：读侧 `_get_cached_pdf` 本来就先看文件在不在，索引留着能省一次解析。
        """
        try:
            _rep = font_check.check_epoch()
        except Exception:
            logger.debug("字体指纹检查失败", exc_info=True)
            return False
        try:
            self._font_epoch_fp = str(_rep.get("fingerprint") or "")
        except Exception:
            pass
        if not _rep.get("changed"):
            return False
        _add = "、".join(list(_rep.get("added_names") or [])[:5])
        _rm = "、".join(list(_rep.get("removed_names") or [])[:5])
        _parts = []
        if _add:
            _parts.append(f"新增 {_add}")
        if _rm:
            _parts.append(f"移除 {_rm}")
        if selective:
            _changed = {str(x).strip().lower()
                        for x in (list(_rep.get("added_names") or [])
                                  + list(_rep.get("removed_names") or []))
                        if str(x).strip()}
            _n = 0
            try:
                for _tab in (self._config.tabs or {}).values():
                    for _job in (getattr(_tab, "jobs", None) or []):
                        _fonts = {str(x).strip().lower()
                                  for x in (list(getattr(_job, "missing_fonts", []) or [])
                                            + list(getattr(_job, "nonembedded_fonts", []) or []))
                                  if str(x).strip()}
                        if getattr(_job, "cached_pdf", "") and (_fonts & _changed):
                            _job.cached_pdf = ""
                            _n += 1
                        # 字体集合变了：下一次打印前要按新指纹重新查一遍缺字体
                        _job.font_checked = False
                        _job.font_fp = ""
            except Exception:
                logger.debug("作废 cached_pdf 引用失败", exc_info=True)
            self._log("🖋 检测到本机字体有变化"
                      + (f"（{'；'.join(_parts)}）" if _parts else "")
                      + (f"：{_n} 个文件会按新字体重新转换（旧 PDF 保留，预览不受影响）"
                         if _n else "：现有 PDF 缓存都没用到这些字体，不必重转"))
            return True
        self._log("🖋 检测到本机字体有变化"
                  + (f"（{'；'.join(_parts)}）" if _parts else "")
                  + "：已作废 PDF 转换缓存，下次打印会按新字体重新转换")
        try:
            _n = font_check.purge_pdf_cache()
            if _n:
                self._log(f"🖋 已删除 {_n} 个用旧字体排版的 PDF 缓存")
        except Exception:
            logger.debug("清理 PDF 缓存失败", exc_info=True)
        try:
            for _tab in (self._config.tabs or {}).values():
                for _job in (getattr(_tab, "jobs", None) or []):
                    _job.cached_pdf = ""
                    _job.font_checked = False
                    _job.font_fp = ""
                    _job.missing_fonts = []
                    _job.nonembedded_fonts = []
                    _job.bad_font_names = []
        except Exception:
            logger.debug("清空 cached_pdf 失败", exc_info=True)
        return True

    # ---- 攒批：启动续打 ----

    def _check_pending_stack_on_startup(self):
        """启动时扫描批次目录：有"欠第 2 趟"的遗留清单就询问是否续打。"""
        try:
            root = paths.duplex_stack_dir()
            found = duplex_stack.find_pending_batch(root)
        except Exception as e:
            logger.warning(f"扫描攒批批次目录失败: {e}")
            return
        if not found:
            return
        bdir, st = found
        if not st.entries:
            duplex_stack.discard_batch(bdir)
            return
        # 对账口径：M = 第 2 趟要送（= 进纸盒里应有），T = 第 1 趟原始张数，R = 已取走。
        # ⚠ `load_manifest` **会**返回 M==0（全部取走）的清单 —— 那一叠纸已经是成品，
        #   但"谁被取走"只记在清单里，所以必须让操作员看见并确认，不能静默丢弃/当成待续打。
        present = _stack_present_sheet_count(st)
        original = _stack_original_sheet_count(st)
        taken = max(0, original - present)
        # 成品单（第 1 趟正常收尾且计划全被取走）与"异常单"要分开：M==0 时只收成品，
        # 第 1 趟失败/状态未知的单**绝不能**当成品报成功（那是把半成品收钱）。
        finished = [e for e in st.entries if self._entry_is_finished_product(e)]
        remaining = [e for e in st.entries if e not in finished]
        if present <= 0:
            self._log(f"🖐 发现一叠已全部取走的攒批纸叠：{st.count} 单 / 第 1 趟共 {original} 张"
                      f"（其中成品单 {len(finished)} 个）—— 第 2 趟无内容")
            if not finished:
                # 全部不是成品（第 1 趟都没正常收尾）：纸数不明，**必须让操作员明确三选**
                # （旧写法只弹一个"知道了"，随后就自动按失败回报 + 删清单 —— 文案说"人工核对
                #  后决定"、行为却是程序替用户决定了，而且保留选项根本没有）。
                box = QMessageBox(self)
                box.setWindowTitle("上次的攒批只剩异常单")
                box.setIcon(QMessageBox.Warning)
                box.setText(
                    f"磁盘上还有一叠攒批清单（{st.count} 单，第 1 趟共 {original} 张），"
                    f"但每一单的第 1 趟都没有正常收尾，且纸已被标记取走。\n\n"
                    f"无法确认顾客是否真的拿到了纸，请人工核对后再选。\n\n"
                    f"清单：{duplex_stack.manifest_path(bdir)}")
                b_prod = box.addButton("按成品收尾（标记完成、上报成功）", QMessageBox.AcceptRole)
                b_fail = box.addButton("按失败收尾（放弃这几单）", QMessageBox.DestructiveRole)
                b_keep = box.addButton("先保留、稍后处理（不清清单）", QMessageBox.RejectRole)
                box.setDefaultButton(b_keep)
                # 同样是三选长文案：按钮被压扁就剩中间几个字（见 _fit_message_box_buttons）
                _fit_message_box_buttons(box)
                box.exec()
                clicked = box.clickedButton()
                if clicked is b_prod:
                    self._log(f"✅ 人工确认：按成品收尾（{st.count} 单 / 第 1 趟共 {original} 张）")
                    self._finish_stack_entries_offline(
                        st, ok=True,
                        message="第 1 趟即成品（人工核对后确认，纸已被取走）")
                    duplex_stack.mark_keep(bdir, False)
                    duplex_stack.discard_batch(bdir)
                    return
                if clicked is b_fail:
                    self._log(f"⏭ 人工确认：按失败收尾（{st.count} 单）")
                    self._finish_stack_entries_offline(
                        st, ok=False,
                        message="攒批遗留：第 1 趟未正常收尾且纸已被取走，人工判失败")
                    duplex_stack.mark_keep(bdir, False)
                    duplex_stack.discard_batch(bdir)
                    return
                duplex_stack.mark_keep(bdir, True)
                self._log("⏸ 保留这叠（已打「人工保留」标记，后续启动不会再自动清理它）："
                          f"{duplex_stack.manifest_path(bdir)}")
                return
            reply = QMessageBox.question(
                self, "上次的攒批已全部取走",
                f"这一叠纸的第 1 趟共打出 {original} 张，现在全部被标记为【已取走】"
                + (f"（另有 {len(remaining)} 单状态异常）" if remaining else "")
                + f"；{st.count} 个打印任务的第 1 趟：\n\n"
                + "\n".join(st.describe_lines()) + "\n\n"
                f"第 2 趟没有任何内容要打 —— 这些纸在第 1 趟就是成品。\n\n"
                f"「是」= 按成品收尾（这几单标记完成、上报成功、清单删除、不出纸）\n"
                f"「否」= 人工核对后先不动清单（保留下来，稍后再处理）",
                QMessageBox.Yes | QMessageBox.No, QMessageBox.No)
            if reply != QMessageBox.Yes:
                duplex_stack.mark_keep(bdir, True)
                self._log("⏸ 保留这叠已全部取走的清单（已打「人工保留」标记，"
                          "后续启动不会再自动清理它）—— 人工核对后可在攒批队列窗里收尾："
                          f"{duplex_stack.manifest_path(bdir)}")
                return
            self._log(f"✅ 按成品收尾：{len(finished)} 单（第 1 趟即成品）/ {original} 张")
            self._finish_stack_entries_offline(
                st, ok=True, message="第 1 趟即成品（该单的纸已被操作员取走，无需第 2 趟）")
            duplex_stack.mark_keep(bdir, False)
            duplex_stack.discard_batch(bdir)
            return
        self._log(f"🖐 发现未完成的攒批纸叠：{st.count} 单 / 进纸盒应有 {present} 张"
                  f"（第 1 趟共 {original} 张"
                  + (f"，已取走 {taken} 张" if taken else "") + "）"
                  f"（{st.created_at or '时间未知'}）")
        _hazards = _stack_resume_hazards(st)
        uncertain = (bool(_hazards)
                     or any(e.state != duplex_stack.STATE_DONE for e in st.entries)
                     or st.tainted)
        detail = "\n".join(st.describe_lines())
        warn = "".join(f"\n\n⚠ {_h}" for _h in _hazards)
        warn += ("\n\n⚠ 清单里有单的第 1 趟没有正常收尾（或进程是被强杀的），"
                 "出纸槽里的纸到底有几张无法确定 —— 若页数对不上，"
                 "打第 2 趟会整叠错位，请人工核对后选择「否」放弃。" if uncertain else "")
        reply = QMessageBox.question(
            self, "上次的攒批还没打第 2 趟",
            f"进纸盒里应有 {present} 张纸（第 1 趟共 {original} 张"
            + (f" − 已取走 {taken} 张" if taken else "")
            + f"；{st.count} 个打印任务的第 1 趟）：\n\n"
            f"{detail}{warn}\n\n"
            f"「是」= 续打第 2 趟（请先数够这 {present} 张，确认纸盘 2 里放着的就是这一整叠）\n"
            f"「否」= 放弃这一叠（按失败收尾，清单会被删除，纸请人工处理）",
            QMessageBox.Yes | QMessageBox.No, QMessageBox.No)
        if reply != QMessageBox.Yes:
            self._log(f"⏭ 放弃上次遗留的攒批纸叠（{st.count} 单 / 在叠 {present} 张）")
            self._finish_stack_entries_offline(st)
            duplex_stack.discard_batch(bdir)
            return
        # 续打：恢复整叠并直接排入第 2 趟（顺手清掉其它遗留批次目录 —— 但"人工保留"的不动）
        duplex_stack.mark_keep(bdir, False)      # 已在处理这一叠了，标记可以撤了
        duplex_stack.keep_only_batch(root, bdir)
        self._stack = st
        # batch_id 必须与磁盘上那个目录名一致：_stack_batch_dir() 靠它拼路径，
        # 不一致就会去一个不存在的目录里找各单 PDF（第 2 趟直接失败）。
        self._stack.batch_id = os.path.basename(bdir)
        self._stack.printer_name = self._config.printer_name
        self._sync_stack_button()
        # 攒批不再复用「手动双面」窗：恢复后把攒批列表叫出来，第 2 趟从列表按钮发起。
        # 「🖨 打印列表自动弹出」关掉时**不叫出来**（用户明确不要自动弹），只把入口
        # 指给操作员 —— 这一叠还等着第 2 趟，别让人以为没恢复。
        if self._print_list_auto_show():
            dlg = self._ensure_stack_queue_dialog()
            self._refresh_stack_queue()
            self._show_stack_queue_dialog(dlg)
            self._log("🖐 已恢复上次的攒批纸叠，点「▶ 开始打印第 2 趟」继续（清单："
                      f"{duplex_stack.manifest_path(bdir)}）")
        else:
            self._refresh_stack_queue()
            self._log("🖐 已恢复上次的攒批纸叠（清单："
                      f"{duplex_stack.manifest_path(bdir)}）；"
                      "「🖨 打印列表自动弹出」已关 ⇒ 点底部「🖐 攒批 …」打开列表，"
                      "再点「▶ 开始打印第 2 趟」继续")

    def _finish_stack_entries_offline(self, st, ok: bool = False, message: str = ""):
        """收尾一个**没有活的 job 对象**的遗留纸叠（只有清单快照）。

        逐条按 task_id 回报后端：不报的话订单会一直停在 printing，
        直到后端 3 分钟/5 分钟超时机制判失败 —— 那期间顾客看到的是"正在打印"。

        `ok=False`（默认，= 放弃半成品）：按失败回报，理由沿用旧文案。
        `ok=True`（= 第 1 趟即成品，纸已被操作员取走）：按**成功**回报。
        ⚠ 两个关键闸门（少一个就会把半成品当成品收钱）：
          · `ok=True` 时只认 `_entry_is_finished_product()` 的单 —— 第 1 趟失败/状态未知的
            单一律仍按失败回报；
          · `page_count <= 0` 的一律仍按失败回报（页数未知 = 这单根本没打成、"第 1 趟即成品"
            这个说法就不成立）。
        """
        if not self._cloud_client:
            return
        for entry in st.entries:
            # ⚠ 每单算一次"这单能不能算成品"；下面每个任务按**只读**方式用它，
            #   绝不在任务循环里改写它（改写会串到同一单的下一个任务上）。
            entry_product = bool(ok) and self._entry_is_finished_product(entry)
            for t in (entry.tasks or []):
                tid = int(t.get("task_id") or 0)
                if not tid:
                    continue
                # 页数未知 = 这单根本没打成，"第 1 趟即成品"的说法不成立 → 该任务按失败回报
                task_ok = entry_product and int(t.get("page_count") or 0) > 0
                try:
                    if task_ok:
                        self._cloud_client.report_success(tid, {
                            "copies": int(t.get("copies") or 1),
                            "duplex": t.get("duplex") or "off",
                            "page_range": t.get("page_range") or "",
                            "page_count": int(t.get("page_count") or 0),
                            "is_admin_print": bool(t.get("is_admin_print", False)),
                            **({"owner_name": t.get("owner_name")} if t.get("owner_name") else {}),
                        })
                    else:
                        self._cloud_client.report_fail(
                            tid, message or "攒批纸叠被放弃（只打了第 1 趟，纸是半成品）")
                except Exception as e:
                    logger.warning(f"遗留攒批任务 #{tid} 收尾上报异常: {e}")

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

    # ---- 云端连接 ----

    def _local_client_id(self) -> str:
        """本机 client_id（**离线也要有值**）：用来给上报的订单写「接单设备」。

        云端已连上 ⇒ 直接用 CloudClient 的（与连接时上报后端的是同一个）；
        未启用云端 / 断网 ⇒ 回落到同一个持久化 ID（`_get_persistent_client_id()` 与
        CloudClient 内部算法同源：`%APPDATA%\\HN打印工具\\.client_id`，升级不变）。
        """
        try:
            cid = getattr(self._cloud_client, "client_id", "") if self._cloud_client else ""
        except Exception:
            cid = ""
        if cid:
            return str(cid)
        try:
            return _get_persistent_client_id()
        except Exception as e:  # 磁盘不可写等极端情况：宁可空着，也别让上报整体失败
            logger.warning(f"client_id 取值失败: {e}")
            return ""

    def _font_cloud_client(self):
        """构造云端字体库客户端（用本机 token，归属本机 client_id）。

        没配置云端时返回一个「未配置」的客户端：界面照样能打开，只是清单为空、
        按钮禁用 —— 不让「没开云端」变成第二个崩溃点。
        """
        cfg = self._config
        token = (getattr(cfg, "cloud_device_token", "") or "").strip() \
            or (getattr(cfg, "cloud_token", "") or "").strip()
        return font_cloud.FontCloud(getattr(cfg, "cloud_api_url", "") or "", token,
                                    self._local_client_id())

    def _show_cloud_font_notice(self) -> None:
        """启动时的一次性状态栏提示（只读本地清单缓存，不触网、不弹窗）。"""
        try:
            msg = self._font_cloud_client().new_fonts_notice()
        except Exception:
            logger.debug("云端字体提示失败", exc_info=True)
            return
        if msg:
            self.statusBar().showMessage(msg, 12000)

    def _on_cloud_font_available(self, payload) -> None:
        """别的设备刚上传了本机在等的字体：说一声 + 丢掉旧清单缓存（不弹模态）。"""
        try:
            data = dict(payload or {})
        except Exception:
            data = {}
        family = str(data.get("family") or data.get("font_id") or "").strip()
        if family:
            self.statusBar().showMessage(
                f"☁ 云端新增字体「{family}」，可在云端字体库一键安装", 12000)
        try:
            self._font_cloud_client().invalidate_catalog()
        except Exception:
            logger.debug("云端字体清单缓存清理失败", exc_info=True)
        # 字体库窗开着就顺手刷新那一行（不打断、不弹模态）
        dlg = getattr(self, "_cloud_font_dlg", None)
        try:
            if dlg is not None and dlg.isVisible():
                dlg.reload(force=True)
        except RuntimeError:
            pass
        if bool(getattr(self._config, "cloud_font_auto_install", False)):
            QTimer.singleShot(300, self._auto_install_missing)

    def _report_cloud_font_holds(self) -> None:
        """把「本机已经装着」的云端字体 id 报回去（启动一次 + 装完一次）。

        用途：别的设备缺这几个字体时，能看到「已有 N 台设备装着，等上传」。
        只读本地清单缓存；网络调用放后台线程，最多 15s 超时，绝不卡界面。
        """
        try:
            if not bool(getattr(self._config, "cloud_enabled", False)):
                return
            client = self._font_cloud_client()
            if not getattr(client, "configured", False):
                return
            cat = client.cached_catalog()
            ids = font_cloud.held_font_ids(cat)
            if not ids:
                return
        except Exception:
            logger.debug("云端字体 holds 取清单失败", exc_info=True)
            return

        def _run():
            try:
                client.holds(ids)
            except Exception:
                logger.debug("云端字体 holds 上报失败", exc_info=True)

        threading.Thread(target=_run, name="font-cloud-holds", daemon=True).start()

    def _on_auto_upload_done(self, res: dict) -> None:
        res = res or {}
        for _path, name in (res.get("uploaded") or []):
            self._log(f"☁ 已上传本机字体到云端：{name}（别的设备可一键安装）")
        for _path, name in (res.get("skipped") or []):
            self._log(f"☁ 云端已有同一字体，跳过上传：{name}")
        for _path, err in (res.get("failed") or []):
            logger.debug("云端字体自动上传失败 %s: %s", _path, err)

    def _auto_upload_wanted_fonts(self) -> None:
        """设置「自动上传云端缺的、本机装着的字体」= 开时，把本机用户字体补给云端。

        只扫当前用户字体目录（系统字体不传、子集不传）；每个 key 本会话只试一次。
        """
        if not bool(getattr(self._config, "cloud_font_auto_upload", False)):
            return
        try:
            w = getattr(self, "_auto_upload_worker", None)
            if w is not None and w.isRunning():
                return
        except RuntimeError:
            pass
        try:
            client = self._font_cloud_client()
            if not getattr(client, "configured", False):
                return
            cat = client.cached_catalog()
            wanted = {str(w.get("key") or "") for w in (cat.get("wants") or [])
                      if isinstance(w, dict) and w.get("status") == font_cloud.WANTED}
            wanted.discard("")
            if not wanted:
                return
            tried = getattr(self, "_auto_upload_tried", None)
            if tried is None:
                tried = set()
                self._auto_upload_tried = tried
        except Exception:
            logger.debug("云端字体自动上传准备失败", exc_info=True)
            return

        items = []
        try:
            folder = font_install._fonts_dir()
            names = sorted(os.listdir(folder))
        except Exception:
            logger.debug("本机用户字体目录不可读", exc_info=True)
            return
        for fn in names:
            if len(items) >= 10:
                break
            path = os.path.join(folder, fn)
            try:
                if not os.path.isfile(path) or not font_install.is_font_file(path):
                    continue
                if os.path.getsize(path) > 32 * 1024 * 1024:
                    continue
                if font_install.is_subset_candidate(path):
                    continue            # 子集永不参与安装，传上去也没用
                table = font_install.read_name_table(path) or {}
                full_name = str(table.get(4) or "").strip()
                ps_name = str(table.get(6) or "").strip()
                family = str(table.get(1) or "").strip() or full_name
                if not family:
                    continue
                hit = None
                for value in (family, full_name, ps_name):
                    if not value:
                        continue
                    for cand in font_cloud._candidates(font_cloud._key(value)):
                        if cand in wanted and cand not in tried:
                            hit = cand
                            break
                    if hit:
                        break
                if not hit:
                    continue
                tried.add(hit)
                items.append((path, {
                    "family": family,
                    "full_name": full_name or family,
                    "ps_name": ps_name,
                    "aliases": json.dumps([font_cloud._key(family)], ensure_ascii=False),
                    "status": "ok",
                    "license": "unknown",
                    "source": "auto",
                    "want_keys": json.dumps([hit], ensure_ascii=False),
                }))
            except Exception:
                logger.debug("扫描本机字体失败 %s", fn, exc_info=True)
                continue
        if not items:
            return
        worker = CloudAutoUploadWorker(items, client, self)
        worker.done.connect(self._on_auto_upload_done)
        worker.finished.connect(worker.deleteLater)
        self._auto_upload_worker = worker
        worker.start()

    def _auto_install_missing(self) -> None:
        """设置「缺字体时自动从云端装」= 开时，后台把可一键装的那几个装掉（默认关）。

        只在字体检查跑完、队列空时触发一次；同一批 key 本会话不重试（失败就等用户去
        云端字体库窗里手动重试），免得下载失败后每次加文件都再来一轮。
        """
        if not bool(getattr(self._config, "cloud_font_auto_install", False)):
            return
        try:
            w = getattr(self, "_auto_install_worker", None)
            if w is not None and w.isRunning():
                return
        except RuntimeError:
            pass
        try:
            client = self._font_cloud_client()
            if not getattr(client, "configured", False):
                return
            cat = client.cached_catalog()
            if not cat or not cat.get("fonts"):
                return
            names: list = []
            jobs: list = []
            for tab in (self._config.tabs or {}).values():
                for job in (getattr(tab, "jobs", None) or []):
                    jobs.append(job)
                    for n in (getattr(job, "missing_fonts", None) or []):
                        n = str(n).strip()
                        if n and n not in names:
                            names.append(n)
            if not names:
                return
            rows = cloud_font_dialog.build_rows(names, cat)
            tried = getattr(self, "_auto_install_tried", None)
            if tried is None:
                tried = set()
                self._auto_install_tried = tried
            targets = [r for r in rows
                       if r.get("key") not in tried
                       and r.get("installable") and not r.get("installed")
                       and r.get("status") == font_cloud.AVAILABLE]
            if not targets:
                return
            tried.update(r["key"] for r in targets)
            worker = CloudAutoInstallWorker(targets, client, self)
            worker.done.connect(lambda res: self._on_auto_install_done(res, jobs))
            worker.finished.connect(worker.deleteLater)
            self._auto_install_worker = worker
            worker.start()
        except Exception:
            logger.debug("云端字体自动安装启动失败", exc_info=True)

    def _on_auto_install_done(self, res: dict, jobs: list) -> None:
        res = res or {}
        installed = res.get("installed") or []
        failed = res.get("failed") or []
        if installed:
            try:
                font_check.refresh_installed(QFontDatabase.families())
                font_check.purge_pdf_cache()
            except Exception:
                logger.debug("自动装完刷新字体缓存失败", exc_info=True)
            self._log("☁ 已从云端自动安装字体：" + "、".join(str(x[1]) for x in installed))
            try:
                self._font_recheck_jobs(jobs)
            except Exception:
                logger.debug("自动装完重查字体失败", exc_info=True)
            # 装完再报一次 holds：别的设备缺这几个字体时能看到「已有人装着」
            QTimer.singleShot(600, self._report_cloud_font_holds)
        for item in failed:
            try:
                self._log(f"⚠ 云端字体自动安装失败：{item[1]}（{item[2]}）")
            except Exception:
                pass
        if res.get("error"):
            logger.debug("云端字体自动安装异常: %s", res.get("error"))

    def _open_font_cloud(self, names=None) -> None:
        """☁ 云端字体库窗口（帮助菜单 / 字体详情窗都能进；无缺失也能逛）。"""
        try:
            jobs = self._get_current_jobs() or []
        except Exception:
            jobs = []
        if names is None:
            names = []
            for job in jobs:
                try:
                    miss, _ne, _bad = _font_help_names(job)
                except Exception:
                    continue
                for n in miss:
                    if n not in names:
                        names.append(n)
        try:
            dlg = cloud_font_dialog.CloudFontDialog(
                self, names=names or None, client=self._font_cloud_client(),
                theme_manager=self._theme_manager)
        except Exception:
            logger.debug("打开云端字体库失败", exc_info=True)
            return
        self._cloud_font_dlg = dlg
        try:
            dlg.exec()
        finally:
            self._cloud_font_dlg = None
        if dlg.installed_any or dlg.recheck_requested:
            self._font_recheck_jobs(jobs)
            try:
                font_check.purge_pdf_cache()
            except Exception:
                logger.debug("清 PDF 缓存失败", exc_info=True)
            QTimer.singleShot(600, self._report_cloud_font_holds)

    def _init_cloud_client(self):
        """初始化云打印客户端（根据配置决定是否自动连接）。

        本地订单库（OfflineSync / SQLite）始终初始化——即便未启用云端，本地打印订单一律写入
        本地订单库（供「本地订单统计」读取）。CloudClient 仅在启用云端功能时才创建。
        """
        # 初始化本地订单库（离线/本地模式订单都写这里，供本地订单统计）
        self._offline_sync = OfflineSync()
        # 离线库补报同样要带本机 client_id（后端据此写「接单设备」，
        # 见 mobile_apps/printer-backend/app.py:9478/9572）
        try:
            self._offline_sync.client_id = self._local_client_id()
        except Exception:
            pass
        # 2026-11-06：本地订单库一变就让界面跟上（角标 / 文件菜单项 / 离线订单窗）。
        # 后台同步线程与连线同步线程都在非 GUI 线程里写库，这里只 emit 信号，由 Qt 排队回主线程。
        # 注意：必须注册在下面的 `if not self._config.cloud_enabled:` 之前 —— 本地模式下
        # 落在离线库的单同样要立刻反映到角标上。
        try:
            self._offlineStateChanged.connect(self._on_offline_state_changed)
            self._offline_sync.set_change_callback(self._offlineStateChanged.emit)
        except Exception:
            logger.debug("注册离线订单变更回调失败", exc_info=True)
        # S1-09：启动即刷一次「📴 离线未同步」角标（上次运行遗留的未同步单要立刻看得见）
        self._refresh_offline_badge()

        if not self._config.cloud_enabled:
            logger.info("云端功能未启用：以本地订单模式运行（CloudClient 不创建）")
            self._cloud_client = None
            self._cloud_task_window = None
            return

        # 持久化唯一 ID：同机多实例共用 hostname 会冲突，追加随机后缀并落盘
        client_id = _get_persistent_client_id()

        # 地址体检（2026-12-02 现场）：配置被重置成模板值时，CloudClient 会对着
        # `your-server.com` 反复 SSL 报错、永不成功。这里直接不连，并说清楚原因 ——
        # 本地/离线打印照常，改好地址保存后自动重连。
        try:
            import printer_config as _pc
            _api = _pc.normalize_cloud_api_url(self._config.cloud_api_url)
            _ws = _pc.normalize_cloud_ws_url(self._config.cloud_ws_url, _api)
            _problem = _pc.cloud_url_problem(_api)
        except Exception:
            _api, _ws, _problem = self._config.cloud_api_url, self._config.cloud_ws_url, ""
        if _problem:
            logger.warning(f"⚠ 云端已启用，但地址不可用：{_problem}；本次以本地订单模式运行（不连接云端）")
            self._cloud_client = None
            self._cloud_task_window = None
            return
        self._config.cloud_api_url = _api
        self._config.cloud_ws_url = _ws

        self._cloud_client = CloudClient(
            api_url=self._config.cloud_api_url,
            ws_url=self._config.cloud_ws_url,
            token=self._config.cloud_token,
            client_id=client_id,
            device_token=self._config.cloud_device_token,
            parent=self,
        )

        # 连接信号
        self._cloud_client.task_received.connect(self._on_cloud_task_received)
        self._cloud_client.task_updated.connect(self._on_cloud_task_updated)
        self._cloud_client.connection_changed.connect(self._on_cloud_connection_changed)
        self._cloud_client.status_message.connect(self._on_cloud_status_message)
        self._cloud_client.auth_failed.connect(self._on_cloud_auth_failed)
        self._cloud_client.order_canceled.connect(self._on_cloud_order_canceled)
        self._cloud_client.start_print.connect(self._on_cloud_start_print)
        # 接单状态（2026-11）：后端推送 → 本机是否接管/接管者是谁；后台线程 → 主线程 UI
        self._cloud_client.printer_state.connect(self._on_cloud_printer_state)
        # 云端字体库（P1）：别的设备刚上传了本机在等的字体 → 状态栏说一声 + 失效清单缓存
        self._cloud_client.font_available.connect(self._on_cloud_font_available)
        # 移动端远程切换「🖐 攒批模式」（2026-10）：云端下发 → 主线程校验忙闲后再执行
        self._cloud_client.stack_mode_requested.connect(self._on_remote_stack_mode)
        # 云端**离线期望**补发（2026-11 需求 2）：reason=offline_intent，先比对本地再决定切不切
        self._cloud_client.stack_intent_requested.connect(self._on_remote_stack_intent)
        # S1-01：本机专用 token 自签成功 / 被判失效 → 持久化或清除
        self._cloud_client.token_issued.connect(self._on_cloud_token_issued)
        self._cloud_client.token_invalid.connect(self._on_cloud_token_invalid)
        # 接单配置：本机是否启用接单（仅接管者可接收订单；连上后自动向后端续接单）
        self._cloud_client.take_orders = bool(self._config.cloud_take_orders)
        # 2026-12：先把暂停/转换模式写入客户端（connect query 直接带 accept_orders/convert_worker，
        # 消灭「刚连上还没上报暂停，积压单被瞬间推下来」的启动竞态）。
        try:
            self._sync_cloud_mode(report=False, log_transition=False)
        except Exception as e:  # noqa: BLE001
            logger.debug(f"初始化云端模式失败（使用默认值）: {e}")

        # 连线后后台同步的信号 → 回主线程（日志写入 / 归属下拉刷新 / 标签页显示刷新）
        self._cloudConnSyncLog.connect(self._log)
        self._ownerComboRefreshed.connect(self._on_owner_combo_refreshed)
        self._tabDisplayRefresh.connect(self._on_refresh_tab_display_safe)
        self._pricingSynced.connect(self._on_pricing_synced)

        # 初始化云端任务列表窗口（非模态，复用）
        self._cloud_task_window = CloudTaskListWindow(self)
        self._cloud_task_window.order_accepted.connect(self._on_cloud_order_accepted)
        self._cloud_task_window.order_rejected.connect(self._on_cloud_order_rejected)

        # 如果配置了 token 且启用了云端，自动连接
        if self._config.cloud_enabled and self._config.cloud_token:
            self._cloud_client.start()
            self._update_cloud_status()

        # 启动后同步打印价格：云端模式读 /api/pricing，本地模式读收支统计本地配置。
        # 价格统一在「收支统计 → 设置」维护，主界面不再提供价格编辑入口。
        # 启动后后台同步打印价格（避免主线程 8s 网络超时冻结界面，阻塞云端信号处理）
        QTimer.singleShot(800, lambda: threading.Thread(
            target=self._sync_pricing, kwargs={"from_thread": True}, daemon=True).start())

        # 初始化离线同步引擎，启动后台定时同步（仅云端模式下自动把本地库订单定时上报；
        # 本地模式不启动——否则残留的旧云端 token 会把本地订单纯本地订单静默上传到旧云端）
        if self._config.cloud_enabled and self._config.cloud_token:
            self._offline_sync.start_background_sync(
                server_url=self._config.cloud_api_url,
                # S1-01：本机 token 优先（尚未签出来时就是全局 token）
                token=self._cloud_client.auth_token if self._cloud_client else self._config.cloud_token,
                interval=60,
            )
        else:
            logger.info("云端功能未启用或未配置令牌：不启动后台订单同步")

    def _ensure_stats_server(self):
        """按当前配置拿到（必要时启动）本地收支清算服务。

        抽出来给两条路共用：人手打开页面（`_on_open_finance`），以及智能助手 op
        `cloud.order_owner` 需要借用同一个代理 + 财务密码门。
        """
        finance_mode = "cloud" if self._config.cloud_enabled else "local"
        # 2026-11：本机设备信息注入 stats_server，供收支清算「授权」页展示本设备/绑定所有者
        import socket as _socket
        device_name = _socket.gethostname()[:64]
        client_id = self._cloud_client.client_id if self._cloud_client else _get_persistent_client_id()
        take_orders = bool(self._config.cloud_take_orders)
        # 如果已启动则直接复用，否则先启动
        if self._stats_server is None:
            self._stats_server = StatsServer(
                api_url=self._config.cloud_api_url,
                token=(self._cloud_client.auth_token if self._cloud_client
                       else self._config.cloud_token),
                finance_mode=finance_mode,
                device_name=device_name,
                client_id=client_id,
                take_orders=take_orders,
            )
            self._stats_server.start_in_thread()
        else:
            # 已启动但配置可能已变更（如云端设置对话框保存后），同步一次代理目标与模式
            self._stats_server.update_config(
                self._config.cloud_api_url,
                self._cloud_client.auth_token if self._cloud_client else self._config.cloud_token)
            if self._config.cloud_enabled:
                self._stats_server.finance_mode = "cloud"
            else:
                self._stats_server.finance_mode = "local"
        return self._stats_server

    def _on_open_finance(self, tab: str = ""):
        """打开收支清算页面：云端模式与本地模式共用同一个 settlement.html，
        由 stats_server 注入 finance_mode 决定数据/配置的存储来源。
        本地模式（cloud_enabled=False）：配置/数据存本地 print_data.json。
        云端模式：存云端 finance/config；加载时若本地+云端都有真实数据则弹「合并」同步询问。
        tab 可选：'settings' 深链到「设置」标签（无成员引导用）。"""
        finance_mode = "cloud" if self._config.cloud_enabled else "local"
        self._ensure_stats_server()

        # S2-10 ①：启动令牌**不再进地址栏**（它会留在浏览器历史/截图/Referer 里）。
        # 每次打开向 StatsServer 要一个**一次性 nonce**（短 TTL + 用过即废，重放 403）；
        # 真实启动令牌由服务端注入 HTML，页面后续请求一律用 X-Launch-Token 请求头。
        # mode/tab 等其余参数照旧（深链与本地/云端模式判定不受影响）。
        nonce = self._stats_server.issue_nonce()
        url = (f"{self._stats_server.url}/settlement.html"
               f"?nonce={nonce}&mode={finance_mode}")
        if isinstance(tab, str) and tab in ("settings", "auth"):
            url += f"&tab={tab}"
        mode_txt = "云端收支清算" if finance_mode == "cloud" else "本地收支清算"
        logger.info(f"打开{mode_txt}页面: {self._stats_server.url}")
        QDesktopServices.openUrl(QUrl(url))

    def _open_settings(self):
        """选项 → 设置…：所有设置统一进一个独立窗口（参考 Windows 设置布局）。"""
        try:
            win = SettingsWindow(self)
            win.exec()
        except Exception:
            logger.exception("打开设置窗口失败")
            QMessageBox.warning(self, "设置", "打开设置窗口失败，详见日志。")

    def _on_cloud_settings(self):
        """打开「设置 → 云端连接」。

        父窗口的选择有讲究（4.6.0 后台常驻后才露出这个坑）：
          主窗口正常显示  → 设置窗以主窗口为所属窗，模态把主窗口一起锁住，
                            关掉设置就回到主窗口，最符合预期。
          主窗口在托盘里 / 最小化 → 设置窗做成独立窗口（parent=None）。父=self 而 self 不可见时，
                            模态框是"隐藏窗口的所属窗"：Windows 不给它任务栏按钮，主窗口又不出来，
                            万一抢不到前台，就成了一个看不见、却能拦住整个程序的模态框
                            （模态期间托盘菜单也点不动，用户只能杀进程）。独立窗口自带任务栏
                            按钮，一定找得回来；也不必为了改个 token 把整个主窗口弹起来。
        选择逻辑收在 SettingsWindow.__init__（与「选项 → 设置…」共用同一套）。
        """
        try:
            win = SettingsWindow(self)
            win.open_page("cloud")
            win.exec()
        except Exception:
            logger.exception("打开云端连接设置失败")
            QMessageBox.warning(self, "云端连接", "打开设置窗口失败，详见日志。")

    def _open_publisher_dialog(self):
        """「☁ 提交到云端设备…」：从当前标签页带入未提交的文件，打开提交对话框。"""
        if not self._config.cloud_enabled or not self._cloud_client:
            QMessageBox.information(
                self, "提交到云端设备",
                "云端未连接：请先在 文件 → 云端 启用并连接服务器。")
            return
        try:
            from publisher_dialog import PublisherDialog
            from publisher_store import PublisherStore

            if getattr(self, "_publisher_store", None) is None:
                self._publisher_store = PublisherStore()
            initial = []
            for job in self._tab_jobs(self._current_tab):
                if getattr(job, "task_id", 0):
                    continue            # 云端任务不入提交列表（它已经在云端）
                path = getattr(job, "file_path", "") or ""
                if not path or not os.path.exists(path):
                    continue
                initial.append({
                    "path": path,
                    "file": getattr(job, "display_name", "") or os.path.basename(path),
                    "page_count": int(getattr(job, "page_count", 0) or 0),
                    "copies": int(getattr(job, "copies", 1) or 1),
                    "duplex": getattr(job, "duplex", "on") or "on",
                    "page_range": getattr(job, "page_range", "") or "",
                    "simplex_pages": getattr(job, "simplex_pages", "") or "",
                    "blank_tail_exclude": 1 if getattr(job, "blank_tail_exclude", 0) else 0,
                    "image_orientation": getattr(job, "image_orientation", "auto") or "auto",
                })
            dlg = PublisherDialog(self, self._config, self._cloud_client.client_id,
                                  self._publisher_store, initial)
            dlg.exec()
        except Exception:
            logger.exception("打开提交云端订单失败")
            QMessageBox.warning(self, "提交到云端设备", "打开提交对话框失败，详见日志。")

    def _apply_cloud_settings(self, page) -> bool:
        """把「云端连接」页的值写回配置并重连（原 _on_cloud_settings 的保存体）。

        返回 True = 已保存（设置窗口据此清掉脏标记）；False = 没保存（例如用户取消了
        「关闭云端」的确认，配置已回滚），窗口会保留改动。
        """
        try:
            old_enabled = bool(self._config.cloud_enabled)
            old_token = self._config.cloud_token
            enabled = bool(page.cloud_switch.isChecked())
            # 2026-12-02 现场：配置被截断退回出厂默认后，API 地址就是模板占位值
            # your-server.com，云端对着一个不存在的域名反复重连（SSL 自签证书报错），
            # 界面上却只显示「已保存」。能在这里拦住，就别再让它落盘。
            import printer_config as _pc
            api_url = _pc.normalize_cloud_api_url(page.api_input.text())
            ws_url = _pc.normalize_cloud_ws_url(page.ws_input.text(), api_url)
            problem = _pc.cloud_url_problem(api_url)
            if enabled and problem:
                QMessageBox.warning(self, "云端地址不可用", problem + "\n\n本次没有保存任何改动。")
                return False
            if enabled and not ws_url:
                QMessageBox.warning(
                    self, "云端地址不可用",
                    "WebSocket 地址为空，且无法由 API 地址推导 —— 云端连接会一直失败。\n\n"
                    "请填 wss://hn-space.cn 这种地址，或把 API 地址填好后留空这里（自动推导）。")
                return False
            # 规范后的地址回填到输入框（补 https://、去掉 ws 写成 https、空值自动推导），
            # 让用户看得见"实际要连哪个地址"。
            if page.api_input.text().strip() != api_url or page.ws_input.text().strip() != ws_url:
                page.api_input.setText(api_url)
                page.ws_input.setText(ws_url)
            self._config.cloud_api_url = api_url
            self._config.cloud_ws_url = ws_url
            self._config.cloud_token = page.token_input.text().strip()
            # S1-01：换了全局 token ⇒ 旧的本机专用 token 不再可信，清掉并按新 token 重新自签
            if self._config.cloud_token != old_token:
                self._config.cloud_device_token = ""
            self._config.cloud_enabled = enabled
            if problem:
                # 云端关着：地址可以留着空/占位，但要留一句话，免得下次启用时又踩同一个坑
                self._log(f"ℹ 云端已关闭，地址仍是空/占位值（{problem}）—— 启用云端前必须先填真实地址")
            self._config.cloud_font_auto_upload = bool(
                getattr(page, "font_auto_upload", None) is not None
                and page.font_auto_upload.isChecked())
            self._config.cloud_font_auto_install = bool(
                getattr(page, "font_auto_install", None) is not None
                and page.font_auto_install.isChecked())
            _cw = getattr(page, "convert_worker_switch", None)
            self._config.cloud_convert_worker = (
                bool(_cw.isChecked()) if _cw is not None
                else bool(getattr(self._config, "cloud_convert_worker", True)))
            if getattr(page, "order_schedule", None) is not None:
                self._config.cloud_order_schedule = _order_schedule.normalize_schedule_for_save(
                    page.order_schedule)

            # 立刻写入磁盘，防止程序崩溃丢失
            try:
                self._save_config(sync_ui=False)
            except Exception as e:
                logger.warning(f"保存云端配置失败: {e}")

            # 开关状态发生变化 → 云端 UI 与机制差异巨大，需重启应用重新装配界面
            if old_enabled != self._config.cloud_enabled:
                if not self._config.cloud_enabled:
                    # 关闭云端：确认 → 冲刷未同步订单（此时云端仍连接，可换号/上报）→ 清空缓存数据
                    if not self._confirm_cloud_off_and_wipe():
                        # 用户取消关闭：恢复旧开关状态（配置已写盘，这里改回内存+写盘）
                        self._config.cloud_enabled = True
                        try:
                            self._save_config(sync_ui=False)
                        except Exception:
                            pass
                        self._log("❌ 已取消「关闭云端」：云端保持开启，配置已回滚，未做任何改动")
                        return False
                if self._cloud_client:
                    self._cloud_client.stop()
                self._restart_for_cloud_switch(self._config.cloud_enabled)
                return True

            # 开关未变化：仅更新连接（用户可能只是改了地址/token）
            if self._config.cloud_enabled:
                if self._cloud_client:
                    self._cloud_client.stop()
                    self._cloud_client.api_url = self._config.cloud_api_url
                    self._cloud_client.ws_url = self._config.cloud_ws_url
                    self._cloud_client.token = self._config.cloud_token
                    self._cloud_client.device_token = self._config.cloud_device_token
                    self._cloud_client.start()
                self._update_cloud_status()
            else:
                if self._cloud_client:
                    self._cloud_client.stop()
                self._update_cloud_status()

            # D5 修复：后台离线同步线程的目标也要跟着换 —— 旧写法把 server_url/token 焊进
            # 闭包、且「已在运行」直接 return ⇒ 用户在这里改完地址/token 后，本次运行内后台
            # 定时同步仍往**旧地址**上报。云端关闭时停掉线程，否则残留的旧 token 会把本地订单
            # 静默上传到旧云端（与 _init_cloud_client 里「本地模式不启动后台同步」同源）。
            if self._offline_sync:
                if self._config.cloud_enabled and self._config.cloud_token:
                    self._offline_sync.start_background_sync(
                        server_url=self._config.cloud_api_url,
                        token=(self._cloud_client.auth_token if self._cloud_client
                               else self._config.cloud_token),
                        interval=60,
                    )
                else:
                    self._offline_sync.stop_background_sync()

            # 接单开关同步后端（多设备可同时启用，2026-12）：勾选 → 加入可接单设备列表
            new_take = (bool(page.take_orders_switch.isChecked())
                        and bool(page.cloud_switch.isChecked()))
            if self._config.cloud_enabled and self._config.cloud_token and self._cloud_client:
                if new_take and not self._config.cloud_take_orders:
                    ok, msg, _extra = self._cloud_client.claim_printer()
                    if not ok:
                        QMessageBox.warning(self, "无法启用接单", msg)
                        new_take = False
                        page.take_orders_switch.setChecked(False)
                elif not new_take and self._config.cloud_take_orders:
                    self._cloud_client.release_printer()
            if self._config.cloud_take_orders != new_take:
                self._config.cloud_take_orders = new_take
                try:
                    self._save_config(sync_ui=False)
                except Exception as e:
                    logger.warning(f"保存接单配置失败: {e}")
            # 2026-12：把暂停状态 / 转换开关同步进客户端并上报（勾选/取消启用接单、暂停时段、
            # 「允许后台转换」都可能改变本机对外模式）。
            try:
                self._sync_cloud_mode(report=True, log_transition=True)
            except Exception as e:  # noqa: BLE001
                logger.debug(f"保存云端配置后同步模式失败: {e}")
            # 同步 stats_server（收支清算页代理）：若已启动，配置可能仍旧占位地址，
            # 不同步会导致代理请求打到不存在的占位域名 → SSLError（重启后才恢复）。
            if self._stats_server:
                self._stats_server.update_config(
                    self._config.cloud_api_url,
                    self._cloud_client.auth_token if self._cloud_client else self._config.cloud_token)
            self._log("☁ 云端配置已保存并写入磁盘"
                      + ("，正在连接..." if self._config.cloud_enabled else "，云端已关闭"))
            return True
        except Exception as e:
            logger.exception("保存云端配置失败")
            QMessageBox.warning(self, "云端连接", f"保存失败：{type(e).__name__}: {e}")
            return False

    def _restart_for_cloud_switch(self, enabled: bool):
        """云端总开关变化后：提示用户并重启应用，重新装配本地/云端 UI。"""
        from PySide6.QtWidgets import QMessageBox
        state_txt = "启用云端" if enabled else "关闭云端（切为本地模式）"
        reply = QMessageBox.question(
            self,
            "需要重启生效",
            f"{state_txt}需要重启应用才能生效。\n\n"
            "重启会关闭当前窗口，本轮所有未打印的任务不会被自动保存（请先确认无需打印）。\n\n"
            "是否立即重启？",
            QMessageBox.Yes | QMessageBox.No,
            QMessageBox.No,
        )
        if reply == QMessageBox.Yes:
            self._restart_app()
        else:
            # 不重启：配置已保存，下次启动生效。⚠ 必须说清"现在"是什么状态 —— 调用方在调
            # 本函数之前已经 `_cloud_client.stop()`，所以重启前本进程**不会**再连云端。
            # 旧文案只写「已保存，下次启动时生效（启用云端）」，读起来像"现在已经在连"。
            self._log(f"🔁 云端开关已保存：下次启动时「{state_txt}」生效。"
                      f"本次不重启 —— 重启前本进程不会连接云端（云端订单不会进来）")

    def _confirm_cloud_off_and_wipe(self) -> bool:
        """关闭云端前的确认与清理。返回 True 表示继续关闭（云端缓存数据已清空）。"""
        from PySide6.QtWidgets import QMessageBox
        reply = QMessageBox.question(
            self,
            "关闭云端功能",
            "关闭云端功能后，本机将清空云端缓存数据（成员名单、收支数据、已同步订单），转为纯本地模式。\n\n"
            "机器配置（打印机、价格、派送地点）会保留；未同步订单会先尝试上传云端。\n\n"
            "是否继续关闭？",
            QMessageBox.Yes | QMessageBox.No,
            QMessageBox.No,
        )
        if reply != QMessageBox.Yes:
            return False
        self._flush_pending_orders_before_cloud_off()
        self._wipe_cloud_cached_data()
        return True

    def _flush_pending_orders_before_cloud_off(self):
        """关闭云端前尽力冲刷未同步订单（不中断流程，仅记录日志）。
        此时云端仍连接：先处理待换号单（-L / 遗留 LOCAL-*），再上报其余待同步单。"""
        if not self._offline_sync:
            return
        # ① 待换号单 → 换正式号并上报（云端仍连接时才能换号）
        if self._cloud_client and self._cloud_client.is_connected():
            try:
                self._sync_local_orders_to_cloud()
            except Exception as e:
                self._log(f"⚠️ 关闭云端前换号同步失败: {e}")
        # ② 其余待同步单 → 直接上报
        pending = self._offline_sync.pending_count()
        if pending > 0:
            if self._cloud_client and self._cloud_client.api_url and self._cloud_client.auth_token:
                try:
                    n = self._offline_sync.sync_all_pending_orders(
                        server_url=self._cloud_client.api_url,
                        token=self._cloud_client.auth_token,
                    )
                    if n > 0:
                        self._log(f"📋 关闭云端前已上传 {n} 条未同步订单")
                except Exception as e:
                    self._log(f"⚠️ 关闭云端前同步失败: {e}")
        remain = self._offline_sync.count_unsynced()
        if remain > 0:
            self._log(f"⚠️ 仍有 {remain} 条未同步订单，将随云端缓存数据一并清空（云端不可达或上传失败）")

    # ── S1-09：离线未同步订单（状态栏角标 / 明细窗 / 手动重试）──

    def _refresh_offline_badge(self):
        """刷新「📴 离线未同步」状态栏角标 + 文件菜单入口（**本地 SQLite 计数，不走网络**）。

        两处同一判据「未同步数 > 0」：状态栏角标（带条数）负责"有事要你看"，文件菜单项负责
        "点开看明细 / 手动重试"。2026-10-23 用户要求菜单项**只在真有未同步单时出现** ——
        没有未同步单时它就是一行纯噪音；而角标一出现菜单项会跟着出现，入口不会丢。
        """
        action = getattr(self, "_offline_action", None)
        btn = getattr(self, "_offline_badge", None)
        n, rejected = 0, 0
        sync = getattr(self, "_offline_sync", None)
        if sync is not None:
            try:
                summary = sync.status_summary()
                n = int(summary.get("unsynced", 0) or 0)
                rejected = int(summary.get("rejected", 0) or 0)
            except Exception as e:
                logger.debug(f"刷新离线角标失败: {e}")
                n, rejected = 0, 0
            # 🟡-E2：队列满丢单是「整张离线订单没了」，不能只留一行 logger。
            # take_queue_drop_note() 取走即清空 ⇒ 只讲一次，不会随角标每次刷新刷屏。
            try:
                _drop_note = sync.take_queue_drop_note() if hasattr(sync, "take_queue_drop_note") else ""
            except Exception:
                _drop_note = ""
            if _drop_note:
                self._log(_drop_note)
                try:
                    self.statusBar().showMessage("⚠ 离线队列已满：有离线订单被丢弃，请核对", 15000)
                except Exception:
                    pass
        if action is not None:
            action.setVisible(n > 0)
        if btn is None:
            return
        if n <= 0:
            btn.setVisible(False)
            btn.setText("")
            return
        text = f"📴 离线未同步 {n}"
        if rejected:
            text += f"（{rejected} 条拒收）"
        btn.setText(text)
        btn.setVisible(True)

    def _open_offline_orders_dialog(self):
        """打开「离线未同步订单」窗口（行来自本地离线库 synced=0）。"""
        dlg = getattr(self, "_offline_dialog", None)
        if dlg is None:
            dlg = OfflineOrdersDialog(self)
            dlg.retry_requested.connect(self._retry_offline_orders)
            self._offline_dialog = dlg
        dlg.set_offline_sync(getattr(self, "_offline_sync", None))
        dlg.reload()
        dlg.show()
        dlg.raise_()
        dlg.activateWindow()

    def _reload_offline_dialog(self):
        dlg = getattr(self, "_offline_dialog", None)
        if dlg is not None and dlg.isVisible():
            dlg.reload()

    def _retry_offline_orders(self, order_number: str = ""):
        """手动重试离线未同步订单：清掉退避/拒收标记 → 立即同步一轮（网络在后台线程）。

        ⚠ 只做"立刻再试一次"，不改任何上报口径：成功后该行 synced=1，云端照常入账；
        失败则保持「⏳ 离线未同步」并继续按指数退避自动重试（永不放弃）。
        """
        sync = getattr(self, "_offline_sync", None)
        client = getattr(self, "_cloud_client", None)
        if sync is None:
            return
        api_url = getattr(client, "api_url", "") if client else ""
        # 统一用 auth_token（本机专用 token 换发后 client.token 可能是旧的全局 token，
        # 2026-11-04 现场 403 就是这么来的；取号路径 _acquire_order_number_and_upload_net 同样口径）
        token = (getattr(client, "auth_token", "") or getattr(client, "token", "")) if client else ""
        if not api_url or not token:
            self._log("⚠️ 云端未配置/未连接：离线订单暂时无法重试（恢复连接后会自动补报）")
            return
        try:
            n = sync.retry_now(order_number)
        except Exception as e:
            self._log(f"⚠️ 重置离线订单重试状态失败: {e}")
            return
        scope = order_number or "全部"
        self._log(f"🔄 手动重试离线未同步订单（{scope}）：重置 {n} 条，正在上传…")

        def _net():
            try:
                ok = sync.sync_all_pending_orders(server_url=api_url, token=token)
                self._cloudConnSyncLog.emit(f"📋 离线订单手动重试：本次上传成功 {ok} 条")
            except Exception as e:
                self._cloudConnSyncLog.emit(f"⚠️ 离线订单手动重试失败: {e}")

        threading.Thread(target=_net, daemon=True).start()
        # 网络结果回来后由 _offlineStateChanged 立刻刷新（这里先对齐一次，重置状态本身也要显示）
        QTimer.singleShot(2500, self._after_offline_retry)

    def _on_offline_state_changed(self):
        """本地订单库变化（主线程槽）：把「📴 离线未同步」相关的显示全部对齐。

        触发来源：后台自动同步线程、连线后的同步线程、手动重试、落本地单、换号、清库。
        `OfflineSync` 只发信号（见 `set_change_callback`），真正的控件动作都在这里做。
        """
        try:
            self._refresh_offline_badge()
        except Exception:
            logger.debug("刷新离线角标失败", exc_info=True)
        try:
            self._reload_offline_dialog()
        except Exception:
            logger.debug("刷新离线订单窗失败", exc_info=True)
        # 标签页上的「📋 订单号」不在这里刷：换号路径自己会 emit `_tabDisplayRefresh`，
        # 而 `_refresh_tab_display()` 会重填备注编辑器等控件，后台同步顺手调它会把
        # 用户正在输入的备注/参数冲掉。

    def _after_offline_retry(self):
        self._refresh_offline_badge()
        self._reload_offline_dialog()

    def _wipe_cloud_cached_data(self):
        """关闭云端时清空本机云端缓存数据：
        成员名单、收支数据文件、openid 绑定、本地订单库、标签页归属与订单号。
        机器配置（打印机/价格/派送地点）与文件队列保留。"""
        logger.info("开始清空云端缓存数据（关闭云端功能）")
        # 1. 成员名单（归属下拉回到「(无成员)」）
        self._config.admin_names = []
        # 1.5 本设备所有者缓存清空（转本地模式后不再使用云端绑定）
        self._config.cloud_owner_name = ""
        # 2. 标签页归属与订单号（保留文件队列与打印设置；订单号下次打印重新分配）
        for tab in self._config.tabs.values():
            tab.owner_name = ""
            for job in tab.jobs:
                job.order_number = ""
        try:
            self._save_config(sync_ui=False)
        except Exception as e:
            logger.warning(f"保存配置失败: {e}")
        # 3. 本地订单库（已尽力冲刷；残留记录随清空移除）
        if self._offline_sync:
            self._offline_sync.clear_all()
        # 4. 收支数据文件 + openid 绑定文件
        try:
            clear_local_data_files()
        except Exception as e:
            logger.warning(f"删除收支数据文件失败: {e}")
        self._log("🧹 已清空本机云端缓存数据（成员名单/收支数据/本地订单库），下次启动以纯本地模式运行")

    def _restart_app(self):
        """重启当前应用（自动重新装配 UI）。

        用看门狗 cmd：等本进程完全退出（释放单实例互斥体）后再启动新实例，
        避免原 Popen+quit 的时序竞争——新实例启动时旧进程尚未退出，
        会被 single_instance.acquire 误判为"已在运行"而退出，
        表现为"云端开关确认后只关闭、不自动启动"。"""
        import sys as _sys
        import tempfile
        try:
            self._save_config()
            if self._stats_server:
                self._stats_server.stop()
            if self._cloud_client:
                self._cloud_client.stop()
            pid = os.getpid()
            python = _sys.executable
            args = [_sys.argv[0]] + list(_sys.argv[1:])
            launch = '"{}"'.format(python) + "".join(
                ' "{}"'.format(str(a).replace('"', '\\"')) for a in args)
            cmd_path = os.path.join(tempfile.gettempdir(), "hn_restart.cmd")
            lines = [
                "@echo off",
                "set n=0",
                ":wait",
                'tasklist /FI "PID eq {pid}" | findstr "{pid}" >nul'.format(pid=pid),
                "if errorlevel 1 goto start",
                "set /a n+=1",
                "if %n% gtr 120 goto start",
                "ping -n 2 127.0.0.1 >nul",
                "goto wait",
                ":start",
                'start "" {launch}'.format(launch=launch),
                "ping -n 2 127.0.0.1 >nul",
                'del "%~f0"',
            ]
            with open(cmd_path, "w", encoding="gbk", errors="replace") as f:
                f.write("\r\n".join(lines) + "\r\n")
            # 最小化窗口运行看门狗（SW_SHOWMINNOACTIVE=7），当前实例随后退出
            import ctypes
            ctypes.windll.shell32.ShellExecuteW(None, "open", cmd_path, None, None, 7)
        except Exception as e:
            logger.warning(f"自动重启失败: {e}")
        # 本路径不走 closeEvent（直接 quit），托盘图标要自己收 —— 否则通知区留个点不开的残影。
        # 新实例起来后会另建一个托盘图标。
        try:
            if getattr(self, "_tray", None) is not None:
                self._tray.stop()
        except Exception:
            pass
        QApplication.quit()

    def _toggle_cloud_connection(self):
        """状态栏按钮：切换云端连接。"""
        if not self._cloud_client:
            # 还没初始化 → 打开设置
            self._on_cloud_settings()
            return
        if self._cloud_client.is_connected():
            self._cloud_client.stop()
        else:
            if not self._config.cloud_token:
                # 没配置 token → 打开设置对话框
                self._on_cloud_settings()
                return
            self._cloud_client.start()
        self._update_cloud_status()

    def _update_cloud_status(self):
        """更新状态栏的云端状态指示器。"""
        connected = self._cloud_client and self._cloud_client.is_connected()
        if hasattr(self, "_cloud_status_indicator") and self._cloud_status_indicator:
            # 云端功能启用状态下才存在指示器/按钮（本地模式不创建）
            if connected:
                state = self._pause_state_now()
                if self._cloud_client and self._cloud_client.take_orders:
                    if state.paused:
                        # 2026-12：暂停接单（仅作转换）—— 琥珀色提示 + 预计恢复时间
                        when = state.until_text or "手动恢复"
                        self._cloud_status_indicator.setText(
                            f"🌙 仅转换（暂停接单 · {when} 恢复）")
                        self._cloud_status_indicator.setToolTip(
                            _order_schedule.describe_state(
                                getattr(self._config, "cloud_order_schedule", {}))
                            + "\n订单可提交并在云端排队；需要恢复请右键托盘图标。")
                        self._cloud_status_indicator.setObjectName("cloudStatusPaused")
                    else:
                        # 接单中（2026-12）：本机已启用接单，可接收云端订单
                        self._cloud_status_indicator.setText("☁ 接单中")
                        self._cloud_status_indicator.setToolTip("本机正在接收云端打印任务")
                        self._cloud_status_indicator.setObjectName("cloudStatusOn")
                else:
                    if not getattr(self._config, "cloud_convert_worker", True):
                        self._cloud_status_indicator.setText("☁ 已连接（未接单、未开转换）")
                        self._cloud_status_indicator.setObjectName("cloudStatusOff")
                    elif state.paused:
                        self._cloud_status_indicator.setText("🌙 仅转换（未接单 · 已暂停）")
                        self._cloud_status_indicator.setObjectName("cloudStatusPaused")
                    else:
                        self._cloud_status_indicator.setText("☁ 已连接（仅转换）")
                        self._cloud_status_indicator.setObjectName("cloudStatusConvert")
                self._cloud_status_btn.setText("断开云端")
            else:
                self._cloud_status_indicator.setText("☁ 未连接")
                self._cloud_status_indicator.setObjectName("cloudStatusOff")
                self._cloud_status_btn.setText("连接云端")
            self._cloud_status_indicator.style().unpolish(self._cloud_status_indicator)
            self._cloud_status_indicator.style().polish(self._cloud_status_indicator)
        # 收支清算入口：云端未连接时置灰（数据存云端，离线不可用）；
        # 本地模式下（未启用云端）始终可用（读本地订单库）。
        if hasattr(self, "_finance_action"):
            if self._config.cloud_enabled:
                self._finance_action.setEnabled(connected)
            else:
                self._finance_action.setEnabled(True)

    # ---- UI 构建 ----

    def _setup_ui(self):
        """构建完整界面。"""
        central = QWidget()
        self.setCentralWidget(central)
        root = QVBoxLayout(central)
        root.setContentsMargins(12, 8, 12, 12)
        root.setSpacing(0)

        # -- 菜单栏 --
        self._setup_menu()

        # -- 顶部：打印机信息 + 配置 --
        top_container = QWidget()
        top_layout = QVBoxLayout(top_container)
        top_layout.setContentsMargins(0, 0, 0, 0)
        top_layout.setSpacing(8)
        self._setup_top_bar(top_layout)

        # -- 中部：文件列表 + 编辑面板（QSplitter） --
        splitter = QSplitter(Qt.Horizontal)
        splitter.addWidget(self._setup_file_table())
        splitter.addWidget(self._setup_edit_panel())
        splitter.setStretchFactor(0, 3)
        splitter.setStretchFactor(1, 0)
        splitter.setSizes([700, 200])
        splitter.setCollapsible(1, False)
        top_layout.addWidget(splitter, 1)

        # -- 进度条 --
        self._progress_bar = QProgressBar()
        self._progress_bar.setValue(0)
        top_layout.addWidget(self._progress_bar)

        # -- 按钮栏 --
        top_layout.addLayout(self._setup_button_bar())

        # -- 日志区域（可拖动顶边调整高度） --
        self._log_text = QTextEdit()
        self._log_text.setObjectName("logTextEdit")
        self._log_text.setReadOnly(True)
        self._log_text.setAcceptRichText(True)
        self._log_text.setMinimumHeight(24)
        _enable_smooth_scroll(self._log_text)

        v_splitter = QSplitter(Qt.Vertical)
        v_splitter.addWidget(top_container)
        v_splitter.addWidget(self._log_text)
        v_splitter.setStretchFactor(0, 1)
        v_splitter.setStretchFactor(1, 0)
        v_splitter.setSizes([650, 50])
        root.addWidget(v_splitter, 1)

        # -- 状态栏 --
        self._status_bar = QStatusBar()
        self.setStatusBar(self._status_bar)
        self._status_label = QLabel("就绪")
        self._status_bar.addWidget(self._status_label)

        self._status_bar.addPermanentWidget(QLabel(" "))

        # 云端状态指示器/连接按钮：仅在启用云端功能时显示（本地模式不出现）
        self._cloud_status_indicator = None
        self._cloud_status_btn = None
        if self._config.cloud_enabled:
            self._cloud_status_indicator = QLabel("☁ 未连接")
            self._cloud_status_indicator.setObjectName("cloudStatusOff")
            self._status_bar.addPermanentWidget(self._cloud_status_indicator)

            self._cloud_status_btn = QPushButton("连接云端")
            self._cloud_status_btn.setFixedWidth(80)
            self._cloud_status_btn.clicked.connect(self._toggle_cloud_connection)
            self._status_bar.addPermanentWidget(self._cloud_status_btn)

        # S1-09：离线未同步订单角标（有未同步单才出现）。旧行为是"未同步单只在日志里
        # 一句 📋 离线模式：任务已缓存"，出纸后没人知道这张单其实还没上云 —— 结算页上
        # 也就没有它。这里给一个常驻读数 + 点开手动重试的入口。
        self._offline_badge = QPushButton("")
        self._offline_badge.setObjectName("offlineBadge")
        self._offline_badge.setToolTip("本机还有订单「没有上报到云端」（离线未同步）。\n"
                                      "点开可查看明细并手动重试上传。")
        self._offline_badge.setVisible(False)
        self._offline_badge.clicked.connect(self._open_offline_orders_dialog)
        self._status_bar.addPermanentWidget(self._offline_badge)
        self._offline_badge_timer = QTimer(self)
        self._offline_badge_timer.setInterval(60000)   # 本地 SQLite 计数，不走网络
        self._offline_badge_timer.timeout.connect(self._refresh_offline_badge)
        self._offline_badge_timer.start()

    def _setup_menu(self):
        """设置菜单栏。"""
        mb = self.menuBar()

        # 文件菜单
        file_menu = mb.addMenu("文件(&F)")

        open_action = QAction("打开…(&O)", self)   # 点了会弹文件选择框 ⇒ 按菜单惯例带省略号
        open_action.triggered.connect(self._on_add_files)
        file_menu.addAction(open_action)

        file_menu.addSeparator()

        cloud_action = QAction("云端…(&C)", self)   # 打开连接设置对话框 ⇒ 同上
        cloud_action.triggered.connect(self._on_cloud_settings)
        file_menu.addAction(cloud_action)

        # 提交云端订单（2026-12）：本地工具也能像移动端一样向任意接单设备下单。
        # 内部单不计营收；需要设备 token + 已绑定所有者（服务端校验）。
        self._publish_action = QAction("☁ 提交到云端设备…(&P)", self)
        self._publish_action.setToolTip("把文件提交到云端，由目标接单设备打印"
                                        "（支持立即 / 指定时间 / 倒计时；内部单不计营收）")
        self._publish_action.triggered.connect(self._open_publisher_dialog)
        file_menu.addAction(self._publish_action)

        # S1-09：离线未同步订单（本地库里 synced=0 的单，云端还没有）——手动重试入口。
        # 2026-10-23 用户要求：**只在真有未同步单时出现**（平时它就是一行纯噪音）。
        # 显隐由 _refresh_offline_badge() 统一决定（同一判据 n>0），与状态栏角标同步。
        self._offline_action = QAction("📴 离线未同步订单…(&O)", self)
        self._offline_action.setToolTip("查看本机还没上报到云端的订单，并可手动重试上传")
        self._offline_action.triggered.connect(self._open_offline_orders_dialog)
        self._offline_action.setVisible(False)      # 默认隐藏，下面按本地库真实条数定一次
        file_menu.addAction(self._offline_action)

        file_menu.addSeparator()

        # 收支清算入口：启用云端 = 云端收支清算；关闭云端 = 收支统计（本地模式，读本地数据）
        if self._config.cloud_enabled:
            self._finance_action = QAction("📊 收支清算(&S)", self)
            self._finance_action.triggered.connect(self._on_open_finance)
            self._finance_action.setToolTip("收支清算数据存于云端，需连接云端后才能使用")
        else:
            self._finance_action = QAction("📊 收支统计(&S)", self)
            self._finance_action.triggered.connect(self._on_open_finance)
            self._finance_action.setToolTip("本地模式：收支统计，配置与数据存于本地（未连接云端）")
        file_menu.addAction(self._finance_action)

        file_menu.addSeparator()

        exit_action = QAction("退出(&X)", self)
        # 4.6.0 后台常驻：菜单里的「退出」才是真退出，窗口右上角 X 只是收回托盘
        #（同一个落点 _quit_app，与托盘菜单的「退出」一致，不另写一套收尾流程）
        exit_action.triggered.connect(self._quit_app)
        file_menu.addAction(exit_action)

        # 选项菜单（2026-11-03 用户要求）：「外部打印监视」「外部打印账本…」（原在文件菜单）
        # 与「⚠ 半成品补救…」「🤖 智能助手接口」放在这里。
        # 2026-11-27 用户要求：云端连接 / 默认任务参数 / 打印缩放 / 空白页率拆单 / 打印速度 /
        # 打印机双面能力 / 开机自启 全部收进「设置…」一个独立窗口（参考 Windows 设置：
        # 左侧分类、右侧表单），菜单里不再各占一条。
        # 迁移只搬入口位置：QAction 对象、信号连接、托盘镜像（tray_icon 读 self._ext_print_action）
        # 与快捷键注册一律原样保留，行为零变化。
        options_menu = mb.addMenu("选项(&O)")

        settings_action = QAction("设置…(&S)", self)
        settings_action.setToolTip("云端连接、默认任务参数、打印缩放、空白页率拆单、大作业保护、"
                                   "打印速度、打印机双面能力、开机自启 —— 所有设置都在这个窗口里")
        settings_action.triggered.connect(self._open_settings)
        options_menu.addAction(settings_action)

        options_menu.addSeparator()

        # 外部打印监视（A 档最小版）：勾上 = 订阅本机 spooler，绕过本工具的作业一律记账（不阻断）。
        # 连接放在 setChecked 之后：启动恢复时不会再触发一次 toggled（否则重复起一次线程）。
        self._ext_print_action = QAction("外部打印监视(&W)", self)
        self._ext_print_action.setCheckable(True)
        self._ext_print_action.setChecked(bool(getattr(self._config, "external_watch_enabled", False)))
        self._ext_print_action.setToolTip("检测操作员/顾客绕过本工具直接发到打印机的作业并记账"
                                          "（只记账，不阻断出纸）")
        self._ext_print_action.toggled.connect(self._on_external_watch_toggled)
        options_menu.addAction(self._ext_print_action)

        ext_ledger_action = QAction("外部打印账本…(&E)", self)
        ext_ledger_action.setToolTip("查看检测到的外部打印、补录页数"
                                     "（HP LaserJet 1020 这类机型拿不到页数时靠它）、导出 CSV")
        ext_ledger_action.triggered.connect(self._open_external_prints_dialog)
        options_menu.addAction(ext_ledger_action)

        options_menu.addSeparator()

        # 半成品补救（2026-11-10）：翻纸被跳过/超时/第 2 趟失败时，这一单只出了
        # 前一半纸。原来程序打红"失败"就撒手不管 —— 现在把半成品记进台账，从这里补打。
        # 常驻入口 + 待处理数（没人处理就一直留着，重启也在）。
        self._remedy_action = QAction("⚠ 半成品补救…(&R)", self)
        self._remedy_action.setToolTip("列出「第 1 趟已打出、第 2 趟还没打」的批次："
                                       "可以只补打第 2 趟（纸还在出纸槽里）、整单重打，或作废"
                                       "（翻纸被跳过 / 倒计时归零 / 第 2 趟失败时自动记入）")
        self._remedy_action.triggered.connect(self._open_duplex_remedy_dialog)
        options_menu.addAction(self._remedy_action)
        self._refresh_remedy_action_text()

        # 智能助手接口（2026-11）：给本机 DSH 私人打印助手留的可编程入口。
        # 默认开（只监听 127.0.0.1 + 令牌），关掉即时停止监听。
        self._agent_api_action = QAction("🤖 智能助手接口", self)
        self._agent_api_action.setCheckable(True)
        self._agent_api_action.setChecked(bool(agent_api.is_enabled()))
        self._agent_api_action.toggled.connect(self._on_agent_api_toggled)
        options_menu.addAction(self._agent_api_action)
        self._refresh_agent_action_text()

        # 窗口建完后按配置恢复监视线程（延迟一下：订阅失败也不能卡住启动）
        QTimer.singleShot(1200, self._restore_external_watch)
        # 控制接口：等主窗口完全就绪再起（配置/定时器都在前面装好了）
        QTimer.singleShot(1600, self._start_agent_api)
        # 半成品补救：启动时查一遍上次留下的半成品（纸可能还在出纸槽/纸盘里）
        QTimer.singleShot(2000, self._check_duplex_remedy_startup)
        # 配置读坏了要让人知道（体检 🟡8）：load() 已把价格/打印机/纸张退回默认值
        QTimer.singleShot(2400, self._check_config_load_errors)

        # 主题菜单
        if self._theme_manager is not None:
            theme_menu = mb.addMenu("主题(&T)")
            self._setup_theme_menu(theme_menu)

        # 帮助菜单
        help_menu = mb.addMenu("帮助(&H)")
        shortcuts_action = QAction("快捷键(&K)", self)
        shortcuts_action.triggered.connect(self._on_shortcuts)
        help_menu.addAction(shortcuts_action)
        help_menu.addSeparator()
        selfcheck_action = QAction("自检(&S)", self)
        selfcheck_action.triggered.connect(self._on_self_check)
        help_menu.addAction(selfcheck_action)
        log_action = QAction("日志(&L)", self)
        log_action.triggered.connect(self._on_show_log_manager)
        help_menu.addAction(log_action)
        # 「打印速度…」「打印机双面能力…」已迁到「选项」菜单（2026-11-03），帮助菜单只留
        # 说明类入口：快捷键 / 自检 / 日志 / 检查更新 / 关于。
        help_menu.addSeparator()
        self._update_action = QAction("检查更新(&U)", self)
        self._update_action.triggered.connect(lambda: self._start_update_check(manual=True))
        help_menu.addAction(self._update_action)
        # 2026-11：COS 桶私有化后，更新要一枚「下载码」。这里只**只读展示 + 复制**
        # （创建/轮换在小程序「我」页和结算页），方便在别的机器上手动更新时抄。
        dlcode_action = QAction("安装包下载码(&D)", self)
        dlcode_action.triggered.connect(self._on_show_download_code)
        help_menu.addAction(dlcode_action)
        # 云端字体库（2026-11-29）：无缺失也能进 —— 用户可以先逛/先装，避免下次又卡在字体上
        font_cloud_action = QAction("☁ 云端字体库…", self)
        font_cloud_action.triggered.connect(lambda: self._open_font_cloud())
        help_menu.addAction(font_cloud_action)
        help_menu.addSeparator()
        about_action = QAction("关于(&A)", self)
        about_action.triggered.connect(self._on_about)
        help_menu.addAction(about_action)

        # 全局快捷键（ApplicationShortcut 确保不被子控件拦截）
        self._shortcut_copy = QShortcut(QKeySequence("Ctrl+C"), self)
        self._shortcut_copy.setContext(Qt.ApplicationShortcut)
        self._shortcut_copy.activated.connect(self._on_shortcut_copy_total)
        self._shortcut_copyd = QShortcut(QKeySequence("Ctrl+Shift+C"), self)
        self._shortcut_copyd.setContext(Qt.ApplicationShortcut)
        self._shortcut_copyd.activated.connect(self._on_shortcut_copy_detail)
        # Delete 需防止在文本输入框中误触发
        self._shortcut_del = QShortcut(QKeySequence(QKeySequence.Delete), self)
        self._shortcut_del.setContext(Qt.ApplicationShortcut)
        self._shortcut_del.activated.connect(self._on_shortcut_delete)
        self._shortcut_ctrl_d = QShortcut(QKeySequence("Ctrl+D"), self)
        self._shortcut_ctrl_d.setContext(Qt.ApplicationShortcut)
        self._shortcut_ctrl_d.activated.connect(self._on_remove_selected)
        # Ctrl+Z / Ctrl+Y：撤销、反撤销「添加文件 / 删除文件」（只认 5 分钟内，2026-11-18）
        self._shortcut_undo = QShortcut(QKeySequence("Ctrl+Z"), self)
        self._shortcut_undo.setContext(Qt.ApplicationShortcut)
        self._shortcut_undo.activated.connect(self._on_shortcut_undo)
        self._shortcut_redo = QShortcut(QKeySequence("Ctrl+Y"), self)
        self._shortcut_redo.setContext(Qt.ApplicationShortcut)
        self._shortcut_redo.activated.connect(self._on_shortcut_redo)
        self._shortcut_paste = QShortcut(QKeySequence("Ctrl+V"), self)
        self._shortcut_paste.setContext(Qt.ApplicationShortcut)
        self._shortcut_paste.activated.connect(self._on_shortcut_paste)
        # Ctrl+T / Ctrl+N = 新建标签页（浏览器式习惯；与右上「＋」同一个入口 _new_tab）。
        # 两个键各注册一次：ApplicationShortcut 保证焦点在表格/输入框/日志区时都生效。
        self._shortcuts_new_tab = []
        for _seq in ("Ctrl+T", "Ctrl+N"):
            _sc = QShortcut(QKeySequence(_seq), self)
            _sc.setContext(Qt.ApplicationShortcut)
            _sc.activated.connect(self._on_shortcut_new_tab)
            self._shortcuts_new_tab.append(_sc)
        # Ctrl+W = 关闭当前标签页（浏览器式习惯）。落点 _close_current_tab：已打印完的静默关、
        # 有未打印的先确认、正在打印的硬拦、只剩一个标签页时只清空不删页。
        self._shortcut_ctrl_w = QShortcut(QKeySequence("Ctrl+W"), self)
        self._shortcut_ctrl_w.setContext(Qt.ApplicationShortcut)
        self._shortcut_ctrl_w.activated.connect(self._on_shortcut_close_tab)
        # Ctrl+Enter = 开始打印（2026-11-02 用户要求）。落点与右下角「▶ 开始打印」按钮
        # **完全等价**（同一个 _on_start_print：冻结页/空标签页/已在打印 都由它自己拦并记日志），
        # 不另写一份启动逻辑。ApplicationShortcut ⇒ 焦点在表格/页码输入框/日志区时都能用；
        # Keypad 的 Enter 也算（小键盘上按回车是常见习惯）。
        self._shortcuts_start_print = []
        for _key in ("Ctrl+Return", "Ctrl+Enter"):
            _sc = QShortcut(QKeySequence(_key), self)
            _sc.setContext(Qt.ApplicationShortcut)
            _sc.activated.connect(self._on_start_print)
            self._shortcuts_start_print.append(_sc)
        # Ctrl+Shift+T = 打开「📑 标签页管理」窗口（2026-10-30 用户要求），与点标签页那个
        # 数字（_tab_label.mousePressEvent）完全等价 —— 同一个落点 _show_tab_manager，
        # 不另写一份窗口代码。单独注册、**不并进上面的 _seq 循环**：那个循环的写法被
        # tests/verify_tab_arrow_shortcut.py 按出现次数钉住（== 2），塞进去会打破既有验收。
        self._shortcut_tab_manager = QShortcut(QKeySequence("Ctrl+Shift+T"), self)
        self._shortcut_tab_manager.setContext(Qt.ApplicationShortcut)
        self._shortcut_tab_manager.activated.connect(self._show_tab_manager)
        # ←/→ = 切换标签页（浏览器式习惯）。右端**不新建** —— 与「＋」按钮刻意不同：
        # 方向键是连按的键，误按一下就在最右侧凭空多出一个空标签页，操作员还得回头收拾。
        # 焦点在文本框/数字框里时让给控件（见 _focus_takes_arrow_keys），否则改不了页码/份数。
        self._shortcuts_switch_tab = []
        for _seq, _delta in (("Left", -1), ("Right", 1)):
            _sc = QShortcut(QKeySequence(_seq), self)
            _sc.setContext(Qt.ApplicationShortcut)
            _sc.activated.connect(lambda d=_delta: self._on_shortcut_switch_tab(d))
            self._shortcuts_switch_tab.append(_sc)
        # Ctrl+↑ / Ctrl+↓ = 选中文件整块上移 / 下移一格（Phase 1，2026-12-01）。
        # 单独注册、**不并进上面 ←/→ 那个循环**：那个循环的写法被
        # tests/verify_tab_arrow_shortcut.py 按出现次数钉住（构造 QShortcut 的那行必须恰好 2 处），
        # 所以这里换一个循环变量名，避免把那个计数顶成 3。
        self._shortcuts_move_row = []
        for _mv_seq, _d in (("Ctrl+Up", -1), ("Ctrl+Down", 1)):
            _sc = QShortcut(QKeySequence(_mv_seq), self)
            _sc.setContext(Qt.ApplicationShortcut)
            _sc.activated.connect(lambda d=_d: self._on_shortcut_move_row(d))
            self._shortcuts_move_row.append(_sc)
        # Ctrl+= / Ctrl+- = 选中文件的份数 +1 / −1（2026-12-11 用户需求）。
        # 为什么一个方向要登记好几条序列：**Qt 6 的快捷键匹配对修饰键是严格的**，而主键盘上
        # 「+」必须先按 Shift+= 才打得出来（Qt 报 Key_Plus+Shift），小键盘「+」不带 Shift
        # （Key_Plus + Keypad），等号键本身又是一条（Key_Equal）—— 只登记 "Ctrl+=" 的话，
        # 操作员按「Ctrl 和加号」大概率没反应（实测：Key_Plus+Ctrl+Shift 匹配不到 "Ctrl++"）。
        # 减号同理（"-" 与 Shift+"-" 打出的 "_"）。几条最终落到同一个处理函数，无歧义。
        self._shortcuts_copies = []
        for _cp_seq, _cp_delta in (("Ctrl+=", 1), ("Ctrl++", 1),
                                   ("Ctrl+Shift+=", 1), ("Ctrl+Shift++", 1),
                                   ("Ctrl+-", -1), ("Ctrl+Shift+-", -1),
                                   ("Ctrl+_", -1), ("Ctrl+Shift+_", -1)):
            _sc = QShortcut(QKeySequence(_cp_seq), self)
            _sc.setContext(Qt.ApplicationShortcut)
            _sc.activated.connect(lambda d=_cp_delta: self._on_shortcut_copies(d))
            self._shortcuts_copies.append(_sc)

        # 菜单建完了：按本地库里当前真实的未同步条数定一次「离线未同步订单」显隐
        # （此刻状态栏还没建，_refresh_offline_badge 只动菜单项；角标随后由
        #  _init_cloud_client → _refresh_offline_badge 补一次）
        self._refresh_offline_badge()

    # ---- 系统托盘（后台常驻）----

    def _setup_tray(self):
        """建托盘图标 + 右键菜单（4.6.0 起：关窗口 = 收回托盘，程序继续在后台跑）。

        图标用程序 LOGO（HN_printer.png，安装包里就有；.ico 只给安装程序用、不随包分发）。
        托盘不可用时 self._tray 保持 None，closeEvent 退回旧行为「关窗口即退出」——
        绝不能把程序藏进一个不存在的托盘里，变成"进程还在但人找不到"。
        """
        self._tray = None
        try:
            from tray_icon import TrayController
            icon_path = os.path.join(os.path.dirname(os.path.abspath(__file__)), "HN_printer.png")
            icon = QIcon(icon_path) if os.path.isfile(icon_path) else self.windowIcon()
            ctrl = TrayController(self, icon, APP_VERSION)
            if ctrl.start():
                self._tray = ctrl
                self._log("🖥 已常驻系统托盘：关闭窗口不会退出进程，要退出请右键托盘图标 → 退出")
                # 2026-11-11 现场（用户报「标签页管理器开着时从托盘退出，程序直接消失、订单还留着」）：
                # Qt 默认 quitOnLastWindowClosed=True —— 主窗常驻托盘时是不可见的，最后可见的那个
                # 对话框（标签页管理器 / 未完成确认框）一关，Qt 就直接结束事件循环，
                # closeEvent 里「还有没打完的 / 放弃上报 / 保存配置」一步都没机会走。
                # 常驻期间必须关掉它：真退出只有 _quit_app 一条路（它自己 QApplication.quit()）。
                # 托盘不可用时这条不执行，仍保持默认值（关窗即退出，不会留下"没有窗口的进程"）。
                QApplication.setQuitOnLastWindowClosed(False)
            else:
                ctrl.deleteLater()
        except Exception as e:
            logger.warning(f"创建系统托盘失败（关闭窗口仍按旧行为退出）: {e}")

    def _minimize_to_tray(self):
        """关窗口 → 收回托盘（云端接单 / 外部打印监视 / 预约出纸都不中断）。"""
        self.hide()
        if getattr(self, "_tray", None) is not None:
            self._tray.notify_hidden()
        self._log("🖥 窗口已收进系统托盘，程序继续在后台运行")
        try:
            from layout_diag import snapshot as _diag
            _diag(self, "转入托盘")
        except Exception as e:
            logger.debug(f"布局取证失败（忽略）: {e}")

    def _restore_from_tray(self):
        """从托盘恢复主窗口（显示应用 / 双击图标 / 重复启动置前 共用）。"""
        # 布局取证：开机自启（--start-minimized）的窗口从未 show 过，这里是它的首次显示。
        # 恢复前/后/+0ms/+800ms 各记一次，用来判断"布局在隐藏态算错"还是"show 之后才崩"。
        _diag = None
        try:
            from layout_diag import snapshot as _diag_fn
            _diag = _diag_fn
            _diag(self, "恢复前")
        except Exception as e:
            logger.debug(f"布局取证不可用（忽略）: {e}")
        if self.isMinimized():
            self.showNormal()
        elif not self.isVisible():
            self.show()
        self.setWindowState((self.windowState() & ~Qt.WindowMinimized) | Qt.WindowActive)
        self.raise_()
        self.activateWindow()
        if _diag is not None:
            def _diag_later(_tag):
                # 窗口可能在 800ms 内被关掉（托盘退出/崩溃重建）：自毁对象的调用会抛
                # RuntimeError，PySide6 的槽里未捕获异常会直接带走进程，必须自己吞。
                try:
                    _diag(self, _tag)
                except Exception:
                    pass
            try:
                _diag(self, "恢复后·立即")
                QTimer.singleShot(0, lambda: _diag_later("恢复后·下一轮事件"))
                QTimer.singleShot(800, lambda: _diag_later("恢复后·+800ms"))
            except Exception as e:
                logger.debug(f"布局取证失败（忽略）: {e}")

    def _bring_main_window_to_front(self):
        """把主窗口叫到最前面（程序主动把操作员切到某个标签页时用）。

        为什么单独一个函数（2026-11-18 用户现场）：`_restore_from_tray()` 只保证"窗口是
        可见的"，被别的程序盖住（可见、非前台）时它什么都不做 —— 退出确认框点「去到这个
        标签页」后标签页确实切了，主窗口却仍在浏览器后面，操作员看到的就是"点了没反应"。
        三种状态都要能叫回来：最小化 → showNormal；收进托盘（hide）→ show；
        只是被盖住 → raise/activate，Qt 抢不到前台时用 Win32 兜底。
        """
        self._restore_from_tray()
        try:
            _wh = self.windowHandle()
            if _wh is not None:
                _wh.requestActivate()
        except Exception as e:
            logger.debug(f"requestActivate 失败（继续 Win32 兜底）: {e}")
        try:
            import ctypes
            from ctypes import wintypes

            _u32 = ctypes.windll.user32
            _u32.GetForegroundWindow.restype = wintypes.HWND
            _u32.GetWindowThreadProcessId.argtypes = [wintypes.HWND,
                                                      ctypes.POINTER(wintypes.DWORD)]
            _u32.GetWindowThreadProcessId.restype = wintypes.DWORD
            _u32.AttachThreadInput.argtypes = [wintypes.DWORD, wintypes.DWORD, wintypes.BOOL]
            _u32.SetForegroundWindow.argtypes = [wintypes.HWND]
            _u32.SetForegroundWindow.restype = wintypes.BOOL
            _u32.BringWindowToTop.argtypes = [wintypes.HWND]
            _hwnd = wintypes.HWND(int(self.winId()))
            if _u32.SetForegroundWindow(_hwnd):
                return
            # 前台锁：SetForegroundWindow 只对"当前前台进程"放行。被拒时把本线程的输入
            # 队列临时挂到当前前台线程上再抢一次，成功后摘下来（失败也只是任务栏闪一下，
            # 窗口已经 raise 过，不影响使用）。
            _tid_me = ctypes.windll.kernel32.GetCurrentThreadId()
            _fg = _u32.GetForegroundWindow()
            _tid_fg = _u32.GetWindowThreadProcessId(_fg, None) if _fg else 0
            _attached = False
            if _tid_fg and _tid_fg != _tid_me:
                _attached = bool(_u32.AttachThreadInput(_tid_me, _tid_fg, True))
            try:
                _u32.BringWindowToTop(_hwnd)
                _u32.SetForegroundWindow(_hwnd)
            finally:
                if _attached:
                    _u32.AttachThreadInput(_tid_me, _tid_fg, False)
        except Exception as e:
            logger.debug(f"Win32 置前兜底失败（窗口已 raise，忽略）: {e}")

    def _ensure_visible_for_close_dialog(self):
        """退出流程要弹确认框之前，才把藏在托盘里的主窗口叫回前台。

        为什么不再在 _quit_app 里无条件 `_restore_from_tray()`（2026-11-01 现场）：
        用户从托盘点「退出」时，如果没有任何需要确认的东西（订单全打完 / 标签页全空），
        程序只是"亮一下再死"—— 那个 show() 会闪出一个还没来得及重绘的白窗口，紧接着
        进程退出（现场原话：「突然置于前台然后画面全白，然后退出」）。确认框都是主窗口的
        子窗口，看不见父窗口等于没弹，所以只在真要问的时候才 show，别的路径一帧都不亮。
        """
        try:
            if not self.isVisible():
                self._restore_from_tray()
        except Exception as e:
            logger.debug(f"退出前恢复主窗口失败（继续退出）: {e}")

    def _close_modal_dialogs_for_quit(self):
        """真退出前先收掉模态子窗（标签页管理器等 exec() 中的对话框）。

        为什么必须先收（2026-11-11 现场）：这些窗是主窗的子窗，`exec()` 把事件循环占在
        它们自己那一层；此时 `close()` 的收尾（未完成确认 / 放弃上报 / 保存配置）要么被挡住，
        要么刚跑完 Qt 就按「最后可见窗口关了」把进程结束 —— 表现就是"程序直接没了、订单还在"。
        关掉它们 = 操作员在点「退出」时也已经同意离开这一层，收尾流程随即接管。
        """
        try:
            dlg = getattr(self, "_tab_manager_dialog", None)
            if dlg is not None and dlg.isVisible():
                dlg.reject()
        except (AttributeError, RuntimeError):
            pass
        # 兜底：任何还活着的模态窗（未完成确认、补录、半成品补救…）一并收掉。
        # 上面已经 reject 过的不再重复；最多收 5 个，防死循环。
        try:
            for _ in range(5):
                modal = QApplication.activeModalWidget()
                if modal is None or modal is self:
                    break
                if hasattr(modal, "reject"):
                    modal.reject()
                else:
                    modal.close()
        except (AttributeError, RuntimeError):
            pass

    def _quit_app(self):
        """真正的退出（关窗口只是收回托盘）。

        三个入口共用：文件 → 退出、托盘 → 退出、更新安装前自动退出。
        窗口藏在托盘里时**不**预先叫回前台 —— 只有 closeEvent 里真要弹确认框时才 show
        （见 _ensure_visible_for_close_dialog；否则会闪一下白窗口）。
        """
        # 2026-11-11 现场：标签页管理器（exec() 模态窗）开着时从托盘退出，程序直接消失、
        # 标签页与订单原样留在配置里。模态循环还占着事件循环，主窗的 close() 走不完收尾。
        # 所以先把模态子窗收掉（等于点「关闭」），再让 closeEvent 正常跑确认流程。
        self._close_modal_dialogs_for_quit()
        self._force_quit = True
        self._close_done = False
        self.close()
        if self._force_quit and not self._close_done:
            # close() 没能把 closeEvent 走完（还有别的 exec() 模态窗）→ 再收一次、再试一次
            self._close_modal_dialogs_for_quit()
            self.close()
        # closeEvent 里任何一处 event.ignore()（用户改主意）都会把 _force_quit 复位，
        # 走到这里还亮着 ⇒ 真的退：收掉托盘图标再退进程（否则通知区留残影）。
        if self._force_quit:
            if getattr(self, "_tray", None) is not None:
                self._tray.stop()
            QApplication.quit()
        else:
            # 退出被用户在确认框里取消（攒批纸叠 / 打印进行中 / 未打印标签页）：
            # 本次不装更新，并清掉两处一次性标记 —— 否则下一次普通关窗会跳过
            # 「未打印标签页」确认，把订单静默放弃；残留的待装清单也会在下次退出时诈尸。
            self._pending_update_install = None
            self._update_install_confirmed = False

    # ---- 自更新（检查 / 下载 / 触发静默安装）----

    def _set_update_menu_state(self, busy: bool, label: str = ""):
        """更新相关菜单项状态：检查/下载期间禁用，防重复触发。"""
        action = getattr(self, '_update_action', None)
        if action is None:
            return
        action.setEnabled(not busy)
        if busy:
            action.setText(label)
            return
        # 2026-11-03：查到新版本却在菜单里「隐身」= 操作员永远想不起来点。
        # 桌面常驻进程可能好几天不重启（现场：DESKTOP-REDACTED 跑着 4.6.0，
        # 08:20 看到 4.6.1 提示后一直没升，12:51 的补报仍丢归属）。菜单文案常驻标记。
        pending = str(getattr(self, '_update_pending_version', '') or '')
        action.setText(f"检查更新(&U) ⬆ 有新版本 v{pending}" if pending else "检查更新(&U)")

    def _start_update_check(self, manual: bool = False, quiet: bool = False):
        """启动检查更新（后台线程，结果经 _updateCheckDone 信号回主线程）。

        `quiet=True`：后台周期复检（每 2 小时）——只更新菜单标记 + 写日志，**不弹窗**，
        不打断正在进行的打印。启动检查（manual=False 且 quiet=False）仍弹一次提示窗。
        """
        if self._update_checking:
            return
        self._update_checking = True
        self._update_check_quiet = bool(quiet)
        self._set_update_menu_state(True, "检查更新中...")
        if manual:
            self._log("☁ 正在检查更新...")
        threading.Thread(target=self._update_check_worker, args=(manual,), daemon=True).start()

    def _update_check_worker(self, manual: bool):
        try:
            from updater import (fetch_update_info, compare_versions, VersionFormatError,
                                 last_reject_reason)
            manifest = fetch_update_info()
            if not manifest:
                # 区分「网络/服务器问题」与「清单被安全校验拒绝」（host 白名单/哈希必填/验签）：
                # 后者必须让操作员看见原因，不能混成"检查更新失败，请检查网络"。
                reject = last_reject_reason()
                if reject:
                    self._updateCheckDone.emit(("rejected", reject, manual))
                elif manual:
                    self._updateCheckDone.emit(("latest", None, manual))
                else:
                    self._updateCheckDone.emit(("none", None, manual))
                return
            try:
                newer = compare_versions(APP_VERSION, manifest.get("version", ""))
            except VersionFormatError as e:
                # 版本号含非数字段（如 "4.5.13a"）：显式报错，绝不静默当作"无更新"
                self._updateCheckDone.emit(("manifest_error", str(e), manual))
                return
            if newer:
                self._updateCheckDone.emit(("available", manifest, manual))
            elif manual:
                self._updateCheckDone.emit(("latest", None, manual))
            else:
                self._updateCheckDone.emit(("none", None, manual))
        except Exception:
            self._updateCheckDone.emit(("error", None, manual))

    def _on_update_check_result(self, result):
        kind, manifest, manual = result
        self._update_checking = False
        quiet = bool(getattr(self, '_update_check_quiet', False))
        self._update_check_quiet = False
        # 菜单标记：有新版本就常驻显示；确认已是最新/没有清单则清掉
        if kind == "available" and isinstance(manifest, dict):
            self._update_pending_version = str(manifest.get("version") or "")
        elif kind in ("latest", "none", "error", "rejected", "manifest_error"):
            if kind in ("latest", "none"):
                self._update_pending_version = ""
        if kind in ("ready", "download_fail", "code_fail"):
            self._on_update_ready(result)
            return
        # 检查结束（无更新/有更新待确认）→ 恢复菜单项
        self._set_update_menu_state(False)
        if kind == "available":
            version = manifest.get("version", "")
            notes = (manifest.get("notes") or "").strip()
            # 下载码体系（4.7.0+）：清单可以不带 url，改由「凭码换令牌」拿下载地址。
            # 判断只认「有没有 url」，不看版本号 —— 过渡期两种清单都能被同一条逻辑处理。
            try:
                from updater import manifest_needs_code
                needs_code = manifest_needs_code(manifest)
            except Exception:
                needs_code = False
            # 「重新输入下载码」用：不开新一轮网络请求也能重试（版本信息已经校验过了）
            self._update_needs_code_manifest = manifest if needs_code else None
            msg = f"发现新版本 v{version}（当前 v{APP_VERSION}）"
            if notes:
                msg += f"\n\n更新说明：\n{notes}"
            if quiet:
                # 周期复检：不弹窗（可能正在打印），只留菜单标记 + 日志
                self._log(f"⬆ 后台检查发现新版本 v{version}（当前 v{APP_VERSION}），"
                          f"点「帮助 → 检查更新」升级")
                return
            if manual:
                # S1-02 改动 4（2026-10-23）：只有**这一次明确点击**才允许进入下载 → 生成
                # update.cmd（/VERYSILENT 静默安装）。
                # 2026-11-24 用户要求：不再「先弹一句话框再弹输入框」——直接开左右两栏的
                # 「发现新版本」窗口（左 COS 要码 / 右 GitHub 免费），选哪栏由用户当场决定。
                # 这也是唯一能让更新进入下载的入口：窗口里的按钮点下去才调 _perform_update。
                self._prompt_update_channel(manifest, needs_code=needs_code)
            else:
                # 启动检查（manual=False）：**只提示**，不下载、不写 update.cmd、不安装。
                # 用户此刻多半正要开工，自动装会打断打印（旧行为：启动 4 秒弹「是否立即更新」，
                # 默认按钮还是「是」）。这里只给一个「稍后」，把决定权交回菜单。
                msg += ("\n\n为避免打断正在进行的打印，启动时不会自动更新。\n"
                        "需要升级时请点「帮助 → 检查更新」手动下载安装，\n"
                        "也可以直接到 GitHub Release 下载。")
                box = QMessageBox(self)
                box.setIcon(QMessageBox.Information)
                box.setWindowTitle("发现新版本")
                box.setText(msg)
                btn_gh = box.addButton("从 GitHub 下载", QMessageBox.ActionRole)
                btn_later = box.addButton("稍后", QMessageBox.RejectRole)
                box.setDefaultButton(btn_later)
                box.exec()
                if box.clickedButton() is btn_gh:
                    self._open_github_release()
        elif kind == "rejected":
            # 清单没通过安全校验（host 白名单 / 哈希必填 / ed25519 验签）→ 绝不降级更新。
            detail = manifest if isinstance(manifest, str) else str(manifest)
            self._log(f"⚠ 更新清单未通过安全校验，已拒绝本次更新：{detail}")
            if manual:
                QMessageBox.warning(
                    self, "检查更新",
                    f"更新清单未通过安全校验，已拒绝本次更新：\n{detail}\n\n"
                    "（可能是清单被篡改，或发布流程未按新规签名；请联系发布者核对。）")
        elif kind == "latest" and manual:
            QMessageBox.information(self, "检查更新", f"当前已是最新版本 v{APP_VERSION}")
        elif kind == "manifest_error":
            # 版本号含非数字段 → 显式报错。旧实现会把非数字段归零，导致此类版本
            # 永远判定为"不更新"，发布者无从察觉（静默失效）。
            detail = manifest if isinstance(manifest, str) else str(manifest)
            self._log(f"⚠ 更新清单版本号格式非法，已跳过本次更新：{detail}")
            if manual:
                QMessageBox.warning(
                    self, "检查更新",
                    f"更新清单版本号格式非法，已拒绝本次更新：\n{detail}\n\n"
                    "版本号只允许纯数字点分段（如 4.5.14），请联系发布者修正。")
        elif kind == "error" and manual:
            QMessageBox.warning(self, "检查更新", "检查更新失败，请检查网络连接后重试")

    def _perform_update(self, manifest: dict, code: str = ""):
        """用户明确点击后才走到这里：检查打印状态 → 下载进度窗口 → 后台下载
        → 生成 update.cmd（/VERYSILENT）→ 退出主程序。

        S1-02 改动 4（2026-10-23）：本方法是**唯一**能让更新进入"下载 + 静默安装"的入口，
        只由 _on_update_check_result 的 manual 分支在用户明确选择后调用；
        启动自动检查不会、也不能调用它。

        2026-11：`code` 非空表示走「下载码 → 短时令牌 → COS」这条内部通道；
        否则说明清单自带 url（过渡期的老清单）。
        """
        if self._worker and self._worker.isRunning():
            reply = QMessageBox.question(
                self, "正在打印",
                "当前有打印任务正在进行。\n更新需要退出程序，建议先完成打印。\n\n仍要立即更新吗？",
                QMessageBox.Yes | QMessageBox.No, QMessageBox.No)
            if reply != QMessageBox.Yes:
                return
        self._log(f"☁ 开始下载更新安装包 v{manifest.get('version', '')}...")
        self._set_update_menu_state(True, "更新下载中...")
        # 下载进度弹窗（可取消）
        from PySide6.QtWidgets import QProgressDialog
        dlg = QProgressDialog("正在连接服务器...", "取消", 0, 100, self)
        dlg.setWindowTitle("正在下载更新")
        dlg.setWindowModality(Qt.WindowModal)
        dlg.setMinimumDuration(0)
        dlg.setAutoClose(False)
        dlg.setAutoReset(False)
        dlg.setMinimumWidth(360)
        dlg.show()
        self._update_dlg = dlg
        self._update_cancelled = False
        self._updateProgress.connect(self._on_update_progress)
        dlg.canceled.connect(self._on_update_download_cancel)
        threading.Thread(target=self._update_download_worker, args=(manifest, code),
                         daemon=True).start()

    def _on_update_progress(self, downloaded: int, total: int):
        """主线程：更新下载进度弹窗。"""
        dlg = getattr(self, '_update_dlg', None)
        if not dlg:
            return
        if total > 0:
            dlg.setMaximum(total)
            dlg.setValue(downloaded)
            dlg.setLabelText(
                f"正在下载更新… {downloaded / 1048576:.1f} / {total / 1048576:.1f} MB")
        else:
            dlg.setMaximum(0)  # 未知总大小 → 忙碌态

    def _on_update_download_cancel(self):
        """用户取消下载 → 通知后台线程中止（回调返回 False 抛 UpdateCancelled）。"""
        self._update_cancelled = True
        self._log("☁ 已取消更新下载")

    def _update_download_worker(self, manifest: dict, code: str = ""):
        """后台：下载安装包（带进度回调）→ 哈希校验 → 把「待安装」材料交回主线程。

        2026-11-27：这里**只下载，不装**。旧写法在这里就 `write_update_cmd` +
        `_run_cmd_minimized` 把安装器拉起来，而 update.cmd 的等待循环有上限（约 1~2 分钟），
        到点不管主进程是否还活着都会静默安装 —— 用户点「稍后安装」继续打单，过一两分钟
        安装器就会把正在运行的程序目录删掉。现在改成：这里只算好 install_dir / start_cmd，
        真正写 cmd 与启动都发生在用户点「立即安装」且退出确认全部走完之后
        （_prepare_update_install / _run_pending_update_install）。
        """
        try:
            from updater import (prepare_update, prepare_update_with_code, DownloadCodeError,
                                 device_id)
            import sys as _sys

            def _progress(downloaded: int, total: int):
                # 回调在下载线程：经信号回主线程更新弹窗；返回 False 表示用户取消
                self._updateProgress.emit(int(downloaded), int(total))
                return not getattr(self, '_update_cancelled', False)

            # S1-02（2026-10-23）：user_confirmed=True —— 本函数只由 _perform_update（用户
            # 明确点击）启动；updater 会再次校验清单（host 白名单 + 哈希必填 + ed25519 验签），
            # 验签失败在这里就会返回 None，一步安装包都不会下载。
            if code:
                # 内部通道：清单里没有下载地址，凭下载码换一枚 10 分钟、单次使用的令牌，
                # 服务端 302 到 COS 预签名直链。哈希仍然只认**签名过的清单**。
                try:
                    result = prepare_update_with_code(
                        manifest, APP_VERSION, code, hwid=device_id(),
                        progress_cb=_progress, user_confirmed=True)
                except DownloadCodeError as e:
                    logger.warning(f"下载码校验失败: {e.code} {e.message}")
                    self._updateCheckDone.emit(
                        ("code_fail", (e.message, bool(e.suggest_github)), False))
                    return
            else:
                result = prepare_update(manifest, APP_VERSION, progress_cb=_progress,
                                        user_confirmed=True)
            if not result:
                self._updateCheckDone.emit(("download_fail", None, False))
                return
            setup_path, exe_path = result
            # 启动新程序的完整命令 + 显式安装目录：
            # - 打包版：/DIR 指向当前程序目录（保证更新永远装到当前安装位置，
            #   无论发布者是否修改默认安装路径，已装用户都能原地升级）；启动即当前 exe
            # - 源码版：不装安装包到当前目录，保持安装包默认位置；启动用 cd /d + 相对文件名
            if getattr(_sys, "frozen", False):
                install_dir = os.path.dirname(exe_path)
                start_cmd = f'start "" "{exe_path}"'
            else:
                install_dir = ""
                script_dir = os.path.dirname(os.path.abspath(_sys.argv[0]))
                argv0 = os.path.basename(_sys.argv[0]) or "main.py"
                start_cmd = (
                    f'cd /d "{script_dir}" & start "" "{exe_path}" "{argv0}"')
            # 2026-11-27：只把材料交回主线程。用户点「立即安装」之前**不写 cmd、不启动安装器**
            # （原因见本方法文档串：update.cmd 的等待循环有上限，超时后会在程序运行中静默安装）。
            self._updateCheckDone.emit(("ready", manifest, {
                "setup_path": setup_path,
                "exe_path": exe_path,
                "install_dir": install_dir,
                "start_cmd": start_cmd,
            }))
        except Exception as e:
            logger.error(f"更新准备失败: {e}")
            self._updateCheckDone.emit(("download_fail", None, False))

    def _on_update_ready(self, result):
        kind, manifest, _manual = result
        # 恢复更新菜单项（下载/安装流程结束）
        self._set_update_menu_state(False)
        # 关闭下载进度弹窗
        dlg = getattr(self, '_update_dlg', None)
        if dlg is not None:
            dlg.close()
            self._update_dlg = None
        if kind == "ready":
            spec = _manual if isinstance(_manual, dict) else {}
            self._log(f"☁ 更新安装包已就绪 v{manifest.get('version', '')}")
            self._update_install_confirmed = False
            if not self._confirm_install_update(manifest, spec):
                # 收起进度弹窗后**不退出**：安装包留在 ready\，下次点「检查更新」直接复用
                return
            self._log("☁ 即将退出并自动安装新版本...")
            # 必须走 _quit_app：4.6.0 起裸 close() 只是收进托盘，update.cmd 等不到进程退出，
            # 安装永远装不上。_quit_app 置 _force_quit 走完整退出流程。
            self._quit_app()  # update.cmd 轮询到进程退出后执行静默安装并启动新版本
        elif kind == "code_fail":
            message, suggest_github = (manifest if isinstance(manifest, tuple)
                                       else (str(manifest), True))
            self._log(f"⚠ 下载码未通过校验：{message}")
            # 2026-11-24：不再单开一个「下载码未通过校验」框 —— 回到同一个左右两栏窗口，
            # 把失败原因显示在左栏（用户可以就地改码，或直接改走右栏 GitHub）。
            manifest2 = getattr(self, '_update_needs_code_manifest', None)
            if isinstance(manifest2, dict):
                self._prompt_update_channel(manifest2, needs_code=True, error=message)
            else:
                box = QMessageBox(self)
                box.setIcon(QMessageBox.Warning)
                box.setWindowTitle("下载码未通过校验")
                box.setText(f"{message}\n\n"
                            "下载码由超级管理员创建，形如 ABCD-EFGH，区分不了大小写。")
                btn_gh = None
                if suggest_github:
                    btn_gh = box.addButton("从 GitHub 下载", QMessageBox.AcceptRole)
                btn_close = box.addButton("关闭", QMessageBox.RejectRole)
                box.setDefaultButton(btn_gh or btn_close)
                box.exec()
                if btn_gh is not None and box.clickedButton() is btn_gh:
                    self._open_github_release()
        elif kind == "download_fail":
            if getattr(self, '_update_cancelled', False):
                QMessageBox.information(
                    self, "更新已取消",
                    "更新下载已取消。\n\n（已下载的部分会保留，下次点「检查更新」接着下，"
                    "不会从头再来。）")
            else:
                QMessageBox.warning(self, "更新失败", "下载或准备更新安装包失败，请稍后重试。")

    def _confirm_install_update(self, manifest: dict, spec: dict = None) -> bool:
        """下载完成 → 先按退出流程处理未完成订单，再明确问「立即安装 / 稍后」。

        2026-11-27 现场（用户原话）：「只有个『下载完成』，没有自动进行安装，
        或者弹出什么提示框，如果有未完成的订单，需要转到标签页（和退出时同样的逻辑）」。

        根因：ready 分支原来直接 `_quit_app()`，而退出流程会被 closeEvent 里的
        「有未打印的标签页」确认框接住 —— 用户在**那个**框里点「取消」等于不退出，
        update.cmd 等不到进程退出，安装包就永远躺在 ready\\ 里没人管，界面上一句
        「下载完成」之后就再没动静了。现在把这一步摊开：先说清楚要退出安装，
        未完成订单给和关窗时一模一样的三个去处（去标签页 / 标签页管理器 / 确定退出）。

        `spec` 是下载线程交回来的材料（setup_path / exe_path / install_dir / start_cmd）；
        **只有**用户在这里点「立即安装」才会写 update.cmd，且启动安装器还要等退出确认全部走完
        （见 _prepare_update_install / _run_pending_update_install）。
        """
        self._ensure_visible_for_close_dialog()
        info = self._unfinished_tabs_info()
        if info:
            choice = self._ask_unfinished_tabs(info)
            if choice != "quit":
                self._log(f"☁ 更新已就绪，但还有未打印的文件（{choice}）：先处理，暂不安装")
                if choice == "goto" and info:
                    self._goto_tab(info[0]["key"])
                elif choice == "manager":
                    self._show_tab_manager()
                return False
            # 上面已经问过一次「确定要带着未打印的标签页退出吗」→ closeEvent 不再问第二遍
            self._update_install_confirmed = True
        ver = str((manifest or {}).get("version") or "")
        box = QMessageBox(self)
        box.setIcon(QMessageBox.Question)
        box.setWindowTitle("更新已下载完成")
        box.setText(f"v{ver} 的安装包已下载并通过校验。\n\n"
                    "现在安装吗？程序会先退出，装好后自动重新打开。\n"
                    "选「稍后安装」也不会白下：安装包留在本地，下次检查更新直接复用。")
        btn_now = box.addButton("立即安装并重启", QMessageBox.AcceptRole)
        btn_later = box.addButton("稍后安装", QMessageBox.RejectRole)
        box.setDefaultButton(btn_now)
        box.exec()
        if box.clickedButton() is not btn_now:
            self._update_install_confirmed = False  # 这次不退出，别影响以后正常的关窗确认
            self._log("☁ 更新已下载：本次不安装（安装包已保留，下次不会再下载）")
            return False
        if not self._prepare_update_install(manifest, spec or {}):
            self._update_install_confirmed = False  # 没准备成功 → 不退出，用户可重试
            return False
        self._update_install_confirmed = True
        return True

    def _prepare_update_install(self, manifest: dict, spec: dict) -> bool:
        """用户确认「立即安装」后才写 update.cmd 与回滚说明；写不出来就地报错、不退出。

        2026-11-27：这两步原来在下载线程里、用户还没看到确认框时就做了。现在必须在这里，
        因为「写 cmd」本身是安全的，「启动 cmd」才是危险的（启动点见 _run_pending_update_install）；
        在这里写还能把磁盘错误当场告诉用户，而不是静默失败。
        """
        setup_path = str(spec.get("setup_path") or "")
        exe_path = str(spec.get("exe_path") or "")
        start_cmd = str(spec.get("start_cmd") or "")
        install_dir = str(spec.get("install_dir") or "")
        if not (setup_path and exe_path and start_cmd):
            QMessageBox.warning(self, "更新准备失败",
                                "安装包信息不完整，请重新点「检查更新」。")
            return False
        try:
            from updater import write_update_cmd, write_update_note
        except Exception as e:  # noqa: BLE001
            logger.error(f"加载更新写盘模块失败: {e}")
            QMessageBox.warning(self, "更新准备失败",
                                "无法准备更新安装器，请稍后重试。")
            return False
        cmd_path = os.path.join(os.path.dirname(setup_path), "update.cmd")
        if not write_update_cmd(setup_path, exe_path, cmd_path,
                                start_cmd=start_cmd, install_dir=install_dir,
                                allow_silent_install=True):
            QMessageBox.warning(self, "更新准备失败",
                                "无法生成 update.cmd（目录可能不可写），请稍后重试。")
            return False
        # 体检 🔴17：在**启动安装器之前**把「这次更新怎么回滚」写下来。
        # 安装器会先删程序目录，装失败时程序已经不在了，唯一还活着的就是这个说明。
        _note = write_update_note(os.path.dirname(setup_path), APP_VERSION,
                                  str((manifest or {}).get("version") or ""),
                                  setup_path, install_dir)
        if _note:
            self._log(f"☁ 已写回滚说明：{_note}")
        self._pending_update_install = {"cmd_path": cmd_path}
        return True

    def _run_pending_update_install(self) -> None:
        """退出流程最后一刻才真正启动 update.cmd（由 closeEvent 收尾调用）。

        位置就是安全边界：早一步，用户还可能改主意（「稍后安装」、或在攒批/打印确认里
        选「不退出」），而安装器已经在等主进程退出；update.cmd 的等待循环有上限，
        到点会在程序仍在运行时静默安装，把正在跑的 exe / _internal 删掉。
        """
        spec = getattr(self, "_pending_update_install", None)
        self._pending_update_install = None
        if not spec:
            return
        cmd_path = str(spec.get("cmd_path") or "")
        try:
            from updater import _run_cmd_minimized
            if not _run_cmd_minimized(cmd_path):
                logger.error(f"启动更新安装器失败：{cmd_path}")
        except Exception as e:  # noqa: BLE001
            logger.error(f"启动更新安装器失败：{e}（可手动运行 {cmd_path} 完成安装）")

    def _open_github_release(self) -> None:
        """打开 GitHub Release 页（公开、免费、不限量的推荐下载渠道）。"""
        try:
            from updater import GITHUB_RELEASE_URL
        except Exception:
            GITHUB_RELEASE_URL = "https://github.com/huonanwholovecomputer/h_n-printer/releases/latest"
        self._log(f"☁ 已打开 GitHub Release 下载页：{GITHUB_RELEASE_URL}")
        QDesktopServices.openUrl(QUrl(GITHUB_RELEASE_URL))

    def _on_show_download_code(self):
        """帮助 → 安装包下载码：只读取并展示当前内部下载码（不做创建/轮换）。

        创建、轮换、永不过期开关都在管理端（小程序「我」页 → COS 下载码；结算页 → 授权页）；
        本机只负责「把码抄到另一台机器上去更新」。取不到就照实说，不弹错误框 ——
        这条菜单项不该因为服务器没配 COS、或本机 token 没有 admin scope 而变红。
        """
        client = getattr(self, "_cloud_client", None)
        if client is None:
            QMessageBox.information(self, "安装包下载码", "云端未连接，暂时取不到下载码。")
            return
        try:
            res = client.fetch_download_code() or {}
        except Exception as e:  # noqa: BLE001
            res = {"success": False, "message": str(e)}
        if not res.get("success"):
            QMessageBox.information(
                self, "安装包下载码",
                "暂时取不到下载码：" + str(res.get("message") or "未知原因")
                + "\n\n（这一项只有超级管理员在管理端可见；"
                "普通用户请直接从 GitHub Release 下载安装包。）")
            return
        code = str(res.get("code") or "")
        mode = str(res.get("mode") or "")
        expires = str(res.get("expires_at") or "")
        if mode == "permanent":
            valid = "永不过期"
        elif expires:
            valid = "有效期至 " + expires
        else:
            valid = "定期更换"
        text = (f"当前安装包下载码：{code}\n{valid}\n\n"
                "更新时点「帮助 → 检查更新」，在「发现新版本」窗口左栏（本站加速通道）\n"
                "填这串码即可（不分大小写）；右栏是 GitHub 免费下载。\n"
                "公开用户请直接从 GitHub Release 下载安装包（免费、不限量）。")
        box = QMessageBox(self)
        box.setIcon(QMessageBox.Information)
        box.setWindowTitle("安装包下载码")
        box.setText(text)
        btn_copy = box.addButton("复制下载码", QMessageBox.ActionRole)
        box.addButton("关闭", QMessageBox.RejectRole)
        box.exec()
        if box.clickedButton() is btn_copy:
            QApplication.clipboard().setText(code)
            self._log("☁ 安装包下载码已复制到剪贴板")

    def _prompt_update_channel(self, manifest: dict, needs_code=None, error: str = ""):
        """发现新版本 → 弹「左 COS / 右 GitHub」窗口，并按用户点的那一栏分派。

        这是**唯一**能让更新进入「下载 + 静默安装」的入口（_perform_update 的调用点只在这里）：
        用户点了左栏的「用下载码更新」或右栏的「打开 GitHub 下载页」才继续，
        「稍后」/Esc 一律什么都不做。

        `needs_code=None` 时按清单自己判断（没带 url = 必须凭码）；
        传 `error` 表示这是「上一次编码校验失败」的重开，把原因显示在左栏。
        """
        if needs_code is None:
            try:
                from updater import manifest_needs_code
                needs_code = manifest_needs_code(manifest)
            except Exception:
                needs_code = True
        dlg = UpdateChannelDialog(
            self,
            version=str((manifest or {}).get("version") or ""),
            current_version=APP_VERSION,
            notes=str((manifest or {}).get("notes") or "").strip(),
            needs_code=bool(needs_code),
            error=error)
        accepted = dlg.exec() == QDialog.Accepted
        choice, code = dlg.choice, dlg.code
        dlg.deleteLater()
        if not accepted or not choice:
            return
        # 「重新输入下载码」也要能不重新拉清单：版本信息已经验签过，存下来给重试路径用
        self._update_needs_code_manifest = manifest if needs_code else None
        if choice == UpdateChannelDialog.GITHUB:
            self._open_github_release()
            return
        self._perform_update(manifest, code=code)

    def _setup_theme_menu(self, menu):
        """构建主题切换子菜单（单选模式）。"""
        from PySide6.QtGui import QActionGroup

        group = QActionGroup(self)
        group.setExclusive(True)

        for mode in [MODE_SYSTEM, MODE_LIGHT, MODE_DARK]:
            action = QAction(MODE_LABELS[mode], self)
            action.setCheckable(True)
            action.setData(mode)
            if mode == self._theme_manager.mode:
                action.setChecked(True)
            action.triggered.connect(self._on_theme_changed)
            group.addAction(action)
            menu.addAction(action)

    def _setup_top_bar(self, root: QVBoxLayout):
        """顶部：打印机选择 + 保留 PDF 选项。"""
        layout = QHBoxLayout()

        layout.addWidget(QLabel("打印机："))

        self._printer_combo = QComboBox()
        self._printer_combo.setMinimumWidth(200)
        _disable_combo_wheel(self._printer_combo)
        # 换选打印机 → 攒批入口的显隐/生效性随能力立刻变（2026-10：自动双面的机器不显示攒批）
        self._printer_combo.currentIndexChanged.connect(self._on_printer_selection_changed)
        layout.addWidget(self._printer_combo, 1)

        btn_refresh = QPushButton("🔄")
        btn_refresh.setObjectName("btnRefreshPrinters")
        btn_refresh.setToolTip("刷新打印机列表")
        btn_refresh.setFixedSize(36, 36)
        btn_refresh.clicked.connect(self._on_refresh_printers)
        layout.addWidget(btn_refresh)

        layout.addWidget(QLabel("保存转换副本到桌面："))

        self._keep_temp_check = QComboBox()
        self._keep_temp_check.addItems(["否", "是"])
        self._keep_temp_check.setCurrentIndex(0)
        # S1-03（DS-06）：这是"把含顾客文档全文的 PDF 复制到桌面"的开关，桌面副本不受本工具
        # 生命周期清理保护 ⇒ 悬停可见后果、切到"是"时再弹一次确认（见 _on_keep_temp_changed）。
        self._keep_temp_check.setToolTip(retention.KEEP_TEMP_WARNING)
        self._keep_temp_check.currentIndexChanged.connect(self._on_keep_temp_changed)
        _disable_combo_wheel(self._keep_temp_check)
        layout.addWidget(self._keep_temp_check)

        layout.addWidget(QLabel("  单面："))

        self._simplex_price_label = QLabel(f"{self._config.simplex_price:.2f} 元/张")
        self._simplex_price_label.setObjectName("readonlyPrice")
        layout.addWidget(self._simplex_price_label)

        layout.addWidget(QLabel("  双面："))

        self._duplex_price_label = QLabel(f"{self._config.duplex_price:.2f} 元/张")
        self._duplex_price_label.setObjectName("readonlyPrice")
        layout.addWidget(self._duplex_price_label)

        layout.addWidget(QLabel(" DPI："))

        self._render_dpi_combo = QComboBox()
        self._render_dpi_combo.addItems(["自动(设备原生)", "高速(200)", "标清(300)", "清晰(400)", "高清(600)"])
        _disable_combo_wheel(self._render_dpi_combo)
        self._render_dpi_combo.setToolTip(
            "自动(设备原生)：按打印机最终像素 1:1 渲染"
            "（最清晰、推荐，且不再吃 100MB/页内存）；"
            "其它档位是渲染分辨率上限，低于设备分辨率时会被放大一次（换速度）")
        self._render_dpi_combo.currentIndexChanged.connect(self._on_render_dpi_changed)
        layout.addWidget(self._render_dpi_combo)

        root.addLayout(layout)

        # ---- 第二行：标签页附加服务 ----
        row2 = QHBoxLayout()
        row2.setSpacing(6)

        # 标签页指示器：[状态徽标][标签页 N]
        # 口径与标签页选择器同源（见文件顶部 TAB_* 常量）：
        #   · 徽标是**固定宽度槽位**（📑 正常 / 🔒 已固定 / ⏸ 待人工翻纸）；
        #   · 文字标签**固定宽度**且只含「标签页 N」—— 数字位数变化（1→12）也不撑宽。
        # 旧写法把状态和说明都塞进这一个标签（`🔒 标签页 1（含双面：需人工翻纸）`）：
        # 文字一长，右边的 派送/地点/优先级/首页 整排被推走（与加减按钮同一类隐患）。
        # ⏸ 的完整说明改由 tooltip 承担（挂起那一刻的日志里也有原文，见 _hold_for_manual_duplex）。
        self._tab_scope_badge = QLabel("📑")
        self._tab_scope_badge.setObjectName("tabScopeBadge")
        self._tab_scope_badge.setAlignment(Qt.AlignCenter)
        self._tab_scope_badge.setFixedWidth(TAB_BADGE_WIDTH)

        self._tab_scope_label = QLabel(f"标签页 {self._current_tab}")
        self._tab_scope_label.setObjectName("tabScopeLabel")
        self._tab_scope_label.setFixedWidth(TAB_SCOPE_WIDTH)

        scope_row = QHBoxLayout()
        scope_row.setContentsMargins(0, 0, 0, 0)
        scope_row.setSpacing(2)
        scope_row.addWidget(self._tab_scope_badge)
        scope_row.addWidget(self._tab_scope_label)
        row2.addLayout(scope_row)
        row2.addSpacing(8)

        # —— 先创建所有控件 ——

        # 派送开关
        self._delivery_onoff_combo = QComboBox()
        self._delivery_onoff_combo.addItems(["否", "是"])
        _disable_combo_wheel(self._delivery_onoff_combo)
        self._delivery_onoff_combo.currentIndexChanged.connect(self._on_delivery_toggled)

        # 派送地点
        self._delivery_location_combo = QComboBox()
        self._delivery_location_combo.addItems(list(self._config.delivery_percentages.keys()))
        _disable_combo_wheel(self._delivery_location_combo)
        self._delivery_location_combo.currentIndexChanged.connect(self._on_delivery_location_changed)

        # 派送百分比（只读，价格统一在「收支统计 → 设置」维护）
        self._delivery_percent_label = QLabel("0%")
        self._delivery_percent_label.setObjectName("readonlyPrice")
        self._delivery_percent_label.setFixedWidth(44)

        # 优先程度（档位按业务顺序 低→中→高）
        self._urgency_combo = QComboBox()
        self._urgency_combo.addItems(_sort_urgency_keys(self._config.urgency_prices.keys()))
        _disable_combo_wheel(self._urgency_combo)
        self._urgency_combo.currentIndexChanged.connect(self._on_urgency_changed)

        # 优先级价格（只读）
        self._urgency_price_label = QLabel("0.00 元")
        self._urgency_price_label.setObjectName("readonlyPrice")

        # 首页开关
        self._cover_page_onoff_combo = QComboBox()
        self._cover_page_onoff_combo.addItems(["否", "是"])
        _disable_combo_wheel(self._cover_page_onoff_combo)
        self._cover_page_onoff_combo.currentIndexChanged.connect(self._on_cover_page_toggled)

        # 首页价格（只读）
        self._cover_page_price_label = QLabel(f"{self._config.cover_page_price:.2f} 元")
        self._cover_page_price_label.setObjectName("readonlyPrice")

        # —— 派送/地点居左 + 优先级居右 + 首页居右 ——

        # Group 1: 派送（居左，最小宽度）
        g1 = QHBoxLayout()
        g1.setSpacing(2)
        g1.addWidget(QLabel("派送："))
        g1.addWidget(self._delivery_onoff_combo)
        row2.addLayout(g1)

        row2.addSpacing(12)

        # Group 2: 地点（居左，平分剩余空间）
        g2 = QHBoxLayout()
        g2.setSpacing(2)
        g2.addWidget(QLabel("地点："))
        g2.addWidget(self._delivery_location_combo)
        g2.addSpacing(8)   # 数字与下拉框隔开一个字符
        g2.addWidget(self._delivery_percent_label)
        g2.addStretch()
        row2.addLayout(g2, 1)

        # Group 3: 优先级（居右，平分剩余空间）
        g3 = QHBoxLayout()
        g3.setSpacing(2)
        g3.addStretch()
        g3.addWidget(QLabel("优先级："))
        g3.addWidget(self._urgency_combo)
        g3.addSpacing(8)   # 数字与下拉框隔开一个字符
        g3.addWidget(self._urgency_price_label)
        row2.addLayout(g3, 1)

        row2.addSpacing(12)

        # Group 4: 首页（居右，最小宽度）
        g4 = QHBoxLayout()
        g4.setSpacing(2)
        g4.addStretch()
        g4.addWidget(QLabel("首页："))
        g4.addWidget(self._cover_page_onoff_combo)
        g4.addSpacing(8)   # 数字与下拉框隔开一个字符
        g4.addWidget(self._cover_page_price_label)
        row2.addLayout(g4)

        # 初始状态：派送=否时禁用地点
        self._delivery_location_combo.setEnabled(False)

        root.addLayout(row2)

        # 统一输入框高度为下拉框高度（延迟到布局完成后测量实际高度）
        # ⚠ 量高度这件事只能在「已经排版」的状态下做，见 _normalize_input_heights 的注释：
        # 空启动（--start-minimized）时窗口从未 show，height() 是 QWidget 默认的 480，
        # 照它 setFixedHeight 会把 4 个下拉框钉成 480 高，整窗最小高度凭空 +893px
        # ——就是 2026-12-01「开机静默启动画面错乱」的根因。
        QTimer.singleShot(0, self._normalize_input_heights)

    def _normalize_input_heights(self, attempt: int = 0) -> None:
        """把 DPI / 派送 / 优先级 / 首页 四个下拉框的高度对齐到「打印机」下拉框。

        硬约束：**只用已排版控件的实测高度**。空启动路径（`--start-minimized`，见 main.py）
        是「构造 → 直接收进托盘」，窗口从未 show，`_printer_combo.height()` 还是 QWidget
        的默认 480；照它 `setFixedHeight(480)` ⇒ 这两行的最小高度 +442/+451，整个 pane 的
        最小高度凭空 +893px（实测 350 → 1243），表格被压到 62px、顶栏错位、屏幕上出现一
        串 480 高的黑条，而且 fixed 高度是永久的 ⇒ 从托盘恢复多少次都不会自愈。
        未排版/量到的值明显离谱时退回 sizeHint（实测 29px，与排版后一致）；首次真正
        show 之后再校正一次（showEvent），保证可见后仍与打印机下拉框等高。
        """
        combo = getattr(self, "_printer_combo", None)
        if combo is None:
            return
        hint_h = combo.sizeHint().height()
        combo_h = combo.height()
        # 只有「可见 + 量到正常值」才采信实测高度；否则（从未 show / 被别的代码钉死了离谱值）
        # 一律退回 sizeHint。这里绝不采信 480 那种默认几何 —— 那正是错乱的源头。
        if not combo.isVisible() or combo_h <= 0 or combo_h > 200:
            combo_h = hint_h
        if combo_h <= 0 or combo_h > 200:
            # 样式/字体还没就绪（极端情况）：等下一拍再量，最多重试 20 次（约 2 秒）
            if attempt < 20:
                QTimer.singleShot(100, lambda: self._normalize_input_heights(attempt + 1))
            return
        for sp in (getattr(self, "_render_dpi_combo", None),
                   getattr(self, "_delivery_onoff_combo", None),
                   getattr(self, "_urgency_combo", None),
                   getattr(self, "_cover_page_onoff_combo", None)):
            if sp is not None:
                sp.setFixedHeight(combo_h)

    def _setup_file_table(self) -> QWidget:
        """左侧：标签页选择器 + 文件列表表格。"""
        container = QWidget()
        layout = QVBoxLayout(container)
        layout.setContentsMargins(0, 0, 0, 0)
        layout.setSpacing(4)

        # ── 标签页选择器：[-] [N] [+] [状态徽标] ──
        tab_row = QHBoxLayout()
        tab_row.setContentsMargins(0, 0, 0, 0)
        tab_row.setSpacing(2)

        # 尺寸口径见文件顶部 TAB_* 常量：按钮/数字/徽标三者宽度恒定，
        # 徽标槽位**永远**是布局里的一员 ⇒ 状态出现/消失都不挪动 −/＋。
        self._tab_btn_minus = QPushButton("−")
        self._tab_btn_minus.setObjectName("tabBtnMinus")
        self._tab_btn_minus.setFixedSize(TAB_SWITCH_BTN, TAB_SWITCH_BTN)
        self._tab_btn_minus.setToolTip("上一个标签页（←）")
        self._tab_btn_minus.clicked.connect(lambda: self._switch_tab(-1))

        self._tab_label = QLabel(self._current_tab)
        self._tab_label.setObjectName("tabLabel")
        self._tab_label.setAlignment(Qt.AlignCenter)
        self._tab_label.setFixedSize(TAB_NUM_WIDTH, TAB_SWITCH_BTN)
        self._tab_label.setCursor(Qt.PointingHandCursor)
        self._tab_label.setToolTip("点击管理标签页（Ctrl+Shift+T）")
        font_tab = QFont(self.font()); font_tab.setPointSize(12); font_tab.setBold(True)
        self._tab_label.setFont(font_tab)
        # 点击标签数字 → 弹出标签页管理窗口（与 Ctrl+Shift+T 同一落点）
        self._tab_label.mousePressEvent = lambda e: self._show_tab_manager()

        self._tab_btn_plus = QPushButton("+")
        self._tab_btn_plus.setObjectName("tabBtnPlus")
        self._tab_btn_plus.setFixedSize(TAB_SWITCH_BTN, TAB_SWITCH_BTN)
        self._tab_btn_plus.setToolTip(
            "下一个标签页（→，到最右侧不新建）/ 新建标签页（Ctrl+T 或 Ctrl+N）")
        self._tab_btn_plus.clicked.connect(lambda: self._switch_tab(1))

        # 状态徽标：🔒 标签页已固定（打印完成）/ ⏸ 含双面、需人工翻纸 / 空 = 正常。
        # 放在 ＋ 按钮**之后**：加减数字是一组（−1＋），状态是这一组的旁注；
        # 徽标只占固定槽位、无状态时留空 —— 它的位置在 −/＋ 之后，无论显示什么都不会
        # 改变 −/＋ 的坐标（这也是它不放进数字标签里的原因）。
        self._tab_state_badge = QLabel("")
        self._tab_state_badge.setObjectName("tabStateBadge")
        self._tab_state_badge.setAlignment(Qt.AlignCenter)
        self._tab_state_badge.setFixedSize(TAB_BADGE_WIDTH, TAB_SWITCH_BTN)
        font_badge = QFont(self.font()); font_badge.setPointSize(12)
        self._tab_state_badge.setFont(font_badge)
        self._tab_state_badge.setToolTip("")

        self._tab_btn_cleanup_empty = QPushButton("🗑 空")
        self._tab_btn_cleanup_empty.setObjectName("tabBtnCleanupEmpty")
        self._tab_btn_cleanup_empty.setFixedHeight(TAB_SWITCH_BTN)
        self._tab_btn_cleanup_empty.setToolTip("删除所有空标签页（不含当前）")
        self._tab_btn_cleanup_empty.clicked.connect(self._on_cleanup_empty_tabs)

        tab_row.addWidget(self._tab_btn_minus)
        tab_row.addWidget(self._tab_label)
        tab_row.addWidget(self._tab_btn_plus)
        tab_row.addWidget(self._tab_state_badge)
        tab_row.addWidget(self._tab_btn_cleanup_empty)
        tab_row.addStretch()

        # ── 订单时间（2026-11 用户需求 #7）──
        # 两个**只读**标签放在 stretch 之后（不挤占 −/+/🗑 按钮），右对齐贴着标签页工具条末端；
        # 窄窗口时 _TimeVariantsLabel 自动退化：完整 → 省略秒 → 只有日期（不撑破布局）。
        # 左边显示「首次添加」（TabSettings.first_added_at：本页第一次加进文件的时刻），
        # 右边「打印发起」（started_at）。原先是「订单创建」（created_at），但它和打印发起
        # 基本同时，看不出信息量（2026-11 用户反馈）；created_at 本身仍照旧记录并上报。
        self._tab_created_label = _TimeVariantsLabel()
        self._tab_created_label.setObjectName("tabTimeLabel")
        self._tab_created_label.setToolTip(
            "本标签页第一次添加文件的时刻（固定不变，加过就一直显示这个时间）")
        self._tab_started_label = _TimeVariantsLabel()
        self._tab_started_label.setObjectName("tabTimeLabel")
        self._tab_started_label.setToolTip(
            "本标签页订单第一次真正开始打印的时刻（重打/续打不再刷新）")
        _time_font = QFont()
        _time_font.setPointSize(9)
        # 两个标签之间留 8px：时间标签右侧紧贴工具条末端，左边界靠 stretch 推过去，
        # 互相之间不留空会连成「…09:12:33打印发起：…」这样一串。
        tab_row.addSpacing(10)
        for _i, _lbl in enumerate((self._tab_created_label, self._tab_started_label)):
            _lbl.setFont(_time_font)
            _lbl.setAlignment(Qt.AlignRight | Qt.AlignVCenter)
            if _i:
                tab_row.addSpacing(8)
            tab_row.addWidget(_lbl)
        self._tab_time_labels_ready = True

        layout.addLayout(tab_row)

        # 刷新标签页显示状态
        self._refresh_tab_display()

        # ── 文件表格 (v3.1 风格) ──
        self._table = DropTableWidget()
        self._table.setColumnCount(8)
        self._table.setHorizontalHeaderLabels(["文件名", "份数", "单/双面", "页码范围", "页数", "方向", "引擎", "费用"])
        self._table.filesDropped.connect(self._on_files_dropped)
        # 内部拖动排序（Phase 1）：落点下标已在表格里换算好，这里只负责落地
        self._table.internalMove.connect(self._on_internal_move)
        self._table.setSelectionBehavior(QAbstractItemView.SelectRows)
        # 多选（2026-10）：Ctrl/Shift + 左键、以及鼠标拖框（rubber band）都能选多行；
        # 右键菜单的批量操作（移除选中 / 添加到新标签页）对**整片选区**生效。
        # Qt 原生行选择 + 拖框在 ExtendedSelection 下即可用，无需自绘选择框。
        self._table.setSelectionMode(QAbstractItemView.ExtendedSelection)
        # 关闭「拖出整行」的内部拖动：dragEnabled=True 时从行内按下拖动会被 Qt 判成
        # 内部拖动（拖出行/光标变禁止）而**不是**拖框选择 —— 手势冲突，拖框会失效。
        # 资源管理器拖进来的文件投放不受影响（DropTableWidget 自己处理 dragEnter/drop）。
        self._table.setDragEnabled(False)
        self._table.setVerticalScrollMode(QAbstractItemView.ScrollPerPixel)
        self._table.setHorizontalScrollMode(QAbstractItemView.ScrollPerPixel)
        _enable_smooth_scroll(self._table)
        self._table.setAlternatingRowColors(True)
        self._table.setEditTriggers(QAbstractItemView.NoEditTriggers)
        self._table.cellDoubleClicked.connect(self._on_table_double_click)
        # 回车打开（2026-12-11）：表格自己认键、发 openRequested（见 DropTableWidget.keyPressEvent）
        self._table.openRequested.connect(self._on_table_open_selected)
        self._table.verticalHeader().setVisible(False)

        hh = self._table.horizontalHeader()
        hh.setSectionResizeMode(self.COL_FILE, QHeaderView.Stretch)
        hh.setSectionResizeMode(self.COL_COPIES, QHeaderView.ResizeToContents)
        hh.setSectionResizeMode(self.COL_DUPLEX, QHeaderView.ResizeToContents)
        hh.setSectionResizeMode(self.COL_RANGE, QHeaderView.ResizeToContents)
        hh.setSectionResizeMode(self.COL_PAGES, QHeaderView.ResizeToContents)
        hh.setSectionResizeMode(self.COL_ORIENT, QHeaderView.ResizeToContents)
        hh.setSectionResizeMode(self.COL_ENGINE, QHeaderView.ResizeToContents)
        hh.setSectionResizeMode(self.COL_COST, QHeaderView.ResizeToContents)

        # 选中行变化 → 右侧编辑面板同步
        self._table.selectionModel().selectionChanged.connect(self._on_table_selection)
        # 顺序排查（2026-12-02）：同一个信号再挂一个**只写日志**的槽。不改
        # `_on_table_selection` 的既有行为（它同步右侧编辑面板），选中/取消/位置变化
        # 统一落到文件日志的 `[顺序]` 前缀（见 `_order_dbg_selection_event`）。
        self._table.selectionModel().selectionChanged.connect(self._order_dbg_selection_event)
        # 右键菜单
        self._table.setContextMenuPolicy(Qt.CustomContextMenu)
        self._table.customContextMenuRequested.connect(self._on_table_context_menu)

        layout.addWidget(self._table, 1)

        # ── 合计费用 ──
        total_row = QHBoxLayout()
        total_row.setContentsMargins(0, 0, 0, 0)
        # F9: 当前标签页订单号
        self._order_number_label = QLabel("📋 未分配订单号")
        self._order_number_label.setObjectName("orderNumberLabel")
        total_row.addWidget(self._order_number_label)
        # 订单归属（v24）：订单号右侧 —— 归属管理员下拉 + 管理员自行打印勾选
        self._owner_label = QLabel("归属")
        self._owner_label.setObjectName("ownerLabel")
        total_row.addWidget(self._owner_label)
        self._owner_combo = QComboBox()
        self._owner_combo.setObjectName("ownerCombo")
        # 只允许从下拉选择（名单 = 收支清算成员管理中的成员），不允许直接输入
        self._owner_combo.setEditable(False)
        self._owner_combo.setFixedWidth(110)
        self._owner_combo.setToolTip("这笔订单属于谁（从下拉选择，名单与收支清算成员管理一致）")
        self._owner_combo.currentTextChanged.connect(self._on_owner_changed)
        # 无成员时下拉只有「(无成员)」一项：用户点击该项（含再次点击当前项）→ 弹添加成员引导
        self._owner_combo.activated.connect(self._on_owner_activated)
        # 弹出下拉时同步收支清算成员名单（与「收支清算 → 成员管理」保持一致）
        self._owner_combo_refresh_filter = _OwnerComboRefreshFilter(self._refresh_owner_names_from_cloud)
        self._owner_combo.view().viewport().installEventFilter(self._owner_combo_refresh_filter)
        total_row.addWidget(self._owner_combo)
        self._admin_print_check = ThemedCheckBox("管理员自行打印", theme_manager=self._theme_manager)
        self._admin_print_check.setObjectName("adminPrintCheck")
        self._admin_print_check.setToolTip("勾选 = 这是管理员自己打印的订单，而不是顾客的订单")
        self._admin_print_check.toggled.connect(self._on_admin_print_toggled)
        total_row.addWidget(self._admin_print_check)
        total_row.addStretch()
        # 耗纸 / 预估打印时间（2026-11-28 用户要求）：贴在「合计」左侧 —— 下单前一眼看到
        # 这一单要出多少张纸、本机大概打多久。没有文件时整块隐藏（不占位）。
        self._print_estimate_label = QLabel("")
        self._print_estimate_label.setObjectName("printEstimateLabel")
        self._print_estimate_label.setAlignment(Qt.AlignRight | Qt.AlignVCenter)
        total_row.addWidget(self._print_estimate_label)
        total_row.addSpacing(10)
        self._total_label = QLabel("合计：¥0.00")
        self._total_label.setObjectName("totalCostLabel")
        self._total_label.setAlignment(Qt.AlignRight | Qt.AlignVCenter)
        total_row.addWidget(self._total_label)
        self._copy_total_btn = QPushButton("📋 复制")
        self._copy_total_btn.setFixedWidth(100)
        self._copy_total_btn.clicked.connect(self._on_copy_total)
        self._copy_total_timer = QTimer(self)
        self._copy_total_timer.setSingleShot(True)
        self._copy_total_timer.timeout.connect(self._reset_copy_button)
        total_row.addWidget(self._copy_total_btn)
        self._convert_workers: list[ConvertWorker] = []
        # 转换单飞（2026-12-01）：(标签页, 文件路径) → 正在跑的那个 ConvertWorker。
        # 同一文件同时只允许一个转换线程，在飞时后来的请求只记一次 respin
        # （`_convert_respin`），等这一轮收尾再按最新参数跑一次。
        self._convert_inflight: dict[tuple, ConvertWorker] = {}
        self._convert_respin: dict[tuple, int] = {}
        # 「版式已改、打印前要先重导」时被拦下的那次打印请求（导完自动续上，见
        # `_apply_render_dirty_gate` / `_maybe_resume_pending_start`）。
        self._pending_start_after_reconvert: dict | None = None
        # 每个 file_path 的自动重试次数（2026-11，见 _schedule_convert_retry）
        self._convert_retries: dict[str, int] = {}
        self._copy_detail_btn = QPushButton("📋 复制计费明细")
        self._copy_detail_btn.setVisible(False)
        self._copy_detail_btn.clicked.connect(self._on_copy_detail)
        total_row.addWidget(self._copy_detail_btn)
        self._detail_toggle_btn = QPushButton("⏷")
        self._detail_toggle_btn.setObjectName("detailToggleBtn")
        self._detail_toggle_btn.setCheckable(True)
        self._detail_toggle_btn.setToolTip("展开计费明细")
        self._detail_toggle_btn.toggled.connect(self._on_toggle_detail)
        total_row.addWidget(self._detail_toggle_btn)
        layout.addLayout(total_row)

        # ── 添加文件按钮 ──
        btn_add = QPushButton("📂 添加文件")
        btn_add.clicked.connect(self._on_add_files)
        layout.addWidget(btn_add)

        return container

    # ──────── 标签页切换 ────────

    def _new_tab(self) -> str:
        """新建一个空标签页并切换过去（「＋」按钮、标签页管理窗、Ctrl+T/Ctrl+N 共用）。

        取号走 `_next_tab_key()`（唯一取号入口），避免与已有标签页撞号。
        副作用与「在最后一页点 ＋」完全一致：取消撤回状态、落盘、重建表格、刷新页签。"""
        self._cancel_undo_if_active()
        new_key = self._next_tab_key()
        self._config.tabs[new_key] = self._make_new_tab()
        self._current_tab = new_key
        self._config.active_tab = new_key
        self._save_config()
        self._rebuild_table()
        self._refresh_tab_display()
        self._sync_edit_enabled(False)
        self._log(f"📑 新建标签页 {new_key}")
        return new_key

    def _switch_tab(self, delta: int, create_at_end: bool = True):
        """切换标签页。delta: -1 上一页, +1 下一页。

        `create_at_end`（默认 True = 「＋」按钮的口径）：已在最后一页再往后 ⇒ 新建标签页。
        ←/→ 快捷键传 False ⇒ 到最后一页就停住，**不**新建（方向键是连按的键）。
        """
        tab_keys = self._sorted_tab_keys(self._config.tabs)
        if not tab_keys:
            self._config.tabs = {"1": self._make_new_tab()}
            tab_keys = ["1"]

        try:
            idx = tab_keys.index(self._current_tab)
        except ValueError:
            idx = 0

        # 切换标签页时取消撤回状态（备份属于旧标签页）
        self._cancel_undo_if_active()

        new_idx = idx + delta
        if new_idx < 0:
            return

        if new_idx >= len(tab_keys):
            # 在最后一页点 + → 新建标签；←/→ 传 create_at_end=False ⇒ 停住不动
            if create_at_end:
                self._new_tab()
            return

        self._current_tab = tab_keys[new_idx]
        self._config.active_tab = self._current_tab
        self._save_config()
        self._rebuild_table()
        self._refresh_tab_display()
        self._sync_edit_enabled(False)

        # F3: 向左切换后，删除序号更大的空标签页
        if delta < 0:
            self._cleanup_empty_tabs(after_key=self._current_tab)

    def _goto_tab(self, key: str, bring_to_front: bool = True) -> bool:
        """切到**指定**标签页（退出确认框「去到这个标签页」的落点）。

        `_switch_tab()` 只认 ±1，这里要按 key 直达；key 不在配置里（刚好被清理/重编号）
        就返回 False，调用方不必再管。

        `bring_to_front`（2026-11-18 用户要求）：程序主动把操作员切到某一页，就是要他
        看这一页 —— 默认置前，最小化 / 收在托盘 / 被别的程序盖住都叫得回来（走
        `_bring_main_window_to_front()`）。助手批量操作（agent_ops）显式传 False，
        免得它在后台连切几次把焦点从用户手上抢走。
        """
        key = str(key or "")
        if key not in self._config.tabs:
            return False
        if bring_to_front:
            # 即使目标就是当前页也要置前：调用方的意图是"让人看见这一页"
            self._bring_main_window_to_front()
        if key == self._current_tab:
            return True
        self._cancel_undo_if_active()      # 撤回备份属于旧标签页（与 _switch_tab 同口径）
        self._current_tab = key
        self._config.active_tab = key
        self._save_config()
        self._rebuild_table()
        self._refresh_tab_display()
        self._sync_edit_enabled(False)
        return True

    def _has_empty_tabs_except_current(self) -> bool:
        """检查是否存在非当前标签页的空标签页。"""
        for key, tab in self._config.tabs.items():
            if key != self._current_tab and len(tab.jobs) == 0:
                return True
        return False

    def _renumber_tabs(self):
        """删除标签页后重新从 1 开始编号。更新 _current_tab 指向同一标签的新 key。"""
        old_current = self._current_tab
        old_tabs = self._config.tabs
        sorted_keys = self._sorted_tab_keys(old_tabs)
        new_tabs = {}
        new_current = "1"
        new_idx = 1
        key_map = {}
        for old_key in sorted_keys:
            new_key = str(new_idx)
            key_map[old_key] = new_key
            new_tabs[new_key] = old_tabs[old_key]
            if old_key == old_current:
                new_current = new_key
            new_idx += 1
        self._config.tabs = new_tabs
        self._current_tab = new_current
        self._config.active_tab = new_current
        # 预约单状态机中的 tab_key 同步重映射（key 已重新编号）
        for st in self._scheduled_orders.values():
            old_key = st.get("tab_key")
            if old_key and old_key in key_map:
                st["tab_key"] = key_map[old_key]
        # P1（审计 2026-12）：自动打印重试队列的 tab_key 也必须同步重映射。
        # 原实现漏了这一处 —— 队列里残留旧 key，标签页删除/重编号后旧 key 可能
        # 恰好对上**另一个**标签页，补打时会把别的订单的文件打出来（计费错误）。
        self._remap_auto_print_retry(key_map)
        # 2026-11-10 现场（HN20261109-0008 / -0009）：纸叠清单里也记着 tab_key，
        # 标签页删除/重编号后旧 key 一个都对不上 ⇒ 第 2 趟打完仍判「没打印完」。
        self._remap_stack_tab_keys(key_map)

    def _remap_stack_tab_keys(self, key_map: dict) -> int:
        """标签页重编号后同步「纸叠清单 + 攒批排队 + 进行中上下文」里的 tab_key。

        纸已经在出纸槽里的时候，标签页被删/被重编号是常态（清空一页、删一页，编号从 1 重排）。
        纸叠清单里的 `tab_key` 是收尾时找回 `PrintJob` 的第一把钥匙：钥匙对不上，
        整叠第 2 趟明明打完了，也会因为 `sent` 没被置真而判成「未打印完成」，
        退出时还会把这叠纸按「放弃打印」上报（2026-11-09 晚现场就是这么丢的账）。

        映射不到的（那一页真的被删了）置空 —— 收尾会退到按文件路径/显示名兜底，
        **绝不保留旧 key 去撞重新编号后的另一页**（否则会把别人的单标成完成）。
        """
        changed = 0
        for entry in (getattr(self._stack, "entries", None) or []):
            old_key = str(getattr(entry, "tab_key", "") or "")
            if not old_key:
                continue
            new_key = key_map.get(old_key, "")
            if new_key != old_key:
                entry.tab_key = new_key
                changed += 1
        for item in list(getattr(self, "_stack_wait", None) or []) + \
                list(getattr(self, "_stack_entry_wait", None) or []):
            old_key = str(item.get("tab_key") or "")
            if old_key and old_key in key_map:
                item["tab_key"] = key_map[old_key]
        ctx = getattr(self, "_stack_pending_ctx", None) or {}
        if ctx:
            old_key = str(ctx.get("tab_key") or "")
            if old_key and old_key in key_map:
                ctx["tab_key"] = key_map[old_key]
        cur_tab = str(getattr(self, "_printing_tab_key", "") or "")
        if cur_tab and cur_tab in key_map:
            self._printing_tab_key = key_map[cur_tab]
        if changed:
            try:
                bdir = self._stack_batch_dir()
                if bdir and os.path.isdir(bdir):
                    duplex_stack.save_manifest(bdir, self._stack)
            except Exception as e:
                self._log(f"⚠ 纸叠清单重编号后写盘失败（{type(e).__name__}: {e}）"
                          f" —— 崩溃续打可能读不到新的归属页")
            self._log(f"🔧 标签页重编号：已同步纸叠清单里 {changed} 单的归属页")
        return changed

    def _remap_auto_print_retry(self, key_map: dict) -> None:
        """标签页重编号后同步重映射 `_auto_print_retry` 队列中的 tab_key。

        映射不到的（标签页已被删除）置空，补打时按 order_id 反查标签页兜底，
        **绝不保留旧 key 去撞别的标签页**。
        """
        for item in self._auto_print_retry:
            old_key = item.get("tab_key")
            if not old_key:
                continue
            item["tab_key"] = key_map.get(old_key, "")

    def _drop_auto_print_retry_for_tab(self, tab_key: str) -> None:
        """标签页被删除/清空 → 丢弃指向它的补打队列项（防按旧 key 打到别的订单）。"""
        if not tab_key:
            return
        before = len(self._auto_print_retry)
        self._auto_print_retry[:] = [
            it for it in self._auto_print_retry if it.get("tab_key") != tab_key
        ]
        dropped = before - len(self._auto_print_retry)
        if dropped:
            self._log(f"🗑 已丢弃 {dropped} 条指向已删除标签页 {tab_key} 的补打队列项")

    def _find_tab_key_by_order_id(self, order_id: int) -> str:
        """按订单号反查当前标签页 key（标签页重编号/删除后定位补打目标用）。"""
        if not order_id:
            return ""
        for key, tab in self._config.tabs.items():
            for job in (tab.jobs or []):
                if getattr(job, "order_id", 0) == order_id:
                    return key
        return ""

    def _cleanup_empty_tabs(self, after_key: str | None = None):
        """删除空标签页。after_key 不为 None 时仅删除 key > after_key 的标签页。"""
        removed = []
        for key in self._sorted_tab_keys(self._config.tabs):
            if key == self._current_tab:
                continue
            if after_key is not None and self._safe_int_key(key) <= self._safe_int_key(after_key):
                continue
            tab = self._config.tabs.get(key)
            if tab and len(tab.jobs) == 0:
                removed.append(key)
        for key in removed:
            del self._config.tabs[key]
            self._log(f"🗑 已删除空标签页 {key}")
            # 预约单指向该标签页 → 联动清理状态机（防到点打印空标签页）
            self._cleanup_scheduled_orders_for_tab(key, reason="标签页已删除")
            self._drop_auto_print_retry_for_tab(key)
        if removed:
            self._renumber_tabs()
            self._save_config()
            self._refresh_tab_display()

    def _abandon_tab_jobs(self, tab_entry, skip=()) -> list:
        """通知后端放弃该标签页中**未打印**的云端任务/本地预留订单，返回其全部 jobs。

        归属/自打标记随放弃请求一起上报：否则后端只能按缺省值补记，会把「接单打印」
        的订单误盖章成「自打」（类型列与收益分类都按此字段）。金额传**整单合计**
        （不是本文件的价）：后端只认第一次命中的那笔，逐文件上报会让订单额变成
        第一个文件的价。
        """
        jobs = list(getattr(tab_entry, "jobs", None) or [])
        if not jobs or not self._cloud_client:
            return jobs
        # skip：这些 job **不**放弃（攒批纸叠里"只打了第 1 趟"的任务 —— 与 closeEvent 同一条口径，
        # 放弃了第 2 趟就再也报不成功）。按对象身份匹配，同一订单在别的标签页的副本不受影响。
        skip_ids = {id(j) for j in (skip or ())}
        for job in jobs:
            if id(job) in skip_ids:
                continue
            if getattr(job, 'sent', False):
                continue
            if self._abandon_cloud_job(job):
                continue
            if job.order_number and "-L" not in job.order_number:
                self._cloud_client.abandon_reserved_order(
                    job.order_number, self._tab_total_price(tab_entry),
                    owner_name=(tab_entry.owner_name or ""),
                    is_admin_print=bool(tab_entry.is_admin_print))
        return jobs

    def _remove_tabs(self, keys, reason: str = "删除标签页", skip_jobs=()) -> list:
        """删除一批标签页（**一次**重编号，避免逐个删除导致 key 漂移），
        并做全部联动清理：后端放弃通知 / 预约单状态机 / 补打队列 / 孤儿 PDF 缓存。
        返回**实际删除**的 key 列表（按输入顺序）。

        🔴-B2：原「标签页管理」对话框里的三个删除入口只做了
        `del self._config.tabs[key]` + `_renumber_tabs()`，漏了 `_scheduled_orders`
        与 `_auto_print_retry` 的联动清理。被删标签页的 key 不在重编号的 key_map 里
        ⇒ 预约单 `st["tab_key"]` 保留旧值，而重编号后该数字 key 已被**另一个**标签页
        接管 ⇒ 到点会把那个订单的文件打出来，并把归属/计费挂到别人的标签页快照上
        （白费纸 + 账目串单）。

        联动清理必须在 `_renumber_tabs()` **之前**（否则旧 key 已被新标签页占用）。
        UI 刷新由调用方负责。
        """
        removed_keys = []
        all_jobs = []
        for key in list(keys):
            tab_entry = self._config.tabs.get(key)
            if tab_entry is None:
                continue
            all_jobs.extend(self._abandon_tab_jobs(tab_entry, skip=skip_jobs))
            del self._config.tabs[key]
            removed_keys.append(key)
        if not removed_keys:
            return []
        for key in removed_keys:
            self._cleanup_scheduled_orders_for_tab(key, reason="标签页已删除")
            self._drop_auto_print_retry_for_tab(key)
            self._forget_edit_history(key)   # 撤销历史不跟着已删的标签页走
        self._cleanup_orphan_pdf_cache(all_jobs)
        self._renumber_tabs()
        self._save_config()
        self._log(f"🗑 已删除标签页 {'、'.join(removed_keys)}（{reason}）")
        return removed_keys

    def _clear_all_tabs(self, reason: str = "清空全部标签页") -> None:
        """清空全部标签页并重置为单个空标签页（含预约单/补打队列联动清理）。

        同 `_remove_tabs`：原实现只重置了 `_config.tabs`，`_scheduled_orders` /
        `_auto_print_retry` 里残留的旧 key 会被重置后的「1」号标签页接管 ⇒ 到点
        自动打印时打到**另一个**订单。必须先清掉全部旧 key 的联动项再重置。
        """
        self._remove_tabs(list(self._config.tabs.keys()), reason=reason)
        self._config.tabs = {"1": self._make_new_tab()}
        self._current_tab = "1"
        self._config.active_tab = "1"
        self._save_config()

    # ──────── 关闭当前标签页（Ctrl+W，2026-10-27）────────
    # 口径（用户拍板）：① 全部已打印完成 → 静默关闭（与退出时"全部完成即自动清理"同一条）；
    # ② 还有未打印的文件 → 先确认，写明有几个文件没打印；③ 只剩一个标签页 → 不删页，
    # 只清空它的文件（"至少保留一个标签页"仍成立）；④ 本页的文件正在打印 → 硬拦。

    def _tab_jobs_in_flight(self, key: str) -> list:
        """该标签页里正被在跑的打印线程持有的任务（Ctrl+W 的硬拦判据）。

        按 **job 对象身份** 比对，不用 task_id：同一订单可能被复制进别的标签页，
        按 task_id 比会连带拦掉别的页。整叠第 2 趟打的是开打前就并好的批次 PDF、
        不再引用标签页里的 job（归属/管理员标记在开打前已定格）⇒ 不受删页影响，
        所以这里只判 self._worker（普通批次与攒批单的第 1 趟都由它持有 job 对象）。
        """
        worker = getattr(self, "_worker", None)
        if worker is None:
            return []
        try:
            if not worker.isRunning():
                return []
        except Exception:
            return []
        held = {id(j) for j in (getattr(worker, "_jobs", None) or [])}
        if not held:
            return []
        return [j for j in self._tab_jobs(key) if id(j) in held]

    def _drop_parked_requests_for_tab(self, key: str, jobs: list) -> int:
        """摘掉**已受理但被纸叠挡在队里**、属于该标签页的打印请求，返回摘掉的文件数。

        _stack_entry_wait 的放行处会自己按标签页现存 job 过滤（_drain_stack_entry_queue），
        但 _stack_wait 不会 —— 不摘掉，关页后纸叠一打完它照样把这一单印出来，
        与刚才"放弃打印"的确认自相矛盾（白费纸）。
        """
        ids = {id(j) for j in (jobs or [])}
        if not ids:
            return 0
        dropped = 0
        for queue in (getattr(self, "_stack_wait", None),
                      getattr(self, "_stack_entry_wait", None)):
            if not queue:
                continue
            for req in list(queue):
                before = len(req.get("jobs") or [])
                if req.get("tab_key") == key:
                    queue.remove(req)
                    dropped += before
                    continue
                kept = [j for j in (req.get("jobs") or []) if id(j) not in ids]
                if len(kept) != before:
                    dropped += before - len(kept)
                    if kept:
                        req["jobs"] = kept
                    else:
                        queue.remove(req)
        return dropped

    def _close_current_tab(self):
        """关闭当前标签页（Ctrl+W 的落点）。四条口径见本节开头。"""
        key = self._current_tab
        tab = self._config.tabs.get(key)
        if tab is None:
            return

        in_flight = self._tab_jobs_in_flight(key)
        if in_flight:
            self._log(f"🛑 Ctrl+W 被拒：标签页 {key} 有 {len(in_flight)} 个文件正在打印")
            QMessageBox.warning(
                self, "正在打印",
                f"标签页 {key} 里还有 {len(in_flight)} 个文件正在打印。\n\n"
                "打完再关 —— 打印过程中删除标签页会立刻向后端报「放弃」，"
                "而纸已经/正在出纸槽里，账与纸会对不上。",
            )
            return

        only_one = len(self._config.tabs) <= 1
        jobs = list(tab.jobs or [])
        if only_one and not jobs:
            self._log(f"⌨ Ctrl+W：只剩一个空标签页 {key}，无需关闭")
            return

        # 攒批纸叠里"只打了第 1 趟"的任务：删页**不放弃**它们的订单（与 closeEvent 同一条
        # 理由 —— 那不是"没打"而是"打了一半"，放弃了第 2 趟就再也报不成功）。
        stack_task_ids = {int(t.get("task_id") or 0)
                          for e in (getattr(self._stack, "entries", None) or [])
                          for t in (e.tasks or [])}
        stack_task_ids.discard(0)
        keep_jobs = [j for j in jobs if not getattr(j, "sent", False)
                     and int(getattr(j, "task_id", 0) or 0) in stack_task_ids]

        unsent = [j for j in jobs if not getattr(j, "sent", False)]
        if unsent:
            todo = "清空这个标签页的文件" if only_one else "删除这个标签页"
            msg = (f"标签页 {key} 里有 {len(unsent)} 个文件还没打印完"
                   f"（整个标签页共 {len(jobs)} 个文件）。\n\n")
            if keep_jobs:
                msg += (f"其中 {len(keep_jobs)} 个已经在出纸槽的攒批纸叠里（只打了第 1 趟）："
                        f"删页不会放弃它们的订单，打完第 2 趟照常回报成功。\n\n")
            msg += (f"「是」= 放弃这些未打印的任务并{todo}（删了无法恢复）\n"
                    f"「否」= 不删，返回继续")
            reply = QMessageBox.question(self, "放弃打印？", msg,
                                         QMessageBox.Yes | QMessageBox.No, QMessageBox.No)
            if reply != QMessageBox.Yes:
                self._log(f"↩ 已取消关闭标签页 {key}")
                return

        self._cancel_undo_if_active()

        if only_one:
            # 只剩这一个标签页：不删页，只清空它的文件
            self._cancel_all_convert_workers()
            abandoned = self._abandon_tab_jobs(tab, skip=keep_jobs)
            tab.jobs = []
            tab.frozen = False
            # Ctrl+W 清空这一页 = 这条线到此为止（确认框里也写了「删了无法恢复」）
            # ⇒ 撤销历史一并丢掉，别让 Ctrl+Z 把刚放弃的任务又静悄悄塞回来。
            self._forget_edit_history(key)
            # 文件已清空 ⇒ 这张订单到此为止：创建/发起时间一起作废，下一单重新计时
            self._reset_tab_order_times(key)
            self._cleanup_scheduled_orders_for_tab(key, reason="标签页已清空")
            self._drop_auto_print_retry_for_tab(key)
            self._cleanup_orphan_pdf_cache(abandoned)
            self._save_config()
            self._rebuild_table()
            self._refresh_tab_display()
            self._sync_edit_enabled(False)
            self._sweep_staged_files("清空标签页")
            self._log(f"⌨ Ctrl+W：只剩一个标签页，已清空其文件（标签页 {key} 保留）")
            return

        # 先切到相邻标签页（右侧优先，没有就左侧）再删：_renumber_tabs 顺着 _current_tab
        # 重映射 key，删完再切会落到 1 号页而不是邻居。
        keys = self._sorted_tab_keys(self._config.tabs)
        try:
            idx = keys.index(key)
        except ValueError:
            idx = 0
        neighbor = keys[idx + 1] if idx + 1 < len(keys) else (keys[idx - 1] if idx > 0 else "")
        if neighbor:
            self._current_tab = neighbor
            self._config.active_tab = neighbor
        dropped = self._drop_parked_requests_for_tab(key, jobs)
        if dropped:
            self._log(f"⏸ 已摘掉 {dropped} 个排队等放行的文件（标签页 {key} 已关闭）")
        if not self._remove_tabs([key], reason="Ctrl+W 关闭标签页", skip_jobs=keep_jobs):
            return
        self._rebuild_table()
        self._refresh_tab_display()
        self._sync_edit_enabled(False)
        self._sweep_staged_files("关闭标签页")
        if dropped:
            self._sync_stack_button()
            self._refresh_stack_dialog()

    def _scheduled_tab_still_owns(self, order_id: int, tab_key: str) -> bool:
        """预约单的 `tab_key` 是否仍指向**该订单自己的**标签页。

        🔴-B2 兜底：标签页重编号后，数字 key 可能被另一个标签页接管
        （`st["tab_key"]` 残留旧值），此时按 tab_key 直接取 jobs 会把**别的订单**
        的文件打印出来。消费前必须校验归属。
        """
        if not tab_key:
            return False
        tab = self._config.tabs.get(tab_key)
        if tab is None:
            return False
        for job in (tab.jobs or []):
            if getattr(job, "order_id", 0) == order_id:
                return True
        return False

    def _on_cleanup_empty_tabs(self):
        """F4: 点击"删除空标签页"按钮。"""
        if not self._has_empty_tabs_except_current():
            return
        self._cleanup_empty_tabs()

    def _update_duplex_label(self):
        """按当前打印机档案标注双面选项：不支持自动双面时写明「手动翻纸」。

        只在**人工确认过**（档案 auto_duplex=False + manual_duplex=True）时才改文案 —— 能力
        未确认的机器保持原样，避免凭空吓唬用户（未确认时走驱动双面，与旧版行为一致）。

        提示行还要看**当前选区能不能双面**（`_duplex_usable`，由 _on_table_selection 记下）：
        选中图片/单页文件时双面控件整体灰掉、物理上也不会双面，此时提示跟着收起 ——
        否则面板会一边灰着「单面」一边写着「分两趟打印」。

        同理，面板上**已经选着「单面打印」**时也收起（2026-10-23 用户截图反馈：单面打印下面
        还挂着「分两趟打印 · 中途需翻纸」，与旁边灰掉的「双面模式」一样自相矛盾）。这句话讲的
        是「双面要分两趟」，只有真选了双面才有意义；选了双面它立刻出现，不需要常驻。
        """
        if not hasattr(self, '_edit_duplex'):
            return
        try:
            prof = self._printer_profile()
        except Exception:
            return
        manual = (prof.auto_duplex is False and prof.manual_duplex)
        want = "双面（手动翻纸）" if manual else "双面打印"
        if self._edit_duplex.itemText(0) != want:
            self._edit_duplex.setItemText(0, want)
        if hasattr(self, '_edit_duplex_hint'):
            show = bool(manual and getattr(self, '_duplex_usable', True)
                        and self._edit_duplex.currentIndex() == 0)   # 索引 0 = 双面
            if show:
                # 文案必须**极短**（默认窗口下编辑面板视口只有 ~178px，见 task-7 复核：
                # 之前那句 27 字在里面恒为 3 行，是面板里视觉最重的一块）；正上方下拉已经
                # 写着「双面（手动翻纸）」，这里只补它没说的两件事：分两趟、中途要翻纸。
                # 完整三步说明放 tooltip（不占版面，鼠标停上去就有）。
                self._edit_duplex_hint.setText("分两趟打印 · 中途需翻纸")
                self._edit_duplex.setToolTip(
                    "本机无自动双面器（能力已人工确认）：双面由程序自己分两趟打印（全程单面）。\n"
                    "第 1 趟出纸后弹窗提示你把纸叠原样搬回纸盘、点「继续打第 2 趟」；\n"
                    "第 2 趟内容会自动做 180° 补偿，成品叠最上面是第 1 页。")
            else:
                self._edit_duplex_hint.setText("")
                self._edit_duplex.setToolTip("")
            self._edit_duplex_hint.setVisible(show)

    def _tab_queued_reason(self, tab_key: str) -> str:
        """该标签页在攒批排队里的等待原因（"" = 没排队）。

        两个队列都要看：`_stack_entry_wait`（等上一单第 1 趟出纸/托盘）与 `_stack_wait`
        （等纸叠打完第 2 趟）。**排队不是冻结**：这一单还没取号/上报，文件仍可增删，
        所以界面只做「已排队」显示，不锁标签页（见 `_queue_stack_entry` 的重复点更新）。
        """
        key = tab_key or ""
        # 打印列表（2026-11-23）：本页那一批已排进队列、等前面的批次打完
        _qpos = self._queue_index_of_tab(key) if key else 0
        if _qpos:
            _left = _qpos - 1
            return (f"打印列表第 {_qpos} 位" +
                    (f"（前面还有 {_left} 个批次）" if _left else "（下一个就是它）"))
        for req in (getattr(self, "_stack_entry_wait", None) or []):
            if (req.get("tab_key") or "") == key:
                return str(req.get("reason") or "等待上一单打完")
        for req in (getattr(self, "_stack_wait", None) or []):
            if (req.get("tab_key") or "") == key:
                return str(req.get("reason") or "等待纸叠打完第 2 趟")
        return ""

    def _set_tab_state_badge(self, is_frozen: bool, needs_flip: bool,
                             queued: bool = False) -> None:
        """（主线程）刷新标签页状态徽标（两处）：

          · 标签页选择器徽标 `_tab_state_badge`：空 = 正常 / 🔒 / ⏳ 排队 / ⏸
          · 附加服务行徽标 `_tab_scope_badge`：📑 正常 / 🔒 / ⏳ / ⏸（它是这一行的图标位，
            正常态也占位显示 📑，与旧外观一致）

        **只改文字与提示，绝不改宽度、不 setVisible(False)** —— 两个徽标都是固定槽位，
        状态切换不能改变 −/＋ 按钮或同行下拉框的位置（原因见文件顶部 TAB_* 常量）。
        构造阶段控件可能尚未创建 → 各自静默跳过。
        """
        if is_frozen:
            icon, tip = "🔒", TAB_FROZEN_HINT
        elif queued:
            icon, tip = "⏳", TAB_QUEUED_HINT
        elif needs_flip:
            icon, tip = "⏸", TAB_FLIP_HINT
        else:
            icon, tip = "", ""

        badge = getattr(self, "_tab_state_badge", None)
        if badge is not None:
            badge.setText(icon)
            badge.setToolTip(tip)

        scope_badge = getattr(self, "_tab_scope_badge", None)
        if scope_badge is not None:
            scope_badge.setText(icon or "📑")   # 正常态用 📑 占位，槽位不留空
            scope_badge.setToolTip(tip)

    def _refresh_tab_display(self):
        """刷新标签页数字显示和按钮状态。"""
        tab = self._config.tabs.get(self._current_tab)
        is_frozen = tab.frozen if tab else False
        needs_flip = bool(getattr(tab, "manual_duplex_pending", False)) if tab else False
        # 排队中（等上一单出纸 / 等纸叠第 2 趟）：这一单还没取号、没上报，**不是冻结**，
        # 但必须让人看见「已受理」—— 旧行为是点完按钮后界面毫无变化，被读成"点了没反应"
        # （2026-11-12 现场反馈）。显示态由队列实时推导，不落盘。
        queued_reason = "" if is_frozen else self._tab_queued_reason(self._current_tab)

        # 数字标签**只放数字**，宽度在 _setup_file_table 里定死；状态走独立徽标。
        # 旧写法 `🔒{n}` + setFixedWidth(52/44/36) 会让 ＋ 按钮随状态左右挪，已废弃。
        self._tab_label.setText(self._current_tab)
        self._set_tab_state_badge(is_frozen, needs_flip, bool(queued_reason))

        if hasattr(self, '_tab_scope_label') and self._tab_scope_label:
            # 可见文字**只有「标签页 N」**（宽度固定）：状态走左侧徽标，
            # ⏸/🔒 的说明走 tooltip —— 不再拼进文字里推走同行的下拉框。
            self._tab_scope_label.setText(f"标签页 {self._current_tab}")
            self._tab_scope_label.setToolTip(
                TAB_QUEUED_HINT if queued_reason
                else (TAB_FLIP_HINT if (needs_flip and not is_frozen) else ""))

        tab_keys = self._sorted_tab_keys(self._config.tabs)
        try:
            idx = tab_keys.index(self._current_tab)
        except ValueError:
            idx = 0

        # 更新按钮启用状态
        self._tab_btn_minus.setEnabled(idx > 0)
        # F4: 存在空标签页（不含当前）时启用按钮
        if hasattr(self, '_tab_btn_cleanup_empty') and self._tab_btn_cleanup_empty:
            self._tab_btn_cleanup_empty.setEnabled(self._has_empty_tabs_except_current())

        # 冻结时禁用打印和清空按钮（_setup_file_table 阶段按钮尚未创建）
        # ⏸ 唯一例外：预约单因「手动双面需人工翻纸」挂起时，程序自己叫用户点「开始打印」，
        # 就不能再把按钮灰掉（2026-11-10 HN20261110-0005 死路）。
        _hold_start = bool(is_frozen and self._tab_manual_hold_startable(tab))
        if hasattr(self, '_btn_start'):
            if queued_reason:
                # 排队可见态：按钮**保持可点**。同一页再点一次 = 按当前文件清单更新排队内容
                # （`_queue_stack_entry` 的去重分支）；灰掉的话这一单就只能删文件重来。
                self._btn_start.setEnabled(True)
                self._btn_start.setText("⏳ 已排队")
                self._btn_start.setToolTip(
                    f"本页已排队：{queued_reason}\n"
                    "打完会自动开始，不用重复点；排队期间改过文件，就再点一次这里按新清单"
                    "更新排队内容（快捷键 Ctrl+Enter）")
            else:
                self._btn_start.setEnabled(not is_frozen or _hold_start)
                self._btn_start.setText("▶ 开始打印")
                self._btn_start.setToolTip(
                    "这一页是预约单挂起等人工翻纸：点这里开始打第 1 趟（打完会提示翻纸）"
                    if _hold_start else "开始打印当前标签页（快捷键 Ctrl+Enter）")
        if hasattr(self, '_btn_clear'):
            self._btn_clear.setEnabled(not is_frozen)

        # 同步当前标签页的附加服务设置到 UI 控件
        self._sync_tab_settings_to_ui(tab)

        if hasattr(self, '_order_number_label') and self._order_number_label:
            tb_jobs = tab.jobs if tab else []
            order_num = ""
            for j in tb_jobs:
                if j.order_number:
                    order_num = j.order_number
                    break
            self._order_number_label.setText(f"📋 {order_num}" if order_num else "📋 未分配订单号")

        # 备注框：随标签页刷新加载订单备注（首个非空）；冻结时锁定编辑
        self._load_remark_editor(tab)

        # 首次添加 / 打印发起时间（#7）：只读展示，数据源是 TabSettings 的持久化字段
        self._refresh_tab_time_labels(tab)

        # 打印机能力标注（双面是否=手动翻纸）随标签页/打印机变化同步
        self._update_duplex_label()

        # 冻结/排队/在飞都会变化 ⇒ 拖动排序的可用态跟着这一处一起刷（单一落点）
        self._sync_reorder_enabled()

    def _refresh_tab_time_labels(self, tab=None) -> None:
        """刷新标签页工具条右侧的「首次添加 / 打印发起」两个只读标签。

        ⚠ 处于 _setup_file_table 可见之前的一次 _refresh_tab_display 调用里，标签还没建好
        （它们建在 _setup_file_table 尾部、紧接着就是 refresh）—— 用 hasattr 挡一下，
        否则启动即 AttributeError（PySide6 6.11 在 __init__ 里抛会直接崩，没有 traceback）。
        """
        if not getattr(self, "_tab_time_labels_ready", False):
            return
        try:
            if tab is None:
                tab = self._config.tabs.get(self._current_tab)
            first = str(getattr(tab, "first_added_at", "") or "") if tab else ""
            started = str(getattr(tab, "started_at", "") or "") if tab else ""
            self._tab_created_label.set_variants(_order_time_variants("首次添加：", first))
            self._tab_started_label.set_variants(_order_time_variants("打印发起：", started))
            self._tab_created_label.setToolTip(
                "首次添加：" + (first or " — ") +
                "\n本标签页第一次添加文件的时刻。一经写入不可变：后面再拖文件、"
                "重打、换号补报都不会改写它；清空列表（文件删光）后清零，下一单重新计时。")
            self._tab_started_label.setToolTip(
                "打印发起：" + (started or " — ") +
                "\n本标签页订单第一次真正开始打印的时刻（重打/续打不再刷新）。")
        except Exception as e:                     # 槽内异常会崩进程，宁可不刷也不能抛
            logger.debug(f"刷新订单时间标签失败: {e}")

    def _get_current_jobs(self) -> list[PrintJob]:
        """返回当前标签页的任务列表。"""
        tab = self._config.tabs.get(self._current_tab)
        return tab.jobs if tab else []

    def _tab_jobs(self, key: str = "") -> list[PrintJob]:
        """返回指定标签页的任务列表（key 空 = 当前前台标签页）。
        2026-12：无障碍后台打印时，转换/打印回调按目标标签页定位，不再依赖前台切换。"""
        tab = self._config.tabs.get(key or self._current_tab)
        return tab.jobs if tab else []

    def _is_current_tab_frozen(self) -> bool:
        """检查当前标签页是否已固定（打印后锁定，不可编辑）。"""
        tab = self._config.tabs.get(self._current_tab)
        return tab.frozen if tab else False

    def _tab_manual_hold_startable(self, tab) -> bool:
        """⏸ 挂起等人工翻纸的标签页虽然已锁定（🔒），也必须允许人工点「开始打印」。

        为什么必须留这道口子（2026-11-10 现场 HN20261110-0005）：预约单到点会在
        `_lock_scheduled_tab()` 里先把标签页冻住，紧接着 `_hold_for_manual_duplex()`
        又把它挂起、并在日志里写「请人工点「开始打印」」—— 而 `_on_start_print()` 开头
        就是「已固定 ⇒ 不能重复打印」，按钮也是灰的。程序让人去做一件它自己会拒绝的事，
        这一单只能靠「复制文件到新标签页」才打得出来。挂起态必须可开打。
        """
        if tab is None or not bool(getattr(tab, "manual_duplex_pending", False)):
            return False
        try:
            return any(not bool(getattr(j, "sent", False)) for j in (tab.jobs or []))
        except Exception:
            return False

    def _set_current_jobs(self, jobs: list[PrintJob]):
        """设置当前标签页的任务列表并保存配置。

        🛑 2026-11-02 现场事故（HN20261102-0005 打了三份、0006/0007 一页未打）：
        两个标签页**共用同一个 jobs 列表对象**时，在前台页点「开始打印」打出来的是
        另一页的文件。根因在 `_on_convert_finished` 尾部把后台标签页的列表对象整表赋给
        前台页（那里已加守卫）。这里再补一道硬防御：传进来的列表若正被**别的**标签页
        持有，一律复制一份再存 —— 宁可在日志里喊一声，也绝不让两页共享同一份文件清单。
        """
        if isinstance(jobs, list):
            for key, other in self._config.tabs.items():
                if key != self._current_tab and other.jobs is jobs:
                    logger.error(
                        f"标签页 {self._current_tab} 与 {key} 试图共享同一份任务列表对象，"
                        f"已复制一份隔离（调用方传错了列表，请查调用栈）")
                    jobs = list(jobs)
                    break
        if self._current_tab in self._config.tabs:
            self._config.tabs[self._current_tab].jobs = jobs
        self._save_config()

    def _get_tab(self, key: str):
        """获取标签页设置对象。"""
        return self._config.tabs.get(key)

    def _is_gui_thread(self) -> bool:
        """当前是否运行在 GUI 主线程（QObject.thread() 即该对象的归属线程）。"""
        try:
            return QThread.currentThread() is self.thread()
        except Exception:
            return True  # 判定失败时按主线程处理（保持旧行为，不丢 UI 同步）

    # ──────── 本地订单缩略图（2026-11-19：结算页"略缩图"不再只认云端 file_id）────────
    #
    # 背景：收支清算的订单明细里，点文件名看缩略图走的是 /api/local/file_preview/<file_id>，
    # 而**本地单**上报 /api/local_orders 时没有 file_id（后端那几行 order_files 是现建的），
    # 于是本机打的单永远点不出图。现在打印一结束（cached_pdf 已就绪）就在后台把**实际打印用的
    # 那份 PDF** 渲成 1024px 多页 WebP：云端单回传服务器（z 档 = 结算页放大那一档），本地单
    # 存在本机（order_thumbs.py），结算页分别走 /api/local/file_preview 与
    # /api/local/order_thumb/<订单号>?page=N。
    # 刻意放在后台线程：渲一页 Word 要 1~3 秒，绝不能让收尾回调卡在打印队列里。

    def _queue_order_thumb(self, job) -> None:
        """把一个已完成任务丢进缩略图渲染队列（去重、绝不影响打印主流程）。"""
        try:
            num = str(getattr(job, "order_number", "") or "").strip()
            name = str(getattr(job, "display_name", "") or "").strip()
            path = str(getattr(job, "file_path", "") or "")
            pdf = str(getattr(job, "cached_pdf", "") or "")
            fid = str(getattr(job, "file_id", "") or "").strip()
            if not name:
                name = os.path.basename(path)
            if not name or not (pdf or path) or not (num or fid):
                return
            # Markdown：回传缩略图时带上本任务实际生效的引擎，服务端按引擎隔离预览缓存
            _md_engine = ""
            if os.path.splitext(path)[1].lower() in (".md", ".markdown", ".mdown", ".mkd"):
                _md_engine = self._effective_md_engine(job)
            item = (num, name, path, pdf, fid, _md_engine)
            pending = getattr(self, "_thumb_pending", None)
            if pending is None:
                pending = set()
                self._thumb_pending = pending
            if item in pending:
                return
            pending.add(item)
            q = getattr(self, "_thumb_q", None)
            if q is None:
                q = queue.Queue()
                self._thumb_q = q
            q.put(item)
            t = getattr(self, "_thumb_thread", None)
            if t is None or not t.is_alive():
                t = threading.Thread(target=self._thumb_worker, name="hn-order-thumb", daemon=True)
                t.start()
                self._thumb_thread = t
        except Exception:  # noqa: BLE001  缩略图是锦上添花，任何异常都不许冒到打印流程
            pass

    def _thumb_worker(self) -> None:
        """后台消费渲染队列：一单多个文件串行渲，失败只记一条日志。"""
        q = getattr(self, "_thumb_q", None)
        if q is None:
            return
        while True:
            item = q.get()
            if item is None:
                return
            num, name, path, pdf, fid, md_engine = item
            note = ""
            try:
                if fid:
                    import cloud_thumb
                    pages = cloud_thumb.make_pages(path, name, pdf_path=pdf)
                    client = getattr(self, "_cloud_client", None)
                    done = (client.upload_thumb_pages(fid, pages, label=f"{num}/{name}",
                                                      engine=md_engine)
                            if (client and pages) else 0)
                    if done:
                        note = f"🖼 缩略图已回传云端：{num} / {name}（{done} 页）"
                else:
                    done = order_thumbs.render_pages(num, name, path, pdf)
                    if done:
                        note = f"🖼 本地缩略图已生成：{num} / {name}（{done} 页）"
                        # 2026-11-23（用户：「本地订单的略缩图还没有在移动端生效」）：
                        # 本机结算页早就看得到，移动端看不到 —— 因为本地单的文件从不上传。
                        # 这里顺手把**缩到 640 / 最多 6 页**的那一版回传云端（按 订单号+文件名
                        # 存，见后端 /api/local/order_thumb），手机上就能翻页预览了。
                        # 离线时直接跳过：不值得为几张缩略图在后台等 6 次 30 秒超时。
                        client = getattr(self, "_cloud_client", None)
                        if client and num and getattr(client, "_connected", False):
                            try:
                                up = client.upload_order_thumb_pages(
                                    num, name, order_thumbs.load_pages(num, name),
                                    label=f"{num}/{name}")
                                if up:
                                    note += f"，已回传云端 {up} 页"
                            except Exception:  # noqa: BLE001  回传失败不影响本机
                                pass
            except Exception:  # noqa: BLE001
                note = ""
            pending = getattr(self, "_thumb_pending", None)
            if isinstance(pending, set):
                pending.discard(item)
            # 主线程安全通道（_cloudConnSyncLog 已连到 _log）
            if note:
                self._cloudConnSyncLog.emit(note)
            else:
                logger.debug("缩略图渲染/上传未成功：%s / %s", num, name)

    # ──────── 外部打印监视（A 档最小版：只检测 + 记账，不阻断出纸）────────

    def _external_store(self) -> "print_watch.ExternalPrintStore":
        """账本单例（位置 = %APPDATA%\\HN打印工具\\external_prints.json，由 paths 同目录推导）。"""
        store = getattr(self, "_ext_store", None)
        if store is None:
            store = print_watch.ExternalPrintStore()
            self._ext_store = store
        return store

    def _external_prices(self) -> tuple:
        """外部打印的计价单价 —— 一律取配置对象现值，绝不硬编码（改价金额要跟着变）。"""
        return float(self._config.simplex_price), float(self._config.duplex_price)

    def _ensure_external_bridge(self) -> "ExternalPrintBridge":
        bridge = getattr(self, "_ext_bridge", None)
        if bridge is None:
            bridge = ExternalPrintBridge(self)
            bridge.detected.connect(self._on_external_print_detected)
            bridge.logged.connect(self._on_external_watch_log)
            self._ext_bridge = bridge
        return bridge

    def _start_external_watch(self, announce: bool = True) -> bool:
        """启动监视线程（菜单勾选与启动恢复共用）。返回是否真的起来了。

        监视线程只回调、不碰 Qt：回调是 bridge 的 Signal.emit，跨线程排队回主线程。
        排除自家作业有两层：
          ① HN| 前缀 —— GDI 路径在 StartDoc 前加的（HN|xxx.pdf），静态就够；
          ② recent_self_titles() —— SumatraPDF 兜底是它自己起 StartDoc、名字取自 PDF 文件名，
             只能靠"提交前临时登记 + TTL 20 分钟"排除。所以这里必须传**可调用对象**，
             构造时算一次快照会漏掉运行中才登记的作业名。
        """
        watcher = getattr(self, "_ext_watch", None)
        if watcher is not None and watcher.is_running():
            return True
        try:
            bridge = self._ensure_external_bridge()
            watcher = print_watch.PrintJobWatcher(
                store=self._external_store(),
                on_external=bridge.detected.emit,
                on_log=bridge.logged.emit,
                self_titles=print_watch.recent_self_titles,
            )
            started = watcher.start()
        except Exception as e:
            logger.warning(f"外部打印监视启动异常: {e}")
            started = False
        if not started:
            if announce:
                self._log("⚠ 外部打印监视启动失败（winspool 订阅不可用，或本机没有打印队列）")
            return False
        self._ext_watch = watcher
        return True

    def _stop_external_watch(self) -> None:
        watcher = getattr(self, "_ext_watch", None)
        self._ext_watch = None
        if watcher is None:
            return
        try:
            watcher.stop()
        except Exception as e:
            logger.warning(f"外部打印监视停止异常: {e}")

    def _set_external_action_checked(self, checked: bool) -> None:
        action = getattr(self, "_ext_print_action", None)
        if action is None:
            return
        action.blockSignals(True)          # 回滚勾选时不许再触发一次 toggled
        action.setChecked(bool(checked))
        action.blockSignals(False)

    def _on_external_watch_toggled(self, checked: bool):
        """菜单勾选 = 开/关监视，状态写 external_watch_enabled（下次启动按它恢复）。"""
        want = bool(checked)
        if want:
            if not self._start_external_watch():
                self._set_external_action_checked(False)   # 起不来就不许显示"已开"
                self._config.external_watch_enabled = False
                self._save_config()
                return
        else:
            self._stop_external_watch()
        self._config.external_watch_enabled = want
        self._save_config()
        self._log("👀 外部打印监视已开启（绕过本工具直接打印的作业会被记账）" if want
                  else "👀 外部打印监视已关闭")

    def _restore_external_watch(self):
        """启动时按配置恢复（老配置没这个键 → 关）。订阅失败只记日志，不弹窗打扰开机。"""
        try:
            want = bool(getattr(self._config, "external_watch_enabled", False))
            self._set_external_action_checked(want)
            if want and not self._start_external_watch(announce=False):
                self._set_external_action_checked(False)
                self._log("⚠ 外部打印监视未能自动恢复（可在「文件」菜单里手动开启）")
        except Exception as e:
            self._log(f"⚠ 外部打印监视恢复失败：{e}")

    # ──────── 智能助手接口（DSH 控制口，见 agent_api.py / agent_ops.py）────────
    # 为什么放在主线程泵：配置、表格、打印 Worker 都不是线程安全的，HTTP 线程只排队，
    # 真正执行由 40ms 的 QTimer 在主线程做（`_pump_agent_api`）。关掉开关 = 停止监听。

    def _agent_api_state(self) -> dict:
        return agent_api.read_state()

    def _start_agent_api(self, announce: bool = False) -> bool:
        """按开关启动控制接口。失败只记日志（绝不挡住程序启动）。"""
        if self._agent_api is not None and self._agent_api.running:
            return True
        if not agent_api.is_enabled():
            return False
        try:
            self._agent_ops = agent_ops.AgentOps(self, app_version=APP_VERSION)
            preferred = int((self._agent_api_state().get("port") or 0)
                            or agent_api.DEFAULT_PORT)
            server = agent_api.AgentApiServer(self._agent_ops, port=preferred,
                                              app_version=APP_VERSION)
            port = server.start()
        except Exception as e:
            logger.warning(f"[agent-api] 启动失败: {e}")
            self._log(f"⚠ 智能助手接口未能启动：{e}")
            self._set_agent_action_checked(False)
            self._agent_api = None
            return False
        self._agent_api = server
        self._agent_api_timer.start()
        self._set_agent_action_checked(True)   # 真起来了就把菜单勾上（可能在启动后由代码拉起）
        self._refresh_agent_action_text()
        if announce:
            self._log(f"🤖 智能助手接口已启动：http://127.0.0.1:{port}"
                      f"（令牌在同一目录的 agent_api.json）")
        return True

    def _stop_agent_api(self) -> None:
        """停止控制接口（退出前一定要走这里：别指望进程退出时的隐式清理）。"""
        self._agent_api_timer.stop()
        server, self._agent_api = self._agent_api, None
        if server is not None:
            try:
                server.stop()
            except Exception as e:
                logger.debug(f"[agent-api] 停止异常: {e}")
        self._refresh_agent_action_text()      # 勾选状态是用户意图，这里只刷新文案/提示

    def _pump_agent_api(self) -> None:
        """主线程泵：执行排队中的控制接口调用（一次最多 32 条，防长时间占住界面）。"""
        server = self._agent_api
        if server is None:
            return
        try:
            server.pump()
        except Exception as e:            # 泵本身出错也绝不能把 QTimer 打死
            logger.exception(f"[agent-api] 泵异常: {e}")

    def _set_agent_action_checked(self, checked: bool) -> None:
        action = getattr(self, "_agent_api_action", None)
        if action is None:
            return
        action.blockSignals(True)
        action.setChecked(bool(checked))
        action.blockSignals(False)
        self._refresh_agent_action_text()

    def _refresh_agent_action_text(self) -> None:
        """菜单项文案/提示跟着实际状态走（端口在状态文件里，操作员点开就能核对）。"""
        action = getattr(self, "_agent_api_action", None)
        if action is None:
            return
        server = self._agent_api
        running = bool(server is not None and server.running)
        action.setText("🤖 智能助手接口" + (f"（运行中 · 端口 {server.port}）" if running else ""))
        action.setToolTip("允许本机的智能助手（DSH 私人打印助手）通过本机回环端口接管建单："
                          "新建标签页、加入文件、改份数/单双面/页码范围/附加服务、开始打印。\n"
                          "只监听 127.0.0.1，且调用方必须带上令牌"
                          f"（{agent_api.STATE_FILENAME}）；关掉即时生效。")

    def _on_agent_api_toggled(self, checked: bool) -> None:
        try:
            agent_api.set_enabled(bool(checked))
        except Exception as e:
            logger.warning(f"[agent-api] 写入开关失败: {e}")
        if checked:
            if not self._start_agent_api(announce=True):
                self._set_agent_action_checked(False)
                self._log("⚠ 智能助手接口启动失败，已在本次运行内关闭")
                return
            self._log("🤖 已启用智能助手接口（本机回环，需令牌）")
        else:
            if self._agent_api is not None:
                self._log("🤖 已关闭智能助手接口")
            self._stop_agent_api()
        self._refresh_agent_action_text()

    def _on_external_watch_log(self, message: str):
        """监视线程的一行日志（Signal → 主线程）。"""
        self._log(message)

    def _on_external_print_detected(self, item):
        """检测到一条外部打印（Signal 已回主线程）：记日志 + 需要时弹非模态补录。"""
        try:
            pages = f"{item.pages} 页" if item.pages > 0 else "页数未确认"
            self._log(f"🧾 外部打印：{item.printer} / {item.document or '(无文档名)'} / {pages}"
                      f" / {print_watch.duplex_label(item.duplex)}")
        except Exception:
            pass
        dialog = getattr(self, "_ext_dialog", None)
        if dialog is not None and dialog.isVisible():
            dialog.reload()
        # 页数与单双面都读到了 ⇒ print_watch 已直接记为「已确认」，账本里立即计钱，不弹框。
        # 只有缺页数或缺单双面（1020 这类主机型驱动的常态）才提示补录（2026-10-29 用户口径）。
        if not print_watch.auto_confirmable(item):
            self._prompt_external_pages(item)

    def _prompt_external_pages(self, item):
        """页数/单双面不全 ⇒ 非模态提示补录。最多同时 3 个（多的关最旧的），绝不阻塞打印现场。"""
        prompts = getattr(self, "_ext_prompts", None)
        if prompts is None:
            prompts = []
            self._ext_prompts = prompts
        prompts[:] = [p for p in prompts if p.isVisible()]
        while len(prompts) >= 3:
            prompts.pop(0).close()
        simplex, duplex_price = self._external_prices()
        dlg = ExternalPagesPromptDialog(item, self, simplex, duplex_price,
                                        on_submit=self._on_external_pages_submitted)
        prompts.append(dlg)
        dlg.show()

    def _on_external_pages_submitted(self, item, pages: int, duplex: str):
        """人工补录：页数（来源 → 人工）+ 单双面，落盘后账本按配置单价重算金额。"""
        try:
            if int(pages) > 0:
                item.pages = int(pages)
                item.pages_source = print_watch.SOURCE_CONFIRMED
            if duplex in (print_watch.DUPLEX_ON, print_watch.DUPLEX_OFF):
                item.duplex = duplex
            self._external_store().update(item)
        except Exception as e:
            logger.warning(f"外部打印补录失败: {e}")
            return
        dialog = getattr(self, "_ext_dialog", None)
        if dialog is not None and dialog.isVisible():
            dialog.reload()
        self._log(f"✅ 已补录外部打印：{item.document or '(无文档名)'} → "
                  f"{item.pages} 页 / {print_watch.duplex_label(item.duplex)}")

    def _open_external_prints_dialog(self):
        """打开外部打印账本窗口（非模态，可一直开着看新检测到的作业）。"""
        try:
            dialog = getattr(self, "_ext_dialog", None)
            if dialog is None:
                simplex, duplex_price = self._external_prices()
                dialog = ExternalPrintDialog(self._external_store(), simplex, duplex_price, self)
                self._ext_dialog = dialog
            dialog.set_prices(*self._external_prices())
            dialog.show()
            dialog.raise_()
            dialog.activateWindow()
        except Exception as e:
            self._log(f"⚠ 打开外部打印账本失败：{e}")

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
                total_cost = sum(calc_cost(j.page_count, j.copies, j.duplex,
                                           self._config.simplex_price, self._config.duplex_price,
                                           j.page_range, job_simplex_pages(j))[0] for j in jobs)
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

    def _add_table_row(self, job: PrintJob):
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
            return int(detect_trailing_blank_pages(pdf_path) or 0)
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
        new_range, cut = split_tail_blank(orig, total, tail)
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
                logger.warning(f"回报 page_range_truncated 失败 (task={job.task_id}): {e}")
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
        norm, issue = check_simplex_pages(getattr(job, "page_range", "") or "", total, raw)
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
                logger.warning(f"打回上报失败 (task={task_id}): {e}")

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
                new_range, dropped = split_tail_blank(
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
            logger.debug("读取默认任务参数失败（跳过自动排除空白页）", exc_info=True)
            return 0
        if not enabled:
            return 0
        total = int(getattr(job, "page_count", 0) or 0)
        tail = int(getattr(job, "blank_tail", 0) or 0)
        if total <= 1 or tail <= 0:
            return 0
        orig = getattr(job, "page_range", "") or ""
        new_range, cut = split_tail_blank(orig, total, tail)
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
            eff = int(_count_pages_in_range(getattr(job, "page_range", "") or "", total))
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

    # ──────── 字体缺失检测（2026-10-31 用户需求，见 font_check.py）────────
    # 三件事：
    #   ① 文件用到的字体本机没装 ⇒ 表格文件名标黄 ⚠️（Word 会**静默替换**，字形/字宽变样）
    #   ② 打印前确认一次（自动打印线只记日志、不弹模态 —— 那台机器要能无人值守）
    #   ③ 用户中途装了字体 ⇒ 之前转出来的 PDF 是用替换字体排的，必须作废重转（_init_font_check）

    def _font_theme_colors(self) -> tuple:
        """(背景, 前景)：浅色=浅黄底深黄字；深色=暗黄底亮黄字。"""
        try:
            dark = bool(self._theme_manager
                        and self._theme_manager.effective_theme == MODE_DARK)
        except Exception:
            dark = False
        return ((QColor("#4a3d14"), QColor("#ffd66b")) if dark
                else (QColor("#fff3cd"), QColor("#8a6d00")))

    def _font_tip_blocks(self, job) -> list:
        """行 tooltip 里"字体"那几段（纯字符串、不碰控件 ⇒ 验收可以直接跑）。

        三类"缺"分开写，各自给「原因 + 后果 + 怎么办」：
        · 本机没装   → 装字体能救（装上再右键「🔄 重新转换」，提示就没了）
        · PDF 没嵌入 → 装字体救不了（字形不在文件里，只能让生成方重导带字形的 PDF）
        · 名字写坏了 → 装「这个名字」的字体救不了；但转换前会在副本上修成单名，
                       纸面按修好后的字体渲染，源文件仍是坏的
        2026-11-01 现场反馈：原来一句话把两者混成"没嵌入这些字体"，用户既不知道
        该去装字体还是该找生成方，也不知道装字体到底有没有用。
        2026-11-02 现场：装了字体、把文件重新添加一遍提示照旧（转换缓存与字体指纹都命中）
        ⇒ 台词改成指路右键「🔄 重新转换」，那条路径会重新枚举字体并清掉转换缓存。
        """
        _miss = _font_name_list(getattr(job, "missing_fonts", []))
        _ne = _font_name_list(getattr(job, "nonembedded_fonts", []))
        _bad = _font_name_list(getattr(job, "bad_font_names", []))
        blocks = []
        if _ne:
            # 2026-11-18 现场：装好 SimSun 后 tooltip 照旧说「没装 ⇒ 用内置字形代替」，
            # 用户以为装了个寂寞。这里逐个名字标出本机到底装没装：
            # 已装 = 这条只是「文件没带字形」，打印用的是系统字形，纸面不会走样。
            _ne_no = [n for n in _ne[:8] if not font_check.is_installed(n)]
            _sys = [n for n in _ne[:8] if font_check.uses_system_glyphs(n)]
            _west = [n for n in _ne[:8] if not font_check.uses_system_glyphs(n)]
            _lines = []
            for n in _ne[:8]:
                if not font_check.is_installed(n):
                    _lines.append(f"· {n}（本机也没装 ⇒ 用内置字形代替）")
                elif font_check.uses_system_glyphs(n):
                    _lines.append(f"· {n}（本机已装 ✓ 用系统字形）")
                else:
                    _lines.append(f"· {n}（本机已装 ✓ 西文不替换，用内置等价字形）")
            _head = ("ℹ 这份 PDF 生成时没把字体嵌进文件（只写了字体名，没带字形）—— "
                     "这不是「本机没装」。" if not _ne_no else
                     "⚠ 这份 PDF 生成时没把字体嵌进文件（只写了字体名，没带字形）：")
            if not _ne_no:
                _parts = []
                if _sys:
                    _parts.append("中文/日韩字体本机都装了 ⇒ 打印时用系统字形渲染")
                if _west:
                    _parts.append(FONT_NOTE_BUILTIN_GLYPH)
                _what = "；".join(_parts) + "；"
            else:
                _what = ("本机装了的中文/日韩字体 ⇒ " + FONT_NOTE_SYSTEM_GLYPH + "（2026-11-01 起）；"
                         "西文不做字形替换；没装的一律用内置字形代替，笔画/字宽可能和屏幕上看到的不同；")
            blocks.append(
                _head + "\n"
                + "\n".join(_lines)
                + ("\n…" if len(_ne) > 8 else "")
                + "\n" + _what
                + "页数、位置、分页不受影响。要纸面与原件完全一致，"
                  "最稳的还是让生成方重新导出「嵌入字体」的 PDF。"
                + ("" if _ne_no else
                   "\n（上面这些本机都装了，不用再装一遍。）"))
        if _miss:
            _cloud_note = ""
            try:
                _fc = self._font_cloud_client()
                _cat = _fc.cached_catalog()
                if _cat:
                    _n_cloud = 0
                    for _m in _fc.match_names(_miss, _cat):
                        if not _m.get("installable"):
                            continue
                        _fam = (_m.get("font") or {}).get("family") or _m.get("raw") or ""
                        if _fam and font_check.is_installed(_fam):
                            continue
                        _n_cloud += 1
                    if _n_cloud:
                        _cloud_note = ("\n☁ 云端有 %d 个可一键装：帮助 → ☁ 云端字体库…"
                                       % _n_cloud)
            except Exception:
                logger.debug("tooltip 云端标记失败", exc_info=True)
            blocks.append(
                "⚠ 本机没装这些字体：\n"
                + "\n".join(f"· {n}" for n in _miss[:8])
                + ("\n…" if len(_miss) > 8 else "")
                + "\n转换/打印时会用相近字体替换，字形、字宽、换行可能变样。\n"
                  "右键这份文件 → 🖋 字体缺失详情… 可以把字体名一键复制、直接装字体文件；\n"
                  "装上后在那里面点「已装好，重新检查」，或右键 → 🔄 重新转换。\n"
                  "注意：几十 KB 的字体多半是从 PDF 里抽出来的子集（只含那份文件用到的字），"
                  "或干脆是别的字体改名冒充的 —— 装上也救不了别的文件。"
                + _cloud_note)
        if _bad:
            # 第三类（2026-11-25）：名字本身就被写坏了，装「黑体;黑体」这个字体永远救不了 ——
            # 必须跟「本机没装」分开说，否则用户会照着名字去搜这个不存在的字体，装完告警还挂着。
            # 2026-11-25 追加：转换前 converter 会在副本上修成单名，纸面不再回落；源文件仍坏的。
            # 2026-11-30：CSS 变量名（var(--…)）没有可修的族名，不能再说「会自动修正副本」。
            _bad_is_sep = any(font_check.is_broken_family_name(n) for n in _bad)
            _bad_is_css = any(font_check.is_css_var_family_name(n) for n in _bad)
            _bad_txt = "⚠ 文件里的字体名写坏了"
            if _bad_is_sep:
                _bad_txt += "（打印时会自动修正副本）"
            _bad_txt += (":\n" + "\n".join(f"· {n}" for n in _bad[:8])
                         + ("\n…" if len(_bad) > 8 else ""))
            if _bad_is_sep:
                _bad_txt += (
                    "\n这是生成 docx 的软件写进去的：正常 Word 只写单个字体名（「黑体」），"
                    "不会写成「黑体;黑体」。\n"
                    "打印时本工具会先在副本上把它修成「黑体」再交给 Word，纸面不受影响；"
                    "源文件本身仍是坏的，别的软件打开可能整篇回落默认字体"
                    "（本机实测不修直接用 Word 转 ⇒ 整篇宋体）。\n"
                    "装「黑体;黑体」这个名字的字体救不了（不存在这个名字）；要装的是修好后的「黑体」，"
                    "本机没装时请按上面「本机没装」那条补。")
            if _bad_is_css:
                _bad_txt += (
                    "\n其中 var(--…) 是网页/HTML 转 docx 时抄进来的 CSS 变量，不是字体名："
                    "Word 永远匹配不上、整篇回落默认字体，装任何字体都救不了；"
                    "本工具也不会为它上报云端字体需求。")
            _bad_txt += (
                "\n想彻底修好源文件：打开这份 docx → 全选（Ctrl+A）→ 字体框里重选一次字体 → 另存，"
                "再重新加进来；或让对方用 Word 重新导出。")
            blocks.append(_bad_txt)
        return blocks

    def _queue_font_checks(self, jobs: list, tab_key: str = "") -> None:
        """给新加进来的文件排一次字体检查（只查能静态查的格式：.docx / .pdf）。

        查不了的（图片/TXT/MD/旧 .doc）就地标 `font_checked=True`：它们要么没有字体概念，
        要么得靠 COM 才拿得到（`<w:font>` 只存在于 docx 里）—— 标掉才不会每次加文件都重排队。

        2026-11-15 现场：18:38 装完字体、18:43 加文件仍然报「本机没装」——
        `refresh_installed()` 全仓只有右键「🔄 重新转换」那条路会调，进程内快照还是
        启动那一刻的。这里补一次**节流枚举**（GDI 全量约 10 ms，别每个文件都来一趟）。
        """
        try:
            _now = time.monotonic()
            _last = float(getattr(self, "_font_refresh_at", 0.0) or 0.0)
            if _now - _last >= 0.5:
                self._font_refresh_at = _now
                font_check.refresh_installed(QFontDatabase.families())
        except Exception:
            logger.debug("字体枚举刷新失败（沿用旧快照）", exc_info=True)
        try:
            fp = font_check.fonts_fingerprint()
        except Exception:
            return
        queue = getattr(self, "_font_check_queue", None)
        if queue is None:
            queue = []
            self._font_check_queue = queue
        queued = {p for p, _k in queue}
        running = getattr(self, "_font_check_worker", None)
        if running is not None:
            try:
                if running.isRunning():
                    queued |= set(getattr(running, "_paths", []) or [])
            except RuntimeError:
                pass
        added = 0
        for job in (jobs or []):
            path = getattr(job, "file_path", "") or ""
            if not path:
                continue
            try:
                ok = font_check.checkable(path)
            except Exception:
                ok = False
            if not ok:
                job.font_checked = True
                job.missing_fonts = []
                job.nonembedded_fonts = []
                job.bad_font_names = []
                job.font_fp = fp
                continue
            if getattr(job, "font_checked", False) and getattr(job, "font_fp", "") == fp:
                continue
            if path in queued:
                continue
            queued.add(path)
            queue.append((path, tab_key or ""))
            added += 1
        if added:
            self._pump_font_checks()

    def _pump_font_checks(self) -> None:
        """把排队的路径**一次性**交给一个后台线程（同时只跑一个，避免线程爆炸）。"""
        try:
            w = getattr(self, "_font_check_worker", None)
            if w is not None and w.isRunning():
                return
        except RuntimeError:
            pass
        queue = getattr(self, "_font_check_queue", None) or []
        if not queue:
            # 这一批查完了：如果用户开了「缺字体时自动从云端装」，后台装掉能装的那几个
            QTimer.singleShot(0, self._auto_install_missing)
            return
        batch = list(queue)
        self._font_check_queue = []
        try:
            fp = font_check.fonts_fingerprint()
        except Exception:
            fp = ""
        w = FontCheckWorker([p for p, _k in batch], fp, self)
        w.checked.connect(self._on_font_checked)
        w.finished.connect(self._pump_font_checks)
        w.finished.connect(w.deleteLater)   # 每批一个线程对象，别攒着
        self._font_check_worker = w
        w.start()

    def _on_font_checked(self, file_path: str, missing: list, fp: str,
                         nonembedded: list | None = None,
                         bad_names: list | None = None) -> None:
        """后台查完一份 → 回写任务对象，**只重画受影响的那一行**（整表重建会丢选区）。

        `nonembedded`：PDF 里没有字形数据的字体 —— 这时"缺"不是本机没装，而是文件没嵌入，
        打印时只能被替换（查看器有东方字体包所以屏幕上正常）。日志要分开说，别让人误以为
        装了字体就能解决。
        `bad_names`：文件里字体名被写成列表（`黑体;黑体`）—— Word 认不出、回落默认字体；
        转换前 converter 会在副本上修成单名，所以纸面不受影响，但装「黑体;黑体」这个名字的
        字体救不了。只提示、不拦截（2026-11-25）。
        """
        try:
            # 注意：这里不能拿 missing ∩ nonembedded 当"未嵌入"清单 —— 字体装上了 missing 就空了，
            # 可"文件没嵌入"这件事照样成立（2026-11-01 现场：STSong 已装，PDF 仍未嵌入）。
            _ne_names = [str(x) for x in (nonembedded or []) if str(x).strip()]
            _bad_names = [str(x) for x in (bad_names or []) if str(x).strip()]
            _dropped: list = []      # 因字体名写坏而作废旧缓存 PDF 引用的文件（下面记日志）
            hits = []
            for key, tab in (self._config.tabs or {}).items():
                for idx, job in enumerate(getattr(tab, "jobs", None) or []):
                    if (getattr(job, "file_path", "") or "") != file_path:
                        continue
                    # 两种"缺"分开存：本机没装的（能靠装字体救）与 PDF 自身没嵌入的
                    # （装字体也救不了）—— tooltip 要按这两条分别说话，混在一起就有歧义。
                    job.missing_fonts = [str(x) for x in (missing or []) if str(x).strip()]
                    job.nonembedded_fonts = [str(x) for x in (nonembedded or []) if str(x).strip()]
                    job.bad_font_names = [str(x) for x in (bad_names or []) if str(x).strip()]
                    # 旧版本按「回落字体」转出来的缓存 PDF 不能再用（见 drop_stale_pdf_…）
                    if drop_stale_pdf_for_broken_fonts(job):
                        _dropped.append(job)
                    job.font_checked = True
                    job.font_fp = fp or ""
                    if key == self._current_tab:
                        hits.append((idx, job))
            for idx, job in hits:
                try:
                    self._fill_table_row(idx, job)
                except Exception:
                    logger.debug("刷新字体检出行失败", exc_info=True)
            _name = os.path.basename(file_path)
            if _ne_names:
                _names = "、".join(str(x) for x in _ne_names[:5])
                _more = f" 等 {len(_ne_names)} 种" if len(_ne_names) > 5 else ""
                self._log(f"🖋 {_name} 这份 PDF 生成时没把字体嵌进文件：{_names}{_more}"
                          "（本机装了这个字体会自动用它渲染；没装则用内置字形代替）")
            _miss_only = [str(x) for x in (missing or []) if str(x).strip()]
            if _miss_only:
                _names = "、".join(_miss_only[:5])
                _more = f" 等 {len(_miss_only)} 种" if len(_miss_only) > 5 else ""
                self._log(f"🖋 {_name} 用到本机没有的字体：{_names}{_more}"
                          "（转换/打印会被相近字体替换，装上字体后重新添加文件即可）")
            if _bad_names:
                _names = "、".join(_bad_names[:5])
                _more = f" 等 {len(_bad_names)} 种" if len(_bad_names) > 5 else ""
                self._log(f"🖋 {_name} 文件里的字体名写坏了：{_names}{_more}"
                          "（Word 认不出这种名字；打印时会自动修正副本，源文件仍是坏的，"
                          "只提示不拦打印。要改就在 Word 里全选重设字体后另存）")
            for _job in _dropped:
                self._log(f"♻ {os.path.basename(_job.file_path)} 的缓存 PDF 是旧字体名写坏时"
                          "转出来的（整篇回落字体），已作废 —— 下次打印会按修正后的副本重转")
        except Exception:
            logger.debug("字体检出回写失败", exc_info=True)

    def _open_font_help(self, rows) -> None:
        """右键 → 🖋 字体缺失详情…（2026-11-15 用户需求：字体名要能复制、字体文件要能一键装）。"""
        try:
            jobs = self._get_current_jobs() or []
        except Exception:
            jobs = []
        picked = [jobs[r] for r in (rows or []) if 0 <= int(r) < len(jobs)]
        if not picked:
            return
        try:
            dlg = FontHelpDialog(self, picked, cloud=self._font_cloud_client(),
                                 theme_manager=self._theme_manager)
        except Exception:
            logger.debug("打开字体详情窗失败", exc_info=True)
            return
        dlg.exec()
        if dlg.recheck_requested or dlg.installed_any:
            self._font_recheck_jobs(picked)
            # 手动装了字体文件也算「装完一次」：报一次 holds，别的设备能看到已有人持有
            if dlg.installed_any:
                QTimer.singleShot(600, self._report_cloud_font_holds)

    def _font_recheck_jobs(self, jobs) -> None:
        """重新枚举本机字体，再重查这一批文件的字体提示（装完字体后走这条路）。"""
        try:
            font_check.refresh_installed(QFontDatabase.families())
        except Exception:
            logger.debug("字体枚举刷新失败", exc_info=True)
        self._font_refresh_at = time.monotonic()   # 别让 _queue_font_checks 立刻再枚举一遍
        try:
            all_jobs = self._get_current_jobs() or []
        except Exception:
            all_jobs = []
        rows: list = []
        fresh: list = []
        for job in (jobs or []):
            try:
                job.font_checked = False
                job.font_fp = ""
            except Exception:
                continue
            try:
                idx = all_jobs.index(job)
            except ValueError:
                continue
            rows.append(idx)
            fresh.append(job)
        if fresh:
            self._queue_font_checks(fresh, tab_key=self._current_tab)
            for idx in rows:
                try:
                    self._fill_table_row(idx, all_jobs[idx])
                except Exception:
                    logger.debug("刷新字体检出行失败", exc_info=True)
            self._log("🖋 已按当前已装字体重查 %d 个文件的字体提示" % len(fresh))

    def _font_gate(self, flat_jobs: list, interactive: bool = True) -> bool:
        """打印前拦一道：这批文件里有**本机确实没装**的字体就问一句。返回 False = 用户取消。

        两种"缺"要分开讲，别混成一句话：
          · `.docx` 缺字体＝本机没装这个字体，Word 转换时会静默替换（排版真的会变）；
          · `.pdf` 没嵌入字体＝文件里只有字体名、没有字形数据，**本机又没装** ⇒ 谁渲染谁替
            （查看器自带东方字体包所以屏幕上正常，我们走 MuPDF 光栅化就换成内置兜底字形）。
        所以这里**查源文件、不查转换后的 PDF**（对 docx 而言）：转换出来的 PDF 里写的已经是
        替换后的字体名 —— 查它永远查不出缺字体。

        2026-11-22 现场：`C++第四次作业(1).pdf` 只有两页的 SimSun 没嵌字形，本机却装着
        SimSun（`system_fonts` 给 MuPDF 装了 CJK 回调，按本机字形渲染，纸面与原件一致）。
        表格行按设计不标黄，点开始打印却弹「字体缺失」——同一件事两套判据。现在闸门与表格行
        （`_fill_table_row` 的 `_ne_all_ok`）用**同一口径**：文件没带字形、本机装着 ⇒ 不拦，
        只记一行日志；只有「本机确实没有」的字体才提醒。
        """
        # 会话中途装了/删了字体：旧缓存是按替换字体排的版 ⇒ 只作废这些文件的
        # cached_pdf 引用（**不删文件**：删了预览就再也打不开，2026-11-11 现场）。
        try:
            self._font_sync_epoch(selective=True)
        except Exception:
            logger.debug("打印前字体指纹比对失败", exc_info=True)
        try:
            fp = font_check.fonts_fingerprint()
        except Exception:
            fp = ""
        # [(显示名, 要提醒的字体名列表, 是不是 PDF, 其中没嵌入的字体名小写集合)]
        entries: list = []
        _settled: list = []     # 没带字形但本机装着：不拦，放行时只记一行日志
        _broken: list = []      # 字体名写坏了（装这个名字的字体救不了）⇒ 只记日志，不拦
        for job in (flat_jobs or []):
            path = getattr(job, "file_path", "") or ""
            if not path:
                continue
            need = not (getattr(job, "font_checked", False)
                        and getattr(job, "font_fp", "") == fp)
            if need:
                try:
                    if font_check.checkable(path):
                        _rep = font_check.check_file(path)
                        job.missing_fonts = list(_rep.get("missing") or [])
                        # 写坏的字体名也要顺手回写（它不属于「缺」，但详情窗/行 tooltip 要显示）
                        job.bad_font_names = [str(x) for x in (_rep.get("bad_font_names") or [])
                                              if str(x).strip()]
                        # 旧版本按回落字体转出来的缓存 PDF 不能拿去打（否则界面说「自动修正」、
                        # 纸面仍是宋体）⇒ 清掉引用，PrintWorker 会按修好的副本现转一次。
                        if drop_stale_pdf_for_broken_fonts(job):
                            self._log(f"♻ {job.display_name or os.path.basename(path)} 的缓存 PDF "
                                      "是旧字体名写坏时转的，已作废，本次会按修正后的副本重转")
                except Exception:
                    logger.debug("打印前字体检查失败: %s", path, exc_info=True)
                job.font_checked = True
                job.font_fp = fp
            _is_pdf = path.lower().endswith(".pdf")
            _ne: set = set()
            _ne_names: list = []
            if _is_pdf:
                try:                    # 只在 PDF 上多读一次，0.02s 量级
                    _ne_names = list(dict.fromkeys(
                        str(x) for x in font_check.pdf_nonembedded_fonts(path)
                        if str(x).strip()))
                    _ne = {x.strip().lower() for x in _ne_names}
                    # 顺手回写，让表格 tooltip 与闸门口径一致（行不会重画也不影响，下次重画即对齐）
                    job.nonembedded_fonts = list(_ne_names)
                except Exception:
                    _ne, _ne_names = set(), []
            # 与表格行（_fill_table_row 的 _ne_all_ok）**同一判据**：文件没带字形、但本机
            # 字体都装着 ⇒ system_fonts 用本机字形渲染，纸面和原件一致，没有要修的东西，
            # 不拦也不弹。真正要提醒的只有「本机确实没有」的字体。
            # 2026-11-22 现场：SimSun 只在两页没嵌字形、本机却装着，行上不标黄，开打却弹框。
            _missing_fonts = _font_name_list(getattr(job, "missing_fonts", []))
            _ne_bad = [n for n in _ne_names if not font_check.is_installed(n)]
            _bad_names = [str(x).strip() for x in (getattr(job, "bad_font_names", []) or [])
                          if str(x).strip()]
            _show = list(dict.fromkeys(_missing_fonts + _ne_bad))
            if not _show:
                if _ne_names:
                    _settled.append(job.display_name or os.path.basename(path))
                if _bad_names:
                    # 名字被写坏 ⇒ Word 认不出。转换前会修副本，拦下来也没意义
                    # （拦了 Word 照样能打），所以只记一行日志，不进 entries。
                    _broken.append(job.display_name or os.path.basename(path))
                continue
            # 用 list 而不是按显示名做 key：同名文件（两个「作业(1).docx」）不许互相顶掉
            entries.append((job.display_name or os.path.basename(path), _show, _is_pdf, _ne))
        for _name in _broken:
            self._log("ℹ " + str(_name) + "：文件里的字体名写坏了（如 黑体;黑体），"
                      "Word 认不出；打印时会自动修正副本，不拦打印。"
                      "要改就在 Word 里全选重设字体后另存。")
        if not entries:
            for _name in _settled:
                self._log("ℹ " + str(_name) + "：PDF 没把字体嵌进文件，但本机装着"
                          "（中文用系统字形、西文用内置等价字形），不提示、不拦。")
            return True

        def _all_nonembedded(_job_fonts, _ne) -> bool:
            return bool(_ne) and all(str(f).strip().lower() in _ne for f in _job_fonts)

        lines = []
        for name, fonts, _is_pdf, _ne in entries[:6]:
            _tag = "（PDF 未嵌入字体）" if (_is_pdf and _all_nonembedded(fonts, _ne)) else ""
            lines.append(f"· {name}{_tag}：{'、'.join(str(f) for f in list(fonts)[:4])}"
                         + (f" 等 {len(fonts)} 种" if len(fonts) > 4 else ""))
        if len(entries) > 6:
            lines.append(f"…共 {len(entries)} 个文件")
        detail = "\n".join(lines)
        _pure_pdf = all(_is_pdf and _all_nonembedded(fonts, _ne)
                        for _n, fonts, _is_pdf, _ne in entries)
        if _pure_pdf:
            self._log("⚠ 下列 PDF 没把字体嵌进文件、本机也没装（打印时用内置字形代替）：\n"
                      + detail)
            _title = "PDF 没有嵌入字体"
            _intro = ("以下 PDF 生成时没有把字体嵌进文件里（文件里只有字体名，没有字形数据）：\n\n"
                      + detail
                      + "\n\n打印时只能用替代字形 —— 你在 PDF 查看器里看是正常的，是因为查看器"
                        "自带那套字体；本工具走光栅化渲染，会换成另一套字形，所以纸上的字体"
                        "可能和你屏幕上看到的不同。\n"
                        "页数、位置、分页不受影响，只是字形不同。\n"
                        "想让纸面完全一致：让生成方重新导出「嵌入字体」的 PDF，或先把上面这些"
                        "字体装到本机再打（装了以后中文按本机字形渲染）。\n\n仍要继续打印吗？")
        else:
            self._log("⚠ 本机缺少下列字体（转换/渲染时会被相近字体替换，排版可能有出入）：\n"
                      + detail)
            _title = "缺少字体"
            _intro = ("以下文件用到了本机没有安装的字体：\n\n" + detail
                      + "\n\nWord 转换 PDF 时会用相近字体替换（PDF 则看生成方有没有把字体嵌进去），"
                        "打印结果的字形/字宽/换行可能与该文件原样不同。\n"
                        "装好字体后重新添加文件（或重新转换）即可消除此提示。\n\n仍要继续打印吗？")
        if not interactive:
            # 自动打印线（云端自动开始 / 无障碍预约 / 空闲补打）**不许**弹模态：
            # 无人值守时一个等不到人点的对话框能把整条队列堵到第二天。
            self._log("▶ 自动打印任务：已记录字体问题，继续打印")
            return True
        reply = QMessageBox.question(
            self, _title, _intro,
            QMessageBox.Yes | QMessageBox.No, QMessageBox.No,
        )
        if reply != QMessageBox.Yes:
            self._log("🛑 用户取消打印：文件缺少字体")
            return False
        return True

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

    def _fill_table_row(self, row: int, job: PrintJob):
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
        _miss = _font_name_list(getattr(job, "missing_fonts", []))        # 本机没装：装上就能救
        _ne = _font_name_list(getattr(job, "nonembedded_fonts", []))      # 文件没嵌入：装字体救不了
        _bad = _font_name_list(getattr(job, "bad_font_names", []))        # 名字写坏了：装这个名字也救不了
        try:
            _ne_all_ok = bool(_ne) and not _miss and not _bad and all(
                font_check.is_installed(str(n)) for n in _ne if str(n).strip())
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
            if len(_grp) >= tab_bundles.MIN_MEMBERS:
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

        # 打印引擎（仅 Word 文件显示；非 Word 文件显示 "—"）
        is_word_file = ext in (".doc", ".docx", ".wps", ".rtf")
        eng_labels = {"word": "Word", "wps": "WPS", "libreoffice": "LibreOffice"}
        eng_text = eng_labels.get(job.engine, "Word") if is_word_file else "—"
        eng_item = QTableWidgetItem(eng_text)
        eng_item.setTextAlignment(Qt.AlignCenter)
        if not is_word_file:
            eng_item.setToolTip("仅 Word 文档(.doc/.docx/.wps/.rtf)支持选择转换引擎")
        else:
            eng_item.setToolTip("Word: Microsoft Word | WPS: WPS Office | LibreOffice: 兜底")
        self._table.setItem(row, self.COL_ENGINE, eng_item)

        # 费用
        cost, formula = calc_cost(job.page_count, job.copies, job.duplex,
                                  self._config.simplex_price, self._config.duplex_price,
                                  job.page_range, job_simplex_pages(job))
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

    def _recalc_row_cost(self, row: int):
        """重新计算指定行的费用。"""
        name_item = self._table.item(row, self.COL_FILE)
        if not name_item:
            return
        jobs = self._get_current_jobs()
        if row >= len(jobs):
            return
        job = jobs[row]
        cost, formula = calc_cost(job.page_count, job.copies, job.duplex,
                                  self._config.simplex_price, self._config.duplex_price,
                                  job.page_range, job_simplex_pages(job))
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
            sel = [i + 1 for i in pdf_printer._parse_page_range(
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
                    sx = sorted(simplex_page_set(str(job.page_range or ""), n_pages,
                                                 getattr(job, "simplex_pages", "") or "")
                                & set(sel))
            except Exception:
                sx = []
            if sx and set(sel) <= set(sx):
                dup = False  # 整份都设成单面页 ⇒ 一张背面都不打
        return blank_split.FileEntry(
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
            return blank_split.summarize(entries)
        except Exception:
            logger.debug("空白页率估算失败", exc_info=True)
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
        except Exception:
            auto, th = False, blank_split.THRESHOLD_MANUAL
        pct = float(stat.percent)
        suggest = bool(stat.splittable) and pct >= th * 100.0
        text = "空白页率 %.0f%%（%d 张里 %d 张背面空）" % (pct, stat.sheets, stat.blanks)
        if suggest:
            text = "⚠ " + text + " · 建议拆单"
        label.setText(text)
        label.setToolTip(
            "按当前列表估算：一共要出 %d 张纸，其中 %d 张只有一面有内容（背面空白）。\n"
            "拆单阈值：%s ≥%.0f%%（「选项 → 空白页率拆单…」可改）。\n"
            "%s"
            % (stat.sheets, stat.blanks, "自动双面机型" if auto else "人工翻纸机型", th * 100.0,
               # 自动双面机型没有"翻纸"这回事（2026-12-01 Phase 3）：它的收益是"单面那叠先
               # 出来、先取走"，所以提示改成推荐按钮，而不是"点开始打印会先问"。
               ("达到阈值：建议点下面的「单面文件优先打印」—— 把单面文件排到最前、"
                "捆成一块，打完先取走。" if auto else
                "达到阈值：点「开始打印」会先问要不要拆成两次打。")
               if suggest else "没到阈值：默认一次打完；不想拆可以在那个选项里把阈值调高。"))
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
            logger.debug("单面优先：判定失败", exc_info=True)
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
        if len(simplex) < tab_bundles.MIN_MEMBERS:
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
        new_bid = tab_bundles.new_id(
            tab_bundles.colors_in_use(self._bundles, str(getattr(self, "_current_tab", "") or "")))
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
            sheets, unknown = duplex_stack.estimate_jobs_sheets(
                jobs,
                count_selected=_count_pages_in_range,
                simplex_of=self._job_simplex_pages,
                # pages_of 收的是「单个 job → 实际要打的页列表」，不是 selected_pages
                # 的 (range, total) 两参签名 —— 与攒批入叠 / 攒批列表那两处同一个 lambda，
                # 传错会让「封面单独打印」静默退回整份双面的粗算（31 页混排少算一张纸）。
                pages_of=lambda j: selected_pages(getattr(j, "page_range", "") or "",
                                                  int(getattr(j, "page_count", 0) or 0)),
            )
        except Exception:
            logger.debug("耗纸张数估算失败", exc_info=True)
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
            logger.debug("打印耗时估算失败", exc_info=True)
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
                      % ("≈" if unknown else "", sheets, _format_cn_duration(seconds)))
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
                       % (_format_cn_duration(one_pass), _format_cn_duration(flip),
                          _format_cn_duration(seconds)))
        else:
            tip.append("耗时 ≈ %s（一趟打完）。" % _format_cn_duration(seconds))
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
            cost, _ = calc_cost(job.page_count, job.copies, job.duplex,
                                self._config.simplex_price, self._config.duplex_price,
                                job.page_range, job_simplex_pages(job))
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
            logger.debug(f"资源管理器 /select 失败，回退为打开目录: {e}")
        try:
            os.startfile(os.path.dirname(p))
            return True
        except Exception as e:
            logger.debug(f"打开文件所在目录也失败（{p}）: {e}")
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
                logger.warning(f"用默认程序打开文件失败（{path}）: {e}")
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

    def _selection_jobs(self, jobs, rows) -> list:
        """选区内的任务对象（按行号升序，越界忽略）。"""
        return [jobs[r] for r in rows if 0 <= r < len(jobs)]

    def _job_is_single_page(self, job) -> bool:
        """该任务实际只打 1 页（整份 1 页，或页码范围恰好解析出 1 页）。

        页数未知（page_count=0 且没填范围）不算单页 —— 保持「未知就允许双面」的旧行为，
        交由打印侧按真实页数处理。"""
        return _count_pages_in_range(getattr(job, 'page_range', '') or "",
                                     getattr(job, 'page_count', 0) or 0) == 1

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
        """「双面模式」（长/短边翻转）的可用性：**只有真的选了双面**才可用（2026-10-23 用户反馈）。

        单面打印时纸只有一面，翻转方式没有任何物理意义 —— 旧写法只跟着"选区里有没有图片/单页
        文件"走，于是面板会出现「单面打印 + 长边翻转亮着」这种自相矛盾的状态（用户拿截图报的
        就是这一处）。这里把标签与下拉**一起灰掉**（与图片/单页文件同一个表现：灰着、值不改、
        也不写回），并且**每次「单/双面」切换后都要重算**（见 _auto_apply_edit）。

        返回是否可用，调用方据此决定要不要把下拉的值写回 job（灰着的不写）。
        """
        if not hasattr(self, '_edit_duplex_mode'):
            return False
        if duplex_usable is None:
            duplex_usable = bool(getattr(self, '_duplex_usable', True))
        usable = bool(duplex_usable) and self._edit_duplex.currentIndex() == 0
        label = getattr(self, '_label_duplex_mode', None)
        if label is not None:
            label.setEnabled(usable)
        self._edit_duplex_mode.setEnabled(usable)
        return usable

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
            focus = QApplication.focusWidget()
            if widget is not None and focus is not None:
                editing_range = widget.isAncestorOf(focus)
                if editing_range:
                    keep_range = widget.get_ranges()
            self._on_table_selection()
            if editing_range and widget is not None:
                widget.set_ranges(keep_range)
        except Exception as e:      # 面板刷新失败绝不能把「转换已完成」这件事带崩
            try:
                logger.warning(f"转换完成后面板刷新失败（不影响转换结果）: {e}")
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
        single_page = _count_pages_in_range(job.page_range or "", job.page_count or 0) == 1
        # 整片选区的共用可用性（多选/含图片/含单页 → 见 _selection_traits 说明）
        multi, any_img, any_single = self._selection_traits(jobs, sorted(rows))
        duplex_usable = (not any_img) and (not any_single)
        range_usable = (not multi) and (not any_img)
        # 记下"这份选区到底能不能双面"：双面能力提示（"分两趟打印 · 中途需翻纸"）是讲**打印机**的，
        # 但选中的是图片/单页文件时双面控件整个灰掉、物理上也不会双面 ⇒ 提示跟着收起来，
        # 免得面板一边灰着"单面"一边还写着"分两趟打印"（见 _update_duplex_label）。
        self._duplex_usable = duplex_usable
        # 打印缩放（2026-11-18 用户口径）：没选中文件不可点；只有选中的全是 PDF/Word 才可点
        # —— 图片按原幅面走、表格由 Excel 版式缩放，这两类没有"页面缩放"可调。
        # 注意缩放在物理上是**整批一个值**（合并打印一次 print_pdf），所以按"整片选区都吃
        # 这一项"判：混选（PDF + 图片）时灰着，避免"以为只调了 PDF、其实图片也变了"。
        self._set_scale_edit_enabled(
            (not frozen) and bool(jobs)
            and all(self._job_scale_applies(j) for j in self._selection_jobs(jobs, sorted(rows))))

        # 同步编辑控件
        self._edit_copies.blockSignals(True)
        self._edit_copies.setValue(job.copies)
        self._edit_copies.blockSignals(False)

        self._edit_duplex.blockSignals(True)
        self._edit_duplex.setCurrentIndex(0 if job.duplex == "on" else 1)
        self._edit_duplex.blockSignals(False)

        self._edit_duplex_mode.blockSignals(True)
        self._edit_duplex_mode.setCurrentIndex(0 if job.duplex_mode != "short-edge" else 1)
        self._edit_duplex_mode.blockSignals(False)

        self._edit_page_range.set_total_pages(job.page_count)
        self._edit_page_range.set_ranges(job.page_range)

        # 封面单独打印：勾选态与页列表都跟着选中任务走；控件只在**本选区能选页码范围**时
        # 才可用（多选 ⇒ 页码整体禁用，这里同理）。范围外的单面页交给 simplex_page_set
        # 求交后忽略，所以这里不做任何"超范围"的自动清理（改了范围又能改回来）。
        self._edit_simplex.blockSignals(True)
        self._edit_simplex.setChecked(bool(getattr(job, "simplex_enabled", False)))
        self._edit_simplex.blockSignals(False)
        self._edit_simplex_pages.set_total_pages(job.page_count)
        self._edit_simplex_pages.set_ranges(getattr(job, "simplex_pages", "") or "")
        self._edit_simplex.setEnabled(range_usable and not any_img)
        self._edit_simplex_pages.setVisible(self._edit_simplex.isChecked())
        self._edit_simplex_pages.setEnabled(range_usable and not any_img)

        # 末尾空白页勾选框：检测到才可用；勾选态 = "已经排除过"（有 undo 范围）
        _tail = int(getattr(job, "blank_tail", 0) or 0)
        self._edit_blank_tail.blockSignals(True)
        self._edit_blank_tail.setChecked(getattr(job, "blank_undo_range", None) is not None)
        self._edit_blank_tail.blockSignals(False)
        self._edit_blank_tail.setEnabled(_tail > 0 and range_usable)
        self._edit_blank_tail.setText(
            f"排除末尾空白页（{_tail} 页）" if _tail > 0 else "排除末尾空白页")
        self._edit_blank_tail.setToolTip(
            (f"文件末尾有 {_tail} 页空白（打出来就是白纸）。\n"
             "勾上 = 从本次打印里排掉并重算费用；再点一次恢复。") if _tail > 0 else
            "未检测到末尾空白页（或页数还没分析出来）")

        # 转换引擎：选区里**只要有 Word 文件**就显示三选一（取值 = 选区里第一个 Word 文件的引擎，
        # 改动只作用于 .doc/.docx）；Word 文件之间引擎不一致时**追加**一项「混合（各自保留）」
        # 并选中它（显示真相，且此项不写回 = 保持各自设置）；一个 Word 文件都没有 → 只读标签显示
        # 第一行的实际转换方式（灰）。
        # 为什么不按「第一行」取：第一行可能是图片/PDF（它们根本没有引擎可选），照第一行取会把
        # 面板降成只读标签（选区里的 .docx 明明能选引擎）；更要命的是此时下拉只有那一个标签项，
        # 索引 0 会被当 "word" 写回，把 WPS 排版的文档静默改成 Word（见 _auto_apply_edit 的闸门）。
        sel_jobs = self._selection_jobs(jobs, sorted(rows))
        word_jobs = [j for j in sel_jobs if self._job_is_word(j)]
        if word_jobs:
            engines = {(getattr(j, 'engine', '') or 'word') for j in word_jobs}
            mixed = len(engines) > 1
            items = list(ENGINE_CHOICE_LABELS) + ([ENGINE_MIXED_LABEL] if mixed else [])
            self._edit_engine.blockSignals(True)
            self._edit_engine.clear()
            self._edit_engine.addItems(items)
            self._edit_engine.setCurrentIndex(
                len(items) - 1 if mixed else ENGINE_INDEX_OF.get(word_jobs[0].engine, 0))
            self._edit_engine.blockSignals(False)
            self._edit_engine.setToolTip(ENGINE_MIXED_TIP if mixed else "")
            # 重建 addItems 会把「引擎没装 → 灰掉」的状态冲掉 ⇒ 重建后补一次（可用性结果在
            # converter 里带缓存，重复调用很便宜）
            self._refresh_engine_availability()
        else:
            self._edit_engine.blockSignals(True)
            self._edit_engine.clear()
            self._edit_engine.addItems([_format_engine_label(ext)])
            self._edit_engine.setCurrentIndex(0)
            self._edit_engine.blockSignals(False)
            self._edit_engine.setToolTip("")

        dpi_map = {0: 0, 200: 1, 300: 2, 400: 3, 600: 4}
        self._edit_dpi.blockSignals(True)
        self._edit_dpi.setCurrentIndex(dpi_map.get(job.dpi, 0))
        self._edit_dpi.blockSignals(False)

        # 按文件类型/页数控制参数可用性（判定口径与 _selection_traits 一致 —— 看**整片选区**）：
        # 双面 → 选区里任一文件是图片或单页 → 整体禁用（单页文件双面无意义）；
        # 双面模式 → 上面那条 **且** 面板当前真的选着「双面打印」（单面没有翻转方式可言，
        #            2026-10-23 用户截图反馈；见 _sync_duplex_mode_availability）；
        # 页码范围 → 多选时整体禁用（范围对页数不同的文件没有共同含义）；单张图片也无页码；
        # PDF转换引擎 → 选区里有 Word(doc/docx) 才可用（其余格式走各自转换路径或直接打印）；
        # 图片方向 → 仅图片可用
        self._label_duplex.setEnabled(duplex_usable)
        self._edit_duplex.setEnabled(duplex_usable)
        self._sync_duplex_mode_availability(duplex_usable)
        self._label_range.setEnabled(range_usable)
        self._edit_page_range.setEnabled(range_usable)
        self._label_engine.setEnabled(bool(word_jobs))
        self._edit_engine.setEnabled(bool(word_jobs))
        if not duplex_usable:
            self._edit_duplex.blockSignals(True)
            self._edit_duplex.setCurrentIndex(1)  # 单面（仅显示；控件灰着，不会被写回）
            self._edit_duplex.blockSignals(False)
        if any_img:
            # 图片页码无意义 → 清空范围输入
            self._edit_page_range.blockSignals(True)
            self._edit_page_range.set_ranges("")
            self._edit_page_range.blockSignals(False)

        # 双面能力提示（"分两趟打印 · 中途需翻纸"）跟着选区的可用性收起/恢复 —— 见
        # _update_duplex_label：选中的是图片/单页文件时双面控件整体灰掉，提示不该还挂着。
        self._update_duplex_label()

        # 图片方向（仅图片可用）：auto=自动 / landscape=横向 / portrait=竖向
        img_ori_map = {"auto": 0, "landscape": 1, "portrait": 2}
        self._edit_img_orientation.blockSignals(True)
        self._edit_img_orientation.setCurrentIndex(img_ori_map.get(getattr(job, 'image_orientation', 'auto'), 0))
        self._edit_img_orientation.blockSignals(False)
        self._edit_img_orientation.setEnabled(is_img)
        self._label_img_orientation.setEnabled(is_img)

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
            f"📄 {_soft_wrap_text(shown_name)}\n"
            f"路径: {_soft_wrap_text(shown_path)}"
        )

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
        # 没有选中任务 ⇒ 缩放行也不可点（用户口径：灰着才算对）
        self._set_scale_edit_enabled(False)

    def _sync_edit_enabled(self, enabled: bool):
        """统一启用/禁用编辑面板所有控件。"""
        if not hasattr(self, '_edit_widgets') or not self._edit_widgets:
            return
        for w in self._edit_widgets:
            w.setEnabled(enabled)
        if not enabled:
            self._selected_file_label.setText("(未选中任务)")
            self._set_scale_edit_enabled(False)

    # ── 打印缩放（右侧面板那一行 + 选项菜单对话框，2026-11-18 用户需求）────────
    def _scale_panel_values(self) -> tuple[str, int]:
        """面板两个控件当前值 → 归一后的 (mode, percent)。纯读，不写任何状态。"""
        idx = int(self._edit_scale_mode.currentIndex())
        mode = SCALE_MODE_VALUES[idx] if 0 <= idx < len(SCALE_MODE_VALUES) else SCALE_FIT
        percent = int(self._edit_scale_percent.value())
        return normalize_scale(mode, percent)

    def _sync_scale_edit(self):
        """配置 → 面板（启动、菜单对话框保存后都走这里；屏蔽信号避免回写）。"""
        if not hasattr(self, "_edit_scale_mode"):
            return
        mode, percent = self._config.print_scale()
        idx = SCALE_MODE_VALUES.index(mode) if mode in SCALE_MODE_VALUES else 0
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
        """整行（下拉 + 百分比）的可用性：只有选中 PDF/Word 才可调。"""
        if not hasattr(self, "_edit_scale_mode"):
            return
        self._scale_row_usable = bool(enabled)
        self._label_scale.setEnabled(self._scale_row_usable)
        self._edit_scale_mode.setEnabled(self._scale_row_usable)
        self._sync_scale_percent_state()

    def _sync_scale_percent_state(self):
        """百分比框只在「自定义百分比」档可用；提示行按当前档位讲清这一档会发生什么。"""
        if not hasattr(self, "_edit_scale_mode"):
            return
        usable = bool(getattr(self, "_scale_row_usable", True))
        idx = int(self._edit_scale_mode.currentIndex())
        mode = SCALE_MODE_VALUES[idx] if 0 <= idx < len(SCALE_MODE_VALUES) else SCALE_FIT
        self._edit_scale_percent.setEnabled(usable and mode == SCALE_PERCENT)
        # 通知统一在下面拼成一句：全局设置（下一批生效），表格不吃这一项
        if mode == SCALE_FIT:
            tip = "超出才缩，小页面不放大（默认）"
        elif mode == SCALE_ACTUAL:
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
            self._log(f"🔍 打印缩放已设为：{describe_scale(mode, percent)}（下一批打印生效）")
        except Exception as e:
            # 槽内异常在 PySide6 6.11 会直接崩进程，必须自己兜住
            logger.exception("保存打印缩放失败")
            QMessageBox.warning(self, "打印缩放",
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
            return effective_md_engine(job, opts)
        return normalize_md_engine(opts.get("md_engine"), allow_empty=False)

    def _effective_xlsx_options(self, job) -> dict:
        """该任务实际生效的表格版式（任务自己的 > 全局默认），归一后的完整 dict。"""
        base = self._config.task_options()
        merged = dict(base)
        own = getattr(job, "xlsx_options", {}) or {}
        if isinstance(own, dict):
            for k in list(base.keys()):
                if k in own:
                    merged[k] = own[k]
        return normalize_task_options(merged)

    def _xlsx_panel_values(self) -> dict:
        """面板控件当前值 → 表格引擎认的那一组键（纯读，不写任何状态）。

        与 `printer_config.task_options_to_print_options` 同一套键名（15 个，含 `worksheet`
        与 2026-11-06 重新加回的 `selection`），这样写进 `job.xlsx_options` 的东西能原样喂给
        `export_to_pdf(print_options=...)`。
        """
        margins = {}
        for key, sp in (getattr(self, "_xlsx_margins", None) or {}).items():
            margins[key] = round(float(sp.value()), 2)
        print_range = XLSX_RANGE_VALUES[
            _index_of(XLSX_RANGE_LABELS, self._xlsx_range.currentText())]
        opts = {
            "paper": self._xlsx_paper.currentText().strip() or DEFAULT_PAPER_SIZE,
            "orientation": ORIENTATION_VALUES[
                _index_of(ORIENTATION_LABELS, self._xlsx_orientation.currentText())],
            "header_cm": round(float(self._xlsx_header.value()), 2),
            "footer_cm": round(float(self._xlsx_footer.value()), 2),
            "center_h": bool(self._xlsx_center_h.isChecked()),
            "center_v": bool(self._xlsx_center_v.isChecked()),
            "fit": FIT_VALUES[_index_of(FIT_LABELS, self._xlsx_fit.currentText())],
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
        return task_options_to_print_options(opts)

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
                logger.debug(f"表格版式：读取工作表名失败（{fp}）: {e}")
        stale = bool(wanted) and wanted not in names
        combo.blockSignals(True)                 # 只展示，不触发写回
        try:
            combo.clear()
            combo.addItem(XLSX_WORKSHEET_FOLLOW_LABEL, "")
            for name in names:
                combo.addItem(name, name)
            if stale:
                combo.addItem(f"{wanted}（文件里已没有这张表）", wanted)
            idx = combo.findData(wanted) if wanted else 0
            combo.setCurrentIndex(idx if idx >= 0 else 0)
        finally:
            combo.blockSignals(False)

    def _sync_xlsx_scale_enabled(self):
        """「自定义缩放」只在缩放方式选「无缩放」时可用（其余档位百分比没有意义）。"""
        try:
            _scale = getattr(self, "_xlsx_scale", None)
            if _scale is None:
                return
            _fit_none = (self._xlsx_fit.currentIndex() == 0)   # FIT_VALUES[0] == "none"
            # 面板整体被灰掉（冻结标签页 / 没有表格选中）时，缩放也不能单独亮着
            _panel_on = bool(getattr(self, "_xlsx_panel_shown", False)
                             and self._xlsx_fit.isEnabled())
            _scale.setEnabled(_fit_none and _panel_on)
        except Exception:
            logger.debug("表格版式：自定义缩放可用性刷新失败", exc_info=True)

    def _on_xlsx_fit_changed(self, *_args):
        """缩放方式切换 → 自定义百分比的可用性跟着变，再把面板值落到任务上。"""
        try:
            self._sync_xlsx_scale_enabled()
        except Exception:
            logger.debug("表格版式：缩放联动失败", exc_info=True)
        self._auto_apply_edit()

    def _sync_xlsx_selection_enabled(self):
        """「选定区域」地址框只在打印范围选「选定区域」时可用（其余档位它没有意义）。"""
        try:
            edit = getattr(self, "_xlsx_selection", None)
            if edit is None:
                return
            _is_selection = (self._xlsx_range.currentIndex()
                             == _index_of(XLSX_RANGE_VALUES, "selection"))
            # 面板整体被灰掉（冻结标签页 / 没有表格选中）时，地址框也不能单独亮着
            _panel_on = bool(getattr(self, "_xlsx_panel_shown", False)
                             and self._xlsx_range.isEnabled())
            edit.setEnabled(_is_selection and _panel_on)
            self._mark_xlsx_selection_state()
        except Exception:
            logger.debug("表格版式：选定区域可用性刷新失败", exc_info=True)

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
            logger.debug(f"表格版式：读取默认选定区域失败: {e}")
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
            logger.debug("表格版式：选定区域预填失败", exc_info=True)
            return False

    def _on_xlsx_range_changed(self, *_args):
        """打印范围切换 → 选定区域地址框的可用性跟着变，再把面板值落到任务上。"""
        try:
            self._sync_xlsx_selection_enabled()
        except Exception:
            logger.debug("表格版式：打印范围联动失败", exc_info=True)
        # 切到「选定区域」且框还空着 → 预填文件自己的默认区域（2026-11-07 用户要求）。
        # 必须在 _auto_apply_edit 之前：填进去的值要和这一轮其它面板值一起写进任务，
        # 否则会先落一次空 selection（白清缓存、白重渲染），再补一次带地址的。
        try:
            if self._xlsx_range.currentIndex() == _index_of(XLSX_RANGE_VALUES, "selection"):
                self._prefill_xlsx_selection()
        except Exception:
            logger.debug("表格版式：选定区域预填失败", exc_info=True)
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
            logger.debug("表格版式：选定区域地址校验提示失败", exc_info=True)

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
                            logger.debug("重画待应用行失败", exc_info=True)
                self._log(f"⟳ 已回到默认版式（{len(_changed)} 个表格待重新导出）："
                          f"点「⟳ 应用并重新转换」或直接开始打印")
        except Exception as e:
            logger.debug(f"表格版式：恢复默认失败: {e}", exc_info=True)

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
            logger.debug(f"表格版式：重新转换失败: {e}", exc_info=True)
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
                _index_of(PAPER_SIZES, str(opts.get("paper", DEFAULT_PAPER_SIZE))))
            self._xlsx_paper.blockSignals(False)
            self._xlsx_orientation.blockSignals(True)
            self._xlsx_orientation.setCurrentIndex(
                _index_of(ORIENTATION_VALUES, str(opts.get("orientation", "portrait"))))
            self._xlsx_orientation.blockSignals(False)
            self._xlsx_center_h.blockSignals(True)
            self._xlsx_center_h.setChecked(bool(opts.get("center_h", True)))
            self._xlsx_center_h.blockSignals(False)
            self._xlsx_center_v.blockSignals(True)
            self._xlsx_center_v.setChecked(bool(opts.get("center_v", False)))
            self._xlsx_center_v.blockSignals(False)
            self._xlsx_fit.blockSignals(True)
            self._xlsx_fit.setCurrentIndex(_index_of(FIT_VALUES, str(opts.get("fit", "cols"))))
            self._xlsx_fit.blockSignals(False)
            self._xlsx_scale.blockSignals(True)
            self._xlsx_scale.setValue(int(max(10, min(400, int(opts.get("scale", 100) or 100)))))
            self._xlsx_scale.blockSignals(False)
            self._xlsx_range.blockSignals(True)
            self._xlsx_range.setCurrentIndex(
                _index_of(XLSX_RANGE_VALUES, str(opts.get("print_range", "active"))))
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
            if _enable:
                self._sync_xlsx_scale_enabled()
                self._sync_xlsx_selection_enabled()
        except Exception as e:
            logger.debug(f"表格版式面板同步失败: {e}", exc_info=True)

    # ── 演示文稿版式面板（2026-12 用户需求：打印板式与讲义配置）────────────────
    # 与表格版式同一套范式：面板只收集参数，真正的导出由 ppt_printer 在**临时副本**上做，
    # 用户源文件一个字节都不动；任务自己的 ppt_options 为空 = 跟随全局默认。
    def _job_is_presentation(self, job) -> bool:
        """该任务是不是演示文稿文件（.ppt/.pptx）。"""
        fp = getattr(job, "file_path", "") or ""
        return os.path.splitext(fp)[1].lower() in (".ppt", ".pptx")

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
                if k in PPT_OPTION_KEYS:
                    merged["ppt_" + k] = v
        return normalize_task_options(merged)

    def _ppt_panel_values(self) -> dict:
        """面板控件当前值 → ppt_printer 认的那一组键（纯读，不写任何状态）。"""
        layout = PPT_LAYOUT_VALUES[
            _index_of(PPT_LAYOUT_LABELS, self._ppt_layout.currentText())]
        spp = PPT_SLIDES_PER_PAGE_VALUES[_index_of(
            PPT_SLIDES_PER_PAGE_LABELS, self._ppt_spp.currentText())]
        order = PPT_ORDER_VALUES[_index_of(PPT_ORDER_LABELS, self._ppt_order.currentText())]
        return {
            "layout": layout,
            "slides_per_page": int(spp),
            "handout_order": order,
            "frame_slides": bool(self._ppt_frame.isChecked()),
            "print_hidden": bool(self._ppt_hidden.isChecked()),
        }

    def _sync_ppt_controls(self):
        """版式联动：每页张数 / 讲义顺序只在「讲义」时可用；加框/隐藏页在「大纲」时无意义。

        灰掉的控件**不写回**由 `_auto_apply_edit` 保证：它读的是整个面板值，但这些键在
        当前 layout 下不参与选项签名/导出，写回也不会改变实际生效的版式。
        """
        try:
            layout = PPT_LAYOUT_VALUES[
                _index_of(PPT_LAYOUT_LABELS, self._ppt_layout.currentText())]
            _panel_on = bool(getattr(self, "_ppt_panel_shown", False)
                             and self._ppt_layout.isEnabled())
            self._ppt_spp.setEnabled(_panel_on and layout == "handouts")
            self._ppt_order.setEnabled(_panel_on and layout == "handouts")
            self._ppt_frame.setEnabled(
                _panel_on and layout in ("slides", "handouts", "notes"))
            self._ppt_hidden.setEnabled(
                _panel_on and layout in ("slides", "handouts", "notes"))
        except Exception:
            logger.debug("演示文稿版式：联动刷新失败", exc_info=True)

    def _on_ppt_layout_changed(self, *_args):
        """打印内容切换 → 讲义相关控件的可用性跟着变，再把面板值落到任务上。"""
        try:
            self._sync_ppt_controls()
        except Exception:
            logger.debug("演示文稿版式：联动失败", exc_info=True)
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
                            logger.debug("重画待应用行失败", exc_info=True)
                self._log(f"⟳ 已回到默认演示文稿版式（{len(_changed)} 个待重新导出）："
                          f"点「⟳ 应用并重新转换」或直接开始打印")
        except Exception as e:
            logger.debug(f"演示文稿版式：恢复默认失败: {e}", exc_info=True)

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
            logger.debug(f"演示文稿版式：重新转换失败: {e}", exc_info=True)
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
            self._ppt_layout.blockSignals(True)
            self._ppt_layout.setCurrentIndex(
                _index_of(PPT_LAYOUT_VALUES, str(opts.get("ppt_layout", "slides"))))
            self._ppt_layout.blockSignals(False)
            self._ppt_spp.blockSignals(True)
            self._ppt_spp.setCurrentIndex(_index_of(
                PPT_SLIDES_PER_PAGE_VALUES, int(opts.get("ppt_slides_per_page") or 4)))
            self._ppt_spp.blockSignals(False)
            self._ppt_order.blockSignals(True)
            self._ppt_order.setCurrentIndex(_index_of(
                PPT_ORDER_VALUES, str(opts.get("ppt_handout_order", "horizontal"))))
            self._ppt_order.blockSignals(False)
            self._ppt_frame.blockSignals(True)
            self._ppt_frame.setChecked(bool(opts.get("ppt_frame_slides", False)))
            self._ppt_frame.blockSignals(False)
            self._ppt_hidden.blockSignals(True)
            self._ppt_hidden.setChecked(bool(opts.get("ppt_print_hidden", False)))
            self._ppt_hidden.blockSignals(False)
            _enable = not frozen
            for w in (getattr(self, "_ppt_widgets", None) or []):
                w.setEnabled(_enable)
            if _enable:
                self._sync_ppt_controls()
        except Exception as e:
            logger.debug(f"演示文稿版式面板同步失败: {e}", exc_info=True)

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
        img_ori = {0: "auto", 1: "landscape", 2: "portrait"}.get(
            self._edit_img_orientation.currentIndex(), "auto")
        ranges_valid = self._edit_page_range.is_valid()
        ranges_str = ",".join(
            inp.text().strip() for inp in self._edit_page_range._inputs
            if inp.text().strip()) if ranges_valid else ""
        engine = ENGINE_BY_INDEX.get(self._edit_engine.currentIndex())   # None = 混合项/只读标签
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
        xlsx_default = task_options_to_print_options(self._config.task_options())
        # 演示文稿版式（2026-12）：与表格同一规则 —— 面板显示且没被灰掉时才读。
        _ppt_visible = bool(getattr(self, "_ppt_panel_shown", False))
        ppt_new = self._ppt_panel_values() if _ppt_visible else None
        ppt_default = task_options_to_ppt_options(self._config.task_options())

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
        # 提示行（分两趟打印 · 中途需翻纸）同理随「单/双面」收起/恢复
        self._update_duplex_label()
        range_editable = not multi
        # 封面单独打印的可用性与「页码范围」同口径（多选禁用），另加"含图片禁用"
        simplex_editable = range_editable and not any_img and self._edit_simplex.isEnabled()
        # 引擎：只有下拉**真的停在某个具体引擎**（Word/WPS/LibreOffice）且选区里有 Word 文件时
        # 才写回。「混合（各自保留）」项与只读标签（索引 0 的「图片渲染/直接打印」）都不写 ——
        # 后者若照索引 0 映射成 "word"，改个「份数」就把 WPS 文档静默改成 Word 渲染（串版）。
        engine_editable = (engine is not None
                           and any(self._job_is_word(j)
                                   for j in self._selection_jobs(jobs, rows)))
        for row in rows:
            if row >= len(jobs):
                continue
            job = jobs[row]
            applied.append(row)

            job.copies = copies

            # 页码范围（RangeListWidget 仅校验通过才发 rangesChanged；
            # 此处再校验一次，非法输入时不写入，保留原值，避免被其他控件联动覆盖）
            if ranges_valid and range_editable:
                job.page_range = ranges_str

            # 图片/单页文件：双面无意义，固定单面（避免被禁用的双面控件残留值误写）
            # 单页判定含范围选 1 页（多页文件手动选 1 页 → 双面物理上即单面输出）。
            # ⚠ 必须读**刚写入的** page_range：旧写法先算 single_page 再写范围，于是
            # 「多页文件把范围改成 1 页」这一次不归一化 ⇒ 同一行同时写着「页数 1 页」和
            # 「双面(长边)」，要等转换/开打才纠正（2026-10-27 现场 HN20261027-0012）。
            is_img = bool(job.file_path) and os.path.splitext(job.file_path)[1].lower() in self.IMAGE_EXTS
            single_page = _count_pages_in_range(job.page_range or "", job.page_count or 0) == 1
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

            # 引擎（仅 Word 文件有意义；其余格式引擎显示为转换方式，不写回 job.engine）
            is_word = os.path.splitext(job.file_path)[1].lower() in (".doc", ".docx", ".wps", ".rtf") if job.file_path else False
            if is_word and engine_editable:
                if (job.engine or "") != engine:
                    # 引擎换了 ⇒ 已转好的 PDF 是旧引擎的产物，必须作废重转（见下方方法）
                    engine_switched.append((row, job.engine or ""))
                job.engine = engine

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
                _before = task_options_to_print_options(self._effective_xlsx_options(job))
                job.xlsx_options = {} if xlsx_new == xlsx_default else dict(xlsx_new)
                _after = task_options_to_print_options(self._effective_xlsx_options(job))
                if _after != _before:
                    job.render_dirty = True
            # 演示文稿版式：只写演示文稿文件；值等于全局默认 ⇒ 存 {}（继续跟随默认）；
            # 版式真的变了 ⇒ 只置 render_dirty，等「⟳ 应用并重新转换」或打印前闸门重导。
            if ppt_new is not None and self._job_is_presentation(job):
                _before = task_options_to_ppt_options(self._effective_ppt_options(job))
                job.ppt_options = {} if ppt_new == ppt_default else dict(ppt_new)
                _after = task_options_to_ppt_options(self._effective_ppt_options(job))
                if _after != _before:
                    job.render_dirty = True

        # 更新表格行显示：**整行重画**（份数/单双面/页码范围/引擎/费用）。
        # 只调 _recalc_row_cost() 会留下「面板 2 份、表格 1 份」的错位（2026-10 现场报的 bug）；
        # 也不能整表 _rebuild_table()：那会清掉选区，多选连点几下「+」就断在第二次。
        for row in applied:
            self._fill_table_row(row, jobs[row])
        self._update_total_cost()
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
        QTimer.singleShot(0, self._flush_render_reconvert)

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
            logger.debug("按新渲染参数重转失败", exc_info=True)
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
                        logger.debug("重画待重转行失败", exc_info=True)
                _from_cloud = job_is_from_cloud(job)
                try:
                    self._start_convert_worker(
                        row, path, self._resolve_engine(job),
                        tab_key=tab_key,
                        from_cloud=_from_cloud,
                        allow_cloud_com=bool(_from_cloud and self._cloud_com_allowed(job)),
                    )
                except Exception:
                    logger.debug("按新参数重转启动失败: %s", path, exc_info=True)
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
                logger.warning("版式待应用但行号对不上，已忽略: %s",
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
            logger.debug("续上被拦下的打印失败", exc_info=True)

    def _restore_start_button(self) -> None:
        """把「⏳ 正在按新参数转换…」恢复成标签页该有的文案/可用性（冻结、排队都算进去）。"""
        try:
            self._refresh_tab_display()
        except (AttributeError, RuntimeError):
            pass
        except Exception:
            logger.debug("恢复开始打印按钮失败", exc_info=True)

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
        labels = {"word": "Word", "wps": "WPS", "libreoffice": "LibreOffice"}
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
                logger.debug("引擎切换后重画行失败", exc_info=True)
            # ③ 按新引擎重转（云端任务能不能用 Office COM 仍由 ConvertWorker 内的 S1-04 闸门判定）
            _from_cloud = job_is_from_cloud(job)
            try:
                self._start_convert_worker(
                    row, path, new_engine, tab_key=self._current_tab,
                    from_cloud=_from_cloud,
                    allow_cloud_com=bool(_from_cloud and self._cloud_com_allowed(job)))
                started += 1
            except Exception:
                logger.debug("引擎切换后重新转换启动失败: %s", path, exc_info=True)
                self._log(f"⚠ 切换引擎后重新转换失败: {os.path.basename(path)}")
        if started:
            try:
                self._update_total_cost()
            except Exception:
                logger.debug("重转后刷新合计失败", exc_info=True)
            _names = "/".join(sorted({labels.get(self._resolve_engine(jobs[r]), "?")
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
        _same_key = True
        if _md5:
            try:
                _expected = pdf_cache_key(
                    _md5,
                    getattr(job, "image_orientation", "auto") or "",
                    cache_engine_for(getattr(job, "file_path", "") or "", new_engine,
                                     self._effective_md_engine(job))) + ".pdf"
                _same_key = (os.path.normcase(os.path.basename(cached))
                             == os.path.normcase(_expected))
            except Exception:
                _same_key = True
        if not _same_key:
            job.cached_pdf = ""
            return False
        logger.debug("引擎切换（%s→%s）：删除旧引擎产物 %s",
                     old_engine or "?", new_engine, os.path.basename(cached))
        return self._purge_job_pdf_cache(job)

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

    # ──────── 顺序/集合/选中的诊断日志（2026-12-02）────────
    # 现场排查「打印顺序不对 / 集合被劈开 / 选中的到底是哪几个文件」时，只看 GUI 日志
    # 分不清行号与前后变化，所以这里统一写 `[顺序]` 前缀，**只落文件**
    # （%APPDATA%\HN打印工具\logs\YYYY-MM-DD.log）：一次多选会连发十几条，塞进面板
    # 会把真正的错误顶上去。任何一条日志失败都不许影响排序/选中本身。
    _ORDER_DBG_MAX_ITEMS = 20

    def _order_dbg(self, msg: str) -> None:
        """写一条顺序诊断日志（`[顺序]` 前缀，只进文件，不进 GUI 面板）。"""
        try:
            self._file_logger.info(f"[顺序] {msg}")
        except Exception:
            pass        # 诊断日志绝不能让排序/选中本身失败

    @staticmethod
    def _order_dbg_name(job) -> str:
        """诊断日志里的文件名（显示名优先，空则路径基名）。"""
        try:
            return (str(getattr(job, "display_name", "") or "").strip()
                    or os.path.basename(str(getattr(job, "file_path", "") or ""))
                    or "未命名")
        except Exception:
            return "未命名"

    def _order_dbg_item(self, job, row: int) -> str:
        """`第N行「名字」〔集合 b-xxx〕`（行号 1-based，给操作员看的行号）。"""
        bid = self._bundle_bid(job)
        return (f"第{int(row) + 1}行「{self._order_dbg_name(job)}」"
                + (f"〔集合 {bid}〕" if bid else ""))

    def _order_dbg_join(self, items) -> str:
        """把若干项拼成一行；过多时截断（全选 100 个文件也不至于刷出整屏）。"""
        items = list(items or ())
        if not items:
            return "（无）"
        cap = int(self._ORDER_DBG_MAX_ITEMS)
        text = "；".join(items[:cap])
        if len(items) > cap:
            text += f"；…（共 {len(items)} 项）"
        return text

    def _order_dbg_selection_snapshot(self) -> list:
        """当前选中的 `[(id(job), row, name, bundle_id)]`（行号升序）。"""
        try:
            jobs = self._get_current_jobs()
            rows = self._selected_rows()
        except Exception:
            return []
        out = []
        for r in rows:
            if 0 <= r < len(jobs):
                job = jobs[r]
                out.append((id(job), r, self._order_dbg_name(job), self._bundle_bid(job)))
        return out

    def _order_dbg_note_selection(self) -> None:
        """记下"此刻的选中"作为下一次比较的基线（不写日志）。"""
        try:
            self._order_dbg_prev_sel = self._order_dbg_selection_snapshot()
        except Exception:
            self._order_dbg_prev_sel = None

    def _order_dbg_restored(self, wanted) -> None:
        """记录一次「重建/移动后恢复选中」的结果（选中跟随文件，行号可能已经变了）。"""
        try:
            wanted = set(wanted or ())
            if not wanted:
                return
            jobs = self._get_current_jobs()
            rows = self._selected_rows()
            got = [self._order_dbg_item(jobs[r], r) for r in rows if 0 <= r < len(jobs)]
            self._order_dbg(f"恢复选中 标签页={self._current_tab} "
                            f"要求{len(wanted)}个 实际{len(got)}个："
                            f"{self._order_dbg_join(got)}")
        except Exception:
            logger.debug("顺序日志：恢复选中记录失败", exc_info=True)

    def _order_dbg_selection_event(self, *_args) -> None:
        """选中/取消选中事件（挂在 `selectionChanged` 上的独立诊断槽）。

        只记录「这次操作变了什么」：新增了哪几个文件（第几行）、取消了哪几个、
        当前选区是哪几个、以及**还选着的文件行号有没有变**（重建/移动后）。
        """
        try:
            if int(getattr(self, "_order_dbg_suppress", 0) or 0) > 0:
                return              # 表格重建/恢复选中的瞬态事件：压掉
            cur = self._order_dbg_selection_snapshot()
            prev = getattr(self, "_order_dbg_prev_sel", None)
            self._order_dbg_prev_sel = cur
            if prev is None:
                return              # 启动后第一次：只建基线，不刷"新增全部"
            prev_by_id = {item[0]: item for item in prev}
            cur_by_id = {item[0]: item for item in cur}
            added = [item for jid, item in cur_by_id.items() if jid not in prev_by_id]
            removed = [item for jid, item in prev_by_id.items() if jid not in cur_by_id]
            moved = []
            for jid, item in cur_by_id.items():
                old = prev_by_id.get(jid)
                if old is not None and int(old[1]) != int(item[1]):
                    moved.append(f"「{item[2]}」第{int(old[1]) + 1}行→第{int(item[1]) + 1}行")
            if not added and not removed and not moved:
                return
            try:
                total = len(self._get_current_jobs())
            except Exception:
                total = 0
            parts = [f"选中变更 标签页={self._current_tab} 已选{len(cur)}/{total}个"]
            if added:
                parts.append("选中：" + self._order_dbg_join(
                    [f"第{int(item[1]) + 1}行「{item[2]}」"
                     + (f"〔集合 {item[3]}〕" if item[3] else "") for item in added]))
            if removed:
                parts.append("取消：" + self._order_dbg_join(
                    [f"第{int(item[1]) + 1}行「{item[2]}」"
                     + (f"〔集合 {item[3]}〕" if item[3] else "") for item in removed]))
            if moved:
                parts.append("位置变化：" + self._order_dbg_join(moved))
            if cur:
                parts.append("当前：" + self._order_dbg_join(
                    [f"第{int(item[1]) + 1}行「{item[2]}」"
                     + (f"〔集合 {item[3]}〕" if item[3] else "") for item in cur]))
            self._order_dbg(" | ".join(parts))
        except Exception:
            logger.debug("顺序日志：选中事件记录失败", exc_info=True)

    def _order_dbg_bundles(self, jobs, tab_key: str = "") -> None:
        """把每个集合的成员行号/名字/是否连续写进日志（不连续 = 集合已被劈开）。"""
        try:
            where = (f"标签页={tab_key} " if tab_key else "")
            groups: dict = {}
            for i, job in enumerate(jobs or ()):
                bid = self._bundle_bid(job)
                if bid:
                    groups.setdefault(bid, []).append((i, job))
            for bid, members in groups.items():
                rows = [int(i) for i, _j in members]
                contiguous = (rows[-1] - rows[0] + 1 == len(rows)) if rows else True
                names = "、".join(f"「{self._order_dbg_name(j)}」" for _i, j in members)
                self._order_dbg(
                    f"  集合 {where}{bid}：第{rows[0] + 1}-{rows[-1] + 1}行 {len(rows)}个 {names}"
                    + ("" if contiguous else " ⚠ 不连续（集合已被劈开）"))
        except Exception:
            logger.debug("顺序日志：集合检查失败", exc_info=True)

    def _order_dbg_print_plan(self, jobs, tab_key: str, note: str = "") -> None:
        """打印开始前把「这一单按什么顺序打」逐行写进日志（纸序问题的第一现场）。"""
        try:
            jobs = list(jobs or ())
            self._order_dbg(f"开始打印 标签页={tab_key} 文件数={len(jobs)}"
                            + (f" {note}" if note else ""))
            for pos, job in enumerate(jobs, 1):
                dup = str(getattr(job, "duplex", "off") or "off")
                dup_txt = "双面" if dup != "off" else "单面"
                rng = str(getattr(job, "page_range", "") or "") or "全部"
                bid = self._bundle_bid(job)
                self._order_dbg(
                    f"  {pos}. 「{self._order_dbg_name(job)}」 页数={job.page_count} "
                    f"份数={job.copies} 范围={rng} {dup_txt}"
                    + (f" 集合={bid}" if bid else ""))
            self._order_dbg_bundles(jobs)
        except Exception:
            logger.debug("顺序日志：打印计划记录失败", exc_info=True)

    def _order_dbg_table_changed(self, prev) -> None:
        """表格重建后核对：同一标签页的文件顺序有没有变（变了就是"文件位置变化"）。"""
        try:
            if not prev:
                return
            key = str(getattr(self, "_current_tab", "") or "")
            if str(prev[0] or "") != key:
                return              # 换标签页不是"顺序变化"
            old = list(prev[1] or ())
            jobs = list(self._get_current_jobs() or ())
            old_ids = [id(j) for j in old]
            new_ids = [id(j) for j in jobs]
            if old_ids == new_ids:
                return
            old_set = set(old_ids)
            new_set = set(new_ids)
            added = [self._order_dbg_item(j, i) for i, j in enumerate(jobs)
                     if id(j) not in old_set]
            removed = [self._order_dbg_item(j, i) for i, j in enumerate(old)
                       if id(j) not in new_set]
            common = old_set & new_set
            moved = []
            old_pos = {jid: i for i, jid in enumerate(old_ids)}
            for i, job in enumerate(jobs):
                jid = id(job)
                if jid in common and old_pos.get(jid) != i:
                    moved.append(f"「{self._order_dbg_name(job)}」"
                                 f"第{old_pos[jid] + 1}行→第{i + 1}行")
            if not added and not removed and not moved:
                return
            where = ""
            try:
                import traceback
                frames = traceback.extract_stack(limit=8)
                if len(frames) >= 3:
                    fr = frames[-3]
                    where = f"{os.path.basename(fr.filename)}:{fr.lineno} {fr.name}"
            except Exception:
                pass
            parts = [f"表格重建 标签页={key} 顺序变化 {len(old)}→{len(jobs)}个"
                     + (f"（{where}）" if where else "")]
            if added:
                parts.append("新增：" + self._order_dbg_join(added))
            if removed:
                parts.append("移除：" + self._order_dbg_join(removed))
            if moved:
                parts.append("位置变化：" + self._order_dbg_join(moved))
            self._order_dbg(" | ".join(parts))
        except Exception:
            logger.debug("顺序日志：表格重建审计失败", exc_info=True)

    # ──────── 文件顺序：拖动 / 右键 / Ctrl+↑↓ / 撤销（Phase 1，2026-12-01）────────
    def _reorder_block_reason(self) -> str:
        """整页此刻能不能改顺序；返回空串 = 可以（拒绝原因直接给操作员看）。

        口径来自 docs/开发计划_文件排序与捆绑集合_2026-12-01.md §0.2：
        「打印中 / 排队中 / 冻结 / 云端单：整页禁止排序与捆绑」，与"已锁定不可编辑"同一条。
        云端单另有一条硬理由（§0.1.11）：顺序与集合在移动端定稿，本地改了这里也不会
        回写云端，两边立刻分叉 —— Phase 5 接通一致性之前一律只读。
        """
        key = str(self._current_tab or "")
        tab = self._config.tabs.get(key)
        if tab is None:
            return "当前没有打开的标签页"
        if bool(getattr(tab, "frozen", False)):
            return "这一单已经锁定（已提交打印），顺序是订单快照"
        if str(getattr(self, "_printing_tab_key", "") or "") == key:
            return "这一单正在打印"
        try:
            if self._queue_index_of_tab(key) > 0:
                return "这一单已经在打印队列里排队"
        except Exception:
            pass
        jobs = list(getattr(tab, "jobs", []) or [])
        # 「云端单」：任一文件来自云端（task_id/order_id 非 0）。
        # 为什么整页禁而不是只禁那几行：打印顺序是一整页的事，剩下几行挪来挪去也改不了
        # 云端那一单的纸序，只会让人以为"排了却没生效"。
        if any(int(getattr(j, "task_id", 0) or 0) > 0
               or int(getattr(j, "order_id", 0) or 0) > 0 for j in jobs):
            return "云端订单的顺序在移动端定稿，本地不能改"
        try:
            if getattr(self, "_staging_worker", None) is not None:
                return "文件还在添加中，等加完再排"
        except Exception:
            pass
        return ""

    @staticmethod
    def _move_jobs(jobs, selected_ids, target_index):
        """把选中块整体挪到 `target_index`（**按原列表下标**解释 = 插到该下标那个文件之前）。

        规则见 docs/开发计划_文件排序与捆绑集合_2026-12-01.md §0.1.3：

          · 不连续选中先按现有顺序聚合成**一整块**（块内相对顺序不变），再整体挪；
          · 落点落在块内部 ⇒ 结果把块插回原位（块永远不被拆开、永远不移出块外）；
          · `target_index` 按原列表下标理解（0 = 最顶，len(jobs) = 最底），内部扣掉
            "本来就排在落点之前的选中项"，再插进"移除选中后"的列表。

        入参一律不改，返回新列表；`selected_ids` 为空/找不到时原样返回（`list()` 副本）。

        2026-12-01 Phase 2（集合）：集合是**整体**，这里再加两条：
          · 选中了集合里任意一个成员 ⇒ 同集合的成员一起走（`bundle_id` 相同即同组）；
          · 落点若落在**别的**集合中间 ⇒ 顶到那个集合之后（绝不把别人的集合劈成两段）。
        """
        selected_ids = set(selected_ids or ())
        items = list(jobs or [])
        # 先把选区扩成"整集合"
        _bids = {str(getattr(j, "bundle_id", "") or "") for j in items if id(j) in selected_ids}
        _bids.discard("")
        if _bids:
            selected_ids |= {id(j) for j in items
                             if str(getattr(j, "bundle_id", "") or "") in _bids}
        idx = [i for i, j in enumerate(items) if id(j) in selected_ids]
        if not idx:
            return items
        picked = set(idx)
        block = [items[i] for i in idx]
        rest = [j for i, j in enumerate(items) if i not in picked]
        try:
            tgt = int(target_index)
        except (TypeError, ValueError):
            tgt = 0
        tgt = max(0, min(tgt, len(items)))
        # 落点落在别的集合内部 ⇒ 顶到那个集合之后
        for _bid in {str(getattr(j, "bundle_id", "") or "") for j in items} - _bids - {""}:
            _pos = [i for i, j in enumerate(items)
                    if str(getattr(j, "bundle_id", "") or "") == _bid]
            if _pos and _pos[0] < tgt <= _pos[-1]:
                tgt = _pos[-1] + 1
        tgt = max(0, min(tgt, len(items)))
        pos = tgt - sum(1 for i in idx if i < tgt)
        pos = max(0, min(pos, len(rest)))
        return rest[:pos] + block + rest[pos:]

    def _apply_job_order(self, new_jobs, kind: str = "order", before=None,
                         record: bool = True, source: str = "") -> bool:
        """把排好的新顺序落地（**唯一入口**：拖动 / 右键 / Ctrl+↑↓ / 撤销都走这里）。

        校验只允许"同一批对象换顺序"：长度或成员只要变了一个，就拒绝并记日志 ——
        排序代码算错绝不能顺手把文件列表改了（列表丢了就再也找不回来）。
        `source` 只进诊断日志（"这次是谁改的顺序"），不影响任何行为。
        """
        src = str(source or "")
        tab = self._config.tabs.get(self._current_tab)
        if tab is None:
            return False
        old = list(getattr(tab, "jobs", []) or [])
        new_jobs = [j for j in (new_jobs or []) if j is not None]
        if len(new_jobs) != len(old) or {id(j) for j in new_jobs} != {id(j) for j in old}:
            self._log("⚠ 排序结果与当前文件列表对不上，已忽略（列表没有改动）")
            old_set = {id(j) for j in old}
            new_set = {id(j) for j in new_jobs}
            missing = [self._order_dbg_name(j) for j in old if id(j) not in new_set]
            extra = [self._order_dbg_name(j) for j in new_jobs if id(j) not in old_set]
            self._order_dbg(
                f"排序被拒 方式={src or '未知'} 类型={kind} "
                f"结果{len(new_jobs)}个/当前{len(old)}个 | "
                f"少了：{self._order_dbg_join(missing)} | "
                f"多了：{self._order_dbg_join(extra)}")
            return False
        before_ids = [id(j) for j in (old if before is None else before)]
        after_ids = [id(j) for j in new_jobs]
        if before_ids == after_ids:
            self._order_dbg(f"排序请求 方式={src or '未知'} 类型={kind} "
                            f"顺序未变化（文件数 {len(old)}）")
            return False        # 顺序没变：不写配置、不记历史（否则 Ctrl+Z 要按很多下才动）
        old_pos = {id(j): i for i, j in enumerate(old)}
        keep = {id(j) for j in self._selected_jobs()}
        self._set_current_jobs(list(new_jobs))
        self._rebuild_table()
        self._restore_selection(keep)
        self._update_total_cost()
        self._sync_edit_enabled(bool(keep))
        # ── 诊断日志：改了谁、从哪里到哪里、选中的文件跟着落到哪一行 ──
        moved = [f"「{self._order_dbg_name(j)}」第{old_pos[id(j)] + 1}行→第{i + 1}行"
                 for i, j in enumerate(new_jobs) if old_pos.get(id(j)) != i]
        self._order_dbg(f"排序落地 方式={src or '未知'} 类型={kind} "
                        f"文件数={len(new_jobs)} 标签页={self._current_tab}")
        self._order_dbg("  位置变化：" + self._order_dbg_join(moved))
        kept = [self._order_dbg_item(j, i) for i, j in enumerate(new_jobs)
                if id(j) in keep]
        if kept:
            self._order_dbg("  选中随文件：" + self._order_dbg_join(kept))
        self._order_dbg_bundles(new_jobs)
        if record:
            self._push_edit_history({"action": str(kind or "order"),
                                     "tab": str(self._current_tab),
                                     "tab_obj": tab,
                                     "jobs": list(new_jobs),
                                     "order_before": before_ids,
                                     "order_after": after_ids})
        return True

    def _move_selected_block(self, delta: int) -> bool:
        """选中块整体上移 / 下移一格（右键「⬆ 上移 / ⬇ 下移」与 Ctrl+↑↓ 同一个落点）。"""
        reason = self._reorder_block_reason()
        if reason:
            self._log(f"↕ 不能调整顺序：{reason}")
            return False
        rows = self._selected_rows()
        if not rows:
            self._log("↕ 先选中要移动的文件")
            return False
        _partial = self._bundle_reason_for_partial(rows)
        if _partial:
            self._log(f"↕ {_partial}")
            return False
        jobs = self._get_current_jobs()
        ids = {id(jobs[r]) for r in rows if 0 <= r < len(jobs)}
        first, last = rows[0], rows[-1]
        if delta < 0:
            if first <= 0:
                return False        # 已经在最顶上：静默（连按到底不该刷一屏日志）
            target = first - 1
        else:
            if last >= len(jobs) - 1:
                return False
            target = last + 2       # 「插到下一行的后面」= 原下标 last+2 之前
        return self._apply_job_order(self._move_jobs(jobs, ids, target),
                                     source=("上移" if delta < 0 else "下移"))

    def _move_selected_to_edge(self, which: str) -> bool:
        """选中块整体移到最顶 / 最底（右键「⤒ 移到顶部 / ⤓ 移到底部」）。"""
        reason = self._reorder_block_reason()
        if reason:
            self._log(f"↕ 不能调整顺序：{reason}")
            return False
        rows = self._selected_rows()
        if not rows:
            self._log("↕ 先选中要移动的文件")
            return False
        _partial = self._bundle_reason_for_partial(rows)
        if _partial:
            self._log(f"↕ {_partial}")
            return False
        jobs = self._get_current_jobs()
        ids = {id(jobs[r]) for r in rows if 0 <= r < len(jobs)}
        target = 0 if str(which) == "top" else len(jobs)
        return self._apply_job_order(self._move_jobs(jobs, ids, target),
                                     source=("移到顶部" if str(which) == "top" else "移到底部"))

    def _on_internal_move(self, row: int, target_index: int) -> None:
        """表格内部拖动松手：把选中块插到 `target_index`（下标已换算好上下半）。"""
        reason = self._reorder_block_reason()
        if reason:
            self._log(f"↕ 不能调整顺序：{reason}")
            return
        rows = self._selected_rows()
        if not rows:
            return
        if int(target_index) < 0:
            return
        _partial = self._bundle_reason_for_partial(rows)
        if _partial:
            self._log(f"↕ {_partial}")
            return
        jobs = self._get_current_jobs()
        ids = {id(jobs[r]) for r in rows if 0 <= r < len(jobs)}
        self._apply_job_order(self._move_jobs(jobs, ids, int(target_index)), source="拖动")

    def _sync_reorder_enabled(self) -> None:
        """把「此刻能不能改顺序」同步给表格（拖动被禁用时不会进移动模式、不留插入线）。"""
        try:
            self._table.set_reorder_enabled(not self._reorder_block_reason())
        except (AttributeError, RuntimeError):
            pass
        # 「单面文件优先打印」按钮同理：它也改顺序（还要捆绑），五态下一律置灰，
        # 原因由 `_on_simplex_first` 再兜一遍（按钮被别处调用时也不会改错）。
        try:
            _btn = getattr(self, "_btn_simplex_first", None)
            if _btn is not None:
                _why = self._reorder_block_reason()
                _btn.setEnabled(not _why)
                _btn.setToolTip(
                    ("把整份只需单面的文件排到列表最前面，2 个以上时捆成一个集合"
                     "（Ctrl+Z 可撤销）。\n"
                     "页数还不知道的文件、以及混着双面文件的集合不参与（不劈开集合）。")
                    + (f"\n现在不能用：{_why}" if _why else ""))
        except (AttributeError, RuntimeError):
            pass

    # ══════════════════════════════════════════════════════════════════════
    # 集合（捆绑）—— 2026-12-01 计划 Phase 2
    # ══════════════════════════════════════════════════════════════════════
    # 口径：
    # · 运行期唯一真相是 `PrintJob.bundle_id`，`tab.jobs` 的列表序就是集合内顺序；
    #   落盘走 `tab_bundles.py`（独立文件 `tab_bundles.json` 为权威）。
    # · 集合成员在列表里**永远连续**：捆绑时先把不连续的选区聚成一块，移动时整块走，
    #   落点若落在别的集合中间就顶到那个集合之后（绝不允许把别人的集合劈成两段）。
    # · 计费不受影响：单价/份数/附加费只看每个文件自己的字段，集合只是一层"分组"。

    def _restore_bundles_on_start(self) -> None:
        """启动时把 `tab_bundles.json` 里的集合回填到 `job.bundle_id`。

        以独立文件为权威（`print_config.json` 里的 `bundle_id` 只是镜像）：旧版客户端整体
        落盘会把不认识的键抹掉，靠独立文件把集合救回来。读失败 ⇒ 空集合，不影响启动。
        """
        try:
            filled = 0
            restored = []
            for key, tab in (self._config.tabs or {}).items():
                added = tab_bundles.apply_to_jobs(self._bundles, str(key),
                                                  list(getattr(tab, "jobs", []) or []))
                if added:
                    restored.append(str(key))
                filled += added
            if filled:
                logger.info(f"集合：从 tab_bundles.json 恢复 {filled} 个文件的分组")
                # 集合是“打印顺序”的一部分：启动时恢复了哪些集合、在几行，写进诊断日志
                for key in restored:
                    tab = self._config.tabs.get(key)
                    jobs = list(getattr(tab, "jobs", []) or [])
                    self._order_dbg(f"启动恢复集合 标签页={key} 文件数={len(jobs)} "
                                    f"恢复文件数={sum(1 for j in jobs if self._bundle_bid(j))}")
                    self._order_dbg_bundles(jobs, tab_key=key)
        except Exception as e:
            logger.warning(f"集合恢复失败（按无集合启动）: {e}")

    def _bundle_bid(self, job) -> str:
        """这个文件所属集合的 id（空串 = 普通文件）。"""
        try:
            return str(getattr(job, "bundle_id", "") or "")
        except Exception:
            return ""

    def _bundle_members(self, jobs, bid: str) -> list:
        """在 `jobs` 里取某集合的成员（按列表序，取**全部**成员）。

        注意：这是纯 id 过滤，**不校验连续**。所有「保持集合连续」的移动/捆绑入口
        （`_move_jobs` 的落点规则、`_bundle_reason_for_partial`）已经保证成员挨着；
        这里再按"只取连续一段"去截断，反而会在索引过期时把成员数算少。
        """
        bid = str(bid or "")
        if not bid:
            return []
        return [j for j in (jobs or []) if self._bundle_bid(j) == bid]

    def _refresh_bundle_index(self) -> None:
        """重建「集合 id → 成员 id() 列表」索引（表格显示与首行判定读它）。

        只覆盖**当前前台标签页**：表格里只可能是这一页的行。后台标签页的集合靠
        `job.bundle_id` 自己带着，切过去时再重建。
        """
        groups: dict[str, list[int]] = {}
        try:
            for job in self._get_current_jobs() or []:
                bid = self._bundle_bid(job)
                if bid:
                    groups.setdefault(bid, []).append(id(job))
        except Exception:
            groups = {}
        self._bundle_groups = groups
        # 集合 id → 颜色：从 store 读一次（顺带让 tab_bundles 把旧数据的颜色补进缓存）。
        # 表格每画一行都查色条，不能每行都去解析整个 store。
        colors: dict[str, str] = {}
        try:
            for entry in tab_bundles.bundles_for(
                    self._bundles, str(getattr(self, "_current_tab", "") or "")):
                bid = str(entry.get("id") or "")
                color = tab_bundles.normalize_color(entry.get("color"))
                if bid and color:
                    colors[bid] = color
        except Exception:
            colors = {}
        self._bundle_colors = colors

    def _bundle_row_span(self, jobs, bid: str) -> tuple[int, int]:
        """某集合在 `jobs` 里占的行区间 `(首行, 末行)`；不存在 ⇒ `(-1, -1)`。"""
        pos = [i for i, j in enumerate(jobs or []) if self._bundle_bid(j) == str(bid or "")]
        if not pos:
            return (-1, -1)
        return (pos[0], pos[-1])

    def _bundle_color(self, bid: str) -> str:
        """集合 id 的颜色（内存缓存优先，其次 rebuild 时从 store 读的那份）。"""
        try:
            return (tab_bundles.color_of(bid)
                    or (getattr(self, "_bundle_colors", {}) or {}).get(str(bid or ""), ""))
        except Exception:
            return ""

    def _bundle_strip_color(self, bid: str = "") -> "QColor":
        """集合左侧色条颜色。

        有 `bid` 且这个集合带颜色 ⇒ 用它自己的颜色（2026-12-02：不同集合不同色）；
        没有颜色（旧数据/颜色坏了）⇒ 沿用主题蓝，保持加颜色之前的观感。
        """
        rgb = tab_bundles.color_rgb(self._bundle_color(bid)) if bid else None
        try:
            dark = bool(self._theme_manager
                        and self._theme_manager.effective_theme == MODE_DARK)
        except Exception:
            dark = False
        if rgb:
            try:
                # 深色主题下 #2E7D32 这种深色 3px 竖条几乎看不见 ⇒ 提亮一档（色相不变，
                # 组与组之间照样拉得开）。
                color = QColor(*rgb)
                return color.lighter(135) if dark else color
            except Exception:
                pass
        return QColor("#4FC3F7") if dark else QColor("#1565C0")

    def _bundle_marker_icon(self, bid: str = ""):
        """集合行的左侧色条图标（3×14 实心竖条；按颜色缓存，不给每行重画位图）。"""
        color = self._bundle_strip_color(bid)
        key = color.name()
        cache = getattr(self, "_bundle_icon_cache", None)
        if cache is None:
            cache = {}
            self._bundle_icon_cache = cache
        icon = cache.get(key)
        if icon is not None:
            return icon
        pix = QPixmap(3, 14)
        pix.fill(color)
        icon = QIcon(pix)
        cache[key] = icon
        return icon

    def _bundle_tip(self, jobs, bid: str) -> str:
        """集合行的 tooltip：说清它是什么、什么颜色、怎么解开、为什么整体移动。"""
        members = self._bundle_members(jobs, bid)
        color_line = ""
        name = tab_bundles.color_name(self._bundle_color(bid))
        if name:
            color_line = f"标签颜色：{name}\n"
        return (f"\n\n🧷 集合 · {len(members)} 个文件\n"
                f"{color_line}"
                "整块移动、整块打印；空白页率拆单也不会把它切开。\n"
                "右键选中其中任意一个 →「解绑集合」即可拆开。")

    def _bundle_blockers(self, rows: list[int]) -> str:
        """「为什么现在不能捆绑」；返回空串 = 可以捆。"""
        rows = [int(r) for r in (rows or [])]
        if not rows:
            return "先选中至少 2 个文件"
        if len(rows) < tab_bundles.MIN_MEMBERS:
            return "至少选 2 个文件才能捆成集合"
        reason = self._reorder_block_reason()
        if reason:
            return reason
        jobs = self._get_current_jobs()
        picked = [jobs[r] for r in rows if 0 <= r < len(jobs)]
        if len(picked) < tab_bundles.MIN_MEMBERS:
            return "选中的文件里有一半已经不在列表里了"
        for job in picked:
            if self._bundle_bid(job):
                return "选中的文件里有已经捆绑过的（先「解绑集合」再捆）"
        return ""

    def _save_bundles(self, tab_key: str = "") -> None:
        """把内存里的集合关系同步到 `tab_bundles.json`（只在真有变化时写盘）。

        `_save_config()` 末尾会调它：绑定/解绑/移动/删除/复制/清空撤回/切页/退出都能覆盖，
        又不会在每次改份数时平白写一次文件（内容没变就不写）。
        """
        try:
            if getattr(self, "_bundles", None) is None:
                # 构造期极早的 save（_bundles 还没建立）⇒ 先按空集合起步，别让保存链断掉
                self._bundles = {"version": tab_bundles.BUNDLES_VERSION, "tabs": {}}
            keys = [str(tab_key or "")] if tab_key else list((self._config.tabs or {}).keys())
            changed = False
            before = json.dumps(self._bundles.get("tabs") or {}, ensure_ascii=False, sort_keys=True)
            for key in keys:
                tab = self._config.tabs.get(str(key))
                if tab is None:
                    # 标签页被关掉 ⇒ 它的集合也从文件里消失（列表都没了，留着只会串到新页面）
                    if str(key) in (self._bundles.get("tabs") or {}):
                        self._bundles["tabs"].pop(str(key), None)
                        changed = True
                    continue
                tab_bundles.sync_jobs(self._bundles, str(key), list(getattr(tab, "jobs", []) or []))
            after = json.dumps(self._bundles.get("tabs") or {}, ensure_ascii=False, sort_keys=True)
            if changed or before != after:
                tab_bundles.save(self._config_path, self._bundles)
        except Exception as e:
            logger.warning(f"集合落盘失败（只在内存里）: {e}")

    def _bundle_selected(self) -> bool:
        """把选中（≥2 个）文件捆成一个集合；不连续的选区先聚成一块。"""
        rows = self._selected_rows()
        reason = self._bundle_blockers(rows)
        if reason:
            self._log(f"🧷 不能捆绑：{reason}")
            return False
        key = self._current_tab
        tab = self._config.tabs.get(key)
        if tab is None:
            return False
        jobs = list(getattr(tab, "jobs", []) or [])
        order_before = [id(j) for j in jobs]
        ids = {id(jobs[r]) for r in rows if 0 <= r < len(jobs)}
        before = {id(j): self._bundle_bid(j) for j in jobs}
        first = min(rows)
        if max(rows) - first + 1 != len(rows):
            # 不连续：先聚成一块（落在首个选中位置之后，与排序的聚合口径一致），再捆。
            # 注意：这一步**会改列表顺序**，快照必须在移动之前抓（order_before），
            # 否则撤销时回不到原样（2026-12-02 实测：撤销只解绑、顺序永远回不去）。
            jobs = self._move_jobs(jobs, ids, first)
            self._set_current_jobs(list(jobs))
            try:
                self._order_dbg(
                    f"捆绑聚块 方式=捆绑 不连续 {len(ids)}个 第{first + 1}行 → "
                    f"第{[i for i, j in enumerate(jobs) if id(j) in ids][0] + 1}行")
                self._order_dbg("  聚块后：" + self._order_dbg_join(
                    [self._order_dbg_item(j, i) for i, j in enumerate(jobs)
                     if id(j) in ids]))
            except Exception:
                logger.debug("顺序日志：捆绑聚块记录失败", exc_info=True)
        block = [j for j in jobs if id(j) in ids]
        if len(block) < tab_bundles.MIN_MEMBERS:
            self._log("🧷 不能捆绑：选中的文件里有一半已经不在列表里了")
            return False
        bid = tab_bundles.new_id(tab_bundles.colors_in_use(self._bundles, str(key or "")))
        for job in block:
            job.bundle_id = bid
        return self._commit_bundle_change(jobs, "bundle", before,
                                          {id(j): self._bundle_bid(j) for j in jobs},
                                          order_before=order_before,
                                          log_text=f"🧷 已把 {len(block)} 个文件捆成集合")

    def _unbundle_selected(self) -> int:
        """把选区内涉及的所有集合**整体**解绑（右键落在成员上 = 作用于整组）。"""
        reason = self._reorder_block_reason()
        if reason:
            self._log(f"🧷 不能解绑：{reason}")
            return 0
        rows = self._selected_rows()
        tab = self._config.tabs.get(self._current_tab)
        if tab is None or not rows:
            return 0
        jobs = list(getattr(tab, "jobs", []) or [])
        bids = {self._bundle_bid(jobs[r]) for r in rows if 0 <= r < len(jobs)}
        bids.discard("")
        if not bids:
            self._log("🧷 选中的文件不在任何集合里")
            return 0
        before = {id(j): self._bundle_bid(j) for j in jobs}
        freed = 0
        for job in jobs:
            if self._bundle_bid(job) in bids:
                job.bundle_id = ""
                freed += 1
        if not freed:
            return 0
        self._commit_bundle_change(jobs, "unbundle", before,
                                   {id(j): self._bundle_bid(j) for j in jobs},
                                   f"🧷 已解绑 {freed} 个文件（{len(bids)} 个集合）")
        return len(bids)

    def _commit_bundle_change(self, jobs: list, kind: str, before: dict, after: dict,
                              log_text: str = "", order_before: list | None = None) -> bool:
        """落地一次「成员关系」改动：写配置 → 重建表格 → 恢复选中 → 记一条可撤销历史。

        `order_before`：改动**之前**的 job id 顺序（不连续选区捆绑会先聚块 ⇒ 顺序也变了）。
        传进来就一起记进历史，撤销时顺序与集合同时回退；不传视为顺序没变。
        """
        key = self._current_tab
        keep = [id(j) for j in jobs if before.get(id(j), "") != after.get(id(j), "")]
        order_after = [id(j) for j in jobs]
        order_before_ids = list(order_before) if order_before else list(order_after)
        moved = 0
        try:
            _old_pos = {jid: i for i, jid in enumerate(order_before_ids)}
            moved = sum(1 for i, jid in enumerate(order_after)
                        if jid in _old_pos and _old_pos[jid] != i)
        except Exception:
            moved = 0
        # ── 诊断日志：哪个文件从"无集合"进了哪个集合（或反过来），各自在第几行 ──
        try:
            changed_bids: list[str] = []
            detail = []
            for i, job in enumerate(jobs):
                old_bid = str(before.get(id(job), "") or "")
                new_bid = str(after.get(id(job), "") or "")
                if old_bid == new_bid:
                    continue
                for bid in (old_bid, new_bid):
                    if bid and bid not in changed_bids:
                        changed_bids.append(bid)
                detail.append(f"「{self._order_dbg_name(job)}」第{i + 1}行 "
                              f"{old_bid or '无集合'}→{new_bid or '无集合'}")
            self._order_dbg(f"集合变动 类型={kind} 标签页={key} "
                            f"集合 {len(changed_bids)}个 涉及文件 {len(keep)}个 "
                            f"顺序变动 {moved}处"
                            + (f"（{log_text}）" if log_text else ""))
            for line in detail:
                self._order_dbg("  " + line)
        except Exception:
            logger.debug("顺序日志：集合变动记录失败", exc_info=True)
        self._set_current_jobs(list(jobs))
        self._rebuild_table()
        self._restore_selection(keep)
        self._update_total_cost()
        self._sync_edit_enabled(bool(jobs))
        self._order_dbg_bundles(jobs, tab_key=key)
        if log_text:
            self._log(log_text)
        self._push_edit_history({
            "action": str(kind or "bundle"),
            "tab": key,
            "tab_obj": self._config.tabs.get(key),
            "jobs": list(jobs),
            "bundle_before": dict(before),
            "bundle_after": dict(after),
            "order_before": order_before_ids,
            "order_after": order_after,
            "rows": list(self._selected_rows()),
        })
        return True

    def _apply_bundle_entry(self, entry: dict, invert: bool = False) -> bool:
        """撤销/反撤销一次捆绑或解绑：`bundle_id` 与**顺序**一起回退。

        为什么带顺序：不连续选区捆绑时要先聚块，那一步会改列表顺序；只回退 id 的话
        Ctrl+Z 之后顺序永远回不到原样（2026-12-02 实测）。老历史没有 order_* 快照，
        就只回退集合、顺序不动（与旧行为一致）。
        """
        key = str(entry.get("tab") or "")
        if not self._goto_tab(key):
            self._log(f"🧷 标签页 {key} 已经不见了，无法撤销")
            return False
        tab = self._config.tabs.get(key)
        if tab is None:
            return False
        snap = entry.get("bundle_before" if invert else "bundle_after") or {}
        jobs = list(getattr(tab, "jobs", []) or [])
        present = {id(j) for j in jobs}
        if not any(jid in present for jid in snap):
            self._log("🧷 这些文件已经不在列表里了，无法撤销")
            return False
        # ① 顺序：只有目标快照与当前清单**完全一一对应**时才重排（多一个少一个都会套错）
        target = [jid for jid in
                  (entry.get("order_before" if invert else "order_after") or [])
                  if jid in present]
        order_now = [id(j) for j in jobs]
        order_moved = 0
        if len(target) == len(jobs) and set(target) == present:
            _pos = {jid: i for i, jid in enumerate(target)}
            jobs.sort(key=lambda j: _pos[id(j)])
            order_moved = sum(1 for i, jid in enumerate([id(j) for j in jobs])
                              if order_now[i] != jid)
        # ② 集合成员关系
        touched = []
        detail = []
        for i, job in enumerate(jobs):
            if id(job) not in snap:
                continue
            bid = str(snap[id(job)] or "")
            old = self._bundle_bid(job)
            if old != bid:
                job.bundle_id = bid
                touched.append(id(job))
                detail.append(f"「{self._order_dbg_name(job)}」第{i + 1}行 "
                              f"{old or '无集合'}→{bid or '无集合'}")
        if not touched and not order_moved:
            return True
        self._set_jobs_of_tab(key, jobs)
        self._order_dbg(("集合撤销" if not invert else "集合反撤销")
                        + f" 标签页={key} 文件 {len(touched)}个 顺序回退 {order_moved}处")
        for line in detail:
            self._order_dbg("  " + line)
        self._order_dbg_bundles(jobs, tab_key=key)
        self._log(("↶ 已撤销" if not invert else "↶ 已反撤销")
                  + f"集合改动（{len(touched)} 个文件"
                  + (f"，顺序回退 {order_moved} 处" if order_moved else "")
                  + f"，标签页 {key}）")
        return True

    def _bundle_reason_for_partial(self, rows: list[int]) -> str:
        """选区只覆盖某个集合的一部分 ⇒ 拒绝移动（否则会把集合劈成两段）。"""
        jobs = self._get_current_jobs()
        picked = {self._bundle_bid(jobs[r]) for r in rows if 0 <= r < len(jobs)}
        picked.discard("")
        for bid in picked:
            members = {i for i, j in enumerate(jobs) if self._bundle_bid(j) == bid}
            if not members.issubset(set(int(r) for r in rows)):
                return "选中的文件只属于集合的一部分（要动就整块选，或先「解绑集合」）"
        return ""

    def _select_only_row(self, row: int) -> None:
        """把选区替换成「只选中这一行」。

        为什么不用 `self._table.selectRow()`：它走视图的选择命令，**右键时用户还按着
        Ctrl/Shift**（多选完没松手）的那一瞬，ClearAndSelect 会被当成「追加」⇒ 选区里混进
        旧的行，菜单就对着不是用户点的选区弹出来。直连 selectionModel 永远是「替换」，
        与按键状态无关（实测：按住修饰键时 selectRow 会把旧选区留下）。
        """
        model = self._table.model()
        sm = self._table.selectionModel()
        if model is None or sm is None:
            return
        sm.select(model.index(row, 0),
                  QItemSelectionModel.ClearAndSelect | QItemSelectionModel.Rows)

    def _on_table_context_menu(self, pos):
        """表格右键菜单（支持多选：Ctrl/Shift/拖框选中的多行一起操作）。"""
        self._build_table_context_menu(pos).exec(self._table.viewport().mapToGlobal(pos))

    def _build_table_context_menu(self, pos) -> QMenu:
        """构造表格右键菜单（**不弹出**，由调用方决定何时 exec）。

        拆出来是为了可验收：验收脚本要能直接检查菜单项文案与启用态，而 exec() 是模态阻塞的。
        """
        menu = QMenu(self)
        # 标签页已固定（订单锁定）：除只读/复制类操作外一律禁用（删除标签页走标签页管理器）
        frozen = self._is_current_tab_frozen()
        # 检查是否点击在有效行上
        item = self._table.itemAt(pos)
        clicked_row = item.row() if item is not None else -1
        # 多选保留：右键落在**已选中**的行上时保持整片选区；落在未选中行上才只选该行
        # （旧写法无条件 selectRow ⇒ 右键一下就把多选压成一行，批量操作永远只剩一个文件）
        if clicked_row >= 0 and clicked_row not in self._selected_rows():
            self._select_only_row(clicked_row)
        rows = self._selected_rows()
        if rows:
            n = len(rows)
            # ── 文件顺序（Phase 1，2026-12-01）：四种移动方式里的右键那一份 ──
            # 口径：冻结 / 打印中 / 排队中 / 云端单一律灰，并把「为什么」写进 tooltip
            # （灰着不给理由是最容易被追问的地方）。已经在最顶/最底的那两项也灰。
            _why = self._reorder_block_reason()
            _njobs = len(self._get_current_jobs())
            _first, _last = rows[0], rows[-1]
            _reorder = []

            def _add_move(text, tip):
                act = menu.addAction(text)
                act.setEnabled(not _why)
                act.setToolTip(_why or tip)
                _reorder.append(act)
                return act

            _up = _add_move("⬆ 上移 (Ctrl+↑)", "整块向上挪一个位置（选中不连续时先聚成一块）")
            _up.setEnabled(not _why and _first > 0)
            _up.triggered.connect(lambda checked=False: self._move_selected_block(-1))
            _down = _add_move("⬇ 下移 (Ctrl+↓)",
                              "整块向下挪一个位置（选中不连续时先聚成一块）")
            _down.setEnabled(not _why and _last < _njobs - 1)
            _down.triggered.connect(lambda checked=False: self._move_selected_block(1))
            _top = _add_move("⤒ 移到顶部", "把选中的文件整块挪到最前面（先打印）")
            _top.setEnabled(not _why and _first > 0)
            _top.triggered.connect(lambda checked=False: self._move_selected_to_edge("top"))
            _bottom = _add_move("⤓ 移到底部", "把选中的文件整块挪到最后面（最后打印）")
            _bottom.setEnabled(not _why and _last < _njobs - 1)
            _bottom.triggered.connect(lambda checked=False:
                                      self._move_selected_to_edge("bottom"))
            menu.addSeparator()
            # ── 集合（Phase 2，2026-12-01）──
            # 捆绑只在"选中 ≥2 个、都还没捆绑、本页可编辑"时亮；解绑只要选区里碰到集合就亮。
            _bundle_why = self._bundle_blockers(rows)
            _bundle_action = menu.addAction(
                f"🧷 捆绑成集合（{n} 个文件）" if n > 1 else "🧷 捆绑成集合")
            _bundle_action.setEnabled(not _bundle_why)
            _bundle_action.setToolTip(
                _bundle_why or "把这几个文件打成一捆：整块移动、整块打印（顺序不变）")
            _bundle_action.triggered.connect(lambda checked=False: self._bundle_selected())
            _jobs_sel = self._get_current_jobs()
            _sel_bids = {self._bundle_bid(_jobs_sel[r]) for r in rows if 0 <= r < len(_jobs_sel)}
            _sel_bids.discard("")
            _unbundle_action = menu.addAction("🔗 解绑集合")
            _unbundle_why = (self._reorder_block_reason() if _sel_bids
                             else "选中的文件不在任何集合里")
            _unbundle_action.setEnabled(not _unbundle_why)
            _unbundle_action.setToolTip(
                _unbundle_why or "把选区涉及的集合整体拆开（右键落在任意成员上都作用于整组）")
            _unbundle_action.triggered.connect(lambda checked=False: self._unbundle_selected())
            menu.addSeparator()
            # 移除选中（标签页已固定时禁用）
            remove_action = menu.addAction(
                f"🗑 移除选中（{n} 个文件）" if n > 1 else "🗑 移除选中")
            remove_action.setEnabled(not frozen)
            remove_action.triggered.connect(self._on_remove_selected)
            # 添加到新标签页（复制，原订单不动）：冻结标签页唯一的"把这几个文件再打一单"出口。
            # 菜单项**始终显示**，只在标签页已锁定（🔒 打印完成）时可用 —— 未锁定标签页里
            # 文件本来就能直接改/删，不需要复制出去（灰掉让用户知道这个功能存在、条件是什么）。
            move_action = menu.addAction(
                f"➕ 添加到新标签页（{n} 个文件）" if n > 1 else "➕ 添加到新标签页")
            move_action.setEnabled(frozen)
            move_action.setToolTip(
                "把选中的文件复制一份到新标签页重新处理\n"
                "（原标签页与已上报订单原样保留，不受影响）"
                if frozen else
                "灰色：仅对已锁定的标签页（🔒 打印完成）可用。\n"
                "当前标签页未锁定，文件可直接编辑/移除，无需复制到新标签页。")
            move_action.triggered.connect(
                lambda checked=False, rs=list(rows): self._add_rows_to_new_tab(rs))
            # 末尾空白页（2026-10-28）：只对"检测到末尾有空白页"的行出现 —— 默认不排，
            # 这里给批量入口（单个文件走编辑面板的勾选框）。
            _jobs_now = self._get_current_jobs()
            _blank_rows = [r for r in rows if r < len(_jobs_now)
                           and int(getattr(_jobs_now[r], "blank_tail", 0) or 0) > 0]
            _pending = [r for r in _blank_rows
                        if getattr(_jobs_now[r], "blank_undo_range", None) is None]
            _excluded = [r for r in _blank_rows
                         if getattr(_jobs_now[r], "blank_undo_range", None) is not None]
            if _pending or _excluded:
                menu.addSeparator()
            if _pending:
                _blk = menu.addAction(
                    f"⚠ 排除末尾空白页（{len(_pending)} 个文件）" if len(_pending) > 1
                    else "⚠ 排除末尾空白页")
                _blk.setEnabled(not frozen)
                _blk.setToolTip("把文件末尾那张空白页从本次打印里排掉，页数/费用同步重算")
                _blk.triggered.connect(
                    lambda checked=False, rs=list(_pending):
                    self._set_blank_tail_excluded(rs, True))
            if _excluded:
                _rst = menu.addAction(
                    f"↩ 恢复末尾空白页（{len(_excluded)} 个文件）" if len(_excluded) > 1
                    else "↩ 恢复末尾空白页")
                _rst.setEnabled(not frozen)
                _rst.triggered.connect(
                    lambda checked=False, rs=list(_excluded):
                    self._set_blank_tail_excluded(rs, False))
            # 重新转换（2026-11-02）：装完缺的字体后**强制**重转一遍并重查字体。
            # 为什么不能只靠"重新添加文件"：转换缓存与字体指纹都会命中，见 _force_reconvert_rows。
            reconvert_action = menu.addAction(
                f"🔄 重新转换（{n} 个文件，重新检测字体）" if n > 1
                else "🔄 重新转换（重新检测字体）")
            reconvert_action.setEnabled(not frozen)
            reconvert_action.setToolTip(
                "丢掉这份文件的转换缓存、重新枚举本机字体，再重转一遍 PDF\n"
                "（刚装上缺的字体时用它，⚠ 提示会按新的字体状态重判）"
                if not frozen else
                "灰色：已锁定的标签页是订单快照，重转会改页数与费用。\n"
                "要重打请用「➕ 添加到新标签页」。")
            reconvert_action.triggered.connect(
                lambda checked=False, rs=list(rows): self._force_reconvert_rows(rs))
            # 字体缺失详情（2026-11-15 用户需求）：名字要能一键复制（方便去搜下载），
            # 下载好的字体文件也要能直接装 —— 手动装字体是最容易出岔子的一步（UAC/HKCU）。
            _fh_rows = [r for r in rows if r < len(_jobs_now)
                        and (getattr(_jobs_now[r], "missing_fonts", None)
                             or getattr(_jobs_now[r], "nonembedded_fonts", None)
                             or getattr(_jobs_now[r], "bad_font_names", None))]
            font_help_action = menu.addAction(
                f"🖋 字体缺失详情（{len(_fh_rows)} 个文件）" if len(_fh_rows) > 1
                else "🖋 字体缺失详情…")
            font_help_action.setEnabled(bool(_fh_rows))
            if not _fh_rows:
                font_help_action.setToolTip(
                    "这些文件当前没有字体提示。\n"
                    "等行上出现 ⚠ 字体提示后，再用这里复制字体名 / 安装字体文件。")
            else:
                font_help_action.setToolTip(
                    "把缺的字体名整段复制（方便去网上搜下载），也能直接装 .ttf/.otf 文件\n"
                    "（装进当前用户，不需要管理员），装完在窗里点「已装好，重新检查」")
            font_help_action.triggered.connect(
                lambda checked=False, rs=list(_fh_rows): self._open_font_help(rs))
            menu.addSeparator()
            # 预览转换好的 PDF（2026-11-09 用户需求）：只读操作，锁定标签页也照常可用。
            # 灰度只用便宜判据（有缓存产物 / 原件就是 PDF / 页数已知 ⇒ 曾转换成功）；
            # 真正的缓存查找放到点击时 —— 那要算 MD5，不能在每次右键时对每行都做。
            _pv_rows = [r for r in rows if r < len(_jobs_now)
                        and self._preview_pdf_available(_jobs_now[r])]
            _pv_n = len(_pv_rows)
            preview_action = menu.addAction(
                f"👁 预览 PDF（{n} 个文件）" if n > 1 else "👁 预览 PDF")
            preview_action.setEnabled(_pv_n > 0)
            if _pv_n == 0:
                preview_action.setToolTip(
                    "灰色：这份文件还没有转换好的 PDF。\n"
                    "如果页数显示「?」，说明正在转换或转换失败 —— 等转换完成，"
                    "或用右键「🔄 重新转换」后再试。")
            elif _pv_n < n:
                preview_action.setToolTip(
                    f"用系统默认程序打开转换好的 PDF（选中的 {n} 个里 {_pv_n} 个已转换完成）。\n"
                    "其余的还在转换、或没有可用的 PDF；源文件不受影响")
            else:
                preview_action.setToolTip(
                    "用系统默认程序打开这份文件转换好的 PDF\n"
                    "（就是排好版式、真正要打印的那份；源文件不受影响）")
            preview_action.triggered.connect(
                lambda checked=False, rs=list(rows): self._preview_pdf_rows(rs))
            # 打开文件位置（只读，始终可用）
            anchor_row = clicked_row if clicked_row >= 0 else rows[0]
            name_item = self._table.item(anchor_row, self.COL_FILE)
            if name_item:
                fp = self._job_user_path(anchor_row, name_item.data(Qt.UserRole) or "")
                open_action = menu.addAction("📂 打开文件位置")
                open_action.setToolTip("在资源管理器中打开所在文件夹，并把这个文件选中")
                open_action.triggered.connect(lambda checked=False, p=fp:
                                              self._reveal_in_explorer(p))
                menu.addSeparator()

        # 粘贴（标签页已固定时禁用）
        paste_action = menu.addAction("📋 粘贴")
        paste_action.setEnabled(self._can_paste_files() and not frozen)
        paste_action.triggered.connect(self._on_paste_files)

        return menu

    def _preview_pdf_available(self, job: PrintJob) -> bool:
        """这份任务此刻有没有可预览的 PDF（**便宜判据**，右键构造菜单时每行都要算）。

        ① 本会话已经转换好的 cached_pdf 还在；
        ② 原件本身就是 PDF（不需要转换）；
        ③ 页数已知（>0）⇒ 它成功转过一次；重启后 cached_pdf 是空的（不持久化），
           点击时再按缓存 key 把产物找回来（见 _preview_pdf_source）；
        ④ 源文件**可转换**（md/txt/csv/Office/图片…）但那三种都不成立 —— 2026-11-13
           用户现场：md 的页数云端永远分析不出来（页数分析只覆盖 pdf/doc/docx），
           所以第一次打印之前「预览 PDF」一直是灰的，看着就像"md 不支持预览"。
           现在点下去先现转一份（`_preview_queue_convert`），转完自动打开。
        """
        cached = getattr(job, "cached_pdf", "") or ""
        if cached and os.path.isfile(cached):
            return True
        src = getattr(job, "file_path", "") or ""
        if src and os.path.splitext(src)[1].lower() == ".pdf" and os.path.isfile(src):
            return True
        if int(getattr(job, "page_count", 0) or 0) > 0:
            return True
        # ④ 还没转换过，但这份源文件**可以**转换 ⇒ 允许点（点击时现转，见 _preview_pdf_rows）
        return self._preview_pdf_convertible(job)

    def _preview_pdf_convertible(self, job: PrintJob) -> bool:
        """这份源文件能不能「现转一份 PDF」给我们看（转换器认得的扩展名 + 文件还在）。

        与 `_preview_pdf_available` 分开写：那个回答"现在就能打开吗"，这个回答"值得让用户
        等几秒吗"。扩展名一律问 `UniversalConverter.CONVERSION_MAP`，不另外维护白名单
        （多维护一份就会跟转换器漂移：能打却不能预览）。
        """
        src = getattr(job, "file_path", "") or ""
        if not src or not os.path.isfile(src):
            return False
        ext = os.path.splitext(src)[1].lower()
        if not ext:
            return False
        exts = getattr(self, "_preview_convertible_exts_cache", None)
        if exts is None:
            try:
                from converter import UniversalConverter
                # CONVERSION_MAP 是**实例**属性（__init__ 里 _init_conversion_map 才填）
                # —— 直接读类属性会拿到空表，判据就永远 False（这个坑当场踩过）。
                exts = frozenset(UniversalConverter().CONVERSION_MAP.keys())
            except Exception:  # noqa: BLE001
                logger.debug("取转换器扩展名表失败", exc_info=True)
                exts = frozenset()
            self._preview_convertible_exts_cache = exts
        return ext in exts

    def _preview_pdf_source(self, job: PrintJob) -> str:
        """返回这份任务「转换好的 PDF」的路径；没有就返回 ""。只读，不改 job 状态。

        重启后 cached_pdf 为空（不持久化），这里按与 _start_convert_worker **同一套**
        缓存 key（方向后缀 / 引擎后缀 / 表格版式）去 pdf_cache 里找回来 —— 否则
        「重启后想先看一眼再打印」永远是灰的。
        """
        cached = getattr(job, "cached_pdf", "") or ""
        if cached and os.path.isfile(cached):
            return cached
        src = getattr(job, "file_path", "") or ""
        if not src or not os.path.isfile(src):
            return ""
        ext = os.path.splitext(src)[1].lower()
        if ext == ".pdf":
            return src
        source_md5 = getattr(job, "source_md5", "") or ""
        if not source_md5:
            try:
                if self._cloud_client:
                    source_md5 = self._cloud_client._compute_md5_file(src)
                else:
                    import hashlib
                    m = hashlib.md5()
                    with open(src, "rb") as f:
                        for chunk in iter(lambda: f.read(65536), b""):
                            m.update(chunk)
                    source_md5 = m.hexdigest()
            except Exception:
                logger.debug("预览 PDF：计算源文件 MD5 失败 %s", src, exc_info=True)
                return ""
        if not source_md5:
            return ""
        try:
            import paths as _paths
            image_orientation = getattr(job, "image_orientation", "auto") or "auto"
            if ext in (".xls", ".xlsx", ".et"):
                import xlsx_printer as _xp
                _print_options = resolve_xlsx_print_options(
                    self._config.default_task_options,
                    getattr(job, "xlsx_options", {}) or {})
                return (_xp.find_cached_pdf(source_md5, image_orientation,
                                            cache_dir=_paths.pdf_cache_dir(),
                                            print_options=_print_options) or "")
            if ext in (".ppt", ".pptx"):
                import ppt_printer as _pp
                _ppt_options = resolve_ppt_print_options(
                    self._config.default_task_options,
                    getattr(job, "ppt_options", {}) or {})
                return (_pp.find_cached_pdf(source_md5, image_orientation,
                                            cache_dir=_paths.pdf_cache_dir(),
                                            print_options=_ppt_options) or "")
            _cache_engine = cache_engine_for(src, self._resolve_engine(job),
                                             self._effective_md_engine(job))
            path = os.path.join(_paths.pdf_cache_dir(),
                                pdf_cache_key(source_md5, image_orientation,
                                              _cache_engine) + ".pdf")
            return path if os.path.isfile(path) else ""
        except Exception:
            logger.debug("预览 PDF：查找转换产物失败 %s", src, exc_info=True)
            return ""

    def _preview_pdf_rows(self, rows) -> int:
        """右键「预览 PDF」：用系统默认程序打开这些行转换好的 PDF，返回实际打开的文件数。

        打不开的（还在转换 / 转换失败 / 缓存被清理）不弹窗打断批量操作，只记一行日志；
        一个都没打开时才弹提示说清下一步。同一份 PDF 只开一个窗口（多行可能同源）。
        """
        jobs = self._get_current_jobs()
        rows = sorted({r for r in (rows or [])
                       if isinstance(r, int) and 0 <= r < len(jobs)})
        opened = 0
        missing: list[str] = []
        queued: list[str] = []
        seen_paths: set[str] = set()
        for row in rows:
            job = jobs[row]
            src = getattr(job, "file_path", "") or ""
            name = (getattr(job, "display_name", "") or os.path.basename(src) or "?")
            path = self._preview_pdf_source(job)
            if not path:
                # 2026-11-13：页数未知（md/txt/csv 这类云端不分析页数的）以前一律当"没有
                # 产物"，现场表现就是「md 不支持预览 PDF」。可转换的源文件现在现转一份。
                if self._preview_queue_convert(row, job, name):
                    queued.append(name)
                else:
                    missing.append(name)
                continue
            key = os.path.normcase(os.path.abspath(path))
            if key in seen_paths:      # 同一份 PDF（多行内容相同）只开一个窗口
                opened += 1
                continue
            seen_paths.add(key)
            try:
                os.startfile(path)
                opened += 1
            except Exception as e:
                logger.debug("预览 PDF：打开失败 %s", path, exc_info=True)
                self._log(f"⚠ 预览 PDF 失败：{name}（{e}）")
                missing.append(name)
        if opened:
            msg = f"👁 预览 PDF：已用默认程序打开 {opened} 个"
            if missing:
                msg += f"；{len(missing)} 个没有可用的 PDF"
            if queued:
                msg += f"；{len(queued)} 个正在转换"
            self._log(msg)
        elif queued:
            pass
        elif missing:
            QMessageBox.information(
                self, "预览 PDF",
                "还没有可预览的转换产物：\n"
                + "、".join(missing[:5]) + ("…" if len(missing) > 5 else "")
                + "\n\n如果页数显示「?」，说明 PDF 正在转换或转换失败；\n"
                  "等转换完成后再试，或用右键「🔄 重新转换」。")
        return opened

    def _preview_queue_convert(self, row: int, job: PrintJob, name: str) -> bool:
        """「预览 PDF」发现还没有产物时，现转一份；转完自动用默认程序打开。

        走的是**和打印同一条**转换链路（`_start_convert_worker` ⇒ ConvertWorker ⇒ 沙箱），
        不另写一套 —— 否则预览看到的版式可能和真正打出来的不是同一份。返回 True = 已排队。
        """
        if not self._preview_pdf_convertible(job):
            return False
        src = getattr(job, "file_path", "") or ""
        key = os.path.normcase(os.path.abspath(src))
        pending = getattr(self, "_preview_convert_pending", None)
        if pending is None:
            pending = {}
            self._preview_convert_pending = pending
        pending[key] = name
        try:
            before = len(self._convert_workers)
            _from_cloud = job_is_from_cloud(job)
            self._start_convert_worker(
                row, src, self._resolve_engine(job), tab_key=self._current_tab,
                from_cloud=_from_cloud,
                allow_cloud_com=bool(_from_cloud and self._cloud_com_allowed(job)))
            if len(self._convert_workers) > before:
                # 额外挂一个槽：转完直接打开（不动 _on_convert_finished 的既有语义）
                self._convert_workers[-1].finished.connect(self._preview_convert_finished)
        except Exception as e:  # noqa: BLE001
            pending.pop(key, None)
            logger.debug("预览 PDF：发起转换失败 %s", src, exc_info=True)
            self._log(f"⚠ 预览 PDF：转换没能启动（{name}）：{e}")
            return False
        # 每条都留一行：用户点了「预览 PDF」却几秒没动静时，日志里得能看出"它在转"，
        # 而不是像旧版那样只弹一句"还没有可预览的转换产物"。
        self._log(f"⏳ 正在转换用于预览的 PDF：{name}（转好会自动打开）")
        return True

    def _preview_convert_finished(self, row: int, file_path: str, cached_pdf: str,
                                  page_count: int, orientation: str) -> None:
        """现转的预览产物好了（由 `_preview_queue_convert` 挂上来的额外槽）。"""
        pending = getattr(self, "_preview_convert_pending", None)
        if not pending:
            return
        key = os.path.normcase(os.path.abspath(file_path or ""))
        name = pending.pop(key, "")
        if not name:
            return
        if not cached_pdf or not os.path.isfile(cached_pdf):
            self._log(f"⚠ 预览 PDF 转换失败：{name}")
            return
        try:
            os.startfile(cached_pdf)
            self._log(f"👁 预览 PDF：已用默认程序打开 {name}")
        except Exception as e:  # noqa: BLE001
            logger.debug("预览 PDF：打开失败 %s", cached_pdf, exc_info=True)
            self._log(f"⚠ 预览 PDF 失败：{name}（{e}）")

    def _add_rows_to_new_tab(self, rows) -> str | None:
        """把选中行**复制**到新标签页并切换过去（原标签页原样不动）。

        为什么需要（2026-10 现场「订单打印出错」的补救路径）：标签页打印完成后即冻结
        （🔒），文件既不能改也不能移除 —— 但现场经常要「把其中某个文件单独再打一单」。
        冻结标签页是已完成订单的账目快照（已回报后端、参与收支清算），只能读不能改，
        所以这里做**复制**：新标签页拿到一份彼此独立的 job。

        · 参数照抄：份数 / 单双面 / 双面翻转方向 / 页码范围 / 引擎 / DPI / 图片方向 / 页数 /
          引擎缓存 PDF（有缓存则新标签页可秒打，不必重新转换）；
        · 订单身份清零：task_id / order_id / order_number / sent / remark 全部重置
          → 新标签页是一张**全新的本地订单**，打印时重新取号、重新计费；
        · 文件不复制：两个标签页共用同一份暂存副本，引用计数（_staged_reference_paths）
          保证只要还有一个标签页引用它，副本就不会被清扫掉。

        返回新标签页 key；没有可用文件（全被跳过）时返回 None。
        """
        jobs = self._get_current_jobs()
        rows = sorted({r for r in rows if isinstance(r, int) and 0 <= r < len(jobs)})
        if not rows:
            return None
        src_key = self._current_tab
        new_jobs: list[PrintJob] = []
        skipped: list[str] = []
        for row in rows:
            job = jobs[row]
            # 文件兜底：暂存副本被外部删掉时按原件重建（与打印前兜底同一手段）
            file_path = job.file_path or ""
            if not (file_path and os.path.isfile(file_path)):
                src = getattr(job, 'source_path', '') or ""
                rebuilt = staging.stage_file(src) if src and os.path.isfile(src) else ""
                if rebuilt and os.path.isfile(rebuilt):
                    file_path = rebuilt
                else:
                    skipped.append(job.display_name or os.path.basename(job.file_path or "?"))
                    continue
            cached = getattr(job, 'cached_pdf', '') or ""
            new_jobs.append(PrintJob(
                file_path=file_path,
                copies=job.copies,
                duplex=job.duplex,
                duplex_mode=job.duplex_mode,
                page_range=job.page_range,
                page_count=job.page_count,
                # 「封面单独打印」是**页参数**（和 page_range 一样只对这份文件成立），
                # 复制到新标签页必须带走：否则新单会把封面和正文配到一张纸上。
                simplex_enabled=bool(getattr(job, 'simplex_enabled', False)),
                simplex_pages=getattr(job, 'simplex_pages', '') or "",
                orientation=job.orientation,
                engine=job.engine,
                md_engine=normalize_md_engine(getattr(job, "md_engine", ""), allow_empty=True),
                cached_pdf=cached if (cached and os.path.isfile(cached)) else "",
                dpi=getattr(job, 'dpi', 0),
                image_orientation=getattr(job, 'image_orientation', 'auto'),
                source_md5=getattr(job, 'source_md5', ''),
                source_path=getattr(job, 'source_path', ''),
                display_name=job.display_name,
                # ── 检测结果照抄（同一个文件，结论不会变；页数未知的下面会重测）──
                # 2026-11-01 现场 bug：以前这几项没传 ⇒ 复制到新标签页后末尾空白页的
                # ⚠ 消失、右侧「排除末尾空白页（N 页）」灰掉，而 page_range（如 1-5）
                # 照抄 —— 于是末尾空白页会被**悄悄打出来**，操作员完全看不出来。
                blank_tail=int(getattr(job, 'blank_tail', 0) or 0),
                blank_undo_range=getattr(job, 'blank_undo_range', None),
                # 人工否决「默认排除末尾空白页」也照抄 —— 否则复制一页就把它又排上了
                blank_tail_optout=bool(getattr(job, 'blank_tail_optout', False)),
                missing_fonts=list(getattr(job, 'missing_fonts', []) or []),
                nonembedded_fonts=list(getattr(job, 'nonembedded_fonts', []) or []),
                bad_font_names=list(getattr(job, 'bad_font_names', []) or []),
                font_checked=bool(getattr(job, 'font_checked', False)),
                # 字体指纹照抄：换了系统字体后指纹对不上会自动重查（见 font_check.py）
                font_fp=getattr(job, 'font_fp', ''),
                # 集合身份先照抄（下面拿到新标签页 key 后立刻换成新 id；照抄这一步只是
                # 让 `new_ids_for_copy` 知道"这份文件原本属于哪个集合"）
                bundle_id=str(getattr(job, 'bundle_id', '') or ''),
                # ── 订单身份清零：新标签页 = 新订单（绝不继承旧单的号/云端 ID/完成标记）──
                task_id=0,
                order_id=0,
                order_number="",
                remark="",
                sent=False,
                # 内容来源**不清零**：订单号可以清零，云端来源不能洗白。
                from_cloud=job_is_from_cloud(job),
                uploader_is_admin=bool(getattr(job, "uploader_is_admin", False)),
            ))
        if not new_jobs:
            self._log(f"⚠ 选中的 {len(rows)} 个文件都已丢失（暂存副本与原件都不在），未创建新标签页")
            return None

        # 页数未知的 PDF（后端对云端 Word 返回 0 的常见情况）→ 复制时补一次，别让新标签页
        # 顶着「页数 ?」进打印（计费/预览都按 0 页算）。非 PDF 交给下面的预转换线程补。
        for job in new_jobs:
            if job.page_count > 0 or not job.file_path:
                continue
            if os.path.splitext(job.file_path)[1].lower() != ".pdf":
                continue
            try:
                info = get_pdf_info(job.file_path)
                job.page_count = info.get("page_count", 0)
                job.orientation = info.get("orientation", "") or job.orientation
            except Exception as e:
                logger.debug(f"复制到新标签页时读取 PDF 页数失败: {e}")

        # 末尾空白页：在这个文件上**重新检测一次**（不继承旧结果）。
        # 2026-11-01 现场 bug 的第二半：新标签页只要没跑检测就必然没有 ⚠。
        # 重测而不是纯照抄，是因为旧标签页可能是修复前建的（blank_tail 记错了），
        # 而 one-page 栅格化最多 8 页、几毫秒的事，宁可以这次的结果为准。
        # ⚠ 只写 blank_tail（文件事实）；真正的排除统一由 `_auto_exclude_blank_tail`
        # 按当前的「默认排除末尾空白页」开关落地（2026-11-13，默认开启）；
        # 操作员手动恢复过的单会带 blank_tail_optout，复制后也不会被重排。
        for job in new_jobs:
            path = getattr(job, 'file_path', '') or ''
            if not path or os.path.splitext(path)[1].lower() != ".pdf":
                continue
            if job.page_count <= 0:
                continue        # 连页数都不知道，检测没有意义（blank_tail 只用于末尾 N 页）
            try:
                tail = int(self._detect_blank_tail(path) or 0)
            except Exception as e:
                logger.debug(f"复制到新标签页时重测末尾空白页失败: {e}")
                tail = int(getattr(job, 'blank_tail', 0) or 0)
            job.blank_tail = max(0, min(tail, job.page_count))
            if job.blank_tail <= 0:
                # 没检出空白页 ⇒ 没有"已排除"可言（别留一个点了没反应的恢复态）
                job.blank_undo_range = None
            # 默认开启时复制出来的新单也要真排（2026-11-13）；已排过的/人工否决过的
            # 由 _auto_exclude_blank_tail 自己跳过，不会重复裁。
            self._auto_exclude_blank_tail(job)

        new_key = self._next_tab_key()
        # ── 集合（2026-12-01 Phase 2）：复制到新页要给**新集合 id** ──
        # 复用旧 id 会让两页共用一个集合身份：一页解绑/删成员，另一页的集合跟着散（而且
        # `tab_bundles.json` 里同一个 id 挂在两个标签页下，启动恢复时会互相认领）。
        try:
            if any(self._bundle_bid(j) for j in new_jobs):
                _map = tab_bundles.new_ids_for_copy(self._bundles, new_key, new_jobs)
                for job in new_jobs:
                    _bid = self._bundle_bid(job)
                    if _bid:
                        job.bundle_id = _map.get(_bid, "")
        except Exception as e:
            logger.warning(f"复制到新标签页时重建集合 id 失败（按无集合处理）: {e}")
            for job in new_jobs:
                job.bundle_id = ""
        new_tab = self._make_new_tab()
        new_tab.jobs = new_jobs
        self._config.tabs[new_key] = new_tab

        # 首次添加时间（2026-11-16 用户现场）：这条路不经过"添加文件"那个入口
        # （_on_files_added 的 rows_before == 0 分支），所以工具条上的「首次添加」一直停在
        # 占位符「—」—— 用户看到的就是"这一页明明有文件，时间却不知道"。
        # 文件是**刚刚**复制进来的 ⇒ 首次添加 = 此刻；绝不继承源标签页的 first_added_at
        # （那属于上一张单的开始时刻，会让这一单看起来早了几小时）。
        self._mark_tab_first_added(new_key)

        # 换标签页 = 撤回备份属于旧标签页（与 _switch_tab 同一口径）
        self._cancel_undo_if_active()
        self._current_tab = new_key
        self._config.active_tab = new_key
        self._save_config()
        self._rebuild_table()
        self._refresh_tab_display()
        self._sync_edit_enabled(False)

        # 非 PDF 文件补一次预转换：命中 PDF 缓存则只是把缓存路径/页数接回来
        # （cached_pdf 不写进配置，重启后为空；这一步保证新标签页也能走缓存打印）
        for i, job in enumerate(new_jobs):
            ext = os.path.splitext(job.file_path)[1].lower()
            if ext != ".pdf" and not job.cached_pdf:
                _j_cloud = job_is_from_cloud(job)
                self._start_convert_worker(
                    i, job.file_path, job.engine, tab_key=new_key,
                    from_cloud=_j_cloud,
                    allow_cloud_com=bool(_j_cloud and self._cloud_com_allowed(job)))

        msg = (f"➕ 已把 {len(new_jobs)} 个文件复制到新标签页 {new_key}"
               f"（原标签页 {src_key} 不变，新标签页打印时重新计费）")
        if skipped:
            msg += f"；{len(skipped)} 个文件已丢失被跳过：{'、'.join(skipped[:3])}"
        self._log(msg)
        return new_key


    def _setup_edit_panel(self) -> QWidget:
        """右侧：选中任务的参数编辑面板。"""
        container = QWidget()
        layout = QVBoxLayout(container)
        layout.setContentsMargins(8, 0, 0, 0)

        title = QLabel("⚙ 任务参数")
        title.setObjectName("sectionLabel")
        layout.addWidget(title)

        # ---- 可滚动区域：空间不足时上下滑动，不压缩内容 ----
        scroll = QScrollArea()
        scroll.setWidgetResizable(True)
        scroll.setFrameShape(QScrollArea.NoFrame)
        _enable_smooth_scroll(scroll)

        scroll_content = QWidget()
        scroll_layout = QVBoxLayout(scroll_content)
        scroll_layout.setContentsMargins(0, 0, 0, 0)
        scroll_layout.setSpacing(8)

        gb = QGroupBox("编辑选中任务")
        self._edit_group = gb   # 多选时标题显示文件数（见 _on_table_selection）
        gl = QVBoxLayout(gb)
        gl.setSpacing(10)

        # 份数
        label_copies = QLabel("份数：")
        gl.addWidget(label_copies)
        self._edit_copies = CounterWidget(COPIES_MIN, COPIES_MAX)
        self._edit_copies.valueChanged.connect(self._auto_apply_edit)
        gl.addWidget(self._edit_copies)

        # 双面
        self._label_duplex = QLabel("单/双面：")
        gl.addWidget(self._label_duplex)
        self._edit_duplex = QComboBox()
        self._edit_duplex.addItems(["双面打印", "单面打印"])
        _disable_combo_wheel(self._edit_duplex)
        self._edit_duplex.currentIndexChanged.connect(self._auto_apply_edit)
        gl.addWidget(self._edit_duplex)
        # 打印机不支持自动双面时的说明（文案随打印机档案变，见 _update_duplex_label）
        # ⚠ 必须是**可换行、不参与最小宽度**的窄提示：早期写法把一整句中文塞进不换行的
        #   QLabel，它的 sizeHint（整行文字宽度）会直接把编辑面板的最小宽度撑得比可视区
        #   还宽 ⇒ 窄面板下整行被裁掉、只剩半句（2026-10-17 用户现场截图）。
        #   修法与同一面板的 selectedFileLabel / 备注框**同策略**：wordWrap + 水平
        #   QSizePolicy.Ignored + minimumWidth(0)（宽度完全由面板给，多出来的折行），
        #   颜色与字号交给主题 QSS（QLabel#duplexHint，深浅两套）。缩进 6px 对齐字段。
        self._edit_duplex_hint = QLabel("")
        self._edit_duplex_hint.setObjectName("duplexHint")
        self._edit_duplex_hint.setWordWrap(True)
        self._edit_duplex_hint.setSizePolicy(QSizePolicy.Ignored, QSizePolicy.Preferred)
        self._edit_duplex_hint.setMinimumWidth(0)
        self._edit_duplex_hint.setIndent(6)
        self._edit_duplex_hint.setVisible(False)
        gl.addWidget(self._edit_duplex_hint)

        # 双面模式（仅双面时可用）
        self._label_duplex_mode = QLabel("双面模式：")
        gl.addWidget(self._label_duplex_mode)
        self._edit_duplex_mode = QComboBox()
        self._edit_duplex_mode.addItems(["长边翻转", "短边翻转"])
        _disable_combo_wheel(self._edit_duplex_mode)
        self._edit_duplex_mode.currentIndexChanged.connect(self._auto_apply_edit)
        gl.addWidget(self._edit_duplex_mode)

        # ── 表格版式（2026-11 用户需求 #10）──────────────────────────────────
        # 只在选区里有表格（.xls/.xlsx）时出现，用上下两条分隔线与上面那组参数分开。
        # 面板**只收集参数**：真正的 PageSetup 由表格引擎在转换时写进**临时副本**
        # （xlsx_printer.export_to_pdf(print_options=...)），本工具从不改用户那份 xlsx。
        # 「任务自己的 xlsx_options」为空 = 跟随「选项 → 默认任务参数」那套全局默认；
        # 两处都没配过 ⇒ 引擎完全不碰 PageSetup（旧行为，版式逐像素不变）。
        self._xlsx_sep_top = QFrame()
        self._xlsx_sep_top.setFrameShape(QFrame.HLine)
        self._xlsx_sep_top.setFrameShadow(QFrame.Sunken)
        gl.addWidget(self._xlsx_sep_top)

        self._xlsx_box = QWidget()
        _xl = QVBoxLayout(self._xlsx_box)
        _xl.setContentsMargins(0, 0, 0, 0)
        _xl.setSpacing(6)

        self._label_xlsx = QLabel("表格版式（仅表格文件）")
        self._label_xlsx.setObjectName("sectionHint")
        self._label_xlsx.setWordWrap(True)
        _xl.addWidget(self._label_xlsx)

        _xform = QFormLayout()
        _xform.setContentsMargins(0, 0, 0, 0)
        _xform.setSpacing(6)
        # 排版口径：**标签在上、控件在下**，与面板其余模块（份数 / 单双面 / 双面模式 / DPI…）
        # 完全一致。旧写法是「标签在左、控件在右」：标签列（最长「页边距 上：」）和控件列的
        # 最小宽度叠在一起，模块最小宽度 248px，比面板里任何其它模块都宽 ⇒ 它单独决定了
        # 右侧面板的最小宽度，窗口一窄就从右边缘把内容裁掉（2026-11-03 用户现场截图）。
        # WrapAllRows 之后模块最小宽度 = max(标签, 控件) ≈ 其它模块的一行控件，不再撑宽面板
        # （验收：other/tests/verify_xlsx_panel.py ⑨「模块最小宽度与面板其它模块同量级」）。
        _xform.setRowWrapPolicy(QFormLayout.WrapAllRows)
        _xform.setFieldGrowthPolicy(QFormLayout.AllNonFixedFieldsGrow)
        _xform.setLabelAlignment(Qt.AlignLeft | Qt.AlignVCenter)
        # 控件一律「宽度听面板的」：下拉框按最长条目报最小宽度（「缩放」那档 155px），
        # 于是模块最小宽度仍然是 166、比面板里其它模块（最宽 DPI 126）都宽 ⇒ 面板一窄
        # 就轮到它被裁。与同一面板的 selectedFileLabel / 备注框**同策略**：水平
        # QSizePolicy.Ignored + minimumWidth(0)，宽度完全由面板给。
        def _fit_width(w: QWidget) -> QWidget:
            w.setMinimumWidth(0)
            w.setSizePolicy(QSizePolicy.Ignored, w.sizePolicy().verticalPolicy())
            return w
        # 纯输入框（2026-11-03 用户要求）：这一组数字全部去掉上下箭头 —— 数值范围、两位
        # 小数、「cm」后缀仍由 QDoubleSpinBox 保证，只是不再画那两个按钮（顺带每行省掉
        # ~16px 最小宽度，配合上面的两行式排版不再撑宽面板）。滚轮也一并禁掉：面板可滚动，
        # 滚轮压在数字框上原本会「滚一下就改页边距」并立刻写回任务。
        def _cm_spin(lo: float, hi: float, tip: str) -> QDoubleSpinBox:
            sp = QDoubleSpinBox()
            sp.setRange(lo, hi)
            sp.setDecimals(2)
            sp.setSingleStep(0.1)
            sp.setSuffix(" cm")
            sp.setToolTip(tip)
            _hide_spin_buttons(sp)
            _disable_spin_wheel(sp)
            sp.valueChanged.connect(self._auto_apply_edit)
            return sp

        # 页边距（cm）：与 Excel「页面布局 → 页边距」同名同序
        self._xlsx_margins: dict = {}
        for _key, _cap in (("margin_top_cm", "页边距 上"), ("margin_bottom_cm", "页边距 下"),
                           ("margin_left_cm", "页边距 左"), ("margin_right_cm", "页边距 右")):
            _sp = _cm_spin(0.0, 20.0, "表格打印的页边距（厘米）；只对表格文件生效")
            self._xlsx_margins[_key] = _sp
            _xform.addRow(_cap + "：", _sp)
        self._xlsx_header = _cm_spin(0.0, 10.0, "页眉距纸张上边缘的距离")
        _xform.addRow("页眉：", self._xlsx_header)
        self._xlsx_footer = _cm_spin(0.0, 10.0, "页脚距纸张下边缘的距离")
        _xform.addRow("页脚：", self._xlsx_footer)

        self._xlsx_orientation = _fit_width(_combo(ORIENTATION_LABELS))
        _disable_combo_wheel(self._xlsx_orientation)
        self._xlsx_orientation.setToolTip("表格的纸张方向")
        self._xlsx_orientation.currentIndexChanged.connect(self._auto_apply_edit)
        _xform.addRow("纸张方向：", self._xlsx_orientation)

        self._xlsx_paper = _fit_width(_combo(PAPER_SIZES))
        _disable_combo_wheel(self._xlsx_paper)
        self._xlsx_paper.setToolTip("表格的纸张大小；与全局默认纸张同源")
        self._xlsx_paper.currentIndexChanged.connect(self._auto_apply_edit)
        _xform.addRow("纸张大小：", self._xlsx_paper)

        # 居中行：两个复选框并排本来就报 166px（80+80+间距），比其它模块都宽；外面套一层
        # 「宽度听面板的」容器，换来整块不再决定面板最小宽度。上下叠放而不是并排：面板能拖到
        # 150px 视口，并排时每个复选框各要 80px，「垂直居中」会被切掉半个字（2026-11-03 截图）。
        _xlsx_center_row = _fit_width(QWidget())
        _xcenter = QVBoxLayout(_xlsx_center_row)
        _xcenter.setContentsMargins(0, 0, 0, 0)
        _xcenter.setSpacing(2)
        self._xlsx_center_h = ThemedCheckBox("水平居中", theme_manager=self._theme_manager)
        self._xlsx_center_h.setToolTip("表格内容在纸张左右方向居中")
        self._xlsx_center_h.clicked.connect(self._auto_apply_edit)
        _xcenter.addWidget(self._xlsx_center_h)
        self._xlsx_center_v = ThemedCheckBox("垂直居中", theme_manager=self._theme_manager)
        self._xlsx_center_v.setToolTip("表格内容在纸张上下方向居中")
        self._xlsx_center_v.clicked.connect(self._auto_apply_edit)
        _xcenter.addWidget(self._xlsx_center_v)
        _xform.addRow("居中：", _xlsx_center_row)

        self._xlsx_fit = _fit_width(_combo(FIT_LABELS))
        _disable_combo_wheel(self._xlsx_fit)
        self._xlsx_fit.setToolTip("表格缩放方式；选「无缩放」时用下面的自定义百分比")
        self._xlsx_fit.currentIndexChanged.connect(self._on_xlsx_fit_changed)
        _xform.addRow("缩放：", self._xlsx_fit)

        self._xlsx_scale = QSpinBox()
        self._xlsx_scale.setRange(10, 400)
        self._xlsx_scale.setSingleStep(5)
        self._xlsx_scale.setSuffix(" %")
        self._xlsx_scale.setToolTip("自定义缩放百分比（只在缩放选「无缩放」时使用）")
        # 同上面那组 cm 输入：纯输入框，不画上下箭头，也不吃滚轮
        _hide_spin_buttons(self._xlsx_scale)
        _disable_spin_wheel(self._xlsx_scale)
        self._xlsx_scale.valueChanged.connect(self._auto_apply_edit)
        _xform.addRow("自定义缩放：", self._xlsx_scale)

        self._xlsx_range = _fit_width(_combo(XLSX_RANGE_LABELS))
        _disable_combo_wheel(self._xlsx_range)
        self._xlsx_range.setToolTip(
            "表格打印范围（活动工作表 = 尊重文件里的打印区域 / 整个工作簿 / "
            "忽略打印区域 = 清掉打印区域、按已用区域打 / 选定区域 = 只打下面填的那块区域）")
        self._xlsx_range.currentIndexChanged.connect(self._on_xlsx_range_changed)
        _xform.addRow("打印范围：", self._xlsx_range)

        # 选定区域（2026-11-06 按用户要求加回；小印智能助手也会直接填这一项）：
        # Excel 的「选区」是会话内高亮状态、不存进文件，无人值守 COM 拿不到 —— 所以这里
        # 收的是**地址文本**（A1 或带表名），引擎把它写进临时副本的 PrintArea，源文件不动。
        # 留空/写错时不替用户猜（不拿 UsedRange 顶替），引擎会记「该项未生效」并提示。
        # 但**空框**要预填文件默认区域（2026-11-07 用户要求）：_prefill_xlsx_selection 只在
        # 切到本档且框为空时填一次，填的是文件自己的区域，用户/助手填过的一律不动。
        self._xlsx_selection = _fit_width(QLineEdit())
        self._xlsx_selection.setPlaceholderText("A1:F20 或 Sheet1!A1:F20")
        self._xlsx_selection.setClearButtonEnabled(True)
        self._xlsx_selection.setToolTip(
            "只打印这块区域，例：A1:F20（当前工作表）/ Sheet1!A1:F20（指定工作表）/ "
            "A1:B2,D5:E9（多块区域，逗号分隔）。\n"
            "打印范围选「选定区域」时才生效；区域写错/为空时按文件原有打印区域导出并在日志里提示。\n"
            "小印智能助手可经接口直接填这一项（xlsx_options.selection）。\n"
            "切到本档时若框还空着，会自动填入这个文件默认的区域（文件自带的打印区域，"
            "没有则填已用区域），可随手改。")
        self._xlsx_selection.textChanged.connect(self._on_xlsx_selection_edited)
        self._xlsx_selection.editingFinished.connect(self._on_xlsx_selection_committed)
        _xform.addRow("选定区域：", self._xlsx_selection)

        # 工作表（2026-11-03 用户需求）：默认「跟随文件的活动工作表」，即与在 Excel 里直接
        # Ctrl+P 打出来的那张表一致 —— 没改过这一项的老用户出纸与改动前逐字节相同。
        # 选项列表来自**文件本身**（xlsx_printer.list_worksheet_names 只解 zip 读表名，
        # 不启动 Excel：COM 起一个实例要好几秒，下拉框等不起）；没选中表格、或 .xls 老格式
        # 读不出表名时只剩"跟随"一项。必须复用 _fit_width，否则最长的表名（Excel 上限 31
        # 字符）会把面板最小宽度顶回 166+，整块面板被挤到出横向滚动条。
        self._xlsx_worksheet = _fit_width(_combo([XLSX_WORKSHEET_FOLLOW_LABEL]))
        _disable_combo_wheel(self._xlsx_worksheet)
        self._xlsx_worksheet.setToolTip(
            "这张表格要打哪个工作表（列表就是这个文件里有的表）。"
            "默认「跟随文件」= 打文件上次保存时的那张活动工作表，与在 Excel 里直接打印一致；"
            "打印范围选「整个工作簿」时本项不生效（打全部表）。")
        self._xlsx_worksheet.currentIndexChanged.connect(self._auto_apply_edit)
        _xform.addRow("工作表：", self._xlsx_worksheet)
        _xl.addLayout(_xform)

        # 应用并重新转换（2026-12-01 用户需求）：改了版式不会当场重导（拖动数字框就
        # 重导一次整表太贵），这里给一个显式入口；不点也行 —— 「开始打印」前会静默补一次。
        self._xlsx_reconvert_btn = QPushButton("⟳ 应用并重新转换")
        self._xlsx_reconvert_btn.setObjectName("xlsxReconvertBtn")
        self._xlsx_reconvert_btn.setToolTip(
            "按当前版式重新导出这张表格的 PDF，并刷新页数/方向/费用。\n"
            "不改也可以：点「开始打印」时会先按新参数自动重导一次。\n"
            "只重转当前标签页里选中的表格；一个都没选就重转所有待应用的表格。")
        self._xlsx_reconvert_btn.clicked.connect(self._on_xlsx_reconvert_clicked)
        _xl.addWidget(self._xlsx_reconvert_btn)

        self._xlsx_follow_btn = QPushButton("跟随默认")
        self._xlsx_follow_btn.setToolTip("清掉这个任务自己的版式设置，改用「选项 → 默认任务参数」里那套")
        self._xlsx_follow_btn.clicked.connect(self._on_xlsx_follow_default)
        _xl.addWidget(self._xlsx_follow_btn)

        self._xlsx_note = QLabel("改版式不会当场重导：点「⟳ 应用并重新转换」，或直接开始打印"
                                 "（打印前自动按新参数重导一次，不改原文件）")
        self._xlsx_note.setObjectName("sectionHint")
        self._xlsx_note.setWordWrap(True)
        _xl.addWidget(self._xlsx_note)
        gl.addWidget(self._xlsx_box)

        self._xlsx_sep_bottom = QFrame()
        self._xlsx_sep_bottom.setFrameShape(QFrame.HLine)
        self._xlsx_sep_bottom.setFrameShadow(QFrame.Sunken)
        gl.addWidget(self._xlsx_sep_bottom)

        # 默认整块隐藏（没有表格选中时不该占位置）
        for _w in (self._xlsx_sep_top, self._xlsx_box, self._xlsx_sep_bottom):
            _w.setVisible(False)

        # 表格版式面板里"能被禁用"的控件（供 _sync_xlsx_panel / _sync_edit_enabled 统一置灰）
        self._xlsx_widgets = [
            self._label_xlsx,
            self._xlsx_header, self._xlsx_footer,
            self._xlsx_orientation, self._xlsx_paper,
            self._xlsx_center_h, self._xlsx_center_v,
            self._xlsx_fit, self._xlsx_scale, self._xlsx_range,
            self._xlsx_selection,
            self._xlsx_worksheet,
            self._xlsx_reconvert_btn,
            self._xlsx_follow_btn,
        ]
        self._xlsx_widgets.extend(list(self._xlsx_margins.values()))

        # ── 演示文稿版式（2026-12 用户需求：打印板式与讲义配置）─────────────────
        # 只在选区里有演示文稿（.ppt/.pptx）时出现。面板只收集参数，真正的导出由
        # ppt_printer 在临时副本上做（PowerPoint / WPS 演示原生导出），源文件不动。
        self._ppt_sep_top = QFrame()
        self._ppt_sep_top.setFrameShape(QFrame.HLine)
        self._ppt_sep_top.setFrameShadow(QFrame.Sunken)
        gl.addWidget(self._ppt_sep_top)

        self._ppt_box = QWidget()
        _pl = QVBoxLayout(self._ppt_box)
        _pl.setContentsMargins(0, 0, 0, 0)
        _pl.setSpacing(6)

        self._label_ppt = QLabel("演示文稿版式（仅 PPT 文件）")
        self._label_ppt.setObjectName("sectionHint")
        self._label_ppt.setWordWrap(True)
        _pl.addWidget(self._label_ppt)

        _pform = QFormLayout()
        _pform.setContentsMargins(0, 0, 0, 0)
        _pform.setSpacing(6)
        _pform.setRowWrapPolicy(QFormLayout.WrapAllRows)
        _pform.setFieldGrowthPolicy(QFormLayout.AllNonFixedFieldsGrow)
        _pform.setLabelAlignment(Qt.AlignLeft | Qt.AlignVCenter)

        self._ppt_layout = _fit_width(_combo(PPT_LAYOUT_LABELS))
        _disable_combo_wheel(self._ppt_layout)
        self._ppt_layout.setToolTip(
            "演示文稿的打印板式：幻灯片（每页 1 张）/ 讲义（每页多张）/ 备注页 / 大纲。\n"
            "由 PowerPoint 或 WPS 演示原生导出；LibreOffice 兜底只支持整页幻灯片。")
        self._ppt_layout.currentIndexChanged.connect(self._on_ppt_layout_changed)
        _pform.addRow("打印内容：", self._ppt_layout)

        self._ppt_spp = _fit_width(_combo(PPT_SLIDES_PER_PAGE_LABELS))
        _disable_combo_wheel(self._ppt_spp)
        self._ppt_spp.setToolTip("讲义每页放几张幻灯片（只在「打印内容 = 讲义」时生效）")
        self._ppt_spp.currentIndexChanged.connect(self._auto_apply_edit)
        _pform.addRow("每页幻灯片数：", self._ppt_spp)

        self._ppt_order = _fit_width(_combo(PPT_ORDER_LABELS))
        _disable_combo_wheel(self._ppt_order)
        self._ppt_order.setToolTip(
            "讲义里幻灯片的排列顺序：水平 = 先左右再上下；垂直 = 先上下再左右（只在「讲义」时生效）")
        self._ppt_order.currentIndexChanged.connect(self._auto_apply_edit)
        _pform.addRow("讲义顺序：", self._ppt_order)

        self._ppt_frame = ThemedCheckBox("幻灯片加框", theme_manager=self._theme_manager)
        self._ppt_frame.setToolTip(
            "给每张幻灯片加一圈边框（WPS 原生支持；PowerPoint 由本工具导出后补画）")
        self._ppt_frame.clicked.connect(self._auto_apply_edit)
        _pform.addRow("", self._ppt_frame)

        self._ppt_hidden = ThemedCheckBox("打印隐藏幻灯片", theme_manager=self._theme_manager)
        self._ppt_hidden.setToolTip(
            "把文件里设为「隐藏」的幻灯片也导出（只对本次导出的临时副本取消隐藏，不改原文件）")
        self._ppt_hidden.clicked.connect(self._auto_apply_edit)
        _pform.addRow("", self._ppt_hidden)
        _pl.addLayout(_pform)

        self._ppt_reconvert_btn = QPushButton("⟳ 应用并重新转换")
        self._ppt_reconvert_btn.setObjectName("pptReconvertBtn")
        self._ppt_reconvert_btn.setToolTip(
            "按当前演示文稿版式重新导出这份 PDF，并刷新页数/方向/费用。\n"
            "不改也可以：点「开始打印」时会先按新参数自动重导一次。\n"
            "只重转当前标签页里选中的演示文稿；一个都没选就重转所有待应用的演示文稿。")
        self._ppt_reconvert_btn.clicked.connect(self._on_ppt_reconvert_clicked)
        _pl.addWidget(self._ppt_reconvert_btn)

        self._ppt_follow_btn = QPushButton("跟随默认")
        self._ppt_follow_btn.setToolTip(
            "清掉这个任务自己的演示文稿版式，改用「设置 → 默认任务参数 → 演示文稿」里那套")
        self._ppt_follow_btn.clicked.connect(self._on_ppt_follow_default)
        _pl.addWidget(self._ppt_follow_btn)

        self._ppt_note = QLabel(
            "改版式不会当场重导：点「⟳ 应用并重新转换」，或直接开始打印"
            "（打印前自动按新参数重导一次，不改原文件）。\n"
            "讲义/备注页由 PowerPoint 或 WPS 演示导出；LibreOffice 兜底只支持整页幻灯片。")
        self._ppt_note.setObjectName("sectionHint")
        self._ppt_note.setWordWrap(True)
        _pl.addWidget(self._ppt_note)
        gl.addWidget(self._ppt_box)

        self._ppt_sep_bottom = QFrame()
        self._ppt_sep_bottom.setFrameShape(QFrame.HLine)
        self._ppt_sep_bottom.setFrameShadow(QFrame.Sunken)
        gl.addWidget(self._ppt_sep_bottom)

        for _w in (self._ppt_sep_top, self._ppt_box, self._ppt_sep_bottom):
            _w.setVisible(False)

        self._ppt_widgets = [
            self._label_ppt,
            self._ppt_layout, self._ppt_spp, self._ppt_order,
            self._ppt_frame, self._ppt_hidden,
            self._ppt_reconvert_btn, self._ppt_follow_btn,
        ]

        # ── 封面单独打印（2026-11-02 用户需求）────────────────────────────────
        # 设计初衷：一份 31 页的习题想「第 1 页封面单面、2-31 页双面」。旧办法是在两个
        # 标签页里分别打 1 与 2-31（两个订单、两次计费）。这里做成一个开关：
        # 勾上 → 下面出现第二个"页码选择器"，填**要单面打的页**；其余页照旧两页一张纸。
        # 允许单面页与双面页互相穿插（例如 1 单面 / 2-15 双面 / 16-23 单面 / 24-31 双面），
        # 但不允许重叠 —— 一页不可能既单面又双面，重叠由两处拦住：
        #   ① 本控件自己的行与行之间（RangeListWidget._check_all，红框 + 不可打印）
        #   ② 与「页码范围」求交后静默忽略越界页（`printer_config.simplex_page_set`）
        # 页序/空白占位页全部交给 manual_duplex.file_plans_for_pages（唯一真相）。
        self._edit_simplex = ThemedCheckBox("封面单独打印",
                                            theme_manager=self._theme_manager)
        self._edit_simplex.setToolTip(
            "勾上后，下面填写的页每页各占一张纸、背面留空（= 按单面纸计费），其余页两页一张纸。\n"
            "典型用法：填 1 —— 第 1 页封面单面、其余双面。可以填多段，例如 1,16-23。\n"
            "这些页必须落在「页码范围」之内；单面页与双面页可以互相穿插。\n"
            "勾上后本单由程序自己分两趟打（全程单面 + 中途人工翻一次纸），因为相邻两页\n"
            "不再是同一张纸的两面，驱动自己配对会把封面和正文配到一张纸上。")
        self._edit_simplex.clicked.connect(self._on_simplex_toggled)
        gl.addWidget(self._edit_simplex)

        self._edit_simplex_pages = RangeListWidget()
        self._edit_simplex_pages.rangesChanged.connect(self._auto_apply_edit)
        self._edit_simplex_pages.setVisible(False)
        gl.addWidget(self._edit_simplex_pages)

        # 页码范围
        self._label_range = QLabel("页码范围：")
        gl.addWidget(self._label_range)
        self._edit_page_range = RangeListWidget()
        self._edit_page_range.rangesChanged.connect(self._auto_apply_edit)
        gl.addWidget(self._edit_page_range)

        # 末尾空白页（2026-10-28 用户需求）：只在**检测到**末尾有空白页时可用。
        # 勾上 = 把那几页从本次打印里排掉（排除动作落到 page_range 上，计费/双面配对/
        # 进度条自然跟着变）；默认**不排** —— 白纸也是钱，得让操作员看见再决定。
        self._edit_blank_tail = ThemedCheckBox("排除末尾空白页",
                                            theme_manager=self._theme_manager)
        self._edit_blank_tail.setToolTip(
            "把文件末尾的空白页从本次打印里排掉（页数、费用、双面配对同步按排除后算）。\n"
            "只有检测到末尾有空白页时才可用；取消勾选即恢复。")
        self._edit_blank_tail.clicked.connect(self._on_blank_tail_toggled)
        gl.addWidget(self._edit_blank_tail)

        # 打印引擎
        self._label_engine = QLabel("PDF转换引擎：")
        gl.addWidget(self._label_engine)
        self._edit_engine = QComboBox()
        self._edit_engine.addItems(["Word", "WPS", "LibreOffice"])
        _disable_combo_wheel(self._edit_engine)
        self._edit_engine.currentIndexChanged.connect(self._auto_apply_edit)
        gl.addWidget(self._edit_engine)
        # 引擎可用性**按需**刷新：不再启动时探测（2026-10-24 现场：旧探测会 Dispatch
        # 用户正在用的 Word 并 Quit 掉它）。首次选中 Word 文件重建下拉时会调
        # _refresh_engine_availability；探测本身也已改成完全不碰 COM。

        # 渲染质量（逐文件）
        label_dpi = QLabel("DPI：")
        gl.addWidget(label_dpi)
        self._edit_dpi = QComboBox()
        self._edit_dpi.addItems(["跟随全局(默认)", "高速(200)", "标清(300)", "清晰(400)", "高清(600)"])
        _disable_combo_wheel(self._edit_dpi)
        self._edit_dpi.currentIndexChanged.connect(self._auto_apply_edit)
        gl.addWidget(self._edit_dpi)

        # 打印缩放（2026-11-18 用户需求）：用户在 Windows 驱动对话框里看到的那一组
        # 「缩放(%)：调整为可打印区域大小 / 实际大小 / 自定义」。**这一行是全局设置**，
        # 不是逐文件参数 —— 一批里的多份文件常常被合并成一个 PDF 一次打印（`_print_merged_group`），
        # 物理缩放在一次 print_pdf 里只能有一个值，做成分文件就会出现"同一张纸正反面尺度不同"。
        # 所以它不走 `_auto_apply_edit`（不写 job），改的是 PrinterConfig，下一批打印生效；
        # 与「选项 → 打印缩放…」对话框是同一份配置的两个入口（互相实时同步）。
        self._label_scale = QLabel("缩放：")
        gl.addWidget(self._label_scale)
        _scale_row = QHBoxLayout()
        _scale_row.setContentsMargins(0, 0, 0, 0)
        _scale_row.setSpacing(6)
        self._edit_scale_mode = QComboBox()
        self._edit_scale_mode.addItems(list(SCALE_PANEL_LABELS))
        _disable_combo_wheel(self._edit_scale_mode)
        # 面板最窄被拖到 ~180px：下拉按可用宽度收缩、但保底 60px，
        # 否则按最长项要 ~200px，会把整个编辑面板的最小宽度顶回 240px 以上
        # —— verify_duplex_hint_layout 量的就是这个。
        # 2026-11-18 用户反馈「文字和数字的比例不对，文字要大一些」：数字框改成固定窄框
        # （`_edit_scale_percent` 只有 "100 %" 几个字符），剩下的宽度全给下拉 —— 否则
        # 下拉连"适合可打印区"都显示不全（现场截图里只剩「适合」+ 省略号）。
        self._edit_scale_mode.setMinimumWidth(60)
        self._edit_scale_mode.setSizeAdjustPolicy(
            QComboBox.AdjustToMinimumContentsLengthWithIcon)
        self._edit_scale_mode.setMinimumContentsLength(4)
        self._edit_scale_mode.setSizePolicy(QSizePolicy.Expanding, QSizePolicy.Fixed)
        # 弹层列表单独放宽：合上时下拉可能还剩省略号，但点开必须能看全整句
        # （2026-11-18 第二次反馈「继续加大文字所占的比例」—— 文字区优先，数字只能占最窄）。
        self._edit_scale_mode.view().setMinimumWidth(176)
        _scale_row.addWidget(self._edit_scale_mode, 1)
        self._edit_scale_percent = QSpinBox()
        self._edit_scale_percent.setRange(SCALE_PERCENT_MIN, SCALE_PERCENT_MAX)
        self._edit_scale_percent.setSingleStep(5)
        self._edit_scale_percent.setSuffix("%")
        self._edit_scale_percent.setAlignment(Qt.AlignCenter)
        self._edit_scale_percent.setMinimumWidth(0)
        # 数字框固定成"刚好放下 400%"的窄框：宽度不再随面板伸缩，
        # 面板变窄时省下来的像素全部归下拉文字（比例 2.5:1 以上）。
        self._edit_scale_percent.setFixedWidth(64)
        # keyboardTracking=False：逐字输入（1 → 15 → 150）不逐位夹到下限/触发落盘，
        # 只有回车/失焦/点上下箭头才发一次 valueChanged。
        self._edit_scale_percent.setKeyboardTracking(False)
        _hide_spin_buttons(self._edit_scale_percent)
        _scale_row.addWidget(self._edit_scale_percent, 0)
        gl.addLayout(_scale_row)
        self._label_scale_hint = QLabel("")
        self._label_scale_hint.setObjectName("sectionHint")
        self._label_scale_hint.setWordWrap(True)
        # 与 duplexHint / selectedFileLabel 同策略：折行 + 水平 Ignored + 最小宽 0，
        # 否则这句说明会把编辑面板的最小宽度撑起来（窄面板下就是"整句被裁掉"）
        self._label_scale_hint.setMinimumWidth(0)
        self._label_scale_hint.setSizePolicy(QSizePolicy.Ignored, QSizePolicy.Preferred)
        gl.addWidget(self._label_scale_hint)
        self._edit_scale_mode.currentIndexChanged.connect(self._on_scale_edit_changed)
        self._edit_scale_percent.valueChanged.connect(self._on_scale_edit_changed)
        # 启动时没有选中文件 ⇒ 先灰着（_on_table_selection 选中文稿后再放开）
        self._scale_row_usable = False
        self._set_scale_edit_enabled(False)

        # 图片方向（仅图片文件可用）：auto=自动 / landscape=横向 / portrait=竖向
        self._label_img_orientation = QLabel("图片方向：")
        gl.addWidget(self._label_img_orientation)
        self._edit_img_orientation = QComboBox()
        self._edit_img_orientation.addItems(["自动方向", "横向", "竖向"])
        _disable_combo_wheel(self._edit_img_orientation)
        self._edit_img_orientation.currentIndexChanged.connect(self._auto_apply_edit)
        gl.addWidget(self._edit_img_orientation)

        gl.addStretch()

        # 统一管理：无选中任务时全部禁用
        self._edit_widgets = [
            label_copies, self._edit_copies,
            self._label_duplex, self._edit_duplex,
            self._label_duplex_mode, self._edit_duplex_mode,
            self._edit_simplex, self._edit_simplex_pages,
            self._label_range, self._edit_page_range,
            self._edit_blank_tail,
            self._label_engine, self._edit_engine,
            label_dpi, self._edit_dpi,
            self._label_img_orientation, self._edit_img_orientation,
        ]
        # 表格版式那组控件一起纳入统一置灰（选中非表格文件时它们整块是隐藏的）
        self._edit_widgets.extend(getattr(self, "_xlsx_widgets", None) or [])
        # 演示文稿版式那组控件同样纳入统一置灰
        self._edit_widgets.extend(getattr(self, "_ppt_widgets", None) or [])
        for w in self._edit_widgets:
            w.setEnabled(False)

        scroll_layout.addWidget(gb)

        # 当前选中文件信息
        self._selected_file_label = QLabel("(未选中任务)")
        self._selected_file_label.setObjectName("selectedFileLabel")
        self._selected_file_label.setWordWrap(True)
        # 水平尺寸策略 Ignored：不因内容（长路径）撑宽右侧面板，宽度由布局/视口决定
        self._selected_file_label.setSizePolicy(QSizePolicy.Ignored, QSizePolicy.Preferred)
        scroll_layout.addWidget(self._selected_file_label)

        scroll_layout.addStretch()
        scroll.setWidget(scroll_content)

        # ── 备注：右侧面板下半部分常驻区域，与上方任务参数用垂直分隔条隔开（高度可拖拽调节）──
        remark_gb = QGroupBox("备注")
        remark_gl = QVBoxLayout(remark_gb)
        remark_gl.setContentsMargins(8, 8, 8, 8)
        self._label_remark = QLabel("订单备注（选填，最多 100 字；云端订单自动同步）")
        # 面板可以拖到 ~170px 宽，这行不换行就会被右侧裁掉半句（2026-11-03 现场截图），
        # 换行后窄面板下也是完整一句话。
        self._label_remark.setWordWrap(True)
        self._label_remark.setObjectName("sectionHint")
        remark_gl.addWidget(self._label_remark)
        self._edit_remark = QPlainTextEdit()
        self._edit_remark.setPlaceholderText("给该订单添加备注（最多 100 字）")
        # 宽度修复：QPlainTextEdit 默认 sizeHint 有较大的最小宽度，会把右侧面板强制撑宽；
        # 设最小宽度 0 + 水平 Ignored（宽度完全由面板布局决定，与 selected_file_label 同策略）
        self._edit_remark.setMinimumWidth(0)
        self._edit_remark.setSizePolicy(QSizePolicy.Ignored, QSizePolicy.Expanding)
        self._edit_remark.textChanged.connect(self._on_remark_edited)
        remark_gl.addWidget(self._edit_remark, 1)

        # 垂直分隔条：上方任务参数（可滚动） + 下方备注（常驻），高度由用户拖拽调节
        v_splitter = QSplitter(Qt.Vertical)
        v_splitter.addWidget(scroll)
        v_splitter.addWidget(remark_gb)
        v_splitter.setStretchFactor(0, 1)
        v_splitter.setStretchFactor(1, 0)
        v_splitter.setCollapsible(1, False)  # 备注区不可折叠（常驻）
        v_splitter.setSizes([580, 60])       # 初始：参数区占满，备注区约两行（≈60px），可拖拽调高
        layout.addWidget(v_splitter, 1)

        # 最小宽度：右侧面板的最小宽度必须 ≥「滚动内容的最小宽度 + 竖滚动条 + 边框」。
        # 旧代码把最小宽度砍到 `_hint_w // 2`（为了多给左侧文件表格腾空间），代价是面板拖到
        # 最窄时视口只剩 134px、而内容要 148px ⇒ 底部冒出横向滚动条（2026-11-03 用户现场）。
        # 现在改成「内容真需要多少就多少」，并在显隐变化后重算（见 _sync_edit_panel_min_width）。
        self._edit_scroll = scroll
        self._edit_scroll_content = scroll_content
        self._edit_panel = container
        self._sync_edit_panel_min_width()

        return container

    def _sync_edit_panel_min_width(self) -> None:
        """把右侧任务参数面板的最小宽度对齐到「内容真正需要的最小宽度」。

        为什么不用 `minimumSizeHint().width() // 2` 那种写法：面板是可滚动区域，砍半之后
        内容比视口宽，Qt 就画一条横向滚动条 —— 参数面板变最窄时底部永远挂着一条，
        看起来像布局坏了。表格版式模块（仅表格文件）出现/消失会改变内容最小宽度，
        所以表选择变化时也要重算一次。"""
        content = getattr(self, "_edit_scroll_content", None)
        scroll = getattr(self, "_edit_scroll", None)
        panel = getattr(self, "_edit_panel", None)
        if content is None or scroll is None or panel is None:
            return
        lay = content.layout()
        if lay is not None:
            lay.invalidate()   # 显隐刚变过：先让布局重新算，minimumSizeHint 才是新的
            lay.activate()
        # 面板减去滚动视口的那部分宽度 = 面板布局左右边距 + 滚动区边框 + 竖向滚动条。
        # 少算这几像素就会在最窄时冒横向滚动条，所以再留 2px 给不同 DPI 的取整。
        margin = 0
        panel_lay = panel.layout()
        if panel_lay is not None:
            m = panel_lay.contentsMargins()
            margin = m.left() + m.right()
        chrome = (margin
                  + scroll.frameWidth() * 2
                  + scroll.verticalScrollBar().sizeHint().width()
                  + 2)
        panel.setMinimumWidth(content.minimumSizeHint().width() + chrome)

    def _setup_button_bar(self) -> QHBoxLayout:
        """底部按钮栏。"""
        layout = QHBoxLayout()

        self._btn_clear = QPushButton("✖ 清空列表")
        self._btn_clear.clicked.connect(self._on_clear_list)
        layout.addWidget(self._btn_clear)

        # ── 「空白页率」常显（2026-11-23 用户需求）──
        # 一单里单面文件多时，背面空着的纸占比会很高（25 页单面 + 9 页双面 = 74%）。
        # 以前只有点了「开始打印」、且达到阈值，才在确认框里看到这个数；现在列表下方
        # 就把"多少张里多少张背面空、要不要拆"直接写着，加删文件时即时更新。
        # 纯提示：不拦截打印、不改变任何闸门（真正的判定仍在 blank_split.py + PrintWorker）。
        layout.addSpacing(10)
        self._blank_rate_label = QLabel("")
        self._blank_rate_label.setObjectName("blankRateLabel")
        self._blank_rate_label.setVisible(False)
        self._blank_rate_label.setToolTip(
            "按当前列表估算：一共要出多少张纸，其中多少张只有一面有内容（背面空白）。\n"
            "超过阈值（人工翻纸 40%、自动双面机型 60%，可在「选项 → 空白页率拆单…」改）时，\n"
            "点「开始打印」会先问要不要拆成两次打。")
        layout.addWidget(self._blank_rate_label)

        # 「单面文件优先打印」（2026-12-01 Phase 3）：把整份单面的文件排到最前、捆成一块。
        # 与上面的空白页率是同一件事的两种走法 —— 那个是在打印时拆单（要先问一句），
        # 这个是操作员在列表里一键排好（可撤销），打完单面那叠直接取走。
        self._btn_simplex_first = QPushButton("单面文件优先打印")
        self._btn_simplex_first.setObjectName("simplexFirstBtn")
        self._btn_simplex_first.setToolTip(
            "把整份只需单面的文件排到列表最前面，2 个以上时捆成一个集合"
            "（Ctrl+Z 可撤销）。\n"
            "页数还不知道的文件、以及混着双面文件的集合不参与（不劈开集合）。")
        self._btn_simplex_first.clicked.connect(self._on_simplex_first)
        layout.addWidget(self._btn_simplex_first)

        # 撤回定时器：清空后 5 秒内可撤回（每个标签页独立备份）
        self._clear_undo_timer = QTimer(self)
        self._clear_undo_timer.setSingleShot(True)
        self._clear_undo_timer.timeout.connect(self._on_undo_expired)

        layout.addStretch()

        # ── 「🖨 打印列表」自动弹出开关（2026-11 用户需求）──
        # 那个常驻窗（攒批列表 + 本机队列）在"有任务在打 / 有活排队 / 出纸槽里有纸叠等
        # 第 2 趟"时会自己出现；有用户嫌每次打印都弹一下很烦 ⇒ 给主界面一个开关控制
        # 自动弹出。关掉 = 绝不自动弹出，窗口只在操作员点底部
        # 「🖨 打印中 N · 排队 M」/「🖐 攒批 …」时打开；空闲时两种设置都照样自动收起。
        # 纯显示偏好（不参与任何打印/攒批闸门）⇒ 永远可见、不灰。
        self._chk_print_list_auto = ThemedCheckBox(
            "🖨 打印列表自动弹出", theme_manager=self._theme_manager)
        self._chk_print_list_auto.setToolTip(
            "勾上（默认）：有任务在打 / 排队 / 出纸槽里有纸叠等第 2 趟时，"
            "自动弹出「打印列表」窗口。\n"
            "取消：不再自动弹出；要看队列时点底部「🖨 打印中 N · 排队 M」"
            "（或「🖐 攒批 …」）手动打开。\n"
            "两种设置下，空闲（没在打、没排队、没纸叠）后窗口都会自动收起。")
        self._chk_print_list_auto.toggled.connect(self._on_print_list_auto_toggled)
        layout.addWidget(self._chk_print_list_auto)

        # ── 攒批模式（多任务合并翻纸，2026-10）──
        # 只对「无自动双面器、需人工翻纸」的机型有意义（HP LaserJet 1020 等）：
        # 开启后需手动双面的打印请求不再各自翻一次纸，第 1 趟连续打进同一叠，
        # 人工点一次「开始第 2 趟」把整叠打完。攒批期间其余打印请求一律排队。
        # ⚠ **这项只对需人工翻纸的机型显示**（_sync_stack_button 按 _stack_applicable 显隐）：
        #    自动双面的机器一次成型，合并翻纸纯属多余，能力未确认的也不给入口（2026-10 用户要求）。
        # 复选框一律用 ThemedCheckBox：QSS 只画方框底色，勾选态的「✓」由
        # ThemedCheckBox.paintEvent 自己绘制。用原生 QCheckBox 会只剩一块**实心方块**
        # （没有对号），与「管理员自行打印/启用云端功能/启用接单」的观感不一致。
        self._chk_stack_mode = ThemedCheckBox("🖐 攒批模式", theme_manager=self._theme_manager)
        self._chk_stack_mode.setToolTip(
            "多任务合并翻纸：把连续多个打印任务的第 1 趟先堆进出纸槽，"
            "最后统一翻一次纸打完整个纸叠。\n"
            "只对「无自动双面器、需人工翻纸」的打印机显示 —— 自动双面的机器一次成型、"
            "不需要攒批，这一项会隐藏。\n"
            "攒批期间出纸槽被这一叠独占，其它打印请求会排队等这一叠打完。")
        self._chk_stack_mode.toggled.connect(self._on_stack_mode_toggled)
        layout.addWidget(self._chk_stack_mode)

        # 攒批入口：**只在出纸槽里真有纸叠时出现**（2026-10-21 用户要求）——
        # 列表窗本身随模式常驻（_sync_stack_list_visible），空纸叠时再挂一个「🖐 攒批」
        # 只会和左边「🖐 攒批模式」复选框并排被读成"第二个开关"。有纸叠时文字带读数
        # （`N张/M单（已取走 R）`），点它 = 把被收起的列表重新叫出来。
        self._btn_stack = QPushButton("🖐 攒批列表")
        self._btn_stack.setToolTip(
            "打开「打印列表」：看正在打印 / 排队中的任务，以及已攒（等第 2 趟）的纸。\n"
            "第 2 趟也从那个窗口发起。只在真有纸叠或排队任务时出现。\n"
            "关掉「🖨 打印列表自动弹出」后，这里是打开窗口的唯一入口。")
        self._btn_stack.clicked.connect(self._on_stack_button)
        self._btn_stack.setVisible(False)
        layout.addWidget(self._btn_stack)

        # 视觉分隔：左边是「设置类」控件（攒批开关 / 纸叠入口），右边是页面唯一的主操作
        # 「开始打印」。两者紧挨着容易被读成同一组，故插一道短竖线做分组。
        # 颜色与粗细由 QSS（styles_dark/light.qss 的 QFrame#vSepBottomBar）给，
        # 不用 QFrame 自带的 VLine 形状 —— 它按调色板画线，深色主题下几乎看不见。
        # 纯装饰：不参与业务、无信号、不随攒批状态显隐（始终分隔左右两组）。
        layout.addSpacing(12)
        self._btnbar_sep = QFrame()
        self._btnbar_sep.setObjectName("vSepBottomBar")
        self._btnbar_sep.setFrameShape(QFrame.NoFrame)
        self._btnbar_sep.setFixedSize(1, 22)
        self._btnbar_sep.setAttribute(Qt.WA_StyledBackground, True)
        layout.addWidget(self._btnbar_sep)
        layout.addSpacing(12)

        self._btn_start = QPushButton("▶ 开始打印")
        self._btn_start.setObjectName("btnStartPrint")
        self._btn_start.setToolTip("开始打印当前标签页（快捷键 Ctrl+Enter）")
        self._btn_start.clicked.connect(self._on_start_print)
        layout.addWidget(self._btn_start)

        return layout

    # ---- 数据 → UI ----

    def _load_config_to_ui(self):
        """将配置数据同步到 UI 控件。"""
        # 先加载打印机列表，再设置当前选中项
        self._refresh_printer_list()
        self._printer_combo.setCurrentText(self._config.printer_name)

        # 配置 → UI：屏蔽信号，避免加载时触发「开启桌面副本」的确认框
        self._keep_temp_check.blockSignals(True)
        self._keep_temp_check.setCurrentIndex(1 if self._config.keep_temp_pdf else 0)
        self._keep_temp_check.blockSignals(False)

        # 攒批模式开关（配置 → UI；加载期间屏蔽信号，避免把保存又触发一遍）
        self._chk_stack_mode.blockSignals(True)
        self._chk_stack_mode.setChecked(bool(self._config.duplex_stack_mode))
        self._chk_stack_mode.blockSignals(False)
        # 「打印列表」自动弹出开关（配置 → UI；同样屏蔽信号，加载不落盘）
        self._chk_print_list_auto.blockSignals(True)
        self._chk_print_list_auto.setChecked(bool(self._config.print_list_auto_show))
        self._chk_print_list_auto.blockSignals(False)
        self._sync_stack_button()

        # 全局渲染 DPI
        dpi_map = {0: 0, 200: 1, 300: 2, 400: 3, 600: 4}
        self._render_dpi_combo.setCurrentIndex(dpi_map.get(self._config.render_dpi, 0))

        # 打印缩放（右侧面板那一行 + 选项菜单对话框共用同一份配置）
        self._sync_scale_edit()

        # 附加服务
        self._delivery_onoff_combo.blockSignals(True)
        self._delivery_onoff_combo.setCurrentIndex(1 if self._config.delivery_enabled else 0)
        self._delivery_onoff_combo.blockSignals(False)

        # 刷新派送地点列表
        self._delivery_location_combo.blockSignals(True)
        self._delivery_location_combo.clear()
        self._delivery_location_combo.addItems(list(self._config.delivery_percentages.keys()))
        idx = self._delivery_location_combo.findText(self._config.delivery_location)
        if idx >= 0:
            self._delivery_location_combo.setCurrentIndex(idx)
        self._delivery_location_combo.blockSignals(False)

        delivery_on = self._config.delivery_enabled
        self._delivery_location_combo.setEnabled(delivery_on)
        self._delivery_percent_label.setText(
            f"{self._config.delivery_percentages.get(self._config.delivery_location, 0.0):.0f}%")

        self._urgency_combo.blockSignals(True)
        self._urgency_combo.setCurrentText(self._config.urgency)
        self._urgency_combo.blockSignals(False)

        urgency_price = 0.0 if self._config.urgency == "低" else self._config.urgency_prices.get(self._config.urgency, 0.0)
        self._urgency_price_label.setText(f"{urgency_price:.2f} 元")

        self._cover_page_onoff_combo.blockSignals(True)
        self._cover_page_onoff_combo.setCurrentIndex(1 if self._config.cover_page else 0)
        self._cover_page_onoff_combo.blockSignals(False)

        self._cover_page_price_label.setText(f"{self._config.cover_page_price:.2f} 元")

        self._rebuild_table()
        # 刷新订单号显示（初始加载时 _refresh_tab_display 中 hasattr 跳过了）
        if hasattr(self, '_order_number_label') and self._order_number_label:
            tb = self._config.tabs.get(self._current_tab)
            jobs = tb.jobs if tb else []
            order_num = ""
            for j in jobs:
                if j.order_number:
                    order_num = j.order_number
                    break
            self._order_number_label.setText(f"📋 {order_num}" if order_num else "📋 未分配订单号")

        # 初始加载后，用当前标签页的附加服务覆盖全局默认值
        tab = self._config.tabs.get(self._current_tab)
        if tab:
            self._sync_tab_settings_to_ui(tab)

        # v4.2：成员名单初始化 —— 本地模式立即从本地收支数据读取（云端模式等连接后由 _conn_sync_worker 刷新）
        if not self._config.cloud_enabled:
            self._refresh_owner_names_from_local()
            if hasattr(self, '_owner_combo') and self._owner_combo:
                self._update_owner_combo_items()

    def _refresh_printer_list(self):
        """刷新下拉列表中的系统打印机。

        重建期间**屏蔽信号**：clear()/addItem() 时"当前项"只是中间态，会让攒批入口闪一下；
        更要紧的是顶栏的 currentIndexChanged 现在会同步 config.printer_name，而
        _load_config_to_ui 紧接着还要拿 config 里存的名字 setCurrentText —— 中间态回写会把
        用户存的打印机名清成空串（随后静默回退系统默认打印机）。
        """
        current = self._printer_combo.currentText().strip()
        self._printer_combo.blockSignals(True)
        try:
            self._printer_combo.clear()
            # 空选项 = 系统默认打印机
            self._printer_combo.addItem("（系统默认打印机）", "")
            printers = list_system_printers()
            for name in printers:
                self._printer_combo.addItem(name, name)
            # 如果当前有选中的打印机，尝试恢复
            if current:
                idx = self._printer_combo.findText(current)
                if idx >= 0:
                    self._printer_combo.setCurrentIndex(idx)
                elif not self._printer_missing_warned:
                    # 原打印机已不存在/改名 → 静默回退默认，仅提示一次（避免每次刷新都弹窗）
                    self._printer_missing_warned = True
                    self._log(f"⚠ 打印机「{current}」已不存在或改名，已回退到系统默认打印机")
                    QMessageBox.warning(
                        self, "打印机不可用",
                        f"打印机「{current}」已不存在或改名。\n已自动切换为系统默认打印机。",
                    )
        finally:
            self._printer_combo.blockSignals(False)
        # 列表重建/回退后重新评估攒批入口（换到自动双面的队列就该收起来）
        self._sync_stack_button()

    def _on_printer_selection_changed(self, _index: int = 0):
        """顶栏换选打印机 → 攒批入口的显隐与生效性立刻跟着变（2026-10 用户要求）。

        攒批只对「不支持自动双面、双面需人工翻纸」的机型开放 ⇒ 换成自动双面的队列要马上收起来，
        不能等下一次刷新。这里只把选择同步进内存（落盘仍走 _save_config 的唯一入口，
        与 _sync_ui_to_config 从下拉框读 printer_name 是同一口径）。
        """
        try:
            data = self._printer_combo.currentData()
            self._config.printer_name = data if data else ""
        except Exception as e:
            logger.debug(f"切换打印机时同步选择失败: {e}")
        self._sync_stack_button()
        # 换了队列 ⇒ 双面能力要按**新队列**重判并提示（换成未盖章的机型时，
        # 双面请求会悄悄回到驱动自带的手动双面向导 —— 见 _warn_if_duplex_capability_unknown）
        self._warn_if_duplex_capability_unknown()

    def _on_refresh_printers(self):
        """刷新打印机列表按钮回调。"""
        self._refresh_printer_list()
        self._log("已刷新打印机列表")

    def _on_price_changed(self):
        """附加服务开关/选择变更 → 刷新只读价格显示并重算费用（价格本身不可在主界面编辑）。"""
        self._update_price_labels()
        for row in range(self._table.rowCount()):
            self._recalc_row_cost(row)
        self._update_total_cost()
        self._save_config()

    def _update_price_labels(self):
        """刷新主界面只读价格标签。价格由 _sync_pricing 从云端 /api/pricing 或本地配置同步，
        主界面不再提供价格编辑入口（统一在「收支统计 → 设置」维护）。"""
        if hasattr(self, '_simplex_price_label') and self._simplex_price_label:
            self._simplex_price_label.setText(f"{self._config.simplex_price:.2f} 元/张")
        if hasattr(self, '_duplex_price_label') and self._duplex_price_label:
            self._duplex_price_label.setText(f"{self._config.duplex_price:.2f} 元/张")
        if hasattr(self, '_delivery_percent_label') and self._delivery_percent_label:
            loc = self._delivery_location_combo.currentText() if hasattr(self, '_delivery_location_combo') else self._config.delivery_location
            self._delivery_percent_label.setText(f"{self._config.delivery_percentages.get(loc, 0.0):.0f}%")
        if hasattr(self, '_urgency_price_label') and self._urgency_price_label:
            level = self._urgency_combo.currentText() if hasattr(self, '_urgency_combo') else self._config.urgency
            price = 0.0 if level == "低" else self._config.urgency_prices.get(level, 0.0)
            self._urgency_price_label.setText(f"{price:.2f} 元")
        if hasattr(self, '_cover_page_price_label') and self._cover_page_price_label:
            self._cover_page_price_label.setText(f"{self._config.cover_page_price:.2f} 元")

    def _sync_pricing(self, from_thread: bool = False, cache_dir: str | None = None):
        """从价格权威源同步打印价格到 self._config（含本地标签页的首页价）。

        权威顺序（2026-12-02 现场：断网后价格跳回 0.2/0.3，与云端 0.3/0.4 对不上账）：
          1. 云端模式：服务器 pricing.json（/api/pricing 无需鉴权）—— 成功即顺手写一份
             本地兜底缓存 pricing_cache.json；
          2. 云端连不上（离线/后端挂了）：用兜底缓存里**上一次云端成功的价格**，
             不再缩回 print_config 里可能已经过期的旧值；
          3. 本地模式：兜底缓存（云端最后一版 / 本机在「收支统计 → 设置」里最后一次保存的价）
             → 没有就退回 print_data.json 的 config.pricing。

        全都拿不到时保留现有 print_config.json 缓存值，不打断启动。
        from_thread=True 表示在后台线程调用（启动 / 连线同步 / 每秒巡检），仅更新配置并保存，
        UI 刷新经 _pricingSynced 信号回主线程。"""
        try:
            data_dir = cache_dir or paths.get_app_data_dir()
            new_pricing: dict | None = None
            source = ""
            if self._config.cloud_enabled and self._cloud_client and self._cloud_client.api_url:
                try:
                    resp = http_requests.get(f"{self._cloud_client.api_url}/api/pricing", timeout=8)
                    data = resp.json() if resp.ok else {}
                    if data.get("success") and isinstance(data.get("pricing"), dict):
                        new_pricing = data["pricing"]
                        source = "云端"
                except Exception:
                    pass
                if new_pricing:
                    self._persist_pricing_cache(data_dir, new_pricing, "cloud")
                else:
                    cached = pricing_cache.load_with_meta(data_dir)
                    if cached:
                        new_pricing = cached["pricing"]
                        source = f"云端兜底缓存（{cached['fetched_at'] or '时间未知'} 同步）"
            else:
                cached = pricing_cache.load_with_meta(data_dir)
                if cached:
                    new_pricing = cached["pricing"]
                    source = f"价格兜底缓存（{cached['fetched_at'] or '时间未知'}）"
                if not new_pricing:
                    # 缓存还没有（从没用过云端 / 本机首次运行）→ 读收支统计本地配置
                    local = load_local_data_file()
                    if local and isinstance(local.get("config"), dict):
                        p = local["config"].get("pricing")
                        if isinstance(p, dict) and pricing_cache.normalize(p):
                            new_pricing = p
                            source = "本地收支配置"
            if not new_pricing:
                return

            changed = False
            sp = new_pricing.get("simplex_price")
            if isinstance(sp, (int, float)) and sp > 0:
                if abs(self._config.simplex_price - float(sp)) > 1e-9:
                    changed = True
                self._config.simplex_price = float(sp)
            dp = new_pricing.get("duplex_price")
            if isinstance(dp, (int, float)) and dp > 0:
                if abs(self._config.duplex_price - float(dp)) > 1e-9:
                    changed = True
                self._config.duplex_price = float(dp)
            cp = new_pricing.get("cover_page_price")
            if isinstance(cp, (int, float)):
                if abs(self._config.cover_page_price - float(cp)) > 1e-9:
                    changed = True
                self._config.cover_page_price = float(cp)
            pct_map = new_pricing.get("delivery_percentages")
            if isinstance(pct_map, dict) and pct_map:
                clean_pct = {str(k): float(v) for k, v in pct_map.items()}
                if self._config.delivery_percentages != clean_pct:
                    changed = True
                self._config.delivery_percentages = clean_pct
            up_map = new_pricing.get("urgency_prices")
            if isinstance(up_map, dict) and up_map:
                clean_up = {str(k): float(v) for k, v in up_map.items()}
                # 按业务顺序重排（低→中→高），保证主界面优先级下拉顺序稳定
                clean_up = {k: clean_up[k] for k in _sort_urgency_keys(list(clean_up.keys()))}
                if self._config.urgency_prices != clean_up:
                    changed = True
                self._config.urgency_prices = clean_up
            # 本地标签页（无云端订单）的首页价跟随全局价格；云端订单标签页保留任务下发值
            for tab in self._config.tabs.values():
                if not any(getattr(j, 'order_id', 0) for j in tab.jobs):
                    if abs((tab.cover_page_price or 0) - self._config.cover_page_price) > 1e-9:
                        changed = True
                        tab.cover_page_price = self._config.cover_page_price
            self._pricing_source = source
            if changed:
                # from_thread=True 时本方法跑在价格同步后台线程 → 显式禁止读 UI 控件
                self._save_config(sync_ui=not from_thread)
                # 标记价格变化，由主线程 _on_pricing_synced 打日志（此处可能在后台线程执行，不能直接 _log）
                self._pricing_changed_flag = True
            if from_thread:
                self._pricingSynced.emit()
            else:
                self._on_pricing_synced()
        except Exception as e:
            logger.debug(f"同步打印价格失败: {e}")

    def _persist_pricing_cache(self, data_dir: str, pricing: dict, source: str) -> None:
        """写兜底缓存，但**内容没变就不写**，并把写后的 mtime 记成巡检基线。

        不这么做会形成自激循环：云端同步 → 写 pricing_cache.json → 下一秒巡检到 mtime 变了
        → 再同步 → 再写……每 3 秒打一次后端，纯属自残。"""
        try:
            if pricing_cache.normalize(pricing) == (pricing_cache.load(data_dir) or {}):
                return
            pricing_cache.save(data_dir, pricing, source)
            path = pricing_cache.cache_path(data_dir)
            try:
                self._pricing_watch_mtime[path] = os.path.getmtime(path)
            except OSError:
                pass
        except Exception as e:
            logger.debug(f"写价格兜底缓存失败: {e}")

    def _pricing_source_files(self) -> list[str]:
        """价格来源文件：一变就该重同步（不用等 300 秒轮询）。

        - `pricing_cache.json`：云端同步成功写的兜底缓存，也是本地模式下主界面价的第一来源；
        - `pricing_touch.json`：经本机「收支统计」页改云端价格后，本地服务写的“改过了”标记；
        - 本地模式再盯 `print_data.json`（页面在本地模式下把价格存在这里）。
        """
        data_dir = paths.get_app_data_dir()
        files = [pricing_cache.cache_path(data_dir)]
        if self._config.cloud_enabled:
            files.append(os.path.join(data_dir, "pricing_touch.json"))
        else:
            try:
                from stats_server import _DEFAULT_DATA_FILE
                files.append(_DEFAULT_DATA_FILE)
            except Exception:
                pass
        return files

    def _maybe_resync_pricing(self):
        """每秒巡检：价格来源文件一改就重同步（本地/云端改价不再靠 300 秒轮询）。

        首次见到某个文件只记基线、不触发；触发后至少隔 3 秒才允许下一次，避免
        页面连续保存时起一串后台线程。"""
        try:
            now = time.time()
            if now - getattr(self, "_pricing_resync_at", 0.0) < 3.0:
                return
            watch = getattr(self, "_pricing_watch_mtime", None)
            if watch is None:
                watch = self._pricing_watch_mtime = {}
            changed = False
            for path in self._pricing_source_files():
                try:
                    mtime = os.path.getmtime(path) if os.path.exists(path) else 0.0
                except OSError:
                    mtime = 0.0
                if watch.get(path) != mtime:
                    if path in watch:        # 首次只是记基线，不触发
                        changed = True
                    watch[path] = mtime
            if not changed:
                return
            self._pricing_resync_at = now
            threading.Thread(target=self._sync_pricing, kwargs={"from_thread": True},
                             daemon=True).start()
        except Exception:
            pass

    def _on_pricing_synced(self):
        """（主线程）价格同步完成后刷新只读价格标签、地点/优先级下拉与标签页显示。"""
        try:
            if hasattr(self, '_delivery_location_combo') and self._delivery_location_combo:
                self._delivery_location_combo.blockSignals(True)
                self._delivery_location_combo.clear()
                self._delivery_location_combo.addItems(list(self._config.delivery_percentages.keys()))
                idx = self._delivery_location_combo.findText(self._config.delivery_location)
                if idx >= 0:
                    self._delivery_location_combo.setCurrentIndex(idx)
                self._delivery_location_combo.blockSignals(False)
            if hasattr(self, '_urgency_combo') and self._urgency_combo:
                # 优先级下拉按 低→中→高 重建，尽量保持当前选中
                new_items = _sort_urgency_keys(list(self._config.urgency_prices.keys()))
                cur = self._urgency_combo.currentText()
                if [self._urgency_combo.itemText(i) for i in range(self._urgency_combo.count())] != new_items:
                    self._urgency_combo.blockSignals(True)
                    self._urgency_combo.clear()
                    self._urgency_combo.addItems(new_items)
                    self._urgency_combo.setCurrentIndex(new_items.index(cur) if cur in new_items else 0)
                    self._urgency_combo.blockSignals(False)
            self._update_price_labels()
            self._refresh_tab_display()
            if getattr(self, '_pricing_changed_flag', False):
                self._pricing_changed_flag = False
                source = getattr(self, "_pricing_source", "") or (
                    "云端" if self._config.cloud_enabled else "本地")
                self._log(f"🔄 价格已与{source}配置同步: "
                          f"单面 {self._config.simplex_price:.2f} | 双面 {self._config.duplex_price:.2f} | "
                          f"首页费 {self._config.cover_page_price:.2f}")
        except Exception as e:
            logger.debug(f"刷新价格显示失败: {e}")

    def _on_keep_temp_changed(self):
        """保存转换副本设置变更 → 实时同步到 config。

        S1-03（DS-06）：从「否」切到「是」必须先告知后果 —— 桌面副本含顾客文档全文、
        不受本工具生命周期清理保护。用户点取消 ⇒ 回滚下拉框、不写配置。
        """
        want = (self._keep_temp_check.currentIndex() == 1)
        if want and not self._config.keep_temp_pdf:
            reply = QMessageBox.question(
                self, "确认开启「保存转换副本到桌面」",
                retention.KEEP_TEMP_WARNING + "\n\n确定要开启吗？",
                QMessageBox.Yes | QMessageBox.No, QMessageBox.No,
            )
            if reply != QMessageBox.Yes:
                self._keep_temp_check.blockSignals(True)
                self._keep_temp_check.setCurrentIndex(0)
                self._keep_temp_check.blockSignals(False)
                return
        self._config.keep_temp_pdf = want

    def _on_render_dpi_changed(self):
        """全局渲染 DPI 变更。"""
        dpi_values = [0, 200, 300, 400, 600]
        idx = self._render_dpi_combo.currentIndex()
        self._config.render_dpi = dpi_values[idx] if 0 <= idx < len(dpi_values) else 0

    # ---- 附加服务信号处理（每标签页独立）----

    def _is_cloud_order_tab(self, tab=None) -> bool:
        """当前/指定标签页是否为云端订单标签页（含 order_id>0 的云端任务）。
        云端订单的属性（归属/自打/附加服务）来自下单方，本地不允许调整（2026-12）。"""
        if tab is None:
            tab = self._config.tabs.get(self._current_tab)
        if not tab:
            return False
        return any(getattr(j, 'order_id', 0) > 0 for j in (tab.jobs or []))

    def _is_tab_editable(self, tab=None) -> bool:
        """标签页的订单属性（归属/自打/附加服务）是否可修改：未冻结 且 非云端订单。"""
        if tab is None:
            tab = self._config.tabs.get(self._current_tab)
        if not tab:
            return True
        return not tab.frozen and not self._is_cloud_order_tab(tab)

    def _sync_tab_settings_to_ui(self, tab):
        """将标签页的附加服务设置同步到 UI 控件。
        冻结 或 云端订单标签页 → 归属/自打/附加服务全部锁定（云端订单属性来自下单方，
        本地不可调整；普通用户订单的「管理员自行打印」因此固定为灰色）。"""
        if not tab or not hasattr(self, '_delivery_onoff_combo'):
            return
        cloud_locked = self._is_cloud_order_tab(tab)
        if tab.frozen or cloud_locked:
            self._delivery_onoff_combo.setEnabled(False)
            self._delivery_location_combo.setEnabled(False)
            self._urgency_combo.setEnabled(False)
            self._cover_page_onoff_combo.setEnabled(False)
            if hasattr(self, '_owner_combo') and self._owner_combo:
                self._owner_combo.setEnabled(False)
            if hasattr(self, '_admin_print_check') and self._admin_print_check:
                self._admin_print_check.setEnabled(False)
            # 锁定页也要把**本页**的值显示出来（只读）。这些控件是全局共享的，不刷新就一直是
            # 上一次渲染的标签页的值 —— 旧实现在这里提前 return，切到已冻结的标签页时
            # 归属/附加服务停在上一页（往往正是刚进来的云端订单页）的取值上。
            # 2026-11-18 现场：云端订单 HN20261118-0058/0059（归属成员C）落地后，三个已锁定
            # 标签页（0055/0056/0057，云端归属成员A）全部显示成「成员C」。
            self._apply_tab_settings_values(tab, editable=False)
            return
        self._apply_tab_settings_values(tab, editable=True)

    def _apply_tab_settings_values(self, tab, editable: bool = True):
        """同步标签页附加服务/归属/自打的值到控件（云端订单只读展示也走这里）。"""
        self._delivery_onoff_combo.blockSignals(True)
        self._delivery_onoff_combo.setCurrentIndex(1 if tab.delivery_enabled else 0)
        self._delivery_onoff_combo.blockSignals(False)
        if editable:
            self._delivery_onoff_combo.setEnabled(True)
        self._delivery_location_combo.setEnabled(bool(tab.delivery_enabled) and editable)
        if tab.delivery_location:
            idx = self._delivery_location_combo.findText(tab.delivery_location)
            if idx >= 0:
                self._delivery_location_combo.setCurrentIndex(idx)
        pct = self._config.delivery_percentages.get(tab.delivery_location, 0.0)
        self._delivery_percent_label.setText(f"{pct:.0f}%")
        self._urgency_combo.blockSignals(True)
        self._urgency_combo.setCurrentText(tab.urgency)
        self._urgency_combo.blockSignals(False)
        if editable:
            self._urgency_combo.setEnabled(True)
        is_low = (tab.urgency == "低")
        self._urgency_price_label.setText(
            f"{0.0 if is_low else self._config.urgency_prices.get(tab.urgency, 0.0):.2f} 元")
        self._cover_page_onoff_combo.blockSignals(True)
        self._cover_page_onoff_combo.setCurrentIndex(1 if tab.cover_page else 0)
        self._cover_page_onoff_combo.blockSignals(False)
        if editable:
            self._cover_page_onoff_combo.setEnabled(True)
        self._cover_page_price_label.setText(f"{tab.cover_page_price:.2f} 元")
        # 订单归属（v24）：归属管理员下拉 + 管理员自行打印勾选
        if hasattr(self, '_owner_combo') and self._owner_combo:
            if editable:
                self._owner_combo.setEnabled(True)
            self._update_owner_combo_items(tab)   # 内部同步 admin_print_check 启用态（无成员时禁用）
            if not editable:
                # _update_owner_combo_items 可能按成员名单重新启用 → 云端订单恢复锁定
                self._owner_combo.setEnabled(False)
        if hasattr(self, '_admin_print_check') and self._admin_print_check:
            self._admin_print_check.blockSignals(True)
            self._admin_print_check.setChecked(bool(tab.is_admin_print))
            self._admin_print_check.blockSignals(False)
            if not editable:
                self._admin_print_check.setEnabled(False)

    def _member_names(self) -> list[str]:
        """真实成员名单（剔除旧版占位名 张三/李四/王五）。归属下拉与建单校验共用。"""
        return [n for n in (self._config.admin_names or []) if n and n not in PLACEHOLDER_OWNER_NAMES]

    # ---- 本设备所有者（2026-12：收支清算「授权」页绑定的成员姓名）----

    def _get_device_owner_name(self) -> str:
        """本设备所有者姓名：优先实时缓存（后端 printer_state 推送），回退本地配置缓存。
        未绑定/离线/本地模式返回空串（新建标签页时由 _update_owner_combo_items 兜底到第一个成员）。"""
        st = getattr(self, "_cloud_printer_state_cache", None) or {}
        name = (st.get("owner_name") or "").strip()
        if not name:
            client = getattr(self, "_cloud_client", None)
            if client is not None:
                name = ((getattr(client, "last_printer_state", None) or {}).get("owner_name") or "").strip()
        if not name:
            name = (getattr(self._config, "cloud_owner_name", "") or "").strip()
        return name

    def _make_new_tab(self) -> "TabSettings":
        """新建标签页的默认设置（2026-12）：
        · 订单归属者默认 = 本设备所有者（授权页绑定；未绑定时为空，由归属下拉兜底到第一个成员）；
        · 默认关闭「管理员自行打印」（is_admin_print=False）→ 新订单按顾客订单计费。"""
        tab = TabSettings()
        tab.owner_name = self._get_device_owner_name()
        tab.is_admin_print = False
        return tab

    def _has_members(self) -> bool:
        """是否有可用成员（无成员时禁止创建订单）。"""
        return bool(self._member_names())

    def _show_no_member_hint(self):
        """无成员提示：引导到「文件 → 收支统计 → 设置」添加成员。"""
        from PySide6.QtWidgets import QMessageBox
        msg = QMessageBox(self)
        msg.setWindowTitle("暂无成员")
        msg.setIcon(QMessageBox.Information)
        msg.setText("当前没有可用成员，无法创建订单。\n\n请先在「文件 → 收支统计 → 设置」中添加一个成员。")
        go_btn = msg.addButton("去添加成员", QMessageBox.AcceptRole)
        msg.addButton("知道了", QMessageBox.RejectRole)
        msg.exec()
        if msg.clickedButton() is go_btn:
            self._on_open_finance("settings")

    def _on_owner_activated(self, index: int):
        """归属下拉项被用户点击（含再次点击当前项）：无成员时弹添加成员引导。"""
        if self._owner_combo and self._owner_combo.itemText(index) == "(无成员)":
            self._show_no_member_hint()

    def _update_owner_combo_items(self, tab=None):
        """按成员名单重建归属下拉，尽量保持当前选中。
        成员名单来源：云端模式 = 云端收支配置成员（_refresh_owner_names_from_cloud）；
        本地模式 = 本地 print_data.json 成员（_refresh_owner_names_from_local）。
        无成员时下拉仅显示「(无成员)」，且禁止创建订单（复制/开始打印会弹提示）。
        `tab`：要显示归属的标签页（默认当前标签页）—— 必须由调用方显式传入，
        否则「渲染哪个页」和「写回哪个页」会各说各话。"""
        if tab is None:
            tab = self._config.tabs.get(self._current_tab)
        names = self._member_names()
        tab_owner = (tab.owner_name if tab else "") or ""
        # v5.25：未绑定顾客订单的固定归属「普通用户」——即使不在成员名单也作为合法候选，
        # 保证标签页归属不被「落到第一个成员」的兜底覆盖
        candidates = list(names)
        if tab_owner == FALLBACK_OWNER_NAME and FALLBACK_OWNER_NAME not in candidates:
            candidates.append(FALLBACK_OWNER_NAME)
        # v5.26：云端订单标签页的归属来自下单方（绑定成员/普通用户）→ 即使暂不在成员名单
        # （名单尚未同步）也保留，不被「落到第一个成员」覆盖
        # v5.27（2026-11-18）：冻结页同理 —— 归属是已出单的历史事实，成员被删/改名后
        # 只能原样展示，不能被兜底改写成第一个成员。
        locked = bool(tab) and (self._is_cloud_order_tab(tab) or getattr(tab, "frozen", False))
        if locked:
            # 冻结页 / 云端订单页：只展示本页归属，**不做任何兜底替换**。
            # 归属是已经上报、已经出账的事实 —— 哪怕它不在成员名单里（成员被删/改名）、
            # 是空白、或还是旧版占位名，也照原样显示；拿第一个成员冒充本页归属，
            # 就是 2026-11-18 现场「0055/0056/0057 全显示成云端单的成员C」那一幕。
            act_owner = tab_owner
            combo_items = list(candidates)
            if not act_owner:
                # 共享下拉只读：空白必须作为一个候选项存在，否则 setCurrentText("") 无效，
                # 下拉会继续显示上一页（往往正是刚进来的云端订单页）的归属。
                combo_items = [""] + combo_items
            elif act_owner not in combo_items:
                combo_items = [act_owner] + combo_items
        elif candidates:
            # 可编辑页：归属为空/占位名/已不在候选 → 自动落到第一个真实成员（写回标签页，保证建单归属非空）
            if (not tab_owner) or tab_owner in PLACEHOLDER_OWNER_NAMES or tab_owner not in candidates:
                act_owner = candidates[0]
            else:
                act_owner = tab_owner
            combo_items = candidates
        else:
            act_owner = "(无成员)"
            combo_items = ["(无成员)"]
        if [self._owner_combo.itemText(i) for i in range(self._owner_combo.count())] != combo_items:
            self._owner_combo.blockSignals(True)
            self._owner_combo.clear()
            self._owner_combo.addItems(combo_items)
            self._owner_combo.blockSignals(False)
        if self._owner_combo.currentText() != act_owner:
            self._owner_combo.blockSignals(True)
            self._owner_combo.setCurrentText(act_owner)
            self._owner_combo.blockSignals(False)
        # 写回标签页归属（真实成员；无成员时置空）
        # 只写「当前且可编辑」的标签页：冻结页/云端订单页的归属是已经上报、已经出账的事实，
        # 成员名单一变（含云端名单瞬时为空/顺序变化）就把它改写成第一个成员，
        # 会让结算归属和云端订单归属一起串页。这类页只展示、不回写。
        if tab and self._is_tab_editable(tab) and tab is self._config.tabs.get(self._current_tab):
            new_owner = act_owner if act_owner != "(无成员)" else ""
            if tab.owner_name != new_owner:
                tab.owner_name = new_owner
                self._save_config()
        # 无成员时「管理员自行打印」无意义，禁用
        if hasattr(self, '_admin_print_check') and self._admin_print_check:
            self._admin_print_check.setEnabled(bool(names))

    def _refresh_owner_names_from_cloud(self):
        """归属下拉弹出时同步成员名单（统一入口）：
        云端已连接 → 后台拉云端成员；否则（本地模式/云端未连）→ 后台读本地 print_data.json 成员。
        完成后经 _ownerComboRefreshed 信号回主线程刷新下拉，避免阻塞 UI。"""
        # 防抖：上下两次请求至少间隔 2s，避免下拉反复 Show 触发并发叠加
        now = time.monotonic()
        if now - self._owner_refresh_last_ts < 2.0:
            return
        self._owner_refresh_last_ts = now
        threading.Thread(
            target=self._owner_refresh_net_thread,
            daemon=True,
            name="owner-name-sync",
        ).start()

    def showEvent(self, event):
        """窗口真正显示后，再按实测高度校正一次输入框高度（幂等、开销只有 4 次 setFixedHeight）。

        空启动路径（构造 → 直接收进托盘）从来没 show 过，那时只量得到 sizeHint；
        真显示之后在这里补一次，保证「静默启动 → 托盘恢复」与「直接启动」长得一样。
        """
        super().showEvent(event)
        try:
            QTimer.singleShot(0, self._normalize_input_heights)
        except Exception:
            pass

    def changeEvent(self, event):
        """窗口激活（用户从收支统计页切回）→ 重新同步成员名单。
        保证归属下拉严格跟随收支统计的成员管理：删掉成员后切回 GUI 即刷新为「(无成员)」。
        仅触发后台刷新（有防抖），不阻塞 UI。"""
        if event.type() == QEvent.WindowActivate:
            try:
                self._refresh_owner_names_from_cloud()
            except Exception:
                pass
            # 常驻提示窗（翻纸窗 / 攒批列表）已脱离主窗口，系统不再把它们压在 owner 之上
            # （见 _make_resident_tool_window）：主界面一出来就把它们抬回来。
            self._raise_resident_windows()
        super().changeEvent(event)

    def _owner_refresh_net_thread(self):
        """后台线程：拉取成员名单（云端或本地）+ 合并 + 写盘 + 回主线程刷新下拉。"""
        try:
            cloud_ok = bool(
                self._cloud_client and self._cloud_client.is_connected()
                and self._cloud_client.api_url and self._cloud_client.auth_token
            )
            if cloud_ok:
                self._refresh_owner_names_from_cloud_net()
            else:
                self._refresh_owner_names_from_local()
        except Exception as e:
            logger.debug(f"同步成员名单失败: {e}")
        finally:
            # 无论是否变化都刷新下拉（保持顺序/一致性）——必须回主线程
            self._ownerComboRefreshed.emit()

    def _refresh_owner_names_from_local(self):
        """本地模式：从本地 print_data.json 读成员名单，严格采用（清洗占位名）。
        收支统计成员管理是唯一权威来源：成员被删除后，归属下拉立即不再显示该名字
        （不保留"标签页仍引用的旧名字"，标签页归属会在 _update_owner_combo_items 中被重置）。
        例外：**云端才是成员权威时**（已配云端 api_url + token），本地这份文件里的
        `members` 通常本来就是空的（成员管理搬到了云端收支清算），读不到成员不等于
        "成员被删光" —— 照抄空名单会把归属下拉、以及可编辑标签页的归属一起清空，
        云端重连后再兜底成第一个成员（2026-11-18 现场：断线窗口里归属被成批改写）。
        这种情况保留原名单，等云端刷新覆盖。
        无 UI 操作，可在后台线程执行；UI 刷新由调用方经 _ownerComboRefreshed 信号。"""
        try:
            data = load_local_data_file()
            names = []
            if data:
                for m in (data.get("config") or {}).get("members") or []:
                    n = str(m.get("name", "")).strip() if isinstance(m, dict) else ""
                    if n and n not in names and n not in PLACEHOLDER_OWNER_NAMES:
                        names.append(n)
            base = list(self._config.admin_names or [])
            merged = list(names)   # 严格 = 收支统计成员名单（不并入任何其他来源的名字）
            if not merged and base and self._cloud_is_member_authority():
                logger.debug("本地成员名单为空但云端才是权威来源 → 保留现有成员名单，等云端覆盖")
                return
            if merged != base:
                self._config.admin_names = merged
                self._save_config(sync_ui=False)   # 后台线程（owner-name-sync）→ 不读 UI 控件
        except Exception as e:
            logger.debug(f"同步本地成员名单失败: {e}")

    def _cloud_is_member_authority(self) -> bool:
        """成员名单的权威来源是不是云端：已配云端地址 + 设备 token。
        （纯本地部署返回 False，此时 print_data.json 就是权威，空名单 = 真的没有成员。）"""
        client = getattr(self, "_cloud_client", None)
        if client is None:
            return False
        return bool(getattr(client, "api_url", "") and getattr(client, "auth_token", ""))

    def _refresh_owner_names_from_cloud_net(self):
        """云端成员名单拉取 + 写盘（无 UI 操作，可在后台线程执行）。
        收支统计成员管理是唯一权威来源，归属下拉严格按云端成员名单渲染：
        · 云端尚未保存收支配置（CEO 首次部署，data 为 null）→ 回退本地成员名单；
        · 云端配置已存在 → 严格采用云端成员（云端为空 = 无成员，本地/标签页旧名字不保留）。"""
        if not self._cloud_client or not self._cloud_client.is_connected():
            return
        if not self._cloud_client.api_url or not self._cloud_client.auth_token:
            return
        try:
            resp = http_requests.get(
                f"{self._cloud_client.api_url}/api/finance/config",
                headers=auth_headers(self._cloud_client.auth_token),
                timeout=4,
            )
            if not resp.ok:
                return
            data = resp.json()
            if not data.get("success"):
                return
            raw = data.get("data")
            if raw is None:
                # 云端尚未保存收支配置（CEO 首次部署、收支数据未迁移）→ 回退本地成员名单
                self._refresh_owner_names_from_local()
                return
            if isinstance(raw, dict):
                cfg = raw.get("config") or {}
            else:
                cfg = {}
            members = cfg.get("members") or []
            names = []
            for m in members:
                n = str(m.get("name", "")).strip() if isinstance(m, dict) else ""
                if n and n not in names and n not in PLACEHOLDER_OWNER_NAMES:
                    names.append(n)
            base = list(self._config.admin_names or [])
            merged = list(names)   # 严格 = 云端收支配置成员（云端为空 → 空名单，即「(无成员)」）
            if merged != base:
                self._config.admin_names = merged
                self._save_config(sync_ui=False)   # 后台线程（owner-name-sync）→ 不读 UI 控件
        except Exception as e:
            logger.debug(f"同步云端成员名单失败: {e}")

    def _on_owner_changed(self, text: str):
        """归属成员变更 → 写入当前标签页（下拉只允许选择，选择即保存）。
        「(无成员)」仅展示，不写入标签页（写空归属）；点击引导见 _on_owner_activated。"""
        if not self._is_tab_editable():
            return
        if text == "(无成员)":
            return
        tab = self._config.tabs.get(self._current_tab)
        if tab:
            tab.owner_name = (text or "").strip()
        self._save_config()

    def _on_admin_print_toggled(self, checked: bool):
        """管理员自行打印勾选变更 → 写入当前标签页。"""
        if not self._is_tab_editable():
            return
        tab = self._config.tabs.get(self._current_tab)
        if tab:
            tab.is_admin_print = bool(checked)
        self._save_config()

    def _on_delivery_toggled(self):
        """派送开关变更 → 写入当前标签页。"""
        if not self._is_tab_editable():
            return
        enabled = (self._delivery_onoff_combo.currentIndex() == 1)
        tab = self._config.tabs.get(self._current_tab)
        if tab:
            tab.delivery_enabled = enabled
        self._delivery_location_combo.setEnabled(enabled)
        self._save_config()
        self._on_price_changed()

    def _on_cover_page_toggled(self):
        """首页开关变更 → 写入当前标签页。"""
        if not self._is_tab_editable():
            return
        enabled = (self._cover_page_onoff_combo.currentIndex() == 1)
        tab = self._config.tabs.get(self._current_tab)
        if tab:
            tab.cover_page = enabled
        self._save_config()
        self._on_price_changed()

    def _on_delivery_location_changed(self):
        """派送地点变更 → 更新只读百分比显示并写入当前标签页。"""
        if not self._is_tab_editable():
            return
        loc = self._delivery_location_combo.currentText()
        tab = self._config.tabs.get(self._current_tab)
        if tab:
            tab.delivery_location = loc
        pct = self._config.delivery_percentages.get(loc, 0.0)
        self._delivery_percent_label.setText(f"{pct:.0f}%")
        self._save_config()
        self._on_price_changed()

    def _on_urgency_changed(self):
        """优先级变更 → 写入当前标签页。"低"时价格显示 0.00。"""
        if not self._is_tab_editable():
            return
        level = self._urgency_combo.currentText()
        tab = self._config.tabs.get(self._current_tab)
        if tab:
            tab.urgency = level
        is_low = (level == "低")
        price = 0.0 if is_low else self._config.urgency_prices.get(level, 0.0)
        self._urgency_price_label.setText(f"{price:.2f} 元")
        self._save_config()
        self._on_price_changed()

    def _sync_ui_to_config(self):
        """将 UI 控件数据同步回配置对象。"""
        printer_data = self._printer_combo.currentData()
        self._config.printer_name = printer_data if printer_data else ""

        self._config.keep_temp_pdf = (self._keep_temp_check.currentIndex() == 1)

        # 价格（单双面/派送百分比/加急/首页费）统一在「收支统计 → 设置」维护，
        # 由 _sync_pricing 同步到 self._config，主界面不提供价格编辑入口。
        dpi_values = [0, 200, 300, 400, 600]
        idx = self._render_dpi_combo.currentIndex()
        self._config.render_dpi = dpi_values[idx] if 0 <= idx < len(dpi_values) else 0

        self._config.last_dir = self._last_dir

        # 附加服务（订单属性选择，价格本身不在此编辑）
        self._config.delivery_enabled = (self._delivery_onoff_combo.currentIndex() == 1)
        self._config.delivery_location = self._delivery_location_combo.currentText()
        self._config.urgency = self._urgency_combo.currentText()
        self._config.cover_page = (self._cover_page_onoff_combo.currentIndex() == 1)

        # jobs 已通过表格实时维护并保存到 tabs 中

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
        return cloud_word_com_allowed(getattr(job, "uploader_is_admin", False))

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
            if job_is_from_cloud(_job_ref):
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
                _print_options = resolve_xlsx_print_options(
                    self._config.default_task_options,
                    getattr(_job_for_opts, "xlsx_options", {}) if _job_for_opts else {})
            except Exception as e:
                # 🟡12：这里以前只有 logger.debug —— 用户设的缩放/选定的表格区域解析失败后
                # 就"按不传处理"，打印出来跟设置不一样，界面上一个字都没有。
                logger.warning(f"解析表格版式失败，本文件按「不传版式」处理（缩放/区域设置不会生效）: {e}",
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
        if _ext_of_file in (".ppt", ".pptx"):
            try:
                _job_for_ppt = jobs[row] if (row < len(jobs)
                                             and jobs[row].file_path == file_path) else None
                _ppt_options = resolve_ppt_print_options(
                    self._config.default_task_options,
                    getattr(_job_for_ppt, "ppt_options", {}) if _job_for_ppt else {})
            except Exception as e:
                logger.warning(f"解析演示文稿版式失败，本文件按默认版式处理: {e}",
                               exc_info=True)
                try:
                    self._log(
                        f"  ⚠ 演示文稿版式解析失败（{os.path.basename(file_path)}）："
                        f"这一份会按默认（每页一张幻灯片）打印（{e}）")
                except Exception:
                    pass
                _ppt_options = None
        if source_md5:
            # 引擎后缀判定统一走 cache_engine_for（写/读/打印三侧同一口径）
            _cache_engine = cache_engine_for(
                file_path, engine, self._effective_md_engine(_job_ref))
            if _ext_of_file in (".ppt", ".pptx"):
                # 演示文稿：缓存 key 带演示引擎身份（PowerPoint / WPS 演示 / LibreOffice
                # 版式不同）与选项签名，由 ppt_printer 按当前可用引擎优先级探测。
                import paths as _paths_p
                import ppt_printer as _pp
                cached_pdf = _pp.find_cached_pdf(source_md5, image_orientation,
                                                 cache_dir=_paths_p.pdf_cache_dir(),
                                                 print_options=_ppt_options)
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
                    cache_dir, pdf_cache_key(source_md5, image_orientation, _cache_engine) + ".pdf")
                cached_meta = {}
                if not _pdf_cache_usable(cached_pdf):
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
                    logger.warning(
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
                    QTimer.singleShot(0, self._maybe_resume_pending_start)
                return
        # 缓存未命中 → 启动转换线程（同 file_path 的旧 worker 先取消，防重复写缓存）
        self._cancel_convert_worker_for_path(file_path)
        worker = ConvertWorker(row, file_path, engine, source_md5, from_cloud=from_cloud,
                               allow_cloud_com=allow_cloud_com)
        # 表格版式：构造签名不动（老安全验收用正则钉死它），转换前单独注入
        if _print_options:
            worker.set_print_options(_print_options)
        # 演示文稿版式 / 首选引擎：同样用 setter（构造签名不动）
        if _ppt_options:
            worker.set_ppt_options(_ppt_options)
        if _ext_of_file in (".ppt", ".pptx"):
            try:
                from converter import _read_office_last_editor  # noqa: PLC0415
                _prefer_ppt = _read_office_last_editor(file_path) or ""
                if _prefer_ppt in ("wps", "powerpoint"):
                    worker.set_prefer_ppt_engine(_prefer_ppt)
                    logger.debug(f"演示文稿首选引擎: {_prefer_ppt} ({os.path.basename(file_path)})")
            except Exception as _e:  # noqa: BLE001
                logger.debug(f"演示文稿来源识别失败（走既有引擎链）: {_e}")
        # Markdown 引擎（Phase 0.3）：同样用 setter（构造签名不动）。非 md 文件不注入，
        # worker 侧默认空串 = auto（与改动前逐字节一致）。
        if os.path.splitext(file_path)[1].lower() in (".md", ".markdown", ".mdown", ".mkd"):
            _md_eng = self._effective_md_engine(_job_ref)
            worker.set_md_engine(_md_eng)
            logger.debug(f"Markdown 引擎: {_md_eng} ({os.path.basename(file_path)})")
        # 表格首选引擎（2026-12-01）：按"谁做的这份表"选，见 ConvertWorker.set_prefer_xlsx_engine。
        # 真正的判定与日志在 converter（`_convert_office_to_pdf` 的 xlsx 分支）——
        # 这里只是把同一个 hint 提前交给 worker，让 GUI 侧的调用路径与 agent 侧一致。
        if os.path.splitext(file_path)[1].lower() in (".xls", ".xlsx", ".et"):
            try:
                from converter import _read_office_last_editor  # noqa: PLC0415
                _prefer = _read_office_last_editor(file_path) or ""
                if _prefer in ("wps", "excel"):
                    worker.set_prefer_xlsx_engine(_prefer)
                    logger.debug(f"表格首选引擎: {_prefer} ({os.path.basename(file_path)})")
            except Exception as _e:  # noqa: BLE001 —— 认不出来就走既有链
                logger.debug(f"表格来源识别失败（走既有引擎链）: {_e}")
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
                logger.debug("单飞 respin 重转失败: %s", file_path, exc_info=True)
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
                        QTimer.singleShot(delay_ms, lambda: _do(attempt + 1))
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
                _j_cloud = job_is_from_cloud(j)
                self._start_convert_worker(
                    i, j.file_path, j.engine, tab_key=_tk,
                    from_cloud=_j_cloud,
                    allow_cloud_com=bool(_j_cloud and self._cloud_com_allowed(j)))
                return

        QTimer.singleShot(delay_ms, _do)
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
            _fp = font_check.refresh_installed(_QFD.families())
        except Exception:
            logger.debug("重新枚举字体失败", exc_info=True)
            try:
                _fp = font_check.refresh_installed()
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
                logger.debug("擦除字体检出标记失败", exc_info=True)
            redone += 1
        if not redone:
            return 0
        try:
            self._save_config()
        except Exception:
            logger.debug("保存配置失败", exc_info=True)
        self._log(f"🔄 正在重新转换 {redone} 个文件"
                  f"（已清转换缓存、重新枚举字体，字体指纹={(_fp or '?')[:8]}）")
        # ④ 强制重转：缓存已删 ⇒ _start_convert_worker 必然走 ConvertWorker
        for row in rows:
            job = jobs[row]
            path = getattr(job, "file_path", "") or ""
            if not path:
                continue
            try:
                _j_cloud = job_is_from_cloud(job)
                self._start_convert_worker(row, path, self._resolve_engine(job),
                                           tab_key=self._current_tab,
                                           from_cloud=_j_cloud,
                                           allow_cloud_com=bool(
                                               _j_cloud and self._cloud_com_allowed(job)))
            except Exception:
                logger.debug("重新转换启动失败: %s", path, exc_info=True)
                self._log(f"⚠ 重新转换失败: {os.path.basename(path)}")
        # ⑤ 字体重查（新指纹 ⇒ 一定重排队；查不了的格式这里会被标成已查）
        try:
            self._queue_font_checks([jobs[r] for r in rows], tab_key=self._current_tab)
        except Exception:
            logger.debug("字体重查排队失败", exc_info=True)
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
            logger.debug("删除缓存 PDF 失败: %s", path, exc_info=True)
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

    def _resolve_engine(self, job: PrintJob) -> str:
        """
        返回最终使用的引擎名。
        非 Word 文件固定使用 LibreOffice；
        Word 文件使用 job.engine（已在拖入时自动检测好，或用户手动选择）。
        """
        ext = os.path.splitext(job.file_path)[1].lower()
        if ext not in (".doc", ".docx", ".wps", ".rtf"):
            return "libreoffice"
        return job.engine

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
        for idx, eng in ENGINE_BY_INDEX.items():     # 注意方向：字典是「索引 → 引擎名」
            if idx >= n:
                continue
            item = model.item(idx)
            if item is None:
                continue
            ok = available.get(eng, False)
            item.setEnabled(ok)
            item.setToolTip("" if ok else f"{eng.upper()} 未安装，不可用")
        # 「混合（各自保留）」不是引擎，永远可选（它本来就只想显示真相）
        mixed_item = model.item(len(ENGINE_CHOICE_LABELS))
        if mixed_item is not None:
            mixed_item.setEnabled(True)
            mixed_item.setToolTip(ENGINE_MIXED_TIP)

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
                logger.debug(f"保存取号幂等键失败（不影响取号）: {e}")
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
            tab.created_at = (when or _now_stamp())
            return tab.created_at
        except Exception as e:              # 槽内异常会崩进程（6.11），这里只降级
            logger.debug(f"记录订单创建时间失败: {e}")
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
            tab.first_added_at = (when or _now_stamp())
            return tab.first_added_at
        except Exception as e:              # 槽内异常会崩进程（6.11），这里只降级
            logger.debug(f"记录首次添加时间失败: {e}")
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
            tab.started_at = (when or _now_stamp())
            return tab.started_at
        except Exception as e:
            logger.debug(f"记录打印发起时间失败: {e}")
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
            logger.debug(f"清空标签页订单时间失败: {e}")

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
                    resp = http_requests.get(
                        f"{self._cloud_client.api_url}/api/next_order_number",
                        headers=auth_headers(self._cloud_client.auth_token),
                        params=_params,
                        timeout=5,
                    )
                    if resp.ok:
                        data = resp.json()
                        if data.get("success"):
                            result["order_number"] = data.get("order_number", "")
                        else:
                            result["order_number"] = ""
                            logger.warning(
                                f"取号被云端拒绝（HTTP {resp.status_code}，"
                                f"req={str(_req_id)[:8] or '-'}）："
                                f"{str(data.get('message') or data)[:200]}")
                    else:
                        result["order_number"] = ""
                        logger.warning(
                            f"取号失败：HTTP {resp.status_code}"
                            f"（req={str(_req_id)[:8] or '-'}）"
                            f" {str(getattr(resp, 'text', '') or '')[:200]}")
                except Exception as e:
                    result["order_number"] = ""
                    logger.warning(f"取号异常（req={str(_req_id)[:8] or '-'}）: {e}")

            threading.Thread(target=_net, daemon=True).start()
            # S1-09：取号等待 ≤ 5s（原 6s），超时直接回落本地 -L 临时号
            deadline = time.time() + ORDER_NUMBER_WAIT_S
            while "order_number" not in result and time.time() < deadline:
                QApplication.processEvents(QEventLoop.ExcludeUserInputEvents)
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
                    "owner_name": meta["owner_name"] or DEFAULT_OWNER_NAME,
                    "is_admin_print": "1" if meta["is_admin_print"] else "0",
                }
                if meta.get("request_id"):
                    _params["request_id"] = meta["request_id"]
                resp = http_requests.get(
                    f"{self._cloud_client.api_url}/api/next_order_number",
                    headers=auth_headers(self._cloud_client.auth_token),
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
                order_thumbs.rename_order(old_num, new_num)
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
                        "total_price": sum(calc_cost(j.page_count, j.copies, j.duplex,
                            self._config.simplex_price, self._config.duplex_price,
                            j.page_range, job_simplex_pages(j))[0] for j in order_jobs),
                        "files": [{
                            "file_name": j.display_name or os.path.basename(j.file_path),
                            "copies": j.copies,
                            "page_count": j.page_count,
                            "cost": calc_cost(j.page_count, j.copies, j.duplex,
                                self._config.simplex_price, self._config.duplex_price,
                                j.page_range, job_simplex_pages(j))[0],
                            "duplex": j.duplex,
                            "page_range": j.page_range,
                        } for j in order_jobs],
                        "created_at": _created_at or datetime.now().strftime("%Y-%m-%d %H:%M:%S"),
                    }
                elif self._offline_sync:
                    # 孤儿单：标签页已清理，从离线库行构造 payload
                    row = self._offline_sync.find_pending_by_number(new_num)
                    if row:
                        payload = self._build_files_payload_from_db_row(row)
                if payload:
                    payload["owner_name"] = meta["owner_name"] or DEFAULT_OWNER_NAME
                    payload["is_admin_print"] = meta["is_admin_print"]
                    # 接单设备：换号补报原先是**唯一**漏掉 client_id 上报路径（HN20261102-0011）。
                    # 2026-11-03 又栽了一次同类（HN20261103-0014/0035/0036，旧客户端没带
                    # client_id）：payload 字段 + 会话级 `X-Client-Id` 头双写，后端头兜底。
                    payload["client_id"] = self._local_client_id()
                    resp = http_requests.post(
                        f"{self._cloud_client.api_url}/api/local_orders",
                        headers=auth_headers(self._cloud_client.auth_token,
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
                    else:
                        # 🟡-E2：换号补报失败原来被 `except Exception: pass` 吞掉 ——
                        # 界面上这单还是"已换号"，云端却从没收到。至少要留一行能查的话。
                        # 2026-11-24：再补一条 logger.warning（带状态码），同步面板不是日志文件。
                        logger.warning(
                            "换号补报失败: %s → HTTP %s %s",
                            new_num, getattr(resp, "status_code", "?"),
                            str(getattr(resp, "text", "") or "")[:200])
                        self._cloudConnSyncLog.emit(
                            f"⚠ 换号补报失败（{new_num}）：HTTP "
                            f"{getattr(resp, 'status_code', '?')} "
                            f"{str(getattr(resp, 'text', '') or '')[:120]}"
                            " —— 订单仍留在离线库里，稍后会自动重试")
            except Exception as e:
                logger.warning("换号补报异常: %s → %s: %s", new_num, type(e).__name__, e)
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
                resp = http_requests.post(
                    f"{api_url}/api/local_order_status",
                    headers=auth_headers(token, self._local_client_id()),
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
            cost, _ = calc_cost(j.page_count, j.copies, j.duplex,
                                self._config.simplex_price, self._config.duplex_price,
                                j.page_range or "", job_simplex_pages(j))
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
            logger.debug(f"预留上报跳过本地临时号: {order_number}")
            return
        files_data = []
        total = 0.0
        _order_fields = self._order_file_order_fields(jobs, tab_key)
        for _pos, j in enumerate(jobs):
            cost = calc_cost(j.page_count, j.copies, j.duplex,
                self._config.simplex_price, self._config.duplex_price,
                j.page_range, job_simplex_pages(j))[0]
            total += cost
            files_data.append({
                "file_name": j.display_name or os.path.basename(j.file_path),
                "copies": j.copies,
                "page_count": j.page_count,
                "cost": round(cost, 2),
                "duplex": j.duplex if _count_pages_in_range(j.page_range or "", j.page_count or 0) > 1 else "off",
                "page_range": j.page_range,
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
                resp = http_requests.post(
                    f"{api_url}/api/local_orders",
                    headers=auth_headers(token, getattr(client, "client_id", "")),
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
            clipboard = QApplication.clipboard()
            clipboard.setText(copy_text)
            if self._copy_total_btn:
                self._copy_total_btn.setText("✅ 已复制")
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
            self._copy_total_btn.setText("📋 复制")
            self._copy_total_btn.setEnabled(ready)
            self._copy_total_btn.setToolTip(
                "页数统计完成后才能复制价格" if (has_jobs and not ready) else
                ("复制合计金额（含订单号，快捷键 Ctrl+C）" if ready else ""))
        if self._copy_detail_btn:
            self._copy_detail_btn.setText("📋 复制计费明细")
            self._copy_detail_btn.setEnabled(ready)
            self._copy_detail_btn.setToolTip(
                "页数统计完成后才能复制计费明细" if (has_jobs and not ready) else
                ("复制计费明细（含订单号，快捷键 Ctrl+Shift+C）" if ready else ""))

    def _on_toggle_detail(self, checked: bool):
        """展开/收起计费明细复制按钮。"""
        self._copy_detail_btn.setVisible(checked)
        self._detail_toggle_btn.setText("⏶" if checked else "⏷")
        self._detail_toggle_btn.setToolTip("隐藏计费明细" if checked else "展开计费明细")

    def _can_paste_files(self) -> bool:
        """检查剪贴板是否包含可粘贴的文件。"""
        allowed = {".pdf", ".doc", ".docx", ".wps", ".rtf", ".xls", ".xlsx", ".et",
                   ".csv", ".txt", ".md",
                   ".jpg", ".jpeg", ".png", ".bmp", ".gif", ".webp"}
        # 1. 来自文件管理器的 URL 列表
        # mimeData() 可能是 None（剪贴板无属主/远程会话/offscreen 平台）——不能直接解引用，
        # 否则右键菜单一弹就崩（本方法在 _build_table_context_menu 里无条件被调用）
        mime = QApplication.clipboard().mimeData()
        if mime is not None and mime.hasUrls():
            for url in mime.urls():
                if url.isLocalFile():
                    path = url.toLocalFile()
                    ext = os.path.splitext(path)[1].lower()
                    if ext in allowed and os.path.isfile(path):
                        return True
        # 2. 纯文本路径
        text = QApplication.clipboard().text().strip()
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
        mime = QApplication.clipboard().mimeData()
        if mime is not None and mime.hasUrls():
            for url in mime.urls():
                if url.isLocalFile():
                    path = url.toLocalFile()
                    if os.path.isfile(path):
                        paths.append(os.path.normpath(path))
        if not paths:
            text = QApplication.clipboard().text().strip()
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
        msg = f"{HTML_UNSUPPORTED_MSG}\n\n已跳过: {names}"
        self._log("⛔ " + msg.replace("\n", " "))
        QMessageBox.warning(self, "不支持 HTML 文件", msg)

    def _on_paste_files(self):
        """从剪贴板粘贴文件，支持文件管理器复制和纯文本路径。"""
        allowed = {".pdf", ".doc", ".docx", ".wps", ".rtf", ".xls", ".xlsx", ".et",
                   ".csv", ".txt", ".md",
                   ".jpg", ".jpeg", ".png", ".bmp", ".gif", ".webp"}
        files: list[str] = []
        # S0-09：HTML 已永久不支持 —— 单独收集，给明确提示而不是默默忽略
        html_paths = [
            p for p in self._clipboard_paths()
            if os.path.splitext(p)[1].lower() in (".html", ".htm")
        ]

        # 1. 优先处理文件管理器复制的 URL 列表（mimeData 可能为 None，同 _can_paste_files）
        mime = QApplication.clipboard().mimeData()
        if mime is not None and mime.hasUrls():
            for url in mime.urls():
                if url.isLocalFile():
                    path = url.toLocalFile()
                    ext = os.path.splitext(path)[1].lower()
                    if ext in allowed and os.path.isfile(path):
                        files.append(os.path.normpath(path))

        # 2. 降级处理纯文本路径（每行一个）
        if not files:
            text = QApplication.clipboard().text().strip()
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
            QMessageBox.information(self, "粘贴", "剪贴板中没有可识别的文件。\n\n"
                                    "请先在文件管理器中复制文件(Ctrl+C)，再来粘贴。\n"
                                    "支持格式: PDF, Word(.doc/.docx/.wps/.rtf), "
                                    "表格(.xls/.xlsx/.et), 文本(.txt/.md/.csv), "
                                    "图片(.jpg/.png/.bmp等)")

    def _on_add_files(self):
        """通过文件对话框添加文件。"""
        file_filter = (
            "所有支持格式 (*.pdf *.doc *.docx *.wps *.rtf *.xls *.xlsx *.et *.csv *.txt *.md"
            " *.jpg *.jpeg *.png *.bmp *.gif *.webp);;"
            "PDF (*.pdf);;"
            "Word 文档 (*.doc *.docx *.wps *.rtf);;"
            "表格 (*.xls *.xlsx *.et);;"
            "文本 (*.txt *.md *.csv);;"
            "图片 (*.jpg *.jpeg *.png *.bmp *.gif *.webp);;"
            "所有文件 (*.*)"
        )
        files, _ = QFileDialog.getOpenFileNames(self, "添加文件", self._last_dir, file_filter)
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
        # HTML/HTM 已移除；表格 (.xls/.xlsx) 自 2026-11-02 起支持本地打印
        # （Excel/WPS 自己的排版，见 xlsx_printer.py）。
        allowed_types = {
            ".pdf", ".doc", ".docx", ".wps", ".rtf",
            ".xls", ".xlsx", ".et",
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
            adopted = staging.snatch(src)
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
                    staging.unreserve(item[0])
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
        worker = StageFilesWorker(todo, str(_opts.get("image_orientation") or "auto"))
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
            QApplication.processEvents()
            time.sleep(0.01)
        return True

    def _discard_staged(self, recs, why: str) -> None:
        """整批作废（页被删/被固定）：把预占的副本交还，别让它们永远躲过清扫。"""
        n = 0
        for rec in (recs or []):
            wp = str(rec.get("work_path") or "") if isinstance(rec, dict) else ""
            if isinstance(rec, dict) and rec.get("staged") and wp:
                try:
                    staging.unreserve(wp)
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
                    is_image = ext in _IMAGE_EXTS
                    orientation = str(rec.get("orientation") or "")
                    job = PrintJob(
                        file_path=work_path, copies=1,
                        source_path=src,  # 用户原件路径（显示/打开文件用；副本丢失时按此重建）
                        # 后台已经算好 MD5：预转换直接用它查缓存，别再在主线程整文件读一遍
                        source_md5=str(rec.get("md5") or ""),
                        # 「选项 → 默认任务参数…」只存**改过的键**（差量）。键不在 dict 里 = 该项
                        # 仍按原有逻辑推导/检测，所以没配过的人逐项行为与改动前完全一致：
                        # ● 双面：图片仍强制单面（既有规矩），文本/PDF 才吃默认值；
                        duplex="off" if is_image else (str(custom.get("duplex") or "on")),
                        # ● 双面模式：没配过就按页面方向推导（配置一次长边不会永久钉死长边）；
                        duplex_mode=(str(custom.get("duplex_mode") or "")
                                     or self._duplex_mode_for_orientation(orientation)),
                        page_count=int(rec.get("page_count") or 0),
                        orientation=orientation,
                        engine=str(rec.get("engine") or "word"),
                        # ● 排除末尾空白页：blank_tail 只存**检测结果**（文件事实）。默认开启的
                        #   排除由 _auto_exclude_blank_tail 真正落到 page_range 上（2026-11-13）。
                        blank_tail=int(rec.get("blank_tail") or 0),
                        dpi=int(custom.get("dpi") or 0),  # 0 = 跟随全局 DPI
                        image_orientation=str(custom.get("image_orientation") or "auto"),
                        # ● 封面单独打印：与 UI 同一口径 —— 勾了但页范围是空的等于没勾；
                        simplex_enabled=(bool(custom.get("simplex_enabled"))
                                         and bool(str(custom.get("simplex_pages") or "").strip())),
                        simplex_pages=str(custom.get("simplex_pages") or ""),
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
                    logger.warning(f"添加文件失败（已跳过该文件）: {work_path} → {e}",
                                   exc_info=True)
            if not new_jobs:
                return
            # 副本先被任务引用（tab.jobs），再在下面 finally 里交还清扫 —— 顺序反了就有
            # "刚复制好、还没人引用" 的空窗，一次清扫就能把它删掉。
            tab.jobs = jobs
        finally:
            for wp in to_unreserve:
                try:
                    staging.unreserve(wp)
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
        focused = QApplication.focusWidget()
        if isinstance(focused, QLineEdit) or isinstance(focused, QTextEdit):
            return  # 让输入框正常处理 Ctrl+C
        self._on_copy_total()

    def _on_shortcut_copy_detail(self):
        """Ctrl+Shift+C：仅在非文本编辑状态下复制计费明细。"""
        focused = QApplication.focusWidget()
        if isinstance(focused, QLineEdit) or isinstance(focused, QTextEdit):
            return
        self._on_copy_detail()

    def _on_shortcut_delete(self):
        """Delete 快捷键：仅在非文本编辑状态下删除任务。"""
        focused = QApplication.focusWidget()
        if isinstance(focused, QLineEdit) or isinstance(focused, QTextEdit):
            return  # 让输入框正常处理 Delete 键
        self._on_remove_selected()

    def _on_shortcut_new_tab(self):
        """Ctrl+T / Ctrl+N 快捷键：新建标签页（等同点右上「＋」，不切走当前标签页的文件）。"""
        self._new_tab()

    def _on_shortcut_paste(self):
        """Ctrl+V 快捷键：非文本编辑时粘贴文件。"""
        focused = QApplication.focusWidget()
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
        focused = QApplication.focusWidget()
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
        focused = QApplication.focusWidget()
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
        focused = QApplication.focusWidget()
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
        limit = COPIES_MAX if step > 0 else COPIES_MIN
        jobs = self._get_current_jobs()
        changed, at_limit = [], 0
        for row in rows:
            if not (0 <= row < len(jobs)):
                continue
            job = jobs[row]
            old = max(COPIES_MIN, min(COPIES_MAX, int(getattr(job, "copies", 1) or 1)))
            new = max(COPIES_MIN, min(COPIES_MAX, old + step))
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
                max(COPIES_MIN, min(COPIES_MAX,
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

    def _abandon_cloud_job(self, job) -> bool:
        """按 **order_id** 通知后端放弃这一个云端任务的订单；返回「是否已处理完」。

        为什么不能退而用 task_id：`order_files.id`（task_id）与 `orders.id` 各自自增，
        两张表里同号是常态 —— 把 task_id 填进 `abandon_order_to_server(order_id)`
        会把**另一位顾客的同号订单**整单标成「放弃打印」（他的纸还在队列里，就被判没打）。
        旧的五处 `elif job.task_id > 0: abandon_order_to_server(job.task_id)` 就是这个 bug。

        返回 False 只有一种情况：这不是云端任务、而是**本地预留订单**（只有 -L 单号），
        调用方接着用 `abandon_reserved_order()` 处理。
        """
        if not self._cloud_client:
            return True
        oid = int(getattr(job, 'order_id', 0) or 0)
        if oid > 0:
            self._cloud_client.abandon_order_to_server(oid)
            return True
        tid = int(getattr(job, 'task_id', 0) or 0)
        if tid > 0:
            self._log(
                f"⚠ 任务 #{tid} 只有 task_id、没有 order_id —— 放弃通知已跳过："
                "task_id 与 order_id 各自自增，拿 task_id 当 order_id 会把另一张订单"
                "整单标成「放弃打印」")
            return True
        order_number = str(getattr(job, 'order_number', '') or '')
        if order_number and "-L" not in order_number:
            return False        # 本地预留订单 → 由调用方 abandon_reserved_order()
        return True             # 本地单（无云端归属）：没有可放弃的东西

    def _abandon_jobs(self, jobs):
        """通知后端放弃未打印的云端任务（已完成的跳过）。"""
        if not self._cloud_client:
            return
        for job in jobs:
            if getattr(job, 'sent', False):
                continue
            # 半成品（只打了第 1 趟）：纸已经出来一半，报「放弃打印」会让云端/结算
            # 以为一张都没打。留给补救窗去补打或作废，那两处才决定它的最终状态。
            if str(getattr(job, 'remedy_pending', '') or '').strip():
                continue
            self._abandon_cloud_job(job)

    # ──────── 暂存副本（工作副本）引用与清理 ────────
    # 添加文件时每个原件都会复制一份到 %APPDATA%\HN打印工具\file_cache（staging.py），
    # 云端任务的下载文件也落在这里（cloud_<task_id>\），只要还有任务引用副本就不能删；
    # 任务被移除/清空/打印完成后由下面两个方法回收。

    def _cloud_kept_paths(self) -> list[str]:
        """尚未变成列表任务、但仍需要文件的云端任务路径（下载中/待确认/预约待打印）。

        云端文件下载完成到用户点「接受」之间不挂在任何 job 上，如果这段时间触发清理
        （用户移除任务/清空列表/退出）就会把刚下好的文件删掉 → 接受后打印报文件不存在。
        这里把这些「半路任务」的文件路径一并算作引用。"""
        paths: list[str] = []
        for task in (getattr(self, '_cloud_tasks', None) or {}).values():
            p = getattr(task, 'local_path', '') or ''
            if p:
                paths.append(p)
        client = getattr(self, '_cloud_client', None)
        if client is not None:
            try:
                for task in client.get_pending_tasks():
                    p = getattr(task, 'local_path', '') or ''
                    if p:
                        paths.append(p)
            except Exception:
                pass
        # 预约单状态机：ready/pending 里的任务可能已从 _cloud_tasks 摘除，文件仍要用
        for entry in (getattr(self, '_scheduled_orders', None) or {}).values():
            if not isinstance(entry, dict):
                continue
            for key in ("ready", "pending"):
                for task in (entry.get(key) or {}).values():
                    p = getattr(task, 'local_path', '') or ''
                    if p:
                        paths.append(p)
        return paths

    def _staged_reference_paths(self) -> set[str]:
        """收集仍被引用的暂存副本路径：全部标签页任务 + 撤回备份 + 打印批次 + 未落地的云端任务
        + 撤销/反撤销历史（5 分钟内删掉的文件要能原地放回来）。"""
        refs: list[str] = []
        # 顺手把过期的撤销历史丢掉 —— 过期条目里的文件就可以被清扫了
        try:
            self._prune_edit_history()
        except Exception:
            pass
        for tab in self._config.tabs.values():
            for job in (tab.jobs or []):
                if getattr(job, 'file_path', ''):
                    refs.append(job.file_path)
        for jobs in self._cleared_jobs_backup.values():
            for job in (jobs or []):
                if getattr(job, 'file_path', ''):
                    refs.append(job.file_path)
        for stack in (getattr(self, '_edit_undo_stack', None),
                      getattr(self, '_edit_redo_stack', None)):
            for entry in (stack or []):
                for job in (entry.get("jobs") or []):
                    if getattr(job, 'file_path', ''):
                        refs.append(job.file_path)
        for job in (getattr(self, '_flat_jobs', None) or []):
            if getattr(job, 'file_path', ''):
                refs.append(job.file_path)
        # 打印队列里还没开打的批次（2026-11-23）：它们的副本必须活到真正开打那一刻，
        # 否则清扫/保留期扫描会把「排在队里的活」的文件删掉。
        for item in (getattr(self, '_print_queue', None) or []):
            for job in (item.get("jobs") or []):
                if getattr(job, 'file_path', ''):
                    refs.append(job.file_path)
        worker = getattr(self, '_worker', None)
        for job in (getattr(worker, '_jobs', None) or []):
            if getattr(job, 'file_path', ''):
                refs.append(job.file_path)
        refs.extend(self._cloud_kept_paths())
        out = set()
        for p in refs:
            try:
                out.add(os.path.normcase(os.path.abspath(p)))
            except (OSError, ValueError):
                continue
        return out

    def _adopt_legacy_cloud_files(self) -> int:
        """把旧版本遗留在 %TEMP%\\hn_cloud_* 的云端任务文件收进暂存目录。

        旧版下载到系统临时目录：临时目录被清理、或旧版「启动清理 24h 以上 hn_cloud_*」
        都会删掉仍在列表里的任务文件 → 打印报文件不存在。升级后首次启动把这些文件复制
        一份到暂存目录并改指副本（必须早于 CloudClient.start() 的旧临时文件清理）。"""
        adopted = 0
        try:
            temp_root = os.path.normcase(os.path.abspath(tempfile.gettempdir()))
        except Exception:
            return 0
        for tab in self._config.tabs.values():
            for job in (tab.jobs or []):
                fp = getattr(job, 'file_path', '') or ''
                if not fp or staging.is_staged(fp):
                    continue
                try:
                    norm = os.path.normcase(os.path.abspath(fp))
                except (OSError, ValueError):
                    continue
                if not norm.startswith(temp_root + os.sep):
                    continue
                if not os.path.basename(fp).startswith("hn_cloud_"):
                    continue
                if not os.path.isfile(fp):
                    continue
                new_path = staging.stage_file(fp)
                if new_path and new_path != fp and os.path.isfile(new_path):
                    job.file_path = new_path
                    adopted += 1
        if adopted:
            try:
                self._save_config(sync_ui=False)
            except Exception as e:
                logger.warning(f"接管旧版云端临时文件后保存配置失败: {e}")
            self._file_logger.info("已接管 %d 个旧版云端临时文件到暂存目录", adopted)
        return adopted

    def _sweep_staged_files(self, reason: str = "", min_age_seconds: float = 0.0) -> int:
        """清理不再被任何任务引用的暂存副本，返回删除数量。"""
        try:
            removed = staging.sweep(self._staged_reference_paths(),
                                    min_age_seconds=min_age_seconds)
        except Exception as e:
            logger.warning(f"清理暂存副本失败: {e}")
            return 0
        if removed:
            self._log(f"🧹 已清理 {removed} 个暂存文件副本" + (f"（{reason}）" if reason else ""))
        return removed

    def _on_undo_expired(self):
        """撤回超时 → 确认清空，通知后端放弃被清空的云端任务。"""
        jobs = self._cleared_jobs_backup.pop(self._current_tab, [])
        # 清空已确认：暂存的时间戳作废（下一单重新计时，不沿用这单的创建时间）
        self._cleared_times_backup.pop(self._current_tab, None)
        self._abandon_jobs(jobs)
        self._restore_clear_button()
        if jobs:
            # 撤回窗口已过 = 清空确认 → 这些任务的暂存副本可以回收
            self._sweep_staged_files("清空已确认")

    def _restore_clear_button(self):
        """恢复清空按钮正常样式。"""
        self._btn_clear.setText("✖ 清空列表")
        self._btn_clear.setStyleSheet("")
        self._btn_clear.setObjectName("")
        self._btn_clear.style().unpolish(self._btn_clear)
        self._btn_clear.style().polish(self._btn_clear)

    def _cancel_undo_if_active(self):
        """新增任务时取消撤回状态 → 确认清空，通知后端放弃被清空的云端任务。"""
        if self._clear_undo_timer.isActive():
            self._clear_undo_timer.stop()
        jobs = self._cleared_jobs_backup.pop(self._current_tab, [])
        # 撤回已取消（用户直接加了新文件）= 清空确认，暂存时间戳同样作废
        self._cleared_times_backup.pop(self._current_tab, None)
        self._abandon_jobs(jobs)
        self._restore_clear_button()
        if jobs:
            # 撤回已取消 = 清空确认 → 回收这些任务的暂存副本
            self._sweep_staged_files("清空已确认")

    # ──────── 撤销 / 反撤销（Ctrl+Z / Ctrl+Y，2026-11-18 用户需求）────────
    # 只记「添加文件」「删除文件」两种结构变化：改份数/页码/双面这些是字段级实时编辑，
    # 各自有回退逻辑，再套一层撤销栈只会让 Ctrl+Z 变得不可预料。
    # 只允许撤销 5 分钟内的修改（`EDIT_UNDO_TIMEOUT`）：更早的操作多半已经开打/离开工位，
    # 让人按一次 Ctrl+Z 把半小时前的文件清单改回去，比不能撤销更危险。
    EDIT_UNDO_TIMEOUT = 300.0
    EDIT_UNDO_LIMIT = 60

    def _prune_edit_history(self) -> None:
        """把超过 5 分钟的历史丢掉（撤销与反撤销都按这个窗口作废）。"""
        cutoff = time.time() - float(self.EDIT_UNDO_TIMEOUT)
        for stack in (self._edit_undo_stack, self._edit_redo_stack):
            stack[:] = [e for e in stack if float(e.get("ts") or 0.0) >= cutoff]

    def _push_edit_history(self, entry: dict) -> None:
        """记一条可撤销的结构变化。新操作 ⇒ 反撤销栈作废（与文本编辑器的口径一致）。"""
        try:
            self._prune_edit_history()
            entry["ts"] = time.time()
            self._edit_undo_stack.append(entry)
            if len(self._edit_undo_stack) > self.EDIT_UNDO_LIMIT:
                del self._edit_undo_stack[:-self.EDIT_UNDO_LIMIT]
            self._edit_redo_stack.clear()
        except Exception as e:              # 记账失败绝不能影响加文件/删文件本身
            logger.warning(f"记录撤销历史失败: {e}")

    def _forget_edit_history(self, tab_key: str = "") -> None:
        """丢掉某标签页的历史（清空列表、关闭标签页这类「整页状态重置」之后用）。"""
        key = str(tab_key or self._current_tab)
        for stack in (self._edit_undo_stack, self._edit_redo_stack):
            stack[:] = [e for e in stack if str(e.get("tab") or "") != key]

    def _edit_entry_block_reason(self, entry: dict, action: str = "") -> str:
        """这条历史按 `action`（add/remove/order）现在还能不能应用；返回空串 = 可以。"""
        action = action or str(entry.get("action") or "")
        key = str(entry.get("tab") or "")
        tab = self._config.tabs.get(key)
        if tab is None:
            return f"标签页 {key} 已被关闭"
        if entry.get("tab_obj") is not None and entry.get("tab_obj") is not tab:
            # 标签页被删过又重编号（1→2），旧条目对不上具体那个页面了
            return "标签页已经重建，旧历史对不上了"
        if bool(getattr(tab, "frozen", False)):
            return f"标签页 {key} 已锁定（已提交打印）"
        jobs = list(getattr(tab, "jobs", []) or [])
        targets = list(entry.get("jobs") or [])
        for job in targets:
            if bool(getattr(job, "sent", False)):
                return "有文件已经打印/提交，不能撤销"
        present = [any(j is job for j in jobs) for job in targets]
        if action == "order":
            # 排序撤销只换顺序、不增删对象：任何一个文件已经不在列表里就说明中间被删过，
            # 旧快照对不上现在的清单（硬套回去会凭空多出/少掉文件）。
            if not all(present):
                return "有文件已经不在列表里了"
            return ""
        if action in ("bundle", "unbundle"):
            # 捆绑/解绑同样只改 `bundle_id`、不增删对象
            if not all(present):
                return "有文件已经不在列表里了"
            return ""
        if action == "remove" and not all(present):
            return "有文件已经不在列表里了"
        if action == "add" and all(present):
            return "这些文件已经在列表里了"
        return ""

    def _apply_edit_entry(self, entry: dict, invert: bool = False) -> bool:
        """应用一条历史（`invert=True` = 撤销时执行它的相反动作）。"""
        action = str(entry.get("action") or "")
        if action == "order":
            return self._apply_order_entry(entry, invert)
        if action in ("bundle", "unbundle"):
            return self._apply_bundle_entry(entry, invert)
        if invert:
            action = "remove" if action == "add" else "add"
        reason = self._edit_entry_block_reason(entry, action)
        if reason:
            verb = "撤销" if invert else "反撤销"
            self._log(f"↶ 不能{verb}：{reason}")
            return False
        key = str(entry.get("tab") or "")
        if not self._goto_tab(key):
            self._log(f"↶ 标签页 {key} 已经不见了，无法撤销")
            return False
        tab = self._config.tabs.get(key)
        if tab is None:
            return False
        jobs_now = list(getattr(tab, "jobs", []) or [])
        if action == "remove":
            targets = list(entry.get("jobs") or [])
            kept = [j for j in jobs_now if not any(j is t for t in targets)]
            if len(kept) == len(jobs_now):
                self._log("↶ 这些文件已经不在列表里了，无法撤销")
                return False
            for job in targets:
                try:
                    # 云端/预留订单要报「放弃」：撤销一次添加 = 这一单不打了，
                    # 不报的话顾客那头一直挂在"打印中"（与手动移除同一套动作）。
                    if not getattr(job, "sent", False):
                        self._abandon_cloud_job(job)
                except Exception as e:
                    logger.warning(f"撤销添加时放弃订单失败: {e}", exc_info=True)
                try:
                    self._cancel_convert_worker_for_path(job.file_path)
                except Exception:
                    pass
            self._set_jobs_of_tab(key, kept)
            # 撤销「添加」后暂存副本先留着（反撤销要把它放回来），过期由清扫按年龄回收
            self._sweep_staged_files("撤销添加", min_age_seconds=self.EDIT_UNDO_TIMEOUT + 30)
            self._log(f"↶ 已撤销添加 {len(targets)} 个文件（标签页 {key}）")
            return True
        if action == "add":
            targets = [j for j in (entry.get("jobs") or [])
                       if not any(j is k for k in jobs_now)]
            if not targets:
                self._log("↶ 这些文件已经在列表里了")
                return False
            rows = list(entry.get("rows") or [])
            pairs = sorted(zip(rows, targets), key=lambda p: int(p[0] or 0))
            jobs = list(jobs_now)
            for row, job in pairs:
                pos = max(0, min(int(row or 0), len(jobs)))
                jobs.insert(pos, job)
            self._set_jobs_of_tab(key, jobs)
            times = entry.get("times")
            if times:
                cur = self._config.tabs.get(key)
                if cur is not None and not (getattr(cur, "created_at", "")
                                            or getattr(cur, "started_at", "")
                                            or getattr(cur, "first_added_at", "")):
                    # 删光时订单时间被作废过 ⇒ 撤销把同一单的时间还回去
                    cur.created_at = str(times[0] or "")
                    cur.started_at = str(times[1] or "")
                    cur.first_added_at = str(times[2] or "")
                    self._save_config()
            self._log(f"↶ 已撤销删除 {len(targets)} 个文件（标签页 {key}）")
            return True
        return False

    def _apply_order_entry(self, entry: dict, invert: bool) -> bool:
        """撤销 / 反撤销一次排序（快照是 `id(job)` 序列，对象本身不变）。"""
        reason = self._edit_entry_block_reason(entry, "order")
        if reason:
            self._log(f"↶ 不能{'撤销' if invert else '反撤销'}：{reason}")
            return False
        key = str(entry.get("tab") or "")
        if not self._goto_tab(key):
            self._log(f"↶ 标签页 {key} 已经不见了，无法撤销")
            return False
        tab = self._config.tabs.get(key)
        if tab is None:
            return False
        snap = list(entry.get("order_before" if invert else "order_after") or [])
        jobs_now = list(getattr(tab, "jobs", []) or [])
        by_id = {id(j): j for j in jobs_now}
        if len(snap) != len(jobs_now) or any(i not in by_id for i in snap):
            self._log("↶ 文件列表已经变了，不能撤销这次排序")
            return False
        self._apply_job_order([by_id[i] for i in snap], record=False,
                              source=("撤销排序" if invert else "反撤销排序"))
        self._log(f"↶ 已{'撤销' if invert else '反撤销'}排序（标签页 {key}）")
        return True

    def _set_jobs_of_tab(self, key: str, jobs: list) -> None:
        """把任务列表写回指定标签页并刷新界面（撤销/反撤销专用入口）。"""
        tab = self._config.tabs.get(key)
        if tab is None:
            return
        if key == self._current_tab:
            # 走既有入口：含「两页别共享同一份 list」守卫 + _save_config()
            self._set_current_jobs(list(jobs))
        else:
            tab.jobs = list(jobs)
            self._save_config()
        if not jobs:
            self._reset_tab_order_times(key)
        if key == self._current_tab:
            self._rebuild_table()
            self._update_total_cost()
            self._refresh_tab_display()
            self._sync_edit_enabled(False)

    def _on_shortcut_undo(self):
        """Ctrl+Z：撤销最近一次「添加文件 / 删除文件 / 移动顺序」（只认 5 分钟内）。"""
        focused = QApplication.focusWidget()
        if isinstance(focused, (QLineEdit, QTextEdit, QPlainTextEdit)):
            return                      # 输入框里 Ctrl+Z 是文本撤销，别抢
        try:
            self._prune_edit_history()
            if not self._edit_undo_stack:
                self._log("↶ 没有可撤销的操作（只记录 5 分钟内的添加/删除/排序/捆绑）")
                return
            entry = self._edit_undo_stack.pop()
            if not self._apply_edit_entry(entry, invert=True):
                return
            self._edit_redo_stack.append(entry)
        except Exception as e:
            logger.exception("撤销失败")
            self._log(f"↶ 撤销失败：{e}")

    def _on_shortcut_redo(self):
        """Ctrl+Y：反撤销（恢复刚才被撤销的添加 / 删除 / 排序）。"""
        focused = QApplication.focusWidget()
        if isinstance(focused, (QLineEdit, QTextEdit, QPlainTextEdit)):
            return
        try:
            self._prune_edit_history()
            if not self._edit_redo_stack:
                self._log("↷ 没有可反撤销的操作（只记录 5 分钟内的添加/删除/排序/捆绑）")
                return
            entry = self._edit_redo_stack.pop()
            if not self._apply_edit_entry(entry, invert=False):
                return
            self._edit_undo_stack.append(entry)
        except Exception as e:
            logger.exception("反撤销失败")
            self._log(f"↷ 反撤销失败：{e}")

    def _on_progress(self, current: int, total: int, status: str):
        """更新进度条。"""
        self._progress_bar.setMaximum(total)
        self._progress_bar.setValue(current)
        self._status_label.setText(status)

    def _on_pdf_cached(self, md5: str, cached_path: str, name: str, ext: str, page_count: int, orientation: str):
        """打印转换后的图片 PDF 补写缓存索引（文件已由 worker 写入，这里只补 meta，供后续缓存命中）。"""
        if not self._cloud_client:
            return
        try:
            # cached_path 即目标缓存文件路径，_save_pdf_to_cache 内 samefile 命中 → 跳过复制、只写索引
            self._cloud_client._save_pdf_to_cache(md5, cached_path, name, ext, page_count, orientation)
        except Exception as e:
            self._log(f"  → 图片 PDF 缓存索引写入失败: {e}")

    def _on_job_finished(self, idx: int, success: bool, message: str):
        """单个任务完成回调：上报云端 + 标记完成（新 UI 无表格行操作）。"""
        flat_jobs = getattr(self, '_flat_jobs', [])
        if 0 <= idx < len(flat_jobs):
            job = flat_jobs[idx]
            self._report_job_result(job, success, message)
            if success:
                self._upload_local_coverage(job)
            # 2026-11-19：本地单在云端没有 file_id，结算页的缩略图只能由本机渲染
            self._queue_order_thumb(job)

    # ──────── 手动双面「半成品补救」（2026-11-10）────────
    # 背景：翻纸窗上的「⏭ 跳过本任务」、倒计时归零、关窗，原先一律把整批判"失败"。
    # 但纸其实已经印了第 1 趟（单面），程序一走了之 ⇒ 这叠纸变成没人管的半成品：
    # 客户拿到的是"只有一半内容"的东西，而程序/云端/结算都以为"没打"。
    # 现在的口径：**跳过不等于失败**，等于「这单只完成了一半」——
    #   ① 把半成品 PDF + 页序 + 归属写进 duplex_remedy 台账（重启也在）；
    #   ② 任务挂 `remedy_pending`，禁止被当作普通未完成任务重打（重打会把第 1 趟
    #      再出一遍，纸叠里多一套单面纸，之后补第 2 趟必然串页）；
    #   ③ 由本窗口的「⚠ 半成品补救…」接手：补打第 2 趟 / 整单重打 / 作废。
    def _on_cover_failed(self, msg: str):
        """首页（封面）没打出来：留痕、上状态栏、攒进批次收尾结论（🟡-E4）。

        以前这里只在日志里打一行「✗ 首页打印失败」，整批照样报「全部成功」——
        纸里少一页，收单的人只有翻日志才知道。这一页是单面单独打的一张，
        丢了不会让后面的文件错位，所以不必整批失败，但必须让人看见。
        """
        text = str(msg or "").strip() or "首页（封面）没打出来"
        self._log("⚠ 首页（封面）没打出来：" + text)
        try:
            self.statusBar().showMessage("⚠ 首页没打出来：这一单缺封面，请人工补打", 30000)
        except (AttributeError, RuntimeError):
            pass
        notes = getattr(self, "_cover_failed_notes", None)
        if not isinstance(notes, list):
            notes = []
            self._cover_failed_notes = notes
        notes.append(text)
        # 只留最近 20 条，避免长时间运行后无限增长
        if len(notes) > 20:
            del notes[:-20]

    def _on_job_stalled(self, idx: int, message: str, record):
        """某个任务「只打了第 1 趟」：不判失败，挂到补救台账上等人补打。"""
        flat_jobs = getattr(self, '_flat_jobs', [])
        job = flat_jobs[idx] if 0 <= idx < len(flat_jobs) else None
        rid = str((record or {}).get("id") or "") if isinstance(record, dict) else ""
        if job is not None and rid:
            job.remedy_pending = rid
            self._batch_stalled = True
            self._save_config()
        self._log(f"⚠ 半成品：{message}")
        if rid:
            self._log(f"→ 已记入「半成品补救」（{rid}）：纸先别动，"
                      f"选项 → ⚠ 半成品补救… 里可以补打第 2 趟")
        else:
            self._log("⚠ 没拿到半成品记录 —— 这单只能人工重打或作废")
        dlg = getattr(self, '_remedy_dialog', None)
        if dlg is not None:
            try:
                dlg.reload()
            except (AttributeError, RuntimeError):
                pass
        self._refresh_remedy_action_text()

    def _refresh_remedy_action_text(self):
        """菜单项文案带上待处理数（0 时不带括号，免得天天盯着一个"（0）"）。"""
        act = getattr(self, '_remedy_action', None)
        if act is None:
            return
        try:
            n = int(duplex_remedy.pending_count())
        except Exception:
            n = 0
        try:
            act.setText(f"⚠ 半成品补救…（{n}）(&R)" if n else "⚠ 半成品补救…(&R)")
        except (AttributeError, RuntimeError):
            pass

    def _open_duplex_remedy_dialog(self):
        dlg = getattr(self, '_remedy_dialog', None)
        if dlg is None:
            dlg = DuplexRemedyDialog(self)
            dlg.pass2_requested.connect(self._on_remedy_pass2)
            dlg.reprint_requested.connect(self._on_remedy_reprint)
            dlg.abandon_requested.connect(self._on_remedy_abandon)
            self._remedy_dialog = dlg
        dlg.reload()
        dlg.show()
        dlg.raise_()
        dlg.activateWindow()

    def _find_jobs_for_remedy(self, rec: dict) -> list:
        """按台账 items 找回**当前还在列表里**的那些任务（可能已被删/被取消）。

        items 只存了快照（tab_key + 名字/路径），job 对象重启后是新造的 ⇒ 必须按
        同一套标识重新定位：优先 file_path（暂存副本路径稳定），其次显示名。
        """
        out = []
        if not isinstance(rec, dict):
            return out
        tabs = self._config.tabs or {}
        for it in (rec.get("items") or []):
            if not isinstance(it, dict):
                continue
            tk = str(it.get("tab_key") or "")
            fp = str(it.get("file_path") or "")
            nm = str(it.get("display_name") or "")
            tid = int(it.get("task_id") or 0)
            oid = int(it.get("order_id") or 0)
            cand_tabs = ([tabs[tk]] if tk in tabs else list(tabs.values()))
            for tab in cand_tabs:
                hit = None
                for job in (getattr(tab, "jobs", None) or []):
                    if tid and int(getattr(job, "task_id", 0) or 0) == tid:
                        hit = job
                        break
                    if fp and str(getattr(job, "file_path", "") or "") == fp:
                        hit = job
                        break
                    if nm and (str(getattr(job, "display_name", "") or "") == nm):
                        hit = job
                        break
                if hit is not None and (oid == 0 or int(getattr(hit, "order_id", 0) or 0) in (0, oid)):
                    out.append(hit)
                    break
        return out

    def _remedy_busy_reason(self) -> str:
        """补救也要用同一台打印机与同一个出纸槽，忙的时候不能插队。"""
        # 线程已经结束、对象却没被清掉（done 信号丢失等极端情况）→ 就地清掉，
        # 否则"另一个补救补打还在跑"会永久挡住所有补救（2026-11-17 现场症状 ②）。
        _rw = self._remedy_worker
        if _rw is not None and not _rw.isRunning():
            self._remedy_worker = None
            self._remedy_mode = ""
        if self._worker is not None and self._worker.isRunning():
            return "有打印任务正在进行"
        if self._stack_flush_worker is not None and self._stack_flush_worker.isRunning():
            return "整叠第 2 趟正在打印（出纸槽被那一叠独占）"
        if self._remedy_worker is not None and self._remedy_worker.isRunning():
            return ("另一轮补救还没结束 —— 若它正停在等纸就位，请到「手动双面打印」窗点"
                    "「⏭ 取消本次补打」，然后再回来重试")
        if self._print_starting:
            return "正在取号/上报订单"
        return ""

    def _start_remedy_worker(self, rid: str, mode: str = "pass2") -> bool:
        rec = duplex_remedy.get(rid)
        if not rec:
            QMessageBox.information(self, "半成品补救",
                                    "这条记录已经不在了（可能已补打完或被作废）。")
            self._refresh_remedy_action_text()
            return False
        if mode != "reprint" and rec.get("stage") == duplex_remedy.STAGE_PASS2_PARTIAL:
            QMessageBox.warning(
                self, "半成品补救",
                "这条记录的第 2 趟已经打了一部分 —— 这叠纸不能再补第 2 趟。\n\n"
                "请用「🖨 整单重打」（重打两趟）或「✖ 作废（按失败收尾）」。")
            return False
        problems = duplex_remedy.problems(rec)
        if problems:
            QMessageBox.warning(self, "半成品补救",
                                "这条记录现在补不了：\n\n" +
                                "\n".join(f"· {p}" for p in problems))
            return False
        why = self._remedy_busy_reason()
        if why:
            QMessageBox.information(self, "半成品补救", f"现在不能补打：{why}。稍后再试。")
            return False
        if not self._has_members():
            self._show_no_member_hint()
            return False
        # 先把常驻窗强制切到「补救」态，再起线程：顺序不能反 —— worker 的 flip_required
        # 一到就要靠这个状态被 set_flippable() 认出来。不切的话窗口会停在上一轮留下的
        # pass2/done 态，界面永远不出现（现场"补救卡死"的直接原因，2026-11-17）。
        _what = "整单重打" if mode == "reprint" else "补打第 2 趟"
        try:
            _dlg = self._ensure_duplex_dialog()
            # 补救态也要交代是哪一单（2026-12-02 用户要求）：号码从台账记录里的
            # items[].order_number 取；老记录没记号 ⇒ 空串 ⇒ 那一行藏掉。
            _dlg.set_order_number("、".join(self._remedy_order_numbers(rec)))
            _dlg.begin_remedy(
                f"正在准备{_what}……出纸槽和纸盘都留给这一叠，别插别的打印任务。",
                what=_what, sheets=int(rec.get("sheet_count") or 0),
                estimate_sec=0.0, timeout_sec=DuplexRemedyWorker.FLIP_TIMEOUT_SEC)
            self._show_duplex_dialog(_dlg)
        except (AttributeError, RuntimeError, TypeError):
            pass
        worker = DuplexRemedyWorker(
            rec, mode=mode,
            printer_name=(self._config.printer_name or ""),
            # 纸张以记录里那一批的 effective paper 为准（表格/图片才有纸，Word/PDF 为空 ⇒
            # 驱动默认纸）。这里不再用全局 paper_size，否则补救一趟又会把 A4 压给 Word/PDF。
            paper="",
            dpi=int(self._config.render_dpi or 0),
            # 缩放：**不传**（None）—— 让 worker 用台账记录里那一批的值，补打才是原样复现。
            parent=self)
        worker.progress.connect(self._on_progress)
        worker.log_message.connect(self._log)
        worker.flip_required.connect(self._on_remedy_flip_required)
        worker.done.connect(self._on_remedy_done)
        self._remedy_worker = worker
        self._remedy_mode = "reprint" if mode == "reprint" else "pass2"
        worker.start()
        self._log(f"▶ 开始补救：{'整单重打' if self._remedy_mode == 'reprint' else '补打第 2 趟'}"
                  f"（{duplex_remedy.summary_line(rec)}）")
        # v7.28：结算页立刻显示「第 N 趟中」，而不是一直挂着「第 2 趟被跳过」
        _stage = "pass1" if self._remedy_mode == "reprint" else "pass2"
        for _num in self._remedy_order_numbers(rec):
            self._report_order_stage(
                _num, _stage,
                f"半成品补救：{'整单重打第 1 趟中' if _stage == 'pass1' else '补打第 2 趟中'}")
        self._refresh_remedy_action_text()
        return True

    def _on_remedy_flip_required(self, text: str, timeout_sec: int):
        """补救 worker 也要人工确认放纸 —— 复用那个常驻翻纸窗（同一个按钮）。"""
        self._on_flip_required(text, timeout_sec)

    def _on_remedy_progress(self, cur: int, total: int, text: str):
        self._on_progress(cur, total, text)

    def _on_remedy_log(self, text: str):
        self._log(text)

    def _on_remedy_done(self, ok: bool, message: str, rid: str):
        _w = self._remedy_worker
        _printed_any = bool(getattr(_w, "_printed_any", False))
        self._remedy_worker = None
        self._remedy_mode = ""
        # 线程还在 run() 的收尾里（done 是 run() 里 emit 的）—— 等它真的退出再放行新打印，
        # 否则"补救刚结束"的瞬间新单能挤进打印机，页序就串了。
        if _w is not None:
            try:
                _w.wait(5000)
            except (RuntimeError, AttributeError):
                pass
        # 常驻窗必须收回到「结束」态（= 一定调 finish_remedy，里面把 _mode 置回 done）：
        # 不收的话下一轮补救的 set_flippable() 会被态势守卫挡掉、界面永远不出现，
        # 操作员看到的就是"补救状态卡住、再也启动不了下一个补救"（2026-11-17 现场）。
        try:
            self._ensure_duplex_dialog().finish_remedy(("✓ " if ok else "✗ ") + str(message or ""))
        except (AttributeError, RuntimeError, TypeError):
            pass
        self._log(("✓ " if ok else "✗ ") + message)
        rec = duplex_remedy.get(rid) if rid else None
        jobs = self._find_jobs_for_remedy(rec) if rec else []
        if ok:
            duplex_remedy.resolve(rid, note=message)
            for job in jobs:
                job.remedy_pending = ""
            if jobs:
                self._save_config()
            # 补救完成的这一单现在才算真的打完：走正常成功回报
            # （云端的 print_success 覆盖任何终态；本地单本来就是 sent）。
            for job in jobs:
                self._report_job_result(job, True, message)
                self._log(f"✓ 任务已补完：{getattr(job, 'display_name', '') or ''}")
            # v7.28：补打成功 ⇒ 清掉「第 N 趟被跳过」的中间态；若这一单曾被判 failed
            # （操作员作废后又反悔补打），restore=true 把它修回 sent（结算页回到「已完成」）。
            for _num in self._remedy_order_numbers(rec):
                self._report_order_stage(_num, "", "半成品补救补打成功", restore=True)
        else:
            # 没打完就保持 pending（纸还是半成品），只记一次尝试与原因；
            # 不判失败 —— 判失败会把"打了前一半"的单记成"没打"。
            _stage = str((rec or {}).get("stage") or "")
            if _printed_any and _stage != duplex_remedy.STAGE_PASS2_PARTIAL:
                # 这一轮补救已经往这叠纸上送过面 → 背面不再完整，补第 2 趟已无意义
                _stage = duplex_remedy.STAGE_PASS2_PARTIAL
            duplex_remedy.mark_stalled(rid, reason=message, stage=_stage)
            self._log("→ 半成品记录保留，随时可以再试（或整单重打 / 作废）")
            # v7.28：补给云端一个明确的「第二趟失败」，结算页别停在「第二趟中」
            for _num in self._remedy_order_numbers(rec):
                self._report_order_stage(
                    _num, "pass2_failed", f"第二趟补救失败：{str(message or '')[:80]}")
        self._refresh_remedy_action_text()
        dlg = getattr(self, '_remedy_dialog', None)
        if dlg is not None:
            try:
                dlg.reload()
            except (AttributeError, RuntimeError):
                pass
        try:
            self._status_bar.showMessage(message, 12000)
        except (AttributeError, RuntimeError):
            pass

    def _on_remedy_pass2(self, rid: str):
        self._start_remedy_worker(rid, mode="pass2")

    def _remedy_order_numbers(self, rec) -> list:
        """半成品台账记录里涉及哪些订单号（补打成功/作废时要把阶段报回去）。"""
        nums: list = []
        for it in ((rec or {}).get("items") or []):
            try:
                num = str((it or {}).get("order_number") or "").strip()
            except Exception:
                num = ""
            if num and num not in nums:
                nums.append(num)
        return nums

    def _on_remedy_reprint(self, rid: str):
        rec = duplex_remedy.get(rid)
        if not rec:
            return
        if QMessageBox.question(
                self, "整单重打",
                f"整单重打会把这一单的第 1 趟重新打一遍（{rec.get('sheet_count', 0)} 张纸），"
                "然后等人工翻纸再打第 2 趟。\n\n"
                "出纸槽里现有的那叠半成品纸请先收走，否则新旧两叠会混在一起。\n\n"
                "继续？", QMessageBox.Yes | QMessageBox.No, QMessageBox.No) != QMessageBox.Yes:
            return
        self._start_remedy_worker(rid, mode="reprint")

    def _on_remedy_abandon(self, rid: str):
        rec = duplex_remedy.get(rid)
        if not rec:
            return
        if QMessageBox.question(
                self, "作废半成品",
                "作废后这一单按「失败」收尾（云端/结算会显示失败），台账记录归档。\n\n"
                "只在这个半成品已经没用（客户取消了 / 纸已丢弃）时才作废。继续？",
                QMessageBox.Yes | QMessageBox.No, QMessageBox.No) != QMessageBox.Yes:
            return
        jobs = self._find_jobs_for_remedy(rec)
        duplex_remedy.abandon(rid, note="操作员在「半成品补救」窗作废")
        for job in jobs:
            job.remedy_pending = ""
        if jobs:
            self._save_config()
        # v7.28 用户要求：失败原因要写清是**哪一趟**没完成（不能只说「手动双面未完成」）
        _msg = "手动双面未完成：第二趟被跳过（第 1 趟已打出，操作员作废半成品）"
        for job in jobs:
            self._report_job_result(job, False, _msg)
        # 结算页状态列显示「第二趟被跳过」（status 仍是 failed，金额口径不变）
        for _num in self._remedy_order_numbers(rec):
            self._report_order_stage(
                _num, "pass2_skipped",
                "第二趟被跳过（第 1 趟已打出，操作员在「半成品补救」窗作废）")
        self._log(f"✖ 已作废半成品 {rid}（{len(jobs)} 个任务按失败收尾）")
        self._refresh_remedy_action_text()
        dlg = getattr(self, '_remedy_dialog', None)
        if dlg is not None:
            try:
                dlg.reload()
            except (AttributeError, RuntimeError):
                pass

    def _reconcile_remedy_marks(self) -> int:
        """重启对账：job 上的 `remedy_pending` 与台账必须一致。

        台账里已经没有（已被补打/作废/清理）的标记要清掉 —— 否则那单会永远被
        半成品闸门挡住、既打不出也删不掉。反向也补：台账还 pending 但 job 丢了标记，
        就按 items 重新标上（补打完成时才知道该给哪几个任务报成功）。
        """
        try:
            alive = {str(r.get("id") or "") for r in duplex_remedy.pending()}
        except Exception:
            return 0
        fixed = 0
        for tab in (self._config.tabs or {}).values():
            for job in (getattr(tab, "jobs", None) or []):
                mark = str(getattr(job, "remedy_pending", "") or "")
                if mark and mark not in alive:
                    job.remedy_pending = ""
                    fixed += 1
        for rid in alive:
            rec = duplex_remedy.get(rid)
            if not rec:
                continue
            for job in self._find_jobs_for_remedy(rec):
                if str(getattr(job, "remedy_pending", "") or "") != rid:
                    job.remedy_pending = rid
                    fixed += 1
        if fixed:
            self._save_config()
            self._log(f"🔧 半成品补救：已校正 {fixed} 个任务的补救标记")
        return fixed

    def _check_duplex_remedy_startup(self):
        """启动时检查上次留下的半成品：不查就没人知道出纸槽里/纸盘里还有一堆半成品。"""
        try:
            duplex_remedy.prune()
            recs = duplex_remedy.pending()
        except Exception as e:
            self._log(f"⚠ 半成品台账读取失败：{type(e).__name__}: {e}")
            return
        self._reconcile_remedy_marks()
        self._refresh_remedy_action_text()
        if not recs:
            return
        n = len(recs)
        self._log(f"⚠ 有 {n} 个批次只打了第 1 趟（半成品），纸别丢：选项 → ⚠ 半成品补救…")
        try:
            self._status_bar.showMessage(
                f"⚠ 有 {n} 个半成品批次待补救（选项 → ⚠ 半成品补救…）", 20000)
        except (AttributeError, RuntimeError):
            pass
        if not self._is_startup_interactive():
            return
        if QMessageBox.question(
                self, "半成品补救",
                f"上次有 {n} 个批次只打了第 1 趟（翻纸被跳过/超时/第 2 趟失败），"
                "这些纸还在出纸槽或纸盘里。\n\n现在打开「半成品补救」处理吗？",
                QMessageBox.Yes | QMessageBox.No, QMessageBox.No) == QMessageBox.Yes:
            self._open_duplex_remedy_dialog()

    def _is_startup_interactive(self) -> bool:
        """无人值守/自动化跑的时候别弹模态框（会堵死队列）。"""
        return not bool(getattr(self, '_automation_busy', False))


    def _report_job_result(self, job, success: bool, message: str,
                           tab_key: str = "", owner_name: str = "",
                           is_admin_print: bool | None = None):
        """一个任务的收尾：标记完成 + 上报云端（成功/失败）。

        攒批模式要复用：第 2 趟打完时整叠的每个任务一起收尾，那时它们早已不在
        `self._flat_jobs` 里（那是另一次 worker 的列表），也不该按"当前前台标签页"
        猜归属 —— 所以归属/管理员标记由调用方显式传入（标签页可能已被删/改名）。
        """
        task_id = getattr(job, 'task_id', 0)
        if success:
            # 打印成功 → 标记已完成并立即持久化，异常退出重载后仍保留，退出时不再放弃
            job.sent = True
            # 真实打印完成时刻：离线单重连后「换号补报」要用它当 created_at
            # （否则后端把补报时刻当成打印时间，见 PrintJob.finished_at）。
            if not getattr(job, "finished_at", ""):
                job.finished_at = datetime.now().strftime("%Y-%m-%d %H:%M:%S")
            self._save_config()
        if not task_id:
            # 本地单（来源=本地，没有云端 task_id）：它的 `sent` 是**打印启动那一刻**由
            # /api/local_orders 写下的（幂等：重复上报直接跳过）⇒ 失败必须单独回落，否则结算页
            # 把没打出来的单记「已完成」并计入收益（2026-10-23 现场：缺纸中断 + 攒批放弃整叠）。
            if not success:
                self._report_local_order_failed(job, message)
            return
        if not self._cloud_client:
            return
        if success:
            # 归属标记（v24）：云端订单为顾客订单，由打印它的管理员盖章（订单号右侧下拉选择）。
            # 2026-12：后台打印（无障碍）时 _printing_tab_key 指向实际标签页，不用前台标签页
            if not owner_name and is_admin_print is None:
                tab = self._config.tabs.get(
                    tab_key or getattr(self, "_printing_tab_key", "") or self._current_tab)
                if tab:
                    owner_name = (tab.owner_name or "").strip()
                    is_admin_print = bool(tab.is_admin_print)
            # 上报实际打印配置（本地可能修改过份数/双面/范围/页数），后端同步 order_files
            # 单双面标记与实际一致：有效打印页数=1 时（整份 1 页 / 范围恰好选 1 页）物理上即单面打印
            eff_pages = _count_pages_in_range(job.page_range or "", job.page_count or 0)
            report_cfg = {
                "copies": job.copies,
                "duplex": job.duplex if eff_pages > 1 else "off",
                "page_range": job.page_range or "",
                "page_count": job.page_count or 0,
            }
            if owner_name:
                report_cfg["owner_name"] = owner_name
            # v24.1：归属标记随打印回报（管理员可在机位勾选/取消），后端同步 orders
            report_cfg["is_admin_print"] = bool(is_admin_print)
            # 墨量覆盖率（2026-12-02）：本次真实打印的逐页灰度均值；无测量时后端会跳过。
            _covr = getattr(job, "coverage", None)
            if isinstance(_covr, dict) and _covr.get("run_id"):
                report_cfg["coverage"] = _covr
            self._cloud_client.report_success(task_id, report_cfg)
        else:
            self._cloud_client.report_fail(task_id, message)

    def _upload_local_coverage(self, job) -> None:
        """本地单：打印成功后把本次覆盖率补报给云端（2026-12-02 覆盖率计划 P1）。

        走独立端点 `/api/local_order_metrics`，**不重发** `/api/local_orders`（那会改订单
        状态/金额）。只报"真测到页"的 run；未测（Sumatra/xlsx）不报，后端算估算值。
        失败只记日志：覆盖率是统计口径，绝不能影响打印成功路径。
        """
        try:
            cov = getattr(job, "coverage", None)
            if not isinstance(cov, dict) or not cov.get("pages"):
                return
            if int(getattr(job, "task_id", 0) or 0):
                return                      # 云端单走 report_success 的 coverage 字段
            num = str(getattr(job, "order_number", "") or "").strip()
            if not num or "-L" in num.upper() or num.startswith("LOCAL-"):
                return                      # 本地临时号云端没有这行
            client = self._cloud_client
            api_url = (getattr(client, "api_url", "") or "").rstrip("/")
            if not client or not api_url:
                return
            name = (job.display_name or os.path.basename(job.file_path or ""))
            printed_at = str(getattr(job, "finished_at", "") or "")
            if not printed_at:
                printed_at = time.strftime("%Y-%m-%d %H:%M:%S")
            payload = {
                "order_number": num,
                "client_id": getattr(client, "client_id", "") or "",
                "files": [{
                    "file_name": name,
                    "page_count": int(getattr(job, "page_count", 0)
                                      or len(cov.get("pages") or [])),
                    "copies": max(1, int(getattr(job, "copies", 1) or 1)),
                    "run_id": str(cov.get("run_id") or ""),
                    "printed_at": printed_at,
                    "cov_milli": ",".join(str(int(x)) for x in (cov.get("pages") or [])),
                    "source": str(cov.get("source") or "gdi"),
                }],
            }
            resp = http_requests.post(
                f"{api_url}/api/local_order_metrics",
                headers=auth_headers(getattr(client, "auth_token", ""),
                                     getattr(client, "client_id", "")),
                json=payload, timeout=5)
            if not (resp.ok and (resp.json() or {}).get("success")):
                logger.warning("覆盖率上报失败: %s → HTTP %s %s", num,
                               getattr(resp, "status_code", "?"),
                               str(getattr(resp, "text", "") or "")[:200])
        except Exception as e:
            logger.warning("覆盖率上报异常: %s: %s", type(e).__name__, e)

    def _report_local_order_failed(self, job, message: str = ""):
        """本地单打印失败 → 把云端那笔「已完成」回落成「失败」（后台线程，不挡 GUI）。

        为什么必须有这条路（2026-10-23 现场，HN20261023-0013）：
          本地单的 `status='sent'` 是**打印启动那一刻**由 `/api/local_orders` 写下的
          （单据化 + 幂等：重复上报直接跳过），这条链路**没有失败分支** —— 缺纸中断、操作员
          在 Windows 里取消作业、攒批「放弃整叠」，订单在结算页仍是「已完成」，金额还进了收益。
          云端单不受影响：它们由 print_success / print_failed 按 task_id 回报。

        走向新接口 `/api/local_order_status`（只允许 failed，且只认本地单）：后端把父单与
        全部子任务一起改成 failed，人工订正过的终态（已取消/放弃打印/被打回）不覆盖。

        离线/取号失败时的 `-L` 临时号跳过（云端没有这笔单，换正式号后由同步流程补报；
        离线期间的失败目前**不会**补报——离线库没有状态列，这一点已知并记录在文档里）。
        """
        order_number = str(getattr(job, "order_number", "") or "").strip()
        client = self._cloud_client
        if not order_number or client is None:
            return
        upper = order_number.upper()
        if "-L" in upper or upper.startswith("LOCAL-"):
            # 🔴-B9（2026-11-10 体检）：离线单（-L 号）此时云端还没有这笔单，报不上去；
            # 但"没打出来"这件事必须留痕 —— 否则重连补报会按"已完成"落地（没出纸却记账）。
            # 记到离线库的 print_failed 列，换号补报成功后再回落成 failed。
            if self._offline_sync is not None:
                try:
                    self._offline_sync.mark_print_failed(order_number, message)
                    self._log(f"📴 离线订单 {order_number} 本地打印失败已记下："
                              "重连补报后会自动回落成「失败」")
                except Exception as e:
                    logger.warning(f"标记离线订单打印失败失败: {e}")
            return
        api_url = (client.api_url or "").rstrip("/")
        # S1-01：本机设备 token 优先（全局 token 2026-11-04 轮换后已失效，见取号处注释）
        token = client.auth_token or ""
        if not api_url or not token:
            return
        payload = {
            "order_number": order_number,
            "status": "failed",
            "reason": str(message or "")[:200],
            "client_id": getattr(client, "client_id", "") or "",
        }

        def _net():
            try:
                resp = http_requests.post(
                    f"{api_url}/api/local_order_status",
                    headers=auth_headers(token), json=payload, timeout=10)
                try:
                    body = resp.json()
                except Exception:
                    body = {}
                if resp.ok and body.get("success"):
                    changed = body.get("changed", False)
                    self._cloudConnSyncLog.emit(
                        f"📋 本地订单 {order_number} → 失败"
                        f"（{str(message or '')[:40]}）"
                        + ("" if changed else "：云端已是终态/无需改动"))
                else:
                    self._cloudConnSyncLog.emit(
                        f"⚠️ 本地订单 {order_number} 失败状态回落未成功: "
                        f"{(body.get('message') if isinstance(body, dict) else '') or resp.text[:120]}")
            except Exception as e:
                self._cloudConnSyncLog.emit(
                    f"⚠️ 本地订单 {order_number} 失败状态回落异常: {e}")

        threading.Thread(target=_net, daemon=True).start()

    # ── 手动双面中间态上报（v7.28，2026-11-19 用户要求）────────────────────
    # 需求原话：「对于不支持自动双面的打印机，其订单状态需要有『第一趟中』『第二趟中』
    # 『第二趟等待中』三个中间状态，而且任何一个阶段被跳过，都需要在失败原因中写详细的
    # 失败阶段」。落地方式：本地工具在两趟之间把阶段报给云端，云端只写**显示层**列
    # （orders.duplex_stage / duplex_note），订单 status 与金额/页数口径一个字都不动
    # （硬规矩 7：结算只认 sent；硬规矩 13：跳过不是失败）。半成品补救补打成功后发
    # restore=True 把这一单从 failed 修回 sent。
    DUPLEX_STAGE_LABELS_ZH = {
        "pass1": "第一趟中", "pass2_wait": "第二趟等待中", "pass2": "第二趟中",
        "pass1_skipped": "第一趟被跳过", "pass2_skipped": "第二趟被跳过",
        "pass2_failed": "第二趟失败",
    }

    def _report_order_stage(self, order_number: str, stage: str, reason: str = "",
                            restore: bool = False) -> None:
        """把一个本地单的手动双面阶段报给云端（后台线程，失败只写日志）。

        · `-L` / `LOCAL-` 临时号跳过：云端还没有这笔单，换号补报后阶段已经过期；
        · 只在「手动双面（无自动双面器）」路径上调用，攒批模式不报（那边有自己的出纸槽台账）；
        · `restore=True` + `stage=''` ⇒ 半成品补救补打成功，把 failed 修回 sent。
        """
        order_number = str(order_number or "").strip()
        client = self._cloud_client
        if not order_number or client is None:
            return
        upper = order_number.upper()
        if "-L" in upper or upper.startswith("LOCAL-"):
            return
        api_url = (client.api_url or "").rstrip("/")
        token = client.auth_token or ""
        if not api_url or not token:
            return
        payload = {
            "order_number": order_number,
            "stage": str(stage or ""),
            "reason": str(reason or "")[:200],
        }
        if restore:
            payload["restore"] = True

        def _net():
            try:
                resp = http_requests.post(
                    f"{api_url}/api/local/order_stage",
                    headers=auth_headers(token), json=payload, timeout=10)
                try:
                    body = resp.json()
                except Exception:
                    body = {}
                if not (resp.ok and isinstance(body, dict) and body.get("success")):
                    _msg = ((body.get("message") if isinstance(body, dict) else "")
                            or resp.text[:120])
                    logger.warning(
                        f"手动双面阶段上报未成功: {order_number} {stage or '(清空)'} → {_msg}")
            except Exception as e:
                logger.warning(f"手动双面阶段上报异常: {order_number} {stage or '(清空)'} → {e}")

        threading.Thread(target=_net, daemon=True).start()

    def _on_duplex_stage(self, payload):
        """PrintWorker.duplex_stage 信号 → 逐个订单上报（只写显示层，不改订单状态）。"""
        if not isinstance(payload, dict):
            return
        stage = str(payload.get("stage") or "")
        reason = str(payload.get("reason") or "")
        orders = payload.get("orders") or []
        if not isinstance(orders, (list, tuple)):
            return
        for num in orders:
            self._report_order_stage(str(num or ""), stage, reason)
        if stage:
            _label = self.DUPLEX_STAGE_LABELS_ZH.get(stage, stage)
            self._log(f"🖨 手动双面阶段：{_label}" + (f"（{reason}）" if reason else ""))

    # ──────── 手动双面（无自动双面器的机型：程序自己分两趟 + 人工翻纸）────────

    def _printer_profile(self) -> PrinterProfile:
        """当前打印队列的档案（print_config.json 的 printer_profiles；没登记返回默认/未确认）。"""
        return self._config.get_profile(self._config.printer_name)

    # ── 双面能力：未确认就明说 + 给用户一个自己盖章的入口（2026-10-17 事故防呆）──

    def _warn_if_duplex_capability_unknown(self, force: bool = False):
        """当前队列的双面能力没盖章时，在日志里明确写出后果（同一队列同一状态只说一次）。

        为什么必须说出来：能力"未确认"时程序按**旧行为**把双面请求交给驱动，而
        HP LaserJet 1018/1020/1022 这类无自动双面器的机型**驱动会虚报支持**
        （实测本机「HP LaserJet 1020」USB005 队列报 DC_DUPLEX=1 / 接受 Duplex=2），
        实际弹出的是**驱动程序自带**的手动双面向导（「双面打印说明」：偶数页先打 →
        提示整叠搬回 → 再打奇数页）——2026-10-17 现场就是这样：单页文件先吐一张空白页
        再打正式页，而且**完全没走**程序自己的两趟控制器。日志里不说，用户永远不知道
        该去盖这个章。

        虚拟打印机（Print to PDF / XPS / OneNote / Adobe PDF…）不出纸，双面对它是空操作，
        不提示（否则天天刷日志，真问题会被淹掉）。切队列时会重判一次。
        """
        try:
            queue = (self._config.printer_name or "").strip()
            if not queue:
                return
            from pdf_printer import is_virtual_printer
            if is_virtual_printer(queue):
                return
            prof = self._printer_profile()
            if prof.auto_duplex is not None:
                self._duplex_warned = ""       # 盖章后复位：以后再回到未确认还能再提示
                return
            if not force and getattr(self, "_duplex_warned", "") == queue:
                return                          # 同一队列同一状态只说一次（切回来才再说）
            self._duplex_warned = queue
            self._log(f"⚠ 打印机「{queue}」的双面能力未确认：含双面文件的作业按驱动双面提交。"
                      f"若本机没有自动双面器（HP LaserJet 1018/1020/1022 这类驱动会虚报支持），"
                      f"实际走的是驱动程序自带的「双面打印说明」向导（偶数页先打 → 提示翻纸 → "
                      f"再打奇数页），单页文件还可能先吐一张空白页。"
                      f"请用「选项 → 打印机双面能力…」盖章，改用程序自己的两趟控制器"
                      f"（全程单面、只翻一次纸、第 2 趟自动 180° 补偿）。")
        except Exception as e:      # 启动早期/半初始化的验收环境都要能安全调用
            logger.debug(f"双面能力提示失败（忽略）: {e}")

    def _on_default_task_options(self):
        """旧入口（菜单已并入「设置」）：打开「设置 → 默认任务参数」。"""
        try:
            win = SettingsWindow(self)
            win.open_page("default_task")
            win.exec()
        except Exception:
            logger.exception("打开默认任务参数失败")
            QMessageBox.warning(self, "默认任务参数", "打开设置窗口失败，详见日志。")

    def _apply_default_task_options(self, vals: dict, layout_before: dict | None = None,
                                    ppt_layout_before: dict | None = None) -> bool:
        """把「默认任务参数」页的值写进配置并落盘（原 _on_default_task_options 的保存体）。

        两件事分开存、各自独立生效（见 printer_config 的 DEFAULT_TASK_OPTIONS 注释）：
          · `paper_size`：标量，打印时经 `effective_paper()` 只套给**表格/图片**批次
            （PrintWorker → print_pdf/print_plan_pass 的 paper=）；Word/PDF 一律 paper=""
            用文档自带的页面设置。默认 A4；
          · `default_task_options`：版式项，给 xlsx 引擎的 print_options，也是新增文件的初值
            （DPI / 图片方向 / 排除末尾空白页 / 封面单独打印）；**空 = 从未配置**，
            引擎走旧行为（不传 print_options、新任务字段仍按原逻辑推导），
            所以"没动过的人升级后看不出差别"。

        `layout_before` 是**打开这一页之前**的版式快照（`task_options_to_print_options`）：
        用它判断这次到底有没有改到"会进 PDF"的那几个键。不传就按当前配置算（＝判据相等，
        不会触发重渲染）—— 单独调这个函数（例如验收脚本）时不会误伤队列。
        """
        try:
            if layout_before is None:
                layout_before = task_options_to_print_options(self._config.task_options())
            if ppt_layout_before is None:
                ppt_layout_before = task_options_to_ppt_options(self._config.task_options())
            self._config.paper_size = normalize_paper_size(vals.get("paper"))
            # 只存**与出厂默认不同**的键（差量），不存整份：
            #   · 空 dict = 从未配置 = 引擎接到 None = 旧行为，这是"没动过的人升级后看不出差别"的依据；
            #   · 稀疏存储还能保住"没配过的键=按文件自动推导"（例如 duplex_mode 是按页面方向推的、
            #     blank_tail 是按 PDF 末尾检测的）。存整份等于把这些自动推导一律钉死成默认值。
            self._config.default_task_options = {
                k: v for k, v in vals.items() if DEFAULT_TASK_OPTIONS.get(k) != v
            }
            # 版式默认值（纸张/方向/页边距/缩放/范围/选哪张表…）变了 ⇒ 队列里「跟随默认」
            # 的表格文件**必须按新版式重导**。旧代码只改配置、缓存 PDF 原样留着，于是
            # 「改了页边距/纸张，打出来还是老版式」，列表里的页数/方向也停在旧值
            # （2026-11-06 用户要求全面检查这类"改了配置但没重渲染"的问题）。
            _stale: dict[str, set] = {}
            _stale_ppt: dict[str, set] = {}
            try:
                if task_options_to_print_options(self._config.task_options()) != layout_before:
                    for _tk, _tab in (self._config.tabs or {}).items():
                        if getattr(_tab, "frozen", False):
                            continue          # 冻结页是已上报订单的账目快照，一律不动
                        for _i, _job in enumerate(getattr(_tab, "jobs", []) or []):
                            if not self._job_is_spreadsheet(_job):
                                continue
                            if dict(getattr(_job, "xlsx_options", {}) or {}):
                                continue      # 自己有版式：跟自己的走，不受全局默认影响
                            _job.cached_pdf = ""
                            _job.page_count = 0
                            _stale.setdefault(_tk, set()).add(_i)
            except Exception:
                logger.debug("表格版式默认值变化后作废旧 PDF 失败", exc_info=True)
            # 演示文稿版式默认值（打印内容/讲义张数/顺序/加框/隐藏页）变了 ⇒ 队列里
            # 「跟随默认」的演示文稿同样必须重导（与表格版式同一条口径）。
            try:
                if task_options_to_ppt_options(self._config.task_options()) != ppt_layout_before:
                    for _tk, _tab in (self._config.tabs or {}).items():
                        if getattr(_tab, "frozen", False):
                            continue
                        for _i, _job in enumerate(getattr(_tab, "jobs", []) or []):
                            if not self._job_is_presentation(_job):
                                continue
                            if dict(getattr(_job, "ppt_options", {}) or {}):
                                continue      # 自己有版式：跟自己的走，不受全局默认影响
                            _job.cached_pdf = ""
                            _job.page_count = 0
                            _stale_ppt.setdefault(_tk, set()).add(_i)
            except Exception:
                logger.debug("演示文稿版式默认值变化后作废旧 PDF 失败", exc_info=True)
            self._save_config()
            # 双面模式也念出来：旧版在这里只念「双面/单面」，用户看不出翻转轴被钉成了什么，
            # 而"横向文件走了长边翻转"正是这个字段的现场问题（2026-12-02）。
            _dm_label = {"long-edge": "长边翻转", "short-edge": "短边翻转"}.get(
                str(vals.get("duplex_mode") or ""), "自动（按页面方向）")
            self._log(f"⚙ 默认任务参数已保存：纸张 {self._config.paper_size}"
                      f"／{'双面' if vals.get('duplex') == 'on' else '单面'}"
                      f"·{_dm_label}"
                      f"／{ORIENTATION_LABELS[_index_of(ORIENTATION_VALUES, vals.get('orientation'))]}"
                      f"／页边距 {vals.get('margin_left_cm')}cm（下一批打印生效）")
            for _tk, _rows in sorted(_stale.items()):
                self._schedule_render_reconvert(_rows, tab_key=_tk)
            for _tk, _rows in sorted(_stale_ppt.items()):
                self._schedule_render_reconvert(_rows, tab_key=_tk)
            return True
        except Exception as e:
            # 槽内异常在 PySide6 6.11 会直接崩进程，必须自己兜住
            logger.exception("保存默认任务参数失败")
            QMessageBox.warning(self, "默认任务参数",
                                f"保存失败：{type(e).__name__}: {e}")
            return False

    def _on_print_scale_options(self):
        """旧入口（菜单已并入「设置」）：打开「设置 → 打印缩放」。"""
        try:
            win = SettingsWindow(self)
            win.open_page("print_scale")
            win.exec()
        except Exception:
            logger.exception("打开打印缩放设置失败")
            QMessageBox.warning(self, "打印缩放", "打开设置窗口失败，详见日志。")

    def _apply_print_scale(self, mode: str, percent: int) -> bool:
        """把「打印缩放」页的值写回配置（原 _on_print_scale_options 的保存体）。

        只管渲染那一路（`pdf_printer.plan_page_raster` 的缩放因子）：Word/PDF/图片
        最终都转成 PDF 再光栅化，所以都吃这一项；表格由 Excel 版式自己缩放，不叠加。
        值存在 `PrinterConfig.scale_mode/scale_percent`，随 print_config.json 落盘，
        **下一批打印生效**（已经在打的那一批不会中途换缩放）。
        """
        try:
            self._config.scale_mode = mode
            self._config.scale_percent = int(percent)
            self._save_config()
            self._sync_scale_edit()   # 右侧面板那一行跟着变（两个入口一份配置）
            self._log(f"🔍 打印缩放已设为：{describe_scale(mode, percent)}（下一批打印生效）")
            return True
        except Exception as e:
            # 槽内异常在 PySide6 6.11 会直接崩进程，必须自己兜住
            logger.exception("保存打印缩放失败")
            QMessageBox.warning(self, "打印缩放",
                                f"保存失败：{type(e).__name__}: {e}")
            return False

    def _on_blank_split_options(self):
        """旧入口（菜单已并入「设置」）：打开「设置 → 空白页率拆单」。"""
        try:
            win = SettingsWindow(self)
            win.open_page("blank_split")
            win.exec()
        except Exception:
            logger.exception("打开空白页率拆单设置失败")
            QMessageBox.warning(self, "空白页率拆单", "打开设置窗口失败，详见日志。")

    def _apply_blank_split(self, ask: bool, th_manual: float, th_auto: float) -> bool:
        """把「空白页率拆单」页的三个值写回配置（原 _on_blank_split_options 的保存体）。

        只管**判定与问法**：一单里「整份单面」和「双面」文件混排时，单面文件各占一张纸、
        背面全空；空白页率达到这里的阈值就拆成「先打单面组 → 操作员取走 → 再打双面组」。
        真数纸的是 blank_split.py（与打印同一套页序），这里只存两个阈值 + 一个询问开关。
        值随 print_config.json 落盘，**下一批打印生效**。
        """
        auto_pairs = bool(getattr(self._printer_profile(), "auto_duplex", False))
        try:
            self._config.blank_split_ask = bool(ask)
            self._config.blank_split_threshold_manual = float(th_manual)
            self._config.blank_split_threshold_auto = float(th_auto)
            self._save_config()
            now = self._config.blank_split_threshold(auto_pairs)
            self._log(
                "🔲 空白页率拆单已设为：人工翻纸 ≥%.0f%% / 自动双面 ≥%.0f%%，%s（下一批打印生效）"
                % (self._config.blank_split_threshold_manual * 100,
                   self._config.blank_split_threshold_auto * 100,
                   "达到阈值先询问" if self._config.blank_split_ask else "达到阈值直接拆"))
            logger.debug("空白页率拆单：当前机型阈值 %.2f", now)
            return True
        except Exception as e:
            # 槽内异常在 PySide6 6.11 会直接崩进程，必须自己兜住
            logger.exception("保存空白页率拆单设置失败")
            QMessageBox.warning(self, "空白页率拆单",
                                f"保存失败：{type(e).__name__}: {e}")
            return False

    def _apply_big_job_guard(self, chunk_sides: int, threshold: int,
                             pause_ms: int, gate: bool) -> bool:
        """把「大作业保护」页的值写回配置（2026-12-08 现场）。

        `chunk_sides=0` = 关闭分块（恢复「整单一个作业」）。两个值都夹到合法范围：
        块大小 0~400、起分阈值 0~100000、停顿 0~5000ms。值随 print_config.json 落盘，
        **下一批打印生效**（已经在打的那一批不会中途改块大小）。
        口径（双面偶数切、手动双面/攒批/虚拟打印机不分块）全在 pdf_printer 那一层，
        这里只存四个数字 + 一个开关。
        """
        try:
            self._config.big_job_chunk_sides = max(0, min(400, int(chunk_sides)))
            self._config.big_job_chunk_threshold = max(0, min(100000, int(threshold)))
            self._config.big_job_chunk_pause_ms = max(0, min(5000, int(pause_ms)))
            self._config.printer_health_gate = bool(gate)
            self._save_config()
            _cs, _th, _pm, _gate = self._config.big_job_guard()
            if _cs <= 0:
                self._log("🧱 大作业保护：已关闭分块（整单一个打印作业）；"
                          + ("提交前查打印机状态" if _gate else "不查打印机状态")
                          + "（下一批打印生效）")
            else:
                self._log(f"🧱 大作业保护：超过 {_th} 面按每块 {_cs} 面提交、块间停顿 {_pm}ms；"
                          + ("提交前查打印机状态" if _gate else "不查打印机状态")
                          + "（下一批打印生效）")
            return True
        except Exception as e:
            # 槽内异常在 PySide6 6.11 会直接崩进程，必须自己兜住
            logger.exception("保存大作业保护设置失败")
            QMessageBox.warning(self, "大作业保护",
                                f"保存失败：{type(e).__name__}: {e}")
            return False

    def _on_printer_duplex_capability(self):
        """旧入口（菜单已并入「设置」）：打开「设置 → 打印机双面能力」。

        人工结论（capability_source="manual"）**优先于自动探测且不被探测覆盖** ——
        这正是老机型（驱动虚报支持）唯一可靠的判据来源。
        """
        queue = (self._config.printer_name or "").strip()
        if not queue:
            QMessageBox.information(self, "打印机双面能力",
                                    "请先在顶栏选择一台打印机，再设置它的双面能力。")
            return
        try:
            win = SettingsWindow(self)
            win.open_page("duplex")
            win.exec()
        except Exception:
            logger.exception("打开打印机双面能力设置失败")
            QMessageBox.warning(self, "打印机双面能力", "打开设置窗口失败，详见日志。")

    def _apply_duplex_capability(self, queue: str, values: dict, push: bool = True) -> bool:
        """把对话框结果写进该队列档案并落盘（读写都在 printer_config 层，GUI 不另开口子）。

        `push=True`（默认）时顺手把这次人工结论上报云端（`/api/printer/capability`），
        这样别的设备/重装后的本机不用再盖一遍章 —— 见 `capability_sync.py` 顶部说明。
        云端回填本机档案时传 `push=False`（避免"本地写 → 上报 → 云端写 → 再下发"的回声）。
        """
        try:
            self._config.update_profile(queue, **values)
        except Exception as e:
            self._log(f"⚠ 打印能力档案写入失败：{type(e).__name__}: {e}")
            QMessageBox.warning(self, "打印机双面能力", f"档案写入失败：{e}")
            return False
        self._save_config()
        # 能力变了 ⇒ 攒批入口显隐、「双面（手动翻纸）」文案、无人值守挂起判据都要立刻跟变
        self._duplex_warned = ""
        try:
            self._set_stack_checkbox(self._stack_mode_on())
            self._sync_stack_button()
            self._update_duplex_label()
        except Exception as e:
            logger.debug(f"能力变更后的 UI 刷新失败（忽略）: {e}")
        try:
            self._log(f"🖨 打印机双面能力已更新：{queue} → {self._config.get_profile(queue).summary()}")
        except Exception:
            logger.debug("打印双面能力日志输出失败（忽略）", exc_info=True)
        if push:
            self._report_printer_capabilities_to_cloud()
        return True

    # ── 双面能力：云端记录 ⇄ 本地配置（2026-12-08 现场：1020 被驱动虚报成"支持自动双面"）──

    def _printer_capability_identity(self, queue: str) -> tuple:
        """队列 → (驱动名, 端口名)（给云端存描述；取不到就空串，绝不影响同步）。"""
        try:
            return pdf_printer.printer_identity(queue)
        except Exception:
            return ("", "")

    def _report_printer_capabilities_to_cloud(self) -> None:
        """把本机在役打印队列的双面能力上报云端（后台线程，主线程绝不阻塞在 HTTP 上）。"""
        client = getattr(self, "_cloud_client", None)
        if client is None or not getattr(self, "_cloud_connected", False):
            return
        try:
            items = capability_sync.build_report(
                self._config.printer_profiles or {},
                current_queue=(self._config.printer_name or ""),
                identity=self._printer_capability_identity,
            )
        except Exception:
            logger.debug("组装双面能力上报失败（忽略）", exc_info=True)
            return
        if not items:
            return
        threading.Thread(target=self._report_caps_worker, args=(client, items),
                         daemon=True, name="printer-caps-report").start()

    def _report_caps_worker(self, client, items) -> None:
        try:
            ok, data = client.report_printer_capabilities(items)
            if ok:
                logger.info(f"☁ 已上报 {len(items)} 个打印队列的双面能力")
            else:
                logger.debug(f"双面能力上报未成功（忽略）: {str((data or {}).get('message', ''))[:120]}")
        except Exception:
            logger.debug("双面能力上报线程失败（忽略）", exc_info=True)

    def _apply_cloud_capabilities(self, state: dict) -> int:
        """（主线程）把云端已盖章的双面能力回填到本机 `printer_profiles.json`。

        只采纳 `source="manual"` 的结论、只改能力四件套（见 capability_sync.plan_updates）；
        本机更新的章不会被云端旧章翻案。没有任何需要改的条目时连落盘都不做。
        """
        caps = (state or {}).get("capabilities")
        if not isinstance(caps, dict) or not caps:
            return 0
        sig = capability_sync.caps_signature(caps)
        if sig == getattr(self, "_cloud_caps_sig", None):
            return 0
        try:
            updates = capability_sync.plan_updates(caps, self._config.printer_profiles or {})
        except Exception:
            logger.debug("云端能力解析失败（忽略）", exc_info=True)
            return 0
        self._cloud_caps_sig = sig
        if not updates:
            return 0
        applied = []
        for u in updates:
            try:
                self._config.update_profile(u["queue"], **u["values"])
                applied.append(u["queue"])
            except Exception:
                logger.debug(f"云端能力回填失败（{u.get('queue')}）", exc_info=True)
        if not applied:
            return 0
        self._save_config()
        self._duplex_warned = ""
        try:
            self._set_stack_checkbox(self._stack_mode_on())
            self._sync_stack_button()
            self._update_duplex_label()
        except Exception:
            logger.debug("云端能力回填后的 UI 刷新失败（忽略）", exc_info=True)
        for queue in applied:
            try:
                self._log(f"☁ 云端双面能力已写入本机：{queue} → "
                          f"{self._config.get_profile(queue).summary()}")
            except Exception:
                pass
        return len(applied)

    def _manual_flip_required_for(self, jobs) -> bool:
        """这批任务是否"必须人工翻纸"：本机不支持自动双面 **且** 含双面文件。

        用于拦住无人值守路径（无障碍自动打印 / 预约到点）——那种场景没人翻纸，
        自动开打只会打出半成品（只印了第 1 趟）或静默单面。"""
        prof = self._printer_profile()
        if not (prof.auto_duplex is False and prof.manual_duplex):
            return False
        return any((getattr(j, "duplex", "off") or "off") == "on" for j in jobs)

    def _hold_for_manual_duplex(self, jobs, tab_key: str, reason: str) -> bool:
        """无人值守路径（**目前只剩「预约到点」**）遇到"需人工翻纸"的订单 → 挂起。

        返回 True = 已挂起（调用方必须直接 return，不要再去启动打印）。
        为什么不静默改单面：顾客按双面付了钱，改单面是少收费 + 多费纸；
        为什么不入重试队列：重试也没有人翻纸，只会每 10s 空转。改为在标签页亮 ⏸ 标记，
        订单保持未打印（不回报失败），等人工点「开始打印」。

        ⚠ **无障碍打印已不走这里**（2026-10-20 用户要求）：顾客勾了无障碍就是要「直接开始」，
        所以 `_process_auto_print_order` 会直接 accept + 打第 1 趟，翻纸窗照旧弹出等第 2 趟确认。
        别把这条再塞回无障碍路径。"""
        if not self._manual_flip_required_for(jobs):
            return False
        tab = self._config.tabs.get(tab_key)
        if tab is not None:
            tab.manual_duplex_pending = True
            self._save_config()
        self._log(f"⏸ {reason}：含双面文件，而当前打印机「{self._config.printer_name}」"
                  f"不支持自动双面（需人工翻纸）—— 本机已挂起（不回报失败），"
                  f"请人工点「开始打印」（第 1 趟打完后会弹窗提示翻纸）")
        self._refresh_tab_display()
        return True

    # ── 手动双面常驻翻纸窗（对齐 HP 官方：打印一开始就在，不是打完才弹）──

    def _ensure_duplex_dialog(self) -> ManualDuplexDialog:
        dlg = getattr(self, "_duplex_dialog", None)
        if dlg is None:
            # 不传 parent：本窗必须是独立顶层窗（见 _make_resident_tool_window）
            dlg = ManualDuplexDialog()
            dlg.continue_requested.connect(self._on_duplex_continue)
            dlg.skip_requested.connect(self._on_duplex_skip)
            # 纯时间放行（2026-11-09）：闸门到点时若窗口被关了/最小化了，这里把它重新立起来
            dlg.flip_gate_opened.connect(lambda: self._show_duplex_dialog(dlg))
            # 确认态（上一个任务第 2 趟可能还在出纸）：操作员按「✔ 确定上一个任务已完成」
            dlg.prev_pass2_confirmed.connect(self._on_prev2_confirmed)
            self._duplex_dialog = dlg
            # 翻纸窗是置顶常驻窗：它盖着的 QMessageBox 会**永久空白**（见 _MsgBoxAboveFlipWindow
            # 顶部现场记录）。装一个应用级事件过滤器，翻纸窗可见时给消息框补置顶。
            if getattr(self, "_msgbox_topmost_guard", None) is None:
                _app = QApplication.instance()
                if _app is not None:
                    _guard = _MsgBoxAboveFlipWindow(self)
                    _app.installEventFilter(_guard)
                    self._msgbox_topmost_guard = _guard
        return dlg

    def _show_duplex_dialog(self, dlg: ManualDuplexDialog):
        """把常驻窗立到最前：置顶 + 抢焦点 + 任务栏闪烁（否则操作员注意不到打印机在等着）。"""
        try:
            if dlg.isMinimized():
                dlg.showNormal()
            else:
                dlg.show()
            self._place_resident_window(dlg)
            _fit_resident_window_on_screen(dlg)      # 已被拖到够不着的位置 ⇒ 下次显示拉回来
            dlg.raise_()
            dlg.activateWindow()
            QApplication.alert(self, 0)          # 任务栏闪烁，叫回操作员
        except Exception:
            pass

    # ── 脱离主窗口后的三件配套事（见 _make_resident_tool_window）──

    def _place_resident_window(self, dlg):
        """常驻窗第一次显示时摆到主窗口正中（只摆一次，之后尊重操作员拖到的位置）。

        脱离 owner 后系统不再按父窗口帮我们摆位，不摆的话它会落在屏幕左上角/系统默认位置，
        看起来像「程序乱弹窗」。主窗口收在托盘里（不可见）时不动它 —— 没有可参照的中心，
        硬摆反而会把它抖到别的屏幕上。

        ⚠ 摆完必须夹进屏幕（_fit_resident_window_on_screen）：主窗口靠上/比屏幕还高时，
        中心减半个窗高算出来的 y 是负数，标题栏会被推到屏幕外 —— 窗口看着像无边框，而且
        拖不动（原生窗口只有标题栏能拖）。2026-11-24 现场就是这么来的。
        """
        if getattr(dlg, "_hn_placed", False):
            return
        try:
            if not self.isVisible():
                return
            owner_geo = self.frameGeometry()
            fg = dlg.frameGeometry()
            dlg.move(owner_geo.center().x() - fg.width() // 2,
                     owner_geo.center().y() - fg.height() // 2)
            _fit_resident_window_on_screen(dlg)
            dlg._hn_placed = True
        except Exception:
            pass

    def _raise_resident_windows(self):
        """主窗口被激活时，把常驻窗抬到主窗口之上（只 raise，不抢焦点）。

        原来是 Windows 的 owner 规则帮我们维持这个层次；脱离之后没人管，主界面一激活就会盖住
        攒批列表，而它们又是工具窗（没有任务栏按钮），操作员再也点不回来。翻纸窗本身置顶、
        不受影响；攒批列表靠这里维持「主界面看得见，它也看得见」。
        """
        for attr in ("_duplex_dialog", "_stack_queue_dialog"):
            dlg = getattr(self, attr, None)
            if dlg is None:
                continue
            try:
                if dlg.isVisible():
                    dlg.raise_()
            except (RuntimeError, AttributeError):
                pass

    def _close_resident_windows(self):
        """真退出前收掉两个常驻窗（hide + deleteLater，不走 close()）。

        为什么不 close()：ManualDuplexDialog.closeEvent 把「关窗」解释成跳过本任务
        （_mode ∈ pass1/flip/flip_gate ⇒ 记跳过），退出时绝不能因为收窗口就把一整批纸判成
        跳过/失败；只 hide 就已经能让「最后一个窗口关闭」成立，剩下交给进程退出。
        为什么必须收：它们已经不是主窗口的子对象，主窗口关掉不会带走它们 —— 托盘不可用时
        setQuitOnLastWindowClosed 没被置 False，留一个可见窗口在那儿事件循环就不退（进程僵着）。

        ⚠ 收完必须把引用清成 None（2026-12-01 现场）：closeEvent 先收窗、后问
        「攒批 / 打印中 / 未打印标签页」，三条取消路径都从 `event.ignore()` 直接 return，
        进程继续活着。属性里若留着已 deleteLater 的壳子，`_ensure_*` 的「None 才新建」
        就永远返回那个死对象 —— 2 秒心跳的 `_sync_stack_list_visible` 每轮抛
        `RuntimeError: libshiboken: Internal C++ object (StackQueueDialog) already deleted`
        （12-01 22:14~22:18 写了 137 条），翻纸窗也再也立不起来（现场 HN20261201-0049
        第 1 趟打完 1 张纸，操作员拿不到「继续打第 2 趟」）。清空后 `_ensure_*` 才能重建。
        """
        for attr in ("_duplex_dialog", "_stack_queue_dialog"):
            dlg = getattr(self, attr, None)
            setattr(self, attr, None)      # 死引用一律就地清掉，见上
            if dlg is None:
                continue
            try:
                dlg.hide()
                dlg.deleteLater()
            except (RuntimeError, AttributeError):
                pass

    def _restore_after_cancelled_exit(self):
        """退出被取消（`event.ignore()` 之后）：把 closeEvent 早期拆掉的东西装回去。

        为什么需要（2026-12-01 现场）：closeEvent 先收常驻窗、停外部打印监视与智能
        助手接口，然后才问「攒批 / 打印中进行 / 未打印标签页」；操作员在问答里选「否（先
        打完）/ 取消（继续打印）/ 去到这个标签页」时从 `event.ignore()` 直接 return，进程
        照旧跑 —— 于是
          · 外部打印监视与助手接口（127.0.0.1:10056）此后再也不会自己起来：外部作业全漏账，
            智能助手控制口整段消失；
          · 两个常驻窗已被 hide + deleteLater，攒批列表不出现，翻纸窗不出现 = 第 2 趟没人
            能确认（纸会一直躺在出纸槽里，等 10 分钟闸门）。
        这里按各自开关恢复：监视看 `external_watch_enabled`，助手接口看
        `agent_api.is_enabled()`；两个常驻窗不预建（建了会当场弹出来），交给
        `_ensure_*` 按需重建（`_close_resident_windows` 已把死引用清空）。
        """
        try:
            self._restore_external_watch()
        except Exception as e:
            logger.warning(f"取消退出后恢复外部打印监视失败: {e}")
        try:
            self._start_agent_api(announce=False)
        except Exception as e:
            logger.warning(f"取消退出后恢复智能助手接口失败: {e}")
        self._log("↩ 已取消退出：外部打印监视 / 智能助手接口已恢复，常驻提示窗按需重新出现")

    def _on_duplex_plan(self, sheets: int, estimate_sec: float):
        """批次开始播报「第 1 趟几张纸 / 预计多久」——常驻窗据此计时并按超时变色。"""
        self._duplex_plan_info = (int(sheets or 0), float(estimate_sec or 0.0))

    def _on_duplex_order(self, text: str):
        """本批正在打印的订单号（2026-12-02 用户要求）→ 翻纸窗顶部那一行。

        窗口是常驻复用的，所以号码跟着批次走：先存下来（窗口可能还没建，等
        announce/announce_waiting 建窗时再补上去），已有窗口就当场刷新。
        空串（取号失败 / 旧批次）⇒ 那一行藏掉，不留「订单号：」空壳。
        """
        self._duplex_order_text = str(text or "").strip()
        dlg = getattr(self, "_duplex_dialog", None)
        if dlg is None:
            return
        try:
            dlg.set_order_number(self._duplex_order_text)
        except (AttributeError, RuntimeError):
            # 测试桩/旧对象没有这个方法：号码已经存下，建窗时照样会补上，不必打断批次
            pass

    def _on_duplex_waiting(self, text: str):
        """上一个任务的纸还在出 → 常驻窗先立起来，但**不计时**（等队列排空才从 0 起跑）。

        为什么要单独一态：计时起点若早于真正开始送纸的时刻，操作员看到的就是
        「已用 02:07 / 预计 00:42（超出 85 秒）」而实际只有 6 张纸 —— 数据是假的，
        预警颜色也跟着假。攒批第 1 趟不走这个窗（`_print_stack_pass1` 不发本信号）。"""
        dlg = self._ensure_duplex_dialog()
        sheets, est = getattr(self, "_duplex_plan_info", (0, 0.0))
        try:
            prof = self._printer_profile()
            dlg.announce_waiting(text, sheets=sheets, estimate_sec=est,
                                 gate_ratio=prof.gate_ratio, gate_extra=prof.flip_ready_sec)
            dlg.set_speed_hint(prof.speed_summary())
        except Exception:
            dlg.announce_waiting(text, sheets=sheets, estimate_sec=est)
        try:
            # 窗口可能是刚建出来的（duplex_order 先到、当时还没有窗口）⇒ 这里补一次号码
            dlg.set_order_number(getattr(self, "_duplex_order_text", ""))
        except (AttributeError, RuntimeError):
            pass
        self._show_duplex_dialog(dlg)

    def _on_duplex_announce(self, text: str):
        """批次真的开打（上一批次已结束/队列已排空）→ 常驻窗切「正在打印第 1 趟」，计时从 0 起。"""
        dlg = self._ensure_duplex_dialog()
        sheets, est = getattr(self, "_duplex_plan_info", (0, 0.0))
        try:
            prof = self._printer_profile()
            dlg.announce(text, sheets=sheets, estimate_sec=est,
                         gate_ratio=prof.gate_ratio, gate_extra=prof.flip_ready_sec)
            dlg.set_speed_hint(prof.speed_summary())
        except Exception:
            dlg.announce(text, sheets=sheets, estimate_sec=est)
        try:
            # 新批次的订单号（duplex_order 先到；窗口可能是这次才建出来的）
            dlg.set_order_number(getattr(self, "_duplex_order_text", ""))
        except (AttributeError, RuntimeError):
            pass
        self._show_duplex_dialog(dlg)

    def _on_duplex_speed_sample(self, sheets: int, seconds: float):
        """第 1 趟**实测**（程序侧权威值，与操作员按不按按钮无关）→ 两用：

        ① 常驻窗按它标注「打印实测」（**不冻结计时**：第 1 趟何时结束由操作员点「继续」决定）；
        ② 写进本机打印队列档案自动学习（真实作业就是最好的样本，零额外用纸；
           异常样本由 add_speed_sample 内部丢弃）。

        ⚠ 这笔"实测"可能是**打印机提前回报的假数据**（主机型打印机只回报"数据送进端口"，
        不回报"纸打完"）：早于翻纸闸门（预估 × 放行比例 + 翻页准备时间；算出 <1 秒则不设闸门）的一律不采信 ——
        既不冻结计时（真实用时还在走，见 ManualDuplexDialog.is_early_signal），也不写进
        速度样本（写进去会把预估带塌到几秒，连带闸门自己一起失效：2026-10-18~19 现场）。"""
        dlg = getattr(self, "_duplex_dialog", None)
        try:
            early = bool(dlg is not None and dlg.is_early_signal(seconds))
        except Exception:
            early = False
        if early:
            self._log(f"  ⚠ 第 1 趟回报 {float(seconds):.1f}s（{int(sheets)} 张）早于预估闸门"
                      f"（预估 {format_duration(dlg._pass1_est)}）—— 打印机只回报「开始打印」，"
                      f"这笔实测不可信：不冻结计时、不写速度样本")
            return
        # ① 只把这一笔记进窗口做**并列显示**，**不冻结计时**（2026-11-13 用户现场：
        #    还没点「继续」，计时却停在 01:58 —— 那是这笔打印实测，不是第 1 趟结束）。
        #    第 1 趟何时结束只由操作员点击决定；他搬纸那段时间也算进去（见 note_pass1_measured）。
        try:
            if dlg is not None:
                dlg.note_pass1_measured(seconds)
        except Exception:
            pass
        # ② 学习（与第 2 趟实测共用同一套写入，见 _record_speed_sample）
        self._record_speed_sample(sheets, seconds)

    def _record_speed_sample(self, sheets: int, seconds: float, label: str = "") -> bool:
        """把一笔实测耗时写进本机打印队列档案（第 1 趟 / 第 2 趟共用同一条口径）。

        label 只进日志（例如「（第 2 趟）」）。`add_speed_sample` 内部的物理下限会丢掉
        不可能的样本；成功才落盘并重算 a/b（日志格式与历史保持一致，验收按它断言）。
        """
        try:
            prof = self._printer_profile()
            if not prof.add_speed_sample(sheets, seconds):
                self._log(f"  ⚠ 速度样本被丢弃（物理上不可能：{int(sheets)} 张 "
                          f"{float(seconds):.1f}s{label}；打印机提前回报时就是这样）")
                return False
            self._config.update_profile(self._config.printer_name,
                                        speed_samples=prof.speed_samples)
            self._save_config()
            a, b = prof.speed_fit()
            self._log(f"  📈 已记入速度样本（第 {len(prof.speed_samples)} 条{label}）："
                      f"启动 ≈{a:.0f}s + 每张 ≈{b:.1f}s")
            return True
        except Exception as e:
            self._log(f"⚠ 速度样本写入失败（不影响打印）：{type(e).__name__}: {e}")
            return False

    def _on_duplex_pass2_watch(self, text: str, sheets: int, estimate_sec: float,
                               elapsed_sec: float):
        """上一批的**第 2 趟**可能还在出纸 → 常驻窗切「确认态」，问操作员一句（2026-11-12）。

        与 `_on_duplex_announce` 的区别：这里**不能**走 `announce()` —— 那会把计时从 0
        起跑、显示成"本批第 1 趟"，正是当年"计时起点早于送纸"的老 bug。这里走
        `announce_prev_pass2()`：显示的是上一批第 2 趟的已用/预计，按钮叫
        「✔ 确定上一个任务已完成」。

        放行比例（2026-11-23）：`prof.gate_ratio` 必须传下去 —— 确认按钮不到
        「上一批第 2 趟预估 × 比例」是禁用态（防误触），这里的接线就是那条比例的来源
        （与 `_on_duplex_announce` / `_on_duplex_waiting` 同一个档案字段）。
        """
        dlg = self._ensure_duplex_dialog()
        try:
            prof = self._printer_profile()
            dlg.announce_prev_pass2(text, sheets=int(sheets or 0),
                                    estimate_sec=float(estimate_sec or 0.0),
                                    elapsed_sec=float(elapsed_sec or 0.0),
                                    gate_ratio=prof.gate_ratio)
            dlg.set_speed_hint(prof.speed_summary())
        except Exception:
            dlg.announce_prev_pass2(text, sheets=int(sheets or 0),
                                    estimate_sec=float(estimate_sec or 0.0),
                                    elapsed_sec=float(elapsed_sec or 0.0))
        self._show_duplex_dialog(dlg)

    def _on_prev2_confirmed(self):
        """操作员按「✔ 确定上一个任务已完成」= 认定上一批第 2 趟的纸出齐了。

        计时器挂在 MainWindow 上（跨 worker 存活），所以这一步就是 `Pass2Watch.confirm()`：
        worker 的闸门看到事件后往下走，并**自己取走**这笔实测（发 duplex_pass2_sample）。
        这里只补一句日志，不动档案（避免两处各写一次样本）。
        """
        w = getattr(self, "_pass2_watch", None)
        sec = 0.0
        try:
            if w is not None:
                sec = float(w.confirm() or 0.0)
        except Exception:
            sec = 0.0
        self._log(f"  ✔ 已确认上一个任务的第 2 趟打完了（第 2 趟已用 "
                  f"{format_duration(sec)}）→ 本批第 1 趟马上开始")

    def _on_duplex_pass2_sample(self, sheets: int, seconds: float):
        """上一批第 2 趟的实测（**只有操作员亲手确认过才发**）→ 写进同一份速度档案。

        ⚠ 这里绝不能调 `dlg` 的冻结计时：那是**新批次**的窗口，它自己的第 1 趟
        计时刚要起跑，被冻在 0 会让操作员看到"已用 00:00"。第 2 趟的实测只影响学习。
        """
        self._log(f"  📏 上一批第 2 趟实测：{int(sheets)} 张 {float(seconds):.1f}s"
                  "（操作员确认出纸已齐）")
        self._record_speed_sample(sheets, seconds, label="（第 2 趟）")

    def _speed_settings_block_reason(self) -> str:
        """打开「打印速度」窗 / 开始测速前的统一闸门（返回 "" = 可以）。

        两件事必须拦：① 打印机正忙（正在打）；② 出纸槽里还有没打第 2 趟的攒批纸叠 ——
        测速要打 11 张纸，插进那一叠会让整叠第 2 趟的逆序配对整体错位（铁律①）。
        """
        if self._worker is not None and self._worker.isRunning():
            return "打印机正忙"
        if self._stack_open_for_business():
            return "攒批未完成"
        return ""

    def _on_calibrate_speed(self):
        """旧入口（菜单已并入「设置」）：打开「设置 → 打印速度」。

        方法名保持不变：`other/tests/verify_stack_gate_exclusive.py` ④ 直接调它验
        「出纸槽里有未完成的手动双面纸叠时必须被拒」—— 那道闸门放在**打开窗口之前**
        （与旧行为一致：旧版连窗口都不给开，因为整窗都是测速/放行的参数）。
        自动双面机型不拦：那一页是只读说明，进得去也改不了东西。
        """
        try:
            if self._printer_profile().auto_duplex is not True:
                reason = self._speed_settings_block_reason()
                if reason == "打印机正忙":
                    QMessageBox.information(self, "打印机正忙",
                                            "当前有打印任务在进行，请等它结束后再调整速度设置。")
                    return
                if reason == "攒批未完成":
                    # 🔴-3 旁路之三：测速会打出 11 张纸，插进未完成的攒批纸叠会让整叠乱序。
                    # 窗口里的「打印测速」按钮走同一道闸门（`_start_speed_calibration`）。
                    QMessageBox.information(
                        self, "攒批未完成",
                        "出纸槽里还有未完成的手动双面纸叠（第 2 趟还没打）。" + chr(10) + chr(10) +
                        "测速会打出 11 张纸，插进这一叠会让整叠的逆序配对报废。" + chr(10) +
                        "请先处理完纸叠（打完第 2 趟 / 放弃整叠）再测速。")
                    self._log("🕐 测速被拒：出纸槽里有未完成的手动双面纸叠")
                    return
            win = SettingsWindow(self)
            win.open_page("print_speed")
            win.exec()
        except Exception:
            logger.exception("打开打印速度设置失败")
            QMessageBox.warning(self, "打印速度", "打开设置窗口失败，详见日志。")

    def _apply_next_order_gate(self, enabled: bool) -> bool:
        """只写「下一单出纸闸门」开关（自动双面机型上设置页的速度段是只读的）。"""
        try:
            self._config.update_profile(self._config.printer_name,
                                        next_order_gate=bool(enabled))
            self._save_config()
        except Exception as e:
            logger.exception("保存下一单出纸闸门失败")
            QMessageBox.warning(self, "下一单出纸闸门",
                                f"保存失败：{type(e).__name__}: {e}")
            return False
        try:
            prof = self._printer_profile()
            self._log(f"🖨 下一单出纸闸门：{'开' if enabled else '关'}"
                      + ("（自动双面机型强制生效，开关只影响存档显示）"
                         if prof.auto_duplex is True else ""))
        except Exception:
            logger.debug("闸门日志输出失败（忽略）", exc_info=True)
        return True

    def _apply_print_speed(self, vals: dict) -> bool:
        """把「打印速度」页的值写进当前队列档案（原 _on_calibrate_speed 的保存体）。"""
        try:
            self._config.update_profile(self._config.printer_name, **vals)
            self._save_config()
        except Exception as e:
            logger.exception("保存打印速度设置失败")
            QMessageBox.warning(self, "打印速度",
                                f"保存失败：{type(e).__name__}: {e}")
            return False
        try:
            a, b = self._printer_profile().speed_fit()
            ratio = int(round(vals["gate_ratio"] * 100))
            extra = vals["flip_ready_sec"]
            self._log(f"🕐 打印速度设置已保存：启动 {vals['speed_manual_a']:.0f}s"
                      f"（{'手动' if vals['speed_manual_a'] else '自动'}）+ 每张 "
                      f"{vals['speed_manual_b']:.1f}s"
                      f"（{'手动' if vals['speed_manual_b'] else '自动'}）"
                      f" → 当前模型 启动 ≈{a:.0f}s + 每张 ≈{b:.1f}s；"
                      f"翻纸放行 = 预估 {ratio}%"
                      + (f" + {extra:.0f}s" if extra else "")
                      + "（下一批打印生效）")
        except Exception:
            logger.debug("打印速度日志输出失败（忽略）", exc_info=True)
        return True

    def _start_speed_calibration(self):
        """「打印速度」窗里的「▶ 打印测速」：打 1 张 + 10 张空白页自动计时，写进本机档案。

        预估平时靠"每次真实打印自动采样"越用越准，但刚装好时没有样本；两点标定把这件事提前
        （11 张纸、单面、不需要人翻纸，远程也能做）。"""
        prof = self._printer_profile()
        if prof.auto_duplex is True:
            # 自动双面机型上「第 1 趟耗时」没有消费者：这 11 张纸测出来的模型永远不会被用到。
            QMessageBox.information(
                self, "不需要测速",
                "本机已确认「支持自动双面」：双面由驱动一次成型，没有「第 1 趟」、"
                "也没有人工翻纸 ——" + chr(10) +
                "这套预估对本机没有用处，不用打这 11 张纸。")
            return
        reason = self._speed_settings_block_reason()
        if reason == "打印机正忙":
            QMessageBox.information(self, "现在不能测速", "打印机正忙，等它结束后再测速。")
            return
        if reason == "攒批未完成":
            QMessageBox.information(
                self, "现在不能测速",
                "出纸槽里还有未完成的手动双面纸叠（第 2 趟还没打）——" + chr(10) +
                "测速会打出 11 张纸，插进这一叠会让整叠的逆序配对报废。" + chr(10) +
                "请先处理完纸叠再测速。")
            return
        cur = getattr(self, "_speed_cal_worker", None)
        if cur is not None and cur.isRunning():
            QMessageBox.information(self, "测速进行中", "上一次测速还没结束，请稍候。")
            return
        queue = self._config.printer_name or "(系统默认打印机)"
        reply = QMessageBox.question(
            self, "打印测速",
            f"将对「{queue}」打印 <b>1 张 + 10 张空白页</b>（单面，共 11 张纸；"
            f"空白页不费碳粉，也不需要翻纸）。" + chr(10) + chr(10) +
            f"用来测出「启动开销 + 每张纸耗时」，之后翻纸窗就能显示第 1 趟的预计耗时。" + chr(10) +
            f"请确认纸盒有纸，然后点「开始」。",
            QMessageBox.Ok | QMessageBox.Cancel, QMessageBox.Cancel)
        if reply != QMessageBox.Ok:
            return
        w = SpeedCalibrationWorker(self._config.printer_name)
        w.log.connect(self._log)
        w.done.connect(self._on_speed_calibration_done)
        self._speed_cal_worker = w
        self._log(f"🕐 开始测速：{queue} —— 打 1 张 + 10 张空白页（单面）")
        w.start()

    def _on_speed_calibration_done(self, ok: bool, msg: str, samples: list):
        try:
            if ok and samples:
                prof = self._printer_profile()
                recorded = 0
                for item in samples:
                    try:
                        if prof.add_speed_sample(int(item[0]), float(item[1])):
                            recorded += 1
                    except (TypeError, ValueError, IndexError):
                        continue
                if recorded == 0:
                    # 别谎报成功：这台机器只回报"开始打印"，测出来的秒数小于物理下限，
                    # 一条也进不了档案（否则「已写进档案」是假话，用户以为标定过了）。
                    self._log(f"⚠ 测速数值被判为不可信（{msg}）—— 打印机的出纸回报早于实机"
                              f"出纸，未写入档案，仍用默认/既有模型")
                    QMessageBox.warning(
                        self, "测速结果不可信",
                        f"{msg}\n\n但这台打印机只回报「开始打印」就返回（主机型打印机"
                        f"不回报「纸打完」），量出来的秒数低于物理下限，一条都没写进档案。\n\n"
                        f"第 1 趟预估继续用默认/既有模型（翻纸按钮按它等到点才放行），没有副作用。")
                    return
                self._config.update_profile(self._config.printer_name,
                                            speed_samples=prof.speed_samples)
                self._save_config()
                a, b = prof.speed_fit()
                self._log(f"🕐 测速完成：启动 ≈{a:.0f}s + 每张 ≈{b:.1f}s（{prof.speed_summary()}）")
                QMessageBox.information(
                    self, "测速完成",
                    f"{msg}\n\n得到：启动 ≈{a:.0f} 秒 + 每张 ≈{b:.1f} 秒\n"
                    f"已写进「{self._config.printer_name}」的档案，翻纸窗按它预估第 1 趟耗时。")
            else:
                self._log(f"⚠ 测速失败：{msg}")
                QMessageBox.warning(self, "测速失败", msg or "未取得有效数据，请重试。")
        finally:
            self._speed_cal_worker = None

    def _on_duplex_finished(self, text: str):
        dlg = getattr(self, "_duplex_dialog", None)
        if dlg is not None:
            dlg.finish(text)

    def _on_duplex_gate_passed(self):
        """上一批第 2 趟的闸门放行、本批又不会走手动双面批次（单面直打 / 攒批）。

        2026-11-22 现场：闸门现在在**所有**路径之前（见 `PrintWorker.run`），但只有手动
        双面/攒批批次会发 `duplex_announce` 接管常驻窗。单面单确认完之后没人接手，窗口就
        一直停在「✔ 已确认，正在开始…」盖在屏幕上 —— 操作员以为程序卡住了。这里把它收掉。
        """
        dlg = getattr(self, "_duplex_dialog", None)
        if dlg is not None:
            dlg.finish_prev2()

    def _on_flip_required(self, text: str, timeout_sec: int):
        """Worker 打完第 1 趟 → 常驻窗切到"可翻纸"（启用按钮 + 倒计时）。"""
        dlg = self._ensure_duplex_dialog()
        dlg.set_flippable(text, timeout_sec)
        self._show_duplex_dialog(dlg)

    def _on_duplex_continue(self):
        """单任务翻纸窗的「▶」：把"已翻纸"回执给 worker。

        ⚠ 这个窗**只管单任务**。攒批不走它：第 2 趟由「攒批列表」的
        「▶ 开始打印第 2 趟」→ `_on_stack_flush`（数纸对话框）发起。
        补救补打（DuplexRemedyWorker）复用同一个窗与同一个按钮 ⇒ 优先回执给它。
        """
        if self._remedy_worker is not None and self._remedy_worker.isRunning():
            self._remedy_worker.confirm_flip(True)
            self._log("▶ 已确认纸叠就位，继续补打第 2 趟")
            return
        if self._worker is not None:
            self._worker.confirm_flip(True)
        self._log("▶ 已确认翻纸，继续打第 2 趟")

    def _on_duplex_skip(self):
        """单任务：跳过本任务（攒批的「放弃整叠」在攒批列表上，不走这里）。"""
        if self._remedy_worker is not None and self._remedy_worker.isRunning():
            self._remedy_worker.confirm_flip(False)
            self._log("⏭ 已取消本次补打：半成品记录还在，随时可以再试")
            return
        if self._worker is not None:
            self._worker.confirm_flip(False)
        self._log("⏭ 已选择跳过：第 1 趟的纸是半成品，请人工处理（会自动记入「半成品补救」）")

    # ──────── 空白页率拆单（2026-11-23 用户需求）────────
    # 口径与阈值只有一份：blank_split.py。这里只负责「问一句」和「等操作员取纸」，
    # 回执走 worker.confirm_blank_split / worker.confirm_split_pickup（与翻纸窗同一范式：
    # worker 发信号 → 主线程模态框 → 点按钮回执 → worker 解除阻塞）。
    def _on_blank_split_ask(self, payload=None):
        """Worker 问：这一单空白页率偏高，要不要拆成两次打？（文案按机型分开）"""
        p = payload if isinstance(payload, dict) else {}
        hint = str(p.get("hint") or "")
        manual = bool(p.get("manual_duplex", True))
        try:
            percent = float(p.get("percent") or 0.0)
        except (TypeError, ValueError):
            percent = 0.0
        singles = int(p.get("singles") or 0)
        duplex = int(p.get("duplex") or 0)
        box = QMessageBox(self)
        box.setWindowTitle("空白页率偏高")
        box.setIcon(QMessageBox.Question)
        # `hint` 里已经写着「空白页率 X%（阈值 Y%）」，这里只补「这一单」这个头 ——
        # 别再把百分比拼一遍（2026-11-23 现场截图里 87% 出现了两次，就是这么来的）。
        box.setText("%s\n只需单面的文件 %d 个，需要双面的文件 %d 个。"
                    % (blank_split.ask_head(hint, percent,
                                            int(p.get("sheets") or 0),
                                            int(p.get("blanks") or 0)),
                       singles, duplex))
        how, good, cost = blank_split.split_copy(manual)
        box.setInformativeText("%s\n%s\n%s" % (how, good, cost))
        btn_split = box.addButton("拆成两次（推荐）", QMessageBox.AcceptRole)
        btn_whole = box.addButton("仍一次打完", QMessageBox.RejectRole)
        cb = ThemedCheckBox("以后不再问：空白页率达到阈值直接拆",
                            theme_manager=getattr(self, "_theme_manager", None))
        box.setCheckBox(cb)
        # 两个选项都不是不可逆动作（只是打印顺序不同，不丢数据、不多打纸），所以这里允许
        # 默认按钮落在推荐项「拆成两次」上 —— 2026-11-23 用户明确要求的默认值。
        # ⚠ 若以后这里出现「作废 / 删除」这类动作，必须改回"默认取消"（见 safe_confirm.py）。
        safe_confirm.defuse_dialog_buttons(btn_split, btn_whole)
        box.setDefaultButton(btn_split)
        box.exec()
        choice = "split" if box.clickedButton() is btn_split else "whole"
        remember = bool(cb.isChecked())
        if remember and choice == "split":
            try:
                self._config.blank_split_ask = False
                self._save_config()
                self._log("✓ 已记住：以后空白页率达到阈值直接拆成两次，不再询问")
            except Exception:
                logger.debug("保存「空白页拆单不再询问」失败", exc_info=True)
        if self._worker is not None:
            self._worker.confirm_blank_split(choice, remember=remember)
        else:
            self._log("⚠ 打印线程已结束，这次拆单选择没有生效")

    def _on_split_pickup(self, payload=None):
        """单面组打完：请操作员把那一叠取走，再打双面组（不取也照打，只是台账不抹）。"""
        p = payload if isinstance(payload, dict) else {}
        manual = bool(p.get("manual_duplex", True))
        try:
            sheets = int(p.get("sheets") or 0)
            files = int(p.get("files") or 0)
        except (TypeError, ValueError):
            sheets, files = 0, 0
        box = QMessageBox(self)
        box.setWindowTitle("单面文件已打完")
        box.setIcon(QMessageBox.Information)
        box.setText("只需单面的 %d 个文件已经打完（约 %d 张），正落在出纸槽里。"
                    % (files, sheets))
        box.setInformativeText(
            blank_split.pickup_copy(manual) + "\n"
            "不取也能继续打，只是双面那几份会压在上面，取纸时容易混。")
        btn_taken = box.addButton("已取走，继续打双面文件", QMessageBox.AcceptRole)
        btn_later = box.addButton("还没取走，照打", QMessageBox.RejectRole)
        safe_confirm.defuse_dialog_buttons(btn_taken, btn_later)
        box.setDefaultButton(btn_taken)
        box.exec()
        taken = box.clickedButton() is btn_taken
        if self._worker is not None:
            self._worker.confirm_split_pickup(taken)

    # ──────── 攒批模式（多任务合并翻纸，2026-10）────────
    #
    # 目标场景：无自动双面器的机型（HP LaserJet 1020）+ **大量小订单**。
    # 旧行为是"一个打印任务翻一次纸"，每个订单都要人跑到机器前；
    # 攒批模式把连续多个订单的第 1 趟连续打进同一叠（出纸槽），人工**一次性**确认后
    # 统一打第 2 趟 —— 一轮只翻一次纸。台账在 duplex_stack.py（纯逻辑）。
    #
    # 三条铁律（都在下面代码里落地，改这里前先读一遍）：
    # ① **出纸槽独占**：攒批期间除"攒批单的第 1 趟"以外的任何输出都会插进纸叠中间，
    #    让第 2 趟的逆序整体错位串页 ⇒ 其余打印请求一律排队（_park_print_request）。
    # ② **第 1 趟不算完成**：第 1 趟只是半成品，绝不置 job.sent / 绝不上报 print_success，
    #    否则后端与本地都会把半成品当成品（正确性 + 结算都错）。收尾统一在 _finish_stack_entries。
    # ③ **超时不自动跳过**：第 2 趟必须人把整叠搬回进纸盒才可能打；超时只变红预警。
    # ④ **每一张纸都要走第 2 趟**（2026-10-18 现场）：进纸盒里剩下的纸，**即使那一面是空白，
    #    也必须喂一遍**。绝不能"跳过空白槽位"来省纸 —— 跳过的那张纸会**留在进纸口**，
    #    下一次打印的第一张就是它（内容打到别人的纸上，且顾客的纸少了）。
    #    想少喂纸只有一条合法路径：操作员**真的把纸拿走**，并在「攒批队列」窗里登记
    #    「已取走」（`stack.toggle_taken`）—— 登记之后那张纸不再属于这一叠。

    def _stack_applicable(self) -> bool:
        """攒批模式对**当前打印机**是否适用：只对「不支持自动双面、双面需人工翻纸」的机型开放。

        自动双面的机器一次成型，多任务合并翻纸纯属多余 ⇒ 这类机型**不显示攒批入口**、也不接受
        开启（2026-10 用户要求）。判据 = 档案 auto_duplex is False（等价于 PrinterProfile.
        needs_manual_duplex；这里按属性直取，兼容验收脚本里那种只有 auto_duplex/manual_duplex
        两个属性的轻量桩）。与移动端设备列表同口径 —— 那边也只给 auto_duplex === false 的设备
        渲染攒批徽标与远程开关，服务端 _stack_needs_manual_flip 再拦一次。
        """
        try:
            return getattr(self._printer_profile(), "auto_duplex", None) is False
        except Exception as e:      # 定时器/半初始化的验收环境都要能安全调用
            logger.debug(f"攒批适用性判定失败（按不适用处理）: {e}")
            return False

    def _stack_inapplicable_reason(self) -> str:
        """攒批**为什么**不适用（给日志 / 弹窗 / 移动端回报的同一句口径）。

        「不适用」有两种完全不同的原因，旧写法糊成一句「支持自动双面（或双面能力未确认）」，
        读日志的人无从判断"该去盖章"还是"本来就无需求"。这里按档案三态如实分说：
          · auto_duplex is True  → 机器确实支持自动双面，攒批对它是多余的；
          · 其余（None / 读不到）→ 能力未确认，攒批只对已确认需人工翻纸的机型开放。
        """
        queue = (self._config.printer_name or "（系统默认打印机）")
        try:
            ad = getattr(self._printer_profile(), "auto_duplex", None)
        except Exception:
            ad = None
        if ad is True:
            return f"「{queue}」已确认支持自动双面（双面一次成型，不需要攒批）"
        return (f"「{queue}」的双面能力未确认（攒批只对「已确认不支持自动双面、"
                f"双面需人工翻纸」的机型开放；请先用「选项 → 打印机双面能力…」盖章）")

    def _stack_mode_on(self) -> bool:
        """攒批模式**当前是否真的生效**：配置开着 + 当前打印机确实需要攒批。

        配置里的 duplex_stack_mode 只是用户的偏好（换回需人工翻纸的老机型时自动恢复），
        自动双面的机器上它既不显示也不生效（2026-10 用户要求）。
        """
        return bool(getattr(self._config, "duplex_stack_mode", False)) and self._stack_applicable()

    def _set_stack_checkbox(self, checked: bool):
        """同步/回滚攒批复选框的显示态（屏蔽信号，避免再触发一次切换）。"""
        chk = getattr(self, "_chk_stack_mode", None)
        if chk is None:
            return
        chk.blockSignals(True)
        chk.setChecked(bool(checked))
        chk.blockSignals(False)

    # ── 攒批模式：忙闲判定 + 云端上报 + 远程控制（2026-10）────────────────────────
    # 移动端可以看/改本机的「🖐 攒批模式」，硬前提是**打印机空闲**。
    # 忙 = 正在打印（普通批次 / 攒批第 1 趟 / 整叠第 2 趟）或 有活等在那儿
    # （出纸槽里还有没打第 2 趟的纸叠 / 攒批排队 / 自动打印补打队列）。
    # 本地勾选框与移动端下发走**同一道闸门**（_stack_busy_reason），两侧都拦、提示同样口径。

    def _stack_busy_reason(self, skip_entries: bool = False) -> str:
        """攒批模式能否改动的前置：返回 "" = 空闲可改；非空 = 忙的原因（给用户看）。

        全部 getattr 兜底 + 整体 try：本方法会被 2 秒定时器调用，而 GUI 验收脚本里存在
        「MainWindow 只初始化了一半」的场景 —— 不能因为缺一个属性就把异常抛进 Qt 事件循环。

        `skip_entries=True`：忽略"出纸槽里还有一叠等第 2 趟"这一条。只给**关闭**攒批模式
        用（那时会先弹三选确认：保留纸叠照样可以关模式）；其余调用方保持默认口径。
        """
        try:
            worker = getattr(self, "_worker", None)
            if worker is not None and worker.isRunning():
                return "正在打印"
            flush = getattr(self, "_stack_flush_worker", None)
            if flush is not None and flush.isRunning():
                return "正在打印整叠的第 2 趟"
            stack = getattr(self, "_stack", None)
            if (not skip_entries) and stack is not None and getattr(stack, "entries", None):
                return (f"出纸槽里有 {stack.total_sheets} 张纸还没打第 2 趟"
                        f"（{stack.count} 单，等人工翻纸）")
            wait = getattr(self, "_stack_wait", None) or []
            if wait:
                return f"有 {len(wait)} 个打印请求在排队等这一叠打完"
            entry_wait = getattr(self, "_stack_entry_wait", None) or []
            if entry_wait:
                return (f"有 {len(entry_wait)} 个攒批单在排队等上一单的第 1 趟打完"
                        f"（随后会自动接着打）")
            retry = getattr(self, "_auto_print_retry", None) or []
            if retry:
                return f"有 {len(retry)} 个订单在补打队列里等打印机空出来"
        except Exception as e:      # 定时器路径绝不能抛；异常时按"空闲"放行（设备端还会再自查）
            logger.debug(f"攒批忙闲判定失败（按空闲处理）: {e}")
        return ""

    def _report_stack_state(self, note: str = "", request_id: str = "",
                            intent_applied: bool | None = None):
        """把本机攒批模式 + 忙闲报给云端（移动端据此显示状态、判断能否远程切换）。

        `request_id`/`intent_applied`（2026-11 需求 2）只在答复"离线期望"时才给：
        True=期望已生效，False=这次没执行（云端保留期望下次再试），默认 None=常规心跳。
        """
        cc = getattr(self, "_cloud_client", None)
        if cc is None or not hasattr(cc, "report_stack_state"):
            return
        args = (self._stack_mode_on(), bool(self._stack_busy_reason()), note)
        try:
            cc.report_stack_state(*args, request_id=request_id, intent_applied=intent_applied)
        except TypeError:
            # 兼容只有 3 参签名的旧客户端 / 验收脚本里的 stub（新字段它们不认识）
            try:
                cc.report_stack_state(*args)
            except Exception as e:
                logger.debug(f"上报攒批状态失败: {e}")
        except Exception as e:
            logger.debug(f"上报攒批状态失败: {e}")

    def _stack_state_tick(self):
        """定时（2s）比对攒批模式 + 忙闲，**变化才上报** —— 移动端状态随之实时刷新。

        顺带做一道**防呆兜底**：排队里还有请求、纸叠是空的、也没在打印 ⇒ 这些请求现在
        一定放得出去（准入只看容量），不必等某个"纸叠收尾"事件来叫醒它们。
        2026-10-28 现场就是缺这一步：请求被停在队列里，而那张纸叠是**空的**，
        永远不会有收尾事件 ⇒ 点了「开始打印」不出纸、也关不掉攒批模式。
        """
        try:
            sig = (self._stack_mode_on(), self._stack_busy_reason())
            if sig != getattr(self, "_last_stack_sig", None):
                self._last_stack_sig = sig
                self._report_stack_state()
        except Exception as e:      # 定时器路径绝不能抛
            logger.debug(f"攒批状态心跳失败: {e}")
        # 兜底放行（见文档串）：只在"有排队 + 纸叠空 + 没在打"时动，条件不成立就什么都不做
        try:
            queued = bool(getattr(self, "_stack_wait", None)
                          or getattr(self, "_stack_entry_wait", None))
            # `_stack_flush_worker is None`：整叠第 2 趟刚打完、正在收尾的那一小段里
            # 新请求仍该排队（出纸槽还是那一叠），别在收尾前抢跑。
            if (queued and not self._stack_busy() and not self._stack.entries
                    and self._stack_flush_worker is None):
                self._flush_stack_queues_as_normal()
        except Exception as e:
            logger.debug(f"攒批排队兜底放行失败: {e}")
        # 本机队列（第三块）：复用这个 2 秒心跳刷新，**不新起定时器**；内容没变时
        # 对话框内部按签名早退，不会每 2 秒重建表格闪一下。
        # 底栏读数（🖨 打印中 N · 排队 M）也要跟着走：只在状态变化时才刷的
        # `_sync_stack_button()` 在"一直打"的不变状态里不会动，读秒就会冻住。
        # ⚠ 这两步都在事件循环里碰常驻窗（`_sync_stack_list_visible` 直接摸对话框对象），
        #   而退出流程已经 hide + deleteLater 过它们、取消退出又会让事件循环活下来
        #   （2026-12-01：每 2 秒一条 `StackQueueDialog already deleted` 刷了 137 条）。
        #   定时器路径绝不能抛 —— 降级成 debug，心跳下一轮照跑。
        try:
            self._sync_local_queue()
            self._sync_stack_button()
        except Exception as e:
            logger.debug(f"攒批心跳刷新失败: {e}")

    def _on_remote_stack_mode(self, enable: bool, by: str = "",
                              intent_request_id: str | None = None):
        """（主线程）移动端下发的攒批模式切换。执行前**再自查一次**适用性与忙闲。

        适用性与服务端 `_stack_needs_manual_flip` 同口径：只对「不支持自动双面、需人工翻纸」的
        机型放行 —— 服务端镜像可能过期（用户刚把打印机换成自动双面的那台），设备端必须自己再拦一次。

        2026-11 需求 2：`intent_request_id is not None` ⇒ 这是**离线时期望值的上线补发**
        （云端 `set_stack_mode` 带 reason=offline_intent）。这种指令先跟本地
        `duplex_stack_mode` 比对：一致就只回报（intent_applied=True），不一致才走既有切换
        路径（忙闸门一个字不改，拒绝时回报 intent_applied=False，云端保留期望下次再试）。
        """
        want = bool(enable)
        intent = intent_request_id is not None
        rid = intent_request_id or ""
        tag = "[stack_intent] " if intent else ""
        if want and not self._stack_applicable():
            why = self._stack_inapplicable_reason()
            self._log(f"{tag}📱 移动端请求开启「🖐 攒批模式」被拒：{why}")
            self._report_stack_state(f"未执行：{why}", request_id=rid,
                                     intent_applied=False if intent else None)
            return
        if intent and bool(getattr(self._config, "duplex_stack_mode", False)) == want:
            # 本地配置已经是期望值 —— 这条补发唯一要做的事就是让云端知道"落地了"
            self._log(f"[stack_intent] 云端期望攒批={'开' if want else '关'}，"
                      f"本地配置一致 → 无需切换，回报已生效")
            self._report_stack_state(
                f"已与云端一致（本地攒批模式{'已开' if want else '已关'}）",
                request_id=rid, intent_applied=True)
            return
        has_entries = bool(getattr(getattr(self, "_stack", None), "entries", None))
        if (not want) and (not has_entries) and (not self._stack_busy()):
            # 与本地开关同口径：只剩排队的请求不算"忙"，关掉后立刻按普通打印放行
            self._log(f"{tag}📱 移动端关闭「🖐 攒批模式」{f'（操作者：{by}）' if by else ''}")
            self._apply_stack_mode(False, source="移动端", request_id=rid, intent=intent)
            self._flush_stack_queues_as_normal()
            return
        busy = self._stack_busy_reason()
        if busy:
            if intent:
                self._log(f"[stack_intent] 设备忙（{busy}），暂不切换，云端会保留期望下次再试")
            else:
                self._log(f"📱 移动端请求{'开启' if want else '关闭'}「🖐 攒批模式」被拒："
                          f"打印机正忙（{busy}）")
            self._report_stack_state(f"打印机正忙（{busy}），未执行", request_id=rid,
                                     intent_applied=False if intent else None)
            return
        if want == self._stack_mode_on():
            self._log(f"{tag}📱 移动端请求的攒批模式与当前一致，无需改动")
            self._report_stack_state(f"状态未变（已是{'开启' if want else '关闭'}）",
                                     request_id=rid,
                                     intent_applied=True if intent else None)
            return
        who = f"（操作者：{by}）" if by else ""
        self._log(f"{tag}📱 移动端{'开启' if want else '关闭'}「🖐 攒批模式」{who}")
        self._apply_stack_mode(want, source="移动端", request_id=rid, intent=intent)

    def _on_remote_stack_intent(self, enable: bool, by: str = "", request_id: str = ""):
        """（主线程）云端补发的「离线期望」→ 转给统一入口，带上 request_id 以便回报配对。"""
        self._on_remote_stack_mode(enable, by, intent_request_id=request_id or "offline")

    @staticmethod
    def _stack_pending_from_state(state) -> tuple | None:
        """从 printer_state / register 回包中取"云端待落地的攒批期望"。

        返回 (enable, by, request_id)；没有待落地期望 → None。
        兼容两种字段名（`stack_pending` / `stack_intent`）与两种形态：
        bool（只有开/关）或 dict（{"enable"/"mode", "by", "request_id"}）。
        顺序即优先级：先看 stack_pending，再兜底 stack_intent。
        """
        if not isinstance(state, dict):
            return None
        for key in ("stack_pending", "stack_intent", "stack_mode_pending"):
            if key not in state:
                continue
            raw = state.get(key)
            if raw is None or raw is False:
                continue
            if isinstance(raw, dict):
                if raw.get("enable") is None and raw.get("mode") is None:
                    continue
                return (bool(raw.get("enable", raw.get("mode"))),
                        str(raw.get("by") or ""), str(raw.get("request_id") or ""))
            return (bool(raw), str(state.get("stack_pending_by") or ""),
                    str(state.get("stack_pending_request_id") or ""))
        return None

    def _reconcile_stack_intent(self, state=None):
        """连接建立后 / 收到接单状态时，把云端"离线期望"对账一次（2026-11 需求 2）。

        不新造 HTTP 轮询：期望值只会跟着 `printer_state`（或 register 回包）到设备，
        服务端没推就什么都不做（它会在连通后用 `set_stack_mode reason=offline_intent` 补发）。
        同一条期望只处理一次（`_stack_intent_sig`）：心跳反复推同一个 stack_pending 时
        不会每 2 秒刷一遍日志、也不会把"设备忙被拒"变成死循环；断开连接时清空该记号，
        重连后允许再试一次。
        """
        try:
            if state is None:
                # 没带参数（连接建立时调用）→ 用缓存/客户端记着的最后一份接单状态
                state = getattr(self, "_cloud_printer_state_cache", None)
            if state is None:
                state = getattr(getattr(self, "_cloud_client", None), "last_printer_state", None)
            pending = self._stack_pending_from_state(state)
            if pending is None:
                # 没有待落地期望：什么都不做。记号**不**在这里清 —— 服务端清掉期望后
                # 同一个 request_id 不该再被处理一遍；重连（connection_changed(False)）
                # 或换一个新 request_id 才会重新尝试。
                return
            enable, by, rid = pending
            sig = (bool(enable), rid or by)
            if sig == getattr(self, "_stack_intent_sig", None):
                return          # 同一条期望已经处理过
            self._stack_intent_sig = sig
            local = bool(getattr(self._config, "duplex_stack_mode", False))
            self._log(f"[stack_intent] 上线对账：云端期望攒批={'开' if enable else '关'}"
                      f"{f'（操作者：{by}）' if by else ''}，本地={'开' if local else '关'}"
                      f" → {'一致，直接回报' if local == bool(enable) else '需要切换'}")
            self._on_remote_stack_mode(enable, by, intent_request_id=rid or "reconcile")
        except Exception as e:     # 信号/定时器路径绝不能抛
            logger.debug(f"[stack_intent] 上线对账失败: {e}")

    def _uses_manual_duplex_job(self, job) -> bool:
        """单个任务是否要"程序自己分两趟 + 人工翻纸"（与 PrintWorker._uses_manual_duplex 同口径）。

        单页硬闸门（2026-10-17 现场事故）：有效页数 == 1 ⇒ False —— 1 页文件双面没有
        意义（配对需要 2 页），进了手动双面批次/攒批单只会白配一张空白占位纸。它照旧
        按单面直打（攒批模式下若同单里还有真正的双面文件，仍随整单入叠，见
        `_print_stack_pass1`）。页数未知(0) 不当成 1 页（旧行为不变）。"""
        p = self._printer_profile()
        if self._job_is_single_page(job):
            return False
        if (getattr(job, "duplex", "off") or "off") == "on" and self._job_simplex_pages(job):
            # 「封面单独打印」：相邻两页不再配对，只有程序自己分两趟才对得上纸（同
            # PrintWorker._uses_manual_duplex 的口径）。
            return True
        return bool((getattr(job, "duplex", "off") or "off") == "on"
                    and p.auto_duplex is False and p.manual_duplex)

    def _job_simplex_pages(self, job) -> set[int]:
        """任务勾选「封面单独打印」时要单面打的页（与页码范围求交后的集合）。"""
        if not getattr(job, "simplex_enabled", False):
            return set()
        n = int(getattr(job, "page_count", 0) or 0)
        if n <= 0:
            return set()
        try:
            return simplex_page_set(getattr(job, "page_range", "") or "", n,
                                    getattr(job, "simplex_pages", "") or "")
        except Exception:
            return set()

    def _stack_has_work(self) -> bool:
        """是否有纸叠正在累积 / 正在打第 2 趟（该状态下出纸槽被独占）。"""
        return bool(self._stack.entries) or self._stack_flush_worker is not None

    def _stack_busy(self) -> bool:
        return bool((self._worker is not None and self._worker.isRunning())
                    or (self._stack_flush_worker is not None
                        and self._stack_flush_worker.isRunning()))

    def _sync_stack_button(self):
        """刷新攒批控件的显隐/显示态（换打印机、开关切换、纸叠变化都要调）。

        · 复选框：**只对「不支持自动双面、需人工翻纸」的机型显示** —— 自动双面的机器不需要攒批
          （隐藏时显示态归零；配置里的偏好留着，换回需翻纸的机型自动恢复）；
        · 底部入口：**只在有纸叠（等第 2 趟的纸）时出现**，文字带 `N张/M单（已取走 R）`；
          空纸叠一律隐藏（2026-10-21 用户要求）—— 列表窗随模式常驻，再挂一个光秃秃的
          「🖐 攒批」只会被读成"第二个开关"，点了也只是把已经开着的窗抬到最前；
        · 攒批列表：模式开启时**常驻**（2026-10-20 用户要求，见 `_sync_stack_list_visible`）。
        """
        applicable = self._stack_applicable()
        chk = getattr(self, "_chk_stack_mode", None)
        if chk is not None:
            chk.setVisible(applicable)
            self._set_stack_checkbox(self._stack_mode_on())
        # 攒批列表跟着刷（开关切换 / 纸叠变化 / 取走与放回 / 排队变化都要立刻对上）——
        # 存在才刷；该不该出现由 _sync_stack_list_visible 决定（不抢焦点）。
        self._sync_stack_list_visible()
        btn = getattr(self, "_btn_stack", None)
        if btn is None:
            return
        stack = getattr(self, "_stack", None)
        entries = bool(getattr(stack, "entries", None)) if stack is not None else False
        # 本机队列读数（打印机忙时第二/第三个任务也要看得见；空纸叠 + 空队列才隐藏）
        try:
            _active, _waiting = self._local_queue_counts()
        except Exception:
            _active, _waiting = 0, 0
        if entries:
            present = _stack_present_sheet_count(stack)
            taken = max(0, _stack_original_sheet_count(stack) - present)
            btn.setText(f"🖐 攒批 {present}张/{stack.count}单"
                        + (f"（已取走 {taken}）" if taken else "")
                        + (f" · 🖨 打印中 {_active} · 排队 {_waiting}"
                           if (_active or _waiting) else ""))
            btn.setVisible(True)
        elif _active or _waiting:
            # 空纸叠但本机还有活：入口保留，读数就是"打印机在忙什么"
            btn.setText(f"🖨 打印中 {_active} · 排队 {_waiting}")
            btn.setVisible(True)
        else:
            # 空纸叠不占位：列表窗是常驻的，这个入口只在真有纸压进出纸槽时才需要
            btn.setText("🖐 攒批列表")
            btn.setVisible(False)

    def _on_stack_mode_toggled(self, checked: bool):
        """本地勾选框：先过**适用性**与**忙闲**两道闸门，再真正切换（2026-10）。

        适用性 = 当前打印机确实需要攒批（不支持自动双面）；不适用时复选框本就不显示，
        真被点到也只提示、绝不回写（与移动端下发、服务端 _stack_needs_manual_flip 同口径）。

        **关闭时若纸叠还没打第 2 趟**（2026-10-21 用户要求）：不再像旧版那样直接回滚 +
        一句"打印机正忙"，而是弹三选确认 ——「保留纸叠并关掉模式」/「放弃整叠（按失败收尾）」
        /「取消」。旧行为把"关模式"整件事堵死，用户根本没法选择；而一句忙提示也说不清
        "关掉会不会把订单弄失败"（事实是：保留就不失败，放弃才失败）。
        正在打印 / 有排队 / 有补打队列时仍然硬拦（那是真的忙，不是"有一叠在等翻纸"）。
        """
        want = bool(checked)
        if want and not self._stack_applicable():
            self._set_stack_checkbox(False)
            # 两种"不适用"的原因完全不同 —— 统一走 `_stack_inapplicable_reason()`
            # （与移动端被拒时的日志/回报同一句口径），不再把两种原因糊成一句。
            why = self._stack_inapplicable_reason()
            self._log(f"⚠ 攒批模式不适用：{why}")
            msg = (why + "\n\n攒批（多任务合并翻纸）只对「无自动双面器、双面需人工翻纸」"
                          "的机型有意义。")
            from PySide6.QtWidgets import QMessageBox
            QMessageBox.information(self, "攒批模式", msg)
            return
        if want == self._stack_mode_on():
            return
        has_entries = bool(getattr(getattr(self, "_stack", None), "entries", None))
        if (not want) and has_entries:
            other = self._stack_busy_reason(skip_entries=True)
            if other:
                self._set_stack_checkbox(self._stack_mode_on())
                self._log(f"⚠ 打印机正忙（{other}）—— 空闲后才能关闭「🖐 攒批模式」")
                from PySide6.QtWidgets import QMessageBox
                QMessageBox.information(self, "攒批模式",
                                        f"打印机正忙（{other}）。\n\n空闲后才能关闭攒批模式。")
                return
            choice = self._confirm_stack_close("关闭攒批模式")
            if choice == "":
                self._set_stack_checkbox(self._stack_mode_on())
                self._log("🖐 已取消关闭攒批模式 —— 纸叠原样保留，可以继续打第 2 趟")
                return
            # 先关模式再决定纸叠：关掉后新请求不会再入叠；不这样的话，下面"放弃整叠"
            # 顺手放行排队请求时，那单会跟着进一叠新模式已经关掉的纸叠。
            self._apply_stack_mode(False, source="本地")
            if choice == "abandon":
                self._on_stack_abandon(interactive=False)
            else:
                self._log(f"🖐 攒批模式已关闭，但纸叠保留（{self._stack.count} 单 / "
                          f"{self._stack_present_sheets()} 张纸仍未打第 2 趟）——"
                          f"列表里随时可以继续")
            return
        # 关闭模式时，"只剩排队中的请求"（纸叠空、也没在打）**不能**当成"打印机正忙"把人
        # 锁死：2026-10-28 现场就是这么被卡住的 —— 点了「开始打印」不出纸，想关攒批又被
        # 拒绝，只能强关程序。关掉后立刻把这些请求按普通流程打出去（顺序不变、不丢单）。
        if (not want) and (not has_entries) and (not self._stack_busy()):
            self._apply_stack_mode(False, source="本地")
            self._flush_stack_queues_as_normal()
            return
        busy = self._stack_busy_reason()
        if busy:
            # 回滚勾选（不触发信号）并提示原因 —— 与移动端下发同口径的拦截
            self._set_stack_checkbox(self._stack_mode_on())
            verb = "开启" if want else "关闭"
            self._log(f"⚠ 打印机正忙（{busy}）—— 空闲后才能{verb}「🖐 攒批模式」")
            from PySide6.QtWidgets import QMessageBox
            QMessageBox.information(self, "攒批模式",
                                    f"打印机正忙（{busy}）。\n\n空闲后才能{verb}攒批模式。")
            return
        self._apply_stack_mode(want, source="本地")

    def _apply_stack_mode(self, enable: bool, source: str = "本地",
                          request_id: str = "", intent: bool = False):
        """真正切换攒批模式（本地勾选框与移动端指令共用）：落盘 + 同步 UI + 上报云端。

        调用方已保证 `_stack_applicable()`（当前机型确实需要攒批）—— 本方法只管落盘与显示。
        `request_id`/`intent`（2026-11 需求 2）：这条切换是在答复云端"离线期望"时回带 id，
        并回报 intent_applied=True（云端据此清掉待落地期望）。
        """
        enable = bool(enable)
        self._config.duplex_stack_mode = enable
        self._save_config()
        self._set_stack_checkbox(enable)
        # 开关是**明示**操作：允许列表重新出现（操作员之前的"收起"到此为止）
        self._stack_list_user_closed = False
        if enable:
            self._log("🖐 攒批模式已开启：需手动双面的打印请求不再各自翻纸，"
                      "第 1 趟连续堆进出纸槽，人工一次性确认后打整叠第 2 趟")
            prof = self._printer_profile()
            if not getattr(prof, "manual_duplex", False):
                self._log(f"⚠ 打印机「{self._config.printer_name}」已确认不支持自动双面，"
                          f"但还没有手动双面档案（两趟页序）——攒批对它暂不生效"
                          f"（普通打印照旧；请先用实机校准建好该队列的手动双面参数）")
            self._log(f"   出纸槽容量阈值 {self._stack.capacity} 张，"
                      f"第 2 趟等待 {self._stack.warn_after_sec // 60} 分钟后变红预警（不自动跳过）")
        else:
            self._log("🖐 攒批模式已关闭（普通打印照旧）")
            if self._stack.entries:
                self._log(f"⚠ 但出纸槽里还有 {self._stack.total_sheets} 张纸的攒批未打第 2 趟 ——"
                          f"在打完/放弃这一叠之前，其它打印请求仍会排队")
        self._sync_stack_button()
        self._refresh_stack_dialog()
        # 立刻上报 + 刷新变化基线（不等下一次 tick）
        self._last_stack_sig = (self._stack_mode_on(), self._stack_busy_reason())
        self._report_stack_state(
            f"攒批模式已{'开启' if enable else '关闭'}"
            + ("（来自移动端）" if source == "移动端" else ""),
            request_id=request_id,
            intent_applied=True if intent else None)

    def _on_stack_button(self):
        """点底部「🖐 攒批 N张/M单」：叫出**攒批列表**（常驻窗；模式开启时它本就在）。

        列表左侧＝已攒的文件（第 1 趟已打、等第 2 趟），右侧＝还在排队的文件 —— 见
        `StackQueueDialog`。**第 2 趟也从这个列表发起**（底部「▶ 开始打印第 2 趟」→
        数纸确认 → 打整叠；「⏭ 放弃整叠」同处），攒批不再复用「手动双面」窗。

        入口**只在有纸叠时出现**（2026-10-21 用户要求，`_sync_stack_button`），所以从界面
        点进来的这一刻一定有纸；它此刻的实质作用就两件：① 把操作员**主动收起**过的列表
        重新叫出来（`_stack_list_user_closed` 清零，否则不再自动弹回）；② 在日志里报一句
        「几单 / 第 2 趟要送多少张」。下面的空纸叠分支是防御（理论上点不到）。
        """
        if self._stack_busy():
            # 第 1 趟/整叠第 2 趟正在打：**日志要说清正在打哪一趟**（现场据此判断
            # "还要等多久 / 现在能不能动纸"），列表照样打开（按钮由 render 置灰）。
            _flushing = (self._stack_flush_worker is not None
                         and self._stack_flush_worker.isRunning())
            self._log("🖐 打印机正在打"
                      + ("整叠第 2 趟" if _flushing else "某一单的第 1 趟")
                      + "，打完再决定下一步（列表里可看进度，按钮已置灰）")
        dlg = self._ensure_stack_queue_dialog()
        self._stack_list_user_closed = False     # 明示点入口 ⇒ 让它出现
        self._refresh_stack_queue()
        self._show_stack_queue_dialog(dlg)
        if not self._stack.entries:
            # 防御分支：入口在空纸叠时已隐藏（2026-10-21），正常点不到这里 —— 真被程序内部
            # 调到也照旧把列表打开（右栏「等待打印」还有内容可看）+ 一条轻提示，
            # 绝不静默什么都不做。
            note = ("🖐 攒批列表：当前没有已攒的纸叠（攒批模式：已开启）"
                    if self._stack_mode_on() else
                    "🖐 攒批列表：当前没有已攒的纸叠（攒批模式未开启）")
            self._log(note)
            bar = getattr(self, "_status_bar", None)
            if bar is not None:
                # showMessage 只**临时覆盖**左侧普通部件，不动 `_status_label` 的进度文案
                bar.showMessage(note, 4000)
            return
        self._log(f"🖐 攒批列表：{self._stack.count} 单 / 第 2 趟要送 "
                  f"{self._stack_present_sheets()} 张纸"
                  + (f"（第 1 趟共 {self._stack_original_sheets()} 张，"
                     f"已取走 {self._stack_taken_sheets()} 张）"
                     if self._stack_taken_sheets() else ""))

    def _stack_detail_text(self) -> str:
        present = self._stack_present_sheets()
        original = self._stack_original_sheets()
        taken = max(0, original - present)
        lines = []
        if present <= 0:
            lines.append("✅ 第 2 趟无内容：这一叠全部是单面成品（第 1 趟已打完），"
                         "点「开始第 2 趟」不会出纸 —— 直接按成品收尾。")
        else:
            lines.append(f"出纸槽里应有 {present} 张纸"
                         f"（{self._stack.count} 个打印任务的第 1 趟"
                         + (f"；第 1 趟共 {original} 张，已取走 {taken} 张" if taken else "")
                         + "）：")
        lines.extend(self._stack.describe_lines())
        lines.append("")
        lines.append("翻纸三步（原文来自 HP 驱动「双面打印说明」弹窗）：")
        lines.append("  1. 不改变方向，从出纸槽中取出整叠纸（不要丢弃空白页面）。")
        lines.append("  2. 保持相同方向，把整叠插入纸盘 2，使已打印面朝下（不翻面、不重排）。")
        lines.append("  3. 点「开始第 2 趟」——程序会先要你核对张数，再按各单的逆序打完整叠。")
        lines.append("⚠ 进纸盒里的纸必须与上面登记的张数一致：少一张/多一张都会让整叠错位"
                     "（后面每一张的背面都会串到别的页上）。")
        if self._stack.tainted:
            lines.append("")
            lines.append(f"⚠ 本叠存疑：{self._stack.taint_reason}")
        if self._stack_wait:
            lines.append("")
            lines.append(f"⏸ 另有 {len(self._stack_wait)} 个打印请求在排队等这一叠打完：")
            for req in self._stack_wait[:5]:
                lines.append(f"  · {req.get('reason', '')}")
        return "\n".join(lines)

    def _new_stack_batch(self) -> str:
        """开一批新纸叠目录（清单 + 各单合并 PDF），并清理上一批的残留。"""
        root = paths.duplex_stack_dir()
        batch_id = self._stack.new_batch()
        bdir = duplex_stack.batch_dir(root, batch_id)
        os.makedirs(bdir, exist_ok=True)
        self._stack.printer_name = self._config.printer_name
        prof = self._printer_profile()
        self._stack.first = prof.first or manual_duplex.FIRST_ODD
        self._stack.reverse_second = bool(prof.reverse_second)
        # 容量/预警阈值也按当前档案刷新：一叠一个新批次，改档案后新批次即生效
        self._stack.capacity = duplex_stack.clamp_capacity(prof.stack_capacity)
        self._stack.warn_after_sec = duplex_stack.clamp_warn_after(prof.stack_warn_after_sec)
        duplex_stack.save_manifest(bdir, self._stack)
        return bdir

    def _stack_batch_dir(self) -> str:
        if not self._stack.batch_id:
            return ""
        return duplex_stack.batch_dir(paths.duplex_stack_dir(), self._stack.batch_id)

    def _park_print_request(self, flat_jobs: list, tab_key: str | None, reason: str) -> bool:
        """把一次打印请求排队，等当前纸叠打完再放行（出纸槽独占，见铁律①）。"""
        if not flat_jobs:
            return True
        key = tab_key or ""
        for req in self._stack_wait:
            # 同一标签页的**同一批 job 对象**已经排在队里 ⇒ 不再压第二条。旧写法没有这道
            # 去重：现场连点两次「开始打印」就排了两条（2026-10-28 13:34:55 / 13:35:22），
            # 一旦真被放行，同一批文件会打两遍 —— 白花纸和白花钱。
            if (req.get("tab_key") or "") == key and req.get("_job_ids") == {id(j) for j in flat_jobs}:
                req["reason"] = reason
                self._log("⏸ 这一单已经在排队等纸叠打完（同一批文件），不用重复点")
                self._refresh_tab_display()
                self._refresh_stack_dialog()
                return True
        self._stack_wait.append({
            "jobs": list(flat_jobs),
            "tab_key": key,
            "reason": reason,
            "_job_ids": {id(j) for j in flat_jobs},
        })
        names = "、".join((j.display_name or os.path.basename(j.file_path or ""))
                          for j in flat_jobs[:3])
        more = f" 等 {len(flat_jobs)} 个文件" if len(flat_jobs) > 3 else ""
        self._log(f"⏸ 已排队（等当前纸叠打完第 2 趟）：{reason} —— {names}{more}")
        self._sync_stack_button()
        self._refresh_tab_display()   # 按钮「⏳ 已排队」+ 标签页徽标立刻可见
        self._refresh_stack_dialog()
        return True

    def _drain_stack_wait_queue(self):
        """纸叠打完（或放弃）后，把排队的请求依次放行。

        只放到"纸叠重新开始累积"或队列空为止：一旦又收了一单进叠，
        出纸槽再次被独占，后面的继续排队（容量/方向也在这里再次判定）。
        """
        _sig_before = [(r.get("tab_key"), id(r)) for r in self._stack_wait]
        guard = 0
        while self._stack_wait and not self._stack_busy() and guard < 200:
            guard += 1
            req = self._stack_wait[0]
            if not self._can_start_request_now(req.get("jobs") or []):
                break
            self._stack_wait.pop(0)
            jobs = [j for j in (req.get("jobs") or []) if not getattr(j, "sent", False)]
            if not jobs:
                continue
            self._log(f"▶ 纸叠已处理完，放行排队请求（{len(jobs)} 个文件）")
            if not self._start_print_worker(list(jobs), tab_key=req.get("tab_key") or None,
                                            interactive=False, continuation=True):
                # 启动失败（如打印机忙/取号中）→ 放回队首，下次再试
                self._stack_wait.insert(0, req)
                break
        # 排队可能刚被放行/丢弃 → 按钮与徽标要跟着回到真实状态（别停在「⏳ 已排队」）。
        # 只在队列**真的变了**时刷：本方法会被 2 秒兜底心跳反复调用，无条件刷新会把
        # 正在输入的备注框按旧值回写一遍（`_load_remark_editor` 只在文字不同时覆盖）。
        if [(r.get("tab_key"), id(r)) for r in self._stack_wait] != _sig_before:
            self._refresh_tab_display()

    def _flush_stack_queues_as_normal(self) -> int:
        """把攒批排队里的请求按**普通打印**放行（关掉攒批模式、或纸叠已空时的兜底）。

        两类队列都收：「等上一单第 1 趟」的 `_stack_entry_wait` 原样搬进 `_stack_wait`，
        再走同一个 drain —— 顺序不变、不丢单。攒批模式已关 / 纸叠已空时 `_stack_gate` 会
        判 "normal"，这些请求就按普通流程打出去（不再进叠）。返回放行了几条。
        """
        entries = list(getattr(self, "_stack_entry_wait", None) or [])
        if entries:
            try:
                self._stack_entry_wait.clear()
            except AttributeError:
                self._stack_entry_wait = []
            self._stack_wait.extend(entries)
        before = len(self._stack_wait)
        # 这里**刻意不打日志**：本方法也可能被 2 秒定时器反复调用，而真正放行时
        # `_drain_stack_wait_queue` 自己会为每个请求写一条 —— 在这里再写就成了刷屏。
        self._drain_stack_wait_queue()
        return before

    def _can_start_request_now(self, jobs: list) -> bool:
        """这批请求现在能不能开打（不实际启动，只看纸叠准入）。

        空叠永远能开；非空叠只有"需手动双面且装订方向一致且容量够"的单能接着堆，
        其余一律继续排队。
        """
        if not jobs:
            return True
        needs_flip = any(self._uses_manual_duplex_job(j) for j in jobs)
        if not needs_flip:
            return self._can_start_request_now_bypass(jobs)
        return self._admit_stack_entry(jobs)[0]

    def _can_start_request_now_bypass(self, jobs: list) -> bool:
        """不需手动双面的请求（单面/自动双面）：纸叠非空就不能放行。

        空叠时它们照旧直接打（正常路径）；一旦纸叠开始累积，出纸槽被这一叠独占，
        它们的纸会插进纸叠中间把第 2 趟的逆序整体顶错（铁律①）。
        """
        return not self._stack.entries

    def _request_rotate(self, jobs: list) -> tuple[bool, bool, str]:
        """本请求的第 2 趟旋转补偿 → (是否可用, 名义旋转值, 说明)。

        ⚠ 别把"旋转值"当成功标志用：`rotate=False`（短边不补偿）是**合法值**。

        ⚠ **混排长短边不再算"不可用"**（2026-10-28）：第 2 趟的 180° 早就是逐张纸的
        （`FilePlan.second_rotate` → `print_plan_pass` 的 rotate_slots），一叠里长边/短边
        可以混排。旧实现把混排判成"不可用"→ 请求被丢进排队的死胡同：纸叠是空的，
        没有任何收尾事件能放行它（2026-10-28 现场：点「开始打印」不出纸、还关不掉攒批）。
        返回值里的 rotate 只作"本叠名义方向"（日志/旧清单兜底），不参与裁决。
        """
        duplex_jobs = [j for j in jobs if self._uses_manual_duplex_job(j)]
        if not duplex_jobs:
            return True, True, ""
        vals = {self._rotate_for_job(j) for j in duplex_jobs}
        note = ("本单混排长边/短边装订：第 2 趟按各文件自己的装订方向逐张纸补偿"
                if len(vals) > 1 else "")
        return True, bool(next(iter(vals))), note

    def _rotate_for_job(self, job) -> bool:
        """本任务第 2 趟要不要旋转 180°：纸路径实测值 × 装订方向（与 worker 同口径）。"""
        p = self._printer_profile()
        return manual_duplex.rotate_second_for(
            p.second_rotate_180 if p else True,
            getattr(job, "duplex_mode", "") or self._config.duplex_mode)

    def _admit_stack_entry(self, jobs: list) -> tuple[bool, str, int, bool]:
        """判断这批请求能不能作为新的一单收进当前纸叠。

        返回 (能否, 原因, 估算张数, 是否有页数未知的文件)。
        """
        ok_rot, rotate, rot_reason = self._request_rotate(jobs)
        if not ok_rot:                      # 现在恒为 True（保留分支给未来强约束）
            return False, rot_reason, 0, False
        sheets, unknown = duplex_stack.estimate_jobs_sheets(
            jobs, _count_pages_in_range,
            simplex_of=self._job_simplex_pages,
            pages_of=lambda j: selected_pages(getattr(j, "page_range", "") or "",
                                              int(getattr(j, "page_count", 0) or 0)))
        adm = self._stack.admit(sheets, rotate, unknown)
        if adm.ok:
            return True, "", sheets, unknown
        return False, adm.message(self._stack), sheets, unknown

    def _stack_tray_busy_reason(self) -> str:
        """攒批第 1 趟能不能开打：出纸槽里有没有「刚出来、还没被拿走」的纸。

        为什么必须有这道闸门（2026-11-02 事故）：`_stack_open_for_business()` 只看内部账本
        `_stack.count` —— 账本空就认为出纸槽可用。但上一单（普通打印 / 无障碍补打）刚把纸
        吐进槽里、操作员还没拿走时账本同样是空的 ⇒ 攒批第 1 趟的纸直接盖在它上面，人工
        翻纸时一起翻过去，那几张纸的背面就印上了别人的内容（HN20261102-0003 整单作废）。

        两条判据：① spooler 里还有作业（纸还在出）；② 普通批次刚打完不到
        `STACK_TRAY_SETTLE_SEC`（纸出来了，但未必已被拿走）。
        返回 "" = 可以开打；否则返回给人看的原因（调用方排队 + 定时重试，绝不静默丢单）。
        """
        # 主窗口的打印机名在配置里（`_config.printer_name`），不是 `_printer_name`
        # —— 别照抄 Worker 的属性名，否则非 GUI 构造的窗口会 AttributeError。
        _queue = getattr(getattr(self, "_config", None), "printer_name", "") or ""
        _pending = count_pending_print_jobs(_queue)
        if _pending > 0:
            # 「提前入队」豁免（2026-11-02 用户要求）：攒批下连续打多单时，前面几单的第 1 趟
            # 已经交给 spooler 但纸还在出（`_stack_inflight` 记着），队列里剩下的**全是本叠
            # 自己的作业**——出纸顺序由 spooler 保证，本来就该连着堆进同一个出纸槽，没有
            # "盖在别人纸上"的风险。只有出现 `_pending > 在飞数`（= 混进了外部作业）时才挡。
            _inflight = 0
            try:
                _now = time.time()
                for _seq, _ts in list(getattr(self, "_stack_inflight", {}).items()):
                    if 0 <= _now - float(_ts) < 900.0:
                        _inflight += 1
            except Exception:
                _inflight = 0
            if not (_inflight > 0 and _pending <= _inflight):
                return f"打印队列里还有 {_pending} 个作业（上一单的纸还在出）"
        try:
            _age = time.time() - float(getattr(self, "_last_tray_risk_ts", 0.0) or 0.0)
        except (TypeError, ValueError):
            _age = float(STACK_TRAY_SETTLE_SEC) + 1.0
        if 0 <= _age < STACK_TRAY_SETTLE_SEC:
            return (f"上一单 {int(_age)} 秒前刚打完，纸可能还在出纸槽里"
                    f"（需静默 {int(STACK_TRAY_SETTLE_SEC)} 秒）")
        return ""

    def _start_stack_entry(self, flat_jobs: list, tab_key: str) -> bool:
        """把这一批任务作为**新的一单**打进纸叠（只打第 1 趟）。

        打印机还在打上一单的第 1 趟时，这一单**排队**而不是被拒（2026-10-21 现场 bug）：
        攒批模式的本意就是"多个任务的第 1 趟连续堆进同一叠"，操作员在上一单还没出完纸时
        点第二单是完全正常的动作。旧写法在这里被 `_start_print_worker` 的忙检查硬拒
        （「已有打印任务正在进行」），而且**在忙检查之前**就覆盖/清空了
        `_stack_pending_ctx` —— 上一单打完时主窗口会把它误判成"普通打印批次"，报出
        「全部 0 个任务已完成打印并回报成功」。现在：忙 → 入 `_stack_entry_wait`，
        上一单第 1 趟一结束由 `_drain_stack_entry_queue` 自动接着打。
        """
        ok_rot, rotate, rot_reason = self._request_rotate(flat_jobs)
        if not ok_rot:
            return self._park_print_request(flat_jobs, tab_key, rot_reason)
        if self._stack_flush_worker is not None and self._stack_flush_worker.isRunning():
            # 整叠第 2 趟在飞：出纸槽与进纸盒都被整叠独占（`_stack_gate` 一般已拦，
            # 这里兜底）→ 等整叠打完再放行，不能插进去。
            return self._park_print_request(
                flat_jobs, tab_key, "整叠第 2 趟正在打——打完整叠再排")
        busy_worker = self._worker is not None and self._worker.isRunning()
        if busy_worker or self._print_starting:
            return self._queue_stack_entry(
                flat_jobs, tab_key,
                "上一单的第 1 趟还在打" if busy_worker else "正在启动上一单的打印")
        # 打印机空闲 ≠ 出纸槽干净：上一单的纸可能还在槽里（2026-11-02 事故）⇒ 排队 + 5 秒重试，
        # 不能让本单第 1 趟盖在别人的纸上（本单不丢，操作员不用重复点）。
        _tray = self._stack_tray_busy_reason()
        if _tray:
            _queued = self._queue_stack_entry(flat_jobs, tab_key, _tray)
            if _queued:
                self._stack_entry_retry_timer.start(5000)
            return _queued
        return self._begin_stack_entry(flat_jobs, tab_key, rotate)

    def _queue_stack_entry(self, flat_jobs: list, tab_key: str, reason: str) -> bool:
        """打印机正忙时的"新的一单"：先受理排队，第 1 趟空出来立刻接着打（不丢请求）。"""
        if not flat_jobs:
            return True
        if not self._has_members():
            self._show_no_member_hint()
            return False
        key = tab_key or ""
        for req in self._stack_entry_wait:
            if (req.get("tab_key") or "") == key:
                # 同一标签页重复点：只更新文件清单，不排第二份（否则同一单打两遍）
                req["jobs"] = list(flat_jobs)
                self._log("⏸ 这一单已在排队，等上一单第 1 趟打完自动接着打"
                          "（已按当前文件清单更新，不用重复点）")
                self._refresh_tab_display()
                self._refresh_stack_dialog()
                return True
        self._stack_entry_wait.append({
            "jobs": list(flat_jobs),
            "tab_key": key,
            "reason": f"{reason}，打完自动接着打",
        })
        names = "、".join((j.display_name or os.path.basename(j.file_path or ""))
                          for j in flat_jobs[:3])
        more = f" 等 {len(flat_jobs)} 个文件" if len(flat_jobs) > 3 else ""
        self._log(f"⏸ 攒批排队：{reason} —— 本单等它打完自动接着打（不用重复点）："
                  f"{names}{more}")
        self._sync_stack_button()
        self._refresh_tab_display()   # 按钮「⏳ 已排队」+ 标签页徽标立刻可见
        self._refresh_stack_dialog()
        return True

    def _drain_stack_entry_queue(self):
        """上一单第 1 趟结束、打印机空出来的瞬间：把排队等着的新单接着打。

        只放到"又开始打"或队列空为止（`_stack_busy()` 变 True 即停）。容量/装订方向
        在这里**重新判一次**：排队期间纸叠可能又长高了，放不下的转进 `_stack_wait`
        （等整叠第 2 趟打完再放行），绝不硬塞进叠里。
        """
        _sig_before = [(r.get("tab_key"), id(r)) for r in self._stack_entry_wait]
        guard = 0
        while self._stack_entry_wait and not self._stack_busy() and guard < 50:
            guard += 1
            req = self._stack_entry_wait.pop(0)
            jobs = [j for j in (req.get("jobs") or []) if not getattr(j, "sent", False)]
            # 排队期间操作员可能把文件从标签页里移除了（这一单还没冻结）—— 移除即"别打它"，
            # 不能在标签页里看不见了还照旧印出来（打印前是唯一能收敛的时机）。
            tab = self._config.tabs.get(req.get("tab_key") or "")
            if tab is not None:
                alive = {id(j) for j in (getattr(tab, "jobs", None) or [])}
                kept = [j for j in jobs if id(j) in alive]
                if len(kept) != len(jobs):
                    self._log(f"⏸ 排队的攒批单里有 {len(jobs) - len(kept)} 个文件"
                              f"已从标签页移除，不再打印")
                jobs = kept
            if not jobs:
                continue
            # 打印机空出来了 ≠ 出纸槽干净（2026-11-02 事故）：上一单的纸可能还在槽里，
            # 这时开打第 1 趟会把本单盖在别人的纸上 ⇒ 放回队首，5 秒后再试（本单不丢）。
            _tray = self._stack_tray_busy_reason()
            if _tray:
                self._stack_entry_wait.insert(0, req)
                self._log(f"⏸ 攒批排队：{_tray} —— 5 秒后自动重试（本单不丢）")
                self._stack_entry_retry_timer.start(5000)
                break
            ok, reason, _sheets, _unknown = self._admit_stack_entry(jobs)
            if not ok:
                self._park_print_request(jobs, req.get("tab_key") or None, reason)
                continue
            self._log(f"▶ 上一单第 1 趟结束，接着打排队的攒批单（{len(jobs)} 个文件）")
            if not self._begin_stack_entry(jobs, req.get("tab_key") or "", self._request_rotate(jobs)[1]):
                self._log("⚠ 排队的攒批单启动失败，已移出队列"
                          "（文件还在对应标签页，可重新点「开始打印」）")
                break
        if not self._stack_entry_wait:
            # 队列空了就别再空转（否则 5 秒后还会被定时器白唤醒一次）
            self._stack_entry_retry_timer.stop()
        # 排队可能刚被消费/转走/丢弃 → 按钮与徽标要跟着回到真实状态（别停在「⏳ 已排队」）。
        # 只在队列真的变了时刷：托盘忙时本方法每 5 秒重试一次，无条件刷新会把正在输入的
        # 备注框按旧值回写一遍。
        if [(r.get("tab_key"), id(r)) for r in self._stack_entry_wait] != _sig_before:
            self._refresh_tab_display()

    def _begin_stack_entry(self, flat_jobs: list, tab_key: str, rotate: bool) -> bool:
        """真正启动一单第 1 趟（`_stack_pending_ctx` 只在这里写，失败就地回滚）。"""
        batch_dir = self._stack_batch_dir() or self._new_stack_batch()
        seq = self._stack.next_seq()
        out_pdf = os.path.join(batch_dir, f"entry_{seq:04d}.pdf")

        # 归属/管理员标记在开打前定格（标签页之后可能被删/改名，第 2 趟收尾时要原样回报）
        tab = self._config.tabs.get(tab_key or self._current_tab)
        self._stack_pending_ctx = {
            "tab_key": tab_key or self._current_tab or "",
            "owner_name": (tab.owner_name or "").strip() if tab else "",
            "is_admin_print": bool(tab.is_admin_print) if tab else False,
            "order_id": next((int(getattr(j, "order_id", 0) or 0) for j in flat_jobs
                              if getattr(j, "order_id", 0)), 0),
            "order_number": next((getattr(j, "order_number", "") for j in flat_jobs
                                  if getattr(j, "order_number", "")), ""),
        }
        # 第 1 趟**永远不转**（180° 补偿只针对"翻纸后的那一面"）；这里原本写"第 1 趟旋转 180°"
        # 是错的，会让排查的人以为第 1 趟内容被转过。
        self._log(f"🖐 攒批：本单作为第 {seq} 单开打第 1 趟"
                  f"（第 2 趟{'旋转 180° 补偿' if rotate else '不旋转'}；"
                  f"本叠已有 {self._stack.total_sheets}/{self._stack.capacity} 张）")

        if not self._start_print_worker(flat_jobs, tab_key=tab_key,
                                        stack_entry=(seq, out_pdf, rotate)):
            self._stack_pending_ctx = {}
            return False
        return True

    def _on_stack_entry_planned(self, payload: dict):
        """worker 排好本单页序、即将开打 → 落进纸叠清单并写盘（**打印前**落盘）。"""
        payload = dict(payload or {})
        seq = int(payload.get("seq") or 0)
        ctx = getattr(self, "_stack_pending_ctx", {}) or {}
        items = payload.get("items") or []
        title = ctx.get("order_number") or ""
        if not title:
            names = [it.get("display_name") or "" for it in items[:2]]
            title = "、".join([n for n in names if n]) or f"{len(items)} 个文件"
        if len(items) > 2:
            title += f" 等 {len(items)} 个文件"
        entry = duplex_stack.StackEntry(
            seq=seq,
            title=title,
            tab_key=ctx.get("tab_key", ""),
            order_id=int(ctx.get("order_id") or 0),
            order_number=ctx.get("order_number", ""),
            page_count=int(payload.get("page_count") or 0),
            sheet_count=int(payload.get("sheet_count") or 0),
            state=payload.get("state") or duplex_stack.STATE_PRINTING,
            rotate=bool(payload.get("rotate", True)),
            created_at=duplex_stack.now_text(),
            pdf=payload.get("pdf", ""),
            paper=str(payload.get("paper") or ""),
            first=str(payload.get("first") or duplex_stack.manual_duplex.FIRST_ODD),
            file_plans=list(payload.get("file_plans") or []),
            pass1_pages=list(payload.get("pass1_pages") or []),
            pass2_pages=list(payload.get("pass2_pages") or []),
            tasks=[{
                "task_id": int(it.get("task_id") or 0),
                "order_id": int(it.get("order_id") or 0),
                "owner_name": ctx.get("owner_name", ""),
                "is_admin_print": bool(ctx.get("is_admin_print", False)),
                "copies": int(it.get("copies") or 1),
                "duplex": it.get("duplex") or "off",
                "page_range": it.get("page_range") or "",
                "page_count": int(it.get("page_count") or 0),
                "display_name": it.get("display_name") or "",
                # 2026-11-11：逐份记下路径/页数用的就是这一份 —— 收尾时按它精确找回 job。
                # 以前只有 entry.job_keys（整张单的全部路径），多文件单的每个任务都会命中
                # 同一个 job，剩下的那份永远不置 sent ⇒ 退出时被当成"没打印完"。
                "file_path": it.get("file_path") or "",
            } for it in items],
            job_keys=[(it.get("task_id") or 0, it.get("file_path") or "") for it in items],
        )
        # 第 1 趟实际打出的**原始**张数（含之后被操作员取走的）：入叠这一刻定格。
        # 之后 toggle_taken 会把 sheet_count 收缩成"当前在叠张数"，T/R 对账口径就靠它
        # （账本的 original_sheet_value() 缺省回落 sheet_count，所以要在这里写实）。
        try:
            entry.original_sheet_count = int(payload.get("sheet_count") or 0)
        except (AttributeError, TypeError):
            pass
        self._stack.add(entry)
        duplex_stack.save_manifest(self._stack_batch_dir(), self._stack)
        self._log(f"🖐 攒批第 {seq} 单已入叠：{title} —— {entry.sheet_count} 张纸"
                  f"（整叠 {self._stack.total_sheets}/{self._stack.capacity} 张 / "
                  f"{self._stack.count} 单）")
        # 有新单入叠 ⇒ 纸叠状态实质变了，让列表重新露面（之前"主动收起"到此为止）
        self._stack_list_user_closed = False
        self._sync_stack_button()
        # 立刻给后端发一次保活：本单可能已经被 accept，3 分钟反馈窗口现在就要开始顺延
        self._tick_keepalive(force=True)

    def _on_stack_entry_done(self, seq: int, ok: bool, message: str, sheets: int):
        """本单第 1 趟结束（成功/失败）。失败时整叠页序存疑，只标记、不自动放弃。"""
        entry = self._stack.find(seq)
        if ok:
            # 「提前入队」：作业已交 spooler，纸可能还没出完 → 记在飞清单里。`_stack_tray_busy_reason`
            # 看到"队列里剩的都是本叠自己的第 1 趟"就放行，让下一单立刻接着送。
            try:
                self._stack_inflight[int(seq)] = time.time()
            except Exception:
                pass
        if entry is not None:
            entry.state = duplex_stack.STATE_DONE if ok else duplex_stack.STATE_FAILED
            if not ok:
                entry.note = message
                self._stack.taint(f"第 {seq} 单（{entry.title}）第 1 趟未正常完成：{message}")
            duplex_stack.save_manifest(self._stack_batch_dir(), self._stack)
        self._log(f"  {'✓' if ok else '✗'} 攒批第 {seq} 单第 1 趟：{message}")
        if not ok:
            self._log("⚠ 出纸槽里的纸状态未知（可能只出了一部分）——"
                      "请人工核对后再决定「开始第 2 趟」还是「放弃整叠」")
        self._sync_stack_button()
        self._refresh_stack_dialog()

    def _on_stack_entry_drained(self, seq: int, sheets: int, elapsed: float):
        """本单第 1 趟**物理出纸**完成（「提前入队」模式下由 worker 的守护线程回报）。

        这里只做出纸记账：从在飞清单移除、刷新攒批列表、把出纸队列里排着的下一单接上。
        实测出纸速度样本由 worker 自己发（`duplex_speed_sample`），不在这里重发，
        避免同一趟记两次样本。
        """
        try:
            self._stack_inflight.pop(int(seq), None)
        except Exception:
            pass
        if elapsed > 0:
            self._log(f"  → 攒批第 {seq} 单第 1 趟出纸完成（{sheets} 张，实测 {elapsed:.1f}s）")
        try:
            self._sync_stack_button()
            self._refresh_stack_dialog()
        except Exception:
            pass
        # 出纸完了 ⇒ 队列里下一单可以立刻接着送（本叠自己的第 1 趟本来就该连着堆）。
        try:
            self._drain_stack_entry_queue()
        except Exception:
            pass

    def _refresh_stack_dialog(self):
        """按当前纸叠状态刷新**攒批列表**（切第 1 趟/第 2 趟结束后都走这里）。"""
        self._refresh_stack_queue()

    def _on_stack_announce(self, text: str):
        """接住 worker 的「本单第 1 趟开打」播报 —— **只刷列表 + 记日志，不弹窗、不计时**。

        2026-10-20 用户要求：攒批第 1 趟不该再借「手动双面」那个窗（它一出现就在跑第 1 趟
        计时/预估），也不该弹出来打断操作。第 1 趟的进度在主窗口进度条与攒批列表里看；
        第 2 趟由列表的「▶ 开始打印第 2 趟」+ 数纸对话框发起。
        """
        try:
            self._log(f"🖐 攒批第 1 趟开打：{text}")
        except Exception:
            pass
        self._refresh_stack_queue()

    # ── 攒批队列窗（账本可视化 / 撤走-放回 / 落机对账）────────────────────────────

    def _stack_present_sheets(self) -> int:
        """当前在叠张数（= 第 2 趟要送的纸数）。"""
        return _stack_present_sheet_count(getattr(self, "_stack", None))

    def _stack_original_sheets(self) -> int:
        """第 1 趟实际打出的原始张数（含之后被取走的）。"""
        return _stack_original_sheet_count(getattr(self, "_stack", None))

    def _stack_taken_sheets(self) -> int:
        """已被操作员取走、不再计入第 2 趟的张数（T − M）。"""
        return max(0, self._stack_original_sheets() - self._stack_present_sheets())

    def _stack_active_count(self) -> int:
        """还有在叠文件计划的单数（整单被取走的不算）。"""
        fn = getattr(self._stack, "active_entries", None)
        if callable(fn):
            try:
                return len(fn())
            except Exception:
                pass
        return self._stack.count

    def _stack_second_pass_slots(self) -> int:
        """第 2 趟实际要送的纸数（撤走项已被账本剔除）。算不出来时 -1（当"未知"）。"""
        try:
            return len(self._stack.build_plan().pass_slots(2))
        except Exception as e:
            logger.debug(f"攒批第 2 趟槽位计算失败（按未知处理）: {e}")
            return -1

    def _ensure_stack_queue_dialog(self) -> StackQueueDialog:
        dlg = getattr(self, "_stack_queue_dialog", None)
        if dlg is None:
            # 不传 parent：本窗必须是独立顶层窗（见 _make_resident_tool_window）
            dlg = StackQueueDialog()
            dlg.toggle_requested.connect(self._on_stack_taken_toggle)
            dlg.toggle_many_requested.connect(self._on_stack_taken_toggle_many)
            dlg.start_second_requested.connect(self._on_stack_flush)
            # 用 lambda 转发：_on_stack_abandon 多了一个 interactive 参数（默认 True），
            # 零参信号直接连到带默认值的方法上虽然多数情况能跑，但别依赖 PySide 的签名推断。
            dlg.abandon_requested.connect(lambda *_: self._on_stack_abandon())
            dlg.refresh_requested.connect(self._refresh_stack_queue)
            dlg.close_requested.connect(self._on_stack_list_close_requested)
            # 打印列表的行级操作（上移 / 置顶 / 移出队列 / 继续队列），2026-11-23
            dlg.queue_action_requested.connect(self._on_queue_action)
            self._stack_queue_dialog = dlg
        return dlg

    def _show_stack_queue_dialog(self, dlg: StackQueueDialog, activate: bool = True):
        """把攒批列表立到最前（非模态：不挡主界面，操作员可以一边看一边搬纸）。

        activate=False：只让它出现，不抢焦点/不抬到最前（攒批模式开启时**常驻**自动出现
        用这个 —— 不能因为开个开关就把正在编辑的表格抢走焦点）。
        """
        try:
            if dlg.isMinimized():
                dlg.showNormal()
            else:
                dlg.show()
            self._place_resident_window(dlg)
            _fit_resident_window_on_screen(dlg)      # 已被拖到够不着的位置 ⇒ 下次显示拉回来
            if activate:
                dlg.raise_()
                dlg.activateWindow()
        except Exception:
            pass

    def _stack_now_printing_text(self) -> str:
        """列表标题里那句「现在在打什么」（攒批列表常驻，操作员一眼要看到进度）。"""
        try:
            flush = getattr(self, "_stack_flush_worker", None)
            if flush is not None and flush.isRunning():
                return "正在打整叠第 2 趟"
            w = getattr(self, "_worker", None)
            if w is not None and w.isRunning() and getattr(w, "_stack_mode", False):
                n = len(getattr(self, "_stack_entry_wait", None) or [])
                return ("正在打某单的第 1 趟"
                        + (f"（后面还有 {n} 单等着接着打）" if n else ""))
            if getattr(self, "_stack_entry_wait", None):
                return f"{len(self._stack_entry_wait)} 个请求等上一单第 1 趟打完接着打"
            if getattr(self, "_stack_wait", None):
                return f"{len(self._stack_wait)} 个请求在排队等这一叠打完"
        except Exception as e:      # 定时器/半初始化环境都要能安全调用
            logger.debug(f"攒批列表进度文案失败: {e}")
        return ""

    def _refresh_stack_queue(self):
        """刷新常驻攒批列表（存在才刷；**不**抢焦点、不强制弹出）。"""
        dlg = getattr(self, "_stack_queue_dialog", None)
        if dlg is None:
            return
        try:
            # 右栏「等待打印」两来源：① 等整叠第 2 趟打完才放行的 `_stack_wait`；
            # ② 已接单、等上一单第 1 趟一结束就自动接着打的 `_stack_entry_wait`。
            wait_requests = (list(getattr(self, "_stack_entry_wait", []) or [])
                             + list(getattr(self, "_stack_wait", []) or []))
            dlg.render(self._stack, busy=self._stack_busy(),
                       wait_requests=wait_requests,
                       printing_text=self._stack_now_printing_text(),
                       # 只影响展示：攒批此刻有没有意义（决定这块窗自称「攒批列表」还是
                       # 只剩「打印列表」，以及左右两栏/动纸按钮要不要出现）。
                       stack_mode=self._stack_mode_on(),
                       stack_applicable=self._stack_applicable())
        except Exception as e:      # 定时器/半初始化环境都要能安全调用
            logger.debug(f"攒批列表刷新失败: {type(e).__name__}: {e}")
        # 第三块「本机队列」跟着一起刷（同一份窗口、同一个 2 秒心跳；不新起定时器）
        self._sync_local_queue()

    # ── 本机队列（StackQueueDialog 第三块）：主窗口组装纯数据 → `set_local_queue` ──
    # 口径：**队列内容只在这里组装**，对话框不摸 MainWindow 的任何状态（与
    # `_sync_stack_button` / `StackQueueDialog.render` 同一分工）。2 秒心跳
    # `_stack_state_tick()` 调用 `_sync_local_queue()`，内容没变时对话框内部早退不重建。

    def _local_queue_source(self, jobs) -> str:
        """这批任务的来源：预约 / 云端自动 / 本机点击（按 job 上的归属字段判定）。"""
        jobs = list(jobs or [])
        sched = getattr(self, "_scheduled_orders", None) or {}
        for j in jobs:
            try:
                oid = int(getattr(j, "order_id", 0) or 0)
            except Exception:
                oid = 0
            if oid and oid in sched:
                return "预约"
        for j in jobs:
            try:
                if int(getattr(j, "task_id", 0) or 0) > 0:
                    return "云端自动"
            except Exception:
                pass
        return "本机点击"

    def _local_queue_content(self, jobs) -> str:
        """「内容」列：单个文件给文件名，多个给「N 个文件」。"""
        jobs = list(jobs or [])
        if not jobs:
            return "—"
        if len(jobs) > 1:
            return f"{len(jobs)} 个文件"
        j = jobs[0]
        name = (getattr(j, "display_name", "")
                or os.path.basename(getattr(j, "file_path", "") or ""))
        return name or "1 个文件"

    def _local_queue_sheets(self, jobs) -> tuple:
        """(张数, 显示文本) —— 张数走 duplex_stack 的唯一估算口径。

        页数未知（云端 Word 还没分析出来 / 刚加进列表还没转完）时返回 `≈N`，
        一个张数都算不出来时给「—」。
        """
        try:
            sheets, unknown = duplex_stack.estimate_jobs_sheets(
                list(jobs or []), _count_pages_in_range,
                simplex_of=self._job_simplex_pages,
                pages_of=lambda j: selected_pages(getattr(j, "page_range", "") or "",
                                                  int(getattr(j, "page_count", 0) or 0)))
        except Exception:
            return 0, "—"
        sheets = int(sheets or 0)
        if sheets <= 0:
            return 0, "—"
        return sheets, (f"≈{sheets}" if unknown else str(sheets))

    def _local_queue_speed(self) -> tuple:
        """(启动秒, 每张纸秒) —— 与手动双面窗/闸门同一个两参数速度模型。"""
        try:
            prof = self._printer_profile()
            samples = getattr(prof, "speed_samples", None)
        except Exception:
            samples = None
        return fit_print_speed(samples)

    def _local_queue_eta_text(self, secs: float) -> str:
        """把「还要多少秒」折成 `03:20 · 14:32`；算不出来就给「—」。"""
        try:
            secs = float(secs)
        except Exception:
            return "—"
        if secs <= 0:
            return "—"
        try:
            when = datetime.now() + timedelta(seconds=secs)
            return f"{format_duration(secs)} · {when.strftime('%H:%M')}"
        except Exception:
            return "—"

    def _local_queue_rows(self) -> list:
        """「本机队列」的全部行（纯数据，对话框只管画）。

        顺序 = **进行中在前、等待中在后**（操作员先看"现在在打什么"）。数据源全是主窗口
        自己的状态，不新开定时器、不碰对话框：
          · 整叠第 2 趟在飞 → `_stack_flush_worker`；
          · 在飞的批次 → `_worker`（手动双面用 `_pass_state` 区分两趟，翻纸等待算**进行中**）；
          · 打完第 1 趟、等人工翻纸的纸叠 → `_stack.entries` + 无 worker；
          · 等待中 → `_stack_entry_wait`（等上一单第 1 趟）/ `_stack_wait`（等纸叠打完）/
            `_auto_print_retry`（补打）/ `_scheduled_orders`（预约未到点）。
        """
        rows: list = []
        a, b = self._local_queue_speed()

        def _eta_of(sheets: int) -> float:
            return (a + b * sheets) if sheets > 0 else 0.0

        # ── ① 进行中：整叠第 2 趟 ──
        flush = getattr(self, "_stack_flush_worker", None)
        flush_running = False
        try:
            flush_running = bool(flush is not None and flush.isRunning())
        except Exception:
            flush_running = False
        stack = getattr(self, "_stack", None)
        entries = list(getattr(stack, "entries", None) or [])
        if flush_running:
            present = _stack_present_sheet_count(stack) if entries else 0
            rows.append({
                "state": "第 2 趟进行中", "source": "本机点击",
                "content": (f"整叠 {len(entries)} 单 / {present} 张纸（翻完纸打第 2 趟）"
                            if entries else "整叠第 2 趟"),
                "sheets": str(present) if present else "—",
                "eta": self._local_queue_eta_text(_eta_of(present)),
                "active": True,
            })

        # ── ② 进行中：在飞的批次（普通 / 攒批第 1 趟 / 手动双面两趟）──
        w = getattr(self, "_worker", None)
        worker_running = False
        try:
            worker_running = bool(w is not None and w.isRunning())
        except Exception:
            worker_running = False
        worker_sheets = 0
        if worker_running:
            jobs = list(getattr(w, "_jobs", None) or [])
            worker_sheets, sheets_text = self._local_queue_sheets(jobs)
            pass_state = str(getattr(w, "_pass_state", "") or "")
            if bool(getattr(w, "_stack_mode", False)):
                state = "第 1 趟进行中（攒批）"
            elif pass_state:
                state = pass_state          # 第 1 趟进行中 / 等待翻纸 / 第 2 趟进行中
            else:
                state = "进行中"
            rows.append({
                "state": state, "source": self._local_queue_source(jobs),
                "content": self._local_queue_content(jobs),
                "sheets": sheets_text,
                # 手动双面的「等待翻纸」要人动手，估时没有意义
                "eta": ("—" if state == "等待翻纸"
                        else self._local_queue_eta_text(_eta_of(worker_sheets))),
                "active": True,
            })

        # ── ③ 进行中：第 1 趟打完、纸叠在等人工翻纸（翻纸等待态算进行中）──
        if entries and not flush_running and not worker_running:
            present = _stack_present_sheet_count(stack)
            rows.append({
                "state": "等待翻纸",
                "source": self._local_queue_source(
                    [j for e in entries for j in (getattr(e, "jobs", None) or [])]),
                "content": f"整叠 {len(entries)} 单 / {present} 张纸（翻纸后打第 2 趟）",
                "sheets": str(present) if present else "—",
                "eta": "—",
                "active": True,
            })

        # ── ④ 等待中：本机排队（攒批第 1 趟排队 / 等纸叠打完 / 补打 / 预约）──
        running_secs = _eta_of(worker_sheets)
        if flush_running:
            running_secs += _eta_of(_stack_present_sheet_count(stack) if entries else 0)

        def _add_waiting(state: str, jobs, sheets_text=None, source: str = "",
                         content: str = "", eta_override: str = "",
                         queue_id: int = 0, resume: bool = False) -> None:
            nonlocal running_secs
            sheets, stext = self._local_queue_sheets(jobs)
            if sheets_text is not None:
                stext = sheets_text
                sheets = 0
            running_secs += _eta_of(sheets)
            rows.append({
                "state": state,
                "source": source or self._local_queue_source(jobs),
                "content": content or self._local_queue_content(jobs),
                "sheets": stext,
                "eta": eta_override or self._local_queue_eta_text(running_secs),
                "active": False,
                # 只有「本机手工批次」的排队行带 id（对话框据此决定哪几行能删/能前移）
                "queue_id": int(queue_id or 0) or None,
                "resume": bool(resume),
            })

        # ── ③b 排队中：本机手工「开始打印」的批次（2026-11-23 用户需求）──
        # 排在 ④ 其他等待之前 —— 它们是操作员亲手排的、马上就会开打的那几批。
        for i, it in enumerate(list(getattr(self, "_print_queue", None) or [])):
            _jobs = list(it.get("jobs") or [])
            _resume = bool(it.get("resume"))
            _add_waiting(
                f"排队中（第 {i + 1} 位）" + ("· 待确认" if _resume else ""),
                _jobs, source="本机点击",
                content=(self._local_queue_content(_jobs)
                         + ("（等操作员点「▶ 继续队列」）" if _resume else "")),
                queue_id=int(it.get("id") or 0),
                resume=_resume,
            )

        for req in (getattr(self, "_stack_entry_wait", None) or []):
            _add_waiting("等待中", req.get("jobs"))
        for req in (getattr(self, "_stack_wait", None) or []):
            _add_waiting("等待中", req.get("jobs"))
        for item in (getattr(self, "_auto_print_retry", None) or []):
            tids = list(item.get("task_ids") or [])
            _add_waiting(
                "等待中（补打）", [], sheets_text="—", source="云端自动",
                content=(f"订单 #{item.get('order_id', '?')} · {len(tids)} 个文件"
                         if tids else f"订单 #{item.get('order_id', '?')}"))
        _now_ts = int(time.time())
        for oid, st in (getattr(self, "_scheduled_orders", None) or {}).items():
            try:
                if st.get("printed"):
                    continue
                n_files = len(st.get("ready") or {}) + len(st.get("pending") or {})
                ts = int(st.get("target_ts") or 0)
                if ts > 0:
                    _left = ts - _now_ts
                    _when = datetime.fromtimestamp(ts).strftime("%H:%M")
                    if _left > 0:
                        _mm, _ss = divmod(_left, 60)
                        _hh, _mm = divmod(_mm, 60)
                        _span = (f"{_hh} 小时 {_mm} 分" if _hh else
                                 (f"{_mm} 分 {_ss} 秒" if _mm else f"{_ss} 秒"))
                        eta = f"预约 {_when}（还剩 {_span}）"
                    else:
                        eta = f"预约 {_when}（已到点）"
                else:
                    eta = "—"
                tab_key = st.get("tab_key")
                if tab_key and (worker_running or flush_running):
                    continue        # 已经在打了：由上面「进行中」那几行显示
                state = "等待中（预约）" if not tab_key else "等待中（预约·已建页）"
            except Exception:
                continue
            rows.append({
                "state": state, "source": "预约",
                "content": f"预约单 #{oid} · {n_files} 个文件",
                "sheets": "—", "eta": eta, "active": False,
            })
        return rows

    def _local_queue_counts(self) -> tuple:
        """(进行中, 等待中) —— 底栏读数与窗口可见性共用同一个口径。"""
        try:
            rows = self._local_queue_rows()
        except Exception as e:
            logger.debug(f"本机队列统计失败: {type(e).__name__}: {e}")
            return 0, 0
        active = sum(1 for r in rows if r.get("active"))
        return active, len(rows) - active

    def _sync_local_queue(self):
        """把「本机队列」推给常驻窗（空 ⇒ 整块隐藏；不新建窗口）。"""
        try:
            rows = self._local_queue_rows()
            dlg = getattr(self, "_stack_queue_dialog", None)
            if dlg is None:
                if not rows:
                    return              # 空闲：连锁窗都不必造
                dlg = self._ensure_stack_queue_dialog()
            dlg.set_local_queue(rows)
        except Exception as e:      # 定时器路径绝不能抛
            logger.debug(f"本机队列刷新失败: {type(e).__name__}: {e}")

    def _print_list_auto_show(self) -> bool:
        """「🖨 打印列表」窗口是否自动弹出（主界面「🖨 打印列表自动弹出」开关）。

        默认 True ⇒ 与 2026-11 之前完全一致（有纸叠 / 有任务在打时自己出现）。
        用户关掉后只禁「自动出现」这一件事：窗口仍可点底部入口手动打开，
        空闲后也仍然自动收起；不参与打印 / 攒批 / 排队任何闸门。
        """
        return bool(getattr(self._config, "print_list_auto_show", True))

    def _on_print_list_auto_toggled(self, checked: bool):
        """主界面「🖨 打印列表自动弹出」开关：纯显示偏好，当场生效并落盘。"""
        want = bool(checked)
        self._config.print_list_auto_show = want
        self._save_config()
        # 这是**明示**操作：把"操作员主动收起"的标记清掉，让下面的裁决立刻按新设置生效
        # （否则重新打开开关后，还得等下一次状态变化窗口才回来）。
        self._stack_list_user_closed = False
        if want:
            self._log("🖨 打印列表：已开启自动弹出（有任务 / 纸叠时自己出现）")
        else:
            dlg = getattr(self, "_stack_queue_dialog", None)
            if dlg is not None and dlg.isVisible():
                dlg.hide()              # 当场收起：开关的反馈必须立刻可见
            self._log("🖨 打印列表：已关闭自动弹出 —— 要看队列时点底部"
                      "「🖨 打印中 N · 排队 M」或「🖐 攒批 …」打开")
        self._sync_stack_list_visible()

    def _sync_stack_list_visible(self):
        """攒批模式开启 ⇒ 攒批列表**常驻**（2026-10-20 用户要求）；关闭 ⇒ 收起。

        两条额外口径（2026-10-21 用户提问后补）：
          · **只要还有没打第 2 趟的纸叠，窗口就必须在场** —— 即使攒批模式刚被关掉
            （纸还在出纸槽里、订单还是半成品，让人看不见只会被彻底忘掉）；
          · 操作员**主动**关掉的窗口不在这里强行弹回来（`_stack_list_user_closed`）——
            旧写法每次 `_sync_stack_button()` 都会把它重新 show 出来，"关闭"形同虚设；
            点底部 🖐、切开关、有新单入叠时清标记（那些场景确实该让它出现）。

        第三条（2026-11 用户需求）：主界面「🖨 打印列表自动弹出」关掉 ⇒ 本方法**绝不**
        主动 show，只保留"没内容了自动收起"；窗口显隐交给操作员（底部
        「🖨 打印中 N · 排队 M」/「🖐 攒批 …」是手动入口）。开着（默认）时与旧行为一致。
        """
        dlg = getattr(self, "_stack_queue_dialog", None)
        mode_on = self._stack_mode_on()
        has_entries = bool(getattr(getattr(self, "_stack", None), "entries", None))
        # 「本机队列」有内容时窗口也要在场（2026-10-30 用户要求）：自动双面机型上
        # `_stack_applicable()` 恒 False、纸叠永远为空，攒批那一套根本不会出现 ——
        # 可"打印机忙时第二个/第三个任务要有总体队列"恰恰主要是自动双面机的场景。
        try:
            has_local = bool(self._local_queue_rows())
        except Exception:
            has_local = False
        # 「🖨 打印列表自动弹出」关掉 ⇒ 绝不主动 show（用户 2026-11：每次打印都弹一下很烦）。
        # 只留"没内容了自动收起"；已经手动打开着的窗口照旧实时刷新（内容不能停在旧状态）。
        if not self._print_list_auto_show():
            if not mode_on and not has_entries and not has_local:
                if dlg is not None and dlg.isVisible():
                    dlg.hide()
                return
            if dlg is not None and dlg.isVisible():
                self._refresh_stack_queue()
            return
        if not mode_on and not has_entries and not has_local:
            if dlg is not None and dlg.isVisible():
                dlg.hide()
            return
        if not has_entries and not has_local and not self._stack_applicable():
            return
        dlg = self._ensure_stack_queue_dialog()
        self._refresh_stack_queue()
        if getattr(self, "_stack_list_user_closed", False):
            return                    # 操作员主动收起的：不抢着弹回来
        if not dlg.isVisible():
            self._show_stack_queue_dialog(dlg, activate=False)

    def _on_stack_taken_toggle(self, seq: int, plan_index: int, taken: bool):
        """队列窗的「✓ 我已取走 / ↩ 放回」：**账本裁决** → 落盘清单 → 刷新按钮与窗口。

        为什么不由界面自己判断：撤走一张第 2 趟还要内容的纸，进纸盒就少一张，整叠第 2 趟
        的逆序配对整体前移 ⇒ 每一张的背面都串到别的页上。这个闸门只能由账本按文件计划算
        （`toggle_taken` 会拒绝并给出原因），界面照单执行 + 如实显示原因。
        """
        stack = getattr(self, "_stack", None)
        if stack is None or not getattr(stack, "entries", None):
            return
        verb = "取走" if taken else "放回"
        if self._stack_busy():
            reason = "打印机正在打（第 1 趟 / 整叠第 2 趟）—— 打完再改计划"
            self._log(f"⚠ 不能{verb}：{reason}")
            QMessageBox.warning(self, "攒批队列", f"不能{verb}：{reason}")
            self._refresh_stack_queue()
            return
        fn = getattr(stack, "toggle_taken", None)
        if not callable(fn):
            reason = "当前账本版本不支持撤走（duplex_stack.toggle_taken 缺失）"
            self._log(f"⚠ 不能{verb}：{reason}")
            QMessageBox.warning(self, "攒批队列", f"不能{verb}：{reason}")
            self._refresh_stack_queue()
            return
        try:
            ok, reason = fn(int(seq), int(plan_index), bool(taken))
        except Exception as e:
            ok, reason = False, f"{type(e).__name__}: {e}"
        if not ok:
            self._log(f"⚠ 第 {seq} 单不能{verb}：{reason}")
            QMessageBox.warning(self, "攒批队列",
                                f"第 {seq} 单不能{verb}：\n\n{reason}")
            self._refresh_stack_queue()
            return
        # **立即落盘**：撤走/放回是"纸还在不在"的唯一真相，崩溃续打时必须带上
        bdir = self._stack_batch_dir()
        if bdir:
            duplex_stack.save_manifest(bdir, self._stack)
        self._log(f"🖐 {verb}：第 {seq} 单的第 {int(plan_index) + 1} 个文件 —— "
                  f"第 2 趟要送 {self._stack_present_sheets()} 张纸"
                  f"（第 1 趟共 {self._stack_original_sheets()} 张，"
                  f"已取走 {self._stack_taken_sheets()} 张）")
        self._sync_stack_button()        # 内含队列窗刷新
        self._refresh_stack_queue()

    def _on_stack_taken_toggle_many(self, changes):
        """同上，但一次处理整片选区（2026-11-12：左栏支持拖动多选后，「✓ 我已取走」要对
        选中的所有「第 2 趟无内容」文件生效）。

        与单条版的差别只在**收口**：判定/落盘/日志/重绘各只做一次，告警最多弹一个框。
        账本裁决（`duplex_stack.toggle_taken`）照旧逐个走 —— 一张纸一张纸地改，
        账本自己的拒绝理由一条都不吞，只是汇总成一句告诉操作员哪些没成。
        """
        stack = getattr(self, "_stack", None)
        if stack is None or not getattr(stack, "entries", None):
            return
        pairs = []
        for item in (changes or []):
            try:
                seq, idx, taken = item
                pairs.append((int(seq), int(idx), bool(taken)))
            except Exception:
                continue
        if not pairs:
            return
        verb = "取走" if any(t for _, _, t in pairs) else "放回"
        fn = getattr(stack, "toggle_taken", None)
        if self._stack_busy() or not callable(fn):
            reason = ("打印机正在打（第 1 趟 / 整叠第 2 趟）—— 打完再改计划"
                      if self._stack_busy() else
                      "当前账本版本不支持撤走（duplex_stack.toggle_taken 缺失）")
            self._log(f"⚠ 不能批量{verb}：{reason}")
            QMessageBox.warning(self, "攒批队列", f"不能批量{verb}：{reason}")
            self._refresh_stack_queue()
            return
        ok_n, fails = 0, []
        for seq, idx, taken in pairs:
            try:
                ok, why = fn(seq, idx, taken)
            except Exception as e:
                ok, why = False, f"{type(e).__name__}: {e}"
            if ok:
                ok_n += 1
            else:
                fails.append(f"第 {seq} 单的第 {idx + 1} 个文件：{why}")
        if ok_n:
            # **立即落盘**：撤走/放回是"纸还在不在"的唯一真相，崩溃续打时必须带上
            bdir = self._stack_batch_dir()
            if bdir:
                duplex_stack.save_manifest(bdir, self._stack)
            self._log(f"🖐 批量{verb} {ok_n} 份文件"
                      + (f"（{len(fails)} 份被账本拒绝）" if fails else "")
                      + f" —— 第 2 趟要送 {self._stack_present_sheets()} 张纸"
                      f"（第 1 趟共 {self._stack_original_sheets()} 张，"
                      f"已取走 {self._stack_taken_sheets()} 张）")
        self._sync_stack_button()        # 内含队列窗刷新
        self._refresh_stack_queue()
        if fails:
            more = f"\n… 另有 {len(fails) - 3} 份" if len(fails) > 3 else ""
            QMessageBox.warning(self, "攒批队列",
                                f"有 {len(fails)} 份没能{verb}：\n\n"
                                + "\n".join(fails[:3]) + more)

    def _stack_reconcile_gate(self) -> bool:
        """落机对账闸门：开打第 2 趟**之前**让人数够进纸盒里的纸。

        物理事实：出纸槽 face-down、后出的纸在上面；整叠不翻面搬回进纸盒后，进纸盒从
        **最上面**取纸 ⇒ 第 2 趟取纸顺序 = 第 1 趟印刷顺序的逆序。**少一张/多一张，后面
        每一张的背面都会串到别的页上**（整叠错位）—— 所以张数必须由人确认，不能默认相信
        "纸还在那儿"，更不能拿老计划直接开打。

        返回 False = 用户取消（不打第 2 趟，纸叠原样保留、任务继续挂着，不会误报成功）。
        """
        present = self._stack_present_sheets()
        original = self._stack_original_sheets()
        taken = max(0, original - present)
        active = self._stack_active_count()
        text = (f"<b>请数清楚进纸盒里现在有多少张纸：应是 {present} 张</b>"
                f"（第 1 趟共 {original} 张 − 已取走 {taken} 张）。\n\n")
        if taken:
            text += (f"已登记取走 {taken} 张：这些纸不要放进进纸盒"
                     f"（它们已是成品，不在第 2 趟的送纸计划里）。\n\n")
        text += ("⚠ 少一张/多一张都会让整叠错位：整叠的第 2 趟按逆序配对，进纸盒里张数不对，"
                 "后面每一张的背面都会串到别的页上。\n\n")
        text += (f"本叠 {self._stack.count} 单"
                 + (f"（其中 {self._stack.count - active} 单已全部取走）"
                    if active < self._stack.count else "")
                 + "：\n" + "\n".join(self._stack.describe_lines())
                 + "\n\n点「是」= 继续打印整叠的第 2 趟；点「否」= 取消（不出纸，纸叠原样保留）。")
        reply = QMessageBox.question(self, "开始打印第 2 趟：先数清楚纸数", text,
                                     QMessageBox.Yes | QMessageBox.No, QMessageBox.No)
        if reply != QMessageBox.Yes:
            self._log(f"🛑 第 2 趟已取消（未确认进纸盒里的 {present} 张纸）—— 纸叠原样保留，"
                      f"任务继续挂着（不会误报完成）")
            return False
        self._log(f"✓ 已核对进纸盒：{present} 张（第 1 趟共 {original} 张 − 已取走 {taken} 张）")
        return True

    def _finish_empty_stack_second_pass(self):
        """第 2 趟**无内容**（整叠的纸都被取走 / 全是单面成品）→ 不启动打印循环，直接收尾。

        ⚠ 只有"第 2 趟无内容"才能走这里：还有内容的单绝不能跳过第 2 趟（那等于把半成品
        当成品收钱）。因此调用方已用 present_sheet_count==0 / build_plan() 槽位==0 双判。

        逐单判成品（第 1 趟失败的绝不当成品）**不在本方法里做**，而是统一在
        `_on_stack_flush_done` 里判 —— 那里是整叠唯一的收尾落点，口径只此一处。
        """
        entries = list(self._stack.entries)
        self._log(f"🖐 第 2 趟无内容：{len(entries)} 单没有背面要打 / 纸已被取走"
                  f" —— 不打印、不抽纸，直接收尾")
        self._stack_flush_snapshot = entries
        self._on_stack_flush_done(True, "第 2 趟无内容（没有背面要打，不出纸）", 0)

    def _on_stack_flush(self):
        """人工确认已把整叠搬回进纸盒 → 打整个纸叠的第 2 趟。"""
        if self._stack_flush_worker is not None and self._stack_flush_worker.isRunning():
            return                      # 已经在打：窗口归 worker 管，别动它
        if self._stack_busy():
            self._log("⚠ 打印机正在忙（还有第 1 趟在打），等它结束再打第 2 趟")
            self._refresh_stack_queue()   # 列表按钮回到可点状态（别停在假的"打印中"）
            return
        if not self._stack.entries:
            self._log("🖐 纸叠是空的（没有待打第 2 趟的单），第 2 趟不启动")
            self._refresh_stack_queue()
            return
        present = self._stack_present_sheets()
        slots = self._stack_second_pass_slots()
        if present <= 0 or slots == 0:
            # 第 2 趟无内容（整叠全是单面成品 / 含内容的项已被裁掉）：**根本不启动打印循环**
            # —— 否则只会白抽一遍纸，而且 done 回调会把成品当半成品。
            self._finish_empty_stack_second_pass()
            return
        # L2-5：口径对账 —— 「出纸槽占用数 present」必须等于「第 2 趟实际要送的槽位 slots」。
        # present_sheet_count 把第 1 趟失败的单也算在内（duplex_stack.py:744-771 不排除
        # STATE_FAILED），而 build_plan() 只送 active 单的背面（duplex_stack.py:892-935
        # 跳过 STATE_FAILED）⇒ 有失败单时 present > slots：进纸盒里到底几张、哪几张属于
        # 这叠无法确认，继续打就是整叠错位（第 2 趟打到别人的纸 / 漏页）。这里必须拦，
        # 不能只告警继续 —— 错位的纸是物理损失，没有"事后对账"能补回来。
        if slots > 0 and present != slots:
            _failed_n = sum(1 for e in self._stack.entries
                            if str(getattr(e, "state", "") or "") == duplex_stack.STATE_FAILED)
            _manifest = duplex_stack.manifest_path(self._stack_batch_dir())
            self._log(f"🛑 拒绝启动整叠第 2 趟：口径对不上 —— 出纸槽占用 {present} 张"
                      f"（含第 1 趟失败 {_failed_n} 单），但第 2 趟只该送 {slots} 张；"
                      f"进纸盒里到底有几张无法确认，先人工核对清单：{_manifest}")
            QMessageBox.warning(
                self, "第 2 趟页数对不上，已拒绝启动",
                f"出纸槽按台账应有 {present} 张（含第 1 趟失败 {_failed_n} 单的纸），\n"
                f"但第 2 趟只该送 {slots} 张 —— 两者不一致，说明有单的第 1 趟没打全。\n\n"
                f"继续打会整叠错位（第 2 趟打到别人的纸或漏页），所以这次不启动。\n"
                f"请先人工核对出纸槽里的纸；必要时用「⚠ 半成品补救」整单重打。\n\n"
                f"清单：{_manifest}")
            self._refresh_stack_queue()
            return
        # 落机对账闸门：启动 worker **之前**必须确认进纸盒里就是这 M 张（见方法注释）
        if not self._stack_reconcile_gate():
            self._refresh_stack_queue()   # 点了「否」= 这次不打，纸叠原样保留、按钮照旧可用
            return
        bdir = self._stack_batch_dir()
        self._log(f"▶ 开始打整叠第 2 趟：{self._stack.count} 单 / "
                  f"{present} 张纸（第 1 趟共 {self._stack_original_sheets()} 张，"
                  f"已取走 {self._stack_taken_sheets()} 张；"
                  f"{'长边旋转 180° 补偿' if self._stack.rotate else '短边不旋转'}）")
        # 冻结本次要收尾的整叠：第 2 趟期间即使有别的 entry 混进 _stack.entries，
        # 也不会被 _on_stack_flush_done 当成成品一起收尾（半成品当成品 = 白收钱 + 账目错）
        self._stack_flush_snapshot = list(self._stack.entries)
        # 整叠第 2 趟物理上只有一个 DEVMODE：各单第 1 趟的纸张**全部一致**才沿用它，
        # 混合/未知一律走驱动默认纸（各单的 paper 由 `_print_stack_pass1` 按
        # "整单是否全是表格/图片"写进清单，见 `PrintWorker._paper_for`）。
        _papers = {str(getattr(e, "paper", "") or "") for e in self._stack.entries}
        _mixed_papers = len(_papers) > 1
        _flush_paper = _papers.pop() if len(_papers) == 1 else ""
        if _mixed_papers:
            self._log("⚠ 整叠各单第 1 趟的纸张不一致（表格/图片与 Word/PDF 混排）"
                      " —— 第 2 趟按驱动默认纸打印，请确认纸盒里是同一规格的纸")
        w = DuplexFlushWorker(self._stack, bdir, self._config.printer_name,
                              dpi=self._config.render_dpi)
        # 纸张大小用属性赋值而不是构造关键字，因为验收脚本里的 DuplexFlushWorker 桩
        # 只认 (stack, batch_dir, printer_name, dpi)；真实类在 __init__ 里总会建好
        # self._paper（默认 "" = 沿用打印机默认纸）。缩放同理：整叠第 2 趟必须与各单
        # 第 1 趟同一套缩放（正反面一张缩、一张不缩 ⇒ 页面对不齐）。
        if hasattr(w, "_paper"):
            w._paper = _flush_paper
        if hasattr(w, "_scale_mode"):
            w._scale_mode, w._scale_percent = self._config.print_scale()
        w.progress.connect(self._on_progress)
        w.log_message.connect(self._log)
        w.done.connect(self._on_stack_flush_done)
        self._stack_flush_worker = w
        self._progress_bar.setValue(0)
        # L2-2：第 2 趟开打**之前**落 inflight 痕迹并落盘 —— 顺序不能反（先 start 再落盘
        # 的话"start 之后、落盘之前"被强杀就丢掉痕迹，重启仍会整叠重打 = 重复出纸）。
        try:
            self._stack.mark_pass2_inflight()
            duplex_stack.save_manifest(bdir, self._stack)
        except Exception as _e_inf:
            self._log(f"⚠ 第 2 趟 inflight 痕迹落盘失败（{type(_e_inf).__name__}: {_e_inf}）"
                      " —— 崩溃后无法识别「上次第 2 趟可能只打了一半」，请留意")
        w.start()
        self._refresh_stack_queue()       # 列表立刻切到「正在打整叠第 2 趟」+ 按钮禁用

    def _finish_stack_progress(self, text: str = ""):
        """整叠处理完毕（放弃 / 第 2 趟失败 / 无第 2 趟内容）→ 进度条打到 100%。

        攒批单的进度分母是「纸张数 × 2」（两趟都要打），只打完第 1 趟自然停在 50%；但这一叠
        既然不再处理了，半格进度会让人以为还在进行中（2026-10-23 用户截图：放弃整叠之后
        进度条停在 50%）。这里把它收成满格，状态栏写明结局（`text` 为空时只动进度条）。
        """
        bar = getattr(self, "_progress_bar", None)
        if bar is not None:
            bar.setMaximum(100)
            bar.setValue(100)
        label = getattr(self, "_status_label", None)
        if text and label is not None:
            label.setText(text)

    def _keep_stack_stall(self, entries: list, bdir: str, reason: str,
                          stage: str = "") -> dict | None:
        """把「整叠第 2 趟失败」的半成品落进「半成品补救」台账；返回记录，失败返回 None。

        留的是什么：整叠合并 PDF 的副本（各单 PDF 按加入顺序再拼一遍，页号偏移与
        `duplex_stack.file_plans()` 完全一致）+ 每单的任务快照 + 页序参数。补救窗据此
        只补第 2 趟（`plan_passes` 重建页序，不另算一套配对）。

        为什么不让它返回 None 就静默失败：返回 None 时调用方会退回旧口径（按失败上报 +
        删批次目录）。那条路对顾客是"钱收了、纸没有"，所以失败时至少要留一行日志说明。

        任何异常都吞掉并返回 None —— 补救台账是**附加**能力，不能因为它坏了就连累收尾。
        """
        try:
            import pdf_printer as _pp
            pdfs = list(self._stack.entry_pdfs(bdir))
            missing = [p for p in pdfs if not os.path.isfile(p)]
            if not pdfs or missing:
                self._log(f"⚠ 攒批半成品台账：各单 PDF 不全（缺 {len(missing)} 份）"
                          " → 只能按失败收尾")
                return None
            rid = duplex_remedy.make_id([r.get("id") for r in duplex_remedy.load_all()])
            merged = os.path.join(
                tempfile.gettempdir(),
                f"hn_stack_stall_{os.getpid()}_{int(time.time() * 1000)}.pdf")
            _mok, _mmsg = _pp.merge_pdfs(pdfs, merged)
            if not _mok:
                self._log(f"⚠ 攒批半成品台账：合并 PDF 失败（{_mmsg}）→ 只能按失败收尾")
                return None
            pdf_copy = duplex_remedy.keep_pdf(merged, rid)
            try:
                os.remove(merged)
            except OSError:
                pass
            if not pdf_copy:
                self._log("⚠ 攒批半成品台账：半成品 PDF 没能存进台账目录"
                          " → 只能按失败收尾")
                return None
            plan = self._stack.build_plan()
            items = []
            for _e in entries:
                for _t in (_e.tasks or []):
                    if not isinstance(_t, dict):
                        continue
                    _it = dict(_t)
                    _it.setdefault("tab_key", str(getattr(_e, "tab_key", "") or ""))
                    items.append(_it)
            _papers = {str(getattr(_e, "paper", "") or "") for _e in entries}
            rec = duplex_remedy.make_record(
                # stage 由调用方按「第 2 趟有没有真出过纸」判（见 _on_stack_flush_done）；
                # 没给就按 reason 里的 PARTIAL_MARKER 兜底 —— 有 marker = 真出过纸
                # （pdf_printer.py:21-45），这叠只能整单重打。
                stage=(stage or (duplex_remedy.STAGE_PASS2_PARTIAL
                                 if _pp.is_partial(reason)
                                 else duplex_remedy.STAGE_PASS1_DONE)),
                reason=reason,
                printer=self._config.printer_name,
                # 补救要按"原样"补第 2 趟：各单纸张一致才沿用，混合走驱动默认纸
                paper=(_papers.pop() if len(_papers) == 1 else ""),
                scale_mode=self._config.print_scale()[0],
                scale_percent=self._config.print_scale()[1],
                rotate_mode=(duplex_remedy.ROTATE_PER_FILE if self._stack.rotate is None
                             else duplex_remedy.ROTATE_FIXED),
                rotate=bool(self._stack.rotate),
                first=self._stack.first,
                reverse_second=self._stack.reverse_second,
                second_rotate_180=True,
                sheet_count=plan.sheet_count,
                total_sides=plan.total_sides,
                file_plans=self._stack.file_plans(),
                items=items,
                pdf=pdf_copy,
            )
            rec["id"] = rid
            saved = duplex_remedy.add(rec)
            if not saved or not str(saved.get("id") or ""):
                self._log("⚠ 攒批半成品台账：写入失败 → 只能按失败收尾")
                return None
            return saved
        except Exception as e:
            self._log(f"⚠ 攒批半成品台账记录失败（{type(e).__name__}: {e}）→ 只能按失败收尾")
            return None

    def _clear_stack_pass2_inflight(self, reason: str = "") -> None:
        """清掉「这一叠正在打第 2 趟」的痕迹并立刻落盘（L2-2）。

        调用点只有三处：第 2 趟收尾（成功/失败）、取消/退出。必须落盘，否则
        下次启动会误报「上次第 2 趟可能只打了一半」；反过来漏清则更糟：
        操作员会按"半成品"处理一叠其实已经打完的纸。
        """
        try:
            st = getattr(self, "_stack", None)
            if st is None or not getattr(st, "pass2_inflight", None):
                return
            st.clear_pass2_inflight()
            bdir = self._stack_batch_dir()
            if bdir and os.path.isdir(bdir):
                duplex_stack.save_manifest(bdir, st)
        except Exception as e:
            self._log(f"⚠ 清除第 2 趟 inflight 痕迹失败（{type(e).__name__}: {e}）")

    def _cancel_stack_flush(self, timeout_ms: int = 8000) -> bool:
        """先请求整叠第 2 趟停下、再等线程（L2-2）；返回 True = 线程确实结束。

        旧写法只 `wait(8000)` 然后直接放弃：worker 还可能在打印循环里，进程退出时
        QThread 被销毁 —— 既没有"取消"语义，也没机会清掉 inflight 痕迹。
        等不到（已进 spooler 的那一趟停不下）就**保留**痕迹：那正是"上次第 2 趟
        可能只打了一半"该被认出来的现场。
        """
        w = getattr(self, "_stack_flush_worker", None)
        if w is None:
            return True
        try:
            w.cancel()
        except Exception as e:
            self._log(f"⚠ 请求整叠第 2 趟取消失败（{type(e).__name__}: {e}）")
        ended = True
        try:
            if w.isRunning():
                self._log("⏳ 等待整叠第 2 趟打印线程结束…")
                ended = bool(w.wait(int(timeout_ms)))
        except Exception as e:
            self._log(f"⚠ 等待整叠第 2 趟线程失败（{type(e).__name__}: {e}）")
            ended = False
        if ended:
            self._clear_stack_pass2_inflight("已取消/退出")
            self._log("⏹ 整叠第 2 趟线程已结束（第 2 趟 inflight 痕迹已清）")
        else:
            self._log("⚠ 整叠第 2 趟线程没在超时内停下 —— 清单保留 inflight 痕迹，"
                      "下次启动会提示「上次第 2 趟可能只打了一半」，请人工核对出纸槽")
        return ended

    def _on_stack_flush_done(self, ok: bool, msg: str, sides: int):
        """整叠第 2 趟结束（成功/失败）→ 统一收尾所有单的任务。

        **这里是整叠唯一的收尾落点**（第 2 趟成功/失败、放弃整叠、"第 2 趟无内容"都汇到
        这里）——收尾口径只此一处，少一条分支就少一类"两份口径"的 bug。
        因此"逐单判成品"也放在这里（见下），不要在别处再开一条 `_finish_stack_entries` 调用。
        """
        try:
            self._stack_flush_worker = None
            # L2-2：第 2 趟走到结束路径（成功/失败）⇒ 清掉 inflight 痕迹并落盘。
            # 不等 discard_batch：失败时目录会保留（证据），痕迹不清下次启动会误报。
            self._clear_stack_pass2_inflight()
            # 用第 2 趟开始时的快照收尾（而非当下的 _stack.entries）：第 2 趟期间混进来的
            # 新单只打了第 1 趟，绝不能按成品 report_success（🔴-3 的第二道防线）
            entries = list(self._stack_flush_snapshot or self._stack.entries)
            self._stack_flush_snapshot = []
            if ok:
                self._log(f"✅ {msg}")
            else:
                self._log(f"✗ {msg}")
                self._log("⚠ 整叠第 2 趟未正常完成：出纸槽里的纸可能是半成品，请人工核对")
            final_msg = (msg if ok else
                         f"攒批第 2 趟失败：{msg} —— 整叠是半成品，请人工处理")
            empty_pass2 = (self._stack_second_pass_slots() == 0)
            bdir = self._stack_batch_dir()
            # 🔴-B1（2026-11-10 体检）：第 2 趟失败**不再删证据、不再判失败**。
            # 旧写法失败与成功走同一段收尾：`_finish_stack_entries(entries, False, …)` 之后
            # 无条件 `discard_batch(bdir)` —— 把整叠清单与各单 PDF 当场删掉，然后按失败上报
            # 云端（云端重推 ⇒ 已出过的纸再出一遍）。纸在出纸槽里、PDF 已经没了、
            # 也没有任何补打入口：手动双面那条路径早有 `_keep_stall`，攒批这条反而是"毁尸灭迹"。
            # 现在失败先落「半成品补救」台账（整叠合并件 + 每单任务快照），清单与批次目录都留着，
            # 由补救窗决定补打第 2 趟 / 整单重打 / 作废。
            _stalled_rec = None
            if not ok:
                # 🔴-B1（L2-1）：stage 不许再硬编码「第 1 趟已完成」。
                # print_pdf 只在 StartPage 真执行过之后才给消息加 PARTIAL_MARKER
                # （pdf_printer.py:21-45）⇒ 有 marker = 第 2 趟真的出过纸，纸叠作废，
                # 只能整单重打（pass2_partial）；没 marker = 一张都没出，纸叠完好，
                # 仍然可以只补第 2 趟（pass1_done）。
                # 判据用**原始信号 msg**，不用 final_msg：后者是给人看的文案。
                _p2_partial = pdf_printer.is_partial(msg)
                _stalled_rec = self._keep_stack_stall(
                    entries, bdir, str(final_msg),
                    stage=(duplex_remedy.STAGE_PASS2_PARTIAL if _p2_partial
                           else duplex_remedy.STAGE_PASS1_DONE))
            if _stalled_rec is not None:
                self._log("⚠ 整叠是半成品 —— 已记入「半成品补救」"
                          f"（{_stalled_rec.get('id')}）：清单与各单 PDF 都留着，"
                          "可稍后「补打第 2 趟」或「整单重打」")
                for _entry in entries:
                    _used: set[int] = set()
                    for _t in (_entry.tasks or []):
                        _job = self._find_job_for_stack_task(_entry, _t, used=_used)
                        if _job is not None:
                            _used.add(id(_job))
                            _job.remedy_pending = str(_stalled_rec.get("id") or "")
                self._save_config()
            elif ok and empty_pass2:
                self._finish_stack_entries_split(entries, final_msg)
            else:
                self._finish_stack_entries(entries, ok, final_msg)
            self._stack.clear()
            if _stalled_rec is None:
                duplex_stack.discard_batch(bdir)
            self._sync_stack_button()
            # 这一叠到此为止（成功/失败都不再有第 2 趟进度）→ 进度条收满格
            self._finish_stack_progress(
                "" if ok else f"⏹ 攒批未完成：{str(msg)[:70]}")
            if not ok:
                # 🔴-B1：落了台账的那一叠**没有**按失败上报 —— 文案不能再这么说，
                # 否则操作员会以为订单已经判死、去重下单（其实是可补救的）。
                if _stalled_rec is not None:
                    QMessageBox.warning(
                        self, "攒批第 2 趟失败（已留证据，可补救）",
                        f"{msg}\n\n出纸槽/纸盘里的纸可能是半成品，请人工核对。\n"
                        f"这一叠没有按失败上报：清单和各单 PDF 都留着，"
                        f"请用 选项 → ⚠ 半成品补救… 选择「补打第 2 趟 / 整单重打 / 作废」。")
                else:
                    QMessageBox.warning(
                        self, "攒批第 2 趟失败",
                        f"{msg}\n\n出纸槽/纸盘里的纸可能是半成品，请人工核对后再处理。\n"
                        f"相关打印任务已按失败上报（未标记完成）。")
        finally:
            self._drain_stack_wait_queue()
            # 打印列表（2026-11-23）：整叠第 2 趟收尾（成功/失败/放弃）之后，队首的下一批开打。
            if getattr(self, "_print_queue", None):
                QTimer.singleShot(600, lambda: self._drain_print_queue("整叠第 2 趟收尾"))

    def _on_stack_abandon(self, interactive: bool = True):
        """放弃整叠：第 1 趟的纸已是半成品，撤销不了；按失败收尾并清掉清单。

        `interactive=False`：调用方**已经问过**了（关闭列表 / 关攒批模式的三选确认里
        选了「放弃整叠」），别再弹第二个 Yes/No 框 —— 双重确认会让人以为第一次没生效。
        """
        if not self._stack.entries:
            self._refresh_stack_queue()
            return
        n, sheets = self._stack.count, self._stack_present_sheets()
        if interactive:
            reply = QMessageBox.question(
                self, "放弃整叠",
                f"当前纸叠有 {n} 个打印任务 / {sheets} 张纸（只打了第 1 趟）。\n\n"
                f"放弃后这些任务不会标记完成、也不会打第 2 趟，"
                f"出纸槽里的纸需要人工处理（可自行丢回纸盘再用或作废）。\n\n确定放弃吗？",
                QMessageBox.Yes | QMessageBox.No, QMessageBox.No)
            if reply != QMessageBox.Yes:
                self._log("🖐 已取消「放弃整叠」—— 纸叠原样保留，可以继续打第 2 趟")
                self._refresh_stack_queue()
                return
        entries = list(self._stack.entries)
        bdir = self._stack_batch_dir()
        self._log(f"⏭ 放弃整叠：{n} 单 / {sheets} 张纸（半成品）")
        self._finish_stack_entries(entries, False,
                                   "攒批被人工放弃（只打了第 1 趟，纸是半成品）")
        # 放弃 = 这一叠处理完了：进度条不能停在「第 1 趟打完的 50%」（用户截图反馈），
        # 状态栏同时写明结局，免得被读成"还在打印"
        self._finish_stack_progress(f"⏹ 已放弃整叠：{n} 单 / {sheets} 张纸按失败收尾")
        self._stack.clear()
        self._stack_flush_snapshot = []
        duplex_stack.discard_batch(bdir)
        self._sync_stack_button()
        # 排队等第 1 趟的攒批单：整叠已被放弃 ⇒ 一并取消（不是打了一半的纸，
        # 文件仍在各自标签页里，操作员可重新点「开始打印」）。
        if self._stack_entry_wait:
            n_q = len(self._stack_entry_wait)
            self._stack_entry_wait.clear()
            self._log(f"🖐 放弃整叠：另有 {n_q} 个排队等第 1 趟的攒批单已取消"
                      f"（文件还在对应标签页，可重新点「开始打印」）")
        self._refresh_stack_queue()
        self._drain_stack_wait_queue()

    def _confirm_stack_close(self, purpose: str = "关闭攒批列表") -> str:
        """纸叠还没打第 2 趟时，"关闭列表 / 关掉攒批模式"必须先让人明确三选。

        返回 `"keep"`（保留纸叠，只收起窗口或关模式）/ `"abandon"`（放弃整叠：这些单
        全部按失败收尾，不可撤销）/ `""`（取消，什么都不做）。

        为什么不能只给「是/否」（2026-10-21 用户提问）：两种意图都要有出口 ——
        ① 我只是想把这个窗收起来，纸和订单都还在（绝不能让订单失败）；
        ② 我不打算打第 2 趟了，这叠纸作废（这时订单必须按失败收尾，否则永远挂在 printing）。
        旧实现两条路都不通：关窗口只是 hide（没有任何提示，订单既不失败也看不到），
        关模式则被"打印机正忙"直接堵死。
        """
        n = self._stack.count
        sheets = self._stack_present_sheets()
        original = self._stack_original_sheets()
        taken = max(0, original - sheets)
        box = QMessageBox(self)
        box.setWindowTitle(purpose)
        box.setIcon(QMessageBox.Warning)
        box.setText(
            f"这一叠还有 {n} 单 / {sheets} 张纸只打了第 1 趟，还欠整叠的第 2 趟"
            f"（第 1 趟共 {original} 张"
            + (f"，已取走 {taken} 张" if taken else "") + "）。\n\n"
            f"「保留」= 只收起窗口{ '/关掉攒批模式' if '模式' in purpose else '' }："
            f"纸叠清单和这 {n} 个订单都留着，程序会继续给云端保活（不会判失败）；"
            f"之后点底部「🖐 攒批 …」还能打开列表、打第 2 趟。\n\n"
            f"「放弃整叠」= 这 {n} 单全部按失败收尾（只有第 1 趟的纸是半成品，需要人工"
            f"处理），云端会收到打印失败、顾客可能重下单 —— 不可撤销。\n\n"
            f"（直接关程序也不会判失败：清单保留，下次启动会问你是否续打第 2 趟。）")
        b_keep = box.addButton("保留（纸叠与订单都留着）", QMessageBox.AcceptRole)
        b_abandon = box.addButton(f"放弃整叠（{n} 单全部按失败收尾）",
                                  QMessageBox.DestructiveRole)
        b_cancel = box.addButton("取消（保持原样）", QMessageBox.RejectRole)
        box.setDefaultButton(b_keep)
        # 三个选项的文案都长（且「放弃」不可撤销）→ 必须完整显示，见 _fit_message_box_buttons
        _fit_message_box_buttons(box)
        box.exec()
        clicked = box.clickedButton()
        if clicked is b_abandon:
            self._log(f"🖐 {purpose}：人工选择「放弃整叠」（{n} 单 → 按失败收尾）")
            return "abandon"
        if clicked is b_keep:
            self._log(f"🖐 {purpose}：人工选择「保留」—— 纸叠与 {n} 个订单都留着，"
                      f"第 2 趟随时可打")
            return "keep"
        self._log(f"🖐 {purpose}：已取消（{n} 单 / {sheets} 张纸仍在等第 2 趟）")
        return ""

    def _on_stack_list_close_requested(self):
        """攒批列表的「关闭」/窗口 ×：有没打第 2 趟的纸时先确认，再决定隐藏/放弃。"""
        dlg = getattr(self, "_stack_queue_dialog", None)
        if dlg is None:
            return
        if not getattr(self._stack, "entries", None):
            self._stack_list_user_closed = True
            dlg.hide()
            return
        choice = self._confirm_stack_close("关闭攒批列表")
        if choice == "":
            return
        self._stack_list_user_closed = True
        dlg.hide()
        if choice == "abandon":
            self._on_stack_abandon(interactive=False)
            return
        # 保留：给一条不挡操作的提示（状态栏），别让"关掉窗"被读成"这叠不要了"
        note = (f"🖐 攒批列表已收起：{self._stack.count} 单 / "
                f"{self._stack_present_sheets()} 张纸仍在等第 2 趟 —— 点底部「🖐 攒批」可再打开")
        self._log(note)
        bar = getattr(self, "_status_bar", None)
        if bar is not None:
            bar.showMessage(note, 6000)

    def _entry_is_finished_product(self, entry) -> bool:
        """整单文件计划全部被取走 ⇒ 这一单"第 1 趟即成品"（第 2 趟无内容）。

        只在第 1 趟**正常收尾**（STATE_DONE）时成立：第 1 趟失败/状态未知的单连纸数都不确定，
        不能因为有人点了「取走」就当成品（那等于把半成品报成功、白收钱）。
        """
        if str(getattr(entry, "state", "") or "") != duplex_stack.STATE_DONE:
            return False
        fn = getattr(entry, "active_plans", None)
        if callable(fn):
            try:
                return not (fn() or [])
            except Exception:
                return False
        return False

    def _finish_stack_entries_split(self, entries: list, final_msg: str):
        """「第 2 趟无内容」时的逐单收尾：成品按成功、其余按失败。

        为什么要拆（独立审查用真实状态复现过两条路径的差异）：整叠只剩"第 1 趟失败"的单、
        操作员又点了「我已取走」时，旧写法无条件 `ok=True` ⇒ 把**半成品报成功**
        （白收钱、云端不再重推）。启动续打那条路径一直是逐单判的，两条路径口径必须一致。

        ⚠ 只在这一态下调用（`_on_stack_flush_done` 里用"第 2 趟槽位数 == 0"把关）：
        正常打完的整叠里，单的 state 可能是普通态，逐单拆会把它们全判成"非成品"而误报失败。
        """
        product = [e for e in entries if self._entry_is_finished_product(e)]
        rest = [e for e in entries if e not in product]
        if product and rest:
            self._log(f"🖐 其中 {len(product)} 单是成品（纸已被取走）、"
                      f"{len(rest)} 单第 1 趟未正常收尾 —— 分别按成品/失败收尾")
        if product:
            self._finish_stack_entries(
                product, True, "第 1 趟即成品（该单的纸已被操作员取走，无需第 2 趟）")
        if rest:
            self._finish_stack_entries(
                rest, False, "第 2 趟无内容，但该单第 1 趟未正常收尾（纸数存疑）")

    def _finish_stack_entries(self, entries: list, ok: bool, message: str):
        """整叠收尾：按各单登记的任务快照统一"标记完成 + 回报云端"。

        ⚠ 第 1 趟结束时**绝不**调用这里（铁律②）：只打到第 1 趟的纸是半成品，
        置 sent / 报 print_success 会把半成品当成品（顾客付了双面的钱、结算也会错）。
        """
        done_tasks: set[int] = set()
        for entry in entries or []:
            # 「纸还在不在」的收尾口径：整单纸已被操作员取走 = 这一单已是成品。
            # 同叠**别的**单第 2 趟失败/被放弃，不该把成品的单连坐成失败 ——
            # 报失败会让云端重推（重复打印），而顾客手上那几张纸早就打好了。
            product_only = self._entry_is_finished_product(entry)
            entry_ok = bool(ok or product_only)
            entry_msg = (message if entry_ok == ok else
                         "第 1 趟即成品（该单的纸已被操作员取走，无需第 2 趟）")
            # 🔴-B2（2026-11-10 体检）：第 1 趟**打失败**的单不许被整叠的成功顺带报成功。
            # 旧写法 `entry_ok = bool(ok or product_only)`：只要整叠第 2 趟成功，里面混着的
            # 失败单也会 report_success —— 顾客那边显示"已完成"，实际那一单的纸是废纸/没出，
            # 而且云端以为打完了、不会再重推（钱收了、纸没有）。
            if str(getattr(entry, "state", "") or "") == duplex_stack.STATE_FAILED:
                entry_ok = False
                entry_msg = ("第 1 趟打印失败（这一单的纸没有正常出纸/只出了一部分），"
                             "整叠第 2 趟不包含它 —— 请重打这一单")
            used_ids: set[int] = set()   # 同一单里两份任务绝不许落到同一个 job 上（2026-11-11）
            for t in (entry.tasks or []):
                tid = int(t.get("task_id") or 0)
                if tid and tid in done_tasks:
                    continue
                if tid:
                    done_tasks.add(tid)
                job = self._find_job_for_stack_task(entry, t, used=used_ids)
                if job is not None:
                    # 占住它：下一个任务换别的 job（以前按整单路径集合比，两个文件都命中第一个）
                    used_ids.add(id(job))
                    self._report_job_result(job, entry_ok, entry_msg, tab_key=entry.tab_key,
                                            owner_name=t.get("owner_name", ""),
                                            is_admin_print=bool(t.get("is_admin_print", False)))
                elif tid and self._cloud_client:
                    # 本地已找不到这个 job（标签页被删/重编号）→ 只回报云端，
                    # 不能让订单永远停在 printing（后端 3 分钟后会判失败）
                    if entry_ok:
                        self._cloud_client.report_success(tid, {
                            "copies": int(t.get("copies") or 1),
                            "duplex": t.get("duplex") or "off",
                            "page_range": t.get("page_range") or "",
                            "page_count": int(t.get("page_count") or 0),
                            "is_admin_print": bool(t.get("is_admin_print", False)),
                            **({"owner_name": t.get("owner_name")} if t.get("owner_name") else {}),
                        })
                    else:
                        self._cloud_client.report_fail(tid, entry_msg)
                elif not tid:
                    # 本地单（没有云端 task_id）找不到 job ⇒ 没有第二条路能把它标成「已完成」。
                    # 2026-11-10 现场（HN20261109-0008/0009）：第 2 趟明明打完了，只因为入叠时
                    # 记的 tab_key 对不上，找不到 job 就一声不响地跳过 —— 退出时仍弹
                    # 「还有没打印完的文件」，并把这几张已经出槽的纸按「放弃打印」上报。
                    # 纸已经出来了就不能让程序装作没打：这里必须留痕（能补救的只有人工核对）。
                    self._log(f"⚠ 攒批收尾：整叠里这一份（{t.get('display_name') or '未命名'}）"
                              f"在标签页 {entry.tab_key or '（空）'} 里找不回任务记录 —— "
                              f"纸已经打出来了，但这一单没法自动标成「已完成」；"
                              f"请别直接退程序（退出会把它当「放弃打印」上报），"
                              f"先在新标签页里核对该文件，必要时手工补打")
        self._tick_keepalive(force=True)

    def _find_job_for_stack_task(self, entry, task: dict, used: set | None = None):
        """按 task_id / 文件路径把纸叠清单里的任务找回成活的 PrintJob（找不到返回 None）。

        2026-11-10 现场（HN20261109-0008/0009）：攒批第 2 趟**打完了**，两单的纸都出槽了，
        但退出时仍被判「没打印完成」并当成放弃上报 —— 因为收尾时按 `entry.tab_key` 去那一页里
        找 job，号一错（标签页重编号 / ctx 丢号 / 该页被清空重建）就**一个都找不到**，
        而本地单没有 task_id 可以兜底找回，于是 `sent` 永远是假：纸出来了、账没结、退出还报放弃。

        所以查找要**逐级放宽**，并且最后一级找不到时由调用方留痕（绝不静默）：
          ① task_id（云端单最可靠）；
          ② 入叠时记下的那一页里按 file_path 比；
          ③ 全部标签页按 file_path 比（号错了也能找回来）；
          ④ 全部标签页按显示名比（暂存副本被重建、路径变了，但人看到的还是同一份文件）。
        """
        tid = int(task.get("task_id") or 0)
        used = used if used is not None else set()

        def _free(job) -> bool:
            """这一份还能不能领：同一单里已经领过的 job 不许再来一次（2026-11-11）。"""
            return job is not None and id(job) not in used

        def _iter_jobs():
            """先本单那一页、后全部标签页（号错了也能找回来）。"""
            own = self._config.tabs.get(getattr(entry, "tab_key", "") or "")
            tabs = ([own] if own is not None else []) + [
                t for t in self._config.tabs.values() if t is not own]
            for tab in tabs:
                for job in (getattr(tab, "jobs", None) or []):
                    yield job

        if tid:
            for job in _iter_jobs():
                if int(getattr(job, "task_id", 0) or 0) == tid and _free(job):
                    return job
        # ① 逐份记下的文件路径（2026-11-11 起清单里就有；旧清单没有这一项）
        tpath = str(task.get("file_path") or "")
        if tpath:
            for job in _iter_jobs():
                if (getattr(job, "file_path", "") or "") == tpath and _free(job):
                    return job
        # ② 逐份记下的显示名（暂存副本被重建、路径变了，人看到的还是同一份文件）
        name = str(task.get("display_name") or "").strip()
        if name:
            for job in _iter_jobs():
                shown = str(getattr(job, "display_name", "") or
                            os.path.basename(getattr(job, "file_path", "") or "")).strip()
                if shown and shown == name and _free(job):
                    return job
        # ③ 退回"入叠那一页记下的全部路径"（旧清单只有这一层）。⚠ 必须带 used 过滤、
        #    并优先还没置 sent 的那一个：以前这里对整单的每个任务都返回同一个 job，
        #    多文件单只有第一份被标成已完成，其余的退出时被当成"没打印完"。
        keys = {k[1] for k in (entry.job_keys or []) if len(k) > 1 and k[1]}
        if keys:
            cands = [job for job in _iter_jobs()
                     if (getattr(job, "file_path", "") or "") in keys and _free(job)]
            if cands:
                for job in cands:
                    if not getattr(job, "sent", False):
                        return job
                return cands[0]
        return None

    # ── 打印中保活（后端 3 分钟反馈超时 / 5 分钟孤儿回退的解药）──

    def _collect_keepalive_tasks(self) -> set[int]:
        """所有"正在打、即将打、已堆进纸叠"的云端子任务 id。

        每 60 秒重算一次（而不是维护增量集合）：少一处状态同步就少一类"忘了清导致
        永远保活"的 bug —— 保活一旦漏停，后端 3 分钟超时兜底就形同虚设。
        """
        ids: set[int] = set()

        def _grab(jobs):
            for j in jobs or []:
                try:
                    tid = int(getattr(j, "task_id", 0) or 0)
                except (TypeError, ValueError):
                    continue
                if tid:
                    ids.add(tid)

        worker = getattr(self, "_worker", None)
        _grab(getattr(worker, "_jobs", None))
        _grab(getattr(self, "_flat_jobs", None))
        for entry in self._stack.entries:
            for t in (entry.tasks or []):
                try:
                    tid = int(t.get("task_id") or 0)
                except (TypeError, ValueError):
                    continue
                if tid:
                    ids.add(tid)
        for req in self._stack_wait:
            _grab(req.get("jobs"))
        for req in getattr(self, "_stack_entry_wait", None) or []:
            _grab(req.get("jobs"))
        for item in self._auto_print_retry:
            for tid in (item.get("task_ids") or []):
                try:
                    tid = int(tid)
                except (TypeError, ValueError):
                    continue
                if tid:
                    ids.add(tid)
        return ids

    def _tick_keepalive(self, force: bool = False):
        """作业进行中每 60 秒刷新后端 locked_at（见 cloud_client.report_keepalive）。

        为什么需要：`check_printing_timeout` 对已 accept 的子任务按 locked_at 起算 3 分钟
        判失败、`recover_orphaned_printing_tasks` 把超 5 分钟的 printing 回退 queued 重推
        （→ 重复打印）；而手动双面/攒批一次作业远超 3 分钟。

        🔴-A5（2026-11-10 体检）：**只要还在作业里就必须按节奏重申**，不能「集合没变就不发」。
        旧写法只在「保活任务集合变化」时发一次 —— 一单手动双面（第 1 趟打完等人翻纸，动辄
        十分钟）集合一直不变 ⇒ 60 秒后不再刷新 locked_at ⇒ 后端 3 分钟判失败、5 分钟把它当
        孤儿回退 queued 重推 ⇒ 已经出过的纸再出一遍、订单来回翻转。
        现在的口径：集合变化 ⇒ 立刻发；集合没变 ⇒ 每 `_KEEPALIVE_RESEND_SEC` 秒重申一次
        （定时器本来就是 60 秒一跳，所以实际上等于「作业期间每分钟一次」）。
        force=True 时无论如何发一次（重连/开打/收尾这些关键时刻）。
        """
        try:
            ids = self._collect_keepalive_tasks()
        except Exception:
            return
        if not ids:
            self._keepalive_last = ()
            self._keepalive_last_ts = 0.0
            return
        key = tuple(sorted(ids))
        now = time.time()
        _last_ts = float(getattr(self, "_keepalive_last_ts", 0.0) or 0.0)
        if (not force and key == tuple(self._keepalive_last)
                and (now - _last_ts) < self._KEEPALIVE_RESEND_SEC):
            return
        client = getattr(self, "_cloud_client", None)
        if client is None:
            return
        try:
            if client.report_keepalive(list(ids)):
                self._keepalive_last = key
                self._keepalive_last_ts = now
        except Exception as e:
            logger.debug("保活发送失败: %s", e)

    def _stack_open_for_business(self) -> bool:
        """出纸槽是否已被一叠纸独占（含"正在打某一单的第 1 趟"这段窗口）。"""
        return self._stack_has_work() or bool(getattr(self, "_stack_pending_ctx", None))

    def _stack_gate(self, flat_jobs: list, tab_key: str | None) -> str:
        """攒批模式的入口分流：返回 "normal"（照旧打印）/ "parked"（已排队）/ "entry"（作为新单入叠）。

        ① **整叠第 2 趟已开始**（flush worker 存在）→ 出纸槽与进纸盒都被整叠独占，
           任何请求（含手动双面）一律排队 —— 插进去会让逆序配对报废，且
           `_on_stack_flush_done` 的 entries 快照会把这单连在一起当成品收尾（铁律①②）；
        ② 攒批开启 + 本请求含需手动双面的文件 → 试图入叠（容量/装订方向由账本判定）；
        ③ 其余请求：**只要纸叠非空**就排队 —— 出纸槽被独占，任何别的输出插进去都会
           让整叠第 2 趟的逆序错位串页（铁律①）。
        """
        jobs = list(flat_jobs or [])
        if not jobs:
            return "normal"
        # ① 第 2 趟已开始（在飞 / 待收尾）：整叠已被搬回进纸盒或正在翻面打印。
        #    ⚠ 不能把整个 `_stack_open_for_business()` 判断提到这里 —— 它包含"纸叠里
        #    已堆着第 1 趟的纸"这个**多单攒批的正常中间态**，提前会让攒批永远只能收 1 单。
        if self._stack_flush_worker is not None:
            # 说清是"正在打"还是"刚打完在收尾"（旧文案写成「正在打（或待收尾）」，
            # 把代码里**能分辨**的两种状态糊在一起，现场没法判断该等还是该动纸）。
            _flushing = self._stack_flush_worker.isRunning()
            self._park_print_request(
                jobs, tab_key,
                "整叠第 2 趟" + ("正在打" if _flushing else "刚打完、正在收尾")
                + "——出纸槽与进纸盒都被这一叠独占")
            return "parked"
        if self._stack_mode_on() and any(self._uses_manual_duplex_job(j) for j in jobs):
            ok, reason, _sheets, _unknown = self._admit_stack_entry(jobs)
            if ok:
                return "entry"
            self._park_print_request(jobs, tab_key, reason)
            return "parked"
        if self._stack_open_for_business():
            self._park_print_request(
                jobs, tab_key,
                "出纸槽里有未完成的手动双面纸叠（第 2 趟还没打）——插进去会串页")
            return "parked"
        return "normal"

    def _pending_page_count_stats(self, flat_jobs: list) -> list:
        """哪些文件「页数还没数出来、而且统计/转换线程正在跑」——返回它们的显示名。

        判据只有两条，缺一不可：
        ① `page_count <= 0`（页数还没写回列表）；
        ② `self._convert_workers` 里有**同一个文件**的线程 `isRunning()`。

        只看 ① 是不够的：文件损坏/加密/转换彻底失败时页数会**永远**是 0，线程早已结束。
        那种情况下把用户永久挡在「开始打印」外面比按 0 页上报更糟（无人值守的机器会一直不出纸），
        所以"线程还在跑"才是等待的理由 —— 它意味着几秒后页数就会出现。
        """
        paths, names = set(), []
        for j in flat_jobs:
            try:
                if int(getattr(j, "page_count", 0) or 0) > 0:
                    continue
            except (TypeError, ValueError):
                continue
            raw = str(getattr(j, "file_path", "") or "")
            fp = os.path.normcase(os.path.abspath(raw)) if raw else ""
            if not fp:
                continue
            paths.add(fp)
            names.append((fp, getattr(j, "display_name", "") or os.path.basename(raw)))
        if not paths:
            return []
        alive = set()
        for w in list(getattr(self, "_convert_workers", None) or []):
            try:
                if not w.isRunning():
                    continue
                wraw = str(getattr(w, "_file_path", "") or "")
                if not wraw:
                    continue
                wfp = os.path.normcase(os.path.abspath(wraw))
            except (RuntimeError, TypeError, ValueError):
                continue
            if wfp in paths:
                alive.add(wfp)
        return [name for fp, name in names if fp in alive]

    def _unknown_page_count_names(self, flat_jobs: list) -> list:
        """哪些文件的页数还不知道（page_count <= 0，统计线程可能还在跑，也可能已失败）。"""
        names = []
        for j in flat_jobs:
            try:
                known = int(getattr(j, "page_count", 0) or 0) > 0
            except (TypeError, ValueError):
                known = False
            if known:
                continue
            raw = str(getattr(j, "file_path", "") or "")
            names.append(getattr(j, "display_name", "") or os.path.basename(raw) or raw)
        return names

    def _price_copy_block_message(self, flat_jobs: list, action: str = "复制价格") -> str:
        """复制价格 / 计费明细前的页数闸门：页数全部确定才放行，返回拦下原因（"" = 放行）。

        与 `_pending_page_count_stats` 的打印守卫不同：这里不要求统计线程还在跑。
        复制价格会取号并落 reserved 预留单，损坏件（页数永远为 0、线程早已结束）同样不能
        把「≈ ¥0.00」的估算价当正式报价发出去；打印仍按原口径允许并提示按 0 页计费。
        """
        pending = self._pending_page_count_stats(flat_jobs)
        if pending:
            names = "、".join(pending[:3])
            more = f" 等 {len(pending)} 个文件" if len(pending) > 3 else ""
            return (f"⏳ 还有 {len(pending)} 个文件正在统计页数"
                    f"（{names}{more}），统计完再{action}")
        unknown = self._unknown_page_count_names(flat_jobs)
        if unknown:
            names = "、".join(unknown[:3])
            more = f" 等 {len(unknown)} 个文件" if len(unknown) > 3 else ""
            return (f"⚠ 有 {len(unknown)} 个文件页数未知"
                    f"（{names}{more}，文件可能损坏或转换失败），"
                    f"价格暂无法确定，暂时不能{action}")
        return ""

    def _block_price_copy_if_unconfirmed(self, flat_jobs: list, action: str = "复制价格") -> bool:
        """命中页数闸门 ⇒ 日志 + 状态栏提示并返回 True（不弹模态框、不取号、不上报）。"""
        msg = self._price_copy_block_message(flat_jobs, action)
        if not msg:
            return False
        self._log(msg)
        try:
            self._status_bar.showMessage(msg, 8000)
        except (AttributeError, RuntimeError):
            pass
        return True

    # ──────── 打印队列：「打印机忙」不再丢活（2026-11-23 用户需求）────────

    def _print_busy_state(self) -> str:
        """打印机此刻被谁占着（"" = 空闲）。只用于日志/队列文案，不做闸门判定。

        三个占用者缺一不可（旧实现在 `_start_print_worker` 里各写一段，判定口径是同一个）：
          · `_worker`：在飞的批次（含手动双面两趟）；
          · `_stack_flush_worker`：攒批第 2 趟打的是**整叠第 1 趟的输出**，与新单共用同一台
            打印机 —— 只看 `_worker` 会让新单与整叠第 2 趟并发塞进驱动，页序全乱（🔴-3）；
          · `_remedy_worker`：补救打的是纸盘里那叠半成品，中间插单必然串页。
        队列项只会在三者都空闲时才被放行（`_drain_print_queue` 同一判据）。
        """
        for attr, label in (("_worker", "打印批次"),
                            ("_stack_flush_worker", "整叠第 2 趟"),
                            ("_remedy_worker", "半成品补打")):
            w = getattr(self, attr, None)
            try:
                if w is not None and w.isRunning():
                    return label
            except (AttributeError, RuntimeError):
                continue
        return ""

    def _queue_index_of_tab(self, tab_key: str) -> int:
        """该标签页在打印队列里的位置（1-based，0 = 不在队列里）。"""
        key = tab_key or ""
        if not key:
            return 0
        for i, it in enumerate(getattr(self, "_print_queue", None) or []):
            if (it.get("tab") or "") == key:
                return i + 1
        return 0

    def _enqueue_print_batch(self, jobs: list, tab_key: str, busy: str = "") -> bool:
        """打印机被占着时：把这一批排进打印队列（返回 True = 已受理）。

        为什么不再直接拒绝：现场一次只打一单，操作员盯着这一单等它打完，中间那段时间
        程序只会回一句「已有打印任务正在进行」，活只能等打完再点一次（2026-11-23
        用户原话：「队列总是会因为打印正在进行就无法加入队列」）。
        同一标签页重复点 = 按当前文件清单更新排队内容（文件可能刚改过）。
        """
        jobs = [j for j in (jobs or []) if j is not None]
        if not jobs:
            self._log("打印列表：这一批没有可打印的文件")
            return False
        key = tab_key or ""
        pos = self._queue_index_of_tab(key)
        if pos:
            item = self._print_queue[pos - 1]
            item["jobs"] = jobs
            item["created"] = time.time()
            item["resume"] = False
            self._log(f"⏳ 已按当前文件清单更新排队内容（打印列表第 {pos} 位，"
                      f"{len(jobs)} 个文件）")
        else:
            self._print_queue_seq += 1
            self._print_queue.append({
                "id": self._print_queue_seq, "tab": key, "created": time.time(),
                "resume": False, "jobs": jobs,
            })
            self._log(f"⏳ 打印机正忙（{busy or '有任务在打'}）—— 这一批 {len(jobs)} 个文件"
                      f"已加入打印列表（第 {len(self._print_queue)} 位，前面打完自动接上）")
        self._save_print_queue()
        try:
            self._refresh_tab_display()     # 标签页徽标切到 ⏳「已排队」
        except (AttributeError, RuntimeError):
            pass
        self._sync_local_queue()
        return True

    def _save_print_queue(self) -> None:
        """把打印队列落到配置（关窗/重启后还在）。jobs 走 PrintJob.to_dict。"""
        try:
            self._config.print_queue = [
                {"id": int(it.get("id") or 0),
                 "tab": str(it.get("tab") or ""),
                 "created": float(it.get("created") or 0.0),
                 "resume": bool(it.get("resume")),
                 "jobs": [j.to_dict() for j in (it.get("jobs") or []) if j is not None]}
                for it in (getattr(self, "_print_queue", None) or [])
            ]
        except Exception as e:
            logger.warning(f"整理打印队列失败: {type(e).__name__}: {e}")
            return
        try:
            self._save_config(sync_ui=False)
        except Exception as e:
            logger.warning(f"保存打印队列失败: {type(e).__name__}: {e}")

    def _restore_print_queue(self) -> int:
        """启动时恢复上次没开打的队列，**一律标 resume**：要操作员点「▶ 继续队列」才开打。

        开机就自己出纸是不行的：打印机可能没开、出纸槽里可能还压着上一批的纸。
        """
        items = list(getattr(self._config, "print_queue", None) or [])
        restored = 0
        for it in items:
            if not isinstance(it, dict):
                continue
            try:
                jobs = [PrintJob.from_dict(d) for d in (it.get("jobs") or [])
                        if isinstance(d, dict)]
            except Exception as e:
                logger.warning(f"恢复打印队列项失败: {type(e).__name__}: {e}")
                continue
            jobs = [j for j in jobs if j is not None]
            if not jobs:
                continue
            try:
                qid = int(it.get("id") or 0)
            except (TypeError, ValueError):
                qid = 0
            if qid <= 0 or any(q.get("id") == qid for q in self._print_queue):
                self._print_queue_seq += 1
                qid = self._print_queue_seq
            self._print_queue_seq = max(self._print_queue_seq, qid)
            self._print_queue.append({
                "id": qid, "tab": str(it.get("tab") or ""),
                "created": float(it.get("created") or 0.0),
                "resume": True, "jobs": jobs,
            })
            restored += 1
        if restored:
            self._log(f"🕘 打印列表：已恢复上次退出时还没开打的 {restored} 个批次"
                      f"（在「🖨 打印列表」里点「▶ 继续队列」才开始打）")
            self._sync_local_queue()
        return restored

    def _drain_print_queue(self, reason: str = "", force: bool = False) -> bool:
        """打印机空下来时把队首那一批接上（「前面打完自动接上」的唯一入口）。

        force=False 时跳过 resume 项（上次退出遗留、还没得到操作员许可的批次）。
        """
        q = getattr(self, "_print_queue", None) or []
        if not q:
            return False
        if self._print_queue_draining or self._print_starting or getattr(self, "_closing", False):
            return False
        if self._print_busy_state():
            return False
        # 所属标签页已被删除 ⇒ 这一批无处可打（文件行随标签页一起没了），别卡在队首
        _dropped = False
        while q and (q[0].get("tab") or "") and (q[0].get("tab") not in self._config.tabs):
            gone = q.pop(0)
            _dropped = True
            self._log(f"🗑 打印列表：丢弃 1 个所属标签页已删除的批次"
                      f"（{len(gone.get('jobs') or [])} 个文件）")
        if _dropped:
            self._save_print_queue()
            self._sync_local_queue()
        if not q:
            return False
        item = q[0]
        if item.get("resume") and not force:
            return False
        self._print_queue_draining = True
        try:
            q.pop(0)
            self._save_print_queue()
            self._sync_local_queue()
            _jobs = list(item.get("jobs") or [])
            self._log(f"▶ 打印列表继续（{reason or '打印机空闲'}）：开始打队列里的这一批"
                      f"（{len(_jobs)} 个文件，后面还剩 {len(q)} 个）")
            ok = self._start_print_worker(_jobs, tab_key=item.get("tab") or None,
                                          interactive=True, continuation=True)
        finally:
            self._print_queue_draining = False
        if not ok:
            # 没开起来（字体闸门取消/无成员/页数还没统计完…）⇒ 原样放回队首，别把活弄丢
            q.insert(0, item)
            self._save_print_queue()
            self._sync_local_queue()
            self._log("⚠ 打印列表里的这一批没能开始（已放回第 1 位，改好后再点「▶ 继续队列」）")
        return ok

    def _on_queue_action(self, action: str, qid: int = 0):
        """打印列表的行级操作：上移 / 置顶 / 移出队列 / 继续队列（主线程槽）。"""
        try:
            action = str(action or "")
            q = getattr(self, "_print_queue", None) or []
            if action in ("start", "resume_all"):
                if not q:
                    return
                for it in q:
                    it["resume"] = False
                self._save_print_queue()
                self._sync_local_queue()
                self._log(f"▶ 打印列表：按操作员要求开始打（{len(q)} 个批次在队列里）")
                self._drain_print_queue("操作员点了「继续队列」", force=True)
                return
            idx = -1
            for i, it in enumerate(q):
                if int(it.get("id") or 0) == int(qid or 0):
                    idx = i
                    break
            if idx < 0:
                self._log("⚠ 打印列表：这一项已经不在列表里了（可能是刚开打，已自动刷新）")
                self._sync_local_queue()
                return
            item = q[idx]
            n_jobs = len(item.get("jobs") or [])
            if action == "up":
                if idx == 0:
                    self._log("打印列表：这一项已经在最前面了")
                    return
                q[idx - 1], q[idx] = q[idx], q[idx - 1]
                self._log(f"⬆ 打印列表：已前移一位（现在第 {idx} 位，{n_jobs} 个文件）")
            elif action == "top":
                if idx == 0:
                    self._log("打印列表：这一项已经在最前面了")
                    return
                q.insert(0, q.pop(idx))
                self._log(f"⇧ 打印列表：已置顶（第 1 位，{n_jobs} 个文件）")
            elif action == "del":
                q.pop(idx)
                self._log(f"🗑 打印列表：已移出 1 个排队批次（原第 {idx + 1} 位，"
                          f"{n_jobs} 个文件）—— 文件仍在原标签页里，没有删")
                # 副本若已无任何引用，顺手回收（仍被标签页/批次引用的会被保留）
                self._sweep_staged_files("队列项移出")
            else:
                return
            self._save_print_queue()
            self._sync_local_queue()
        except Exception as e:
            logger.warning(f"打印列表操作失败: {type(e).__name__}: {e}")

    def _wait_prev_output_gate(self, interactive: bool = True) -> bool:
        """开始打印前的「上一单出纸闸门」：上一单可能还在出纸 ⇒ 先问一句（2026-12-01）。

        Returns: True = 可以开始；False = 操作员点了「跳过本批」（本单不打）。
        """
        try:
            prof = self._printer_profile()
        except Exception:
            logger.debug("读取打印机档案失败（闸门按关闭处理）", exc_info=True)
            return True
        try:
            if not prof.gate_effective():
                return True
        except Exception:
            return True
        w = getattr(self, "_pass2_watch", None)
        if w is None:
            return True
        try:
            snap = w.snapshot()
        except Exception:
            logger.debug("上一单出纸窗口读取失败（放行）", exc_info=True)
            return True
        if not snap:
            return True
        sheets = int(snap.get("sheets", 0) or 0)
        remaining = float(snap.get("remaining", 0.0) or 0.0)
        if not interactive:
            # 无人值守（云端自动开始 / 预约 / 空闲补打）：等不起，也绝不能把队列堵死。
            self._log(f"⏳ 上一单（{sheets} 张）可能还在出纸（还剩约 {int(remaining)}s）"
                      f" —— 无人值守，直接开始下一单")
            return True

        self._log(f"⏳ 上一单（{sheets} 张）可能还在出纸（还剩约 {int(remaining)}s）"
                  f" → 先问操作员，本单暂不发送")
        dlg = PrevOrderDialog(self, snap,
                              auto_duplex=bool(getattr(prof, "auto_duplex", False)))
        try:
            dlg.exec()
        except Exception:
            logger.exception("上一单出纸闸门对话框异常（按放行处理）")
            return True
        outcome = getattr(dlg, "outcome", "")
        if outcome == "confirmed":
            sec = 0.0
            try:
                sec = float(w.confirm() or 0.0)
            except Exception:
                logger.debug("确认上一单出纸失败", exc_info=True)
            try:
                w.release()
            except Exception:
                pass
            self._log(f"✔ 已确认上一单出完了（{sheets} 张 · 已用 {sec:.1f}s）"
                      f" → 记入速度样本，本单开打")
            try:
                self._record_speed_sample(sheets, sec, label="（下一单闸门）")
            except Exception:
                logger.debug("写速度样本失败（忽略）", exc_info=True)
            return True
        if outcome == "auto":
            try:
                w.release()
            except Exception:
                pass
            self._log("⏳ 上一单出纸窗口到点，自动放行（这一趟不记速度样本：没人看见纸）")
            return True
        # skipped / 关窗：本单不打
        try:
            w.release()
        except Exception:
            pass
        self._log("⏭ 操作员跳过：本单不打印（还没有任何一页送进打印机）")
        return False

    def _start_print_worker(self, flat_jobs: list, tab_key: str | None = None,
                            stack_entry: tuple | None = None,
                            interactive: bool = True,
                            continuation: bool = False) -> bool:
        """用给定的任务列表启动打印 Worker。返回 True=已启动，False=忙/被取消。
        tab_key：打印批次所属标签页（2026-12 无障碍后台打印用，默认当前前台标签页）。
        stack_entry：(seq, 本单输出 PDF, rotate) —— 攒批模式的"第 1 趟单"，见 _start_stack_entry。
        interactive：能否弹确认框（字体缺失闸门用）。**自动打印线必须传 False** ——
                     云端自动开始 / 无障碍预约 / 空闲补打是无人值守的，弹窗会把队列堵死。
        continuation：这一批是**上一批的续篇**（拆单第二段 / 打印列表接续 / 攒批第 2 趟 /
                     11 张测速 / 半成品补救）。续篇不能过「上一单出纸闸门」—— 它本来就在等
                     前面那一批，再拦一次就永远不会开始（2026-12-01 Phase 4）。"""
        # 排队归属：调用方没指定就归前台标签页（与下面 target_key 同一口径）。`_stack_gate`
        # 的排队分支要用它记录归属 —— 旧写法把 None 原样传下去，`_stack_wait` 里全是
        # tab_key=""，界面就没法判断"这一页在排队"，排队期间按标签页过滤已删文件也失效。
        # getattr 兜底：单测会用只带几个属性的宿主对象直接调本方法。
        tab_key = tab_key or getattr(self, "_current_tab", "") or ""
        if not self._has_members():
            # 无成员禁止创建订单（订单必须归属某个成员）
            self._show_no_member_hint()
            return False

        # ── 半成品闸门（2026-11-10）──────────────────────────────────────────
        # 这批文件里有「只打了第 1 趟」的任务（翻纸被跳过/超时、第 2 趟失败）。
        # 直接重打会把第 1 趟**再出一遍**：纸叠里就多出一套只有单面的纸，
        # 之后补打第 2 趟必然串页，等于把一次半成品变成两次。唯一出路是补救窗。
        _stalled_jobs = [j for j in flat_jobs
                         if str(getattr(j, "remedy_pending", "") or "").strip()]
        if _stalled_jobs:
            _names = "、".join(
                (getattr(j, "display_name", "") or os.path.basename(getattr(j, "file_path", "") or ""))
                for j in _stalled_jobs[:3])
            _msg = (f"⚠ 有 {len(_stalled_jobs)} 个任务只打了第 1 趟（{_names}），不能直接重打"
                    f" —— 请用 选项 → ⚠ 半成品补救… 补打第 2 趟")
            self._log(_msg)
            try:
                self._status_bar.showMessage(_msg, 10000)
            except (AttributeError, RuntimeError):
                pass
            return False

        # ── 表格版式「待应用」闸门（2026-12-01 用户需求）──────────────────────
        # 版式改过、还没重导：先按新参数静默重导，导完自动续上这次打印。
        # 位置讲究：必须在攒批分流与"忙"判断**之前** —— 否则这一单会带着旧版式的
        # PDF 进队列/进攒批，等真打印时版式已经错了。返回 True = 已受理（不是失败）。
        if self._apply_render_dirty_gate(flat_jobs, tab_key, stack_entry, interactive):
            return True

        # ── 攒批模式下的入口分流（必须在"忙"判断之前：排队不算"启动失败"）──
        if stack_entry is None:
            gate = self._stack_gate(flat_jobs, tab_key)
            if gate == "parked":
                return True          # 已受理（排队），调用方不要再当"忙"去重试
            if gate == "entry":
                return self._start_stack_entry(flat_jobs, tab_key or self._current_tab)

        _busy = self._print_busy_state()
        if _busy:
            if stack_entry is None:
                # 忙 ≠ 丢活（2026-11-23 用户需求）：排进「🖨 打印列表」，前面打完自动接上。
                # 攒批第 1 趟（stack_entry 非空）不走这里 —— 它有自己的 _stack_entry_wait。
                return self._enqueue_print_batch(flat_jobs, tab_key, _busy)
            self._log(f"⚠️ 正在{_busy}，不能启动新的打印任务")
            return False
        if self._print_starting:
            self._log("⏳ 正在获取订单号/上报订单，请稍候…")
            return False

        # 打印前兜底：暂存副本若被外部清理（磁盘清理/杀软/手工删 %APPDATA%），
        # 从用户原件（source_path）重建副本；两者都没了才交给 Worker 报「文件不存在」
        for j in flat_jobs:
            _fp = getattr(j, 'file_path', '') or ''
            if not _fp or os.path.isfile(_fp):
                continue
            _src = getattr(j, 'source_path', '') or ''
            if _src and os.path.isfile(_src):
                _new = staging.stage_file(_src)
                if _new and os.path.isfile(_new):
                    j.file_path = _new
                    self._log(f"♻ 暂存副本缺失，已从原文件重建: {os.path.basename(_src)}")
                    continue
            self._log(f"⚠ 文件不可用（原件与暂存副本均缺失）: "
                      f"{j.display_name or os.path.basename(_fp) or _fp}")

        # 打印前校验页码范围：页数已知且范围非法 → 弹一次确认框（确认后按全部页打印）
        invalid_warned = False
        for j in flat_jobs:
            if j.page_count > 0 and j.page_range and j.page_range.strip():
                from printer_config import _parse_range_parts
                if not _parse_range_parts(j.page_range, j.page_count):
                    if not invalid_warned:
                        invalid_warned = True
                        reply = QMessageBox.question(
                            self, "页码范围无效",
                            f"文件「{j.display_name or os.path.basename(j.file_path)}」的页码范围无效。\n"
                            f"将按全部页打印，是否继续？",
                            QMessageBox.Yes | QMessageBox.No, QMessageBox.No,
                        )
                        if reply != QMessageBox.Yes:
                            self._log("🛑 用户取消打印：页码范围无效")
                            return False
                    self._log(f"⚠ 文件「{j.display_name or os.path.basename(j.file_path)}」页码范围无效，将打印全部页")

        # ── 字体缺失闸门（2026-10-31 用户需求）──────────────────────────────
        # 位置讲究：必须在"冻结标签页 / 取号 / 上报订单"**之前** —— 用户在这里点取消，
        # 这一单要原样退出；放后面会留下一张已冻结、已上报、实际没打的订单（现场最怕这个）。
        if not self._font_gate(flat_jobs, interactive=interactive):
            self._print_starting = False
            try:
                self._btn_start.setEnabled(True)
            except (AttributeError, RuntimeError):
                pass
            return False

        # ── 上一单出纸闸门（2026-12-01，Phase 4）──────────────────────────────
        # 位置讲究：字体闸门之后、冻结/取号/上报之前 —— 操作员在这里点了「⏭ 跳过本批」，
        # 这一单必须**原样退出**（没冻结、没取号、没上报，一个字节都没进打印机）。
        # continuation=True 的续篇直接放行（见形参说明）。
        if not continuation and not self._wait_prev_output_gate(interactive=interactive):
            self._print_starting = False
            try:
                self._btn_start.setEnabled(True)
            except (AttributeError, RuntimeError):
                pass
            return False

        self._flat_jobs = flat_jobs
        self._batch_stalled = False      # 新批次：上一次的"半成品"说法不能留到这次
        self._sync_ui_to_config()        # 打印批次所属标签页：默认前台；无障碍后台打印时显式指定（冻结/附加服务/回报据此定位）
        target_key = tab_key or self._current_tab
        self._printing_tab_key = target_key

        # ── 页数守卫：页数还没统计完就**不许开始打印**（2026-10-30 现场 bug）─────────
        # 现场 HN20261030-0021：Word/TXT 刚拖进列表（后台 ConvertWorker 还在转 PDF 数页数）
        # 就点了「开始打印」⇒ 下面几步照常把标签页冻结、按钮禁用，然后用 page_count=0
        # 算出 0 元价格、把一份**页数不全**的订单上报给云端 —— 价格卡住、云端订单也不完整。
        # 所以停在这里：不冻结、不取号、不上报、不打，等统计线程结束再让用户点一次。
        # 按钮此处本来就还没被禁用，显式 setEnabled(True) 只为兜住"上游分支提前禁用"的情形，
        # 绝不能让「开始打印」永久灰掉（这台机器常常无人值守）。
        _pending_stat = self._pending_page_count_stats(flat_jobs)
        if _pending_stat:
            _names = "、".join(_pending_stat[:3])
            _more = f" 等 {len(_pending_stat)} 个文件" if len(_pending_stat) > 3 else ""
            _msg = (f"⏳ 还有 {len(_pending_stat)} 个文件正在统计页数"
                    f"（{_names}{_more}），统计完再点开始打印")
            self._log(_msg)
            try:
                self._status_bar.showMessage(_msg, 8000)
            except (AttributeError, RuntimeError):
                pass
            self._print_starting = False   # 本单没开始，别把取号标记留成脏状态
            try:
                self._btn_start.setEnabled(True)
            except (AttributeError, RuntimeError):
                pass
            return False
        # 页数 0 但**没有**在跑的统计线程（文件损坏 / 转换彻底失败）：页数就是数不出来。
        # 仍然允许开打（否则这单永远打不出去），但明确告知会按 0 页计费上报 ——
        # 只用日志 + 状态栏，不弹模态框：这台机器要能无人值守，不能被一个对话框卡住整条流程。
        _unknown_pages = [j for j in flat_jobs
                          if int(getattr(j, "page_count", 0) or 0) <= 0]
        if _unknown_pages:
            _msg = (f"⚠ 有 {len(_unknown_pages)} 个文件页数未知，将按 0 页计费上报"
                    f"（文件可能损坏或转换失败；云端可人工订正）")
            self._log(_msg)
            try:
                self._status_bar.showMessage(_msg, 8000)
            except (AttributeError, RuntimeError):
                pass

        # 立即冻结标签页 — 一旦开始打印，订单即已固定，不允许任何编辑
        tab = self._config.tabs.get(target_key)
        if tab:
            tab.frozen = True
        # ── 订单创建 / 打印发起时间（2026-11 用户需求 #7）────────────────────
        # created_at 在这里**兜底**写入（正常情况下复制合计/取号那一刻就写过了），
        # 且 _mark_order_created 只在空值时写 —— 已存在的时间戳一律原样保留，
        # 否则"打完一单再来一次"会把同一张订单的创建时间不断往后推。
        created_at = self._mark_order_created(target_key)
        # 打印发起 = 第一次真正开打的时刻（重打/续打不刷新）
        self._mark_print_started(target_key)
        self._save_config()
        self._refresh_tab_display()
        self._log(f"🔒 标签页 {target_key} 已固定，打印完成后不可编辑")
        # 诊断日志：这一单**按什么顺序、哪些集合**打（纸序问题的第一现场；只落文件）
        self._order_dbg_print_plan(flat_jobs, target_key,
                                   note=("攒批" if stack_entry else ""))
        # 立即禁用「开始打印」按钮：取号/上报的等待窗口内用户也能看到打印已开始
        self._btn_start.setEnabled(False)

        # 构造文件数据（在线/离线共用）
        files_data = []
        total = 0.0
        _order_fields = self._order_file_order_fields(flat_jobs, target_key)
        for _pos, j in enumerate(flat_jobs):
            cost = calc_cost(j.page_count, j.copies, j.duplex,
                self._config.simplex_price, self._config.duplex_price,
                j.page_range, job_simplex_pages(j))[0]
            total += cost
            files_data.append({
                "file_name": j.display_name or os.path.basename(j.file_path),
                "copies": j.copies,
                "page_count": j.page_count,
                "cost": round(cost, 2),
                # 单双面标记与实际一致：有效打印页数=1（整份 1 页 / 范围恰好选 1 页）→ 单面
                "duplex": j.duplex if _count_pages_in_range(j.page_range or "", j.page_count or 0) > 1 else "off",
                "page_range": j.page_range,
                **_order_fields[_pos],
            })
        # 附加服务：与界面合计（_update_total_cost）口径一致，从标签页读设置（后台打印读目标标签页）
        tab = self._config.tabs.get(target_key)
        tab_extra = tab.calc_extra_total(total, self._config) if tab else 0.0
        total_price = round(total + tab_extra, 2)
        extra_fields = {
            "delivery_enabled": bool(tab.delivery_enabled) if tab else self._config.delivery_enabled,
            "delivery_location": (tab.delivery_location if tab else self._config.delivery_location),
            "urgency": (tab.urgency if tab else self._config.urgency),
            "cover_page": bool(tab.cover_page) if tab else self._config.cover_page,
            "cover_page_price": (tab.cover_page_price if tab else self._config.cover_page_price),
        }

        # 获取订单号并上传：在线直接上报后端，离线暂存本地数据库
        # 注意：如果标签页已有订单号（用户之前点击了"复制"），则复用该订单号，
        # 避免重复调用 /api/next_order_number 导致订单号浪费。
        # 网络操作放后台线程 + processEvents 保活事件循环，期间云端推送/下载完成信号不被冻结。
        online = self._cloud_client and self._cloud_client.is_connected()
        order_number, uploaded = self._acquire_order_number_and_upload(
            flat_jobs, files_data, total_price, extra_fields, tab, created_at, online,
        )
        if self._closing:
            # 取号/上报等待期间窗口被关闭（closeEvent 已清理）→ 中止本次打印启动
            self._log("⚠️ 窗口已关闭，已取消本次打印启动")
            return False

        # 将订单号写回 jobs（重要：确保封面页等后续流程能读到订单号）
        for j in flat_jobs:
            j.order_number = order_number

        try:
            self._save_config(sync_ui=False)
        except Exception as e:
            logger.warning(f"保存配置失败: {e}")

        # 刷新左下角订单号显示（用户可能未点击"复制"直接点击"开始打印"）
        self._refresh_tab_display()

        self._btn_start.setEnabled(False)
        self._progress_bar.setValue(0)

        # 封面页配置：标签页有独立附加服务设置则读标签页，否则读全局（与计费/上传口径一致）
        cover_page_enabled = bool(tab.cover_page) if tab else self._config.cover_page
        cover_page_config = {
            "simplex_price": self._config.simplex_price,
            "duplex_price": self._config.duplex_price,
            "delivery_enabled": bool(tab.delivery_enabled) if tab else self._config.delivery_enabled,
            "delivery_location": (tab.delivery_location if tab else self._config.delivery_location),
            "delivery_percentages": self._config.delivery_percentages,
            "urgency": (tab.urgency if tab else self._config.urgency),
            "urgency_prices": self._config.urgency_prices,
            "cover_page_price": (tab.cover_page_price if tab else self._config.cover_page_price),
            "pickup_address": self._config.pickup_address,
            "order_number": order_number,
            "created_at": created_at,
        }

        _st_seq, _st_pdf, _st_rot = (stack_entry or (0, "", True))
        # 「上一批第 2 趟可能还在出纸」的计时器：主窗持有、跨 worker 存活（第 2 趟一提交
        # 就返回，worker 收工时纸还在出）。攒批单（stack_entry）只打第 1 趟，不碰它。
        if getattr(self, "_pass2_watch", None) is None:
            self._pass2_watch = pass2_watch.Pass2Watch()
        worker = PrintWorker(
            jobs=flat_jobs,
            printer_name=self._config.printer_name,
            duplex_mode=self._config.duplex_mode,
            keep_temp_pdf=self._config.keep_temp_pdf,
            render_dpi=self._config.render_dpi,
            cover_page=cover_page_enabled,
            cover_page_config=cover_page_config,
            manual_duplex_profile=self._printer_profile(),
            stack_mode=bool(stack_entry),
            stack_out_pdf=_st_pdf,
            stack_seq=int(_st_seq or 0),
            stack_rotate=bool(_st_rot),
            stack_more_pending=lambda: bool(getattr(self, "_stack_entry_wait", None)),
            # 纸张大小：跨文件类型的全局默认（配置里没有这个键的老配置 ⇒ A4）
            paper=self._config.paper_size,
            # 打印缩放：全局默认（选项 → 打印缩放…）；两趟/封面/整叠都从这一份传下去
            scale_mode=self._config.scale_mode,
            scale_percent=self._config.scale_percent,
            pass2_watch=getattr(self, "_pass2_watch", None),
            # 空白页率拆单（2026-11-23 用户需求）：阈值按机型取（自动双面 60% / 人工翻纸 40%）
            blank_split_interactive=True,
            # 2026-12-01 Phase 3：自动双面机型**不弹**拆单确认框 —— 它没有翻纸这回事，
            # "拆开"只买到「两叠分开」，收益由列表里的「单面文件优先打印」按钮更早拿到
            # （那个是操作员主动排好的，还能撤销）。人工翻纸机型维持"先问一句"。
            blank_split_ask=(bool(getattr(self._config, "blank_split_ask", True))
                             and not bool(getattr(self._printer_profile(), "auto_duplex", False))),
            blank_split_threshold=self._config.blank_split_threshold(
                bool(getattr(self._printer_profile(), "auto_duplex", False))),
            # 墨量覆盖率（老配置没有这个键 ⇒ 开）
            coverage_enabled=bool(getattr(self._config, "coverage_enabled", True)),
            # 大作业保护（2026-12-08）：超过阈值的大单分块提交 + 提交前查打印机状态
            big_job_guard=self._config.big_job_guard(),
        )
        # 现场兜底转换（PrintWorker.run 未命中缓存时）也要按任务 md_engine 转换
        worker.set_md_engine_default(self._effective_md_engine())
        # 兜底转换时表格/演示文稿的版式解析（任务自己的 xlsx_options/ppt_options > 全局默认）
        worker.set_default_task_options(self._config.default_task_options or {})
        worker.progress.connect(self._on_progress)
        worker.log_message.connect(self._log)
        worker.job_finished.connect(self._on_job_finished)
        # 「半成品」：第 1 趟打出、第 2 趟没打（跳过/超时/失败）。**不是失败**，
        # 由补救窗接手续打 —— 见 DuplexRemedyDialog / duplex_remedy。
        worker.job_stalled.connect(self._on_job_stalled)
        # 首页（封面）没打出来：整批照打，但这一单缺第一页 —— 不能只留一行日志
        worker.cover_failed.connect(self._on_cover_failed)
        worker.all_finished.connect(self._on_all_finished)
        worker.pdf_cached.connect(self._on_pdf_cached)
        worker.flip_required.connect(self._on_flip_required)
        # 空白页率拆单：问一句要不要拆 / 单面那叠打完等操作员取走（2026-11-23 用户需求）
        worker.blank_split_ask.connect(self._on_blank_split_ask)
        worker.split_pickup.connect(self._on_split_pickup)
        worker.duplex_announce.connect(
            self._on_stack_announce if stack_entry else self._on_duplex_announce)
        worker.duplex_finished.connect(self._on_duplex_finished)
        worker.duplex_plan.connect(self._on_duplex_plan)
        # 本批订单号 → 翻纸窗顶部（2026-12-02 用户要求；攒批不走这个窗，收了也只存着）
        worker.duplex_order.connect(self._on_duplex_order)
        # v7.28：手动双面「走到哪一趟」→ 云端显示层（结算页状态标签用）
        worker.duplex_stage.connect(self._on_duplex_stage)
        # 「上一个任务还在出纸」→ 常驻窗的等待态（不计时）。攒批第 1 趟不发这个信号
        # （`_print_stack_pass1` 只发 duplex_announce，且那边的收件人是 _on_stack_announce）。
        worker.duplex_waiting.connect(self._on_duplex_waiting)
        worker.duplex_speed_sample.connect(self._on_duplex_speed_sample)
        # 上一批第 2 趟可能还在出纸（2026-11-12）：确认态 + 那笔实测（只有确认过才发）。
        worker.duplex_pass2_watch.connect(self._on_duplex_pass2_watch)
        worker.duplex_pass2_sample.connect(self._on_duplex_pass2_sample)
        # 闸门放行、但本批没有手动双面批次接手窗口（单面直打/攒批）→ 把确认态窗口收掉
        worker.duplex_gate_passed.connect(self._on_duplex_gate_passed)
        if stack_entry:
            worker.stack_entry_planned.connect(self._on_stack_entry_planned)
            worker.stack_entry_done.connect(self._on_stack_entry_done)
            worker.stack_entry_drained.connect(self._on_stack_entry_drained)
        self._worker = worker
        worker.start()

        # 攒批单已开打：出纸槽从此被这一叠独占（_stack_gate 据此把别的请求排队）
        if stack_entry:
            self._tick_keepalive(force=True)

        # 人工已开始打印 → 清掉"需人工翻纸"挂起标记（⏸ 标记由自动打印挂起时置位）
        if tab is not None and getattr(tab, "manual_duplex_pending", False):
            tab.manual_duplex_pending = False
            self._save_config()
            self._refresh_tab_display()

        # 上报"开始打印"信号：打印批次实际启动 → 后端用服务器时钟记录 print_started_at（幂等，仅首次）。
        # 覆盖手动 / 无障碍自动 / 预约三类云端订单（task_id≠0）。
        # 只发信号不带时间戳——本机时钟可能不准，跨设备相减会得出错误的等待时长；
        # 时间由后端统一写入，等待时长由后端 calc_wait_seconds() 下发 wait_seconds。
        cloud_tasks: dict[int, list[int]] = {}
        for j in flat_jobs:
            tid = getattr(j, 'task_id', 0)
            oid = getattr(j, 'order_id', 0)
            if tid and oid:
                cloud_tasks.setdefault(oid, []).append(tid)
        if cloud_tasks and self._cloud_client:
            for oid, tids in cloud_tasks.items():
                self._cloud_client.report_start_printing(oid, tids)
        return True

    def _order_file_order_fields(self, jobs, tab_key: str) -> list[dict]:
        """每个文件上报给云端的「顺序 + 集合」字段（Phase 5）。

        顺序 = 列表当前顺序的下标（`sort_index`），集合 = `job.bundle_id` + 显示名。
        集合是**独立文件** `tab_bundles.json` 里的权威数据（旧版客户端不会抹它），
        这里只读不写；读不到就返回空，云端按 `sort_index` 排序、不分组。
        为什么要上报：结算页订单明细、移动端订单详情都按云端的 `sort_index` 渲染，
        不上报就会被按插入 id 排 —— 现场"我明明调了顺序，账单里还是乱的"。
        """
        labels: dict = {}
        try:
            for _b in tab_bundles.bundles_for(self._bundles, str(tab_key)):
                labels[str(_b.get("id", "") or "")] = str(_b.get("label", "") or "")
        except Exception:
            labels = {}
        out = []
        for _idx, _j in enumerate(jobs):
            _bid = str(getattr(_j, "bundle_id", "") or "")
            out.append({
                "sort_index": _idx,
                "bundle_id": _bid,
                "bundle_label": labels.get(_bid, "") if _bid else "",
            })
        return out

    def _cache_local_order_locally(self, order_number: str, files_data, total_price,
                                   created_at: str, tab, *, reason: str = "") -> bool:
        """把「还没换到云端号」的订单先落进本地离线库（防丢单）。

        2026-11-04 现场（L0006~L0009）：在线但**取号失败**时走 -L 临时号，旧代码不写离线库，
        只靠"标签页里那批 job"在重连后换号；用户把已完成的标签页删掉（很常见），
        换号的路就断了 —— 这四单至今没有云端记录，`offline_orders` 里也是空的（结算页缺单）。
        所以任何 -L 兜底都必须立刻落一份本地副本：换号失败还有补报这条路，删标签页也不丢。
        已经是云端号（不含 -L）时什么都不做（幂等，重复调用只存一次）。
        """
        num = str(order_number or "").strip()
        if not num or self._offline_sync is None:
            return False
        _up = num.upper()
        if "-L" not in _up and not _up.startswith("LOCAL-"):
            return False
        try:
            if self._offline_sync.find_pending_by_number(num):
                return False           # 同一个号已经存过
            self._offline_sync.save_order_offline(
                order_number=num,
                files_data=files_data,
                total_price=total_price,
                created_at=created_at,
                owner_name=(tab.owner_name if tab else ""),
                is_admin_print=bool(tab.is_admin_print) if tab else True,
                remark=(tab.remark if tab else ''),
                # 取号幂等键跟着这张单落库（2026-11-19 HN20261119-0040/0041）：离线行以前
                # 没有键，重启后换号只能空手去取号 ⇒ 后端必然发一个新号 ⇒ 同一批纸两条订单。
                request_id=(self._order_request_id(tab) if tab is not None else ""),
            )
            self._log(f"📴 本地单已缓存（{reason or '取号未成功'}）：{num} "
                      f"({len(files_data)} 个文件，换到云端号后自动补报)")
            try:
                self._refresh_offline_badge()
            except Exception:
                pass
            return True
        except Exception as e:
            self._log(f"⚠️ 本地单缓存失败({num}): {e}")
            return False

    def _acquire_order_number_and_upload(
        self, flat_jobs, files_data, total_price, extra_fields, tab, created_at, online,
    ) -> tuple[str, bool]:
        """获取订单号并上报云端（打印启动前）。

        网络请求（GET 取号 / POST 上报）放后台线程执行，主线程用
        QApplication.processEvents 保活事件循环（沿用 closeEvent 的等待模式），
        期间界面不冻结、云端推送/下载完成等信号正常处理。
        返回 (order_number, uploaded)。
        """
        existing_order = ""
        for j in flat_jobs:
            if j.order_number:
                existing_order = j.order_number
                break
        # 这一批是不是**云端订单**（带 task_id = 来自小程序/APP）：是的话它的来源/明细归云端
        # 订单自身维护，**不能**再走 /api/local_orders（那会把 source 改写成 'local'）。
        is_cloud_order = any(int(getattr(j, "task_id", 0) or 0) > 0 for j in flat_jobs)

        # 离线/未配置云端：无网络，本地临时号 + 本地库缓存（快速，主线程直接执行）
        if not online or not self._cloud_client or not (self._cloud_client.api_url and self._cloud_client.auth_token):
            order_number = existing_order or self._generate_local_order_number_l()
            if not existing_order:
                self._log(f"📋 离线模式：已生成本地订单号 {order_number}")
                if self._offline_sync:
                    try:
                        self._offline_sync.save_order_offline(
                            order_number=order_number,
                            files_data=files_data,
                            total_price=total_price,
                            created_at=created_at,
                            owner_name=(tab.owner_name if tab else ""),
                            is_admin_print=bool(tab.is_admin_print) if tab else True,
                            remark=(tab.remark if tab else ''),
                            request_id=(self._order_request_id(tab) if tab is not None else ""),
                        )
                        self._log(f"📴 离线未同步：任务只在本地（离线模式），联网后自动上传 "
                                  f"({len(files_data)} 个文件)")
                        # S1-09：这张单只在本地库里 —— 状态栏角标立刻显示「📴 离线未同步」，
                        # 不要再让它看起来像"已完成"（结算页上没有它）
                        self._refresh_offline_badge()
                    except Exception as e:
                        self._log(f"⚠️ 离线缓存失败: {e}")
            return order_number, False

        self._print_starting = True
        # 取号幂等键（在线取号前生成并落盘）：响应丢包 → 重连换号时拿回同一个号，
        # 不留下空的「已预留」占位单（2026-10-25 现场，见 _order_request_id）。
        req_id = self._order_request_id(tab)
        try:
            result: dict = {}

            def _net():
                try:
                    result.update(self._acquire_order_number_and_upload_net(
                        existing_order, files_data, total_price, extra_fields, tab,
                        created_at, is_cloud_order=is_cloud_order, request_id=req_id))
                except Exception as e:
                    result["order_number"] = ""
                    result["uploaded"] = False
                    self._cloudConnSyncLog.emit(f"⚠️ 订单号获取/上报异常: {e}")

            threading.Thread(target=_net, daemon=True).start()
            # S1-09：取号等待 30s → ORDER_NUMBER_WAIT_S（4s）。超时就用本地临时号开打，
            # 出纸不因为"云端取号慢"被拦住；连线后由换号流程把 -L 换成正式号并补报。
            deadline = time.time() + ORDER_NUMBER_WAIT_S
            while "order_number" not in result and time.time() < deadline:
                QApplication.processEvents(QEventLoop.ExcludeUserInputEvents)
                time.sleep(0.02)
            if self._closing:
                # 等待期间窗口被关闭（closeEvent 已清理标签页）→ 中止，不再启动打印
                return "", False
            if "order_number" not in result:
                # 超时兜底：本地临时号，连线后自动换正式号。
                # 措辞注意（2026-11-24 日志体检）：这里**真的只是等超了**，不代表云端拒绝；
                # 后台线程照常跑完，它的结果（HTTP 状态码 / token 无效）会单独留一行。
                # 旧文案只写「超时」，现场读日志的人会以为网络慢，看不出其实是 403。
                self._log(f"⚠️ 订单号获取超时（>{ORDER_NUMBER_WAIT_S}s），"
                          f"先用本地临时号；后台取号结果稍后见本日志")
                result["order_number"] = self._generate_local_order_number_l()
                # 兜底单必须落本地库：否则用户删掉这个已完成的标签页，这单就再没有换号的路
                self._cache_local_order_locally(
                    result["order_number"], files_data, total_price, created_at, tab,
                    reason="取号超时")
                # 🔴 2026-11-19 现场（成员D那单 HN20261119-0040/0041）：主线程超时放弃之后，
                # 后台取号线程**照样会跑完**并拿着云端号上报 /api/local_orders —— 于是同一次
                # 物理打印有了两个身份：云端 0040（后台线程晚到的）+ 离线库 L0060（主线程兜底的），
                # 重启后换号流程把 L0060 换成 0041 又上报一次 ⇒ 结算页两张一模一样的订单。
                # 现在晚到的云端号要**接管**这个本地临时号（改名离线库 + jobs），换号流程因此
                # 不会再申请第二个号，补报也只落在同一个号上（后端幂等）。
                self._watch_late_order_number(result, result["order_number"], flat_jobs, tab)
            else:
                # 取号失败时 net 分支也会回 -L 临时号（见 _acquire_order_number_and_upload_net），
                # 这里统一补一次本地落库（已是云端号时该函数自己跳过）
                self._cache_local_order_locally(
                    result.get("order_number") or "", files_data, total_price,
                    created_at, tab, reason="取号失败")
            return result.get("order_number") or "", bool(result.get("uploaded", False))
        finally:
            self._print_starting = False

    def _watch_late_order_number(self, result: dict, fallback: str, jobs, tab):
        """盯着「取号超时之后才姗姗来迟的云端号」，来了就接管本地临时号。

        背景（2026-11-19 现场 HN20261119-0040/0041：成员D那单被记了两次）：
        主线程只等 4 秒就退回 -L 临时号开打并落离线库，可后台取号线程**不会被取消**，
        它稍后拿到云端号并照样 POST /api/local_orders —— 同一次物理打印因此有了两个身份。
        重启后换号流程把离线库里那条 -L 换成「另一个新号」再报一次 ⇒ 结算页出现两张
        完全相同的订单。所以这里把晚到的云端号当作**改名**信号，而不是第二张单。
        """
        watch = getattr(self, "_late_number_watch", None)
        timer = getattr(self, "_late_number_timer", None)
        if watch is None:
            watch = []
            self._late_number_watch = watch
        if timer is None:
            timer = QTimer(self)
            timer.setInterval(1000)
            timer.timeout.connect(self._poll_late_order_numbers)
            self._late_number_timer = timer
        # 上一轮全部出队后定时器已停：这里必须重新 start，否则第二次「取号超时」再没人看着
        # （watch 列表在、timer 停着 = 永远等不到接管，重复单原地复发）。
        if not timer.isActive():
            timer.start()
        watch.append({
            "result": result,
            "fallback": str(fallback or ""),
            "jobs": list(jobs or []),
            "tab": tab,
            # 90 秒还没等到就不等了（网络恢复后换号流程会把离线行换成正式号，那条路仍然稳）
            "until": time.time() + 90.0,
        })

    def _poll_late_order_numbers(self):
        """主线程定时器：检查后台取号线程是否在超时之后拿到了云端号。"""
        watch = list(getattr(self, "_late_number_watch", []) or [])
        if not watch:
            timer = getattr(self, "_late_number_timer", None)
            if timer is not None:
                timer.stop()
            return
        now = time.time()
        keep = []
        for item in watch:
            fallback = item.get("fallback") or ""
            cloud = str((item.get("result") or {}).get("order_number") or "")
            upper = cloud.upper()
            late = bool(cloud) and cloud != fallback and "-L" not in upper \
                and not upper.startswith("LOCAL-")
            if late:
                self._adopt_late_order_number(fallback, cloud,
                                              item.get("jobs") or [], item.get("tab"))
                continue
            if now < float(item.get("until") or 0):
                keep.append(item)
        self._late_number_watch = keep
        if not keep:
            timer = getattr(self, "_late_number_timer", None)
            if timer is not None:
                timer.stop()

    def _adopt_late_order_number(self, fallback: str, cloud: str, jobs, tab):
        """把本地临时号换成晚到的云端号（离线库 + jobs + 标签页），不留第二个身份。"""
        fallback = str(fallback or "")
        cloud = str(cloud or "")
        if not fallback or not cloud or fallback == cloud:
            return
        touched = 0
        for j in list(jobs or []):
            cur = str(getattr(j, "order_number", "") or "")
            if cur in ("", fallback):
                j.order_number = cloud
                touched += 1
        if tab is not None:
            for j in list(getattr(tab, "jobs", []) or []):
                if str(getattr(j, "order_number", "") or "") in ("", fallback):
                    j.order_number = cloud
                    touched += 1
        try:
            if self._offline_sync:
                self._offline_sync.rename_order_number(fallback, cloud)
                if tab is not None:
                    self._offline_sync.set_request_id(cloud, self._order_request_id(tab))
        except Exception as e:
            logger.warning(f"晚到云端号改名失败（{fallback} → {cloud}）: {e}")
        try:
            order_thumbs.rename_order(fallback, cloud)   # 缩略图目录跟着换号（2026-11-21）
        except Exception as e:  # noqa: BLE001
            logger.warning(f"晚到云端号改名时缩略图目录没跟上（{fallback} → {cloud}）: {e}")
        try:
            self._save_config(sync_ui=False)
        except Exception as e:
            logger.warning(f"晚到云端号保存配置失败: {e}")
        self._log(f"📋 晚到的云端号已接管本地临时号：{fallback} → {cloud}"
                  f"（{touched} 个任务；这一单不会再报第二次）")
        try:
            self._refresh_offline_badge()
        except Exception:
            pass
        try:
            self._tabDisplayRefresh.emit()
        except Exception:
            pass

    def _acquire_order_number_and_upload_net(
        self, existing_order, files_data, total_price, extra_fields, tab, created_at,
        is_cloud_order: bool = False, request_id: str = "",
    ) -> dict:
        """后台线程：云端取号 + 订单上报（网络部分）。

        不直接操作 GUI：日志经 _cloudConnSyncLog 信号回主线程。
        仅在线路径使用（离线路径由 _acquire_order_number_and_upload 主线程处理）。
        `is_cloud_order`：本批任务是云端订单（带 task_id）→ **不**再走 /api/local_orders，
        否则后端会把那行订单的 source 改写成 'local'（现场：小程序订单变「本地」）。
        `request_id`：取号幂等键（见 `_order_request_id`）——响应丢了也能拿回同一个号。
        """
        client = self._cloud_client
        api_url = client.api_url if client else ""
        # S1-01：一律用**本机设备 token**（`auth_token`＝device_token 优先、缺失才回退全局 token）。
        # 2026-11-04 服务端轮换了全局 TOKEN（旧值 403「token 无效」），这里若还读 `client.token`，
        # 每一单取号都会 403 → 退化成 -L 本地号，只能等下次启动换号才上云（现场 2026-11-04/05
        # 全天如此）。换号路径 gui.py:12973 早已用 auth_token，所以同一接口在那里能成功。
        token = client.auth_token if client else ""
        order_number = ""
        uploaded = False

        def _upload(num: str) -> bool:
            # 本地临时号不是云端号（云端没有这一行）：按它上报只会造出一条"号长得像本地号"
            # 的订单，重连换号时再建一条 ⇒ 重复/错账。调用方本该先取号（见下方 existing_order
            # 分支），这里是最后一道兜底。
            _up = str(num or "").upper()
            if not _up or "-L" in _up or _up.startswith("LOCAL-"):
                self._cloudConnSyncLog.emit(
                    f"ℹ 本地临时号 {num or '(空)'}：不上报 /api/local_orders（等换号后同步流程补报）")
                return False
            try:
                resp = http_requests.post(
                    f"{api_url}/api/local_orders",
                    headers=auth_headers(token, client.client_id),
                    json={
                        "order_number": num,
                        "status": "sent",
                        "total_price": total_price,
                        "files": files_data,
                        "created_at": created_at,
                        # 接收设备（多设备接单）：本机 client_id，后端据此记录订单「接单设备」
                        "client_id": client.client_id,
                        # 订单归属（v24）：谁处理了这笔订单 + 是否管理员自行打印
                        "owner_name": (tab.owner_name if tab else DEFAULT_OWNER_NAME),
                        "is_admin_print": bool(tab.is_admin_print) if tab else True,
                        # 订单备注（标签页级，覆盖后端）
                        "remark": (tab.remark if tab else ''),
                        # 附加服务上报（与计费口径一致）
                        **extra_fields,
                    },
                    timeout=10,
                )
                if resp.ok and resp.json().get("success"):
                    self._cloudConnSyncLog.emit(f"📋 订单已上报云端: {num} ({len(files_data)} 个文件)")
                    return True
                # 2026-11-24 日志体检：这里原来只 emit 到同步面板，日志文件里查不到状态码，
                # 于是服务端那 48 次 POST /api/local_orders 403（token 无效）在本地完全无痕。
                # logger.warning 一行保底：状态码 + 正文摘要，便于和服务端 journald 对账。
                logger.warning(
                    "订单上报云端失败: %s → HTTP %s %s",
                    num, getattr(resp, "status_code", "?"),
                    str(getattr(resp, "text", "") or "")[:200])
                self._cloudConnSyncLog.emit(f"⚠️ 订单上报云端失败: {resp.text[:200] if resp.text else '无响应'}")
            except Exception as e:
                logger.warning("订单上报云端异常: %s → %s: %s", num, type(e).__name__, e)
                self._cloudConnSyncLog.emit(f"⚠️ 订单上报云端失败: {e}")
            return False

        if existing_order:
            # 复用已有的订单号（来自之前的"复制"操作），在线时直接上传。
            # 🔴 但**云端订单**绝不能再上报到 /api/local_orders：那会把后端那行小程序/APP
            #   订单的 source 改写成 'local'（2026-10-18 现场：小程序订单打印后在结算页
            #   显示「本地」）。云端单的完成/失败由 print_success / print_failed（按 task_id）
            #   回报，这里跳过即可。
            #   `existing_order` 由调用方按"第一个带 order_number 的 job"选出；本层拿不到
            #   jobs 列表，故由调用方把"是不是云端单"判好传进来（`is_cloud_order`）。
            if is_cloud_order:
                self._cloudConnSyncLog.emit(
                    f"ℹ 云端订单 {existing_order}：本机不再重复上报本地订单"
                    f"（来源由云端订单自身维护，避免被改写成「本地」）")
                return {"order_number": existing_order, "uploaded": False}
            # 本地临时号（-L / LOCAL-，上一轮取号失败/离线留下的）**不是云端号**：
            # 按它上报会在云端建出一条怪号订单，随后换号流程还会再建一条。
            # 所以当作"还没有订单号"重新取号 —— 带同一把取号键（request_id）时，
            # 服务端会把上次丢包时已建好的占位单号还回来，正好把那份空预留写满。
            _existing_upper = str(existing_order).upper()
            if "-L" in _existing_upper or _existing_upper.startswith("LOCAL-"):
                self._cloudConnSyncLog.emit(
                    f"ℹ 本地临时号 {existing_order} 尚未换成云端号：先取号再上报"
                    f"（不按本地号建单）")
                existing_order = ""
            else:
                self._cloudConnSyncLog.emit(f"📋 复用已有订单号: {existing_order}")
                return {"order_number": existing_order, "uploaded": _upload(existing_order)}

        # 在线：从后端获取全局唯一订单号（同时后端创建 reserved 占位记录）——
        # 预留即带当前标签页归属，避免上报失败时占位单无归属
        # request_id：取号幂等键。响应丢包时服务端其实已经建好占位单，凭这把钥匙重试能拿回
        # **同一个号**（否则每次重试都新建占位单 → 云端一堆空的「已预留」）。
        # token 走请求头（S0-06：query 里的 token 会进 nginx 访问日志）；params 只放业务字段。
        _params = self._current_owner_params()
        if request_id:
            _params["request_id"] = request_id
        try:
            resp = http_requests.get(
                f"{api_url}/api/next_order_number",
                headers=auth_headers(token, getattr(client, "client_id", "")),
                params=_params,
                timeout=5,
            )
            if resp.ok:
                data = resp.json()
                if data.get("success"):
                    order_number = data.get("order_number", "")
                else:
                    # 200 但业务失败（token 失效/设备未授权/后台限流…）以前完全静默，
                    # 现场只能从"怎么又变成 -L 了"反推。留一行原文便于事后定位。
                    logger.warning(
                        f"取号被云端拒绝（HTTP {resp.status_code}）："
                        f"{str(data.get('message') or data)[:200]}")
                    self._cloudConnSyncLog.emit(
                        f"⚠ 云端拒绝发号：{str(data.get('message') or '未知原因')[:80]}")
            else:
                # 非 2xx：状态码 + 响应正文前 200 字（502/网关错误常带 HTML）
                logger.warning(
                    f"取号失败：HTTP {resp.status_code} {str(getattr(resp, 'text', '') or '')[:200]}")
                # 401/403 = 凭据问题，不是网络问题：不给提示的话现场只会看到"每单都变 -L"，
                # 而 token 失效要靠人点「重新签发本机 token」才能恢复（2026-11-04 轮换现场）。
                _hint = ""
                if resp.status_code in (401, 403):
                    _hint = "，token 已失效：设置里点「🔑 重新签发本机 token」"
                self._cloudConnSyncLog.emit(
                    f"⚠ 云端发号失败：HTTP {resp.status_code}{_hint}（将用本地临时号先打）")
        except Exception as e:
            logger.warning(f"获取云端订单号失败: {e}")
            self._cloudConnSyncLog.emit(f"⚠ 云端发号异常：{e}（将用本地临时号先打）")

        if not order_number:
            # 获取订单号失败，回退到本地临时号（-L，连线后自动换正式号）
            order_number = self._generate_local_order_number_l()
            # 这一单会先落本地离线库（见 _cache_local_order_locally）——不许静默丢
            logger.info(f"取号失败，改用本地临时号 {order_number}（换到云端号后自动补报）")

        # 上传订单信息到后端（将 reserved 占位更新为 sent）
        return {"order_number": order_number, "uploaded": _upload(order_number)}

    def _on_all_finished(self, success_count: int, fail_count: int):
        """全部任务完成。标签页已固定，不允许再次打印或编辑。"""
        _finished_worker = self._worker
        self._worker = None
        # 判据不能只看 `_stack_pending_ctx`：旧写法在"攒批单第 1 趟还在打时点了第二单"
        # 的情况下 ctx 会被覆盖/清空（那次启动被忙检查拒绝），于是本方法把第 1 趟的结束
        # 当成普通批次，报出「全部 0 个任务已完成打印并回报成功」。worker 自己知道它是不是
        # 攒批单（`_stack_mode`），作为兜底判据（2026-10-21）。
        was_stack_entry = (
            bool(getattr(self, "_stack_pending_ctx", None))
            or bool(getattr(_finished_worker, "_stack_mode", False)))
        self._all_printed = (fail_count == 0)
        # 打印批次结束：清除后台打印上下文（下次打印回到前台标签页语义）
        self._printing_tab_key = ""

        if was_stack_entry:
            # ── 攒批单的第 1 趟结束（不是整批完成！）──
            # 本单的任务**不能**在这里收尾：纸只是打了一半，第 2 趟还没打。
            # 真正的收尾在 _finish_stack_entries（整叠第 2 趟打完/放弃时）。
            self._stack_pending_ctx = {}
            self._all_printed = False
            self._status_label.setText(
                f"🖐 攒批中：已堆 {self._stack.count} 单 / {self._stack.total_sheets} 张纸"
                f"（第 2 趟待确认）")
            if self._stack.entries:
                self._log(f"🖐 攒批第 1 趟结束：整叠 {self._stack.count} 单 / "
                          f"{self._stack.total_sheets}/{self._stack.capacity} 张纸")
                self._refresh_stack_dialog()
            self._sync_stack_button()
            self._tick_keepalive(force=True)
            # 打印机空闲了 → 若有被容量/方向挡住的请求排队，提示操作员先打第 2 趟
            if self._stack_wait:
                blocked = len(self._stack_wait)
                self._log(f"⏸ 还有 {blocked} 个打印请求在等这一叠打完第 2 趟"
                          f"（出纸槽 {self._stack.total_sheets}/{self._stack.capacity} 张）")
                if self._stack.total_sheets >= self._stack.capacity:
                    self._log("⚠ 出纸槽已达容量上限：请点「▶ 开始第 2 趟」腾空出纸槽")
            # 打印机刚从第 1 趟空出来 → 把排队等着"接着打第 1 趟"的新单顺次放行
            self._drain_stack_entry_queue()
            return

        total = success_count + fail_count
        status = "✅ 全部成功" if fail_count == 0 else f"⚠️ 成功 {success_count} / 失败 {fail_count}"
        # 🟡-E4：首页（封面）没打出来时，整批的「成功」是真的（文件都出来了），
        # 但这一单缺一页纸 —— 不能只在日志里留一句。这里把它带进收尾结论。
        _cover_notes = list(getattr(self, "_cover_failed_notes", []) or [])
        if _cover_notes:
            status += f"／⚠️ 首页未打出 {len(_cover_notes)} 次"
            self._log("⚠ 首页（封面）没打出来：" + "；".join(_cover_notes[-3:])
                      + " —— 其余文件已照常打印，请人工补打这一页")
            self._cover_failed_notes = []
        if getattr(self, "_batch_stalled", False):
            # 「跳过」不是失败：这批里有一单只出了第 1 趟的纸，既没打错也没打完。
            # 所以不能报「全部成功」（纸只有一半），也不能报「失败」（纸打了一半）。
            try:
                _pend = int(duplex_remedy.pending_count())
            except Exception:
                _pend = 0
            status = f"⚠️ 有半成品待补救（待处理 {_pend} 批）"
            self._log("⚠ 本批有任务只打了第 1 趟 → 已记入「半成品补救」："
                      "选项 → ⚠ 半成品补救… 里补打第 2 趟 / 整单重打 / 作废")
        self._status_label.setText(f"🔒 已完成：{status}（共 {total} 个任务）")
        # 普通批次刚打完：纸已经进了出纸槽、但操作员未必马上拿走。记下时刻，攒批第 1 趟
        # 在 STACK_TRAY_SETTLE_SEC 内不往这一槽里堆新纸（2026-11-02 事故，见该常量注释）。
        # 攒批单的第 1 趟不走这里（上面已 return）—— 那些纸本来就是要留在槽里的。
        self._last_tray_risk_ts = time.time()

        if getattr(self, "_batch_stalled", False):
            # 半成品优先提示：纸还在出纸槽里，别把它当"打完了"收走或接着用这一槽。
            QMessageBox.warning(
                self, "打印完成（有半成品）",
                f"全部 {total} 个任务处理完毕。\n成功: {success_count}\n失败: {fail_count}\n\n"
                f"⚠️ 其中有批次只打了第 1 趟（第 2 趟没打）：纸还在出纸槽里，"
                f"已记入「半成品补救」。\n请用 选项 → ⚠ 半成品补救… 补打第 2 趟"
                f"（或整单重打 / 作废）。\n\n"
                f"⚠️ 该标签页已锁定，不可编辑。如需重试失败文件，请新建标签页。\n详情请查看日志。"
            )
        elif fail_count > 0:
            QMessageBox.warning(
                self, "打印完成（有错误）",
                f"全部 {total} 个任务处理完毕。\n成功: {success_count}\n失败: {fail_count}\n\n"
                f"⚠️ 该标签页已锁定，不可编辑。如需重试失败文件，请新建标签页。\n详情请查看日志。"
            )
        else:
            self._log(f"🔒 全部 {total} 个任务已完成打印并回报成功！标签页已锁定。")
            if _cover_notes:
                QMessageBox.warning(
                    self, "打印完成（缺首页）",
                    f"全部 {total} 个任务处理完毕。\n\n"
                    f"⚠️ 其中 {len(_cover_notes)} 次「首页（封面）」没打出来，"
                    f"这些单的纸缺第一页：\n"
                    + "\n".join(f"· {_n}" for _n in _cover_notes[-5:])
                    + "\n\n其余文件已照常打印 —— 需要的话请人工补打首页。"
                )

        # 无障碍自动打印重试队列：打印机空闲后补打忙时丢弃的订单（只打未完成的，已打的不重打）
        # 2026-12：补打保持后台（不切换前台标签页），与无障碍订单「后台创建标签页」一致
        self._drain_auto_print_retry()

        # 打印机空闲了 → 先接着打排队等第 1 趟的攒批单（连续堆纸），
        # 再放行攒批期间被挡住的其它排队请求（纸叠已打完时才会真的开打）
        self._drain_stack_entry_queue()
        self._drain_stack_wait_queue()

        # 打印列表（2026-11-23 用户需求）：这一批打完了 ⇒ 队首那一批顺次开打。
        # 放进 singleShot：本方法还在收尾（信号、状态栏、按钮态刚改），直接递归启动会和
        # 外层状态打架；600 ms 也留给操作员"看见这一批打完了"的时间。
        if getattr(self, "_print_queue", None):
            QTimer.singleShot(600, lambda: self._drain_print_queue("上一批打完"))

    # ──────── 无障碍自动打印重试队列（排空 / 自驱动抽水）────────

    def _drain_auto_print_retry(self) -> bool:
        """排空无障碍自动打印重试队列的**队首**：能启动 / 已无意义才出队，否则留队。

        2026-11-02 从 `_on_all_finished` 里原样搬出来（判断逻辑一字未改），因为入队原因
        不止"打印机忙"：**页数还没统计完**（`_pending_page_count_stats` 返回非空）同样会让
        `_start_print_worker` 返回 False 而入队 —— 但那时上一批打印早就打完了，没人再来
        调这个排空函数，订单只能干等到"下一次随便哪一批收尾"才被带出来。
        现场 HN20261102-0023（无障碍 / auto_print=1 / schedule_mode=now / 5 个文件）：
        13:38:01 入队（3 个 Office 文件还在转 PDF 数页数），13:40:00 才被上一批的收尾带出来
        —— 白等 2 分钟，看着像"无障碍单没自动开打"。现在 `_pump_auto_print_retry()`
        每 2 秒自己驱动一次，不必再等别人收尾。

        返回 True = 队首已出队（开打了 / 本来就没用了）；False = 队列空或本次没能启动。
        """
        # 🔴 2026-11-12 现场（HN20261112-0023 超时 + 进程直接崩掉）：
        # `_start_print_worker` 里的「取订单号」会 `QApplication.processEvents` 跑**嵌套事件循环**
        # （最长 ORDER_NUMBER_WAIT_S），期间 `_on_all_finished` / 2 秒抽水定时器完全可能再进来一次。
        # 旧代码在嵌套那次已经弹出队首后，外层接着 `pop(0)` ⇒ `IndexError: pop from empty list`；
        # 它抛在 Qt 槽里等于整个进程被判死（PySide6 会 abort），打印中的作业再也不会回报结果，
        # 云端 3 分钟后把这单标成 timeout —— 结算页里看不到它是"果"，进程崩在这里才是"因"。
        # 两道锁：① 重入闸门（嵌套那次直接退让，由外层统一收尾）；② 出队只认「队首还是我这条」。
        if getattr(self, "_auto_retry_draining", False):
            return False
        self._auto_retry_draining = True
        try:
            return self._drain_auto_print_retry_once()
        finally:
            self._auto_retry_draining = False

    def _drain_auto_print_retry_once(self) -> bool:
        """`_drain_auto_print_retry` 的实际逻辑（外层已持 `_auto_retry_draining` 闸门）。"""
        _before = len(self._auto_print_retry)
        if self._auto_print_retry:
            item = self._auto_print_retry[0]     # 先看队首：确认能启动才出队（防启动失败静默丢单）
            tab_key = item.get("tab_key", "")
            order_id = item.get("order_id", 0)
            tab = self._config.tabs.get(tab_key) if tab_key else None
            if tab is None and order_id:
                # P1（审计 2026-12）：tab_key 可能因标签页重编号/删除而失效 ——
                # 按订单号反查真正的标签页兜底，绝不按旧 key 猜（否则会打错订单）。
                found = self._find_tab_key_by_order_id(order_id)
                if found:
                    tab_key = found
                    tab = self._config.tabs[found]
                    self._log(f"⚡ 补打订单 #{order_id}: 标签页已重编号，按订单号定位到标签页 {tab_key}")
            # 同一订单还有文件在防抖窗口里等入页 ⇒ 先别打（这条覆盖 `_on_all_finished`
            # 直接调进来的路径，它不经过 `_pump_auto_print_retry` 的预检）。
            if self._auto_print_order_still_collecting(order_id):
                self._arm_auto_print_retry_timer()
                return False
            if tab is not None and tab.jobs:
                # 半成品（remedy_pending）不算"未打印"：重打会把第 1 趟再出一遍，
                # 纸叠里多一套单面纸，补第 2 趟必然串页。它们由「半成品补救」窗接管。
                pending = [j for j in tab.jobs
                           if not getattr(j, 'sent', False)
                           and not str(getattr(j, 'remedy_pending', '') or '').strip()]
                _stalled_only = (not pending) and any(
                    str(getattr(j, 'remedy_pending', '') or '').strip() for j in tab.jobs)
                if _stalled_only:
                    self._pop_retry_head(item)
                    self._log(f"⚠ 补打订单 #{order_id} 只剩半成品（第 1 趟已打出），"
                              f"改由 选项 → ⚠ 半成品补救… 处理，本次不重打")
                elif pending:
                    self._log(f"⚡ 打印机空闲，补打订单 #{order_id}（标签页 {tab_key}，{len(pending)} 个未打印文件）")
                    if self._start_print_worker(pending, tab_key=tab_key,
                                                interactive=False, continuation=True):
                        self._pop_retry_head(item)
                    else:
                        # 🔴-B4-3：旧写法"先 pop 再启动"，启动失败（刚好又忙 / 正在取号）
                        # 就**静默丢单**，订单永远不打也不上报。改为留在队首，下次补打再试。
                        self._log(f"⚠ 补打订单 #{order_id} 本次未能启动（打印机忙/取号中），"
                                  f"保留在重试队列等待下次")
                else:
                    self._pop_retry_head(item)
                    self._log(f"⚠ 重试订单 #{order_id} 标签页 {tab_key} 已全部打印完成，跳过补打")
            else:
                self._pop_retry_head(item)
                self._log(f"⚠ 重试订单 #{order_id} 标签页 {tab_key or '(已删除)'} 已无文件，跳过补打")
        # 队列里还有下一单 → 继续自驱动（本次没启动成功也靠它再试，绝不静默留在队列里）
        if self._auto_print_retry:
            self._arm_auto_print_retry_timer()
        return len(self._auto_print_retry) < _before

    def _pop_retry_head(self, item: dict) -> bool:
        """只有「队首还是我这一条」时才出队，返回是否真的弹出了。

        2026-11-12 现场：`_start_print_worker` 会在取订单号时跑嵌套事件循环，另一条路径
        （`_on_all_finished` / 抽水定时器）可能在它返回前就把同一条队首处理掉了；
        外层再 `pop(0)` 就是 `IndexError: pop from empty list` —— 在 Qt 槽里=进程被杀。
        按对象身份核对，既治好崩溃，也保证同一单不会被两条路径各打一次。
        """
        try:
            if self._auto_print_retry and self._auto_print_retry[0] is item:
                self._auto_print_retry.pop(0)
                return True
        except (AttributeError, RuntimeError):
            pass
        return False

    def _auto_print_order_downloads_pending(self, order_id) -> list:
        """该订单是否还有文件没下载完（任务已收到、状态仍是 pending/downloading）。

        2026-11-23 现场 HN20261122-0024（成员C / 3 个文件 / 全双面 / 需人工翻纸）：
        #3216/#3217/#3218 三个任务同时推送，但下载完成时间差 30 秒（22:00:33 / 22:01:03 /
        22:01:08）。旧逻辑只要第一个文件 ready 就起 8 秒防抖，到点只拿这 1 个文件建标签页
        并开打，另两个 30 秒后才就绪、又各自建页 ⇒ 同一订单被劈成两批（多翻一次纸）。
        本机唯一能判断「整单到齐」的依据就是这里：`_cloud_tasks` 里同订单还有没 ready 的任务。
        返回这部分任务（非空 = 先别抢跑）；超过 AUTO_PRINT_ORDER_SETTLE_MS 则放行并留日志。
        """
        if not order_id:
            return []
        try:
            waiting = [
                t for t in (getattr(self, "_cloud_tasks", None) or {}).values()
                if getattr(t, "order_id", None) == order_id
                and getattr(t, "status", "") in ("pending", "downloading")
                and getattr(t, "task_id", 0) not in self._processed_cloud_tasks
            ]
        except (AttributeError, RuntimeError):
            return []
        if not waiting:
            try:
                self._auto_print_settle_since.pop(order_id, None)
            except (AttributeError, RuntimeError):
                pass
            return []
        now = time.monotonic()
        try:
            since = self._auto_print_settle_since.get(order_id)
            if since is None:
                self._auto_print_settle_since[order_id] = now
                self._log(f"⚡ 订单 #{order_id}：还有 {len(waiting)} 个文件没下载完，"
                          f"等齐再一次性建页开打（最多等 {AUTO_PRINT_ORDER_SETTLE_MS // 60000} 分钟）")
            elif (now - since) * 1000.0 >= AUTO_PRINT_ORDER_SETTLE_MS:
                self._auto_print_settle_since.pop(order_id, None)
                self._log(f"⚠ 订单 #{order_id}：等文件下载超过 {AUTO_PRINT_ORDER_SETTLE_MS // 60000} 分钟，"
                          f"先用已就绪的文件开打")
                return []
        except (AttributeError, RuntimeError, TypeError):
            pass
        return waiting

    def _auto_print_order_still_collecting(self, order_id) -> bool:
        """同一订单是否还有文件在收集（防抖队列里等批量入页，或还没下载完）。

        2026-11-18 现场 HN20261118-0051（订单 #1451 / 3 个文件 / 全双面 / 需人工翻纸）：
        21:11:58 第一个文件就绪并起 8 秒防抖，21:12:06 防抖到期时只有它一个文件；
        21:12:07 就绪的第二个文件把防抖重置到 21:12:17 —— 可中间 21:12:09 重试队列的抽水
        看到「标签页里已经有 job」就开打了，于是这单被劈成两批：先 1 个文件 6 张纸，
        另 2 个文件 5 张纸等下一轮收尾再打，整单多翻一次纸、spooler 里多两个作业。

        2026-11-23 HN20261122-0024 补上另一半：文件**还没下载完**时根本不在防抖队列里，
        只查 `_auto_print_queue` 会漏（现场第一个文件到点就开打，另两个还在下载）。

        抽水 / 排空都必须先问这一句：**同一订单还在收集文件就别抢跑**，等防抖把其余文件
        并进同一标签页（`_find_tab_for_order` 会复用）后由 `_process_auto_print_order`
        一次性开打（它取的本来就是「该标签页里所有未 sent 的 job」）。
        """
        if not order_id:
            return False
        try:
            if self._auto_print_queue.get(order_id):
                return True
        except (AttributeError, RuntimeError):
            return False
        return bool(self._auto_print_order_downloads_pending(order_id))

    def _pump_auto_print_retry(self) -> None:
        """定时抽水：能打就打；此刻打不了（打印中 / 页数还在统计）就 2 秒后再来一次。

        与 `_on_all_finished` 里那次排空的区别：那边是"上一批刚打完"的事件驱动，这边是
        定时驱动 —— 专门覆盖"入队时打印机本来就空着、只是页数还没统计完"的情形
        （2026-11-02 现场，见 `_drain_auto_print_retry` 的 docstring）。
        预检放在这里（而不是让 `_start_print_worker` 反复返回 False）：它有副作用 ——
        会在日志里刷「⏳ 还有 N 个文件正在统计页数」「已有打印任务正在进行」。
        """
        if not getattr(self, "_auto_print_retry", None):
            return
        try:
            if ((self._worker is not None and self._worker.isRunning())
                    or (self._stack_flush_worker is not None and self._stack_flush_worker.isRunning())
                    or self._print_starting):
                self._arm_auto_print_retry_timer()     # 打印机正忙 / 正在取号：下次 tick 再说
                return
            # 攒批模式（第 1 趟堆在出纸槽里等第 2 趟）期间绝不插新单 ——
            # 「出纸槽独占」是攒批四铁律之一：插进去的纸会和整叠混在一起，第 2 趟页序全乱。
            # 旧实现里重试队列只在批次收尾排空，天然避开了攒批；现在定时器自己驱动，
            # 必须显式让路（`docs/攒批模式.md`）。
            if (getattr(self, "_stack_pending_ctx", None)
                    or getattr(getattr(self, "_stack", None), "entries", None)):
                self._arm_auto_print_retry_timer()
                return
        except (AttributeError, RuntimeError):
            pass
        # 队首那单还有文件在转 PDF 数页数 → 等它们统计完（避免刷屏日志，也避免按 0 页上报）
        item = self._auto_print_retry[0]
        tab_key = item.get("tab_key", "")
        order_id = item.get("order_id", 0)
        # 同一订单还在防抖收集文件（其余文件马上会并进同一标签页）⇒ 别抢跑，见
        # `_auto_print_order_still_collecting`（2026-11-18 HN20261118-0051 被劈成两批）。
        if self._auto_print_order_still_collecting(order_id):
            self._arm_auto_print_retry_timer()
            return
        tab = self._config.tabs.get(tab_key) if tab_key else None
        if tab is None and order_id:
            found = self._find_tab_key_by_order_id(order_id)
            if found:
                tab = self._config.tabs.get(found)
        pending = [j for j in (tab.jobs if tab is not None else [])
                   if not getattr(j, 'sent', False)]
        if pending and self._pending_page_count_stats(pending):
            self._arm_auto_print_retry_timer()
            return
        self._log(f"⚡ 自动打印重试队列：订单 #{order_id} 现在可以开打"
                  f"（不再等下一批收尾，见 2026-11-02 现场）")
        self._drain_auto_print_retry()
        if self._auto_print_retry:
            self._arm_auto_print_retry_timer()

    def _arm_auto_print_retry_timer(self, delay_ms: int = 2000) -> None:
        """`delay_ms` 后抽水一次（单次定时器；已经在跑就不重置，避免无限延后）。"""
        try:
            timer = getattr(self, "_auto_print_retry_timer", None)
            if timer is not None and timer.isActive():
                return
            if timer is None:
                timer = QTimer(self)
                timer.setSingleShot(True)
                timer.timeout.connect(self._pump_auto_print_retry)
                self._auto_print_retry_timer = timer
            timer.start(int(delay_ms))
        except (AttributeError, RuntimeError):
            pass

    def _on_about(self):
        """关于对话框。"""
        QMessageBox.about(
            self, "关于 HN 本地打印工具",
            f"<h3>HN 本地打印工具 v{APP_VERSION}</h3>"
            "<p>本地文件一键打印工具，支持多种文件格式。</p>"
            "<p>支持拖放添加、自动计费、浅色/深色主题切换。</p>"
            "<hr>"
            "<p>核心流程：文件 → PDF → Windows 原生 GDI 打印</p>"
            "<p>外部工具（可选）：LibreOffice | wkhtmltopdf | SumatraPDF</p>"
            "<p>技术：PySide6 + PyMuPDF + PyPDF2 + python-docx</p>"
            "<hr>"
            "<p><b>⚠ 仅用于学习用途</b></p>"
            "<p>GitHub: <a href='https://github.com/huonanwholovecomputer/h_n-printer'>"
            "github.com/huonanwholovecomputer/h_n-printer</a></p>"
        )

    def _on_self_check(self):
        """自检：检查外部工具和 COM 引擎状态。"""
        from converter import _find_libreoffice, _find_wkhtmltopdf, get_available_engines
        from converter import _warm_word_running, _warm_wps_running
        from pdf_printer import _find_sumatra_pdf

        def _status_icon(ok: bool) -> str:
            return "✅" if ok else "❌"

        def _status_text(ok: bool, detail: str = "") -> str:
            icon = _status_icon(ok)
            if ok:
                return f"{icon} <span style='color:#4a9;font-weight:bold'>可用</span> {detail}"
            else:
                return f"{icon} <span style='color:#c55;font-weight:bold'>不可用</span> {detail}"

        rows = []

        # ── 外部工具 ──
        lo = _find_libreoffice()
        rows.append(("LibreOffice<br><small>(Office→PDF)</small>",
                     _status_text(lo is not None, f"<small>{lo or ''}</small>")))

        wk = _find_wkhtmltopdf()
        rows.append(("wkhtmltopdf<br><small>(Markdown→PDF；HTML 已不支持)</small>",
                     _status_text(wk is not None, f"<small>{wk or ''}</small>")))

        sumatra = _find_sumatra_pdf()
        rows.append(("SumatraPDF<br><small>(备用打印)</small>",
                     _status_text(sumatra is not None, f"<small>{sumatra or ''}</small>")))

        # ── COM 引擎 ──
        engines = get_available_engines()
        word_ok = engines.get("word", False)
        wps_ok = engines.get("wps", False)
        lo_ok = engines.get("libreoffice", False)

        ww = " (已预热)" if _warm_word_running else ""
        wps_w = " (已预热)" if _warm_wps_running else ""

        rows.append(("<hr><b>COM 引擎</b>", ""))
        rows.append(("Microsoft Word COM", _status_text(word_ok, ww)))
        rows.append(("WPS Office COM", _status_text(wps_ok, wps_w)))
        rows.append(("LibreOffice 无头模式", _status_text(lo_ok)))

        # ── 云端 Word 引擎（2026-10-26 晚：隐式规则，没有开关）──
        rows.append(("<hr><b>云端 Word 引擎</b>", ""))
        rows.append(("放行规则",
                     "<span style='color:#4a9;font-weight:bold'>顾客内容强制 LibreOffice</span>"
                     "<br><small>云端 .doc/.docx 一律用 LibreOffice（不执行宏）⇒ 打顾客 Word/Excel 需装 "
                     "LibreOffice</small>"))
        rows.append(("管理员自打",
                     "<span style='color:#e67e22;font-weight:bold'>允许 Word/WPS COM</span>"
                     "<br><small>仅「订单类型=自打 <b>且</b> 文件由管理员上传」；COM 已禁用宏/弹窗/外链更新，"
                     "Word/WPS 都不可用时自动降级 LibreOffice</small>"))

        # ── 系统打印机 ──
        printers = list_system_printers()
        printer_count = len(printers)
        printer_ok = printer_count > 0
        printer_detail = f"共 {printer_count} 台"
        rows.append(("<hr><b>系统打印机</b>", ""))
        rows.append(("打印机", _status_text(printer_ok, printer_detail)))

        # 构建 HTML 表格
        html = "<style>td{padding:3px 8px;}</style>"
        html += "<table>"
        for label, status in rows:
            html += f"<tr><td>{label}</td><td>{status}</td></tr>"
        html += "</table>"

        QMessageBox.information(self, "自检", html)

    def _on_show_log_manager(self):
        """日志管理窗口：设备日志按「文件列表 → 选中 → 分片拉取」，实现见 log_manager_dialog。

        2026-12-03 现场：旧的「收集所有在线设备日志」让设备把日志尾部整包塞进一个
        Socket.IO 帧，超过服务端 256KB 上限就被 engineio 拆连接（用户看到的是"一拉日志
        就掉线"）。新窗口先列文件再按 48KB 分片拉，且网络/磁盘 IO 全在后台线程 +
        QTimer 消费，不再用 processEvents 忙等（那个会把界面卡死 30 秒）。
        """
        try:
            from log_manager_dialog import LogManagerDialog
        except Exception as e:                      # noqa: BLE001 - 缺文件不该崩主界面
            QMessageBox.warning(self, "日志管理", f"日志管理窗口加载失败：{e}")
            return
        dlg = LogManagerDialog(self, lambda: self._cloud_client, self._log_dir,
                               log_cb=self._log)
        dlg.exec()

    def _on_shortcuts(self):
        """快捷键说明对话框。"""
        QMessageBox.information(
            self, "快捷键",
            "<table cellspacing='8'>"
            "<tr><td><b>Ctrl+C</b></td><td>复制合计金额</td></tr>"
            "<tr><td><b>Ctrl+Shift+C</b></td><td>复制计费明细</td></tr>"
            "<tr><td><b>Delete</b> / <b>Ctrl+D</b></td><td>删除选中文件</td></tr>"
            "<tr><td><b>Ctrl+Z</b></td>"
            "<td>撤销添加/删除文件（只认 5 分钟内的操作；输入框里是文本撤销）</td></tr>"
            "<tr><td><b>Ctrl+Y</b></td>"
            "<td>反撤销（恢复刚才被撤销的添加/删除）</td></tr>"
            "<tr><td><b>Ctrl+V</b></td><td>粘贴文件</td></tr>"
            "<tr><td><b>Ctrl+T</b> / <b>Ctrl+N</b></td><td>新建标签页</td></tr>"
            "<tr><td><b>Ctrl+W</b></td><td>关闭当前标签页（未打印的先确认）</td></tr>"
            "<tr><td><b>Ctrl+Enter</b></td>"
            "<td>开始打印（等同右下角「▶ 开始打印」）</td></tr>"
            "<tr><td><b>Ctrl+Shift+T</b></td><td>标签页管理窗口（等同点标签页那个数字）</td></tr>"
            "<tr><td><b>←</b> / <b>→</b></td>"
            "<td>切换标签页（到两端即停，最右侧不新建；输入框里有焦点时是编辑光标）</td></tr>"
            "<tr><td><b>回车</b></td>"
            "<td>用默认程序打开选中的文件（等同双击那一行；多选时逐个打开）</td></tr>"
            "<tr><td><b>Ctrl+=</b> / <b>Ctrl++</b></td>"
            "<td>选中文件的份数各 +1（连按可连加；到 99 份停住）</td></tr>"
            "<tr><td><b>Ctrl+-</b></td>"
            "<td>选中文件的份数各 −1（到 1 份停住）</td></tr>"
            "</table>"
        )

    def _on_theme_changed(self):
        """主题菜单项点击回调。"""
        action = self.sender()
        if action and self._theme_manager:
            mode = action.data()
            self._theme_manager.set_mode(mode)

    def _log(self, msg: str):
        """追加日志到界面文本框（自动滚动到底部）并写入文件。"""
        ts = datetime.now().strftime("%H:%M:%S")
        plain = f"[{ts}] {msg}"
        # 写入界面（QSS 支持 HTML 彩色渲染，含/不含 <span> 都只追加一次）
        self._log_text.append(plain)
        self._log_text.verticalScrollBar().setValue(
            self._log_text.verticalScrollBar().maximum()
        )
        # 写入文件（纯文本，去掉 HTML 标签）
        import re
        plain_msg = re.sub(r'<[^>]+>', '', msg)
        self._file_logger.info(plain_msg)

    def _log_info(self, tag: str, msg: str):
        """信息日志：[标签] ℹ 消息"""
        self._log(f'<span style="color:#888">[{tag}]</span> <span style="color:#ccc">ℹ {msg}</span>')
        self._file_logger.info(f"[{tag}] {msg}")

    def _log_ok(self, tag: str, msg: str):
        """成功日志：[标签] ✓ 消息"""
        self._log(f'<span style="color:#888">[{tag}]</span> <span style="color:#4caf50">✓ {msg}</span>')
        self._file_logger.info(f"[{tag}] ✓ {msg}")

    def _log_warn(self, tag: str, msg: str):
        """警告日志：[标签] ⚠ 消息"""
        self._log(f'<span style="color:#888">[{tag}]</span> <span style="color:#ff9800">⚠ {msg}</span>')
        self._file_logger.warning(f"[{tag}] {msg}")

    def _log_error(self, tag: str, msg: str):
        """错误日志：[标签] ✗ 消息"""
        self._log(f'<span style="color:#888">[{tag}]</span> <span style="color:#f44336">✗ {msg}</span>')
        self._file_logger.error(f"[{tag}] {msg}")

    # ---- 云端任务处理 ----

    def _processed_tasks_path(self) -> str:
        """已处理任务 ID 集合的持久化文件路径（跨重启防重复打印）。

        🔴-6：必须落在用户数据目录（%APPDATA%\\HN打印工具），不能放程序目录 ——
        装到 C:\\Program Files 后程序目录不可写，写失败会让"已处理"集合无法持久化：
        重启后同一批云端任务会被**重复打印**（顾客白付一次钱），且失败被静默吞掉。
        旧版写在程序目录的同名文件由 paths.migrate_legacy_data 一次性复制过来
        （幂等：目标已存在则跳过；源文件保留兜底）。
        """
        return os.path.join(paths.get_app_data_dir(), ".processed_tasks.json")

    def _load_processed_tasks(self) -> set:
        """启动时从磁盘加载已处理任务 ID 集合（进程崩溃/重启后不再重复打印）。"""
        try:
            with open(self._processed_tasks_path(), "r", encoding="utf-8") as f:
                import json as _json
                data = _json.load(f)
            if isinstance(data, list):
                return set(int(x) for x in data if str(x).isdigit())
        except FileNotFoundError:
            pass                      # 首次运行没有该文件是正常情况，不刷日志
        except Exception as e:
            # 不静默：读失败 ⇒ 以空集合启动 ⇒ 可能重复打印历史任务，必须留痕
            logger.warning(f"已处理任务集合读取失败（按空集合启动，可能重复打印已处理任务）: {e}")
        return set()

    def _mark_processed_task(self, task_id: int):
        """记录已处理任务 ID 并追加保存到磁盘（超过 10000 条截断保留最近）。"""
        self._processed_cloud_tasks.add(task_id)
        try:
            items = list(self._processed_cloud_tasks)
            if len(items) > 10000:
                items = sorted(items)[-10000:]
                self._processed_cloud_tasks = set(items)
            with open(self._processed_tasks_path(), "w", encoding="utf-8") as f:
                import json as _json
                _json.dump(items, f, ensure_ascii=False)
        except Exception as e:
            # 🔴-6：不能静默 —— 写失败 ⇒ 集合无法持久化 ⇒ 重启后这批任务被重复打印
            logger.error(f"已处理任务集合保存失败（重启后可能重复打印该批任务）: {e}")

    def _is_processed_task(self, task_id: int) -> bool:
        """判断任务是否已处理（防 SocketIO + HTTP 双通道重复）。"""
        return task_id in self._processed_cloud_tasks

    def _on_cloud_task_received(self, task: CloudTask):
        """收到新的云端打印任务 → 加入云端任务列表窗口（无障碍打印任务自动跳过窗口）。"""
        if task.task_id in self._processed_cloud_tasks:
            return  # 已处理过，跳过（防 SocketIO + HTTP 双通道重复）
        if _is_orders_paused(self):
            # 本地二次闸门（服务端已拦，这里兜「刚切暂停」的几十毫秒竞态）
            if self._cloud_client:
                self._cloud_client.defer_task_ids([task.task_id])
                self._cloud_client.drop_pending_task(task.task_id)
            self._log(f"⏸ 暂停接单中，已把云端任务 #{task.task_id} 退回队列: {task.file_name}")
            return
        if task.order_id and task.order_id in self._cloud_canceled_orders:
            self._log(f"☁ 忽略已取消订单 #{task.order_id} 的迟到任务 #{task.task_id}（{task.file_name}）")
            return  # 订单已被用户取消（push 与 cancel 并发/乱序），不再注册/打印
        self._cloud_tasks[task.task_id] = task
        is_scheduled = task.auto_print and getattr(task, "schedule_mode", "now") != "now"
        # 「收到任务」那行日志由 cloud_client 统一输出（含 份数/单面双面/⚡无障碍/⏰预约 与通道后缀），
        # 这里不再重复写一行 —— 同一事件两行会被现场读成"任务收到了两次"（2026-10-28 收敛）。
        if is_scheduled:
            # 预约单：进入预约状态机（到点才自动打印）
            self._register_scheduled_task(task)
        elif task.status == "ready":
            if task.auto_print:
                self._enqueue_auto_print_task(task)
            elif self._cloud_task_window:
                self._cloud_task_window.add_task(task)

    def _on_cloud_task_updated(self, task: CloudTask):
        """云端任务状态更新 → 就绪时加入窗口（或自动处理无障碍打印），出错时通知服务器标记失败。"""
        if task.status == "ready" and task.task_id in self._processed_cloud_tasks:
            return  # 已处理过
        if _is_orders_paused(self):
            if task.status == "ready" and self._cloud_client:
                self._cloud_client.defer_task_ids([task.task_id])
                self._cloud_client.drop_pending_task(task.task_id)
                self._log(f"⏸ 暂停接单中，已把云端任务 #{task.task_id} 退回队列: {task.file_name}")
            return
        if task.order_id and task.order_id in self._cloud_canceled_orders:
            self._cloud_tasks.pop(task.task_id, None)
            return  # 订单已被取消：迟到的下载完成/出错不再入列或上报
        self._cloud_tasks[task.task_id] = task
        # 预约单状态更新走预约状态机
        if task.order_id in self._scheduled_orders:
            self._update_scheduled_task(task)
            return
        if task.status == "error":
            if task.task_id in self._processed_cloud_tasks:
                # 任务已被用户打回/接受，迟到的下载失败不再上报后端，
                # 否则 print_fail 会把已 reject 的订单覆盖成 failed。
                self._log(f"☁ 云端任务 #{task.task_id} 下载出错但已被处理，忽略上报: {task.error_message}")
                self._cloud_tasks.pop(task.task_id, None)
                return
            self._mark_processed_task(task.task_id)
            self._log(f"☁ 云端任务 #{task.task_id} 出错: {task.error_message}")
            if self._cloud_client:
                self._cloud_client.report_fail(task.task_id, f"下载失败: {task.error_message}")
                self._cloud_client.reject_task(task.task_id)
            self._cloud_tasks.pop(task.task_id, None)
            # 无障碍打印任务出错：从队列中移除（并解除这些任务的"已入队"守卫，
            # 否则同一 task_id 重新推送 ready 时会被幂等守卫误拦、再也打不出来）
            if task.auto_print and task.order_id:
                # 2026-11-23：等齐窗口最长 AUTO_PRINT_ORDER_SETTLE_MS，期间某个文件下载
                # 失败不能把同订单**已就绪的其它文件**一起丢掉（旧写法整组 pop）。只剔除
                # 失败的那个，剩下的留在队列里续 timer 继续等/打。
                _left = [t for t in self._auto_print_queue.get(task.order_id, [])
                         if t.task_id != task.task_id]
                self._enqueued_cloud_tasks.discard(task.task_id)
                if _left:
                    self._auto_print_queue[task.order_id] = _left
                    _tm = self._auto_print_timers.get(task.order_id)
                    if _tm is not None:
                        _tm.start(AUTO_PRINT_DEBOUNCE_MS)
                else:
                    for _t in self._auto_print_queue.pop(task.order_id, []):
                        self._enqueued_cloud_tasks.discard(_t.task_id)
                    t = self._auto_print_timers.pop(task.order_id, None)
                    if t:
                        t.stop()
        elif task.status == "ready":
            # 「下载完成」那行同样由 cloud_client 输出（带文件名/字节数/⚡无障碍），此处不再重复。
            if task.auto_print:
                self._enqueue_auto_print_task(task)
            elif self._cloud_task_window:
                self._cloud_task_window.add_task(task)

    # ──────── 无障碍打印（自动建标签页 + 自动打印）────────

    def _enqueue_auto_print_task(self, task: CloudTask):
        """将无障碍打印任务加入队列，按订单分组，防抖后批量处理。"""
        if not task.order_id:
            self._log(f"⚠ 无障碍任务 #{task.task_id} 缺少 order_id，跳过")
            return
        if _is_orders_paused(self):
            if self._cloud_client:
                self._cloud_client.defer_task_ids([task.task_id])
                self._cloud_client.drop_pending_task(task.task_id)
            self._cloud_tasks.pop(task.task_id, None)
            self._log(f"⏸ 暂停接单中，无障碍任务 #{task.task_id} 已退回云端排队: {task.file_name}")
            return
        # 🔴-B4-1 幂等守卫（必须在**重置防抖之前**）：重复的 ready 事件不得再入队，
        # 更不得反复重置防抖。`_processed_cloud_tasks` 覆盖"已处理完"，
        # `_enqueued_cloud_tasks` 覆盖"已入队但还没处理"这段窗口（数秒）。
        if (task.task_id in self._processed_cloud_tasks
                or task.task_id in self._enqueued_cloud_tasks):
            return
        oid = task.order_id
        self._enqueued_cloud_tasks.add(task.task_id)
        if oid not in self._auto_print_queue:
            self._auto_print_queue[oid] = []
        self._auto_print_queue[oid].append(task)
        self._log(f"⚡ 无障碍任务 #{task.task_id} 已加入队列（订单 #{oid}，"
                  f"共 {len(self._auto_print_queue[oid])} 个文件）")

        # 同一订单的后续文件只**延长**同一只定时器（旧写法每次 new QTimer(self) 后
        # 只 stop 旧实例、不回收 ⇒ 既泄漏又让"重置防抖"语义含糊）。
        timer = self._auto_print_timers.get(oid)
        if timer is None:
            timer = QTimer(self)
            timer.setSingleShot(True)
            timer.timeout.connect(lambda o=oid: self._process_auto_print_order(o))
            self._auto_print_timers[oid] = timer
        timer.start(AUTO_PRINT_DEBOUNCE_MS)

    def _process_auto_print_order(self, order_id: int):
        """防抖定时器触发：收集该订单全部就绪任务，创建标签页并自动开始打印。"""
        # 2026-11-23 现场 HN20261122-0024：防抖到期时同订单还有文件在下载（另两个 task
        # 30 秒后才 ready）⇒ 此时建页开打会把整单劈成两批。先不 pop、只续 timer，
        # 等齐（或超过 AUTO_PRINT_ORDER_SETTLE_MS）再进来一次性建页。
        if self._auto_print_order_downloads_pending(order_id):
            timer = self._auto_print_timers.get(order_id)
            if timer is None:
                timer = QTimer(self)
                timer.setSingleShot(True)
                timer.timeout.connect(lambda o=order_id: self._process_auto_print_order(o))
                self._auto_print_timers[order_id] = timer
            timer.start(AUTO_PRINT_DEBOUNCE_MS)
            return
        if _is_orders_paused(self):
            _tasks = self._auto_print_queue.pop(order_id, [])
            _tm = self._auto_print_timers.pop(order_id, None)
            if _tm is not None:
                try:
                    _tm.stop()
                except Exception:
                    pass
            _ids = []
            for t in _tasks:
                self._enqueued_cloud_tasks.discard(t.task_id)
                if t.task_id not in self._processed_cloud_tasks:
                    _ids.append(t.task_id)
                self._cloud_tasks.pop(t.task_id, None)
            if self._cloud_client and _ids:
                self._cloud_client.defer_task_ids(_ids)
                for tid in _ids:
                    self._cloud_client.drop_pending_task(tid)
            self._log(f"⏸ 暂停接单中，订单 #{order_id} 的 {len(_ids)} 个自动打印任务已退回云端排队")
            return

        tasks = self._auto_print_queue.pop(order_id, [])
        self._auto_print_timers.pop(order_id, None)
        # 出队即解除"已入队"守卫，随后由 _processed_cloud_tasks 接管（见 _enqueue_auto_print_task）
        for t in tasks:
            self._enqueued_cloud_tasks.discard(t.task_id)
        if not tasks:
            return

        # 过滤掉未就绪的任务
        ready_tasks = [t for t in tasks if t.status == "ready"]
        if not ready_tasks:
            self._log(f"⚡ 订单 #{order_id}: 无就绪文件，跳过自动打印")
            return

        self._log(f"⚡ 无障碍打印：订单 #{order_id} 共 {len(ready_tasks)} 个文件，自动创建标签页并开始打印")

        # 标记为已处理（防重复）
        for t in ready_tasks:
            self._mark_processed_task(t.task_id)

        # 自动创建标签页（2026-12：后台创建；当前标签页为空或已锁定时会把前台切过去，
        # 见 `_cloud_new_tab_should_focus`。返回目标标签页 key）
        tab_key = self._add_cloud_tasks_to_new_tab(ready_tasks, switch_tab=False)
        if not tab_key:
            self._log(f"⚠ 无障碍打印：订单 #{order_id} 未能创建标签页，跳过")
            return

        # **无障碍打印 = 顾客明确要求「不用人管、自动打」⇒ 直接开打，不再挂起等人点**
        # （2026-10-20 用户要求：旧实现遇到「本机需人工翻纸」的订单会挂起，要操作员先点
        # 「开始打印」才肯打第 1 趟；顾客勾了无障碍却还要人去点一下，等于无障碍失效）。
        # 2026-10-18 当初挂起的理由是「作业会超过后端 3 分钟反馈窗口 ⇒ 顾客先看到打印失败」——
        # 这条现在由 `print_keepalive` 兜住了：作业进行中每 60 秒刷新 locked_at
        # （见「打印中保活」，覆盖在飞/纸叠/排队任务），所以直接开打不会误判失败。
        # 仍保留的只有**第 2 趟的人工翻纸确认**（翻纸窗会弹出来等操作员）——那是物理限制，
        # 不是「要不要开始」。预约打印（到点自动打）不在此列：那条仍按 `_fire_scheduled_print`
        # 挂起等人（它可能在没人值守的时段到点，语义与「顾客此刻要打印」不同）。
        jobs = [j for j in self._tab_jobs(tab_key) if not getattr(j, 'sent', False)]
        if jobs and self._manual_flip_required_for(jobs):
            self._log(f"⚡ 无障碍打印订单 #{order_id}：含双面文件且本机需人工翻纸 —— "
                      f"按无障碍要求直接开始第 1 趟（第 2 趟仍会弹窗等翻纸确认）")

        # 通知后端已接受（后端权威校验订单是否仍有效；已取消 → 409 拒绝）
        if ready_tasks[0].order_id and self._cloud_client:
            result = self._cloud_client.accept_order_to_server(ready_tasks[0].order_id)
            if result == "canceled":
                # 订单已被用户取消（cancel 通知尚未到达本机，处于通知窗口期）：
                # 撤回该订单已加入标签页的任务，跳过自动打印
                oid = ready_tasks[0].order_id
                self._log(f"⚡ 订单 #{oid} 已被取消，撤回标签页 {tab_key}，跳过自动打印")
                tab = self._config.tabs.get(tab_key)
                if tab is not None:
                    keep = [j for j in tab.jobs if getattr(j, 'order_id', 0) != oid]
                    if len(keep) != len(tab.jobs):
                        tab.jobs = keep
                        self._save_config()
                        self._rebuild_table()
                        self._refresh_tab_display()
                        self._sync_edit_enabled(False)
                return

        # 自动开始打印（启动失败时不静默丢弃 → 入重试队列，由抽水定时器自己重试）。
        # 只打印未完成（sent=False）的 job：追加到已有标签页时，已打印过的文件不重打
        if jobs:
            self._log(f"⚡ 自动开始打印标签页 {tab_key}（{len(jobs)} 个文件）")
            if not self._start_print_worker(list(jobs), tab_key=tab_key, interactive=False):
                # 🔴-B4-3：`jobs` 是"标签页里所有未 sent 的文件"（含上一批已进重试队列的）。
                # 旧写法无条件 append ⇒ 同一订单会出现多条条目、task_ids 互相重叠 ⇒
                # 补打时同一 task_id 被打两次（现场：#1062 上报"打印成功"两次）。
                # 改为按 order_id 合并：同一订单在重试队列里只保留一条，task_ids 取并集。
                tids = [t.task_id for t in ready_tasks]
                # 入队原因不止"打印机忙"：**页数还没统计完**（Office 正在转 PDF）同样会让
                # `_start_print_worker` 返回 False。旧文案把两种原因一律写成"打印机正忙"，
                # 2026-11-02 排查 HN20261102-0023 时就是这么被带偏的（见 `_drain_auto_print_retry`）。
                _why = ("页数还没统计完（Office 正在转 PDF）"
                        if self._pending_page_count_stats(list(jobs)) else "打印机正忙")
                for it in self._auto_print_retry:
                    if it.get("order_id") == order_id:
                        for tid in tids:
                            if tid not in it["task_ids"]:
                                it["task_ids"].append(tid)
                        it["tab_key"] = tab_key
                        self._log(f"⚡ {_why}，订单 #{order_id} 已在重试队列中，"
                                  f"本批文件已并入（共 {len(it['task_ids'])} 个文件）")
                        break
                else:
                    self._auto_print_retry.append({
                        "order_id": order_id,
                        "tab_key": tab_key,
                        "task_ids": tids,
                    })
                    self._log(f"⚡ {_why}，订单 #{order_id} 已加入重试队列"
                              f"（队列会自己重试，不必等下一批收尾）")
                # 队列自己驱动排空：不再依赖"下一批打印收尾"这个可能永远不来/来得太晚的事件
                self._arm_auto_print_retry_timer()
        else:
            # jobs 是"该标签页里还没 sent 的文件"，为空 ⇒ 文件都在、只是都已经打完并回报过。
            # 旧文案写「无文件，跳过」，与"标签页里其实有文件"的事实不符。
            self._log(f"⚠ 无障碍打印：标签页 {tab_key} 已无待打印文件"
                      f"（该单文件都已打印完成），跳过")

    # ──────── 无障碍打印预约单（指定时间/倒计时 → 到点自动打印，冻结等待）────────

    @staticmethod
    def _fmt_sched(ts: int) -> str:
        """epoch 秒 → "MM-DD HH:MM:SS" 本地时间（用于预约倒计时日志）。"""
        try:
            from datetime import datetime as _dt
            return _dt.fromtimestamp(ts).strftime("%m-%d %H:%M:%S")
        except Exception:
            return str(ts)

    def _sched_now(self, st) -> int:
        """预约状态机的「现在」= 本机时钟 + 与服务器的偏差（旧后端/无偏差时就是本机时钟）。"""
        return sched_now(st)

    def _register_scheduled_task(self, task: CloudTask):
        """预约单任务到达：登记到状态机，按订单防抖后评估。"""
        oid = task.order_id
        if not oid:
            self._log(f"⚠ 预约任务 #{task.task_id} 缺少 order_id，跳过")
            return
        if oid in self._cloud_canceled_orders:
            self._log(f"⏰ 预约单 #{oid} 已被用户取消，忽略迟到文件 {task.file_name}")
            return
        st = self._scheduled_orders.setdefault(oid, {
            "target_ts": 0, "ready": {}, "pending": {},
            "timer": None, "print_timer": None,
            "frozen": False, "delayed_sent": False, "printed": False,
            "printed_ts": 0, "tab_key": None, "retry_count": 0,
            # queued：文件已全部下载到本地、但还没到点（不进标签页，见 _evaluate_scheduled_order）
            "queued": False,
            # 本机时钟 - 服务器时钟的偏差（秒）；旧后端不带 server_ts 时恒 0
            "clock_offset": 0,
        })
        if st["printed"]:
            self._log(f"⏰ 预约单 #{oid} 已开始打印，迟到的文件 {task.file_name} 将不再自动打印")
        if task.task_id not in st["pending"] and task.task_id not in st["ready"]:
            st["pending"][task.task_id] = task
        # 注：目标时间取自任务 scheduled_ts（后端下发，本机 epoch 直接可比较）。
        # 2026-12-07：服务端随任务下发 server_ts ⇒ 记下本机与服务器的时钟偏差，
        # 预约到点/倒计时一律用校准后的 `_sched_now()`（本机时钟偏快不再提前打）。
        _server_ts = int(getattr(task, "server_ts", 0) or 0)
        if _server_ts:
            _off = _server_ts - int(time.time())
            st["clock_offset"] = _off
            if abs(_off) > 300 and not st.get("clock_logged"):
                st["clock_logged"] = True
                self._log("⏰ 本机时钟与服务器相差 %+d 秒，已按服务器时间执行" % _off)
        ts = getattr(task, "scheduled_ts", 0) or 0
        if ts and (not st["target_ts"] or ts < st["target_ts"]):
            st["target_ts"] = ts
        self._log(f"⏰ 预约单 #{oid}: 收到文件 {task.file_name}"
                  + (f"，目标 {self._fmt_sched(ts)}" if ts else ""))
        self._restart_scheduled_debounce(oid)
        self._save_scheduled_state()
        self._sync_scheduled_queue_window()

    def _update_scheduled_task(self, task: CloudTask):
        """预约单任务状态更新（下载完成/出错）。"""
        oid = task.order_id
        st = self._scheduled_orders.get(oid)
        if not st:
            return
        if task.status == "error":
            self._mark_processed_task(task.task_id)
            st["pending"].pop(task.task_id, None)
            st["ready"].pop(task.task_id, None)
            self._log(f"⏰ 预约单 #{oid} 文件下载失败: {task.error_message}")
            if self._cloud_client:
                self._cloud_client.report_fail(task.task_id, f"下载失败: {task.error_message}")
                self._cloud_client.reject_task(task.task_id)
            self._cloud_tasks.pop(task.task_id, None)
            # 🔴-A3（2026-11-10 体检）：一份文件下载失败不许把**整单**扔掉。
            # 旧写法直接 `_cleanup_scheduled_order(...)` ⇒ 这一单在同一页里的其它文件
            # 连状态机带标签页一起消失（顾客付了钱、机器空转、日志只有一行「下载失败」）。
            # 现在：失败的那份单独回报失败并打回，其余照打；确实一份都不剩才收尾。
            if not st["pending"] and not st["ready"]:
                self._cleanup_scheduled_order(oid, reason="文件下载失败（本单已无剩余可打文件）")
                return
            _left = len(st["ready"]) + len(st["pending"])
            self._log(f"⏰ 预约单 #{oid}: 失败的是这一份，其余 {_left} 份照常打印"
                      f"（失败已单独回报）")
            self._save_scheduled_state()
            self._sync_scheduled_queue_window()
            if not st["printed"]:
                self._restart_scheduled_debounce(oid)
            return
        if task.status == "ready":
            st["pending"].pop(task.task_id, None)
            st["ready"][task.task_id] = task
            total = len(st["pending"]) + len(st["ready"])
            self._log(f"⏰ 预约单 #{oid}: 文件 {task.file_name} 已就绪"
                      + (f"（{len(st['ready'])}/{total}）" if st["pending"] else ""))
            if not st["printed"]:
                self._restart_scheduled_debounce(oid)
            self._save_scheduled_state()
            self._sync_scheduled_queue_window()

    def _restart_scheduled_debounce(self, order_id: int):
        """重启预约单 3s 防抖（新任务到达/就绪都会重置，静默后评估）。"""
        st = self._scheduled_orders.get(order_id)
        if not st:
            return
        old = st["timer"]
        if old:
            old.stop()
        t = QTimer(self)
        t.setSingleShot(True)
        t.timeout.connect(lambda o=order_id: self._evaluate_scheduled_order(o))
        t.start(3000)
        st["timer"] = t

    def _evaluate_scheduled_order(self, order_id: int):
        """预约单评估：全部就绪才排入到点打印；到点未齐则冻结等待。"""
        st = self._scheduled_orders.get(order_id)
        if not st or st["printed"]:
            return
        now = self._sched_now(st)
        ready_tasks = list(st["ready"].values())
        pending = st["pending"]

        if pending:
            # 仍有文件未下载完成 → 取消已排的打印，等待；到点则冻结
            if st["print_timer"]:
                st["print_timer"].stop()
                st["print_timer"] = None
            if st["target_ts"] and now >= st["target_ts"] and not st["frozen"] and not st["delayed_sent"]:
                self._freeze_scheduled_order(order_id, pending)
            return

        # 全部就绪
        if not ready_tasks:
            return
        # 🔴-B2 兜底：tab_key 指向的标签页已被删除、或被重编号后的**另一个**标签页接管
        # → 丢弃旧 key（否则会把别的订单的文件当本单打印），按 ready 重建标签页。
        if st["tab_key"] and not self._scheduled_tab_still_owns(order_id, st["tab_key"]):
            self._log(f"⚠ 预约单 #{order_id}: 标签页 {st['tab_key']} 已失效，重新建立标签页")
            st["tab_key"] = None
        if not st["tab_key"] and not st.get("queued"):
            # 🛑 2026-11-02 用户纠正：**未到点的预约单不进标签页**。
            # 只把文件下载到本地 + 在「云端任务列表」里显示「预约中」；到点由
            # `_fire_scheduled_print` 现建标签页并立刻锁定。
            # （旧实现此刻就建页 ⇒ 未到点的单子摆在工作区里，被误点「开始打印」
            #   就会提前打出去；关掉工具还会被当成「放弃订单」上报后端。）
            # 注意：预约单不走 accept_order（会误把父订单标成 accepted），
            # 后端状态由 file_ready → waiting、start_printing → printing 驱动。
            st["queued"] = True
            self._log(f"⏰ 预约单 #{order_id}: 全部 {len(ready_tasks)} 个文件已下载到本地"
                      f"（未到点，不进标签页；到点自动建页并锁定）")
            for t in ready_tasks:
                self._mark_processed_task(t.task_id)
            self._save_scheduled_state()
            self._sync_scheduled_queue_window(force_show=True)

        if st["frozen"]:
            # 文件已全部就绪但仍在冻结：正常路径等后端 start_print 重设目标并解冻。
            # 🔴-B3：后端只在 file_ready 那一瞬清 schedule_frozen（且要求"同一刻全部就绪"），
            # 最后一次 file_ready 早于冻结置位时两侧会**永久冻结** —— 订单文件已齐，
            # 却每秒被跳过、永不打印。因此无论在线/离线都要排本地自恢复定时器：
            # 到点仍未被后端解冻 → 按已齐文件自行解冻打印（并留日志，不静默）。
            if not st["print_timer"]:
                if self._cloud_connected:
                    self._log(f"⏰ 预约单 #{order_id}: 文件已齐但仍冻结，"
                              f"{SCHEDULED_SELF_HEAL_S}s 后本地自恢复打印")
                else:
                    self._log(f"⏰ 预约单 #{order_id}: 断网自恢复，"
                              f"{SCHEDULED_SELF_HEAL_S}s 后开始打印")
                self._start_scheduled_print_timer(
                    order_id, now + SCHEDULED_SELF_HEAL_S)
            return

        # 未冻结 → 排入到点打印倒计时
        target = st["target_ts"] or now
        self._start_scheduled_print_timer(order_id, target)

    def _freeze_scheduled_order(self, order_id: int, pending: dict):
        """到点文件未就绪 → 本地冻结 + 上报后端（冻结等待，文件齐后继续）。"""
        st = self._scheduled_orders.get(order_id)
        if not st:
            return
        st["frozen"] = True
        st["delayed_sent"] = True
        self._log(f"⏰ 预约单 #{order_id}: 到点仍有 {len(pending)} 个文件未就绪，冻结等待")
        self._save_scheduled_state()
        if self._cloud_client:
            self._cloud_client.report_download_delayed(order_id, list(pending.keys()))

    def _on_bring_to_front_request(self):
        """单实例：收到新实例启动的通知 → 恢复窗口并置于前台。"""
        from single_instance import check_front_request
        if not check_front_request(self._front_event):
            return
        # 恢复最小化/收进托盘的状态 + 置顶激活（Windows 前台锁由本进程自身线程触发，可正常抢前台）
        # 注意：4.6.0 起窗口可能是 hide() 收进托盘的，只 showNormal() 叫不回来 ——
        # 统一走 _restore_from_tray（内部先 show() 再清最小化位）。
        self._restore_from_tray()
        self._log("🪟 检测到重复启动，已将本窗口置于前台")

    def _check_scheduled_timeouts(self):
        """每秒检查：
        - 预约单到点仍有文件未下载完 → 冻结上报（不必等下载完成事件）
        - 已打印完成的预约单保留 1 小时后清理（防迟到文件二次打印期间需保留状态）"""
        now = int(time.time())
        for order_id, st in list(self._scheduled_orders.items()):
            _sched_now = self._sched_now(st)
            if st["printed"]:
                # 打印完成已超 1 小时 → 清理（迟到文件窗口已过）
                if st["printed_ts"] and now - st["printed_ts"] > 3600:
                    self._cleanup_scheduled_order(order_id)
                continue
            if not st["pending"]:
                # 🔴-B3 兜底：冻结且文件已齐 —— 原来这里直接 continue，一旦错过那一次
                # debounce 评估（`_evaluate_scheduled_order` 的 frozen 分支）就**永久冻死**。
                # 每秒检查时补排本地自恢复定时器（`not st["print_timer"]` 保证只排一次）。
                if st["frozen"] and st["ready"] and not st["print_timer"]:
                    self._log(f"⏰ 预约单 #{order_id}: 冻结中且文件已齐，"
                              f"{SCHEDULED_SELF_HEAL_S}s 后本地自恢复打印")
                    self._start_scheduled_print_timer(
                        order_id, _sched_now + SCHEDULED_SELF_HEAL_S)
                continue
            if (st["target_ts"] and _sched_now >= st["target_ts"]
                    and not st["frozen"] and not st["delayed_sent"]):
                self._freeze_scheduled_order(order_id, st["pending"])

        # 价格巡检：来源文件（兜底缓存 / 云端改价标记 / 本地 print_data.json）一变就立即重同步；
        # 另外保留周期校验——云端 60s 一次（别的设备改价）、本地 300s 一次兜底。
        self._maybe_resync_pricing()
        self._pricing_check_counter += 1
        if self._pricing_check_counter >= (60 if self._config.cloud_enabled else 300):
            self._pricing_check_counter = 0
            try:
                threading.Thread(
                    target=self._sync_pricing, kwargs={"from_thread": True}, daemon=True
                ).start()
            except Exception:
                pass

    def _start_scheduled_print_timer(self, order_id: int, target_ts: int):
        """在 target_ts（已过则立即）触发预约单打印。"""
        st = self._scheduled_orders.get(order_id)
        if not st or st["printed"]:
            return
        old = st["print_timer"]
        if old:
            old.stop()
        now = self._sched_now(st)
        delay = max(0, target_ts - now)
        t = QTimer(self)
        t.setSingleShot(True)
        t.timeout.connect(lambda o=order_id: self._fire_scheduled_print(o))
        if delay > 0:
            t.start(delay * 1000)
            self._log(f"⏰ 预约单 #{order_id}: 已排入 {self._fmt_sched(target_ts)} 自动打印")
        else:
            t.start(0)
            self._log(f"⏰ 预约单 #{order_id}: 目标时间已过，立即打印")
        st["print_timer"] = t

    def _fire_scheduled_print(self, order_id: int):
        """预约单到点：确认文件全部就绪后开始打印。打印机正忙则 10s 后重试，保证打出来。"""
        st = self._scheduled_orders.get(order_id)
        if not st or st["printed"]:
            return
        if st["pending"]:
            # 到点仍有文件未就绪 → 冻结（正常情况下不会走到：就绪后才排入倒计时）
            if not st["delayed_sent"]:
                self._freeze_scheduled_order(order_id, st["pending"])
            return
        ready_tasks = list(st["ready"].values())
        if not ready_tasks:
            self._cleanup_scheduled_order(order_id, reason="无就绪文件")
            return
        if _is_orders_paused(self):
            if not st.get("pause_deferred"):
                st["pause_deferred"] = True
                self._log(f"⏸ 暂停接单中，预约单 #{order_id} 延后到恢复接单后再评估打印")
            old = st.get("print_timer")
            if old is not None:
                try:
                    old.stop()
                except Exception:
                    pass
            t = QTimer(self)
            t.setSingleShot(True)
            t.timeout.connect(lambda o=order_id: self._fire_scheduled_print(o))
            t.start(30000)
            st["print_timer"] = t
            return
        st["pause_deferred"] = False

        # 🔴-B3：本地自恢复触发（后端始终未发 start_print 解冻）→ 自行解冻并打印。
        # 走到这里 pending 必为空（上面已判），文件齐全，打印是完整的。
        if st["frozen"]:
            st["frozen"] = False
            self._log(f"⏰ 预约单 #{order_id}: 后端未解冻，本地自恢复打印（文件已全部就绪）")

        # 确保标签页存在（2026-12：后台创建/定位；当前标签页为空或已锁定时切过去，
        # 见 `_cloud_new_tab_should_focus`）
        # 🔴-B2 兜底：同 _evaluate_scheduled_order —— tab_key 失效即丢弃重建，
        # 绝不按残留的旧 key 去取 jobs（那会把别的订单的文件打印出来）。
        if st["tab_key"] and not self._scheduled_tab_still_owns(order_id, st["tab_key"]):
            self._log(f"⚠ 预约单 #{order_id}: 标签页 {st['tab_key']} 已失效，重新建立标签页")
            st["tab_key"] = None
        if not st["tab_key"]:
            # 到点才建标签页（未到点不进标签页，见 `_evaluate_scheduled_order`），
            # 建完立刻锁定：这一页只属于这一单，不允许再编辑/追加别的文件。
            for t in ready_tasks:
                self._mark_processed_task(t.task_id)
            st["tab_key"] = self._add_cloud_tasks_to_new_tab(ready_tasks, switch_tab=False)
            if not st["tab_key"]:
                self._log(f"⚠ 预约单 #{order_id}: 到点建标签页失败，10s 后重试")
                self._start_scheduled_print_timer(order_id, int(time.time()) + 10)
                return
            self._lock_scheduled_tab(order_id, st["tab_key"])
            self._save_scheduled_state()
            self._sync_scheduled_queue_window()

        # 打印机正忙 → 10s 后重试（最多 60 次 ≈ 10 分钟），保证预约单不丢
        if self._worker and self._worker.isRunning():
            retry = st.get("retry_count", 0) + 1
            st["retry_count"] = retry
            if retry > 60:
                # 重试超限：上报后端失败并清理状态机（不静默丢弃）
                self._log(f"⚠ 预约单 #{order_id}: 打印机持续忙碌，放弃自动打印，请手动在标签页打印")
                self._report_scheduled_failure(
                    order_id, ready_tasks, "打印机持续忙碌，预约打印重试超限")
                self._cleanup_scheduled_order(order_id, reason="打印机持续忙碌，重试超限")
                return
            self._log(f"⏰ 预约单 #{order_id}: 打印机正忙，10s 后重试（第 {retry} 次）")
            old = st["print_timer"]
            if old:
                old.stop()
            t = QTimer(self)
            t.setSingleShot(True)
            t.timeout.connect(lambda o=order_id: self._fire_scheduled_print(o))
            t.start(10000)
            st["print_timer"] = t
            return

        self._log(f"⚡ 无障碍预约打印：订单 #{order_id} 共 {len(ready_tasks)} 个文件，开始打印")
        jobs = [j for j in self._tab_jobs(st["tab_key"]) if not getattr(j, 'sent', False)]
        # 到点才建页 ⇒ Word/Office 文件的转换（数页数）此刻才启动，必须等它转完再打：
        # 否则会拿着 page_count=0 去算价/上报，甚至把「正在统计页数」当成空单。
        _pending_stat = self._pending_page_count_stats(jobs)
        if _pending_stat:
            retry = st.get("retry_count", 0) + 1
            st["retry_count"] = retry
            if retry > 60:
                self._log(f"⚠ 预约单 #{order_id}: 文件转换持续未完成，放弃自动打印并上报失败")
                self._report_scheduled_failure(
                    order_id, ready_tasks, "预约打印：文件转换超时")
                self._cleanup_scheduled_order(order_id, reason="文件转换超时")
                return
            self._log(f"⏳ 预约单 #{order_id}: 还有 {len(_pending_stat)} 个文件在转换/统计页数，"
                      f"3s 后重试（第 {retry} 次）")
            self._start_scheduled_print_timer(order_id, int(time.time()) + 3)
            return
        if jobs and self._hold_for_manual_duplex(jobs, st["tab_key"],
                                                 f"预约打印订单 #{order_id}"):
            # 不支持自动双面 + 含双面文件 → 挂起等人工（重试没意义：需要人翻纸）。
            # 不置 printed、不上报失败：订单保持待打印，等人工点「开始打印」。
            self._log(f"⏰ 预约单 #{order_id}: 本机已挂起等人工翻纸"
                      f"（不自动重试、不回报失败；需人工点「开始打印」）")
            self._cleanup_scheduled_order(order_id, reason="需人工翻纸，转为人工打印")
            return
        if jobs:
            if not self._start_print_worker(list(jobs), tab_key=st["tab_key"], interactive=False):
                # 恰好此刻打印机变忙 → 不置 printed，10s 后重试（防丢失）
                self._log(f"⏰ 预约单 #{order_id}: 打印机正忙，10s 后重试")
                self._start_scheduled_print_timer(order_id, int(time.time()) + 10)
                return
            # 确认打印已启动后才置 printed（防假打印：忙时/空标签页不再标记成功）
            st["printed"] = True
            st["printed_ts"] = int(time.time())
            # 打完了就从持久化里摘掉（重启后不该再把它当"待打印的预约单"恢复）
            self._save_scheduled_state()
        else:
            # 标签页无文件（可能被清空/删除，或已被手动打完）→ 不置 printed、不上报。
            # P1（审计 2026-12）：原实现把 retry_count 重置为 0 —— 直接绕过 60 次上限，
            # 每 10 秒空转**永不停**，订单既不打印也不上报，永久卡死在状态机里。
            # 改为与「打印机忙」共用同一重试计数与上限，超限上报失败并结束状态机。
            retry = st.get("retry_count", 0) + 1
            st["retry_count"] = retry
            if retry > 60:
                self._log(f"⚠ 预约单 #{order_id}: 标签页 {st['tab_key']} 持续无待打印文件，"
                          f"放弃自动打印并上报失败（已重试 {retry - 1} 次）")
                self._report_scheduled_failure(
                    order_id, ready_tasks, "预约打印：标签页持续无待打印文件")
                self._cleanup_scheduled_order(order_id, reason="标签页持续无文件，重试超限")
                return
            self._log(f"⚠ 无障碍预约打印：标签页 {st['tab_key']} 无文件，"
                      f"订单 #{order_id} 保持待重试（第 {retry} 次）")
            self._start_scheduled_print_timer(order_id, int(time.time()) + 10)

    def _report_scheduled_failure(self, order_id: int, tasks: list, reason: str):
        """预约单放弃自动打印时统一上报后端失败（绝不静默丢弃）。"""
        if not self._cloud_client:
            return
        for t in tasks or []:
            try:
                self._cloud_client.report_fail(t.task_id, reason)
            except Exception as e:
                logger.warning(f"预约单 #{order_id} 失败上报异常 (task={getattr(t, 'task_id', '?')}): {e}")

    def _lock_scheduled_tab(self, order_id: int, tab_key: str):
        """预约单到点建好的标签页立刻锁定：这一页只属于这一单，不许编辑/追加文件。"""
        tab = self._config.tabs.get(tab_key)
        if not tab:
            return
        tab.frozen = True
        self._save_config()
        try:
            self._refresh_tab_display()
        except Exception:
            pass
        self._log(f"🔒 标签页 {tab_key} 已固定（预约单 #{order_id} 到点自动锁定）")

    # ── 预约单持久化（2026-11-02 现场事故）──────────────────────────────────
    # 为什么必须落盘：后端 `fetch_and_lock_task` 只重推 **queued** 状态的任务，已 accept 的
    # 预约单重启后不会再来一次（#951 就是这么消失的：00:04 收到、00:06 重启后无影无踪）。
    # 关工具/崩溃后重开，未打印的预约单必须自己从本地恢复，到点照样打出来。

    def _scheduled_state_path(self) -> str:
        return os.path.join(paths.get_app_data_dir(), ".scheduled_orders.json")

    @staticmethod
    def _scheduled_task_state(task: CloudTask) -> dict:
        """把 CloudTask 摊平成可 JSON 化的 dict。

        ⚠ 不能直接用 `to_dict()`：它只导出 20 个字段，**丢掉** auto_print / schedule_mode /
        scheduled_ts / remark / source / urgency / cover_page 等 —— 重启后预约单会退化成
        「立即打印」单（甚至丢掉备注和加急标记）。
        """
        d = {}
        try:
            d = dict(task.to_dict())
        except Exception:
            d = {}
        for attr in ("task_id", "order_id", "order_number", "file_name", "copies",
                     "duplex", "page_range", "download_url", "created_at",
                     "local_path", "status", "error_message", "source_md5",
                     "image_orientation", "delivery_enabled", "delivery_location",
                     "urgency", "cover_page", "cover_page_price", "owner_name",
                     "is_admin_print", "uploader_is_admin", "bound_owner_name",
                     "remark", "source", "auto_print", "schedule_mode",
                     "scheduled_at", "scheduled_ts", "schedule_frozen",
                     "retention_hours"):
            try:
                d[attr] = getattr(task, attr)
            except Exception:
                pass
        return d

    def _save_scheduled_state(self):
        """把未打印的预约单写盘（已打印的不写：打印过就是终态，重启后不该再打一遍）。"""
        try:
            data = {}
            for oid, st in self._scheduled_orders.items():
                if st.get("printed"):
                    continue
                ready = [self._scheduled_task_state(t) for t in st["ready"].values()]
                pending = [self._scheduled_task_state(t) for t in st["pending"].values()]
                if not ready and not pending:
                    continue
                data[str(oid)] = {
                    "target_ts": int(st.get("target_ts") or 0),
                    # 时钟偏差必须一起落盘：重启后若丢失，本机时钟偏移又会重新生效
                    "clock_offset": int(st.get("clock_offset") or 0),
                    "tasks": ready,
                    "pending": pending,
                    "queued": bool(st.get("queued")),
                    "frozen": bool(st.get("frozen")),
                    # 🔴-A2（2026-11-10）：标签页归属必须一起落盘。丢了它，重启后到点会重走
                    # 「建标签页」流程，把已经落地成表格行的文件再 append 一遍（同一文件两行、
                    # 打两遍、按两份收钱）。读取时仍要用 `_scheduled_tab_still_owns()` 复核。
                    "tab_key": str(st.get("tab_key") or ""),
                }
            path = self._scheduled_state_path()
            if not data:
                if os.path.isfile(path):
                    os.remove(path)
                return
            tmp = path + ".tmp"
            with open(tmp, "w", encoding="utf-8") as f:
                json.dump(data, f, ensure_ascii=False, indent=2)
            os.replace(tmp, path)
        except Exception as e:
            logger.error(f"保存预约单状态失败: {e}")

    def _load_scheduled_state(self):
        """启动时恢复未打印的预约单（本地文件已不存在的任务跳过并记日志）。"""
        if not self._cloud_client:
            # 云端未启用：没有 CloudClient 就建不了标签页、取不了 PDF 缓存。
            # 文件原样留着，下次启用云端后仍会恢复（绝不在这里删盘）。
            return
        path = self._scheduled_state_path()
        if not os.path.isfile(path):
            return
        try:
            with open(path, "r", encoding="utf-8") as f:
                data = json.load(f)
        except Exception as e:
            logger.error(f"读取预约单状态失败（忽略并删除）: {e}")
            try:
                os.remove(path)
            except OSError:
                pass
            return
        restored = 0
        for oid_s, item in (data or {}).items():
            try:
                oid = int(oid_s)
            except (TypeError, ValueError):
                continue
            if not oid or oid in self._scheduled_orders:
                continue
            st = {
                "target_ts": int(item.get("target_ts") or 0), "ready": {}, "pending": {},
                "timer": None, "print_timer": None,
                "frozen": bool(item.get("frozen")), "delayed_sent": False,
                "printed": False, "printed_ts": 0,
                # 旧状态文件没有该字段 ⇒ 0（行为与改动前一致）
                "clock_offset": int(item.get("clock_offset") or 0),
                # 🔴-A2：恢复标签页归属（旧版本状态文件里没有这个字段 ⇒ 空串 ⇒ 到点重建，
                # 但重建路径已有 task_id 去重兜底，不会再落两行）
                "tab_key": (str(item.get("tab_key") or "") or None),
                "retry_count": 0,
                "queued": bool(item.get("queued")),
            }
            for src_key, bucket in (("tasks", "ready"), ("pending", "pending")):
                for td in item.get(src_key) or []:
                    try:
                        t = CloudTask(dict(td))
                    except Exception as e:
                        logger.warning(f"恢复预约单 #{oid} 的任务失败: {e}")
                        continue
                    t.local_path = td.get("local_path") or ""
                    t.status = td.get("status") or "ready"
                    if not t.task_id:
                        continue
                    if t.local_path and not os.path.isfile(t.local_path):
                        self._log(f"⚠ 预约单 #{oid}: 本地文件已不存在，跳过 {t.file_name}")
                        continue
                    st[bucket][t.task_id] = t
            if not st["ready"] and not st["pending"]:
                continue
            self._scheduled_orders[oid] = st
            restored += 1
            self._log(f"♻ 已恢复预约单 #{oid}：{len(st['ready'])} 个文件就绪"
                      + (f"，目标 {self._fmt_sched(st['target_ts'])}" if st["target_ts"] else ""))
        if restored:
            self._log(f"♻ 共恢复 {restored} 个未打印的预约单（关工具/崩溃都不会丢单）")
            for oid in list(self._scheduled_orders.keys()):
                self._evaluate_scheduled_order(oid)
        self._sync_scheduled_queue_window()

    def _sync_scheduled_queue_window(self, force_show: bool = False):
        """预约状态变化 → 刷新「🖨 打印列表」里的「等待中（预约）」行。

        未到点的预约单**只**在这里显示（不进标签页）；到点建页开打后由
        `_fire_scheduled_print` 再刷一次，把这行从队列里摘掉。
        `force_show=True`（有新单落队列时）把常驻窗叫出来 —— 用户要看得见它在排队。
        """
        try:
            self._sync_local_queue()
            if force_show:
                # 复用既有可见性裁决：操作员主动收起的窗口不会被强行弹回来
                self._sync_stack_list_visible()
        except Exception as e:      # 定时器/信号路径绝不能抛
            logger.debug(f"预约队列刷新失败: {type(e).__name__}: {e}")

    def _on_cloud_start_print(self, order_id: int, scheduled_ts: int, task_ids: list,
                              server_ts: int = 0):
        """后端 start_print：到点兜底 / 冻结解除后重设目标。本地已自触发则幂等跳过。"""
        if not order_id:
            return
        if _is_orders_paused(self):
            logger.info("暂停接单中，忽略预约单 #%s 的开始打印指令", order_id)
            return
        st = self._scheduled_orders.get(order_id)
        if not st:
            self._explain_ignored_start_print(order_id, task_ids)
            return
        if st["printed"]:
            return
        if server_ts:
            st["clock_offset"] = int(server_ts) - int(time.time())
        if scheduled_ts:
            st["target_ts"] = scheduled_ts
        st["frozen"] = False
        self._save_scheduled_state()      # 目标时间可能被后端改了，落盘保命
        if st["pending"]:
            # 仍有文件未就绪 → 继续等待（全部就绪后重新评估）
            self._restart_scheduled_debounce(order_id)
        else:
            self._evaluate_scheduled_order(order_id)

    def _explain_ignored_start_print(self, order_id: int, task_ids: list):
        """后端 start_print 落空时讲清「为什么没打」，同一单 10 分钟只讲一次。

        为什么需要这一段（2026-11-10 现场 HN20261110-0005）：预约单到点遇到**手动双面机型**
        时本机是故意挂起的 —— `_hold_for_manual_duplex()` 亮 ⏸、不回报失败，随后
        `_cleanup_scheduled_order(..., "需人工翻纸，转为人工打印")` 把预约状态机结束了。
        此后服务端每 30 秒重发一次兜底 start_print（子任务还停在 waiting），而这台机器
        已经没有状态机可驱动，只能丢弃。旧实现丢得完全无声：日志里只有「收到开始打印指令」
        反复出现、没有任何结果，现场看起来就是「开始打印指令失效」，还容易误判成后端没发。
        这里只把真实原因写清楚，**不改变行为**：绝不因为收到兜底指令就自动开打 ——
        双面单必须有人翻纸，自动开打会把纸打废（`_hold_for_manual_duplex` 的整个理由）。
        """
        now = time.time()
        if now - self._start_print_ignored_ts.get(order_id, 0.0) < 600:
            return      # 服务端还在每 30 秒重发，同一单 10 分钟讲一次就够
        self._start_print_ignored_ts[order_id] = now
        tids = {int(t) for t in (task_ids or []) if t}
        hit_jobs = []
        pending_hold = False
        for tab in self._config.tabs.values():
            for j in tab.jobs:
                jt = getattr(j, "task_id", 0) or 0
                jo = getattr(j, "order_id", 0) or 0
                if (jt and jt in tids) or (jo and jo == order_id):
                    hit_jobs.append(j)
                    if (not getattr(j, "sent", False)
                            and getattr(tab, "manual_duplex_pending", False)):
                        pending_hold = True
        if not hit_jobs:
            self._log(f"☁ 预约单 #{order_id} 收到开始打印指令，但本机已无这单的任务"
                      f"（可能已人工打印 / 已取消 / 已清理）—— 指令忽略")
        elif all(getattr(j, "sent", False) for j in hit_jobs):
            self._log(f"☁ 预约单 #{order_id} 收到开始打印指令，但本机这单已经打完并回报成功"
                      f" —— 忽略迟到的指令")
        elif pending_hold:
            self._log(f"☁ 预约单 #{order_id} 收到开始打印指令，但本单已转为人工打印："
                      f"含双面文件、当前打印机不支持自动双面，本机挂起等人工点「开始打印」并翻纸"
                      f" —— 自动指令不会再开打（服务端仍在重发，落空即忽略）")
        else:
            self._log(f"☁ 预约单 #{order_id} 收到开始打印指令，但本机这单不在预约队列里"
                      f"（状态机已结束）—— 需要人工点「开始打印」")

    def _cleanup_scheduled_order(self, order_id: int, reason: str = ""):
        """清理预约单状态机（失败/取消/超时未使用）。已打印的订单保留状态防迟到文件二次打印。"""
        st = self._scheduled_orders.pop(order_id, None)
        if not st:
            return
        for t in (st["timer"], st["print_timer"]):
            if t:
                t.stop()
        if reason:
            self._log(f"⏰ 预约单 #{order_id} 已结束: {reason}")
        # 结束（打印完成/放弃/撤单）→ 从持久化里摘掉，重启后不该再打一遍
        self._save_scheduled_state()
        self._sync_scheduled_queue_window()

    def _cleanup_scheduled_orders_for_tab(self, tab_key: str, reason: str = "标签页已清空"):
        """清空/删除标签页时，联动清理指向该标签页的预约单状态机条目。"""
        for oid, st in list(self._scheduled_orders.items()):
            if st.get("tab_key") == tab_key:
                self._cleanup_scheduled_order(oid, reason=reason)

    def _purge_canceled_print_state(self, order_id: int, task_ids) -> dict:
        """撤单时把本机**还会把这一单打出来**的状态全部清掉（D5 第 12 条）。

        为什么必须"真清"而不只是弹窗提示：订单被顾客取消后，本机有四个入口还记得它 ——
        ① 标签页里的 job（手动双面挂起的单子正等着人工点「开始打印」）；② `_auto_print_retry`
        补打队列（打印机忙时暂存、之后自动补打）；③ `_stack_wait` 攒批排队（纸叠打完自动放行）；
        ④ 预约单状态机（到点自触发）。旧实现只弹一句"建议删除对应标签页" —— 只要操作员在
        挂起状态点一次「开始打印」，或队列/预约自动放行，就会把**已经取消的订单**打出来：
        白费纸，顾客那边还是"已取消"，收不到钱。

        清理粒度：只剔除属于该订单/这些 task_id 的项，**不整页丢弃** —— 同一个标签页里可能
        还混着别的订单（补打队列/纸叠排队同理，所以队列项按 task_ids 过滤而不是按 tab_key）。
        返回各处的清理计数，供调用方给出"已清理什么"的事实文案。
        """
        tids = {t for t in (task_ids or []) if t}
        removed = {"jobs": 0, "tabs": 0, "retry": 0, "wait": 0, "entry": 0,
                   "scheduled": 0}

        def _task_hit(job) -> bool:
            """这条 job 是否属于被取消的订单（按 task_id 优先，其次 order_id）。"""
            jt = getattr(job, "task_id", 0) or 0
            if jt and jt in tids:
                return True
            return bool(order_id) and (getattr(job, "order_id", 0) or 0) == order_id

        # ① 标签页任务：只删未完成（未 sent）的；已打出去的留着（删不删都不会再出纸）
        empty_tabs = []
        for key, tab in list(self._config.tabs.items()):
            keep = [j for j in tab.jobs if getattr(j, "sent", False) or not _task_hit(j)]
            if len(keep) != len(tab.jobs):
                removed["jobs"] += len(tab.jobs) - len(keep)
                tab.jobs = keep
                if not any(not getattr(j, "sent", False) for j in tab.jobs):
                    # 该页已无待打印内容 ⇒ 撤掉"挂起等人翻纸"的 ⏸（否则标记永远挂着）
                    tab.manual_duplex_pending = False
                if not tab.jobs:
                    empty_tabs.append(key)
        if empty_tabs:
            removed["tabs"] = len(empty_tabs)
            self._remove_tabs(empty_tabs, reason="云端订单已取消")

        # ② 补打队列（按订单/任务过滤；整页丢会把同页别的订单一起废掉）
        before = len(self._auto_print_retry)
        self._auto_print_retry[:] = [
            it for it in self._auto_print_retry
            if not ((order_id and it.get("order_id") == order_id)
                    or (tids & set(it.get("task_ids") or ())))
        ]
        removed["retry"] = before - len(self._auto_print_retry)

        # ③ 纸叠排队（等纸叠打完再放行的请求；同一个请求里可能混着别的订单的文件）
        new_wait = []
        for req in self._stack_wait:
            jobs = list(req.get("jobs") or [])
            keep = [j for j in jobs if not _task_hit(j)]
            removed["wait"] += len(jobs) - len(keep)
            if keep:
                req["jobs"] = keep
                new_wait.append(req)
        self._stack_wait[:] = new_wait

        # ③b 排队等第 1 趟的攒批单（2026-10-21）：同样要按订单剔，否则上一单打完
        # 它会被自动接着打出来 —— 已取消的订单会白费纸、顾客那边还是「已取消」。
        new_entry_wait = []
        for req in self._stack_entry_wait:
            jobs = list(req.get("jobs") or [])
            keep = [j for j in jobs if not _task_hit(j)]
            removed["entry"] += len(jobs) - len(keep)
            if keep:
                req["jobs"] = keep
                new_entry_wait.append(req)
        self._stack_entry_wait[:] = new_entry_wait

        # ④ 预约单状态机（到点会自触发；调用方可能已清过，这里兜底）
        if order_id and self._scheduled_orders.pop(order_id, None) is not None:
            removed["scheduled"] = 1
            self._save_scheduled_state()      # 撤单后重启不该再把它打出来

        # ⑤ 半成品补救台账（2026-11-10）：顾客撤单后那些"等着补第 2 趟"的半成品
        # 已经没有补救价值（补出来也没人要），直接归档成 abandoned —— 否则补救窗
        # 会一直挂着已取消的单，而它的 job 已经在①里被删掉，谁都点不动。
        removed["remedy"] = 0
        try:
            for _rec in duplex_remedy.pending():
                _hit = False
                for _it in (_rec.get("items") or []):
                    if not isinstance(_it, dict):
                        continue
                    _t = int(_it.get("task_id") or 0)
                    _o = int(_it.get("order_id") or 0)
                    if (_t and _t in tids) or (order_id and _o == order_id):
                        _hit = True
                        break
                if _hit:
                    duplex_remedy.abandon(str(_rec.get("id") or ""),
                                          note=f"云端订单 #{order_id} 已取消")
                    removed["remedy"] += 1
        except Exception as _e:
            self._log(f"⚠ 半成品台账清理失败：{type(_e).__name__}: {_e}")

        if any(removed.values()):
            self._save_config()
            self._rebuild_table()
            self._refresh_tab_display()
            self._sync_edit_enabled(False)
            if removed["wait"] or removed["entry"]:
                self._sync_stack_button()
            if removed["entry"]:
                self._refresh_stack_queue()
            # 撤单后这些任务不再被引用 → 暂存副本按引用回收（避免越堆越多）
            self._sweep_staged_files("云端订单已取消")
            self._log(f"🧹 已清理订单 #{order_id} 的待打印状态：标签页任务 {removed['jobs']} 个"
                      f" / 空标签页 {removed['tabs']} 个 / 补打队列 {removed['retry']} 条"
                      f" / 纸叠排队 {removed['wait']} 个"
                      f" / 待打攒批单 {removed['entry']} 个"
                      f" / 预约单 {removed['scheduled']} 个"
                      f" / 半成品补救 {removed.get('remedy', 0)} 批")
            if removed.get("remedy"):
                self._refresh_remedy_action_text()
                _dlg = getattr(self, "_remedy_dialog", None)
                if _dlg is not None:
                    try:
                        _dlg.reload()
                    except (AttributeError, RuntimeError):
                        pass
        return removed

    def _on_cloud_order_canceled(self, order_id: int, task_ids: list, fix_status: str = ""):
        """云端订单**不可再打印** → 通知任务列表窗口更新状态，若正在打印则立即取消。

        `fix_status` 非空 = 管理员在结算页**人工订正**为终态（canceled/abandoned/rejected，
        后端 reason="manual_fix"）—— 与「顾客主动取消」走同一套清理（订单确实不该出纸），
        只有文案按来源区分，别把人工订正说成「被用户取消」。默认值 "" 保证既有两参调用不破。
        """
        fix_label = order_status_label_cn(fix_status) if fix_status else ""
        reason = (f"已被人工订正为「{fix_label}」" if fix_label else "已被用户取消")
        # ⚠ 这里**不再自己写一行日志**：cloud_client 收到 order_canceled 时已经发过同一条
        #   status_message（「☁ 订单 #N 已被用户取消」/「…已被人工订正为「X」，本机相关
        #   任务已停止」），两边各写一遍会让同一时刻出现两条一模一样的行（人工订正时是
        #   只差后缀的两行），现场读成"取消通知发了两遍"（2026-10-28 订单 #822 现场）。
        self._cloud_canceled_orders.add(order_id)  # 拒收该订单迟到的 print_task/状态更新（防乱序复活）
        if self._cloud_task_window:
            self._cloud_task_window.mark_canceled(order_id, task_ids)
        # 预约单被取消 → 清理预约状态机（停掉到点倒计时）
        if order_id in self._scheduled_orders:
            self._cleanup_scheduled_order(order_id, reason=reason)

        # 检查当前打印的任务是否包含被取消的 task_id → 立即终止打印
        cancel_current_print = False
        if self._worker and self._worker.isRunning():
            for job in self._worker._jobs:
                if job.task_id in task_ids or job.order_id == order_id:
                    cancel_current_print = True
                    break
        if cancel_current_print:
            # 「已自动取消」没说清**取消的是什么**（订单？打印作业？云端状态？）——
            # 这里只中止本机这次打印作业；订单本身不可再打印的原因见上一行日志。
            self._log(f"☁ 订单 #{order_id} 正在本机打印 → 已中止本机打印作业"
                      f"（订单{reason}）")
            self._worker.cancel()

        # D5 第 12 条：**真的清掉**还会把它打出来的状态（标签页任务 / 补打队列 / 纸叠排队 /
        # 预约单），而不是只弹一句"建议删除对应标签页" —— 手动双面挂起的订单要靠人工点
        # 「开始打印」，补打队列与纸叠排队也会自动放行，留着任务就会把已取消订单打出来。
        purged = self._purge_canceled_print_state(order_id, task_ids)
        if any(purged.values()):
            detail = []
            if purged["jobs"]:
                detail.append(f"标签页任务 {purged['jobs']} 个")
            if purged["tabs"]:
                detail.append(f"空标签页 {purged['tabs']} 个")
            if purged["retry"]:
                detail.append(f"补打队列 {purged['retry']} 条")
            if purged["wait"]:
                detail.append(f"纸叠排队 {purged['wait']} 个文件")
            if purged.get("entry"):
                detail.append(f"待打攒批单 {purged['entry']} 个文件")
            if purged["scheduled"]:
                detail.append(f"预约单 {purged['scheduled']} 个")
            QMessageBox.information(
                self, ("任务已订正" if fix_label else "任务已取消"),
                f"订单 #{order_id} {reason}，本机待打印的该订单任务已自动清理："
                + "、".join(detail) + "\n（不会再被打出来）",
            )

    def _on_cloud_order_accepted(self, tasks: list):
        """用户从云端任务列表窗口确认添加订单中的全部任务到同一个新标签页。"""
        if not tasks:
            return
        if not self._has_members():
            # 云端订单同样需要归属成员（谁打印的），无成员时禁止接收
            self._show_no_member_hint()
            return
        for task in tasks:
            self._mark_processed_task(task.task_id)
        tab_key = self._add_cloud_tasks_to_new_tab(tasks)
        # 通知后端：订单已接受（后端权威校验订单是否仍有效；已取消 → 409 拒绝）
        if tasks[0].order_id and self._cloud_client:
            result = self._cloud_client.accept_order_to_server(tasks[0].order_id)
            if result == "canceled" and tab_key:
                # 订单已被用户取消（cancel 通知尚未到达本机，添加发生在通知窗口期）：
                # 撤回该订单已加入标签页的任务，防止打印已取消订单
                oid = tasks[0].order_id
                self._log(f"☁ 订单 #{oid} 已被取消，撤回标签页 {tab_key} 中该订单的任务")
                tab = self._config.tabs.get(tab_key)
                if tab is not None:
                    keep = [j for j in tab.jobs if getattr(j, 'order_id', 0) != oid]
                    if len(keep) != len(tab.jobs):
                        tab.jobs = keep
                        self._save_config()
                        self._rebuild_table()
                        self._refresh_tab_display()
                        self._sync_edit_enabled(False)
                from PySide6.QtWidgets import QMessageBox
                QMessageBox.warning(
                    self, "订单已取消",
                    f"订单 #{oid} 已被用户取消，无法添加，已撤回相关任务。")

    def _on_cloud_order_rejected(self, tasks: list):
        """用户从云端任务列表窗口打回订单中的任务。"""
        for task in tasks:
            self._mark_processed_task(task.task_id)
        if tasks and tasks[0].order_id and self._cloud_client:
            self._cloud_client.reject_order_to_server(tasks[0].order_id)
        for task in tasks:
            self._cloud_tasks.pop(task.task_id, None)

    # ──────── 暂停接单时间段（仅 COM 转换）────────

    def _pause_state_now(self, now=None):
        """当前暂停状态（纯函数评估；定时规则/手动覆盖过期均自动处理）。"""
        return _order_schedule.evaluate_pause_state(
            getattr(self._config, "cloud_order_schedule", {}) or {},
            now or datetime.now())

    def _effective_accept_orders(self) -> bool:
        """此刻是否真的接收云端打印任务（启用接单 × 未处于暂停时段）。"""
        return bool(getattr(self._config, "cloud_take_orders", False)
                    and not self._pause_state_now().paused)

    def _sync_cloud_mode(self, report: bool = True, log_transition: bool = True) -> None:
        """评估暂停状态 → 写入 CloudClient →（状态变化时）上报后端 / 记日志 / 更新状态栏。

        暂停期间只影响**新任务**：正在出纸的批次、手动双面第 2 趟、已开始的攒批都不打断。
        """
        sched = _order_schedule.normalize_schedule_for_save(
            getattr(self._config, "cloud_order_schedule", {}) or {})
        changed_cfg = (sched != getattr(self._config, "cloud_order_schedule", None))
        if changed_cfg:
            self._config.cloud_order_schedule = sched
            try:
                self._save_config(sync_ui=False)
            except Exception:
                logger.debug("保存过期手动覆盖清理结果失败", exc_info=True)
        state = _order_schedule.evaluate_pause_state(sched)
        self._pause_state = state
        accept = bool(getattr(self._config, "cloud_take_orders", False) and not state.paused)
        convert = bool(getattr(self._config, "cloud_convert_worker", True))
        pause_source = state.source if state.paused else ""
        pause_reason = state.reason if state.paused else ""
        pause_until = state.until_iso if state.paused else ""
        sig = (accept, convert, pause_source, pause_reason, pause_until,
               state.paused, state.source, state.rule_name, state.until_iso)
        prev_sig = self._last_pause_sig
        changed = (sig != prev_sig)
        self._last_pause_sig = sig
        client = getattr(self, "_cloud_client", None)
        if client is not None:
            client.set_mode_state(
                accept_orders=accept, convert_worker=convert,
                pause_source=pause_source, pause_reason=pause_reason,
                pause_until=pause_until, report=False)
            if report and changed:
                try:
                    client.report_mode_state()
                except Exception:
                    logger.debug("上报设备模式失败", exc_info=True)
        prev_accept = getattr(self, "_last_accept_state_for_log", None)
        self._last_accept_state_for_log = accept
        if log_transition and changed:
            if not accept and (prev_accept is not False or prev_sig is None):
                if state.paused:
                    when = state.until_text or "手动恢复"
                    self._log(
                        f"🌙 已进入暂停接单（仅作转换）：{state.reason or '定时规则'}"
                        f"；预计 {when} 恢复。当前不接新打印单，订单留在云端排队；"
                        "后台转换服务仍在运行")
                elif not getattr(self._config, "cloud_take_orders", False):
                    self._log("⏸ 已关闭接单：本机不再接收打印任务"
                              + ("（后台云端转换服务仍开启）"
                                 if convert else "（后台云端转换服务也关闭）"))
                # 刚进入暂停：把本地已下载、尚在防抖/排队的自动打印任务退回云端排队
                try:
                    self._defer_local_auto_prints_for_pause()
                except Exception:
                    logger.debug("暂停时退回本地自动打印队列失败", exc_info=True)
            elif accept and prev_accept is False:
                self._log("☀ 已恢复接单：正在处理暂停期间排队的订单")
        try:
            self._update_cloud_status()
        except Exception:
            pass

    def _tick_order_pause(self) -> None:
        """定时器（5s）：跨午夜/休眠唤醒/手动覆盖到期都靠这里重新评估。"""
        try:
            self._sync_cloud_mode(report=True, log_transition=True)
            tray = getattr(self, "_tray", None)
            if tray is not None:
                sync_tip = getattr(tray, "sync_mode_state", None)
                if callable(sync_tip):
                    sync_tip()
        except Exception:
            logger.debug("暂停接单评估定时器异常", exc_info=True)

    def _defer_local_auto_prints_for_pause(self) -> None:
        """刚进入暂停时：本地已收进自动打印队列（尚未开打）的任务退回云端 queued。"""
        tasks = []
        for oid, lst in list(getattr(self, "_auto_print_queue", {}).items()):
            for t in lst or []:
                tasks.append(t)
            self._auto_print_queue.pop(oid, None)
            tm = self._auto_print_timers.pop(oid, None)
            if tm is not None:
                try:
                    tm.stop()
                except Exception:
                    pass
        if not tasks:
            return
        ids = []
        for t in tasks:
            try:
                self._enqueued_cloud_tasks.discard(t.task_id)
                if t.task_id not in self._processed_cloud_tasks:
                    ids.append(t.task_id)
                self._cloud_tasks.pop(t.task_id, None)
            except Exception:
                continue
        client = getattr(self, "_cloud_client", None)
        if client is not None and ids:
            try:
                client.defer_task_ids(ids)
                drop = getattr(client, "drop_pending_task", None)
                if callable(drop):
                    for tid in ids:
                        drop(tid)
            except Exception:
                logger.debug("退回暂停期间自动打印任务失败", exc_info=True)
        self._log(f"⏸ 暂停接单：已把 {len(ids)} 个尚未开打的自动打印任务退回云端排队")

    def _pause_orders_for(self, minutes: int | None = None) -> None:
        """托盘/快捷入口：立即手动暂停接单（minutes=None = 暂停至手动恢复）。"""
        cfg = copy.deepcopy(getattr(self._config, "cloud_order_schedule", {}) or {})
        self._config.cloud_order_schedule = _order_schedule.set_manual_pause(
            cfg, minutes=minutes, reason="手动暂停接单")
        try:
            self._save_config(sync_ui=False)
        except Exception:
            logger.debug("保存手动暂停失败", exc_info=True)
        self._sync_cloud_mode(report=True, log_transition=True)
        if minutes:
            self._log(f"⏸ 已手动暂停接单 {int(minutes)} 分钟（仅作云端转换）")
        else:
            self._log("⏸ 已手动暂停接单（暂停至手动恢复；仅作云端转换）")

    def _resume_orders(self) -> None:
        """立即恢复接单：定时暂停 → 本时段临时恢复；手动暂停 → 清除覆盖。"""
        before = self._pause_state_now()
        cfg = copy.deepcopy(getattr(self._config, "cloud_order_schedule", {}) or {})
        self._config.cloud_order_schedule = _order_schedule.set_manual_resume(cfg)
        try:
            self._save_config(sync_ui=False)
        except Exception:
            logger.debug("保存恢复接单失败", exc_info=True)
        self._sync_cloud_mode(report=True, log_transition=True)
        if before.paused and before.source == "schedule":
            self._log(f"☀ 本时段临时恢复接单（{before.until_text or '时段结束'} 后按规则重新暂停）")
        else:
            self._log("☀ 已恢复接单")

    def _open_pause_schedule_dialog(self) -> None:
        """打开「暂停接单时间段设置」对话框（托盘/入口共用）。"""
        from pause_schedule_dialog import PauseScheduleDialog
        dlg = PauseScheduleDialog(
            self, copy.deepcopy(getattr(self._config, "cloud_order_schedule", {}) or {}),
            take_orders=bool(getattr(self._config, "cloud_take_orders", False)))
        if dlg.exec() == QDialog.DialogCode.Accepted:
            self._config.cloud_order_schedule = _order_schedule.normalize_schedule_for_save(
                dlg.result_config())
            try:
                self._save_config(sync_ui=False)
            except Exception:
                logger.debug("保存暂停时段失败", exc_info=True)
            self._sync_cloud_mode(report=True, log_transition=True)
            self._log("⏰ 暂停接单时间段设置已保存")

    def _cloud_mode_tooltip(self) -> str:
        """托盘悬停提示里的云端模式说明。"""
        if not getattr(self._config, "cloud_enabled", False):
            return "云端：未启用"
        client = getattr(self, "_cloud_client", None)
        if not (client and client.is_connected()):
            return "云端：未连接"
        state = self._pause_state_now()
        take = bool(getattr(self._config, "cloud_take_orders", False))
        convert = bool(getattr(self._config, "cloud_convert_worker", True))
        if take and not state.paused:
            return "云端：接单中" + ("（后台转换开）" if convert else "（后台转换关）")
        if take and state.paused:
            when = state.until_text or "手动恢复"
            return f"云端：暂停接单（仅转换，预计 {when} 恢复）"
        return "云端：仅转换（未接单）" if convert else "云端：已连接（未接单、未开转换）"

    def _on_cloud_connection_changed(self, connected: bool):
        """云端连接状态改变。连线后的网络同步放到后台线程执行，避免阻塞 UI（主线程）。"""
        self._cloud_connected = connected
        self._update_cloud_status()
        if connected:
            # 2026-12：重连后立刻把当前暂停/转换模式再同步一次（connect query 已带，
            # 这里兜底服务端重启丢失内存镜像/老后端忽略 query 的情况）。
            try:
                self._sync_cloud_mode(report=True, log_transition=False)
            except Exception:
                logger.debug("重连后同步云端模式失败", exc_info=True)
            # 攒批模式状态（2026-10）：一连上就先报一次，移动端立刻能看到「攒批中/未开」
            self._report_stack_state()
            # 双面能力（2026-12）：连上就把本机在役打印队列的能力/人工盖章报给云端，
            # 别的设备（或这台重装后）随后能通过 printer_state 的 capabilities 回填，
            # 不必在每台机器上重盖一遍章 —— 见 capability_sync.py。
            self._report_printer_capabilities_to_cloud()
            # 上线对账（2026-11 需求 2）：注册/接单状态里若带着离线期望就补落地，
            # 没带就什么都不做（等服务端用 set_stack_mode reason=offline_intent 补发）。
            self._reconcile_stack_intent()
            threading.Thread(
                target=self._conn_sync_worker,
                daemon=True,
                name="cloud-conn-sync",
            ).start()
        else:
            # 断开 = 下一条连接可以重新尝试同一条离线期望
            self._stack_intent_sig = None

    def _on_cloud_printer_state(self, state: dict):
        """（主线程）后端接单状态推送（PySide6 自动排队到主线程）。
        - 2026-12 多设备接单：不再有「唯一接管者被占用」，claim 总是成功；
          此分支保留兼容旧后端（take_orders_rejected）与正常状态缓存；
        - 正常状态更新缓存，并把本机所有者（owner_name）持久化到配置——
          新建标签页时作为默认订单归属者（2026-12）。"""
        if not isinstance(state, dict):
            return
        self._cloud_printer_state_cache = state
        # 双面能力回填（2026-12）：云端按"设备+打印队列"记的人工结论 → 本机 printer_profiles。
        # 现场：某台设备同时挂着 M232（真自动双面）与 LaserJet 1020（驱动虚报），只靠本机
        # 自动探测会把 1020 判成自动双面、走驱动自带的手动双面向导（HN20261208-0004）。
        try:
            self._apply_cloud_capabilities(state)
        except Exception:
            logger.debug("云端双面能力回填失败（忽略）", exc_info=True)
        # 离线期望对账（2026-11 需求 2）：接单状态里带 stack_pending 时补落地一次
        self._reconcile_stack_intent(state)
        # 本机所有者同步（授权页绑定后后端广播，本机立即生效，无需重启工具）
        owner = (state.get("owner_name") or "").strip()
        if owner and owner != (getattr(self._config, "cloud_owner_name", "") or "").strip():
            self._config.cloud_owner_name = owner
            try:
                self._save_config(sync_ui=False)
            except Exception:
                pass
        if state.get("take_orders_rejected"):
            msg = state.get("message", "打印机已被其他设备接管")
            self._log(f"☁ 接单续期失败：{msg}")
            self._config.cloud_take_orders = False
            try:
                self._save_config(sync_ui=False)
            except Exception:
                pass
            if self._cloud_client:
                self._cloud_client.take_orders = False
            from PySide6.QtWidgets import QMessageBox
            QMessageBox.warning(self, "无法启用接单", f"{msg}\n\n本机「启用接单」已自动关闭。")

    def _conn_sync_worker(self):
        """后台线程：连线后同步（成员名单 / 离线订单换号 / 状态 / 离线上报）。
        这些均为同步网络请求，放后台避免 UI 卡死；日志与 UI 刷新经信号回主线程。
        成员名单拉取放在最前，尽早更新归属下拉（占位名可尽快被真实名单替换），
        不被耗时的离线订单换号拖在后面。"""
        try:
            # ① 成员名单：最先拉取+写配置（后台），UI 刷新经信号回主线程。
            #    放最前：让归属下拉尽快替换掉占位名（张三/李四），不等慢的订单换号。
            try:
                self._refresh_owner_names_from_cloud_net()
                self._ownerComboRefreshed.emit()   # 拉完立即刷新下拉
            except Exception as e:
                logger.debug(f"同步云端成员名单失败: {e}")
            # ② 逐个 -L 离线订单换号（逐单同步 requests，最耗时，放最后）
            try:
                self._sync_local_orders_to_cloud()
            except Exception as e:
                logger.warning(f"同步本地订单号失败: {e}")
            if self._cloud_client:
                try:
                    self._cloud_client.sync_pending_statuses()
                except Exception as e:
                    logger.warning(f"云端状态同步失败: {e}")
            # 离线订单上报（同步网络）
            if self._offline_sync and self._cloud_client:
                try:
                    count = self._offline_sync.sync_all_pending_orders(
                        server_url=self._cloud_client.api_url,
                        token=self._cloud_client.auth_token,
                    )
                    if count > 0:
                        self._cloudConnSyncLog.emit(f"📋 离线订单已同步: {count} 个任务已上报云端")
                except Exception as e:
                    self._cloudConnSyncLog.emit(f"⚠️ 离线订单同步失败: {e}")
            # ③ 全部订单已上云 → 清空本地订单库副本（数据改为云端储存；重试耗尽的行保留防丢）
            if self._offline_sync:
                try:
                    if self._offline_sync.count_unsynced() == 0:
                        cleared = self._offline_sync.clear_all()
                        if cleared > 0:
                            self._cloudConnSyncLog.emit(f"📋 本地订单已全部上云，清空本地 {cleared} 条订单记录")
                except Exception as e:
                    logger.debug(f"清理本地订单库失败: {e}")
        finally:
            # 价格同步（云端模式以服务器 pricing.json 为权威，连线后拉最新）
            try:
                self._sync_pricing(from_thread=True)
            except Exception:
                pass
            # 成员归属下拉刷新回主线程执行（幂等：已刷过一次也无妨）
            self._ownerComboRefreshed.emit()

    def _on_owner_combo_refreshed(self):
        """（主线程）后台成员名单同步完成后，刷新归属下拉。"""
        if hasattr(self, '_owner_combo') and self._owner_combo:
            try:
                self._update_owner_combo_items()
            except Exception:
                pass

    def _on_refresh_tab_display_safe(self):
        """（主线程）后台同步换号完成后，刷新标签页显示（必须回主线程操作控件）。"""
        try:
            self._refresh_tab_display()
        except Exception:
            pass

    def _on_cloud_status_message(self, msg: str):
        """云端日志消息 → 写入界面日志。"""
        self._log(msg)

    def _on_cloud_auth_failed(self, msg: str):
        """云端认证失败 → 日志 + 弹窗提示（自动重试中，超过上限后停止）。"""
        self._log(f"🚫 云端认证失败：{msg}")
        from PySide6.QtWidgets import QMessageBox
        QMessageBox.warning(
            self,
            "云端认证失败",
            f"{msg}\n\n工具将自动重试连接。若持续失败，请检查云端令牌（cloud_token）是否已更新。",
        )

    def _on_cloud_token_issued(self, token: str, scopes: list):
        """S1-01：本机专用 token 自签成功 → 持久化，并让离线同步/本地服务改用新 token。"""
        try:
            self._config.cloud_device_token = token or ""
            self._save_config(sync_ui=False)
        except Exception as e:
            logger.warning(f"保存本机专用 token 失败: {e}")
        _scopes = ",".join(scopes or []) or "print"
        self._log(f"🔑 已启用本机专用 token（scopes={_scopes}；只存本机配置，可单独吊销）")
        # 离线补报与收支代理原先用配置里的全局 token → 换成本机 token（本机 token 优先）
        _tok = self._cloud_client.auth_token if self._cloud_client else self._config.cloud_token
        try:
            if self._offline_sync and self._config.cloud_enabled:
                self._offline_sync.start_background_sync(
                    server_url=self._config.cloud_api_url, token=_tok)
        except Exception as e:
            logger.debug(f"同步离线队列 token 失败: {e}")
        try:
            if self._stats_server is not None:
                self._stats_server.update_config(self._config.cloud_api_url, _tok)
        except Exception as e:
            logger.debug(f"同步本地服务 token 失败: {e}")

    def _on_cloud_token_invalid(self):
        """S1-01：本机 token 被吊销/失效 → 清除保存值（客户端已自动回退全局 token）。"""
        if not self._config.cloud_device_token:
            return
        self._config.cloud_device_token = ""
        try:
            self._save_config(sync_ui=False)
        except Exception as e:
            logger.warning(f"清除失效的本机 token 失败: {e}")
        self._log("⚠ 本机专用 token 已失效，已回退全局 token；下次重连会重新签发")

    def _on_cloud_pull(self):
        """手动拉取云端排队任务。"""
        if self._cloud_client:
            self._cloud_client.pull_pending()
            self._log("☁ 已手动请求拉取云端排队任务")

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


    # ──────── 复制详情 ────────

    def _price_detail_text(self, tab_key: str = "", create: bool = True) -> tuple[str, str]:
        """拼出「复制计费明细」那段原文，并（默认）确保这一页已有订单号 + reserved 预留单。

        返回 (文本, 订单号)。2026-11 从 `_on_copy_detail` 抽出来给两条调用方共用：
          · 界面按钮 `_on_copy_detail`（写剪贴板）
          · 智能助手 op `tabs.price_detail`（小印发价前落单；桥 print_price_detail 用它）
        文本格式被 tests/verify_copy_reserved_sync.py 与 verify_copy_price_*.js 逐字钉住，别改。
        create=False：只取已有单号、不取号也不上报（打印中的页用，免得把 sent 打回 reserved）。
        """
        tab_key = str(tab_key or self._current_tab)
        tab = self._config.tabs.get(tab_key)
        jobs = tab.jobs if tab else []
        if not jobs:
            return "", ""
        # 页数没确认完（统计中 / 损坏）⇒ 不拼「≈」估算明细、不取号、不上报预留单。
        # 界面按钮与助手 `tabs.price_detail` 都先各自提示/报错；这里再兜一层，防新调用方绕过。
        if self._price_copy_block_message(jobs):
            return "", ""
        if create:
            order_number = self._ensure_order_number(tab_key)
            # v4.6 同口径（与「复制」`_on_copy_total` 一致）：复制计费明细也算"确认下单"，
            # 同样把文件明细 + 备注 + 价格 + 附加服务同步到后端（reserved 非空占位）。
            # 缺这一步会出现：只点「复制计费明细」不点「复制」时，云端订单还是旧数据/空占位
            # （钉住：tests/verify_copy_reserved_sync.py）。
            if order_number and self._cloud_client and self._cloud_client.is_connected():
                self._upload_reserved_order(order_number, tab_key)
        else:
            order_number = next((str(j.order_number) for j in jobs
                                 if getattr(j, "order_number", "")), "")
        lines = []
        if order_number:
            lines.append(f"订单号: {order_number}")
            lines.append("-" * 14)
        lines.append("计费明细")
        lines.append("-" * 14)
        for i, job in enumerate(jobs, 1):
            cost, formula = calc_cost(job.page_count, job.copies, job.duplex,
                                       self._config.simplex_price, self._config.duplex_price,
                                       job.page_range, job_simplex_pages(job))
            display = job.display_name or os.path.basename(job.file_path)
            lines.append(f"{i}. {display}")
            lines.append(f"   {job.copies}x {'双面' if job.duplex=='on' else '单面'} 范围:{job.page_range or '全部'}")
            if cost > 0:
                lines.append(f"   {formula} = ¥{cost:.2f}")
        total = sum(calc_cost(j.page_count, j.copies, j.duplex,
                              self._config.simplex_price, self._config.duplex_price,
                              j.page_range, job_simplex_pages(j))[0] for j in jobs)
        # 与界面合计（_update_total_cost）口径一致：附加服务费（派送/加急/首页）
        extra = tab.calc_extra_total(total, self._config) if tab else 0.0
        if extra > 0:
            lines.append(f"附加服务费: ¥{extra:.2f}")
        # 合计行：上方一条与抬头同款的分隔线 + 💰 前缀（2026-10-21 用户要求；与小程序/APP 的
        # 「💰合计」同口径）。钉住：tests/verify_copy_reserved_sync.py ③b
        lines.append("-" * 14)
        lines.append(f"💰合计: ¥{total + extra:.2f}")
        return "\n".join(lines), order_number

    def _on_copy_detail(self):
        """复制当前标签页的计费明细到剪贴板（含订单号）。无成员时禁止创建订单。"""
        if not self._has_members():
            self._show_no_member_hint()
            return
        if self._block_price_copy_if_unconfirmed(self._get_current_jobs(), "复制计费明细"):
            return
        text, _order_number = self._price_detail_text()
        if not text:
            return
        QApplication.clipboard().setText(text)
        if self._copy_detail_btn:
            self._copy_detail_btn.setText("✅ 已复制")
            self._copy_detail_btn.setEnabled(False)
        if self._copy_total_timer:
            self._copy_total_timer.start(5000)

    # ──────── 转换完成回调 ────────

    @staticmethod
    def _duplex_mode_for_orientation(orientation: str) -> str:
        """双面翻转轴按**页面方向**推导（短边流程的唯一推导入口，2026-11 需求 4）。

        横版内容（landscape）双面按**短边**翻，翻过来才是正的；竖版（portrait）按
        **长边**翻（默认值）。方向未知（"" / "mixed"）时保守取长边 —— 与历史行为一致，
        且 manual_duplex 的「长边才补偿第 2 趟 180°」口径匹配。

        云端/本地落单与转换完成后的复核都用这一个函数，别在别处再手写一遍三元表达式。
        """
        return "short-edge" if (orientation or "").strip().lower() == "landscape" else "long-edge"

    def _settle_pdf_ready(self, tab_key: str, target_row: int, *, page_count: int,
                          orientation: str, old_page_count: int,
                          old_orientation: str) -> bool:
        """PDF 刚到手（真正转换 / 缓存命中）⇒ 把**这一行**按新事实收尾；False = 已打回撤下。

        调用方只负责把 cached_pdf / page_count / orientation / blank_tail 写到 job 上，
        其余"因页数而变"的动作全在这里，两个入口共用这一份：

          页数变了 ⇒ 还原末尾空白页排除 → 云端每文件选项落地 → 本地默认排末尾空白页
          → 单页归一化 → 双面翻转轴复核 → 落盘
          → 表格（页数 / 方向 / 单/双面 / 费用）局部刷新 → 右侧「编辑选中任务」面板重画。

        为什么必须一份（2026-12-05 用户截图）：真转换与缓存命中是**同一个事实**的两个
        入口，原先各写一套，于是加功能总只补了一边 —— 2026-10-28 缓存命中漏了
        blank_tail（页数列一个 ⚠ 都没有），2026-12-05 漏了 `_set_duplex_cell`：命中缓存的
        .xls 页数/方向/费用都更新了，「单/双面」永远停在「检测中」，右侧面板也还按
        "页数未知"的样子亮着双面与「分两趟打印 · 中途需翻纸」。同一个事实只许一套收尾。
        """
        jobs = self._tab_jobs(tab_key)
        if not (0 <= target_row < len(jobs)):
            return False

        # 换引擎重转 / 重新命中缓存 ⇒ 页数可能变。旧的"排除范围"是按旧页数算出来的，
        # 对不上就是错页，所以先还原成排除前的范围再按新页数重标（默认开启时随后自动重排）。
        if (jobs[target_row].blank_undo_range is not None
                and int(page_count or 0) != int(old_page_count or 0)):
            jobs[target_row].page_range = jobs[target_row].blank_undo_range or ""
            jobs[target_row].blank_undo_range = None
            self._log(f"↩ 页数变化（{old_page_count}→{page_count}）："
                      f"已还原末尾空白页的排除，按当前开关重排")

        # ── 顾客勾的每文件开关：Word 文件到这里才第一次有 PDF ──
        # 落地时 page_count/blank_tail 都是 0 ⇒ 「排除末尾空白页」与「封面单独打印」当场
        # 做不了（原先就是这样被静默丢掉的）。这里补落地一次；幂等 guard 在
        # `_apply_cloud_file_options` 里（已排过 / 页数仍未知 ⇒ 不重复动作）。
        if not self._apply_cloud_file_options(jobs[target_row]):
            # 顾客填的封面页校验不合格 ⇒ 已打回并撤下该文件，这一行不用再更新
            return False

        # ── 本地默认「排除末尾空白页」（2026-11-13 默认开启）──
        # 云端单的排除由上面的顾客请求位负责；本地单按默认开关真正排掉。放在这里是因为
        # 下面的单页归一化马上要读 page_range（排完只剩 1 页 ⇒ 直接改单面）。
        if self._auto_exclude_blank_tail(jobs[target_row]) > 0:
            self._save_config()

        # ── 单页归一化：有效页数 == 1 的本地文件一律改单面（2026-10-17 现场事故）──
        # 现场：单页 docx 的 job.duplex="on"（print_config.json 里 page_count=1）→ 日志
        # 「正在打印 (份数:1, 双面:on)」→ 驱动弹 HP「双面打印说明」向导，打出一张空白页 +
        # 正式页。1 页纸物理上不可能双面（配对需要 2 页），请求双面只会多走一张空白纸。
        # 页数**未知(0) 不是 1 页**：`_count_pages_in_range("", 0) == 0`，绝不能归一化
        # （否则云端/还没分析出页数的文件会被误判成单面而丢掉双面）。
        # ⚠ 打印侧另有一道**硬闸门**（`PrintWorker._effective_duplex`，按真实 PDF 数页），
        #    覆盖云端订单 / 旧配置 / 手工改坏；这一道只负责让界面与配置先和事实一致。
        _single_page_norm = False
        _job = jobs[target_row]
        _is_img = (bool(_job.file_path)
                   and os.path.splitext(_job.file_path)[1].lower() in self.IMAGE_EXTS)
        if (not _is_img and _job.duplex == "on"
                and int(_count_pages_in_range(_job.page_range or "", _job.page_count or 0)) == 1):
            _job.duplex = "off"
            _single_page_norm = True
            self._log(f"  → {_job.display_name or os.path.basename(_job.file_path)} "
                      f"实际只打 1 页 → 自动改为单面"
                      f"（1 页双面物理上不可能，请求双面会让驱动多送一张空白纸）")

        # ── 翻转轴复核：真实 PDF 到手后，方向可能跟落地时的猜测不一样 ──
        # 落地时 `.doc` 完全没有方向（""）、`.docx` 只有 XML 粗判，duplex_mode 只能按
        # 「横=短边 / 其它=长边」先猜一把（`_duplex_mode_for_orientation`）。短边双面的
        # Word 没转 PDF 就下单，就是靠这一猜。转完才发现真方向 ⇒ 短边/长边必须按**新方向**
        # 再来一次，否则竖版正文被猜成横向 → 按短边翻，第 2 趟整页是歪的。
        # 只在"这一行还是自动推导值"时纠正：操作员在编辑面板显式选过的长/短边一律不动。
        _axis_fixed = False
        if (not _is_img) and orientation in ("portrait", "landscape"):
            _auto_before = self._duplex_mode_for_orientation(old_orientation)
            _cur_mode = str(getattr(_job, "duplex_mode", "") or "").strip().lower()
            if _cur_mode in ("", _auto_before):
                _auto_after = self._duplex_mode_for_orientation(orientation)
                if _auto_after != _cur_mode:
                    _job.duplex_mode = _auto_after
                    _axis_fixed = True
                    _ori_cn = "横" if orientation == "landscape" else "竖"
                    _axis_cn = "短边" if _auto_after == "short-edge" else "长边"
                    self._log(f"  → {_job.display_name or os.path.basename(_job.file_path)} "
                              f"实际是{_ori_cn}版 → 双面翻转轴改为「{_axis_cn}」"
                              + ("（横向内容按短边翻，第 2 趟不补偿 180°）"
                                 if _auto_after == "short-edge" else ""))

        self._save_config()

        # 仅当目标标签页是当前前台标签页时才更新表格（后台标签页表格不可见）
        if not tab_key or tab_key == self._current_tab:
            self._set_current_jobs(jobs)
            if target_row < self._table.rowCount():
                self._set_pages_cell(target_row, jobs[target_row])
                ori_map = {"portrait": "竖", "landscape": "横", "mixed": "混"}
                ori_text = ori_map.get(orientation, "")
                self._table.item(target_row, self.COL_ORIENT).setText(ori_text)
                # 页数一到，「单/双面」立刻按生效值刷新（Phase 0.4：不再只在
                # 「单页归一化 / 翻转轴复核」时才重画 —— 那样 1 页文件在转换完成前一直
                # 写着「检测中」，转完却又可能停在旧文案）。文案口径全在 _duplex_cell_text。
                self._set_duplex_cell(target_row, jobs[target_row])
                if _single_page_norm or _axis_fixed:
                    # 归一化改了 job.duplex / 复核改了 duplex_mode → 整行重画一次，
                    # 保证「份数/单双面/费用」同一次事件里都对齐（只改几格会留下
                    # "表格写着双面、实际按单面打"的假象）。
                    self._fill_table_row(target_row, jobs[target_row])
            self._recalc_row_cost(target_row)
            self._update_total_cost()
            # 转换完成 = 这一行的「页数/方向/末尾空白页」事实变了 → 编辑面板跟着重画一次。
            # （旧写法只处理「单页归一化」这一种情况，于是 Word 转完面板还停在未转换的样子。）
            self._refresh_edit_panel_after_convert(target_row)
        return True

    def _on_convert_finished(self, row: int, file_path: str, cached_pdf: str, page_count: int,
                             orientation: str, tab_key: str = ""):
        """后台 PDF 转换完成 → 按 file_path 匹配行并更新标签页数据、表格。

        多文件订单并发转换时行号可能错位，统一按 file_path 找行：
        row 处恰好匹配直接回写，否则扫描全部 job；找不到（文件已被删除）→ 丢弃结果并留日志。
        tab_key（2026-12）：目标标签页（无障碍后台创建时定位；空 = 当前前台标签页）。"""
        tab_key = tab_key or self._current_tab
        # 取消 ≠ 失败（2026-11）：清空标签页/退出时会一次性取消几十个 worker，它们都用
        # CONVERT_CANCELLED 报告。这种结果既不该留「转换失败」日志，也不该触发重试 ——
        # 行通常已经不在了，安静收场即可。
        if page_count == CONVERT_CANCELLED:
            return
        # 按 file_path 匹配行
        jobs = self._tab_jobs(tab_key)
        target_row = None
        if row < len(jobs) and jobs[row].file_path == file_path:
            target_row = row
        else:
            for i, j in enumerate(jobs):
                if j.file_path == file_path:
                    target_row = i
                    break
        if target_row is None:
            # 文件已被删除（或结果落到了别的标签页）→ 丢弃这次结果。
            # 2026-11：以前这里是**完全静默**的，还会把刚转好的 PDF 删掉 —— 现场"页数一直
            # 不更新"就查无实据。现在留一条日志；只有临时文件才删，pdf_cache 里的产物留着
            # （下次加同一个文件还能命中，删了等于白转一次）。
            self._log(f"⚠ 转换结果无对应行，已忽略：{os.path.basename(file_path or '')}"
                      f"（标签页 {tab_key}）")
            if cached_pdf and os.path.isfile(cached_pdf):
                _in_cache = False
                try:
                    import paths as _paths_c
                    _in_cache = os.path.dirname(os.path.abspath(cached_pdf)).lower() == \
                        os.path.abspath(_paths_c.pdf_cache_dir()).lower()
                except Exception:
                    _in_cache = False
                if not _in_cache:
                    try:
                        os.remove(cached_pdf)
                    except OSError:
                        pass
            return
        if not cached_pdf:
            if (not tab_key or tab_key == self._current_tab) and target_row < self._table.rowCount():
                self._table.item(target_row, self.COL_PAGES).setText("?")
            # 2026-11：失败以前只体现成界面上一个 "?"，日志里一个字都没有。
            # 现在留痕 + 一次自动重试（多数失败是并发抢 Word 进程导致的瞬时失败）。
            self._log(f"⚠ 转换失败，页数未知：{os.path.basename(file_path or '')}"
                      f"（稍后自动重试一次）")
            self._schedule_convert_retry(file_path, tab_key)
            return

        jobs = self._tab_jobs(tab_key)
        old_pdf = jobs[target_row].cached_pdf
        if old_pdf and os.path.isfile(old_pdf) and old_pdf != cached_pdf:
            try:
                os.remove(old_pdf)
            except OSError:
                pass
        _old_page_count = int(jobs[target_row].page_count or 0)
        # 转换**前**的方向：`.doc` 落地时是 ""（完全未知），`.docx` 只有 XML 粗判 ——
        # 复核翻转轴时要靠它还原"当时自动推导出来的是什么值"。
        _old_orientation = str(jobs[target_row].orientation or "").strip().lower()
        jobs[target_row].cached_pdf = cached_pdf
        jobs[target_row].page_count = page_count
        jobs[target_row].orientation = orientation
        # 末尾空白页检测：只在**真实 PDF 到手**之后才谈得上（.doc/.docx 的页是转换出来的）。
        # 这里只标；排除动作有三个入口：本地默认开关（下面的 _auto_exclude_blank_tail）、
        # 云端顾客的要求（紧接着的 _apply_cloud_file_options）、操作员勾选。
        jobs[target_row].blank_tail = self._detect_blank_tail(cached_pdf)
        # 到这里「页数 / 方向 / 空白尾页」三件事已经是事实了 —— 剩下的收尾（顾客每文件
        # 选项、本地默认排空白页、单页归一化、翻转轴复核、表格与右侧面板刷新）与缓存命中
        # 走**同一份** `_settle_pdf_ready`，别再在这两个入口各写一套（2026-12-05 修的就是
        # 那样漏刷「单/双面」的 bug）。
        if not self._settle_pdf_ready(tab_key, target_row, page_count=page_count,
                                      orientation=orientation,
                                      old_page_count=_old_page_count,
                                      old_orientation=_old_orientation):
            return

        # 转换完成后存入 MD5 缓存（供后续同文件复用，避免重复转换）
        if cached_pdf and os.path.isfile(cached_pdf) and target_row < len(jobs):
            job = jobs[target_row]
            # 如果没有 source_md5，从源文件计算
            if not job.source_md5 and job.file_path and os.path.isfile(job.file_path):
                try:
                    job.source_md5 = self._cloud_client._compute_md5_file(job.file_path) if self._cloud_client else ""
                except Exception:
                    pass
            # 存入 MD5 缓存索引（docx 按转换引擎分开缓存，避免 WPS 文档被 Word 渲染的错误 PDF 被复用）
            if job.source_md5:
                _job_ext = os.path.splitext(job.file_path)[1].lower()
                if _job_ext in (".xls", ".xlsx", ".et"):
                    # 表格：产物已经由 ConvertWorker 直接落在「引擎身份」命名的缓存路径上
                    # （…_x{excel|wps|lo}.pdf），这里**只补索引条目**，不再搬家改名。
                    # 必须写索引：retention.sweep_pdf_cache 会把「磁盘上有、索引里没有」的
                    # PDF 当孤儿删掉，那样每单都要重跑一次 Excel（约 2 秒/单）。
                    try:
                        import paths as _paths
                        import xlsx_printer as _xp
                        _cdir = _paths.pdf_cache_dir()
                        _key = os.path.splitext(os.path.basename(cached_pdf))[0]
                        _tag = _key.rsplit("_x", 1)[-1] if "_x" in _key else ""
                        _xp.upsert_cache_index(_cdir, _key, {
                            "original_name": job.display_name or os.path.basename(job.file_path),
                            "source_ext": _job_ext,
                            "page_count": page_count,
                            "engine": _tag,
                            "created_at": datetime.now().strftime("%Y-%m-%d %H:%M:%S"),
                        })
                    except Exception as e:
                        self._log(f"  → 表格缓存索引写入失败: {e}")
                elif self._cloud_client:
                    # 写侧判定必须与读侧同一口径（原先只看 engine：图片/PDF/TXT 的 job.engine
                    # 默认就是 "word" ⇒ 写成 _eword 后缀，而读侧只按 .docx 加后缀 ⇒ 永不命中）
                    _cache_engine = cache_engine_for(job.file_path, getattr(job, 'engine', ''),
                                                     self._effective_md_engine(job))
                    try:
                        self._cloud_client._save_pdf_to_cache(
                            job.source_md5, cached_pdf,
                            job.display_name or os.path.basename(job.file_path),
                            os.path.splitext(job.file_path)[1].lower(),
                            page_count,
                            getattr(job, 'image_orientation', 'auto'),
                            _cache_engine,
                        )
                    except Exception as e:
                        self._log(f"  → MD5 缓存保存失败: {e}")
                else:
                    # 离线：直接更新 pdf_cache/index.json
                    try:
                        import json as _json
                        import paths as _paths
                        cache_dir = _paths.pdf_cache_dir()
                        idx_path = os.path.join(cache_dir, "index.json")
                        idx = {}
                        if os.path.exists(idx_path):
                            with open(idx_path, "r", encoding="utf-8") as _f:
                                idx = _json.load(_f)
                        idx[pdf_cache_key(job.source_md5, getattr(job, 'image_orientation', 'auto'), _cache_engine)] = {
                            "original_name": job.display_name or os.path.basename(job.file_path),
                            "source_ext": os.path.splitext(job.file_path)[1].lower(),
                            "page_count": page_count,
                            "engine": _cache_engine,
                            "created_at": datetime.now().strftime("%Y-%m-%d %H:%M:%S"),
                        }
                        with open(idx_path, "w", encoding="utf-8") as _f:
                            _json.dump(idx, _f, ensure_ascii=False, indent=2)
                    except Exception as e:
                        self._log(f"  → 离线缓存保存失败: {e}")
                # 🛑 2026-11-02 现场事故（HN20261102-0005 打了三份、0006/0007 一页未打）：
                # 这里原来无条件调 `_set_current_jobs(jobs)`，而 `jobs` 是**目标标签页**
                # （tab_key）的列表对象 —— 后台标签页转换完成会把前台标签页的 jobs 整表
                # 替换成这份对象，两页从此共享同一个 list。随后在前台页点「开始打印」，
                # 打出来的是**另一个订单**的文件：08:18:35/38 两次 tab3 转换把 #956 的两个
                # 文件分别灌进 tab6/tab7 ⇒ #956 打了 3 份，#1943/#1944 从未打印。
                # 保存 source_md5 只需要把配置落盘，不需要（也绝不能）动当前页的 jobs。
                if not tab_key or tab_key == self._current_tab:
                    self._set_current_jobs(jobs)  # 保存 source_md5 到配置
                else:
                    self._save_config()

        # 转换完成后立刻保存副本到桌面
        if self._config.keep_temp_pdf and cached_pdf and os.path.isfile(cached_pdf):
            file_path = jobs[target_row].file_path if target_row < len(jobs) else ""
            original_base = os.path.splitext(os.path.basename(file_path))[0] if file_path else "document"
            desktop = os.path.join(os.path.expanduser("~"), "Desktop")
            dest_name = f"[转换]{original_base}.pdf"
            dest_path = os.path.join(desktop, dest_name)
            try:
                shutil.copy2(cached_pdf, dest_path)
                self._log(f"  → 转换副本已保存到桌面: {dest_name}")
            except OSError as e:
                self._log(f"  → 保存转换副本到桌面失败: {e}")

    def _cloud_new_tab_should_focus(self) -> bool:
        """云端新订单落地建标签页时，是否要把前台切到那个标签页（2026-10 用户要求）。

        判据只有两条 —— **当前标签页为空** 或 **已锁定（frozen）**：
          · 空标签页：没有任何正在准备的任务，切过去零打扰；
          · 已锁定：订单已开始打印、标签页已固定不可编辑，前台停在那里也没事可做
            （现场：打完一单标签页锁着，无障碍订单在后台悄悄建了标签页，操作员看不到）。
        当前标签页有未打印任务且未锁定时 **不切**（保持原行为：不抢正在编辑的前台）。
        """
        tab = self._config.tabs.get(self._current_tab)
        if tab is None:
            return True                     # 标签页已被删除/找不到 → 没有需要保护的前台
        if getattr(tab, "frozen", False):
            return True
        return len(getattr(tab, "jobs", None) or []) == 0

    def _focus_cloud_tab(self, key: str) -> None:
        """把前台切到云端订单标签页（与 `_switch_tab` 同口径）。

        切之前先结算旧标签页的「撤回清空」窗口（`_cancel_undo_if_active`）：撤回备份与
        5 秒定时器都按 `_current_tab` 索引，若切页时不清，备份会留在旧 key 上、
        定时器到期也弹不回来（被清空的云端任务永远不向后端放弃）。
        """
        if not key or key == self._current_tab:
            return
        self._cancel_undo_if_active()
        self._current_tab = key
        self._config.active_tab = key

    def _add_cloud_tasks_to_new_tab(self, tasks: list, switch_tab: bool = True) -> str | None:
        """将同一订单的多个云端任务添加到同一个新标签页，全部加入后再刷新显示。
        switch_tab=False（无障碍/预约自动打印）：默认在后台创建/追加、不切换当前标签页；
        但当前标签页为空或已锁定（`_cloud_new_tab_should_focus`）时仍会切过去。
        返回目标标签页 key（供后台打印定位 jobs；tasks 为空返回 None）。"""
        if not tasks:
            return None
        # 后台落地（switch_tab=False）也切前台的条件：当前标签页为空 / 已锁定。
        # 在这里统一决定，同一订单的多个文件走同一口径（不会中途换前台）。
        if not switch_tab and self._cloud_new_tab_should_focus():
            switch_tab = True
        target_key = None
        for task in tasks:
            target_key = self._add_cloud_task_to_new_tab(task, is_first=(task == tasks[0]),
                                                         switch_tab=switch_tab)
        # 全部任务加入后再刷新表格/显示（而非只对第一个刷新）→ 确保所有文件可见
        self._save_config()
        self._rebuild_table()
        self._refresh_tab_display()
        self._sync_edit_enabled(False)
        return target_key

    def _find_tab_for_order(self, order_id) -> str | None:
        """查找已包含指定云端订单任务的标签页 key；无则返回 None。
        用于多文件订单：即使文件下载完成时间分散（超过防抖窗口），也追加到同一标签页。"""
        if not order_id:
            return None
        for key, tab in self._config.tabs.items():
            if any(getattr(j, 'order_id', 0) == order_id for j in tab.jobs):
                return key
        return None

    def _add_cloud_task_to_new_tab(self, task: CloudTask, is_first: bool = True,
                                   switch_tab: bool = True) -> str:
        """将云端任务添加到标签页并（默认）切换过去。同一订单已有标签页 → 追加到该标签页。
        switch_tab=False（无障碍/预约自动打印）：默认后台创建/追加、不切换当前标签页，
        除非当前标签页为空或已锁定（见 `_cloud_new_tab_should_focus`）。
        返回目标标签页 key。"""
        # 同一订单已有标签页 → 追加到它，而不是新建（防下载完成时间分散导致拆成多个标签页）
        existing_key = self._find_tab_for_order(task.order_id)
        if existing_key is not None:
            if switch_tab:
                self._focus_cloud_tab(existing_key)
            is_first = False
        if is_first:
            tab_keys = self._sorted_tab_keys(self._config.tabs)
            last_num = self._safe_int_key(tab_keys[-1]) if tab_keys else 0
            new_key = str(last_num + 1)
            # 用前端订单的附加服务覆盖默认值
            tab_settings = TabSettings()
            tab_settings.delivery_enabled = task.delivery_enabled
            tab_settings.delivery_location = task.delivery_location
            tab_settings.urgency = task.urgency
            tab_settings.cover_page = task.cover_page
            tab_settings.cover_page_price = task.cover_page_price
            # v4.6：云端订单备注 → 标签页级备注（编辑面板显示，可修改后覆盖上报）
            tab_settings.remark = getattr(task, 'remark', '') or ''
            # ── 订单创建时间（#7）：云端订单的创建时间**以后端下发为准** ──
            # 顾客在小程序下单那一刻才是真实的下单时间；本地收到任务可能晚几分钟（重连、
            # 下载排队），用"收到任务的时刻"会让结算页的等待时长凭空变短。
            # 后端没给（旧版本）才留空，等第一次要号/开打时补写。
            _cloud_created = str(getattr(task, 'created_at', '') or '').strip()
            if _cloud_created:
                tab_settings.created_at = _cloud_created
            # v24.1：云端订单若由管理员在前端标记"管理员自行打印"→ 预勾选并沿用归属人；
            # 否则为顾客订单（不是管理员自行打印），归属人默认当前机位管理员。
            # v5.24：顾客订单标签页归属 = 下单用户绑定的成员名（bound_owner_name，后端反查
            # 收支清算成员绑定），不再回退到「第一个成员」；管理员自打订单沿用 task.owner_name。
            # v5.25：未绑定成员的普通用户订单 → 归属固定显示「普通用户」（非真实成员）。
            tab_settings.is_admin_print = bool(getattr(task, 'is_admin_print', False))
            task_owner = (getattr(task, 'bound_owner_name', '')
                          or getattr(task, 'owner_name', '') or '').strip()
            if task_owner:
                tab_settings.owner_name = task_owner
            elif not tab_settings.is_admin_print:
                tab_settings.owner_name = FALLBACK_OWNER_NAME
            self._config.tabs[new_key] = tab_settings
            if switch_tab:
                self._focus_cloud_tab(new_key)
        else:
            # 追加到已存在的订单标签页（switch_tab=False 时 _current_tab 未切换，须显式用 existing_key）
            new_key = existing_key if existing_key is not None else self._current_tab

        # 追加到老标签页时补一次后端下发的创建时间（该字段是 2026-11 新增的，
        # 之前建的标签页 created_at 为空；订单创建时间仍只写一次，已有值不动）
        _ctab = self._config.tabs.get(new_key)
        if _ctab is not None and not getattr(_ctab, "created_at", ""):
            _cloud_created2 = str(getattr(task, 'created_at', '') or '').strip()
            if _cloud_created2:
                _ctab.created_at = _cloud_created2

        # 🔴-A2（2026-11-10 体检）：同一个 task 只能在一页里占一行。
        # 现场成因：预约单状态机（`_scheduled_state.json`）与配置文件（tabs + jobs）是两处
        # 各自落盘的，重启后两边都会恢复；`_load_scheduled_state()` 恢复出的 `tab_key` 是空的
        # ⇒ 到点走「建标签页」路径 → `_find_tab_for_order()` 命中**已经有一行的**旧页 →
        # 无条件 append ⇒ 同一文件两行、打印两遍、按两份收钱。这里按 task_id 认人。
        if task.task_id:
            _tkey = new_key
            for _j in (self._config.tabs[_tkey].jobs or []):
                if int(getattr(_j, "task_id", 0) or 0) == int(task.task_id):
                    self._log(
                        f"☁ 云端任务 #{task.task_id} 已在标签页 {_tkey}（重复下发/重启重放），"
                        f"不重复添加")
                    if switch_tab:
                        self._focus_cloud_tab(_tkey)
                    return _tkey

        ext = os.path.splitext(task.local_path)[1].lower() if task.local_path else ""
        image_exts = {".jpg", ".jpeg", ".png", ".bmp", ".gif", ".webp"}
        # 仅使用任务自带的 source_md5（后端 MD5 索引提供），不再主线程计算大文件 MD5（防 UI 冻结）；
        # 缺失时由 _start_convert_worker 在转换流程中计算
        source_md5 = getattr(task, 'source_md5', '') or ''

        page_count = 0; orientation = ""; cached_pdf = ""; blank_tail = 0
        need_convert = False

        # 0. 先确定 docx 转换引擎（缓存 key 需按引擎隔离，必须在查缓存之前计算；
        #    WPS 编辑的文档必须用 WPS 引擎渲染，避免 WPS 特殊布局被 Word 渲染出错）
        engine = "word"
        cache_engine = ""
        # Markdown：任务自带 md_engine（云端订单按文件选择）优先，空串跟随本机全局默认
        _task_md_engine = (normalize_md_engine(getattr(task, "md_engine", ""), allow_empty=True)
                           or self._effective_md_engine())
        if ext in (".doc", ".docx", ".wps", ".rtf") and task.local_path:
            from converter import _read_office_last_editor, get_available_engines
            available = get_available_engines()
            # .doc 也按作者程序选引擎（WPS 生成的页脚文本框页码，Word 会丢数字）
            editor = _read_office_last_editor(task.local_path)
            preferred = "wps" if editor == "wps" else "word"
            for eng in ([preferred] + [e for e in ["word","wps","libreoffice"] if e != preferred]):
                if available.get(eng, False): engine = eng; break
        # 引擎后缀判定统一走 cache_engine_for（.doc/.docx + word/wps、.md + md_engine 才有后缀）
        if ext in (".doc", ".docx", ".wps", ".rtf") or ext in (".md", ".markdown", ".mdown", ".mkd"):
            cache_engine = cache_engine_for(task.file_name, engine, _task_md_engine)

        # 1. 检查 PDF 缓存（MD5 索引；图片按方向、Word 文档按转换引擎分开缓存）
        #
        # ⚠ 2026-10-28 修的真实缺陷（现场 HN20261028-0002 撞上）：放行 COM 的文件**不能**采纳
        #   一份"引擎身份不明"的缓存 —— 页数分析路径恒用 LibreOffice 转换，历史上会把
        #   `.doc` 的产物写进打印缓存（当时 `.doc` 的 `cache_engine_for()` 恒返回 ""，
        #   不带引擎后缀），于是打印侧算出的 key 与它完全相同 ⇒ 永远命中那份 LO PDF ⇒
        #   管理员例外对 `.doc` 结构性失效（勾了自打也不会走 Word/WPS）。2026-11-25 起
        #   `.doc` 也按引擎隔离（`cache_engine_for` 返回 `_eword`/`_ewps`），这个洞被结构性地
        #   堵上：下面那个闸门只剩"算不出引擎身份"的窄情形才触发。
        _com_allowed = cloud_word_com_allowed(getattr(task, 'uploader_is_admin', False))
        _cache_identity_known = bool(cache_engine)
        _skip_cache_for_com = (_com_allowed and ext in (".doc", ".docx")
                               and not _cache_identity_known)
        if source_md5 and self._cloud_client and not _skip_cache_for_com:
            cached_pdf, cached_meta = self._cloud_client._get_cached_pdf(
                source_md5, getattr(task, 'image_orientation', 'auto'), cache_engine)
            if cached_pdf and cached_meta:
                # 2026-11-24 P0-1：索引里的 0 是「下载时还没数页」的占位，不是真页数。
                # 原来见 0 就跳过 get_pdf_info、直接记「→ 0 页」，那 0 又进了报价。
                # 现在 <=0 一律回 PDF 本身数（同一把 get_pdf_info，不另立口径）。
                from cloud_client import resolve_cached_page_count as _rcpc
                page_count = _rcpc(cached_meta, cached_pdf)
                orientation = ""  # 缓存里可能没有 orientation，从 PDF 读取
                if page_count > 0:
                    from pdf_printer import get_pdf_info as _gpi
                    _info = _gpi(cached_pdf)
                    orientation = _info.get("orientation", "")
                    blank_tail = self._detect_blank_tail(cached_pdf)
                if int(page_count or 0) <= 0:
                    logger.warning(
                        "云端缓存命中但页数为 0，将按 0 页计费上报: %s (MD5=%s)",
                        task.file_name, source_md5[:8])
                self._log(f"📦 缓存命中: {task.file_name} → {page_count} 页 (MD5={source_md5[:8]}...)"
                          + (f", 引擎={cache_engine}" if cache_engine else ""))
        if _skip_cache_for_com:
            self._log(f"  → 管理员上传：跳过无引擎身份的既有 PDF 缓存，按 {engine} 重新转换"
                      f"（避免复用分析路径留下的 LibreOffice 产物）")
            cached_pdf = ""

        # 2. 未命中缓存 → 从本地文件获取信息
        if page_count <= 0 and task.local_path and os.path.isfile(task.local_path):
            if ext == ".pdf":
                info = get_pdf_info(task.local_path); page_count = info["page_count"]; orientation = info["orientation"]
                blank_tail = self._detect_blank_tail(task.local_path)
            elif ext in image_exts:
                # 显式方向（云端任务自带）优先：横图选"竖向"时 PDF 是竖版，列表也得显示竖版
                info = get_image_info(task.local_path,
                                      str(getattr(task, "image_orientation", "") or "auto"))
                page_count = info["page_count"]; orientation = info["orientation"]
            elif ext == ".docx":
                orientation = get_docx_orientation(task.local_path)

        is_image = ext in image_exts
        # 短边/长边只按**方向**推导（未知方向=长边）；转换完成后由 _on_convert_finished 复核
        duplex_mode = self._duplex_mode_for_orientation(orientation)

        # ── 云端下发的两个每文件选项（2026-11-02 用户需求）────────────────────────
        # 「排除末尾空白页」：顾客在小程序/APP 勾了 ⇒ 这里真排除（空白页判定只有本机有
        # PyMuPDF，后端没有），排除后**立刻回报** page_range_truncated，后端据此重算价格
        # （排除掉的空白页不收钱）。
        # 「封面单独打印」：所列页一页一张纸；填错 / 超页数 / 不在范围内 ⇒ **打回**，
        # 不能静默按整份双面打出去。
        # ⚠ 2026-11-09：Word 文件落地时**还没有 PDF**（page_count/blank_tail 都是 0），
        #   这两个动作当场做不了 ⇒ 请求记在 job 上（blank_tail_exclude / simplex_request），
        #   转换完成时由 `_apply_cloud_file_options` 再落地一次。页数已知（PDF/缓存命中）
        #   就在下面当场落地，路径与话术完全不变。
        simplex_raw = (getattr(task, "simplex_pages", "") or "").strip()
        job = PrintJob(
            file_path=task.local_path or "",
            copies=task.copies if task.copies > 0 else 1,
            duplex="off" if is_image else (task.duplex or "on"),
            duplex_mode=duplex_mode,
            page_range=task.page_range or "",
            page_count=page_count,
            orientation=orientation,
            image_orientation=getattr(task, 'image_orientation', 'auto'),
            engine=engine,
            md_engine=normalize_md_engine(getattr(task, "md_engine", ""), allow_empty=True),
            task_id=task.task_id,
            order_id=task.order_id or 0,
            from_cloud=True,
            # 云端文件 ID：收尾时把「实际打印的 PDF」渲出的缩略图回传到这个文件上
            file_id=str(getattr(task, "file_id", "") or ""),
            source_md5=source_md5,
            blank_tail=blank_tail,
            blank_undo_range=None,
            simplex_enabled=False,
            simplex_pages="",
            # 顾客要求（待落地）：图片两项都无意义，与下面 is_image 判定同一口径
            blank_tail_exclude=bool(getattr(task, "blank_tail_exclude", False)) and not is_image,
            simplex_request="" if is_image else simplex_raw,
            display_name=task.file_name,  # 使用后端返回的原始文件名
            order_number=task.order_number,  # 云端订单号
            remark=getattr(task, 'remark', '') or '',  # 云端订单备注
            cached_pdf=cached_pdf,        # 使用缓存的 PDF（如有）
            # 2026-10-26 隐式规则：只有「管理员自打 + 管理员上传」才可能拿到 Word/WPS COM
            # 放行位；顾客订单/顾客上传的内容一律强制 LibreOffice。
            admin_self_print=bool(getattr(task, 'is_admin_print', False)),
            uploader_is_admin=bool(getattr(task, 'uploader_is_admin', False)),
        )
        if not is_image:
            # 页数已知时当场落地（空白页先排，封面页的"是否在范围内"要按新范围判）
            self._cloud_exclude_blank_tail(job, page_count)
            _sx_issue = self._cloud_apply_simplex(job)
            if _sx_issue:
                # 老口径：坏配置不建行（标签页里一行都不落），直接打回
                self._cloud_reject_task(task.task_id, task.order_number, _sx_issue)
                return new_key
        self._config.tabs[new_key].jobs.append(job)
        # 首次添加时间（2026-11 用户口径）：云端订单的文件落地到这一页 = 这一页第一次有文件。
        # 只在"刚 append 进去的是第一条"时写，同一订单后续文件不会改写它。
        if len(self._config.tabs[new_key].jobs) == 1:
            self._mark_tab_first_added(new_key)

        # Word 文件：缓存未命中时才启动转换（传真实行号，job 已 append；
        # 回调改为按 file_path 匹配，行号仅作快速路径提示；tab_key 定位目标标签页）
        # from_cloud=True（S1-04）：云端任务的文件默认强制 LibreOffice，不碰 COM。
        # allow_cloud_com（2026-10-28 口径）：只看**上传者是不是管理员**。
        if ext in (".doc", ".docx", ".wps", ".rtf") and task.local_path and not cached_pdf:
            row = len(self._config.tabs[new_key].jobs) - 1
            self._start_convert_worker(
                row, task.local_path, engine, tab_key=new_key, from_cloud=True,
                allow_cloud_com=cloud_word_com_allowed(
                    getattr(task, 'uploader_is_admin', False)))
        # Markdown：缓存未命中（分析还没渲染过）→ 同样起转换补页数（引擎按任务 md_engine）
        if ext in (".md", ".markdown", ".mdown", ".mkd") and task.local_path and not cached_pdf:
            row = len(self._config.tabs[new_key].jobs) - 1
            self._start_convert_worker(
                row, task.local_path, engine, tab_key=new_key, from_cloud=True,
                allow_cloud_com=cloud_word_com_allowed(
                    getattr(task, 'uploader_is_admin', False)))

        self._log(f"☁ 云端任务 #{task.task_id} 已添加到标签页 {new_key}")
        if self._cloud_client:
            self._cloud_client.accept_task(task.task_id)
        return new_key

    # ──────── 清空 / 撤回 / 移除 / 打印 ────────

    def _on_clear_list(self):
        """清空当前标签页 / 撤回清空（按钮双功能）。"""
        # 如果已经在撤回模式，则执行撤回
        if self._clear_undo_timer.isActive():
            self._on_undo_clear()
            return

        if self._is_current_tab_frozen():
            self._log("🔒 该标签页已固定，不可清空")
            return

        jobs = self._get_current_jobs()
        if not jobs:
            return
        self._cancel_all_convert_workers()
        # 不立即通知后端放弃：等撤回窗口(5s)过期或确认后才放弃，
        # 避免用户在 5 秒内点"撤回"后订单已被后端标记为放弃
        self._cleared_jobs_backup[self._current_tab] = list(jobs)
        # 订单时间也一起暂存：撤回时还原，不撤回就随这单一起作废（下一单新时间）
        _tab_cleared = self._config.tabs.get(self._current_tab)
        self._cleared_times_backup[self._current_tab] = (
            str(getattr(_tab_cleared, "created_at", "") or ""),
            str(getattr(_tab_cleared, "started_at", "") or ""),
            str(getattr(_tab_cleared, "first_added_at", "") or ""))
        self._reset_tab_order_times(self._current_tab)
        self._set_current_jobs([])
        # 清空 = 整页状态重置：之前的加/删历史对不上现在的列表了，一并丢掉
        self._forget_edit_history(self._current_tab)
        # 预约单指向该标签页 → 联动清理状态机（防到点打印空标签页/假打印）
        self._cleanup_scheduled_orders_for_tab(self._current_tab, reason="标签页已清空")
        self._rebuild_table()
        self._update_total_cost()
        self._refresh_tab_display()
        self._sync_edit_enabled(False)
        self._btn_clear.setText("↩ 撤回清空")
        self._btn_clear.setObjectName("btnUndo")
        self._btn_clear.style().unpolish(self._btn_clear)
        self._btn_clear.style().polish(self._btn_clear)
        self._clear_undo_timer.start(5000)
        self._log(f"已清空标签页 {self._current_tab}（5秒内可撤回）")

    def _on_undo_clear(self):
        """撤回清空操作（按钮点击）。"""
        # 先取备份，再取消定时器（cancel 也会 pop，所以先取；时间戳同理）
        backup = self._cleared_jobs_backup.pop(self._current_tab, None)
        _times = self._cleared_times_backup.pop(self._current_tab, None)
        self._cancel_undo_if_active()
        if backup:
            self._set_current_jobs(backup)
            # 时间随任务一起还原：撤回 = 这单没被清掉，首次添加/创建/发起时间仍然是原来那一刻
            if _times:
                _tab_undo = self._config.tabs.get(self._current_tab)
                if _tab_undo is not None:
                    _tab_undo.created_at, _tab_undo.started_at = _times[0], _times[1]
                    if len(_times) > 2:      # 2026-11 新增「首次添加」，旧备份只有两个值
                        _tab_undo.first_added_at = _times[2]
            self._rebuild_table()
            self._update_total_cost()
            self._refresh_tab_display()
            self._log(f"已撤回标签页 {self._current_tab} 的清空操作")
        else:
            self._log("没有可撤回的清空操作")

    def _on_remove_selected(self):
        """移除表格中选中的行。"""
        if self._is_current_tab_frozen():
            self._log("🔒 该标签页已固定，不可移除文件")
            return
        rows = sorted(set(idx.row() for idx in self._table.selectedIndexes()), reverse=True)
        if not rows:
            return
        jobs = self._get_current_jobs()
        # 可撤销（Ctrl+Z）：先留一份「删了谁、原来在第几行」的账，删除成功后再入栈
        _removed_items = [(int(row), jobs[row]) for row in sorted(rows)
                          if 0 <= row < len(jobs)]
        _times_before = (str(getattr(self._config.tabs.get(self._current_tab), "created_at", "") or ""),
                         str(getattr(self._config.tabs.get(self._current_tab), "started_at", "") or ""),
                         str(getattr(self._config.tabs.get(self._current_tab), "first_added_at", "") or ""))
        # 通知后端放弃被移除的云端任务（已完成的跳过）
        for row in rows:
            if row < len(jobs):
                job = jobs[row]
                if getattr(job, 'sent', False):
                    continue
                self._abandon_cloud_job(job)
        # 取消被移除文件的转换 worker（防完成后回调写回已删除行/残留缓存）
        for row in rows:
            if row < len(jobs):
                self._cancel_convert_worker_for_path(jobs[row].file_path)
        for row in rows:
            if row < len(jobs):
                self._cancel_undo_if_active()
                del jobs[row]
        self._set_current_jobs(jobs)
        # 全删光了 ⇒ 这张订单结束（下次加文件是新单新时间；只剩部分文件时订单不变，时间保留）
        if not jobs:
            self._reset_tab_order_times()
        self._rebuild_table()
        self._update_total_cost()
        self._refresh_tab_display()
        self._sync_edit_enabled(False)
        # 可撤销（Ctrl+Z）：删了哪些、原来在第几行、当时的订单时间都记下（5 分钟内可还原）
        # 必须先入栈再清扫：清扫只删「没人引用」的暂存副本，历史里的任务要算引用，
        # 否则撤销回来的是一个指向已被删掉文件的空壳。
        if _removed_items:
            self._push_edit_history({
                "action": "remove", "tab": self._current_tab,
                "tab_obj": self._config.tabs.get(self._current_tab),
                "jobs": [job for _row, job in _removed_items],
                "rows": [row for row, _job in _removed_items],
                "times": _times_before,
            })
        # 被移除任务的暂存副本已无人引用 → 立即回收（仍被其他标签页/打印批次引用的会保留）
        self._sweep_staged_files("移除任务")

    def _on_start_print(self):
        """开始打印当前标签页的所有文件。"""
        if self._is_current_tab_frozen():
            _tab = self._config.tabs.get(self._current_tab)
            if not self._tab_manual_hold_startable(_tab):
                self._log("🔒 该标签页已固定，不能重复打印")
                return
            # ⏸ 预约单挂起等人工翻纸：锁着只是不许改单，人工开打必须放行
            # （2026-11-10 HN20261110-0005：日志让人点「开始打印」，程序自己拒绝）。
            self._log("▶ 预约单挂起后的人工开打：第 1 趟打完后会弹窗提示翻纸（第 2 趟）")
        jobs = self._get_current_jobs()
        if not jobs:
            self._log("当前标签页没有文件可以打印")
            return
        self._start_print_worker(list(jobs))

    def _refresh_config_jobs_from_table(self):
        """从表格同步任务列表到配置（已通过实时保存自动处理）。"""
        pass
