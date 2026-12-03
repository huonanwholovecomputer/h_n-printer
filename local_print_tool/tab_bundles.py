"""标签页内的「集合」（捆绑）持久化 —— Phase 2（2026-12-01 计划）。

一套集合 = 同一标签页里**连续**的 ≥2 个文件打成一捆，整块移动、整块打印、整块空白页切分。
运行期的成员关系只有一个真相：`PrintJob.bundle_id`（空 = 普通文件）；`tab.jobs` 的列表序
就是集合内顺序。本模块只负责**落盘/回填**，不参与任何渲染或打印判断。

## 为什么独立成文件（`tab_bundles.json`）

和 `printer_profiles.json` 同样的前车之鉴：旧版客户端整体落盘 `print_config.json` 时会把
它不认识的键**抹掉**。集合是用户手工整理的成果，被旧版抹一次就得重排一遍。独立文件旧版
根本不碰，能活下来。

## 口径

- **独立文件为权威**：`load` 之后以文件里的成员关系回填 `job.bundle_id`；`print_config.json`
  里的 `bundle_id` 只是镜像（关掉本功能/旧版抹键后仍能靠独立文件恢复）。
- 文件读失败/写坏 **绝不影响启动**（集合丢了是要重排，起不来是什么都干不了）。
- 成员 < 2 的集合自动丢弃（1 个文件的"集合"没有意义）；对不上当前 `jobs` 的成员丢弃。
- 内存为空绝不删除文件（保留上次数据，避免一次读失败把用户集合清空）。

## 文件结构

```json
{"version": 1,
 "tabs": {"1": {"bundles": [
     {"id": "b-1a2b3c4d", "label": "", "color": "#E53935", "files": [
         {"file_path": "…", "display_name": "…"}]}]}}}
```
"""

from __future__ import annotations

import json
import logging
import os
import random
import tempfile
import uuid

logger = logging.getLogger(__name__)

BUNDLES_FILENAME = "tab_bundles.json"
BUNDLES_VERSION = 1
MIN_MEMBERS = 2          # 少于 2 个文件的"集合"自动解散

# ── 集合颜色（2026-12-02）：每个集合有自己的「标签颜色」 ──────────────────
# 这里是一组刻意拉开的色相（红/橙/金/绿/青绿/青/蓝/靛/紫/洋红/褐/灰蓝）。用户要求
# 「不同集合颜色不同、且不允许颜色相近」：新建集合时随机挑，同一标签页里已有的颜色
# 一律避开；颜色写进 tab_bundles.json，重开程序不变。
BUNDLE_COLOR_PALETTE = (
    "#E53935",  # 红
    "#039BE5",  # 天蓝
    "#CE93D8",  # 淡紫
    "#2E7D32",  # 深绿
    "#FDD835",  # 黄
    "#6A1B9A",  # 深紫
    "#9E9D24",  # 橄榄
    "#757575",  # 灰
    "#FB8C00",  # 橙
    "#A5D6A7",  # 淡绿
    "#FFAB91",  # 淡橙
    "#00838F",  # 深青
)
# 两个颜色的 RGB 欧氏距离低于这个值就算「看起来相近」。这 12 色两两最小距离 ≈ 89，
# 所以阈值取 85：12 组都选满也不需要放宽（放宽逻辑只在集合特别多/颜色被人手改坏时兜底）。
BUNDLE_COLOR_MIN_DISTANCE = 85
# 旧数据没有颜色 / 颜色坏掉时显示用的颜色（就是加颜色之前的蓝，别让它变成随机色）。
BUNDLE_COLOR_FALLBACK = "#3B7FD4"
# 颜色 → 中文名（只用于 tooltip 文案，让操作员不用猜色号）。
BUNDLE_COLOR_NAMES = {
    "#E53935": "红", "#039BE5": "天蓝", "#CE93D8": "淡紫", "#2E7D32": "深绿",
    "#FDD835": "黄", "#6A1B9A": "深紫", "#9E9D24": "橄榄", "#757575": "灰",
    "#FB8C00": "橙", "#A5D6A7": "淡绿", "#FFAB91": "淡橙", "#00838F": "深青",
    BUNDLE_COLOR_FALLBACK: "蓝",
}


def color_name(color) -> str:
    """颜色的中文名（没有对应名字 ⇒ 空串）。"""
    normalized = normalize_color(color)
    if not normalized:
        return ""
    return BUNDLE_COLOR_NAMES.get(normalized) or (f"自定义 {normalized}" if normalized else "")


def _hex_to_rgb(color: str) -> tuple[int, int, int] | None:
    """`#RRGGBB` → (r, g, b)；解析不了回 None（不抛异常）。"""
    text = str(color or "").strip().lstrip("#")
    if len(text) != 6:
        return None
    try:
        return (int(text[0:2], 16), int(text[2:4], 16), int(text[4:6], 16))
    except ValueError:
        return None


def color_distance(c1: str, c2: str) -> int:
    """两种颜色的 RGB 欧氏距离（0~441）；任一无法解析 ⇒ 255（当成"很远"）。"""
    a = _hex_to_rgb(c1)
    b = _hex_to_rgb(c2)
    if a is None or b is None:
        return 255
    return int(sum((x - y) ** 2 for x, y in zip(a, b)) ** 0.5)


def normalize_color(color) -> str:
    """把颜色归一成 `#RRGGBB`（大写）；不认识的颜色回空串（兜底由调用方决定）。"""
    text = str(color or "").strip()
    if text.startswith("#"):
        text = text[1:]
    if len(text) == 8:                      # #RRGGBBAA：丢掉 alpha
        text = text[:6]
    if len(text) != 6 or any(ch not in "0123456789abcdefABCDEF" for ch in text):
        return ""
    return "#" + text.upper()


def color_rgb(color) -> tuple[int, int, int] | None:
    """给 `QColor(r, g, b)` 用的三元组；颜色坏了回 None。

    注意：**不要**返回 `"R,G,B"` 字符串去 `QColor("229,57,53")` —— Qt 解析不了这种写法，
    会悄悄给你一个 `#000000`（2026-12-02 实测色条全黑就是这么来的）。
    """
    return _hex_to_rgb(normalize_color(color))


def color_is_clear(color, used, min_distance: int = BUNDLE_COLOR_MIN_DISTANCE) -> bool:
    """`color` 与 `used` 里**每一个**颜色都不相近 ⇒ True（`color` 为空 ⇒ False）。"""
    target = normalize_color(color)
    if not target:
        return False
    for other in used or ():
        normalized = normalize_color(other)
        if normalized and color_distance(target, normalized) < min_distance:
            return False
    return True


def pick_color(used=(), rng=None) -> str:
    """随机挑一个与 `used` 里所有颜色都拉开距离的调色板颜色。

    严格档：与每个已用色的距离都 ≥ `BUNDLE_COLOR_MIN_DISTANCE`。调色板被占满（同一标签页
    集合特别多）逐级放宽阈值（×0.8，最多 24 轮），保证一定给得出颜色，而不是"没颜色"。
    """
    used_colors = [normalize_color(u) for u in (used or ())]
    used_colors = [c for c in used_colors if c]
    source = rng or random
    threshold = BUNDLE_COLOR_MIN_DISTANCE
    for _ in range(24):
        candidates = [c for c in BUNDLE_COLOR_PALETTE
                      if all(color_distance(c, u) >= threshold for u in used_colors)]
        if candidates:
            return source.choice(candidates)
        threshold = max(1, int(threshold * 0.8))
    return max(BUNDLE_COLOR_PALETTE,
               key=lambda c: min((color_distance(c, u) for u in used_colors), default=999))


_COLORS: dict[str, str] = {}   # 集合 id → 颜色（进程内缓存；文件里的 color 才是权威）


def color_of(bundle_id: str) -> str:
    """集合 id 对应的颜色（内存缓存里没有 ⇒ 空串）。"""
    return normalize_color(_COLORS.get(str(bundle_id or ""), ""))


def remember_color(bundle_id: str, color) -> str:
    """把这组颜色记进缓存（合法才记）→ 返回归一化后的颜色。"""
    normalized = normalize_color(color)
    if bundle_id and normalized:
        _COLORS[str(bundle_id)] = normalized
    return normalized


def colors_in_use(store: dict, tab_key: str) -> list[str]:
    """某标签页里已经用掉的颜色（新建集合时传给它，避免撞色）。"""
    colors = []
    for entry in bundles_for(store, tab_key):
        color = remember_color(entry.get("id") or "", entry.get("color"))
        if color:
            colors.append(color)
    return colors


def _bundles_path_for(config_path: str) -> str:
    """由**调用方传入的 config 路径**推导独立集合文件（同目录、固定文件名）。

    刻意不读 `paths`：测试/沙箱传临时配置路径时，集合必须落在临时目录内 —— 否则一次
    验收就写进真实用户的集合（`printer_profiles` 当初踩过同一个坑）。
    正式运行时 `paths.config_path()` 也在 `%APPDATA%\\HN打印工具\\` 下，两者推导结果相同。
    """
    folder = os.path.dirname(os.path.abspath(config_path or "")) or "."
    return os.path.join(folder, BUNDLES_FILENAME)


def new_id(used=()) -> str:
    """新的集合 id（`b-` + 8 位十六进制）。

    同时随机分配一个颜色 —— `used` 传本标签页已有的颜色（`colors_in_use()`），保证新建的
    集合不会和页面上任何一组颜色相近。颜色先进 `_COLORS` 缓存，落盘由 `sync_jobs` 完成。
    """
    bundle_id = "b-" + uuid.uuid4().hex[:8]
    _COLORS[bundle_id] = pick_color(used)
    return bundle_id


def member_key(file_path: str, display_name: str) -> tuple[str, str]:
    """成员身份 = (打印用路径, 列表显示名)。

    不用 `os.path.basename` 单键：同一目录下同名不同路径的文件要能区分；也不用 (路径) 单键：
    同一个文件被加过两次时靠显示名/出现顺序区分（配合"按次序消耗"的匹配口径）。
    """
    return (str(file_path or ""), str(display_name or ""))


def _empty_store() -> dict:
    return {"version": BUNDLES_VERSION, "tabs": {}}


def load(config_path: str) -> dict:
    """读独立集合文件 → store（`{"version":1,"tabs":{...}}`）。

    不存在 / 解析失败 / 结构不对 **一律返回空 store**（不抛异常、不影响启动）。
    """
    path = _bundles_path_for(config_path)
    try:
        with open(path, "r", encoding="utf-8") as f:
            data = json.load(f)
    except FileNotFoundError:
        return _empty_store()
    except (json.JSONDecodeError, OSError, ValueError, TypeError) as e:
        logger.warning(f"集合文件读取失败（按空集合处理，不影响启动）: {path}: {e}")
        return _empty_store()
    if not isinstance(data, dict) or not isinstance(data.get("tabs"), dict):
        logger.warning(f"集合文件结构不对（按空集合处理，不影响启动）: {path}")
        return _empty_store()
    return {"version": BUNDLES_VERSION, "tabs": dict(data.get("tabs") or {})}


def save(config_path: str, store: dict) -> bool:
    """原子写集合文件（同目录临时文件 + `os.replace`）。返回是否写成功。"""
    path = _bundles_path_for(config_path)
    tabs = dict((store or {}).get("tabs") or {})
    payload = {"version": BUNDLES_VERSION, "tabs": tabs}
    folder = os.path.dirname(path) or "."
    try:
        os.makedirs(folder, exist_ok=True)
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
    except OSError as e:
        logger.warning(f"集合文件写入失败（本次改动只在内存里）: {e}")
        return False
    return True


def bundles_for(store: dict, tab_key: str) -> list[dict]:
    """取某标签页的集合列表（原样返回存储里的 dict，坏条目滤掉）。"""
    tab = ((store or {}).get("tabs") or {}).get(str(tab_key or "")) or {}
    raw = tab.get("bundles") if isinstance(tab, dict) else None
    if not isinstance(raw, list):
        return []
    out = []
    used: list[str] = []
    for entry in raw:
        if not isinstance(entry, dict):
            continue
        files = entry.get("files")
        if not isinstance(files, list):
            continue
        bundle_id = str(entry.get("id") or "") or new_id(used)
        # 颜色：文件里有就用文件的；旧数据没有就随机补一个（记进缓存，下次落盘带上），
        # 补的时候照样避开本页前面几组的颜色。
        color = remember_color(bundle_id, entry.get("color"))
        if not color:
            color = color_of(bundle_id) or remember_color(bundle_id, pick_color(used))
        if color:
            used.append(color)
        out.append({"id": bundle_id,
                    "label": str(entry.get("label") or ""),
                    "color": color,
                    "files": [m for m in files if isinstance(m, dict)]})
    return out


def apply_to_jobs(store: dict, tab_key: str, jobs) -> int:
    """把持久化的集合回填到 `job.bundle_id` → 返回回填了几个 job。

    **按次序消耗**匹配：同一 (路径, 显示名) 出现两次时，第一个集合成员吃掉第一个匹配的
    job、第二个吃第二个，不会被同一个 job 认领两次。成员不足 2 个、或匹配不上的集合整条
    丢弃（`jobs` 里没这个文件了 ⇒ 集合散了，这是预期行为）。
    """
    entries = bundles_for(store, tab_key)
    if not jobs:
        return 0
    pool = [(member_key(getattr(j, "file_path", ""), getattr(j, "display_name", "")), j)
            for j in jobs]
    claimed: set[int] = set()
    filled = 0
    for entry in entries:
        matched = []
        for member in entry.get("files") or []:
            key = member_key(member.get("file_path"), member.get("display_name"))
            for pos, (k, job) in enumerate(pool):
                if pos in claimed or k != key:
                    continue
                claimed.add(pos)
                matched.append(job)
                break
        if len(matched) < MIN_MEMBERS:
            continue
        bid = entry.get("id") or new_id()
        for job in matched:
            try:
                job.bundle_id = bid
                filled += 1
            except Exception:
                pass
    # 以 `tab_bundles.json` 为唯一真相：没被认领的 job 身上若还留着 id（旧版 config 镜像、
    # 或上一轮异常退出写了一半），一律清空 —— 否则那个文件会带着幽灵 id 后面再也捆不进新集合。
    for pos, (_k, job) in enumerate(pool):
        if pos in claimed:
            continue
        if str(getattr(job, "bundle_id", "") or ""):
            try:
                job.bundle_id = ""
            except Exception:
                pass
    return filled


def rename(store: dict, tab_key: str, bundle_id: str, label: str) -> bool:
    """改集合标签（空串 = 只显示「🧷 集合 · N 个文件」）。"""
    tab = ((store or {}).get("tabs") or {}).get(str(tab_key or "")) or {}
    bundles = tab.get("bundles") if isinstance(tab, dict) else None
    if not isinstance(bundles, list):
        return False
    for entry in bundles:
        if isinstance(entry, dict) and str(entry.get("id") or "") == str(bundle_id or ""):
            entry["label"] = str(label or "")
            return True
    return False


def sync_jobs(store: dict, tab_key: str, jobs) -> list[dict]:
    """从 `jobs` 的 `bundle_id` 反推某标签页的集合（沿用旧标签）→ 更新并返回集合列表。

    成员按 `jobs` 里的**相对顺序**落盘（集合内顺序 = 打印顺序）。
    成员不足 2 个的集合在这里直接**解散**（顺手把成员的 `bundle_id` 清空）—— 否则删到只剩
    一个成员时，那个文件会带着一个孤零零的 id 继续被当成"已捆绑"，再也捆不进新集合。
    """
    entries = bundles_for(store, tab_key)
    old_labels = {str(e.get("id") or ""): str(e.get("label") or "")
                  for e in entries}
    old_colors = {str(e.get("id") or ""): str(e.get("color") or "")
                  for e in entries}
    groups: dict[str, list] = {}
    order: list[str] = []
    for job in jobs or []:
        bid = str(getattr(job, "bundle_id", "") or "")
        if not bid:
            continue
        if bid not in groups:
            groups[bid] = []
            order.append(bid)
        groups[bid].append(job)
    kept = []
    used: list[str] = []
    for bid in order:
        members = groups[bid]
        if len(members) < MIN_MEMBERS:
            for job in members:                 # 解散：别留孤儿 id
                try:
                    job.bundle_id = ""
                except Exception:
                    pass
            continue
        # 颜色沿用旧颜色 / 缓存颜色；若和本页前面几组撞色（数据被手改坏），当场换一个。
        color = old_colors.get(bid) or color_of(bid)
        if not color_is_clear(color, used):
            color = pick_color(used)
        color = remember_color(bid, color)
        used.append(color)
        kept.append({"id": bid, "label": old_labels.get(bid, ""), "color": color,
                     "files": [{"file_path": str(getattr(j, "file_path", "") or ""),
                                "display_name": str(getattr(j, "display_name", "") or "")}
                               for j in members]})
    _write_tab(store, tab_key, kept)
    return kept


def prune(store: dict, tab_key: str, jobs) -> list[dict]:
    """按当前 `jobs` 裁剪某标签页的集合：成员没了/不足 2 个 ⇒ 整条解散。

    返回仍然有效的集合列表。删除文件、清空列表、撤销之后都调它（不裁剪的话下次启动会
    把已经不存在的文件又"认领"到别的同名文件上）。
    """
    keys = {member_key(getattr(j, "file_path", ""), getattr(j, "display_name", ""))
            for j in (jobs or [])}
    present = {id(j) for j in (jobs or [])}
    kept = []
    used: list[str] = []
    for entry in bundles_for(store, tab_key):
        files = [m for m in entry.get("files") or []
                 if member_key(m.get("file_path"), m.get("display_name")) in keys]
        if len(files) >= MIN_MEMBERS:
            bid = entry.get("id") or new_id(used)
            color = remember_color(bid, entry.get("color"))
            if not color_is_clear(color, used):
                color = remember_color(bid, pick_color(used))
            used.append(color)
            kept.append({"id": bid,
                         "label": entry.get("label") or "",
                         "color": color,
                         "files": files})
    # 集合散了 ⇒ 仍留在 jobs 里的成员不许带着孤儿 id（否则它"已捆绑"、再也不能捆）
    kept_ids = {e["id"] for e in kept}
    for job in jobs or []:
        bid = str(getattr(job, "bundle_id", "") or "")
        if bid and bid not in kept_ids and id(job) in present:
            try:
                job.bundle_id = ""
            except Exception:
                pass
    _write_tab(store, tab_key, kept)
    return kept


def new_ids_for_copy(store: dict, tab_key: str, jobs) -> dict[str, str]:
    """为「复制到新标签页」准备 id 映射：旧集合 id → 新 id（**不复用**，两页各管各的）。

    源标签页的集合不动；新页的集合写进 store 的 `tab_key` 下。返回 `{旧 id: 新 id}`，
    调用方据此改写新页 job 的 `bundle_id`。
    """
    mapping: dict[str, str] = {}
    groups: dict[str, list[dict]] = {}
    order: list[str] = []
    for job in jobs or []:
        old = str(getattr(job, "bundle_id", "") or "")
        if not old:
            continue
        new = mapping.setdefault(old, new_id())
        if new not in groups:
            groups[new] = []
            order.append(new)
        groups[new].append({"file_path": str(getattr(job, "file_path", "") or ""),
                            "display_name": str(getattr(job, "display_name", "") or "")})
    labels = {str(e.get("id") or ""): str(e.get("label") or "")
              for e in bundles_for(store, tab_key)}
    old_colors = {str(e.get("id") or ""): str(e.get("color") or "")
                  for e in bundles_for(store, tab_key)}
    kept = []
    used: list[str] = []
    for new in order:
        files = groups.get(new) or []
        if len(files) < MIN_MEMBERS:
            continue
        old = next((k for k, v in mapping.items() if v == new), "")
        # 复制出来的集合沿用原集合的颜色 —— 两页上同一组文件看起来是同一组；
        # 只有原颜色缺失/撞色时才换。
        color = remember_color(new, old_colors.get(old) or color_of(old))
        if not color_is_clear(color, used):
            color = remember_color(new, pick_color(used))
        used.append(color)
        kept.append({"id": new, "label": labels.get(old, ""), "color": color,
                     "files": files})
    _write_tab(store, tab_key, kept)
    return mapping


def _write_tab(store: dict, tab_key: str, bundles: list[dict]) -> None:
    """把某标签页的集合列表写回 store（空列表 ⇒ 删掉这个键，文件里不留空壳）。

    `color` 在这里统一归一成 `#RRGGBB`；非法/空颜色不落盘（读的时候还会再补）。
    """
    if not isinstance(store, dict):
        return
    clean = []
    for entry in bundles or []:
        item = dict(entry)
        color = normalize_color(item.get("color"))
        if color:
            item["color"] = color
            remember_color(str(item.get("id") or ""), color)
        else:
            item.pop("color", None)
        clean.append(item)
    tabs = dict(store.get("tabs") or {})
    if clean:
        tabs[str(tab_key or "")] = {"bundles": clean}
    else:
        tabs.pop(str(tab_key or ""), None)
    store["version"] = BUNDLES_VERSION
    store["tabs"] = tabs
