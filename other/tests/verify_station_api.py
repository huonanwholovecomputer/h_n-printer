#!/usr/bin/env python3
"""站点事件 API（T2）验收：POST /api/station/event 的兼容性 / 幂等 / stage 单调 / 事务。

跑法（硬验收 A，仓库根目录）：
    PYTHONPATH= PYTHONIOENCODING=utf-8 python other/tests/verify_station_api.py

判定：退出码 0 = 全绿；任何一条 check 失败 = 1（--mutate 模式返回子进程退出码）。
约束：纯标准库 + Flask test_client；后端整目录复制到**临时目录**再 import，
      不连生产、不联网、不动工作区里的 orders.db；单次运行 < 90s（脚本会打印耗时）。

覆盖（对应任务书的 a–d）：
  a. 桩站点用 local_print_tool/station/protocol.build_* 构造 **T3 形状** 事件
     （job_runner 的 build_push 不传 message_id，protocol.Message 会自动补 uuid；
     服务端仍防御「id 为空串」的旧包），逐事件断言 order_files.stage / status、
     orders 聚合状态、station_batches 账本；
  b. 同一事件投两次 → 第二次 200 + duplicate=true + 零副作用；同批次换 event id
     再投仍按批次幂等；另起**子进程**（等价重启）重放，证明去重表在 DB 里；
  c. 错 token→403、未知站点/任务→404、批次冲突/ stage 倒退→409 且不写库、
     畸形信封→400；
  d. station_protocol.py 与站点侧 protocol.py 的词表漂移断言（无漂移）。

改坏自证（T2 报告第 6 条）：
    python other/tests/verify_station_api.py --mutate stage_guard_off  → 期望 exit != 0
    python other/tests/verify_station_api.py --mutate dedupe_off       → 期望 exit != 0
变异只发生在**临时副本**上，工作区文件 SHA256 不变；恢复方式 = 再跑一次无参命令。
"""

from __future__ import annotations

import hashlib
import json
import os
import shutil
import subprocess
import sys
import tempfile
import time
import traceback
import uuid

REPO = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
SRC = os.path.join(REPO, "mobile_apps", "printer-backend")
STATION_PY_DIR = os.path.join(REPO, "local_print_tool", "station")
EVENT_PATH = "/api/station/event"
STATION = "STATION-PROBE-01"
TOKEN = "station-probe-token"

IGNORE = shutil.ignore_patterns(
    "__pycache__", "*.pyc", "orders.db", "orders.db-*", "users.db", "users.db-*",
    "uploads", "logs", "venv", ".venv", "config.py", "devices.json",
    "device_secrets.json", "stack_intent.json", "device_pin_order.json",
    "printer_claim.json", "recent_orders_config.json",
)

RESULTS = []
STARTED = 0.0


def check(name, cond, detail=""):
    ok = bool(cond)
    RESULTS.append((ok, name, str(detail)))
    line = "  [%s] %s" % ("PASS" if ok else "FAIL", name)
    if detail and not ok:
        line += "   ← %s" % (detail,)
    print(line)
    return ok


def section(title):
    print("\n== %s ==" % title)


def _sha256(path):
    h = hashlib.sha256()
    with open(path, "rb") as fp:
        for chunk in iter(lambda: fp.read(65536), b""):
            h.update(chunk)
    return h.hexdigest()


# ---------------------------------------------------------------------------
# 临时后端副本 / 变异
# ---------------------------------------------------------------------------

def copy_backend(mutation=None):
    tmp = tempfile.mkdtemp(prefix="verify_station_api_")
    dst = os.path.join(tmp, "printer-backend")
    shutil.copytree(SRC, dst, ignore=IGNORE)
    if mutation:
        old, new = MUTATIONS[mutation]
        path = os.path.join(dst, "station_api.py")
        text = open(path, encoding="utf-8").read()
        if text.count(old) != 1:
            print("[MUTATE] 锚点出现 %d 次（要求 1 次），无法制造变异" % text.count(old))
            sys.exit(2)
        with open(path, "w", encoding="utf-8", newline="") as fp:
            fp.write(text.replace(old, new, 1))
        print("[MUTATE] %s 已注入临时副本（工作区文件未改动）" % mutation)
    return tmp, dst


# 变异锚点（都是 station_api.py 里的关键闸门；锚点必须唯一出现一次）
MUTATIONS = {
    # 幂等去重闸门：命中已存在 dedupe_key 时短路成「重复」
    "dedupe_off": (
        "        if ins.rowcount == 0:\n"
        "            return _duplicate_result(conn, station_id, kind, batch_id, task_ids)",
        "        if False and ins.rowcount == 0:\n"
        "            return _duplicate_result(conn, station_id, kind, batch_id, task_ids)",
    ),
    # stage 单调守卫：目标序号小于当前序号 → 拒绝
    "stage_guard_off": (
        "            if target_rank < current_rank:\n"
        "                raise _Reject(",
        "            if False and target_rank < current_rank:\n"
        "                raise _Reject(",
    ),
}


# ---------------------------------------------------------------------------
# 装配
# ---------------------------------------------------------------------------

def load_harness(dst):
    """在临时目录里 import 后端 + 站点 protocol（T3 发包用的同一份实现）。"""
    sys.path.insert(0, STATION_PY_DIR)
    import protocol as PT  # noqa: N813

    sys.path.insert(0, dst)
    os.chdir(dst)
    os.environ["FLASK_ENV"] = "development"
    import app as backend  # noqa: N813

    backend.PRINTER_TOKEN = TOKEN
    backend.init_db()
    backend.register_device(STATION, "验证工位", None, 0)

    import station_api as station  # noqa: N813 —— app.py 末尾注册段已注入依赖

    station.ensure_schema()
    return PT, backend, station


class Probe:
    def __init__(self, PT, backend, station):
        self.PT = PT
        self.backend = backend
        self.station = station
        self.client = backend.app.test_client()

    # ---- DB ----
    def rows(self, sql, args=()):
        conn = self.backend.get_db()
        try:
            return conn.execute(sql, args).fetchall()
        finally:
            conn.close()

    def one(self, sql, args=()):
        rows = self.rows(sql, args)
        return rows[0] if rows else None

    def scalar(self, sql, args=()):
        row = self.one(sql, args)
        return None if row is None else row[0]

    def file_row(self, task_id):
        return self.one("SELECT id, order_id, status, stage, batch_id, sheets_expected,"
                        " sheets_counted, reject_reason FROM order_files WHERE id = ?",
                        (task_id,))

    def order_row(self, order_id):
        return self.one("SELECT id, status, print_started_at, station_id, manual_status_by,"
                        " manual_status_at FROM orders WHERE id = ?", (order_id,))

    def event_count(self):
        return self.scalar("SELECT COUNT(*) FROM station_events")

    def events_for(self, dedupe_key):
        return self.rows("SELECT * FROM station_events WHERE dedupe_key = ?", (dedupe_key,))

    # ---- 数据 ----
    def make_order(self, order_id, task_id, status="printing", file_status="waiting",
                   stage="", batch_id="", reject_reason=""):
        conn = self.backend.get_db()
        try:
            conn.execute(
                "INSERT INTO orders (id, file_id, file, copies, status, created_at,"
                " page_count, total_price) VALUES (?,?,?,?,?,?,?,?)",
                (order_id, "", "probe-%d.pdf" % order_id, 1, status,
                 "2026-12-04 20:00:00", 1, 0.0),
            )
            conn.execute(
                "INSERT INTO order_files (id, order_id, file_id, file_name, copies, page_count,"
                " status, created_at, stage, batch_id, reject_reason)"
                " VALUES (?,?,?,?,?,?,?,?,?,?,?)",
                (task_id, order_id, "", "probe-%d.pdf" % order_id, 1, 1, file_status,
                 "2026-12-04 20:00:00", stage, batch_id, reject_reason),
            )
            if batch_id:
                conn.execute(
                    "INSERT OR IGNORE INTO station_batches (batch_id, station_id, task_id,"
                    " order_id, stage, created_at, updated_at) VALUES (?,?,?,?,?,?,?)",
                    (batch_id, STATION, task_id, order_id, stage or "planned",
                     "2026-12-04 20:00:00", "2026-12-04 20:00:00"),
                )
            conn.commit()
        finally:
            conn.close()

    def batch_row(self, batch_id):
        return self.one("SELECT * FROM station_batches WHERE batch_id = ?", (batch_id,))

    # ---- 请求 ----
    def post(self, msg, token=TOKEN, headers=None, raw=None):
        hdrs = {
            "X-Station-API": "1",
            "X-Printer-Token": token,
            "Content-Type": "application/json; charset=utf-8",
        }
        if headers:
            hdrs.update(headers)
        body = raw if raw is not None else self.PT.encode(msg)
        if isinstance(body, str):
            body = body.encode("utf-8")
        return self.client.post(EVENT_PATH, data=body, headers=hdrs)

    def build(self, kind, task_id=None, batch_id="", data=None, message_id="", station=STATION):
        payload = {}
        if task_id is not None:
            payload["task_id"] = task_id
        payload.update(data or {})
        kwargs = {"batch_id": batch_id, "station_id": station}
        if message_id:
            kwargs["message_id"] = message_id
        return self.PT.build_push(kind, data=payload, **kwargs)


def expect(name, resp, status, code=None):
    body = resp.get_json(silent=True) or {}
    ok = (resp.status_code == status)
    if code is not None:
        ok = ok and (body.get("code") == code)
    detail = "HTTP %s body=%s" % (resp.status_code, json.dumps(body, ensure_ascii=False)[:300])
    check(name, ok, detail)
    return body


def row_dict(row):
    return {} if row is None else {key: row[key] for key in row.keys()}


# ---------------------------------------------------------------------------
# 主流程
# ---------------------------------------------------------------------------

def run_checks(probe):
    PT, backend, station = probe.PT, probe.backend, probe.station
    B1 = str(uuid.uuid5(uuid.NAMESPACE_URL, "probe|batch|1"))
    B2 = str(uuid.uuid5(uuid.NAMESPACE_URL, "probe|batch|2"))
    B3 = str(uuid.uuid5(uuid.NAMESPACE_URL, "probe|batch|3"))
    B4 = str(uuid.uuid5(uuid.NAMESPACE_URL, "probe|batch|4"))
    B5 = str(uuid.uuid5(uuid.NAMESPACE_URL, "probe|batch|5"))
    B6 = str(uuid.uuid5(uuid.NAMESPACE_URL, "probe|batch|6"))
    B9 = str(uuid.uuid5(uuid.NAMESPACE_URL, "probe|batch|9"))

    # ---------------------------------------------------------------- a
    section("a. T3 形状事件 → stage / 状态（happy path）")
    T1, O1 = 9101, 8101
    probe.make_order(O1, T1, status="printing", file_status="waiting")

    r = probe.post(probe.build(PT.Event.START_PRINTING, T1, B1))
    expect("a1 start_printing → 200", r, 200)
    row = probe.file_row(T1)
    check("a1 order_files.stage = printing_pass1", row["stage"] == PT.Stage.PRINTING_PASS1, row["stage"])
    check("a1 order_files.status = printing", row["status"] == "printing", row["status"])
    check("a1 orders.print_started_at 已写（服务器时钟）",
          bool(probe.order_row(O1)["print_started_at"]), probe.order_row(O1)["print_started_at"])
    check("a1 orders.station_id 已写", probe.order_row(O1)["station_id"] == STATION,
          probe.order_row(O1)["station_id"])
    check("a1 batch 绑定到任务", row["batch_id"] == B1, row["batch_id"])
    check("a1 station_batches 已建（stage=printing_pass1）",
          probe.batch_row(B1)["stage"] == PT.BatchStage.PRINTING_PASS1,
          probe.batch_row(B1)["stage"])

    r = probe.post(probe.build(PT.Event.PASS1_DONE, T1, B1,
                               data={"task_ids": [T1], "task_id": T1,
                                     "sheets_expected": 3, "sheets": 3}))
    expect("a2 pass1_done → 200", r, 200)
    row = probe.file_row(T1)
    check("a2 stage = awaiting_flip", row["stage"] == PT.Stage.AWAITING_FLIP, row["stage"])
    check("a2 pass1_done_at 已写", bool(probe.scalar(
        "SELECT pass1_done_at FROM order_files WHERE id = ?", (T1,))))
    check("a2 sheets_expected / counted = 3",
          (row["sheets_expected"], row["sheets_counted"]) == (3, 3),
          (row["sheets_expected"], row["sheets_counted"]))
    check("a2 batch 账本 stage = awaiting_flip",
          probe.batch_row(B1)["stage"] == PT.BatchStage.AWAITING_FLIP,
          probe.batch_row(B1)["stage"])

    r = probe.post(probe.build(PT.Event.PASS2_START, T1, B1))
    expect("a3 pass2_start → 200", r, 200)
    check("a3 stage = printing_pass2",
          probe.file_row(T1)["stage"] == PT.Stage.PRINTING_PASS2,
          probe.file_row(T1)["stage"])

    # T3 真实形状：job_runner._success_message 调 build_push 没传 message_id，
    # protocol.Message 构造器会自动补一个 uuid（不是空串）—— 线上 id 恒有值。
    success_msg = probe.build(PT.Event.PRINT_SUCCESS, T1, B1,
                              data={"task_id": T1, "batch_id": B1, "order_id": O1,
                                    "page_count": 1, "sheets": 3, "dry_run": True,
                                    "file_name": "probe-8101.pdf"})
    check("a4 T3 发包 id 是 protocol 自动补的 uuid（真实形状）",
          str(uuid.UUID(success_msg.message_id)) == success_msg.message_id,
          success_msg.message_id)
    r = probe.post(success_msg)
    body = expect("a4 print_success（T3 形状）→ 200", r, 200)
    check("a4 首次投递 duplicate=false / applied=true",
          body.get("duplicate") is False and body.get("applied") is True, body)
    row = probe.file_row(T1)
    check("a4 stage = printed", row["stage"] == PT.Stage.PRINTED, row["stage"])
    check("a4 order_files.status = sent（设备终裁）", row["status"] == "sent", row["status"])
    check("a4 orders 聚合 = sent", probe.order_row(O1)["status"] == "sent",
          probe.order_row(O1)["status"])
    check("a4 batch 账本 stage = done", probe.batch_row(B1)["stage"] == PT.BatchStage.DONE,
          probe.batch_row(B1)["stage"])
    check("a4 batch.printed_at 已写", bool(probe.batch_row(B1)["printed_at"]))

    section("a5 print_fail 刻意不对称（不覆盖 sent；覆盖 queued）")
    T2, O2 = 9102, 8102
    probe.make_order(O2, T2, status="sent", file_status="sent")
    r = probe.post(probe.build(PT.Event.PRINT_FAIL, T2, B2,
                               data={"task_id": T2, "batch_id": B2, "code": "PAPER_JAM",
                                     "message": "卡纸"}))
    body = expect("a5 迟到的 print_fail → 200", r, 200)
    check("a5 已 sent 不被失败回报降级", probe.file_row(T2)["status"] == "sent",
          probe.file_row(T2)["status"])
    check("a5 applied=false（没有副作用）", body.get("applied") is False, body)

    T3, O3 = 9103, 8103
    probe.make_order(O3, T3, status="printing", file_status="queued")
    r = probe.post(probe.build(PT.Event.PRINT_FAIL, T3, B3,
                               data={"task_id": T3, "batch_id": B3, "code": "PAPER_JAM",
                                     "message": "卡纸"}))
    body = expect("a5 工作态 print_fail → 200", r, 200)
    row = probe.file_row(T3)
    check("a5 queued → failed", row["status"] == "failed", row["status"])
    check("a5 reject_reason 记录原因", (row["reject_reason"] or "").startswith("打印失败"),
          row["reject_reason"])
    check("a5 orders 聚合 = failed", probe.order_row(O3)["status"] == "failed",
          probe.order_row(O3)["status"])
    check("a5 batch 账本 stage = aborted",
          probe.batch_row(B3)["stage"] == PT.BatchStage.ABORTED, probe.batch_row(B3)["stage"])

    section("a6 硬规矩 6：设备是最终裁决者（print_success 覆盖人工终态）")
    T4, O4 = 9104, 8104
    probe.make_order(O4, T4, status="canceled", file_status="canceled", reject_reason="旧失败文案")
    conn = backend.get_db()
    conn.execute("UPDATE orders SET manual_status_by = 'admin-probe',"
                 " manual_status_at = '2026-12-04 20:30:00' WHERE id = ?", (O4,))
    conn.commit()
    conn.close()
    r = probe.post(probe.build(PT.Event.PRINT_SUCCESS, T4, B4,
                               data={"task_id": T4, "batch_id": B4, "order_id": O4,
                                     "sheets": 1}))
    expect("a6 canceled 单的 print_success → 200", r, 200)
    row = probe.file_row(T4)
    order = probe.order_row(O4)
    check("a6 canceled → sent（出纸即入账）", row["status"] == "sent", row["status"])
    check("a6 reject_reason 已清空", (row["reject_reason"] or "") == "", row["reject_reason"])
    check("a6 订单聚合 = sent", order["status"] == "sent", order["status"])
    check("a6 订单级人工订正留痕已清",
          (order["manual_status_by"], order["manual_status_at"]) == ("", ""),
          row_dict(order))

    section("a7 站点级事件与 page_count_result 只入账、不碰订单 stage")
    r = probe.post(probe.build(PT.Event.STATION_STATE, batch_id="",
                               data={"paused": False, "queue_depth": 0}))
    expect("a7 station_state（无 task）→ 200", r, 200)
    r = probe.post(probe.build(PT.Event.PAGE_COUNT_RESULT, T1, B1,
                               data={"file_id": "", "page_count": 1, "success": True}))
    expect("a7 page_count_result → 200（v1 只入账）", r, 200)
    check("a7 page_count_result 不改 stage", probe.file_row(T1)["stage"] == PT.Stage.PRINTED,
          probe.file_row(T1)["stage"])

    section("a8 既有 /api/pull_queued_orders 行为未被破坏")
    r = probe.client.get("/api/pull_queued_orders", headers={
        "X-Printer-Token": TOKEN, "X-Client-Id": STATION})
    body = r.get_json(silent=True) or {}
    check("a8 pull 仍 200 + success=true",
          r.status_code == 200 and body.get("success") is True,
          "HTTP %s %s" % (r.status_code, json.dumps(body, ensure_ascii=False)[:200]))
    check("a8 pull 响应结构仍是 orders/count/take_orders",
          "orders" in body and "count" in body and "take_orders" in body, body.keys())

    # ---------------------------------------------------------------- b
    section("b. 幂等：重复投递只生效一次（含跨进程/重启）")
    before_events = probe.event_count()
    before_batch = dict(probe.batch_row(B1))
    r = probe.post(success_msg)
    body = expect("b1 同一事件重投 → 仍 200", r, 200)
    check("b1 duplicate=true", body.get("duplicate") is True, body)
    check("b1 applied=false（无重复副作用）", body.get("applied") is False, body)
    check("b1 事件账本只 1 行",
          probe.scalar("SELECT COUNT(*) FROM station_events WHERE batch_id = ? AND kind = ?",
                       (B1, PT.Event.PRINT_SUCCESS)) == 1)
    check("b1 batch.printed_at 未被二次覆盖",
          probe.batch_row(B1)["printed_at"] == before_batch["printed_at"])
    check("b1 总事件数不变", probe.event_count() == before_events,
          (before_events, probe.event_count()))

    r = probe.post(probe.build(PT.Event.PRINT_SUCCESS, T1, B1,
                               data={"task_id": T1, "batch_id": B1, "order_id": O1},
                               message_id=str(uuid.uuid4())))
    body = expect("b2 同批次 / 换 event id 的重复完成 → 200", r, 200)
    check("b2 仍按 (batch,kind,任务) 幂等 ⇒ duplicate=true",
          body.get("duplicate") is True, body)
    check("b2 账本仍只 1 行",
          probe.scalar("SELECT COUNT(*) FROM station_events WHERE batch_id = ? AND kind = ?",
                       (B1, PT.Event.PRINT_SUCCESS)) == 1)

    T5, O5 = 9105, 8105
    probe.make_order(O5, T5, status="printing", file_status="printing",
                     stage=PT.Stage.PRINTING_PASS1, batch_id=B5)
    evt_id = str(uuid.uuid4())
    keepalive = probe.build(PT.Event.PRINT_KEEPALIVE, T5, B5, message_id=evt_id)
    r = probe.post(keepalive)
    body = expect("b3 keepalive（带 event id）→ 200", r, 200)
    check("b3 首次 applied=true", body.get("applied") is True, body)
    r = probe.post(keepalive)
    body = expect("b3 同一 keepalive 重投 → 200", r, 200)
    check("b3 duplicate=true / applied=false",
          body.get("duplicate") is True and body.get("applied") is False, body)
    check("b3 账本只 1 行",
          probe.scalar("SELECT COUNT(*) FROM station_events WHERE dedupe_key = ?",
                       ("evt:%s:%s" % (STATION, evt_id),)) == 1)

    # 跨进程（等价重启）：另起解释器 import 同一个临时后端，重放同一条 print_success
    section("b4 跨进程/重启重放（去重表在 DB 里）")
    events_before_replay = probe.event_count()
    replay_file = os.path.join(os.path.dirname(probe.backend.__file__), ".replay_event.json")
    with open(replay_file, "w", encoding="utf-8") as fp:
        json.dump({"event": success_msg.to_dict(), "token": TOKEN}, fp, ensure_ascii=False)
    env = dict(os.environ)
    env["VS_BACKEND_DIR"] = os.path.dirname(probe.backend.__file__)
    env["VS_REPLAY_FILE"] = replay_file
    env["PYTHONPATH"] = ""
    env["PYTHONIOENCODING"] = "utf-8"
    proc = subprocess.run([sys.executable, os.path.abspath(__file__), "--replay-child"],
                          env=env, capture_output=True, text=True, encoding="utf-8",
                          errors="replace", timeout=60)
    parsed = None
    for line in reversed((proc.stdout or "").splitlines()):
        if line.startswith("REPLAY_RESULT "):
            parsed = json.loads(line[len("REPLAY_RESULT "):])
            break
    check("b4 子进程（新解释器）执行完成", proc.returncode == 0,
          "rc=%s stderr=%s" % (proc.returncode, (proc.stderr or "")[-400:]))
    check("b4 子进程重放 → 200 + duplicate=true",
          bool(parsed) and parsed["status"] == 200 and (parsed["body"] or {}).get("duplicate") is True,
          parsed)
    check("b4 子进程没有产生新事件行", probe.event_count() == events_before_replay,
          (events_before_replay, probe.event_count()))

    section("b5 站点漏填 id（空串）也能幂等（防御性兼容）")
    T7, O7 = 9107, 8107
    B7 = str(uuid.uuid5(uuid.NAMESPACE_URL, "probe|batch|7"))
    probe.make_order(O7, T7, status="printing", file_status="printing")
    msg7 = probe.build(PT.Event.PRINT_SUCCESS, T7, B7,
                       data={"task_id": T7, "batch_id": B7, "order_id": O7}).to_dict()
    msg7["id"] = ""   # 站点自己拼信封时的漏填包
    raw7 = json.dumps(msg7, ensure_ascii=False)
    r = probe.post(None, raw=raw7)
    body = expect("b5 空 id 事件 → 200", r, 200)
    check("b5 空 id 首次 applied=true", body.get("applied") is True, body)
    check("b5 空 id 事件 stage=printed", probe.file_row(T7)["stage"] == PT.Stage.PRINTED,
          probe.file_row(T7)["stage"])
    r = probe.post(None, raw=raw7)
    body = expect("b5 空 id 事件重投 → 200", r, 200)
    check("b5 空 id 重投按 (batch,kind,任务) 去重 ⇒ duplicate=true",
          body.get("duplicate") is True, body)
    check("b5 空 id 重投只 1 行账本",
          probe.scalar("SELECT COUNT(*) FROM station_events WHERE batch_id = ? AND kind = ?",
                       (B7, PT.Event.PRINT_SUCCESS)) == 1)

    # ---------------------------------------------------------------- c
    section("c. 错误分支：403 / 404 / 409 且拒绝时不留痕")
    snapshot = probe.event_count()
    r = probe.post(probe.build(PT.Event.PRINT_SUCCESS, T1, B1,
                               data={"task_id": T1, "batch_id": B1}), token="bad-token")
    body = expect("c1 错误 token → 403 + TOKEN_INVALID", r, 403, PT.ErrorCode.TOKEN_INVALID)
    check("c1 错误 token 不写账本", probe.event_count() == snapshot)

    r = probe.post(probe.build(PT.Event.PRINT_SUCCESS, T1, B1,
                               data={"task_id": T1, "batch_id": B1},
                               station="STATION-UNKNOWN-99"))
    body = expect("c2 未知站点 → 404 + STATION_NOT_FOUND", r, 404,
                  PT.ErrorCode.STATION_NOT_FOUND)
    check("c2 未知站点不写账本", probe.event_count() == snapshot)

    T3_UNKNOWN = 999999
    r = probe.post(probe.build(PT.Event.PRINT_SUCCESS, T3_UNKNOWN, B1,
                               data={"task_id": T3_UNKNOWN, "batch_id": B1}))
    expect("c3 未知任务/批次 → 404", r, 404, PT.ErrorCode.STATION_NOT_FOUND)
    check("c3 未知任务不写账本", probe.event_count() == snapshot)

    r = probe.post(probe.build(PT.Event.PRINT_SUCCESS, T1, B9,
                               data={"task_id": T1, "batch_id": B9}))
    expect("c4 同一任务换批次（重复领取）→ 409 + EXPIRED", r, 409, PT.ErrorCode.EXPIRED)
    check("c4 stage 未变", probe.file_row(T1)["stage"] == PT.Stage.PRINTED,
          probe.file_row(T1)["stage"])
    check("c4 不写账本", probe.event_count() == snapshot)

    # stage 倒退：任务已在 printing_pass2，迟到的 pass1_done（同批次、新事件）
    T6, O6 = 9106, 8106
    probe.make_order(O6, T6, status="printing", file_status="printing",
                     stage=PT.Stage.PRINTING_PASS2, batch_id=B6)
    stage_key = "batch:%s:%s:%s:%s" % (STATION, B6, PT.Event.PASS1_DONE, T6)
    r = probe.post(probe.build(PT.Event.PASS1_DONE, T6, B6,
                               data={"task_id": T6, "task_ids": [T6], "sheets_expected": 2}))
    body = expect("c5 stage 倒退 → 409 + EXPIRED", r, 409, PT.ErrorCode.EXPIRED)
    check("c5 拒绝理由说明倒退", "倒退" in (body.get("message") or ""), body)
    check("c5 不写库：stage 仍 printing_pass2",
          probe.file_row(T6)["stage"] == PT.Stage.PRINTING_PASS2,
          probe.file_row(T6)["stage"])
    check("c5 不写库：sheets 未变", probe.file_row(T6)["sheets_expected"] == 0,
          probe.file_row(T6)["sheets_expected"])
    check("c5 不写库：无事件行", probe.events_for(stage_key) == [], stage_key)
    check("c5 总事件数不变", probe.event_count() == snapshot)

    r = probe.post(probe.build(PT.Event.PRINT_SUCCESS, T6, B6,
                               data={"task_id": T6, "batch_id": B6}))
    expect("c5b 同批次 print_success 仍可正常前进 → 200", r, 200)

    r = probe.post(probe.build(PT.Event.PRINT_SUCCESS, T1, B1,
                               data={"task_id": T1, "batch_id": B1}),
                   headers={"X-Station-API": ""})
    expect("c6 缺 X-Station-API 头 → 400 + CODE_INVALID", r, 400, PT.ErrorCode.CODE_INVALID)

    r = probe.post(None, raw=b"{not-a-json")
    expect("c7 非法 JSON → 400 + CODE_INVALID", r, 400, PT.ErrorCode.CODE_INVALID)

    r = probe.post(probe.build("print_success_v2", T1, B1))
    expect("c8 未知事件名 → 400 + CODE_INVALID", r, 400, PT.ErrorCode.CODE_INVALID)

    r = probe.post(probe.build(PT.Event.PRINT_SUCCESS, T1, ""))
    expect("c9 打印事件缺 batch_id → 400", r, 400, PT.ErrorCode.CODE_INVALID)

    r = probe.post(probe.build(PT.Event.PRINT_SUCCESS, T1, "not-a-uuid"))
    expect("c10 非规范 batch_id → 400", r, 400, PT.ErrorCode.CODE_INVALID)

    # ---------------------------------------------------------------- d
    section("d. 服务端词表与 protocol.py 无漂移")
    import station_protocol as SP

    def consts(mod, cls):
        return {name: value for name, value in vars(cls).items()
                if name.isupper() and not name.startswith("_")}

    check("d1 Event 词表逐项一致", consts(SP, SP.Event) == consts(PT, PT.Event),
          set(consts(SP, SP.Event).items()) ^ set(consts(PT, PT.Event).items()))
    check("d2 ErrorCode 词表逐项一致", consts(SP, SP.ErrorCode) == consts(PT, PT.ErrorCode))
    check("d3 Stage 词表逐项一致", consts(SP, SP.Stage) == consts(PT, PT.Stage))
    check("d4 BatchStage 词表逐项一致",
          consts(SP, SP.BatchStage) == consts(PT, PT.BatchStage))
    for attr in ("STAGE_ORDER", "ALL_STAGES", "PAPER_EMITTED_STAGES", "ERROR_CODES",
                 "ERROR_HTTP_STATUS", "EVENT_REQUIRES_BATCH", "EVENTS_STATION_TO_CLOUD",
                 "EVENTS_CLOUD_TO_STATION", "EVENT_DIRECTIONS", "EVENT_NAMES",
                 "BATCH_STAGES", "BATCH_TERMINAL_STAGES", "BATCH_IN_FLIGHT_STAGES"):
        if not hasattr(PT, attr):
            check("d5 %s 在 protocol.py 存在" % attr, False, "protocol.py 没有该常量")
            continue
        check("d5 %s 与 protocol.py 一致" % attr, getattr(SP, attr) == getattr(PT, attr),
              (attr, getattr(SP, attr), getattr(PT, attr)))
    check("d6 http_status_for 全量一致",
          all(SP.http_status_for(code) == PT.http_status_for(code)
              for code in PT.ERROR_CODES))
    check("d6 未知 code → 500 一致",
          SP.http_status_for("NOPE") == PT.http_status_for("NOPE") == 500)
    batch_samples = [str(uuid.uuid4()), str(uuid.uuid4()).upper(), "not-a-uuid", "",
                     str(uuid.uuid4()) + "x", 123]
    check("d7 batch_id 校验与 protocol 一致",
          all(SP.is_valid_batch_id(v) == PT.is_valid_batch_id(v) for v in batch_samples),
          batch_samples)
    station_samples = ["STATION-A-1", "a", "", "x" * 64, "x" * 65, "bad space", "中文",
                       "STATION-T3-DRYRUN", ".leading", "a:b_c.d-e"]
    check("d8 station_id 校验与 protocol 一致",
          all(SP.is_valid_station_id(v) == PT.is_valid_station_id(v)
              for v in station_samples), station_samples)
    check("d9 stage_rank 与 protocol 一致",
          all(SP.stage_rank(s) == PT.stage_rank(s) for s in PT.STAGE_ORDER))
    check("d10 paper_emitted 与 protocol 一致",
          all(SP.paper_emitted(s) == PT.paper_emitted(s) for s in PT.STAGE_ORDER))
    check("d11 端点路径 = 站点 config 默认 event_path",
          getattr(station, "STATION_EVENT_PATH", "") == EVENT_PATH, EVENT_PATH)
    station_config_text = open(os.path.join(STATION_PY_DIR, "config.py"),
                               encoding="utf-8").read()
    check("d12 T3 config.py 默认 event_path 未被改掉",
          'event_path: str = "/api/station/event"' in station_config_text, EVENT_PATH)


# ---------------------------------------------------------------------------
# 子进程重放
# ---------------------------------------------------------------------------

def replay_child():
    dst = os.environ["VS_BACKEND_DIR"]
    sys.path.insert(0, dst)
    os.chdir(dst)
    os.environ["FLASK_ENV"] = "development"
    import app as backend  # noqa: N813

    backend.PRINTER_TOKEN = TOKEN
    with open(os.environ["VS_REPLAY_FILE"], encoding="utf-8") as fp:
        spec = json.load(fp)
    raw = json.dumps(spec["event"], ensure_ascii=False).encode("utf-8")
    client = backend.app.test_client()
    resp = client.post(EVENT_PATH, data=raw, headers={
        "X-Station-API": "1", "X-Printer-Token": spec["token"],
        "Content-Type": "application/json; charset=utf-8"})
    print("REPLAY_RESULT " + json.dumps({
        "status": resp.status_code, "body": resp.get_json(silent=True)}, ensure_ascii=False))
    return 0


# ---------------------------------------------------------------------------
# 入口
# ---------------------------------------------------------------------------

def main(argv):
    global STARTED
    STARTED = time.time()

    if "--replay-child" in argv:
        return replay_child()

    mutation = None
    if "--mutate" in argv:
        idx = argv.index("--mutate")
        mutation = argv[idx + 1] if idx + 1 < len(argv) else ""
        if mutation not in MUTATIONS:
            print("未知变异 %r；可选: %s" % (mutation, ", ".join(MUTATIONS)))
            return 2
        tmp, dst = copy_backend(mutation)
        env = dict(os.environ)
        env["VS_BACKEND_DIR"] = dst
        env["PYTHONPATH"] = ""
        env["PYTHONIOENCODING"] = "utf-8"
        proc = subprocess.run([sys.executable, os.path.abspath(__file__)], env=env)
        print("\n[MUTATE] %s 子进程 exit=%s（期望非 0）" % (mutation, proc.returncode))
        shutil.rmtree(tmp, ignore_errors=True)
        return proc.returncode

    baseline = _sha256(os.path.join(SRC, "app.py")), _sha256(
        os.path.join(SRC, "station_api.py")), _sha256(os.path.join(SRC, "station_protocol.py"))
    tmp = None
    try:
        if os.environ.get("VS_BACKEND_DIR"):
            dst = os.environ["VS_BACKEND_DIR"]
        else:
            tmp, dst = copy_backend()
        PT, backend, station = load_harness(dst)
        probe = Probe(PT, backend, station)
        print("临时后端: %s" % dst)
        run_checks(probe)
    except Exception:
        traceback.print_exc()
        RESULTS.append((False, "脚本异常", traceback.format_exc()[-800:]))
    finally:
        if tmp:
            shutil.rmtree(tmp, ignore_errors=True)

    failed = [name for ok, name, _ in RESULTS if not ok]
    elapsed = time.time() - STARTED
    print("\n---- 汇总：%d 项，失败 %d，耗时 %.1fs ----" % (len(RESULTS), len(failed), elapsed))
    for name in failed:
        print("  FAILED: %s" % name)
    if not failed:
        print("全部通过（exit 0）")
    after = _sha256(os.path.join(SRC, "app.py")), _sha256(
        os.path.join(SRC, "station_api.py")), _sha256(os.path.join(SRC, "station_protocol.py"))
    print("工作区文件 SHA256 before=%s" % (baseline,))
    print("工作区文件 SHA256 after =%s" % (after,))
    print("SHA256 一致: %s" % (baseline == after))
    return 0 if not failed else 1


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
