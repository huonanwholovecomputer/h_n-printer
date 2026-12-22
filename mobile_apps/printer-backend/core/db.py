# -*- coding: utf-8 -*-
"""核心数据库模块：get_db / get_user_db / init_db 建表与幂等迁移。

2026-12-22 单文件巨石拆分 B2：自 app.py 纯搬运。对外 URL / 响应 / 事务边界不变。
依赖解析：本模块内的函数/类互相直接用名字；对 app.py 仍保留的全局（配置、锁、其他模块函数）
一律通过 ``_APP.<name>`` 在调用时动态读取，保证测试 monkeypatch 与运行时重赋值语义等价。
"""
from __future__ import annotations

import os
import copy
import base64
import glob
import hashlib
import hmac
import io
import json
import logging
import shutil
import socket
import sqlite3
import string
import secrets
import subprocess
import sys
import tempfile
import threading
import time
import uuid
import math
import re
import urllib.parse
from collections import OrderedDict, defaultdict
from datetime import datetime, timedelta
from functools import wraps
from urllib import request as urlrequest, parse as urlparse

from apscheduler.schedulers.background import BackgroundScheduler
from flask import Flask, g, request, jsonify, send_file, redirect, Response
from flask_socketio import SocketIO, emit, disconnect, join_room
from flask_cors import CORS
import requests

from itsdangerous import URLSafeTimedSerializer, BadSignature, SignatureExpired
from werkzeug.exceptions import HTTPException
from werkzeug.middleware.proxy_fix import ProxyFix

# S3-04（DS-24）：文件访问审计（谁、读了哪个文件、何时）。
# 独立模块：不 import Flask、不依赖 app 的任何全局量；坏了也只影响"记不记"，不影响主流程。
import file_audit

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
    raise RuntimeError("core.db 必须由 app.py 导入（依赖 app 模块动态解析）")

def get_db_conn():
    """独立的数据库连接，不依赖 Flask 应用上下文，专供后台线程和加锁事务使用"""
    conn = sqlite3.connect(_APP.DATABASE, timeout=30)
    conn.row_factory = sqlite3.Row
    conn.execute("PRAGMA busy_timeout = 30000")
    return conn


def get_db():
    # timeout=30 + busy_timeout=30000：多线程并发写冲突时，写者最多等待 30s
    # 而不是立即抛出 sqlite3.OperationalError: database is locked。
    # （配合 init_db() 中开启的 WAL 模式，可彻底消除绝大多数锁冲突。）
    conn = sqlite3.connect(_APP.DATABASE, timeout=30)
    conn.row_factory = sqlite3.Row
    conn.execute("PRAGMA busy_timeout = 30000")
    return conn


def get_user_db():
    """独立的用户数据库连接（users / license_keys 表）"""
    conn = sqlite3.connect(_APP.USER_DATABASE, timeout=30)
    conn.row_factory = sqlite3.Row
    conn.execute("PRAGMA busy_timeout = 30000")
    return conn


def _retry_on_lock(fn, *args, max_attempts=3, **kwargs):
    """在 database is locked 错误时自动重试（指数退避：0.2s / 0.4s / 0.8s）。
    后端两个写路径（pull_queued_orders 的 HTTP handler 和 APScheduler 的
    process_pending_orders）可能在并发的协程/线程中同时写入 order_files，
    即使 WAL 模式下也会短暂互斥。重试让冲突方自动等待而非报 500。"""
    import random
    for attempt in range(max_attempts):
        try:
            return fn(*args, **kwargs)
        except sqlite3.OperationalError as e:
            if "locked" in str(e).lower() and attempt < max_attempts - 1:
                delay = 0.2 * (2 ** attempt) + random.uniform(0, 0.05)
                time.sleep(delay)
                continue
            raise


def _cleanup_once_on_startup():
    """S1-03：**启动时**也做一次过期清理（原来只有 10 分钟定时任务）。

    计划 §S1-03 要求"启动 + 定时双触发"：门店机/服务器重启后，到期文件不必再等一个
    定时周期；也避免"进程长期不重启、定时任务被跳过"时保留期形同虚设。
    """
    # S3-02 迁移演练（ops/db_migration_drill.py）：演练副本不搬 uploads 目录，启动清理会把
    # 所有 files 行当成"物理文件已消失的幽灵"删掉 ⇒ 行数比对失去意义。演练只需要验证
    # schema/迁移本身，用显式环境变量跳过（正常启动/生产**不会**设置它）。
    if os.environ.get("HN_DRILL_MODE") == "1":
        print("  [DRILL] HN_DRILL_MODE=1：跳过启动清理（迁移演练副本无 uploads）")
        return None

    def _run():
        try:
            _APP.cleanup_expired_files()
            print("  [CLEANUP] 启动时过期清理完成")
        except Exception as e:  # noqa: BLE001
            print(f"  [CLEANUP] 启动时过期清理失败: {type(e).__name__}: {e}")
    t = threading.Thread(target=_run, name="startup-cleanup", daemon=True)
    t.start()
    return t


def _build_md5_index_in_background():
    """S1-10：把"扫全盘算 MD5"移出启动关键路径。

    原实现每次启动都在 init_db 里同步跑 build_md5_index()（逐文件读全量算 MD5）——
    文件数一多，重启到可服务的时间随文件数线性变长（计划 §S1-10）。现在放后台线程：
    服务先起来，索引补全在后台完成。并发安全：上传侧只读索引、写入走 `_md5_index_lock`；
    后台补全期间上传去重可能漏掉"尚未入索引"的老文件（最多多存一份，不会丢数据）。
    """
    if os.environ.get("HN_DRILL_MODE") == "1":
        print("  [DRILL] HN_DRILL_MODE=1：跳过 MD5 索引补全（演练副本无 uploads）")
        return None

    def _run():
        try:
            _APP.build_md5_index()
            print("  [MD5] 后台索引补全完成")
        except Exception as e:  # noqa: BLE001
            print(f"  [MD5] 后台索引补全失败: {type(e).__name__}: {e}")
    t = threading.Thread(target=_run, name="md5-index-builder", daemon=True)
    t.start()
    return t


def init_db():
    os.makedirs(_APP.UPLOAD_DIR, exist_ok=True)
    os.makedirs(_APP.AVATAR_DIR, exist_ok=True)

    # 构建/补全 MD5 文件索引（用于上传去重）—— S1-10：改后台线程，不阻塞启动
    _APP._build_md5_index_in_background()

    conn = _APP.get_db()
    user_conn = _APP.get_user_db()
    for db_conn, db_name in [(conn, "orders.db"), (user_conn, "users.db")]:
        try:
            db_conn.execute("PRAGMA journal_mode = WAL")
        except sqlite3.OperationalError as e:
            print(f"  [WARN] {db_name} 开启 WAL 模式失败: {e}")
        db_conn.commit()
    conn.execute(
        """
        CREATE TABLE IF NOT EXISTS files (
            id            TEXT PRIMARY KEY,
            original_name TEXT    NOT NULL,
            saved_name    TEXT    NOT NULL,
            path          TEXT    NOT NULL,
            size          INTEGER NOT NULL,
            created_at    TEXT    NOT NULL
        )
        """
    )
    conn.execute(
        """
        CREATE TABLE IF NOT EXISTS orders (
            id               INTEGER PRIMARY KEY AUTOINCREMENT,
            file_id          TEXT,
            file             TEXT    NOT NULL,
            copies           INTEGER NOT NULL,
            status           TEXT    NOT NULL DEFAULT 'printing',
            created_at       TEXT    NOT NULL,
            openid           TEXT    DEFAULT '',
            duplex           TEXT    DEFAULT 'on',
            page_count       INTEGER DEFAULT 1,
            price_per_page   REAL    DEFAULT 0.25,
            total_price      REAL    DEFAULT 0,
            is_free          INTEGER DEFAULT 0,
            manual_status_by TEXT    DEFAULT '',
            manual_status_at TEXT    DEFAULT '',
            FOREIGN KEY (file_id) REFERENCES files(id)
        )
        """
    )

    # 兼容旧数据库：添加可能不存在的新列（如果已存在则跳过）
    # 旧列（v1 迁移）
    for col, col_type, default in [
        ("openid", "TEXT", "''"),
        ("duplex", "TEXT", "'on'"),
    ]:
        try:
            conn.execute(f"ALTER TABLE orders ADD COLUMN {col} {col_type} DEFAULT {default}")
            conn.commit()
        except sqlite3.OperationalError:
            pass

    # 新列（v2 统计系统迁移）
    for col, col_type, default in [
        ("page_count", "INTEGER", "1"),
        ("price_per_page", "REAL", "0.25"),
        ("total_price", "REAL", "0"),
        ("is_free", "INTEGER", "0"),
    ]:
        try:
            conn.execute(f"ALTER TABLE orders ADD COLUMN {col} {col_type} DEFAULT {default}")
            conn.commit()
        except sqlite3.OperationalError:
            pass

    # v3 迁移：删除预约字段（SQLite 3.35+ 支持 DROP COLUMN）
    for col in ["reservation_date", "reservation_time"]:
        try:
            conn.execute(f"ALTER TABLE orders DROP COLUMN {col}")
            conn.commit()
            print(f"  已删除旧字段: {col}")
        except sqlite3.OperationalError:
            pass  # 字段不存在或 SQLite 版本不支持，忽略

    # v20 迁移：订单备注（用户提交时填写，≤100 字）
    try:
        conn.execute("ALTER TABLE orders ADD COLUMN remark TEXT DEFAULT ''")
        conn.commit()
        print("  已添加 orders.remark 列")
    except sqlite3.OperationalError:
        pass

    # ============ 用户数据库 (users.db) ============
    # 用户表
    user_conn.execute(
        """
        CREATE TABLE IF NOT EXISTS users (
            openid      TEXT PRIMARY KEY,
            nickname    TEXT DEFAULT '',
            avatar_path TEXT DEFAULT '',
            updated_at  TEXT NOT NULL
        )
        """
    )
    try:
        user_conn.execute("ALTER TABLE users ADD COLUMN role TEXT DEFAULT 'guest'")
        user_conn.commit()
        print("  已添加 users.role 列")
    except sqlite3.OperationalError:
        pass
    try:
        user_conn.execute("ALTER TABLE users ADD COLUMN temp_until TEXT DEFAULT NULL")
        user_conn.commit()
        print("  已添加 users.temp_until 列")
    except sqlite3.OperationalError:
        pass
    try:
        user_conn.execute("ALTER TABLE users ADD COLUMN theme_mode TEXT DEFAULT 'auto'")
        user_conn.commit()
        print("  已添加 users.theme_mode 列")
    except sqlite3.OperationalError:
        pass

    # 许可密钥表
    user_conn.execute(
        """
        CREATE TABLE IF NOT EXISTS license_keys (
            id               INTEGER PRIMARY KEY AUTOINCREMENT,
            key              TEXT    UNIQUE NOT NULL,
            created_by       TEXT    NOT NULL,
            used_by          TEXT    DEFAULT NULL,
            validity_minutes INTEGER NOT NULL,
            created_at       TEXT    NOT NULL,
            expires_at       TEXT    NOT NULL,
            used_at          TEXT    DEFAULT NULL
        )
        """
    )
    try:
        user_conn.execute("ALTER TABLE license_keys ADD COLUMN type TEXT DEFAULT 'temp'")
        user_conn.commit()
        print("  已添加 license_keys.type 列")
    except sqlite3.OperationalError:
        pass
    try:
        user_conn.execute("ALTER TABLE license_keys ADD COLUMN order_id INTEGER DEFAULT NULL")
        user_conn.commit()
        print("  已添加 license_keys.order_id 列")
    except sqlite3.OperationalError:
        pass
    # 密钥生命周期状态：unused → used → revoked/finished/archived。
    # 已使用的密钥作为授权记录永久保留，绝不硬删；作废/结束只改状态。
    try:
        user_conn.execute("ALTER TABLE license_keys ADD COLUMN status TEXT DEFAULT 'used'")
        user_conn.commit()
        print("  已添加 license_keys.status 列")
    except sqlite3.OperationalError:
        pass
    # 迁移纠偏：已使用（used_by 非空）的行保持 used，未使用的行标记 unused
    user_conn.execute("UPDATE license_keys SET status = 'unused' WHERE used_by IS NULL")
    user_conn.commit()

    # ── 安装包下载码（COS 分发闸门）──────────────────────────────────────
    # 设计要点：下载码只换「一次性下载令牌」，令牌再换「COS 预签名直链」；
    # COS 桶本身改成私有读，桶里没有公开链接可用，所以绕过路径只有三种，
    # 全部在 /api/dl/grant 里挡住（旧客户端、直连对象名、无码人工访问）。
    #   family=internal  内部工作人员长期用的那一个码（自动轮换，可永不过期）
    #   family=temp      临时码（给某个人一次下载，默认 24h / 1 次 / 1 设备）
    user_conn.execute(
        """
        CREATE TABLE IF NOT EXISTS download_codes (
            id                INTEGER PRIMARY KEY AUTOINCREMENT,
            code              TEXT    UNIQUE NOT NULL,
            family            TEXT    NOT NULL DEFAULT 'temp',
            mode              TEXT    NOT NULL DEFAULT 'periodic',
            created_by        TEXT    NOT NULL DEFAULT '',
            created_at        TEXT    NOT NULL,
            expires_at        TEXT    DEFAULT NULL,
            rotate_every_days INTEGER DEFAULT 0,
            grace_hours       INTEGER DEFAULT 0,
            max_uses          INTEGER DEFAULT NULL,
            max_devices       INTEGER DEFAULT NULL,
            used_count        INTEGER NOT NULL DEFAULT 0,
            device_count      INTEGER NOT NULL DEFAULT 0,
            status            TEXT    NOT NULL DEFAULT 'active',
            superseded_by     INTEGER DEFAULT NULL,
            note              TEXT    DEFAULT '',
            revoked_at        TEXT    DEFAULT NULL,
            revoked_by        TEXT    DEFAULT NULL,
            last_used_at      TEXT    DEFAULT NULL
        )
        """
    )
    user_conn.execute(
        "CREATE INDEX IF NOT EXISTS idx_dl_codes_family ON download_codes(family, status)"
    )
    user_conn.execute(
        """
        CREATE TABLE IF NOT EXISTS download_grants (
            id          INTEGER PRIMARY KEY AUTOINCREMENT,
            token_hash  TEXT    UNIQUE NOT NULL,
            code_id     INTEGER NOT NULL,
            version     TEXT    NOT NULL,
            hwid        TEXT    DEFAULT '',
            ip          TEXT    DEFAULT '',
            ua          TEXT    DEFAULT '',
            created_at  TEXT    NOT NULL,
            expires_at  TEXT    NOT NULL,
            consumed_at TEXT    DEFAULT NULL,
            hit_count   INTEGER NOT NULL DEFAULT 0
        )
        """
    )
    user_conn.execute(
        "CREATE INDEX IF NOT EXISTS idx_dl_grants_code ON download_grants(code_id, created_at)"
    )
    # 通用开关表（下载通道总闸等；value 一律存字符串，读时自行解释）
    user_conn.execute(
        """
        CREATE TABLE IF NOT EXISTS app_flags (
            name       TEXT PRIMARY KEY,
            value      TEXT    NOT NULL DEFAULT '',
            updated_at TEXT    NOT NULL DEFAULT '',
            updated_by TEXT    NOT NULL DEFAULT ''
        )
        """
    )
    user_conn.commit()

    # 用户移除记录（被谁、何时移除；重新授权时清空，密钥记录仍保留）
    try:
        user_conn.execute("ALTER TABLE users ADD COLUMN removed_at TEXT DEFAULT NULL")
        user_conn.commit()
        print("  已添加 users.removed_at 列")
    except sqlite3.OperationalError:
        pass
    try:
        user_conn.execute("ALTER TABLE users ADD COLUMN removed_by TEXT DEFAULT NULL")
        user_conn.commit()
        print("  已添加 users.removed_by 列")
    except sqlite3.OperationalError:
        pass

    # 微信账号绑定：dev 设备账号 → 微信 openid（个人认证密钥绑定后写入）
    try:
        user_conn.execute("ALTER TABLE users ADD COLUMN bound_openid TEXT DEFAULT ''")
        user_conn.commit()
        print("  已添加 users.bound_openid 列")
    except sqlite3.OperationalError:
        pass

    # S1-03：客户自选保留期（0 = 用全局默认；>0 = created_at + N 小时到期）
    try:
        conn.execute("ALTER TABLE files ADD COLUMN retention_hours INTEGER DEFAULT 0")
        conn.commit()
        print("  已添加 files.retention_hours 列（S1-03 客户自选保留期）")
    except sqlite3.OperationalError:
        pass

    # S1-06：会话版本号 —— "退出全部设备"递增它，旧 token 立即失效（jti/ver 吊销的锚点）。
    # ⚠ 刻意**不**放 users 表：guest 设备账号（device_login 的 dev_ 前缀）在 users 表里
    # 根本没有行（惰性注册，见 device_login 的注释），改 users 列会 UPDATE 0 行 ⇒ 版本
    # 永远停在 0、"退出全部设备"对它们静默失效。独立表对"有行/无行"两种账号一视同仁。
    user_conn.execute(
        """
        CREATE TABLE IF NOT EXISTS token_versions (
            openid     TEXT PRIMARY KEY,
            version    INTEGER NOT NULL DEFAULT 0,
            updated_at TEXT    NOT NULL DEFAULT ''
        )
        """)
    user_conn.commit()

    # 个人认证密钥表：微信账号生成 → APP 设备兑换，完成身份绑定。
    # 与 license_keys 语义分离（授权 vs 身份），已使用的记录作为绑定历史永久保留。
    user_conn.execute(
        """
        CREATE TABLE IF NOT EXISTS bind_keys (
            id         INTEGER PRIMARY KEY AUTOINCREMENT,
            key        TEXT    UNIQUE NOT NULL,
            created_by TEXT    NOT NULL,
            created_at TEXT    NOT NULL,
            expires_at TEXT    NOT NULL,
            status     TEXT    NOT NULL DEFAULT 'unused',
            used_by    TEXT    DEFAULT NULL,
            used_at    TEXT    DEFAULT NULL
        )
        """
    )
    user_conn.commit()
    user_conn.close()

    # v5 迁移：订单附加服务字段（派送/紧急/首页/地址）
    for col, col_type, default in [
        ("delivery_enabled", "INTEGER", "0"),
        ("delivery_location", "TEXT", "''"),
        ("delivery_percentage", "REAL", "0"),
        ("urgency", "TEXT", "'低'"),
        ("urgency_price", "REAL", "0"),
        ("cover_page", "INTEGER", "0"),
        ("cover_page_price", "REAL", "0.10"),
        ("pickup_address", "TEXT", "''"),
    ]:
        try:
            conn.execute(f"ALTER TABLE orders ADD COLUMN {col} {col_type} DEFAULT {default}")
            conn.commit()
            print(f"  已添加 orders.{col} 列")
        except sqlite3.OperationalError:
            pass

    # v6 迁移：无障碍打印标记
    try:
        conn.execute("ALTER TABLE orders ADD COLUMN auto_print INTEGER DEFAULT 0")
        conn.commit()
        print("  已添加 orders.auto_print 列")
    except sqlite3.OperationalError:
        pass

    # v19 迁移：无障碍打印预约形式（立即/指定时间/倒计时 → 折算为绝对时间 scheduled_at）
    for col, col_type, default in [
        ("schedule_mode", "TEXT", "'now'"),      # now | at | countdown
        ("scheduled_at", "TEXT", "''"),          # 绝对时间 "%Y-%m-%d %H:%M:%S"，仅预约单有值
        ("schedule_frozen", "INTEGER", "0"),     # 1 = 到点文件未就绪，已冻结暂停
        # 冻结发生的时刻（🔴13 自愈用）：旧行没有值 ⇒ 用 scheduled_at/created_at 兜底判断
        ("schedule_frozen_at", "TEXT", "''"),
    ]:
        try:
            conn.execute(f"ALTER TABLE orders ADD COLUMN {col} {col_type} DEFAULT {default}")
            conn.commit()
            print(f"  已添加 orders.{col} 列")
        except sqlite3.OperationalError:
            pass

    # v21 迁移（2026-11）：人工订正留痕 —— 谁在什么时候把订单订正成了终态。
    # 为什么另开两列而不是复用 reject_reason：订正人/订正时间属于**订单级审计**，
    # reject_reason 是子任务级的"为什么没打出来"；两者在订单详情里并排展示（status_reason
    # 由子任务 reject_reason 汇总而来），混在一列会让"设备迟到成功救回"时的清理逻辑失真。
    for col, col_type, default in [
        ("manual_status_by", "TEXT", "''"),   # 订正操作者昵称（≤32 字符，空 = 非人工订正）
        ("manual_status_at", "TEXT", "''"),   # 订正时刻（服务器时间 YYYY-MM-DD HH:MM:SS）
    ]:
        try:
            conn.execute(f"ALTER TABLE orders ADD COLUMN {col} {col_type} DEFAULT {default}")
            conn.commit()
            print(f"  已添加 orders.{col} 列")
        except sqlite3.OperationalError:
            pass

    # v22 迁移（2026-11）：订单**归属用户**人工调整的留痕 —— 与 v21 同款理由：
    # 谁在什么时候把这一单改到了哪个用户名下（空 = 非人工调整；审计列不复用 reject_reason）。
    for col, col_type, default in [
        ("manual_user_by", "TEXT", "''"),   # 调整操作者昵称（≤32 字符）
        ("manual_user_at", "TEXT", "''"),   # 调整时刻（服务器时间 YYYY-MM-DD HH:MM:SS）
    ]:
        try:
            conn.execute(f"ALTER TABLE orders ADD COLUMN {col} {col_type} DEFAULT {default}")
            conn.commit()
            print(f"  已添加 orders.{col} 列")
        except sqlite3.OperationalError:
            pass

    # v5 迁移：订单文件子任务表（一次提交可包含多个文件，每个文件独立份数/状态）
    conn.execute(
        """
        CREATE TABLE IF NOT EXISTS order_files (
            id             INTEGER PRIMARY KEY AUTOINCREMENT,
            order_id       INTEGER NOT NULL,
            file_id        TEXT,
            file_name      TEXT    NOT NULL,
            copies         INTEGER DEFAULT 1,
            page_count     INTEGER DEFAULT 1,
            price_per_page REAL    DEFAULT 0.25,
            total_price    REAL    DEFAULT 0,
            is_free        INTEGER DEFAULT 0,
            status         TEXT    NOT NULL DEFAULT 'printing',
            created_at     TEXT    NOT NULL
        )
        """
    )

    # v6 迁移：order_files 添加 page_range 列（指定打印页码范围，如 "1-5,7,9"）
    try:
        conn.execute("ALTER TABLE order_files ADD COLUMN page_range TEXT DEFAULT ''")
        conn.commit()
        print("  已添加 order_files.page_range 列")
    except sqlite3.OperationalError:
        pass

    # v7 迁移：order_files 添加 operator_client 列（记录领取任务的打印机客户端 ID）
    try:
        conn.execute("ALTER TABLE order_files ADD COLUMN operator_client TEXT DEFAULT ''")
        conn.commit()
        print("  已添加 order_files.operator_client 列（用于记录领取任务的打印机）")
    except sqlite3.OperationalError:
        pass  # 字段已存在

    # v8 迁移：order_files 添加 duplex 列（双面打印模式从订单级下沉到文件级）
    try:
        conn.execute("ALTER TABLE order_files ADD COLUMN duplex TEXT DEFAULT 'on'")
        conn.commit()
        print("  已添加 order_files.duplex 列（文件级双面打印模式）")
    except sqlite3.OperationalError:
        pass  # 字段已存在

    # v7.29 迁移（2026-12-01 排序与集合）：order_files 加「顺序 + 集合」三列。
    #   sort_index   INTEGER DEFAULT 0  —— 提交时文件在本单里的顺序（0 = 旧数据，按 id 兜底）
    #   bundle_id    TEXT    DEFAULT '' —— 集合标识（同一单内唯一；空 = 不属于任何集合）
    #   bundle_label TEXT    DEFAULT '' —— 集合显示名（"集合 1"）
    # 为什么放在 order_files 而不是 orders：一个订单里每个文件自己排序、自己属于哪个集合；
    # 旧行三列全默认值 ⇒ `ORDER BY sort_index ASC, id ASC` 与历史 `ORDER BY id ASC` 等价。
    try:
        _of_cols = [r[1] for r in conn.execute("PRAGMA table_info(order_files)").fetchall()]
        _added_order = False
        if "sort_index" not in _of_cols:
            conn.execute("ALTER TABLE order_files ADD COLUMN sort_index INTEGER DEFAULT 0")
            _added_order = True
        if "bundle_id" not in _of_cols:
            conn.execute("ALTER TABLE order_files ADD COLUMN bundle_id TEXT DEFAULT ''")
            _added_order = True
        if "bundle_label" not in _of_cols:
            conn.execute("ALTER TABLE order_files ADD COLUMN bundle_label TEXT DEFAULT ''")
            _added_order = True
        if _added_order:
            conn.commit()
            print("  已添加 order_files.sort_index / bundle_id / bundle_label 列（顺序与捆绑集合）")
    except sqlite3.OperationalError:
        pass  # 字段已存在

    # v12 迁移：orders 添加 order_number 列（HN20260720-0001 格式订单号）
    try:
        conn.execute("ALTER TABLE orders ADD COLUMN order_number TEXT DEFAULT ''")
        conn.commit()
        print("  已添加 orders.order_number 列")
    except sqlite3.OperationalError:
        pass  # 字段已存在

    # v13 迁移：files 添加 page_count 列（缓存文件页数，避免重复转换）
    try:
        conn.execute("ALTER TABLE files ADD COLUMN page_count INTEGER DEFAULT 0")
        conn.commit()
        print("  已添加 files.page_count 列")
    except sqlite3.OperationalError:
        pass  # 字段已存在

    # v14 迁移：files 添加 page_count_verified 列（页数是否经本地工具验证）
    try:
        conn.execute("ALTER TABLE files ADD COLUMN page_count_verified INTEGER DEFAULT 0")
        conn.commit()
        print("  已添加 files.page_count_verified 列")
    except sqlite3.OperationalError:
        pass

    # v15 迁移：order_files 添加 page_range_original / page_range_truncated 列
    for col, col_type, default in [
        ("page_range_original", "TEXT", "''"),
        ("page_range_truncated", "INTEGER", "0"),
    ]:
        try:
            conn.execute(f"ALTER TABLE order_files ADD COLUMN {col} {col_type} DEFAULT {default}")
            conn.commit()
            print(f"  已添加 order_files.{col} 列")
        except sqlite3.OperationalError:
            pass

    # v16 迁移：files 添加 md5 列（用于本地工具 MD5 缓存命中，避免重复下载）
    try:
        conn.execute("ALTER TABLE files ADD COLUMN md5 TEXT DEFAULT ''")
        conn.commit()
        print("  已添加 files.md5 列")
    except sqlite3.OperationalError:
        pass

    # v17 迁移：orders 添加 source 列（区分云端/本地来源）
    try:
        conn.execute("ALTER TABLE orders ADD COLUMN source TEXT DEFAULT 'cloud'")
        conn.commit()
        print("  已添加 orders.source 列")
    except sqlite3.OperationalError:
        pass

    # v18 迁移：order_files 添加 image_orientation 列（图片打印方向: auto/landscape/portrait）
    try:
        conn.execute("ALTER TABLE order_files ADD COLUMN image_orientation TEXT DEFAULT 'auto'")
        conn.commit()
        print("  已添加 order_files.image_orientation 列")
    except sqlite3.OperationalError:
        pass

    # v18 迁移：order_files 添加 reject_reason 列（打回原因）
    try:
        conn.execute("ALTER TABLE order_files ADD COLUMN reject_reason TEXT DEFAULT ''")
        conn.commit()
        print("  已添加 order_files.reject_reason 列")
    except sqlite3.OperationalError:
        pass

    # v20 迁移：order_files 添加 locked_at 列（任务被锁定/accept 的时刻，P0-1/P1-8）
    # 用于：孤儿 printing 任务回收（按锁定时间而非创建时间，避免无限 push/回退循环）
    #       与超时判定（accept 后按 accept 时刻起算反馈超时）。
    try:
        cols = [r[1] for r in conn.execute("PRAGMA table_info(order_files)").fetchall()]
        if "locked_at" not in cols:
            conn.execute("ALTER TABLE order_files ADD COLUMN locked_at TEXT DEFAULT ''")
            conn.commit()
            print("  已添加 order_files.locked_at 列")
    except sqlite3.OperationalError:
        pass  # 字段已存在

    # v21 迁移：files 添加 openid 列（文件归属校验，P2-10）
    # 每个上传都会在 files 表新建一行（MD5 去重只复用磁盘文件），openid 记录归属者，
    # 提交订单时校验 file_id 归属，防止跨用户引用他人文件。
    try:
        cols = [r[1] for r in conn.execute("PRAGMA table_info(files)").fetchall()]
        if "openid" not in cols:
            conn.execute("ALTER TABLE files ADD COLUMN openid TEXT DEFAULT ''")
            conn.commit()
            print("  已添加 files.openid 列")
    except sqlite3.OperationalError:
        pass  # 字段已存在

    # v23 迁移：orders.source 语义升级 —— cloud/local → wechat/app/local（发起端标记）。
    # 历史云端订单无法区分旧版 APP 还是小程序，统一按小程序（wechat）回填；
    # 新提交由客户端显式携带 client 字段（wechat/app）。
    cols = [r[1] for r in conn.execute("PRAGMA table_info(orders)").fetchall()]
    if "source" in cols:
        conn.execute("UPDATE orders SET source = 'wechat' WHERE source = 'cloud'")
        conn.commit()
        print("  orders.source 已升级: cloud → wechat（历史云端订单按小程序计）")

    # v22 迁移：orders 添加 client_request_id 列（提交幂等键，防双击/重试重复建单）
    # 小程序每次提交生成唯一 ID，后端对同 openid + 同 ID 且 10 分钟内的订单去重返回。
    try:
        cols = [r[1] for r in conn.execute("PRAGMA table_info(orders)").fetchall()]
        if "client_request_id" not in cols:
            conn.execute("ALTER TABLE orders ADD COLUMN client_request_id TEXT DEFAULT ''")
            conn.commit()
            print("  已添加 orders.client_request_id 列")
    except sqlite3.OperationalError:
        pass  # 字段已存在

    # v29 迁移（D5）：给幂等键 client_request_id 加**部分唯一索引**。
    # 为什么：原实现是"先查再插"（submit_order 里 SELECT 之后才 INSERT），毫秒级并发双击
    # （小程序/APP 双击、弱网自动重试）两边都查不到对方就都插入 ⇒ 重复建单 = 重复印 + 重复计费。
    # ① 先去重：同一 (openid, client_request_id) 只保留**最早**一条，其余把该列清空 ——
    #    不动订单本身、不动 order_number，这些订单只是失去幂等键（重启后新提交仍会被正确拦）；
    # ② 再建**部分**唯一索引（空串不参与索引 ⇒ 未带幂等键的提交与历史数据不受影响）。
    # 两步都幂等，重复执行安全。
    try:
        _had_idx = conn.execute(
            "SELECT 1 FROM sqlite_master WHERE type = 'index' AND name = 'idx_orders_client_req'"
        ).fetchone()
        dup_cleared = conn.execute(
            """UPDATE orders SET client_request_id = ''
               WHERE client_request_id IS NOT NULL AND client_request_id != ''
                 AND id NOT IN (SELECT MIN(id) FROM orders
                                WHERE client_request_id IS NOT NULL AND client_request_id != ''
                                GROUP BY openid, client_request_id)"""
        ).rowcount
        conn.execute(
            """CREATE UNIQUE INDEX IF NOT EXISTS idx_orders_client_req
               ON orders(openid, client_request_id) WHERE client_request_id != ''"""
        )
        conn.commit()
        if dup_cleared:
            print(f"  已清空 {dup_cleared} 条重复的 client_request_id（保留最早一条）")
        if not _had_idx:
            print("  已建立 orders 幂等键唯一索引（idx_orders_client_req）")
    except sqlite3.OperationalError as e:
        print(f"  [WARN] 幂等键唯一索引建立失败（不影响启动）: {e}")

    # v24 迁移：订单归属标记 —— 谁处理了这笔订单 + 是否为管理员自行打印。
    #   owner_name     TEXT    归属管理员姓名（本地工具下拉选择；云端订单由打印机回报时盖章）
    #   is_admin_print INTEGER 1=管理员自行打印（非顾客订单）；0=顾客订单（接单打印）
    # 首次建列后一次性迁移：历史无标记订单全部记为管理员"成员A"、管理员自行打印。
    # 注意：迁移 UPDATE 必须放在 ALTER 成功的同一分支内执行（仅在首次建列时跑一次），
    #       否则每次启动都会把新产生的未盖章云端订单（owner_name=''）错误地改记为成员A自打。
    try:
        cols = [r[1] for r in conn.execute("PRAGMA table_info(orders)").fetchall()]
        if "owner_name" not in cols and "is_admin_print" not in cols:
            conn.execute("ALTER TABLE orders ADD COLUMN owner_name TEXT DEFAULT ''")
            conn.execute("ALTER TABLE orders ADD COLUMN is_admin_print INTEGER DEFAULT 0")
            conn.commit()
            conn.execute(
                "UPDATE orders SET owner_name = '成员A', is_admin_print = 1 "
                "WHERE owner_name IS NULL OR owner_name = ''"
            )
            conn.commit()
            print("  已添加 orders.owner_name / orders.is_admin_print 列")
            print("  历史无标记订单已迁移至管理员“成员A”名下（管理员自行打印）")
    except sqlite3.OperationalError:
        pass  # 字段已存在

    # v26 迁移：orders 添加 print_started_at 列（订单实际开始打印的时刻）。
    # 用于对比「发起订单」与「订单开始打印」的时间差（数据传输/文件转换/队列等待/延迟自动打印所致）。
    # 本地工具只发 start_printing 信号不带时间，后端收到即用**服务器时钟**幂等写入（仅首次，不覆盖），
    # 与 created_at 同一时钟源 → 差值无漂移，等待时长由 calc_wait_seconds() 统一下发 wait_seconds。
    try:
        cols = [r[1] for r in conn.execute("PRAGMA table_info(orders)").fetchall()]
        if "print_started_at" not in cols:
            conn.execute("ALTER TABLE orders ADD COLUMN print_started_at TEXT DEFAULT ''")
            conn.commit()
            print("  已添加 orders.print_started_at 列")
    except sqlite3.OperationalError:
        pass  # 字段已存在

    # v27 迁移：多设备接单 —— orders 记录「目标设备」(target_client) 与「实际接收设备」(received_client)。
    #   · target_client：移动端提交时指定的可接单设备（空 = 未指定，由任一接单设备接收）
    #   · received_client：任务实际被哪台设备推送/拉取/打印（首次写入，幂等）
    #   存量订单没有接收设备记录，统一回填为历史打印机「成员B的设备（DESKTOP-REDACTED-0a1b2c3d4e）」。
    LEGACY_PRINTER_CLIENT = "DESKTOP-REDACTED-0a1b2c3d4e"
    try:
        cols = [r[1] for r in conn.execute("PRAGMA table_info(orders)").fetchall()]
        added = False
        if "received_client" not in cols:
            conn.execute("ALTER TABLE orders ADD COLUMN received_client TEXT DEFAULT ''")
            added = True
        if "target_client" not in cols:
            conn.execute("ALTER TABLE orders ADD COLUMN target_client TEXT DEFAULT ''")
            added = True
        if added:
            # 存量订单统一归属历史打印机（迁移时刻一次性回填；此后新订单由接收流程写入）
            conn.execute(
                "UPDATE orders SET received_client = ? WHERE received_client = ''",
                (LEGACY_PRINTER_CLIENT,),
            )
            conn.commit()
            print("  已添加 orders.received_client / orders.target_client 列，存量订单归属历史打印机")
    except sqlite3.OperationalError:
        pass  # 字段已存在

    # v7.40 迁移（2026-12-07 云端订单提交）：内部单「提交设备」+ 文件「上传设备」。
    #   orders.submitted_by_client：哪台设备通过 /api/publisher/orders 建的单（空 = 移动端/历史单）。
    #   files.publisher_client    ：本文件由哪台设备通过 /api/publisher/upload 上传（空 = 移动端/历史）。
    # 两列都只做「归属/审计/配额」用，不参与订单状态机；旧库自动补空串，行为不变。
    try:
        _o_cols = [r[1] for r in conn.execute("PRAGMA table_info(orders)").fetchall()]
        _f_cols = [r[1] for r in conn.execute("PRAGMA table_info(files)").fetchall()]
        _added_pub = False
        if "submitted_by_client" not in _o_cols:
            conn.execute("ALTER TABLE orders ADD COLUMN submitted_by_client TEXT DEFAULT ''")
            _added_pub = True
        if "publisher_client" not in _f_cols:
            conn.execute("ALTER TABLE files ADD COLUMN publisher_client TEXT DEFAULT ''")
            _added_pub = True
        conn.execute(
            "CREATE INDEX IF NOT EXISTS idx_orders_submitter"
            " ON orders(submitted_by_client, created_at)")
        conn.execute(
            "CREATE INDEX IF NOT EXISTS idx_files_publisher"
            " ON files(publisher_client, created_at)")
        conn.commit()
        if _added_pub:
            print("  已添加 orders.submitted_by_client / files.publisher_client 列（提交云端订单）")
    except sqlite3.OperationalError as e:
        print(f"  [WARN] publisher 归属列迁移失败（不影响启动）: {e}")

    # v7.28 迁移（2026-11-19 用户要求）：orders 添加「手动双面前进到哪一趟」的**显示层**状态。
    #   duplex_stage TEXT：'' / pass1（第一趟中）/ pass2_wait（第二趟等待中）/ pass2（第二趟中）
    #                      / pass2_skipped（第二趟被跳过）/ pass1_skipped（第一趟被跳过）
    #                      / pass2_failed（第二趟失败）
    #   duplex_note  TEXT：给人看的一句话（如「第二趟被跳过（第 1 趟已打 3 张纸）」）
    #   为什么不改 status：本地单在**打印启动那刻**就写 status='sent'（单据化 + 幂等），
    #   攒批/手动双面的中间态从来不是失败（硬规矩：跳过不判失败，进半成品补救台账），
    #   改 status 会同时改掉结算口径（_count_pages_in_range 只认 sent）→ 盈亏跟着错。
    #   所以另立两列，只影响结算页的「状态」标签与悬浮说明。
    try:
        cols = [r[1] for r in conn.execute("PRAGMA table_info(orders)").fetchall()]
        _added_duplex = False
        if "duplex_stage" not in cols:
            conn.execute("ALTER TABLE orders ADD COLUMN duplex_stage TEXT DEFAULT ''")
            _added_duplex = True
        if "duplex_note" not in cols:
            conn.execute("ALTER TABLE orders ADD COLUMN duplex_note TEXT DEFAULT ''")
            _added_duplex = True
        if _added_duplex:
            conn.commit()
            print("  已添加 orders.duplex_stage / orders.duplex_note 列（手动双面中间态，仅显示层）")
    except sqlite3.OperationalError:
        pass  # 字段已存在

    # v29 迁移（2026-12-02 墨量覆盖率计划）：打印明细表 print_runs + orders 聚合缓存列。
    #   口径：每个「一次真实打印」一行（补打/重打各一行，绝不 UPDATE 旧行）。
    #   cov_milli = 逐页千分比，"9,12,0" 逗号分隔（整数，落库体积小）。
    #   file_key  = md5(文件名.strip().lower())：本地单 order_files.id 每次上报都会变
    #               （DELETE+重插），只能靠订单号 + 文件名归一找文件（硬规矩 16）。
    try:
        conn.execute(
            """
            CREATE TABLE IF NOT EXISTS print_runs (
                id              INTEGER PRIMARY KEY AUTOINCREMENT,
                order_id        INTEGER NOT NULL,
                order_file_id   INTEGER NOT NULL DEFAULT 0,
                file_key        TEXT    NOT NULL DEFAULT '',
                client_run_id   TEXT    NOT NULL DEFAULT '',
                printed_at      TEXT    NOT NULL DEFAULT '',
                pages           INTEGER NOT NULL DEFAULT 0,
                blanks          INTEGER NOT NULL DEFAULT 0,
                cov_milli       TEXT    NOT NULL DEFAULT '',
                avg_cov         REAL    NOT NULL DEFAULT 0,
                equiv5          REAL    NOT NULL DEFAULT 0,
                estimated_pages INTEGER NOT NULL DEFAULT 0,
                source          TEXT    NOT NULL DEFAULT 'gdi',
                measured_at     TEXT    NOT NULL DEFAULT '',
                UNIQUE(order_id, order_file_id, file_key, client_run_id)
            )
            """
        )
        conn.execute("CREATE INDEX IF NOT EXISTS idx_print_runs_order ON print_runs(order_id)")
        conn.execute("CREATE INDEX IF NOT EXISTS idx_print_runs_day ON print_runs(printed_at)")
        _cols = [r[1] for r in conn.execute("PRAGMA table_info(orders)").fetchall()]
        _added_cov = False
        for _c, _ddl in (
            ("coverage_avg",    "REAL DEFAULT 0"),
            ("coverage_equiv",  "REAL DEFAULT 0"),
            ("coverage_pages",  "INTEGER DEFAULT 0"),
            ("coverage_source", "TEXT DEFAULT ''"),
        ):
            if _c not in _cols:
                conn.execute(f"ALTER TABLE orders ADD COLUMN {_c} {_ddl}")
                _added_cov = True
        conn.commit()
        if _added_cov:
            print("  已添加 orders.coverage_* 聚合缓存列（墨量覆盖率）")
    except sqlite3.OperationalError as _e:
        print(f"  [WARN] 覆盖率迁移失败: {_e}")

    # v28 迁移：order_files 添加 last_operator_client 列（**上次**领取该子任务的设备）。
    #   背景（🔴-D3）：事件处理器的归属校验写成「operator_client 为空即放行」，而
    #   operator_client 会被**断线回滚**（on_disconnect）与**孤儿回收**
    #   （recover_orphaned_printing_tasks）清空 —— 清空后任何持全局 printer token 的设备
    #   都能把别人的任务标成功/判失败、或抢占。operator_client 一清空就丢失了归属信息，
    #   所以另立一列专门记「上次是谁在打」，**回滚/回收都不清空**，供归属判定兜底。
    #   与 operator_client 的区别：operator_client = 当前领取者（可被清空）；
    #   last_operator_client = 最后一次领取者（只被新的领取动作覆盖）。
    #   存量行照抄当前 operator_client（此刻它就是"上次领取者"）。
    try:
        cols = [r[1] for r in conn.execute("PRAGMA table_info(order_files)").fetchall()]
        if "last_operator_client" not in cols:
            conn.execute("ALTER TABLE order_files ADD COLUMN last_operator_client TEXT DEFAULT ''")
            conn.execute(
                "UPDATE order_files SET last_operator_client = operator_client"
                " WHERE operator_client != '' AND last_operator_client = ''"
            )
            conn.commit()
            print("  已添加 order_files.last_operator_client 列（归属判定兜底，回滚不清空）")
    except sqlite3.OperationalError:
        pass  # 字段已存在

    # v16（2026-11-02）：「封面单独打印」与「排除末尾空白页」—— 这两个选项原先只有本地
    # 打印工具有，云端订单拿到设备端时直接丢失：顾客以为自己选了"封面单面"，实际按整份
    # 双面出纸，价格与出纸两边都对不上。见 docs/云打印系统架构.md 的同名小节。
    #   simplex_pages      ：需要**单面**打印的页（每页各占一张纸、背面留空），如 "1,16-23"
    #   blank_tail_exclude ：1 = 设备端把文件末尾的连续空白页排除后再打，价格按排除后的
    #                        页数重算（设备端回报 page_range_truncated 触发）
    try:
        _of_cols = [r[1] for r in conn.execute("PRAGMA table_info(order_files)").fetchall()]
        for _col, _ddl in (
            ("simplex_pages", "ALTER TABLE order_files ADD COLUMN simplex_pages TEXT DEFAULT ''"),
            ("blank_tail_exclude", "ALTER TABLE order_files ADD COLUMN blank_tail_exclude INTEGER DEFAULT 0"),
            # 🔴-B10（2026-11-10 体检）：实际打印配置同步失败必须留痕，等重算补丁来收。
            # 旧写法：on_print_success 先把子任务 commit 成 sent，随后 _sync_subtask_config()
            # 里改价异常被 `except: print + rollback()` 吞掉 —— 而 _recalc_prices_for_file 的
            # SQL 又跳过终态，于是这一单永远停在"估价"，重推/补算都不会再来。
            ("needs_repricing", "ALTER TABLE order_files ADD COLUMN needs_repricing INTEGER DEFAULT 0"),
            # v17（2026-11-23，用户口径）：页数还没回报时提交页按 1 页兜底算价 —— 那只是
            # 「临时价」，前端不许展示金额、不许复制价格。历史行默认 1（都已终结/已重算过），
            # 之后每单在插入时写真实值，设备回报页数时再置 1。
            ("page_count_verified", "ALTER TABLE order_files ADD COLUMN page_count_verified INTEGER DEFAULT 1"),
        ):
            if _col not in _of_cols:
                conn.execute(_ddl)
                conn.commit()
                print("  已添加 order_files.%s 列（封面单独打印 / 排除末尾空白页）" % _col)
    except sqlite3.OperationalError:
        pass  # 列已存在

    # v7.30（2026-12）：Markdown 转换引擎（每文件可选 auto/wkhtmltopdf/browser/pandoc）。
    # 旧库补列 + 清洗非法值（白名单之外一律 "" = 跟随本机默认 / auto）。
    try:
        _of_cols = [r[1] for r in conn.execute("PRAGMA table_info(order_files)").fetchall()]
        if "md_engine" not in _of_cols:
            conn.execute("ALTER TABLE order_files ADD COLUMN md_engine TEXT DEFAULT ''")
            print("  已添加 order_files.md_engine 列（Markdown 转换引擎）")
        conn.execute(
            "UPDATE order_files SET md_engine = '' WHERE md_engine IS NULL"
            " OR md_engine NOT IN ('', 'auto', 'wkhtmltopdf', 'browser', 'pandoc')")
        conn.commit()
    except sqlite3.OperationalError:
        pass

    # 确保历史打印机在设备注册表中（owner=成员B），供「接单设备」列展示
    try:
        _dev = _APP.load_devices()
        if LEGACY_PRINTER_CLIENT not in _dev or not _dev[LEGACY_PRINTER_CLIENT].get("owner_name", ""):
            entry = _dev.get(LEGACY_PRINTER_CLIENT) or {}
            entry["device_name"] = entry.get("device_name", "") or "DESKTOP-REDACTED"
            entry["owner_name"] = entry.get("owner_name", "") or "成员B"
            entry["last_seen"] = entry.get("last_seen", "")
            _dev[LEGACY_PRINTER_CLIENT] = entry
            _APP.save_devices(_dev)
            print("  设备注册表已补录历史打印机（成员B）")
    except Exception:
        pass

    # 收支清算配置（单行 JSON blob，id 恒为 1；随 orders.db 一起被 backup.sh 备份）
    conn.execute(
        """
        CREATE TABLE IF NOT EXISTS finance_config (
            id         INTEGER PRIMARY KEY,
            data       TEXT NOT NULL,
            updated_at TEXT NOT NULL
        )
        """
    )

    # 体检 🔴8（2026-11-10）：收支清算配置多端并发写，需要**服务端单调修订号**才能判冲突。
    # 旧实现只有 data/updated_at，而前端 `_saveToServer` 等的是 `res.server_version` ——
    # save_finance_config 从不返回它 ⇒ `conflict` 恒 false、冲突确认框永远不弹，
    # 两台设备（或同一人两个标签页）同时改账就是「后保存的把先保存的整份覆盖」。
    try:
        _fc_cols = [r[1] for r in conn.execute("PRAGMA table_info(finance_config)").fetchall()]
        if "rev" not in _fc_cols:
            conn.execute("ALTER TABLE finance_config ADD COLUMN rev INTEGER DEFAULT 0")
            conn.commit()
            print("  已添加 finance_config.rev 列（多端并发写的修订号）")
    except sqlite3.OperationalError:
        pass

    # ===== S2-01：高频查询补索引（原来只有幂等键那一条唯一索引，其余全是全表扫）=====
    # 依据：安全加固计划 §S2-01 / DDoS 报告 R5。逐条对应真实热点查询：
    #   · orders(openid, id)    —— /api/orders 默认路径 `WHERE openid=? ORDER BY id DESC`；
    #      索引键是 (openid, rowid)，同 openid 段内按 rowid 递增 ⇒ 反向扫即得倒序，不需要临时排序。
    #   · orders(created_at)    —— 收支清算 /api/admin/statistics/revenue 的时间区间扫描。
    #   · order_files(order_id) —— 订单列表中「每个父单查一次子任务」的 N+1、状态聚合、
    #      结算页的 `order_id IN (...)` 批量查询。
    #   · order_files(file_id)  —— 过期清理的两条 `SELECT DISTINCT file_id ... status IN (...)`、
    #      「删除我的文件」的活跃引用校验。
    #   · files(openid)         —— 存储用量 SUM(size)、按用户删除文件。
    # 全部 IF NOT EXISTS ⇒ 幂等；已存在的索引不会重建，重复启动零开销。
    # 放在所有迁移之后（files.openid 是迁移列，之前建会报 no such column）。
    _S2_INDEXES = (
        ("idx_orders_openid_id", "CREATE INDEX IF NOT EXISTS idx_orders_openid_id ON orders(openid, id)"),
        ("idx_orders_created", "CREATE INDEX IF NOT EXISTS idx_orders_created ON orders(created_at)"),
        ("idx_order_files_order",
         "CREATE INDEX IF NOT EXISTS idx_order_files_order ON order_files(order_id)"),
        ("idx_order_files_file",
         "CREATE INDEX IF NOT EXISTS idx_order_files_file ON order_files(file_id)"),
        ("idx_files_openid", "CREATE INDEX IF NOT EXISTS idx_files_openid ON files(openid)"),
    )
    _have = {r[0] for r in conn.execute(
        "SELECT name FROM sqlite_master WHERE type = 'index'").fetchall()}
    for _name, _sql in _S2_INDEXES:
        try:
            conn.execute(_sql)
            if _name not in _have:
                print(f"  已建立查询索引（{_name}）")
        except sqlite3.OperationalError as e:
            print(f"  [WARN] 索引 {_name} 建立失败（不影响启动）: {e}")

    conn.commit()
    conn.close()


    # S1-03：启动时也做一次保留期清理（与 10 分钟定时任务双触发）。
    # ⚠ 必须放在**所有迁移之后**：放在 init_db 开头时后台线程会抢在
    #   `ALTER TABLE files ADD COLUMN retention_hours` 之前跑，直接报
    #   'no such column: retention_hours'（2026-10-23 首次部署实测撞到）。
    _APP._cleanup_once_on_startup()

    # 🟡3：把上次进程的「兜底 start_print 重发了多少次 / 是否已停发」读回来。
    # 不读回来，后端一重启就重新开始刷 16 次 —— 对一张永远不接单的预约单毫无意义。
    _start_print_loaded = _APP._load_start_print_attempts()
    if _start_print_loaded:
        print(f"  [SCHEDULER] 已恢复 {_start_print_loaded} 个预约单的兜底重发计数")

    # 云端字体库（P0）：独立 fonts.db + files/ 目录，幂等；放在最后是因为它**不能**
    # 影响订单主库的任何迁移 —— 字体库初始化失败只记一行日志（见 init_fonts_db）。
    _APP.init_fonts_db()


_EXPORT_NAMES = (
    "_build_md5_index_in_background",
    "_cleanup_once_on_startup",
    "_retry_on_lock",
    "get_db",
    "get_db_conn",
    "get_user_db",
    "init_db",
)
