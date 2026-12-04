#!/usr/bin/env python
# -*- coding: utf-8 -*-
"""常驻打印终端（station）协议层：词表 + 编解码 + 校验 + 重试 + 幂等。

设计来源：docs/常驻打印终端_设计方案_2026-12-04.md
  §7.1 云端 ↔ 站点：所有事件带 v:1 / batch_id / station_id / ts，服务端按 batch_id 幂等
  §7.2 新增事件（pass1_done / pass1_progress / pass2_start / station_state /
       station_fault / pickup_done）与稳定错误码
  §7.2.1 面板指令通道：cmd_id 去重、TTL、±3s 时钟容差、EXPIRED / CLOCK_SKEW
  §7.5 幂等键（batch_id / client_request_id / pickup_code）、outbox（5000 条、60s 重放）、
       HTTP 5xx/超时重试 3 次（1/3/6s）、拉单退避（45s 起 ×1.5 到 180s）
  §8.1 / §8.2 order_files.stage 与站点状态词表
  附录 A 面板串口协议 v1：单行 JSON、UTF-8、≤512 字节、未知字段忽略

本模块只做「词表 + 编解码 + 校验 + 重试算术 + 幂等缓存」：
不联网、不写盘、不碰数据库、不依赖 GUI，只用 Python 标准库。
"""
from __future__ import annotations

import hashlib
import hmac
import json
import re
import secrets
import time
import uuid
from collections.abc import Mapping
from dataclasses import dataclass, field
from typing import Any

PROTOCOL_VERSION = 1
PROTOCOL_NAME = "hn-station-v1"

_ID_MAX_LEN = 128
_MAX_SEQ = 2 ** 31 - 1
_STATION_ID_RE = re.compile(r"^[A-Za-z0-9][A-Za-z0-9_.:-]{0,63}$")


# ---------------------------------------------------------------------------
# 词表（字符串即线上契约，改值等于改协议）
# ---------------------------------------------------------------------------

class Kind:
    """消息封装类别：请求 / 响应 / 推送。"""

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


class Fault:
    """station_fault 的 kind（§7.2 / §8.4）。"""

    JAM = "jam"
    PAPER_OUT = "paper_out"
    COUNT_MISMATCH = "count_mismatch"
    PANEL_OFFLINE = "panel_offline"
    DISK_LOW = "disk_low"


FAULT_KINDS = frozenset({
    Fault.JAM,
    Fault.PAPER_OUT,
    Fault.COUNT_MISMATCH,
    Fault.PANEL_OFFLINE,
    Fault.DISK_LOW,
})


class Command:
    """面板指令类型（§7.2.1）。"""

    FLIP_CONFIRM = "flip_confirm"
    PAUSE = "pause"
    RESUME = "resume"
    PICKUP_DONE = "pickup_done"
    QUERY_STATE = "query_state"


# TTL（秒）：flip_confirm 15s / pause·resume 60s / pickup_done 24h / query_state 5s。
COMMAND_TTL = {
    Command.FLIP_CONFIRM: 15.0,
    Command.PAUSE: 60.0,
    Command.RESUME: 60.0,
    Command.PICKUP_DONE: 24 * 3600.0,
    Command.QUERY_STATE: 5.0,
}
COMMAND_TYPES = frozenset(COMMAND_TTL)
# 只有 pickup_done 允许排队；flip_confirm 过期必须丢弃（§7.2.1 硬规则 2）。
COMMAND_QUEUEABLE = frozenset({Command.PICKUP_DONE})
CLOCK_SKEW_TOLERANCE = 3.0


class ProtocolCode:
    """本地传输/编解码错误码。

    这些不是线上业务 code（业务 code 见 ErrorCode），不会回给顾客；
    只用于站内日志、测试断言与「这条消息为什么没收下」。
    """

    MALFORMED_JSON = "MALFORMED_JSON"
    BAD_ENCODING = "BAD_ENCODING"
    FRAME_TOO_LARGE = "FRAME_TOO_LARGE"
    BAD_MESSAGE = "BAD_MESSAGE"
    UNSUPPORTED_VERSION = "UNSUPPORTED_VERSION"
    UNKNOWN_EVENT = "UNKNOWN_EVENT"
    UNKNOWN_COMMAND = "UNKNOWN_COMMAND"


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

# HTTP 状态按 §10.3「400/403/404/409/429/500」落到具体 code（假设，见报告）。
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


class StationStatus:
    """站点状态（§8.2）。"""

    OFFLINE = "offline"
    ONLINE = "online"
    PAUSED = "paused"
    FAULT = "fault"
    DRAINING = "draining"


STATION_STATUSES = frozenset({
    StationStatus.OFFLINE,
    StationStatus.ONLINE,
    StationStatus.PAUSED,
    StationStatus.FAULT,
    StationStatus.DRAINING,
})
# draining = 「打完这单再停」，仍可再接最多 1 单（§8.2）。
ACCEPTING_STATUSES = frozenset({StationStatus.ONLINE, StationStatus.DRAINING})


class PanelType:
    """面板串口协议 v1 的消息类型（附录 A）。"""

    DISP = "disp"
    EXPECT = "expect"
    RESET = "reset"
    PING = "ping"

    SHEET = "sheet"
    BTN = "btn"
    BOOT = "boot"
    SELFTEST = "selftest"
    OVERFLOW = "overflow"
    PONG = "pong"


PANEL_HOST_TO_PANEL = "host_to_panel"
PANEL_TO_HOST = "panel_to_host"

PANEL_DIRECTIONS = {
    PanelType.DISP: PANEL_HOST_TO_PANEL,
    PanelType.EXPECT: PANEL_HOST_TO_PANEL,
    PanelType.RESET: PANEL_HOST_TO_PANEL,
    PanelType.PING: PANEL_HOST_TO_PANEL,
    PanelType.SHEET: PANEL_TO_HOST,
    PanelType.BTN: PANEL_TO_HOST,
    PanelType.BOOT: PANEL_TO_HOST,
    PanelType.SELFTEST: PANEL_TO_HOST,
    PanelType.OVERFLOW: PANEL_TO_HOST,
    PanelType.PONG: PANEL_TO_HOST,
}
PANEL_TYPES = frozenset(PANEL_DIRECTIONS)
PANEL_HOST_TYPES = frozenset(
    name for name, direction in PANEL_DIRECTIONS.items() if direction == PANEL_HOST_TO_PANEL
)
PANEL_PANEL_TYPES = frozenset(
    name for name, direction in PANEL_DIRECTIONS.items() if direction == PANEL_TO_HOST
)
PANEL_LEDS = frozenset({"green", "blue", "amber", "red", "off"})
PANEL_BUTTONS = frozenset({"flip", "pause", "pickup", "mute"})

FRAME_MAX_BYTES = 512
PANEL_MAX_RESENDS = 3
PANEL_PONG_TIMEOUT = 5.0

HEARTBEAT_INTERVAL = 30.0
HEARTBEAT_TIMEOUT = 90.0
OUTBOX_MAX_ENTRIES = 5000
OUTBOX_REPLAY_INTERVAL = 60.0
HTTP_RETRY_COUNT = 3


# ---------------------------------------------------------------------------
# 异常
# ---------------------------------------------------------------------------

class ProtocolError(ValueError):
    """协议层错误：code 为 ProtocolCode 或 ErrorCode 的字符串值。"""

    def __init__(self, code: str, message: str = "", *, detail: Any = None) -> None:
        self.code = code
        self.message = message or code
        self.detail = detail
        text = "[%s] %s" % (self.code, self.message)
        if detail:
            text += " (%s)" % (detail,)
        super().__init__(text)

    def as_body(self) -> dict[str, Any]:
        """转成 {success:false, code, message}；本地码原样保留，不冒充业务码。"""
        return {"success": False, "code": self.code, "message": self.message}


# ---------------------------------------------------------------------------
# 时间 / 标识
# ---------------------------------------------------------------------------

def now_ts() -> int:
    """当前 epoch 秒（整数，与设计示例 ts:1764820000 同口径）。"""
    return int(time.time())


def new_uuid() -> str:
    return str(uuid.uuid4())


def new_message_id() -> str:
    return new_uuid()


def new_batch_id() -> str:
    """§6.4：batch_id = uuid4()。"""
    return new_uuid()


def new_command_id() -> str:
    """§7.2.1：每条指令带 cmd_id（UUID）。"""
    return new_uuid()


def new_client_request_id() -> str:
    """§7.5：建单幂等键。"""
    return new_uuid()


def _canonical_uuid(value: Any) -> str | None:
    if not isinstance(value, str):
        return None
    try:
        parsed = uuid.UUID(value)
    except (ValueError, TypeError, AttributeError):
        return None
    # 只认规范小写形态，避免 "ABC..." 与 "abc..." 被当成两个键。
    return str(parsed) if str(parsed) == value else None


def is_valid_batch_id(value: Any) -> bool:
    return _canonical_uuid(value) is not None


def validate_batch_id(value: Any) -> str:
    if not is_valid_batch_id(value):
        raise ProtocolError(
            ProtocolCode.BAD_MESSAGE,
            "batch_id 必须是 uuid4 规范小写串",
            detail=value,
        )
    return value


def is_valid_command_id(value: Any) -> bool:
    return _canonical_uuid(value) is not None


def validate_command_id(value: Any) -> str:
    if not is_valid_command_id(value):
        raise ProtocolError(
            ProtocolCode.BAD_MESSAGE,
            "cmd_id 必须是 UUID 规范小写串",
            detail=value,
        )
    return value


def is_valid_client_request_id(value: Any) -> bool:
    if not isinstance(value, str):
        return False
    if not value or len(value) > _ID_MAX_LEN:
        return False
    return not any(ord(ch) < 32 for ch in value)


def validate_client_request_id(value: Any) -> str:
    if not is_valid_client_request_id(value):
        raise ProtocolError(
            ProtocolCode.BAD_MESSAGE,
            "client_request_id 必须是 1–%d 字符且不含控制字符" % _ID_MAX_LEN,
            detail=value,
        )
    return value


def is_valid_station_id(value: Any) -> bool:
    return isinstance(value, str) and bool(_STATION_ID_RE.match(value))


def validate_station_id(value: Any) -> str:
    if not is_valid_station_id(value):
        raise ProtocolError(
            ProtocolCode.BAD_MESSAGE,
            "station_id 必须是 1–64 位字母/数字/_.:-（示例 STATION-A-7f3c9d21）",
            detail=value,
        )
    return value


# ---------------------------------------------------------------------------
# 取件码（只存哈希，§7.5）
# ---------------------------------------------------------------------------

def new_pickup_code(length: int = 6) -> str:
    """生成取件码；设计只约束「code_last4」，这里取 6 位数字（假设，见报告）。"""
    if length < 4 or length > 12:
        raise ValueError("取件码长度只支持 4–12 位")
    return str(secrets.randbelow(10 ** length)).zfill(length)


def is_valid_pickup_code(code: Any, length: int = 6) -> bool:
    if not isinstance(code, str) or len(code) != length:
        return False
    return all("0" <= ch <= "9" for ch in code)


def validate_pickup_code(code: Any, length: int = 6) -> str:
    if not is_valid_pickup_code(code, length):
        raise ProtocolError(
            ProtocolCode.BAD_MESSAGE,
            "取件码必须是 %d 位数字" % length,
        )
    return code


def code_last4(code: Any, length: int = 6) -> str:
    """展示/上报只给后 4 位（pickup_done.code_last4）。"""
    validate_pickup_code(code, length)
    return code[-4:]


def hash_pickup_code(code: Any, salt: Any, *, length: int = 6) -> str:
    validate_pickup_code(code, length)
    if not isinstance(salt, str) or not salt:
        raise ProtocolError(ProtocolCode.BAD_MESSAGE, "salt 必须是非空字符串")
    return hashlib.sha256(("%s:%s" % (salt, code)).encode("utf-8")).hexdigest()


def verify_pickup_code(
    code: Any,
    expected_hash: Any,
    salt: Any,
    *,
    length: int = 6,
) -> bool:
    if not is_valid_pickup_code(code, length):
        return False
    if not isinstance(expected_hash, str) or not expected_hash:
        return False
    try:
        actual = hash_pickup_code(code, salt, length=length)
    except ProtocolError:
        return False
    return hmac.compare_digest(actual, expected_hash.lower())


def task_batch_key(task_id: Any, batch_id: Any) -> str:
    """§6.4 / §8.5：云端按 (task_id, batch_id) 去重，这里给出稳定键。"""
    if task_id is None or isinstance(task_id, bool) or str(task_id) == "":
        raise ProtocolError(ProtocolCode.BAD_MESSAGE, "task_id 不能为空")
    validate_batch_id(batch_id)
    return "%s:%s" % (task_id, batch_id)


def payload_fingerprint(payload: Any) -> str:
    """同一幂等键下判断「是不是同一个请求」；与键序无关。"""
    if not isinstance(payload, Mapping):
        raise ProtocolError(ProtocolCode.BAD_MESSAGE, "fingerprint 需要 Mapping")
    try:
        canonical = json.dumps(
            dict(payload),
            ensure_ascii=False,
            sort_keys=True,
            separators=(",", ":"),
            allow_nan=False,
            default=str,
        )
    except (TypeError, ValueError) as exc:
        raise ProtocolError(ProtocolCode.BAD_MESSAGE, "payload 无法规范化", detail=str(exc)) from exc
    return hashlib.sha256(canonical.encode("utf-8")).hexdigest()


# ---------------------------------------------------------------------------
# 重试策略（指数退避 + 硬上限）
# ---------------------------------------------------------------------------

@dataclass(frozen=True)
class RetryPolicy:
    """重试算术。

    max_retries=None 表示不设次数上限（只受 max_delay 限制，用于拉单退避）。
    延迟 = min(base_delay * factor ** (retry_index - 1), max_delay)，retry_index 从 1 起。
    """

    max_retries: int | None = HTTP_RETRY_COUNT
    base_delay: float = 1.0
    factor: float = 3.0
    max_delay: float = 6.0

    def __post_init__(self) -> None:
        if self.max_retries is not None and self.max_retries < 0:
            raise ValueError("max_retries 不能为负")
        if self.base_delay <= 0:
            raise ValueError("base_delay 必须为正")
        if self.factor < 1:
            raise ValueError("factor 必须 >= 1")
        if self.max_delay < self.base_delay:
            raise ValueError("max_delay 不能小于 base_delay")

    def delay(self, retry_index: int) -> float:
        if retry_index < 1:
            raise ValueError("retry_index 从 1 起")
        raw = self.base_delay * (self.factor ** (retry_index - 1))
        return float(min(raw, self.max_delay))

    def should_retry(self, retry_index: int) -> bool:
        if retry_index < 1:
            return False
        return self.max_retries is None or retry_index <= self.max_retries

    def delays(self) -> tuple[float, ...]:
        count = self.max_retries if self.max_retries is not None else 8
        return tuple(self.delay(i) for i in range(1, count + 1))


# §7.5 HTTP 5xx/超时：重试 3 次，间隔 1/3/6s。
# max_delay=6 是刻意的：1×3^2=9 会被截到 6，正好得到 1/3/6。
HTTP_RETRY = RetryPolicy(max_retries=3, base_delay=1.0, factor=3.0, max_delay=6.0)

# §7.1 拉单兜底：断线后 45s 起、×1.5 退避到 180s。
PULL_BACKOFF = RetryPolicy(
    max_retries=None,
    base_delay=45.0,
    factor=1.5,
    max_delay=180.0,
)


@dataclass
class RetryState:
    """按失败次数推进的重试状态机；record_failure() 返回下一次等待秒数或 None。"""

    policy: RetryPolicy = HTTP_RETRY
    attempts: int = 0

    def reset(self) -> None:
        self.attempts = 0

    def record_failure(self) -> float | None:
        self.attempts += 1
        if not self.policy.should_retry(self.attempts):
            return None
        return self.policy.delay(self.attempts)

    @property
    def exhausted(self) -> bool:
        return not self.policy.should_retry(self.attempts + 1)


# ---------------------------------------------------------------------------
# 消息封装（云端 ↔ 站点）
# ---------------------------------------------------------------------------

_MESSAGE_KEYS = frozenset({
    "v", "kind", "t", "id", "ref", "ts", "seq", "batch_id", "station_id", "data",
})


@dataclass
class Message:
    """请求 / 响应 / 推送的统一信封。

    线上形态（紧凑 JSON、UTF-8）：
        {"v":1,"kind":"push","t":"pass1_done","id":"<uuid>","ts":1764820000,
         "batch_id":"<uuid>","station_id":"STATION-A-7f3c9d21","data":{...}}

    - id  唯一标识本条消息；ref 指向被响应的请求 id（response 才有）
    - 未知顶层字段收进 extra，重编码时原样带回（前向兼容）
    """

    type: str
    kind: str = Kind.PUSH
    version: int = PROTOCOL_VERSION
    message_id: str = ""
    ref: str = ""
    ts: float = 0.0
    seq: int | None = None
    batch_id: str = ""
    station_id: str = ""
    data: dict[str, Any] = field(default_factory=dict)
    extra: dict[str, Any] = field(default_factory=dict)

    def __post_init__(self) -> None:
        if not isinstance(self.type, str) or not self.type:
            raise ProtocolError(ProtocolCode.BAD_MESSAGE, "消息缺少事件名 t")
        if self.kind not in KINDS:
            raise ProtocolError(ProtocolCode.BAD_MESSAGE, "未知消息类别 %r" % (self.kind,))
        check_version(self.version)
        if not self.message_id:
            self.message_id = new_message_id()
        elif not isinstance(self.message_id, str):
            raise ProtocolError(ProtocolCode.BAD_MESSAGE, "id 必须是字符串")
        if not isinstance(self.ref, str):
            raise ProtocolError(ProtocolCode.BAD_MESSAGE, "ref 必须是字符串")
        if self.ts is None or self.ts == 0:
            self.ts = now_ts()
        if isinstance(self.ts, bool) or not isinstance(self.ts, (int, float)):
            raise ProtocolError(ProtocolCode.BAD_MESSAGE, "ts 必须是数字")
        if self.seq is not None:
            if isinstance(self.seq, bool) or not isinstance(self.seq, int):
                raise ProtocolError(ProtocolCode.BAD_MESSAGE, "seq 必须是整数")
            if self.seq < 0 or self.seq > _MAX_SEQ:
                raise ProtocolError(ProtocolCode.BAD_MESSAGE, "seq 越界")
        for label, value in (("batch_id", self.batch_id), ("station_id", self.station_id)):
            if not isinstance(value, str):
                raise ProtocolError(ProtocolCode.BAD_MESSAGE, "%s 必须是字符串" % label)
        if self.data is None:
            self.data = {}
        if not isinstance(self.data, Mapping):
            raise ProtocolError(ProtocolCode.BAD_MESSAGE, "data 必须是对象")
        self.data = dict(self.data)
        if self.extra is None:
            self.extra = {}
        if not isinstance(self.extra, Mapping):
            raise ProtocolError(ProtocolCode.BAD_MESSAGE, "extra 必须是对象")
        self.extra = dict(self.extra)

    @property
    def is_newer_version(self) -> bool:
        return self.version > PROTOCOL_VERSION

    @property
    def has_unknown_fields(self) -> bool:
        return bool(self.extra)

    @property
    def forward_compatible(self) -> bool:
        """收到「本端还不认识」的内容：更新版本 / 未知字段 / 未知事件。"""
        return (
            self.is_newer_version
            or self.has_unknown_fields
            or self.type not in EVENT_NAMES
        )

    @property
    def direction(self) -> str | None:
        return EVENT_DIRECTIONS.get(self.type)

    def to_dict(self) -> dict[str, Any]:
        out: dict[str, Any] = {
            "v": self.version,
            "kind": self.kind,
            "t": self.type,
            "id": self.message_id,
            "ts": self.ts,
        }
        if self.ref:
            out["ref"] = self.ref
        if self.seq is not None:
            out["seq"] = self.seq
        if self.batch_id:
            out["batch_id"] = self.batch_id
        if self.station_id:
            out["station_id"] = self.station_id
        out["data"] = dict(self.data)
        for key, value in self.extra.items():
            if key not in out:
                out[key] = value
        return out

    @classmethod
    def from_dict(cls, obj: Any, *, strict: bool = False) -> "Message":
        if not isinstance(obj, dict):
            raise ProtocolError(ProtocolCode.BAD_MESSAGE, "消息必须是 JSON 对象")
        if "v" not in obj:
            raise ProtocolError(ProtocolCode.BAD_MESSAGE, "缺少版本字段 v")
        version = check_version(obj["v"], strict=strict)

        event_type = obj.get("t")
        if not isinstance(event_type, str) or not event_type:
            raise ProtocolError(ProtocolCode.BAD_MESSAGE, "缺少事件名 t")
        if strict and event_type not in EVENT_NAMES:
            raise ProtocolError(ProtocolCode.UNKNOWN_EVENT, "未知事件 %r" % (event_type,))

        kind = obj.get("kind", Kind.PUSH)
        if kind not in KINDS:
            raise ProtocolError(ProtocolCode.BAD_MESSAGE, "未知消息类别 %r" % (kind,))

        message_id = obj.get("id", "")
        ref = obj.get("ref", "")
        for label, value in (("id", message_id), ("ref", ref)):
            if not isinstance(value, str):
                raise ProtocolError(ProtocolCode.BAD_MESSAGE, "%s 必须是字符串" % label)

        ts = obj.get("ts", 0)
        if isinstance(ts, bool) or not isinstance(ts, (int, float)):
            raise ProtocolError(ProtocolCode.BAD_MESSAGE, "ts 必须是数字")

        seq = obj.get("seq")
        if seq is not None:
            if isinstance(seq, bool) or not isinstance(seq, int):
                raise ProtocolError(ProtocolCode.BAD_MESSAGE, "seq 必须是整数")
            if seq < 0 or seq > _MAX_SEQ:
                raise ProtocolError(ProtocolCode.BAD_MESSAGE, "seq 越界")

        batch_id = obj.get("batch_id", "")
        station_id = obj.get("station_id", "")
        for label, value in (("batch_id", batch_id), ("station_id", station_id)):
            if not isinstance(value, str):
                raise ProtocolError(ProtocolCode.BAD_MESSAGE, "%s 必须是字符串" % label)

        data = obj.get("data", {})
        if data is None:
            data = {}
        if not isinstance(data, Mapping):
            raise ProtocolError(ProtocolCode.BAD_MESSAGE, "data 必须是对象")

        extra = {k: v for k, v in obj.items() if k not in _MESSAGE_KEYS}
        return cls(
            type=event_type,
            kind=kind,
            version=version,
            message_id=message_id,
            ref=ref,
            ts=ts,
            seq=seq,
            batch_id=batch_id,
            station_id=station_id,
            data=dict(data),
            extra=extra,
        )


@dataclass
class PanelMessage:
    """面板串口帧（附录 A）：{"v":1,"seq":42,"t":"disp",...}\\n，UTF-8，单行 ≤512 字节。

    未知字段保留在 fields 里，重编码时原样带回。
    """

    type: str
    version: int = PROTOCOL_VERSION
    seq: int | None = None
    fields: dict[str, Any] = field(default_factory=dict)

    def __post_init__(self) -> None:
        if not isinstance(self.type, str) or not self.type:
            raise ProtocolError(ProtocolCode.BAD_MESSAGE, "面板消息缺少 t")
        check_version(self.version)
        if self.seq is not None:
            if isinstance(self.seq, bool) or not isinstance(self.seq, int):
                raise ProtocolError(ProtocolCode.BAD_MESSAGE, "seq 必须是整数")
            if self.seq < 0 or self.seq > _MAX_SEQ:
                raise ProtocolError(ProtocolCode.BAD_MESSAGE, "seq 越界")
        if self.fields is None:
            self.fields = {}
        if not isinstance(self.fields, Mapping):
            raise ProtocolError(ProtocolCode.BAD_MESSAGE, "面板字段必须是对象")
        self.fields = dict(self.fields)
        clash = _PANEL_RESERVED.intersection(self.fields)
        if clash:
            raise ProtocolError(
                ProtocolCode.BAD_MESSAGE,
                "面板字段不能占用保留字 %s" % ", ".join(sorted(clash)),
            )

    def to_dict(self) -> dict[str, Any]:
        out: dict[str, Any] = {"v": self.version, "t": self.type}
        if self.seq is not None:
            out["seq"] = self.seq
        for key, value in self.fields.items():
            out[key] = value
        return out

    @classmethod
    def from_dict(cls, obj: Any, *, strict: bool = False) -> "PanelMessage":
        if not isinstance(obj, dict):
            raise ProtocolError(ProtocolCode.BAD_MESSAGE, "面板帧必须是 JSON 对象")
        version = check_version(obj.get("v", PROTOCOL_VERSION), strict=strict)
        msg_type = obj.get("t")
        if not isinstance(msg_type, str) or not msg_type:
            raise ProtocolError(ProtocolCode.BAD_MESSAGE, "面板帧缺少 t")
        if strict and msg_type not in PANEL_TYPES:
            raise ProtocolError(ProtocolCode.UNKNOWN_EVENT, "未知面板类型 %r" % (msg_type,))
        seq = obj.get("seq")
        if seq is not None:
            if isinstance(seq, bool) or not isinstance(seq, int):
                raise ProtocolError(ProtocolCode.BAD_MESSAGE, "seq 必须是整数")
            if seq < 0 or seq > _MAX_SEQ:
                raise ProtocolError(ProtocolCode.BAD_MESSAGE, "seq 越界")
        fields = {k: v for k, v in obj.items() if k not in _PANEL_RESERVED}
        return cls(type=msg_type, version=version, seq=seq, fields=fields)


_PANEL_RESERVED = frozenset({"v", "seq", "t"})


# ---------------------------------------------------------------------------
# 构造器
# ---------------------------------------------------------------------------

def build_message(
    event_type: str,
    *,
    kind: str = Kind.PUSH,
    data: Mapping[str, Any] | None = None,
    batch_id: str = "",
    station_id: str = "",
    message_id: str = "",
    ref: str = "",
    seq: int | None = None,
    ts: float | None = None,
    extra: Mapping[str, Any] | None = None,
) -> Message:
    if not isinstance(event_type, str) or not event_type:
        raise ProtocolError(ProtocolCode.BAD_MESSAGE, "事件名必须是非空字符串")
    if data is not None and not isinstance(data, Mapping):
        raise ProtocolError(ProtocolCode.BAD_MESSAGE, "data 必须是对象")
    return Message(
        type=event_type,
        kind=kind,
        version=PROTOCOL_VERSION,
        message_id=message_id,
        ref=ref,
        ts=now_ts() if ts is None else ts,
        seq=seq,
        batch_id=batch_id,
        station_id=station_id,
        data=dict(data or {}),
        extra=dict(extra or {}),
    )


def build_request(
    event_type: str,
    *,
    data: Mapping[str, Any] | None = None,
    batch_id: str = "",
    station_id: str = "",
    message_id: str = "",
    ts: float | None = None,
    extra: Mapping[str, Any] | None = None,
) -> Message:
    return build_message(
        event_type,
        kind=Kind.REQUEST,
        data=data,
        batch_id=batch_id,
        station_id=station_id,
        message_id=message_id,
        ts=ts,
        extra=extra,
    )


def build_push(
    event_type: str,
    *,
    data: Mapping[str, Any] | None = None,
    batch_id: str = "",
    station_id: str = "",
    message_id: str = "",
    ts: float | None = None,
    extra: Mapping[str, Any] | None = None,
) -> Message:
    return build_message(
        event_type,
        kind=Kind.PUSH,
        data=data,
        batch_id=batch_id,
        station_id=station_id,
        message_id=message_id,
        ts=ts,
        extra=extra,
    )


def build_response(
    request: "Message | str",
    *,
    event_type: str | None = None,
    ok: bool = True,
    code: str | None = None,
    message: str = "",
    data: Mapping[str, Any] | None = None,
    batch_id: str | None = None,
    station_id: str | None = None,
    message_id: str = "",
    ts: float | None = None,
    extra: Mapping[str, Any] | None = None,
) -> Message:
    """构造响应；默认事件名 = 请求事件 + "_ack"（station_command → station_command_ack）。"""
    if isinstance(request, Message):
        request_id = request.message_id
        request_event = request.type
        inherited_batch = request.batch_id
        inherited_station = request.station_id
    elif isinstance(request, str) and request:
        request_id = request
        request_event = ""
        inherited_batch = ""
        inherited_station = ""
    else:
        raise ProtocolError(ProtocolCode.BAD_MESSAGE, "build_response 需要 Message 或请求 id")

    if not request_id:
        raise ProtocolError(ProtocolCode.BAD_MESSAGE, "请求缺少 id，无法响应")
    if event_type is None:
        if not request_event:
            raise ProtocolError(ProtocolCode.BAD_MESSAGE, "无法从请求推导响应事件名")
        event_type = request_event + "_ack"

    payload = dict(data or {})
    for reserved in ("success", "code", "message"):
        if reserved in payload:
            raise ProtocolError(ProtocolCode.BAD_MESSAGE, "响应 data 不能预置 %r" % reserved)
    payload["success"] = bool(ok)
    if ok:
        if message:
            payload["message"] = message
    else:
        if code is None:
            raise ProtocolError(ProtocolCode.BAD_MESSAGE, "失败响应必须带 code")
        validate_error_code(code)
        payload["code"] = code
        payload["message"] = message or ""

    return build_message(
        event_type,
        kind=Kind.RESPONSE,
        data=payload,
        batch_id=inherited_batch if batch_id is None else batch_id,
        station_id=inherited_station if station_id is None else station_id,
        message_id=message_id,
        ref=request_id,
        ts=ts,
        extra=extra,
    )


# ---------------------------------------------------------------------------
# 校验 / 响应体
# ---------------------------------------------------------------------------

def is_known_event(event_type: Any) -> bool:
    return isinstance(event_type, str) and event_type in EVENT_NAMES


def event_direction(event_type: Any) -> str:
    if not is_known_event(event_type):
        raise ProtocolError(ProtocolCode.UNKNOWN_EVENT, "未知事件 %r" % (event_type,))
    return EVENT_DIRECTIONS[event_type]


def is_known_error_code(code: Any) -> bool:
    return isinstance(code, str) and code in ERROR_CODES


def validate_error_code(code: Any) -> str:
    if not is_known_error_code(code):
        raise ProtocolError(ProtocolCode.BAD_MESSAGE, "未知错误码 %r" % (code,))
    return code


def http_status_for(code: Any) -> int:
    """业务错误码 → HTTP 状态；未知一律 500（调用方应尽量先 validate）。"""
    return ERROR_HTTP_STATUS.get(code, 500)


def ok_body(**fields: Any) -> dict[str, Any]:
    _reject_body_keys(fields)
    body: dict[str, Any] = {"success": True}
    body.update(fields)
    return body


def error_body(code: Any, message: str = "", **fields: Any) -> dict[str, Any]:
    validate_error_code(code)
    _reject_body_keys(fields)
    body: dict[str, Any] = {"success": False, "code": code, "message": message}
    body.update(fields)
    return body


def _reject_body_keys(fields: Mapping[str, Any]) -> None:
    clash = {"success", "code", "message"}.intersection(fields)
    if clash:
        raise ProtocolError(
            ProtocolCode.BAD_MESSAGE,
            "响应体不能覆盖保留字段 %s" % ", ".join(sorted(clash)),
        )


def validate_message(
    message: Any,
    *,
    require_batch_id: bool | None = None,
    require_station_id: bool = False,
    max_bytes: int | None = None,
) -> "Message":
    """语义校验：版本、类别、批次/站点字段、格式与体积。"""
    if not isinstance(message, Message):
        raise ProtocolError(ProtocolCode.BAD_MESSAGE, "validate_message 需要 Message")
    check_version(message.version)
    if message.kind not in KINDS:
        raise ProtocolError(ProtocolCode.BAD_MESSAGE, "未知消息类别 %r" % (message.kind,))
    if not isinstance(message.type, str) or not message.type:
        raise ProtocolError(ProtocolCode.BAD_MESSAGE, "事件名必须是非空字符串")

    if require_batch_id is None:
        require_batch_id = message.type in EVENT_REQUIRES_BATCH
    if require_batch_id:
        if not message.batch_id:
            raise ProtocolError(
                ProtocolCode.BAD_MESSAGE,
                "事件 %s 必须带 batch_id（§7.1）" % message.type,
            )
        validate_batch_id(message.batch_id)
    elif message.batch_id:
        validate_batch_id(message.batch_id)

    if require_station_id and not message.station_id:
        raise ProtocolError(ProtocolCode.BAD_MESSAGE, "消息必须带 station_id（§7.1）")
    if message.station_id:
        validate_station_id(message.station_id)

    if not isinstance(message.data, Mapping):
        raise ProtocolError(ProtocolCode.BAD_MESSAGE, "data 必须是对象")

    if max_bytes is not None:
        size = len(encode(message).encode("utf-8"))
        if size > max_bytes:
            raise ProtocolError(
                ProtocolCode.FRAME_TOO_LARGE,
                "消息 %d 字节 > 上限 %d" % (size, max_bytes),
            )
    return message


def check_version(version: Any, *, strict: bool = False) -> int:
    """版本校验：v<1 拒绝；v>=1 接受；strict 下 v>本端版本拒绝（默认前向兼容）。"""
    if isinstance(version, bool) or not isinstance(version, int):
        raise ProtocolError(ProtocolCode.BAD_MESSAGE, "版本 v 必须是整数")
    if version < 1:
        raise ProtocolError(
            ProtocolCode.UNSUPPORTED_VERSION,
            "不支持的协议版本 %r" % (version,),
        )
    if version > PROTOCOL_VERSION and strict:
        raise ProtocolError(
            ProtocolCode.UNSUPPORTED_VERSION,
            "协议版本 %r 高于本端 %d" % (version, PROTOCOL_VERSION),
        )
    return version


# ---------------------------------------------------------------------------
# JSON / UTF-8 序列化
# ---------------------------------------------------------------------------

def _reject_json_constant(value: str) -> None:
    raise ValueError("JSON 不允许常量 %s" % value)


def dumps(value: Any) -> str:
    """紧凑 JSON（不转义中文），UTF-8 友好。"""
    try:
        return json.dumps(
            value,
            ensure_ascii=False,
            separators=(",", ":"),
            allow_nan=False,
        )
    except (TypeError, ValueError) as exc:
        raise ProtocolError(ProtocolCode.BAD_MESSAGE, "JSON 序列化失败", detail=str(exc)) from exc


def loads(text: Any) -> Any:
    if not isinstance(text, str):
        raise ProtocolError(ProtocolCode.BAD_MESSAGE, "loads 只接受 str")
    try:
        return json.loads(text, parse_constant=_reject_json_constant)
    except json.JSONDecodeError as exc:
        raise ProtocolError(ProtocolCode.MALFORMED_JSON, "JSON 解析失败", detail=str(exc)) from exc
    except ValueError as exc:
        raise ProtocolError(ProtocolCode.MALFORMED_JSON, "JSON 含非法常量", detail=str(exc)) from exc


def _coerce_text(raw: Any) -> str:
    if isinstance(raw, (bytes, bytearray, memoryview)):
        try:
            text = bytes(raw).decode("utf-8")
        except UnicodeDecodeError as exc:
            raise ProtocolError(
                ProtocolCode.BAD_ENCODING,
                "不是合法 UTF-8 字节",
                detail=str(exc),
            ) from exc
    elif isinstance(raw, str):
        text = raw
    else:
        raise ProtocolError(
            ProtocolCode.BAD_MESSAGE,
            "期望 str 或 bytes，得到 %s" % type(raw).__name__,
        )
    if text.startswith("\ufeff"):
        text = text[1:]
    return text


def encode(message: "Message | PanelMessage", *, frame: bool = False) -> str:
    """Message → JSON 文本；frame=True 时输出面板单行帧（带 \\n）。"""
    if frame:
        return encode_frame(message)
    if not isinstance(message, Message):
        raise ProtocolError(ProtocolCode.BAD_MESSAGE, "encode 需要 Message；面板帧用 frame=True")
    return dumps(message.to_dict())


def decode(
    raw: Any,
    *,
    frame: bool = False,
    strict: bool = False,
    max_bytes: int | None = None,
) -> "Message | PanelMessage":
    if frame:
        return decode_frame(raw, strict=strict)
    return decode_message(raw, strict=strict, max_bytes=max_bytes)


def encode_bytes(message: "Message | PanelMessage", *, frame: bool = False) -> bytes:
    return encode(message, frame=frame).encode("utf-8")


def decode_message(
    raw: Any,
    *,
    strict: bool = False,
    max_bytes: int | None = None,
) -> Message:
    text = _coerce_text(raw)
    if max_bytes is not None and len(text.encode("utf-8")) > max_bytes:
        raise ProtocolError(
            ProtocolCode.FRAME_TOO_LARGE,
            "消息 %d 字节 > 上限 %d" % (len(text.encode("utf-8")), max_bytes),
        )
    obj = loads(text)
    if not isinstance(obj, dict):
        raise ProtocolError(ProtocolCode.BAD_MESSAGE, "消息必须是 JSON 对象")
    return Message.from_dict(obj, strict=strict)


# 显式别名，读代码时不用猜方向。
encode_message = encode
decode_json = decode_message


# ---------------------------------------------------------------------------
# 面板帧（主机 ↔ 面板，附录 A）
# ---------------------------------------------------------------------------

def validate_panel_message(
    message: Any,
    *,
    direction: str | None = None,
) -> "PanelMessage":
    if not isinstance(message, PanelMessage):
        raise ProtocolError(ProtocolCode.BAD_MESSAGE, "validate_panel_message 需要 PanelMessage")
    if message.type not in PANEL_TYPES:
        raise ProtocolError(ProtocolCode.UNKNOWN_EVENT, "未知面板消息类型 %r" % (message.type,))

    if direction is None:
        direction = PANEL_DIRECTIONS[message.type]
    elif direction not in (PANEL_HOST_TO_PANEL, PANEL_TO_HOST):
        raise ValueError("direction 只能是 %r / %r" % (PANEL_HOST_TO_PANEL, PANEL_TO_HOST))
    elif PANEL_DIRECTIONS[message.type] != direction:
        raise ProtocolError(
            ProtocolCode.BAD_MESSAGE,
            "面板类型 %r 不属于方向 %r" % (message.type, direction),
        )

    if direction == PANEL_HOST_TO_PANEL and message.seq is None:
        raise ProtocolError(
            ProtocolCode.BAD_MESSAGE,
            "主机→面板消息必须带 seq（附录 A）",
        )

    if message.type == PanelType.DISP:
        led = message.fields.get("led")
        if led is not None and led not in PANEL_LEDS:
            raise ProtocolError(
                ProtocolCode.BAD_MESSAGE,
                "disp.led 只能是 %s" % "/".join(sorted(PANEL_LEDS)),
            )
    if message.type == PanelType.BTN:
        button = message.fields.get("id")
        if button is not None and button not in PANEL_BUTTONS:
            raise ProtocolError(
                ProtocolCode.BAD_MESSAGE,
                "btn.id 只能是 %s" % "/".join(sorted(PANEL_BUTTONS)),
            )
    if "n" in message.fields:
        count = message.fields["n"]
        if isinstance(count, bool) or not isinstance(count, int) or count < 0:
            raise ProtocolError(ProtocolCode.BAD_MESSAGE, "计数字段 n 必须是非负整数")

    size = len(dumps(message.to_dict()).encode("utf-8"))
    if size > FRAME_MAX_BYTES:
        raise ProtocolError(
            ProtocolCode.FRAME_TOO_LARGE,
            "面板帧 %d 字节 > %d" % (size, FRAME_MAX_BYTES),
        )
    return message


def build_panel_message(
    msg_type: str,
    *,
    seq: int | None = None,
    **fields: Any,
) -> PanelMessage:
    message = PanelMessage(type=msg_type, version=PROTOCOL_VERSION, seq=seq, fields=fields)
    return validate_panel_message(message)


def encode_frame(message: "PanelMessage") -> str:
    """面板单行帧：紧凑 JSON + \\n；序列化前校验类型/seq/字段/体积。"""
    if not isinstance(message, PanelMessage):
        raise ProtocolError(ProtocolCode.BAD_MESSAGE, "encode_frame 需要 PanelMessage")
    validate_panel_message(message)
    body = dumps(message.to_dict())
    size = len(body.encode("utf-8"))
    if size > FRAME_MAX_BYTES:
        raise ProtocolError(
            ProtocolCode.FRAME_TOO_LARGE,
            "面板帧 %d 字节 > %d" % (size, FRAME_MAX_BYTES),
        )
    return body + "\n"


def decode_frame(raw: Any, *, strict: bool = False) -> PanelMessage:
    text = _coerce_text(raw)
    if text.endswith("\r\n"):
        body = text[:-2]
    elif text.endswith("\n"):
        body = text[:-1]
    else:
        body = text
    if "\n" in body or "\r" in body:
        raise ProtocolError(ProtocolCode.BAD_MESSAGE, "面板帧必须是单行")
    size = len(body.encode("utf-8"))
    if size == 0:
        raise ProtocolError(ProtocolCode.BAD_MESSAGE, "面板帧为空")
    if size > FRAME_MAX_BYTES:
        raise ProtocolError(
            ProtocolCode.FRAME_TOO_LARGE,
            "面板帧 %d 字节 > %d" % (size, FRAME_MAX_BYTES),
        )
    obj = loads(body)
    if not isinstance(obj, dict):
        raise ProtocolError(ProtocolCode.BAD_MESSAGE, "面板帧必须是 JSON 对象")
    return PanelMessage.from_dict(obj, strict=strict)


def serialize(message: "Message | PanelMessage") -> str:
    if isinstance(message, PanelMessage):
        return encode_frame(message)
    if isinstance(message, Message):
        return encode(message)
    raise ProtocolError(ProtocolCode.BAD_MESSAGE, "serialize 需要 Message 或 PanelMessage")


def deserialize(raw: Any, *, frame: bool | None = None) -> "Message | PanelMessage":
    """frame=None 时按内容自动识别（带 kind 当云端消息，panel 类型当串口帧）。"""
    if frame is True:
        return decode_frame(raw)
    if frame is False:
        return decode_message(raw)
    text = _coerce_text(raw)
    obj = loads(text)
    if not isinstance(obj, dict):
        raise ProtocolError(ProtocolCode.BAD_MESSAGE, "消息必须是 JSON 对象")
    if "kind" not in obj and obj.get("t") in PANEL_TYPES:
        return PanelMessage.from_dict(obj)
    return Message.from_dict(obj)


# ---------------------------------------------------------------------------
# 面板指令（§7.2.1）
# ---------------------------------------------------------------------------

def command_ttl(command_type: Any) -> float:
    try:
        return COMMAND_TTL[command_type]
    except KeyError:
        raise ProtocolError(
            ProtocolCode.UNKNOWN_COMMAND,
            "未知指令类型 %r" % (command_type,),
        ) from None


def command_expires_at(command_type: Any, issued_at: float) -> float:
    if isinstance(issued_at, bool) or not isinstance(issued_at, (int, float)):
        raise ProtocolError(ProtocolCode.BAD_MESSAGE, "issued_at 必须是数字")
    return float(issued_at) + command_ttl(command_type)


def is_queueable(command_type: Any) -> bool:
    command_ttl(command_type)  # 未知类型直接抛
    return command_type in COMMAND_QUEUEABLE


def validate_command(
    command: Any,
    *,
    now: float | None = None,
    tolerance: float | None = None,
) -> float:
    """校验一条面板指令，返回剩余有效期（秒）。

    过期（超出 ±容差）→ ErrorCode.EXPIRED；过期时刻明显超出 TTL（时钟偏差过大）
    → ErrorCode.CLOCK_SKEW。两者都是线上要回的稳定码。
    """
    if not isinstance(command, Mapping):
        raise ProtocolError(ProtocolCode.BAD_MESSAGE, "指令必须是对象")
    command_type = command.get("type", command.get("t"))
    ttl = command_ttl(command_type)

    validate_command_id(command.get("cmd_id"))

    expires_at = command.get("expires_at")
    if isinstance(expires_at, bool) or not isinstance(expires_at, (int, float)):
        raise ProtocolError(ProtocolCode.BAD_MESSAGE, "指令缺少数字 expires_at")

    current = float(now_ts() if now is None else now)
    allowed = CLOCK_SKEW_TOLERANCE if tolerance is None else float(tolerance)
    remaining = float(expires_at) - current

    if remaining > ttl + allowed:
        raise ProtocolError(
            ErrorCode.CLOCK_SKEW,
            "时钟偏差过大（剩余 %.1fs > TTL %.0fs）" % (remaining, ttl),
        )
    if remaining < -allowed:
        raise ProtocolError(
            ErrorCode.EXPIRED,
            "指令已过期 %.1fs" % (-remaining),
        )
    return remaining


# ---------------------------------------------------------------------------
# 幂等缓存（进程内；落盘由账本/outbox 负责）
# ---------------------------------------------------------------------------

CLAIM_NEW = "new"
CLAIM_REPLAY = "replay"
CLAIM_CONFLICT = "conflict"
CLAIM_RESULTS = frozenset({CLAIM_NEW, CLAIM_REPLAY, CLAIM_CONFLICT})


class IdempotencyCache:
    """有界幂等缓存：claim() 判新/重放/同键不同负载（冲突）。

    - 容量满时丢最旧（与 §7.5 outbox「最多 5000 条，丢最旧」同策略）
    - 只存指纹与结果，不存完整请求；重启由持久化账本接管
    """

    def __init__(self, max_entries: int = OUTBOX_MAX_ENTRIES) -> None:
        if isinstance(max_entries, bool) or not isinstance(max_entries, int) or max_entries < 1:
            raise ValueError("max_entries 必须是正整数")
        self._max_entries = max_entries
        self._fingerprints: dict[str, str | None] = {}
        self._results: dict[str, Any] = {}

    @property
    def max_entries(self) -> int:
        return self._max_entries

    def claim(self, key: Any, fingerprint: Any = None) -> str:
        """返回 CLAIM_NEW / CLAIM_REPLAY / CLAIM_CONFLICT。"""
        if not isinstance(key, str) or not key:
            raise ProtocolError(ProtocolCode.BAD_MESSAGE, "幂等键必须是非空字符串")
        if fingerprint is not None and not isinstance(fingerprint, str):
            raise ProtocolError(ProtocolCode.BAD_MESSAGE, "fingerprint 必须是字符串")
        if key in self._fingerprints:
            stored = self._fingerprints[key]
            if fingerprint is not None and stored is not None and fingerprint != stored:
                return CLAIM_CONFLICT
            return CLAIM_REPLAY
        self._fingerprints[key] = fingerprint
        self._trim()
        return CLAIM_NEW

    def store_result(self, key: Any, result: Any) -> None:
        if key not in self._fingerprints:
            raise KeyError(key)
        self._results[key] = result

    def get_result(self, key: Any, default: Any = None) -> Any:
        return self._results.get(key, default)

    def seen(self, key: Any) -> bool:
        return key in self._fingerprints

    def reset(self) -> None:
        self._fingerprints.clear()
        self._results.clear()

    def __contains__(self, key: Any) -> bool:
        return key in self._fingerprints

    def __len__(self) -> int:
        return len(self._fingerprints)

    def _trim(self) -> None:
        while len(self._fingerprints) > self._max_entries:
            oldest = next(iter(self._fingerprints))
            self._fingerprints.pop(oldest, None)
            self._results.pop(oldest, None)


# ---------------------------------------------------------------------------
# stage / 站点状态判定
# ---------------------------------------------------------------------------

def stage_rank(stage: Any) -> int:
    try:
        return STAGE_ORDER.index(stage)
    except (ValueError, TypeError):
        raise ProtocolError(
            ProtocolCode.BAD_MESSAGE,
            "未知 stage %r" % (stage,),
        ) from None


def paper_emitted(stage: Any) -> bool:
    """stage >= printing_pass1 ⇒ 纸已经出来过（取消要 409 CANCEL_AFTER_PAPER）。"""
    return stage in PAPER_EMITTED_STAGES


def accepts_orders(status: Any) -> bool:
    """online 正常领单；draining 只允许再收 ≤1 单（数量由调用方控制）。"""
    return status in ACCEPTING_STATUSES


# ---------------------------------------------------------------------------
# 公开接口
# ---------------------------------------------------------------------------

__all__ = [
    "PROTOCOL_VERSION",
    "PROTOCOL_NAME",
    "Kind",
    "KINDS",
    "Event",
    "DIR_STATION_TO_CLOUD",
    "DIR_CLOUD_TO_STATION",
    "EVENT_DIRECTIONS",
    "EVENT_NAMES",
    "EVENTS_STATION_TO_CLOUD",
    "EVENTS_CLOUD_TO_STATION",
    "EVENT_REQUIRES_BATCH",
    "Fault",
    "FAULT_KINDS",
    "Command",
    "COMMAND_TTL",
    "COMMAND_TYPES",
    "COMMAND_QUEUEABLE",
    "CLOCK_SKEW_TOLERANCE",
    "ProtocolCode",
    "ErrorCode",
    "ERROR_CODES",
    "ERROR_HTTP_STATUS",
    "Stage",
    "STAGE_ORDER",
    "ALL_STAGES",
    "PAPER_EMITTED_STAGES",
    "BatchStage",
    "BATCH_STAGES",
    "BATCH_TERMINAL_STAGES",
    "BATCH_IN_FLIGHT_STAGES",
    "StationStatus",
    "STATION_STATUSES",
    "ACCEPTING_STATUSES",
    "PanelType",
    "PANEL_HOST_TO_PANEL",
    "PANEL_TO_HOST",
    "PANEL_DIRECTIONS",
    "PANEL_TYPES",
    "PANEL_HOST_TYPES",
    "PANEL_PANEL_TYPES",
    "PANEL_LEDS",
    "PANEL_BUTTONS",
    "FRAME_MAX_BYTES",
    "PANEL_MAX_RESENDS",
    "PANEL_PONG_TIMEOUT",
    "HEARTBEAT_INTERVAL",
    "HEARTBEAT_TIMEOUT",
    "OUTBOX_MAX_ENTRIES",
    "OUTBOX_REPLAY_INTERVAL",
    "HTTP_RETRY_COUNT",
    "ProtocolError",
    "now_ts",
    "new_uuid",
    "new_message_id",
    "new_batch_id",
    "new_command_id",
    "new_client_request_id",
    "is_valid_batch_id",
    "validate_batch_id",
    "is_valid_command_id",
    "validate_command_id",
    "is_valid_client_request_id",
    "validate_client_request_id",
    "is_valid_station_id",
    "validate_station_id",
    "new_pickup_code",
    "is_valid_pickup_code",
    "validate_pickup_code",
    "code_last4",
    "hash_pickup_code",
    "verify_pickup_code",
    "task_batch_key",
    "payload_fingerprint",
    "RetryPolicy",
    "HTTP_RETRY",
    "PULL_BACKOFF",
    "RetryState",
    "Message",
    "PanelMessage",
    "build_message",
    "build_request",
    "build_push",
    "build_response",
    "is_known_event",
    "event_direction",
    "is_known_error_code",
    "validate_error_code",
    "http_status_for",
    "ok_body",
    "error_body",
    "validate_message",
    "check_version",
    "dumps",
    "loads",
    "encode",
    "decode",
    "encode_bytes",
    "decode_message",
    "encode_message",
    "decode_json",
    "validate_panel_message",
    "build_panel_message",
    "encode_frame",
    "decode_frame",
    "serialize",
    "deserialize",
    "command_ttl",
    "command_expires_at",
    "is_queueable",
    "validate_command",
    "CLAIM_NEW",
    "CLAIM_REPLAY",
    "CLAIM_CONFLICT",
    "CLAIM_RESULTS",
    "IdempotencyCache",
    "stage_rank",
    "paper_emitted",
    "accepts_orders",
]
