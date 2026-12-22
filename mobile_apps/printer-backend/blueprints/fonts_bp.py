# -*- coding: utf-8 -*-
"""云端字体库路由（2026-12-22 B1 自 app.py 迁出，纯搬运）。

原 app.py「云端字体库」段（独立 fonts.db / 11 条路由 / 全部 _fonts_* 辅助函数）。
URL、methods、endpoint、响应结构、鉴权语义与原实现一致。

依赖注入约定（register_fonts_blueprint）：
  * 会被测试 monkeypatch 的 app 模块属性（get_active_clients、printer_clients、
    printer_clients_lock、socketio）通过 _APP.<name> 动态读取，保持测试替身生效；
  * 其余跨模块依赖在注册时由 app.py 显式传入并写入本模块全局。
"""
from __future__ import annotations

import hashlib
import json
import os
import re
import sqlite3
import threading
from collections import OrderedDict
from datetime import datetime, timedelta

from flask import jsonify, request, send_file

_APP = None  # app.py 模块对象（register 时注入）


# ==================== 云端字体库 ====================
# P0：设备缺字体检测 → 上报 wants → 云端下发 catalog/file → 设备回传 holds → 上传补充。
#
# 三条取舍（改之前先看）：
#   ① 独立 fonts.db 与 files/：字体是只增不删的静态资产，混进 orders.db 会把订单库的
#      备份/迁移/过期清理全牵连进来；目录可用 HN_FONTS_DIR 覆盖（验收脚本在 import 前指走）。
#   ② 初始化挂 init_db() 末尾（gunicorn post_worker_init 会调），模块顶层不做建目录/连库的
#      重活 —— 否则 import 阶段目录不可写就把整个后端拖挂；字体库坏了只该影响字体库。
#   ③ 设备端点失败一律 HTTP 200 + success=False（本仓库既有口径）。唯一例外是 /file 的
#      403/404：客户端要靠它区分「没权限」与「云端没这个字体」。
_BACKEND_ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
FONTS_DIR = os.environ.get("HN_FONTS_DIR") or os.path.join(
    _BACKEND_ROOT, "fonts")
FONTS_DB = os.path.join(FONTS_DIR, "fonts.db")
FONTS_FILES_DIR = os.path.join(FONTS_DIR, "files")
FONTS_MANIFEST = os.path.join(FONTS_DIR, "manifest.json")
FONTS_MAX_FILE_BYTES = 32 * 1024 * 1024       # 单字体上限 32MB
FONTS_MAX_TOTAL_BYTES = 1024 * 1024 * 1024    # 全库上限 1GB（P0 不做淘汰，先卡住磁盘）
FONTS_DAILY_UPLOAD_LIMIT = 50                 # 单设备每日**新增**上传（重传 dedup 不计数）
FONTS_DAILY_DOWNLOAD_LIMIT = 200
FONTS_MAX_WANTS_PER_REPORT = 200
FONTS_MAX_HOLDS_PER_REPORT = 500
FONTS_MAX_ALIASES = 8
FONTS_ALLOWED_EXTS = (".ttf", ".otf", ".ttc", ".otc")
FONTS_SFNT_MAGICS = (b"\x00\x01\x00\x00", b"OTTO", b"ttcf")
# key 由客户端归一；服务端**只校验形态、绝不改写** —— 一改，设备本地「待补清单」与
# 云端 font_wants 就对不上，同一个字体会被反复报成两个 key。
_FONTS_KEY_RE = re.compile(r"^[a-z0-9_.\-\u4e00-\u9fff]{1,64}$")
_FONTS_ALIAS_RE = re.compile(r"^[a-z0-9_.\-\u4e00-\u9fff]{1,64}$")
_FONTS_SHA_RE = re.compile(r"^[0-9a-f]{64}$")
_FONTS_ID_RE = re.compile(r"^[A-Za-z0-9_.\-]{1,80}$")
_FONTS_LOCK = threading.Lock()
_FONTS_INIT_DONE = False

_FONTS_SCHEMA = (
    """
    CREATE TABLE IF NOT EXISTS fonts (
        id               TEXT PRIMARY KEY,
        sha256           TEXT NOT NULL UNIQUE,
        size             INTEGER NOT NULL,
        ext              TEXT NOT NULL,
        family           TEXT,
        full_name        TEXT,
        ps_name          TEXT,
        aliases          TEXT NOT NULL,
        status           TEXT NOT NULL DEFAULT 'ok',
        glyphs           INTEGER DEFAULT 0,
        variable         INTEGER DEFAULT 0,
        license          TEXT DEFAULT 'unknown',
        source_kind      TEXT NOT NULL,
        source_client_id TEXT,
        created_at       TEXT NOT NULL,
        download_count   INTEGER DEFAULT 0
    )
    """,
    """
    CREATE TABLE IF NOT EXISTS font_wants (
        key           TEXT PRIMARY KEY,
        raw           TEXT NOT NULL,
        raws          TEXT NOT NULL,
        status        TEXT NOT NULL,
        font_id       TEXT,
        note          TEXT,
        first_seen    TEXT NOT NULL,
        last_seen     TEXT NOT NULL,
        request_count INTEGER DEFAULT 0,
        device_count  INTEGER DEFAULT 0
    )
    """,
    """
    CREATE TABLE IF NOT EXISTS font_want_devices (
        key        TEXT,
        client_id  TEXT,
        first_seen TEXT,
        last_seen  TEXT,
        hits       INTEGER DEFAULT 0,
        PRIMARY KEY (key, client_id)
    )
    """,
    """
    CREATE TABLE IF NOT EXISTS font_holds (
        font_id     TEXT,
        client_id   TEXT,
        declared_at TEXT,
        PRIMARY KEY (font_id, client_id)
    )
    """,
    """
    CREATE TABLE IF NOT EXISTS font_downloads (
        id        INTEGER PRIMARY KEY AUTOINCREMENT,
        font_id   TEXT NOT NULL,
        client_id TEXT,
        at        TEXT NOT NULL,
        ok        INTEGER DEFAULT 1
    )
    """,
    # 索引对应真实热点：wants 列表按 (status, last_seen) 倒序、每日配额按 (client_id, 时间) 计数。
    "CREATE INDEX IF NOT EXISTS idx_fonts_status ON fonts(status)",
    "CREATE INDEX IF NOT EXISTS idx_font_wants_status ON font_wants(status, last_seen)",
    "CREATE INDEX IF NOT EXISTS idx_font_wants_font ON font_wants(font_id)",
    "CREATE INDEX IF NOT EXISTS idx_font_want_devices_client ON font_want_devices(client_id)",
    "CREATE INDEX IF NOT EXISTS idx_font_holds_client ON font_holds(client_id)",
    "CREATE INDEX IF NOT EXISTS idx_font_downloads_client_at ON font_downloads(client_id, at)",
)


def _fonts_log_warn(message: str) -> None:
    """写 server logger；极端导入顺序下 logger 未定义就退回 print（日志失败不影响主流程）。"""
    try:
        _APP._server_log.warning(message)
    except Exception:  # noqa: BLE001
        print("  " + message)


def _fonts_make_dir(path: str) -> None:
    """建目录并尽量收到 0700。Windows 没有 POSIX 权限位 ⇒ chmod 抛 OSError 直接忽略。"""
    os.makedirs(path, exist_ok=True)
    try:
        os.chmod(path, 0o700)
    except OSError:
        pass


def _fonts_conn():
    """独立的字体库连接（不依赖 Flask app context，后台线程也能用）。"""
    conn = sqlite3.connect(FONTS_DB, timeout=30)
    conn.row_factory = sqlite3.Row
    conn.execute("PRAGMA busy_timeout = 30000")
    return conn


def _fonts_now() -> str:
    """库内统一时间格式（与 orders 各表一致的本地时间字符串，便于肉眼对账）。"""
    return datetime.now().strftime("%Y-%m-%d %H:%M:%S")


def _fonts_today_start() -> str:
    """当日 0 点字符串，用于每日配额计数（字符串比较即时间比较）。"""
    return datetime.now().strftime("%Y-%m-%d") + " 00:00:00"


def _fonts_err(message: str):
    """设备端点的业务失败面：HTTP 200 + success=False（客户端只看 JSON，不看状态码）。"""
    return jsonify({"success": False, "message": message})


def init_fonts_db():
    """建字体库目录/表；fonts 为空时从 manifest.json 灌种子。幂等、可并发调用。

    为什么不放模块顶层：只有 init_db()（gunicorn post_worker_init / 直跑）才会调它，
    import 阶段零写盘；失败只记一行日志并返回 False，端点首次访问时再试一次
    （_fonts_ensure_ready），绝不会因为字体目录不可写让订单服务起不来。
    """
    global _FONTS_INIT_DONE
    with _FONTS_LOCK:
        if _FONTS_INIT_DONE:
            return True
        try:
            _fonts_make_dir(FONTS_DIR)
            _fonts_make_dir(FONTS_FILES_DIR)
            conn = _fonts_conn()
            try:
                try:
                    conn.execute("PRAGMA journal_mode = WAL")
                except sqlite3.OperationalError as e:
                    # 只读盘/NFS 上 WAL 会失败，退化成默认 journal 不阻断功能
                    _fonts_log_warn(f"[FONTS] 开启 WAL 失败（继续用默认模式）: {e}")
                for stmt in _FONTS_SCHEMA:
                    conn.execute(stmt)
                conn.commit()
                seeded = _fonts_seed_from_manifest(conn)
            finally:
                conn.close()
            _FONTS_INIT_DONE = True
            if seeded:
                print(f"  [FONTS] 已从 manifest 灌入 {seeded} 个种子字体")
            return True
        except Exception as e:  # noqa: BLE001 —— 字体库失败不能拖挂订单服务
            _fonts_log_warn(f"[FONTS] 初始化失败（不影响订单主流程）: {type(e).__name__}: {e}")
            return False


def _fonts_ensure_ready() -> bool:
    """端点自愈：进程内第一次访问时也保证库存在（gunicorn 之外被直接 import 的场景）。"""
    if _FONTS_INIT_DONE and os.path.exists(FONTS_DB):
        return True
    return init_fonts_db()


def _fonts_text(value, max_len: int = 200):
    """任意值 → 去空白字符串；空/None 返回 None（长度截断防脏数据撑爆目录接口）。"""
    if value is None:
        return None
    text = str(value).strip()
    return text[:max_len] if text else None


def _fonts_int(value) -> int:
    try:
        return int(value)
    except (TypeError, ValueError):
        return 0


def _fonts_bool(value):
    """表单/JSON 布尔：兼容 1/"true"/"yes"/"on"；认不出来返回 None（调用方走默认值）。"""
    if value is None or value == "":
        return None
    if isinstance(value, bool):
        return value
    if isinstance(value, (int, float)):
        return bool(value)
    text = str(value).strip().lower()
    if text in ("1", "true", "yes", "on"):
        return True
    if text in ("0", "false", "no", "off"):
        return False
    return None


def _fonts_alias_list(raw):
    """aliases 列（JSON 文本）或 list → list[str]；坏数据当空列表，绝不让接口 500。"""
    if isinstance(raw, (list, tuple)):
        return [str(x) for x in raw]
    if not isinstance(raw, str) or not raw.strip():
        return []
    try:
        data = json.loads(raw)
    except (ValueError, TypeError):
        return []
    return [str(x) for x in data] if isinstance(data, list) else []


def _fonts_u16(blob, offset: int) -> int:
    if offset < 0 or offset + 2 > len(blob):
        return 0
    return (blob[offset] << 8) | blob[offset + 1]


def _fonts_u32(blob, offset: int) -> int:
    if offset < 0 or offset + 4 > len(blob):
        return 0
    return ((blob[offset] << 24) | (blob[offset + 1] << 16)
            | (blob[offset + 2] << 8) | blob[offset + 3])


def _fonts_parse_sfnt(blob):
    """手写最小 sfnt（TTF/OTF/TTC）解析：只取 name 表的族名/全名/PS 名。

    为什么不用 fontTools：后端 requirements 没有字体库，本任务也不允许新增第三方依赖；
    上传校验只需要「这文件认得出来 + 能对上 key」，读表目录 + name 表就够。
    结构异常一律返回空 dict（调用方按「名字解析不出来」处理），绝不抛异常。
    """
    info = {"family": None, "full_name": None, "ps_name": None}
    try:
        if not blob or len(blob) < 12:
            return info
        base = 0
        if blob[0:4] == b"ttcf":
            if len(blob) < 16:
                return info
            base = _fonts_u32(blob, 12)           # TTC：取第一个字体的表目录偏移
        if base + 12 > len(blob):
            return info
        num_tables = _fonts_u16(blob, base + 4)
        if num_tables <= 0 or num_tables > 512:
            return info
        tables = {}
        pos = base + 12
        for _ in range(num_tables):
            if pos + 16 > len(blob):
                break
            offset = _fonts_u32(blob, pos + 8)
            if offset and offset < len(blob):
                tables[blob[pos:pos + 4]] = offset
            pos += 16
        if b"name" not in tables:
            return info
        name_off = tables[b"name"]
        count = _fonts_u16(blob, name_off + 2)
        string_off = name_off + _fonts_u16(blob, name_off + 4)
        if count <= 0 or count > 4096:
            return info
        best = {}                                 # nameID -> (score, text)
        rec = name_off + 6
        for _ in range(count):
            if rec + 12 > len(blob):
                break
            platform = _fonts_u16(blob, rec)
            lang = _fonts_u16(blob, rec + 4)
            name_id = _fonts_u16(blob, rec + 6)
            length = _fonts_u16(blob, rec + 8)
            offset = _fonts_u16(blob, rec + 10)
            rec += 12
            if name_id not in (1, 4, 6):
                continue
            start = string_off + offset
            if length <= 0 or start + length > len(blob):
                continue
            raw = blob[start:start + length]
            # platform 1 = Mac Roman（近似 latin-1），其余按 UTF-16BE
            text = (raw.decode("latin-1", "ignore") if platform == 1
                    else raw.decode("utf-16-be", "ignore")).strip()
            if not text:
                continue
            # 优先 Windows 英文（3/*/0x409）→ Windows 任意语言（中文名常在 0x804）
            # → Unicode 平台 → Mac 平台
            score = 4 if platform == 3 and lang == 0x409 else (
                3 if platform == 3 else (2 if platform == 0 else 1))
            if name_id not in best or score >= best[name_id][0]:
                best[name_id] = (score, text[:200])
        info["family"] = best[1][1] if 1 in best else None
        info["full_name"] = best[4][1] if 4 in best else None
        info["ps_name"] = best[6][1] if 6 in best else None
    except Exception:  # noqa: BLE001 —— 畸形字体只当解析不出来
        return {"family": None, "full_name": None, "ps_name": None}
    return info


def _fonts_file_sha256(path: str) -> str:
    """分块算文件 sha256（manifest 没给哈希时才用）。"""
    digest = hashlib.sha256()
    with open(path, "rb") as f:
        for chunk in iter(lambda: f.read(1024 * 1024), b""):
            digest.update(chunk)
    return digest.hexdigest()


def _fonts_row_from_manifest(item):
    """manifest 一条 → fonts 的 INSERT 参数；拿不到可读文件返回 None。

    兼容点（人工清单写法五花八门）：条目可以是纯字符串；文件名取 file/path/name/filename，
    **只取 basename**（写 ../../etc/passwd 也只会被当成 files/ 下的不存在文件跳过）；
    aliases 兼容 list 与 JSON 字符串；size/sha256 缺失就从磁盘算；其余字段给默认。
    """
    if isinstance(item, str):
        item = {"file": item}
    if not isinstance(item, dict):
        return None
    font_id = str(item.get("id") or "").strip()[:80]
    raw_name = ""
    for key in ("file", "path", "name", "filename"):
        if isinstance(item.get(key), str) and item[key].strip():
            raw_name = item[key].strip()
            break
    raw_name = raw_name or font_id
    base = os.path.basename(raw_name.replace("\\", "/"))
    if not base or base in (".", ".."):
        return None
    path = os.path.join(FONTS_FILES_DIR, base)
    if not os.path.isfile(path) and not os.path.splitext(base)[1]:
        # 常见写法：id 不带扩展名 → 在 files/ 里找唯一一个 <id>.<ext>
        try:
            hits = sorted(os.path.join(FONTS_FILES_DIR, name)
                          for name in os.listdir(FONTS_FILES_DIR)
                          if name.startswith(base + ".")
                          and os.path.splitext(name)[1].lower() in FONTS_ALLOWED_EXTS)
        except OSError:
            hits = []
        if hits:
            path = hits[0]
    if not os.path.isfile(path):
        return None
    ext = os.path.splitext(path)[1].lower()
    if ext not in FONTS_ALLOWED_EXTS:
        return None
    size = _fonts_int(item.get("size")) or os.path.getsize(path)
    sha256 = str(item.get("sha256") or "").strip().lower()
    if not _FONTS_SHA_RE.match(sha256):
        sha256 = _fonts_file_sha256(path)
    font_id = font_id or ("f_" + sha256[:16])
    aliases = []
    for value in _fonts_alias_list(item.get("aliases")):
        text = str(value).strip().lower()
        if _FONTS_ALIAS_RE.match(text) and text not in aliases:
            aliases.append(text)
    status = str(item.get("status") or "ok").strip().lower()
    if status not in ("ok", "subset"):
        status = "ok"
    return (
        font_id, sha256, size, ext,
        _fonts_text(item.get("family")), _fonts_text(item.get("full_name")),
        _fonts_text(item.get("ps_name")), json.dumps(aliases[:64], ensure_ascii=False),
        status, _fonts_int(item.get("glyphs")), 1 if _fonts_bool(item.get("variable")) else 0,
        _fonts_text(item.get("license")) or "unknown",
        str(item.get("source_kind") or "seed").strip()[:32] or "seed",
        _fonts_text(item.get("source_client_id")), _fonts_now(),
        _fonts_int(item.get("download_count")),
    )


def _fonts_seed_from_manifest(conn):
    """fonts 为空且有 manifest.json 时灌种子；**不写回** manifest。返回灌入条数。

    单条解析失败只跳过并继续：manifest 是人工维护的，一条写错不该让整个字体库
    （甚至后端）起不来；这一步的任何异常都被 init_fonts_db 兜住。
    """
    try:
        if not os.path.exists(FONTS_MANIFEST):
            return 0
        if conn.execute("SELECT 1 FROM fonts LIMIT 1").fetchone():
            return 0
    except sqlite3.Error:
        return 0
    try:
        with open(FONTS_MANIFEST, "r", encoding="utf-8") as f:
            data = json.load(f)
    except Exception as e:  # noqa: BLE001
        _fonts_log_warn(f"[FONTS] manifest 读取失败，跳过灌库: {type(e).__name__}: {e}")
        return 0
    entries = data.get("fonts") if isinstance(data, dict) else data
    if not isinstance(entries, list):
        _fonts_log_warn("[FONTS] manifest 结构不认识（应为 list 或 {\"fonts\": [...]}），跳过")
        return 0
    inserted = 0
    for item in entries:
        try:
            row = _fonts_row_from_manifest(item)
            if not row:
                continue
            cur = conn.execute(
                "INSERT OR IGNORE INTO fonts (id, sha256, size, ext, family, full_name,"
                " ps_name, aliases, status, glyphs, variable, license, source_kind,"
                " source_client_id, created_at, download_count)"
                " VALUES (?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?)", row)
            if cur.rowcount:
                inserted += 1
        except Exception as e:  # noqa: BLE001 —— 单条失败继续
            _fonts_log_warn(f"[FONTS] manifest 单条跳过: {type(e).__name__}: {e}")
    conn.commit()
    return inserted


def _fonts_row_names(aliases_raw, *names):
    """一行字体可匹配的 key 形态（小写；另收「去空格/下划线/连字符」的折叠形态）。"""
    values = list(_fonts_alias_list(aliases_raw))
    values.extend(v for v in names if isinstance(v, str) and v.strip())
    out = set()
    for value in values:
        text = str(value).strip().lower()
        if text:
            out.add(text)
            out.add(re.sub(r"[\s_\-]+", "", text))
    return out


def _fonts_alias_map(conn):
    """status='ok' 字体的「可选名 → font_id」映射，供 wants 判定 available。

    只认 ok：subset 字体缺字形，不能因为「库里有」就告诉设备「你缺的那个字体有了」。
    """
    mapping = {}
    try:
        rows = conn.execute(
            "SELECT id, aliases, family, full_name, ps_name FROM fonts WHERE status = 'ok'"
        ).fetchall()
    except sqlite3.Error:
        return mapping
    for fid, aliases_raw, family, full_name, ps_name in rows:
        for name in _fonts_row_names(aliases_raw, family, full_name, ps_name):
            mapping.setdefault(name, fid)
    return mapping


def _fonts_match_font_id(alias_map, key: str):
    """key 命中库里某个 ok 字体则返回 font_id，否则 None（原样 + 折叠两种形态都查）。"""
    text = key.strip().lower()
    return alias_map.get(text) or alias_map.get(re.sub(r"[\s_\-]+", "", text))


def _fonts_client_id(body=None) -> str:
    """归属设备：优先请求头 X-Client-Id，其次 body.client_id（设备接口的既有口径）。

    2026-11-30：per-device token 的归属**以 token 为准**，头/body 只是设备自报 ——
    否则任何一把设备钥匙都能冒充别的设备上报需求、占别人的 holds、把上传记到别人名下。
    全局 TOKEN（legacy 迁移窗口）没有绑定设备，才采信自报的 X-Client-Id / body.client_id。
    """
    claimed = (request.headers.get("X-Client-Id") or "").strip()
    if not claimed and isinstance(body, dict):
        claimed = str(body.get("client_id") or "").strip()
    try:
        rec = _APP._authenticate_printer(_APP._get_printer_token())
    except Exception:
        rec = None
    if rec and not rec.get("legacy") and rec.get("client_id"):
        return str(rec.get("client_id"))[:128]
    return claimed[:128]


def _fonts_catalog_etag(font_rows) -> str:
    """ETag = 按 id 排序后的「id|status|aliases」串的 sha256 前 32 位。

    为什么把 aliases 也算进去：设备靠别名判断「这个 key 云端到底有没有」，人工补一个
    别名就该让目录变一版；只算 id 的话设备会一直吃旧目录。
    """
    digest = hashlib.sha256()
    for row in sorted(font_rows, key=lambda r: r["id"]):
        digest.update(("%s|%s|%s\n" % (row["id"], row["status"],
                                       row["aliases"] or "")).encode("utf-8"))
    return digest.hexdigest()[:32]


def _fonts_etag_matches(etag: str) -> bool:
    """If-None-Match（也接受 ?if_none_match=，给不方便加请求头的客户端用）。"""
    raw = request.headers.get("If-None-Match") or request.args.get("if_none_match") or ""
    for cand in str(raw).split(","):
        cand = cand.strip()
        if cand.startswith("W/"):
            cand = cand[2:].strip()
        if cand and cand.strip('"') == etag:
            return True
    return False


def fonts_catalog():
    """设备拉取字体目录（P0）。设备每次启动/每次缺字体检测都会打这个接口，所以：

      · 支持 If-None-Match：命中回 304（无 body），设备不必重解析整份目录；
      · wants 只回 wanted/available（exempt = 「这台设备不用补」，回给它反而诱导下载）；
      · wants 最多 2000 条 —— 超过这个量已经没法人工处理，先看 counts。
    """
    if not _APP._authenticate_printer(_APP._get_printer_token()):
        return _fonts_err("token 无效")
    if not _fonts_ensure_ready():
        return _fonts_err("字体库暂不可用")
    conn = None
    try:
        conn = _fonts_conn()
        font_rows = conn.execute(
            "SELECT id, sha256, size, ext, family, full_name, aliases, status, glyphs,"
            " variable, license FROM fonts ORDER BY id").fetchall()
        etag = _fonts_catalog_etag(font_rows)
        if _fonts_etag_matches(etag):
            return "", 304                        # 304 不带 body，客户端继续用本地缓存
        wants = conn.execute(
            "SELECT key, raw, status, font_id FROM font_wants"
            " WHERE status IN ('wanted', 'available')"
            " ORDER BY last_seen DESC LIMIT 2000").fetchall()
        counts = {
            "fonts": conn.execute("SELECT COUNT(*) AS n FROM fonts").fetchone()["n"],
            "wants_open": conn.execute(
                "SELECT COUNT(*) AS n FROM font_wants WHERE status = 'wanted'"
            ).fetchone()["n"],
            "holds": conn.execute("SELECT COUNT(*) AS n FROM font_holds").fetchone()["n"],
        }
    except sqlite3.Error as e:
        _fonts_log_warn(f"[FONTS] 目录查询失败: {type(e).__name__}: {e}")
        return _fonts_err("字体库暂不可用")
    finally:
        if conn is not None:
            conn.close()
    return jsonify({
        "success": True,
        "etag": etag,
        "generated_at": _fonts_now(),
        "fonts": [{
            "id": row["id"], "family": row["family"], "full_name": row["full_name"],
            "aliases": _fonts_alias_list(row["aliases"]), "size": row["size"],
            "ext": row["ext"], "status": row["status"],
            "glyphs": _fonts_int(row["glyphs"]),
            "variable": 1 if row["variable"] else 0,
            "license": row["license"] or "unknown", "sha256": row["sha256"],
        } for row in font_rows],
        "wants": [{"key": w["key"], "raw": w["raw"], "status": w["status"],
                   "font_id": w["font_id"]} for w in wants],
        "counts": counts,
    })


def fonts_download(font_id):
    """下发字体文件（二进制）。

    状态码头一次在本文件里破例：token 失败 403、字体不存在 404 —— 客户端需要区分
    「没权限（重新配对）」和「云端没这个字体（去别处找）」，其余业务失败仍是 200。
    路径安全：磁盘文件名只用库内 id + 白名单扩展名拼，**从不**用客户端文件名；
    响应里也不放绝对路径（send_file 出错时不回显路径）。
    """
    if not _APP._authenticate_printer(_APP._get_printer_token()):
        return jsonify({"success": False, "message": "token 无效"}), 403
    if not _FONTS_ID_RE.match(font_id or ""):
        return jsonify({"success": False, "message": "字体不存在"}), 404
    if not _fonts_ensure_ready():
        return _fonts_err("字体库暂不可用")
    client_id = _fonts_client_id()
    conn = None
    try:
        conn = _fonts_conn()
        row = conn.execute(
            "SELECT id, sha256, ext, full_name, family FROM fonts WHERE id = ?",
            (font_id,)).fetchone()
        if row is None or (row["ext"] or "").lower() not in FONTS_ALLOWED_EXTS:
            return jsonify({"success": False, "message": "字体不存在"}), 404
        ext = row["ext"].lower()
        path = os.path.join(FONTS_FILES_DIR, row["id"] + ext)
        if not os.path.isfile(path):
            return jsonify({"success": False, "message": "字体文件缺失"}), 404
        # 每日下载配额按设备计；取不到设备标识时不做限额（无法归属，仍记 NULL 留痕）
        if client_id and conn.execute(
                "SELECT COUNT(*) AS n FROM font_downloads"
                " WHERE client_id = ? AND ok = 1 AND at >= ?",
                (client_id, _fonts_today_start())).fetchone()["n"] >= FONTS_DAILY_DOWNLOAD_LIMIT:
            return _fonts_err("今日下载次数已用完")
        try:
            conn.execute("UPDATE fonts SET download_count = COALESCE(download_count, 0) + 1"
                         " WHERE id = ?", (font_id,))
            conn.execute("INSERT INTO font_downloads (font_id, client_id, at, ok)"
                         " VALUES (?, ?, ?, 1)", (font_id, client_id or None, _fonts_now()))
            conn.commit()
        except sqlite3.Error as e:
            # 记账失败不该让下载失败：回滚后继续下发，只记一行
            conn.rollback()
            _fonts_log_warn(f"[FONTS] 下载计数失败: {type(e).__name__}: {e}")
    except sqlite3.Error as e:
        _fonts_log_warn(f"[FONTS] 下载查询失败: {type(e).__name__}: {e}")
        return _fonts_err("字体库暂不可用")
    finally:
        if conn is not None:
            conn.close()
    display = ((row["full_name"] or row["family"] or row["id"]) or row["id"])[:120]
    try:
        resp = send_file(path, mimetype="application/octet-stream",
                         as_attachment=False, conditional=False, etag=False)
    except Exception as e:  # noqa: BLE001 —— 查询后文件被删也会走到这里
        _fonts_log_warn(f"[FONTS] 下发文件失败: {type(e).__name__}: {e}")
        return jsonify({"success": False, "message": "字体文件缺失"}), 404
    resp.headers["X-Font-Sha256"] = row["sha256"] or ""
    # 复用中文安全的 Content-Disposition（ASCII 兜底一定有主名，真名走 filename*）
    resp.headers["Content-Disposition"] = _APP._content_disposition(display + ext)
    resp.headers["Accept-Ranges"] = "bytes"
    try:
        resp.headers["Content-Length"] = str(os.path.getsize(path))
    except OSError:
        pass
    resp.headers["Cache-Control"] = "private, max-age=0"
    return resp


def fonts_report_wants():
    """设备上报「我缺这些字体」（P0）。

    幂等口径（最容易踩的坑）：同一台设备反复上报同一个 key 只让 request_count 涨、
    device_count 不涨 —— 否则 4 台设备每 10 分钟各报一次，「有几台设备缺这个字体」
    这个唯一有用的信息会涨成几百。服务端不改写 key；形态不合法的条目静默跳过。
    """
    if not _APP._authenticate_printer(_APP._get_printer_token()):
        return _fonts_err("token 无效")
    data = _APP._json_dict() or {}
    client_id = _fonts_client_id(data)
    items = data.get("items")
    items = items if isinstance(items, list) else []
    truncated = max(0, len(items) - FONTS_MAX_WANTS_PER_REPORT)
    items = items[:FONTS_MAX_WANTS_PER_REPORT]
    if not _fonts_ensure_ready():
        return _fonts_err("字体库暂不可用")
    now = _fonts_now()
    status_map = OrderedDict()
    newly = []
    accepted = 0
    conn = None
    try:
        conn = _fonts_conn()
        alias_map = _fonts_alias_map(conn)
        for item in items:
            key = item.get("key") if isinstance(item, dict) else None
            if not isinstance(key, str) or not _FONTS_KEY_RE.match(key.strip()):
                continue
            key = key.strip()
            raw = _fonts_text(item.get("raw"), 200) or ""
            matched = _fonts_match_font_id(alias_map, key)
            accepted += 1
            existing = conn.execute(
                "SELECT raws, status, font_id FROM font_wants WHERE key = ?",
                (key,)).fetchone()
            is_new_device = bool(client_id) and conn.execute(
                "SELECT 1 FROM font_want_devices WHERE key = ? AND client_id = ?",
                (key, client_id)).fetchone() is None
            if existing is None:
                status = "available" if matched else "wanted"
                # 新 key 的 device_count 由本次 font_want_devices 插入记账（故是 1/0）
                conn.execute(
                    "INSERT INTO font_wants (key, raw, raws, status, font_id, note,"
                    " first_seen, last_seen, request_count, device_count)"
                    " VALUES (?, ?, ?, ?, ?, '', ?, ?, 1, ?)",
                    (key, raw, json.dumps([raw] if raw else [], ensure_ascii=False),
                     status, matched, now, now, 1 if client_id else 0))
                newly.append(key)
            else:
                raws = _fonts_alias_list(existing["raws"])
                if raw and raw not in raws:
                    raws.append(raw)
                if matched:
                    status = "available"
                else:
                    status = existing["status"] or "wanted"
                conn.execute(
                    "UPDATE font_wants SET raws = ?, status = ?, font_id = ?, last_seen = ?,"
                    " request_count = COALESCE(request_count, 0) + 1 WHERE key = ?",
                    (json.dumps(raws[:20], ensure_ascii=False), status,
                     matched or existing["font_id"], now, key))
                if is_new_device:
                    conn.execute(
                        "UPDATE font_wants SET device_count = COALESCE(device_count, 0) + 1"
                        " WHERE key = ?", (key,))
            if client_id:
                if is_new_device:
                    conn.execute(
                        "INSERT INTO font_want_devices (key, client_id, first_seen, last_seen,"
                        " hits) VALUES (?, ?, ?, ?, 1)", (key, client_id, now, now))
                else:
                    conn.execute(
                        "UPDATE font_want_devices SET hits = COALESCE(hits, 0) + 1,"
                        " last_seen = ? WHERE key = ? AND client_id = ?",
                        (now, key, client_id))
            status_map[key] = status
        conn.commit()
    except sqlite3.Error as e:
        if conn is not None:
            conn.rollback()
        _fonts_log_warn(f"[FONTS] wants 写库失败: {type(e).__name__}: {e}")
        return _fonts_err("字体需求暂存失败")
    finally:
        if conn is not None:
            conn.close()
    return jsonify({"success": True, "status": status_map, "newly": newly,
                    "accepted": accepted, "truncated": truncated})


def fonts_report_holds():
    """设备回传「这些字体我本机已经装了」（P0）。

    holds 只做记账，**不改** font_wants.status：字体「云端有」与「这台设备有」是两件事，
    混在一起会让别的设备以为云端能直接下发。wants_satisfied 只告诉调用方本次声明对上了
    哪些待补 key（P1 的 socket 推送再用它）。
    """
    if not _APP._authenticate_printer(_APP._get_printer_token()):
        return _fonts_err("token 无效")
    data = _APP._json_dict() or {}
    client_id = _fonts_client_id(data)
    if not client_id:
        return _fonts_err("缺少设备标识")
    raw_ids = data.get("font_ids")
    raw_ids = raw_ids if isinstance(raw_ids, list) else []
    font_ids = []
    for value in raw_ids:
        fid = value.strip() if isinstance(value, str) else ""
        if _FONTS_ID_RE.match(fid) and fid not in font_ids:
            font_ids.append(fid)
        if len(font_ids) >= FONTS_MAX_HOLDS_PER_REPORT:
            break
    if not _fonts_ensure_ready():
        return _fonts_err("字体库暂不可用")
    now = _fonts_now()
    conn = None
    try:
        conn = _fonts_conn()
        for fid in font_ids:
            # OR REPLACE：同一设备重复声明只更新时间，不会因为 PK 冲突报错
            conn.execute("INSERT OR REPLACE INTO font_holds (font_id, client_id, declared_at)"
                         " VALUES (?, ?, ?)", (fid, client_id, now))
        satisfied = []
        if font_ids:
            marks = ",".join("?" * len(font_ids))
            rows = conn.execute(
                "SELECT DISTINCT w.key FROM font_wants w"
                " JOIN font_holds h ON h.font_id = w.font_id"
                " WHERE h.client_id = ? AND w.status = 'wanted'"
                " AND h.font_id IN (" + marks + ")", [client_id] + font_ids).fetchall()
            satisfied = [r["key"] for r in rows]
        conn.commit()
    except sqlite3.Error as e:
        if conn is not None:
            conn.rollback()
        _fonts_log_warn(f"[FONTS] holds 写库失败: {type(e).__name__}: {e}")
        return _fonts_err("字体持有上报失败")
    finally:
        if conn is not None:
            conn.close()
    return jsonify({"success": True, "recorded": len(font_ids),
                    "wants_satisfied": satisfied})


def _fonts_form_ext(store):
    """上传文件的扩展名（白名单校验用）；文件名丢了就退回表单 ext 字段。"""
    name = str(getattr(store, "filename", "") or "")
    ext = os.path.splitext(name)[1].lower()
    if ext in FONTS_ALLOWED_EXTS:
        return ext
    hint = str(request.form.get("ext") or "").strip().lower()
    hint = "." + hint if hint and not hint.startswith(".") else hint
    return hint if hint in FONTS_ALLOWED_EXTS else ext


def _fonts_want_key_list(raw):
    """want_keys（JSON 数组）→ 合法 key 列表；非法条目静默丢弃（最多 200）。"""
    if not isinstance(raw, str) or not raw.strip():
        return []
    try:
        data = json.loads(raw)
    except (ValueError, TypeError):
        return []
    out = []
    for value in (data if isinstance(data, list) else [])[:400]:
        key = value.strip() if isinstance(value, str) else ""
        if _FONTS_KEY_RE.match(key) and key not in out:
            out.append(key)
    return out[:200]


def _fonts_push_available(font_id, family, size, keys):
    """P1：字体入库后，把 font_available 只推给「等过这个 key 且此刻在线」的设备。

    推送对象是 font_want_devices（谁报过这个 key），再与心跳在线的设备取交集 ——
    不能广播，否则每次上传都会打断所有设备；也不能只推给上传者自己（上传者本来就装着）。
    设备端收到后只做「云端清单有更新」的提示，不弹模态。
    """
    keys = [k for k in (keys or []) if isinstance(k, str) and k]
    if not keys:
        return 0
    try:
        active = set(_APP.get_active_clients())
        if not active:
            return 0
        conn = _fonts_conn()
        try:
            marks = ",".join("?" * len(keys))
            rows = conn.execute(
                "SELECT DISTINCT client_id FROM font_want_devices"
                " WHERE key IN (" + marks + ")", keys).fetchall()
        finally:
            conn.close()
        payload = {"font_id": font_id, "family": family, "size": size,
                   "keys": keys}
        sent = 0
        for row in rows:
            cid = row["client_id"]
            if cid not in active:
                continue
            with _APP.printer_clients_lock:
                info = _APP.printer_clients.get(cid)
            sid = info.get("sid") if info else None
            if not sid:
                continue
            try:
                _APP.socketio.emit("font_available", payload, to=sid)
                sent += 1
            except Exception as e:
                _fonts_log_warn(f"[FONTS] font_available 推送失败（{cid}）: "
                                f"{type(e).__name__}: {e}")
        if sent:
            print(f"[FONTS] font_available 已推给 {sent} 台设备：{font_id}")
        return sent
    except Exception as e:
        # 推送失败不影响上传结果：设备下次拉 catalog 仍能看到字体
        _fonts_log_warn(f"[FONTS] font_available 推送异常: {type(e).__name__}: {e}")
        return 0


def fonts_upload():
    """上传字体（P0，multipart/form-data）。任何校验失败都是 200 + success=False。

    校验顺序按「便宜的先做」：扩展名 → 大小 → magic → name 表 → aliases → sha256 →
    配额 → 去重。sha256 要读全文件（≤32MB），放最后；与传入值不一致直接拒绝 ——
    设备侧缓存键与云端 dedup 全靠它，一旦写入错误哈希就再也对不回来。
    「绝不使用客户端文件名做磁盘路径」：落盘名 = 库内 id + 白名单扩展名。
    """
    if not _APP._authenticate_printer(_APP._get_printer_token()):
        return _fonts_err("token 无效")
    store = request.files.get("file")
    if store is None or not str(getattr(store, "filename", "") or "").strip():
        return _fonts_err("缺少字体文件")
    ext = _fonts_form_ext(store)
    if ext not in FONTS_ALLOWED_EXTS:
        return _fonts_err("不支持的字体格式（仅 .ttf/.otf/.ttc/.otc）")
    try:
        store.stream.seek(0, os.SEEK_END)
        size = store.stream.tell()
        store.stream.seek(0)
    except (OSError, AttributeError):
        size = 0
    if size <= 0:
        return _fonts_err("字体文件为空")
    if size > FONTS_MAX_FILE_BYTES:
        return _fonts_err("字体文件超过 32MB")
    if store.stream.read(4) not in FONTS_SFNT_MAGICS:
        return _fonts_err("不是有效的字体文件（magic 不匹配）")
    store.stream.seek(0)
    try:
        blob = store.stream.read()
    except OSError:
        return _fonts_err("字体文件读取失败")
    info = _fonts_parse_sfnt(blob)
    if not info.get("family") and not info.get("full_name"):
        return _fonts_err("字体 name 表里解析不出族名")
    aliases_raw = request.form.get("aliases")
    aliases = []
    if aliases_raw is not None and str(aliases_raw).strip():
        try:
            aliases = json.loads(aliases_raw)
        except (ValueError, TypeError):
            return _fonts_err("aliases 不是合法的 JSON 数组")
        if not isinstance(aliases, list):
            return _fonts_err("aliases 必须是 JSON 数组")
    if len(aliases) > FONTS_MAX_ALIASES:
        return _fonts_err("aliases 最多 8 个")
    alias_list = []
    for value in aliases:
        text = value.strip() if isinstance(value, str) else ""
        if not _FONTS_ALIAS_RE.match(text):
            return _fonts_err("aliases 只能是小写字母/数字/._- 且不超过 64 位")
        if text not in alias_list:
            alias_list.append(text)
    digest = hashlib.sha256(blob).hexdigest()
    claimed = str(request.form.get("sha256") or "").strip().lower()
    if claimed and claimed != digest:
        return _fonts_err("sha256 与文件内容不一致")
    family = _fonts_text(request.form.get("family")) or info.get("family")
    full_name = _fonts_text(request.form.get("full_name")) or info.get("full_name") or family
    ps_name = _fonts_text(request.form.get("ps_name")) or info.get("ps_name")
    status = str(request.form.get("status") or "ok").strip().lower()
    if status not in ("ok", "subset"):
        status = "ok"
    # glyphs/variable 当前版本不做 maxp/fvar 解析：没传就给默认 0（前端只用于展示）
    glyphs = _fonts_int(request.form.get("glyphs"))
    variable = 1 if _fonts_bool(request.form.get("variable")) else 0
    license_name = _fonts_text(request.form.get("license")) or "unknown"
    source = str(request.form.get("source") or "manual").strip().lower()
    if source not in ("manual", "auto"):
        source = "manual"
    client_id = _fonts_client_id()
    want_keys = _fonts_want_key_list(request.form.get("want_keys"))
    if not _fonts_ensure_ready():
        return _fonts_err("字体库暂不可用")

    conn = None
    try:
        conn = _fonts_conn()
        existing = conn.execute(
            "SELECT id, status FROM fonts WHERE sha256 = ?", (digest,)).fetchone()
        if existing is not None:
            # 去重：不写文件、不新增行，只补 want_keys 关联（重传不计入每日配额）
            font_id = existing["id"]
            dedup = True
            link_ok = (existing["status"] or "ok") == "ok"
        else:
            total = conn.execute(
                "SELECT COALESCE(SUM(size), 0) AS n FROM fonts").fetchone()["n"]
            if total + size > FONTS_MAX_TOTAL_BYTES:
                return _fonts_err("字体库容量已满（1GB）")
            if client_id and conn.execute(
                    "SELECT COUNT(*) AS n FROM fonts"
                    " WHERE source_client_id = ? AND created_at >= ?",
                    (client_id, _fonts_today_start())).fetchone()["n"] >= FONTS_DAILY_UPLOAD_LIMIT:
                return _fonts_err("今日上传次数已用完")
            _fonts_make_dir(FONTS_FILES_DIR)
            final_path = ""
            for prefix_len in (16, 24):
                # 主键 = sha 前 16/24 位；碰撞极罕见，撞了就换更长前缀再试
                font_id = "f_" + digest[:prefix_len]
                final_path = os.path.join(FONTS_FILES_DIR, font_id + ext)
                if not conn.execute("SELECT 1 FROM fonts WHERE id = ?",
                                    (font_id,)).fetchone():
                    break
            temp_path = final_path + ".part"
            try:
                # 先写 .part 再 os.replace：断电/并发下不会留下半个可被下发的字体
                with open(temp_path, "wb") as f:
                    f.write(blob)
                os.replace(temp_path, final_path)
            except OSError as e:
                try:
                    os.remove(temp_path)
                except OSError:
                    pass
                _fonts_log_warn(f"[FONTS] 字体写盘失败: {type(e).__name__}: {e}")
                return _fonts_err("字体文件写入失败")
            conn.execute(
                "INSERT INTO fonts (id, sha256, size, ext, family, full_name, ps_name,"
                " aliases, status, glyphs, variable, license, source_kind, source_client_id,"
                " created_at, download_count) VALUES (?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,0)",
                (font_id, digest, size, ext, family, full_name, ps_name,
                 json.dumps(alias_list, ensure_ascii=False), status, glyphs, variable,
                 license_name, source, client_id or None, _fonts_now()))
            dedup = False
            link_ok = status == "ok"
        linked = []
        if link_ok:
            # subset 不置 available：缺字形，设备下载了也补不上缺的字
            for key in want_keys:
                cur = conn.execute(
                    "UPDATE font_wants SET status = 'available', font_id = ? WHERE key = ?",
                    (font_id, key))
                if cur.rowcount:
                    linked.append(key)
        conn.commit()
    except sqlite3.Error as e:
        if conn is not None:
            conn.rollback()
        _fonts_log_warn(f"[FONTS] 上传写库失败: {type(e).__name__}: {e}")
        return _fonts_err("字体库写入失败")
    finally:
        if conn is not None:
            conn.close()
    # P1：只推给等过这些 key 的在线设备；推送失败不回滚上传（设备拉 catalog 也能看到）
    notified = _fonts_push_available(font_id, family, size, linked)
    return jsonify({"success": True, "id": font_id, "dedup": dedup,
                    "linked": linked, "notified": notified})


def _fonts_clean_aliases(value):
    """校验并归一管理端提交的别名列表（P2 别名学习）。

    返回 (aliases, error_message)。空数组合法（清空别名）；大小写统一为小写，
    去重保序；形状与上传口同一套正则，避免管理端灌进匹配不了的脏串。
    """
    if not isinstance(value, list):
        return None, "aliases 必须是数组"
    out = []
    for item in value:
        if not isinstance(item, str):
            return None, "aliases 每项必须是字符串"
        name = item.strip().lower()
        if not name:
            continue
        if not _FONTS_ALIAS_RE.match(name):
            return None, "别名不合法：%s" % name[:40]
        if name not in out:
            out.append(name)
    if len(out) > FONTS_MAX_ALIASES:
        return None, "别名最多 %d 个" % FONTS_MAX_ALIASES
    return out, ""


def fonts_public():
    """移动端只读清单（P2）。不含文件下载，因此不要求 token。

    只暴露展示需要的字段：族名/全名/状态/体积/许可/下载次数。不返回 sha256、
    source_client_id 与 wants —— 后者带设备等待信息，属管理面。
    """
    if not _fonts_ensure_ready():
        return jsonify({"success": False, "message": "字体库暂不可用"})
    conn = None
    try:
        conn = _fonts_conn()
        rows = [dict(r) for r in conn.execute(
            "SELECT id, family, full_name, ps_name, aliases, status, glyphs,"
            " variable, license, size, ext, download_count, created_at"
            " FROM fonts ORDER BY family COLLATE NOCASE, id").fetchall()]
        counts = {
            "fonts": len(rows),
            "downloads": sum(int(r.get("download_count") or 0) for r in rows),
            "total_bytes": sum(int(r.get("size") or 0) for r in rows),
        }
    except sqlite3.Error as e:
        _fonts_log_warn(f"[FONTS] public 读库失败: {type(e).__name__}: {e}")
        return jsonify({"success": False, "message": "字体库读取失败"})
    finally:
        if conn is not None:
            conn.close()
    for row in rows:
        try:
            row["aliases"] = json.loads(row.get("aliases") or "[]")
        except (ValueError, TypeError):
            row["aliases"] = []
    return jsonify({"success": True, "generated_at": _fonts_now(),
                    "counts": counts, "fonts": rows})


def fonts_admin_list():
    """管理端字体库总览（P1）。需要带 admin scope 的 printer token。

    为什么不走 `@login_required`：收支清算页是本机 stats_server 用 printer token 代理的，
    没有微信登录态；与 /api/admin/order_status 等管理接口保持同一套鉴权。
    """
    if not _fonts_ensure_ready():
        return jsonify({"success": False, "message": "字体库暂不可用"})
    conn = None
    try:
        conn = _fonts_conn()
        fonts = [dict(r) for r in conn.execute(
            "SELECT id, sha256, size, ext, family, full_name, ps_name, aliases,"
            " status, glyphs, variable, license, source_kind, source_client_id,"
            " created_at, download_count FROM fonts"
            " ORDER BY created_at DESC, id").fetchall()]
        wants = [dict(r) for r in conn.execute(
            "SELECT key, raw, raws, status, font_id, note, first_seen, last_seen,"
            " request_count, device_count FROM font_wants"
            " ORDER BY (status = 'wanted') DESC, last_seen DESC, key"
            " LIMIT 5000").fetchall()]
        counts = {
            "fonts": len(fonts),
            "wants_open": conn.execute(
                "SELECT COUNT(*) AS n FROM font_wants WHERE status = 'wanted'"
            ).fetchone()["n"],
            "wants_total": len(wants),
            "holds": conn.execute(
                "SELECT COUNT(*) AS n FROM font_holds").fetchone()["n"],
            "downloads": conn.execute(
                "SELECT COALESCE(SUM(download_count), 0) AS n FROM fonts"
            ).fetchone()["n"],
            "total_bytes": conn.execute(
                "SELECT COALESCE(SUM(size), 0) AS n FROM fonts").fetchone()["n"],
        }
    except sqlite3.Error as e:
        _fonts_log_warn(f"[FONTS] admin/list 读库失败: {type(e).__name__}: {e}")
        return jsonify({"success": False, "message": "字体库读取失败"})
    finally:
        if conn is not None:
            conn.close()
    for row in fonts:
        try:
            row["aliases"] = json.loads(row.get("aliases") or "[]")
        except (ValueError, TypeError):
            row["aliases"] = []
    for row in wants:
        try:
            row["raws"] = json.loads(row.get("raws") or "[]")
        except (ValueError, TypeError):
            row["raws"] = []
    return jsonify({"success": True, "generated_at": _fonts_now(),
                    "counts": counts, "fonts": fonts, "wants": wants})


def fonts_admin_update():
    """改字体状态/许可（P1）。只允许这两个字段，其余忽略。"""
    data = request.get_json(silent=True) or {}
    if not isinstance(data, dict):
        return jsonify({"success": False, "message": "请求体必须是 JSON 对象"})
    fid = str(data.get("id") or "").strip()
    if not _FONTS_ID_RE.match(fid):
        return jsonify({"success": False, "message": "字体 id 不合法"})
    sets, args = [], []
    if "status" in data:
        status = str(data.get("status") or "").strip().lower()
        if status not in ("ok", "subset", "mismatch"):
            return jsonify({"success": False,
                            "message": "status 只能是 ok / subset / mismatch"})
        sets.append("status = ?")
        args.append(status)
    if "license" in data:
        license_name = str(data.get("license") or "").strip().lower()
        if license_name not in ("unknown", "ofl", "free", "commercial"):
            return jsonify({"success": False,
                            "message": "license 只能是 unknown / ofl / free / commercial"})
        sets.append("license = ?")
        args.append(license_name)
    aliases_value = None
    if "aliases" in data:
        aliases_value, aliases_error = _fonts_clean_aliases(data.get("aliases"))
        if aliases_error:
            return jsonify({"success": False, "message": aliases_error})
        sets.append("aliases = ?")
        args.append(json.dumps(aliases_value, ensure_ascii=False))
    if not sets:
        return jsonify({"success": False, "message": "没有要修改的字段"})
    if not _fonts_ensure_ready():
        return jsonify({"success": False, "message": "字体库暂不可用"})
    conn = None
    try:
        conn = _fonts_conn()
        cur = conn.execute("UPDATE fonts SET " + ", ".join(sets) + " WHERE id = ?",
                           args + [fid])
        if not cur.rowcount:
            return jsonify({"success": False, "message": "字体不存在"})
        conn.commit()
        row = conn.execute(
            "SELECT id, family, full_name, status, license, aliases FROM fonts"
            " WHERE id = ?", (fid,)).fetchone()
    except sqlite3.Error as e:
        if conn is not None:
            conn.rollback()
        _fonts_log_warn(f"[FONTS] admin/update 写库失败: {type(e).__name__}: {e}")
        return jsonify({"success": False, "message": "保存失败"})
    finally:
        if conn is not None:
            conn.close()
    print(f"[FONTS] 管理端更新字体 {fid}（admin scope）: {sorted(data.keys())}")
    font = dict(row) if row else None
    if font is not None:
        try:
            font["aliases"] = json.loads(font.get("aliases") or "[]")
        except (ValueError, TypeError):
            font["aliases"] = []
    return jsonify({"success": True, "font": font})


def fonts_admin_delete():
    """删除字体（文件 + 行），相关需求退回 wanted（P1）。审计表保留。"""
    data = request.get_json(silent=True) or {}
    fid = str((data or {}).get("id") or "").strip() if isinstance(data, dict) else ""
    if not _FONTS_ID_RE.match(fid):
        return jsonify({"success": False, "message": "字体 id 不合法"})
    if not _fonts_ensure_ready():
        return jsonify({"success": False, "message": "字体库暂不可用"})
    conn = None
    file_paths = []
    reopened = 0
    try:
        conn = _fonts_conn()
        row = conn.execute("SELECT id, ext FROM fonts WHERE id = ?",
                           (fid,)).fetchone()
        if row is None:
            return jsonify({"success": False, "message": "字体不存在"})
        ext = str(row["ext"] or "")
        if ext in FONTS_ALLOWED_EXTS:
            file_paths.append(os.path.join(FONTS_FILES_DIR, fid + ext))
        reopened = conn.execute(
            "UPDATE font_wants SET status = 'wanted', font_id = NULL"
            " WHERE font_id = ?", (fid,)).rowcount
        conn.execute("DELETE FROM font_holds WHERE font_id = ?", (fid,))
        conn.execute("DELETE FROM fonts WHERE id = ?", (fid,))
        conn.commit()
    except sqlite3.Error as e:
        if conn is not None:
            conn.rollback()
        _fonts_log_warn(f"[FONTS] admin/delete 失败: {type(e).__name__}: {e}")
        return jsonify({"success": False, "message": "删除失败"})
    finally:
        if conn is not None:
            conn.close()
    for path in file_paths:
        try:
            os.remove(path)
        except OSError:
            pass
    print(f"[FONTS] 管理端删除字体 {fid}（admin scope），{reopened} 条需求退回 wanted")
    return jsonify({"success": True, "deleted": True, "wants_reopened": reopened})


def fonts_admin_bind():
    """别名学习（P2）：把一条需求 key 绑到某个字体上。

    做两件事：① 把 key 追加到 fonts.aliases（≤8），让所有设备的匹配立刻命中；
    ② 把 font_wants 的该行标成 available 并回填 font_id，管理页不再显示待处理。
    只改名字映射，不改 status —— 冒充/子集字体仍会被客户端拒绝一键安装。
    """
    data = request.get_json(silent=True) or {}
    if not isinstance(data, dict):
        return jsonify({"success": False, "message": "请求体必须是 JSON 对象"})
    key = str(data.get("key") or "").strip().lower()
    fid = str(data.get("font_id") or "").strip()
    if not _FONTS_KEY_RE.match(key):
        return jsonify({"success": False, "message": "需求 key 不合法"})
    if not _FONTS_ID_RE.match(fid):
        return jsonify({"success": False, "message": "字体 id 不合法"})
    if not _fonts_ensure_ready():
        return jsonify({"success": False, "message": "字体库暂不可用"})
    conn = None
    try:
        conn = _fonts_conn()
        row = conn.execute("SELECT aliases FROM fonts WHERE id = ?", (fid,)).fetchone()
        if row is None:
            return jsonify({"success": False, "message": "字体不存在"})
        try:
            aliases = json.loads(row["aliases"] or "[]")
        except (ValueError, TypeError):
            aliases = []
        if not isinstance(aliases, list):
            aliases = []
        if key not in aliases:
            if len(aliases) >= FONTS_MAX_ALIASES:
                return jsonify({"success": False,
                                "message": "该字体别名已满（%d 个）" % FONTS_MAX_ALIASES})
            aliases.append(key)
            conn.execute("UPDATE fonts SET aliases = ? WHERE id = ?",
                         (json.dumps(aliases, ensure_ascii=False), fid))
        wants = conn.execute(
            "UPDATE font_wants SET status = 'available', font_id = ?, note = 'manual-bind'"
            " WHERE key = ?", (fid, key)).rowcount
        conn.commit()
    except sqlite3.Error as e:
        if conn is not None:
            conn.rollback()
        _fonts_log_warn(f"[FONTS] admin/bind 失败: {type(e).__name__}: {e}")
        return jsonify({"success": False, "message": "绑定失败"})
    finally:
        if conn is not None:
            conn.close()
    print(f"[FONTS] 别名学习：{key} → {fid}（{wants} 条需求置 available）")
    return jsonify({"success": True, "key": key, "font_id": fid,
                    "aliases": aliases, "wants_updated": wants})


def fonts_admin_stats():
    """下载/需求统计（P2）。days 默认 30，夹在 1~365 天。

    下载量以 font_downloads(ok=1) 为唯一口径；fonts.download_count 只做总览，
    两者对不上时以流水为准（管理页也按这个口径展示）。
    """
    try:
        days = int(request.args.get("days") or 30)
    except (TypeError, ValueError):
        days = 30
    days = max(1, min(days, 365))
    if not _fonts_ensure_ready():
        return jsonify({"success": False, "message": "字体库暂不可用"})
    since_day = (datetime.now() - timedelta(days=days - 1)).strftime("%Y-%m-%d")
    conn = None
    try:
        conn = _fonts_conn()
        raw_days = {r["d"]: int(r["c"]) for r in conn.execute(
            "SELECT substr(at, 1, 10) AS d, COUNT(*) AS c FROM font_downloads"
            " WHERE ok = 1 AND at >= ? GROUP BY d", (since_day,)).fetchall()}
        by_day = []
        start = datetime.strptime(since_day, "%Y-%m-%d")
        for offset in range(days):
            day = (start + timedelta(days=offset)).strftime("%Y-%m-%d")
            by_day.append({"date": day, "count": raw_days.get(day, 0)})
        by_font = [dict(r) for r in conn.execute(
            "SELECT f.id, f.family, COUNT(*) AS count FROM font_downloads d"
            " JOIN fonts f ON f.id = d.font_id"
            " WHERE d.ok = 1 AND d.at >= ? GROUP BY f.id ORDER BY count DESC, f.family"
            " LIMIT 20", (since_day,)).fetchall()]
        by_device = [dict(r) for r in conn.execute(
            "SELECT client_id, COUNT(*) AS count FROM font_downloads"
            " WHERE ok = 1 AND at >= ? GROUP BY client_id ORDER BY count DESC"
            " LIMIT 20", (since_day,)).fetchall()]
        wants_by_status = {r["status"]: int(r["c"]) for r in conn.execute(
            "SELECT status, COUNT(*) AS c FROM font_wants GROUP BY status").fetchall()}
        top_wants = [dict(r) for r in conn.execute(
            "SELECT key, raw, status, request_count, device_count, last_seen"
            " FROM font_wants ORDER BY request_count DESC, device_count DESC LIMIT 20"
        ).fetchall()]
        library = {
            "fonts": conn.execute("SELECT COUNT(*) AS n FROM fonts").fetchone()["n"],
            "total_bytes": conn.execute(
                "SELECT COALESCE(SUM(size), 0) AS n FROM fonts").fetchone()["n"],
            "downloads": conn.execute(
                "SELECT COUNT(*) AS n FROM font_downloads WHERE ok = 1").fetchone()["n"],
            "by_status": {r["status"]: int(r["c"]) for r in conn.execute(
                "SELECT status, COUNT(*) AS c FROM fonts GROUP BY status").fetchall()},
            "by_license": {r["license"]: int(r["c"]) for r in conn.execute(
                "SELECT license, COUNT(*) AS c FROM fonts GROUP BY license").fetchall()},
        }
        window_downloads = sum(item["count"] for item in by_day)
    except sqlite3.Error as e:
        _fonts_log_warn(f"[FONTS] admin/stats 读库失败: {type(e).__name__}: {e}")
        return jsonify({"success": False, "message": "统计读取失败"})
    finally:
        if conn is not None:
            conn.close()
    return jsonify({
        "success": True, "generated_at": _fonts_now(), "days": days,
        "since": since_day,
        "downloads": {"total": window_downloads, "by_day": by_day,
                      "by_font": by_font, "by_device": by_device},
        "wants": {"by_status": wants_by_status, "top": top_wants},
        "library": library,
    })


_ROUTES = (
    ('/api/fonts/catalog', "fonts_catalog", ("GET",), None),
    ('/api/fonts/<font_id>/file', "fonts_download", ("GET",), None),
    ('/api/fonts/wants', "fonts_report_wants", ("POST",), None),
    ('/api/fonts/holds', "fonts_report_holds", ("POST",), None),
    ('/api/fonts/upload', "fonts_upload", ("POST",), None),
    ('/api/fonts/public', "fonts_public", ("GET",), None),
    ('/api/fonts/admin/list', "fonts_admin_list", ("GET",), "admin"),
    ('/api/fonts/admin/update', "fonts_admin_update", ("POST",), "admin"),
    ('/api/fonts/admin/delete', "fonts_admin_delete", ("POST",), "admin"),
    ('/api/fonts/admin/bind', "fonts_admin_bind", ("POST",), "admin"),
    ('/api/fonts/admin/stats', "fonts_admin_stats", ("GET",), "admin"),
)


_EXPORT_NAMES = (
    "FONTS_DIR",
    "FONTS_DB",
    "FONTS_FILES_DIR",
    "FONTS_MANIFEST",
    "FONTS_MAX_FILE_BYTES",
    "FONTS_MAX_TOTAL_BYTES",
    "FONTS_DAILY_UPLOAD_LIMIT",
    "FONTS_DAILY_DOWNLOAD_LIMIT",
    "FONTS_MAX_WANTS_PER_REPORT",
    "FONTS_MAX_HOLDS_PER_REPORT",
    "FONTS_MAX_ALIASES",
    "FONTS_ALLOWED_EXTS",
    "FONTS_SFNT_MAGICS",
    "_FONTS_KEY_RE",
    "_FONTS_ALIAS_RE",
    "_FONTS_SHA_RE",
    "_FONTS_ID_RE",
    "_FONTS_LOCK",
    "_FONTS_INIT_DONE",
    "_FONTS_SCHEMA",
    "_fonts_log_warn",
    "_fonts_make_dir",
    "_fonts_conn",
    "_fonts_now",
    "_fonts_today_start",
    "_fonts_err",
    "init_fonts_db",
    "_fonts_ensure_ready",
    "_fonts_text",
    "_fonts_int",
    "_fonts_bool",
    "_fonts_alias_list",
    "_fonts_u16",
    "_fonts_u32",
    "_fonts_parse_sfnt",
    "_fonts_file_sha256",
    "_fonts_row_from_manifest",
    "_fonts_seed_from_manifest",
    "_fonts_row_names",
    "_fonts_alias_map",
    "_fonts_match_font_id",
    "_fonts_client_id",
    "_fonts_catalog_etag",
    "_fonts_etag_matches",
    "fonts_catalog",
    "fonts_download",
    "fonts_report_wants",
    "fonts_report_holds",
    "_fonts_form_ext",
    "_fonts_want_key_list",
    "_fonts_push_available",
    "fonts_upload",
    "_fonts_clean_aliases",
    "fonts_public",
    "fonts_admin_list",
    "fonts_admin_update",
    "fonts_admin_delete",
    "fonts_admin_bind",
    "fonts_admin_stats",
)


def register_fonts_blueprint(app_obj, deps, app_module):
    """把 11 条字体库路由注册回 Flask app（endpoint 名与原 @app.route 完全一致）。"""
    global _APP
    _APP = app_module
    # deps 入参保留兼容；实际依赖一律经 _APP.<name> 动态读取（B7 收口：热改 _SECURITY 等即时生效）
    for rule, endpoint, methods, scope in _ROUTES:
        view = globals()[endpoint]
        if scope:
            view = _APP.require_printer_scope(scope)(view)
            globals()[endpoint] = view
        app_obj.add_url_rule(rule, endpoint, view, methods=list(methods))
    return {name: globals()[name] for name in _EXPORT_NAMES}
