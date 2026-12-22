# -*- coding: utf-8 -*-
"""Socket.IO 事件处理：连接/心跳/打印回执/页数回报/攒批状态/日志拉取等（B7 自 app.py 迁出，纯搬运）。

2026-12-22 单文件巨石拆分：自 app.py 纯搬运。对外 URL / 响应 / 事务边界不变。
依赖解析：本模块内的函数/类互相直接用名字；对 app.py 仍保留的全局（配置、锁、其他模块函数）
一律通过 ``_APP.<name>`` 在调用时动态读取，保证测试 monkeypatch 与运行时重赋值语义等价。
"""
from __future__ import annotations

import os
import time
from datetime import datetime, timedelta

from flask import request
from flask_socketio import emit, disconnect, join_room


# S3-04（DS-24）：文件访问审计（谁、读了哪个文件、何时）。
# 独立模块：不 import Flask、不依赖 app 的任何全局量；坏了也只影响"记不记"，不影响主流程。

# COS 只读预签名（下载码体系）。这个模块是纯标准库实现，缺文件时整体降级为
# 「通道未配置」，不会把服务拖挂。
try:
    import update_cos
except Exception as _e:  # noqa: BLE001
    update_cos = None
    print(f"[WARN] update_cos 模块加载失败，COS 下载通道不可用: {type(_e).__name__}: {_e}")

try:
    from PIL import Image
    HAS_PIL = True
    # 防解压炸弹（P0-2）：单张图片像素数上限 5000 万，超限抛 DecompressionBombError
    Image.MAX_IMAGE_PIXELS = 50_000_000
except ImportError:
    HAS_PIL = False

import sys as _sys
_APP = _sys.modules.get("app")
if _APP is None or not hasattr(_APP, "app"):
    _APP = _sys.modules.get("__main__")
if _APP is None or not hasattr(_APP, "app"):
    raise RuntimeError("realtime 必须由 app.py 导入（依赖 app 模块动态解析）")

@_APP.sio_event("connect")
def on_connect(auth=None):
    """打印机客户端连接 -- 验证 URL 查询参数中的 token"""
    token = _APP._get_printer_token()
    if not token and auth and isinstance(auth, dict):
        token = auth.get("token", "")
    _auth = _APP._authenticate_printer(token)
    if not _auth:
        print(f"[WARN] 打印机客户端认证失败: token 无效")
        emit("auth_fail", {"message": "token 无效"})
        disconnect()
        return False

    # P1-2.3：client_id 来源校验（非空、长度合理），避免脏数据/异常连接污染 printer_clients
    client_id = (request.args.get("client_id", request.sid) or "").strip()
    if not client_id or len(client_id) > 64:
        print(f"[WARN] 打印机客户端连接: client_id 非法，拒绝")
        emit("auth_fail", {"message": "client_id 无效"})
        disconnect()
        return False
    # S1-01：per-device token 只能以自己的 client_id 连接（防止拿到 A 的 token 冒充 B）
    if _auth.get("client_id") and _auth["client_id"] != client_id:
        print(f"[WARN] 打印机客户端连接: token 属于 {_auth['client_id']}，却以 {client_id} 连接，拒绝")
        emit("auth_fail", {"message": "token 与 client_id 不匹配"})
        disconnect()
        return False

    # 设备注册：计算机名随连接参数上报（本地工具 hostname），写入设备注册表（跨重启保留）
    # printer= 可选能力上报（打印队列 / 驱动 / 端口 / 是否自动双面）；老客户端不带则为 None
    device_name = (request.args.get("device_name", "") or "").strip()[:64]
    # 按文件拉取日志的协议版本（V2 才有 request_log_files/request_log_chunk 事件）；
    # 旧客户端不带这个参数，注册表里保持 0，端点据此回「设备端不支持」，不会干等。
    try:
        _log_proto = int((request.args.get("log_proto", "") or 0))
    except (TypeError, ValueError):
        _log_proto = 0
    # 定时打印协议版本（2026-12-07）：新客户端在连接串带 sched_proto=1。
    # 本次连接的值写进 printer_clients（决定推送闸门），历史最大值写进 devices.json。
    _sched_proto = _APP._parse_proto_int(request.args.get("sched_proto", ""))
    _md_engines_reported = _APP._parse_md_engines_report(request.args.get("md_engines"))
    _APP.register_device(client_id, device_name, printer=_APP._printer_probe_from_request(),
                    log_proto=_log_proto if 0 <= _log_proto <= 99 else 0,
                    sched_proto=_sched_proto, md_engines=_md_engines_reported)
    with _APP.printer_clients_lock:
        old = _APP.printer_clients.get(client_id)
        if old and old["sid"] != request.sid:
            # 同一 client_id 重复连接：优雅替换（旧连接断线回滚会按 sid 反查兜底），记录警告
            print(f"[WARN] 打印机客户端 {client_id} 重复连接（旧 sid={old['sid']}），已替换为新连接")
        _APP.printer_clients[client_id] = {
            "sid": request.sid,
            "heartbeat": datetime.now(),
            "connected_at": datetime.now(),
            "sched_proto": _sched_proto,
        }
    join_room(client_id)
    _APP._sid_to_client[request.sid] = client_id   # S1-07：on_ping 的 O(1) 映射
    # 2026-12：启动/重连时在**建连那一刻**原子写入暂停接单/仅转换模式（query 参数），
    # 避免「刚连上还没上报暂停，积压的无障碍单被瞬间推下来」的启动竞态。
    # 放在 printer_clients 登记之后：恢复接单触发的即时派单能看到本连接。
    _mode_q = _APP._extract_mode_fields(request.args)
    if _mode_q:
        _APP._update_printer_mode(client_id, _mode_q)
    # 攒批「离线期望」：新会话允许自动重试一次（上一次会话里设备忙拒绝过的那条）
    with _APP._stack_intent_lock:
        _APP._stack_intent_dispatched.pop(client_id, None)
    print(f"[LINK] 打印机客户端已连接: {client_id}")

    # 上线即同步接单状态（本机是否接管 / 当前接管者是谁），供设备端 UI 与自动续接单判断
    try:
        _APP.socketio.emit("printer_state", _APP._printer_state_payload(client_id), to=request.sid)
    except Exception as e:
        print(f"  [CLAIM] 推送接单状态失败: {e}")

    # 打印机上线后，重推之前因离线而未能送达的页数分析请求
    # LEFT JOIN 覆盖两类待分析文件：
    #   ① 未关联任何订单的上传文件（"上传界面还在"，订单未提交）→ of.id IS NULL
    #   ② 属于活跃任务的文件（queued/printing/accepted）
    # 已取消/打回/完成的订单文件不再分析；page_count_verified=1 后自然不再命中。
    try:
        conn = _APP.get_db()
        pending = _APP._pending_page_analysis_rows(conn)
        conn.close()
        pushed = 0
        for row in pending:
            fname = row["original_name"] or ""
            ext = os.path.splitext(fname)[1].lower()
            if ext in (".doc", ".docx", ".wps", ".rtf", ".xls", ".xlsx", ".et",
                       ".ppt", ".pptx") or _APP._is_md_ext(ext):
                # 刚上线的这台优先分析自己的待分析文件（它才是这些订单的接管设备）
                if _APP.request_page_analysis(row["id"], fname, prefer_client=client_id):
                    pushed += 1
        if pushed > 0:
            print(f"  [PAGE] 打印机上线后重推 {pushed} 个待分析文档（含未提交订单的上传文件）")
    except Exception as e:
        print(f"  [PAGE] 重推待分析文档时出错: {e}")

    # 打印机上线后，同步当前缓存保留策略（离线期间可能已变更）
    try:
        cfg = _APP.load_retention_config()
        _APP.socketio.emit("storage_config_updated", {
            "retention_days": cfg.get("days", 7),
            "retention_hours": cfg.get("hours", 0),
        }, to=request.sid)
        print(f"  [CACHE] 已同步保留策略到 {client_id}: {cfg.get('days', 7)}天{cfg.get('hours', 0)}小时")
    except Exception as e:
        print(f"  [CACHE] 同步保留策略失败: {e}")


@_APP.sio_event("disconnect")
def on_disconnect(reason=None):
    """打印机客户端断开 — 立即回滚其名下所有 printing 任务为 queued

    🔴-2：同一 client_id 快速重连（sid A → B）后，旧连接 A 的 disconnect 不得影响
    B。判据是本连接是否仍是 printer_clients 中该 client_id 的当前 sid（连接时按
    sid 替换，见 on_connect:2761-2770）。若已被替换则**整体跳过回滚与注销**：
    回滚 SQL 只按 operator_client 过滤，而 operator_client 存的就是 client_id，
    无法区分 A/B 两条连接 ⇒ 旧连接断开会把 B 正在打印的任务误翻回 queued
    （随后 30 秒照常推送 ⇒ 重复打印），并把 B 的注册记录一并删掉。
    """
    client_id = request.args.get("client_id")
    sid = request.sid
    _APP._sid_to_client.pop(sid, None)   # S1-07：清掉 on_ping 的 sid→client 映射

    # 先判定本连接是否已被同 client_id 的新连接取代
    replaced = False
    with _APP.printer_clients_lock:
        if client_id and client_id in _APP.printer_clients:
            if _APP.printer_clients[client_id]["sid"] != sid:
                replaced = True
        elif not client_id:
            # disconnect 事件可能不带查询参数 → 按 sid 反查兜底（原逻辑位置）
            for _cid, info in _APP.printer_clients.items():
                if info["sid"] == sid:
                    client_id = _cid
                    break

    if replaced:
        # 旧连接：不碰注册表（B 才是当前连接）、不回滚任何任务
        print(f"[LINK] 打印机客户端旧连接断开（已被同 client_id 的新连接取代）: {client_id}")
        return

    if client_id:
        with _APP.db_lock:
            conn = _APP.get_db_conn()
            try:
                # 查找该客户端名下所有 printing 子任务 → 回滚为 queued
                rows = conn.execute(
                    "SELECT id, order_id FROM order_files WHERE status = 'printing' AND operator_client = ?",
                    (client_id,)
                ).fetchall()
                if rows:
                    ids = [str(r["id"]) for r in rows]
                    placeholders = ",".join("?" for _ in rows)
                    # P0-1.4：回退 queued 时同时清空 locked_at，防止旧锁定时间被孤儿回收误判
                    conn.execute(
                        f"UPDATE order_files SET status = 'queued', operator_client = '', locked_at = '' WHERE id IN ({placeholders}) AND status = 'printing'",
                        ids
                    )
                    for r in rows:
                        _APP.refresh_order_status(conn, r["order_id"])
                    print(f"[RECOVER] 客户端 {client_id} 断开，已回滚 {len(rows)} 个任务")

                # 预约单：文件下载中的子任务回退 scheduled（文件未接收完，可重新下发）
                dl_rows = conn.execute(
                    "SELECT id, order_id FROM order_files WHERE status = 'downloading' AND operator_client = ?",
                    (client_id,)
                ).fetchall()
                if dl_rows:
                    dl_ids = [str(r["id"]) for r in dl_rows]
                    dl_placeholders = ",".join("?" for _ in dl_rows)
                    conn.execute(
                        f"UPDATE order_files SET status = 'scheduled', operator_client = '', locked_at = '' WHERE id IN ({dl_placeholders}) AND status = 'downloading'",
                        dl_ids
                    )
                    for r in dl_rows:
                        _APP.refresh_order_status(conn, r["order_id"])
                    print(f"[RECOVER] 客户端 {client_id} 断开，{len(dl_rows)} 个下载中子任务回退 scheduled")

                # 已接受但未打印的任务：标记为"断线未知"
                accepted_rows = conn.execute(
                    "SELECT id, order_id FROM order_files WHERE status = 'accepted' AND operator_client = ?",
                    (client_id,)
                ).fetchall()
                if accepted_rows:
                    a_ids = [str(r["id"]) for r in accepted_rows]
                    a_placeholders = ",".join("?" for _ in accepted_rows)
                    conn.execute(
                        f"UPDATE order_files SET status = 'offline_unknown' WHERE id IN ({a_placeholders}) AND status = 'accepted'",
                        a_ids
                    )
                    for r in accepted_rows:
                        _APP.refresh_order_status(conn, r["order_id"])
                    print(f"[RECOVER] 客户端 {client_id} 断开，{len(accepted_rows)} 个已接受任务标记为断线未知")

                conn.commit()
            except Exception:
                conn.rollback()
                raise
            finally:
                conn.close()

    # 清理客户端注册信息（🔴-2：只注销"属于本连接"的那条记录）
    with _APP.printer_clients_lock:
        if client_id and client_id in _APP.printer_clients:
            if _APP.printer_clients[client_id]["sid"] == sid:
                del _APP.printer_clients[client_id]
            # sid 不匹配 ⇒ 已被新连接取代，保留新连接（replaced 分支已提前 return，
            # 此处守卫用于防止将来 on_connect 的替换逻辑变更后退化）
        else:
            # 兜底：通过 sid 反向查找（client_id 可能不在 request.args 中）
            for cid, info in list(_APP.printer_clients.items()):
                if info["sid"] == sid:
                    del _APP.printer_clients[cid]
                    break
    # 更新设备最后在线时间（注册表保留离线记录，供收支清算「授权」页展示）
    if client_id:
        devices = _APP.load_devices()
        if client_id in devices:
            devices[client_id]["last_seen"] = datetime.now().strftime("%Y-%m-%d %H:%M:%S")
            _APP.save_devices(devices)
    print(f"[LINK] 打印机客户端已断开: {client_id or request.sid}")


@_APP.sio_event("ping")
def on_ping(data=None):
    """心跳 -- 更新最后心跳时间。

    S1-07：改成 O(1)（原实现每次 ping 都遍历全部 printer_clients；设备数一多、
    ping 一密就是 O(n²) 的 CPU 放大面）。映射在 connect 建立、disconnect 删除。
    """
    cid = _APP._sid_to_client.get(request.sid)
    if cid:
        with _APP.printer_clients_lock:
            info = _APP.printer_clients.get(cid)
            if info and info.get("sid") == request.sid:
                info["heartbeat"] = datetime.now()
        # 2026-12：心跳顺带刷新设备可用 Markdown 引擎（只有变化才写盘）
        if isinstance(data, dict) and data.get("md_engines") is not None:
            _parsed = _APP._parse_md_engines_report(data.get("md_engines"))
            if _parsed is not None:
                devices = _APP.load_devices()
                entry = devices.get(cid)
                if isinstance(entry, dict) and entry.get("md_engines") != _parsed:
                    entry["md_engines"] = _parsed
                    devices[cid] = entry
                    _APP.save_devices(devices)
    emit("pong")


def _subtask_ownership(task_id, client_id, conn=None):
    """🔴-D3 子任务归属判定（全部打印机事件的唯一判据）。

    返回 (ok, info)：info 含 order_id / status / owner / basis，供调用方打精确日志。

    规则（**fail-closed**）：
      ① 有当前领取者（operator_client 非空）→ 必须与来源连接一致；
      ② 无当前领取者 → 用 last_operator_client（**回滚/孤儿回收都不清空**）兜底 ——
         它覆盖真实且常见的路径：设备打印到一半断线（任务被回滚成 queued 且
         operator_client 被清空），设备恢复后从离线队列补报 print_success；
      ③ 两条都没有（从未领取过）⇒ 归属不可确定，**拒绝**。
         修前这里是"放行"，于是任意持全局 printer token 的设备猜个自增 id 就能改写
         别人的任务（标成功/判失败/抢占/冻结/续命）。

    为什么不用 pushed_tasks 兜底：它是内存计时器，ACCEPT_WAIT_TIMEOUT 之后条目即被删，
    而离线补报可能远晚于它 —— 用它会拒掉合法补报（重复打印）。
    """
    q = ("SELECT order_id, status, operator_client, last_operator_client"
         " FROM order_files WHERE id = ?")
    if conn is not None:
        row = conn.execute(q, (task_id,)).fetchone()
    else:
        c = _APP.get_db()
        try:
            row = c.execute(q, (task_id,)).fetchone()
        finally:
            c.close()
    if not row:
        return False, {"order_id": None, "status": "", "owner": "", "basis": "任务不存在"}
    claimed = (row["operator_client"] or "").strip()
    last = (row["last_operator_client"] or "").strip()
    if claimed:
        ok, owner, basis = (claimed == client_id), claimed, "当前领取者"
    elif last:
        ok, owner, basis = (last == client_id), last, "上次领取者"
    else:
        ok, owner, basis = False, "", "无归属记录"
    return ok, {"order_id": row["order_id"], "status": row["status"],
                "owner": owner, "basis": basis}


def _event_task_ids(data, event_name):
    """S0-04：SocketIO 事件的 task_ids 统一清洗。

    返回 int 列表；`None` 表示"丢弃本事件"（非法 / 超上限）。原实现在 1 MB 事件里塞
    5 万个 id 时会逐个 SELECT + 逐个改状态（事件线程被占死），现在上限 100 条。"""
    if not isinstance(data, dict):
        print(f"  [WARN] {event_name} 收到非 dict 载荷，已忽略")
        return None
    task_ids = data.get("task_ids") or data.get("task_id")
    if isinstance(task_ids, int):
        task_ids = [task_ids]
    if not task_ids:
        return None
    if not isinstance(task_ids, (list, tuple)):
        print(f"  [WARN] {event_name} 收到非法 task_ids 类型，已忽略")
        return None
    if len(task_ids) > _APP.MAX_EVENT_TASK_IDS:
        print(f"  [WARN] {event_name} task_ids 数量 {len(task_ids)} 超过上限 "
              f"{_APP.MAX_EVENT_TASK_IDS}，已整条丢弃")
        return None
    try:
        return [int(t) for t in task_ids]
    except (ValueError, TypeError):
        print(f"  [WARN] {event_name} 收到非法 task_ids 元素，已忽略")
        return None


def _get_event_client_id():
    """事件来源校验（P1-2）：用当前连接的 request.sid 反查 printer_clients 中的 client_id，
    查不到（连接未注册/伪造 sid）返回 None。"""
    return _APP._find_client_id_by_sid(request.sid)


@_APP.sio_event("print_success")
def on_print_success(data):
    """打印成功 -- 更新子任务状态为 sent，并聚合父订单状态"""
    task_id = data.get("task_id")
    if not task_id:
        return

    try:
        task_id = int(task_id)
    except (ValueError, TypeError):
        print(f"  [WARN] print_success 收到非法 task_id: {task_id!r}，已忽略")
        return

    # 来源校验（P1-2）：仅该任务的领取客户端可回报成功
    client_id = _APP._get_event_client_id()
    if not client_id:
        print(f"  [WARN] print_success 来自未注册连接（sid={request.sid}），已忽略")
        return

    # 来源校验（P1-2 + 🔴-D3）：仅该任务的归属设备可回报成功。
    # 修前写法是 `if row and row["operator_client"] and row["operator_client"] != client_id`
    # —— operator_client 被断线回滚清空后**完全放行**，任何注册设备都能把别人的任务标 sent。
    conn = _APP.get_db()
    row = conn.execute(
        "SELECT order_id, operator_client, file_id, file_name FROM order_files WHERE id = ?", (task_id,)
    ).fetchone()
    ok, own = _APP._subtask_ownership(task_id, client_id, conn=conn)
    if not ok:
        print(f"  [WARN] print_success 子任务 #{task_id} 归属校验不过"
              f"（{own['basis']}={own['owner'] or '<空>'}，来源 {client_id}），已拒绝")
        conn.close()
        return
    # 回报前的状态：用于事后如实日志（failed / 三终态被覆盖时各说清原因）。
    prev_status = (own.get("status") or "").strip()

    # P1-5：状态集加入 queued（断线回滚闭环：回滚后客户端回报成功也能收敛为 sent）；
    # P0-1.4：完成时清空 locked_at
    # 2026-09：状态集加入 failed —— check_printing_timeout 的 3 分钟反馈窗口对缺纸/卡纸这类
    # 物理中断太短，任务被误判 failed 后，迟到的成功回报原本被白名单挡掉（静默丢弃，订单永久失败）。
    # 2026-10-18（用户口径）：**设备是这张单的最终裁决者** —— canceled/abandoned/rejected 也放行。
    # 场景：订正/取消发生在设备离线期间，这台机照旧把纸打了出来并如实回报成功；纸确实出来了，
    # 账就该算（人工订正只保证"云端不再主动让它打印"，不否定设备已出纸的事实）。
    # 反过来说：设备**没**打出来时根本不会有成功回报，所以这条放行不会凭空把取消单算成收益。
    # reject_reason：凡是从"失败/超时/打回/取消/放弃"翻成 sent 都要清掉（旧文案会误导以为这单没成）。
    conn.execute(
        "UPDATE order_files SET reject_reason = '' WHERE id = ?"
        " AND status IN ('failed', 'timeout', 'rejected', 'canceled', 'abandoned')",
        (task_id,),
    )
    conn.execute(
        "UPDATE order_files SET status = 'sent', locked_at = '' WHERE id = ? AND status IN ('printing', 'accepted', 'offline_unknown', 'waiting', 'downloading', 'queued', 'failed', 'timeout', 'canceled', 'abandoned', 'rejected')",
        (task_id,),
    )
    # 获取父订单 ID 并刷新聚合状态
    if row:
        # 2026-11：设备把「失败/超时/取消/放弃/打回」翻成 sent 时（救回），订单级的人工订正
        # 留痕也一并清掉 —— 这单已由设备最终裁决，再显示"由 XX 订正为失败"会误导用户与结算。
        # 只在这几种"救回"场景清；人工订正成 sent 的记录不会被一次迟到的成功回报抹掉。
        if (prev_status in ("failed", _APP.TIMEOUT_STATUS)
                or prev_status in _APP.NO_LONGER_PRINTABLE_STATUSES):
            conn.execute(
                "UPDATE orders SET manual_status_by = '', manual_status_at = '' WHERE id = ?",
                (row["order_id"],),
            )
        _APP.refresh_order_status(conn, row["order_id"])
        # 归属标记：本地打印工具回报成功时附带操作管理员姓名（订单号右侧下拉选择）。
        # 云端订单为顾客订单（is_admin_print 保持 0），仅盖章 owner_name；
        # 若客户端显式上报 is_admin_print 则一并写入。
        owner_name = (data.get("owner_name") or "").strip()
        admin_print = data.get("is_admin_print")
        if owner_name or admin_print is not None:
            if owner_name and admin_print is not None:
                conn.execute(
                    "UPDATE orders SET owner_name = ?, is_admin_print = ? WHERE id = ?",
                    (owner_name, 1 if admin_print else 0, row["order_id"]),
                )
            elif owner_name:
                conn.execute(
                    "UPDATE orders SET owner_name = ? WHERE id = ?",
                    (owner_name, row["order_id"]),
                )
    # 覆盖率（2026-12-02 墨量计划）：与状态更新同一事务落明细。设备离线/旧客户端不带
    # coverage 字段 ⇒ 静默跳过（绝不能因为它少一个字段就让成功回报失败）。
    try:
        _cov_payload = data.get("coverage")
        if row and _cov_payload:
            _APP._record_coverage(conn, row["order_id"], task_id,
                             _APP._coverage_key(row["file_name"]), _cov_payload)
    except Exception as _cov_err:      # noqa: BLE001 —— 覆盖率是旁路，绝不阻断回执
        print(f"  [WARN] 记录覆盖率失败（已忽略）: {_cov_err}")
    conn.commit()
    conn.close()

    if prev_status in _APP.NO_LONGER_PRINTABLE_STATUSES:
        # 设备最终裁决（2026-10-18 用户口径）：这台机真把纸打出来了，人工订正不否定这个事实 ⇒
        # 记 sent（进收益）。留一行日志，便于事后核对"账面与人工订正不一致"的原因。
        print(f"  [FIX] print_success 子任务 #{task_id}: 设备成功回报覆盖云端终态 "
              f"{prev_status} → sent（设备是最终裁决者）")
    elif prev_status == "failed":
        # 2026-09 的既有决定：3 分钟反馈超时把任务误判 failed 后，迟到的成功回报就是
        # 「纸确实出来了」的证据 ⇒ 救回 sent。人工订正为 failed 的订单同样适用，别加拦截。
        print(f"  [FIX] print_success 子任务 #{task_id} 由 failed 救回 sent（迟到的成功回报）")
    elif prev_status == _APP.TIMEOUT_STATUS:
        # 2026-11：超时（timeout）与 failed 同口径 —— 迟到的成功回报照样救回 sent，
        # 因为 timeout 的本意是"结果未知"，而不是"确定没打出来"。
        print(f"  [FIX] print_success 子任务 #{task_id} 由 timeout 救回 sent（迟到的成功回报）")

    with _APP.pushed_tasks_lock:
        _APP.pushed_tasks.pop(task_id, None)

    # 同步本地回报的实际打印配置（份数/双面/范围/页数）并重算价格
    _APP._sync_subtask_config(task_id, data.get("copies"), data.get("duplex"),
                         data.get("page_range"), data.get("page_count"))
    if row and row["file_id"]:
        _APP._purge_file_after_print(row["file_id"])

    print(f"  [OK] 子任务 #{task_id}: 客户端确认打印成功")
    # 🔴-D20：回执。python-socketio 的 emit 是"塞进缓冲就返回"，链路半开（后端重启/代理抖动）
    # 时客户端既收不到异常也收不到回应 ⇒ 它以为报上去了，3 分钟后 check_printing_timeout
    # 把这一单判 failed，纸却已经被顾客拿走。回一个 ack，客户端 15 秒收不到就转离线队列重放。
    emit("print_success_ack", {"task_id": task_id})


@_APP.sio_event("print_fail")
def on_print_fail(data):
    """打印失败 -- 更新子任务状态为 failed，并聚合父订单状态"""
    task_id = data.get("task_id")
    error = data.get("error", "未知错误")

    if not task_id:
        return

    try:
        task_id = int(task_id)
    except (ValueError, TypeError):
        print(f"  [WARN] print_fail 收到非法 task_id: {task_id!r}，已忽略")
        return

    # 来源校验（P1-2）：仅该任务的领取客户端可回报失败
    client_id = _APP._get_event_client_id()
    if not client_id:
        print(f"  [WARN] print_fail 来自未注册连接（sid={request.sid}），已忽略")
        return

    print(f"  [FAIL] 子任务 #{task_id}: 客户端上报打印失败 ({error})")
    conn = _APP.get_db()
    row = conn.execute(
        "SELECT order_id, operator_client FROM order_files WHERE id = ?", (task_id,)
    ).fetchone()
    # 来源校验（🔴-D3）：同 print_success，统一走 _subtask_ownership（空领取者不再放行）
    ok, own = _APP._subtask_ownership(task_id, client_id, conn=conn)
    if not ok:
        print(f"  [WARN] print_fail 子任务 #{task_id} 归属校验不过"
              f"（{own['basis']}={own['owner'] or '<空>'}，来源 {client_id}），已拒绝")
        conn.close()
        return
    # P1-5：禁止 sent → failed 降级（已完成的任务不能被迟到的失败回报改状态）；
    # 同时排除 canceled——用户已取消的任务不能被迟到的失败回报覆盖成 failed
    #（否则取消正在打印的订单时，本地工具对剩余任务回报的"已取消"失败会把 canceled
    #  覆盖成 failed，父订单显示"打印失败"）。
    # 与 print_success **刻意不对称**（2026-10-18 用户口径）：成功回报 = 「纸出来了」，设备说了算，
    # 连人工终态都能覆盖成 sent；失败回报不带来收益，且终态里的 canceled/abandoned/rejected 被覆盖成
    # failed 只会把「已取消」标签弄丢 —— 最典型的来源是「取消正在打印的订单」时本地工具对剩余任务
    # 回报的"已取消"失败（那是同一次取消的副产物，不是设备独立打的标记）。所以白名单只放
    # 分发/领取过程中的工作状态 + sent 排除（禁止 sent → failed 降级）。
    # 这边不含 failed 的原因是重复写入只会白白覆盖 reject_reason。
    # 失败原因写入 reject_reason（移动端订单详情/收支结算可展示）
    cur = conn.execute(
        "UPDATE order_files SET status = 'failed', locked_at = '', reject_reason = ? WHERE id = ?"
        " AND status IN ('printing', 'accepted', 'offline_unknown', 'waiting', 'downloading', 'queued')",
        (("打印失败: " + str(error))[:200], task_id),
    )
    # 获取父订单 ID 并刷新聚合状态
    if row:
        _APP.refresh_order_status(conn, row["order_id"])
    conn.commit()
    conn.close()

    if (cur.rowcount or 0) == 0:
        # 白名单挡下（已 sent / canceled·abandoned·rejected 终态 / 本就 failed）：状态该保持不动，
        # 但旧写法只在上方打一句「标记为失败」就完事，与实际未改动矛盾 —— 留一行如实日志。
        print(f"  [WARN] print_fail 子任务 #{task_id} 当前状态为 {own.get('status') or ''}"
              f"（不在可改白名单），迟到失败回报已忽略")
    else:
        print(f"  [FAIL] 子任务 #{task_id}: 状态已置为 failed")

    with _APP.pushed_tasks_lock:
        _APP.pushed_tasks.pop(task_id, None)

    # 🔴-D20：与 print_success 同口径 —— 回执让客户端知道"云端真的处理了这次失败回报"，
    # 15 秒收不到就转离线队列重放（半开链路下 emit 不会抛异常）。
    emit("print_fail_ack", {"task_id": task_id})


def _find_client_id_by_sid(sid):
    """根据 SocketIO sid 反查 client_id（断线处理同款逻辑）"""
    with _APP.printer_clients_lock:
        for cid, info in _APP.printer_clients.items():
            if info["sid"] == sid:
                return cid
    return None


def _all_subtasks_ready(conn, order_id):
    """该预约订单的所有子任务是否已全部就绪（waiting/sent 等，无 downloading/scheduled/failed）"""
    rows = conn.execute(
        "SELECT status FROM order_files WHERE order_id = ?", (order_id,)
    ).fetchall()
    if not rows:
        return False
    return all(r["status"] in ("waiting", "sent", "accepted", "offline_unknown") for r in rows)


@_APP.sio_event("file_ready")
def on_file_ready(data):
    """预约单阶段①文件下载完成：downloading → waiting。
    若该订单之前被冻结（到点文件未就绪），且本任务补齐后全部就绪 → 解除冻结，
    重设 scheduled_at = now + 30s 缓冲，并向本地发 start_print 让其按新目标倒计时/打印。"""
    task_ids = _APP._event_task_ids(data, "file_ready")
    if task_ids is None:
        return
    order_id = data.get("order_id")

    # 来源校验（P1-2）：仅领取该下载任务的客户端可回报就绪
    client_id = _APP._get_event_client_id()
    if not client_id:
        print(f"  [WARN] file_ready 来自未注册连接（sid={request.sid}），已忽略")
        return

    resume_target = None
    with _APP.db_lock:
        conn = _APP.get_db_conn()
        try:
            conn.execute("BEGIN IMMEDIATE")
            for tid in task_ids:
                # 来源校验（🔴-D3）：统一归属判定（空领取者不再放行）
                ok, own = _APP._subtask_ownership(tid, client_id, conn=conn)
                if not ok:
                    print(f"  [WARN] file_ready 子任务 #{tid} 归属校验不过"
                          f"（{own['basis']}={own['owner'] or '<空>'}，来源 {client_id}），跳过")
                    continue
                row = conn.execute(
                    "SELECT order_id FROM order_files WHERE id = ? AND status = 'downloading'", (tid,)
                ).fetchone()
                if not row:
                    continue
                # 父订单已取消 → 迟到的下载完成不恢复为 waiting，直接保持 canceled（防已取消订单复活）
                o = conn.execute(
                    "SELECT status FROM orders WHERE id = ?", (row["order_id"],)
                ).fetchone()
                if o and o["status"] == "canceled":
                    print(f"  [SKIP] file_ready 子任务 #{tid}: 父订单已取消，保持 canceled")
                    continue
                conn.execute(
                    "UPDATE order_files SET status = 'waiting' WHERE id = ? AND status = 'downloading'",
                    (tid,),
                )
                _APP.refresh_order_status(conn, row["order_id"])
            if order_id:
                o = conn.execute(
                    "SELECT schedule_mode, schedule_frozen FROM orders WHERE id = ?", (order_id,)
                ).fetchone()
                if o and o["schedule_mode"] != "now" and o["schedule_frozen"] and _APP._all_subtasks_ready(conn, order_id):
                    new_target = datetime.now() + timedelta(seconds=30)
                    new_target_str = new_target.strftime("%Y-%m-%d %H:%M:%S")
                    conn.execute(
                        "UPDATE orders SET schedule_frozen = 0, schedule_frozen_at = '',"
                        " scheduled_at = ? WHERE id = ?",
                        (new_target_str, order_id),
                    )
                    resume_target = new_target_str
                    print(f"  [RESUME] 订单 #{order_id} 冻结解除，重设 {new_target_str}")
            conn.commit()
        except Exception:
            conn.rollback()
            raise
        finally:
            conn.close()

    if resume_target and order_id:
        emit("start_print", {"order_id": order_id, "task_ids": task_ids,
                             "scheduled_at": resume_target,
                             "scheduled_ts": _APP._iso_to_ts(resume_target)})
    print(f"  [READY] 预约单文件就绪: {task_ids}")


@_APP.sio_event("download_delayed")
def on_download_delayed(data):
    """预约单到点文件未就绪 → 冻结订单（暂停倒计时）。
    本地文件补齐后会重新发 file_ready，届时解除冻结并重设目标。"""
    task_ids = data.get("task_ids") or data.get("task_id")
    if isinstance(task_ids, int):
        task_ids = [task_ids]
    order_id = data.get("order_id")
    if not order_id:
        return

    # 来源校验（P1-2）：冻结操作必须来自该订单下载中任务的领取客户端
    client_id = _APP._get_event_client_id()
    if not client_id:
        print(f"  [WARN] download_delayed 来自未注册连接（sid={request.sid}），已忽略")
        return
    conn_chk = _APP.get_db()
    chk_rows = conn_chk.execute(
        "SELECT id FROM order_files WHERE order_id = ? AND status = 'downloading'",
        (order_id,),
    ).fetchall()
    # 来源校验（🔴-D3）：订单里所有"下载中"的子任务都必须归属本机（任一不符 ⇒ 整体拒绝）；
    # 一条都没有时（例如下载中的任务已被回滚成 scheduled）退到订单维度：本机必须曾经领取过
    # 该订单的某个活跃子任务 —— 否则"从没碰过这个订单的设备"可以随手把它冻结。
    bad_basis = ""
    for _r in chk_rows:
        _ok, _own = _APP._subtask_ownership(_r["id"], client_id, conn=conn_chk)
        if not _ok:
            bad_basis = f"子任务 #{_r['id']} {_own['basis']}={_own['owner'] or '<空>'}"
            break
    if not bad_basis and not chk_rows:
        act_rows = conn_chk.execute(
            "SELECT id FROM order_files WHERE order_id = ?"
            " AND status NOT IN ('sent', 'failed', 'timeout', 'canceled', 'rejected', 'abandoned')",
            (order_id,),
        ).fetchall()
        owned = any(_APP._subtask_ownership(_r["id"], client_id, conn=conn_chk)[0]
                    for _r in act_rows)
        if not act_rows or not owned:
            bad_basis = "订单无可归属的活跃子任务"
    conn_chk.close()
    if bad_basis:
        print(f"  [WARN] download_delayed 订单 #{order_id} 归属校验不过"
              f"（{bad_basis}，来源 {client_id}），已拒绝")
        return

    with _APP.db_lock:
        conn = _APP.get_db_conn()
        try:
            conn.execute("BEGIN IMMEDIATE")
            o = conn.execute(
                "SELECT schedule_mode, status FROM orders WHERE id = ?", (order_id,)
            ).fetchone()
            # 父订单已取消 → 不再冻结（子任务已取消，无需续排）
            if o and o["schedule_mode"] != "now" and o["status"] != "canceled":
                conn.execute(
                    "UPDATE orders SET schedule_frozen = 1, schedule_frozen_at = ?, scheduled_at = ''"
                    " WHERE id = ?",
                    (datetime.now().strftime("%Y-%m-%d %H:%M:%S"), order_id),
                )
            conn.commit()
        except Exception:
            conn.rollback()
            raise
        finally:
            conn.close()
    print(f"  [FREEZE] 订单 #{order_id} 到点文件未就绪，已冻结")
    emit("download_delayed_ack", {"order_id": order_id, "frozen": 1})


@_APP.sio_event("start_printing")
def on_start_printing(data):
    """本地工具开始打印：记录订单实际开始打印的时刻（print_started_at，幂等写入），
    并驱动预约单 waiting/downloading → printing，登记 pushed_tasks
    启用 3 分钟超时兜底（与普通单一致）。断网时本地也可能直接打完后报 print_success，
    那时走 print_success 的 waiting 兼容分支。

    print_started_at 一律取**服务器时钟**（收到本事件的时刻），不接受客户端上报的时间：
    客户端时钟可能不准，且与 created_at（服务器时钟）跨设备相减会得出错误的等待时长。
    等待时长由后端用 calc_wait_seconds() 统一计算后下发 wait_seconds 字段。"""
    task_ids = _APP._event_task_ids(data, "start_printing")
    if task_ids is None:
        return

    # 来源校验（P1-2）：仅领取该预约下载任务的客户端可上报开始打印
    client_id = _APP._get_event_client_id()
    if not client_id:
        print(f"  [WARN] start_printing 来自未注册连接（sid={request.sid}），已忽略")
        return

    with _APP.db_lock:
        conn = _APP.get_db_conn()
        try:
            conn.execute("BEGIN IMMEDIATE")
            now_str = datetime.now().strftime("%Y-%m-%d %H:%M:%S")
            started_at = now_str  # 服务器时钟为唯一权威时间源
            for tid in task_ids:
                # 来源校验（🔴-D3）：统一归属判定（空领取者不再放行，防抢占别人的任务）
                ok, own = _APP._subtask_ownership(tid, client_id, conn=conn)
                if not ok:
                    print(f"  [WARN] start_printing 子任务 #{tid} 归属校验不过"
                          f"（{own['basis']}={own['owner'] or '<空>'}，来源 {client_id}），跳过")
                    continue
                row = conn.execute(
                    "SELECT order_id FROM order_files WHERE id = ?", (tid,)
                ).fetchone()
                if not row:
                    continue
                # 父订单一律不许复活：canceled/abandoned/rejected = 「这单不该再有纸出来」
                # （结算页人工订正成这三种状态后，预约单到点也不该再开始打印）。
                # failed 刻意不在列 —— 它仍可被设备迟到的成功回报救回（见 NO_LONGER_PRINTABLE_STATUSES）。
                o = conn.execute(
                    "SELECT status FROM orders WHERE id = ?", (row["order_id"],)
                ).fetchone()
                if o and o["status"] in _APP.NO_LONGER_PRINTABLE_STATUSES:
                    print(f"  [SKIP] start_printing 子任务 #{tid}: 父订单状态为 {o['status']}，跳过")
                    continue
                # 记录实际开始打印时刻（幂等：仅首次，不覆盖早于本次上报的开始时间）
                conn.execute(
                    "UPDATE orders SET print_started_at = ? WHERE id = ?"
                    " AND (print_started_at IS NULL OR print_started_at = '')",
                    (started_at, row["order_id"]),
                )
                conn.execute(
                    "UPDATE order_files SET status = 'printing', operator_client = ?, locked_at = ?, last_operator_client = ? WHERE id = ? AND status IN ('waiting', 'downloading')",
                    (client_id, now_str, client_id, tid),
                )
                _APP.refresh_order_status(conn, row["order_id"])
            conn.commit()
        except Exception:
            conn.rollback()
            raise
        finally:
            conn.close()

    with _APP.pushed_tasks_lock:
        for tid in task_ids:
            _APP.pushed_tasks[tid] = {"pushed_at": datetime.now(), "client_id": client_id}
    print(f"  [START] 本地工具开始打印: {task_ids}")


@_APP.sio_event("stack_state")
def on_stack_state(data):
    """设备端上报「🖐 攒批模式」状态（2026-10）：连接成功后 + 每次状态/忙闲变化时发一次。

    data: {"mode": true|false|null, "busy": bool, "note": str?, "request_id": str?}
    服务端只镜像；若移动端正有在途的控制请求在等结果，这里顺带唤醒它并带回设备端的执行结果。
    """
    client_id = _APP._get_event_client_id()
    if not client_id:
        print(f"  [WARN] stack_state 来自未注册连接（sid={request.sid}），已忽略")
        return
    payload = data or {}
    mode = _APP._as_bool_or_none(payload.get("mode"))
    busy = bool(payload.get("busy"))
    note = str(payload.get("note") or "")
    _APP._set_stack_state(client_id, mode, busy, note)
    with _APP.printer_stack_state_lock:
        waiter = _APP.printer_stack_waiters.pop(client_id, None)
        if waiter is not None:
            _APP.printer_stack_results[client_id] = {
                "mode": mode, "busy": busy, "note": note,
                "request_id": str(payload.get("request_id") or ""),
            }
    if waiter is not None:
        waiter.set()
    show = "开启" if mode else ("关闭" if mode is False else "未知")
    print(f"  [STACK] {client_id} 攒批模式={show} 忙={busy}" + (f"（{note}）" if note else ""))
    # 离线期望落地：这次上报是设备端刚给的真实状态 ⇒ 现在比对「期望 vs 实际」最可靠
    try:
        _APP._apply_stack_intent_on_online(client_id, sid=request.sid)
    except Exception as e:
        print(f"[stack_intent] {client_id} 上线校验出错（已忽略，不影响状态镜像）: {e}")


@_APP.sio_event("print_keepalive")
def on_print_keepalive(data):
    """打印中保活：刷新仍在打印中的子任务的 locked_at，避免被超时机制误判。

    为什么需要（2026-10，手动双面/攒批模式）：
      · check_printing_timeout 对**已 accept** 的子任务按 locked_at 起算
        PRINT_FEEDBACK_TIMEOUT（3 分钟）判失败 —— 无自动双面器的机型（HP LaserJet 1020）
        一次作业要分两趟 + 人工翻纸，攒批模式下更要把多个订单的第 1 趟先堆起来再统一打
        第 2 趟，从 accept 到 print_success 轻易超过 3 分钟 → 顾客会看到「打印失败」。
      · recover_orphaned_printing_tasks 会把 locked_at 超过 5 分钟的孤儿 printing 任务
        回退 queued 重推 → 正在打印的任务被**重复打印**。
    两者都以 locked_at 为时间基准，所以本地工具在作业进行中每 60 秒发一次本事件把
    locked_at 往后刷即可；作业真正结束（print_success/print_fail）后停止发送，
    超时机制照常兜底（进程崩溃/断线时不再有保活，3 分钟后仍会被判失败，不会永远挂住）。

    data: {task_ids: [id, ...]}；来源必须是持有该子任务的接单设备。
    """
    task_ids = (data or {}).get("task_ids") or (data or {}).get("task_id")
    if isinstance(task_ids, int):
        task_ids = [task_ids]
    if not task_ids:
        return
    try:
        task_ids = [int(t) for t in task_ids]
    except (ValueError, TypeError):
        print(f"  [WARN] print_keepalive 收到非法 task_ids: {task_ids!r}，已忽略")
        return
    client_id = _APP._get_event_client_id()
    if not client_id:
        print(f"  [WARN] print_keepalive 来自未注册连接（sid={request.sid}），已忽略")
        return

    now_str = datetime.now().strftime("%Y-%m-%d %H:%M:%S")
    refreshed = 0
    with _APP.db_lock:
        conn = _APP.get_db_conn()
        try:
            conn.execute("BEGIN IMMEDIATE")
            for tid in task_ids:
                # 来源校验（🔴-D3）：统一归属判定 + 状态守卫（不是本机在打的别替它续命）
                ok, own = _APP._subtask_ownership(tid, client_id, conn=conn)
                if not ok:
                    continue
                if own["status"] not in ("printing", "accepted"):
                    continue  # 已终结（sent/failed/取消）不再保活
                cur = conn.execute(
                    "UPDATE order_files SET locked_at = ? WHERE id = ?"
                    " AND status IN ('printing', 'accepted')",
                    (now_str, tid),
                )
                refreshed += cur.rowcount
            conn.commit()
        except Exception:
            conn.rollback()
            raise
        finally:
            conn.close()
    if refreshed:
        print(f"  [KEEPALIVE] {client_id} 保活 {refreshed} 个子任务（刷新 locked_at）")
    try:
        _APP.socketio.emit("print_keepalive_ack", {"task_ids": task_ids, "refreshed": refreshed},
                      to=request.sid)
    except Exception:
        pass


@_APP.sio_event("page_count_result")
def on_page_count_result(data):
    """本地打印工具回报文件页数分析结果。
    data: {file_id, page_count, orientation, success, md_engine?}"""
    file_id = data.get("file_id", "")
    try:
        page_count = int(data.get("page_count", 0) or 0)
    except (ValueError, TypeError):
        page_count = 0
    orientation = data.get("orientation", "")
    success = data.get("success", True)
    md_engine = _APP.normalize_md_engine(data.get("md_engine"))

    # 来源校验（P1-2 + 🔴-D3）：只有**被请求做这次分析的那台设备**可以回报。
    # 判据取 client_id 而不是 sid：sid 会随重连变化，设备分析到一半断线重连后
    # 仍应能回报（用 sid 会把合法回报挡掉，页数永远停在"分析中"）。
    client_id = _APP._get_event_client_id()
    if not client_id:
        print(f"  [WARN] page_count_result 来自未注册连接（sid={request.sid}），已忽略")
        return

    with _APP._last_page_analysis_push_lock:
        _asked = {}
        if md_engine in _APP.MD_PREVIEW_ENGINES:
            _asked = _APP._analysis_push_sid.get(f"{file_id}|md:{md_engine}") or {}
        if not isinstance(_asked, dict) or not _asked.get("client_id"):
            _asked = _APP._analysis_push_sid.get(file_id) or {}
    _asked_cid = _asked.get("client_id") if isinstance(_asked, dict) else ""
    if not _asked_cid or _asked_cid != client_id:
        print(f"  [WARN] page_count_result 文件 {file_id[:8]}... 的分析请求发给"
              f" {_asked_cid or '<无记录>'}，来源却是 {client_id}，已拒绝")
        return

    if not file_id or page_count <= 0:
        print(f"  [PAGE] page_count_result 无效: file_id={file_id}, pages={page_count}")
        return
    # 🔴-D3：页数上限。页数是**计费输入**（calculate_price × 份数，还会回溯重算父订单总额），
    # 离谱的数值会直接炸掉价格并使回溯重算扫过所有引用该文件的子任务。
    if page_count > _APP.MAX_REPORTED_PAGES:
        print(f"  [PAGE] page_count_result 页数离谱（{page_count} > {_APP.MAX_REPORTED_PAGES}），已拒绝")
        return

    conn = _APP.get_db()
    conn.execute(
        "UPDATE files SET page_count = ?, page_count_verified = 1 WHERE id = ?",
        (page_count, file_id),
    )
    if page_count == 1:
        # 单页文件无法双面：用户在未知页数时可能选了双面 →
        # 强制引用该文件的活跃子任务改为单面，后端显示与价格随之一致
        conn.execute(
            "UPDATE order_files SET duplex = 'off' WHERE file_id = ?"
            " AND status IN ('queued', 'printing', 'accepted', 'waiting', 'downloading')",
            (file_id,),
        )
    # 同步更新 MD5 索引：下次同 MD5 文件上传直接复用页数，无需再次分析
    row = conn.execute("SELECT path, openid, original_name FROM files WHERE id = ?",
                       (file_id,)).fetchone()
    conn.commit()
    conn.close()
    # 2026-12：Markdown 按引擎记分析结果（页数可能随引擎不同；预览 meta 同源落盘）
    try:
        _fname = (row["original_name"] if row is not None else "") or ""
        if _APP._is_md_ext(_fname) and row is not None:
            _src = _APP._resolve_files_path(row["path"])
            if _src and os.path.isfile(_src):
                _mt = str(int(os.path.getmtime(_src)))
                _meng = md_engine if md_engine in _APP.MD_PREVIEW_ENGINES else ""
                _old = _APP._read_preview_meta(file_id, _mt, _meng)
                _APP._write_preview_meta(
                    file_id, _mt, page_count, int(_old.get("rendered") or 0), _meng,
                    page_count=page_count, orientation=orientation)
    except Exception as e:  # noqa: BLE001
        print(f"  [PAGE] 写 Markdown 引擎 meta 失败 {file_id[:8]}...: {e}")
    if row and row["path"] and os.path.exists(row["path"]):
        try:
            file_md5 = _APP.get_file_md5(row["path"])
            md5_index = _APP.load_md5_index()
            _APP._md5_entry_set(md5_index, file_md5, page_count=page_count, page_count_verified=True,
                           openid=row["openid"])
            _APP.save_md5_index(md5_index)
            print(f"  [PAGE] MD5 索引已更新: {file_md5[:8]}... → {page_count} 页")
        except Exception as e:
            print(f"  [WARN] 更新 MD5 页数缓存失败: {e}")
    print(f"  [PAGE] ✓ 本地工具回报: {file_id[:8]}... → {page_count} 页 ({orientation})")

    # 验证使用该文件的所有活跃子任务的页码范围是否超出总页数
    _APP._validate_page_ranges_for_file(file_id, page_count)

    # P2-1（docx 少计费）：页数修正后回溯更新引用该文件的子任务页数与价格、父订单总额
    _APP._recalc_prices_for_file(file_id, page_count)


@_APP.sio_event("device_mode_state")
def on_device_mode_state(data):
    """设备上报「暂停接单 / 仅转换」模式（设备端状态变化时发送；建连 query 已先落一次）。"""
    client_id = _APP._get_event_client_id()
    if not client_id:
        print(f"  [WARN] device_mode_state 来自未注册连接（sid={request.sid}），已忽略")
        return
    if not isinstance(data, dict):
        return
    if not _APP._extract_mode_fields(data):
        return
    _APP._update_printer_mode(client_id, data)


@_APP.sio_event("pause_deferred")
def on_pause_deferred(data):
    """设备暂停接单时把已推给它的在途任务退回排队（本地二次闸门兜竞态）。"""
    client_id = _APP._get_event_client_id()
    if not client_id or not isinstance(data, dict):
        return
    _APP._requeue_paused_tasks(client_id, data.get("task_ids"))


def _requeue_paused_tasks(client_id: str, task_ids) -> int:
    """把推给 client_id、仍停在 printing/downloading 的子任务退回 queued/scheduled。"""
    if not client_id:
        return 0
    ids = []
    for raw in (task_ids if isinstance(task_ids, (list, tuple)) else []):
        try:
            v = int(raw)
            if v > 0 and v not in ids:
                ids.append(v)
        except (TypeError, ValueError):
            continue
    ids = ids[:200]
    if not ids:
        return 0
    requeued = 0
    order_ids = set()
    with _APP.db_lock:
        conn = _APP.get_db_conn()
        try:
            for tid in ids:
                row = conn.execute(
                    "SELECT of.order_id, of.status, o.schedule_mode"
                    " FROM order_files of LEFT JOIN orders o ON of.order_id = o.id"
                    " WHERE of.id = ? AND of.operator_client = ?",
                    (tid, client_id),
                ).fetchone()
                if not row or row["status"] not in ("printing", "downloading"):
                    continue
                new_status = ("scheduled" if (row["status"] == "downloading"
                                              and (row["schedule_mode"] or "now") != "now")
                              else "queued")
                cur = conn.execute(
                    "UPDATE order_files SET status = ?, operator_client = '', locked_at = ''"
                    " WHERE id = ? AND operator_client = ?"
                    " AND status IN ('printing', 'downloading')",
                    (new_status, tid, client_id),
                )
                if cur.rowcount:
                    requeued += 1
                    order_ids.add(row["order_id"])
            for oid in order_ids:
                _APP.refresh_order_status(conn, oid)
            conn.commit()
        except Exception:
            conn.rollback()
            raise
        finally:
            conn.close()
    if requeued:
        with _APP.pushed_tasks_lock:
            for tid in ids:
                st = _APP.pushed_tasks.get(tid)
                if isinstance(st, dict) and st.get("client_id") == client_id:
                    _APP.pushed_tasks.pop(tid, None)
        print(f"  [PAUSE] 设备 {client_id} 暂停接单：已把 {requeued} 个在途任务退回排队")
    return requeued


@_APP.sio_event("page_range_truncated")
def on_page_range_truncated(data):
    """本地打印工具回报：某任务的页码范围被截断。
    data: {task_id, original_range, effective_range, total_pages}"""
    task_id = data.get("task_id")
    original = data.get("original_range", "")
    effective = data.get("effective_range", "")
    total_pages = data.get("total_pages", 0)

    if not task_id:
        return

    try:
        task_id = int(task_id)
    except (ValueError, TypeError):
        print(f"  [WARN] page_range_truncated 收到非法 task_id: {task_id!r}，已忽略")
        return

    # 来源校验（🔴-D3）：本区段此前是唯一**既无来源校验、又无状态守卫、又无长度上限**的
    # 事件处理器 —— 任意注册设备都能把它人的 page_range 改写成任意（超长）字符串，
    # 也就是把 🔴-1 的毒串投进别人的订单记录。三样一起补：
    client_id = _APP._get_event_client_id()
    if not client_id:
        print(f"  [WARN] page_range_truncated 来自未注册连接（sid={request.sid}），已忽略")
        return
    conn = _APP.get_db()
    try:
        ok, own = _APP._subtask_ownership(task_id, client_id, conn=conn)
        if not ok:
            print(f"  [WARN] page_range_truncated 子任务 #{task_id} 归属校验不过"
                  f"（{own['basis']}={own['owner'] or '<空>'}，来源 {client_id}），已拒绝")
            return
        # 状态守卫：已终结/已取消的任务不再接受改写（记录已定，改写只会污染对账）
        if own["status"] in ("canceled", "rejected", "abandoned", "sent"):
            print(f"  [SKIP] page_range_truncated 子任务 #{task_id} 状态为 {own['status']}，不再改写")
            return
        # 长度上限：与同文件 _sync_subtask_config 的写路径同款（那边的 page_range 也是 [:500]）
        original = str(original or "")[:500]
        effective = str(effective or "")[:500]
        print(f"  [TRUNC] 子任务 #{task_id}: 页码范围被截断 {original} → {effective} (总 {total_pages} 页)")
        conn.execute(
            "UPDATE order_files SET page_range_original = ?, page_range_truncated = 1, page_range = ? WHERE id = ?",
            (original, effective, task_id),
        )
        # 2026-11-02：截断多半是「排除末尾空白页」造成的（有效页数变少）⇒ 必须按新页数
        # 重算子任务价格与父订单总额，否则"排除掉的空白页不收钱"这句口径就落不了地。
        _row = conn.execute(
            "SELECT order_id, copies, duplex, page_range, page_count, simplex_pages"
            " FROM order_files WHERE id = ?", (task_id,)
        ).fetchone()
        if _row:
            _pc = max(int(_row["page_count"] or 0), int(total_pages or 0))
            _sim = _APP._row_simplex_pages(_row)
            if _pc > 0 and _sim:
                # 单面页可能整段落在被排掉的尾巴里 ⇒ 收敛到「新页码范围」上再计价
                _keep = (_APP._simplex_page_set(_pc, _sim)
                         & set(_APP._selected_page_list(_pc, _row["page_range"] or "")))
                _sim = _APP._format_page_selection(_keep)
                conn.execute("UPDATE order_files SET simplex_pages = ? WHERE id = ?", (_sim, task_id))
            _eff_pc = _pc if _pc > 0 else 1
            _per_copy = _APP.calculate_price(_eff_pc, _row["duplex"] or "on",
                                        _row["page_range"] or "", simplex_pages=_sim)
            _new_total = round(_per_copy * (_row["copies"] or 1), 2)
            conn.execute("UPDATE order_files SET total_price = ? WHERE id = ?", (_new_total, task_id))
            _oid = _row["order_id"]
            _sub_sum = conn.execute(
                "SELECT COALESCE(SUM(total_price), 0) FROM order_files WHERE order_id = ?", (_oid,)
            ).fetchone()[0]
            _o = conn.execute(
                "SELECT delivery_enabled, delivery_percentage, urgency_price, cover_page, cover_page_price"
                " FROM orders WHERE id = ?", (_oid,)
            ).fetchone()
            if _o:
                _delivery = (round(float(_sub_sum) * (_o["delivery_percentage"] or 0) / 100, 2)
                             if _o["delivery_enabled"] else 0)
                _urgency = float(_o["urgency_price"] or 0)
                _cover = (round(float(_o["cover_page_price"] or 0) * _o["cover_page"], 2)
                          if _o["cover_page"] else 0)
                conn.execute(
                    "UPDATE orders SET total_price = ? WHERE id = ?",
                    (round(float(_sub_sum) + _urgency + _cover + _delivery, 2), _oid),
                )
            conn.commit()
            print(f"  [PRICE] 截断后重算 子任务 #{task_id}: {_new_total} 元（simplex={_sim or '无'}）")
    finally:
        conn.close()


@_APP.sio_event("logs")
def on_device_logs(data):
    """在线设备回报日志（配合 /api/log/collect_all 下发的 request_log 事件）。"""
    client_id = _APP._find_client_id_by_sid(request.sid)
    if not client_id:
        return
    if not isinstance(data, dict):
        return
    # 仅接受本次收集请求（request_id 匹配）的回报，防上一轮迟到的回报串台
    with _APP._collect_logs_lock:
        if data.get("request_id") != _APP._collect_request_id:
            return
        content = str(data.get("content", "") or "")
        _APP._collect_logs[client_id] = content[:_APP._COLLECT_LOG_MAX_BYTES]
        try:
            _APP._collect_cond.notify_all()   # S1-07：唤醒等待中的收集请求（持锁调用）
        except RuntimeError:
            pass


def _log_browse_next_id() -> int:
    """分配一个 browse 请求号（单调递增，防旧回报串台）。"""
    with _APP._log_browse_lock:
        _APP._log_browse_seq += 1
        return _APP._log_browse_seq


def _log_browse_request(client_id: str, event: str, payload: dict,
                        timeout: float = 0) -> dict:
    """向一台在线设备要一次日志数据（列文件 / 读分片）并同步等回合。

    timeout=0 表示用模块默认 `_LOG_BROWSE_WAIT`（验收脚本会把它调小来测超时路径）。

    返回设备回报的 dict（成功时含 files 或 content/next_offset/eof/size）；
    失败时 `{"_error": "..."}` —— 调用方原样转成 `{success: false, message}`，
    不抛异常（旧客户端不收事件，只能靠超时兜底，报「设备端不支持」比 500 有用）。
    """
    timeout = float(timeout) if timeout else _APP._LOG_BROWSE_WAIT
    with _APP.printer_clients_lock:
        info = _APP.printer_clients.get(client_id)
        sid = info["sid"] if info else ""
    if not sid:
        return {"_error": "设备不在线（或刚刚断开），请稍后重试"}
    rid = _APP._log_browse_next_id()
    slot = {"done": False, "data": {}}
    with _APP._log_browse_cond:
        _APP._log_browse_results[rid] = slot
    try:
        body = dict(payload or {})
        body["request_id"] = rid
        try:
            _APP.socketio.emit(event, body, to=sid)
        except Exception as e:
            return {"_error": f"下发失败: {e}"}
        deadline = time.time() + max(0.5, float(timeout))
        with _APP._log_browse_cond:
            while not slot["done"]:
                remain = deadline - time.time()
                if remain <= 0:
                    break
                _APP._log_browse_cond.wait(remain)
            if not slot["done"]:
                proto = 0
                try:
                    proto = int((_APP.load_devices().get(client_id) or {}).get("log_proto") or 0)
                except (TypeError, ValueError):
                    proto = 0
                if proto < _APP._LOG_BROWSE_PROTO:
                    return {"_error": "设备端版本过旧，不支持按文件拉取（请升级到最新版本地工具）"}
                return {"_error": f"设备端 {timeout:.0f} 秒内没有回报（设备忙或网络抖动），请重试"}
            return slot["data"] or {}
    finally:
        with _APP._log_browse_cond:
            _APP._log_browse_results.pop(rid, None)


def _log_browse_deliver(request_id, data: dict) -> bool:
    """把设备回报塞进对应的等待槽（request_id 不匹配的迟到回报直接丢弃）。"""
    try:
        rid = int(request_id)
    except (TypeError, ValueError):
        return False
    with _APP._log_browse_cond:
        slot = _APP._log_browse_results.get(rid)
        if slot is None:
            return False
        slot["data"] = data
        slot["done"] = True
        try:
            _APP._log_browse_cond.notify_all()
        except RuntimeError:
            pass
        return True


@_APP.sio_event("log_files")
def on_device_log_files(data):
    """设备回报日志文件清单（配 /api/log/browse action=list）。"""
    if not _APP._find_client_id_by_sid(request.sid) or not isinstance(data, dict):
        return
    _APP._log_browse_deliver(data.get("request_id"), {
        "files": data.get("files") or [],
        "proto": data.get("proto") or 0,
    })


@_APP.sio_event("log_chunk")
def on_device_log_chunk(data):
    """设备回报一段日志内容（配 /api/log/browse action=read）。"""
    if not _APP._find_client_id_by_sid(request.sid) or not isinstance(data, dict):
        return
    _APP._log_browse_deliver(data.get("request_id"), {
        "name": data.get("name") or "",
        "offset": data.get("offset") or 0,
        "content": data.get("content") or "",
        "next_offset": data.get("next_offset") or 0,
        "eof": bool(data.get("eof")),
        "size": data.get("size") or 0,
        "truncated": bool(data.get("truncated")),
    })


def _notify_clients(event: str, data: dict):
    """向所有活跃的打印机客户端广播事件（如储存配置更新、清空缓存等）。"""
    active = _APP.get_active_clients()
    if not active:
        return
    for client_id in active:
        with _APP.printer_clients_lock:
            info = _APP.printer_clients.get(client_id)
            sid = info["sid"] if info else None
        if sid:
            try:
                _APP.socketio.emit(event, data, to=sid)
            except Exception as e:
                print(f"  [NOTIFY] 推送 {event} 到 {client_id} 失败: {e}")


_EXPORT_NAMES = (
    "_all_subtasks_ready",
    "_event_task_ids",
    "_find_client_id_by_sid",
    "_get_event_client_id",
    "_log_browse_deliver",
    "_log_browse_next_id",
    "_log_browse_request",
    "_notify_clients",
    "_requeue_paused_tasks",
    "_subtask_ownership",
    "on_connect",
    "on_device_log_chunk",
    "on_device_log_files",
    "on_device_logs",
    "on_device_mode_state",
    "on_disconnect",
    "on_download_delayed",
    "on_file_ready",
    "on_page_count_result",
    "on_page_range_truncated",
    "on_pause_deferred",
    "on_ping",
    "on_print_fail",
    "on_print_keepalive",
    "on_print_success",
    "on_stack_state",
    "on_start_printing",
)
