# -*- coding: utf-8 -*-
"""认证与账户蓝图：登录/设备登录/绑定/退出/me/主题/资料/头像（B4 自 app.py 迁出，纯搬运）。

2026-12-22 单文件巨石拆分：自 app.py 纯搬运。对外 URL / 响应 / 事务边界不变。
依赖解析：本模块内的函数/类互相直接用名字；对 app.py 仍保留的全局（配置、锁、其他模块函数）
一律通过 ``_APP.<name>`` 在调用时动态读取，保证测试 monkeypatch 与运行时重赋值语义等价。
"""
from __future__ import annotations

import os
import hashlib
import string
import secrets
import re
from datetime import datetime, timedelta

from flask import g, request, jsonify, send_file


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
    raise RuntimeError("blueprints.auth_bp 必须由 app.py 导入（依赖 app 模块动态解析）")

def wx_login():
    """微信小程序登录：用 code 换取 openid 并返回 token"""
    ip = request.remote_addr or "unknown"
    if not _APP._rate_limit(f"wxlogin:ip:{ip}", 10, 60):
        resp = jsonify({"success": False, "message": "登录过于频繁，请稍后再试"})
        resp.headers["Retry-After"] = "60"
        return resp, 429

    data = _APP._json_dict()
    if data is None:
        return jsonify({"success": False, "message": "请提供 JSON 数据"}), 400

    code = data.get("code", "")
    if not isinstance(code, str) or not code:
        return jsonify({"success": False, "message": "缺少 code 参数"}), 400
    if len(code) > 256:
        return jsonify({"success": False, "message": "code 参数不合法"}), 400

    if not _APP.WECHAT_APPID or not _APP.WECHAT_APPSECRET:
        return jsonify({"success": False, "message": "服务器未配置微信 AppID/AppSecret"}), 500

    if not _APP._WX_LOGIN_SEM.acquire(blocking=False):
        resp = jsonify({"success": False, "message": "服务器繁忙，请稍后重试"})
        resp.headers["Retry-After"] = "3"
        return resp, 503
    try:
        # 调用微信 jscode2session 接口
        wx_resp = _APP._wx_http.get(
            "https://api.weixin.qq.com/sns/jscode2session",
            params={
                "appid": _APP.WECHAT_APPID,
                "secret": _APP.WECHAT_APPSECRET,
                "js_code": code,
                "grant_type": "authorization_code",
            },
            timeout=3,
        )
        wx_data = wx_resp.json()
        if not isinstance(wx_data, dict):
            raise ValueError("微信接口返回格式异常")
    except Exception as e:
        # 不把异常原文回给客户端：URL 里带 AppSecret（日志只记异常类名）
        print(f"[LOGIN] 微信登录接口调用失败: {type(e).__name__}")
        return jsonify({"success": False, "message": "登录服务暂时不可用，请稍后重试"}), 502
    finally:
        _APP._WX_LOGIN_SEM.release()

    if "errcode" in wx_data and wx_data["errcode"] != 0:
        return jsonify(
            {
                "success": False,
                "message": f"微信登录失败: {wx_data.get('errmsg', '未知错误')}",
                "errcode": wx_data["errcode"],
            }
        ), 400

    openid = wx_data["openid"]
    # session_key 不返回给前端 ---- 服务端解密用户数据时使用
    token = _APP._issue_login_token(openid)

    # 首次登录：创建用户记录并分配默认昵称
    conn = _APP.get_user_db()
    existing = conn.execute("SELECT openid FROM users WHERE openid = ?", (openid,)).fetchone()
    if not existing:
        # 生成唯一默认昵称: user_ + 8位随机字母数字
        for _ in range(10):
            suffix = ''.join(secrets.choice(string.ascii_lowercase + string.digits) for _ in range(8))
            nickname = f"user_{suffix}"
            dup = conn.execute("SELECT openid FROM users WHERE nickname = ?", (nickname,)).fetchone()
            if not dup:
                break
        conn.execute(
            "INSERT INTO users (openid, nickname, avatar_path, updated_at) VALUES (?, ?, '', ?)",
            (openid, nickname, datetime.now().strftime("%Y-%m-%d %H:%M:%S")),
        )
        conn.commit()
    conn.close()

    print(f"用户登录成功: openid={openid[:8]}...")

    return jsonify(
        {
            "success": True,
            "message": "登录成功",
            "token": token,
            "openid": openid,
        }
    )


def device_login():
    """Android/Web 设备登录：用 device_id 换取设备 token，无需微信。

    惰性注册（方案 A）：首次登录只签发 guest 级设备 token，**不**在 users 表建号，
    避免"打开即建号"产生一堆从未使用的空账号。
    真正使用（兑换授权密钥 /api/license/redeem）时才会在 users 表惰性创建账号。
    """
    data = _APP._json_dict()
    if data is None:
        return jsonify({"success": False, "message": "请提供 JSON 数据"}), 400

    raw_device_id = data.get("device_id")
    if not isinstance(raw_device_id, str):
        return jsonify({"success": False, "message": "device_id 无效（至少 10 位）"}), 400
    device_id = raw_device_id.strip()

    # S0-03：**先校验参数、再进限速 key**（R2/R3/DS-04 + R8 的内存增长面）。
    # 原实现把未截断的 device_id 原串直接当字典 key、且字典永不删 ⇒ 20 个 1 MB 级
    # device_id ≈ 20 MB/小时；"先限速后校验"还让垃圾请求消耗真实配额。
    if not (10 <= len(device_id) <= 64) or not re.match(r"^[A-Za-z0-9._:\-]+$", device_id):
        return jsonify({"success": False,
                        "message": "device_id 无效（10-64 位字母/数字/._:-）"}), 400

    # 限速：IP 桶 120/小时（ProxyFix 后是真实 IP）、设备桶沿用管理员可调阈值（默认 20/小时）。
    # **两个桶都要计数**（先算 ok_ip / ok_dev 再判定）：原写法 `A or B` 短路，IP 桶一满
    # 设备桶就永远不被计数，而且全站被 nginx 的 127.0.0.1 共用一个桶（20 次即锁死所有人）。
    ip = request.remote_addr or "unknown"
    _dev_login_limit = _APP._SECURITY["device_login_rate_limit"]
    dev_key = hashlib.sha256(device_id.encode("utf-8")).hexdigest()[:32]
    ok_ip = _APP._rate_limit(f"device_login:ip:{ip}", 120, 3600)
    ok_dev = _APP._rate_limit(f"device_login:dev:{dev_key}", _dev_login_limit, 3600)
    if not (ok_ip and ok_dev):
        resp = jsonify({"success": False, "message": "注册过于频繁，请稍后再试"})
        resp.headers["Retry-After"] = "600"
        return resp, 429

    # ===== S1-06：设备密钥校验（不再只凭自报 device_id 换 token）=====
    _secret_ok, _secret_msg, _issued_secret = _APP._check_device_secret(
        device_id, data.get("device_secret"))
    if not _secret_ok:
        print(f"  [AUTH] 设备登录被拒（device_secret 校验失败）: {device_id[:12]}...")
        return jsonify({"success": False, "message": _secret_msg}), 403

    # 用 device_id 生成稳定的设备 openid
    dev_openid = "dev_" + hashlib.sha256(device_id.encode()).hexdigest()[:24]

    conn = _APP.get_user_db()
    existing = conn.execute(
        "SELECT openid, bound_openid FROM users WHERE openid = ?", (dev_openid,)
    ).fetchone()

    registered = bool(existing)      # users 表是否已有该设备账号
    if existing:
        # 设备已绑定微信账号 → 直接签发微信账号的 token（同一账号身份、同一权限）
        bound_openid = existing["bound_openid"] or ""
        token_openid = bound_openid or dev_openid
    else:
        # 惰性注册：不建号，签发 guest 级设备 token。compute_role 对不存在的 openid 返回 guest，
        # 直到真正兑换授权密钥（/api/license/redeem）时才惰性建号。
        bound_openid = ""
        token_openid = dev_openid

    token = _APP._issue_login_token(token_openid)
    conn.close()

    print(f"设备登录: device_id={device_id[:12]}..., openid={token_openid[:8]}..., bound={bool(bound_openid)}, registered={registered}")

    _resp = {
        "success": True,
        "token": token,
        "openid": token_openid,
        "bound": bool(bound_openid),
        "registered": registered,
    }
    if _issued_secret:
        # 只在"首次注册 / 宽限期轮换"时下发一次；客户端应存到本地并在后续登录时回传
        _resp["device_secret"] = _issued_secret
    return jsonify(_resp)


def bind_key_create():
    """任意登录用户生成个人认证密钥：在 APP 端填写后，设备账号绑定到当前微信账号。
    密钥 1-10 分钟有效、一次性；已绑定设备数与未使用密钥数均有上限。
    """
    if g.openid.startswith("dev_"):
        return jsonify({"success": False, "message": "请使用微信小程序生成绑定密钥"}), 400

    # 限速（P1-6）：每用户每小时最多生成 5 个
    if not _APP._rate_limit(f"bind_create:{g.openid}", 5, 3600):
        return jsonify({"success": False, "message": "生成过于频繁，请稍后再试"}), 429

    now = datetime.now()
    now_str = now.strftime("%Y-%m-%d %H:%M:%S")
    data = request.get_json() or {}
    validity = int(data.get("validity_minutes", 5))
    validity = max(1, min(10, validity))
    expires = now + timedelta(minutes=validity)

    conn = _APP.get_user_db()
    # 已绑定设备数上限（status='used' 的绑定密钥即绑定关系记录）
    used_count = conn.execute(
        "SELECT COUNT(*) FROM bind_keys WHERE created_by = ? AND status = 'used'",
        (g.openid,),
    ).fetchone()[0]
    if used_count >= _APP._BIND_DEVICE_LIMIT:
        conn.close()
        return jsonify({"success": False, "message": f"绑定设备已达上限（{_APP._BIND_DEVICE_LIMIT} 台），请先解绑"}), 403
    # 未使用密钥数上限
    unused_count = conn.execute(
        "SELECT COUNT(*) FROM bind_keys WHERE created_by = ? AND status = 'unused' AND expires_at > ?",
        (g.openid, now_str),
    ).fetchone()[0]
    if unused_count >= _APP._BIND_UNUSED_LIMIT:
        conn.close()
        return jsonify({"success": False, "message": "未使用密钥过多，请等待过期后再生成"}), 429

    # 生成唯一密钥（全量查重 + UNIQUE 约束双保险）
    bind_key = ""
    for _ in range(20):
        candidate = ''.join(secrets.choice(_APP._BIND_KEY_ALPHABET) for _ in range(8))
        dup = conn.execute("SELECT id FROM bind_keys WHERE key = ?", (candidate,)).fetchone()
        if not dup:
            bind_key = candidate
            break
    if not bind_key:
        conn.close()
        return jsonify({"success": False, "message": "生成失败，请重试"}), 500

    conn.execute(
        """INSERT INTO bind_keys (key, created_by, created_at, expires_at, status)
           VALUES (?, ?, ?, ?, 'unused')""",
        (bind_key, g.openid, now_str, expires.strftime("%Y-%m-%d %H:%M:%S")),
    )
    conn.commit()
    conn.close()

    print(f"用户 {g.openid[:8]}... 生成个人认证密钥: {bind_key}, 有效期 {validity} 分钟")
    return jsonify({
        "success": True,
        "key": bind_key,
        "expires_at": expires.strftime("%Y-%m-%d %H:%M:%S"),
        "validity_minutes": validity,
    })


def bind_key_redeem():
    """APP 设备账号兑换个人认证密钥：绑定到密钥创建者的微信账号。
    - 仅 dev_ 设备账号可兑换（微信账号自身不可兑换）
    - 兑换成功后设备账号的历史订单/文件迁移到微信账号，来源标记为 APP
    - 返回微信账号的新 token，APP 切换到微信账号身份
    """
    if not g.openid.startswith("dev_"):
        return jsonify({"success": False, "message": "请使用 APP 设备账号完成绑定"}), 400

    if not _APP._rate_limit(f"bind_redeem:{g.openid}", _APP._SECURITY["redeem_rate_limit"], 60):
        return jsonify({"success": False, "message": "兑换过于频繁，请稍后再试"}), 429

    data = request.get_json() or {}
    raw_key = (data.get("key", "") or "").strip().upper()
    if len(raw_key) != 8:
        return jsonify({"success": False, "message": "密钥格式不正确"}), 400

    now_str = datetime.now().strftime("%Y-%m-%d %H:%M:%S")
    dev_openid = g.openid
    conn = _APP.get_user_db()

    # 设备账号不可重复绑定（users.bound_openid 或 bind_keys 历史记录任一命中即已绑定；
    # 兼容早期 bug 只把绑定写入 bind_keys 的脏数据，避免重复绑定产生多条 used 记录）
    dev_row = conn.execute(
        "SELECT bound_openid FROM users WHERE openid = ?", (dev_openid,)
    ).fetchone()
    if dev_row and dev_row["bound_openid"]:
        conn.close()
        return jsonify({"success": False, "message": "该设备已绑定微信账号，请先解绑"}), 400
    if conn.execute(
        "SELECT id FROM bind_keys WHERE used_by = ? AND status = 'used'", (dev_openid,)
    ).fetchone():
        conn.close()
        return jsonify({"success": False, "message": "该设备已绑定微信账号，请先解绑"}), 400

    # 原子认领：仅未使用且未过期才生效
    conn.execute(
        """UPDATE bind_keys SET status = 'used', used_by = ?, used_at = ?
           WHERE key = ? AND status = 'unused' AND expires_at > ?""",
        (dev_openid, now_str, raw_key, now_str),
    )
    conn.commit()
    if conn.total_changes == 0:
        row = conn.execute(
            "SELECT used_by, expires_at FROM bind_keys WHERE key = ?", (raw_key,)
        ).fetchone()
        conn.close()
        if not row:
            return jsonify({"success": False, "message": "密钥不存在"}), 404
        if row["used_by"] is not None:
            return jsonify({"success": False, "message": "密钥已被使用"}), 400
        return jsonify({"success": False, "message": "密钥已过期"}), 400

    key_row = conn.execute(
        "SELECT created_by FROM bind_keys WHERE key = ?", (raw_key,)
    ).fetchone()
    wx_openid = key_row["created_by"] if key_row else ""

    # 写入绑定关系。注意 /api/device_login 是惰性注册：设备从未兑换授权密钥/更新资料时，
    # users 表没有该 dev 账号的行，直接 UPDATE 会静默影响 0 行——绑定关系只落在 bind_keys，
    # 导致解绑/重命名时查 users.bound_openid 为空、报"该设备未绑定微信账号"。
    # 因此先补齐 users 行，再写 bound_openid。
    if not conn.execute(
        "SELECT openid FROM users WHERE openid = ?", (dev_openid,)
    ).fetchone():
        dev_nickname = "device_" + ''.join(
            secrets.choice(string.ascii_lowercase + string.digits) for _ in range(8)
        )
        conn.execute(
            "INSERT INTO users (openid, nickname, avatar_path, updated_at) VALUES (?, ?, '', ?)",
            (dev_openid, dev_nickname, now_str),
        )
    conn.execute(
        "UPDATE users SET bound_openid = ?, updated_at = ? WHERE openid = ?",
        (wx_openid, now_str, dev_openid),
    )
    conn.commit()
    conn.close()

    # 历史订单/文件迁移：dev 账号此前的订单并入微信账号（统计"同一用户"口径连续）。
    # 先回填旧版 APP 订单来源为 app，再迁移归属。
    orders_conn = _APP.get_db()
    try:
        orders_conn.execute(
            "UPDATE orders SET source = 'app' WHERE openid = ? AND source = 'wechat'",
            (dev_openid,),
        )
        orders_conn.execute(
            "UPDATE orders SET openid = ? WHERE openid = ?", (wx_openid, dev_openid)
        )
        orders_conn.execute(
            "UPDATE files SET openid = ? WHERE openid = ?", (wx_openid, dev_openid)
        )
        orders_conn.commit()
    except Exception:
        orders_conn.rollback()
        raise
    finally:
        orders_conn.close()

    # 返回微信账号 token，APP 切换身份
    token = _APP._issue_login_token(wx_openid)
    profile_conn = _APP.get_user_db()
    prow = profile_conn.execute(
        "SELECT nickname FROM users WHERE openid = ?", (wx_openid,)
    ).fetchone()
    profile_conn.close()
    nickname = (prow["nickname"] if prow else "") or ""

    print(f"设备 {dev_openid[:10]}... 已绑定微信账号 {wx_openid[:8]}...（密钥 {raw_key}）")
    return jsonify({
        "success": True,
        "message": "绑定成功，APP 已切换到微信账号身份",
        "token": token,
        "openid": wx_openid,
        "dev_openid": dev_openid,
        "nickname": nickname,
        "role": _APP.compute_role(wx_openid),
    })


def bind_devices():
    """查询当前微信账号已绑定的设备列表（含设备昵称、绑定时间、密钥）"""
    conn = _APP.get_user_db()
    rows = conn.execute(
        """SELECT b.used_by AS dev_openid, b.used_at, b.key, u.nickname
           FROM bind_keys b
           LEFT JOIN users u ON b.used_by = u.openid
           WHERE b.created_by = ? AND b.status = 'used'
           ORDER BY b.used_at DESC""",
        (g.openid,),
    ).fetchall()
    conn.close()
    devices = [{
        "dev_openid": r["dev_openid"] or "",
        "nickname": r["nickname"] or "",
        "key": r["key"],
        "used_at": r["used_at"] or "",
    } for r in rows]
    return jsonify({"success": True, "devices": devices, "device_count": len(devices)})


def bind_rename():
    """小程序重命名已绑定设备：仅绑定关系中的微信账号可操作。
    名称写入该 dev_ 账号的 users.nickname，作为设备在“已绑定设备”列表中的展示名。
    body: { "dev_openid": "dev_...", "nickname": "办公室平板" }
    """
    data = request.get_json() or {}
    dev_openid = (data.get("dev_openid", "") or "").strip()
    nickname = (data.get("nickname", "") or "").strip()
    if not dev_openid.startswith("dev_"):
        return jsonify({"success": False, "message": "设备账号无效"}), 400
    if not nickname:
        return jsonify({"success": False, "message": "名称不能为空"}), 400
    if len(nickname) > 20:
        return jsonify({"success": False, "message": "名称最长 20 个字符"}), 400

    now_str = datetime.now().strftime("%Y-%m-%d %H:%M:%S")
    conn = _APP.get_user_db()
    row = conn.execute(
        "SELECT bound_openid FROM users WHERE openid = ?", (dev_openid,)
    ).fetchone()
    if not row or not row["bound_openid"]:
        # 兜底：兼容早期绑定只写入 bind_keys 的脏数据（users 行缺失或 bound_openid 为空），
        # 与解绑逻辑一致，以 bind_keys 中 status='used' 的记录作为绑定关系判据。
        bk = conn.execute(
            "SELECT created_by FROM bind_keys WHERE used_by = ? AND status = 'used' "
            "ORDER BY used_at DESC LIMIT 1",
            (dev_openid,),
        ).fetchone()
        if not bk:
            conn.close()
            return jsonify({"success": False, "message": "该设备未绑定微信账号"}), 404
        bound_wx = bk["created_by"]
    else:
        bound_wx = row["bound_openid"]
    if g.openid != bound_wx:
        conn.close()
        return jsonify({"success": False, "message": "仅账号本人可重命名"}), 403

    # 写入昵称；设备从未建号时先补齐 users 行（bound_openid 一并写入，保持两处绑定关系一致）
    if not row:
        conn.execute(
            "INSERT INTO users (openid, nickname, avatar_path, bound_openid, updated_at) "
            "VALUES (?, ?, '', ?, ?)",
            (dev_openid, nickname, bound_wx, now_str),
        )
    else:
        conn.execute(
            "UPDATE users SET nickname = ?, updated_at = ? WHERE openid = ?",
            (nickname, now_str, dev_openid),
        )
    conn.commit()
    conn.close()

    print(f"微信账号 {g.openid[:8]}... 重命名设备 {dev_openid[:10]}... → {nickname}")
    return jsonify({"success": True, "nickname": nickname})


def bind_revoke():
    """解除设备绑定：仅绑定关系中的微信账号可操作（小程序本人或已绑定的 APP）。
    解绑后设备账号回退为独立 dev_ 账号；APP 侧可拿到新的 dev_ token 切换身份。
    """
    data = request.get_json() or {}
    dev_openid = (data.get("dev_openid", "") or "").strip()
    if not dev_openid.startswith("dev_"):
        return jsonify({"success": False, "message": "设备账号无效"}), 400

    conn = _APP.get_user_db()
    row = conn.execute(
        "SELECT bound_openid FROM users WHERE openid = ?", (dev_openid,)
    ).fetchone()
    if not row or not row["bound_openid"]:
        # 兜底：兼容早期绑定只写入 bind_keys 的脏数据（设备从未建号，或建号晚于绑定导致
        # users.bound_openid 为空），以 bind_keys 中 status='used' 的记录作为绑定关系判据，
        # 保证已绑定设备始终可解绑。
        bk = conn.execute(
            "SELECT created_by FROM bind_keys WHERE used_by = ? AND status = 'used' "
            "ORDER BY used_at DESC LIMIT 1",
            (dev_openid,),
        ).fetchone()
        if not bk:
            conn.close()
            return jsonify({"success": False, "message": "该设备未绑定微信账号"}), 404
        wx_openid = bk["created_by"]
    else:
        wx_openid = row["bound_openid"]
    if g.openid != wx_openid:
        conn.close()
        return jsonify({"success": False, "message": "仅账号本人可解除绑定"}), 403

    conn.execute(
        "UPDATE users SET bound_openid = '' WHERE openid = ?", (dev_openid,)
    )
    conn.execute(
        """UPDATE bind_keys SET status = 'revoked'
           WHERE created_by = ? AND used_by = ? AND status = 'used'""",
        (wx_openid, dev_openid),
    )
    conn.commit()
    conn.close()

    dev_token = _APP._issue_login_token(dev_openid)
    print(f"微信账号 {wx_openid[:8]}... 已解绑设备 {dev_openid[:10]}...")
    return jsonify({
        "success": True,
        "message": "已解除绑定",
        "token": dev_token,
        "openid": dev_openid,
    })


def logout_all_devices():
    """退出全部设备（S1-06）：递增 token_version ⇒ 该账号所有已签发的 token 立即失效。

    这是"会话可吊销"的唯一入口：不需要记住 jti 清单，也不需要服务端会话表 ——
    token 里带 ver，与 users.token_version 不一致即视为已吊销。
    """
    ver = _APP._bump_token_version(g.openid)
    print(f"[AUTH] 用户 {g.openid[:8]}... 退出全部设备（token_version → {ver}）")
    return jsonify({"success": True, "token_version": ver, "message": "已退出全部设备"})


def get_me():
    """返回当前用户的 openid、角色、临时授权信息（含许可密钥详情）"""
    role = _APP.compute_role(g.openid)
    temp_until = None
    has_temp_access = False
    license_info = None
    now_str = datetime.now().strftime("%Y-%m-%d %H:%M:%S")
    conn = _APP.get_user_db()
    row = conn.execute(
        "SELECT temp_until, role, theme_mode FROM users WHERE openid = ?", (g.openid,)
    ).fetchone()
    if row and row["temp_until"]:
        temp_until = row["temp_until"]
        has_temp_access = row["temp_until"] > now_str
    # 查询关联的许可密钥：temp 用户或通过许可密钥升级的 admin
    need_license = has_temp_access or (
        row and row["role"] == "admin" and not _APP.is_admin(g.openid)
    )
    if need_license:
        lk_row = conn.execute(
            """SELECT lk.key, lk.created_by, lk.expires_at, lk.type,
                      lk.created_at, lk.used_at, lk.validity_minutes,
                      u.nickname AS creator_nickname
               FROM license_keys lk
               LEFT JOIN users u ON lk.created_by = u.openid
               WHERE lk.used_by = ?
               ORDER BY lk.id DESC LIMIT 1""",
            (g.openid,),
        ).fetchone()
        if lk_row:
            # 当前角色是管理员（永久授权）或密钥本身是 admin 类型 → 视为永久；
            # 只有临时许可才按到期时间判断是否过期。
            is_permanent = (role == "admin") or (lk_row["type"] == "admin")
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
    conn.close()
    is_super = _APP.SUPER_ADMIN_OPENID and g.openid == _APP.SUPER_ADMIN_OPENID
    theme_mode = (row["theme_mode"] if row and row["theme_mode"] else "auto") if row else "auto"
    return jsonify({
        "success": True,
        "openid": g.openid,
        "is_admin": role == "admin",
        "is_super_admin": bool(is_super),
        "role": role,
        "temp_until": temp_until,
        "has_temp_access": has_temp_access,
        "license_info": license_info,
        "theme_mode": theme_mode,
    })


def update_theme():
    """保存用户主题偏好：'auto' | 'light' | 'dark'

    S0-04：改 `require_printer_access`（guest 不再能写）。原实现 guest 设备 token 也能进来，
    而下面的分支会 INSERT 一条 users 行 ⇒ 可被用来无限建号（写库放大面）；再加每用户限速。"""
    if not _APP._rate_limit(f"theme:{g.openid}", 30, 60):
        return jsonify({"success": False, "message": "操作过于频繁，请稍后再试"}), 429
    data = _APP._json_dict()
    if data is None:
        return jsonify({"success": False, "message": "请提供 JSON 数据"}), 400
    theme_mode = data.get("theme_mode", "auto")
    if theme_mode not in ("auto", "light", "dark"):
        return jsonify({"success": False, "message": "无效的主题模式"}), 400

    now = datetime.now().strftime("%Y-%m-%d %H:%M:%S")
    conn = _APP.get_user_db()
    existing = conn.execute("SELECT openid FROM users WHERE openid = ?", (g.openid,)).fetchone()
    if existing:
        conn.execute(
            "UPDATE users SET theme_mode = ?, updated_at = ? WHERE openid = ?",
            (theme_mode, now, g.openid),
        )
    else:
        conn.execute(
            "INSERT INTO users (openid, theme_mode, updated_at) VALUES (?, ?, ?)",
            (g.openid, theme_mode, now),
        )
    conn.commit()
    conn.close()
    return jsonify({"success": True, "theme_mode": theme_mode})


def get_profile():
    """获取当前用户的头像和昵称"""
    # S1-08：每用户限速（APP 启动/切页会拉，60/分 足够）
    if not _APP._rate_limit_ok(f"profile_get:{g.openid}", 60, 60):
        return jsonify({"success": False, "message": "请求过于频繁，请稍后再试"}), 429
    conn = _APP.get_user_db()
    row = conn.execute(
        "SELECT nickname, avatar_path FROM users WHERE openid = ?",
        (g.openid,),
    ).fetchone()
    conn.close()

    if row:
        nickname = row["nickname"] or ""
        avatar_url = _APP.get_avatar_url(g.openid, row["avatar_path"])
        return jsonify({
            "success": True,
            "nickname": nickname,
            "avatar_url": avatar_url,
        })
    else:
        return jsonify({
            "success": True,
            "nickname": "",
            "avatar_url": "",
        })


def update_profile():
    """更新用户昵称和头像（支持 JSON 或 multipart）"""
    # S0-04：**碰 request.files 之前**先看 Content-Length（低于全局 50 MB 也直接 413）。
    # 头像本身上限 2 MB；原实现要先解析完 multipart（可能落临时文件）才检查大小。
    if (request.content_length or 0) > 3 * 1024 * 1024:
        return jsonify({"success": False, "message": "请求体过大"}), 413
    # S1-08：每用户限速（改昵称/头像 30/分 足够；也挡住"反复写库"的放大面）
    if not _APP._rate_limit_ok(f"profile_post:{g.openid}", 30, 60):
        return jsonify({"success": False, "message": "操作过于频繁，请稍后再试"}), 429
    nickname = ""
    avatar_file = None

    if request.is_json:
        data = _APP._json_dict()
        nickname = (data or {}).get("nickname", "")
    else:
        nickname = request.form.get("nickname", "")
        avatar_file = request.files.get("avatar")

    avatar_path = None
    if avatar_file and avatar_file.filename:
        # P0-2：大小校验（≤ 2MB），超限拒绝，避免头像填盘
        avatar_file.seek(0, 2)
        avatar_size = avatar_file.tell()
        avatar_file.seek(0)
        if avatar_size > _APP._AVATAR_MAX_SIZE:
            return jsonify({"success": False, "message": "头像文件不能超过 2MB"}), 400

        # P0-2：魔数校验（jpeg/png/webp/gif），非图片文件直接拒绝
        if not _APP._is_valid_avatar(avatar_file.stream):
            return jsonify({"success": False, "message": "头像文件格式不支持（仅支持 jpg/png/webp/gif）"}), 400

        ext = os.path.splitext(avatar_file.filename)[1] or ".jpg"
        saved_name = f"{g.openid}{ext}"
        file_path = os.path.join(_APP.AVATAR_DIR, saved_name)
        avatar_file.save(file_path)
        avatar_path = _APP.compress_avatar(file_path)
        if not avatar_path:
            # P0-2：PIL 打不开（损坏/解压炸弹等）→ 删除已保存文件并拒绝，不再原样保留
            try:
                if os.path.exists(file_path):
                    os.remove(file_path)
            except OSError:
                pass
            return jsonify({"success": False, "message": "头像文件无法处理，请更换图片"}), 400

    now = datetime.now().strftime("%Y-%m-%d %H:%M:%S")

    conn = _APP.get_user_db()
    existing = conn.execute("SELECT openid FROM users WHERE openid = ?", (g.openid,)).fetchone()

    if existing:
        if avatar_path:
            conn.execute(
                "UPDATE users SET nickname = ?, avatar_path = ?, updated_at = ? WHERE openid = ?",
                (nickname, avatar_path, now, g.openid),
            )
        else:
            conn.execute(
                "UPDATE users SET nickname = ?, updated_at = ? WHERE openid = ?",
                (nickname, now, g.openid),
            )
    else:
        conn.execute(
            "INSERT INTO users (openid, nickname, avatar_path, updated_at) VALUES (?, ?, ?, ?)",
            (g.openid, nickname, avatar_path or "", now),
        )
    conn.commit()

    # 查询最终状态，正确返回 avatar_url
    final = conn.execute(
        "SELECT nickname, avatar_path FROM users WHERE openid = ?", (g.openid,)
    ).fetchone()
    conn.close()

    final_avatar = final["avatar_path"] if final else ""
    avatar_url = _APP.get_avatar_url(g.openid, final_avatar)

    return jsonify({
        "success": True,
        "nickname": nickname or (final["nickname"] if final else ""),
        "avatar_url": avatar_url,
    })


def get_avatar():
    """获取用户头像（无需登录，通过 openid 查询）"""
    openid = request.args.get("openid", "")
    if not openid:
        return jsonify({"success": False, "message": "缺少 openid"}), 400

    conn = _APP.get_user_db()
    row = conn.execute(
        "SELECT avatar_path FROM users WHERE openid = ?",
        (openid,),
    ).fetchone()
    conn.close()

    if row and row["avatar_path"] and os.path.exists(row["avatar_path"]):
        resp = send_file(row["avatar_path"], mimetype="image/jpeg")
        resp.headers["Cache-Control"] = "no-cache, no-store, must-revalidate"
        return resp

    # 返回默认头像
    default = os.path.join(os.path.dirname(os.path.dirname(__file__)), "static", "default-avatar.png")
    if os.path.exists(default):
        return send_file(default, mimetype="image/png")
    return jsonify({"success": False, "message": "无头像"}), 404


def _is_valid_avatar(stream):
    """校验头像文件魔数（P0-2）：仅允许 jpeg/png/webp/gif 头，读前 8 字节。
    读取后把流位置复位到 0，供后续 save 使用。"""
    head = stream.read(8)
    stream.seek(0)
    if not head:
        return False
    if head.startswith(b"\xff\xd8\xff"):            # JPEG
        return True
    if head.startswith(b"\x89PNG\r\n\x1a\n"):       # PNG
        return True
    if head[:4] == b"RIFF" and head[4:8] == b"WEBP":  # WebP (RIFF....WEBP)
        return True
    if head.startswith(b"GIF8"):                    # GIF87a / GIF89a
        return True
    return False


def compress_avatar(file_path, max_size=200):
    """压缩头像：缩放到 max_size×max_size 以内，转 JPEG 质量 80。
    返回压缩后的文件路径（可能不同于原路径，因为扩展名变为 .jpg）；
    无法处理（损坏/解压炸弹/非图片）时返回 None，由调用方删除已保存文件并拒绝（P0-2）。"""
    if not _APP.HAS_PIL:
        return file_path  # 没有 Pillow 就原样存储

    try:
        img = Image.open(file_path)
        img.load()  # 提前完整解码，尽早暴露损坏文件/解压炸弹
        # 统一为 RGB（去掉透明通道）
        if img.mode in ('RGBA', 'P'):
            img = img.convert('RGB')
        # 等比缩放到 max_size 以内
        img.thumbnail((max_size, max_size), Image.LANCZOS)
        # 输出为 JPEG
        jpg_path = os.path.splitext(file_path)[0] + '.jpg'
        img.save(jpg_path, 'JPEG', quality=80, optimize=True)
        # 如果原文件与压缩文件不同，删除原文件
        if jpg_path != file_path and os.path.exists(file_path):
            os.remove(file_path)
        return jpg_path
    except Exception as e:
        print(f"[WARN] 头像压缩失败: {e}")
        return None


_EXPORT_NAMES = (
    "_is_valid_avatar",
    "bind_devices",
    "bind_key_create",
    "bind_key_redeem",
    "bind_rename",
    "bind_revoke",
    "compress_avatar",
    "device_login",
    "get_avatar",
    "get_me",
    "get_profile",
    "logout_all_devices",
    "update_profile",
    "update_theme",
    "wx_login",
)


_ROUTES = (
    ('/api/login', 'wx_login', ('POST',), ()),
    ('/api/device_login', 'device_login', ('POST',), ()),
    ('/api/bind/create', 'bind_key_create', ('POST',), ('_APP.login_required',)),
    ('/api/bind/redeem', 'bind_key_redeem', ('POST',), ('_APP.login_required',)),
    ('/api/bind/devices', 'bind_devices', ('GET',), ('_APP.login_required',)),
    ('/api/bind/rename', 'bind_rename', ('POST',), ('_APP.login_required',)),
    ('/api/bind/revoke', 'bind_revoke', ('POST',), ('_APP.login_required',)),
    ('/api/logout_all', 'logout_all_devices', ('POST',), ('_APP.login_required',)),
    ('/api/me', 'get_me', ('GET',), ('_APP.login_required',)),
    ('/api/me/theme', 'update_theme', ('PUT',), ('_APP.require_printer_access',)),
    ('/api/profile', 'get_profile', ('GET',), ('_APP.login_required',)),
    ('/api/profile', 'update_profile', ('POST',), ('_APP.login_required',)),
    ('/api/avatar', 'get_avatar', ('GET',), ()),
)


def register_auth_blueprint(app_obj, app_module):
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
