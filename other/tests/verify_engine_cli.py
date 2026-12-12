#!/usr/bin/env python3
"""verify_engine_cli.py — 引擎 CLI（local_print_tool/engine_cli.py）的验收。

判据（本脚本 exit code 即判定）：
  1. 四个 op（ping / plan.duplex / sheets.count / price.calc）在**真引擎子进程**上跑通；
  2. 坏协议（非法 JSON / v≠1 / 未知 op / 缺字段）回结构化 BAD_REQUEST，进程不崩；
  3. 两种入口（`python -m local_print_tool.engine_cli` 与 `python <脚本路径>`）都可用；
  4. EOF ⇒ 退出码 0；
  5. **进程被杀后调用方不挂死**；
  6. **引擎缺失**（不存在的解释器）⇒ 启动失败能被调用方识别；
  7. **超时**：请求没写完时调用方按 2s 收尾，不无限等；
  8. AST 扫描 engine_cli.py：PySide6 / win32print / pythoncom 命中 0 处（命中即 exit 1）。

不联网、不碰打印机；所有子进程都在 finally 里收尸（p.kill()），不会留孤儿 python。

用法：python other/tests/verify_engine_cli.py
"""

from __future__ import annotations

import ast
import json
import os
import pathlib
import queue
import shutil
import subprocess
import sys
import tempfile
import threading
import time
import uuid

ROOT = pathlib.Path(__file__).resolve().parents[2]
ENGINE = ROOT / "local_print_tool" / "engine_cli.py"
PYTHON = sys.executable or "python"

# stack.inspect 的 oracle 要 import 真实 duplex_stack / manual_duplex（引擎侧的 sys.path
# 自举只对子进程生效；验收进程自己要补一次）。
if str(ROOT / "local_print_tool") not in sys.path:
    sys.path.insert(0, str(ROOT / "local_print_tool"))

FORBIDDEN_TOKENS = ("PySide6", "win32print", "pythoncom")
REQUIRED_OPS = ["ping", "plan.duplex", "sheets.count", "price.calc", "pdf.inspect", "stack.inspect", "queue.inspect"]

PASSED: list[str] = []
FAILED: list[str] = []


class CheckFailure(AssertionError):
    """某条判据不成立。"""


class EngineDied(RuntimeError):
    """引擎在应答前退出（stdout 关闭）。"""


def expect(condition, message):
    if not condition:
        raise CheckFailure(message)


def expect_equal(actual, expected, what):
    if actual != expected:
        raise CheckFailure(f"{what}: 期望 {expected!r}，实际 {actual!r}")


# ============================================================
# 子进程驱动：一行一帧 + 读线程（Windows 管道不能 select，超时只能靠队列）
# ============================================================
class Engine:
    def __init__(self, argv=None, cwd=ROOT):
        self.argv = list(argv or [PYTHON, "-m", "local_print_tool.engine_cli"])
        env = dict(os.environ)
        env["PYTHONUTF8"] = "1"
        env["PYTHONIOENCODING"] = "utf-8"
        self.proc = subprocess.Popen(
            self.argv,
            cwd=str(cwd),
            stdin=subprocess.PIPE,
            stdout=subprocess.PIPE,
            stderr=subprocess.PIPE,
            env=env,
        )
        self._frames: queue.Queue = queue.Queue()
        self._stderr_lines: list[bytes] = []
        threading.Thread(
            target=self._pump_stdout, args=(self.proc.stdout,), daemon=True
        ).start()
        threading.Thread(
            target=self._pump_stderr, args=(self.proc.stderr,), daemon=True
        ).start()

    # --- 后台泵：把字节行塞进队列；EOF 用 None 当哨兵 ---
    def _pump_stdout(self, stream):
        try:
            for line in stream:
                self._frames.put(line)
        except Exception:
            pass
        finally:
            self._frames.put(None)

    def _pump_stderr(self, stream):
        try:
            for line in stream:
                self._stderr_lines.append(line)
        except Exception:
            pass

    def send(self, payload):
        if isinstance(payload, bytes):
            data = payload
        else:
            data = (json.dumps(payload) + "\n").encode("utf-8")
        self.proc.stdin.write(data)
        self.proc.stdin.flush()

    def recv(self, timeout=5.0):
        try:
            line = self._frames.get(timeout=timeout)
        except queue.Empty:
            raise TimeoutError(f"{timeout:.1f}s 内没有响应帧（stderr: {self.stderr_tail()!r}）")
        if line is None:
            raise EngineDied(
                f"引擎在应答前退出（rc={self.proc.poll()}；stderr: {self.stderr_tail()!r}）"
            )
        return json.loads(line.decode("utf-8"))

    def call(self, op, args=None, timeout=5.0):
        request_id = uuid.uuid4().hex
        self.send({"v": 1, "id": request_id, "op": op, "args": args or {}})
        response = self.recv(timeout=timeout)
        expect_equal(response.get("id"), request_id, "响应 id 必须原样回显")
        expect_equal(response.get("v"), 1, "响应 v")
        return response

    def call_raw(self, payload, timeout=5.0):
        """故意绕过 v/op 校验发一帧（测坏信封），仍然读一帧回来。"""
        request_id = payload.get("id", uuid.uuid4().hex)
        body = dict(payload)
        body.setdefault("id", request_id)
        self.send(body)
        return self.recv(timeout=timeout)

    def stderr_tail(self, limit=800):
        return b"".join(self._stderr_lines)[-limit:].decode("utf-8", "replace")

    def close(self):
        """关 stdin（引擎应自己退出 0）→ 超时再 terminate → 最后 kill。绝不留孤儿。"""
        try:
            if self.proc.stdin and not self.proc.stdin.closed:
                self.proc.stdin.close()
        except Exception:
            pass
        try:
            self.proc.wait(timeout=5)
        except subprocess.TimeoutExpired:
            self.proc.terminate()
            try:
                self.proc.wait(timeout=3)
            except subprocess.TimeoutExpired:
                self.proc.kill()
                self.proc.wait(timeout=3)


def with_engine(fn, argv=None):
    engine = Engine(argv)
    try:
        return fn(engine)
    finally:
        engine.close()


def ok_result(response, op):
    expect(response.get("ok") is True, f"{op}: 应成功，实际 {response!r}")
    expect("error" not in response, f"{op}: 成功响应不应带 error")
    result = response.get("result")
    expect(isinstance(result, dict), f"{op}: result 必须是对象")
    return result


def bad_request(response, op):
    expect(response.get("ok") is False, f"{op}: 应失败，实际 {response!r}")
    error = response.get("error") or {}
    expect_equal(error.get("code"), "BAD_REQUEST", f"{op}: 错误码")
    message = error.get("message") or ""
    expect(isinstance(message, str) and message.strip(), f"{op}: BAD_REQUEST 必须带可读 message")
    return message


# ============================================================
# 判据实现
# ============================================================
def _ping_body(engine):
    result = ok_result(engine.call("ping"), "ping")
    expect_equal(result.get("engine"), "python", "ping.engine")
    expect_equal(result.get("version"), "1", "ping.version")
    expect_equal(result.get("apiVersion"), 4, "ping.apiVersion（追加 pdf.inspect / stack.inspect / queue.inspect 后升到 4）")
    expect_equal(result.get("ops"), REQUIRED_OPS, "ping.ops（顺序也要一致）")
    expect(
        isinstance(result.get("pid"), int) and result["pid"] > 0,
        f"ping.pid 必须是正整数，实际 {result.get('pid')!r}",
    )
    expect_equal(result["pid"], engine.proc.pid, "ping.pid 必须是引擎自己的进程号")


def check_ping():
    with_engine(_ping_body)


def check_both_invocations():
    with_engine(_ping_body, argv=[PYTHON, "-m", "local_print_tool.engine_cli"])
    with_engine(_ping_body, argv=[PYTHON, str(ENGINE)])


def check_plan_duplex_single_page():
    def body(engine):
        result = ok_result(
            engine.call(
                "plan.duplex",
                {
                    "files": [{"label": "one.pdf", "pages": [1], "duplex": True}],
                    "copies": 1,
                    "first": "odd",
                    "reverseSecond": True,
                    "secondRotate180": True,
                },
            ),
            "plan.duplex/1页",
        )
        expect_equal(result["sheetCount"], 1, "1 页 sheetCount")
        expect_equal(
            result["sheets"],
            [{"label": "one.pdf", "a": 1, "b": None, "rot": True}],
            "1 页 sheets（空白面必须是 null）",
        )
        expect_equal(
            result["firstPass"],
            [{"label": "one.pdf", "page": 1, "sheet": 0, "rot": False}],
            "1 页 firstPass（第 1 趟恒不旋转）",
        )
        expect_equal(
            result["secondPass"],
            [{"label": "one.pdf", "page": None, "sheet": 0, "rot": True}],
            "1 页 secondPass（背面空白 = null）",
        )
        expect_equal(result["blankSlotsFirst"], 0, "1 页 blankSlotsFirst")
        expect_equal(result["blankSlotsSecond"], 1, "1 页 blankSlotsSecond")
        expect_equal(result["copies"], 1, "1 页 copies")
        expect_equal(result["first"], "odd", "1 页 first")
        expect(result["reverseSecond"] is True, "1 页 reverseSecond")
        expect(isinstance(result["notes"], list), "1 页 notes 必须是数组")
        expect("filePlans" not in result, "非 fromPages 调用不应返回 filePlans")

    with_engine(body)


def check_plan_duplex_twelve_pages():
    def body(engine):
        pages = list(range(1, 13))
        result = ok_result(
            engine.call(
                "plan.duplex",
                {
                    "files": [{"label": "doc.pdf", "pages": pages, "duplex": True}],
                    "copies": 1,
                    "first": "odd",
                    "reverseSecond": True,
                    "secondRotate180": True,
                },
            ),
            "plan.duplex/12页",
        )
        expect_equal(result["sheetCount"], 6, "12 页 sheetCount")
        expect_equal(
            [sheet["a"] for sheet in result["sheets"]], [1, 3, 5, 7, 9, 11], "12 页 sheets.a"
        )
        expect_equal(
            [sheet["b"] for sheet in result["sheets"]], [2, 4, 6, 8, 10, 12], "12 页 sheets.b"
        )
        expect_equal(
            [slot["page"] for slot in result["firstPass"]],
            [1, 3, 5, 7, 9, 11],
            "12 页第 1 趟页序",
        )
        expect_equal(
            [slot["page"] for slot in result["secondPass"]],
            [12, 10, 8, 6, 4, 2],
            "12 页第 2 趟页序（整叠原样放回 = 逆序）",
        )
        expect_equal(
            [slot["sheet"] for slot in result["secondPass"]],
            [5, 4, 3, 2, 1, 0],
            "12 页第 2 趟 sheet 索引（逆序映射）",
        )
        expect_equal(result["blankSlotsFirst"], 0, "12 页 blankSlotsFirst")
        expect_equal(result["blankSlotsSecond"], 0, "12 页 blankSlotsSecond")
        expect(
            all(sheet["rot"] is True for sheet in result["sheets"]),
            "secondRotate180 默认 True ⇒ 每张纸第 2 面都要转",
        )

    with_engine(body)


def check_plan_duplex_copies():
    def body(engine):
        result = ok_result(
            engine.call(
                "plan.duplex",
                {
                    "files": [
                        {"label": "doc.pdf", "pages": list(range(1, 13)), "duplex": True}
                    ],
                    "copies": 2,
                },
            ),
            "plan.duplex/copies=2",
        )
        expect_equal(result["copies"], 2, "copies=2 copies")
        expect_equal(result["sheetCount"], 12, "copies=2 sheetCount")
        expect_equal(len(result["sheets"]), 12, "copies=2 sheets 长度")
        expect_equal(
            [slot["page"] for slot in result["firstPass"]],
            [1, 3, 5, 7, 9, 11, 1, 3, 5, 7, 9, 11],
            "copies=2 第 1 趟页序（整批重复）",
        )
        expect_equal(
            [slot["page"] for slot in result["secondPass"]],
            [12, 10, 8, 6, 4, 2, 12, 10, 8, 6, 4, 2],
            "copies=2 第 2 趟页序",
        )

    with_engine(body)


def check_plan_duplex_from_pages():
    def body(engine):
        result = ok_result(
            engine.call(
                "plan.duplex",
                {
                    "fromPages": {
                        "label": "cover.pdf",
                        "pages": list(range(1, 9)),
                        "duplex": True,
                        "simplexPages": [1],
                    },
                    "copies": 1,
                },
            ),
            "plan.duplex/fromPages",
        )
        expect_equal(result["sheetCount"], 5, "fromPages sheetCount")
        expect_equal(
            result["sheets"],
            [
                {"label": "cover.pdf", "a": 1, "b": None, "rot": True},
                {"label": "cover.pdf", "a": 2, "b": 3, "rot": True},
                {"label": "cover.pdf", "a": 4, "b": 5, "rot": True},
                {"label": "cover.pdf", "a": 6, "b": 7, "rot": True},
                {"label": "cover.pdf", "a": 8, "b": None, "rot": True},
            ],
            "fromPages sheets（封面单面独占一张纸、双面段不跨段配对）",
        )
        expect_equal(
            [slot["page"] for slot in result["firstPass"]],
            [1, 2, 4, 6, 8],
            "fromPages 第 1 趟页序",
        )
        expect_equal(
            [slot["page"] for slot in result["secondPass"]],
            [None, 7, 5, 3, None],
            "fromPages 第 2 趟页序（逆序）",
        )
        expect_equal(result["blankSlotsSecond"], 2, "fromPages 空白槽数")
        file_plans = result.get("filePlans")
        expect(isinstance(file_plans, list), "fromPages 必须返回 filePlans")
        expect_equal(len(file_plans), 2, "fromPages filePlans 长度")
        expect_equal(file_plans[0]["pages"], [1], "filePlans[0].pages")
        expect(file_plans[0]["duplex"] is False, "filePlans[0].duplex 必须是 False（单面段）")
        expect_equal(file_plans[1]["pages"], list(range(2, 9)), "filePlans[1].pages")
        expect(file_plans[1]["duplex"] is True, "filePlans[1].duplex 必须是 True（双面段）")
        expect(
            file_plans[0]["secondRotate"] is None and file_plans[1]["secondRotate"] is None,
            "filePlans.secondRotate 缺省应为 null（交给 secondRotate180 默认值）",
        )

    with_engine(body)


def check_sheets_count():
    def body(engine):
        result = ok_result(
            engine.call(
                "sheets.count",
                {"pages": list(range(1, 11)), "simplexPages": [1, 2]},
            ),
            "sheets.count",
        )
        expect_equal(result["sheetCount"], 6, "sheets.count sheetCount")
        expect_equal(result["duplexSheets"], 4, "sheets.count duplexSheets")
        expect_equal(result["singleSheets"], 2, "sheets.count singleSheets")
        expect_equal(
            set(result.keys()), {"sheetCount", "duplexSheets", "singleSheets"}, "sheets.count 字段集"
        )

    with_engine(body)


def check_price_calc():
    def body(engine):
        duplex_on = ok_result(
            engine.call(
                "price.calc",
                {
                    "pageCount": 12,
                    "copies": 1,
                    "duplex": "on",
                    "simplexPrice": 0.2,
                    "duplexPrice": 0.3,
                    "pageRange": "",
                    "simplexPages": [],
                },
            ),
            "price.calc/双面",
        )
        expect_equal(duplex_on["cost"], 1.8, "12 页双面 cost（round 到 6 位）")
        expect_equal(duplex_on["formula"], "6张×0.30", "12 页双面 formula")

        simplex = ok_result(
            engine.call(
                "price.calc",
                {
                    "pageCount": 10,
                    "copies": 1,
                    "duplex": "off",
                    "simplexPrice": 0.2,
                    "duplexPrice": 0.3,
                    "pageRange": "1-5",
                    "simplexPages": [],
                },
            ),
            "price.calc/单面+范围",
        )
        expect_equal(simplex["cost"], 1.0, "单面 1-5 页 cost")
        expect_equal(simplex["formula"], "5张×0.20", "单面 1-5 页 formula")

        mixed = ok_result(
            engine.call(
                "price.calc",
                {
                    "pageCount": 8,
                    "copies": 1,
                    "duplex": "on",
                    "simplexPrice": 0.2,
                    "duplexPrice": 0.3,
                    "pageRange": "",
                    "simplexPages": [1],
                },
            ),
            "price.calc/封面单面",
        )
        expect_equal(mixed["cost"], 1.3, "8 页混排 cost（3 张双面 + 2 张单面）")
        expect_equal(mixed["formula"], "3张×0.30+2张×0.20", "8 页混排 formula")

        copied = ok_result(
            engine.call(
                "price.calc",
                {"pageCount": 5, "copies": 2, "duplex": "off", "pageRange": ""},
            ),
            "price.calc/份数",
        )
        expect_equal(copied["cost"], 2.0, "5 页单面 ×2 份 cost")
        expect_equal(copied["formula"], "(5张×0.20)×2份", "5 页单面 ×2 份 formula")

    with_engine(body)


def check_unknown_op():
    def body(engine):
        message = bad_request(engine.call("printer.print", {"file": "x"}), "未知 op")
        expect("printer.print" in message, f"未知 op 的 message 应包含 op 名，实际 {message!r}")
        # 坏 op 之后进程还活着：同一进程继续 ping
        ok_result(engine.call("ping"), "未知 op 之后 ping")

    with_engine(body)


def check_invalid_json():
    def body(engine):
        engine.send(b'{"v":1,"id":"bad-json","op":\n')
        response = engine.recv()
        expect_equal(response.get("id"), None, "非法 JSON 取不到 id ⇒ 必须填 null")
        bad_request(response, "非法 JSON")
        engine.send(b"not-json-at-all\n")
        response = engine.recv()
        expect_equal(response.get("id"), None, "纯文本行 id 必须是 null")
        bad_request(response, "纯文本行")
        ok_result(engine.call("ping"), "坏行之后 ping")

    with_engine(body)


def check_bad_version():
    def body(engine):
        response = engine.call_raw({"v": 2, "id": "v2", "op": "ping", "args": {}})
        expect_equal(response.get("id"), "v2", "v≠1 时 id 仍要回显")
        bad_request(response, "v≠1")
        response = engine.call_raw({"id": "nov", "op": "ping"})
        bad_request(response, "缺 v")
        response = engine.call_raw({"v": True, "id": "boolv", "op": "ping"})
        bad_request(response, "v=true（JSON 布尔不能冒充 1）")
        ok_result(engine.call("ping"), "坏版本之后 ping")

    with_engine(body)


def check_missing_fields():
    def body(engine):
        message = bad_request(
            engine.call(
                "plan.duplex",
                {"files": [{"label": "x.pdf", "pages": "1,2", "duplex": True}]},
            ),
            "plan.duplex pages 类型错",
        )
        expect(
            "args.files[0].pages" in message,
            f"message 必须指到 args.files[0].pages，实际 {message!r}",
        )

        message = bad_request(
            engine.call(
                "plan.duplex",
                {"files": [{"label": "x.pdf", "pages": [1], "duplex": True}], "first": "sideways"},
            ),
            "plan.duplex first 非法",
        )
        expect("args.first" in message, f"message 必须指到 args.first，实际 {message!r}")

        message = bad_request(
            engine.call("price.calc", {"pageCount": 8, "duplex": "maybe"}),
            "price.calc duplex 非法",
        )
        expect("args.duplex" in message, f"message 必须指到 args.duplex，实际 {message!r}")

        message = bad_request(
            engine.call("price.calc", {"duplex": "on"}), "price.calc 缺 pageCount"
        )
        expect("args.pageCount" in message, f"message 必须指到 args.pageCount，实际 {message!r}")

        message = bad_request(
            engine.call(
                "plan.duplex",
                {
                    "files": [{"label": "x", "pages": [1], "duplex": True}],
                    "fromPages": {"label": "f", "pages": [1], "duplex": True},
                },
            ),
            "plan.duplex files 与 fromPages 并存",
        )
        expect("args.files" in message, f"message 必须指到 args.files，实际 {message!r}")

        ok_result(engine.call("ping"), "缺字段之后 ping")

    with_engine(body)


def check_eof_exit_code():
    engine = Engine()
    try:
        ok_result(engine.call("ping"), "EOF 前 ping")
    finally:
        engine.close()
    expect_equal(engine.proc.returncode, 0, "EOF 后引擎退出码")
    # 无残留：close() 已 wait，进程必须真的结束
    expect(engine.proc.poll() is not None, "EOF 后进程必须已退出（不留孤儿）")


def check_killed_engine_does_not_hang():
    engine = Engine()
    try:
        ok_result(engine.call("ping"), "杀进程前 ping")
        engine.proc.kill()
        engine.proc.wait(timeout=5)
        started = time.monotonic()
        try:
            engine.call("ping", timeout=2.0)
        except (EngineDied, TimeoutError, OSError) as exc:
            elapsed = time.monotonic() - started
            expect(
                elapsed < 3.0,
                f"进程被杀后调用方必须快速收尾，实际等了 {elapsed:.2f}s（{type(exc).__name__}）",
            )
        else:
            raise CheckFailure("进程已被杀，调用不应成功")
    finally:
        engine.close()
    expect(engine.proc.poll() is not None, "被杀进程必须已结束")


def check_engine_missing():
    missing = ROOT / "no-such-python-interpreter-hn-test.exe"
    expect(not missing.exists(), "测试用解释器路径本来就不存在")
    started = time.monotonic()
    try:
        proc = subprocess.Popen(
            [str(missing), "-m", "local_print_tool.engine_cli"],
            cwd=str(ROOT),
            stdin=subprocess.PIPE,
            stdout=subprocess.PIPE,
            stderr=subprocess.PIPE,
        )
    except (FileNotFoundError, OSError) as exc:
        elapsed = time.monotonic() - started
        expect(elapsed < 5.0, f"缺引擎必须立刻失败，实际 {elapsed:.2f}s")
        expect("no-such-python" in str(exc) or "WinError 2" in str(exc), f"错误信息应指向路径：{exc}")
        return
    proc.kill()
    proc.wait(timeout=5)
    raise CheckFailure("不存在的解释器竟然启动成功了")


def check_timeout():
    engine = Engine()
    try:
        ok_result(engine.call("ping"), "超时前 ping")
        # 只写半个请求（不带换行）：引擎按行读，永远等不到完整帧 ⇒ 调用方必须靠超时收尾
        engine.send(b'{"v":1,"id":"half","op":"ping","args":{}}')
        started = time.monotonic()
        try:
            engine.recv(timeout=2.0)
        except TimeoutError:
            elapsed = time.monotonic() - started
            expect(
                1.5 <= elapsed < 3.5,
                f"2s 超时必须准时收尾，实际 {elapsed:.2f}s",
            )
        else:
            raise CheckFailure("半个请求不应得到响应")
    finally:
        engine.close()
    expect(engine.proc.poll() is not None, "超时收尾后进程必须已被收尸")


def check_ast_no_print_paths():
    """AST 扫描：import / 名字 / 属性 / 动态 import 的参数里不得出现禁用符号。

    文档字符串（模块/函数/类说明）不计 —— 那里出现「不许用 X」是约束说明，不是引用；
    注释同理不进 AST。import 语句后面加的注释也不会被当成名字。
    """
    source = ENGINE.read_text(encoding="utf-8")
    tree = ast.parse(source, filename=str(ENGINE))
    lines = source.splitlines()
    hits: list[tuple[int, str]] = []

    docstrings = set()
    for node in ast.walk(tree):
        if isinstance(node, (ast.Module, ast.ClassDef, ast.FunctionDef, ast.AsyncFunctionDef)):
            body = getattr(node, "body", [])
            if (
                body
                and isinstance(body[0], ast.Expr)
                and isinstance(body[0].value, ast.Constant)
                and isinstance(body[0].value.value, str)
            ):
                docstrings.add(id(body[0].value))

    def record(node, text):
        hits.append((getattr(node, "lineno", 0), text))

    def scan_text(node, value):
        for token in FORBIDDEN_TOKENS:
            if token.lower() in value.lower():
                record(node, f"{token} ← {value}")

    for node in ast.walk(tree):
        if isinstance(node, ast.Import):
            for alias in node.names:
                scan_text(node, alias.name)
        elif isinstance(node, ast.ImportFrom):
            scan_text(node, node.module or "")
            for alias in node.names:
                scan_text(node, alias.name)
        elif isinstance(node, ast.Name):
            scan_text(node, node.id)
        elif isinstance(node, ast.Attribute):
            scan_text(node, node.attr)
        elif isinstance(node, ast.Constant) and isinstance(node.value, str):
            if id(node) in docstrings:
                continue
            scan_text(node, node.value)
        elif isinstance(node, ast.Call):
            # __import__("x") / importlib.import_module("x") 这种动态导入也要拦
            func = node.func
            name = func.id if isinstance(func, ast.Name) else getattr(func, "attr", "")
            if name in ("__import__", "import_module"):
                for arg in node.args:
                    if isinstance(arg, ast.Constant) and isinstance(arg.value, str):
                        scan_text(node, arg.value)

    if hits:
        print("")
        for lineno, text in hits:
            snippet = lines[lineno - 1] if 0 < lineno <= len(lines) else ""
            print(f"  ✗ 禁用符号命中 {ENGINE}:{lineno}: {text}")
            print(f"      {snippet.strip()}")
        raise CheckFailure(
            f"engine_cli.py 出现禁用打印/GUI 符号 {len(hits)} 处（{', '.join(FORBIDDEN_TOKENS)}）"
        )
    expect_equal(len(REQUIRED_OPS), 7, "契约 op 数")


# ============================================================
# pdf.inspect 样本：用 PyMuPDF **现场生成**（不手写 PDF 字节）
# ============================================================
PDF_SAMPLES: dict[str, str] = {}
_PDF_TMPDIR: pathlib.Path | None = None


def prepare_pdf_samples():
    global _PDF_TMPDIR

    import pymupdf

    _PDF_TMPDIR = pathlib.Path(tempfile.mkdtemp(prefix="hn_engine_cli_"))

    def make(name, page_count, landscape=0):
        document = pymupdf.open()
        for index in range(page_count):
            if index < landscape:
                document.new_page(width=842, height=595)   # A4 横向
            else:
                document.new_page(width=595, height=842)   # A4 纵向
        path = _PDF_TMPDIR / name
        document.save(str(path))
        document.close()
        return str(path)

    PDF_SAMPLES["one"] = make("one.pdf", 1)
    PDF_SAMPLES["seven"] = make("seven.pdf", 7)
    PDF_SAMPLES["thirty_one"] = make("thirty_one.pdf", 31)
    PDF_SAMPLES["landscape"] = make("landscape.pdf", 4, landscape=2)
    PDF_SAMPLES["big2000"] = make("big2000.pdf", 2000)
    PDF_SAMPLES["big2001"] = make("big2001.pdf", 2001)

    encrypted = _PDF_TMPDIR / "encrypted.pdf"
    document = pymupdf.open()
    document.new_page(width=595, height=842)
    document.save(
        str(encrypted),
        encryption=pymupdf.PDF_ENCRYPT_AES_256,
        owner_pw="owner",
        user_pw="user",
    )
    document.close()
    PDF_SAMPLES["encrypted"] = str(encrypted)

    corrupt = _PDF_TMPDIR / "corrupt.pdf"
    corrupt.write_bytes((b"garbage-not-a-pdf " * 20)[:200])
    PDF_SAMPLES["corrupt"] = str(corrupt)

    not_pdf = _PDF_TMPDIR / "note.txt"
    not_pdf.write_text("this is not a pdf", encoding="utf-8")
    PDF_SAMPLES["not_pdf"] = str(not_pdf)

    PDF_SAMPLES["directory"] = str(_PDF_TMPDIR)
    PDF_SAMPLES["missing"] = str(_PDF_TMPDIR / "missing.pdf")
    PDF_SAMPLES["relative"] = "relative-does-not-exist.pdf"


def cleanup_pdf_samples():
    global _PDF_TMPDIR

    if _PDF_TMPDIR is not None:
        shutil.rmtree(_PDF_TMPDIR, ignore_errors=True)
        _PDF_TMPDIR = None
    PDF_SAMPLES.clear()


def check_pdf_inspect_success():
    def body(engine):
        paths = [
            PDF_SAMPLES["one"],
            PDF_SAMPLES["seven"],
            PDF_SAMPLES["thirty_one"],
            PDF_SAMPLES["landscape"],
        ]
        result = ok_result(
            engine.call("pdf.inspect", {"paths": paths}), "pdf.inspect/四份合法 PDF"
        )
        items = result.get("items")
        expect(isinstance(items, list) and len(items) == 4, f"items 必须 4 条，实际 {result!r}")

        expected_pages = [1, 7, 31, 4]
        for index, page_count in enumerate(expected_pages):
            item = items[index]
            expect_equal(item.get("path"), paths[index], f"items[{index}].path 回显")
            expect_equal(item.get("pages"), page_count, f"items[{index}].pages")
            expect_equal(
                item.get("landscapePages"),
                [1, 2] if index == 3 else [],
                f"items[{index}].landscapePages",
            )
            expect(item.get("encrypted") is False, f"items[{index}].encrypted 必须 false")
            expect(item.get("error") is None, f"items[{index}].error 必须 null")
            expect(
                isinstance(item.get("elapsedMs"), int) and item["elapsedMs"] >= 0,
                f"items[{index}].elapsedMs 必须是非负整数",
            )

        empty = ok_result(engine.call("pdf.inspect", {"paths": []}), "pdf.inspect/空列表")
        expect_equal(empty.get("items"), [], "空 paths 必须回空 items")

    with_engine(body)


def check_pdf_inspect_per_item_errors():
    def body(engine):
        paths = [
            PDF_SAMPLES["missing"],
            PDF_SAMPLES["directory"],
            PDF_SAMPLES["not_pdf"],
            PDF_SAMPLES["relative"],
            PDF_SAMPLES["corrupt"],
            PDF_SAMPLES["encrypted"],
            PDF_SAMPLES["one"],
            PDF_SAMPLES["thirty_one"],
        ]
        result = ok_result(
            engine.call("pdf.inspect", {"paths": paths}), "pdf.inspect/一条坏不影响其他"
        )
        items = result.get("items")
        expect(isinstance(items, list) and len(items) == len(paths), "每条 path 都要有 item")

        expected = [
            "NOT_FOUND",
            "DIRECTORY",
            "NOT_PDF",
            "BAD_PATH",
            "CORRUPT",
            "ENCRYPTED",
        ]
        for index, code in enumerate(expected):
            item = items[index]
            error = item.get("error")
            expect(isinstance(error, dict), f"items[{index}] 必须是结构化 error，实际 {item!r}")
            expect_equal(error.get("code"), code, f"items[{index}].error.code")
            expect(
                isinstance(error.get("message"), str) and error["message"],
                f"items[{index}].error.message 不能为空",
            )
            expect(item.get("pages") is None, f"items[{index}].pages 出错时应为 null")
            expect(isinstance(item.get("elapsedMs"), int), f"items[{index}].elapsedMs")

        expect(
            items[5].get("encrypted") is True,
            f"加密样本必须标记 encrypted=true，实际 {items[5].get('encrypted')!r}",
        )
        # 坏文件之后的正常文件照旧返回（互不影响）
        expect(items[6].get("error") is None, "坏样本之后正常文件必须无 error")
        expect_equal(items[6].get("pages"), 1, "正常文件 items[6].pages")
        expect_equal(items[7].get("pages"), 31, "正常文件 items[7].pages")

    with_engine(body)


def check_pdf_inspect_limits():
    def body(engine):
        # 默认 maxPages=2000：2001 页 ⇒ TOO_MANY_PAGES，页数照填
        result = ok_result(
            engine.call("pdf.inspect", {"paths": [PDF_SAMPLES["big2001"]]}),
            "pdf.inspect/TOO_MANY_PAGES",
        )
        item = result["items"][0]
        expect_equal(item["error"]["code"], "TOO_MANY_PAGES", "2001 页 error.code")
        expect_equal(item["pages"], 2001, "2001 页 pages 照填")
        expect_equal(item["landscapePages"], [], "TOO_MANY_PAGES 不扫横向页")

        # maxPages 覆盖
        result = ok_result(
            engine.call("pdf.inspect", {"paths": [PDF_SAMPLES["seven"]], "maxPages": 5}),
            "pdf.inspect/maxPages 覆盖",
        )
        expect_equal(result["items"][0]["error"]["code"], "TOO_MANY_PAGES", "maxPages=5 error.code")
        expect_equal(result["items"][0]["pages"], 7, "maxPages=5 时 pages 照填")

        # maxBytes 覆盖
        result = ok_result(
            engine.call("pdf.inspect", {"paths": [PDF_SAMPLES["seven"]], "maxBytes": 16}),
            "pdf.inspect/maxBytes 覆盖",
        )
        expect_equal(result["items"][0]["error"]["code"], "TOO_LARGE", "maxBytes=16 error.code")
        expect(result["items"][0]["pages"] is None, "TOO_LARGE 时 pages 未知")

        # TIMEOUT：2000 页文档 + 1ms 预算（页循环里按 deadline 收尾）
        result = ok_result(
            engine.call(
                "pdf.inspect",
                {"paths": [PDF_SAMPLES["big2000"]], "timeoutSeconds": 0.001},
            ),
            "pdf.inspect/TIMEOUT",
        )
        item = result["items"][0]
        expect_equal(item["error"]["code"], "TIMEOUT", "1ms 预算 error.code")
        expect(
            item["pages"] in (None, 2000),
            f"TIMEOUT 时 pages 只能是已拿到的 2000 或 null，实际 {item['pages']!r}",
        )
        expect(isinstance(item["landscapePages"], list), "TIMEOUT 必须返回已扫到的横向页")
        expect(isinstance(item["elapsedMs"], int), "TIMEOUT elapsedMs")

        # 超时/大文件之后引擎仍然活着
        ok_result(engine.call("ping"), "pdf.inspect 限流之后 ping")

    with_engine(body)


def check_pdf_inspect_request_validation():
    def body(engine):
        cases = [
            ({}, "args.paths"),
            ({"paths": "not-an-array"}, "args.paths"),
            ({"paths": [123]}, "args.paths[0]"),
            ({"paths": ["a.pdf"] * 201}, "args.paths"),
            ({"paths": [], "timeoutSeconds": 0}, "args.timeoutSeconds"),
            ({"paths": [], "timeoutSeconds": 999}, "args.timeoutSeconds"),
            ({"paths": [], "maxPages": 0}, "args.maxPages"),
            ({"paths": [], "maxBytes": 0}, "args.maxBytes"),
        ]
        for args, needle in cases:
            message = bad_request(
                engine.call("pdf.inspect", args), f"pdf.inspect 校验 {args!r}"
            )
            expect(
                needle in message,
                f"message 必须指到 {needle}，实际 {message!r}",
            )
        ok_result(engine.call("ping"), "pdf.inspect 校验失败之后 ping")

    with_engine(body)


def check_stack_inspect():
    """stack.inspect：只读攒批账本；真值来自真实 duplex_stack（不手抄字段）。"""

    def body(engine):
        import duplex_stack
        import manual_duplex

        with tempfile.TemporaryDirectory() as tmp:
            # ① 目录不存在 ⇒ hasBatch=false，且**不创建**目录（零副作用）
            missing = os.path.join(tmp, "no-such-root")
            result = ok_result(
                engine.call("stack.inspect", {"storeRoot": missing}), "stack.inspect/缺目录"
            )
            expect_equal(result.get("hasBatch"), False, "缺目录时 hasBatch 必须 false")
            expect_equal(result.get("entries"), [], "缺目录时 entries 必须为空")
            expect_equal(result.get("storeRoot"), os.path.abspath(missing), "storeRoot 原样回显")
            expect(not os.path.exists(missing), "stack.inspect 不许创建 storeRoot 目录")

            # ② 真实清单：两单，其中一单的单面文件被整份取走
            root = os.path.join(tmp, "root")
            bdir = os.path.join(root, "batch_test")
            os.makedirs(bdir)
            stack = duplex_stack.DuplexStack(capacity=40, warn_after_sec=600)
            stack.new_batch("batch_test")
            stack.first = manual_duplex.FIRST_ODD
            stack.rotate = True
            stack.add(duplex_stack.StackEntry(
                seq=1,
                title="单1",
                order_number="HN20261212-0001",
                page_count=4,
                sheet_count=2,
                state=duplex_stack.STATE_DONE,
                file_plans=[{"label": "a.pdf", "pages": [1, 2, 3, 4], "duplex": True}],
                rotate=True,
            ))
            stack.add(duplex_stack.StackEntry(
                seq=2,
                title="单2",
                order_number="",
                page_count=3,
                sheet_count=3,
                state=duplex_stack.STATE_DONE,
                file_plans=[{"label": "b.pdf", "pages": [1, 2, 3], "duplex": False}],
                rotate=True,
            ))
            ok, reason = stack.toggle_taken(2, 0, True)
            expect(ok, f"toggle_taken 被拒（测试前置失败）：{reason}")
            expect(duplex_stack.save_manifest(bdir, stack), "save_manifest 失败")
            manifest = pathlib.Path(duplex_stack.manifest_path(bdir))
            before = manifest.read_bytes()

            result = ok_result(
                engine.call("stack.inspect", {"storeRoot": root}), "stack.inspect/真实清单"
            )
            expect_equal(result.get("hasBatch"), True, "hasBatch")
            expect_equal(result.get("batchId"), stack.batch_id, "batchId")
            expect_equal(result.get("capacity"), stack.capacity, "capacity")
            expect_equal(result.get("warnAfterSec"), stack.warn_after_sec, "warnAfterSec")
            expect_equal(result.get("first"), stack.first, "first")
            expect_equal(result.get("rotate"), stack.rotate, "rotate")
            expect_equal(result.get("entryCount"), stack.count, "entryCount")
            expect_equal(result.get("totalSheets"), stack.total_sheets, "totalSheets")
            expect_equal(
                result.get("presentSheetCount"), stack.present_sheet_count, "presentSheetCount"
            )
            expect_equal(
                result.get("originalSheetCount"), stack.original_sheets_count, "originalSheetCount"
            )
            expect_equal(
                result.get("takenSheetCount"), stack.taken_sheet_count, "takenSheetCount"
            )
            expect_equal(result.get("remaining"), stack.remaining, "remaining")
            expect_equal(result.get("tainted"), stack.tainted, "tainted")

            entries = result.get("entries") or []
            expect_equal([e.get("seq") for e in entries], [e.seq for e in stack.entries], "单序")
            first = entries[0]
            expect_equal(first.get("orderNumber"), "HN20261212-0001", "orderNumber")
            expect_equal(first.get("presentSheets"), 2, "第 1 单在叠张数")
            expect_equal(first.get("takenPlans"), [], "第 1 单未被取走")
            second = entries[1]
            expect_equal(second.get("takenPlans"), [0], "第 2 单取走标记")
            expect_equal(second.get("sheetCount"), 0, "第 2 单取走后 sheetCount")
            expect_equal(second.get("originalSheets"), 3, "第 2 单原始张数")
            plan = (second.get("filePlans") or [{}])[0]
            expect_equal(plan.get("taken"), True, "filePlans[0].taken")
            expect_equal(plan.get("secondBlank"), True, "filePlans[0].secondBlank（单面文件第 2 趟全空）")
            expect_equal(plan.get("secondPages"), [None, None, None], "单面文件第 2 趟三个空白槽")

            # ③ 只读自证：两次读之间清单字节不变
            ok_result(engine.call("stack.inspect", {"storeRoot": root}), "stack.inspect/二次读")
            expect_equal(manifest.read_bytes(), before, "stack.inspect 不许改清单")

            # ④ 坏清单 ⇒ hasBatch=false，不抛错
            bad_root = os.path.join(tmp, "bad")
            bad_dir = os.path.join(bad_root, "batch_bad")
            os.makedirs(bad_dir)
            pathlib.Path(os.path.join(bad_dir, "stack.json")).write_text("{not json", encoding="utf-8")
            bad = ok_result(
                engine.call("stack.inspect", {"storeRoot": bad_root}), "stack.inspect/坏清单"
            )
            expect_equal(bad.get("hasBatch"), False, "坏清单必须 hasBatch=false")

            # ⑤ 默认根 = %APPDATA%/HN打印工具/duplex_stack（不创建目录）
            base = os.environ.get("APPDATA") or os.path.expanduser("~")
            expected_root = os.path.abspath(os.path.join(base, "HN打印工具", "duplex_stack"))
            default = ok_result(engine.call("stack.inspect"), "stack.inspect/默认根")
            expect_equal(default.get("storeRoot"), expected_root, "默认 storeRoot")

            # ⑥ 相对路径 ⇒ 整条 BAD_REQUEST
            message = bad_request(
                engine.call("stack.inspect", {"storeRoot": "relative"}), "stack.inspect/相对路径"
            )
            expect("args.storeRoot" in message, f"message 必须指到 args.storeRoot，实际 {message!r}")
            ok_result(engine.call("ping"), "stack.inspect 之后 ping")

    with_engine(body)


def check_queue_inspect():
    """queue.inspect：只读 print_config.json 的 print_queue 快照（不写回、不建文件）。"""

    def body(engine):
        with tempfile.TemporaryDirectory() as tmp:
            missing = os.path.join(tmp, "no-config.json")
            result = ok_result(
                engine.call("queue.inspect", {"configPath": missing}), "queue.inspect/缺配置"
            )
            expect_equal(result.get("exists"), False, "缺配置时 exists=false")
            expect_equal(result.get("hasQueue"), False, "缺配置时 hasQueue=false")
            expect_equal(result.get("count"), 0, "缺配置时 count=0")
            expect(not os.path.exists(missing), "queue.inspect 不许创建配置文件")

            config = os.path.join(tmp, "print_config.json")
            payload = {
                "duplex_stack_mode": True,
                "print_queue": [
                    {"id": 2, "tab": "tab-b", "created": 100.5, "resume": True,
                     "jobs": [{"display_name": "b.docx", "page_count": 3, "copies": 2,
                               "duplex": "off", "page_range": "1-3"}]},
                    {"id": 1, "tab": "tab-a", "created": 99.0,
                     "jobs": [
                         {"display_name": "a.pdf", "page_count": 5, "copies": 1,
                          "duplex": "on", "page_range": ""},
                         {"file_path": "C:/docs/no-name.pdf", "page_count": 2,
                          "copies": 1, "duplex": "on"},
                     ]},
                    {"id": 3, "tab": "empty", "jobs": []},     # 空批次：恢复后也打不出纸，必须忽略
                    "junk",
                ],
            }
            pathlib.Path(config).write_text(
                json.dumps(payload, ensure_ascii=False), encoding="utf-8"
            )
            before = pathlib.Path(config).read_bytes()

            result = ok_result(engine.call("queue.inspect", {"configPath": config}), "queue.inspect")
            expect_equal(result.get("exists"), True, "exists")
            expect_equal(result.get("readable"), True, "readable")
            expect_equal(result.get("stackMode"), True, "stackMode")
            expect_equal(result.get("hasQueue"), True, "hasQueue")
            expect_equal(result.get("count"), 2, "count（空批次被忽略）")
            expect_equal(result.get("truncated"), False, "truncated")
            items = result.get("items") or []
            expect_equal([it.get("id") for it in items], [1, 2], "按 id 升序")
            first = items[0]
            expect_equal(first.get("tab"), "tab-a", "tab")
            expect_equal(first.get("jobCount"), 2, "jobCount")
            expect_equal(first.get("pageCount"), 7, "pageCount（5 + 2）")
            expect_equal(first.get("resume"), True, "resume 缺省按 True（不能开机自动出纸）")
            labels = [j.get("label") for j in first.get("jobs") or []]
            expect_equal(labels, ["a.pdf", "no-name.pdf"], "label：display_name 优先，否则文件名")
            expect_equal(first["jobs"][0].get("pageRange"), "", "pageRange")
            expect_equal(first["jobs"][0].get("copies"), 1, "copies")
            second = items[1]
            expect_equal(second.get("resume"), True, "resume=true 原样透传")
            expect_equal(second["jobs"][0].get("duplex"), "off", "duplex")

            # 只读自证：字节不变
            expect_equal(pathlib.Path(config).read_bytes(), before, "queue.inspect 不许写配置文件")

            # 坏 JSON ⇒ readable=false + 人话，不抛
            bad = os.path.join(tmp, "bad.json")
            pathlib.Path(bad).write_text("{not json", encoding="utf-8")
            result = ok_result(engine.call("queue.inspect", {"configPath": bad}), "queue.inspect/坏 JSON")
            expect_equal(result.get("readable"), False, "坏 JSON readable=false")
            expect(result.get("error"), "坏 JSON 要带 error 人话")

            # 相对路径 ⇒ BAD_REQUEST
            message = bad_request(
                engine.call("queue.inspect", {"configPath": "relative.json"}),
                "queue.inspect/相对路径",
            )
            expect("args.configPath" in message, f"message 必须指到 args.configPath，实际 {message!r}")
            ok_result(engine.call("ping"), "queue.inspect 之后 ping")

    with_engine(body)


CHECKS = [
    ("两种入口都能起（-m / 脚本路径）", check_both_invocations),
    ("ping 字段与 pid", check_ping),
    ("plan.duplex 1 页（空白面 null）", check_plan_duplex_single_page),
    ("plan.duplex 12 页双面页序", check_plan_duplex_twelve_pages),
    ("plan.duplex copies=2", check_plan_duplex_copies),
    ("plan.duplex fromPages 封面拆单", check_plan_duplex_from_pages),
    ("sheets.count", check_sheets_count),
    ("price.calc 四组口径", check_price_calc),
    ("pdf.inspect 1/7/31 页 + 横向页号", check_pdf_inspect_success),
    ("pdf.inspect 逐条错误隔离（6 类）", check_pdf_inspect_per_item_errors),
    ("pdf.inspect 限流（TOO_MANY_PAGES/TOO_LARGE/TIMEOUT）", check_pdf_inspect_limits),
    ("pdf.inspect 入参校验", check_pdf_inspect_request_validation),
    ("stack.inspect 只读账本（真值/取走/坏清单/默认根）", check_stack_inspect),
    ("queue.inspect 只读打印队列（快照/空批次/resume/坏 JSON）", check_queue_inspect),
    ("未知 op ⇒ BAD_REQUEST 且不崩", check_unknown_op),
    ("非法 JSON 行 ⇒ BAD_REQUEST id=null", check_invalid_json),
    ("v≠1 / 缺 v / v=true ⇒ BAD_REQUEST", check_bad_version),
    ("缺字段/类型错 ⇒ message 指到字段", check_missing_fields),
    ("EOF ⇒ 退出码 0", check_eof_exit_code),
    ("进程被杀后调用方不挂死", check_killed_engine_does_not_hang),
    ("引擎缺失 ⇒ 启动失败可识别", check_engine_missing),
    ("半帧请求 ⇒ 2s 超时收尾", check_timeout),
    ("AST 扫描 0 处 PySide6/win32print/pythoncom", check_ast_no_print_paths),
]


def main(argv=None):
    argv = list(sys.argv[1:] if argv is None else argv)
    if not ENGINE.exists():
        print(f"FAIL 引擎不存在：{ENGINE}")
        return 1
    print(f"engine = {ENGINE}")
    print(f"python = {PYTHON}")
    print("")
    try:
        prepare_pdf_samples()
    except Exception as exc:
        print(f"FAIL 生成 PDF 样本：{type(exc).__name__}: {exc}")
        cleanup_pdf_samples()
        return 1
    print(f"pdf 样本 = {_PDF_TMPDIR}")
    print("")

    started = time.monotonic()
    try:
        for name, fn in CHECKS:
            try:
                fn()
            except CheckFailure as exc:
                FAILED.append(name)
                print(f"FAIL {name}\n      {exc}")
            except Exception as exc:  # 验收脚本自己炸了也算失败，但要打印类型
                FAILED.append(name)
                print(f"FAIL {name}\n      {type(exc).__name__}: {exc}")
            else:
                PASSED.append(name)
                print(f"PASS {name}")
    finally:
        cleanup_pdf_samples()
    elapsed = time.monotonic() - started
    print("")
    print(f"汇总: PASS {len(PASSED)} / FAIL {len(FAILED)} / 共 {len(CHECKS)}，耗时 {elapsed:.1f}s")
    if FAILED:
        for name in FAILED:
            print(f"  ✗ {name}")
        return 1
    print("ALL PASS")
    return 0


if __name__ == "__main__":
    sys.exit(main())
