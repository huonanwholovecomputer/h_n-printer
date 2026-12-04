# -*- coding: utf-8 -*-
"""验证「单帧超过 engineio max_http_buffer_size 会把整条长连接拆掉」这件事本身。

背景（2026-12-03 现场）：本地工具把日志尾部整体塞进一个 Socket.IO 帧回报，
服务端裸奔到 165KB 中文日志时连接立刻断（日志里「已回报本机日志」下一行就是
「已断开云端连接」）。服务端上限 262144 是安全加固 S1-07 故意收紧的，
不许调大，所以修法是客户端分片 + 裁剪（daily_log.clip_for_json）。

本脚本用**本机**起一个与服务端同配置的引擎（max_http_buffer_size=262144、
async_handlers=False），做三组对照：
  ① 现场尺寸（165KB 中文）直接回报      → 必须断（复现现场）
  ② 同一份内容过 clip_for_json 再回报    → 必须不断（证明修法有效）
  ③ 分片回报（每片 48KB）跑完整份        → 必须不断且内容拼得回来
退出码 0 = 三组行为都符合预期。
"""
import os
import sys
import threading
import time

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__)))))
sys.path.insert(0, os.path.join(os.path.dirname(os.path.dirname(os.path.dirname(
    os.path.abspath(__file__)))), "local_print_tool"))

import logging

logging.getLogger("werkzeug").setLevel(logging.ERROR)
logging.getLogger("engineio").setLevel(logging.ERROR)
logging.getLogger("socketio").setLevel(logging.ERROR)

import socketio
from werkzeug.serving import make_server

import daily_log

FAILED = []


def check(name, cond, detail=""):
    print(("[PASS] " if cond else "[FAIL] ") + name + (("  -- " + str(detail)) if detail else ""))
    if not cond:
        FAILED.append(name)


# 现场形状：中文占多数（状态/原因文案），夹时间戳
UNIT = ("2026-12-03 18:47:29 ☁ 已回报本机日志（云端日志收集, 165380 字节）"
        "重连失败，远程主机强迫关闭了一个现有的连接。\n")
FIELD_TEXT = UNIT * (165 * 1024 // len(UNIT.encode("utf-8")))

MAX_BUFFER = 262144
received = []          # 服务端成功收到的 logs 帧：(序号, 内容长度, 是否还是同一条连接)
disconnects = []       # 服务端看到断开的次数


def build_server():
    sio = socketio.Server(async_mode="threading", async_handlers=False,
                          max_http_buffer_size=MAX_BUFFER,
                          ping_interval=15, ping_timeout=10)
    sio_events = {}

    @sio.on("connect")
    def _on_connect(sid, environ, auth=None):
        sio_events[sid] = "ok"

    @sio.on("disconnect")
    def _on_disconnect(sid, *a, **kw):
        disconnects.append(time.time())

    @sio.on("logs")
    def _on_logs(sid, data):
        received.append((sid, len(str(data.get("content") or ""))))

    return sio


def start(sio):
    import socket
    sock = socket.socket()
    sock.bind(("127.0.0.1", 0))
    port = sock.getsockname()[1]
    sock.close()
    app = socketio.WSGIApp(sio)
    srv = make_server("127.0.0.1", port, app, threaded=True)
    th = threading.Thread(target=srv.serve_forever, daemon=True)
    th.start()
    return srv, port


def new_client(port, transport):
    c = socketio.Client(reconnection=False, request_timeout=8)
    c.connect(f"http://127.0.0.1:{port}", transports=[transport], wait_timeout=10)
    return c


def wait_connected(c, seconds=8.0):
    """等命名空间握手完成（engineio 连上 ≠ socketio 命名空间可用）。"""
    end = time.time() + seconds
    while time.time() < end:
        try:
            if c.connected and "/" in getattr(c, "namespaces", {}):
                return True
        except Exception:
            pass
        time.sleep(0.05)
    return False


def emit_when_ready(c, event, data, seconds=6.0):
    end = time.time() + seconds
    last = None
    while time.time() < end:
        try:
            c.emit(event, data)
            return True
        except Exception as exc:      # 命名空间还没握手完
            last = exc
            time.sleep(0.05)
    if last is not None:
        print(f"    emit 始终失败: {type(last).__name__}: {last}")
    return False


print("=== 0. 起本机同配置引擎 ===")
sio = build_server()
srv, port = start(sio)
print(f"    引擎端口 {port}，max_http_buffer_size={MAX_BUFFER}")
check("引擎按服务端口径配置（上限 262144，不调大）", sio.eio.max_http_buffer_size == MAX_BUFFER)

try:
    # ---------- ① 现场尺寸直塞：必须断 ----------
    print("\n=== ① 现场尺寸（165KB 中文）一次性回报 → 预期断开 ===")
    disconnects.clear()
    received.clear()
    c = new_client(port, "polling")
    check("客户端已连上", wait_connected(c))
    raw_bytes = len(FIELD_TEXT.encode("utf-8"))
    json_bytes = daily_log.json_size(FIELD_TEXT)
    print(f"    内容 {raw_bytes}B → JSON {json_bytes}B（引擎上限 {MAX_BUFFER}B）")
    check("现场尺寸的 JSON 确实超过引擎上限（这就是掉线的物理前提）",
          json_bytes > MAX_BUFFER, f"{json_bytes} > {MAX_BUFFER}")
    emit_when_ready(c, "logs", {"request_id": 1, "content": FIELD_TEXT})
    end = time.time() + 6
    while time.time() < end and c.connected:
        time.sleep(0.05)
    time.sleep(0.4)
    check("超限的帧把连接打断（复现现场「回报日志 → 立刻掉线」）",
          (not c.connected) or bool(disconnects), f"connected={c.connected} disconnects={len(disconnects)}")
    check("超限的帧服务端是收不到内容的（不是收到后截断）", len(received) == 0, str(received[:2]))
    try:
        c.disconnect()
    except Exception:
        pass

    # ---------- ② 过 clip_for_json：必须不断 ----------
    print("\n=== ② 同一份内容过 clip_for_json 再回报 → 预期不断线 ===")
    disconnects.clear()
    received.clear()
    clipped, was_clipped = daily_log.clip_for_json(FIELD_TEXT, 160 * 1024)
    clipped_json = daily_log.json_size(clipped)
    check("裁剪后 JSON 落进安全区", clipped_json <= 160 * 1024 and was_clipped,
          f"{clipped_json}B / clipped={was_clipped}")
    c = new_client(port, "polling")
    check("客户端已连上", wait_connected(c))
    emit_when_ready(c, "logs", {"request_id": 2, "content": clipped})
    end = time.time() + 4
    while time.time() < end and len(received) < 1:
        time.sleep(0.05)
    check("服务端收到了这一帧", len(received) == 1, str(received[:2]))
    check("这一帧过后连接仍然活着（修法有效）",
          c.connected and not disconnects, f"connected={c.connected} disconnects={len(disconnects)}")
    try:
        c.disconnect()
    except Exception:
        pass

    # ---------- ③ 分片回报：必须不断且拼得回来 ----------
    print("\n=== ③ 按 48KB 分片回报整份 → 预期不断线且可拼回 ===")
    import tempfile
    disconnects.clear()
    received.clear()
    tmp = tempfile.mkdtemp(prefix="frame_limit_")
    big_body = FIELD_TEXT * 3          # ~500KB，模拟 15MB 日志里挑一段
    with open(os.path.join(tmp, "2026-12-03.log"), "w", encoding="utf-8", newline="") as f:
        f.write(big_body)
    c = new_client(port, "polling")
    check("客户端已连上", wait_connected(c))
    offset, pieces, frames = 0, [], 0
    while True:
        res = daily_log.read_slice(tmp, "2026-12-03.log", offset, 48 * 1024)
        check_ok = res.get("ok")
        if not check_ok:
            break
        content, _trunc = daily_log.clip_for_json(res["content"], 160 * 1024)
        frames += 1
        # 真实协议是「一问一答」：一片发出、服务端收下，才要下一片。
        # 这里同样等这一片落地再发下一片，否则 11 帧瞬间涌进轮询传输会因时序抖动误判。
        before = len(received)
        emit_when_ready(c, "logs", {"request_id": 3, "content": content, "chunk": frames})
        wait_end = time.time() + 3
        while time.time() < wait_end and len(received) <= before:
            time.sleep(0.02)
        if len(received) <= before:
            break                      # 这一片没落地（断线/超时），交给下面的判据报告
        pieces.append(content)
        if res["eof"]:
            break
        offset = res["next_offset"]
        if frames > 200:
            break
    end = time.time() + 6
    while time.time() < end and len(received) < frames:
        time.sleep(0.05)
    check("每片都被服务端收下", len(received) == frames, f"{len(received)}/{frames}")
    check("拼回来的内容与原文完全一致", "".join(pieces) == big_body,
          f"{len(''.join(pieces))} vs {len(big_body)}")
    check("分片全程没有断线", c.connected and not disconnects,
          f"connected={c.connected} disconnects={len(disconnects)}")
    try:
        c.disconnect()
    except Exception:
        pass
    import shutil
    shutil.rmtree(tmp, ignore_errors=True)

finally:
    srv.shutdown()

print()
print("结论:", "全部通过" if not FAILED else ("失败 %d 项: %s" % (len(FAILED), FAILED)))
sys.exit(0 if not FAILED else 1)
