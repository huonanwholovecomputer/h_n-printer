# -*- coding: utf-8 -*-
"""验收 · 暂停接单时间段（仅 COM 转换）与普通用户页数分析迁服务端。

覆盖：
  A. order_schedule 纯逻辑：跨午夜、全天、多时段并集、手动暂停/临时恢复、过期清理、
     下一次状态变化。
  B. 后端：printer_modes / /api/printer/mode / claiming_devices 字段 / 拉单拦截 /
     _resolve_analysis_client 与 claiming 解耦 / 普通用户文件不再推本地分析。
  C. 客户端：cloud_client 模式同步与二次闸门、gui 定时评估/托盘/设置对话框接线、
     printer_config 持久化字段。
  D. 移动端两端：暂停徽标 + 普通单允许排队 + 无障碍立即单提示。
"""
import copy
import io
import json
import os
import re
import shutil
import sys
import tempfile
from datetime import datetime, timedelta

sys.stdout = io.TextIOWrapper(sys.stdout.buffer, encoding="utf-8", errors="replace",
                              line_buffering=True)

REPO = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
LOCAL = os.path.join(REPO, "local_print_tool")
BACKEND_SRC = os.path.join(REPO, "mobile_apps", "printer-backend")
sys.path.insert(0, LOCAL)

ok_all = True


def check(name, cond, detail=""):
    global ok_all
    if not cond:
        ok_all = False
    print(f"[{'PASS' if cond else 'FAIL'}] {name}" + (f"  -- {detail}" if detail else ""))


def section(title):
    print("\n" + "=" * 68)
    print(title)
    print("=" * 68)


def read(path):
    with open(path, encoding="utf-8") as f:
        return f.read()


# ============================================================
section("A. order_schedule 纯逻辑")
# ============================================================
import order_schedule as osch  # noqa: E402

RULE_NIGHT = {
    "id": "night", "name": "夜间不接单", "enabled": True,
    "days": [5], "start": "23:00", "end": "08:00",
}
CFG = {
    "enabled": True, "pause_policy": "queue_on_server",
    "manual_override": {"mode": "none", "until": "", "reason": ""},
    "rules": [RULE_NIGHT],
}
fri = datetime(2026, 12, 18, 23, 30)          # 周五 23:30
assert fri.isoweekday() == 5, fri.isoweekday()
sat_early = datetime(2026, 12, 19, 2, 0)      # 周六 02:00（跨午夜段）
sat_night = datetime(2026, 12, 19, 23, 30)    # 周六 23:30（周六不在 days）
st = osch.evaluate_pause_state(CFG, fri)
check("★ 跨午夜：周五 23:30 命中暂停", st.paused and st.source == "schedule"
      and st.rule_name == "夜间不接单", st.to_dict())
check("★ 跨午夜：周六 02:00 仍命中（归属开始日周五）",
      osch.evaluate_pause_state(CFG, sat_early).paused is True)
check("★ 跨午夜：周六 23:30 不命中（周六不在 days）",
      osch.evaluate_pause_state(CFG, sat_night).paused is False)
check("预计恢复时间 = 次日 08:00",
      st.until_iso == "2026-12-19 08:00:00" and st.until_text.startswith("明日 08:00"),
      (st.until_iso, st.until_text))

CFG_ALLDAY = {"rules": [{"name": "全天", "enabled": True, "days": [1],
                          "start": "08:00", "end": "08:00"}]}
mon = datetime(2026, 12, 21, 12, 0)
tue = datetime(2026, 12, 22, 12, 0)
check("start == end 视为该日全天暂停（周一 12:00 命中、周二不命中）",
      osch.evaluate_pause_state(CFG_ALLDAY, mon).paused is True
      and osch.evaluate_pause_state(CFG_ALLDAY, tue).paused is False)

CFG_UNION = {"rules": [
    {"name": "A", "enabled": True, "days": [1, 2, 3, 4, 5, 6, 7],
     "start": "22:00", "end": "01:00"},
    {"name": "B", "enabled": True, "days": [1, 2, 3, 4, 5, 6, 7],
     "start": "00:00", "end": "03:00"},
]}
u = osch.evaluate_pause_state(CFG_UNION, datetime(2026, 12, 16, 22, 30))
check("多条规则重叠取并集，恢复时间合并到最远结束（03:00）",
      u.paused and u.until_iso == "2026-12-17 03:00:00", (u.paused, u.until_iso))
check("disabled 规则不生效",
      osch.evaluate_pause_state({"rules": [dict(RULE_NIGHT, enabled=False)]}, fri).paused is False)
check("days 为空视为永不命中",
      osch.evaluate_pause_state({"rules": [dict(RULE_NIGHT, days=[])]}, fri).paused is False)

CFG_MANUAL = osch.set_manual_pause(CFG, until=datetime(2026, 12, 16, 21, 0), reason="手动暂停接单")
m1 = osch.evaluate_pause_state(CFG_MANUAL, datetime(2026, 12, 16, 20, 30))
m2 = osch.evaluate_pause_state(CFG_MANUAL, datetime(2026, 12, 16, 21, 1))
check("手动暂停（定时到期）：到期前暂停、到期后自动失效",
      m1.paused and m1.source == "manual" and m2.paused is False, (m1.to_dict(), m2.to_dict()))
CFG_MANUAL_OPEN = osch.set_manual_pause(CFG, minutes=None)
m3 = osch.evaluate_pause_state(CFG_MANUAL_OPEN, datetime(2030, 1, 1, 12, 0))
check("手动暂停至手动恢复：直到任意未来时刻仍暂停、until 为空",
      m3.paused and m3.source == "manual" and m3.until_iso == "" and m3.until_text == "手动恢复")
check("normalize_schedule_for_save 清理已过期的手动覆盖",
      osch.normalize_schedule_for_save(CFG_MANUAL, datetime(2026, 12, 16, 22, 0))
      ["manual_override"]["mode"] == "none")

r_cfg = osch.set_manual_resume(CFG, fri)
check("定时暂停时「临时恢复」→ force_resume 到本时段结束",
      r_cfg["manual_override"]["mode"] == "force_resume"
      and r_cfg["manual_override"]["until"] == "2026-12-19 08:00:00",
      r_cfg["manual_override"])
r1 = osch.evaluate_pause_state(r_cfg, datetime(2026, 12, 19, 1, 0))
check("临时恢复期间不暂停；时段结束后（下个周五）照旧暂停",
      r1.paused is False and r1.source == "force_resume"
      and osch.evaluate_pause_state(r_cfg, datetime(2026, 12, 25, 23, 30)).paused is True)

manual_cfg = osch.set_manual_pause(CFG, minutes=None, reason="手动")
cleared = osch.set_manual_resume(manual_cfg, datetime(2026, 12, 16, 12, 0))
check("手动暂停时「恢复接单」清除覆盖（回到按规则）",
      cleared["manual_override"]["mode"] == "none")

nxt, nst, changed = osch.next_transition(CFG, datetime(2026, 12, 18, 22, 0))
check("next_transition：22:00 后下一次状态变化为 23:00 进入暂停",
      nxt == datetime(2026, 12, 18, 23, 0) and changed and nst.paused,
      (nxt, nst.paused if nst else None, changed))

check("describe_state 文案含规则名与恢复时间（无 markdown 星号）",
      "夜间不接单" in osch.describe_state(CFG, fri)
      and "**" not in osch.describe_state(CFG, fri))

# ============================================================
section("B. 后端模式接口与解耦（真 Flask test_client）")
# ============================================================
TMP = tempfile.mkdtemp(prefix="hn_pause_")
DST = os.path.join(TMP, "printer-backend")
shutil.copytree(BACKEND_SRC, DST, ignore=shutil.ignore_patterns(
    "__pycache__", "config.py", "config.py.example", "orders.db", "users.db",
    "uploads", "logs", "*.db-wal", "*.db-shm"))
os.chdir(DST)
os.environ["FLASK_ENV"] = "development"
sys.path.insert(0, DST)
import app as backend  # noqa: E402

backend.init_db()
CID = "DESKTOP-PAUSE-1"
ADMIN_OID = "openid-pause-admin"
USER_OID = "openid-pause-user"
backend.PRINTER_TOKEN = "test-token"
backend.ADMIN_OPENIDS.add(ADMIN_OID)
backend.compute_role = lambda oid: ("admin" if oid == ADMIN_OID else "user")
backend.register_device(CID, "DESKTOP-PAUSE")
backend.get_claiming_devices = lambda: {CID: {"claimed_at": "", "owner_name": "测试"}}
backend.get_claiming_device_ids = lambda: [CID]

client = backend.app.test_client()
PH = {"X-Printer-Token": "test-token"}


def _post_mode(accept_orders, convert_worker=True, reason="夜间不接单", until=""):
    r = client.post("/api/printer/mode", headers=PH, json={
        "client_id": CID, "accept_orders": accept_orders,
        "convert_worker": convert_worker, "pause_source": "schedule",
        "pause_reason": reason, "pause_until": until,
    })
    return r.get_json() or {}


_m = _post_mode(False, True)
check("★ POST /api/printer/mode 设置暂停接单（仅转换）",
      _m.get("success") is True and _m.get("order_paused") is True
      and _m.get("convert_only") is True and _m.get("convert_worker") is True, str(_m))
check("暂停后 _device_accepting_orders=False",
      backend._device_accepting_orders(CID) is False)
_dev = client.get("/api/claiming_devices").get_json() or {}
_d = next((d for d in (_dev.get("devices") or []) if d.get("client_id") == CID), {})
check("★ /api/claiming_devices 下发暂停字段（老前端可忽略）",
      _d.get("order_paused") is True and _d.get("pause_source") == "schedule"
      and _d.get("pause_reason") == "夜间不接单" and _d.get("convert_only") is True,
      str({k: _d.get(k) for k in ("order_paused", "pause_source", "pause_reason",
                                  "pause_until", "convert_only", "convert_worker")}))
_ps = backend._printer_state_payload(CID)
check("printer_state 带本机暂停/转换模式镜像",
      _ps.get("order_paused") is True and _ps.get("convert_worker") is True)
check("暂停设备不会被 _pick_dest_client 选中（未指定目标的订单不派给它）",
      backend._pick_dest_client("on", [CID], {CID}) is None)
check("暂停设备拉单入口直接返回空（fetch_and_lock_task 返回 None）",
      backend.fetch_and_lock_task(CID) is None)
_body = client.get(f"/api/pull_queued_orders?client_id={CID}", headers=PH).get_json() or {}
check("★ /api/pull_queued_orders 暂停时返回 take_orders=False + order_paused",
      _body.get("take_orders") is False and _body.get("order_paused") is True
      and (_body.get("orders") or []) == [], str(_body)[:200])

# 暂停接单仍可做转换分析：在线 + convert_worker=True 即可
backend.printer_clients[CID] = {
    "sid": "sid-pause", "heartbeat": datetime.now(), "connected_at": datetime.now()}
backend.get_claiming_devices = lambda: {}
backend.get_claiming_device_ids = lambda: []
_cid, why = backend._resolve_analysis_client("", "")
check("★ 暂停/未接单且 convert_worker=True 的设备仍被选为分析设备（与 claiming 解耦）",
      _cid == CID, (_cid, why))
_m2 = _post_mode(False, False)
_cid2, why2 = backend._resolve_analysis_client("", "")
check("关闭转换服务后不再被选为分析设备",
      _cid2 == "" and _m2.get("convert_worker") is False, (_cid2, _m2, why2))

# 恢复接单
backend.get_claiming_devices = lambda: {CID: {"claimed_at": "", "owner_name": "测试"}}
backend.get_claiming_device_ids = lambda: [CID]
_m3 = _post_mode(True, True, reason="", until="")
check("★ 恢复接单后 _device_accepting_orders=True、可选为派单目标",
      _m3.get("order_paused") is False and backend._device_accepting_orders(CID) is True
      and backend._pick_dest_client("on", [CID], {CID}) == CID)

check("on_connect 从连接 query 原子写入模式（防启动竞态）",
      "_mode_q = _APP._extract_mode_fields(request.args)" in read(os.path.join(DST, "realtime.py"))
      and "&accept_orders=" in read(os.path.join(REPO, "local_print_tool", "cloud_client.py"))
      and "_APP._update_printer_mode(client_id, _mode_q)" in read(os.path.join(DST, "realtime.py")))

from werkzeug.datastructures import MultiDict  # noqa: E402
_q = backend._extract_mode_fields(MultiDict([
    ("accept_orders", "0"), ("convert_worker", "1"),
    ("pause_source", "schedule"), ("pause_reason", "夜间不接单"),
    ("pause_until", "2026-12-17 08:00:00")]))
check("★ 连接 query（ImmutableMultiDict）也能提取模式字段（不是 dict 子类）",
      _q.get("accept_orders") is False and _q.get("convert_worker") is True
      and _q.get("pause_reason") == "夜间不接单", str(_q))

# 普通用户页数分析不推本地（upload 分支 + file_page + 请求入口）
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from _source_loader import read_backend_tree_text  # noqa: E402
app_src = read_backend_tree_text()
check("★ 普通用户 Office 上传不再推送 analyze_page_count（服务端 LO 数页）",
      "if _APP._file_uploader_is_admin(file_id):" in app_src
      and "request_page_analysis(file_id, display_name, prefer_client=prefer_client)" in app_src
      and "_spawn_server_page_count(file_id)" in app_src
      and "else:" in app_src)
check("_pending_page_analysis_rows 只收管理员/本机发布端文件",
      "owner_clause" in app_src and "f.publisher_client != ''" in app_src)
check("服务端数页写回走同一组连带更新（files + MD5 + 价格重算）",
      "def _apply_server_page_count" in app_src
      and "def _server_office_page_count" in app_src
      and "def _spawn_server_page_count" in app_src)

# 宏文档拦截
import zipfile  # noqa: E402
_z = os.path.join(TMP, "macro.docx")
with zipfile.ZipFile(_z, "w") as zf:
    zf.writestr("[Content_Types].xml", "<Types/>")
    zf.writestr("word/vbaProject.bin", b"fake vba")
_n = os.path.join(TMP, "plain.docx")
with zipfile.ZipFile(_n, "w") as zf:
    zf.writestr("[Content_Types].xml", "<Types/>")
    zf.writestr("word/document.xml", "<doc/>")
check("★ 含 vbaProject.bin 的 .docx 被上传校验拦截",
      bool(backend._upload_macro_block_reason(_z, "docx"))
      and backend._upload_macro_block_reason(_n, "docx") == "")
_ole = b"\xd0\xcf\x11\xe0\xa1\xb1\x1a\xe1" + b"\x00" * 200 + "_VBA_PROJECT_CUR".encode("utf-16le")
_o = os.path.join(TMP, "macro.doc")
with open(_o, "wb") as fh:
    fh.write(_ole)
check("★ 含 _VBA_PROJECT_CUR 的 OLE .doc 被拦截",
      bool(backend._upload_macro_block_reason(_o, "doc")))
check("上传落盘后、入库前调用宏检测（失败即删临时文件 + 400）",
      "_macro_reason = _APP._upload_macro_block_reason(temp_path, ext_lower)" in app_src
      and "if _macro_reason:" in app_src
      and "os.remove(temp_path)" in app_src
      and 'return jsonify({"success": False, "message": _macro_reason}), 400' in app_src)

# ============================================================
section("C. 本地客户端 / GUI / 配置接线")
# ============================================================
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from _source_loader import read_gui_tree_text  # noqa: E402
gui_src = read_gui_tree_text()
cc_src = read(os.path.join(LOCAL, "cloud_client.py"))
cfg_src = read(os.path.join(LOCAL, "printer_config.py"))
tray_src = read(os.path.join(LOCAL, "tray_icon.py"))
dlg_path = os.path.join(LOCAL, "pause_schedule_dialog.py")

check("printer_config 持久化 cloud_convert_worker / cloud_order_schedule",
      '"cloud_convert_worker"' in cfg_src and '"cloud_order_schedule"' in cfg_src
      and "def _normalize_order_schedule" in cfg_src)
check("CloudClient 有模式状态 + 连接 query 参数 + 事件上报",
      "self.accept_orders" in cc_src and "def set_mode_state" in cc_src
      and "device_mode_state" in cc_src and "pause_deferred" in cc_src
      and "&convert_worker=" in cc_src)
check("CloudClient 本地二次闸门：暂停时 print_task 退回并忽略 start_print",
      "if not self.accept_orders:" in cc_src
      and "self.defer_task_ids([task.task_id])" in cc_src
      and "忽略预约单" in cc_src)
check("CloudClient 页数分析受 convert_worker 开关控制",
      "if not self.convert_worker:" in cc_src and "云端转换服务已关闭" in cc_src)
check("GUI 5 秒评估定时器 + 状态变化才上报 + 在途任务退回",
      "_pause_tick_timer" in gui_src and "def _tick_order_pause" in gui_src
      and "def _sync_cloud_mode" in gui_src
      and "def _defer_local_auto_prints_for_pause" in gui_src
      and "setInterval(5000)" in gui_src)
check("GUI 在云端连接前写入模式（connect query 带初始状态）",
      gui_src.find("_sync_cloud_mode(report=False") < gui_src.find("self._cloud_client.start()"))
check("GUI 云端设置页有转换开关与暂停时段入口",
      "convert_worker_switch" in gui_src and "order_schedule_btn" in gui_src
      and "_on_open_order_schedule" in gui_src)
check("GUI 托盘动作方法齐全（暂停/恢复/打开时段设置）",
      "def _pause_orders_for" in gui_src and "def _resume_orders" in gui_src
      and "def _open_pause_schedule_dialog" in gui_src)
check("托盘菜单含暂停接单子菜单与动态模式提示",
      "_pause_menu" in tray_src and "暂停接单（仅作转换）" in tray_src
      and "def sync_mode_state" in tray_src and "_cloud_mode_tooltip" in tray_src)
check("暂停时段对话框文件存在（使用 ThemedCheckBox）",
      os.path.isfile(dlg_path)
      and "ThemedCheckBox" in read(dlg_path)
      and "PauseScheduleDialog" in read(dlg_path))
check("状态栏有暂停/仅转换样式（两个主题都补了 QSS）",
      "cloudStatusPaused" in read(os.path.join(LOCAL, "styles_light.qss"))
      and "cloudStatusPaused" in read(os.path.join(LOCAL, "styles_dark.qss")))

# ============================================================
section("D. 移动端双端：暂停徽标 + 允许排队 + 立即单提示")
# ============================================================
mp_js = read(os.path.join(REPO, "mobile_apps", "h_n_print", "pages", "index", "index.js"))
mp_wxml = read(os.path.join(REPO, "mobile_apps", "h_n_print", "pages", "index", "index.wxml"))
mp_wxss = read(os.path.join(REPO, "mobile_apps", "h_n_print", "pages", "index", "index.wxss"))
apk_js = read(os.path.join(REPO, "mobile_apps", "android_app", "www", "app.js"))
apk_print = read(os.path.join(REPO, "mobile_apps", "android_app", "www", "print.js"))
apk_html = read(os.path.join(REPO, "mobile_apps", "android_app", "www", "index.html"))
apk_css = read(os.path.join(REPO, "mobile_apps", "android_app", "www", "styles.css"))

check("小程序：设备列表归一 order_paused / pause_reason / pause_until",
      "d.order_paused === true" in mp_js and "d.pause_reason" in mp_js
      and "d.pause_until" in mp_js)
check("小程序：设备条有「暂停接单」徽标 + 选中设备完整提示",
      "device-paused-badge" in mp_wxml and "selectedDevicePauseText" in mp_wxml
      and "device-paused-badge" in mp_wxss)
check("小程序：普通单允许提交并在成功弹窗提示已排队",
      "pauseQueueHint" in mp_js and "pauseQueueHint" in mp_wxml
      and "订单已提交排队" in mp_js)
check("小程序：无障碍立即单弹窗提示改为排队（不再静默立即出纸）",
      "当前暂停接单" in mp_js and "继续排队" in mp_js
      and "autoPrintEnabled && this.data.scheduleMode === 'now'" in mp_js)
check("APP：设备列表暂停徽标 + 下方完整提示",
      "order_paused" in apk_js and "device-paused-badge" in apk_js
      and "devicePauseHint" in apk_html and "device-paused-badge" in apk_css)
check("APP：普通单成功弹窗提示排队；无障碍立即单 confirm 提示改为排队",
      "successPauseHint" in apk_html and "pauseQueueHint" in apk_print
      and "当前暂停接单" in apk_print and "继续排队" in apk_print)
check("两端都能显示预计恢复时间（pause_until 格式化）",
      "预计 " in mp_js and "预计 " in apk_js)

# ============================================================
print("\n" + "=" * 68)
print("暂停接单时间段（仅转换）验收:", "全部通过 ✅" if ok_all else "存在失败 ❌")
shutil.rmtree(TMP, ignore_errors=True)
sys.exit(0 if ok_all else 1)
