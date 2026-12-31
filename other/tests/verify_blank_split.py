# -*- coding: utf-8 -*-
"""验收脚本 · 空白页率拆单（2026-11-23 用户需求，offscreen，不碰真打印机）

用户口径（现场单 HN20261123-0010）：一单里混着「整份单面」和「需要双面」的文件时，
单面文件每页各占一张纸、背面永远空着（那一单 4 个文件 = 38 张纸，其中 27 张有一面
空白 = 71%）。空白页率达到阈值 ⇒ **拆成两次打**：先打只需单面的文件 → 操作员把这一叠
取走 → 再打需要双面的文件。人工翻纸机型默认 40%、自动双面机型默认 60%（都可改），
拆之前默认弹框问一句（默认按钮「拆成两次」，带「以后不再问」）。
2026-12-31 用户补充：不能只看比例 —— 268 张里 60 张背面空（22%）比例没到 40%，但
空白张数已经很多，也可能要拆。触发条件改为「比例达标 **或** 空白张数达标（默认 ≥30 张）」，
两个阈值都可改，张数阈值填 0 = 关掉按张数触发。

本脚本验的是「数纸口径 + 判定 + 顺序」，不是翻纸窗本身（那是 verify_manual_duplex_gui.py）：

  1) 纯逻辑：`blank_split.summarize` 数与 `manual_duplex` 摊纸必须**同一份东西**
     （同一批 FileEntry，两种算法得出的空白面数相同）；
  2) 配置往返：四个字段落盘/读回 + 百分数容错（老配置存 40 也认）+ 张数阈值坏值回落；
  3) worker 判定 `_blank_split_decision`：达标才拆、攒批不拆、读不出页数不拆、
     询问回执三种选择（拆 / 仍一次打完 / 记住不再问）；
  4) 端到端 `run()`：**先单面 → 等取走 → 再双面**的真实顺序；未达阈值/选「仍一次
     打完」时完全退回旧行为（整单一个批次）；
  5) 静态检查：信号/方法/菜单/对话框都在，且空白页率只在 blank_split.py 算一次。

    python tests/verify_blank_split.py     # exit 0 = 全绿
"""
import io
import os
import sys
import tempfile
import threading
import time

sys.stdout = io.TextIOWrapper(sys.stdout.buffer, encoding="utf-8", errors="replace",
                              line_buffering=True)

REPO = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
LOCAL_TOOL = os.path.join(REPO, "local_print_tool")

_SANDBOX = tempfile.mkdtemp(prefix="hn_blank_split_")
os.environ["APPDATA"] = _SANDBOX
os.environ.setdefault("QT_QPA_PLATFORM", "offscreen")
sys.path.insert(0, LOCAL_TOOL)
os.chdir(LOCAL_TOOL)

from PySide6.QtWidgets import QApplication  # noqa: E402

_app = QApplication.instance() or QApplication([])

import blank_split  # noqa: E402
import gui  # noqa: E402
import manual_duplex  # noqa: E402
import pdf_printer  # noqa: E402
from printer_config import PrinterConfig, PrintJob, PrinterProfile  # noqa: E402

ok_all = True


def check(name, cond, detail=""):
    global ok_all
    if not cond:
        ok_all = False
    print(f"[{'PASS' if cond else 'FAIL'}] {name}" + (f"  -- {detail}" if detail else ""))


# ── 真 PDF 素材 ──
def make_pdf(name: str, pages: int) -> str:
    from reportlab.lib.pagesizes import A4
    from reportlab.pdfgen import canvas
    path = os.path.join(_SANDBOX, name)
    c = canvas.Canvas(path, pagesize=A4)
    for i in range(pages):
        c.drawString(72, 720, f"page {i + 1}")
        c.showPage()
    c.save()
    return path


def _pdf_pages(path: str) -> int:
    try:
        import fitz
        with fitz.open(path) as doc:
            return doc.page_count
    except Exception:
        return -1


MANUAL = PrinterProfile(auto_duplex=False, capability_source="manual", manual_duplex=True,
                        first="odd", reverse_second=True, second_rotate_180=True)
AUTO = PrinterProfile(auto_duplex=True, capability_source="manual", manual_duplex=False)

PDF7 = make_pdf("turtle_7p.pdf", 7)
PDF9 = make_pdf("string_9p.pdf", 9)
PDF8 = make_pdf("list_8p.pdf", 8)
PDF25 = make_pdf("course_report_25p.pdf", 25)
PDF4 = make_pdf("short_duplex_4p.pdf", 4)


# ============================================================
# 1) 纯逻辑：数纸口径
# ============================================================
print("\n=== 1) blank_split 数纸口径（现场单 HN20261123-0010）===")

ENTRIES = [
    blank_split.FileEntry("37-拓交乐-Turtle与面向对象编程.docx", tuple(range(1, 8))),
    blank_split.FileEntry("37-拓交乐-组合数据类型-字符串.docx", tuple(range(1, 10))),
    blank_split.FileEntry("37-拓交乐-组合数据类型-列表.docx", tuple(range(1, 9))),
    blank_split.FileEntry("方块消消乐课程设计报告.docx", tuple(range(1, 26)), duplex=False),
]
stat = blank_split.summarize(ENTRIES)
check("现场单：38 张纸", stat.sheets == 38, str(stat))
check("现场单：27 张有一面空白", stat.blanks == 27, str(stat))
check("现场单：空白页率 71%", int(round(stat.percent)) == 71,
      f"{stat.percent:.2f}")
check("现场单：单面组 25 张 / 双面组 13 张",
      (stat.simplex_sheets, stat.duplex_sheets) == (25, 13), str(stat))
check("现场单：两边都有文件 ⇒ 可拆", stat.splittable is True)
check("现场单：describe 说人话",
      "38 张纸" in blank_split.describe(stat, 0.40)
      and "27 张" in blank_split.describe(stat, 0.40),
      blank_split.describe(stat, 0.40))

# 与 manual_duplex 自己摊出来的纸**逐张对账**：空白面数 = 两趟里的 None 槽位总数
_plans = []
for _e in ENTRIES:
    _plans.extend(manual_duplex.file_plans_for_pages(
        _e.label, list(_e.pages), _e.duplex, tuple(_e.simplex_pages), None))
_plan = manual_duplex.plan_passes(_plans, copies=1, first=MANUAL.first,
                                  reverse_second=MANUAL.reverse_second,
                                  second_rotate_180=MANUAL.second_rotate_180)
check("★ 口径与 manual_duplex 逐张一致（张数 / 空白面）",
      _plan.sheet_count == stat.sheets
      and (_plan.blank_slots_first + _plan.blank_slots_second) == stat.blanks,
      f"plan={_plan.sheet_count} 张 / {_plan.blank_slots_first + _plan.blank_slots_second} 空面"
      f" vs stat={stat.sheets} / {stat.blanks}")

# 阈值：40% / 60% 都该拆；比 71% 高就不拆；比例与张数两个阈值都填 0 = 关掉
check("71% ≥ 40% ⇒ 拆", blank_split.should_split(stat, 0.40) is True)
check("71% ≥ 60% ⇒ 拆", blank_split.should_split(stat, 0.60) is True)
check("71% < 72%（27 张 < 默认 30 张）⇒ 不拆",
      blank_split.should_split(stat, 0.72) is False)
check("比例阈值 0 且张数阈值 0 ⇒ 永不拆（等于关掉）",
      blank_split.should_split(stat, 0.0, 0) is False)
check("阈值 40 = 40% ⇒ 边界也拆（达到即触发）",
      blank_split.should_split(stat, stat.ratio) is True)
check("默认张数阈值 = 30 张", blank_split.THRESHOLD_BLANKS == 30)

# 2026-12-31 用户补充：比例不够但总量多也要拆（截图那单：268 张里 60 张背面空 = 22%）
_shot = blank_split.summarize([
    blank_split.FileEntry("duplex_416p.pdf", tuple(range(1, 417))),              # 208 张，无空白背面
    blank_split.FileEntry("simplex_60p.pdf", tuple(range(1, 61)), duplex=False)])  # 60 张，背面全空
check("★ 现场大单：268 张里 60 张背面空 = 22%",
      (_shot.sheets, _shot.blanks) == (268, 60) and int(round(_shot.percent)) == 22,
      str(_shot))
check("★ 比例 22% < 40%，但 60 张 ≥ 30 张 ⇒ 也拆",
      blank_split.should_split(_shot, 0.40) is True)
check("★ 张数阈值关掉（0）⇒ 只剩比例，22% < 40% 就不拆",
      blank_split.should_split(_shot, 0.40, 0) is False)
check("张数阈值边界：60 张 ≥ 60 ⇒ 拆；61 张 ⇒ 不拆",
      blank_split.should_split(_shot, 0.40, 60) is True
      and blank_split.should_split(_shot, 0.40, 61) is False)
check("比例阈值关掉（0）但张数阈值还在 ⇒ 仍按张数拆",
      blank_split.should_split(_shot, 0.0, 30) is True
      and blank_split.should_split(_shot, 0.0, 61) is False)
check("另一向：71% 达标时不受张数阈值影响（把张数调得再高也照拆）",
      blank_split.should_split(stat, 0.40, 999) is True)

# 只有一组时不拆（拆了也不会少打一张纸）
_simplex_only = blank_split.summarize([
    blank_split.FileEntry("a.docx", tuple(range(1, 6)), duplex=False),
    blank_split.FileEntry("b.docx", tuple(range(1, 4)), duplex=False)])
check("全单面 ⇒ 空白率 100% 但不拆",
      int(round(_simplex_only.percent)) == 100 and _simplex_only.splittable is False
      and blank_split.should_split(_simplex_only, 0.40) is False, str(_simplex_only))
_duplex_only = blank_split.summarize([
    blank_split.FileEntry("c.docx", tuple(range(1, 8))),
    blank_split.FileEntry("d.docx", tuple(range(1, 10)))])
check("全双面 ⇒ 可拆性 False（没有单面组）",
      _duplex_only.splittable is False
      and blank_split.should_split(_duplex_only, 0.10) is False, str(_duplex_only))

# 份数：张数/空白都跟着翻倍，比率不变
_multi = blank_split.summarize([
    blank_split.FileEntry("x.docx", tuple(range(1, 4)), copies=2),
    blank_split.FileEntry("y.docx", tuple(range(1, 6)), duplex=False, copies=2)])
check("份数 ×2 ⇒ 张数/空白都 ×2（比率不变）",
      (_multi.sheets, _multi.blanks) == (14, 12)
      and abs(_multi.ratio - 12.0 / 14.0) < 1e-9, str(_multi))

# 混排（整份双面、其中几页单面）：算进「双面组」，张数按段摊
_mixed = blank_split.summarize([
    blank_split.FileEntry("mix.docx", (1, 2, 3, 4, 5, 6, 7), simplex_pages=(1, 3))])
check("混排：7 页（1/3 单面）⇒ 5 张纸、3 张背面空",
      (_mixed.sheets, _mixed.blanks) == (5, 3), str(_mixed))
check("混排算「需要背面」的那一组", _mixed.duplex_labels == ("mix.docx",), str(_mixed))

check("单页双面文件不需要背面（与「1 页必单面」同一口径）",
      blank_split.FileEntry("one.docx", (1,)).needs_back_side is False)
check("threshold_for：人工 40% / 自动 60%",
      (blank_split.threshold_for(False), blank_split.threshold_for(True)) == (0.40, 0.60))
check("空输入不炸", blank_split.summarize([]).sheets == 0)


# ── 1b) 文案分机型（2026-11-23 用户要求：自动双面机型不该看到「翻纸 / 白走一趟」）──
print("\n=== 1b) 文案：人工翻纸 vs 自动双面 ===")
_desc = blank_split.describe(stat, 0.40)
check("★ describe 写明「空白页率」且带两个阈值（比例 或 张数）",
      "空白页率 71%" in _desc and "≥40%" in _desc and "张数 ≥30 张" in _desc, _desc)
check("机型短句：人工翻纸 / 自动双面",
      (blank_split.mode_label(True), blank_split.mode_label(False)) == ("人工翻纸", "自动双面"))
_how_man, _good_man, _cost_man = blank_split.split_copy(True)
_how_auto, _good_auto, _cost_auto = blank_split.split_copy(False)
_all_man = _how_man + _good_man + _cost_man
_all_auto = _how_auto + _good_auto + _cost_auto
check("人工翻纸：三段都在，且点明「白走第 2 趟」「还要翻一次纸」",
      "先打只需单面的那几个文件" in _how_man and "取走" in _how_man
      and "白走第 2 趟" in _good_man and "翻一次纸" in _cost_man, _all_man)
check("★ 自动双面：不提翻纸、不提「白走第 2 趟」，并明说不用翻纸",
      "不用翻纸" in _how_auto
      and "翻纸" not in _all_auto.replace("不用翻纸", "")
      and "白走" not in _all_auto, _all_auto)
check("★ 两种机型都不许说「省纸」（纸一张不多、一张不少）",
      all(("省纸" not in t and "省一整趟纸" not in t
           and "省一趟" not in t)
          for t in (_how_man, _good_man, _cost_man, _how_auto, _good_auto, _cost_auto)))
check("自动双面：代价里写清「纸一张不多、一张不少」", "一张不多" in _cost_auto, _cost_auto)
check("取纸提示分机型：人工翻纸说「翻一次纸」、自动双面说「不用翻纸」，都要点「已取走」",
      "翻一次纸" in blank_split.pickup_copy(True)
      and "不用翻纸" in blank_split.pickup_copy(False)
      and "已取走" in blank_split.pickup_copy(True)
      and "已取走" in blank_split.pickup_copy(False),
      blank_split.pickup_copy(False))

# 确认框第一行：百分比只许出现一次（2026-11-23 现场截图里 87% 重复了两次）
_hint = blank_split.describe(stat, 0.40)
_head = blank_split.ask_head(_hint, stat.percent, stat.sheets, stat.blanks)
check("★ 确认框第一行只出现一次百分比（现场截图里 87% 出现了两遍）",
      _head.count("71%") == 1 and _head.startswith("这一单共 38 张纸"), _head)
check("hint 为空时兜底拼一句（老调用方 / 测试桩）",
      blank_split.ask_head("", 87.0, 30, 26)
      == "这一单共 30 张纸，其中 26 张有一面是空白（空白页率 87%）。",
      blank_split.ask_head("", 87.0, 30, 26))
check("已经带「这一单」的 hint 不再重复加头",
      blank_split.ask_head("这一单共 1 张纸。", 0.0, 1, 0) == "这一单共 1 张纸。")


# ============================================================
# 2) 配置往返
# ============================================================
print("\n=== 2) printer_config：四个字段落盘/读回 ===")
cfg = PrinterConfig()
check("默认：先问 / 40% / 60% / 30 张",
      (cfg.blank_split_ask, cfg.blank_split_threshold_manual,
       cfg.blank_split_threshold_auto, cfg.blank_split_min_blanks_value())
      == (True, 0.40, 0.60, 30), str(cfg.blank_split_ask))
cfg.blank_split_ask = False
cfg.blank_split_threshold_manual = 0.55
cfg.blank_split_threshold_auto = 0.75
cfg.blank_split_min_blanks = 45
_back = PrinterConfig.from_dict(cfg.to_dict())
check("往返：四个字段一致",
      (_back.blank_split_ask, _back.blank_split_threshold_manual,
       _back.blank_split_threshold_auto, _back.blank_split_min_blanks_value())
      == (False, 0.55, 0.75, 45), str(_back.to_dict().get("blank_split_ask")))
check("按机型取阈值", (_back.blank_split_threshold(False), _back.blank_split_threshold(True))
      == (0.55, 0.75))
_cfg_old = PrinterConfig.from_dict({"blank_split_threshold_manual": 40,
                                    "blank_split_threshold_auto": 60})
check("老配置存百分数（40/60）⇒ 收敛成 0.40/0.60",
      (_cfg_old.blank_split_threshold(False), _cfg_old.blank_split_threshold(True))
      == (0.40, 0.60), str(_cfg_old.to_dict().get("blank_split_threshold_manual")))
check("老配置没有张数阈值 ⇒ 默认 30 张",
      _cfg_old.blank_split_min_blanks_value() == 30, str(_cfg_old.to_dict().get("blank_split_min_blanks")))
_cfg_bad = PrinterConfig.from_dict({"blank_split_threshold_manual": "abc",
                                    "blank_split_threshold_auto": -3,
                                    "blank_split_min_blanks": "abc",
                                    "blank_split_ask": "yes"})
check("坏值：阈值回落默认、开关按类型兜底",
      _cfg_bad.blank_split_threshold(False) == 0.40
      and _cfg_bad.blank_split_threshold(True) == 0.60
      and _cfg_bad.blank_split_min_blanks_value() == 30, str(_cfg_bad.to_dict()))
_cfg_zero = PrinterConfig.from_dict({"blank_split_min_blanks": 0})
check("张数阈值 0 ⇒ 保留为 0（关掉按张数触发）",
      _cfg_zero.blank_split_min_blanks_value() == 0, str(_cfg_zero.to_dict()))
_cfg_neg = PrinterConfig.from_dict({"blank_split_min_blanks": -5})
check("张数阈值负值 ⇒ 回落默认 30", _cfg_neg.blank_split_min_blanks_value() == 30)


# ============================================================
# 3) worker 判定
# ============================================================
print("\n=== 3) PrintWorker._blank_split_decision ===")


def make_job(path, duplex="on", copies=1, page_count=0, page_range="", name=""):
    return PrintJob(file_path=path, copies=copies, duplex=duplex,
                    duplex_mode="long-edge", page_range=page_range,
                    page_count=page_count, display_name=name or os.path.basename(path))


def rec(idx, job, path, copies=1):
    return {"idx": idx, "job": job, "path": path, "temp_pdf": None, "copies": copies,
            "dpi": 200, "ori": "portrait", "duplex": "on", "sides": 1, "key": ()}


def make_worker(interactive=False, ask=True, threshold=0.40, profile=MANUAL, stack=False,
                min_blanks=30):
    return gui.PrintWorker(jobs=[], printer_name="Fake Print", duplex_mode="long-edge",
                           keep_temp_pdf=False, render_dpi=200,
                           manual_duplex_profile=profile, stack_mode=stack,
                           blank_split_interactive=interactive, blank_split_ask=ask,
                           blank_split_threshold=threshold,
                           blank_split_min_blanks=min_blanks)


_SINGLE = rec(0, make_job(PDF25, duplex="off", page_count=25), PDF25)
_DUP = [rec(1, make_job(PDF7, page_count=7), PDF7),
        rec(2, make_job(PDF9, page_count=9), PDF9),
        rec(3, make_job(PDF8, page_count=8), PDF8)]

w = make_worker(interactive=False)
_logs_headless = []
w.log_message.connect(_logs_headless.append)
_dec = w._blank_split_decision([_SINGLE], [(r["idx"], r["job"], r["path"], None) for r in _DUP])
check("★ 无界面交互（无人值守/自动化调用）不拆 —— 机器前没人取纸，拆了只是把一单劈成两段",
      _dec is None, str(_dec))
check("无界面交互仍照实把空白页率写进日志，并说明为什么没拆",
      any("空白页率检查" in s for s in _logs_headless)
      and any("不拆单" in s for s in _logs_headless), str(_logs_headless))

w_stack = make_worker(interactive=True, stack=True)
check("★ 攒批模式不拆（整叠第 2 趟是一次打，拆了会打乱纸叠）",
      w_stack._blank_split_decision([_SINGLE], []) is None)

_bad = rec(9, make_job(os.path.join(_SANDBOX, "missing.pdf"), page_count=0), "")
check("★ 有文件读不出页数 ⇒ 宁可不拆",
      make_worker(interactive=True)._blank_split_decision([_bad], []) is None)

_w_high = make_worker(interactive=True, threshold=0.95)
_asked_high = []
_w_high.blank_split_ask.connect(lambda p: _asked_high.append(p))
check("未达阈值 ⇒ None，且根本不弹框（这里阈值 95%）",
      _w_high._blank_split_decision(
          [_SINGLE], [(r["idx"], r["job"], r["path"], None) for r in _DUP]) is None
      and _asked_high == [], str(_asked_high))

# 2026-12-31：比例不够但空白张数够多 ⇒ 同样触发（126 张里 50 张背面空 = 39.7% < 40%）
_CNT_SINGLE = rec(0, make_job(PDF25, duplex="off", copies=2, page_count=25), PDF25, copies=2)
_CNT_DUP = rec(1, make_job(PDF4, page_count=4, copies=38), PDF4, copies=38)
_w_cnt = make_worker(interactive=True, threshold=0.40, min_blanks=30)
_asked_cnt = []
_w_cnt.blank_split_ask.connect(
    lambda p: (_asked_cnt.append(p), _w_cnt.confirm_blank_split("split")))
_cnt_dec = _w_cnt._blank_split_decision([_CNT_SINGLE, _CNT_DUP], [])
_cnt_stat = _cnt_dec[2] if _cnt_dec else None
check("★ 50/126 = 39.7% < 40%：比例不够但 50 张 ≥ 30 张 ⇒ 照样问拆",
      _cnt_dec is not None and len(_asked_cnt) == 1
      and _cnt_stat is not None and (_cnt_stat.sheets, _cnt_stat.blanks) == (126, 50)
      and abs(_cnt_stat.ratio - 50.0 / 126.0) < 1e-9, str(_cnt_stat))
check("张数触发时确认框 payload 带当前张数阈值 30 与 50 张空白",
      bool(_asked_cnt) and _asked_cnt[0].get("min_blanks") == 30
      and _asked_cnt[0].get("blanks") == 50, str(_asked_cnt[:1]))
check("张数触发的 hint 说明两个阈值（比例 ≥40% 或张数 ≥30 张）",
      bool(_asked_cnt) and "张数 ≥30 张" in str(_asked_cnt[0].get("hint") or ""),
      str(_asked_cnt[0].get("hint") if _asked_cnt else ""))

_w_cnt_off = make_worker(interactive=True, threshold=0.40, min_blanks=0)
_asked_cnt_off = []
_w_cnt_off.blank_split_ask.connect(
    lambda p: (_asked_cnt_off.append(p), _w_cnt_off.confirm_blank_split("split")))
check("★ 张数阈值 0（关掉）⇒ 回到纯比例：39.7% < 40% 不触发、不弹框",
      _w_cnt_off._blank_split_decision([_CNT_SINGLE, _CNT_DUP], []) is None
      and _asked_cnt_off == [], str(_asked_cnt_off))

_w_cnt61 = make_worker(interactive=True, threshold=0.40, min_blanks=61)
_asked_cnt61 = []
_w_cnt61.blank_split_ask.connect(
    lambda p: (_asked_cnt61.append(p), _w_cnt61.confirm_blank_split("split")))
check("张数阈值 61（50 < 61）⇒ 比例 39.7% 不够、不触发",
      _w_cnt61._blank_split_decision([_CNT_SINGLE, _CNT_DUP], []) is None
      and _asked_cnt61 == [], str(_asked_cnt61))

# 询问回执：拆 / 仍一次打完 / 取消。Worker 的信号在主线程 emit ⇒ 直连槽当场执行，
# 所以这里同线程调用即可（真实运行是 QThread → 主线程，见第 4 段 processEvents 那组）。
def _decide_inline(worker, reply=None, remember=False):
    out = {}

    def _on_ask(payload):
        out["ask"] = payload
        if reply is not None:
            worker.confirm_blank_split(reply, remember=remember)

    worker.blank_split_ask.connect(_on_ask)
    out["dec"] = worker._blank_split_decision(
        [_SINGLE], [(r["idx"], r["job"], r["path"], None) for r in _DUP])
    return out


_out = _decide_inline(make_worker(interactive=True), reply="split", remember=True)
check("★ 询问后选「拆成两次」⇒ 拆",
      _out.get("dec") is not None and len(_out["dec"][0]) == 1,
      str(_out.get("dec") and _out["dec"][1]))
check("判定结果里的统计 = 38 张 / 27 空 / 25 张单面",
      _out.get("dec") is not None
      and (_out["dec"][2].sheets, _out["dec"][2].blanks, _out["dec"][2].simplex_sheets)
      == (38, 27, 25), str(_out.get("dec") and _out["dec"][2]))
check("询问 payload 带齐现场数字（38 张 / 71% / 1 单面 / 3 双面）",
      _out.get("ask") is not None
      and (_out["ask"]["sheets"], _out["ask"]["singles"], _out["ask"]["duplex"]) == (38, 1, 3)
      and int(round(_out["ask"]["percent"])) == 71, str(_out.get("ask")))
check("★ 询问 payload 带「本机要不要人翻纸」（手动档案 ⇒ True，确认框据此选文案）",
      _out.get("ask") is not None and _out["ask"].get("manual_duplex") is True,
      str(_out.get("ask")))
_out_auto = _decide_inline(make_worker(interactive=True, profile=AUTO), reply="split")
check("★ 自动双面档案 ⇒ 压根不弹框、直接不拆（Phase 3：收益改由列表按钮提前拿到）",
      _out_auto.get("ask") is None and _out_auto.get("dec") is None,
      str(_out_auto.get("ask")))

_out2 = _decide_inline(make_worker(interactive=True), reply="whole")
check("★ 询问后选「仍一次打完」⇒ 不拆（完全退回旧行为）",
      _out2.get("dec") is None, str(_out2.get("dec")))

# 只勾「以后不再问」不点拆 ⇒ 勾选本身不生效（记住的是"直接拆"，不是"这次也拆"）
_out3 = _decide_inline(make_worker(interactive=True), reply="whole", remember=True)
check("选「仍一次打完」+勾「不再问」⇒ 这一次仍打整单，且不让 worker 记住",
      _out3.get("dec") is None, str(_out3.get("dec")))

# 取消：弹框还没回执就点取消 ⇒ 立刻返回 None，不卡死
w_cancel = make_worker(interactive=True)


def _cancel_soon():
    time.sleep(0.4)
    w_cancel.cancel()


threading.Thread(target=_cancel_soon, daemon=True).start()
_t0 = time.time()
_cancel_dec = w_cancel._blank_split_decision(
    [_SINGLE], [(r["idx"], r["job"], r["path"], None) for r in _DUP])
check("★ 弹框期间点取消 ⇒ 判定立刻返回 None（不卡死）",
      _cancel_dec is None and (time.time() - _t0) < 5.0, f"{time.time() - _t0:.2f}s")

# 取纸回执
w_pick = make_worker(interactive=True)
w_pick._tray_sheets = 25
_clicks = []
w_pick.split_pickup.connect(lambda p: (_clicks.append(p), w_pick.confirm_split_pickup(True)))
_ok_pick = w_pick._wait_split_pickup(stat, 25, 1)
check("★ 取纸框回执「已取走」⇒ 放行且出纸槽台账扣掉这一叠",
      _ok_pick is True and w_pick._tray_sheets == 0 and _clicks
      and _clicks[0]["sheets"] == 25
      and _clicks[0].get("manual_duplex") is True,
      f"tray={w_pick._tray_sheets} {_clicks}")

w_keep = make_worker(interactive=True)
w_keep._tray_sheets = 25
w_keep.split_pickup.connect(lambda p: w_keep.confirm_split_pickup(False))
check("「还没取走」⇒ 照打，但台账不扣（后面翻纸文案会多算）",
      w_keep._wait_split_pickup(stat, 25, 1) is True and w_keep._tray_sheets == 25)

w_headless = make_worker(interactive=False)
check("无界面交互 ⇒ 不等取纸（日志说明一句就继续）",
      w_headless._wait_split_pickup(stat, 25, 1) is True)

# 出纸闸门：单面那叠**真的落进出纸槽**之前不弹「已打完」，否则操作员过去只剩三四张。
_orig_pending = gui.count_pending_print_jobs
_orig_wait = gui.wait_for_output
try:
    gui.count_pending_print_jobs = lambda *a, **k: -1
    _t0 = time.time()
    _skip = make_worker(interactive=True)._wait_split_output(25)
    _dt = time.time() - _t0
    check("★ 探测不了队列（-1）⇒ 不等，立刻返回（不凭空耗两分钟）",
          _skip.get("skipped") is True and _dt < 1.0, f"{_dt:.2f}s {_skip}")

    _calls = []
    gui.count_pending_print_jobs = lambda *a, **k: 2
    gui.wait_for_output = lambda *a, **k: (_calls.append(k), {"drained": True})[1]
    _waited = make_worker(interactive=True)._wait_split_output(25)
    check("★ 队列里还有活 ⇒ 走 wait_for_output 等排空（超时与手动双面同一个闸门）",
          _waited.get("drained") is True and len(_calls) == 1
          and _calls[0].get("timeout") == gui.QUEUE_GATE_TIMEOUT_SEC
          and _calls[0].get("pages") == 25, str(_calls))
    check("★ 等纸期间可被「取消」打断（cancel_check 必须递给 wait_for_output）",
          callable(_calls[0].get("cancel_check")), str(_calls))

    gui.count_pending_print_jobs = lambda *a, **k: 0
    _calls.clear()
    make_worker(interactive=True)._wait_split_output(25)
    check("队列已空 ⇒ 也走一遍 wait_for_output（等出纸余量，纸可能还在往外吐）",
          len(_calls) == 1, str(_calls))
finally:
    gui.count_pending_print_jobs = _orig_pending
    gui.wait_for_output = _orig_wait

# wait_for_output 的 cancel_check 本身（真函数，不桩）：取消时立刻返回、不睡余量
_t0 = time.time()
_res_cancel = pdf_printer.wait_for_output("Fake Print", pages=25, timeout=90.0,
                                          cancel_check=lambda: True)
_dt_cancel = time.time() - _t0
check("★ wait_for_output(取消) ⇒ 立刻返回、不睡出纸余量、不耗 timeout",
      _res_cancel.get("interrupted") is True and _res_cancel.get("margin_seconds") == 0.0
      and _dt_cancel < 2.0, f"{_dt_cancel:.2f}s {_res_cancel}")


# ============================================================
# 4) 端到端：run() 的顺序
# ============================================================
print("\n=== 4) run()：先单面 → 取走 → 再双面 ===")


def run_order(threshold=0.40, reply="split", pickup=True, jobs=None, profile=MANUAL):
    """跑一遍 worker.run()（打印全部打桩），返回事件时间线。"""
    events = []
    rec_log = {"finished": [], "stalled": [], "all_finished": [], "logs": []}
    jobs = jobs if jobs is not None else [
        make_job(PDF25, duplex="off", page_count=25),
        make_job(PDF7, page_count=7), make_job(PDF9, page_count=9),
        make_job(PDF8, page_count=8),
    ]
    w = gui.PrintWorker(jobs=jobs, printer_name="Fake Print", duplex_mode="long-edge",
                        keep_temp_pdf=False, render_dpi=200,
                        manual_duplex_profile=profile,
                        blank_split_interactive=True, blank_split_ask=True,
                        blank_split_threshold=threshold)
    orig = {n: getattr(gui, n) for n in
            ("print_pdf", "print_plan_pass", "wait_for_output", "get_converter",
             "count_pending_print_jobs")}
    orig_manual = gui.PrintWorker._print_manual_batch
    orig_pass1 = gui.PrintWorker._wait_pass1_output

    def _print_pdf(**kw):
        events.append(("print_pdf", _pdf_pages(kw.get("pdf_path", ""))))
        return True, "桩：一次提交"

    def _print_plan_pass(*a, **kw):
        _which = kw.get("which") or (a[3] if len(a) > 3 else "")
        events.append(("plan_pass", _which))
        return True, f"桩：第 {_which} 趟"

    def _manual(self_, items, rotate=None, base_offset=0, total_sides=0):
        events.append(("manual", len(items)))
        return True, "桩：手动双面批次打完", 0

    gui.print_pdf = _print_pdf
    gui.print_plan_pass = _print_plan_pass
    gui.wait_for_output = lambda *a, **kw: True
    gui.get_converter = lambda *a, **kw: None
    gui.count_pending_print_jobs = lambda *a, **kw: 0
    gui.PrintWorker._print_manual_batch = _manual
    gui.PrintWorker._wait_pass1_output = lambda *a, **kw: True

    w.job_finished.connect(lambda i, ok, msg: rec_log["finished"].append((i, ok, msg)))
    w.job_stalled.connect(lambda i, msg, r: rec_log["stalled"].append((i, msg)))
    w.all_finished.connect(lambda a, b: rec_log["all_finished"].append((a, b)))
    w.log_message.connect(rec_log["logs"].append)
    w.split_stage.connect(
        lambda p: rec_log.setdefault("stages", []).append(dict(p or {})))
    w.blank_split_ask.connect(
        lambda p: (events.append(("ask", p["singles"], p["duplex"])),
                   w.confirm_blank_split(reply)))
    w.split_pickup.connect(
        lambda p: (events.append(("pickup", p["sheets"])), w.confirm_split_pickup(pickup)))
    try:
        w.run()
    finally:
        for n, f in orig.items():
            setattr(gui, n, f)
        gui.PrintWorker._print_manual_batch = orig_manual
        gui.PrintWorker._wait_pass1_output = orig_pass1
    return events, rec_log, w


_ev, _rl, _w = run_order()
check("★ 顺序：先询问 → 打单面（25 张一份作业）→ 等取走 → 再打 3 个双面文件",
      _ev == [("ask", 1, 3), ("print_pdf", 25), ("pickup", 25), ("manual", 3)], str(_ev))
_stages = [s.get("stage") for s in _rl.get("stages", [])]
check("★ 拆单常驻窗阶段：先 printing_simplex（单面组打印中）→ 取走后 printing_rest",
      _stages == ["printing_simplex", "printing_rest"], str(_rl.get("stages")))
check("printing_simplex 带单面组实际张数（1 个文件 / 25 张）",
      bool(_rl.get("stages")) and _rl["stages"][0].get("mode") == "blank"
      and _rl["stages"][0].get("files") == 1 and _rl["stages"][0].get("sheets") == 25,
      str(_rl.get("stages", [None])[0]))
check("4 个任务全部回报成功（单面 1 + 双面 3）",
      len(_rl["finished"]) == 4 and all(ok for _i, ok, _m in _rl["finished"]),
      str(_rl["finished"]))
check("没有半成品（拆单路径不该产生 job_stalled）", _rl["stalled"] == [], str(_rl["stalled"]))
check("日志讲清楚为什么拆（含 ⇄ 与取走确认）",
      any("⇄ 拆成两次打印" in s for s in _rl["logs"])
      and any("单面那一叠已取走" in s for s in _rl["logs"]),
      [s for s in _rl["logs"] if "⇄" in s or "取走" in s])

_ev_whole, _rl_whole, _ = run_order(reply="whole")
check("★ 选「仍一次打完」⇒ 不分段：4 个文件一个批次（旧行为）",
      _ev_whole == [("ask", 1, 3), ("manual", 4)], str(_ev_whole))
check("选「仍一次打完」⇒ 常驻窗收到 aborted（收起窗口）",
      [s.get("stage") for s in _rl_whole.get("stages", [])] == ["aborted"],
      str(_rl_whole.get("stages")))
check("仍一次打完：4 个任务照样都成功",
      len(_rl_whole["finished"]) == 4 and all(ok for _i, ok, _m in _rl_whole["finished"]))

_ev_high, _, _ = run_order(threshold=0.95)
check("★ 未达阈值 ⇒ 根本不询问、整单一个批次",
      _ev_high == [("manual", 4)], str(_ev_high))

_ev_dup_only, _, _ = run_order(jobs=[make_job(PDF7, page_count=7),
                                     make_job(PDF9, page_count=9)])
check("全双面单 ⇒ 不询问、不拆（可拆性 False）",
      _ev_dup_only == [("manual", 2)], str(_ev_dup_only))


# ---- 真实线程模型：worker 在子线程里跑，弹框/回执走「主线程 processEvents」----
# 上面那组是主线程同线程调用（信号直连）；这里复现真实部署：worker 是 QThread，
# 信号排队送到主线程，模态框在主线程弹、操作员点击后才回执 —— 卡死/丢事件只在这种
# 模型下才会露出来。
def run_order_threaded(threshold=0.40, reply="split", pickup=True, timeout=20.0):
    events, done = [], {"fin": None}
    jobs = [make_job(PDF25, duplex="off", page_count=25),
            make_job(PDF7, page_count=7), make_job(PDF9, page_count=9),
            make_job(PDF8, page_count=8)]
    w = gui.PrintWorker(jobs=jobs, printer_name="Fake Print", duplex_mode="long-edge",
                        keep_temp_pdf=False, render_dpi=200,
                        manual_duplex_profile=MANUAL,
                        blank_split_interactive=True, blank_split_ask=True,
                        blank_split_threshold=threshold)
    orig = {n: getattr(gui, n) for n in
            ("print_pdf", "print_plan_pass", "wait_for_output", "get_converter",
             "count_pending_print_jobs")}
    orig_manual = gui.PrintWorker._print_manual_batch
    orig_pass1 = gui.PrintWorker._wait_pass1_output

    def _manual(self_, items, rotate=None, base_offset=0, total_sides=0):
        events.append(("manual", len(items)))
        return True, "桩：手动双面批次打完", 0

    gui.print_pdf = lambda **kw: (events.append(("print_pdf", _pdf_pages(kw.get("pdf_path", "")))),
                                  (True, "桩"))[1]
    gui.print_plan_pass = lambda *a, **kw: (True, "桩")
    gui.wait_for_output = lambda *a, **kw: True
    gui.get_converter = lambda *a, **kw: None
    gui.count_pending_print_jobs = lambda *a, **kw: 0
    gui.PrintWorker._print_manual_batch = _manual
    gui.PrintWorker._wait_pass1_output = lambda *a, **kw: True

    w.blank_split_ask.connect(
        lambda p: (events.append(("ask", p["singles"], p["duplex"])),
                   w.confirm_blank_split(reply)))
    w.split_pickup.connect(
        lambda p: (events.append(("pickup", p["sheets"])), w.confirm_split_pickup(pickup)))
    w.all_finished.connect(lambda a, b: done.__setitem__("fin", (a, b)))
    th = threading.Thread(target=w.run, daemon=True)
    th.start()
    deadline = time.time() + timeout
    while done["fin"] is None and time.time() < deadline:
        _app.processEvents()
        time.sleep(0.02)
    th.join(5.0)
    for n, f in orig.items():
        setattr(gui, n, f)
    gui.PrintWorker._print_manual_batch = orig_manual
    gui.PrintWorker._wait_pass1_output = orig_pass1
    return events, done


_ev_t, _done_t = run_order_threaded()
check("★ 真实线程模型（worker 子线程 + 主线程弹框）也按 询问→单面→取走→双面 的顺序走完",
      _ev_t == [("ask", 1, 3), ("print_pdf", 25), ("pickup", 25), ("manual", 3)],
      f"{_ev_t} / 收尾={_done_t['fin']}")
check("真实线程模型下 4 个任务全部成功收尾",
      _done_t["fin"] == (4, 0), str(_done_t["fin"]))

_ev_pick_later, _rl_later, _ = run_order(pickup=False)
check("「还没取走」⇒ 顺序照旧，只是台账不扣（日志提醒一句）",
      _ev_pick_later == [("ask", 1, 3), ("print_pdf", 25), ("pickup", 25), ("manual", 3)]
      and any("未取走" in s for s in _rl_later["logs"]), str(_ev_pick_later))

# 自动双面机型（2026-12-01 Phase 3 改口径）：**不再拆单** —— 它没有"翻纸"这回事，
# 拆开只买到「两叠分开」；"单面先出、先取走"改由列表底部的「单面文件优先打印」按钮
# 提前拿到（操作员主动排、可撤销）。所以这里既不询问也不等取纸，只按参数分段直打：
# 25 页单面一个作业 + 7+9+8=24 页双面（文件分界补 2 面）= 26 面一个作业。
_ev_auto, _rl_auto, _ = run_order(profile=AUTO)
check("★ 自动双面机型：不询问、不等取纸，只按参数分段打印",
      _ev_auto == [("print_pdf", 25), ("print_pdf", 26)], str(_ev_auto))
check("自动双面机型：4 个任务照样全部成功",
      len(_rl_auto["finished"]) == 4 and all(ok for _i, ok, _m in _rl_auto["finished"]),
      str(_rl_auto["finished"]))
_ev_auto_high, _, _ = run_order(profile=AUTO, threshold=0.95)
check("自动双面机型：阈值怎么调行为都一样（都不拆）",
      _ev_auto_high == [("print_pdf", 25), ("print_pdf", 26)], str(_ev_auto_high))


# ============================================================
# 4b) 对话框：构造参数 ↔ 现值（选项 → 空白页率拆单…）
# ============================================================
print("\n=== 4b) 对话框：构造参数 ↔ 现值 ===")


def _dlg(ask, th_manual, th_auto, auto=False, min_blanks=30):
    return gui.BlankSplitDialog(None, ask=ask, threshold_manual=th_manual,
                                threshold_auto=th_auto, auto_duplex=auto,
                                min_blanks=min_blanks)


_d1 = _dlg(True, 0.40, 0.60)
check("★ 构造时传 ask=True ⇒ 复选框就是勾上的（否则一按保存就把「先问我」悄悄关掉）",
      _d1.values()[0] is True, str(_d1.values()))
check("构造参数原样回到现值（0.40 / 0.60 / 30 张）",
      _d1.values() == (True, 0.40, 0.60, 30), str(_d1.values()))

_d2 = _dlg(False, 0.55, 0.70, auto=True, min_blanks=45)
check("ask=False 与自定义阈值同样原样往返",
      _d2.values() == (False, 0.55, 0.70, 45), str(_d2.values()))

_d2._on_reset()
check("「恢复默认」回到 40% / 60% / 30 张 且重新勾上「先问我」",
      _d2.values() == (True, 0.40, 0.60, 30), str(_d2.values()))

_d3 = _dlg(True, 0.40, 0.60)
_d3._th_manual.setValue(100)
check("阈值输入框上限 100% 归一成 1.0", _d3.values()[1] == 1.0, str(_d3.values()))
_d3._min_blanks.setValue(0)
check("★ 张数输入框可设 0（= 关掉按张数触发）", _d3.values()[3] == 0, str(_d3.values()))
_d3._min_blanks.setValue(5000)
check("张数输入框上限 999 张", _d3.values()[3] == 999, str(_d3.values()))
_d4_auto = _dlg(True, 0.4, 0.6, auto=True)
_d4_man = _dlg(True, 0.4, 0.6, auto=False)
check("对话框说明随机型变（自动双面机型说「生效的是自动双面这一个阈值」）",
      "自动双面机型" in _d4_auto._note.text()
      and "手动翻纸" in _d4_man._note.text())
check("★ 说明里写明张数阈值（≥30 张也算达到）",
      "30 张" in _d4_man._note.text() and "30 张" in _d4_auto._note.text(),
      _d4_man._note.text())

for _d in (_d1, _d2, _d3, _d4_auto, _d4_man):
    _d.deleteLater()

# ============================================================
# 4c) 底部「空白页率」常显（2026-11-23 用户要求：不点开始打印也能看见）
# ============================================================
print("\n=== 4c) 底部「空白页率」常显 ===")


class _RateWin:
    """只借 `_blank_rate_stat` / `_update_blank_rate` 两个真方法，不建整个主窗口。

    这两个方法只碰 `_config` / `_printer_profile()` / `_get_current_jobs()` / 那个 QLabel，
    所以拿一个带这四样的假宿主就能跑真实现（与 verify_print_queue 的 Host 同一手法）。
    """

    _blank_rate_stat = gui.MainWindow._blank_rate_stat
    _update_blank_rate = gui.MainWindow._update_blank_rate
    # 2026-12-01（Phase 3）：_blank_rate_stat 内部改成逐任务调 _job_blank_entry（好在别处
    # 复用同一个口径），借真实方法的桩必须把被调方法一起借过来，否则 AttributeError。
    _job_blank_entry = gui.MainWindow._job_blank_entry

    def __init__(self, jobs, profile=None):
        self._jobs_list = list(jobs)
        self._profile = profile or gui.PrinterProfile()
        self._config = gui.PrinterConfig()
        self._blank_rate_label = gui.QLabel("")

    def _get_current_jobs(self):
        return list(self._jobs_list)

    def _printer_profile(self):
        return self._profile


def _job(pages, duplex="off", copies=1, name=""):
    return gui.PrintJob(file_path=(name or f"f{pages}{duplex}.pdf"), page_count=pages,
                        duplex=duplex, copies=copies, display_name=name or "")


# 截图 m01286 那一单的两行：25 页单面 + 9 页双面
# 摊纸：25 张（每张背面空）+ 5 张（末张背面空）= 30 张 / 26 张背面空 = 86.7%
_w1 = _RateWin([_job(25, "off", name="方块消消乐课程设计报告.docx"),
                _job(9, "on", name="37-拓奕乐-组合数据类型-字符串.docx")])
_w1._update_blank_rate()
_t1 = _w1._blank_rate_label.text()
_s1 = _w1._blank_rate_stat(_w1._get_current_jobs())
check("★ 25 页单面 + 9 页双面 ⇒ 30 张 / 26 张背面空", _s1.sheets == 30 and _s1.blanks == 26,
      str(_s1))
check("★ 常显文案里的比例与两张数一致（87% / 30 / 26）",
      "87%" in _t1 and "30" in _t1 and "26" in _t1, _t1)
check("★ 标签显示出来（不是 isHidden）", not _w1._blank_rate_label.isHidden(), _t1)

# 阈值调高到 95% ⇒ 仍然显示这个数，但「建议拆」标记会消失（文案必须真的变）
_w1._config.blank_split_threshold_manual = 0.95
_w1._update_blank_rate()
_t2 = _w1._blank_rate_label.text()
check("★ 阈值调高后文案变了、比例还在（只去掉建议，不改数）",
      _t2 != _t1 and "87%" in _t2, _t2)
check("调高阈值不影响摊纸本身", _s1.sheets == 30 and _s1.blanks == 26, str(_s1))

# 全是单面文件：背面全空，但拆单没意义（没有双面组）⇒ 显示 100% 但不建议拆
_w2 = _RateWin([_job(10, "off")])
_w2._update_blank_rate()
_s2 = _w2._blank_rate_stat(_w2._get_current_jobs())
_t3 = _w2._blank_rate_label.text()
check("全单面 ⇒ 10 张里 10 张背面空（100%）", _s2.sheets == 10 and _s2.blanks == 10
      and "100%" in _t3, _t3)
check("全单面不可拆（只一侧有文件）", _s2.splittable is False, str(_s2))

# 全是双面文件：只有末张背面空 ⇒ 占比很低，照实显示
_w3 = _RateWin([_job(9, "on")])
_w3._update_blank_rate()
_s3 = _w3._blank_rate_stat(_w3._get_current_jobs())
_t4 = _w3._blank_rate_label.text()
check("全双面 9 页 ⇒ 5 张里 1 张背面空（20%）", _s3.sheets == 5 and _s3.blanks == 1
      and "20%" in _t4, _t4)

# 页数未知（还没解析完）⇒ 不参与估算，没有数就整块隐藏
_w4 = _RateWin([_job(0, "on")])
_w4._update_blank_rate()
check("页数未知时不瞎算：标签隐藏且无文案", _w4._blank_rate_label.isHidden()
      and _w4._blank_rate_label.text() == "", _w4._blank_rate_label.text())

# 份数 ×2 也要算进去（7 页单面 × 2 份 = 14 张全背面空）
_w5 = _RateWin([_job(7, "off", copies=2)])
_w5._update_blank_rate()
_s5 = _w5._blank_rate_stat(_w5._get_current_jobs())
check("份数 ×2 计入张数（14 张 / 14 张背面空）", _s5.sheets == 14 and _s5.blanks == 14,
      str(_s5))

# ★ 2026-12-31 截图那一单：268 张里 60 张背面空 = 22%，比例不够但张数够多 ⇒ 仍建议拆
_w6 = _RateWin([_job(416, "on"), _job(60, "off")])
_w6._update_blank_rate()
_t6 = _w6._blank_rate_label.text()
_s6 = _w6._blank_rate_stat(_w6._get_current_jobs())
_t6_suggests = "建议拆单" in _t6
check("★ 268 张里 60 张背面空（22%）：比例没到 40%，但 60 ≥ 30 张 ⇒ 仍「建议拆单」",
      _s6.sheets == 268 and _s6.blanks == 60 and "22%" in _t6
      and "268" in _t6 and "60" in _t6
      and _t6.startswith("⚠ ") and _t6_suggests, _t6)
check("tooltip 写明两个阈值（人工翻纸 ≥40% 或 空白页 ≥30 张）",
      "≥40%" in _w6._blank_rate_label.toolTip()
      and "≥30 张" in _w6._blank_rate_label.toolTip(),
      _w6._blank_rate_label.toolTip())
_w6._config.blank_split_min_blanks = 0
_w6._update_blank_rate()
_t6_off = _w6._blank_rate_label.text()
_t6_off_suggests = "建议拆单" in _t6_off
check("★ 张数阈值设 0 ⇒ 只按比例，22% < 40% 不再建议拆单",
      not _t6_off_suggests, _t6_off)
_w6._config.blank_split_min_blanks = 61
_w6._update_blank_rate()
_t6_61 = _w6._blank_rate_label.text()
_t6_61_suggests = "建议拆单" in _t6_61
check("张数阈值 61 张（60 < 61）且比例 22% < 40% ⇒ 不建议拆单",
      not _t6_61_suggests, _t6_61)

for _w in (_w1, _w2, _w3, _w4, _w5, _w6):
    _w._blank_rate_label.deleteLater()

# ============================================================
# 5) 静态检查
# ============================================================
print("\n=== 5) 静态检查（接线齐全 / 只有一处口径）===")
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from _source_loader import read_gui_tree_text  # noqa: E402
gui_src = read_gui_tree_text()
with open(os.path.join(LOCAL_TOOL, "blank_split.py"), encoding="utf-8") as f:
    bs_src = f.read()
with open(os.path.join(LOCAL_TOOL, "printer_config.py"), encoding="utf-8") as f:
    cfg_src = f.read()

for _name, _needle in [
    ("worker 信号 blank_split_ask", "blank_split_ask = Signal(object)"),
    ("worker 信号 split_pickup", "split_pickup = Signal(object)"),
    ("回执 confirm_blank_split", "def confirm_blank_split("),
    ("回执 confirm_split_pickup", "def confirm_split_pickup("),
    ("判定 _blank_split_decision", "def _blank_split_decision("),
    ("等取纸 _wait_split_pickup", "def _wait_split_pickup("),
    ("等出纸 _wait_split_output", "def _wait_split_output("),
    ("机型判据 _manual_flip_machine", "def _manual_flip_machine("),
    ("取纸前先等队列排空", "self._wait_split_output(sheets)"),
    ("分组打印 _print_grouped", "def _print_grouped("),
    ("主线程 _on_blank_split_ask", "def _on_blank_split_ask("),
    ("主线程 _on_split_pickup", "def _on_split_pickup("),
    ("设置项 _on_blank_split_options", "def _on_blank_split_options("),
    ("保存助手 _apply_blank_split", "def _apply_blank_split("),
    ("对话框 BlankSplitDialog", "class BlankSplitDialog(QDialog)"),
    ("设置页 BlankSplitPage", "class BlankSplitPage("),
    ("设置窗口 SettingsWindow", "class SettingsWindow(QDialog)"),
    ("启动时按 interactive 传拆单交互", "blank_split_interactive=bool(interactive)"),
    ("启动时按 interactive 传大作业分块交互", "big_job_interactive=bool(interactive)"),
    ("信号已接线", "worker.blank_split_ask.connect("),
    ("取纸信号已接线", "worker.split_pickup.connect("),
    ("阶段信号已接线", "worker.split_stage.connect(self._on_split_stage)"),
    ("主线程拆单阶段处理 _on_split_stage", "def _on_split_stage("),
    ("拆单常驻窗 SplitPrintDialog", "class SplitPrintDialog(QDialog)"),
]:
    check(f"gui.py 有：{_name}", _needle in gui_src
          or _needle in gui_src.replace("_GUI.", ""))

# 静态锚点只用 ASCII 标识符/代码行：拿中文文案当契约会让"改一句提示"变成假失败
# （verify_guard_quality 的 A1/A2 棘轮就是为此而设，别把计数推上去）。
check("拆单块排在整单并批之前（否则单面文件已被搬进 deferred）",
      gui_src.index("_blank_split_decision(pending, deferred)")
      < gui_src.index("moved = [rec for rec in pending if self._can_join_manual_batch(rec)]"))
check("配置四个字段落盘", "blank_split_ask" in cfg_src
      and "blank_split_threshold_manual" in cfg_src
      and "blank_split_threshold_auto" in cfg_src
      and "blank_split_min_blanks" in cfg_src)
check("★ 接线：worker 构造时传 blank_split_min_blanks",
      "blank_split_min_blanks=" in gui_src)
check("blank_split.py 不 import 打印栈（纯逻辑，可单测）",
      "pdf_printer" not in bs_src.split('"""')[2])
check("空白页率只在 blank_split.py 算（GUI 里没有第二套除法）",
      "blank_slots_first + plan.blank_slots_second" not in gui_src)
check("对话框阈值用百分数输入（1~100）", "setRange(1, 100)" in gui_src)
check("对话框张数阈值输入（0~999 张，0 = 关掉）", "setRange(0, 999)" in gui_src)
# 2026-11-23 用户当场指出：拆单不省纸（空白背面拆不拆都在）。GUI 与 blank_split 都不许
# 再把"省纸/省一整趟纸"写进用户能看到的文案。
def _claims_saving(text: str) -> bool:
    """文案里有没有"拆单能省"的错口径（「不省纸」「纸不省」这种否定说法不算）。"""
    for _neg in ("不省纸", "不省一趟", "不省一整趟纸", "纸不省"):
        text = text.replace(_neg, "")
    return any(_bad in text for _bad in ("省一整趟纸", "省纸", "省一趟"))


def _user_facing_literals(source: str, names) -> list:
    """扫 gui.py 里**用户能看到**的字符串字面量（跳过 docstring / 注释）。

    只扫空白页率这三处：确认框 `_on_blank_split_ask`、取纸框 `_on_split_pickup`、
    设置框 `BlankSplitDialog`。整份文件里别处的"省纸"（比如"内容顶齐更省纸"、
    压空白槽位的注释）与拆单无关，不能一起判死 —— 这也是静态锚点只用 ASCII 标识符的
    同一条理由：拿中文文案当契约会让无关改动变成假失败。
    """
    import ast as _ast
    tree = _ast.parse(source)
    docs = set()
    for _n in _ast.walk(tree):
        if isinstance(_n, (_ast.Module, _ast.ClassDef, _ast.FunctionDef,
                           _ast.AsyncFunctionDef)) and _n.body:
            if isinstance(_n.body[0], _ast.Expr) and isinstance(_n.body[0].value, _ast.Constant) \
                    and isinstance(_n.body[0].value.value, str):
                docs.add(id(_n.body[0].value))
    out = []

    def _walk(node, inside):
        if isinstance(node, (_ast.ClassDef, _ast.FunctionDef, _ast.AsyncFunctionDef)):
            inside = inside or node.name in names
        if isinstance(node, _ast.Constant) and isinstance(node.value, str) \
                and inside and id(node) not in docs:
            out.append(node.value)
        for _ch in _ast.iter_child_nodes(node):
            _walk(_ch, inside)

    _walk(tree, False)
    return out


_SPLIT_LITS = _user_facing_literals(
    gui_src, ("_on_blank_split_ask", "_on_split_pickup", "BlankSplitDialog",
              "BlankSplitPage"))
check("★ 拆单三处界面文案里没有「省纸 / 省一趟」的错口径",
      len(_SPLIT_LITS) >= 8 and not any(_claims_saving(t) for t in _SPLIT_LITS),
      [t[:40] for t in _SPLIT_LITS if _claims_saving(t)])


print()
print("=" * 60)
print("全部通过" if ok_all else "有失败项")
sys.exit(0 if ok_all else 1)
