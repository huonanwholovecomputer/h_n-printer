#!/usr/bin/env python
# -*- coding: utf-8 -*-
"""验收 · 常驻站点协议层（local_print_tool/station/protocol.py）

钉住八件事（设计方案 §7.1 / §7.2 / §7.2.1 / §7.5 / §8.1 / §8.2 / 附录 A）：

  ① 词表：事件名、消息类别、错误码、故障 kind、指令与 TTL、stage、站点状态，
     一律等于设计方案里的字面值（改一个字母 = 改线上协议）；
  ② 封装：请求 / 响应 / 推送都带 v:1、id、ts；响应 ref 指回请求 id，
     并继承 batch_id / station_id；
  ③ 序列化：JSON + UTF-8，中文不转义；非法 JSON / 非法 UTF-8 / 超长帧
     必须抛对应 ProtocolError，不能静默吞掉；
  ④ 版本前向兼容：v=2、未知顶层字段、未知事件默认收下并原样保留，
     strict 模式才拒绝（未知字段必须能往返）；
  ⑤ 幂等：batch_id / cmd_id 是规范 UUID，取件码只存哈希，缓存判
     新 / 重放 / 同键不同负载（冲突），满 5000 丢最旧；
  ⑥ 重试：HTTP 重试 3 次、间隔 1/3/6s；拉单 45s 起 ×1.5 封顶 180s；
  ⑦ 面板帧：单行 JSON + \\n、≤512 字节、主机→面板必须带 seq、
     led/btn 取值受控、未知字段保留；
  ⑧ 静态卫生：protocol.py 只 import 标准库，且不含网络/数据库/GUI 依赖。

跑法：python other/tests/verify_station_protocol.py   （退出码 0 = 全绿）
"""
import ast
import io
import os
import sys
import uuid

sys.stdout = io.TextIOWrapper(sys.stdout.buffer, encoding="utf-8", errors="replace",
                              line_buffering=True)

REPO = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
STATION_DIR = os.path.join(REPO, "local_print_tool", "station")
PROTOCOL_PY = os.path.join(STATION_DIR, "protocol.py")

# 站内目录没有 __init__.py（也不该为测试新建一个）：直接把目录塞进 sys.path。
sys.path.insert(0, STATION_DIR)

import protocol as P  # noqa: E402

RESULTS = []


def check(name, cond, detail=""):
    RESULTS.append(bool(cond))
    print("[%s] %s%s" % ("PASS" if cond else "FAIL", name,
                         ("  -- " + str(detail)) if detail else ""))


def expect_error(code, func, note=""):
    """断言 func() 抛 ProtocolError 且 code 匹配；返回异常对象供后续断言。"""
    label = note or ("抛出 %s" % code)
    try:
        func()
    except P.ProtocolError as exc:
        check(label, exc.code == code, "期望 %s，实际 %s（%s）" % (code, exc.code, exc))
        return exc
    except Exception as exc:  # noqa: BLE001 - 测试要把「抛错类型不对」也判红
        check(label, False, "抛了 %s 而不是 ProtocolError：%s" % (type(exc).__name__, exc))
        return None
    check(label, False, "没有抛异常")
    return None


def is_uuid4(value):
    try:
        parsed = uuid.UUID(value)
    except (ValueError, TypeError, AttributeError):
        return False
    return parsed.version == 4 and str(parsed) == value


# ---------------------------------------------------------------------------
# ① 词表
# ---------------------------------------------------------------------------

EVENTS = {
    "START_PRINTING": ("start_printing", P.DIR_STATION_TO_CLOUD),
    "PRINT_KEEPALIVE": ("print_keepalive", P.DIR_STATION_TO_CLOUD),
    "PRINT_SUCCESS": ("print_success", P.DIR_STATION_TO_CLOUD),
    "PRINT_FAIL": ("print_fail", P.DIR_STATION_TO_CLOUD),
    "PAGE_COUNT_RESULT": ("page_count_result", P.DIR_STATION_TO_CLOUD),
    "PASS1_DONE": ("pass1_done", P.DIR_STATION_TO_CLOUD),
    "PASS1_PROGRESS": ("pass1_progress", P.DIR_STATION_TO_CLOUD),
    "PASS2_START": ("pass2_start", P.DIR_STATION_TO_CLOUD),
    "STATION_STATE": ("station_state", P.DIR_STATION_TO_CLOUD),
    "STATION_FAULT": ("station_fault", P.DIR_STATION_TO_CLOUD),
    "PICKUP_DONE": ("pickup_done", P.DIR_STATION_TO_CLOUD),
    "PRINT_TASK": ("print_task", P.DIR_CLOUD_TO_STATION),
    "ORDER_CANCELED": ("order_canceled", P.DIR_CLOUD_TO_STATION),
    "STATION_COMMAND": ("station_command", P.DIR_CLOUD_TO_STATION),
    "STATION_COMMAND_ACK": ("station_command_ack", P.DIR_STATION_TO_CLOUD),
}

ERRORS = {
    "TOKEN_INVALID": ("TOKEN_INVALID", 403),
    "STATION_NOT_FOUND": ("STATION_NOT_FOUND", 404),
    "STATION_PAUSED": ("STATION_PAUSED", 409),
    "STATION_OFFLINE": ("STATION_OFFLINE", 409),
    "PASS1_REQUIRED": ("PASS1_REQUIRED", 409),
    "CODE_INVALID": ("CODE_INVALID", 400),
    "CODE_USED": ("CODE_USED", 409),
    "CANCEL_AFTER_PAPER": ("CANCEL_AFTER_PAPER", 409),
    "EXPIRED": ("EXPIRED", 409),
    "CLOCK_SKEW": ("CLOCK_SKEW", 409),
}

PANEL_TYPES = {
    "DISP": ("disp", P.PANEL_HOST_TO_PANEL),
    "EXPECT": ("expect", P.PANEL_HOST_TO_PANEL),
    "RESET": ("reset", P.PANEL_HOST_TO_PANEL),
    "PING": ("ping", P.PANEL_HOST_TO_PANEL),
    "SHEET": ("sheet", P.PANEL_TO_HOST),
    "BTN": ("btn", P.PANEL_TO_HOST),
    "BOOT": ("boot", P.PANEL_TO_HOST),
    "SELFTEST": ("selftest", P.PANEL_TO_HOST),
    "OVERFLOW": ("overflow", P.PANEL_TO_HOST),
    "PONG": ("pong", P.PANEL_TO_HOST),
}


def test_vocabulary():
    check("协议版本 PROTOCOL_VERSION == 1", P.PROTOCOL_VERSION == 1, P.PROTOCOL_VERSION)
    for attr in ("REQUEST", "RESPONSE", "PUSH"):
        check("Kind.%s 字面值" % attr, getattr(P.Kind, attr) == attr.lower())
    check("KINDS 恰好三种", P.KINDS == {"request", "response", "push"}, P.KINDS)

    for attr, (value, direction) in EVENTS.items():
        check("Event.%s == %r" % (attr, value), getattr(P.Event, attr) == value)
        check("Event.%s 方向" % attr, P.EVENT_DIRECTIONS.get(value) == direction)
    check("EVENT_NAMES 覆盖全部事件",
          P.EVENT_NAMES == frozenset(v for v, _ in EVENTS.values()))
    check("EVENTS_STATION_TO_CLOUD",
          P.EVENTS_STATION_TO_CLOUD == frozenset(
              v for v, d in EVENTS.values() if d == P.DIR_STATION_TO_CLOUD))
    check("EVENTS_CLOUD_TO_STATION",
          P.EVENTS_CLOUD_TO_STATION == frozenset(
              v for v, d in EVENTS.values() if d == P.DIR_CLOUD_TO_STATION))
    check("按 batch_id 幂等的事件集合",
          P.EVENT_REQUIRES_BATCH == frozenset({
              "start_printing", "print_keepalive", "print_success", "print_fail",
              "page_count_result", "pass1_done", "pass1_progress", "pass2_start",
          }), P.EVENT_REQUIRES_BATCH)
    check("station_state / pickup_done 不是批次级",
          "station_state" not in P.EVENT_REQUIRES_BATCH
          and "pickup_done" not in P.EVENT_REQUIRES_BATCH)

    for attr in ("JAM", "PAPER_OUT", "COUNT_MISMATCH", "PANEL_OFFLINE", "DISK_LOW"):
        check("Fault.%s" % attr, getattr(P.Fault, attr) == attr.lower())
    check("FAULT_KINDS 恰好五种", P.FAULT_KINDS == {
        "jam", "paper_out", "count_mismatch", "panel_offline", "disk_low"}, P.FAULT_KINDS)

    for attr, (value, ttl) in {
        "FLIP_CONFIRM": ("flip_confirm", 15.0),
        "PAUSE": ("pause", 60.0),
        "RESUME": ("resume", 60.0),
        "PICKUP_DONE": ("pickup_done", 24 * 3600.0),
        "QUERY_STATE": ("query_state", 5.0),
    }.items():
        check("Command.%s" % attr, getattr(P.Command, attr) == value)
        check("%s TTL == %ss" % (value, ttl), P.COMMAND_TTL[value] == ttl,
              P.COMMAND_TTL[value])
    check("COMMAND_TYPES 恰好五种", P.COMMAND_TYPES == {
        "flip_confirm", "pause", "resume", "pickup_done", "query_state"}, P.COMMAND_TYPES)
    check("只有 pickup_done 允许排队",
          P.COMMAND_QUEUEABLE == {"pickup_done"}, P.COMMAND_QUEUEABLE)
    check("时钟容差 ±3s", P.CLOCK_SKEW_TOLERANCE == 3.0, P.CLOCK_SKEW_TOLERANCE)

    for attr, (value, status) in ERRORS.items():
        check("ErrorCode.%s == %r" % (attr, value), getattr(P.ErrorCode, attr) == value)
        check("%s HTTP 状态 == %d" % (value, status), P.http_status_for(value) == status,
              P.http_status_for(value))
    check("ERROR_CODES 覆盖全部业务码",
          P.ERROR_CODES == frozenset(v for v, _ in ERRORS.values()), P.ERROR_CODES)
    check("未知错误码默认 500", P.http_status_for("NOPE") == 500)

    check("STAGE_ORDER 与 §8.1 一致",
          P.STAGE_ORDER == ("", "downloading", "ready", "printing_pass1",
                            "awaiting_flip", "printing_pass2", "printed"),
          P.STAGE_ORDER)
    check("stage_rank 严格递增",
          [P.stage_rank(s) for s in P.STAGE_ORDER] == list(range(7)))
    check("printing_pass1 之后算已出纸",
          P.paper_emitted(P.Stage.PRINTING_PASS1) is True
          and P.paper_emitted(P.Stage.PRINTED) is True)
    check("ready 之前没出纸",
          P.paper_emitted(P.Stage.READY) is False and P.paper_emitted("") is False)
    expect_error(P.ProtocolCode.BAD_MESSAGE, lambda: P.stage_rank("bogus"),
                 "未知 stage 判 BAD_MESSAGE")

    check("BATCH_STAGES 与 §6.4 一致",
          P.BATCH_STAGES == {"planned", "printing_pass1", "awaiting_flip",
                             "printing_pass2", "done", "aborted"}, P.BATCH_STAGES)
    check("批次终态 = done/aborted",
          P.BATCH_TERMINAL_STAGES == {"done", "aborted"}, P.BATCH_TERMINAL_STAGES)

    check("STATION_STATUSES 与 §8.2 一致",
          P.STATION_STATUSES == {"offline", "online", "paused", "fault", "draining"},
          P.STATION_STATUSES)
    check("online/draining 可领单",
          P.accepts_orders(P.StationStatus.ONLINE) is True
          and P.accepts_orders(P.StationStatus.DRAINING) is True)
    check("paused/fault/offline 不领单",
          not P.accepts_orders(P.StationStatus.PAUSED)
          and not P.accepts_orders(P.StationStatus.FAULT)
          and not P.accepts_orders(P.StationStatus.OFFLINE))

    for attr, (value, direction) in PANEL_TYPES.items():
        check("PanelType.%s == %r" % (attr, value), getattr(P.PanelType, attr) == value)
        check("面板 %s 方向" % attr, P.PANEL_DIRECTIONS.get(value) == direction)
    check("PANEL_TYPES 恰好十种", P.PANEL_TYPES == frozenset(
        v for v, _ in PANEL_TYPES.values()), P.PANEL_TYPES)
    check("主机→面板四种", P.PANEL_HOST_TYPES == {"disp", "expect", "reset", "ping"},
          P.PANEL_HOST_TYPES)
    check("面板→主机六种", P.PANEL_PANEL_TYPES == {
        "sheet", "btn", "boot", "selftest", "overflow", "pong"}, P.PANEL_PANEL_TYPES)
    check("LED 取值受控", P.PANEL_LEDS == {"green", "blue", "amber", "red", "off"},
          P.PANEL_LEDS)
    check("按键取值受控", P.PANEL_BUTTONS == {"flip", "pause", "pickup", "mute"},
          P.PANEL_BUTTONS)

    check("面板帧上限 512 字节", P.FRAME_MAX_BYTES == 512, P.FRAME_MAX_BYTES)
    check("面板重发 3 次", P.PANEL_MAX_RESENDS == 3, P.PANEL_MAX_RESENDS)
    check("面板 5s 无 pong 判离线", P.PANEL_PONG_TIMEOUT == 5.0, P.PANEL_PONG_TIMEOUT)
    check("心跳 30s / 90s 判离线",
          P.HEARTBEAT_INTERVAL == 30.0 and P.HEARTBEAT_TIMEOUT == 90.0,
          (P.HEARTBEAT_INTERVAL, P.HEARTBEAT_TIMEOUT))
    check("outbox 5000 条 / 60s 重放",
          P.OUTBOX_MAX_ENTRIES == 5000 and P.OUTBOX_REPLAY_INTERVAL == 60.0,
          (P.OUTBOX_MAX_ENTRIES, P.OUTBOX_REPLAY_INTERVAL))


# ---------------------------------------------------------------------------
# ② 消息封装
# ---------------------------------------------------------------------------

def test_envelope():
    batch = P.new_batch_id()
    station = "STATION-A-7f3c9d21"
    req = P.build_request(
        P.Event.STATION_COMMAND,
        data={"cmd_id": P.new_command_id(), "type": P.Command.FLIP_CONFIRM},
        batch_id=batch,
        station_id=station,
    )
    check("请求 kind == request", req.kind == P.Kind.REQUEST, req.kind)
    check("请求 v == 1", req.version == 1, req.version)
    check("请求 id 是 uuid4 规范串", is_uuid4(req.message_id), req.message_id)
    check("请求带 batch_id", req.batch_id == batch)
    check("请求带 station_id", req.station_id == station)
    check("请求 ts 是正数 epoch 秒",
          isinstance(req.ts, int) and req.ts > 1_700_000_000, req.ts)

    resp = P.build_response(req, ok=True, data={"executed": True})
    check("响应 kind == response", resp.kind == P.Kind.RESPONSE, resp.kind)
    check("响应事件名 = station_command_ack",
          resp.type == P.Event.STATION_COMMAND_ACK, resp.type)
    check("响应 ref 指回请求 id", resp.ref == req.message_id, resp.ref)
    check("响应继承 batch_id", resp.batch_id == batch, resp.batch_id)
    check("响应继承 station_id", resp.station_id == station, resp.station_id)
    check("成功响应 success=true", resp.data.get("success") is True)
    check("成功响应带业务字段", resp.data.get("executed") is True)
    check("成功响应不带 code", "code" not in resp.data)

    fail = P.build_response(req, ok=False, code=P.ErrorCode.STATION_PAUSED,
                            message="站点暂停")
    check("失败响应 success=false", fail.data.get("success") is False)
    check("失败响应 code", fail.data.get("code") == P.ErrorCode.STATION_PAUSED,
          fail.data)
    check("失败响应 message", fail.data.get("message") == "站点暂停", fail.data)

    push = P.build_push(P.Event.STATION_STATE, data={"paused": False},
                        station_id=station)
    check("推送 kind == push", push.kind == P.Kind.PUSH, push.kind)
    check("build_message 默认 push",
          P.build_message(P.Event.STATION_STATE).kind == P.Kind.PUSH)
    check("显式 ts 不被覆盖",
          P.build_push(P.Event.STATION_STATE, ts=1764820000).ts == 1764820000)
    check("ref 只在响应里出现",
          "ref" not in P.build_push(P.Event.STATION_STATE).to_dict())

    plain = P.build_response("external-request-id",
                             event_type=P.Event.STATION_COMMAND_ACK)
    check("可用请求 id 字符串构造响应", plain.ref == "external-request-id", plain.ref)
    check("字符串请求不继承 batch",
          plain.batch_id == "" and plain.station_id == "")

    expect_error(P.ProtocolCode.BAD_MESSAGE,
                 lambda: P.build_response(req, ok=False),
                 "失败响应缺 code 必须报错")
    expect_error(P.ProtocolCode.BAD_MESSAGE,
                 lambda: P.build_response(req, ok=False, code="NOPE"),
                 "失败响应未知 code 必须报错")
    expect_error(P.ProtocolCode.BAD_MESSAGE,
                 lambda: P.build_response(req, ok=True, data={"success": False}),
                 "响应 data 不得预置 success")
    expect_error(P.ProtocolCode.BAD_MESSAGE,
                 lambda: P.build_response(""),
                 "空请求 id 不能构造响应")
    expect_error(P.ProtocolCode.BAD_MESSAGE,
                 lambda: P.build_message(""),
                 "空事件名必须报错")


# ---------------------------------------------------------------------------
# ③ JSON / UTF-8 序列化
# ---------------------------------------------------------------------------

def test_serialization():
    batch = P.new_batch_id()
    msg = P.build_push(
        P.Event.PASS1_DONE,
        data={"task_ids": ["t1", "t2"], "sheets": 25, "detail": "第 1 趟出完"},
        batch_id=batch,
        station_id="STATION-A-7f3c9d21",
    )
    text = P.encode(msg)
    check("encode 输出 str", isinstance(text, str))
    check("中文不被转义", "第 1 趟出完" in text and "\\u" not in text)
    check("紧凑 JSON 无空格", ", " not in text and '": ' not in text)

    back = P.decode(text)
    check("decode(str) 往返 data", back.data == msg.data, back.data)
    check("decode 往返 batch_id", back.batch_id == batch)
    check("decode 往返 id", back.message_id == msg.message_id)
    check("decode 往返 ts", back.ts == msg.ts)

    raw_bytes = P.encode_bytes(msg)
    check("encode_bytes 是 UTF-8", isinstance(raw_bytes, bytes)
          and raw_bytes.decode("utf-8") == text)
    check("decode(bytes) 往返", P.decode(raw_bytes).data == msg.data)

    check("dumps/loads 往返", P.loads(P.dumps({"a": 1, "b": "中"})) == {"a": 1, "b": "中"})
    check("BOM 被剥掉",
          P.decode_message('\ufeff{"v":1,"t":"station_state"}').type == "station_state")

    expect_error(P.ProtocolCode.MALFORMED_JSON, lambda: P.decode_message("not json"),
                 "非法 JSON")
    expect_error(P.ProtocolCode.MALFORMED_JSON,
                 lambda: P.decode_message('{"v":1,"t":"station_state","data":{"x":NaN}}'),
                 "NaN 不是合法 JSON")
    expect_error(P.ProtocolCode.BAD_ENCODING,
                 lambda: P.decode_message(b'{"v":1,"t":"station_state","x":"\xff"}'),
                 "非法 UTF-8 字节")
    expect_error(P.ProtocolCode.BAD_MESSAGE, lambda: P.decode_message(["not", "object"]),
                 "JSON 数组不是消息")
    expect_error(P.ProtocolCode.BAD_MESSAGE, lambda: P.decode_message(123),
                 "非 str/bytes 输入")
    expect_error(P.ProtocolCode.BAD_MESSAGE, lambda: P.loads(b"{}"),
                 "loads 只收 str")

    small = P.build_push(P.Event.STATION_STATE, data={"paused": False})
    expect_error(P.ProtocolCode.FRAME_TOO_LARGE,
                 lambda: P.decode_message(P.encode(small), max_bytes=10),
                 "超过 max_bytes 判 FRAME_TOO_LARGE")

    check("serialize/deserialize 自动识别 Message",
          isinstance(P.deserialize(P.serialize(msg)), P.Message))
    check("serialize == encode", P.serialize(msg) == P.encode(msg))


# ---------------------------------------------------------------------------
# ④ 版本与前向兼容
# ---------------------------------------------------------------------------

def test_version_compat():
    check("check_version(1)", P.check_version(1) == 1)
    check("check_version(2) 非 strict 接受", P.check_version(2) == 2)
    expect_error(P.ProtocolCode.UNSUPPORTED_VERSION,
                 lambda: P.check_version(2, strict=True), "strict 拒绝更高版本")
    expect_error(P.ProtocolCode.UNSUPPORTED_VERSION, lambda: P.check_version(0),
                 "版本 0 拒绝")
    expect_error(P.ProtocolCode.BAD_MESSAGE, lambda: P.check_version("1"),
                 "版本必须是整数")
    expect_error(P.ProtocolCode.BAD_MESSAGE, lambda: P.check_version(True),
                 "bool 不是版本号")

    expect_error(P.ProtocolCode.BAD_MESSAGE,
                 lambda: P.decode_message('{"t":"station_state"}'),
                 "云端消息缺 v 必须报错")

    newer = P.decode_message('{"v":2,"kind":"push","t":"station_state","data":{}}')
    check("v=2 非 strict 收下", newer.version == 2)
    check("v=2 标记前向兼容", newer.forward_compatible is True)
    expect_error(P.ProtocolCode.UNSUPPORTED_VERSION,
                 lambda: P.decode_message('{"v":2,"t":"station_state"}', strict=True),
                 "v=2 strict 拒绝")

    unknown = P.decode_message('{"v":1,"kind":"push","t":"future_event","data":{}}')
    check("未知事件非 strict 收下", unknown.type == "future_event")
    check("未知事件无方向", unknown.direction is None)
    check("未知事件标记前向兼容", unknown.forward_compatible is True)
    expect_error(P.ProtocolCode.UNKNOWN_EVENT,
                 lambda: P.decode_message('{"v":1,"t":"future_event"}', strict=True),
                 "未知事件 strict 拒绝")

    raw = ('{"v":1,"kind":"push","t":"station_state","station_id":"STATION-A-7f3c9d21",'
           '"data":{"paused":true},"future_meta":{"x":1},"future_flag":true}')
    compat = P.decode_message(raw)
    check("未知顶层字段收进 extra",
          compat.extra == {"future_meta": {"x": 1}, "future_flag": True}, compat.extra)
    check("未知字段标记前向兼容", compat.forward_compatible is True)
    check("未知字段重编码仍在",
          "future_meta" in P.encode(compat) and "future_flag" in P.encode(compat))
    check("已知字段不被 extra 影响", compat.data == {"paused": True})

    good = P.build_push(P.Event.PASS1_DONE, data={"sheets": 1},
                        batch_id=P.new_batch_id(),
                        station_id="STATION-A-7f3c9d21")
    check("validate_message 正常消息通过", P.validate_message(good) is good)
    check("validate_message 要求 station_id 时通过",
          P.validate_message(good, require_station_id=True) is good)

    no_batch = P.build_push(P.Event.PASS1_DONE, data={"sheets": 1},
                            station_id="STATION-A-7f3c9d21")
    expect_error(P.ProtocolCode.BAD_MESSAGE,
                 lambda: P.validate_message(no_batch),
                 "打印事件缺 batch_id 必须报错")

    bad_batch = P.build_push(P.Event.PASS1_DONE, data={}, batch_id="not-a-uuid",
                             station_id="STATION-A-7f3c9d21")
    expect_error(P.ProtocolCode.BAD_MESSAGE,
                 lambda: P.validate_message(bad_batch),
                 "batch_id 格式不合法必须报错")

    no_station = P.build_push(P.Event.STATION_STATE, data={}, batch_id=P.new_batch_id())
    expect_error(P.ProtocolCode.BAD_MESSAGE,
                 lambda: P.validate_message(no_station, require_station_id=True),
                 "要求 station_id 时缺失必须报错")

    bad_station = P.build_push(P.Event.STATION_STATE, data={},
                               batch_id=P.new_batch_id(), station_id="bad id")
    expect_error(P.ProtocolCode.BAD_MESSAGE,
                 lambda: P.validate_message(bad_station),
                 "station_id 格式不合法必须报错")

    check("station_state 允许无 batch",
          P.validate_message(P.build_push(P.Event.STATION_STATE, data={})) is not None)
    expect_error(P.ProtocolCode.FRAME_TOO_LARGE,
                 lambda: P.validate_message(good, max_bytes=10),
                 "validate_message 体积上限")

    check("is_known_event / event_direction",
          P.is_known_event("pass1_done") and not P.is_known_event("nope")
          and P.event_direction("print_task") == P.DIR_CLOUD_TO_STATION)
    expect_error(P.ProtocolCode.UNKNOWN_EVENT,
                 lambda: P.event_direction("nope"), "未知事件取方向")
    expect_error(P.ProtocolCode.UNKNOWN_EVENT,
                 lambda: P.event_direction(None), "None 取方向")


# ---------------------------------------------------------------------------
# ⑤ 错误响应体
# ---------------------------------------------------------------------------

def test_error_bodies():
    check("ok_body 基本形态", P.ok_body(order_id="O1") == {"success": True, "order_id": "O1"},
          P.ok_body(order_id="O1"))
    body = P.error_body(P.ErrorCode.TOKEN_INVALID, "token 无效")
    check("error_body 形态",
          body == {"success": False, "code": "TOKEN_INVALID", "message": "token 无效"},
          body)
    check("error_body 默认空 message",
          P.error_body(P.ErrorCode.CODE_INVALID)["message"] == "")
    expect_error(P.ProtocolCode.BAD_MESSAGE, lambda: P.error_body("NOPE"),
                 "error_body 未知 code")
    expect_error(P.ProtocolCode.BAD_MESSAGE,
                 lambda: P.error_body(P.ErrorCode.CODE_USED, success=True),
                 "error_body 不得覆盖 success")

    err = P.ProtocolError(P.ErrorCode.CODE_USED, "取件码已用")
    check("ProtocolError 是 ValueError 子类", isinstance(err, ValueError))
    check("ProtocolError.as_body 业务码",
          err.as_body() == {"success": False, "code": "CODE_USED", "message": "取件码已用"},
          err.as_body())
    local = P.ProtocolError(P.ProtocolCode.BAD_MESSAGE, "坏消息")
    check("ProtocolError.as_body 本地码",
          local.as_body()["code"] == "BAD_MESSAGE" and local.as_body()["success"] is False)
    check("ProtocolError 字符串含 code", "CODE_USED" in str(err), str(err))


# ---------------------------------------------------------------------------
# ⑥ 幂等键 / 取件码 / 幂等缓存
# ---------------------------------------------------------------------------

def test_idempotency():
    batch = P.new_batch_id()
    check("batch_id 是 uuid4 规范串", is_uuid4(batch), batch)
    check("50 个 batch_id 不重复", len({P.new_batch_id() for _ in range(50)}) == 50)
    check("batch_id 校验通过", P.is_valid_batch_id(batch) is True)
    check("大写 UUID 不算规范串", P.is_valid_batch_id(batch.upper()) is False)
    for bad in ("", "abc", None, 123, True):
        check("非法 batch_id %r 被拒" % (bad,), P.is_valid_batch_id(bad) is False)
    expect_error(P.ProtocolCode.BAD_MESSAGE,
                 lambda: P.validate_batch_id("nope"), "validate_batch_id 报错")
    check("validate_batch_id 返回原值", P.validate_batch_id(batch) == batch)

    cmd_id = P.new_command_id()
    check("cmd_id 是 uuid4 规范串", is_uuid4(cmd_id), cmd_id)
    check("cmd_id 校验通过", P.is_valid_command_id(cmd_id) is True)
    expect_error(P.ProtocolCode.BAD_MESSAGE,
                 lambda: P.validate_command_id(""), "cmd_id 空串报错")

    check("client_request_id 允许普通串",
          P.is_valid_client_request_id("order-2026-12-04-001") is True)
    check("client_request_id 是 uuid4",
          P.is_valid_client_request_id(P.new_client_request_id()) is True)
    for bad in ("", None, "x" * 200, "a\nb", 42):
        check("非法 client_request_id %r 被拒" % (bad,),
              P.is_valid_client_request_id(bad) is False)
    expect_error(P.ProtocolCode.BAD_MESSAGE,
                 lambda: P.validate_client_request_id(""), "client_request_id 空串报错")

    code = P.new_pickup_code()
    check("取件码 6 位数字", P.is_valid_pickup_code(code), code)
    check("取件码保留前导零", P.is_valid_pickup_code("000123") is True)
    check("code_last4 取后四位", P.code_last4(code) == code[-4:], code)
    for bad in ("12345", "1234567", "12345a", "１２３４５６", None):
        check("非法取件码 %r 被拒" % (bad,), P.is_valid_pickup_code(bad) is False)
    expect_error(P.ProtocolCode.BAD_MESSAGE,
                 lambda: P.validate_pickup_code("12345"), "取件码长度报错")

    digest = P.hash_pickup_code(code, "station-salt")
    check("取件码哈希不是明文", digest != code and len(digest) == 64, digest)
    check("取件码哈希稳定", P.hash_pickup_code(code, "station-salt") == digest)
    check("取件码校验成功", P.verify_pickup_code(code, digest, "station-salt") is True)
    check("换盐校验失败", P.verify_pickup_code(code, digest, "other-salt") is False)
    check("错码校验失败", P.verify_pickup_code("000000" if code != "000000" else "111111",
                                               digest, "station-salt") is False)
    check("非法码校验失败", P.verify_pickup_code("abc", digest, "station-salt") is False)
    check("坏哈希校验失败", P.verify_pickup_code(code, "", "station-salt") is False)
    expect_error(P.ProtocolCode.BAD_MESSAGE,
                 lambda: P.hash_pickup_code("12345", "salt"), "哈希非法取件码报错")
    expect_error(P.ProtocolCode.BAD_MESSAGE,
                 lambda: P.hash_pickup_code(code, ""), "哈希空盐报错")

    key = P.task_batch_key("task-1", batch)
    check("(task_id, batch_id) 稳定键", key == "task-1:%s" % batch, key)
    check("不同 task_id 键不同", P.task_batch_key("task-2", batch) != key)
    expect_error(P.ProtocolCode.BAD_MESSAGE,
                 lambda: P.task_batch_key("", batch), "空 task_id 报错")
    expect_error(P.ProtocolCode.BAD_MESSAGE,
                 lambda: P.task_batch_key("task-1", "nope"), "坏 batch_id 报错")

    fp1 = P.payload_fingerprint({"a": 1, "b": 2})
    fp2 = P.payload_fingerprint({"b": 2, "a": 1})
    check("fingerprint 与键序无关", fp1 == fp2, (fp1, fp2))
    check("不同负载 fingerprint 不同",
          P.payload_fingerprint({"a": 1, "b": 3}) != fp1)
    expect_error(P.ProtocolCode.BAD_MESSAGE,
                 lambda: P.payload_fingerprint(["not", "mapping"]), "fingerprint 非 Mapping")

    cache = P.IdempotencyCache(max_entries=2)
    check("首次 claim = new", cache.claim("k-a") == P.CLAIM_NEW)
    check("重复 claim = replay", cache.claim("k-a") == P.CLAIM_REPLAY)
    check("老条目无指纹时不判冲突",
          cache.claim("k-a", P.payload_fingerprint({"x": 1})) == P.CLAIM_REPLAY)
    check("带指纹首次 claim = new",
          cache.claim("k-b", P.payload_fingerprint({"x": 1})) == P.CLAIM_NEW)
    check("同键同指纹 = replay",
          cache.claim("k-b", P.payload_fingerprint({"x": 1})) == P.CLAIM_REPLAY)
    check("同键不同指纹 = conflict",
          cache.claim("k-b", P.payload_fingerprint({"x": 2})) == P.CLAIM_CONFLICT)
    check("冲突不改变容量", len(cache) == 2, len(cache))
    check("超过上限丢最旧", cache.claim("k-c") == P.CLAIM_NEW and "k-a" not in cache)
    check("新键仍在", "k-b" in cache and "k-c" in cache)
    cache.store_result("k-c", {"duplicate": False})
    check("store/get_result", cache.get_result("k-c") == {"duplicate": False})
    check("get_result 默认值", cache.get_result("k-b", "none") == "none")
    try:
        cache.store_result("missing", 1)
        check("未 claim 就 store_result 必须报错", False)
    except KeyError:
        check("未 claim 就 store_result 必须报错", True)
    cache.reset()
    check("reset 清空", len(cache) == 0 and "k-c" not in cache)
    expect_error(P.ProtocolCode.BAD_MESSAGE, lambda: cache.claim(""),
                 "空幂等键 claim 报错")
    for bad_limit in (0, -1, True):
        try:
            P.IdempotencyCache(bad_limit)
            check("非法容量 %r 必须报错" % (bad_limit,), False)
        except ValueError:
            check("非法容量 %r 必须报错" % (bad_limit,), True)


# ---------------------------------------------------------------------------
# ⑦ 重试策略
# ---------------------------------------------------------------------------

def test_retry():
    check("HTTP 重试次数 3", P.HTTP_RETRY.max_retries == 3, P.HTTP_RETRY.max_retries)
    check("HTTP 退避 1/3/6s", P.HTTP_RETRY.delays() == (1.0, 3.0, 6.0),
          P.HTTP_RETRY.delays())
    check("HTTP delay(1/2/3)",
          (P.HTTP_RETRY.delay(1), P.HTTP_RETRY.delay(2), P.HTTP_RETRY.delay(3))
          == (1.0, 3.0, 6.0))
    check("第 1–3 次失败可重试",
          all(P.HTTP_RETRY.should_retry(i) for i in (1, 2, 3)))
    check("第 4 次失败不再重试", P.HTTP_RETRY.should_retry(4) is False)
    check("retry_index=0 不重试", P.HTTP_RETRY.should_retry(0) is False)
    try:
        P.HTTP_RETRY.delay(0)
        check("delay(0) 必须 ValueError", False)
    except ValueError:
        check("delay(0) 必须 ValueError", True)

    check("拉单退避 45→67.5→101.25→151.875→180",
          [P.PULL_BACKOFF.delay(i) for i in range(1, 6)]
          == [45.0, 67.5, 101.25, 151.875, 180.0],
          [P.PULL_BACKOFF.delay(i) for i in range(1, 6)])
    check("拉单退避封顶 180",
          P.PULL_BACKOFF.delay(10) == 180.0 and P.PULL_BACKOFF.delay(50) == 180.0)
    check("拉单退避不设次数上限", P.PULL_BACKOFF.should_retry(100) is True)

    state = P.RetryState()
    check("初始未耗尽", state.exhausted is False)
    check("失败 1 次等 1s", state.record_failure() == 1.0, state.attempts)
    check("失败 2 次等 3s", state.record_failure() == 3.0, state.attempts)
    check("失败 3 次等 6s", state.record_failure() == 6.0, state.attempts)
    check("失败 4 次放弃", state.record_failure() is None, state.attempts)
    check("放弃后 exhausted", state.exhausted is True)
    state.reset()
    check("reset 后可再重试", state.attempts == 0 and state.exhausted is False)

    for kwargs in ({"max_retries": -1}, {"base_delay": 0}, {"factor": 0.5},
                   {"max_delay": 0.5}):
        try:
            P.RetryPolicy(**kwargs)
            check("非法策略 %r 必须 ValueError" % (kwargs,), False)
        except ValueError:
            check("非法策略 %r 必须 ValueError" % (kwargs,), True)
    check("max_retries=0 只试一次", P.RetryPolicy(max_retries=0).delays() == ())


# ---------------------------------------------------------------------------
# ⑧ 面板帧与指令
# ---------------------------------------------------------------------------

def test_panel():
    disp = P.build_panel_message(
        P.PanelType.DISP,
        seq=42,
        l1="单号 HN20261204-0012",
        l2="第1趟 12/25",
        l3="请勿取纸",
        led="blue",
        buzz=0,
    )
    frame = P.encode_frame(disp)
    check("面板帧以 \\n 结尾", frame.endswith("\n"))
    check("面板帧只有一行", frame.count("\n") == 1, frame.count("\n"))
    check("面板帧 ≤512 字节", len(frame.encode("utf-8")) <= 512,
          len(frame.encode("utf-8")))
    check("面板帧中文不转义", "请勿取纸" in frame)

    decoded = P.decode_frame(frame)
    check("面板帧往返 l1", decoded.fields["l1"] == "单号 HN20261204-0012")
    check("面板帧往返 l2", decoded.fields["l2"] == "第1趟 12/25")
    check("面板帧往返 seq", decoded.seq == 42)
    check("面板帧往返 v", decoded.version == 1)
    check("面板帧往返 led", decoded.fields["led"] == "blue")

    check("panel→host 帧可无 v/seq（设计示例）",
          P.decode_frame('{"t":"sheet","n":12,"ts":1764820000}').seq is None)

    sheet = P.build_panel_message(P.PanelType.SHEET, n=12, ts=1764820000)
    check("sheet 属于面板→主机",
          P.PANEL_DIRECTIONS[sheet.type] == P.PANEL_TO_HOST)
    check("sheet 往返计数", P.decode_frame(P.encode_frame(sheet)).fields["n"] == 12)

    btn = P.build_panel_message(P.PanelType.BTN, id="flip", ts=1764820030)
    check("btn flip 合法", P.decode_frame(P.encode_frame(btn)).fields["id"] == "flip")

    expect_error(P.ProtocolCode.BAD_MESSAGE,
                 lambda: P.build_panel_message(P.PanelType.PING),
                 "主机→面板缺 seq 必须报错")
    expect_error(P.ProtocolCode.BAD_MESSAGE,
                 lambda: P.build_panel_message(P.PanelType.DISP, seq=1, led="purple"),
                 "非法 led")
    expect_error(P.ProtocolCode.BAD_MESSAGE,
                 lambda: P.build_panel_message(P.PanelType.BTN, id="start"),
                 "非法按键")
    expect_error(P.ProtocolCode.BAD_MESSAGE,
                 lambda: P.build_panel_message(P.PanelType.SHEET, n=-1),
                 "负数计数")
    expect_error(P.ProtocolCode.UNKNOWN_EVENT,
                 lambda: P.build_panel_message("future_panel", seq=1),
                 "未知面板类型")

    oversized = P.PanelMessage(type=P.PanelType.DISP, seq=1, fields={"l1": "A" * 600})
    expect_error(P.ProtocolCode.FRAME_TOO_LARGE,
                 lambda: P.encode_frame(oversized), "超长面板帧")
    expect_error(P.ProtocolCode.FRAME_TOO_LARGE,
                 lambda: P.decode_frame('{"v":1,"t":"disp","l1":"' + "A" * 600 + '"}'),
                 "解码超长面板帧")
    expect_error(P.ProtocolCode.BAD_MESSAGE,
                 lambda: P.decode_frame('{"v":1,"t":"ping"}\n{"v":1,"t":"ping"}\n'),
                 "多行帧必须报错")
    expect_error(P.ProtocolCode.BAD_MESSAGE, lambda: P.decode_frame(""),
                 "空面板帧")
    expect_error(P.ProtocolCode.BAD_MESSAGE, lambda: P.decode_frame("[1,2]"),
                 "面板帧必须是对象")
    expect_error(P.ProtocolCode.BAD_ENCODING,
                 lambda: P.decode_frame(b'{"t":"disp","l1":"\xff"}'), "面板帧非法 UTF-8")

    unknown_panel = P.decode_frame('{"v":1,"t":"future_panel","x":1}')
    check("未知面板类型非 strict 收下", unknown_panel.type == "future_panel")
    check("未知面板字段保留", unknown_panel.fields == {"x": 1}, unknown_panel.fields)
    expect_error(P.ProtocolCode.UNKNOWN_EVENT,
                 lambda: P.decode_frame('{"v":1,"t":"future_panel"}', strict=True),
                 "未知面板类型 strict 拒绝")

    check("面板 serialize/deserialize 自动识别",
          isinstance(P.deserialize(frame), P.PanelMessage)
          and P.serialize(disp) == frame)
    expect_error(P.ProtocolCode.BAD_MESSAGE,
                 lambda: P.validate_panel_message(disp, direction=P.PANEL_TO_HOST),
                 "方向不符必须报错")

    # ---- 指令 TTL / 时钟容差 ----
    issued = 1764820000
    check("flip_confirm 15s 后过期",
          P.command_expires_at(P.Command.FLIP_CONFIRM, issued) == issued + 15)
    check("query_state TTL 5s", P.command_ttl(P.Command.QUERY_STATE) == 5.0)
    check("pickup_done 可排队", P.is_queueable(P.Command.PICKUP_DONE) is True)
    check("flip_confirm 不可排队", P.is_queueable(P.Command.FLIP_CONFIRM) is False)
    expect_error(P.ProtocolCode.UNKNOWN_COMMAND,
                 lambda: P.is_queueable("nope"), "未知指令查排队")

    def make_cmd(cmd_type=P.Command.FLIP_CONFIRM, expires_at=None):
        return {
            "cmd_id": P.new_command_id(),
            "type": cmd_type,
            "expires_at": issued + 15 if expires_at is None else expires_at,
        }

    remaining = P.validate_command(make_cmd(), now=issued + 1)
    check("有效指令剩余 14s", remaining == 14.0, remaining)
    check("容差内过期仍执行",
          P.validate_command(make_cmd(expires_at=issued + 10), now=issued + 12) == -2.0)
    expect_error(P.ErrorCode.EXPIRED,
                 lambda: P.validate_command(make_cmd(expires_at=issued + 10),
                                            now=issued + 13.5),
                 "超过 ±3s 容差判 EXPIRED")
    expect_error(P.ErrorCode.CLOCK_SKEW,
                 lambda: P.validate_command(make_cmd(expires_at=issued + 20),
                                            now=issued + 1),
                 "剩余超过 TTL+容差判 CLOCK_SKEW")
    expect_error(P.ProtocolCode.UNKNOWN_COMMAND,
                 lambda: P.validate_command({"cmd_id": P.new_command_id(),
                                             "type": "nope", "expires_at": issued}),
                 "未知指令类型")
    expect_error(P.ProtocolCode.BAD_MESSAGE,
                 lambda: P.validate_command({"type": P.Command.FLIP_CONFIRM,
                                             "expires_at": issued}),
                 "指令缺 cmd_id")
    expect_error(P.ProtocolCode.BAD_MESSAGE,
                 lambda: P.validate_command({"cmd_id": P.new_command_id(),
                                             "type": P.Command.FLIP_CONFIRM}),
                 "指令缺 expires_at")
    expect_error(P.ProtocolCode.BAD_MESSAGE,
                 lambda: P.validate_command("not-a-dict"), "指令必须是对象")


# ---------------------------------------------------------------------------
# ⑨ 静态卫生：只 import 标准库、无网络/数据库/GUI
# ---------------------------------------------------------------------------

def test_import_hygiene():
    with open(PROTOCOL_PY, "r", encoding="utf-8") as handle:
        source = handle.read()
    tree = ast.parse(source, filename=PROTOCOL_PY)

    roots = set()
    for node in ast.walk(tree):
        if isinstance(node, ast.Import):
            for alias in node.names:
                roots.add(alias.name.split(".")[0])
        elif isinstance(node, ast.ImportFrom) and node.module and node.level == 0:
            roots.add(node.module.split(".")[0])

    allowed = {"__future__", "collections", "dataclasses", "hashlib", "hmac",
               "json", "re", "secrets", "time", "typing", "uuid"}
    check("protocol.py 只 import 标准库白名单", roots <= allowed,
          "多出: %s" % sorted(roots - allowed))
    forbidden = {"PySide6", "PyQt5", "PyQt6", "socket", "socketio", "requests",
                 "urllib", "http", "sqlite3", "flask", "pymysql", "psycopg2",
                 "asyncio", "subprocess"}
    hit = roots & forbidden
    check("protocol.py 无网络/数据库/GUI import", not hit, "命中: %s" % sorted(hit))
    check("protocol.py 不含 PySide6 字样", "PySide6" not in source)


# ---------------------------------------------------------------------------
# main
# ---------------------------------------------------------------------------

SECTIONS = [
    ("① 词表", test_vocabulary),
    ("② 消息封装", test_envelope),
    ("③ JSON/UTF-8 序列化", test_serialization),
    ("④ 版本与前向兼容", test_version_compat),
    ("⑤ 错误响应体", test_error_bodies),
    ("⑥ 幂等键/取件码/缓存", test_idempotency),
    ("⑦ 重试策略", test_retry),
    ("⑧ 面板帧与指令", test_panel),
    ("⑨ import 卫生", test_import_hygiene),
]


def main():
    print("=" * 72)
    print("验收 · 常驻站点协议层 protocol.py")
    print("=" * 72)
    for title, func in SECTIONS:
        print("\n--- %s ---" % title)
        try:
            func()
        except Exception as exc:  # noqa: BLE001 - 未预期异常也必须记红，不许崩掉汇总
            RESULTS.append(False)
            print("[FAIL] 段 %s 未预期异常：%s: %s" % (title, type(exc).__name__, exc))

    passed = sum(1 for item in RESULTS if item)
    total = len(RESULTS)
    ok = total > 0 and passed == total
    print("\n" + "=" * 72)
    print("协议层验收：%d/%d 条通过%s" % (passed, total, " ✅" if ok else " ❌"))
    return 0 if ok else 1


if __name__ == "__main__":
    sys.exit(main())
