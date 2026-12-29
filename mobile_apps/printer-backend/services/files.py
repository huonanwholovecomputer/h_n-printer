# -*- coding: utf-8 -*-
"""文件服务：上传核心 / MD5 索引 / 保留期清理 / 预览图与缩略图。

2026-12-22 单文件巨石拆分：自 app.py 纯搬运。对外 URL / 响应 / 事务边界不变。
依赖解析：本模块内的函数/类互相直接用名字；对 app.py 仍保留的全局（配置、锁、其他模块函数）
一律通过 ``_APP.<name>`` 在调用时动态读取，保证测试 monkeypatch 与运行时重赋值语义等价。
"""
from __future__ import annotations

import os
import glob
import hashlib
import io
import json
import shutil
import subprocess
import tempfile
import threading
import time
import uuid
import re
from datetime import datetime, timedelta

from flask import request, jsonify, send_file


# S3-04（DS-24）：文件访问审计（谁、读了哪个文件、何时）。
# 独立模块：不 import Flask、不依赖 app 的任何全局量；坏了也只影响"记不记"，不影响主流程。
import file_audit

try:
    from PIL import Image
    HAS_PIL = True
    # 防解压炸弹（P0-2）：单张图片像素数上限 5000 万，超限抛 DecompressionBombError
    Image.MAX_IMAGE_PIXELS = 50_000_000
except ImportError:
    HAS_PIL = False

import sys as _sys
_APP = _sys.modules.get("app")
if _APP is None or not hasattr(_APP, "app"):
    _APP = _sys.modules.get("__main__")
if _APP is None or not hasattr(_APP, "app"):
    raise RuntimeError("services.files 必须由 app.py 导入（依赖 app 模块动态解析）")

def _resolve_files_path(stored_path: str) -> str:
    """把 `files.path` 变成真实可访问的路径（两种历史形态都认）。

    2026-11-13 修的真 bug：上传时 `file_path = os.path.join(UPLOAD_DIR, subdir, saved_name)`
    ⇒ `files.path` 里**已经带 uploads/ 前缀**（如 `uploads/docx/x.docx`）。旧代码又拼了一次
    `UPLOAD_DIR` ⇒ 前缀被拼了两遍（uploads 套 uploads）恒不存在 ⇒ `/api/file_preview/<id>` 对**所有类型**
    都回 404（用户看到的"怎么都没有缩略图"一直是这个，不是渲染能力问题）。
    这里：绝对路径原样返回；相对路径先按原样试，不存在才补 UPLOAD_DIR 前缀（兼容更老的库）。
    """
    p = str(stored_path or "").strip()
    if not p:
        return ""
    if os.path.isabs(p):
        return p
    direct = os.path.normpath(p)
    if os.path.isfile(direct):
        return direct
    alt = os.path.normpath(os.path.join(_APP.UPLOAD_DIR, direct))
    return alt if os.path.isfile(alt) else direct


# ===== S2-11（DS-20）：日志脱敏助手 =====
# 日志进 journald（会留 30 天、可被 collect_all 打包回传），所以**顾客原文件名与绝对路径
# 一律不落盘**：排查靠 file_id / MD5 前缀已经够用，原文件名属于顾客隐私，绝对路径会暴露
# 部署目录结构（DS-10 同一类信息面）。错误文本同理：OSError 的 str 里通常带完整路径。
def _redact_filename(name: str) -> str:
    """日志用文件名：只保留扩展名（xxx.pdf → ***.pdf）。"""
    ext = os.path.splitext(name or "")[1].lower()
    return ("***" + ext) if ext else "***"


def looks_like_temp_upload_name(name) -> bool:
    """是否是微信上传留下的临时文件名（tmp_<hex>.<ext>）—— 对顾客没有意义。"""
    return bool(_APP._TEMP_UPLOAD_NAME_RE.match(str(name or "").strip()))


def clean_original_name(name, ext_lower="", max_len=200) -> str:
    """把客户端自报的原文件名规整成可安全落库/展示的名字；不可用返回 ""。

    只做**展示/审计用**的规整，不参与落盘路径（落盘名仍然由服务端自己生成）：
      · 只取 basename（同时兼容 `\\` 与 `/`）—— 客户端不能借路径改写任何东西；
      · 去掉控制字符/换行，长度截到 max_len（保留扩展名）；
      · 给了 ext_lower 时要求扩展名一致（否则 ""：绝不让展示名与真实格式脱钩，
        页数分析/白名单等按扩展名分支的逻辑都读这个字段）。
    """
    raw = str(name or "").strip()
    if not raw:
        return ""
    base = raw.replace("\\", "/").split("/")[-1].strip()
    if not base or base in (".", ".."):
        return ""
    base = "".join(ch for ch in base if ch >= " " and ch != "\x7f")
    if not base:
        return ""
    if len(base) > max_len:
        stem, ext = os.path.splitext(base)
        base = (stem[:max(1, max_len - len(ext))] or "file") + ext
    if ext_lower and os.path.splitext(base)[1].lower().lstrip(".") != str(ext_lower).lower():
        return ""
    return base


# ===== S3-04（DS-24）：文件访问审计的唯一入口 =====
def _audit_ext(name) -> str:
    """从文件名/路径里只取扩展名（S2-11：审计只记扩展名，不记原文件名）。"""
    try:
        return os.path.splitext(str(name or ""))[1].lower()
    except Exception:  # noqa: BLE001
        return ""


def _audit_file_access(action, result, file_id="", openid="", actor="",
                       task_id=None, ext="", count=None):
    """记一条文件访问审计（谁、读了哪个文件、何时）。

    fail-open 的第二层：`file_audit.record()` 自身吞一切异常，这里再兜一层 —— 审计模块/字段
    出任何问题都**不许**改变下载、删除、列表的正常返回。`ip` 用 `request.remote_addr`
    （ProxyFix 已还原 nginx 之后的真实 IP），**不信任**原始 `X-Forwarded-For`。
    """
    try:
        try:
            ip = request.remote_addr or ""
        except Exception:  # noqa: BLE001  非请求上下文（后台任务复用本函数）时没有 IP
            ip = ""
        file_audit.record(action, result, file_id=file_id, openid=openid, actor=actor,
                          task_id=task_id, ip=ip, ext=ext, count=count)
    except Exception as e:  # noqa: BLE001
        print("  [AUDIT] 文件访问审计记录失败（已忽略，不影响主流程）: %s" % type(e).__name__)


def _clamp_retention_hours(value):
    """规范化客户保留模式；非法/缺失返回 0（= 遵从服务器当前设置）。"""
    try:
        hours = int(value)
    except (TypeError, ValueError):
        return 0
    if hours == _APP.IMMEDIATE_DELETE_RETENTION_HOURS:
        return _APP.IMMEDIATE_DELETE_RETENTION_HOURS
    if hours <= 0:
        return 0
    return min(hours, _APP.MAX_RETENTION_HOURS)


def get_retention_limits():
    """对外暴露的保留期口径（移动端选择器用；也用于测试）。"""
    cfg = _APP.load_retention_config()
    server_retention_hours = max(
        0,
        int(cfg.get("days", 0) or 0) * 24 + int(cfg.get("hours", 0) or 0),
    )
    return {
        "max_retention_hours": _APP.MAX_RETENTION_HOURS,
        "default_retention_hours": _APP.DEFAULT_FILE_RETENTION_HOURS,
        "choices_hours": list(_APP.RETENTION_CHOICES_HOURS),
        "immediate_delete_hours": _APP.IMMEDIATE_DELETE_RETENTION_HOURS,
        "server_retention_hours": server_retention_hours,
    }


def get_ext_dir(ext):
    """根据扩展名返回对应的子目录名，若未知则返回 'other'"""
    ext = ext.lower().lstrip(".")
    return _APP.EXT_DIR_MAP.get(ext, "other")


def get_file_md5(file_path):
    """分块计算文件 MD5，支持大文件"""
    md5 = hashlib.md5()
    with open(file_path, "rb") as f:
        while True:
            chunk = f.read(8192)
            if not chunk:
                break
            md5.update(chunk)
    return md5.hexdigest()


def load_md5_index():
    """加载 MD5 索引文件，不存在则返回空字典。
    兼容两种格式：旧 {md5: rel_path} 和 新 {md5: {path, original_name, page_count, page_count_verified}}"""
    with _APP._md5_index_lock:
        if not os.path.exists(_APP.MD5_INDEX_FILE):
            return {}
        try:
            with open(_APP.MD5_INDEX_FILE, "r", encoding="utf-8") as f:
                return json.load(f)
        except (json.JSONDecodeError, IOError):
            return {}


def save_md5_index(index):
    """保存 MD5 索引到文件"""
    with _APP._md5_index_lock:
        os.makedirs(_APP.UPLOAD_DIR, exist_ok=True)
        with open(_APP.MD5_INDEX_FILE, "w", encoding="utf-8") as f:
            json.dump(index, f, ensure_ascii=False, indent=2)


def _md5_entry_get(index, md5):
    """读取 MD5 条目，兼容旧格式 {md5: rel_path}"""
    val = index.get(md5)
    if val is None:
        return None
    if isinstance(val, str):
        return {"path": val, "original_name": "", "page_count": 0, "page_count_verified": False}
    return val


def _md5_entry_set(index, md5, path=None, original_name=None, page_count=None,
                   page_count_verified=None, openid=None):
    """写入/更新 MD5 条目，自动升级旧格式。返回更新后的 index。"""
    existing = index.get(md5)
    if isinstance(existing, str):
        existing = {"path": existing, "original_name": "", "page_count": 0, "page_count_verified": False}
    elif existing is None:
        existing = {}
    if path is not None:
        existing["path"] = path
    if original_name is not None:
        existing["original_name"] = original_name
    if page_count is not None:
        existing["page_count"] = page_count
    if page_count_verified is not None:
        existing["page_count_verified"] = page_count_verified
    if openid is not None:
        existing["openid"] = openid
    index[md5] = existing
    return index


def _md5_entry_has_verified_count(index, md5):
    """检查某 MD5 是否有已验证的页数"""
    entry = _APP._md5_entry_get(index, md5)
    if not entry:
        return False
    return entry.get("page_count", 0) > 0 and entry.get("page_count_verified", False)


def _cached_verified_page_count(file_md5, openid, md5_index=None):
    """按 MD5 取「已验证页数」缓存（S2-05）。**只认同一属主**的缓存。

    为什么要有 files 表这条兜底：MD5 索引条目是"md5 → 某一个副本的路径 + 页数"，
    副本被属主删除或过期清理时该条目会被摘掉 —— 但"这版文档共几页"是**内容属性**，
    与哪一个副本还在无关。以前只认索引 ⇒ 删掉一个副本就把页数缓存一起忘了，
    后来者重新上传同一版 Word 又要等设备重新分析（顾客多等一轮、多一次下载转换）。

    为什么限定 openid（DS-14 的存在性预言机）：跨用户复用页数缓存会让"上传即拿到页数"
    与"上传后要等设备分析"形成可观测差异 —— 攻击者拿一份候选文档来试，就能判断
    "这份内容是否已经在系统里被别人传过"（`reused` 字段虽然拆了，这条旁路会重新打开）。
    只认自己的缓存后，第二个用户上传同一内容与上传全新内容的响应完全一致。
    """
    if not file_md5 or not openid:
        return 0
    idx = md5_index if md5_index is not None else _APP.load_md5_index()
    entry = _APP._md5_entry_get(idx, file_md5) or {}
    try:
        if (entry.get("openid") == openid and entry.get("page_count_verified")
                and int(entry.get("page_count") or 0) > 0):
            return int(entry["page_count"])
    except (TypeError, ValueError):
        pass
    conn = _APP.get_db()
    try:
        row = conn.execute(
            "SELECT page_count FROM files WHERE md5 = ? AND openid = ? AND page_count_verified = 1 "
            "AND page_count > 0 ORDER BY created_at DESC LIMIT 1",
            (file_md5, openid),
        ).fetchone()
    finally:
        conn.close()
    return int(row["page_count"]) if row else 0


def _path_reference_index(conn):
    """S2-05：物理路径 → 仍指向它的 files 行 id 集合（批量删除时用一次扫描）。

    新上传每行都有**自己的副本**，正常情况下一个路径只对应一行；本索引主要给存量数据
    兜底：历史 MD5 去重让多行共享同一物理文件，任一行到期都不能把别人的文件带走。
    """
    refs = {}
    for row in conn.execute("SELECT id, path FROM files WHERE path != ''"):
        p = row["path"]
        if not p:
            continue
        refs.setdefault(os.path.normpath(p), set()).add(row["id"])
    return refs


def _path_shared_by_others(conn, file_path, file_id):
    """该物理路径是否仍被**其它** files 行引用（单行删除用；批量见 _path_reference_index）。"""
    if not file_path:
        return False
    norm = os.path.normpath(file_path)
    for row in conn.execute("SELECT id, path FROM files WHERE path != '' AND id != ?", (file_id,)):
        if row["path"] and os.path.normpath(row["path"]) == norm:
            return True
    return False


def _purge_file_after_print(file_id):
    """按“立即删除”模式清理刚打印完成的文件。

    只删除物理文件并清空 files.path；订单/文件元数据保留，历史订单详情仍可展示。
    若同一物理文件仍被其它 files 行引用（历史 MD5 去重），只清当前行，绝不误删
    其它订单仍在使用的文件。
    """
    if not file_id:
        return False
    conn = _APP.get_db()
    path = ""
    shared = False
    row = None
    try:
        row = conn.execute(
            "SELECT id, path, original_name, openid, retention_hours "
            "FROM files WHERE id = ?",
            (file_id,),
        ).fetchone()
        if not row or int(row["retention_hours"] or 0) != _APP.IMMEDIATE_DELETE_RETENTION_HOURS:
            return False

        active_statuses = ('queued', 'printing', 'accepted', 'reserved',
                           'scheduled', 'waiting', 'downloading')
        placeholders = ",".join("?" for _ in active_statuses)
        busy = conn.execute(
            f"SELECT 1 FROM order_files WHERE file_id = ? AND status IN ({placeholders}) LIMIT 1",
            (file_id, *active_statuses),
        ).fetchone()
        if not busy:
            busy = conn.execute(
                f"SELECT 1 FROM orders WHERE file_id = ? AND status IN ({placeholders}) LIMIT 1",
                (file_id, *active_statuses),
            ).fetchone()
        if busy:
            print(f"  [DEL] 立即删除暂缓：文件 {file_id[:8]}... 仍被其它活跃订单使用")
            return False

        path = row["path"] or ""
        if not path:
            return False
        shared = _APP._path_shared_by_others(conn, path, file_id)
        if not shared and os.path.exists(path):
            try:
                os.remove(path)
            except OSError as e:
                print(f"  [DEL] 立即删除文件失败 {_APP._rel_display(path)}: {type(e).__name__}")
                return False

        conn.execute("UPDATE files SET path = '', size = 0 WHERE id = ?", (file_id,))
        conn.commit()
    finally:
        conn.close()

    # 2026-11：文件没了，预览缓存也不该留着（否则 uploads/previews 只增不减）
    _APP._drop_previews(file_id)

    if path and not shared:
        try:
            rel = os.path.relpath(path, _APP.UPLOAD_DIR)
            index = _APP.load_md5_index()
            dead = [
                k for k, v in index.items()
                if (isinstance(v, str) and v == rel)
                or (isinstance(v, dict) and v.get("path") == rel)
            ]
            for k in dead:
                index.pop(k, None)
            if dead:
                _APP.save_md5_index(index)
        except Exception as e:  # noqa: BLE001
            print(f"  [DEL] 立即删除后清理 MD5 索引失败: {type(e).__name__}")

    if shared:
        print(f"  [DEL] 文件 {file_id[:8]}... 已按立即删除清空；物理文件仍被其它记录引用")
    else:
        print(f"  [DEL] 文件 {file_id[:8]}... 打印完成后已立即从服务器删除")
    if row is not None:
        _APP._audit_file_access(
            "delete", "ok", file_id=file_id, openid=row["openid"] or "",
            actor="system", ext=_APP._audit_ext(row["original_name"]),
        )
    return True


def build_md5_index():
    """扫描 uploads/ 目录下所有文件，构建 MD5 索引。已有索引则跳过全量重建但会补全缺失条目。"""
    os.makedirs(_APP.UPLOAD_DIR, exist_ok=True)

    # 提取所有已索引的相对路径（兼容新旧格式）
    def _indexed_paths(idx):
        paths = set()
        for v in idx.values():
            if isinstance(v, str):
                paths.add(v)
            elif isinstance(v, dict) and v.get("path"):
                paths.add(v["path"])
        return paths

    existing = _APP.load_md5_index()
    if existing:
        indexed = _indexed_paths(existing)
        for root, dirs, files in os.walk(_APP.UPLOAD_DIR):
            if os.path.basename(root) == "avatars":
                continue
            for fname in files:
                if fname == "md5_index.json":
                    continue
                fpath = os.path.join(root, fname)
                rel = os.path.relpath(fpath, _APP.UPLOAD_DIR)
                if rel not in indexed:
                    try:
                        md5 = _APP.get_file_md5(fpath)
                        if md5 not in existing:
                            # 新格式：存储字典
                            ext = os.path.splitext(fname)[1].lower().lstrip(".")
                            existing[md5] = {
                                "path": rel, "original_name": fname,
                                "page_count": 0, "page_count_verified": False,
                            }
                            print(f"  [MD5] 补充索引: {md5[:8]}... → {rel}")
                    except Exception as e:
                        print(f"  [MD5] 扫描文件失败 {_APP._rel_display(fpath)}: {type(e).__name__}")
        _APP.save_md5_index(existing)
        print(f"  [MD5] 索引已更新，共 {len(existing)} 条记录")
        return

    # 首次构建：全量扫描，使用新格式
    print("  [MD5] 首次构建 MD5 索引...")
    index = {}
    for root, dirs, files in os.walk(_APP.UPLOAD_DIR):
        if os.path.basename(root) == "avatars":
            continue
        for fname in files:
            if fname == "md5_index.json":
                continue
            fpath = os.path.join(root, fname)
            rel = os.path.relpath(fpath, _APP.UPLOAD_DIR)
            try:
                md5 = _APP.get_file_md5(fpath)
                ext = os.path.splitext(fname)[1].lower().lstrip(".")
                if md5 in index:
                    print(f"  [MD5] 重复文件: {_APP._rel_display(fpath)}")
                index[md5] = {
                    "path": rel, "original_name": fname,
                    "page_count": 0, "page_count_verified": False,
                }
            except Exception as e:
                print(f"  [MD5] 扫描文件失败 {_APP._rel_display(fpath)}: {type(e).__name__}")
    _APP.save_md5_index(index)
    print(f"  [MD5] 索引构建完成，共 {len(index)} 条记录")


def load_retention_config():
    """加载保留时间配置，不存在则返回默认值"""
    if not os.path.exists(_APP.RETENTION_CONFIG_FILE):
        return dict(_APP.DEFAULT_RETENTION)
    try:
        with open(_APP.RETENTION_CONFIG_FILE, "r", encoding="utf-8") as f:
            cfg = json.load(f)
        # 确保必要字段存在
        cfg.setdefault("days", _APP.DEFAULT_RETENTION["days"])
        cfg.setdefault("hours", _APP.DEFAULT_RETENTION["hours"])
        return cfg
    except (json.JSONDecodeError, IOError):
        return dict(_APP.DEFAULT_RETENTION)


def save_retention_config(cfg):
    """保存保留时间配置到文件"""
    os.makedirs(_APP.UPLOAD_DIR, exist_ok=True)
    with open(_APP.RETENTION_CONFIG_FILE, "w", encoding="utf-8") as f:
        json.dump(cfg, f, ensure_ascii=False, indent=2)


def cleanup_expired_files():
    """清理过期文件（删磁盘 + 清空路径）与幽灵文件记录。

    - 过期文件：删磁盘文件、清空 files.path（保留记录，历史/引用完整性）
    - 幽灵记录（path 已清空或物理文件缺失 + 未关联活跃订单）：直接删除 files 记录，
      否则会污染页数分析补推——每次打印机上线重推已清理文件 → 下载 404 刷屏

    跳过仍在活跃订单中引用的文件（reserved/queued/printing/accepted/scheduled/
    waiting/downloading），防止清理掉尚未完成或崩溃后待恢复的打印任务所需文件。
    幽灵清理不受保留期限制（物理已清理的记录无需等待过期）。"""
    cfg = _APP.load_retention_config()
    days = cfg.get("days", 0)
    hours = cfg.get("hours", 0)
    no_retention = (days == 0 and hours == 0)

    conn = _APP.get_db()

    # 收集所有活跃订单引用的 file_id
    # （P2-3）补全遗漏状态：scheduled（预约待下发）/ waiting（文件就绪等打印）/
    # downloading（文件下载中）——之前漏掉会误删预约单尚未打印所需的文件
    active_statuses = ('queued', 'printing', 'accepted', 'reserved',
                       'scheduled', 'waiting', 'downloading')
    status_placeholders = ",".join("?" for _ in active_statuses)
    active_file_ids = set()
    for (fid,) in conn.execute(
        f"SELECT DISTINCT file_id FROM orders WHERE file_id IS NOT NULL AND status IN ({status_placeholders})",
        active_statuses,
    ).fetchall():
        if fid:
            active_file_ids.add(fid)
    for (fid,) in conn.execute(
        f"SELECT DISTINCT file_id FROM order_files WHERE file_id IS NOT NULL AND status IN ({status_placeholders})",
        active_statuses,
    ).fetchall():
        if fid:
            active_file_ids.add(fid)

    if active_file_ids:
        print(f"  [CLEANUP] 跳过 {len(active_file_ids)} 个活跃订单引用的文件")

    # v4.4 修复：MD5 去重复用会让多个 files 行共享同一物理文件（上传时复用 existing_path）。
    # 收集活跃行引用的全部物理路径——即使某行已过期且非活跃，只要其物理路径仍被其他活跃行
    # 引用，删除时必须跳过；否则排队/打印中订单的文件会被提前删掉（下载 404，如订单 failed）。
    active_paths = set()
    if active_file_ids:
        _ph = ",".join("?" for _ in active_file_ids)
        for (_p,) in conn.execute(
            f"SELECT path FROM files WHERE id IN ({_ph}) AND path != ''", list(active_file_ids)
        ).fetchall():
            if _p:
                active_paths.add(os.path.normpath(_p))

    # S2-05（DS-14）：路径 → 仍引用它的行集合。一次扫描，循环里只做集合判断。
    path_refs = _APP._path_reference_index(conn)

    # ---- 幽灵记录清理（不受保留期限制）----
    ghost_ids = []
    for (fid, fpath) in conn.execute("SELECT id, path FROM files").fetchall():
        if fid in active_file_ids:
            continue
        if not fpath or not os.path.exists(fpath):
            ghost_ids.append(fid)
    if ghost_ids:
        placeholders = ",".join("?" for _ in ghost_ids)
        conn.execute(f"DELETE FROM files WHERE id IN ({placeholders})", ghost_ids)
        conn.commit()
        print(f"  [CLEANUP] 已删除 {len(ghost_ids)} 条幽灵文件记录（物理已清理，防止页数分析补推刷屏）")

    cutoff = datetime.now() - timedelta(days=days, hours=hours)
    cutoff_str = cutoff.strftime("%Y-%m-%d %H:%M:%S")

    # ===== S1-03：客户自选保留期的文件按**各自的** retention_hours 到期 =====
    # 这一段必须在 `no_retention` 早退**之前**：管理员把全局策略设成"永不过期"时，
    # 客户明确选了 24h 的文件仍然必须按时删除（D-6 的口径是"由客户决定删除时间"）。
    per_file_rows = conn.execute(
        """SELECT id, path, retention_hours FROM files
            WHERE path != '' AND COALESCE(retention_hours, 0) > 0
              AND datetime(created_at, '+' || retention_hours || ' hours')
                  <= datetime('now', 'localtime')"""
    ).fetchall()
    # “立即删除”订单若在 print_success 之后清理失败（例如短暂文件占用），定时扫描兜底。
    # 仅命中已经打印成功、且没有活跃订单引用的文件，上传后尚未下单的文件不会被误删。
    immediate_rows = conn.execute(
        """SELECT DISTINCT f.id, f.path, f.retention_hours FROM files f
           WHERE f.path != '' AND COALESCE(f.retention_hours, 0) = ?
             AND EXISTS (
                 SELECT 1 FROM order_files done
                 WHERE done.file_id = f.id AND done.status = 'sent'
             )
             AND NOT EXISTS (
                 SELECT 1 FROM order_files busy
                 WHERE busy.file_id = f.id AND busy.status IN
                     ('queued', 'printing', 'accepted', 'reserved',
                      'scheduled', 'waiting', 'downloading')
             )
             AND NOT EXISTS (
                 SELECT 1 FROM orders busy_order
                 WHERE busy_order.file_id = f.id AND busy_order.status IN
                     ('queued', 'printing', 'accepted', 'reserved',
                      'scheduled', 'waiting', 'downloading')
             )""",
        (_APP.IMMEDIATE_DELETE_RETENTION_HOURS,),
    ).fetchall()
    # 0 天 0 小时 = 全局策略永不过期（但上面的"客户自选到期"仍要执行）
    if no_retention:
        rows = []
        if not per_file_rows and not immediate_rows:
            conn.close()
            _APP._prune_local_thumbs(force=True)
            return
    else:
        rows = conn.execute(
            "SELECT id, path FROM files WHERE created_at < ? AND path != ''",
            (cutoff_str,),
        ).fetchall()
    # 合并去重（同一个文件可能同时命中全局与自选口径）
    _seen_ids = {r["id"] for r in rows}
    for _r in per_file_rows:
        if _r["id"] not in _seen_ids:
            rows = list(rows) + [_r]
            _seen_ids.add(_r["id"])
    for _r in immediate_rows:
        if _r["id"] not in _seen_ids:
            rows = list(rows) + [_r]
            _seen_ids.add(_r["id"])

    md5_index = _APP.load_md5_index()
    deleted_count = 0
    skipped_active = 0
    shared_skipped = 0

    for row in rows:
        file_id = row["id"]
        file_path = row["path"]

        # 跳过活跃订单引用的文件
        if file_id in active_file_ids:
            skipped_active += 1
            continue

        # v4.4：共享物理文件保护——本行过期且非活跃，但物理路径仍被其他活跃行引用 → 跳过删除
        if file_path and os.path.normpath(file_path) in active_paths:
            skipped_active += 1
            continue

        # S2-05（DS-14）存量共享文件保护：本行到期，但仍有**别的行**指向同一物理路径
        # （历史 MD5 去重的产物）⇒ 只清自己的这一行、**绝不删盘**：另一方（保留期更长、
        # 还没到期）还要下载，删掉就是"一方到期把另一方文件弄悬空"。等最后一个引用它的
        # 行也到期时，才会走下面的正常删除分支。
        _norm_path = os.path.normpath(file_path) if file_path else ""
        _ref_ids = path_refs.get(_norm_path) if _norm_path else None
        if _ref_ids and len(_ref_ids - {file_id}) > 0:
            conn.execute("UPDATE files SET path = '', size = 0 WHERE id = ?", (file_id,))
            _APP._drop_previews(file_id)
            _ref_ids.discard(file_id)
            deleted_count += 1
            shared_skipped += 1
            continue
        if _ref_ids is not None:
            _ref_ids.discard(file_id)

        # 删除磁盘文件
        if file_path and os.path.exists(file_path):
            try:
                os.remove(file_path)
            except OSError as e:
                print(f"  [CLEANUP] 删除文件失败 {_APP._rel_display(file_path)}: {type(e).__name__}")
                continue

        # 从 MD5 索引中移除（兼容新旧格式）
        rel_path = os.path.relpath(file_path, _APP.UPLOAD_DIR) if file_path else None
        if rel_path:
            keys_to_remove = [
                k for k, v in md5_index.items()
                if (isinstance(v, str) and v == rel_path) or
                   (isinstance(v, dict) and v.get("path") == rel_path)
            ]
            for k in keys_to_remove:
                del md5_index[k]

        # 清空 files 表中的路径（保留记录本身，下轮清理时作为幽灵删除）
        conn.execute("UPDATE files SET path = '', size = 0 WHERE id = ?", (file_id,))
        _APP._drop_previews(file_id)
        deleted_count += 1

    conn.commit()
    conn.close()

    if skipped_active > 0:
        print(f"  [CLEANUP] 已跳过 {skipped_active} 个活跃订单引用的过期文件")
    if shared_skipped > 0:
        print(f"  [CLEANUP] {shared_skipped} 个过期行与其它行共享物理文件：只清记录，文件保留给另一方")
    if deleted_count > 0:
        _APP.save_md5_index(md5_index)
        print(f"  [CLEANUP] 已清理 {deleted_count} 个过期文件（cutoff={cutoff_str}）")
        # 通知所有在线打印机同步清理本地缓存
        _APP._notify_clients("storage_config_updated", {
            "retention_days": days,
            "retention_hours": hours,
        })

    # 清理 uploads/ 根目录下的孤儿临时文件（上传中断遗留，无 files 表记录）
    import re
    try:
        orphan_deleted = 0
        for fname in os.listdir(_APP.UPLOAD_DIR):
            fpath = os.path.join(_APP.UPLOAD_DIR, fname)
            if not os.path.isfile(fpath):
                continue
            # 临时文件命名格式: <32位hex uuid>.<ext>
            if not re.match(r'^[0-9a-f]{32}\.\w+$', fname):
                continue
            # 保留至少 1 小时，防止误删正在上传中的文件
            mtime = datetime.fromtimestamp(os.path.getmtime(fpath))
            if (datetime.now() - mtime).total_seconds() < 3600:
                continue
            try:
                os.remove(fpath)
                orphan_deleted += 1
            except OSError:
                pass
        if orphan_deleted > 0:
            print(f"  [CLEANUP] 已清理 {orphan_deleted} 个孤儿临时文件")
    except Exception as e:
        print(f"  [CLEANUP] 清理孤儿临时文件出错: {e}")

    # 同步按全局保留期清理本地单云端缩略图（与上传文件/预览缓存遵循同一保留策略）
    _APP._prune_local_thumbs(force=True)


PREVIEW_MAX_PX = 1024                      # 长边像素上限（需求写的就是 1024×1024）


# 2026-11-19（用户要求「服务器带宽受限，要极低体积」）：预览图分三档尺寸 + WebP/JPEG 协商。
#   t=320 列表小图 / p=640 预览默认 / z=1024 放大（接结算页 v7.26.2 的「⤢ 放大」）。
#   老客户端不带 size/fmt ⇒ 维持 1024 + JPEG（线上零行为变化）；小程序/APP 显式传 p + webp。
#   实测（A4 文本页，同一页）：z/jpeg(q95) 149KB → p/webp 27KB，带宽 5.5 倍；
#   同尺寸 WebP 比 JPEG 再省 35~40%，所以「降分辨率」是大头、换格式是第二步。
_PREVIEW_SIZES = {"t": 320, "p": 640, "z": PREVIEW_MAX_PX}


_PREVIEW_DEFAULT_SIZE = "z"


_PREVIEW_FMT_JPEG = "jpeg"


_PREVIEW_FMT_WEBP = "webp"


def _has_preview_for(name_or_path: str) -> bool:
    """这个文件名/路径有没有可见预览图（图片类 + PDF + Office 文档）。"""
    ext = os.path.splitext(str(name_or_path or ""))[1].lower()
    return ext in _APP._PREVIEW_IMAGE_EXTS or ext == ".pdf" or ext in _APP._PREVIEW_OFFICE_EXTS


def _preview_stem(file_id: str, mtime_token: str) -> str:
    """预览缓存文件的公共前缀：只留 id 的安全字符（防目录穿越），mtime 当版本号。"""
    safe_id = re.sub(r"[^0-9A-Za-z_-]", "", str(file_id))[:64] or "x"
    safe_mt = re.sub(r"[^0-9]", "", str(mtime_token))[:20] or "0"
    return f"{safe_id}_{safe_mt}"


def _preview_tier_files(file_id: str) -> list[str]:
    """该文件已上传的首页缩略图（t/p/z 档、不分格式）。"""
    safe_id = re.sub(r"[^0-9A-Za-z_-]", "", str(file_id))[:64]
    if not safe_id or not os.path.isdir(_APP.PREVIEW_DIR):
        return []
    out = []
    for p in glob.glob(os.path.join(_APP.PREVIEW_DIR, f"{safe_id}_*")):
        if _APP._PREVIEW_TIER_RE.search(os.path.basename(p)):
            out.append(p)
    return out


def _preview_id_index():
    """PREVIEW_DIR 里已有首页缩略图的 safe_id 集合；目录读不到时返回 None（退回逐个 glob）。

    命名规则与 `_preview_stem` 同源：`<safe_id>_<mtime>[_p<页号>]_<t|p|z>.<ext>`。
    用 `_PREVIEW_TIER_RE` 找末尾的 `_<mtime>_<t|p|z>.<ext>`，它前面的那段就是 safe_id ——
    与老实现（`glob(f"{safe_id}_*")` + 同一条正则）逐 id 等价，见
    other/tests/verify_revenue_perf.py 的 B 段对拍。`_p<页号>` 那些是第 2 页起的图，
    不算「有首页缩略图」（正则不带 `_pN`，多页上传不会把第 1 页的判断撑开）。
    """
    try:
        stamp = os.stat(_APP.PREVIEW_DIR).st_mtime_ns
    except OSError:
        return None
    cached = _APP._PREVIEW_INDEX_CACHE
    if cached.get("stamp") == stamp:
        return cached.get("ids") or frozenset()
    ids = set()
    try:
        names = os.listdir(_APP.PREVIEW_DIR)
    except OSError:
        return None
    for nm in names:
        m = _APP._PREVIEW_TIER_RE.search(nm)
        if m and m.start() > 0:
            ids.add(nm[:m.start()])
    ids = frozenset(ids)
    cached["stamp"] = stamp
    cached["ids"] = ids
    return ids


def _preview_tier_exists(file_id: str) -> bool:
    safe_id = re.sub(r"[^0-9A-Za-z_-]", "", str(file_id))[:64]
    if not safe_id:
        return False
    ids = _APP._preview_id_index()
    if ids is None:
        # 目录不可读时退回老口径，宁可慢也不误判「这一行没有预览图」
        return bool(_APP._preview_tier_files(file_id))
    return safe_id in ids


def _preview_tier_file(file_id: str, mtime_token: str, size_tok: str = "p",
                       fmt_tok: str = _PREVIEW_FMT_JPEG) -> str:
    """首页现成的缩略图（先精确档位，再逐级放宽；返回原图路径，不做转码）。"""
    seen = set()
    for sz in (size_tok, "p", "t", "z"):
        for fm in (fmt_tok, _PREVIEW_FMT_WEBP, _PREVIEW_FMT_JPEG):
            if (sz, fm) in seen:
                continue
            seen.add((sz, fm))
            p = _APP._preview_cache_path(file_id, mtime_token, 1, sz, fm)
            if os.path.isfile(p):
                return p
    return ""


def _preview_scale_file(src_path: str, dst_path: str, max_px: int, fmt: str) -> str:
    """把已有的一页缩略图缩到 max_px/目标格式写进 dst（成功返回落盘路径，失败空串）。

    只缩不放：源图比目标档位小就原样转码 —— 放大只会糊，没有信息量。
    编码器可能悄悄回落成 JPEG（服务端没 WebP 能力时）：字节格式必须和落盘扩展名一致，
    否则 `_send_preview_file` 按扩展名报 MIME，浏览器可能拒收，所以这里改回 .jpg 落盘。
    """
    if os.path.normcase(src_path) == os.path.normcase(dst_path):
        return dst_path
    try:
        from PIL import Image
        with Image.open(src_path) as im:
            im = _APP._flatten_to_rgb(im)
            im.thumbnail((max(64, int(max_px)), max(64, int(max_px))), Image.LANCZOS)
            data = _APP._encode_preview_image(im, fmt)
        target = dst_path
        if fmt == _PREVIEW_FMT_WEBP and not data.startswith(b"RIFF"):
            target = os.path.splitext(dst_path)[0] + ".jpg"
        os.makedirs(_APP.PREVIEW_DIR, exist_ok=True)
        tmp = target + ".part"
        with open(tmp, "wb") as fh:
            fh.write(data)
        os.replace(tmp, target)
        return target
    except Exception as e:  # noqa: BLE001  转码失败就换下一份候选，绝不让预览 500
        print(f"  [PREVIEW] 档位转码失败 {src_path} → {dst_path}: {e}")
        try:
            os.remove(dst_path + ".part")
        except OSError:
            pass
        return ""


def _preview_reuse_page(file_id: str, mtime_token: str, page_no: int,
                        size_tok: str, fmt_tok: str, engine: str = "") -> str:
    """缓存未命中时，复用同页任何一份现成的图（客户端从「实际打印用的 PDF」渲的、或历史渲的）。

    这是 2026-11-21 的关键口径：客户端上传的是 1024（z）档，而小额预览要 320/640；
    以前换档位会重新走 `_render_preview_page`（Office 又起一次 LibreOffice 重渲，
    字体/分页跟本地 Word 打出来的不一样）。现在先找现成图，需要时**只做本地缩图/转码**，
    服务端渲染只在「这一页真的谁都没渲过」时才发生。
    """
    eng = engine if engine in _APP.MD_PREVIEW_ENGINES else ""
    dst = _APP._preview_cache_path(file_id, mtime_token, page_no, size_tok, fmt_tok, eng)
    seen = set()
    fallback = ""
    for sz in (size_tok, "z", "p", "t"):
        for fm in (fmt_tok, _PREVIEW_FMT_JPEG, _PREVIEW_FMT_WEBP):
            if (sz, fm) in seen:
                continue
            seen.add((sz, fm))
            src = _APP._preview_cache_path(file_id, mtime_token, page_no, sz, fm, eng)
            if not os.path.isfile(src):
                continue
            if os.path.normcase(src) == os.path.normcase(dst):
                return src
            got = _APP._preview_scale_file(src, dst, _PREVIEW_SIZES[size_tok], fmt_tok)
            if got:
                return got
            # 转档失败（服务端没装 Pillow / 编码器缺失 / 图损坏）时的兜底：原样发这张
            # 现成的图。绝不能掉进渲染分支 —— 纯文本服务端根本不会渲，硬渲就是 415，
            # 等于把客户端已经传上来的缩略图弄丢（v7.30 之前的 tier 分支就是这个语义）。
            if not fallback:
                fallback = src
    return fallback


def _preview_any_cached(file_id: str, mtime_token: str, page_no: int = 1,
                        engine: str = "") -> str:
    """该页有没有任何档位的现成图（给 415 闸门用：有图就该放行，不管是不是服务端渲的）。"""
    for sz in ("z", "p", "t"):
        for fm in (_PREVIEW_FMT_JPEG, _PREVIEW_FMT_WEBP):
            p = _APP._preview_cache_path(file_id, mtime_token, page_no, sz, fm, engine)
            if os.path.isfile(p):
                return p
    return ""


def _preview_size_token(raw) -> str:
    """解析 `?size=`：认 t/p/z，其它（含空、大小写混杂、乱填）一律回落默认档。"""
    tok = str(raw or "").strip().lower()
    return tok if tok in _PREVIEW_SIZES else _PREVIEW_DEFAULT_SIZE


def _preview_webp_ready() -> bool:
    """服务端 Pillow 能不能编 WebP（只探一次；没有就永远回落 JPEG，绝不让预览挂掉）。"""
    if "webp" not in _APP._preview_caps:
        try:
            from PIL import features              # 函数内导入：PIL 缺失不影响后端启动
            _APP._preview_caps["webp"] = bool(features.check("webp"))
        except Exception:  # noqa: BLE001
            _APP._preview_caps["webp"] = False
        if not _APP._preview_caps["webp"]:
            print("  [PREVIEW] 服务端 Pillow 没有 WebP 编码能力，预览一律回落 JPEG")
    return bool(_APP._preview_caps["webp"])


def _preview_fmt_token(raw) -> str:
    """解析 `?fmt=`：只认 jpeg/webp；要 WebP 但服务端编不出来 ⇒ 回落 JPEG。"""
    tok = str(raw or "").strip().lower()
    if tok in (_PREVIEW_FMT_WEBP, "image/webp"):
        return _PREVIEW_FMT_WEBP if _APP._preview_webp_ready() else _PREVIEW_FMT_JPEG
    return _PREVIEW_FMT_JPEG


def _sniff_image_fmt(data) -> str:
    """按魔数认回真实格式（WebP 编码失败回落 JPEG 时，缓存扩展名/mimetype 得跟着变）。"""
    head = bytes(data or b"")[:16]
    if head.startswith(b"\xff\xd8\xff"):
        return _PREVIEW_FMT_JPEG
    if len(head) >= 12 and head[8:12] == b"WEBP":
        return _PREVIEW_FMT_WEBP
    return ""


def _preview_cache_path(file_id: str, mtime_token: str, page: int = 1,
                        size: str = _PREVIEW_DEFAULT_SIZE,
                        fmt: str = _PREVIEW_FMT_JPEG, engine: str = "") -> str:
    """缓存文件名：默认档（1024/JPEG）沿用旧名字（历史缓存继续命中），其它档加后缀。

    `<stem>.jpg` / `<stem>_p2.jpg` = z+jpeg（2026-11-13 之前的唯一产物）
    `<stem>_p<size>.<ext>` / `<stem>_p<N>_<size>.<ext>` = 新档位
    """
    stem = _APP._preview_stem(file_id, mtime_token)
    if engine in ("wkhtmltopdf", "browser", "pandoc"):
        stem += "_md" + engine
    page = max(1, int(page or 1))
    size = size if size in _PREVIEW_SIZES else _PREVIEW_DEFAULT_SIZE
    fmt = _PREVIEW_FMT_WEBP if fmt == _PREVIEW_FMT_WEBP else _PREVIEW_FMT_JPEG
    if size == _PREVIEW_DEFAULT_SIZE and fmt == _PREVIEW_FMT_JPEG:
        if page <= 1:
            return os.path.join(_APP.PREVIEW_DIR, f"{stem}.jpg")
        return os.path.join(_APP.PREVIEW_DIR, f"{stem}_p{page}.jpg")
    ext = "webp" if fmt == _PREVIEW_FMT_WEBP else "jpg"
    if page <= 1:
        return os.path.join(_APP.PREVIEW_DIR, f"{stem}_{size}.{ext}")
    return os.path.join(_APP.PREVIEW_DIR, f"{stem}_p{page}_{size}.{ext}")


def _preview_pdf_path(file_id: str, mtime_token: str) -> str:
    """Office 转换出来的中间 PDF：多页翻页靠它，避免每翻一页重跑一次 soffice。"""
    return os.path.join(_APP.PREVIEW_DIR, f"{_APP._preview_stem(file_id, mtime_token)}.pdf")


def _preview_meta_path(file_id: str, mtime_token: str, engine: str = "") -> str:
    """页数元信息（{pages, rendered}）——让「我的文件」列表能直接给出总页数，不触发生成。"""
    stem = _APP._preview_stem(file_id, mtime_token)
    if engine in ("wkhtmltopdf", "browser", "pandoc"):
        stem += "_md" + engine
    return os.path.join(_APP.PREVIEW_DIR, f"{stem}.json")


def _read_preview_meta(file_id: str, mtime_token: str, engine: str = "") -> dict:
    try:
        with open(_APP._preview_meta_path(file_id, mtime_token, engine), "r", encoding="utf-8") as fh:
            data = json.load(fh)
        return data if isinstance(data, dict) else {}
    except (OSError, ValueError):
        return {}


def _write_preview_meta(file_id: str, mtime_token: str, pages: int, rendered: int,
                        engine: str = "", **extra) -> None:
    path = _APP._preview_meta_path(file_id, mtime_token, engine)
    try:
        os.makedirs(_APP.PREVIEW_DIR, exist_ok=True)
        data = {}
        try:
            with open(path, "r", encoding="utf-8") as fh:
                old = json.load(fh)
            if isinstance(old, dict):
                data.update(old)
        except (OSError, ValueError):
            pass
        data["pages"] = int(pages)
        data["rendered"] = int(rendered)
        if engine in ("wkhtmltopdf", "browser", "pandoc"):
            data["engine"] = engine
        for _k, _v in extra.items():
            if _v is not None:
                data[_k] = _v
        tmp = path + ".tmp"
        with open(tmp, "w", encoding="utf-8") as fh:
            json.dump(data, fh)
        os.replace(tmp, path)
    except OSError as e:
        print(f"  [PREVIEW] 写元信息失败 {file_id}: {e}")


def _preview_lock_for(file_id: str):
    """每个文件一把锁：并发点开同一文件时只跑一次 soffice / PyMuPDF。"""
    with _APP._PREVIEW_LOCK_GUARD:
        if len(_APP._preview_page_locks) > 500:      # 这只是"别重复干活"的短锁，不是业务数据
            _APP._preview_page_locks.clear()
        lock = _APP._preview_page_locks.get(file_id)
        if lock is None:
            lock = threading.Lock()
            _APP._preview_page_locks[file_id] = lock
        return lock


def _preview_meta_index() -> dict:
    """PREVIEW_DIR 里的 {file_id: 真实页数} 快照（目录 mtime 变了才重建）。

    列表一次要给 N 个文件算页数，逐文件 glob 是 O(N × 缓存文件数)；这里整目录扫一次
    并缓存，预热/删除会改目录 mtime ⇒ 自动失效。
    """
    try:
        stamp = os.stat(_APP.PREVIEW_DIR).st_mtime_ns
    except OSError:
        return {}
    cached = _APP._preview_meta_index_cache
    if cached and cached.get("dir") == _APP.PREVIEW_DIR and cached.get("stamp") == stamp:
        return cached.get("map") or {}
    index = {}
    try:
        names = os.listdir(_APP.PREVIEW_DIR)
    except OSError:
        return {}
    for name in names:
        if not name.endswith(".json"):
            continue
        # 2026-12：Markdown 按引擎隔离的 meta（<stem>_md<engine>.json）不进通用页数索引
        if re.search(r"_md(?:wkhtmltopdf|browser|pandoc)\.json$", name):
            continue
        # 文件名是 <safe_id>_<mtime>.json；safe_id 本身可能带下划线，从右边切
        safe_id = name.rsplit("_", 1)[0]
        if not safe_id:
            continue
        try:
            with open(os.path.join(_APP.PREVIEW_DIR, name), "r", encoding="utf-8") as fh:
                pages = int((json.load(fh) or {}).get("pages") or 0)
        except Exception:  # noqa: BLE001  坏 meta 当没有
            continue
        if pages > 0:
            index[safe_id] = max(index.get(safe_id, 0), pages)
    _APP._preview_meta_index_cache = {"dir": _APP.PREVIEW_DIR, "stamp": stamp, "map": index}
    return index


def _preview_pages_hint(file_id: str, name_or_path: str, page_count_hint: int = 0) -> int:
    """列表里能直接给前端的页数（**不触发生成**）。

    优先级：图片恒 1 页 → 预热写下的 meta.pages（真实渲染页数，Office 转成 PDF 后
    可能比 files.page_count 多，样例 docx page_count=2 实际 3 页）→ files.page_count。
    """
    if not _APP._has_preview_for(name_or_path):
        return 0
    ext = os.path.splitext(str(name_or_path or ""))[1].lower()
    if ext in _APP._PREVIEW_IMAGE_EXTS:
        return 1
    try:
        safe_id = re.sub(r"[^0-9A-Za-z_-]", "", str(file_id))[:64]
        if safe_id:
            pages = int(_APP._preview_meta_index().get(safe_id) or 0)
            if pages > 0:
                return pages
    except Exception:  # noqa: BLE001  读不到 meta 就退回 page_count
        pass
    hint = int(page_count_hint or 0)
    return hint if hint > 0 else 0


def _md_engine_meta(file_id: str, mtime_token: str, engine: str = "") -> dict:
    """Markdown 引擎维度 meta（engine 仅认 wkhtmltopdf/browser/pandoc，其余走基础 meta）。"""
    eng = engine if engine in _APP.MD_PREVIEW_ENGINES else ""
    return _APP._read_preview_meta(file_id, mtime_token, eng)


def _md_engine_analyzed(file_id: str, mtime_token: str, engine: str = "") -> bool:
    """该引擎是否已有页数分析结果（meta 里写了 page_count）。"""
    meta = _APP._md_engine_meta(file_id, mtime_token, engine)
    try:
        return int(meta.get("page_count") or 0) > 0
    except (TypeError, ValueError):
        return False


def _md_engine_preview_ready(file_id: str, mtime_token: str, engine: str = "") -> bool:
    """该引擎至少有一张可看的渲染图（第 1 页任一档位/格式）。"""
    eng = engine if engine in _APP.MD_PREVIEW_ENGINES else ""
    return bool(_APP._preview_any_cached(file_id, mtime_token, 1, eng))


def _md_engine_preview_pages(file_id: str, mtime_token: str, engine: str = "") -> int:
    meta = _APP._md_engine_meta(file_id, mtime_token, engine)
    try:
        return int(meta.get("page_count") or meta.get("pages") or 0)
    except (TypeError, ValueError):
        return 0


def _latest_md_engine(file_id: str, mtime_token: str) -> str:
    """该文件最近一次分析/渲染用的 Markdown 引擎（无则 ""）——「我的文件」拼预览用。"""
    stem = _APP._preview_stem(file_id, mtime_token)
    pat = re.compile(r"^" + re.escape(stem) + r"_md(wkhtmltopdf|browser|pandoc)\.json$")
    best = ("", -1.0)
    try:
        for name in os.listdir(_APP.PREVIEW_DIR):
            m = pat.match(name)
            if not m:
                continue
            try:
                ts = os.path.getmtime(os.path.join(_APP.PREVIEW_DIR, name))
            except OSError:
                continue
            if ts > best[1]:
                best = (m.group(1), ts)
    except OSError:
        return ""
    return best[0]


def _flatten_to_rgb(im):
    """任意模式（RGBA/LA/P/CMYK…）压成白底 RGB —— JPEG 存不了透明通道。"""
    from PIL import Image, ImageOps            # 函数内导入：PIL 缺失不影响后端启动
    im = ImageOps.exif_transpose(im)
    if im.mode in ("RGBA", "LA") or (im.mode == "P" and "transparency" in im.info):
        rgba = im.convert("RGBA")
        bg = Image.new("RGB", rgba.size, (255, 255, 255))
        bg.paste(rgba, mask=rgba.split()[-1])
        return bg
    return im.convert("RGB")


def _encode_preview_image(im, fmt: str = _PREVIEW_FMT_JPEG) -> bytes:
    """PIL 图 → 目标格式 bytes。WebP 编码失败要抛（上层按真实格式改扩展名），不静默串格式。"""
    buf = io.BytesIO()
    if fmt == _PREVIEW_FMT_WEBP:
        im.save(buf, "WEBP", quality=_APP._PREVIEW_WEBP_QUALITY, method=4)
        return buf.getvalue()
    im.save(buf, "JPEG", quality=_APP._PREVIEW_JPEG_QUALITY, optimize=True)
    return buf.getvalue()


def _render_image_preview(src_path: str, max_px: int = PREVIEW_MAX_PX,
                          fmt: str = _PREVIEW_FMT_JPEG) -> bytes:
    """图片 → 长边 ≤ max_px 的 JPEG/WebP bytes。只缩不放（小图保持原样，避免糊）。"""
    from PIL import Image
    with Image.open(src_path) as im:
        im = _APP._flatten_to_rgb(im)
        im.thumbnail((int(max_px), int(max_px)), Image.LANCZOS)
        return _APP._encode_preview_image(im, fmt)


def _render_pdf_page_bytes(pdf_path: str, page_index: int,
                           max_px: int = PREVIEW_MAX_PX,
                           fmt: str = _PREVIEW_FMT_JPEG) -> bytes:
    """PDF 第 page_index 页（0 基）→ 长边 ≤ max_px 的 JPEG/WebP bytes。

    能力降级：PyMuPDF → pdftoppm → 抛 RuntimeError（上层回落 415）。
    JPEG 走 PyMuPDF 直出（`jpg_quality`）省一次编解码；WebP 必须过 PIL。
    """
    page_index = max(0, int(page_index or 0))
    max_px = max(64, int(max_px or PREVIEW_MAX_PX))
    try:
        import fitz                            # PyMuPDF（可选依赖）
    except ImportError:
        fitz = None
    if fitz is not None:
        with fitz.open(pdf_path) as doc:
            if doc.page_count <= 0:
                raise RuntimeError("PDF 没有页面")
            page = doc.load_page(min(page_index, doc.page_count - 1))
            w = float(page.rect.width) or 1.0
            h = float(page.rect.height) or 1.0
            zoom = min(max_px / w, max_px / h, 4.0)
            pix = page.get_pixmap(matrix=fitz.Matrix(zoom, zoom), alpha=False)
            if fmt != _PREVIEW_FMT_WEBP:
                return pix.tobytes("jpeg", jpg_quality=_APP._PREVIEW_JPEG_QUALITY)
            from PIL import Image                # WebP：先拿无损像素再编码
            im = Image.open(io.BytesIO(pix.tobytes("png")))
            im = _APP._flatten_to_rgb(im)
            im.thumbnail((max_px, max_px), Image.LANCZOS)
            return _APP._encode_preview_image(im, fmt)
    exe = shutil.which("pdftoppm")
    if not exe:
        raise RuntimeError("服务端没有 PDF 光栅化能力（缺 PyMuPDF 与 pdftoppm）")
    tmpdir = tempfile.mkdtemp(prefix="hn_prev_")
    try:
        n = page_index + 1
        subprocess.run(
            [exe, "-f", str(n), "-l", str(n), "-scale-to", str(max_px),
             "-jpeg", "-singlefile", pdf_path, os.path.join(tmpdir, "page")],
            timeout=60, check=False, capture_output=True)
        hits = sorted(glob.glob(os.path.join(tmpdir, "page*.jpg")))
        if not hits:
            raise RuntimeError("pdftoppm 没有输出页面")
        return _APP._render_image_preview(hits[0], max_px, fmt)   # 再统一压到 max_px 以内
    finally:
        shutil.rmtree(tmpdir, ignore_errors=True)


def _pdf_page_total(pdf_path: str) -> int:
    """PDF 总页数（读不出来就当 1 页 —— 预览是锦上添花，不能让翻页把接口拖红）。"""
    try:
        import fitz
    except ImportError:
        return 1
    try:
        with fitz.open(pdf_path) as doc:
            return max(1, int(doc.page_count))
    except Exception:  # noqa: BLE001
        return 1


def _render_pdf_preview(src_path: str) -> bytes:
    """PDF 第 1 页 → 1024 以内 JPEG bytes（兼容旧调用）。"""
    return _APP._render_pdf_page_bytes(src_path, 0)


def _soffice_bin() -> str:
    """LibreOffice 可执行文件的路径（懒探测一次；没有就返回空串，绝不抛）。

    ⚠ systemd 单元里 `Environment=PATH=/home/printer-backend/venv/bin` 是**唯一**的 PATH
    （加固时故意清掉了系统路径），`shutil.which("soffice")` 在 gunicorn 里恒返回 None ——
    2026-11-13 线上实测就踩了这个：apt 装的 /usr/bin/soffice 明明在，预览却报
    「服务端没有 Office 渲染能力（缺 LibreOffice）」。所以 which 之后必须再查固定路径。
    """
    if _APP._soffice_path is None:
        hit = ""
        for name in ("soffice", "libreoffice"):
            try:
                found = shutil.which(name)
            except Exception:  # noqa: BLE001
                found = None
            if found:
                hit = found
                break
        if not hit:
            # 常见安装位置（apt / snap / 官方 tar 包）
            for cand in ("/usr/bin/soffice", "/usr/bin/libreoffice",
                         "/usr/lib/libreoffice/program/soffice",
                         "/opt/libreoffice/program/soffice",
                         "/snap/bin/libreoffice"):
                try:
                    if os.path.isfile(cand) and os.access(cand, os.X_OK):
                        hit = cand
                        break
                except OSError:
                    continue
        _APP._soffice_path = hit
    return _APP._soffice_path


def _preview_fail_hit(key) -> bool:
    """这个 (file_id, mtime) 10 分钟内是不是已经失败过（别让用户每点一次都重转一遍）。"""
    item = _APP._preview_fail_cache.get(key)
    if not item:
        return False
    if item[0] <= time.time():
        _APP._preview_fail_cache.pop(key, None)
        return False
    return True


def _preview_fail_note(key, reason) -> None:
    # 只留最近 500 条：这是"别重复重试"的短路缓存，不是业务数据
    if len(_APP._preview_fail_cache) > 500:
        _APP._preview_fail_cache.clear()
    _APP._preview_fail_cache[key] = (time.time() + _APP._PREVIEW_FAIL_TTL, str(reason)[:200])


def _soffice_to_pdf(exe: str, src_path: str, outdir: str, filter_spec: str) -> str:
    """跑一次 soffice 转换，成功返回输出 PDF 路径，失败返回空串（绝不抛）。"""
    profile = os.path.join(outdir, "profile")
    os.makedirs(profile, exist_ok=True)
    # 每次调用一个独立 profile：共享 profile 被上一个进程锁住时 soffice 会直接退出
    # （表现成"没有输出文件"的假失败）；HOME 指到可写 tmpdir，避免 root 的 HOME 不可写。
    env = dict(os.environ)
    env["HOME"] = outdir
    # ⚠ /usr/bin/soffice 是个 shell 包装脚本，内部要 dirname/basename/sed/grep/uname 才能算出
    # oosplash 的位置；systemd 单元里 PATH 只有 venv/bin ⇒ 它们全都找不到，soffice 以 127 退出
    # （2026-11-13 线上实测：报「LibreOffice 没有输出 PDF」），所以这里必须补齐系统路径。
    path_parts = [p for p in (os.path.dirname(exe) or "",) + tuple(
        os.environ.get("PATH", "").split(os.pathsep)) if p]
    for extra in ("/usr/local/bin", "/usr/bin", "/bin", "/usr/sbin", "/sbin"):
        if extra not in path_parts:
            path_parts.append(extra)
    env["PATH"] = os.pathsep.join(path_parts)
    if not _APP._PREVIEW_RENDER_LOCK.acquire(timeout=_APP._PREVIEW_OFFICE_TIMEOUT):
        raise RuntimeError("Office 转换排队超时（有别的文件正在转）")
    try:
        subprocess.run(
            [exe, "--headless", "--norestore", "--invisible", "--nologo",
             "--nodefault", "--nolockcheck", "--nofirststartwizard",
             "-env:UserInstallation=file://" + profile,
             "--convert-to", filter_spec, "--outdir", outdir, src_path],
            timeout=_APP._PREVIEW_OFFICE_TIMEOUT, check=False,
            capture_output=True, env=env)
    finally:
        _APP._PREVIEW_RENDER_LOCK.release()
    pdfs = sorted(glob.glob(os.path.join(outdir, "*.pdf")))
    return pdfs[0] if pdfs else ""


def _ensure_office_pdf(src_path: str, cache_path: str) -> str:
    """Office → PDF（结果落 cache_path 并复用）。失败抛 RuntimeError（上层回落 415）。

    多页预览必须复用同一份中间 PDF：soffice 一次转换 2~5 秒，每翻一页重跑一次
    等于把 2GB 内存的机器按在地上摩擦。
    """
    if cache_path and os.path.isfile(cache_path) and os.path.getsize(cache_path) > 0:
        return cache_path
    exe = _APP._soffice_bin()
    if not exe:
        raise RuntimeError("服务端没有 Office 渲染能力（缺 LibreOffice）")
    ext = os.path.splitext(src_path)[1].lower()
    # 表格先试"整表一页"，老 LibreOffice 不认这个过滤器选项 ⇒ 再退回普通导出
    filters = ["pdf"]
    if ext in (".xls", ".xlsx", ".et"):
        filters = [_APP._CALC_ONE_PAGE_FILTER, "pdf"]
    tmpdir = tempfile.mkdtemp(prefix="hn_office_")
    try:
        pdf_path = ""
        for i, spec in enumerate(filters):
            outdir = os.path.join(tmpdir, "out%d" % i)
            os.makedirs(outdir, exist_ok=True)
            pdf_path = _APP._soffice_to_pdf(exe, src_path, outdir, spec)
            if pdf_path:
                break
        if not pdf_path:
            raise RuntimeError("LibreOffice 没有输出 PDF（文件损坏或格式不支持）")
        if not cache_path:
            raise RuntimeError("缺少中间 PDF 缓存路径")
        os.makedirs(os.path.dirname(cache_path) or _APP.PREVIEW_DIR, exist_ok=True)
        try:
            shutil.copyfile(pdf_path, cache_path)
        except OSError as e:
            raise RuntimeError("无法缓存 Office 转换结果: %s" % e)
        return cache_path
    finally:
        shutil.rmtree(tmpdir, ignore_errors=True)


def _render_office_preview(src_path: str) -> bytes:
    """Office 文档第 1 页 → 1024 以内 JPEG bytes（兼容旧调用；多页走 _render_preview_page）。"""
    if not _APP._soffice_bin():
        raise RuntimeError("服务端没有 Office 渲染能力（缺 LibreOffice）")
    tmpdir = tempfile.mkdtemp(prefix="hn_office_prev_")
    try:
        pdf_path = _APP._ensure_office_pdf(src_path, os.path.join(tmpdir, "cache.pdf"))
        return _APP._render_pdf_page_bytes(pdf_path, 0)
    finally:
        shutil.rmtree(tmpdir, ignore_errors=True)


def _preview_pdf_for(src_path: str, ext: str, file_id: str, mtime_token: str) -> str:
    """把可预览文件变成一份（可缓存的）PDF：PDF 原样用，Office 走 soffice 并缓存结果。"""
    if ext == ".pdf":
        return src_path
    return _APP._ensure_office_pdf(src_path, _APP._preview_pdf_path(file_id, mtime_token))


def _render_preview_page(src_path: str, display_name: str, file_id: str,
                         mtime_token: str, page_index: int,
                         max_px: int = PREVIEW_MAX_PX,
                         fmt: str = _PREVIEW_FMT_JPEG) -> bytes:
    """任意可预览文件第 page_index 页（0 基）→ 目标尺寸/格式的 bytes。"""
    ext = os.path.splitext(display_name or src_path)[1].lower()
    if ext in _APP._PREVIEW_IMAGE_EXTS:
        if page_index > 0:
            raise RuntimeError("图片只有一页")
        return _APP._render_image_preview(src_path, max_px, fmt)
    pdf_path = _APP._preview_pdf_for(src_path, ext, file_id, mtime_token)
    return _APP._render_pdf_page_bytes(pdf_path, page_index, max_px, fmt)


def _preview_total_pages(src_path: str, display_name: str, file_id: str,
                         mtime_token: str) -> int:
    """总页数：图片 1 页；PDF/Office 取光栅化源（Office 会顺带把中间 PDF 缓存下来）。"""
    ext = os.path.splitext(display_name or src_path)[1].lower()
    if ext in _APP._PREVIEW_IMAGE_EXTS:
        return 1
    return _APP._pdf_page_total(_APP._preview_pdf_for(src_path, ext, file_id, mtime_token))


def _prewarm_previews(file_id: str) -> bool:
    """生成前 PREVIEW_MAX_PAGES 页 + 页数元信息（同一文件只跑一次）。

    2026-11-13 用户要求：「暂存的云端文件同时需要暂存一份略缩图，略缩图也服从
    云端的自动删除处理」。上传成功后后台线程调这里；用户点开详情就是秒开。
    失败只打日志（`[PREVIEW]`），绝不把上传/列表搞红。
    """
    conn = _APP.get_db()
    try:
        row = conn.execute(
            "SELECT id, original_name, path FROM files WHERE id = ?", (file_id,)
        ).fetchone()
    finally:
        conn.close()
    if row is None or not row["path"]:
        return False
    src_path = _APP._resolve_files_path(row["path"])
    if not src_path or not os.path.isfile(src_path):
        return False
    display = row["original_name"] or src_path
    if not _APP._has_preview_for(display):
        return False
    try:
        mtime_token = str(int(os.path.getmtime(src_path)))
    except OSError:
        mtime_token = "0"
    if _APP._read_preview_meta(file_id, mtime_token).get("pages"):
        return True                      # 已预热过（同 mtime）
    lock = _APP._preview_lock_for(file_id)
    if not lock.acquire(blocking=False):
        # 别的线程正在生成：等它（最多 30 秒），别重复跑 soffice
        if not lock.acquire(timeout=30):
            return False
        lock.release()
        return bool(_APP._read_preview_meta(file_id, mtime_token).get("pages"))
    try:
        if _APP._read_preview_meta(file_id, mtime_token).get("pages"):
            return True
        total = _APP._preview_total_pages(src_path, display, file_id, mtime_token)
        limit = max(1, min(total, _APP.PREVIEW_MAX_PAGES))
        os.makedirs(_APP.PREVIEW_DIR, exist_ok=True)
        rendered = 0
        for i in range(limit):
            ok_page = True
            for size_tok in _APP._PREVIEW_WARM_SIZES:
                for fmt_tok in _APP._PREVIEW_WARM_FMTS:
                    cache_path = _APP._preview_cache_path(file_id, mtime_token, i + 1,
                                                     size_tok, fmt_tok)
                    if os.path.isfile(cache_path):
                        continue
                    try:
                        data = _APP._render_preview_page(src_path, display, file_id,
                                                    mtime_token, i,
                                                    _PREVIEW_SIZES[size_tok], fmt_tok)
                    except Exception as e:  # noqa: BLE001  单页失败不影响其它页
                        print(f"  [PREVIEW] 预热第 {i + 1} 页（{size_tok}/{fmt_tok}）失败"
                              f" file_id={file_id}: {e}")
                        ok_page = False
                        break
                    try:
                        with open(cache_path, "wb") as fh:
                            fh.write(data)
                    except OSError as e:
                        print(f"  [PREVIEW] 写缓存失败 {cache_path}: {e}")
                        ok_page = False
                        break
                if not ok_page:
                    break
            if not ok_page:
                break
            rendered += 1
        _APP._write_preview_meta(file_id, mtime_token, total, rendered)
        print(f"  [PREVIEW] 已预热 {_APP._redact_filename(display)} 共 {total} 页"
              f"（已生成 {rendered} 页，档位 {'/'.join(_APP._PREVIEW_WARM_SIZES)}）")
        return True
    finally:
        lock.release()


def _spawn_preview_prewarm(file_id: str, display_name: str) -> None:
    """上传成功后起一个后台线程预热预览（不阻塞上传响应）。"""
    if not _APP._has_preview_for(display_name or ""):
        return

    def _run():
        try:
            _APP._prewarm_previews(file_id)
        except Exception as e:          # noqa: BLE001  后台线程绝不能把异常漏进主流程
            print(f"  [PREVIEW] 预热异常 file_id={file_id}: {e}")

    try:
        threading.Thread(target=_run, name="preview-prewarm", daemon=True).start()
    except Exception as e:              # noqa: BLE001
        print(f"  [PREVIEW] 无法启动预热线程 file_id={file_id}: {e}")


def _drop_previews(file_id: str) -> None:
    """删掉某个文件的全部预览缓存（文件被删除/过期清理时调用）。失败只打日志。"""
    try:
        safe_id = re.sub(r"[^0-9A-Za-z_-]", "", str(file_id))[:64]
        if not safe_id or not os.path.isdir(_APP.PREVIEW_DIR):
            return
        # 2026-11-13：缓存里不止 .jpg 了（多页 JPEG / Office 中间 PDF / 页数元信息）
        for p in glob.glob(os.path.join(_APP.PREVIEW_DIR, f"{safe_id}_*")):
            try:
                os.remove(p)
            except OSError:
                pass
    except Exception as e:  # noqa: BLE001  清理失败不影响主流程
        print(f"  [PREVIEW] 清理预览缓存失败 {file_id}: {e}")


def _preview_request_context(file_id, openid, allow_any=False, actor="user", engine=""):
    """预览类端点的公共前置：鉴权后的属主判定、物理文件、类型。

    返回 dict（`row/src_path/display/mtime_token`）；不满足时返回 Flask 响应元组
    （404/403/415），调用方直接 `return` 出去。
    ⚠ 成功分支**绝不能**返回 tuple：调用方用 `isinstance(ctx, tuple)` 判断"这是错误响应"，
      两边都是 tuple 时视图会把 ctx 当响应元组交给 Flask ⇒ 500
      `TypeError: The view function did not return a valid response tuple.`
      （2026-11-13 线上真踩：所有预览请求一律 500）

    `allow_any=True` 只给**管理端**入口（`/api/admin/file_preview/*`）用：那边已经过
    `@require_printer_scope("admin")`（printer token 的 admin scope），调用方根本不是
    openid 用户，属主判定对"看账"没有意义 —— 能拿 admin scope 就等于能看结算账。
    用户端入口一律 `allow_any=False`（属主或管理员本人），别为了省事把它当默认值。
    `actor` 只影响审计日志里的调用方身份（user / printer），不影响任何判定。
    """
    conn = _APP.get_db()
    try:
        row = conn.execute(
            "SELECT id, original_name, path, openid FROM files WHERE id = ?", (file_id,)
        ).fetchone()
    finally:
        conn.close()
    if row is None:
        _APP._audit_file_access("preview", "not_found", file_id=file_id, openid=openid, actor=actor)
        return jsonify({"success": False, "message": "文件不存在或已清理"}), 404
    if not allow_any:
        owner = str(row["openid"] or "")
        if owner != openid and not _APP.is_admin(openid):
            _APP._audit_file_access("preview", "denied", file_id=file_id, openid=openid, actor=actor)
            return jsonify({"success": False, "message": "无权查看该文件"}), 403
    src_path = _APP._resolve_files_path(row["path"])
    if not src_path or not os.path.isfile(src_path):
        _APP._audit_file_access("preview", "not_found", file_id=file_id, openid=openid, actor=actor)
        return jsonify({"success": False, "message": "文件不存在或已清理"}), 404
    display = row["original_name"] or src_path
    try:
        mtime_token = str(int(os.path.getmtime(src_path)))
    except OSError:
        mtime_token = "0"
    # 2026-11-19：服务端自己不会渲的类型（txt/csv/md …），只要本地工具上传过首页缩略图
    # 就照样算「有预览」—— 否则 415 闸门会挡在缓存检查之前，上传的图永远打不开。
    # 2026-11-21：客户端现在传 z 档（1024）且可能是 z+jpeg（沿用旧文件名，不在 tier 索引里），
    # 所以再兜一层「这一页到底有没有现成文件」，避免有图却被 415 挡掉。
    eng = _APP._preview_engine(engine) if _APP._is_md_ext(display) else ""
    if _APP._is_md_ext(display):
        # Markdown 服务端不渲染：只有本地工具按引擎回传过预览图才算有预览
        _ready = bool(_APP._preview_any_cached(file_id, mtime_token, 1, eng))
    else:
        _ready = (_APP._has_preview_for(display) or _APP._preview_tier_exists(file_id)
                  or bool(_APP._preview_any_cached(file_id, mtime_token, 1)))
    if not _ready:
        _APP._audit_file_access("preview", "ok", file_id=file_id, openid=openid, actor=actor,
                           ext=os.path.splitext(display)[1].lower().lstrip("."))
        return jsonify({"success": False, "message": "该类型没有预览图"}), 415
    ctx = {"row": row, "src_path": src_path, "display": display,
           "mtime_token": mtime_token}
    ctx["engine"] = eng
    return ctx


def _send_preview_file(path: str, page_no: int, pages: int):
    """发图 + 页码/总页数响应头（多页 swiper 用得到）。mimetype 跟着扩展名走。"""
    mime = _APP._PREVIEW_MIME["webp"] if os.path.splitext(path)[1].lower() == ".webp" \
        else _APP._PREVIEW_MIME["jpeg"]
    resp = send_file(path, mimetype=mime, max_age=86400, conditional=True)
    resp.headers["X-Preview-Page"] = str(int(page_no))
    resp.headers["X-Preview-Pages"] = str(int(pages))
    return resp


def _preview_page_response(file_id, ctx, openid="", actor="user", engine=""):
    """预览主逻辑：命中缓存直接回图；否则渲染一页、写缓存（渲染失败一律 415）。

    两个入口共用这同一份：`/api/file_preview/<id>`（用户端）与
    `/api/admin/file_preview/<id>`（管理端，收支清算页）。缓存文件名、页数元信息、
    失败缓存、审计都在这里 —— 分叉成两份的那天，两边行为必然开始漂移。
    `ctx` 必须来自 `_preview_request_context()`（已鉴权 + 已判类型）。

    2026-11-19 起支持 `?size=t|p|z` 与 `?fmt=jpeg|webp`（见本节顶部）；不带参数 = 1024/JPEG，
    与改造前逐字节一致，所以老客户端不必跟着发版。
    """
    src_path = ctx["src_path"]
    display = ctx["display"]
    mtime_token = ctx["mtime_token"]
    page_no = request.args.get("page", 1, type=int) or 1
    page_no = max(1, min(999, int(page_no)))
    size_tok = _APP._preview_size_token(request.args.get("size"))
    fmt_tok = _APP._preview_fmt_token(request.args.get("fmt"))
    max_px = _PREVIEW_SIZES[size_tok]
    eng = _APP._preview_engine(engine) if _APP._is_md_ext(display) else ""
    meta = _APP._read_preview_meta(file_id, mtime_token, eng)
    cache_path = _APP._preview_cache_path(file_id, mtime_token, page_no, size_tok, fmt_tok, eng)
    if os.path.isfile(cache_path):
        _APP._audit_file_access("preview", "ok", file_id=file_id, openid=openid, actor=actor)
        return _APP._send_preview_file(cache_path, page_no, int(meta.get("pages") or page_no))
    ext = os.path.splitext(display)[1].lower()
    # 缓存未命中：同页只要有任何一份现成的图（客户端从「实际打印 PDF」渲的，或历史服务端
    # 渲的），就复用/下采样 —— 绝不为了换档位重渲 Office：LibreOffice 的字体/分页跟本地
    # Word 打出来的不一致，放大看时差异最刺眼（2026-11-21 用户现场反馈）。
    reused = _APP._preview_reuse_page(file_id, mtime_token, page_no, size_tok, fmt_tok, eng)
    if reused:
        _APP._audit_file_access("preview", "ok", file_id=file_id, openid=openid, actor=actor,
                           ext=os.path.splitext(reused)[1].lower().lstrip("."))
        return _APP._send_preview_file(reused, page_no, int(meta.get("pages") or page_no))
    if _APP._is_md_ext(display):
        # Markdown 只能由本地打印工具出图；服务端没有可渲染它的引擎，绝不去调 soffice
        _APP._audit_file_access("preview", "ok", file_id=file_id, openid=openid, actor=actor,
                           ext=ext.lstrip("."))
        return jsonify({"success": False, "message": "Markdown 预览图尚未生成"}), 415
    fail_key = (str(file_id), mtime_token, int(page_no))
    if _APP._preview_fail_hit(fail_key):
        # 刚失败过（典型：损坏的 docx / 服务器内存吃紧）：这次不再重试，直接回落图标。
        _APP._audit_file_access("preview", "ok", file_id=file_id, openid=openid, actor=actor,
                           ext=ext.lstrip("."))
        return jsonify({"success": False, "message": "该文件暂时没有预览图"}), 415
    try:
        data = _APP._render_preview_page(src_path, display, file_id, mtime_token,
                                    page_no - 1, max_px, fmt_tok)
    except Exception as e:  # noqa: BLE001  预览失败绝不 500
        if fmt_tok == _PREVIEW_FMT_WEBP:
            # WebP 编码失败（编解码器缺失/OOM）不该让整页没有预览：就地回落 JPEG 再试一次。
            print(f"  [PREVIEW] WebP 编码失败，回落 JPEG file_id={file_id} page={page_no}: {e}")
            fmt_tok = _PREVIEW_FMT_JPEG
            try:
                data = _APP._render_preview_page(src_path, display, file_id, mtime_token,
                                            page_no - 1, max_px, fmt_tok)
            except Exception as e2:  # noqa: BLE001
                print(f"  [PREVIEW] 生成失败 file_id={file_id} page={page_no} ext={ext}: {e2}")
                _APP._preview_fail_note(fail_key, e2)
                data = None
        else:
            print(f"  [PREVIEW] 生成失败 file_id={file_id} page={page_no} ext={ext}: {e}")
            _APP._preview_fail_note(fail_key, e)
            data = None
    if not data:
        _APP._audit_file_access("preview", "ok", file_id=file_id, openid=openid, actor=actor,
                           ext=ext.lstrip("."))
        return jsonify({"success": False, "message": "该文件暂时没有预览图"}), 415
    # 真实格式可能与请求的不同（WebP 回落），缓存扩展名与 mimetype 都要跟着它走
    actual_fmt = _APP._sniff_image_fmt(data) or fmt_tok
    if actual_fmt != fmt_tok:
        cache_path = _APP._preview_cache_path(file_id, mtime_token, page_no, size_tok, actual_fmt, eng)
    try:
        os.makedirs(_APP.PREVIEW_DIR, exist_ok=True)
        with open(cache_path, "wb") as fh:
            fh.write(data)
    except OSError as e:
        # 缓存写不进去也照样回图（磁盘满/权限问题时不让预览彻底不可用）
        print(f"  [PREVIEW] 写缓存失败 {cache_path}: {e}")
    pages = int(meta.get("pages") or 0)
    if not pages:
        try:
            pages = _APP._preview_total_pages(src_path, display, file_id, mtime_token)
        except Exception:  # noqa: BLE001
            pages = page_no
        _APP._write_preview_meta(file_id, mtime_token, pages, 1, eng)
    _APP._audit_file_access("preview", "ok", file_id=file_id, openid=openid, actor=actor)
    resp = send_file(io.BytesIO(data),
                     mimetype=_APP._PREVIEW_MIME.get(actual_fmt, _APP._PREVIEW_MIME["jpeg"]),
                     max_age=86400)
    resp.headers["X-Preview-Page"] = str(int(page_no))
    resp.headers["X-Preview-Pages"] = str(int(pages))
    return resp


def _local_thumb_order_dir(order_number: str, create: bool = False) -> str:
    """订单号 → 存储目录。订单号只留安全字符（与 order_thumbs._SAFE_ORDER_RE 同思路）。"""
    safe = _APP._LOCAL_THUMB_SAFE_RE.sub("_", str(order_number or ""))[:64]
    # 拒绝 . / .. / 首尾点 / 含 ..，并校验真实路径必须严格位于 LOCAL_THUMB_DIR 之下
    if not safe or safe.startswith(".") or safe.endswith(".") or ".." in safe:
        return ""
    root = os.path.realpath(_APP.LOCAL_THUMB_DIR)
    d = os.path.join(_APP.LOCAL_THUMB_DIR, safe)
    real_d = os.path.realpath(d)
    try:
        if real_d == root or os.path.commonpath([root, real_d]) != root:
            return ""
    except ValueError:
        return ""
    if create:
        os.makedirs(d, exist_ok=True)
    return d


def _local_thumb_name_key(name: str) -> str:
    """文件名 → 稳定短键。同名不同单互不影响（目录已经按订单号分了）。"""
    return hashlib.md5(str(name or "").strip().lower().encode("utf-8")).hexdigest()[:16]


def _local_thumb_path(order_number: str, name: str, page_no: int, fmt: str,
                      create: bool = False) -> str:
    d = _APP._local_thumb_order_dir(order_number, create=create)
    if not d:
        return ""
    key = _APP._local_thumb_name_key(name)
    if not key:
        return ""
    ext = "webp" if fmt == _PREVIEW_FMT_WEBP else "jpg"
    return os.path.join(d, f"{key}_p{int(page_no)}.{ext}")


def _local_thumb_find(order_number: str, name: str, page_no: int) -> str:
    """这一页已经存下来的图（格式不定，优先 WebP）。返回空串 = 没有。"""
    for fmt in (_PREVIEW_FMT_WEBP, _PREVIEW_FMT_JPEG):
        p = _APP._local_thumb_path(order_number, name, page_no, fmt)
        if p and os.path.isfile(p):
            return p
    return ""


def _local_thumb_pages(order_number: str, name: str) -> int:
    """已上传到第几页（取最大页号）。0 = 一页都没有。"""
    d = _APP._local_thumb_order_dir(order_number)
    key = _APP._local_thumb_name_key(name)
    if not d or not key or not os.path.isdir(d):
        return 0
    best = 0
    try:
        for fn in os.listdir(d):
            if not fn.startswith(key + "_p"):
                continue
            m = re.match(r"^[0-9a-f]{16}_p(\d{1,3})\.(?:webp|jpg)$", fn)
            if m:
                best = max(best, int(m.group(1)))
    except OSError:
        return 0
    return best


def _prune_local_thumbs(force: bool = False) -> int:
    """按全局文件保留期清理本地单云端缩略图目录 + 总量封顶（与上传文件/预览缓存保持一致策略）。

    - retention_config 设为 > 0（days/hours）：删除 mtime 早于保留期的订单缩略图目录；
    - retention_config 设为 0 天 0 小时（永不过期）：不按时间删，仅保留 _LOCAL_THUMB_MAX_ORDERS 安全封顶；
    - force=True（由 cleanup_expired_files 定时任务或修改保留期后触发）跳过 1 小时节流立即生效。
    """
    now = time.time()
    with _APP._local_thumb_prune_lock:
        if not force and now - _APP._local_thumb_prune_ts < 3600:
            return 0
        _APP._local_thumb_prune_ts = now
    removed = 0
    try:
        if not os.path.isdir(_APP.LOCAL_THUMB_DIR):
            return 0
        cfg = _APP.load_retention_config() or {}
        keep_days = int(cfg.get("days", 0) or 0)
        keep_hours = int(cfg.get("hours", 0) or 0)
        ttl_secs = keep_days * 86400 + keep_hours * 3600
        dirs = []
        for fn in os.listdir(_APP.LOCAL_THUMB_DIR):
            p = os.path.join(_APP.LOCAL_THUMB_DIR, fn)
            if not os.path.isdir(p):
                continue
            try:
                mt = os.path.getmtime(p)
                # 顺手清理空目录
                if not os.listdir(p):
                    os.rmdir(p)
                    removed += 1
                    continue
            except OSError:
                continue
            dirs.append((mt, p))
        dirs.sort()                              # 最旧的排前面
        if ttl_secs > 0:
            cutoff = now - ttl_secs
            drop = [p for mt, p in dirs if mt < cutoff]
            keep = [p for mt, p in dirs if mt >= cutoff]
        else:
            drop = []
            keep = [p for _mt, p in dirs]
        overflow = max(0, len(keep) - _APP._LOCAL_THUMB_MAX_ORDERS)
        drop += keep[:overflow]
        for p in drop:
            try:
                shutil.rmtree(p, ignore_errors=True)
                removed += 1
            except OSError:
                pass
        if removed:
            print(f"  [LOCAL-THUMB] 清理了 {removed} 个过期/超限订单缩略图目录"
                  + (f"（保留期 {keep_days}天{keep_hours}小时）" if ttl_secs > 0 else "（永不过期·总量封顶）"))
    except Exception as e:  # noqa: BLE001  清理失败不影响回传
        print(f"  [LOCAL-THUMB] 清理失败: {e}")
    return removed


def _sniff_upload_family(head: bytes):
    """按文件头判断真实家族（只认本系统关心的几种）；认不出返回 None。

    S2-03：客户端的 Content-Type 与文件名都不可信，**只看内容**。这里只做"是不是它声称的
    那一类"的判定，不做格式完整性解析（上传面的目标是拦住改名伪装，不是校验文件可用性）。"""
    if b"%PDF-" in head[:1024]:
        # PDF 规范允许头部前有少量垃圾字节 ⇒ 在前 1 KB 内找，别把正常 PDF 判成伪装
        return "pdf"
    if head.startswith(b"\xff\xd8\xff"):
        return "jpeg"
    if head.startswith(b"\x89PNG\r\n\x1a\n"):
        return "png"
    if head[:6] in (b"GIF87a", b"GIF89a"):
        return "gif"
    if head.startswith(b"BM"):
        return "bmp"
    if head[:4] == b"RIFF" and head[8:12] == b"WEBP":
        return "webp"
    if head[:4] in (b"II*\x00", b"MM\x00*"):
        return "tiff"
    if head[:4] in (b"PK\x03\x04", b"PK\x05\x06", b"PK\x07\x08"):
        return "zip"
    if head.startswith(b"\xd0\xcf\x11\xe0\xa1\xb1\x1a\xe1"):
        return "ole"
    if head.lstrip()[:5].lower() == b"{\\rtf":
        return "rtf"
    return None


def _check_upload_type(ext_lower, head, client_mime):
    """S2-03：上传类型的三方一致性检查（白名单 / MIME / 魔数）。

    返回 (ok: bool, message: str)。**不碰磁盘**，调用方决定拒绝时机。
      · 扩展名不在白名单 → 直接拒（这是永久防线，新格式默认进不来）；
      · 客户端 MIME 是明确的危险类型（text/html、svg、js）→ 拒（与 denylist 同一条链）；
      · 客户端 MIME 是**具体类型**且与扩展名家族冲突（如 .pdf 却报 image/jpeg）→ 拒；
        octet-stream / 空 MIME 一律放行 —— 微信 wx.uploadFile 就是这么发的，误杀会打断业务；
      · 二进制类型的**魔数**必须落在该扩展名允许的家族里（挡住"改名伪装"）；
      · 文本类（txt/csv/md）无魔数，只拒"前 8 KB 出现 NUL"的伪文本。
    """
    if ext_lower not in _APP.UPLOAD_EXT_WHITELIST:
        return False, (f"本服务不支持 .{ext_lower} 文件；支持 PDF/Word/Excel/PPT/TXT/CSV/"
                       "Markdown/图片，请转换后重试")
    if client_mime in _APP._DANGEROUS_MIMES:
        return False, "本服务不支持 HTML/SVG/JS 文件；请另存为 PDF/DOCX 后重试"
    ext_families = _APP._UPLOAD_EXT_FAMILIES.get(ext_lower)
    if client_mime:
        mime_family = _APP._MIME_FAMILIES.get(client_mime)
        # 系统 mimetypes 把 .rtf 报到 application/msword（Word 家族）；扩展名本身已声明
        # 是 rtf，不算"类型与扩展名冲突"，交给下面的魔数硬判（必须真是 {\rtf 头）。
        if ext_lower == "rtf" and client_mime == "application/msword":
            mime_family = "rtf"
        if mime_family and ext_families and mime_family not in ext_families:
            return False, "文件类型与扩展名不一致，已拒绝——请用原始文件或另存为 PDF 后重试"
    if ext_families is None:
        # 文本类
        if _APP._looks_like_binary(head):
            return False, "文件内容与扩展名不一致（疑似二进制文件），已拒绝"
        return True, ""
    actual = _APP._sniff_upload_family(head)
    if actual is None:
        return False, ("无法识别的文件内容（或扩展名与实际格式不一致），已拒绝——"
                       "请用原始文件或另存为 PDF 后重试")
    if actual not in ext_families:
        return False, ("文件内容与扩展名不一致（可能是改名后的其他格式），已拒绝——"
                       "请用原始文件或另存为 PDF 后重试")
    return True, ""


def _looks_like_binary(head: bytes) -> bool:
    """文本类上传的粗判：前 8 KB 出现 NUL 即视为二进制（改名冒充 .txt/.csv/.md）。"""
    return b"\x00" in head


def _ole_has_macro_streams(raw: bytes) -> bool:
    """OLE2 复合文档（.doc/.xls/.ppt/.wps/.et）是否含 VBA 宏存储。

    最小 CFB 目录解析：读 header → FAT → 目录扇区链 → 目录项名字。
    解析失败时退化为对 UTF-16LE 已知流名的字节扫描（宁可误拒，不放行宏文档）。
    """
    import struct

    def _scan_markers(buf: bytes) -> bool:
        low = buf.lower()
        for nm in ("_vba_project_cur", "vbaproject.bin", "vbadata.xml", "macros"):
            try:
                if nm.encode("utf-16le") in low or nm.encode("utf-16be") in low \
                        or nm.encode("ascii") in low:
                    # `macros` 普通文本里可能出现，只认 UTF-16LE 目录项形态
                    if nm == "macros":
                        if nm.encode("utf-16le") in low:
                            return True
                    else:
                        return True
            except Exception:
                pass
        return False

    try:
        if len(raw) < 512 or raw[:8] != b"\xd0\xcf\x11\xe0\xa1\xb1\x1a\xe1":
            return _scan_markers(raw)
        sector_shift = struct.unpack_from("<H", raw, 30)[0]
        if sector_shift < 7 or sector_shift > 16:
            return _scan_markers(raw)
        sector_size = 1 << sector_shift
        num_fat = struct.unpack_from("<I", raw, 44)[0]
        first_dir = struct.unpack_from("<I", raw, 48)[0]
        difat = list(struct.unpack_from("<109I", raw, 76))
        if num_fat > 109:
            # DIFAT 链（>109 个 FAT 扇区）走字节扫描兜底即可（macro 工程通常没这么大）
            return _scan_markers(raw)
        fat: list[int] = []
        for sid in difat[:num_fat]:
            if sid >= 0xFFFFFFFE:
                continue
            off = (sid + 1) * sector_size
            if off + sector_size > len(raw):
                continue
            fat.extend(struct.unpack_from(
                "<%dI" % (sector_size // 4), raw, off))
        if not fat:
            return _scan_markers(raw)
        # 跟目录扇区链
        seen = set()
        dir_bytes = bytearray()
        sid = first_dir
        while sid < 0xFFFFFFFE and sid < len(fat) and sid not in seen:
            seen.add(sid)
            off = (sid + 1) * sector_size
            if off + sector_size > len(raw):
                break
            dir_bytes.extend(raw[off:off + sector_size])
            sid = fat[sid]
            if len(seen) > 4096:
                break
        if not dir_bytes:
            return _scan_markers(raw)
        entry_size = 128
        found = False
        for pos in range(0, len(dir_bytes), entry_size):
            ent = dir_bytes[pos:pos + entry_size]
            if len(ent) < 66:
                break
            nm_len = struct.unpack_from("<H", ent, 64)[0]
            obj_type = ent[66]
            if obj_type not in (1, 2, 5) or nm_len < 2 or nm_len > 64:
                continue
            try:
                name = ent[:nm_len - 2].decode("utf-16le", "ignore").strip("\x00").lower()
            except Exception:
                continue
            if name in _APP._MACRO_STREAM_NAMES:
                found = True
                break
        return found or _scan_markers(raw)
    except Exception:
        return _scan_markers(raw)


def _upload_macro_block_reason(file_path: str, ext_lower: str) -> str:
    """上传落盘后检测含宏 Office 文件；返回拒绝原因（空串 = 放行）。

    2026-12 审计 M-2：`.docm/.xlsm` 本来不在白名单，但把含 vbaProject.bin 的宏文档
    改名成 `.docx/.xlsx` 就能通过魔数检查；`.doc/.xls` 原生支持 OLE 宏且魔数合法。
    服务端必须在落盘后、入库前拦截（提示用户另存为无宏格式/PDF）。
    """
    if ext_lower in ("docx", "xlsx", "pptx"):
        import zipfile
        try:
            with zipfile.ZipFile(file_path) as zf:
                names = [n.replace("\\", "/").lower() for n in zf.namelist()]
                for n in names:
                    base = n.rsplit("/", 1)[-1]
                    if base in ("vbaproject.bin", "vbadata.xml") or \
                            "/vba/" in n or n.startswith("vba/"):
                        return "文档包含 VBA 宏，已拒绝——请另存为无宏格式或导出 PDF 后重试"
                try:
                    ct = zf.read("[Content_Types].xml").lower()[:65536]
                    if b"macroenabled" in ct or b"ms-office.vba" in ct:
                        return "文档包含 VBA 宏，已拒绝——请另存为无宏格式或导出 PDF 后重试"
                except Exception:
                    pass
                # 嵌入的 OLE 工作对象（word/embeddings/*.bin 等）也可能带宏
                for info in zf.infolist():
                    nm = info.filename.replace("\\", "/").lower()
                    if "/embeddings/" in nm and info.file_size <= 20 * 1024 * 1024:
                        try:
                            blob = zf.read(info.filename)
                        except Exception:
                            continue
                        if _APP._ole_has_macro_streams(blob):
                            return ("文档内嵌对象包含宏，已拒绝——请另存为无宏格式或导出 PDF 后重试")
        except zipfile.BadZipFile:
            # 不是合法 zip：无法含 vbaProject.bin，交给后续转换/预览报错即可（不扩大拦截面）
            return ""
        except OSError:
            return ""
        return ""
    if ext_lower in ("doc", "xls", "ppt", "wps", "et"):
        try:
            with open(file_path, "rb") as fh:
                raw = fh.read(50 * 1024 * 1024)
        except OSError:
            return ""
        if _APP._ole_has_macro_streams(raw):
            return "文档包含 VBA 宏，已拒绝——请另存为无宏格式或导出 PDF 后重试"
    return ""


def _upload_file_core(uploader_openid, publisher_client=""):
    """上传核心（移动端 /api/upload 与 /api/publisher/upload 共用这一份）。

    uploader_openid  → files.openid（publisher 恒为 'local'）
    publisher_client → 本机设备提交的云端订单文件（非空 = 独立配额 + 记录 files.publisher_client）
    其余校验（扩展名白名单/魔数/Markdown 扫描/磁盘余量/页数缓存/缩略图预热）一字未改。
    """
    # 磁盘剩余空间守卫（防存储型 DDoS）：低于阈值直接拒绝，避免磁盘被写满
    min_free_bytes = _APP._SECURITY["disk_min_free_mb"] * 1024 * 1024
    if min_free_bytes > 0:
        try:
            free_bytes = shutil.disk_usage(_APP.UPLOAD_DIR).free
            if free_bytes < min_free_bytes:
                return jsonify({
                    "success": False,
                    "message": "服务器存储空间不足，请稍后再试",
                    "free_mb": round(free_bytes / (1024 * 1024), 1),
                }), 503
        except OSError:
            pass  # 磁盘信息不可用时放行，交由配额兜底

    if "file" not in request.files:
        return jsonify({"success": False, "message": "未找到上传文件"}), 400

    f = request.files["file"]
    if f.filename == "":
        return jsonify({"success": False, "message": "文件名为空"}), 400

    file_id = uuid.uuid4().hex
    # S1-03（D-6）：-1 = 打印完成立即删除；0 = 遵从服务器当前设置。
    # 正数仍兼容旧客户端，并夹到 1..168。
    _retention_hours = _APP._clamp_retention_hours(request.form.get("retention_hours"))
    ext = os.path.splitext(f.filename)[1]  # 保留原始大小写
    ext_lower = ext.lower().lstrip(".")
    # P2-9：扩展名白名单正则校验（1-8 位字母数字），非法 → 400（原实现会把非法扩展名
    # 直接拼进路径导致 500 或目录穿越风险）
    if not re.match(r"^[a-zA-Z0-9]{1,8}$", ext_lower):
        return jsonify({"success": False, "message": "文件扩展名无效"}), 400
    # S0-05（D-2 已拍板：永久拒绝，不做开关）：危险类型 denylist。
    # 顾客上传 .html/.svg/.js 会在店铺机的转换/浏览器管线里执行脚本或读本机文件 ⇒
    # 可读 file:///…/print_config.json 并把全站 printer token 外发（DS-01 的完整链路）。
    # 放在落盘之前拒绝，不写临时文件；对存量客户端立即生效（客户端侧入口由 S0-09 删除）。
    if ext_lower in _APP.DANGEROUS_UPLOAD_EXTS:
        print(f"  [UPLOAD] 拒绝危险类型上传: {_APP._redact_filename(f.filename)!r} ext={ext_lower}")
        return jsonify({
            "success": False,
            "message": "本服务不支持 HTML/SVG/JS 文件；请另存为 PDF/DOCX 后重试",
        }), 400
    # 2026-10-25：真实文件名（客户端自报）优先于 multipart 里的临时名。
    # `f.filename` 在小程序上传时是 `tmp_<hex>.<ext>`（微信临时路径 basename）；
    # 客户端在 4.5.36+ / 小程序同版起把顾客选的文件名放在表单字段 `file_name`。
    # 校验不通过（路径、异扩展名、控制字符）一律退回 f.filename —— 可选字段不应让上传失败。
    display_name = _APP.clean_original_name(request.form.get("file_name"), ext_lower) or f.filename
    # S2-03：白名单 + MIME 冲突（落盘之前就能判的两项；魔数要读内容，放在保存之后）。
    # 白名单先行 ⇒ 压缩包/未知类型连临时文件都不写。
    if ext_lower not in _APP.UPLOAD_EXT_WHITELIST:
        print(f"  [UPLOAD] 拒绝白名单外类型: {_APP._redact_filename(f.filename)!r} ext={ext_lower}")
        return jsonify({
            "success": False,
            "message": (f"本服务不支持 .{ext_lower} 文件；支持 PDF/Word/Excel/PPT/TXT/CSV/"
                        "Markdown/图片，请转换后重试"),
        }), 400
    _client_mime = (f.mimetype or "").lower().strip()
    if _client_mime in _APP._DANGEROUS_MIMES:
        print(f"  [UPLOAD] 拒绝危险 MIME: {_APP._redact_filename(f.filename)!r} mime={_client_mime}")
        return jsonify({
            "success": False,
            "message": "本服务不支持 HTML/SVG/JS 文件；请另存为 PDF/DOCX 后重试",
        }), 400
    saved_name = f"{file_id}{ext}"

    # 1. 先保存到 uploads/ 根目录作为临时文件
    temp_path = os.path.join(_APP.UPLOAD_DIR, saved_name)
    f.save(temp_path)
    file_size = os.path.getsize(temp_path)

    # S2-03：魔数一致性（只剩这一项要读内容）。不通过 ⇒ 删临时文件 + 400，
    # 绝不把"改名伪装"的文件留在 uploads 里（与下面的 Markdown 扫描同一收尾口径）。
    try:
        with open(temp_path, "rb") as _sig_fh:
            _head = _sig_fh.read(8192)
    except OSError:
        _head = b""
    _sig_ok, _sig_msg = _APP._check_upload_type(ext_lower, _head, _client_mime)
    if not _sig_ok:
        try:
            os.remove(temp_path)
        except OSError:
            pass
        print(f"  [UPLOAD] 拒绝类型不一致上传: {_APP._redact_filename(f.filename)!r} ext={ext_lower} "
              f"mime={_client_mime!r} 原因={_sig_msg}")
        return jsonify({"success": False, "message": _sig_msg}), 400

    # 2026-12 审计 M-2：含 VBA 宏的 Office 文件（含改名成 .docx/.xlsx 的宏文档）
    # 一律拒绝 —— 本地转换链路（尤其管理员上传放行的 COM）绝不能打开宏工程。
    _macro_reason = _APP._upload_macro_block_reason(temp_path, ext_lower)
    if _macro_reason:
        try:
            os.remove(temp_path)
        except OSError:
            pass
        print(f"  [UPLOAD] 拒绝含宏文档: {_APP._redact_filename(f.filename)!r} ext={ext_lower}")
        return jsonify({"success": False, "message": _macro_reason}), 400

    # S0-05：Markdown 会被渲染成 HTML 交给 wkhtmltopdf —— 扫危险语法（≤1 MB）。
    # 客户端 converter 有同一份扫描（S0-09），这里是**服务端持久防线**：旧客户端仍在跑时
    # 依然拦得住。命中即删临时文件并拒绝，不给"另存为"以外的替代路径。
    if ext_lower == "md":
        try:
            with open(temp_path, "rb") as _md_fh:
                _md_text = _md_fh.read(1024 * 1024).decode("utf-8", errors="ignore")
        except OSError:
            _md_text = ""
        _hit = _APP._scan_unsafe_markdown(_md_text)
        if _hit:
            try:
                os.remove(temp_path)
            except OSError:
                pass
            print(f"  [UPLOAD] 拒绝含危险语法的 Markdown: {_APP._redact_filename(f.filename)!r} 命中={_hit}")
            return jsonify({
                "success": False,
                "message": "文档包含不安全内容，已拒绝——请另存为 PDF/DOCX 后重试",
            }), 400

    # 防滥用：每用户累计配额检查（含本次文件；超限拒绝并清理临时文件，防存储型 DDoS）。
    # 注：S2-05 起每个上传都落**自己的一份副本**（不再共享物理文件），所以"配额合计"
    # 就是"实际磁盘占用"，口径一致。
    quota_bytes = _APP._SECURITY["publisher_quota_mb" if publisher_client else "user_quota_mb"] * 1024 * 1024
    if quota_bytes > 0:
        conn = _APP.get_db()
        if publisher_client:
            used = conn.execute(
                "SELECT COALESCE(SUM(size), 0) AS used FROM files"
                " WHERE publisher_client = ? AND path != ''",
                (publisher_client,),
            ).fetchone()["used"] or 0
        else:
            used = conn.execute(
                "SELECT COALESCE(SUM(size), 0) AS used FROM files WHERE openid = ? AND path != ''",
                (uploader_openid,),
            ).fetchone()["used"] or 0
        conn.close()
        if used + file_size > quota_bytes:
            try:
                os.remove(temp_path)
            except OSError:
                pass
            return jsonify({
                "success": False,
                "message": "存储配额已满，请删除旧文件后再上传",
                "code": "QUOTA_EXCEEDED",
                "quota_mb": _APP._SECURITY["publisher_quota_mb" if publisher_client else "user_quota_mb"],
                "used_mb": round(used / (1024 * 1024), 1),
            }), 413

    # 2. 计算 MD5（S2-05 起**只**用于「已验证页数」缓存命中，不再共享物理文件）
    file_md5 = _APP.get_file_md5(temp_path)
    md5_index = _APP.load_md5_index()
    existing_entry = _APP._md5_entry_get(md5_index, file_md5)
    cached_page_count = _APP._cached_verified_page_count(file_md5, uploader_openid, md5_index)
    cached_page_verified = cached_page_count > 0

    # 索引条目指向的物理文件已丢失（属主删过/过期清理过）→ 只作废**这个条目**；
    # 页数缓存另有 files 表兜底（见 _cached_verified_page_count），不会因为删了一个副本
    # 就把"这版文档有几页"这个事实忘掉。
    if existing_entry:
        _stale_rel = existing_entry.get("path", "") or ""
        _stale_abs = os.path.join(_APP.UPLOAD_DIR, _stale_rel) if _stale_rel else ""
        if not _stale_abs or not os.path.exists(_stale_abs):
            md5_index.pop(file_md5, None)
            _APP.save_md5_index(md5_index)
            existing_entry = None
            print(f"  [MD5] 索引记录失效（文件丢失），改为保存新副本: {_stale_rel}")

    # 3. 确定扩展名子目录，把**本次上传**的文件移进去。
    #    S2-05（DS-14）：每个上传都保存**自己的副本**，不再把新行指向别人的物理文件 ——
    #    旧行为让多个 files 行共享同一路径，「任一行到期即删盘」会让另一方文件悬空
    #    （下载 404、订单卡死），且 `reused:true` 变成"跨用户内容存在性"预言机。
    subdir = _APP.get_ext_dir(ext_lower)
    target_dir = os.path.join(_APP.UPLOAD_DIR, subdir)
    os.makedirs(target_dir, exist_ok=True)
    final_path = os.path.join(target_dir, saved_name)
    if os.path.exists(final_path):
        saved_name = f"{file_id}_{uuid.uuid4().hex[:6]}{ext}"
        final_path = os.path.join(target_dir, saved_name)
    shutil.move(temp_path, final_path)
    file_path = final_path

    # 4. 更新 MD5 索引（页数缓存；path 指向本行自己的副本）
    rel_path = os.path.relpath(file_path, _APP.UPLOAD_DIR)
    _APP._md5_entry_set(md5_index, file_md5, path=rel_path, original_name=display_name,
                   page_count=cached_page_count, page_count_verified=cached_page_verified,
                   openid=uploader_openid)
    _APP.save_md5_index(md5_index)
    print(f"  [MD5] 已保存副本: {file_md5[:8]}... → {rel_path}"
          f"{', 页数缓存=' + str(cached_page_count) if cached_page_verified else ''}")

    # 5. 计算/复用文件页数
    if cached_page_verified and cached_page_count > 0:
        # 同 MD5 文件已由本地工具验证 → 直接复用页数，跳过分析
        page_count = cached_page_count
        print(f"  [PAGE] 复用已验证页数: {_APP._redact_filename(display_name)} → {page_count} 页 (from MD5 cache)")
    else:
        page_count = _APP.get_file_page_count(file_path, ext_lower)

    # 6. 写入 files 表（含 page_count 缓存、md5、openid 归属，P2-10）
    conn = _APP.get_db()
    conn.execute(
        """
        INSERT INTO files (id, original_name, saved_name, path, size, created_at, page_count, page_count_verified, md5, openid, retention_hours, publisher_client)
        VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)
        """,
        (file_id, display_name, saved_name, file_path, file_size,
         datetime.now().strftime("%Y-%m-%d %H:%M:%S"), page_count,
         int(cached_page_verified), file_md5, uploader_openid, _retention_hours,
         publisher_client or ""),
    )
    conn.commit()
    conn.close()

    # 2026-11-13（用户要求）：上传即把缩略图/首页预览预生成并暂存下来（跟着文件
    # 保留期一起删）。后台线程做，不拖慢上传响应。
    _APP._spawn_preview_prewarm(file_id, display_name)

    # 对需要本地工具分析的文档格式，请求直连的打印客户端下载并分析页数
    # 但若同 MD5 已有验证页数，跳过分析
    # prefer：前端当前选中的接单设备（用户选了哪台就哪台分析；离线则退回订单目标/任一在线接单设备）
    if page_count == 0 and ext_lower == "md" and not cached_page_verified:
        # Markdown：没有服务端渲染器，任何上传者都由本地打印工具分析（可带初始引擎）
        prefer_client = (request.form.get("target_client_id", "") or "").strip()[:64]
        _APP.request_page_analysis(
            file_id, display_name, prefer_client=prefer_client,
            md_engine=_APP.normalize_md_engine(request.form.get("md_engine")))
    if page_count == 0 and ext_lower in ("doc", "docx", "wps", "rtf", "xls", "xlsx", "et",
                                         "ppt", "pptx") and not cached_page_verified:
        if _APP._file_uploader_is_admin(file_id):
            # 管理员/本机发布端上传：继续由本地 COM 分析（与打印引擎同源）
            prefer_client = (request.form.get("target_client_id", "") or "").strip()[:64]
            _APP.request_page_analysis(file_id, display_name, prefer_client=prefer_client)
        else:
            # 2026-12 用户决议：普通用户 Office 页数分析迁回服务端 Linux LibreOffice，
            # 普通用户未下单文档不再下载到店主 Windows 主机。
            _APP._spawn_server_page_count(file_id)

    print(f"文件上传: {_APP._redact_filename(display_name)} -> {_APP._rel_display(file_path)} "
          f"(id={file_id}, pages={page_count}, md5={file_md5[:8]}...)")

    # S2-05（DS-14）：响应**不再**带 `reused` 字段，也不再有「文件已存在」文案 ——
    # 否则任何人上传一份候选内容就能问出"这份内容是否已经在系统里"（跨用户存在性预言机）。
    # 客户端（小程序/APP）本来就不读这个字段，只有 `message` 被展示。
    return jsonify(
        {
            "success": True,
            "message": "文件上传成功",
            "file_id": file_id,
            "original_name": display_name,
            "size": file_size,
            "page_count": page_count,
            # publisher 客户端用它对表（移动端忽略新字段）
            "server_ts": int(datetime.now().timestamp()),
        }
    )


_EXPORT_NAMES = (
    "PREVIEW_MAX_PX",
    "_PREVIEW_DEFAULT_SIZE",
    "_PREVIEW_FMT_JPEG",
    "_PREVIEW_FMT_WEBP",
    "_PREVIEW_SIZES",
    "_audit_ext",
    "_audit_file_access",
    "_cached_verified_page_count",
    "_check_upload_type",
    "_clamp_retention_hours",
    "_drop_previews",
    "_encode_preview_image",
    "_ensure_office_pdf",
    "_flatten_to_rgb",
    "_has_preview_for",
    "_latest_md_engine",
    "_local_thumb_find",
    "_local_thumb_name_key",
    "_local_thumb_order_dir",
    "_local_thumb_pages",
    "_local_thumb_path",
    "_looks_like_binary",
    "_md5_entry_get",
    "_md5_entry_has_verified_count",
    "_md5_entry_set",
    "_md_engine_analyzed",
    "_md_engine_meta",
    "_md_engine_preview_pages",
    "_md_engine_preview_ready",
    "_ole_has_macro_streams",
    "_path_reference_index",
    "_path_shared_by_others",
    "_pdf_page_total",
    "_preview_any_cached",
    "_preview_cache_path",
    "_preview_fail_hit",
    "_preview_fail_note",
    "_preview_fmt_token",
    "_preview_id_index",
    "_preview_lock_for",
    "_preview_meta_index",
    "_preview_meta_path",
    "_preview_page_response",
    "_preview_pages_hint",
    "_preview_pdf_for",
    "_preview_pdf_path",
    "_preview_request_context",
    "_preview_reuse_page",
    "_preview_scale_file",
    "_preview_size_token",
    "_preview_stem",
    "_preview_tier_exists",
    "_preview_tier_file",
    "_preview_tier_files",
    "_preview_total_pages",
    "_preview_webp_ready",
    "_prewarm_previews",
    "_prune_local_thumbs",
    "_purge_file_after_print",
    "_read_preview_meta",
    "_redact_filename",
    "_render_image_preview",
    "_render_office_preview",
    "_render_pdf_page_bytes",
    "_render_pdf_preview",
    "_render_preview_page",
    "_resolve_files_path",
    "_send_preview_file",
    "_sniff_image_fmt",
    "_sniff_upload_family",
    "_soffice_bin",
    "_soffice_to_pdf",
    "_spawn_preview_prewarm",
    "_upload_file_core",
    "_upload_macro_block_reason",
    "_write_preview_meta",
    "build_md5_index",
    "clean_original_name",
    "cleanup_expired_files",
    "get_ext_dir",
    "get_file_md5",
    "get_retention_limits",
    "load_md5_index",
    "load_retention_config",
    "looks_like_temp_upload_name",
    "save_md5_index",
    "save_retention_config",
)
