#!/usr/bin/env python
# -*- coding: utf-8 -*-
"""静态源码验收的统一源码加载器（2026-12-22 单文件巨石拆分 Phase 0）。

拆分后源码分散在多个文件里，静态守卫测试不再直接 ``open(gui.py / app.py)``：

* 全局反模式守卫：用 ``read_gui_tree_text()`` / ``read_backend_tree_text()``
  读取整棵源码树，覆盖拆出的全部子文件；
* 精确类 / 方法守卫：用 ``load_class_source()`` 按 AST 跨文件定位指定类或方法
  （MainWindow 拆成 Mixin 后，方法在哪个 Mixin 文件里都能找到）。

本模块只读源码文本，不 import gui / app（不触发任何运行期副作用）。
"""
from __future__ import annotations

import ast
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent.parent
LOCAL_TOOL = ROOT / "local_print_tool"
BACKEND = ROOT / "mobile_apps" / "printer-backend"

# app.py 拆出的非包顶层模块（会随 B7 出现；不存在时自动跳过）
_BACKEND_EXTRA_TOP = ("realtime.py", "scheduler_jobs.py")


def _read(path: Path) -> str:
    return path.read_text(encoding="utf-8", errors="replace")


def _py_files(directory: Path) -> list[Path]:
    if not directory.is_dir():
        return []
    return sorted(p for p in directory.rglob("*.py") if "__pycache__" not in p.parts)


def _join(files: list[Path]) -> str:
    parts: list[str] = []
    for path in files:
        text = _read(path)
        if not text.endswith("\n"):
            text += "\n"
        parts.append(text)
    return "\n".join(parts)


def read_gui_tree_text(include_gui: bool = True) -> str:
    """拼接 local_print_tool/gui.py 与 local_print_tool/ui/**/*.py 的源码文本。"""
    files: list[Path] = []
    if include_gui:
        files.append(LOCAL_TOOL / "gui.py")
    files.extend(_py_files(LOCAL_TOOL / "ui"))
    return _join([p for p in files if p.is_file()])


def read_backend_tree_text(include_app: bool = True) -> str:
    """拼接 app.py 与 core/ services/ blueprints/ realtime.py scheduler_jobs.py 的源码文本。"""
    files: list[Path] = []
    if include_app:
        files.append(BACKEND / "app.py")
    for name in ("core", "services", "blueprints"):
        files.extend(_py_files(BACKEND / name))
    for name in _BACKEND_EXTRA_TOP:
        path = BACKEND / name
        if path.is_file():
            files.append(path)
    return _join([p for p in files if p.is_file()])


def _resolve_paths(module_paths) -> list[Path]:
    """把相对仓库根的路径 / 绝对路径 / 目录展开成文件列表（保持给定顺序）。"""
    if isinstance(module_paths, (str, Path)):
        module_paths = [module_paths]
    files: list[Path] = []
    for raw in module_paths:
        path = Path(raw)
        if not path.is_absolute():
            path = ROOT / path
        if path.is_dir():
            files.extend(_py_files(path))
        elif path.is_file():
            files.append(path)
    return files


def _node_text(source: str, node: ast.AST) -> str:
    """取 AST 节点源码（含装饰器行）。"""
    lines = source.splitlines()
    decorators = getattr(node, "decorator_list", None) or []
    start = min([node.lineno] + [d.lineno for d in decorators])
    end = getattr(node, "end_lineno", None) or node.lineno
    return "\n".join(lines[start - 1:end])


def load_class_source(module_paths, class_name: str, method_name: str = "") -> str:
    """用 AST 跨多个文件精确定位指定类或方法的源码文本（含装饰器）。

    ``module_paths`` 可以是单个路径、路径列表或目录（相对仓库根或绝对路径）。
    找不到时抛 ``LookupError``，不做模糊匹配。
    """
    searched: list[str] = []
    for path in _resolve_paths(module_paths):
        source = _read(path)
        try:
            tree = ast.parse(source, filename=str(path))
        except SyntaxError:
            continue
        searched.append(str(path))
        for node in ast.walk(tree):
            if not (isinstance(node, ast.ClassDef) and node.name == class_name):
                continue
            if not method_name:
                return _node_text(source, node)
            for sub in node.body:
                if isinstance(sub, (ast.FunctionDef, ast.AsyncFunctionDef)) and sub.name == method_name:
                    return _node_text(source, sub)
            for sub in ast.walk(node):
                if isinstance(sub, (ast.FunctionDef, ast.AsyncFunctionDef)) and sub.name == method_name:
                    return _node_text(source, sub)
            raise LookupError("类 %s 中找不到方法 %s（%s）" % (class_name, method_name, path))
    raise LookupError("找不到类 %s（已搜索 %d 个文件）" % (class_name, len(searched)))


def load_function_source(module_paths, function_name: str) -> str:
    """用 AST 定位顶层函数（含装饰器）；找不到抛 ``LookupError``。"""
    searched: list[str] = []
    for path in _resolve_paths(module_paths):
        source = _read(path)
        try:
            tree = ast.parse(source, filename=str(path))
        except SyntaxError:
            continue
        searched.append(str(path))
        for node in tree.body:
            if isinstance(node, (ast.FunctionDef, ast.AsyncFunctionDef)) and node.name == function_name:
                return _node_text(source, node)
    raise LookupError("找不到顶层函数 %s（已搜索 %d 个文件）" % (function_name, len(searched)))
