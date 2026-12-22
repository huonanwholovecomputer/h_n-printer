# -*- coding: utf-8 -*-
"""文件蓝图：上传/下载/我的文件/详情/预览/页数分析/保留期/下载码/本地缩略图（B5 自 app.py 迁出，纯搬运）。

2026-12-22 单文件巨石拆分：自 app.py 纯搬运。对外 URL / 响应 / 事务边界不变。
依赖解析：本模块内的函数/类互相直接用名字；对 app.py 仍保留的全局（配置、锁、其他模块函数）
一律通过 ``_APP.<name>`` 在调用时动态读取，保证测试 monkeypatch 与运行时重赋值语义等价。
"""
from __future__ import annotations

import os
import base64
import hashlib
import secrets
import re
from datetime import timedelta, datetime

from flask import g, request, jsonify, send_file, redirect, Response

from itsdangerous import BadSignature, SignatureExpired

# COS 只读预签名（下载码体系）。这个模块是纯标准库实现，缺文件时整体降级为
# 「通道未配置」，不会把服务拖挂。
try:
    import update_cos
except Exception as _e:  # noqa: BLE001
    update_cos = None
    print(f"[WARN] update_cos 模块加载失败，COS 下载通道不可用: {type(_e).__name__}: {_e}")


import sys as _sys
_APP = _sys.modules.get("app")
if _APP is None or not hasattr(_APP, "app"):
    _APP = _sys.modules.get("__main__")
if _APP is None or not hasattr(_APP, "app"):
    raise RuntimeError("blueprints.files_bp 必须由 app.py 导入（依赖 app 模块动态解析）")

def download_file(file_id):
    """打印机客户端下载文件（用签名 token 验证）"""
    token = request.args.get("t", "")
    try:
        payload = _APP.download_serializer.loads(token, max_age=3600)
    except (BadSignature, SignatureExpired):
        # S3-04：过期/伪造链接也是一次"试图读文件" ⇒ 记 denied（此时拿不到任何绑定信息）
        _APP._audit_file_access("download", "denied", file_id=file_id, actor="signed_url")
        return jsonify({"success": False, "message": "下载链接无效或已过期"}), 403

    # S1-06：三种 payload 形态
    #   ① dict（新）：{"f": file_id, "o": openid, "t": task_id?} → 校验绑定
    #   ② str（S0-07 之后、S1-06 之前的短窗口）：只有 file_id，按旧口径放行
    if isinstance(payload, dict):
        fid = str(payload.get("f") or "")
        bound_openid = str(payload.get("o") or "")
        bound_task = payload.get("t")
    elif isinstance(payload, str):
        fid, bound_openid, bound_task = payload, "", None
    else:
        _APP._audit_file_access("download", "denied", file_id=file_id, actor="signed_url")
        return jsonify({"success": False, "message": "下载链接无效或已过期"}), 403
    if fid != file_id:
        _APP._audit_file_access("download", "denied", file_id=file_id, openid=bound_openid,
                           actor="signed_url")
        return jsonify({"success": False, "message": "下载链接无效或已过期"}), 403
    if bound_task is not None:
        try:
            bound_task = int(bound_task)
        except (TypeError, ValueError):
            _APP._audit_file_access("download", "denied", file_id=file_id, openid=bound_openid,
                               actor="signed_url")
            return jsonify({"success": False, "message": "下载链接无效或已过期"}), 403
        conn = _APP.get_db()
        try:
            trow = conn.execute(
                "SELECT order_id FROM order_files WHERE id = ? AND file_id = ?",
                (bound_task, file_id)).fetchone()
            if not trow:
                _APP._audit_file_access("download", "denied", file_id=file_id, openid=bound_openid,
                                   task_id=bound_task, actor="signed_url")
                return jsonify({"success": False, "message": "下载链接无效或已过期"}), 403
            if bound_openid:
                orow = conn.execute(
                    "SELECT openid FROM orders WHERE id = ?", (trow["order_id"],)).fetchone()
                if not orow or (orow["openid"] or "") != bound_openid:
                    _APP._audit_file_access("download", "denied", file_id=file_id, openid=bound_openid,
                                       task_id=bound_task, actor="signed_url")
                    return jsonify({"success": False, "message": "下载链接无效或已过期"}), 403
        finally:
            conn.close()

    conn = _APP.get_db()
    row = conn.execute("SELECT path, original_name FROM files WHERE id = ?", (file_id,)).fetchone()
    conn.close()

    if not row or not os.path.exists(row["path"]):
        # S3-04：行没了/盘上没了都记 not_found（ext 从原文件名取，审计里仍不落原名）
        _APP._audit_file_access("download", "not_found", file_id=file_id, openid=bound_openid,
                           task_id=bound_task, actor="signed_url",
                           ext=_APP._audit_ext(row["original_name"]) if row else "")
        return jsonify({"success": False, "message": "文件不存在"}), 404

    # S3-04：成功必须在**返回响应之前**记（resp 一旦返回，send_file 的流可能立刻被消费）
    _APP._audit_file_access("download", "ok", file_id=file_id, openid=bound_openid,
                       task_id=bound_task, actor="signed_url",
                       ext=_APP._audit_ext(row["original_name"] or row["path"]))
    resp = send_file(row["path"], as_attachment=False)
    resp.headers["Content-Disposition"] = _APP._content_disposition(
        row["original_name"] or os.path.basename(row["path"]))
    return resp


def get_file_page(file_id):
    """查询文件的页数信息（供前端轮询本地工具分析结果）。
    返回 page_count 和 page_count_verified 标志。

    S1-08：每用户限速。客户端每 5s 轮询一个文件（12 次/分），6 个待验证文件 ≈72 次/分，
    故阈值取 300/分（正常用量的 4 倍），只拦"一个 token 刷爆轮询"的情形。

    惰性触发：打印机在线但文件页数仍未知（上传时离线、补推遗漏）→ 主动补推分析请求
    （去重由 request_page_analysis 内部统一 30s 防抖，与 on_connect 补推共享）。"""
    # S1-08：先校验参数（file_id 规范长度）再进限速 key
    if not isinstance(file_id, str) or not (0 < len(file_id) <= 64):
        return jsonify({"success": False, "message": "文件不存在"}), 404
    if not _APP._rate_limit_ok(f"file_page:{g.openid}", 300, 60):
        return jsonify({"success": False, "message": "请求过于频繁，请稍后再试"}), 429
    conn = _APP.get_db()
    row = conn.execute(
        "SELECT page_count, page_count_verified, original_name, path FROM files WHERE id = ?", (file_id,)
    ).fetchone()
    conn.close()
    if not row:
        return jsonify({"success": False, "message": "文件不存在"}), 404
    printer_online = _APP.is_printer_available()  # 2026-11：接单设备在线才算打印机可用
    convert_online = _APP._has_online_convert_worker()
    fname = row["original_name"] or ""
    ext = os.path.splitext(fname)[1].lower()
    is_admin_file = _APP._file_uploader_is_admin(file_id)
    _office_exts = (".doc", ".docx", ".wps", ".rtf", ".xls", ".xlsx", ".et", ".ppt", ".pptx")
    is_md = _APP._is_md_ext(ext)
    md_engine = _APP.normalize_md_engine(request.args.get("md_engine"))
    md_meta_eng = md_engine if md_engine in _APP.MD_PREVIEW_ENGINES else ""
    _src = _APP._resolve_files_path(row["path"]) if row["path"] else ""
    try:
        mtime_token = str(int(os.path.getmtime(_src))) if _src and os.path.isfile(_src) else "0"
    except OSError:
        mtime_token = "0"
    md_page_count = 0
    if is_md:
        md_meta = _APP._md_engine_meta(file_id, mtime_token, md_meta_eng)
        try:
            md_page_count = int(md_meta.get("page_count") or 0)
        except (TypeError, ValueError):
            md_page_count = 0
        # Markdown：该引擎还没有分析结果 → 让本地打印工具转换（按引擎分槽防抖）
        if convert_online and not _APP._md_engine_analyzed(file_id, mtime_token, md_meta_eng):
            prefer_client = (request.args.get("target_client_id", "") or "").strip()[:64]
            _APP.request_page_analysis(file_id, fname, prefer_client=prefer_client,
                                  md_engine=md_engine)
    # 2026-10-17：判据与 on_connect 的补推同源（_pending_page_analysis_rows）——
    # doc/docx 只要 page_count_verified=0 就补推，哪怕 files.page_count 被历史兜底值写成 1
    # （否则「页数未知时提交」的 Word 会被永久冻结在 1 页）。
    if is_md:
        pass  # Markdown 的触发/判据在上面单独处理（服务端不渲染 md）
    elif (not row["page_count_verified"]
            and ((row["page_count"] or 0) <= 0 or ext in _office_exts)):
        if is_admin_file:
            if convert_online:
                # 前端把当前选中的接单设备带上来 → 优先由它分析（用户选了哪台就哪台下载/转换）；
                # 目标设备离线时 _resolve_analysis_client 会退回订单目标/任一在线接单设备
                prefer_client = (request.args.get("target_client_id", "") or "").strip()[:64]
                # 统一防抖在 request_page_analysis 内部：30s 内已被补推/轮询推过则跳过
                _APP.request_page_analysis(file_id, fname, prefer_client=prefer_client)
        elif ext in _office_exts:
            # 2026-12 用户决议：普通用户 Office 页数由服务端 LibreOffice 数
            # （后台线程 + 内部 60s 重试节流；成功后 page_count_verified=1，之后不再触发）
            _APP._spawn_server_page_count(file_id)
    # v4.4：PDF 等后端可直接数页的类型，若历史/异常导致页数缺失，轮询时服务端补数——
    # 不依赖本地打印工具（本地工具离线也不影响这类文件确认页数）
    # P1: sqlite3.Row 既没有 .get()（AttributeError），也不支持字段赋值（TypeError）——
    # v13 迁移前历史 files 行 page_count=0 时本接口连环 500。统一改用局部变量。
    page_count = row["page_count"] or 0
    verified = bool(row["page_count_verified"])
    if is_md:
        if md_meta_eng:
            # 显式引擎：该引擎的页数才算数（不同引擎分页不同，不能拿别的引擎页数充数）
            page_count = md_page_count
            verified = md_page_count > 0
        elif md_page_count > 0:
            # auto / 未指定：优先 meta（本机分析结果），否则沿用 files 旧值（兼容旧客户端）
            page_count = md_page_count
            verified = True
    if not is_md and page_count <= 0 and not verified:
        ext = os.path.splitext(row["original_name"] or "")[1].lower()
        if ext and ext not in (".doc", ".docx", ".wps", ".rtf", ".xls", ".xlsx", ".et",
                               ".ppt", ".pptx"):
            fpath = _APP._resolve_files_path(row["path"])
            if fpath and os.path.exists(fpath):
                new_count = _APP.get_file_page_count(fpath, ext.lstrip("."))
                if new_count > 0:
                    conn = _APP.get_db()
                    conn.execute(
                        "UPDATE files SET page_count = ?, page_count_verified = 1 WHERE id = ?",
                        (new_count, file_id),
                    )
                    conn.commit()
                    conn.close()
                    page_count = new_count
                    verified = True
    preview_ready = False
    preview_pages = 0
    if is_md:
        preview_ready = _APP._md_engine_preview_ready(file_id, mtime_token, md_meta_eng)
        preview_pages = _APP._md_engine_preview_pages(file_id, mtime_token, md_meta_eng)
    return jsonify({
        "success": True,
        "page_count": page_count,
        "verified": verified,
        "printer_online": printer_online,
        "convert_online": convert_online,
        # 2026-12：Markdown 按引擎的预览就绪状态（其它类型恒 False/0）
        "preview_ready": preview_ready,
        "preview_pages": preview_pages,
        "md_engine": md_engine if is_md else "",
    })


def cancel_page_analysis():
    """取消页数分析（小程序删除文件 / 关闭页面时调用）。

    对每个 file_id：清空 30s 防抖槽（避免取消后重新轮询被误拦），
    并向曾接收该分析请求的打印机客户端转发 cancel_page_analysis 事件，
    让本地工具中止正在进行的下载/转换。未记录目标时广播兜底。"""
    data = _APP._json_dict()
    file_ids = (data or {}).get("file_ids", [])
    if not isinstance(file_ids, list) or not file_ids:
        return jsonify({"success": False, "message": "缺少 file_ids"}), 400
    # S1-08：每用户限速（取消分析是"删除文件/关页面"时的动作，30/分 足够）
    if not _APP._rate_limit_ok(f"cancel_analysis:{g.openid}", 30, 60):
        return jsonify({"success": False, "message": "操作过于频繁，请稍后再试"}), 429
    # S0-04：上限 50 条、每条 ≤64 字符。原实现 1 MB JSON 塞 5 万个 id ⇒ 5 万次 emit
    # 全在锁内同步完成（CPU/带宽放大面）。
    if len(file_ids) > 50:
        return jsonify({"success": False, "message": "file_ids 数量过多（最多 50 个）"}), 400
    clean_ids = []
    for fid in file_ids:
        if isinstance(fid, str) and 0 < len(fid) <= 64:
            clean_ids.append(fid)
        else:
            return jsonify({"success": False, "message": "file_ids 元素不合法"}), 400

    # 锁内**只收集目标**：emit 是网络动作，放在锁里会让一个慢客户端阻塞所有页数分析。
    targets = []
    with _APP._last_page_analysis_push_lock:
        for fid in clean_ids:
            # 2026-12：Markdown 按引擎分槽（file_id|md:<engine>）——取消时一并清掉
            _keys = [k for k in list(_APP._last_page_analysis_push)
                     if k == fid or str(k).startswith(fid + "|md:")]
            for _k in _keys:
                _APP._last_page_analysis_push.pop(_k, None)
            _sid_keys = [k for k in list(_APP._analysis_push_sid)
                         if k == fid or str(k).startswith(fid + "|md:")]
            for _k in _sid_keys:
                _entry = _APP._analysis_push_sid.pop(_k, None)
                # 兼容两种形态：🔴-D3 起存的是 {"sid","client_id"}，旧形态是纯 sid 字符串
                sid = _entry.get("sid") if isinstance(_entry, dict) else _entry
                targets.append((fid, sid))
            if not _keys and not _sid_keys:
                targets.append((fid, None))
    for fid, sid in targets:
        try:
            if sid:
                _APP.socketio.emit("cancel_page_analysis", {"file_id": fid}, to=sid)
            else:
                # 广播兜底保留（覆盖面优先），但已被上面的 50 条上限限频
                _APP.socketio.emit("cancel_page_analysis", {"file_id": fid})
            print(f"  [PAGE] 已请求取消页数分析: {fid[:8]}... → sid={sid}")
        except Exception as e:
            print(f"  [WARN] 取消分析转发失败: {e}")
    return jsonify({"success": True})


def retention_config():
    """保留期口径（S1-03）：移动端提交页的选择器上限来自这里，不在客户端硬编码。"""
    data = dict(_APP.get_retention_limits())
    data["success"] = True
    return jsonify(data)


def delete_my_file(file_id):
    """删除我的文件（S1-03 / D-7）。

    规则：
      · **只有属主**能删（openid 必须一致）；
      · 被**活跃订单**引用时拒绝（409）—— 不能删掉正在排队/打印的文件，
        否则设备下载 404、顾客的单永久卡住；
      · 删除物理文件 + 清 files 行 + 从 MD5 索引移除（清引用，避免"删了还能被复用"）。
    """
    if not isinstance(file_id, str) or not (0 < len(file_id) <= 64):
        _APP._audit_file_access("delete", "not_found", file_id=file_id, openid=g.openid, actor="user")
        return jsonify({"success": False, "message": "文件不存在"}), 404
    conn = _APP.get_db()
    try:
        row = conn.execute(
            "SELECT id, path, original_name, openid FROM files WHERE id = ?", (file_id,)
        ).fetchone()
        if not row:
            _APP._audit_file_access("delete", "not_found", file_id=file_id, openid=g.openid,
                               actor="user")
            return jsonify({"success": False, "message": "文件不存在"}), 404
        if (row["openid"] or "") != g.openid:
            _APP._audit_file_access("delete", "denied", file_id=file_id, openid=g.openid, actor="user")
            return jsonify({"success": False, "message": "无权删除该文件"}), 403
        active_statuses = ('queued', 'printing', 'accepted', 'reserved',
                           'scheduled', 'waiting', 'downloading')
        placeholders = ",".join("?" for _ in active_statuses)
        busy = conn.execute(
            f"SELECT 1 FROM order_files WHERE file_id = ? AND status IN ({placeholders}) LIMIT 1",
            (file_id, *active_statuses)).fetchone()
        if busy:
            _APP._audit_file_access("delete", "conflict", file_id=file_id, openid=g.openid,
                               actor="user")
            return jsonify({"success": False,
                            "message": "该文件正在被订单使用（排队/打印中），暂不能删除"}), 409
        path = row["path"] or ""
        # S2-05（DS-14）：物理文件若还被**别的 files 行**引用（历史 MD5 去重的存量数据），
        # 只删自己这一行、不删盘 —— 否则另一方当场悬空（下载 404、订单永久卡住）。
        shared = _APP._path_shared_by_others(conn, path, file_id)
        # 先删盘（失败只记日志：记录仍按"已删除"处理，避免留下永远删不掉的幽灵行）
        if path and not shared and os.path.exists(path):
            try:
                os.remove(path)
            except OSError as e:
                print(f"  [DEL] 删除文件失败 {_APP._rel_display(path)}: {type(e).__name__}")
        conn.execute("DELETE FROM files WHERE id = ?", (file_id,))
        conn.commit()
        if shared:
            print(f"  [DEL] 物理文件仍被其它记录引用，保留: {_APP._rel_display(path)}")
    finally:
        conn.close()

    # 从 MD5 索引里摘掉（同一物理文件可能被多行引用：只摘"指向该路径"的条目；
    # 共享时保留 —— 另一方还要靠它命中页数缓存，等最后一个引用消失时会自己过期）
    try:
        if path and not shared:
            rel = os.path.relpath(path, _APP.UPLOAD_DIR)
            index = _APP.load_md5_index()
            dead = [k for k, v in index.items()
                    if (isinstance(v, str) and v == rel)
                    or (isinstance(v, dict) and v.get("path") == rel)]
            for k in dead:
                index.pop(k, None)
            if dead:
                _APP.save_md5_index(index)
    except Exception as e:  # noqa: BLE001
        print(f"  [DEL] 清理 MD5 索引失败: {type(e).__name__}")
    # S3-04：删除成功（只记 file_id + 扩展名，不记原文件名/路径）
    _APP._audit_file_access("delete", "ok", file_id=file_id, openid=g.openid, actor="user",
                       ext=_APP._audit_ext(row["original_name"]))
    print(f"  [DEL] 用户 {g.openid[:8]}... 删除了文件 {file_id[:8]}...")
    return jsonify({"success": True, "file_id": file_id, "message": "已删除"})


def get_file_detail(file_id):
    """单个文件的详情（与 `/api/my_files` 列表项**同一形状**）。

    用途：订单卡片里「文件列表」点一行 → 独立详情弹窗（用户 2026-11-13 需求 4：
    「行为与文件管理界面一致，可复用代码逻辑」）。前端拿到的字段与「我的文件」
    完全一样，所以小程序 / APP 都复用同一套详情渲染。
    """
    conn = _APP.get_db()
    try:
        row = conn.execute(
            """SELECT id, original_name, size, created_at, page_count, retention_hours,
                      path, openid FROM files WHERE id = ?""", (file_id,)).fetchone()
        if row is None:
            return jsonify({"success": False, "message": "文件不存在或已清理"}), 404
        if (row["openid"] or "") != g.openid and not _APP.is_admin(g.openid):
            return jsonify({"success": False, "message": "无权查看该文件"}), 403
        cfg = _APP.load_retention_config()
        global_hours = int(cfg.get("days", 0) or 0) * 24 + int(cfg.get("hours", 0) or 0)
        item = _APP._file_detail_payload(conn, row, global_hours)
    finally:
        conn.close()
    return jsonify({"success": True, "file": item})


def list_my_files():
    """我的文件（S2-08 / D-7）：供「删除我的文件」入口使用。

    · 只回**自己的**行（openid 一致），已过期/已清理（path=''）的不回；
    · `in_active_order`：仍被排队/打印中的订单引用 ⇒ 前端把「删除」置灰
      （服务端 DELETE 也会再判一次，返回 409）；
    · `retention_mode` / `retention_label` / `auto_delete_at`：把保留模式变成
      顾客看得见的事实（服务器管理时按当前全局设置；立即删除时不给到期时间）。
    """
    if not _APP._rate_limit_ok(f"my_files:{g.openid}", 60, 60):
        return jsonify({"success": False, "message": "请求过于频繁，请稍后再试"}), 429
    page = max(1, request.args.get("page", 1, type=int))
    per_page = max(1, min(50, request.args.get("per_page", 20, type=int)))
    offset = (page - 1) * per_page

    cfg = _APP.load_retention_config()
    global_hours = int(cfg.get("days", 0) or 0) * 24 + int(cfg.get("hours", 0) or 0)

    conn = _APP.get_db()
    try:
        total = conn.execute(
            "SELECT COUNT(*) FROM files WHERE openid = ? AND path != ''", (g.openid,)
        ).fetchone()[0]
        rows = conn.execute(
            """SELECT id, original_name, size, created_at, page_count, retention_hours, path
               FROM files WHERE openid = ? AND path != ''
               ORDER BY created_at DESC, id DESC LIMIT ? OFFSET ?""",
            (g.openid, per_page, offset),
        ).fetchall()
        ids = [r["id"] for r in rows]
        busy_ids = set()
        if ids:
            _ph = ",".join("?" for _ in ids)
            active_statuses = ('queued', 'printing', 'accepted', 'reserved',
                               'scheduled', 'waiting', 'downloading')
            _sp = ",".join("?" for _ in active_statuses)
            for r in conn.execute(
                f"SELECT DISTINCT file_id FROM order_files WHERE file_id IN ({_ph}) "
                f"AND status IN ({_sp})", (*ids, *active_statuses)).fetchall():
                if r["file_id"]:
                    busy_ids.add(r["file_id"])
            # 旧数据（没有 order_files）退化按父单引用判断
            for r in conn.execute(
                f"SELECT DISTINCT file_id FROM orders WHERE file_id IN ({_ph}) "
                f"AND status IN ({_sp})", (*ids, *active_statuses)).fetchall():
                if r["file_id"]:
                    busy_ids.add(r["file_id"])
        # 展示名（2026-10-25 现场）：老客户端上传时 multipart 文件名是微信临时名
        # （tmp_<hex>.pdf），不该拿它给顾客看。真正有意义的名字在
        # order_files.file_name（提交订单时客户端带上来的），按「该文件最近一次下单用过的
        # 名字」兜底；字段名仍叫 original_name，前端（小程序/APP）不用改。
        display_names = {}
        # 2026-11「我的文件」详情页需求：每个文件要能显示「所属订单」。
        # 取该文件**最近一次**被下单时用的订单（order_files.id 倒序第一条），
        # 与 display_names 同一套口径（都是「最近一次下单」），前端不需要再查一次。
        order_info = {}
        if ids:
            _ph2 = ",".join("?" for _ in ids)
            for r in conn.execute(
                f"SELECT of1.file_id AS fid, o.id AS oid, o.order_number AS onum "
                f"FROM order_files of1 LEFT JOIN orders o ON o.id = of1.order_id "
                f"WHERE of1.file_id IN ({_ph2}) ORDER BY of1.id DESC", tuple(ids),
            ).fetchall():
                _fid = r["fid"]
                if _fid and _fid not in order_info:
                    order_info[_fid] = {
                        "order_id": int(r["oid"] or 0),
                        "order_number": (r["onum"] or "").strip(),
                    }
            for r in conn.execute(
                f"SELECT file_id, file_name FROM order_files WHERE file_id IN ({_ph2}) "
                f"AND file_name != '' ORDER BY id DESC", tuple(ids),
            ).fetchall():
                _fid = r["file_id"]
                _nm = (r["file_name"] or "").strip()
                if _fid and _nm and _fid not in display_names:
                    display_names[_fid] = _nm
    finally:
        conn.close()

    out = [_APP._my_file_item(r, display_names.get(r["id"]) or r["original_name"],
                         order_info.get(r["id"]) or {}, r["id"] in busy_ids, global_hours)
           for r in rows]
    # S3-04：列表成功记一条（只记本页条数，不逐条记 file_id —— 否则一次列表放大 50 倍）
    _APP._audit_file_access("list", "ok", openid=g.openid, actor="user", count=len(out))
    return jsonify({
        "success": True,
        "files": out,
        "total": total,
        "page": page,
        "per_page": per_page,
        "has_more": (page * per_page) < total,
    })


def file_preview(file_id):
    """文件预览图（≤1024×1024）。见本节顶部的口径说明。

    参数：
      · `page`（1 基，默认 1）—— 多页文档翻页用（2026-11-13 用户要求支持多页）；
      · `size`（t=320 / p=640 / z=1024，默认 z）—— 列表小图 / 预览默认 / 放大（2026-11-19 分层）；
      · `fmt`（jpeg / webp，默认 jpeg）—— 服务端 Pillow 编不出 WebP 时自动回落 JPEG。
    返回：
      · 200 + image/jpeg 或 image/webp —— 命中缓存或刚生成；头 X-Preview-Page / X-Preview-Pages；
      · 404 —— 文件不存在/已清理；
      · 403 —— 不是你的文件（管理员可看）；
      · 415 —— 该类型没有预览图 / 服务端暂时渲染不了（前端静默退回类型图标）。
    """
    openid = _APP._openid_for_media()
    if not openid:
        return jsonify({"success": False, "message": "未登录，请先授权"}), 401
    ctx = _APP._preview_request_context(file_id, openid, engine=request.args.get("engine"))
    if isinstance(ctx, tuple):
        return ctx
    return _APP._preview_page_response(file_id, ctx, openid=openid, actor="user",
                                  engine=ctx.get("engine", ""))


def local_file_thumb():
    """本地打印工具回传缩略图（2026-11-19 阶段二；2026-11-21 起多页 + 1024 z 档）。

    为什么由客户端生成：服务端渲 .doc/.xls 要串行起 soffice（2GB 内存只许一个，超时 120s），
    而客户端本来就要把文件转成 PDF 打印，顺手光栅化几页几乎零成本；纯文本 txt/csv/md
    更是只有客户端能渲。**必须从「实际打印用的那份 PDF」出图**：服务端 LibreOffice 重渲
    docx 会换字体/分页，缩略图跟真正打出来的纸面不一致（2026-11-21 用户现场反馈）。

    请求体 JSON：`{file_id, page:1..999, size:"t|p|z", fmt:"jpeg|webp", data:<base64>}`
    - 图片格式按**真实字节**判定，不信请求里的 fmt（客户端传错也收，落盘名跟着真实格式走）
    - 落盘路径就是 GET 先查的那条缓存路径 ⇒ 服务端从此直接命中，不再自己渲染
    - 与文件保留期同删：`_drop_previews` 按 `{file_id}_*` 前缀把档位文件一并清掉
    - 幂等：同一 (file_id, mtime, 页, 档位) 重复上传就是覆盖（mtime 变了才换新前缀）
    """
    payload = request.get_json(silent=True) or {}
    file_id = str(payload.get("file_id") or "").strip()
    if not file_id:
        return jsonify({"success": False, "message": "缺少 file_id"}), 400
    try:
        page_no = int(payload.get("page") or 1)
    except (TypeError, ValueError):
        page_no = 1
    page_no = max(1, min(999, page_no))
    try:
        data = base64.b64decode(str(payload.get("data") or ""), validate=True)
    except Exception:  # noqa: BLE001  坏 base64 当参数错
        return jsonify({"success": False, "message": "图片数据不是合法 base64"}), 400
    if not data:
        return jsonify({"success": False, "message": "图片数据为空"}), 400
    if len(data) > _APP._PREVIEW_UPLOAD_MAX_BYTES:
        return jsonify({"success": False,
                        "message": f"图片过大（{len(data)} > {_APP._PREVIEW_UPLOAD_MAX_BYTES} 字节）"}), 400
    actual_fmt = _APP._sniff_image_fmt(data)
    if not actual_fmt:
        return jsonify({"success": False, "message": "只接受 JPEG / WebP"}), 400
    if actual_fmt == _APP._PREVIEW_FMT_WEBP and not _APP._preview_webp_ready():
        return jsonify({"success": False, "message": "服务端不支持 WebP，请改传 JPEG"}), 415
    size_tok = _APP._preview_size_token(payload.get("size"))

    # 文件行 + mtime：与 GET 同源（前缀必须一模一样，否则「上传了却打不开」）
    conn = _APP.get_db()
    try:
        row = conn.execute("SELECT id, path FROM files WHERE id = ?", (file_id,)).fetchone()
    finally:
        conn.close()
    if row is None or not row["path"]:
        return jsonify({"success": False, "message": "文件不存在或已清理"}), 404
    src_path = _APP._resolve_files_path(row["path"])
    if not src_path or not os.path.isfile(src_path):
        return jsonify({"success": False, "message": "文件不存在或已清理"}), 404
    try:
        mtime_token = str(int(os.path.getmtime(src_path)))
    except OSError:
        mtime_token = "0"

    # 2026-12：Markdown 预览按所选引擎隔离（auto/空保持旧路径，兼容老数据）
    eng = _APP._preview_engine(payload.get("engine")) if _APP._is_md_ext(src_path) else ""
    cache_path = _APP._preview_cache_path(file_id, mtime_token, page_no, size_tok, actual_fmt, eng)
    try:
        os.makedirs(_APP.PREVIEW_DIR, exist_ok=True)
        tmp = cache_path + ".part"
        with open(tmp, "wb") as fh:
            fh.write(data)
        os.replace(tmp, cache_path)          # 原子替换：GET 永远不会读到半张图
    except OSError as e:
        try:
            os.remove(cache_path + ".part")
        except OSError:
            pass
        print(f"  [PREVIEW] 保存上传缩略图失败 {file_id}: {e}")
        return jsonify({"success": False, "message": "保存失败"}), 500
    # 之前渲染失败留下的负缓存要清掉，否则 10 分钟内 GET 还是回落图标
    _APP._preview_fail_cache.pop((str(file_id), mtime_token, int(page_no)), None)
    # 多页回传要把「总页数」记进 meta：GET 的 X-Preview-Pages 与 /info 都读它。
    # 不写的话，客户端明明传了 5 页，结算页查看器仍以为只有 1 页（底部缩略图条不会出现）。
    try:
        prev = _APP._read_preview_meta(file_id, mtime_token, eng)
        pages_prev = int(prev.get("pages") or 0)
        rendered_prev = int(prev.get("rendered") or 0)
        # 只有 PDF / Office / Markdown 才可能有多页；图片、txt/csv 永远 1 页。
        _ext = os.path.splitext(src_path)[1].lower()
        _multi = _ext == ".pdf" or _ext in _APP._PREVIEW_OFFICE_EXTS or _APP._is_md_ext(_ext)
        _pages = max(pages_prev, page_no) if _multi else max(pages_prev, 1)
        _APP._write_preview_meta(file_id, mtime_token, _pages, max(rendered_prev, 1), eng)
    except Exception as e:  # noqa: BLE001  元信息写不进去不影响回图
        print(f"  [PREVIEW] 更新页数元信息失败 {file_id}: {e}")
    _APP._audit_file_access("preview", "upload", file_id=file_id, openid="", actor="printer")
    print(f"  [PREVIEW] 已接收客户端缩略图 file_id={file_id[:8]}… "
          f"p{page_no} {size_tok}/{actual_fmt} {len(data)} B")
    return jsonify({"success": True, "page": int(page_no), "size": size_tok,
                    "fmt": actual_fmt, "bytes": len(data), "engine": eng})


def local_order_thumb_upload():
    """本地打印工具回传**本地单**文件的缩略图（2026-11-23）。

    请求体 JSON：`{order_number, name, page:1..999, data:<base64>, fmt?}`
    - 键是 (订单号, 文件名, 页号)：order_files.id 每次上报都重插会变，文件名稳
    - 只收 640px 左右的一档（移动端详情卡就用 p 档），格式按真实字节判定
    - 幂等：同一 (订单号, 文件名, 页) 重复上传就是覆盖
    - 订单不存在 ⇒ 404：宁可丢一张图，也不要在服务端留一堆没有主的目录
    """
    payload = request.get_json(silent=True) or {}
    order_number = str(payload.get("order_number") or "").strip()[:64]
    name = str(payload.get("name") or "").strip()[:200]
    if not order_number or not name:
        return jsonify({"success": False, "message": "缺少 order_number 或 name"}), 400
    try:
        page_no = int(payload.get("page") or 1)
    except (TypeError, ValueError):
        page_no = 1
    page_no = max(1, min(999, page_no))
    try:
        data = base64.b64decode(str(payload.get("data") or ""), validate=True)
    except Exception:  # noqa: BLE001
        return jsonify({"success": False, "message": "图片数据不是合法 base64"}), 400
    if not data:
        return jsonify({"success": False, "message": "图片数据为空"}), 400
    if len(data) > _APP._PREVIEW_UPLOAD_MAX_BYTES:
        return jsonify({"success": False,
                        "message": f"图片过大（{len(data)} > {_APP._PREVIEW_UPLOAD_MAX_BYTES} 字节）"}), 400
    actual_fmt = _APP._sniff_image_fmt(data)
    if not actual_fmt:
        return jsonify({"success": False, "message": "只接受 JPEG / WebP"}), 400
    if actual_fmt == _APP._PREVIEW_FMT_WEBP and not _APP._preview_webp_ready():
        return jsonify({"success": False, "message": "服务端不支持 WebP，请改传 JPEG"}), 415

    if _APP._local_order_row(order_number) is None:
        return jsonify({"success": False, "message": "订单不存在"}), 404

    dst = _APP._local_thumb_path(order_number, name, page_no, actual_fmt, create=True)
    if not dst:
        return jsonify({"success": False, "message": "订单号/文件名不合法"}), 400
    try:
        tmp = dst + ".part"
        with open(tmp, "wb") as fh:
            fh.write(data)
        os.replace(tmp, dst)                  # 原子替换：读的一侧永不看到半张图
    except OSError as e:
        try:
            os.remove(dst + ".part")
        except OSError:
            pass
        print(f"  [LOCAL-THUMB] 保存失败 {order_number}/{name} p{page_no}: {e}")
        return jsonify({"success": False, "message": "保存失败"}), 500
    _APP._prune_local_thumbs()
    return jsonify({"success": True, "page": page_no, "fmt": actual_fmt,
                    "bytes": len(data), "pages": _APP._local_thumb_pages(order_number, name)})


def local_order_thumb_info():
    """本地单缩略图有几页（移动端详情卡先问这一句，再决定 swiper 铺几张）。"""
    openid = _APP._openid_for_media()
    if not openid:
        return jsonify({"success": False, "message": "未登录，请先授权"}), 401
    order_number = (request.args.get("order_number") or "").strip()[:64]
    name = (request.args.get("name") or "").strip()[:200]
    if not order_number or not name:
        return jsonify({"success": False, "message": "缺少 order_number 或 name"}), 400
    row = _APP._local_order_row(order_number)
    if not _APP._local_order_visible(row, openid):
        return jsonify({"success": False, "message": "无权查看该订单"}), 403
    pages = _APP._local_thumb_pages(order_number, name)
    return jsonify({"success": True, "pages": pages, "name": name,
                    "order_number": order_number,
                    "preview_url": (f"/api/local_order_thumb?order_number={order_number}"
                                    if pages else "")})


def local_order_thumb_get():
    """发一张本地单文件的缩略图（<image> 直接引，token 走 query）。

    404 是常态：老订单从没上传过、或只传了前几页 —— 前端把这一页当骨架/图标即可。
    """
    openid = _APP._openid_for_media()
    if not openid:
        return jsonify({"success": False, "message": "未登录，请先授权"}), 401
    order_number = (request.args.get("order_number") or "").strip()[:64]
    name = (request.args.get("name") or "").strip()[:200]
    if not order_number or not name:
        return jsonify({"success": False, "message": "缺少 order_number 或 name"}), 400
    try:
        page_no = int(request.args.get("page", 1))
    except (TypeError, ValueError):
        page_no = 1
    page_no = max(1, min(999, page_no))
    row = _APP._local_order_row(order_number)
    if not _APP._local_order_visible(row, openid):
        return jsonify({"success": False, "message": "无权查看该订单"}), 403
    path = _APP._local_thumb_find(order_number, name, page_no)
    if not path:
        return jsonify({"success": False, "message": "该页没有缩略图"}), 404
    mime = _APP._PREVIEW_MIME["webp"] if path.lower().endswith(".webp") else _APP._PREVIEW_MIME["jpeg"]
    resp = send_file(path, mimetype=mime, max_age=86400, conditional=True)
    resp.headers["X-Preview-Page"] = str(int(page_no))
    resp.headers["X-Preview-Pages"] = str(_APP._local_thumb_pages(order_number, name))
    return resp


def file_preview_info(file_id):
    """预览元信息（总页数）：先把前 N 页预热出来，再回 `{success, pages, rendered}`。

    前端在展开详情时调用它 —— 拿到 pages 就能渲染多页 swiper；预热本身也在这里
    兜底（老文件上传时还没有预热机制）。渲染不了的类型回 415（前端显示类型图标）。
    """
    openid = _APP._openid_for_media()
    if not openid:
        return jsonify({"success": False, "message": "未登录，请先授权"}), 401
    ctx = _APP._preview_request_context(file_id, openid, engine=request.args.get("engine"))
    if isinstance(ctx, tuple):
        return ctx
    mtime_token = ctx["mtime_token"]
    try:
        _APP._prewarm_previews(file_id)
    except Exception as e:  # noqa: BLE001  预热失败不 500：前端回落类型图标
        print(f"  [PREVIEW] 预热失败 file_id={file_id}: {e}")
    eng = ctx.get("engine", "")
    meta = _APP._read_preview_meta(file_id, mtime_token, eng)
    pages = int(meta.get("pages") or 0)
    if pages <= 0 and (_APP._preview_any_cached(file_id, mtime_token, 1, eng)
                       or (not eng and _APP._preview_tier_exists(file_id))):
        # 2026-11-19 阶段二：服务端不会渲、但有本地工具回传的首页图（txt/csv/md）
        # ⇒ 告诉前端「就 1 页」，否则它拿到 415 只会显示类型图标，点了没反应。
        _APP._audit_file_access("preview", "ok", file_id=file_id, openid=openid, actor="user")
        return jsonify({"success": True, "pages": 1, "rendered": 1,
                        "engine": eng, "page_count": int(meta.get("page_count") or 0)})
    if pages <= 0:
        _APP._audit_file_access("preview", "ok", file_id=file_id, openid=openid, actor="user")
        return jsonify({"success": False, "message": "该文件暂时没有预览图"}), 415
    _APP._audit_file_access("preview", "ok", file_id=file_id, openid=openid, actor="user")
    return jsonify({"success": True, "pages": pages,
                    "rendered": int(meta.get("rendered") or 0),
                    "engine": eng, "page_count": int(meta.get("page_count") or 0)})


def upload_file():
    """移动端上传（小程序 / APP）：行为与改动前逐字段一致。"""
    # 限速（P1-6 / 防滥用）：每用户每分钟最多上传次数（阈值管理员可调，单 worker 内存计数）
    if not _APP._rate_limit(f"upload:{g.openid}", _APP._SECURITY["upload_rate_limit"], 60):
        return jsonify({"success": False, "message": "上传过于频繁，请稍后再试"}), 429
    return _APP._upload_file_core(g.openid)


def dl_grant():
    """凭下载码换下载令牌（客户端更新时调用；无需登录，但要码 + 限速 + 配额）。"""
    if not _APP._dl_cos_ready():
        return _APP._dl_fail("cos_not_configured", "COS 下载通道未配置，请改从 GitHub Release 下载", 503)
    ip = _APP._dl_client_ip()
    if not _APP._rate_limit_ok(f"dl_grant:{ip}", 20, 600):
        return _APP._dl_fail("rate_limited", "请求过于频繁，请稍后再试", 429)
    if not _APP._dl_channel_enabled():
        return _APP._dl_fail("channel_closed", "下载通道已关闭，请改从 GitHub Release 下载", 403)

    data = request.get_json(silent=True) or {}
    code = _APP._dl_norm_code(data.get("code") or request.form.get("code") or "")
    version = str(data.get("version") or request.form.get("version") or "").strip()
    hwid = re.sub(r"[^0-9A-Za-z_\-]", "", str(data.get("hwid") or ""))[:96]
    if len(code) != _APP._DL_CODE_LEN:
        return _APP._dl_fail("invalid_code", "下载码不正确")
    if not _APP._DL_VERSION_RE.match(version):
        return _APP._dl_fail("bad_version", "版本号不正确")

    now = _APP._dl_now()
    now_str = _APP._dl_fmt(now)
    conn = _APP.get_user_db()
    try:
        if _APP.UPDATE_DL_DAILY_QUOTA > 0 and _APP._dl_quota_used(conn) >= _APP.UPDATE_DL_DAILY_QUOTA:
            return _APP._dl_fail("daily_quota",
                            "今日 COS 下载额度已用完，请改从 GitHub Release 下载", 429)
        row = conn.execute("SELECT * FROM download_codes WHERE code = ?", (code,)).fetchone()
        if row is None:
            return _APP._dl_fail("invalid_code", "下载码不正确")
        st = _APP._dl_row_status(row, now_str)
        if st == "revoked":
            return _APP._dl_fail("code_revoked", "该下载码已作废，请联系管理员", 403)
        if st == "expired":
            return _APP._dl_fail("code_expired", "下载码已过期，请向管理员索取新码", 403)
        if st == "exhausted":
            return _APP._dl_fail("code_exhausted", "该下载码的使用次数已用完", 403)
        max_dev = row["max_devices"]
        if max_dev:
            if not hwid:
                return _APP._dl_fail("device_required", "缺少设备标识，请重新打开客户端", 400)
            seen = {r["hwid"] for r in conn.execute(
                "SELECT DISTINCT hwid FROM download_grants WHERE code_id = ? AND hwid <> ''",
                (row["id"],))}
            if hwid not in seen and len(seen) >= int(max_dev):
                return _APP._dl_fail("device_limit", "该下载码已绑定其他设备，请联系管理员", 403)

        token = secrets.token_urlsafe(32)
        token_hash = hashlib.sha256(token.encode("utf-8")).hexdigest()
        conn.execute(
            "INSERT INTO download_grants(token_hash, code_id, version, hwid, ip, ua,"
            " created_at, expires_at) VALUES(?,?,?,?,?,?,?,?)",
            (token_hash, row["id"], version, hwid, ip,
             (request.headers.get("User-Agent") or "")[:200], now_str,
             _APP._dl_fmt(now + timedelta(seconds=_APP._DL_TOKEN_TTL))))
        devices = len({r["hwid"] for r in conn.execute(
            "SELECT DISTINCT hwid FROM download_grants WHERE code_id = ? AND hwid <> ''",
            (row["id"],))})
        conn.execute("UPDATE download_codes SET used_count = used_count + 1,"
                     " last_used_at = ?, device_count = ? WHERE id = ?",
                     (now_str, devices, row["id"]))
        conn.commit()
    finally:
        conn.close()

    base = str(_APP.UPDATE_DL_BASE_URL or "").rstrip("/")
    return jsonify({
        "success": True,
        "version": version,
        "url": f"{base}/dl/{token}",
        "expires_in": _APP._DL_TOKEN_TTL,
        "expires_at": _APP._dl_fmt(now + timedelta(seconds=_APP._DL_TOKEN_TTL)),
        "github_url": _APP.UPDATE_GITHUB_RELEASE_URL,
    })


def dl_fetch(token):
    """令牌 → 302 到 COS 预签名直链。浏览器直接点这里也只会拿到 10 分钟内的那一份。"""
    if not _APP._dl_cos_ready():
        return _APP._dl_html("COS 下载通道未配置", 503)
    if not _APP._dl_channel_enabled():
        return _APP._dl_html("下载通道已关闭，请改从 GitHub Release 下载", 403)
    th = hashlib.sha256(str(token or "").encode("utf-8")).hexdigest()
    conn = _APP.get_user_db()
    version = ""
    try:
        grow = conn.execute("SELECT * FROM download_grants WHERE token_hash = ?",
                            (th,)).fetchone()
        if grow is None:
            return _APP._dl_html("下载链接无效或已被清理", 404)
        now = _APP._dl_now()
        exp = _APP._dl_parse(grow["expires_at"])
        if exp is None or exp <= now:
            return _APP._dl_html("下载链接已过期，请回到客户端重新申请", 410)
        crow = conn.execute("SELECT * FROM download_codes WHERE id = ?",
                            (grow["code_id"],)).fetchone()
        if crow is None or (crow["status"] or "") == "revoked":
            return _APP._dl_html("该下载码已作废，请联系管理员", 403)
        if int(grow["hit_count"] or 0) >= _APP._DL_TOKEN_MAX_HITS:
            return _APP._dl_html("下载链接使用次数过多，请回到客户端重新申请", 429)
        conn.execute("UPDATE download_grants SET hit_count = hit_count + 1,"
                     " consumed_at = COALESCE(consumed_at, ?) WHERE id = ?",
                     (_APP._dl_fmt(now), grow["id"]))
        conn.commit()
        version = grow["version"] or ""
    finally:
        conn.close()

    ttl = max(30, min(int(_APP.UPDATE_COS_URL_TTL or 180), 300))
    url = _APP._dl_presign(version, ttl=ttl)
    if not url:
        return _APP._dl_html("COS 下载通道未配置", 503)
    resp = redirect(url, code=302)
    resp.headers["Cache-Control"] = "no-store"
    return resp


def normalize_md_engine(raw) -> str:
    """Markdown 引擎白名单归一：非法值一律 ""（按 auto / 跟随本机默认）。"""
    e = str(raw or "").strip().lower()
    return e if e in _APP.MD_ENGINE_CHOICES else ""


def _is_md_ext(ext_or_name) -> bool:
    s = str(ext_or_name or "").lower()
    ext = s if s.startswith(".") else os.path.splitext(s)[1]
    return ext in _APP._MD_EXT_SET


def _preview_engine(param) -> str:
    """预览缓存的 engine 隔离键：只有 wkhtmltopdf/browser/pandoc 才隔离，auto/空走旧路径。"""
    e = str(param or "").strip().lower()
    return e if e in _APP.MD_PREVIEW_ENGINES else ""


def _parse_md_engines_report(raw):
    """解析设备上报的可用 Markdown 引擎（查询串逗号分隔 / 列表）；未上报返回 None。"""
    if raw is None:
        return None
    if isinstance(raw, str):
        items = {x.strip().lower() for x in raw.split(",") if x.strip()}
    elif isinstance(raw, (list, tuple, set)):
        items = {str(x).strip().lower() for x in raw if str(x).strip()}
    else:
        return None
    out = [v for v in _APP._MD_ENGINE_ORDER if v in items]
    return out or ["auto"]


def _md_engines_of(client_id: str) -> list[str]:
    """某设备上报的可用 Markdown 引擎；未上报的老客户端默认 ["auto"]。"""
    entry = _APP.get_device_entry(client_id) or {}
    raw = entry.get("md_engines")
    parsed = _APP._parse_md_engines_report(raw if raw is not None else "auto")
    return parsed or ["auto"]


def _my_file_item(row, display_name: str, order_item: dict, busy: bool,
                  global_hours: int) -> dict:
    """一行 files 记录 + 上下文 → 列表项（`/api/my_files` 与 `/api/file_detail` 共用）。

    两个接口必须同形状：订单卡片里的「文件列表」点开的详情弹窗要跟「我的文件」
    长得一模一样（用户 2026-11-13 原话「行为与文件管理界面一致，可复用代码逻辑」）。
    """
    own_hours = int(row["retention_hours"] or 0)
    immediate = own_hours == _APP.IMMEDIATE_DELETE_RETENTION_HOURS
    eff_hours = own_hours if own_hours > 0 else global_hours
    auto_delete_at = ""
    if not immediate and eff_hours > 0 and row["created_at"]:
        try:
            auto_delete_at = (datetime.strptime(row["created_at"], "%Y-%m-%d %H:%M:%S")
                              + timedelta(hours=eff_hours)).strftime("%Y-%m-%d %H:%M:%S")
        except (TypeError, ValueError):
            auto_delete_at = ""
    if immediate:
        retention_label = "打印完成后立即删除"
    elif eff_hours > 0:
        retention_label = (
            f"保留 {eff_hours // 24} 天"
            if eff_hours >= 24 and eff_hours % 24 == 0
            else f"保留 {eff_hours} 小时"
        )
    else:
        retention_label = "不自动删除"
    name_or_path = row["original_name"] or row["path"] or ""
    _is_md = _APP._is_md_ext(name_or_path)
    _mtime = "0"
    try:
        _p = _APP._resolve_files_path(row["path"]) if row["path"] else ""
        if _p and os.path.isfile(_p):
            _mtime = str(int(os.path.getmtime(_p)))
    except Exception:  # noqa: BLE001
        _mtime = "0"
    _md_engine = _APP._latest_md_engine(row["id"], _mtime) if _is_md else ""
    # 2026-11-19 阶段二：txt/csv/md 这类服务端不会渲的类型，只要本地打印工具回传过
    # 首页缩略图也照样算「有预览」—— 判定要和 GET 的 415 闸门保持同一份语义。
    has_preview = _APP._has_preview_for(name_or_path) or _APP._preview_tier_exists(row["id"])
    if _is_md and not has_preview:
        has_preview = bool(_APP._md_engine_preview_ready(row["id"], _mtime, _md_engine))
    _preview_pages = _APP._preview_pages_hint(row["id"], name_or_path,
                                         int(row["page_count"] or 0))
    if _is_md:
        _md_pages = _APP._md_engine_preview_pages(row["id"], _mtime, _md_engine)
        if _md_pages > 0:
            _preview_pages = _md_pages
    return {
        "file_id": row["id"],
        # 展示名：老客户端上传留下的微信临时名（tmp_<hex>.pdf）用
        # order_files.file_name（该文件最近一次下单用的名字）兜底；没有下单记录时照实回。
        "original_name": display_name,
        # 原始落库值（诊断用：想区分「这行到底存了什么」时看它）
        "stored_original_name": row["original_name"],
        "size": int(row["size"] or 0),
        "page_count": int(row["page_count"] or 0),
        "created_at": row["created_at"],
        "retention_hours": -1 if immediate else eff_hours,
        "retention_mode": "immediate" if immediate else "server",
        "retention_label": retention_label,
        "auto_delete_at": auto_delete_at,
        "in_active_order": bool(busy),
        # 2026-11：详情页需要「所属订单」与「预览图」两件事
        "order_id": int((order_item or {}).get("order_id") or 0),
        "order_number": (order_item or {}).get("order_number", "") or "",
        "has_preview": has_preview,
        # 2026-11-13：多页预览的页数（0=前端要再问 /api/file_preview/<id>/info）
        "preview_pages": _preview_pages,
        # 2026-12：Markdown 最近一次分析/渲染用的引擎（前端拼预览 URL 时带 &engine=）
        "md_engine": _md_engine,
        # 前端（小程序 <image>/APP <img>）不能带 Authorization 头 ⇒ 预览鉴权支持 ?token=，
        # 拼接方式是 `<base>/api/file_preview/<id>?token=<登录token>`，前端自己拼。
        "preview_url": (f"/api/file_preview/{row['id']}" if has_preview else ""),
    }


def _file_detail_payload(conn, row, global_hours: int) -> dict:
    """单个文件的详情项（补齐「最近一次下单用的名字/订单」「是否被活跃订单占用」）。"""
    fid = row["id"]
    active_statuses = ('queued', 'printing', 'accepted', 'reserved',
                       'scheduled', 'waiting', 'downloading')
    _sp = ",".join("?" for _ in active_statuses)
    busy = bool(conn.execute(
        f"SELECT 1 FROM order_files WHERE file_id = ? AND status IN ({_sp}) LIMIT 1",
        (fid, *active_statuses)).fetchone())
    if not busy:
        busy = bool(conn.execute(
            f"SELECT 1 FROM orders WHERE file_id = ? AND status IN ({_sp}) LIMIT 1",
            (fid, *active_statuses)).fetchone())
    name_row = conn.execute(
        "SELECT file_name FROM order_files WHERE file_id = ? AND file_name != '' "
        "ORDER BY id DESC LIMIT 1", (fid,)).fetchone()
    order_row = conn.execute(
        "SELECT of1.file_id AS fid, o.id AS oid, o.order_number AS onum "
        "FROM order_files of1 LEFT JOIN orders o ON o.id = of1.order_id "
        "WHERE of1.file_id = ? ORDER BY of1.id DESC LIMIT 1", (fid,)).fetchone()
    order_item = {}
    if order_row is not None:
        order_item = {"order_id": int(order_row["oid"] or 0),
                      "order_number": (order_row["onum"] or "").strip()}
    display = ((name_row["file_name"] or "").strip() if name_row is not None else "") \
        or row["original_name"]
    return _APP._my_file_item(row, display, order_item, busy, global_hours)


def _openid_for_media() -> str:
    """媒体端点（<image src> 用）的登录判定：请求头优先，其次 ?token=。

    返回空串 = 未登录/凭证失效（过期、撤销、坏签名在这一层**不区分**，
    与 login_required 一致：不外泄失败原因）。
    """
    auth = request.headers.get("Authorization", "")
    token = auth[7:].strip() if auth.startswith("Bearer ") else ""
    if not token:
        token = (request.args.get("token") or request.args.get("access_token") or "").strip()
    if not token:
        return ""
    try:
        return _APP._load_login_token(token)
    except Exception:  # noqa: BLE001  任何凭证异常都当未登录
        return ""


def _local_order_row(order_number: str):
    conn = _APP.get_db()
    try:
        return conn.execute(
            "SELECT id, order_number, openid, source, owner_name FROM orders WHERE order_number = ?",
            (order_number,),
        ).fetchone()
    finally:
        conn.close()


def _local_order_visible(row, openid: str) -> bool:
    """本地单的可见性：与 /api/orders 默认分支同口径（自己的 / 管理员 / 绑定成员名下的）。"""
    if row is None:
        return False
    if _APP.is_admin(openid):
        return True
    if str(row["openid"] or "") == str(openid or ""):
        return True
    try:
        bound = _APP._get_bound_owner_name(openid)
    except Exception:  # noqa: BLE001  绑定表异常别把预览也弄挂
        bound = ""
    if bound and str(row["source"] or "") in ("", "local") \
            and str(row["owner_name"] or "") == bound:
        return True
    return False


def _dl_now():
    return datetime.now()


def _dl_fmt(dt):
    return dt.strftime(_APP._DL_FMT)


def _dl_parse(s):
    try:
        return datetime.strptime(str(s or "").strip(), _APP._DL_FMT)
    except Exception:
        return None


def _dl_norm_code(raw):
    """用户输入的码归一化：去掉连字符/空格，统一大写。"""
    return re.sub(r"[^0-9A-Za-z]", "", str(raw or "")).upper()


def _dl_format_code(code):
    """展示形态 XXXX-XXXX（念给对方听、手抄都不容易错）。"""
    c = _APP._dl_norm_code(code)
    if len(c) == _APP._DL_CODE_LEN:
        return f"{c[:4]}-{c[4:]}"
    return c


def _dl_gen_code():
    return "".join(secrets.choice(_APP._DL_ALPHABET) for _ in range(_APP._DL_CODE_LEN))


def _dl_cos_ready():
    return bool(update_cos is not None and _APP.UPDATE_COS_SECRET_ID and _APP.UPDATE_COS_SECRET_KEY
                and _APP.UPDATE_COS_BUCKET and _APP.UPDATE_COS_REGION)


def _dl_presign(version, ttl=None):
    """给某个版本的安装包签一条只读直链；通道未配置返回空串。"""
    if not _APP._dl_cos_ready():
        return ""
    key = str(_APP.UPDATE_OBJECT_TEMPLATE or "h_n-printer_setup_{version}.exe").format(version=version)
    t = _APP.UPDATE_COS_URL_TTL if ttl is None else ttl
    return update_cos.presign_get_url(_APP.UPDATE_COS_SECRET_ID, _APP.UPDATE_COS_SECRET_KEY,
                                      _APP.UPDATE_COS_BUCKET, _APP.UPDATE_COS_REGION, key, ttl=t)


def _dl_flag_get(name, default=""):
    try:
        conn = _APP.get_user_db()
        try:
            row = conn.execute("SELECT value FROM app_flags WHERE name = ?", (name,)).fetchone()
            return row["value"] if row else default
        finally:
            conn.close()
    except Exception:
        return default


def _dl_flag_set(name, value, by=""):
    conn = _APP.get_user_db()
    try:
        conn.execute(
            "INSERT INTO app_flags(name, value, updated_at, updated_by) VALUES(?,?,?,?) "
            "ON CONFLICT(name) DO UPDATE SET value=excluded.value, "
            "updated_at=excluded.updated_at, updated_by=excluded.updated_by",
            (name, str(value), _APP._dl_fmt(_APP._dl_now()), str(by or "")),
        )
        conn.commit()
    finally:
        conn.close()


def _dl_channel_enabled():
    """总闸：没显式设过就以「COS 配置齐全」为准。"""
    v = _APP._dl_flag_get("dl_channel_enabled", "")
    if v == "":
        return _APP._dl_cos_ready()
    return v == "1"


def _dl_row_status(row, now_str):
    """算当前状态（不改库）：revoked / expired / exhausted / active。"""
    st = (row["status"] or "active")
    if st != "active":
        return st
    if row["expires_at"] and str(row["expires_at"]) <= now_str:
        return "expired"
    if row["max_uses"] is not None and int(row["used_count"] or 0) >= int(row["max_uses"]):
        return "exhausted"
    return "active"


def _dl_today_prefix():
    return _APP._dl_fmt(_APP._dl_now())[:10]


def _dl_quota_used(conn):
    row = conn.execute("SELECT COUNT(*) AS n FROM download_grants WHERE created_at LIKE ?",
                       (_APP._dl_today_prefix() + "%",)).fetchone()
    return int(row["n"] or 0) if row else 0


def _dl_new_code(conn, family="temp", mode="periodic", expires_at=None, rotate_every_days=0,
                 grace_hours=0, max_uses=None, max_devices=None, note="", by=""):
    """生成并插入一个新码，返回 (id, 原始码)。"""
    code = ""
    for _ in range(30):
        cand = _APP._dl_gen_code()
        if not conn.execute("SELECT 1 FROM download_codes WHERE code = ?", (cand,)).fetchone():
            code = cand
            break
    if not code:
        raise RuntimeError("下载码生成失败（连续 30 次撞码）")
    cur = conn.execute(
        "INSERT INTO download_codes(code, family, mode, created_by, created_at, expires_at,"
        " rotate_every_days, grace_hours, max_uses, max_devices, status, note)"
        " VALUES(?,?,?,?,?,?,?,?,?,?,'active',?)",
        (code, family, mode, str(by or ""), _APP._dl_fmt(_APP._dl_now()), expires_at,
         int(rotate_every_days or 0), int(grace_hours or 0), max_uses, max_devices,
         str(note or "")),
    )
    return cur.lastrowid, code


def _dl_current_internal(conn):
    return conn.execute(
        "SELECT * FROM download_codes WHERE family = 'internal' AND status = 'active'"
        " AND superseded_by IS NULL ORDER BY id DESC LIMIT 1").fetchone()


def _dl_new_internal(conn, mode="periodic", days=_APP._DL_INTERNAL_DAYS,
                     grace_hours=_APP._DL_INTERNAL_GRACE, note="内部工作人员下载码", by="system"):
    now = _APP._dl_now()
    if mode == "permanent":
        expires, rotate_days = None, 0
    else:
        days = max(1, int(days or _APP._DL_INTERNAL_DAYS))
        expires, rotate_days = _APP._dl_fmt(now + timedelta(days=days)), days
    return _APP._dl_new_code(conn, family="internal", mode=mode, expires_at=expires,
                        rotate_every_days=rotate_days, grace_hours=grace_hours,
                        note=note, by=by)


def _dl_rotate_internal(conn, row, by="system", mode=None, days=None):
    """换一个内部码：新码立刻生效，旧码保留 grace_hours 过渡期。

    `mode` / `days` 是可选覆盖（管理端「设为永不过期 / 改成定期更换」用）：
    不传就沿用旧码的策略，所以单纯「立即更换」不会悄悄改掉有效期设置。
    """
    now = _APP._dl_now()
    mode = mode if mode in ("periodic", "permanent") else (row["mode"] or "periodic")
    days = int(days or row["rotate_every_days"] or 0) or _APP._DL_INTERNAL_DAYS
    grace = int(row["grace_hours"] or 0)
    new_id, new_code = _APP._dl_new_internal(
        conn, mode=mode, days=days or _APP._DL_INTERNAL_DAYS, grace_hours=grace,
        note=(row["note"] or "内部工作人员下载码"), by=by)
    old_exp = _APP._dl_fmt(now + timedelta(hours=grace)) if grace > 0 else _APP._dl_fmt(now)
    conn.execute("UPDATE download_codes SET superseded_by = ?, expires_at = ? WHERE id = ?",
                 (new_id, old_exp, row["id"]))
    return new_id, new_code


def ensure_internal_download_code(conn=None, by="system"):
    """保证「当前内部码」存在且有效；没有就建，过期了就轮换。返回行 dict。"""
    own = conn is None
    if own:
        conn = _APP.get_user_db()
    try:
        now_str = _APP._dl_fmt(_APP._dl_now())
        row = _APP._dl_current_internal(conn)
        if row is not None and _APP._dl_row_status(row, now_str) == "active":
            return dict(row)
        if row is not None:
            new_id, _ = _APP._dl_rotate_internal(conn, row, by=by)
        else:
            new_id, _ = _APP._dl_new_internal(conn, by=by)
        conn.commit()
        nrow = conn.execute("SELECT * FROM download_codes WHERE id = ?", (new_id,)).fetchone()
        return dict(nrow) if nrow is not None else {}
    finally:
        if own:
            conn.close()


def _dl_is_super_admin():
    return bool(_APP.SUPER_ADMIN_OPENID) and getattr(g, "openid", None) == _APP.SUPER_ADMIN_OPENID


def _dl_client_ip():
    fwd = (request.headers.get("X-Forwarded-For") or "").split(",")[0].strip()
    return fwd or (request.headers.get("X-Real-IP") or "").strip() or (request.remote_addr or "")


def _dl_html(msg, status=403):
    body = (
        "<!doctype html><html lang=\"zh-CN\"><head><meta charset=\"utf-8\">"
        "<meta name=\"viewport\" content=\"width=device-width,initial-scale=1\">"
        "<title>安装包下载</title></head>"
        "<body style=\"font:16px/1.7 system-ui,-apple-system,'Microsoft YaHei',sans-serif;"
        "padding:40px 24px;color:#1f2329;background:#f6f7f9;max-width:640px;margin:0 auto\">"
        f"<h2 style=\"font-size:18px;margin:0 0 12px;font-weight:600\">{msg}</h2>"
        "<p style=\"color:#6b7280;margin:0 0 8px\">请回到「HN 打印工具」客户端，"
        "在更新窗口里重新申请下载；</p>"
        f"<p style=\"color:#6b7280;margin:0\">或直接到 <a href=\"{_APP.UPDATE_GITHUB_RELEASE_URL}\">"
        "GitHub Release</a> 下载安装包（推荐，永久免费）。</p>"
        "</body></html>"
    )
    resp = Response(body, status=status, mimetype="text/html")
    resp.headers["Cache-Control"] = "no-store"
    return resp


def _dl_fail(code, message, status=400):
    return jsonify({
        "success": False,
        "code": code,
        "message": message,
        "github_url": _APP.UPDATE_GITHUB_RELEASE_URL,
    }), status


def _dl_row_to_dict(row, now=None):
    now = now or _APP._dl_now()
    expires = _APP._dl_parse(row["expires_at"])
    days_left = None
    if expires is not None:
        days_left = round((expires - now).total_seconds() / 86400.0, 1)
    return {
        "id": row["id"],
        "code": _APP._dl_format_code(row["code"]),
        "cdkey": row["code"],
        "family": row["family"] or "temp",
        "mode": row["mode"] or "periodic",
        "status": _APP._dl_row_status(row, _APP._dl_fmt(now)),
        "created_by": row["created_by"] or "",
        "created_at": row["created_at"] or "",
        "expires_at": row["expires_at"] or "",
        "days_left": days_left,
        "rotate_every_days": int(row["rotate_every_days"] or 0),
        "grace_hours": int(row["grace_hours"] or 0),
        "max_uses": row["max_uses"],
        "max_devices": row["max_devices"],
        "used_count": int(row["used_count"] or 0),
        "device_count": int(row["device_count"] or 0),
        "note": row["note"] or "",
        "superseded_by": row["superseded_by"],
        "last_used_at": row["last_used_at"] or "",
        "revoked_at": row["revoked_at"] or "",
    }


_EXPORT_NAMES = (
    "_dl_channel_enabled",
    "_dl_client_ip",
    "_dl_cos_ready",
    "_dl_current_internal",
    "_dl_fail",
    "_dl_flag_get",
    "_dl_flag_set",
    "_dl_fmt",
    "_dl_format_code",
    "_dl_gen_code",
    "_dl_html",
    "_dl_is_super_admin",
    "_dl_new_code",
    "_dl_new_internal",
    "_dl_norm_code",
    "_dl_now",
    "_dl_parse",
    "_dl_presign",
    "_dl_quota_used",
    "_dl_rotate_internal",
    "_dl_row_status",
    "_dl_row_to_dict",
    "_dl_today_prefix",
    "_file_detail_payload",
    "_is_md_ext",
    "_local_order_row",
    "_local_order_visible",
    "_md_engines_of",
    "_my_file_item",
    "_openid_for_media",
    "_parse_md_engines_report",
    "_preview_engine",
    "cancel_page_analysis",
    "delete_my_file",
    "dl_fetch",
    "dl_grant",
    "download_file",
    "ensure_internal_download_code",
    "file_preview",
    "file_preview_info",
    "get_file_detail",
    "get_file_page",
    "list_my_files",
    "local_file_thumb",
    "local_order_thumb_get",
    "local_order_thumb_info",
    "local_order_thumb_upload",
    "normalize_md_engine",
    "retention_config",
    "upload_file",
)


_ROUTES = (
    ('/api/download/<file_id>', 'download_file', ('GET',), ()),
    ('/api/file_page/<file_id>', 'get_file_page', ('GET',), ('_APP.login_required',)),
    ('/api/cancel_page_analysis', 'cancel_page_analysis', ('POST',), ('_APP.login_required',)),
    ('/api/retention_config', 'retention_config', ('GET',), ()),
    ('/api/file/<file_id>', 'delete_my_file', ('DELETE',), ('_APP.login_required',)),
    ('/api/file_detail/<file_id>', 'get_file_detail', ('GET',), ('_APP.login_required',)),
    ('/api/my_files', 'list_my_files', ('GET',), ('_APP.login_required',)),
    ('/api/file_preview/<file_id>', 'file_preview', ('GET',), ()),
    ('/api/local/file_thumb', 'local_file_thumb', ('POST',), ("_APP.require_printer_scope('admin')",)),
    ('/api/local/order_thumb', 'local_order_thumb_upload', ('POST',), ("_APP.require_printer_scope('admin')",)),
    ('/api/local_order_thumb/info', 'local_order_thumb_info', ('GET',), ()),
    ('/api/local_order_thumb', 'local_order_thumb_get', ('GET',), ()),
    ('/api/file_preview/<file_id>/info', 'file_preview_info', ('GET',), ()),
    ('/api/upload', 'upload_file', ('POST',), ('_APP.require_printer_access',)),
    ('/api/dl/grant', 'dl_grant', ('POST',), ()),
    ('/dl/<path:token>', 'dl_fetch', ('GET',), ()),
)


def register_files_blueprint(app_obj, app_module):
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
