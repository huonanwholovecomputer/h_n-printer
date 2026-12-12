#!/usr/bin/env python
"""verify_parity_fixtures.py — T2 parity 夹具验收。

默认模式：
  · 把 `other/tools/gen_parity_fixtures.py` 跑到两个临时目录，验证"重复生成逐字节一致"；
  · 与已提交的 `other/tests/fixtures/parity/*.json` **逐字节比对**（夹具过期/被手改即红），
    不一致时打印第一处差异（文件 + 行号 + 期望/实际）；
  · 结构检查：≥6 份 JSON、caseCount 合计 ≥200、schema 字段齐全、case id 唯一且有序。

换行容错（本仓库 core.autocrlf=true）：
  · 生成器只写 LF；已提交夹具在 `git checkout` 后可能是 CRLF，逐字节比对会假红；
  · 因此**读取已提交夹具后先做 CRLF→LF 归一**再比对（生成侧仍是 LF），并打一条
    `[PASS] 已做 CRLF→LF 归一` 说明本次归一了几个文件。

坏 JSON 容错：
  · 已提交夹具是坏 JSON（JSONDecodeError）或读不了（OSError）时，打印
    `[FAIL] <文件> 不是合法 JSON: line X col Y`，**继续检查其余文件**，最后 exit 1，
    不抛堆栈。

--mutation 模式（自检：证明比对真的在比内容，而不是比空）：
  · 在内存里把 `duplex_plans.json` 的**第一个非空页码** +1，用同一套比对逻辑必须检出差异；
    检出 → exit 0；检不出 → exit 1。

用法::

    $env:PYTHONUTF8=1; python other/tests/verify_parity_fixtures.py
    python other/tests/verify_parity_fixtures.py --mutation
    python other/tests/verify_parity_fixtures.py --dir <夹具目录>   # 换目录验（CRLF/截断自证用）

路径全部由 `Path(__file__).resolve().parents[2]` 推导，不依赖 cwd。
"""

from __future__ import annotations

import argparse
import importlib.util
import json
import sys
import tempfile
from pathlib import Path

REPO_ROOT = Path(__file__).resolve().parents[2]
GEN_PATH = REPO_ROOT / "other" / "tools" / "gen_parity_fixtures.py"
FIXTURE_DIR = REPO_ROOT / "other" / "tests" / "fixtures" / "parity"
KINDS = ("duplex_plans", "sheet_counts", "pricing", "effective_pages", "job_chunks",
         "flip_gates")

_failures: list[str] = []


def check(name: str, cond: bool, detail: str = "") -> bool:
    """[PASS]/[FAIL] 行，与仓库其它验收脚本同款输出。"""
    print(f"[{'PASS' if cond else 'FAIL'}] {name}" + (f"  -- {detail}" if detail else ""))
    if not cond:
        _failures.append(name)
    return cond


def _load_generator():
    spec = importlib.util.spec_from_file_location("gen_parity_fixtures_under_test", GEN_PATH)
    if spec is None or spec.loader is None:  # pragma: no cover - 解释器异常
        raise RuntimeError(f"无法加载生成器: {GEN_PATH}")
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


def _clip(text: str, limit: int = 160) -> str:
    return text if len(text) <= limit else text[:limit] + f"…（{len(text)} 字符）"


def first_diff(expected: bytes, actual: bytes):
    """返回 (行号, 期望行, 实际行) 或 None（完全相同）。行号 0 = 字节层差异。"""
    if expected == actual:
        return None
    exp_lines = expected.decode("utf-8", "replace").split("\n")
    act_lines = actual.decode("utf-8", "replace").split("\n")
    for i in range(min(len(exp_lines), len(act_lines))):
        if exp_lines[i] != act_lines[i]:
            return i + 1, exp_lines[i], act_lines[i]
    if len(exp_lines) != len(act_lines):
        i = min(len(exp_lines), len(act_lines))
        return (i + 1,
                exp_lines[i] if i < len(exp_lines) else "<EOF>",
                act_lines[i] if i < len(act_lines) else "<EOF>")
    for offset, (a, b) in enumerate(zip(expected, actual)):
        if a != b:
            return 0, f"<byte {offset}>", f"len {len(expected)} vs {len(actual)}"
    return 0, f"<len {len(expected)}>", f"<len {len(actual)}>"


def report_diff(label: str, expected: bytes, actual: bytes) -> bool:
    """比对并打印；返回是否一致。"""
    diff = first_diff(expected, actual)
    if diff is None:
        print(f"[PASS] {label}")
        return True
    line_no, exp_line, act_line = diff
    where = f"第 {line_no} 行" if line_no else "字节层"
    print(f"[FAIL] {label}  -- 第一处差异在{where}")
    print(f"       期望: {_clip(exp_line)}")
    print(f"       实际: {_clip(act_line)}")
    _failures.append(label)
    return False


def _read_fixture(path: Path) -> tuple[bytes, bytes, bool]:
    """读取已提交夹具 → (原始字节, CRLF→LF 归一后字节, 是否含 CRLF)。

    OSError（缺文件/权限/目录）交给调用方捕获后干净报错。
    """
    raw = path.read_bytes()
    had_crlf = b"\r\n" in raw
    return raw, raw.replace(b"\r\n", b"\n"), had_crlf


def _json_error_detail(exc: json.JSONDecodeError) -> str:
    return f"line {exc.lineno} col {exc.colno}（{exc.msg}）"


def _walk_nonnull_page(node):
    """找到夹具里第一个非空页码（duplex_plans 的 firstPass[].page）。"""
    if isinstance(node, dict):
        for key in ("firstPass",):
            slots = node.get(key)
            if isinstance(slots, list):
                for slot in slots:
                    if isinstance(slot, dict) and slot.get("page") is not None:
                        return slot
        for value in node.values():
            found = _walk_nonnull_page(value)
            if found is not None:
                return found
    elif isinstance(node, list):
        for value in node:
            found = _walk_nonnull_page(value)
            if found is not None:
                return found
    return None


def _dump_like(path: Path, payload: dict) -> None:
    """与生成器完全相同的序列化参数（写临时文件用）。"""
    text = json.dumps(payload, ensure_ascii=False, indent=2, sort_keys=False) + "\n"
    path.write_bytes(text.encode("utf-8"))


def structural_checks(parsed: dict[str, dict], present: set[str]) -> int:
    """结构检查（只吃已成功解析的 payload）；返回 caseCount 合计。"""
    check("夹具份数 >= 6", len(parsed) >= 6, f"实际 {len(parsed)}")
    check("六份夹具齐全", set(KINDS) <= set(parsed),
          f"缺 {sorted(set(KINDS) - set(parsed)) or '无'}")
    total_cases = 0
    for kind in KINDS:
        payload = parsed.get(kind)
        if payload is None:          # 缺失/坏 JSON 已在上一步单独报过
            continue
        check(f"{kind}.json schema 字段齐全",
              payload.get("schema") == "parity.v1"
              and payload.get("kind") == kind
              and isinstance(payload.get("source"), list) and bool(payload["source"])
              and all(isinstance(s, str) for s in payload["source"])
              and isinstance(payload.get("caseCount"), int)
              and isinstance(payload.get("cases"), list),
              f"schema={payload.get('schema')!r} kind={payload.get('kind')!r} "
              f"source={len(payload.get('source') or [])}项 caseCount={payload.get('caseCount')}")
        cases = payload.get("cases") or []
        check(f"{kind}.json caseCount 与 cases 一致",
              payload.get("caseCount") == len(cases),
              f"{payload.get('caseCount')} vs {len(cases)}")
        ids = [c.get("id") for c in cases if isinstance(c, dict)]
        check(f"{kind}.json case id 唯一且有序",
              len(ids) == len(cases) and len(set(ids)) == len(ids) and ids == sorted(ids),
              f"{len(cases)} 条")
        check(f"{kind}.json 每条 case 都有 id/input/expected",
              all(isinstance(c, dict) and "id" in c and "input" in c and "expected" in c
                  for c in cases),
              f"{len(cases)} 条")
        total_cases += payload.get("caseCount") or 0
    check("caseCount 合计 >= 200", total_cases >= 200, f"合计 {total_cases}")

    extra = sorted(present - set(KINDS))
    check("没有多余夹具文件", not extra, f"多余: {extra}")
    return total_cases


def run_default(fixture_dir: Path) -> int:
    gen = _load_generator()
    with tempfile.TemporaryDirectory() as tmp_a, tempfile.TemporaryDirectory() as tmp_b:
        dir_a, dir_b = Path(tmp_a), Path(tmp_b)
        summary_a = gen.generate_all(dir_a)
        gen.generate_all(dir_b)

        # ① 确定性：同一内容重复生成逐字节一致
        deterministic = True
        for kind in summary_a:
            a = (dir_a / f"{kind}.json").read_bytes()
            b = (dir_b / f"{kind}.json").read_bytes()
            if a != b:
                deterministic = False
                report_diff(f"{kind}.json 重复生成一致", a, b)
        if deterministic:
            check("重复生成逐字节一致", True, f"{len(summary_a)} 份")

        # ② 读已提交夹具（CRLF→LF 归一）→ 解析 → 与生成侧逐字节比对
        parsed: dict[str, dict] = {}
        crlf_kinds: list[str] = []
        for kind in sorted(summary_a):
            committed_path = fixture_dir / f"{kind}.json"
            try:
                _raw, normalized, had_crlf = _read_fixture(committed_path)
            except OSError as exc:
                check(f"{kind}.json 可读取", False, f"{committed_path}: {exc}")
                continue
            if had_crlf:
                crlf_kinds.append(kind)
            try:
                payload = json.loads(normalized.decode("utf-8"))
            except json.JSONDecodeError as exc:
                check(f"{kind}.json 不是合法 JSON", False, _json_error_detail(exc))
                continue
            except UnicodeDecodeError as exc:
                check(f"{kind}.json 不是合法 UTF-8", False, str(exc))
                continue
            parsed[kind] = payload
            report_diff(f"{kind}.json 与已提交夹具一致",
                        normalized, (dir_a / f"{kind}.json").read_bytes())

        check("已做 CRLF→LF 归一", True,
              f"读取已提交夹具时统一归一（生成侧恒 LF）；本次 CRLF 文件: "
              f"{crlf_kinds if crlf_kinds else '无'}")

        # ③ 结构检查（坏 JSON 已跳过，不在这里再抛）
        present = {p.stem for p in fixture_dir.glob("*.json")}
        total = structural_checks(parsed, present)

    print(f"\nparity 夹具验收: {'全部通过 ✅' if not _failures else '存在失败 ❌'}"
          f"（{len(parsed)} 份、{total} 条用例）")
    return 0 if not _failures else 1


def run_mutation(fixture_dir: Path) -> int:
    gen = _load_generator()
    kind = "duplex_plans"
    committed_path = fixture_dir / f"{kind}.json"
    try:
        _raw, committed, had_crlf = _read_fixture(committed_path)
    except OSError as exc:
        check(f"{kind}.json 可读取", False, f"{committed_path}: {exc}")
        print("\nparity 夹具变异自检: 存在失败 ❌")
        return 1

    check("已做 CRLF→LF 归一", True,
          f"{kind}.json {'为 CRLF，已归一' if had_crlf else '为 LF'}；生成侧恒 LF")

    try:
        json.loads(committed.decode("utf-8"))
    except json.JSONDecodeError as exc:
        check(f"{kind}.json 不是合法 JSON", False, _json_error_detail(exc))
        print("\nparity 夹具变异自检: 存在失败 ❌")
        return 1
    except UnicodeDecodeError as exc:
        check(f"{kind}.json 不是合法 UTF-8", False, str(exc))
        print("\nparity 夹具变异自检: 存在失败 ❌")
        return 1

    with tempfile.TemporaryDirectory() as tmp:
        tmp_dir = Path(tmp)
        gen.generate_all(tmp_dir)
        fresh = (tmp_dir / f"{kind}.json").read_bytes()

        # 先确认未变异时是相等的，否则"检出"没有意义
        if not report_diff(f"{kind}.json 变异前基线一致", committed, fresh):
            print("\nparity 夹具变异自检: 存在失败 ❌")
            return 1

        payload = json.loads(fresh.decode("utf-8"))
        slot = _walk_nonnull_page(payload)
        if slot is None:
            check("找到非空页码", False, "夹具里没有 firstPass[].page")
            print("\nparity 夹具变异自检: 存在失败 ❌")
            return 1
        original = slot["page"]
        slot["page"] = int(original) + 1
        mutated_path = tmp_dir / f"{kind}.mutated.json"
        _dump_like(mutated_path, payload)
        mutated = mutated_path.read_bytes()

        print(f"  变异: firstPass 第一个非空页码 {original} -> {slot['page']}")
        diff = first_diff(committed, mutated)
        detected = diff is not None
        if detected:
            line_no, exp_line, act_line = diff
            where = f"第 {line_no} 行" if line_no else "字节层"
            print(f"[PASS] 变异被检出  -- 第一处差异在{where}")
            print(f"       期望: {_clip(exp_line)}")
            print(f"       实际: {_clip(act_line)}")
        else:
            check("变异被检出", False, "页码 +1 后仍逐字节相同（比对是空的？）")

    print(f"\nparity 夹具变异自检: {'全部通过 ✅' if not _failures else '存在失败 ❌'}")
    return 0 if not _failures else 1


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description="T2 parity 夹具验收（逐字节比对）")
    parser.add_argument("--mutation", action="store_true",
                        help="变异自检：把第一个非空页码 +1，必须被检出")
    parser.add_argument("--dir", default=None,
                        help="夹具目录（默认 other/tests/fixtures/parity）")
    args = parser.parse_args(argv)
    fixture_dir = Path(args.dir).expanduser().resolve() if args.dir else FIXTURE_DIR
    return run_mutation(fixture_dir) if args.mutation else run_default(fixture_dir)


if __name__ == "__main__":
    sys.exit(main())
