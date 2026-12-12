#!/usr/bin/env python3
"""从 local_print_tool/agent_ops.py 的真实 _OPS 注册表生成 agent op 契约夹具。

为什么要有它
------------
C# 操作端（`desktop_dotnet/src/Hn.Agent.Client`）要按真程序的 op 名发请求。
2026-12-12 第一次真连就翻车：客户端写的是 `tabs_list` / `files_add`，真程序只认
`tabs.list` / `files.add`，假 HTTP 测试因为跟着同一套错名字写死而全绿 —— 真程序回
`unknown_op`。这跟 2026-12-11 的 parity 夹具是同一类问题：**名字/口径以 Python 为唯一真值，
C# 侧用夹具对账，漂移必红。**

为什么用 ast 而不是 import
--------------------------
`agent_ops` 会传递 import `printer_config` / `requests` / （经 gui 链路）PySide6。
无显示环境或没装依赖的机器上，直接 import 会让夹具生成红在环境而不是契约。
`_OPS` 是模块顶层的一个字面量 dict，ast 读到的就是真实注册表；将来若改成动态注册，
本脚本会明确报「找不到字面量 _OPS」，而不是悄悄生成空表。

输出是确定性的（ensure_ascii=False / indent=2 / LF / 列表排序），可以逐字节比对。
"""

from __future__ import annotations

import ast
import json
import sys
from pathlib import Path

REPO_ROOT = Path(__file__).resolve().parents[2]
SOURCE = REPO_ROOT / "local_print_tool" / "agent_ops.py"
FIXTURE = REPO_ROOT / "other" / "tests" / "fixtures" / "agent" / "agent_ops.json"


def extract_ops(source_path: Path = SOURCE) -> list[str]:
    """读 agent_ops.py，取出顶层 `_OPS = {...}` 的字符串键（排序后返回）。"""
    text = source_path.read_text(encoding="utf-8")
    tree = ast.parse(text, filename=str(source_path))
    for node in tree.body:
        if not isinstance(node, ast.Assign):
            continue
        for target in node.targets:
            if isinstance(target, ast.Name) and target.id == "_OPS":
                if not isinstance(node.value, ast.Dict):
                    raise SystemExit(f"{source_path}: _OPS 不再是字面量 dict（改动了注册方式？）")
                keys: list[str] = []
                for key in node.value.keys:
                    if not isinstance(key, ast.Constant) or not isinstance(key.value, str):
                        raise SystemExit(f"{source_path}: _OPS 里有非字符串键（{ast.dump(key)}）")
                    keys.append(key.value)
                if not keys:
                    raise SystemExit(f"{source_path}: _OPS 是空表")
                if len(set(keys)) != len(keys):
                    raise SystemExit(f"{source_path}: _OPS 有重复键")
                return sorted(keys)
    raise SystemExit(f"{source_path}: 找不到顶层 `_OPS = {{...}}`")


def build_payload(ops: list[str]) -> dict:
    return {
        "schema": "agent_ops.v1",
        "source": "local_print_tool/agent_ops.py",
        "note": "从 Python 真实 _OPS 表生成；C# 客户端只消费其中一部分，但 op 名必须逐字一致。",
        "ops": ops,
    }


def render(payload: dict) -> str:
    return json.dumps(payload, ensure_ascii=False, indent=2) + "\n"


def main(argv: list[str]) -> int:
    if len(argv) > 2:
        print("用法：gen_agent_ops_fixture.py [--check]")
        return 2
    check = len(argv) == 2 and argv[1] == "--check"
    payload = build_payload(extract_ops())
    rendered = render(payload)
    if check:
        if not FIXTURE.exists():
            print(f"FAIL 夹具不存在：{FIXTURE}")
            return 1
        if FIXTURE.read_text(encoding="utf-8") != rendered:
            print(f"FAIL 夹具过期：{FIXTURE} 与 agent_ops.py 的真实 _OPS 不一致，"
                  f"重跑 python other/tools/gen_agent_ops_fixture.py")
            return 1
        print(f"PASS 夹具与真实 _OPS 一致（{len(payload['ops'])} 个 op）")
        return 0
    FIXTURE.parent.mkdir(parents=True, exist_ok=True)
    FIXTURE.write_text(rendered, encoding="utf-8", newline="\n")
    print(f"OK 写入 {FIXTURE}（{len(payload['ops'])} 个 op）")
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv))
