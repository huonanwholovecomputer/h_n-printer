# -*- coding: utf-8 -*-
"""验收脚本 · 空白页率**块规划** + 单面优先按钮 + 弹窗机型化（2026-12-01 Phase 3）

计划 §2 Phase 3 的口径：
  ① `blank_split` 只**加**块规划（`Block` / `blocks_from` / `plan_blocks` / `describe_plan`），
     数纸口径（`summarize`）一个字都不改；
  ② 集合（捆绑）的成员是**一整块**：块规划排序时整块走，拆单时整块进单面组或双面组 ——
     绝不许把用户捆好的一组劈成两段打；
  ③ 单面块置顶（文件数↓、页数↓、名字↑），双面块保持原相对顺序；
  ④ 块规划必须排在**一切**打印计划（拆单 / 整单并批 / `_print_grouped`）之前；
  ⑤ 列表底部新增「单面文件优先打印」按钮：收集整份单面的文件 → 移到最前 → ≥2 时捆成
     一个集合 → 可 Ctrl+Z 撤销；
  ⑥ 弹窗机型化：自动双面机型**不再拆单**（也没有翻纸这回事），人工翻纸机型维持"先问一句"。

本脚本钉住：
  1) 纯逻辑：同一 `block_id` 合成一块、首次出现次序、`simplex_only`、单面块整体置顶
     且块与块之间保持列表原序（2026-12-02 修正：旧口径会按文件数/页数重排）；
  2) 数纸口径不受 `block_id` 影响（同一批文件加不加集合 id，张数/空白数完全一样）；
  3) 拆单按块切：带双面的集合整块留在后面，不劈开；全是单面的集合整块进单面组；
  4) 自动双面机型不拆单、不弹框（与阈值无关）；人工翻纸机型照旧可拆；
  5) `_apply_block_order`：块成员挨在一起、单面块整体置顶且块内保序、读不出页数时原样不动；
  6) GUI 按钮：把单面文件排到最前并捆成一块、**一次** Ctrl+Z 把顺序与集合一起还原、
     页数未知/冻结/混着双面的集合都不动；
  7) 静态接线 + 变异自证（把"按块切"退回"逐文件切" ⇒ 混合集合必被劈开）。

    python other/tests/verify_blank_block_order.py     # exit 0 = 全绿
"""
import io
import os
import sys
import tempfile

sys.stdout = io.TextIOWrapper(sys.stdout.buffer, encoding="utf-8", errors="replace",
                              line_buffering=True)

REPO = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
LOCAL_TOOL = os.path.join(REPO, "local_print_tool")
_SANDBOX = tempfile.mkdtemp(prefix="hn_block_order_")
os.environ["APPDATA"] = _SANDBOX
os.environ.setdefault("QT_QPA_PLATFORM", "offscreen")
sys.path.insert(0, LOCAL_TOOL)
os.chdir(LOCAL_TOOL)

import fitz  # noqa: E402
from PySide6.QtTest import QTest  # noqa: E402
from PySide6.QtWidgets import QApplication  # noqa: E402

import blank_split  # noqa: E402
import paths  # noqa: E402
import tab_bundles  # noqa: E402
from printer_config import PrintJob, PrinterProfile, TabSettings  # noqa: E402

ok_all = True


def check(name, cond, detail=""):
    global ok_all
    if not cond:
        ok_all = False
    print(f"[{'PASS' if cond else 'FAIL'}] {name}" + (f"  -- {detail}" if detail else ""))


app = QApplication.instance() or QApplication([])

E = blank_split.FileEntry


# ══════════════════════════════════════════════════════════════════════
# 1) 纯逻辑：块规划（blank_split）
# ══════════════════════════════════════════════════════════════════════
print("\n=== 1) blocks_from / plan_blocks / describe_plan ===")

_ents = [
    E("a", (1, 2, 3), duplex=False, block_id="B1"),
    E("b", (1, 2), duplex=False),                       # 普通文件 = 自己一块
    E("c", (1, 2, 3, 4), duplex=False, block_id="B1"),  # 与 a 同一块（即使不连续）
    E("d", (1, 2), duplex=True, block_id="B2"),
    E("e", (1, 2), duplex=True),
]
_blocks = blank_split.blocks_from(_ents)
check("同样 5 个文件 ⇒ 4 块（B1 的两份合成一块，其余各自成块）",
      len(_blocks) == 4, str([(b.id, [x.label for x in b.entries]) for b in _blocks]))
check("块的位置取**首次出现**的顺序（B1 在 b 之前）",
      [b.id for b in _blocks] == ["B1", "", "B2", ""],
      str([b.id for b in _blocks]))
check("B1 块内保持原相对顺序（a 在 c 前）、文件数 2、页数 7",
      [x.label for x in _blocks[0].entries] == ["a", "c"]
      and _blocks[0].file_count == 2 and _blocks[0].page_count == 7,
      f"{[x.label for x in _blocks[0].entries]} / {_blocks[0].file_count}f "
      f"{_blocks[0].page_count}p")
check("B1 是单面块（两份都不需要背面）", _blocks[0].simplex_only is True)
check("B2（双面）不是单面块", _blocks[2].simplex_only is False)
check("空 block_id ⇒ id 为空串（独块）", _blocks[1].id == "" and _blocks[1].file_count == 1)
check("块名取第一份文件的名字", _blocks[0].label == "a", _blocks[0].label)

check("空输入 ⇒ 空列表", blank_split.blocks_from([]) == [])

# 排序：单面块**整体置顶**，块与块之间保持列表原序（2026-12-02 修正旧的三条排序键）
_ents2 = [
    E("d1", tuple(range(1, 6)), duplex=True),                  # 双面块（原位置最前）
    E("s1", (1, 2), duplex=False, block_id="S1"),
    E("s2", (1, 2, 3), duplex=False, block_id="S1"),           # S1 = 2 文件 / 5 页
    E("d2", (1, 2, 3), duplex=True),
    E("s3", (1, 2), duplex=False, block_id="S3"),              # 1 文件 / 2 页
    E("s4", (1, 2), duplex=False, block_id="S4"),
    E("s5", (1, 2), duplex=False, block_id="S5"),
    E("solo", (1,), duplex=False),                             # 独块、单面、1 文件 / 1 页
]
_stat2 = blank_split.summarize(_ents2)
_plan = blank_split.plan_blocks(_stat2, blank_split.blocks_from(_ents2))
check("★ 单面块全部置顶（双面块一个都不许插在前面）",
      [b.simplex_only for b in _plan] == [True] * 5 + [False, False],
      str([(b.id or b.label, b.simplex_only) for b in _plan]))
check("★ 单面块之间保持列表原序（S1 → S3 → S4 → S5 → solo，不再按文件数/页数重排）",
      [_plan[i].label for i in range(5)] == ["s1", "s3", "s4", "s5", "solo"],
      str([_plan[i].label for i in range(5)]))
check("★ 双面块保持原相对顺序（d1 在 d2 前）",
      [_plan[5].label, _plan[6].label] == ["d1", "d2"],
      str([_plan[5].label, _plan[6].label]))
# 决定性判据：单面块里"1 个文件的独块"排在"2 个文件的集合"前面时，旧口径会把集合提走
_ents3 = [
    E("z", (1,), duplex=False),
    E("m1", (1, 2), duplex=False, block_id="M1"),
    E("m2", (1, 2), duplex=False, block_id="M1"),
    E("dx", (1, 2, 3), duplex=True),
]
_plan3 = blank_split.plan_blocks(blank_split.summarize(_ents3),
                                 blank_split.blocks_from(_ents3))
check("★ 页数少的独块不会被文件数多的集合挤到后面（列表顺序 = 纸序）",
      [b.label for b in _plan3] == ["z", "m1", "dx"],
      str([b.label for b in _plan3]))
check("★ 单面块置顶仍然生效（双面块 dx 排最后）",
      _plan3[-1].label == "dx" and _plan3[-1].simplex_only is False, str(_plan3[-1]))

_desc = blank_split.describe_plan(_plan)
check("describe_plan 一行说清（块数 + 集合数 + 单面块置顶数）",
      "共 7 块" in _desc and "4 个集合" in _desc and "单面块 5" in _desc, _desc)
check("describe_plan 空输入不炸", blank_split.describe_plan([]) == "没有可规划的文件。")

# ── 2) 数纸口径不受块标记影响 ──
print("\n=== 2) 数纸口径与 block_id 无关 ===")
_base = [E("x", (1, 2, 3), duplex=True), E("y", (1, 2), duplex=False)]
_s1 = blank_split.summarize(_base)
_s2 = blank_split.summarize([
    E("x", (1, 2, 3), duplex=True, block_id="B1"),
    E("y", (1, 2), duplex=False, block_id="B1")])
check("★ 加不加集合 id，张数/空白数/分组完全一样（块规划只排顺序）",
      (_s1.sheets, _s1.blanks, _s1.simplex_sheets, _s1.duplex_sheets)
      == (_s2.sheets, _s2.blanks, _s2.simplex_sheets, _s2.duplex_sheets),
      f"{_s1} vs {_s2}")


# ══════════════════════════════════════════════════════════════════════
# 3) PrintWorker：拆单按块切 + _apply_block_order
# ══════════════════════════════════════════════════════════════════════
print("\n=== 3) worker：块不劈开 / 单面块置顶 ===")


def _mk_pdf(name, pages):
    p = os.path.join(_SANDBOX, name)
    doc = fitz.open()
    for _ in range(pages):
        doc.new_page()
    doc.save(p)
    doc.close()
    return p


P3 = _mk_pdf("s3p.pdf", 3)
P2 = _mk_pdf("s2p.pdf", 2)
P7 = _mk_pdf("d7p.pdf", 7)
P5 = _mk_pdf("s5p.pdf", 5)
P4 = _mk_pdf("d4p.pdf", 4)

MANUAL = PrinterProfile(auto_duplex=False, capability_source="manual", manual_duplex=True,
                        first="odd", reverse_second=True, second_rotate_180=True)
AUTO = PrinterProfile(auto_duplex=True, capability_source="manual", manual_duplex=False)


def make_job(path, duplex="on", page_count=0, name="", bundle_id=""):
    j = PrintJob(file_path=path, duplex=duplex, duplex_mode="long-edge",
                 page_count=page_count, display_name=name or os.path.basename(path))
    j.bundle_id = bundle_id
    return j


def rec(idx, job, path):
    return {"idx": idx, "job": job, "path": path, "temp_pdf": None, "copies": 1,
            "dpi": 200, "ori": "portrait", "duplex": "off", "sides": 1, "key": ()}


def make_worker(profile=MANUAL, ask=False):
    import gui
    return gui.PrintWorker(jobs=[], printer_name="Fake Print", duplex_mode="long-edge",
                           keep_temp_pdf=False, render_dpi=200,
                           manual_duplex_profile=profile, blank_split_interactive=True,
                           blank_split_ask=ask, blank_split_threshold=0.40)


# 3a) 全是单面的集合 ⇒ 整块进单面组
_w = make_worker()
_logs = []
_w.log_message.connect(_logs.append)
_r_a = rec(0, make_job(P3, "off", 3, "a 单面3页", bundle_id="B1"), P3)
_r_b = rec(1, make_job(P2, "off", 2, "b 单面2页", bundle_id="B1"), P2)
_r_c = rec(2, make_job(P7, "on", 7, "c 双面7页"), P7)
_dec = _w._blank_split_decision([_r_a, _r_b, _r_c], [])
check("★ 全单面集合 ⇒ 整块进单面组（两份都在 singles 里）",
      _dec is not None and {r["idx"] for r in _dec[0]} == {0, 1},
      str(_dec and [r["idx"] for r in _dec[0]]))
check("双面文件留在后面那一段", _dec is not None and _dec[1] == {2},
      str(_dec and _dec[1]))

# 3b) 混着双面的集合 ⇒ 整块不劈开（单面成员也不许进单面组）
_w2 = make_worker()
_logs2 = []
_w2.log_message.connect(_logs2.append)
_r_d = rec(0, make_job(P3, "off", 3, "d 单面3页", bundle_id="B2"), P3)   # 集合里唯一单面成员
_r_e = rec(1, make_job(P4, "on", 4, "e 双面4页", bundle_id="B2"), P4)    # 同集合、要背面
_r_f = rec(2, make_job(P5, "off", 5, "f 单面5页"), P5)                   # 普通单面文件
_dec2 = _w2._blank_split_decision([_r_d, _r_e, _r_f], [])
check("★ 混着双面的集合整块留在后面（单面成员 d **不在** singles 里）",
      _dec2 is not None and {r["idx"] for r in _dec2[0]} == {2},
      str(_dec2 and [r["idx"] for r in _dec2[0]]))
check("这次拆的是普通单面文件 f", _dec2 is not None and _dec2[1] == {0, 1},
      str(_dec2 and _dec2[1]))

# 3c) 单面文件全被捆在带双面的集合里 ⇒ 不拆（宁可整单一次打完）
_w3 = make_worker()
_logs3 = []
_w3.log_message.connect(_logs3.append)
_dec3 = _w3._blank_split_decision(
    [rec(0, make_job(P3, "off", 3, "g", bundle_id="B3"), P3),
     rec(1, make_job(P4, "on", 4, "h", bundle_id="B3"), P4)], [])
check("★ 没有「干净」的单面块 ⇒ 不拆（集合不劈开）", _dec3 is None, str(_dec3))
check("日志说清为什么没拆（集合不劈开）",
      any("集合" in s and "不拆" in s for s in _logs3),
      [s for s in _logs3 if "不拆" in s])

# 3d) 自动双面机型：不拆、不弹框
_w4 = make_worker(profile=AUTO, ask=True)
_asked4 = []
_w4.blank_split_ask.connect(_asked4.append)
_dec4 = _w4._blank_split_decision(
    [rec(0, make_job(P3, "off", 3, "i 单面", bundle_id="B4"), P3),
     rec(1, make_job(P7, "on", 7, "j 双面"), P7)], [])
check("★ 自动双面机型 ⇒ 直接不拆（Phase 3 口径）", _dec4 is None, str(_dec4))
check("自动双面机型 ⇒ 连确认框都不弹", _asked4 == [], str(_asked4))

# 3e) 人工翻纸机型仍然弹框（ask=True）
_w5 = make_worker(profile=MANUAL, ask=True)
_asked5 = []


def _on_ask5(payload):
    _asked5.append(payload)
    _w5.confirm_blank_split("whole")


_w5.blank_split_ask.connect(_on_ask5)
_dec5 = _w5._blank_split_decision(
    [rec(0, make_job(P3, "off", 3, "k 单面", bundle_id="B5"), P3),
     rec(1, make_job(P7, "on", 7, "l 双面"), P7)], [])
check("★ 人工翻纸机型照旧先问一句（payload 带 manual_duplex=True）",
      len(_asked5) == 1 and _asked5[0].get("manual_duplex") is True, str(_asked5))
check("被问之后选「仍一次打完」⇒ 不拆", _dec5 is None, str(_dec5))

# 3f) _apply_block_order：块成员挨在一起 + 单面块置顶
_w6 = make_worker()
_logs6: list = []
_w6.log_message.connect(_logs6.append)
_r1 = rec(0, make_job(P7, "on", 7, "m 双面7页"), P7)
_r2 = rec(1, make_job(P3, "off", 3, "n 单面3页", bundle_id="B6"), P3)
_r3 = rec(2, make_job(P2, "off", 2, "o 单面2页"), P2)
_r4 = rec(3, make_job(P5, "off", 5, "p 单面5页", bundle_id="B6"), P5)
_out = _w6._apply_block_order([_r1, _r2, _r3, _r4], [])
check("★ 单面块整体置顶、块内保列表序（B6 的 n、p 仍按 n→p，双面 m 最后）",
      [r["idx"] for r in _out] == [1, 3, 2, 0], str([r["idx"] for r in _out]))
check("块规划只在真正改了顺序时才写日志",
      any("块规划" in s for s in _logs6), str(_logs6[-2:]))

# 3f-2) 诊断日志（只落文件）：块规划重排前后各记一遍名字序列
import logging as _logging  # noqa: E402
import gui as _g3  # noqa: E402


class _Cap(_logging.Handler):
    def __init__(self):
        super().__init__()
        self.lines = []

    def emit(self, record):
        self.lines.append(record.getMessage())


_cap = _Cap()
_old_level = _g3.logger.level
_g3.logger.setLevel(_logging.DEBUG)   # 没起 MainWindow 时 root 还是 WARNING，info 会被过滤
_g3.logger.addHandler(_cap)
try:
    _w6b = make_worker()
    _rb1 = rec(0, make_job(P7, "on", 7, "m 双面7页"), P7)
    _rb2 = rec(1, make_job(P3, "off", 3, "n 单面3页"), P3)
    _rb3 = rec(2, make_job(P2, "off", 2, "o 单面2页"), P2)
    _w6b._apply_block_order([_rb1, _rb2, _rb3], [])
finally:
    _g3.logger.removeHandler(_cap)
_seq = [s for s in _cap.lines if s.startswith("[顺序] 块规划重排")]
check("★ 块规划重排 ⇒ 文件日志里有一行「[顺序] 块规划重排」", bool(_seq), str(_cap.lines[:3]))
check("日志带「重排前 / 重排后」两条名字序列（现场照这条核对纸序）",
      any("重排前" in s and "m 双面7页" in s for s in _cap.lines)
      and any("重排后" in s and "n 单面3页" in s for s in _cap.lines),
      str([s for s in _cap.lines if "重排" in s]))

# 3f-3) 打印分组日志：按「连续同参数」切组，日志逐组报边界与参数
_w8 = make_worker()
_w8._print_merged_group = lambda grp, o, t: (
    {r["idx"]: (True, "ok") for r in grp}, 0)
_w8._sheets_of_job = lambda *a, **k: 0
_w8._arm_prev_output_watch = lambda recs: None
_p1 = rec(0, make_job(P3, "off", 3, "g1"), P3)
_p2 = rec(1, make_job(P3, "off", 3, "g2"), P3)
_p3 = rec(2, make_job(P7, "on", 7, "g3"), P7)
for _r, _k in ((_p1, ("off", 1)), (_p2, ("off", 1)), (_p3, ("on", 1))):
    _r["key"] = _k
_cap2 = _Cap()
_g3.logger.addHandler(_cap2)
try:
    _w8._print_grouped([_p1, _p2, _p3], 0, 3)
finally:
    _g3.logger.removeHandler(_cap2)
    _g3.logger.setLevel(_old_level)
check("★ 打印分组 ⇒ 两组各一行「[顺序] 打印分组 第i/2组 idx a-b」",
      any("打印分组 第1/2组 idx 0-1" in s for s in _cap2.lines)
      and any("打印分组 第2/2组 idx 2-2" in s for s in _cap2.lines),
      str([s for s in _cap2.lines if "打印分组" in s]))

_w7 = make_worker()
_r5 = rec(0, make_job("", "on", 0, "q 页数未知"), "")     # 读不出页数（没有文件）
_r6 = rec(1, make_job(P3, "off", 3, "r 单面"), P3)
_out7 = _w7._apply_block_order([_r5, _r6], [])
check("读不出页数 ⇒ 原样不动（宁可顺序不变，也不要瞎排）",
      [r["idx"] for r in _out7] == [0, 1], str([r["idx"] for r in _out7]))


# ══════════════════════════════════════════════════════════════════════
# 4) GUI：「单面文件优先打印」按钮
# ══════════════════════════════════════════════════════════════════════
print("\n=== 4) GUI：单面优先按钮 ===")

import gui as _gui  # noqa: E402

_gui.QMessageBox.question = staticmethod(lambda *a, **k: _gui.QMessageBox.Yes)
_gui.QMessageBox.information = staticmethod(lambda *a, **k: None)
_gui.QMessageBox.warning = staticmethod(lambda *a, **k: None)
_gui.QMessageBox.critical = staticmethod(lambda *a, **k: None)
import converter as _converter  # noqa: E402
_converter.get_available_engines = lambda: {"word": True, "wps": True, "libreoffice": True}

win = _gui.MainWindow(config_path=paths.config_path())
win.resize(1400, 900)
win.show()
QTest.qWaitForWindowExposed(win)
app.processEvents()


def _fake_pdf(name):
    """GUI 侧只读 `page_count`/`page_range`，文件本身不需要真存在。"""
    return os.path.join(_SANDBOX, "src", name)


os.makedirs(os.path.join(_SANDBOX, "src"), exist_ok=True)


def _job(name, pages, duplex="off", bundle_id=""):
    j = PrintJob(file_path=_fake_pdf(name), display_name=name, page_count=pages,
                 duplex=duplex, duplex_mode="long-edge")
    j.bundle_id = bundle_id
    return j


def _names(jobs):
    return [j.display_name for j in jobs]


def _bids(jobs):
    return [str(getattr(j, "bundle_id", "") or "") for j in jobs]


def seed(jobs):
    tab = TabSettings()
    tab.jobs = list(jobs)
    tab.frozen = False
    win._config.tabs = {"1": tab}
    win._current_tab = "1"
    win._config.active_tab = "1"
    win._edit_undo_stack.clear()
    win._edit_redo_stack.clear()
    win._printing_tab_key = ""
    win._staging_worker = None
    win._bundles = tab_bundles._empty_store()
    win._rebuild_table()
    win._refresh_tab_display()
    app.processEvents()


_jobs = [_job("dup7.pdf", 7, "on"), _job("s25.pdf", 25, "off"),
         _job("dup9.pdf", 9, "on"), _job("s3.pdf", 3, "off")]
seed(_jobs)
_ok_click = win._on_simplex_first()
app.processEvents()
_now = win._get_current_jobs()
check("★ 按钮：单面文件排到最前（s25、s3 在前，两个双面在后）",
      _names(_now) == ["s25.pdf", "s3.pdf", "dup7.pdf", "dup9.pdf"], str(_names(_now)))
check("★ 单面文件被捆成一个集合（同一非空 bundle_id）",
      _bids(_now)[0] == _bids(_now)[1] != "" and not any(_bids(_now)[2:]),
      str(_bids(_now)))
check("双面文件之间保持原相对顺序", _names(_now)[2:] == ["dup7.pdf", "dup9.pdf"],
      str(_names(_now)[2:]))
check("返回 True（真的送进了撤销历史）", _ok_click is True, str(_ok_click))

# 撤销：现在只有一条历史（顺序 + 集合一起回退），一次 Ctrl+Z 就回到原样
win._on_shortcut_undo()
app.processEvents()
_after_undo = win._get_current_jobs()
check("★ 撤销一次：顺序与集合**一起**回到原样",
      _names(_after_undo) == _names(_jobs) and not any(_bids(_after_undo)),
      f"{_names(_after_undo)} / {_bids(_after_undo)}")
check("★ 撤销一次后历史栈里不再留半成品（旧口径会剩一条 order）",
      not win._edit_undo_stack, str(len(win._edit_undo_stack)))
win._on_shortcut_redo()
app.processEvents()
check("反撤销一次 ⇒ 又回到「单面在前 + 成一块」",
      _names(win._get_current_jobs()) == ["s25.pdf", "s3.pdf", "dup7.pdf", "dup9.pdf"]
      and _bids(win._get_current_jobs())[0] == _bids(win._get_current_jobs())[1] != "",
      str(_bids(win._get_current_jobs())))

# 只有 1 个单面文件 ⇒ 不动
seed([_job("dup7.pdf", 7, "on"), _job("s25.pdf", 25, "off"), _job("dup9.pdf", 9, "on")])
check("单面文件不足 2 个 ⇒ 拒绝且不改顺序",
      win._on_simplex_first() is False
      and _names(win._get_current_jobs()) == ["dup7.pdf", "s25.pdf", "dup9.pdf"],
      str(_names(win._get_current_jobs())))

# 页数未知 ⇒ 当成"要背面"，不许顶到前面
seed([_job("unknown.pdf", 0, "off"), _job("s25.pdf", 25, "off"),
      _job("s3.pdf", 3, "off"), _job("dup7.pdf", 7, "on")])
win._on_simplex_first()
_now_u = win._get_current_jobs()
check("★ 页数未知的文件不参与「单面优先」（不进那个集合，留在原位）",
      _names(_now_u)[:2] == ["s25.pdf", "s3.pdf"]
      and _bids(_now_u)[_names(_now_u).index("unknown.pdf")] == "",
      f"{_names(_now_u)} / {_bids(_now_u)}")

# 混着双面的集合 ⇒ 整块不动
seed([_job("mixA.pdf", 3, "off", bundle_id="BM"), _job("mixB.pdf", 7, "on", bundle_id="BM"),
      _job("dup9.pdf", 9, "on"), _job("s25.pdf", 25, "off"), _job("s3.pdf", 3, "off")])
win._on_simplex_first()
_now2 = win._get_current_jobs()
_bm = [_names(_now2)[i] for i, b in enumerate(_bids(_now2)) if b == "BM"]
check("★ 混着双面的集合成员**不**被拆出来「优先」",
      _bm == ["mixA.pdf", "mixB.pdf"], str(_bm))
check("普通单面文件仍然被提到最前并捆成一块",
      _names(_now2)[:2] == ["s25.pdf", "s3.pdf"], str(_names(_now2)))

# 冻结页 ⇒ 拒绝
seed(_jobs)
win._config.tabs["1"].frozen = True
check("冻结的标签页 ⇒ 按钮不动列表", win._on_simplex_first() is False,
      str(_names(win._get_current_jobs())))

# tooltip：自动双面机型推荐按钮
seed([_job("o1.pdf", 1, "off"), _job("o2.pdf", 1, "off"),
      _job("d2.pdf", 2, "on")])          # 2 张单面(各 1 页, 各 1 张空白) + 1 张双面(0 空白)
                                         # ⇒ 3 张纸里 2 张背面空 = 67% ≥ 自动双面阈值 60%
win._printer_profile = lambda: AUTO          # 实例属性遮蔽方法：本段就要"自动双面机型"
win._update_blank_rate(win._get_current_jobs())
check("★ 自动双面机型：空白页率提示改成推荐「单面文件优先打印」",
      "单面文件优先打印" in win._blank_rate_label.toolTip(),
      win._blank_rate_label.toolTip()[:120])

# 按钮存在、接线、五态置灰
check("按钮 objectName = simplexFirstBtn", win._btn_simplex_first.objectName()
      == "simplexFirstBtn", win._btn_simplex_first.objectName())
check("按钮文案", "单面文件优先打印" in win._btn_simplex_first.text(),
      win._btn_simplex_first.text())
win._printing_tab_key = "1"
win._sync_reorder_enabled()
check("打印中 ⇒ 按钮置灰且 tooltip 给出原因",
      win._btn_simplex_first.isEnabled() is False
      and "正在打印" in win._btn_simplex_first.toolTip(),
      win._btn_simplex_first.toolTip()[-40:])
win._printing_tab_key = ""
win._sync_reorder_enabled()
check("空闲 ⇒ 按钮恢复可点", win._btn_simplex_first.isEnabled() is True)


# ══════════════════════════════════════════════════════════════════════
# 5) 静态接线 + 变异自证
# ══════════════════════════════════════════════════════════════════════
print("\n=== 5) 静态接线 + 变异自证 ===")
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from _source_loader import read_gui_tree_text  # noqa: E402
_src = read_gui_tree_text().replace("_GUI.", "")
_bs_src = io.open(os.path.join(LOCAL_TOOL, "blank_split.py"), encoding="utf-8").read()

check("blank_split 加了块规划四个入口",
      all(k in _bs_src for k in ("class Block", "def blocks_from", "def plan_blocks",
                                 "def describe_plan")),
      "")
check("FileEntry 带 block_id（拆单/规划按块走）",
      "block_id: str = \"\"" in _bs_src, "")
check("★ 块规划排在拆单之前（run() 里 _apply_block_order 先于 _blank_split_decision）",
      0 <= _src.index("pending = self._apply_block_order(")
      < _src.index("_dec = self._blank_split_decision("),
      f"{_src.index('pending = self._apply_block_order(')} < "
      f"{_src.index('_dec = self._blank_split_decision(')}")
check("★ 拆单按块切（single_ids 由 blocks_from 的 simplex_only 块产出）",
      "for block in blank_split.blocks_from(entries):" in _src
      and "if not block.simplex_only:" in _src, "")
check("★ 自动双面机型不传 blank_split_ask（且 _blank_split_decision 兜底不拆）",
      "and not bool(getattr(self._printer_profile(), \"auto_duplex\", False))" in _src
      and "if not self._manual_flip_machine():" in _src, "")
check("整单并批也按块走（部分成员能并、部分不能 ⇒ 整块留在直打）",
      "_partial = {bid for bid, idxs in _pend_of.items()" in _src, "")
check("按钮接的是 _on_simplex_first", "self._btn_simplex_first.clicked.connect("
      "self._on_simplex_first)" in _src, "")

# 变异自证：把"按块切"退回"逐文件切"（Phase 1 的旧口径），混合集合一定会被劈开
_simplex_ids_by_file = set()
for _e, _own in zip(
        [E("A", (1, 2, 3), duplex=False, block_id="BM"),
         E("B", (1, 2, 3, 4), duplex=True, block_id="BM"),
         E("C", (1, 2), duplex=False)],
        [("p", 0), ("p", 1), ("p", 2)]):
    if not _e.needs_back_side:
        _simplex_ids_by_file.add(_own[1])
check("变异自证：逐文件切时单面成员 A 会被放进单面组（= 劈开集合）",
      _simplex_ids_by_file == {0, 2}, str(_simplex_ids_by_file))
_blocks_mut = blank_split.blocks_from([
    E("A", (1, 2, 3), duplex=False, block_id="BM"),
    E("B", (1, 2, 3, 4), duplex=True, block_id="BM"),
    E("C", (1, 2), duplex=False)])
_mut_singles = {i for i, b in enumerate(_blocks_mut) if b.simplex_only}
check("真实现：按块切时混合集合整块不是单面块（只剩 C 那一块）",
      len(_blocks_mut) == 2 and _mut_singles == {1}, str([b.id for b in _blocks_mut]))

print("\n" + ("=" * 60))
print("全部通过 ✅" if ok_all else "存在失败 ❌")
sys.exit(0 if ok_all else 1)
