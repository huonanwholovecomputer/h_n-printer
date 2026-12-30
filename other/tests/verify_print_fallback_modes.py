# -*- coding: utf-8 -*-
"""验收 · 颜色模式 / 非对照 / 手动双面逐面颜色在打印降级路径不丢失

4.9.3 发布前核对发现：
  · SumatraPDF 命令行无法可靠表达本工具的颜色模式与非对照多份；若 GDI 失败后仍降级到
    Sumatra，黑白/彩色/页序可能按打印机默认打出，却向用户报告成功。
  · _print_via_loop 虽声明 color_mode，却从未传给 _print_pdf_native；逐面 color_slots
    与非对照 collate 同样丢失。

本脚本用桩真实调用 _print_via_loop / print_pdf，锁定三条行为：
  1. 循环兜底把 color_mode / color_slots 原样传到原生 GDI；
  2. 非对照多份在循环兜底里按 build_render_sequence 的展开序列一次提交（不是错误地对照输出）；
  3. 显式颜色模式或非对照多份时跳过 Sumatra 降级，改走能遵守设置的循环兜底。
"""
from __future__ import annotations

import os
import sys
import tempfile

ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
LOCAL_TOOL = os.path.join(ROOT, "local_print_tool")
sys.path.insert(0, LOCAL_TOOL)

import fitz  # noqa: E402
import pdf_printer as pp  # noqa: E402

fails: list[str] = []


def check(name: str, cond: bool, detail="") -> None:
    if not cond:
        fails.append(name)
    print(f"[{'PASS' if cond else 'FAIL'}] {name}" + (f"  -- {detail}" if detail and not cond else ""))


fd, pdf_path = tempfile.mkstemp(prefix="hn_fallback_modes_", suffix=".pdf")
os.close(fd)
doc = fitz.open()
try:
    for _ in range(3):
        doc.new_page(width=595, height=842)
    doc.save(pdf_path)
finally:
    doc.close()

orig_native, orig_find, orig_sumatra, orig_loop = (
    pp._print_pdf_native, pp._find_sumatra_pdf, pp._print_via_sumatra, pp._print_via_loop)
try:
    calls: list[tuple] = []

    def fake_native(*a, **kw):
        calls.append((a, kw))
        return True, "native-ok"

    pp._print_pdf_native = fake_native

    ok, msg = pp._print_via_loop(
        pdf_path, "Fake", "off", "long-edge", "", 2, "", None, 0, None, False, None,
        True, "", pp.SCALE_FIT, pp.SCALE_PERCENT_DEFAULT, None,
        color_mode="color", collate=False)
    seq = calls[0][0][9] if calls else None
    check("非对照多份：循环兜底一次提交展开序列 [0,0,1,1,2,2]",
          ok and seq == [0, 0, 1, 1, 2, 2], f"ok={ok} seq={seq} msg={msg}")
    check("非对照多份：颜色模式随调用传入原生 GDI",
          len(calls) == 1 and calls[0][1].get("color_mode") == "color",
          f"calls={len(calls)} kwargs={calls[0][1] if calls else None}")

    calls.clear()
    ok, msg = pp._print_via_loop(
        pdf_path, "Fake", "off", "long-edge", "", 2, "", None, 0, None, False, None,
        True, "", pp.SCALE_FIT, pp.SCALE_PERCENT_DEFAULT, None,
        color_mode="bw", collate=True)
    check("对照多份：循环兜底仍逐份调用两次，并每次都带颜色模式",
          ok and len(calls) == 2 and all(c[1].get("color_mode") == "bw" for c in calls),
          f"ok={ok} calls={len(calls)} kwargs={[c[1] for c in calls]}")

    calls.clear()
    ok, msg = pp._print_via_loop(
        pdf_path, "Fake", "off", "long-edge", "", 1, "", None, 0, [0, 2], False, None,
        True, "", pp.SCALE_FIT, pp.SCALE_PERCENT_DEFAULT, None,
        color_mode="color", color_slots=["color", "bw"])
    check("手动双面逐面颜色：循环兜底把 color_slots 原样传入原生 GDI",
          ok and len(calls) == 1 and calls[0][1].get("color_slots") == ["color", "bw"],
          f"ok={ok} kwargs={calls[0][1] if calls else None}")

    seen = {"sumatra": 0, "loop": 0, "loop_kw": {}}
    pp._print_pdf_native = lambda *a, **kw: (False, "boom")
    pp._find_sumatra_pdf = lambda: "C:/fake/SumatraPDF.exe"

    def fake_sumatra(*a, **kw):
        seen["sumatra"] += 1
        return False, "bad-sumatra"

    pp._print_via_sumatra = fake_sumatra

    def fake_loop(*a, **kw):
        seen["loop"] += 1
        seen["loop_kw"] = kw
        return True, "loop-ok"

    pp._print_via_loop = fake_loop
    ok, msg = pp.print_pdf(
        pdf_path, "Fake", duplex="off", copies=2, collate=False, color_mode="color")
    check("GDI 失败：显式颜色/非对照多份时跳过 Sumatra，不静默打错",
          ok and seen["sumatra"] == 0 and seen["loop"] == 1,
          f"ok={ok} seen={seen} msg={msg}")
    check("改走循环兜底时颜色/对照设置完整透传",
          seen["loop_kw"].get("color_mode") == "color"
          and seen["loop_kw"].get("collate") is False,
          str(seen["loop_kw"]))

    seen.update({"sumatra": 0, "loop": 0, "loop_kw": {}})
    ok, msg = pp.print_pdf(pdf_path, "Fake", duplex="off")
    check("未指定新选项的普通任务：GDI 失败仍保留 Sumatra 降级",
          seen["sumatra"] == 1 and seen["loop"] == 1, f"seen={seen} msg={msg}")
finally:
    pp._print_pdf_native, pp._find_sumatra_pdf, pp._print_via_sumatra, pp._print_via_loop = (
        orig_native, orig_find, orig_sumatra, orig_loop)
    try:
        os.remove(pdf_path)
    except OSError:
        pass

print(f"\nSummary: {len(fails)} failures")
sys.exit(1 if fails else 0)
