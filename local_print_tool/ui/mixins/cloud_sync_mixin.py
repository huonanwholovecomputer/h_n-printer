# -*- coding: utf-8 -*-
"""MainWindow · 云端同步 Mixin（G9a）：云端连接与设置 / 本地订单缩略图 / 云端任务处理 / 暂停接单时间段。

2026-12-22 单文件巨石拆分：自 gui.py MainWindow 纯搬运（方法体零改动）。
依赖契约：只依赖 self（MainWindow 实例状态）与 gui.py 模块级名字（经 _GUI.<name> 动态读取）。
"""
from __future__ import annotations

import copy
import os
import queue
import tempfile
import threading
from datetime import datetime
from PySide6.QtCore import QUrl
from PySide6.QtWidgets import QDialog

import sys as _sys
_GUI = _sys.modules.get("gui")
if _GUI is None or not hasattr(_GUI, "APP_VERSION"):
    _GUI = _sys.modules.get("__main__")
if _GUI is None or not hasattr(_GUI, "APP_VERSION"):
    class _GuiProxy:
        """gui 模块尚未注册进 sys.modules 时延迟解析。"""
        def __getattr__(self, name):
            mod = _sys.modules.get("gui") or _sys.modules.get("__main__")
            return getattr(mod, name)
    _GUI = _GuiProxy()

class CloudSyncMixin:
    """云端连接与设置 / 本地订单缩略图 / 云端任务处理 / 暂停接单时间段。"""

    # ---- 云端连接 ----

    def _local_client_id(self) -> str:
        """本机 client_id（**离线也要有值**）：用来给上报的订单写「接单设备」。

        云端已连上 ⇒ 直接用 CloudClient 的（与连接时上报后端的是同一个）；
        未启用云端 / 断网 ⇒ 回落到同一个持久化 ID（`_get_persistent_client_id()` 与
        CloudClient 内部算法同源：`%APPDATA%\\HN打印工具\\.client_id`，升级不变）。
        """
        try:
            cid = getattr(self._cloud_client, "client_id", "") if self._cloud_client else ""
        except Exception:
            cid = ""
        if cid:
            return str(cid)
        try:
            return _GUI._get_persistent_client_id()
        except Exception as e:  # 磁盘不可写等极端情况：宁可空着，也别让上报整体失败
            _GUI.logger.warning(f"client_id 取值失败: {e}")
            return ""


    def _init_cloud_client(self):
        """初始化云打印客户端（根据配置决定是否自动连接）。

        本地订单库（OfflineSync / SQLite）始终初始化——即便未启用云端，本地打印订单一律写入
        本地订单库（供「本地订单统计」读取）。CloudClient 仅在启用云端功能时才创建。
        """
        # 初始化本地订单库（离线/本地模式订单都写这里，供本地订单统计）
        self._offline_sync = _GUI.OfflineSync()
        # 离线库补报同样要带本机 client_id（后端据此写「接单设备」，
        # 见 mobile_apps/printer-backend/app.py:9478/9572）
        try:
            self._offline_sync.client_id = self._local_client_id()
        except Exception:
            pass
        # 2026-11-06：本地订单库一变就让界面跟上（角标 / 文件菜单项 / 离线订单窗）。
        # 后台同步线程与连线同步线程都在非 GUI 线程里写库，这里只 emit 信号，由 Qt 排队回主线程。
        # 注意：必须注册在下面的 `if not self._config.cloud_enabled:` 之前 —— 本地模式下
        # 落在离线库的单同样要立刻反映到角标上。
        try:
            self._offlineStateChanged.connect(self._on_offline_state_changed)
            self._offline_sync.set_change_callback(self._offlineStateChanged.emit)
        except Exception:
            _GUI.logger.debug("注册离线订单变更回调失败", exc_info=True)
        # S1-09：启动即刷一次「📴 离线未同步」角标（上次运行遗留的未同步单要立刻看得见）
        self._refresh_offline_badge()

        if not self._config.cloud_enabled:
            _GUI.logger.info("云端功能未启用：以本地订单模式运行（CloudClient 不创建）")
            self._cloud_client = None
            self._cloud_task_window = None
            return

        # 持久化唯一 ID：同机多实例共用 hostname 会冲突，追加随机后缀并落盘
        client_id = _GUI._get_persistent_client_id()

        # 地址体检（2026-12-02 现场）：配置被重置成模板值时，CloudClient 会对着
        # `your-server.com` 反复 SSL 报错、永不成功。这里直接不连，并说清楚原因 ——
        # 本地/离线打印照常，改好地址保存后自动重连。
        try:
            import printer_config as _pc
            _api = _pc.normalize_cloud_api_url(self._config.cloud_api_url)
            _ws = _pc.normalize_cloud_ws_url(self._config.cloud_ws_url, _api)
            _problem = _pc.cloud_url_problem(_api)
        except Exception:
            _api, _ws, _problem = self._config.cloud_api_url, self._config.cloud_ws_url, ""
        if _problem:
            _GUI.logger.warning(f"⚠ 云端已启用，但地址不可用：{_problem}；本次以本地订单模式运行（不连接云端）")
            self._cloud_client = None
            self._cloud_task_window = None
            return
        self._config.cloud_api_url = _api
        self._config.cloud_ws_url = _ws

        self._cloud_client = _GUI.CloudClient(
            api_url=self._config.cloud_api_url,
            ws_url=self._config.cloud_ws_url,
            token=self._config.cloud_token,
            client_id=client_id,
            device_token=self._config.cloud_device_token,
            parent=self,
            default_task_options=self._config.default_task_options or {},
        )

        # 连接信号
        self._cloud_client.task_received.connect(self._on_cloud_task_received)
        self._cloud_client.task_updated.connect(self._on_cloud_task_updated)
        self._cloud_client.connection_changed.connect(self._on_cloud_connection_changed)
        self._cloud_client.status_message.connect(self._on_cloud_status_message)
        self._cloud_client.auth_failed.connect(self._on_cloud_auth_failed)
        self._cloud_client.order_canceled.connect(self._on_cloud_order_canceled)
        self._cloud_client.start_print.connect(self._on_cloud_start_print)
        # 接单状态（2026-11）：后端推送 → 本机是否接管/接管者是谁；后台线程 → 主线程 UI
        self._cloud_client.printer_state.connect(self._on_cloud_printer_state)
        # 云端字体库（P1）：别的设备刚上传了本机在等的字体 → 状态栏说一声 + 失效清单缓存
        self._cloud_client.font_available.connect(self._on_cloud_font_available)
        # 移动端远程切换「🖐 攒批模式」（2026-10）：云端下发 → 主线程校验忙闲后再执行
        self._cloud_client.stack_mode_requested.connect(self._on_remote_stack_mode)
        # 云端**离线期望**补发（2026-11 需求 2）：reason=offline_intent，先比对本地再决定切不切
        self._cloud_client.stack_intent_requested.connect(self._on_remote_stack_intent)
        # S1-01：本机专用 token 自签成功 / 被判失效 → 持久化或清除
        self._cloud_client.token_issued.connect(self._on_cloud_token_issued)
        self._cloud_client.token_invalid.connect(self._on_cloud_token_invalid)
        # 接单配置：本机是否启用接单（仅接管者可接收订单；连上后自动向后端续接单）
        self._cloud_client.take_orders = bool(self._config.cloud_take_orders)
        # 2026-12：先把暂停/转换模式写入客户端（connect query 直接带 accept_orders/convert_worker，
        # 消灭「刚连上还没上报暂停，积压单被瞬间推下来」的启动竞态）。
        try:
            self._sync_cloud_mode(report=False, log_transition=False)
        except Exception as e:  # noqa: BLE001
            _GUI.logger.debug(f"初始化云端模式失败（使用默认值）: {e}")

        # 连线后后台同步的信号 → 回主线程（日志写入 / 归属下拉刷新 / 标签页显示刷新）
        self._cloudConnSyncLog.connect(self._log)
        self._ownerComboRefreshed.connect(self._on_owner_combo_refreshed)
        self._tabDisplayRefresh.connect(self._on_refresh_tab_display_safe)
        self._pricingSynced.connect(self._on_pricing_synced)

        # 初始化云端任务列表窗口（非模态，复用）
        self._cloud_task_window = _GUI.CloudTaskListWindow(self)
        self._cloud_task_window.order_accepted.connect(self._on_cloud_order_accepted)
        self._cloud_task_window.order_rejected.connect(self._on_cloud_order_rejected)

        # 如果配置了 token 且启用了云端，自动连接
        if self._config.cloud_enabled and self._config.cloud_token:
            self._cloud_client.start()
            self._update_cloud_status()

        # 启动后同步打印价格：云端模式读 /api/pricing，本地模式读收支统计本地配置。
        # 价格统一在「收支统计 → 设置」维护，主界面不再提供价格编辑入口。
        # 启动后后台同步打印价格（避免主线程 8s 网络超时冻结界面，阻塞云端信号处理）
        _GUI.QTimer.singleShot(800, lambda: threading.Thread(
            target=self._sync_pricing, kwargs={"from_thread": True}, daemon=True).start())

        # 初始化离线同步引擎，启动后台定时同步（仅云端模式下自动把本地库订单定时上报；
        # 本地模式不启动——否则残留的旧云端 token 会把本地订单纯本地订单静默上传到旧云端）
        if self._config.cloud_enabled and self._config.cloud_token:
            self._offline_sync.start_background_sync(
                server_url=self._config.cloud_api_url,
                # S1-01：本机 token 优先（尚未签出来时就是全局 token）
                token=self._cloud_client.auth_token if self._cloud_client else self._config.cloud_token,
                interval=60,
            )
        else:
            _GUI.logger.info("云端功能未启用或未配置令牌：不启动后台订单同步")

    def _ensure_stats_server(self):
        """按当前配置拿到（必要时启动）本地收支清算服务。

        抽出来给两条路共用：人手打开页面（`_on_open_finance`），以及智能助手 op
        `cloud.order_owner` 需要借用同一个代理 + 财务密码门。
        """
        finance_mode = "cloud" if self._config.cloud_enabled else "local"
        # 2026-11：本机设备信息注入 stats_server，供收支清算「授权」页展示本设备/绑定所有者
        import socket as _socket
        device_name = _socket.gethostname()[:64]
        client_id = self._cloud_client.client_id if self._cloud_client else _GUI._get_persistent_client_id()
        take_orders = bool(self._config.cloud_take_orders)
        # 如果已启动则直接复用，否则先启动
        if self._stats_server is None:
            self._stats_server = _GUI.StatsServer(
                api_url=self._config.cloud_api_url,
                token=(self._cloud_client.auth_token if self._cloud_client
                       else self._config.cloud_token),
                finance_mode=finance_mode,
                device_name=device_name,
                client_id=client_id,
                take_orders=take_orders,
            )
            self._stats_server.start_in_thread()
        else:
            # 已启动但配置可能已变更（如云端设置对话框保存后），同步一次代理目标与模式
            self._stats_server.update_config(
                self._config.cloud_api_url,
                self._cloud_client.auth_token if self._cloud_client else self._config.cloud_token)
            if self._config.cloud_enabled:
                self._stats_server.finance_mode = "cloud"
            else:
                self._stats_server.finance_mode = "local"
        return self._stats_server

    def _on_open_finance(self, tab: str = ""):
        """打开收支清算页面：云端模式与本地模式共用同一个 settlement.html，
        由 stats_server 注入 finance_mode 决定数据/配置的存储来源。
        本地模式（cloud_enabled=False）：配置/数据存本地 print_data.json。
        云端模式：存云端 finance/config；加载时若本地+云端都有真实数据则弹「合并」同步询问。
        tab 可选：'settings' 深链到「设置」标签（无成员引导用）。"""
        finance_mode = "cloud" if self._config.cloud_enabled else "local"
        self._ensure_stats_server()

        # S2-10 ①：启动令牌**不再进地址栏**（它会留在浏览器历史/截图/Referer 里）。
        # 每次打开向 StatsServer 要一个**一次性 nonce**（短 TTL + 用过即废，重放 403）；
        # 真实启动令牌由服务端注入 HTML，页面后续请求一律用 X-Launch-Token 请求头。
        # mode/tab 等其余参数照旧（深链与本地/云端模式判定不受影响）。
        nonce = self._stats_server.issue_nonce()
        url = (f"{self._stats_server.url}/settlement.html"
               f"?nonce={nonce}&mode={finance_mode}")
        if isinstance(tab, str) and tab in ("settings", "auth"):
            url += f"&tab={tab}"
        mode_txt = "云端收支清算" if finance_mode == "cloud" else "本地收支清算"
        _GUI.logger.info(f"打开{mode_txt}页面: {self._stats_server.url}")
        _GUI.QDesktopServices.openUrl(QUrl(url))

    def _open_settings(self):
        """选项 → 设置…：所有设置统一进一个独立窗口（参考 Windows 设置布局）。"""
        try:
            win = _GUI.SettingsWindow(self)
            win.exec()
        except Exception:
            _GUI.logger.exception("打开设置窗口失败")
            _GUI.QMessageBox.warning(self, "设置", "打开设置窗口失败，详见日志。")

    def _on_cloud_settings(self):
        """打开「设置 → 云端连接」。

        父窗口的选择有讲究（4.6.0 后台常驻后才露出这个坑）：
          主窗口正常显示  → 设置窗以主窗口为所属窗，模态把主窗口一起锁住，
                            关掉设置就回到主窗口，最符合预期。
          主窗口在托盘里 / 最小化 → 设置窗做成独立窗口（parent=None）。父=self 而 self 不可见时，
                            模态框是"隐藏窗口的所属窗"：Windows 不给它任务栏按钮，主窗口又不出来，
                            万一抢不到前台，就成了一个看不见、却能拦住整个程序的模态框
                            （模态期间托盘菜单也点不动，用户只能杀进程）。独立窗口自带任务栏
                            按钮，一定找得回来；也不必为了改个 token 把整个主窗口弹起来。
        选择逻辑收在 SettingsWindow.__init__（与「选项 → 设置…」共用同一套）。
        """
        try:
            win = _GUI.SettingsWindow(self)
            win.open_page("cloud")
            win.exec()
        except Exception:
            _GUI.logger.exception("打开设置窗口（云端连接）失败")
            _GUI.QMessageBox.warning(self, "云端连接", "打开设置窗口失败，详见日志。")

    def _open_publisher_dialog(self):
        """「☁ 云端下单工作台…」：优先带入当前选中文件（未选则带入当前标签页全部未提交文件）。"""
        if not self._config.cloud_enabled or not self._cloud_client:
            _GUI.QMessageBox.information(
                self, "云端下单工作台",
                    "云端未连接：请先在 文件 → 云端… 启用并连接服务器。")
            return
        try:
            from publisher_dialog import PublisherDialog
            from publisher_store import PublisherStore

            if getattr(self, "_publisher_store", None) is None:
                self._publisher_store = PublisherStore()
            picked = []
            try:
                picked = [j for j in (self._selected_jobs() or []) if not getattr(j, "task_id", 0)]
            except Exception:
                picked = []
            source_jobs = picked if picked else list(self._tab_jobs(self._current_tab))
            initial = []
            for job in source_jobs:
                if getattr(job, "task_id", 0):
                    continue            # 云端任务不入提交列表（它已经在云端）
                path = getattr(job, "file_path", "") or ""
                if not path or not os.path.exists(path):
                    continue
                initial.append({
                    "path": path,
                    "file": getattr(job, "display_name", "") or os.path.basename(path),
                    "page_count": int(getattr(job, "page_count", 0) or 0),
                    "copies": int(getattr(job, "copies", 1) or 1),
                    "duplex": getattr(job, "duplex", "on") or "on",
                    "page_range": getattr(job, "page_range", "") or "",
                    "simplex_pages": getattr(job, "simplex_pages", "") or "",
                    "blank_tail_exclude": 1 if getattr(job, "blank_tail_exclude", 0) else 0,
                    "image_orientation": getattr(job, "image_orientation", "auto") or "auto",
                })
            dlg = PublisherDialog(self, self._config, self._cloud_client.client_id,
                                  self._publisher_store, initial)
            dlg.exec()
        except Exception:
            _GUI.logger.exception("打开云端下单工作台失败")
            _GUI.QMessageBox.warning(self, "云端下单工作台", "打开工作台失败，详见日志。")

    def _apply_cloud_settings(self, page) -> bool:
        """把「云端连接」页的值写回配置并重连（原 _on_cloud_settings 的保存体）。

        返回 True = 已保存（设置窗口据此清掉脏标记）；False = 没保存（例如用户取消了
        「关闭云端」的确认，配置已回滚），窗口会保留改动。
        """
        try:
            old_enabled = bool(self._config.cloud_enabled)
            old_token = self._config.cloud_token
            enabled = bool(page.cloud_switch.isChecked())
            # 2026-12-02 现场：配置被截断退回出厂默认后，API 地址就是模板占位值
            # your-server.com，云端对着一个不存在的域名反复重连（SSL 自签证书报错），
            # 界面上却只显示「已保存」。能在这里拦住，就别再让它落盘。
            import printer_config as _pc
            api_url = _pc.normalize_cloud_api_url(page.api_input.text())
            ws_url = _pc.normalize_cloud_ws_url(page.ws_input.text(), api_url)
            problem = _pc.cloud_url_problem(api_url)
            if enabled and problem:
                _GUI.QMessageBox.warning(self, "云端地址不可用", problem + "\n\n本次没有保存任何改动。")
                return False
            if enabled and not ws_url:
                _GUI.QMessageBox.warning(
                    self, "云端地址不可用",
                    "WebSocket 地址为空，且无法由 API 地址推导 —— 云端连接会一直失败。\n\n"
                    "请填 wss://hn-space.cn 这种地址，或把 API 地址填好后留空这里（自动推导）。")
                return False
            # 关闭云端的确认/冲刷/清缓存必须发生在任何字段赋值与落盘之前：
            # 否则用户点「否」时 token/设备 token/地址/字体开关/排程已经被改写并写进磁盘，
            # 只把 cloud_enabled 翻回去并不等于「未做任何改动」。
            if old_enabled and not enabled:
                if not self._confirm_cloud_off_and_wipe():
                    self._log("❌ 已取消「关闭云端」：云端保持开启，未做任何改动")
                    return False
            # 规范后的地址回填到输入框（补 https://、去掉 ws 写成 https、空值自动推导），
            # 让用户看得见"实际要连哪个地址"。
            if page.api_input.text().strip() != api_url or page.ws_input.text().strip() != ws_url:
                page.api_input.setText(api_url)
                page.ws_input.setText(ws_url)
            self._config.cloud_api_url = api_url
            self._config.cloud_ws_url = ws_url
            self._config.cloud_token = page.token_input.text().strip()
            # S1-01：换了全局 token ⇒ 旧的本机专用 token 不再可信，清掉并按新 token 重新自签
            if self._config.cloud_token != old_token:
                self._config.cloud_device_token = ""
            self._config.cloud_enabled = enabled
            if problem:
                # 云端关着：地址可以留着空/占位，但要留一句话，免得下次启用时又踩同一个坑
                self._log(f"ℹ 云端已关闭，地址仍是空/占位值（{problem}）—— 启用云端前必须先填真实地址")
            self._config.cloud_font_auto_upload = bool(
                getattr(page, "font_auto_upload", None) is not None
                and page.font_auto_upload.isChecked())
            self._config.cloud_font_auto_install = bool(
                getattr(page, "font_auto_install", None) is not None
                and page.font_auto_install.isChecked())
            _cw = getattr(page, "convert_worker_switch", None)
            self._config.cloud_convert_worker = (
                bool(_cw.isChecked()) if _cw is not None
                else bool(getattr(self._config, "cloud_convert_worker", True)))
            if getattr(page, "order_schedule", None) is not None:
                self._config.cloud_order_schedule = _GUI._order_schedule.normalize_schedule_for_save(
                    page.order_schedule)

            # 立刻写入磁盘，防止程序崩溃丢失
            try:
                self._save_config(sync_ui=False)
            except Exception as e:
                _GUI.logger.warning(f"保存云端配置失败: {e}")

            # 开关状态发生变化 → 云端 UI 与机制差异巨大，需重启应用重新装配界面
            if old_enabled != self._config.cloud_enabled:
                if not self._config.cloud_enabled:
                    # 关闭云端的确认/清理已在写任何配置字段之前完成（见上方）。
                    pass
                if self._cloud_client:
                    self._cloud_client.stop()
                self._restart_for_cloud_switch(self._config.cloud_enabled)
                try:
                    refresh_page = getattr(page, "refresh_after_apply", None)
                    if callable(refresh_page):
                        refresh_page()
                except Exception:
                    _GUI.logger.debug("刷新云端设置页状态失败（忽略）", exc_info=True)
                return True

            # 开关未变化：仅更新连接（用户可能只是改了地址/token）
            if self._config.cloud_enabled:
                if self._cloud_client:
                    self._cloud_client.stop()
                    self._cloud_client.api_url = self._config.cloud_api_url
                    self._cloud_client.ws_url = self._config.cloud_ws_url
                    self._cloud_client.token = self._config.cloud_token
                    self._cloud_client.device_token = self._config.cloud_device_token
                    self._cloud_client.start()
                self._update_cloud_status()
            else:
                if self._cloud_client:
                    self._cloud_client.stop()
                self._update_cloud_status()

            # D5 修复：后台离线同步线程的目标也要跟着换 —— 旧写法把 server_url/token 焊进
            # 闭包、且「已在运行」直接 return ⇒ 用户在这里改完地址/token 后，本次运行内后台
            # 定时同步仍往**旧地址**上报。云端关闭时停掉线程，否则残留的旧 token 会把本地订单
            # 静默上传到旧云端（与 _init_cloud_client 里「本地模式不启动后台同步」同源）。
            if self._offline_sync:
                if self._config.cloud_enabled and self._config.cloud_token:
                    self._offline_sync.start_background_sync(
                        server_url=self._config.cloud_api_url,
                        token=(self._cloud_client.auth_token if self._cloud_client
                               else self._config.cloud_token),
                        interval=60,
                    )
                else:
                    self._offline_sync.stop_background_sync()

            # 接单开关同步后端（多设备可同时启用，2026-12）：勾选 → 加入可接单设备列表
            new_take = (bool(page.take_orders_switch.isChecked())
                        and bool(page.cloud_switch.isChecked()))
            if self._config.cloud_enabled and self._config.cloud_token and self._cloud_client:
                if new_take and not self._config.cloud_take_orders:
                    ok, msg, _extra = self._cloud_client.claim_printer()
                    if not ok:
                        _GUI.QMessageBox.warning(self, "无法启用接单", msg)
                        new_take = False
                        page.take_orders_switch.setChecked(False)
                elif not new_take and self._config.cloud_take_orders:
                    self._cloud_client.release_printer()
            if self._config.cloud_take_orders != new_take:
                self._config.cloud_take_orders = new_take
                try:
                    self._save_config(sync_ui=False)
                except Exception as e:
                    _GUI.logger.warning(f"保存接单配置失败: {e}")
            # 2026-12：把暂停状态 / 转换开关同步进客户端并上报（勾选/取消启用接单、暂停时段、
            # 「允许后台转换」都可能改变本机对外模式）。
            try:
                self._sync_cloud_mode(report=True, log_transition=True)
            except Exception as e:  # noqa: BLE001
                _GUI.logger.debug(f"保存云端配置后同步模式失败: {e}")
            # 同步 stats_server（收支清算页代理）：若已启动，配置可能仍旧占位地址，
            # 不同步会导致代理请求打到不存在的占位域名 → SSLError（重启后才恢复）。
            if self._stats_server:
                self._stats_server.update_config(
                    self._config.cloud_api_url,
                    self._cloud_client.auth_token if self._cloud_client else self._config.cloud_token)
            self._log("☁ 云端配置已保存并写入磁盘"
                      + ("，正在连接..." if self._config.cloud_enabled else "，云端已关闭"))
            try:
                refresh_page = getattr(page, "refresh_after_apply", None)
                if callable(refresh_page):
                    refresh_page()
            except Exception:
                _GUI.logger.debug("刷新云端设置页状态失败（忽略）", exc_info=True)
            return True
        except Exception as e:
            _GUI.logger.exception("保存云端配置失败")
            _GUI.QMessageBox.warning(self, "云端连接", f"保存失败：{type(e).__name__}: {e}")
            return False

    def _restart_for_cloud_switch(self, enabled: bool):
        """云端总开关变化后：提示用户并重启应用，重新装配本地/云端 UI。"""
        from PySide6.QtWidgets import QMessageBox
        state_txt = "启用云端" if enabled else "关闭云端（切为本地模式）"
        reply = QMessageBox.question(
            self,
            "需要重启生效",
            f"{state_txt}需要重启应用才能生效。\n\n"
            "重启会关闭当前窗口，本轮所有未打印的任务不会被自动保存（请先确认无需打印）。\n\n"
            "是否立即重启？",
            QMessageBox.Yes | QMessageBox.No,
            QMessageBox.No,
        )
        if reply == QMessageBox.Yes:
            self._restart_app()
        else:
            # 不重启：配置已保存，下次启动生效。⚠ 必须说清"现在"是什么状态 —— 调用方在调
            # 本函数之前已经 `_cloud_client.stop()`，所以重启前本进程**不会**再连云端。
            # 旧文案只写「已保存，下次启动时生效（启用云端）」，读起来像"现在已经在连"。
            self._log(f"🔁 云端开关已保存：下次启动时「{state_txt}」生效。"
                      f"本次不重启 —— 重启前本进程不会连接云端（云端订单不会进来）")

    def _confirm_cloud_off_and_wipe(self) -> bool:
        """关闭云端前的确认与清理。返回 True 表示继续关闭（云端缓存数据已清空）。"""
        from PySide6.QtWidgets import QMessageBox
        reply = QMessageBox.question(
            self,
            "关闭云端功能",
            "关闭云端功能后，本机将清空云端缓存数据（成员名单、收支数据、已同步订单），转为纯本地模式。\n\n"
            "机器配置（打印机、价格、派送地点）会保留；未同步订单会先尝试上传云端。\n\n"
            "是否继续关闭？",
            QMessageBox.Yes | QMessageBox.No,
            QMessageBox.No,
        )
        if reply != QMessageBox.Yes:
            return False
        self._flush_pending_orders_before_cloud_off()
        self._wipe_cloud_cached_data()
        return True

    def _flush_pending_orders_before_cloud_off(self):
        """关闭云端前尽力冲刷未同步订单（不中断流程，仅记录日志）。
        此时云端仍连接：先处理待换号单（-L / 遗留 LOCAL-*），再上报其余待同步单。"""
        if not self._offline_sync:
            return
        # ① 待换号单 → 换正式号并上报（云端仍连接时才能换号）
        if self._cloud_client and self._cloud_client.is_connected():
            try:
                self._sync_local_orders_to_cloud()
            except Exception as e:
                self._log(f"⚠️ 关闭云端前换号同步失败: {e}")
        # ② 其余待同步单 → 直接上报
        pending = self._offline_sync.pending_count()
        if pending > 0:
            if self._cloud_client and self._cloud_client.api_url and self._cloud_client.auth_token:
                try:
                    n = self._offline_sync.sync_all_pending_orders(
                        server_url=self._cloud_client.api_url,
                        token=self._cloud_client.auth_token,
                    )
                    if n > 0:
                        self._log(f"📋 关闭云端前已上传 {n} 条未同步订单")
                except Exception as e:
                    self._log(f"⚠️ 关闭云端前同步失败: {e}")
        remain = self._offline_sync.count_unsynced()
        if remain > 0:
            self._log(f"⚠️ 仍有 {remain} 条未同步订单，将随云端缓存数据一并清空（云端不可达或上传失败）")

    # ── S1-09：离线未同步订单（状态栏角标 / 明细窗 / 手动重试）──

    def _refresh_offline_badge(self):
        """刷新「📴 离线未同步」状态栏角标 + 文件菜单入口（**本地 SQLite 计数，不走网络**）。

        两处同一判据「未同步数 > 0」：状态栏角标（带条数）负责"有事要你看"，文件菜单项负责
        "点开看明细 / 手动重试"。2026-10-23 用户要求菜单项**只在真有未同步单时出现** ——
        没有未同步单时它就是一行纯噪音；而角标一出现菜单项会跟着出现，入口不会丢。
        """
        action = getattr(self, "_offline_action", None)
        btn = getattr(self, "_offline_badge", None)
        n, rejected = 0, 0
        sync = getattr(self, "_offline_sync", None)
        if sync is not None:
            try:
                summary = sync.status_summary()
                n = int(summary.get("unsynced", 0) or 0)
                rejected = int(summary.get("rejected", 0) or 0)
            except Exception as e:
                _GUI.logger.debug(f"刷新离线角标失败: {e}")
                n, rejected = 0, 0
            # 🟡-E2：队列满丢单是「整张离线订单没了」，不能只留一行 logger。
            # take_queue_drop_note() 取走即清空 ⇒ 只讲一次，不会随角标每次刷新刷屏。
            try:
                _drop_note = sync.take_queue_drop_note() if hasattr(sync, "take_queue_drop_note") else ""
            except Exception:
                _drop_note = ""
            if _drop_note:
                self._log(_drop_note)
                try:
                    self.statusBar().showMessage("⚠ 离线队列已满：有离线订单被丢弃，请核对", 15000)
                except Exception:
                    pass
        if action is not None:
            action.setVisible(n > 0)
        if btn is None:
            return
        if n <= 0:
            btn.setVisible(False)
            btn.setText("")
            return
        text = f"📴 离线未同步 {n}"
        if rejected:
            text += f"（{rejected} 条拒收）"
        btn.setText(text)
        btn.setVisible(True)

    def _open_offline_orders_dialog(self):
        """打开「离线未同步订单」窗口（行来自本地离线库 synced=0）。"""
        dlg = getattr(self, "_offline_dialog", None)
        if dlg is None:
            dlg = _GUI.OfflineOrdersDialog(self)
            dlg.retry_requested.connect(self._retry_offline_orders)
            self._offline_dialog = dlg
        dlg.set_offline_sync(getattr(self, "_offline_sync", None))
        dlg.reload()
        dlg.show()
        dlg.raise_()
        dlg.activateWindow()

    def _reload_offline_dialog(self):
        dlg = getattr(self, "_offline_dialog", None)
        if dlg is not None and dlg.isVisible():
            dlg.reload()

    def _retry_offline_orders(self, order_number: str = ""):
        """手动重试离线未同步订单：清掉退避/拒收标记 → 立即同步一轮（网络在后台线程）。

        ⚠ 只做"立刻再试一次"，不改任何上报口径：成功后该行 synced=1，云端照常入账；
        失败则保持「⏳ 离线未同步」并继续按指数退避自动重试（永不放弃）。
        """
        sync = getattr(self, "_offline_sync", None)
        client = getattr(self, "_cloud_client", None)
        if sync is None:
            return
        api_url = getattr(client, "api_url", "") if client else ""
        # 统一用 auth_token（本机专用 token 换发后 client.token 可能是旧的全局 token，
        # 2026-11-04 现场 403 就是这么来的；取号路径 _acquire_order_number_and_upload_net 同样口径）
        token = (getattr(client, "auth_token", "") or getattr(client, "token", "")) if client else ""
        if not api_url or not token:
            self._log("⚠️ 云端未配置/未连接：离线订单暂时无法重试（恢复连接后会自动补报）")
            return
        try:
            n = sync.retry_now(order_number)
        except Exception as e:
            self._log(f"⚠️ 重置离线订单重试状态失败: {e}")
            return
        scope = order_number or "全部"
        self._log(f"🔄 手动重试离线未同步订单（{scope}）：重置 {n} 条，正在上传…")

        def _net():
            try:
                ok = sync.sync_all_pending_orders(server_url=api_url, token=token)
                self._cloudConnSyncLog.emit(f"📋 离线订单手动重试：本次上传成功 {ok} 条")
            except Exception as e:
                self._cloudConnSyncLog.emit(f"⚠️ 离线订单手动重试失败: {e}")

        threading.Thread(target=_net, daemon=True).start()
        # 网络结果回来后由 _offlineStateChanged 立刻刷新（这里先对齐一次，重置状态本身也要显示）
        _GUI.QTimer.singleShot(2500, self._after_offline_retry)

    def _on_offline_state_changed(self):
        """本地订单库变化（主线程槽）：把「📴 离线未同步」相关的显示全部对齐。

        触发来源：后台自动同步线程、连线后的同步线程、手动重试、落本地单、换号、清库。
        `OfflineSync` 只发信号（见 `set_change_callback`），真正的控件动作都在这里做。
        """
        try:
            self._refresh_offline_badge()
        except Exception:
            _GUI.logger.debug("刷新离线角标失败", exc_info=True)
        try:
            self._reload_offline_dialog()
        except Exception:
            _GUI.logger.debug("刷新离线订单窗失败", exc_info=True)
        # 标签页上的「📋 订单号」不在这里刷：换号路径自己会 emit `_tabDisplayRefresh`，
        # 而 `_refresh_tab_display()` 会重填备注编辑器等控件，后台同步顺手调它会把
        # 用户正在输入的备注/参数冲掉。

    def _after_offline_retry(self):
        self._refresh_offline_badge()
        self._reload_offline_dialog()

    def _wipe_cloud_cached_data(self):
        """关闭云端时清空本机云端缓存数据：
        成员名单、收支数据文件、openid 绑定、本地订单库、标签页归属与订单号。
        机器配置（打印机/价格/派送地点）与文件队列保留。"""
        _GUI.logger.info("开始清空云端缓存数据（关闭云端功能）")
        # 1. 成员名单（归属下拉回到「(无成员)」）
        self._config.admin_names = []
        # 1.5 本设备所有者缓存清空（转本地模式后不再使用云端绑定）
        self._config.cloud_owner_name = ""
        # 2. 标签页归属与订单号（保留文件队列与打印设置；订单号下次打印重新分配）
        for tab in self._config.tabs.values():
            tab.owner_name = ""
            for job in tab.jobs:
                job.order_number = ""
        try:
            self._save_config(sync_ui=False)
        except Exception as e:
            _GUI.logger.warning(f"保存配置失败: {e}")
        # 3. 本地订单库（已尽力冲刷；残留记录随清空移除）
        if self._offline_sync:
            self._offline_sync.clear_all()
        # 4. 收支数据文件 + openid 绑定文件
        try:
            _GUI.clear_local_data_files()
        except Exception as e:
            _GUI.logger.warning(f"删除收支数据文件失败: {e}")
        self._log("🧹 已清空本机云端缓存数据（成员名单/收支数据/本地订单库），下次启动以纯本地模式运行")

    def _restart_app(self):
        """重启当前应用（自动重新装配 UI）。

        用看门狗 cmd：等本进程完全退出（释放单实例互斥体）后再启动新实例，
        避免原 Popen+quit 的时序竞争——新实例启动时旧进程尚未退出，
        会被 single_instance.acquire 误判为"已在运行"而退出，
        表现为"云端开关确认后只关闭、不自动启动"。"""
        import sys as _sys
        import tempfile
        try:
            self._save_config()
            if self._stats_server:
                self._stats_server.stop()
            if self._cloud_client:
                self._cloud_client.stop()
            pid = os.getpid()
            python = _sys.executable
            args = [_sys.argv[0]] + list(_sys.argv[1:])
            launch = '"{}"'.format(python) + "".join(
                ' "{}"'.format(str(a).replace('"', '\\"')) for a in args)
            cmd_path = os.path.join(tempfile.gettempdir(), "hn_restart.cmd")
            lines = [
                "@echo off",
                "set n=0",
                ":wait",
                'tasklist /FI "PID eq {pid}" | findstr "{pid}" >nul'.format(pid=pid),
                "if errorlevel 1 goto start",
                "set /a n+=1",
                "if %n% gtr 120 goto start",
                "ping -n 2 127.0.0.1 >nul",
                "goto wait",
                ":start",
                'start "" {launch}'.format(launch=launch),
                "ping -n 2 127.0.0.1 >nul",
                'del "%~f0"',
            ]
            with open(cmd_path, "w", encoding="gbk", errors="replace") as f:
                f.write("\r\n".join(lines) + "\r\n")
            # 最小化窗口运行看门狗（SW_SHOWMINNOACTIVE=7），当前实例随后退出
            import ctypes
            ctypes.windll.shell32.ShellExecuteW(None, "open", cmd_path, None, None, 7)
        except Exception as e:
            _GUI.logger.warning(f"自动重启失败: {e}")
        # 本路径不走 closeEvent（直接 quit），托盘图标要自己收 —— 否则通知区留个点不开的残影。
        # 新实例起来后会另建一个托盘图标。
        try:
            if getattr(self, "_tray", None) is not None:
                self._tray.stop()
        except Exception:
            pass
        _GUI.QApplication.quit()

    def _toggle_cloud_connection(self):
        """状态栏按钮：切换云端连接。"""
        if not self._cloud_client:
            # 还没初始化 → 打开设置
            self._on_cloud_settings()
            return
        if self._cloud_client.is_connected():
            self._cloud_client.stop()
        else:
            if not self._config.cloud_token:
                # 没配置 token → 打开设置对话框
                self._on_cloud_settings()
                return
            self._cloud_client.start()
        self._update_cloud_status()

    def _update_cloud_status(self):
        """更新状态栏的云端状态指示器。"""
        connected = self._cloud_client and self._cloud_client.is_connected()
        if hasattr(self, "_cloud_status_indicator") and self._cloud_status_indicator:
            # 云端功能启用状态下才存在指示器/按钮（本地模式不创建）
            if connected:
                state = self._pause_state_now()
                if self._cloud_client and self._cloud_client.take_orders:
                    if state.paused:
                        # 2026-12：暂停接单（仅作转换）—— 琥珀色提示 + 预计恢复时间
                        when = state.until_text or "手动恢复"
                        self._cloud_status_indicator.setText(
                            f"🌙 仅转换（暂停接单 · {when} 恢复）")
                        self._cloud_status_indicator.setToolTip(
                            _GUI._order_schedule.describe_state(
                                getattr(self._config, "cloud_order_schedule", {}))
                            + "\n订单可提交并在云端排队；需要恢复请右键托盘图标。")
                        self._cloud_status_indicator.setObjectName("cloudStatusPaused")
                    else:
                        # 接单中（2026-12）：本机已启用接单，可接收云端订单
                        self._cloud_status_indicator.setText("☁ 接单中")
                        self._cloud_status_indicator.setToolTip("本机正在接收云端打印任务")
                        self._cloud_status_indicator.setObjectName("cloudStatusOn")
                else:
                    if not getattr(self._config, "cloud_convert_worker", True):
                        self._cloud_status_indicator.setText("☁ 已连接（未接单、未开转换）")
                        self._cloud_status_indicator.setObjectName("cloudStatusOff")
                    elif state.paused:
                        self._cloud_status_indicator.setText("🌙 仅转换（未接单 · 已暂停）")
                        self._cloud_status_indicator.setObjectName("cloudStatusPaused")
                    else:
                        self._cloud_status_indicator.setText("☁ 已连接（仅转换）")
                        self._cloud_status_indicator.setObjectName("cloudStatusConvert")
                self._cloud_status_btn.setText("断开云端")
            else:
                self._cloud_status_indicator.setText("☁ 未连接")
                self._cloud_status_indicator.setObjectName("cloudStatusOff")
                self._cloud_status_btn.setText("连接云端")
            self._cloud_status_indicator.style().unpolish(self._cloud_status_indicator)
            self._cloud_status_indicator.style().polish(self._cloud_status_indicator)
        # 收支清算入口：云端未连接时置灰（数据存云端，离线不可用）；
        # 本地模式下（未启用云端）始终可用（读本地订单库）。
        if hasattr(self, "_finance_action"):
            if self._config.cloud_enabled:
                self._finance_action.setEnabled(connected)
            else:
                self._finance_action.setEnabled(True)


    # ──────── 本地订单缩略图（2026-11-19：结算页"略缩图"不再只认云端 file_id）────────
    #
    # 背景：收支清算的订单明细里，点文件名看缩略图走的是 /api/local/file_preview/<file_id>，
    # 而**本地单**上报 /api/local_orders 时没有 file_id（后端那几行 order_files 是现建的），
    # 于是本机打的单永远点不出图。现在打印一结束（cached_pdf 已就绪）就在后台把**实际打印用的
    # 那份 PDF** 渲成 1024px 多页 WebP：云端单回传服务器（z 档 = 结算页放大那一档），本地单
    # 存在本机（order_thumbs.py），结算页分别走 /api/local/file_preview 与
    # /api/local/order_thumb/<订单号>?page=N。
    # 刻意放在后台线程：渲一页 Word 要 1~3 秒，绝不能让收尾回调卡在打印队列里。

    def _queue_order_thumb(self, job) -> None:
        """把一个已完成任务丢进缩略图渲染队列（去重、绝不影响打印主流程）。"""
        try:
            num = str(getattr(job, "order_number", "") or "").strip()
            name = str(getattr(job, "display_name", "") or "").strip()
            path = str(getattr(job, "file_path", "") or "")
            pdf = str(getattr(job, "cached_pdf", "") or "")
            fid = str(getattr(job, "file_id", "") or "").strip()
            if not name:
                name = os.path.basename(path)
            if not name or not (pdf or path) or not (num or fid):
                return
            # Markdown：回传缩略图时带上本任务实际生效的引擎，服务端按引擎隔离预览缓存
            _md_engine = ""
            if os.path.splitext(path)[1].lower() in (".md", ".markdown", ".mdown", ".mkd"):
                _md_engine = self._effective_md_engine(job)
            item = (num, name, path, pdf, fid, _md_engine)
            pending = getattr(self, "_thumb_pending", None)
            if pending is None:
                pending = set()
                self._thumb_pending = pending
            if item in pending:
                return
            pending.add(item)
            q = getattr(self, "_thumb_q", None)
            if q is None:
                q = queue.Queue()
                self._thumb_q = q
            q.put(item)
            t = getattr(self, "_thumb_thread", None)
            if t is None or not t.is_alive():
                t = threading.Thread(target=self._thumb_worker, name="hn-order-thumb", daemon=True)
                t.start()
                self._thumb_thread = t
        except Exception:  # noqa: BLE001  缩略图是锦上添花，任何异常都不许冒到打印流程
            pass

    def _thumb_worker(self) -> None:
        """后台消费渲染队列：一单多个文件串行渲，失败只记一条日志。"""
        q = getattr(self, "_thumb_q", None)
        if q is None:
            return
        while True:
            item = q.get()
            if item is None:
                return
            num, name, path, pdf, fid, md_engine = item
            note = ""
            try:
                if fid:
                    import cloud_thumb
                    pages = cloud_thumb.make_pages(path, name, pdf_path=pdf)
                    client = getattr(self, "_cloud_client", None)
                    done = (client.upload_thumb_pages(fid, pages, label=f"{num}/{name}",
                                                      engine=md_engine)
                            if (client and pages) else 0)
                    if done:
                        note = f"🖼 缩略图已回传云端：{num} / {name}（{done} 页）"
                else:
                    done = _GUI.order_thumbs.render_pages(num, name, path, pdf)
                    if done:
                        note = f"🖼 本地缩略图已生成：{num} / {name}（{done} 页）"
                        # 2026-11-23（用户：「本地订单的略缩图还没有在移动端生效」）：
                        # 本机结算页早就看得到，移动端看不到 —— 因为本地单的文件从不上传。
                        # 这里顺手把**缩到 640 / 最多 6 页**的那一版回传云端（按 订单号+文件名
                        # 存，见后端 /api/local/order_thumb），手机上就能翻页预览了。
                        # 离线时直接跳过：不值得为几张缩略图在后台等 6 次 30 秒超时。
                        client = getattr(self, "_cloud_client", None)
                        if client and num and getattr(client, "_connected", False):
                            try:
                                up = client.upload_order_thumb_pages(
                                    num, name, _GUI.order_thumbs.load_pages(num, name),
                                    label=f"{num}/{name}")
                                if up:
                                    note += f"，已回传云端 {up} 页"
                            except Exception:  # noqa: BLE001  回传失败不影响本机
                                pass
            except Exception:  # noqa: BLE001
                note = ""
            pending = getattr(self, "_thumb_pending", None)
            if isinstance(pending, set):
                pending.discard(item)
            # 主线程安全通道（_cloudConnSyncLog 已连到 _log）
            if note:
                self._cloudConnSyncLog.emit(note)
            else:
                _GUI.logger.debug("缩略图渲染/上传未成功：%s / %s", num, name)


    # ---- 云端任务处理 ----

    def _processed_tasks_path(self) -> str:
        """已处理任务 ID 集合的持久化文件路径（跨重启防重复打印）。

        🔴-6：必须落在用户数据目录（%APPDATA%\\HN打印工具），不能放程序目录 ——
        装到 C:\\Program Files 后程序目录不可写，写失败会让"已处理"集合无法持久化：
        重启后同一批云端任务会被**重复打印**（顾客白付一次钱），且失败被静默吞掉。
        旧版写在程序目录的同名文件由 paths.migrate_legacy_data 一次性复制过来
        （幂等：目标已存在则跳过；源文件保留兜底）。
        """
        return os.path.join(_GUI.paths.get_app_data_dir(), ".processed_tasks.json")

    def _load_processed_tasks(self) -> set:
        """启动时从磁盘加载已处理任务 ID 集合（进程崩溃/重启后不再重复打印）。"""
        try:
            with open(self._processed_tasks_path(), "r", encoding="utf-8") as f:
                import json as _json
                data = _json.load(f)
            if isinstance(data, list):
                return set(int(x) for x in data if str(x).isdigit())
        except FileNotFoundError:
            pass                      # 首次运行没有该文件是正常情况，不刷日志
        except Exception as e:
            # 不静默：读失败 ⇒ 以空集合启动 ⇒ 可能重复打印历史任务，必须留痕
            _GUI.logger.warning(f"已处理任务集合读取失败（按空集合启动，可能重复打印已处理任务）: {e}")
        return set()

    def _mark_processed_task(self, task_id: int):
        """记录已处理任务 ID 并追加保存到磁盘（超过 10000 条截断保留最近）。"""
        self._processed_cloud_tasks.add(task_id)
        try:
            items = list(self._processed_cloud_tasks)
            if len(items) > 10000:
                items = sorted(items)[-10000:]
                self._processed_cloud_tasks = set(items)
            with open(self._processed_tasks_path(), "w", encoding="utf-8") as f:
                import json as _json
                _json.dump(items, f, ensure_ascii=False)
        except Exception as e:
            # 🔴-6：不能静默 —— 写失败 ⇒ 集合无法持久化 ⇒ 重启后这批任务被重复打印
            _GUI.logger.error(f"已处理任务集合保存失败（重启后可能重复打印该批任务）: {e}")

    def _is_processed_task(self, task_id: int) -> bool:
        """判断任务是否已处理（防 SocketIO + HTTP 双通道重复）。"""
        return task_id in self._processed_cloud_tasks

    def _on_cloud_task_received(self, task: _GUI.CloudTask):
        """收到新的云端打印任务 → 加入云端任务列表窗口（无障碍打印任务自动跳过窗口）。"""
        if task.task_id in self._processed_cloud_tasks:
            return  # 已处理过，跳过（防 SocketIO + HTTP 双通道重复）
        if _GUI._is_orders_paused(self):
            # 本地二次闸门（服务端已拦，这里兜「刚切暂停」的几十毫秒竞态）
            if self._cloud_client:
                self._cloud_client.defer_task_ids([task.task_id])
                self._cloud_client.drop_pending_task(task.task_id)
            self._log(f"⏸ 暂停接单中，已把云端任务 #{task.task_id} 退回队列: {task.file_name}")
            return
        if task.order_id and task.order_id in self._cloud_canceled_orders:
            self._log(f"☁ 忽略已取消订单 #{task.order_id} 的迟到任务 #{task.task_id}（{task.file_name}）")
            return  # 订单已被用户取消（push 与 cancel 并发/乱序），不再注册/打印
        self._cloud_tasks[task.task_id] = task
        is_scheduled = task.auto_print and getattr(task, "schedule_mode", "now") != "now"
        # 「收到任务」那行日志由 cloud_client 统一输出（含 份数/单面双面/⚡无障碍/⏰预约 与通道后缀），
        # 这里不再重复写一行 —— 同一事件两行会被现场读成"任务收到了两次"（2026-10-28 收敛）。
        if is_scheduled:
            # 预约单：进入预约状态机（到点才自动打印）
            self._register_scheduled_task(task)
        elif task.status == "ready":
            if task.auto_print:
                self._enqueue_auto_print_task(task)
            elif self._cloud_task_window:
                self._cloud_task_window.add_task(task)

    def _on_cloud_task_updated(self, task: _GUI.CloudTask):
        """云端任务状态更新 → 就绪时加入窗口（或自动处理无障碍打印），出错时通知服务器标记失败。"""
        if task.status == "ready" and task.task_id in self._processed_cloud_tasks:
            return  # 已处理过
        if _GUI._is_orders_paused(self):
            if task.status == "ready" and self._cloud_client:
                self._cloud_client.defer_task_ids([task.task_id])
                self._cloud_client.drop_pending_task(task.task_id)
                self._log(f"⏸ 暂停接单中，已把云端任务 #{task.task_id} 退回队列: {task.file_name}")
            return
        if task.order_id and task.order_id in self._cloud_canceled_orders:
            self._cloud_tasks.pop(task.task_id, None)
            return  # 订单已被取消：迟到的下载完成/出错不再入列或上报
        self._cloud_tasks[task.task_id] = task
        # 预约单状态更新走预约状态机
        if task.order_id in self._scheduled_orders:
            self._update_scheduled_task(task)
            return
        if task.status == "error":
            if task.task_id in self._processed_cloud_tasks:
                # 任务已被用户打回/接受，迟到的下载失败不再上报后端，
                # 否则 print_fail 会把已 reject 的订单覆盖成 failed。
                self._log(f"☁ 云端任务 #{task.task_id} 下载出错但已被处理，忽略上报: {task.error_message}")
                self._cloud_tasks.pop(task.task_id, None)
                return
            self._mark_processed_task(task.task_id)
            self._log(f"☁ 云端任务 #{task.task_id} 出错: {task.error_message}")
            if self._cloud_client:
                self._cloud_client.report_fail(task.task_id, f"下载失败: {task.error_message}")
                self._cloud_client.reject_task(task.task_id)
            self._cloud_tasks.pop(task.task_id, None)
            # 无障碍打印任务出错：从队列中移除（并解除这些任务的"已入队"守卫，
            # 否则同一 task_id 重新推送 ready 时会被幂等守卫误拦、再也打不出来）
            if task.auto_print and task.order_id:
                # 2026-11-23：等齐窗口最长 AUTO_PRINT_ORDER_SETTLE_MS，期间某个文件下载
                # 失败不能把同订单**已就绪的其它文件**一起丢掉（旧写法整组 pop）。只剔除
                # 失败的那个，剩下的留在队列里续 timer 继续等/打。
                _left = [t for t in self._auto_print_queue.get(task.order_id, [])
                         if t.task_id != task.task_id]
                self._enqueued_cloud_tasks.discard(task.task_id)
                if _left:
                    self._auto_print_queue[task.order_id] = _left
                    _tm = self._auto_print_timers.get(task.order_id)
                    if _tm is not None:
                        _tm.start(_GUI.AUTO_PRINT_DEBOUNCE_MS)
                else:
                    for _t in self._auto_print_queue.pop(task.order_id, []):
                        self._enqueued_cloud_tasks.discard(_t.task_id)
                    t = self._auto_print_timers.pop(task.order_id, None)
                    if t:
                        t.stop()
        elif task.status == "ready":
            # 「下载完成」那行同样由 cloud_client 输出（带文件名/字节数/⚡无障碍），此处不再重复。
            if task.auto_print:
                self._enqueue_auto_print_task(task)
            elif self._cloud_task_window:
                self._cloud_task_window.add_task(task)


    # ──────── 暂停接单时间段（仅 COM 转换）────────

    def _pause_state_now(self, now=None):
        """当前暂停状态（纯函数评估；定时规则/手动覆盖过期均自动处理）。"""
        return _GUI._order_schedule.evaluate_pause_state(
            getattr(self._config, "cloud_order_schedule", {}) or {},
            now or datetime.now())

    def _effective_accept_orders(self) -> bool:
        """此刻是否真的接收云端打印任务（启用接单 × 未处于暂停时段）。"""
        return bool(getattr(self._config, "cloud_take_orders", False)
                    and not self._pause_state_now().paused)

    def _sync_cloud_mode(self, report: bool = True, log_transition: bool = True) -> None:
        """评估暂停状态 → 写入 CloudClient →（状态变化时）上报后端 / 记日志 / 更新状态栏。

        暂停期间只影响**新任务**：正在出纸的批次、手动双面第 2 趟、已开始的攒批都不打断。
        """
        sched = _GUI._order_schedule.normalize_schedule_for_save(
            getattr(self._config, "cloud_order_schedule", {}) or {})
        changed_cfg = (sched != getattr(self._config, "cloud_order_schedule", None))
        if changed_cfg:
            self._config.cloud_order_schedule = sched
            try:
                self._save_config(sync_ui=False)
            except Exception:
                _GUI.logger.debug("保存过期手动覆盖清理结果失败", exc_info=True)
        state = _GUI._order_schedule.evaluate_pause_state(sched)
        self._pause_state = state
        accept = bool(getattr(self._config, "cloud_take_orders", False) and not state.paused)
        convert = bool(getattr(self._config, "cloud_convert_worker", True))
        pause_source = state.source if state.paused else ""
        pause_reason = state.reason if state.paused else ""
        pause_until = state.until_iso if state.paused else ""
        sig = (accept, convert, pause_source, pause_reason, pause_until,
               state.paused, state.source, state.rule_name, state.until_iso)
        prev_sig = self._last_pause_sig
        changed = (sig != prev_sig)
        self._last_pause_sig = sig
        client = getattr(self, "_cloud_client", None)
        if client is not None:
            client.set_mode_state(
                accept_orders=accept, convert_worker=convert,
                pause_source=pause_source, pause_reason=pause_reason,
                pause_until=pause_until, report=False)
            if report and changed:
                try:
                    client.report_mode_state()
                except Exception:
                    _GUI.logger.debug("上报设备模式失败", exc_info=True)
        prev_accept = getattr(self, "_last_accept_state_for_log", None)
        self._last_accept_state_for_log = accept
        if log_transition and changed:
            if not accept and (prev_accept is not False or prev_sig is None):
                if state.paused:
                    when = state.until_text or "手动恢复"
                    self._log(
                        f"🌙 已进入暂停接单（仅作转换）：{state.reason or '定时规则'}"
                        f"；预计 {when} 恢复。当前不接新打印单，订单留在云端排队；"
                        "后台转换服务仍在运行")
                elif not getattr(self._config, "cloud_take_orders", False):
                    self._log("⏸ 已关闭接单：本机不再接收打印任务"
                              + ("（后台云端转换服务仍开启）"
                                 if convert else "（后台云端转换服务也关闭）"))
                # 刚进入暂停：把本地已下载、尚在防抖/排队的自动打印任务退回云端排队
                try:
                    self._defer_local_auto_prints_for_pause()
                except Exception:
                    _GUI.logger.debug("暂停时退回本地自动打印队列失败", exc_info=True)
            elif accept and prev_accept is False:
                self._log("☀ 已恢复接单：正在处理暂停期间排队的订单")
        try:
            self._update_cloud_status()
        except Exception:
            pass

    def _tick_order_pause(self) -> None:
        """定时器（5s）：跨午夜/休眠唤醒/手动覆盖到期都靠这里重新评估。"""
        try:
            self._sync_cloud_mode(report=True, log_transition=True)
            tray = getattr(self, "_tray", None)
            if tray is not None:
                sync_tip = getattr(tray, "sync_mode_state", None)
                if callable(sync_tip):
                    sync_tip()
        except Exception:
            _GUI.logger.debug("暂停接单评估定时器异常", exc_info=True)

    def _defer_local_auto_prints_for_pause(self) -> None:
        """刚进入暂停时：本地已收进自动打印队列（尚未开打）的任务退回云端 queued。"""
        tasks = []
        for oid, lst in list(getattr(self, "_auto_print_queue", {}).items()):
            for t in lst or []:
                tasks.append(t)
            self._auto_print_queue.pop(oid, None)
            tm = self._auto_print_timers.pop(oid, None)
            if tm is not None:
                try:
                    tm.stop()
                except Exception:
                    pass
        if not tasks:
            return
        ids = []
        for t in tasks:
            try:
                self._enqueued_cloud_tasks.discard(t.task_id)
                if t.task_id not in self._processed_cloud_tasks:
                    ids.append(t.task_id)
                self._cloud_tasks.pop(t.task_id, None)
            except Exception:
                continue
        client = getattr(self, "_cloud_client", None)
        if client is not None and ids:
            try:
                client.defer_task_ids(ids)
                drop = getattr(client, "drop_pending_task", None)
                if callable(drop):
                    for tid in ids:
                        drop(tid)
            except Exception:
                _GUI.logger.debug("退回暂停期间自动打印任务失败", exc_info=True)
        self._log(f"⏸ 暂停接单：已把 {len(ids)} 个尚未开打的自动打印任务退回云端排队")

    def _pause_orders_for(self, minutes: int | None = None) -> None:
        """托盘/快捷入口：立即手动暂停接单（minutes=None = 暂停至手动恢复）。"""
        cfg = copy.deepcopy(getattr(self._config, "cloud_order_schedule", {}) or {})
        self._config.cloud_order_schedule = _GUI._order_schedule.set_manual_pause(
            cfg, minutes=minutes, reason="手动暂停接单")
        try:
            self._save_config(sync_ui=False)
        except Exception:
            _GUI.logger.debug("保存手动暂停失败", exc_info=True)
        self._sync_cloud_mode(report=True, log_transition=True)
        if minutes:
            self._log(f"⏸ 已手动暂停接单 {int(minutes)} 分钟（仅作云端转换）")
        else:
            self._log("⏸ 已手动暂停接单（暂停至手动恢复；仅作云端转换）")

    def _resume_orders(self) -> None:
        """立即恢复接单：定时暂停 → 本时段临时恢复；手动暂停 → 清除覆盖。"""
        before = self._pause_state_now()
        cfg = copy.deepcopy(getattr(self._config, "cloud_order_schedule", {}) or {})
        self._config.cloud_order_schedule = _GUI._order_schedule.set_manual_resume(cfg)
        try:
            self._save_config(sync_ui=False)
        except Exception:
            _GUI.logger.debug("保存恢复接单失败", exc_info=True)
        self._sync_cloud_mode(report=True, log_transition=True)
        if before.paused and before.source == "schedule":
            self._log(f"☀ 本时段临时恢复接单（{before.until_text or '时段结束'} 后按规则重新暂停）")
        else:
            self._log("☀ 已恢复接单")

    def _open_pause_schedule_dialog(self) -> None:
        """打开「暂停接单时间段设置」对话框（托盘/入口共用）。"""
        from pause_schedule_dialog import PauseScheduleDialog
        dlg = PauseScheduleDialog(
            self, copy.deepcopy(getattr(self._config, "cloud_order_schedule", {}) or {}),
            take_orders=bool(getattr(self._config, "cloud_take_orders", False)))
        if dlg.exec() == QDialog.DialogCode.Accepted:
            self._config.cloud_order_schedule = _GUI._order_schedule.normalize_schedule_for_save(
                dlg.result_config())
            try:
                self._save_config(sync_ui=False)
            except Exception:
                _GUI.logger.debug("保存暂停时段失败", exc_info=True)
            self._sync_cloud_mode(report=True, log_transition=True)
            self._log("⏰ 暂停接单时间段设置已保存")

    def _cloud_mode_tooltip(self) -> str:
        """托盘悬停提示里的云端模式说明。"""
        if not getattr(self._config, "cloud_enabled", False):
            return "云端：未启用"
        client = getattr(self, "_cloud_client", None)
        if not (client and client.is_connected()):
            return "云端：未连接"
        state = self._pause_state_now()
        take = bool(getattr(self._config, "cloud_take_orders", False))
        convert = bool(getattr(self._config, "cloud_convert_worker", True))
        if take and not state.paused:
            return "云端：接单中" + ("（后台转换开）" if convert else "（后台转换关）")
        if take and state.paused:
            when = state.until_text or "手动恢复"
            return f"云端：暂停接单（仅转换，预计 {when} 恢复）"
        return "云端：仅转换（未接单）" if convert else "云端：已连接（未接单、未开转换）"

    def _on_cloud_connection_changed(self, connected: bool):
        """云端连接状态改变。连线后的网络同步放到后台线程执行，避免阻塞 UI（主线程）。"""
        self._cloud_connected = connected
        self._update_cloud_status()
        if connected:
            # 2026-12：重连后立刻把当前暂停/转换模式再同步一次（connect query 已带，
            # 这里兜底服务端重启丢失内存镜像/老后端忽略 query 的情况）。
            try:
                self._sync_cloud_mode(report=True, log_transition=False)
            except Exception:
                _GUI.logger.debug("重连后同步云端模式失败", exc_info=True)
            # 攒批模式状态（2026-10）：一连上就先报一次，移动端立刻能看到「攒批中/未开」
            self._report_stack_state()
            # 双面能力（2026-12）：连上就把本机在役打印队列的能力/人工盖章报给云端，
            # 别的设备（或这台重装后）随后能通过 printer_state 的 capabilities 回填，
            # 不必在每台机器上重盖一遍章 —— 见 capability_sync.py。
            self._report_printer_capabilities_to_cloud()
            # 上线对账（2026-11 需求 2）：注册/接单状态里若带着离线期望就补落地，
            # 没带就什么都不做（等服务端用 set_stack_mode reason=offline_intent 补发）。
            self._reconcile_stack_intent()
            threading.Thread(
                target=self._conn_sync_worker,
                daemon=True,
                name="cloud-conn-sync",
            ).start()
        else:
            # 断开 = 下一条连接可以重新尝试同一条离线期望
            self._stack_intent_sig = None

    def _on_cloud_printer_state(self, state: dict):
        """（主线程）后端接单状态推送（PySide6 自动排队到主线程）。
        - 2026-12 多设备接单：不再有「唯一接管者被占用」，claim 总是成功；
          此分支保留兼容旧后端（take_orders_rejected）与正常状态缓存；
        - 正常状态更新缓存，并把本机所有者（owner_name）持久化到配置——
          新建标签页时作为默认订单归属者（2026-12）。"""
        if not isinstance(state, dict):
            return
        self._cloud_printer_state_cache = state
        # 双面能力回填（2026-12）：云端按"设备+打印队列"记的人工结论 → 本机 printer_profiles。
        # 现场：某台设备同时挂着 M232（真自动双面）与 LaserJet 1020（驱动虚报），只靠本机
        # 自动探测会把 1020 判成自动双面、走驱动自带的手动双面向导（HN20261208-0004）。
        try:
            self._apply_cloud_capabilities(state)
        except Exception:
            _GUI.logger.debug("云端双面能力回填失败（忽略）", exc_info=True)
        # 离线期望对账（2026-11 需求 2）：接单状态里带 stack_pending 时补落地一次
        self._reconcile_stack_intent(state)
        # 本机所有者同步（授权页绑定后后端广播，本机立即生效，无需重启工具）
        owner = (state.get("owner_name") or "").strip()
        if owner and owner != (getattr(self._config, "cloud_owner_name", "") or "").strip():
            self._config.cloud_owner_name = owner
            try:
                self._save_config(sync_ui=False)
            except Exception:
                pass
        if state.get("take_orders_rejected"):
            msg = state.get("message", "打印机已被其他设备接管")
            self._log(f"☁ 接单续期失败：{msg}")
            self._config.cloud_take_orders = False
            try:
                self._save_config(sync_ui=False)
            except Exception:
                pass
            if self._cloud_client:
                self._cloud_client.take_orders = False
            from PySide6.QtWidgets import QMessageBox
            QMessageBox.warning(self, "无法启用接单", f"{msg}\n\n本机「启用接单」已自动关闭。")

    def _conn_sync_worker(self):
        """后台线程：连线后同步（成员名单 / 离线订单换号 / 状态 / 离线上报）。
        这些均为同步网络请求，放后台避免 UI 卡死；日志与 UI 刷新经信号回主线程。
        成员名单拉取放在最前，尽早更新归属下拉（占位名可尽快被真实名单替换），
        不被耗时的离线订单换号拖在后面。"""
        try:
            # ① 成员名单：最先拉取+写配置（后台），UI 刷新经信号回主线程。
            #    放最前：让归属下拉尽快替换掉占位名（张三/李四），不等慢的订单换号。
            try:
                self._refresh_owner_names_from_cloud_net()
                self._ownerComboRefreshed.emit()   # 拉完立即刷新下拉
            except Exception as e:
                _GUI.logger.debug(f"同步云端成员名单失败: {e}")
            # ② 逐个 -L 离线订单换号（逐单同步 requests，最耗时，放最后）
            try:
                self._sync_local_orders_to_cloud()
            except Exception as e:
                _GUI.logger.warning(f"同步本地订单号失败: {e}")
            if self._cloud_client:
                try:
                    self._cloud_client.sync_pending_statuses()
                except Exception as e:
                    _GUI.logger.warning(f"云端状态同步失败: {e}")
            # 离线订单上报（同步网络）
            if self._offline_sync and self._cloud_client:
                try:
                    count = self._offline_sync.sync_all_pending_orders(
                        server_url=self._cloud_client.api_url,
                        token=self._cloud_client.auth_token,
                    )
                    if count > 0:
                        self._cloudConnSyncLog.emit(f"📋 离线订单已同步: {count} 个任务已上报云端")
                except Exception as e:
                    self._cloudConnSyncLog.emit(f"⚠️ 离线订单同步失败: {e}")
            # ③ 全部订单已上云 → 清空本地订单库副本（数据改为云端储存；重试耗尽的行保留防丢）
            if self._offline_sync:
                try:
                    if self._offline_sync.count_unsynced() == 0:
                        cleared = self._offline_sync.clear_all()
                        if cleared > 0:
                            self._cloudConnSyncLog.emit(f"📋 本地订单已全部上云，清空本地 {cleared} 条订单记录")
                except Exception as e:
                    _GUI.logger.debug(f"清理本地订单库失败: {e}")
        finally:
            # 价格同步（云端模式以服务器 pricing.json 为权威，连线后拉最新）
            try:
                self._sync_pricing(from_thread=True)
            except Exception:
                pass
            # 成员归属下拉刷新回主线程执行（幂等：已刷过一次也无妨）
            self._ownerComboRefreshed.emit()

    def _on_owner_combo_refreshed(self):
        """（主线程）后台成员名单同步完成后，刷新归属下拉。"""
        if hasattr(self, '_owner_combo') and self._owner_combo:
            try:
                self._update_owner_combo_items()
            except Exception:
                pass

    def _on_refresh_tab_display_safe(self):
        """（主线程）后台同步换号完成后，刷新标签页显示（必须回主线程操作控件）。"""
        try:
            self._refresh_tab_display()
        except Exception:
            pass

    def _on_cloud_status_message(self, msg: str):
        """云端日志消息 → 写入界面日志。"""
        self._log(msg)

    def _on_cloud_auth_failed(self, msg: str):
        """云端认证失败 → 日志 + 弹窗提示（自动重试中，超过上限后停止）。"""
        self._log(f"🚫 云端认证失败：{msg}")
        from PySide6.QtWidgets import QMessageBox
        QMessageBox.warning(
            self,
            "云端认证失败",
            f"{msg}\n\n工具将自动重试连接。若持续失败，请检查云端令牌（cloud_token）是否已更新。",
        )

    def _on_cloud_token_issued(self, token: str, scopes: list):
        """S1-01：本机专用 token 自签成功 → 持久化，并让离线同步/本地服务改用新 token。"""
        try:
            self._config.cloud_device_token = token or ""
            self._save_config(sync_ui=False)
        except Exception as e:
            _GUI.logger.warning(f"保存本机专用 token 失败: {e}")
        _scopes = ",".join(scopes or []) or "print"
        self._log(f"🔑 已启用本机专用 token（scopes={_scopes}；只存本机配置，可单独吊销）")
        # 离线补报与收支代理原先用配置里的全局 token → 换成本机 token（本机 token 优先）
        _tok = self._cloud_client.auth_token if self._cloud_client else self._config.cloud_token
        try:
            if self._offline_sync and self._config.cloud_enabled:
                self._offline_sync.start_background_sync(
                    server_url=self._config.cloud_api_url, token=_tok)
        except Exception as e:
            _GUI.logger.debug(f"同步离线队列 token 失败: {e}")
        try:
            if self._stats_server is not None:
                self._stats_server.update_config(self._config.cloud_api_url, _tok)
        except Exception as e:
            _GUI.logger.debug(f"同步本地服务 token 失败: {e}")

    def _on_cloud_token_invalid(self):
        """S1-01：本机 token 被吊销/失效 → 清除保存值（客户端已自动回退全局 token）。"""
        if not self._config.cloud_device_token:
            return
        self._config.cloud_device_token = ""
        try:
            self._save_config(sync_ui=False)
        except Exception as e:
            _GUI.logger.warning(f"清除失效的本机 token 失败: {e}")
        self._log("⚠ 本机专用 token 已失效，已回退全局 token；下次重连会重新签发")

    def _on_cloud_pull(self):
        """手动拉取云端排队任务。"""
        if self._cloud_client:
            self._cloud_client.pull_pending()
            self._log("☁ 已手动请求拉取云端排队任务")
