"""
printer_config.py — 配置管理模块
负责读取/写入 JSON 配置文件，管理打印机名称、双面模式、任务列表等。
含打印首页(Cover Page) PDF 生成功能。

⚠ 打印机档案（printer_profiles）的落盘守卫（2026-10 现场事故，别删）
────────────────────────────────────────────────────────────────────
现象：本机 %APPDATA%\\HN打印工具\\print_config.json 里 `"printer_profiles": {}` 是空的，
而 2026-10-12..10-16 12:42 手动双面一直可用（日志有「手动双面完成」
「已记入速度样本（第 14 条）」）⇒ 档案曾经存在，被某次配置**整体落盘**静默清空了。

根因（已由 git 历史 + 现场日志指纹证实）：`printer_profiles` 是 2026-10 才引入的字段 ——
`git show 48eb9b9:local_print_tool/printer_config.py`（v4.5.15）里该词出现 **0** 次；
v4.5.17 / v4.5.18 的同一次整体落盘也会把它（连 `duplex_stack_mode` 一起）抹掉，v4.5.18
还会把档案内部的 speed_samples / stack_capacity / stack_warn_after_sec 截掉
（实测：让各版本代码自己 load→save 往返，v4.5.19 起才完整保留）。**这些旧版客户端根本
不知道这个字段**，它的一次 `_save_config()` 就把 print_config.json 整体写成不带该键的版本。
时间线自洽：2026-10-16 12:41:54 还有「已记入速度样本（第 14 条）」（档案在），
12:55/13:09/13:39 三次退出落盘，16:48 自动更新到 v4.5.20，17:09 起日志变成
「未确认为『不支持自动双面、需人工翻纸』」⇒ 档案在 12:42–17:09 之间被旧版落盘带走。
（日志指纹把落盘者夹到 ≤v4.5.17：10-16 每次启动都打「☁ 云端直连…」，该行由 v4.5.17
引入 ⇒ 落盘进程 ≥v4.5.17；而它同时抹掉了 printer_profiles + duplex_stack_mode
⇒ ≤v4.5.17。具体二进制来源日志解释不了，故此处**不钉死某个版本号**。）

结论：printer_profiles 是**机器能力事实**（哪台队列支持自动双面、手动双面的页序参数），
不该跟会话设置同住一个键、被任何一次整体重写带走。守卫做法（本模块）：
  · 权威存储独立成同目录 `printer_profiles.json`
    （`{"version":1,"profiles":{<队列名>:<PrinterProfile.to_dict()>}}`，原子写）；
  · load：同键以独立文件为准（print_config.json 里的旧键只作兼容兜底），
    独立文件缺失/损坏但旧配置里有档案 → 一次性迁移写入（幂等）；
  · save：print_config.json 里仍**镜像**一份（旧版兼容 + 后端上报口径不变），
    同时把「**内存档案 ∪ 磁盘已有档案（内存同键优先）**」写进独立文件 ——
    内存为空**绝不等于**「删档案」，所以「旧版客户端保存不带该字段的配置」
    「CLI 校准写档案后 GUI 用过期内存再保存」都不会再清空能力事实。
  · 独立文件路径由**调用方传入的 config 路径**推导（同目录、固定文件名），
    刻意不调用 paths.printer_profiles_path()：那函数只给正式运行时用，
    测试传临时路径时档案必须落在临时目录内，绝不能漏进真实 %APPDATA%。
"""

from __future__ import annotations

import json
import logging
import os
import shutil
import tempfile
import time
import urllib.parse
from dataclasses import dataclass, field
from datetime import datetime
from typing import Any

# 页序唯一真相（CLAUDE.md 硬规矩 #2）：计费/张数也要按**同一套摊纸规则**算，
# 所以这里直接引它，不在本模块里另写一份配对/张数算式。
import manual_duplex

# 字体名「有没有可见字符」的判据只此一份（2026-12-03：`w:rFonts` 写成 "ˎ̥" 这种
# 纯组合附加符号的名字，读旧配置时不能让它进内存再渲染成空白条目）。
import font_check

# 打印缩放的词表与收敛规则只此一份（pdf_printer 不反向依赖本模块，无循环）。
# 配置里存"用户选了什么"，真正算像素在 pdf_printer.plan_page_raster。
from pdf_printer import (
    SCALE_FIT,
    SCALE_PERCENT_DEFAULT,
    describe_scale,
    normalize_scale,
)

logger = logging.getLogger(__name__)

# 最近一次「配置读坏了」的说明（🟡8，2026-11-10 体检）。
# 为什么需要：`load()` 读到坏 JSON 时会改名成 .corrupt-<ts>，然后（2026-12-02 起）
# 先用同目录 .bak 恢复、没有备份才退回默认值 —— 价格、打印机、纸张、双面档案都可能
# 变回默认。以前只写一条 logger.warning，界面上什么都没有：操作员看到的是
# 「今天价格不对」，而不是「配置被重置了」。
# GUI 启动后把这里的内容念给用户听，念完清空（避免每次重画都弹）。
CONFIG_LOAD_ERRORS: list[str] = []


# ---- 云端地址体检 + 配置备份（2026-12-02 现场）--------------------------------
# 现场：某台机器的 print_config.json 被外部截成 0 字节 → load() 退回出厂默认 →
# 默认 API 地址恰恰是模板占位值 https://your-server.com → 云端对着不存在的域名反复
# 重连、报「自签证书」SSL 错误，界面上却看不出"这是个假地址"。
# 两道闸门：① 保存云端设置时拒绝空地址/占位地址；② 每次落盘留一份 .bak，
# 文件被写坏时先回退到上一份可用配置，而不是整体退回出厂默认值（价格/打印机全变）。
PLACEHOLDER_CLOUD_HOST = "your-server.com"
CONFIG_BACKUP_SUFFIX = ".bak"
CONFIG_BACKUP_REFRESH_SECONDS = 600.0


def normalize_cloud_api_url(url: str) -> str:
    """规范云端 API 地址：去两端空白、补协议头、去尾部斜杠。"""
    raw = (url or "").strip()
    if not raw:
        return ""
    if "://" not in raw:
        raw = "https://" + raw
    return raw.rstrip("/")


def cloud_url_problem(api_url: str) -> str:
    """云端 API 地址体检：返回空串 = 可用；否则返回一句中文原因（直接给用户看）。"""
    raw = normalize_cloud_api_url(api_url)
    if not raw:
        return "API 地址为空：启用云端功能时必须填写后端地址（例如 https://hn-space.cn）。"
    if PLACEHOLDER_CLOUD_HOST in raw.lower():
        return ("API 地址还是模板里的占位值 your-server.com —— 这个域名不是你的服务器，"
                "填上去只会反复连不上（现场表现为 SSL 自签证书错误）。"
                "请改成实际部署的后端地址，例如 https://hn-space.cn。")
    try:
        parts = urllib.parse.urlsplit(raw)
    except ValueError as e:
        return f"API 地址解析失败：{e}"
    if parts.scheme not in ("http", "https"):
        return f"API 地址的协议 {parts.scheme}:// 不支持：请用 https:// 或 http://。"
    if not parts.netloc:
        return "API 地址缺少主机名（例如 https://hn-space.cn）。"
    return ""


def derive_ws_url(api_url: str) -> str:
    """由 API 地址推出 WebSocket 地址（https→wss / http→ws，只取协议 + 主机）。"""
    raw = normalize_cloud_api_url(api_url)
    if not raw or PLACEHOLDER_CLOUD_HOST in raw.lower():
        return ""
    try:
        parts = urllib.parse.urlsplit(raw)
    except ValueError:
        return ""
    if parts.scheme not in ("http", "https") or not parts.netloc:
        return ""
    scheme = "wss" if parts.scheme == "https" else "ws"
    return f"{scheme}://{parts.netloc}"


def normalize_cloud_ws_url(ws_url: str, api_url: str = "") -> str:
    """规范 WebSocket 地址：空值/占位值 ⇒ 由 API 地址推导；http(s):// ⇒ ws(s)://。"""
    raw = (ws_url or "").strip()
    if not raw or PLACEHOLDER_CLOUD_HOST in raw.lower():
        return derive_ws_url(api_url)
    low = raw.lower()
    if low.startswith("https://"):
        raw = "wss://" + raw[len("https://"):]
    elif low.startswith("http://"):
        raw = "ws://" + raw[len("http://"):]
    elif not (low.startswith("ws://") or low.startswith("wss://")):
        raw = "wss://" + raw
    return raw.rstrip("/")


def config_backup_path(path: str) -> str:
    """配置文件旁边的「上一份可用配置」路径。"""
    return path + CONFIG_BACKUP_SUFFIX


def _refresh_config_backup(path: str,
                           min_interval: float = CONFIG_BACKUP_REFRESH_SECONDS) -> str:
    """把刚写好的配置复制一份到 .bak（节流：默认 10 分钟内不重复复制）。

    GUI 每次改动都会 save()，不节流会把这块小文件反复写一遍；10 分钟足够新 ——
    覆盖的正是「运行中某次落盘之后被外部截断」这种事故。
    """
    bak = config_backup_path(path)
    try:
        if time.time() - os.path.getmtime(bak) < min_interval:
            return bak
    except OSError:
        pass
    fd, tmp = tempfile.mkstemp(dir=os.path.dirname(bak) or ".", suffix=".baktmp")
    os.close(fd)
    try:
        shutil.copyfile(path, tmp)
        os.replace(tmp, bak)
    except Exception:
        try:
            os.remove(tmp)
        except OSError:
            pass
        raise
    return bak


# ---- 订单归属默认占位名（仅遗留兼容） ----
# v4.2：归属名单不再预置占位姓名。成员名单一律来自收支统计的成员管理
# （云端模式=云端 finance_config 成员；本地模式=本地 print_data.json 成员），
# 无成员时归属下拉显示「(无成员)」并禁止创建订单。
# 以下常量仅用于旧配置/旧数据库回读时的兜底，不再作为任何默认值。
DEFAULT_OWNER_NAME = "张三"                       # 单个订单归属的遗留兜底名
DEFAULT_OWNER_NAMES = ["张三", "李四"]            # 旧版归属下拉初始占位成员
PLACEHOLDER_OWNER_NAMES = ("张三", "李四", "王五")  # 占位名集合：清洗旧数据时剔除
# v5.25：未绑定成员（未在收支统计中绑定）的普通用户云端订单，本地标签页归属固定显示此名。
# 它不是真实成员（不计入结算/成员账目），仅作为「未绑定顾客订单」的归属标记。
FALLBACK_OWNER_NAME = "普通用户"


@dataclass
class TabSettings:
    """单个标签页的独立设置（v7+：附加服务从全局移入标签页）。"""
    jobs: list = field(default_factory=list)          # list[PrintJob]
    delivery_enabled: bool = False
    delivery_location: str = ""
    cover_page: bool = False
    cover_page_price: float = 0.10
    urgency: str = "低"
    frozen: bool = False  # 打印后锁定，禁止任何编辑，仅允许删除标签页
    # 订单归属（v24）：本标签页订单属于谁 + 是否管理员自行打印（非顾客订单）
    owner_name: str = ""          # 空 = 尚未选择成员（成员名单为空时禁止创建订单）
    is_admin_print: bool = True
    # 2026-10：本标签页有"双面 + 本机不支持自动双面"的文件，**不能无人值守自动开打**
    # （无障碍/预约打印遇到它时挂起等人，标签页显示 ⏸）。人工开始打印后清除。
    manual_duplex_pending: bool = False
    # 订单备注（v4.6）：标签页（订单）级，不依赖选中任务；云端订单注入后端 remark
    remark: str = ""
    # 取号幂等键（2026-10-25）：本标签页第一次向云端要订单号时生成并持久化，之后每次重试
    # /api/next_order_number 都带同一个值。上次响应丢包（服务端已建占位单、客户端却按超时
    # 回落本地临时号）时，重连换号能拿回**同一个号**，不会在云端留下一个空的「已预留」订单。
    order_req_id: str = ""
    # ── 订单时间（2026-11 用户需求 #7）────────────────────────────────────────
    # created_at = **本标签页这张订单第一次生成订单号的时刻**（"%Y-%m-%d %H:%M:%S"）。
    #   一旦写入就**不可变**：复制合计/换号补报/云端补报都只能读它，不得用"当前时间"
    #   或 PrintJob.finished_at 覆盖 —— 否则同一张订单的"创建时间"会随着复制/补报而漂移，
    #   结算页的时间趋势与"下单→打印"耗时全部失真（2026-11-02 HN20261102-0011 的旧写法
    #   就用 finished_at 当 created_at，看起来像"刚下单就打完"）。
    #   云端接单的任务由后端下发时间（task.created_at），同样只写一次。
    # started_at = **第一次真正开始打印**的时刻（本地点开打 / 云端 start_printing 回报）。
    #   只记录第一次；重打/续打不覆盖（否则"打印发起"会一直跳到最后一趟）。
    created_at: str = ""
    started_at: str = ""
    # first_added_at = **本标签页第一次添加文件的时刻**（"%Y-%m-%d %H:%M:%S"，2026-11 用户改口径）。
    #   工具条上原来显示的是 created_at（「订单创建」），但它和「打印发起」几乎同时，
    #   对操作者没有信息量；改成「首次添加：…」后看的是这一列。
    #   ⚠ created_at 的语义**没有变**（仍是第一次生成订单号的时刻，云端账期锚点），
    #   只是不再显示在工具条上，仍按原样上报。
    #   只记录第一次；清空标签页（文件删光）时一并作废，下一单从零开始计时。
    first_added_at: str = ""

    def to_dict(self) -> dict:
        return {
            "jobs": [j.to_dict() for j in self.jobs],
            "delivery_enabled": self.delivery_enabled,
            "delivery_location": self.delivery_location,
            "cover_page": self.cover_page,
            "cover_page_price": self.cover_page_price,
            "urgency": self.urgency,
            "frozen": self.frozen,
            "owner_name": self.owner_name,
            "is_admin_print": self.is_admin_print,
            "manual_duplex_pending": self.manual_duplex_pending,
            "remark": self.remark,
            "order_req_id": self.order_req_id,
            "created_at": self.created_at,
            "started_at": self.started_at,
            "first_added_at": self.first_added_at,
        }

    @classmethod
    def from_dict(cls, data) -> "TabSettings":
        if isinstance(data, list):
            # 兼容旧格式：直接存 jobs 列表
            return cls(jobs=[PrintJob.from_dict(j) for j in data])
        jobs_data = data.get("jobs", [])
        return cls(
            jobs=[PrintJob.from_dict(j) for j in jobs_data],
            delivery_enabled=bool(data.get("delivery_enabled", False)),
            delivery_location=data.get("delivery_location", ""),
            cover_page=bool(data.get("cover_page", False)),
            cover_page_price=_num_or_default(data.get("cover_page_price"), 0.10, float),
            urgency=data.get("urgency", "低"),
            frozen=bool(data.get("frozen", False)),
            owner_name=(data.get("owner_name") or "").strip(),
            is_admin_print=_bool_or_default(data.get("is_admin_print"), True),
            manual_duplex_pending=_bool_or_default(data.get("manual_duplex_pending"), False),
            remark=str(data.get("remark", "") or ""),
            order_req_id=str(data.get("order_req_id", "") or ""),
            # 旧配置没有这两个键 ⇒ 空串（界面显示 "—"），不是"当前时间"：
            # 凭空补一个时间等于伪造历史，宁可显示未知。
            created_at=str(data.get("created_at", "") or ""),
            started_at=str(data.get("started_at", "") or ""),
            # 旧配置没有这个键 ⇒ 空串（界面显示 "—"）：不知道第一次添加是什么时候，
            # 就不假装知道（这和上面两个时间戳同一口径）。
            first_added_at=str(data.get("first_added_at", "") or ""),
        )

    def calc_extra_total(self, base_total: float, config: "PrinterConfig") -> float:
        """计算附加服务总额（派送费+加急费+首页费）。"""
        extra = 0.0
        if self.delivery_enabled and self.delivery_location:
            pct = config.delivery_percentages.get(self.delivery_location, 0.0)
            extra += base_total * (pct / 100.0)
        urgency_price = config.urgency_prices.get(self.urgency, 0.0)
        if urgency_price > 0:
            extra += urgency_price
        if self.cover_page:
            extra += self.cover_page_price
        return extra


@dataclass
class PrintJob:
    """单个打印任务"""
    file_path: str = ""
    copies: int = 1
    duplex: str = "on"       # 'on' | 'off'
    page_range: str = ""     # 页码范围字符串，如 "1-5" 或 "1,3,5-7"
    page_count: int = 0      # 总页数，0 表示未知（非 PDF 文件）
    orientation: str = ""    # "portrait" | "landscape" | "mixed" | ""
    engine: str = "word"     # "word" | "wps" | "libreoffice"
    # Markdown 转换引擎（2026-12 Phase 1）："" = 跟随全局默认 task_options["md_engine"]；
    # 非空值取 TASK_OPTION_MD_ENGINES（auto/wkhtmltopdf/browser/pandoc）。
    # 云端任务按订单文件各自携带的引擎落地；本地任务默认 ""（行为与改动前一致）。
    md_engine: str = ""
    duplex_mode: str = ""    # "long-edge" | "short-edge" | "" (空=按方向自动)
    cached_pdf: str = ""     # 引擎转换后的 PDF 缓存路径
    dpi: int = 0             # 渲染 DPI，0=跟随全局默认
    image_orientation: str = "auto"   # 图片打印方向: 'auto' | 'landscape' | 'portrait'
    task_id: int = 0         # 云端任务子任务 ID (order_files.id)，0=本地任务
    order_id: int = 0        # 云端父订单 ID (orders.id)，0=本地任务
    # 内容来源标记（安全字段，**不可洗白**）：True = 文件内容来自云端（顾客/管理员上传）。
    # 与 task_id/order_id 解耦：复制到新标签页会清零订单号，但必须原样带走本字段。
    # 旧配置没有该字段时由 `job_is_from_cloud()` 用 task_id>0 兼容推断。
    from_cloud: bool = False
    # 云端文件 ID（files.id）。打印收尾时要把「本地实际打印的 PDF」渲出来的缩略图
    # 回传到这个 file_id 上（2026-11-21）：服务端 LibreOffice 重渲 docx 会换字体，
    # 只有从本地打印用 PDF 出图才跟纸面一致。本地任务恒为 ""。
    file_id: str = ""
    source_md5: str = ""     # 源文件 MD5，用于 PDF 缓存查找
    source_path: str = ""    # 用户原始文件路径（file_path 为暂存副本时记录原件，见 staging.py）
    display_name: str = ""   # 显示用的文件名（云端任务用原始文件名，本地任务为空则用 file_path 的 basename）
    order_number: str = ""   # 订单号（云端的来自后端，本地的在复制时生成）
    remark: str = ""         # 订单/任务备注（云端订单来自后端 remark；本地任务可自行填写，≤100 字）
    sent: bool = False       # 是否已打印完成（成功回报后置位，退出时不再放弃；持久化以扛异常退出重载）
    # 实际打印完成时刻（"%Y-%m-%d %H:%M:%S"，成功回报那一刻写入，持久化）。
    # 用途：离线打印的单在重连后**换号补报**时，created_at 必须用真实打印时间，
    # 不能再用"补报那一刻"（2026-11-02 现场 HN20261102-0011：12:14:40 就打完的纸，
    # 订单 created_at 被记成 12:15:15 的补报时刻，明细页看着像"刚下单就打印完"）。
    finished_at: str = ""
    # 半成品补救记录号（duplex_remedy 台账里的 id，"" = 正常任务）。
    # 非空 = 这一单的纸**只打了第 1 趟**（操作员跳过翻纸 / 翻纸超时 / 第 2 趟失败），
    # 等操作员在「⚠ 半成品补救…」里补打第 2 趟或作废。必须持久化：
    #   · 重启后这一单不能被"补打队列"当普通未完成任务捡起来重打（会再出一遍第 1 趟，
    #     纸叠里就多出一套只有单面的纸，第 2 趟必然串页）；
    #   · 也不能在退出时被 `_abandon_jobs` 报成"放弃打印"（纸其实已经打了一半）。
    remedy_pending: str = ""
    # 该任务是否「管理员自行打印」（云端 is_admin_print）。**已不参与**云端 Word 是否走 COM 的
    # 判定（2026-10-28：只看 uploader_is_admin，见 cloud_word_com_allowed）；保留它是因为
    # 「自打」仍决定结算归类（自打不计收益）与界面展示。
    # 持久化：崩溃续打/重启后不能因为字段丢失而把管理员单又卡成"缺 LO 打不了"。
    admin_self_print: bool = False
    # 该云端文件的**上传者是不是管理员**（后端按 files.openid 算好下发）。
    # 挡住「顾客上传 → 人工订正/机位勾选成自打 → 顾客内容进 COM」这条链路：
    # 光有 is_admin_print 不够，内容归属看上传者。缺失/旧后端一律 False（fail-closed）。
    uploader_is_admin: bool = False
    # 末尾连续空白页的**检测结果**（2026-10-28 用户需求），只描述文件本身。
    # ⚠ 排除动作**不**记在这里：它落到 page_range 上（有效页数只允许 `_count_pages_in_range`
    # 一份口径，见 v7.2 契约）—— 否则打印、计费、单页硬闸门会各减一次。
    blank_tail: int = 0
    # 已排除末尾空白页时 = 排除**前**的 page_range（"" = 当时是"全部"）；None = 没排除。
    # 有它才谈得上"恢复"，也让界面能区分"检测到空白"与"已经排掉了"。
    blank_undo_range: str | None = None
    # 操作员**手动取消**过默认排除（「↩ 恢复末尾空白页」）⇒ True。
    # 「默认排除末尾空白页」默认开启（2026-11-13），自动排除会落在加文件 / 转换完成 /
    # 缓存命中三个入口；操作员的否决必须留住，否则重转一次又把末尾空白排掉了。
    # 重新勾上「排除末尾空白页（N 页）」会清回 False。持久化：重启后仍尊重这个否决。
    blank_tail_optout: bool = False
    # ── 封面单独打印（2026-11-02 用户需求）──
    # 「哪些页单面打、其余双面打」：simplex_enabled = 复选框勾没勾（UI 状态，勾了但没填
    # 就等于没勾），simplex_pages = 要单面打的页（走与 page_range 同一套解析器，
    # 允许 "1" / "1,16-23" 这种多段）。
    # ⚠ 它**不**改写 page_range：本次要打的页仍由 page_range 决定，这里只是把其中一部分
    #   页从"两页一张纸"改成"一页一张纸"（背面留空）。所以有效页数/计费/双面配对仍只
    #   需要一处口径 —— 见 `manual_duplex.split_simplex_runs`（页序）与
    #   `manual_duplex.charge_units`（计费）。
    simplex_enabled: bool = False
    simplex_pages: str = ""
    # ── 云端顾客勾的两个每文件开关的「待落地请求」（2026-11-09）──
    # Office（.doc/.docx）云端订单落地时**还没有 PDF**：页数与末尾空白页都要等转换完成才知道，
    # 所以顾客勾的这两项不能只在落地那一刻处理一次 —— 先记在 job 上，转换完成
    # （gui.`_on_convert_finished` → `_apply_cloud_file_options`）再落地。
    #   · blank_tail_exclude：顾客要求排除末尾空白页。落地后仍保持 True —— 换引擎重转把
    #     page_range 还原（页数变了）时还要再排一次；操作员右键「↩ 恢复末尾空白页」= 人工
    #     否决顾客要求，`_set_blank_tail_excluded` 会把它清成 False，此后重转不再自动排。
    #   · simplex_request：顾客填的「封面单独打印」原始页串（**未校验**）。页数已知并通过
    #     `check_simplex_pages` 后落到 simplex_enabled/simplex_pages，随后清空（打回也清空）。
    # 本地任务两者恒为 False/""，行为零变化。
    blank_tail_exclude: bool = False
    simplex_request: str = ""
    # ── Excel（.xls/.xlsx）版式覆盖（2026-11 用户需求 #10）──
    # 右侧面板收集的打印版式（页边距/方向/纸张/居中/缩放/打印范围），**只对表格文件有意义**，
    # 其它文件类型忽略。空 dict = 用户没为这个任务改过 ⇒ 用全局「默认任务参数」，
    # 若全局也没配过则转换时不传 print_options（旧行为，版式不变）。
    # 键名与 xlsx_printer 的 print_options 一致（paper/orientation/margin_*_cm/header_cm/
    # footer_cm/center_h/center_v/fit/scale/print_range），见 resolve_xlsx_print_options。
    # 持久化 + 复制：这些是"用户为这份文件选定的版式"，重启/复制任务必须原样带走。
    xlsx_options: dict = field(default_factory=dict)
    # ── 演示文稿（.ppt/.pptx/.dps）版式覆盖（2026-12 用户需求：打印板式与讲义配置）──
    # 右侧「演示文稿版式」面板收集：layout（slides/handouts/notes/outline）、
    # slides_per_page（1/2/3/4/6/9）、handout_order（horizontal/vertical）、
    # handout_orientation（auto/portrait/landscape）、frame_slides、print_hidden。
    ppt_options: dict = field(default_factory=dict)
    # ── 颜色模式 / 对照 / 每版打印 N 页（2026-12-29 收官功能包）──
    # color_mode: "grayscale"（灰度，日常黑白默认）| "bw"（纯黑白 1-bit）| "color"（彩色，走彩色单价）
    # collate: True=对照（1,2,3 1,2,3）；False=非对照（1,1,1 2,2,2）
    # pages_per_sheet: 通用 N-up（1/2/4/6/8/16，适用于 PDF/Word/文本）
    color_mode: str = "grayscale"
    collate: bool = True
    pages_per_sheet: int = 1
    # ── 字体缺失检测（2026-10-31 用户需求，见 font_check.py）──
    # 两种"缺"分开存，别混成一个列表 —— 它们**处置办法完全不同**，混着显示就有歧义
    # （2026-11-01 现场：tooltip 把"文件没嵌入"说成"没嵌入这些字体"，用户看不出该不该装字体）：
    #   · missing_fonts      = 本机没装 ⇒ 装上就能救（docx 转换时 Word 会静默替换）；
    #   · nonembedded_fonts  = 这份 PDF 生成时没把字形写进文件 ⇒ 装字体**也没用**，
    #                          要完全一致只能让生成方重新导出。只对 .pdf 有意义。
    #   · bad_font_names     = 文件里的字体名被写成了列表（`黑体;黑体`）⇒ Word 认不出来、
    #                          转换时静默回落默认字体，装字体**也救不了**（装的是「黑体」，
    #                          文件里写的不是）。只提示，不拦打印。2026-11-25 现场。
    # 三者都不影响页数/计费，只影响字形；打印前用它们决定要不要弹确认。
    missing_fonts: list[str] = field(default_factory=list)
    nonembedded_fonts: list[str] = field(default_factory=list)
    bad_font_names: list[str] = field(default_factory=list)
    font_checked: bool = False   # 查过就不再重复查（含"这种格式查不出"也算查过）
    font_fp: str = ""            # 查的时候的系统字体指纹，变了要重查
    # ── 表格版式「已改、待应用」（2026-12-01 用户需求）──
    # 右侧面板改了页边距/方向/纸张/缩放/打印范围… 只把这里置 True，**不再**当场作废
    # 旧 PDF 并重转：拖一下数字框就重导一次整表（大表几秒一次），还会在打印前一秒
    # 把正在用的 PDF 换掉。真正的重导只发生在两处 —— 「⟳ 应用并重新转换」按钮、
    # 或下一次「开始打印」（打印前静默先重导，见 `_apply_render_dirty_gate`）。
    # 瞬态字段：**不进 to_dict()**。重启后没有"待应用"这回事，磁盘上的 PDF 就是
    # 当前版本，持久化一个 True 只会让下次启动平白重导一遍。
    render_dirty: bool = False
    # ── 集合（捆绑，2026-12-01 计划 Phase 2）──
    # 空串 = 普通文件；非空 = 属于该集合（`tab_bundles.json` 里的 id）。
    # 集合成员在 `tab.jobs` 里**永远是连续的一块**（顺序不落字段：列表序就是真相），
    # 移动/复制/删除都保证这条，落盘靠 `tab_bundles.py`（独立文件是权威，见该模块文档）。
    bundle_id: str = ""
    # ── 墨量覆盖率（2026-12-02 覆盖率计划 P1）──
    # 本次打印实测结果（`ink_coverage.CoverageCollector.result()` 的形状）：
    # {"run_id","pages":[*‰按页序],"blanks","avg","equiv5","source"}。
    # 瞬态：**不进 to_dict()** —— 它是"这一次真的送进打印机"的事实，重启后补报/重打的
    # 是另一次打印，必须重新测；持久化旧值只会让离线队列把上一次的覆盖率再报一遍。
    coverage: dict | None = None

    def to_dict(self) -> dict[str, Any]:
        return {
            "file_path": self.file_path,
            "source_path": self.source_path,
            "copies": self.copies,
            "duplex": self.duplex,
            "duplex_mode": self.duplex_mode,
            "page_range": self.page_range,
            "page_count": self.page_count,
            "orientation": self.orientation,
            "image_orientation": self.image_orientation,
            "engine": self.engine,
            "md_engine": normalize_md_engine(self.md_engine, allow_empty=True),
            "dpi": self.dpi,
            "display_name": self.display_name,
            "task_id": self.task_id,
            "order_id": self.order_id,
            "from_cloud": bool(self.from_cloud),
            "file_id": str(self.file_id or ""),
            "order_number": self.order_number,
            "remark": self.remark,
            "sent": self.sent,
            "finished_at": self.finished_at,
            "remedy_pending": str(self.remedy_pending or ""),
            "admin_self_print": self.admin_self_print,
            "uploader_is_admin": self.uploader_is_admin,
            "blank_tail": self.blank_tail,
            "blank_undo_range": self.blank_undo_range,
            "blank_tail_optout": bool(self.blank_tail_optout),
            "simplex_enabled": self.simplex_enabled,
            "simplex_pages": self.simplex_pages,
            "blank_tail_exclude": bool(self.blank_tail_exclude),
            "simplex_request": self.simplex_request,
            "xlsx_options": dict(self.xlsx_options or {}),
            "ppt_options": dict(self.ppt_options or {}),
            "color_mode": normalize_color_mode(self.color_mode),
            "collate": bool(self.collate),
            "pages_per_sheet": normalize_pages_per_sheet(self.pages_per_sheet),
            "missing_fonts": list(self.missing_fonts),
            "nonembedded_fonts": list(self.nonembedded_fonts),
            "bad_font_names": list(self.bad_font_names),
            "font_checked": self.font_checked,
            "font_fp": self.font_fp,
            "bundle_id": str(self.bundle_id or ""),
            # cached_pdf 不持久化，每次启动重新生成
        }

    @classmethod
    def from_dict(cls, data: dict[str, Any]) -> "PrintJob":
        return cls(
            file_path=data.get("file_path", ""),
            source_path=data.get("source_path", ""),
            copies=_num_or_default(data.get("copies"), 1, int),
            duplex=data.get("duplex", "on"),
            duplex_mode=data.get("duplex_mode", ""),
            page_range=data.get("page_range", ""),
            page_count=_num_or_default(data.get("page_count"), 0, int),
            orientation=data.get("orientation", ""),
            image_orientation=data.get("image_orientation", "auto"),
            engine=data.get("engine", "word"),
            md_engine=normalize_md_engine(data.get("md_engine"), allow_empty=True),
            dpi=_num_or_default(data.get("dpi"), 0, int),
            display_name=data.get("display_name", ""),
            task_id=_num_or_default(data.get("task_id"), 0, int),
            file_id=str(data.get("file_id", "") or ""),
            from_cloud=bool(data.get("from_cloud", False)
                            or _num_or_default(data.get("task_id"), 0, int) > 0),
            sent=bool(data.get("sent", False)),
            finished_at=str(data.get("finished_at", "") or ""),
            remedy_pending=str(data.get("remedy_pending", "") or ""),
            order_id=_num_or_default(data.get("order_id"), 0, int),
            order_number=data.get("order_number", ""),
            remark=str(data.get("remark", "") or ""),
            admin_self_print=bool(data.get("admin_self_print", False)),
            uploader_is_admin=bool(data.get("uploader_is_admin", False)),
            blank_tail=_num_or_default(data.get("blank_tail"), 0, int),
            blank_undo_range=(data.get("blank_undo_range")
                              if isinstance(data.get("blank_undo_range"), str) else None),
            blank_tail_optout=bool(data.get("blank_tail_optout", False)),
            simplex_enabled=bool(data.get("simplex_enabled", False)),
            simplex_pages=str(data.get("simplex_pages", "") or ""),
            blank_tail_exclude=bool(data.get("blank_tail_exclude", False)),
            simplex_request=str(data.get("simplex_request", "") or ""),
            # 只保留已知键（手改配置塞进来的垃圾键不进引擎），未知/坏值让归一函数兜住。
            xlsx_options=_coerce_xlsx_options(data.get("xlsx_options")),
            ppt_options=_coerce_ppt_options(data.get("ppt_options")),
            color_mode=normalize_color_mode(data.get("color_mode")),
            collate=_bool_or_default(data.get("collate"), True),
            pages_per_sheet=normalize_pages_per_sheet(data.get("pages_per_sheet")),
            missing_fonts=_font_names(data.get("missing_fonts")),
            nonembedded_fonts=_font_names(data.get("nonembedded_fonts")),
            bad_font_names=_font_names(data.get("bad_font_names")),
            font_checked=bool(data.get("font_checked", False)),
            font_fp=str(data.get("font_fp", "") or ""),
            bundle_id=str(data.get("bundle_id", "") or ""),
        )


# ── 云端 Word 转换引擎（2026-10-26 晚定稿：**隐式规则**，不再有设备级开关） ──
# 默认仍是最严口径（S1-04）：云端 .doc/.docx 一律 LibreOffice（不执行宏），
#   本机没装 LibreOffice 就打不了云端 Word。
# **唯一例外**（2026-10-28 起：只看上传者）：**该文件由管理员上传**（`uploader_is_admin`）
#   ⇒ 允许 Word/WPS COM（仍带 AutomationSecurity=3 / DisplayAlerts=0 /
#   UpdateLinksAtOpen=False 硬化）；顾客上传的内容永远强制 LibreOffice。
#   订单类型（`is_admin_print`）**不再参与**判定 —— 它是可变的结算位，不是内容归属证据。
# 用户口径（2026-10-26）：「管理员直接默认不强制使用 LO 即可，普通用户必须强制使用 LO」——
#   行为隐式执行，移动端不再有「☁ LO / ☁ Word」开关，也不再有设备级配置项。


def cloud_word_com_allowed(uploader_is_admin: bool) -> bool:
    """云端 Word 是否允许走 Word/WPS COM —— **唯一判定点**（2026-10-28 口径）。

    只剩**一条**：该文件是不是**管理员上传**的。

    为什么不再看订单类型（`orders.is_admin_print`，2026-10-26 的旧口径是"自打 且 管理员上传"）：
      · 内容归属只看**上传者**——管理员自己的机器上传的文件，走 COM 没有"顾客内容被执行宏"
        的风险；反过来，顾客上传的文件即使被人工订正成"自打"，也绝不能进 COM；
      · `is_admin_print` 是**可变业务/结算位**（人工类型订正、机位勾选、print_success 都会改写它），
        拿它当"内容可信度"判据，等于让一个结算开关决定要不要执行宏；
      · 现场后果（2026-10-28，HN20261028-0002）：管理员成员C从手机下单，身份是 admin，
        但订单类型是普通「接单」⇒ 旧规则判 False ⇒ 强制 LibreOffice，排版与他期望不符；
        要放行还得每次下单记得勾「管理员自行打印」（那一位还会顺带把该单改成不计营收）。

    返回值就是 `allow_cloud_com`：False 时调用方仍走强制 LibreOffice（S1-04 默认口径）。
    注意这只决定**转换引擎**，不改变订单类型/计费（该单照旧按「接单」计入营收）。
    """
    return bool(uploader_is_admin)


def job_is_from_cloud(job) -> bool:
    """该任务的内容来源是否属于云端（**唯一判据**）。

    优先读独立字段 `from_cloud`，兼顾旧配置/旧数据的 `task_id > 0` 推断。
    绝不能用 task_id 单独判定：复制到新标签页会清零 task_id 但内容仍来自云端。
    """
    if bool(getattr(job, "from_cloud", False)):
        return True
    try:
        return int(getattr(job, "task_id", 0) or 0) > 0
    except (TypeError, ValueError):
        return False


def _parse_range_parts(raw: str, total_pages: int) -> set[int]:
    """将页码范围字符串解析为页码集合，支持智能拆分 '23-4' → {2,3,4}。

    P0（2026-10 审查 🔴-1）：迭代前先把区间收窄到 [1, total_pages]。**结果集合完全不变**
    （原先"全区间遍历 + 逐个过滤"），但此函数在**主线程**经 calc_cost 调用，超长区间
    （如手输 1-999999999）原样会卡界面约 20 秒。同款写法见 pdf_printer._parse_page_range。
    """
    import logging
    logger = logging.getLogger(__name__)

    pages: set[int] = set()
    skipped: list[str] = []
    for part in raw.split(","):
        part = part.strip()
        if not part:
            continue
        if "-" in part:
            try:
                a, b = part.split("-", 1)
                start, end = int(a), int(b)
                if start < end:
                    for p in range(max(start, 1), min(end, total_pages) + 1):
                        pages.add(p)
                elif start > end and len(a) > 1:
                    # 智能拆分: "23-4" → 页码 2 + 范围 3-4
                    prefix = int(a[:-1])
                    last = int(a[-1])
                    if prefix < end:
                        for p in range(max(last, 1), min(end, total_pages) + 1):
                            pages.add(p)
                        if 1 <= prefix <= total_pages:
                            pages.add(prefix)
                else:
                    skipped.append(part)
            except ValueError:
                skipped.append(part)
        else:
            try:
                p = int(part)
                if 1 <= p <= total_pages:
                    pages.add(p)
                else:
                    skipped.append(part)
            except ValueError:
                skipped.append(part)
    if skipped:
        logger.warning(f"页码范围有无效部分（已忽略）: {skipped}")
    return pages


def _count_pages_in_range(page_range: str, total_pages: int) -> int:
    """解析页码范围，返回实际打印页数。"""
    if not page_range or not page_range.strip():
        return total_pages

    raw = page_range.strip()
    raw = raw.replace("、", ",").replace("，", ",").replace("；", ",").replace(" ", "")

    pages = _parse_range_parts(raw, total_pages)
    return len(pages) if pages else total_pages


def selected_pages(page_range: str, total_pages: int) -> list[int]:
    """本次要打的页（升序、1-based）。空/非法范围 = 全部（与 `_count_pages_in_range` 同口径）。

    为什么要有它：计费与页序都需要"**有顺序的**页序列"才能判断哪些页配对成一张纸
    （封面单独打印），`_count_pages_in_range` 只给个数、`_parse_range_parts` 给的是 set。
    """
    total = int(total_pages or 0)
    if total <= 0:
        return []
    raw = (page_range or "").strip()
    raw = raw.replace("、", ",").replace("，", ",").replace("；", ",").replace(" ", "")
    pages = _parse_range_parts(raw, total) if raw else set()
    if not pages:                      # 空/非法范围 = 全部
        pages = set(range(1, total + 1))
    return sorted(pages)


def simplex_page_set(page_range: str, total_pages: int,
                     simplex_pages: str) -> set[int]:
    """「要单面打的页」= 用户填的页 ∩ 本次页码范围。

    范围外的页本来就不打，静默忽略（**不报错**）：操作员把页码范围从 1-31 改成 1-20 时，
    那行"封面页 1,26"里的 26 不该变成挡打印的红叉 —— 它只是这次不生效。
    """
    selected = set(selected_pages(page_range, total_pages))
    raw = (simplex_pages or "").strip()
    if not selected or not raw:
        return set()
    raw = raw.replace("、", ",").replace("，", ",").replace("；", ",").replace(" ", "")
    try:
        return _parse_range_parts(raw, int(total_pages or 0)) & selected
    except Exception:
        return set()


def job_simplex_pages(job) -> str:
    """任务勾了「封面单独打印」才把单面页交给计价，否则空串 = 老口径。

    收敛成一个函数的原因：`calc_cost` 的调用点有十几处（表格行、合计、上报 payload、
    复制价格、费用明细…），**任何一处漏传**都会让"单价按封面单面算"只在一半地方生效 ——
    账单对不上的经典来源。
    """
    if not getattr(job, "simplex_enabled", False):
        return ""
    return getattr(job, "simplex_pages", "") or ""


def format_page_selection(pages) -> str:
    """页码集合 → 页码范围字符串（连续段压成 a-b）：{1,2,3,5} → "1-3,5"。

    只用于把"排除末尾空白页"的结果**落到 page_range 上**（唯一口径），不是另一种页数算法。
    """
    nums = sorted({int(p) for p in pages if int(p) > 0})
    if not nums:
        return ""
    parts: list[str] = []
    start = prev = nums[0]
    for p in nums[1:]:
        if p == prev + 1:
            prev = p
            continue
        parts.append(str(start) if start == prev else f"{start}-{prev}")
        start = prev = p
    parts.append(str(start) if start == prev else f"{start}-{prev}")
    return ",".join(parts)


def split_tail_blank(page_range: str, page_count: int, blank_tail: int) -> tuple[str, int]:
    """排除末尾空白页后应使用的 page_range，返回 (新范围, 实际排掉几页)。

    规则（2026-10-28 用户口径：只处理"最后的空白页"，且排除后**不收那一页的钱**）：
      · 只排**文件末尾**那几页，而且必须落在当前页码范围里 —— 范围只选了"1"时，末尾的空白
        页本来就不打，什么都不用改；
      · 排到"一页不剩"时**不排**（返回原范围）：0 页的文件没法打印；
      · 新范围仍然覆盖整份 ⇒ 返回 ""（"全部"的规范写法）；
      · 排不掉时原样返回 (page_range, 0)，调用方据此判断"没变化"。

    为什么把结果写成 page_range 而不是新字段：有效页数/计费/单页硬闸门/手动双面配对
    全部只认 `_count_pages_in_range(page_range, page_count)` 这一个口径（v7.2 契约），
    另立字段就得在每条消费路径上再减一次，迟早漏一处。
    """
    total = int(page_count or 0)
    k = int(blank_tail or 0)
    if total <= 1 or k <= 0:
        return page_range, 0
    k = min(k, total - 1)                      # 至少留 1 页可打

    raw = (page_range or "").strip()
    raw = raw.replace("、", ",").replace("，", ",").replace("；", ",").replace(" ", "")
    selected = _parse_range_parts(raw, total) if raw else set()
    if not selected:                            # 空/非法范围 = 全部（与 _count_pages_in_range 同口径）
        selected = set(range(1, total + 1))

    tail = set(range(total - k + 1, total + 1))
    removable = selected & tail
    if not removable:
        return page_range, 0
    remaining = selected - removable
    if not remaining:                           # 排完一页不剩 ⇒ 不动
        return page_range, 0
    if remaining == set(range(1, total + 1)):
        return "", len(removable)
    return format_page_selection(remaining), len(removable)


# 「封面单独打印」页集合的硬上限（与后端 `_simplex_pages_checked` 同值）。
# 字符串长度上限挡不住 "1-999999999" 在 range() 里展开成十亿个 int；页数已知时先按
# total 判越界（话术不变），页数未知（只查格式）时超出下面上限就明确打回，而不是硬展开。
# 正常的封面/章节页数远低于这些值。
SIMPLEX_MAX_PAGE = 1_000_000
SIMPLEX_MAX_RANGE_SPAN = 10_000
SIMPLEX_MAX_PAGES = 100_000


def check_simplex_pages(page_range: str, total_pages: int, simplex_pages: str) -> tuple[str, str]:
    """校验「封面单独打印」填的页码，返回 (归一化串, 打回原因)。

    与后端 `_simplex_pages_checked()` **同一套判据与话术**：格式错 / 超出总页数 /
    不在「页码范围」之内 ⇒ 返回原因，调用方据此把这一单打回（云端订单还会回报
    `print_fail`），而不是静默按"整份双面"打出去 —— 顾客以为封面单面、实际把
    封面和正文配在同一张纸上，出纸与价格都对不上。

    与 `simplex_page_set()` 的分工：那个函数给**本地编辑**用（范围外静默忽略，
    用户正在敲键盘不该弹错）；这个函数给**接收已提交订单**用（错了必须打回）。

    空串 ⇒ ("", "")（未启用）；total_pages<=0（页数未知）时只查格式（但仍有
    SIMPLEX_MAX_PAGE / SIMPLEX_MAX_RANGE_SPAN / SIMPLEX_MAX_PAGES 的防展开上限）。
    """
    raw = (simplex_pages or "").strip()
    if not raw:
        return "", ""
    text = raw.replace("、", ",").replace("，", ",").replace("；", ",").replace(" ", "")
    total = int(total_pages or 0)
    pages: set[int] = set()
    first_over: int | None = None
    too_large = False
    for part in text.split(","):
        part = part.strip()
        if not part:
            continue
        if "-" in part:
            a_s, b_s = part.split("-", 1)
            try:
                a, b = int(a_s), int(b_s)
            except (TypeError, ValueError):
                return "", f"「封面单独打印」页码格式不正确：{raw}（应为如 1-5 或 7）"
            if a < 1 or b <= a:
                return "", f"「封面单独打印」页码格式不正确：{raw}（应为如 1-5 或 7）"
            if total > 0:
                # 先按总页数判越界，**不要先展开区间**（"1-999999999" 会造十亿个 int）：
                # 对一段区间，旧口径里第一个超页是 min(a, total+1)。
                ov = a if a > total else (total + 1 if b > total else None)
                if ov is not None:
                    first_over = ov if first_over is None else min(first_over, ov)
                    continue
            span = b - a + 1
            if (b > SIMPLEX_MAX_PAGE or span > SIMPLEX_MAX_RANGE_SPAN
                    or len(pages) + span > SIMPLEX_MAX_PAGES):
                too_large = True
                continue
            pages.update(range(a, b + 1))
        else:
            try:
                n = int(part)
            except (TypeError, ValueError):
                return "", f"「封面单独打印」页码格式不正确：{raw}（应为如 1-5 或 7）"
            if n < 1:
                return "", f"「封面单独打印」页码格式不正确：{raw}（应为如 1-5 或 7）"
            if total > 0 and n > total:
                first_over = n if first_over is None else min(first_over, n)
                continue
            if n > SIMPLEX_MAX_PAGE or len(pages) + 1 > SIMPLEX_MAX_PAGES:
                too_large = True
                continue
            pages.add(n)
    if first_over is not None:
        return "", (f"「封面单独打印」第 {first_over} 页超出文件总页数"
                    f"（文件共 {total} 页）")
    if too_large:
        return "", f"「封面单独打印」页码或范围过大：{raw}"
    if not pages:
        return "", f"「封面单独打印」页码格式不正确：{raw}（应为如 1-5 或 7）"
    if total > 0 and (page_range or "").strip():
        allowed = _parse_range_parts(page_range, total)
        if allowed:
            outside = sorted(pages - allowed)
            if outside:
                return "", (f"「封面单独打印」第 {outside[0]} 页不在页码范围"
                            f"「{page_range.strip()}」内")
    return format_page_selection(pages), ""


COLOR_MODES = ("grayscale", "bw", "color")
COLOR_MODE_DEFAULT = "grayscale"
NUP_CHOICES = (1, 2, 4, 6, 8, 16)


def normalize_color_mode(value) -> str:
    """颜色模式归一：'grayscale'（灰度，日常黑白默认）| 'bw'（纯黑白）| 'color'（彩色）。"""
    raw = str(value or "").strip().lower()
    if raw in COLOR_MODES:
        return raw
    if raw in ("mono", "gray", "grey", "auto", ""):
        return COLOR_MODE_DEFAULT
    return COLOR_MODE_DEFAULT


def is_color_mode(value) -> bool:
    """该颜色模式是否按彩色计费与彩打输出。"""
    return normalize_color_mode(value) == "color"


def normalize_pages_per_sheet(value) -> int:
    """每版打印 N 页归一到 {1, 2, 4, 6, 8, 16}，非法回落 1。"""
    try:
        n = int(value)
    except (TypeError, ValueError):
        return 1
    return n if n in NUP_CHOICES else 1


def nup_page_count(source_pages: int, pages_per_sheet: int = 1) -> int:
    """源有效页数 → 拼版后物理面数（= ceil(source_pages / N)）。"""
    m = max(0, int(source_pages or 0))
    if m <= 0:
        return 0
    n = normalize_pages_per_sheet(pages_per_sheet)
    return m if n <= 1 else (m + n - 1) // n


def calc_cost(
    page_count: int,
    copies: int,
    duplex: str,
    simplex_price: float = 0.2,
    duplex_price: float = 0.3,
    page_range: str = "",
    simplex_pages: str = "",
    *,
    color_mode: str = "grayscale",
    color_simplex_price: float | None = None,
    color_duplex_price: float | None = None,
    pages_per_sheet: int = 1,
) -> tuple[float, str]:
    """
    计算打印费用（按纸张计费），返回 (金额, 计算式)。

    单价均为每张纸价格：
      - 黑白/灰度：使用 simplex_price / duplex_price
      - 彩色（color_mode="color"）：使用 color_simplex_price / color_duplex_price
        （缺省时按 0.40 / 0.60，与黑白 0.20 / 0.30 的默认比例对齐）
      - 每版打印 N 页（pages_per_sheet > 1）：先将有效页数折算为物理面数 ceil(M/N)，
        再按物理面数算单/双面张数（物理面数=1 时单页硬闸门按 1 张单面计费）。
    """
    if page_count <= 0:
        return 0.0, ""

    _is_color = is_color_mode(color_mode)
    eff_sp = (float(color_simplex_price) if color_simplex_price is not None else 0.4) if _is_color else float(simplex_price)
    eff_dp = (float(color_duplex_price) if color_duplex_price is not None else 0.6) if _is_color else float(duplex_price)
    nup = normalize_pages_per_sheet(pages_per_sheet)

    if nup > 1:
        raw_eff = _count_pages_in_range(page_range, page_count)
        phys_sides = nup_page_count(raw_eff, nup)
        if phys_sides <= 0:
            return 0.0, ""
        if duplex != "on" or phys_sides == 1:
            cost = phys_sides * eff_sp * copies
            formula = f"{phys_sides}张×{eff_sp:.2f}"
            if copies > 1:
                formula = f"({formula})×{copies}份"
            return cost, formula
        pairs = phys_sides // 2
        remainder = phys_sides % 2
        cost = (pairs * eff_dp + remainder * eff_sp) * copies
        parts: list[str] = []
        if pairs:
            parts.append(f"{pairs}张×{eff_dp:.2f}")
        if remainder:
            parts.append(f"{remainder}张×{eff_sp:.2f}")
        formula = "+".join(parts)
        if copies > 1:
            formula = f"({formula})×{copies}份"
        return cost, formula

    if duplex != "on":
        # 单面：每页即一张纸（填了"单面页"也无意义 —— 本来就全是单面）
        effective = _count_pages_in_range(page_range, page_count)
        cost = effective * eff_sp * copies
        formula = f"{effective}张×{eff_sp:.2f}"
        if copies > 1:
            formula = f"({formula})×{copies}份"
        return cost, formula

    # 双面（可能混排"部分页单面"）：双面张 + 单面张
    selected = selected_pages(page_range, page_count)
    sx = simplex_page_set(page_range, page_count, simplex_pages)
    pairs, remainder = manual_duplex.charge_units(selected, sx)
    cost = (pairs * eff_dp + remainder * eff_sp) * copies
    parts = []
    if pairs:
        parts.append(f"{pairs}张×{eff_dp:.2f}")
    if remainder:
        parts.append(f"{remainder}张×{eff_sp:.2f}")
    if not parts:
        return 0.0, ""
    formula = "+".join(parts)
    if copies > 1:
        formula = f"({formula})×{copies}份"
    return cost, formula


def generate_order_number(last_number: int) -> "tuple[str, int]":
    """生成订单号 HNyyyymmdd-NNNN，返回 (编号字符串, 下一个计数器值)。"""
    from datetime import date
    today = date.today().strftime("%Y%m%d")
    next_num = last_number + 1
    return f"HN{today}-{next_num:04d}", next_num


def _bool_or_default(value, default: bool) -> bool:
    """三态布尔容错：只认 bool 与 0/1，其余（None/字符串/缺键）一律回落 default。

    为什么不用 `bool(value)`：本模块的 reverse_second / second_rotate_180 默认是 **True**，
    而 `bool(None)` 是 False —— 配置被写坏成 null 时会把"逆序/180°补偿"静默改成"正序/不旋转"，
    直接印出错页/倒置页。危险默认值必须回落，不能靠 bool() 的巧合。
    """
    if isinstance(value, bool):
        return value
    if isinstance(value, (int, float)) and value in (0, 1):
        return bool(value)
    return default


def _normalize_order_schedule(raw) -> dict:
    """暂停接单时段配置归一（坏值/旧配置回退默认空规则）。"""
    try:
        from order_schedule import normalize_schedule  # noqa: PLC0415
        return normalize_schedule(raw)
    except Exception:
        if isinstance(raw, dict):
            # 极端兜底（导入失败时至少保持 dict 形态，不把坏数据带进运行时）
            return {
                "enabled": bool(raw.get("enabled", True)),
                "pause_policy": "queue_on_server",
                "manual_override": {"mode": "none", "until": "", "reason": ""},
                "rules": [],
            }
        return {
            "enabled": True,
            "pause_policy": "queue_on_server",
            "manual_override": {"mode": "none", "until": "", "reason": ""},
            "rules": [],
        }


def _num_or_default(value, default, cast):
    """数值字段归一：None / 非数值 / 结构不符一律回落 default。

    为什么需要：`data.get("cover_page_price", 0.10)` 在**键存在但值为 null** 时返回
    None（不会取默认），`float(None)` 抛 TypeError；根节点被写成数组时 `data.get`
    抛 AttributeError —— 两者都不在 load() 原来的捕获列表里 ⇒ 配置被手改/写坏一个
    值就让程序**启动即崩**（load 是 MainWindow.__init__ 第一条语句）。
    逐字段归一到默认，比"整份配置作废（改名 .corrupt 后重建）"代价小得多：
    坏一个价格只丢那个价格，其余设置全部保留。
    """
    if value is None:
        return default
    try:
        return cast(value)
    except (TypeError, ValueError):
        return default


def _dict_or_default(value, default: dict):
    """dict 字段归一：**非空 dict** 才采用，其余（None/空/字符串/列表）回落 default。

    保留原 `a or b or {默认}` 的 falsy 语义，同时挡掉"值是列表/字符串"时的
    AttributeError（`[1,2].get(...)`）—— 与 _num_or_default 同一个防护面。
    """
    if isinstance(value, dict) and value:
        return value
    return default


def _scale_pair(data) -> tuple[str, int]:
    """从配置 dict 取 (scale_mode, scale_percent) 并收敛。

    老配置没有这两个键 ⇒ fit / 100 = 改动前的「只缩不放」，零回归；
    手改成 "zoom"/"150%" 这类坏值也不抛异常（normalize_scale 会应收敛）。
    """
    src = data if isinstance(data, dict) else {}
    return normalize_scale(src.get("scale_mode"), src.get("scale_percent"))


def _sanitize_print_queue(raw) -> list[dict]:
    """把「打印队列」的落盘形态收敛成干净的 list[dict]（老配置/坏数据 ⇒ []）。

    只留白名单键；`jobs` 必须是「非空的 list[dict]」—— 空批次排进队列只会在恢复后
    卡住队首（它永远打不出纸，也不会自己消失）。`resume` 缺省按 True：从磁盘捡回来的
    批次一律要求操作员点一次「▶ 继续队列」，不能让程序自己在开机时出纸。
    """
    if not isinstance(raw, list):
        return []
    out: list[dict] = []
    for it in raw:
        if not isinstance(it, dict):
            continue
        jobs = [dict(j) for j in (it.get("jobs") or []) if isinstance(j, dict)]
        if not jobs:
            continue
        try:
            _id = int(it.get("id") or 0)
        except (TypeError, ValueError):
            _id = 0
        try:
            _created = float(it.get("created") or 0.0)
        except (TypeError, ValueError):
            _created = 0.0
        out.append({
            "id": _id,
            "tab": str(it.get("tab") or ""),
            "created": _created,
            "resume": bool(it.get("resume", True)),
            "jobs": jobs,
        })
    return out


# ── 默认任务参数（2026-11 用户需求 #11b / #10；2026-11-13 收窄生效范围）──────
# 「选项 → 默认任务参数…」里配的这一份是**表格与图片**的默认值（Word/PDF 不吃）：
#   · `PrinterConfig.paper_size` 只在**表格 / 图片**出纸时交给打印管线
#     （PrintWorker → pdf_printer.print_pdf / print_plan_pass 的 `paper=`）；
#     Word / PDF 有自己的页面设置（纸张/方向/页边距都写在文档里），一律走驱动默认纸
#     （paper=""），不让这里的 A4 去压它们的版面。
#   · `PrinterConfig.default_task_options` 里的版式项（页边距/缩放/打印范围/方向/居中）
#     供 xlsx 面板与转换引擎用；Excel 之外的文件类型不认这些项（Word/PDF 保持原排版）。
# 语义约定（**改这里之前先想清楚**）：
#   · `default_task_options` 为空 = 用户从未配置过 ⇒ 引擎侧维持旧行为
#     （xlsx 不传 print_options、"未修改时行为与现在完全一致"）；
#   · 只要它非空，就按**整份归一后的默认值**用（缺项补内置默认，不半份生效）；
#   · paper 是唯一的例外：它有自己的标量字段 project 级别常驻，默认 A4；
#     是否真的套用由 `effective_paper()` 按文件类型判定（见下）。
DEFAULT_PAPER_SIZE = "A4"
PAPER_SIZES = ("A4", "A3", "A5", "Letter", "Legal", "B5")


def normalize_paper_size(value) -> str:
    """纸张大小归一：只认 PAPER_SIZES 里的取值，其余（含空/None/坏值）→ A4。

    大小写与空格不敏感（配置是纯文本，用户可能手写成 "a4" / "letter"）。
    """
    raw = str(value or "").strip().replace(" ", "")
    if not raw:
        return DEFAULT_PAPER_SIZE
    for name in PAPER_SIZES:
        if raw.lower() == name.lower():
            return name
    return DEFAULT_PAPER_SIZE


# ── 「页面设置」只对哪些文件生效（2026-11-13 用户口径）───────────────────────
# 「默认任务参数 → 页面」里的纸张/方向/页边距是**转换页设置**：表格由引擎按它排版，
# 图片由工具自己缩放居中；Word / PDF 的纸张、方向、页边距都写在文档里，再拿工具里的
# A4 去覆盖只会让版面变形 —— 这两类一律用文档自带的页面设置（出纸时 paper=""）。
PAGE_SETUP_EXTS = (
    ".xls", ".xlsx", ".et",                                             # 表格（xlsx print_options）
    ".jpg", ".jpeg", ".png", ".bmp", ".gif", ".webp", ".tif", ".tiff",  # 图片
)


def page_setup_applies(file_path) -> bool:
    """这份文件是否吃「页面设置」（表格 / 图片 ⇒ True；Word/PDF 等 ⇒ False）。"""
    return str(file_path or "").strip().lower().endswith(PAGE_SETUP_EXTS)


def effective_paper(paper, file_paths) -> str:
    """这批文件出纸时该用的纸张大小；只要有一个成员不吃页面设置就返回 ""（驱动默认纸）。

    为什么整批判而不是逐文件判：合并作业 / 手动双面一趟 / 攒批一叠在物理上都是**一个
    PDF 一个 DEVMODE**，不可能一批纸里一半 A4 一半 A3。只要它不是"纯表格/图片"的批次，
    就用驱动默认纸（= Word/PDF 自己的页面设置说了算），绝不能让 A4 去压它们的版面。
    """
    paths = [str(p or "") for p in (file_paths or [])]
    if not paths or not all(page_setup_applies(p) for p in paths):
        return ""
    raw = str(paper or "").strip()
    return normalize_paper_size(raw) if raw else ""


# 内置默认（用户没配过时的显示值与 xlsx 默认值来源）：
# 纸张 A4 / 边距上下左右 1cm、页眉页脚 0 / 水平居中开、垂直居中关 /
# 将所有列调整为一页 / 双面 + 长边翻转 / 纵向 —— 与用户口径逐项对应。
DEFAULT_TASK_OPTIONS: dict = {
    "duplex": "on",                 # "on" | "off"
    # "" = 自动：按页面方向推导（横 → 短边翻转、竖/未知 → 长边翻转，见
    # gui._duplex_mode_for_orientation）。横版 A4 的装订边在短边，长边翻转的背面会歪 90°
    # （2026-12-02 现场：横向 PDF 默认长边）。操作员显式选「长边/短边翻转」才会钉死。
    "duplex_mode": "",              # "" | "long-edge" | "short-edge"
    "color_mode": COLOR_MODE_DEFAULT,  # "grayscale" | "bw" | "color"
    "collate": True,                # 多份默认对照（逐份成套）
    "pages_per_sheet": 1,           # 1 | 2 | 4 | 6 | 8 | 16（PDF / Word 系 / 纯文本）
    "paper": DEFAULT_PAPER_SIZE,
    "orientation": "portrait",      # "portrait" | "landscape"
    "margin_top_cm": 1.0,
    "margin_bottom_cm": 1.0,
    "margin_left_cm": 1.0,
    "margin_right_cm": 1.0,
    "header_cm": 0.0,
    "footer_cm": 0.0,
    "center_h": True,
    "center_v": False,
    "fit": "cols",                  # "none" | "sheet" | "cols" | "rows"
    "scale": 100,                   # 10..400，仅 fit == "none" 时生效（自定义缩放）
    "print_range": "active",        # "active" | "workbook" | "ignore_area" | "selection"
    # 「选定区域」的 A1 地址（如 A1:F20 / Sheet1!A1:F20 / '我的表'!A1:F20 / A1:B2,D5:E9）。
    # 只在 print_range == "selection" 时生效；由表格版式面板或小印智能助手显式给出 ——
    # Excel 的选区是会话内状态，引擎无人值守时拿不到，绝不猜（为空/非法 ⇒ 记未生效）。
    "selection": "",
    # 要打印哪张工作表："" = 跟随文件上次保存的活动工作表（默认，与改动前逐像素一致）；
    # 其它值 = 表名（引擎在导出前激活它）。print_range == "workbook" 时忽略本项。
    "worksheet": "",
    "dpi": 0,                       # 0 = 跟随全局（render_dpi）
    "image_orientation": "auto",    # "auto" | "landscape" | "portrait"
    # 排除末尾空白页：**默认开启**（2026-11-13 用户口径，与移动端 excludeBlankTail 一致）。
    # 加文件/转换完成/缓存命中时由 gui._auto_exclude_blank_tail 真正排掉（落到 page_range）；
    # 操作员手动「↩ 恢复」后 job.blank_tail_optout=True，不再按默认自动重排。
    "blank_tail": True,
    "simplex_enabled": False,       # 封面单独打印
    "simplex_pages": "",            # 封面单独打印的页（"1" / "1,16-23"）
    # Markdown 转换引擎（Phase 0.3）：auto = 有公式用无头浏览器、没公式用 wkhtmltopdf
    # （改动前的老行为）；其它取值见 converter.MD_ENGINES。
    "md_engine": "auto",
    # ── 演示文稿（.ppt/.pptx）版式（2026-12）──
    # 只对演示文稿生效：默认「每页 1 张幻灯片」= 改动前 LO 的页数口径；讲义每页 4 张、
    # 水平顺序（与用户截图里 PowerPoint 的「4 张水平放置的幻灯片」一致）。
    "ppt_layout": "slides",          # slides | handouts | notes | outline
    "ppt_slides_per_page": 4,        # 1 | 2 | 3 | 4 | 6 | 9（仅 layout=handouts）
    "ppt_handout_order": "horizontal",  # horizontal | vertical
    "ppt_handout_orientation": "auto",  # auto | portrait | landscape
    "ppt_frame_slides": False,       # 幻灯片加框（讲义/备注页/整页幻灯片）
    "ppt_print_hidden": False,       # 打印隐藏幻灯片
}

TASK_OPTION_FITS = ("none", "sheet", "cols", "rows")
TASK_OPTION_RANGES = ("active", "workbook", "ignore_area", "selection")
TASK_OPTION_PPT_LAYOUTS = ("slides", "handouts", "notes", "outline")
TASK_OPTION_PPT_SLIDES_PER_PAGE = (1, 2, 3, 4, 6, 9)
TASK_OPTION_PPT_ORDERS = ("horizontal", "vertical")
TASK_OPTION_PPT_ORIENTATIONS = ("auto", "portrait", "landscape")
# 与 converter.MD_ENGINES 同一份清单（那边是权威；这里之所以抄一份，是为了让
# printer_config 不反向依赖 converter —— 两边相等由 tests/verify_md_engine_options.py 钉住）
TASK_OPTION_MD_ENGINES = ("auto", "wkhtmltopdf", "browser", "pandoc")


def normalize_md_engine(value, allow_empty: bool = False) -> str:
    """Markdown 引擎归一：白名单之外一律退回 auto；allow_empty=True 时空串保持空串。

    `""`（未指定）与 `"auto"` 的语义不同：`PrintJob.md_engine == ""` 表示跟随全局默认
    task_options["md_engine"]，而 `"auto"` 是显式选择自动引擎。云端任务里旧的空值
    同样按「跟随本机默认」处理。
    """
    raw = str(value or "").strip().lower()
    if allow_empty and raw == "":
        return ""
    return raw if raw in TASK_OPTION_MD_ENGINES else "auto"


def effective_md_engine(job=None, task_options=None) -> str:
    """任务实际生效的 Markdown 引擎：任务自己的非空选择优先，否则全局默认（缺省 auto）。

    唯一口径 —— GUI 缓存读/写侧、ConvertWorker、PrintWorker 兜底转换都走这里，
    避免「缓存按 auto 存、打印按 browser 取」之类的漂移。
    """
    own = normalize_md_engine(getattr(job, "md_engine", "") if job is not None else "",
                              allow_empty=True)
    if own:
        return own
    opts = task_options if isinstance(task_options, dict) else {}
    return normalize_md_engine(opts.get("md_engine"), allow_empty=False)


def normalize_printer_color_mode(value) -> str:
    """单机默认颜色模式覆写归一：""（跟随全局）或 "grayscale" | "bw" | "color"。"""
    raw = str(value or "").strip().lower()
    return raw if raw in COLOR_MODES else ""


def effective_default_color_mode(task_options=None, profile=None) -> str:
    """新任务实际生效的默认颜色模式：本机档案覆写 > 全局默认任务参数 > grayscale。"""
    own = normalize_printer_color_mode(getattr(profile, "default_color_mode", "")) if profile is not None else ""
    if own:
        return own
    opts = task_options if isinstance(task_options, dict) else {}
    return normalize_color_mode(opts.get("color_mode", COLOR_MODE_DEFAULT))


def _choice_or_default(value, choices, default: str) -> str:
    """枚举字段归一：小写比较，不在白名单 → default（配置被手改也不炸）。"""
    raw = str(value or "").strip().lower()
    return raw if raw in choices else default


def _int_choice_or_default(value, choices, default: int) -> int:
    """整数枚举归一：转不了/不在白名单 → default。"""
    try:
        n = int(value)
    except (TypeError, ValueError):
        return int(default)
    return n if n in choices else int(default)


def _coerce_sheet_name(value) -> str:
    """工作表名归一：非字符串/空白 → ""（= 跟随文件上次保存的活动工作表）。

    为什么**不**做白名单校验（对照文件里现有哪些表）：配置可能被手改、文件也可能
    被用户改名/删表，此时"名字对不上"只能由引擎判定（回退活动工作表 + 记一条 warning）。
    若在这里把它悄悄抹成 ""，用户选了「明细」而文件里改名为「明细表」后，工具会安静地
    改打默认表 —— 页面照出、内容却是另一张表，这种静默错版正是最难发现的一类 bug。
    """
    if not isinstance(value, str):
        return ""
    # Excel 表名上限 31 字符；留到 120 只为容忍异常文件，绝不会截断合法的长表名
    # （真超 31 的 xlsx 本身就不合法）。上限的意义是别让配置串无限增长。
    return value.strip()[:120]


def _coerce_selection(value) -> str:
    """选定区域地址归一：去空白、规整逗号/感叹号两侧空格、限长；**不校验地址合法性**。

    合法性只有引擎（`xlsx_printer.is_selection_address`）和智能助手接口在写入时判得准；
    这里若把对不上的地址悄悄抹成 ""，用户会看到「选了选定区域却打了整张表」还不明原因。
    """
    if not isinstance(value, str):
        return ""
    text = value.strip()
    if not text:
        return ""
    text = ",".join(part.strip() for part in text.split(","))
    text = "!".join(part.strip() for part in text.split("!"))
    return text[:300]


def normalize_task_options(raw) -> dict:
    """把（可能残缺/被手改坏的）默认任务参数字典归一成**完整**一份并夹住取值范围。

    返回的必是所有键都在的 dict —— 上层（默认参数对话框、xlsx 面板、转换透传）都假定
    键齐；缺键补 DEFAULT_TASK_OPTIONS 的同名项。
    """
    src = raw if isinstance(raw, dict) else {}
    d = DEFAULT_TASK_OPTIONS
    return {
        "duplex": _choice_or_default(src.get("duplex"), ("on", "off"), d["duplex"]),
        # "" 是合法值（自动/按方向推导）；手改坏的值也回落成 ""（自动），
        # 绝不悄悄钉成某一种翻转轴 —— 那正是 2026-12-02 那次现场问题的形态。
        "duplex_mode": _choice_or_default(src.get("duplex_mode"),
                                          ("long-edge", "short-edge"), d["duplex_mode"]),
        "color_mode": normalize_color_mode(src.get("color_mode", d["color_mode"])),
        "collate": _bool_or_default(src.get("collate"), d["collate"]),
        "pages_per_sheet": normalize_pages_per_sheet(src.get("pages_per_sheet", d["pages_per_sheet"])),
        "paper": normalize_paper_size(src.get("paper")),
        "orientation": _choice_or_default(src.get("orientation"),
                                          ("portrait", "landscape"), d["orientation"]),
        "margin_top_cm": _coerce_num(src.get("margin_top_cm"), d["margin_top_cm"], 0.0, 20.0),
        "margin_bottom_cm": _coerce_num(src.get("margin_bottom_cm"),
                                        d["margin_bottom_cm"], 0.0, 20.0),
        "margin_left_cm": _coerce_num(src.get("margin_left_cm"), d["margin_left_cm"], 0.0, 20.0),
        "margin_right_cm": _coerce_num(src.get("margin_right_cm"),
                                       d["margin_right_cm"], 0.0, 20.0),
        "header_cm": _coerce_num(src.get("header_cm"), d["header_cm"], 0.0, 10.0),
        "footer_cm": _coerce_num(src.get("footer_cm"), d["footer_cm"], 0.0, 10.0),
        "center_h": _bool_or_default(src.get("center_h"), d["center_h"]),
        "center_v": _bool_or_default(src.get("center_v"), d["center_v"]),
        "fit": _choice_or_default(src.get("fit"), TASK_OPTION_FITS, d["fit"]),
        "scale": int(_coerce_num(src.get("scale"), d["scale"], 10.0, 400.0)),
        "print_range": _choice_or_default(src.get("print_range"), TASK_OPTION_RANGES,
                                          d["print_range"]),
        "selection": _coerce_selection(src.get("selection")),
        "worksheet": _coerce_sheet_name(src.get("worksheet")),
        "dpi": int(_coerce_num(src.get("dpi"), d["dpi"], 0.0, 1200.0)),
        "image_orientation": _choice_or_default(src.get("image_orientation"),
                                                ("auto", "landscape", "portrait"),
                                                d["image_orientation"]),
        "blank_tail": _bool_or_default(src.get("blank_tail"), d["blank_tail"]),
        "simplex_enabled": _bool_or_default(src.get("simplex_enabled"), d["simplex_enabled"]),
        "simplex_pages": str(src.get("simplex_pages") or "")[:200],
        "md_engine": _choice_or_default(src.get("md_engine"), TASK_OPTION_MD_ENGINES,
                                        d["md_engine"]),
        "ppt_layout": _choice_or_default(src.get("ppt_layout"), TASK_OPTION_PPT_LAYOUTS,
                                         d["ppt_layout"]),
        "ppt_slides_per_page": _int_choice_or_default(
            src.get("ppt_slides_per_page"), TASK_OPTION_PPT_SLIDES_PER_PAGE,
            d["ppt_slides_per_page"]),
        "ppt_handout_order": _choice_or_default(
            src.get("ppt_handout_order"), TASK_OPTION_PPT_ORDERS, d["ppt_handout_order"]),
        "ppt_handout_orientation": _choice_or_default(
            src.get("ppt_handout_orientation"), TASK_OPTION_PPT_ORIENTATIONS,
            d["ppt_handout_orientation"]),
        "ppt_frame_slides": _bool_or_default(src.get("ppt_frame_slides"),
                                             d["ppt_frame_slides"]),
        "ppt_print_hidden": _bool_or_default(src.get("ppt_print_hidden"),
                                             d["ppt_print_hidden"]),
    }


def _saved_task_options(raw) -> dict:
    """读盘用：保留原始存在的键（值先归一），不把缺项补成整份默认。

    保存端 `_apply_default_task_options` 只写与 DEFAULT_TASK_OPTIONS 不同的键，但旧版
    `from_dict` 会把非空差量整份归一后再落盘（恰好含 DEFAULT_TASK_OPTIONS 的全部键），
    把没配过的 xlsx 版式键扩散进配置。这里保持稀疏：否则只改过 duplex/DPI/空白页的
    配置一读回就像"配过 Excel 版式"，`resolve_xlsx_print_options` 会给所有表格强写
    一整份 PageSetup。

    旧版整份形态（键集合恰为全部出厂键）额外剥掉与默认同值的 **xlsx 版式键**，修掉已
    扩散到磁盘的配置；其它类型的默认项保留，PPT 等既有消费者的行为不变。稀疏形态里
    显式写下的版式键即使值等于默认也算"确实保存过"，原样保留。
    """
    if not isinstance(raw, dict) or not raw:
        return {}
    norm = normalize_task_options(raw)
    keep = [k for k in raw if k in norm]
    if set(keep) == set(DEFAULT_TASK_OPTIONS):
        keep = [k for k in keep
                if not (k in XLSX_OPTION_KEYS
                        and norm[k] == DEFAULT_TASK_OPTIONS.get(k))]
    return {k: norm[k] for k in keep}


def resolve_task_options(raw) -> dict:
    """配置里存的默认任务参数 → 完整一份（空/缺 = 内置默认）。

    注意它**不**表达"用户是否配置过"：那个判断请用 `PrinterConfig.task_options_customized()`
    —— 两者混用就会把"从未配置"误当成"用户选过默认值"，从而改变旧行为。
    """
    return normalize_task_options(raw if isinstance(raw, dict) else {})


def task_options_to_print_options(opts) -> dict:
    """默认任务参数 → xlsx 引擎的 print_options（键名与 task-5 契约逐字一致）。

    只挑 Excel PageSetup 认得的项：纸张/方向/四项页边距/页眉页脚/居中/缩放/打印范围；
    外加 `worksheet`（选哪张表——它不是 PageSetup 属性，而是导出前激活哪张表的依据，
    但同样由「表格版式」面板产出、同样进缓存键，所以一起放在这套键里）和 `selection`
    （「选定区域」的 A1 地址，引擎把它写进 PrintArea；同样进缓存键）。
    其余（duplex/dpi/图片方向/空白页…）不属于版式，不往里塞。
    """
    o = resolve_task_options(opts)
    return {
        "paper": o["paper"],
        "orientation": o["orientation"],
        "margin_top_cm": o["margin_top_cm"],
        "margin_bottom_cm": o["margin_bottom_cm"],
        "margin_left_cm": o["margin_left_cm"],
        "margin_right_cm": o["margin_right_cm"],
        "header_cm": o["header_cm"],
        "footer_cm": o["footer_cm"],
        "center_h": o["center_h"],
        "center_v": o["center_v"],
        "fit": o["fit"],
        "scale": o["scale"],
        "print_range": o["print_range"],
        "selection": o["selection"],
        "worksheet": o["worksheet"],
    }


def resolve_xlsx_print_options(default_task_options, job_options) -> dict | None:
    """任务级 xlsx 版式 → `print_options`；**None = 不传**（引擎走旧行为，不改版式）。

    优先级：任务自己存过的 `PrintJob.xlsx_options` > 全局「默认任务参数」> None。
    为什么最后要能返回 None：用户从没碰过这些设置时，Excel 出来的版式必须与改动前
    **逐像素一致**（老用户升级后不该发现"表格变样了"）；只有显式配过才接管版式。
    判据是**原始**默认差量里是否真的出现过 `XLSX_OPTION_KEYS` 里的键（任务 own 同理）——
    只改过 duplex/DPI/空白页的默认参数不算配过表格版式，归一补齐的默认键更不能冒充。
    """
    base = default_task_options if isinstance(default_task_options, dict) else {}
    own = job_options if isinstance(job_options, dict) else {}
    if not any(k in base for k in XLSX_OPTION_KEYS) \
            and not any(k in own for k in XLSX_OPTION_KEYS):
        return None
    merged = resolve_task_options(base)
    if own:
        merged.update(own)
    return task_options_to_print_options(merged)


# ── 演示文稿版式（2026-12）：任务级 > 全局「默认任务参数」 > None ──────────────
# 键名与 ppt_printer.DEFAULT_PRINT_OPTIONS 一致（引擎侧口径）；全局默认存在
# DEFAULT_TASK_OPTIONS 的 ppt_* 键里（与 xlsx 的全局版式共用同一个字典）。
PPT_OPTION_KEYS = ("layout", "slides_per_page", "handout_order",
                   "handout_orientation", "frame_slides", "print_hidden")


def _ppt_engine_to_task(opts) -> dict:
    """引擎口径（layout/slides_per_page/…）→ 全局默认字典口径（ppt_layout/…）。"""
    if not isinstance(opts, dict):
        return {}
    return {"ppt_" + k: v for k, v in opts.items() if k in PPT_OPTION_KEYS}


def _normalize_ppt_engine_options(opts) -> dict:
    """把一套（可能残缺/手改坏的）演示文稿版式归一成完整一份，键为引擎口径。"""
    norm = normalize_task_options(_ppt_engine_to_task(opts))
    return {k: norm["ppt_" + k] for k in PPT_OPTION_KEYS}


def task_options_to_ppt_options(opts) -> dict:
    """默认任务参数（或任何带 ppt_* 键的字典）→ ppt_printer 的 print_options（完整一份）。"""
    o = resolve_task_options(opts)
    return {k: o["ppt_" + k] for k in PPT_OPTION_KEYS}


def resolve_ppt_print_options(default_task_options, job_options) -> dict | None:
    """任务级演示文稿版式 → `print_options`；**None = 不传**（每页一张幻灯片）。

    优先级：任务自己的 `PrintJob.ppt_options` > 全局「默认任务参数」> None。
    两处都没配过 ⇒ None（缓存 key 与改动前逐字符相同，不白转一遍）。
    """
    base = default_task_options if isinstance(default_task_options, dict) else {}
    own = job_options if isinstance(job_options, dict) else {}
    if not own and not base:
        return None
    merged = task_options_to_ppt_options(base)
    if own:
        # 只覆盖任务自己**显式存了**的键（own 是稀疏的）—— 不能先归一成完整一套再
        # update，否则 own 里没写的 layout/张数会用内置默认把全局默认顶掉。
        for k in PPT_OPTION_KEYS:
            if k in own:
                merged[k] = own[k]
        merged = _normalize_ppt_engine_options(merged)
    return merged


def resolve_office_layout_options(file_path_or_ext, default_task_options,
                                  xlsx_options=None, ppt_options=None):
    """解析 Office 文件生效版式，返回 `(print_options, ppt_options)`。

    表格（.xls/.xlsx/.et）→ `(resolve_xlsx_print_options(...), None)`；
    演示文稿（.ppt/.pptx）→ `(None, resolve_ppt_print_options(...))`；
    其它格式 → `(None, None)`。

    云端页数分析（`cloud_client._analyze_and_report_page_count`）与打印兜底转换
    （`PrintWorker.run` 未命中缓存时）共用这一份解析，保证两边用同一套引擎/版式，
    页数计费与实际出纸不再错位。
    """
    s = str(file_path_or_ext or "").strip().lower()
    ext = s if s.startswith(".") else os.path.splitext(s)[1].lower()
    if ext in (".xls", ".xlsx", ".et"):
        return resolve_xlsx_print_options(default_task_options, xlsx_options), None
    if ext in (".ppt", ".pptx", ".dps"):
        return None, resolve_ppt_print_options(default_task_options, ppt_options)
    return None, None


# xlsx 引擎认得的版式键（与 task-5 契约一致；面板只写这一套，读配置时也只留这一套）。
# worksheet（选哪张工作表）是 2026-11-03 新加的第 14 个键；值为 "" 表示"跟随文件上次
# 保存的活动工作表"。selection（选定区域的 A1 地址）是 2026-11-06 重新加回的第 15 个键。
# 这两项的空值都会被 `xlsx_printer.options_signature` 剔掉，所以没选过表/区域的任务
# 缓存 key 与旧版逐字符相同，存量 PDF 缓存照常命中。
XLSX_OPTION_KEYS = (
    "paper", "orientation",
    "margin_top_cm", "margin_bottom_cm", "margin_left_cm", "margin_right_cm",
    "header_cm", "footer_cm", "center_h", "center_v",
    "fit", "scale", "print_range", "selection", "worksheet",
)


def _coerce_xlsx_options(value) -> dict:
    """PrintJob.xlsx_options 容错解析：空/非 dict → {}（= 跟随全局默认）。

    非空则**归一成完整一套**并只保留 XLSX_OPTION_KEYS —— 面板总是写全套，但配置可能被
    手改，给引擎的必须永远是干净、夹过范围的 15 个键。
    """
    if not isinstance(value, dict) or not value:
        return {}
    norm = normalize_task_options(value)
    return {k: norm[k] for k in XLSX_OPTION_KEYS}


def _coerce_ppt_options(value) -> dict:
    """PrintJob.ppt_options 容错解析：空/非 dict → {}（= 跟随全局默认）。

    非空则归一成完整一套（PPT_OPTION_KEYS），未知键/坏值一律丢弃/回退默认。
    """
    if not isinstance(value, dict) or not value:
        return {}
    return _normalize_ppt_engine_options(value)


def _font_names(value) -> list[str]:
    """PrintJob 的三个字体名列表容错解析：只留非空、**含可见字符**的字符串，最多 20 个。

    2026-12-03 现场：`w:rFonts` 被写成 `"ˎ̥"`（U+02CE + U+0325，纯组合附加符号）⇒ 详情窗里
    是一条空白条目、还被上报成了云端字体需求。解析侧已不再产出这种名字，但**修复前落盘的
    `print_config.json` 里可能还留着**，读回来时必须丢掉，否则重启后界面照样空白。
    """
    return [str(x) for x in (value or [])
            if isinstance(x, str) and x.strip() and font_check.has_visible_text(x)][:20]


# ── 第 1 趟耗时预估（两参数线性模型 T(n) ≈ a + b·n）────────────────────────────
# 翻纸窗要显示"第 1 趟已经打了多久 / 预计多久"，超时变色当预警（缺纸/卡纸/打印机睡了）。
# a = 唤醒 + 首页出纸的固定开销；b = 每张纸走纸+成像。真实打印每次自动采样（零额外用纸），
# 越用越准；样本不足时退化为"仅识别斜率"，仍比"总时长 ÷ 页数"稳（见 fit_print_speed）。
DEFAULT_STARTUP_SEC = 8.0     # 唤醒 + 首页出纸（冷机可能多 10~20s，颜色阈值留了 30s 宽容带）
DEFAULT_PER_PAGE_SEC = 3.5    # 每张纸走纸+成像
SPEED_SAMPLES_MAX = 20        # 档案里最多保留这么多样本（越近越能代表当前状态）

# ── 速度样本的**物理可信度**（2026-10-19）──────────────────────────────────────
# 起因：换原生 1:1 渲染策略后，主机型打印机（LaserJet 1020）**只回报「数据送进端口」，
# 不回报「纸打完」** —— 第 1 趟的"实测"从 60~70 秒塌到 1~2 秒（实测 16 张纸 2.1 秒）。
# 这类样本一旦入库，两参数拟合立刻反向（16 张比 3 张还快）⇒ 预估塌到 10 秒以内，
# 「等到预估时刻再翻纸」的闸门就形同虚设（见 gui.ManualDuplexDialog.flip_gate_at）。
# 这里按**物理下限**筛：任何 A4 机单张走纸都不可能快于 ~0.8 秒（60ppm 是市面上的顶级），
# 首张更不可能短于 2 秒（唤醒 + 引擎就绪 + 首页）。快于这个下限的"实测"必然是假数据。
SPEED_SAMPLE_MIN_FIRST_SEC = 2.0      # 第一张纸的物理下限（含唤醒/引擎就绪）
SPEED_SAMPLE_MIN_PER_SHEET_SEC = 0.8  # 之后每张纸的物理下限（走纸 + 成像）


def _clamp(value: float, low: float, high: float) -> float:
    return max(low, min(high, value))


def speed_sample_plausible(sheets, seconds) -> bool:
    """(张数, 秒数) 是否**物理上可能**。

    不可能的一定是"打印机提前回报"的假数据（它只回报开始打印），不能拿来学习、也不能
    拿来冻结界面计时。下限：首张 ≥2s、其后每张 ≥0.8s（见上面的常量注释）。"""
    try:
        n, t = int(sheets), float(seconds)
    except (TypeError, ValueError):
        return False
    if n < 1 or t <= 0.5 or t > 3600:
        return False
    return t >= SPEED_SAMPLE_MIN_FIRST_SEC + SPEED_SAMPLE_MIN_PER_SHEET_SEC * (n - 1)


def usable_speed_samples(samples) -> list[tuple[float, float]]:
    """筛出物理上可信的样本（拟合与「基于最近 N 次实测」的口径都走它）。

    旧样本（换渲染策略之前采的、或换策略后塌成 1~2 秒的）留在档案里也无害：
    拟合与文案都只认这里筛出来的。"""
    pts: list[tuple[float, float]] = []
    for s in (samples if isinstance(samples, (list, tuple)) else []):
        try:
            n, t = float(s[0]), float(s[1])
        except (TypeError, ValueError, IndexError):
            continue
        if speed_sample_plausible(n, t):
            pts.append((n, t))
    return pts


def format_duration(seconds: float) -> str:
    """耗时 → 'MM:SS'；满 1 小时 → 'H:MM:SS'。负数/非法值 → '00:00'。"""
    try:
        s = int(max(0.0, float(seconds)))
    except (TypeError, ValueError):
        s = 0
    h, rem = divmod(s, 3600)
    m, sec = divmod(rem, 60)
    return f"{h}:{m:02d}:{sec:02d}" if h else f"{m:02d}:{sec:02d}"


def _coerce_num(value, default: float, lo: float | None = None,
                hi: float | None = None) -> float:
    """把配置里的数转成 float 并夹进 [lo, hi]；坏值/None 一律回落 default。

    用在「人工覆盖」类字段上：老配置里没有这些键（default 生效）、手改成垃圾值（回默认）、
    手改成 0/负数（按 lo 夹住 —— 0 对 speed_manual_* 有"自动"的含义，由调用方解释）。"""
    try:
        v = float(value)
    except (TypeError, ValueError):
        return float(default)
    if v != v:                      # NaN
        return float(default)
    if lo is not None and v < lo:
        v = lo
    if hi is not None and v > hi:
        v = hi
    return v


def _coerce_speed_samples(value) -> list:
    """容错解析速度样本：旧档案没这字段 / 手工改坏 / null 都要能活（坏项丢掉，不炸）。"""
    out: list = []
    for item in (value if isinstance(value, (list, tuple)) else []):
        try:
            n, t = int(item[0]), float(item[1])
        except (TypeError, ValueError, IndexError):
            continue
        if 1 <= n <= 10000 and 0.5 < t <= 3600:
            out.append([n, round(t, 1)])
    return out[-SPEED_SAMPLES_MAX:]


def _coerce_stack_capacity(value) -> int:
    """攒批出纸槽容量阈值容错（缺键/坏值 → duplex_stack 的默认值）。

    阈值语义与 clamp 边界只在 duplex_stack 里定义一处，这里不复制常量。"""
    import duplex_stack
    return duplex_stack.clamp_capacity(value)


def _coerce_stack_warn(value) -> int:
    """攒批第 2 趟等待预警阈值容错（只预警、不自动跳过）。"""
    import duplex_stack
    return duplex_stack.clamp_warn_after(value)


def fit_print_speed(samples) -> tuple[float, float]:
    """[(张数, 秒数), ...] → (a 启动开销, b 每张纸耗时)，供 T(n) ≈ a + b·n 预估。

    为什么是两参数：打印机出纸不是匀速的 —— **唤醒 + 首页出纸**是固定开销，之后每张纸才是
    线性成本。只按"总时长 ÷ 页数"算斜率的话，打 1 页会低估（固定开销被摊薄到 10 页上）、
    打 50 页会高估（固定开销被重复计入 50 次）。

    样本 ≥2 种页数 → 最小二乘拟合两点；只有一种页数 → 启动取默认值、只识别斜率（中位数抗离群）；
    没样本 → 全用默认值。结果钳制在合理区间，避免卡纸/操作员中途离开这类异常把预估带飞。

    2026-10-19 补两道闸（见 SPEED_SAMPLE_MIN_* 的注释）：
      · **物理上不可能的样本先丢掉**（打印机只回报"开始打印"，1 张 1.3 秒 / 16 张 2.1 秒
        这种"实测"是假数据）—— 它们会把斜率带成负数；
      · 只剩"1 张纸"这一种页数时**退回默认模型**：1 张的耗时里 a（启动）与 b（每张）
        完全纠缠在一起，旧公式硬把 (t − 默认启动) 当斜率，(1 张, 20.7s) 会被读成
        12.7 s/张 ⇒ 16 张开出 211 秒的荒唐预估。"""
    pts = usable_speed_samples(samples)
    if not pts:
        return DEFAULT_STARTUP_SEC, DEFAULT_PER_PAGE_SEC

    a, b = DEFAULT_STARTUP_SEC, DEFAULT_PER_PAGE_SEC
    counts = {round(n) for n, _ in pts}
    if len(counts) >= 2:
        k = len(pts)
        sx = sum(n for n, _ in pts)
        sy = sum(t for _, t in pts)
        sxx = sum(n * n for n, _ in pts)
        sxy = sum(n * t for n, t in pts)
        den = k * sxx - sx * sx
        if abs(den) > 1e-9:
            b = (k * sxy - sx * sy) / den
            a = (sy - b * sx) / k
    elif counts == {1}:
        pass                     # 只有 1 张：分不开 a 与 b，保持默认（理由见 docstring）
    else:
        n0 = float(next(iter(counts)))
        med = sorted(t for _, t in pts)[len(pts) // 2]
        b = (med - DEFAULT_STARTUP_SEC) / max(1.0, n0)
    return _clamp(a, 0.0, 120.0), _clamp(b, 0.2, 60.0)


@dataclass
class PrinterProfile:
    """单台打印机的**能力 + 手动双面实测参数**（按打印队列名索引，存在 print_config.json）。

    为什么要有它：双面能力与纸路径是**具体机型**的属性，而同一台电脑可能装多台打印机；
    2026-10 HP LaserJet 1020 实机实测证明了三点（都写进这里的默认值）：
      · 它的驱动 `DC_DUPLEX=1` 且接受 `Duplex=2` —— **自动探测会虚报支持**（那"双面能力"
        其实来自驱动的手动双面功能），所以必须有"人工确认"这一层，且**人工结论不被探测覆盖**；
      · "整叠不改变方向搬回"⇒ 第 2 趟必须逆序（reverse_second=True）；
      · 纸路径把第 2 趟的内容整体转了 180°，必须补偿（second_rotate_180=True），
        否则第 2 面的文字倒置；
      · 取 first="odd"：成品叠最上面是第 1 页（first="even" 观感反过来，配对同样正确）。

    键是**打印队列名**：队列改名会被当成新机器重新校准 —— 可接受（总比把两台机器的参数混在一起好）。
    """

    auto_duplex: bool | None = None       # True=支持自动双面 / False=不支持 / None=未确认
    capability_source: str = ""           # "manual"(人工确认) | "probe"(自动探测) | ""
    manual_duplex: bool = False           # 是否走"程序自己分两趟 + 人工翻纸"
    first: str = "odd"                    # 第 1 趟打哪一面：'odd'（默认）| 'even'（镜像）
    reverse_second: bool = True           # 第 2 趟逆序（整叠原样放回）
    second_rotate_180: bool = True        # 第 2 趟内容旋转 180°（补偿纸路径翻转）
    verified_at: str = ""                 # 实机校准完成时间（空 = 没校准过）
    verified_by: str = ""                 # 校准/确认者（成员姓名）
    note: str = ""
    # 第 1 趟耗时样本 [[张数, 秒数], ...]：每次真实打印自动采样（零额外用纸），
    # 供翻纸窗显示"预计多久 / 超时变色"，见 fit_print_speed。
    speed_samples: list = field(default_factory=list)
    # ── 攒批模式（多任务合并翻纸）的机型参数（2026-10）──
    # 出纸槽能堆多少张纸：HP LaserJet 1020 规格 up to 100 张（face down），
    # 默认 90 留安全余量。到阈值就禁止再收新单入叠（见 duplex_stack.DuplexStack.admit）。
    stack_capacity: int = 90
    # 第 2 趟等待多久开始变红预警（秒）。只预警、**不自动跳过**
    # （第 2 趟要人把纸叠搬回进纸盒，程序不可能自动补）。
    stack_warn_after_sec: int = 1800
    # ── 第 1 趟耗时模型的人工覆盖（2026-10-20 用户要求）──
    # 「启动/预热」和「每张纸」两个分量在有些机器上量不准（驱动的完成回报早于实机出纸），
    # 允许人工填写：0 = 该分量仍用自动学习值。
    speed_manual_a: float = 0.0
    speed_manual_b: float = 0.0
    # ── 「▶ 继续打第 2 趟」的放行策略（2026-10-20 用户要求，替换旧的"预估 −5 秒"）──
    # 放行时刻 = 第 1 趟预估 × gate_ratio + flip_ready_sec
    # 旧口径固定提前 5 秒，纸越多预估误差越大 ⇒ 比例放行更贴合现场（两者都可调）。
    # flip_ready_sec = 「人工翻页准备时间」：第 1 趟出完后还要给操作员留多久才允许翻纸。
    gate_ratio: float = 0.5
    flip_ready_sec: float = 0.0
    # ── 横向页铺满纸张（2026-10-27 现场）──
    # 纵向纸打横向页时，等比缩放只占纸张 49%（LJ1020 实测 4736×3349 / 4736×6824），
    # 现场读成"横向文件打出来是竖着的"。开=整页转 90° 铺满（与 Word/Adobe 自动旋转同效），
    # 读者把纸横过来看。纸真的横着进纸的机器可关掉（否则会转错方向）。
    landscape_fill: bool = True
    # ── 下一单出纸闸门（2026-12-01，Phase 4）──
    # 自动双面机型：上一单可能还在出纸、纸还在纸路上，这时再发下一单的 PDF，
    # 驱动会把它当「同一个作业接着打」，纸从中间开始吐 ⇒ 序列错、夹带、用户以为丢纸。
    # 开 = 下一次「开始打印」前先确认上一单真的出完了。
    # `auto_duplex is True` 的机型**强制开启**（没有"我确定上一单出完了"以外的出路，
    # 但操作员可以在弹窗上点「确定」立刻放行）——见 `gate_effective()`。
    next_order_gate: bool = False
    # 彩色打印能力：True=彩色机 / False=黑白机 / None=自动探测（由 pdf_printer 探测）
    supports_color: bool | None = None
    # 本机默认颜色模式覆写：""=跟随全局默认 | "grayscale" | "bw" | "color"
    default_color_mode: str = ""

    _FIELDS = ("auto_duplex", "capability_source", "manual_duplex", "first",
               "reverse_second", "second_rotate_180", "verified_at", "verified_by", "note",
               "speed_samples", "stack_capacity", "stack_warn_after_sec",
               "speed_manual_a", "speed_manual_b", "gate_ratio", "flip_ready_sec",
               "landscape_fill", "next_order_gate", "supports_color", "default_color_mode")

    def to_dict(self) -> dict:
        return {k: getattr(self, k) for k in self._FIELDS}

    @classmethod
    def from_dict(cls, data: dict | None) -> "PrinterProfile":
        d = data or {}
        first = str(d.get("first", "odd")).lower()
        return cls(
            auto_duplex=(d.get("auto_duplex") if isinstance(d.get("auto_duplex"), bool) else None),
            capability_source=str(d.get("capability_source", "") or ""),
            manual_duplex=_bool_or_default(d.get("manual_duplex"), False),
            first=(first if first in ("odd", "even") else "odd"),
            reverse_second=_bool_or_default(d.get("reverse_second"), True),
            second_rotate_180=_bool_or_default(d.get("second_rotate_180"), True),
            verified_at=str(d.get("verified_at", "") or ""),
            verified_by=str(d.get("verified_by", "") or ""),
            note=str(d.get("note", "") or ""),
            speed_samples=_coerce_speed_samples(d.get("speed_samples")),
            stack_capacity=_coerce_stack_capacity(d.get("stack_capacity")),
            stack_warn_after_sec=_coerce_stack_warn(d.get("stack_warn_after_sec")),
            speed_manual_a=_coerce_num(d.get("speed_manual_a"), 0.0, 0.0, 3600.0),
            speed_manual_b=_coerce_num(d.get("speed_manual_b"), 0.0, 0.0, 600.0),
            gate_ratio=_coerce_num(d.get("gate_ratio"), 0.5, 0.0, 1.0),
            flip_ready_sec=_coerce_num(d.get("flip_ready_sec"), 0.0, 0.0, 3600.0),
            landscape_fill=_bool_or_default(d.get("landscape_fill"), True),
            next_order_gate=_bool_or_default(d.get("next_order_gate"), False),
            supports_color=(d.get("supports_color") if isinstance(d.get("supports_color"), bool) else None),
            default_color_mode=normalize_printer_color_mode(d.get("default_color_mode")),
        )

    def apply(self, **fields) -> "PrinterProfile":
        """只更新给定字段（未知字段名直接报错，避免拼错键却静默无效）。"""
        unknown = [k for k in fields if k not in self._FIELDS]
        if unknown:
            raise ValueError(f"PrinterProfile 没有这些字段: {unknown}")
        for k, v in fields.items():
            setattr(self, k, v)
        return self

    def apply_probe(self, auto_duplex: bool | None, note: str = "") -> bool:
        """写入**自动探测**结论；已人工确认过的不覆盖（返回 False）。

        与后端 devices.json 的能力规则保持一致：manual > probe > unknown。"""
        if self.capability_source == "manual":
            return False
        self.auto_duplex = auto_duplex
        self.capability_source = "probe"
        if note:
            self.note = note
        return True

    @property
    def is_verified(self) -> bool:
        """是否做过实机校准（有校准时间 = 人工盖过章）。"""
        return bool(self.verified_at)

    @property
    def needs_manual_duplex(self) -> bool:
        """是否必须走手动双面（人工确认不支持自动双面）。未确认(None)不算——交给上层提示。"""
        return self.auto_duplex is False

    @property
    def auto_duplex_enabled(self) -> bool:
        """是否**确信**这台机器会自己翻面（人工确认 True 或探测 True 且没被人工否掉）。"""
        return self.auto_duplex is True

    def gate_effective(self) -> bool:
        """「下一单出纸闸门」实际生效吗。

        自动双面机型**强制生效**：它才是"上一单可能还在纸路上"的那种机器（人工翻纸机型
        本来就得等操作员搬纸，天然有闸门）。开关只对手动机型有意义。
        """
        return bool(self.next_order_gate or self.auto_duplex_enabled)

    def summary(self) -> str:
        cap = {True: "支持自动双面", False: "不支持自动双面（需人工翻纸）", None: "能力未确认"}[
            self.auto_duplex if isinstance(self.auto_duplex, bool) else None]
        src = {"manual": " · 人工确认", "probe": " · 自动探测"}.get(self.capability_source, "")
        if self.auto_duplex is False:
            cap += (f" · 手动双面: {self.first}/"
                    f"{'逆序' if self.reverse_second else '正序'}/"
                    f"{'180°补偿' if self.second_rotate_180 else '不旋转'}")
        if self.verified_at:
            cap += f" · 校准于 {self.verified_at}" + (f"（{self.verified_by}）" if self.verified_by else "")
        else:
            cap += " · 未校准"
        return cap + src

    # ── 第 1 趟耗时预估（两参数线性模型，现场反馈：翻纸窗要显示"打了多久 / 预计多久"）──

    def speed_fit(self) -> tuple[float, float]:
        """本机档案的 (启动开销 a, 每张纸耗时 b)；无样本时给保守默认值。

        人工覆盖（speed_manual_a / speed_manual_b）优先：>0 就以它为准，0 表示该分量
        仍用自动学习的拟合值 —— 驱动/打印机量不准的分量（预热）靠人工填正。"""
        a, b = fit_print_speed(self.speed_samples)
        ma = float(self.speed_manual_a or 0.0)
        mb = float(self.speed_manual_b or 0.0)
        if ma > 0:
            a = ma
        if mb > 0:
            b = mb
        return a, b

    @property
    def speed_is_manual(self) -> bool:
        return bool((self.speed_manual_a or 0) > 0 or (self.speed_manual_b or 0) > 0)

    def gate_unlock_seconds(self, estimate: float) -> float:
        """「▶ 继续打第 2 趟」在第 1 趟第几秒放行（未做最小闸门裁剪，见 dialog 侧）。"""
        est = float(estimate or 0.0)
        if est <= 0:
            return 0.0
        try:
            ratio = float(self.gate_ratio)
        except (TypeError, ValueError):
            ratio = 0.5
        ratio = min(max(ratio, 0.0), 1.0)
        extra = max(0.0, float(self.flip_ready_sec or 0.0))
        return est * ratio + extra

    def estimate_first_pass(self, sheets: int) -> float:
        """第 1 趟预估秒数。sheets = 第 1 趟**槽位数**（含空白占位页：空白页也要走纸）。"""
        a, b = self.speed_fit()
        return max(1.0, a + b * max(0, int(sheets or 0)))

    def add_speed_sample(self, sheets: int, seconds: float) -> bool:
        """记一笔第 1 趟实测（真实打印自动采样 / 测速校准）。异常样本直接丢弃。

        "异常"包含**物理上不可能**的：主机型打印机只回报"开始打印"就返回，换原生渲染策略后
        16 张纸的"实测"可能只有 2 秒 —— 写进去会把预估带塌、连带「等到预估时刻再翻纸」的
        安全闸门一起失效（见 speed_sample_plausible）。"""
        try:
            n, t = int(sheets), float(seconds)
        except (TypeError, ValueError):
            return False
        if not speed_sample_plausible(n, t):
            return False
        self.speed_samples = (list(self.speed_samples or []) + [[n, round(t, 1)]])[-SPEED_SAMPLES_MAX:]
        return True

    def speed_summary(self) -> str:
        """给 UI 显示预估可信度用的一句话。"""
        a, b = self.speed_fit()
        used = len(usable_speed_samples(self.speed_samples))
        dropped = max(0, len(self.speed_samples or []) - used)
        base = f"启动 ≈{a:.0f}s + 每张 ≈{b:.1f}s"
        if self.speed_is_manual:
            base += "（含手动覆盖）"
        if used:
            txt = f"{base} · 基于最近 {used} 次实测"
        else:
            txt = f"{base}（出厂默认值，尚无实测样本）"
        if dropped:
            # 别把"档案里有 N 条"说成"预估基于 N 条"：被物理下限筛掉的那些没参与拟合
            txt += f"（已忽略 {dropped} 条不可信样本）"
        return txt


def _default_config_path() -> str:
    from paths import config_path
    return config_path()


# ════════════════════════════════════════════════════════════════════
# 打印机档案独立存储（能力不可被配置重写静默清空，2026-10 现场事故）
# ════════════════════════════════════════════════════════════════════
# 事故与根因见模块顶部 docstring。要点只有一条：**内存里没有档案 ≠ 要删档案**
# —— 旧版客户端不认识这个字段，一次整体落盘就会把能力事实抹掉。
#
# 文件形态（权威存储）：
#   {"version": 1, "profiles": {"<打印队列名>": {<PrinterProfile.to_dict()>}, ...}}
# 位置：与传入的 print_config.json **同目录、固定文件名**（见 _profiles_path_for）。

PRINTER_PROFILES_FILENAME = "printer_profiles.json"   # 必须与 paths.PRINTER_PROFILES_FILENAME 一致
PRINTER_PROFILES_VERSION = 1


def _profiles_path_for(config_path: str) -> str:
    """由**调用方传入的 config 路径**推导独立档案文件（同目录、固定文件名）。

    刻意不调用 paths.printer_profiles_path()：那个函数回的是正式运行时的
    %APPDATA%\\HN打印工具\\printer_profiles.json 绝对路径。测试/沙箱传临时配置路径时，
    档案必须落在临时目录内 —— 否则一次验收就写进真实用户档案（本任务最大风险点）。
    正式运行时两者推导结果相同（config_path() 也在 %APPDATA%\\HN打印工具\\ 下）。
    """
    folder = os.path.dirname(os.path.abspath(config_path or "")) or "."
    return os.path.join(folder, PRINTER_PROFILES_FILENAME)


def _read_profiles_store(path: str) -> tuple[dict[str, PrinterProfile], bool]:
    """读独立档案文件 → (档案字典, 文件是否健康可读)。

    不存在 / 解析失败 / **有 `profiles` 键但值不是 dict（写一半/被写坏）** 一律返回
    空档案 + False（**档案文件坏掉绝不能让程序启动失败**：它是能力事实，不是启动必需的
    配置）。调用方据 healthy 决定是否迁移/自愈。
    唯一放过的"不健康"形态是**没有 profiles 外壳的扁平旧格式** `{队列名: 档案}`（手工
    写的诊断文件），按扁平解析并视为健康。
    """
    try:
        with open(path, "r", encoding="utf-8") as f:
            data = json.load(f)
    except FileNotFoundError:
        return {}, False
    except (json.JSONDecodeError, OSError, ValueError, TypeError) as e:
        logger.warning(f"打印机档案文件读取失败（按空档案处理，不影响启动）: {path}: {e}")
        return {}, False
    if not isinstance(data, dict):
        return {}, False
    raw = data.get("profiles")
    if "profiles" in data and not isinstance(raw, dict):
        # 有 "profiles" 键但值不是 dict（写一半/被写坏）→ 空档案 + 不健康：让 load 侧
        # 按"缺文件"处理，从 print_config.json 的镜像迁移 + 自愈（否则这份坏文件既不
        # 提供档案、又挡住自愈，得等下一次 save 才被重写）。
        logger.warning(f"打印机档案文件结构不对（按空档案处理，不影响启动）: {path}")
        return {}, False
    if not isinstance(raw, dict):
        raw = data
    profiles = {str(k): PrinterProfile.from_dict(v) for k, v in raw.items() if isinstance(v, dict)}
    return profiles, True


def _write_profiles_store(path: str, profiles: dict[str, PrinterProfile]) -> None:
    """原子写独立档案文件（同目录临时文件 + os.replace，防写一半损坏）。"""
    folder = os.path.dirname(path) or "."
    os.makedirs(folder, exist_ok=True)
    payload = {
        "version": PRINTER_PROFILES_VERSION,
        "profiles": {str(k): (v.to_dict() if isinstance(v, PrinterProfile)
                              else PrinterProfile.from_dict(v).to_dict())
                     for k, v in (profiles or {}).items()},
    }
    fd, tmp_path = tempfile.mkstemp(dir=folder, suffix=".tmp")
    try:
        with os.fdopen(fd, "w", encoding="utf-8") as f:
            json.dump(payload, f, ensure_ascii=False, indent=2)
        os.replace(tmp_path, path)
    except Exception:
        try:
            os.remove(tmp_path)
        except OSError:
            pass
        raise


def _merge_profiles_on_load(cfg: "PrinterConfig", config_path: str) -> None:
    """load 时合并档案：同键独立文件优先；旧配置里有档案而独立文件缺失/损坏 → 迁移。

    兼容口径：print_config.json 里的 printer_profiles 是**旧位置**（也可能是镜像）。
    独立文件里没有的键仍从旧位置取（升级后第一次 load、或独立文件被误删时靠它兜底）；
    两边都有的键以独立文件为准（它是权威存储）。
    迁移是幂等的：写完一次后独立文件健康 ⇒ 后续 load 不再写盘
    （tests/verify_printer_profile_store.py ① 用调用计数钉住）。
    """
    profiles_path = _profiles_path_for(config_path)
    legacy = dict(cfg.printer_profiles or {})
    stored, healthy = _read_profiles_store(profiles_path)
    merged = dict(legacy)
    merged.update(stored)          # 同键：独立文件（权威）覆盖旧配置镜像
    cfg.printer_profiles = merged
    if legacy and not healthy:
        try:
            _write_profiles_store(profiles_path, merged)
            logger.info(f"打印机档案迁移到独立存储: {len(merged)} 条 → {profiles_path}")
        except OSError as e:
            # 迁移失败不影响本次启动：内存里已有合并结果，下次 save/load 会重试
            logger.warning(f"打印机档案迁移落盘失败（下次会重试）: {e}")


def _sync_profiles_store(config_path: str, memory_profiles: dict[str, PrinterProfile]) -> None:
    """save 时把「内存档案 ∪ 磁盘已有档案（内存同键优先）」写进独立文件。

    **永不清空**：内存为空只是"这个配置对象没加载到档案"，绝不等于"档案该删"。
    磁盘上有的键一律保留（旧版客户端/过期内存保存时靠这条不被带走）；
    同键冲突取内存值（调用方刚更新的那份最新，例如校准工具/GUI 的写入）。
    内存与磁盘都没有档案且文件不存在 → 不凭空造空文件；文件存在（哪怕损坏）→ 写空结构自愈。
    """
    profiles_path = _profiles_path_for(config_path)
    disk, _healthy = _read_profiles_store(profiles_path)
    merged = dict(disk)
    for k, v in (memory_profiles or {}).items():
        if isinstance(v, PrinterProfile):
            merged[str(k)] = v
    if not merged and not os.path.exists(profiles_path):
        return
    _write_profiles_store(profiles_path, merged)


def update_user_printer_profile(printer_name: str, path: str = "", **fields) -> PrinterProfile:
    """读-改-写**用户配置**里某台打印机的档案（校准工具 / GUI 共用入口）。

    path 传空串 → 用 paths.config_path()（%APPDATA%\\HN打印工具\\print_config.json）。
    遇到未知字段名会抛 ValueError（宁可在调用点炸，也别静默不生效）。
    """
    path = path or _default_config_path()
    cfg = PrinterConfig.load(path)
    prof = cfg.update_profile(printer_name, **fields)
    cfg.save(path)
    return prof


def load_user_printer_profile(printer_name: str = "", path: str = "") -> PrinterProfile:
    """读取某台打印机的档案（读不到返回默认档案，不写盘）。"""
    return PrinterConfig.load(path or _default_config_path()).get_profile(printer_name)


@dataclass
class PrinterConfig:
    """
    打印机配置数据类。

    JSON 结构示例:
    {
      "printer_name": "HP LaserJet MFP M232-M237",
      "duplex_mode": "long-edge",
      "keep_temp_pdf": false,
      "tabs": {
        "1": [
          {
            "file_path": "C:/docs/report.docx",
            "copies": 2,
            "duplex": "on",
            "duplex_mode": "long-edge",
            "page_range": "1-5",
            "engine": "word"
          }
        ],
        "2": []
      },
      "active_tab": "1"
    }
    """
    printer_name: str = ""
    duplex_mode: str = "long-edge"    # 'simplex' | 'long-edge' | 'short-edge'
    render_dpi: int = 0               # 全局默认渲染 DPI；0 = 自动（设备原生 1:1，零重采样，推荐）
    dpi_auto_migrated: bool = True    # 一次性迁移标记：旧版默认 400 → 自动 0（见 load）
    # 一次性迁移标记：旧版「默认任务参数」整份落盘，"duplex_mode":"long-edge" 与出厂默认
    # 同值 ⇒ 分不清「从没动过」和「显式选过长边」，一律改回自动（按页面方向推导）。
    task_options_duplex_auto_migrated: bool = True
    keep_temp_pdf: bool = False
    # S2-03：Office 转换沙箱（默认 False）。开启后本地 .doc/.docx 的 Word/WPS COM 转换
    # 改到 Job Object 隔离 worker 执行（office_sandbox.py）；失败/超时拒转，不回退。
    # 默认关闭：需先在真机（Word/WPS/LibreOffice）验证通过再启用。
    conversion_sandbox: bool = False
    # 2026-10-26 晚：不再有「云端 Word 转换引擎」设备级配置项 —— 放行规则是隐式的
    # （管理员自打 + 管理员上传 ⇒ 允许 Word/WPS COM；顾客内容永远强制 LibreOffice），
    # 判定本体见模块级 cloud_word_com_allowed()。旧配置里残留的 cloud_word_engine
    # 字段会在下次保存时自然消失（from_dict 不读、to_dict 不写）。
    simplex_price: float = 0.2
    duplex_price: float = 0.3
    color_simplex_price: float = 0.4
    color_duplex_price: float = 0.6
    last_dir: str = ""
    # ---- 附加服务 ----
    delivery_enabled: bool = False          # 是否派送
    delivery_location: str = "1号楼北楼"    # 当前选中的派送地点
    delivery_percentages: dict[str, float] = field(default_factory=lambda: {
        "1号楼北楼": 0.0,
        "1号楼南楼": 5.0,
        "图书馆": 10.0,
        "教学楼E/F": 25.0,
        "女生宿舍": 10.0,
    })  # 百分比（派送费 = 纸张费用 × 百分比/100）
    urgency: str = "低"                     # 当前紧急程度
    urgency_prices: dict[str, float] = field(default_factory=lambda: {
        "低": 0.0,
        "中": 0.08,
        "高": 0.15,
    })
    cover_page: bool = False                # 是否打印首页信息
    cover_page_price: float = 0.10          # 首页信息单价
    pickup_address: str = "1号楼202宿舍"    # 自取地址
    last_order_number: int = 0              # 订单号计数器
    # 订单归属（v24）：管理员姓名列表，供标签页订单归属下拉选择
    # v4.2：不再预置占位名；成员名单由收支统计成员管理同步（云端/本地），空列表=无成员
    admin_names: list[str] = field(default_factory=list)
    # ---- 云端配置 ----
    cloud_enabled: bool = False             # 是否启用云端连接
    cloud_api_url: str = "https://your-server.com"   # 云端 API 地址（替换为你自己的服务器）
    cloud_ws_url: str = "wss://your-server.com"     # WebSocket 地址（替换为你自己的服务器）
    cloud_token: str = ""                   # 打印机客户端认证 token（全局迁移 token）
    # S1-01：本机专用 token（启动时用全局 token 自签，优先于 cloud_token 使用；可与全局 token
    # 分开吊销/回退 —— 它失效时客户端会自动回退 cloud_token 并重新自签一次）
    cloud_device_token: str = ""
    cloud_auto_accept: bool = False         # 是否自动接受云端任务（false=手动确认）
    # v5.22：启用接单（多设备共连服务器时，仅启用接单的设备接收订单；同一时间唯一接管者）
    cloud_take_orders: bool = False         # 是否启用接单（保存后由云端设置对话框同步到后端）
    # 2026-12：后台云端转换服务（页数分析/COM 转换）与「是否接打印单」解耦：
    # 关掉接单或处于暂停时段，仍可在后台接收管理员文档转换请求。老配置没有该键 ⇒ 开。
    cloud_convert_worker: bool = True
    # 2026-12：暂停接单时间段配置（结构见 order_schedule.py）。空 dict = 无定时规则。
    cloud_order_schedule: dict = field(default_factory=dict)
    # v5.23：本设备所有者（收支清算「授权」页绑定的成员姓名，由后端 printer_state 推送同步缓存）。
    # 新建标签页时作为默认订单归属者；未绑定/离线时为空串，回退现有「落到第一个成员」逻辑。
    cloud_owner_name: str = ""
    # 云端字体库（2026-11-29，默认关）：自动把「云端缺的、本机装着的用户字体」在后台补传；
    # 缺字体时自动从云端装。两项都默认关 —— 上传涉及字体授权，自动安装可能装到商业字体。
    cloud_font_auto_upload: bool = False
    cloud_font_auto_install: bool = False
    # ---- 标签页任务（v6+）----
    # 每个标签页独立存储任务列表，key 为 "1", "2", "3" ...
    # 兼容旧格式：如果 JSON 中没有 "tabs" 键但有 "jobs"，自动迁移为 {"1": jobs}
    tabs: dict[str, TabSettings] = field(default_factory=lambda: {"1": TabSettings()})
    active_tab: str = "1"
    # ---- 打印机档案（按打印队列名）----
    # 能力（是否自动双面）+ 手动双面的实机校准参数。空 = 该队列没记录（能力视为未确认）。
    # 由 tools/print_duplex_calibration.py / GUI 写入；见 PrinterProfile 的说明。
    printer_profiles: dict[str, PrinterProfile] = field(default_factory=dict)
    # ---- 攒批模式（多任务合并翻纸，2026-10）----
    # 主界面常驻开关：开启后「需手动双面」的打印请求不再各自翻一次纸，而是把第 1 趟
    # 连续打进同一叠（出纸槽），人工一次性确认后统一打第 2 趟。见 duplex_stack.py。
    # 攒批期间其余打印请求（单面订单/自动打印/测速）一律排队——插进纸叠会串页。
    duplex_stack_mode: bool = False
    # ---- 「🖨 打印列表」窗口是否自动弹出（2026-11 用户需求）----
    # 那个常驻窗（StackQueueDialog：攒批列表 + 本机队列）在有纸叠 / 有任务在打时
    # 会自己出现，用户觉得「每次打印都弹一下」很烦 ⇒ 主界面给一个开关控制自动弹出。
    # True（默认，老配置没有这个键也是它）⇒ 维持原行为，零回归；
    # False ⇒ 绝不自动弹出，只在操作员点底部入口时打开；空闲时照旧自动收起。
    # 纯显示偏好：不参与打印 / 攒批 / 排队任何闸门。
    print_list_auto_show: bool = True
    # ---- 外部打印监视（A 档最小版：只检测 + 记账，不阻断，见 print_watch.py）----
    # 勾上后本地工具订阅本机 spooler 作业事件，把"绕过本工具"的打印记进 external_prints.json。
    # 默认 False：老配置文件没有这个键 ⇒ 保持关，且不影响其他默认值。
    external_watch_enabled: bool = False
    # ---- 墨量覆盖率采集（2026-12-02 覆盖率计划 P1）----
    # 默认 True：GDI 逐面渲染时顺手算灰度均值（600dpi A4 约 20~40ms/页），只用于
    # 统计/耗材估算，**不参与定价**。关掉就是在 pdf_printer 里完全不测（sink=None）。
    # 老配置没有这个键 ⇒ True。
    coverage_enabled: bool = True
    # ---- 纸张大小（2026-11 用户需求 #11c；2026-11-13 收窄为**仅表格 / 图片**）----
    # 打印时经 `effective_paper()` 判定：整批都是表格/图片才把它交给打印管线
    # （PrintWorker → pdf_printer.print_pdf / print_plan_pass 的 paper=）；
    # Word / PDF 用自己的页面设置，一律出驱动默认纸（paper=""）。xlsx 的
    # print_options["paper"] 仍与它同源。
    # 旧配置没有这个键 ⇒ 回落 A4（与改动前"打印机默认纸"在标准 A4 机上是同一结果，
    # 且显式 A4 比空串更可预期：驱动默认纸被改成 A3 时不会静默放大）。
    paper_size: str = DEFAULT_PAPER_SIZE
    # ---- 默认任务参数（2026-11 用户需求 #11b）----
    # 「选项 → 默认任务参数…」保存的**跨文件类型**默认版式的差量（只存改过的键）。
    # 语义：空 dict = 用户从未配置过 ⇒ 引擎侧维持旧行为（xlsx 不传 print_options）。
    # 非空按 resolve_task_options 补内置默认后使用；读盘也保持差量，绝不把默认键扩散进来
    # （见 _saved_task_options），否则只改过双面/DPI 也会被误判成"配过 Excel 版式"。
    default_task_options: dict = field(default_factory=dict)
    # ---- 打印缩放（2026-11-18 用户需求：对齐 Windows 打印对话框的「缩放(%)」）----
    # 与上面 default_task_options 里的 scale/fit **不是一回事**：那一组是表格走 Excel
    # 自己的版式缩放（PageSetup.Zoom），这里是 pdf_printer 光栅管线的**物理尺寸倍率**，
    # Word/PDF/图片等所有经 GDI 出纸的路径都受它约束（见 pdf_printer.SCALE_FIT 注释）。
    # 默认 fit（调整为可打印区域大小）= 旧行为（只缩不放）⇒ 老配置缺键零回归。
    scale_mode: str = SCALE_FIT
    scale_percent: int = SCALE_PERCENT_DEFAULT
    # ---- 空白页率拆单（2026-11-23 用户需求；口径与阈值见 blank_split.py）----
    # 一单里「整份单面」和「双面」的文件混在一起时，单面文件各占一张纸、背面全空；
    # 空白页率达到阈值就把这一单拆成「先打单面组 → 操作员取走 → 再打双面组」两次。
    # blank_split_ask = True ⇒ 拆之前先问一句（默认按钮是「拆成两次」）；
    #                   False ⇒ 达到阈值直接拆（用户勾了「以后不再问」）。
    # 两个比例阈值：无自动双面器（人工翻纸）40%、自动双面机型 60%（用户 2026-11-23
    # 选定）；另一个张数阈值见下面 blank_split_min_blanks。
    # 老配置没有这几个键 ⇒ 40% / 60% / 30 张 / 先询问 = 与改动前逐字一致的行为（不拆
    # 也得问一次，但只有真的达到阈值才会弹，见 PrintWorker._blank_split_decision）。
    blank_split_ask: bool = True
    blank_split_threshold_manual: float = 0.40
    blank_split_threshold_auto: float = 0.60
    # 按张数触发的绝对阈值（2026-12-31 用户补充：比例不够但总量多也要拆）。
    # 空白页张数 ≥ 这个数就触发（与比例阈值是「或」关系）；0 = 关掉按张数触发。
    blank_split_min_blanks: int = 30
    # ---- 大作业保护（2026-12-08 现场：M232 打 220 页图文混排后进错误态）----
    # 一张大单不再作为一个「整作业」提交：超过 threshold 面就按 chunk_sides 面一块、
    # 每块一个 StartDoc/EndDoc（块间停顿 pause_ms 毫秒）。提交前还会查 GetPrinter 状态位
    # （printer_health_gate），卡纸/缺纸/门未关/离线这类硬错误就不下发；手动双面/攒批/
    # 虚拟打印机永远不分块。口径见 pdf_printer.py 顶部「大作业保护」注释。
    # 老配置没有这四个键 ⇒ 40 面/块、60 面起分、停顿 400ms、查状态（零回归：小单一个作业）。
    # big_job_chunk_sides = 0 ⇒ 关闭分块（恢复旧行为）。
    big_job_chunk_sides: int = 40
    big_job_chunk_threshold: int = 60
    big_job_chunk_pause_ms: int = 400
    printer_health_gate: bool = True
    # ---- 打印队列（2026-11-23 用户需求）----
    # 打印机正忙时点「开始打印」不再被拒绝，而是把这一批排进「🖨 打印列表」，等前面打完自动接上。
    # 这里存的是**尚未开始**的本地手工批次（云端自动打印/补打/预约不进这里 —— 它们有各自的
    # parking 与出纸槽对账语义），落盘形态：
    #   [{"id": 序号, "tab": 标签页键, "created": 时间戳, "resume": bool,
    #     "jobs": [PrintJob.to_dict(), ...]}]
    # resume=True ⇒ 上次退出时没来得及打的批次：恢复后**必须**由操作员点「▶ 继续队列」才开打
    # （开机就自己出纸，等于把一叠没人看着的纸打坏）。老配置没有这个键 ⇒ 空队列，零回归。
    print_queue: list[dict] = field(default_factory=list)
    # ---- 维护公告关闭记录（2026-12-29）----
    # 记录点击关闭主窗口顶部维护公告横幅时的 APP_VERSION（空串 = 从未关闭）。
    # 同版本启动不再显示；更新到新版本（APP_VERSION 变化）后自动重新显示。
    dismissed_maintenance_notice_version: str = ""

    def blank_split_threshold(self, auto_duplex: bool) -> float:
        """按机型取空白页率阈值（已夹到 (0, 1]；坏值回落默认）。"""
        raw = (self.blank_split_threshold_auto if auto_duplex
               else self.blank_split_threshold_manual)
        try:
            v = float(raw)
        except (TypeError, ValueError):
            v = 0.60 if auto_duplex else 0.40
        if v > 1.0:            # 老配置里可能存成 40 这种百分数写法
            v = v / 100.0
        if not (0.0 < v <= 1.0):
            v = 0.60 if auto_duplex else 0.40
        return v

    def blank_split_min_blanks_value(self) -> int:
        """按张数触发的空白页阈值（0 = 关掉；负值/坏值回落 30，上限 999）。"""
        try:
            v = int(self.blank_split_min_blanks)
        except (TypeError, ValueError):
            return 30
        if v < 0:
            return 30
        return min(999, v)

    def big_job_guard(self) -> tuple[int, int, int, bool]:
        """大作业保护四元组 (每块面数, 起分阈值, 块间停顿 ms, 查不查打印机状态)。

        全部夹到合法范围：坏值/手改配置绝不外抛，也不会把打印搞成"永远不分块"以外的怪状态。
        透传给 `pdf_printer.print_pdf` 的 chunk_sides / chunk_threshold / chunk_pause_ms /
        health_gate。chunk_sides=0 = 关闭分块。
        """
        def _i(value, low: int, high: int, default: int) -> int:
            try:
                n = int(value)
            except (TypeError, ValueError):
                return int(default)
            return max(int(low), min(int(high), n))

        return (_i(self.big_job_chunk_sides, 0, 400, 40),
                _i(self.big_job_chunk_threshold, 0, 100000, 60),
                _i(self.big_job_chunk_pause_ms, 0, 5000, 400),
                bool(self.printer_health_gate))

    def print_scale(self) -> tuple[str, int]:
        """打印缩放（模式, 百分比），已收敛到合法值；透传给 pdf_printer 的那两个参数。"""
        return normalize_scale(self.scale_mode, self.scale_percent)

    def scale_text(self) -> str:
        """给界面/日志看的一句话（如「调整为可打印区域大小」）。"""
        return describe_scale(*self.print_scale())

    def task_options(self) -> dict:
        """解析后的默认任务参数（键齐、夹过范围），paper 与 self.paper_size 同源。"""
        opts = resolve_task_options(self.default_task_options)
        opts["paper"] = normalize_paper_size(self.paper_size or opts.get("paper"))
        return opts

    def task_options_customized(self) -> bool:
        """用户是否**显式**配过任一默认任务参数（含只改 duplex/DPI 等非版式项）。

        注意：xlsx 版式是否接管不只看它 —— 必须看原始差量里是否出现
        XLSX_OPTION_KEYS（见 resolve_xlsx_print_options）。
        """
        return isinstance(self.default_task_options, dict) and bool(self.default_task_options)

    def xlsx_print_options(self, job_options=None) -> dict | None:
        """某任务的 xlsx print_options；None = 不传（不改版式）。见 resolve_xlsx_print_options。"""
        return resolve_xlsx_print_options(self.default_task_options, job_options)

    def ppt_print_options(self, job_options=None) -> dict | None:
        """某任务的演示文稿 print_options；None = 不传（每页一张幻灯片）。"""
        return resolve_ppt_print_options(self.default_task_options, job_options)

    def effective_default_color_mode(self, printer_name: str = "") -> str:
        """当前（或指定）打印机的生效默认颜色模式：本机档案覆写 > 全局默认 > grayscale。"""
        return effective_default_color_mode(
            self.default_task_options,
            self.get_profile(printer_name or self.printer_name),
        )

    def get_profile(self, printer_name: str = "") -> PrinterProfile:
        """取某台打印机的档案（缺省用 self.printer_name）；没有则返回默认档案（不落盘）。"""
        key = (printer_name or self.printer_name or "").strip()
        prof = self.printer_profiles.get(key)
        return prof if isinstance(prof, PrinterProfile) else PrinterProfile()

    def update_profile(self, printer_name: str = "", **fields) -> PrinterProfile:
        """就地更新某台打印机的档案并返回它（**不落盘**，由调用方决定何时 save）。"""
        key = (printer_name or self.printer_name or "").strip()
        if not key:
            raise ValueError("需要打印机队列名（或先设置 config.printer_name）")
        prof = self.get_profile(key)
        prof.apply(**fields)
        self.printer_profiles[key] = prof
        return prof

    def to_dict(self) -> dict[str, Any]:
        return {
            "printer_name": self.printer_name,
            "duplex_mode": self.duplex_mode,
            "render_dpi": self.render_dpi,
            "dpi_auto_migrated": self.dpi_auto_migrated,
            "task_options_duplex_auto_migrated": self.task_options_duplex_auto_migrated,
            "keep_temp_pdf": self.keep_temp_pdf,
            "conversion_sandbox": self.conversion_sandbox,
            "simplex_price": self.simplex_price,
            "duplex_price": self.duplex_price,
            "color_simplex_price": self.color_simplex_price,
            "color_duplex_price": self.color_duplex_price,
            "last_dir": self.last_dir,
            # 附加服务（全局默认值 + 标签页可覆盖）
            "delivery_enabled": self.delivery_enabled,
            "delivery_location": self.delivery_location,
            "delivery_percentages": self.delivery_percentages,
            "urgency": self.urgency,
            "urgency_prices": self.urgency_prices,
            "cover_page": self.cover_page,
            "cover_page_price": self.cover_page_price,
            "pickup_address": self.pickup_address,
            "last_order_number": self.last_order_number,
            "admin_names": self.admin_names,
            # 云端配置
            "cloud_enabled": self.cloud_enabled,
            "cloud_api_url": self.cloud_api_url,
            "cloud_ws_url": self.cloud_ws_url,
            "cloud_token": self.cloud_token,
            "cloud_device_token": self.cloud_device_token,
            "cloud_auto_accept": self.cloud_auto_accept,
            "cloud_take_orders": self.cloud_take_orders,
            "cloud_convert_worker": bool(self.cloud_convert_worker),
            "cloud_order_schedule": dict(self.cloud_order_schedule or {}),
            "cloud_owner_name": self.cloud_owner_name,
            "cloud_font_auto_upload": self.cloud_font_auto_upload,
            "cloud_font_auto_install": self.cloud_font_auto_install,
            # 标签页任务（每标签含独立附加服务设置）
            "tabs": {k: v.to_dict() for k, v in self.tabs.items()},
            "active_tab": self.active_tab,
            # 打印机档案（能力 + 手动双面校准参数，按队列名）
            "printer_profiles": {k: v.to_dict() for k, v in self.printer_profiles.items()},
            # 攒批模式开关（多任务合并翻纸）
            "duplex_stack_mode": self.duplex_stack_mode,
            # 「打印列表」窗口是否自动弹出（老配置没有这个键 ⇒ True，零回归）
            "print_list_auto_show": self.print_list_auto_show,
            "external_watch_enabled": self.external_watch_enabled,
            "coverage_enabled": self.coverage_enabled,
            # 纸张大小 + 默认任务参数（老配置没有这两个键 ⇒ A4 / {}，零回归）
            "paper_size": normalize_paper_size(self.paper_size),
            "default_task_options": dict(self.default_task_options or {}),
            # 打印缩放（老配置没有 ⇒ fit/100 = 旧行为「只缩不放」，零回归）
            "scale_mode": self.print_scale()[0],
            "scale_percent": self.print_scale()[1],
            # 空白页率拆单（老配置没有这几个键 ⇒ 40% / 60% / 30 张 / 先询问）
            "blank_split_ask": bool(self.blank_split_ask),
            "blank_split_threshold_manual": self.blank_split_threshold(False),
            "blank_split_threshold_auto": self.blank_split_threshold(True),
            "blank_split_min_blanks": self.blank_split_min_blanks_value(),
            # 大作业保护（老配置没有这四个键 ⇒ 40/60/400/查状态；块大小 0 = 关闭分块）
            "big_job_chunk_sides": self.big_job_guard()[0],
            "big_job_chunk_threshold": self.big_job_guard()[1],
            "big_job_chunk_pause_ms": self.big_job_guard()[2],
            "printer_health_gate": self.big_job_guard()[3],
            # 打印队列（老配置没有这个键 ⇒ 空队列；jobs 已是 PrintJob.to_dict 的形态）
            "print_queue": _sanitize_print_queue(self.print_queue),
            # 维护公告关闭记录（老配置没有这个键 ⇒ "" = 正常显示）
            "dismissed_maintenance_notice_version": str(
                self.dismissed_maintenance_notice_version or "").strip(),
        }

    @classmethod
    def from_dict(cls, data: dict[str, Any]) -> "PrinterConfig":
        # 兼容旧格式：无 "tabs" 键（或该键不是对象，配置被写坏）时自动迁移 jobs 列表
        tabs_data = data.get("tabs")
        if not isinstance(tabs_data, dict):
            jobs_data = data.get("jobs", [])
            jobs = [PrintJob.from_dict(j) for j in jobs_data] if isinstance(jobs_data, list) else []
            tabs = {"1": TabSettings(jobs=jobs)}
        else:
            tabs = {}
            for k, v in tabs_data.items():
                tabs[k] = TabSettings.from_dict(v)
            if not tabs:
                tabs = {"1": TabSettings()}
        # 纸张大小：老配置可能只有 default_task_options.paper（或都没有 ⇒ A4）。
        # 两处都有时以 paper_size 为准（它是打印管线的直接来源）。
        _paper_raw = data.get("paper_size")
        if _paper_raw is None:
            _opts_raw = data.get("default_task_options")
            _paper_raw = _opts_raw.get("paper") if isinstance(_opts_raw, dict) else None
        return cls(
            printer_name=data.get("printer_name", ""),
            duplex_mode=data.get("duplex_mode", "long-edge"),
            render_dpi=_num_or_default(data.get("render_dpi"), 0, int),
            dpi_auto_migrated=bool(data.get("dpi_auto_migrated", False)),
            task_options_duplex_auto_migrated=bool(
                data.get("task_options_duplex_auto_migrated", False)),
            keep_temp_pdf=bool(data.get("keep_temp_pdf", False)),
            conversion_sandbox=bool(data.get("conversion_sandbox", False)),
            simplex_price=_num_or_default(data.get("simplex_price"), 0.2, float),
            duplex_price=_num_or_default(data.get("duplex_price"), 0.3, float),
            color_simplex_price=_num_or_default(data.get("color_simplex_price"), 0.4, float),
            color_duplex_price=_num_or_default(data.get("color_duplex_price"), 0.6, float),
            last_dir=data.get("last_dir", ""),
            # 附加服务
            delivery_enabled=bool(data.get("delivery_enabled", False)),
            delivery_location=data.get("delivery_location", "1号楼北楼"),
            # dict 字段防 null/防类型错：配置被手改/写坏时退回默认，避免后续 .get 崩溃
            delivery_percentages=_dict_or_default(
                data.get("delivery_percentages") or data.get("delivery_locations"),
                {"1号楼北楼": 0.0, "1号楼南楼": 5.0,
                 "图书馆": 10.0, "教学楼E/F": 25.0, "女生宿舍": 10.0}),
            urgency=data.get("urgency", "低"),
            urgency_prices=_dict_or_default(data.get("urgency_prices"),
                                            {"低": 0.0, "中": 0.08, "高": 0.15}),
            cover_page=bool(data.get("cover_page", False)),
            cover_page_price=_num_or_default(data.get("cover_page_price"), 0.10, float),
            pickup_address=data.get("pickup_address", "1号楼202宿舍"),
            last_order_number=_num_or_default(data.get("last_order_number"), 0, int),
            # dict/list 字段防 null：被手改/写坏为 null 时退回默认
            # v4.2：admin_names 默认空列表（无成员），占位名不再预置
            admin_names=[str(n).strip() for n in (data.get("admin_names") or []) if str(n).strip()],
            # 云端配置
            cloud_enabled=bool(data.get("cloud_enabled", False)),
            cloud_api_url=data.get("cloud_api_url", "https://your-server.com"),
            cloud_ws_url=data.get("cloud_ws_url", "wss://your-server.com"),
            cloud_token=data.get("cloud_token", ""),
            cloud_device_token=data.get("cloud_device_token", "") or "",
            cloud_auto_accept=bool(data.get("cloud_auto_accept", False)),
            cloud_take_orders=bool(data.get("cloud_take_orders", False)),
            cloud_convert_worker=_bool_or_default(data.get("cloud_convert_worker"), True),
            cloud_order_schedule=_normalize_order_schedule(data.get("cloud_order_schedule")),
            cloud_owner_name=(data.get("cloud_owner_name") or "").strip(),
            cloud_font_auto_upload=bool(data.get("cloud_font_auto_upload", False)),
            cloud_font_auto_install=bool(data.get("cloud_font_auto_install", False)),
            # 标签页任务
            tabs=tabs,
            active_tab=data.get("active_tab", "1"),
            # 打印机档案（老配置没有这个键 → 空 dict，能力视为未确认；坏值当空处理）
            printer_profiles={str(k): PrinterProfile.from_dict(v)
                              for k, v in _dict_or_default(data.get("printer_profiles"), {}).items()
                              if isinstance(v, dict)},
            # 攒批模式开关（老配置没有这个键 → 关，零回归）
            duplex_stack_mode=_bool_or_default(data.get("duplex_stack_mode"), False),
            # 「打印列表」窗口自动弹出（老配置没有这个键 → 开，与改动前行为一致）
            print_list_auto_show=_bool_or_default(data.get("print_list_auto_show"), True),
            # 外部打印监视（老配置没有这个键 → 关，零回归）
            external_watch_enabled=_bool_or_default(data.get("external_watch_enabled"), False),
            # 墨量覆盖率采集（老配置没有这个键 → 开）
            coverage_enabled=_bool_or_default(data.get("coverage_enabled"), True),
            # 纸张大小（老配置没有这个键 → A4；坏值/不在白名单 → A4，不抛异常）
            paper_size=normalize_paper_size(_paper_raw),
            # 默认任务参数（老配置没有这个键 → 空 dict = 从未配置 ⇒ 引擎维持旧行为；
            # 读盘保持稀疏差量：只留原始出现过且非出厂默认的键，坏值归一后再比较）
            default_task_options=_saved_task_options(data.get("default_task_options")),
            # 打印缩放（老配置没有这两个键 ⇒ fit/100 = 旧行为；坏值由 normalize_scale 收敛）
            scale_mode=_scale_pair(data)[0],
            scale_percent=_scale_pair(data)[1],
            # 空白页率拆单（老配置没有这几个键 ⇒ 40% / 60% / 30 张 / 先询问；坏值由
            # blank_split_threshold() / blank_split_min_blanks_value() 夹回去）
            blank_split_ask=_bool_or_default(data.get("blank_split_ask"), True),
            blank_split_threshold_manual=_num_or_default(
                data.get("blank_split_threshold_manual"), 0.40, float),
            blank_split_threshold_auto=_num_or_default(
                data.get("blank_split_threshold_auto"), 0.60, float),
            # 2026-12-31：按张数触发的空白页阈值（老配置没有 ⇒ 30 张）
            blank_split_min_blanks=_num_or_default(
                data.get("blank_split_min_blanks"), 30, int),
            # 大作业保护（老配置没有这四个键 ⇒ 40 面/块、60 面起分、停顿 400ms、查状态；
            # 坏值由 big_job_guard() 夹回去，这里只保证类型对）
            big_job_chunk_sides=_num_or_default(data.get("big_job_chunk_sides"), 40, int),
            big_job_chunk_threshold=_num_or_default(
                data.get("big_job_chunk_threshold"), 60, int),
            big_job_chunk_pause_ms=_num_or_default(
                data.get("big_job_chunk_pause_ms"), 400, int),
            printer_health_gate=_bool_or_default(data.get("printer_health_gate"), True),
            # 打印队列：坏数据/空批次一律丢弃（见 _sanitize_print_queue）
            print_queue=_sanitize_print_queue(data.get("print_queue")),
            # 维护公告关闭记录（空串 = 正常显示；非字符串容错转空）
            dismissed_maintenance_notice_version=(
                data.get("dismissed_maintenance_notice_version").strip()
                if isinstance(data.get("dismissed_maintenance_notice_version"), str) else ""
            ),
        )

    def save(self, path: str) -> None:
        """保存配置到 JSON 文件（同目录临时文件 + os.replace 原子替换，防写一半损坏）。

        同时同步**独立档案存储**（见模块顶部说明）：print_config.json 里仍镜像一份
        printer_profiles（旧版兼容 + 后端上报口径不变），并把「内存 ∪ 磁盘已有档案
        （内存同键优先）」写进同目录 printer_profiles.json —— 内存里档案为空**绝不**
        等于删档案，所以任意一次整体落盘都不会再清空机器能力事实。
        """
        os.makedirs(os.path.dirname(path) or ".", exist_ok=True)
        fd, tmp_path = tempfile.mkstemp(dir=os.path.dirname(path) or ".", suffix=".tmp")
        try:
            with os.fdopen(fd, "w", encoding="utf-8") as f:
                json.dump(self.to_dict(), f, ensure_ascii=False, indent=2)
            os.replace(tmp_path, path)
        except Exception:
            try:
                os.remove(tmp_path)
            except OSError:
                pass
            raise
        # 留一份「上一份可用配置」：外部（安全软件/磁盘异常/断电）把这文件截成 0 字节时，
        # 下次 load 能先回退到 .bak，而不是整体退回出厂默认值（2026-12-02 现场）。
        # 备份失败不影响主流程 —— 配置本身已经落盘。
        try:
            _refresh_config_backup(path)
        except OSError as e:
            logger.warning(f"配置备份写入失败（配置本身已保存）: {e}")
        # 独立档案写在配置文件落盘之后：即使这里失败，print_config.json（含镜像）已是
        # 新版本，下一轮 load/save 还能把独立文件补回来。失败只记日志不抛 —— 配置文件
        # 保存是主流程（GUI 每次改动都调），不能因为档案文件被占用/无权限就整体失败。
        try:
            _sync_profiles_store(path, self.printer_profiles)
        except OSError as e:
            logger.warning(f"打印机档案独立存储写入失败（配置已保存，档案以其镜像为准）: {e}")

    @classmethod
    def _load_config_backup(cls, path: str) -> "PrinterConfig | None":
        """读同目录的 .bak（上一份可用配置）并像正常配置一样解析。

        不存在 / 读不出 / 结构不对（非 dict）一律返回 None —— 调用方据此退回默认配置。
        """
        bak = config_backup_path(path)
        if not os.path.exists(bak):
            return None
        try:
            with open(bak, "r", encoding="utf-8") as f:
                data = json.load(f)
            if not isinstance(data, dict):
                return None
            cfg = cls.from_dict(data)
            _merge_profiles_on_load(cfg, path)
            return cfg
        except Exception as e:
            logger.warning(f"配置备份也无法使用 ({bak}): {e}")
            return None

    @classmethod
    def load(cls, path: str) -> "PrinterConfig":
        """从 JSON 文件加载配置；文件不存在则创建默认配置并保存。

        损坏时先用同目录的 `.bak`（上一份可用配置）恢复，没有可用备份才返回默认配置。
        档案（printer_profiles）的加载规则见 _merge_profiles_on_load：独立文件为权威，
        旧配置里的同名键只作兼容兜底，缺独立文件时一次性迁移 —— 也就是「配置文件被
        旧版整体重写/被写坏」都不该带走机器能力事实。
        """
        import logging
        logger = logging.getLogger(__name__)

        if not os.path.exists(path):
            cfg = cls()
            # 配置文件丢了不代表档案丢了：档案在独立文件里，照样读回来（能力不丢）
            cfg.printer_profiles = _read_profiles_store(_profiles_path_for(path))[0]
            logger.info(f"配置文件不存在，已自动创建默认配置: {path}")
            cfg.save(path)
            return cfg
        try:
            with open(path, "r", encoding="utf-8") as f:
                data = json.load(f)
            cfg = cls.from_dict(data)
            # 档案：独立文件（权威）+ 旧配置镜像合并，缺文件时迁移（幂等）
            _merge_profiles_on_load(cfg, path)
            # 一次性迁移（2026-10）：旧版默认 render_dpi=400，会被 GDI 最近邻放大到设备
            # 600dpi（小字锯齿的根源）→ 改为「自动（设备原生 1:1）」。用户之后主动选回
            # 400 不会被再次覆盖（迁移标记随配置落盘）。
            if not cfg.dpi_auto_migrated:
                if cfg.render_dpi == 400:
                    cfg.render_dpi = 0
                    logger.info("配置迁移: render_dpi 400 → 0（自动/设备原生 1:1 渲染）")
                cfg.dpi_auto_migrated = True
                try:
                    cfg.save(path)
                except Exception as e2:
                    logger.warning(f"配置迁移落盘失败（下次启动会重试）: {e2}")
            # 一次性迁移（2026-12-02）：旧版把「默认任务参数」**整份**落盘，里面带着
            # duplex_mode="long-edge"；而现在的加文件逻辑是「配置里有值就优先」⇒ 这个与
            # 出厂默认同值的键把「按页面方向推导」永久短路，横向 PDF 也成了长边翻转
            # （现场：横向 2 页 PDF 显示「双面(长边)」）。
            # 判据：只有 short-edge 能证明是操作员在旧对话框里**主动**选的（它是非默认项），
            # long-edge/空 都可能只是旧版落的默认 ⇒ 一律恢复成「自动」。
            # 迁移标记随配置落盘 ⇒ 之后操作员显式选长边不会被再次改写。
            if not cfg.task_options_duplex_auto_migrated:
                _dm = str((cfg.default_task_options or {}).get("duplex_mode") or "")
                _dm_changed = bool(_dm and _dm != "short-edge")
                if _dm_changed:
                    cfg.default_task_options["duplex_mode"] = ""
                    cfg.duplex_mode_migrated_now = True
                    logger.info("配置迁移: 默认任务参数 duplex_mode %r → 自动（按页面方向）", _dm)
                cfg.task_options_duplex_auto_migrated = True
                # 只在**真的改到了值**时写盘：没人钉过翻转轴的配置（绝大多数）读一次不该产生
                # 任何写入 —— 独立档案/零写盘是 verify_printer_profile_store.py 钉住的不变量。
                if _dm_changed:
                    try:
                        cfg.save(path)
                    except Exception as e2:
                        logger.warning(f"配置迁移落盘失败（下次启动会重试）: {e2}")
            return cfg
        except (json.JSONDecodeError, OSError, ValueError, TypeError, AttributeError) as e:
            logger.warning(f"加载配置失败 ({path}): {e}，将使用默认配置")
            # 损坏文件改名保留为 .corrupt-{时间戳}（不删除，便于排查），下次启动自动重建
            backup_path = ""
            try:
                backup_path = f"{path}.corrupt-{datetime.now().strftime('%Y%m%d%H%M%S')}"
                shutil.move(path, backup_path)
                logger.warning(f"已保留损坏配置为: {backup_path}")
            except Exception as e2:
                logger.warning(f"备份损坏配置失败: {e2}")

            # ① 先试「上一份可用配置」（.bak）：现场那次 0 字节截断若走这条路，价格/
            #    打印机/云端地址都还在，而不是整体退回出厂默认值（连带 your-server.com）。
            recovered = cls._load_config_backup(path)
            if recovered is not None:
                try:
                    recovered.save(path)      # 用备份重建主文件，后续读写都正常
                    logger.warning(f"已从配置备份恢复: {config_backup_path(path)}")
                except Exception as e3:
                    logger.warning(f"用备份重建配置文件失败（内存里先按备份运行）: {e3}")
                try:
                    CONFIG_LOAD_ERRORS.append(
                        f"配置文件读取失败，已从备份恢复：{path}（{e}）；"
                        f"备份文件：{config_backup_path(path)}；"
                        f"损坏的原文件已另存为：{backup_path or '（备份失败，原文件可能已被覆盖）'}"
                    )
                except Exception:
                    pass
                return recovered

            # ② 没有可用备份 ⇒ 退回出厂默认（档案仍从独立文件读回：机器能力事实不丢）
            broken = cls()
            # 配置文件被写坏 ≠ 档案没了：档案独立存活，照样读回来（否则一次手改坏配置
            # 就把"这台机器不支持自动双面"的事实变成"未确认"，双面又走驱动虚报路径）
            broken.printer_profiles = _read_profiles_store(_profiles_path_for(path))[0]
            # 🟡8：把这件事留到界面上说 —— 价格/打印机/纸张都已经回到默认值了。
            try:
                CONFIG_LOAD_ERRORS.append(
                    f"配置文件读取失败，已改用默认配置：{path}（{e}）；"
                    f"损坏的原文件已另存为：{backup_path or '（备份失败，原文件可能已被覆盖）'}"
                )
            except Exception:
                pass
            return broken


# ============================================================
# 打印首页 (Cover Page) 生成
# ============================================================

def _esc(text) -> str:
    """转义 XML 特殊字符，供 reportlab Paragraph 使用。

    Paragraph 按富文本标记解析文本，用户可控内容（文件名、备注、取派地址、
    页码范围、优先级等）不转义会被当成标记：轻则显示错乱（`A&B报价.docx`
    印成 `A&B;报价.docx`），重则抛 ValueError 让整张首页生成失败
    （`规格<A>B&C.docx`）—— 首页是收费项，失败即"收钱没交付且静默"。
    """
    return (str(text if text is not None else "")
            .replace("&", "&amp;").replace("<", "&lt;").replace(">", "&gt;"))


def generate_cover_page_pdf(
    output_path: str,
    config: "PrinterConfig",
    jobs: list["PrintJob"],
    order_number: str = "",
    created_at: str = "",
) -> bool:
    """
    生成打印首页 PDF 文件。

    首页包含:
      - 标题 & 订单号
      - 发起时间 / 实际执行时间
      - 订单备注（有才显示）
      - 文件清单（文件名、份数、单双面、页数）
      - 费用明细（纸张费、派送费、加急费、首页费）
      - 总金额
      - 派送地址 / 自取地址

    Returns: True 表示生成成功。
    """
    from reportlab.lib.pagesizes import A4
    from reportlab.lib.units import mm, cm
    from reportlab.lib.styles import getSampleStyleSheet, ParagraphStyle
    from reportlab.lib.enums import TA_CENTER, TA_LEFT, TA_RIGHT
    from reportlab.lib.colors import HexColor
    from reportlab.platypus import (
        SimpleDocTemplate, Paragraph, Spacer, Table, TableStyle,
        HRFlowable,
    )
    from reportlab.pdfbase import pdfmetrics
    from reportlab.pdfbase.ttfonts import TTFont
    from datetime import datetime

    # ── 中文字体注册 ──
    _font_registered = False
    _font_name = "Helvetica"
    _font_name_bold = "Helvetica-Bold"
    for _ttf_path in [
        os.path.join(os.environ.get("WINDIR", "C:/Windows"), "Fonts", "msyh.ttc"),
        os.path.join(os.environ.get("WINDIR", "C:/Windows"), "Fonts", "msyhbd.ttc"),
    ]:
        if os.path.isfile(_ttf_path):
            try:
                pdfmetrics.registerFont(TTFont("MSYH", _ttf_path, subfontIndex=0))
                _font_name = "MSYH"
                _font_name_bold = "MSYH"
                _font_registered = True
                break
            except Exception:
                pass

    # 如果没有微软雅黑，尝试 SimSun
    if not _font_registered:
        for _ttf_path in [
            os.path.join(os.environ.get("WINDIR", "C:/Windows"), "Fonts", "simsun.ttc"),
        ]:
            if os.path.isfile(_ttf_path):
                try:
                    pdfmetrics.registerFont(TTFont("SimSun", _ttf_path, subfontIndex=0))
                    _font_name = "SimSun"
                    _font_name_bold = "SimSun"
                    break
                except Exception:
                    pass

    # ── 样式 ──
    styles = getSampleStyleSheet()

    title_style = ParagraphStyle(
        "CoverTitle", parent=styles["Title"],
        fontName=_font_name_bold, fontSize=22, leading=30,
        alignment=TA_CENTER, spaceAfter=4 * mm,
        textColor=HexColor("#1a1a2e"),
    )
    subtitle_style = ParagraphStyle(
        "CoverSubtitle", parent=styles["Normal"],
        fontName=_font_name, fontSize=10, leading=14,
        alignment=TA_CENTER, spaceAfter=10 * mm,
        textColor=HexColor("#666666"),
    )
    section_style = ParagraphStyle(
        "CoverSection", parent=styles["Heading2"],
        fontName=_font_name_bold, fontSize=13, leading=18,
        spaceBefore=6 * mm, spaceAfter=3 * mm,
        textColor=HexColor("#1a1a2e"),
    )
    body_style = ParagraphStyle(
        "CoverBody", parent=styles["Normal"],
        fontName=_font_name, fontSize=10, leading=16,
        textColor=HexColor("#333333"),
    )
    body_right_style = ParagraphStyle(
        "CoverBodyRight", parent=body_style,
        alignment=TA_RIGHT,
    )
    total_style = ParagraphStyle(
        "CoverTotal", parent=styles["Normal"],
        fontName=_font_name_bold, fontSize=16, leading=22,
        alignment=TA_RIGHT, spaceBefore=4 * mm,
        textColor=HexColor("#d4380d"),
    )
    footer_style = ParagraphStyle(
        "CoverFooter", parent=styles["Normal"],
        fontName=_font_name, fontSize=8, leading=12,
        alignment=TA_CENTER, textColor=HexColor("#999999"),
    )

    try:
        # ── 构建内容 ──
        now_str = datetime.now().strftime("%Y-%m-%d %H:%M:%S")
        story = []

        # 标题
        story.append(Paragraph("HN 打印 · 首页信息", title_style))
        story.append(Paragraph(
            f"订单号: {_esc(order_number)}" if order_number else "本地打印任务",
            subtitle_style,
        ))

        # ── 时间信息 ──
        story.append(Paragraph("📅 时间信息", section_style))
        story.append(HRFlowable(width="100%", thickness=0.5, color=HexColor("#e0e0e0")))
        time_data = [
            [Paragraph("<b>发起时间</b>", body_style),
             Paragraph(_esc(created_at or now_str), body_style)],
            [Paragraph("<b>执行时间</b>", body_style),
             Paragraph(now_str, body_style)],
        ]
        time_table = Table(time_data, colWidths=[80, 380])
        time_table.setStyle(TableStyle([
            ("VALIGN", (0, 0), (-1, -1), "MIDDLE"),
            ("TOPPADDING", (0, 0), (-1, -1), 2),
            ("BOTTOMPADDING", (0, 0), (-1, -1), 2),
        ]))
        story.append(time_table)

        # ── 备注（订单备注，有才显示；同订单多文件共享同一备注，取首个非空）──
        remark_text = ""
        for _job in jobs:
            if getattr(_job, "remark", "").strip():
                remark_text = _job.remark.strip()
                break
        if remark_text:
            # 转义 XML 特殊字符（Paragraph 支持标记，防 <>& 报错），换行转 <br/>
            _remark_esc = _esc(remark_text)
            story.append(Paragraph("📝 备注", section_style))
            story.append(HRFlowable(width="100%", thickness=0.5, color=HexColor("#e0e0e0")))
            story.append(Paragraph(_remark_esc.replace("\n", "<br/>"), body_style))

        # ── 文件清单 ──
        story.append(Paragraph("📄 文件清单", section_style))
        story.append(HRFlowable(width="100%", thickness=0.5, color=HexColor("#e0e0e0")))

        file_header = [
            Paragraph("<b>#</b>", body_style),
            Paragraph("<b>文件名</b>", body_style),
            Paragraph("<b>份数</b>", body_style),
            Paragraph("<b>模式</b>", body_style),
            Paragraph("<b>页码范围</b>", body_style),
            Paragraph("<b>页数</b>", body_style),
        ]
        file_rows = [file_header]
        for i, job in enumerate(jobs, 1):
            fname = os.path.basename(job.file_path) if job.file_path else "(未知)"
            # 截断过长文件名
            if len(fname) > 40:
                fname = fname[:37] + "…"
            duplex_label = "双面" if job.duplex == "on" else "单面"
            page_range_label = job.page_range if job.page_range.strip() else "全部"
            page_count_label = str(job.page_count) if job.page_count > 0 else "?"
            file_rows.append([
                Paragraph(str(i), body_style),
                Paragraph(_esc(fname), body_style),
                Paragraph(str(job.copies), body_right_style),
                Paragraph(duplex_label, body_style),
                Paragraph(_esc(page_range_label), body_style),
                Paragraph(page_count_label, body_right_style),
            ])

        file_table = Table(file_rows, colWidths=[20, 235, 40, 45, 70, 40])
        file_table.setStyle(TableStyle([
            ("VALIGN", (0, 0), (-1, -1), "MIDDLE"),
            ("TOPPADDING", (0, 0), (-1, -1), 3),
            ("BOTTOMPADDING", (0, 0), (-1, -1), 3),
            ("LINEBELOW", (0, 0), (-1, 0), 0.5, HexColor("#cccccc")),
            ("LINEBELOW", (0, -1), (-1, -1), 0.5, HexColor("#e0e0e0")),
            ("BACKGROUND", (0, 0), (-1, 0), HexColor("#f5f5f5")),
        ]))
        story.append(file_table)

        # ── 费用明细 ──
        story.append(Paragraph("💰 费用明细", section_style))
        story.append(HRFlowable(width="100%", thickness=0.5, color=HexColor("#e0e0e0")))

        bill_rows = []
        bill_rows.append([
            Paragraph("<b>项目</b>", body_style),
            Paragraph("<b>详情</b>", body_style),
            Paragraph("<b>金额</b>", body_right_style),
        ])

        base_total = 0.0
        all_known = True
        for i, job in enumerate(jobs, 1):
            cost, formula = calc_cost(
                job.page_count, job.copies, job.duplex,
                config.simplex_price, config.duplex_price,
                job.page_range, job_simplex_pages(job),
                color_mode=getattr(job, "color_mode", COLOR_MODE_DEFAULT),
                color_simplex_price=getattr(config, "color_simplex_price", 0.4),
                color_duplex_price=getattr(config, "color_duplex_price", 0.6),
                pages_per_sheet=getattr(job, "pages_per_sheet", 1),
            )
            base_total += cost
            if job.page_count == 0:
                all_known = False
            bill_rows.append([
                Paragraph(f"文件{i}", body_style),
                Paragraph(_esc(formula) if formula else "—", body_style),
                Paragraph(f"¥{cost:.2f}", body_right_style),
            ])

        # 纸张费小计
        bill_rows.append([
            Paragraph("<b>纸张费小计</b>", body_style),
            Paragraph("", body_style),
            Paragraph(f"<b>¥{base_total:.2f}</b>", body_right_style),
        ])

        total = base_total

        # 派送费
        if config.delivery_enabled:
            pct = config.delivery_percentages.get(config.delivery_location, 0.0)
            delivery_fee = base_total * (pct / 100.0)
            total += delivery_fee
            bill_rows.append([
                Paragraph("派送费", body_style),
                Paragraph(f"{_esc(config.delivery_location)} ({pct:.0f}%)", body_style),
                Paragraph(f"¥{delivery_fee:.2f}", body_right_style),
            ])

        # 加急费
        urgency_price = config.urgency_prices.get(config.urgency, 0.0)
        if urgency_price > 0:
            total += urgency_price
            bill_rows.append([
                Paragraph("加急费", body_style),
                Paragraph(f"优先级: {_esc(config.urgency)}", body_style),
                Paragraph(f"¥{urgency_price:.2f}", body_right_style),
            ])

        # 首页费
        if config.cover_page:
            total += config.cover_page_price
            bill_rows.append([
                Paragraph("首页费", body_style),
                Paragraph("打印首页信息", body_style),
                Paragraph(f"¥{config.cover_page_price:.2f}", body_right_style),
            ])

        bill_table = Table(bill_rows, colWidths=[80, 290, 80])
        bill_table.setStyle(TableStyle([
            ("VALIGN", (0, 0), (-1, -1), "MIDDLE"),
            ("TOPPADDING", (0, 0), (-1, -1), 3),
            ("BOTTOMPADDING", (0, 0), (-1, -1), 3),
            ("LINEBELOW", (0, 0), (-1, 0), 0.5, HexColor("#cccccc")),
            ("BACKGROUND", (0, 0), (-1, 0), HexColor("#f5f5f5")),
        ]))
        story.append(bill_table)

        # 合计
        prefix = "≈ " if not all_known else ""
        story.append(Paragraph(f"{prefix}合计: ¥{total:.2f}", total_style))

        # ── 地址信息 ──
        story.append(Paragraph("📍 取件信息", section_style))
        story.append(HRFlowable(width="100%", thickness=0.5, color=HexColor("#e0e0e0")))
        if config.delivery_enabled:
            addr_text = f"派送至: <b>{_esc(config.delivery_location)}</b>"
        else:
            addr_text = f"自取地址: <b>{_esc(config.pickup_address)}</b>"
        story.append(Paragraph(addr_text, body_style))

        # 页脚
        story.append(Spacer(1, 15 * mm))
        story.append(HRFlowable(width="60%", thickness=0.3, color=HexColor("#e0e0e0")))
        story.append(Paragraph(
            f"HN 本地打印工具 · 生成于 {now_str}",
            footer_style,
        ))

        # ── 生成 PDF ──
        doc = SimpleDocTemplate(
            output_path, pagesize=A4,
            leftMargin=20 * mm, rightMargin=20 * mm,
            topMargin=15 * mm, bottomMargin=15 * mm,
        )
        doc.build(story)
        return True
    except Exception as e:
        import logging
        logging.getLogger(__name__).error(f"生成首页 PDF 失败: {e}")
        return False
