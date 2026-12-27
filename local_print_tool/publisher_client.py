# -*- coding: utf-8 -*-
"""云端「提交订单」HTTP 客户端（本地打印工具 → /api/publisher/*）。

纯 HTTP，不依赖 Qt / 不碰全局配置：身份由调用方传入（api_url / 设备 token / client_id）。
鉴权口径与 `cloud_client.auth_headers()` 一致：X-Printer-Token + X-Client-Id。
所有响应都要求 `success:true`，否则抛 `PublisherError(code, message, status)`，
由 UI 映射成中文文案（见 publisher_dialog 的 ERROR_TEXT）。
"""
from __future__ import annotations

import hashlib
import json
import os

import requests


class PublisherError(Exception):
    """publisher 接口失败（HTTP 非 2xx 或 success=false）。"""

    def __init__(self, message, code="", status=0):
        super().__init__(message)
        self.message = message
        self.code = code or ""
        self.status = int(status or 0)


def auth_headers(token, client_id):
    return {"X-Printer-Token": str(token or ""), "X-Client-Id": str(client_id or "")}


def md5_file(path, chunk=1 << 20):
    h = hashlib.md5()
    with open(path, "rb") as fh:
        while True:
            buf = fh.read(chunk)
            if not buf:
                break
            h.update(buf)
    return h.hexdigest()


class PublisherClient:
    """一个 API 基址 + 一台设备的薄客户端（线程安全：无共享可变状态）。"""

    def __init__(self, api_url, token, client_id, timeout=20):
        self.api_url = (api_url or "").rstrip("/")
        self.token = token or ""
        self.client_id = client_id or ""
        self.timeout = timeout
        self.clock_offset = 0          # server_ts - local time（P4：展示/倒计时用）

    # ---------- 基础 ----------
    def _headers(self):
        return auth_headers(self.token, self.client_id)

    def _url(self, path):
        return f"{self.api_url}{path}"

    def _handle(self, resp):
        try:
            body = resp.json()
        except Exception:
            body = {}
        if not isinstance(body, dict):
            body = {}
        if resp.ok and body.get("success"):
            ts = body.get("server_ts")
            if isinstance(ts, (int, float)) and ts > 0:
                import time
                self.clock_offset = int(ts) - int(time.time())
            return body
        code = str(body.get("code") or "")
        message = str(body.get("message") or f"服务器返回 {resp.status_code}")
        raise PublisherError(message, code=code, status=resp.status_code)

    def _wrap_network(self, fn, *a, **kw):
        try:
            return fn(*a, **kw)
        except requests.Timeout:
            raise PublisherError("请求超时，请检查网络后重试", code="NETWORK_TIMEOUT")
        except requests.RequestException as e:
            raise PublisherError(f"网络错误：{e}", code="NETWORK_ERROR")

    def now_ts(self):
        """按服务器时钟校准后的「现在」（epoch 秒）。"""
        import time
        return int(time.time()) + int(self.clock_offset or 0)

    # ---------- 接口 ----------
    def get_time(self):
        resp = self._wrap_network(requests.get, self._url("/api/publisher/time"),
                                  headers=self._headers(), timeout=self.timeout)
        return self._handle(resp)

    def claiming_devices(self):
        # 公开接口（无需设备 token），失败时由调用方退回缓存
        resp = self._wrap_network(requests.get, self._url("/api/claiming_devices"),
                                  timeout=self.timeout)
        return self._handle(resp)

    def pricing(self):
        """云端定价与附加服务配置（与移动端 /api/pricing 同源）。"""
        resp = self._wrap_network(requests.get, self._url("/api/pricing"),
                                  timeout=self.timeout)
        return self._handle(resp)

    def devices(self):
        """管理视角的设备列表（含本机绑定所有者；publisher 对话框用它显示归属）。"""
        resp = self._wrap_network(requests.get, self._url("/api/printer/devices"),
                                  headers=self._headers(), timeout=self.timeout)
        return self._handle(resp)

    def upload(self, path, file_name=None, retention_hours=0, target_client_id=""):
        name = file_name or os.path.basename(path)
        form = {"retention_hours": str(int(retention_hours or 0))}
        if target_client_id:
            form["target_client_id"] = target_client_id
        with open(path, "rb") as fh:
            files = {"file": (name, fh, "application/octet-stream")}
            resp = self._wrap_network(
                requests.post, self._url("/api/publisher/upload"),
                headers=self._headers(), data=form, files=files,
                timeout=max(self.timeout, 120),
            )
        return self._handle(resp)

    def create_order(self, payload):
        resp = self._wrap_network(
            requests.post, self._url("/api/publisher/orders"),
            headers=self._headers(), json=payload, timeout=self.timeout,
        )
        return self._handle(resp)

    def list_orders(self, ids=None, client_request_id=""):
        params = {}
        if ids:
            params["ids"] = ",".join(str(int(i)) for i in ids)
        if client_request_id:
            params["client_request_id"] = str(client_request_id)
        resp = self._wrap_network(requests.get, self._url("/api/publisher/orders"),
                                  headers=self._headers(), params=params,
                                  timeout=self.timeout)
        return self._handle(resp)

    def cancel(self, order_id):
        resp = self._wrap_network(requests.post, self._url("/api/publisher/cancel"),
                                  headers=self._headers(), json={"order_id": int(order_id)},
                                  timeout=self.timeout)
        return self._handle(resp)
