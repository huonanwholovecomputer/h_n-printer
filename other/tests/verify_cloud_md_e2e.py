# -*- coding: utf-8 -*-
"""验收 · Markdown 引擎 / 真页数 / 按引擎隔离预览（2026-12 P2 真 Flask + SQLite）

钉住的契约：
  A. order_files.md_engine 迁移（旧库补列、非法值清洗），上传/命令协议透传；
  B. `.md` 上传 page_count=0 等本地分析（不分上传者），/api/file_page 按引擎触发分析
     并把 md_engine 随 analyze_page_count 下发；随后的 page_count_result 真实页数回写
     并触发订单价重算；
  C. 预览按 engine 隔离：/api/local/file_thumb 带 engine 落盘、GET /api/file_preview 也
     按 engine 取图；不同引擎互不覆盖，/api/file_page 返回 preview_ready/preview_pages；
  D. 提交订单按该引擎的页数计价并把 md_engine 写入 order_files；push/pull/订单接口透传；
  E. /api/my_files 带最近一次引擎，_drop_previews 一并清理引擎预览缓存。
"""
import base64
import glob
import io
import json
import os
import shutil
import sys
import tempfile
import time

sys.stdout = io.TextIOWrapper(sys.stdout.buffer, encoding="utf-8", errors="replace",
                              line_buffering=True)

REPO = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
SRC = os.path.join(REPO, "mobile_apps", "printer-backend")

ok_all = True


def check(name, cond, detail=""):
    global ok_all
    if not cond:
        ok_all = False
    print(f"[{'PASS' if cond else 'FAIL'}] {name}" + (f"  -- {detail}" if detail else ""))


def jpeg_bytes():
    from PIL import Image
    buf = io.BytesIO()
    Image.new("RGB", (64, 96), (220, 40, 40)).save(buf, "JPEG", quality=82)
    return buf.getvalue()


TMP = tempfile.mkdtemp(prefix="hn_cloud_md_")
DST = os.path.join(TMP, "printer-backend")
shutil.copytree(SRC, DST, ignore=shutil.ignore_patterns(
    "__pycache__", "config.py", "config.py.example", "orders.db", "users.db",
    "uploads", "logs", "venv", "*.db-wal", "*.db-shm"))
os.chdir(DST)
os.environ["FLASK_ENV"] = "development"
sys.path.insert(0, DST)

import app as backend  # noqa: E402

backend.init_db()
TOK = "md-e2e-printer-token"
backend.PRINTER_TOKEN = TOK
USER = "openid-md-e2e-user"
ADMIN = "openid-md-e2e-admin"
backend.ADMIN_OPENIDS.add(ADMIN)
backend.compute_role = lambda oid: ("admin" if oid == ADMIN else
                                    ("user" if oid == USER else "guest"))
http = backend.app.test_client()
AUTH = {"Authorization": "Bearer " + backend.token_serializer.dumps(USER)}
PHDR = {"X-Printer-Token": TOK, "X-Client-Id": "md-dev"}
DEV = "md-dev"


def md_upload(name, text, form=None):
    data = {"file": (io.BytesIO(text.encode("utf-8")), name, "text/markdown")}
    if form:
        data.update(form)
    return http.post("/api/upload", headers=AUTH, content_type="multipart/form-data", data=data)


def sock_connect():
    qs = ("?token=%s&client_id=%s&md_engines=auto,browser,wkhtmltopdf"
          "&sched_proto=1&accept_orders=1&convert_worker=1" % (TOK, DEV))
    c = backend.socketio.test_client(backend.app, query_string=qs)
    assert c.is_connected(), "socket 连接失败"
    c.get_received()
    return c


def drain(c):
    time.sleep(0.02)
    return c.get_received()


def received(c, name):
    return [m for m in drain(c) if m.get("name") == name]


print("=== A. 迁移：order_files.md_engine 存在且非法值清洗 ===")
conn = backend.get_db()
cols = {r[1] for r in conn.execute("PRAGMA table_info(order_files)").fetchall()}
conn.close()
check("order_files 有 md_engine 列", "md_engine" in cols, str(sorted(cols)))

# 设备注册/能力上报
r = http.post("/api/printer/claim", headers={"X-Printer-Token": TOK}, json={"client_id": DEV})
check("设备启用接单", r.status_code == 200 and (r.get_json() or {}).get("success"), str(r.get_json()))
sock = sock_connect()
r = http.get("/api/claiming_devices")
devs = {d["client_id"]: d for d in (r.get_json() or {}).get("devices", [])}
check("★ /api/claiming_devices 透出设备 md_engines",
      devs.get(DEV, {}).get("md_engines") == ["auto", "wkhtmltopdf", "browser"],
      str(devs.get(DEV, {}).get("md_engines")))

# 心跳（ping）里刷新可用引擎 → 设备列表随之更新
sock.emit("ping", {"md_engines": "auto,pandoc"})
drain(sock)
r = http.get("/api/claiming_devices")
devs2 = {d["client_id"]: d for d in (r.get_json() or {}).get("devices", [])}
check("★ 心跳 ping 上报 md_engines 更新设备能力",
      devs2.get(DEV, {}).get("md_engines") == ["auto", "pandoc"],
      str(devs2.get(DEV, {}).get("md_engines")))

print("\n=== B. `.md` 上传：page_count=0、等本地分析（普通用户也走本地） ===")
check("get_file_page_count(None, 'md') == 0", backend.get_file_page_count(None, "md") == 0)
MD_TEXT = "# 标题\n\n第一段。\n\n- 条目一\n- 条目二\n"
r = md_upload("测试文档.md", MD_TEXT)
j = r.get_json() or {}
check("普通用户上传 md 成功", r.status_code == 200 and j.get("success"), str(j))
FID = j.get("file_id", "")
check("上传返回 page_count=0", j.get("page_count") == 0, str(j.get("page_count")))
conn = backend.get_db()
frow = dict(conn.execute("SELECT * FROM files WHERE id = ?", (FID,)).fetchone())
conn.close()
check("files 行 page_count=0 / verified=0",
      frow["page_count"] == 0 and int(frow["page_count_verified"]) == 0, str(frow))
msgs = received(sock, "analyze_page_count")
check("★ 上传即下发 analyze_page_count（md 普通用户也分析）",
      bool(msgs) and (msgs[-1]["args"][0].get("file_id") == FID), str(msgs))
check("MD5 索引页数为 0（未把兜底 1 页写回）",
      (backend.load_md5_index().get(frow["md5"], {}) or {}).get("page_count", 0) == 0)

conn = backend.get_db()
pending = {row["id"] for row in backend._pending_page_analysis_rows(conn)}
conn.close()
check("★ _pending_page_analysis_rows 含普通用户 md", FID in pending)

print("\n=== C. /api/file_page 按引擎触发 + 页数/预览隔离 ===")
r = http.get(f"/api/file_page/{FID}?md_engine=browser&target_client_id={DEV}", headers=AUTH)
j = r.get_json() or {}
check("换浏览器引擎：初始 0 页/未验证/preview 未就绪",
      j.get("page_count") == 0 and j.get("verified") is False
      and j.get("preview_ready") is False and j.get("preview_pages") == 0, str(j))
msgs = received(sock, "analyze_page_count")
check("★ analyze_page_count 带 md_engine=browser",
      bool(msgs) and msgs[-1]["args"][0].get("md_engine") == "browser", str(msgs))
check("防抖槽按引擎分键", f"{FID}|md:browser" in backend._last_page_analysis_push)

MT = str(int(os.path.getmtime(frow["path"])))
JPEG = jpeg_bytes()


def upload_thumb(page, engine, data=JPEG, size="p"):
    body = {"file_id": FID, "page": page, "size": size, "fmt": "jpeg",
            "data": base64.b64encode(data).decode("ascii")}
    if engine:
        body["engine"] = engine
    return http.post("/api/local/file_thumb", headers=PHDR,
                     data=json.dumps(body), content_type="application/json")


r = upload_thumb(1, "browser")
j = r.get_json() or {}
check("回传 browser 引擎第 1 页 p 档预览", r.status_code == 200 and j.get("success")
      and j.get("engine") == "browser", str(j))
check("落盘名带 _mdbrowser 后缀",
      os.path.isfile(backend._preview_cache_path(FID, MT, 1, "p", "jpeg", "browser")))
r = upload_thumb(2, "browser")
check("回传第 2 页成功", r.status_code == 200 and (r.get_json() or {}).get("success"))

# 模拟本地工具回报真实页数（浏览器引擎 5 页）
sock.emit("page_count_result", {"file_id": FID, "page_count": 5, "orientation": "portrait",
                                "success": True, "md_engine": "browser"})
drain(sock)
conn = backend.get_db()
frow2 = dict(conn.execute("SELECT * FROM files WHERE id = ?", (FID,)).fetchone())
conn.close()
check("page_count_result 写回 files.page_count=5", frow2["page_count"] == 5
      and int(frow2["page_count_verified"]) == 1, str(frow2["page_count"]))
meta_browser = backend._read_preview_meta(FID, MT, "browser")
check("引擎 meta 记录 page_count / orientation",
      meta_browser.get("page_count") == 5 and meta_browser.get("orientation") == "portrait",
      str(meta_browser))
check("不同引擎 meta 独立（pandoc 尚无）", backend._read_preview_meta(FID, MT, "pandoc") == {})

r = http.get(f"/api/file_page/{FID}?md_engine=browser&target_client_id={DEV}", headers=AUTH)
j = r.get_json() or {}
check("★ 轮询 browser：5 页已确认 + preview_ready + preview_pages",
      j.get("page_count") == 5 and j.get("verified") is True
      and j.get("preview_ready") is True and j.get("preview_pages") == 5, str(j))

# 显式引擎只认自己 meta 的页数（把 files 旧值改成 2 来证明不是拿它充数）
conn = backend.get_db()
conn.execute("UPDATE files SET page_count = 2, page_count_verified = 1 WHERE id = ?", (FID,))
conn.commit()
conn.close()
r = http.get(f"/api/file_page/{FID}?md_engine=browser&target_client_id={DEV}", headers=AUTH)
j = r.get_json() or {}
check("★ browser 页数取引擎 meta（5），不受 files.page_count=2 污染",
      j.get("page_count") == 5 and j.get("verified") is True, str(j))

# 取图：带 engine 200、不带 engine 415
tok = backend.token_serializer.dumps(USER)
r = http.get(f"/api/file_preview/{FID}?token={tok}&page=1&size=p&fmt=webp&engine=browser")
check("GET 预览带 engine=browser → 200 图片", r.status_code == 200, str(r.status_code))
r2 = http.get(f"/api/file_preview/{FID}?token={tok}&page=1&size=p&fmt=webp")
check("不带 engine → 415（auto 路径没被 browser 预览污染）", r2.status_code == 415,
      str(r2.status_code))
r3 = http.get(f"/api/file_preview/{FID}/info?token={tok}&engine=browser")
j3 = r3.get_json() or {}
check("/api/file_preview/.../info?engine=browser 返回真实 5 页",
      r3.status_code == 200 and j3.get("success") and j3.get("pages") == 5,
      str(j3))

# 另一引擎 pandoc 的预览互不覆盖
r = upload_thumb(1, "pandoc")
check("回传 pandoc 预览成功", r.status_code == 200 and (r.get_json() or {}).get("engine") == "pandoc")
r = http.get(f"/api/file_page/{FID}?md_engine=pandoc&target_client_id={DEV}", headers=AUTH)
j = r.get_json() or {}
check("pandoc 预览就绪（1 页）且未分析页数仍为 0",
      j.get("preview_ready") is True and j.get("preview_pages") == 1
      and j.get("page_count") == 0 and j.get("verified") is False, str(j))
r = http.get(f"/api/file_page/{FID}?md_engine=browser&target_client_id={DEV}", headers=AUTH)
check("browser 预览仍为 5 页（未被 pandoc 覆盖）",
      (r.get_json() or {}).get("preview_pages") == 5)

r = http.get("/api/my_files", headers=AUTH)
files = (r.get_json() or {}).get("files") or []
myf = next((x for x in files if x.get("file_id") == FID), {})
check("我的文件带最近一次 md_engine（pandoc）与预览",
      myf.get("md_engine") == "pandoc" and myf.get("has_preview") is True
      and myf.get("preview_pages") == 1, str({k: myf.get(k) for k in
                                              ("md_engine", "has_preview", "preview_pages")}))

print("\n=== D. 提交订单：按引擎页数计价 + md_engine 写入/下发 ===")
r = http.post("/api/submit_order", headers=AUTH,
              json={"files": [{"file_id": FID, "copies": 1, "duplex": "off",
                               "md_engine": "browser"}],
                    "duplex": "off", "target_client_id": DEV})
j = r.get_json() or {}
check("提交订单成功", r.status_code == 200 and j.get("success"), str(j))
OID = j.get("order_id")
conn = backend.get_db()
of = dict(conn.execute("SELECT * FROM order_files WHERE order_id = ?", (OID,)).fetchone())
ordrow = dict(conn.execute("SELECT * FROM orders WHERE id = ?", (OID,)).fetchone())
conn.close()
expect = backend.calculate_price(5, "off", "", simplex_pages="")
check("★ order_files 按 browser 引擎 5 页计价",
      of["page_count"] == 5 and abs(of["total_price"] - expect) < 1e-6,
      f"pc={of['page_count']} total={of['total_price']} expect={expect}")
check("★ order_files.md_engine = browser", of["md_engine"] == "browser", str(of.get("md_engine")))

msgs = received(sock, "print_task")
pt = msgs[-1]["args"][0] if msgs else {}
check("★ 推送 print_task 的 options 带 md_engine=browser",
      (pt.get("options") or {}).get("md_engine") == "browser", str(pt.get("options")))

# 非法值清洗
r = http.post("/api/submit_order", headers=AUTH,
              json={"files": [{"file_id": FID, "copies": 1, "duplex": "off",
                               "md_engine": "firefox"}],
                    "duplex": "off", "target_client_id": DEV})
j2 = r.get_json() or {}
OID2 = j2.get("order_id")
conn = backend.get_db()
of2 = dict(conn.execute("SELECT * FROM order_files WHERE order_id = ?", (OID2,)).fetchone())
conn.close()
check("非法 md_engine 清洗成 ''", of2.get("md_engine") == "", repr(of2.get("md_engine")))

# 订单列表/详情透传
r = http.get("/api/orders", headers=AUTH)
orders = (r.get_json() or {}).get("orders") or []
o = next((x for x in orders if x.get("id") == OID), {})
of_files = o.get("files") or []
check("★ /api/orders 子任务带 md_engine", any(f.get("md_engine") == "browser" for f in of_files),
      str([f.get("md_engine") for f in of_files]))
r = http.get(f"/api/order/{OID}", headers=AUTH)
j = r.get_json() or {}
od_files = ((j.get("order") or {}).get("files")) or []
check("★ /api/order/<id> 子任务带 md_engine",
      any(f.get("md_engine") == "browser" for f in od_files),
      str([f.get("md_engine") for f in od_files]))

# HTTP 拉单（pull）通道也要带 md_engine，且注册时刷新 md_engines
conn = backend.get_db()
conn.execute(
    "INSERT INTO orders (file, copies, status, created_at, openid, order_number, source)"
    " VALUES ('拉单.md', 1, 'queued', '2026-12-16 22:00:00', ?, 'HN-PULL-0001', 'wechat')",
    (USER,))
_pull_oid = conn.execute("SELECT last_insert_rowid()").fetchone()[0]
conn.execute(
    "INSERT INTO order_files (order_id, file_id, file_name, copies, page_count, status,"
    " created_at, duplex, md_engine, page_count_verified)"
    " VALUES (?, ?, '拉单.md', 1, 3, 'queued', '2026-12-16 22:00:00', 'off', 'pandoc', 1)",
    (_pull_oid, FID))
conn.commit()
conn.close()
r = http.get(f"/api/pull_queued_orders?client_id={DEV}&md_engines=auto,browser,pandoc",
             headers={"X-Printer-Token": TOK})
jp = r.get_json() or {}
pit = (jp.get("orders") or [{}])[0]
check("★ HTTP pull 返回 options.md_engine=pandoc",
      (pit.get("options") or {}).get("md_engine") == "pandoc",
      str(pit.get("options")))
r = http.get("/api/claiming_devices")
devs3 = {d["client_id"]: d for d in (r.get_json() or {}).get("devices", [])}
check("HTTP pull 注册时同步 md_engines",
      devs3.get(DEV, {}).get("md_engines") == ["auto", "browser", "pandoc"],
      str(devs3.get(DEV, {}).get("md_engines")))

# 页数未知时先提交（1 页兜底）→ 本地回报真实页数 → 订单价/子任务页数回溯重算
r = md_upload("回溯.md", "# 回溯\n\n内容\n")
j = r.get_json() or {}
FID2 = j.get("file_id", "")
drain(sock)
r = http.get(f"/api/file_page/{FID2}?md_engine=browser&target_client_id={DEV}", headers=AUTH)
check("第二份 md 分析请求带 md_engine=browser",
      received(sock, "analyze_page_count")[-1]["args"][0].get("md_engine") == "browser")
r = http.post("/api/submit_order", headers=AUTH,
              json={"files": [{"file_id": FID2, "copies": 1, "duplex": "off",
                               "md_engine": "browser"}],
                    "duplex": "off", "target_client_id": DEV})
j3 = r.get_json() or {}
OID3 = j3.get("order_id")
check("页数未知先提交成功（1 页兜底）",
      r.status_code == 200 and j3.get("success")
      and (j3.get("files") or [{}])[0].get("page_count") == 1, str(j3.get("files")))
conn = backend.get_db()
of_before = dict(conn.execute("SELECT page_count, total_price FROM order_files"
                              " WHERE order_id = ?", (OID3,)).fetchone())
conn.close()
check("兜底单价格按 1 页",
      of_before["page_count"] == 1
      and abs(of_before["total_price"] - backend.calculate_price(1, "off", "")) < 1e-6,
      str(of_before))
sock.emit("page_count_result", {"file_id": FID2, "page_count": 4,
                                "orientation": "portrait", "success": True,
                                "md_engine": "browser"})
drain(sock)
conn = backend.get_db()
of_after = dict(conn.execute("SELECT page_count, total_price FROM order_files"
                             " WHERE order_id = ?", (OID3,)).fetchone())
conn.close()
expect4 = backend.calculate_price(4, "off", "")
check("★ 回报 4 页后回溯重算订单价与子任务页数",
      of_after["page_count"] == 4
      and abs(of_after["total_price"] - expect4) < 1e-6,
      f"{of_after} expect={expect4}")

# 迁移清洗：库里被手改/旧版本写入的非法 md_engine 在下次 init_db 时归空
conn = backend.get_db()
conn.execute("UPDATE order_files SET md_engine = 'evil' WHERE id = ?", (of["id"],))
conn.commit()
conn.close()
backend.init_db()
conn = backend.get_db()
of3 = dict(conn.execute("SELECT md_engine FROM order_files WHERE id = ?", (of["id"],)).fetchone())
conn.close()
check("init_db 清洗库里非法 md_engine", of3.get("md_engine") == "", repr(of3.get("md_engine")))

print("\n=== E. _drop_previews 清理引擎预览 ===")
safe_id = backend.re.sub(r"[^0-9A-Za-z_-]", "", FID)[:64]
files_before = glob.glob(os.path.join(backend.PREVIEW_DIR, safe_id + "_*"))
backend._drop_previews(FID)
files_after = glob.glob(os.path.join(backend.PREVIEW_DIR, safe_id + "_*"))
check("引擎预览/元信息全部按前缀清理", bool(files_before) and not files_after,
      f"before={len(files_before)} after={len(files_after)}")

print("\n" + ("=" * 60))
print("结果：" + ("全部通过" if ok_all else "存在失败项"))
sys.exit(0 if ok_all else 1)
