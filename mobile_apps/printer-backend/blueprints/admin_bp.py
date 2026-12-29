# -*- coding: utf-8 -*-
"""管理后台蓝图：管理员/临时授权/存储/安全/最近订单/下载码/许可/发布端（B4 自 app.py 迁出，纯搬运）。

2026-12-22 单文件巨石拆分：自 app.py 纯搬运。对外 URL / 响应 / 事务边界不变。
依赖解析：本模块内的函数/类互相直接用名字；对 app.py 仍保留的全局（配置、锁、其他模块函数）
一律通过 ``_APP.<name>`` 在调用时动态读取，保证测试 monkeypatch 与运行时重赋值语义等价。
"""
from __future__ import annotations

import os
import secrets
import uuid
from datetime import datetime, timedelta

from flask import g, request, jsonify, send_file


# S3-04（DS-24）：文件访问审计（谁、读了哪个文件、何时）。
# 独立模块：不 import Flask、不依赖 app 的任何全局量；坏了也只影响"记不记"，不影响主流程。
import file_audit


import sys as _sys
_APP = _sys.modules.get("app")
if _APP is None or not hasattr(_APP, "app"):
    _APP = _sys.modules.get("__main__")
if _APP is None or not hasattr(_APP, "app"):
    raise RuntimeError("blueprints.admin_bp 必须由 app.py 导入（依赖 app 模块动态解析）")

def admin_file_preview(file_id):
    """管理端文件预览图（同 /api/file_preview/<id>，鉴权换成 printer token admin scope）。"""
    ctx = _APP._preview_request_context(file_id, "", allow_any=True, actor="printer",
                                   engine=request.args.get("engine"))
    if isinstance(ctx, tuple):
        return ctx
    return _APP._preview_page_response(file_id, ctx, openid="", actor="printer",
                                  engine=ctx.get("engine", ""))


def admin_local_order_thumb():
    """管理端跨机读取**本地单**的云端缩略图（鉴权同 admin_file_preview：printer token admin scope）。

    GET /api/admin/local_order_thumb?order_number=<订单号>&name=<文件名>&page=N
    用于 A 电脑本地打印上报的订单，在 B 电脑的收支清算页点击文件名时从云端拉取预览。
    """
    client_ip = (request.remote_addr or "unknown")[:64]
    if not _APP._rate_limit(f"admin_local_thumb:{client_ip}", 180, 60):
        return jsonify({"success": False, "code": "rate_limited", "message": "请求过于频繁，请稍后再试"}), 429
    order_number = (request.args.get("order_number") or "").strip()[:64]
    name = (request.args.get("name") or "").strip()[:200]
    if not order_number or not name:
        return jsonify({"success": False, "code": "bad_args", "message": "缺少 order_number 或 name"}), 400
    try:
        page_no = int(request.args.get("page", 1))
    except (TypeError, ValueError):
        page_no = 1
    page_no = max(1, min(999, page_no))
    pages = _APP._local_thumb_pages(order_number, name)
    path = _APP._local_thumb_find(order_number, name, page_no)
    if not path:
        if page_no > 1 and pages > 0:
            return jsonify({
                "success": False, "code": "page_out_of_range", "pages": pages,
                "message": f"第 {page_no} 页没有云端缩略图（云端仅保存了前 {pages} 页）",
            }), 404
        if _APP._local_order_row(order_number) is None:
            return jsonify({
                "success": False, "code": "order_not_found",
                "message": "云端未找到该本地订单记录，无法获取缩略图",
            }), 404
        return jsonify({
            "success": False, "code": "thumb_missing",
            "message": "云端暂无该本地单缩略图（可能打印时该电脑离线、工具版本过旧未回传，或已按保留期自动/手动清理）",
        }), 404
    ext = os.path.splitext(path)[1].lower().lstrip(".")
    _APP._audit_file_access("local_order_thumb", "ok", file_id=order_number,
                            openid="", actor="printer", ext=ext)
    mime = _APP._PREVIEW_MIME["webp"] if path.lower().endswith(".webp") else _APP._PREVIEW_MIME["jpeg"]
    resp = send_file(path, mimetype=mime, max_age=3600, conditional=True)
    resp.headers["X-Preview-Page"] = str(int(page_no))
    resp.headers["X-Preview-Pages"] = str(int(pages or page_no))
    resp.headers["X-Thumb-Source"] = "cloud"
    return resp


def admin_file_audit():
    """S3-04（DS-24）：管理员查询「文件访问审计」（谁、读了哪个文件、何时）。

    只读旁路日志，不碰业务库。参数（全部可选）：
      file_id / openid / action / result / since / until / limit(1..500，默认 100) / stats=1
    返回 `{success, entries, count}`；`stats=1` 时多一个 `stats`（季度报告口径）。
    审计日志里**没有**原文件名/绝对路径，只有 file_id + 扩展名（S2-11）。
    """
    role = _APP.compute_role(g.openid)
    if role not in ("admin", "super_admin"):
        return jsonify({"success": False, "message": "需要管理员权限"}), 403
    if not _APP._rate_limit_ok(f"file_audit:{g.openid}", 30, 60):
        return jsonify({"success": False, "message": "查询过于频繁，请稍后再试"}), 429

    try:
        limit = int(request.args.get("limit", 100))
    except (TypeError, ValueError):
        limit = 100
    limit = max(1, min(500, limit))  # 上限 500：避免一次请求把几十万行读进内存

    since = (request.args.get("since") or "").strip()[:40]
    until = (request.args.get("until") or "").strip()[:40]
    try:
        entries = file_audit.query(
            file_id=(request.args.get("file_id") or "").strip()[:64],
            openid=(request.args.get("openid") or "").strip()[:128],
            action=(request.args.get("action") or "").strip()[:32],
            result=(request.args.get("result") or "").strip()[:16],
            since=since or None, until=until or None, limit=limit)
    except ValueError:
        # 不把异常文本回给客户端（S2-11）：给出固定的参数说明即可
        return jsonify({"success": False,
                        "message": "时间参数格式不合法（支持 ISO8601 / YYYY-MM-DD[ HH:MM:SS]）"}), 400

    body = {"success": True, "entries": entries, "count": len(entries)}
    if (request.args.get("stats") or "").strip().lower() in ("1", "true", "yes"):
        try:
            body["stats"] = file_audit.stats(since=since or None, until=until or None)
        except ValueError:
            return jsonify({"success": False,
                            "message": "时间参数格式不合法（支持 ISO8601 / YYYY-MM-DD[ HH:MM:SS]）"}), 400
    return jsonify(body)


def publisher_upload():
    """本机设备上传「提交云端订单」用的文件（设备 token + X-Client-Id，admin scope）。

    复用 /api/upload 的全部校验；归属记 files.openid='local' + files.publisher_client=本机，
    配额按设备独立统计（publisher_quota_mb，默认 2 GB）。
    """
    client_id, err = _APP._publisher_auth()
    if err:
        return err
    if not _APP._rate_limit(f"publisher_upload:{client_id}", 30, 60):
        return jsonify({"success": False, "code": "RATE_LIMITED",
                        "message": "上传过于频繁，请稍后再试"}), 429
    return _APP._upload_file_core("local", publisher_client=client_id)


def publisher_create_order():
    """本地打印工具向任意接单设备下单（设备 token + X-Client-Id，admin scope）。

    建出来的是**内部单**：openid='local'、source='local'、is_admin_print=1、owner_name=设备绑定
    所有者、submitted_by_client=本机。定价/页数/打回/幂等与移动端**同一份**核心实现。
    定时单必须有目标设备；立即单可空目标（= 任意在线接单设备）。
    """
    client_id, err = _APP._publisher_auth()
    if err:
        return err
    if not _APP._rate_limit(f"publisher_submit:{client_id}", 20, 60):
        return jsonify({"success": False, "code": "RATE_LIMITED",
                        "message": "提交过于频繁，请稍后再试"}), 429

    try:
        data = request.get_json(silent=True)
    except RecursionError:
        data = None
    if not isinstance(data, dict) or not data:
        return jsonify({"success": False, "code": "BAD_REQUEST",
                        "message": "请提供 JSON 数据"}), 400

    owner_name = (_APP.get_device_owner(client_id) or "").strip()
    if not owner_name:
        return jsonify({
            "success": False, "code": "OWNER_NOT_BOUND",
            "message": "本机尚未绑定所有者：请在 收支清算 → 授权 页面绑定后再提交",
        }), 409

    print(f"  [PUBLISH] client={client_id} mode={data.get('schedule_mode') or 'now'} "
          f"target={data.get('target_client_id') or '-'} files={len(data.get('files') or [])}")
    ident = _APP.OrderIdentity(
        openid="local",
        source="local",
        user_is_admin=True,
        default_is_admin_print=1,
        owner_name=owner_name,
        owner_locked=True,
        strict_target=True,
        allow_any_target=True,
        schedule_absolute=True,
        consume_temp_license=False,
        submitted_by_client=client_id,
        idempotency_minutes=None,
        publisher_client=client_id,
    )
    return _APP._create_order_core(data, ident)


def publisher_time():
    """服务器时间（publisher 客户端打开对话框时校准「现在」；倒计时展示用）。"""
    client_id, err = _APP._publisher_auth()
    if err:
        return err
    if not _APP._rate_limit(f"publisher_time:{client_id}", 60, 60):
        return jsonify({"success": False, "code": "RATE_LIMITED",
                        "message": "查询过于频繁"}), 429
    return jsonify({"success": True, **_APP._server_time_fields()})


def publisher_list_orders():
    """提交端查自己提交的内部单（状态 / 目标在线 / 定时 / 子任务）。

    只返回 openid='local' 且 submitted_by_client=本机 的单；`ids` / `client_request_id`
    只是过滤条件，**不是授权**（仍强制本机过滤）。
    """
    client_id, err = _APP._publisher_auth()
    if err:
        return err
    if not _APP._rate_limit(f"publisher_query:{client_id}", 60, 60):
        return jsonify({"success": False, "code": "RATE_LIMITED",
                        "message": "查询过于频繁"}), 429

    where = ["openid = 'local'", "submitted_by_client = ?"]
    args = [client_id]
    ids_raw = (request.args.get("ids") or "").strip()
    req_id = (request.args.get("client_request_id") or "").strip()
    if ids_raw:
        ids = []
        for part in ids_raw.split(","):
            part = part.strip()
            if part.isdigit():
                ids.append(int(part))
        if not ids:
            return jsonify({"success": False, "code": "BAD_REQUEST",
                            "message": "ids 必须是逗号分隔的数字"}), 400
        where.append("id IN (%s)" % ",".join("?" for _ in ids))
        args.extend(ids)
    if req_id:
        where.append("client_request_id = ?")
        args.append(req_id[:128])

    conn = _APP.get_db()
    try:
        rows = conn.execute(
            "SELECT id, order_number, status, source, is_admin_print, owner_name,"
            " target_client, received_client, schedule_mode, scheduled_at,"
            " auto_print, remark, created_at, total_price FROM orders"
            " WHERE " + " AND ".join(where) + " ORDER BY id DESC LIMIT 50",
            args,
        ).fetchall()
        online = set(_APP.get_active_clients())
        claiming = set(_APP.get_claiming_device_ids())
        out = []
        for r in rows:
            frows = conn.execute(
                "SELECT id, file_name, status, page_count, copies, duplex, reject_reason"
                " FROM order_files WHERE order_id = ? ORDER BY sort_index ASC, id ASC",
                (r["id"],),
            ).fetchall()
            files = []
            status_reason = ""
            for fr in frows:
                if not status_reason and (fr["reject_reason"] or "").strip():
                    status_reason = str(fr["reject_reason"]).strip()
                files.append({
                    "task_id": fr["id"],
                    "file_name": fr["file_name"],
                    "status": fr["status"],
                    "page_count": int(fr["page_count"] or 0),
                    "copies": int(fr["copies"] or 1),
                    "duplex": fr["duplex"] or "on",
                    "reject_reason": fr["reject_reason"] or "",
                    "stage": "",
                })
            target = r["target_client"] or ""
            recv = r["received_client"] or ""
            at = r["scheduled_at"] or ""
            agg_st = _APP.aggregate_order_status(conn, r["id"]) or (r["status"] or "")
            out.append({
                "order_id": r["id"],
                "order_number": r["order_number"] or "",
                "status": agg_st,
                "status_reason": status_reason,
                "source": r["source"] or "",
                "is_admin_print": bool(r["is_admin_print"]),
                "owner_name": r["owner_name"] or "",
                "target_client_id": target,
                "target_label": _APP.device_display_label(target) if target else "",
                "target_online": bool(target) and target in online,
                "target_claiming": bool(target) and target in claiming,
                "received_client": recv,
                "received_label": _APP.device_display_label(recv) if recv else "",
                "auto_print": int(r["auto_print"] or 0),
                "remark": (r["remark"] or "").strip(),
                "schedule_mode": r["schedule_mode"] or "now",
                "scheduled_at": at,
                "scheduled_ts": _APP._iso_to_ts(at) if at else 0,
                "created_at": r["created_at"],
                "total_price": float(r["total_price"] or 0),
                "files": files,
            })
    finally:
        conn.close()
    return jsonify({"success": True, **_APP._server_time_fields(), "orders": out})


def admin_device_pin_order():
    """设置「接单设备置顶顺序」（2026-10；仅 admin / super_admin）。

    body: {"order": [client_id, ...]} —— 第一项就是移动端默认选中的设备。
    服务端归一化（顺序固定）：去重保序 → 丢弃不在「启用接单 ∩ 注册表存在」集合里的 cid
    （长度 > 64 的也丢） → 截断到最多 50 项；返回 {"success": true, "pin_order": [...]}。
    畸形请求体（非 dict / order 不是 list / 元素不是 str）一律 400，绝不 500 —— 这条接口
    一旦 500，置顶就会变成把整张设备选择页弄白的故障点。
    写盘失败：旧文件原样保留（原子写天然保证），返回 success:false 并带上当前生效顺序。
    """
    role = _APP.compute_role(getattr(g, "openid", "") or "")
    if role not in ("admin", "super_admin"):
        return jsonify({"success": False, "message": "需要管理员权限"}), 403

    try:
        data = request.get_json(silent=True)
    except RecursionError:
        # 深嵌套请求体会让 json.loads 抛 RecursionError（不是 ValueError，silent=True 挡不住）
        return jsonify({"success": False, "message": "请求体格式不合法"}), 400
    if not isinstance(data, dict):
        return jsonify({"success": False, "message": "请求体必须是 JSON 对象"}), 400
    raw = data.get("order")
    if not isinstance(raw, list):
        return jsonify({"success": False, "message": "order 必须是数组"}), 400
    if any(not isinstance(cid, str) for cid in raw):
        return jsonify({"success": False, "message": "order 里每一项都必须是字符串"}), 400

    order = _APP.sanitize_pin_order(raw, _APP.get_pin_valid_cids())
    if not _APP.save_device_pin_order(order, getattr(g, "openid", "") or ""):
        # 原子写失败 ⇒ 旧文件没动过；如实回报，别让前端以为改成功了
        return jsonify({"success": False, "message": "保存失败，置顶顺序未改变",
                        "pin_order": _APP.get_effective_pin_order()}), 500
    print(f"[DEV] 接单设备置顶顺序已更新（{role}）: {order}")
    return jsonify({"success": True, "pin_order": order})


def publisher_cancel():
    """本地工具取消自己提交/目标为本机的内部单（未出纸前）。"""
    client_id, err = _APP._publisher_auth()
    if err:
        return err
    if not _APP._rate_limit(f"publisher_cancel:{client_id}", 10, 60):
        return jsonify({"success": False, "code": "RATE_LIMITED",
                        "message": "操作过于频繁，请稍后再试"}), 429
    data = request.get_json(silent=True) or {}
    try:
        order_id = int(data.get("order_id"))
    except (TypeError, ValueError):
        return jsonify({"success": False, "code": "BAD_REQUEST",
                        "message": "缺少或非法的 order_id"}), 400
    return _APP._cancel_order_core(order_id, publisher_client=client_id)


def authorized_users():
    """管理员/超级管理员查看自己的“历史授权用户”：所有被本管理员授权过的用户
    （管理员 + 临时用户，含已移除/已过期），每个用户附全部密钥记录（支持多次授权）。
    """
    role = _APP.compute_role(g.openid)
    if role != "admin":
        return jsonify({"success": False, "message": "仅限管理员操作"}), 403

    now_str = datetime.now().strftime("%Y-%m-%d %H:%M:%S")
    conn = _APP.get_user_db()
    rows = conn.execute(
        """SELECT DISTINCT lk.used_by AS openid
           FROM license_keys lk
           WHERE lk.created_by = ? AND lk.used_by IS NOT NULL""",
        (g.openid,),
    ).fetchall()
    user_openids = [r["openid"] for r in rows]

    # 从 orders.db 批量查询每个用户的最近订单和订单数
    order_stats = {}
    if user_openids:
        orders_conn = _APP.get_db()
        try:
            # 用 IN 一次查询所有用户的最近订单时间
            placeholders = ",".join("?" for _ in user_openids)
            last_rows = orders_conn.execute(
                f"""SELECT openid, MAX(created_at) AS last_order, COUNT(*) AS order_count
                    FROM orders
                    WHERE openid IN ({placeholders})
                    GROUP BY openid""",
                user_openids,
            ).fetchall()
            for lr in last_rows:
                order_stats[lr["openid"]] = {
                    "last_order": lr["last_order"] or "",
                    "order_count": lr["order_count"] or 0,
                }
            # v4.4：并入归属本地订单 —— 用户绑定收支成员后，该成员名下的本地打印订单
            # （source='local', owner_name=成员名）计入该用户的关联订单数与最近订单时间，
            # 与任务列表 /api/orders?openid= 的归并口径保持一致。
            bound_map = {}  # openid → 绑定的成员名
            for oid in user_openids:
                b = _APP._get_bound_owner_name(oid)
                if b:
                    bound_map[oid] = b
            if bound_map:
                names = sorted(set(bound_map.values()))
                ph = ",".join("?" for _ in names)
                local_rows = orders_conn.execute(
                    f"""SELECT owner_name, MAX(created_at) AS last_order, COUNT(*) AS order_count
                        FROM orders
                        WHERE source = 'local' AND owner_name IN ({ph})
                        GROUP BY owner_name""",
                    names,
                ).fetchall()
                local_by_name = {r["owner_name"]: r for r in local_rows}
                for oid, bname in bound_map.items():
                    lr = local_by_name.get(bname)
                    if not lr:
                        continue
                    st = order_stats.setdefault(oid, {"last_order": "", "order_count": 0})
                    st["order_count"] += lr["order_count"] or 0
                    lo = lr["last_order"] or ""
                    if lo and (not st["last_order"] or lo > st["last_order"]):
                        st["last_order"] = lo
        finally:
            orders_conn.close()

    users = []
    for r in rows:
        openid = r["openid"]
        urow = conn.execute(
            "SELECT nickname, avatar_path, role, temp_until, removed_at, removed_by FROM users WHERE openid = ?",
            (openid,),
        ).fetchone()
        key_rows = conn.execute(
            """SELECT key, type, created_at, used_at, expires_at, validity_minutes, order_id, status
               FROM license_keys
               WHERE created_by = ? AND used_by = ?
               ORDER BY id DESC""",
            (g.openid, openid),
        ).fetchall()

        cur_role = _APP.compute_role(openid)
        removed = bool(urow and urow["removed_at"])
        if removed:
            status = "removed"
        elif cur_role == "admin":
            status = "permanent"
        elif urow and urow["temp_until"] and urow["temp_until"] > now_str:
            status = "active"
        else:
            status = "expired"

        types = sorted({(k["type"] or "temp") for k in key_rows})
        license_type = "admin" if "admin" in types else ("temp" if "temp" in types else "")
        license_type_label = "both" if len(types) > 1 else license_type

        records = [{
            "key": k["key"],
            "type": k["type"] or "temp",
            "created_at": k["created_at"],
            "used_at": k["used_at"],
            "expires_at": k["expires_at"],
            "validity_minutes": k["validity_minutes"],
            "order_id": k["order_id"],
            "status": k["status"],
        } for k in key_rows]
        latest_key = records[0] if records else None

        stats = order_stats.get(openid, {})
        users.append({
            "openid": openid,
            "openid_short": openid[:8] + "..." if openid else "",
            "nickname": ((urow["nickname"] if urow and urow["nickname"] else "") or "未知用户"),
            "avatar_url": _APP.get_avatar_url(openid, (urow["avatar_path"] if urow else "") or ""),
            "role": cur_role,
            "is_super": bool(_APP.SUPER_ADMIN_OPENID and openid == _APP.SUPER_ADMIN_OPENID),
            "removed": removed,
            "removed_at": (urow["removed_at"] if urow else None),
            "removed_by": (urow["removed_by"] if urow else None),
            "status": status,
            "license_type": license_type_label,
            "latest_key": latest_key,
            "records": records,
            "last_order": stats.get("last_order", ""),
            "order_count": stats.get("order_count", 0),
        })
    conn.close()
    # 按最近使用密钥时间降序排列
    users.sort(key=lambda u: (u["latest_key"] or {}).get("used_at") or "", reverse=True)

    return jsonify({"success": True, "users": users, "count": len(users)})


def admin_temp_users():
    """“已临时授权的普通用户”：本管理员创建的临时密钥所授权、且未被移除的普通用户。
    卡片仅用于展示 + 左滑移除（无跳转）。
    """
    if _APP.compute_role(g.openid) != "admin":
        return jsonify({"success": False, "message": "仅限管理员操作"}), 403

    now_str = datetime.now().strftime("%Y-%m-%d %H:%M:%S")
    conn = _APP.get_user_db()
    rows = conn.execute(
        """SELECT DISTINCT lk.used_by AS openid
           FROM license_keys lk
           WHERE lk.created_by = ? AND lk.type = 'temp' AND lk.used_by IS NOT NULL""",
        (g.openid,),
    ).fetchall()

    users = []
    for r in rows:
        openid = r["openid"]
        urow = conn.execute(
            "SELECT nickname, avatar_path, temp_until, removed_at, role FROM users WHERE openid = ?",
            (openid,),
        ).fetchone()
        if not urow or urow["removed_at"]:
            continue
        if _APP.compute_role(openid) == "admin":
            continue  # 已是管理员 → 显示在“管理管理员”，不在此模块
        lrow = conn.execute(
            """SELECT key, type, created_at, used_at, expires_at, order_id, status
               FROM license_keys
               WHERE used_by = ? AND type = 'temp'
               ORDER BY id DESC LIMIT 1""",
            (openid,),
        ).fetchone()
        active = bool(urow["temp_until"] and urow["temp_until"] > now_str)
        users.append({
            "openid": openid,
            "openid_short": openid[:8] + "..." if openid else "",
            "nickname": (urow["nickname"] or "") or "未知用户",
            "avatar_url": _APP.get_avatar_url(openid, urow["avatar_path"] or ""),
            "status": "active" if active else "expired",
            "temp_until": urow["temp_until"],
            "license_key": (lrow["key"] if lrow else ""),
            "license_used_at": (lrow["used_at"] if lrow else ""),
            "license_expires_at": (lrow["expires_at"] if lrow else ""),
            "order_id": (lrow["order_id"] if lrow else None),
        })
    conn.close()
    users.sort(key=lambda u: u["license_used_at"] or "", reverse=True)
    return jsonify({"success": True, "users": users, "count": len(users)})


def admin_remove_user():
    """管理员/超级管理员手动移除“已临时授权的普通用户”：
    清除其临时授权并记录移除信息（removed_at/removed_by），密钥记录保留。
    普通管理员只能移除自己授权过的用户；超级管理员可移除任意用户。
    """
    if _APP.compute_role(g.openid) != "admin":
        return jsonify({"success": False, "message": "仅限管理员操作"}), 403

    data = request.get_json() or {}
    target_openid = (data.get("openid", "") or "").strip()
    if not target_openid:
        return jsonify({"success": False, "message": "缺少 openid 参数"}), 400

    if not (_APP.SUPER_ADMIN_OPENID and g.openid == _APP.SUPER_ADMIN_OPENID):
        conn = _APP.get_user_db()
        try:
            licensed = conn.execute(
                "SELECT 1 FROM license_keys WHERE created_by = ? AND used_by = ? AND type = 'temp' LIMIT 1",
                (g.openid, target_openid),
            ).fetchone()
        finally:
            conn.close()
        if not licensed:
            return jsonify({"success": False, "message": "无权移除该用户"}), 403

    now_str = datetime.now().strftime("%Y-%m-%d %H:%M:%S")
    conn = _APP.get_user_db()
    try:
        conn.execute(
            "UPDATE users SET temp_until = NULL, removed_at = ?, removed_by = ?, updated_at = ? WHERE openid = ?",
            (now_str, g.openid, now_str, target_openid),
        )
        conn.commit()
    finally:
        conn.close()
    print(f"管理员 {g.openid[:8]}... 移除了临时用户 {target_openid[:8]}...")
    return jsonify({"success": True, "message": "已移除该用户"})


def admin_user_detail():
    """管理员/超级管理员查看指定用户的卡片信息（头像、昵称、角色、许可密钥详情）。
    超级管理员可查任意用户；普通管理员只能查看自己授权过的用户（保护隐私）。
    license_info 与 /api/me 一致：取该用户最近一条已使用的密钥（不限是否过期），
    并附带创建时间/使用时间/有效期/是否过期等详细字段。
    """
    if _APP.compute_role(g.openid) != "admin":
        return jsonify({"success": False, "message": "仅限管理员操作"}), 403

    openid = _APP._target_openid_arg()
    if not openid:
        return jsonify({"success": False, "message": "缺少 openid 参数"}), 400

    # 普通管理员只能查看自己创建密钥授权过的用户
    if not (_APP.SUPER_ADMIN_OPENID and g.openid == _APP.SUPER_ADMIN_OPENID):
        conn = _APP.get_user_db()
        try:
            licensed = conn.execute(
                "SELECT 1 FROM license_keys WHERE created_by = ? AND used_by = ? LIMIT 1",
                (g.openid, openid),
            ).fetchone()
        finally:
            conn.close()
        if not licensed:
            return jsonify({"success": False, "message": "无权查看该用户"}), 403

    conn = _APP.get_user_db()
    try:
        urow = conn.execute(
            "SELECT nickname, avatar_path FROM users WHERE openid = ?", (openid,)
        ).fetchone()
        now_str = datetime.now().strftime("%Y-%m-%d %H:%M:%S")
        lk_row = conn.execute(
            """SELECT lk.key, lk.type, lk.created_at, lk.used_at, lk.expires_at,
                      lk.validity_minutes, lk.created_by,
                      u2.nickname AS creator_nickname
               FROM license_keys lk
               LEFT JOIN users u2 ON lk.created_by = u2.openid
               WHERE lk.used_by = ?
               ORDER BY lk.id DESC LIMIT 1""",
            (openid,),
        ).fetchone()
    finally:
        conn.close()

    target_role = _APP.compute_role(openid)
    license_info = None
    if lk_row:
        # 用户当前是管理员（永久授权）或密钥本身是 admin 类型 → 视为永久；
        # 只有临时许可才按到期时间判断是否过期。
        is_permanent = (target_role == "admin") or (lk_row["type"] == "admin")
        license_info = {
            "key": lk_row["key"],
            "type": lk_row["type"] or "temp",
            "creator_openid": lk_row["created_by"],
            "creator_nickname": lk_row["creator_nickname"] or "",
            "created_at": lk_row["created_at"],
            "used_at": lk_row["used_at"],
            "expires_at": lk_row["expires_at"],
            "validity_minutes": lk_row["validity_minutes"],
            "expired": False if is_permanent else not (
                lk_row["expires_at"] and lk_row["expires_at"] > now_str
            ),
        }

    return jsonify({
        "success": True,
        "openid": openid,
        "nickname": (urow["nickname"] if urow and urow["nickname"] else "") or "微信用户",
        "avatar_url": _APP.get_avatar_url(openid, (urow["avatar_path"] if urow else "") or ""),
        "role": target_role,
        "is_super": bool(_APP.SUPER_ADMIN_OPENID and openid == _APP.SUPER_ADMIN_OPENID),
        "license_info": license_info,
    })


def license_create():
    """管理员创建一次性限时许可密钥（1-10 分钟有效）。
    支持 type 参数: 'temp'（临时许可，默认）或 'admin'（永久管理员权限）。
    admin 类型仅超级管理员可创建。
    """
    if _APP.compute_role(g.openid) != "admin":
        return jsonify({"success": False, "message": "仅限管理员操作"}), 403

    data = request.get_json() or {}
    key_type = (data.get("type", "temp") or "temp").strip().lower()
    if key_type not in ("temp", "admin"):
        return jsonify({"success": False, "message": "type 只能为 temp 或 admin"}), 400

    # admin 类型密钥仅超级管理员可创建
    if key_type == "admin":
        if not _APP.SUPER_ADMIN_OPENID or g.openid != _APP.SUPER_ADMIN_OPENID:
            return jsonify({"success": False, "message": "仅超级管理员可创建 admin 类型密钥"}), 403

    import secrets
    now = datetime.now()
    now_str = now.strftime("%Y-%m-%d %H:%M:%S")

    conn = _APP.get_user_db()
    # 生成唯一密钥（全量查重 + 数据库 UNIQUE 约束双保险，避免任何碰撞）
    for _ in range(20):
        license_key = ''.join(secrets.choice('ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789') for _ in range(8))
        dup = conn.execute(
            "SELECT id FROM license_keys WHERE key = ?",
            (license_key,),
        ).fetchone()
        if not dup:
            break

    # admin 和 temp 都使用 1-10 分钟倒计时（admin 被兑换后变永久，temp 兑换后临时授权）
    validity = int(data.get("validity_minutes", 5))
    validity = max(1, min(10, validity))
    expires = now + timedelta(minutes=validity)
    conn.execute(
        """INSERT INTO license_keys (key, created_by, validity_minutes, created_at, expires_at, type, status)
           VALUES (?, ?, ?, ?, ?, ?, 'unused')""",
        (license_key, g.openid, validity,
         now.strftime("%Y-%m-%d %H:%M:%S"),
         expires.strftime("%Y-%m-%d %H:%M:%S"),
         key_type),
    )
    conn.commit()
    conn.close()

    print(f"管理员 {g.openid[:8]}... 创建{key_type}许可密钥: {license_key}, 有效期 {validity} 分钟")
    return jsonify({
        "success": True,
        "key": license_key,
        "type": key_type,
        "expires_at": expires.strftime("%Y-%m-%d %H:%M:%S"),
        "validity_minutes": validity,
    })


def license_redeem():
    """用户兑换许可密钥。
    - temp 类型: 设置 users.temp_until = expires_at（临时打印权限）
    - admin 类型: 设置 users.role = 'admin'（永久管理员）
    """
    # 限速（P1-6 / 防滥用）：每用户每分钟兑换次数上限（管理员可调，单 worker 内存计数）
    if not _APP._rate_limit(f"license_redeem:{g.openid}", _APP._SECURITY["redeem_rate_limit"], 60):
        return jsonify({"success": False, "message": "兑换过于频繁，请稍后再试"}), 429

    data = request.get_json() or {}
    raw_key = (data.get("key", "") or "").strip().upper()
    if len(raw_key) != 8:
        return jsonify({"success": False, "message": "密钥格式不正确"}), 400

    now = datetime.now()
    now_str = now.strftime("%Y-%m-%d %H:%M:%S")

    conn = _APP.get_user_db()
    # 原子条件 UPDATE：仅当未使用且未过期才生效；兑换后标记 status='used'（记录永久保留）
    conn.execute(
        """UPDATE license_keys SET used_by = ?, used_at = ?, status = 'used'
           WHERE key = ? AND used_by IS NULL AND expires_at > ?""",
        (g.openid, now_str, raw_key, now_str),
    )
    conn.commit()

    if conn.total_changes == 0:
        # 密钥不存在、已使用或已过期
        row = conn.execute("SELECT used_by, expires_at FROM license_keys WHERE key = ?", (raw_key,)).fetchone()
        conn.close()
        if not row:
            return jsonify({"success": False, "message": "密钥不存在"}), 404
        if row["used_by"] is not None:
            return jsonify({"success": False, "message": "密钥已被使用"}), 400
        return jsonify({"success": False, "message": "密钥已过期"}), 400

    # 读取密钥类型和过期时间
    key_row = conn.execute(
        "SELECT type, expires_at FROM license_keys WHERE key = ?", (raw_key,)
    ).fetchone()
    key_type = key_row["type"] if key_row else "temp"
    expires_at = key_row["expires_at"] if key_row else now_str

    # 根据密钥类型处理用户权限
    existing = conn.execute("SELECT openid FROM users WHERE openid = ?", (g.openid,)).fetchone()
    if key_type == "admin":
        # admin 类型: 设为管理员，清除临时授权；同时清除历史移除标记（重新授权）
        if existing:
            conn.execute(
                "UPDATE users SET role = 'admin', temp_until = NULL, removed_at = NULL, removed_by = NULL, updated_at = ? WHERE openid = ?",
                (now_str, g.openid),
            )
        else:
            conn.execute(
                "INSERT INTO users (openid, role, temp_until, nickname, avatar_path, updated_at) VALUES (?, 'admin', NULL, '', '', ?)",
                (g.openid, now_str),
            )
    else:
        # temp 类型: 设置临时授权截止时间；同时清除历史移除标记（重新授权）
        if existing:
            conn.execute(
                "UPDATE users SET temp_until = ?, removed_at = NULL, removed_by = NULL, updated_at = ? WHERE openid = ?",
                (expires_at, now_str, g.openid),
            )
        else:
            conn.execute(
                "INSERT INTO users (openid, role, temp_until, nickname, avatar_path, updated_at) VALUES (?, 'guest', ?, '', '', ?)",
                (g.openid, expires_at, now_str),
            )
    conn.commit()
    conn.close()

    print(f"用户 {g.openid[:8]}... 成功兑换{key_type}许可密钥: {raw_key}")
    return jsonify({"success": True, "message": "许可验证成功，您已获得打印权限"})


def license_active():
    """查询当前管理员所有未过期的许可密钥（支持同时创建多个密钥）。
    每个密钥状态: unused（未兑换）/ used_waiting（已兑换等待提交任务）/ used_done（已提交任务）
    """
    if _APP.compute_role(g.openid) != "admin":
        return jsonify({"success": False, "message": "仅限管理员操作"}), 403

    now_str = datetime.now().strftime("%Y-%m-%d %H:%M:%S")
    conn = _APP.get_user_db()
    try:
        rows = conn.execute(
            """SELECT id, key, type, used_by, order_id, validity_minutes, created_at, expires_at, status
               FROM license_keys
               WHERE created_by = ? AND expires_at > ?
                 AND (status IS NULL OR status NOT IN ('revoked', 'archived', 'finished'))
               ORDER BY id DESC""",
            (g.openid, now_str),
        ).fetchall()

        if not rows:
            return jsonify({"success": True, "active": False, "keys": []})

        keys = []
        # 收集所有 used_by 用户，批量查昵称头像（避免 N+1）
        used_by_set = set()
        for row in rows:
            ub = row["used_by"]
            if ub:
                used_by_set.add(ub)
        user_info = {}
        if used_by_set:
            for ub in used_by_set:
                urow = conn.execute(
                    "SELECT nickname, avatar_path FROM users WHERE openid = ?", (ub,)
                ).fetchone()
                if urow:
                    user_info[ub] = {
                        "nickname": urow["nickname"] or "微信用户",
                        "avatar_url": _APP.get_avatar_url(ub, urow["avatar_path"] or ""),
                    }
                else:
                    user_info[ub] = {"nickname": "微信用户", "avatar_url": ""}

        # 批量查订单状态（orders.db）
        all_used = [row["used_by"] for row in rows if row["used_by"]]
        order_map = {}
        if all_used:
            orders_conn = _APP.get_db()
            try:
                # 查各用户最近订单
                for ub in set(all_used):
                    orow = orders_conn.execute(
                        "SELECT id, status, total_price FROM orders WHERE openid = ? ORDER BY id DESC LIMIT 1",
                        (ub,),
                    ).fetchone()
                    if orow:
                        order_map[ub] = {
                            "order_id": orow["id"],
                            "order_status": orow["status"],
                            "order_total_price": orow["total_price"] or 0,
                        }
            finally:
                orders_conn.close()

        for row in rows:
            r = dict(row)
            used_by = r.get("used_by") or None
            status = "unused"
            order_info = {}
            if used_by:
                oi = order_map.get(used_by)
                # 优先用 license_keys.order_id 关联的订单
                license_oid = r.get("order_id")
                if license_oid and oi and oi.get("order_id") == license_oid:
                    order_info = oi
                    status = "used_done"
                elif oi:
                    order_info = oi
                    status = "used_done"
                else:
                    status = "used_waiting"

            ui = user_info.get(used_by, {})
            keys.append({
                "key": r["key"],
                "type": r.get("type") or "temp",
                "status": status,
                "expires_at": r["expires_at"],
                "validity_minutes": r["validity_minutes"],
                "created_at": r["created_at"],
                "used_by": used_by,
                "used_by_nickname": ui.get("nickname", ""),
                "used_by_avatar_url": ui.get("avatar_url", ""),
                "order_id": order_info.get("order_id"),
                "order_status": order_info.get("order_status"),
                "order_total_price": order_info.get("order_total_price"),
            })

        return jsonify({"success": True, "active": len(keys) > 0, "keys": keys})
    except Exception as e:
        import traceback
        traceback.print_exc()
        print(f"[ERROR] /api/license/active 查询失败: {e}")
        return jsonify({"success": False, "message": "服务器内部错误"}), 500
    finally:
        conn.close()


def license_revoke():
    """管理员作废/归档指定的许可密钥（行保留，不影响已获得的授权）：
    - 未使用密钥 → status='revoked'（作废，他人无法再使用）
    - 已使用密钥 → status='archived'（从“活跃密钥”列表移除卡片，授权记录保留在历史授权用户中）
    body: { "key": "ABCD1234" }
    不传 key 则处理该管理员全部密钥（兼容旧版）。
    """
    if _APP.compute_role(g.openid) != "admin":
        return jsonify({"success": False, "message": "仅限管理员操作"}), 403

    data = request.get_json() or {}
    target_key = (data.get("key", "") or "").strip().upper()

    conn = _APP.get_user_db()
    # 软处理，行永久保留：未使用 → revoked（作废）；已使用 → archived（归档，移出活跃列表）。
    if target_key:
        conn.execute(
            """UPDATE license_keys
               SET status = CASE WHEN used_by IS NULL THEN 'revoked' ELSE 'archived' END
               WHERE key = ? AND created_by = ?""",
            (target_key, g.openid),
        )
    else:
        # 兼容旧版：处理该管理员全部密钥（未使用作废，已使用归档）
        conn.execute(
            """UPDATE license_keys
               SET status = CASE WHEN used_by IS NULL THEN 'revoked' ELSE 'archived' END
               WHERE created_by = ?""",
            (g.openid,),
        )
    conn.commit()
    conn.close()

    print(f"管理员 {g.openid[:8]}... 作废/归档许可密钥: {target_key or '全部'}")
    return jsonify({"success": True})


def license_finish():
    """管理员结束打印任务：查询许可证关联的订单价格详情，标记许可证为已完成。
    body: { "key": "ABCD1234" }
    """
    if _APP.compute_role(g.openid) != "admin":
        return jsonify({"success": False, "message": "仅限管理员操作"}), 403

    data = request.get_json() or {}
    raw_key = (data.get("key", "") or "").strip().upper()

    if len(raw_key) != 8:
        return jsonify({"success": False, "message": "密钥格式不正确"}), 400

    conn = _APP.get_user_db()
    lrow = conn.execute(
        "SELECT id, key, used_by, order_id FROM license_keys WHERE key = ? AND created_by = ?",
        (raw_key, g.openid),
    ).fetchone()

    if not lrow:
        conn.close()
        return jsonify({"success": False, "message": "密钥不存在或不属于您"}), 404

    order_id = lrow["order_id"]
    price_detail = None

    if order_id:
        # 查询订单价格明细（orders / order_files 在 orders.db）
        orders_conn = _APP.get_db()
        try:
            orow = orders_conn.execute(
                "SELECT id, total_price, is_free FROM orders WHERE id = ?",
                (order_id,),
            ).fetchone()
            if orow:
                order = dict(orow)
                of_rows = orders_conn.execute(
                    """SELECT of.id, of.file_name, of.copies, of.page_count, of.duplex, of.page_range,
                              of.total_price, of.is_free, of.status, of.simplex_pages,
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
                    f["per_copy_price"] = _APP.calculate_price(
                        f["page_count"], f.get("duplex", "on"), f.get("page_range", ""),
                        simplex_pages=_APP._row_simplex_pages(f),
                        color_mode=f["color_mode"],
                        pages_per_sheet=f["pages_per_sheet"])
                    f["unit"] = "元/张" if f.get("duplex") == "on" else "元/页"
                    files.append(f)
                price_detail = {
                    "order_id": order["id"],
                    "is_free": bool(order.get("is_free", 0)),
                    # 🔴-C4：与 /api/order_price 同口径 —— 订单级总价（含加急/首页/派送附加费），
                    # 不再用 order_files 小计相加（那会漏掉附加费，管理员结算金额偏低）
                    "total_price": round(float(order.get("total_price") or 0), 2),
                    "files": files,
                }
        finally:
            orders_conn.close()

    # 标记为已完成（status → finished，行保留作为授权记录，绝不硬删）
    conn.execute(
        "UPDATE license_keys SET status = 'finished' WHERE id = ?",
        (lrow["id"],),
    )
    conn.commit()
    conn.close()

    print(f"管理员 {g.openid[:8]}... 结束了密钥 {raw_key} 的打印任务")
    return jsonify({
        "success": True,
        "message": "任务已结束",
        "price_detail": price_detail,
    })


def dl_admin_codes():
    """超管：当前内部码 + 最近创建的码 + 通道状态。"""
    if not _APP._dl_is_super_admin():
        return jsonify({"success": False, "message": "仅限超级管理员操作"}), 403
    now = _APP._dl_now()
    conn = _APP.get_user_db()
    try:
        _APP.ensure_internal_download_code(conn, by=g.openid)  # 首次进来就有一个可用码
        conn.commit()
        rows = conn.execute(
            "SELECT * FROM download_codes ORDER BY (family = 'internal') DESC, id DESC"
            " LIMIT 200").fetchall()
        codes = [_APP._dl_row_to_dict(r, now) for r in rows]
        used_today = _APP._dl_quota_used(conn)
    finally:
        conn.close()
    current = next((c for c in codes
                    if c["family"] == "internal" and c["status"] == "active"
                    and not c["superseded_by"]), None)
    return jsonify({
        "success": True,
        "codes": codes,
        "current": current,
        "channel": {
            "enabled": _APP._dl_channel_enabled(),
            "cos_ready": _APP._dl_cos_ready(),
            "daily_quota": _APP.UPDATE_DL_DAILY_QUOTA,
            "used_today": used_today,
            "github_url": _APP.UPDATE_GITHUB_RELEASE_URL,
            "object_template": _APP.UPDATE_OBJECT_TEMPLATE,
        },
    })


def dl_admin_create():
    """超管：新建内部码（若还没有）或临时码。"""
    if not _APP._dl_is_super_admin():
        return jsonify({"success": False, "message": "仅限超级管理员操作"}), 403
    data = request.get_json(silent=True) or {}
    family = str(data.get("family") or "temp").strip()
    note = str(data.get("note") or "").strip()[:80]
    created_by = g.openid
    conn = _APP.get_user_db()
    try:
        if family == "internal":
            if _APP._dl_current_internal(conn) is not None:
                return jsonify({"success": False,
                                "message": "已存在当前内部码，要换请用「立即更换」"}), 400
            mode = "permanent" if data.get("permanent") else "periodic"
            days = max(1, min(int(data.get("days") or _APP._DL_INTERNAL_DAYS), 3650))
            grace = max(0, min(int(data.get("grace_hours") or _APP._DL_INTERNAL_GRACE), 720))
            new_id, code = _APP._dl_new_internal(
                conn, mode=mode, days=days, grace_hours=grace,
                note=note or "内部工作人员下载码", by=created_by)
        elif family == "temp":
            hours = max(1, min(int(data.get("hours") or 24), 24 * 90))
            max_uses = data.get("max_uses", 1)
            max_uses = None if max_uses in (None, "", 0) else max(1, min(int(max_uses), 999))
            max_devices = data.get("max_devices", 1)
            max_devices = (None if max_devices in (None, "", 0)
                           else max(1, min(int(max_devices), 99)))
            new_id, code = _APP._dl_new_code(
                conn, family="temp", mode="periodic",
                expires_at=_APP._dl_fmt(_APP._dl_now() + timedelta(hours=hours)),
                max_uses=max_uses, max_devices=max_devices, note=note, by=created_by)
        else:
            return jsonify({"success": False, "message": "下载码类型不正确"}), 400
        conn.commit()
        row = conn.execute("SELECT * FROM download_codes WHERE id = ?", (new_id,)).fetchone()
        out = _APP._dl_row_to_dict(row)
    finally:
        conn.close()
    return jsonify({"success": True, "code": out["code"], "cdkey": out["cdkey"], "item": out})


def dl_admin_rotate(cid):
    """超管：立即更换（内部码走轮换+过渡期；临时码直接作废旧码）。"""
    if not _APP._dl_is_super_admin():
        return jsonify({"success": False, "message": "仅限超级管理员操作"}), 403
    data = request.get_json(silent=True) or {}
    now = _APP._dl_now()
    conn = _APP.get_user_db()
    try:
        row = conn.execute("SELECT * FROM download_codes WHERE id = ?", (cid,)).fetchone()
        if row is None:
            return jsonify({"success": False, "message": "下载码不存在"}), 404
        if (row["status"] or "") == "revoked":
            return jsonify({"success": False, "message": "该下载码已作废，不能更换"}), 400
        if (row["family"] or "") == "internal":
            # 「设为永不过期 / 改成定期更换」也走这里：换码的同时改策略是同一件事
            # （旧码一律留 grace_hours 过渡期，现场那台机器不会立刻失效）
            mode = data.get("mode") if data.get("mode") in ("periodic", "permanent") else None
            days_arg = data.get("days")
            days = (max(1, min(int(days_arg), 3650))
                    if days_arg not in (None, "") else None)
            new_id, code = _APP._dl_rotate_internal(conn, row, by=g.openid, mode=mode, days=days)
        else:
            exp, created = _APP._dl_parse(row["expires_at"]), _APP._dl_parse(row["created_at"])
            hours = 24
            if exp and created:
                hours = max(1, int((exp - created).total_seconds() // 3600))
            new_id, code = _APP._dl_new_code(
                conn, family="temp", mode="periodic",
                expires_at=_APP._dl_fmt(now + timedelta(hours=hours)),
                max_uses=row["max_uses"], max_devices=row["max_devices"],
                note=row["note"] or "", by=g.openid)
            conn.execute("UPDATE download_codes SET superseded_by = ?, status = 'revoked',"
                         " revoked_at = ?, revoked_by = ? WHERE id = ?",
                         (new_id, _APP._dl_fmt(now), g.openid, row["id"]))
        conn.commit()
        nrow = conn.execute("SELECT * FROM download_codes WHERE id = ?", (new_id,)).fetchone()
        out = _APP._dl_row_to_dict(nrow)
    finally:
        conn.close()
    return jsonify({"success": True, "code": out["code"], "cdkey": out["cdkey"], "item": out})


def dl_admin_extend(cid):
    """超管：续期（小时/天），从「原到期时间与现在取晚」起算。"""
    if not _APP._dl_is_super_admin():
        return jsonify({"success": False, "message": "仅限超级管理员操作"}), 403
    data = request.get_json(silent=True) or {}
    hours = int(data.get("hours") or 0)
    days = int(data.get("days") or 0)
    if hours <= 0 and days <= 0:
        return jsonify({"success": False, "message": "请指定续期时长"}), 400
    span = timedelta(hours=max(0, hours), days=max(0, days))
    now = _APP._dl_now()
    conn = _APP.get_user_db()
    try:
        row = conn.execute("SELECT * FROM download_codes WHERE id = ?", (cid,)).fetchone()
        if row is None:
            return jsonify({"success": False, "message": "下载码不存在"}), 404
        if (row["mode"] or "periodic") == "permanent" or not row["expires_at"]:
            return jsonify({"success": False, "message": "该下载码永不过期，无需续期"}), 400
        if (row["status"] or "") == "revoked":
            return jsonify({"success": False, "message": "该下载码已作废，不能续期"}), 400
        base = _APP._dl_parse(row["expires_at"]) or now
        base = max(base, now)
        conn.execute("UPDATE download_codes SET expires_at = ?, status = 'active' WHERE id = ?",
                     (_APP._dl_fmt(base + span), cid))
        if (row["family"] or "") == "internal":
            conn.execute("UPDATE download_codes SET rotate_every_days = ? WHERE id = ?",
                         (max(1, int((base + span - (_APP._dl_parse(row["created_at"]) or now))
                                     .total_seconds() // 86400)), cid))
        conn.commit()
        nrow = conn.execute("SELECT * FROM download_codes WHERE id = ?", (cid,)).fetchone()
        out = _APP._dl_row_to_dict(nrow)
    finally:
        conn.close()
    return jsonify({"success": True, "item": out})


def dl_admin_revoke(cid):
    """超管：立即作废（保留记录）。"""
    if not _APP._dl_is_super_admin():
        return jsonify({"success": False, "message": "仅限超级管理员操作"}), 403
    conn = _APP.get_user_db()
    try:
        row = conn.execute("SELECT * FROM download_codes WHERE id = ?", (cid,)).fetchone()
        if row is None:
            return jsonify({"success": False, "message": "下载码不存在"}), 404
        conn.execute("UPDATE download_codes SET status = 'revoked', revoked_at = ?,"
                     " revoked_by = ? WHERE id = ?",
                     (_APP._dl_fmt(_APP._dl_now()), g.openid, cid))
        conn.commit()
    finally:
        conn.close()
    return jsonify({"success": True})


def dl_admin_delete(cid):
    """超管：删除气流码。**已使用过的只作废、不删除**（分发记录必须留痕）。"""
    if not _APP._dl_is_super_admin():
        return jsonify({"success": False, "message": "仅限超级管理员操作"}), 403
    conn = _APP.get_user_db()
    try:
        row = conn.execute("SELECT * FROM download_codes WHERE id = ?", (cid,)).fetchone()
        if row is None:
            return jsonify({"success": False, "message": "下载码不存在"}), 404
        if (row["family"] or "") == "internal":
            return jsonify({"success": False,
                            "message": "内部下载码不能删除，请用「立即更换」或「作废」"}), 400
        if int(row["used_count"] or 0) > 0:
            return jsonify({"success": False,
                            "message": "该下载码已被使用过，只作废不删除（保留分发记录）"}), 400
        conn.execute("DELETE FROM download_codes WHERE id = ?", (cid,))
        conn.commit()
    finally:
        conn.close()
    return jsonify({"success": True})


def dl_admin_switch():
    """超管：COS 下载总闸。关掉之后所有人都只能走 GitHub Release。"""
    if not _APP._dl_is_super_admin():
        return jsonify({"success": False, "message": "仅限超级管理员操作"}), 403
    data = request.get_json(silent=True) or {}
    enabled = bool(data.get("enabled"))
    _APP._dl_flag_set("dl_channel_enabled", "1" if enabled else "0", by=g.openid)
    return jsonify({"success": True, "enabled": enabled})


def dl_admin_grants():
    """超管：最近的下载令牌记录（谁、何时、哪个码、哪个版本、是否已取货）。"""
    if not _APP._dl_is_super_admin():
        return jsonify({"success": False, "message": "仅限超级管理员操作"}), 403
    try:
        limit = max(1, min(int(request.args.get("limit", 50)), 500))
    except (TypeError, ValueError):
        limit = 50
    conn = _APP.get_user_db()
    try:
        rows = conn.execute(
            "SELECT gr.*, c.code AS code FROM download_grants gr"
            " LEFT JOIN download_codes c ON c.id = gr.code_id"
            " ORDER BY gr.id DESC LIMIT ?", (limit,)).fetchall()
        items = [{
            "id": r["id"],
            "code": _APP._dl_format_code(r["code"] or ""),
            "version": r["version"],
            "hwid": r["hwid"] or "",
            "ip": r["ip"] or "",
            "ua": r["ua"] or "",
            "created_at": r["created_at"],
            "expires_at": r["expires_at"],
            "fetched": bool(r["consumed_at"]),
            "hits": int(r["hit_count"] or 0),
        } for r in rows]
        used_today = _APP._dl_quota_used(conn)
    finally:
        conn.close()
    return jsonify({"success": True, "items": items, "used_today": used_today,
                    "daily_quota": _APP.UPDATE_DL_DAILY_QUOTA})


def admin_users_list():
    """管理员查看所有普通用户列表（含头像、昵称、许可时间）"""
    if _APP.compute_role(g.openid) != "admin":
        return jsonify({"success": False, "message": "仅限管理员操作"}), 403

    conn = _APP.get_user_db()
    rows = conn.execute(
        """
        SELECT u.openid, u.nickname, u.avatar_path,
               (SELECT lk.key FROM license_keys lk
                WHERE lk.used_by = u.openid
                ORDER BY lk.used_at DESC LIMIT 1) as license_key,
               (SELECT lk.used_at FROM license_keys lk
                WHERE lk.used_by = u.openid
                ORDER BY lk.used_at DESC LIMIT 1) as licensed_at
        FROM users u
        WHERE u.role = 'user'
        ORDER BY licensed_at DESC
        """
    ).fetchall()
    conn.close()

    users = []
    for row in rows:
        entry = dict(row)
        entry["nickname"] = entry.get("nickname") or "微信用户"
        entry["avatar_url"] = _APP.get_avatar_url(entry["openid"], entry.get("avatar_path") or "")
        entry["licence_key"] = entry.get("license_key") or ""
        entry["licensed_at"] = entry.get("licensed_at") or ""
        users.append(entry)

    return jsonify({
        "success": True,
        "users": users,
        "count": len(users),
    })


def admin_admins_list():
    """超级管理员查看所有管理员列表（含昵称、头像、openid）。
    支持可选分页参数: page（页码，1 起始）、page_size（每页条数，默认 20）。
    """
    if not _APP.SUPER_ADMIN_OPENID or g.openid != _APP.SUPER_ADMIN_OPENID:
        return jsonify({"success": False, "message": "仅限超级管理员操作"}), 403

    page = request.args.get("page", 1, type=int)
    page_size = request.args.get("page_size", 20, type=int)
    page = max(1, page)
    page_size = max(1, min(100, page_size))
    offset = (page - 1) * page_size

    conn = _APP.get_user_db()
    # 统计总数
    total = conn.execute(
        "SELECT COUNT(*) FROM users WHERE role = 'admin'"
    ).fetchone()[0]

    rows = conn.execute(
        """SELECT openid, nickname, avatar_path, updated_at
           FROM users WHERE role = 'admin'
           ORDER BY updated_at DESC
           LIMIT ? OFFSET ?""",
        (page_size, offset),
    ).fetchall()
    conn.close()

    admins = []
    for row in rows:
        entry = dict(row)
        entry["nickname"] = entry.get("nickname") or "微信用户"
        entry["avatar_url"] = _APP.get_avatar_url(entry["openid"], entry.get("avatar_path") or "")
        entry["is_super"] = (entry["openid"] == _APP.SUPER_ADMIN_OPENID)
        admins.append(entry)

    return jsonify({
        "success": True,
        "admins": admins,
        "count": len(admins),
        "total": total,
        "page": page,
        "page_size": page_size,
    })


def admin_remove_admin():
    """超级管理员移除某个管理员（将其 role 改为 guest，清除 temp_until，并记录移除信息）。
    不能移除超级管理员自己。
    被移除的管理员会出现在超级管理员的“历史授权用户”中（状态=已移除）。
    """
    if not _APP.SUPER_ADMIN_OPENID or g.openid != _APP.SUPER_ADMIN_OPENID:
        return jsonify({"success": False, "message": "仅限超级管理员操作"}), 403

    data = request.get_json() or {}
    target_openid = (data.get("openid", "") or "").strip()

    if not target_openid:
        return jsonify({"success": False, "message": "缺少 openid 参数"}), 400

    if target_openid == g.openid:
        return jsonify({"success": False, "message": "不能移除超级管理员自己"}), 400

    now_str = datetime.now().strftime("%Y-%m-%d %H:%M:%S")
    conn = _APP.get_user_db()
    existing = conn.execute(
        "SELECT role FROM users WHERE openid = ? AND role = 'admin'",
        (target_openid,),
    ).fetchone()
    if not existing:
        conn.close()
        return jsonify({"success": False, "message": "用户不是管理员或不存在"}), 404

    conn.execute(
        "UPDATE users SET role = 'guest', temp_until = NULL, removed_at = ?, removed_by = ?, updated_at = ? WHERE openid = ?",
        (now_str, g.openid, now_str, target_openid),
    )
    # 若该管理员没有任何 admin 类型密钥记录（历史硬删导致）→ 补一条归档记录，
    # 保证“移除的管理员必进历史授权用户、授权记录不凭空消失”。
    has_admin_key = conn.execute(
        "SELECT 1 FROM license_keys WHERE used_by = ? AND type = 'admin' LIMIT 1",
        (target_openid,),
    ).fetchone()
    if not has_admin_key:
        import uuid
        archive_key = 'ARCHIVED' + uuid.uuid4().hex[:6].upper()
        conn.execute(
            """INSERT INTO license_keys
               (key, created_by, used_by, validity_minutes, created_at, expires_at, used_at, type, status)
               VALUES (?, ?, ?, 0, ?, ?, ?, 'admin', 'archived')""",
            (archive_key, g.openid, target_openid, now_str, now_str, now_str),
        )
    conn.commit()
    conn.close()

    print(f"超级管理员 {g.openid[:8]}... 移除了管理员 {target_openid[:8]}...")
    return jsonify({"success": True, "message": "已移除该管理员权限"})


def admin_storage():
    """管理员查看/设置服务器缓存文件统计与保留时间"""
    if _APP.compute_role(g.openid) != "admin":
        return jsonify({"success": False, "message": "需要管理员权限"}), 403

    # ---- DELETE: 删除全部缓存文件 ----
    if request.method == "DELETE":
        # D5 第 8 条：删之前先看有没有"还在等文件"的子任务（预约单/排队单）。
        # 默认**拒绝**（409）并把风险如实报出来；确实要清就显式带 ?force=1（第二道确认）。
        _force = (request.args.get("force", "") or "").strip().lower() in ("1", "true", "yes")
        _live_rows, _live_samples = _APP._storage_live_subtasks()
        _live_total = sum(r["n"] for r in _live_rows)
        if _live_total and not _force:
            _detail = "、".join(f"{r['status']} {r['n']} 个" for r in _live_rows)
            _sample_txt = f"（例如订单 {'、'.join(_live_samples)}）" if _live_samples else ""
            return jsonify({
                "success": False,
                "code": "storage_in_use",
                "message": (f"有 {_live_total} 个子任务尚未完成（{_detail}）{_sample_txt}，"
                            "它们的文件还在服务器上：现在清空会让这些订单（如预约单）到点打不出来。"
                            "请先等它们打完/取消，或显式带 ?force=1 强制清空。"),
                "live_tasks": _live_total,
                "live_by_status": {r["status"]: r["n"] for r in _live_rows},
                "samples": _live_samples,
            }), 409

        deleted_count = 0
        deleted_size = 0

        md5_index = _APP.load_md5_index()

        for root, dirs, files in os.walk(_APP.UPLOAD_DIR):
            # 跳过 avatars 子树（用户头像）
            if os.path.basename(root) == "avatars":
                dirs[:] = []  # 阻止继续递归子目录
                continue
            for fname in files:
                # 跳过配置文件
                if fname in ("md5_index.json", "retention_config.json", "security_config.json"):
                    continue
                fpath = os.path.join(root, fname)
                try:
                    size = os.path.getsize(fpath)
                    os.remove(fpath)
                    deleted_count += 1
                    deleted_size += size
                except OSError as e:
                    print(f"  [DELETE-ALL] 删除失败 {_APP._rel_display(fpath)}: {type(e).__name__}")

        # 清空 local_thumbs 下删空后的订单子目录（文件已由上面的 os.walk 一并清除）
        if os.path.isdir(_APP.LOCAL_THUMB_DIR):
            for _sub in os.listdir(_APP.LOCAL_THUMB_DIR):
                _sp = os.path.join(_APP.LOCAL_THUMB_DIR, _sub)
                if os.path.isdir(_sp):
                    try:
                        os.rmdir(_sp)
                    except OSError:
                        pass

        # 清空 MD5 索引
        _APP.save_md5_index({})

        # 清空 files 表中的路径引用
        conn = _APP.get_db()
        conn.execute("UPDATE files SET path = '', size = 0")
        conn.commit()
        conn.close()

        # 同步通知所有在线本地打印工具清空 PDF 缓存
        _APP._notify_clients("clear_local_cache", {
            "message": f"管理员清空了服务器缓存 ({deleted_count} 个文件)",
        })

        print(f"  [DELETE-ALL] 已删除 {deleted_count} 个文件, 释放 {_APP._format_size(deleted_size)}")
        if _live_total and _force:
            print(f"  [DELETE-ALL] ⚠ 强制清空：波及 {_live_total} 个未完成子任务"
                  f"（{ {r['status']: r['n'] for r in _live_rows} }）")
        return jsonify({
            "success": True,
            "message": f"已删除 {deleted_count} 个文件"
                       + (f"（强制清空，波及 {_live_total} 个未完成子任务）" if _live_total else ""),
            "deleted_count": deleted_count,
            "deleted_size_display": _APP._format_size(deleted_size),
            "live_tasks_deleted": _live_total,
        })

    # ---- POST: 设置保留时间 ----
    if request.method == "POST":
        data = request.get_json()
        if not data:
            return jsonify({"success": False, "message": "请提供 JSON 数据"}), 400

        days = data.get("retention_days", None)
        hours = data.get("retention_hours", None)

        if days is None or hours is None:
            return jsonify({"success": False, "message": "请提供 retention_days 和 retention_hours"}), 400

        try:
            days = int(days)
            hours = int(hours)
        except (ValueError, TypeError):
            return jsonify({"success": False, "message": "天数/小时数必须为整数"}), 400

        if days < 0 or days > 365:
            return jsonify({"success": False, "message": "天数范围: 0-365"}), 400
        if hours < 0 or hours > 23:
            return jsonify({"success": False, "message": "小时数范围: 0-23"}), 400

        cfg = {"days": days, "hours": hours}
        _APP.save_retention_config(cfg)

        # 保存后立即执行一次清理
        _APP.cleanup_expired_files()

        # 同步通知所有在线本地打印工具更新缓存保留时间
        _APP._notify_clients("storage_config_updated", {
            "retention_days": days,
            "retention_hours": hours,
        })

        return jsonify({"success": True, "message": "保留时间已更新"})

    # ---- GET: 查看存储统计 + 保留时间 ----
    total_files = 0
    total_size = 0

    for root, dirs, files in os.walk(_APP.UPLOAD_DIR):
        # 跳过 avatars 子树（用户头像不参与缓存统计）
        if os.path.basename(root) == "avatars":
            dirs[:] = []  # 阻止继续递归
            continue
        for fname in files:
            # 跳过配置文件
            if fname in ("md5_index.json", "retention_config.json", "order_counter.json", "security_config.json"):
                continue
            fpath = os.path.join(root, fname)
            try:
                stat = os.stat(fpath)
                total_files += 1
                total_size += stat.st_size
            except OSError:
                pass

    cfg = _APP.load_retention_config()

    return jsonify({
        "success": True,
        "total_files": total_files,
        "total_size": total_size,
        "total_size_display": _APP._format_size(total_size),
        "retention_days": cfg["days"],
        "retention_hours": cfg["hours"],
    })


def admin_security():
    """超管/管理员查看、调整防滥用（DDoS 防护）阈值。
    与 /api/admin/storage 同款模式：GET 返回当前阈值，POST 校验并保存到 security_config.json，
    保存后内存副本即时生效（限速/配额/磁盘守卫/排队超时均读取 _SECURITY）。"""
    if _APP.compute_role(g.openid) != "admin":
        return jsonify({"success": False, "message": "需要管理员权限"}), 403

    if request.method == "POST":
        data = request.get_json() or {}
        cfg = dict(_APP._SECURITY)
        for key, (lo, hi) in _APP.SECURITY_RANGES.items():
            if key not in data or data[key] is None:
                continue
            try:
                v = int(data[key])
            except (TypeError, ValueError):
                return jsonify({"success": False, "message": f"{key} 必须为整数"}), 400
            if not (lo <= v <= hi):
                return jsonify({"success": False, "message": f"{key} 范围: {lo}-{hi}"}), 400
            cfg[key] = v
        _APP.save_security_config(cfg)
        return jsonify({"success": True, "message": "防滥用阈值已更新"})

    # GET：返回当前阈值
    cfg = dict(_APP._SECURITY)
    return jsonify({"success": True, **cfg})


def admin_recent_orders():
    """全站订单：默认最近 N 条；带 `page`（或 `per_page`）时按页返回（仅 admin/super_admin；只读）。

    查询参数：
      · `limit=`  —— 临时覆盖"默认条数" N（夹在 1..100），不改变超管设置的默认值；
      · `page=`   —— 1 起；**带上它就切到翻页模式**，返回体里多 total/page/per_page/total_pages；
      · `per_page=` —— 每页条数，只接受 10/20/50/100，缺省 = 超管设置的默认条数（limit）。
    兼容性（2026-11 新增翻页）：**不带 page 时返回结构不变**（{success, limit, orders}），
    只额外多一个 total —— 老前端读 orders/limit 完全不受影响，不需要跟版。

    返回字段（与移动端约定，勿改名）：
      order_id / order_number / owner / owner_masked / created_at /
      file_count / page_count / total_price / status / source / is_admin_print
      + status_reason（订单级第一条非空 reject_reason）/ manual_status_by / manual_status_at
    · page_count = 有效页数合计（含份数）：与结算页订单明细同源，逐文件走
      `_file_range_stats(...)`（内部只认 `_count_pages_in_range`，v7.2 唯一口径）；
    · sheet_count = 纸张张数合计（双面折算）—— 附赠字段，方便前端显示"8 页 / 4 张"；
    · total_price 直接读库值，**不重算**（重算会把人工改价/免单的历史单算歪）；
    · status 用 aggregate_order_status 聚合子任务状态，取不到才退回 orders.status。
    """
    role = _APP.compute_role(getattr(g, "openid", "") or "")
    if role != "admin":
        return jsonify({"success": False, "message": "需要管理员权限"}), 403
    if not _APP._rate_limit_ok(f"recent_orders:{g.openid}", 60, 60):
        return jsonify({"success": False, "message": "请求过于频繁，请稍后再试"}), 429

    lo, hi = _APP.RECENT_ORDERS_LIMIT_RANGE
    try:
        limit = int(_APP._RECENT_ORDERS_LIMIT)
    except (TypeError, ValueError):
        limit = _APP.DEFAULT_RECENT_ORDERS_LIMIT
    limit = max(lo, min(hi, limit))
    raw = (request.args.get("limit") or "").strip()
    if raw:
        try:
            limit = max(lo, min(hi, int(raw)))
        except ValueError:
            return jsonify({"success": False,
                            "message": f"limit 必须为整数（{lo}-{hi}）"}), 400

    # ── 翻页参数（2026-11）──
    # 只要出现 page/per_page 就进翻页模式；两个都不带 = 老行为（最近 limit 条）。
    paging = ("page" in request.args) or ("per_page" in request.args)
    page = 1
    per_page = limit
    if paging:
        raw_page = (request.args.get("page") or "1").strip()
        try:
            page = int(raw_page)
        except ValueError:
            return jsonify({"success": False, "message": "page 必须为整数（从 1 起）"}), 400
        if page < 1:
            return jsonify({"success": False, "message": "page 必须 ≥ 1"}), 400
        raw_pp = (request.args.get("per_page") or "").strip()
        if raw_pp:
            try:
                per_page = int(raw_pp)
            except ValueError:
                return jsonify({"success": False,
                                "message": "per_page 只能取 10/20/50/100"}), 400
            if per_page not in _APP.RECENT_ORDERS_PER_PAGE_CHOICES:
                return jsonify({"success": False,
                                "message": "per_page 只能取 10/20/50/100"}), 400
        # 越界页不报错：返回空列表 + 真实 total_pages，前端自己收敛页码
        offset = (page - 1) * per_page

    # ── 可选筛选与搜索（2026-12 全站订单台账；不传时与旧行为完全一致）──
    q_kw = (request.args.get("q") or "").strip()[:64]
    status_filter = (request.args.get("status") or "").strip().lower()
    source_filter = (request.args.get("source") or "").strip().lower()
    date_filter = (request.args.get("date") or "").strip().lower()

    where_parts = []
    where_params = []

    if source_filter == "local":
        where_parts.append("(source = 'local' OR openid = 'local')")
    elif source_filter == "cloud":
        where_parts.append("(COALESCE(source, '') != 'local' AND COALESCE(openid, '') != 'local')")
    elif source_filter in ("wechat", "app"):
        where_parts.append("source = ?")
        where_params.append(source_filter)

    if date_filter in ("today", "7d", "30d", "month"):
        now_dt = datetime.now()
        if date_filter == "today":
            where_parts.append("substr(created_at, 1, 10) = ?")
            where_params.append(now_dt.strftime("%Y-%m-%d"))
        elif date_filter == "7d":
            where_parts.append("substr(created_at, 1, 10) >= ?")
            where_params.append((now_dt - timedelta(days=6)).strftime("%Y-%m-%d"))
        elif date_filter == "30d":
            where_parts.append("substr(created_at, 1, 10) >= ?")
            where_params.append((now_dt - timedelta(days=29)).strftime("%Y-%m-%d"))
        elif date_filter == "month":
            where_parts.append("substr(created_at, 1, 7) = ?")
            where_params.append(now_dt.strftime("%Y-%m"))

    _ABNORMAL_STS = ("failed", "timeout", "canceled", "rejected", "abandoned", "offline_unknown")
    _TERMINAL_STS = ("sent", "failed", "timeout", "canceled", "rejected", "abandoned")
    if status_filter == "active":
        ph_t = ",".join("?" * len(_TERMINAL_STS))
        where_parts.append(f"COALESCE(status, '') NOT IN ({ph_t})")
        where_params.extend(_TERMINAL_STS)
    elif status_filter == "abnormal":
        ph_a = ",".join("?" * len(_ABNORMAL_STS))
        where_parts.append(f"COALESCE(status, '') IN ({ph_a})")
        where_params.extend(_ABNORMAL_STS)
    elif status_filter in ("sent", "completed"):
        where_parts.append("status = 'sent'")
    elif status_filter and status_filter != "all":
        where_parts.append("status = ?")
        where_params.append(status_filter)

    if q_kw:
        like_pat = f"%{q_kw.lower()}%"
        matched_openids = []
        uconn_q = _APP.get_user_db()
        try:
            for ur in uconn_q.execute(
                "SELECT openid FROM users WHERE LOWER(COALESCE(nickname, '')) LIKE ? LIMIT 50",
                (like_pat,),
            ).fetchall():
                if ur["openid"]:
                    matched_openids.append(ur["openid"])
        finally:
            uconn_q.close()
        kw_clauses = [
            "LOWER(COALESCE(order_number, '')) LIKE ?",
            "LOWER(COALESCE(remark, '')) LIKE ?",
            "LOWER(COALESCE(owner_name, '')) LIKE ?",
            "EXISTS (SELECT 1 FROM order_files of_q WHERE of_q.order_id = orders.id AND LOWER(COALESCE(of_q.file_name, '')) LIKE ?)",
        ]
        where_params.extend([like_pat, like_pat, like_pat, like_pat])
        if matched_openids:
            ph_o = ",".join("?" * len(matched_openids))
            kw_clauses.append(f"openid IN ({ph_o})")
            where_params.extend(matched_openids)
        where_parts.append("(" + " OR ".join(kw_clauses) + ")")

    where_sql = (" WHERE " + " AND ".join(where_parts)) if where_parts else ""
    _SEL_COLS = (
        "SELECT id, order_number, openid, owner_name, source, created_at, "
        "copies, page_count, duplex, total_price, status, is_admin_print, "
        "manual_status_by, manual_status_at, received_client, remark, print_started_at, "
        "delivery_enabled, delivery_location, urgency, urgency_price, "
        "cover_page, cover_page_price, pickup_address "
        "FROM orders"
    )

    conn = _APP.get_db()
    summary = None
    all_total = 0
    try:
        all_total = conn.execute("SELECT COUNT(*) FROM orders").fetchone()[0]
        total = conn.execute(f"SELECT COUNT(*) FROM orders{where_sql}", where_params).fetchone()[0] if where_parts else all_total
        if paging:
            srow = conn.execute(
                f"SELECT COALESCE(SUM(CASE WHEN COALESCE(is_admin_print,0)=0 AND COALESCE(status,'')='sent' THEN total_price ELSE 0 END), 0) AS rev_sum, "
                f"SUM(CASE WHEN COALESCE(status,'') IN ('failed','timeout','canceled','rejected','abandoned','offline_unknown') THEN 1 ELSE 0 END) AS abn_cnt, "
                f"SUM(CASE WHEN COALESCE(status,'') NOT IN ('sent','failed','timeout','canceled','rejected','abandoned') THEN 1 ELSE 0 END) AS act_cnt "
                f"FROM orders{where_sql}",
                where_params,
            ).fetchone()
            summary = {
                "total_orders": total,
                "revenue_sum": round(float(srow["rev_sum"] or 0.0), 2),
                "abnormal_count": int(srow["abn_cnt"] or 0),
                "active_count": int(srow["act_cnt"] or 0),
            }
            rows = conn.execute(
                f"{_SEL_COLS}{where_sql} ORDER BY created_at DESC, id DESC LIMIT ? OFFSET ?",
                where_params + [per_page, offset],
            ).fetchall()
        else:
            rows = conn.execute(
                f"{_SEL_COLS}{where_sql} ORDER BY created_at DESC, id DESC LIMIT ?",
                where_params + [limit],
            ).fetchall()
        files_by_order = {r["id"]: [] for r in rows}
        if files_by_order:
            ids = list(files_by_order.keys())
            ph = ",".join("?" * len(ids))
            for f in conn.execute(
                f"SELECT id, order_id, page_count, copies, duplex, page_range, simplex_pages, "
                f"reject_reason, file_name, file_id, status, total_price, is_free, "
                f"page_count_verified, md_engine, color_mode, is_collated, pages_per_sheet "
                f"FROM order_files WHERE order_id IN ({ph}) ORDER BY order_id, id",
                ids
            ).fetchall():
                files_by_order.setdefault(f["order_id"], []).append(dict(f))
        profiles = {}
        openids = sorted({str(r["openid"] or "") for r in rows
                          if r["openid"] and str(r["openid"]) != "local"})
        if openids:
            # 昵称在独立的 users.db（orders.db 里没有 users 表）——与 revenue 明细同源
            user_conn = _APP.get_user_db()
            try:
                ph = ",".join("?" * len(openids))
                for u in user_conn.execute(
                    f"SELECT openid, nickname FROM users WHERE openid IN ({ph})", openids
                ).fetchall():
                    profiles[u["openid"]] = {"nickname": u["nickname"] or ""}
            finally:
                user_conn.close()
        orders = [_APP._order_view_dict(conn, r, files_by_order.get(r["id"]) or [],
                  profiles)
                  for r in rows]
    finally:
        conn.close()
    if paging:
        total_pages = (total + per_page - 1) // per_page if per_page > 0 else 0
        print(f"[recent_orders] {getattr(g, 'openid', '')} 读取第 {page}/{total_pages} 页"
              f"（per_page={per_page}，返回 {len(orders)} 条 / 命中 {total} / 全站 {all_total} 条）")
        return jsonify({"success": True, "orders": orders, "total": total, "all_total": all_total,
                        "page": page, "per_page": per_page, "total_pages": total_pages,
                        "has_more": page < total_pages, "summary": summary,
                        "limit": per_page})
    print(f"[recent_orders] {getattr(g, 'openid', '')} 读取最近 {limit} 条订单"
          f"（返回 {len(orders)} 条）")
    return jsonify({"success": True, "limit": limit, "total": total, "orders": orders})


def admin_mobile_order_status():
    """移动端管理员人工订正终态订单状态（JWT @login_required + role=='admin'）。

    与桌面结算页 `/api/admin/order_status` 共用同一份 `_apply_manual_order_status` 核心
    （硬规矩 6：只允许终态、子任务同事务写、非可打印终态通知设备端清队列）。
    操作人 `by` 优先读请求体，缺省自动从 users.db 补当前管理员昵称，确保审计留痕完整。
    """
    role = _APP.compute_role(getattr(g, "openid", "") or "")
    if role != "admin":
        return jsonify({"success": False, "message": "需要管理员权限"}), 403
    if not _APP._rate_limit_ok(f"mobile_order_status:{g.openid}", 30, 60):
        return jsonify({"success": False, "message": "操作过于频繁，请稍后再试"}), 429
    try:
        data = request.get_json(silent=True)
    except Exception:
        data = None
    if not isinstance(data, dict):
        data = {}
    by = str(data.get("by") or "").strip()[:32]
    if not by and getattr(g, "openid", ""):
        uconn = _APP.get_user_db()
        try:
            ur = uconn.execute("SELECT nickname FROM users WHERE openid = ?", (g.openid,)).fetchone()
            if ur and ur["nickname"]:
                by = str(ur["nickname"]).strip()[:32]
        finally:
            uconn.close()
    if not by:
        by = "管理员"
    payload, code = _APP._apply_manual_order_status(data.get("order_id"), data.get("status"), by)
    return jsonify(payload), code


def admin_recent_orders_limit():
    """「最近 N 条订单」的 N：GET 所有管理员可读，POST **仅超管**可写。

    GET  → {"success": true, "limit": 10, "range": [1, 100]}
    POST {"limit": 15} → 校验 1..100 → 原子落盘 uploads/recent_orders_config.json → 即时生效。
    ⚠ compute_role 只返回 admin/user/guest（**超管被折叠成 admin**），所以"仅超管"必须用
      SUPER_ADMIN_OPENID 判据；写成 role != "admin" 就等于"任何管理员都能改"（/api/admin/security
      那种写法在放开给普通管理员用，不能照抄）。
    """
    role = _APP.compute_role(getattr(g, "openid", "") or "")
    if role != "admin":
        return jsonify({"success": False, "message": "需要管理员权限"}), 403
    lo, hi = _APP.RECENT_ORDERS_LIMIT_RANGE
    is_super = bool(_APP.SUPER_ADMIN_OPENID) and g.openid == _APP.SUPER_ADMIN_OPENID

    if request.method == "POST":
        if not is_super:
            print(f"[recent_orders] {g.openid} 无权修改条数上限（仅超管）")
            return jsonify({"success": False,
                            "message": "仅超级管理员可以修改这个设置"}), 403
        if not _APP._rate_limit_ok(f"recent_orders_limit:{g.openid}", 20, 60):
            return jsonify({"success": False, "message": "请求过于频繁，请稍后再试"}), 429
        data = request.get_json(silent=True) or {}
        raw = data.get("limit")
        if raw is None or isinstance(raw, bool):
            return jsonify({"success": False, "message": "limit 必须为整数"}), 400
        try:
            limit = int(raw)
        except (TypeError, ValueError):
            return jsonify({"success": False, "message": "limit 必须为整数"}), 400
        if not (lo <= limit <= hi):
            return jsonify({"success": False,
                            "message": f"limit 范围: {lo}-{hi}"}), 400
        try:
            _APP.save_recent_orders_config(limit)
        except OSError as e:
            print(f"[recent_orders] 保存条数失败: {e}")
            return jsonify({"success": False, "message": f"保存失败：{e}"}), 500
        print(f"[recent_orders] 超管 {g.openid} 把「最近订单」条数改为 {limit}")
        return jsonify({"success": True, "limit": limit, "range": [lo, hi],
                        "message": f"已更新为最近 {limit} 条"})

    return jsonify({"success": True, "limit": _APP._RECENT_ORDERS_LIMIT, "range": [lo, hi]})


def _target_openid_arg() -> str:
    """S2-09（DS-22）：管理员"查看指定用户"的目标 openid。

    优先读请求头 `X-Target-Openid`，回退 query 参数 `?openid=`（老客户端兼容）。
    换成头的原因：openid 是跨设备稳定的用户标识，放进 URL 会落进 nginx/gunicorn
    访问日志、浏览器历史与 Referer。**它本身不是凭据** —— 两个调用点（/api/orders、
    /api/admin/user_detail）在取到目标后仍各自做角色/授权校验，伪造头得不到额外数据。
    """
    val = (request.headers.get("X-Target-Openid", "") or "").strip()
    if not val:
        val = (request.args.get("openid", "") or "").strip()
    return val


def _storage_live_subtasks():
    """返回「还在等文件」的子任务（status, 个数）与几个订单号样本。

    D5 第 8 条：/api/admin/storage 的 DELETE 会把 UPLOAD_DIR 里的文件删光并清空
    `files.path`，却不检查有没有**在飞/预约**的子任务 —— 预约单的文件到点前一直躺在服务器上，
    清空后到点必然「文件不存在」，订单永久打不出来（旧实现连二次确认都没有）。
    判据取**白名单式排除**（只把明确已终结的状态排除），未知状态一律算"还在等"，宁可拦住也不误删。
    """
    conn = _APP.get_db()
    try:
        rows = conn.execute(
            """SELECT status, COUNT(*) AS n FROM order_files
               WHERE status NOT IN ('sent', 'failed', 'timeout', 'canceled', 'rejected', 'abandoned')
               GROUP BY status ORDER BY n DESC"""
        ).fetchall()
        samples = [r[0] for r in conn.execute(
            """SELECT DISTINCT o.order_number FROM order_files of
               JOIN orders o ON of.order_id = o.id
               WHERE of.status NOT IN ('sent', 'failed', 'timeout', 'canceled', 'rejected', 'abandoned')
                 AND o.order_number != ''
               ORDER BY of.id DESC LIMIT 5"""
        ).fetchall()]
        return [dict(r) for r in rows], samples
    finally:
        conn.close()


def _format_size(size_bytes):
    """将字节数格式化为人类可读的字符串"""
    if size_bytes < 1024:
        return f"{size_bytes} B"
    elif size_bytes < 1024 * 1024:
        return f"{size_bytes / 1024:.1f} KB"
    elif size_bytes < 1024 * 1024 * 1024:
        return f"{size_bytes / (1024 * 1024):.1f} MB"
    else:
        return f"{size_bytes / (1024 * 1024 * 1024):.2f} GB"


def _recent_orders_owner(row, profiles):
    """订单「谁下的」显示名（脱敏由调用方用 _mask_person_name 做，这里给真名）。

    · source='local'（本机打印工具直打）没有用户账号，owner 就是 orders.owner_name
      （打印时盖章的成员名）；连这个都没有 → "本机打印"。
    · 云端单（wechat/app）优先 users.nickname；没填昵称才退回 orders.owner_name
      （那通常是执行打印的管理员），最后退回 openid 末四位。
    """
    source = str(row["source"] or "")
    openid = str(row["openid"] or "")
    owner_name = str(row["owner_name"] or "").strip()
    if source == "local" or openid in ("", "local"):
        return owner_name or "本机打印"
    nick = str((profiles.get(openid) or {}).get("nickname") or "").strip()
    if nick:
        return nick
    if owner_name:
        return owner_name
    return ("用户" + openid[-4:]) if len(openid) >= 4 else "微信用户"


_EXPORT_NAMES = (
    "_format_size",
    "_recent_orders_owner",
    "_storage_live_subtasks",
    "_target_openid_arg",
    "admin_admins_list",
    "admin_device_pin_order",
    "admin_file_audit",
    "admin_file_preview",
    "admin_local_order_thumb",
    "admin_mobile_order_status",
    "admin_recent_orders",
    "admin_recent_orders_limit",
    "admin_remove_admin",
    "admin_remove_user",
    "admin_security",
    "admin_storage",
    "admin_temp_users",
    "admin_user_detail",
    "admin_users_list",
    "authorized_users",
    "dl_admin_codes",
    "dl_admin_create",
    "dl_admin_delete",
    "dl_admin_extend",
    "dl_admin_grants",
    "dl_admin_revoke",
    "dl_admin_rotate",
    "dl_admin_switch",
    "license_active",
    "license_create",
    "license_finish",
    "license_redeem",
    "license_revoke",
    "publisher_cancel",
    "publisher_create_order",
    "publisher_list_orders",
    "publisher_time",
    "publisher_upload",
)


_ROUTES = (
    ('/api/admin/file_preview/<file_id>', 'admin_file_preview', ('GET',), ("_APP.require_printer_scope('admin')",)),
    ('/api/admin/local_order_thumb', 'admin_local_order_thumb', ('GET',), ("_APP.require_printer_scope('admin')",)),
    ('/api/admin/file_audit', 'admin_file_audit', ('GET',), ('_APP.login_required',)),
    ('/api/publisher/upload', 'publisher_upload', ('POST',), ()),
    ('/api/publisher/orders', 'publisher_create_order', ('POST',), ()),
    ('/api/publisher/time', 'publisher_time', ('GET',), ()),
    ('/api/publisher/orders', 'publisher_list_orders', ('GET',), ()),
    ('/api/admin/device_pin_order', 'admin_device_pin_order', ('POST',), ('_APP.login_required',)),
    ('/api/publisher/cancel', 'publisher_cancel', ('POST',), ()),
    ('/api/authorized_users', 'authorized_users', ('GET',), ('_APP.login_required',)),
    ('/api/admin/temp_users', 'admin_temp_users', ('GET',), ('_APP.login_required',)),
    ('/api/admin/remove_user', 'admin_remove_user', ('POST',), ('_APP.login_required',)),
    ('/api/admin/user_detail', 'admin_user_detail', ('GET',), ('_APP.login_required',)),
    ('/api/license/create', 'license_create', ('POST',), ('_APP.login_required',)),
    ('/api/license/redeem', 'license_redeem', ('POST',), ('_APP.login_required',)),
    ('/api/license/active', 'license_active', ('GET',), ('_APP.login_required',)),
    ('/api/license/revoke', 'license_revoke', ('POST',), ('_APP.login_required',)),
    ('/api/license/finish', 'license_finish', ('POST',), ('_APP.login_required',)),
    ('/api/admin/dl/codes', 'dl_admin_codes', ('GET',), ('_APP.login_required',)),
    ('/api/admin/dl/codes', 'dl_admin_create', ('POST',), ('_APP.login_required',)),
    ('/api/admin/dl/codes/<int:cid>/rotate', 'dl_admin_rotate', ('POST',), ('_APP.login_required',)),
    ('/api/admin/dl/codes/<int:cid>/extend', 'dl_admin_extend', ('POST',), ('_APP.login_required',)),
    ('/api/admin/dl/codes/<int:cid>/revoke', 'dl_admin_revoke', ('POST',), ('_APP.login_required',)),
    ('/api/admin/dl/codes/<int:cid>', 'dl_admin_delete', ('DELETE',), ('_APP.login_required',)),
    ('/api/admin/dl/switch', 'dl_admin_switch', ('POST',), ('_APP.login_required',)),
    ('/api/admin/dl/grants', 'dl_admin_grants', ('GET',), ('_APP.login_required',)),
    ('/api/admin/users', 'admin_users_list', ('GET',), ('_APP.login_required',)),
    ('/api/admin/admins', 'admin_admins_list', ('GET',), ('_APP.login_required',)),
    ('/api/admin/remove_admin', 'admin_remove_admin', ('POST',), ('_APP.login_required',)),
    ('/api/admin/storage', 'admin_storage', ('GET', 'POST', 'DELETE'), ('_APP.login_required',)),
    ('/api/admin/security', 'admin_security', ('GET', 'POST'), ('_APP.login_required',)),
    ('/api/admin/mobile_order_status', 'admin_mobile_order_status', ('POST',), ('_APP.login_required',)),
    ('/api/admin/recent_orders', 'admin_recent_orders', ('GET',), ('_APP.login_required',)),
    ('/api/admin/recent_orders_limit', 'admin_recent_orders_limit', ('GET', 'POST'), ('_APP.login_required',)),
)


def register_admin_blueprint(app_obj, app_module):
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
