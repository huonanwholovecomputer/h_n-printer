# -*- coding: utf-8 -*-
"""双面能力「云端记录 ⇄ 本地配置」闭环验收（2026-12-08 现场）

背景（真实日志 HN20261208-0004，现场那台同时挂 M232 + LaserJet 1020 的设备）：
同一台电脑装着两台打印机 —— `HP LaserJet MFP M232-M237`（真自动双面）和
`HP LaserJet 1020`（无自动双面器，只有驱动自己的「手动双面」向导）。凌晨 00:13
打到 1020 上时本机档案没这台队列的章，工具信了驱动（`DC_DUPLEX=1` 且接受 `Duplex=2`
= 虚报），按自动双面提交 ⇒ 走的是驱动自带的向导，而不是本工具的两趟控制器。

修法的两根柱子（本脚本钉住）：

  ① **能力按打印队列记**：后端 `printer.queues[队列名]`（不是一台电脑一个布尔值），
     单打印机设备的顶层旧字段与旧接口行为完全不变（老客户端/老前端零回归）；
  ② **人工章能回流**：本地盖章 → 上报云端（source=manual）→ `printer_state.capabilities`
     下发 → 本机/重装后的 `printer_profiles.json` 自动采纳（`capability_sync.plan_updates`）。
     只回流**人工结论**；驱动探测的 true 绝不写回本地（那正是这次事故的根因）。

用法: python other/tests/verify_capability_sync.py   （exit 0 = 全部通过）
"""
import io
import os
import shutil
import sys
import tempfile
import traceback

sys.stdout = io.TextIOWrapper(sys.stdout.buffer, encoding="utf-8", errors="replace")

REPO = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
SRC = os.path.join(REPO, "mobile_apps", "printer-backend")
LOCAL_TOOL = os.path.join(REPO, "local_print_tool")

ok_all = True


def check(name, cond, detail=""):
    global ok_all
    if not cond:
        ok_all = False
    print(f"[{'PASS' if cond else 'FAIL'}] {name}" + (f"  -- {detail}" if detail else ""))


# ============================================================
# 一、本地纯逻辑：capability_sync（不需要 Qt / 不需要 Windows 打印栈）
# ============================================================
sys.path.insert(0, LOCAL_TOOL)
import capability_sync as cs  # noqa: E402


class P:
    """PrinterProfile 的轻量桩（planner 只用 getattr 读这几个字段）。"""

    def __init__(self, auto_duplex=None, capability_source="", manual_duplex=False,
                 verified_at="", verified_by="", note=""):
        self.auto_duplex = auto_duplex
        self.capability_source = capability_source
        self.manual_duplex = manual_duplex
        self.verified_at = verified_at
        self.verified_by = verified_by
        self.note = note


print("=== ① 本地 → 云端：build_report 只带能说清楚的队列 ===")
profiles = {
    "HP LaserJet 1020": P(False, "manual", True, "2026-12-08 00:20:00", "甲成员"),
    "HP LaserJet MFP M232-M237": P(True, "probe", False),
    "Microsoft Print to PDF": P(None, ""),
}
rep = {x["queue"]: x for x in cs.build_report(
    profiles, current_queue="HP LaserJet MFP M232-M237",
    identity=lambda q: ("drv-" + q[-3:], "USB001"))}
check("人工章 → source=manual（云端据此覆盖探测结论）",
      rep["HP LaserJet 1020"]["source"] == "manual"
      and rep["HP LaserJet 1020"]["auto_duplex"] is False, f"{rep['HP LaserJet 1020']}")
check("探测结论 → source=probe（不污染云端人工层）",
      rep["HP LaserJet MFP M232-M237"]["source"] == "probe")
check("未确认的队列不上报（省得把 None 当成一条结论）",
      "Microsoft Print to PDF" not in rep, f"{list(rep)}")
check("上报带驱动/端口描述（授权页与排查用）",
      rep["HP LaserJet 1020"].get("driver", "").startswith("drv-")
      and rep["HP LaserJet 1020"].get("port") == "USB001")
check("人工确认者/时间一并上报（云端「谁·何时」显示）",
      rep["HP LaserJet 1020"]["by"] == "甲成员"
      and rep["HP LaserJet 1020"]["at"].startswith("2026-12-08"))
rep2 = {x["queue"]: x for x in cs.build_report({}, current_queue="HP LaserJet 1020",
                                               identity=lambda q: ("", ""))}
check("★ 当前在役队列即使没档案也上报，但 auto_duplex=None（未确认 ≠ 确认不支持）",
      rep2["HP LaserJet 1020"]["auto_duplex"] is None
      and rep2["HP LaserJet 1020"]["source"] == "probe", f"{rep2}")

big = {f"Q{i}": P(False, "manual") for i in range(40)}
check("一次最多 32 条（与后端同口径上限）", len(cs.build_report(big)) == 32)
# 回填来的章（verified_by="云端：张三"）再上报时不许把前缀滚成"云端：云端：云端：…"
rep3 = {x["queue"]: x for x in cs.build_report(
    {"LJ": P(False, "manual", True, "2026-12-08 00:20:00", "云端：云端：甲成员")})}
check("★ 回填来源再上报 → 剥回原始确认者（不会一层层套「云端：」）",
      rep3["LJ"]["by"] == "甲成员", f"{rep3['LJ']['by']}")


print("\n=== ② 云端 → 本地：plan_updates 的采纳规则 ===")
caps = {
    "HP LaserJet 1020": {"auto_duplex": False, "source": "manual",
                         "verified_by": "甲成员", "verified_at": "2026-12-08 00:20:00"},
    "HP LaserJet MFP M232-M237": {"auto_duplex": True, "source": "probe",
                                  "verified_by": "", "verified_at": ""},
}
ups = {u["queue"]: u["values"] for u in cs.plan_updates(caps, {})}
check("云端人工「不支持」→ 本地写 auto_duplex=False + manual_duplex=True（改走两趟控制器）",
      ups["HP LaserJet 1020"]["auto_duplex"] is False
      and ups["HP LaserJet 1020"]["manual_duplex"] is True)
check("★ 云端探测结论（source=probe）一律不回流本地（驱动虚报必须挡在门外）",
      "HP LaserJet MFP M232-M237" not in ups, f"{list(ups)}")
check("回填标成 manual 并写明来源（出问题一眼看出不是本机盖的章）",
      ups["HP LaserJet 1020"]["capability_source"] == "manual"
      and str(ups["HP LaserJet 1020"]["verified_by"]).startswith("云端"),
      f"{ups['HP LaserJet 1020']['verified_by']}")
check("只改能力四件套（页序参数/速度样本不在 values 里）",
      set(ups["HP LaserJet 1020"]) == {"auto_duplex", "capability_source",
                                       "manual_duplex", "verified_at",
                                       "verified_by", "note"},
      f"{sorted(ups['HP LaserJet 1020'])}")

# 本地更新的章不被云端旧章翻案
newer_local = {"HP LaserJet 1020": P(True, "manual", False, "2026-12-08 09:00:00", "本机")}
old_cloud = {"HP LaserJet 1020": {"auto_duplex": False, "source": "manual",
                                  "verified_by": "别人", "verified_at": "2026-12-07 10:00:00"}}
check("★ 本机更新的章（09:00）不被云端旧章（昨天）覆盖",
      cs.plan_updates(old_cloud, newer_local) == [], f"{cs.plan_updates(old_cloud, newer_local)}")
older_local = {"HP LaserJet 1020": P(True, "manual", False, "2026-12-06 09:00:00", "本机")}
check("云端更新的章会覆盖本机旧章（换机器后不必重盖）",
      bool(cs.plan_updates(old_cloud, older_local)))
same = {"HP LaserJet 1020": P(False, "manual", True, "2026-12-08 00:20:00", "甲成员")}
check("结论已一致 → 不重复写盘（保留本机确认者/时间）",
      cs.plan_updates(caps, same) == [])
check("坏数据不炸：capabilities=None / 非 dict / auto_duplex 非布尔 → 空表",
      cs.plan_updates(None, {}) == [] and cs.plan_updates([], {}) == []
      and cs.plan_updates({"Q": {"auto_duplex": "false", "source": "manual"}}, {}) == [])
check("签名对同内容稳定、对结论变化敏感",
      cs.caps_signature(caps) == cs.caps_signature(dict(caps))
      and cs.caps_signature(caps) != cs.caps_signature(
          {"HP LaserJet 1020": {"auto_duplex": True, "source": "manual"}}))

# ============================================================
# 三、后端：能力按队列记 / 批量上报 / 下发
# ============================================================
print("\n=== ③ 后端 devices.json：能力按打印队列记（同一台电脑多台打印机）===")
tmp = tempfile.mkdtemp(prefix="hn_cap_sync_")
dst = os.path.join(tmp, "printer-backend")
shutil.copytree(SRC, dst, ignore=shutil.ignore_patterns(
    "__pycache__", "orders.db", "users.db", "uploads", "logs", "venv"))
sys.path.insert(0, dst)
os.chdir(dst)
try:
    import app as backend
except Exception:
    traceback.print_exc()
    sys.exit("无法导入 app.py")
backend.init_db()
backend.PRINTER_TOKEN = "test-token"
CID = "DESKTOP-MBR2-c3d4"               # 现场那台（M232 + 1020）
M232 = "HP LaserJet MFP M232-M237"
LJ1020 = "HP LaserJet 1020"
backend.register_device(CID, "DESKTOP-MBR2")
backend.get_active_clients = lambda: [CID]
backend.get_claiming_devices = lambda: {CID: {"claimed_at": "", "owner_name": "甲成员"}}


class FakeSocketIO:
    def __init__(self):
        self.sent = []

    def emit(self, event, payload=None, to=None):
        self.sent.append({"event": event, "payload": payload, "to": to})


backend.socketio = FakeSocketIO()
client = backend.app.test_client()


def post_cap(body):
    return client.post("/api/printer/capability?token=test-token", json=body)


r = post_cap({"client_id": CID, "source": "probe", "auto_duplex": True,
              "printer_name": M232, "printer_driver": M232, "printer_port": "USB002"})
check("探测上报 M232（真自动双面）→ 200", r.status_code == 200, f"status={r.status_code}")
r = post_cap({"client_id": CID, "source": "probe", "auto_duplex": True,
              "printer_name": LJ1020, "printer_driver": LJ1020, "printer_port": "USB001"})
check("探测上报 1020（驱动虚报 true）→ 200", r.status_code == 200)
r = post_cap({"client_id": CID, "source": "manual", "auto_duplex": False,
              "printer_name": LJ1020, "by": "甲成员"})
caps = backend.get_device_capabilities(CID)
check("★ 1020 人工盖章后：它=false/manual，M232 仍是 true/probe（互不覆盖）",
      caps[LJ1020]["auto_duplex"] is False and caps[LJ1020]["source"] == "manual"
      and caps[M232]["auto_duplex"] is True and caps[M232]["source"] == "probe",
      f"{ {k: (v['auto_duplex'], v['source']) for k, v in caps.items()} }")
check("两台队列各自的驱动/端口描述都在（排查时能对上 Windows 队列）",
      caps[LJ1020]["printer_port"] == "USB001" and caps[M232]["printer_port"] == "USB002")
check("顶层旧字段仍指向**当前在役队列**（草稿里最后一个上报的 1020）且为人工结论",
      backend.get_device_capability(CID)["auto_duplex"] is False)

# 反过来：给 M232 盖章 true，不能把 1020 的 false 顶掉（旧实现会，因为只有一个布尔值）
r = post_cap({"client_id": CID, "source": "manual", "auto_duplex": True,
              "printer_name": M232, "by": "乙成员"})
caps2 = backend.get_device_capabilities(CID)
check("★ 给 M232 盖 true 不改变 1020 的 false（整机一个布尔值的老坑）",
      caps2[LJ1020]["auto_duplex"] is False and caps2[M232]["auto_duplex"] is True,
      f"{ {k: v['auto_duplex'] for k, v in caps2.items()} }")

# 批量上报：本地工具连上时一次报全部在役队列
r = post_cap({"client_id": CID, "capabilities": [
    {"queue": LJ1020, "auto_duplex": False, "source": "manual", "by": "甲成员",
     "at": "2026-12-08 00:20:00", "driver": LJ1020, "port": "USB001"},
    {"queue": M232, "auto_duplex": True, "source": "probe", "driver": M232, "port": "USB002"},
]})
data = r.get_json() or {}
check("批量上报 capabilities[] → 200 且回读两台队列",
      r.status_code == 200 and set((data.get("capabilities") or {}).keys()) == {LJ1020, M232},
      f"status={r.status_code} keys={list((data.get('capabilities') or {}))}")
check("批量里 probe 条目不会翻转 manual（1020 仍 false/manual）",
      (data.get("capabilities") or {}).get(LJ1020, {}).get("auto_duplex") is False)
r = post_cap({"client_id": CID, "capabilities": []})
check("空批量 → 400（不静默成功）", r.status_code == 400, f"status={r.status_code}")

# 下发链路：printer_state / 设备列表都要带 capabilities（本地工具据此回填）
state = backend._printer_state_payload(CID)
check("★ printer_state 下发 capabilities（云端记录 → 本地配置的唯一回流口）",
      isinstance(state.get("capabilities"), dict)
      and state["capabilities"].get(LJ1020, {}).get("auto_duplex") is False,
      f"{list(state.get('capabilities') or {})}")
check("printer_state 旧字段未被破坏（auto_duplex 顶层仍是三态）",
      state.get("auto_duplex") is False and "capability_source" in state)
lst = (client.get("/api/printer/devices?token=test-token").get_json() or {}).get("devices") or []
dev = next((d for d in lst if d.get("client_id") == CID), {})
check("/api/printer/devices 每台设备也带 capabilities（授权页可看每台打印机）",
      isinstance(dev.get("capabilities"), dict) and LJ1020 in dev["capabilities"],
      f"{list(dev.get('capabilities') or {})}")

# 老设备（只有顶层旧字段、没有队列名）解析成空表，不炸
backend.register_device("DESKTOP-OLD-zzz", "DESKTOP-OLD")
backend.set_device_manual_capability("DESKTOP-OLD-zzz", False, by="老丙")
check("老设备（只有顶层结论、没有队列名）→ capabilities 为空表、顶层结论照旧",
      backend.get_device_capabilities("DESKTOP-OLD-zzz") == {}
      and backend.get_device_capability("DESKTOP-OLD-zzz")["auto_duplex"] is False)

# ============================================================
# 四、静态接线（防止以后把回路摘掉）
# ============================================================
print("\n=== ④ 静态接线核对 ===")
cc_src = open(os.path.join(LOCAL_TOOL, "cloud_client.py"), encoding="utf-8").read()
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from _source_loader import read_gui_tree_text  # noqa: E402
gui_src = read_gui_tree_text().replace("_GUI.", "")
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from _source_loader import read_backend_tree_text  # noqa: E402
app_src = read_backend_tree_text()
check("cloud_client 有 report_printer_capabilities()（POST /api/printer/capability）",
      "def report_printer_capabilities(" in cc_src
      and "/api/printer/capability" in cc_src)
check("本地工具连上云端就上报在役队列能力",
      "_report_printer_capabilities_to_cloud()" in gui_src
      and "self._report_printer_capabilities_to_cloud()" in gui_src)
check("printer_state 到达时回填本地档案（_apply_cloud_capabilities）",
      "def _apply_cloud_capabilities(" in gui_src
      and "self._apply_cloud_capabilities(state)" in gui_src)
check("人工盖章后顺手上报云端（push=True 默认，回填时 push=False 防回声）",
      "push: bool = True" in gui_src and "if push:" in gui_src)
check("后端 _device_capability_fields 带 capabilities 键",
      '"capabilities": _APP.get_device_capabilities(client_id)' in app_src)
check("后端按队列解析（_resolve_queue_capability + printer.queues）",
      "def _resolve_queue_capability(" in app_src and "printer.queues" in app_src)

print("\n" + "=" * 58)
print("双面能力 云端⇄本地 闭环验收: " + ("全部通过 ✅" if ok_all else "有失败 ❌"))
sys.exit(0 if ok_all else 1)
