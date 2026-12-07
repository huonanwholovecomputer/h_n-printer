# -*- coding: utf-8 -*-
"""验收 · 提交云端订单 P2：定时能力位 sched_proto / 服务端锚点 / HTTP 预约拉取

设计文档：docs/本地打印工具_云端订单提交_设计方案_2026-12-07.md（§4.4 / §7.1 B1–B10）

钉住的事实：
  B1  at 绝对时间在 now+60s..now+7d 内接受；过去/太远/格式错 400
  B2  countdown 1..604800 接受；0/负数/超上限 400；scheduled_ts ≈ 服务器现在+N 秒（±3s）
  B3  定时单 auto_print 强制 1（传 0 也 1）；子任务初始 scheduled/downloading（不进 queued）
  B4  目标当前连接 sched_proto=0 → 409 TARGET_NO_SCHEDULE 且不落库；
      devices.json 记历史最大值（旧客户端重连不降级）；claiming_devices 下发 sched_proto
  B5  旧客户端在线（当前连接 sched_proto=0）：process_scheduled_orders 不推送、保持 scheduled
  B6  定时单目标离线 → 保持 scheduled；上线且 sched_proto=1 后阶段①推送成功
  B7  HTTP 拉取：只剩 pull 时 scheduled 任务被拉取并置 downloading，带 scheduled_ts/server_ts
  B8  到点 start_print 幂等：重复扫描只发一次；不判失败
  B9  冻结（schedule_frozen=1）到点不发 start_print；解冻后补发
  B10 目标站点声明 duplex=none + 双面文件 → 409 TARGET_NO_DUPLEX

用法: python other/tests/verify_publisher_schedule.py     （exit 0 = 全绿）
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


TMP = tempfile.mkdtemp(prefix="hn_pub_sched_")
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
PUB = "SCHED-PUB-01"
NEW = "SCHED-NEW-01"      # 新客户端（sched_proto=1）
OLD = "SCHED-OLD-01"      # 旧客户端（当前连接 0，历史曾 1）
OFF = "SCHED-OFF-01"      # 离线目标
PULL = "SCHED-PULL-01"    # 只用 HTTP 拉取的目标


def issue(cid):
    tok, _ = backend.issue_device_token(cid, label=cid, scopes=["print", "admin"])
    return tok


TOK = {cid: issue(cid) for cid in (PUB, NEW, OLD, OFF, PULL)}


def ph(cid):
    return {"X-Printer-Token": TOK[cid], "X-Client-Id": cid}


def claim(cid):
    r = client.post("/api/printer/claim", headers=ph(cid), json={"client_id": cid})
    return r.status_code, r.get_json() or {}


def bind(cid, name):
    r = client.post("/api/printer/bind_owner", headers=ph(cid),
                    json={"client_id": cid, "owner_name": name})
    return r.status_code, r.get_json() or {}


def mark_online(cid, sched):
    backend.touch_printer_heartbeat(cid, sid="sid-" + cid)
    backend._set_client_sched_proto(cid, sched)


def mark_offline(cid):
    with backend.printer_clients_lock:
        backend.printer_clients.pop(cid, None)


def db_one(sql, args=()):
    conn = backend.get_db()
    row = conn.execute(sql, args).fetchone()
    conn.close()
    return dict(row) if row else None


def count_orders():
    return db_one("SELECT COUNT(*) AS n FROM orders")["n"]


def upload():
    r = client.post("/api/publisher/upload", headers=ph(PUB),
                    data={"file": (io.BytesIO(b"%PDF-1.4\n% sched fixture\n"), "sched.pdf")},
                    content_type="multipart/form-data")
    j = r.get_json() or {}
    fid = j.get("file_id", "")
    if fid:
        conn = backend.get_db()
        conn.execute("UPDATE files SET page_count = 2, page_count_verified = 1 WHERE id = ?",
                     (fid,))
        conn.commit()
        conn.close()
    return r.status_code, j


def submit(key, target, mode="at", **extra):
    body = {
        "client_request_id": key,
        "target_client_id": target,
        "schedule_mode": mode,
        "duplex": "on",
        "files": [{"file_id": FILE_ID, "file": "sched.pdf", "copies": 1, "duplex": "on"}],
    }
    body.update(extra)
    r = client.post("/api/publisher/orders", headers=ph(PUB), json=body)
    try:
        return r.status_code, r.get_json() or {}
    except Exception:
        return r.status_code, {}


def of_row(order_id):
    return db_one("SELECT * FROM order_files WHERE order_id = ? ORDER BY id LIMIT 1", (order_id,))


def at_str(seconds_from_now):
    return (backend.datetime.now() + backend.timedelta(seconds=seconds_from_now)).strftime(
        "%Y-%m-%d %H:%M:%S")


bind(PUB, "成员S")
for _c in (NEW, OLD, OFF, PULL):
    bind(_c, "成员X")
    claim(_c)

# 历史能力：全部曾声明 sched_proto=1（用于离线目标提交时按历史值放行）
for _c in (NEW, OLD, OFF, PULL):
    backend.register_device(_c, sched_proto=1)
mark_online(NEW, 1)
mark_online(OLD, 0)
mark_offline(OFF)
mark_offline(PULL)

st, j_up = upload()
FILE_ID = j_up.get("file_id", "")
check("前置：publisher 上传成功", st == 200 and bool(FILE_ID), f"{st} {j_up}")

# ==================== B1 ====================
print("\n=== B1. at 绝对时间边界 ===")
st, j = submit("s-b1-ok", NEW, scheduled_at=at_str(120))
check("B1 now+120s 接受", st == 200 and j.get("success"), f"{st} {str(j)[:140]}")
st, j = submit("s-b1-past", NEW, scheduled_at=at_str(-60))
check("B1 过去时间 → 400 SCHEDULE_IN_PAST",
      st == 400 and j.get("code") == "SCHEDULE_IN_PAST", f"{st} {j}")
st, j = submit("s-b1-far", NEW, scheduled_at=at_str(8 * 86400))
check("B1 超过 7 天 → 400 SCHEDULE_TOO_FAR",
      st == 400 and j.get("code") == "SCHEDULE_TOO_FAR", f"{st} {j}")
st, j = submit("s-b1-bad", NEW, scheduled_at="2026/12/07 21:30")
check("B1 格式错 → 400 SCHEDULE_INVALID",
      st == 400 and j.get("code") == "SCHEDULE_INVALID", f"{st} {j}")

# ==================== B2 ====================
print("\n=== B2. countdown 边界与服务端锚点 ===")
_before = int(backend.datetime.now().timestamp())
st, j = submit("s-b2-90", NEW, mode="countdown", countdown_seconds=90)
_after = int(backend.datetime.now().timestamp())
ts = int(j.get("scheduled_ts") or 0)
check("B2 90 秒接受且 scheduled_ts ≈ 服务器现在+90（±3s）",
      st == 200 and _before + 87 <= ts <= _after + 93, f"{st} delta={ts - _before}")
st, j = submit("s-b2-1", NEW, mode="countdown", countdown_seconds=1)
check("B2 1 秒接受", st == 200, f"{st} {str(j)[:120]}")
st, j = submit("s-b2-0", NEW, mode="countdown", countdown_seconds=0)
check("B2 0 秒 → 400 COUNTDOWN_RANGE",
      st == 400 and j.get("code") == "COUNTDOWN_RANGE", f"{st} {j}")
st, j = submit("s-b2-max", NEW, mode="countdown", countdown_seconds=604801)
check("B2 7 天+1 秒 → 400 COUNTDOWN_RANGE",
      st == 400 and j.get("code") == "COUNTDOWN_RANGE", f"{st} {j}")

# ==================== B3 ====================
print("\n=== B3. 定时单强制无障碍 ===")
st, j = submit("s-b3-auto0", NEW, mode="countdown", countdown_seconds=300, auto_print=0)
o3 = db_one("SELECT * FROM orders WHERE id = ?", (j.get("order_id"),)) if j.get("order_id") else None
check("B3 传 auto_print=0 也被强制为 1",
      st == 200 and bool(o3) and int(o3["auto_print"] or 0) == 1, f"{st} {o3}")
check("B3 子任务初始 scheduled/downloading（不进 queued）",
      bool(o3) and (of_row(o3["id"]) or {}).get("status") in ("scheduled", "downloading"),
      str(of_row(o3["id"]) if o3 else None))

# ==================== B4 ====================
print("\n=== B4. sched_proto 能力闸门 / 历史最大值 / 下发 ===")
n0 = count_orders()
st, j = submit("s-b4-old", OLD, scheduled_at=at_str(600))
check("B4 目标当前连接 sched_proto=0 → 409 TARGET_NO_SCHEDULE 且不落库",
      st == 409 and j.get("code") == "TARGET_NO_SCHEDULE" and count_orders() == n0,
      f"{st} {j}")
backend.register_device(OLD, sched_proto=0)
_dev = backend.load_devices().get(OLD) or {}
check("B4 devices.json 记历史最大值（旧客户端 0 不降级）",
      int(_dev.get("sched_proto", 0) or 0) == 1, str(_dev.get("sched_proto")))
r = client.get("/api/claiming_devices")
_devs = {d["client_id"]: d for d in (r.get_json() or {}).get("devices", [])}
check("B4 claiming_devices 下发 sched_proto（在线取本次连接值）",
      _devs.get(NEW, {}).get("sched_proto") == 1 and _devs.get(OLD, {}).get("sched_proto") == 0,
      {k: v.get("sched_proto") for k, v in _devs.items()})
r = client.get("/api/printer/devices", headers=ph(PUB))
_pdevs = {d["client_id"]: d for d in (r.get_json() or {}).get("devices", [])}
check("B4 /api/printer/devices 也带 sched_proto",
      _pdevs.get(NEW, {}).get("sched_proto") == 1, str(_pdevs.get(NEW)))

# ==================== B5 / B6 ====================
print("\n=== B5/B6. 旧客户端不推；离线排队→上线（新客户端）后推送 ===")
st, j5 = submit("s-b5-offline", OFF, scheduled_at=at_str(600))
OID5 = j5.get("order_id")
check("B5 目标离线时定时单落为 scheduled（不推送）",
      st == 200 and (of_row(OID5) or {}).get("status") == "scheduled",
      f"{st} {str(of_row(OID5))[:140]}")
mark_online(OFF, 0)   # 上线但仍是旧客户端
backend.process_scheduled_orders()
check("B5 旧客户端在线 → 扫描器不推送、保持 scheduled",
      (of_row(OID5) or {}).get("status") == "scheduled", str(of_row(OID5))[:140])
backend._set_client_sched_proto(OFF, 1)   # 升级成新客户端
backend.process_scheduled_orders()
check("B6 sched_proto=1 后阶段①推送成功（downloading）",
      (of_row(OID5) or {}).get("status") == "downloading", str(of_row(OID5))[:140])

# ==================== B7 ====================
print("\n=== B7. HTTP 拉取补预约阶段①（socket 不可用）===")
mark_offline(PULL)
st, j7 = submit("s-b7-pull", PULL, scheduled_at=at_str(900))
OID7 = j7.get("order_id")
check("B7 前置：目标离线 → scheduled", (of_row(OID7) or {}).get("status") == "scheduled",
      str(of_row(OID7))[:120])
r = client.get("/api/pull_queued_orders",
               headers={"X-Printer-Token": TOK[PULL]},
               query_string={"client_id": PULL, "device_name": "pull-test", "sched_proto": "1"})
jp = r.get_json() or {}
items = jp.get("orders") or []
it = items[0] if items else {}
check("B7 无 queued 任务时拉到 scheduled 任务", r.status_code == 200 and len(items) == 1,
      f"{r.status_code} {str(jp)[:160]}")
check("B7 拉取项带 schedule_mode / scheduled_ts / server_ts",
      it.get("schedule_mode") not in (None, "", "now") and int(it.get("scheduled_ts") or 0) > 0
      and int(it.get("server_ts") or 0) > 0, str(it)[:200])
check("B7 任务被置 downloading 并记录领取设备",
      (of_row(OID7) or {}).get("status") == "downloading"
      and (of_row(OID7) or {}).get("operator_client") == PULL,
      str(of_row(OID7))[:140])

# ==================== B8 / B9 ====================
print("\n=== B8/B9. start_print 幂等 / 冻结 ===")


def make_waiting(key, frozen=0):
    st, j = submit(key, NEW, scheduled_at=at_str(600))
    oid = j.get("order_id")
    conn = backend.get_db()
    conn.execute("UPDATE order_files SET status = 'waiting' WHERE order_id = ?", (oid,))
    conn.execute("UPDATE orders SET status = 'waiting', scheduled_at = ?, schedule_frozen = ?"
                 " WHERE id = ?", (at_str(-30), frozen, oid))
    conn.commit()
    conn.close()
    return oid


_sent = []
_orig_emit = backend.socketio.emit


def _counting_emit(event, *a, **k):
    if event == "start_print":
        _sent.append(k.get("to"))
    return _orig_emit(event, *a, **k)


backend.socketio.emit = _counting_emit
try:
    OID8 = make_waiting("s-b8")
    backend.process_scheduled_orders()
    backend.process_scheduled_orders()
    check("B8 到点 start_print 只发一次（重复扫描不重复发送）", len(_sent) == 1, _sent)
    check("B8 发完仍等待设备回报（不判失败）",
          (db_one("SELECT status FROM orders WHERE id = ?", (OID8,)) or {}).get("status")
          == "waiting", "")

    _sent.clear()
    OID9 = make_waiting("s-b9", frozen=1)
    backend.process_scheduled_orders()
    check("B9 冻结时到点不发 start_print",
          len(_sent) == 0 and (db_one("SELECT status FROM orders WHERE id = ?", (OID9,))
                               or {}).get("status") == "waiting", _sent)
    conn = backend.get_db()
    conn.execute("UPDATE orders SET schedule_frozen = 0 WHERE id = ?", (OID9,))
    conn.commit()
    conn.close()
    backend.process_scheduled_orders()
    check("B9 解冻后补发 start_print", len(_sent) == 1, _sent)
finally:
    backend.socketio.emit = _orig_emit

# ==================== B10 ====================
print("\n=== B10. 单面站点 + 双面单 ===")
_orig_caps = backend._station_capability_map
backend._station_capability_map = lambda: {NEW: {"duplex": "none", "status": "active",
                                                 "paused": False}}
try:
    n0 = count_orders()
    st, j = submit("s-b10", NEW, scheduled_at=at_str(600))
    check("B10 目标声明仅单面 + 双面文件 → 409 TARGET_NO_DUPLEX 且不落库",
          st == 409 and j.get("code") == "TARGET_NO_DUPLEX" and count_orders() == n0,
          f"{st} {j}")
finally:
    backend._station_capability_map = _orig_caps

# ==================== 收尾 ====================
os.chdir(REPO)
sys.path.remove(DST)
shutil.rmtree(TMP, ignore_errors=True)

print("=" * 64)
print("publisher 定时/能力位验收:", "全部通过 ✅" if ok_all else "存在失败 ❌")
sys.exit(0 if ok_all else 1)
