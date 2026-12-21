"""W2 C# 云端客户端受控联调用的本地假后端（仅 127.0.0.1，测试用，绝不连生产）。

用法：python fake_socketio_server.py [--port 0]
启动后 stdout 打印 ``PORT=<port>``；实现最小 Engine.IO/Socket.IO v4 协议：
  · /socket.io/ WebSocket：X-Printer-Token 只接受 TEST-LEGACY-ADMIN-TOKEN 或 TEST-FRESH-DEVICE-TOKEN；
    旧 TEST-DEAD-DEVICE-TOKEN 第一次连接在 namespace connect 阶段 emit auth_fail 并拒绝 → C# 客户端走 403 自愈，
    调 /api/printer/token/create（TEST-LEGACY-ADMIN-TOKEN 认证）换 TEST-FRESH-DEVICE-TOKEN 后重连成功；
  · 连接成功即推送一条 print_task；ping→pong；print_success/print_fail 回 ack；
  · HTTP：/api/pull_queued_orders 空列表、/api/pricing 定价、/api/test/state 测试状态。
"""
from __future__ import annotations

import argparse
import socket
import sys

from flask import Flask, jsonify, request
from flask_socketio import SocketIO, emit


def pick_port() -> int:
    with socket.socket(socket.AF_INET, socket.SOCK_STREAM) as s:
        s.bind(("127.0.0.1", 0))
        return int(s.getsockname()[1])


parser = argparse.ArgumentParser()
parser.add_argument("--port", type=int, default=0)
args = parser.parse_args()
PORT = args.port or pick_port()

app = Flask(__name__)
app.config["SECRET_KEY"] = "test-only-not-a-secret"
sio = SocketIO(app, async_mode="threading", cors_allowed_origins="*", logger=False, engineio_logger=False)
STATE = {"connections": 0, "auth_fail": 0, "fresh_token_issued": 0, "print_success": [], "print_fail": []}


def _header(name: str) -> str:
    try:
        return request.headers.get(name, "") or ""
    except Exception:
        return ""


@sio.on("connect")
def on_connect(auth=None):
    token = _header("X-Printer-Token")
    client_id = (_header("X-Client-Id") or request.args.get("client_id", "") or "").strip()
    if token not in ("TEST-LEGACY-ADMIN-TOKEN", "TEST-FRESH-DEVICE-TOKEN") or not client_id:
        STATE["auth_fail"] += 1
        emit("auth_fail", {"message": "token 无效"})
        return False
    STATE["connections"] += 1
    emit("printer_state", {"is_active": True})
    emit("print_task", {
        "task_id": 501,
        "order_id": 9,
        "order_number": "TEST-INT-0501",
        "file_name": "TEST-整合.pdf",
        "file_id": "file-test-501",
        "source": "wechat",
        "source_md5": "4d4b513e1895fcc0d5a5488c8d692d7c",
        "options": {"copies": 2, "duplex": "off", "page_range": "1-2"},
        "download_url": f"http://127.0.0.1:{PORT}/files/501",
    })
    return True


@sio.on("ping")
def on_ping(_data=None):
    emit("pong")


@sio.on("print_success")
def on_print_success(data):
    STATE["print_success"].append(data or {})
    emit("print_success_ack", {"task_id": (data or {}).get("task_id")})


@sio.on("print_fail")
def on_print_fail(data):
    STATE["print_fail"].append(data or {})
    emit("print_fail_ack", {"task_id": (data or {}).get("task_id")})


@app.get("/api/pull_queued_orders")
def pull_queued_orders():
    return jsonify({"success": True, "orders": []})


@app.get("/api/pricing")
def pricing():
    return jsonify({"success": True, "pricing": {
        "simplex_price": 0.3, "duplex_price": 0.4, "cover_page_price": 0.1,
        "delivery_percentages": {"A": 5.0}, "urgency_prices": {"高": 0.15},
    }})


@app.post("/api/printer/token/create")
def token_create():
    if _header("X-Printer-Token") != "TEST-LEGACY-ADMIN-TOKEN":
        return jsonify({"success": False, "message": "需要全局 admin token"}), 403
    STATE["fresh_token_issued"] += 1
    body = request.get_json(silent=True) or {}
    return jsonify({"success": True, "client_id": body.get("client_id", ""), "token": "TEST-FRESH-DEVICE-TOKEN", "scopes": ["print", "admin"]})


@app.get("/api/test/state")
def test_state():
    return jsonify(STATE)


@app.get("/files/501")
def file_501():
    return app.response_class(b"TEST-LOCAL-SERVER-FILE-501", mimetype="application/octet-stream")


if __name__ == "__main__":
    print(f"PORT={PORT}", flush=True)
    sio.run(app, host="127.0.0.1", port=PORT, debug=False, use_reloader=False, allow_unsafe_werkzeug=True)
