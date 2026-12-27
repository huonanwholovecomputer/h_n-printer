#!/usr/bin/env python3
"""D1 验收：站点档案 / 能力声明 / 暂停恢复 / 可打队列 / 拉单与推送的能力过滤。

跑法（仓库根目录）：
    PYTHONPATH= PYTHONIOENCODING=utf-8 python other/tests/verify_station_queue.py

判定：退出码 0 = 全绿；任何一条 check 失败 = 1。--mutate 模式反过来：
      变异后**有红**（说明闸门被测到）退出 0；变异后仍全绿退出 1。
约束：纯标准库 + Flask test_client（g 段另起本机 werkzeug 线程做真 HTTP 冒烟）；
      后端整目录复制到**临时目录**再 import，不连生产、不联网、不动工作区里的
      orders.db；单次运行 < 60s（当前 136 项约 2.2s）。

覆盖（D1 退出标准的可执行版本）：
  a. register：名称/位置/能力校验、默认能力（duplex=none）、重复 register 更新档案；
  b. state / queue：只返回本站可打任务 —— duplex=none 站点看不到双面单，指定给别的站的
     任务也不出现；未接单 / 已暂停时队列为空；
  c. pause/resume 与 station_state 事件：状态落库，暂停期间不派新单；
  d. pull：`fetch_and_lock_task` 与 `GET /api/pull_queued_orders` 都不会把双面单交给
     duplex=none 站点；未注册的普通客户端（legacy）仍然能拉双面单；
  e. 推送末道闸门：`push_print_task_to_client` 对无能力站点直接返回 False 且不改任务状态；
  f. 能力词表与 local_print_tool/station/job_runner.py 的 _DUPLEX_UNSUPPORTED 逐项一致；
  g. 真 HTTP 冒烟：wsgi 起在本机临时端口，register/state/queue/pause/resume/pull/
     station_state 全走网络（验证路由注册、X-Station-API 头与 JSON 编码，不只 test_client）。

改坏自证（退出 0 = 变异被抓住；全绿反而退出 1）：
    python other/tests/verify_station_queue.py --mutate pull_filter_off
    python other/tests/verify_station_queue.py --mutate queue_filter_off
    python other/tests/verify_station_queue.py --mutate push_guard_off
    python other/tests/verify_station_queue.py --mutate pause_guard_off
变异只发生在**临时副本**上，工作区文件 SHA256 不变；恢复方式 = 再跑一次无参命令。
"""

from __future__ import annotations

import ast
import hashlib
import json
import os
import shutil
import sys
import tempfile
import threading
import time
import traceback
import urllib.error
import urllib.request

REPO = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
SRC = os.path.join(REPO, "mobile_apps", "printer-backend")
STATION_PY_DIR = os.path.join(REPO, "local_print_tool", "station")
JOB_RUNNER = os.path.join(STATION_PY_DIR, "job_runner.py")
TOKEN = "station-d1-probe-token"
STATION_NONE = "STATION-NONE-01"
STATION_MANUAL = "STATION-MANUAL-01"
STATION_DEFAULT = "STATION-DEFAULT-01"
STATION_NONAME = "STATION-NONAME-01"
LEGACY = "LEGACY-PRINTER-01"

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
    print(line, flush=True)
    return ok


def section(title):
    print("\n== %s ==" % title, flush=True)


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
    tmp = tempfile.mkdtemp(prefix="verify_station_queue_")
    dst = os.path.join(tmp, "printer-backend")
    shutil.copytree(SRC, dst, ignore=IGNORE)
    if mutation:
        target, old, new = MUTATIONS[mutation]
        path = os.path.join(dst, target)
        text = open(path, encoding="utf-8").read()
        if text.count(old) != 1:
            print("[MUTATE] 锚点在 %s 出现 %d 次（要求 1 次），无法制造变异"
                  % (target, text.count(old)), flush=True)
            sys.exit(2)
        with open(path, "w", encoding="utf-8", newline="") as fp:
            fp.write(text.replace(old, new, 1))
        print("[MUTATE] %s 已注入临时副本（工作区文件未改动）" % mutation, flush=True)
    return tmp, dst


# 变异锚点（都是 D1 的关键闸门；锚点必须唯一出现一次）
MUTATIONS = {
    # 拉单 SQL 的双面过滤：把参数条件改成恒真（保留 3 个占位符，避免 SQL 绑定错位）
    "pull_filter_off": (
        "app.py",
        "                     AND (? = 0 OR LOWER(COALESCE(of.duplex, '')) NOT IN",
        "                     AND (? = 0 OR 1 = 1 OR LOWER(COALESCE(of.duplex, '')) NOT IN",
    ),
    # 队列展示的双面过滤
    "queue_filter_off": (
        "station_api.py",
        "        if only_simplex and not is_simplex_duplex(row[\"duplex\"]):",
        "        if False and only_simplex and not is_simplex_duplex(row[\"duplex\"]):",
    ),
    # 推送末道闸门
    "push_guard_off": (
        "app.py",
        "    if not _station_allows_task(client_id, duplex):\n"
        "        print(f\"  [WAIT] 子任务 #{sub_task_id}: 目标设备 {client_id} 不具备该打印能力\"",
        "    if False and not _station_allows_task(client_id, duplex):\n"
        "        print(f\"  [WAIT] 子任务 #{sub_task_id}: 目标设备 {client_id} 不具备该打印能力\"",
    ),
    # 暂停站仍能拿队列/拉单
    "pause_guard_off": (
        "station_api.py",
        "    if paused or not _is_claiming(sid):",
        "    if not _is_claiming(sid):",
    ),
}


# ---------------------------------------------------------------------------
# 装配
# ---------------------------------------------------------------------------

def load_harness(dst):
    sys.path.insert(0, STATION_PY_DIR)
    import protocol as PT  # noqa: N813

    sys.path.insert(0, dst)
    os.chdir(dst)
    os.environ["FLASK_ENV"] = "development"
    import app as backend  # noqa: N813

    backend.PRINTER_TOKEN = TOKEN
    backend.init_db()
    for client_id in (STATION_NONE, STATION_MANUAL, STATION_DEFAULT, STATION_NONAME, LEGACY):
        backend.register_device(client_id, client_id, None, 0)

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
    def conn(self):
        return self.backend.get_db()

    def rows(self, sql, args=()):
        conn = self.conn()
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

    def post_event(self, msg, token=TOKEN, headers=None):
        hdrs = self.headers(token, True)
        hdrs["Content-Type"] = "application/json; charset=utf-8"
        if headers:
            hdrs.update(headers)
        body = self.PT.encode(msg)
        if isinstance(body, str):
            body = body.encode("utf-8")
        return self.client.post("/api/station/event", data=body, headers=hdrs)

    def make_order(self, order_id, task_id, duplex="off", status="queued", target="",
                   created="2026-12-05 09:00:00", file_id=""):
        conn = self.conn()
        try:
            conn.execute(
                "INSERT INTO orders (id, file_id, file, copies, status, created_at,"
                " page_count, total_price, target_client, order_number)"
                " VALUES (?,?,?,?,?,?,?,?,?,?)",
                (order_id, "", "probe-%d.pdf" % order_id, 1, status, created,
                 1, 0.0, target, "HN20261205-%04d" % order_id),
            )
            conn.execute(
                "INSERT INTO order_files (id, order_id, file_id, file_name, copies, page_count,"
                " status, created_at, duplex) VALUES (?,?,?,?,?,?,?,?,?)",
                (task_id, order_id, file_id, "probe-%d.pdf" % order_id, 1, 1, status,
                 created, duplex),
            )
            conn.commit()
        finally:
            conn.close()

    def task(self, task_id):
        return self.one("SELECT id, order_id, status, duplex, operator_client, stage"
                        " FROM order_files WHERE id = ?", (task_id,))

    def set_task_status(self, task_id, status):
        conn = self.conn()
        try:
            conn.execute("UPDATE order_files SET status = ? WHERE id = ?", (status, task_id))
            conn.commit()
        finally:
            conn.close()

    def station_row(self, sid):
        return self.one("SELECT * FROM stations WHERE id = ?", (sid,))

    # ---- 请求 ----
    def headers(self, token=TOKEN, api=True):
        hdrs = {"X-Printer-Token": token}
        if api:
            hdrs["X-Station-API"] = "1"
        return hdrs

    def post(self, path, payload=None, token=TOKEN, api=True, headers=None):
        hdrs = self.headers(token, api)
        hdrs["Content-Type"] = "application/json; charset=utf-8"
        if headers:
            hdrs.update(headers)
        body = json.dumps(payload or {}, ensure_ascii=False).encode("utf-8")
        return self.client.post(path, data=body, headers=hdrs)

    def get(self, path, token=TOKEN, api=True, headers=None):
        hdrs = self.headers(token, api)
        if headers:
            hdrs.update(headers)
        return self.client.get(path, headers=hdrs)


def expect(name, resp, status, code=None):
    ok = check("%s HTTP %d" % (name, status), resp.status_code == status,
               "实际 %d body=%s" % (resp.status_code, resp.get_data(as_text=True)[:200]))
    if not ok:
        return {}
    data = resp.get_json(silent=True) or {}
    if code is not None:
        check("%s code=%s" % (name, code), data.get("code") == code, repr(data.get("code")))
    return data


# ---------------------------------------------------------------------------
# 主流程
# ---------------------------------------------------------------------------

def run(tag=""):
    global STARTED
    STARTED = time.time()
    section("装配：临时后端 + 设备 + 接单集合")
    tmp, dst = copy_backend(MUTATION)
    try:
        PT, backend, station = load_harness(dst)
        probe = Probe(PT, backend, station)
        check("临时副本可 import 且 init_db 成功", True)

        def set_claim(ids):
            backend.save_claim({"claiming_devices": {
                cid: {"claimed_at": "2026-12-05 09:00:00", "owner_name": ""}
                for cid in ids}})
            for cid in ids:
                backend.touch_printer_heartbeat(cid)

        # ------------------------------------------------------------------
        section("a. register：能力声明与校验")
        r = probe.post("/api/station/register", {
            "station_id": STATION_NONE, "name": "常驻工位 1", "location": "一楼大厅",
            "capabilities": {"duplex": "none", "auto_start": True, "panel": False},
            "max_queue": 10,
        })
        data = expect("a1 register(none)", r, 200)
        check("a1 响应带 X-Station-API:1", r.headers.get("X-Station-API") == "1")
        check("a1 station.capabilities.duplex=none",
              ((data.get("station") or {}).get("capabilities") or {}).get("duplex") == "none")
        check("a1 station.name 落库", (data.get("station") or {}).get("name") == "常驻工位 1")
        check("a1 默认 auto_start=true", (data.get("station") or {}).get("auto_start") is True)

        r = probe.post("/api/station/register", {
            "station_id": STATION_MANUAL, "name": "常驻工位 2",
            "capabilities": {"duplex": "manual", "panel": True}})
        data = expect("a2 register(manual)", r, 200)
        check("a2 capabilities.duplex=manual",
              ((data.get("station") or {}).get("capabilities") or {}).get("duplex") == "manual")

        r = probe.post("/api/station/register", {
            "station_id": STATION_DEFAULT, "name": "未声明能力的站"})
        data = expect("a3 register(默认能力)", r, 200)
        caps = (data.get("station") or {}).get("capabilities") or {}
        check("a3 默认 duplex=none", caps.get("duplex") == "none", repr(caps))
        check("a3 默认 auto_start=true", caps.get("auto_start") is True)
        check("a3 默认 panel=false", caps.get("panel") is False)

        # 重复 register 只更新，不清掉原能力
        r = probe.post("/api/station/register", {
            "station_id": STATION_NONE, "name": "常驻工位 1（改名）"})
        data = expect("a4 register 更新", r, 200)
        check("a4 旧能力保留（不因省略 capabilities 回落默认）",
              ((data.get("station") or {}).get("capabilities") or {}).get("duplex") == "none")
        check("a4 name 已更新", (data.get("station") or {}).get("name") == "常驻工位 1（改名）")
        check("a4 max_queue 保留 10", (data.get("station") or {}).get("max_queue") == 10)

        expect("a5 新站缺 name", probe.post("/api/station/register", {
            "station_id": STATION_NONAME}), 400, "CODE_INVALID")
        expect("a5b 更新时显式空 name 仍拒绝", probe.post("/api/station/register", {
            "station_id": STATION_NONE, "name": ""}), 400, "CODE_INVALID")
        expect("a6 未知站点", probe.post("/api/station/register", {
            "station_id": "STATION-GHOST-01", "name": "幽灵"}), 404, "STATION_NOT_FOUND")
        expect("a7 duplex 非法", probe.post("/api/station/register", {
            "station_id": STATION_NONE, "name": "x",
            "capabilities": {"duplex": "both"}}), 400, "CODE_INVALID")
        expect("a8 capabilities 非对象", probe.post("/api/station/register", {
            "station_id": STATION_NONE, "name": "x", "capabilities": "none"}),
               400, "CODE_INVALID")
        expect("a9 max_queue 越界", probe.post("/api/station/register", {
            "station_id": STATION_NONE, "name": "x", "max_queue": 0}), 400, "CODE_INVALID")
        expect("a10 name 超长", probe.post("/api/station/register", {
            "station_id": STATION_NONE, "name": "x" * 65}), 400, "CODE_INVALID")
        expect("a11 缺 X-Station-API 头", probe.post("/api/station/register", {
            "station_id": STATION_NONE, "name": "x"}, api=False), 400, "CODE_INVALID")

        tok, _scopes = backend.issue_device_token(STATION_NONE, "probe", ["print"])
        expect("a12 per-device token 不能冒充别的站", probe.post("/api/station/register", {
            "station_id": STATION_MANUAL, "name": "x"}, token=tok), 403, "TOKEN_INVALID")

        # ------------------------------------------------------------------
        section("b. state / queue：能力过滤与目标过滤")
        set_claim([STATION_NONE, STATION_MANUAL])
        probe.make_order(5001, 6001, duplex="off", created="2026-12-05 09:01:00")
        probe.make_order(5002, 6002, duplex="on", created="2026-12-05 09:02:00")
        probe.make_order(5003, 6003, duplex="", target=STATION_MANUAL,
                         created="2026-12-05 09:03:00")
        probe.make_order(5004, 6004, duplex="on", target=STATION_NONE,
                         created="2026-12-05 09:04:00")
        probe.make_order(5005, 6005, duplex="off", created="2026-12-05 09:05:00")
        probe.make_order(5006, 6006, duplex="on", target=LEGACY, file_id="f-legacy",
                         created="2026-12-05 09:06:00")

        r = probe.get("/api/station/state?client_id=" + STATION_NONE)
        data = expect("b1 state(none)", r, 200)
        check("b1 status=online（心跳已在线）", data.get("status") == "online",
              repr(data.get("status")))
        check("b1 queue_depth=2（只数单面）", data.get("queue_depth") == 2,
              repr(data.get("queue_depth")))
        check("b1 capabilities.duplex=none",
              (data.get("capabilities") or {}).get("duplex") == "none")
        check("b1 take_orders=true", data.get("take_orders") is True)
        check("b1 current=None", data.get("current") is None)

        r = probe.get("/api/station/queue?client_id=" + STATION_NONE)
        data = expect("b2 queue(none)", r, 200)
        ids = [item["task_id"] for item in (data.get("queue") or [])]
        check("b2 只有单面任务", ids == [6001, 6005], repr(ids))
        check("b2 queue.count=2/total=2", data.get("count") == 2 and data.get("total") == 2)
        check("b2 不含指定给别的站的任务 6003", 6003 not in ids)
        check("b2 不含双面任务 6002/6004", 6002 not in ids and 6004 not in ids)
        check("b2 每条都标 simplex=true",
              all(item.get("simplex") is True for item in (data.get("queue") or [])))
        check("b2 每条带 order_number", all(item.get("order_number") for item in
                                          (data.get("queue") or [])))

        r = probe.get("/api/station/queue?client_id=" + STATION_MANUAL)
        data = expect("b3 queue(manual)", r, 200)
        ids = [item["task_id"] for item in (data.get("queue") or [])]
        check("b3 manual 站能看到双面单 6002", 6002 in ids, repr(ids))
        check("b3 manual 站能看到指定给它的 6003", 6003 in ids)
        check("b3 manual 站看不到指定给 none 站的 6004", 6004 not in ids)
        check("b3 total=4", data.get("total") == 4, repr(data.get("total")))

        r = probe.get("/api/station/queue?client_id=" + STATION_MANUAL + "&limit=1")
        data = expect("b4 queue limit=1", r, 200)
        check("b4 count=1", data.get("count") == 1, repr(data.get("count")))
        check("b4 total 仍=4", data.get("total") == 4, repr(data.get("total")))

        set_claim([])
        r = probe.get("/api/station/queue?client_id=" + STATION_NONE)
        data = expect("b5 未接单 queue", r, 200)
        check("b5 未接单 count=0", data.get("count") == 0)
        check("b5 未接单 take_orders=false", data.get("take_orders") is False)
        set_claim([STATION_NONE, STATION_MANUAL])

        # ------------------------------------------------------------------
        section("c. pause / resume / station_state：状态落库与派单闸门")
        r = probe.post("/api/station/pause", {
            "station_id": STATION_NONE, "reason": "换硒鼓", "mode": "hard"})
        data = expect("c1 pause", r, 200)
        check("c1 status=paused", data.get("status") == "paused")
        check("c1 pause_reason=换硒鼓", data.get("pause_reason") == "换硒鼓")
        check("c1 mode 原样回显", data.get("mode") == "hard")

        r = probe.get("/api/station/state?client_id=" + STATION_NONE)
        data = expect("c2 state after pause", r, 200)
        check("c2 status=paused", data.get("status") == "paused")
        check("c2 paused=true", data.get("paused") is True)
        check("c2 queue_depth=0", data.get("queue_depth") == 0, repr(data.get("queue_depth")))

        r = probe.get("/api/station/queue?client_id=" + STATION_NONE)
        data = expect("c3 queue after pause", r, 200)
        check("c3 暂停站点队列为空", (data.get("queue") or []) == [] and data.get("total") == 0)

        r = probe.get("/api/pull_queued_orders?client_id=" + STATION_NONE)
        data = expect("c4 pull after pause", r, 200)
        check("c4 暂停站点拉不到任务", data.get("orders") == [] and data.get("count") == 0)
        check("c4 take_orders=false", data.get("take_orders") is False)

        # station_state 事件（站点自己上报暂停/恢复）
        # 先清掉内存心跳：事件通道收到鉴权站点事件时必须顺手续在线，否则打印期间
        # 只发 print_keepalive 不发 pull，90s 后会被判离线 → 孤儿回收把在飞任务回退。
        backend.printer_clients.pop(STATION_NONE, None)
        check("c5-0 心跳基线已清除", STATION_NONE not in backend.get_active_clients())
        msg = probe.PT.build_push(probe.PT.Event.STATION_STATE, data={
            "paused": True, "reason": "面板维修"}, batch_id="", station_id=STATION_NONE)
        r = probe.post_event(msg)
        data = expect("c5 station_state 事件暂停", r, 200)
        check("c5 事件 applied=true", data.get("applied") is True, repr(data))
        check("c5 站点事件刷新设备在线心跳",
              STATION_NONE in backend.get_active_clients(),
              repr(sorted(backend.get_active_clients())))
        row = probe.station_row(STATION_NONE)
        check("c5 stations.status=paused", row["status"] == "paused", repr(row["status"]))
        check("c5 stations.pause_reason=面板维修", row["pause_reason"] == "面板维修")

        msg = probe.PT.build_push(probe.PT.Event.STATION_STATE, data={
            "paused": False}, batch_id="", station_id=STATION_NONE)
        r = probe.post_event(msg)
        data = expect("c6 station_state 事件恢复", r, 200)
        row = probe.station_row(STATION_NONE)
        check("c6 stations.status=online", row["status"] == "online", repr(row["status"]))
        check("c6 pause_reason 已清空", row["pause_reason"] == "")

        msg = probe.PT.build_push(probe.PT.Event.STATION_STATE, data={
            "paused": "yes"}, batch_id="", station_id=STATION_NONE)
        r = probe.post_event(msg)
        expect("c7 station_state paused 非布尔 → 400", r, 400, "CODE_INVALID")
        check("c7 非法事件不落库", probe.station_row(STATION_NONE)["status"] == "online")

        r = probe.post("/api/station/resume", {"station_id": STATION_NONE})
        data = expect("c8 resume", r, 200)
        check("c8 status=online", data.get("status") == "online")
        check("c8 paused=false", data.get("paused") is False)
        check("c8 暂停原因已清", data.get("pause_reason") == "")

        # fault 站（不是 paused）同样不展示队列、不领取新任务；恢复 online 供 d 段使用。
        conn = probe.conn()
        try:
            conn.execute("UPDATE stations SET status = 'fault' WHERE id = ?", (STATION_NONE,))
            conn.commit()
        finally:
            conn.close()
        r = probe.get("/api/station/state?client_id=" + STATION_NONE)
        data = expect("c9 fault state", r, 200)
        check("c9 fault queue_depth=0", data.get("queue_depth") == 0,
              repr(data.get("queue_depth")))
        check("c9 fault take_orders=false", data.get("take_orders") is False)
        r = probe.get("/api/station/queue?client_id=" + STATION_NONE)
        data = expect("c9 fault queue", r, 200)
        check("c9 fault 队列为空", data.get("count") == 0, repr(data.get("count")))
        conn = probe.conn()
        try:
            conn.execute("UPDATE stations SET status = 'online' WHERE id = ?", (STATION_NONE,))
            conn.commit()
        finally:
            conn.close()

        # ------------------------------------------------------------------
        section("d. 拉单：SQL 层能力过滤 + legacy 不受影响")
        probe.set_task_status(6001, "queued")
        probe.set_task_status(6005, "queued")
        task = backend.fetch_and_lock_task(STATION_NONE)
        check("d1 第一单是单面任务 6001", task and task["id"] == 6001,
              repr(task and task["id"]))
        check("d1 第一单 duplex=off", task and (task["duplex"] == "off"), repr(task and task["duplex"]))
        task2 = backend.fetch_and_lock_task(STATION_NONE)
        check("d2 第二单是 6005（不碰双面 6002/6004）", task2 and task2["id"] == 6005,
              repr(task2 and task2["id"]))
        task3 = backend.fetch_and_lock_task(STATION_NONE)
        check("d3 只剩双面单时返回 None", task3 is None, repr(task3 and task3["id"]))

        # 指定给 legacy 的双面单：legacy 没在 stations 表登记 → 不受能力过滤
        task = backend.fetch_and_lock_task(LEGACY)
        check("d4 未注册普通客户端仍能拉双面单", task and task["id"] == 6006,
              repr(task and task["id"]))

        # HTTP 拉单路径同样过滤（重置 6001/6005 再拉）
        probe.set_task_status(6001, "queued")
        probe.set_task_status(6005, "queued")
        r = probe.get("/api/pull_queued_orders?client_id=" + STATION_NONE)
        data = expect("d5 HTTP pull(none)", r, 200)
        orders = data.get("orders") or []
        check("d5 HTTP pull 返回 1 单", data.get("count") == 1 and len(orders) == 1, repr(data))
        if orders:
            check("d5 HTTP pull 给的是单面", orders[0].get("duplex") in ("", "off"),
                  repr(orders[0].get("duplex")))
            check("d5 给的不是 6002/6004", orders[0].get("task_id") in (6001, 6005),
                  repr(orders[0].get("task_id")))

        # _pick_dest_client：未指定目标时按能力挑设备
        online = {STATION_NONE, STATION_MANUAL}
        claiming = [STATION_NONE, STATION_MANUAL]
        caps = backend._station_capability_map()
        picked = backend._pick_dest_client("on", claiming, online, caps)
        check("d6 双面单跳过 none 站选 manual 站", picked == STATION_MANUAL, repr(picked))
        picked = backend._pick_dest_client("off", claiming, online, caps)
        check("d7 单面单选第一台 none 站", picked == STATION_NONE, repr(picked))

        # ------------------------------------------------------------------
        section("e. 推送末道闸门：不改任务状态")
        probe.make_order(5007, 6007, duplex="on", file_id="f-push",
                         created="2026-12-05 09:07:00")
        ok = backend.push_print_task_to_client(6007, "f-push", "push.pdf", 1, "on", "",
                                               STATION_NONE)
        check("e1 无能力站点 push 返回 False", ok is False)
        row = probe.task(6007)
        check("e2 push 被拒后任务仍 queued", row["status"] == "queued", repr(row["status"]))
        full = probe.one("SELECT operator_client, last_operator_client, locked_at"
                         " FROM order_files WHERE id = ?", (6007,))
        check("e2 未被记成 operator_client", (row["operator_client"] or "") == "")
        check("e3 push 被拒时没有推进认领历史",
              not (full["last_operator_client"] or "") and not (full["locked_at"] or ""),
              repr(dict(full)))

        # ------------------------------------------------------------------
        section("f. 词表一致性")
        tree = ast.parse(open(JOB_RUNNER, encoding="utf-8").read())
        job_values = None
        for node in ast.walk(tree):
            if isinstance(node, ast.Assign):
                for target in node.targets:
                    if isinstance(target, ast.Name) and target.id == "_DUPLEX_UNSUPPORTED":
                        job_values = ast.literal_eval(node.value)
        check("f1 job_runner._DUPLEX_UNSUPPORTED 可解析", job_values is not None)
        check("f2 station_api 与 job_runner 词表一致",
              set(station._DUPLEX_UNSUPPORTED_VALUES) == set(job_values or set()),
              "%r != %r" % (station._DUPLEX_UNSUPPORTED_VALUES, job_values))
        check("f3 app.py 与 station_api 词表一致",
              set(backend._DUPLEX_UNSUPPORTED_VALUES) == set(station._DUPLEX_UNSUPPORTED_VALUES))
        for val in ("on", "true", "1", "auto", "manual", "long-edge", "short-edge",
                    "long_edge", "short_edge", "duplex"):
            check("f4 %r 判为双面" % val, not station.is_simplex_duplex(val))
        for val in ("", "off", "0", "false", "none", "single"):
            check("f5 %r 判为单面" % val, station.is_simplex_duplex(val))

        # ------------------------------------------------------------------
        section("g. 本地起服真 HTTP 冒烟（D1 退出标准：起服后 curl 全通）")
        from werkzeug.serving import make_server

        server = make_server("127.0.0.1", 0, backend.app, threaded=True)
        port = server.server_port
        base = "http://127.0.0.1:%d" % port
        thread = threading.Thread(target=server.serve_forever, daemon=True)
        thread.start()

        def http_json(method, path, body=None):
            data = None
            hdrs = {"X-Station-API": "1", "X-Printer-Token": TOKEN}
            if body is not None:
                data = json.dumps(body, ensure_ascii=False).encode("utf-8")
                hdrs["Content-Type"] = "application/json; charset=utf-8"
            req = urllib.request.Request(base + path, data=data, headers=hdrs,
                                         method=method)
            with urllib.request.urlopen(req, timeout=10) as resp:
                return resp.status, dict(resp.headers), json.loads(
                    resp.read().decode("utf-8"))

        try:
            status, headers, data = http_json("POST", "/api/station/register", {
                "station_id": STATION_DEFAULT, "name": "HTTP 冒烟站",
                "capabilities": {"duplex": "none", "auto_start": True}})
            check("g1 真 HTTP register 200", status == 200, repr(status))
            check("g1 响应头 X-Station-API=1", headers.get("X-Station-API") == "1",
                  repr(headers.get("X-Station-API")))
            check("g1 注册结果 duplex=none",
                  ((data.get("station") or {}).get("capabilities") or {}).get("duplex") == "none")

            status, _h, data = http_json("GET", "/api/station/state?client_id=" + STATION_DEFAULT)
            check("g2 真 HTTP state 200", status == 200 and data.get("success") is True)
            check("g2 state.capabilities.duplex=none",
                  (data.get("capabilities") or {}).get("duplex") == "none")

            status, _h, data = http_json(
                "GET", "/api/station/queue?client_id=" + STATION_DEFAULT)
            check("g3 真 HTTP queue 200", status == 200 and data.get("success") is True)
            check("g3 queue 是列表", isinstance(data.get("queue"), list))

            status, _h, data = http_json("POST", "/api/station/pause", {
                "station_id": STATION_DEFAULT, "reason": "冒烟"})
            check("g4 真 HTTP pause 200/status=paused",
                  status == 200 and data.get("status") == "paused")

            status, _h, data = http_json(
                "GET", "/api/station/queue?client_id=" + STATION_DEFAULT)
            check("g5 暂停后真 HTTP queue 为空", status == 200 and data.get("count") == 0)

            status, _h, data = http_json("POST", "/api/station/resume", {
                "station_id": STATION_DEFAULT})
            check("g6 真 HTTP resume 200/status=online",
                  status == 200 and data.get("status") == "online")

            status, _h, data = http_json(
                "GET", "/api/pull_queued_orders?client_id=" + STATION_NONE)
            check("g7 真 HTTP pull 200", status == 200 and data.get("success") is True)

            msg = probe.PT.build_push(probe.PT.Event.STATION_STATE, data={
                "paused": True, "reason": "冒烟"}, batch_id="", station_id=STATION_DEFAULT)
            raw = probe.PT.encode(msg).encode("utf-8")
            req = urllib.request.Request(
                base + "/api/station/event", data=raw, method="POST",
                headers={"X-Station-API": "1", "X-Printer-Token": TOKEN,
                         "Content-Type": "application/json; charset=utf-8"})
            with urllib.request.urlopen(req, timeout=10) as resp:
                status = resp.status
                data = json.loads(resp.read().decode("utf-8"))
            check("g8 真 HTTP station_state 200/applied",
                  status == 200 and data.get("applied") is True, repr(data))
        finally:
            server.shutdown()
            thread.join(timeout=5)

        # ------------------------------------------------------------------
        section("汇总")
        passed = sum(1 for ok, _, _ in RESULTS if ok)
        failed = len(RESULTS) - passed
        print("\n---- %s汇总：%d 项，失败 %d，耗时 %.1fs ----"
              % (tag, len(RESULTS), failed, time.time() - STARTED), flush=True)
        return failed

    except Exception:  # noqa: BLE001
        traceback.print_exc()
        return 99
    finally:
        try:
            os.chdir(REPO)
        except OSError:
            pass
        shutil.rmtree(tmp, ignore_errors=True)


MUTATION = None


def main():
    global MUTATION
    if "--mutate" in sys.argv:
        i = sys.argv.index("--mutate")
        try:
            MUTATION = sys.argv[i + 1]
        except IndexError:
            print("用法: --mutate <name>", flush=True)
            return 2
        if MUTATION not in MUTATIONS:
            print("未知变异: %s（可选：%s）" % (MUTATION, ", ".join(MUTATIONS)), flush=True)
            return 2

    work_files = (os.path.join(SRC, "app.py"), os.path.join(SRC, "station_api.py"),
                  os.path.join(SRC, "station_protocol.py"))
    before = tuple(_sha256(p) for p in work_files)
    started = time.time()
    failed = run("[%s] " % (MUTATION or "baseline"))
    elapsed = time.time() - started
    after = tuple(_sha256(p) for p in work_files)
    check("工作区文件 SHA256 未被改动", before == after, "%r != %r" % (before, after))
    print("\n总耗时 %.1fs；%d 项断言失败" % (elapsed, failed), flush=True)
    if MUTATION:
        # 变异模式下必须至少有一条红；红 = 成功的自证。
        if failed == 0:
            print("[MUTATE] 失败：变异后仍全绿，说明没有测到这条闸门", flush=True)
            return 1
        print("[MUTATE] 成功：变异被测试抓住（%d 条红）" % failed, flush=True)
        return 0
    if failed:
        print("\n有 %d 项失败（exit 1）" % failed, flush=True)
        return 1
    print("\n全部通过（exit 0）", flush=True)
    return 0


if __name__ == "__main__":
    sys.exit(main())
