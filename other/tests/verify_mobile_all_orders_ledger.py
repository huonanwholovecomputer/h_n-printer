#!/usr/bin/env python
# -*- coding: utf-8 -*-
"""验收 · 全站订单台账后端接口（筛选/搜索/明细字段 + 移动端终态人工订正）"""
import io
import os
import shutil
import sys
import tempfile
from datetime import datetime, timedelta

sys.stdout = io.TextIOWrapper(sys.stdout.buffer, encoding="utf-8", errors="replace", line_buffering=True)

REPO = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
SRC = os.path.join(REPO, "mobile_apps", "printer-backend")

RESULTS = []


def check(name, cond, detail=""):
    RESULTS.append(bool(cond))
    print(f"[{'PASS' if cond else 'FAIL'}] {name}" + (f"  -- {detail}" if detail else ""))


TMP = tempfile.mkdtemp(prefix="hn_mobile_ledger_")
DST = os.path.join(TMP, "printer-backend")
shutil.copytree(SRC, DST, ignore=shutil.ignore_patterns(
    "__pycache__", "orders.db", "users.db", "uploads", "logs", "venv",
    "config.py", "stack_intent.json", "recent_orders_config.json",
    "device_pin_order.json", "printer_claim.json", "devices.json"))

sys.path.insert(0, DST)
os.chdir(DST)
os.environ["FLASK_ENV"] = "development"
import app as backend

backend.init_db()

ADMIN_OID = "openid-admin-1"
USER_OID = "openid-user-1"
backend.compute_role = lambda oid: "admin" if oid == ADMIN_OID else "user"
ADMIN = {"Authorization": f"Bearer {backend.token_serializer.dumps(ADMIN_OID)}"}
USER = {"Authorization": f"Bearer {backend.token_serializer.dumps(USER_OID)}"}
client = backend.app.test_client()

# 写入管理员昵称（验证 mobile_order_status 自动记录操作人）
uconn = backend.get_user_db()
try:
    _now_u = datetime.now().strftime("%Y-%m-%d %H:%M:%S")
    uconn.execute("INSERT OR REPLACE INTO users (openid, nickname, role, updated_at) VALUES (?, ?, ?, ?)",
                  (ADMIN_OID, "店长A", "admin", _now_u))
    uconn.execute("INSERT OR REPLACE INTO users (openid, nickname, role, updated_at) VALUES (?, ?, ?, ?)",
                  (USER_OID, "客户小红", "user", _now_u))
    uconn.commit()
finally:
    uconn.close()

now = datetime.now()
today_ts = now.strftime("%Y-%m-%d 10:00:00")
old_ts = (now - timedelta(days=40)).strftime("%Y-%m-%d 09:00:00")

conn = backend.get_db()
try:
    # 1. 今日云端已完成单（带备注）
    conn.execute(
        """INSERT INTO orders (file, copies, status, created_at, openid, order_number,
                               page_count, total_price, source, owner_name, remark, is_admin_print)
           VALUES ('毕业论文.pdf', 2, 'sent', ?, ?, 'HN-LEDGER-01', 10, 4.0, 'wechat', '', '请装订', 0)""",
        (today_ts, USER_OID))
    id1 = conn.execute("SELECT last_insert_rowid()").fetchone()[0]
    conn.execute(
        """INSERT INTO order_files (order_id, file_name, copies, page_count, total_price, status, duplex, created_at)
           VALUES (?, '毕业论文.pdf', 2, 10, 4.0, 'sent', 'on', ?)""", (id1, today_ts))

    # 2. 今日本地失败单（终态，可订正）
    conn.execute(
        """INSERT INTO orders (file, copies, status, created_at, openid, order_number,
                               page_count, total_price, source, owner_name, remark, is_admin_print)
           VALUES ('简历.docx', 1, 'failed', ?, 'local', 'HN-LEDGER-02', 2, 0.6, 'local', '成员B', '', 0)""",
        (today_ts,))
    id2 = conn.execute("SELECT last_insert_rowid()").fetchone()[0]
    conn.execute(
        """INSERT INTO order_files (order_id, file_name, copies, page_count, total_price, status, duplex, created_at, reject_reason)
           VALUES (?, '简历.docx', 1, 2, 0.6, 'failed', 'off', ?, '缺纸中断')""", (id2, today_ts))

    # 3. 40 天前进行中单（非终态，不可订正）
    conn.execute(
        """INSERT INTO orders (file, copies, status, created_at, openid, order_number,
                               page_count, total_price, source, owner_name, is_admin_print)
           VALUES ('讲义.pdf', 1, 'printing', ?, ?, 'HN-LEDGER-03', 4, 0.8, 'wechat', '', 0)""",
        (old_ts, USER_OID))
    id3 = conn.execute("SELECT last_insert_rowid()").fetchone()[0]
    conn.execute(
        """INSERT INTO order_files (order_id, file_name, copies, page_count, total_price, status, duplex, created_at)
           VALUES (?, '讲义.pdf', 1, 4, 0.8, 'printing', 'on', ?)""", (id3, old_ts))
    conn.commit()
finally:
    conn.close()

# 1) 全量分页 + 富字段 + summary
r = client.get("/api/admin/recent_orders?page=1&per_page=20", headers=ADMIN)
j = r.get_json() or {}
check("全量列表 200 且返回 3 条 + summary + all_total",
      r.status_code == 200 and j.get("total") == 3 and j.get("all_total") == 3 and isinstance(j.get("summary"), dict),
      str(j.get("summary")))
by_no = {o["order_number"]: o for o in j.get("orders") or []}
o1, o2, o3 = by_no["HN-LEDGER-01"], by_no["HN-LEDGER-02"], by_no["HN-LEDGER-03"]
check("订单带 remark / fixable / files 明细字段",
      o1.get("remark") == "请装订" and o1.get("fixable") is True and o3.get("fixable") is False
      and len(o1.get("files") or []) == 1 and o1["files"][0].get("total_price") == 4.0)
check("summary 统计准确（revenue_sum=4.0, abnormal=1, active=1）",
      j["summary"]["revenue_sum"] == 4.0 and j["summary"]["abnormal_count"] == 1 and j["summary"]["active_count"] == 1,
      str(j["summary"]))

# 2) 多维筛选 + 搜索
check("source=local 仅命中本地单",
      [o["order_number"] for o in (client.get("/api/admin/recent_orders?page=1&per_page=20&source=local", headers=ADMIN).get_json() or {}).get("orders", [])] == ["HN-LEDGER-02"])
check("status=abnormal 仅命中失败单",
      [o["order_number"] for o in (client.get("/api/admin/recent_orders?page=1&per_page=20&status=abnormal", headers=ADMIN).get_json() or {}).get("orders", [])] == ["HN-LEDGER-02"])
check("status=active 仅命中打印中单",
      [o["order_number"] for o in (client.get("/api/admin/recent_orders?page=1&per_page=20&status=active", headers=ADMIN).get_json() or {}).get("orders", [])] == ["HN-LEDGER-03"])
check("date=today 命中 2 单（排除 40 天前）",
      len((client.get("/api/admin/recent_orders?page=1&per_page=20&date=today", headers=ADMIN).get_json() or {}).get("orders", [])) == 2)
check("q=装订 按备注命中 HN-LEDGER-01",
      [o["order_number"] for o in (client.get("/api/admin/recent_orders?page=1&per_page=20&q=装订", headers=ADMIN).get_json() or {}).get("orders", [])] == ["HN-LEDGER-01"])
check("q=简历 按文件名命中 HN-LEDGER-02",
      [o["order_number"] for o in (client.get("/api/admin/recent_orders?page=1&per_page=20&q=简历", headers=ADMIN).get_json() or {}).get("orders", [])] == ["HN-LEDGER-02"])
check("q=小红 按用户昵称命中云端单",
      set(o["order_number"] for o in (client.get("/api/admin/recent_orders?page=1&per_page=20&q=小红", headers=ADMIN).get_json() or {}).get("orders", [])) == {"HN-LEDGER-01", "HN-LEDGER-03"})

# 3) 移动端人工状态订正 /api/admin/mobile_order_status
r_u = client.post("/api/admin/mobile_order_status", headers=USER, json={"order_id": id2, "status": "sent"})
check("普通用户调用 mobile_order_status → 403", r_u.status_code == 403, str(r_u.status_code))

r_act = client.post("/api/admin/mobile_order_status", headers=ADMIN, json={"order_id": id3, "status": "canceled"})
check("非终态（printing）订正 → 409 拒绝（硬规矩 6）", r_act.status_code == 409, str(r_act.status_code))

r_bad = client.post("/api/admin/mobile_order_status", headers=ADMIN, json={"order_id": id2, "status": "printing"})
check("目标状态非终态 → 400 拒绝", r_bad.status_code == 400, str(r_bad.status_code))

r_ok = client.post("/api/admin/mobile_order_status", headers=ADMIN, json={"order_id": id2, "status": "sent"})
j_ok = r_ok.get_json() or {}
check("终态订正成功 200 且自动填操作人「店长A」",
      r_ok.status_code == 200 and j_ok.get("success") and j_ok.get("status") == "sent" and j_ok.get("manual_status_by") == "店长A",
      str(j_ok))

ok = all(RESULTS)
print("\n" + "=" * 60)
print(f"移动端全站订单台账后端验收：{sum(RESULTS)}/{len(RESULTS)} 条通过" + (" ✅" if ok else " ❌"))
sys.exit(0 if ok else 1)
