# -*- coding: utf-8 -*-
"""验收 · 外部打印账本跨实例共享锁（2026-12-28 审查 Y9）

监视线程与 stats_server 的每次请求各建 ExternalPrintStore 实例；旧实现锁是实例私有的，
A 的旧缓存会把 B 刚追加的记录整份覆盖。这里验证：
  1. 同路径不同实例共享同一把锁；
  2. A 先 load 缓存、B append 后，A add 不会覆盖 B 的记录；
  3. stats_server 的 HTTP 订正与监视 append 交错时：新记录不丢、人工订正不丢。
纯本地临时账本，不连网/不碰 %APPDATA%。
"""
import io
import os
import sys
import tempfile

sys.stdout = io.TextIOWrapper(sys.stdout.buffer, encoding="utf-8", errors="replace",
                              line_buffering=True)

REPO = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
LOCAL = os.path.join(REPO, "local_print_tool")
SANDBOX = tempfile.mkdtemp(prefix="hn_ext_lock_")
os.environ["APPDATA"] = SANDBOX
sys.path.insert(0, LOCAL)
os.chdir(LOCAL)

import print_watch as pw  # noqa: E402
import stats_server as ss  # noqa: E402

ok_all = True


def chk(name, cond, detail=""):
    global ok_all
    if not cond:
        ok_all = False
    print(f"[{'PASS' if cond else 'FAIL'}] {name}" + (f"  -- {detail}" if detail and not cond else ""))


def item(job_id, detected_at="2026-12-28 10:00:00", status=None):
    return pw.ExternalPrint(
        job_id=job_id, printer="TEST-PRINTER", document=f"doc{job_id}.pdf",
        user="TEST-USER", pages=2, pages_source=pw.SOURCE_CONFIRMED,
        duplex=pw.DUPLEX_OFF, color=pw.COLOR_MONO, copies=1, size_bytes=100,
        detected_at=detected_at, submitted=job_id + 100,
        status=status or pw.STATUS_CONFIRMED)


path = os.path.join(SANDBOX, "external_prints.json")

# 1) 同路径共享锁
a = pw.ExternalPrintStore(path)
b = pw.ExternalPrintStore(path)
chk("同路径两个实例共用同一把锁", a._lock is b._lock)

# 2) 旧缓存实例 add 不覆盖新追加记录
a.load()                      # A 缓存空账本
b.add(item(1))                # B 追加并落盘
a.add(item(2))                # 旧实现：A 用空缓存+item2 覆盖掉 item1
after = pw.ExternalPrintStore(path).load(force=True)
chk("A 的旧缓存不覆盖 B 先追加的记录",
    sorted(x.job_id for x in after) == [1, 2],
    [(x.job_id, x.document) for x in after])

# 3) 手动订正与 append 交错：订正不丢、新记录不丢
p2 = os.path.join(SANDBOX, "external_prints2.json")
st = pw.ExternalPrintStore(p2)
st.add(item(11))
reader = pw.ExternalPrintStore(p2)
reader.load()                 # HTTP 请求实例先缓存
ok, code, msg, info = ss.set_external_order_status(
    reader, "ext:11:2026-12-28 10:00:00", "failed", by="tester")
chk("共享核心订正成功", bool(ok), f"{code}: {msg}")
st.add(item(12))              # 监视线程随后 append
final = pw.ExternalPrintStore(p2).load(force=True)
m = {x.job_id: x for x in final}
chk("订正后监视线程 append 不丢新记录", sorted(m) == [11, 12], sorted(m))
chk("监视线程 append 不回退人工订正",
    m.get(11) is not None and m[11].manual_status == "failed",
    getattr(m.get(11), "manual_status", None))

# 4) stats_server 的连接/定位/写回在同一共享锁内（源码结构）
ss_src = open(os.path.join(LOCAL, "stats_server.py"), encoding="utf-8").read()
chk("stats_server 两处订正都在 store._lock 内",
    ss_src.count("with store._lock:") >= 2, ss_src.count("with store._lock:"))

if ok_all:
    print("\n外部打印账本共享锁验收：全部通过")
    sys.exit(0)
print("\n外部打印账本共享锁验收：存在失败")
sys.exit(1)
