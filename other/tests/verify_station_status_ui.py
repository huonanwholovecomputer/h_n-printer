#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""主机状态屏数据层验收（不启动 Tk 窗口、不联网除 127.0.0.1 桩、不碰真实站）。

覆盖：
  - 演练/真机模式、alive 心跳过期、FAULT、日志尾部时间解析；
  - 账本只读统计（今日完成/失败、进行中批次、最近批次、outbox pending/错误）；
  - describe_status 主状态卡片：配置错/未运行/FAULT/打印中/演练/暂停/离线/未接单/正常；
  - 云端 /api/station/state 只读请求：正确请求头、响应解析、失败不抛异常、token 不外泄。
"""
from __future__ import annotations

import io
import json
import os
import sqlite3
import sys
import tempfile
import threading
import time
import traceback
import urllib.parse
import uuid
from datetime import datetime
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path

REPO = Path(__file__).resolve().parents[2]
if str(REPO) not in sys.path:
    sys.path.insert(0, str(REPO))
try:
    sys.stdout = io.TextIOWrapper(sys.stdout.buffer, encoding="utf-8",
                                  errors="replace", line_buffering=True)
except Exception:
    pass

from local_print_tool.station.config import StationConfig  # noqa: E402
from local_print_tool.station.ledger import Ledger  # noqa: E402
from local_print_tool.station import status_snapshot as S  # noqa: E402

PASS = 0
FAIL = 0
FAILED: list[str] = []


def check(name, cond, detail=""):
    global PASS, FAIL
    ok = bool(cond)
    if ok:
        PASS += 1
        print("  [PASS] %s" % name)
    else:
        FAIL += 1
        FAILED.append(name)
        print("  [FAIL] %s%s" % (name, (" :: " + str(detail)) if detail else ""))
    return ok


def make_cfg(tmp: Path, *, dry_run: bool = True, api_url: str = "http://127.0.0.1:9",
             printer_name: str = "") -> tuple[StationConfig, Path]:
    cfg = StationConfig(
        station_id="STATION-UI-TEST", station_name="UI test",
        api_url=api_url, token="ui-test-token", dry_run=dry_run,
        data_dir=str(tmp / "data"), poll_interval_seconds=0.05,
        http_timeout_seconds=2.0, max_tasks_per_poll=1, allow_remote=False,
        log_level="INFO", printer_name=printer_name, paper="A4",
    )
    cfg.validate()
    cfg.ensure_dirs()
    path = cfg.save(tmp / "station_config.json")
    return cfg, path


def test_snapshot_and_ledger() -> None:
    print("\n== 1. 本地快照 / 账本 / alive / FAULT / 日志 ==")
    with tempfile.TemporaryDirectory(prefix="hn_ui_snap_") as td:
        tmp = Path(td)
        cfg, cfg_path = make_cfg(tmp)
        now = time.time()
        alive = cfg.data_dir_path / "station.alive"
        alive.write_text("%.3f\n" % now, encoding="ascii")
        logs = cfg.data_dir_path / "logs"
        logs.mkdir(parents=True, exist_ok=True)
        stamp = datetime.now().strftime("%Y-%m-%d %H:%M:%S")
        (logs / "station.log").write_text(
            "2026-12-26 10:00:00,000 INFO old line\n"
            "%s,123 INFO hn_station.runner test line 最后一条\n" % stamp,
            encoding="utf-8",
        )
        # 建 schema 后用独立连接塞测试行（实际账本字段口径）
        Ledger(cfg.ledger_path, station_id=cfg.station_id).close()
        b_done = str(uuid.uuid4())
        b_bad = str(uuid.uuid4())
        b_act = str(uuid.uuid4())
        con = sqlite3.connect(str(cfg.ledger_path))
        try:
            rows = [
                (b_done, cfg.station_id, "ord-1", "[101]", "done", 2, 2, 2, "", now - 10, now - 10, ""),
                (b_bad, cfg.station_id, "ord-2", "[102]", "aborted", 0, 0, 0, "", now - 8, now - 5, "boom"),
                (b_act, cfg.station_id, "ord-3", "[103]", "printing_pass1", 3, 0, 3, "", now - 2, now - 1, ""),
            ]
            con.executemany(
                "INSERT INTO batches(batch_id,station_id,order_id,task_ids,stage,"
                "expected_sheets,counted_sheets,page_count,dryrun_path,created_at,"
                "updated_at,note) VALUES(?,?,?,?,?,?,?,?,?,?,?,?)", rows,
            )
            con.execute(
                "INSERT INTO outbox(event_id,batch_id,event_type,payload,created_at,"
                "attempts,next_attempt_at,sent_at,last_error) VALUES(?,?,?,?,?,?,?,?,?)",
                ("evt-1", b_bad, "print_fail", "{}", now - 4, 2, now, 0, "HTTP 500"),
            )
            con.commit()
        finally:
            con.close()

        snap = S.build_status_snapshot(cfg_path, now=now)
        check("配置/模式/站名正确", snap["config_ok"] and snap["dry_run"] is True
              and snap["station_id"] == "STATION-UI-TEST" and snap["paper"] == "A4")
        check("alive 新鲜 → alive=True", snap["alive"] is True and snap["alive_age"] < 5)
        check("日志尾部最后一行与时间解析", "test line 最后一条" in snap["last_log_line"]
              and snap["last_log_at"] is not None and snap["last_log_age"] < 10,
              (snap["last_log_line"], snap["last_log_at"]))
        check("账本只读成功", snap["ledger_ok"] is True)
        check("最近批次按 updated_at 倒序，最新为进行中",
              len(snap["recent"]) == 3 and snap["recent"][0]["stage"] == "printing_pass1"
              and snap["recent"][0]["batch_short"] == b_act[:8])
        check("active 只含非终态", len(snap["active"]) == 1
              and snap["active"][0]["batch_id"] == b_act)
        check("今日完成/失败计数", snap["today_done"] == 1 and snap["today_failed"] == 1,
              (snap["today_done"], snap["today_failed"]))
        check("outbox pending=1 且带最近错误", snap["outbox_pending"] == 1
              and snap["outbox_last_error"] == "HTTP 500"
              and snap["outbox_last_event"] == "print_fail")

        desc = S.describe_status(snap)
        check("有进行中批次 → info/正在打印", desc["level"] == "info" and desc["title"] == "正在打印"
              and "演练" in desc["detail"], desc)

        fault = cfg.data_dir_path / "FAULT"
        fault.write_text("PARTIAL_PRINT 测试故障", encoding="utf-8")
        snap2 = S.build_status_snapshot(cfg_path, now=now)
        desc2 = S.describe_status(snap2)
        check("FAULT 进入快照并压过进行中状态",
              "PARTIAL_PRINT 测试故障" in snap2["fault"]
              and desc2["level"] == "error" and "需要人工处理" in desc2["title"], desc2)

        fault.unlink()
        alive.write_text("%.3f\n" % (now - 500), encoding="ascii")
        os.utime(alive, (now - 500, now - 500))
        snap3 = S.build_status_snapshot(cfg_path, now=now)
        desc3 = S.describe_status(snap3)
        check("alive 过期 → error/站点任务未在运行",
              snap3["alive"] is False and snap3["alive_age"] > S.ALIVE_STALE_SECONDS
              and desc3["level"] == "error" and "未在运行" in desc3["title"], desc3)

        # 配置错误路径
        broken = S.build_status_snapshot(tmp / "missing.json", now=now)
        check("缺配置 → config_ok=False 且 describe error",
              broken["config_ok"] is False and broken["error"]
              and S.describe_status(broken)["level"] == "error")

        # 账本缺失（但 data_dir 存在）仍可工作
        empty_tmp = tmp / "empty"
        empty_tmp.mkdir()
        cfg_e, path_e = make_cfg(empty_tmp)
        (cfg_e.data_dir_path / "station.alive").write_text("x", encoding="ascii")
        snap_e = S.build_status_snapshot(path_e, now=time.time())
        check("无账本时 ledger_ok=False 不抛异常", snap_e["config_ok"] and not snap_e["ledger_ok"])
        check("alive 新鲜、无进行中、dry_run → 演练模式警示",
              S.describe_status(snap_e)["level"] == "warn"
              and "演练" in S.describe_status(snap_e)["title"],
              S.describe_status(snap_e))


def test_describe_cloud_matrix() -> None:
    print("\n== 2. describe_status 云端/打印机组合 ==")
    base = {"config_ok": True, "alive": True, "dry_run": False, "fault": "",
            "active": [], "printer_name": "HP LaserJet 1020", "outbox_pending": 0}
    cloud_ok = {"success": True, "online": True, "paused": False, "take_orders": True,
                "queue_depth": 0, "max_queue": 20}
    d = S.describe_status(base, cloud=cloud_ok, printer={"exists": True})
    check("真机在线已接单+队列正常 → ok 正常待机", d["level"] == "ok" and d["title"] == "正常待机", d)
    d = S.describe_status(base, cloud=dict(cloud_ok, take_orders=False))
    check("未启用接单 → warn 在线·尚未启用接单", d["level"] == "warn" and "未启用接单" in d["title"], d)
    d = S.describe_status(base, cloud=dict(cloud_ok, paused=True, pause_reason="换硒鼓"))
    check("云端 paused → warn 站点已暂停接单/原因", d["level"] == "warn"
          and "暂停" in d["title"] and "换硒鼓" in d["detail"], d)
    d = S.describe_status(base, cloud=dict(cloud_ok, online=False))
    check("云端 offline → warn 看不到站点在线", d["level"] == "warn" and "在线" in d["title"], d)
    d = S.describe_status(base, cloud=cloud_ok, printer={"exists": False, "message": "x"})
    check("真机队列不存在 → error 找不到打印队列", d["level"] == "error"
          and "找不到打印队列" in d["title"], d)
    d = S.describe_status(base, cloud=cloud_ok, printer={"exists": True})
    base["dry_run"] = True
    d = S.describe_status(base, cloud=dict(cloud_ok, take_orders=False))
    check("演练+未接单 → warn 演练模式并说明未接单",
          d["level"] == "warn" and "演练模式" in d["title"] and "尚未允许本站接单" in d["detail"], d)
    base["dry_run"] = False
    base["active"] = [{"stage": "planned", "batch_short": "abcd1234", "page_count": 5,
                       "expected_sheets": 5, "counted_sheets": 0}]
    d = S.describe_status(base, cloud=cloud_ok)
    check("planned 批次 → info 正在准备打印任务", d["level"] == "info" and "准备" in d["title"], d)


class CloudStubState:
    def __init__(self):
        self.lock = threading.Lock()
        self.requests = []
        self.fail = False


class CloudStubHandler(BaseHTTPRequestHandler):
    server_version = "StatusStub/1.0"
    state: CloudStubState

    def log_message(self, fmt, *args):
        return

    def do_GET(self):  # noqa: N802
        parsed = urllib.parse.urlparse(self.path)
        with self.state.lock:
            self.state.requests.append({
                "path": parsed.path, "query": parsed.query,
                "station_api": self.headers.get("X-Station-API"),
                "token": self.headers.get("X-Printer-Token"),
                "station_id": self.headers.get("X-Station-Id"),
            })
            fail = self.state.fail
        if fail:
            body = b'{"success": false}'
            self.send_response(503)
        else:
            body = json.dumps({
                "success": True, "station_id": "STATION-UI-TEST", "status": "online",
                "online": True, "paused": False, "pause_reason": "", "take_orders": True,
                "queue_depth": 2, "max_queue": 20, "last_seen": "2026-12-26 22:00:00",
                "current": None, "stage": "",
                "station": {"id": "STATION-UI-TEST", "status": "online", "online": True,
                            "last_seen": "2026-12-26 22:00:00"},
            }).encode("utf-8")
            self.send_response(200)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        try:
            self.wfile.write(body)
        except OSError:
            pass


def test_fetch_cloud() -> None:
    print("\n== 3. 云端状态只读拉取（127.0.0.1 桩） ==")
    state = CloudStubState()
    handler = type("BoundCloudStub", (CloudStubHandler,), {"state": state})
    server = ThreadingHTTPServer(("127.0.0.1", 0), handler)
    server.daemon_threads = True
    thread = threading.Thread(target=server.serve_forever,
                              kwargs={"poll_interval": 0.01}, daemon=True)
    thread.start()
    try:
        with tempfile.TemporaryDirectory(prefix="hn_ui_cloud_") as td:
            cfg, _ = make_cfg(Path(td), api_url="http://127.0.0.1:%d" % server.server_port)
            cfg.token = "ui-secret-token-should-not-leak"
            cloud = S.fetch_cloud_state(cfg, timeout=3.0)
            check("HTTP 200 成功解析 online/paused/take_orders/queue",
                  cloud.get("success") is True and cloud.get("online") is True
                  and cloud.get("paused") is False and cloud.get("take_orders") is True
                  and cloud.get("queue_depth") == 2 and cloud.get("max_queue") == 20, cloud)
            check("请求方法: path/query/两个鉴权头正确",
                  len(state.requests) == 1
                  and state.requests[0]["path"] == "/api/station/state"
                  and "client_id=STATION-UI-TEST" in state.requests[0]["query"]
                  and state.requests[0]["station_api"] == "1"
                  and state.requests[0]["token"] == cfg.token
                  and state.requests[0]["station_id"] == "STATION-UI-TEST",
                  state.requests)
            check("token 不出现在返回结果里",
                  "ui-secret-token-should-not-leak" not in json.dumps(cloud))
            with state.lock:
                state.fail = True
            bad = S.fetch_cloud_state(cfg, timeout=3.0)
            check("HTTP 503 → success=False/HTTP 503，不抛异常",
                  bad.get("success") is False and "503" in str(bad.get("error")), bad)
            # 不可达端口（快速失败）
            with state.lock:
                state.fail = False
            cfg.api_url = "http://127.0.0.1:1"
            dead = S.fetch_cloud_state(cfg, timeout=1.0)
            check("连接失败 → success=False 且非空 error",
                  dead.get("success") is False and dead.get("error"), dead)
    finally:
        server.shutdown()
        server.server_close()


def test_ui_module_import() -> None:
    print("\n== 4. UI 模块可 import（不打开窗口） ==")
    from local_print_tool.station import status_ui
    check("status_ui 暴露 StatusWindow / main",
          hasattr(status_ui, "StatusWindow") and callable(status_ui.main))
    # 纯函数兜底
    check("LEVEL_COLORS 覆盖四级", all(k in status_ui.LEVEL_COLORS for k in ("ok", "info", "warn", "error")))
    check("THEMES 对齐本地工具深浅双主题（VS Code Modern #1f1f1f / 浅色 #f5f6f8）",
          "dark" in status_ui.THEMES and "light" in status_ui.THEMES
          and status_ui.THEMES["dark"]["bg"].lower() == "#1f1f1f"
          and status_ui.THEMES["dark"]["card"].lower() == "#262626"
          and status_ui.THEMES["light"]["bg"].lower() == "#f5f6f8"
          and status_ui.THEMES["light"]["card"].lower() == "#ffffff")
    with tempfile.TemporaryDirectory(prefix="hn_ui_theme_") as td:
        check("主题默认 dark 且持久化读写一致",
              status_ui.load_ui_theme(data_dir=td) == "dark"
              and status_ui.save_ui_theme("light", data_dir=td) is True
              and status_ui.load_ui_theme(data_dir=td) == "light"
              and status_ui.save_ui_theme("dark", data_dir=td) is True
              and status_ui.load_ui_theme(data_dir=td) == "dark")
    r1 = S.sample_system_resources()
    time.sleep(0.05)
    r2 = S.sample_system_resources()
    if os.name == "nt":
        check("Windows 系统资源采集返回合法 CPU 与内存",
              r2.get("ok") is True and (r2.get("total_mb") or 0) > 0
              and 0 <= int(r2.get("mem_pct") or 0) <= 100
              and r2.get("cpu_pct") is not None and 0.0 <= float(r2["cpu_pct"]) <= 100.0,
              (r1, r2))


def main() -> int:
    for fn in (test_snapshot_and_ledger, test_describe_cloud_matrix,
               test_fetch_cloud, test_ui_module_import):
        try:
            fn()
        except Exception:
            traceback.print_exc()
            FAILED.append(fn.__name__ + " (exception)")
            return 1
    print("\n---- 汇总：PASS %d / FAIL %d ----" % (PASS, FAIL))
    if FAIL:
        print("失败项：" + "; ".join(FAILED))
        return 1
    print("全部通过")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
