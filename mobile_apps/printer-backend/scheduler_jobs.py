# -*- coding: utf-8 -*-
"""定时任务函数：许可密钥清理、测试设备清理、下载码轮换、滞留 printing 恢复、预留单清理（B7 自 app.py 迁出，纯搬运）。

2026-12-22 单文件巨石拆分：自 app.py 纯搬运。对外 URL / 响应 / 事务边界不变。
依赖解析：本模块内的函数/类互相直接用名字；对 app.py 仍保留的全局（配置、锁、其他模块函数）
一律通过 ``_APP.<name>`` 在调用时动态读取，保证测试 monkeypatch 与运行时重赋值语义等价。
"""
from __future__ import annotations

from datetime import datetime, timedelta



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
    raise RuntimeError("scheduler_jobs 必须由 app.py 导入（依赖 app 模块动态解析）")

def _seen_dt(value) -> datetime | None:
    """解析 devices.json 里的时间串（容错：拿不到就 None，调用方按"不满足条件"处理）。"""
    try:
        return datetime.strptime(str(value or "").strip(), "%Y-%m-%d %H:%M:%S")
    except (TypeError, ValueError):
        return None


def purge_test_devices() -> int:
    """定时清理：把**离线**的测试设备连僵尸接单记录一起删掉（在线的一律不动）。

    为什么必须自动清：联调/冒烟脚本每次运行都可能注册新 client_id，人不会记得去授权页点删除，
    攒起来就是几十台"测试设备"（2026-10 现场：48 台）。删除是幂等的 —— 真机再连会自动重登，
    而测试设备本就该消失。返回删除台数。"""
    try:
        devices = _APP.load_devices()
        online = set(_APP.get_active_clients())
        targets = [cid for cid in devices if _APP.is_test_device_id(cid) and cid not in online]
        return len(_APP._delete_devices(targets, reason="定时清理测试设备"))
    except Exception as e:
        print(f"[DEV] 清理测试设备异常: {e}")
        return 0


def cleanup_expired_license_keys():
    """清理已过期且未使用的许可密钥 / 个人认证密钥（超过 1 小时）"""
    cutoff = (datetime.now() - timedelta(hours=1)).strftime("%Y-%m-%d %H:%M:%S")
    conn = _APP.get_user_db()
    conn.execute("DELETE FROM license_keys WHERE used_by IS NULL AND expires_at < ?", (cutoff,))
    conn.execute("DELETE FROM bind_keys WHERE status = 'unused' AND expires_at < ?", (cutoff,))
    conn.commit()
    conn.close()


def rotate_due_download_codes():
    """APScheduler 每 10 分钟：内部码到期自动换新 + 清理过期令牌记录。"""
    conn = None
    try:
        conn = _APP.get_user_db()
        now = _APP._dl_now()
        now_str = _APP._dl_fmt(now)
        row = _APP._dl_current_internal(conn)
        if row is None:
            _nid, code = _APP._dl_new_internal(conn, by="system")
            print(f"[下载码] 已初始化内部下载码 {_APP._dl_format_code(code)}")
        elif _APP._dl_row_status(row, now_str) == "expired" and (row["mode"] or "periodic") == "periodic":
            _nid, code = _APP._dl_rotate_internal(conn, row, by="system")
            print(f"[下载码] 内部下载码到期，已自动轮换为 {_APP._dl_format_code(code)}")
        # 过渡期结束的旧码正式作废（记录保留，作废不等于删除）
        conn.execute(
            "UPDATE download_codes SET status = 'expired' WHERE status = 'active'"
            " AND superseded_by IS NOT NULL AND expires_at IS NOT NULL AND expires_at <= ?",
            (now_str,))
        # 令牌记录只留 7 天（审计够用，别把 users.db 撑大）
        conn.execute("DELETE FROM download_grants WHERE created_at < ?",
                     (_APP._dl_fmt(now - timedelta(days=7)),))
        conn.commit()
    except Exception as e:  # noqa: BLE001
        print(f"[下载码] 轮换任务异常: {type(e).__name__}: {e}")
    finally:
        if conn is not None:
            try:
                conn.close()
            except Exception:
                pass


def recover_stale_printing_tasks():
    """启动时（Gunicorn `post_worker_init`）的 printing 残留检查。

    🟡11（2026-11-10 体检）：这里原来是**无条件**把所有 `printing` 翻回 `queued`，
    既不看设备是否还在打、也不清 `operator_client`。后果：后端一重启，正好赶上某台
    设备在打一叠手动双面/攒批，任务被判成「崩溃残留」重推 → 同一批纸再出一遍。

    现在一律交给 `recover_orphaned_printing_tasks()`：它按「锁多久没刷新 + 设备是否
    在线 + 30 分钟硬上限」判断，在线且未超上限的任务留给设备自己收尾。
    保留这个函数名是因为 `gunicorn_config.post_worker_init()` 直接 import 它。
    """
    try:
        _APP.recover_orphaned_printing_tasks()
    except Exception as e:
        print(f"  [RECOVER] 启动时 printing 残留检查失败（不阻塞启动）: {e}")
    return 0


def cleanup_abandoned_reserved_orders():
    """清理超过 30 分钟仍未提交的 reserved 占位订单。
    场景：用户在本地工具中点击了"复制"（分配了订单号）但从未点击"开始打印"，
    或者获取订单号后离线了且从未同步成功。
    纯占位单（未配置任何文件/子任务，file 仍为‘（预留位置）’、total_price=0）没有归属与金额，
    直接删除整行，避免留下 owner_name 为空、统计口径外的“无归属 abandoned”残留订单。"""
    cutoff = (datetime.now() - timedelta(minutes=30)).strftime("%Y-%m-%d %H:%M:%S")
    conn = _APP.get_db()
    try:
        # 先删除纯占位单（从未配置文件/子任务，无金额）→ 不留无归属残留
        cursor = conn.execute(
            """DELETE FROM orders WHERE status = 'reserved'
               AND created_at < ?
               AND file = '（预留位置）'
               AND total_price <= 0
               AND NOT EXISTS (SELECT 1 FROM order_files f WHERE f.order_id = orders.id)""",
            (cutoff,),
        )
        count = cursor.rowcount
        if count > 0:
            conn.commit()
            print(f"[CLEANUP] 已删除 {count} 个超时纯占位订单（无归属残留）")
        # 剩余带配置的 reserved（含复制价格后完整预留的订单）标记 abandoned，子任务同步置 abandoned
        cursor2 = conn.execute(
            "UPDATE orders SET status = 'abandoned' WHERE status = 'reserved' AND created_at < ?",
            (cutoff,),
        )
        count2 = cursor2.rowcount
        if count2 > 0:
            conn.execute(
                "UPDATE order_files SET status = 'abandoned'"
                " WHERE order_id IN (SELECT id FROM orders WHERE status = 'abandoned'"
                "   AND created_at < ?) AND status NOT IN ('sent', 'failed', 'timeout', 'canceled')",
                (cutoff,),
            )
            conn.commit()
            print(f"[CLEANUP] 已将 {count2} 个超时 reserved 订单标记为 abandoned（含子任务）")
    except Exception as e:
        conn.rollback()
        print(f"[CLEANUP] 清理 reserved 订单失败: {e}")
    finally:
        conn.close()


_EXPORT_NAMES = (
    "_seen_dt",
    "cleanup_abandoned_reserved_orders",
    "cleanup_expired_license_keys",
    "purge_test_devices",
    "recover_stale_printing_tasks",
    "rotate_due_download_codes",
)


def register_scheduler_jobs(scheduler):
    """注册全部定时任务（原 app.py __main__ 直跑分支的 add_job 清单；id 与 gunicorn_config 对齐）。"""
    scheduler.add_job(_APP.process_pending_orders, "interval", seconds=30, id="scan_orders")
    scheduler.add_job(_APP.process_scheduled_orders, "interval", seconds=30, id="scan_scheduled")
    scheduler.add_job(_APP.check_printing_timeout, "interval", seconds=60, id="check_timeout")
    scheduler.add_job(cleanup_expired_license_keys, "interval", minutes=10, id="cleanup_licenses")
    scheduler.add_job(rotate_due_download_codes, "interval", minutes=10, id="rotate_dl_codes")
    scheduler.add_job(_APP.cleanup_expired_files, "interval", minutes=10, id="cleanup_files")
    scheduler.add_job(_APP.recover_orphaned_printing_tasks, "interval", minutes=2, id="recover_orphans")
    scheduler.add_job(_APP.recover_stale_downloading, "interval", minutes=2, id="recover_stale_downloads")
    scheduler.add_job(cleanup_abandoned_reserved_orders, "interval", minutes=5, id="cleanup_reserved")
    scheduler.add_job(_APP.expire_stale_queued_orders, "interval", minutes=10, id="expire_stale_queued")
    # 预约单到点后长期没人打出来（目标设备一直不出现）也要超时取消，否则
    # scheduled/waiting 在 cleanup_expired_files 里算「活跃」⇒ 文件永久钉在服务器上。
    scheduler.add_job(_APP.expire_stale_scheduled_orders, "interval", minutes=10,
                      id="expire_stale_scheduled")
    # 测试设备（联调/冒烟脚本注册的 debug-* 等）离线后自动清掉，避免授权页越积越多
    scheduler.add_job(purge_test_devices, "interval", minutes=30, id="purge_test_devices")
    # 改价失败的单在这里补算（幂等，算完清 needs_repricing）
    scheduler.add_job(_APP.resync_pending_prices, "interval", minutes=10, id="resync_prices")
    # 冻结的预约单自愈（file_ready 从此不来的情形），冻结超 30 分钟就解冻/标超时
    scheduler.add_job(_APP.release_stuck_frozen_orders, "interval", minutes=5,
                      id="release_stuck_frozen")
