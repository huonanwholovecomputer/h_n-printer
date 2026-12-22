#!/usr/bin/env python
# -*- coding: utf-8 -*-
"""验收 · gui.py 公开符号导出基线（单文件巨石拆分 Phase 0）。

拆分 gui.py → local_print_tool/ui/** 后，``from gui import X`` 必须零改动可运行。
本脚本导入 gui，校验基线里全部类名 / 顶层函数名 / APP_VERSION 仍在 ``gui.__dict__``：

  * 类：仍在且仍是类，且「Qt / 异常基类种类」不变（MRO 里第一个 PySide6 或 builtins 基类，
    例如 MainWindow→QMainWindow、ManualDuplexDialog→QDialog、PrintWorker→QThread）；
    Mixin 插入 MainWindow 基类列表不会改变这个种类。
  * 顶层函数：仍在且 callable。
  * APP_VERSION：仍在且是非空 str。

基线：other/tests/fixtures/gui_exports_snapshot.json
用法：
  python other/tests/verify_gui_exports.py            # 校验（exit 0 = 绿）
  python other/tests/verify_gui_exports.py --update   # 仅限有意的公开符号变更时重建基线
"""
from __future__ import annotations

import inspect
import io
import json
import os
import sys
from pathlib import Path

sys.stdout = io.TextIOWrapper(sys.stdout.buffer, encoding="utf-8", errors="replace",
                              line_buffering=True)

ROOT = Path(__file__).resolve().parent.parent.parent
LOCAL_TOOL = ROOT / "local_print_tool"
BASELINE = Path(__file__).resolve().parent / "fixtures" / "gui_exports_snapshot.json"

ok_all = True


def check(name: str, cond: bool, detail: str = "") -> None:
    global ok_all
    if not cond:
        ok_all = False
    print("[%s] %s%s" % ("PASS" if cond else "FAIL", name,
                         ("  -- " + str(detail)) if detail and not cond else ""))


def _import_gui():
    os.environ.setdefault("QT_QPA_PLATFORM", "offscreen")
    if str(LOCAL_TOOL) not in sys.path:
        sys.path.insert(0, str(LOCAL_TOOL))
    import gui  # noqa: WPS433（延迟导入，避免 --update 前被无关环境问题影响）
    return gui


def _kind(cls: type) -> str:
    """MRO 里第一个 PySide6 / builtins 基类名（Mixin 插入不影响）。"""
    for base in cls.__mro__[1:]:
        mod = getattr(base, "__module__", "") or ""
        if mod.startswith("PySide6") or mod == "builtins":
            return base.__name__
    return cls.__bases__[0].__name__ if cls.__bases__ else "object"


def _collect(gui) -> dict:
    classes = {}
    functions = []
    for name, obj in sorted(vars(gui).items()):
        if isinstance(obj, type) and getattr(obj, "__module__", "") == "gui":
            classes[name] = {"kind": _kind(obj)}
        elif inspect.isfunction(obj) and getattr(obj, "__module__", "") == "gui":
            functions.append(name)
    return {
        "app_version_type": type(gui.APP_VERSION).__name__ if hasattr(gui, "APP_VERSION") else None,
        "classes": classes,
        "functions": sorted(functions),
    }


def main() -> int:
    update = "--update" in sys.argv[1:]
    gui = _import_gui()
    current = _collect(gui)

    if update or not BASELINE.exists():
        BASELINE.parent.mkdir(parents=True, exist_ok=True)
        BASELINE.write_text(
            json.dumps(current, ensure_ascii=False, indent=2, sort_keys=True) + "\n",
            encoding="utf-8",
        )
        print("[INFO] 已写入基线 %s（classes=%d, functions=%d）" % (
            BASELINE.relative_to(ROOT), len(current["classes"]), len(current["functions"])))
        if update:
            return 0

    baseline = json.loads(BASELINE.read_text(encoding="utf-8"))
    base_classes = baseline.get("classes", {})
    base_functions = baseline.get("functions", [])

    missing_classes = [n for n in base_classes if n not in gui.__dict__]
    bad_classes = [n for n in base_classes
                   if n in gui.__dict__ and not isinstance(gui.__dict__[n], type)]
    kind_changed = []
    for name, meta in base_classes.items():
        obj = gui.__dict__.get(name)
        if isinstance(obj, type) and _kind(obj) != meta.get("kind"):
            kind_changed.append((name, meta.get("kind"), _kind(obj)))
    check("全部 %d 个类仍在 gui.__dict__" % len(base_classes),
          not missing_classes, str(missing_classes[:12]))
    check("全部类仍是类类型（isinstance(obj, type)）", not bad_classes, str(bad_classes[:12]))
    check("全部类的 Qt/异常基类种类不变", not kind_changed, str(kind_changed[:12]))

    missing_funcs = [n for n in base_functions if n not in gui.__dict__]
    bad_funcs = [n for n in base_functions
                 if n in gui.__dict__ and not callable(gui.__dict__[n])]
    check("全部 %d 个顶层函数仍在 gui.__dict__ 且 callable" % len(base_functions),
          not missing_funcs and not bad_funcs,
          "缺失 %s；不可调用 %s" % (missing_funcs[:12], bad_funcs[:12]))

    version = getattr(gui, "APP_VERSION", None)
    check("APP_VERSION 仍是非空 str",
          isinstance(version, str) and bool(version),
          "type=%s value=%r" % (type(version).__name__, version))
    check("APP_VERSION 类型与基线一致（%s）" % baseline.get("app_version_type"),
          type(version).__name__ == baseline.get("app_version_type"))

    print("\nSUMMARY: %s（classes=%d，functions=%d，APP_VERSION=%s）" % (
        "PASS" if ok_all else "FAIL", len(base_classes), len(base_functions), version))
    return 0 if ok_all else 1


if __name__ == "__main__":
    sys.exit(main())
