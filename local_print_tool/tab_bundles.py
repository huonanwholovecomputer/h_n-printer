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
     {"id": "b-1a2b3c4d", "label": "", "files": [
         {"file_path": "…", "display_name": "…"}]}]}}}
```
"""

from __future__ import annotations

import json
import logging
import os
import tempfile
import uuid

logger = logging.getLogger(__name__)

BUNDLES_FILENAME = "tab_bundles.json"
BUNDLES_VERSION = 1
MIN_MEMBERS = 2          # 少于 2 个文件的"集合"自动解散


def _bundles_path_for(config_path: str) -> str:
    """由**调用方传入的 config 路径**推导独立集合文件（同目录、固定文件名）。

    刻意不读 `paths`：测试/沙箱传临时配置路径时，集合必须落在临时目录内 —— 否则一次
    验收就写进真实用户的集合（`printer_profiles` 当初踩过同一个坑）。
    正式运行时 `paths.config_path()` 也在 `%APPDATA%\\HN打印工具\\` 下，两者推导结果相同。
    """
    folder = os.path.dirname(os.path.abspath(config_path or "")) or "."
    return os.path.join(folder, BUNDLES_FILENAME)


def new_id() -> str:
    """新的集合 id（`b-` + 8 位十六进制）。"""
    return "b-" + uuid.uuid4().hex[:8]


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
    for entry in raw:
        if not isinstance(entry, dict):
            continue
        files = entry.get("files")
        if not isinstance(files, list):
            continue
        out.append({"id": str(entry.get("id") or "") or new_id(),
                    "label": str(entry.get("label") or ""),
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
    old_labels = {str(e.get("id") or ""): str(e.get("label") or "")
                  for e in bundles_for(store, tab_key)}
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
    for bid in order:
        members = groups[bid]
        if len(members) < MIN_MEMBERS:
            for job in members:                 # 解散：别留孤儿 id
                try:
                    job.bundle_id = ""
                except Exception:
                    pass
            continue
        kept.append({"id": bid, "label": old_labels.get(bid, ""),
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
    for entry in bundles_for(store, tab_key):
        files = [m for m in entry.get("files") or []
                 if member_key(m.get("file_path"), m.get("display_name")) in keys]
        if len(files) >= MIN_MEMBERS:
            kept.append({"id": entry.get("id") or new_id(),
                         "label": entry.get("label") or "",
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
    kept = []
    for new in order:
        files = groups.get(new) or []
        if len(files) < MIN_MEMBERS:
            continue
        old = next((k for k, v in mapping.items() if v == new), "")
        kept.append({"id": new, "label": labels.get(old, ""), "files": files})
    _write_tab(store, tab_key, kept)
    return mapping


def _write_tab(store: dict, tab_key: str, bundles: list[dict]) -> None:
    """把某标签页的集合列表写回 store（空列表 ⇒ 删掉这个键，文件里不留空壳）。"""
    if not isinstance(store, dict):
        return
    tabs = dict(store.get("tabs") or {})
    if bundles:
        tabs[str(tab_key or "")] = {"bundles": bundles}
    else:
        tabs.pop(str(tab_key or ""), None)
    store["version"] = BUNDLES_VERSION
    store["tabs"] = tabs
