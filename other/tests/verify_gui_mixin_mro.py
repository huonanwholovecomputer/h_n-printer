#!/usr/bin/env python
# -*- coding: utf-8 -*-
"""验收 · MainWindow Mixin 的 MRO 方法名零冲突（单文件巨石拆分 Phase G-B 前置）。

计划 3.3 Mixin 纪律 1：6 个 Mixin + MainWindow 本体之间不得存在同名方法覆盖
（``__init__`` 除外；且 Mixin 不写 ``__init__``，状态初始化统一留在 ``MainWindow.__init__``）。

静态检查（AST，不导入 gui）：
  1. 每个 Mixin 不得定义 ``__init__``；
  2. 任意两个 Mixin 不得定义同名方法（含下划线私有方法）；
  3. Mixin 方法与 gui.py 里 ``MainWindow`` 本体定义的方法不得同名；
  4. 存在 Mixin 时，``MainWindow`` 的基类列表必须包含全部 Mixin 类。

运行时检查（offscreen 导入 gui）：
  5. ``MainWindow.__mro__`` 里真的出现每个 Mixin 类；
  6. 每个 Mixin 方法在 ``MainWindow`` 上解析到的仍是该 Mixin 自己定义的那个函数对象
     （没有被别的基类/本体悄悄顶掉）。

G6 之前 ``ui/mixins/`` 还不存在 —— 本脚本直接 PASS（前置门禁就位）。
"""
from __future__ import annotations

import ast
import io
import os
import sys
from pathlib import Path

sys.stdout = io.TextIOWrapper(sys.stdout.buffer, encoding="utf-8", errors="replace",
                              line_buffering=True)

ROOT = Path(__file__).resolve().parent.parent.parent
LOCAL_TOOL = ROOT / "local_print_tool"
MIXINS_DIR = LOCAL_TOOL / "ui" / "mixins"
GUI_PY = LOCAL_TOOL / "gui.py"

ok_all = True


def check(name: str, cond: bool, detail: str = "") -> None:
    global ok_all
    if not cond:
        ok_all = False
    print("[%s] %s%s" % ("PASS" if cond else "FAIL", name,
                         ("  -- " + str(detail)) if detail and not cond else ""))


def _methods(cls: ast.ClassDef) -> list[str]:
    return [n.name for n in cls.body
            if isinstance(n, (ast.FunctionDef, ast.AsyncFunctionDef))]


def _main_window_bases(tree: ast.Module) -> list[str] | None:
    for n in tree.body:
        if isinstance(n, ast.ClassDef) and n.name == "MainWindow":
            out = []
            for b in n.bases:
                if isinstance(b, ast.Name):
                    out.append(b.id)
                elif isinstance(b, ast.Attribute):
                    out.append(b.attr)
            return out
    return None


def main() -> int:
    mixin_files = sorted(MIXINS_DIR.glob("*.py")) if MIXINS_DIR.is_dir() else []
    mixin_files = [p for p in mixin_files if p.name != "__init__.py"]

    if not mixin_files:
        print("[PASS] 尚未拆 Mixin（ui/mixins/ 不存在或为空）—— 本门禁在 G6 起生效")
        print("\nSUMMARY: PASS")
        return 0

    gui_tree = ast.parse(GUI_PY.read_text(encoding="utf-8"))
    main_methods = set()
    for n in gui_tree.body:
        if isinstance(n, ast.ClassDef) and n.name == "MainWindow":
            main_methods = set(_methods(n))
            break
    bases = _main_window_bases(gui_tree) or []

    owner: dict[str, list[str]] = {}
    mixin_classes: dict[str, str] = {}   # class name -> module path
    bad_init = []
    for path in mixin_files:
        tree = ast.parse(path.read_text(encoding="utf-8"))
        rel = str(path.relative_to(ROOT))
        for n in tree.body:
            if not isinstance(n, ast.ClassDef):
                continue
            mixin_classes[n.name] = rel
            for m in _methods(n):
                if m == "__init__":
                    bad_init.append("%s.%s" % (rel, n.name))
                    continue
                owner.setdefault(m, []).append("%s:%s" % (rel, n.name))

    check("Mixin 不定义 __init__（状态初始化统一留在 MainWindow.__init__）",
          not bad_init, str(bad_init[:10]))

    dup = {m: v for m, v in owner.items() if len(v) > 1}
    check("Mixin 之间没有同名方法", not dup,
          "; ".join("%s -> %s" % (m, v) for m, v in list(dup.items())[:10]))

    overlap = sorted(set(owner) & main_methods)
    check("Mixin 方法与 MainWindow 本体方法没有同名覆盖", not overlap, str(overlap[:15]))

    missing_base = [c for c in mixin_classes if c not in bases]
    check("MainWindow 的基类列表包含全部 Mixin 类（%d 个）" % len(mixin_classes),
          not missing_base, "缺 %s（bases=%s）" % (missing_base, bases))

    # 运行时 MRO
    os.environ.setdefault("QT_QPA_PLATFORM", "offscreen")
    if str(LOCAL_TOOL) not in sys.path:
        sys.path.insert(0, str(LOCAL_TOOL))
    import gui  # noqa: E402

    mw = getattr(gui, "MainWindow", None)
    check("gui.MainWindow 可导入", mw is not None)
    if mw is not None:
        mro_names = [c.__name__ for c in mw.__mro__]
        missing_rt = [c for c in mixin_classes if c not in mro_names]
        check("MainWindow.__mro__ 里出现全部 Mixin", not missing_rt,
              "缺 %s；mro=%s" % (missing_rt, mro_names))

        shadowed = []
        for path in mixin_files:
            tree = ast.parse(path.read_text(encoding="utf-8"))
            for n in tree.body:
                if not isinstance(n, ast.ClassDef) or n.name not in mro_names:
                    continue
                cls = getattr(gui, n.name, None)
                for m in _methods(n):
                    if m == "__init__":
                        continue
                    func = cls.__dict__.get(m)
                    if func is None:
                        continue
                    resolved = mw.__dict__.get(m)
                    if resolved is None:
                        resolved = getattr(mw, m, None)
                    # staticmethod / classmethod / property 要取底层函数再比（裸对象身份不同）
                    if (getattr(resolved, "__func__", resolved)
                            is not getattr(func, "__func__", func)):
                        shadowed.append("%s.%s" % (n.name, m))
        check("每个 Mixin 方法在 MainWindow 上解析到的仍是它自己定义的函数", not shadowed,
              str(shadowed[:15]))

    print("\nSUMMARY: %s" % ("PASS" if ok_all else "FAIL"))
    return 0 if ok_all else 1


if __name__ == "__main__":
    sys.exit(main())
