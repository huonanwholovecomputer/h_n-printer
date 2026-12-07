# -*- coding: utf-8 -*-
"""验收 · 提交云端订单 P3（客户端 outbox / 上传缓存 / 校时 / 校验 / 文案）

设计文档：docs/本地打印工具_云端订单提交_设计方案_2026-12-07.md §5 / §7.2 C1–C6

C1  outbox 崩溃恢复：submitting 断点按原键续查/接管，不产生第二单；
C2  upload_cache 命中：同一文件只上传一次（第二单复用 file_id）；
C3  server_ts 偏移：按服务器时间算「现在」与倒计时文案；
C4  校验分支：无文件 / 未绑定所有者 / 定时单无目标 / 目标不支持定时 / 目标仅单面 → 本地拦住；
C5  业务错误失败可重试，且重试复用 client_request_id；
C6  GUI 文案没有 Markdown 星号，错误码都有中文文案。

用法: python other/tests/verify_publisher_client.py     （exit 0 = 全绿）
"""
import io
import os
import sys
import tempfile
import time
import traceback
from datetime import datetime, timedelta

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
    from publisher_client import PublisherClient, PublisherError, md5_file
    from publisher_dialog import ERROR_TEXT, PublisherDialog, countdown_text, error_text
    from publisher_store import (
        STATE_FAILED, STATE_SUBMITTED, PublisherStore,
    )
    from publisher_worker import SubmitWorker
except Exception:
    traceback.print_exc()
    sys.exit(1)

TMP = tempfile.mkdtemp(prefix="hn_pub_client_")
FILE1 = os.path.join(TMP, "a.pdf")
with open(FILE1, "wb") as fh:
    fh.write(b"%PDF-1.4\n% client fixture\n")


class FakeResp:
    def __init__(self, status, body):
        self.status_code = status
        self.ok = 200 <= status < 300
        self._body = body

    def json(self):
        return self._body


class FakeClient:
    client_id = "CLIENT-1"

    def __init__(self, fail_create=0, adopt=None):
        self.upload_calls = 0
        self.uploaded = []
        self.create_calls = []
        self.fail_create = fail_create
        self.adopt = adopt or []

    def upload(self, path, file_name=None, retention_hours=0, target_client_id=""):
        self.upload_calls += 1
        fid = "f%d" % self.upload_calls
        self.uploaded.append(fid)
        return {"success": True, "file_id": fid, "page_count": 2,
                "server_ts": int(time.time())}

    def create_order(self, payload):
        self.create_calls.append(payload)
        if self.fail_create > 0:
            self.fail_create -= 1
            raise PublisherError("请求超时", code="NETWORK_TIMEOUT", status=0)
        return {"success": True, "order_id": 501, "order_number": "HN-TEST-0501",
                "scheduled_ts": 0, "server_ts": int(time.time())}

    def list_orders(self, ids=None, client_request_id=""):
        return {"success": True, "orders": self.adopt}


def make_store(name):
    return PublisherStore(os.path.join(TMP, name))


def make_submission(store, key=None):
    opts = {"target_client_id": "TGT", "mode": "now", "auto_print": 1,
            "countdown_seconds": 0, "scheduled_at": ""}
    return store.create_submission(
        [{"path": FILE1, "file": "a.pdf", "page_count": 2, "copies": 1, "duplex": "on"}],
        opts, client_request_id=key)


# ==================== C2 / 基本提交流程 ====================
print("\n=== C2. upload_cache：同一文件只上传一次 ===")
store = make_store("c2.db")
sid1, key1 = make_submission(store)
cli = FakeClient()
SubmitWorker(cli, store, sid1).run()
sub1 = store.get_submission(sid1)
check("C2 首次提交成功且上传 1 次",
      sub1["state"] == STATE_SUBMITTED and cli.upload_calls == 1,
      f"{sub1['state']} uploads={cli.upload_calls}")
sid2, key2 = make_submission(store)
SubmitWorker(cli, store, sid2).run()
sub2 = store.get_submission(sid2)
check("C2 相同文件第二次提交命中缓存（上传次数仍为 1）",
      sub2["state"] == STATE_SUBMITTED and cli.upload_calls == 1,
      f"{sub2['state']} uploads={cli.upload_calls}")
check("C2 两次使用的是不同 order（幂等键不同）且都带 file_id",
      key1 != key2 and cli.create_calls[1]["files"][0]["file_id"] == "f1",
      str(cli.create_calls[1]["files"]))

# ==================== C1 崩溃恢复 / 接管 ====================
print("\n=== C1. submitting 断点：按原键回查接管，不产生第二单 ===")
store1 = make_store("c1.db")
sid, key = make_submission(store1)
# 模拟「上传已完成、正要提交时崩溃」：文件已 uploaded + 缓存已写
store1.set_file_state(sid, FILE1, "uploaded", file_id="fc-cache",
                      md5=md5_file(FILE1), size=os.path.getsize(FILE1))
store1.cache_put("CLIENT-1", md5_file(FILE1), "fc-cache", os.path.getsize(FILE1))
store1.set_state(sid, "submitting")
# 新进程打开同一个库
store2 = PublisherStore(store1.path)
pending = store2.list_unfinished()
check("C1 重启后仍能看到未完成的提交", any(p["id"] == sid for p in pending),
      [p["id"] for p in pending])
adopt = [{"order_id": 777, "order_number": "HN-ADOPT-777", "scheduled_ts": 0,
          "server_ts": int(time.time())}]
cli2 = FakeClient(fail_create=99, adopt=adopt)
SubmitWorker(cli2, store2, sid).run()
sub = store2.get_submission(sid)
check("C1 响应丢失时按 client_request_id 回查并接管原单",
      sub["state"] == STATE_SUBMITTED and sub["order_id"] == 777,
      f"{sub['state']} order={sub['order_id']}")
check("C1 接管过程只发了一次建单请求（没有换键重发）",
      len(cli2.create_calls) == 1
      and cli2.create_calls[0]["client_request_id"] == key,
      f"calls={len(cli2.create_calls)} key={cli2.create_calls[0]['client_request_id']}")

# ==================== C5 业务失败可重试 ====================
print("\n=== C5. 业务错误 → failed；重试复用同一把幂等键 ===")
store3 = make_store("c5.db")
sid3, key3 = make_submission(store3)


class BizFailClient(FakeClient):
    def create_order(self, payload):
        self.create_calls.append(payload)
        raise PublisherError("目标设备版本不支持定时打印", code="TARGET_NO_SCHEDULE",
                             status=409)


bad = BizFailClient()
SubmitWorker(bad, store3, sid3).run()
sub3 = store3.get_submission(sid3)
check("C5 业务 4xx → failed 且保留错误文案",
      sub3["state"] == STATE_FAILED and "定时" in (sub3["last_error"] or ""),
      f"{sub3['state']} {sub3['last_error']}")
good = FakeClient()
SubmitWorker(good, store3, sid3).run()
sub3b = store3.get_submission(sid3)
check("C5 同一 submission 重试成功", sub3b["state"] == STATE_SUBMITTED, sub3b["state"])
check("C5 重试没有换幂等键",
      good.create_calls[0]["client_request_id"] == key3, good.create_calls[0]["client_request_id"])
check("C5 重试用尽原来的 upload 缓存（没有再上传）", good.upload_calls == 0,
      good.upload_calls)

# ==================== C3 校时 ====================
print("\n=== C3. server_ts 偏移 / 倒计时文案 ===")
pc = PublisherClient("http://example.invalid", "tok", "cid")
now = int(time.time())
pc._handle(FakeResp(200, {"success": True, "server_ts": now + 120,
                          "server_time": "2026-12-07 21:30:00", "tz": "Asia/Shanghai"}))
check("C3 响应带 server_ts 时记下 +120s 偏差",
      118 <= pc.clock_offset <= 122, pc.clock_offset)
check("C3 now_ts() 用服务器时间", abs(pc.now_ts() - (int(time.time()) + 120)) <= 2,
      pc.now_ts())
_dt = PublisherDialog.__new__(PublisherDialog)
_dt._server_now = None
_text = countdown_text(datetime.strptime("2026-12-07 21:00:00", "%Y-%m-%d %H:%M:%S"),
                       300)
check("C3 倒计时文案按服务器时间显示「预计 … / 剩余 00:05:00」",
      "预计 2026-12-07 21:05:00 开始" in _text and "00:05:00" in _text, _text)
# 服务器时间实时走秒（不每秒打网络）：基准 + monotonic 经过时间
_live = PublisherDialog.__new__(PublisherDialog)
_live._server_base = datetime(2026, 12, 7, 18, 25, 26)
_live._server_tick_at = time.monotonic() - 5
_live._server_now = _live._server_base
_elapsed = (_live._current_server_now() - _live._server_base).total_seconds()
check("C3 服务器时间按本机单调时钟实时推进（~5s）", 4.5 <= _elapsed <= 5.6, _elapsed)
_dlg_src_now = open(os.path.join(LOCAL, "publisher_dialog.py"), encoding="utf-8").read()
check("C3 服务器时间标签有 1s 定时刷新（QTimer）",
      "_clock_timer.setInterval(1000)" in _dlg_src_now
      and "_tick_server_clock" in _dlg_src_now, "")
try:
    pc._handle(FakeResp(409, {"success": False, "code": "TARGET_NO_SCHEDULE",
                              "message": "目标设备版本不支持定时打印"}))
    _raised = None
except PublisherError as e:
    _raised = e
check("C3 业务错误映射成 PublisherError（带 code/status）",
      _raised is not None and _raised.code == "TARGET_NO_SCHEDULE" and _raised.status == 409,
      repr(_raised))
check("C3 错误码有中文文案", "定时打印" in error_text(_raised), error_text(_raised))

# ==================== C4 本地校验 ====================
print("\n=== C4. 提交前校验（不发网络请求）===")


class FakeCombo:
    def __init__(self, data="", text="", count=1):
        self._data = data
        self._text = text
        self._count = count

    def currentData(self):
        return self._data

    def currentText(self):
        return self._text

    def count(self):
        return self._count


class FakeDTEdit:
    def __init__(self, when):
        self._when = when

    def dateTime(self):
        return self

    def toPython(self):
        return self._when


def fake_dialog(files=None, mode="now", target="", device=None, owner="成员A",
                owner_checked=True, countdown=300, cloud=True):
    d = PublisherDialog.__new__(PublisherDialog)
    d.config = type("Cfg", (), {"cloud_enabled": cloud})()
    d.client = type("Cli", (), {"token": "t", "client_id": "c"})()
    d._owner_checked = owner_checked
    d._owner_name = owner
    d._mode = lambda: mode
    d._countdown_seconds = lambda: countdown
    d.collect_files = lambda: list(files if files is not None else [{"path": FILE1,
                                                                    "duplex": "on"}])
    d.cmb_target = FakeCombo(data=target, text="目标" if target else "任意",
                             count=2 if target else 1)
    d._selected_device = lambda: device
    d._server_now = None
    d.dt_at = FakeDTEdit(datetime.now() + timedelta(minutes=10))
    return d


d = fake_dialog(files=[])
check("C4 没有文件 → 拦住", any("至少选择" in e for e in d.validate_submission()),
      d.validate_submission())
d = fake_dialog(owner="", owner_checked=True)
check("C4 未绑定所有者 → 拦住", any("尚未绑定所有者" in e for e in d.validate_submission()),
      d.validate_submission())
d = fake_dialog(mode="at", target="")
check("C4 定时单没有目标 → 拦住", any("必须选择一台目标设备" in e for e in d.validate_submission()),
      d.validate_submission())
d = fake_dialog(mode="at", target="TGT",
                device={"client_id": "TGT", "sched_proto": 0, "auto_duplex": True})
check("C4 目标不支持定时 → 拦住",
      any("不支持定时打印" in e for e in d.validate_submission()), d.validate_submission())
d = fake_dialog(mode="now", target="TGT",
                device={"client_id": "TGT", "sched_proto": 1, "auto_duplex": False})
_d2 = fake_dialog(mode="now", target="TGT",
                  device={"client_id": "TGT", "sched_proto": 1, "auto_duplex": False})
_d2.collect_files = lambda: [{"path": FILE1, "duplex": "on"}]
check("C4 目标仅单面 + 双面文件 → 拦住",
      any("仅支持单面" in e for e in _d2.validate_submission()), _d2.validate_submission())
d = fake_dialog(mode="countdown", target="TGT", countdown=0,
                device={"client_id": "TGT", "sched_proto": 1, "auto_duplex": True})
check("C4 倒计时 0 秒 → 拦住", any("1 秒到 7 天" in e for e in d.validate_submission()),
      d.validate_submission())

# ==================== C6 文案 ====================
print("\n=== C6. GUI 文案（无 Markdown 星号 / 错误码有中文）===")
import ast


def markdown_stars(path):
    src = open(path, encoding="utf-8").read()
    tree = ast.parse(src)
    docs = set()
    for node in ast.walk(tree):
        if isinstance(node, (ast.Module, ast.ClassDef, ast.FunctionDef, ast.AsyncFunctionDef)):
            d = ast.get_docstring(node, clean=False)
            if d:
                docs.add(d)
    bad = []
    for node in ast.walk(tree):
        if isinstance(node, ast.Constant) and isinstance(node.value, str):
            if node.value in docs:
                continue
            if "**" in node.value and any("\u4e00" <= ch <= "\u9fff" for ch in node.value):
                bad.append(node.value[:60])
    return bad


for name in ("publisher_dialog.py", "publisher_tracker.py", "publisher_store.py",
             "publisher_worker.py", "publisher_client.py"):
    _bad = markdown_stars(os.path.join(LOCAL, name))
    check("C6 %s 字符串里没有 Markdown 星号" % name, not _bad, str(_bad))

_required = [
    ("OWNER_NOT_BOUND", "尚未绑定所有者"),
    ("TARGET_NOT_CLAIMING", "未启用接单"),
    ("TARGET_NO_SCHEDULE", "不支持定时打印"),
    ("TARGET_NO_DUPLEX", "仅支持单面"),
    ("SCHEDULE_IN_PAST", "已过"),
    ("COUNTDOWN_RANGE", "1 秒到 7 天"),
]
for code, word in _required:
    check("C6 错误码 %s → 中文文案含「%s」" % (code, word), word in ERROR_TEXT.get(code, ""),
          ERROR_TEXT.get(code))

_dlg_src = open(os.path.join(LOCAL, "publisher_dialog.py"), encoding="utf-8").read()
check("C6 新增复选框使用 ThemedCheckBox（硬规矩 8）",
      "ThemedCheckBox(" in _dlg_src and "QCheckBox(" not in _dlg_src, "")
check("C6 开始方式单选使用 ThemedRadioButton（深色主题选中点不消失）",
      "ThemedRadioButton(" in _dlg_src and "QRadioButton(" not in _dlg_src, "")
_qss_dark = open(os.path.join(LOCAL, "styles_dark.qss"), encoding="utf-8").read()
_qss_light = open(os.path.join(LOCAL, "styles_light.qss"), encoding="utf-8").read()
check("C6 两套主题都显式画单选圆环（不依赖平台原生指示器）",
      "QRadioButton::indicator" in _qss_dark and "QRadioButton::indicator" in _qss_light, "")

print("=" * 64)
print("publisher 客户端验收:", "全部通过 ✅" if ok_all else "存在失败 ❌")
sys.exit(0 if ok_all else 1)
