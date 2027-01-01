"""
agent_ops.py — 智能助手（DSH）控制接口的 op 实现

分工
----
`agent_api.py` 只管传输/鉴权/线程排队；本模块管「op 名字 → 打印工具里真正该做的动作」。
所有方法都**只能在 GUI 主线程**被调用（由 `MainWindow._pump_agent_api` 的 QTimer 驱动）。

设计原则（都是本仓库踩过的坑）
------------------------------
1. **不另写一套数据/计费口径**：页数、张数、金额一律调 `printer_config` 里的同一个函数
   （`calc_cost` / `_count_pages_in_range` / `check_simplex_pages` / `calc_extra_total`），
   与界面上的数字必须逐分一致（硬规矩 7）。
2. **加文件只走现有入口** `win._add_files_to_table()`：暂存副本、重复跳过、格式校验、
   预转换线程、首加时间、字体检查全在那条路径上；接口里重写一遍必然漂移。
3. **写操作先过总闸门**：标签页冻结（已出过订单的快照）、正在打印、正在取号，
   一律拒绝而不是"尽力而为"——半个改动比不改更糟。
4. **失败要能被调用方程序化区分**：`AgentOpError(code, message)`，错误码稳定、消息给人看。
5. **每个写 op 写一条 GUI 日志**：操作员在日志区能看见"是助手干的"，而不是莫名其妙多出文件。

op 清单（params 都是 JSON 对象）
--------------------------------
    status                              → 程序/打印机/忙碌状态
    tabs.list                           → 全部标签页摘要
    tabs.get        {tab}               → 单个标签页明细（含每个文件）
    tabs.price_detail {tab}             → 计费明细原文 + 取号/建 reserved 预留单（=界面「复制计费明细」）
    tabs.create     {switch?}           → 新建标签页，返回 tab
    tabs.update     {tab, ...选项}      → 改附加服务/归属/备注
    tabs.delete     {tab, force?}       → 删除标签页
    tabs.clear      {tab}               → 清空标签页里的文件（保留标签页）
    tabs.print      {tab, confirm:true} → 开始打印（需显式确认）
    files.add       {paths, tab?, new_tab?, options?, switch?}
    files.update    {tab, index, ...选项}   # ...选项 同 files.add 的 options
    files.remove    {tab, index}
    files.reorder   {tab?, index, target?/delta?/position?}
                                        → 调整顺序；属于集合的文件整块移动
                                          target=目标下标（0 起）/ delta=-1|1 /
                                          position=top|bottom（三者给一个）
    files.bundle    {tab?, indices, label?}
                                        → 把若干文件捆成集合（不连续会先聚成连续一块）
    files.unbundle  {tab?, bundle_id?/index?}
                                        → 解绑整个集合（成员全部松开）
    bundles.list    {tab?}              → 列出该标签页的集合与成员

files.add / files.update 的 options（除 xlsx_options / ppt_options 外都是顶层字段）
--------------------------------------------------------------------
    copies  duplex  duplex_mode  page_range  simplex_enabled  simplex_pages
    display_name  remark  engine  dpi  image_orientation
    xlsx_options    {…表格版式…}，只对 .xls/.xlsx 有效；键见 docs/智能助手控制接口.md。
                    「选定区域」= {"print_range": "selection", "selection": "A1:F20"}，
                   地址可带工作表名（Sheet1!A1:F20）或多块（A1:B2,D5:E9）。
    ppt_options     {…演示文稿版式…}，只对 .ppt/.pptx 有效；键：
                    layout(slides/handouts/notes/outline)、slides_per_page(1/2/3/4/6/9)、
                    handout_order(horizontal/vertical)、frame_slides、print_hidden。
    cloud.orders    {order?, status?, source?, owner?, file?, since?, until?, limit?, offset?}
                                     → 云端订单数据（只读、不限时间；走设备 token）
    cloud.order_owner {order, user?/openid?, by?}
                                     → 调整云端订单归属用户（必须操作员当场输财务密码；
                                       走收支清算代理，密码不落盘）
"""

from __future__ import annotations

import logging
import os
import threading
import time

import requests as http_requests

import printer_config as pc
import paths
import tab_bundles
from agent_api import AgentOpError

logger = logging.getLogger(__name__)

# 与 `MainWindow._add_files_to_table` 里的 allowed_types 必须一致
# （tests/verify_agent_api.py 会解析 gui.py 源码比对，防两处漂移）。
ALLOWED_EXTS = {
    ".pdf", ".doc", ".docx", ".wps", ".rtf",
    ".xls", ".xlsx", ".et",
    ".ppt", ".pptx", ".dps",
    ".csv", ".txt", ".md",
    ".jpg", ".jpeg", ".png", ".bmp", ".gif", ".webp",
}
IMAGE_EXTS = {".jpg", ".jpeg", ".png", ".bmp", ".gif", ".webp"}
HTML_EXTS = {".html", ".htm"}
ENGINES = {"word", "wps", "libreoffice", "powerpoint"}
DPI_CHOICES = {0, 200, 300, 400, 600}
ORIENT_CHOICES = {"auto", "landscape", "portrait"}
MAX_FILES_PER_CALL = 50
DELIVERY_FIELDS = ("delivery_enabled", "delivery_location", "urgency", "cover_page",
                   "cover_page_price", "owner_name", "is_admin_print", "remark")
JOB_FIELDS = ("copies", "duplex", "duplex_mode", "page_range", "simplex_enabled",
              "simplex_pages", "display_name", "remark", "engine", "dpi", "image_orientation",
              "color_mode", "collate", "pages_per_sheet",
              "xlsx_options",
              "ppt_options")
# 只有表格文件吃 xlsx_options；其它格式给了就报错，不做静默忽略（模型会以为自己设成了）
XLSX_EXTS = (".xls", ".xlsx", ".et")
# 只有演示文稿吃 ppt_options
PPT_EXTS = (".ppt", ".pptx", ".dps")


def _as_int(value, name: str) -> int:
    try:
        return int(value)
    except (TypeError, ValueError):
        raise AgentOpError("invalid", f"{name} 必须是整数（收到 {value!r}）")


def _as_str(value, name: str) -> str:
    if not isinstance(value, str):
        raise AgentOpError("invalid", f"{name} 必须是字符串（收到 {value!r}）")
    return value


def _norm_ext(path: str) -> str:
    return os.path.splitext(path)[1].lower()


class AgentOps:
    """op 分发器。`win` = MainWindow（只用它已有的能力，不改它的行为）。"""

    def __init__(self, win, app_version: str = ""):
        self.win = win
        self.app_version = app_version

    # ---- 入口 ----

    def __call__(self, op: str, params: dict) -> dict:
        fn = _OPS.get(op)
        if fn is None:
            raise AgentOpError("unknown_op",
                               f"未知 op: {op}（可用: {', '.join(sorted(_OPS))}）")
        if not isinstance(params, dict):
            raise AgentOpError("invalid", "params 必须是 JSON 对象")
        return fn(self, params)

    # ---- 小工具 ----

    @property
    def cfg(self):
        return self.win._config

    def _tabs(self) -> dict:
        return self.win._config.tabs

    def _tab(self, key=None):
        """取标签页：key 空 = 当前页。返回 (key, tab)，不存在即报错。"""
        k = str(key).strip() if key not in (None, "") else str(self.win._current_tab)
        tab = self._tabs().get(k)
        if tab is None:
            raise AgentOpError("not_found", f"标签页 {k} 不存在（现有: "
                                            f"{', '.join(sorted(self._tabs()))}）")
        return k, tab

    def _require_writable(self, key: str, tab) -> None:
        """写操作总闸门：冻结 / 正在打印。"""
        if getattr(tab, "frozen", False):
            raise AgentOpError("frozen", f"标签页 {key} 已冻结（打印过的订单快照，不能改）")
        try:
            inflight = self.win._tab_jobs_in_flight(key)
        except Exception:
            inflight = []
        if inflight:
            raise AgentOpError("busy", f"标签页 {key} 的文件正在打印，不能改")

    def _is_current(self, key: str) -> bool:
        return str(self.win._current_tab) == str(key)

    def _save(self, key: str, jobs: list) -> None:
        if self._is_current(key):
            self.win._set_current_jobs(jobs)
        else:
            self.win._save_config()

    def _refresh_rows(self, key: str, jobs: list, rows: list) -> None:
        """应用改动后刷新界面（只刷当前页；后台页只落盘）。"""
        if not self._is_current(key):
            return
        for row in rows:
            if 0 <= row < len(jobs):
                try:
                    self.win._fill_table_row(row, jobs[row])
                except Exception as e:
                    logger.warning(f"[agent-api] 刷新第 {row} 行失败: {e}")
        self.win._update_total_cost()

    def _total(self, tab) -> tuple[float, bool, int]:
        """(合计金额, 是否有未知页数, 选中页数×份数)。口径与 `_update_total_cost` 完全一致。"""
        base = 0.0
        unknown = False
        pages = 0
        for job in tab.jobs:
            cost, _ = pc.calc_cost(
                job.page_count, job.copies, job.duplex,
                self.cfg.simplex_price, self.cfg.duplex_price,
                job.page_range, pc.job_simplex_pages(job),
                color_mode=getattr(job, "color_mode", pc.COLOR_MODE_DEFAULT),
                color_simplex_price=getattr(self.cfg, "color_simplex_price", 0.4),
                color_duplex_price=getattr(self.cfg, "color_duplex_price", 0.6),
                pages_per_sheet=getattr(job, "pages_per_sheet", 1),
            )
            base += cost
            if int(getattr(job, "page_count", 0) or 0) <= 0:
                unknown = True
            pages += int(pc._count_pages_in_range(job.page_range or "",
                                                  job.page_count or 0)) * max(1, int(job.copies or 1))
        extra = tab.calc_extra_total(base, self.cfg) if tab else 0.0
        return round(base + extra, 2), unknown, pages

    def _brief(self, key: str, tab) -> dict:
        total, unknown, pages = self._total(tab)
        return {
            "tab": str(key),
            "files": len(tab.jobs),
            "pages": pages,
            "cost": total,
            "pages_unknown": unknown,
            "frozen": bool(getattr(tab, "frozen", False)),
            "printing": str(getattr(self.win, "_printing_tab_key", "") or "") == str(key),
            "owner_name": getattr(tab, "owner_name", ""),
            "is_admin_print": bool(getattr(tab, "is_admin_print", False)),
            "delivery_enabled": bool(getattr(tab, "delivery_enabled", False)),
            "delivery_location": getattr(tab, "delivery_location", ""),
            "urgency": getattr(tab, "urgency", "低"),
            "cover_page": bool(getattr(tab, "cover_page", False)),
            "remark": getattr(tab, "remark", ""),
        }

    def _job_brief(self, index: int, job) -> dict:
        total_pages = int(getattr(job, "page_count", 0) or 0)
        selected = int(pc._count_pages_in_range(job.page_range or "", total_pages))
        cost, _ = pc.calc_cost(
            job.page_count, job.copies, job.duplex,
            self.cfg.simplex_price, self.cfg.duplex_price,
            job.page_range, pc.job_simplex_pages(job),
            color_mode=getattr(job, "color_mode", pc.COLOR_MODE_DEFAULT),
            color_simplex_price=getattr(self.cfg, "color_simplex_price", 0.4),
            color_duplex_price=getattr(self.cfg, "color_duplex_price", 0.6),
            pages_per_sheet=getattr(job, "pages_per_sheet", 1),
        )
        name = getattr(job, "display_name", "") or os.path.basename(job.file_path or "")
        return {
            "index": index,
            "name": name,
            "path": getattr(job, "source_path", "") or job.file_path,
            "copies": int(getattr(job, "copies", 1) or 1),
            "duplex": getattr(job, "duplex", "off"),
            "duplex_mode": getattr(job, "duplex_mode", ""),
            "color_mode": pc.normalize_color_mode(getattr(job, "color_mode", pc.COLOR_MODE_DEFAULT)),
            "collate": bool(getattr(job, "collate", True)),
            "pages_per_sheet": pc.normalize_pages_per_sheet(getattr(job, "pages_per_sheet", 1)),
            "page_range": getattr(job, "page_range", ""),
            "page_count": total_pages,
            "pages_selected": selected,
            "simplex_enabled": bool(getattr(job, "simplex_enabled", False)),
            "simplex_pages": getattr(job, "simplex_pages", ""),
            "remark": getattr(job, "remark", ""),
            "engine": getattr(job, "engine", ""),
            "dpi": int(getattr(job, "dpi", 0) or 0),
            "image_orientation": getattr(job, "image_orientation", "auto"),
            # 表格版式：xlsx_options = 这个任务自己存过的覆盖（空 = 跟随全局默认）；
            # xlsx_print_options = 打印那一刻真正给引擎的那一套（含选区地址），没有配置时 None。
            "xlsx_options": dict(getattr(job, "xlsx_options", None) or {}),
            "xlsx_print_options": pc.resolve_xlsx_print_options(
                getattr(self.cfg, "default_task_options", None),
                getattr(job, "xlsx_options", None)),
            # 演示文稿版式：ppt_options = 任务自己的覆盖（空 = 跟随全局默认）；
            # ppt_print_options = 真正给引擎的那一套（含默认值），没有配置时 None。
            "ppt_options": dict(getattr(job, "ppt_options", None) or {}),
            "ppt_print_options": pc.resolve_ppt_print_options(
                getattr(self.cfg, "default_task_options", None),
                getattr(job, "ppt_options", None)),
            "cost": round(cost, 2),
            "order_id": getattr(job, "order_id", None),
        }

    # ══════════════════════════════════════════════════════════════════
    # status / tabs
    # ══════════════════════════════════════════════════════════════════

    def op_status(self, params: dict) -> dict:
        win = self.win
        try:
            busy = bool(win._stack_busy())
        except Exception:
            busy = False
        printing = str(getattr(win, "_printing_tab_key", "") or "") if busy else ""
        api = getattr(win, "_agent_api", None)
        try:
            pending = int(api.pending()) if api is not None else 0
        except Exception:
            pending = 0
        notes = []
        if getattr(win, "_print_starting", False):
            notes.append("正在取号/上报订单")
        if getattr(win, "_closing", False):
            notes.append("程序正在退出")
        return {
            "app": "h_n-printer",
            "version": self.app_version,
            "pid": os.getpid(),
            "config_path": paths.config_path(),
            "tab_count": len(self._tabs()),
            "current_tab": str(win._current_tab),
            "printing_tab": printing,
            "busy": busy or bool(getattr(win, "_print_starting", False)),
            "stack_mode": bool(getattr(self.cfg, "duplex_stack_mode", False)),
            "printer_name": getattr(self.cfg, "printer_name", ""),
            "members": len(win._member_names()),
            "cloud_enabled": bool(getattr(self.cfg, "cloud_enabled", False)),
            "cloud_connected": bool(getattr(win, "_cloud_connected", False)),
            "pending_calls": pending,
            "notes": notes,
        }

    def op_tabs_list(self, params: dict) -> dict:
        tabs = self._tabs()
        keys = self.win._sorted_tab_keys(tabs)
        return {"current_tab": str(self.win._current_tab),
                "tabs": [self._brief(k, tabs[k]) for k in keys]}

    def op_tabs_get(self, params: dict) -> dict:
        key, tab = self._tab(params.get("tab"))
        data = self._brief(key, tab)
        data["jobs"] = [self._job_brief(i, j) for i, j in enumerate(tab.jobs)]
        return data

    def op_tabs_price_detail(self, params: dict) -> dict:
        """取「复制计费明细」那段原文，并为这一页落订单号 + reserved 预留单。

        小印发价（桥 `print_price_detail`）走这一条：和界面按钮 `_on_copy_detail` 是**同一份**
        GUI 逻辑（`MainWindow._price_detail_text`），所以未出纸也有正式单号，不再返回
        "没单号的占位文本"（2026-11 用户要求）。与打印/开单一致，无成员时拒绝建单。
        """
        key, tab = self._tab(params.get("tab"))
        if not tab.jobs:
            raise AgentOpError("empty", f"标签页 {key} 里没有文件，没有可发的计费明细")
        if not self.win._has_members():
            raise AgentOpError(
                "no_member",
                "当前没有可用成员，不能创建订单：先在打印工具「文件 → 收支统计 → 设置」添加成员")
        # 2026-12-20：页数没确认完（统计中 / 转换失败）时不能发价 —— 否则会把「≈」估算价
        # 取号落成 reserved 预留单，和界面「复制价格」共用同一道闸门。
        block_msg = self.win._price_copy_block_message(tab.jobs, "发价")
        if block_msg:
            raise AgentOpError("pages_pending", block_msg)
        # 正在打印的页：只取现有单号拼文本，不取号也不重报 —— 上报会把云端已 sent 的单
        # 打回 reserved（记录时点/状态全错）。
        inflight: list = []
        try:
            inflight = list(self.win._tab_jobs_in_flight(key) or [])
        except Exception:      # noqa: BLE001 —— 判定失败时按"不在打印"处理，与旧 body 一致
            inflight = []
        text, order_number = self.win._price_detail_text(key, create=not inflight)
        total, unknown, _pages = self._total(tab)
        try:
            client = self.win._cloud_client
            online = bool(client and client.is_connected() and client.api_url and client.auth_token)
        except Exception:      # noqa: BLE001
            online = False
        upper = str(order_number or "").upper()
        offline_number = bool(upper) and ("-L" in upper or upper.startswith("LOCAL-"))
        self.win._log(f"🤖 助手取计费明细（标签页 {key}）：订单号 "
                      f"{order_number or '(暂无单号)'}{'，预留单已建' if (online and not offline_number) else ''}")
        return {
            "tab": key,
            "text": text,
            "order_number": order_number,
            "online": online,
            "printing": bool(inflight),
            # 云端已经把这一单建成 reserved 占位（取号即建单，随后 reserved 上报补明细）
            "reserved": bool(order_number) and online and not offline_number,
            "offline_number": offline_number,
            "cost": total,
            "files": len(tab.jobs),
            "pages_unknown": unknown,
            "owner_name": getattr(tab, "owner_name", "") or "",
        }

    def op_tabs_create(self, params: dict) -> dict:
        prev = str(self.win._current_tab)
        key = self.win._new_tab()
        if not params.get("switch", True) and prev in self._tabs():
            # 助手在后台切页不置前（bring_to_front=False）：置前是给"要操作员看"的跳转
            # 留的，助手连切几次会把焦点从用户手上抢走（2026-11-18 口径）
            self.win._goto_tab(prev, bring_to_front=False)
        self.win._log(f"🤖 助手新建标签页 {key}")
        return {"tab": key, "current_tab": str(self.win._current_tab)}

    def op_tabs_update(self, params: dict) -> dict:
        key, tab = self._tab(params.get("tab"))
        self._require_writable(key, tab)
        cloud_locked = bool(self.win._is_cloud_order_tab(tab))
        fields = {k: params[k] for k in DELIVERY_FIELDS if k in params}
        if not fields:
            raise AgentOpError("invalid", f"没有可改的字段（可用: {', '.join(DELIVERY_FIELDS)}）")
        if cloud_locked and any(k != "remark" for k in fields):
            raise AgentOpError("cloud_locked", "这是云端订单的标签页，附加服务与归属由下单方决定，不能改")

        if "delivery_enabled" in fields:
            tab.delivery_enabled = bool(fields["delivery_enabled"])
        if "delivery_location" in fields:
            loc = _as_str(fields["delivery_location"], "delivery_location")
            if loc and loc not in self.cfg.delivery_percentages:
                raise AgentOpError("invalid", f"未知派送地点: {loc}（可选: "
                                              f"{', '.join(self.cfg.delivery_percentages)}）")
            tab.delivery_location = loc
        if "urgency" in fields:
            urg = _as_str(fields["urgency"], "urgency")
            if urg not in self.cfg.urgency_prices:
                raise AgentOpError("invalid", f"未知加急档: {urg}（可选: "
                                              f"{', '.join(self.cfg.urgency_prices)}）")
            tab.urgency = urg
        if "cover_page" in fields:
            tab.cover_page = bool(fields["cover_page"])
        if "cover_page_price" in fields:
            price = float(fields["cover_page_price"])
            if price < 0 or price > 100:
                raise AgentOpError("invalid", "cover_page_price 超出合理范围（0~100）")
            tab.cover_page_price = round(price, 2)
        if "owner_name" in fields:
            owner = _as_str(fields["owner_name"], "owner_name").strip()
            members = self.win._member_names()
            if owner and members and owner not in members:
                raise AgentOpError("invalid", f"未知成员: {owner}（可选: {', '.join(members)}）")
            tab.owner_name = owner
        if "is_admin_print" in fields:
            tab.is_admin_print = bool(fields["is_admin_print"])
        if "remark" in fields:
            tab.remark = _as_str(fields["remark"], "remark")

        if self._is_current(key):
            self.win._sync_tab_settings_to_ui(tab)
            self.win._refresh_tab_display()
        self.win._save_config()
        self.win._log(f"🤖 助手修改标签页 {key} 设置: "
                      f"{', '.join(sorted(fields))}")
        return self._brief(key, tab)

    def op_tabs_delete(self, params: dict) -> dict:
        key, tab = self._tab(params.get("tab"))
        if getattr(tab, "frozen", False) and not params.get("force"):
            raise AgentOpError("frozen", f"标签页 {key} 已冻结（已出过订单），"
                                         f"确实要删请传 force:true")
        try:
            inflight = self.win._tab_jobs_in_flight(key)
        except Exception:
            inflight = []
        if inflight:
            raise AgentOpError("busy", f"标签页 {key} 正在打印，不能删除")
        removed = self.win._remove_tabs([key], reason="智能助手删除标签页")
        try:
            self.win._rebuild_table()
            self.win._refresh_tab_display()
            self.win._sync_edit_enabled(False)
        except Exception as e:
            logger.warning(f"[agent-api] 删除后刷新界面失败: {e}")
        self.win._log(f"🤖 助手删除标签页 {key}")
        return {"removed": removed, "current_tab": str(self.win._current_tab)}

    def op_tabs_clear(self, params: dict) -> dict:
        key, tab = self._tab(params.get("tab"))
        self._require_writable(key, tab)
        removed = len(tab.jobs)
        tab.jobs = []
        self._save(key, tab.jobs)
        if self._is_current(key):
            self.win._rebuild_table()
            self.win._refresh_tab_display()
        self.win._log(f"🤖 助手清空标签页 {key} 的 {removed} 个文件")
        return {"removed": removed, "tab": key}

    def op_tabs_print(self, params: dict) -> dict:
        if not params.get("confirm"):
            raise AgentOpError("confirm_required",
                               "开始打印必须显式传 confirm:true（会在打印机上真的出纸）")
        key, tab = self._tab(params.get("tab"))
        win = self.win
        if getattr(tab, "frozen", False):
            raise AgentOpError("frozen", f"标签页 {key} 已打印过（冻结），不能重复打印")
        if not tab.jobs:
            raise AgentOpError("invalid", f"标签页 {key} 里没有文件")
        if not win._has_members():
            raise AgentOpError("no_member", "本机还没有成员（订单必须归属某个成员），"
                                            "请在 收支统计 → 设置 里添加")
        try:
            busy = bool(win._stack_busy())
        except Exception:
            busy = False
        if busy or getattr(win, "_print_starting", False):
            raise AgentOpError("busy", "打印机上还有任务在跑（或正在取号），稍后再试")
        pending = win._pending_page_count_stats(tab.jobs)
        if pending:
            raise AgentOpError("pages_pending", f"还有 {len(pending)} 个文件正在统计页数"
                                                f"（{'、'.join(pending[:3])}），等一下再打")
        for j in tab.jobs:                     # 先自己校验，别让 _start_print_worker 弹框
            total = int(getattr(j, "page_count", 0) or 0)
            raw = (getattr(j, "page_range", "") or "").strip()
            if total > 0 and raw and not pc._parse_range_parts(raw, total):
                raise AgentOpError("invalid", f"文件「{getattr(j, 'display_name', '')}」"
                                              f"的页码范围无效: {raw}")

        if not self._is_current(key):
            self.win._goto_tab(key, bring_to_front=False)
        ok = win._start_print_worker(list(tab.jobs), tab_key=key, interactive=False)
        if not ok:
            raise AgentOpError("print_blocked", "打印没有启动（可能忙/被拦），详见程序日志")
        self.win._log(f"🤖 助手开始打印标签页 {key}（{len(tab.jobs)} 个文件）")
        return {"started": True, "tab": key, "files": len(tab.jobs)}

    # ══════════════════════════════════════════════════════════════════
    # files
    # ══════════════════════════════════════════════════════════════════

    def _check_paths(self, raw) -> list:
        if not isinstance(raw, list) or not raw:
            raise AgentOpError("invalid", "paths 必须是非空字符串数组")
        if len(raw) > MAX_FILES_PER_CALL:
            raise AgentOpError("invalid", f"一次最多 {MAX_FILES_PER_CALL} 个文件")
        out, bad = [], []
        seen = set()
        for item in raw:
            if not isinstance(item, str) or not item.strip():
                raise AgentOpError("invalid", f"paths 里有非字符串项: {item!r}")
            path = os.path.abspath(item.strip().strip('"'))
            key = os.path.normcase(path)
            if key in seen:
                continue
            seen.add(key)
            if not os.path.isfile(path):
                bad.append(f"{path}（不存在或不是文件）")
                continue
            ext = _norm_ext(path)
            if ext in HTML_EXTS:
                bad.append(f"{os.path.basename(path)}（本工具已不支持 HTML，请另存为 PDF/DOCX）")
                continue
            if ext not in ALLOWED_EXTS:
                bad.append(f"{os.path.basename(path)}（不支持的格式 {ext or '无扩展名'}）")
                continue
            out.append(path)
        if bad:
            raise AgentOpError("invalid", "这些文件不能加入: " + "；".join(bad[:5]))
        return out

    def op_files_add(self, params: dict) -> dict:
        paths = self._check_paths(params.get("paths"))
        options = params.get("options") or {}
        self._check_job_options(options)

        win = self.win
        prev = str(win._current_tab)
        if params.get("new_tab"):
            key = win._new_tab()
        else:
            key, _tab = self._tab(params.get("tab"))
            if not self._is_current(key) and not win._goto_tab(key, bring_to_front=False):
                raise AgentOpError("not_found", f"标签页 {key} 打不开")

        tab = self._tabs().get(key)
        if tab is None:
            raise AgentOpError("not_found", f"标签页 {key} 不存在")
        if getattr(tab, "frozen", False):
            raise AgentOpError("frozen", f"标签页 {key} 已冻结（已出过订单），不能加文件")

        before = list(tab.jobs)
        try:
            win._add_files_to_table(paths)
            # 2026-11-17：添加文件已改为后台线程（复制/解析在 StageFilesWorker 里）。
            # 这里必须等它落地，否则下面读到的 jobs 还是空的，接口会误报"没有文件被加入"。
            _wait_idle = getattr(win, "_wait_staging_idle", None)
            if callable(_wait_idle):
                _wait_idle(120.0)
        except Exception as e:
            logger.exception(f"[agent-api] 添加文件异常: {e}")
            raise AgentOpError("internal", f"添加文件失败: {e}")
        jobs = win._get_current_jobs()
        added = [j for j in jobs if all(j is not b for b in before)]
        if not added:
            raise AgentOpError("rejected",
                               "没有文件被加入（可能已在当前标签页里，或全部被拒；详见程序日志）")
        try:
            if options:
                for job in added:
                    self._apply_job_options(job, options)
                win._set_current_jobs(jobs)
                rows = [i for i, j in enumerate(jobs) if any(j is a for a in added)]
                self._refresh_rows(key, jobs, rows)
        except AgentOpError:
            # 参数不合法就别留半个文件在列表里：把这次加进来的原样撤掉
            keep = [j for j in jobs if all(j is not a for a in added)]
            win._set_current_jobs(keep)
            win._rebuild_table()
            raise
        if not params.get("switch", True) and prev in self._tabs() and prev != key:
            win._goto_tab(prev, bring_to_front=False)
        names = "、".join((getattr(j, "display_name", "") or os.path.basename(j.file_path))
                         for j in added[:3])
        more = f" 等 {len(added)} 个" if len(added) > 3 else ""
        win._log(f"🤖 助手往标签页 {key} 加入 {names}{more}")
        return {"tab": key, "added": len(added), "requested": len(paths),
                "jobs": [self._job_brief(i, j) for i, j in enumerate(jobs) if any(j is a for a in added)],
                "brief": self._brief(key, tab)}

    def op_files_update(self, params: dict) -> dict:
        key, tab = self._tab(params.get("tab"))
        self._require_writable(key, tab)
        index = _as_int(params.get("index"), "index")
        if not (0 <= index < len(tab.jobs)):
            raise AgentOpError("not_found", f"标签页 {key} 没有第 {index} 个文件"
                                            f"（共 {len(tab.jobs)} 个，序号从 0 开始）")
        options = {k: params[k] for k in JOB_FIELDS if k in params}
        if not options:
            raise AgentOpError("invalid", f"没有可改的字段（可用: {', '.join(JOB_FIELDS)}）")
        self._check_job_options(options)
        job = tab.jobs[index]
        self._require_xlsx_job(job, options)
        self._require_ppt_job(job, options)
        self._apply_job_options(job, options)
        self._save(key, tab.jobs)
        self._refresh_rows(key, tab.jobs, [index])
        name = getattr(job, "display_name", "") or os.path.basename(job.file_path or "")
        self.win._log(f"🤖 助手修改标签页 {key} 第 {index} 个文件（{name}）: "
                      f"{', '.join(sorted(options))}")
        return self._job_brief(index, job)

    def op_files_remove(self, params: dict) -> dict:
        key, tab = self._tab(params.get("tab"))
        self._require_writable(key, tab)
        index = _as_int(params.get("index"), "index")
        if not (0 <= index < len(tab.jobs)):
            raise AgentOpError("not_found", f"标签页 {key} 没有第 {index} 个文件")
        job = tab.jobs.pop(index)
        self._save(key, tab.jobs)
        if self._is_current(key):
            self.win._rebuild_table()
            self.win._update_total_cost()
        name = getattr(job, "display_name", "") or os.path.basename(job.file_path or "")
        self.win._log(f"🤖 助手从标签页 {key} 移除文件（{name}）")
        return {"tab": key, "removed": name, "files": len(tab.jobs)}

    # ══════════════════════════════════════════════════════════════════
    # 文件顺序 / 捆绑集合（2026-12-01 本地列表有了排序与集合，助手也要能用）
    # ══════════════════════════════════════════════════════════════════

    @staticmethod
    def _job_name(job) -> str:
        return getattr(job, "display_name", "") or os.path.basename(job.file_path or "")

    def _order_snapshot(self, jobs: list) -> list:
        """列表顺序的可读快照：下标 + 名字 + 集合 id（没有集合就是空串）。"""
        return [{"index": i, "name": self._job_name(j),
                 "bundle_id": str(getattr(j, "bundle_id", "") or "")}
                for i, j in enumerate(jobs)]

    @staticmethod
    def _block_range(jobs: list, index: int) -> tuple:
        """(start, end)：文件所在「块」的范围。属于集合 ⇒ 整个连续成员一起动。"""
        bid = str(getattr(jobs[index], "bundle_id", "") or "")
        start = end = index
        if not bid:
            return start, end
        while start > 0 and str(getattr(jobs[start - 1], "bundle_id", "") or "") == bid:
            start -= 1
        while end < len(jobs) - 1 and str(getattr(jobs[end + 1], "bundle_id", "") or "") == bid:
            end += 1
        return start, end

    def _guard_local_order(self, jobs: list) -> None:
        """云端订单的顺序在手机端定稿，本机不能改（与 GUI 同一条口径）。"""
        for job in jobs:
            if (int(getattr(job, "task_id", 0) or 0) > 0
                    or int(getattr(job, "order_id", 0) or 0) > 0):
                raise AgentOpError("cloud_order",
                                   "这一单来自云端，顺序在手机端定稿，本地不能改")

    def _commit_order(self, key: str, tab, jobs: list, log_text: str = "") -> None:
        """把新顺序落地：写配置 → 当前页重建表格 → 记日志。"""
        tab.jobs = list(jobs)
        self._save(key, tab.jobs)
        if self._is_current(key):
            self.win._rebuild_table()
            self.win._update_total_cost()
        if log_text:
            self.win._log(log_text)

    def op_files_reorder(self, params: dict) -> dict:
        """把第 index 个文件（连同它所在的集合）挪到 target / delta / top / bottom。"""
        key, tab = self._tab(params.get("tab"))
        self._require_writable(key, tab)
        jobs = list(getattr(tab, "jobs", []) or [])
        if not jobs:
            raise AgentOpError("invalid", f"标签页 {key} 里没有文件")
        index = _as_int(params.get("index"), "index")
        if not (0 <= index < len(jobs)):
            raise AgentOpError("not_found", f"标签页 {key} 没有第 {index} 个文件"
                                            f"（共 {len(jobs)} 个，序号从 0 开始）")
        self._guard_local_order(jobs)
        start, end = self._block_range(jobs, index)
        block = jobs[start:end + 1]
        rest = jobs[:start] + jobs[end + 1:]

        target = None
        if "target" in params and params.get("target") is not None:
            target = _as_int(params.get("target"), "target")
        elif "delta" in params and params.get("delta") is not None:
            delta = _as_int(params.get("delta"), "delta")
            if delta not in (-1, 1):
                raise AgentOpError("invalid", "delta 只能是 -1（上移）或 1（下移）")
            if delta < 0:
                if start <= 0:
                    raise AgentOpError("invalid", "已经在最上面了")
                target = start - 1
            else:
                if end >= len(jobs) - 1:
                    raise AgentOpError("invalid", "已经在最下面了")
                target = start + 1
        else:
            pos = str(params.get("position") or "").strip().lower()
            if pos in ("top", "first"):
                target = 0
            elif pos in ("bottom", "last"):
                target = len(rest)
            else:
                raise AgentOpError("invalid",
                                   "缺少目标位置：给 target（下标）/ delta（-1 或 1）/ "
                                   "position（top 或 bottom）之一")
        target = max(0, min(int(target), len(rest)))
        new_jobs = rest[:target] + block + rest[target:]
        if [id(j) for j in new_jobs] == [id(j) for j in jobs]:
            return {"tab": key, "changed": False, "files": self._order_snapshot(jobs)}
        self._commit_order(key, tab, new_jobs,
                           f"🤖 助手把标签页 {key} 的「{self._job_name(block[0])}」"
                           f"挪到第 {target} 位（动了 {len(block)} 个文件）")
        fresh = list(getattr(self._tabs().get(key), "jobs", []) or [])
        return {"tab": key, "changed": True, "moved": len(block),
                "start": target, "files": self._order_snapshot(fresh)}

    def op_files_bundle(self, params: dict) -> dict:
        """把 indices 里的文件捆成一个集合（不连续的先聚成一块）。"""
        key, tab = self._tab(params.get("tab"))
        self._require_writable(key, tab)
        jobs = list(getattr(tab, "jobs", []) or [])
        self._guard_local_order(jobs)
        raw = params.get("indices")
        if not isinstance(raw, list) or not raw:
            raise AgentOpError("invalid", "indices 必须是下标数组，例如 [0, 2, 3]")
        rows = sorted({_as_int(v, "indices") for v in raw})
        for r in rows:
            if not (0 <= r < len(jobs)):
                raise AgentOpError("not_found", f"没有第 {r} 个文件（共 {len(jobs)} 个）")
        if len(rows) < 2:
            raise AgentOpError("invalid", "至少 2 个文件才能捆成集合")
        for r in rows:
            if str(getattr(jobs[r], "bundle_id", "") or ""):
                raise AgentOpError("invalid",
                                   f"第 {r} 个文件已经在某个集合里了（先 files.unbundle）")
        ids = {id(jobs[r]) for r in rows}
        first = rows[0]
        if rows[-1] - first + 1 != len(rows):
            # 不连续：先把它们聚成连续一块（落在首个选中位置），再捆
            picked = [j for j in jobs if id(j) in ids]
            rest = [j for j in jobs if id(j) not in ids]
            jobs = rest[:first] + picked + rest[first:]
        bid = tab_bundles.new_id()
        label = _as_str(params.get("label"), "label") if params.get("label") else ""
        for job in jobs:
            if id(job) in ids:
                job.bundle_id = bid
        self._commit_order(key, tab, jobs,
                           f"🤖 助手把 {len(ids)} 个文件捆成集合（标签页 {key}）")
        try:
            self.win._save_bundles(key)
            if label:
                # 标签存在 tab_bundles.json 里（PrintJob 上没有这个字段）
                tab_bundles.rename(self.win._bundles, key, bid, label)
                tab_bundles.save(self.win._config_path, self.win._bundles)
        except Exception as e:
            logger.warning(f"[agent-api] 集合落盘失败: {e}")
        fresh = list(getattr(self._tabs().get(key), "jobs", []) or [])
        return {"tab": key, "bundle_id": bid, "members": len(ids),
                "files": self._order_snapshot(fresh)}

    def op_files_unbundle(self, params: dict) -> dict:
        """解绑：给 bundle_id（整组）或 index（所在组）之一。"""
        key, tab = self._tab(params.get("tab"))
        self._require_writable(key, tab)
        jobs = list(getattr(tab, "jobs", []) or [])
        self._guard_local_order(jobs)
        bid = ""
        if params.get("bundle_id"):
            bid = _as_str(params.get("bundle_id"), "bundle_id")
        else:
            idx = _as_int(params.get("index"), "index")
            if not (0 <= idx < len(jobs)):
                raise AgentOpError("not_found", f"标签页 {key} 没有第 {idx} 个文件")
            bid = str(getattr(jobs[idx], "bundle_id", "") or "")
            if not bid:
                raise AgentOpError("not_found", f"第 {idx} 个文件不在任何集合里")
        if not bid:
            raise AgentOpError("invalid", "没给 bundle_id，也没给 index")
        freed = 0
        for job in jobs:
            if str(getattr(job, "bundle_id", "") or "") == bid:
                job.bundle_id = ""
                freed += 1
        if not freed:
            raise AgentOpError("not_found", f"标签页 {key} 里没有集合 {bid}")
        self._commit_order(key, tab, jobs,
                           f"🤖 助手解绑集合（标签页 {key}，{freed} 个文件）")
        try:
            self.win._save_bundles(key)
        except Exception as e:
            logger.warning(f"[agent-api] 集合落盘失败: {e}")
        return {"tab": key, "bundle_id": bid, "freed": freed,
                "files": self._order_snapshot(list(getattr(tab, "jobs", []) or []))}

    def op_bundles_list(self, params: dict) -> dict:
        """列出某标签页上的集合（成员按当前顺序）。只读。"""
        key, tab = self._tab(params.get("tab"))
        jobs = list(getattr(tab, "jobs", []) or [])
        labels = {}
        try:
            for item in tab_bundles.bundles_for(getattr(self.win, "_bundles", None) or {},
                                                str(key)):
                labels[str(item.get("id") or "")] = str(item.get("label") or "")
        except Exception as e:
            logger.warning(f"[agent-api] 读取集合标签失败: {e}")
        groups = {}
        for i, job in enumerate(jobs):
            bid = str(getattr(job, "bundle_id", "") or "")
            if not bid:
                continue
            groups.setdefault(bid, []).append(
                {"index": i, "name": self._job_name(job)})
        out = [{"bundle_id": bid,
                "label": labels.get(bid, ""),
                "members": members}
               for bid, members in groups.items()]
        return {"tab": key, "count": len(out), "bundles": out}

    # ══════════════════════════════════════════════════════════════════
    # 云端口（只读）：给小印看云端订单数据
    # ══════════════════════════════════════════════════════════════════

    # 这些字段原样透传给后端 /api/printer/orders（后端负责校验与拼 SQL）
    CLOUD_QUERY_FIELDS = ("order", "status", "source", "owner", "file", "since", "until")

    def _cloud_ready(self):
        """取云端口要用的 (client, api_url, token)；没连云端就报 cloud_off。

        token 一律用 `auth_token`（本机设备 token 优先），**不是** `client.token`
        （全局口令，2026-11-04 轮换后已失效 → 取号/上报 403 的根因）。
        """
        client = getattr(self.win, "_cloud_client", None)
        if client is None:
            raise AgentOpError("cloud_off", "云打印未启用（先在设置里连接云端）")
        api_url = str(getattr(client, "api_url", "") or "").rstrip("/")
        token = str(getattr(client, "auth_token", "") or "")
        if not api_url or not token:
            raise AgentOpError("cloud_off", "云端未配置（api_url 或设备 token 为空）")
        return client, api_url, token

    def _http_get_json(self, url: str, params: dict, token: str,
                       client_id: str = "", timeout: float = 20.0) -> dict:
        """在主线程里发一次只读 GET：网络在后台线程跑，主线程一边泵事件一边等。

        为什么不在主线程直接阻塞 requests：本 op 由 QTimer 泵在 GUI 主线程执行，
        网络卡住时整个窗口会"未响应"（用户以为程序挂了）。取号/上报路径也是同样写法。
        网络层失败一律抛 cloud_timeout，云端明确拒绝抛 cloud_error。
        """
        from cloud_client import auth_headers     # 晚导入：避免 op 模块加载就拖起 Qt

        box: dict = {}

        def _worker():
            try:
                resp = http_requests.get(url, headers=auth_headers(token, client_id),
                                         params=params, timeout=timeout)
                box["status"] = resp.status_code
                try:
                    box["data"] = resp.json()
                except ValueError:
                    box["text"] = (resp.text or "")[:300]
            except Exception as exc:              # 网络层任何失败都归为"连不上"
                box["error"] = f"{type(exc).__name__}: {exc}"

        th = threading.Thread(target=_worker, name="agent-cloud-get", daemon=True)
        th.start()
        from PySide6.QtCore import QCoreApplication, QEventLoop
        deadline = time.monotonic() + timeout + 2.0
        while th.is_alive() and time.monotonic() < deadline:
            QCoreApplication.processEvents(QEventLoop.ExcludeUserInputEvents)
            time.sleep(0.02)
        if th.is_alive():
            raise AgentOpError("cloud_timeout", f"云端 {timeout:.0f}s 内没有响应（网络不通？）")
        if "error" in box:
            raise AgentOpError("cloud_timeout", f"连不上云端：{box['error']}")
        status = int(box.get("status") or 0)
        data = box.get("data")
        if not isinstance(data, dict):
            raise AgentOpError("cloud_error",
                              f"云端返回非 JSON（HTTP {status}）：{box.get('text', '')}")
        if status >= 400 or not data.get("success", False):
            raise AgentOpError("cloud_error",
                              str(data.get("message") or f"云端 HTTP {status}"))
        return data

    def op_cloud_orders(self, params: dict) -> dict:
        """查看云端订单数据（只读、**不限时间**）：默认全量历史，可按订单号/状态/来源/
        归属/文件名/时间段过滤。

        返回 `{orders, total, limit, offset, since, until, summary}`；每张订单卡的字段与
        界面「最近订单」一致（页数/张数/金额同一份口径，见后端 `_order_view_dict`）。
        """
        client, api_url, token = self._cloud_ready()
        query: dict = {}
        for key in self.CLOUD_QUERY_FIELDS:
            val = params.get(key)
            if val is None:
                continue
            text = str(val).strip()
            if text:
                query[key] = text
        for key in ("limit", "offset"):
            if params.get(key) is not None:
                query[key] = str(_as_int(params.get(key), key))
        data = self._http_get_json(f"{api_url}/api/printer/orders", query, token,
                                   str(getattr(client, "client_id", "") or ""))
        return {
            "orders": data.get("orders") or [],
            "total": int(data.get("total") or 0),
            "limit": int(data.get("limit") or 0),
            "offset": int(data.get("offset") or 0),
            "since": str(data.get("since") or ""),
            "until": str(data.get("until") or ""),
            "summary": data.get("summary") or {},
        }

    # ══════════════════════════════════════════════════════════════════
    # 云端订单归属调整（唯一需要「人在场」的写路径）
    # ══════════════════════════════════════════════════════════════════

    # 弹窗最多等这么久：必须明显短于 agent_api 的 60s 调用超时，否则调用方先收到
    # 504、操作员随后才输完密码，动作照样落地，结果就对不上了。
    APPROVAL_TIMEOUT_SEC = 30.0
    APPROVAL_HTTP_TIMEOUT = 20.0

    def op_cloud_order_owner(self, params: dict) -> dict:
        """调整一张云端订单的归属用户（改 `orders.openid`，不是本地展示归属）。

        params: `order`（订单号或 order_id）、目标用户二选一 —— `user`（昵称 /
        openid）或 `openid`；可选 `by`（留痕操作人，默认「智能助手」）。

        安全模型：助手手里只有设备 token，直连后端就能改，所以本 op **故意不直连**，
        而是走本地收支清算代理 —— 必须由操作员在弹窗里输入财务密码，密码只用于换一次
        `orderstatus` 会话，用完立即作废；密码不落盘、不进日志。
        """
        started = time.monotonic()
        raw_order = params.get("order", params.get("order_id"))
        if not isinstance(raw_order, str) or not raw_order.strip():
            raise AgentOpError("invalid", "order 必须是订单号或 order_id（非空字符串）")
        order_ref = raw_order.strip()

        raw_openid = params.get("openid")
        raw_user = params.get("user")
        if raw_openid is not None and not isinstance(raw_openid, str):
            raise AgentOpError("invalid", "openid 必须是字符串")
        if raw_user is not None and not isinstance(raw_user, str):
            raise AgentOpError("invalid", "user 必须是字符串")
        openid_arg = (raw_openid or "").strip()
        user_arg = (raw_user or "").strip()
        if bool(openid_arg) == bool(user_arg):
            raise AgentOpError("invalid", "openid 与 user 必须且只能给一个")

        by = params.get("by")
        by = by.strip()[:32] if isinstance(by, str) else "智能助手"
        by = by or "智能助手"

        client, api_url, token = self._cloud_ready()
        client_id = str(getattr(client, "client_id", "") or "")

        orders = self.op_cloud_orders({"order": order_ref, "limit": 5}).get("orders") or []
        pick = self._match_single_order(orders, order_ref)
        oid = pick.get("order_id")
        if not oid:
            raise AgentOpError("cloud_error", "云端订单卡缺少 order_id")
        if str(pick.get("source") or "") == "local":
            raise AgentOpError("invalid", "本地订单没有云端用户归属，不能这样改")

        target = self._resolve_owner_target(api_url, token, client_id,
                                            openid_arg, user_arg)

        pwd = self._ask_finance_password(pick, target)
        if not pwd:
            raise AgentOpError("approval_denied",
                               "操作员未批准本次归属调整（取消或等待超时）")

        server = self._ensure_stats_server()
        if str(getattr(server, "finance_mode", "")) != "cloud":
            raise AgentOpError("cloud_off", "收支清算当前为本地模式，无法调整云端订单归属")

        # 调用方（agent_api HTTP 线程）默认只等 60s；这里把「开始写」卡在 38s 内，
        # 再留 20s 给代理 HTTP（代理自身读超时 15s） —— 否则会出现「调用方已收到 timeout、动作却照样落地」。
        if time.monotonic() - started > 38.0:
            raise AgentOpError("approval_denied",
                               "操作员批准得太晚，本次未改动（请重新发起）")

        unlocked = server.finance.unlock("orderstatus", pwd)
        if not unlocked.get("ok"):
            code = str(unlocked.get("code") or "")
            msg = str(unlocked.get("message") or "财务密码校验失败")
            if code in ("needs_setup", "default_password"):
                raise AgentOpError("needs_setup",
                                   msg + "（请先在「收支清算 → 设置 → 敏感模块密码」里设置）")
            raise AgentOpError("wrong_password", msg)

        session = str(unlocked.get("session") or "")
        try:
            resp = self._http_post_json(
                f"{server.url}/api/proxy/admin/order_user",
                {"order_id": str(oid), "openid": target["openid"], "by": by},
                {"X-Launch-Token": server.launch_token, "X-Finance-Session": session},
                timeout=self.APPROVAL_HTTP_TIMEOUT)
        finally:
            # 这次会话只为一次写入而换，用完立刻作废（页面自己的会话不受影响）
            try:
                server.finance.revoke_session(session)
            except Exception:
                pass

        if not resp.get("success", False):
            raise AgentOpError("cloud_error",
                               str(resp.get("message") or "代理拒绝了本次调整"))

        out = {
            "order_id": resp.get("order_id") or oid,
            "order_number": pick.get("order_number") or "",
            "previous_openid": str(resp.get("previous_openid") or ""),
            "openid": str(resp.get("openid") or target["openid"]),
            "nickname": str(resp.get("nickname") or target.get("nickname") or ""),
            "manual_user_by": str(resp.get("manual_user_by") or by),
            "manual_user_at": str(resp.get("manual_user_at") or ""),
        }
        try:
            self.win._log(f"🤖 助手调整订单 {out['order_number'] or ('#' + str(out['order_id']))} "
                          f"的归属用户：{pick.get('owner') or out['previous_openid'] or '(空)'} → "
                          f"{out['nickname'] or out['openid']}")
        except Exception:
            pass
        return out

    @staticmethod
    def _match_single_order(orders, ref: str) -> dict:
        if not orders:
            raise AgentOpError("not_found", f"没找到订单 {ref}")
        exact = [o for o in orders
                 if str(o.get("order_number") or "") == ref
                 or str(o.get("order_id") or "") == ref]
        if len(exact) == 1:
            return exact[0]
        if len(orders) == 1:
            return orders[0]
        raise AgentOpError("invalid", f"订单 {ref} 匹配到 {len(orders)} 张，请给完整订单号")

    def _resolve_owner_target(self, api_url: str, token: str, client_id: str,
                              openid_arg: str, user_arg: str) -> dict:
        """把「目标用户」解析成 openid：先取云端可调整名单（revenue 里同一份）。"""
        today = time.strftime("%Y-%m-%d")
        body = self._http_get_json(f"{api_url}/api/admin/statistics/revenue",
                                   {"start_date": today, "end_date": today},
                                   token, client_id)
        payload = body.get("data") if isinstance(body.get("data"), dict) else body
        users = payload.get("assignable_users") or []
        if not isinstance(users, list):
            users = []

        def _label(u):
            nick = str(u.get("nickname") or "").strip() or "未命名"
            oid = str(u.get("openid") or "")
            return f"{nick}（{oid[:8]}…）" if oid else nick

        if openid_arg:
            for u in users:
                if str(u.get("openid") or "") == openid_arg:
                    return {"openid": openid_arg,
                            "nickname": str(u.get("nickname") or "")}
            raise AgentOpError("not_found",
                               f"目标用户 {openid_arg} 不在可调整名单里（已移除/设备账号除外）")

        needle = user_arg.casefold()
        hits = []
        for u in users:
            nick = str(u.get("nickname") or "")
            oid = str(u.get("openid") or "")
            if oid == user_arg or (nick and nick.casefold() == needle):
                hits = [u]
                break
            if nick and needle in nick.casefold():
                hits.append(u)
        if not hits:
            raise AgentOpError("not_found", f"没找到用户「{user_arg}」")
        if len(hits) > 1:
            names = "、".join(_label(u) for u in hits[:8])
            raise AgentOpError("invalid",
                               f"「{user_arg}」匹配到多个用户：{names}（请给更完整的昵称或 openid）")
        return {"openid": str(hits[0].get("openid") or ""),
                "nickname": str(hits[0].get("nickname") or "")}

    def _ask_finance_password(self, order: dict, target: dict) -> str:
        """弹窗要财务密码；取消/超时返回空串（由调用方转成 approval_denied）。"""
        from PySide6.QtCore import QTimer
        from PySide6.QtWidgets import QInputDialog, QLineEdit

        num = order.get("order_number") or ("#" + str(order.get("order_id") or ""))
        label = (
            f"订单 {num}\n"
            f"当前用户：{order.get('owner') or '（未知）'}\n"
            f"改为：{target.get('nickname') or target.get('openid')}\n\n"
            f"请输入财务密码批准（{int(self.APPROVAL_TIMEOUT_SEC)} 秒内有效）。\n"
            "密码只用于这一次调整，不会保存。"
        )
        dlg = QInputDialog(self.win)
        from window_state_guard import lock_resize
        lock_resize(dlg)
        dlg.setWindowTitle("智能助手：调整订单归属")
        dlg.setLabelText(label)
        dlg.setTextEchoMode(QLineEdit.Password)
        dlg.setOkButtonText("确认调整")
        dlg.setCancelButtonText("拒绝")
        timer = QTimer(dlg)
        timer.setSingleShot(True)
        timer.timeout.connect(dlg.reject)
        timer.start(int(self.APPROVAL_TIMEOUT_SEC * 1000))
        ok = dlg.exec() == QInputDialog.Accepted
        timer.stop()
        return (dlg.textValue() or "").strip() if ok else ""

    def _ensure_stats_server(self):
        ensure = getattr(self.win, "_ensure_stats_server", None)
        if ensure is None:
            raise AgentOpError("finance_error", "打印工具版本过旧：缺少收支清算服务入口")
        try:
            return ensure()
        except AgentOpError:
            raise
        except Exception as exc:
            raise AgentOpError("finance_error",
                               f"本地收支清算服务启动失败：{type(exc).__name__}: {exc}")

    def _http_post_json(self, url: str, payload: dict, headers: dict,
                        timeout: float = 10.0) -> dict:
        """主线程里发一次本地 POST（后台线程跑网络，主线程泵事件），口径同 `_http_get_json`。"""
        box: dict = {}

        def _worker():
            try:
                resp = http_requests.post(url, json=payload, headers=headers, timeout=timeout)
                box["status"] = resp.status_code
                try:
                    box["data"] = resp.json()
                except ValueError:
                    box["text"] = (resp.text or "")[:300]
            except Exception as exc:
                box["error"] = f"{type(exc).__name__}: {exc}"

        th = threading.Thread(target=_worker, name="agent-finance-post", daemon=True)
        th.start()
        from PySide6.QtCore import QCoreApplication, QEventLoop
        deadline = time.monotonic() + timeout + 2.0
        while th.is_alive() and time.monotonic() < deadline:
            QCoreApplication.processEvents(QEventLoop.ExcludeUserInputEvents)
            time.sleep(0.02)
        if th.is_alive():
            raise AgentOpError("finance_timeout", "本地财务服务没有响应")
        if "error" in box:
            raise AgentOpError("finance_error", f"连不上本地财务服务：{box['error']}")
        data = box.get("data")
        if not isinstance(data, dict):
            raise AgentOpError("finance_error",
                               f"本地财务服务返回非 JSON（HTTP {box.get('status')}）")
        return data

    # ══════════════════════════════════════════════════════════════════
    # 单文件参数（与界面编辑面板同一口径）
    # ══════════════════════════════════════════════════════════════════

    def _check_xlsx_options(self, value) -> None:
        """校验表格版式参数（`job.xlsx_options` 那一套，15 个键）。

        校验分两层：先按声明类型/范围逐项挡（错误消息直接指到 `xlsx_options.<键>`），
        再交给 `printer_config._coerce_xlsx_options` 归一一次 —— 归一后的值才是真正写进
        任务、真正进缓存 key 的那份，**用归一结果做跨字段判据**才不会出现「原始值合法、
        归一后却丢了」的漏网。特别是「选定区域」：地址必须现在就能被引擎识别，否则用户
        选了这一档、打印时才发现没生效，纸已经按整张表出去了。
        """
        if value in (None, {}):
            return
        if not isinstance(value, dict):
            raise AgentOpError("invalid", "xlsx_options 必须是 JSON 对象（键见文档）")
        unknown = set(value) - set(pc.XLSX_OPTION_KEYS)
        if unknown:
            raise AgentOpError("invalid",
                               f"xlsx_options 里有未知键: {', '.join(sorted(unknown))}"
                               f"（可用: {', '.join(pc.XLSX_OPTION_KEYS)}）")
        for key in ("paper", "orientation", "fit", "print_range", "worksheet", "selection"):
            if key in value and not isinstance(value[key], str):
                raise AgentOpError("invalid", f"xlsx_options.{key} 必须是字符串")
        for key, (low, high) in (("margin_top_cm", (0.0, 20.0)),
                                 ("margin_bottom_cm", (0.0, 20.0)),
                                 ("margin_left_cm", (0.0, 20.0)),
                                 ("margin_right_cm", (0.0, 20.0)),
                                 ("header_cm", (0.0, 10.0)),
                                 ("footer_cm", (0.0, 10.0)),
                                 ("scale", (10.0, 400.0))):
            if key not in value:
                continue
            try:
                num = float(value[key])
            except (TypeError, ValueError):
                raise AgentOpError("invalid", f"xlsx_options.{key} 必须是数字（收到 {value[key]!r}）")
            if not (low <= num <= high):
                raise AgentOpError("invalid",
                                   f"xlsx_options.{key} 超出范围 {low:g}~{high:g}（收到 {num:g}）")
        for key in ("center_h", "center_v"):
            if key in value and not isinstance(value[key], bool):
                raise AgentOpError("invalid", f"xlsx_options.{key} 必须是 true / false")

        norm = pc._coerce_xlsx_options(value)      # 归一后才是真正生效的一套
        print_range = str(norm.get("print_range") or "active")
        selection = str(norm.get("selection") or "")
        if print_range == "selection":
            if not selection:
                raise AgentOpError(
                    "invalid",
                    "print_range 选 selection（选定区域）时必须同时给 selection 地址，"
                    "例如 {\"xlsx_options\": {\"print_range\": \"selection\", "
                    "\"selection\": \"A1:F20\"}}")
            import xlsx_printer as xp              # 晚导入：纯标准库模块，这里只借地址解析
            if not xp.is_selection_address(selection):
                raise AgentOpError(
                    "invalid",
                    f"selection 地址无法识别: {selection!r}"
                    f"（例 A1:F20 / Sheet1!A1:F20 / A1:B2,D5:E9）")
        elif selection:
            raise AgentOpError(
                "invalid",
                f"xlsx_options.selection 只在 print_range=selection 时有意义"
                f"（当前 print_range={print_range}）")

    @staticmethod
    def _require_xlsx_job(job, options) -> None:
        """`xlsx_options` 只对表格文件有效；在写任何字段之前先判，避免"份数已改、版式报错"。"""
        if "xlsx_options" not in options:
            return
        ext = _norm_ext(job.file_path or getattr(job, "source_path", "") or "")
        if ext not in XLSX_EXTS:
            name = getattr(job, "display_name", "") or os.path.basename(job.file_path or "")
            raise AgentOpError("invalid",
                               f"「{name}」不是表格文件（{ext or '无扩展名'}），"
                               f"xlsx_options 只对 .xls/.xlsx 生效")

    def _check_ppt_options(self, value) -> None:
        """校验演示文稿版式参数（`job.ppt_options` 那一套，5 个键）。

        与 xlsx_options 同一原则：先按声明类型/枚举逐项挡，再交给
        `printer_config._coerce_ppt_options` 归一 —— 非法值绝不静默变默认。
        """
        if value in (None, {}):
            return
        if not isinstance(value, dict):
            raise AgentOpError("invalid", "ppt_options 必须是 JSON 对象（键见文档）")
        unknown = set(value) - set(pc.PPT_OPTION_KEYS)
        if unknown:
            raise AgentOpError("invalid",
                               f"ppt_options 里有未知键: {', '.join(sorted(unknown))}"
                               f"（可用: {', '.join(pc.PPT_OPTION_KEYS)}）")
        if "layout" in value and str(value["layout"]) not in ("slides", "handouts", "notes", "outline"):
            raise AgentOpError("invalid",
                               "ppt_options.layout 只能是 slides / handouts / notes / outline")
        if "slides_per_page" in value:
            try:
                spp = int(value["slides_per_page"])
            except (TypeError, ValueError):
                raise AgentOpError("invalid",
                                   f"ppt_options.slides_per_page 必须是整数（收到 {value['slides_per_page']!r}）")
            if spp not in (1, 2, 3, 4, 6, 9):
                raise AgentOpError("invalid",
                                   "ppt_options.slides_per_page 只能是 1 / 2 / 3 / 4 / 6 / 9")
        if "handout_order" in value and str(value["handout_order"]) not in ("horizontal", "vertical"):
            raise AgentOpError("invalid",
                               "ppt_options.handout_order 只能是 horizontal / vertical")
        if "handout_orientation" in value and str(value["handout_orientation"]) not in ("auto", "portrait", "landscape"):
            raise AgentOpError("invalid",
                               "ppt_options.handout_orientation 只能是 auto / portrait / landscape")
        for key in ("frame_slides", "print_hidden"):
            if key in value and not isinstance(value[key], bool):
                raise AgentOpError("invalid", f"ppt_options.{key} 必须是 true / false")
        pc._coerce_ppt_options(value)      # 归一一次：确保写进去的与引擎读到的是同一套

    @staticmethod
    def _require_ppt_job(job, options) -> None:
        """`ppt_options` 只对演示文稿文件有效。"""
        if "ppt_options" not in options:
            return
        ext = _norm_ext(job.file_path or getattr(job, "source_path", "") or "")
        if ext not in PPT_EXTS:
            name = getattr(job, "display_name", "") or os.path.basename(job.file_path or "")
            raise AgentOpError("invalid",
                               f"「{name}」不是演示文稿文件（{ext or '无扩展名'}），"
                               f"ppt_options 只对 .ppt/.pptx 生效")

    def _check_job_options(self, options) -> None:
        if options in (None, {}):
            return
        if not isinstance(options, dict):
            raise AgentOpError("invalid", "options 必须是 JSON 对象")
        unknown = set(options) - set(JOB_FIELDS)
        if unknown:
            raise AgentOpError("invalid", f"未知参数: {', '.join(sorted(unknown))}"
                                          f"（可用: {', '.join(JOB_FIELDS)}）")
        if "copies" in options:
            copies = _as_int(options["copies"], "copies")
            if not 1 <= copies <= 99:
                raise AgentOpError("invalid", "copies 只能是 1~99")
        if "duplex" in options:
            if str(options["duplex"]).lower() not in ("on", "off"):
                raise AgentOpError("invalid", "duplex 只能是 on / off")
        if "duplex_mode" in options:
            if str(options["duplex_mode"]) not in ("long-edge", "short-edge", ""):
                raise AgentOpError("invalid", "duplex_mode 只能是 long-edge / short-edge")
        if "engine" in options and str(options["engine"]) not in ENGINES:
            raise AgentOpError("invalid", f"engine 只能是 {', '.join(sorted(ENGINES))}")
        if "dpi" in options:
            dpi = _as_int(options["dpi"], "dpi")
            if dpi not in DPI_CHOICES:
                raise AgentOpError("invalid", f"dpi 只能是 {', '.join(map(str, sorted(DPI_CHOICES)))}")
        if "image_orientation" in options and \
                str(options["image_orientation"]) not in ORIENT_CHOICES:
            raise AgentOpError("invalid", "image_orientation 只能是 auto / landscape / portrait")
        if "color_mode" in options and str(options["color_mode"]).strip().lower() not in pc.COLOR_MODES:
            raise AgentOpError("invalid", "color_mode 只能是 grayscale / bw / color")
        if "collate" in options and not isinstance(options["collate"], bool):
            raise AgentOpError("invalid", "collate 必须是 true / false")
        if "pages_per_sheet" in options:
            nup = _as_int(options["pages_per_sheet"], "pages_per_sheet")
            if nup not in pc.NUP_CHOICES:
                raise AgentOpError("invalid", f"pages_per_sheet 只能是 {', '.join(map(str, pc.NUP_CHOICES))}")
        if "page_range" in options and not isinstance(options["page_range"], str):
            raise AgentOpError("invalid", "page_range 必须是字符串（如 \"1-3,5\"；空串=全部页）")
        if "simplex_pages" in options and not isinstance(options["simplex_pages"], str):
            raise AgentOpError("invalid", "simplex_pages 必须是字符串（如 \"1\"）")
        for k in ("display_name", "remark"):
            if k in options and not isinstance(options[k], str):
                raise AgentOpError("invalid", f"{k} 必须是字符串")
        if "xlsx_options" in options:
            self._check_xlsx_options(options["xlsx_options"])
        if "ppt_options" in options:
            self._check_ppt_options(options["ppt_options"])

    def _apply_job_options(self, job, options: dict) -> None:
        """把 options 写进 job，并做与界面编辑面板相同的归一化。

        归一化不是可选的：
        · 图片 / 实际只打 1 页 ⇒ 双面一律 off（单页硬闸门，硬规矩 1）；
        · 封面单独打印只有双面才有意义，且必须过 `check_simplex_pages` 同一套判据；
        · 改了引擎/DPI/图片方向 ⇒ 作废已转换的 PDF 缓存，否则打出来还是旧排版。
        """
        if "copies" in options:
            job.copies = _as_int(options["copies"], "copies")
        if "color_mode" in options:
            job.color_mode = pc.normalize_color_mode(options["color_mode"])
        if "collate" in options:
            job.collate = bool(options["collate"])
        if "pages_per_sheet" in options:
            import nup_layout as _nl
            _nup = pc.normalize_pages_per_sheet(options["pages_per_sheet"])
            if _nup > 1 and not _nl.nup_applies(job.file_path or ""):
                raise AgentOpError("invalid", "当前文件格式不支持 pages_per_sheet 多页合一")
            job.pages_per_sheet = _nup
        if "display_name" in options:
            name = options["display_name"].strip()
            if name:
                job.display_name = name
        if "remark" in options:
            job.remark = options["remark"]

        rebuild_pdf = False
        if "page_range" in options:
            raw = _normalize_range_text(options["page_range"])
            total = int(getattr(job, "page_count", 0) or 0)
            if total > 0:
                parts = pc._parse_range_parts(raw, total)
                if raw and not parts:
                    raise AgentOpError("invalid", f"页码范围无效: {options['page_range']}（共 {total} 页）")
                job.page_range = "" if (not raw or parts == set(range(1, total + 1))) \
                    else pc.format_page_selection(parts)
            else:
                job.page_range = raw           # 页数还没数出来：先存，打印前会再校验
        if "engine" in options:
            engine = str(options["engine"])
            _ext_e = _norm_ext(job.file_path or "")
            if _ext_e in (".doc", ".docx", ".wps", ".rtf") and engine in ("word", "wps", "libreoffice"):
                if engine != job.engine:
                    job.engine = engine
                    rebuild_pdf = True
            elif _ext_e in PPT_EXTS and engine in ("powerpoint", "wps", "libreoffice"):
                if _ext_e == ".dps" and engine == "powerpoint":
                    raise AgentOpError("invalid", ".dps 为 WPS 演示格式，不支持 powerpoint 引擎（请选 wps 或 libreoffice）")
                if engine != job.engine:
                    job.engine = engine
                    rebuild_pdf = True
        if "dpi" in options:
            dpi = _as_int(options["dpi"], "dpi")
            if dpi != int(getattr(job, "dpi", 0) or 0):
                job.dpi = dpi
                rebuild_pdf = True
        if "image_orientation" in options:
            orient = str(options["image_orientation"])
            if _norm_ext(job.file_path or "") in IMAGE_EXTS and orient != job.image_orientation:
                job.image_orientation = orient
                rebuild_pdf = True

        if "duplex" in options:
            job.duplex = "on" if str(options["duplex"]).lower() == "on" else "off"
        if "duplex_mode" in options and job.duplex == "on":
            job.duplex_mode = str(options["duplex_mode"])
        # 单页硬闸门（图片 / 实际只打 1 版 ⇒ 单面），与 _auto_apply_edit 同一条
        is_img = _norm_ext(job.file_path or "") in IMAGE_EXTS
        _eff_p = pc._count_pages_in_range(job.page_range or "", job.page_count or 0)
        _nup_v = pc.normalize_pages_per_sheet(getattr(job, "pages_per_sheet", 1))
        if _eff_p > 0 and _nup_v > 1:
            _eff_p = pc.nup_page_count(_eff_p, _nup_v)
        if is_img or _eff_p == 1:
            job.duplex = "off"

        if "simplex_enabled" in options or "simplex_pages" in options:
            want = bool(options.get("simplex_enabled", getattr(job, "simplex_enabled", False)))
            raw = str(options.get("simplex_pages", getattr(job, "simplex_pages", "")) or "")
            if want and job.duplex == "on":
                normalized, reason = pc.check_simplex_pages(job.page_range or "",
                                                            job.page_count or 0, raw)
                if reason:
                    raise AgentOpError("invalid", f"封面单独打印的页码无效: {reason}")
                if not normalized:
                    raise AgentOpError("invalid", "封面单独打印要填页码（例如 \"1\"）")
                job.simplex_pages = normalized
                job.simplex_enabled = True
            else:
                job.simplex_enabled = False
                if raw:
                    job.simplex_pages = raw   # 与界面一致：取消勾选只关开关，留住页码
        if "xlsx_options" in options:
            self._require_xlsx_job(job, options)
            new_opts = pc._coerce_xlsx_options(options["xlsx_options"])
            old_opts = dict(getattr(job, "xlsx_options", None) or {})
            job.xlsx_options = new_opts
            # 版式任一键变了就必须重导 PDF：缓存里的那份还是旧纸张/旧区域
            if new_opts != old_opts:
                rebuild_pdf = True
        if "ppt_options" in options:
            self._require_ppt_job(job, options)
            new_ppt = pc._coerce_ppt_options(options["ppt_options"])
            old_ppt = dict(getattr(job, "ppt_options", None) or {})
            job.ppt_options = new_ppt
            # 版式任一键变了就必须重导 PDF（旧缓存还是旧讲义/旧张数）
            if new_ppt != old_ppt:
                rebuild_pdf = True
        if rebuild_pdf:
            job.cached_pdf = ""


def _normalize_range_text(raw: str) -> str:
    """页码输入归一化：全角逗号/顿号/空格一律当分隔符（与 printer_config 同口径）。"""
    text = (raw or "").strip()
    for ch in ("、", "，", "；", " "):
        text = text.replace(ch, ",")
    return text


_OPS = {
    "status": AgentOps.op_status,
    "tabs.list": AgentOps.op_tabs_list,
    "tabs.get": AgentOps.op_tabs_get,
    "tabs.price_detail": AgentOps.op_tabs_price_detail,
    "tabs.create": AgentOps.op_tabs_create,
    "tabs.update": AgentOps.op_tabs_update,
    "tabs.delete": AgentOps.op_tabs_delete,
    "tabs.clear": AgentOps.op_tabs_clear,
    "tabs.print": AgentOps.op_tabs_print,
    "files.add": AgentOps.op_files_add,
    "files.update": AgentOps.op_files_update,
    "files.remove": AgentOps.op_files_remove,
    "files.reorder": AgentOps.op_files_reorder,
    "files.bundle": AgentOps.op_files_bundle,
    "files.unbundle": AgentOps.op_files_unbundle,
    "bundles.list": AgentOps.op_bundles_list,
    "cloud.orders": AgentOps.op_cloud_orders,
    "cloud.order_owner": AgentOps.op_cloud_order_owner,
}
