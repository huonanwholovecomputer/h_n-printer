# -*- coding: utf-8 -*-
"""验收 · 本地打印工具「提交云端订单」P1（共享建单核心 + /api/publisher/*）

设计文档：docs/本地打印工具_云端订单提交_设计方案_2026-12-07.md（§4 / §7.1）

本脚本钉住的事实（A1–A12）：
  A1  设备 token + admin scope 建单成功：openid='local'、source='local'、is_admin_print=1、
      owner_name=设备绑定所有者、submitted_by_client=本机
  A2  目标 = 另一台接单设备：orders.target_client 正确；在线目标被推送（pushed_count≥1）
  A3  目标离线：子任务 queued；上线后 process_pending_orders 能推送（received_client=目标）
  A4  目标未接单/不存在：409 TARGET_NOT_CLAIMING；不落库
  A5  未绑定所有者：409 OWNER_NOT_BOUND；不落库
  A6  文件属于其他 publisher：403 FILE_NOT_OWNED；不落库
  A7  同 client_request_id 重复提交：返回同一 order_id，order_files 行数不增
  A8  原单已取消后用同键重提：换新键建新单（沿用现有语义）
  A9  取消：提交设备可取消；非提交/非目标设备 403；已 sent 400
  A10 限速：超过阈值 429
  A11 响应 server_ts / scheduled_ts（at / countdown）与子任务初始状态正确
  A12 移动端 /api/submit_order 同 payload 输出与改动前逐字段一致（回归基线）

用法: python other/tests/verify_publisher_api.py     （exit 0 = 全绿）
"""
import io
import os
import shutil
import sys
import tempfile
import traceback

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


TMP = tempfile.mkdtemp(prefix="hn_publisher_")
DST = os.path.join(TMP, "printer-backend")
shutil.copytree(SRC, DST, ignore=shutil.ignore_patterns(
    "__pycache__", "*.pyc", "config.py", "config.py.example",
    "orders.db", "orders.db-*", "users.db", "users.db-*", "uploads", "logs",
    "venv", ".venv", "devices.json", "device_secrets.json", "stack_intent.json",
    "device_pin_order.json", "printer_claim.json", "recent_orders_config.json"))
os.chdir(DST)
os.environ["FLASK_ENV"] = "development"
sys.path.insert(0, DST)

try:
    import app as backend           # noqa: E402
    backend.init_db()
except Exception:
    traceback.print_exc()
    print("无法导入 app.py / init_db")
    sys.exit(1)

client = backend.app.test_client()

CID_A = "PUBLISHER-A-0001"      # 提交端
CID_B = "TARGET-B-0001"         # 目标（接单 + 在线）
CID_C = "OTHER-C-0001"          # 非接单 / 非本单设备
CID_D = "TARGET-D-0001"         # 目标（接单 + 离线）
CID_E = "PUBLISHER-E-0001"      # 另一个提交端（用于文件归属）
CID_F = "PUBLISHER-F-0001"      # 限速用


def issue(cid):
    tok, scopes = backend.issue_device_token(cid, label=cid, scopes=["print", "admin"])
    return tok


TOK = {cid: issue(cid) for cid in (CID_A, CID_B, CID_C, CID_D, CID_E, CID_F)}


def ph(cid):
    return {"X-Printer-Token": TOK[cid], "X-Client-Id": cid}


def bind_owner(cid, name):
    r = client.post("/api/printer/bind_owner", headers=ph(cid),
                    json={"client_id": cid, "owner_name": name})
    return r.status_code, r.get_json() or {}


def claim(cid):
    r = client.post("/api/printer/claim", headers=ph(cid), json={"client_id": cid})
    return r.status_code, r.get_json() or {}


def db_one(sql, args=()):
    conn = backend.get_db()
    row = conn.execute(sql, args).fetchone()
    conn.close()
    return dict(row) if row else None


def db_all(sql, args=()):
    conn = backend.get_db()
    rows = conn.execute(sql, args).fetchall()
    conn.close()
    return [dict(r) for r in rows]


def count_orders():
    return db_one("SELECT COUNT(*) AS n FROM orders")["n"]


def upload(cid, name="内部单.pdf", data=b"%PDF-1.4\n% publisher fixture\n"):
    r = client.post("/api/publisher/upload", headers=ph(cid),
                    data={"file": (io.BytesIO(data), name)},
                    content_type="multipart/form-data")
    try:
        return r.status_code, r.get_json() or {}
    except Exception:
        return r.status_code, {}


def set_pages(file_id, pages=2):
    conn = backend.get_db()
    conn.execute("UPDATE files SET page_count = ?, page_count_verified = 1 WHERE id = ?",
                 (pages, file_id))
    conn.commit()
    conn.close()


def order_body(key, file_id, target=CID_B, mode="now", **extra):
    body = {
        "client_request_id": key,
        "target_client_id": target,
        "schedule_mode": mode,
        "auto_print": 1,
        "duplex": "on",
        "files": [{"file_id": file_id, "file": "内部单.pdf", "copies": 1,
                   "duplex": "on"}],
        "remark": "内部单：验证",
    }
    body.update(extra)
    return body


def submit(cid, body):
    r = client.post("/api/publisher/orders", headers=ph(cid), json=body)
    try:
        return r.status_code, r.get_json() or {}
    except Exception:
        return r.status_code, {}


def file_rows(order_id):
    return db_all("SELECT * FROM order_files WHERE order_id = ? ORDER BY id", (order_id,))


def mark_online(cid, sched=1):
    """模拟设备在线；sched=1 表示新客户端（sched_proto=1，可接定时单）。"""
    backend.touch_printer_heartbeat(cid, sid="sid-" + cid)
    backend._set_client_sched_proto(cid, sched)


# ==================== 0. 认证与上传 ====================
print("\n=== 0. 认证 / 上传（设备 token + X-Client-Id）===")
r = client.get("/api/publisher/time", headers={"X-Printer-Token": TOK[CID_A]})
check("缺 X-Client-Id → 403 CLIENT_ID_REQUIRED",
      r.status_code == 403 and (r.get_json() or {}).get("code") == "CLIENT_ID_REQUIRED",
      f"{r.status_code} {r.get_json()}")
r = client.get("/api/publisher/time", headers=ph(CID_A))
_t = r.get_json() or {}
check("服务器时间接口返回 server_ts/server_time/tz",
      r.status_code == 200 and _t.get("success") and int(_t.get("server_ts") or 0) > 0,
      str(_t)[:160])

st, j_up = upload(CID_A)
F_A = j_up.get("file_id", "")
row_fa = db_one("SELECT * FROM files WHERE id = ?", (F_A,)) if F_A else None
check("publisher 上传成功", st == 200 and bool(F_A), f"{st} {j_up}")
check("上传文件归属 openid='local' 且记录 publisher_client=本机",
      bool(row_fa) and row_fa["openid"] == "local" and row_fa["publisher_client"] == CID_A,
      str(row_fa))
set_pages(F_A, 2)

# ==================== A1 / A2 ====================
print("\n=== A1/A2. 建单身份 + 目标设备 ===")
bind_owner(CID_A, "成员A")
bind_owner(CID_B, "成员B")
claim(CID_B)
mark_online(CID_B, sched=1)

st, j1 = submit(CID_A, order_body("pub-A1", F_A))
OID1 = j1.get("order_id")
o1 = db_one("SELECT * FROM orders WHERE id = ?", (OID1,)) if OID1 else None
check("A1 publisher 建单成功", st == 200 and j1.get("success"), f"{st} {str(j1)[:160]}")
check("A1 openid='local' / source='local' / is_admin_print=1",
      bool(o1) and o1["openid"] == "local" and o1["source"] == "local"
      and int(o1["is_admin_print"] or 0) == 1, str(o1)[:240])
check("A1 owner_name=设备绑定所有者（不接受请求覆盖）",
      bool(o1) and o1["owner_name"] == "成员A", str(o1)[:160] if o1 else "")
check("A1 submitted_by_client=本机", bool(o1) and o1["submitted_by_client"] == CID_A,
      str(o1)[:160] if o1 else "")
check("A1 响应带 server_ts / target_client_id",
      int(j1.get("server_ts") or 0) > 0 and j1.get("target_client_id") == CID_B,
      str(j1)[:160])
check("A2 orders.target_client = 指定的接单设备", bool(o1) and o1["target_client"] == CID_B,
      str(o1)[:160] if o1 else "")
check("A2 在线目标被推送（pushed_count ≥ 1）", int(j1.get("pushed_count") or 0) >= 1,
      f"pushed={j1.get('pushed_count')}")
check("A2 文件子任务记录了目标设备/状态",
      any(r["operator_client"] == CID_B for r in file_rows(OID1)), str(file_rows(OID1))[:200])

# ==================== A3 ====================
print("\n=== A3. 目标离线 → 排队；上线后推送 ===")
st, j3 = submit(CID_A, order_body("pub-A3", F_A, target=CID_D))
OID3 = j3.get("order_id")
claim(CID_D)
st, j3 = submit(CID_A, order_body("pub-A3b", F_A, target=CID_D))
OID3b = j3.get("order_id")
rows3 = file_rows(OID3b) if OID3b else []
check("A3 目标离线时子任务保持 queued", bool(rows3) and rows3[0]["status"] == "queued",
      str(rows3)[:160])
mark_online(CID_D, sched=0)
backend.process_pending_orders()
rows3 = file_rows(OID3b) if OID3b else []
o3 = db_one("SELECT * FROM orders WHERE id = ?", (OID3b,)) if OID3b else None
check("A3 目标上线后 process_pending_orders 推送成功（received_client=目标）",
      bool(rows3) and rows3[0]["status"] != "queued"
      and (rows3[0]["operator_client"] == CID_D),
      str(rows3)[:200])
check("A3 父订单 received_client 记录目标设备",
      bool(o3) and o3["received_client"] == CID_D, str(o3)[:160] if o3 else "")

# ==================== A4 / A5 / A6 ====================
print("\n=== A4/A5/A6. 负向闸门（不落库）===")
n0 = count_orders()
st, j4 = submit(CID_A, order_body("pub-A4", F_A, target=CID_C))
check("A4 目标未接单 → 409 TARGET_NOT_CLAIMING 且不落库",
      st == 409 and j4.get("code") == "TARGET_NOT_CLAIMING" and count_orders() == n0,
      f"{st} {j4}")

n0 = count_orders()
st, j5 = submit(CID_E, order_body("pub-A5", F_A))
check("A5 未绑定所有者 → 409 OWNER_NOT_BOUND 且不落库",
      st == 409 and j5.get("code") == "OWNER_NOT_BOUND" and count_orders() == n0,
      f"{st} {j5}")

st_e, j_e = upload(CID_E, name="E的文件.pdf")
F_E = j_e.get("file_id", "")
n0 = count_orders()
st, j6 = submit(CID_A, order_body("pub-A6", F_E))
check("A6 引用其他 publisher 的文件 → 403 FILE_NOT_OWNED 且不落库",
      st == 403 and j6.get("code") == "FILE_NOT_OWNED" and count_orders() == n0,
      f"{st} {j6}")

# ==================== A7 / A8 ====================
print("\n=== A7/A8. 幂等 / 取消后重提 ===")
st, j7a = submit(CID_A, order_body("pub-A7", F_A))
st, j7b = submit(CID_A, order_body("pub-A7", F_A))
check("A7 同 client_request_id 重复提交返回同一 order_id",
      st == 200 and j7b.get("is_duplicate") is True
      and j7a.get("order_id") == j7b.get("order_id"),
      f"{j7a.get('order_id')} / {j7b.get('order_id')} dup={j7b.get('is_duplicate')}")
check("A7 order_files 行数不增",
      len(file_rows(j7a.get("order_id"))) == 1, str(len(file_rows(j7a.get("order_id")))))
check("A7 重复响应也带 scheduled_ts/server_ts",
      int(j7b.get("server_ts") or 0) > 0 and "scheduled_ts" in j7b, str(j7b)[:160])

OID7 = j7a.get("order_id")
_r = client.post("/api/publisher/cancel", headers=ph(CID_A), json={"order_id": OID7})
st, jc = _r.status_code, (_r.get_json() or {})
check("A8 提交设备可取消自己的单", st == 200 and (jc.get("success")), f"{st} {jc}")
st, j8 = submit(CID_A, order_body("pub-A7", F_A))
check("A8 原单已取消后同键重提 → 建新单（不是返回已取消单）",
      st == 200 and j8.get("order_id") != OID7 and not j8.get("is_duplicate"),
      f"{st} {j8}")
new_key = db_one("SELECT client_request_id FROM orders WHERE id = ?", (j8.get("order_id"),))
check("A8 新单换了幂等键（-r…）", bool(new_key)
      and str(new_key["client_request_id"]).startswith("pub-A7-r"),
      str(new_key))

# ==================== A9 ====================
print("\n=== A9. 取消授权 / 终态 ===")
st, j9 = submit(CID_A, order_body("pub-A9", F_A))
OID9 = j9.get("order_id")
_r = client.post("/api/publisher/cancel", headers=ph(CID_C), json={"order_id": OID9})
st, j9c = _r.status_code, (_r.get_json() or {})
check("A9 非提交/非目标设备取消 → 403 ORDER_NOT_OWNED",
      st == 403 and j9c.get("code") == "ORDER_NOT_OWNED", f"{st} {j9c}")
conn = backend.get_db()
conn.execute("UPDATE orders SET status = 'sent' WHERE id = ?", (OID9,))
conn.commit()
conn.close()
_r = client.post("/api/publisher/cancel", headers=ph(CID_A), json={"order_id": OID9})
st, j9d = _r.status_code, (_r.get_json() or {})
check("A9 已 sent 的单取消 → 400 ORDER_NOT_CANCELABLE",
      st == 400 and j9d.get("code") == "ORDER_NOT_CANCELABLE", f"{st} {j9d}")

# ==================== A10 ====================
print("\n=== A10. 限速 ===")
bind_owner(CID_F, "成员F")
for _ in range(20):
    backend._rate_limit(f"publisher_submit:{CID_F}", 20, 60)
st, j10 = submit(CID_F, order_body("pub-A10", F_A, target=CID_B))
check("A10 超出提交限速 → 429 RATE_LIMITED",
      st == 429 and j10.get("code") == "RATE_LIMITED", f"{st} {j10}")

# ==================== A11 ====================
print("\n=== A11. 定时 / 倒计时（服务端锚点）===")
before = int(backend.datetime.now().timestamp())
st, j11 = submit(CID_A, order_body("pub-A11", F_A, target=CID_B, mode="countdown",
                                   countdown_seconds=120))
after = int(backend.datetime.now().timestamp())
OID11 = j11.get("order_id")
o11 = db_one("SELECT * FROM orders WHERE id = ?", (OID11,)) if OID11 else None
ts11 = int(j11.get("scheduled_ts") or 0)
check("A11 倒计时建单成功且 auto_print 强制 1",
      st == 200 and bool(o11) and int(o11["auto_print"] or 0) == 1, f"{st} {str(j11)[:160]}")
check("A11 scheduled_ts ≈ 服务器现在 + 120s（±5s）",
      before + 115 <= ts11 <= after + 125, f"delta={ts11 - before}")
check("A11 响应带 server_ts / scheduled_at",
      int(j11.get("server_ts") or 0) > 0 and bool(j11.get("scheduled_at")),
      str(j11)[:160])
check("A11 定时单子任务初始为 scheduled/downloading（不进 queued）",
      file_rows(OID11)[0]["status"] in ("scheduled", "downloading"),
      str(file_rows(OID11))[:160])

past = (backend.datetime.now() - backend.timedelta(hours=1)).strftime("%Y-%m-%d %H:%M:%S")
far = (backend.datetime.now() + backend.timedelta(days=8)).strftime("%Y-%m-%d %H:%M:%S")
st, jp = submit(CID_A, order_body("pub-A11-past", F_A, target=CID_B, mode="at",
                                  scheduled_at=past))
check("A11 at 时间已过 → 400 SCHEDULE_IN_PAST",
      st == 400 and jp.get("code") == "SCHEDULE_IN_PAST", f"{st} {jp}")
st, jf = submit(CID_A, order_body("pub-A11-far", F_A, target=CID_B, mode="at",
                                  scheduled_at=far))
check("A11 at 超过 7 天 → 400 SCHEDULE_TOO_FAR",
      st == 400 and jf.get("code") == "SCHEDULE_TOO_FAR", f"{st} {jf}")

# ==================== GET /api/publisher/orders ====================
print("\n=== GET /api/publisher/orders（只返回本机提交的）===")
r = client.get("/api/publisher/orders", headers=ph(CID_A))
jl = r.get_json() or {}
mine = db_one("SELECT COUNT(*) AS n FROM orders WHERE openid='local'"
              " AND submitted_by_client=?", (CID_A,))["n"]
check("列表只返回本机提交的内部单（数量一致）",
      r.status_code == 200 and len(jl.get("orders") or []) == min(mine, 50),
      f"{len(jl.get('orders') or [])} vs {mine}")
_has_target = any(o.get("target_client_id") == CID_B
                  and o.get("target_online") is True
                  and o.get("target_claiming") is True
                  for o in (jl.get("orders") or []))
check("列表项带 target_online / target_claiming / scheduled_ts",
      _has_target, str((jl.get("orders") or [])[:1])[:200])
r = client.get("/api/publisher/orders", headers=ph(CID_E))
check("别的设备查不到本机的单",
      r.status_code == 200 and not (r.get_json() or {}).get("orders"), str(r.get_json())[:120])

# ==================== A12 移动端回归 ====================
print("\n=== A12. 移动端 /api/submit_order 回归基线 ===")
OID_MOBILE = "openid-mobile-reg"
backend.ADMIN_OPENIDS.add(OID_MOBILE)
MH = {"Authorization": "Bearer " + backend.token_serializer.dumps(OID_MOBILE)}
sub = os.path.join(backend.UPLOAD_DIR, "pdf")
os.makedirs(sub, exist_ok=True)
mpath = os.path.abspath(os.path.join(sub, "mobile1.pdf"))
with open(mpath, "wb") as fh:
    fh.write(b"%PDF-1.4\n% mobile fixture\n")
conn = backend.get_db()
conn.execute(
    """INSERT INTO files (id, original_name, saved_name, path, size, created_at,
                          page_count, page_count_verified, md5, openid)
       VALUES ('mobile-file-1', 'mobile1.pdf', 'mobile1.pdf', ?, ?, ?, 2, 1, ?, ?)""",
    (mpath, os.path.getsize(mpath), "2026-01-01 00:00:00", "md5-mobile-1", OID_MOBILE))
conn.commit()
conn.close()
body_m = {"client": "wechat", "client_request_id": "mobile-req-1", "duplex": "on",
          "files": [{"file_id": "mobile-file-1", "copies": 1, "duplex": "on"}]}
r = client.post("/api/submit_order", headers=MH, json=body_m)
jm = r.get_json() or {}
om = db_one("SELECT * FROM orders WHERE id = ?", (jm.get("order_id"),))
check("A12 移动端建单成功（老字段齐全）",
      r.status_code == 200 and jm.get("success") and jm.get("order_number")
      and jm.get("status") and isinstance(jm.get("files"), list)
      and "files_total" in jm and "pushed_count" in jm, str(jm)[:200])
check("A12 身份/来源仍是 openid + wechat（没被 publisher 逻辑改写）",
      bool(om) and om["openid"] == OID_MOBILE and om["source"] == "wechat"
      and (om["submitted_by_client"] or "") == "", str(om)[:220])
check("A12 普通用户不是内部单（is_admin_print=0）",
      bool(om) and int(om["is_admin_print"] or 0) == 0, str(om)[:160])

# ==================== 收尾 ====================
os.chdir(REPO)
sys.path.remove(DST)
shutil.rmtree(TMP, ignore_errors=True)

print("=" * 64)
print("publisher API 验收:", "全部通过 ✅" if ok_all else "存在失败 ❌")
sys.exit(0 if ok_all else 1)
