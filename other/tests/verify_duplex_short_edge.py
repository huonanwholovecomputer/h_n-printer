# -*- coding: utf-8 -*-
"""验收脚本 · 双面短边（short-edge）链路复核（2026-11 用户需求 4）

用户问：「移动端下单的需短边翻转的文件，在已知 PDF 和未转换 PDF 时双面配置是否正确？
比如短边翻转的双面 Word 文档，未转 PDF 就提交订单，传到本地打印工具之后，
双面的配置会进一步确认或纠正吗？」

链路事实（本脚本逐条钉住，改坏了就红）：

  ① 移动端/后端**没有**短边选项：`CloudTask` 只有 `duplex: "on"|"off"`，
     `__slots__` 里没有 duplex_mode ⇒ 短边/长边只可能由**本地按页面方向推导**。
  ② 推导只有一个入口：`MainWindow._duplex_mode_for_orientation()`
     （landscape → short-edge，其余 → long-edge），云端落单与本地加文件都调它。
  ③ 已知 PDF：落地时 `get_pdf_info()` 已有真实方向 ⇒ 一落地就推导正确。
  ④ 未转 Word（`.doc` 方向完全未知 / `.docx` 只有 XML 粗判）：先按 guess 落地
     （`.doc` → long-edge），**转换完成后必须按真实方向复核纠正**
     （`_on_convert_finished` 的「翻转轴复核」块）。
  ⑤ 操作员在编辑面板**显式**选过的长/短边不许被复核覆盖。
  ⑥ 1 页硬闸门优先：单页双面请求 → duplex=off（`_effective_duplex` / 单页归一化）。
  ⑦ 多文件同单方向不一致：逐文件各自推导，打印侧逐面生效（`rotate_second_for`
     长边补偿第 2 趟 180°、短边不补偿）。
  ⑧ 「默认任务参数 → 双面模式」是三态（自动/长边/短边），且旧版整份落盘的
     `"long-edge"` 必须被一次性迁移清成「自动」—— 否则它把方向推导永久短路，
     横向文件也会落成长边翻转（2026-12-02 现场）。

    python tests/verify_duplex_short_edge.py     # exit 0 = 全绿
"""
import io
import os
import sys
import tempfile

sys.stdout = io.TextIOWrapper(sys.stdout.buffer, encoding="utf-8", errors="replace",
                              line_buffering=True)

REPO = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
LOCAL_TOOL = os.path.join(REPO, "local_print_tool")

_SANDBOX = tempfile.mkdtemp(prefix="hn_short_edge_")
os.environ["APPDATA"] = _SANDBOX
os.environ.setdefault("QT_QPA_PLATFORM", "offscreen")
sys.path.insert(0, LOCAL_TOOL)
os.chdir(LOCAL_TOOL)

from PySide6.QtWidgets import QApplication  # noqa: E402

_app = QApplication.instance() or QApplication([])

import cloud_client  # noqa: E402
import gui  # noqa: E402
import manual_duplex  # noqa: E402
import paths  # noqa: E402
from printer_config import PrintJob, PrinterProfile  # noqa: E402

ok_all = True


def check(name, cond, detail=""):
    global ok_all
    if not cond:
        ok_all = False
    print(f"[{'PASS' if cond else 'FAIL'}] {name}" + (f"  -- {detail}" if detail else ""))


MANUAL = PrinterProfile(auto_duplex=False, capability_source="manual", manual_duplex=True,
                        first="odd", reverse_second=True, second_rotate_180=True,
                        stack_capacity=90, stack_warn_after_sec=1800)

print("=" * 60)
print("① 协议事实：短边/长边不是移动端传下来的，只能由本地按方向推导")
t = cloud_client.CloudTask({"task_id": 1, "file_name": "a.docx", "options": {"duplex": "on"}})
check("CloudTask 只有 duplex=on/off（没有短边/长边）", t.duplex == "on")
check("★ CloudTask.__slots__ 里没有 duplex_mode（移动端没这个字段）",
      "duplex_mode" not in cloud_client.CloudTask.__slots__,
      list(cloud_client.CloudTask.__slots__))
slots = cloud_client.CloudTask.__slots__
check("★ 也没有任何 short/long-edge 字段",
      not any("edge" in s for s in slots), [s for s in slots if "edge" in s])

print()
print("② 唯一推导入口：_duplex_mode_for_orientation")
m = gui.MainWindow._duplex_mode_for_orientation
check("landscape → short-edge（短边翻）", m("landscape") == "short-edge")
check("portrait → long-edge（长边翻）", m("portrait") == "long-edge")
check("方向未知 \"\" → long-edge（保守，与历史一致）", m("") == "long-edge")
check("mixed → long-edge（不猜）", m("mixed") == "long-edge")
check("None / 大小写 / 空格都归一", m(None) == "long-edge" and m(" LANDSCAPE ") == "short-edge")

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from _source_loader import read_gui_tree_text  # noqa: E402
gui_src = read_gui_tree_text().replace("_GUI.", "")
# 本地加文件那条在 PrintJob(...) 里写成了「配置值 or 推导」，云端那条是直接赋值；
# 两种写法都算同一个入口，判据仍是「恰好 2 处推导」（多一处 = 又有人手写一套）。
_m_derive = (gui_src.count("duplex_mode = self._duplex_mode_for_orientation(orientation)")
             + gui_src.count("or self._duplex_mode_for_orientation(orientation)"))
check("★ 云端落单 + 本地加文件都走同一个入口（调用点恰好 2 处）",
      _m_derive == 2,
      _m_derive)
check("★ 旧的三元表达式已绝迹（不许再各处手写一套）",
      'duplex_mode = "short-edge" if orientation == "landscape" else "long-edge"' not in gui_src)
check("★ 「翻转轴复核」块在 PDF 到手后的公共收尾里（真转换 / 缓存命中共用一份）",
      "翻转轴复核" in gui_src
      and "_auto_before = self._duplex_mode_for_orientation(old_orientation)" in gui_src
      # 2026-12-05：收尾抽成 _settle_pdf_ready，_on_convert_finished 只负责传旧方向进去
      and "def _settle_pdf_ready(" in gui_src
      and "old_orientation=_old_orientation" in gui_src)

print()
print("③ 已知 PDF / 已转好的文件：落地时方向已知 ⇒ 一落地就正确")
win = gui.MainWindow(config_path=paths.config_path())
win._config.printer_name = "Fake Print"
win._config.printer_profiles["Fake Print"] = MANUAL
win._config.keep_temp_pdf = False
logs = []
win._log = lambda msg, *a, **k: logs.append(str(msg))
win._detect_blank_tail = lambda pdf: 0        # 不读真 PDF（本脚本只验双面字段）


def _pdf(name, pages=2):
    from reportlab.lib.pagesizes import A4, landscape
    from reportlab.pdfgen import canvas
    path = os.path.join(_SANDBOX, name)
    c = canvas.Canvas(path, pagesize=A4)
    for i in range(pages):
        c.drawString(72, 760, f"{name} p{i + 1}")
        c.showPage()
    c.save()
    path_ls = os.path.join(_SANDBOX, "ls_" + name)
    c = canvas.Canvas(path_ls, pagesize=landscape(A4))
    for i in range(pages):
        c.drawString(72, 560, f"{name} p{i + 1}")
        c.showPage()
    c.save()
    return path, path_ls


PDF_PORTRAIT, PDF_LANDSCAPE = _pdf("word_doc.pdf", 4)


def _add_job(path, **kw):
    job = PrintJob(file_path=path, copies=1, **kw)
    win._tab_jobs("").append(job)
    return job


def _row(job):
    return win._tab_jobs("").index(job)


# 已知 PDF：方向已由 get_pdf_info 得出 → 直接写进 job
job = _add_job(PDF_LANDSCAPE, duplex="on",
               duplex_mode=gui.MainWindow._duplex_mode_for_orientation("landscape"),
               page_count=4, orientation="landscape")
check("已知 PDF（横向）：落地就是 short-edge", job.duplex_mode == "short-edge", job.duplex_mode)

print()
print("④ 未转 Word 落地（.doc 方向未知、page_count=0）→ 转换完成后必须纠正")
# 场景 A：竖版 Word 未转 PDF 就下单，落地时方向未知 → 先猜 long-edge
jobA = _add_job(os.path.join(_SANDBOX, "vertical.doc"), duplex="on",
                duplex_mode=gui.MainWindow._duplex_mode_for_orientation(""),
                page_count=0, orientation="")
check("未转 .doc：落地时按未知方向先猜 long-edge", jobA.duplex_mode == "long-edge", jobA.duplex_mode)

logs.clear()
win._on_convert_finished(_row(jobA), jobA.file_path, PDF_PORTRAIT, 4, "portrait")
check("A 竖版：复核后保持 long-edge", jobA.duplex_mode == "long-edge", jobA.duplex_mode)
check("A 竖版：方向与页数已回写", jobA.orientation == "portrait" and jobA.page_count == 4)

# 场景 B：横版 Word 未转 PDF 就下单（这就是用户问的那单）→ 落地猜 long-edge，转换后必须改 short-edge
jobB = _add_job(os.path.join(_SANDBOX, "horizontal.doc"), duplex="on",
                duplex_mode=gui.MainWindow._duplex_mode_for_orientation(""),
                page_count=0, orientation="")
check("未转 .doc：横版落地时也只能先猜 long-edge", jobB.duplex_mode == "long-edge", jobB.duplex_mode)
logs.clear()
win._on_convert_finished(_row(jobB), jobB.file_path, PDF_LANDSCAPE, 4, "landscape")
check("★ B 横版：转换完成后纠正为 short-edge", jobB.duplex_mode == "short-edge", jobB.duplex_mode)
check("★ B 横版：日志说清「实际是横版 → 翻转轴改为短边」",
      any("实际是横版" in s and "短边" in s for s in logs), logs)
check("B 横版：duplex 仍是双面（没被误关）", jobB.duplex == "on", jobB.duplex)

# 场景 C：.docx 的 XML 粗判猜错（猜横、实际竖）→ 也要改回 long-edge
jobC = _add_job(os.path.join(_SANDBOX, "guess_landscape.docx"), duplex="on",
                duplex_mode=gui.MainWindow._duplex_mode_for_orientation("landscape"),
                page_count=0, orientation="landscape")
logs.clear()
win._on_convert_finished(_row(jobC), jobC.file_path, PDF_PORTRAIT, 3, "portrait")
check("★ C 粗判猜横、实际竖：改回 long-edge", jobC.duplex_mode == "long-edge", jobC.duplex_mode)
check("C：日志说清「实际是竖版 → 长边」",
      any("实际是竖版" in s and "长边" in s for s in logs), logs)

# 场景 D：操作员显式选过的短边不许被复核覆盖
jobD = _add_job(os.path.join(_SANDBOX, "explicit.doc"), duplex="on",
                duplex_mode="short-edge",      # 显式 = 与自动推导值（long-edge）不同
                page_count=0, orientation="")
logs.clear()
win._on_convert_finished(_row(jobD), jobD.file_path, PDF_PORTRAIT, 6, "portrait")
check("★ D 操作员显式选短边：竖版转换完成也不许改回长边",
      jobD.duplex_mode == "short-edge", jobD.duplex_mode)
check("D：没有任何「翻转轴改为」日志", not any("翻转轴改为" in s for s in logs), logs)

# 场景 E：1 页硬闸门优先（1 页双面 → 单面），且不因复核把 duplex 又打开
jobE = _add_job(os.path.join(_SANDBOX, "one_page.doc"), duplex="on",
                duplex_mode=gui.MainWindow._duplex_mode_for_orientation(""),
                page_count=0, orientation="")
logs.clear()
win._on_convert_finished(_row(jobE), jobE.file_path, PDF_LANDSCAPE, 1, "landscape")
check("★ E 单页：duplex 强制改 off（单页硬闸门）", jobE.duplex == "off", jobE.duplex)
check("E 单页：日志说明「实际只打 1 页 → 自动改为单面」",
      any("自动改为单面" in s for s in logs), logs)

print()
print("⑤ 打印侧闸门：页数未知(0) 不当作 1 页，1 页一定单面")
w = gui.PrintWorker([], "Fake Print", "long-edge", False)   # 只借方法，不启动线程
check("_effective_duplex：page_count=0（未分析）请求双面 → 仍是 on",
      w._effective_duplex(PrintJob(file_path="x.doc", duplex="on", page_count=0), 0) == "on")
check("_effective_duplex：1 页请求双面 → 强制 off",
      w._effective_duplex(PrintJob(file_path="x.doc", duplex="on", page_count=1), 1) == "off")
check("_effective_duplex：单面请求 → off",
      w._effective_duplex(PrintJob(file_path="x.doc", duplex="off", page_count=4), 4) == "off")

print()
print("⑥ 多文件同单、方向不一致：逐文件各自推导，打印侧逐面生效")
# 前面几次 _on_convert_finished 都调了 _save_config()，它会把 printer_name 从真实下拉框
# 读回去（变回「系统默认打印机」）→ 这里先复位，才验得到手动双面的准入闸门。
win._config.printer_name = "Fake Print"
win._config.printer_profiles["Fake Print"] = MANUAL
jobP = _add_job(PDF_PORTRAIT, duplex="on",
                duplex_mode=gui.MainWindow._duplex_mode_for_orientation("portrait"),
                page_count=4, orientation="portrait")
jobL = _add_job(PDF_LANDSCAPE, duplex="on",
                duplex_mode=gui.MainWindow._duplex_mode_for_orientation("landscape"),
                page_count=4, orientation="landscape")
check("同单两文件：竖版 long-edge / 横版 short-edge 并存",
      jobP.duplex_mode == "long-edge" and jobL.duplex_mode == "short-edge",
      (jobP.duplex_mode, jobL.duplex_mode))
check("两单都要走手动双面（方向不同不影响准入）",
      win._uses_manual_duplex_job(jobP) and win._uses_manual_duplex_job(jobL))
check("第 2 趟方向逐面生效：长边补偿 180°、短边不补偿",
      manual_duplex.rotate_second_for(True, jobP.duplex_mode) is True
      and manual_duplex.rotate_second_for(True, jobL.duplex_mode) is False,
      (manual_duplex.rotate_second_for(True, jobP.duplex_mode),
       manual_duplex.rotate_second_for(True, jobL.duplex_mode)))
check("_rotate_for_job 与 manual_duplex 同口径",
      win._rotate_for_job(jobP) is True and win._rotate_for_job(jobL) is False,
      (win._rotate_for_job(jobP), win._rotate_for_job(jobL)))

print()
print("⑧ 「默认任务参数 → 双面模式」三态 + 旧配置一次性迁移（2026-12-02 现场）")
import json as _json  # noqa: E402

from printer_config import DEFAULT_TASK_OPTIONS as _DTO  # noqa: E402
from printer_config import PrinterConfig  # noqa: E402
from printer_config import normalize_task_options as _norm  # noqa: E402

check("★ 出厂默认 = 自动（空串），不再是长边", _DTO["duplex_mode"] == "", _DTO["duplex_mode"])
check("归一化：空串保留为「自动」", _norm({})["duplex_mode"] == "")
check("归一化：显式长边/短边都保留",
      _norm({"duplex_mode": "long-edge"})["duplex_mode"] == "long-edge"
      and _norm({"duplex_mode": "short-edge"})["duplex_mode"] == "short-edge")
check("★ 归一化：手改坏的值回落成「自动」（绝不猜一种翻转轴）",
      _norm({"duplex_mode": "bogus"})["duplex_mode"] == "",
      _norm({"duplex_mode": "bogus"})["duplex_mode"])

_dlg = gui.DefaultTaskOptionsDialog(options=dict(_DTO))
check("默认任务参数对话框：双面模式三选一", _dlg._duplex_mode.count() == 3,
      _dlg._duplex_mode.count())
check("默认任务参数对话框：「自动」默认选中（索引 0）", _dlg._duplex_mode.currentIndex() == 0)
_map = {}
for _i in (0, 1, 2):
    _dlg._duplex_mode.setCurrentIndex(_i)
    _map[_i] = _dlg.values()["duplex_mode"]
check("★ 三态写回：0 → 自动(空串) / 1 → 长边 / 2 → 短边",
      _map == {0: "", 1: "long-edge", 2: "short-edge"}, _map)
_dlg_short = gui.DefaultTaskOptionsDialog(options={**_DTO, "duplex_mode": "short-edge"})
check("旧配置里的短边仍显示成短边（不会被当成自动）",
      _dlg_short._duplex_mode.currentIndex() == 2)
_dlg_long = gui.DefaultTaskOptionsDialog(options={**_DTO, "duplex_mode": "long-edge"})
check("旧配置里的长边照样显示成长边（显示不撒谎）",
      _dlg_long._duplex_mode.currentIndex() == 1)

# ── 真配置迁移：旧版把整份默认参数落盘，里面带着与出厂默认同值的 "long-edge" ──
_cfg_path = os.path.join(_SANDBOX, "legacy_duplex_cfg.json")
_legacy_opts = dict(_DTO)
_legacy_opts.update({"duplex_mode": "long-edge", "margin_top_cm": 0.5})
_j_land = PrintJob(file_path=os.path.join(_SANDBOX, "land.pdf"), duplex="on",
                   duplex_mode="long-edge", orientation="landscape", page_count=2)
_j_frozen = PrintJob(file_path=os.path.join(_SANDBOX, "frozen.pdf"), duplex="on",
                     duplex_mode="long-edge", orientation="landscape", page_count=2)
_j_port = PrintJob(file_path=os.path.join(_SANDBOX, "port.pdf"), duplex="on",
                   duplex_mode="long-edge", orientation="portrait", page_count=2)
with open(_cfg_path, "w", encoding="utf-8") as _f:
    _json.dump({
        "printer_name": "Fake Print",
        "dpi_auto_migrated": True,
        "task_options_duplex_auto_migrated": False,
        "default_task_options": _legacy_opts,
        "tabs": {
            "1": {"jobs": [_j_land.to_dict()]},
            "2": {"jobs": [_j_frozen.to_dict()], "frozen": True},
            "3": {"jobs": [_j_port.to_dict()]},
        },
    }, _f, ensure_ascii=False)

_cfg = PrinterConfig.load(_cfg_path)
check("★ 迁移后：默认参数 duplex_mode = 自动(空串)",
      _cfg.default_task_options["duplex_mode"] == "",
      _cfg.default_task_options["duplex_mode"])
check("迁移只改这一项：真正的自定义（页边距 0.5）保留",
      abs(float(_cfg.default_task_options["margin_top_cm"]) - 0.5) < 1e-9,
      _cfg.default_task_options["margin_top_cm"])
with open(_cfg_path, encoding="utf-8") as _f:
    _saved = _json.load(_f)
check("迁移标记已落盘（下次启动不再迁移）",
      _saved.get("task_options_duplex_auto_migrated") is True,
      _saved.get("task_options_duplex_auto_migrated"))
check("迁移触发一次性「修既有 job」信号",
      getattr(_cfg, "duplex_mode_migrated_now", False) is True)

_n = gui.repair_landscape_duplex_modes(_cfg.tabs)
check("★ 启动修复：未冻结页里的横版双面 → 短边",
      _cfg.tabs["1"].jobs[0].duplex_mode == "short-edge",
      _cfg.tabs["1"].jobs[0].duplex_mode)
check("★ 启动修复：冻结页（已上报订单快照）一个字段都不动",
      _cfg.tabs["2"].jobs[0].duplex_mode == "long-edge",
      _cfg.tabs["2"].jobs[0].duplex_mode)
check("启动修复：竖版不动", _cfg.tabs["3"].jobs[0].duplex_mode == "long-edge",
      _cfg.tabs["3"].jobs[0].duplex_mode)
check("启动修复：只改 1 行", _n == 1, _n)

# 零写盘不变量：没人钉过翻转轴的配置（绝大多数现场）读一次不许产生写入 ——
# 上面那条迁移只在"真的改到了值"时才落盘（否则 verify_printer_profile_store.py 的
# 「合并读取零写盘 / 迁移只写一次」会红）。
_cfg_zp = os.path.join(_SANDBOX, "legacy_duplex_zp.json")
with open(_cfg_zp, "w", encoding="utf-8") as _f:
    _json.dump({"printer_name": "Fake Print", "dpi_auto_migrated": True,
                "task_options_duplex_auto_migrated": False,
                "default_task_options": {"margin_top_cm": 0.5},
                "tabs": {"1": {"jobs": []}}}, _f, ensure_ascii=False)
with open(_cfg_zp, "rb") as _f:
    _zp_before = _f.read()
_zp_cfg = PrinterConfig.load(_cfg_zp)
with open(_cfg_zp, "rb") as _f:
    _zp_after = _f.read()
check("★ 没钉翻转轴的配置：load 不写盘（零写盘不变量）",
      _zp_before == _zp_after and _zp_cfg.task_options_duplex_auto_migrated is True,
      f"{len(_zp_before)}B → {len(_zp_after)}B")

# 二次加载：标记已置位 ⇒ 只做一次；之后操作员主动选回长边不被改写
_cfg.save(_cfg_path)
with open(_cfg_path, encoding="utf-8") as _f:
    _data2 = _json.load(_f)
_data2["default_task_options"]["duplex_mode"] = "long-edge"
with open(_cfg_path, "w", encoding="utf-8") as _f:
    _json.dump(_data2, _f, ensure_ascii=False)
_cfg2 = PrinterConfig.load(_cfg_path)
check("★ 迁移只做一次：之后显式选的长边不被改写",
      _cfg2.default_task_options["duplex_mode"] == "long-edge",
      _cfg2.default_task_options["duplex_mode"])
check("二次加载不再触发修复信号",
      not getattr(_cfg2, "duplex_mode_migrated_now", False))

print()
print("=" * 60)
print("双面短边链路验收：" + ("全部通过 ✅" if ok_all else "存在失败 ❌"))
sys.exit(0 if ok_all else 1)
