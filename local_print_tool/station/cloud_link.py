#!/usr/bin/env python
# -*- coding: utf-8 -*-
"""站点云端链路（HTTP 拉单 + 文件下载 + 事件回报 + outbox）。

设计来源：docs/常驻打印终端_设计方案_2026-12-04.md §7.1 / §7.5 / §8.5。
T3 只连配置里的地址；默认配置拒绝非回环地址（``allow_remote=False``），
测试一律用 ``127.0.0.1`` 随机端口的桩服务端，**不访问生产/外网**。

契约（T3 假设，待 T2 确认）：
- ``GET  <api_url><pull_path>?client_id=<station_id>&limit=<n>``
  Header ``X-Station-API: 1`` / ``X-Printer-Token: <token>`` / ``X-Station-Id``；
  响应 ``{"success": true, "orders": [...], "count": n, "take_orders": bool}``。
- ``POST <api_url><event_path>``，body 为 protocol 信封 JSON，Header 同上 +
  ``Content-Type: application/json``；成功响应 ``{"success": true, ...}``。
- 传输层可注入（任何实现 ``request(method, url, headers=, body=) -> HttpResponse``
  且带 ``close()`` 的对象）；默认 ``HttpTransport`` 用标准库 urllib。
- 回报失败一律先入 SQLite outbox（由调用方通过 ``ledger.enqueue_outbox`` 落盘）；
  ``flush_outbox`` 按 seq 严格 FIFO、按 ``RetryPolicy.HTTP_RETRY`` 1/3/6s 退避，
  同一 event_id 重复发送由服务端幂等；本地以 ``sent_at`` 去重，绝不重复入队。
"""
from __future__ import annotations

import json
import time
import urllib.error
import urllib.parse
import urllib.request
from dataclasses import dataclass
from typing import Any, Mapping, Protocol, Sequence

try:  # 作为 ``local_print_tool.station`` 包导入
    from . import protocol as P
    from .config import StationConfig
    from .ledger import Ledger, LedgerError, OutboxEntry
except ImportError:  # pragma: no cover - 兼容直接以目录形态加载
    import protocol as P  # type: ignore[no-redef]
    from config import StationConfig  # type: ignore[no-redef]
    from ledger import Ledger, LedgerError, OutboxEntry  # type: ignore[no-redef]

__all__ = [
    "CloudError",
    "CloudLink",
    "FlushResult",
    "HttpResponse",
    "HttpTransport",
    "PullResult",
    "ReportOutcome",
    "TransportError",
]

# 服务端上传上限 50MB；下载端放宽到 100MiB，超限直接拒绝而不落盘。
MAX_DOWNLOAD_BYTES = 100 * 1024 * 1024


def _effective_port(parts: Any) -> int:
    if parts.port is not None:
        return int(parts.port)
    return 443 if parts.scheme == "https" else 80


class CloudError(RuntimeError):
    """云端协议/业务错误（可重试与否见 ``retryable``）。"""

    def __init__(
        self,
        message: str,
        *,
        status: int | None = None,
        code: str = "",
        retryable: bool = True,
    ) -> None:
        super().__init__(message)
        self.status = status
        self.code = code
        self.retryable = retryable


class TransportError(CloudError):
    """网络层失败（连接拒绝/超时/DNS）。T3 里都按可重试处理。"""


def _is_retryable_status(status: int) -> bool:
    return status == 429 or 500 <= status <= 599


@dataclass(frozen=True)
class HttpResponse:
    status: int
    body: bytes
    headers: Mapping[str, str] | None = None


@dataclass(frozen=True)
class PullResult:
    orders: list[dict[str, Any]]
    take_orders: bool = True
    raw: dict[str, Any] | None = None
    station_capabilities: dict[str, Any] | None = None


@dataclass(frozen=True)
class ReportOutcome:
    sent: bool
    queued: bool
    error: str = ""


@dataclass(frozen=True)
class FlushResult:
    sent: int
    failed: int
    pending: int
    next_wait: float | None = None
    last_error: str = ""


class Transport(Protocol):
    def request(
        self,
        method: str,
        url: str,
        *,
        headers: Mapping[str, str] | None = None,
        body: bytes | None = None,
    ) -> HttpResponse: ...

    def close(self) -> None: ...


class HttpTransport:
    """标准库 urllib 传输层；不跟随非 http(s) 地址。"""

    def __init__(self, *, timeout: float = 10.0) -> None:
        if timeout <= 0:
            raise ValueError("timeout 必须 > 0")
        self.timeout = float(timeout)
        self._closed = False
        # T3 只连回环桩服务端：显式禁用环境代理，避免 HTTP(S)_PROXY 把 127.0.0.1
        # 劫持到代理。生产部署若要经企业代理出站，应改回默认 ProxyHandler()。
        self._opener = urllib.request.build_opener(urllib.request.ProxyHandler({}))

    def request(
        self,
        method: str,
        url: str,
        *,
        headers: Mapping[str, str] | None = None,
        body: bytes | None = None,
    ) -> HttpResponse:
        if self._closed:
            raise TransportError("传输层已关闭")
        verb = str(method or "GET").upper()
        request = urllib.request.Request(
            url,
            data=body if body is not None else None,
            headers=dict(headers or {}),
            method=verb,
        )
        try:
            with self._opener.open(request, timeout=self.timeout) as response:
                payload = response.read()
                return HttpResponse(
                    status=int(response.status),
                    body=payload,
                    headers=dict(response.headers.items()),
                )
        except urllib.error.HTTPError as exc:
            try:
                payload = exc.read()
            except Exception:  # pragma: no cover - 读错误体失败不掩盖状态码
                payload = b""
            return HttpResponse(status=int(exc.code), body=payload, headers=None)
        except (urllib.error.URLError, TimeoutError, OSError) as exc:
            raise TransportError("网络失败：%s" % (exc,)) from exc

    def close(self) -> None:
        self._closed = True

    def __enter__(self) -> "HttpTransport":
        return self

    def __exit__(self, exc_type, exc, tb) -> None:
        self.close()


def _json_object(body: bytes, *, context: str) -> dict[str, Any]:
    if not body:
        return {}
    try:
        parsed = json.loads(body.decode("utf-8"))
    except (UnicodeDecodeError, ValueError) as exc:
        raise CloudError("%s 返回非 JSON：%s" % (context, exc), retryable=False) from exc
    if not isinstance(parsed, dict):
        raise CloudError("%s 返回 JSON 不是对象" % context, retryable=False)
    return parsed


def _error_from(status: int, body: bytes, *, context: str) -> CloudError:
    code = ""
    message = "%s HTTP %d" % (context, status)
    try:
        parsed = json.loads(body.decode("utf-8")) if body else {}
        if isinstance(parsed, dict):
            code = str(parsed.get("code") or "")
            detail = str(parsed.get("message") or "").strip()
            if detail:
                message = "%s（%s）" % (message, detail)
    except (UnicodeDecodeError, ValueError):
        pass
    return CloudError(
        message, status=status, code=code, retryable=_is_retryable_status(status)
    )


class CloudLink:
    """拉单与事件回报；所有失败都显式返回/落 outbox，不静默吞掉。"""

    def __init__(
        self,
        config: StationConfig,
        ledger: Ledger,
        *,
        transport: Transport | None = None,
    ) -> None:
        self.config = config
        self.ledger = ledger
        self.transport: Transport = transport or HttpTransport(
            timeout=config.http_timeout_seconds
        )
        self._owns_transport = transport is None
        # 下载可能是 50MB 的文件，http_timeout_seconds（默认 10s）只够控制面请求。
        # 默认传输另建一条长超时连接；注入的测试传输仍共用同一对象。
        if transport is None:
            self._download_transport: Transport = HttpTransport(
                timeout=max(float(config.http_timeout_seconds), 120.0)
            )
        else:
            self._download_transport = transport

    # ------------------------------------------------------------------ URL
    @property
    def base_url(self) -> str:
        return self.config.api_url.rstrip("/")

    def _url(self, path: str) -> str:
        return self.base_url + path

    def _headers(self, *, json_body: bool) -> dict[str, str]:
        headers = {
            "Accept": "application/json",
            "X-Station-API": "1",
            "X-Printer-Token": self.config.token,
            "X-Station-Id": self.config.station_id,
            "User-Agent": "hn-station/0.2.0-t4 (%s)" % (
                "dry-run" if self.config.dry_run else "single-sided"
            ),
        }
        if json_body:
            headers["Content-Type"] = "application/json; charset=utf-8"
        return headers

    # ------------------------------------------------------------------ pull
    def pull(self, *, limit: int | None = None) -> PullResult:
        """拉一轮待打印任务。网络/5xx 抛 ``CloudError(retryable=True)``。"""
        count = self.config.max_tasks_per_poll if limit is None else int(limit)
        if count < 1:
            raise ValueError("limit 必须 >= 1")
        query = urllib.parse.urlencode(
            {"client_id": self.config.station_id, "limit": count}
        )
        url = self._url(self.config.pull_path) + "?" + query
        response = self.transport.request(
            "GET", url, headers=self._headers(json_body=False), body=None
        )
        if not 200 <= response.status < 300:
            raise _error_from(response.status, response.body, context="拉单")
        parsed = _json_object(response.body, context="拉单")
        if parsed.get("success") is False:
            raise CloudError(
                "拉单被拒：%s %s"
                % (parsed.get("code") or "", parsed.get("message") or ""),
                status=response.status,
                code=str(parsed.get("code") or ""),
                retryable=True,
            )
        raw_orders = parsed.get("orders")
        if raw_orders is None:
            raw_orders = []
        if not isinstance(raw_orders, list):
            raise CloudError("拉单响应 orders 不是数组", retryable=False)
        orders: list[dict[str, Any]] = []
        for item in raw_orders:
            if isinstance(item, Mapping):
                orders.append(dict(item))
        raw_caps = parsed.get("station_capabilities")
        station_caps = dict(raw_caps) if isinstance(raw_caps, Mapping) else None
        return PullResult(
            orders=orders,
            take_orders=bool(parsed.get("take_orders", True)),
            raw=parsed,
            station_capabilities=station_caps,
        )

    # ------------------------------------------------------------------ commands（D2 同级指令）
    def poll_commands(self, *, limit: int = 20) -> list[dict[str, Any]]:
        """拉取本站未过期的云端控制指令（start_print / flip_confirm / flip_skip 等）。

        兼容旧服务端/旧测试桩：404/405 或网络错误时返回空列表，不阻断主循环。
        """
        query = urllib.parse.urlencode(
            {"client_id": self.config.station_id, "limit": max(1, int(limit))}
        )
        url = self._url("/api/station/commands") + "?" + query
        try:
            response = self.transport.request(
                "GET", url, headers=self._headers(json_body=False), body=None
            )
        except CloudError:
            return []
        if not 200 <= response.status < 300:
            return []
        try:
            parsed = _json_object(response.body, context="拉取指令")
        except CloudError:
            return []
        if not parsed.get("success"):
            return []
        raw_cmds = parsed.get("commands")
        if not isinstance(raw_cmds, list):
            return []
        return [dict(item) for item in raw_cmds if isinstance(item, Mapping)]

    def ack_command(self, cmd_id: str, *, ok: bool, message: str = "") -> bool:
        """回执云端控制指令执行结果；失败只返回 False 不抛异常。"""
        cid = str(cmd_id or "").strip()
        if not cid:
            return False
        body = json.dumps(
            {
                "station_id": self.config.station_id,
                "cmd_id": cid,
                "ok": bool(ok),
                "message": str(message or "")[:200],
            },
            ensure_ascii=False,
        ).encode("utf-8")
        try:
            response = self.transport.request(
                "POST",
                self._url("/api/station/command_ack"),
                headers=self._headers(json_body=True),
                body=body,
            )
        except CloudError:
            return False
        if not 200 <= response.status < 300:
            return False
        try:
            parsed = _json_object(response.body, context="指令回执")
        except CloudError:
            return False
        return bool(parsed.get("success"))

    # ------------------------------------------------------------------ download
    def resolve_download_url(self, url: str) -> str:
        """把任务里的 download_url 归一为绝对地址，并限定在本云端主机。

        ``make_download_url`` 生成的地址自带一小时内有效的签名 ``t=``；因此：
        - 日志/错误里绝不回显完整 URL（可能带签名）；
        - 只接受 http(s) 且 scheme+host+port 与 api_url 相同的地址，杜绝任务里
          塞一个第三方地址让站点下载/访问内网。
        """
        raw = str(url or "").strip()
        if not raw:
            raise CloudError("任务缺少 download_url", retryable=False)
        if raw.startswith("/") and not raw.startswith("//"):
            raw = self.base_url + raw
        parts = urllib.parse.urlsplit(raw)
        base = urllib.parse.urlsplit(self.config.api_url)
        try:
            same_origin = (
                parts.scheme in ("http", "https")
                and bool(parts.hostname)
                and parts.hostname.lower() == (base.hostname or "").lower()
                and _effective_port(parts) == _effective_port(base)
            )
        except ValueError:
            same_origin = False
        if not same_origin:
            raise CloudError("下载地址不是配置的云端主机，拒绝下载", retryable=False)
        return raw

    def download_bytes(self, url: str, *, max_bytes: int = MAX_DOWNLOAD_BYTES) -> bytes:
        """下载任务源文件（GET；签名已在 URL 里，不额外带设备 token）。"""
        resolved = self.resolve_download_url(url)
        headers = {
            "Accept": "application/octet-stream, */*",
            "User-Agent": self._headers(json_body=False)["User-Agent"],
        }
        response = self._download_transport.request(
            "GET", resolved, headers=headers, body=None
        )
        if not 200 <= response.status < 300:
            raise _error_from(response.status, response.body, context="下载文件")
        body = response.body if response.body is not None else b""
        if not body:
            raise CloudError("下载文件为空", retryable=False)
        if len(body) > int(max_bytes):
            raise CloudError(
                "下载文件超过上限（%d 字节 > %d）" % (len(body), int(max_bytes)),
                retryable=False,
            )
        return body

    # ------------------------------------------------------------------ 回报
    def _post_event(self, message: P.Message) -> None:
        P.validate_message(message, require_station_id=True)
        body = P.encode(message).encode("utf-8")
        response = self.transport.request(
            "POST",
            self._url(self.config.event_path),
            headers=self._headers(json_body=True),
            body=body,
        )
        if not 200 <= response.status < 300:
            raise _error_from(response.status, response.body, context="事件回报")
        parsed = _json_object(response.body, context="事件回报")
        if parsed.get("success") is False:
            code = str(parsed.get("code") or "")
            raise CloudError(
                "事件回报被拒：%s %s" % (code, parsed.get("message") or ""),
                status=response.status,
                code=code,
                retryable=False,
            )

    def report(self, message: P.Message) -> ReportOutcome:
        """先尝试直发；失败则把同一 event_id 落 outbox（不覆盖、不重复入队）。"""
        try:
            self._post_event(message)
            return ReportOutcome(sent=True, queued=False)
        except (CloudError, LedgerError) as exc:
            delay = P.HTTP_RETRY.delay(1)
            queued = False
            try:
                queued = self.ledger.enqueue_outbox(
                    message,
                    next_attempt_at=time.time() + (delay or 0.0),
                )
            except LedgerError as ledger_exc:
                return ReportOutcome(
                    sent=False,
                    queued=False,
                    error="%s；入队失败：%s" % (exc, ledger_exc),
                )
            return ReportOutcome(sent=False, queued=queued, error=str(exc))

    def send_now(self, message: P.Message) -> None:
        """直发一次、不落 outbox（用于 keepalive / 状态心跳这类周期短消息）。

        失败由调用方决定是否只记日志；绝不能因为保活失败就阻断打印或污染 outbox
        里的业务事件顺序。
        """
        self._post_event(message)

    # ------------------------------------------------------------------ outbox
    def flush_outbox(
        self,
        *,
        limit: int = 100,
        force: bool = False,
    ) -> FlushResult:
        """按 seq 严格 FIFO 补发；遇到网络失败立即停手，保持事件顺序。

        ``force=True`` 忽略 ``next_attempt_at``（启动/测试恢复时用），但仍然
        从最老的未发送事件开始，不会跳过队首。
        """
        sent = 0
        failed = 0
        last_error = ""
        next_wait: float | None = None
        entries: Sequence[OutboxEntry] = self.ledger.pending_outbox(limit=max(1, limit))
        now = time.time()
        for entry in entries:
            if not force and entry.next_attempt_at > now:
                wait = entry.next_attempt_at - now
                next_wait = wait if next_wait is None else min(next_wait, wait)
                break
            try:
                message = P.decode_message(entry.payload)
                self._post_event(message)
            except (CloudError, P.ProtocolError, LedgerError) as exc:
                failed += 1
                last_error = str(exc)
                attempts = entry.attempts + 1
                if attempts > int(P.HTTP_RETRY.max_retries or 0):
                    delay = float(P.PULL_BACKOFF.max_delay or 180.0)
                else:
                    delay = float(P.HTTP_RETRY.delay(attempts) or 1.0)
                self.ledger.mark_outbox_attempt(
                    entry.event_id, last_error, time.time() + delay
                )
                next_wait = delay
                break
            else:
                self.ledger.mark_outbox_sent(entry.event_id)
                sent += 1
        return FlushResult(
            sent=sent,
            failed=failed,
            pending=self.ledger.outbox_pending_count(),
            next_wait=next_wait,
            last_error=last_error,
        )

    def close(self) -> None:
        if self._owns_transport:
            try:
                self.transport.close()
            except Exception:
                pass
            if self._download_transport is not self.transport:
                try:
                    self._download_transport.close()
                except Exception:
                    pass
