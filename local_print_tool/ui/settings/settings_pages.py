# -*- coding: utf-8 -*-
"""设置页：SettingsPage 体系（启动 / 云端 / 默认任务 / 缩放 / 空白页率 / 大作业守卫 / 速度 / 双面能力）。

2026-12-22 单文件巨石拆分：自 gui.py 纯搬运。对外类名 / 行为不变。
依赖解析：gui.py 自定义的模块级名字 / 本地模块导入 / 测试会 monkeypatch 的名字通过 ``_GUI.<name>``
在调用时动态读取，保证测试 monkeypatch 与运行时重赋值语义等价；标准库与 PySide6 常规控件按需直接 import。
"""
from __future__ import annotations

import copy
import threading
from PySide6.QtCore import Signal, Qt
from PySide6.QtWidgets import QWidget, QVBoxLayout, QHBoxLayout, QGroupBox, QLabel, QLineEdit, QPushButton, QDialog


import sys as _sys
_GUI = _sys.modules.get("gui")
if _GUI is None or not hasattr(_GUI, "APP_VERSION"):
    _GUI = _sys.modules.get("__main__")
if _GUI is None or not hasattr(_GUI, "APP_VERSION"):
    class _GuiProxy:
        """gui 模块尚未注册进 sys.modules（例如测试只 exec gui.py 的 import 段）时延迟解析。"""
        def __getattr__(self, name):
            mod = _sys.modules.get("gui") or _sys.modules.get("__main__")
            return getattr(mod, name)
    _GUI = _GuiProxy()

def _count_changed(cur, initial) -> int:
    """逐字段统计改动数：dict 递归按键，list/tuple 逐元素，其余值不同记 1。"""
    if isinstance(cur, dict) and isinstance(initial, dict):
        return sum(_count_changed(cur.get(k), initial.get(k))
                   for k in set(cur) | set(initial))
    if (isinstance(cur, (list, tuple)) and isinstance(initial, (list, tuple))
            and len(cur) == len(initial)):
        return sum(_count_changed(a, b) for a, b in zip(cur, initial))
    return 0 if cur == initial else 1


class SettingsPage(QWidget):
    """设置窗口里的一页。子类只需给出 title + values()/save()/reset()。"""

    title = ""
    edited = Signal()      # 非控件信号触发的值变化（如弹窗返回）→ 通知设置窗刷新脏点/底栏

    def __init__(self, win, parent: QWidget | None = None):
        super().__init__(parent)
        self._win = win
        self._initial = None

    # ── 子类接口 ──
    def values(self) -> dict:
        """当前表单值（也用于脏判断，必须是可比较的稳定结构）。"""
        raise NotImplementedError

    def save(self) -> bool:
        """写配置并落盘。失败时自己提示并返回 False（窗口据此保留脏标记）。"""
        raise NotImplementedError

    def reset(self) -> None:
        """恢复这一页的出厂默认（只改控件，不落盘）。"""
        return None

    def can_reset(self) -> bool:
        return True

    def can_save(self) -> bool:
        return True

    def is_default(self) -> bool:
        """当前表单是否已等于「恢复本页默认」会恢复成的默认值。

        默认 False（保守：只要本页支持恢复就允许点）；有明确默认值的页必须覆盖，
        这样没有偏离默认设置时底栏的恢复按钮才能置灰。
        """
        return False

    # ── 通用 ──
    def mark_saved(self) -> None:
        try:
            self._initial = self.values()
        except Exception:
            _GUI.logger.debug("设置页快照失败（忽略）", exc_info=True)
            self._initial = None

    def is_dirty(self) -> bool:
        if self._initial is None:
            return False
        try:
            return self.values() != self._initial
        except Exception:
            return False

    def dirty_item_count(self) -> int:
        """已修改的设置项数量（底栏「已修改 N 项」用；递归逐字段累加每处小改动）。"""
        if not self.is_dirty():
            return 0
        try:
            cur, init = self.values(), self._initial
            return max(1, _count_changed(cur, init))
        except Exception:
            pass
        return 1


class _DialogSettingsPage(SettingsPage):
    """把某个老设置对话框整体搬成一页；save() 由子类接到 MainWindow 的 apply 助手。"""

    def __init__(self, win, dialog: QDialog, parent: QWidget | None = None):
        super().__init__(win, parent)
        self._dlg = dialog
        box = QVBoxLayout(self)
        box.setContentsMargins(0, 0, 0, 0)
        box.addWidget(_GUI._adopt_dialog_body(dialog))
        self.mark_saved()

    def values(self) -> dict:
        return self._dlg.values()

    def reset(self) -> None:
        fn = getattr(self._dlg, "_on_reset", None)
        if fn is not None:
            fn()

    def can_reset(self) -> bool:
        return hasattr(self._dlg, "_on_reset")


class DefaultTaskOptionsPage(_DialogSettingsPage):
    title = "默认任务参数"

    def __init__(self, win, parent: QWidget | None = None):
        # 版式旧快照必须在**对话框建好之前**取：apply 里用它判断这次到底改没改到
        # 「会进 PDF」的那几个键（打开之后再取，判据永远相等，重渲染就再也不会触发）。
        self._layout_before = _GUI.task_options_to_print_options(win._config.task_options())
        self._ppt_layout_before = _GUI.task_options_to_ppt_options(win._config.task_options())
        cur_printer = (getattr(win._config, "printer_name", "") or "").strip()
        queues: list[str] = []
        if cur_printer:
            queues.append(cur_printer)
        combo = getattr(win, "_printer_combo", None)
        if combo is not None:
            for i in range(combo.count()):
                q = str(combo.itemData(i) or "").strip()
                if q and q not in queues:
                    queues.append(q)
        for q in (getattr(win._config, "printer_profiles", None) or {}).keys():
            qs = str(q or "").strip()
            if qs and qs not in queues:
                queues.append(qs)
        overrides = {
            q: _GUI.normalize_printer_color_mode(
                getattr(win._config.get_profile(q), "default_color_mode", ""))
            for q in queues
        }
        caps_cache = getattr(win, "_printer_color_caps", None)
        if caps_cache is None:
            caps_cache = win._printer_color_caps = {}
        color_caps = {}
        for q in queues:
            prof = win._config.get_profile(q)
            cap = getattr(prof, "supports_color", None)
            if cap is None:
                if q not in caps_cache:
                    try:
                        caps_cache[q] = _GUI.probe_printer_color_support(q)
                    except Exception:
                        caps_cache[q] = None
                cap = caps_cache.get(q)
            color_caps[q] = cap
        super().__init__(win, _GUI.DefaultTaskOptionsDialog(
            None,
            options=(win._config.default_task_options or {}),
            paper_size=win._config.paper_size,
            theme_manager=getattr(win, "_theme_manager", None),
            printer_name=cur_printer,
            printer_names=queues,
            printer_color_overrides=overrides,
            printer_color_caps=color_caps), parent)

    def values(self) -> dict:
        vals = dict(self._dlg.values())
        vals["__printer_color_overrides__"] = self._dlg.printer_color_overrides()
        return vals

    def save(self) -> bool:
        ok = self._win._apply_default_task_options(
            self._dlg.values(), self._layout_before, self._ppt_layout_before,
            printer_color_overrides=self._dlg.printer_color_overrides())
        if ok:
            # 基线必须推进到本次落盘后的版式：同一设置窗里 A→B 应用后再 B→A 应用，
            # 若还拿建页时的 A 当基线会判「没改过版式」，旧缓存 PDF 永远不会失效。
            try:
                self._layout_before = _GUI.task_options_to_print_options(
                    self._win._config.task_options())
                self._ppt_layout_before = _GUI.task_options_to_ppt_options(
                    self._win._config.task_options())
            except Exception:
                _GUI.logger.debug("刷新默认任务参数版式基线失败（忽略）", exc_info=True)
        return ok

    def is_default(self) -> bool:
        try:
            cur = self.values()
            base = _GUI.normalize_task_options(dict(_GUI.DEFAULT_TASK_OPTIONS))
            overrides = {q: "" for q in self._dlg._printer_color_overrides}
            cur_opts = {k: v for k, v in cur.items() if k != "__printer_color_overrides__"}
            return cur_opts == base and cur.get("__printer_color_overrides__") == overrides
        except Exception:
            return False


class PrintScalePage(_DialogSettingsPage):
    title = "打印缩放"

    def __init__(self, win, parent: QWidget | None = None):
        super().__init__(win, _GUI.PrintScaleDialog(
            None,
            scale_mode=win._config.scale_mode,
            scale_percent=win._config.scale_percent,
            theme_manager=getattr(win, "_theme_manager", None)), parent)

    def save(self) -> bool:
        mode, percent = self._dlg.values()
        if mode != _GUI.SCALE_PERCENT:
            # 非自定义百分比模式下百分比输入框是灰的（硬规矩 8：灰控件不回写），
            # 保留已保存的百分比，不动它。
            try:
                percent = int(getattr(self._win._config, "scale_percent",
                                       _GUI.SCALE_PERCENT_DEFAULT))
            except Exception:
                percent = int(_GUI.SCALE_PERCENT_DEFAULT)
        return self._win._apply_print_scale(mode, percent)

    def values(self):
        mode, percent = self._dlg.values()
        if mode != _GUI.SCALE_PERCENT:
            try:
                percent = int(getattr(self._win._config, "scale_percent",
                                       _GUI.SCALE_PERCENT_DEFAULT))
            except Exception:
                percent = int(_GUI.SCALE_PERCENT_DEFAULT)
        return (mode, percent)

    def is_default(self) -> bool:
        try:
            # 非自定义百分比模式下百分比控件是灰的（灰控件不写回），不参与「是否默认」判断。
            mode, _percent = self.values()
            return mode == _GUI.SCALE_FIT
        except Exception:
            return False


class BlankSplitPage(_DialogSettingsPage):
    title = "空白页率拆单"

    def __init__(self, win, parent: QWidget | None = None):
        auto_pairs = bool(getattr(win._printer_profile(), "auto_duplex", False))
        super().__init__(win, _GUI.BlankSplitDialog(
            None,
            ask=win._config.blank_split_ask,
            threshold_manual=win._config.blank_split_threshold(False),
            threshold_auto=win._config.blank_split_threshold(True),
            auto_duplex=auto_pairs,
            min_blanks=win._config.blank_split_min_blanks_value(),
            theme_manager=getattr(win, "_theme_manager", None)), parent)

    def save(self) -> bool:
        ask, th_manual, th_auto, min_blanks = self._dlg.values()
        return self._win._apply_blank_split(ask, th_manual, th_auto, min_blanks)

    def is_default(self) -> bool:
        try:
            return self.values() == (
                True,
                float(_GUI.blank_split.THRESHOLD_MANUAL),
                float(_GUI.blank_split.THRESHOLD_AUTO),
                int(_GUI.blank_split.THRESHOLD_BLANKS),
            )
        except Exception:
            return False


class BigJobGuardPage(_DialogSettingsPage):
    title = "大作业保护"

    def __init__(self, win, parent: QWidget | None = None):
        chunk_sides, threshold, pause_ms, gate = win._config.big_job_guard()
        super().__init__(win, _GUI.BigJobGuardDialog(
            None,
            enabled=int(chunk_sides) > 0,
            threshold=threshold or 60,
            chunk_sides=chunk_sides or 40,
            pause_ms=pause_ms,
            gate=gate,
            theme_manager=getattr(win, "_theme_manager", None)), parent)

    def save(self) -> bool:
        enabled, threshold, chunk_sides, pause_ms, gate = self._dlg.values()
        return self._win._apply_big_job_guard(
            0 if not enabled else int(chunk_sides), int(threshold), int(pause_ms), bool(gate))

    def is_default(self) -> bool:
        try:
            return self.values() == (True, 60, 40, 400, True)
        except Exception:
            return False


class PrintSpeedPage(_DialogSettingsPage):
    title = "打印速度"

    def __init__(self, win, parent: QWidget | None = None):
        # 自动双面机型上这套参数没有消费者：原对话框整页置灰、保存按钮改成「关闭」，
        # 这里同样不给保存（灰掉的控件不回写配置）。
        self._readonly = win._printer_profile().auto_duplex is True
        dialog = _GUI.PrintSpeedDialog(
            None, win._printer_profile(),
            win._config.printer_name or "(系统默认打印机)")
        super().__init__(win, dialog, parent)
        dialog.calibrate_requested.connect(self._on_calibrate_requested)

    def _on_calibrate_requested(self):
        # 测速是「打 11 张纸」的副作用动作，不是保存；闸门仍在 _start_speed_calibration 里
        try:
            self._win._start_speed_calibration()
        except Exception:
            _GUI.logger.exception("打印测速启动失败")
            _GUI.QMessageBox.warning(self, "打印测速", "启动失败，详见日志。")

    def can_save(self) -> bool:
        # 2026-12-01（Phase 4）：这一页拆成两段 —— ①「下一单出纸闸门」（任何机型可写）
        # ②速度模型/测速（自动双面机型只读）。只要有一段可写，保存就该亮。
        return True

    def can_reset(self) -> bool:
        # 自动双面机型的速度段整段置灰、不参与保存，重置它没有意义；其余机型支持恢复本页默认。
        return not self._readonly

    def reset(self) -> None:
        """把本页可编辑项恢复为模型默认（只改控件，不落盘）；不等于对话框的「恢复自动学习」。"""
        if self._readonly:
            return
        dlg = self._dlg
        dlg._next_gate.setChecked(False)
        dlg._a.setValue(0.0)
        dlg._b.setValue(0.0)
        dlg._ratio.setValue(50)
        dlg._ready.setValue(0.0)
        try:
            dlg._sync_result()
        except Exception:
            _GUI.logger.debug("刷新打印速度结果区失败（忽略）", exc_info=True)

    def is_default(self) -> bool:
        if self._readonly:
            return True
        try:
            vals = self._dlg.values()
            return (vals.get("next_order_gate") is False
                    and float(vals.get("speed_manual_a", 0.0)) == 0.0
                    and float(vals.get("speed_manual_b", 0.0)) == 0.0
                    and abs(float(vals.get("gate_ratio", 0.5)) - 0.5) < 1e-9
                    and float(vals.get("flip_ready_sec", 0.0)) == 0.0)
        except Exception:
            return False

    def save(self) -> bool:
        vals = self._dlg.values()
        if self._readonly:
            # 速度那两段在这台机器上没人消费（灰掉的控件不回写配置），只写闸门开关。
            return self._win._apply_next_order_gate(bool(vals.get("next_order_gate")))
        return self._win._apply_print_speed(vals)

class DuplexCapabilityPage(_DialogSettingsPage):
    title = "打印机双面能力"

    def __init__(self, win, parent: QWidget | None = None):
        self._queue = (win._config.printer_name or "").strip()
        dialog = _GUI.PrinterDuplexCapabilityDialog(
            self._queue or "(系统默认打印机)",
            win._printer_profile(),
            verified_by=(win._config.cloud_owner_name or ""),
            parent=None)
        super().__init__(win, dialog, parent)
        self._form = self.layout().itemAt(0).widget() if self.layout().count() else None
        if not self._queue:
            hint = QLabel("先在顶栏选一台打印机，才能给它的双面能力盖章。")
            hint.setStyleSheet("color: #d68910; font-size: 12px;")
            self.layout().insertWidget(0, hint)
            if self._form is not None:
                self._form.setEnabled(False)

    def _control_state(self) -> tuple:
        # 不能拿 values() 比脏：它每次都带 verified_at=now，永远"有改动"
        dlg = self._dlg
        return (dlg._cap.currentIndex(), dlg._first.currentIndex(),
                dlg._reverse.currentIndex(), bool(dlg._rotate.isChecked()),
                dlg._by.text().strip())

    def mark_saved(self) -> None:
        super().mark_saved()
        self._state = self._control_state()

    def is_dirty(self) -> bool:
        if not self._queue:
            return False
        return self._control_state() != getattr(self, "_state", self._control_state())

    def dirty_item_count(self) -> int:
        cur = self._control_state()
        init = getattr(self, "_state", cur)
        if not self.is_dirty() or cur == init:
            return 0
        return max(1, sum(1 for a, b in zip(cur, init) if a != b))

    def can_save(self) -> bool:
        return bool(self._queue)

    def can_reset(self) -> bool:
        return bool(self._queue)

    def is_default(self) -> bool:
        # 与 C# 对齐：只比较本页可恢复的手动页序/旋转字段；自动双面人工结论与校准人保持原值。
        dlg = self._dlg
        return (dlg._first.currentIndex() == 0
                and dlg._reverse.currentIndex() == 0
                and bool(dlg._rotate.isChecked()) is True)

    def reset(self) -> None:
        """恢复手动页序 / 第 2 趟逆序 / 180° 旋转的模型默认；保留能力三态与校准人。"""
        if not self._queue:
            return
        dlg = self._dlg
        dlg._first.setCurrentIndex(0)       # 奇数页先打
        dlg._reverse.setCurrentIndex(0)     # 逆序
        dlg._rotate.setChecked(True)

    def save(self) -> bool:
        if not self._queue:
            return False
        ok = self._win._apply_duplex_capability(self._queue, self._dlg.values())
        if ok:
            # 存完后把「当前档案」那行也刷一遍，否则页面还显示保存前的结论（看不出生效了）
            try:
                self._dlg._show_current(self._win._printer_profile())
            except Exception:
                _GUI.logger.debug("刷新当前档案文案失败（忽略）", exc_info=True)
        return ok


class StartupSettingsPage(SettingsPage):
    """常规：开机自启 + 静默启动（开机只留托盘，不弹主窗口）。"""

    title = "常规"

    def __init__(self, win, parent: QWidget | None = None):
        super().__init__(win, parent)
        theme_manager = getattr(win, "_theme_manager", None)
        box = QVBoxLayout(self)
        box.setContentsMargins(0, 0, 0, 0)
        box.setSpacing(10)

        group = QGroupBox("启动")
        inner = QVBoxLayout(group)
        inner.setSpacing(8)

        self._chk = _GUI.ThemedCheckBox("登录 Windows 后自动启动本工具", theme_manager=theme_manager)
        self._chk.setToolTip(
            "把本工具登记到当前用户的启动项（注册表 HKCU\\...\\Run），不需要管理员权限。\n"
            "关掉开关立即移除，不用重启。")
        self._chk.toggled.connect(self._sync_enabled)
        inner.addWidget(self._chk)

        self._silent = _GUI.ThemedCheckBox("静默启动：不弹出主窗口，只留托盘图标", theme_manager=theme_manager)
        self._silent.setToolTip(
            "开机自启的命令行会带 --start-minimized：\n"
            "一开机就在托盘里待命，不挡在桌面上，双击托盘图标才打开主窗口。")
        inner.addWidget(self._silent)

        self._detail = QLabel("")
        self._detail.setWordWrap(True)
        self._detail.setTextInteractionFlags(Qt.TextSelectableByMouse)
        self._detail.setStyleSheet("color: #8a8f98; font-size: 12px;")
        inner.addWidget(self._detail)

        box.addWidget(group)

        hint = QLabel("提示：Windows 的「任务管理器 → 启动应用」里也能单独禁用它；"
                      "若在那里被禁用，本页仍会显示「已登记」。")
        hint.setWordWrap(True)
        hint.setStyleSheet("color: #8a8f98; font-size: 12px;")
        box.addWidget(hint)
        box.addStretch(1)

        self._sync_from_registry()
        self.mark_saved()

    # ── 表单 ──
    def values(self) -> dict:
        enabled = bool(self._chk.isChecked())
        return {"enabled": bool(self._chk.isChecked()),
                "silent": bool(self._silent.isChecked()) and enabled}

    def _sync_from_registry(self) -> None:
        try:
            st = _GUI.startup.status()
        except Exception as e:
            _GUI.logger.debug(f"读取开机自启状态失败（忽略）: {e}")
            st = {"enabled": False, "silent": False, "command": "", "expected": "",
                  "current": False}
        self._chk.setChecked(bool(st.get("enabled")))
        self._silent.setChecked(bool(st.get("silent")) if st.get("enabled") else False)
        self._sync_enabled()
        self._refresh_detail(st)

    def _sync_enabled(self, *_args) -> None:
        enabled = bool(self._chk.isChecked())
        self._silent.setEnabled(enabled)
        if not enabled:
            self._silent.setChecked(False)

    def _refresh_detail(self, st: dict | None = None) -> None:
        if st is None:
            try:
                st = _GUI.startup.status()
            except Exception:
                st = {"enabled": False}
        if not st.get("enabled"):
            self._detail.setText("当前未登记开机自启。")
            return
        cmd = st.get("command") or ""
        if not st.get("current", True):
            self._detail.setText(
                "⚠ 启动项里登记的还是旧路径（可能程序被移动过）：\n"
                f"    {cmd}\n"
                f"当前程序：{st.get('expected', '')}\n"
                "把上面的开关关掉再打开，即可改成现在的路径。")
            return
        self._detail.setText(f"已登记：\n    {cmd}")

    def reset(self) -> None:
        self._chk.setChecked(False)
        self._silent.setChecked(False)

    def is_default(self) -> bool:
        return self.values() == {"enabled": False, "silent": False}

    def save(self) -> bool:
        want = bool(self._chk.isChecked())
        silent = want and bool(self._silent.isChecked())
        try:
            ok, msg = _GUI.startup.set_enabled(want, silent)
        except Exception as e:
            _GUI.logger.exception("设置开机自启失败")
            _GUI.QMessageBox.warning(self, "开机自启", f"设置失败：{type(e).__name__}: {e}")
            return False
        self._sync_from_registry()
        if not ok:
            _GUI.QMessageBox.warning(self, "开机自启", msg)
            return False
        try:
            self._win._log(f"⚙ {msg}")
        except Exception:
            pass
        return True


class CloudSettingsPage(SettingsPage):
    """云端连接：从原来的「☁ 云端连接设置」对话框整页搬过来。"""

    title = "云端连接"

    # 后台网络结果的回程通道（2026-12-02 现场）：worker 线程里既不能碰控件、
    # 也不能用 QTimer.singleShot —— 普通 threading.Thread 没有 Qt 事件循环，
    # 那个「下一轮事件」回调永远不会执行。只有 Signal.emit 是线程安全的。
    token_issued = Signal(str, list, str)   # (token, scopes, error)
    claim_hint_ready = Signal(object)       # 云端设备列表取回后的接单状态缓存

    def __init__(self, win, parent: QWidget | None = None):
        super().__init__(win, parent)
        self.token_issued.connect(self._on_device_token_issued)
        self.claim_hint_ready.connect(self._on_claim_hint_ready)
        self._tm = getattr(win, "_theme_manager", None)
        cfg = win._config
        box = QVBoxLayout(self)
        box.setContentsMargins(0, 0, 0, 0)
        box.setSpacing(10)

        box.addWidget(QLabel("连接到你部署的后端服务器，接收小程序/APP 提交的打印任务。"))

        self.cloud_switch = _GUI.ThemedCheckBox("启用云端功能", theme_manager=self._tm)
        self.cloud_switch.setToolTip(
            "关闭后将以纯本地模式运行（本地订单库记录打印，收支清算显示本地订单统计）。"
            "切换后需重启应用生效。")
        self.cloud_switch.setChecked(bool(cfg.cloud_enabled))
        box.addWidget(self.cloud_switch)

        self.take_orders_switch = _GUI.ThemedCheckBox("启用接单（接收云端订单）", theme_manager=self._tm)
        self.take_orders_switch.setToolTip(
            "勾选后本机进入「可接单设备」列表，移动端提交订单时可选择向本机发送打印任务。\n"
            "多台设备可同时启用接单；未指定目标设备的订单由任一在线接单设备接收。")
        self.take_orders_switch.setChecked(bool(cfg.cloud_take_orders))
        box.addWidget(self.take_orders_switch)

        # 2026-12：接单与转换服务解耦 —— 暂停接单/未启用接单时仍可在后台做云端转换。
        self.convert_worker_switch = _GUI.ThemedCheckBox(
            "允许本机在后台提供云端转换服务（COM / 页数分析）", theme_manager=self._tm)
        self.convert_worker_switch.setToolTip(
            "勾选后，即使本机暂停接单或未启用接单，仍会接收管理员上传文档的页数分析与 COM 转换请求；\n"
            "普通用户文档的页数分析已迁回服务端 LibreOffice，不会下载到本机。")
        self.convert_worker_switch.setChecked(bool(getattr(cfg, "cloud_convert_worker", True)))
        box.addWidget(self.convert_worker_switch)

        self.order_schedule = copy.deepcopy(
            _GUI._order_schedule.normalize_schedule(getattr(cfg, "cloud_order_schedule", {})))
        schedule_row = QHBoxLayout()
        self.order_schedule_btn = QPushButton("⏰ 暂停接单时间段设置…")
        self.order_schedule_btn.setToolTip(
            "设置夜间/午休等暂停接单时段、手动暂停与本时段临时恢复。\n"
            "暂停接单期间不接收打印任务，订单留在云端排队，仍可提供转换服务。")
        self.order_schedule_btn.clicked.connect(self._on_open_order_schedule)
        schedule_row.addWidget(self.order_schedule_btn)
        schedule_row.addStretch(1)
        box.addLayout(schedule_row)
        self.pause_hint = QLabel("")
        self.pause_hint.setWordWrap(True)
        self.pause_hint.setStyleSheet("color: #8a8f98; font-size: 12px;")
        box.addWidget(self.pause_hint)
        self.cloud_switch.toggled.connect(self._refresh_pause_hint)
        self.take_orders_switch.toggled.connect(self._refresh_pause_hint)
        self._refresh_pause_hint()

        self.claim_hint = QLabel("")
        self.claim_hint.setWordWrap(True)
        self.claim_hint.setStyleSheet("color: #8a8f98; font-size: 12px;")
        box.addWidget(self.claim_hint)

        # 云端字体库（2026-11-29）：两项都默认关 —— 上传涉及字体授权，自动安装可能装到商业字体
        box.addWidget(QLabel("云端字体库："))
        self.font_auto_upload = _GUI.ThemedCheckBox(
            "自动上传云端缺的、本机装着的字体（仅用户自装）", theme_manager=self._tm)
        self.font_auto_upload.setToolTip(
            "只上传「本机用户字体目录里、且某台设备正在等」的字体；系统字体一律不传，"
            "子集文件也不传。\n"
            "字体可能受商业授权限制，默认关闭，请自行确认有同步权利。")
        self.font_auto_upload.setChecked(bool(getattr(cfg, "cloud_font_auto_upload", False)))
        box.addWidget(self.font_auto_upload)
        self.font_auto_install = _GUI.ThemedCheckBox(
            "缺字体时自动从云端装（不推荐给商业字体）", theme_manager=self._tm)
        self.font_auto_install.setToolTip(
            "字体检查发现缺字体、且云端有完整字体时，后台自动下载安装（仍会校验 sha256）。\n"
            "子集/冒充文件永不自动装；商业字体请保持关闭，手动挑选。")
        self.font_auto_install.setChecked(bool(getattr(cfg, "cloud_font_auto_install", False)))
        box.addWidget(self.font_auto_install)

        box.addWidget(QLabel("API 地址："))
        self.api_input = QLineEdit(cfg.cloud_api_url)
        self.api_input.setPlaceholderText("https://your-server.com")
        box.addWidget(self.api_input)

        # 地址体检就在输入框下面说清楚：出厂默认值 your-server.com 是模板占位域名，
        # 2026-12-02 现场就是它让云端对着不存在的服务器反复 SSL 报错（界面上没痕迹）。
        self.api_warn = QLabel("")
        self.api_warn.setWordWrap(True)
        self.api_warn.setStyleSheet("color: #c0392b; font-size: 12px;")
        box.addWidget(self.api_warn)
        self.api_input.textChanged.connect(self._refresh_api_warn)
        self._refresh_api_warn()

        box.addWidget(QLabel("WebSocket 地址："))
        self.ws_input = QLineEdit(cfg.cloud_ws_url)
        self.ws_input.setPlaceholderText("wss://your-server.com")
        box.addWidget(self.ws_input)

        box.addWidget(QLabel("认证 Token："))
        self.token_input = QLineEdit(cfg.cloud_token)
        self.token_input.setPlaceholderText(
            "打印机认证 token（全局 token，或用下面的按钮换本机专用 token）")
        self.token_input.setEchoMode(QLineEdit.Password)
        box.addWidget(self.token_input)

        self.device_tok_label = QLabel("")
        self.device_tok_label.setWordWrap(True)
        self.device_tok_label.setStyleSheet("color: #8a8f98; font-size: 12px;")
        box.addWidget(self.device_tok_label)
        self._fill_device_token_hint()

        issue_row = QHBoxLayout()
        self.issue_btn = QPushButton("🔑 重新签发本机 token")
        self.issue_btn.setToolTip(
            "用上面的认证 Token（需 admin 权限）为本机签发专用 token。\n"
            "签发后立即改用新 token 重连；服务端会作废旧 token（明文只显示这一次，工具自动保存）。")
        self.issue_btn.setEnabled(bool(win._cloud_client))
        self.issue_btn.clicked.connect(self._issue_device_token)
        issue_row.addWidget(self.issue_btn)
        issue_row.addStretch(1)
        box.addLayout(issue_row)

        text = ("🟢 已连接"
                if (win._cloud_client and win._cloud_client.is_connected()) else "🔴 未连接")
        self.status_label = QLabel(text)
        box.addWidget(self.status_label)

        if win._cloud_client and win._cloud_client.is_connected():
            self.disconnect_btn = QPushButton("断开连接")
            self.disconnect_btn.setObjectName("cloudDisconnected")
            self.disconnect_btn.clicked.connect(self._on_disconnect)
            box.addWidget(self.disconnect_btn)
        else:
            self.disconnect_btn = None

        box.addStretch(1)

        self._fill_claim_hint()
        if win._cloud_client and win._cloud_client.is_connected():
            threading.Thread(target=self._refresh_claim_hint, daemon=True).start()
        self.mark_saved()

    # ── 表单 ──
    def values(self) -> dict:
        return {
            "api_url": self.api_input.text().strip(),
            "ws_url": self.ws_input.text().strip(),
            "token": self.token_input.text().strip(),
            "enabled": bool(self.cloud_switch.isChecked()),
            "take_orders": bool(self.take_orders_switch.isChecked()
                                and self.cloud_switch.isChecked()),
            "convert_worker": bool(self.convert_worker_switch.isChecked()),
            "order_schedule": copy.deepcopy(self.order_schedule),
            # 自动上传已随 P1 生效：勾选状态就是配置值
            "font_auto_upload": bool(self.font_auto_upload.isChecked()),
            "font_auto_install": bool(self.font_auto_install.isChecked()),
        }

    def _on_open_order_schedule(self) -> None:
        from pause_schedule_dialog import PauseScheduleDialog
        dlg = PauseScheduleDialog(
            self._win, self.order_schedule,
            take_orders=bool(self.take_orders_switch.isChecked()))
        if dlg.exec() == QDialog.DialogCode.Accepted:
            self.order_schedule = dlg.result_config()
            self._refresh_pause_hint()
            self.edited.emit()

    def _refresh_pause_hint(self) -> None:
        try:
            state = _GUI._order_schedule.evaluate_pause_state(self.order_schedule)
            txt = "当前：" + _GUI._order_schedule.describe_state(self.order_schedule)
            effective_take = (self.take_orders_switch.isChecked()
                              and self.cloud_switch.isChecked())
            if state.paused and not effective_take:
                txt += "（未启用接单）"
            elif not effective_take:
                txt += "（未启用接单）"
            self.pause_hint.setText(txt)
        except Exception as e:  # noqa: BLE001
            self.pause_hint.setText(f"当前暂停状态计算失败: {e}")

    def _refresh_api_warn(self) -> None:
        """API 地址体检提示：空/占位值/协议不对时在输入框下面说清楚。"""
        try:
            import printer_config as _pc
            problem = _pc.cloud_url_problem(self.api_input.text())
        except Exception:
            problem = ""
        try:
            self.api_warn.setText(("⚠ " + problem) if problem else "")
            self.api_warn.setVisible(bool(problem))
        except Exception:
            pass

    def save(self) -> bool:
        return self._win._apply_cloud_settings(self)

    def reset(self) -> None:
        # 「恢复本页默认」= 回到当前已保存的配置（云端地址/Ttoken 没有出厂默认值可回）
        cfg = self._win._config
        self.api_input.setText(cfg.cloud_api_url or "")
        self.ws_input.setText(cfg.cloud_ws_url or "")
        self.token_input.setText(cfg.cloud_token or "")
        self.cloud_switch.setChecked(bool(cfg.cloud_enabled))
        self.take_orders_switch.setChecked(bool(cfg.cloud_take_orders))
        self.convert_worker_switch.setChecked(bool(getattr(cfg, "cloud_convert_worker", True)))
        self.order_schedule = copy.deepcopy(
            _GUI._order_schedule.normalize_schedule(getattr(cfg, "cloud_order_schedule", {})))
        self._refresh_pause_hint()
        self.font_auto_upload.setChecked(bool(getattr(cfg, "cloud_font_auto_upload", False)))
        self.font_auto_install.setChecked(bool(getattr(cfg, "cloud_font_auto_install", False)))

    def can_reset(self) -> bool:
        # 云端地址 / Token / 接单开关没有出厂默认值可回（reset 只是撤销未保存的编辑）。
        # 设置窗口据此隐藏「恢复本页默认」，需要撤销时用底栏「取消」即可。
        return False

    # ── 交互 ──
    def _on_disconnect(self) -> None:
        client = self._win._cloud_client
        if client is not None:
            client.stop()
        self.status_label.setText("🔴 未连接")
        if self.disconnect_btn is not None:
            self.disconnect_btn.setVisible(False)

    def refresh_connection_state(self) -> None:
        """按主窗口当前云端客户端刷新连接状态文字与「断开连接」按钮。"""
        try:
            client = getattr(self._win, "_cloud_client", None)
            connected = bool(client and client.is_connected())
            self.status_label.setText("🟢 已连接" if connected else "🔴 未连接")
            if connected:
                if self.disconnect_btn is None:
                    btn = QPushButton("断开连接")
                    btn.setObjectName("cloudDisconnected")
                    btn.clicked.connect(self._on_disconnect)
                    # 放在最底部弹簧之前（与 __init__ 里的控件顺序一致）
                    self.layout().insertWidget(max(0, self.layout().count() - 1), btn)
                    self.disconnect_btn = btn
                else:
                    self.disconnect_btn.setVisible(True)
            elif self.disconnect_btn is not None:
                self.disconnect_btn.setVisible(False)
        except Exception:
            _GUI.logger.debug("刷新云端连接状态失败（忽略）", exc_info=True)

    def refresh_after_apply(self) -> None:
        """保存成功后刷新页内派生文案（设备 token 提示 / 暂停提示 / 连接状态）。"""
        try:
            self._fill_device_token_hint()
        except Exception:
            _GUI.logger.debug("刷新设备 token 提示失败（忽略）", exc_info=True)
        try:
            self._refresh_pause_hint()
        except Exception:
            pass
        self.refresh_connection_state()

    def _fill_device_token_hint(self) -> None:
        if self._win._config.cloud_device_token:
            self.device_tok_label.setText(
                "🔑 本机专用 token：已启用（只存在本机配置文件，可在服务端单独吊销）")
        else:
            self.device_tok_label.setText(
                "🔑 本机专用 token：未启用（连接时会用全局 token 自动签发一次）")

    def _fill_claim_hint(self) -> None:
        try:
            st = getattr(self._win, "_cloud_printer_state_cache", {}) or {}
            if st.get("is_active"):
                self.claim_hint.setText("✅ 本机已启用接单（可接收云端订单）")
                return
            count = st.get("claiming_count", 0)
            if count > 0:
                self.claim_hint.setText(f"当前有 {count} 台设备启用接单；本机未启用")
            else:
                self.claim_hint.setText("当前无设备启用接单")
        except RuntimeError:
            pass          # 页面已随窗口销毁

    def _refresh_claim_hint(self) -> None:
        """后台线程里拉设备列表，结果用信号回 GUI 线程。

        2026-12-02 现场：这里原来是 ``QTimer.singleShot(0, self._fill_claim_hint)``，
        但本方法被 ``threading.Thread`` 调起，普通线程没有 Qt 事件循环 ⇒ 回调永远
        不执行，接单提示一直停在初始化时的旧文案。
        """
        try:
            client = self._win._cloud_client
            if client is None:
                return
            data = client.get_printer_devices()
            if not data:
                return
            claiming_count = sum(1 for d in data.get("devices", []) if d.get("is_active"))
            self.claim_hint_ready.emit({
                "claiming_count": claiming_count,
                "is_active": bool(client.take_orders),
            })
        except Exception:
            pass

    def _on_claim_hint_ready(self, state: dict) -> None:
        try:
            self._win._cloud_printer_state_cache = state
            self._fill_claim_hint()
        except RuntimeError:
            pass          # 页面已随窗口销毁

    def _issue_device_token(self) -> None:
        client = self._win._cloud_client
        if not client:
            self.device_tok_label.setText(
                "⚠ 云端未启用：先把「启用云端功能」保存并连上，再签发本机 token")
            return
        self.issue_btn.setEnabled(False)
        self.device_tok_label.setText("⏳ 正在签发本机 token…")

        def _net():
            err, tok, scopes = "", "", []
            try:
                tok, scopes = client.request_device_token(scopes=("print", "admin"))
            except Exception as e:      # noqa: BLE001
                err = str(e)
            if tok:
                # 服务端签发即轮换（旧 token 当场失效），而明文只返回这一次 ⇒ 必须先落盘
                # 再回界面（窗口在请求期间被关掉也不会丢）。落盘走 MainWindow 的唯一入口
                # _save_config(sync_ui=False)：它内部持有 _config_save_lock 且不读 QWidget
                # （后台线程价格同步/成员同步也走这条），不再直调 PrinterConfig.save。
                try:
                    self._win._config.cloud_device_token = tok
                    if self._win._save_config(sync_ui=False) is False and not err:
                        err = "保存本机 token 失败"
                except Exception as e:  # noqa: BLE001
                    err = f"保存本机 token 失败：{e}"
            # 2026-12-02 现场：这里原用 QTimer.singleShot(0, _done) 排队回 GUI，
            # worker 线程没有 Qt 事件循环 ⇒ 回调永远不跑，界面永久卡在
            # 「⏳ 正在签发本机 token…」（按钮也一直灰着）。必须走 Signal。
            self.token_issued.emit(tok, list(scopes), err)

        threading.Thread(target=_net, daemon=True).start()

    def _on_device_token_issued(self, tok: str, scopes: list, err: str) -> None:
        try:
            self.issue_btn.setEnabled(True)
            if not tok:
                self.device_tok_label.setText(f"❌ 签发失败：{err or '服务端没有返回 token'}")
                return
            client = self._win._cloud_client
            if client is not None:
                client.device_token = tok
            if err:
                self.device_tok_label.setText(
                    f"⚠ 已签发并切换本机 token，但{err}；重启后需要重新签发")
            else:
                self.device_tok_label.setText(
                    f"✅ 已签发并切换本机 token（scopes={','.join(scopes) or 'print'}），正在重连…")
            if client is not None:
                try:
                    client.stop()
                    client.start()
                except Exception as e:
                    _GUI.logger.warning(f"切换本机 token 后重连失败: {e}")
        except RuntimeError:
            pass                  # 窗口已关闭、控件已销毁


_EXPORT_NAMES = (
    "BigJobGuardPage",
    "BlankSplitPage",
    "CloudSettingsPage",
    "DefaultTaskOptionsPage",
    "DuplexCapabilityPage",
    "PrintScalePage",
    "PrintSpeedPage",
    "SettingsPage",
    "StartupSettingsPage",
    "_DialogSettingsPage",
)
