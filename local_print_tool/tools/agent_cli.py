#!/usr/bin/env python
# -*- coding: utf-8 -*-
"""
agent_cli.py — 命令行调用本地打印工具的「智能助手接口」（agent_api.py）

给 DSH（或任何本机脚本）用的一条命令入口：不用自己拼 HTTP、不用记端口和令牌
（都从 %APPDATA%\\HN打印工具\\agent_api.json 读）。

典型用法（Windows bash / PowerShell 都行）：

    python tools/agent_cli.py ping
    python tools/agent_cli.py status
    python tools/agent_cli.py tabs
    python tools/agent_cli.py new
    python tools/agent_cli.py add --tab 2 --file "D:/微信/作业.pdf" --duplex on --copies 2
    python tools/agent_cli.py add --new-tab --file a.pdf --file b.docx --remark "3 号楼 201"
    python tools/agent_cli.py set --tab 2 --index 0 --page-range "1-3,5"
    python tools/agent_cli.py set --tab 2 --index 0 --xlsx-selection "A1:F20"
    python tools/agent_cli.py add --new-tab --file 表.xlsx --xlsx-range selection --xlsx-selection "Sheet2!B2:H30"
    python tools/agent_cli.py get --tab 2
    python tools/agent_cli.py rm --tab 2 --index 1
    python tools/agent_cli.py print --tab 2 --yes
    python tools/agent_cli.py call files.add --json "{\\"paths\\":[\\"a.pdf\\"]}"

输出一律是 JSON（UTF-8 原文，不转义中文），成功 exit 0、失败 exit 1 ——
失败时 stdout 里也有 {"ok": false, "error": {...}}，调用方按需解析即可。
"""

from __future__ import annotations

import argparse
import json
import os
import sys

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))

import agent_api  # noqa: E402


def _emit(payload: dict, pretty: bool) -> int:
    text = json.dumps(payload, ensure_ascii=False, indent=2 if pretty else None)
    try:
        sys.stdout.write(text + "\n")
    except UnicodeEncodeError:                        # 老控制台：退回转义输出
        sys.stdout.write(json.dumps(payload, ensure_ascii=True) + "\n")
    return 0 if payload.get("ok") else 1


def _call(op: str, params: dict, args) -> dict:
    return agent_api.request(op, params, timeout=args.timeout)


def _job_options(args) -> dict:
    """命令行里的单文件参数 → options（只放用户真的写了的项）。"""
    opts = {}
    if args.copies is not None:
        opts["copies"] = args.copies
    if args.duplex is not None:
        opts["duplex"] = args.duplex
    if args.duplex_mode is not None:
        opts["duplex_mode"] = args.duplex_mode
    if args.page_range is not None:
        opts["page_range"] = args.page_range
    if args.simplex_pages is not None:
        opts["simplex_pages"] = args.simplex_pages
        opts["simplex_enabled"] = True
    if args.simplex_off:
        opts["simplex_enabled"] = False
    if args.engine is not None:
        opts["engine"] = args.engine
    if args.dpi is not None:
        opts["dpi"] = args.dpi
    if args.remark is not None:
        opts["remark"] = args.remark
    if args.name is not None:
        opts["display_name"] = args.name
    # 表格版式（只对 .xls/.xlsx 有效）：收成一包，与服务端 xlsx_options 同一套键。
    # 只给了地址、没给范围时自动补 print_range=selection —— 「填了地址就是想打这块」是
    # 唯一没有歧义的理解；反过来只给 range=selection 却没地址，服务端会明确报错。
    xlsx = {}
    for attr, key in (("xlsx_range", "print_range"), ("xlsx_selection", "selection"),
                      ("xlsx_sheet", "worksheet"), ("xlsx_paper", "paper"),
                      ("xlsx_orientation", "orientation"), ("xlsx_fit", "fit"),
                      ("xlsx_scale", "scale")):
        value = getattr(args, attr, None)
        if value is not None:
            xlsx[key] = value
    if xlsx:
        if str(xlsx.get("selection") or "").strip() and not xlsx.get("print_range"):
            xlsx["print_range"] = "selection"
        opts["xlsx_options"] = xlsx
    return opts


def _tab_options(args) -> dict:
    opts = {}
    for attr, key in (("delivery", "delivery_enabled"), ("location", "delivery_location"),
                      ("urgency", "urgency"), ("cover_page", "cover_page"),
                      ("cover_price", "cover_page_price"), ("owner", "owner_name"),
                      ("admin_print", "is_admin_print"), ("tab_remark", "remark")):
        value = getattr(args, attr, None)
        if value is not None:
            opts[key] = value
    return opts


def build_parser() -> argparse.ArgumentParser:
    p = argparse.ArgumentParser(description="本地打印工具 · 智能助手接口命令行",
                                formatter_class=argparse.RawDescriptionHelpFormatter,
                                epilog=__doc__)
    p.add_argument("--pretty", action="store_true", help="缩进输出（默认单行 JSON）")
    p.add_argument("--timeout", type=float, default=60.0, help="单次调用超时秒数（默认 60）")
    sub = p.add_subparsers(dest="cmd", required=True)

    sub.add_parser("ping", help="探活（不需要令牌，也不需要程序开着接口）")

    sub.add_parser("status", help="程序/打印机/忙碌状态")
    sub.add_parser("tabs", help="全部标签页摘要")

    g = sub.add_parser("get", help="看一个标签页的明细（含每个文件）")
    g.add_argument("--tab", required=True)

    n = sub.add_parser("new", help="新建标签页")
    n.add_argument("--no-switch", action="store_true", help="建好后切回原标签页")

    a = sub.add_parser("add", help="往标签页加文件")
    a.add_argument("--file", action="append", required=True, dest="files", help="可重复")
    a.add_argument("--tab", help="目标标签页（默认当前页）")
    a.add_argument("--new-tab", action="store_true", help="新建一个标签页再放")
    a.add_argument("--no-switch", action="store_true", help="加完切回原标签页")
    a.add_argument("--copies", type=int)
    a.add_argument("--duplex", choices=["on", "off"])
    a.add_argument("--duplex-mode", choices=["long-edge", "short-edge"])
    a.add_argument("--page-range", help='如 "1-3,5"；空串=全部页')
    a.add_argument("--simplex-pages", help='封面单独打印的页码，如 "1"')
    a.add_argument("--simplex-off", action="store_true", help="取消封面单独打印")
    a.add_argument("--engine", choices=["word", "wps", "libreoffice"])
    a.add_argument("--dpi", type=int, choices=[0, 200, 300, 400, 600])
    a.add_argument("--name", help="显示名（默认文件名）")
    a.add_argument("--remark", help="这个文件的备注")

    s = sub.add_parser("set", help="改某个文件的参数")
    s.add_argument("--tab", help="默认当前页")
    s.add_argument("--index", type=int, required=True, help="文件序号，从 0 开始")
    s.add_argument("--copies", type=int)
    s.add_argument("--duplex", choices=["on", "off"])
    s.add_argument("--duplex-mode", choices=["long-edge", "short-edge"])
    s.add_argument("--page-range")
    s.add_argument("--simplex-pages")
    s.add_argument("--simplex-off", action="store_true")
    s.add_argument("--engine", choices=["word", "wps", "libreoffice"])
    s.add_argument("--dpi", type=int, choices=[0, 200, 300, 400, 600])
    s.add_argument("--name")
    s.add_argument("--remark")

    # 表格版式：add / set 共用同一组开关（与面板、与 files.* 的 xlsx_options 一一对应）
    for node in (a, s):
        node.add_argument("--xlsx-range",
                          choices=["active", "workbook", "ignore_area", "selection"],
                          help="表格打印范围；selection=只打 --xlsx-selection 那块区域")
        node.add_argument("--xlsx-selection",
                          help='选定区域地址，如 "A1:F20" / "Sheet1!A1:F20" / "A1:B2,D5:E9"')
        node.add_argument("--xlsx-sheet", help="只打这张工作表（空=跟随文件的活动表）")
        node.add_argument("--xlsx-paper", help="纸张大小，如 A4")
        node.add_argument("--xlsx-orientation", choices=["portrait", "landscape"])
        node.add_argument("--xlsx-fit", choices=["none", "sheet", "cols", "rows"],
                          help="缩放方式：none=用 --xlsx-scale / sheet=一页宽高 / cols / rows")
        node.add_argument("--xlsx-scale", type=int, help="缩放百分比 10~400（fit=none 时生效）")

    r = sub.add_parser("rm", help="移除某个文件")
    r.add_argument("--tab")
    r.add_argument("--index", type=int, required=True)

    # 文件顺序（属于集合的文件整块移动）
    for _name, _help in (("up", "把某个文件往上挪一格"),
                         ("down", "把某个文件往下挪一格"),
                         ("top", "把某个文件挪到最前面")):
        _p = sub.add_parser(_name, help=_help)
        _p.add_argument("--tab")
        _p.add_argument("--index", type=int, required=True)

    bd = sub.add_parser("bundle", help="把若干文件捆成集合")
    bd.add_argument("--tab")
    bd.add_argument("--index", type=int, action="append", required=True, dest="indices",
                    help="可重复，至少两个")
    bd.add_argument("--label", help="集合标签（如「图纸」），可省")

    ub = sub.add_parser("unbundle", help="解绑整个集合")
    ub.add_argument("--tab")
    ub.add_argument("--bundle-id")
    ub.add_argument("--index", type=int, help="也可以用成员的下标")

    bl = sub.add_parser("bundles", help="列出集合与成员")
    bl.add_argument("--tab")

    c = sub.add_parser("clear", help="清空标签页里的文件（保留标签页）")
    c.add_argument("--tab")
    d = sub.add_parser("del", help="删除整个标签页")
    d.add_argument("--tab", required=True)
    d.add_argument("--force", action="store_true", help="连已冻结（出过订单）的也删")

    t = sub.add_parser("tabset", help="改标签页的附加服务/归属/备注")
    t.add_argument("--tab")
    t.add_argument("--delivery", type=lambda v: v.lower() in ("1", "true", "yes", "on"))
    t.add_argument("--location", help="派送地点，如 图书馆")
    t.add_argument("--urgency", choices=["低", "中", "高"])
    t.add_argument("--cover-page", type=lambda v: v.lower() in ("1", "true", "yes", "on"))
    t.add_argument("--cover-price", type=float)
    t.add_argument("--owner", help="订单归属成员姓名")
    t.add_argument("--admin-print", type=lambda v: v.lower() in ("1", "true", "yes", "on"))
    t.add_argument("--tab-remark")

    pr = sub.add_parser("print", help="开始打印（真的出纸，必须加 --yes）")
    pr.add_argument("--tab")
    pr.add_argument("--yes", action="store_true", help="确认开始打印")

    call = sub.add_parser("call", help="直接调一个 op（原始 JSON 参数）")
    call.add_argument("op")
    call.add_argument("--json", default="{}", help="params 的 JSON 字符串")

    cl = sub.add_parser("cloud", help="看云端订单数据（只读、不限时间）")
    cl.add_argument("--order", help="订单号（HN20261105-0015）或 order_id")
    cl.add_argument("--status", help="逗号分隔：sent,failed,timeout,abandoned,canceled…")
    cl.add_argument("--source", choices=["wechat", "app", "local", "cloud"])
    cl.add_argument("--owner", help="归属名（模糊匹配）")
    cl.add_argument("--file", help="文件名（模糊匹配）")
    cl.add_argument("--since", help='起始时间，如 "2026-11-01" 或 "2026-11-01 08:00:00"')
    cl.add_argument("--until", help='截止时间（含），格式同上')
    cl.add_argument("--limit", type=int, default=200, help="1..1000，默认 200")
    cl.add_argument("--offset", type=int, default=0)
    return p


def main(argv=None) -> int:
    args = build_parser().parse_args(argv)
    cmd = args.cmd

    if cmd == "ping":
        return _emit(agent_api.ping(), args.pretty)

    if cmd == "call":
        try:
            params = json.loads(args.json or "{}")
        except ValueError as e:
            return _emit({"ok": False, "error": {"code": "bad_params",
                                                "message": f"--json 不是合法 JSON: {e}"}}, args.pretty)
        return _emit(_call(args.op, params, args), args.pretty)

    if cmd == "status":
        return _emit(_call("status", {}, args), args.pretty)
    if cmd == "tabs":
        return _emit(_call("tabs.list", {}, args), args.pretty)
    if cmd == "get":
        return _emit(_call("tabs.get", {"tab": args.tab}, args), args.pretty)
    if cmd == "new":
        return _emit(_call("tabs.create", {"switch": not args.no_switch}, args), args.pretty)
    if cmd == "add":
        params = {"paths": list(args.files), "switch": not args.no_switch}
        if args.new_tab:
            params["new_tab"] = True
        elif args.tab:
            params["tab"] = args.tab
        opts = _job_options(args)
        if opts:
            params["options"] = opts
        return _emit(_call("files.add", params, args), args.pretty)
    if cmd == "set":
        params = {"index": args.index}
        if args.tab:
            params["tab"] = args.tab
        params.update(_job_options(args))
        return _emit(_call("files.update", params, args), args.pretty)
    if cmd == "rm":
        params = {"index": args.index}
        if args.tab:
            params["tab"] = args.tab
        return _emit(_call("files.remove", params, args), args.pretty)
    if cmd in ("up", "down", "top"):
        params = {"index": args.index}
        if args.tab:
            params["tab"] = args.tab
        if cmd == "top":
            params["position"] = "top"
        else:
            params["delta"] = -1 if cmd == "up" else 1
        return _emit(_call("files.reorder", params, args), args.pretty)
    if cmd == "bundle":
        params = {"indices": list(args.indices)}
        if args.tab:
            params["tab"] = args.tab
        if args.label:
            params["label"] = args.label
        return _emit(_call("files.bundle", params, args), args.pretty)
    if cmd == "unbundle":
        params = {}
        if args.tab:
            params["tab"] = args.tab
        if args.bundle_id:
            params["bundle_id"] = args.bundle_id
        if args.index is not None:
            params["index"] = args.index
        return _emit(_call("files.unbundle", params, args), args.pretty)
    if cmd == "bundles":
        params = {"tab": args.tab} if args.tab else {}
        return _emit(_call("bundles.list", params, args), args.pretty)
    if cmd == "clear":
        params = {"tab": args.tab} if args.tab else {}
        return _emit(_call("tabs.clear", params, args), args.pretty)
    if cmd == "del":
        return _emit(_call("tabs.delete", {"tab": args.tab, "force": args.force}, args), args.pretty)
    if cmd == "tabset":
        params = _tab_options(args)
        if args.tab:
            params["tab"] = args.tab
        return _emit(_call("tabs.update", params, args), args.pretty)
    if cmd == "print":
        params = {"confirm": bool(args.yes)}
        if args.tab:
            params["tab"] = args.tab
        return _emit(_call("tabs.print", params, args), args.pretty)
    if cmd == "cloud":
        params = {}
        for key in ("order", "status", "source", "owner", "file", "since", "until"):
            val = getattr(args, key, None)
            if val:
                params[key] = val
        if args.limit is not None:
            params["limit"] = args.limit
        if args.offset:
            params["offset"] = args.offset
        return _emit(_call("cloud.orders", params, args), args.pretty)

    return _emit({"ok": False, "error": {"code": "bad_command", "message": cmd}}, args.pretty)


if __name__ == "__main__":
    sys.exit(main())
