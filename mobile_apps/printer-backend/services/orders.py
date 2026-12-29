# -*- coding: utf-8 -*-
"""订单服务：订单号/幂等去重、状态聚合与超时清理、下单核心 _create_order_core、取消核心、订单视图（B6 自 app.py 迁出，纯搬运）。

2026-12-22 单文件巨石拆分：自 app.py 纯搬运。对外 URL / 响应 / 事务边界不变。
依赖解析：本模块内的函数/类互相直接用名字；对 app.py 仍保留的全局（配置、锁、其他模块函数）
一律通过 ``_APP.<name>`` 在调用时动态读取，保证测试 monkeypatch 与运行时重赋值语义等价。
"""
from __future__ import annotations

import os
import json
import sqlite3
import secrets
import re
from datetime import datetime, timedelta

from flask import jsonify



import sys as _sys
_APP = _sys.modules.get("app")
if _APP is None or not hasattr(_APP, "app"):
    _APP = _sys.modules.get("__main__")
if _APP is None or not hasattr(_APP, "app"):
    raise RuntimeError("services.orders 必须由 app.py 导入（依赖 app 模块动态解析）")

def _find_order_by_client_request_id(openid: str, client_request_id: str,
                                      minutes: "int | None" = 10,
                                      submitted_by_client: "str | None" = None):
    """按幂等键回查既有订单，返回 dict 或 None。

    minutes=None → **不限时间窗**（并发兜底路径用：同一把钥匙刚被别人抢先插入，无论多久都算重复）。
    submitted_by_client：非 None 时只认该提交设备的单（publisher 路径；openid='local' 是所有
    本地设备共用的，不加这一层会让 A 设备按 key 查到 B 设备的单）。
    单独开连接查询（不复用建单事务的连接），因此读到的是**已提交**的对方订单。
    """
    if not openid or not client_request_id:
        return None
    conn = _APP.get_db()
    try:
        where = "openid = ? AND client_request_id = ?"
        args = [openid, client_request_id]
        if submitted_by_client is not None:
            where += " AND submitted_by_client = ?"
            args.append(submitted_by_client)
        if minutes is None:
            row = conn.execute(
                f"""SELECT id, order_number, status, created_at FROM orders
                   WHERE {where}
                   ORDER BY id DESC LIMIT 1""",
                args,
            ).fetchone()
        else:
            row = conn.execute(
                f"""SELECT id, order_number, status, created_at FROM orders
                   WHERE {where} AND created_at > ?
                   ORDER BY id DESC LIMIT 1""",
                args + [(datetime.now() - timedelta(minutes=minutes)).strftime("%Y-%m-%d %H:%M:%S")],
            ).fetchone()
        return dict(row) if row else None
    finally:
        conn.close()


def _duplicate_order_response(dup_row: dict, data: dict, extra: "dict | None" = None):
    """重复提交的统一响应（与正常建单同形；前端靠 is_duplicate 区分，可提示"已提交过"）。

    S2-02：不再回显请求体 `data`（放大面，客户端不读）；`files` 也不回 ——
    重复提交的调用方只需要订单号与状态。
    extra：publisher 路径补 server_ts / scheduled_ts / target_client_id，客户端据此直接进入追踪。"""
    payload = {
        "success": True,
        "is_duplicate": True,
        "message": "检测到重复提交，已返回原订单",
        "order_id": dup_row["id"],
        "order_number": dup_row["order_number"],
    }
    if extra:
        payload.update(extra)
    return jsonify(payload)


def generate_order_number():
    """生成订单号 HN{YYYYMMDD}-{4位当日序号}，线程安全，跨天自动归零。"""
    today = datetime.now().strftime("%Y%m%d")

    with _APP._ORDER_COUNTER_LOCK:
        os.makedirs(_APP.UPLOAD_DIR, exist_ok=True)
        try:
            with open(_APP.ORDER_COUNTER_FILE, "r", encoding="utf-8") as f:
                data = json.load(f)
        except (FileNotFoundError, json.JSONDecodeError):
            data = {"date": today, "counter": 0}

        if data.get("date") != today:
            data = {"date": today, "counter": 0}

        data["counter"] += 1
        counter = data["counter"]

        with open(_APP.ORDER_COUNTER_FILE, "w", encoding="utf-8") as f:
            json.dump(data, f)
            f.flush()
            os.fsync(f.fileno())  # P2-15：写盘并落盘，防断电/崩溃丢失已分配序号

    return f"HN{today}-{counter:04d}"


def aggregate_order_status(conn, order_id):
    """根据 order_files 的状态聚合父订单状态：
    - 全部 sent → sent
    - 全部 rejected → rejected
    - 混合终态：用户主动取消优先 > 超时 > 已完成 > 断线未知 > 已确认 > 被打回 > 打回失败
    - 其余取优先级最高者（printing 优先于 queued；timeout/failed 优先级 9）
    - 无子任务时保持原状态

    2026-11：timeout（超时）是终态但不是 NO_LONGER_PRINTABLE —— 进"混合终态"集合是为了
    让它参与聚合（否则会被当成活跃状态取 max）；与 failed 一样**压过 sent**：一个子任务
    超时、另一个打印完成时，父单显示"超时"（整单并未真正完成，不能给顾客看"已完成"）。
    """
    rows = conn.execute(
        "SELECT status FROM order_files WHERE order_id = ?", (order_id,)
    ).fetchall()
    if not rows:
        return None
    return _APP.aggregate_status_from_statuses([r["status"] for r in rows])


def aggregate_status_from_statuses(statuses):
    """按一组子任务状态算父订单聚合状态（纯函数，无 IO）。

    2026-11-19：从 aggregate_order_status() 抽出来的 —— 结算明细一次要聚合上千个订单，
    原先逐单 `SELECT status FROM order_files WHERE order_id = ?` 是 N+1（实测 1500 次
    0.009 s，数据再长就是几百毫秒）。那边已经有整批 of_rows（含 status），直接喂进来即可，
    语义与逐单查询**完全同一份代码**，不存在第二套口径。
    """
    statuses = list(statuses or [])
    if not statuses:
        return None
    if all(s == "sent" for s in statuses):
        return "sent"
    if all(s == "rejected" for s in statuses):
        return "rejected"
    if all(s in ("sent", "accepted", "offline_unknown", "abandoned", "canceled", "rejected",
                 "timeout") for s in statuses):
        # 混合终态：用户主动取消优先于已完成——
        # 已取消订单即使有部分文件在取消前已打印完成，父订单仍显示"已取消"
        #（否则取消后迟到的 print_success 会把聚合状态刷回 sent，用户看到"已完成"）
        if any(s == "canceled" for s in statuses):
            return "canceled"
        # 超时压过「已完成」：部分超时 + 部分完成 ≠ 整单完成（与 failed 同口径）
        if any(s == "timeout" for s in statuses):
            return "timeout"
        if any(s == "sent" for s in statuses):
            return "sent"
        if any(s == "offline_unknown" for s in statuses):
            return "offline_unknown"
        if any(s == "accepted" for s in statuses):
            return "accepted"
        if any(s == "abandoned" for s in statuses):
            return "abandoned"
        if any(s == "rejected" for s in statuses):
            return "rejected"
        return "canceled"
    # 取优先级最高的非终态
    active = [s for s in statuses if s not in ("sent", "accepted", "offline_unknown",
                                               "abandoned", "canceled", "rejected", "timeout")]
    if not active:
        return "sent"
    return max(active, key=lambda s: _APP._STATUS_PRIORITY.get(s, 0))


def refresh_order_status(conn, order_id):
    """重算并写入父订单的聚合状态，返回新状态（无子任务时返回 None）"""
    new_status = _APP.aggregate_order_status(conn, order_id)
    if new_status:
        conn.execute(
            "UPDATE orders SET status = ? WHERE id = ?", (new_status, order_id)
        )
    return new_status


def order_status_reason(conn, order_id):
    """订单级「为什么没打出来」：取该订单子任务里**第一条非空** reject_reason（无则 ''）。

    为什么要订单级的一个字段：订单详情/结算明细展示的是父订单的状态（聚合值），
    但原因只存在于子任务行上。前端拿到 status='timeout' 却没有任何一句话解释，用户只能猜；
    给一个订单级的 status_reason（子任务级 reject_reason 照旧保留，一个文件一条原因），
    列表页/详情页一行就能显示。多文件订单只取第一条：真要看每个文件的原因，
    前端仍可读 order.files[i].reject_reason。

    2026-11-23（用户口径）：用户自己取消的订单，原因就是「用户取消了该订单」——
    以前子任务没有 reject_reason，前端只能显示兜底文案「该订单未提供具体原因」。
    只有在没有任何真实原因（timeout/文件损坏等）时才补这句，真实原因优先保留。
    """
    row = conn.execute(
        "SELECT reject_reason FROM order_files WHERE order_id = ?"
        " AND reject_reason IS NOT NULL AND TRIM(reject_reason) != ''"
        " ORDER BY id ASC LIMIT 1",
        (order_id,),
    ).fetchone()
    reason = (row["reject_reason"] or "").strip() if row else ""
    if reason:
        return reason
    return _APP.CANCELED_BY_USER_REASON if _APP._order_is_canceled(conn, order_id) else ""


def _order_is_canceled(conn, order_id):
    """订单当前状态是否 canceled（取不到就按否，绝不因查库失败编造原因）。"""
    try:
        row = conn.execute("SELECT status FROM orders WHERE id = ?", (order_id,)).fetchone()
    except Exception:
        return False
    return bool(row) and (row["status"] or "") == "canceled"


def calc_wait_seconds(created_at, print_started_at):
    """计算「下单 → 实际开始打印」的等待秒数（后端权威时钟）。

    created_at（下单时）与 print_started_at（收到 start_printing 时）两端都由服务器写入，
    故差值不存在跨设备时钟漂移；本地工具只发信号、不上报时间，杜绝客户端时钟不准导致
    等待时长失真（甚至为负）的问题。

    返回 int 秒数；任一端缺失、格式异常或结果为负（脏数据）→ None。
    """
    if not created_at or not print_started_at:
        return None
    try:
        t0 = datetime.strptime(str(created_at)[:19], "%Y-%m-%d %H:%M:%S")
        t1 = datetime.strptime(str(print_started_at)[:19], "%Y-%m-%d %H:%M:%S")
    except (ValueError, TypeError):
        return None
    delta = int((t1 - t0).total_seconds())
    return delta if delta >= 0 else None


def expire_stale_queued_orders():
    """防滥用：淘汰排队超过 queued_timeout_hours 的子任务（标记 timeout 并刷新父订单状态）。
    目的：释放被 queued 状态钉住的磁盘文件——cleanup_expired_files 会跳过活跃状态
    （含 queued）引用的文件；若无打印机认领，攻击者可用排队订单让文件永驻服务器。
    超时淘汰后状态变为 timeout（非活跃状态），清理任务即可删除对应文件。
    2026-11：原先标 failed，与"打印失败"混为一谈（探测里看不出是排队过期）；
    改标 timeout 并写 reject_reason，用户/结算看到的是"超时"而不是"失败"。"""
    timeout_hours = _APP._SECURITY["queued_timeout_hours"]
    if timeout_hours <= 0:
        return
    cutoff = datetime.now() - timedelta(hours=timeout_hours)
    cutoff_str = cutoff.strftime("%Y-%m-%d %H:%M:%S")
    with _APP.db_lock:
        conn = _APP.get_db_conn()
        rows = conn.execute(
            "SELECT id, order_id, operator_client FROM order_files"
            " WHERE status = 'queued' AND created_at < ?",
            (cutoff_str,),
        ).fetchall()
        if not rows:
            conn.close()
            return
        # 🟡10：淘汰时要写清「是没人接单，还是设备一直不在线」。
        # 以前一律写「排队超过 N 小时未打印」，用户看到只会以为系统卡了，
        # 实际最常见的根因是那台机器根本没开机 —— 排查方向完全不同。
        try:
            _online_now = set(_APP.get_active_clients() or [])
        except Exception:
            _online_now = set()
        order_ids = set()
        for r in rows:
            _oc = str(r["operator_client"] or "")
            if _oc and _oc not in _online_now:
                _why = f"（目标设备「{_oc}」期间一直不在线）"
            elif _oc and _oc in _online_now:
                _why = f"（目标设备「{_oc}」在线但一直没接这一单）"
            elif not _online_now:
                _why = "（期间没有任何接单设备在线：请检查设备是否开机/登录）"
            else:
                _why = "（当时有设备在线，但没有设备认领这一单）"
            conn.execute(
                "UPDATE order_files SET status = ?, reject_reason = ? WHERE id = ?",
                (_APP.TIMEOUT_STATUS,
                 f"排队超过 {timeout_hours} 小时未打印{_why}，已超时取消", r["id"]),
            )
            order_ids.add(r["order_id"])
        for oid in order_ids:
            _APP.refresh_order_status(conn, oid)
        conn.commit()
        conn.close()
    print(f"[SECURITY] 已淘汰 {len(rows)} 个排队超时子任务（> {timeout_hours} 小时）")


def expire_stale_scheduled_orders():
    """预约单到点后长期没有任何设备把它打出来 ⇒ 超时取消，释放磁盘文件。

    2026-11-10 体检（🔴12）：`expire_stale_queued_orders()` 只扫 queued，而 scheduled / waiting
    出现在 `cleanup_expired_files()` 的 active_statuses 里 —— 于是「预约到点、目标设备永远不出现」
    这一单会无限期把文件钉在服务器上：既不打、也不清理、也不会超时。现场 HN20261110-0005
    就是这类（客户端挂起后状态机已结束，服务端子任务一直 waiting）。

    计时基准：`orders.scheduled_at`（到点之后才开始计时——提前几天下一周后的预约是正常用法，
    绝不能按 created_at 判），为空时退回子任务 `created_at`。阈值沿用
    `security.queued_timeout_hours`，与排队超时同一把尺子。

    口径：只改 scheduled / waiting 两种「还没开始打」的状态；标 `timeout`（不是 failed，
    结算页显示「超时」）+ 写 reject_reason。timeout **不在** NO_LONGER_PRINTABLE_STATUSES，
    所以设备日后真把纸打出来并回报成功时，仍按 on_print_success 白名单救回 sent。
    """
    timeout_hours = _APP._SECURITY["queued_timeout_hours"]
    if timeout_hours <= 0:
        return
    cutoff_str = (datetime.now() - timedelta(hours=timeout_hours)).strftime("%Y-%m-%d %H:%M:%S")
    with _APP.db_lock:
        conn = _APP.get_db_conn()
        rows = conn.execute(
            """SELECT of.id, of.order_id
               FROM order_files of
               JOIN orders o ON of.order_id = o.id
               WHERE of.status IN ('scheduled', 'waiting')
                 AND o.schedule_mode != 'now'
                 AND o.status NOT IN ('canceled', 'abandoned', 'rejected')
                 AND COALESCE(NULLIF(o.scheduled_at, ''), of.created_at) < ?""",
            (cutoff_str,),
        ).fetchall()
        if not rows:
            conn.close()
            return
        order_ids = set()
        for r in rows:
            conn.execute(
                "UPDATE order_files SET status = ?, reject_reason = ? WHERE id = ?",
                (_APP.TIMEOUT_STATUS,
                 f"预约到点后 {timeout_hours} 小时仍未打印（设备未接单），已超时取消",
                 r["id"]),
            )
            order_ids.add(r["order_id"])
        for oid in order_ids:
            _APP.refresh_order_status(conn, oid)
        conn.commit()
        conn.close()
    print(f"[SCHEDULER] 已超时取消 {len(rows)} 个长期未打印的预约子任务（> {timeout_hours} 小时）")


def release_stuck_frozen_orders():
    """冻结的预约单自愈（2026-11-10 体检 🔴13）。

    现场：`on_download_delayed` 把订单置 ``schedule_frozen=1, scheduled_at=''``，而**唯一的解冻点**
    是 `on_file_ready` 里「父单冻结 + 该单所有子任务都就绪」那一段。可只要设备掉线 / 上传失败 /
    这个事件从此不再来，订单就永久冻结：`process_scheduled_orders` 见冻结直接 continue、
    `expire_stale_scheduled_orders` 只扫 scheduled/waiting（downloading 扫不到），
    于是既不打印也不失败，零日志、无入口 —— 顾客只会看到「预约到点了但没打」。

    自愈口径（冻结超过 ``FROZEN_STUCK_TIMEOUT``）：
      * 所有子任务已就绪 ⇒ 直接解冻并重排到 now+30s（等价于迟到的 file_ready），发 start_print；
      * 还有没就绪的 ⇒ 把这几份标 ``timeout`` 并写明原因（**不是 failed**：设备日后真打出来
        仍能被 print_success 救回），然后解冻，让订单有个结论、文件也进入正常清理流程。
    旧数据没有 ``schedule_frozen_at`` ⇒ 退回 ``scheduled_at`` / ``created_at`` 判断，不至于永远漏掉。
    """
    cutoff_str = (datetime.now() - timedelta(seconds=_APP.FROZEN_STUCK_TIMEOUT)).strftime("%Y-%m-%d %H:%M:%S")
    resume = []          # [(order_id, target_str, ready_task_ids)]
    resolved = []        # [(order_id, n_timeout)]
    with _APP.db_lock:
        conn = _APP.get_db_conn()
        try:
            rows = conn.execute(
                """SELECT id, schedule_frozen_at, scheduled_at, created_at
                   FROM orders
                   WHERE COALESCE(schedule_frozen, 0) = 1
                     AND schedule_mode != 'now'
                     AND status NOT IN ('canceled', 'abandoned', 'rejected', 'sent', 'timeout')""",
            ).fetchall()
            if rows:
                conn.execute("BEGIN IMMEDIATE")
            for o in rows:
                oid = o["id"]
                basis = (str(o["schedule_frozen_at"] or "") or str(o["scheduled_at"] or "")
                         or str(o["created_at"] or ""))
                if not basis or basis >= cutoff_str:
                    continue
                if _APP._all_subtasks_ready(conn, oid):
                    target_str = (datetime.now() + timedelta(seconds=30)).strftime("%Y-%m-%d %H:%M:%S")
                    conn.execute(
                        "UPDATE orders SET schedule_frozen = 0, schedule_frozen_at = '',"
                        " scheduled_at = ? WHERE id = ?",
                        (target_str, oid),
                    )
                    ready = [r["id"] for r in conn.execute(
                        "SELECT id FROM order_files WHERE order_id = ? AND status = 'waiting'",
                        (oid,)).fetchall()]
                    resume.append((oid, target_str, ready))
                else:
                    stuck = conn.execute(
                        "SELECT id FROM order_files WHERE order_id = ?"
                        " AND status IN ('scheduled', 'downloading')",
                        (oid,)).fetchall()
                    for r in stuck:
                        conn.execute(
                            "UPDATE order_files SET status = ?, reject_reason = ?, locked_at = ''"
                            " WHERE id = ? AND status IN ('scheduled', 'downloading')",
                            (_APP.TIMEOUT_STATUS,
                             f"预约到点后文件 {_APP.FROZEN_STUCK_TIMEOUT // 60} 分钟内一直没就绪（设备没传上来），"
                             "已超时取消这一份",
                             r["id"]),
                        )
                    conn.execute(
                        "UPDATE orders SET schedule_frozen = 0, schedule_frozen_at = '' WHERE id = ?",
                        (oid,),
                    )
                    _APP.refresh_order_status(conn, oid)
                    resolved.append((oid, len(stuck)))
            conn.commit()
        except Exception:
            conn.rollback()
            raise
        finally:
            conn.close()

    for oid, target_str, ready in resume:
        print(f"[UNFREEZE] 订单 #{oid} 冻结超过 {_APP.FROZEN_STUCK_TIMEOUT // 60} 分钟但文件已就绪，"
              f"解冻并重设 {target_str}")
        if ready:
            try:
                _APP.emit("start_print", {"order_id": oid, "task_ids": ready,
                                     "scheduled_at": target_str,
                                     "scheduled_ts": _APP._iso_to_ts(target_str)})
            except Exception as e:
                print(f"  [WARN] 解冻后发 start_print 失败: {e}")
    for oid, n in resolved:
        print(f"[UNFREEZE] 订单 #{oid} 冻结超过 {_APP.FROZEN_STUCK_TIMEOUT // 60} 分钟、{n} 份文件仍没传上来，"
              f"已标超时并解冻（设备日后真打出来仍可救回 sent）")


def _plan_order_files(conn, files_input, openid, default_duplex, schedule_mode, prices,
                      publisher_client=""):
    """（S2-02）订单子任务的**只读**预计算：页数 / 单价 / 初始状态 / 打回原因。

    ⚠ 只允许在**写事务之外**调用：本函数会读 PDF 数页（磁盘 IO，可能是整份文件解析），
    而 SQLite 的写者锁是全站唯一的 —— 放在写事务里等于把文件 IO 的成本摊到所有写路径上
    （DDoS 报告 A3/R6：1 MB 请求能把写锁占 1.7 s）。submit_order 的写事务里只许
    INSERT/UPDATE，不许出现任何读盘操作。

    返回：计划列表，每项一个 dict（不碰数据库）。抛 OrderRejected 表示整单应被拒 ——
    与"事务内抛异常回滚"的语义一致（400 且一条行都不落），只是现在连事务都还没开。
    """
    plan = []
    for f in files_input:
        f_id = f.get("file_id", "") or ""
        f_name = f.get("file", f.get("file_name", ""))
        # P1-4.4：份数钳制 1-999，非法类型 → 400
        try:
            f_copies = max(1, min(999, int(f.get("copies", 1))))
        except (ValueError, TypeError):
            raise _APP.OrderRejected("份数必须是 1-999 的整数")
        f_page_range = (f.get("page_range", "") or "").strip()
        # 2026-12：每文件 Markdown 转换引擎（非法/缺省 ⇒ "" = 按 auto）
        f_md_engine = _APP.normalize_md_engine(f.get("md_engine"))

        # 计算页数与价格（优先从 files 表缓存读取）
        page_count = 1
        page_count_verified = False
        persist_pages = None          # (page_count, verified)：需要写回 files 表（写事务里做）
        persist_original_name = None  # 展示名自愈：临时名 → 本次提交的真实名（写事务里做）
        if f_id:
            frow = conn.execute(
                "SELECT path, original_name, page_count, page_count_verified, openid,"
                " publisher_client FROM files WHERE id = ?",
                (f_id,),
            ).fetchone()
            if frow:
                # P2-10：文件归属校验（openid 为空 = 迁移前的旧记录，兼容放行）
                if frow["openid"] and frow["openid"] != openid:
                    raise _APP.OrderRejected("文件归属校验失败，无权使用该文件")
                # publisher 路径（2026-12-07）：文件由某台设备上传时，只允许该设备下单；
                # 空 publisher_client = 移动端/历史文件，但内部单（openid='local'）只能引用
                # 本机文件（'local' 是所有本地设备共用的，不做这层校验等于 A 设备能用 B 的文件）。
                if publisher_client:
                    _fpub = frow["publisher_client"] or ""
                    if _fpub and _fpub != publisher_client:
                        raise _APP.OrderRejected("文件归属校验失败，无权使用该文件",
                                            code="FILE_NOT_OWNED", http_status=403)
                    if (frow["openid"] or "") not in ("", "local"):
                        raise _APP.OrderRejected("文件归属校验失败，无权使用该文件",
                                            code="FILE_NOT_OWNED", http_status=403)
                # Markdown：按本单选定的引擎取该引擎的页数（同文件换引擎页数可能不同）
                _md_engine_count = 0
                if f_md_engine and _APP._is_md_ext(frow["original_name"] or f_name):
                    try:
                        _mp = _APP._resolve_files_path(frow["path"])
                        if _mp and os.path.isfile(_mp):
                            _mtok = str(int(os.path.getmtime(_mp)))
                            _meng = f_md_engine if f_md_engine in _APP.MD_PREVIEW_ENGINES else ""
                            _mmeta = _APP._md_engine_meta(f_id, _mtok, _meng)
                            _md_engine_count = int(_mmeta.get("page_count") or 0)
                    except Exception:  # noqa: BLE001
                        _md_engine_count = 0
                cached = frow["page_count"] or 0
                if _md_engine_count > 0:
                    page_count = _md_engine_count
                    page_count_verified = True
                elif cached > 0:
                    page_count = cached
                    page_count_verified = bool(frow["page_count_verified"])
                elif frow["path"] and os.path.exists(frow["path"]):
                    # 缓存未命中，重新计算（PDF 可当场获取；doc/docx 返回 0 = 等本地工具）
                    ext = os.path.splitext(frow["path"])[1].lower().lstrip(".")
                    _computed = _APP.get_file_page_count(frow["path"], ext) or 0
                    if _computed > 0:
                        page_count = _computed
                        page_count_verified = ext not in ("doc", "docx", "wps", "rtf", "xls", "xlsx",
                                                          "et", "ppt", "pptx")
                        persist_pages = (page_count, page_count_verified)
                    else:
                        # 2026-10-17：页数未知时**只对本单按 1 页兜底计价**，绝不把兜底值
                        # 写回 files.page_count —— 补推页数分析的路径以
                        # 「page_count_verified = 0」为前提（见 _pending_page_analysis_rows），
                        # 而历史 bug 正是把 0 写成 1 之后：该文件再也不会被送去分析，
                        # verified 永远 0、价格永久冻在 1 页（少收），前端复制价格永久被拦。
                        page_count = 1
                        page_count_verified = False
                if not f_name:
                    f_name = frow["original_name"]
                # 展示名自愈（2026-10-25）：老客户端上传留下的微信临时名（tmp_<hex>.pdf）
                # 在这份文件第一次以「真实文件名」下单时订正掉 —— 之后 /api/my_files、
                # 下载（Content-Disposition）与页数分析（按扩展名分支）都拿到顾客认得的名字。
                # 只认**同扩展名**的真实名，且只改临时名（别覆盖用户已经正确的名字）。
                _stored_name = (frow["original_name"] or "").strip()
                _submitted = (f_name or "").strip()
                if (_APP.looks_like_temp_upload_name(_stored_name) and _submitted
                        and not _APP.looks_like_temp_upload_name(_submitted)):
                    _new_name = _APP.clean_original_name(_submitted)
                    if _new_name and (os.path.splitext(_new_name)[1].lower()
                                      == os.path.splitext(_stored_name)[1].lower()):
                        persist_original_name = _new_name
            else:
                ext = os.path.splitext(f_name)[1].lower().lstrip(".")
                page_count = _APP.get_file_page_count(None, ext) or 1
        else:
            ext = os.path.splitext(f_name)[1].lower().lstrip(".")
            page_count = _APP.get_file_page_count(None, ext) or 1

        if not f_name:
            f_name = "未知文件"

        # 读取每文件的双面设置（优先 files 数组中的值，其次顶层 duplex）
        f_duplex = f.get("duplex", default_duplex) or "on"

        # 2026-12 收官功能包：颜色模式 / 对照 / 通用每版多页（N-up）
        f_color_mode = _APP.normalize_color_mode(f.get("color_mode"))
        f_collate = _APP.normalize_collate(f.get("collate", 1))
        _nup_ext = os.path.splitext(f_name)[1].lower()
        _nup_allowed = _nup_ext in (".pdf", ".doc", ".docx", ".docm", ".wps", ".rtf", ".odt", ".txt", ".csv", ".md", ".markdown")
        f_pages_per_sheet = _APP.normalize_pages_per_sheet(f.get("pages_per_sheet", 1)) if _nup_allowed else 1
        # N-up 拼版后仅 1 版时触发单页硬闸门（强制单面）
        if f_pages_per_sheet > 1 and page_count_verified and page_count > 0:
            _eff_nup = _APP.nup_page_count(_APP._count_pages_in_range(f_page_range, page_count), f_pages_per_sheet)
            if _eff_nup == 1:
                f_duplex = "off"

        # 「封面单独打印」（2026-11-02 用户需求）：所列页各占一张纸、其余页两页一张纸。
        # 开启每版多页（N-up > 1）时封面单独打印不适用。
        f_simplex_pages = ""
        _simplex_reason = ""
        if f_duplex == "on" and f_pages_per_sheet <= 1:
            f_simplex_pages, _simplex_reason = _APP._simplex_pages_checked(
                f.get("simplex_pages", "") or "", f_page_range, page_count, page_count_verified)
            if _simplex_reason:
                print("  [REJECT] 提交时打回: %s simplex=%r %s"
                      % (f_name, f.get("simplex_pages"), _simplex_reason))
        # 「排除末尾空白页」：只认 0/1；真正的空白页判定在设备端（后端没有 PyMuPDF），
        # 本地排除后立刻回报 page_range_truncated，后端据此重算价格。
        f_blank_tail_exclude = 1 if str(f.get("blank_tail_exclude", 0)).strip() in ("1", "true", "True") else 0

        per_copy_price = _APP.calculate_price(
            page_count, f_duplex, f_page_range, prices=prices,
            simplex_pages=f_simplex_pages,
            color_mode=f_color_mode,
            pages_per_sheet=f_pages_per_sheet,
        )
        total_price = round(per_copy_price * f_copies, 2)  # 始终计算真实价格，is_free 控制是否收费
        # 普通单从 queued 开始，由 push_print_task_to_client 原子锁定为 printing；
        # 预约单从 scheduled 开始，阶段①下发文件时为 downloading（不进 queued，避免被普通链路误分发）
        sub_status = "scheduled" if schedule_mode != "now" else "queued"
        reject_reason = ""

        # 「封面单独打印」填错 ⇒ 打回（必须排在 sub_status / reject_reason 初始化之后，
        # 否则会被上面两行重置；见 2026-11-02 实测）
        if _simplex_reason and sub_status != "rejected":
            sub_status = "rejected"
            reject_reason = _simplex_reason

        # 若页数已确认，立即校验页码范围
        if page_count_verified and page_count > 0 and f_page_range:
            max_page = _APP._parse_page_range_max(f_page_range)
            if max_page > page_count:
                sub_status = "rejected"
                reject_reason = f"页码范围超出文件总页数（填写 {max_page} 页，文件共 {page_count} 页）"
                print(f"  [REJECT] 提交时打回: {f_name} range={f_page_range} 超出 {page_count} 页")

        f_image_orientation = f.get("image_orientation", "auto") or "auto"
        if f_image_orientation not in ("auto", "landscape", "portrait"):
            f_image_orientation = "auto"

        plan.append({
            "file_id": f_id or None,
            "file_name": f_name,
            "copies": f_copies,
            "page_count": page_count,
            "page_count_verified": page_count_verified,
            "persist_pages": persist_pages,
            "persist_original_name": persist_original_name,
            "page_range": f_page_range,
            "total_price": total_price,
            "status": sub_status,
            "duplex": f_duplex,
            "image_orientation": f_image_orientation,
            "simplex_pages": f_simplex_pages,
            "blank_tail_exclude": f_blank_tail_exclude,
            "reject_reason": reject_reason,
            "md_engine": f_md_engine,
            "color_mode": f_color_mode,
            "collate": f_collate,
            "pages_per_sheet": f_pages_per_sheet,
        })
    return plan


class OrderIdentity:
    """建单身份：移动端（微信/APP 登录）与本地工具（设备 token）共用同一套建单核心。

    字段语义见 docs/本地打印工具_云端订单提交_设计方案_2026-12-07.md §4.2：
      · openid / source        写进 orders 的身份与来源（publisher 恒 'local'）
      · user_is_admin          是否管理员（决定能否置 is_admin_print）
      · default_is_admin_print 1 = 强制内部单（publisher；忽略请求里的 is_admin_print）
      · owner_name             归属成员（publisher = 设备绑定所有者，且 owner_locked 不接受请求覆盖）
      · strict_target          True = 目标必须是接单设备，否则 409（移动端保持"未接单则清空"）
      · allow_any_target       立即单是否允许空目标（publisher 允许，服务端选任一在线接单设备）
      · schedule_absolute      True = at 模式接受 scheduled_at 绝对时间串（服务器时区）
      · consume_temp_license   是否消费临时授权（publisher 内部单不消费）
      · submitted_by_client    写 orders.submitted_by_client（空 = 移动端/历史单）
      · idempotency_minutes    幂等窗口；None = 不限时间（publisher）
      · publisher_client       文件归属校验用的设备 id（空 = 移动端，不校验）
    """

    def __init__(self, openid, source, user_is_admin, *, default_is_admin_print=0,
                 owner_name="", owner_locked=False, strict_target=False,
                 allow_any_target=True, schedule_absolute=False,
                 consume_temp_license=True, submitted_by_client="",
                 idempotency_minutes=10, publisher_client=""):
        self.openid = openid
        self.source = source
        self.user_is_admin = bool(user_is_admin)
        self.default_is_admin_print = 1 if default_is_admin_print else 0
        self.owner_name = owner_name or ""
        self.owner_locked = bool(owner_locked)
        self.strict_target = bool(strict_target)
        self.allow_any_target = bool(allow_any_target)
        self.schedule_absolute = bool(schedule_absolute)
        self.consume_temp_license = bool(consume_temp_license)
        self.submitted_by_client = submitted_by_client or ""
        self.idempotency_minutes = idempotency_minutes
        self.publisher_client = publisher_client or ""


def _create_order_core(data, ident):
    """建单核心（事务/定价/打回/幂等/推送只有这一份实现）。

    移动端 `/api/submit_order` 与本地工具 `/api/publisher/orders` 都是薄路由：各自完成
    认证与限速后把 (data, OrderIdentity) 交给本函数。本函数直接返回 Flask Response
    （jsonify），与改动前 submit_order 的响应体逐字段一致（只新增 server_ts 等字段）。
    """
    # 发起端标记：小程序 / APP（写入 orders.source，供统计页区分下单渠道）。
    # 绑定后 APP 与小程序共享 openid，必须依赖显式标记而非 openid 前缀。
    # publisher 路径由 OrderIdentity.source 固定为 'local'。
    client = ident.source

    # 幂等键（P0-2）：客户端每次提交生成唯一 ID；同 openid + 同 ID 且 10 分钟内
    # 已成功建单 → 直接返回原订单，防双击/网络重试造成重复订单。
    client_request_id = (data.get("client_request_id", "") or "").strip()

    duplex = data.get("duplex", "on")  # 顶层 duplex 作为默认值（向后兼容）
    files_input = data.get("files", None)

    # ---- v5 新增：附加服务参数 ----
    # P1-4：全部做边界钳制（delivery/urgency/cover 均为非负金额或百分比），
    # 非法类型（ValueError/TypeError）→ 400 明确错误。
    try:
        delivery_enabled = int(data.get("delivery_enabled", 0) or 0)
        delivery_location = data.get("delivery_location", "")
        delivery_percentage = max(0.0, min(100.0, float(data.get("delivery_percentage", 0) or 0)))
        urgency = data.get("urgency", "低")
        urgency_price = max(0.0, min(100.0, float(data.get("urgency_price", 0) or 0)))
        cover_page = int(data.get("cover_page", 0) or 0)
        cover_page_price = max(0.0, min(100.0, float(data.get("cover_page_price", 0.10) or 0)))
        pickup_address = data.get("pickup_address", "")
        auto_print = int(data.get("auto_print", 0) or 0)  # 无障碍打印：提交后自动开始打印
        # 订单备注：≤100 字，多余截断
        remark = str(data.get("remark", "") or "").strip()[:100]
    except (ValueError, TypeError):
        return jsonify({"success": False, "message": "附加服务参数格式不正确"}), 400

    # P1-4.7：服务端价格优先——pricing.json 中存在的配置项覆盖客户端金额字段
    # （delivery 按地点百分比、urgency 按档位价、cover 按统一首页费），忽略客户端传入值。
    pricing_cfg = _APP._get_pricing_config()
    if pricing_cfg:
        if delivery_enabled and delivery_location in (pricing_cfg.get("delivery_percentages") or {}):
            delivery_percentage = float(pricing_cfg["delivery_percentages"][delivery_location])
        elif not delivery_enabled:
            delivery_percentage = 0.0
        if urgency in (pricing_cfg.get("urgency_prices") or {}):
            urgency_price = float(pricing_cfg["urgency_prices"][urgency])
        if cover_page and "cover_page_price" in pricing_cfg:
            cover_page_price = float(pricing_cfg["cover_page_price"])

    # ---- 无障碍打印预约：立即/指定时间/倒计时 → 折算为绝对时间 scheduled_at ----
    # （P2-17）scheduled_at 为服务器本地时间字符串，依赖服务器时区；
    # 部署时必须将服务器时区设为 Asia/Shanghai，否则预约到点判定偏移。
    schedule_mode = (data.get("schedule_mode", "now") or "now").strip()
    if schedule_mode not in ("now", "at", "countdown"):
        schedule_mode = "now"
    scheduled_at = ""
    if schedule_mode == "at":
        if ident.schedule_absolute:
            # publisher（本地工具）：接受绝对时间串 "YYYY-MM-DD HH:MM:SS"，按**服务器墙钟**
            # 理解（设计文档 ADR-05：服务器时间是唯一锚点，客户端不做时区换算）。
            raw_at = (data.get("scheduled_at") or "").strip()
            try:
                target = datetime.strptime(raw_at, "%Y-%m-%d %H:%M:%S")
            except (TypeError, ValueError):
                return jsonify({"success": False, "code": "SCHEDULE_INVALID",
                                "message": "预约时间格式不正确（应为 YYYY-MM-DD HH:MM:SS）"}), 400
            _now = datetime.now()
            if target <= _now + timedelta(seconds=60):
                return jsonify({"success": False, "code": "SCHEDULE_IN_PAST",
                                "message": "预约时间已过或太近（至少需提前 1 分钟）"}), 400
            if target > _now + timedelta(days=7):
                return jsonify({"success": False, "code": "SCHEDULE_TOO_FAR",
                                "message": "预约时间最远只能选 7 天内"}), 400
            scheduled_at = target.strftime("%Y-%m-%d %H:%M:%S")
        else:
            # 移动端：日期（0=今天 1=明天 2=后天）+ HH:MM
            try:
                schedule_day = int(data.get("schedule_day", 0) or 0)
            except (ValueError, TypeError):
                return jsonify({"success": False, "message": "预约日期格式不正确"}), 400
            schedule_time = (data.get("schedule_time", "") or "").strip()
            m = re.match(r"^(\d{1,2}):(\d{2})$", schedule_time)
            if not m:
                return jsonify({"success": False, "message": "请选择预约时间"}), 400
            hh, mm = int(m.group(1)), int(m.group(2))
            if hh > 23 or mm > 59 or schedule_day not in (0, 1, 2):
                return jsonify({"success": False, "message": "预约时间格式不正确"}), 400
            target = (datetime.now() + timedelta(days=schedule_day)).replace(
                hour=hh, minute=mm, second=0, microsecond=0)
            if target <= datetime.now():
                return jsonify({"success": False, "message": "预约时间已过，请重新选择"}), 400
            scheduled_at = target.strftime("%Y-%m-%d %H:%M:%S")
    elif schedule_mode == "countdown":
        # 倒计时：___分___秒
        # P1-4.5：范围 1 秒 ~ 7 天（604800），非法（含 0/负数/非数字）→ 400
        try:
            countdown_seconds = int(data.get("countdown_seconds", 0) or 0)
        except (ValueError, TypeError):
            return jsonify({"success": False, "message": "倒计时时长必须是数字"}), 400
        if not (1 <= countdown_seconds <= 604800):
            return jsonify({"success": False, "code": "COUNTDOWN_RANGE",
                            "message": "倒计时时长必须在 1 秒到 7 天之间"}), 400
        scheduled_at = (datetime.now() + timedelta(seconds=countdown_seconds)).strftime("%Y-%m-%d %H:%M:%S")
    if schedule_mode != "now":
        auto_print = 1  # 预约本质上是无障碍自动打印

    # ---- 兼容旧格式：单文件字段转为新格式数组 ----
    if files_input is None:
        file_id = data.get("file_id", "")
        file_name = data.get("file", "")
        copies = data.get("copies", 1)

        # 回填文件名
        if file_id and not file_name:
            conn = _APP.get_db()
            row = conn.execute("SELECT original_name FROM files WHERE id = ?", (file_id,)).fetchone()
            conn.close()
            if row:
                file_name = row["original_name"]

        if not file_name:
            return jsonify({"success": False, "message": "请提供 file 或 file_id 字段"}), 400

        files_input = [{"file_id": file_id or "", "file": file_name, "copies": copies}]

    # ---- 校验 files 数组 ----
    if not files_input or not isinstance(files_input, list):
        return jsonify({"success": False, "message": "files 字段必须是非空数组"}), 400
    # S0-04（R6）：数组规模与元素形态边界。1 MB JSON 能塞 5 万个元素 ⇒ 5 万次 INSERT
    # + 秒级写锁；正常业务最大单十几份，上限 20（分批/异步写是 S2-02 的事）。
    if len(files_input) > _APP.MAX_ORDER_FILES:
        return jsonify({"success": False,
                        "message": f"单个订单最多 {_APP.MAX_ORDER_FILES} 个文件"}), 400
    for _item in files_input:
        if not isinstance(_item, dict):
            return jsonify({"success": False, "message": "files 元素必须是对象"}), 400
        _pr = _item.get("page_range", "")
        if _pr not in (None, "") and not isinstance(_pr, str):
            return jsonify({"success": False, "message": "page_range 必须是字符串"}), 400
        if isinstance(_pr, str) and len(_pr) > _APP.MAX_PAGE_RANGE_LEN:
            return jsonify({"success": False, "message": "页码范围过长"}), 400
        _md_e = _item.get("md_engine", "")
        if _md_e not in (None, "") and not isinstance(_md_e, str):
            return jsonify({"success": False, "message": "md_engine 必须是字符串"}), 400
        _fid = _item.get("file_id", "")
        if _fid not in (None, "") and not isinstance(_fid, str):
            return jsonify({"success": False, "message": "file_id 不合法"}), 400

    # S2-08（D-6）：客户在下单页选的保留模式。新客户端用 retention_mode 区分
    # immediate/server，确保提交前从“立即删除”切回“遵从服务器管理”时 0 能真正覆盖上传值；
    # 旧客户端不带 mode 时，沿用“正数 retention_hours 才改写”的兼容语义。
    retention_mode = (data.get("retention_mode") or "").strip().lower()
    if retention_mode == "immediate":
        order_retention_hours = _APP.IMMEDIATE_DELETE_RETENTION_HOURS
        apply_order_retention = True
    elif retention_mode == "server":
        order_retention_hours = 0
        apply_order_retention = True
    else:
        order_retention_hours = _APP._clamp_retention_hours(data.get("retention_hours"))
        apply_order_retention = order_retention_hours > 0

    user_is_admin = ident.user_is_admin
    # v24.1：管理员自行打印标记（仅管理员可设置；非管理员一律强制 0，防止伪造）。
    # publisher 路径 default_is_admin_print=1（不传时向后兼容为内部单）；
    # 若显式传入 is_admin_print=0/False，则按「标准接单（计入营收）」建单。
    if user_is_admin:
        if "is_admin_print" in data and data.get("is_admin_print") is not None:
            _raw_ap = data.get("is_admin_print")
            if isinstance(_raw_ap, bool):
                admin_print = 1 if _raw_ap else 0
            elif isinstance(_raw_ap, (int, float)):
                admin_print = 1 if int(_raw_ap) else 0
            elif isinstance(_raw_ap, str) and _raw_ap.strip().lower() in ("0", "false", "no", "off"):
                admin_print = 0
            else:
                admin_print = 1 if _raw_ap else 0
        else:
            admin_print = 1 if ident.default_is_admin_print else 0
    else:
        admin_print = 0
    owner_name = ""
    if ident.owner_locked:
        # publisher：无论接单还是内部自打，归属人只认设备绑定所有者，不接受请求体覆盖
        owner_name = ident.owner_name
    elif admin_print:
        owner_name = (data.get("owner_name") or "").strip()
        if not owner_name:
            # 默认归属 = 提交者昵称（users.nickname），与收支清算成员名单对齐
            try:
                _uconn = _APP.get_user_db()
                _urow = _uconn.execute(
                    "SELECT nickname FROM users WHERE openid = ?", (ident.openid,)
                ).fetchone()
                _uconn.close()
                if _urow and _urow["nickname"]:
                    owner_name = str(_urow["nickname"]).strip()
            except Exception:
                pass
    created_at = datetime.now().strftime("%Y-%m-%d %H:%M:%S")

    # ---- 幂等去重（P0-2）：同用户同 client_request_id 的订单 10 分钟内返回原单 ----
    # 原单已取消则不拦（用户可能在取消后重新提交）。
    if client_request_id:
        dup_row = _APP._find_order_by_client_request_id(
            ident.openid, client_request_id, minutes=ident.idempotency_minutes,
            submitted_by_client=(ident.submitted_by_client or None))
        if dup_row and dup_row["status"] != "canceled":
            return _APP._duplicate_order_response(dup_row, data,
                                             _APP._order_timing_extra(dup_row["id"]))
        if dup_row:
            # 原单已取消 → 用户是在取消后重新提交：**换一把新幂等键**，免得与那条已取消的
            # 记录撞 (openid, client_request_id) 唯一索引（idx_orders_client_req）。
            client_request_id = f"{client_request_id}-r{secrets.token_hex(4)}"

    order_number = _APP.generate_order_number()

    # ---- 目标设备（多设备接单）与打印机状态 ----
    # 2026-12：移动端提交时选择「可接单设备」作为目标；未指定/目标未启用接单 → 回退为任一接单设备接收
    # publisher（strict_target=True）：目标必须存在且启用接单，否则 409；定时单必须有目标。
    target_client_id = (data.get("target_client_id") or "").strip()
    if target_client_id and not _APP.is_claiming(target_client_id):
        if ident.strict_target:
            return jsonify({"success": False, "code": "TARGET_NOT_CLAIMING",
                            "message": "目标设备未启用接单，不能作为下单目标"}), 409
        target_client_id = ""
    if ident.strict_target:
        if schedule_mode != "now" and not target_client_id:
            return jsonify({"success": False, "code": "TARGET_REQUIRED",
                            "message": "定时打印必须指定目标设备"}), 400
        if target_client_id and not _APP._station_accepting(target_client_id):
            return jsonify({"success": False, "code": "TARGET_PAUSED",
                            "message": "目标设备当前已暂停接单或处于故障态"}), 409
        if schedule_mode != "now" and _APP._client_sched_proto(target_client_id) < 1:
            # 旧客户端不认识 schedule_mode 却会认 auto_print=1 ⇒ 会把定时单立刻打出来。
            return jsonify({"success": False, "code": "TARGET_NO_SCHEDULE",
                            "message": "目标设备版本不支持定时打印，请升级目标设备或改选其他设备"}), 409
    printer_online = _APP.is_printer_available()  # 有启用接单的设备（含离线：离线设备被指定时任务排队等其上线）

    # ---- 阶段 A：只读预计算（S2-02，在开写事务之前）----
    # 原来「父单 INSERT → 逐文件 SELECT + get_file_page_count(读 PDF) + 计费 + INSERT」
    # 全在同一个 SQLite 写事务里，写者锁是全站唯一的 ⇒ 文件解析的磁盘 IO 会变成所有写路径的排队。
    # 现在页数/单价/状态全部在写事务**之前**用只读连接算完；失败直接 400，一行都不写。
    pre_conn = _APP.get_db()
    try:
        file_plan = _APP._plan_order_files(pre_conn, files_input, ident.openid, duplex,
                                      schedule_mode, _APP._load_paper_prices(),
                                      publisher_client=ident.publisher_client)
    except _APP.OrderRejected as e:
        payload = {"success": False, "message": e.message}
        if e.code:
            payload["code"] = e.code
        return jsonify(payload), e.http_status
    finally:
        pre_conn.close()

    # publisher：目标站点声明单面（duplex=none）时，含双面文件的单直接拒绝（与推送闸门同口径）
    if ident.strict_target and target_client_id:
        if (any(str(it.get("duplex") or "").strip().lower() in
                ("on", "true", "1", "auto", "manual", "long-edge", "short-edge",
                 "long_edge", "short_edge", "duplex") for it in file_plan)
                and not _APP._station_allows_task(target_client_id, "on")):
            return jsonify({"success": False, "code": "TARGET_NO_DUPLEX",
                            "message": "目标设备声明仅支持单面，本订单含双面文件"}), 409

    # ---- 事务：插 1 条 orders + N 条 order_files（只做 INSERT/UPDATE，无读盘）----
    conn = _APP.get_db()
    user_conn = _APP.get_user_db()
    try:
        # 先插父订单（聚合字段用首文件填充，后续严格通过 order_files 聚合）
        first_file_name = files_input[0].get("file", files_input[0].get("file_name", ""))
        # D5：父订单插入加幂等兜底。要在 while 里重试，是因为「换钥匙重插」那条支路
        # 需要重来一次（只重试父订单这一条 INSERT，此刻还没写任何 order_files）。
        _idem_attempt = 0
        while True:
            _idem_attempt += 1
            try:
                conn.execute(
                    """INSERT INTO orders (file_id, file, copies, status, created_at, openid, duplex,
                                           page_count, price_per_page, total_price, is_free,
                                           delivery_enabled, delivery_location, delivery_percentage,
                                           urgency, urgency_price, cover_page, cover_page_price, pickup_address,
                                           order_number, source, auto_print,
                                           schedule_mode, scheduled_at, schedule_frozen,
                                           client_request_id, owner_name, is_admin_print, remark, target_client,
                                           submitted_by_client)
                       VALUES (?, ?, ?, 'queued', ?, ?, ?, 1, 0, 0, ?,
                               ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, 0, ?, ?, ?, ?, ?, ?)""",
                    (files_input[0].get("file_id") or None, first_file_name, 0,
                     created_at, ident.openid, duplex,
                     0,  # is_free 恒为 0 — 价格仅用于统计
                     delivery_enabled, delivery_location, delivery_percentage,
                     urgency, urgency_price, cover_page, cover_page_price, pickup_address,
                     order_number, client, 1 if auto_print else 0,
                     schedule_mode, scheduled_at,
                     client_request_id, owner_name, admin_print, remark, target_client_id,
                     ident.submitted_by_client),
                    # is_free 恒为 0 — 价格仅用于统计，无免费策略
                )
                break
            except sqlite3.IntegrityError as _ie:
                # 并发/复用同一把钥匙：唯一索引把后来者挡在这里。三种情形分开处理 ——
                #  ① 真·并发双击 / 弱网重试（**10 分钟窗口内**同一把钥匙）→ 返回原单，
                #     不重复印、不重复计费（这一支正是本条修复要堵的洞）；
                #  ② 原单已取消、或**窗口外**复用同一把钥匙（老语义本来就允许新建一单）
                #     → **换一把新钥匙重插**，保住老语义；
                #  ③ 其余完整性错误（外键等）原样抛出。
                if "client_request_id" not in str(_ie) and "idx_orders_client_req" not in str(_ie):
                    raise
                # 父订单插入失败即回滚（此刻还没插任何 order_files，重试是干净的）
                conn.rollback()
                _fresh = _APP._find_order_by_client_request_id(
                    ident.openid, client_request_id, minutes=ident.idempotency_minutes,
                    submitted_by_client=(ident.submitted_by_client or None))
                if _fresh and _fresh["status"] != "canceled":
                    conn.close()
                    user_conn.close()
                    return _APP._duplicate_order_response(_fresh, data,
                                                     _APP._order_timing_extra(_fresh["id"]))
                if _idem_attempt >= 3:
                    raise
                client_request_id = f"{client_request_id}-r{secrets.token_hex(4)}"
        order_id = conn.execute("SELECT last_insert_rowid()").fetchone()[0]

        # 插每个子任务（S2-02：本段只做 INSERT/UPDATE —— 页数/单价已在写事务之外算好，
        # 见 _plan_order_files 的注释；这里绝不允许再出现读盘/PDF 解析）
        sub_tasks = []
        for _pos, item in enumerate(file_plan):
            # 顺序与集合来自客户端 payload（与 files_input 一一对应）：缺字段时按下标兜底，
            # 旧客户端不带 ⇒ sort_index 仍等于提交顺序，bundle 为空。
            _src = files_input[_pos] if _pos < len(files_input) else {}
            try:
                _sort_index = int(_src.get("sort_index", _pos))
            except (TypeError, ValueError):
                _sort_index = _pos
            _bundle_id = str(_src.get("bundle_id", "") or "")[:64]
            _bundle_label = str(_src.get("bundle_label", "") or "")[:64]
            if item["persist_pages"] is not None:
                conn.execute(
                    "UPDATE files SET page_count = ?, page_count_verified = ? WHERE id = ?",
                    (item["page_count"], int(item["page_count_verified"]), item["file_id"]),
                )
            # 展示名自愈（2026-10-25）：临时名 → 本次提交的真实名。纯 UPDATE，不读盘，
            # 符合 S2-02 对写事务的约束；归属校验与 _plan_order_files 同一口径（空 openid = 旧数据）。
            if item.get("persist_original_name"):
                conn.execute(
                    "UPDATE files SET original_name = ? WHERE id = ? "
                    "AND (openid = ? OR openid IS NULL OR openid = '')",
                    (item["persist_original_name"], item["file_id"], ident.openid),
                )
            conn.execute(
                """INSERT INTO order_files (order_id, file_id, file_name, copies, page_count,
                                            page_range, price_per_page, total_price, is_free, status, created_at, duplex, reject_reason, image_orientation,
                                            simplex_pages, blank_tail_exclude, page_count_verified,
                                            sort_index, bundle_id, bundle_label, md_engine,
                                            color_mode, is_collated, pages_per_sheet)
                   VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)""",
                (order_id, item["file_id"], item["file_name"], item["copies"], item["page_count"],
                 item["page_range"], 0, item["total_price"], 0, item["status"], created_at,
                 item["duplex"], item["reject_reason"], item["image_orientation"],
                 item.get("simplex_pages", ""), item.get("blank_tail_exclude", 0),
                 1 if item.get("page_count_verified") else 0,
                 _sort_index, _bundle_id, _bundle_label, item.get("md_engine", ""),
                 item.get("color_mode", "grayscale"), item.get("collate", 1),
                 item.get("pages_per_sheet", 1)),
            )
            sub_task_id = conn.execute("SELECT last_insert_rowid()").fetchone()[0]
            sub_tasks.append({
                "id": sub_task_id, "file_id": item["file_id"] or "",
                "file_name": item["file_name"],
                "copies": item["copies"], "page_count": item["page_count"],
                "page_count_verified": item["page_count_verified"],
                "page_range": item["page_range"],
                "total_price": item["total_price"], "status": item["status"],
                "duplex": item["duplex"],
                "image_orientation": item["image_orientation"],
                "simplex_pages": item.get("simplex_pages", ""),
                "blank_tail_exclude": item.get("blank_tail_exclude", 0),
                "reject_reason": item["reject_reason"],
                "sort_index": _sort_index,
                "bundle_id": _bundle_id,
                "bundle_label": _bundle_label,
                "md_engine": item.get("md_engine", ""),
                "color_mode": item.get("color_mode", "grayscale"),
                "collate": bool(item.get("collate", 1)),
                "pages_per_sheet": item.get("pages_per_sheet", 1),
            })

        # S2-08（D-6）：本单文件的保留期以提交时的选择定稿（文件是先上传、后选保留期的）。
        # 只 UPDATE（不读盘，符合 S2-02 对写事务的约束）；只动自己名下的文件。
        if apply_order_retention:
            _ret_ids = [it["file_id"] for it in file_plan if it.get("file_id")]
            if _ret_ids:
                _rph = ",".join("?" for _ in _ret_ids)
                conn.execute(
                    f"UPDATE files SET retention_hours = ? WHERE openid = ? AND id IN ({_rph})",
                    [order_retention_hours, ident.openid] + _ret_ids,
                )

        # 汇总父订单 total_price 和 page_count
        parent_base_price = sum(st["total_price"] for st in sub_tasks)
        parent_page_count = sum(st["page_count"] * st["copies"] for st in sub_tasks)
        # 计算最终价格 = 基础打印费 + 附加服务费
        urgency_fee = urgency_price if urgency_price else 0
        cover_fee = round(cover_page_price * cover_page, 2) if cover_page else 0
        delivery_fee = round(parent_base_price * delivery_percentage / 100, 2) if delivery_percentage else 0
        parent_total_price = round(parent_base_price + urgency_fee + cover_fee + delivery_fee, 2)

        conn.execute(
            "UPDATE orders SET total_price = ?, page_count = ? WHERE id = ?",
            (parent_total_price, parent_page_count, order_id),
        )

        # 聚合初态并写入父订单
        new_status = _APP.aggregate_order_status(conn, order_id) or "queued"
        conn.execute("UPDATE orders SET status = ? WHERE id = ?", (new_status, order_id))

        # P2-4：临时授权原子消费（原"先查 temp_until 再清空"非原子，并发提交可重复消费）。
        # 改为条件 UPDATE（temp_until 仍存在且未过期才生效），影响行数为 0 → 拒绝本单并回滚；
        # 包在 db_lock 内，防止与兑换/其他提交交错。
        if ident.consume_temp_license and not user_is_admin:
            urow = user_conn.execute(
                "SELECT temp_until FROM users WHERE openid = ?", (ident.openid,),
            ).fetchone()
            if urow and urow["temp_until"]:
                now_str = datetime.now().strftime("%Y-%m-%d %H:%M:%S")
                with _APP.db_lock:
                    cur2 = user_conn.execute(
                        "UPDATE users SET temp_until = NULL, updated_at = ? WHERE openid = ? AND temp_until IS NOT NULL AND temp_until > ?",
                        (now_str, ident.openid, now_str),
                    )
                if cur2.rowcount == 0:
                    raise _APP.OrderRejected("临时授权已失效或被其他订单使用，请重新出示许可")
                # P1: 标准 SQLite 构建未开 SQLITE_ENABLE_UPDATE_DELETE_LIMIT，
                # `UPDATE ... ORDER BY ... LIMIT` 直接 OperationalError（临时授权用户下单必 500）。
                # 改为子查询定位唯一目标行，语义等价且全平台可用。
                cur3 = user_conn.execute(
                    "UPDATE license_keys SET order_id = ? WHERE id = ("
                    "  SELECT id FROM license_keys"
                    "  WHERE used_by = ? AND order_id IS NULL"
                    "  ORDER BY id DESC LIMIT 1)",
                    (order_id, ident.openid),
                )
                if cur3.rowcount == 0:
                    # 授权已被消费但找不到对应密钥记录（历史数据）：不阻断下单，仅记录
                    _APP.app.logger.warning(
                        f"临时授权已消费但未匹配到 license_keys 记录: openid={ident.openid}, order_id={order_id}")
                user_conn.commit()

        conn.commit()
    except _APP.OrderRejected as e:
        conn.rollback()
        try:
            user_conn.rollback()
        except Exception:
            pass
        conn.close()
        user_conn.close()
        payload = {"success": False, "message": e.message}
        if e.code:
            payload["code"] = e.code
        return jsonify(payload), e.http_status
    except Exception:
        conn.rollback()
        try:
            user_conn.rollback()
        except Exception:
            pass
        conn.close()
        user_conn.close()
        raise

    # ---- 推送（事务外，避免长事务） ----
    # 2026-12：多设备接单 —— 指定了目标设备则只发往该设备（离线则保持 queued，等其上线后由
    # process_pending_orders 推送）；未指定目标 → 任一在线接单设备。
    pushed_count = 0
    if target_client_id:
        client_id = target_client_id if target_client_id in _APP.get_active_clients() else None
    else:
        client_id = _APP.get_active_printer_client()
    if client_id:
        for st in sub_tasks:
            if st["file_id"]:
                if schedule_mode != "now":
                    # 预约单：阶段①先下发文件（downloading + 预约时间），本地到点再自动打印。
                    # 推送失败则保持 scheduled，等 process_scheduled_orders 扫描重试。
                    if _APP.push_print_task_to_client(st["id"], st["file_id"], st["file_name"],
                                                  st["copies"], st.get("duplex", duplex),
                                                  st.get("page_range", ""), client_id,
                                                  auto_print=True,
                                                  scheduled_download=True,
                                                  schedule_mode=schedule_mode,
                                                   scheduled_at=scheduled_at,
                                                   image_orientation=st.get("image_orientation", "auto"),
                                                   simplex_pages=st.get("simplex_pages", ""),
                                                   blank_tail_exclude=st.get("blank_tail_exclude", 0),
                                                   md_engine=st.get("md_engine", ""),
                                                   color_mode=st.get("color_mode", "grayscale"),
                                                   collate=st.get("collate", True),
                                                   pages_per_sheet=st.get("pages_per_sheet", 1)):
                        pushed_count += 1
                    continue
                if _APP.push_print_task_to_client(st["id"], st["file_id"], st["file_name"],
                                              st["copies"], st.get("duplex", duplex),
                                              st.get("page_range", ""), client_id,
                                              auto_print=bool(auto_print),
                                              image_orientation=st.get("image_orientation", "auto"),
                                              simplex_pages=st.get("simplex_pages", ""),
                                              blank_tail_exclude=st.get("blank_tail_exclude", 0),
                                              md_engine=st.get("md_engine", ""),
                                              color_mode=st.get("color_mode", "grayscale"),
                                              collate=st.get("collate", True),
                                              pages_per_sheet=st.get("pages_per_sheet", 1)):
                    pushed_count += 1
                # 🔴-11：此处原有 `UPDATE order_files SET status='queued' WHERE id=?` 的失败
                # 回滚，已删除 —— push_print_task_to_client 对每种失败路径都自带**带状态守卫**
                # 的回滚（只改 printing/downloading 的行），这里属于重复且有害的第二次回滚：
                #  · 任务刚被判 rejected（页数越界）→ 被改回 queued ⇒ 30 秒后照常推送 ⇒
                #    越界文件被真实打印，顾客在订单详情看到「排队中」而不是「被打回」；
                #  · 任务已被**另一条推送路径**（process_pending_orders / 打印机上线重推）
                #    领取为 printing → 被改回 queued ⇒ 重复打印。本段推送在事务外，与那些
                #    路径存在真实并发窗口（该函数正是靠 `AND status='queued'` 的 rowcount
                #    为 0 来识别这种竞争的）。
                # 失败原因里唯一"状态未变"的情形（rowcount==0 已非 queued / file_id 为空）
                # 本就不需要回滚。响应体的聚合状态取自 orders 表（下方 final_status）。

    conn.close()

    # 重新读取最终聚合状态
    conn = _APP.get_db()
    final_status = conn.execute("SELECT status FROM orders WHERE id = ?", (order_id,)).fetchone()
    conn.close()
    final_status = final_status["status"] if final_status else "queued"

    print(f"收到任务 (order_id={order_id}): {len(sub_tasks)} 个文件, "
          f"status={final_status}, pushed={pushed_count}/{len(sub_tasks)}, "
          f"openid={ident.openid[:8]}...")
    # P1-3.2：不再全量回显请求体（含派送地址等隐私），只打印关键摘要
    print(f"  [SUBMIT] openid={ident.openid[:8]}..., source={client}, files={len(sub_tasks)}, "
          f"delivery_enabled={delivery_enabled}, delivery_location={delivery_location!r}, "
          f"urgency={urgency!r}, cover_page={cover_page}, "
          f"schedule_mode={schedule_mode}, scheduled_at={scheduled_at}, "
          f"is_admin_print={admin_print}, owner_name={owner_name!r}")

    # 诊断（2026-11-18 订单 HN20261118-0017 排查后加）：逐文件回显「页码范围 / 单独打印页」。
    # 顾客报了「封面单独打印开了却没生效」，而全库 simplex_pages 从来没出现过非空值 ——
    # 有这一行就能一眼分清是「客户端根本没送」还是「后端收到了却丢了」。
    # 只打这两个字段（都不含隐私），最多 MAX_ORDER_FILES=20 项。
    if sub_tasks:
        _diag = " | ".join(
            "%s:range=%r,simplex=%r" % (
                st.get("file_name") or st.get("file_id"),
                st.get("page_range", ""),
                st.get("simplex_pages", ""),
            )
            for st in sub_tasks
        )
        print("  [SUBMIT-FILES] " + _diag)

    # S2-02：响应体保护 —— 子任务列表超过 MAX_ECHO_FILES 条时只回前 N 条 + 汇总
    # （现在入口上限是 MAX_ORDER_FILES=20，正常永远不触发；留着是为了将来放宽上限时
    #  不会把一个 MB 级的列表一次回显出去）。
    # 同时**不再回显请求体 data**：那是客户端原样上传的 JSON（可带任意垃圾键），
    # 回显等于把请求体再原样发回去一倍，属于纯粹的放大面（客户端两侧都不读这个字段）。
    resp_files = sub_tasks[:_APP.MAX_ECHO_FILES]
    payload = {
        "success": True,
        "message": "任务已接收" + ("，已推送打印" if pushed_count > 0 else "，排队等待打印"),
        "order_id": order_id,
        "order_number": order_number,
        "status": final_status,
        "target_client_id": target_client_id,
        "scheduled_at": scheduled_at,
        "scheduled_ts": _APP._iso_to_ts(scheduled_at) if scheduled_at else 0,
        "files": resp_files,
        "files_total": len(sub_tasks),
        "pushed_count": pushed_count,
    }
    payload.update(_APP._server_time_fields())
    if len(sub_tasks) > _APP.MAX_ECHO_FILES:
        payload["files_omitted"] = len(sub_tasks) - _APP.MAX_ECHO_FILES
    return jsonify(payload)


def _cancel_order_core(order_id, *, openid=None, publisher_client=""):
    """取消核心（移动端 /api/cancel_order 与本地工具 /api/publisher/cancel 共用这一份）。

    openid 非 None → 移动端语义：只能取消自己 openid 的单。
    publisher_client 非空 → publisher 语义：只允许 openid='local' 且提交设备/目标设备是本机。
    允许取消的状态、timeout 翻 canceled、SocketIO 通知与改动前逐条一致。
    """
    sub_tasks = []
    with _APP.db_lock:
        conn = _APP.get_db_conn()
        try:
            conn.execute("BEGIN IMMEDIATE")
            row = conn.execute(
                "SELECT id, status, openid, target_client, submitted_by_client"
                " FROM orders WHERE id = ?",
                (order_id,),
            ).fetchone()

            if not row:
                return jsonify({"success": False, "message": "任务不存在"}), 404

            if openid is not None:
                if row["openid"] != openid:
                    return jsonify({"success": False, "message": "无权操作此任务"}), 403
            else:
                _owners = (row["submitted_by_client"] or "", row["target_client"] or "")
                if (row["openid"] or "") != "local" or publisher_client not in _owners:
                    return jsonify({"success": False, "code": "ORDER_NOT_OWNED",
                                    "message": "无权操作此任务"}), 403

            if row["status"] not in ("queued", "printing", "waiting", "downloading", "scheduled",
                                     "accepted", "offline_unknown", "timeout"):
                payload = {"success": False, "code": "ORDER_NOT_CANCELABLE",
                           "message": f"任务状态为 {row['status']}，无法取消"}
                if openid is not None:
                    payload.pop("code")   # 移动端老响应逐字段不变
                return jsonify(payload), 400

            # 查询被取消的子任务 ID 和已连接的打印机客户端。
            # 覆盖预约单的 scheduled/downloading/waiting（到点前也允许取消）
            sub_tasks = conn.execute(
                "SELECT id, operator_client FROM order_files WHERE order_id = ?"
                " AND status NOT IN ('sent', 'failed', 'timeout', 'canceled', 'rejected', 'abandoned')",
                (order_id,),
            ).fetchall()

            # 取消父订单和所有未终结子任务（同时清空 locked_at）。
            # 一次性覆盖 queued/printing/waiting/downloading/scheduled 等全部非终态，
            # 避免取消不完整导致已取消订单被 process_scheduled_orders 重新下发/卡死。
            conn.execute(
                "UPDATE order_files SET status = 'canceled', locked_at = '' WHERE order_id = ?"
                " AND status NOT IN ('sent', 'failed', 'timeout', 'canceled', 'rejected', 'abandoned')",
                (order_id,),
            )
            conn.execute(
                "UPDATE orders SET status = 'canceled' WHERE id = ?",
                (order_id,),
            )
            # 🔴-D15：上面那条只动「非终态」，timeout 是终态但**没出纸** —— 顾客点取消
            # 就是想让这单闭嘴（不然列表里一直挂着「超时」）。只把 timeout 翻成 canceled，
            # sent（真打出来了）/ failed / rejected / abandoned 一概不碰。
            conn.execute(
                "UPDATE order_files SET status = 'canceled' WHERE order_id = ? AND status = ?",
                (order_id, _APP.TIMEOUT_STATUS),
            )
            conn.commit()
        except Exception:
            conn.rollback()
            raise
        finally:
            conn.close()

    # 通过 SocketIO 通知已连接的打印机客户端
    task_ids = [t["id"] for t in sub_tasks]
    notified_clients = set()
    for t in sub_tasks:
        client_id = t["operator_client"]
        if client_id and client_id not in notified_clients:
            notified_clients.add(client_id)
            with _APP.printer_clients_lock:
                info = _APP.printer_clients.get(client_id)
                sid = info["sid"] if info else None
            if sid:
                try:
                    _APP.socketio.emit("order_canceled", {
                        "order_id": order_id,
                        "task_ids": task_ids,
                    }, to=sid)
                    print(f"  [CANCEL] 已通知打印机 {client_id}: 订单 #{order_id} 已取消")
                except Exception as e:
                    print(f"  [CANCEL] 通知打印机失败: {e}")

    return jsonify({"success": True, "message": "任务已取消"})


def _order_view_dict(conn, r, files, profiles):
    """把一行 orders + 它的子任务行组装成一张「订单卡」（全站订单台账 / 最近订单 / 小印查看共用）。

    口径唯一（硬规矩 7）：页数/张数走 `_file_range_stats`（v7.2 唯一口径），
    金额读库值不重算（重算会把人工改价/免单的历史单算歪），
    状态用 `aggregate_order_status` 聚合子任务，取不到才退回 orders.status。
    """
    oid = r["id"]
    _rkeys = set(r.keys()) if hasattr(r, "keys") else set()
    def _rg(k, default=None):
        return r[k] if k in _rkeys else default

    file_rows = []
    if files:
        page_count = 0
        sheet_count = 0
        for f in files:
            st = _APP._file_range_stats(f.get("page_count") or 1,
                                   f.get("copies") or 1,
                                   f.get("duplex") or "off",
                                   f.get("page_range") or "",
                                   f.get("simplex_pages") or "")
            page_count += st["total_pages"]
            sheet_count += st["total_sheets"]
            _name = str(f.get("file_name") or "").strip() or "未命名文件"
            _dup = str(f.get("duplex") or "off").strip().lower()
            _fid = f.get("file_id")
            file_rows.append({
                "id": f.get("id"),
                "file_id": _fid,
                "file_name": _name,
                "copies": int(f.get("copies") or 1),
                "page_count": st["total_pages"],
                "sheet_count": st["total_sheets"],
                "raw_page_count": int(f.get("page_count") or 0),
                "effective_pages": st["effective_pages"],
                "sheets": st["sheets"],
                "total_pages": st["total_pages"],
                "total_sheets": st["total_sheets"],
                "page_range": str(f.get("page_range") or ""),
                "simplex_pages": str(f.get("simplex_pages") or ""),
                "duplex": "on" if _dup not in ("", "off", "0", "false", "none") else "off",
                "duplex_label": "单面" if _dup in ("", "off", "0", "false", "none") else "双面",
                "status": str(f.get("status") or ""),
                "total_price": round(float(f.get("total_price") or 0.0), 2),
                "is_free": int(f.get("is_free") or 0),
                "reject_reason": str(f.get("reject_reason") or "").strip(),
                "md_engine": str(f.get("md_engine") or ""),
                "has_preview": bool(_fid and _APP._has_preview_for(_name)),
            })
    else:
        # 老单 / 子任务被自动清理过的兜底：按订单自身字段算 1 个文件，口径同上
        st = _APP._file_range_stats(r["page_count"] or 1, r["copies"] or 1,
                               r["duplex"] or "off")
        page_count = st["total_pages"]
        sheet_count = st["total_sheets"]
        _dup0 = str(r["duplex"] or "off").strip().lower()
        file_rows = [{
            "id": None,
            "file_id": None,
            "file_name": "订单文件",
            "copies": int(r["copies"] or 1),
            "page_count": st["total_pages"],
            "sheet_count": st["total_sheets"],
            "raw_page_count": int(r["page_count"] or 0),
            "effective_pages": st["effective_pages"],
            "sheets": st["sheets"],
            "total_pages": st["total_pages"],
            "total_sheets": st["total_sheets"],
            "page_range": "",
            "simplex_pages": "",
            "duplex": "on" if _dup0 not in ("", "off", "0", "false", "none") else "off",
            "duplex_label": "单面" if _dup0 in ("", "off", "0", "false", "none") else "双面",
            "status": str(r["status"] or ""),
            "total_price": round(float(r["total_price"] or 0.0), 2),
            "is_free": 0,
            "reject_reason": "",
            "md_engine": "",
            "has_preview": False,
        }]
    owner = _APP._recent_orders_owner(r, profiles)
    agg_status = _APP.aggregate_order_status(conn, oid) or (r["status"] or "")
    _fix_set = _APP.MANUAL_FIX_STATUSES
    _fixable = (agg_status.strip() in _fix_set) and all(
        ((str(f.get("status") or "").strip() or agg_status.strip()) in _fix_set) for f in files
    )
    _recv_cid = str(_rg("received_client") or "").strip()
    _recv_lbl = _APP.device_display_label(_recv_cid) if _recv_cid else ""
    _reason = next(
        (str(f.get("reject_reason") or "").strip()
         for f in files if str(f.get("reject_reason") or "").strip()), "")
    if not _reason and agg_status == "canceled":
        _reason = getattr(_APP, "CANCELED_BY_USER_REASON", "") or ""
    return {
        "order_id": oid,
        "order_number": r["order_number"] or "",
        "owner": owner,
        "owner_masked": _APP._mask_person_name(owner) if owner else "",
        "created_at": r["created_at"] or "",
        "print_started_at": str(_rg("print_started_at") or ""),
        "file_count": len(files) or 1,
        "page_count": page_count,
        "sheet_count": sheet_count,
        "files": file_rows,
        "total_price": round(r["total_price"] or 0.0, 2),
        "price_pending": bool(_APP._order_price_pending(files)) if files else False,
        "status": agg_status,
        "fixable": _fixable,
        "source": r["source"] or "wechat",
        "is_admin_print": bool(r["is_admin_print"]),
        "received_client": _recv_cid,
        "received_label": _recv_lbl,
        "remark": str(_rg("remark") or "").strip(),
        "delivery_enabled": int(_rg("delivery_enabled") or 0),
        "delivery_location": str(_rg("delivery_location") or "").strip(),
        "urgency": str(_rg("urgency") or "").strip(),
        "urgency_price": round(float(_rg("urgency_price") or 0.0), 2),
        "cover_page": int(_rg("cover_page") or 0),
        "cover_page_price": round(float(_rg("cover_page_price") or 0.0), 2),
        "pickup_address": str(_rg("pickup_address") or "").strip(),
        # 2026-11：订单级原因 + 人工订正留痕（与订单详情/结算明细同口径）
        "status_reason": _reason,
        "manual_status_by": r["manual_status_by"] or "",
        "manual_status_at": r["manual_status_at"] or "",
    }


def _apply_manual_order_status(raw_id, raw_status, raw_by=""):
    """人工订正终态订单的核心事务与设备通知（桌面结算页 + 移动端管理接口唯一实现，硬规矩 6）。

    返回 `(payload_dict, http_status)`，调用方完成各自鉴权后直接 `jsonify(payload), code`。
    """
    if raw_id is None or raw_id == "":
        return {"success": False, "message": "缺少 order_id"}, 400
    if isinstance(raw_id, bool) or not isinstance(raw_id, (int, str)):
        return {"success": False, "message": "order_id 不合法"}, 400
    s_id = raw_id if isinstance(raw_id, str) else str(raw_id)
    if not re.fullmatch(r"[0-9]+", s_id) or (len(s_id) > 1 and s_id[0] == "0"):
        return {"success": False, "message": "order_id 不合法"}, 400
    order_id = s_id
    new_status = raw_status.strip() if isinstance(raw_status, str) else ""
    if new_status not in _APP.MANUAL_FIX_STATUSES:
        return {"success": False, "message": "不允许改为该状态"}, 400
    by = raw_by.strip()[:32] if isinstance(raw_by, str) else ""
    fixed_at = datetime.now().strftime("%Y-%m-%d %H:%M:%S")

    files_updated = 0
    old_status = ""
    task_ids = []
    owner_clients = set()
    target_client = ""
    with _APP.db_lock:
        conn = _APP.get_db_conn()
        try:
            conn.execute("BEGIN IMMEDIATE")
            row = conn.execute(
                "SELECT status, target_client FROM orders WHERE id = ?", (order_id,)
            ).fetchone()
            if not row:
                return {"success": False, "message": "订单不存在"}, 404
            old_status = row["status"]
            target_client = (row["target_client"] or "").strip()
            if (old_status or "").strip() not in _APP.MANUAL_FIX_STATUSES:
                conn.rollback()
                reason = _APP._manual_fix_reject_reason(old_status)
                return {
                    "success": False,
                    "error": reason,
                    "message": reason,
                    "current_status": old_status or "",
                }, 409
            _active_files = []
            for r in conn.execute(
                "SELECT id, operator_client, last_operator_client, status FROM order_files"
                " WHERE order_id = ?",
                (order_id,),
            ).fetchall():
                task_ids.append(r["id"])
                if (r["status"] or "").strip() not in _APP.MANUAL_FIX_STATUSES:
                    _active_files.append(((r["status"] or "").strip(), r["id"]))
                for cid in (r["operator_client"], r["last_operator_client"]):
                    cid = (cid or "").strip()
                    if cid:
                        owner_clients.add(cid)
            if _active_files:
                conn.rollback()
                reason = _APP._manual_fix_reject_reason(old_status, _active_files)
                return {
                    "success": False,
                    "error": reason,
                    "message": reason,
                    "current_status": old_status or "",
                    "active_task_ids": [str(t) for _s, t in _active_files],
                }, 409
            cur = conn.execute(
                "UPDATE order_files SET status = ?, locked_at = '' WHERE order_id = ?",
                (new_status, order_id),
            )
            files_updated = cur.rowcount or 0
            conn.execute(
                "UPDATE orders SET status = ?, manual_status_by = ?, manual_status_at = ?"
                " WHERE id = ?",
                (new_status, by, fixed_at, order_id),
            )
            conn.commit()
        except Exception:
            conn.rollback()
            raise
        finally:
            conn.close()

    print(f"  [FIX] 订单 #{order_id} 状态人工订正: {old_status} → {new_status}"
          f"（子任务 {files_updated} 个，操作者：{by or '未记录'}）")
    if new_status in _APP.NO_LONGER_PRINTABLE_STATUSES:
        _APP._notify_order_no_longer_printable(order_id, new_status, task_ids,
                                          owner_clients, target_client)
    return {
        "success": True,
        "message": "订单状态已订正",
        "order_id": order_id,
        "status": new_status,
        "previous_status": old_status,
        "files_updated": files_updated,
        "manual_status_by": by,
        "manual_status_at": fixed_at,
    }, 200


def _manual_fix_reject_reason(cur_status, active_files=()):
    """active_files = [(子任务状态, 子任务 id), ...]；父单活跃时传空。"""
    def _lbl(st):
        return "「%s」" % _APP._STATUS_LABELS_ZH.get((st or "").strip(), (st or "").strip() or "未知")

    if active_files:
        _shown = "、".join(_lbl(s) for s, _ in list(active_files)[:4])
        return ("这单还有 %d 个子任务没结束（%s），现在订正会和设备正在跑的作业打架：等它们都结束"
                "（已完成 / 失败 / 放弃打印 / 已取消 / 被打回 / 超时）后再订正。"
                % (len(active_files), _shown))
    return ("订单当前状态是%s，不是终态，不能人工订正：还在排队、打印或预约的单会被任务分发与预约调度"
            "继续捡起来打印，这时候改状态就成了「页面说已结束、机器还在出纸」。等它变成终态"
            "（已完成 / 失败 / 放弃打印 / 已取消 / 被打回 / 超时）后再订正。" % _lbl(cur_status))


def _notify_order_no_longer_printable(order_id, status, task_ids, owner_clients, target_client=""):
    """人工订正成「不该再有纸出来」的终态后，通知设备端停止/丢弃这一单（2026-10-18 审查 🔴）。

    为什么必须发这一枪：订正只落库时，设备侧在飞的四个入口（标签页任务 / 自动打印补打队列
    `_auto_print_retry` / 攒批排队 `_stack_wait` / 预约状态机 `_scheduled_orders`）照旧会把这单
    打出来 —— 纸出来了、库里却是终态不计收益，前后端都没有一行日志。这里直接复用现成的
    `order_canceled` 链路（本地工具 `_on_cloud_order_canceled` → `_purge_canceled_print_state`
    真的清掉那四处），因此**旧版客户端（≤4.5.24）不认 reason/status 也照样清理**，
    后端热部署即刻对线上存量客户端生效；`reason`/`status` 只给新版客户端做准确文案
    （顾客主动取消的事件不带这两个字段）。

    发给谁：先给「摸过这单的设备」（子任务 operator_client / last_operator_client）与订单目标设备
    （orders.target_client）中在线的；一个都不在线 → 兜底广播给在线接单设备（在无关设备上清理是空操作，
    只会多一行状态提示）。每个 sid 只发一次；通知失败只记日志，不影响订正本身的成功回执。

    **离线设备收不到这一枪，且这是被允许的**（2026-10-18 用户口径「设备是最终裁决者」）：
    它本地标签页里那单仍会被打出来 —— 那就按设备回报记 sent（on_print_success 会覆盖云端的
    人工终态）。所以这条链路的目标是「在线设备别浪费纸」，不是「绝对不许出纸」；无需为离线场景兜底。
    """
    try:
        order_no = int(order_id)
    except (TypeError, ValueError):
        return
    candidates = []
    seen = set()
    for cid in list(owner_clients or []) + ([target_client] if target_client else []):
        cid = (cid or "").strip()
        if cid and cid not in seen:
            seen.add(cid)
            candidates.append(cid)

    def _sid_of(client_id):
        with _APP.printer_clients_lock:
            info = _APP.printer_clients.get(client_id)
        return info["sid"] if info else None

    targets = []
    for cid in candidates:
        sid = _sid_of(cid)
        if sid:
            targets.append((cid, sid))
    if not targets:
        claiming = set(_APP.get_claiming_device_ids())
        for cid in _APP.get_active_clients():
            if cid in seen or cid not in claiming:
                continue
            seen.add(cid)
            sid = _sid_of(cid)
            if sid:
                targets.append((cid, sid))

    payload = {
        "order_id": order_no,
        "task_ids": list(task_ids or []),
        "reason": "manual_fix",
        "status": status,
    }
    for cid, sid in targets:
        try:
            _APP.socketio.emit("order_canceled", payload, to=sid)
            print(f"  [FIX] 已通知打印机 {cid}: 订单 #{order_no} 已订正为 {status}，本机不得再打印")
        except Exception as e:
            print(f"  [FIX] 通知打印机 {cid} 失败: {e}")
    if not targets:
        print(f"  [FIX] 订单 #{order_no} 订正为 {status}: 无在线设备可通知"
              f"（离线设备本地标签页里的这单仍需人工删除，否则仍可能被打出来）")


_EXPORT_NAMES = (
    "OrderIdentity",
    "_apply_manual_order_status",
    "_cancel_order_core",
    "_create_order_core",
    "_duplicate_order_response",
    "_find_order_by_client_request_id",
    "_manual_fix_reject_reason",
    "_notify_order_no_longer_printable",
    "_order_is_canceled",
    "_order_view_dict",
    "_plan_order_files",
    "aggregate_order_status",
    "aggregate_status_from_statuses",
    "calc_wait_seconds",
    "expire_stale_queued_orders",
    "expire_stale_scheduled_orders",
    "generate_order_number",
    "order_status_reason",
    "refresh_order_status",
    "release_stuck_frozen_orders",
)
