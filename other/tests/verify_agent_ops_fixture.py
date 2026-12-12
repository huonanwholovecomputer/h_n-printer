#!/usr/bin/env python3
"""校验 `other/tests/fixtures/agent/agent_ops.json` 与 `local_print_tool/agent_ops.py` 的真实
`_OPS` 注册表逐字节一致，并钉住 C# 操作端消费的那 10 个 op 名。

用 `--fixture <路径>` 可以拿一份被改过的副本验证本脚本真的会红（变异自证），
不影响仓库里的夹具。
"""

from __future__ import annotations

import json
import sys
from pathlib import Path

REPO_ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "tools"))

import gen_agent_ops_fixture as gen  # noqa: E402

# C# `Hn.Agent.Client.AgentOpNames.All` 必须全部出现在真实 op 表里。
# 少一个 ⇒ 真程序回 unknown_op；多一个（表里没有）⇒ 客户端写错了名字。
CLIENT_OPS = (
    "status",
    "tabs.list",
    "tabs.get",
    "tabs.create",
    "tabs.update",
    "tabs.print",
    "files.add",
    "files.update",
    "files.remove",
    "files.reorder",
)

# 2026-12-12 真连事故的名字：下划线写法在真程序里不存在。
FORBIDDEN_ALIASES = (
    "tabs_list",
    "tabs_get",
    "tabs_create",
    "tabs_update",
    "tabs_print",
    "files_add",
    "files_update",
    "files_remove",
    "files_reorder",
)


def fail(message: str) -> int:
    print("FAIL " + message)
    return 1


def main(argv: list[str]) -> int:
    fixture = gen.FIXTURE
    if len(argv) == 3 and argv[1] == "--fixture":
        fixture = Path(argv[2])
    elif len(argv) != 1:
        print("用法：verify_agent_ops_fixture.py [--fixture <json>]")
        return 2

    if not fixture.exists():
        return fail(f"夹具不存在：{fixture}（先跑 other/tools/gen_agent_ops_fixture.py）")

    try:
        payload = json.loads(fixture.read_text(encoding="utf-8"))
    except (OSError, ValueError) as exc:
        return fail(f"夹具不是合法 JSON：{fixture}: {exc}")

    if not isinstance(payload, dict) or payload.get("schema") != "agent_ops.v1":
        return fail(f"夹具 schema 不对（期望 agent_ops.v1）：{payload!r}"[:400])

    ops = payload.get("ops")
    if not isinstance(ops, list) or not all(isinstance(op, str) for op in ops):
        return fail("夹具 ops 必须是字符串数组")

    expected = gen.extract_ops()
    if ops != expected:
        missing = sorted(set(expected) - set(ops))
        extra = sorted(set(ops) - set(expected))
        return fail(
            "夹具与真实 _OPS 不一致（重跑 python other/tools/gen_agent_ops_fixture.py）："
            f"夹具缺 {missing}，夹具多 {extra}"
        )

    if fixture == gen.FIXTURE:
        rendered = gen.render(gen.build_payload(expected))
        if fixture.read_text(encoding="utf-8") != rendered:
            return fail("夹具字节与生成器输出不一致（手改过？用生成器重写）")

    missing_client = sorted(set(CLIENT_OPS) - set(ops))
    if missing_client:
        return fail(f"C# 操作端要用的 op 不在真实 op 表里：{missing_client}")

    present_aliases = sorted(set(FORBIDDEN_ALIASES) & set(ops))
    if present_aliases:
        return fail(f"真实 op 表里出现了下划线别名（契约漂移？）：{present_aliases}")

    print(f"PASS agent op 夹具与真实 _OPS 一致（{len(ops)} 个 op，C# 消费 {len(CLIENT_OPS)} 个）")
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv))
