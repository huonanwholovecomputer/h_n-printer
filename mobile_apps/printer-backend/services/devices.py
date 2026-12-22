# -*- coding: utf-8 -*-
"""设备服务：打印机模式、攒批远程开关、设备注册表/接管/心跳、双面能力（按队列名）、状态广播（B5 自 app.py 迁出，纯搬运）。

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
    raise RuntimeError("services.devices 必须由 app.py 导入（依赖 app 模块动态解析）")

def _parse_mode_flag(value, default: bool = True) -> bool:
    if isinstance(value, bool):
        return value
    if isinstance(value, (int, float)):
        return bool(value)
    if value is None:
        return default
    s = str(value).strip().lower()
    if s in ("1", "true", "yes", "on"):
        return True
    if s in ("0", "false", "no", "off"):
        return False
    return default


def _default_printer_mode() -> dict:
    return {
        "accept_orders": True,
        "convert_worker": True,
        "pause_source": "",
        "pause_reason": "",
        "pause_until": "",
    }


def get_printer_mode(client_id: str) -> dict:
    """某设备当前模式快照（缺字段按旧行为默认：可接单 + 可转换）。"""
    m = _APP._default_printer_mode()
    with _APP.printer_modes_lock:
        cur = _APP.printer_modes.get(client_id)
        if isinstance(cur, dict):
            m.update(cur)
    return m


def _extract_mode_fields(data) -> dict:
    """从 query / SocketIO payload / JSON body 中提取模式字段（只认出现的键）。"""
    # request.args 是 werkzeug ImmutableMultiDict（不是 dict 子类）——这里只要求
    # 具备 in / get 的映射语义，否则连接 query 里的模式会被静默丢掉。
    if data is None or not hasattr(data, "get") or not hasattr(data, "__contains__"):
        return {}
    out = {}
    if "accept_orders" in data:
        out["accept_orders"] = _APP._parse_mode_flag(data.get("accept_orders"), True)
    if "convert_worker" in data:
        out["convert_worker"] = _APP._parse_mode_flag(data.get("convert_worker"), True)
    for key, limit in (("pause_source", 32), ("pause_reason", 160), ("pause_until", 32)):
        if key in data:
            out[key] = str(data.get(key) or "").strip()[:limit]
    return out


def _kick_dispatch_after_mode_change():
    """设备恢复接单后立刻跑一次派单/预约扫描（状态通道不必等 30s 调度周期）。"""
    def _run():
        try:
            _APP.process_pending_orders()
        except Exception as e:  # noqa: BLE001
            print(f"  [MODE] 恢复接单后派单扫描失败: {e}")
        try:
            _APP.process_scheduled_orders()
        except Exception as e:  # noqa: BLE001
            print(f"  [MODE] 恢复接单后预约扫描失败: {e}")
    try:
        threading.Thread(target=_run, name="mode-dispatch", daemon=True).start()
    except Exception as e:  # noqa: BLE001
        print(f"  [MODE] 无法启动恢复派单线程: {e}")


def _update_printer_mode(client_id: str, data, *, allow_kick: bool = True) -> dict:
    """合并更新设备模式；False→True 的接单恢复立即触发一次派单。"""
    if not client_id:
        return _APP._default_printer_mode()
    fields = _APP._extract_mode_fields(data)
    if not fields:
        return _APP.get_printer_mode(client_id)
    with _APP.printer_modes_lock:
        cur = _APP._default_printer_mode()
        old = _APP.printer_modes.get(client_id)
        if isinstance(old, dict):
            cur.update(old)
        prev_accept = bool(cur.get("accept_orders", True))
        cur.update(fields)
        cur["updated_at"] = datetime.now()
        _APP.printer_modes[client_id] = cur
        new_accept = bool(cur.get("accept_orders", True))
    if allow_kick and (not prev_accept) and new_accept:
        _APP._kick_dispatch_after_mode_change()
    return cur


def _mode_public_fields(client_id: str) -> dict:
    """移动端 /printer_state / 授权页共用的模式展示字段。"""
    m = _APP.get_printer_mode(client_id)
    paused = not bool(m.get("accept_orders", True))
    convert_worker = bool(m.get("convert_worker", True))
    return {
        "accept_orders": not paused,
        "order_paused": paused,
        "pause_source": m.get("pause_source", "") or "",
        "pause_reason": m.get("pause_reason", "") or "",
        "pause_until": m.get("pause_until", "") or "",
        "convert_worker": convert_worker,
        "convert_only": bool(paused and convert_worker),
    }


def _device_accepting_orders(client_id: str) -> bool:
    """该设备此刻是否接收打印订单（接单集合 ∩ 站点可用 ∩ 未暂停）。"""
    if not client_id or client_id not in _APP.get_claiming_device_ids():
        return False
    if not _APP._station_accepting(client_id):
        return False
    return bool(_APP.get_printer_mode(client_id).get("accept_orders", True))


def is_admin_uploader(openid) -> bool:
    """该 openid 是不是「管理员」（admin 或 super_admin）—— uploader_is_admin 的唯一算法。

    与 `compute_role()` 的区别只有一条：**super_admin 也算**（它有自己的 openid 配置项，
    不保证同时出现在 ADMIN_OPENIDS 里；漏掉会让超级管理员的自打单永远退回强制 LO）。
    """
    if not openid:
        return False
    return _APP.compute_role(openid) == "admin" or bool(
        _APP.SUPER_ADMIN_OPENID and openid == _APP.SUPER_ADMIN_OPENID)


def _file_uploader_is_admin(file_id) -> bool:
    """内容归属：该文件的上传者是否管理员（publisher 上传的内部文件按管理员算）。

    2026-12-07 云端订单提交：`/api/publisher/upload` 落库的 `files.openid` 恒为 'local'
    （不是真实管理员 openid），但它的内容属于店内运营者 —— 页数分析/打印必须与管理员
    自打同源（Word/WPS），不能被 `is_admin_uploader('local')=False` 误判成顾客内容
    而退回 LibreOffice（Excel/Word 分页会漂）。判据：上传设备非空即视为管理员内容。
    """
    if not file_id:
        return False
    try:
        conn = _APP.get_db()
        row = conn.execute(
            "SELECT openid, publisher_client FROM files WHERE id = ?", (file_id,)
        ).fetchone()
        conn.close()
    except Exception:  # noqa: BLE001 —— 归属查询失败不能阻断派单
        return False
    if not row:
        return False
    return _APP.is_admin_uploader(row["openid"] or "") or bool(row["publisher_client"] or "")


def _stack_state_of(client_id: str) -> dict:
    """读某设备的攒批镜像状态（从未上报时 mode=None）。"""
    with _APP.printer_stack_state_lock:
        st = _APP.printer_stack_state.get(client_id) or {}
    return {"mode": st.get("mode"), "busy": bool(st.get("busy")),
            "note": st.get("note") or "", "updated_at": st.get("updated_at")}


def _set_stack_state(client_id: str, mode, busy: bool, note: str = ""):
    """写攒批镜像状态（mode = True / False / None）。"""
    with _APP.printer_stack_state_lock:
        _APP.printer_stack_state[client_id] = {
            "mode": mode, "busy": bool(busy), "note": (note or "")[:120],
            "updated_at": datetime.now(),
        }


def _stack_needs_manual_flip(client_id: str) -> bool:
    """该设备的机型**是否需要攒批**：没有自动双面器、双面必须人工翻纸才有意义。

    自动双面的机器一次成型，多任务合并翻纸纯属多余 ⇒ 这类设备不提供攒批入口、也不接受远程
    开启（2026-10 用户要求）。只认「已确认不支持自动双面」（auto_duplex is False）；支持(true)
    与未确认(null) 都算"不需要攒批" —— 这不是拿能力去拦单（那种拦单已按要求全面放开，见
    tests/verify_duplex_capability.py ⑥），只是不给攒批这个功能。

    ⚠ 别与当年用于 409 拦单的那个同名旧函数（已按要求移除）混为一谈，那个不许再加回来；
    本函数只服务攒批模式的准入。注意：源码里**不要**再出现那三个旧标识符 —— 验收脚本
    tests/verify_duplex_capability.py ⑥ 是按字符串钉住"拦截确已移除"的。
    """
    return _APP.get_device_capability(client_id).get("auto_duplex") is False


def _stack_toggle_problem(client_id: str, enable=None) -> str:
    """远程切换攒批模式的前置校验：返回 "" = 允许；非空 = 给用户看的原因。

    enable=None 时只判"状态本身可不可操作"（供 /api/claiming_devices 算 stack_can_toggle）。
    前提（与本地工具侧同口径）：
      · 该机型**确实需要攒批**（不支持自动双面、双面需人工翻纸）—— 自动双面/未确认的设备
        在设备列表里根本不渲染攒批开关（2026-10 用户要求，见 _stack_needs_manual_flip）；
      · **空闲** + 状态与目标相反 —— 忙（正在打印 / 等待人工翻纸打第二趟 / 有排队待打的请求）
        时一律不许改动攒批模式。
    """
    if not _APP._stack_needs_manual_flip(client_id):
        return ("该设备支持自动双面（或双面能力未确认），不需要攒批模式 —— "
                "攒批只对「无自动双面器、需人工翻纸」的机型有意义")
    st = _APP._stack_state_of(client_id)
    if st["mode"] is None:
        return "该设备尚未上报攒批状态（旧版客户端或刚接入），暂不能远程切换"
    if st["busy"]:
        return ("打印机正忙（正在打印 / 等待人工翻纸打第二趟 / 有排队待打的请求），"
                "空闲后才能改动攒批模式")
    if enable is True and st["mode"]:
        return "攒批模式已经是开启状态"
    if enable is False and not st["mode"]:
        return "攒批模式已经是关闭状态"
    return ""


def load_stack_intent():
    """加载攒批期望状态（缺失/损坏 → 空；逐条清洗，脏条目直接丢掉而不是让整个文件失效）。"""
    global _stack_intent
    data = {}
    if os.path.exists(_APP.STACK_INTENT_FILE):
        try:
            with open(_APP.STACK_INTENT_FILE, "r", encoding="utf-8") as f:
                raw = json.load(f)
        except (json.JSONDecodeError, OSError):
            raw = {}
        if isinstance(raw, dict):
            for cid, ent in raw.items():
                if (not isinstance(cid, str) or not cid or len(cid) > 64
                        or not isinstance(ent, dict)):
                    continue
                enable = ent.get("enable")
                if not isinstance(enable, bool):
                    continue
                data[cid] = {
                    "enable": enable,
                    "by": str(ent.get("by") or "")[:40],
                    "by_role": str(ent.get("by_role") or "")[:20],
                    "ts": str(ent.get("ts") or ""),
                    "applied": bool(ent.get("applied")),
                }
    with _APP._stack_intent_lock:
        _APP._stack_intent = data
        _APP._stack_intent_dispatched.clear()
    if data:
        print(f"[stack_intent] 已载入攒批期望 {len(data)} 条: {sorted(data)}")
    return {k: dict(v) for k, v in data.items()}


def _save_stack_intent_locked():
    """把内存里的期望状态原子落盘（调用方必须持有 _stack_intent_lock）。"""
    os.makedirs(_APP.UPLOAD_DIR, exist_ok=True)
    tmp = _APP.STACK_INTENT_FILE + ".tmp"
    with open(tmp, "w", encoding="utf-8") as f:
        json.dump(_APP._stack_intent, f, ensure_ascii=False, indent=2)
    os.replace(tmp, _APP.STACK_INTENT_FILE)


def _stack_intent_of(client_id: str):
    """读某设备的攒批期望（没有 → None）。"""
    with _APP._stack_intent_lock:
        ent = _APP._stack_intent.get(client_id)
        return dict(ent) if ent else None


def _stack_intent_pending(client_id: str) -> bool:
    """该设备是否有「待应用的攒批期望」（设备列表 / printer_state 下发用）。"""
    with _APP._stack_intent_lock:
        return client_id in _APP._stack_intent


def _stack_desired_of(client_id: str):
    """该设备攒批的**期望**值：True / False / None（= 没有人留下未落地的期望）。

    与 stack_pending 的分工：pending 只回答"有没有期望"，desired 回答"期望是什么"。
    设备列表 / printer_state 两个都下发，前端据此区分「期望开启但设备还没照办」
    （desired=True + pending=True + mode=False）与「期望关闭」这两种完全不同的高亮。
    """
    ent = _APP._stack_intent_of(client_id)
    if not ent:
        return None
    return bool(ent.get("enable"))


def _set_stack_intent(client_id, enable, by="", by_role="", applied=False) -> bool:
    """记录/覆盖某设备的攒批期望并落盘；返回是否写盘成功（内存副本仍会更新）。"""
    with _APP._stack_intent_lock:
        _APP._stack_intent[client_id] = {
            "enable": bool(enable),
            "by": (by or "")[:40],
            "by_role": (by_role or "")[:20],
            "ts": datetime.now().strftime("%Y-%m-%d %H:%M:%S"),
            "applied": bool(applied),
        }
        try:
            _APP._save_stack_intent_locked()
        except OSError as e:
            print(f"[stack_intent] {client_id} 期望落盘失败（内存已更新）: {e}")
            return False
    print(f"[stack_intent] {client_id} 记录期望: {'开启' if enable else '关闭'}"
          f"（by={by or '-'} / {by_role or '-'}）")
    return True


def _clear_stack_intent(client_id, why="") -> bool:
    """清掉某设备的攒批期望（已应用/已一致/被在线指令取代）。"""
    with _APP._stack_intent_lock:
        ent = _APP._stack_intent.pop(client_id, None)
        if ent is None:
            return False
        _APP._stack_intent_dispatched.pop(client_id, None)
        try:
            _APP._save_stack_intent_locked()
        except OSError as e:
            print(f"[stack_intent] {client_id} 清除期望落盘失败: {e}")
    print(f"[stack_intent] {client_id} 清除攒批期望" + (f"（{why}）" if why else ""))
    return True


def _apply_stack_intent_on_online(client_id: str, sid: str = "") -> None:
    """设备上线后拿到**新上报**的 stack_state 时，比对「期望 vs 实际」并落地。

    为什么要等上报（而不是在 on_connect 里直接发）：连接瞬间镜像里是上次会话的旧值，
    拿旧值比对会「一致就误清期望」或「不一致就白发一条」。`stack_state` 是设备刚上报的
    真实状态，比它可靠。

    2026-11（可重试，取代旧的「每次上线最多一次」）：
      · 实际 == 期望 → 清期望（已达成，没别的可做）；
      · 设备忙 → **期望一律保留、绝不清掉**；本会话第一次比对仍下发一次（让设备自己裁决：
        设备端的 toggle 闸门会拒并回 note，服务器不自作主张替设备判死），之后靠冷却不重发；
      · 距上次下发 < STACK_INTENT_RETRY_COOLDOWN_SEC → 先不发（防抖，等设备端把上一条
        处理完并回报）；冷却过后仍不一致 → 再发，直到设备接受或人改主意；
      · 后写覆盖先写：期望变了（dispatched 里的 enable 与当前期望不同）⇒ 立刻按新期望发，
        不受冷却限制（人的新指令优先）。
    """
    ent = _APP._stack_intent_of(client_id)
    if not ent:
        return
    st = _APP._stack_state_of(client_id)
    want = bool(ent["enable"])
    if st["mode"] is want:
        _APP._clear_stack_intent(client_id, f"上线后实际状态已一致：{'开启' if want else '关闭'}")
        return
    if not sid:
        print(f"[stack_intent] {client_id} 有期望但当前无在线会话，暂不下发（下次上线再试）")
        return
    with _APP._stack_intent_lock:
        rec = dict(_APP._stack_intent_dispatched.get(client_id) or {})
    if rec and rec.get("enable") is want:
        at = rec.get("at")
        age = (datetime.now() - at).total_seconds() if isinstance(at, datetime) else 1e9
        if age < _APP.STACK_INTENT_RETRY_COOLDOWN_SEC:
            print(f"[stack_intent] {client_id} 期望仍为{'开启' if want else '关闭'}，"
                  f"距上次下发 {age:.0f}s（冷却 {_APP.STACK_INTENT_RETRY_COOLDOWN_SEC}s）"
                  f"→ 本轮不重发，保留期望"
                  + ("（设备正忙，期望保留到空闲）" if st["busy"] else ""))
            return
    if st["busy"]:
        print(f"[stack_intent] {client_id} 期望{'开启' if want else '关闭'}待应用，"
              f"设备正忙 → 先下发一次由设备裁决，期望保留到设备接受")
    request_id = uuid.uuid4().hex[:8]
    try:
        _APP.socketio.emit("set_stack_mode",
                      {"enable": want,
                       "by": ent["by"] or "系统",
                       "by_role": ent["by_role"] or "",
                       "reason": "offline_intent",
                       "request_id": request_id},
                      to=sid)
    except Exception as e:
        print(f"[stack_intent] {client_id} 下发离线期望失败: {e}")
        return
    with _APP._stack_intent_lock:
        _APP._stack_intent_dispatched[client_id] = {
            "enable": want,
            "at": datetime.now(),
            "count": int(rec.get("count") or 0) + 1 if rec.get("enable") is want else 1,
        }
    actual = "开启" if st["mode"] else ("关闭" if st["mode"] is False else "未知")
    print(f"[stack_intent] {client_id} 上线校验不一致（期望{'开启' if want else '关闭'}，"
          f"实际{actual}）→ 已下发 set_stack_mode"
          f"（reason=offline_intent, request_id={request_id}）")


def get_active_clients():
    """返回心跳未超时的客户端 ID 列表"""
    now = datetime.now()
    active = []
    with _APP.printer_clients_lock:
        for cid, info in list(_APP.printer_clients.items()):
            if (now - info["heartbeat"]).total_seconds() < _APP.CLIENT_HEARTBEAT_TIMEOUT:
                active.append(cid)
            else:
                del _APP.printer_clients[cid]  # 清理超时客户端
    return active


def touch_printer_heartbeat(client_id, sid=None):
    """刷新设备心跳 —— HTTP 通道同样保活，让「双通道」真正互为备份。

    设备「在线」只看 printer_clients 里的 heartbeat（CLIENT_HEARTBEAT_TIMEOUT=90s），
    而过去只有 socketio 的 connect/ping 会写它。socket 掉线但网络正常时（本机代理、
    握手超时、服务端重建连接），HTTP 拉单本身是通的，设备却已被判离线 →
    /api/pull_queued_orders 里的 get_active_printer_client() 返回 None，永远拉不到任务，
    订单只能干等客户端重连。

    sid=None 表示该设备此刻没有 socket 连接：所有 emit 路径都有 `if sid` 守卫，
    push_print_task_to_client 取不到 sid 会把子任务回滚成 queued（[WAIT] 日志）等下一次
    HTTP 拉取，不会误广播、也不会把任务卡在 printing。"""
    now = datetime.now()
    with _APP.printer_clients_lock:
        info = _APP.printer_clients.get(client_id)
        if info is None:
            _APP.printer_clients[client_id] = {
                "sid": sid,
                "heartbeat": now,
                "connected_at": now,
            }
        else:
            info["heartbeat"] = now
            if sid:                       # 别用 None 覆盖已存在的真实 sid
                info["sid"] = sid


def _json_file_sig(path):
    """文件指纹；不存在/不可读返回 None。"""
    try:
        st = os.stat(path)
    except (OSError, ValueError):
        return None
    return (st.st_mtime_ns, st.st_size, getattr(st, "st_ino", 0))


def _cached_json_read(path, cache, lock=None):
    """读取小 JSON 文件，命中缓存则直接返回**深拷贝**（调用方可随意改写返回值）。

    lock=None 表示调用方已经在更粗的锁内（`_load_claim_impl` 的既有契约就是"无锁实现"，
    它的调用方都持 `_claim_lock`；在那里再取同一把非重入 Lock 会自锁）。
    文件缺失或损坏返回 None，由调用方决定缺省值。
    """
    sig = _APP._json_file_sig(path)
    if sig is None:
        return None
    if lock is None:
        if cache.get("sig") == sig and cache.get("data") is not None:
            return copy.deepcopy(cache["data"])
    else:
        with lock:
            if cache.get("sig") == sig and cache.get("data") is not None:
                return copy.deepcopy(cache["data"])
    try:
        with open(path, "r", encoding="utf-8") as f:
            data = json.load(f)
    except (json.JSONDecodeError, OSError):
        return None
    if lock is None:
        cache["sig"], cache["data"] = sig, data
    else:
        with lock:
            cache["sig"], cache["data"] = sig, data
    return copy.deepcopy(data)


def load_devices() -> dict:
    """读取设备注册表；文件缺失/损坏返回空 dict。"""
    data = _APP._cached_json_read(_APP.DEVICES_FILE, _APP._devices_cache, _APP._devices_lock)
    return data if isinstance(data, dict) else {}


def save_devices(data: dict) -> None:
    """原子写入设备注册表。"""
    with _APP._devices_lock:
        tmp = _APP.DEVICES_FILE + ".tmp"
        try:
            with open(tmp, "w", encoding="utf-8") as f:
                json.dump(data, f, ensure_ascii=False, indent=2)
            os.replace(tmp, _APP.DEVICES_FILE)
            # 写回后立刻刷新缓存（省掉下一次 stat+解析，也保证紧随其后的读一定看到新值）
            _APP._devices_cache["sig"] = _APP._json_file_sig(_APP.DEVICES_FILE)
            _APP._devices_cache["data"] = copy.deepcopy(data)
        except OSError as e:
            print(f"  [DEV] 保存设备注册表失败: {e}")


def register_device(client_id: str, device_name: str = "", printer: dict | None = None,
                    log_proto: int = 0, sched_proto: int = 0,
                    md_engines=None) -> None:
    """登记设备上线（连接/心跳/领取时调用）：记录计算机名与在线时间。

    printer：可选的能力上报（见 _printer_probe_from_request / _merge_printer_probe），
    只写探测字段、保留人工盖章字段；不传则完全不动已有能力记录。
    log_proto：设备声明的「按文件拉取日志」协议版本（0/缺省 = 旧客户端）。
    不传则保留已有值（老客户端重连不会把新值抹掉）。
    sched_proto：设备声明的「定时打印」协议版本（2026-12-07）。写**历史最大值**，
    不因一次旧客户端重连降级；判断当前连接能力看 printer_clients 里的本次值。"""
    if not client_id:
        return
    devices = _APP.load_devices()
    now_str = datetime.now().strftime("%Y-%m-%d %H:%M:%S")
    entry = devices.get(client_id) or {}
    entry["device_name"] = (device_name or entry.get("device_name", "") or client_id)[:64]
    entry["first_seen"] = entry.get("first_seen", now_str)
    entry["last_seen"] = now_str
    if printer:
        entry["printer"] = _APP._merge_printer_probe(entry.get("printer"), printer)
    if log_proto:
        entry["log_proto"] = int(log_proto)
    if sched_proto:
        try:
            _v = max(0, min(9, int(sched_proto)))
        except (TypeError, ValueError):
            _v = 0
        if _v > int(entry.get("sched_proto", 0) or 0):
            entry["sched_proto"] = _v
    if md_engines is not None:
        _md = _APP._parse_md_engines_report(md_engines)
        if _md is not None:
            entry["md_engines"] = _md
    devices[client_id] = entry
    _APP.save_devices(devices)


def _parse_proto_int(raw, max_value=9):
    """把 query 里的协议版本解析成 0..max 的整数（非法/缺省 = 0）。"""
    try:
        return max(0, min(max_value, int(raw)))
    except (TypeError, ValueError):
        return 0


def _set_client_sched_proto(client_id, value):
    """记录**本次连接**的 sched_proto（0 = 旧客户端）。"""
    if not client_id:
        return
    with _APP.printer_clients_lock:
        info = _APP.printer_clients.get(client_id)
        if info is not None:
            info["sched_proto"] = max(0, min(9, int(value or 0)))


def _client_sched_proto(client_id) -> int:
    """该设备当前能否接定时单：在线用**本次连接**的值，离线退回 devices.json 历史值。"""
    if not client_id:
        return 0
    now = datetime.now()
    with _APP.printer_clients_lock:
        info = _APP.printer_clients.get(client_id)
        if info is not None and (now - info["heartbeat"]).total_seconds() < _APP.CLIENT_HEARTBEAT_TIMEOUT:
            return int(info.get("sched_proto", 0) or 0)
    return int((_APP.get_device_entry(client_id) or {}).get("sched_proto", 0) or 0)


def get_device_entry(client_id: str) -> dict:
    """读取单台设备的注册信息（不存在返回空 dict）。"""
    if not client_id:
        return {}
    return _APP.load_devices().get(client_id) or {}


def get_device_owner(client_id: str) -> str:
    """读取设备绑定的所有者姓名（未绑定返回空串）。"""
    return (_APP.get_device_entry(client_id) or {}).get("owner_name", "") or ""


def _as_bool_or_none(value):
    """归一化三态布尔：True/False/None（未知）。接受 bool / 0/1 / "1"/"0"/"true"/"false"/""。"""
    if value is None or value == "":
        return None
    if isinstance(value, bool):
        return value
    if isinstance(value, (int, float)):
        return bool(value)
    s = str(value).strip().lower()
    if s in ("1", "true", "yes", "on"):
        return True
    if s in ("0", "false", "no", "off"):
        return False
    return None


def _mutate_device(client_id: str, fn) -> bool:
    """对单台设备做一次读-改-写（设备未登记返回 False）。fn(entry, now_str) 就地修改 entry。"""
    if not client_id:
        return False
    devices = _APP.load_devices()
    entry = devices.get(client_id)
    if not isinstance(entry, dict):
        return False
    fn(entry, datetime.now().strftime("%Y-%m-%d %H:%M:%S"))
    devices[client_id] = entry
    _APP.save_devices(devices)
    return True


def _queue_key(name) -> str:
    """打印队列名归一（键名，全表统一口径：去空白、截 120 字符）。"""
    return str(name or "").strip()[:120]


def _queues_of(printer: dict | None) -> dict:
    """取 printer.queues（队列名 → 该队列的能力记录），坏数据当空。"""
    raw = (printer or {}).get("queues")
    return dict(raw) if isinstance(raw, dict) else {}


def _put_queue(printer: dict, queue: str, entry: dict) -> dict:
    """写回一个队列的能力记录（顺带按 seen_at 限长）。"""
    q = _APP._queue_key(queue)
    if not q:
        return printer
    queues = _APP._queues_of(printer)
    queues[q] = dict(entry or {})
    if len(queues) > _APP._PRINTER_QUEUES_MAX:
        keep = sorted(queues.items(),
                      key=lambda kv: str((kv[1] or {}).get("seen_at") or ""), reverse=True)
        queues = dict(keep[:_APP._PRINTER_QUEUES_MAX])
    printer["queues"] = queues
    return printer


def _merge_printer_probe(current: dict | None, incoming: dict) -> dict:
    """把一次自动探测上报并入 printer 子对象。

    **只写探测字段（queue/driver/port/probe_*），manual_* 人工字段原样保留** —— 这是
    「人工盖章不可被探测覆盖」这条规则的实现处。incoming 里没有 "auto_duplex" 键时
    不动探测结论（只补打印机名等描述信息）。

    2026-12：同一台电脑可能装多台打印机（现场：某台设备同时挂着 M232 与 LaserJet 1020），
    能力是**按打印队列**的属性。探测同时写 `printer.queues[队列名]`，顶层旧字段继续维护
    （单打印机设备的行为与旧版完全一致，老客户端/老前端零回归）。
    """
    p = dict(current or {})
    for key in ("queue", "driver", "port"):
        val = str(incoming.get(key) or "").strip()[:120]
        if val:
            p[key] = val
    now_str = datetime.now().strftime("%Y-%m-%d %H:%M:%S")
    if "auto_duplex" in incoming:
        p["probe_auto_duplex"] = _APP._as_bool_or_none(incoming.get("auto_duplex"))
        p["probe_at"] = now_str
    # ── 按队列记一份（多打印机设备的能力就是按队列区分的）──
    q = _APP._queue_key(incoming.get("queue"))
    if q:
        queues = _APP._queues_of(p)
        qe = dict(queues.get(q) or {})
        for key in ("driver", "port"):
            val = str(incoming.get(key) or "").strip()[:120]
            if val:
                qe[key] = val
        if "auto_duplex" in incoming:
            qe["probe_auto_duplex"] = _APP._as_bool_or_none(incoming.get("auto_duplex"))
            qe["probe_at"] = now_str
        qe["seen_at"] = now_str
        _APP._put_queue(p, q, qe)
    return p


def set_device_probe(client_id: str, incoming: dict) -> bool:
    """写入自动探测结果（本地工具上报；不触碰人工盖章字段）。"""
    return _APP._mutate_device(
        client_id,
        lambda entry, _now: entry.__setitem__(
            "printer", _APP._merge_printer_probe(entry.get("printer"), incoming)),
    )


def set_device_manual_capability(client_id: str, auto_duplex, by: str = "",
                                 queue: str = "") -> bool:
    """人工确认设备能否自动双面（True/False；None = 清除人工结论、回到自动探测结果）。

    2026-12：给了 `queue`（打印队列名）就写到 `printer.queues[队列]`（多打印机设备按队列区分）；
    没给就写顶层旧字段（旧前端/旧调用方零回归）。顶层旧字段只在「就是当前在役队列」时才跟着改，
    否则一台设备插了两台打印机时，M232 的 true 会把 1020 的 false 顶掉。
    """
    def _mut(entry: dict, now_str: str):
        p = dict(entry.get("printer") or {})
        verdict = _APP._as_bool_or_none(auto_duplex)
        key = _APP._queue_key(queue)
        if key:
            qe = dict(_APP._queues_of(p).get(key) or {})
            if verdict is None:
                for k in ("manual_auto_duplex", "manual_by", "manual_at"):
                    qe.pop(k, None)
            else:
                qe["manual_auto_duplex"] = verdict
                qe["manual_by"] = str(by or "").strip()[:30]
                qe["manual_at"] = now_str
            qe["seen_at"] = now_str
            _APP._put_queue(p, key, qe)
        # 顶层旧字段（只有"没点名队列"或"点的就是当前在役队列"时才维护）
        cur = _APP._queue_key(p.get("queue"))
        if not key or not cur or key == cur:
            if verdict is None:
                for k in ("manual_auto_duplex", "manual_by", "manual_at"):
                    p.pop(k, None)
            else:
                p["manual_auto_duplex"] = verdict
                p["manual_by"] = str(by or "").strip()[:30]
                p["manual_at"] = now_str
        entry["printer"] = p

    return _APP._mutate_device(client_id, _mut)


def get_device_capability(client_id: str) -> dict:
    """解析一台设备的自动双面能力（人工 > 探测 > 未知）。

    Returns:
        {
            "auto_duplex": True|False|None,   # None = 未确认
            "source": "manual"|"probe"|"unknown",
                manual  = 人工盖章的结论；
                probe   = 结论来自自动探测（含"探测过但没得出 True/False"这种情况，
                          此时 auto_duplex 仍为 None——UI 可据此显示"探测过、未确认"）；
                unknown = 既没人工盖章、也没探测上报过（老客户端）。
            "printer_name"/"printer_driver"/"printer_port": str,   # 本地工具上报的描述信息
            "verified_by"/"verified_at": str, # 人工确认者与时间
            "probe_auto_duplex"/"probe_at": ...,  # 原始探测值（UI 可用于显示"探测与人工不一致"）
        }
    """
    printer = (_APP.get_device_entry(client_id) or {}).get("printer") or {}
    manual = printer.get("manual_auto_duplex")
    manual = manual if isinstance(manual, bool) else None
    probe = printer.get("probe_auto_duplex")
    probe = probe if isinstance(probe, bool) else None
    # probe_at 只在"上报里带了 auto_duplex 键"时才写 → 它存在就说明探测过（哪怕结论是未确认）
    probed = bool(printer.get("probe_at")) or probe is not None
    if manual is not None:
        auto, source = manual, "manual"
    elif probe is not None:
        auto, source = probe, "probe"
    elif probed:
        auto, source = None, "probe"
    else:
        auto, source = None, "unknown"
    return {
        "auto_duplex": auto,
        "source": source,
        "printer_name": printer.get("queue", "") or "",
        "printer_driver": printer.get("driver", "") or "",
        "printer_port": printer.get("port", "") or "",
        "verified_by": printer.get("manual_by", "") or "",
        "verified_at": printer.get("manual_at", "") or "",
        "probe_auto_duplex": probe,
        "probe_at": printer.get("probe_at", "") or "",
    }


def _resolve_queue_capability(printer: dict, queue: str) -> dict:
    """解析**某一个打印队列**的能力（人工 > 探测 > 未知）。

    2026-12：能力是打印队列（机型）的属性，不是整台电脑的属性 —— 现场那台
    某台设备同时挂着 M232（真自动双面）和 LaserJet 1020（驱动虚报），
    整机一个布尔值必然把其中一台记错。这里按 `printer.queues[队列]` 解析；
    按队列没有记录时回落到顶层旧字段（仅当该队列就是顶层记录的队列，或顶层没有队列名）。
    """
    q = _APP._queue_key(queue)
    qe = _APP._queues_of(printer).get(q) or {}
    top_q = _APP._queue_key(printer.get("queue"))
    legacy_ok = bool(q) and (not top_q or top_q == q)

    manual = qe.get("manual_auto_duplex")
    manual = manual if isinstance(manual, bool) else None
    probe = qe.get("probe_auto_duplex")
    probe = probe if isinstance(probe, bool) else None
    probed = bool(qe.get("probe_at")) or probe is not None
    by = str(qe.get("manual_by") or "")[:30]
    at = str(qe.get("manual_at") or "")
    probe_at = str(qe.get("probe_at") or "")
    if manual is None and legacy_ok and isinstance(printer.get("manual_auto_duplex"), bool):
        manual = printer.get("manual_auto_duplex")
        by = str(printer.get("manual_by") or "")[:30]
        at = str(printer.get("manual_at") or "")
    if probe is None and legacy_ok and isinstance(printer.get("probe_auto_duplex"), bool):
        probe = printer.get("probe_auto_duplex")
        probed = True
    if probe is None and legacy_ok and bool(printer.get("probe_at")):
        probed = True
    if manual is not None:
        auto, source = manual, "manual"
    elif probe is not None:
        auto, source = probe, "probe"
    elif probed:
        auto, source = None, "probe"
    else:
        auto, source = None, "unknown"
    return {
        "auto_duplex": auto,
        "source": source,
        "printer_name": q or top_q,
        "printer_driver": str(qe.get("driver") or ""),
        "printer_port": str(qe.get("port") or ""),
        "verified_by": by,
        "verified_at": at,
        "probe_auto_duplex": probe,
        "probe_at": probe_at,
    }


def get_device_capabilities(client_id: str) -> dict:
    """一台设备**全部在役打印队列**的能力表（队列名 → 解析结果）。

    供 `printer_state` / `/api/printer/devices` 下发：本地工具据此把云端的人工结论
    写回自己的 `printer_profiles.json`（云端记录 → 本地配置的唯一回流路径），
    移动端/授权页也能看到"这台电脑上每台打印机各自能不能自动双面"。
    老设备只有顶层旧字段时，以顶层记的队列名成表；连队列名都没有就返回空表。
    """
    printer = (_APP.get_device_entry(client_id) or {}).get("printer") or {}
    out: dict = {}
    for q in _APP._queues_of(printer).keys():
        q = _APP._queue_key(q)
        if q:
            out[q] = _APP._resolve_queue_capability(printer, q)
    top_q = _APP._queue_key(printer.get("queue"))
    if top_q and top_q not in out:
        out[top_q] = _APP._resolve_queue_capability(printer, top_q)
    return out


def _device_capability_fields(client_id: str) -> dict:
    """设备相关的各类 payload 共用的能力字段（列表接口 / 接单状态都用同一套键名）。"""
    cap = _APP.get_device_capability(client_id)
    return {
        "auto_duplex": cap["auto_duplex"],           # true / false / null(未确认)
        "capability_source": cap["source"],          # manual / probe / unknown
        "printer_name": cap["printer_name"],
        "capability_verified_by": cap["verified_by"],
        "capability_verified_at": cap["verified_at"],
        "capability_probe": cap["probe_auto_duplex"],
        # 2026-12：按打印队列的能力表（本地工具据此回填 printer_profiles.json）
        "capabilities": _APP.get_device_capabilities(client_id),
    }


def _printer_probe_from_request() -> dict | None:
    """从连接/心跳请求的 query 里取本地工具上报的打印机能力。

    参数名：printer_name（打印队列）/ printer_driver / printer_port / auto_duplex。
    **老版本地工具不带这些参数 → 返回 None**，注册表里的能力保持原状（解析为 unknown），
    不会因为一次旧客户端连接就把已确认的能力抹掉。"""
    args = request.args
    if not any(k in args for k in ("auto_duplex", "printer_name", "printer_driver", "printer_port")):
        return None
    probe: dict = {}
    if "auto_duplex" in args:
        probe["auto_duplex"] = args.get("auto_duplex")
    for key, arg in (("queue", "printer_name"),
                     ("driver", "printer_driver"),
                     ("port", "printer_port")):
        val = (args.get(arg) or "").strip()
        if val:
            probe[key] = val
    return probe or None


def _load_claim_impl() -> dict:
    """读取接单设备集合（无锁实现，供持锁调用方在 _claim_lock 内使用）。
    新格式: {"claiming_devices": {client_id: {"claimed_at": ..., "owner_name": ...}}}
    兼容旧格式: {"active_client_id": "xxx", ...} → 读取时自动归一化为 claiming_devices。
    读取走进程内缓存（S2-01）；缓存本身不加锁 —— 本函数的所有调用方要么已持
    `_claim_lock`，要么是只读展示路径，缓存写入是单条赋值（CPython 下原子）。"""
    data = _APP._cached_json_read(_APP.CLAIM_FILE, _APP._claim_cache, None)
    if not isinstance(data, dict):
        return {}
    # 旧格式（唯一接管者）→ 新格式（多设备集合）
    if "claiming_devices" not in data:
        old = data.get("active_client_id", "")
        devices = {}
        if old:
            devices[old] = {
                "claimed_at": data.get("claimed_at", ""),
                "owner_name": data.get("owner_name", ""),
            }
        return {"claiming_devices": devices}
    devices = data.get("claiming_devices")
    if not isinstance(devices, dict):
        devices = {}
    return {"claiming_devices": devices}


def load_claim() -> dict:
    """读取接单接管状态。"""
    with _APP._claim_lock:
        return _APP._load_claim_impl()


def _save_claim_impl(data: dict) -> None:
    """原子写入接单接管状态（无锁实现，供持锁调用方在 _claim_lock 内使用）。"""
    tmp = _APP.CLAIM_FILE + ".tmp"
    try:
        with open(tmp, "w", encoding="utf-8") as f:
            json.dump(data, f, ensure_ascii=False, indent=2)
        os.replace(tmp, _APP.CLAIM_FILE)
        # 写回后刷新缓存（S2-01；与 save_devices 同一口径）
        _APP._claim_cache["sig"] = _APP._json_file_sig(_APP.CLAIM_FILE)
        _APP._claim_cache["data"] = copy.deepcopy(data)
    except OSError as e:
        print(f"  [CLAIM] 保存接单状态失败: {e}")


def save_claim(data: dict) -> None:
    """原子写入接单接管状态。"""
    with _APP._claim_lock:
        _APP._save_claim_impl(data)


def get_claiming_devices() -> dict:
    """返回所有启用接单的设备集合 {client_id: {"claimed_at", "owner_name"}}。"""
    claim = _APP.load_claim()
    devices = claim.get("claiming_devices") or {}
    return devices


def get_claiming_device_ids() -> list:
    """返回所有启用接单的设备 client_id 列表。"""
    return list(_APP.get_claiming_devices().keys())


def is_claiming(client_id: str) -> bool:
    """指定设备是否已启用接单。"""
    return bool(client_id) and client_id in _APP.get_claiming_devices()


def get_active_printer_client():
    """返回当前「启用接单」且在线的打印机 client_id（取第一个在线接单设备）；无则 None。
    多设备接单模式下仅作兼容用途（页数分析/预约兜底等需要「任一接单设备」的场景）；
    指定设备分发请用 get_claiming_devices + is_claiming。"""
    online = set(_APP.get_active_clients())
    for cid in _APP.get_claiming_device_ids():
        if cid in online:
            return cid
    return None


def is_printer_available() -> bool:
    """是否有「启用接单」的打印机（含离线设备——离线时任务排队等其上线，提交仍被接受）。"""
    return len(_APP.get_claiming_device_ids()) > 0


def load_device_pin_order() -> list:
    """读取持久化的置顶顺序（**原始值**，尚未按当前设备集合过滤）；缺失/损坏返回空列表。"""
    data = _APP._cached_json_read(_APP.DEVICE_PIN_FILE, _APP._device_pin_cache, _APP._device_pin_lock)
    if not isinstance(data, dict):
        return []
    order = data.get("order")
    if not isinstance(order, list):
        return []
    return [c for c in order if isinstance(c, str)]


def save_device_pin_order(order: list, updated_by: str = "") -> bool:
    """原子写入置顶顺序；成功 True，失败 False（**旧文件保持原样**）。

    与 save_devices() 同一条路：临时文件 + os.replace（换 inode ⇒ 指纹缓存不会把半截文件
    当成新内容），且只在真的写好之后才刷缓存。
    """
    payload = {"order": list(order), "updated_at": int(time.time()),
               "updated_by": (updated_by or "")[:128]}
    with _APP._device_pin_lock:
        tmp = _APP.DEVICE_PIN_FILE + ".tmp"
        try:
            with open(tmp, "w", encoding="utf-8") as f:
                json.dump(payload, f, ensure_ascii=False, indent=2)
            os.replace(tmp, _APP.DEVICE_PIN_FILE)
        except OSError as e:
            print(f"  [DEV] 保存设备置顶顺序失败: {e}")
            try:
                os.unlink(tmp)
            except OSError:
                pass
            return False
        _APP._device_pin_cache["sig"] = _APP._json_file_sig(_APP.DEVICE_PIN_FILE)
        _APP._device_pin_cache["data"] = copy.deepcopy(payload)
    return True


def get_pin_valid_cids() -> set:
    """当前**可被置顶**的设备集合 = 启用接单 ∩ 注册表里存在。

    两个条件都要：接单集合才是「能被选为打印目标」的真实来源（移动端只列这些）；
    注册表里有登记才说明这台设备真的连过服务器（接单记录可能是历史残留）。
    """
    claiming = set(_APP.get_claiming_devices().keys())
    if not claiming:
        return set()
    devices = _APP.load_devices()
    return {cid for cid in claiming if isinstance(cid, str) and cid in devices}


def sanitize_pin_order(raw, valid_ids: set) -> list:
    """归一化成「实际生效」的顺序：逐项校验 → 去重保序 → 丢掉不可用 cid → 截断上限。

    元素不是 str 在这里**静默丢弃**（这条函数也服务于读路径）；请求体结构本身不对
    （非 dict / order 不是 list / 元素不是 str）由 admin_device_pin_order 直接判 400。
    """
    if not isinstance(raw, list):
        return []
    out, seen = [], set()
    for cid in raw:
        if not isinstance(cid, str):
            continue
        cid = cid.strip()
        if not cid or len(cid) > _APP.DEVICE_PIN_CID_MAXLEN:
            continue
        if cid in seen or cid not in valid_ids:
            continue
        seen.add(cid)
        out.append(cid)
        if len(out) >= _APP.DEVICE_PIN_MAX:
            break
    return out


def get_effective_pin_order() -> list:
    """本次**实际生效**的置顶顺序（已按当前设备集合过滤 —— 被过滤项不占序位）。"""
    return _APP.sanitize_pin_order(_APP.load_device_pin_order(), _APP.get_pin_valid_cids())


def _mask_person_name(name: str) -> str:
    """S2-04：对外接口里的真实姓名脱敏（保留首字，其余 *）。

    背景（DS-12/DS-13）：`/api/printer_status` 与 `/api/claiming_devices` 是**公开**接口
    （不需要登录），却直接下发设备所有者的真实姓名（如「成员B的设备 | DESKTOP-…」）——
    任何人扫一眼接口就能拿到店里员工的真实姓名 + 机器标识。管理侧的
    `/api/printer/devices`（printer token + admin scope）仍然返回真名，绑定/对账不受影响。
    """
    name = (name or "").strip()
    if not name:
        return ""
    return name[0] + "*" * max(1, len(name) - 1)


def device_display_label(client_id: str, mask: bool = False) -> str:
    """设备展示名：「{所有者}的设备 | {client_id}」，如「成员B的设备 | DESKTOP-REDACTED-0a1b2c3d4e」。
    未绑定所有者 → 直接显示 client_id。mask=True 时所有者姓名按 _mask_person_name 脱敏。"""
    if not client_id:
        return ""
    entry = _APP.get_device_entry(client_id)
    owner = entry.get("owner_name", "") or ""
    if mask:
        owner = _APP._mask_person_name(owner)
    if owner:
        return f"{owner}的设备 | {client_id}"
    return client_id


def _printer_state_payload(client_id: str) -> dict:
    """构造发给某设备的接单状态 payload（本机是否启用接单、全部接单设备、本机所有者）。
    2026-12：多设备接单 —— claiming_devices 为全部启用接单设备，is_active 表示本机是否在其中。
    2026-10：附带本机自动双面能力（本地工具据此调整双面 UI / 提示"需人工翻纸"）。"""
    claiming = _APP.get_claiming_devices()
    mine = _APP.get_device_entry(client_id)
    return {
        "claiming_devices": {cid: (entry.get("owner_name", "") or "") for cid, entry in claiming.items()},
        "is_active": client_id in claiming,
        # 本机设备信息：owner_name = 本机绑定的所有者（授权页绑定），新建标签页默认归属者用
        "owner_name": mine.get("owner_name", "") or "",
        "device_name": mine.get("device_name", "") or client_id,
        # 兼容旧字段（旧版本地工具读取 active_client_id 判断「唯一接管者」）
        "active_client_id": client_id if client_id in claiming else "",
        "active_owner_name": (claiming.get(client_id) or {}).get("owner_name", ""),
        "active_device_name": mine.get("device_name", "") if client_id in claiming else "",
        # 本机自动双面能力（服务端为准：人工盖章 > 自动探测 > 未确认）
        **_APP._device_capability_fields(client_id),
        # 本机攒批模式镜像（2026-10：本地工具上报后这里回显，便于两端对齐）
        "stack_mode": _APP._stack_state_of(client_id)["mode"],
        "stack_busy": _APP._stack_state_of(client_id)["busy"],
        # 2026-11：本机是否有一条"离线时期望"还没落地（设备端可据此提示"上线后自动应用"）
        "stack_pending": _APP._stack_intent_pending(client_id),
        # 2026-11：期望值本身（true/false/null）—— 设备端据此显示"期望开启，等待应用"
        "stack_desired": _APP._stack_desired_of(client_id),
        # 2026-12：本机暂停接单 / 仅转换模式镜像
        **_APP._mode_public_fields(client_id),
        # 2026-12：本机可用 Markdown 引擎（本地工具按设备上报）
        "md_engines": _APP._md_engines_of(client_id),
    }


def broadcast_printer_state():
    """向所有在线客户端推送当前接单状态（接管变化实时同步，设备端据此刷新 UI）。"""
    active = _APP.get_active_clients()
    if not active:
        return
    for cid in active:
        with _APP.printer_clients_lock:
            info = _APP.printer_clients.get(cid)
            sid = info["sid"] if info else None
        if not sid:
            continue
        try:
            _APP.socketio.emit("printer_state", _APP._printer_state_payload(cid), to=sid)
        except Exception as e:
            print(f"  [CLAIM] 推送接单状态到 {cid} 失败: {e}")


_EXPORT_NAMES = (
    "_apply_stack_intent_on_online",
    "_as_bool_or_none",
    "_cached_json_read",
    "_clear_stack_intent",
    "_client_sched_proto",
    "_default_printer_mode",
    "_device_accepting_orders",
    "_device_capability_fields",
    "_extract_mode_fields",
    "_file_uploader_is_admin",
    "_json_file_sig",
    "_kick_dispatch_after_mode_change",
    "_load_claim_impl",
    "_mask_person_name",
    "_merge_printer_probe",
    "_mode_public_fields",
    "_mutate_device",
    "_parse_mode_flag",
    "_parse_proto_int",
    "_printer_probe_from_request",
    "_printer_state_payload",
    "_put_queue",
    "_queue_key",
    "_queues_of",
    "_resolve_queue_capability",
    "_save_claim_impl",
    "_save_stack_intent_locked",
    "_set_client_sched_proto",
    "_set_stack_intent",
    "_set_stack_state",
    "_stack_desired_of",
    "_stack_intent_of",
    "_stack_intent_pending",
    "_stack_needs_manual_flip",
    "_stack_state_of",
    "_stack_toggle_problem",
    "_update_printer_mode",
    "broadcast_printer_state",
    "device_display_label",
    "get_active_clients",
    "get_active_printer_client",
    "get_claiming_device_ids",
    "get_claiming_devices",
    "get_device_capabilities",
    "get_device_capability",
    "get_device_entry",
    "get_device_owner",
    "get_effective_pin_order",
    "get_pin_valid_cids",
    "get_printer_mode",
    "is_admin_uploader",
    "is_claiming",
    "is_printer_available",
    "load_claim",
    "load_device_pin_order",
    "load_devices",
    "load_stack_intent",
    "register_device",
    "sanitize_pin_order",
    "save_claim",
    "save_device_pin_order",
    "save_devices",
    "set_device_manual_capability",
    "set_device_probe",
    "touch_printer_heartbeat",
)
