#!/usr/bin/env python
# -*- coding: utf-8 -*-
"""验收：智能助手（DSH）控制接口的文件排序与捆绑集合 op（Phase 7）

覆盖：
    ① files.reorder 的四种移动（delta ±1 / position top / target）
    ② files.bundle：不连续下标先聚成一块、成员拿到同一个 bundle_id、bundles.list 能看到
    ③ 集合成员整体移动（不许把一个集合拆散）
    ④ files.unbundle（按 bundle_id 与按下标两种）
    ⑤ 云端订单（task_id>0）一律拒绝：cloud_order
    ⑥ 冻结标签页 / 正在打印 一律拒绝：frozen / busy
    ⑦ 静态接线：_OPS 四个新 op、docstring 里有说明、CLI 有子命令
    ⑧ 变异自证：把「整块移动」退化成「只搬一个成员」必须红

跑法：python other/tests/verify_agent_reorder.py（退出码 0 = 全绿）
"""
import json
import os
import sys
import tempfile

os.environ.setdefault("QT_QPA_PLATFORM", "offscreen")
_SANDBOX = tempfile.mkdtemp(prefix="hn_agent_reorder_")
os.environ["APPDATA"] = _SANDBOX

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.dirname(os.path.dirname(HERE))
LOCAL_TOOL = os.path.join(ROOT, "local_print_tool")
sys.path.insert(0, LOCAL_TOOL)
os.chdir(LOCAL_TOOL)

_failures = []
_checks = 0


def check(name, cond, detail=""):
    global _checks
    _checks += 1
    if cond:
        print(f"  PASS {name}")
        return True
    _failures.append(name)
    print(f"  FAIL {name}   {detail}")
    return False


def section(title):
    print(f"\n=== {title} ===")


from PySide6.QtWidgets import QApplication, QMessageBox     # noqa: E402

_app = QApplication.instance() or QApplication([])


def _noop(*_a, **_k):
    return QMessageBox.Ok


for _n in ("information", "warning", "critical", "question"):
    setattr(QMessageBox, _n, staticmethod(_noop))

import gui            # noqa: E402
import printer_config as pc       # noqa: E402
import agent_ops      # noqa: E402
import agent_api      # noqa: E402
import paths          # noqa: E402
import tab_bundles    # noqa: E402

agent_api.set_enabled(False)          # 本脚本自己控服务，别让 MainWindow 自动起

win = gui.MainWindow(config_path=paths.config_path())
win.resize(1400, 900)
win.show()
_app.processEvents()

# 加文件不走真转换（本脚本只验顺序/集合逻辑）
win._start_convert_worker = lambda row, file_path, engine="word", tab_key="", **kw: None

ops = agent_ops.AgentOps(win, app_version="test-reorder")


def _raises(fn, code):
    """断言 fn 抛 AgentOpError 且 code 匹配。"""
    try:
        fn()
    except agent_ops.AgentOpError as e:
        return getattr(e, "code", "") == code
    return False


def _mk_files(count=5):
    """造 count 个本地文件任务，返回它们的显示名列表（顺序即列表顺序）。"""
    tab = win._config.tabs[win._current_tab]
    tab.jobs = []
    names = []
    d = tempfile.mkdtemp(prefix="files_", dir=_SANDBOX)
    for i in range(count):
        p = os.path.join(d, f"f{i}.txt")
        with open(p, "w", encoding="utf-8") as fh:
            fh.write("x")
        job = pc.PrintJob(file_path=p, copies=1, duplex="off", page_count=1)
        job.display_name = f"f{i}.txt"
        tab.jobs.append(job)
        names.append(job.display_name)
    win._rebuild_table()
    win._update_total_cost()
    return names


def _order_of(res):
    return [x["name"] for x in res["files"]]


# ══════════════════════════════════════════════════════════════════════════
section("① files.reorder：四种移动")

names = _mk_files(5)
check("①0 初始顺序", _order_of(ops("files.reorder", {"index": 0, "position": "top"}))
      == names, "top 应是无变化")

res = ops("files.reorder", {"index": 2, "delta": -1})
check("①a 上移一格：2 → 1", _order_of(res) == [names[0], names[2], names[1], names[3], names[4]],
      str(_order_of(res)))

res = ops("files.reorder", {"index": 1, "delta": 1})
check("①b 下移一格：1 → 2", _order_of(res) == names, str(_order_of(res)))

res = ops("files.reorder", {"index": 4, "position": "top"})
check("①c 置顶", _order_of(res) == [names[4], names[0], names[1], names[2], names[3]],
      str(_order_of(res)))

res = ops("files.reorder", {"index": 0, "target": 4})
check("①d 挪到指定下标（target=4 落末尾）",
      _order_of(res) == [names[0], names[1], names[2], names[3], names[4]], str(_order_of(res)))

check("①e 越界下标报 not_found",
      _raises(lambda: ops("files.reorder", {"index": 99, "delta": -1}), "not_found"))
check("①f 已经在最上面再上移报 invalid",
      _raises(lambda: ops("files.reorder", {"index": 0, "delta": -1}), "invalid"))


# ══════════════════════════════════════════════════════════════════════════
section("② files.bundle：不连续先聚合、成员共享 bundle_id")

_mk_files(5)
res = ops("files.bundle", {"indices": [0, 2], "label": "图纸"})
files = res["files"]
check("②a 两个成员被排到最前面", [x["name"] for x in files[:2]] == ["f0.txt", "f2.txt"],
      str([x["name"] for x in files]))
check("②b 两个成员同一个 bundle_id",
      files[0]["bundle_id"] != "" and files[0]["bundle_id"] == files[1]["bundle_id"],
      str(files[:2]))
check("②c 其余文件没被标记", all(x["bundle_id"] == "" for x in files[2:]), str(files[2:]))

lst = ops("bundles.list", {})
check("②d bundles.list 报 1 个集合、2 个成员、标签「图纸」",
      lst["count"] == 1 and len(lst["bundles"][0]["members"]) == 2
      and lst["bundles"][0]["label"] == "图纸", json.dumps(lst, ensure_ascii=False))

check("②e 已是集合成员再捆报 invalid",
      _raises(lambda: ops("files.bundle", {"indices": [0, 3]}), "invalid"))
check("②f 只给 1 个下标报 invalid",
      _raises(lambda: ops("files.bundle", {"indices": [3]}), "invalid"))


# ══════════════════════════════════════════════════════════════════════════
section("③ 集合成员整块移动（不许拆散）")

res = ops("files.reorder", {"index": 0, "delta": 1})
seq = [x["bundle_id"] for x in res["files"]]
_bid = next((b for b in seq if b), "")
blocked = [i for i, b in enumerate(seq) if b == _bid]
check("③a 上移/下移后集合成员仍连续", blocked == [1, 2], f"{(blocked, seq)}")
check("③b 移动的是整块（成员 2 个都在）", len(blocked) == 2, str(seq))


# ══════════════════════════════════════════════════════════════════════════
section("④ files.unbundle")

bid = ops("bundles.list", {})["bundles"][0]["bundle_id"]
res = ops("files.unbundle", {"bundle_id": bid})
check("④a 按 bundle_id 解绑，成员都松开",
      res["freed"] == 2 and all(x["bundle_id"] == "" for x in res["files"]), json.dumps(res))
check("④b 解绑后 bundles.list 为空", ops("bundles.list", {})["count"] == 0)

_mk_files(4)
ops("files.bundle", {"indices": [1, 2]})
res = ops("files.unbundle", {"index": 1})
check("④c 按成员下标也能整组解绑", res["freed"] == 2, json.dumps(res))
check("④d 不在集合里的文件解绑报 not_found",
      _raises(lambda: ops("files.unbundle", {"index": 0}), "not_found"))


# ══════════════════════════════════════════════════════════════════════════
section("⑤ 云端订单拒绝排序/捆绑")

_mk_files(4)
tab = win._config.tabs[win._current_tab]
tab.jobs[1].task_id = 777
tab.jobs[1].order_id = 88
check("⑤a 云端单排序 ⇒ cloud_order",
      _raises(lambda: ops("files.reorder", {"index": 0, "delta": 1}), "cloud_order"))
check("⑤b 云端单捆绑 ⇒ cloud_order",
      _raises(lambda: ops("files.bundle", {"indices": [0, 3]}), "cloud_order"))
tab.jobs[1].task_id = 0
tab.jobs[1].order_id = 0


# ══════════════════════════════════════════════════════════════════════════
section("⑥ 冻结 / 正在打印 拒绝")

_mk_files(3)
tab = win._config.tabs[win._current_tab]
tab.frozen = True
check("⑥a 冻结标签页 ⇒ frozen",
      _raises(lambda: ops("files.reorder", {"index": 0, "delta": 1}), "frozen"))
tab.frozen = False

_orig_inflight = win._tab_jobs_in_flight
win._tab_jobs_in_flight = lambda key: [tab.jobs[0]]
check("⑥b 正在打印 ⇒ busy",
      _raises(lambda: ops("files.reorder", {"index": 0, "delta": 1}), "busy"))
check("⑥c 正在打印时捆绑 ⇒ busy",
      _raises(lambda: ops("files.bundle", {"indices": [0, 2]}), "busy"))
win._tab_jobs_in_flight = _orig_inflight


# ══════════════════════════════════════════════════════════════════════════
section("⑦ 静态接线")

src_ops = open(os.path.join(LOCAL_TOOL, "agent_ops.py"), encoding="utf-8").read()
for op in ("files.reorder", "files.bundle", "files.unbundle", "bundles.list"):
    check(f"⑦ {op} 已注册进 _OPS", f'"{op}":' in src_ops)
check("⑦ 文档字符串列了新 op", "files.reorder" in src_ops.split('"""')[1]
      and "bundles.list" in src_ops.split('"""')[1])
cli_src = open(os.path.join(LOCAL_TOOL, "tools", "agent_cli.py"), encoding="utf-8").read()
for sub in ('"up"', '"down"', '"top"', '"bundle"', '"unbundle"', '"bundles"'):
    check(f"⑦ CLI 有 {sub} 子命令", sub in cli_src)
check("⑦ 走 files.reorder 而不是另造 op",
      'files.reorder' in cli_src and 'files.move' not in cli_src)


# ══════════════════════════════════════════════════════════════════════════
section("⑧ 变异自证：整块移动退化 ⇒ 必红")

_mk_files(5)
ops("files.bundle", {"indices": [0, 2]})
tab = win._config.tabs[win._current_tab]
jobs = tab.jobs
from agent_ops import AgentOps as _AO


def _broken_range(jobs, index):
    return index, index          # 变异：不认集合，只搬一个成员


_kept = _AO._block_range
_AO._block_range = staticmethod(_broken_range)
try:
    res = ops("files.reorder", {"index": 0, "delta": 1})
    _seq = [x["bundle_id"] for x in res["files"]]
    _b = next((b for b in _seq if b), "")
    contiguous = [i for i, b in enumerate(_seq) if b and b == _b]
    mut_ok = contiguous == [1, 2]
    print(f"  （变异后成员位置 = {contiguous}）")
    check("⑧ 变异体确实把集合拆散（所以 ③ 的正向断言是有效的）", not mut_ok, str(_seq))
finally:
    _AO._block_range = staticmethod(_kept)


# ══════════════════════════════════════════════════════════════════════════
print()
if _failures:
    print(f"FAILED {len(_failures)}/{_checks}: {_failures}")
    sys.exit(1)
print(f"全部通过（{_checks} 项检查）")
sys.exit(0)
