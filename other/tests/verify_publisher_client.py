# -*- coding: utf-8 -*-
"""验收 · 提交云端订单 P3（客户端 outbox / 上传缓存 / 校时 / 校验 / 文案）

设计文档：docs/本地打印工具_云端订单提交_设计方案_2026-12-07.md §5 / §7.2 C1–C6

C1  outbox 崩溃恢复：submitting 断点按原键续查/接管，不产生第二单；
C2  upload_cache 命中：同一文件只上传一次（第二单复用 file_id）；
C3  server_ts 偏移：按服务器时间算「现在」与倒计时文案；
C4  校验分支：无文件 / 未绑定所有者 / 定时单无目标 / 目标不支持定时 / 目标仅单面 → 本地拦住；
C5  业务错误失败可重试，且重试复用 client_request_id；
C6  GUI 文案没有 Markdown 星号，错误码都有中文文案；
C7  文件表拖放添加：拖入即加（与非本地 URL/纯文本无关的东西不收）、同一文件不重复、
    跳过文件夹、一次最多 MAX_FILES 个；拖放与「＋ 添加文件…」走同一入口；
C8  「指定时间」只给今天/明天/后天 + 时:分（不用日历控件），按服务器日期算星期，
    今天只能选 1 分钟以后；标签写出绝对的服务器时间。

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


def fake_dialog(files=None, mode="now", target="", device=None, owner="成员A",
                owner_checked=True, countdown=300, cloud=True,
                when=None):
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
    # 「指定时间」换算成绝对时间的方法（真实实现见 _at_datetime，C8 单独验算）
    d._at_datetime = lambda: (when if when is not None
                              else datetime.now() + timedelta(minutes=10))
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

# C6b（2026-12-28 用户截图）：选中的蓝点要画在指示器正中心 —— QRect.center() 对偶数
# 边长向下取整（18×18 ⇒ (8,8) 而不是 (9,9)），旧写法画出的点偏左上约 1px。
# 用户随后反馈蓝点偏小：直径由 46%（8px）提到 58%（10px），这里一并钉住尺寸。
from theme_widgets import ThemedRadioButton  # noqa: E402


class _RadioThemeStub:
    def __init__(self, theme):
        self.effective_theme = theme


def _radio_dot_geom(theme, qss_name):
    _app.setStyleSheet(open(os.path.join(LOCAL, qss_name), encoding="utf-8").read())
    rb = ThemedRadioButton("", theme_manager=_RadioThemeStub(theme))
    rb.setFixedSize(18, 18)
    rb.setChecked(True)
    rb.move(400, 400)        # 离光标远一点，避免悬停描边混进取色
    rb.show()
    _app.processEvents()
    img = rb.grab().toImage()
    rb.hide()
    pts = []
    for y in range(img.height()):
        for x in range(img.width()):
            c = img.pixelColor(x, y)
            if c.blue() > 180 and c.blue() - c.red() > 100 and c.green() < 230 and c.red() < 140:
                pts.append((x, y))
    if not pts:
        return None
    xs = [p[0] for p in pts]
    ys = [p[1] for p in pts]
    return {
        "cx": (min(xs) + max(xs) + 1) / 2.0,
        "cy": (min(ys) + max(ys) + 1) / 2.0,
        "w": max(xs) - min(xs) + 1,
        "h": max(ys) - min(ys) + 1,
    }


_prev_qss = _app.styleSheet()
try:
    for _theme, _qss in (("dark", "styles_dark.qss"), ("light", "styles_light.qss")):
        _dot = _radio_dot_geom(_theme, _qss)
        check("C6 单选选中圆点位于圆环正中（%s 主题，18×18 指示器中心 9,9）" % _theme,
              _dot is not None and abs(_dot["cx"] - 9.0) <= 0.5 and abs(_dot["cy"] - 9.0) <= 0.5,
              str(_dot))
        check("C6 单选选中圆点已放大（%s 主题，直径占 18px 指示器的 58%% ⇒ 10px）" % _theme,
              _dot is not None and _dot["w"] >= 10 and _dot["h"] >= 10
              and _dot["w"] <= 12 and _dot["h"] <= 12,
              str(_dot))
finally:
    _app.setStyleSheet(_prev_qss)

# ==================== C7 拖放添加文件 ====================
print("\n=== C7. 文件表拖放添加 ===")
from PySide6.QtCore import QMimeData, QPoint, QPointF, Qt, QUrl    # noqa: E402
from PySide6.QtGui import QDragEnterEvent, QDropEvent         # noqa: E402
from PySide6.QtWidgets import QLabel                          # noqa: E402
from publisher_dialog import (                                # noqa: E402
    MAX_FILES, FileDropTable, local_paths_from_mime, path_key,
)

DROP_DIR = os.path.join(TMP, "drop_dir")
os.makedirs(DROP_DIR, exist_ok=True)
FILE2 = os.path.join(TMP, "b.pdf")
with open(FILE2, "wb") as _fh:
    _fh.write(b"%PDF-1.4\n% drop fixture\n")
EXTRA_FILES = []
for _i in range(MAX_FILES + 5):
    _p = os.path.join(TMP, "many_%02d.pdf" % _i)
    with open(_p, "wb") as _fh:
        _fh.write(b"%PDF-1.4\n% many\n")
    EXTRA_FILES.append(_p)


_KEEP_MIME = []    # Qt 的事件只持有 QMimeData 的裸指针，Python 侧必须留住它，否则会崩


def urls_mime(paths, also_text=""):
    mime = QMimeData()
    mime.setUrls([QUrl.fromLocalFile(p) for p in paths])
    if also_text:
        mime.setText(also_text)
    _KEEP_MIME.append(mime)
    return mime


def make_drop_dialog():
    """真表 + 真 label，只把弹窗换成记录（否则 offscreen 下 QMessageBox 会一直等）。"""
    dlg = PublisherDialog.__new__(PublisherDialog)
    dlg.table = FileDropTable(0, 4)
    dlg.lbl_count = QLabel()
    dlg.notes = []
    dlg._report_add_note = lambda notes: dlg.notes.append(list(notes))
    dlg.table.filesDropped.connect(dlg._add_paths)
    dlg.table.dragActive.connect(dlg._on_drag_active)
    dlg._refresh_file_count()
    return dlg


def table_drop(table, paths):
    ev = QDropEvent(QPointF(8, 8), Qt.CopyAction, urls_mime(paths),
                    Qt.LeftButton, Qt.NoModifier)
    table.dropEvent(ev)
    return ev


check("C7 空表提示可拖放（否则没人会想到这张表能接拖放）",
      "拖到这里" in make_drop_dialog().lbl_count.text())

_dd = make_drop_dialog()
_enter = QDragEnterEvent(QPointF(8.0, 8.0), Qt.CopyAction, urls_mime([FILE1]),
                         Qt.LeftButton, Qt.NoModifier)
_dd.table.dragEnterEvent(_enter)
check("C7 拖入本地文件时表格接受拖放（画虚线框）", _enter.isAccepted(), _enter.isAccepted())
_enter_text = QDragEnterEvent(QPointF(8.0, 8.0), Qt.CopyAction, urls_mime([], also_text="纯文字"),
                              Qt.LeftButton, Qt.NoModifier)
_dd.table.dragEnterEvent(_enter_text)
check("C7 纯文本（非文件）不被当成可添加内容", not _enter_text.isAccepted())

_dd = make_drop_dialog()
table_drop(_dd.table, [FILE1, FILE2, DROP_DIR, FILE1])
_rows = [_dd.table.item(r, 0).data(Qt.UserRole) for r in range(_dd.table.rowCount())]
check("C7 拖入 2 个文件 + 1 个文件夹 + 1 个重复 → 只加 2 行",
      _dd.table.rowCount() == 2, _dd.table.rowCount())
check("C7 加进来的行保留完整路径（提交要用）",
      [os.path.basename((r or {}).get("path", "")) for r in _rows] == ["a.pdf", "b.pdf"],
      _rows)
_notes = " ".join(_dd.notes[0]) if _dd.notes else ""
check("C7 文件夹与重复都被说明（不静默丢）",
      "文件夹" in _notes and "已在列表里" in _notes, _notes)
check("C7 计数同步更新", "2 个文件" in _dd.lbl_count.text(), _dd.lbl_count.text())

table_drop(_dd.table, [FILE2])
_last_note = " ".join(_dd.notes[-1]) if _dd.notes else ""
check("C7 再拖同一个文件不重复加行（只提示已在列表里）",
      _dd.table.rowCount() == 2 and "已在列表里" in _last_note,
      "%d / %s" % (_dd.table.rowCount(), _last_note))

_win = make_drop_dialog()
_win_ev = QDropEvent(QPointF(8, 8), Qt.CopyAction, urls_mime([FILE1]),
                     Qt.LeftButton, Qt.NoModifier)
_win.dropEvent(_win_ev)
check("C7 拖到文件表之外的对话框区域也能加（整窗接拖放）",
      _win_ev.isAccepted() and _win.table.rowCount() == 1, _win.table.rowCount())

# 真实投递路径：系统拖放是发给 viewport 的（不是直接调表格的方法），
# 表格若没接住就白搭 —— 这条钉住 viewport → 表格 的转发确实生效。
_disp = make_drop_dialog()
_disp.table.show()
_disp_enter = QDragEnterEvent(QPointF(10.0, 10.0), Qt.CopyAction, urls_mime([FILE1]),
                              Qt.LeftButton, Qt.NoModifier)
_app.sendEvent(_disp.table.viewport(), _disp_enter)
check("C7 真实投递路径（拖到表格 viewport 上）被接受", _disp_enter.isAccepted(),
      _disp_enter.isAccepted())
_disp_drop = QDropEvent(QPointF(20.0, 10.0), Qt.CopyAction, urls_mime([FILE1]),
                        Qt.LeftButton, Qt.NoModifier)
_app.sendEvent(_disp.table.viewport(), _disp_drop)
check("C7 真实投递路径的松手会真的加行",
      _disp_drop.isAccepted() and _disp.table.rowCount() == 1,
      "%s / %d" % (_disp_drop.isAccepted(), _disp.table.rowCount()))

_cap = make_drop_dialog()
table_drop(_cap.table, EXTRA_FILES)
_cap_notes = " ".join(_cap.notes[0]) if _cap.notes else ""
check("C7 超过 %d 个只加前 %d 个并说明" % (MAX_FILES, MAX_FILES),
      _cap.table.rowCount() == MAX_FILES and "最多" in _cap_notes,
      "%d / %s" % (_cap.table.rowCount(), _cap_notes))

check("C7 local_paths_from_mime 对空 MIME 安全", local_paths_from_mime(None) == [])
check("C7 path_key 归一化大小写与相对路径",
      path_key(FILE1) == path_key(os.path.join(TMP, ".", "A.PDF")), path_key(FILE1))
_add_fn = next(n for n in ast.walk(ast.parse(_dlg_src))
               if isinstance(n, ast.FunctionDef) and n.name == "_on_add_clicked")
_add_calls = {n.func.attr for n in ast.walk(_add_fn)
              if isinstance(n, ast.Call) and isinstance(n.func, ast.Attribute)}
check("C7 选择文件也走同一入口（_on_add_clicked 不另写一套追加逻辑）",
      "_add_paths" in _add_calls and "_append_file_row" not in _add_calls, _add_calls)

# ==================== C8 指定时间：今天 / 明天 / 后天 ====================
print("\n=== C8. 指定时间只给今天/明天/后天（不用日历控件）===")
from PySide6.QtWidgets import QComboBox, QTimeEdit                  # noqa: E402
from PySide6.QtCore import QTime                                    # noqa: E402
from publisher_dialog import at_datetime, day_option_labels         # noqa: E402

BASE = datetime(2026, 12, 7, 19, 5, 30)      # 2026-12-07 是周一
check("C8 今天 + 时:分 → 当天（秒归零）",
      at_datetime(BASE, 0, 21, 30) == datetime(2026, 12, 7, 21, 30, 0),
      at_datetime(BASE, 0, 21, 30))
check("C8 明天 / 后天 → 顺延 1 / 2 天",
      at_datetime(BASE, 1, 9, 0) == datetime(2026, 12, 8, 9, 0, 0)
      and at_datetime(BASE, 2, 9, 0) == datetime(2026, 12, 9, 9, 0, 0),
      at_datetime(BASE, 2, 9, 0))
check("C8 越界输入被钳住（不会造出第 4 天或 25 点）",
      at_datetime(BASE, 9, 99, 99) == datetime(2026, 12, 9, 23, 59, 0)
      and at_datetime(BASE, -3, -1, -1) == datetime(2026, 12, 7, 0, 0, 0),
      at_datetime(BASE, 9, 99, 99))
check("C8 三个选项带星期，按服务器日期算",
      day_option_labels(BASE) == ["今天（周一）", "明天（周二）", "后天（周三）"],
      day_option_labels(BASE))
check("C8 跨天（23:50）后仍是今天/明天/后天，星期跟着换",
      day_option_labels(datetime(2026, 12, 7, 23, 50)) == ["今天（周一）", "明天（周二）",
                                                           "后天（周三）"]
      and day_option_labels(datetime(2026, 12, 8, 0, 5)) == ["今天（周二）", "明天（周三）",
                                                             "后天（周四）"],
      day_option_labels(datetime(2026, 12, 8, 0, 5)))

# 真控件：日期下拉 + 时分框，按服务器时间换算
_w = PublisherDialog.__new__(PublisherDialog)
_w.cmb_day = QComboBox()
_w.time_at = QTimeEdit()
_w.lbl_at = QLabel()
_w.rb_at = type("R", (), {"isChecked": lambda self=None: True})()
_w._mode = lambda: "at"
_w._refresh_hints = lambda: None
_w._server_base = BASE
_w._server_tick_at = time.monotonic()
_w._server_now = BASE
_w._day_base_date = None
_w.cmb_day.currentIndexChanged.connect(_w._on_day_changed)
_w.time_at.timeChanged.connect(_w._on_at_time_changed)
_w._refresh_day_options(force=True)
check("C8 日期下拉只有 3 项且默认今天",
      _w.cmb_day.count() == 3 and _w.cmb_day.currentText() == "今天（周一）",
      [_w.cmb_day.itemText(i) for i in range(_w.cmb_day.count())])

_w._reset_at_defaults()
check("C8 默认值是 10 分钟后（今天 19:15）",
      _w.time_at.time().toString("HH:mm") == "19:15"
      and _w._at_datetime() == datetime(2026, 12, 7, 19, 15),
      "%s / %s" % (_w.time_at.time().toString("HH:mm"), _w._at_datetime()))

_w.cmb_day.setCurrentIndex(1)          # 明天
check("C8 选明天 → 绝对时间顺延一天",
      _w._at_datetime() == datetime(2026, 12, 8, 19, 15), _w._at_datetime())
check("C8 文案写出绝对的服务器时间（不再让人猜日期）",
      "2026-12-08 19:15" in _w.lbl_at.text(), _w.lbl_at.text())

_w.cmb_day.setCurrentIndex(0)          # 回到今天
_w.time_at.setTime(QTime(9, 0))        # 已过的时刻
_w._bump_at_time_into_future()
check("C8 今天选了已过的时刻 → 自动挪到 5 分钟后（别让人先撞红字）",
      _w._at_datetime() > BASE + timedelta(seconds=60),
      "%s / %s" % (_w.time_at.time().toString("HH:mm"), _w._at_datetime()))

_w.cmb_day.setCurrentIndex(1)
_w.time_at.setTime(QTime(9, 0))
_w._bump_at_time_into_future()
check("C8 明天选 09:00 不动（只对「今天」做过期纠正）",
      _w._at_datetime() == datetime(2026, 12, 8, 9, 0), _w._at_datetime())

_d = fake_dialog(mode="at", target="TGT",
                 device={"client_id": "TGT", "sched_proto": 1, "auto_duplex": True},
                 when=datetime.now() - timedelta(minutes=5))
check("C8 已过的时间 → 本地拦住",
      any("已过或太近" in e for e in _d.validate_submission()), _d.validate_submission())
_d = fake_dialog(mode="at", target="TGT",
                 device={"client_id": "TGT", "sched_proto": 1, "auto_duplex": True},
                 when=datetime.now() + timedelta(minutes=5))
check("C8 5 分钟后 → 放行",
      not any("已过或太近" in e for e in _d.validate_submission()), _d.validate_submission())

check("C8 对话框里不再有日历控件（QDateTimeEdit / setCalendarPopup）",
      "QDateTimeEdit" not in _dlg_src and "setCalendarPopup" not in _dlg_src
      and "QTimeEdit(" in _dlg_src, "")
check("C8 校验与提交都只认 _at_datetime 一个口径",
      _dlg_src.count("self._at_datetime()") >= 2 and "dt_at" not in _dlg_src,
      _dlg_src.count("self._at_datetime()"))

print("=" * 64)
print("publisher 客户端验收:", "全部通过 ✅" if ok_all else "存在失败 ❌")
sys.exit(0 if ok_all else 1)
