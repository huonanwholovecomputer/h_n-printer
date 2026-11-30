# -*- coding: utf-8 -*-
"""钉住「云端字体库离线可用、需求不丢」（2026-11-29 设计稿 6.2 / 9 / 11）。

断网不是异常场景，是常态（现场经常没网/后端重启）。字体库必须做到：
  ① 断网 catalog() 不抛异常：没有缓存 → source=none；有缓存 → source=stale；
  ② 缺字体先落盘再发（%APPDATA% 下 font_cloud_queue.json），进程退出重进还在；
  ③ 同名 key 合并，不因反复加文件把队列撑大；
  ④ 恢复联网后一次批量发完，成功才删；失败保留并 attempts+1；
  ⑤ 发过一次就删干净，第二次 flush 不能重复上报（服务端会按 key 幂等，
     但客户端也不能靠它兜底 —— 重复上报会把 device_count 刷成假的）；
  ⑥ 坏名（黑体;黑体）与 Word 云字体（Aptos）绝对不进队列。

本脚本注入假 session，不联网、不出纸。
"""
from __future__ import annotations

import io
import json
import os
import sys
import tempfile
import time

sys.stdout = io.TextIOWrapper(sys.stdout.buffer, encoding="utf-8", errors="replace",
                              line_buffering=True)

REPO = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
LOCAL_TOOL = os.path.join(REPO, "local_print_tool")
sys.path.insert(0, LOCAL_TOOL)

_SANDBOX = tempfile.mkdtemp(prefix="hn_font_cloud_offline_")
os.environ["APPDATA"] = _SANDBOX
os.environ.setdefault("QT_QPA_PLATFORM", "offscreen")

import requests  # noqa: E402

import font_cloud  # noqa: E402

FAILED: list[str] = []
PASSED = 0


def check(name: str, cond: bool, detail: str = "") -> None:
    global PASSED
    if cond:
        PASSED += 1
    else:
        FAILED.append(name + (("  ← " + detail) if detail else ""))
        print("FAILED:", name, detail, flush=True)


class OfflineSession:
    def __init__(self):
        self.calls = 0

    def request(self, *a, **kw):
        self.calls += 1
        raise requests.ConnectionError("simulated offline")


class FakeResponse:
    def __init__(self, status_code=200, body=None):
        self.status_code = status_code
        self._body = body if body is not None else {}
        self.headers = {}

    def json(self):
        return self._body

    def raise_for_status(self):
        if self.status_code >= 400:
            raise requests.HTTPError("HTTP %d" % self.status_code)

    def iter_content(self, chunk_size=65536):
        yield b""


class OnlineSession:
    def __init__(self, catalog=None, wants_body=None):
        self.calls = []
        self.catalog = catalog or {"success": True, "etag": "e1", "fonts": [], "wants": [],
                                   "counts": {}}
        self.wants_body = wants_body or {"success": True, "status": {}, "newly": []}

    def request(self, method, url, **kw):
        self.calls.append((method, url, kw))
        if url.endswith("/catalog"):
            return FakeResponse(200, self.catalog)
        if url.endswith("/wants"):
            return FakeResponse(200, self.wants_body)
        return FakeResponse(200, {"success": True})


CACHE = os.path.join(_SANDBOX, "catalog.json")
QUEUE = os.path.join(_SANDBOX, "queue.json")

# ① 断网、无缓存：不抛异常，source=none
off = OfflineSession()
fc = font_cloud.FontCloud("https://example.invalid", "tok", "cli-1",
                          cache_path=CACHE, queue_path=QUEUE, session=off)
cat = fc.catalog(force=True)
check("离线：catalog 不抛异常", isinstance(cat, dict))
check("离线：无缓存 → source=none", cat.get("source") == "none", str(cat))
check("离线：未配置地址也算优雅降级",
      font_cloud.FontCloud("", "", "cli-1", cache_path=CACHE, queue_path=QUEUE,
                           session=off).catalog(force=True).get("source") == "none")

# ② 缺字体入队：坏名/Aptos 被过滤，落盘
n = fc.enqueue_wants(["华文行楷", "黑体;黑体", "Aptos", "方正书宋_GBK",
                      "var(--typography-fontFamily-hea"])
check("入队：只留正常缺失名（2 条）", n == 2, "n=%d" % n)
check("入队：队列文件已落盘", os.path.exists(QUEUE))
q = json.load(open(QUEUE, encoding="utf-8"))
keys = set((q.get("items") or {}).keys())
check("入队：坏名/Aptos 不进队列",
      not any(k in ("黑体;黑体", "aptos") for k in keys), str(keys))
check("入队：网页 CSS 变量名不进队列",
      not any("var(--" in k for k in keys), str(keys))
check("入队：两个正常 key 都在", len(keys) == 2, str(keys))
check("入队：条目带 token 快照", all((v or {}).get("token") for v in (q["items"]).values()))

# ③ 重复入队合并，不撑大
n = fc.enqueue_wants(["华文行楷", "方正书宋_GBK"], file="a.docx")
check("入队：同名合并后仍是 2 条", n == 2 and fc.queue_size() == 2)
check("入队：file 上下文被更新",
      any((v or {}).get("file") == "a.docx" for v in fc.load_queue().values()))

# ④ 断网 flush：失败但保留，attempts+1，消息里不出现 token
res = fc.flush_wants()
check("flush：离线不成功", not res.get("ok"), str(res))
check("flush：离线仍保留 2 条", res.get("remaining") == 2 and fc.queue_size() == 2, str(res))
check("flush：离线给 attempts +1",
      all(int((v or {}).get("attempts") or 0) == 1 for v in fc.load_queue().values()),
      str(fc.load_queue()))
check("flush：错误文案不含 token", "tok" not in json.dumps(res, ensure_ascii=False),
      str(res))

# ⑤ 进程退出重进：同一份路径还能读到队列（不依赖内存）
fc2 = font_cloud.FontCloud("https://example.invalid", "tok", "cli-1",
                           cache_path=CACHE, queue_path=QUEUE, session=OfflineSession())
check("重启：队列还在（2 条）", fc2.queue_size() == 2, str(fc2.load_queue()))
check("重启：first_seen 保留", all((v or {}).get("first_seen") for v in fc2.load_queue().values()))

# ⑥ 恢复联网：一次批量发完、成功才删、第二次不重复
# 先塞一条旧版本留下的 CSS 变量条目：判据升级后它必须被就地清掉，不能再发给云端。
_q = json.load(open(QUEUE, encoding="utf-8"))
_q["items"]["var(--typography-fontfamily-hea"] = {
    "raw": "var(--typography-fontFamily-hea", "key": "var(--typography-fontfamily-hea",
    "file": "", "token": "old-entry"}
json.dump(_q, open(QUEUE, "w", encoding="utf-8"), ensure_ascii=False)
check("旧队列：脏条目已塞进去（用于验证清理）", fc.queue_size() == 3, str(fc.load_queue()))
online = OnlineSession(wants_body={"success": True,
                                   "status": {"华文行楷": "available", "方正书宋_gbk": "wanted"},
                                   "newly": ["华文行楷"]})
fc3 = font_cloud.FontCloud("https://example.invalid", "tok", "cli-1",
                           cache_path=CACHE, queue_path=QUEUE, session=online)
res = fc3.flush_wants()
check("联网：flush 成功", res.get("ok"), str(res))
check("联网：一次发完 2 条", res.get("sent") == 2, str(res))
check("联网：成功后队列清空", res.get("remaining") == 0 and fc3.queue_size() == 0, str(res))
wants_calls = [c for c in online.calls if c[1].endswith("/wants")]
check("联网：只发了一次 /wants", len(wants_calls) == 1, str(online.calls))
payload = (wants_calls[0][2].get("json") or {}) if wants_calls else {}
check("联网：payload 带 client_id 与 ≤200 条",
      payload.get("client_id") == "cli-1" and len(payload.get("items") or []) == 2,
      str(payload))
check("联网：旧队列里的 CSS 变量条目没有发出去",
      not any("var(--" in str(it.get("key") or "")
              for it in (payload.get("items") or [])), str(payload))
check("联网：脏条目已被就地清掉", fc3.queue_size() == 0, str(fc3.load_queue()))
check("联网：items 字段齐全",
      all(set(("raw", "key", "file", "reason")) <= set(it) for it in payload.get("items") or []),
      str(payload))
res2 = fc3.flush_wants()
check("联网：第二次 flush 不重复上报",
      res2.get("sent") == 0 and len([c for c in online.calls if c[1].endswith("/wants")]) == 1,
      str(res2))

# ⑦ 清单缓存：联网成功写缓存；断网时给 stale + fonts，不抛
_cat = {"success": True, "etag": "e2",
        "fonts": [{"id": "f1", "family": "华文行楷", "aliases": ["stxingkai"],
                   "status": "ok", "size": 12 * 1024 * 1024, "ext": ".ttf",
                   "sha256": "0" * 64}],
        "wants": [], "counts": {"fonts": 1}}
CACHE2 = os.path.join(_SANDBOX, "catalog2.json")
fc4 = font_cloud.FontCloud("https://example.invalid", "tok", "cli-1",
                           cache_path=CACHE2, queue_path=QUEUE,
                           session=OnlineSession(catalog=_cat))
ok = fc4.catalog(force=True)
check("清单：联网写缓存并标 source=network",
      ok.get("source") == "network" and os.path.exists(CACHE2), str(ok))
fc5 = font_cloud.FontCloud("https://example.invalid", "tok", "cli-1",
                           cache_path=CACHE2, queue_path=QUEUE, session=OfflineSession())
stale = fc5.catalog(force=True)
check("清单：断网用旧缓存 → source=stale",
      stale.get("source") == "stale" and len(stale.get("fonts") or []) == 1, str(stale))
check("清单：stale 时 cached_catalog 仍能匹配",
      fc5.match_names(["华文行楷"], stale)[0]["installable"])

# ⑧ 状态栏一次性提示：只报「比上次多出来的」，首次运行不刷屏
STATE = os.path.join(_SANDBOX, "state.json")


def _write_cache(path, fonts):
    with open(path, "w", encoding="utf-8") as f:
        json.dump({"fetched_at": time.time(), "etag": "e3",
                   "catalog": {"etag": "e3", "fonts": fonts, "wants": [], "counts": {}}}, f)


_write_cache(CACHE2, [{"id": "f1", "family": "华文行楷", "status": "ok"}])
fc6 = font_cloud.FontCloud("https://example.invalid", "tok", "cli-1",
                           cache_path=CACHE2, queue_path=QUEUE, state_path=STATE,
                           session=OfflineSession())
check("提示：首次运行不提示（避免 22 个种子字体刷屏）", fc6.new_fonts_notice() == "")
check("提示：首次运行也把已见 id 落盘", os.path.exists(STATE))
_write_cache(CACHE2, [{"id": "f1", "family": "华文行楷", "status": "ok"},
                      {"id": "f2", "family": "思源黑体", "status": "ok"}])
fc7 = font_cloud.FontCloud("https://example.invalid", "tok", "cli-1",
                           cache_path=CACHE2, queue_path=QUEUE, state_path=STATE,
                           session=OfflineSession())
msg = fc7.new_fonts_notice()
check("提示：新增 1 个 → 文案带族名且是单数措辞",
      "思源黑体" in msg and "新增字体" in msg, msg)
check("提示：同一次新增只说一次", fc7.new_fonts_notice() == "")

print()
print("PASSED =", PASSED, " FAILED =", len(FAILED))
if FAILED:
    for f in FAILED:
        print(" -", f)
    sys.exit(1)
sys.exit(0)
