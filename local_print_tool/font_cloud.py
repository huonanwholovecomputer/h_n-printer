# -*- coding: utf-8 -*-
r"""云端字体库客户端 —— 清单缓存 / 名字匹配 / 排队上报 / 下载校验。

为什么单独成模块（2026-11-29 设计稿 P0）：
  本机缺字体时，用户要么自己去搜（来源五花八门、还可能下到改名的冒充文件），要么就
  一直看着 ⚠ 打不了。云端字体库把「同一批设备自己装过的字体」收上来，再按**客户端算好的
  归一 key** 提供给别的设备 —— 服务端只存不推导，字体名的唯一真相仍在 font_check.py。

本模块只做四件事，不碰界面：
  ① catalog()     拉清单（12 h 落盘缓存；断网时退回上次清单，绝不因为网络问题挡住打印）；
  ② match_names() 把「本机缺的名字」映射成 available / subset / mismatch / missing；
  ③ 需求队列      云端没有的名字先落盘排队，联网后批量上报（离线/重启都不丢）；
  ④ download()    流式下载到 %TEMP%\\hn_font_dl\\，**校验 sha256 一致才返回路径**。

安装动作不在这里：装字体是 font_install.install() 的事（只写当前用户、不要 UAC）。
"""
from __future__ import annotations

import hashlib
import json
import os
import tempfile
import threading
import time
import unicodedata
import uuid

import requests as http_requests

import font_check
import paths

# ── 与设计稿一致的状态词 ────────────────────────────────────────────────────
AVAILABLE = "available"      # 云端有完整字体，可一键装
SUBSET = "subset"            # 只有从 PDF 抽出来的子集（装上也救不了别的文件）
MISMATCH = "mismatch"        # 文件名对得上但内容冒充（例如 ArialMT 实为 Bitstream Vera Sans）
MISSING = "missing"          # 云端还没有
EXEMPT = "exempt"            # Word 云字体（Aptos），永远不建需求
UNFIXABLE = "unfixable"      # 管理端标记为无法修复
WANTED = "wanted"            # 需求单状态：还没人上传（服务端 wants 表）

CACHE_TTL = 12 * 3600        # 清单缓存 12 小时（设计稿 5.1）
QUEUE_MAX_ITEMS = 200        # 单次上报上限（设计稿 5.3）
HTTP_TIMEOUT = 15
API_PREFIX = "/api/fonts"

# 字重/样式尾缀：`方正书宋_GBK-Bold` 这类名字剥掉尾缀后仍指向同一族。
# 直接复用 font_check 的清单，别再维护第二份。
_STYLE_TAILS = tuple(getattr(font_check, "_STYLE_TAILS", ()))


class FontCloudError(RuntimeError):
    """下载/校验/接口失败（message 会原样显示给用户，别塞 token）。"""


# ── 目录与文件 ──────────────────────────────────────────────────────────────
def default_cache_path() -> str:
    return os.path.join(paths.get_app_data_dir(), "font_cloud_cache.json")


def default_queue_path() -> str:
    return os.path.join(paths.get_app_data_dir(), "font_cloud_queue.json")


def default_download_dir() -> str:
    return os.path.join(tempfile.gettempdir(), "hn_font_dl")


def default_state_path() -> str:
    """「哪些字体已经提示过」的本地状态（状态栏一次性提示用，不参与匹配）。"""
    return os.path.join(paths.get_app_data_dir(), "font_cloud_state.json")


def _read_json(path: str, default):
    try:
        with open(path, "r", encoding="utf-8") as f:
            return json.load(f)
    except (OSError, ValueError):
        return default


def _write_json(path: str, data) -> bool:
    """原子写：先写 .tmp 再 replace，进程被杀也不会留下半截 JSON。"""
    try:
        d = os.path.dirname(path)
        if d:
            os.makedirs(d, exist_ok=True)
        tmp = path + ".tmp"
        with open(tmp, "w", encoding="utf-8") as f:
            json.dump(data, f, ensure_ascii=False, indent=1)
        os.replace(tmp, path)
        return True
    except OSError:
        return False


def _key(name: str) -> str:
    """比较用的归一 key：先 NFKC 折叠全角（ＳＴＨｕｐｏ → STHupo），再走 font_check._norm。

    NFKC 必须在这里做：客户端派生 aliases 时也走这条，服务端把 key 当不透明字符串存，
    两边只要有一处漏了全角折叠，同一个字体就会永远匹配不上。
    """
    s = unicodedata.normalize("NFKC", str(name or ""))
    return font_check._norm(s)


def _wants_ok(raw: str) -> bool:
    """这条队列条目现在还值得上报吗（旧版本队列可能塞过 CSS 变量名/坏名）。

    `wants_of` 是唯一口径：判据变了（2026-11-30 起 `var(--…)` 不算缺字体）之后，
    磁盘上已经排队的旧条目要在下一次 flush 前清掉，不能继续把脏需求推到云端。
    """
    try:
        return bool(font_check.wants_of([str(raw or "")]))
    except Exception:
        return True


def _strip_style(key: str) -> list:
    """去掉字重/样式尾缀的候选：`方正书宋_gbk-bold` → `方正书宋_gbk`。"""
    out = []
    for tail in _STYLE_TAILS:
        if key.endswith(tail) and len(key) > len(tail) + 1:
            out.append(key[: -len(tail)])
    return out


def _candidates(key: str) -> list:
    """一个 key 可能对应哪些别名：自身、PS 变体、再去掉字重尾缀。"""
    if not key:
        return []
    out = [key]
    try:
        for v in font_check._ps_variants(key):
            out.append(_key(v))
    except Exception:
        pass
    for base in list(out):
        out.extend(_strip_style(base))
    seen, res = set(), []
    for c in out:
        c = (c or "").strip()
        if c and c not in seen:
            seen.add(c)
            res.append(c)
    return res


def _alias_list(font: dict) -> list:
    raw = font.get("aliases") or []
    if isinstance(raw, str):
        try:
            raw = json.loads(raw)
        except ValueError:
            raw = []
    if not isinstance(raw, list):
        return []
    return [str(a) for a in raw if str(a).strip()]


def _status_rank(status: str) -> int:
    """同一别名命中多个文件时的优先级：完整字体 > 子集 > 冒充。"""
    return {AVAILABLE: 0, SUBSET: 1, MISMATCH: 2}.get(str(status or ""), 3)


# ── 客户端 ──────────────────────────────────────────────────────────────────
class FontCloud:
    """云端字体库 HTTP 客户端（无 Qt 依赖，验收脚本可直接构造）。"""

    def __init__(self, api_url: str, token: str = "", client_id: str = "",
                 *, cache_path: str = "", queue_path: str = "",
                 download_dir: str = "", state_path: str = "",
                 session=None, timeout: int = HTTP_TIMEOUT):
        self.api_url = str(api_url or "").rstrip("/")
        self.token = str(token or "")
        self.client_id = str(client_id or "")
        self.cache_path = cache_path or default_cache_path()
        self.queue_path = queue_path or default_queue_path()
        self.download_dir = download_dir or default_download_dir()
        self.state_path = state_path or default_state_path()
        self.timeout = timeout
        self._session = session or http_requests.Session()
        self._queue_lock = threading.RLock()
        self._timer = None
        self._timer_lock = threading.Lock()

    # ── 基础 ────────────────────────────────────────────────────────────
    @property
    def configured(self) -> bool:
        return bool(self.api_url and self.token)

    def _url(self, suffix: str) -> str:
        return self.api_url + API_PREFIX + suffix

    def _headers(self) -> dict:
        h = {}
        if self.token:
            h["X-Printer-Token"] = self.token
        if self.client_id:
            h["X-Client-Id"] = self.client_id
        return h

    def _request(self, method: str, suffix: str, **kw):
        kw.setdefault("headers", {})
        kw["headers"] = dict(self._headers(), **(kw.get("headers") or {}))
        kw.setdefault("timeout", self.timeout)
        return self._session.request(method, self._url(suffix), **kw)

    # ── 清单缓存 ────────────────────────────────────────────────────────
    def _load_cache(self) -> dict:
        data = _read_json(self.cache_path, {})
        return data if isinstance(data, dict) else {}

    def cached_catalog(self) -> dict:
        """上次成功的清单（可能为空 dict）。"""
        data = self._load_cache()
        cat = data.get("catalog")
        return cat if isinstance(cat, dict) else {}

    def invalidate_catalog(self) -> None:
        """丢掉本地清单缓存 —— 收到 font_available 推送后让下一次 catalog() 重新拉。"""
        _safe_remove(self.cache_path)

    def cache_age(self) -> float:
        try:
            return max(0.0, time.time() - float(self._load_cache().get("fetched_at") or 0))
        except (TypeError, ValueError):
            return float("inf")

    def new_fonts_notice(self) -> str:
        """启动时的一次性状态栏提示：只读本地缓存，不触网。

        首次运行（还没有状态文件）不提示 —— 否则新装机器会被 22 个种子字体刷屏；
        之后只报「这次比上次多出来的」字体，并且立刻记下已提示的 id。
        """
        cat = self.cached_catalog()
        fonts = [f for f in (cat.get("fonts") or [])
                 if isinstance(f, dict) and str(f.get("id") or "")]
        if not fonts:
            return ""
        state = _read_json(self.state_path, {})
        if not isinstance(state, dict):
            state = {}
        seen_raw = state.get("seen_font_ids")
        seen = {str(x) for x in seen_raw} if isinstance(seen_raw, list) else set()
        first_run = not seen
        new = [f for f in fonts if str(f.get("id") or "") not in seen]
        _write_json(self.state_path, {
            "seen_font_ids": sorted(seen | {str(f.get("id") or "") for f in fonts}),
            "updated_at": time.time(),
        })
        if first_run or not new:
            return ""
        sample = str(new[0].get("family") or new[0].get("full_name") or "").strip()
        if not sample:
            return ""
        if len(new) == 1:
            return "☁ 云端新增字体「%s」，可在云端字体库一键安装" % sample
        return "☁ 云端新增「%s」等 %d 个字体，可在云端字体库一键安装" % (sample, len(new))

    def catalog(self, force: bool = False, max_age: int = CACHE_TTL) -> dict:
        """返回 {success, fonts, wants, counts, etag, source, message}。

        source: network / cache / stale（联网失败但用了旧缓存）/ none（连旧缓存都没有）
        断网**不抛异常**：字体库只是辅助，不能把主流程拖下水。
        """
        cached = self.cached_catalog()
        age = self.cache_age()
        if not force and cached and age < max_age:
            return dict(cached, success=True, source="cache", age=int(age))
        if not self.configured:
            return self._offline_result(cached, "云端未配置（设置里填 API 地址与 token）")
        etag = str(self._load_cache().get("etag") or "")
        try:
            headers = {"If-None-Match": etag} if etag else {}
            r = self._request("GET", "/catalog", headers=headers)
            if r.status_code == 304 and cached:
                # 服务端说清单没变：续期缓存即可
                data = self._load_cache()
                data["fetched_at"] = time.time()
                _write_json(self.cache_path, data)
                return dict(cached, success=True, source="cache", age=0)
            r.raise_for_status()
            body = r.json() or {}
            if not body.get("success"):
                return self._offline_result(cached, str(body.get("message") or "清单获取失败"))
            cat = {
                "etag": str(body.get("etag") or ""),
                "generated_at": str(body.get("generated_at") or ""),
                "fonts": body.get("fonts") or [],
                "wants": body.get("wants") or [],
                "counts": body.get("counts") or {},
            }
            _write_json(self.cache_path, {"fetched_at": time.time(),
                                          "etag": cat["etag"], "catalog": cat})
            return dict(cat, success=True, source="network", age=0)
        except (http_requests.RequestException, ValueError, OSError) as e:
            return self._offline_result(cached, _short_err(e))

    def _offline_result(self, cached: dict, message: str) -> dict:
        if cached:
            return dict(cached, success=True, source="stale",
                        age=int(self.cache_age()), message=message)
        return {"success": False, "fonts": [], "wants": [], "counts": {},
                "etag": "", "source": "none", "message": message}

    # ── 匹配 ────────────────────────────────────────────────────────────
    def match_names(self, names, catalog: dict = None) -> list:
        """把本机缺的字体名映射成云端状态（纯函数，便于验收）。

        返回 [{raw,key,status,font,installable,reason}]，顺序与传入一致（按 key 去重）。
        规则与设计稿 4.2 一致：aliases 精确 → PS 变体 → 去字重尾缀 → 命中后按
        subset/mismatch 降级；都没有才挂 missing。**subset/mismatch 永远 installable=False。**
        """
        cat = catalog if isinstance(catalog, dict) else self.cached_catalog()
        fonts = cat.get("fonts") or []
        wants = {str(w.get("key") or ""): w for w in (cat.get("wants") or [])
                 if isinstance(w, dict)}
        by_id = {str(f.get("id") or ""): f for f in fonts if isinstance(f, dict)}

        alias_map: dict = {}
        for f in fonts:
            if not isinstance(f, dict):
                continue
            # 族名/全名/PS 名也算别名：种子字体与老版本上报的 aliases 可能只存了英文名，
            # 只信 aliases 会让「思源黑体」这种中文族名永远匹配不上。
            _names = _alias_list(f) + [str(f.get(k) or "") for k in
                                       ("family", "full_name", "ps_name")]
            for a in _names:
                k = _key(a)
                if not k:
                    continue
                old = alias_map.get(k)
                if old is None or _status_rank(f.get("status")) < _status_rank(old.get("status")):
                    alias_map[k] = f

        out, seen = [], set()
        for raw in (names or []):
            raw_s = str(raw or "").strip()
            k0 = _key(raw_s)
            if not k0 or k0 in seen:
                continue
            seen.add(k0)
            hit = None
            for cand in _candidates(k0):
                f = alias_map.get(cand)
                if f is not None and (hit is None
                                      or _status_rank(f.get("status")) < _status_rank(hit.get("status"))):
                    hit = f
            if hit is None:
                # 清单里可能已经有 available 的需求（别名还没命中，但服务端给了 font_id）
                w = wants.get(k0) or {}
                fid = str(w.get("font_id") or "")
                if w.get("status") == AVAILABLE and fid in by_id:
                    hit = by_id[fid]
                elif w.get("status") == EXEMPT:
                    out.append({"raw": raw_s, "key": k0, "status": EXEMPT, "font": None,
                                "installable": False, "reason": "Word 云字体，不需要安装"})
                    continue
                elif w.get("status") == UNFIXABLE:
                    out.append({"raw": raw_s, "key": k0, "status": UNFIXABLE, "font": None,
                                "installable": False, "reason": "云端标记为无法修复"})
                    continue
            if hit is None:
                out.append({"raw": raw_s, "key": k0, "status": MISSING, "font": None,
                            "installable": False,
                            "reason": "云端还没有，已上报（等别的设备装上）" if k0 in wants
                                      else "云端还没有"})
                continue
            st = str(hit.get("status") or "ok")
            if st == AVAILABLE or st == "ok":
                out.append({"raw": raw_s, "key": k0, "status": AVAILABLE, "font": hit,
                            "installable": True, "reason": "名字对得上，可一键安装"})
            elif st == SUBSET:
                glyphs = int(hit.get("glyphs") or 0)
                out.append({"raw": raw_s, "key": k0, "status": SUBSET, "font": hit,
                            "installable": False,
                            "reason": "只有 %d 个字形（从 PDF 抽的子集），装了可能仍缺字" % glyphs
                                      if glyphs else "只有子集，装了可能仍缺字"})
            else:
                fam = str(hit.get("family") or "别的字体")
                out.append({"raw": raw_s, "key": k0, "status": MISMATCH, "font": hit,
                            "installable": False,
                            "reason": "名字对不上（实为 %s），装上也救不了" % fam})
        return out

    # ── 需求队列（落盘，离线不丢）──────────────────────────────────────
    def load_queue(self) -> dict:
        with self._queue_lock:
            data = _read_json(self.queue_path, {})
            items = data.get("items") if isinstance(data, dict) else None
            return items if isinstance(items, dict) else {}

    def queue_size(self) -> int:
        return len(self.load_queue())

    def enqueue_wants(self, items, file: str = "") -> int:
        """把缺字体写进本地队列；同名 key 合并，只留最后一次上下文。

        items 可以是字体名列表，也可以是 [{'raw','key'}]（key 缺失时现算）。
        返回队列里当前条数。
        """
        if isinstance(items, (str, bytes)):
            items = [items]
        norm = []
        for it in (items or []):
            if isinstance(it, str):
                raw = it.strip()
                norm.append({"raw": raw, "key": _key(raw), "file": file})
            elif isinstance(it, dict):
                raw = str(it.get("raw") or it.get("name") or "").strip()
                key = str(it.get("key") or "").strip() or _key(raw)
                if raw and key:
                    norm.append({"raw": raw, "key": key, "file": str(it.get("file") or file)})
        # 设备侧过滤：坏名/空名/Word 云字体不建需求（设计稿 4.1）
        valid = [x for x in norm if x["key"]]
        if valid:
            try:
                keep = {w["key"] for w in font_check.wants_of([x["raw"] for x in valid])}
                valid = [x for x in valid if x["key"] in keep or _key(x["raw"]) in keep]
            except Exception:
                pass
        with self._queue_lock:
            q = _read_json(self.queue_path, {})
            items_q = q.get("items") if isinstance(q, dict) and isinstance(q.get("items"), dict) else {}
            now = time.strftime("%Y-%m-%d %H:%M:%S")
            for x in valid:
                old = items_q.get(x["key"]) or {}
                items_q[x["key"]] = {
                    "raw": x["raw"], "key": x["key"],
                    "file": x.get("file") or old.get("file") or "",
                    "first_seen": old.get("first_seen") or now,
                    "last_seen": now,
                    "attempts": int(old.get("attempts") or 0),
                    "token": uuid.uuid4().hex,   # 只用于判断 flush 期间有没有又入队
                }
            _write_json(self.queue_path, {"items": items_q, "updated_at": now})
            return len(items_q)

    def flush_wants(self) -> dict:
        """批量提交队列（≤200/次）。成功才删除对应的那份快照。

        失败（离线/403/5xx）**不清队列**，只累加 attempts；下次启动/重连继续补发。
        """
        if not self.configured:
            return {"ok": False, "sent": 0, "remaining": self.queue_size(),
                    "message": "云端未配置"}
        with self._queue_lock:
            q = _read_json(self.queue_path, {})
            items_q = q.get("items") if isinstance(q, dict) and isinstance(q.get("items"), dict) else {}
            keys = list(items_q.keys())[:QUEUE_MAX_ITEMS]
            batch = [dict(items_q[k]) for k in keys]
            # 判据升级后的旧条目（CSS 变量名/坏名）：直接从磁盘删掉，别再发出去
            stale = {b["key"] for b in batch if not _wants_ok(b.get("raw") or b.get("key"))}
            if stale:
                for k in stale:
                    items_q.pop(k, None)
                _write_json(self.queue_path, {"items": items_q,
                                              "updated_at": time.strftime("%Y-%m-%d %H:%M:%S")})
                keys = [k for k in keys if k not in stale]
                batch = [b for b in batch if b["key"] not in stale]
        if not batch:
            return {"ok": True, "sent": 0, "remaining": 0, "status": {}, "newly": []}
        payload = {"client_id": self.client_id,
                   "items": [{"raw": b.get("raw") or b["key"], "key": b["key"],
                              "file": b.get("file") or "", "reason": "missing"}
                             for b in batch]}
        try:
            r = self._request("POST", "/wants", json=payload)
            r.raise_for_status()
            body = r.json() or {}
            if not body.get("success"):
                raise FontCloudError(str(body.get("message") or "上报失败"))
        except (http_requests.RequestException, ValueError, FontCloudError) as e:
            with self._queue_lock:
                q = _read_json(self.queue_path, {})
                items_q = q.get("items") if isinstance(q, dict) and isinstance(q.get("items"), dict) else {}
                for k in keys:
                    if k in items_q:
                        items_q[k]["attempts"] = int(items_q[k].get("attempts") or 0) + 1
                _write_json(self.queue_path, {"items": items_q,
                                              "updated_at": time.strftime("%Y-%m-%d %H:%M:%S")})
            return {"ok": False, "sent": 0, "remaining": len(items_q),
                    "message": _short_err(e)}
        # 成功：只删掉「提交时那一份」没被覆盖的条目
        with self._queue_lock:
            q = _read_json(self.queue_path, {})
            items_q = q.get("items") if isinstance(q, dict) and isinstance(q.get("items"), dict) else {}
            for b in batch:
                cur = items_q.get(b["key"])
                if cur and cur.get("token") == b.get("token"):
                    items_q.pop(b["key"], None)
            _write_json(self.queue_path, {"items": items_q,
                                          "updated_at": time.strftime("%Y-%m-%d %H:%M:%S")})
            remaining = len(items_q)
        return {"ok": True, "sent": len(batch), "remaining": remaining,
                "status": body.get("status") or {}, "newly": body.get("newly") or []}

    def report_wants(self, items, file: str = "", flush: bool = True) -> dict:
        n = self.enqueue_wants(items, file=file)
        res = self.flush_wants() if flush else {"ok": True, "sent": 0}
        res["queued"] = n
        return res

    def schedule_flush(self, delay: float = 60.0) -> None:
        """后台防抖：60 s 内的多次缺失合并成一次上报（设计稿 6.2）。"""
        with self._timer_lock:
            if self._timer is not None:
                self._timer.cancel()
            t = threading.Timer(max(1.0, float(delay)), self._flush_bg)
            t.daemon = True
            self._timer = t
            t.start()

    def _flush_bg(self) -> None:
        with self._timer_lock:
            self._timer = None
        try:
            self.flush_wants()
        except Exception:
            pass

    # ── 下载与校验 ──────────────────────────────────────────────────────
    def download(self, font: dict, dest_dir: str = "") -> str:
        """下载一个字体到临时目录并校验 sha256；不一致抛 FontCloudError 并删文件。"""
        fid = str((font or {}).get("id") or "")
        sha = str((font or {}).get("sha256") or "").lower()
        if not fid or not sha:
            raise FontCloudError("字体条目缺 id/sha256")
        ext = str(font.get("ext") or ".ttf")
        if not ext.startswith("."):
            ext = "." + ext
        d = dest_dir or self.download_dir
        os.makedirs(d, exist_ok=True)
        dest = os.path.join(d, fid + ext)
        tmp = dest + ".part"
        h = hashlib.sha256()
        try:
            r = self._request("GET", "/%s/file" % fid, stream=True)
            if r.status_code == 403:
                raise FontCloudError("token 无效（403）")
            if r.status_code == 404:
                raise FontCloudError("云端已没有这个字体（404）")
            r.raise_for_status()
            with open(tmp, "wb") as f:
                for chunk in r.iter_content(chunk_size=256 * 1024):
                    if not chunk:
                        continue
                    f.write(chunk)
                    h.update(chunk)
        except (http_requests.RequestException, OSError) as e:
            _safe_remove(tmp)
            raise FontCloudError(_short_err(e))
        except FontCloudError:
            _safe_remove(tmp)
            raise
        got = h.hexdigest()
        if got != sha:
            _safe_remove(tmp)
            raise FontCloudError("sha256 不匹配（下载被截断或被篡改）")
        try:
            os.replace(tmp, dest)
        except OSError as e:
            _safe_remove(tmp)
            raise FontCloudError("写入失败：%s" % e)
        return dest

    # ── 上传 / 持有（P0 上传向导用；holds 供 P1）────────────────────────
    def upload(self, path: str, meta: dict) -> dict:
        """上传一个字体文件。meta 需要 sha256/sha256...（字段见设计稿 5.5）。"""
        meta = dict(meta or {})
        fields = {
            "sha256": str(meta.get("sha256") or ""),
            "family": str(meta.get("family") or ""),
            "full_name": str(meta.get("full_name") or ""),
            "ps_name": str(meta.get("ps_name") or ""),
            "aliases": json.dumps(meta.get("aliases") or [], ensure_ascii=False),
            "glyphs": str(int(meta.get("glyphs") or 0)),
            "variable": "1" if meta.get("variable") else "0",
            "status": str(meta.get("status") or "ok"),
            "license": str(meta.get("license") or "unknown"),
            "want_keys": json.dumps(meta.get("want_keys") or [], ensure_ascii=False),
            "source": str(meta.get("source") or "manual"),
        }
        try:
            with open(path, "rb") as f:
                r = self._request("POST", "/upload",
                                  data=fields,
                                  files={"file": (os.path.basename(path), f,
                                                  "application/octet-stream")})
            r.raise_for_status()
            return r.json() or {"success": False, "message": "上传失败"}
        except (http_requests.RequestException, OSError, ValueError) as e:
            return {"success": False, "message": _short_err(e)}

    def holds(self, font_ids) -> dict:
        if not self.configured:
            return {"success": False, "message": "云端未配置"}
        try:
            r = self._request("POST", "/holds", json={"client_id": self.client_id,
                                                      "font_ids": list(font_ids or [])[:500]})
            r.raise_for_status()
            return r.json() or {"success": False}
        except (http_requests.RequestException, ValueError) as e:
            return {"success": False, "message": _short_err(e)}


def held_font_ids(catalog: dict, installed=None) -> list:
    """清单里「本机已经装着」的字体 id 列表（holds 上报用）。

    一个字体只要 family/full_name/ps_name/aliases 里任意一个名字在本机已装，就算持有 ——
    字体名归一仍复用 font_check.is_installed()，这里不另造判据。
    """
    check = installed or font_check.is_installed
    ids = []
    for font in ((catalog or {}).get("fonts") or []):
        if not isinstance(font, dict):
            continue
        fid = str(font.get("id") or "").strip()
        if not fid:
            continue
        names = []
        for key in ("family", "full_name", "ps_name"):
            value = str(font.get(key) or "").strip()
            if value:
                names.append(value)
        names.extend(str(a).strip() for a in (font.get("aliases") or [])
                     if isinstance(a, str) and a.strip())
        try:
            if any(check(name) for name in names):
                ids.append(fid)
        except Exception:
            continue
    return ids


def _short_err(e) -> str:
    """异常 → 一句人话（不包含 URL/query，避免 token 进日志/界面）。"""

    if isinstance(e, FontCloudError):
        return str(e)
    if isinstance(e, http_requests.Timeout):
        return "请求超时"
    if isinstance(e, http_requests.ConnectionError):
        return "连接不上云端（离线）"
    if isinstance(e, http_requests.HTTPError):
        code = getattr(getattr(e, "response", None), "status_code", 0)
        return "云端返回 HTTP %s" % code if code else "云端返回错误"
    return "网络错误"


def _safe_remove(path: str) -> None:
    try:
        os.remove(path)
    except OSError:
        pass


def match_names(names, catalog: dict) -> list:
    """模块级匹配入口（不需要构造客户端、不触网），验收脚本用这个。"""
    return FontCloud("", "").match_names(names, catalog)
