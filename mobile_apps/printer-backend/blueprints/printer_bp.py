# -*- coding: utf-8 -*-
"""打印机蓝图：状态/接管/模式/暂停/释放/设备管理/能力上报/攒批开关/订单视图/本地订单（B5 自 app.py 迁出，纯搬运）。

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
    raise RuntimeError("blueprints.printer_bp 必须由 app.py 导入（依赖 app 模块动态解析）")

def printer_status():
    """返回打印机在线状态（P2-13：基于心跳统计 get_active_clients，剔除心跳超时的僵尸注册）。
    2026-12：多设备接单 —— claiming_count 为启用接单的设备数（含离线），
    take_orders_online 表示是否有在线接单设备。"""
    active = _APP.get_active_clients()
    online_count = len(active)
    claiming_ids = _APP.get_claiming_device_ids()
    online_claiming = [c for c in claiming_ids if c in set(active)]
    return jsonify({
        "success": True,
        "online": online_count > 0,
        "active": online_count > 0,
        "count": online_count,
        "client_count": online_count,
        # 接单设备（多设备集合）
        "take_orders_online": len(online_claiming) > 0,
        "claiming_count": len(claiming_ids),
        "active_client_id": online_claiming[0] if online_claiming else "",
        # S2-04：公开接口不下发真实姓名（真名只在 /api/printer/devices 的管理 scope 里）
        "active_owner_name": _APP._mask_person_name(
            _APP.get_device_owner(online_claiming[0]) if online_claiming else ""),
    })


def printer_claim():
    """启用接单（加入可接单设备集合，多设备可同时启用）。
    2026-12 重构：不再是「唯一接管者」独占，勾选接单的设备都会进入可接单设备列表，
    移动端提交订单时选择目标设备；任务只会发往目标设备（未指定目标时取任一在线接单设备）。"""
    token = _APP._get_printer_token()
    if not _APP._authenticate_printer(token):
        return jsonify({"success": False, "message": "token 无效"}), 403
    data = request.get_json(silent=True) or {}
    client_id = (data.get("client_id") or "").strip()
    if not client_id or len(client_id) > 64:
        return jsonify({"success": False, "message": "client_id 无效"}), 400

    device_name = (data.get("device_name") or "").strip()[:64]
    _APP.register_device(client_id, device_name)

    with _APP._claim_lock:
        claim = _APP._load_claim_impl()
        devices = claim.get("claiming_devices")
        if not isinstance(devices, dict):
            devices = {}
        devices[client_id] = {
            "claimed_at": datetime.now().strftime("%Y-%m-%d %H:%M:%S"),
            "owner_name": _APP.get_device_owner(client_id),  # 以绑定所有者为准
        }
        claim["claiming_devices"] = devices
        _APP._save_claim_impl(claim)
    _APP.broadcast_printer_state()
    print(f"[CLAIM] 设备 {client_id} 已启用接单（当前共 {len(devices)} 台可接单设备）")
    return jsonify({"success": True, "message": "接单已启用", "active": True,
                    "claiming_count": len(devices)})


def printer_mode():
    """设备上报运行模式（暂停接单 / 仅转换）。SocketIO 断线时的 HTTP 兜底同步通道。

    body: {"client_id": "...", "accept_orders": bool, "convert_worker": bool,
           "pause_source": "manual|schedule|", "pause_reason": "...", "pause_until": "..."}
    （client_id 也可走 X-Client-Id 头）。返回 {success, 以及 _mode_public_fields}。
    """
    token = _APP._get_printer_token()
    if not _APP._authenticate_printer(token):
        return jsonify({"success": False, "message": "token 无效"}), 403
    data = request.get_json(silent=True) or {}
    if not isinstance(data, dict):
        return jsonify({"success": False, "message": "请求体必须是 JSON 对象"}), 400
    client_id = (data.get("client_id") or request.headers.get("X-Client-Id") or "").strip()
    if not client_id or len(client_id) > 64:
        return jsonify({"success": False, "message": "client_id 无效"}), 400
    if not _APP._extract_mode_fields(data):
        return jsonify({"success": False, "message": "缺少模式字段"}), 400
    _APP._update_printer_mode(client_id, data)
    return jsonify({"success": True, "client_id": client_id,
                    **_APP._mode_public_fields(client_id)})


def printer_pause_deferred():
    """暂停接单时设备退回在途任务的 HTTP 兜底通道（body: client_id + task_ids）。"""
    token = _APP._get_printer_token()
    if not _APP._authenticate_printer(token):
        return jsonify({"success": False, "message": "token 无效"}), 403
    data = request.get_json(silent=True) or {}
    if not isinstance(data, dict):
        return jsonify({"success": False, "message": "请求体必须是 JSON 对象"}), 400
    client_id = (data.get("client_id") or request.headers.get("X-Client-Id") or "").strip()
    if not client_id or len(client_id) > 64:
        return jsonify({"success": False, "message": "client_id 无效"}), 400
    n = _APP._requeue_paused_tasks(client_id, data.get("task_ids"))
    return jsonify({"success": True, "requeued": n})


def printer_release():
    """关闭接单（从可接单设备集合移除本机）。"""
    token = _APP._get_printer_token()
    if not _APP._authenticate_printer(token):
        return jsonify({"success": False, "message": "token 无效"}), 403
    data = request.get_json(silent=True) or {}
    client_id = (data.get("client_id") or "").strip()
    released = False
    with _APP._claim_lock:
        claim = _APP._load_claim_impl()
        devices = claim.get("claiming_devices")
        if isinstance(devices, dict) and client_id in devices:
            devices.pop(client_id, None)
            claim["claiming_devices"] = devices
            _APP._save_claim_impl(claim)
            released = True
    if not released:
        return jsonify({"success": True, "message": "当前设备未启用接单"})
    # 2026-11-17 生产事故：这两行原本在 `with _claim_lock:` 块内。broadcast_printer_state()
    # → _printer_state_payload() → get_claiming_devices() → load_claim() 会**再次**获取
    # _claim_lock（threading.Lock，非重入）⇒ 自锁，worker 线程永不释放，16 个 gthread
    # 全部排队等锁，整站 API 冻结（/api/pricing 都 499）。广播/打印一律留在锁外。
    _APP.broadcast_printer_state()
    print(f"[CLAIM] 设备 {client_id} 已关闭接单（剩余 {len(devices)} 台可接单设备）")
    return jsonify({"success": True, "message": "接单已关闭"})


def printer_token_create():
    """为设备签发/轮换 printer token（S1-01）。

    body: {"client_id": "...", "label": "门店机", "scopes": ["print","admin"]}
    response: {"success": true, "token": "<明文，只此一次>", "scopes": [...]}

    引导：新设备还没有自己的 token 时，用全局 TOKEN（迁移窗口，具备 admin scope）调一次；
    拿到本机 token 后应立刻写进 print_config.json 并改用它。
    """
    data = _APP._json_dict() or {}
    client_id = (data.get("client_id") or "").strip()
    if not client_id or len(client_id) > 64:
        return jsonify({"success": False, "message": "client_id 无效"}), 400
    label = (data.get("label") or "").strip()
    scopes = data.get("scopes")
    if scopes is not None and not isinstance(scopes, list):
        return jsonify({"success": False, "message": "scopes 必须是数组"}), 400
    token, scopes = _APP.issue_device_token(client_id, label=label, scopes=scopes)
    return jsonify({
        "success": True,
        "client_id": client_id,
        "token": token,
        "scopes": scopes,
        "message": "请立刻保存：明文只返回这一次",
    })


def printer_token_revoke():
    """吊销某台设备的 token（S1-01）。吊销后该设备的请求立即 403（全局 TOKEN 仍有效）。"""
    data = _APP._json_dict() or {}
    client_id = (data.get("client_id") or "").strip()
    if not client_id:
        return jsonify({"success": False, "message": "缺少 client_id"}), 400
    if not _APP.revoke_device_token(client_id):
        return jsonify({"success": False, "message": "该设备没有已签发的 token"}), 404
    return jsonify({"success": True, "client_id": client_id, "message": "已吊销"})


def printer_devices():
    """返回连接过云服务器的全部设备：计算机名称、在线状态、所有者、是否接单、自动双面能力。
    供收支清算「授权」页展示（打印机 token 鉴权，本地打印工具经 stats_server 代理调用）。"""
    token = _APP._get_printer_token()
    if not _APP._authenticate_printer(token):
        return jsonify({"success": False, "message": "token 无效"}), 403

    online_set = set(_APP.get_active_clients())
    devices = _APP.load_devices()
    result = []
    hidden_test = 0
    for cid, entry in devices.items():
        if _APP.is_test_device_id(cid):
            # 测试/联调设备默认不展示（否则授权页一屏全是 debug-*），只回计数供页面提示
            hidden_test += 1
            continue
        result.append({
            "client_id": cid,
            "device_name": entry.get("device_name", "") or cid,
            "online": cid in online_set,
            "owner_name": entry.get("owner_name", "") or "",
            "first_seen": entry.get("first_seen", ""),
            "last_seen": entry.get("last_seen", ""),
            "is_active": _APP.is_claiming(cid),
            # 定时打印能力（0 = 旧客户端；在线取本次连接，离线取历史最大值）
            "sched_proto": _APP._client_sched_proto(cid),
            # 攒批「离线期望」是否还没落地（2026-11）：true = 有人趁着离线点过开关，
            # 设备上线后会自动应用；移动端据此显示"已记录，上线后自动应用"
            "stack_pending": _APP._stack_intent_pending(cid),
            # 期望值本身（true/false/null）：与 stack_pending 配对，前端据此区分
            # 「期望开启但未落地」与「期望关闭但未落地」（2026-11）
            "stack_desired": _APP._stack_desired_of(cid),
            # 自动双面能力（三态；授权页据此标注"需人工翻纸"）
            **_APP._device_capability_fields(cid),
            # 2026-12：暂停接单 / 仅转换模式
            **_APP._mode_public_fields(cid),
            # 2026-12：该设备可用 Markdown 引擎
            "md_engines": _APP._md_engines_of(cid),
        })
    # 在线设备排前，其余按计算机名排序
    result.sort(key=lambda d: (not d["online"], d["device_name"].lower()))
    return jsonify({
        "success": True,
        "devices": result,
        "claiming_count": len(_APP.get_claiming_device_ids()),
        # 被隐藏的测试设备数（页面据此提示「已隐藏 N 台测试设备」+ 一键清理）
        "hidden_test_devices": hidden_test,
    })


def printer_stack_mode():
    """移动端远程切换某台设备的「🖐 攒批模式」（2026-10，仅管理员/超管）。

    body: {"client_id": "...", "enable": true|false}
    前提（与本地工具侧同口径，缺一不可）：
      · 该设备**确实需要攒批**（不支持自动双面、双面需人工翻纸）—— 自动双面 / 能力未确认的
        设备在移动端根本不渲染这个开关，服务端这里再拦一次（见 _stack_needs_manual_flip）；
      · 开启：该设备当前**未开**攒批 + **空闲**；
      · 关闭：该设备当前**已开**攒批 + **空闲**；
      · 忙（正在打印 / 等待人工翻纸打第二趟 / 有排队待打的请求）时一律拦下并给原因。
    实现：服务端先按镜像状态校验 → emit `set_stack_mode` 给该设备 → 等设备端回报（≤3s）
    → 用回报后的最新状态回复。设备端收到指令后会**再自查一次**（防两端状态竞态），
    最终「以设备端为准」。
    离线（2026-11）：不再拒绝 —— 记录「期望」（uploads/stack_intent.json，重启不丢），
    返回 {"success": true, "pending": true, "message": "设备离线，已记录：上线后自动应用"}；
    设备上线第一次上报 stack_state 时与期望比对，不一致就下发 `set_stack_mode`
    （带 `"reason": "offline_intent"`），设备忙/拒绝则保留期望、下次上线再试。
    ⚠ 离线路径**不校验忙闲**（状态未知），但仍要求该机型需要攒批；离线时也**不**下发任何指令。
    一律 HTTP 200，靠 body 的 success 判断（前端只读 success / message / stack_mode / stack_busy，
    离线时多读一个 pending）。
    """
    role = _APP.compute_role(getattr(g, "openid", "") or "")
    if role not in ("admin", "super_admin"):
        return jsonify({"success": False, "message": "仅管理员可以切换攒批模式"})
    data = request.get_json(silent=True) or {}
    client_id = (data.get("client_id") or "").strip()[:64]
    enable = _APP._as_bool_or_none(data.get("enable"))
    if not client_id or enable is None:
        return jsonify({"success": False, "message": "参数不完整（需要 client_id 与 enable）"})

    # 设备是否在线（心跳表）。离线不再直接拒绝 —— 见下面的期望记录分支。
    with _APP.printer_clients_lock:
        info = _APP.printer_clients.get(client_id)
    sid = info.get("sid") if info else None
    hb = info.get("heartbeat") if info else None
    online = bool(sid) and hb is not None and \
        (datetime.now() - hb).total_seconds() <= _APP.CLIENT_HEARTBEAT_TIMEOUT

    # 设备离线（2026-11）：不再拒绝，改成记录「期望」——设备上线第一次上报 stack_state 时
    # 由 _apply_stack_intent_on_online 比对并下发（reason=offline_intent）。
    # ⚠ 离线路径**不校验忙闲**（设备状态未知，判不出来，用户口径就是"先记下来"）；
    #   唯一保留的闸门是"该机型是否需要攒批"——自动双面/能力未确认的设备不留无意义的期望。
    if not online:
        st = _APP._stack_state_of(client_id)
        if not _APP._stack_needs_manual_flip(client_id):
            print(f"[stack_intent] {client_id} 离线期望被拒：该机型不需要攒批")
            return jsonify({"success": False,
                            "message": _APP._stack_toggle_problem(client_id, enable),
                            "stack_mode": st["mode"], "stack_busy": st["busy"]})
        # 2026-11-23（用户第6条）：先开又关、目标恰好等于设备**当前**状态时，这里不留「待应用」。
        # 没有变化就不该显示 ⏳，更不该让打印工具上线后先开一次再关一次 —— 直接清掉旧期望。
        # 老设备未上报过攒批状态（mode=None）时判不出来，仍按"记下期望"的老路走。
        if st.get("mode") is not None and bool(st["mode"]) == bool(enable):
            _APP._clear_stack_intent(client_id, "离线期望与设备当前状态一致，无需应用")
            print(f"[stack_intent] {client_id} 期望与当前状态一致"
                  f"（{'开启' if enable else '关闭'}）→ 不留待应用")
            return jsonify({"success": True, "pending": False,
                            "message": "设备当前已是该状态，无需应用",
                            "stack_mode": st["mode"], "stack_busy": st["busy"]})
        by = _APP.operator_display_name(getattr(g, "openid", "")) or role
        saved = _APP._set_stack_intent(client_id, enable, by=by, by_role=role)
        print(f"[stack_intent] {client_id} 设备离线 → 期望已记录"
              f"（{'开启' if enable else '关闭'}，by={by}，落盘={'成功' if saved else '失败'}）"
              f"，上线后自动应用")
        return jsonify({"success": True, "pending": True,
                        "message": "设备离线，已记录：上线后自动应用",
                        "stack_mode": st["mode"], "stack_busy": st["busy"]})

    problem = _APP._stack_toggle_problem(client_id, enable)
    if problem:
        st = _APP._stack_state_of(client_id)
        return jsonify({"success": False, "message": problem,
                        "stack_mode": st["mode"], "stack_busy": st["busy"]})

    # 下发指令并等设备端回报（设备端会再自查一次，最终状态以它为准）
    ev = threading.Event()
    with _APP.printer_stack_state_lock:
        _APP.printer_stack_waiters[client_id] = ev
        _APP.printer_stack_results.pop(client_id, None)
    try:
        # by = **操作者的昵称**（不是角色名）：设备端日志/窗口直接显示"操作者：张三"。
        # by_role 另带一份角色，便于排查权限问题（旧客户端只读 by，多一个字段无副作用）。
        _APP.socketio.emit("set_stack_mode",
                      {"enable": bool(enable),
                       "by": _APP.operator_display_name(getattr(g, "openid", "")) or role,
                       "by_role": role,
                       "request_id": uuid.uuid4().hex[:8]},
                      to=sid)
    except Exception as e:
        with _APP.printer_stack_state_lock:
            _APP.printer_stack_waiters.pop(client_id, None)
        st = _APP._stack_state_of(client_id)
        return jsonify({"success": False, "message": f"下发失败：{e}",
                        "stack_mode": st["mode"], "stack_busy": st["busy"]})

    got = ev.wait(_APP.STACK_TOGGLE_WAIT_SEC)
    with _APP.printer_stack_state_lock:
        result = _APP.printer_stack_results.pop(client_id, None) or {}
        _APP.printer_stack_waiters.pop(client_id, None)
    st = _APP._stack_state_of(client_id)
    if not got:
        return jsonify({"success": False, "message": "设备端未在 3 秒内回应，请稍后重试或刷新",
                        "stack_mode": st["mode"], "stack_busy": st["busy"]})
    ok = result.get("mode") is bool(enable)
    msg = result.get("note") or ("攒批模式已开启" if enable else "攒批模式已关闭")
    if not ok and not result.get("note"):
        msg = "设备端拒绝了本次切换"
    if ok:
        # 在线指令已生效 ⇒ 之前那条离线期望没有存在意义了（否则下次上报还会被拿出来比对）
        _APP._clear_stack_intent(client_id, "在线指令已生效，清除离线期望")
    return jsonify({"success": bool(ok), "message": msg,
                    "stack_mode": st["mode"], "stack_busy": st["busy"]})


def printer_capability():
    """写入设备的「自动双面」能力（printer token 鉴权）。

    body: {"client_id": "...", "auto_duplex": true|false|null,
           "source": "manual"(默认) | "probe",
           "printer_name"/"printer_driver"/"printer_port": 可选描述信息,
           "by": 可选（人工确认者，如成员姓名）}

    · source=manual —— 人工盖章（授权页「自动双面」下拉）。优先于自动探测，且只有再人工改
      才会变；auto_duplex=null 表示清除人工结论、回到自动探测结果。
    · source=probe —— 本地打印工具探测上报，只写探测字段，不覆盖人工结论。

    下游消费（2026-10 起）：
      · 能力随 `/api/claiming_devices`、`/api/printer/devices`、`printer_state` 下发给移动端与本地
        工具，设备列表据此标「🖐 需人工翻纸」（仅提示）、本地工具据此调整双面 UI 与提示；
      · **不再用它拦截下单**（2026-10 晚些时候按要求放开）：原「无障碍/预约 × 双面 × 该设备」的
        移动端三处入口 + 提交兜底 + 服务端 409 已全部移除，提交一律放行；订单是否真能无人值守
        完成由设备端自己负责（本地工具仍会在无人值守遇双面时挂起等人翻纸）。
    """
    token = _APP._get_printer_token()
    if not _APP._authenticate_printer(token):
        return jsonify({"success": False, "message": "token 无效"}), 403

    data = request.get_json(silent=True) or {}
    client_id = (data.get("client_id") or "").strip()[:64]
    if not client_id:
        return jsonify({"success": False, "message": "client_id 不能为空"}), 400
    if client_id not in _APP.load_devices():
        return jsonify({"success": False,
                        "message": "设备未登记（该设备需先连接过云服务器）"}), 404

    source = (data.get("source") or "manual").strip().lower()
    if source not in ("manual", "probe"):
        return jsonify({"success": False, "message": "source 只能是 manual 或 probe"}), 400

    def _queue_of(item: dict) -> str:
        return _APP._queue_key(item.get("printer_name") or item.get("queue") or "")

    def _probe_payload(item: dict) -> dict:
        probe = {}
        if "auto_duplex" in item:
            probe["auto_duplex"] = item.get("auto_duplex")
        for key, field in (("queue", "printer_name"), ("driver", "printer_driver"),
                           ("port", "printer_port")):
            val = str(item.get(field) or item.get(key) or "").strip()
            if val:
                probe[key] = val
        return probe

    # ── 批量上报（2026-12）：本地工具一次把**所有在役队列**的能力带上，免得一台设备
    #    插了两台打印机时只能记到"最后打印的那台"。每个条目同单条口径（probe/manual）。──
    batch = data.get("capabilities")
    if isinstance(batch, list):
        if len(batch) > 32:
            return jsonify({"success": False, "message": "capabilities 一次最多 32 条"}), 400
        written = 0
        for item in batch:
            if not isinstance(item, dict):
                continue
            src = (item.get("source") or "probe").strip().lower()
            if src == "manual":
                if "auto_duplex" not in item:
                    continue
                ok = _APP.set_device_manual_capability(
                    client_id, item.get("auto_duplex"), by=item.get("by") or "",
                    queue=_queue_of(item))
            else:
                probe = _probe_payload(item)
                if not probe:
                    continue
                ok = _APP.set_device_probe(client_id, probe)
            written += 1 if ok else 0
        if not written:
            return jsonify({"success": False, "message": "没有任何可写入的能力字段"}), 400
        caps = _APP.get_device_capabilities(client_id)
        print(f"[DEV] 设备 {client_id} 能力批量上报: {written}/{len(batch)} 条"
              + (f"（队列: {', '.join(list(caps)[:4])}）" if caps else ""))
        _APP.broadcast_printer_state()
        return jsonify({"success": True, "written": written,
                        "capabilities": caps, "capability": _APP.get_device_capability(client_id)})

    if source == "probe":
        probe = _probe_payload(data)
        if not probe:
            return jsonify({"success": False, "message": "没有任何可写入的探测字段"}), 400
        ok = _APP.set_device_probe(client_id, probe)
    else:
        ok = _APP.set_device_manual_capability(client_id, data.get("auto_duplex"),
                                          by=data.get("by") or "", queue=_queue_of(data))
    if not ok:
        return jsonify({"success": False, "message": "设备不存在或写入失败"}), 404

    cap = _APP.get_device_capability(client_id)
    label = {True: "支持自动双面", False: "不支持（需人工翻纸）", None: "未确认"}[cap["auto_duplex"]]
    print(f"[DEV] 设备 {client_id} 自动双面能力已更新（{source}）: {label}"
          + (f" @ {cap['printer_name']}" if cap["printer_name"] else ""))
    # 让本地工具（printer_state）与其它在线设备立刻看到新能力
    _APP.broadcast_printer_state()
    return jsonify({"success": True, "capability": cap,
                    "capabilities": _APP.get_device_capabilities(client_id)})


def claiming_devices():
    """返回全部启用接单的设备列表（含在线状态；离线设备也允许被选择发送任务，任务排队等其上线）。
    供移动端任务发起界面选择目标设备（公开接口，与 printer_status 一致）。
    2026-10：附带 auto_duplex 三态能力 —— 移动端据此禁用「不支持自动双面」设备的无障碍打印
    （null=未确认，按安全侧处理），双面文件在该设备上需人工翻纸。
    2026-10（置顶顺序）：每台设备多带 pin（true/false）与 pin_index（0 基序位，未置顶为
    null），顶层多带 pin_order（本次**实际生效**的顺序，已过滤掉不存在的/不接单的 cid）。
    置顶的设备排在最前且按置顶顺序，**在线与否不影响它的位置** —— 移动端据此默认选中
    pin_index==0 的那台（离线也照样默认选中，任务排队等它上线）。"""
    online_set = set(_APP.get_active_clients())
    claiming = _APP.get_claiming_devices()
    # 置顶顺序（读盘 + 按当前设备集合过滤）。fail-open：读不出来就是空列表 = 老口径。
    pin_order = _APP.get_effective_pin_order()
    pin_index_of = {cid: i for i, cid in enumerate(pin_order)}
    result = []
    for cid, entry in claiming.items():
        dev = _APP.get_device_entry(cid)
        online = cid in online_set
        st = _APP._stack_state_of(cid)
        # 攒批模式（2026-10）：给移动端展示「🖐 攒批中 / 攒批未开 / 未知」+ 管理员远程开关。
        # stack_can_toggle 由服务端先算一遍（该机型需要攒批 + 在线 + 已上报 + 空闲 + 状态可反向），
        # 移动端据此置灰/提示；真正切换时 /api/printer/stack_mode 还会再校验一次（并让设备端自查）。
        # ⚠ 攒批只对「不支持自动双面、需人工翻纸」的机型有意义：auto_duplex 为 true/未确认的设备
        #    在移动端**整个攒批区块都不渲染**（两边同一条判据：auto_duplex === false）。
        result.append({
            "client_id": cid,
            "device_name": dev.get("device_name", "") or cid,
            # S2-04：公开接口 —— 姓名脱敏（真名只在 /api/printer/devices 的管理 scope 里）
            "owner_name": _APP._mask_person_name(dev.get("owner_name", "") or ""),
            "online": online,
            "label": _APP.device_display_label(cid, mask=True),
            # 定时打印能力（2026-12-07）：0 = 旧客户端，不能作为定时单目标
            "sched_proto": _APP._client_sched_proto(cid),
            # 自动双面能力（三态；移动端无障碍打印的判定依据之一）
            **_APP._device_capability_fields(cid),
            "stack_mode": st["mode"],
            "stack_busy": st["busy"],
            "stack_can_toggle": bool(online) and not _APP._stack_toggle_problem(cid),
            "stack_reason": ("设备离线" if not online else _APP._stack_toggle_problem(cid)),
            # 攒批「离线期望」是否还没落地（2026-11）：设备离线时点过开关 → true，
            # 上线自动应用后清掉。移动端据此把开关置灰并显示"已记录，上线后自动应用"
            "stack_pending": _APP._stack_intent_pending(cid),
            # 期望值本身（true/false/null）：与 stack_pending 配对，前端据此区分
            # 「期望开启但未落地」与「期望关闭但未落地」（2026-11）
            "stack_desired": _APP._stack_desired_of(cid),
            # 2026-12：暂停接单 / 仅转换模式（老前端忽略新增字段）
            **_APP._mode_public_fields(cid),
            # 2026-12：该设备可用 Markdown 引擎（老客户端未上报 ⇒ ["auto"]）
            "md_engines": _APP._md_engines_of(cid),
            # 置顶（2026-10）：pin_index 是「在生效顺序里的 0 基序位」，未置顶为 null（不是 -1：
            # 前端一律用 pin_index === 0 判默认选中，null/缺字段都能被它排除掉）。
            "pin": cid in pin_index_of,
            "pin_index": pin_index_of.get(cid),
        })
    # 排序：① 置顶的在前、按置顶顺序（**离线不降级** —— 置顶就是"不管在不在线都优先"）；
    # ② 未置顶的沿用老口径「在线优先，其余按 client_id」。两组内部各自保持原口径。
    result.sort(key=lambda d: (
        d["pin_index"] is None,
        d["pin_index"] if d["pin_index"] is not None else 0,
        not d["online"],
        d["client_id"].lower(),
    ))
    return jsonify({"success": True, "devices": result, "pin_order": pin_order})


def printer_bind_owner():
    """绑定设备所有者（计算机名 → 收支成员姓名）。"""
    token = _APP._get_printer_token()
    if not _APP._authenticate_printer(token):
        return jsonify({"success": False, "message": "token 无效"}), 403
    data = request.get_json(silent=True) or {}
    client_id = (data.get("client_id") or "").strip()
    if not client_id or len(client_id) > 64:
        return jsonify({"success": False, "message": "client_id 无效"}), 400
    owner_name = (data.get("owner_name") or "").strip()[:30]

    devices = _APP.load_devices()
    entry = devices.get(client_id) or {}
    entry["owner_name"] = owner_name
    devices[client_id] = entry
    _APP.save_devices(devices)
    # 该设备正是当前接管者 → 同步接单记录中的所有者名（claim 消息用）
    # P1: _load_claim_impl 始终归一化为 {"claiming_devices": {...}}，旧键 active_client_id
    # 永不存在（原先的判断恒 False = 死代码）。
    with _APP._claim_lock:
        claim = _APP._load_claim_impl()
        claiming = claim.get("claiming_devices")
        if isinstance(claiming, dict) and client_id in claiming:
            entry_claim = claiming.get(client_id)
            if not isinstance(entry_claim, dict):
                entry_claim = {}
            entry_claim["owner_name"] = owner_name
            claiming[client_id] = entry_claim
            _APP._save_claim_impl(claim)
    # 2026-12：绑定后总是广播接单状态（含各设备自己的 owner_name），
    # 使本地工具无需重启即可立即用新所有者作为新建标签页的默认归属者
    _APP.broadcast_printer_state()
    print(f"[DEV] 设备 {client_id} 所有者绑定为「{owner_name or '未绑定'}」")
    return jsonify({"success": True, "message": "所有者已保存"})


def printer_devices_delete():
    """删除设备注册表中的一台设备（清理历史遗留 / 重复 client_id，如软件升级后产生的新 ID）。
    若删除的是当前「接单」设备则同时清空接管记录；在线设备下次连接会自动重新登记。"""
    token = _APP._get_printer_token()
    if not _APP._authenticate_printer(token):
        return jsonify({"success": False, "message": "token 无效"}), 403
    data = request.get_json(silent=True) or {}
    client_id = (data.get("client_id") or "").strip()
    if not client_id or len(client_id) > 64:
        return jsonify({"success": False, "message": "client_id 无效"}), 400

    devices = _APP.load_devices()
    existed = client_id in devices
    devices.pop(client_id, None)
    _APP.save_devices(devices)

    cleared_claim = False
    # P1: 接管记录已归一化为 claiming_devices 字典，必须按 client_id 查该字典；
    # 原 `claim.get("active_client_id")` 恒为 None → 删设备永不清接管记录，
    # 被删设备留在接单列表里，移动端仍可选中导致任务永久排队。
    with _APP._claim_lock:
        claim = _APP._load_claim_impl()
        claiming = claim.get("claiming_devices")
        if isinstance(claiming, dict) and client_id in claiming:
            claiming.pop(client_id, None)
            _APP._save_claim_impl(claim)
            cleared_claim = True

    if not existed and not cleared_claim:
        return jsonify({"success": False, "message": "设备不存在"}), 404

    _APP.broadcast_printer_state()
    print(f"[DEV] 已删除设备 {client_id}（接单接管{'已清空' if cleared_claim else '未受影响'}）")
    return jsonify({"success": True, "message": "设备已删除"})


def printer_devices_cleanup():
    """批量清理测试设备 / 长期离线的无主设备（printer token 鉴权）。

    授权页「🧹 清理测试设备」按钮调它。body（字段都可省）:
      {"dry_run": true|false,               # true=只列出将删的 id，不真删 —— **默认 true** 防误点
       "include_offline_unbound": bool,     # 额外清理"长期离线 + 从未绑定所有者"的设备
       "min_offline_days": int}             # 上面的"长期"阈值，默认 7 天

    默认只清「测试设备 id」且**离线**的：在线设备正在跑，删了它会重登但会打断当前接单/打印，
    所以一律跳过并回报。删除同时清掉这些 id 的接单记录 —— 否则僵尸「接单中」会一直挂在
    授权页，且 get_active_printer_client() 可能挑到一台永远不会干活的机器。"""
    token = _APP._get_printer_token()
    if not _APP._authenticate_printer(token):
        return jsonify({"success": False, "message": "token 无效"}), 403

    data = request.get_json(silent=True) or {}
    dry_run = bool(data.get("dry_run", True))
    include_unbound = bool(data.get("include_offline_unbound", False))
    try:
        min_days = max(0, int(data.get("min_offline_days", 7)))
    except (TypeError, ValueError):
        min_days = 7

    online = set(_APP.get_active_clients())
    devices = _APP.load_devices()
    cutoff = datetime.now() - timedelta(days=min_days)
    targets, skipped_online = [], []
    for cid, entry in devices.items():
        is_test = _APP.is_test_device_id(cid)
        if is_test:
            if cid in online:
                skipped_online.append(cid)      # 在线的不动（可能正在跑测试/接单）
            else:
                targets.append(cid)
        elif include_unbound:
            if cid in online or (entry.get("owner_name") or "").strip():
                continue
            # 人工盖过章的设备一律不碰：那是一条人工结论（例如"这台 1020 不支持自动双面"），
            # 删掉就得让人重新确认一遍。只有探测/描述信息的，丢了无所谓。
            if isinstance((entry.get("printer") or {}).get("manual_auto_duplex"), bool):
                continue
            seen = _APP._seen_dt(entry.get("last_seen", ""))
            if seen is not None and seen < cutoff:
                targets.append(cid)

    if dry_run:
        return jsonify({
            "success": True, "dry_run": True, "count": len(targets),
            "client_ids": targets[:200], "skipped_online": skipped_online[:50],
            "message": f"将清理 {len(targets)} 台（在线跳过 {len(skipped_online)} 台）",
        })

    removed = _APP._delete_devices(targets, reason="授权页批量清理")
    return jsonify({
        "success": True, "dry_run": False, "removed": len(removed),
        "client_ids": removed[:200], "skipped_online": skipped_online[:50],
        "message": f"已清理 {len(removed)} 台测试/无主设备",
    })


def printer_orders_view():
    """智能助手（小印）查看云端订单数据 —— 只读、**不限时间**。

    为什么单独开一个口：`/api/orders`、`/api/admin/recent_orders` 都走 `@login_required`
    （微信用户/管理员会话），本地打印工具手里只有**设备 token**，拿不到用户会话；
    而它正是打印现场那台机器，让小印经由它看订单是最短的一条路。

    鉴权：printer token 且必须有 admin scope（与其它 /api/printer/* 管理口同一把闸门）。
    只读：没有任何写路径 —— 不改状态、不改金额、不通知设备。

    查询参数（全部可省；**默认不按时间过滤 = 全量历史**）：
      order    订单号精确（HN20261105-0015）或 order_id；
      status   逗号分隔的聚合状态（sent,failed,timeout,abandoned,canceled…）；
      source   wechat / app / local（local 的别名 cloud = wechat）；
      owner    归属名模糊匹配（orders.owner_name）；
      file     文件名模糊匹配（order_files.file_name）；
      since    起始时间（含），YYYY-MM-DD 或 YYYY-MM-DD HH:MM:SS；
      until    截止时间（含）；
      limit    1..1000，默认 200；offset 默认 0。

    返回：{success, total, limit, offset, since, until, orders, summary}
      · total/summary 都是**过滤后、分页前**的统计；
      · summary = {orders, amount, by_status, by_source, first_at, last_at}；
      · orders 每项字段与「最近订单」卡片一致（页数/张数/金额同一份口径）。
    """
    client_key = ((request.headers.get("X-Client-Id") or "").strip()
                  or (request.remote_addr or ""))
    if not _APP._rate_limit_ok(f"printer_orders:{client_key}", 60, 60):
        return jsonify({"success": False, "message": "请求过于频繁，请稍后再试"}), 429

    def _norm_time(raw, is_until):
        """把 YYYY-MM-DD / YYYY-MM-DD HH:MM / 完整时间统一成 created_at 的存储格式。"""
        text = str(raw or "").strip()
        if not text:
            return ""
        for fmt in ("%Y-%m-%d %H:%M:%S", "%Y-%m-%d %H:%M", "%Y-%m-%d"):
            try:
                dt = datetime.strptime(text, fmt)
            except ValueError:
                continue
            if fmt == "%Y-%m-%d":
                # 只给日期时：since 取当天 00:00:00，until 取当天 23:59:59（含整天）
                dt = dt.replace(hour=23 if is_until else 0,
                                minute=59 if is_until else 0,
                                second=59 if is_until else 0)
            return dt.strftime("%Y-%m-%d %H:%M:%S")
        raise ValueError(text)

    try:
        since = _norm_time(request.args.get("since"), False)
        until = _norm_time(request.args.get("until"), True)
    except ValueError as e:
        return jsonify({"success": False,
                        "message": f"时间格式不对：{e}（用 YYYY-MM-DD 或 YYYY-MM-DD HH:MM:SS）"}), 400
    try:
        limit = int(request.args.get("limit") or 200)
    except ValueError:
        return jsonify({"success": False, "message": "limit 必须是整数"}), 400
    limit = max(1, min(1000, limit))
    try:
        offset = int(request.args.get("offset") or 0)
    except ValueError:
        return jsonify({"success": False, "message": "offset 必须是整数"}), 400
    offset = max(0, offset)

    where, params = [], []
    order_arg = (request.args.get("order") or "").strip()
    if order_arg:
        if order_arg.isdigit():
            where.append("id = ?")
            params.append(int(order_arg))
        else:
            where.append("order_number = ?")
            params.append(order_arg)
    src = (request.args.get("source") or "").strip().lower()
    if src in ("wechat", "app", "local"):
        where.append("source = ?")
        params.append(src)
    elif src == "cloud":
        where.append("source = 'wechat'")
    owner_kw = (request.args.get("owner") or "").strip()
    if owner_kw:
        where.append("owner_name LIKE ?")
        params.append(f"%{owner_kw}%")
    if since:
        where.append("created_at >= ?")
        params.append(since)
    if until:
        where.append("created_at <= ?")
        params.append(until)
    file_kw = (request.args.get("file") or "").strip()
    if file_kw:
        where.append("id IN (SELECT order_id FROM order_files WHERE file_name LIKE ?)")
        params.append(f"%{file_kw}%")
    status_filter = [s.strip() for s in (request.args.get("status") or "").split(",") if s.strip()]

    sql = ("SELECT id, order_number, openid, owner_name, source, created_at, copies, "
           "page_count, duplex, total_price, status, is_admin_print, manual_status_by, "
           "manual_status_at FROM orders")
    if where:
        sql += " WHERE " + " AND ".join(where)
    sql += " ORDER BY created_at DESC, id DESC"

    conn = _APP.get_db()
    try:
        rows = conn.execute(sql, params).fetchall()
        files_by_order = {}
        ids = [r["id"] for r in rows]
        for i in range(0, len(ids), 500):      # SQLite 老版本变量上限 999，分批查
            chunk = ids[i:i + 500]
            ph = ",".join("?" * len(chunk))
            for f in conn.execute(
                f"SELECT order_id, page_count, copies, duplex, page_range, simplex_pages, "
                f"reject_reason, file_name FROM order_files WHERE order_id IN ({ph}) "
                f"ORDER BY order_id, id", chunk
            ).fetchall():
                files_by_order.setdefault(f["order_id"], []).append(dict(f))
        profiles = {}
        openids = sorted({str(r["openid"] or "") for r in rows
                          if r["openid"] and str(r["openid"]) != "local"})
        if openids:
            # 昵称在独立的 users.db（orders.db 里没有 users 表）
            user_conn = _APP.get_user_db()
            try:
                for i in range(0, len(openids), 500):
                    chunk = openids[i:i + 500]
                    ph = ",".join("?" * len(chunk))
                    for u in user_conn.execute(
                        f"SELECT openid, nickname FROM users WHERE openid IN ({ph})", chunk
                    ).fetchall():
                        profiles[u["openid"]] = {"nickname": u["nickname"] or ""}
            finally:
                user_conn.close()
        orders = [_APP._order_view_dict(conn, r, files_by_order.get(r["id"]) or [], profiles)
                  for r in rows]
    finally:
        conn.close()

    if status_filter:
        # 状态是**聚合**出来的（一个订单多个子任务），只能在组装后过滤，不能在 SQL 里筛
        orders = [o for o in orders if o["status"] in status_filter]

    by_status = {}
    by_source = {}
    for o in orders:
        by_status[o["status"]] = by_status.get(o["status"], 0) + 1
        by_source[o["source"]] = by_source.get(o["source"], 0) + 1
    summary = {
        "orders": len(orders),
        "amount": round(sum(o["total_price"] for o in orders), 2),
        "by_status": by_status,
        "by_source": by_source,
        "first_at": orders[-1]["created_at"] if orders else "",
        "last_at": orders[0]["created_at"] if orders else "",
    }
    total = len(orders)
    page_orders = orders[offset:offset + limit]
    print(f"[printer_orders] {client_key} 查询订单 total={total}"
          f"（since={since or '-'} until={until or '-'} "
          f"status={','.join(status_filter) or '-'}）→ 返回 {len(page_orders)} 条")
    return jsonify({"success": True, "total": total, "limit": limit, "offset": offset,
                    "since": since, "until": until,
                    "orders": page_orders, "summary": summary})


def local_orders():
    """本地打印工具上报本地打印任务。需 token 认证。

    v4.6：支持预留上报——本地工具点击「复制价格」后先以 status='reserved' 上报完整
    订单信息（文件明细 + 备注 + 价格），使"已预留"订单在后端非空占位；打印完成再以
    status='sent' 覆盖（或断线重连按本地是否已打印选择状态）。两次上报都会删旧插新
    覆盖文件明细与备注，保证后端信息与本地一致。"""
    token = _APP._get_printer_token() or (request.get_json(silent=True) or {}).get("token", "")
    if not _APP._authenticate_printer(token):
        return jsonify({"success": False, "message": "token 无效"}), 403

    data = request.get_json(silent=True) or {}
    order_number = data.get("order_number", "")
    files = data.get("files", [])
    total_price = data.get("total_price", 0)
    created_at = data.get("created_at", datetime.now().strftime("%Y-%m-%d %H:%M:%S"))
    # created_at 口径（2026-11，硬规矩）：**created_at = 订单首次生成（首次与服务器交互）时刻，
    # 此后不可覆盖**。它只在 INSERT 时写入：
    #   · /api/next_order_number 预留单 → 服务器 now；
    #   · 本地工具离线首同步（本接口 INSERT 分支）→ 允许用 payload 里的 created_at。
    # 已存在的行（预留单转正式单 / 重复上报）**一律不写 created_at** —— 否则同一张单的
    # "下单时间"会随每次上报漂移：等待时长（print_started_at − created_at）、按日期统计与
    # 结算区间都跟着变，甚至出现负等待。
    # 与 2026-11-02 的 finished_at 口径取舍：finished_at（打印完成时刻）允许设备上报覆盖，
    # 因为它描述的是"最后一次真的出纸"的物理事实；created_at 是账期归属的锚点，不能被改写。
    # 订单归属标记（本地工具订单号右侧下拉 + 勾选框）
    owner_name = (data.get("owner_name", "") or "").strip()
    is_admin_print = data.get("is_admin_print")
    if is_admin_print is not None:
        is_admin_print = 1 if is_admin_print else 0
    # 上报状态：'sent'（打印完成）/ 'reserved'（预留占位，复制价格后未打印）
    status = data.get("status", "sent")
    if status not in ("sent", "reserved"):
        status = "sent"
    # 订单备注（≤100 字）
    remark = str(data.get("remark", "") or "")[:100]
    # 接收设备（多设备接单）：本地工具上报本机 client_id，用于记录订单「接单设备」
    # 2026-11-03（HN20261103-0014/0035/0036 三单归属空白）加一道兜底：payload 里没有
    # client_id 时回落请求头 `X-Client-Id`（客户端会话级设备身份）。旧客户端两条都缺，
    # 下面 sent 分支会记一条 warning，不再静默丢归属。
    report_client_id = (data.get("client_id") or "").strip()
    if not report_client_id:
        try:
            report_client_id = (request.headers.get("X-Client-Id") or "").strip()
        except Exception:
            report_client_id = ""

    if not order_number or not files:
        return jsonify({"success": False, "message": "缺少 order_number 或 files"}), 400

    conn = _APP.get_db()
    try:
        # 查询是否已存在占位记录（由 /api/next_order_number 创建，或离线同步重复提交）
        existing = conn.execute(
            "SELECT id, status FROM orders WHERE order_number = ?", (order_number,)
        ).fetchone()

        order_file_label = f"本地打印 {len(files)} 个文件"

        if existing:
            order_id = existing["id"]
            old_status = existing["status"]
            # 如果已经是 sent/accepted 等终态 → 幂等跳过（预留上报不覆盖已完成的订单）
            if old_status in ("sent", "accepted"):
                conn.close()
                return jsonify({"success": True, "message": "订单已存在，跳过同步", "order_id": order_id})

            # 🔴 来源闸门（2026-10-18 现场：小程序订单打印后变「本地」）：
            # 本接口只该改写**本地打印工具自己开的单**（`/api/next_order_number` 预留时写
            # openid='local', source='local'）。云端用户订单（openid=微信/设备号、
            # source='wechat'/'app'）**绝不能**被这里改成 local —— 那会让结算页的来源徽标、
            # 「订单构成」「本地/云端」筛选、按来源对账全部错位，顾客身份也丢了。
            # 修复后的副作用评估：云端单的完成/失败仍由 print_success / print_failed
            # （按 task_id）回报，不依赖本接口；本地单的预留→正式流程不受影响。
            src_row = conn.execute(
                "SELECT openid, source FROM orders WHERE id = ?", (order_id,)
            ).fetchone()
            is_local_order = bool(
                src_row
                and (str(src_row["openid"] or "") == "local"
                     or str(src_row["source"] or "") in ("", "local"))
            )
            if not is_local_order:
                conn.close()
                try:
                    _APP.app.logger.warning(
                        "local_orders 拒绝改写云端订单来源: order_number=%s openid=%s source=%s",
                        order_number,
                        src_row["openid"] if src_row else "",
                        src_row["source"] if src_row else "",
                    )
                except Exception:
                    pass
                return jsonify({
                    "success": True,
                    "message": "该订单号属于云端订单，已忽略本地来源改写",
                    "order_id": order_id,
                    "ignored": True,
                })

            # 更新占位记录为正式订单（reserved 占位 → reserved 完整 或 sent），并覆盖备注。
            # ⚠ 刻意**不写 created_at**（2026-11）：订单首次生成时刻不可被重复上报改写，
            # 详见本函数开头 created_at 口径注释。重复上报只更新内容，不动时间锚点。
            conn.execute(
                """UPDATE orders SET file = ?, total_price = ?, status = ?,
                                     source = 'local', remark = ?
                   WHERE id = ?""",
                (order_file_label, total_price, status, remark, order_id),
            )
            # 归属标记：本地工具上报时随订单写入（缺失则默认占位名/管理员自行打印，
            # 与历史无标记订单的处理保持一致）
            conn.execute(
                "UPDATE orders SET owner_name = ?, is_admin_print = ? WHERE id = ?",
                (owner_name or _APP.DEFAULT_OWNER_NAME, is_admin_print if is_admin_print is not None else 1, order_id),
            )
            # 清除旧子任务（如果有），重新插入
            conn.execute("DELETE FROM order_files WHERE order_id = ?", (order_id,))
        else:
            # 新插入（离线同步或直接调用场景）
            conn.execute(
                """INSERT INTO orders (file, copies, status, created_at, openid, order_number,
                                       total_price, source, owner_name, is_admin_print, remark)
                   VALUES (?, 1, ?, ?, 'local', ?, ?, 'local', ?, ?, ?)""",
                (order_file_label, status, created_at, order_number, total_price,
                 owner_name or _APP.DEFAULT_OWNER_NAME, is_admin_print if is_admin_print is not None else 1,
                 remark),
            )
            order_id = conn.execute("SELECT last_insert_rowid()").fetchone()[0]

        # 本地订单的开始打印时间（print_started_at）：sent 上报发生在打印启动那一刻，
        # 由服务器时钟写入（与 created_at 同源，等待时长才可信）。幂等——仅首次写入，
        # 重打/重复上报不覆盖；reserved 预留上报（复制价格时刻）不写。
        if status == "sent":
            conn.execute(
                """UPDATE orders SET print_started_at =
                       COALESCE(NULLIF(print_started_at, ''), ?)
                   WHERE id = ?""",
                (datetime.now().strftime("%Y-%m-%d %H:%M:%S"), order_id),
            )
            # 记录接收设备（首次写入，幂等；本地直接打印的订单归属本机）
            if report_client_id:
                conn.execute(
                    "UPDATE orders SET received_client = COALESCE(NULLIF(received_client, ''), ?) WHERE id = ?",
                    (report_client_id, order_id),
                )
            else:
                # 上报里没有任何设备身份 ⇒ 这单的「接单设备」永远补不回来（上面的幂等返回
                # 挡住了后续任何重试）。以前这里完全静默，2026-11-03 三单空白只能靠翻
                # gunicorn 日志倒推；现在留一条可 grep 的 warning，直接点名订单号。
                try:
                    _rc = conn.execute(
                        "SELECT received_client FROM orders WHERE id = ?", (order_id,)
                    ).fetchone()
                    if not (_rc["received_client"] or "").strip():
                        _APP.app.logger.warning(
                            "local_orders 收到 sent 上报但缺 client_id（接单设备将为空）: "
                            "order_number=%s status=%s keys=%s",
                            order_number, status, sorted(data.keys()),
                        )
                except Exception:
                    pass

        # 子任务状态：预留单用 'reserved'（不进 queued 推送链路，聚合也不污染为 sent），
        # 打印完成上报用 'sent'
        sub_status = "reserved" if status == "reserved" else "sent"
        for _pos, f_info in enumerate(files):
            # 顺序与集合（2026-12-01）：本地工具上报 files[] 时带上 sort_index / bundle_id /
            # bundle_label；旧客户端不带 ⇒ sort_index = 上报顺序、集合为空，读取顺序与历史一致。
            try:
                _sort_index = int(f_info.get("sort_index", _pos))
            except (TypeError, ValueError):
                _sort_index = _pos
            conn.execute(
                """INSERT INTO order_files (order_id, file_name, copies, page_count,
                                            total_price, status, duplex, created_at, page_range,
                                            sort_index, bundle_id, bundle_label)
                   VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)""",
                (order_id, f_info.get("file_name", ""), f_info.get("copies", 1),
                 f_info.get("page_count", 0), f_info.get("cost", 0),
                 sub_status, f_info.get("duplex", "on"), created_at, f_info.get("page_range", ""),
                 _sort_index, str(f_info.get("bundle_id", "") or "")[:64],
                 str(f_info.get("bundle_label", "") or "")[:64]),
            )
        # 父单 page_count 汇总（2026-10-30 修）：旧写法从不写这一列 —— 新建单走 INSERT 建表默认值
        # （DEFAULT 1）、预留单走 UPDATE 也不带它，于是「本地打印 5 个文件」这类多文件单在结算页
        # 明细里永远显示 1 页（现场 HN20261030-0021：实际 116 页、父单记 1 页、钱只收了 6.90）。
        # 只在汇总值 > 0 时写：子行页数为 0（转换还没统计完就点了开始打印的脏数据）时宁可留下旧值，
        # 也别把父单写成 0 页。单价列（price_per_page）不动 —— 本地单的钱是各子行合计，父单没有单一单价。
        if files:
            try:
                _parent_pages = sum(int(f.get("page_count") or 0) for f in files)
            except Exception:
                _parent_pages = 0
            if _parent_pages > 0:
                conn.execute(
                    "UPDATE orders SET page_count = ? WHERE id = ?",
                    (_parent_pages, order_id),
                )
        conn.commit()
        return jsonify({"success": True, "order_id": order_id})
    except Exception as e:
        conn.rollback()
        print(f"[ERROR] {request.method} {request.path} exc={type(e).__name__}: "
              f"{_APP._redact_paths(_APP._scrub_secret(str(e)))[:160]}")
        return jsonify({"success": False, "message": "服务器内部错误"}), 500
    finally:
        conn.close()


def local_order_status():
    """本地打印工具回报**本地订单**的失败（2026-10-23 现场：缺纸中止 / 放弃整叠后仍是「已完成」）。

    为什么需要这个接口：本地单的 `status='sent'` 是**打印启动那一刻**由 `/api/local_orders`
    写下的（单据化 + 幂等：重复上报直接跳过），那条链路**没有失败分支** —— 打印缺纸中止、
    操作员在 Windows 打印管理器里取消作业、攒批模式「放弃整叠」，订单一律留在「已完成」，
    结算页照算收益（HN20261023-0010 / -0013 现场）。云端单不受影响：它们的终态由
    print_success / print_failed 按 task_id 管，此接口对它们一律忽略。

    只允许把 `reserved` / `sent` 的**本地单**改成 `failed`：
      · 云端单（source = wechat/app）→ 忽略（按订单号改会绕过任务归属校验）；
      · `canceled` / `abandoned` / `rejected`（人工订正成"云端不要再打"的终态）→ 不覆盖；
      · `failed` → 幂等成功（重复上报不重复写）。
    父单与它的**全部**子任务一起改（`aggregate_order_status()` 口径：含 failed → failed），
    并清空子任务 `locked_at`（终态不该再被反馈超时 / 孤儿回收盯上）。

    畸形请求体（数组/字符串/数字/布尔、深嵌套 RecursionError）一律 fail-closed：
    未认证 403 / 带 token 400，绝不 500。
    """
    try:
        data = request.get_json(silent=True)
    except Exception:
        data = None
    if not isinstance(data, dict):
        data = {}
    token = _APP._get_printer_token() or str(data.get("token") or "")
    if not _APP._authenticate_printer(token):
        return jsonify({"success": False, "message": "token 无效"}), 403

    order_number = data.get("order_number")
    if not isinstance(order_number, str):
        return jsonify({"success": False, "message": "缺少 order_number"}), 400
    order_number = order_number.strip()
    if not order_number or len(order_number) > 64:
        return jsonify({"success": False, "message": "order_number 不合法"}), 400
    raw_status = data.get("status", "failed")
    status = raw_status.strip().lower() if isinstance(raw_status, str) else ""
    if status != "failed":
        return jsonify({"success": False, "message": "只支持 status=failed"}), 400
    reason = str(data.get("reason") or "")[:200]

    with _APP.db_lock:
        conn = _APP.get_db_conn()
        try:
            conn.execute("BEGIN IMMEDIATE")
            row = conn.execute(
                "SELECT id, status, openid, source FROM orders WHERE order_number = ?",
                (order_number,),
            ).fetchone()
            if not row:
                conn.rollback()
                return jsonify({"success": True, "changed": False,
                                "message": "订单不存在（可能还没上报成功）"})
            order_id = row["id"]
            old_status = str(row["status"] or "")
            is_local = (str(row["openid"] or "") == "local"
                        or str(row["source"] or "") in ("", "local"))
            if not is_local:
                conn.rollback()
                try:
                    _APP.app.logger.warning(
                        "local_order_status 忽略云端订单: order_number=%s openid=%s source=%s",
                        order_number, row["openid"], row["source"])
                except Exception:
                    pass
                return jsonify({"success": True, "changed": False, "ignored": True,
                                "message": "该订单属于云端订单，已忽略（终态由 task 回报决定）"})
            if old_status in ("canceled", "abandoned", "rejected", "timeout"):
                conn.rollback()
                return jsonify({"success": True, "changed": False, "order_id": order_id,
                                "message": f"订单已是终态 {old_status}，不覆盖"})
            if old_status == "failed":
                conn.rollback()
                return jsonify({"success": True, "changed": False, "order_id": order_id,
                                "message": "订单已是失败态"})
            # 2026-11：客户端带上来的失败原因落进子任务 reject_reason —— 原先解析了却直接丢弃，
            # 用户只看到"打印失败"四个字，查不出是缺纸、卡纸还是驱动报错。
            conn.execute(
                "UPDATE order_files SET status = 'failed', locked_at = '', reject_reason = ?"
                " WHERE order_id = ?",
                (reason, order_id),
            )
            conn.execute("UPDATE orders SET status = 'failed' WHERE id = ?", (order_id,))
            conn.commit()
        except Exception:
            conn.rollback()
            raise
        finally:
            conn.close()

    print(f"  [LOCAL-FAIL] 本地订单 {order_number} #{order_id} {old_status} → failed（{reason}）")
    return jsonify({"success": True, "changed": True, "order_id": order_id,
                    "previous_status": old_status, "status": "failed"})


def local_order_metrics():
    """本地打印工具上报「这次打印的墨量覆盖率」明细（2026-12-02 覆盖率计划）。

    请求体：{"order_number": "HN20261202-0003", "client_id": "...",
             "files": [{"file_name": "a.pdf", "page_count": 3, "copies": 1,
                        "run_id": "uuid", "printed_at": "...",
                        "cov_milli": "91,12,0", "source": "gdi"}]}
    · 只允许本地单（source 为空/local、openid='local'）；云端单走 print_success 的 coverage 字段。
    · 幂等键 = (order_id, order_file_id, file_key, run_id)：离线队列重放不会翻倍。
    · file_key = md5(file_name.strip().lower())：本地单 order_files.id 每次上报都 DELETE+重插，
      行 id 会变（硬规矩 16），只能靠订单号 + 文件名归一找文件。
    · page_count 缺省时按上报页数兜底；长度超过 page_count×copies 一律截断（客户端脏数据）。
    畸形请求体一律 fail-closed：未认证 403 / 带 token 400，绝不 500。
    """
    try:
        data = request.get_json(silent=True)
    except Exception:
        data = None
    if not isinstance(data, dict):
        data = {}
    token = _APP._get_printer_token() or str(data.get("token") or "")
    if not _APP._authenticate_printer(token):
        return jsonify({"success": False, "message": "token 无效"}), 403

    order_number = data.get("order_number")
    if not isinstance(order_number, str):
        return jsonify({"success": False, "message": "缺少 order_number"}), 400
    order_number = order_number.strip()
    if not order_number or len(order_number) > 64:
        return jsonify({"success": False, "message": "order_number 不合法"}), 400
    files = data.get("files")
    if not isinstance(files, list) or not files or len(files) > 200:
        return jsonify({"success": False, "message": "files 不合法"}), 400

    def _milli_list(raw):
        if isinstance(raw, str):
            parts = [p for p in raw.split(",") if p.strip() != ""]
        elif isinstance(raw, (list, tuple)):
            parts = list(raw)
        else:
            return None
        out = []
        for p in parts:
            try:
                out.append(max(0, min(1000, int(float(p)))))
            except (TypeError, ValueError):
                return None
        return out or None

    inserted = 0
    with _APP.db_lock:
        conn = _APP.get_db_conn()
        try:
            conn.execute("BEGIN IMMEDIATE")
            row = conn.execute(
                "SELECT id, openid, source FROM orders WHERE order_number = ?",
                (order_number,),
            ).fetchone()
            if not row:
                conn.rollback()
                return jsonify({"success": True, "changed": False, "inserted": 0,
                                "message": "订单不存在（可能还没上报成功）"})
            order_id = int(row["id"])
            if not (str(row["openid"] or "") == "local"
                    or str(row["source"] or "") in ("", "local")):
                conn.rollback()
                try:
                    _APP.app.logger.warning(
                        "local_order_metrics 忽略云端订单: %s source=%s",
                        order_number, row["source"])
                except Exception:
                    pass
                return jsonify({"success": True, "changed": False, "inserted": 0,
                                "ignored": True, "message": "该订单属于云端订单，已忽略"})
            # 订单内文件按归一键建索引（一次查询，避免每文件一条 SQL）
            by_key = {}
            for fr in conn.execute(
                    "SELECT id, file_name, page_count, copies FROM order_files WHERE order_id = ?",
                    (order_id,)).fetchall():
                by_key[_APP._coverage_key(fr["file_name"])] = fr
            for item in files:
                if not isinstance(item, dict):
                    continue
                fname = item.get("file_name")
                if not isinstance(fname, str) or not fname.strip() or len(fname) > 255:
                    continue
                run_id = str(item.get("run_id") or "").strip()
                if not run_id or len(run_id) > 64:
                    continue
                milli = _milli_list(item.get("cov_milli"))
                if not milli:
                    continue
                fkey = _APP._coverage_key(fname)
                frow = by_key.get(fkey)
                try:
                    copies = max(1, int(item.get("copies") or (frow["copies"] if frow else 1)))
                except (TypeError, ValueError):
                    copies = 1
                try:
                    page_count = int(item.get("page_count") or (frow["page_count"] if frow else 0))
                except (TypeError, ValueError):
                    page_count = 0
                limit = (page_count * copies) if (page_count > 0 and copies > 0) else len(milli)
                if limit > 0:
                    milli = milli[:limit]
                cov = {
                    "run_id": run_id,
                    "pages": milli,
                    "blanks": item.get("blanks") or 0,
                    "printed_at": item.get("printed_at") or "",
                    "source": "gdi" if str(item.get("source") or "") != "unmeasured" else "gdi",
                }
                if _APP._record_coverage(conn, order_id, int(frow["id"]) if frow else 0, fkey, cov):
                    inserted += 1
                else:
                    # 已存在的 run（离线队列重放）只做聚合兜底，不算新增
                    _APP._refresh_order_coverage(conn, order_id)
            conn.commit()
        except Exception:
            conn.rollback()
            raise
        finally:
            conn.close()
    print(f"  [COVERAGE] 本地订单 {order_number} #{order_id} 覆盖率明细 +{inserted}")
    return jsonify({"success": True, "changed": bool(inserted),
                    "order_id": order_id, "inserted": inserted})


def local_order_stage():
    """本地打印工具回报「这一单手动双面走到哪一趟了」（只碰显示层字段）。

    请求体：{"order_number": "HN20261119-0040", "stage": "pass2_wait",
             "reason": "等待操作员翻纸", "restore": false}
      · stage 为空 = 这一单的双面流程结束（成功或放弃），清掉中间态；
      · restore=true 且 stage 为空 = 半成品补救**补打成功**，把 failed 修回 sent；
      · 云端单（source=wechat/app）一律忽略：它们的双面由设备端自己管，按订单号改会
        绕过任务归属校验。
    畸形请求体（数组/字符串/数字/布尔）一律 fail-closed：未认证 403 / 带 token 400。
    """
    try:
        data = request.get_json(silent=True)
    except Exception:
        data = None
    if not isinstance(data, dict):
        data = {}
    token = _APP._get_printer_token() or str(data.get("token") or "")
    if not _APP._authenticate_printer(token):
        return jsonify({"success": False, "message": "token 无效"}), 403

    order_number = data.get("order_number")
    if not isinstance(order_number, str):
        return jsonify({"success": False, "message": "缺少 order_number"}), 400
    order_number = order_number.strip()
    if not order_number or len(order_number) > 64:
        return jsonify({"success": False, "message": "order_number 不合法"}), 400
    raw_stage = data.get("stage", "")
    stage = raw_stage.strip().lower() if isinstance(raw_stage, str) else ""
    if stage not in _APP.DUPLEX_STAGES:
        return jsonify({"success": False,
                        "message": "stage 不合法（只支持 " +
                                   " / ".join(s or "空" for s in _APP.DUPLEX_STAGES) + "）"}), 400
    note = str(data.get("reason") or data.get("note") or "")[:200]
    restore = bool(data.get("restore"))

    with _APP.db_lock:
        conn = _APP.get_db_conn()
        try:
            conn.execute("BEGIN IMMEDIATE")
            row = conn.execute(
                "SELECT id, status, openid, source, duplex_stage FROM orders"
                " WHERE order_number = ?",
                (order_number,),
            ).fetchone()
            if not row:
                conn.rollback()
                return jsonify({"success": True, "changed": False,
                                "message": "订单不存在（可能还没上报成功）"})
            order_id = row["id"]
            old_status = str(row["status"] or "")
            old_stage = str(row["duplex_stage"] or "")
            is_local = (str(row["openid"] or "") == "local"
                        or str(row["source"] or "") in ("", "local"))
            if not is_local:
                conn.rollback()
                try:
                    _APP.app.logger.warning(
                        "local_order_stage 忽略云端订单: order_number=%s openid=%s source=%s",
                        order_number, row["openid"], row["source"])
                except Exception:
                    pass
                return jsonify({"success": True, "changed": False, "ignored": True,
                                "message": "该订单属于云端订单，已忽略（双面由设备端自己管）"})
            if old_status in ("canceled", "abandoned", "rejected"):
                conn.rollback()
                return jsonify({"success": True, "changed": False, "order_id": order_id,
                                "message": f"订单已是终态 {old_status}，不覆盖"})
            new_status = old_status
            # 「半成品补救」补打成功 → 把这一单从 failed 修回 sent（唯一的回滚入口）。
            # 只认显式 restore=true，避免普通收尾（stage=''）把人工订正的失败单洗白。
            if restore and stage == "" and old_status == "failed":
                conn.execute(
                    "UPDATE order_files SET status = 'sent', reject_reason = ''"
                    " WHERE order_id = ? AND status = 'failed'",
                    (order_id,),
                )
                conn.execute("UPDATE orders SET status = 'sent' WHERE id = ?", (order_id,))
                new_status = "sent"
            conn.execute(
                "UPDATE orders SET duplex_stage = ?, duplex_note = ? WHERE id = ?",
                (stage, note, order_id),
            )
            conn.commit()
        except Exception:
            conn.rollback()
            raise
        finally:
            conn.close()

    _tail = ""
    if new_status != old_status:
        _tail += f"，状态 {old_status} → {new_status}"
    if note:
        _tail += f"（{note}）"
    print(f"  [LOCAL-STAGE] 本地订单 {order_number} #{order_id}"
          f" 双面阶段 {old_stage or '-'} → {stage or '-'}{_tail}")
    return jsonify({"success": True, "changed": True, "order_id": order_id,
                    "duplex_stage": stage, "previous_stage": old_stage,
                    "previous_status": old_status, "status": new_status})


def dl_printer_current_code():
    """设备端（本地打印工具）：只读拿当前内部码，给内部人员复制用。"""
    conn = _APP.get_user_db()
    try:
        row = _APP.ensure_internal_download_code(conn, by="printer")
        conn.commit()
    finally:
        conn.close()
    return jsonify({
        "success": True,
        "code": _APP._dl_format_code(row.get("code") or ""),
        "cdkey": row.get("code") or "",
        "mode": row.get("mode") or "periodic",
        "expires_at": row.get("expires_at") or "",
        "cos_ready": _APP._dl_cos_ready(),
        "github_url": _APP.UPDATE_GITHUB_RELEASE_URL,
    })


_EXPORT_NAMES = (
    "claiming_devices",
    "dl_printer_current_code",
    "local_order_metrics",
    "local_order_stage",
    "local_order_status",
    "local_orders",
    "printer_bind_owner",
    "printer_capability",
    "printer_claim",
    "printer_devices",
    "printer_devices_cleanup",
    "printer_devices_delete",
    "printer_mode",
    "printer_orders_view",
    "printer_pause_deferred",
    "printer_release",
    "printer_stack_mode",
    "printer_status",
    "printer_token_create",
    "printer_token_revoke",
)


_ROUTES = (
    ('/api/printer_status', 'printer_status', ('GET',), ()),
    ('/api/printer/claim', 'printer_claim', ('POST',), ()),
    ('/api/printer/mode', 'printer_mode', ('POST',), ()),
    ('/api/printer/pause_deferred', 'printer_pause_deferred', ('POST',), ()),
    ('/api/printer/release', 'printer_release', ('POST',), ()),
    ('/api/printer/token/create', 'printer_token_create', ('POST',), ("_APP.require_printer_scope('admin')",)),
    ('/api/printer/token/revoke', 'printer_token_revoke', ('POST',), ("_APP.require_printer_scope('admin')",)),
    ('/api/printer/devices', 'printer_devices', ('GET',), ()),
    ('/api/printer/stack_mode', 'printer_stack_mode', ('POST',), ('_APP.login_required',)),
    ('/api/printer/capability', 'printer_capability', ('POST',), ()),
    ('/api/claiming_devices', 'claiming_devices', ('GET',), ()),
    ('/api/printer/bind_owner', 'printer_bind_owner', ('POST',), ()),
    ('/api/printer/devices/delete', 'printer_devices_delete', ('POST',), ("_APP.require_printer_scope('admin')",)),
    ('/api/printer/devices/cleanup', 'printer_devices_cleanup', ('POST',), ("_APP.require_printer_scope('admin')",)),
    ('/api/printer/orders', 'printer_orders_view', ('GET',), ("_APP.require_printer_scope('admin')",)),
    ('/api/local_orders', 'local_orders', ('POST',), ()),
    ('/api/local_order_status', 'local_order_status', ('POST',), ()),
    ('/api/local_order_metrics', 'local_order_metrics', ('POST',), ()),
    ('/api/local/order_stage', 'local_order_stage', ('POST',), ()),
    ('/api/printer/dl/code', 'dl_printer_current_code', ('GET',), ("_APP.require_printer_scope('admin')",)),
)


def register_printer_blueprint(app_obj, app_module):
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
