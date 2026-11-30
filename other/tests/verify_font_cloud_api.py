#!/usr/bin/env python
# -*- coding: utf-8 -*-
"""验收：云端字体库后端 P0（/api/fonts/*）。

覆盖用户验收清单的 8 条：无 token 拒绝、ETag/304、wants 幂等与计数、上传/去重、
32MB 上限、magic 与 aliases 校验、下载鉴权与哈希、别名命中后 available。

怎么跑：`python other/tests/verify_font_cloud_api.py`（退出码 0 = 全绿）。
不碰真实订单库（只调字体端点），字体库落在临时目录，跑完删掉 —— 反复跑不会留下垃圾。

为什么不 copytree 一份后端：这些端点只用 fonts.db + files/（路径由 HN_FONTS_DIR 决定），
在 import 之前把环境变量指到临时目录即可，比复制整个后端快得多。
"""
import hashlib
import io
import json
import os
import shutil
import sqlite3
import struct
import sys
import tempfile

sys.stdout = io.TextIOWrapper(sys.stdout.buffer, encoding="utf-8", errors="replace",
                              line_buffering=True)

REPO = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
BACKEND = os.path.join(REPO, "mobile_apps", "printer-backend")
sys.path.insert(0, BACKEND)
os.chdir(BACKEND)

TOKEN = "test-token"
CLIENT_ID = "verify-device-001"
PASSED = 0
FAILED = []


def check(name, cond, detail=""):
    """一条判据：打印 ✅/❌，失败登记进 FAILED（结尾统一非零退出）。"""
    global PASSED
    if cond:
        PASSED += 1
        print(f"  ✅ {name}")
    else:
        FAILED.append(name)
        print(f"  ❌ {name}" + (f"  → {detail}" if detail else ""))
    return bool(cond)


def _build_ttf(family="Verify Font Test", full_name="Verify Font Test Regular",
               ps_name="VerifyFontTest-Regular"):
    """手工拼一个极小 sfnt：12 字节头 + 1 条表目录(name) + 最小 name 表（nameID 1/4/6）。

    为什么要自己拼：仓库里没有任何 TTF 生成器（grep `_make_ttf`/`OTTO`/`sfnt` 无结果），
    而后端上传校验要真的解析 name 表拿族名，随便塞字节过不了 e 步。
    """
    names = {1: family, 4: full_name, 6: ps_name}
    records, strings = [], b""
    for name_id in sorted(names):
        data = names[name_id].encode("utf-16-be")
        records.append((3, 1, 0x409, name_id, len(data), len(strings)))
        strings += data
    count = len(records)
    string_offset = 6 + count * 12
    name_table = struct.pack(">HHH", 0, count, string_offset)
    for platform, encoding, language, name_id, length, offset in records:
        name_table += struct.pack(">HHHHHH", platform, encoding, language, name_id,
                                  length, offset)
    name_table += strings
    num_tables = 1
    table_offset = 12 + 16 * num_tables
    payload = struct.pack(">IHHHH", 0x00010000, num_tables, 16, 0, 0)
    payload += b"name" + struct.pack(">III", 0, table_offset, len(name_table))
    payload += name_table
    return payload + b"\x00" * ((4 - len(payload) % 4) % 4)


def _db(path):
    conn = sqlite3.connect(path, timeout=30)
    conn.row_factory = sqlite3.Row
    return conn


def _files_on_disk(files_dir):
    try:
        return sorted(n for n in os.listdir(files_dir) if not n.endswith(".part"))
    except OSError:
        return []


def main():
    tmp_dir = tempfile.mkdtemp(prefix="hn_fonts_verify_")
    # import app 之前指走字体库目录：模块级 FONTS_* 常量在 import 那一刻求值
    os.environ["HN_FONTS_DIR"] = tmp_dir
    os.environ.pop("HN_CONFIG_PATH", None)

    import app as backend  # noqa: E402 —— 必须等 HN_FONTS_DIR 设好再 import

    try:
        # 订单库也指到临时目录：本脚本不该碰任何真实数据（万一某个共用函数被调到）
        backend.DATABASE = os.path.join(tmp_dir, "orders.db")
        backend.USER_DATABASE = os.path.join(tmp_dir, "users.db")
        backend.PRINTER_TOKEN = TOKEN
        backend.PRINTER_TOKEN_PREV = None
        assert backend.FONTS_DIR == tmp_dir, f"HN_FONTS_DIR 未生效: {backend.FONTS_DIR}"
        assert backend.init_fonts_db() is True
        client = backend.app.test_client()
        auth = {"X-Printer-Token": TOKEN}
        dev = {"X-Printer-Token": TOKEN, "X-Client-Id": CLIENT_ID}

        print("\n[1] /api/fonts/catalog 鉴权与 ETag")
        r = client.get("/api/fonts/catalog")
        body = r.get_json() or {}
        check("无 token 返回 HTTP 200", r.status_code == 200, f"status={r.status_code}")
        check("无 token success=False", body.get("success") is False,
              json.dumps(body, ensure_ascii=False)[:160])
        r = client.get("/api/fonts/catalog", headers=auth)
        body = r.get_json() or {}
        etag = body.get("etag") or ""
        check("有 token success=True", r.status_code == 200 and body.get("success") is True,
              f"status={r.status_code}")
        check("ETag 非空", bool(etag), str(body)[:160])
        check("空库 counts.fonts == 0", (body.get("counts") or {}).get("fonts") == 0,
              str(body.get("counts")))

        print("\n[2] 同一 ETag → 304")
        r = client.get("/api/fonts/catalog",
                       headers={**auth, "If-None-Match": '"%s"' % etag})
        check("If-None-Match 命中返回 304", r.status_code == 304, f"status={r.status_code}")
        check("304 无 body", not (r.get_data() or b""), f"len={len(r.get_data() or b'')}")
        r = client.get("/api/fonts/catalog?if_none_match=%s" % etag, headers=auth)
        check("query if_none_match 等价", r.status_code == 304, f"status={r.status_code}")

        print("\n[3] /api/fonts/wants 幂等与设备计数")
        key_missing = "missing.font.key"
        payload = {"client_id": CLIENT_ID,
                   "items": [{"raw": "缺失字体 A", "key": key_missing, "file": "a.pdf",
                              "reason": "page1"}]}
        r1 = client.post("/api/fonts/wants", json=payload, headers=dev)
        first = r1.get_json() or {}
        r2 = client.post("/api/fonts/wants", json=payload, headers=dev)
        second = r2.get_json() or {}
        check("两次上报都 success=True",
              first.get("success") is True and second.get("success") is True,
              f"{first.get('message')} / {second.get('message')}")
        check("首次出现在 newly", key_missing in (first.get("newly") or []),
              str(first.get("newly")))
        check("第二次不再报 newly", key_missing not in (second.get("newly") or []),
              str(second.get("newly")))
        conn = _db(backend.FONTS_DB)
        try:
            rows = conn.execute("SELECT * FROM font_wants WHERE key = ?",
                                (key_missing,)).fetchall()
            row = rows[0] if rows else None
        finally:
            conn.close()
        check("font_wants 只有 1 行", len(rows) == 1, f"rows={len(rows)}")
        check("request_count == 2", row is not None and row["request_count"] == 2,
              str(row["request_count"] if row else None))
        check("device_count == 1", row is not None and row["device_count"] == 1,
              str(row["device_count"] if row else None))
        check("新 key 状态为 wanted", row is not None and row["status"] == "wanted",
              str(row["status"] if row else None))

        print("\n[4] /api/fonts/upload 合法字体 + 去重")
        ttf = _build_ttf()
        digest = hashlib.sha256(ttf).hexdigest()

        def _form_for(blob, filename="café字体.ttf", **over):
            """每次上传都要一份新的 BytesIO：werkzeug 会在请求结束时关掉传进来的流。"""
            data = {
                "file": (io.BytesIO(blob), filename),
                "sha256": hashlib.sha256(blob).hexdigest(),
                "family": "verify font test",
                "full_name": "Verify Font Test Regular",
                "ps_name": "VerifyFontTest-Regular",
                "aliases": json.dumps(["verify.alias.one", "verify.alias.two", "中文别名"]),
                "glyphs": "3",
                "variable": "0",
                "status": "ok",
                "license": "OFL",
                "want_keys": json.dumps([key_missing]),
                "source": "manual",
            }
            data.update(over)
            return data

        form = _form_for(ttf)
        r = client.post("/api/fonts/upload", data=form, headers=dev,
                        content_type="multipart/form-data")
        up = r.get_json() or {}
        check("上传 success=True", r.status_code == 200 and up.get("success") is True,
              json.dumps(up, ensure_ascii=False)[:200])
        check("首次上传 dedup=False", up.get("dedup") is False, str(up.get("dedup")))
        font_id = up.get("id") or ""
        check("返回 id 非空", bool(font_id), str(font_id))
        check("want_keys 关联进 linked", key_missing in (up.get("linked") or []),
              str(up.get("linked")))
        conn = _db(backend.FONTS_DB)
        try:
            n_fonts = conn.execute("SELECT COUNT(*) AS n FROM fonts").fetchone()["n"]
            frow = conn.execute("SELECT * FROM fonts WHERE id = ?", (font_id,)).fetchone()
        finally:
            conn.close()
        check("fonts 表 1 行", n_fonts == 1, f"n={n_fonts}")
        check("中文别名被接受并原样入库",
              frow is not None and "中文别名" in (frow["aliases"] or ""),
              str(frow["aliases"] if frow else None))
        check("sha256 落库正确", frow is not None and frow["sha256"] == digest,
              str(frow["sha256"] if frow else None))
        check("files/ 下 1 个文件", len(_files_on_disk(backend.FONTS_FILES_DIR)) == 1,
              str(_files_on_disk(backend.FONTS_FILES_DIR)))
        # 同 sha 再传一次：不写新文件、不新增行
        r = client.post("/api/fonts/upload", data=_form_for(ttf), headers=dev,
                        content_type="multipart/form-data")
        up2 = r.get_json() or {}
        check("重传 dedup=True", up2.get("dedup") is True, str(up2.get("dedup")))
        check("重传 id 相同", up2.get("id") == font_id, f"{up2.get('id')} vs {font_id}")
        conn = _db(backend.FONTS_DB)
        try:
            n_fonts2 = conn.execute("SELECT COUNT(*) AS n FROM fonts").fetchone()["n"]
        finally:
            conn.close()
        check("重传后 fonts 仍 1 行", n_fonts2 == 1, f"n={n_fonts2}")
        check("重传后 files/ 仍 1 个文件", len(_files_on_disk(backend.FONTS_FILES_DIR)) == 1,
              str(_files_on_disk(backend.FONTS_FILES_DIR)))

        print("\n[5] 超过 32MB 拒绝")
        big = b"\x00\x01\x00\x00" + b"\x00" * (33 * 1024 * 1024)
        r = client.post("/api/fonts/upload",
                        data={"file": (io.BytesIO(big), "big.ttf"),
                              "sha256": hashlib.sha256(big).hexdigest()},
                        headers=dev, content_type="multipart/form-data")
        out = r.get_json() or {}
        check("33MB 上传 success=False", r.status_code == 200 and out.get("success") is False,
              f"status={r.status_code} body={json.dumps(out, ensure_ascii=False)[:120]}")
        check("33MB 提示提到 32MB", "32MB" in str(out.get("message") or ""),
              str(out.get("message")))

        print("\n[6] magic 与 aliases 校验")
        r = client.post("/api/fonts/upload",
                        data={"file": (io.BytesIO(b"XXXX" + b"\x00" * 64), "bad.ttf")},
                        headers=dev, content_type="multipart/form-data")
        out = r.get_json() or {}
        check("坏 magic 被拒", out.get("success") is False,
              json.dumps(out, ensure_ascii=False)[:120])
        bad_alias_cases = [
            ("大写别名", json.dumps(["BadAlias"])),
            ("9 个别名", json.dumps(["a%d" % i for i in range(9)])),
            ("非 JSON", "not-json"),
        ]
        for label, alias_json in bad_alias_cases:
            ttf2 = _build_ttf(family="Bad Alias %s" % label, full_name="Bad Alias " + label,
                              ps_name="BadAlias-" + str(abs(hash(label)) % 9999))
            form2 = _form_for(ttf2, "bad-alias.ttf", aliases=alias_json,
                              want_keys="[]", family="bad alias",
                              full_name="Bad Alias")
            r = client.post("/api/fonts/upload", data=form2, headers=dev,
                            content_type="multipart/form-data")
            out = r.get_json() or {}
            check("%s 被拒" % label, out.get("success") is False,
                  json.dumps(out, ensure_ascii=False)[:120])
        conn = _db(backend.FONTS_DB)
        try:
            n_after = conn.execute("SELECT COUNT(*) AS n FROM fonts").fetchone()["n"]
        finally:
            conn.close()
        check("被拒的请求没写库（仍 1 行）", n_after == 1, f"n={n_after}")

        print("\n[7] /api/fonts/<id>/file 鉴权与哈希")
        r = client.get(f"/api/fonts/{font_id}/file")
        check("无 token 返回 403", r.status_code == 403, f"status={r.status_code}")
        r = client.get(f"/api/fonts/{font_id}/file", headers=dev)
        data = r.get_data() or b""
        check("有 token 返回 200", r.status_code == 200, f"status={r.status_code}")
        check("body sha256 与上传一致",
              hashlib.sha256(data).hexdigest() == digest,
              hashlib.sha256(data).hexdigest()[:16])
        check("X-Font-Sha256 头正确", r.headers.get("X-Font-Sha256") == digest,
              str(r.headers.get("X-Font-Sha256"))[:16])
        check("Content-Disposition 是 attachment",
              "attachment" in (r.headers.get("Content-Disposition") or ""),
              str(r.headers.get("Content-Disposition"))[:120])
        check("Accept-Ranges: bytes", r.headers.get("Accept-Ranges") == "bytes",
              str(r.headers.get("Accept-Ranges")))
        check("Content-Length 等于文件长度",
              r.headers.get("Content-Length") == str(len(ttf)),
              f"{r.headers.get('Content-Length')} vs {len(ttf)}")
        check("不存在的 id 返回 404",
              client.get("/api/fonts/f_deadbeefdeadbeef/file",
                         headers=dev).status_code == 404)
        conn = _db(backend.FONTS_DB)
        try:
            frow = conn.execute("SELECT download_count FROM fonts WHERE id = ?",
                                (font_id,)).fetchone()
            n_dl = conn.execute("SELECT COUNT(*) AS n FROM font_downloads"
                                " WHERE font_id = ? AND ok = 1",
                                (font_id,)).fetchone()["n"]
        finally:
            conn.close()
        check("download_count 已 +1", frow is not None and frow["download_count"] >= 1,
              str(frow["download_count"] if frow else None))
        check("font_downloads 有记录", n_dl >= 1, f"n={n_dl}")

        print("\n[8] 别名命中 → available")
        r = client.post("/api/fonts/wants",
                        json={"client_id": CLIENT_ID,
                              "items": [{"raw": "别名命中的字体", "key": "verify.alias.one"}]},
                        headers=dev)
        out = r.get_json() or {}
        check("上报成功", out.get("success") is True, str(out.get("message")))
        check("状态判为 available", (out.get("status") or {}).get("verify.alias.one")
              == "available", json.dumps(out.get("status"), ensure_ascii=False)[:160])
        conn = _db(backend.FONTS_DB)
        try:
            row = conn.execute("SELECT status, font_id FROM font_wants WHERE key = ?",
                               ("verify.alias.one",)).fetchone()
        finally:
            conn.close()
        check("库内状态 available 且指向上传字体",
              row is not None and row["status"] == "available" and row["font_id"] == font_id,
              f"{row['status'] if row else None} / {row['font_id'] if row else None}")

        print("\n[9] catalog 现在能看到这个字体")
        r = client.get("/api/fonts/catalog", headers=auth)
        body = r.get_json() or {}
        fonts = body.get("fonts") or []
        hit = [f for f in fonts if f.get("id") == font_id]
        check("catalog 含上传字体", len(hit) == 1, f"fonts={len(fonts)}")
        check("catalog aliases 是 list",
              isinstance(hit[0].get("aliases"), list) if hit else False,
              str(hit[0].get("aliases") if hit else None))
        check("catalog counts.fonts == 1", (body.get("counts") or {}).get("fonts") == 1,
              str(body.get("counts")))
        check("catalog wants 里带 font_id",
              any(w.get("key") == "verify.alias.one" and w.get("font_id") == font_id
                  for w in (body.get("wants") or [])),
              json.dumps(body.get("wants"), ensure_ascii=False)[:200])

        print("\n[10] P1：font_available 只推给「等过这个 key 且在线」的设备")
        r = client.post("/api/fonts/wants",
                        json={"client_id": "dev-push",
                              "items": [{"raw": "推送测试字体", "key": "verify.push.key"}]},
                        headers=auth)
        check("另一台设备上报需求成功", (r.get_json() or {}).get("success") is True,
              str((r.get_json() or {}).get("message")))
        emitted = []

        class _FakeSio:
            def emit(self, event, data, to=None):
                emitted.append((event, data, to))

        _orig_active = backend.get_active_clients
        _orig_sio = backend.socketio
        _orig_clients = dict(backend.printer_clients)
        try:
            backend.get_active_clients = lambda: ["dev-push", "dev-offline"]
            backend.printer_clients.clear()
            backend.printer_clients["dev-push"] = {
                "sid": "sid-push", "heartbeat": backend.datetime.now(),
                "connected_at": backend.datetime.now()}
            backend.socketio = _FakeSio()
            r = client.post("/api/fonts/upload", data={
                "file": (io.BytesIO(_build_ttf("PushFont", "PushFont", "PushFont")), "PushFont.ttf"),
                "family": "PushFont", "full_name": "PushFont",
                "status": "ok", "aliases": "[]",
                "want_keys": json.dumps(["verify.push.key"]),
            }, headers=auth, content_type="multipart/form-data")
            out = r.get_json() or {}
        finally:
            backend.get_active_clients = _orig_active
            backend.socketio = _orig_sio
            backend.printer_clients.clear()
            backend.printer_clients.update(_orig_clients)
        check("上传成功并回报 notified", out.get("success") is True
              and out.get("notified") == 1, json.dumps(out, ensure_ascii=False)[:200])
        check("只发了一个 font_available 事件",
              len(emitted) == 1 and emitted[0][0] == "font_available", str(emitted)[:200])
        if emitted:
            ev = emitted[0][1]
            check("推给等待设备 dev-push（离线设备不推）",
                  emitted[0][2] == "sid-push", str(emitted[0][2]))
            check("payload 带 font_id/family/size/keys",
                  ev.get("font_id") and ev.get("family") == "PushFont"
                  and ev.get("size") and "verify.push.key" in (ev.get("keys") or []),
                  json.dumps(ev, ensure_ascii=False)[:200])

        print("\n[11] P1：管理端 list/update/delete")
        _orig_token = backend._load_login_token
        _orig_role = backend.compute_role
        try:
            backend._load_login_token = lambda tok: "admin-openid"
            backend.compute_role = lambda oid: "user"
            r = client.get("/api/fonts/admin/list",
                           headers={"X-Printer-Token": "bad-token"})
            check("无效 token 访问 list → 403", r.status_code == 403, str(r.status_code))

            backend.compute_role = lambda oid: "admin"
            r = client.get("/api/fonts/admin/list", headers=auth)
            body = r.get_json() or {}
            check("管理员 list 成功", r.status_code == 200 and body.get("success") is True,
                  str(body.get("message")))
            check("list 带 counts 与 fonts/wants",
                  isinstance(body.get("counts"), dict)
                  and isinstance(body.get("fonts"), list)
                  and isinstance(body.get("wants"), list), str(body.get("counts")))
            check("list 的 aliases/raws 是 list",
                  all(isinstance(f.get("aliases"), list) for f in (body.get("fonts") or []))
                  and all(isinstance(w.get("raws"), list) for w in (body.get("wants") or [])),
                  "aliases/raws 形状不对")

            r = client.post("/api/fonts/admin/update",
                            json={"id": font_id, "status": "subset"},
                            headers=auth)
            out = r.get_json() or {}
            check("update 改状态成功", out.get("success") is True
                  and (out.get("font") or {}).get("status") == "subset",
                  json.dumps(out, ensure_ascii=False)[:160])
            r = client.post("/api/fonts/admin/update",
                            json={"id": font_id, "status": "bogus"},
                            headers=auth)
            check("update 非法状态被拒",
                  (r.get_json() or {}).get("success") is False,
                  str((r.get_json() or {}).get("message")))

            r = client.post("/api/fonts/admin/delete",
                            json={"id": font_id},
                            headers=auth)
            out = r.get_json() or {}
            check("delete 成功且需求退回 wanted", out.get("success") is True
                  and out.get("deleted") is True and out.get("wants_reopened", 0) >= 1,
                  json.dumps(out, ensure_ascii=False)[:160])
            conn = _db(backend.FONTS_DB)
            try:
                gone = conn.execute("SELECT 1 FROM fonts WHERE id = ?",
                                    (font_id,)).fetchone()
                reverted = conn.execute(
                    "SELECT status, font_id FROM font_wants WHERE key = ?",
                    ("verify.alias.one",)).fetchone()
                holds = conn.execute("SELECT COUNT(*) AS n FROM font_holds"
                                     " WHERE font_id = ?", (font_id,)).fetchone()["n"]
            finally:
                conn.close()
            check("字体行已删", gone is None)
            check("需求退回 wanted 且 font_id 清空",
                  reverted is not None and reverted["status"] == "wanted"
                  and reverted["font_id"] is None,
                  f"{reverted['status'] if reverted else None}")
            check("holds 一并清掉", holds == 0, f"holds={holds}")
            check("字体文件已从磁盘删除",
                  not os.path.exists(os.path.join(backend.FONTS_FILES_DIR,
                                                  font_id + ".ttf")),
                  "文件还在")
        finally:
            backend._load_login_token = _orig_token
            backend.compute_role = _orig_role
    finally:
        try:
            backend._FONTS_INIT_DONE = False
        except Exception:
            pass
        shutil.rmtree(tmp_dir, ignore_errors=True)

    print()
    if FAILED:
        print("❌ 失败 %d 条 / 通过 %d 条" % (len(FAILED), PASSED))
        for name in FAILED:
            print("   - " + name)
        sys.exit(1)
    print("✅ 全部通过（%d 条判据）" % PASSED)
    sys.exit(0)


if __name__ == "__main__":
    main()
