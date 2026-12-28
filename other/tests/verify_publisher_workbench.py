# -*- coding: utf-8 -*-
"""验收 · 云端下单工作台重设计（直发打印主机 + 标准云端订单 + 内置追踪）"""
import io
import os
import shutil
import sys
import tempfile
from datetime import datetime

sys.stdout = io.TextIOWrapper(sys.stdout.buffer, encoding="utf-8", errors="replace", line_buffering=True)
REPO = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
LOCAL = os.path.join(REPO, "local_print_tool")
BACKEND_SRC = os.path.join(REPO, "mobile_apps", "printer-backend")
sys.path.insert(0, LOCAL)
os.environ.setdefault("QT_QPA_PLATFORM", "offscreen")

RESULTS = []


def check(name, cond, detail=""):
    RESULTS.append(bool(cond))
    print(f"[{'PASS' if cond else 'FAIL'}] {name}" + (f"  -- {detail}" if detail else ""))


# ================ 1. 后端：显式 is_admin_print=0（标准接单）+ 附加服务 ================
print("\n=== 1. 后端：支持标准接单（计入营收）与附加服务 ===")
TMP = tempfile.mkdtemp(prefix="hn_pub_wb_")
DST = os.path.join(TMP, "printer-backend")
shutil.copytree(BACKEND_SRC, DST, ignore=shutil.ignore_patterns(
    "__pycache__", "orders.db", "users.db", "uploads", "logs", "venv",
    "config.py", "stack_intent.json", "recent_orders_config.json",
    "device_pin_order.json", "printer_claim.json", "devices.json"))
sys.path.insert(0, DST)
old_cwd = os.getcwd()
os.chdir(DST)
os.environ["FLASK_ENV"] = "development"
import app as backend

backend.init_db()
backend.register_device("WB-PUB-01", "主电脑")
backend.register_device("WB-HOST-01", "小型打印主机")
tok, _ = backend.issue_device_token("WB-PUB-01", label="主电脑", scopes=["print", "admin"])
HDR = {"X-Printer-Token": tok, "X-Client-Id": "WB-PUB-01"}
client = backend.app.test_client()
client.post("/api/printer/claim", headers=HDR, json={"client_id": "WB-HOST-01"})
client.post("/api/printer/bind_owner", headers=HDR, json={"client_id": "WB-PUB-01", "owner_name": "店长A"})
client.post("/api/printer/bind_owner", headers=HDR, json={"client_id": "WB-HOST-01", "owner_name": "店长A"})

r_up = client.post("/api/publisher/upload", headers=HDR,
                   data={"file": (io.BytesIO(b"%PDF-1.4\n"), "合同.pdf")})
fid = (r_up.get_json() or {}).get("file_id") or ""
check("上传成功拿 file_id", r_up.status_code == 200 and bool(fid), str(r_up.get_json()))

# 1a) 显式 is_admin_print=0 + auto_print=0 + 附加服务 + 备注
r_rev = client.post("/api/publisher/orders", headers=HDR, json={
    "client_request_id": "wb-rev-1",
    "target_client_id": "WB-HOST-01",
    "schedule_mode": "now",
    "auto_print": 0,
    "is_admin_print": 0,
    "cover_page": 1,
    "urgency": "中",
    "remark": "左上角装订",
    "files": [{"file_id": fid, "file": "合同.pdf", "copies": 2, "duplex": "on"}],
})
j_rev = r_rev.get_json() or {}
check("标准接单（is_admin_print=0, auto_print=0）建单 200",
      r_rev.status_code == 200 and j_rev.get("success"), str(j_rev)[:200])

conn = backend.get_db()
try:
    row = conn.execute("SELECT is_admin_print, owner_name, auto_print, remark, cover_page, urgency FROM orders WHERE id = ?",
                       (j_rev.get("order_id"),)).fetchone()
finally:
    conn.close()
check("库内 is_admin_print=0（计入营收）、owner_name=店长A、auto_print=0、remark/cover_page/urgency 落库",
      row is not None and row["is_admin_print"] == 0 and row["owner_name"] == "店长A"
      and row["auto_print"] == 0 and row["remark"] == "左上角装订"
      and row["cover_page"] == 1 and row["urgency"] == "中",
      dict(row) if row else "None")

# 1b) list_orders 返回 target_label / auto_print / remark / is_admin_print
r_list = client.get("/api/publisher/orders", headers=HDR)
j_list = r_list.get_json() or {}
o0 = (j_list.get("orders") or [{}])[0]
check("publisher/orders 返回 is_admin_print=False / auto_print=0 / remark / target_label",
      o0.get("is_admin_print") is False and o0.get("auto_print") == 0
      and o0.get("remark") == "左上角装订" and "WB-HOST-01" in (o0.get("target_label") or ""),
      str({k: o0.get(k) for k in ("is_admin_print", "auto_print", "remark", "target_label")}))

os.chdir(old_cwd)

# ================ 2. 前端工作台 UI & 交互逻辑 ================
print("\n=== 2. 前端云端下单工作台（直发主机 + 标准云端单 + 内置追踪）===")
from PySide6.QtWidgets import QApplication
_qt = QApplication.instance() or QApplication([])
from publisher_dialog import PublisherDialog
from publisher_store import PublisherStore

SAMPLE_PDF = os.path.join(TMP, "demo.pdf")
with open(SAMPLE_PDF, "wb") as fh:
    fh.write(b"%PDF-1.4\n% demo\n")

cfg = type("Cfg", (), {
    "cloud_enabled": True,
    "cloud_api_url": "http://127.0.0.1:9",
    "cloud_device_token": "tok-1",
    "cloud_owner_name": "店长A",
    "price_simplex": 0.30,
    "price_duplex": 0.40,
})()
store = PublisherStore(os.path.join(TMP, "pub.db"))

# 禁用网络线程，纯测 UI 与业务逻辑
_orig_load = PublisherDialog._load_server
_orig_poll = PublisherDialog._start_tracker_poll
PublisherDialog._load_server = lambda self: None
PublisherDialog._start_tracker_poll = lambda self: None

dlg = PublisherDialog(None, cfg, "SELF-PC", store, [
    {"path": SAMPLE_PDF, "file": "数据结构讲义.pdf", "page_count": 8, "copies": 2, "duplex": "on", "page_range": ""},
    {"path": SAMPLE_PDF, "file": "单页封面.png", "page_count": 1, "copies": 1, "duplex": "on", "page_range": ""},
])
dlg._save_last_target_id("")
dlg._on_server_loaded({
    "server": {"server_time": datetime.now().strftime("%Y-%m-%d %H:%M:%S"), "tz": "Asia/Shanghai"},
    "me": {"owner_name": "店长A"},
    "pricing": {
        "simplex_price": 0.30, "duplex_price": 0.40, "cover_page_price": 0.10,
        "delivery_locations": ["1号楼北楼", "图书馆"],
        "delivery_percentages": {"1号楼北楼": 0.0, "图书馆": 15.0},
        "urgency_levels": ["低", "中", "高"],
        "urgency_prices": {"低": 0.0, "中": 0.08, "高": 0.15},
    },
    "devices": [
        {"client_id": "SELF-PC", "label": "我的主电脑", "online": True, "auto_duplex": True, "sched_proto": 1},
        {"client_id": "MINI-HOST", "label": "小型 Windows 主机", "online": True, "auto_duplex": False, "sched_proto": 1},
    ],
})

check("默认情景为「直发打印主机」，且默认不勾选自动出纸（推入主机队列人工控）",
      dlg._scenario == "host" and not dlg.chk_auto.isChecked() and "推入目标主机队列" in dlg.btn_submit.text(),
      dlg.btn_submit.text())
check("价格直接显示「合计: ¥x.xx」（不带内部参考/接单预估前缀）",
      dlg.lbl_fee_total.text() == "合计: ¥3.50"
      and "内部参考" not in dlg.lbl_fee_total.text()
      and "接单预估" not in dlg.lbl_fee_total.text(),
      dlg.lbl_fee_total.text())
check("指定时间与倒计时控件留足宽度，避免截断",
      dlg.time_at.minimumWidth() >= 120
      and all(sp.minimumWidth() >= 108 and sp.maximumWidth() > 108
              for sp in (dlg.sp_days, dlg.sp_hours, dlg.sp_mins)),
      f"time={dlg.time_at.minimumWidth()}, sp={[sp.minimumWidth() for sp in (dlg.sp_days, dlg.sp_hours, dlg.sp_mins)]}")

# 复制合计 & 复制计费明细按钮
check("复制按钮初始可用，明细按钮默认收起可展开",
      dlg.btn_copy_total.isEnabled()
      and not dlg.btn_copy_detail.isVisible()
      and dlg.btn_detail_toggle.text() == "⏷")
dlg.btn_copy_total.click()
_clip1 = _qt.clipboard().text()
check("点击「复制」写入合计金额且按钮进入冷却态",
      _clip1 == "¥3.50" and not dlg.btn_copy_total.isEnabled()
      and dlg._copy_total_timer.isActive(),
      f"{_clip1!r} / enabled={dlg.btn_copy_total.isEnabled()} timer={dlg._copy_total_timer.isActive()}")
dlg._reset_copy_buttons()
dlg.btn_detail_toggle.setChecked(True)
check("展开按钮切换「⏶」并显示「复制计费明细」",
      dlg.btn_detail_toggle.text() == "⏶" and not dlg.btn_copy_detail.isHidden())
dlg.btn_copy_detail.click()
_clip2 = _qt.clipboard().text()
check("点击「复制计费明细」写入逐文件明细与确定合计",
      _clip2.count("\n") >= 6 and ".pdf" in _clip2 and ".png" in _clip2
      and "¥3.50" in _clip2,
      _clip2)
dlg._reset_copy_buttons()
dlg.btn_detail_toggle.setChecked(False)

check("智能默认目标优先选中非本机的在线小型主机 MINI-HOST",
      dlg.cmb_target.currentData() == "MINI-HOST", dlg.cmb_target.currentData())
check("1 页文件强制单面（硬规矩 1）",
      dlg.collect_files()[1]["duplex"] == "off", str(dlg.collect_files()[1]))
check("手动双面主机 + 推入主机队列（auto_print=0）允许提交双面文件",
      dlg.validate_submission() == [], str(dlg.validate_submission()))

dlg.chk_auto.setChecked(True)
check("手动双面主机 + 自动出纸（auto_print=1）则拦截双面文件",
      any("仅支持单面" in e for e in dlg.validate_submission()), str(dlg.validate_submission()))
dlg.chk_auto.setChecked(False)

# 切到标准云端订单模式
dlg._apply_scenario("standard")
check("切到「标准云端订单」显示附加服务卡，且默认勾选「接单（计入营收）」",
      not dlg.card_std_opts.isHidden() and dlg.rb_kind_receive.isChecked())
dlg.chk_delivery.setChecked(True)
dlg.cmb_delivery_loc.setCurrentIndex(1)  # 图书馆 +15%
dlg.cmb_urgency.setCurrentIndex(2)       # 高 +0.15
dlg.chk_cover.setChecked(True)           # 封面 +0.10
dlg.txt_remark.setText("放前台")
opts = dlg._build_submit_options()
check("标准云端单 payload 含 is_admin_print=0 / 派送 / 加急 / 封面 / 备注",
      opts["is_admin_print"] == 0 and opts.get("delivery_enabled") == 1
      and opts.get("delivery_location") == "图书馆" and opts.get("urgency") == "高"
      and opts.get("cover_page") == 1 and opts.get("remark") == "放前台",
      str(opts))

# 内置追踪页渲染
dlg._on_tracked_orders([
    {"order_id": 99, "order_number": "HN-0099", "is_admin_print": False,
     "target_label": "小型 Windows 主机", "schedule_mode": "now", "auto_print": 0,
     "status": "accepted", "total_price": 3.5, "remark": "放前台"},
])
check("内置追踪页更新进行中徽标并正确渲染性质与主机人工控",
      "(1)" in dlg.btn_nav_track.text() and dlg.track_table.rowCount() == 1
      and dlg.track_table.item(0, 1).text() == "接单(营收)"
      and "主机人工控" in dlg.track_table.item(0, 3).text(),
      dlg.btn_nav_track.text())

# 顺手抓一张深色主题的真实界面截图用于人工复核（仅当指定 OUT_DIR 时）
out_dir = os.environ.get("WB_SHOT_DIR", "")
if out_dir and os.path.isdir(out_dir):
    qss_path = os.path.join(LOCAL, "styles_dark.qss")
    if os.path.isfile(qss_path):
        _qt.setStyleSheet(open(qss_path, encoding="utf-8").read())
    dlg._apply_scenario("host")
    dlg._switch_page(0)
    dlg.show()
    _qt.processEvents()
    dlg.grab().save(os.path.join(out_dir, "publisher_wb_host_dark.png"))
    dlg._apply_scenario("standard")
    _qt.processEvents()
    dlg.grab().save(os.path.join(out_dir, "publisher_wb_std_dark.png"))
    dlg._switch_page(1)
    _qt.processEvents()
    dlg.grab().save(os.path.join(out_dir, "publisher_wb_track_dark.png"))

dlg.close()
PublisherDialog._load_server = _orig_load
PublisherDialog._start_tracker_poll = _orig_poll

ok = all(RESULTS)
print("\n" + "=" * 60)
print(f"云端下单工作台重设计验收：{sum(RESULTS)}/{len(RESULTS)} 条通过" + (" ✅" if ok else " ❌"))
sys.exit(0 if ok else 1)
