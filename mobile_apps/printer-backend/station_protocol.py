"""常驻站点（station）云端 API 的线上词表 —— ``protocol.py`` 的服务端只读镜像。

为什么服务端要另立一份而不是 ``import protocol``：生产后端只部署
``mobile_apps/printer-backend/`` 一个目录（``docs/部署与发版.md``：远端仓库是脏的，
只 scp 变化文件 + restart），``local_print_tool/station/protocol.py`` 不在服务器上。
所以服务端保留**最小**的稳定词表 + 信封校验；**词表不许漂移**：

    other/tests/verify_station_api.py --checks drift

会把本文件的 ``Event`` / ``ErrorCode`` / ``ERROR_HTTP_STATUS`` / ``STAGE_ORDER`` /
``PAPER_EMITTED_STAGES`` / ``EVENT_REQUIRES_BATCH`` / ``BATCH_STAGES`` 等与
``local_print_tool/station/protocol.py`` 全量比对，任何一边改了而另一边没跟上，测试就红。
本文件不实现 ``Message``/outbox/重试 —— 那些是站点侧（T3）的事；服务端只负责
「按信封校验 + 按事件落库」，解析失败一律映射成 ``CODE_INVALID``（HTTP 400），
不引入协议词表之外的新 code。
"""

from __future__ import annotations

import hashlib
import json
import re
import uuid

# ---------------------------------------------------------------------------
# 协议版本与词表（与 protocol.py 逐项一致；漂移由 verify_station_api.py 断言）
# ---------------------------------------------------------------------------

PROTOCOL_VERSION = 1

# 服务端接受的单条事件最大字节数（信封 + data）。站点侧 outbox 单条就是一条消息，
# 256 KiB 足够任何状态回报；超出直接 400，避免把畸形大包塞进 SQLite。
MAX_EVENT_BYTES = 256 * 1024

# 与 protocol.py:462 一致
_STATION_ID_RE = re.compile(r"^[A-Za-z0-9][A-Za-z0-9_.:-]{0,63}$")
# 与 protocol.py 的消息字段集合一致（未知字段进 extra，但服务端不落 extra）
_MESSAGE_KEYS = frozenset({"v", "kind", "t", "id", "ref", "ts", "seq",
                           "batch_id", "station_id", "data"})


class Kind:
    """消息类别（§7.1）。"""

    REQUEST = "request"
    RESPONSE = "response"
    PUSH = "push"


KINDS = frozenset({Kind.REQUEST, Kind.RESPONSE, Kind.PUSH})


class Event:
    """云端 ↔ 站点事件名（§7.1 既有 + §7.2 新增）。"""

    # 既有 SocketIO 状态回报
    START_PRINTING = "start_printing"
    PRINT_KEEPALIVE = "print_keepalive"
    PRINT_SUCCESS = "print_success"
    PRINT_FAIL = "print_fail"
    PAGE_COUNT_RESULT = "page_count_result"

    # §7.2 站点 → 云
    PASS1_DONE = "pass1_done"
    PASS1_PROGRESS = "pass1_progress"
    PASS2_START = "pass2_start"
    STATION_STATE = "station_state"
    STATION_FAULT = "station_fault"
    PICKUP_DONE = "pickup_done"

    # 云 → 站点
    PRINT_TASK = "print_task"
    ORDER_CANCELED = "order_canceled"
    STATION_COMMAND = "station_command"
    STATION_COMMAND_ACK = "station_command_ack"


DIR_STATION_TO_CLOUD = "station_to_cloud"
DIR_CLOUD_TO_STATION = "cloud_to_station"

EVENT_DIRECTIONS = {
    Event.START_PRINTING: DIR_STATION_TO_CLOUD,
    Event.PRINT_KEEPALIVE: DIR_STATION_TO_CLOUD,
    Event.PRINT_SUCCESS: DIR_STATION_TO_CLOUD,
    Event.PRINT_FAIL: DIR_STATION_TO_CLOUD,
    Event.PAGE_COUNT_RESULT: DIR_STATION_TO_CLOUD,
    Event.PASS1_DONE: DIR_STATION_TO_CLOUD,
    Event.PASS1_PROGRESS: DIR_STATION_TO_CLOUD,
    Event.PASS2_START: DIR_STATION_TO_CLOUD,
    Event.STATION_STATE: DIR_STATION_TO_CLOUD,
    Event.STATION_FAULT: DIR_STATION_TO_CLOUD,
    Event.PICKUP_DONE: DIR_STATION_TO_CLOUD,
    Event.PRINT_TASK: DIR_CLOUD_TO_STATION,
    Event.ORDER_CANCELED: DIR_CLOUD_TO_STATION,
    Event.STATION_COMMAND: DIR_CLOUD_TO_STATION,
    Event.STATION_COMMAND_ACK: DIR_STATION_TO_CLOUD,
}

EVENT_NAMES = frozenset(EVENT_DIRECTIONS)
EVENTS_STATION_TO_CLOUD = frozenset(
    name for name, direction in EVENT_DIRECTIONS.items() if direction == DIR_STATION_TO_CLOUD
)
EVENTS_CLOUD_TO_STATION = frozenset(
    name for name, direction in EVENT_DIRECTIONS.items() if direction == DIR_CLOUD_TO_STATION
)

# §7.1：打印管线事件按 batch_id 幂等；站点状态类事件不是批次级。
EVENT_REQUIRES_BATCH = frozenset({
    Event.START_PRINTING,
    Event.PRINT_KEEPALIVE,
    Event.PRINT_SUCCESS,
    Event.PRINT_FAIL,
    Event.PAGE_COUNT_RESULT,
    Event.PASS1_DONE,
    Event.PASS1_PROGRESS,
    Event.PASS2_START,
})


class ErrorCode:
    """稳定错误码（§7.2 / §7.2.1 / §10.3），响应体 {success:false, code, message}。"""

    TOKEN_INVALID = "TOKEN_INVALID"
    STATION_NOT_FOUND = "STATION_NOT_FOUND"
    STATION_PAUSED = "STATION_PAUSED"
    STATION_OFFLINE = "STATION_OFFLINE"
    PASS1_REQUIRED = "PASS1_REQUIRED"
    CODE_INVALID = "CODE_INVALID"
    CODE_USED = "CODE_USED"
    CANCEL_AFTER_PAPER = "CANCEL_AFTER_PAPER"
    EXPIRED = "EXPIRED"
    CLOCK_SKEW = "CLOCK_SKEW"


ERROR_CODES = frozenset({
    ErrorCode.TOKEN_INVALID,
    ErrorCode.STATION_NOT_FOUND,
    ErrorCode.STATION_PAUSED,
    ErrorCode.STATION_OFFLINE,
    ErrorCode.PASS1_REQUIRED,
    ErrorCode.CODE_INVALID,
    ErrorCode.CODE_USED,
    ErrorCode.CANCEL_AFTER_PAPER,
    ErrorCode.EXPIRED,
    ErrorCode.CLOCK_SKEW,
})

# HTTP 状态按 §10.3「400/403/404/409/429/500」落到具体 code（假设，见 T3 报告）。
ERROR_HTTP_STATUS = {
    ErrorCode.TOKEN_INVALID: 403,
    ErrorCode.STATION_NOT_FOUND: 404,
    ErrorCode.STATION_PAUSED: 409,
    ErrorCode.STATION_OFFLINE: 409,
    ErrorCode.PASS1_REQUIRED: 409,
    ErrorCode.CODE_INVALID: 400,
    ErrorCode.CODE_USED: 409,
    ErrorCode.CANCEL_AFTER_PAPER: 409,
    ErrorCode.EXPIRED: 409,
    ErrorCode.CLOCK_SKEW: 409,
}


class Stage:
    """order_files.stage（§8.1）。空串 = 尚未进入站点流程。"""

    DOWNLOADING = "downloading"
    READY = "ready"
    PRINTING_PASS1 = "printing_pass1"
    AWAITING_FLIP = "awaiting_flip"
    PRINTING_PASS2 = "printing_pass2"
    PRINTED = "printed"


STAGE_ORDER = (
    "",
    Stage.DOWNLOADING,
    Stage.READY,
    Stage.PRINTING_PASS1,
    Stage.AWAITING_FLIP,
    Stage.PRINTING_PASS2,
    Stage.PRINTED,
)
ALL_STAGES = frozenset(STAGE_ORDER)
PAPER_EMITTED_STAGES = frozenset({
    Stage.PRINTING_PASS1,
    Stage.AWAITING_FLIP,
    Stage.PRINTING_PASS2,
    Stage.PRINTED,
})


class BatchStage:
    """批次账本 stage（§6.4）。"""

    PLANNED = "planned"
    PRINTING_PASS1 = "printing_pass1"
    AWAITING_FLIP = "awaiting_flip"
    PRINTING_PASS2 = "printing_pass2"
    DONE = "done"
    ABORTED = "aborted"


BATCH_STAGES = frozenset({
    BatchStage.PLANNED,
    BatchStage.PRINTING_PASS1,
    BatchStage.AWAITING_FLIP,
    BatchStage.PRINTING_PASS2,
    BatchStage.DONE,
    BatchStage.ABORTED,
})
BATCH_TERMINAL_STAGES = frozenset({BatchStage.DONE, BatchStage.ABORTED})
BATCH_IN_FLIGHT_STAGES = frozenset({
    BatchStage.PRINTING_PASS1,
    BatchStage.AWAITING_FLIP,
    BatchStage.PRINTING_PASS2,
})


class EnvelopeError(ValueError):
    """信封本身不合法（不是业务错误）—— 端点统一映射成 CODE_INVALID / HTTP 400。"""


# ---------------------------------------------------------------------------
# 与 protocol.py 同语义的纯函数
# ---------------------------------------------------------------------------

def stage_rank(stage):
    """stage 的单调序号；未知 stage 抛 ValueError（与 protocol.stage_rank 同语义）。"""
    try:
        return STAGE_ORDER.index(stage)
    except ValueError:
        raise EnvelopeError("未知 stage: %r" % (stage,))


def paper_emitted(stage):
    """该 stage 是否已经出过纸（§8.1；取消闸门用）。"""
    return stage in PAPER_EMITTED_STAGES


def http_status_for(code):
    """与 protocol.http_status_for 一致：未知 code 一律 500。"""
    return ERROR_HTTP_STATUS.get(code, 500)


def ok_body(**fields):
    """成功响应体（§7.2 统一 {success:true,...}）。"""
    body = {"success": True}
    body.update(fields)
    return body


def error_body(code, message="", **fields):
    """失败响应体 {success:false, code, message}；code 必须是协议稳定码。"""
    if code not in ERROR_CODES:
        raise ValueError("未知错误码 %r（协议词表只有 %d 个）" % (code, len(ERROR_CODES)))
    body = {"success": False, "code": code, "message": str(message or "")}
    for key in ("success", "code", "message"):
        if key in fields:
            raise ValueError("error_body 不允许覆盖 %s" % key)
    body.update(fields)
    return body


def _canonical_uuid(value):
    if not isinstance(value, str):
        return None
    try:
        parsed = uuid.UUID(value)
    except (ValueError, TypeError, AttributeError):
        return None
    # 只认规范小写形态，避免 "ABC..." 与 "abc..." 被当成两个键（同 protocol）。
    return str(parsed) if str(parsed) == value else None


def is_valid_batch_id(value):
    """batch_id 必须是 UUID 规范小写串（与 protocol.is_valid_batch_id 一致）。"""
    return _canonical_uuid(value) is not None


def is_valid_station_id(value):
    """station_id：1–64 位字母/数字/_.:-（与 protocol.is_valid_station_id 一致）。"""
    return isinstance(value, str) and bool(_STATION_ID_RE.match(value))


def payload_fingerprint(payload):
    """事件内容指纹（服务端自用，不是 protocol.payload_fingerprint）。

    仅用于「站点没给 event id」时的去重键：T3 的 job_runner 调 build_push 时没传
    message_id，线上 ``id`` 可能就是空串 —— 不能因为站点漏填就重复记账。
    """
    canonical = json.dumps(payload, ensure_ascii=False, sort_keys=True,
                           separators=(",", ":"), allow_nan=False)
    return hashlib.sha256(canonical.encode("utf-8")).hexdigest()[:32]


def _reject_json_constant(value):
    raise EnvelopeError("JSON 不允许常量 %s" % (value,))


def decode_event(raw):
    """解析并校验一条站点→云端事件信封，返回规范化 dict。

    与 ``protocol.decode``/``validate_message`` 的**宽松侧**对齐：
      · v 必须是 int ≥ 1（bool 不算）；高于本端版本仍接受（前向兼容）；
      · kind 缺省 push，必须在 {request,response,push}；
      · t 必须是非空字符串且是「站点→云」方向的已知事件（未知事件 400）；
      · id/ref 必须是字符串（id 允许空串：protocol.Message 会自动补 uuid，
        但手工拼包/旧客户端可能漏填，服务端不能因此 400）；
      · ts 必须是数字（不含 bool）；seq 可选、非负 int；
      · batch_id/station_id 是字符串；batch_id 非空时必须规范小写 uuid；
        需要批次的打印事件必须带 batch_id；
      · data 必须是 JSON 对象（None 视为 {}）。
    """
    if isinstance(raw, bytes):
        try:
            text = raw.decode("utf-8")
        except UnicodeDecodeError:
            raise EnvelopeError("请求体不是 UTF-8")
    elif isinstance(raw, str):
        text = raw
    else:
        raise EnvelopeError("请求体必须是 JSON 文本")

    text = text.lstrip("\ufeff").strip()
    if not text:
        raise EnvelopeError("请求体为空")
    size = len(text.encode("utf-8"))
    if size > MAX_EVENT_BYTES:
        raise EnvelopeError("事件 %d 字节 > 上限 %d" % (size, MAX_EVENT_BYTES))

    try:
        obj = json.loads(text, parse_constant=_reject_json_constant)
    except (ValueError, EnvelopeError) as exc:
        raise EnvelopeError("JSON 解析失败: %s" % (exc,))
    if not isinstance(obj, dict):
        raise EnvelopeError("事件必须是 JSON 对象")

    version = obj.get("v")
    if isinstance(version, bool) or not isinstance(version, int):
        raise EnvelopeError("缺少或非法版本字段 v")
    if version < 1:
        raise EnvelopeError("不支持的协议版本 %r" % (version,))

    event_type = obj.get("t")
    if not isinstance(event_type, str) or not event_type:
        raise EnvelopeError("缺少事件名 t")
    if event_type not in EVENTS_STATION_TO_CLOUD:
        raise EnvelopeError("未知或方向错误的站点事件: %r" % (event_type,))

    kind = obj.get("kind", Kind.PUSH)
    if kind not in KINDS:
        raise EnvelopeError("未知消息类别 %r" % (kind,))

    message_id = obj.get("id", "")
    ref = obj.get("ref", "")
    for label, value in (("id", message_id), ("ref", ref)):
        if not isinstance(value, str):
            raise EnvelopeError("%s 必须是字符串" % label)

    ts = obj.get("ts", 0)
    if isinstance(ts, bool) or not isinstance(ts, (int, float)):
        raise EnvelopeError("ts 必须是数字")
    if ts != ts or ts in (float("inf"), float("-inf")):
        raise EnvelopeError("ts 必须是有限数字")

    seq = obj.get("seq")
    if seq is not None:
        if isinstance(seq, bool) or not isinstance(seq, int):
            raise EnvelopeError("seq 必须是整数")
        if seq < 0:
            raise EnvelopeError("seq 不能为负")

    batch_id = obj.get("batch_id", "")
    station_id = obj.get("station_id", "")
    for label, value in (("batch_id", batch_id), ("station_id", station_id)):
        if not isinstance(value, str):
            raise EnvelopeError("%s 必须是字符串" % label)
    if batch_id and not is_valid_batch_id(batch_id):
        raise EnvelopeError("batch_id 必须是 uuid 规范小写串")
    if station_id and not is_valid_station_id(station_id):
        raise EnvelopeError("station_id 必须是 1–64 位字母/数字/_.:-")
    if event_type in EVENT_REQUIRES_BATCH and not batch_id:
        raise EnvelopeError("事件 %s 必须带 batch_id（§7.1）" % event_type)

    data = obj.get("data", {})
    if data is None:
        data = {}
    if not isinstance(data, dict):
        raise EnvelopeError("data 必须是对象")

    return {
        "v": version,
        "kind": kind,
        "t": event_type,
        "id": message_id,
        "ref": ref,
        "ts": ts,
        "seq": seq,
        "batch_id": batch_id,
        "station_id": station_id,
        "data": data,
        "extra": {k: v for k, v in obj.items() if k not in _MESSAGE_KEYS},
    }
