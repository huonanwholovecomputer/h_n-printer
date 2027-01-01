# -*- coding: utf-8 -*-
"""MainWindow · UI 构建 Mixin（G11a）：界面骨架 / 菜单 / 顶栏 / 文件表格 / 编辑面板 / 按钮栏 / 数据 → UI / 附加服务信号。

2026-12-22 单文件巨石拆分：自 gui.py MainWindow 纯搬运（方法体零改动）。
依赖契约：只依赖 self（MainWindow 实例状态）与 gui.py 模块级名字（经 _GUI.<name> 动态读取）。
"""
from __future__ import annotations

import os
import threading
import time
from PySide6.QtCore import Qt, QSize
from PySide6.QtGui import QAction, QFont, QShortcut, QKeySequence
from PySide6.QtWidgets import QWidget, QFrame, QVBoxLayout, QHBoxLayout, QSplitter, QHeaderView, QGroupBox, QLabel, QLineEdit, QComboBox, QDoubleSpinBox, QSpinBox, QSizePolicy, QPushButton, QProgressBar, QTextEdit, QPlainTextEdit, QAbstractItemView, QScrollArea, QStatusBar, QFormLayout
from ui.icons import icon_color_for_theme, make_icon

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

class UiBuildMixin:
    """界面构建 / 菜单 / 顶栏 / 文件表格 / 编辑面板 / 按钮栏 / 数据→UI / 附加服务信号。"""

    # ---- UI 构建 ----

    def _setup_ui(self):
        """构建完整界面。"""
        central = QWidget()
        self.setCentralWidget(central)
        root = QVBoxLayout(central)
        root.setContentsMargins(16, 12, 16, 12)
        root.setSpacing(0)

        # -- 菜单栏 --
        self._setup_menu()

        # -- Python 版停止维护公告（4.9.2 起展示；右侧可关闭，下次更新前不再显示）--
        self._maintenance_notice_wrap = QWidget()
        self._maintenance_notice_wrap.setObjectName("maintenanceNoticeWrap")
        notice_wrap_lay = QVBoxLayout(self._maintenance_notice_wrap)
        notice_wrap_lay.setContentsMargins(0, 0, 0, 8)
        notice_wrap_lay.setSpacing(0)

        self._maintenance_notice_bar = QFrame()
        self._maintenance_notice_bar.setObjectName("maintenanceNoticeBar")
        notice_lay = QHBoxLayout(self._maintenance_notice_bar)
        notice_lay.setContentsMargins(12, 8, 8, 8)
        notice_lay.setSpacing(8)

        self._maintenance_notice = QLabel(_GUI.PYTHON_EOL_NOTICE)
        self._maintenance_notice.setObjectName("maintenanceNotice")
        self._maintenance_notice.setWordWrap(True)
        self._maintenance_notice.setTextFormat(Qt.PlainText)
        self._maintenance_notice.setAccessibleName("Python 版停止维护公告")
        notice_lay.addWidget(self._maintenance_notice, 1)

        self._maintenance_notice_close_btn = QPushButton("")
        self._maintenance_notice_close_btn.setObjectName("maintenanceNoticeClose")
        self._maintenance_notice_close_btn.setFixedSize(24, 24)
        self._maintenance_notice_close_btn.setCursor(Qt.PointingHandCursor)
        self._maintenance_notice_close_btn.setToolTip("关闭公告（下次更新前不再显示）")
        self._maintenance_notice_close_btn.setAccessibleName("关闭维护公告")
        self._maintenance_notice_close_btn.clicked.connect(self._on_dismiss_maintenance_notice)
        notice_lay.addWidget(self._maintenance_notice_close_btn, 0, Qt.AlignVCenter)

        notice_wrap_lay.addWidget(self._maintenance_notice_bar)
        self._maintenance_notice_wrap.setVisible(self._should_show_maintenance_notice())
        root.addWidget(self._maintenance_notice_wrap)

        # -- 顶部：打印机信息 + 配置 --
        top_container = QWidget()
        top_layout = QVBoxLayout(top_container)
        top_layout.setContentsMargins(0, 0, 0, 0)
        top_layout.setSpacing(10)
        self._setup_top_bar(top_layout)

        # -- 中部：文件列表 + 编辑面板（QSplitter） --
        splitter = QSplitter(Qt.Horizontal)
        splitter.addWidget(self._setup_file_table())
        splitter.addWidget(self._setup_edit_panel())
        splitter.setStretchFactor(0, 3)
        splitter.setStretchFactor(1, 0)
        splitter.setSizes([700, 200])
        splitter.setCollapsible(1, False)
        top_layout.addWidget(splitter, 1)

        # -- 进度条 --
        self._progress_bar = QProgressBar()
        self._progress_bar.setValue(0)
        top_layout.addWidget(self._progress_bar)

        # -- 按钮栏 --
        top_layout.addLayout(self._setup_button_bar())

        # -- 日志区域（可拖动顶边调整高度） --
        self._log_text = QTextEdit()
        self._log_text.setObjectName("logTextEdit")
        self._log_text.setReadOnly(True)
        self._log_text.setAcceptRichText(True)
        self._log_text.setMinimumHeight(24)
        _GUI._enable_smooth_scroll(self._log_text)

        v_splitter = QSplitter(Qt.Vertical)
        v_splitter.addWidget(top_container)
        v_splitter.addWidget(self._log_text)
        v_splitter.setStretchFactor(0, 1)
        v_splitter.setStretchFactor(1, 0)
        v_splitter.setSizes([650, 50])
        root.addWidget(v_splitter, 1)

        # -- 状态栏 --
        self._status_bar = QStatusBar()
        self.setStatusBar(self._status_bar)
        self._status_label = QLabel("就绪")
        self._status_bar.addWidget(self._status_label)

        self._status_bar.addPermanentWidget(QLabel(" "))

        # 云端状态指示器/连接按钮：仅在启用云端功能时显示（本地模式不出现）
        self._cloud_status_indicator = None
        self._cloud_status_btn = None
        if self._config.cloud_enabled:
            self._cloud_status_indicator = QLabel("☁ 未连接")
            self._cloud_status_indicator.setObjectName("cloudStatusOff")
            self._status_bar.addPermanentWidget(self._cloud_status_indicator)

            self._cloud_status_btn = QPushButton("连接云端")
            self._cloud_status_btn.setFixedWidth(80)
            self._cloud_status_btn.clicked.connect(self._toggle_cloud_connection)
            self._status_bar.addPermanentWidget(self._cloud_status_btn)

        # S1-09：离线未同步订单角标（有未同步单才出现）。旧行为是"未同步单只在日志里
        # 一句 📋 离线模式：任务已缓存"，出纸后没人知道这张单其实还没上云 —— 结算页上
        # 也就没有它。这里给一个常驻读数 + 点开手动重试的入口。
        self._offline_badge = QPushButton("")
        self._offline_badge.setObjectName("offlineBadge")
        self._offline_badge.setToolTip("本机还有订单「没有上报到云端」（离线未同步）。\n"
                                      "点开可查看明细并手动重试上传。")
        self._offline_badge.setVisible(False)
        self._offline_badge.clicked.connect(self._open_offline_orders_dialog)
        self._status_bar.addPermanentWidget(self._offline_badge)
        self._offline_badge_timer = _GUI.QTimer(self)
        self._offline_badge_timer.setInterval(60000)   # 本地 SQLite 计数，不走网络
        self._offline_badge_timer.timeout.connect(self._refresh_offline_badge)
        self._offline_badge_timer.start()

        # 主题化单色线性图标：首帧着色 + 主题切换时实时重绘
        self._refresh_ui_icons()
        if self._theme_manager is not None:
            self._theme_manager.theme_changed.connect(lambda _t: self._refresh_ui_icons())

    def _is_dark_theme(self) -> bool:
        tm = getattr(self, "_theme_manager", None)
        if tm is None:
            return False
        return getattr(tm, "effective_theme", "") == _GUI.MODE_DARK

    def _refresh_ui_icons(self) -> None:
        """按当前深浅主题统一着色所有主界面单色线性矢量图标。"""
        dark = self._is_dark_theme()
        c_def = icon_color_for_theme(dark, "default")
        c_warn = icon_color_for_theme(dark, "warning")
        sz = QSize(15, 15)
        pairs = (
            (getattr(self, "_btn_refresh_printers", None), "refresh", c_def),
            (getattr(self, "_tab_btn_cleanup_empty", None), "trash", c_def),
            (getattr(self, "_copy_total_btn", None), "copy", c_def),
            (getattr(self, "_copy_detail_btn", None), "copy", c_def),
            (getattr(self, "_btn_add_files", None), "folder_plus", c_def),
            (getattr(self, "_btn_cloud_publish", None), "cloud_upload", c_def),
        )
        for btn, name, col in pairs:
            if btn is not None:
                btn.setIcon(make_icon(name, col, 15))
                btn.setIconSize(sz)
        btn_clear = getattr(self, "_btn_clear", None)
        if btn_clear is not None:
            if btn_clear.objectName() == "btnUndo":
                btn_clear.setIcon(make_icon("undo", c_warn, 15))
            else:
                btn_clear.setIcon(make_icon("clear", c_def, 15))
            btn_clear.setIconSize(sz)
        btn_notice_close = getattr(self, "_maintenance_notice_close_btn", None)
        if btn_notice_close is not None:
            btn_notice_close.setIcon(
                make_icon("clear", "#f5c76a" if dark else "#8a4b00", 13))
            btn_notice_close.setIconSize(QSize(13, 13))

    def _should_show_maintenance_notice(self) -> bool:
        """当前版本是否展示顶部维护公告：同版本已手动关闭则隐藏，更新后自动重新显示。"""
        dismissed = str(
            getattr(self._config, "dismissed_maintenance_notice_version", "") or ""
        ).strip()
        return dismissed != str(_GUI.APP_VERSION).strip()

    def _on_dismiss_maintenance_notice(self) -> None:
        """关闭顶部维护公告，并在下次更新（APP_VERSION 变化）前不再显示。"""
        self._config.dismissed_maintenance_notice_version = str(_GUI.APP_VERSION).strip()
        wrap = getattr(self, "_maintenance_notice_wrap", None)
        if wrap is not None:
            wrap.setVisible(False)
        self._save_config(sync_ui=False)

    def _setup_menu(self):
        """设置菜单栏。"""
        mb = self.menuBar()

        # 文件菜单
        file_menu = mb.addMenu("文件(&F)")

        open_action = QAction("打开…(&O)", self)   # 点了会弹文件选择框 ⇒ 按菜单惯例带省略号
        open_action.triggered.connect(self._on_add_files)
        file_menu.addAction(open_action)

        file_menu.addSeparator()

        cloud_action = QAction("云端…(&C)", self)   # 打开连接设置对话框 ⇒ 同上
        cloud_action.triggered.connect(self._on_cloud_settings)
        file_menu.addAction(cloud_action)

        # 提交云端订单（2026-12）：本地工具也能像移动端一样向任意接单设备下单。
        # 内部单不计营收；需要设备 token + 已绑定所有者（服务端校验）。
        self._publish_action = QAction("☁ 云端下单工作台…(&P)", self)
        self._publish_action.setToolTip("打开云端下单工作台：直发到小型打印主机或提交标准云端订单")
        self._publish_action.triggered.connect(self._open_publisher_dialog)
        file_menu.addAction(self._publish_action)

        # S1-09：离线未同步订单（本地库里 synced=0 的单，云端还没有）——手动重试入口。
        # 2026-10-23 用户要求：**只在真有未同步单时出现**（平时它就是一行纯噪音）。
        # 显隐由 _refresh_offline_badge() 统一决定（同一判据 n>0），与状态栏角标同步。
        self._offline_action = QAction("📴 离线未同步订单…(&O)", self)
        self._offline_action.setToolTip("查看本机还没上报到云端的订单，并可手动重试上传")
        self._offline_action.triggered.connect(self._open_offline_orders_dialog)
        self._offline_action.setVisible(False)      # 默认隐藏，下面按本地库真实条数定一次
        file_menu.addAction(self._offline_action)

        file_menu.addSeparator()

        # 收支清算入口：启用云端 = 云端收支清算；关闭云端 = 收支统计（本地模式，读本地数据）
        if self._config.cloud_enabled:
            self._finance_action = QAction("📊 收支清算(&S)", self)
            self._finance_action.triggered.connect(self._on_open_finance)
            self._finance_action.setToolTip("收支清算数据存于云端，需连接云端后才能使用")
        else:
            self._finance_action = QAction("📊 收支统计(&S)", self)
            self._finance_action.triggered.connect(self._on_open_finance)
            self._finance_action.setToolTip("本地模式：收支统计，配置与数据存于本地（未连接云端）")
        file_menu.addAction(self._finance_action)

        file_menu.addSeparator()

        exit_action = QAction("退出(&X)", self)
        # 4.6.0 后台常驻：菜单里的「退出」才是真退出，窗口右上角 X 只是收回托盘
        #（同一个落点 _quit_app，与托盘菜单的「退出」一致，不另写一套收尾流程）
        exit_action.triggered.connect(self._quit_app)
        file_menu.addAction(exit_action)

        # 选项菜单（2026-11-03 用户要求）：「外部打印监视」「外部打印账本…」（原在文件菜单）
        # 与「⚠ 半成品补救…」「🤖 智能助手接口」放在这里。
        # 2026-11-27 用户要求：云端连接 / 默认任务参数 / 打印缩放 / 空白页率拆单 / 打印速度 /
        # 打印机双面能力 / 开机自启 全部收进「设置…」一个独立窗口（参考 Windows 设置：
        # 左侧分类、右侧表单），菜单里不再各占一条。
        # 迁移只搬入口位置：QAction 对象、信号连接、托盘镜像（tray_icon 读 self._ext_print_action）
        # 与快捷键注册一律原样保留，行为零变化。
        options_menu = mb.addMenu("选项(&O)")

        settings_action = QAction("设置…(&S)", self)
        settings_action.setToolTip("云端连接、默认任务参数、打印缩放、空白页率拆单、大作业保护、"
                                   "打印速度、打印机双面能力、开机自启 —— 所有设置都在这个窗口里")
        settings_action.triggered.connect(self._open_settings)
        options_menu.addAction(settings_action)

        options_menu.addSeparator()

        # 外部打印监视（A 档最小版）：勾上 = 订阅本机 spooler，绕过本工具的作业一律记账（不阻断）。
        # 连接放在 setChecked 之后：启动恢复时不会再触发一次 toggled（否则重复起一次线程）。
        self._ext_print_action = QAction("外部打印监视(&W)", self)
        self._ext_print_action.setCheckable(True)
        self._ext_print_action.setChecked(bool(getattr(self._config, "external_watch_enabled", False)))
        self._ext_print_action.setToolTip("检测操作员/顾客绕过本工具直接发到打印机的作业并记账"
                                          "（只记账，不阻断出纸）")
        self._ext_print_action.toggled.connect(self._on_external_watch_toggled)
        options_menu.addAction(self._ext_print_action)

        ext_ledger_action = QAction("外部打印账本…(&E)", self)
        ext_ledger_action.setToolTip("查看检测到的外部打印、补录页数"
                                     "（HP LaserJet 1020 这类机型拿不到页数时靠它）、导出 CSV")
        ext_ledger_action.triggered.connect(self._open_external_prints_dialog)
        options_menu.addAction(ext_ledger_action)

        options_menu.addSeparator()

        # 半成品补救（2026-11-10）：翻纸被跳过/超时/第 2 趟失败时，这一单只出了
        # 前一半纸。原来程序打红"失败"就撒手不管 —— 现在把半成品记进台账，从这里补打。
        # 常驻入口 + 待处理数（没人处理就一直留着，重启也在）。
        self._remedy_action = QAction("⚠ 半成品补救…(&R)", self)
        self._remedy_action.setToolTip("列出「第 1 趟已打出、第 2 趟还没打」的批次："
                                       "可以只补打第 2 趟（纸还在出纸槽里）、整单重打，或作废"
                                       "（翻纸被跳过 / 倒计时归零 / 第 2 趟失败时自动记入）")
        self._remedy_action.triggered.connect(self._open_duplex_remedy_dialog)
        options_menu.addAction(self._remedy_action)
        self._refresh_remedy_action_text()

        # 智能助手接口（2026-11）：给本机 DSH 私人打印助手留的可编程入口。
        # 默认开（只监听 127.0.0.1 + 令牌），关掉即时停止监听。
        self._agent_api_action = QAction("🤖 智能助手接口", self)
        self._agent_api_action.setCheckable(True)
        self._agent_api_action.setChecked(bool(_GUI.agent_api.is_enabled()))
        self._agent_api_action.toggled.connect(self._on_agent_api_toggled)
        options_menu.addAction(self._agent_api_action)
        self._refresh_agent_action_text()

        # 窗口建完后按配置恢复监视线程（延迟一下：订阅失败也不能卡住启动）
        _GUI.QTimer.singleShot(1200, self._restore_external_watch)
        # 控制接口：等主窗口完全就绪再起（配置/定时器都在前面装好了）
        _GUI.QTimer.singleShot(1600, self._start_agent_api)
        # 半成品补救：启动时查一遍上次留下的半成品（纸可能还在出纸槽/纸盘里）
        _GUI.QTimer.singleShot(2000, self._check_duplex_remedy_startup)
        # 配置读坏了要让人知道（体检 🟡8）：load() 已把价格/打印机/纸张退回默认值
        _GUI.QTimer.singleShot(2400, self._check_config_load_errors)

        # 主题菜单
        if self._theme_manager is not None:
            theme_menu = mb.addMenu("主题(&T)")
            self._setup_theme_menu(theme_menu)

        # 帮助菜单
        help_menu = mb.addMenu("帮助(&H)")
        shortcuts_action = QAction("快捷键(&K)", self)
        shortcuts_action.triggered.connect(self._on_shortcuts)
        help_menu.addAction(shortcuts_action)
        help_menu.addSeparator()
        selfcheck_action = QAction("自检(&S)", self)
        selfcheck_action.triggered.connect(self._on_self_check)
        help_menu.addAction(selfcheck_action)
        log_action = QAction("日志(&L)", self)
        log_action.triggered.connect(self._on_show_log_manager)
        help_menu.addAction(log_action)
        # 「打印速度…」「打印机双面能力…」已迁到「选项」菜单（2026-11-03），帮助菜单只留
        # 说明类入口：快捷键 / 自检 / 日志 / 检查更新 / 关于。
        help_menu.addSeparator()
        self._update_action = QAction("检查更新(&U)", self)
        self._update_action.triggered.connect(lambda: self._start_update_check(manual=True))
        help_menu.addAction(self._update_action)
        # 2026-11：COS 桶私有化后，更新要一枚「下载码」。这里只**只读展示 + 复制**
        # （创建/轮换在小程序「我」页和结算页），方便在别的机器上手动更新时抄。
        dlcode_action = QAction("安装包下载码(&D)", self)
        dlcode_action.triggered.connect(self._on_show_download_code)
        help_menu.addAction(dlcode_action)
        # 云端字体库（2026-11-29）：无缺失也能进 —— 用户可以先逛/先装，避免下次又卡在字体上
        font_cloud_action = QAction("☁ 云端字体库…", self)
        font_cloud_action.triggered.connect(lambda: self._open_font_cloud())
        help_menu.addAction(font_cloud_action)
        help_menu.addSeparator()
        about_action = QAction("关于(&A)", self)
        about_action.triggered.connect(self._on_about)
        help_menu.addAction(about_action)

        # 全局快捷键（ApplicationShortcut 确保不被子控件拦截）
        self._shortcut_copy = QShortcut(QKeySequence("Ctrl+C"), self)
        self._shortcut_copy.setContext(Qt.ApplicationShortcut)
        self._shortcut_copy.activated.connect(self._on_shortcut_copy_total)
        self._shortcut_copyd = QShortcut(QKeySequence("Ctrl+Shift+C"), self)
        self._shortcut_copyd.setContext(Qt.ApplicationShortcut)
        self._shortcut_copyd.activated.connect(self._on_shortcut_copy_detail)
        # Delete 需防止在文本输入框中误触发
        self._shortcut_del = QShortcut(QKeySequence(QKeySequence.Delete), self)
        self._shortcut_del.setContext(Qt.ApplicationShortcut)
        self._shortcut_del.activated.connect(self._on_shortcut_delete)
        self._shortcut_ctrl_d = QShortcut(QKeySequence("Ctrl+D"), self)
        self._shortcut_ctrl_d.setContext(Qt.ApplicationShortcut)
        self._shortcut_ctrl_d.activated.connect(self._on_remove_selected)
        # Ctrl+Z / Ctrl+Y：撤销、反撤销「添加文件 / 删除文件」（只认 5 分钟内，2026-11-18）
        self._shortcut_undo = QShortcut(QKeySequence("Ctrl+Z"), self)
        self._shortcut_undo.setContext(Qt.ApplicationShortcut)
        self._shortcut_undo.activated.connect(self._on_shortcut_undo)
        self._shortcut_redo = QShortcut(QKeySequence("Ctrl+Y"), self)
        self._shortcut_redo.setContext(Qt.ApplicationShortcut)
        self._shortcut_redo.activated.connect(self._on_shortcut_redo)
        self._shortcut_paste = QShortcut(QKeySequence("Ctrl+V"), self)
        self._shortcut_paste.setContext(Qt.ApplicationShortcut)
        self._shortcut_paste.activated.connect(self._on_shortcut_paste)
        # Ctrl+T / Ctrl+N = 新建标签页（浏览器式习惯；与右上「＋」同一个入口 _new_tab）。
        # 两个键各注册一次：ApplicationShortcut 保证焦点在表格/输入框/日志区时都生效。
        self._shortcuts_new_tab = []
        for _seq in ("Ctrl+T", "Ctrl+N"):
            _sc = QShortcut(QKeySequence(_seq), self)
            _sc.setContext(Qt.ApplicationShortcut)
            _sc.activated.connect(self._on_shortcut_new_tab)
            self._shortcuts_new_tab.append(_sc)
        # Ctrl+W = 关闭当前标签页（浏览器式习惯）。落点 _close_current_tab：已打印完的静默关、
        # 有未打印的先确认、正在打印的硬拦、只剩一个标签页时只清空不删页。
        self._shortcut_ctrl_w = QShortcut(QKeySequence("Ctrl+W"), self)
        self._shortcut_ctrl_w.setContext(Qt.ApplicationShortcut)
        self._shortcut_ctrl_w.activated.connect(self._on_shortcut_close_tab)
        # Ctrl+Enter = 开始打印（2026-11-02 用户要求）。落点与右下角「▶ 开始打印」按钮
        # **完全等价**（同一个 _on_start_print：冻结页/空标签页/已在打印 都由它自己拦并记日志），
        # 不另写一份启动逻辑。ApplicationShortcut ⇒ 焦点在表格/页码输入框/日志区时都能用；
        # Keypad 的 Enter 也算（小键盘上按回车是常见习惯）。
        self._shortcuts_start_print = []
        for _key in ("Ctrl+Return", "Ctrl+Enter"):
            _sc = QShortcut(QKeySequence(_key), self)
            _sc.setContext(Qt.ApplicationShortcut)
            _sc.activated.connect(self._on_start_print)
            self._shortcuts_start_print.append(_sc)
        # Ctrl+Shift+T = 打开「📑 标签页管理」窗口（2026-10-30 用户要求），与点标签页那个
        # 数字（_tab_label.mousePressEvent）完全等价 —— 同一个落点 _show_tab_manager，
        # 不另写一份窗口代码。单独注册、**不并进上面的 _seq 循环**：那个循环的写法被
        # tests/verify_tab_arrow_shortcut.py 按出现次数钉住（== 2），塞进去会打破既有验收。
        self._shortcut_tab_manager = QShortcut(QKeySequence("Ctrl+Shift+T"), self)
        self._shortcut_tab_manager.setContext(Qt.ApplicationShortcut)
        self._shortcut_tab_manager.activated.connect(self._show_tab_manager)
        # ←/→ = 切换标签页（浏览器式习惯）。右端**不新建** —— 与「＋」按钮刻意不同：
        # 方向键是连按的键，误按一下就在最右侧凭空多出一个空标签页，操作员还得回头收拾。
        # 焦点在文本框/数字框里时让给控件（见 _focus_takes_arrow_keys），否则改不了页码/份数。
        self._shortcuts_switch_tab = []
        for _seq, _delta in (("Left", -1), ("Right", 1)):
            _sc = QShortcut(QKeySequence(_seq), self)
            _sc.setContext(Qt.ApplicationShortcut)
            _sc.activated.connect(lambda d=_delta: self._on_shortcut_switch_tab(d))
            self._shortcuts_switch_tab.append(_sc)
        # Ctrl+↑ / Ctrl+↓ = 选中文件整块上移 / 下移一格（Phase 1，2026-12-01）。
        # 单独注册、**不并进上面 ←/→ 那个循环**：那个循环的写法被
        # tests/verify_tab_arrow_shortcut.py 按出现次数钉住（构造 QShortcut 的那行必须恰好 2 处），
        # 所以这里换一个循环变量名，避免把那个计数顶成 3。
        self._shortcuts_move_row = []
        for _mv_seq, _d in (("Ctrl+Up", -1), ("Ctrl+Down", 1)):
            _sc = QShortcut(QKeySequence(_mv_seq), self)
            _sc.setContext(Qt.ApplicationShortcut)
            _sc.activated.connect(lambda d=_d: self._on_shortcut_move_row(d))
            self._shortcuts_move_row.append(_sc)
        # Ctrl+= / Ctrl+- = 选中文件的份数 +1 / −1（2026-12-11 用户需求）。
        # 为什么一个方向要登记好几条序列：**Qt 6 的快捷键匹配对修饰键是严格的**，而主键盘上
        # 「+」必须先按 Shift+= 才打得出来（Qt 报 Key_Plus+Shift），小键盘「+」不带 Shift
        # （Key_Plus + Keypad），等号键本身又是一条（Key_Equal）—— 只登记 "Ctrl+=" 的话，
        # 操作员按「Ctrl 和加号」大概率没反应（实测：Key_Plus+Ctrl+Shift 匹配不到 "Ctrl++"）。
        # 减号同理（"-" 与 Shift+"-" 打出的 "_"）。几条最终落到同一个处理函数，无歧义。
        self._shortcuts_copies = []
        for _cp_seq, _cp_delta in (("Ctrl+=", 1), ("Ctrl++", 1),
                                   ("Ctrl+Shift+=", 1), ("Ctrl+Shift++", 1),
                                   ("Ctrl+-", -1), ("Ctrl+Shift+-", -1),
                                   ("Ctrl+_", -1), ("Ctrl+Shift+_", -1)):
            _sc = QShortcut(QKeySequence(_cp_seq), self)
            _sc.setContext(Qt.ApplicationShortcut)
            _sc.activated.connect(lambda d=_cp_delta: self._on_shortcut_copies(d))
            self._shortcuts_copies.append(_sc)

        # 菜单建完了：按本地库里当前真实的未同步条数定一次「离线未同步订单」显隐
        # （此刻状态栏还没建，_refresh_offline_badge 只动菜单项；角标随后由
        #  _init_cloud_client → _refresh_offline_badge 补一次）
        self._refresh_offline_badge()



    def _setup_theme_menu(self, menu):
        """构建主题切换子菜单（单选模式）。"""
        from PySide6.QtGui import QActionGroup

        group = QActionGroup(self)
        group.setExclusive(True)

        for mode in [_GUI.MODE_SYSTEM, _GUI.MODE_LIGHT, _GUI.MODE_DARK]:
            action = QAction(_GUI.MODE_LABELS[mode], self)
            action.setCheckable(True)
            action.setData(mode)
            if mode == self._theme_manager.mode:
                action.setChecked(True)
            action.triggered.connect(self._on_theme_changed)
            group.addAction(action)
            menu.addAction(action)

    def _setup_top_bar(self, root: QVBoxLayout):
        """顶部：打印机选择 + 保留 PDF 选项。"""
        layout = QHBoxLayout()

        layout.addWidget(QLabel("打印机："))

        self._printer_combo = QComboBox()
        self._printer_combo.setMinimumWidth(200)
        _GUI._disable_combo_wheel(self._printer_combo)
        # 换选打印机 → 攒批入口的显隐/生效性随能力立刻变（2026-10：自动双面的机器不显示攒批）
        self._printer_combo.currentIndexChanged.connect(self._on_printer_selection_changed)
        layout.addWidget(self._printer_combo, 1)

        btn_refresh = QPushButton("")
        btn_refresh.setObjectName("btnRefreshPrinters")
        btn_refresh.setToolTip("刷新打印机列表")
        btn_refresh.setFixedSize(32, 32)
        btn_refresh.clicked.connect(self._on_refresh_printers)
        self._btn_refresh_printers = btn_refresh
        layout.addWidget(btn_refresh)

        layout.addWidget(QLabel("保存转换副本到桌面："))

        self._keep_temp_check = QComboBox()
        self._keep_temp_check.addItems(["否", "是"])
        self._keep_temp_check.setCurrentIndex(0)
        # S1-03（DS-06）：这是"把含顾客文档全文的 PDF 复制到桌面"的开关，桌面副本不受本工具
        # 生命周期清理保护 ⇒ 悬停可见后果、切到"是"时再弹一次确认（见 _on_keep_temp_changed）。
        self._keep_temp_check.setToolTip(_GUI.retention.KEEP_TEMP_WARNING)
        self._keep_temp_check.currentIndexChanged.connect(self._on_keep_temp_changed)
        _GUI._disable_combo_wheel(self._keep_temp_check)
        layout.addWidget(self._keep_temp_check)

        layout.addWidget(QLabel("  单面："))

        self._simplex_price_label = QLabel(f"{self._config.simplex_price:.2f} 元/张")
        self._simplex_price_label.setObjectName("readonlyPrice")
        layout.addWidget(self._simplex_price_label)

        layout.addWidget(QLabel("  双面："))

        self._duplex_price_label = QLabel(f"{self._config.duplex_price:.2f} 元/张")
        self._duplex_price_label.setObjectName("readonlyPrice")
        layout.addWidget(self._duplex_price_label)

        layout.addWidget(QLabel(" DPI："))

        self._render_dpi_combo = QComboBox()
        self._render_dpi_combo.addItems(["自动(设备原生)", "高速(200)", "标清(300)", "清晰(400)", "高清(600)"])
        _GUI._disable_combo_wheel(self._render_dpi_combo)
        self._render_dpi_combo.setToolTip(
            "自动(设备原生)：按打印机最终像素 1:1 渲染"
            "（最清晰、推荐，且不再吃 100MB/页内存）；"
            "其它档位是渲染分辨率上限，低于设备分辨率时会被放大一次（换速度）")
        self._render_dpi_combo.currentIndexChanged.connect(self._on_render_dpi_changed)
        layout.addWidget(self._render_dpi_combo)

        root.addLayout(layout)

        # ---- 第二行：标签页附加服务 ----
        row2 = QHBoxLayout()
        row2.setSpacing(6)

        # 标签页指示器：[状态徽标][标签页 N]
        # 口径与标签页选择器同源（见文件顶部 TAB_* 常量）：
        #   · 徽标是**固定宽度槽位**（📑 正常 / 🔒 已固定 / ⏸ 待人工翻纸）；
        #   · 文字标签**固定宽度**且只含「标签页 N」—— 数字位数变化（1→12）也不撑宽。
        # 旧写法把状态和说明都塞进这一个标签（`🔒 标签页 1（含双面：需人工翻纸）`）：
        # 文字一长，右边的 派送/地点/优先级/首页 整排被推走（与加减按钮同一类隐患）。
        # ⏸ 的完整说明改由 tooltip 承担（挂起那一刻的日志里也有原文，见 _hold_for_manual_duplex）。
        self._tab_scope_badge = QLabel("📑")
        self._tab_scope_badge.setObjectName("tabScopeBadge")
        self._tab_scope_badge.setAlignment(Qt.AlignCenter)
        self._tab_scope_badge.setFixedWidth(_GUI.TAB_BADGE_WIDTH)

        self._tab_scope_label = QLabel(f"标签页 {self._current_tab}")
        self._tab_scope_label.setObjectName("tabScopeLabel")
        self._tab_scope_label.setFixedWidth(_GUI.TAB_SCOPE_WIDTH)

        scope_row = QHBoxLayout()
        scope_row.setContentsMargins(0, 0, 0, 0)
        scope_row.setSpacing(2)
        scope_row.addWidget(self._tab_scope_badge)
        scope_row.addWidget(self._tab_scope_label)
        row2.addLayout(scope_row)
        row2.addSpacing(8)

        # —— 先创建所有控件 ——

        # 派送开关
        self._delivery_onoff_combo = QComboBox()
        self._delivery_onoff_combo.addItems(["否", "是"])
        _GUI._disable_combo_wheel(self._delivery_onoff_combo)
        self._delivery_onoff_combo.currentIndexChanged.connect(self._on_delivery_toggled)

        # 派送地点
        self._delivery_location_combo = QComboBox()
        self._delivery_location_combo.addItems(list(self._config.delivery_percentages.keys()))
        _GUI._disable_combo_wheel(self._delivery_location_combo)
        self._delivery_location_combo.currentIndexChanged.connect(self._on_delivery_location_changed)

        # 派送百分比（只读，价格统一在「收支统计 → 设置」维护）
        self._delivery_percent_label = QLabel("0%")
        self._delivery_percent_label.setObjectName("readonlyPrice")
        self._delivery_percent_label.setFixedWidth(44)

        # 优先程度（档位按业务顺序 低→中→高）
        self._urgency_combo = QComboBox()
        self._urgency_combo.addItems(_GUI._sort_urgency_keys(self._config.urgency_prices.keys()))
        _GUI._disable_combo_wheel(self._urgency_combo)
        self._urgency_combo.currentIndexChanged.connect(self._on_urgency_changed)

        # 优先级价格（只读）
        self._urgency_price_label = QLabel("0.00 元")
        self._urgency_price_label.setObjectName("readonlyPrice")
        self._urgency_price_label.setEnabled(False)

        # 首页开关
        self._cover_page_onoff_combo = QComboBox()
        self._cover_page_onoff_combo.addItems(["否", "是"])
        _GUI._disable_combo_wheel(self._cover_page_onoff_combo)
        self._cover_page_onoff_combo.currentIndexChanged.connect(self._on_cover_page_toggled)

        # 首页价格（只读；未勾选“是”时显示 0.00 元并置灰）
        self._cover_page_price_label = QLabel("0.00 元")
        self._cover_page_price_label.setObjectName("readonlyPrice")
        self._cover_page_price_label.setEnabled(False)

        # —— 派送/地点居左 + 优先级居右 + 首页居右 ——

        # Group 1: 派送（居左，最小宽度）
        g1 = QHBoxLayout()
        g1.setSpacing(2)
        g1.addWidget(QLabel("派送："))
        g1.addWidget(self._delivery_onoff_combo)
        row2.addLayout(g1)

        row2.addSpacing(12)

        # Group 2: 地点（居左，平分剩余空间）
        g2 = QHBoxLayout()
        g2.setSpacing(2)
        self._delivery_location_label = QLabel("地点：")
        g2.addWidget(self._delivery_location_label)
        g2.addWidget(self._delivery_location_combo)
        g2.addSpacing(8)   # 数字与下拉框隔开一个字符
        g2.addWidget(self._delivery_percent_label)
        g2.addStretch()
        row2.addLayout(g2, 1)

        # Group 3: 优先级（居右，平分剩余空间）
        g3 = QHBoxLayout()
        g3.setSpacing(2)
        g3.addStretch()
        g3.addWidget(QLabel("优先级："))
        g3.addWidget(self._urgency_combo)
        g3.addSpacing(8)   # 数字与下拉框隔开一个字符
        g3.addWidget(self._urgency_price_label)
        row2.addLayout(g3, 1)

        row2.addSpacing(12)

        # Group 4: 首页（居右，最小宽度）
        g4 = QHBoxLayout()
        g4.setSpacing(2)
        g4.addStretch()
        g4.addWidget(QLabel("首页："))
        g4.addWidget(self._cover_page_onoff_combo)
        g4.addSpacing(8)   # 数字与下拉框隔开一个字符
        g4.addWidget(self._cover_page_price_label)
        row2.addLayout(g4)

        # 初始状态：派送=否时整体禁用地点（标签 + 下拉 + 百分比）
        self._set_delivery_detail_enabled(False)

        root.addLayout(row2)

        # 统一输入框高度为下拉框高度（延迟到布局完成后测量实际高度）
        # ⚠ 量高度这件事只能在「已经排版」的状态下做，见 _normalize_input_heights 的注释：
        # 空启动（--start-minimized）时窗口从未 show，height() 是 QWidget 默认的 480，
        # 照它 setFixedHeight 会把 4 个下拉框钉成 480 高，整窗最小高度凭空 +893px
        # ——就是 2026-12-01「开机静默启动画面错乱」的根因。
        _GUI.QTimer.singleShot(0, self._normalize_input_heights)

    def _normalize_input_heights(self, attempt: int = 0) -> None:
        """把 DPI / 派送 / 优先级 / 首页 四个下拉框的高度对齐到「打印机」下拉框。

        硬约束：**只用已排版控件的实测高度**。空启动路径（`--start-minimized`，见 main.py）
        是「构造 → 直接收进托盘」，窗口从未 show，`_printer_combo.height()` 还是 QWidget
        的默认 480；照它 `setFixedHeight(480)` ⇒ 这两行的最小高度 +442/+451，整个 pane 的
        最小高度凭空 +893px（实测 350 → 1243），表格被压到 62px、顶栏错位、屏幕上出现一
        串 480 高的黑条，而且 fixed 高度是永久的 ⇒ 从托盘恢复多少次都不会自愈。
        未排版/量到的值明显离谱时退回 sizeHint（实测 29px，与排版后一致）；首次真正
        show 之后再校正一次（showEvent），保证可见后仍与打印机下拉框等高。
        """
        combo = getattr(self, "_printer_combo", None)
        if combo is None:
            return
        hint_h = combo.sizeHint().height()
        combo_h = combo.height()
        # 只有「可见 + 量到正常值」才采信实测高度；否则（从未 show / 被别的代码钉死了离谱值）
        # 一律退回 sizeHint。这里绝不采信 480 那种默认几何 —— 那正是错乱的源头。
        if not combo.isVisible() or combo_h <= 0 or combo_h > 200:
            combo_h = hint_h
        if combo_h <= 0 or combo_h > 200:
            # 样式/字体还没就绪（极端情况）：等下一拍再量，最多重试 20 次（约 2 秒）
            if attempt < 20:
                _GUI.QTimer.singleShot(100, lambda: self._normalize_input_heights(attempt + 1))
            return
        for sp in (getattr(self, "_render_dpi_combo", None),
                   getattr(self, "_delivery_onoff_combo", None),
                   getattr(self, "_urgency_combo", None),
                   getattr(self, "_cover_page_onoff_combo", None)):
            if sp is not None:
                sp.setFixedHeight(combo_h)

    def _setup_file_table(self) -> QWidget:
        """左侧：标签页选择器 + 文件列表表格。"""
        container = QWidget()
        layout = QVBoxLayout(container)
        layout.setContentsMargins(0, 0, 0, 0)
        layout.setSpacing(8)

        # ── 标签页选择器：[-] [N] [+] [状态徽标] ──
        tab_row = QHBoxLayout()
        tab_row.setContentsMargins(0, 0, 0, 0)
        tab_row.setSpacing(2)

        # 尺寸口径见文件顶部 TAB_* 常量：按钮/数字/徽标三者宽度恒定，
        # 徽标槽位**永远**是布局里的一员 ⇒ 状态出现/消失都不挪动 −/＋。
        self._tab_btn_minus = QPushButton("−")
        self._tab_btn_minus.setObjectName("tabBtnMinus")
        self._tab_btn_minus.setFixedSize(_GUI.TAB_SWITCH_BTN, _GUI.TAB_SWITCH_BTN)
        self._tab_btn_minus.setToolTip("上一个标签页（←）")
        self._tab_btn_minus.clicked.connect(lambda: self._switch_tab(-1))

        self._tab_label = QLabel(self._current_tab)
        self._tab_label.setObjectName("tabLabel")
        self._tab_label.setAlignment(Qt.AlignCenter)
        self._tab_label.setFixedSize(_GUI.TAB_NUM_WIDTH, _GUI.TAB_SWITCH_BTN)
        self._tab_label.setCursor(Qt.PointingHandCursor)
        self._tab_label.setToolTip("点击管理标签页（Ctrl+Shift+T）")
        font_tab = QFont(self.font()); font_tab.setPointSize(12); font_tab.setBold(True)
        self._tab_label.setFont(font_tab)
        # 点击标签数字 → 弹出标签页管理窗口（与 Ctrl+Shift+T 同一落点）
        self._tab_label.mousePressEvent = lambda e: self._show_tab_manager()

        self._tab_btn_plus = QPushButton("+")
        self._tab_btn_plus.setObjectName("tabBtnPlus")
        self._tab_btn_plus.setFixedSize(_GUI.TAB_SWITCH_BTN, _GUI.TAB_SWITCH_BTN)
        self._tab_btn_plus.setToolTip(
            "下一个标签页（→，到最右侧不新建）/ 新建标签页（Ctrl+T 或 Ctrl+N）")
        self._tab_btn_plus.clicked.connect(lambda: self._switch_tab(1))

        # 状态徽标：🔒 标签页已固定（打印完成）/ ⏸ 含双面、需人工翻纸 / 空 = 正常。
        # 放在 ＋ 按钮**之后**：加减数字是一组（−1＋），状态是这一组的旁注；
        # 徽标只占固定槽位、无状态时留空 —— 它的位置在 −/＋ 之后，无论显示什么都不会
        # 改变 −/＋ 的坐标（这也是它不放进数字标签里的原因）。
        self._tab_state_badge = QLabel("")
        self._tab_state_badge.setObjectName("tabStateBadge")
        self._tab_state_badge.setAlignment(Qt.AlignCenter)
        self._tab_state_badge.setFixedSize(_GUI.TAB_BADGE_WIDTH, _GUI.TAB_SWITCH_BTN)
        font_badge = QFont(self.font()); font_badge.setPointSize(12)
        self._tab_state_badge.setFont(font_badge)
        self._tab_state_badge.setToolTip("")

        self._tab_btn_cleanup_empty = QPushButton("空")
        self._tab_btn_cleanup_empty.setObjectName("tabBtnCleanupEmpty")
        self._tab_btn_cleanup_empty.setFixedHeight(_GUI.TAB_SWITCH_BTN)
        self._tab_btn_cleanup_empty.setToolTip("删除所有空标签页（不含当前）")
        self._tab_btn_cleanup_empty.clicked.connect(self._on_cleanup_empty_tabs)

        tab_row.addWidget(self._tab_btn_minus)
        tab_row.addWidget(self._tab_label)
        tab_row.addWidget(self._tab_btn_plus)
        tab_row.addWidget(self._tab_state_badge)
        tab_row.addWidget(self._tab_btn_cleanup_empty)
        tab_row.addStretch()

        # ── 订单时间（2026-11 用户需求 #7）──
        # 两个**只读**标签放在 stretch 之后（不挤占 −/+/🗑 按钮），右对齐贴着标签页工具条末端；
        # 窄窗口时 _TimeVariantsLabel 自动退化：完整 → 省略秒 → 只有日期（不撑破布局）。
        # 左边显示「首次添加」（TabSettings.first_added_at：本页第一次加进文件的时刻），
        # 右边「打印发起」（started_at）。原先是「订单创建」（created_at），但它和打印发起
        # 基本同时，看不出信息量（2026-11 用户反馈）；created_at 本身仍照旧记录并上报。
        self._tab_created_label = _GUI._TimeVariantsLabel()
        self._tab_created_label.setObjectName("tabTimeLabel")
        self._tab_created_label.setAttribute(Qt.WA_AlwaysShowToolTips, True)
        self._tab_created_label.setEnabled(False)
        self._tab_created_label.setToolTip(
            "本标签页第一次添加文件的时刻（固定不变，加过就一直显示这个时间）")
        self._tab_started_label = _GUI._TimeVariantsLabel()
        self._tab_started_label.setObjectName("tabTimeLabel")
        self._tab_started_label.setAttribute(Qt.WA_AlwaysShowToolTips, True)
        self._tab_started_label.setEnabled(False)
        self._tab_started_label.setToolTip(
            "本标签页订单第一次真正开始打印的时刻（重打/续打不再刷新）")
        _time_font = QFont()
        _time_font.setPointSize(9)
        # 两个标签之间留 8px：时间标签右侧紧贴工具条末端，左边界靠 stretch 推过去，
        # 互相之间不留空会连成「…09:12:33打印发起：…」这样一串。
        tab_row.addSpacing(10)
        for _i, _lbl in enumerate((self._tab_created_label, self._tab_started_label)):
            _lbl.setFont(_time_font)
            _lbl.setAlignment(Qt.AlignRight | Qt.AlignVCenter)
            if _i:
                tab_row.addSpacing(8)
            tab_row.addWidget(_lbl)
        self._tab_time_labels_ready = True

        layout.addLayout(tab_row)

        # 刷新标签页显示状态
        self._refresh_tab_display()

        # ── 文件表格 (v3.1 风格) ──
        self._table = _GUI.DropTableWidget()
        self._table.setColumnCount(8)
        self._table.setHorizontalHeaderLabels(["文件名", "份数", "单/双面", "页码范围", "页数", "方向", "引擎", "费用"])
        self._table.filesDropped.connect(self._on_files_dropped)
        # 内部拖动排序（Phase 1）：落点下标已在表格里换算好，这里只负责落地
        self._table.internalMove.connect(self._on_internal_move)
        self._table.setSelectionBehavior(QAbstractItemView.SelectRows)
        # 多选（2026-10）：Ctrl/Shift + 左键、以及鼠标拖框（rubber band）都能选多行；
        # 右键菜单的批量操作（移除选中 / 添加到新标签页）对**整片选区**生效。
        # Qt 原生行选择 + 拖框在 ExtendedSelection 下即可用，无需自绘选择框。
        self._table.setSelectionMode(QAbstractItemView.ExtendedSelection)
        # 关闭「拖出整行」的内部拖动：dragEnabled=True 时从行内按下拖动会被 Qt 判成
        # 内部拖动（拖出行/光标变禁止）而**不是**拖框选择 —— 手势冲突，拖框会失效。
        # 资源管理器拖进来的文件投放不受影响（DropTableWidget 自己处理 dragEnter/drop）。
        self._table.setDragEnabled(False)
        self._table.setVerticalScrollMode(QAbstractItemView.ScrollPerPixel)
        self._table.setHorizontalScrollMode(QAbstractItemView.ScrollPerPixel)
        _GUI._enable_smooth_scroll(self._table)
        self._table.setAlternatingRowColors(True)
        self._table.setEditTriggers(QAbstractItemView.NoEditTriggers)
        self._table.cellDoubleClicked.connect(self._on_table_double_click)
        # 回车打开（2026-12-11）：表格自己认键、发 openRequested（见 DropTableWidget.keyPressEvent）
        self._table.openRequested.connect(self._on_table_open_selected)
        self._table.verticalHeader().setVisible(False)

        hh = self._table.horizontalHeader()
        hh.setSectionResizeMode(self.COL_FILE, QHeaderView.Stretch)
        hh.setSectionResizeMode(self.COL_COPIES, QHeaderView.ResizeToContents)
        hh.setSectionResizeMode(self.COL_DUPLEX, QHeaderView.ResizeToContents)
        hh.setSectionResizeMode(self.COL_RANGE, QHeaderView.ResizeToContents)
        hh.setSectionResizeMode(self.COL_PAGES, QHeaderView.ResizeToContents)
        hh.setSectionResizeMode(self.COL_ORIENT, QHeaderView.ResizeToContents)
        hh.setSectionResizeMode(self.COL_ENGINE, QHeaderView.ResizeToContents)
        hh.setSectionResizeMode(self.COL_COST, QHeaderView.ResizeToContents)

        # 选中行变化 → 右侧编辑面板同步
        self._table.selectionModel().selectionChanged.connect(self._on_table_selection)
        # 顺序排查（2026-12-02）：同一个信号再挂一个**只写日志**的槽。不改
        # `_on_table_selection` 的既有行为（它同步右侧编辑面板），选中/取消/位置变化
        # 统一落到文件日志的 `[顺序]` 前缀（见 `_order_dbg_selection_event`）。
        self._table.selectionModel().selectionChanged.connect(self._order_dbg_selection_event)
        # 右键菜单
        self._table.setContextMenuPolicy(Qt.CustomContextMenu)
        self._table.customContextMenuRequested.connect(self._on_table_context_menu)

        layout.addWidget(self._table, 1)

        # ── 合计费用 ──
        total_row = QHBoxLayout()
        total_row.setContentsMargins(0, 0, 0, 0)
        total_row.setSpacing(8)
        # F9: 当前标签页订单号
        self._order_number_label = QLabel("未分配订单号")
        self._order_number_label.setObjectName("orderNumberLabel")
        total_row.addWidget(self._order_number_label)
        # 订单归属（v24）：订单号右侧 —— 归属管理员下拉 + 管理员自行打印勾选
        self._owner_label = QLabel("归属")
        self._owner_label.setObjectName("ownerLabel")
        total_row.addWidget(self._owner_label)
        self._owner_combo = QComboBox()
        self._owner_combo.setObjectName("ownerCombo")
        # 只允许从下拉选择（名单 = 收支清算成员管理中的成员），不允许直接输入
        self._owner_combo.setEditable(False)
        self._owner_combo.setFixedWidth(110)
        self._owner_combo.setToolTip("这笔订单属于谁（从下拉选择，名单与收支清算成员管理一致）")
        self._owner_combo.currentTextChanged.connect(self._on_owner_changed)
        # 无成员时下拉只有「(无成员)」一项：用户点击该项（含再次点击当前项）→ 弹添加成员引导
        self._owner_combo.activated.connect(self._on_owner_activated)
        # 弹出下拉时同步收支清算成员名单（与「收支清算 → 成员管理」保持一致）
        self._owner_combo_refresh_filter = _GUI._OwnerComboRefreshFilter(self._refresh_owner_names_from_cloud)
        self._owner_combo.view().viewport().installEventFilter(self._owner_combo_refresh_filter)
        total_row.addWidget(self._owner_combo)
        self._admin_print_check = _GUI.ThemedCheckBox("管理员自行打印", theme_manager=self._theme_manager)
        self._admin_print_check.setObjectName("adminPrintCheck")
        self._admin_print_check.setToolTip("勾选 = 这是管理员自己打印的订单，而不是顾客的订单")
        self._admin_print_check.toggled.connect(self._on_admin_print_toggled)
        total_row.addWidget(self._admin_print_check)
        total_row.addStretch()
        # 耗纸 / 预估打印时间（2026-11-28 用户要求）：贴在「合计」左侧 —— 下单前一眼看到
        # 这一单要出多少张纸、本机大概打多久。没有文件时整块隐藏（不占位）。
        self._print_estimate_label = QLabel("")
        self._print_estimate_label.setObjectName("printEstimateLabel")
        self._print_estimate_label.setAlignment(Qt.AlignRight | Qt.AlignVCenter)
        total_row.addWidget(self._print_estimate_label)
        total_row.addSpacing(10)
        self._total_label = QLabel("合计：¥0.00")
        self._total_label.setObjectName("totalCostLabel")
        self._total_label.setAlignment(Qt.AlignRight | Qt.AlignVCenter)
        total_row.addWidget(self._total_label)
        self._copy_total_btn = QPushButton("复制")
        self._copy_total_btn.setFixedWidth(96)
        self._copy_total_btn.clicked.connect(self._on_copy_total)
        self._copy_total_timer = _GUI.QTimer(self)
        self._copy_total_timer.setSingleShot(True)
        self._copy_total_timer.timeout.connect(self._reset_copy_button)
        total_row.addWidget(self._copy_total_btn)
        self._convert_workers: list[_GUI.ConvertWorker] = []
        # 转换单飞（2026-12-01）：(标签页, 文件路径) → 正在跑的那个 ConvertWorker。
        # 同一文件同时只允许一个转换线程，在飞时后来的请求只记一次 respin
        # （`_convert_respin`），等这一轮收尾再按最新参数跑一次。
        self._convert_inflight: dict[tuple, _GUI.ConvertWorker] = {}
        self._convert_respin: dict[tuple, int] = {}
        # 「版式已改、打印前要先重导」时被拦下的那次打印请求（导完自动续上，见
        # `_apply_render_dirty_gate` / `_maybe_resume_pending_start`）。
        self._pending_start_after_reconvert: dict | None = None
        # 每个 file_path 的自动重试次数（2026-11，见 _schedule_convert_retry）
        self._convert_retries: dict[str, int] = {}
        self._copy_detail_btn = QPushButton("复制计费明细")
        self._copy_detail_btn.setVisible(False)
        self._copy_detail_btn.clicked.connect(self._on_copy_detail)
        total_row.addWidget(self._copy_detail_btn)
        self._detail_toggle_btn = QPushButton("⏷")
        self._detail_toggle_btn.setObjectName("detailToggleBtn")
        self._detail_toggle_btn.setCheckable(True)
        self._detail_toggle_btn.setToolTip("展开计费明细")
        self._detail_toggle_btn.toggled.connect(self._on_toggle_detail)
        total_row.addWidget(self._detail_toggle_btn)
        layout.addLayout(total_row)

        # ── 添加文件按钮 ──
        btn_add = QPushButton("添加文件")
        btn_add.setObjectName("btnAddFiles")
        btn_add.clicked.connect(self._on_add_files)
        self._btn_add_files = btn_add
        layout.addWidget(btn_add)

        return container


    def _setup_edit_panel(self) -> QWidget:
        """右侧：选中任务的参数编辑面板。"""
        container = QWidget()
        layout = QVBoxLayout(container)
        layout.setContentsMargins(10, 0, 0, 0)
        layout.setSpacing(6)

        title = QLabel("任务参数")
        title.setObjectName("sectionLabel")
        layout.addWidget(title)

        # ---- 可滚动区域：空间不足时上下滑动，不压缩内容 ----
        scroll = QScrollArea()
        scroll.setWidgetResizable(True)
        scroll.setFrameShape(QScrollArea.NoFrame)
        _GUI._enable_smooth_scroll(scroll)

        scroll_content = QWidget()
        scroll_layout = QVBoxLayout(scroll_content)
        scroll_layout.setContentsMargins(0, 0, 0, 0)
        scroll_layout.setSpacing(8)

        gb = QGroupBox("编辑选中任务")
        self._edit_group = gb   # 多选时标题显示文件数（见 _on_table_selection）
        gl = QVBoxLayout(gb)
        gl.setSpacing(10)

        # 未选中任何文件时的空态提示（动态刷新：选中文件后隐藏，无选区时显示）
        self._edit_empty_hint = QLabel("请先在左侧选择文件")
        self._edit_empty_hint.setObjectName("sectionHint")
        self._edit_empty_hint.setWordWrap(True)
        self._edit_empty_hint.setMinimumWidth(0)
        self._edit_empty_hint.setSizePolicy(QSizePolicy.Ignored, QSizePolicy.Preferred)
        gl.addWidget(self._edit_empty_hint)

        # 份数
        label_copies = QLabel("份数：")
        self._label_copies = label_copies
        gl.addWidget(label_copies)
        self._edit_copies = _GUI.CounterWidget(_GUI.COPIES_MIN, _GUI.COPIES_MAX)
        self._edit_copies.valueChanged.connect(self._auto_apply_edit)
        gl.addWidget(self._edit_copies)

        # 对照（仅多份且物理面数 > 1 时动态显示）
        self._label_collate = QLabel("对照：")
        gl.addWidget(self._label_collate)
        self._edit_collate = QComboBox()
        self._edit_collate.addItems(list(_GUI.COLLATE_LABELS))
        self._edit_collate.setMinimumWidth(0)
        self._edit_collate.setSizePolicy(QSizePolicy.Ignored, QSizePolicy.Fixed)
        self._edit_collate.view().setMinimumWidth(176)
        self._edit_collate.setToolTip(
            "多份打印时的出纸顺序：\n"
            "对照（1,2,3 1,2,3）= 按份成套输出（默认）；\n"
            "非对照（1,1,1 2,2,2）= 同页连打（双面时按张连打）。")
        _GUI._disable_combo_wheel(self._edit_collate)
        self._edit_collate.currentIndexChanged.connect(self._auto_apply_edit)
        gl.addWidget(self._edit_collate)

        # 双面
        self._label_duplex = QLabel("单/双面：")
        gl.addWidget(self._label_duplex)
        self._edit_duplex = QComboBox()
        self._edit_duplex.addItems(["双面打印", "单面打印"])
        _GUI._disable_combo_wheel(self._edit_duplex)
        self._edit_duplex.currentIndexChanged.connect(self._auto_apply_edit)
        gl.addWidget(self._edit_duplex)
        # 打印机不支持自动双面时的说明（文案随打印机档案变，见 _update_duplex_label）
        # ⚠ 必须是**可换行、不参与最小宽度**的窄提示：早期写法把一整句中文塞进不换行的
        #   QLabel，它的 sizeHint（整行文字宽度）会直接把编辑面板的最小宽度撑得比可视区
        #   还宽 ⇒ 窄面板下整行被裁掉、只剩半句（2026-10-17 用户现场截图）。
        #   修法与同一面板的 selectedFileLabel / 备注框**同策略**：wordWrap + 水平
        #   QSizePolicy.Ignored + minimumWidth(0)（宽度完全由面板给，多出来的折行），
        #   颜色与字号交给主题 QSS（QLabel#duplexHint，深浅两套）。缩进 6px 对齐字段。
        self._edit_duplex_hint = QLabel("")
        self._edit_duplex_hint.setObjectName("duplexHint")
        self._edit_duplex_hint.setWordWrap(True)
        self._edit_duplex_hint.setSizePolicy(QSizePolicy.Ignored, QSizePolicy.Preferred)
        self._edit_duplex_hint.setMinimumWidth(0)
        self._edit_duplex_hint.setIndent(6)
        self._edit_duplex_hint.setVisible(False)
        gl.addWidget(self._edit_duplex_hint)

        # 双面模式（仅双面时可用）
        self._label_duplex_mode = QLabel("双面模式：")
        gl.addWidget(self._label_duplex_mode)
        self._edit_duplex_mode = QComboBox()
        self._edit_duplex_mode.addItems(["长边翻转", "短边翻转"])
        _GUI._disable_combo_wheel(self._edit_duplex_mode)
        self._edit_duplex_mode.currentIndexChanged.connect(self._auto_apply_edit)
        gl.addWidget(self._edit_duplex_mode)

        # 颜色模式（灰度 / 纯黑白 / 彩色；彩色按彩打单价计费）
        self._label_color_mode = QLabel("颜色模式：")
        gl.addWidget(self._label_color_mode)
        self._edit_color_mode = QComboBox()
        self._edit_color_mode.addItems(list(_GUI.COLOR_MODE_LABELS))
        self._edit_color_mode.setMinimumWidth(0)
        self._edit_color_mode.setSizePolicy(QSizePolicy.Ignored, QSizePolicy.Fixed)
        self._edit_color_mode.setToolTip(
            "灰度 = 保留灰度层次（默认，按黑白计费）；\n"
            "纯黑白 = 强制高对比度纯黑白文字（按黑白计费）；\n"
            "彩色 = 彩色输出（按彩打单价计费）。")
        _GUI._disable_combo_wheel(self._edit_color_mode)
        self._edit_color_mode.currentIndexChanged.connect(self._auto_apply_edit)
        gl.addWidget(self._edit_color_mode)

        self._edit_color_hint = QLabel("")
        self._edit_color_hint.setObjectName("duplexHint")
        self._edit_color_hint.setWordWrap(True)
        self._edit_color_hint.setSizePolicy(QSizePolicy.Ignored, QSizePolicy.Preferred)
        self._edit_color_hint.setMinimumWidth(0)
        self._edit_color_hint.setIndent(6)
        self._edit_color_hint.setVisible(False)
        gl.addWidget(self._edit_color_hint)

        # 每版页数（通用多页合一：仅 PDF / Word 系 / 纯文本显示）
        self._label_nup = QLabel("每版页数：")
        gl.addWidget(self._label_nup)
        self._edit_nup = QComboBox()
        self._edit_nup.addItems(list(_GUI.NUP_PANEL_LABELS))
        self._edit_nup.setMinimumWidth(0)
        self._edit_nup.setSizePolicy(QSizePolicy.Ignored, QSizePolicy.Fixed)
        self._edit_nup.view().setMinimumWidth(160)
        self._edit_nup.setToolTip(
            "将多页文档无损缩放到同一版纸面上（1/2/4/6/8/16 页合一）。\n"
            "计费与双面按拼版后的实际版数计算。")
        _GUI._disable_combo_wheel(self._edit_nup)
        self._edit_nup.currentIndexChanged.connect(self._auto_apply_edit)
        gl.addWidget(self._edit_nup)

        # ── 表格版式（2026-11 用户需求 #10）──────────────────────────────────
        # 只在选区里有表格（.xls/.xlsx）时出现，用上下两条分隔线与上面那组参数分开。
        # 面板**只收集参数**：真正的 PageSetup 由表格引擎在转换时写进**临时副本**
        # （xlsx_printer.export_to_pdf(print_options=...)），本工具从不改用户那份 xlsx。
        # 「任务自己的 xlsx_options」为空 = 跟随「选项 → 默认任务参数」那套全局默认；
        # 两处都没配过 ⇒ 引擎完全不碰 PageSetup（旧行为，版式逐像素不变）。
        self._xlsx_sep_top = QFrame()
        self._xlsx_sep_top.setFrameShape(QFrame.HLine)
        self._xlsx_sep_top.setFrameShadow(QFrame.Sunken)
        gl.addWidget(self._xlsx_sep_top)

        self._xlsx_box = QWidget()
        _xl = QVBoxLayout(self._xlsx_box)
        _xl.setContentsMargins(0, 0, 0, 0)
        _xl.setSpacing(6)

        self._label_xlsx = QLabel("表格版式")
        self._label_xlsx.setObjectName("sectionHint")
        self._label_xlsx.setWordWrap(True)
        _xl.addWidget(self._label_xlsx)

        _xform = QFormLayout()
        self._xform = _xform
        _xform.setContentsMargins(0, 0, 0, 0)
        _xform.setSpacing(6)
        # 排版口径：**标签在上、控件在下**，与面板其余模块（份数 / 单双面 / 双面模式 / DPI…）
        # 完全一致。旧写法是「标签在左、控件在右」：标签列（最长「页边距 上：」）和控件列的
        # 最小宽度叠在一起，模块最小宽度 248px，比面板里任何其它模块都宽 ⇒ 它单独决定了
        # 右侧面板的最小宽度，窗口一窄就从右边缘把内容裁掉（2026-11-03 用户现场截图）。
        # WrapAllRows 之后模块最小宽度 = max(标签, 控件) ≈ 其它模块的一行控件，不再撑宽面板
        # （验收：other/tests/verify_xlsx_panel.py ⑨「模块最小宽度与面板其它模块同量级」）。
        _xform.setRowWrapPolicy(QFormLayout.WrapAllRows)
        _xform.setFieldGrowthPolicy(QFormLayout.AllNonFixedFieldsGrow)
        _xform.setLabelAlignment(Qt.AlignLeft | Qt.AlignVCenter)
        # 控件一律「宽度听面板的」：下拉框按最长条目报最小宽度（「缩放」那档 155px），
        # 于是模块最小宽度仍然是 166、比面板里其它模块（最宽 DPI 126）都宽 ⇒ 面板一窄
        # 就轮到它被裁。与同一面板的 selectedFileLabel / 备注框**同策略**：水平
        # QSizePolicy.Ignored + minimumWidth(0)，宽度完全由面板给。
        def _fit_width(w: QWidget) -> QWidget:
            w.setMinimumWidth(0)
            w.setSizePolicy(QSizePolicy.Ignored, w.sizePolicy().verticalPolicy())
            return w
        # 纯输入框（2026-11-03 用户要求）：这一组数字全部去掉上下箭头 —— 数值范围、两位
        # 小数、「cm」后缀仍由 QDoubleSpinBox 保证，只是不再画那两个按钮（顺带每行省掉
        # ~16px 最小宽度，配合上面的两行式排版不再撑宽面板）。滚轮也一并禁掉：面板可滚动，
        # 滚轮压在数字框上原本会「滚一下就改页边距」并立刻写回任务。
        def _cm_spin(lo: float, hi: float, tip: str) -> QDoubleSpinBox:
            sp = QDoubleSpinBox()
            sp.setRange(lo, hi)
            sp.setDecimals(2)
            sp.setSingleStep(0.1)
            sp.setSuffix(" cm")
            sp.setToolTip(tip)
            _GUI._hide_spin_buttons(sp)
            _GUI._disable_spin_wheel(sp)
            sp.valueChanged.connect(self._auto_apply_edit)
            return sp

        # 页边距（cm）：与 Excel「页面布局 → 页边距」同名同序
        self._xlsx_margins: dict = {}
        for _key, _cap in (("margin_top_cm", "页边距 上"), ("margin_bottom_cm", "页边距 下"),
                           ("margin_left_cm", "页边距 左"), ("margin_right_cm", "页边距 右")):
            _sp = _cm_spin(0.0, 20.0, "表格打印的页边距（厘米）；只对表格文件生效")
            self._xlsx_margins[_key] = _sp
            _xform.addRow(_cap + "：", _sp)
        self._xlsx_header = _cm_spin(0.0, 10.0, "页眉距纸张上边缘的距离")
        _xform.addRow("页眉：", self._xlsx_header)
        self._xlsx_footer = _cm_spin(0.0, 10.0, "页脚距纸张下边缘的距离")
        _xform.addRow("页脚：", self._xlsx_footer)

        self._xlsx_orientation = _fit_width(_GUI._combo(_GUI.ORIENTATION_LABELS))
        _GUI._disable_combo_wheel(self._xlsx_orientation)
        self._xlsx_orientation.setToolTip("表格的纸张方向")
        self._xlsx_orientation.currentIndexChanged.connect(self._auto_apply_edit)
        _xform.addRow("纸张方向：", self._xlsx_orientation)

        self._xlsx_paper = _fit_width(_GUI._combo(_GUI.PAPER_SIZES))
        _GUI._disable_combo_wheel(self._xlsx_paper)
        self._xlsx_paper.setToolTip("表格的纸张大小；与全局默认纸张同源")
        self._xlsx_paper.currentIndexChanged.connect(self._auto_apply_edit)
        _xform.addRow("纸张大小：", self._xlsx_paper)

        # 居中行：两个复选框并排本来就报 166px（80+80+间距），比其它模块都宽；外面套一层
        # 「宽度听面板的」容器，换来整块不再决定面板最小宽度。上下叠放而不是并排：面板能拖到
        # 150px 视口，并排时每个复选框各要 80px，「垂直居中」会被切掉半个字（2026-11-03 截图）。
        _xlsx_center_row = _fit_width(QWidget())
        _xcenter = QVBoxLayout(_xlsx_center_row)
        _xcenter.setContentsMargins(0, 0, 0, 0)
        _xcenter.setSpacing(2)
        self._xlsx_center_h = _GUI.ThemedCheckBox("水平居中", theme_manager=self._theme_manager)
        self._xlsx_center_h.setToolTip("表格内容在纸张左右方向居中")
        self._xlsx_center_h.clicked.connect(self._auto_apply_edit)
        _xcenter.addWidget(self._xlsx_center_h)
        self._xlsx_center_v = _GUI.ThemedCheckBox("垂直居中", theme_manager=self._theme_manager)
        self._xlsx_center_v.setToolTip("表格内容在纸张上下方向居中")
        self._xlsx_center_v.clicked.connect(self._auto_apply_edit)
        _xcenter.addWidget(self._xlsx_center_v)
        _xform.addRow("居中：", _xlsx_center_row)

        self._xlsx_fit = _fit_width(_GUI._combo(_GUI.FIT_LABELS))
        _GUI._disable_combo_wheel(self._xlsx_fit)
        self._xlsx_fit.setToolTip("表格缩放方式；选「无缩放」时用下面的自定义百分比")
        self._xlsx_fit.currentIndexChanged.connect(self._on_xlsx_fit_changed)
        _xform.addRow("缩放：", self._xlsx_fit)

        self._xlsx_scale = QSpinBox()
        self._xlsx_scale.setRange(10, 400)
        self._xlsx_scale.setSingleStep(5)
        self._xlsx_scale.setSuffix(" %")
        self._xlsx_scale.setToolTip("自定义缩放百分比（只在缩放选「无缩放」时使用）")
        # 同上面那组 cm 输入：纯输入框，不画上下箭头，也不吃滚轮
        _GUI._hide_spin_buttons(self._xlsx_scale)
        _GUI._disable_spin_wheel(self._xlsx_scale)
        self._xlsx_scale.valueChanged.connect(self._auto_apply_edit)
        _xform.addRow("自定义缩放：", self._xlsx_scale)

        self._xlsx_range = _fit_width(_GUI._combo(_GUI.XLSX_RANGE_LABELS))
        _GUI._disable_combo_wheel(self._xlsx_range)
        self._xlsx_range.setToolTip(
            "表格打印范围（活动工作表 = 尊重文件里的打印区域 / 整个工作簿 / "
            "忽略打印区域 = 清掉打印区域、按已用区域打 / 选定区域 = 只打下面填的那块区域）")
        self._xlsx_range.currentIndexChanged.connect(self._on_xlsx_range_changed)
        _xform.addRow("打印范围：", self._xlsx_range)

        # 选定区域（2026-11-06 按用户要求加回；小印智能助手也会直接填这一项）：
        # Excel 的「选区」是会话内高亮状态、不存进文件，无人值守 COM 拿不到 —— 所以这里
        # 收的是**地址文本**（A1 或带表名），引擎把它写进临时副本的 PrintArea，源文件不动。
        # 留空/写错时不替用户猜（不拿 UsedRange 顶替），引擎会记「该项未生效」并提示。
        # 但**空框**要预填文件默认区域（2026-11-07 用户要求）：_prefill_xlsx_selection 只在
        # 切到本档且框为空时填一次，填的是文件自己的区域，用户/助手填过的一律不动。
        self._xlsx_selection = _fit_width(QLineEdit())
        self._xlsx_selection.setPlaceholderText("A1:F20 或 Sheet1!A1:F20")
        self._xlsx_selection.setClearButtonEnabled(True)
        self._xlsx_selection.setToolTip(
            "只打印这块区域，例：A1:F20（当前工作表）/ Sheet1!A1:F20（指定工作表）/ "
            "A1:B2,D5:E9（多块区域，逗号分隔）。\n"
            "打印范围选「选定区域」时才生效；区域写错/为空时按文件原有打印区域导出并在日志里提示。\n"
            "小印智能助手可经接口直接填这一项（xlsx_options.selection）。\n"
            "切到本档时若框还空着，会自动填入这个文件默认的区域（文件自带的打印区域，"
            "没有则填已用区域），可随手改。")
        self._xlsx_selection.textChanged.connect(self._on_xlsx_selection_edited)
        self._xlsx_selection.editingFinished.connect(self._on_xlsx_selection_committed)
        _xform.addRow("选定区域：", self._xlsx_selection)

        # 工作表（2026-11-03 用户需求）：默认「跟随文件的活动工作表」，即与在 Excel 里直接
        # Ctrl+P 打出来的那张表一致 —— 没改过这一项的老用户出纸与改动前逐字节相同。
        # 选项列表来自**文件本身**（xlsx_printer.list_worksheet_names 只解 zip 读表名，
        # 不启动 Excel：COM 起一个实例要好几秒，下拉框等不起）；没选中表格、或 .xls 老格式
        # 读不出表名时只剩"跟随"一项。必须复用 _fit_width，否则最长的表名（Excel 上限 31
        # 字符）会把面板最小宽度顶回 166+，整块面板被挤到出横向滚动条。
        self._xlsx_worksheet = _fit_width(_GUI._combo([_GUI.XLSX_WORKSHEET_FOLLOW_LABEL]))
        _GUI._disable_combo_wheel(self._xlsx_worksheet)
        self._xlsx_worksheet.setToolTip(
            "这张表格要打哪个工作表（列表就是这个文件里有的表）。"
            "默认「跟随文件」= 打文件上次保存时的那张活动工作表，与在 Excel 里直接打印一致；"
            "打印范围选「整个工作簿」时本项不生效（打全部表）。")
        self._xlsx_worksheet.currentIndexChanged.connect(self._auto_apply_edit)
        _xform.addRow("工作表：", self._xlsx_worksheet)
        _xl.addLayout(_xform)

        # 应用并重新转换（2026-12-01 用户需求）：改了版式不会当场重导（拖动数字框就
        # 重导一次整表太贵），这里给一个显式入口；不点也行 —— 「开始打印」前会静默补一次。
        self._xlsx_reconvert_btn = QPushButton("⟳ 应用并重新转换")
        self._xlsx_reconvert_btn.setObjectName("xlsxReconvertBtn")
        self._xlsx_reconvert_btn.setToolTip(
            "按当前版式重新导出这张表格的 PDF，并刷新页数/方向/费用。\n"
            "不改也可以：点「开始打印」时会先按新参数自动重导一次。\n"
            "只重转当前标签页里选中的表格；一个都没选就重转所有待应用的表格。")
        self._xlsx_reconvert_btn.clicked.connect(self._on_xlsx_reconvert_clicked)
        _xl.addWidget(self._xlsx_reconvert_btn)

        self._xlsx_follow_btn = QPushButton("跟随默认")
        self._xlsx_follow_btn.setToolTip("清掉这个任务自己的版式设置，改用「选项 → 设置… → 默认任务参数」里那套")
        self._xlsx_follow_btn.clicked.connect(self._on_xlsx_follow_default)
        _xl.addWidget(self._xlsx_follow_btn)

        self._xlsx_note = QLabel("")
        self._xlsx_note.setObjectName("sectionHint")
        self._xlsx_note.setWordWrap(True)
        self._xlsx_note.setVisible(False)
        _xl.addWidget(self._xlsx_note)
        gl.addWidget(self._xlsx_box)

        self._xlsx_sep_bottom = QFrame()
        self._xlsx_sep_bottom.setFrameShape(QFrame.HLine)
        self._xlsx_sep_bottom.setFrameShadow(QFrame.Sunken)
        gl.addWidget(self._xlsx_sep_bottom)

        # 默认整块隐藏（没有表格选中时不该占位置）
        for _w in (self._xlsx_sep_top, self._xlsx_box, self._xlsx_sep_bottom):
            _w.setVisible(False)

        # 表格版式面板里"能被禁用"的控件（供 _sync_xlsx_panel / _sync_edit_enabled 统一置灰）
        self._xlsx_widgets = [
            self._label_xlsx,
            self._xlsx_header, self._xlsx_footer,
            self._xlsx_orientation, self._xlsx_paper,
            self._xlsx_center_h, self._xlsx_center_v,
            self._xlsx_fit, self._xlsx_scale, self._xlsx_range,
            self._xlsx_selection,
            self._xlsx_worksheet,
            self._xlsx_reconvert_btn,
            self._xlsx_follow_btn,
        ]
        self._xlsx_widgets.extend(list(self._xlsx_margins.values()))

        # ── 演示文稿版式（2026-12 用户需求：打印板式与讲义配置）─────────────────
        # 只在选区里有演示文稿（.ppt/.pptx）时出现。面板只收集参数，真正的导出由
        # ppt_printer 在临时副本上做（PowerPoint / WPS 演示原生导出），源文件不动。
        self._ppt_sep_top = QFrame()
        self._ppt_sep_top.setFrameShape(QFrame.HLine)
        self._ppt_sep_top.setFrameShadow(QFrame.Sunken)
        gl.addWidget(self._ppt_sep_top)

        self._ppt_box = QWidget()
        _pl = QVBoxLayout(self._ppt_box)
        _pl.setContentsMargins(0, 0, 0, 0)
        _pl.setSpacing(6)

        self._label_ppt = QLabel("演示文稿版式")
        self._label_ppt.setObjectName("sectionHint")
        self._label_ppt.setWordWrap(True)
        _pl.addWidget(self._label_ppt)

        _pform = QFormLayout()
        self._pform = _pform
        _pform.setContentsMargins(0, 0, 0, 0)
        _pform.setSpacing(6)
        _pform.setRowWrapPolicy(QFormLayout.WrapAllRows)
        _pform.setFieldGrowthPolicy(QFormLayout.AllNonFixedFieldsGrow)
        _pform.setLabelAlignment(Qt.AlignLeft | Qt.AlignVCenter)

        self._ppt_layout = _fit_width(_GUI._combo(_GUI.PPT_LAYOUT_PANEL_LABELS))
        _GUI._disable_combo_wheel(self._ppt_layout)
        self._ppt_layout.setToolTip(
            "演示文稿的打印内容：幻灯片（可在下方选每页 1/2/3/4/6/9 张）/ 备注页 / 大纲。\n"
            "由 PowerPoint 或 WPS 演示原生导出；LibreOffice 兜底只支持整页幻灯片。")
        self._ppt_layout.currentIndexChanged.connect(self._on_ppt_layout_changed)
        _pform.addRow("打印内容：", self._ppt_layout)

        self._ppt_spp = _fit_width(_GUI._combo(_GUI.PPT_SLIDES_PER_PAGE_LABELS))
        _GUI._disable_combo_wheel(self._ppt_spp)
        self._ppt_spp.setToolTip("每页放置的幻灯片张数（1 张 = 整页幻灯片，2~9 张 = 讲义排布）")
        self._ppt_spp.currentIndexChanged.connect(self._on_ppt_spp_changed)
        _pform.addRow("每页幻灯片数：", self._ppt_spp)

        self._ppt_order = _fit_width(_GUI._combo(_GUI.PPT_ORDER_LABELS))
        _GUI._disable_combo_wheel(self._ppt_order)
        self._ppt_order.setToolTip(
            "多张幻灯片的排列顺序：水平 = 先左右再上下；垂直 = 先上下再左右（每页 4/6/9 张时生效）")
        self._ppt_order.currentIndexChanged.connect(self._auto_apply_edit)
        _pform.addRow("排列顺序：", self._ppt_order)

        self._ppt_orientation = _fit_width(_GUI._combo(_GUI.PPT_ORIENTATION_LABELS))
        _GUI._disable_combo_wheel(self._ppt_orientation)
        self._ppt_orientation.setToolTip(
            "多张幻灯片/备注页/大纲的纸张方向：自动 = 沿用文件设置；纵向 / 横向 = 显式指定")
        self._ppt_orientation.currentIndexChanged.connect(self._auto_apply_edit)
        _pform.addRow("纸张方向：", self._ppt_orientation)

        self._ppt_frame = _GUI.ThemedCheckBox("幻灯片加框", theme_manager=self._theme_manager)
        self._ppt_frame.setToolTip(
            "给每张幻灯片加一圈边框（WPS 原生支持；PowerPoint 由本工具导出后补画）")
        self._ppt_frame.clicked.connect(self._auto_apply_edit)
        _pform.addRow("", self._ppt_frame)

        self._ppt_hidden = _GUI.ThemedCheckBox("打印隐藏幻灯片", theme_manager=self._theme_manager)
        self._ppt_hidden.setToolTip(
            "把文件里设为「隐藏」的幻灯片也导出（只对本次导出的临时副本取消隐藏，不改原文件）")
        self._ppt_hidden.clicked.connect(self._auto_apply_edit)
        _pform.addRow("", self._ppt_hidden)
        _pl.addLayout(_pform)

        self._ppt_reconvert_btn = QPushButton("⟳ 应用并重新转换")
        self._ppt_reconvert_btn.setObjectName("pptReconvertBtn")
        self._ppt_reconvert_btn.setToolTip(
            "按当前演示文稿版式重新导出这份 PDF，并刷新页数/方向/费用。\n"
            "不改也可以：点「开始打印」时会先按新参数自动重导一次。\n"
            "只重转当前标签页里选中的演示文稿；一个都没选就重转所有待应用的演示文稿。")
        self._ppt_reconvert_btn.clicked.connect(self._on_ppt_reconvert_clicked)
        _pl.addWidget(self._ppt_reconvert_btn)

        self._ppt_follow_btn = QPushButton("跟随默认")
        self._ppt_follow_btn.setToolTip(
                    "清掉这个任务自己的演示文稿版式，改用「选项 → 设置… → 默认任务参数 → 演示文稿」里那套")
        self._ppt_follow_btn.clicked.connect(self._on_ppt_follow_default)
        _pl.addWidget(self._ppt_follow_btn)

        self._ppt_note = QLabel("")
        self._ppt_note.setObjectName("sectionHint")
        self._ppt_note.setWordWrap(True)
        self._ppt_note.setVisible(False)
        _pl.addWidget(self._ppt_note)
        gl.addWidget(self._ppt_box)

        self._ppt_sep_bottom = QFrame()
        self._ppt_sep_bottom.setFrameShape(QFrame.HLine)
        self._ppt_sep_bottom.setFrameShadow(QFrame.Sunken)
        gl.addWidget(self._ppt_sep_bottom)

        for _w in (self._ppt_sep_top, self._ppt_box, self._ppt_sep_bottom):
            _w.setVisible(False)

        self._ppt_widgets = [
            self._label_ppt,
            self._ppt_layout, self._ppt_spp, self._ppt_order, self._ppt_orientation,
            self._ppt_frame, self._ppt_hidden,
            self._ppt_reconvert_btn, self._ppt_follow_btn,
        ]

        # ── 封面单独打印（2026-11-02 用户需求）────────────────────────────────
        # 设计初衷：一份 31 页的习题想「第 1 页封面单面、2-31 页双面」。旧办法是在两个
        # 标签页里分别打 1 与 2-31（两个订单、两次计费）。这里做成一个开关：
        # 勾上 → 下面出现第二个"页码选择器"，填**要单面打的页**；其余页照旧两页一张纸。
        # 允许单面页与双面页互相穿插（例如 1 单面 / 2-15 双面 / 16-23 单面 / 24-31 双面），
        # 但不允许重叠 —— 一页不可能既单面又双面，重叠由两处拦住：
        #   ① 本控件自己的行与行之间（RangeListWidget._check_all，红框 + 不可打印）
        #   ② 与「页码范围」求交后静默忽略越界页（`printer_config.simplex_page_set`）
        # 页序/空白占位页全部交给 manual_duplex.file_plans_for_pages（唯一真相）。
        self._edit_simplex = _GUI.ThemedCheckBox("封面单独打印",
                                            theme_manager=self._theme_manager)
        self._edit_simplex.setToolTip(
            "勾上后，下面填写的页每页各占一张纸、背面留空（= 按单面纸计费），其余页两页一张纸。\n"
            "典型用法：填 1 —— 第 1 页封面单面、其余双面。可以填多段，例如 1,16-23。\n"
            "这些页必须落在「页码范围」之内；单面页与双面页可以互相穿插。\n"
            "勾上后本单由程序自己分两趟打（全程单面 + 中途人工翻一次纸），因为相邻两页\n"
            "不再是同一张纸的两面，驱动自己配对会把封面和正文配到一张纸上。")
        self._edit_simplex.clicked.connect(self._on_simplex_toggled)
        gl.addWidget(self._edit_simplex)

        self._edit_simplex_pages = _GUI.RangeListWidget()
        self._edit_simplex_pages.rangesChanged.connect(self._auto_apply_edit)
        self._edit_simplex_pages.setVisible(False)
        gl.addWidget(self._edit_simplex_pages)

        # 页码范围
        self._label_range = QLabel("页码范围：")
        gl.addWidget(self._label_range)
        self._edit_page_range = _GUI.RangeListWidget()
        self._edit_page_range.rangesChanged.connect(self._auto_apply_edit)
        gl.addWidget(self._edit_page_range)

        # 末尾空白页（2026-10-28 用户需求）：只在**检测到**末尾有空白页时可用。
        # 勾上 = 把那几页从本次打印里排掉（排除动作落到 page_range 上，计费/双面配对/
        # 进度条自然跟着变）；默认**不排** —— 白纸也是钱，得让操作员看见再决定。
        self._edit_blank_tail = _GUI.ThemedCheckBox("排除末尾空白页",
                                            theme_manager=self._theme_manager)
        self._edit_blank_tail.setToolTip(
            "把文件末尾的空白页从本次打印里排掉（页数、费用、双面配对同步按排除后算）。\n"
            "只有检测到末尾有空白页时才可用；取消勾选即恢复。")
        self._edit_blank_tail.clicked.connect(self._on_blank_tail_toggled)
        gl.addWidget(self._edit_blank_tail)

        # 打印引擎（Word 系：Word / WPS / LibreOffice；演示文稿系：PowerPoint / WPS 演示 / LibreOffice）
        self._label_engine = QLabel("PDF转换引擎：")
        gl.addWidget(self._label_engine)
        self._edit_engine = QComboBox()
        self._edit_engine.addItems(["Word", "WPS", "LibreOffice"])
        self._edit_engine.view().setMinimumWidth(196)
        self._engine_dropdown_kind = ""
        _GUI._disable_combo_wheel(self._edit_engine)
        self._edit_engine.currentIndexChanged.connect(self._auto_apply_edit)
        gl.addWidget(self._edit_engine)
        # 引擎可用性**按需**刷新：不再启动时探测（2026-10-24 现场：旧探测会 Dispatch
        # 用户正在用的 Word 并 Quit 掉它）。首次选中 Word/演示文稿重建下拉时会调
        # _refresh_engine_availability / _refresh_ppt_engine_availability；探测完全不碰 COM。

        # 渲染质量（逐文件）
        label_dpi = QLabel("DPI：")
        self._label_dpi = label_dpi
        gl.addWidget(label_dpi)
        self._edit_dpi = QComboBox()
        self._edit_dpi.addItems(["跟随全局(默认)", "高速(200)", "标清(300)", "清晰(400)", "高清(600)"])
        _GUI._disable_combo_wheel(self._edit_dpi)
        self._edit_dpi.currentIndexChanged.connect(self._auto_apply_edit)
        gl.addWidget(self._edit_dpi)

        # 打印缩放（2026-11-18 用户需求）：用户在 Windows 驱动对话框里看到的那一组
        # 「缩放(%)：调整为可打印区域大小 / 实际大小 / 自定义」。**这一行是全局设置**，
        # 不是逐文件参数 —— 一批里的多份文件常常被合并成一个 PDF 一次打印（`_print_merged_group`），
        # 物理缩放在一次 print_pdf 里只能有一个值，做成分文件就会出现"同一张纸正反面尺度不同"。
        # 所以它不走 `_auto_apply_edit`（不写 job），改的是 PrinterConfig，下一批打印生效；
        # 与「选项 → 打印缩放…」对话框是同一份配置的两个入口（互相实时同步）。
        self._label_scale = QLabel("缩放：")
        gl.addWidget(self._label_scale)
        self._scale_row_widget = QWidget()
        _scale_row = QHBoxLayout(self._scale_row_widget)
        _scale_row.setContentsMargins(0, 0, 0, 0)
        _scale_row.setSpacing(6)
        self._edit_scale_mode = QComboBox()
        self._edit_scale_mode.addItems(list(_GUI.SCALE_PANEL_LABELS))
        _GUI._disable_combo_wheel(self._edit_scale_mode)
        # 面板最窄被拖到 ~180px：下拉按可用宽度收缩、但保底 60px，
        # 否则按最长项要 ~200px，会把整个编辑面板的最小宽度顶回 240px 以上
        # —— verify_duplex_hint_layout 量的就是这个。
        # 2026-11-18 用户反馈「文字和数字的比例不对，文字要大一些」：数字框改成固定窄框
        # （`_edit_scale_percent` 只有 "100 %" 几个字符），剩下的宽度全给下拉 —— 否则
        # 下拉连"适合可打印区"都显示不全（现场截图里只剩「适合」+ 省略号）。
        self._edit_scale_mode.setMinimumWidth(60)
        self._edit_scale_mode.setSizeAdjustPolicy(
            QComboBox.AdjustToMinimumContentsLengthWithIcon)
        self._edit_scale_mode.setMinimumContentsLength(4)
        self._edit_scale_mode.setSizePolicy(QSizePolicy.Expanding, QSizePolicy.Fixed)
        # 弹层列表单独放宽：合上时下拉可能还剩省略号，但点开必须能看全整句
        # （2026-11-18 第二次反馈「继续加大文字所占的比例」—— 文字区优先，数字只能占最窄）。
        self._edit_scale_mode.view().setMinimumWidth(176)
        _scale_row.addWidget(self._edit_scale_mode, 1)
        self._edit_scale_percent = QSpinBox()
        self._edit_scale_percent.setRange(_GUI.SCALE_PERCENT_MIN, _GUI.SCALE_PERCENT_MAX)
        self._edit_scale_percent.setSingleStep(5)
        self._edit_scale_percent.setSuffix("%")
        self._edit_scale_percent.setAlignment(Qt.AlignCenter)
        self._edit_scale_percent.setMinimumWidth(0)
        # 数字框固定成"刚好放下 400%"的窄框：宽度不再随面板伸缩，
        # 面板变窄时省下来的像素全部归下拉文字（比例 2.5:1 以上）。
        self._edit_scale_percent.setFixedWidth(64)
        # keyboardTracking=False：逐字输入（1 → 15 → 150）不逐位夹到下限/触发落盘，
        # 只有回车/失焦/点上下箭头才发一次 valueChanged。
        self._edit_scale_percent.setKeyboardTracking(False)
        _GUI._disable_spin_wheel(self._edit_scale_percent)
        _GUI._hide_spin_buttons(self._edit_scale_percent)
        _scale_row.addWidget(self._edit_scale_percent, 0)
        gl.addWidget(self._scale_row_widget)
        self._label_scale_hint = QLabel("")
        self._label_scale_hint.setObjectName("sectionHint")
        self._label_scale_hint.setWordWrap(True)
        # 与 duplexHint / selectedFileLabel 同策略：折行 + 水平 Ignored + 最小宽 0，
        # 否则这句说明会把编辑面板的最小宽度撑起来（窄面板下就是"整句被裁掉"）
        self._label_scale_hint.setMinimumWidth(0)
        self._label_scale_hint.setSizePolicy(QSizePolicy.Ignored, QSizePolicy.Preferred)
        gl.addWidget(self._label_scale_hint)
        self._edit_scale_mode.currentIndexChanged.connect(self._on_scale_edit_changed)
        self._edit_scale_percent.valueChanged.connect(self._on_scale_edit_changed)
        # 启动时没有选中文件 ⇒ 先灰着并隐藏（_on_table_selection 选中文稿后再显示放开）
        self._scale_row_usable = False
        self._scale_row_visible = False
        self._set_scale_edit_enabled(False)

        # 图片方向（仅图片文件可用）：auto=自动 / landscape=横向 / portrait=竖向
        self._label_img_orientation = QLabel("图片方向：")
        gl.addWidget(self._label_img_orientation)
        self._edit_img_orientation = QComboBox()
        self._edit_img_orientation.addItems(["自动方向", "横向", "竖向"])
        _GUI._disable_combo_wheel(self._edit_img_orientation)
        self._edit_img_orientation.currentIndexChanged.connect(self._auto_apply_edit)
        gl.addWidget(self._edit_img_orientation)

        gl.addStretch()

        # 统一管理：无选中任务时全部禁用
        self._edit_widgets = [
            label_copies, self._edit_copies,
            self._label_collate, self._edit_collate,
            self._label_duplex, self._edit_duplex,
            self._label_duplex_mode, self._edit_duplex_mode,
            self._label_color_mode, self._edit_color_mode,
            self._label_nup, self._edit_nup,
            self._edit_simplex, self._edit_simplex_pages,
            self._label_range, self._edit_page_range,
            self._edit_blank_tail,
            self._label_engine, self._edit_engine,
            label_dpi, self._edit_dpi,
            self._label_img_orientation, self._edit_img_orientation,
        ]
        # 表格版式那组控件一起纳入统一置灰（选中非表格文件时它们整块是隐藏的）
        self._edit_widgets.extend(getattr(self, "_xlsx_widgets", None) or [])
        # 演示文稿版式那组控件同样纳入统一置灰
        self._edit_widgets.extend(getattr(self, "_ppt_widgets", None) or [])
        for w in self._edit_widgets:
            w.setEnabled(False)
        # 启动时未选中任何文件：不适用控件直接隐藏，仅保留空态提示
        self._clear_edit_panel()

        scroll_layout.addWidget(gb)

        # 当前选中文件信息（未选中时不占位置显示空态小字）
        self._selected_file_label = QLabel("")
        self._selected_file_label.setObjectName("selectedFileLabel")
        self._selected_file_label.setWordWrap(True)
        self._selected_file_label.setVisible(False)
        # 水平尺寸策略 Ignored：不因内容（长路径）撑宽右侧面板，宽度由布局/视口决定
        self._selected_file_label.setSizePolicy(QSizePolicy.Ignored, QSizePolicy.Preferred)
        scroll_layout.addWidget(self._selected_file_label)

        scroll_layout.addStretch()
        scroll.setWidget(scroll_content)

        # ── 备注：右侧面板下半部分常驻区域，与上方任务参数用垂直分隔条隔开（高度可拖拽调节）──
        remark_gb = QGroupBox("备注")
        remark_gl = QVBoxLayout(remark_gb)
        remark_gl.setContentsMargins(8, 8, 8, 8)
        self._label_remark = QLabel("")
        self._label_remark.setWordWrap(True)
        self._label_remark.setObjectName("sectionHint")
        self._label_remark.setVisible(False)
        remark_gl.addWidget(self._label_remark)
        self._edit_remark = QPlainTextEdit()
        self._edit_remark.setPlaceholderText("添加订单备注（选填，最多 100 字）")
        self._edit_remark.setToolTip("订单备注（选填，最多 100 字；云端订单自动同步）")
        # 宽度修复：QPlainTextEdit 默认 sizeHint 有较大的最小宽度，会把右侧面板强制撑宽；
        # 设最小宽度 0 + 水平 Ignored（宽度完全由面板布局决定，与 selected_file_label 同策略）
        self._edit_remark.setMinimumWidth(0)
        self._edit_remark.setSizePolicy(QSizePolicy.Ignored, QSizePolicy.Expanding)
        self._edit_remark.textChanged.connect(self._on_remark_edited)
        remark_gl.addWidget(self._edit_remark, 1)

        # 垂直分隔条：上方任务参数（可滚动） + 下方备注（常驻），高度由用户拖拽调节
        v_splitter = QSplitter(Qt.Vertical)
        v_splitter.addWidget(scroll)
        v_splitter.addWidget(remark_gb)
        v_splitter.setStretchFactor(0, 1)
        v_splitter.setStretchFactor(1, 0)
        v_splitter.setCollapsible(1, False)  # 备注区不可折叠（常驻）
        v_splitter.setSizes([580, 60])       # 初始：参数区占满，备注区约两行（≈60px），可拖拽调高
        layout.addWidget(v_splitter, 1)

        # 最小宽度：右侧面板的最小宽度必须 ≥「滚动内容的最小宽度 + 竖滚动条 + 边框」。
        # 旧代码把最小宽度砍到 `_hint_w // 2`（为了多给左侧文件表格腾空间），代价是面板拖到
        # 最窄时视口只剩 134px、而内容要 148px ⇒ 底部冒出横向滚动条（2026-11-03 用户现场）。
        # 现在改成「内容真需要多少就多少」，并在显隐变化后重算（见 _sync_edit_panel_min_width）。
        self._edit_scroll = scroll
        self._edit_scroll_content = scroll_content
        self._edit_panel = container
        self._sync_edit_panel_min_width()

        return container

    def _sync_edit_panel_min_width(self) -> None:
        """把右侧任务参数面板的最小宽度对齐到「内容真正需要的最小宽度」。

        为什么不用 `minimumSizeHint().width() // 2` 那种写法：面板是可滚动区域，砍半之后
        内容比视口宽，Qt 就画一条横向滚动条 —— 参数面板变最窄时底部永远挂着一条，
        看起来像布局坏了。表格版式模块（仅表格文件）出现/消失会改变内容最小宽度，
        所以表选择变化时也要重算一次。"""
        content = getattr(self, "_edit_scroll_content", None)
        scroll = getattr(self, "_edit_scroll", None)
        panel = getattr(self, "_edit_panel", None)
        if content is None or scroll is None or panel is None:
            return
        lay = content.layout()
        if lay is not None:
            lay.invalidate()   # 显隐刚变过：先让布局重新算，minimumSizeHint 才是新的
            lay.activate()
        # 面板减去滚动视口的那部分宽度 = 面板布局左右边距 + 滚动区边框 + 竖向滚动条。
        # 少算这几像素就会在最窄时冒横向滚动条，所以再留 2px 给不同 DPI 的取整。
        margin = 0
        panel_lay = panel.layout()
        if panel_lay is not None:
            m = panel_lay.contentsMargins()
            margin = m.left() + m.right()
        chrome = (margin
                  + scroll.frameWidth() * 2
                  + scroll.verticalScrollBar().sizeHint().width()
                  + 2)
        panel.setMinimumWidth(content.minimumSizeHint().width() + chrome)

    def _setup_button_bar(self) -> QHBoxLayout:
        """底部按钮栏。"""
        layout = QHBoxLayout()
        layout.setSpacing(8)

        self._btn_clear = QPushButton("清空列表")
        self._btn_clear.clicked.connect(self._on_clear_list)
        layout.addWidget(self._btn_clear)

        # ── 「空白页率」常显（2026-11-23 用户需求）──
        # 一单里单面文件多时，背面空着的纸占比会很高（25 页单面 + 9 页双面 = 74%）。
        # 以前只有点了「开始打印」、且达到阈值，才在确认框里看到这个数；现在列表下方
        # 就把"多少张里多少张背面空、要不要拆"直接写着，加删文件时即时更新。
        # 纯提示：不拦截打印、不改变任何闸门（真正的判定仍在 blank_split.py + PrintWorker）。
        layout.addSpacing(10)
        self._blank_rate_label = QLabel("")
        self._blank_rate_label.setObjectName("blankRateLabel")
        self._blank_rate_label.setVisible(False)
        self._blank_rate_label.setToolTip(
            "按当前列表估算：一共要出多少张纸，其中多少张只有一面有内容（背面空白）。\n"
            "空白页率达到比例阈值，或空白页张数达到张数阈值（默认 30 张），就建议拆单\n"
                    "（阈值可在「选项 → 设置… → 空白页率拆单」改）。")
        layout.addWidget(self._blank_rate_label)

        # 「单面文件优先打印」（2026-12-01 Phase 3）：把整份单面的文件排到最前、捆成一块。
        # 与上面的空白页率是同一件事的两种走法 —— 那个是在打印时拆单（要先问一句），
        # 这个是操作员在列表里一键排好（可撤销），打完单面那叠直接取走。
        self._btn_simplex_first = QPushButton("单面文件优先打印")
        self._btn_simplex_first.setObjectName("simplexFirstBtn")
        self._btn_simplex_first.setToolTip(
            "把整份只需单面的文件排到列表最前面，2 个以上时捆成一个集合"
            "（Ctrl+Z 可撤销）。\n"
            "页数还不知道的文件、以及混着双面文件的集合不参与（不劈开集合）。")
        self._btn_simplex_first.clicked.connect(self._on_simplex_first)
        layout.addWidget(self._btn_simplex_first)

        # 撤回定时器：清空后 5 秒内可撤回（每个标签页独立备份）
        self._clear_undo_timer = _GUI.QTimer(self)
        self._clear_undo_timer.setSingleShot(True)
        self._clear_undo_timer.timeout.connect(self._on_undo_expired)

        layout.addStretch()

        # ── 「🖨 打印列表」自动弹出开关（2026-11 用户需求）──
        # 那个常驻窗（攒批列表 + 本机队列）在"有任务在打 / 有活排队 / 出纸槽里有纸叠等
        # 第 2 趟"时会自己出现；有用户嫌每次打印都弹一下很烦 ⇒ 给主界面一个开关控制
        # 自动弹出。关掉 = 绝不自动弹出，窗口只在操作员点底部
        # 「🖨 打印中 N · 排队 M」/「🖐 攒批 …」时打开；空闲时两种设置都照样自动收起。
        # 纯显示偏好（不参与任何打印/攒批闸门）⇒ 永远可见、不灰。
        self._chk_print_list_auto = _GUI.ThemedCheckBox(
            "🖨 打印列表自动弹出", theme_manager=self._theme_manager)
        self._chk_print_list_auto.setToolTip(
            "勾上（默认）：有任务在打 / 排队 / 出纸槽里有纸叠等第 2 趟时，"
            "自动弹出「打印列表」窗口。\n"
            "取消：不再自动弹出；要看队列时点底部「🖨 打印中 N · 排队 M」"
            "（或「🖐 攒批 …」）手动打开。\n"
            "两种设置下，空闲（没在打、没排队、没纸叠）后窗口都会自动收起。")
        self._chk_print_list_auto.toggled.connect(self._on_print_list_auto_toggled)
        layout.addWidget(self._chk_print_list_auto)

        # ── 攒批模式（多任务合并翻纸，2026-10）──
        # 只对「无自动双面器、需人工翻纸」的机型有意义（HP LaserJet 1020 等）：
        # 开启后需手动双面的打印请求不再各自翻一次纸，第 1 趟连续打进同一叠，
        # 人工点一次「开始第 2 趟」把整叠打完。攒批期间其余打印请求一律排队。
        # ⚠ **这项只对需人工翻纸的机型显示**（_sync_stack_button 按 _stack_applicable 显隐）：
        #    自动双面的机器一次成型，合并翻纸纯属多余，能力未确认的也不给入口（2026-10 用户要求）。
        # 复选框一律用 ThemedCheckBox：QSS 只画方框底色，勾选态的「✓」由
        # ThemedCheckBox.paintEvent 自己绘制。用原生 QCheckBox 会只剩一块**实心方块**
        # （没有对号），与「管理员自行打印/启用云端功能/启用接单」的观感不一致。
        self._chk_stack_mode = _GUI.ThemedCheckBox("🖐 攒批模式", theme_manager=self._theme_manager)
        self._chk_stack_mode.setToolTip(
            "多任务合并翻纸：把连续多个打印任务的第 1 趟先堆进出纸槽，"
            "最后统一翻一次纸打完整个纸叠。\n"
            "只对「无自动双面器、需人工翻纸」的打印机显示 —— 自动双面的机器一次成型、"
            "不需要攒批，这一项会隐藏。\n"
            "攒批期间出纸槽被这一叠独占，其它打印请求会排队等这一叠打完。")
        self._chk_stack_mode.toggled.connect(self._on_stack_mode_toggled)
        layout.addWidget(self._chk_stack_mode)

        # 攒批入口：**只在出纸槽里真有纸叠时出现**（2026-10-21 用户要求）——
        # 列表窗本身随模式常驻（_sync_stack_list_visible），空纸叠时再挂一个「🖐 攒批」
        # 只会和左边「🖐 攒批模式」复选框并排被读成"第二个开关"。有纸叠时文字带读数
        # （`N张/M单（已取走 R）`），点它 = 把被收起的列表重新叫出来。
        self._btn_stack = QPushButton("🖐 攒批列表")
        self._btn_stack.setToolTip(
            "打开「打印列表」：看正在打印 / 排队中的任务，以及已攒（等第 2 趟）的纸。\n"
            "第 2 趟也从那个窗口发起。只在真有纸叠或排队任务时出现。\n"
            "关掉「🖨 打印列表自动弹出」后，这里是打开窗口的唯一入口。")
        self._btn_stack.clicked.connect(self._on_stack_button)
        self._btn_stack.setVisible(False)
        layout.addWidget(self._btn_stack)

        # 视觉分隔：左边是「设置类」控件（攒批开关 / 纸叠入口），右边是页面唯一的主操作
        # 「开始打印」。两者紧挨着容易被读成同一组，故插一道短竖线做分组。
        # 颜色与粗细由 QSS（styles_dark/light.qss 的 QFrame#vSepBottomBar）给，
        # 不用 QFrame 自带的 VLine 形状 —— 它按调色板画线，深色主题下几乎看不见。
        # 纯装饰：不参与业务、无信号、不随攒批状态显隐（始终分隔左右两组）。
        layout.addSpacing(12)
        self._btnbar_sep = QFrame()
        self._btnbar_sep.setObjectName("vSepBottomBar")
        self._btnbar_sep.setFrameShape(QFrame.NoFrame)
        self._btnbar_sep.setFixedSize(1, 22)
        self._btnbar_sep.setAttribute(Qt.WA_StyledBackground, True)
        layout.addWidget(self._btnbar_sep)
        layout.addSpacing(12)

        self._btn_cloud_publish = QPushButton("发到云端/主机")
        self._btn_cloud_publish.setToolTip(
            "打开云端下单工作台：将当前选中文件（未选则全部）直发到小型 Windows 主机，"
            "或像移动端一样提交标准云端订单"
        )
        self._btn_cloud_publish.clicked.connect(self._open_publisher_dialog)
        layout.addWidget(self._btn_cloud_publish)

        self._btn_start = QPushButton("▶ 开始打印")
        self._btn_start.setObjectName("btnStartPrint")
        self._btn_start.setToolTip("开始打印当前标签页（快捷键 Ctrl+Enter）")
        self._btn_start.clicked.connect(self._on_start_print)
        layout.addWidget(self._btn_start)

        return layout


    # ---- 数据 → UI ----

    def _load_config_to_ui(self):
        """将配置数据同步到 UI 控件。"""
        # 先加载打印机列表，再设置当前选中项
        self._refresh_printer_list()
        self._printer_combo.setCurrentText(self._config.printer_name)

        # 配置 → UI：屏蔽信号，避免加载时触发「开启桌面副本」的确认框
        self._keep_temp_check.blockSignals(True)
        self._keep_temp_check.setCurrentIndex(1 if self._config.keep_temp_pdf else 0)
        self._keep_temp_check.blockSignals(False)

        # 攒批模式开关（配置 → UI；加载期间屏蔽信号，避免把保存又触发一遍）
        self._chk_stack_mode.blockSignals(True)
        self._chk_stack_mode.setChecked(bool(self._config.duplex_stack_mode))
        self._chk_stack_mode.blockSignals(False)
        # 「打印列表」自动弹出开关（配置 → UI；同样屏蔽信号，加载不落盘）
        self._chk_print_list_auto.blockSignals(True)
        self._chk_print_list_auto.setChecked(bool(self._config.print_list_auto_show))
        self._chk_print_list_auto.blockSignals(False)
        self._sync_stack_button()

        # 全局渲染 DPI
        dpi_map = {0: 0, 200: 1, 300: 2, 400: 3, 600: 4}
        self._render_dpi_combo.setCurrentIndex(dpi_map.get(self._config.render_dpi, 0))

        # 打印缩放（右侧面板那一行 + 选项菜单对话框共用同一份配置）
        self._sync_scale_edit()

        # 附加服务
        self._delivery_onoff_combo.blockSignals(True)
        self._delivery_onoff_combo.setCurrentIndex(1 if self._config.delivery_enabled else 0)
        self._delivery_onoff_combo.blockSignals(False)

        # 刷新派送地点列表
        self._delivery_location_combo.blockSignals(True)
        self._delivery_location_combo.clear()
        self._delivery_location_combo.addItems(list(self._config.delivery_percentages.keys()))
        idx = self._delivery_location_combo.findText(self._config.delivery_location)
        if idx >= 0:
            self._delivery_location_combo.setCurrentIndex(idx)
        self._delivery_location_combo.blockSignals(False)

        delivery_on = bool(self._config.delivery_enabled)
        self._set_delivery_detail_enabled(delivery_on)
        self._delivery_percent_label.setText(
            f"{self._config.delivery_percentages.get(self._config.delivery_location, 0.0):.0f}%")

        self._urgency_combo.blockSignals(True)
        self._urgency_combo.setCurrentText(self._config.urgency)
        self._urgency_combo.blockSignals(False)

        urgency_price = 0.0 if self._config.urgency == "低" else self._config.urgency_prices.get(self._config.urgency, 0.0)
        self._urgency_price_label.setText(f"{urgency_price:.2f} 元")
        self._urgency_price_label.setEnabled((self._config.urgency != "低") and urgency_price > 0)

        cover_on = bool(self._config.cover_page)
        self._cover_page_onoff_combo.blockSignals(True)
        self._cover_page_onoff_combo.setCurrentIndex(1 if cover_on else 0)
        self._cover_page_onoff_combo.blockSignals(False)

        cover_price = self._config.cover_page_price if cover_on else 0.0
        self._cover_page_price_label.setText(f"{cover_price:.2f} 元")
        self._cover_page_price_label.setEnabled(cover_on)

        self._rebuild_table()
        # 刷新订单号显示（初始加载时 _refresh_tab_display 中 hasattr 跳过了）
        if hasattr(self, '_order_number_label') and self._order_number_label:
            tb = self._config.tabs.get(self._current_tab)
            jobs = tb.jobs if tb else []
            order_num = ""
            for j in jobs:
                if j.order_number:
                    order_num = j.order_number
                    break
            self._order_number_label.setText(f"{order_num}" if order_num else "未分配订单号")

        # 初始加载后，用当前标签页的附加服务覆盖全局默认值
        tab = self._config.tabs.get(self._current_tab)
        if tab:
            self._sync_tab_settings_to_ui(tab)

        # v4.2：成员名单初始化 —— 本地模式立即从本地收支数据读取（云端模式等连接后由 _conn_sync_worker 刷新）
        if not self._config.cloud_enabled:
            self._refresh_owner_names_from_local()
            if hasattr(self, '_owner_combo') and self._owner_combo:
                self._update_owner_combo_items()

    def _refresh_printer_list(self):
        """刷新下拉列表中的系统打印机。

        重建期间**屏蔽信号**：clear()/addItem() 时"当前项"只是中间态，会让攒批入口闪一下；
        更要紧的是顶栏的 currentIndexChanged 现在会同步 config.printer_name，而
        _load_config_to_ui 紧接着还要拿 config 里存的名字 setCurrentText —— 中间态回写会把
        用户存的打印机名清成空串（随后静默回退系统默认打印机）。
        """
        current = self._printer_combo.currentText().strip()
        self._printer_combo.blockSignals(True)
        try:
            self._printer_combo.clear()
            # 空选项 = 系统默认打印机
            self._printer_combo.addItem("（系统默认打印机）", "")
            printers = _GUI.list_system_printers()
            for name in printers:
                self._printer_combo.addItem(name, name)
            # 如果当前有选中的打印机，尝试恢复
            if current:
                idx = self._printer_combo.findText(current)
                if idx >= 0:
                    self._printer_combo.setCurrentIndex(idx)
                elif not self._printer_missing_warned:
                    # 原打印机已不存在/改名 → 静默回退默认，仅提示一次（避免每次刷新都弹窗）
                    self._printer_missing_warned = True
                    self._log(f"⚠ 打印机「{current}」已不存在或改名，已回退到系统默认打印机")
                    _GUI.QMessageBox.warning(
                        self, "打印机不可用",
                        f"打印机「{current}」已不存在或改名。\n已自动切换为系统默认打印机。",
                    )
        finally:
            self._printer_combo.blockSignals(False)
        # 列表重建/回退后重新评估攒批入口与双面/彩打提示（换到自动双面的队列就该收起来）
        self._sync_stack_button()
        if hasattr(self, "_update_duplex_label"):
            self._update_duplex_label()
        if hasattr(self, "_update_color_hint"):
            self._update_color_hint()

    def _on_printer_selection_changed(self, _index: int = 0):
        """顶栏换选打印机 → 攒批入口的显隐与生效性立刻跟着变（2026-10 用户要求）。

        攒批只对「不支持自动双面、双面需人工翻纸」的机型开放 ⇒ 换成自动双面的队列要马上收起来，
        不能等下一次刷新。这里只把选择同步进内存（落盘仍走 _save_config 的唯一入口，
        与 _sync_ui_to_config 从下拉框读 printer_name 是同一口径）。
        """
        try:
            data = self._printer_combo.currentData()
            self._config.printer_name = data if data else ""
        except Exception as e:
            _GUI.logger.debug(f"切换打印机时同步选择失败: {e}")
        self._sync_stack_button()
        if hasattr(self, "_update_duplex_label"):
            self._update_duplex_label()
        # 换了队列 ⇒ 双面能力要按**新队列**重判并提示（换成未盖章的机型时，
        # 双面请求会悄悄回到驱动自带的手动双面向导 —— 见 _warn_if_duplex_capability_unknown）
        self._warn_if_duplex_capability_unknown()
        if hasattr(self, "_update_color_hint"):
            self._update_color_hint()

    def _on_refresh_printers(self):
        """刷新打印机列表按钮回调。"""
        self._refresh_printer_list()
        self._log("已刷新打印机列表")

    def _on_price_changed(self):
        """附加服务开关/选择变更 → 刷新只读价格显示并重算费用（价格本身不可在主界面编辑）。"""
        self._update_price_labels()
        for row in range(self._table.rowCount()):
            self._recalc_row_cost(row)
        self._update_total_cost()
        self._save_config()

    def _update_price_labels(self):
        """刷新主界面只读价格标签。价格由 _sync_pricing 从云端 /api/pricing 或本地配置同步，
        主界面不再提供价格编辑入口（统一在「收支统计 → 设置」维护）。"""
        _csp = getattr(self._config, "color_simplex_price", 0.4)
        _cdp = getattr(self._config, "color_duplex_price", 0.6)
        if hasattr(self, '_simplex_price_label') and self._simplex_price_label:
            self._simplex_price_label.setText(f"{self._config.simplex_price:.2f} 元/张")
            self._simplex_price_label.setToolTip(
                f"黑白单面 {self._config.simplex_price:.2f} 元/张 · 彩色单面 {_csp:.2f} 元/张")
        if hasattr(self, '_duplex_price_label') and self._duplex_price_label:
            self._duplex_price_label.setText(f"{self._config.duplex_price:.2f} 元/张")
            self._duplex_price_label.setToolTip(
                f"黑白双面 {self._config.duplex_price:.2f} 元/张 · 彩色双面 {_cdp:.2f} 元/张")
        if hasattr(self, '_delivery_percent_label') and self._delivery_percent_label:
            loc = self._delivery_location_combo.currentText() if hasattr(self, '_delivery_location_combo') else self._config.delivery_location
            self._delivery_percent_label.setText(f"{self._config.delivery_percentages.get(loc, 0.0):.0f}%")
        if hasattr(self, '_urgency_price_label') and self._urgency_price_label:
            level = self._urgency_combo.currentText() if hasattr(self, '_urgency_combo') else self._config.urgency
            price = 0.0 if level == "低" else self._config.urgency_prices.get(level, 0.0)
            self._urgency_price_label.setText(f"{price:.2f} 元")
            self._urgency_price_label.setEnabled((level != "低") and price > 0)
        if hasattr(self, '_cover_page_price_label') and self._cover_page_price_label:
            cover_on = (
                self._cover_page_onoff_combo.currentIndex() == 1
                if hasattr(self, '_cover_page_onoff_combo')
                else bool(self._config.cover_page)
            )
            tab = self._config.tabs.get(self._current_tab)
            base_cover = tab.cover_page_price if tab is not None else self._config.cover_page_price
            cover_price = base_cover if cover_on else 0.0
            self._cover_page_price_label.setText(f"{cover_price:.2f} 元")
            self._cover_page_price_label.setEnabled(cover_on)

    def _sync_pricing(self, from_thread: bool = False, cache_dir: str | None = None):
        """从价格权威源同步打印价格到 self._config（含本地标签页的首页价）。

        权威顺序（2026-12-02 现场：断网后价格跳回 0.2/0.3，与云端 0.3/0.4 对不上账）：
          1. 云端模式：服务器 pricing.json（/api/pricing 无需鉴权）—— 成功即顺手写一份
             本地兜底缓存 pricing_cache.json；
          2. 云端连不上（离线/后端挂了）：用兜底缓存里**上一次云端成功的价格**，
             不再缩回 print_config 里可能已经过期的旧值；
          3. 本地模式：兜底缓存（云端最后一版 / 本机在「收支统计 → 设置」里最后一次保存的价）
             → 没有就退回 print_data.json 的 config.pricing。

        全都拿不到时保留现有 print_config.json 缓存值，不打断启动。
        from_thread=True 表示在后台线程调用（启动 / 连线同步 / 每秒巡检），仅更新配置并保存，
        UI 刷新经 _pricingSynced 信号回主线程。"""
        try:
            data_dir = cache_dir or _GUI.paths.get_app_data_dir()
            new_pricing: dict | None = None
            source = ""
            if self._config.cloud_enabled and self._cloud_client and self._cloud_client.api_url:
                try:
                    resp = _GUI.http_requests.get(f"{self._cloud_client.api_url}/api/pricing", timeout=8)
                    data = resp.json() if resp.ok else {}
                    if data.get("success") and isinstance(data.get("pricing"), dict):
                        new_pricing = data["pricing"]
                        source = "云端"
                except Exception:
                    pass
                if new_pricing:
                    self._persist_pricing_cache(data_dir, new_pricing, "cloud")
                else:
                    cached = _GUI.pricing_cache.load_with_meta(data_dir)
                    if cached:
                        new_pricing = cached["pricing"]
                        source = f"云端兜底缓存（{cached['fetched_at'] or '时间未知'} 同步）"
            else:
                cached = _GUI.pricing_cache.load_with_meta(data_dir)
                if cached:
                    new_pricing = cached["pricing"]
                    source = f"价格兜底缓存（{cached['fetched_at'] or '时间未知'}）"
                if not new_pricing:
                    # 缓存还没有（从没用过云端 / 本机首次运行）→ 读收支统计本地配置
                    local = _GUI.load_local_data_file()
                    if local and isinstance(local.get("config"), dict):
                        p = local["config"].get("pricing")
                        if isinstance(p, dict) and _GUI.pricing_cache.normalize(p):
                            new_pricing = p
                            source = "本地收支配置"
            if not new_pricing:
                return

            changed = False
            sp = new_pricing.get("simplex_price")
            if isinstance(sp, (int, float)) and sp > 0:
                if abs(self._config.simplex_price - float(sp)) > 1e-9:
                    changed = True
                self._config.simplex_price = float(sp)
            dp = new_pricing.get("duplex_price")
            if isinstance(dp, (int, float)) and dp > 0:
                if abs(self._config.duplex_price - float(dp)) > 1e-9:
                    changed = True
                self._config.duplex_price = float(dp)
            csp = new_pricing.get("color_simplex_price")
            if isinstance(csp, (int, float)) and csp > 0:
                if abs(getattr(self._config, "color_simplex_price", 0.4) - float(csp)) > 1e-9:
                    changed = True
                self._config.color_simplex_price = float(csp)
            cdp = new_pricing.get("color_duplex_price")
            if isinstance(cdp, (int, float)) and cdp > 0:
                if abs(getattr(self._config, "color_duplex_price", 0.6) - float(cdp)) > 1e-9:
                    changed = True
                self._config.color_duplex_price = float(cdp)
            cp = new_pricing.get("cover_page_price")
            if isinstance(cp, (int, float)):
                if abs(self._config.cover_page_price - float(cp)) > 1e-9:
                    changed = True
                self._config.cover_page_price = float(cp)
            pct_map = new_pricing.get("delivery_percentages")
            if isinstance(pct_map, dict) and pct_map:
                clean_pct = {str(k): float(v) for k, v in pct_map.items()}
                if self._config.delivery_percentages != clean_pct:
                    changed = True
                self._config.delivery_percentages = clean_pct
            up_map = new_pricing.get("urgency_prices")
            if isinstance(up_map, dict) and up_map:
                clean_up = {str(k): float(v) for k, v in up_map.items()}
                # 按业务顺序重排（低→中→高），保证主界面优先级下拉顺序稳定
                clean_up = {k: clean_up[k] for k in _GUI._sort_urgency_keys(list(clean_up.keys()))}
                if self._config.urgency_prices != clean_up:
                    changed = True
                self._config.urgency_prices = clean_up
            # 本地标签页（无云端订单）的首页价跟随全局价格；云端订单标签页保留任务下发值
            for tab in self._config.tabs.values():
                if not any(getattr(j, 'order_id', 0) for j in tab.jobs):
                    if abs((tab.cover_page_price or 0) - self._config.cover_page_price) > 1e-9:
                        changed = True
                        tab.cover_page_price = self._config.cover_page_price
            self._pricing_source = source
            if changed:
                # from_thread=True 时本方法跑在价格同步后台线程 → 显式禁止读 UI 控件
                self._save_config(sync_ui=not from_thread)
                # 标记价格变化，由主线程 _on_pricing_synced 打日志（此处可能在后台线程执行，不能直接 _log）
                self._pricing_changed_flag = True
            if from_thread:
                self._pricingSynced.emit()
            else:
                self._on_pricing_synced()
        except Exception as e:
            _GUI.logger.debug(f"同步打印价格失败: {e}")

    def _persist_pricing_cache(self, data_dir: str, pricing: dict, source: str) -> None:
        """写兜底缓存，但**内容没变就不写**，并把写后的 mtime 记成巡检基线。

        不这么做会形成自激循环：云端同步 → 写 pricing_cache.json → 下一秒巡检到 mtime 变了
        → 再同步 → 再写……每 3 秒打一次后端，纯属自残。"""
        try:
            if _GUI.pricing_cache.normalize(pricing) == (_GUI.pricing_cache.load(data_dir) or {}):
                return
            _GUI.pricing_cache.save(data_dir, pricing, source)
            path = _GUI.pricing_cache.cache_path(data_dir)
            try:
                self._pricing_watch_mtime[path] = os.path.getmtime(path)
            except OSError:
                pass
        except Exception as e:
            _GUI.logger.debug(f"写价格兜底缓存失败: {e}")

    def _pricing_source_files(self) -> list[str]:
        """价格来源文件：一变就该重同步（不用等 300 秒轮询）。

        - `pricing_cache.json`：云端同步成功写的兜底缓存，也是本地模式下主界面价的第一来源；
        - `pricing_touch.json`：经本机「收支统计」页改云端价格后，本地服务写的“改过了”标记；
        - 本地模式再盯 `print_data.json`（页面在本地模式下把价格存在这里）。
        """
        data_dir = _GUI.paths.get_app_data_dir()
        files = [_GUI.pricing_cache.cache_path(data_dir)]
        if self._config.cloud_enabled:
            files.append(os.path.join(data_dir, "pricing_touch.json"))
        else:
            try:
                from stats_server import _DEFAULT_DATA_FILE
                files.append(_DEFAULT_DATA_FILE)
            except Exception:
                pass
        return files

    def _maybe_resync_pricing(self):
        """每秒巡检：价格来源文件一改就重同步（本地/云端改价不再靠 300 秒轮询）。

        首次见到某个文件只记基线、不触发；触发后至少隔 3 秒才允许下一次，避免
        页面连续保存时起一串后台线程。"""
        try:
            now = time.time()
            if now - getattr(self, "_pricing_resync_at", 0.0) < 3.0:
                return
            watch = getattr(self, "_pricing_watch_mtime", None)
            if watch is None:
                watch = self._pricing_watch_mtime = {}
            changed = False
            for path in self._pricing_source_files():
                try:
                    mtime = os.path.getmtime(path) if os.path.exists(path) else 0.0
                except OSError:
                    mtime = 0.0
                if watch.get(path) != mtime:
                    if path in watch:        # 首次只是记基线，不触发
                        changed = True
                    watch[path] = mtime
            if not changed:
                return
            self._pricing_resync_at = now
            threading.Thread(target=self._sync_pricing, kwargs={"from_thread": True},
                             daemon=True).start()
        except Exception:
            pass

    def _on_pricing_synced(self):
        """（主线程）价格同步完成后刷新只读价格标签、地点/优先级下拉与标签页显示。"""
        try:
            if hasattr(self, '_delivery_location_combo') and self._delivery_location_combo:
                self._delivery_location_combo.blockSignals(True)
                self._delivery_location_combo.clear()
                self._delivery_location_combo.addItems(list(self._config.delivery_percentages.keys()))
                idx = self._delivery_location_combo.findText(self._config.delivery_location)
                if idx >= 0:
                    self._delivery_location_combo.setCurrentIndex(idx)
                self._delivery_location_combo.blockSignals(False)
            if hasattr(self, '_urgency_combo') and self._urgency_combo:
                # 优先级下拉按 低→中→高 重建，尽量保持当前选中
                new_items = _GUI._sort_urgency_keys(list(self._config.urgency_prices.keys()))
                cur = self._urgency_combo.currentText()
                if [self._urgency_combo.itemText(i) for i in range(self._urgency_combo.count())] != new_items:
                    self._urgency_combo.blockSignals(True)
                    self._urgency_combo.clear()
                    self._urgency_combo.addItems(new_items)
                    self._urgency_combo.setCurrentIndex(new_items.index(cur) if cur in new_items else 0)
                    self._urgency_combo.blockSignals(False)
            self._update_price_labels()
            self._refresh_tab_display()
            if getattr(self, '_pricing_changed_flag', False):
                self._pricing_changed_flag = False
                source = getattr(self, "_pricing_source", "") or (
                    "云端" if self._config.cloud_enabled else "本地")
                self._log(f"🔄 价格已与{source}配置同步: "
                          f"黑白单面 {self._config.simplex_price:.2f} / 双面 {self._config.duplex_price:.2f} | "
                          f"彩色单面 {getattr(self._config, 'color_simplex_price', 0.4):.2f} / "
                          f"双面 {getattr(self._config, 'color_duplex_price', 0.6):.2f} | "
                          f"首页费 {self._config.cover_page_price:.2f}")
        except Exception as e:
            _GUI.logger.debug(f"刷新价格显示失败: {e}")

    def _on_keep_temp_changed(self):
        """保存转换副本设置变更 → 实时同步到 config。

        S1-03（DS-06）：从「否」切到「是」必须先告知后果 —— 桌面副本含顾客文档全文、
        不受本工具生命周期清理保护。用户点取消 ⇒ 回滚下拉框、不写配置。
        """
        want = (self._keep_temp_check.currentIndex() == 1)
        if want and not self._config.keep_temp_pdf:
            reply = _GUI.QMessageBox.question(
                self, "确认开启「保存转换副本到桌面」",
                _GUI.retention.KEEP_TEMP_WARNING + "\n\n确定要开启吗？",
                _GUI.QMessageBox.Yes | _GUI.QMessageBox.No, _GUI.QMessageBox.No,
            )
            if reply != _GUI.QMessageBox.Yes:
                self._keep_temp_check.blockSignals(True)
                self._keep_temp_check.setCurrentIndex(0)
                self._keep_temp_check.blockSignals(False)
                return
        self._config.keep_temp_pdf = want

    def _on_render_dpi_changed(self):
        """全局渲染 DPI 变更。"""
        dpi_values = [0, 200, 300, 400, 600]
        idx = self._render_dpi_combo.currentIndex()
        self._config.render_dpi = dpi_values[idx] if 0 <= idx < len(dpi_values) else 0


    # ---- 附加服务信号处理（每标签页独立）----

    def _is_cloud_order_tab(self, tab=None) -> bool:
        """当前/指定标签页是否为云端订单标签页（含 order_id>0 的云端任务）。
        云端订单的属性（归属/自打/附加服务）来自下单方，本地不允许调整（2026-12）。"""
        if tab is None:
            tab = self._config.tabs.get(self._current_tab)
        if not tab:
            return False
        return any(getattr(j, 'order_id', 0) > 0 for j in (tab.jobs or []))

    def _is_tab_editable(self, tab=None) -> bool:
        """标签页的订单属性（归属/自打/附加服务）是否可修改：未冻结 且 非云端订单。"""
        if tab is None:
            tab = self._config.tabs.get(self._current_tab)
        if not tab:
            return True
        return not tab.frozen and not self._is_cloud_order_tab(tab)

    def _sync_tab_settings_to_ui(self, tab):
        """将标签页的附加服务设置同步到 UI 控件。
        冻结 或 云端订单标签页 → 归属/自打/附加服务全部锁定（云端订单属性来自下单方，
        本地不可调整；普通用户订单的「管理员自行打印」因此固定为灰色）。"""
        if not tab or not hasattr(self, '_delivery_onoff_combo'):
            return
        cloud_locked = self._is_cloud_order_tab(tab)
        if tab.frozen or cloud_locked:
            self._delivery_onoff_combo.setEnabled(False)
            self._set_delivery_detail_enabled(False)
            self._urgency_combo.setEnabled(False)
            self._cover_page_onoff_combo.setEnabled(False)
            if hasattr(self, '_owner_combo') and self._owner_combo:
                self._owner_combo.setEnabled(False)
            if hasattr(self, '_admin_print_check') and self._admin_print_check:
                self._admin_print_check.setEnabled(False)
            # 锁定页也要把**本页**的值显示出来（只读）。这些控件是全局共享的，不刷新就一直是
            # 上一次渲染的标签页的值 —— 旧实现在这里提前 return，切到已冻结的标签页时
            # 归属/附加服务停在上一页（往往正是刚进来的云端订单页）的取值上。
            # 2026-11-18 现场：云端订单 HN20261118-0058/0059（归属成员C）落地后，三个已锁定
            # 标签页（0055/0056/0057，云端归属成员A）全部显示成「成员C」。
            self._apply_tab_settings_values(tab, editable=False)
            return
        self._apply_tab_settings_values(tab, editable=True)

    def _apply_tab_settings_values(self, tab, editable: bool = True):
        """同步标签页附加服务/归属/自打的值到控件（云端订单只读展示也走这里）。"""
        self._delivery_onoff_combo.blockSignals(True)
        self._delivery_onoff_combo.setCurrentIndex(1 if tab.delivery_enabled else 0)
        self._delivery_onoff_combo.blockSignals(False)
        if editable:
            self._delivery_onoff_combo.setEnabled(True)
        self._set_delivery_detail_enabled(bool(tab.delivery_enabled) and editable)
        if tab.delivery_location:
            idx = self._delivery_location_combo.findText(tab.delivery_location)
            if idx >= 0:
                self._delivery_location_combo.setCurrentIndex(idx)
        pct = self._config.delivery_percentages.get(tab.delivery_location, 0.0)
        self._delivery_percent_label.setText(f"{pct:.0f}%")
        self._urgency_combo.blockSignals(True)
        self._urgency_combo.setCurrentText(tab.urgency)
        self._urgency_combo.blockSignals(False)
        if editable:
            self._urgency_combo.setEnabled(True)
        is_low = (tab.urgency == "低")
        urgency_price = 0.0 if is_low else self._config.urgency_prices.get(tab.urgency, 0.0)
        self._urgency_price_label.setText(f"{urgency_price:.2f} 元")
        self._urgency_price_label.setEnabled((not is_low) and urgency_price > 0)
        cover_on = bool(tab.cover_page)
        self._cover_page_onoff_combo.blockSignals(True)
        self._cover_page_onoff_combo.setCurrentIndex(1 if cover_on else 0)
        self._cover_page_onoff_combo.blockSignals(False)
        if editable:
            self._cover_page_onoff_combo.setEnabled(True)
        cover_price = tab.cover_page_price if cover_on else 0.0
        self._cover_page_price_label.setText(f"{cover_price:.2f} 元")
        self._cover_page_price_label.setEnabled(cover_on)
        # 订单归属（v24）：归属管理员下拉 + 管理员自行打印勾选
        if hasattr(self, '_owner_combo') and self._owner_combo:
            if editable:
                self._owner_combo.setEnabled(True)
            self._update_owner_combo_items(tab)   # 内部同步 admin_print_check 启用态（无成员时禁用）
            if not editable:
                # _update_owner_combo_items 可能按成员名单重新启用 → 云端订单恢复锁定
                self._owner_combo.setEnabled(False)
        if hasattr(self, '_admin_print_check') and self._admin_print_check:
            self._admin_print_check.blockSignals(True)
            self._admin_print_check.setChecked(bool(tab.is_admin_print))
            self._admin_print_check.blockSignals(False)
            if not editable:
                self._admin_print_check.setEnabled(False)

    def _member_names(self) -> list[str]:
        """真实成员名单（剔除旧版占位名 张三/李四/王五）。归属下拉与建单校验共用。"""
        return [n for n in (self._config.admin_names or []) if n and n not in _GUI.PLACEHOLDER_OWNER_NAMES]


    def _on_admin_print_toggled(self, checked: bool):
        """管理员自行打印勾选变更 → 写入当前标签页。"""
        if not self._is_tab_editable():
            return
        tab = self._config.tabs.get(self._current_tab)
        if tab:
            tab.is_admin_print = bool(checked)
        self._save_config()

    def _set_delivery_detail_enabled(self, enabled: bool) -> None:
        """同步「地点：+ 下拉框 + 百分比」整组的启用/置灰态。"""
        en = bool(enabled)
        if hasattr(self, '_delivery_location_label') and self._delivery_location_label:
            self._delivery_location_label.setEnabled(en)
        if hasattr(self, '_delivery_location_combo') and self._delivery_location_combo:
            self._delivery_location_combo.setEnabled(en)
        if hasattr(self, '_delivery_percent_label') and self._delivery_percent_label:
            self._delivery_percent_label.setEnabled(en)

    def _on_delivery_toggled(self):
        """派送开关变更 → 写入当前标签页。"""
        if not self._is_tab_editable():
            return
        enabled = (self._delivery_onoff_combo.currentIndex() == 1)
        tab = self._config.tabs.get(self._current_tab)
        if tab:
            tab.delivery_enabled = enabled
        self._set_delivery_detail_enabled(enabled)
        self._save_config()
        self._on_price_changed()

    def _on_cover_page_toggled(self):
        """首页开关变更 → 写入当前标签页。"""
        if not self._is_tab_editable():
            return
        enabled = (self._cover_page_onoff_combo.currentIndex() == 1)
        tab = self._config.tabs.get(self._current_tab)
        if tab:
            tab.cover_page = enabled
        self._save_config()
        self._on_price_changed()

    def _on_delivery_location_changed(self):
        """派送地点变更 → 更新只读百分比显示并写入当前标签页。"""
        if not self._is_tab_editable():
            return
        loc = self._delivery_location_combo.currentText()
        tab = self._config.tabs.get(self._current_tab)
        if tab:
            tab.delivery_location = loc
        pct = self._config.delivery_percentages.get(loc, 0.0)
        self._delivery_percent_label.setText(f"{pct:.0f}%")
        self._save_config()
        self._on_price_changed()

    def _on_urgency_changed(self):
        """优先级变更 → 写入当前标签页。"低"时价格显示 0.00。"""
        if not self._is_tab_editable():
            return
        level = self._urgency_combo.currentText()
        tab = self._config.tabs.get(self._current_tab)
        if tab:
            tab.urgency = level
        is_low = (level == "低")
        price = 0.0 if is_low else self._config.urgency_prices.get(level, 0.0)
        self._urgency_price_label.setText(f"{price:.2f} 元")
        self._urgency_price_label.setEnabled((not is_low) and price > 0)
        self._save_config()
        self._on_price_changed()

    def _sync_ui_to_config(self):
        """将 UI 控件数据同步回配置对象。"""
        printer_data = self._printer_combo.currentData()
        self._config.printer_name = printer_data if printer_data else ""

        self._config.keep_temp_pdf = (self._keep_temp_check.currentIndex() == 1)

        # 价格（单双面/派送百分比/加急/首页费）统一在「收支统计 → 设置」维护，
        # 由 _sync_pricing 同步到 self._config，主界面不提供价格编辑入口。
        dpi_values = [0, 200, 300, 400, 600]
        idx = self._render_dpi_combo.currentIndex()
        self._config.render_dpi = dpi_values[idx] if 0 <= idx < len(dpi_values) else 0

        self._config.last_dir = self._last_dir

        # 附加服务（订单属性选择，价格本身不在此编辑）
        self._config.delivery_enabled = (self._delivery_onoff_combo.currentIndex() == 1)
        self._config.delivery_location = self._delivery_location_combo.currentText()
        self._config.urgency = self._urgency_combo.currentText()
        self._config.cover_page = (self._cover_page_onoff_combo.currentIndex() == 1)
