#!/usr/bin/env python
# -*- coding: utf-8 -*-
"""验收：云端字体库 P2（别名学习 / 统计 / 移动端只读清单）。

P2 的四件事里，COS 冷备由 verify_fonts_cos_backup.py 静态盯住，这里覆盖云端接口：

1. `GET /api/fonts/public` 无需 token，只出展示字段（不含 sha256/wants/来源设备）；
2. `admin/update` 可改 aliases：归一为小写、去重、≤8、清空合法；改完 ETag 必变；
3. `admin/bind` 把需求 key 绑到字体：别名追加、需求置 available 并回填 font_id，
   且不碰 status（冒充/子集仍不可一键装）；
4. `admin/stats` 的下载口径必须等于 `font_downloads(ok=1)` 流水，按天补齐、窗口可夹。

怎么跑：`python other/tests/verify_font_cloud_p2.py`（退出码 0 = 全绿）。
字体库落临时目录（HN_FONTS_DIR），不碰真实库；反复跑不留垃圾。
"""
import io
import json
import os
import sqlite3
import sys
import tempfile
from datetime import datetime, timedelta

sys.stdout = io.TextIOWrapper(sys.stdout.buffer, encoding="utf-8", errors="replace",
                              line_buffering=True)

REPO = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
BACKEND = os.path.join(REPO, "mobile_apps", "printer-backend")
sys.path.insert(0, BACKEND)
os.chdir(BACKEND)

TOKEN = "test-token"
PASSED = 0
FAILED = []


def check(name, cond, detail=""):
    global PASSED
    if cond:
        PASSED += 1
        print(f"  ✅ {name}")
    else:
        FAILED.append(name)
        print(f"  ❌ {name}" + (f"  → {detail}" if detail else ""))
    return bool(cond)


def main():
    tmp_dir = tempfile.mkdtemp(prefix="hn_fonts_p2_")
    os.environ["HN_FONTS_DIR"] = tmp_dir
    os.environ.pop("HN_CONFIG_PATH", None)

    import app as backend  # noqa: E402

    backend.DATABASE = os.path.join(tmp_dir, "orders.db")
    backend.USER_DATABASE = os.path.join(tmp_dir, "users.db")
    backend.PRINTER_TOKEN = TOKEN
    backend.PRINTER_TOKEN_PREV = None
    assert backend.init_fonts_db() is True
    client = backend.app.test_client()
    auth = {"X-Printer-Token": TOKEN}
    now = datetime.now()
    today = now.strftime("%Y-%m-%d")
    yesterday = (now - timedelta(days=1)).strftime("%Y-%m-%d")

    conn = sqlite3.connect(backend.FONTS_DB, timeout=30)
    conn.row_factory = sqlite3.Row
    try:
        conn.execute(
            "INSERT INTO fonts (id, sha256, size, ext, family, full_name, ps_name,"
            " aliases, status, glyphs, variable, license, source_kind, source_client_id,"
            " created_at, download_count) VALUES (?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?)",
            ("f_testp2", "a" * 64, 1234, ".ttf", "测试字体", "测试字体 Regular",
             "TestFont-Regular", json.dumps(["alias.one"], ensure_ascii=False), "ok",
             3000, 0, "unknown", "seed", None, today + " 09:00:00", 2))
        conn.execute(
            "INSERT INTO font_wants (key, raw, raws, status, font_id, note, first_seen,"
            " last_seen, request_count, device_count) VALUES (?,?,?,?,?,?,?,?,?,?)",
            ("needs.bind", "需要绑定的字体", json.dumps(["需要绑定的字体"]), "wanted",
             None, None, today, today, 3, 2))
        conn.execute(
            "INSERT INTO font_wants (key, raw, raws, status, font_id, note, first_seen,"
            " last_seen, request_count, device_count) VALUES (?,?,?,?,?,?,?,?,?,?)",
            ("other.want", "另一个字体", json.dumps(["另一个字体"]), "wanted",
             None, None, today, today, 1, 1))
        rows = [
            (None, "f_testp2", "dev-a", today + " 10:00:00", 1),
            (None, "f_testp2", "dev-a", today + " 11:00:00", 1),
            (None, "f_testp2", "dev-b", yesterday + " 11:00:00", 1),
            (None, "f_testp2", "dev-a", (now - timedelta(days=100)).strftime("%Y-%m-%d")
             + " 11:00:00", 1),
            (None, "f_testp2", "dev-c", today + " 12:00:00", 0),
        ]
        conn.executemany(
            "INSERT INTO font_downloads (id, font_id, client_id, at, ok)"
            " VALUES (?,?,?,?,?)", rows)
        conn.commit()
    finally:
        conn.close()

    print("\n[1] /api/fonts/public 无需 token，只出展示字段")
    r = client.get("/api/fonts/public")
    body = r.get_json() or {}
    check("无 token HTTP 200 且 success=True",
          r.status_code == 200 and body.get("success") is True, f"status={r.status_code}")
    fonts = body.get("fonts") or []
    check("返回字体清单", len(fonts) == 1 and fonts[0].get("family") == "测试字体",
          str(fonts)[:200])
    item = fonts[0] if fonts else {}
    check("含大小/状态/下载数", item.get("size") == 1234 and item.get("status") == "ok"
          and item.get("download_count") == 2, str(item)[:200])
    check("aliases 已解析成数组", isinstance(item.get("aliases"), list), str(item.get("aliases")))
    for hidden in ("sha256", "source_client_id", "wants", "sha"):
        check(f"不暴露 {hidden}", hidden not in item and hidden not in body,
              f"item keys={sorted(item)}")
    check("counts 汇总齐全",
          (body.get("counts") or {}).get("fonts") == 1
          and (body.get("counts") or {}).get("downloads") == 2, str(body.get("counts")))

    print("\n[2] admin/update 别名归一与形状校验")
    r = client.get("/api/fonts/catalog", headers=auth)
    etag_before = (r.get_json() or {}).get("etag")
    r = client.post("/api/fonts/admin/update", headers=auth,
                    json={"id": "f_testp2", "aliases": ["Alias.Two", "alias.two",
                                                        " 别名三 ", ""]})
    body = r.get_json() or {}
    check("合法别名保存成功", body.get("success") is True, json.dumps(body)[:200])
    check("归一为小写、去重、去空白",
          (body.get("font") or {}).get("aliases") == ["alias.two", "别名三"],
          str((body.get("font") or {}).get("aliases")))
    r = client.post("/api/fonts/admin/update", headers=auth,
                    json={"id": "f_testp2", "aliases": [f"a{i}" for i in range(9)]})
    check("超过 8 个别名被拒", (r.get_json() or {}).get("success") is False,
          json.dumps(r.get_json())[:200])
    r = client.post("/api/fonts/admin/update", headers=auth,
                    json={"id": "f_testp2", "aliases": ["坏 名字"]})
    check("含空格的别名被拒", (r.get_json() or {}).get("success") is False,
          json.dumps(r.get_json())[:200])
    r = client.post("/api/fonts/admin/update", headers=auth,
                    json={"id": "f_testp2", "aliases": "not-a-list"})
    check("非数组被拒", (r.get_json() or {}).get("success") is False,
          json.dumps(r.get_json())[:200])
    r = client.get("/api/fonts/catalog", headers=auth)
    etag_after = (r.get_json() or {}).get("etag")
    check("改别名后 ETag 变化", etag_before and etag_after and etag_before != etag_after,
          f"{etag_before} -> {etag_after}")

    print("\n[3] admin/bind 需求绑定到字体")
    r = client.post("/api/fonts/admin/bind", headers=auth,
                    json={"key": "needs.bind", "font_id": "f_testp2"})
    body = r.get_json() or {}
    check("绑定成功", body.get("success") is True, json.dumps(body)[:200])
    check("别名已追加", "needs.bind" in (body.get("aliases") or []),
          str(body.get("aliases")))
    check("需求行数更新 1 条", body.get("wants_updated") == 1, str(body.get("wants_updated")))
    conn = sqlite3.connect(backend.FONTS_DB, timeout=30)
    conn.row_factory = sqlite3.Row
    try:
        want = conn.execute("SELECT status, font_id FROM font_wants WHERE key = ?",
                            ("needs.bind",)).fetchone()
        font = conn.execute("SELECT aliases, status FROM fonts WHERE id = ?",
                            ("f_testp2",)).fetchone()
        aliases = json.loads(font["aliases"])
    finally:
        conn.close()
    check("需求置 available 且回填 font_id",
          want is not None and want["status"] == "available"
          and want["font_id"] == "f_testp2", str(dict(want) if want else None))
    check("绑定不改字体 status（冒充/子集仍不可装）", font["status"] == "ok", font["status"])
    check("别名落库含 key", "needs.bind" in aliases, str(aliases))
    r = client.post("/api/fonts/admin/bind", headers=auth,
                    json={"key": "no.such.want", "font_id": "f_testp2"})
    check("不存在的需求仍 success=True 但 updated=0",
          (r.get_json() or {}).get("success") is True
          and (r.get_json() or {}).get("wants_updated") == 0, json.dumps(r.get_json())[:200])
    r = client.post("/api/fonts/admin/bind", headers=auth,
                    json={"key": "needs.bind", "font_id": "f_nope"})
    check("不存在的字体被拒", (r.get_json() or {}).get("success") is False,
          json.dumps(r.get_json())[:200])

    print("\n[4] admin/stats 下载口径 == font_downloads(ok=1)")
    r = client.get("/api/fonts/admin/stats?days=2", headers=auth)
    body = r.get_json() or {}
    check("stats success=True", body.get("success") is True, json.dumps(body)[:200])
    check("days 回显 2", body.get("days") == 2, str(body.get("days")))
    by_day = (body.get("downloads") or {}).get("by_day") or []
    check("按天补齐 2 天", len(by_day) == 2, str(by_day))
    check("今天 2 次、昨天 1 次",
          {d["date"]: d["count"] for d in by_day}.get(today) == 2
          and {d["date"]: d["count"] for d in by_day}.get(yesterday) == 1, str(by_day))
    check("窗口内合计 3（不含 100 天前与失败下载）",
          (body.get("downloads") or {}).get("total") == 3,
          str((body.get("downloads") or {}).get("total")))
    by_font = ((body.get("downloads") or {}).get("by_font") or [])
    check("按字体聚合命中", len(by_font) == 1 and by_font[0]["count"] == 3, str(by_font))
    by_device = ((body.get("downloads") or {}).get("by_device") or [])
    check("按设备聚合（dev-a 2 / dev-b 1）",
          {d["client_id"]: d["count"] for d in by_device}.get("dev-a") == 2
          and {d["client_id"]: d["count"] for d in by_device}.get("dev-b") == 1,
          str(by_device))
    wants = (body.get("wants") or {}).get("by_status") or {}
    check("需求状态计数（available 1 / wanted 1）",
          wants.get("available") == 1 and wants.get("wanted") == 1, str(wants))
    library = body.get("library") or {}
    check("库总览（1 个字体 / 全量下载 4）",
          library.get("fonts") == 1 and library.get("downloads") == 4, str(library))
    r = client.get("/api/fonts/admin/stats?days=0", headers=auth)
    check("days=0 夹到 1", (r.get_json() or {}).get("days") == 1,
          str((r.get_json() or {}).get("days")))
    r = client.get("/api/fonts/admin/stats?days=9999", headers=auth)
    check("days=9999 夹到 365", (r.get_json() or {}).get("days") == 365,
          str((r.get_json() or {}).get("days")))

    print("\n[5] 管理端点仍需 admin token")
    for path in ("/api/fonts/admin/stats", "/api/fonts/admin/list"):
        r = client.get(path)
        check(f"{path} 无 token 403", r.status_code == 403, f"status={r.status_code}")
    r = client.post("/api/fonts/admin/bind", json={"key": "needs.bind",
                                                   "font_id": "f_testp2"})
    check("bind 无 token 403", r.status_code == 403, f"status={r.status_code}")
    r = client.post("/api/fonts/admin/update", json={"id": "f_testp2", "license": "ofl"})
    check("update 无 token 403", r.status_code == 403, f"status={r.status_code}")

    print(f"\nPASSED={PASSED} FAILED={len(FAILED)}")
    if FAILED:
        for name in FAILED:
            print(f"  - {name}")
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
