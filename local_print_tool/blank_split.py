"""blank_split.py — 「空白页率」判定与拆单口径（2026-11-23 用户需求）

用户口径（2026-11-23 现场，订单 HN20261123-0010）
--------------------------------------------------
一个订单里混着「整份单面」和「双面」两种文件时，那些单面文件在双面页序里各占一张纸、
背面永远空着（第 2 趟往那个槽位打空白占位页）。这类订单的**空白页率**可能高得离谱
（现场那一单：4 个文件、38 张纸、27 张有一面是空白 = 71%），于是：

    空白页率过高 ⇒ 拆成两次打：先打「只需要单面」的那几个文件 → 操作员取走 →
    再打「需要双面」的文件。

口径（唯一，别在 GUI 里另算一套）
--------------------------------
    blanks = 纸叠里有**至少一面是空白**的纸张数（每张纸最多只有一面空，所以它恒等于
             `PrintPlan.blank_slots_first + blank_slots_second`）
    sheets = 纸叠总张数（`PrintPlan.sheet_count`，已含份数）
    ratio  = blanks / sheets

阈值（比例阈值 2026-11-23 选定；张数阈值 2026-12-31 用户补充）
---------------------------
    · 比例阈值：无自动双面器（人工翻纸）默认 40%；自动双面机型默认 60%（它本来就
      按文件配对，空白率天然低一些，但一叠里混进大量单面文件时同样白走第 2 趟）
    · 张数阈值：空白页张数默认 ≥30 张（`THRESHOLD_BLANKS`，两种机型共用）
    · 触发条件：单面组和双面组都有，且 **比例达标 或 张数达标**（任一满足就触发询问）
      —— 2026-12-31 用户现场：268 张里 60 张背面空（22%），比例没到 40%，但 60 张
      空背面几乎白走第 2 趟的量已经很大，只按比例看会把这种大单漏掉，所以补了绝对
      张数阈值。比例阈值 0 = 关掉比例这一条；张数阈值 0 = 关掉张数这一条。
两者都是"达到或超过就触发询问"，不是"超过才触发"。

文案也要分机型（`split_copy` / `pickup_copy`）
-------------------------------------------
自动双面机型**没有"翻纸"这回事**：双面由驱动/硬件一次成型，单面那几份也不会"白走第 2 趟"。
所以确认框与取纸提示必须按机型说话 —— 把人工翻纸的话术套到自动双面机上，操作员会去找
根本没出现的翻纸步骤（2026-11-23 用户当场指出）。两种机型都**不省纸**：空白背面在拆与
不拆时都存在，省的是"白走一趟"或"两叠混在一起"。

为什么口径放在这里
------------------
纸张怎么摊（单面文件每页独占一张纸、双面文件两页一张）**只由 `manual_duplex` 决定**。
本模块不重新摊纸，只把 `FileEntry` 喂给 `manual_duplex.build_sheets` 再数纸 —— 于是
"打印出来的纸叠"和"这里算的空白率"永远是同一份东西。任何"按页数自己估算"的写法都会
在混排（封面单独打印 / 页码范围 / 多份）时算偏。

⚠ 不要用 `pdf_printer.detect_trailing_blank_pages`（末尾空白页）替代：那是"文档尾部本来就
   是空白页"的另一件事，管的是裁掉不印，与"纸张背面没内容"无关。
"""

from __future__ import annotations

from dataclasses import dataclass, field

import manual_duplex

# 触发阈值（比例：用户 2026-11-23 选定；张数：2026-12-31 新增；GUI 里可改，落在
# print_config.json。比例阈值 0 / 张数阈值 0 = 关掉对应那一条）
THRESHOLD_MANUAL = 0.40     # 无自动双面器（人工翻纸）
THRESHOLD_AUTO = 0.60       # 自动双面机型
THRESHOLD_BLANKS = 30       # 空白页张数阈值（两种机型共用；不管比例，够多就拆）


@dataclass(frozen=True)
class FileEntry:
    """一份参与判定的文件（页号已应用页码范围、1-based、按文档顺序）。

    duplex=False ⇒ 整份单面（每页各占一张纸）；duplex=True 且 simplex_pages 非空 ⇒
    混排（那几页单面，其余双面配对）—— 与 `manual_duplex.file_plans_for_pages` 同一口径。

    2026-12-01（Phase 3）：`block_id` = 集合（捆绑）id。同一 id 的几份文件是一个**整块**：
    块规划（`plan_blocks`）把它们当成一个单位排序，拆单时整块进单面组或双面组，
    不会被劈成两段打。空串 = 普通文件，自己就是一块。
    """
    label: str
    pages: tuple[int, ...]
    duplex: bool = True
    simplex_pages: tuple[int, ...] = ()
    copies: int = 1
    block_id: str = ""

    @property
    def needs_back_side(self) -> bool:
        """这份文件在纸叠里会不会用到纸的背面（= 是否属于"双面组"）。"""
        return bool(self.duplex) and len(self.pages) > 1


@dataclass(frozen=True)
class Stat:
    """一单的空白页统计。"""
    sheets: int
    blanks: int
    simplex_sheets: int          # 「整份单面」那几份文件占的张数
    duplex_sheets: int           # 其余（双面 / 混排）文件占的张数
    simplex_labels: tuple[str, ...] = field(default_factory=tuple)
    duplex_labels: tuple[str, ...] = field(default_factory=tuple)

    @property
    def ratio(self) -> float:
        return (float(self.blanks) / float(self.sheets)) if self.sheets else 0.0

    @property
    def percent(self) -> float:
        return self.ratio * 100.0

    @property
    def splittable(self) -> bool:
        """有单面组也有双面组才谈得上"拆成两次"（只有一组时拆了也没意义）。"""
        return bool(self.simplex_labels) and bool(self.duplex_labels)


def _entries_to_plans(entries) -> list:
    """FileEntry 列表 → `manual_duplex.FilePlan` 列表（保持顺序，混排按段切）。"""
    plans: list = []
    for e in entries:
        plans.extend(manual_duplex.file_plans_for_pages(
            e.label, list(e.pages), bool(e.duplex),
            tuple(e.simplex_pages or ()), None))
    return plans


def summarize(entries) -> Stat:
    """数一单的纸：总张数 / 有一面空白的张数 / 两个组各占多少张。

    张数口径与真正打印时**同一条路**（`build_sheets`，含份数）；份数按每份自己算
    （`FileEntry.copies`），最后把结果相加 —— 与"整批重复 N 次"的结果相同。
    """
    ents = [e for e in (entries or ()) if e.pages]
    if not ents:
        return Stat(0, 0, 0, 0, (), ())

    sheets = blanks = 0
    simplex_sheets = duplex_sheets = 0
    simplex_labels: list[str] = []
    duplex_labels: list[str] = []
    for e in ents:
        copies = max(1, int(getattr(e, "copies", 1) or 1))
        sh = manual_duplex.build_sheets(_entries_to_plans([e]), copies=copies)
        sheets += len(sh)
        blanks += sum(1 for s in sh if s.side_a is None or s.side_b is None)
        if not e.needs_back_side:
            simplex_sheets += len(sh)
            if e.label not in simplex_labels:
                simplex_labels.append(e.label)
        else:
            duplex_sheets += len(sh)
            if e.label not in duplex_labels:
                duplex_labels.append(e.label)
    return Stat(sheets, blanks, simplex_sheets, duplex_sheets,
                tuple(simplex_labels), tuple(duplex_labels))


def _as_threshold(threshold) -> float:
    try:
        return float(threshold)
    except (TypeError, ValueError):
        return THRESHOLD_MANUAL


def _as_min_blanks(min_blanks) -> int:
    if min_blanks is None:
        return THRESHOLD_BLANKS
    try:
        return int(min_blanks)
    except (TypeError, ValueError):
        return THRESHOLD_BLANKS


def should_split(stat: Stat, threshold: float, min_blanks=None) -> bool:
    """是否该把这一单拆成「先单面 / 取走 / 再双面」两次。

    两条同时成立才拆：① 单面组和双面组都存在（只打单面的一单空白率也很高，但拆开
    毫无意义 —— 本来就一次打完）；② 空白够多，下面任一触发条件满足即可：
      · 比例触发：空白页率 ≥ `threshold`（threshold ≤ 0 = 关掉这一条）；
      · 张数触发：空白页张数 ≥ `min_blanks`（min_blanks ≤ 0 = 关掉这一条；
        None = 用默认 `THRESHOLD_BLANKS`）。
    2026-12-31 用户补充张数阈值：268 张里 60 张背面空只有 22%，比例不够，但绝对量
    已经很大，照样该拆（先打完单面那叠，省得那些空背面陪着走第 2 趟）。
    """
    if stat is None or not stat.splittable:
        return False
    th = _as_threshold(threshold)
    mb = _as_min_blanks(min_blanks)
    ratio_hit = th > 0 and stat.ratio >= th
    count_hit = mb > 0 and stat.blanks >= mb
    return bool(ratio_hit or count_hit)


def threshold_for(auto_duplex: bool) -> float:
    """按机型取默认阈值（GUI/worker 都走这里，避免两处各写一个数）。"""
    return THRESHOLD_AUTO if auto_duplex else THRESHOLD_MANUAL


def describe(stat: Stat, threshold: float, min_blanks=None) -> str:
    """给人看的一句话（对话框 / 日志共用）。"""
    if stat is None or not stat.sheets:
        return "没有可统计的纸张。"
    th = _as_threshold(threshold)
    mb = _as_min_blanks(min_blanks)
    parts = []
    if th > 0:
        parts.append(f"比例 ≥{th * 100:.0f}%")
    if mb > 0:
        parts.append(f"张数 ≥{mb} 张")
    cond = " 或 ".join(parts) if parts else "已关闭"
    return (f"共 {stat.sheets} 张纸，其中 {stat.blanks} 张有一面是空白"
            f"（空白页率 {stat.percent:.0f}%，触发阈值：{cond}）。")


def mode_label(manual_duplex: bool) -> str:
    """机型短句（日志 / 提示里用）：本机双面是「人工翻纸」还是「自动双面」。"""
    return "人工翻纸" if manual_duplex else "自动双面"


def ask_head(hint: str, percent: float, sheets: int, blanks: int) -> str:
    """确认框第一行的「这一单…」—— 保证百分比**只出现一次**。

    2026-11-23 现场截图：「这一单的空白页率约 87%（共 30 张纸，其中 26 张有一面是空白
    （87%，阈值 40%）。）」—— 前面再拼一遍百分比，框里就出现两个 87%。现在口径整句只从
    `describe()` 来（它自己带「空白页率 X%，阈值 Y%」），这里只加「这一单」这个头；
    `hint` 为空（老调用方/测试桩）才用散数字兜底拼一句。
    """
    body = (hint or "").strip()
    if not body:
        body = ("共 %d 张纸，其中 %d 张有一面是空白（空白页率 %.0f%%）。"
                % (max(0, int(sheets)), max(0, int(blanks)), float(percent)))
    if body.startswith("这一单"):
        return body
    return "这一单" + body


def split_copy(manual_duplex: bool) -> tuple[str, str, str]:
    """拆单确认框的三段话：(怎么做, 好处, 代价) —— 按机型说这台机器**真实**发生的事。

    两种机型的**纸数完全一样**（空白背面在拆与不拆时都存在），拆开换来的只是"少走一趟"
    或"两叠分开"。所以两种文案都不能写成"能省纸"：

    · 人工翻纸机型：「一次打完」时单面那几份要陪着双面那叠走第 2 趟（那些槽位打的是空白
      占位页）⇒ 拆开就不白走这一趟；代价是取一次纸 + 双面那叠还要翻一次纸。
    · 自动双面机型：双面由驱动/硬件一次成型、根本不翻纸，也没有"白走第 2 趟"这回事 ⇒
      拆开只买"两叠分开、单面那叠先出来"；代价只是取一次纸。
    """
    how = "拆成两次打：先打只需单面的那几个文件 → 你把这一叠取走 → 再打需要双面的文件。"
    if manual_duplex:
        return (
            how,
            "好处：单面那几份不必再陪着双面那叠白走第 2 趟，两叠也不会混在一起。",
            "代价：这一单会分成两段打印 —— 你要到机器前取一次纸，双面那叠打完还要翻一次纸。",
        )
    return (
        how + "这台打印机支持自动双面，双面文件一次成型、不用翻纸。",
        "好处：单面那叠先出来、可以先取走，不会和双面那叠混在一起。",
        "代价：这一单会分成两段打印，需要你到机器前取一次纸"
        "（拆开只买「两叠不混」，纸一张不多、一张不少）。",
    )


def pickup_copy(manual_duplex: bool) -> str:
    """「单面那叠已打完」那句「接下来打什么」—— 按机型说清要不要翻纸。"""
    if manual_duplex:
        return "请把这一叠取走，再点「已取走」—— 接下来打需要双面的文件（打完要翻一次纸）。"
    return ("请把这一叠取走，再点「已取走」—— 接下来打需要双面的文件"
            "（自动双面，不用翻纸）。")


# ── 块规划（2026-12-01 计划 Phase 3）─────────────────────────────────────────
# 「块」= 一个打印批次里必须**连续**的一组文件：集合（捆绑）的成员是一块，普通文件各自
# 一块。块规划解决两件事：
#   ① 集合的成员在打印顺序里不被别人插进去（否则"整块"只是列表里的说法，纸叠上是散的）；
#   ② 单面块尽量排在最前面 —— 单面块打完就是成品，可以先取走，不用等双面那叠。
# ⚠ 块规划只决定**顺序**，不改页序也不改纸数：真正摊纸仍只走 `manual_duplex` /
#   `summarize`（硬规矩 14 的同一套口径）。


@dataclass(frozen=True)
class Block:
    """打印顺序里的一块：`id` 为空串时是"独块"（普通文件）。"""
    id: str
    entries: tuple[FileEntry, ...]

    @property
    def simplex_only(self) -> bool:
        """整块都不需要纸的背面 ⇒ 可以整块排在双面块之前（打完就能取走）。"""
        return bool(self.entries) and not any(e.needs_back_side for e in self.entries)

    @property
    def label(self) -> str:
        """块名：取第一份文件的名字（日志与排序键都用它）。"""
        return self.entries[0].label if self.entries else ""

    @property
    def file_count(self) -> int:
        return len(self.entries)

    @property
    def page_count(self) -> int:
        """块内页数（不含份数；只用于排序与日志）。"""
        return sum(len(e.pages) for e in self.entries)


def blocks_from(entries) -> list[Block]:
    """FileEntry 列表 → 块列表（**保持首次出现的顺序**）。

    同一 `block_id` 的连续/不连续成员合成一块，位置取第一次出现的位置 —— 列表里
    理论上已经连续（Phase 2 的所有移动操作都保证这一点），这里仍按"首次出现"兜底，
    免得某条路径漏了保持连续就把顺序搞得莫名其妙。
    """
    blocks: list[Block] = []
    by_id: dict[str, int] = {}
    for e in entries or ():
        bid = str(getattr(e, "block_id", "") or "")
        if not bid:
            blocks.append(Block("", (e,)))
            continue
        if bid in by_id:
            at = by_id[bid]
            old = blocks[at]
            blocks[at] = Block(bid, tuple(old.entries) + (e,))
        else:
            by_id[bid] = len(blocks)
            blocks.append(Block(bid, (e,)))
    return blocks


def plan_blocks(stat: Stat, blocks) -> list[Block]:
    """按块规划排序：单面块**整体**置顶，块与块之间保持**列表里的先后**（2026-12-02 改）。

    旧口径在置顶之后又按「文件数↓、页数↓、名字↑」重排单面块，与计划文档的不变量
    「文件列表从上到下就是打印顺序」直接冲突：操作员把 C 排在 E 前面，纸序却按页数
    变成 E 在前，现场只表现为"顺序莫名其妙"（2026-12-02 用 `[顺序]` 日志实测复现）。
    现在只做一件结构性的事 —— 单面块整体提到双面块之前；单面块内部、双面块内部都按
    列表原序，集合块也跟着自己的位置走（集合仍整块、不会被劈开）。

    `stat` 目前只用于日志/上层判断（保留参数是为了让调用点"同一份口径"显式传进来，
    将来要按空白张数细分时不必改签名）。
    """
    items = list(blocks or ())
    single = [b for b in items if b.simplex_only]
    other = [b for b in items if not b.simplex_only]
    # 不能再 sort：`blocks_from` 产出的就是列表原序，单面块之间也必须保持原序，
    # 否则"列表顺序 = 打印顺序"这条不变量就不成立了。
    return single + other


def describe_plan(blocks) -> str:
    """块规划的一行文案（日志 / 状态栏共用）。"""
    items = list(blocks or ())
    if not items:
        return "没有可规划的文件。"
    grouped = [b for b in items if b.id]
    singles = [b for b in items if b.simplex_only]
    parts = [f"共 {len(items)} 块"]
    if grouped:
        parts.append(f"其中 {len(grouped)} 个集合")
    if singles:
        parts.append(f"单面块 {len(singles)} 个已置顶")
    return "、".join(parts) + "。"
