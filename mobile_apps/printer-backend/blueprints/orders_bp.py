# -*- coding: utf-8 -*-
"""订单蓝图：取号/提交/拉单/列表/详情/报价/取消/接单/拒单/放弃/覆盖率（B6 自 app.py 迁出，纯搬运）。

2026-12-22 单文件巨石拆分：自 app.py 纯搬运。对外 URL / 响应 / 事务边界不变。
依赖解析：本模块内的函数/类互相直接用名字；对 app.py 仍保留的全局（配置、锁、其他模块函数）
一律通过 ``_APP.<name>`` 在调用时动态读取，保证测试 monkeypatch 与运行时重赋值语义等价。
"""
from __future__ import annotations

import os
import socket
import sqlite3
import time
from datetime import datetime

from flask import g, request, jsonify



import json
import sys as _sys
_APP = _sys.modules.get("app")
if _APP is None or not hasattr(_APP, "app"):
    _APP = _sys.modules.get("__main__")
if _APP is None or not hasattr(_APP, "app"):
    raise RuntimeError("blueprints.orders_bp 必须由 app.py 导入（依赖 app 模块动态解析）")

def next_order_number():
    """本地打印工具获取下一个可用订单号（需 token 认证）。
    调用即分配，同时在数据库创建 reserved 状态占位记录，
    防止订单号被浪费。若后续未调用 /api/local_orders 提交，
    超时后由定时任务自动标记为 abandoned。

    **取号幂等（2026-10-25 现场）**：调用方可带 `request_id`（同一标签页/同一订单固定不变，
    由本地工具生成并随标签页持久化）。同一个 request_id 已经建过 reserved 占位单时，
    **直接返回那个订单号**，不再新建：
      现场 LaserJet 1020 机器上 `/api/next_order_number` 的响应在 TLS 层丢了
      (`SSLEOFError`)，服务端其实已经建好占位单 HN20261025-0003，客户端却按超时回落本地
      临时号；十几分钟后重连同步换号时又申请到 HN20261025-0004 ⇒ 云端留下一个**永远空的
      「已预留」0003**（结算页可见、还吃掉一个订单号）。带上 request_id 后，那次重连拿到
      的是 0003 本身，订单信息写进同一行，不再有多余的空预留单。
    只复用 `status='reserved'` 的行（纯占位/预留上报都还没定稿）：已完成/失败/取消的行
    绝不复用，否则会把新订单挂到旧单号上。
    """
    token = _APP._get_printer_token()
    if not _APP._authenticate_printer(token):
        return jsonify({"success": False, "message": "token 无效"}), 403

    # 取号幂等键（可选；旧版客户端不带）
    request_id = (request.args.get("request_id") or request.form.get("request_id") or "").strip()[:128]

    # 预留即记归属（与 local_orders 上报口径一致）：先把当前归属者写进占位单，
    # 这样即使预留后未打印上报（被标 abandoned），也不会留下 owner_name 为空的“无归属”残留。
    # owner_name/is_admin_print 可选携带：支持界面上“选中哪个归属者默认就是哪个”的语义，
    # 未携带时默认使用占位名 / 管理员自行打印（与 local_orders 的缺省值保持一致）。
    owner_name = (request.args.get("owner_name") or request.form.get("owner_name") or "").strip()
    is_admin_print_raw = request.args.get("is_admin_print") or request.form.get("is_admin_print")
    if is_admin_print_raw is not None:
        is_admin_print = 1 if str(is_admin_print_raw) not in ("", "0", "false", "False") else 0
    else:
        is_admin_print = 1  # 本地预留默认视为管理员自行打印
    owner_name = owner_name or _APP.DEFAULT_OWNER_NAME

    def _existing_row(conn_, req):
        """同一 request_id 的本地订单行（openid='local'；带状态，供判定能否复用）。

        查询失败（锁/表结构异常）一律当"没有"处理：这段只是**防重复建占位单的优化**，
        绝不能让取号本身 500（旧版没有这次查询，照样要能取到号）。
        """
        if not req:
            return None
        try:
            return conn_.execute(
                """SELECT order_number, status FROM orders
                   WHERE openid = 'local' AND client_request_id = ?
                   ORDER BY id DESC LIMIT 1""",
                (req,),
            ).fetchone()
        except Exception:
            return None

    conn = _APP.get_db()
    order_number = ""
    insert_req = request_id      # 写进新占位单的幂等键（可能因为"键已被终态单占用"而清空）
    try:
        # ① 幂等复用：上次取号的响应丢了/客户端重试 → 返回同一个号（不再新建占位单）
        row = _existing_row(conn, request_id)
        if row is not None and row["status"] == "reserved":
            try:
                _APP.app.logger.info("next_order_number 复用已预留订单号: request_id=%s → %s",
                                request_id, row["order_number"])
            except Exception:
                pass
            return jsonify({"success": True, "order_number": row["order_number"], "reused": True})
        if row is not None:
            # 这把钥匙已经绑在一张**终态**订单上（已完成/失败/取消…）：新订单必须换号，
            # 而且不能再用同一把钥匙（(openid, client_request_id) 是部分唯一索引）——
            # 否则会把新订单挂到旧单号上，或者插入直接撞唯一索引。
            insert_req = ""

        order_number = _APP.generate_order_number()
        # 创建占位订单记录（状态 reserved），后续 /api/local_orders 会更新为 sent
        created_at = datetime.now().strftime("%Y-%m-%d %H:%M:%S")
        try:
            conn.execute(
                """INSERT INTO orders (file, copies, status, created_at, openid, order_number, source,
                                       owner_name, is_admin_print, client_request_id)
                   VALUES (?, 1, 'reserved', ?, 'local', ?, 'local', ?, ?, ?)""",
                ("（预留位置）", created_at, order_number, owner_name, is_admin_print, insert_req),
            )
            conn.commit()
        except sqlite3.IntegrityError:
            # 同一 request_id 并发取号：另一个请求先插进去了 ⇒ 回滚后返回它那个号
            conn.rollback()
            row = _existing_row(conn, insert_req)
            if row is not None and row["status"] == "reserved":
                return jsonify({"success": True, "order_number": row["order_number"],
                                "reused": True})
            # 其余完整性冲突（极少）：占位单插不进去不影响订单号分配
        except Exception:
            pass  # 占位插入失败不影响订单号分配
    finally:
        conn.close()

    return jsonify({"success": True, "order_number": order_number})


def submit_order():
    """移动端（小程序 / APP）建单：认证 + 限速后交给共享核心，行为与改动前一致。"""
    # 限速（P1-6 / 防滥用）：每用户每分钟提交订单次数上限（管理员可调，单 worker 内存计数）
    if not _APP._rate_limit(f"submit_order:{g.openid}", _APP._SECURITY["submit_order_rate_limit"], 60):
        return jsonify({"success": False, "message": "提交过于频繁，请稍后再试"}), 429

    data = request.get_json()
    if not data:
        return jsonify({"success": False, "message": "请提供 JSON 数据"}), 400

    # 发起端标记：小程序 / APP（写入 orders.source，供统计页区分下单渠道）。
    # 绑定后 APP 与小程序共享 openid，必须依赖显式标记而非 openid 前缀。
    client = (data.get("client", "wechat") or "wechat").strip().lower()
    if client not in ("wechat", "app"):
        client = "wechat"

    ident = _APP.OrderIdentity(
        openid=g.openid,
        source=client,
        user_is_admin=(g.user_role == "admin"),
        consume_temp_license=True,
        idempotency_minutes=10,
    )
    return _APP._create_order_core(data, ident)


def pull_queued_orders():
    """打印机客户端拉取排队中的子任务（原子取锁，每次返回一个任务，防止多打印机重复领取）
    2026-11：仅「启用接单」的设备可领取；未启用/无接管者时一律返回空，杜绝多设备同时接收。"""
    token = _APP._get_printer_token()
    if not _APP._authenticate_printer(token):
        return jsonify({"success": False, "message": "token 无效"}), 403

    client_id = request.args.get("client_id", "") or socket.gethostname()
    # 登记设备（HTTP 拉取路径的连接也纳入设备注册表，供收支清算「授权」页展示）
    # 能力上报同 socket 连接：HTTP 心跳顺带刷新打印机信息（老客户端不带 → None，不改动旧记录）
    # D1：已注册的常驻站点没有 device_name 参数，默认名用「常驻打印站」，别把机器名顶上去。
    _station_caps = _APP._station_capability_map()
    _registered_caps = _station_caps.get(client_id)
    _default_name = "常驻打印站" if _registered_caps else client_id
    _APP.register_device(client_id, request.args.get("device_name", "") or _default_name,
                    printer=_APP._printer_probe_from_request(),
                    sched_proto=_APP._parse_proto_int(request.args.get("sched_proto", "")),
                    md_engines=_APP._parse_md_engines_report(request.args.get("md_engines")))
    # HTTP 通道心跳：socket 掉线但仍能 HTTP 拉单时保持「在线」（否则下面 get_active_printer_client
    # 判本机离线 → 永远返回空，双通道实为单通道）。必须在 get_active_printer_client() 之前刷新。
    _APP.touch_printer_heartbeat(client_id)
    # HTTP 通道也要声明本次连接的定时能力（socket 掉线只剩 pull 时，推送/调度以本次为准）
    if request.args.get("sched_proto") is not None:
        _APP._set_client_sched_proto(client_id, _APP._parse_proto_int(request.args.get("sched_proto", "")))

    # 2026-10（D5 修复）：原判据是「client_id == get_active_printer_client()」，而后者只返回
    # **第一台**在线接单设备 ⇒ 多台接单设备时其余设备**永远** take_orders=False：第二台在
    # socket 掉线、靠 HTTP 兜底拉单时拉不到**指定给自己**的任务（"双通道独立保活"要兜的
    # 场景被废掉）。正确判据是「本机是**启用接单**的设备」—— 本机在线由上面
    # touch_printer_heartbeat() 保证；"能拿到哪一个任务"由 fetch_and_lock_task 内的
    # target_client 过滤决定（本机为目标 或 未指定目标且本机接单），因此绝不会抢别人的单。
    if not _APP.is_claiming(client_id):
        return jsonify({"success": True, "orders": [], "count": 0,
                        "take_orders": False,
                        "active_client_id": _APP.get_active_printer_client() or ""})

    # D1：已暂停/故障的站点不再领取新任务（当前在飞任务不受影响，由站点自己收尾）。
    if not _APP._station_accepting(client_id, _station_caps):
        return jsonify({"success": True, "orders": [], "count": 0,
                        "take_orders": False, "paused": True,
                        "active_client_id": _APP.get_active_printer_client() or ""})

    # 2026-12：暂停接单（仅转换）设备不拉打印任务；订单留在后端排队。
    if not _APP.get_printer_mode(client_id).get("accept_orders", True):
        return jsonify({"success": True, "orders": [], "count": 0,
                        "take_orders": False, "order_paused": True,
                        "active_client_id": _APP.get_active_printer_client() or "",
                        **_APP._mode_public_fields(client_id)})

    task = _APP.fetch_and_lock_task(client_id)
    if not task:
        # 2026-12-07：queued 没有任务时补拉「预约阶段①」的 scheduled 子任务
        # （socket 掉线、只剩 HTTP 时，定时单不再永远下不到文件）。
        task = _APP.fetch_and_lock_scheduled_task(client_id)
    if not task:
        return jsonify({"success": True, "orders": [], "count": 0, "take_orders": True})

    # 每文件 duplex 已存入 order_files 表，直接从 task 读取
    duplex = task.get("duplex", "on") or "on"
    image_orientation = task.get("image_orientation", "auto") or "auto"

    # 构建与旧格式兼容的响应体（单元素数组）
    item = {
        "id": task["id"],
        "order_id": task["order_id"],
        "order_number": task.get("order_number", ""),
        "file_id": task["file_id"],
        "file": task["file_name"],           # 兼容旧客户端字段名
        "file_name": task["file_name"],
        "source_md5": task.get("source_md5", "") or "",
        "copies": task["copies"],
        "page_range": task.get("page_range", "") or "",
        "status": task["status"],
        "created_at": task["created_at"],
        "duplex": duplex,
        "image_orientation": image_orientation,
        "task_id": task["id"],               # 客户端用 task_id = order_files.id
        "options": {
            "copies": task["copies"],
            "duplex": duplex,
            "page_range": task.get("page_range", "") or "",
            "image_orientation": image_orientation,
            # 2026-12：Markdown 转换引擎（老后端没有该键 ⇒ 本地按 auto）
            "md_engine": _APP.normalize_md_engine(task.get("md_engine", "")),
            "color_mode": _APP._row_color_mode(task),
            "collate": bool(_APP._row_collate(task)),
            "pages_per_sheet": _APP._row_pages_per_sheet(task),
        },
        "md_engine": _APP.normalize_md_engine(task.get("md_engine", "")),
        "color_mode": _APP._row_color_mode(task),
        "collate": bool(_APP._row_collate(task)),
        "pages_per_sheet": _APP._row_pages_per_sheet(task),
        "delivery_enabled": bool(task.get("delivery_enabled", False)),
        "delivery_location": task.get("delivery_location", "") or "",
        "urgency": task.get("urgency", "低") or "低",
        "cover_page": bool(task.get("cover_page", False)),
        "cover_page_price": float(task.get("cover_page_price", 0.10) or 0.10),
        "remark": task.get("remark", "") or "",
        "auto_print": bool(task.get("auto_print", False)),
        "owner_name": task.get("owner_name", "") or "",
        "is_admin_print": bool(task.get("is_admin_print", False)),
        # 2026-10-26（隐式规则）：文件上传者是否管理员（与 push 通道同口径；旧客户端忽略该字段）
        "uploader_is_admin": _APP._file_uploader_is_admin(task.get("file_id") or ""),
        # 2026-12：顾客订单标签页归属 = 下单用户绑定的成员名（与 push 通道一致）
        "bound_owner_name": _APP._get_bound_owner_name(task.get("openid") or ""),
        # 订单来源（wechat/app/local），本地工具云端任务列表展示
        "source": task.get("source", "") or "wechat",
        # 定时打印（2026-12-07）：scheduled 阶段①拉取会带这些字段；普通任务为默认值。
        # 旧客户端忽略未知字段；新客户端走预约分支而不是立即打印。
        "schedule_mode": task.get("schedule_mode", "now") or "now",
        "scheduled_at": task.get("scheduled_at", "") or "",
        "scheduled_ts": _APP._iso_to_ts(task.get("scheduled_at") or ""),
        "schedule_frozen": int(task.get("schedule_frozen") or 0),
        # 服务器校时（新客户端按它修正本机时钟偏差；旧后端没有该字段时当 0）
        "server_ts": int(time.time()),
        # S1-03：该文件的保留模式（-1 立即删除 / 0 服务器管理 / 正数旧客户端）
        "retention_hours": int(task.get("retention_hours") or 0),
        # D1：已注册站点的能力声明（未注册的普通客户端为 None，旧客户端忽略该字段）
        "station_capabilities": _registered_caps,
    }
    if task["file_id"]:
        # S1-06：绑定 openid + 子任务 id
        item["download_url"] = _APP.make_download_url(
            task["file_id"], openid=(task.get("openid") or ""), task_id=task.get("id"))

    return jsonify({
        "success": True,
        "orders": [item],
        "count": 1,
        "take_orders": True,   # 与「无任务/未接单」两支对齐（客户端不读，仅接口一致性）
    })


def get_orders():
    """返回任务列表。默认仅返回当前用户自己的订单。
    管理员可通过 X-Target-Openid 头（兼容 ?openid=）查看指定授权用户的订单。
    超级管理员可通过 ?view=all 查看全部订单，或指定 openid 查看指定用户。
    支持分页: ?page=1&per_page=20
    """
    # S1-08：每用户限速（结算页/订单列表会轮询；120/分 是正常用量的数倍，
    # 只拦"一个 token 把 /api/orders 当扫描器用"）。
    if not _APP._rate_limit_ok(f"orders:{g.openid}", 120, 60):
        return jsonify({"success": False, "message": "请求过于频繁，请稍后再试"}), 429
    page = request.args.get("page", 1, type=int)
    per_page = request.args.get("per_page", 20, type=int)
    page = max(1, page)
    per_page = max(1, min(100, per_page))
    offset = (page - 1) * per_page

    role = _APP.compute_role(g.openid)
    is_super = _APP.SUPER_ADMIN_OPENID and g.openid == _APP.SUPER_ADMIN_OPENID
    target_openid = _APP._target_openid_arg()
    view_all = is_super and request.args.get("view", "") == "all"
    source_filter = (request.args.get("source", "") or "").strip()

    conn = _APP.get_db()

    # 构建查询条件
    source_clause = ""
    source_params = []
    if source_filter in ("wechat", "app", "local"):
        source_clause = " AND source = ?"
        source_params = [source_filter]
    elif source_filter == "cloud":
        # 兼容旧版统计页：cloud 语义已并入 wechat（历史云端订单统一按小程序计）
        source_clause = " AND source = 'wechat'"
        source_params = []

    def _user_orders_clause(uid: str):
        """构造「某用户的任务列表」查询条件。

        默认按 openid=uid 过滤；若该 openid 在收支清算成员绑定表中绑定了成员，
        则额外并入本地打印工具创建的、归属该成员的本地订单
        （openid='local' AND source='local' AND owner_name=成员名）——
        使「历史授权用户 / 管理管理员 / 我的订单」的任务列表能看到名下本地打印的订单
        （v4.4 修复：此前本地订单 openid='local' 永远匹配不到具体用户）。
        带 source 过滤时保持原语义（只在指定来源内查询），不做并入。"""
        base = "openid = ?"
        p = [uid]
        if not source_filter:
            bound = _APP._get_bound_owner_name(uid)
            if bound:
                base = "(openid = ? OR (source = 'local' AND owner_name = ?))"
                p = [uid, bound]
        return base + source_clause, p + source_params

    if view_all:
        # 超级管理员查看全部订单
        where_clause = "1 = 1" + source_clause
        params = source_params.copy()
    elif source_filter == "local" and (is_super or role == "admin"):
        # 管理员查看本地打印工具订单（openid='local'，不是微信 openid）
        where_clause = "openid = 'local'"
        params = []
    elif is_super and target_openid:
        # 超级管理员查看指定用户
        where_clause, params = _user_orders_clause(target_openid)
    elif role == "admin" and target_openid:
        # 管理员查看指定用户：需验证该用户是否由本管理员授权
        user_conn = _APP.get_user_db()
        auth_row = user_conn.execute(
            "SELECT used_by FROM license_keys WHERE created_by = ? AND used_by = ? LIMIT 1",
            (g.openid, target_openid),
        ).fetchone()
        user_conn.close()
        if not auth_row:
            conn.close()
            return jsonify({"success": False, "message": "无权查看该用户的订单"}), 403
        where_clause, params = _user_orders_clause(target_openid)
    else:
        # 默认：所有角色只看自己的订单（含归属自己绑定成员的本地订单）
        where_clause, params = _user_orders_clause(g.openid)

    # 查询总数
    total = conn.execute(
        f"SELECT COUNT(*) FROM orders WHERE {where_clause}",
        params,
    ).fetchone()[0]

    # 分页查询
    orders_rows = conn.execute(
        f"""
        SELECT id, file_id, file, copies, status, created_at, openid, duplex,
               page_count, is_free, total_price, order_number,
               delivery_enabled, delivery_location, delivery_percentage,
               urgency, urgency_price, cover_page, cover_page_price, pickup_address,
               schedule_mode, scheduled_at, schedule_frozen,
               source, owner_name, is_admin_print, remark, print_started_at,
               received_client, target_client, manual_status_by, manual_status_at
        FROM orders
        WHERE {where_clause}
        ORDER BY id DESC
        LIMIT ? OFFSET ?
        """,
        params + [per_page, offset],
    ).fetchall()

    orders = []
    for o_row in orders_rows:
        order = dict(o_row)
        # 接单设备展示名（{所有者}的设备（{client_id}））；空值显示 — 
        order["received_label"] = _APP.device_display_label(order.get("received_client", ""))
        oid = order["id"]

        # 查询子任务
        of_rows = conn.execute(
            """SELECT id, file_id, file_name, copies, page_count, page_range,
                      page_range_original, page_range_truncated,
                      simplex_pages, blank_tail_exclude, page_count_verified,
                      reject_reason,
                      total_price, is_free, status, created_at, duplex,
                      sort_index, bundle_id, bundle_label, md_engine,
                      color_mode, is_collated, pages_per_sheet
               FROM order_files WHERE order_id = ?
               ORDER BY sort_index ASC, id ASC""",
            (oid,),
        ).fetchall()

        if of_rows:
            files = [dict(r) for r in of_rows]
            total_copies = 0
            total_pages = 0
            total_sheets = 0
            for f in files:
                f["color_mode"] = _APP._row_color_mode(f)
                f["collate"] = bool(_APP._row_collate(f))
                f["pages_per_sheet"] = _APP._row_pages_per_sheet(f)
                # 有效页数/张数按页码范围与每版多页折算
                st = _APP._file_range_stats(f["page_count"] or 0, f["copies"] or 1,
                                       f["duplex"] or "on", f["page_range"] or "",
                                       f.get("simplex_pages") or "",
                                       pages_per_sheet=f["pages_per_sheet"])
                f["effective_pages"] = st["effective_pages"]   # 每份有效打印页数（范围过滤后）
                f["sheets"] = st["sheets"]                     # 每份纸张张数
                f["total_pages"] = st["total_pages"]           # 文件合计页数（有效页数 × 份数）
                f["total_sheets"] = st["total_sheets"]         # 文件合计张数（每份张数 × 份数）
                total_copies += f["copies"] or 1
                total_pages += st["total_pages"]
                total_sheets += st["total_sheets"]
            # 文件名摘要
            names = [f["file_name"] for f in files]
            if len(names) == 1:
                file_summary = names[0]
            else:
                file_summary = f"{names[0]} +{len(names) - 1} 个文件"
            # 用聚合状态覆盖父订单的旧状态
            order["status"] = _APP.aggregate_order_status(conn, oid) or order["status"]
        else:
            # 旧数据降级：没有 order_files → 用 orders 自身字段构造（无 page_range，按整份口径）
            legacy_copies = order.get("copies", 1) or 1
            legacy_st = _APP._file_range_stats(order.get("page_count", 1) or 0, legacy_copies,
                                          order.get("duplex", "on"), "")
            order_file = {
                "file_id": order.get("file_id"),
                "file_name": order.get("file", "未知文件"),
                "copies": legacy_copies,
                "page_count": order.get("page_count", 1),
                "page_range": "",
                "total_price": order.get("total_price", 0),
                "is_free": order.get("is_free", 0),
                "status": order["status"],
                "duplex": order.get("duplex", "on"),
                "effective_pages": legacy_st["effective_pages"],
                "sheets": legacy_st["sheets"],
                "total_pages": legacy_st["total_pages"],
                "total_sheets": legacy_st["total_sheets"],
            }
            files = [order_file]
            total_copies = legacy_copies
            total_pages = legacy_st["total_pages"]
            total_sheets = legacy_st["total_sheets"]
            names = [order["file"]]
            file_summary = order["file"]

        order["files"] = files
        order["total_copies"] = total_copies
        order["total_pages"] = total_pages
        order["total_sheets"] = total_sheets
        order["file_summary"] = file_summary
        # 2026-11-23（用户口径）：还有文件的页数没经设备回报 → total_price 是按 1 页兜底的
        # 临时价，前端不许显示、不许复制，等 page_count 回报后自动变正常。
        order["price_pending"] = _APP._order_price_pending(files)
        # 订单级失败/超时原因（与 /api/order/<id> 详情同口径：第一条非空 reject_reason）。
        # 列表页据此显示一行原因，避免用户只看到"失败"却不知道为什么。
        order["status_reason"] = next(
            (str(f.get("reject_reason") or "").strip()
             for f in files if str(f.get("reject_reason") or "").strip()), "")
        # 2026-11-23：用户取消的单没有 reject_reason，不能显示「未提供具体原因」。
        if not order["status_reason"] and (order.get("status") or "") == "canceled":
            order["status_reason"] = _APP.CANCELED_BY_USER_REASON
        # 向前端保持一致：旧字段仍保留（兼容性），但语义标注为聚合值
        order["file"] = file_summary
        order["copies"] = total_copies
        # 等待时长（下单 → 开始打印）：后端用服务器时钟统一计算，前端不再自行相减
        order["wait_seconds"] = _APP.calc_wait_seconds(order.get("created_at"), order.get("print_started_at"))
        orders.append(order)

    # 关联临时许可密钥：每个订单显示它消费的密钥（license_keys.order_id 单向关联）
    license_map = {}
    order_ids = [o["id"] for o in orders]
    if order_ids:
        user_conn = _APP.get_user_db()
        try:
            placeholders = ",".join("?" for _ in order_ids)
            lrows = user_conn.execute(
                f"""SELECT order_id, key, type, created_at, used_at, expires_at, status
                    FROM license_keys
                    WHERE order_id IN ({placeholders})""",
                order_ids,
            ).fetchall()
            for lr in lrows:
                license_map[lr["order_id"]] = dict(lr)
        finally:
            user_conn.close()
    for o in orders:
        o["license_info"] = license_map.get(o["id"]) or None

    conn.close()
    return jsonify({
        "success": True,
        "orders": orders,
        "count": len(orders),
        "total": total,
        "page": page,
        "per_page": per_page,
        "has_more": (page * per_page) < total,
    })


def get_order_detail(order_id):
    """获取单个任务详情（仅限当前用户），含子任务文件列表"""
    conn = _APP.get_db()
    row = conn.execute(
        """
        SELECT o.id, o.file_id, o.file, o.copies,
               o.status, o.created_at, o.openid, o.duplex,
               o.page_count, o.is_free, o.total_price,
               o.delivery_enabled, o.delivery_location, o.delivery_percentage,
               o.urgency, o.urgency_price, o.cover_page, o.cover_page_price,
               o.pickup_address,
               o.schedule_mode, o.scheduled_at, o.schedule_frozen,
               o.owner_name, o.is_admin_print, o.remark, o.print_started_at,
               o.received_client, o.target_client,
               o.coverage_avg, o.coverage_equiv, o.coverage_pages, o.coverage_source,
               o.manual_status_by, o.manual_status_at
        FROM orders o
        WHERE o.id = ? AND o.openid = ?
        """,
        (order_id, g.openid),
    ).fetchone()

    if not row:
        conn.close()
        return jsonify({"success": False, "message": "任务不存在或无权访问"}), 404

    order = dict(row)
    # 接单设备展示名（{所有者}的设备（{client_id}））；空值显示 — 
    order["received_label"] = _APP.device_display_label(order.get("received_client", ""))

    # 查询子任务
    of_rows = conn.execute(
        """SELECT of.id, of.file_id, of.file_name, of.copies, of.page_count,
                  of.page_range, of.page_range_original, of.page_range_truncated,
                  of.total_price, of.is_free, of.status, of.duplex, of.image_orientation,
                  of.simplex_pages, of.blank_tail_exclude, of.reject_reason,
                  of.page_count_verified, of.md_engine,
                  of.color_mode, of.is_collated, of.pages_per_sheet
           FROM order_files of WHERE of.order_id = ? ORDER BY of.id ASC""",
        (order_id,),
    ).fetchall()

    if of_rows:
        # 覆盖率（2026-12-02 墨量计划）：按 file_key 归一到子任务行（硬规矩 16）。
        cov_by_key = {}
        cov_est_total = 0
        try:
            for cr in conn.execute(
                    """SELECT file_key, SUM(pages) AS cov_pages,
                              SUM(pages * avg_cov) AS cov_weighted,
                              SUM(equiv5) AS cov_equiv,
                              SUM(estimated_pages) AS cov_est
                       FROM print_runs WHERE order_id = ?
                       GROUP BY file_key""", (order_id,)).fetchall():
                cp = int(cr["cov_pages"] or 0)
                cov_est_total += int(cr["cov_est"] or 0)
                cov_by_key[cr["file_key"]] = {
                    "avg": round(float(cr["cov_weighted"] or 0) / cp, 2) if cp else 0.0,
                    "equiv": round(float(cr["cov_equiv"] or 0), 2),
                    "pages": cp,
                    "estimated": int(cr["cov_est"] or 0),
                }
        except Exception as _cov_e:
            print("[WARN] 订单详情读覆盖率失败（已忽略）: %s" % _cov_e)
        files = []
        for of_row in of_rows:
            f = dict(of_row)
            _ck = cov_by_key.get(_APP._coverage_key(f.get("file_name") or "")) or {}
            f["coverage_avg"] = _ck.get("avg", 0.0)
            f["coverage_equiv"] = _ck.get("equiv", 0.0)
            f["coverage_pages"] = _ck.get("pages", 0)
            f["coverage_estimated_pages"] = _ck.get("estimated", 0)
            # 关联 files 表获取文件大小和类型
            if f["file_id"]:
                frow = conn.execute("SELECT size, original_name, saved_name FROM files WHERE id = ?",
                                    (f["file_id"],)).fetchone()
                if frow:
                    f["size"] = frow["size"]
                    f["original_name"] = frow["original_name"]
                    ext = os.path.splitext(frow["original_name"] or f["file_name"])[1]
                    f["file_type"] = ext.lstrip(".").upper() if ext else "未知"
                else:
                    f["size"] = 0
                    f["original_name"] = f["file_name"]
                    ext = os.path.splitext(f["file_name"])[1]
                    f["file_type"] = ext.lstrip(".").upper() if ext else "未知"
            else:
                f["size"] = 0
                f["original_name"] = f["file_name"]
                ext = os.path.splitext(f["file_name"])[1]
                f["file_type"] = ext.lstrip(".").upper() if ext else "未知"

            files.append(f)

        total_copies = 0
        total_pages = 0
        total_sheets = 0
        for f in files:
            f["color_mode"] = _APP._row_color_mode(f)
            f["collate"] = bool(_APP._row_collate(f))
            f["pages_per_sheet"] = _APP._row_pages_per_sheet(f)
            # 有效页数/张数按页码范围与每版多页折算
            st = _APP._file_range_stats(f["page_count"] or 0, f["copies"] or 1,
                                   f["duplex"] or "on", f["page_range"] or "",
                                   f.get("simplex_pages") or "",
                                   pages_per_sheet=f["pages_per_sheet"])
            f["effective_pages"] = st["effective_pages"]
            f["sheets"] = st["sheets"]
            f["total_pages"] = st["total_pages"]
            f["total_sheets"] = st["total_sheets"]
            total_copies += f["copies"] or 1
            total_pages += st["total_pages"]
            total_sheets += st["total_sheets"]
        order["files"] = files
        order["total_copies"] = total_copies
        order["total_pages"] = total_pages
        order["total_sheets"] = total_sheets
        # 覆盖率（小程序/APP 订单详情展示用；0 = 没测过，前端显示「—」）
        order["coverage_avg"] = round(float(order.get("coverage_avg") or 0), 2)
        order["coverage_equiv"] = round(float(order.get("coverage_equiv") or 0), 2)
        order["coverage_pages"] = int(order.get("coverage_pages") or 0)
        order["coverage_source"] = str(order.get("coverage_source") or "")
        order["coverage_estimated_pages"] = cov_est_total
        # 2026-11-23（用户口径）：页数未回报时的金额只是临时价，不许展示/复制。
        order["price_pending"] = _APP._order_price_pending(files)
        # 用聚合状态
        order["status"] = _APP.aggregate_order_status(conn, order_id) or order["status"]
        # 订单级失败原因（子任务级 reject_reason 仍逐个保留在 files 里）
        order["status_reason"] = _APP.order_status_reason(conn, order_id)
    else:
        # 旧数据降级
        conn2 = _APP.get_db()
        frow = conn2.execute("SELECT original_name, size, saved_name FROM files WHERE id = ?",
                             (order.get("file_id"),)).fetchone()
        conn2.close()
        original_name = frow["original_name"] if frow else order["file"]
        file_type = "未知"
        ext = os.path.splitext(original_name or order["file"])[1]
        file_type = ext.lstrip(".").upper() if ext else "未知"
        legacy_copies = order.get("copies", 1) or 1
        legacy_st = _APP._file_range_stats(order.get("page_count", 1) or 0, legacy_copies,
                                      order.get("duplex", "on"), "")
        order["files"] = [{
            "id": None,
            "file_id": order.get("file_id"),
            "file_name": order.get("file", "未知文件"),
            "original_name": original_name,
            "copies": legacy_copies,
            "page_count": order.get("page_count", 1),
            "total_price": order.get("total_price", 0),
            "is_free": order.get("is_free", 0),
            "status": order["status"],
            "page_range": "",
            "size": frow["size"] if frow else 0,
            "file_type": file_type,
            "duplex": order.get("duplex", "on"),
            "effective_pages": legacy_st["effective_pages"],
            "sheets": legacy_st["sheets"],
            "total_pages": legacy_st["total_pages"],
            "total_sheets": legacy_st["total_sheets"],
        }]
        order["total_copies"] = legacy_copies
        order["total_pages"] = legacy_st["total_pages"]
        order["total_sheets"] = legacy_st["total_sheets"]
        # 老单没有子任务行 → 没有失败原因可汇总（字段照给，前端不用判 undefined）
        order["status_reason"] = ""
        order["coverage_avg"] = 0.0
        order["coverage_equiv"] = 0.0
        order["coverage_pages"] = 0
        order["coverage_source"] = ""
        order["coverage_estimated_pages"] = 0

    # 关联临时许可密钥（每个订单消费的密钥）
    user_conn = _APP.get_user_db()
    try:
        lrow = user_conn.execute(
            "SELECT order_id, key, type, created_at, used_at, expires_at, status FROM license_keys WHERE order_id = ? LIMIT 1",
            (order_id,),
        ).fetchone()
        order["license_info"] = dict(lrow) if lrow else None
    finally:
        user_conn.close()
    order["wait_seconds"] = _APP.calc_wait_seconds(order.get("created_at"), order.get("print_started_at"))

    conn.close()
    return jsonify({"success": True, "order": order})


def get_order_price(order_id):
    """获取订单的价格明细（供结算/确认使用）。
    返回每份文件的价格明细和订单总价。
    """
    conn = _APP.get_db()
    # 🟡-C4b：归属过滤原写法 `WHERE id = ? AND openid = ?` 让管理员读**他人**订单恒 404，
    # 而本接口唯一调用方就是管理员的「活跃密钥 → 结算」按钮（小程序 onEndPrintTask /
    # APP settleOrder：把结算详情复制给顾客）⇒ 该按钮线上从未可用。管理员本就可读
    # 全站订单（订单列表 / 统计 / 许可密钥等接口同理），故只有管理员不过滤 openid；
    # 其余用户保持「本人订单 + 同一条 404 文案」（不区分"不存在"与"无权"，不泄露存在性）。
    if _APP.compute_role(g.openid) == "admin":
        row = conn.execute(
            "SELECT id, total_price, is_free FROM orders WHERE id = ?",
            (order_id,),
        ).fetchone()
    else:
        row = conn.execute(
            "SELECT id, total_price, is_free FROM orders WHERE id = ? AND openid = ?",
            (order_id, g.openid),
        ).fetchone()

    if not row:
        conn.close()
        return jsonify({"success": False, "message": "任务不存在或无权访问"}), 404

    order = dict(row)

    # 查询子任务价格明细
    of_rows = conn.execute(
        """SELECT of.id, of.file_name, of.copies, of.page_count, of.duplex, of.page_range,
                  of.total_price, of.is_free, of.status,
                  of.simplex_pages, of.blank_tail_exclude, of.md_engine,
                  of.color_mode, of.is_collated, of.pages_per_sheet
           FROM order_files of WHERE of.order_id = ? ORDER BY of.id ASC""",
        (order_id,),
    ).fetchall()

    files = []
    for of_row in of_rows:
        f = dict(of_row)
        f["color_mode"] = _APP._row_color_mode(f)
        f["collate"] = bool(_APP._row_collate(f))
        f["pages_per_sheet"] = _APP._row_pages_per_sheet(f)
        # 附上单价明细（用于前端展示）
        per_copy_price = _APP.calculate_price(f["page_count"], f.get("duplex", "on"),
                                         f.get("page_range", ""),
                                         simplex_pages=_APP._row_simplex_pages(f),
                                         color_mode=f["color_mode"],
                                         pages_per_sheet=f["pages_per_sheet"])
        f["per_copy_price"] = per_copy_price
        # 附上有效页数/张数（供结算文案等展示，含页码范围与多页合一折算）
        st = _APP._file_range_stats(f["page_count"] or 0, f["copies"] or 1,
                               f.get("duplex", "on"), f.get("page_range", "") or "",
                               _APP._row_simplex_pages(f),
                               pages_per_sheet=f["pages_per_sheet"])
        f["effective_pages"] = st["effective_pages"]
        f["sheets"] = st["sheets"]
        f["total_pages"] = st["total_pages"]
        f["total_sheets"] = st["total_sheets"]
        f["unit"] = "元/张" if f.get("duplex") == "on" else "元/页"
        files.append(f)

    # 汇总
    # 🔴-C4：总价一律取**订单级** orders.total_price —— 它由 submit_order 建单时写成
    # 「文件小计 + 加急费 + 首页费 + 派送费」，页数被修正时的整单重算路径也维持同一口径。
    # 原实现用 order_files 小计相加，三类附加费全丢，而前端把本字段直接当「结算总价」
    # 复制给顾客（me.js「打印任务结算」）⇒ 只要勾了首页（默认 ¥0.10）就必现少收。
    all_free = all(f.get("is_free", 0) for f in files)
    total_price = round(float(order.get("total_price") or 0), 2)

    conn.close()
    return jsonify({
        "success": True,
        "order_id": int(order_id),
        "is_free": bool(all_free),
        "files": files,
        "total_price": total_price,
    })


def cancel_order():
    """取消任务（移动端：限未终结状态且属于当前用户）。取消后通知已连接的打印机清理队列。"""
    data = request.get_json()
    if not data:
        return jsonify({"success": False, "message": "请提供 JSON 数据"}), 400

    order_id = data.get("order_id", "")
    if not order_id:
        return jsonify({"success": False, "message": "缺少 order_id"}), 400

    return _APP._cancel_order_core(order_id, openid=g.openid)


def accept_order():
    """打印机确认接受订单（需 token 认证）。将状态从 printing 改为 accepted（终端状态）。

    P2-9：订单已被用户取消 → 拒绝接受（409）。原先父订单被无条件翻成 accepted，
    已取消订单在窗口期被"添加"会把 canceled 污染成 accepted，且本地会打印已取消订单。
    改为 db_lock 原子校验 + 仅当确有子任务被接受时才更新父订单。"""
    token = _APP._get_printer_token() or (request.get_json(silent=True) or {}).get("token", "")
    if not _APP._authenticate_printer(token):
        return jsonify({"success": False, "message": "token 无效"}), 403
    data = request.get_json(silent=True) or {}
    order_id = data.get("order_id", "") or request.args.get("order_id", "")
    if not order_id:
        return jsonify({"success": False, "message": "缺少 order_id"}), 400
    # P1-8：accept 时刷新 locked_at（复用 P0-1 的 locked_at 列）——
    # check_printing_timeout 对已 accept 任务按 accept 时刻起算 3 分钟反馈超时
    now_str = datetime.now().strftime("%Y-%m-%d %H:%M:%S")
    with _APP.db_lock:
        conn = _APP.get_db_conn()
        try:
            conn.execute("BEGIN IMMEDIATE")
            o = conn.execute(
                "SELECT status FROM orders WHERE id = ?", (order_id,)
            ).fetchone()
            if not o:
                return jsonify({"success": False, "message": "任务不存在"}), 404
            if o["status"] == "canceled":
                print(f"  [SKIP] accept 订单 #{order_id}: 已被用户取消，拒绝接受")
                return jsonify({"success": False, "message": "订单已被取消，无法接受"}), 409
            cur = conn.execute(
                "UPDATE order_files SET status = 'accepted', locked_at = ? WHERE order_id = ? AND status = 'printing'",
                (now_str, order_id),
            )
            if cur.rowcount > 0:
                conn.execute(
                    "UPDATE orders SET status = 'accepted' WHERE id = ?",
                    (order_id,),
                )
            conn.commit()
        except Exception:
            conn.rollback()
            raise
        finally:
            conn.close()
    print(f"  [ACCEPT] 订单 #{order_id} 已被打印机接受")
    return jsonify({"success": True, "message": "订单已接受"})


def reject_order():
    """打印机打回订单（需 token 认证）。将订单状态设为 rejected。

    P2-9：已取消订单不允许打回（409），避免 canceled 被覆盖成 rejected；
    且仅当确有子任务被打回时才更新父订单（防空转污染）。"""
    token = _APP._get_printer_token() or (request.get_json(silent=True) or {}).get("token", "")
    if not _APP._authenticate_printer(token):
        return jsonify({"success": False, "message": "token 无效"}), 403

    data = request.get_json(silent=True) or {}
    order_id = data.get("order_id", "") or request.args.get("order_id", "")
    if not order_id:
        return jsonify({"success": False, "message": "缺少 order_id"}), 400

    with _APP.db_lock:
        conn = _APP.get_db_conn()
        try:
            conn.execute("BEGIN IMMEDIATE")
            o = conn.execute(
                "SELECT status FROM orders WHERE id = ?", (order_id,)
            ).fetchone()
            if not o:
                return jsonify({"success": False, "message": "任务不存在"}), 404
            if o["status"] == "canceled":
                print(f"  [SKIP] reject 订单 #{order_id}: 已被用户取消，拒绝打回")
                return jsonify({"success": False, "message": "订单已被取消，无法打回"}), 409
            # 将子任务和父订单都设为 rejected
            cur = conn.execute(
                "UPDATE order_files SET status = 'rejected' WHERE order_id = ? AND status IN ('queued', 'printing')",
                (order_id,),
            )
            if cur.rowcount > 0:
                conn.execute(
                    "UPDATE orders SET status = 'rejected' WHERE id = ?",
                    (order_id,),
                )
            conn.commit()
        except Exception:
            conn.rollback()
            raise
        finally:
            conn.close()

    print(f"  [REJECT] 订单 #{order_id} 已被打印机打回")
    return jsonify({"success": True, "message": "订单已打回"})


def abandon_order():
    """打印机放弃已接受的订单（需 token 认证）。"""
    token = _APP._get_printer_token() or (request.get_json(silent=True) or {}).get("token", "")
    if not _APP._authenticate_printer(token):
        return jsonify({"success": False, "message": "token 无效"}), 403
    data = request.get_json(silent=True) or {}
    order_id = data.get("order_id", "") or request.args.get("order_id", "")
    if not order_id:
        return jsonify({"success": False, "message": "缺少 order_id"}), 400
    conn = _APP.get_db()
    # 放弃非 sent 子任务：queued/printing/accepted/offline_unknown/waiting/downloading 常规状态，
    # 以及 failed（任务可能已被自动超时判败，但用户显式放弃应覆盖为 abandoned）；
    # 仅 sent（已打印完成）不触碰——避免误伤已完成打印的订单
    conn.execute(
        "UPDATE order_files SET status = 'abandoned' WHERE order_id = ?"
        " AND status IN ('queued', 'printing', 'accepted', 'offline_unknown',"
        "                'waiting', 'downloading', 'failed')",
        (order_id,),
    )
    conn.commit()
    # 用聚合状态重算父订单（而非无条件覆盖为 abandoned）：
    # 全部子任务 sent → 父订单保持 sent；被放弃的文件 → 父订单变为 abandoned
    _APP.refresh_order_status(conn, order_id)
    conn.commit()
    conn.close()
    print(f"  [ABANDON] 订单 #{order_id} 放弃完成（非终态子任务→abandoned，父订单按聚合重算）")
    return jsonify({"success": True, "message": "订单已标记为放弃打印"})


def abandon_reserved_order():
    """本地打印工具放弃未提交的预留订单（按 order_number，需 token 认证）。
    场景：用户在本地工具中点击"复制"获得了订单号但未点击"开始打印"，
    直接关闭窗口或删除标签页时调用，将 reserved 标记为 abandoned，
    同时补记价格（本地工具在获取订单号时已知文件/份数/双面配置）。"""
    token = _APP._get_printer_token() or (request.get_json(silent=True) or {}).get("token", "")
    if not _APP._authenticate_printer(token):
        return jsonify({"success": False, "message": "token 无效"}), 403
    data = request.get_json(silent=True) or {}
    order_number = data.get("order_number", "") or request.args.get("order_number", "")
    if not order_number:
        return jsonify({"success": False, "message": "缺少 order_number"}), 400
    total_price = data.get("total_price", None)
    # 归属 / 「管理员自行打印」标记：新版本地工具会随放弃请求一起上报（与预留上报同口径）。
    # 未携带时（旧版工具）才回退到历史缺省——补记占位名并视为「管理员自行打印」，
    # 否则会把「接单打印」的顾客订单误盖章成自打（类型列/结算收益分类/管理员订单统计
    # 都按 is_admin_print 区分，实测 2026-10-08 HN20261008-0025/0026 就是这样被误标的）。
    owner_name_in = (data.get("owner_name") or "").strip()
    is_admin_print_in = data.get("is_admin_print")
    if is_admin_print_in is not None:
        is_admin_print_in = 1 if is_admin_print_in else 0
    conn = _APP.get_db()
    try:
        if total_price is not None:
            # 已配置打印（工具放弃时已知文件/份数/双面 → 有金额）：保留为 abandoned 订单，
            # 并补记归属（工具已上报则以其为准；未上报才用缺省占位名 / 管理员自行打印）
            cursor = conn.execute(
                """UPDATE orders SET status = 'abandoned', total_price = ?,
                                     owner_name = COALESCE(NULLIF(?, ''), NULLIF(owner_name, ''), ?),
                                     is_admin_print = COALESCE(?,
                                         CASE WHEN is_admin_print = 0 THEN 1 ELSE is_admin_print END)
                   WHERE order_number = ? AND status = 'reserved'""",
                (float(total_price), owner_name_in, _APP.DEFAULT_OWNER_NAME,
                 is_admin_print_in, order_number),
            )
            price_info = f"，价格 ¥{float(total_price):.2f}"
        else:
            # 未配置的纯占位单（直接关闭/删除标签页）：无金额无归属，直接删除整行，不留残留
            cursor = conn.execute(
                """DELETE FROM orders WHERE order_number = ? AND status = 'reserved'
                   AND file = '（预留位置）' AND total_price <= 0
                   AND NOT EXISTS (SELECT 1 FROM order_files f WHERE f.order_id = orders.id)""",
                (order_number,),
            )
            price_info = ""
        count = cursor.rowcount
        if count > 0:
            conn.commit()
            action = "清除（纯占位）" if total_price is None else "放弃打印" + price_info
            print(f"  [ABANDON] 预留订单 {order_number} 已被{action}")
        if total_price is not None:
            # 预留单的子任务同步置 abandoned（无条件：父订单可能已被放弃，残留 reserved
            # 子任务会让结算/列表的实时聚合把 abandoned 回退成 reserved）
            conn.execute(
                "UPDATE order_files SET status = 'abandoned'"
                " WHERE order_id IN (SELECT id FROM orders WHERE order_number = ?) AND status = 'reserved'",
                (order_number,),
            )
            conn.commit()
        return jsonify({"success": True, "message": f"已处理 {count} 个预留订单"})
    except Exception as e:
        conn.rollback()
        print(f"[ERROR] {request.method} {request.path} exc={type(e).__name__}: "
              f"{_APP._redact_paths(_APP._scrub_secret(str(e)))[:160]}")
        return jsonify({"success": False, "message": "服务器内部错误"}), 500
    finally:
        conn.close()


def order_file_coverage(order_file_id):
    """单个子任务的覆盖率明细（结算页「第 3 页 8.4%」用）。

    鉴权与结算页其它本地接口一致：打印机 token（X-Printer-Token / ?token=）；
    小程序端不需要逐页明细，所以不再挂 @login_required（结算页本地页没有用户会话）。
    """
    token = _APP._get_printer_token()
    if not _APP._authenticate_printer(token):
        return jsonify({"success": False, "message": "token 无效"}), 403
    conn = _APP.get_db()
    try:
        fr = conn.execute(
            "SELECT id, order_id, file_name FROM order_files WHERE id = ?",
            (order_file_id,)).fetchone()
        if not fr:
            return jsonify({"success": False, "message": "文件不存在"}), 404
        rows = conn.execute(
            "SELECT client_run_id, printed_at, pages, blanks, cov_milli, avg_cov,"
            " equiv5, source FROM print_runs"
            " WHERE order_id = ? AND (order_file_id = ? OR file_key = ?)"
            " ORDER BY id",
            (fr["order_id"], order_file_id, _APP._coverage_key(fr["file_name"])),
        ).fetchall()
    finally:
        conn.close()
    runs = []
    for r in rows:
        try:
            milli = [int(v) for v in (r["cov_milli"] or "").split(",") if v != ""]
        except ValueError:
            milli = []
        runs.append({
            "run_id": r["client_run_id"], "printed_at": r["printed_at"],
            "pages": int(r["pages"] or 0), "blanks": int(r["blanks"] or 0),
            "cov_milli": milli, "avg_cov": r["avg_cov"], "equiv5": r["equiv5"],
            "source": r["source"],
        })
    return jsonify({"success": True, "file_id": order_file_id,
                    "file_name": fr["file_name"], "runs": runs})


def get_pricing():
    """返回打印定价配置（地点、优先级、首页费、彩色单双面价等），前端加载后与本地打印工具保持一致。"""
    pricing_path = os.path.join(os.path.dirname(os.path.dirname(os.path.abspath(__file__))), "pricing.json")
    try:
        with open(pricing_path, "r", encoding="utf-8") as f:
            pricing = json.load(f)
        if isinstance(pricing, dict):
            pricing.setdefault("color_simplex_price", 0.4)
            pricing.setdefault("color_duplex_price", 0.6)
        return jsonify({"success": True, "pricing": pricing})
    except (FileNotFoundError, json.JSONDecodeError) as e:
        return jsonify({"success": False, "message": f"定价配置不可用: {e}"}), 500


def save_pricing():
    """更新打印定价配置（pricing.json，需 printer token 认证）。
    价格权威源：小程序/APP 计费显示、后端订单计价（calculate_price / submit_order）、
    本地打印工具打印首页全部从 pricing.json 读取，因此统一在此处维护。
    body: { "pricing": { ...完整 pricing.json 结构... } }（兼容直接传 pricing 对象）
    """
    token = _APP._get_printer_token() or (request.get_json(silent=True) or {}).get("token", "")
    if not _APP._authenticate_printer(token):
        return jsonify({"success": False, "message": "token 无效"}), 403
    data = request.get_json(silent=True) or {}
    payload = data.get("pricing", data)
    if not isinstance(payload, dict):
        return jsonify({"success": False, "message": "缺少 pricing"}), 400

    pricing_path = os.path.join(os.path.dirname(os.path.dirname(os.path.abspath(__file__))), "pricing.json")
    # 读取现有配置作为缺失字段的兜底（允许部分更新）
    try:
        with open(pricing_path, "r", encoding="utf-8") as f:
            current = json.load(f)
    except (FileNotFoundError, json.JSONDecodeError):
        current = {}

    merged = dict(current)

    # P1-4：边界钳制 + 类型校验，非法值直接 400 拒绝（不写盘）。
    # 选择性合并：标量字段按 payload 覆盖；delivery_percentages / urgency_prices 为空 dict
    # 时视为未修改（保留现有），防御前端误传空表清空服务器配置。
    try:
        for _k in ("simplex_price", "duplex_price", "color_simplex_price", "color_duplex_price",
                   "cover_page_price", "pickup_address"):
            if _k in payload:
                merged[_k] = payload[_k]
        merged["simplex_price"] = max(0.01, min(99.99, float(merged.get("simplex_price", 0.2))))
        merged["duplex_price"] = max(0.01, min(99.99, float(merged.get("duplex_price", 0.3))))
        merged["color_simplex_price"] = max(0.01, min(99.99, float(merged.get("color_simplex_price", 0.4))))
        merged["color_duplex_price"] = max(0.01, min(99.99, float(merged.get("color_duplex_price", 0.6))))
        merged["cover_page_price"] = max(0.0, min(99.99, float(merged.get("cover_page_price", 0.1))))
        merged["pickup_address"] = str(merged.get("pickup_address", "") or "")[:100]
        dp = payload.get("delivery_percentages")
        if dp is not None and not isinstance(dp, dict):
            return jsonify({"success": False, "message": "delivery_percentages 格式不正确"}), 400
        if dp:
            merged["delivery_percentages"] = {
                str(k): max(0.0, min(100.0, float(v))) for k, v in dp.items()
            }
        merged["delivery_locations"] = [str(x) for x in (merged.get("delivery_locations") or list(merged.get("delivery_percentages", {}).keys()))]
        up = payload.get("urgency_prices")
        if up is not None and not isinstance(up, dict):
            return jsonify({"success": False, "message": "urgency_prices 格式不正确"}), 400
        if up:
            ordered_up = {str(k): max(0.0, min(99.99, float(v))) for k, v in up.items()}
            # 按档位业务顺序重排（低→中→高），未知档位按原顺序追加在后
            sorted_up = {lvl: ordered_up[lvl] for lvl in ("低", "中", "高") if lvl in ordered_up}
            for _k, _v in ordered_up.items():
                if _k not in sorted_up:
                    sorted_up[_k] = _v
            merged["urgency_prices"] = sorted_up
        merged["urgency_levels"] = [str(x) for x in (merged.get("urgency_levels") or list(merged.get("urgency_prices", {}).keys()))]
    except (TypeError, ValueError):
        return jsonify({"success": False, "message": "定价参数格式不正确"}), 400

    # 原子写盘：先写临时文件再替换，避免进程中断留下半个 pricing.json
    tmp_path = pricing_path + ".tmp"
    try:
        with open(tmp_path, "w", encoding="utf-8") as f:
            json.dump(merged, f, ensure_ascii=False, indent=2)
        os.replace(tmp_path, pricing_path)
    except OSError:
        try:
            if os.path.exists(tmp_path):
                os.remove(tmp_path)
        except OSError:
            pass
        return jsonify({"success": False, "message": "定价配置写入失败"}), 500

    print(f"定价配置已更新: 单面={merged['simplex_price']} 双面={merged['duplex_price']} "
          f"首页费={merged['cover_page_price']} 派送地点={len(merged['delivery_percentages'])} 个")
    return jsonify({"success": True, "message": "定价配置已更新", "pricing": merged})


_EXPORT_NAMES = (
    "abandon_order",
    "abandon_reserved_order",
    "accept_order",
    "cancel_order",
    "get_order_detail",
    "get_order_price",
    "get_orders",
    "get_pricing",
    "next_order_number",
    "order_file_coverage",
    "pull_queued_orders",
    "reject_order",
    "save_pricing",
    "submit_order",
)


_ROUTES = (
    ('/api/next_order_number', 'next_order_number', ('GET',), ()),
    ('/api/submit_order', 'submit_order', ('POST',), ('_APP.require_printer_access',)),
    ('/api/pull_queued_orders', 'pull_queued_orders', ('GET',), ()),
    ('/api/orders', 'get_orders', ('GET',), ('_APP.login_required',)),
    ('/api/order/<order_id>', 'get_order_detail', ('GET',), ('_APP.login_required',)),
    ('/api/order_price/<order_id>', 'get_order_price', ('GET',), ('_APP.login_required',)),
    ('/api/cancel_order', 'cancel_order', ('POST',), ('_APP.login_required',)),
    ('/api/accept_order', 'accept_order', ('POST',), ()),
    ('/api/reject_order', 'reject_order', ('POST',), ()),
    ('/api/abandon_order', 'abandon_order', ('POST',), ()),
    ('/api/abandon_reserved_order', 'abandon_reserved_order', ('POST',), ()),
    ('/api/order_file/<int:order_file_id>/coverage', 'order_file_coverage', ('GET',), ()),
    ('/api/pricing', 'get_pricing', ('GET',), ()),
    ('/api/pricing', 'save_pricing', ('POST',), ("_APP.require_printer_scope('admin')",)),
)


def register_orders_blueprint(app_obj, app_module):
    """按原 @app.route / 鉴权 decorator 顺序把路由注册回 Flask app（endpoint 名不变）。"""
    global _APP
    _APP = app_module
    for rule, endpoint, methods, decos in _ROUTES:
        view = globals()[endpoint]
        for deco_src in reversed(decos):
            view = eval(deco_src, {"_APP": _APP})(view)
        globals()[endpoint] = view
        app_obj.add_url_rule(rule, endpoint, view, methods=list(methods))
    return {name: globals()[name] for name in _EXPORT_NAMES}
