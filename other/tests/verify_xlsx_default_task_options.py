# -*- coding: utf-8 -*-
"""验收 · 全局默认任务参数的「差量」语义（Y1 回归）

只改过 duplex / DPI / 空白页等非版式默认参数，**不得**让 Excel 版式被接管；
只有原始配置里真的存过任一 XLSX_OPTION_KEYS 才传给 xlsx 引擎。
同时钉住：
  - from_dict 读盘保持稀疏差量，不把归一后的默认键扩散回配置；
  - 旧版整份落盘（含全部出厂默认）的配置读回后也不扩散版式；
  - 旧配置里真正改过的版式键仍然生效；
  - 任务级 xlsx_options 仍优先于全局默认；
  - PPT 的 resolve_ppt_print_options 行为不被这次修复牵连。

用法：python other/tests/verify_xlsx_default_task_options.py（exit 0 = 全绿）
"""
import io
import os
import sys
import tempfile

sys.stdout = io.TextIOWrapper(sys.stdout.buffer, encoding="utf-8", errors="replace",
                              line_buffering=True)

REPO = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
LOCAL_TOOL = os.path.join(REPO, "local_print_tool")
sys.path.insert(0, LOCAL_TOOL)

import printer_config as pc  # noqa: E402

failures = []


def check(name, cond, detail=""):
    if not cond:
        failures.append(name)
    print(("[PASS] " if cond else "[FAIL] ") + name
          + (("  -- " + str(detail)) if detail and not cond else ""))


print("=== ① resolve_xlsx_print_options：只认原始版式键 ===")
check("只改 duplex=off ⇒ None（不接管 Excel 版式）",
      pc.resolve_xlsx_print_options({"duplex": "off"}, {}) is None)
check("只改 DPI/空白页/双面模式/封面单面等非版式默认 ⇒ None",
      pc.resolve_xlsx_print_options(
          {"dpi": 300, "blank_tail": False, "duplex_mode": "short-edge",
           "simplex_enabled": True, "simplex_pages": "1", "md_engine": "browser"},
          {}) is None)

_XLSX_SAMPLE = {
    "paper": "A3",
    "orientation": "landscape",
    "margin_top_cm": 2.0,
    "margin_bottom_cm": 2.5,
    "margin_left_cm": 1.5,
    "margin_right_cm": 0.5,
    "header_cm": 0.5,
    "footer_cm": 0.25,
    "center_h": False,
    "center_v": True,
    "fit": "sheet",
    "scale": 80,
    "print_range": "workbook",
    "selection": "A1:B2",
    "worksheet": "明细",
}
check("样例覆盖全部 XLSX_OPTION_KEYS", set(_XLSX_SAMPLE) == set(pc.XLSX_OPTION_KEYS),
      sorted(set(pc.XLSX_OPTION_KEYS) ^ set(_XLSX_SAMPLE)))
for _k, _v in _XLSX_SAMPLE.items():
    _r = pc.resolve_xlsx_print_options({_k: _v}, {})
    check(f"全局默认带版式键 {_k} ⇒ 返回完整版式且值生效",
          isinstance(_r, dict) and set(_r) == set(pc.XLSX_OPTION_KEYS)
          and _r.get(_k) == _v,
          f"got={_r}")

_r = pc.resolve_xlsx_print_options({}, {"margin_top_cm": 2.0})
check("任务级 own 含版式键（全局未配）⇒ 返回完整版式且 own 生效",
      isinstance(_r, dict) and set(_r) == set(pc.XLSX_OPTION_KEYS)
      and _r.get("margin_top_cm") == 2.0, f"got={_r}")
_r = pc.resolve_xlsx_print_options(
    {"margin_top_cm": 2.0, "orientation": "landscape"},
    {"margin_top_cm": 0.5})
check("任务级 own 优先于全局默认（未覆盖的键仍跟全局）",
      isinstance(_r, dict) and _r.get("margin_top_cm") == 0.5
      and _r.get("orientation") == "landscape", f"got={_r}")
check("全局/任务都只有非版式键 ⇒ None",
      pc.resolve_xlsx_print_options({"duplex": "off"}, {"dpi": 300}) is None)

print("\n=== ② from_dict 读盘保持稀疏差量（不扩散默认键） ===")
_cfg = pc.PrinterConfig.from_dict({"default_task_options": {"duplex": "off"}})
check("稀疏配置读回仍只有 duplex（未补 xlsx 默认键）",
      _cfg.default_task_options == {"duplex": "off"},
      _cfg.default_task_options)
check("稀疏配置读回后 xlsx 仍为 None", _cfg.xlsx_print_options() is None)
check("task_options() 仍给出完整默认值且 duplex 生效",
      _cfg.task_options()["duplex"] == "off"
      and _cfg.task_options()["fit"] == "cols", _cfg.task_options())
_rt = pc.PrinterConfig.from_dict(_cfg.to_dict())
check("to_dict → from_dict 往返不扩散默认键",
      _rt.default_task_options == {"duplex": "off"}
      and _rt.xlsx_print_options() is None, _rt.default_task_options)

_cfg_explicit_default = pc.PrinterConfig.from_dict(
    {"default_task_options": {"paper": "A4"}})
check("稀疏配置显式写了与默认同值的版式键 ⇒ 仍视为配过并接管",
      _cfg_explicit_default.default_task_options == {"paper": "A4"}
      and isinstance(_cfg_explicit_default.xlsx_print_options(), dict)
      and (_cfg_explicit_default.xlsx_print_options() or {}).get("paper") == "A4",
      _cfg_explicit_default.default_task_options)

_legacy_full = dict(pc.DEFAULT_TASK_OPTIONS, duplex="off")
_cfg_legacy = pc.PrinterConfig.from_dict({"default_task_options": _legacy_full})
check("旧版整份落盘（仅非版式项偏离默认）⇒ 不接管版式",
      not any(k in _cfg_legacy.default_task_options for k in pc.XLSX_OPTION_KEYS)
      and _cfg_legacy.xlsx_print_options() is None
      and _cfg_legacy.default_task_options.get("duplex") == "off",
      _cfg_legacy.default_task_options)
check("旧版整份配置读回后 PPT resolve 仍与改前一致（非空 ⇒ 返回一份默认）",
      isinstance(pc.resolve_ppt_print_options(_cfg_legacy.default_task_options, {}), dict))

_legacy_layout = dict(pc.DEFAULT_TASK_OPTIONS, duplex="off", margin_top_cm=0.5)
_cfg_layout = pc.PrinterConfig.from_dict({"default_task_options": _legacy_layout})
_layout_opts = _cfg_layout.xlsx_print_options() or {}
check("旧版整份落盘且真改过页边距 ⇒ 只留改动键、版式仍生效",
      "margin_top_cm" in _cfg_layout.default_task_options
      and "orientation" not in _cfg_layout.default_task_options
      and _layout_opts.get("margin_top_cm") == 0.5
      and set(_layout_opts) == set(pc.XLSX_OPTION_KEYS),
      _cfg_layout.default_task_options)

_tmp = tempfile.mkdtemp(prefix="hn_opts_sparse_")
_path = os.path.join(_tmp, "print_config.json")
_cfg.save(_path)
_loaded = pc.PrinterConfig.load(_path)
check("落盘再 load：仍不扩散默认键且 xlsx 为 None",
      _loaded.default_task_options == {"duplex": "off"}
      and _loaded.xlsx_print_options() is None,
      _loaded.default_task_options)

print("\n=== ③ PPT resolve 行为不被牵连 ===")
check("PPT：两处都空 ⇒ None", pc.resolve_ppt_print_options({}, {}) is None)
check("PPT：全局有非 PPT 默认 ⇒ 仍按原逻辑返回完整一份（未改 PPT 行为）",
      isinstance(pc.resolve_ppt_print_options({"duplex": "off"}, {}), dict))

print()
if failures:
    print(f"❌ 失败 {len(failures)} 项：")
    for _f in failures:
        print("  -", _f)
    sys.exit(1)
print("✅ 全部通过")
sys.exit(0)
