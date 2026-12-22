# -*- coding: utf-8 -*-
"""核心认证模块：登录 token / 设备 token / scope 装饰器 / 角色与绑定。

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
    raise RuntimeError("core.auth 必须由 app.py 导入（依赖 app 模块动态解析）")

def is_admin(openid):
    """判断给定 openid 是否为管理员"""
    return openid in _APP.ADMIN_OPENIDS


def operator_display_name(openid):
    """人工操作者的**展示名**：优先 users.nickname（微信/APP 昵称），没有昵称才退回角色名。

    2026-10-27 用户要求：设备端日志里显示"操作者：admin"没用（那是角色，不是人）。
    这里只读 nickname，不拼 openid（日志会被窗口展示、也会回传设备端）。
    """
    oid = (openid or "").strip()
    if not oid:
        return ""
    nick = ""
    try:
        conn = _APP.get_user_db()
        row = conn.execute("SELECT nickname FROM users WHERE openid = ?", (oid,)).fetchone()
        conn.close()
        nick = (row["nickname"] if row else "") or ""
    except Exception:
        nick = ""
    nick = " ".join(str(nick).split())[:20]
    if nick:
        return nick
    role = _APP.compute_role(oid)
    return {"super_admin": "超级管理员", "admin": "管理员"}.get(role, "操作员")


def compute_role(openid):
    """计算用户角色: admin / user / guest（含 DB 中 admin 角色和临时授权）"""
    if _APP.is_admin(openid):
        return "admin"
    conn = _APP.get_user_db()
    row = conn.execute("SELECT role, temp_until FROM users WHERE openid = ?", (openid,)).fetchone()
    conn.close()
    if row:
        if row["role"] == "admin":
            return "admin"
        if row["role"] == "user":
            return "user"
        # 临时授权：temp_until 未过期视为 user
        # （P2-17）时区说明：temp_until/scheduled_at 等均为本地时间字符串（%Y-%m-%d %H:%M:%S），
        # 依赖服务器系统时区；部署时必须把服务器时区设为中国时区（Asia/Shanghai），
        # 否则预约到点/临时授权过期判定会偏移。不改存储格式（破坏性风险）。
        if row["temp_until"]:
            now_str = datetime.now().strftime("%Y-%m-%d %H:%M:%S")
            if row["temp_until"] > now_str:
                return "user"
    return "guest"


def get_avatar_url(openid, avatar_path):
    """根据 avatar_path 生成头像 URL，用文件 mtime 做缓存破坏参数"""
    if not avatar_path or not os.path.exists(avatar_path):
        return ""
    mtime = int(os.path.getmtime(avatar_path))
    return f"{_APP.PUBLIC_BASE_URL}/api/avatar?openid={openid}&v={mtime}"


class TokenRevoked(Exception):
    """S1-06：token 的 ver 与用户当前 token_version 不一致（= 已"退出全部设备"）。"""


def _token_version_of(openid):
    """读 users.token_version（60s 内存缓存）。取不到按 0（老库/异常时保持可用）。"""
    now = time.time()
    with _APP._token_version_lock:
        hit = _APP._token_version_cache.get(openid)
        if hit and now - hit[1] < _APP.TOKEN_VERSION_CACHE_TTL:
            return hit[0]
    ver = 0
    try:
        conn = _APP.get_user_db()
        try:
            row = conn.execute(
                "SELECT version FROM token_versions WHERE openid = ?", (openid,)).fetchone()
            if row and row["version"] is not None:
                ver = int(row["version"])
        finally:
            conn.close()
    except Exception:
        ver = 0
    with _APP._token_version_lock:
        _APP._token_version_cache[openid] = (ver, now)
    return ver


def _invalidate_token_version_cache(openid):
    with _APP._token_version_lock:
        _APP._token_version_cache.pop(openid, None)


def _bump_token_version(openid):
    """递增该用户的 token_version（"退出全部设备"）：所有旧 token 立即失效。"""
    now_str = datetime.now().strftime("%Y-%m-%d %H:%M:%S")
    conn = _APP.get_user_db()
    try:
        # UPSERT：首次就是 1；已存在则 +1（guest 账号没有 users 行也能吊销）
        conn.execute(
            "INSERT INTO token_versions (openid, version, updated_at) VALUES (?, 1, ?) "
            "ON CONFLICT(openid) DO UPDATE SET version = version + 1, updated_at = excluded.updated_at",
            (openid, now_str))
        conn.commit()
        row = conn.execute(
            "SELECT version FROM token_versions WHERE openid = ?", (openid,)).fetchone()
        new_ver = int(row["version"]) if row and row["version"] is not None else 1
    finally:
        conn.close()
    with _APP._token_version_lock:
        _APP._token_version_cache[openid] = (new_ver, time.time())
    return new_ver


def _issue_login_token(openid):
    """签发登录 token（S1-06）：payload 带 openid + ver + jti。

    · `ver` = 该用户当前 token_version ⇒ "退出全部设备"后旧 token 的 ver 对不上；
    · `jti` = 单次签发标识（供后续按会话吊销/审计；本轮只做 ver 吊销）。
    · 兼容：S1-06 之前签发的 payload 是纯字符串 openid，`_load_login_token` 按 ver=0 处理
      （老库 token_version 默认 0 ⇒ 存量登录态不会因为这次改动被踢下线）。
    """
    return _APP.token_serializer.dumps({
        "o": openid,
        "v": _APP._token_version_of(openid),
        "j": uuid.uuid4().hex,
    })


def _load_login_token(token):
    """解析登录 token → openid；被吊销抛 TokenRevoked，签名/过期抛原始异常。"""
    payload = _APP.token_serializer.loads(token, max_age=_APP.TOKEN_MAX_AGE)
    if isinstance(payload, str):
        openid, ver = payload, 0          # S1-06 之前的形态
    elif isinstance(payload, dict):
        openid = str(payload.get("o") or "")
        try:
            ver = int(payload.get("v") or 0)
        except (TypeError, ValueError):
            raise BadSignature("bad token payload")
    else:
        raise BadSignature("bad token payload")
    if not openid:
        raise BadSignature("empty openid")
    if ver != _APP._token_version_of(openid):
        raise _APP.TokenRevoked(openid)
    return openid


def make_download_url(file_id, openid="", task_id=None):
    """生成带签名的文件下载 URL（1 小时有效）。

    S1-06：**绑定 openid + file_id + task_id**（不再是"谁拿到 URL 谁下"）。payload 里
    写入这三者，下载时校验：文件属于该任务、任务属于该 openid。泄露的 URL 只能下载
    "这一个任务的这一个文件"，且 1 小时过期。分析请求等没有任务的场景传空即可。
    """
    payload = {"f": file_id, "o": openid or ""}
    if task_id is not None:
        payload["t"] = int(task_id)
    token = _APP.download_serializer.dumps(payload)
    return f"{_APP.PUBLIC_BASE_URL}/api/download/{file_id}?t={token}"


def _iso_to_ts(s):
    """"%Y-%m-%d %H:%M:%S" → epoch 秒；解析失败返回 0"""
    try:
        return int(datetime.strptime(s, "%Y-%m-%d %H:%M:%S").timestamp())
    except Exception:
        return 0


def _get_printer_token():
    """获取打印机认证 token（P1-3）：优先 X-Printer-Token 请求头，回退 query 参数 ?token=（向后兼容）。
    安全说明：
    - query 传参会出现在 nginx 访问日志中，长期暴露有泄露风险，应优先走请求头；
    - PRINTER_TOKEN 应定期轮换（修改 config.py 中 TOKEN 后重启后端生效）。"""
    tok = request.headers.get("X-Printer-Token", "")
    if not tok:
        tok = request.args.get("token", "")
    return tok


def _printer_token_ok(tok):
    """唯一的 printer token 判定（S0-06）：恒时比较 + 过渡期双接受 + 未配置即拒绝。

    · 双接受：config.py 的 TOKEN（现行）+ 可选的 TOKEN_PREV（轮换过渡窗口 ≤24h）；
    · fail-closed：PRINTER_TOKEN 未配置时**一律拒绝**（旧写法 `if not PRINTER_TOKEN or ...`
      在未配置时也是拒绝，语义保持一致）；
    · hmac.compare_digest：避免按字节短路比较泄漏前缀信息；
    · 以前这里有 26 处内联 `token != PRINTER_TOKEN`，逐处改双接受必漏，故统一收敛到本函数。
    """
    if not isinstance(tok, str) or not tok:
        return False
    # 现行 token 缺失 ⇒ 失败关闭（配置坏了也不能"谁都能进"；PREV 只是轮换期的**补充**，
    # 不能替代现行值 —— 否则把 TOKEN 删掉只剩 TOKEN_PREV 时会静默继续接受旧令牌）。
    if not isinstance(_APP.PRINTER_TOKEN, str) or not _APP.PRINTER_TOKEN:
        return False
    candidates = [_APP.PRINTER_TOKEN]
    if isinstance(_APP.PRINTER_TOKEN_PREV, str) and _APP.PRINTER_TOKEN_PREV:
        candidates.append(_APP.PRINTER_TOKEN_PREV)
    ok = False
    for cand in candidates:
        try:
            if hmac.compare_digest(tok, cand):
                ok = True
        except TypeError:
            continue
    return ok


def _hash_device_secret(secret):
    return hashlib.sha256(("hn-device:" + str(secret)).encode("utf-8")).hexdigest()


def _load_device_secrets_unlocked():
    try:
        with open(_APP.DEVICE_SECRETS_FILE, "r", encoding="utf-8") as f:
            data = json.load(f)
        return data if isinstance(data, dict) else {}
    except (FileNotFoundError, json.JSONDecodeError):
        return {}


def _load_device_secrets():
    with _APP._device_secrets_lock:
        return _APP._load_device_secrets_unlocked()


def _save_device_secrets(data):
    """原子写（临时文件 + os.replace），读写都在锁内。"""
    with _APP._device_secrets_lock:
        tmp = _APP.DEVICE_SECRETS_FILE + ".tmp"
        with open(tmp, "w", encoding="utf-8") as f:
            json.dump(data, f, ensure_ascii=False, indent=1)
            f.flush()
            os.fsync(f.fileno())
        os.replace(tmp, _APP.DEVICE_SECRETS_FILE)


def _check_device_secret(device_id, provided):
    """S1-06 设备密钥校验。返回 (ok, message, issued_secret|None)。

    · 首次见到该 device_id：生成密钥、存哈希、**下发一次**（客户端应保存）；
    · 已有记录且带密钥：恒时比对，错误 → 拒绝；
    · 已有记录但不带密钥（老 APP）：宽限窗口内**轮换并再次下发**（下次能存下来），
      窗口后拒绝 —— 这是计划 §S1-06「不再只凭自报 device_id」的迁移路径。
    """
    key = hashlib.sha256(("device_secret:" + device_id).encode("utf-8")).hexdigest()[:32]
    rec = _APP._load_device_secrets().get(key) or {}
    now_ts = time.time()
    provided = provided.strip() if isinstance(provided, str) else ""

    if rec.get("secret_hash"):
        if provided:
            if not hmac.compare_digest(_APP._hash_device_secret(provided), rec["secret_hash"]):
                return False, "设备凭证无效，请重新登录", None
            return True, "", None
        issued_at = float(rec.get("issued_at_ts") or 0)
        # 宽限期从**首次签发时刻**起算；时间戳缺失/为 0 一律按"已过期"处理（fail-closed）
        grace_left = (_APP.DEVICE_SECRET_GRACE_SECONDS - (now_ts - issued_at)) if issued_at else 0
        if grace_left <= 0:
            return False, "请更新 APP 后重新登录（设备凭证已启用）", None
        # 宽限期内：轮换并下发（老版本会忽略，新版本会存下来）
        new_secret = secrets.token_urlsafe(32)
        secrets_map = _APP._load_device_secrets()
        secrets_map[key] = {
            "secret_hash": _APP._hash_device_secret(new_secret),
            # 首次签发时刻**保持不变**：宽限期只能从第一次签发起算一次。
            # 2026-11-17 审计：这里原来写 now_ts，于是老客户端每登录一次就把 14 天
            # 宽限往后推一次 —— 「宽限到期强制设备凭证」永远不会发生，fail-closed 名存实亡。
            "issued_at_ts": issued_at,
            "last_used_at": now_ts,
            "rotated_for_legacy": True,
        }
        _APP._save_device_secrets(secrets_map)
        print(f"  [AUTH] 设备 {device_id[:12]}... 未带 device_secret（老客户端），宽限期内轮换下发一次")
        return True, "", new_secret

    # 首次注册
    new_secret = secrets.token_urlsafe(32)
    secrets_map = _APP._load_device_secrets()
    secrets_map[key] = {
        "secret_hash": _APP._hash_device_secret(new_secret),
        "issued_at_ts": now_ts,
        "last_used_at": now_ts,
    }
    _APP._save_device_secrets(secrets_map)
    return True, "", new_secret


def _hash_printer_token(tok):
    """printer token 的存储哈希（与全局 TOKEN 的恒时比较分开：这里只用于查表）。"""
    return hashlib.sha256(("hn-printer:" + str(tok)).encode("utf-8")).hexdigest()


def _find_device_by_token(tok):
    """按 token 哈希查设备记录；已吊销返回 None。设备表只有几十条，线性扫描足够。"""
    if not isinstance(tok, str) or not tok:
        return None
    h = _APP._hash_printer_token(tok)
    for cid, rec in _APP.load_devices().items():
        if not isinstance(rec, dict) or not rec.get("token_hash"):
            continue
        try:
            if not hmac.compare_digest(str(rec["token_hash"]), h):
                continue
        except TypeError:
            continue
        if rec.get("revoked_at"):
            return None
        scopes = rec.get("scopes")
        if not isinstance(scopes, list) or not scopes:
            scopes = list(_APP._DEFAULT_DEVICE_SCOPES)
        return {"client_id": cid, "scopes": set(scopes), "legacy": False}
    return None


def _authenticate_printer(tok):
    """printer 认证的**唯一入口**（S1-01）：返回 {client_id, scopes, legacy} 或 None。

    顺序：per-device token 优先；其次全局 TOKEN（迁移窗口，legacy）；都不匹配 → None。
    注意：全局 TOKEN 只作为**迁移兼容**存在，它的存在意味着"一把钥匙全站通用"这个洞
    还没完全关掉 —— 两台门店换完本机 token 后应把 config.py 的 TOKEN 删掉。
    """
    dev = _APP._find_device_by_token(tok)
    if dev:
        return dev
    if _APP._printer_token_ok(tok):
        return {"client_id": "", "scopes": set(_APP._DEFAULT_DEVICE_SCOPES), "legacy": True}
    return None


def _printer_scope_ok(tok, scope):
    rec = _APP._authenticate_printer(tok)
    return bool(rec and scope in rec["scopes"])


def _request_printer_token():
    """取本次请求携带的 printer token（头 → query → JSON body，与 _get_printer_token 同源）。"""
    tok = _APP._get_printer_token()
    if tok:
        return tok
    # 深嵌套请求体（depth ≥ 1000）解析会抛 RecursionError：这里**吞掉并当成"没有 token"**，
    # 让 scope 装饰器回 403（v7.0b 的契约：未认证一律 403，绝不因为畸形体变成 400/500）。
    try:
        body = request.get_json(silent=True)
    except RecursionError:
        return ""
    if isinstance(body, dict):
        return str(body.get("token") or "")
    return ""


def require_printer_scope(scope):
    """装饰器：printer token 必须具备指定 scope（S1-01）。

    用在"管理类"路由上（订单订正/统计/日志/设备管理）。**不替换**各路由内部原有的
    `_printer_token_ok` 判定 —— 多一道校验比少一道好，且旧客户端/旧测试不会因为
    "没带 scope 概念"而改变行为（全局 TOKEN 映射为 print+admin）。
    """
    def deco(fn):
        @wraps(fn)
        def wrapper(*args, **kwargs):
            if not _APP._printer_scope_ok(_APP._request_printer_token(), scope):
                return jsonify({"success": False,
                                "message": "token 无效或缺少 %s 权限" % scope}), 403
            return fn(*args, **kwargs)
        return wrapper
    return deco


def _publisher_auth():
    """publisher 路由的唯一认证入口。返回 (client_id, None) 或 (None, (响应, 状态码))。

    规则（设计文档 §4.3.1）：
      · X-Printer-Token 必须是**本机设备 token**（全局迁移 token legacy 无 client_id → 403）；
      · scope 必须含 admin；
      · X-Client-Id 必须存在且与 token 对应的 client_id 完全一致（防 A 设备拿 B 的
        client_id 冒名提交）；身份以 token 为准，header 只做交叉校验。
    """
    rec = _APP._authenticate_printer(_APP._get_printer_token())
    if not rec:
        return None, (jsonify({"success": False, "code": "TOKEN_INVALID",
                               "message": "token 无效"}), 403)
    if rec.get("legacy") or not rec.get("client_id"):
        return None, (jsonify({
            "success": False, "code": "DEVICE_TOKEN_REQUIRED",
            "message": "本机没有独立设备令牌：请先在「云端连接设置」重新签发本机 token",
        }), 403)
    scopes = rec.get("scopes") or set()
    if "admin" not in scopes:
        return None, (jsonify({"success": False, "code": "SCOPE_REQUIRED",
                               "message": "设备令牌缺少 admin 权限"}), 403)
    client_id = rec["client_id"]
    supplied = (request.headers.get("X-Client-Id") or "").strip()
    if not supplied:
        return None, (jsonify({"success": False, "code": "CLIENT_ID_REQUIRED",
                               "message": "缺少 X-Client-Id"}), 403)
    if supplied != client_id:
        return None, (jsonify({"success": False, "code": "CLIENT_ID_MISMATCH",
                               "message": "设备身份不匹配"}), 403)
    return client_id, None


def _server_tz_label() -> str:
    """服务器时区标签（P2-17：生产要求 Asia/Shanghai）。不是 +08:00 时如实写出来。"""
    try:
        off = datetime.now().astimezone().utcoffset()
        if off == timedelta(hours=8):
            return "Asia/Shanghai"
        mins = int(off.total_seconds() // 60) if off else 0
        sign = "+" if mins >= 0 else "-"
        return "UTC%s%02d:%02d" % (sign, abs(mins) // 60, abs(mins) % 60)
    except Exception:  # noqa: BLE001
        return "unknown"


def _server_time_fields() -> dict:
    """所有 publisher 成功响应都带的校时字段。"""
    now = datetime.now()
    return {"server_ts": int(now.timestamp()),
            "server_time": now.strftime("%Y-%m-%d %H:%M:%S"),
            "tz": _APP._server_tz_label()}


def _order_timing_extra(order_id) -> dict:
    """重复提交响应补的定时/目标字段（客户端据此直接进入追踪，不必再查一次）。"""
    conn = _APP.get_db()
    try:
        row = conn.execute(
            "SELECT target_client, scheduled_at FROM orders WHERE id = ?", (order_id,)
        ).fetchone()
    finally:
        conn.close()
    at = (row["scheduled_at"] if row else "") or ""
    return {"target_client_id": (row["target_client"] if row else "") or "",
            "scheduled_at": at,
            "scheduled_ts": _APP._iso_to_ts(at) if at else 0,
            "server_ts": int(datetime.now().timestamp())}


def issue_device_token(client_id, label="", scopes=None):
    """为设备签发（或轮换）token。返回明文 token（**只此一次**），devices.json 存哈希。"""
    now_str = datetime.now().strftime("%Y-%m-%d %H:%M:%S")
    scopes = [s for s in (scopes or list(_APP._DEFAULT_DEVICE_SCOPES)) if s in _APP._PRINTER_SCOPES]
    if not scopes:
        scopes = list(_APP._DEFAULT_DEVICE_SCOPES)
    token = secrets.token_urlsafe(32)
    devices = _APP.load_devices()
    rec = devices.get(client_id)
    if not isinstance(rec, dict):
        rec = {}
    rec.update({
        "token_hash": _APP._hash_printer_token(token),
        "scopes": scopes,
        "token_issued_at": now_str,
        "revoked_at": "",
        "label": (label or rec.get("label") or "")[:64],
    })
    devices[client_id] = rec
    _APP.save_devices(devices)
    print(f"[TOKEN] 已为设备 {client_id} 签发 token（scopes={scopes}）")
    return token, scopes


def revoke_device_token(client_id):
    """吊销某台设备的 token（保留其余记录，便于审计/恢复）。"""
    devices = _APP.load_devices()
    rec = devices.get(client_id)
    if not isinstance(rec, dict) or not rec.get("token_hash"):
        return False
    rec["revoked_at"] = datetime.now().strftime("%Y-%m-%d %H:%M:%S")
    rec["token_hash"] = ""          # 立即失效（不留哈希，避免"吊销后又被恢复"）
    devices[client_id] = rec
    _APP.save_devices(devices)
    print(f"[TOKEN] 已吊销设备 {client_id} 的 token")
    return True


def _get_bound_owner_name(openid: str) -> str:
    """反查 openid 在收支清算成员绑定表中绑定的成员名（2026-12 修复）。
    顾客订单推送时附带该名字，本地打印工具据此把标签页归属设为下单用户绑定的成员，
    而不是回退到「第一个成员」。无绑定 / 绑定成员已删除 / 未配置返回空串。"""
    if not openid:
        return ""
    try:
        conn = _APP.get_db()
        try:
            row = conn.execute("SELECT data FROM finance_config WHERE id = 1").fetchone()
        finally:
            conn.close()
        if not row or not row["data"]:
            return ""
        cfg = json.loads(row["data"])
        cc = cfg.get("config") or {}
        members = {}
        for m in (cc.get("members") or []):
            if isinstance(m, dict) and m.get("id"):
                members[str(m["id"])] = str(m.get("name", "")).strip()
        for b in (cc.get("memberBindings") or []):
            if isinstance(b, dict) and b.get("openid") == openid and b.get("memberId"):
                return members.get(str(b["memberId"]), "") or ""
        return ""
    except Exception as e:
        print(f"  [BIND] 反查绑定成员失败: {e}")
        return ""


def _pick_client(active_clients):
    """从活跃客户端列表中轮询选一个（多打印机负载均衡），列表为空返回 None。"""
    global _client_round_robin_idx
    if not active_clients:
        return None
    with _APP._client_round_robin_lock:
        idx = _APP._client_round_robin_idx % len(active_clients)
        _APP._client_round_robin_idx += 1
        return active_clients[idx]


def _content_disposition(name: str) -> str:
    """构造**对中文安全**的 Content-Disposition（打印机客户端下载文件用）。

    为什么不用 `send_file(download_name=<中文名>)`：Werkzeug 遇到非 ASCII 名会把 ASCII
    兜底写成 `encode("ascii", "ignore")` 的结果 —— 纯中文名直接退化成 `.pdf`（主名被吃光，
    只剩扩展名），真名只留在 `filename*=UTF-8''` 里。老客户端只读第一个 `filename=`，
    于是把文件落成 `.pdf`（点开头 ⇒ os.path.splitext 认为没有扩展名）→ 类型判定为空 →
    **中文文件名的云端订单必然打印失败**（线上 2026-10：#1004~#1007）。

    这里保证：ASCII 兜底**一定有主名**（中文名 → `download.pdf`），真名照旧放 filename*。
    这样即使客户端是旧版（只认 filename=），最多是文件名变通用，不会再打出"不支持的类型"。"""
    raw = str(name or "").strip() or "download"
    stem, ext = os.path.splitext(raw)
    ascii_stem = re.sub(r"[^A-Za-z0-9._-]", "", stem)[:60].strip("._-") or "download"
    ascii_ext = re.sub(r"[^A-Za-z0-9.]", "", ext)
    ascii_name = (ascii_stem + ascii_ext) or "download"
    quoted = urllib.parse.quote(raw, safe="")
    return f'attachment; filename="{ascii_name}"; filename*=UTF-8\'\'{quoted}'


_EXPORT_NAMES = (
    "TokenRevoked",
    "_authenticate_printer",
    "_bump_token_version",
    "_check_device_secret",
    "_content_disposition",
    "_find_device_by_token",
    "_get_bound_owner_name",
    "_get_printer_token",
    "_hash_device_secret",
    "_hash_printer_token",
    "_invalidate_token_version_cache",
    "_iso_to_ts",
    "_issue_login_token",
    "_load_device_secrets",
    "_load_device_secrets_unlocked",
    "_load_login_token",
    "_order_timing_extra",
    "_pick_client",
    "_printer_scope_ok",
    "_printer_token_ok",
    "_publisher_auth",
    "_request_printer_token",
    "_save_device_secrets",
    "_server_time_fields",
    "_server_tz_label",
    "_token_version_of",
    "compute_role",
    "get_avatar_url",
    "is_admin",
    "issue_device_token",
    "make_download_url",
    "operator_display_name",
    "require_printer_scope",
    "revoke_device_token",
)
