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
import threading
import time
import traceback

# --- 路径自举：先把自己所在目录放进 sys.path，再 import 同目录的纯逻辑模块 -------------
_HERE = os.path.dirname(os.path.abspath(__file__))
if _HERE not in sys.path:
    sys.path.insert(0, _HERE)

import manual_duplex  # noqa: E402  （必须在 sys.path 补好之后）

ENGINE_VERSION = "1"
# 信封版本恒为 1：v1 内**追加** op 不动信封，只升 apiVersion。
ENVELOPE_VERSION = 1
# apiVersion 2（2026-12-12）：v1 信封内**追加** pdf.inspect，既有 op 字段一个不改。
# apiVersion 3（2026-12-12）：追加只读 stack.inspect（攒批纸叠账本），为 C# 只读攒批窗提供数据。
# apiVersion 4（2026-12-12）：追加只读 queue.inspect（本机打印队列 / 排队原因），填攒批窗右栏。
API_VERSION = 4
# 契约里**不开放任何打印 op**：这张表就是白名单，别往里加打印动作。
OPS = ("ping", "plan.duplex", "sheets.count", "price.calc", "pdf.inspect",
       "stack.inspect", "queue.inspect")

# 防御性上限：纯逻辑引擎，别让一条超大请求把调用方的内存拖死。
MAX_PAGES = 20000
MAX_COPIES = 1000
MAX_PAGE_NUMBER = 1_000_000

# pdf.inspect 的默认预算（可由 args 覆盖；契约见 engine-api.v1.md §4.5）
PDF_INSPECT_MAX_PATHS = 200
PDF_INSPECT_DEFAULT_MAX_BYTES = 200 * 1024 * 1024   # 200 MB
PDF_INSPECT_DEFAULT_MAX_PAGES = 2000
PDF_INSPECT_DEFAULT_TIMEOUT_S = 2.0
PDF_INSPECT_MAX_TIMEOUT_S = 60.0

# queue.inspect 的防御上限：真实队列只有个位数，超过这个数说明配置被写坏了；
# 只截断返回，不修改文件。
QUEUE_MAX_ITEMS = 200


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


def _pdf_item_start(path):
    """一条 pdf.inspect item 的初始形状（错误也永远是 item，不抛整条请求）。"""
    return {
        "path": path,
        "pages": None,
        "landscapePages": [],
        "encrypted": False,
        "elapsedMs": 0,
        "error": None,
    }


def _pdf_finish(item, started, code=None, message=None):
    item["elapsedMs"] = max(0, int(round((time.monotonic() - started) * 1000)))
    if code is not None:
        item["error"] = {"code": code, "message": message or code}
    return item


def _stat_with_budget(path, remaining_seconds):
    """在**可放弃的线程**里做一次 stat，最多等 ``remaining_seconds``。

    为什么不能直接 `os.path.exists()`：坏 UNC / 不可达主机的 stat 实测可阻塞 4~25 s，
    远超 `pdf.inspect` 的 timeoutSeconds；在主线程里调时 deadline 根本等不到检查机会，
    调用方只会看到**整条** TIMEOUT（而不是逐条 NOT_FOUND）。放进 daemon 线程后，
    预算一耗尽就返回 None —— 卡住的系统调用随进程退出一起丢，不阻塞收尸。

    Returns:
        dict(kind="file"|"directory"|"missing"|"error", size=?, message=?) 或 None（超预算）。
    """
    result = {}

    def work():
        try:
            if os.path.isdir(path):
                result["kind"] = "directory"
            elif not os.path.exists(path):
                result["kind"] = "missing"
            else:
                result["kind"] = "file"
                result["size"] = os.path.getsize(path)
        except (OSError, ValueError) as exc:
            result["kind"] = "error"
            result["message"] = str(exc)

    worker = threading.Thread(target=work, name="hn-pdf-stat", daemon=True)
    worker.start()
    worker.join(max(0.0, remaining_seconds))
    if worker.is_alive():
        return None
    return result


def _inspect_one_pdf(path, max_bytes, max_pages, timeout_seconds, pymupdf):
    """只读检视一份 PDF；任何异常都收敛成 item 里的 error，绝不外抛。"""
    started = time.monotonic()
    deadline = started + timeout_seconds
    item = _pdf_item_start(path)

    if not isinstance(path, str) or not path.strip():
        return _pdf_finish(item, started, "BAD_PATH", "path must be a non-empty string")
    if not os.path.isabs(path):
        return _pdf_finish(item, started, "BAD_PATH", "path must be absolute")

    # stat 本身必须受预算约束（坏 UNC 不在主线程阻塞，见 _stat_with_budget）。
    remaining = deadline - time.monotonic()
    if remaining <= 0:
        return _pdf_finish(item, started, "TIMEOUT", f"exceeded {timeout_seconds}s budget")
    stat = _stat_with_budget(path, remaining)
    if stat is None:
        return _pdf_finish(
            item, started, "TIMEOUT",
            f"exceeded {timeout_seconds}s budget while stat'ing path",
        )
    if stat["kind"] == "directory":
        return _pdf_finish(item, started, "DIRECTORY", "path is a directory")
    if stat["kind"] == "missing":
        return _pdf_finish(item, started, "NOT_FOUND", "file does not exist")
    if stat["kind"] == "error":
        return _pdf_finish(item, started, "BAD_PATH", f"cannot stat path: {stat['message']}")
    file_size = stat["size"]

    if file_size > max_bytes:
        return _pdf_finish(
            item, started, "TOO_LARGE",
            f"file is {file_size} bytes (limit {max_bytes})",
        )
    if os.path.splitext(path)[1].lower() != ".pdf":
        return _pdf_finish(item, started, "NOT_PDF", "file extension is not .pdf")
    if time.monotonic() > deadline:
        return _pdf_finish(item, started, "TIMEOUT", f"exceeded {timeout_seconds}s budget")

    try:
        document = pymupdf.open(path)   # 只读打开；不写、不重命名、不移动
    except Exception as exc:            # PyMuPDF 的异常类型因版本而异，统一按「打不开」处理
        return _pdf_finish(item, started, "CORRUPT", f"cannot open PDF: {exc}")

    try:
        if getattr(document, "needs_pass", False) or getattr(document, "is_encrypted", False):
            item["encrypted"] = True
            return _pdf_finish(item, started, "ENCRYPTED", "PDF is encrypted / password protected")

        try:
            page_count = int(document.page_count)
        except Exception as exc:
            return _pdf_finish(item, started, "CORRUPT", f"cannot read page count: {exc}")

        item["pages"] = page_count
        if page_count > max_pages:
            return _pdf_finish(
                item, started, "TOO_MANY_PAGES",
                f"{page_count} pages exceeds limit {max_pages}",
            )

        landscape = []
        page_index = 0
        try:
            for page_index in range(page_count):
                if time.monotonic() > deadline:
                    item["landscapePages"] = landscape
                    return _pdf_finish(
                        item, started, "TIMEOUT",
                        f"exceeded {timeout_seconds}s budget after {page_index} pages",
                    )
                page_rect = document[page_index].rect
                if page_rect.width > page_rect.height:
                    landscape.append(page_index + 1)
        except Exception as exc:
            item["landscapePages"] = landscape
            return _pdf_finish(
                item, started, "ERROR",
                f"failed while scanning page {page_index + 1}: {exc}",
            )

        item["landscapePages"] = landscape
        return _pdf_finish(item, started)
    finally:
        try:
            document.close()
        except Exception:
            pass


def _op_pdf_inspect(args):
    """只读检视一批 PDF：页数 + 横向页号（1-based）。每条 path 独立成败，互不影响。"""
    paths = _as_array(args.get("paths"), "args.paths")
    if len(paths) > PDF_INSPECT_MAX_PATHS:
        _fail(f"args.paths: at most {PDF_INSPECT_MAX_PATHS} entries allowed")
    for index, path in enumerate(paths):
        if not isinstance(path, str):
            _fail(f"args.paths[{index}]: expected a string")

    max_bytes = _as_int(
        args.get("maxBytes", PDF_INSPECT_DEFAULT_MAX_BYTES),
        "args.maxBytes", minimum=1,
    )
    max_pages = _as_int(
        args.get("maxPages", PDF_INSPECT_DEFAULT_MAX_PAGES),
        "args.maxPages", minimum=1,
    )
    timeout_seconds = _as_number(
        args.get("timeoutSeconds", PDF_INSPECT_DEFAULT_TIMEOUT_S),
        "args.timeoutSeconds",
    )
    if timeout_seconds <= 0:
        _fail("args.timeoutSeconds: must be > 0")
    if timeout_seconds > PDF_INSPECT_MAX_TIMEOUT_S:
        _fail(f"args.timeoutSeconds: must be <= {PDF_INSPECT_MAX_TIMEOUT_S:g}")

    # PyMuPDF **只在这个 op 里惰性导入**：ping/plan.duplex/sheets.count/price.calc 都不加载 fitz。
    try:
        import pymupdf
    except Exception as exc:
        message = f"PyMuPDF unavailable: {exc}"
        return {"items": [dict(_pdf_item_start(path), error={"code": "ERROR", "message": message})
                          for path in paths]}

    items = [
        _inspect_one_pdf(path, max_bytes, max_pages, timeout_seconds, pymupdf)
        for path in paths
    ]
    return {"items": items}


def _op_stack_inspect(args):
    """只读查看「攒批模式」当前还欠第 2 趟的纸叠账本（不打印、不落盘、不改任何状态）。

    数据源与 GUI 同源：`paths.duplex_stack_dir()` 下的批次目录 + `duplex_stack.load_manifest`。
    为了让测试能喂沙箱目录，接受显式 `storeRoot`（必须是绝对路径）；不给则用 %APPDATA%
    下的正式目录。**默认路径刻意不用 `paths.duplex_stack_dir()`**：那个函数会 `makedirs`，
    而这个 op 承诺零副作用（不许因为"看一眼"就在用户目录里建目录）。
    """
    import duplex_stack  # 局部导入：ping/plan.duplex/sheets.count/price.calc 不加载账本模块

    raw_root = args.get("storeRoot")
    if raw_root is None:
        base = os.environ.get("APPDATA") or os.path.expanduser("~")
        root = os.path.join(base, "HN打印工具", "duplex_stack")
    else:
        root = _as_string(raw_root, "args.storeRoot")
        if not os.path.isabs(root):
            _fail("args.storeRoot: must be an absolute path")
    root = os.path.abspath(root)

    result = {
        "storeRoot": root,
        "hasBatch": False,
        "batchId": "",
        "capacity": duplex_stack.DEFAULT_CAPACITY,
        "warnAfterSec": duplex_stack.DEFAULT_WARN_AFTER_SEC,
        "first": manual_duplex.FIRST_ODD,
        "rotate": None,
        "tainted": False,
        "taintReason": "",
        "pass2Inflight": False,
        "entryCount": 0,
        "totalSheets": 0,
        "presentSheetCount": 0,
        "originalSheetCount": 0,
        "takenSheetCount": 0,
        "remaining": duplex_stack.DEFAULT_CAPACITY,
        "entries": [],
    }

    found = duplex_stack.find_pending_batch(root)
    if found is None:
        return result

    batch_dir, stack = found
    result.update({
        "hasBatch": True,
        "batchId": str(stack.batch_id or os.path.basename(batch_dir) or ""),
        "capacity": int(stack.capacity),
        "warnAfterSec": int(stack.warn_after_sec),
        "first": str(stack.first or manual_duplex.FIRST_ODD),
        "rotate": None if stack.rotate is None else bool(stack.rotate),
        "tainted": bool(stack.tainted),
        "taintReason": str(getattr(stack, "taint_reason", "") or ""),
        "pass2Inflight": bool(stack.pass2_inflight_active()),
        "entryCount": int(stack.count),
        "totalSheets": int(stack.total_sheets),
        "presentSheetCount": int(stack.present_sheet_count),
        "originalSheetCount": int(stack.original_sheets_count),
        "takenSheetCount": int(stack.taken_sheet_count),
        "remaining": int(stack.remaining),
        "entries": [_stack_entry_json(entry) for entry in stack.entries],
    })
    return result


def _stack_entry_json(entry):
    """一单纸叠的只读视图（字段口径全部来自 duplex_stack.StackEntry，别另算）。"""
    plans = []
    for index, plan in enumerate(entry.file_plans or []):
        if not isinstance(plan, dict):
            continue
        pages = []
        for page in (plan.get("pages") or []):
            if isinstance(page, int) and not isinstance(page, bool):
                pages.append(page)
        second_rotate = plan.get("second_rotate")
        plans.append({
            "label": str(plan.get("label", "") or ""),
            "pages": pages,
            "duplex": bool(plan.get("duplex", True)),
            "secondRotate": second_rotate if isinstance(second_rotate, bool) else None,
            "taken": bool(entry.is_plan_taken(index)),
            "secondBlank": bool(entry.plan_blank_second(index)),
            "secondPages": entry.plan_second_pages(index),
        })
    return {
        "seq": int(entry.seq or 0),
        "title": str(entry.title or ""),
        "orderNumber": str(entry.order_number or ""),
        "state": str(entry.state or ""),
        "pageCount": int(entry.page_count or 0),
        "sheetCount": int(entry.sheet_count or 0),
        "presentSheets": int(entry.present_sheet_value()),
        "originalSheets": int(entry.original_sheet_value()),
        "takenPlans": sorted({
            int(x) for x in (entry.taken_plans or [])
            if isinstance(x, int) and not isinstance(x, bool)
        }),
        "rotate": bool(entry.rotate),
        "createdAt": str(entry.created_at or ""),
        "filePlans": plans,
    }


def _op_queue_inspect(args):
    """只读查看「本机打印队列」（`print_config.json` 里的 print_queue 快照）。

    这是**落盘形态**，与 GUI「🖨 打印列表」同源：打印机忙时排进去的批次；`resume=true`
    表示是重启后从磁盘捡回来的，必须等操作员点「▶ 继续队列」才会开打（绝不自动出纸）。
    读的是配置文件的只读快照，不构造 PrinterConfig、不落盘、不改任何状态。
    """
    raw_path = args.get("configPath")
    if raw_path is None:
        base = os.environ.get("APPDATA") or os.path.expanduser("~")
        path = os.path.join(base, "HN打印工具", "print_config.json")
    else:
        path = _as_string(raw_path, "args.configPath")
        if not os.path.isabs(path):
            _fail("args.configPath: must be an absolute path")
    path = os.path.abspath(path)

    result = {
        "configPath": path,
        "exists": os.path.isfile(path),
        "readable": False,
        "error": None,
        "hasQueue": False,
        "stackMode": False,
        "count": 0,
        "truncated": False,
        "items": [],
    }
    if not result["exists"]:
        return result

    try:
        with open(path, "r", encoding="utf-8") as fh:
            data = json.load(fh)
    except (OSError, ValueError) as exc:
        result["error"] = f"{type(exc).__name__}: {exc}"
        return result

    result["readable"] = True
    if not isinstance(data, dict):
        result["error"] = "config root is not an object"
        return result

    result["stackMode"] = bool(data.get("duplex_stack_mode", False))
    queue = data.get("print_queue")
    if not isinstance(queue, list):
        return result

    items = []
    for raw in queue:
        if not isinstance(raw, dict):
            continue
        jobs = [j for j in (raw.get("jobs") or []) if isinstance(j, dict)]
        if not jobs:
            continue
        try:
            item_id = int(raw.get("id") or 0)
        except (TypeError, ValueError):
            item_id = 0
        try:
            created = float(raw.get("created") or 0.0)
        except (TypeError, ValueError):
            created = 0.0
        job_rows = []
        for job in jobs:
            name = str(job.get("display_name") or "").strip()
            if not name:
                name = os.path.basename(str(job.get("file_path") or ""))
            try:
                page_count = int(job.get("page_count") or 0)
            except (TypeError, ValueError):
                page_count = 0
            try:
                copies = int(job.get("copies") or 1)
            except (TypeError, ValueError):
                copies = 1
            job_rows.append({
                "label": name,
                "pageCount": max(0, page_count),
                "pageRange": str(job.get("page_range") or ""),
                "copies": max(1, copies),
                "duplex": str(job.get("duplex") or "on"),
            })
        items.append({
            "id": item_id,
            "tab": str(raw.get("tab") or ""),
            "created": created,
            "resume": bool(raw.get("resume", True)),
            "jobCount": len(job_rows),
            "pageCount": sum(row["pageCount"] for row in job_rows),
            "jobs": job_rows,
        })

    items.sort(key=lambda row: (row["id"], row["created"]))
    result["count"] = len(items)
    if len(items) > QUEUE_MAX_ITEMS:
        result["truncated"] = True
        items = items[:QUEUE_MAX_ITEMS]
    result["hasQueue"] = bool(items)
    result["items"] = items
    return result


_HANDLERS = {
    "ping": _op_ping,
    "plan.duplex": _op_plan_duplex,
    "sheets.count": _op_sheets_count,
    "price.calc": _op_price_calc,
    "pdf.inspect": _op_pdf_inspect,
    "stack.inspect": _op_stack_inspect,
    "queue.inspect": _op_queue_inspect,
}


# ============================================================
# 信封 / 主循环
# ============================================================
def _error_response(request_id, message):
    return {
        "v": ENVELOPE_VERSION,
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
    if isinstance(version, bool) or version != ENVELOPE_VERSION:
        return _error_response(
            request_id, f"v: unsupported protocol version (expected {ENVELOPE_VERSION})"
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

    return {"v": ENVELOPE_VERSION, "id": request_id, "ok": True, "result": result}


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
