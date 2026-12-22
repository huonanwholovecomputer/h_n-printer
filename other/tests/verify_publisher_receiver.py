# -*- coding: utf-8 -*-
"""验收 · 提交云端订单 P4（接收端 server_ts 校时 / HTTP 预约拉取分支）

设计文档：docs/本地打印工具_云端订单提交_设计方案_2026-12-07.md §4.4.3 / §4.4.4 / §7.2 D1–D4

D1  CloudTask 解析并保留 server_ts；
D2  本机时钟 +180s / -180s 时，预约到点判定按服务器时间（sched_now）；
D3  HTTP 拉取返回预约任务时字段齐全，走预约分支（schedule_mode/scheduled_ts/server_ts），
    不会被当成「立即打印」；
D4  旧后端不带 server_ts：offset=0，行为与改动前一致；
    连接串与 HTTP 拉取都声明 sched_proto=1。

用法: python other/tests/verify_publisher_receiver.py     （exit 0 = 全绿）
"""
import io
import os
import sys
import time
import traceback

sys.stdout = io.TextIOWrapper(sys.stdout.buffer, encoding="utf-8", errors="replace",
                              line_buffering=True)
REPO = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
LOCAL = os.path.join(REPO, "local_print_tool")
sys.path.insert(0, LOCAL)
os.environ.setdefault("QT_QPA_PLATFORM", "offscreen")

ok_all = True


def check(name, cond, detail=""):
    global ok_all
    if not cond:
        ok_all = False
    print(f"[{'PASS' if cond else 'FAIL'}] {name}" + (f"  -- {detail}" if detail else ""))


try:
    from PySide6.QtWidgets import QApplication
    _app = QApplication.instance() or QApplication([])
    import cloud_client as cc
    import gui
except Exception:
    traceback.print_exc()
    sys.exit(1)

CloudTask = cc.CloudTask

# ==================== D1 ====================
print("\n=== D1. CloudTask.server_ts ===")
t = CloudTask({"task_id": 7, "order_id": 3, "file_name": "a.pdf", "server_ts": 1765089711,
               "schedule_mode": "at", "scheduled_at": "2026-12-07 21:30:00",
               "scheduled_ts": 1765114200})
check("D1 CloudTask 解析 server_ts", t.server_ts == 1765089711, t.server_ts)
check("D1 to_dict 保留 server_ts（崩溃恢复/诊断可见）",
      t.to_dict().get("server_ts") == 1765089711, t.to_dict().get("server_ts"))
t2 = CloudTask({"task_id": 8, "file_name": "b.pdf"})
check("D4 旧后端不带 server_ts → 0（不报错）", t2.server_ts == 0, t2.server_ts)

# ==================== D2 ====================
print("\n=== D2. 时钟偏差下的到点判定 ===")
local_now = 1_800_000_000
target_ts = local_now + 100          # 服务器时间 100 秒后
# clock_offset = server - local。offset=-180 ⇒ 本机快 180s：服务器现在 = 本机-180，
# 到点还差 280s（旧口径会拿本机时钟判成只剩 100s，偏快就会提前打）。
st_fast = {"target_ts": target_ts, "clock_offset": -180}
check("D2 本机快 180s：按服务器钟算还差 280s（不提前打印）",
      gui.sched_now(st_fast, local_ts=local_now) == local_now - 180
      and gui.sched_now(st_fast, local_ts=local_now) < target_ts,
      gui.sched_now(st_fast, local_ts=local_now))
# offset=+180 ⇒ 本机慢 180s：服务器现在 = 本机+180，目标其实已经过 80s（立即补打）。
st_slow = {"target_ts": target_ts, "clock_offset": 180}
check("D2 本机慢 180s：按服务器钟算已到点（立即补打，不再多等）",
      gui.sched_now(st_slow, local_ts=local_now) == local_now + 180
      and gui.sched_now(st_slow, local_ts=local_now) >= target_ts,
      gui.sched_now(st_slow, local_ts=local_now))
check("D4 无 server_ts（offset=0）→ 与本机时钟一致",
      gui.sched_now({"target_ts": 0}, local_ts=local_now) == local_now,
      gui.sched_now({"target_ts": 0}, local_ts=local_now))

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from _source_loader import read_gui_tree_text  # noqa: E402
_gui_src = read_gui_tree_text().replace("_GUI.", "")
check("D2 预约评估/超时检查都改用 _sched_now()",
      "_evaluate_scheduled_order" in _gui_src
      and "now = self._sched_now(st)" in _gui_src
      and "_sched_now = self._sched_now(st)" in _gui_src,
      "")
check("D2 时钟偏差随预约状态落盘/恢复",
      '"clock_offset": int(st.get("clock_offset") or 0)' in _gui_src
      and '"clock_offset": int(item.get("clock_offset") or 0)' in _gui_src,
      "")

# ==================== D3 ====================
print("\n=== D3. HTTP 拉取预约任务（只剩 pull 通道）===")


class FakeResp:
    ok = True
    status_code = 200

    def __init__(self, body):
        self._body = body

    def json(self):
        return self._body


_item = {
    "task_id": 42, "order_id": 9, "order_number": "HN20261207-0042",
    "file_id": "f-42", "file_name": "预约.pdf", "file": "预约.pdf",
    "copies": 2, "duplex": "on", "page_range": "",
    "download_url": "http://example.invalid/dl/42",
    "auto_print": True, "schedule_mode": "at",
    "scheduled_at": "2026-12-07 21:30:00", "scheduled_ts": 1765114200,
    "schedule_frozen": 0, "server_ts": 1765089711,
    "owner_name": "成员A", "is_admin_print": True, "source": "local",
}
_captured = []


def _fake_get(url, headers=None, params=None, timeout=None, **kw):
    return FakeResp({"success": True, "orders": [_item], "count": 1})


_orig_get = cc.http_requests.get
cc.http_requests.get = _fake_get
try:
    client = cc.CloudClient(api_url="http://example.invalid", ws_url="ws://example.invalid",
                            token="tok", client_id="CLIENT-RX")
    client.accept_task = lambda task_id: None     # 不走真实下载
    client.task_received.connect(lambda task: _captured.append(task))
    ok = client.pull_pending(quiet=True)
finally:
    cc.http_requests.get = _orig_get
check("D3 pull_pending 成功拿到任务", ok and len(_captured) == 1, f"ok={ok} n={len(_captured)}")
task = _captured[0] if _captured else None
check("D3 拉取项走预约字段（不会被当成立即打印）",
      task is not None and task.schedule_mode == "at" and task.scheduled_ts == 1765114200,
      f"{getattr(task, 'schedule_mode', None)} {getattr(task, 'scheduled_ts', None)}")
check("D3 拉取项带 server_ts / auto_print",
      task is not None and task.server_ts == 1765089711 and task.auto_print is True,
      f"{getattr(task, 'server_ts', None)} {getattr(task, 'auto_print', None)}")
check("D3 拉取项带目标订单号/文件名",
      task is not None and task.order_number == "HN20261207-0042"
      and task.file_name == "预约.pdf", f"{getattr(task, 'order_number', None)}")

# ==================== D4 声明能力 ====================
print("\n=== D4. 客户端声明 sched_proto=1 ===")
cc_src = open(os.path.join(LOCAL, "cloud_client.py"), encoding="utf-8").read()
check("D4 WebSocket 连接串带 sched_proto=1", "sched_proto=1" in cc_src)
check("D4 HTTP 拉取参数带 sched_proto=1",
      '"client_id": self.client_id, "sched_proto": 1' in cc_src)
check("D4 start_print 信号带回 server_ts",
      "start_print = Signal(int, int, list, int)" in cc_src
      and 'int(data.get("server_ts") or 0)' in cc_src)

print("=" * 64)
print("publisher 接收端验收:", "全部通过 ✅" if ok_all else "存在失败 ❌")
sys.exit(0 if ok_all else 1)
