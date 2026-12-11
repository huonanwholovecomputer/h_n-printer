#!/usr/bin/env python3
"""engine_cli.py — 纯逻辑打印引擎的 stdio 行式 JSON-RPC（v1）。

设计约束（见 desktop_dotnet/contract/engine-api.v1.md）：

  · 一行一个请求、一行一个响应；stdout **只许**出协议帧，任何日志走 stderr。
  · 全部 op 只读：不碰打印机、不碰任何 GUI / 打印驱动库、不落盘配置。
  · 坏行（非法 JSON / 缺 v 或 op / v≠1）回 BAD_REQUEST 后继续服务，**不崩不退出**。
  · stdin EOF ⇒ 干净退出 0。

调用方式（两种都支持，缺一不可）：

    python -m local_print_tool.engine_cli      # 仓库根为 cwd（namespace package）
    python local_print_tool/engine_cli.py      # 直接跑脚本

为什么要把「自己所在目录」插进 sys.path：`local_print_tool/` 没有 `__init__.py`
（PEP 420 namespace package），`-m` 方式下 sys.path[0] 是仓库根，
`import manual_duplex` 会找不到 —— 这两种入口都必须能起来，所以统一在这里补路径。
"""

from __future__ import annotations

import json
import os
import sys
import traceback

# --- 路径自举：先把自己所在目录放进 sys.path，再 import 同目录的纯逻辑模块 -------------
_HERE = os.path.dirname(os.path.abspath(__file__))
if _HERE not in sys.path:
    sys.path.insert(0, _HERE)

import manual_duplex  # noqa: E402  （必须在 sys.path 补好之后）

ENGINE_VERSION = "1"
API_VERSION = 1
# 契约里**不开放任何打印 op**：这张表就是白名单，别往里加打印动作。
OPS = ("ping", "plan.duplex", "sheets.count", "price.calc")

# 防御性上限：纯逻辑引擎，别让一条超大请求把调用方的内存拖死。
MAX_PAGES = 20000
MAX_COPIES = 1000
MAX_PAGE_NUMBER = 1_000_000


class BadRequest(Exception):
    """参数/协议错误 ⇒ 回 BAD_REQUEST，并把 message 指到具体字段。"""


# ============================================================
# 校验小工具：所有报错都带字段路径，调用方（C# 客户端 / 操作员）能一眼看出哪错了
# ============================================================
_MISSING = object()


def _fail(message: str) -> None:
    raise BadRequest(message)


def _as_object(value, path):
    if not isinstance(value, dict):
        _fail(f"{path}: expected an object")
    return value


def _as_array(value, path):
    if not isinstance(value, list):
        _fail(f"{path}: expected an array")
    return value


def _as_string(value, path, default=_MISSING):
    if value is _MISSING or value is None:
        if default is not _MISSING:
            return default
        _fail(f"{path}: expected a string")
    if not isinstance(value, str):
        _fail(f"{path}: expected a string")
    return value


def _as_bool(value, path, default=_MISSING):
    if value is _MISSING:
        if default is not _MISSING:
            return default
        _fail(f"{path}: expected a boolean")
    if not isinstance(value, bool):
        _fail(f"{path}: expected a boolean")
    return value


def _as_optional_bool(value, path):
    """三态：缺失/None ⇒ None（交给下层默认值），否则必须是 bool。"""
    if value is None:
        return None
    return _as_bool(value, path)


def _as_int(value, path, *, default=_MISSING, minimum=None, maximum=None):
    if value is _MISSING or value is None:
        if default is not _MISSING:
            return default
        _fail(f"{path}: expected an integer")
    if isinstance(value, bool) or not isinstance(value, int):
        _fail(f"{path}: expected an integer")
    if minimum is not None and value < minimum:
        _fail(f"{path}: must be >= {minimum} (got {value})")
    if maximum is not None and value > maximum:
        _fail(f"{path}: must be <= {maximum} (got {value})")
    return value


def _as_number(value, path, default=_MISSING):
    if value is _MISSING or value is None:
        if default is not _MISSING:
            return default
        _fail(f"{path}: expected a number")
    if isinstance(value, bool) or not isinstance(value, (int, float)):
        _fail(f"{path}: expected a number")
    return float(value)


def _as_pages(value, path, *, required=False):
    """1-based 正整数页码数组（空数组合法：下层会给出「没有页面可打」的 notes）。"""
    if value is None:
        _fail(f"{path}: expected an array of page numbers")
    pages = _as_array(value, path)
    if len(pages) > MAX_PAGES:
        _fail(f"{path}: too many pages (>{MAX_PAGES})")
    out: list[int] = []
    for index, page in enumerate(pages):
        if isinstance(page, bool) or not isinstance(page, int):
            _fail(f"{path}[{index}]: expected an integer page number")
        if page < 1 or page > MAX_PAGE_NUMBER:
            _fail(f"{path}[{index}]: page numbers are 1-based (got {page})")
        out.append(page)
    if required and not out:
        _fail(f"{path}: at least one page required")
    return out


def _as_page_selection(value, path):
    """「部分页单面」的入参：页码数组或现成的范围串（'1,3-5'）都收，统一转成范围串。

    printer_config.calc_cost / manual_duplex 的 simplex_pages 参数吃的是字符串，
    这里只在入口处做一次转换，别让两套表示散落进引擎内部。
    """
    if value is None:
        return ""
    if isinstance(value, str):
        return value
    pages = _as_pages(value, path)
    return ",".join(str(p) for p in sorted(set(pages)))


def _as_first(value):
    if value is None:
        return manual_duplex.FIRST_ODD
    first = _as_string(value, "args.first")
    if first not in (manual_duplex.FIRST_ODD, manual_duplex.FIRST_EVEN):
        _fail("args.first: expected 'odd' or 'even'")
    return first


# ============================================================
# 结果映射：camelCase（与 C# 契约 / parity 夹具逐字段一致）
# ============================================================
def _slot_to_json(slot):
    return {
        "label": slot.label,
        "page": slot.page,
        "sheet": slot.sheet_index,
        "rot": bool(slot.rotate),
    }


def _plan_to_json(plan):
    return {
        "sheets": [
            {
                "label": sheet.label,
                "a": sheet.side_a,
                "b": sheet.side_b,
                "rot": bool(sheet.rotate_second),
            }
            for sheet in plan.sheets
        ],
        "firstPass": [_slot_to_json(slot) for slot in plan.first_pass],
        "secondPass": [_slot_to_json(slot) for slot in plan.second_pass],
        "sheetCount": plan.sheet_count,
        "blankSlotsFirst": plan.blank_slots_first,
        "blankSlotsSecond": plan.blank_slots_second,
        "copies": plan.copies,
        "first": plan.first,
        "reverseSecond": bool(plan.reverse_second),
        "notes": list(plan.notes),
    }


# ============================================================
# op 实现（全部只读）
# ============================================================
def _op_ping(args):
    # args 忽略（保留字段，便于将来做握手扩展）
    return {
        "engine": "python",
        "version": ENGINE_VERSION,
        "apiVersion": API_VERSION,
        "ops": list(OPS),
        "pid": os.getpid(),
    }


def _file_plan_from_json(item, path):
    spec = _as_object(item, path)
    label = _as_string(spec.get("label", ""), f"{path}.label")
    pages = _as_pages(spec.get("pages"), f"{path}.pages")
    duplex = _as_bool(spec.get("duplex", True), f"{path}.duplex")
    second_rotate = None
    if "secondRotate" in spec:
        second_rotate = _as_optional_bool(spec["secondRotate"], f"{path}.secondRotate")
    return manual_duplex.FilePlan(label, pages, duplex, second_rotate)


def _op_plan_duplex(args):
    copies = _as_int(args.get("copies", 1), "args.copies", minimum=1, maximum=MAX_COPIES)
    first = _as_first(args.get("first"))
    reverse_second = _as_bool(args.get("reverseSecond", True), "args.reverseSecond")
    second_rotate_180 = _as_bool(args.get("secondRotate180", True), "args.secondRotate180")

    file_plans = None
    from_pages = args.get("fromPages")
    if from_pages is not None:
        # 封面拆单入口：一份文件 → 若干条计划（单面段/双面段），再整体排两趟。
        spec = _as_object(from_pages, "args.fromPages")
        if args.get("files") not in (None, []):
            _fail("args.files: must be omitted when args.fromPages is used")
        label = _as_string(spec.get("label", ""), "args.fromPages.label")
        pages = _as_pages(spec.get("pages"), "args.fromPages.pages")
        duplex = _as_bool(spec.get("duplex", True), "args.fromPages.duplex")
        simplex_pages = _as_pages(
            spec.get("simplexPages", []), "args.fromPages.simplexPages"
        )
        second_rotate = _as_optional_bool(
            spec.get("secondRotate"), "args.fromPages.secondRotate"
        )
        file_plans = manual_duplex.file_plans_for_pages(
            label, pages, duplex, simplex_pages, second_rotate
        )
    else:
        files = _as_array(args.get("files", []), "args.files")
        file_plans = [
            _file_plan_from_json(item, f"args.files[{index}]")
            for index, item in enumerate(files)
        ]

    plan = manual_duplex.plan_passes(
        file_plans, copies, first, reverse_second, second_rotate_180
    )
    result = _plan_to_json(plan)
    if from_pages is not None:
        result["filePlans"] = [
            {
                "label": fp.label,
                "pages": list(fp.pages),
                "duplex": bool(fp.duplex),
                "secondRotate": fp.second_rotate,
            }
            for fp in file_plans
        ]
    return result


def _op_sheets_count(args):
    pages = _as_pages(args.get("pages"), "args.pages")
    simplex_pages = _as_pages(args.get("simplexPages", []), "args.simplexPages")
    duplex_sheets, single_sheets = manual_duplex.charge_units(pages, simplex_pages)
    return {
        "sheetCount": manual_duplex.count_sheets(pages, simplex_pages),
        "duplexSheets": duplex_sheets,
        "singleSheets": single_sheets,
    }


def _op_price_calc(args):
    # printer_config 会连带 import 打印侧模块（它对打印驱动库是惰性 import，实测加载后
    # sys.modules 里也没有任何打印驱动模块）。这里**延迟导入**：ping / plan.duplex /
    # sheets.count 不碰计价模块，引擎启动保持轻量，也不给打印路径在启动阶段被拉起的机会。
    import printer_config  # noqa: WPS433 （故意的局部导入）

    page_count = _as_int(args.get("pageCount"), "args.pageCount", minimum=0)
    copies = _as_int(args.get("copies", 1), "args.copies", minimum=1, maximum=MAX_COPIES)
    duplex = _as_string(args.get("duplex", "on"), "args.duplex")
    if duplex not in ("on", "off"):
        _fail("args.duplex: expected 'on' or 'off'")
    simplex_price = _as_number(args.get("simplexPrice", 0.2), "args.simplexPrice")
    duplex_price = _as_number(args.get("duplexPrice", 0.3), "args.duplexPrice")
    page_range = _as_string(args.get("pageRange", ""), "args.pageRange")
    simplex_pages = _as_page_selection(args.get("simplexPages"), "args.simplexPages")

    cost, formula = printer_config.calc_cost(
        page_count, copies, duplex, simplex_price, duplex_price, page_range, simplex_pages
    )
    return {"cost": round(float(cost), 6), "formula": formula}


_HANDLERS = {
    "ping": _op_ping,
    "plan.duplex": _op_plan_duplex,
    "sheets.count": _op_sheets_count,
    "price.calc": _op_price_calc,
}


# ============================================================
# 信封 / 主循环
# ============================================================
def _error_response(request_id, message):
    return {
        "v": API_VERSION,
        "id": request_id,
        "ok": False,
        "error": {"code": "BAD_REQUEST", "message": message},
    }


def handle_request(request):
    """一条已解析的请求 → 响应 dict（纯函数，便于单测）。"""
    if not isinstance(request, dict):
        return _error_response(None, "request: expected a JSON object")

    request_id = request.get("id")
    version = request.get("v")
    if isinstance(version, bool) or version != API_VERSION:
        return _error_response(
            request_id, f"v: unsupported protocol version (expected {API_VERSION})"
        )

    op = request.get("op")
    if not isinstance(op, str) or not op:
        return _error_response(request_id, "op: missing or not a string")

    args = request.get("args")
    if args is None:
        args = {}
    if not isinstance(args, dict):
        return _error_response(request_id, "args: expected an object")

    handler = _HANDLERS.get(op)
    if handler is None:
        return _error_response(request_id, f"op: unknown op {op!r}")

    try:
        result = handler(args)
    except BadRequest as exc:
        return _error_response(request_id, str(exc))
    except Exception as exc:  # 引擎内部异常也不许崩：转成结构化错误，堆栈只进 stderr
        traceback.print_exc(file=sys.stderr)
        return _error_response(request_id, f"{op}: internal error: {exc}")

    return {"v": API_VERSION, "id": request_id, "ok": True, "result": result}


def handle_line(line):
    """一行文本 → 响应 dict；空行返回 None（不回帧）。"""
    text = line.strip()
    if not text:
        return None
    try:
        request = json.loads(text)
    except Exception as exc:
        return _error_response(None, f"request: invalid JSON ({exc})")
    return handle_request(request)


def _emit(stream, payload):
    data = json.dumps(payload, ensure_ascii=False, separators=(",", ":")).encode("utf-8")
    stream.write(data + b"\n")
    stream.flush()


def main(argv=None):
    stdout = getattr(sys.stdout, "buffer", None)
    if stdout is None:  # 极端重定向下退化成文本写，仍然一行一帧
        stdout = sys.stdout
        emit = lambda payload: (
            stdout.write(json.dumps(payload, ensure_ascii=False) + "\n") or stdout.flush()
        )
    else:
        emit = lambda payload: _emit(stdout, payload)

    try:
        for raw in sys.stdin.buffer:
            try:
                line = raw.decode("utf-8")
            except UnicodeDecodeError as exc:
                emit(_error_response(None, f"request: invalid UTF-8 ({exc.reason})"))
                continue
            response = handle_line(line)
            if response is None:
                continue
            emit(response)
    except BrokenPipeError:
        # 调用方先走了：安静退出，别往 stderr 甩堆栈。
        return 0
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
