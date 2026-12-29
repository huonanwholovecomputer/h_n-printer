#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""阶段 3 验收：站点三模式（单面自动 / 自动双面 / 手动双面两趟）+ 人工点开始出纸 + 双端同级指令。

全部通过真实 Flask 后端（临时隔离目录 + 127.0.0.1 HTTP）与真实 StationRunner / CloudLink /
Ledger / manual_duplex.plan_passes 跑通，零 mock 跳步骤、不碰线上、不出纸。

覆盖：
  1. 自动双面无人值守（duplex_mode=auto, 4 页双面）→ print_pdf(duplex="on"), sheets=2, DONE；
  2. 硬规矩 1（单页硬闸门）：manual 模式下 1 页双面单直接按单面出纸，绝不进入 awaiting_flip；
  3. 人工点开始出纸（两条路径）：
     - 路径 A：站点 auto_start=False → 未收 start_print 不领单；手机端管理员发 start_print → 立刻拉单出纸并 ACK；
     - 路径 B：站点 auto_start=True 收到工作台 auto_print=0 单 → 暂存待开始队列不出纸、云端 state.queue_preview 展示 waiting_start=True；主机控制台发 start_print → 立刻出纸并 ACK；
  4. 手动双面两趟翻纸（硬规矩 2 & 12）：
     - 3 页双面单由 manual_duplex.plan_passes 产出 2 张纸（第 1 趟 [1,3]、第 2 趟 [None,2]）；
     - 第 1 趟完进入 awaiting_flip 并上报 pass1_done，云端 state.awaiting_flip 双端可见；
     - 未收到 flip_confirm 前连续再跑 2 轮 run_once：绝不自动打第 2 趟、绝不领下一单；
     - 手机端发 flip_confirm → 主机消费指令、ACK、发 pass2_start、打第 2 趟、DONE + print_success；
  5. 手动双面跳过（硬规矩 13）：
     - 主机控制台发 flip_skip → 绝不发 print_fail，写入 remedy_pending.json 半成品补救，ACK 并释放待翻纸锁。
"""
from __future__ import annotations

import hashlib
import io
import json
import os
import shutil
import sys
import tempfile
import threading
import traceback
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
from local_print_tool.station.cloud_link import CloudLink  # noqa: E402
from local_print_tool.station.config import StationConfig  # noqa: E402
from local_print_tool.station.job_runner import StationRunner  # noqa: E402
from local_print_tool.station.ledger import Ledger  # noqa: E402
from local_print_tool.station import protocol as P  # noqa: E402

IGNORE = shutil.ignore_patterns(
    "__pycache__", "*.pyc", "orders.db", "orders.db-*", "users.db", "users.db-*",
    "uploads", "logs", "venv", ".venv", "config.py", "devices.json",
    "device_secrets.json", "stack_intent.json", "device_pin_order.json",
    "printer_claim.json", "recent_orders_config.json",
)

TEST_TOKEN = "TEST-STATION-MODES-TOKEN"
TEST_STATION_ID = "station-modes-01"
TEST_ADMIN_OPENID = "TEST-ADMIN-OPENID-M3"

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


class RecordingFakePrinter:
    """记录全部打印调用的假真机后端（复用真实 manual_duplex.plan_passes）。"""

    def __init__(self, page_map: dict[str, int]):
        self.page_map = page_map
        self.calls: list[dict] = []

    def convert(self, source_path: Path, output_pdf: Path, **_kw) -> None:
        shutil.copyfile(source_path, output_pdf)

    def page_count(self, pdf_path: Path) -> int:
        for k, v in self.page_map.items():
            if k in pdf_path.name:
                return v
        return 1

    def page_indices(self, _page_range: str, total_pages: int) -> list[int]:
        return list(range(total_pages))

    def print_pdf(self, pdf_path: Path, *, copies: int, duplex: str = "off",
                  duplex_mode: str = "long-edge", page_range: str = "", orientation: str = ""):
        self.calls.append({
            "kind": "print_pdf",
            "pdf": pdf_path.name,
            "copies": copies,
            "duplex": duplex,
            "duplex_mode": duplex_mode,
        })
        return True, "ok"

    def plan_manual_duplex(self, pages: list[int], *, copies: int = 1, label: str = "",
                           duplex_mode: str = "long-edge", second_rotate_180: bool = True):
        tool_dir = str(REPO / "local_print_tool")
        if tool_dir not in sys.path:
            sys.path.insert(0, tool_dir)
        import manual_duplex  # noqa: PLC0415

        rot = manual_duplex.rotate_second_for(bool(second_rotate_180), duplex_mode)
        fp = manual_duplex.FilePlan(label=label, pages=list(pages), duplex=True, second_rotate=rot)
        return manual_duplex.plan_passes([fp], copies=copies, second_rotate_180=second_rotate_180)

    def print_plan_pass(self, plan, pdf_path: Path, *, which: int, second_rotate_180: bool = True):
        self.calls.append({
            "kind": "print_plan_pass",
            "which": which,
            "pdf": pdf_path.name,
            "pages": plan.pass_pages(which),
            "sheets": plan.sheet_count,
            "second_rotate_180": second_rotate_180,
        })
        return True, "pass%d ok" % which


def boot_backend():
    tmp = tempfile.mkdtemp(prefix="verify_station_modes_")
    dst = os.path.join(tmp, "printer-backend")
    shutil.copytree(str(BACKEND_SRC), dst, ignore=IGNORE)
    with open(os.path.join(dst, "config.py"), "w", encoding="utf-8") as fp:
        fp.write(
            "SECRET_KEY = 'TEST-SECRET-MODES'\n"
            "TOKEN = %r\n"
            "ADMIN_OPENIDS = [%r]\n"
            "SUPER_ADMIN_OPENIDS = [%r]\n"
            "WECHAT_APPID = 'TEST-APPID'\n"
            "WECHAT_APPSECRET = 'TEST-SECRET'\n"
            % (TEST_TOKEN, TEST_ADMIN_OPENID, TEST_ADMIN_OPENID)
        )
    orig_cwd = os.getcwd()
    os.chdir(dst)
    sys.path.insert(0, dst)
    import app as backend_app  # type: ignore  # noqa: PLC0415

    backend_app.init_db()
    backend_app.register_device(TEST_STATION_ID, "Modes Station")
    backend_app.touch_printer_heartbeat(TEST_STATION_ID)
    backend_app._set_station_claim(TEST_STATION_ID, True, "Modes Station")

    srv = make_server("127.0.0.1", 0, backend_app.app, threaded=True)
    port = srv.server_port
    backend_app.PUBLIC_BASE_URL = "http://127.0.0.1:%d" % port
    th = threading.Thread(target=srv.serve_forever, daemon=True)
    th.start()
    return tmp, dst, orig_cwd, backend_app, srv, port


def add_upload_and_order(backend_app, backend_dir: str, *, file_id: str, content: bytes,
                         file_name: str, pages: int, duplex: str, auto_print: int = 1,
                         order_num: str) -> tuple[int, int, str]:
    uploads = Path(backend_dir) / "uploads"
    uploads.mkdir(parents=True, exist_ok=True)
    saved = uploads / (file_id + ".pdf")
    saved.write_bytes(content)
    md5 = hashlib.md5(content).hexdigest()
    conn = backend_app.get_db()
    try:
        conn.execute(
            "INSERT INTO files (id, original_name, saved_name, path, size, created_at, openid, md5, page_count)"
            " VALUES (?, ?, ?, ?, ?, '2026-12-29 23:50:00', ?, ?, ?)",
            (file_id, file_name, saved.name, str(saved), len(content), TEST_ADMIN_OPENID, md5, pages),
        )
        cur = conn.execute(
            "INSERT INTO orders (file_id, file, copies, status, created_at, openid,"
            " duplex, page_count, price_per_page, total_price, order_number,"
            " source, auto_print, target_client, station_id)"
            " VALUES (?, ?, 1, 'queued', '2026-12-29 23:50:00', ?, ?, ?, 0.3, 0.3,"
            " ?, 'local', ?, ?, ?)",
            (file_id, file_name, TEST_ADMIN_OPENID, duplex, pages, order_num,
             int(auto_print), TEST_STATION_ID, TEST_STATION_ID),
        )
        oid = int(cur.lastrowid)
        cur2 = conn.execute(
            "INSERT INTO order_files (order_id, file_id, file_name, copies, duplex,"
            " page_count, status, created_at)"
            " VALUES (?, ?, ?, 1, ?, ?, 'queued', '2026-12-29 23:50:00')",
            (oid, file_id, file_name, duplex, pages),
        )
        tid = int(cur2.lastrowid)
        conn.commit()
        return oid, tid, md5
    finally:
        conn.close()


def task_row(backend_app, tid: int) -> dict:
    conn = backend_app.get_db()
    try:
        r = conn.execute("SELECT status, stage, batch_id FROM order_files WHERE id=?", (tid,)).fetchone()
        return dict(r) if r else {}
    finally:
        conn.close()


def main() -> int:
    tmp = ""
    orig_cwd = os.getcwd()
    srv = None
    try:
        tmp, backend_dir, orig_cwd, backend_app, srv, port = boot_backend()
        base_url = "http://127.0.0.1:%d" % port
        client = backend_app.app.test_client()
        admin_tok = backend_app._issue_login_token(TEST_ADMIN_OPENID)
        admin_hdr = {"Authorization": "Bearer " + admin_tok}

        with tempfile.TemporaryDirectory(prefix="hn_modes_station_") as sdir:
            cfg = StationConfig(
                station_id=TEST_STATION_ID,
                station_name="Modes Station",
                api_url=base_url,
                token=TEST_TOKEN,
                dry_run=False,
                data_dir=str(Path(sdir) / "data"),
                allow_remote=False,
                printer_name="FAKE-PRINTER",
                paper="A4",
                duplex_mode="auto",
                auto_start=True,
                second_rotate_180=True,
            )
            cfg.ensure_dirs()
            cfg_path = cfg.save(Path(sdir) / "station_config.json")
            ledger = Ledger(cfg.ledger_path, station_id=cfg.station_id)
            cloud = CloudLink(cfg, ledger)
            page_map: dict[str, int] = {}
            printer = RecordingFakePrinter(page_map)
            runner = StationRunner(cfg, ledger, cloud, printer=printer, keepalive_interval=30.0)

            try:
                print("\n== 1. 自动双面无人值守（duplex=auto, 4页双面）==")
                assert C.register_station(cfg, name="Modes", duplex="auto", auto_start=True).ok
                oid1, tid1, md5_1 = add_upload_and_order(
                    backend_app, backend_dir, file_id="f-auto-4p", content=b"%PDF-auto-4p",
                    file_name="auto4.pdf", pages=4, duplex="on", auto_print=1, order_num="ORD-AUTO-1",
                )
                page_map[md5_1] = 4
                s1 = runner.run_once(flush_force=True)
                check("自动双面无人值守 1 轮出纸完成",
                      s1.printed == 1 and len(printer.calls) == 1
                      and printer.calls[0]["kind"] == "print_pdf"
                      and printer.calls[0]["duplex"] == "on", (s1, printer.calls))
                tr1 = task_row(backend_app, tid1)
                check("云端任务状态已变 sent / printed",
                      tr1.get("status") == "sent" and tr1.get("stage") == "printed", tr1)

                print("\n== 2. 硬规矩 1：手动双面站点收到 1 页双面单 → 强制单面直出不翻纸 ==")
                assert C.register_station(cfg, name="Modes", duplex="manual", auto_start=True).ok
                cfg.duplex_mode = "manual"
                oid2, tid2, md5_2 = add_upload_and_order(
                    backend_app, backend_dir, file_id="f-1p-dup", content=b"%PDF-1p-dup",
                    file_name="onepage.pdf", pages=1, duplex="on", auto_print=1, order_num="ORD-1P-2",
                )
                page_map[md5_2] = 1
                printer.calls.clear()
                s2 = runner.run_once(flush_force=True)
                check("1 页双面单强制按单面直出且不进入 awaiting_flip",
                      s2.printed == 1 and runner._awaiting_flip is None
                      and len(printer.calls) == 1 and printer.calls[0]["kind"] == "print_pdf"
                      and printer.calls[0]["duplex"] == "off", (s2, printer.calls))

                print("\n== 3. 人工点开始出纸（工作台 auto_print=0 单 + 主机控制台发 start_print）==")
                oid3, tid3, md5_3 = add_upload_and_order(
                    backend_app, backend_dir, file_id="f-hold-start", content=b"%PDF-hold-start",
                    file_name="manual_start.pdf", pages=2, duplex="off", auto_print=0, order_num="ORD-HOLD-3",
                )
                page_map[md5_3] = 2
                printer.calls.clear()
                s3a = runner.run_once(flush_force=True)
                check("auto_print=0 单被暂存待开始，不出纸",
                      s3a.printed == 0 and len(printer.calls) == 0
                      and any(o.action == "awaiting_start" for o in s3a.outcomes), s3a)
                st_hold = client.get("/api/station/state?station_id=" + TEST_STATION_ID, headers=admin_hdr).get_json()
                check("云端 state.queue_preview 展示已预拉待开始任务（waiting_start=True）",
                      any(q.get("task_id") == tid3 and q.get("waiting_start") is True
                          for q in (st_hold.get("queue_preview") or [])), st_hold)
                # 主机控制台发 start_print 指令
                rc_start = C.send_station_command(cfg, "start_print", task_id=tid3, order_id=oid3, source="host_ui")
                check("主机控制台发送 start_print 指令成功", rc_start.ok, rc_start)
                s3b = runner.run_once(flush_force=True)
                check("收到 start_print 后立刻出纸完成",
                      s3b.printed == 1 and len(printer.calls) == 1
                      and task_row(backend_app, tid3).get("status") == "sent", (s3b, printer.calls))

                print("\n== 4. 站点 auto_start=False 模式 + 手机端管理员发 start_print ==")
                assert C.register_station(cfg, name="Modes", duplex="manual", auto_start=False).ok
                cfg.auto_start = False
                runner._cloud_caps["auto_start"] = False
                oid4, tid4, md5_4 = add_upload_and_order(
                    backend_app, backend_dir, file_id="f-autostart-off", content=b"%PDF-autostart-off",
                    file_name="site_manual.pdf", pages=2, duplex="off", auto_print=1, order_num="ORD-SITE-4",
                )
                page_map[md5_4] = 2
                printer.calls.clear()
                s4a = runner.run_once(flush_force=True)
                check("auto_start=False 且未点开始前，不锁单不出纸（云端仍 queued）",
                      s4a.polled == 0 and len(printer.calls) == 0
                      and task_row(backend_app, tid4).get("status") == "queued", s4a)
                # 手机端管理员点开始出纸
                rm_start = client.post(
                    "/api/station/command", headers=admin_hdr,
                    json={"station_id": TEST_STATION_ID, "command": "start_print",
                          "task_id": tid4, "order_id": oid4, "source": "mobile"},
                )
                check("手机端发送 start_print 成功", rm_start.status_code == 200, rm_start.get_json())
                s4b = runner.run_once(flush_force=True)
                check("站点收到手机端 start_print 后拉单并出纸完成",
                      s4b.printed == 1 and len(printer.calls) == 1
                      and task_row(backend_app, tid4).get("status") == "sent", (s4b, printer.calls))

                print("\n== 5. 手动双面两趟（硬规矩 2 & 12）+ 手机端确认第 2 趟 ==")
                assert C.register_station(cfg, name="Modes", duplex="manual", auto_start=True).ok
                cfg.auto_start = True
                runner._cloud_caps["auto_start"] = True
                oid5, tid5, md5_5 = add_upload_and_order(
                    backend_app, backend_dir, file_id="f-manual-3p", content=b"%PDF-manual-3p",
                    file_name="manual3.pdf", pages=3, duplex="on", auto_print=1, order_num="ORD-MAN-5",
                )
                page_map[md5_5] = 3
                # 再塞一张排队单，验证待翻纸期间出纸槽独占（不领下一单）
                oid_next, tid_next, md5_next = add_upload_and_order(
                    backend_app, backend_dir, file_id="f-next-1p", content=b"%PDF-next-1p",
                    file_name="next.pdf", pages=1, duplex="off", auto_print=1, order_num="ORD-NEXT-6",
                )
                page_map[md5_next] = 1

                printer.calls.clear()
                s5a = runner.run_once(flush_force=True)
                check("手动双面 3 页第 1 趟打 [1, 3] 后进入 awaiting_flip",
                      len(printer.calls) == 1
                      and printer.calls[0]["kind"] == "print_plan_pass"
                      and printer.calls[0]["which"] == 1
                      and printer.calls[0]["pages"] == [1, 3]
                      and printer.calls[0]["sheets"] == 2
                      and runner._awaiting_flip is not None, (s5a, printer.calls))

                st_flip = client.get("/api/station/state?station_id=" + TEST_STATION_ID, headers=admin_hdr).get_json()
                af = st_flip.get("awaiting_flip") or {}
                check("云端 state.awaiting_flip 同步呈现待翻纸批次（双端同级可见）",
                      af.get("task_id") == tid5 and af.get("batch_id") == runner._awaiting_flip.task.batch_id
                      and af.get("sheets_expected") == 2, st_flip)

                # 硬规矩 12 + 出纸槽独占：再跑 2 轮不点确认，绝不自动打第 2 趟，也不领下一单
                runner.run_once(flush_force=False)
                runner.run_once(flush_force=False)
                check("未点击确认前绝不自动打第 2 趟，且不领下一单（出纸槽独占）",
                      len(printer.calls) == 1 and task_row(backend_app, tid_next).get("status") == "queued",
                      (printer.calls, task_row(backend_app, tid_next)))

                # 手机端管理员点击翻纸确认
                rm_flip = client.post(
                    "/api/station/command", headers=admin_hdr,
                    json={"station_id": TEST_STATION_ID, "command": "flip_confirm",
                          "task_id": tid5, "order_id": oid5,
                          "batch_id": af["batch_id"], "source": "mobile"},
                )
                check("手机端发送 flip_confirm 成功", rm_flip.status_code == 200, rm_flip.get_json())

                s5b = runner.run_once(flush_force=True)
                pass2_calls = [c for c in printer.calls if c.get("kind") == "print_plan_pass" and c.get("which") == 2]
                check("收到 flip_confirm 后打第 2 趟（逆序含空白占位 [None, 2]）并完成",
                      len(pass2_calls) == 1 and pass2_calls[0]["pages"] == [None, 2]
                      and runner._awaiting_flip is None
                      and task_row(backend_app, tid5).get("status") == "sent"
                      and task_row(backend_app, tid5).get("stage") == "printed",
                      (pass2_calls, task_row(backend_app, tid5)))

                # 排队的下一单顺畅打出
                if task_row(backend_app, tid_next).get("status") != "sent":
                    runner.run_once(flush_force=True)
                check("释放出纸槽后排队下一单正常完成",
                      task_row(backend_app, tid_next).get("status") == "sent",
                      task_row(backend_app, tid_next))

                print("\n== 6. 硬规矩 13：手动双面「跳过」记入补救、不发 print_fail ==")
                oid7, tid7, md5_7 = add_upload_and_order(
                    backend_app, backend_dir, file_id="f-skip-2p", content=b"%PDF-skip-2p",
                    file_name="skip2.pdf", pages=2, duplex="on", auto_print=1, order_num="ORD-SKIP-7",
                )
                page_map[md5_7] = 2
                runner.run_once(flush_force=True)
                check("skip 用例进入 awaiting_flip", runner._awaiting_flip is not None)
                skip_bid = runner._awaiting_flip.task.batch_id
                rc_skip = C.send_station_command(
                    cfg, "flip_skip", task_id=tid7, order_id=oid7, batch_id=skip_bid,
                    reason="纸盒空了稍后补打", source="host_ui",
                )
                check("主机控制台发送 flip_skip 成功", rc_skip.ok, rc_skip)
                runner.run_once(flush_force=True)
                tr7 = task_row(backend_app, tid7)
                rem_path = cfg.data_dir_path / "remedy_pending.json"
                rem_list = json.loads(rem_path.read_text(encoding="utf-8")) if rem_path.is_file() else []
                check("跳过第 2 趟不判失败（云端非 failed）、写入半成品补救台账并释放锁",
                      runner._awaiting_flip is None
                      and tr7.get("status") != "failed"
                      and any(item.get("batch_id") == skip_bid for item in rem_list),
                      (tr7, rem_list))
            finally:
                cloud.close()
                ledger.close()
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
