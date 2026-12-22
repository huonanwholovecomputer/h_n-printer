"""验收：墨量覆盖率 P1/P2 —— 明细落库、幂等重放、聚合下发（2026-12-02）。

覆盖：
  A. 服务端口径：_coverage_norm 夹取 / _record_coverage 幂等 + 聚合加权
  B. POST /api/local_order_metrics：真实 Flask + SQLite（本地单）
     · 首次插入 → inserted=1；离线队列重放 → inserted=0（不翻倍）
     · 云端单（source=wechat）被忽略
     · 长度超过 page_count×copies 截断
  C. GET /api/order_file/<id>/coverage：逐页千分比可回读
  D. /api/admin/statistics/revenue 下发 coverage_avg/coverage_equiv/coverage_pages
  E. 源码闸门：print_success 把 data["coverage"] 交给 _record_coverage；print_runs 有 UNIQUE

退出码：0 = 全过。
"""
import io
import os
import shutil
import sys
import tempfile

sys.stdout = io.TextIOWrapper(sys.stdout.buffer, encoding="utf-8", errors="replace",
                              line_buffering=True)

REPO = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
BACKEND = os.path.join(REPO, "mobile_apps", "printer-backend")
APP_PY = os.path.join(BACKEND, "app.py")

bad = 0


def chk(name, cond, detail=""):
    global bad
    if not cond:
        bad += 1
    print("[%s] %s%s" % ("PASS" if cond else "FAIL", name,
                         ("  -- " + detail) if (not cond and detail) else ""))


# ============================================================
# 真实后端（临时副本，绝不碰仓库里的 orders.db）
# ============================================================
TMP = tempfile.mkdtemp(prefix="hn_cov_")
DST = os.path.join(TMP, "printer-backend")
shutil.copytree(BACKEND, DST, ignore=shutil.ignore_patterns(
    "__pycache__", "config.py", "config.py.example",
    "orders.db", "users.db", "uploads", "logs", "*.db-wal", "*.db-shm"))
os.chdir(DST)
os.environ["FLASK_ENV"] = "development"
sys.path.insert(0, DST)
import app as backend  # noqa: E402

backend.DATABASE = os.path.join(DST, "orders.db")
backend.USER_DATABASE = os.path.join(DST, "users.db")
backend.init_db()
backend.PRINTER_TOKEN = "test-token"
client = backend.app.test_client()
HDR = {"X-Printer-Token": "test-token"}

# ------------------------------------------------------------
print("=== A. 服务端口径（纯函数）===")
milli, blanks, src = backend._coverage_norm({"pages": [100, -5, 2000, "x"], "blanks": 2})
chk("夹取到 0..1000，脏值记 0", milli == [100, 0, 1000, 0], repr(milli))
chk("blanks 透传", blanks == 2 and src == "gdi", "%r/%r" % (blanks, src))
chk("空 pages → None（不落库）", backend._coverage_norm({"pages": []})[0] is None)

conn = backend.get_db()
cur = conn.execute(
    "INSERT INTO orders (file, copies, status, created_at, openid, duplex, page_count,"
    " total_price, order_number, source, is_admin_print) VALUES (?,?,?,?,?,?,?,?,?,?,?)",
    ("cov.doc", 1, "sent", "2026-12-02 10:00:00", "local", "off", 3,
     3.0, "HN20261202-9001", "local", 0))
OID = cur.lastrowid
conn.execute(
    "INSERT INTO order_files (order_id, file_name, copies, page_count, total_price,"
    " status, created_at, page_range, duplex) VALUES (?,?,?,?,?,?,?,?,?)",
    (OID, "cov.doc", 1, 3, 3.0, "sent", "2026-12-02 10:00:00", "", "off"))
OFID = conn.execute("SELECT id FROM order_files WHERE order_id = ?", (OID,)).fetchone()["id"]
cov = {"run_id": "r-1", "pages": [100, 900], "blanks": 1, "source": "gdi"}
chk("首次写明细返回 True", backend._record_coverage(conn, OID, OFID, "k1", cov) is True)
chk("同一 run 重放返回 False（幂等）",
    backend._record_coverage(conn, OID, OFID, "k1", cov) is False)
row = conn.execute("SELECT COUNT(*) AS n FROM print_runs WHERE order_id = ?", (OID,)).fetchone()
chk("重放后仍只有 1 行", row["n"] == 1, "n=%r" % (row["n"],))
agg = conn.execute(
    "SELECT coverage_avg, coverage_equiv, coverage_pages FROM orders WHERE id = ?",
    (OID,)).fetchone()
chk("聚合 avg = 页数加权（(100+900)/2/10 = 50）", abs(agg["coverage_avg"] - 50.0) < 1e-6,
    "avg=%r" % (agg["coverage_avg"],))
chk("聚合 equiv5 = Σmilli/50 = 20", abs(agg["coverage_equiv"] - 20.0) < 1e-6,
    "equiv=%r" % (agg["coverage_equiv"],))
chk("聚合页数 = 2", agg["coverage_pages"] == 2, "pages=%r" % (agg["coverage_pages"],))
conn.commit()
conn.close()

# ------------------------------------------------------------
print("=== B. POST /api/local_order_metrics ===")
conn = backend.get_db()
cur = conn.execute(
    "INSERT INTO orders (file, copies, status, created_at, openid, duplex, page_count,"
    " total_price, order_number, source, is_admin_print) VALUES (?,?,?,?,?,?,?,?,?,?,?)",
    ("a.pdf", 1, "sent", "2026-12-02 11:00:00", "local", "off", 3,
     3.0, "HN20261202-0002", "local", 0))
OID2 = cur.lastrowid
conn.execute(
    "INSERT INTO order_files (order_id, file_name, copies, page_count, total_price,"
    " status, created_at, page_range, duplex) VALUES (?,?,?,?,?,?,?,?,?)",
    (OID2, "A.PDF ", 1, 3, 3.0, "sent", "2026-12-02 11:00:00", "", "off"))
OFID2 = conn.execute("SELECT id FROM order_files WHERE order_id = ?", (OID2,)).fetchone()["id"]
# 云端单（必须被忽略）
cur = conn.execute(
    "INSERT INTO orders (file, copies, status, created_at, openid, duplex, page_count,"
    " total_price, order_number, source, is_admin_print) VALUES (?,?,?,?,?,?,?,?,?,?,?)",
    ("c.pdf", 1, "sent", "2026-12-02 11:00:00", "wx-openid", "off", 1,
     1.0, "HN20261202-0003", "wechat", 0))
OID3 = cur.lastrowid
conn.commit()
conn.close()

PAY = {"order_number": "HN20261202-0002", "client_id": "pc-1",
       "files": [{"file_name": "a.pdf", "page_count": 3, "copies": 1,
                  "run_id": "run-xyz", "printed_at": "2026-12-02 11:00:10",
                  "cov_milli": "91,12,0", "source": "gdi"}]}
r = client.post("/api/local_order_metrics", json=PAY, headers=HDR)
j = r.get_json() or {}
chk("本地单明细上报 200", r.status_code == 200, "rc=%s %r" % (r.status_code, j))
chk("首次 inserted=1", j.get("inserted") == 1, repr(j))
r2 = client.post("/api/local_order_metrics", json=PAY, headers=HDR)
j2 = r2.get_json() or {}
chk("★ 离线队列重放 inserted=0（run_id 幂等）", j2.get("inserted") == 0, repr(j2))

pay_cloud = dict(PAY, order_number="HN20261202-0003")
r3 = client.post("/api/local_order_metrics", json=pay_cloud, headers=HDR)
j3 = r3.get_json() or {}
chk("★ 云端单被忽略（ignored=True）", j3.get("ignored") is True, repr(j3))

# 截断：page_count=2, copies=1，报 5 页 → 只存前 2
conn = backend.get_db()
cur = conn.execute(
    "INSERT INTO orders (file, copies, status, created_at, openid, duplex, page_count,"
    " total_price, order_number, source, is_admin_print) VALUES (?,?,?,?,?,?,?,?,?,?,?)",
    ("t.pdf", 1, "sent", "2026-12-02 12:00:00", "local", "off", 2,
     2.0, "HN20261202-0004", "local", 0))
OID4 = cur.lastrowid
conn.execute(
    "INSERT INTO order_files (order_id, file_name, copies, page_count, total_price,"
    " status, created_at, page_range, duplex) VALUES (?,?,?,?,?,?,?,?,?)",
    (OID4, "t.pdf", 1, 2, 2.0, "sent", "2026-12-02 12:00:00", "", "off"))
conn.commit()
conn.close()
r4 = client.post("/api/local_order_metrics", json={
    "order_number": "HN20261202-0004",
    "files": [{"file_name": "t.pdf", "page_count": 2, "copies": 1,
               "run_id": "run-trunc", "cov_milli": "10,20,30,40,50"}],
}, headers=HDR)
conn = backend.get_db()
tr = conn.execute("SELECT pages, cov_milli FROM print_runs WHERE order_id = ?",
                  (OID4,)).fetchone()
conn.close()
chk("★ 超出 page_count×copies 截断为 2 页", tr and tr["pages"] == 2, "%r" % (tr["pages"],))
chk("截断保留前两页千分比", tr and tr["cov_milli"] == "10,20", "%r" % (tr["cov_milli"],))

# ------------------------------------------------------------
print("=== C. GET /api/order_file/<id>/coverage ===")
r5 = client.get("/api/order_file/%d/coverage" % OFID2, headers=HDR)
j5 = r5.get_json() or {}
chk("覆盖率明细 200", r5.status_code == 200, "rc=%s" % r5.status_code)
runs = j5.get("runs") or []
chk("取回 1 条 run", len(runs) == 1, "%r" % (runs,))
chk("逐页千分比原样回读 [91,12,0]", runs and runs[0].get("cov_milli") == [91, 12, 0],
    "%r" % (runs[0].get("cov_milli") if runs else None))
r6b = client.get("/api/order_file/%d/coverage" % OFID2)
chk("无 token 取明细 → 403", r6b.status_code == 403, "rc=%s" % r6b.status_code)
r6 = client.get("/api/order_file/999999/coverage", headers=HDR)
chk("不存在的子任务 → 404", r6.status_code == 404, "rc=%s" % r6.status_code)

# ------------------------------------------------------------
print("=== D. revenue 下发 coverage_* ===")
r7 = client.get("/api/admin/statistics/revenue?start_date=2026-12-02&end_date=2026-12-02",
                headers=HDR)
data = (r7.get_json() or {}).get("data") or {}
orders = data.get("orders") or []
mine = [o for o in orders if o.get("order_number") == "HN20261202-0002"]
chk("revenue 能取到该订单", len(mine) == 1, "orders=%d" % len(orders))
if mine:
    o = mine[0]
    chk("订单 coverage_pages=3", o.get("coverage_pages") == 3, "%r" % (o.get("coverage_pages"),))
    chk("订单 coverage_avg=(91+12+0)/3/10=3.43", abs(o.get("coverage_avg") - 3.43) < 0.01,
        "%r" % (o.get("coverage_avg"),))
    chk("订单 coverage_equiv=103/50=2.06", abs(o.get("coverage_equiv") - 2.06) < 0.01,
        "%r" % (o.get("coverage_equiv"),))
    f = (o.get("files") or [{}])[0]
    chk("文件行同源下发 coverage_avg=3.43", abs(f.get("coverage_avg") - 3.43) < 0.01,
        "%r" % (f.get("coverage_avg"),))

# ------------------------------------------------------------
print("=== E. 源码闸门 ===")
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from _source_loader import read_backend_tree_text  # noqa: E402
src = read_backend_tree_text()
chk("print_success 把 data['coverage'] 交给 _record_coverage",
    '_record_coverage(conn, row["order_id"], task_id' in src
    and 'data.get("coverage")' in src)
chk("print_runs 有 UNIQUE(order_id, order_file_id, file_key, client_run_id)",
    "UNIQUE(order_id, order_file_id, file_key, client_run_id)" in src)
chk("本地单明细接口要求 token 认证",
    "('/api/local_order_metrics', 'local_order_metrics', ('POST',)" in src
    and "_authenticate_printer(token)" in src)
chk("覆盖率记录失败只告警、不阻断成功回执",
    "记录覆盖率失败（已忽略）" in src)

print("\n%s：%d 项失败" % ("FAIL" if bad else "PASS", bad))
sys.exit(1 if bad else 0)
