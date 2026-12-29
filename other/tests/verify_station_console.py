#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""主机控制台（control.py + status_ui.py）与云端双端同级指令通道（station_api D2）验收。

覆盖：
  1. local_print_tool/station/control.py：
     - set_claiming(True/False) 启停接单 → 实时进入/移出 /api/claiming_devices；
     - pause_station / resume_station / register_station（含所有者绑定同步）；
     - send_station_command（start_print / flip_confirm / flip_skip）幂等去重；
     - update_local_config（演练⇄真机切换、缺打印队列拦截、原子保存）与 clear_fault_file / read_recent_logs；
     - token 绝不泄露到返回文案。
  2. mobile_apps/printer-backend/station_api.py（D2 同级控制面）：
     - 管理员 Bearer 登录态与设备 token 同级访问 state / claim / pause / resume / list / command；
     - 普通用户 Bearer 被 403 拒绝；
     - start_print / flip_confirm 跨端并发点击自动去重（duplicate=True），绝不发两次第 2 趟；
     - flip_confirm 超 TTL 自动置 expired，站点拉取 /api/station/commands 不再下发；
     - /api/station/commands 与 /api/station/command_ack 严格只认设备 token（拒绝管理员 Bearer）；
     - /api/station/state 返回 claiming / awaiting_flip / pending_commands / queue_preview。
  3. status_ui.py 模块级导出与按钮/弹窗类可导入。
"""
from __future__ import annotations

import io
import json
import os
import shutil
import sys
import tempfile
import threading
import traceback
from datetime import datetime, timedelta
from pathlib import Path
from werkzeug.serving import make_server

REPO = Path(__file__).resolve().parents[2]
BACKEND_SRC = REPO / "mobile_apps" / "printer-backend"
if str(REPO) not in sys.path:
    sys.path.insert(0, str(REPO))
try:
    sys.stdout = io.TextIOWrapper(sys.stdout.buffer, encoding="utf-8",
                                  errors="replace", line_buffering=True)
except Exception:
    pass

from local_print_tool.station import control as C  # noqa: E402
from local_print_tool.station import status_snapshot as S  # noqa: E402
from local_print_tool.station import status_ui as UI  # noqa: E402
from local_print_tool.station.config import StationConfig  # noqa: E402

IGNORE = shutil.ignore_patterns(
    "__pycache__", "*.pyc", "orders.db", "orders.db-*", "users.db", "users.db-*",
    "uploads", "logs", "venv", ".venv", "config.py", "devices.json",
    "device_secrets.json", "stack_intent.json", "device_pin_order.json",
    "printer_claim.json", "recent_orders_config.json",
)

TEST_TOKEN = "TEST-STATION-CONSOLE-TOKEN"
TEST_STATION_ID = "station-console-test"
TEST_ADMIN_OPENID = "TEST-ADMIN-OPENID-01"
TEST_USER_OPENID = "TEST-USER-OPENID-01"

PASS = 0
FAIL = 0
FAILED: list[str] = []


def check(name: str, cond: bool, detail: object = "") -> bool:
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


def boot_isolated_backend():
    tmp = tempfile.mkdtemp(prefix="verify_station_console_")
    dst = os.path.join(tmp, "printer-backend")
    shutil.copytree(str(BACKEND_SRC), dst, ignore=IGNORE)
    cfg_py = (
        "SECRET_KEY = 'TEST-SECRET-KEY-CONSOLE'\n"
        "TOKEN = %r\n"
        "ADMIN_OPENIDS = [%r]\n"
        "SUPER_ADMIN_OPENIDS = [%r]\n"
        "WECHAT_APPID = 'TEST-APPID'\n"
        "WECHAT_APPSECRET = 'TEST-SECRET'\n"
    ) % (TEST_TOKEN, TEST_ADMIN_OPENID, TEST_ADMIN_OPENID)
    with open(os.path.join(dst, "config.py"), "w", encoding="utf-8") as fp:
        fp.write(cfg_py)

    orig_cwd = os.getcwd()
    os.chdir(dst)
    sys.path.insert(0, dst)
    import app as backend_app  # type: ignore  # noqa: PLC0415
    import station_api as backend_station_api  # type: ignore  # noqa: PLC0415

    backend_app.init_db()
    backend_app.register_device(TEST_STATION_ID, "Console Test Station")
    backend_app.touch_printer_heartbeat(TEST_STATION_ID)

    # 准备可控时钟（用于验证短 TTL 过期）
    clock = {"now": datetime(2026, 12, 29, 23, 40, 0)}
    backend_station_api._DEPS["now"] = lambda: clock["now"].strftime("%Y-%m-%d %H:%M:%S")

    srv = make_server("127.0.0.1", 0, backend_app.app, threaded=True)
    port = srv.server_port
    th = threading.Thread(target=srv.serve_forever, daemon=True)
    th.start()
    return tmp, orig_cwd, backend_app, backend_station_api, clock, srv, port


def seed_order_and_task(backend_app, *, target: str, duplex: str, auto_print: int,
                        status: str = "queued", stage: str = "", batch_id: str = "",
                        operator_client: str = "") -> tuple[int, int]:
    conn = backend_app.get_db()
    try:
        cur = conn.execute(
            "INSERT INTO orders (file_id, file, copies, status, created_at, openid,"
            " duplex, page_count, price_per_page, total_price, order_number,"
            " source, auto_print, target_client, station_id)"
            " VALUES ('f1','demo.pdf',1,'queued','2026-12-29 23:40:00',?,?,1,0.3,0.3,"
            " ?, 'local', ?, ?, ?)",
            (TEST_ADMIN_OPENID, duplex,
             "TEST-ORD-%d" % int(auto_print * 10 + (1 if duplex == "on" else 0)),
             int(auto_print), target, target),
        )
        oid = int(cur.lastrowid)
        cur2 = conn.execute(
            "INSERT INTO order_files (order_id, file_id, file_name, copies, duplex,"
            " page_count, status, stage, batch_id, operator_client, sheets_expected,"
            " pass1_done_at, created_at)"
            " VALUES (?, 'f1', 'demo.pdf', 1, ?, 4, ?, ?, ?, ?, 2, '2026-12-29 23:40:00',"
            " '2026-12-29 23:40:00')",
            (oid, duplex, status, stage, batch_id, operator_client),
        )
        tid = int(cur2.lastrowid)
        conn.commit()
        return oid, tid
    finally:
        conn.close()


def main() -> int:
    tmp = ""
    orig_cwd = os.getcwd()
    srv = None
    try:
        tmp, orig_cwd, backend_app, backend_station_api, clock, srv, port = boot_isolated_backend()
        base_url = "http://127.0.0.1:%d" % port
        client = backend_app.app.test_client()

        admin_tok = backend_app._issue_login_token(TEST_ADMIN_OPENID)
        user_tok = backend_app._issue_login_token(TEST_USER_OPENID)
        admin_hdr = {"Authorization": "Bearer " + admin_tok}
        user_hdr = {"Authorization": "Bearer " + user_tok}
        dev_hdr = {
            "X-Printer-Token": TEST_TOKEN,
            "X-Station-API": "1",
            "X-Station-Id": TEST_STATION_ID,
        }

        with tempfile.TemporaryDirectory(prefix="hn_console_cfg_") as cfg_dir:
            cfg_path = Path(cfg_dir) / "station_config.json"
            cfg = StationConfig(
                station_id=TEST_STATION_ID,
                station_name="小型测试主机",
                api_url=base_url,
                token=TEST_TOKEN,
                dry_run=True,
                data_dir=str(Path(cfg_dir) / "data"),
                allow_remote=False,
                printer_name="",
                paper="A4",
            )
            cfg.ensure_dirs()
            cfg.save(cfg_path)

            print("\n== 1. 主机控制层：启停接单 / 暂停恢复 / 能力申报 / 本地配置 ==")
            # 初始未接单
            st0 = S.fetch_cloud_state(cfg, timeout=3.0)
            check("初始 state.claiming=False & take_orders=False",
                  st0.get("success") is True and st0.get("claiming") is False
                  and st0.get("take_orders") is False, st0)

            # 启用接单
            r_claim = C.set_claiming(cfg, True, timeout=3.0)
            check("set_claiming(True) 成功", r_claim.ok, r_claim)
            c_devs = client.get("/api/claiming_devices").get_json()
            c_ids = [d["client_id"] for d in (c_devs.get("devices") or [])]
            check("启用接单后 /api/claiming_devices 立刻包含该站点",
                  TEST_STATION_ID in c_ids, c_ids)

            # 申报能力（手动双面 + 人工起打）+ 绑定所有者
            r_reg = C.register_station(
                cfg, name="小型打印主机A", owner_name="TEST-OWNER",
                location="宿舍桌角", duplex="manual", auto_start=False,
                max_queue=15, sync_owner_binding=True, timeout=3.0,
            )
            check("register_station + 绑定所有者成功", r_reg.ok, r_reg)
            st1 = S.fetch_cloud_state(cfg, timeout=3.0)
            check("state 反映 claiming=True / duplex=manual / auto_start=False / owner_name",
                  st1.get("claiming") is True
                  and st1.get("capabilities", {}).get("duplex") == "manual"
                  and st1.get("auto_start") is False
                  and st1.get("owner_name") == "TEST-OWNER", st1)

            # 暂停 & 恢复
            r_pause = C.pause_station(cfg, reason="换纸", timeout=3.0)
            check("pause_station 成功", r_pause.ok, r_pause)
            st_p = S.fetch_cloud_state(cfg, timeout=3.0)
            check("暂停后 paused=True 但 claiming 仍为 True、take_orders=False",
                  st_p.get("paused") is True and st_p.get("claiming") is True
                  and st_p.get("take_orders") is False
                  and st_p.get("pause_reason") == "换纸", st_p)

            r_res = C.resume_station(cfg, timeout=3.0)
            check("resume_station 成功", r_res.ok, r_res)
            st_r = S.fetch_cloud_state(cfg, timeout=3.0)
            check("恢复后 paused=False & take_orders=True",
                  st_r.get("paused") is False and st_r.get("take_orders") is True, st_r)

            # 本地配置校验与 FAULT 清除 / 日志读取
            r_bad_real = C.update_local_config(cfg_path, dry_run=False, printer_name="")
            check("真机无打印机名被拦截", not r_bad_real.ok and r_bad_real.code == "CONFIG_INVALID", r_bad_real)
            r_ok_real = C.update_local_config(
                cfg_path, dry_run=False, printer_name="TEST-PRINTER-1020",
                paper="A4", verify_printer_on_real=False,
            )
            check("真机带打印机名可原子保存",
                  r_ok_real.ok and StationConfig.load(cfg_path).dry_run is False
                  and StationConfig.load(cfg_path).printer_name == "TEST-PRINTER-1020",
                  r_ok_real)
            fault_file = cfg.data_dir_path / "FAULT"
            fault_file.write_text("JAM TEST", encoding="utf-8")
            r_cf = C.clear_fault_file(cfg)
            check("clear_fault_file 删除 FAULT 文件", r_cf.ok and not fault_file.exists(), r_cf)
            (cfg.logs_dir / "station.log").write_text("l1\nl2\nl3\n", encoding="utf-8")
            check("read_recent_logs 读取日志行", C.read_recent_logs(cfg, max_lines=2) == ["l2", "l3"])

            print("\n== 2. 双端同级控制面（管理员 Bearer + 设备 Token + 指令幂等与 TTL）==")
            oid_q, tid_q = seed_order_and_task(
                backend_app, target=TEST_STATION_ID, duplex="off", auto_print=0, status="queued",
            )
            oid_f, tid_f = seed_order_and_task(
                backend_app, target=TEST_STATION_ID, duplex="on", auto_print=0,
                status="printing", stage="awaiting_flip",
                batch_id="11111111-1111-4111-8111-111111111111",
                operator_client=TEST_STATION_ID,
            )

            # 管理员 Bearer 查站点列表 & 状态
            resp_list = client.get("/api/station/list", headers=admin_hdr)
            j_list = resp_list.get_json()
            check("管理员 Bearer 可拉 /api/station/list 且包含本站",
                  resp_list.status_code == 200 and j_list.get("success") is True
                  and any(s["station_id"] == TEST_STATION_ID for s in (j_list.get("stations") or [])),
                  j_list)

            # 普通用户被拒
            resp_u = client.get("/api/station/state?station_id=" + TEST_STATION_ID, headers=user_hdr)
            check("普通用户 Bearer 访问 /api/station/state 返回 403",
                  resp_u.status_code == 403, resp_u.get_json())

            # 管理员 Bearer 查 state：能看到 queue_preview(含 auto_print=False) 与 awaiting_flip
            resp_st = client.get("/api/station/state?station_id=" + TEST_STATION_ID, headers=admin_hdr)
            j_st = resp_st.get_json()
            check("state 返回 awaiting_flip 与 queue_preview（含人工起打标记）",
                  resp_st.status_code == 200
                  and (j_st.get("awaiting_flip") or {}).get("batch_id") == "11111111-1111-4111-8111-111111111111"
                  and len(j_st.get("queue_preview") or []) == 1
                  and (j_st["queue_preview"][0].get("auto_print") is False),
                  j_st)

            # 主机发 start_print，手机端随后再点同任务 start_print → 自动去重不重复下发
            r_cmd1 = C.send_station_command(
                cfg, "start_print", task_id=tid_q, order_id=oid_q, source="host_ui", timeout=3.0,
            )
            check("主机发送 start_print 成功", r_cmd1.ok and not r_cmd1.data.get("duplicate"), r_cmd1)
            r_cmd2 = client.post(
                "/api/station/command",
                headers=admin_hdr,
                json={"station_id": TEST_STATION_ID, "command": "start_print",
                      "task_id": tid_q, "order_id": oid_q, "source": "mobile"},
            )
            j_cmd2 = r_cmd2.get_json()
            check("手机端同级点击同任务 start_print 自动去重（duplicate=True，同 cmd_id）",
                  r_cmd2.status_code == 200 and j_cmd2.get("duplicate") is True
                  and j_cmd2["command"]["cmd_id"] == r_cmd1.data["command"]["cmd_id"],
                  j_cmd2)

            # 手机端点击 flip_confirm，主机再点同批次 flip_confirm → 去重，绝不发两次第 2 趟
            r_flip1 = client.post(
                "/api/station/command",
                headers=admin_hdr,
                json={"station_id": TEST_STATION_ID, "command": "flip_confirm",
                      "task_id": tid_f, "order_id": oid_f,
                      "batch_id": "11111111-1111-4111-8111-111111111111", "source": "mobile"},
            )
            j_flip1 = r_flip1.get_json()
            check("手机端管理员发送 flip_confirm 成功（默认短 TTL=15s）",
                  r_flip1.status_code == 200 and j_flip1.get("success") is True
                  and j_flip1["command"]["ttl_seconds"] == 15, j_flip1)

            r_flip2 = C.send_station_command(
                cfg, "flip_confirm", task_id=tid_f, order_id=oid_f,
                batch_id="11111111-1111-4111-8111-111111111111", source="host_ui", timeout=3.0,
            )
            check("主机再点同批次 flip_confirm 自动去重",
                  r_flip2.ok and r_flip2.data.get("duplicate") is True
                  and r_flip2.data["command"]["cmd_id"] == j_flip1["command"]["cmd_id"],
                  r_flip2)

            # /api/station/commands 只认设备 token，拒绝管理员 Bearer
            resp_adm_pull = client.get("/api/station/commands?station_id=" + TEST_STATION_ID, headers=admin_hdr)
            check("/api/station/commands 拒绝管理员 Bearer（403）",
                  resp_adm_pull.status_code == 403, resp_adm_pull.get_json())

            # 设备拉取 pending 指令并 ACK start_print
            resp_dev_pull = client.get("/api/station/commands?client_id=" + TEST_STATION_ID, headers=dev_hdr)
            j_pull = resp_dev_pull.get_json()
            check("设备拉取到 2 条未过期指令（start_print + flip_confirm）",
                  resp_dev_pull.status_code == 200 and j_pull.get("count") == 2, j_pull)

            start_cmd_id = r_cmd1.data["command"]["cmd_id"]
            resp_ack = client.post(
                "/api/station/command_ack",
                headers=dev_hdr,
                json={"station_id": TEST_STATION_ID, "cmd_id": start_cmd_id,
                      "ok": True, "message": "已开始打印"},
            )
            check("设备 ACK 指令成功且状态变为 acked",
                  resp_ack.status_code == 200
                  and (resp_ack.get_json().get("command") or {}).get("status") == "acked",
                  resp_ack.get_json())

            # 推进时钟 20 秒：flip_confirm（TTL 15s）自动过期，不再下发
            clock["now"] = clock["now"] + timedelta(seconds=20)
            resp_pull_after = client.get("/api/station/commands?client_id=" + TEST_STATION_ID, headers=dev_hdr)
            j_after = resp_pull_after.get_json()
            check("超过 15s 后 flip_confirm 自动过期不再下发（防断网恢复误放行第 2 趟）",
                  resp_pull_after.status_code == 200 and j_after.get("count") == 0, j_after)

            # 管理员通过 /api/station/claim 关闭接单
            resp_unclaim = client.post(
                "/api/station/claim",
                headers=admin_hdr,
                json={"station_id": TEST_STATION_ID, "enable": False},
            )
            check("管理员可通过 /api/station/claim 关闭接单",
                  resp_unclaim.status_code == 200 and resp_unclaim.get_json().get("claiming") is False,
                  resp_unclaim.get_json())
            c_devs2 = client.get("/api/claiming_devices").get_json()
            check("关闭接单后站点已从 /api/claiming_devices 移除",
                  TEST_STATION_ID not in [d["client_id"] for d in (c_devs2.get("devices") or [])])

            # token 脱敏检查
            check("control 返回消息不泄露设备 token",
                  TEST_TOKEN not in json.dumps(r_claim.data) and TEST_TOKEN not in r_claim.message)

            print("\n== 3. status_ui 控制台模块导出检查 ==")
            check("status_ui 暴露 StatusWindow / StationSettingsDialog / LogViewerDialog / main",
                  all(hasattr(UI, k) for k in ("StatusWindow", "StationSettingsDialog", "LogViewerDialog", "main")))

    except Exception:
        traceback.print_exc()
        return 1
    finally:
        if srv is not None:
            srv.shutdown()
            srv.server_close()
        os.chdir(orig_cwd)
        if tmp and os.path.isdir(tmp):
            shutil.rmtree(tmp, ignore_errors=True)

    print("\n---- 汇总：PASS %d / FAIL %d ----" % (PASS, FAIL))
    if FAIL:
        print("失败项：" + "; ".join(FAILED))
        return 1
    print("全部通过")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
