# -*- coding: utf-8 -*-
"""MainWindow · 运维 Mixin（G6）：系统托盘、自更新、外部打印监视、智能助手控制口接线、本设备所有者。

2026-12-22 单文件巨石拆分：自 gui.py MainWindow 纯搬运（方法体零改动）。
依赖契约：只依赖 self（MainWindow 实例状态）与 gui.py 模块级名字（经 _GUI.<name> 动态读取）。
"""
from __future__ import annotations

import os
import threading
import time
from PySide6.QtCore import Qt, QEvent, QUrl
from PySide6.QtGui import QIcon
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

class OpsMixin:
    """系统托盘 / 自更新 / 外部打印监视 / 智能助手控制口 / 本设备所有者。"""

    # ---- 系统托盘（后台常驻）----

    def _setup_tray(self):
        """建托盘图标 + 右键菜单（4.6.0 起：关窗口 = 收回托盘，程序继续在后台跑）。

        图标用程序 LOGO（HN_printer.png，安装包里就有；.ico 只给安装程序用、不随包分发）。
        托盘不可用时 self._tray 保持 None，closeEvent 退回旧行为「关窗口即退出」——
        绝不能把程序藏进一个不存在的托盘里，变成"进程还在但人找不到"。
        """
        self._tray = None
        try:
            from tray_icon import TrayController
            icon_path = os.path.join(os.path.dirname(os.path.abspath(__file__)), "HN_printer.png")
            icon = QIcon(icon_path) if os.path.isfile(icon_path) else self.windowIcon()
            ctrl = TrayController(self, icon, _GUI.APP_VERSION)
            if ctrl.start():
                self._tray = ctrl
                self._log("🖥 已常驻系统托盘：关闭窗口不会退出进程，要退出请右键托盘图标 → 退出")
                # 2026-11-11 现场（用户报「标签页管理器开着时从托盘退出，程序直接消失、订单还留着」）：
                # Qt 默认 quitOnLastWindowClosed=True —— 主窗常驻托盘时是不可见的，最后可见的那个
                # 对话框（标签页管理器 / 未完成确认框）一关，Qt 就直接结束事件循环，
                # closeEvent 里「还有没打完的 / 放弃上报 / 保存配置」一步都没机会走。
                # 常驻期间必须关掉它：真退出只有 _quit_app 一条路（它自己 QApplication.quit()）。
                # 托盘不可用时这条不执行，仍保持默认值（关窗即退出，不会留下"没有窗口的进程"）。
                _GUI.QApplication.setQuitOnLastWindowClosed(False)
            else:
                ctrl.deleteLater()
        except Exception as e:
            _GUI.logger.warning(f"创建系统托盘失败（关闭窗口仍按旧行为退出）: {e}")

    def _minimize_to_tray(self):
        """关窗口 → 收回托盘（云端接单 / 外部打印监视 / 预约出纸都不中断）。"""
        self.hide()
        if getattr(self, "_tray", None) is not None:
            self._tray.notify_hidden()
        self._log("🖥 窗口已收进系统托盘，程序继续在后台运行")
        try:
            from layout_diag import snapshot as _diag
            _diag(self, "转入托盘")
        except Exception as e:
            _GUI.logger.debug(f"布局取证失败（忽略）: {e}")

    def _restore_from_tray(self):
        """从托盘恢复主窗口（显示应用 / 双击图标 / 重复启动置前 共用）。"""
        # 布局取证：开机自启（--start-minimized）的窗口从未 show 过，这里是它的首次显示。
        # 恢复前/后/+0ms/+800ms 各记一次，用来判断"布局在隐藏态算错"还是"show 之后才崩"。
        _diag = None
        try:
            from layout_diag import snapshot as _diag_fn
            _diag = _diag_fn
            _diag(self, "恢复前")
        except Exception as e:
            _GUI.logger.debug(f"布局取证不可用（忽略）: {e}")
        if self.isMinimized():
            self.showNormal()
        elif not self.isVisible():
            self.show()
        self.setWindowState((self.windowState() & ~Qt.WindowMinimized) | Qt.WindowActive)
        self.raise_()
        self.activateWindow()
        if _diag is not None:
            def _diag_later(_tag):
                # 窗口可能在 800ms 内被关掉（托盘退出/崩溃重建）：自毁对象的调用会抛
                # RuntimeError，PySide6 的槽里未捕获异常会直接带走进程，必须自己吞。
                try:
                    _diag(self, _tag)
                except Exception:
                    pass
            try:
                _diag(self, "恢复后·立即")
                _GUI.QTimer.singleShot(0, lambda: _diag_later("恢复后·下一轮事件"))
                _GUI.QTimer.singleShot(800, lambda: _diag_later("恢复后·+800ms"))
            except Exception as e:
                _GUI.logger.debug(f"布局取证失败（忽略）: {e}")

    def _bring_main_window_to_front(self):
        """把主窗口叫到最前面（程序主动把操作员切到某个标签页时用）。

        为什么单独一个函数（2026-11-18 用户现场）：`_restore_from_tray()` 只保证"窗口是
        可见的"，被别的程序盖住（可见、非前台）时它什么都不做 —— 退出确认框点「去到这个
        标签页」后标签页确实切了，主窗口却仍在浏览器后面，操作员看到的就是"点了没反应"。
        三种状态都要能叫回来：最小化 → showNormal；收进托盘（hide）→ show；
        只是被盖住 → raise/activate，Qt 抢不到前台时用 Win32 兜底。
        """
        self._restore_from_tray()
        try:
            _wh = self.windowHandle()
            if _wh is not None:
                _wh.requestActivate()
        except Exception as e:
            _GUI.logger.debug(f"requestActivate 失败（继续 Win32 兜底）: {e}")
        try:
            import ctypes
            from ctypes import wintypes

            _u32 = ctypes.windll.user32
            _u32.GetForegroundWindow.restype = wintypes.HWND
            _u32.GetWindowThreadProcessId.argtypes = [wintypes.HWND,
                                                      ctypes.POINTER(wintypes.DWORD)]
            _u32.GetWindowThreadProcessId.restype = wintypes.DWORD
            _u32.AttachThreadInput.argtypes = [wintypes.DWORD, wintypes.DWORD, wintypes.BOOL]
            _u32.SetForegroundWindow.argtypes = [wintypes.HWND]
            _u32.SetForegroundWindow.restype = wintypes.BOOL
            _u32.BringWindowToTop.argtypes = [wintypes.HWND]
            _hwnd = wintypes.HWND(int(self.winId()))
            if _u32.SetForegroundWindow(_hwnd):
                return
            # 前台锁：SetForegroundWindow 只对"当前前台进程"放行。被拒时把本线程的输入
            # 队列临时挂到当前前台线程上再抢一次，成功后摘下来（失败也只是任务栏闪一下，
            # 窗口已经 raise 过，不影响使用）。
            _tid_me = ctypes.windll.kernel32.GetCurrentThreadId()
            _fg = _u32.GetForegroundWindow()
            _tid_fg = _u32.GetWindowThreadProcessId(_fg, None) if _fg else 0
            _attached = False
            if _tid_fg and _tid_fg != _tid_me:
                _attached = bool(_u32.AttachThreadInput(_tid_me, _tid_fg, True))
            try:
                _u32.BringWindowToTop(_hwnd)
                _u32.SetForegroundWindow(_hwnd)
            finally:
                if _attached:
                    _u32.AttachThreadInput(_tid_me, _tid_fg, False)
        except Exception as e:
            _GUI.logger.debug(f"Win32 置前兜底失败（窗口已 raise，忽略）: {e}")

    def _ensure_visible_for_close_dialog(self):
        """退出流程要弹确认框之前，才把藏在托盘里的主窗口叫回前台。

        为什么不再在 _quit_app 里无条件 `_restore_from_tray()`（2026-11-01 现场）：
        用户从托盘点「退出」时，如果没有任何需要确认的东西（订单全打完 / 标签页全空），
        程序只是"亮一下再死"—— 那个 show() 会闪出一个还没来得及重绘的白窗口，紧接着
        进程退出（现场原话：「突然置于前台然后画面全白，然后退出」）。确认框都是主窗口的
        子窗口，看不见父窗口等于没弹，所以只在真要问的时候才 show，别的路径一帧都不亮。
        """
        try:
            if not self.isVisible():
                self._restore_from_tray()
        except Exception as e:
            _GUI.logger.debug(f"退出前恢复主窗口失败（继续退出）: {e}")

    def _close_modal_dialogs_for_quit(self):
        """真退出前先收掉模态子窗（标签页管理器等 exec() 中的对话框）。

        为什么必须先收（2026-11-11 现场）：这些窗是主窗的子窗，`exec()` 把事件循环占在
        它们自己那一层；此时 `close()` 的收尾（未完成确认 / 放弃上报 / 保存配置）要么被挡住，
        要么刚跑完 Qt 就按「最后可见窗口关了」把进程结束 —— 表现就是"程序直接没了、订单还在"。
        关掉它们 = 操作员在点「退出」时也已经同意离开这一层，收尾流程随即接管。
        """
        try:
            dlg = getattr(self, "_tab_manager_dialog", None)
            if dlg is not None and dlg.isVisible():
                dlg.reject()
        except (AttributeError, RuntimeError):
            pass
        # 兜底：任何还活着的模态窗（未完成确认、补录、半成品补救…）一并收掉。
        # 上面已经 reject 过的不再重复；最多收 5 个，防死循环。
        try:
            for _ in range(5):
                modal = _GUI.QApplication.activeModalWidget()
                if modal is None or modal is self:
                    break
                if hasattr(modal, "reject"):
                    modal.reject()
                else:
                    modal.close()
        except (AttributeError, RuntimeError):
            pass

    def _quit_app(self):
        """真正的退出（关窗口只是收回托盘）。

        三个入口共用：文件 → 退出、托盘 → 退出、更新安装前自动退出。
        窗口藏在托盘里时**不**预先叫回前台 —— 只有 closeEvent 里真要弹确认框时才 show
        （见 _ensure_visible_for_close_dialog；否则会闪一下白窗口）。
        """
        # 2026-11-11 现场：标签页管理器（exec() 模态窗）开着时从托盘退出，程序直接消失、
        # 标签页与订单原样留在配置里。模态循环还占着事件循环，主窗的 close() 走不完收尾。
        # 所以先把模态子窗收掉（等于点「关闭」），再让 closeEvent 正常跑确认流程。
        self._close_modal_dialogs_for_quit()
        self._force_quit = True
        self._close_done = False
        self.close()
        if self._force_quit and not self._close_done:
            # close() 没能把 closeEvent 走完（还有别的 exec() 模态窗）→ 再收一次、再试一次
            self._close_modal_dialogs_for_quit()
            self.close()
        # closeEvent 里任何一处 event.ignore()（用户改主意）都会把 _force_quit 复位，
        # 走到这里还亮着 ⇒ 真的退：收掉托盘图标再退进程（否则通知区留残影）。
        if self._force_quit:
            if getattr(self, "_tray", None) is not None:
                self._tray.stop()
            _GUI.QApplication.quit()
        else:
            # 退出被用户在确认框里取消（攒批纸叠 / 打印进行中 / 未打印标签页）：
            # 本次不装更新，并清掉两处一次性标记 —— 否则下一次普通关窗会跳过
            # 「未打印标签页」确认，把订单静默放弃；残留的待装清单也会在下次退出时诈尸。
            self._pending_update_install = None
            self._update_install_confirmed = False


    # ---- 自更新（检查 / 下载 / 触发静默安装）----

    def _set_update_menu_state(self, busy: bool, label: str = ""):
        """更新相关菜单项状态：检查/下载期间禁用，防重复触发。"""
        action = getattr(self, '_update_action', None)
        if action is None:
            return
        action.setEnabled(not busy)
        if busy:
            action.setText(label)
            return
        # 2026-11-03：查到新版本却在菜单里「隐身」= 操作员永远想不起来点。
        # 桌面常驻进程可能好几天不重启（现场：DESKTOP-REDACTED 跑着 4.6.0，
        # 08:20 看到 4.6.1 提示后一直没升，12:51 的补报仍丢归属）。菜单文案常驻标记。
        pending = str(getattr(self, '_update_pending_version', '') or '')
        action.setText(f"检查更新(&U) ⬆ 有新版本 v{pending}" if pending else "检查更新(&U)")

    def _start_update_check(self, manual: bool = False, quiet: bool = False):
        """启动检查更新（后台线程，结果经 _updateCheckDone 信号回主线程）。

        `quiet=True`：后台周期复检（每 2 小时）——只更新菜单标记 + 写日志，**不弹窗**，
        不打断正在进行的打印。启动检查（manual=False 且 quiet=False）仍弹一次提示窗。
        """
        if self._update_checking:
            return
        self._update_checking = True
        self._update_check_quiet = bool(quiet)
        self._set_update_menu_state(True, "检查更新中...")
        if manual:
            self._log("☁ 正在检查更新...")
        threading.Thread(target=self._update_check_worker, args=(manual,), daemon=True).start()

    def _update_check_worker(self, manual: bool):
        try:
            from updater import (fetch_update_info, compare_versions, VersionFormatError,
                                 last_reject_reason)
            manifest = fetch_update_info()
            if not manifest:
                # 区分「网络/服务器问题」与「清单被安全校验拒绝」（host 白名单/哈希必填/验签）：
                # 后者必须让操作员看见原因，不能混成"检查更新失败，请检查网络"。
                reject = last_reject_reason()
                if reject:
                    self._updateCheckDone.emit(("rejected", reject, manual))
                elif manual:
                    self._updateCheckDone.emit(("latest", None, manual))
                else:
                    self._updateCheckDone.emit(("none", None, manual))
                return
            try:
                newer = compare_versions(_GUI.APP_VERSION, manifest.get("version", ""))
            except VersionFormatError as e:
                # 版本号含非数字段（如 "4.5.13a"）：显式报错，绝不静默当作"无更新"
                self._updateCheckDone.emit(("manifest_error", str(e), manual))
                return
            if newer:
                self._updateCheckDone.emit(("available", manifest, manual))
            elif manual:
                self._updateCheckDone.emit(("latest", None, manual))
            else:
                self._updateCheckDone.emit(("none", None, manual))
        except Exception:
            self._updateCheckDone.emit(("error", None, manual))

    def _on_update_check_result(self, result):
        kind, manifest, manual = result
        self._update_checking = False
        quiet = bool(getattr(self, '_update_check_quiet', False))
        self._update_check_quiet = False
        # 菜单标记：有新版本就常驻显示；确认已是最新/没有清单则清掉
        if kind == "available" and isinstance(manifest, dict):
            self._update_pending_version = str(manifest.get("version") or "")
        elif kind in ("latest", "none", "error", "rejected", "manifest_error"):
            if kind in ("latest", "none"):
                self._update_pending_version = ""
        if kind in ("ready", "download_fail", "code_fail"):
            self._on_update_ready(result)
            return
        # 检查结束（无更新/有更新待确认）→ 恢复菜单项
        self._set_update_menu_state(False)
        if kind == "available":
            version = manifest.get("version", "")
            notes = (manifest.get("notes") or "").strip()
            # 下载码体系（4.7.0+）：清单可以不带 url，改由「凭码换令牌」拿下载地址。
            # 判断只认「有没有 url」，不看版本号 —— 过渡期两种清单都能被同一条逻辑处理。
            try:
                from updater import manifest_needs_code
                needs_code = manifest_needs_code(manifest)
            except Exception:
                needs_code = False
            # 「重新输入下载码」用：不开新一轮网络请求也能重试（版本信息已经校验过了）
            self._update_needs_code_manifest = manifest if needs_code else None
            msg = f"发现新版本 v{version}（当前 v{_GUI.APP_VERSION}）"
            if notes:
                msg += f"\n\n更新说明：\n{notes}"
            if quiet:
                # 周期复检：不弹窗（可能正在打印），只留菜单标记 + 日志
                self._log(f"⬆ 后台检查发现新版本 v{version}（当前 v{_GUI.APP_VERSION}），"
                          f"点「帮助 → 检查更新」升级")
                return
            if manual:
                # S1-02 改动 4（2026-10-23）：只有**这一次明确点击**才允许进入下载 → 生成
                # update.cmd（/VERYSILENT 静默安装）。
                # 2026-11-24 用户要求：不再「先弹一句话框再弹输入框」——直接开左右两栏的
                # 「发现新版本」窗口（左 COS 要码 / 右 GitHub 免费），选哪栏由用户当场决定。
                # 这也是唯一能让更新进入下载的入口：窗口里的按钮点下去才调 _perform_update。
                self._prompt_update_channel(manifest, needs_code=needs_code)
            else:
                # 启动检查（manual=False）：**只提示**，不下载、不写 update.cmd、不安装。
                # 用户此刻多半正要开工，自动装会打断打印（旧行为：启动 4 秒弹「是否立即更新」，
                # 默认按钮还是「是」）。这里只给一个「稍后」，把决定权交回菜单。
                msg += ("\n\n为避免打断正在进行的打印，启动时不会自动更新。\n"
                        "需要升级时请点「帮助 → 检查更新」手动下载安装，\n"
                        "也可以直接到 GitHub Release 下载。")
                box = _GUI.QMessageBox(self)
                box.setIcon(_GUI.QMessageBox.Information)
                box.setWindowTitle("发现新版本")
                box.setText(msg)
                btn_gh = box.addButton("从 GitHub 下载", _GUI.QMessageBox.ActionRole)
                btn_later = box.addButton("稍后", _GUI.QMessageBox.RejectRole)
                box.setDefaultButton(btn_later)
                box.exec()
                if box.clickedButton() is btn_gh:
                    self._open_github_release()
        elif kind == "rejected":
            # 清单没通过安全校验（host 白名单 / 哈希必填 / ed25519 验签）→ 绝不降级更新。
            detail = manifest if isinstance(manifest, str) else str(manifest)
            self._log(f"⚠ 更新清单未通过安全校验，已拒绝本次更新：{detail}")
            if manual:
                _GUI.QMessageBox.warning(
                    self, "检查更新",
                    f"更新清单未通过安全校验，已拒绝本次更新：\n{detail}\n\n"
                    "（可能是清单被篡改，或发布流程未按新规签名；请联系发布者核对。）")
        elif kind == "latest" and manual:
            _GUI.QMessageBox.information(self, "检查更新", f"当前已是最新版本 v{_GUI.APP_VERSION}")
        elif kind == "manifest_error":
            # 版本号含非数字段 → 显式报错。旧实现会把非数字段归零，导致此类版本
            # 永远判定为"不更新"，发布者无从察觉（静默失效）。
            detail = manifest if isinstance(manifest, str) else str(manifest)
            self._log(f"⚠ 更新清单版本号格式非法，已跳过本次更新：{detail}")
            if manual:
                _GUI.QMessageBox.warning(
                    self, "检查更新",
                    f"更新清单版本号格式非法，已拒绝本次更新：\n{detail}\n\n"
                    "版本号只允许纯数字点分段（如 4.5.14），请联系发布者修正。")
        elif kind == "error" and manual:
            _GUI.QMessageBox.warning(self, "检查更新", "检查更新失败，请检查网络连接后重试")

    def _perform_update(self, manifest: dict, code: str = ""):
        """用户明确点击后才走到这里：检查打印状态 → 下载进度窗口 → 后台下载
        → 生成 update.cmd（/VERYSILENT）→ 退出主程序。

        S1-02 改动 4（2026-10-23）：本方法是**唯一**能让更新进入"下载 + 静默安装"的入口，
        只由 _on_update_check_result 的 manual 分支在用户明确选择后调用；
        启动自动检查不会、也不能调用它。

        2026-11：`code` 非空表示走「下载码 → 短时令牌 → COS」这条内部通道；
        否则说明清单自带 url（过渡期的老清单）。
        """
        if self._worker and self._worker.isRunning():
            reply = _GUI.QMessageBox.question(
                self, "正在打印",
                "当前有打印任务正在进行。\n更新需要退出程序，建议先完成打印。\n\n仍要立即更新吗？",
                _GUI.QMessageBox.Yes | _GUI.QMessageBox.No, _GUI.QMessageBox.No)
            if reply != _GUI.QMessageBox.Yes:
                return
        self._log(f"☁ 开始下载更新安装包 v{manifest.get('version', '')}...")
        self._set_update_menu_state(True, "更新下载中...")
        # 下载进度弹窗（可取消）
        from PySide6.QtWidgets import QProgressDialog
        dlg = QProgressDialog("正在连接服务器...", "取消", 0, 100, self)
        dlg.setWindowTitle("正在下载更新")
        dlg.setWindowModality(Qt.WindowModal)
        dlg.setMinimumDuration(0)
        dlg.setAutoClose(False)
        dlg.setAutoReset(False)
        dlg.setMinimumWidth(360)
        dlg.show()
        self._update_dlg = dlg
        self._update_cancelled = False
        self._updateProgress.connect(self._on_update_progress)
        dlg.canceled.connect(self._on_update_download_cancel)
        threading.Thread(target=self._update_download_worker, args=(manifest, code),
                         daemon=True).start()

    def _on_update_progress(self, downloaded: int, total: int):
        """主线程：更新下载进度弹窗。"""
        dlg = getattr(self, '_update_dlg', None)
        if not dlg:
            return
        if total > 0:
            dlg.setMaximum(total)
            dlg.setValue(downloaded)
            dlg.setLabelText(
                f"正在下载更新… {downloaded / 1048576:.1f} / {total / 1048576:.1f} MB")
        else:
            dlg.setMaximum(0)  # 未知总大小 → 忙碌态

    def _on_update_download_cancel(self):
        """用户取消下载 → 通知后台线程中止（回调返回 False 抛 UpdateCancelled）。"""
        self._update_cancelled = True
        self._log("☁ 已取消更新下载")

    def _update_download_worker(self, manifest: dict, code: str = ""):
        """后台：下载安装包（带进度回调）→ 哈希校验 → 把「待安装」材料交回主线程。

        2026-11-27：这里**只下载，不装**。旧写法在这里就 `write_update_cmd` +
        `_run_cmd_minimized` 把安装器拉起来，而 update.cmd 的等待循环有上限（约 1~2 分钟），
        到点不管主进程是否还活着都会静默安装 —— 用户点「稍后安装」继续打单，过一两分钟
        安装器就会把正在运行的程序目录删掉。现在改成：这里只算好 install_dir / start_cmd，
        真正写 cmd 与启动都发生在用户点「立即安装」且退出确认全部走完之后
        （_prepare_update_install / _run_pending_update_install）。
        """
        try:
            from updater import (prepare_update, prepare_update_with_code, DownloadCodeError,
                                 device_id, build_update_start_command)
            import sys as _sys

            def _progress(downloaded: int, total: int):
                # 回调在下载线程：经信号回主线程更新弹窗；返回 False 表示用户取消
                self._updateProgress.emit(int(downloaded), int(total))
                return not getattr(self, '_update_cancelled', False)

            # S1-02（2026-10-23）：user_confirmed=True —— 本函数只由 _perform_update（用户
            # 明确点击）启动；updater 会再次校验清单（host 白名单 + 哈希必填 + ed25519 验签），
            # 验签失败在这里就会返回 None，一步安装包都不会下载。
            if code:
                # 内部通道：清单里没有下载地址，凭下载码换一枚 10 分钟、单次使用的令牌，
                # 服务端 302 到 COS 预签名直链。哈希仍然只认**签名过的清单**。
                try:
                    result = prepare_update_with_code(
                        manifest, _GUI.APP_VERSION, code, hwid=device_id(),
                        progress_cb=_progress, user_confirmed=True)
                except DownloadCodeError as e:
                    _GUI.logger.warning(f"下载码校验失败: {e.code} {e.message}")
                    self._updateCheckDone.emit(
                        ("code_fail", (e.message, bool(e.suggest_github)), False))
                    return
            else:
                result = prepare_update(manifest, _GUI.APP_VERSION, progress_cb=_progress,
                                        user_confirmed=True)
            if not result:
                self._updateCheckDone.emit(("download_fail", None, False))
                return
            setup_path, exe_path = result
            # 启动新程序的完整命令 + 显式安装目录：
            # - 打包版：/DIR 指向当前程序目录（保证更新永远装到当前安装位置，
            #   无论发布者是否修改默认安装路径，已装用户都能原地升级）；启动即当前 exe
            # - 源码版：不装安装包到当前目录，保持安装包默认位置；启动用 cd /d + 相对文件名
            if getattr(_sys, "frozen", False):
                install_dir = os.path.dirname(exe_path)
                # R6：C# 5.x 安装器会删掉 HN打印工具.exe、换成 Hn.Desktop.exe 且静默安装
                # 不自动启动；启动命令按目标目录里新 exe 是否存在选择，不写死版本号。
                start_cmd = build_update_start_command(exe_path, install_dir)
            else:
                install_dir = ""
                script_dir = os.path.dirname(os.path.abspath(_sys.argv[0]))
                argv0 = os.path.basename(_sys.argv[0]) or "main.py"
                start_cmd = (
                    f'cd /d "{script_dir}" & start "" "{exe_path}" "{argv0}"')
            # 2026-11-27：只把材料交回主线程。用户点「立即安装」之前**不写 cmd、不启动安装器**
            # （原因见本方法文档串：update.cmd 的等待循环有上限，超时后会在程序运行中静默安装）。
            self._updateCheckDone.emit(("ready", manifest, {
                "setup_path": setup_path,
                "exe_path": exe_path,
                "install_dir": install_dir,
                "start_cmd": start_cmd,
            }))
        except Exception as e:
            _GUI.logger.error(f"更新准备失败: {e}")
            self._updateCheckDone.emit(("download_fail", None, False))

    def _on_update_ready(self, result):
        kind, manifest, _manual = result
        # 恢复更新菜单项（下载/安装流程结束）
        self._set_update_menu_state(False)
        # 关闭下载进度弹窗
        dlg = getattr(self, '_update_dlg', None)
        if dlg is not None:
            dlg.close()
            self._update_dlg = None
        if kind == "ready":
            spec = _manual if isinstance(_manual, dict) else {}
            self._log(f"☁ 更新安装包已就绪 v{manifest.get('version', '')}")
            self._update_install_confirmed = False
            if not self._confirm_install_update(manifest, spec):
                # 收起进度弹窗后**不退出**：安装包留在 ready\，下次点「检查更新」直接复用
                return
            self._log("☁ 即将退出并自动安装新版本...")
            # 必须走 _quit_app：4.6.0 起裸 close() 只是收进托盘，update.cmd 等不到进程退出，
            # 安装永远装不上。_quit_app 置 _force_quit 走完整退出流程。
            self._quit_app()  # update.cmd 轮询到进程退出后执行静默安装并启动新版本
        elif kind == "code_fail":
            message, suggest_github = (manifest if isinstance(manifest, tuple)
                                       else (str(manifest), True))
            self._log(f"⚠ 下载码未通过校验：{message}")
            # 2026-11-24：不再单开一个「下载码未通过校验」框 —— 回到同一个左右两栏窗口，
            # 把失败原因显示在左栏（用户可以就地改码，或直接改走右栏 GitHub）。
            manifest2 = getattr(self, '_update_needs_code_manifest', None)
            if isinstance(manifest2, dict):
                self._prompt_update_channel(manifest2, needs_code=True, error=message)
            else:
                box = _GUI.QMessageBox(self)
                box.setIcon(_GUI.QMessageBox.Warning)
                box.setWindowTitle("下载码未通过校验")
                box.setText(f"{message}\n\n"
                            "下载码由超级管理员创建，形如 ABCD-EFGH，区分不了大小写。")
                btn_gh = None
                if suggest_github:
                    btn_gh = box.addButton("从 GitHub 下载", _GUI.QMessageBox.AcceptRole)
                btn_close = box.addButton("关闭", _GUI.QMessageBox.RejectRole)
                box.setDefaultButton(btn_gh or btn_close)
                box.exec()
                if btn_gh is not None and box.clickedButton() is btn_gh:
                    self._open_github_release()
        elif kind == "download_fail":
            if getattr(self, '_update_cancelled', False):
                _GUI.QMessageBox.information(
                    self, "更新已取消",
                    "更新下载已取消。\n\n（已下载的部分会保留，下次点「检查更新」接着下，"
                    "不会从头再来。）")
            else:
                _GUI.QMessageBox.warning(self, "更新失败", "下载或准备更新安装包失败，请稍后重试。")

    def _confirm_install_update(self, manifest: dict, spec: dict = None) -> bool:
        """下载完成 → 先按退出流程处理未完成订单，再明确问「立即安装 / 稍后」。

        2026-11-27 现场（用户原话）：「只有个『下载完成』，没有自动进行安装，
        或者弹出什么提示框，如果有未完成的订单，需要转到标签页（和退出时同样的逻辑）」。

        根因：ready 分支原来直接 `_quit_app()`，而退出流程会被 closeEvent 里的
        「有未打印的标签页」确认框接住 —— 用户在**那个**框里点「取消」等于不退出，
        update.cmd 等不到进程退出，安装包就永远躺在 ready\\ 里没人管，界面上一句
        「下载完成」之后就再没动静了。现在把这一步摊开：先说清楚要退出安装，
        未完成订单给和关窗时一模一样的三个去处（去标签页 / 标签页管理器 / 确定退出）。

        `spec` 是下载线程交回来的材料（setup_path / exe_path / install_dir / start_cmd）；
        **只有**用户在这里点「立即安装」才会写 update.cmd，且启动安装器还要等退出确认全部走完
        （见 _prepare_update_install / _run_pending_update_install）。
        """
        self._ensure_visible_for_close_dialog()
        info = self._unfinished_tabs_info()
        if info:
            choice = self._ask_unfinished_tabs(info)
            if choice != "quit":
                self._log(f"☁ 更新已就绪，但还有未打印的文件（{choice}）：先处理，暂不安装")
                if choice == "goto" and info:
                    self._goto_tab(info[0]["key"])
                elif choice == "manager":
                    self._show_tab_manager()
                return False
            # 上面已经问过一次「确定要带着未打印的标签页退出吗」→ closeEvent 不再问第二遍
            self._update_install_confirmed = True
        ver = str((manifest or {}).get("version") or "")
        box = _GUI.QMessageBox(self)
        box.setIcon(_GUI.QMessageBox.Question)
        box.setWindowTitle("更新已下载完成")
        box.setText(f"v{ver} 的安装包已下载并通过校验。\n\n"
                    "现在安装吗？程序会先退出，装好后自动重新打开。\n"
                    "选「稍后安装」也不会白下：安装包留在本地，下次检查更新直接复用。")
        btn_now = box.addButton("立即安装并重启", _GUI.QMessageBox.AcceptRole)
        btn_later = box.addButton("稍后安装", _GUI.QMessageBox.RejectRole)
        box.setDefaultButton(btn_now)
        box.exec()
        if box.clickedButton() is not btn_now:
            self._update_install_confirmed = False  # 这次不退出，别影响以后正常的关窗确认
            self._log("☁ 更新已下载：本次不安装（安装包已保留，下次不会再下载）")
            return False
        if not self._prepare_update_install(manifest, spec or {}):
            self._update_install_confirmed = False  # 没准备成功 → 不退出，用户可重试
            return False
        self._update_install_confirmed = True
        return True

    def _prepare_update_install(self, manifest: dict, spec: dict) -> bool:
        """用户确认「立即安装」后才写 update.cmd 与回滚说明；写不出来就地报错、不退出。

        2026-11-27：这两步原来在下载线程里、用户还没看到确认框时就做了。现在必须在这里，
        因为「写 cmd」本身是安全的，「启动 cmd」才是危险的（启动点见 _run_pending_update_install）；
        在这里写还能把磁盘错误当场告诉用户，而不是静默失败。
        """
        setup_path = str(spec.get("setup_path") or "")
        exe_path = str(spec.get("exe_path") or "")
        start_cmd = str(spec.get("start_cmd") or "")
        install_dir = str(spec.get("install_dir") or "")
        if not (setup_path and exe_path and start_cmd):
            _GUI.QMessageBox.warning(self, "更新准备失败",
                                "安装包信息不完整，请重新点「检查更新」。")
            return False
        try:
            from updater import write_update_cmd, write_update_note
        except Exception as e:  # noqa: BLE001
            _GUI.logger.error(f"加载更新写盘模块失败: {e}")
            _GUI.QMessageBox.warning(self, "更新准备失败",
                                "无法准备更新安装器，请稍后重试。")
            return False
        cmd_path = os.path.join(os.path.dirname(setup_path), "update.cmd")
        if not write_update_cmd(setup_path, exe_path, cmd_path,
                                start_cmd=start_cmd, install_dir=install_dir,
                                allow_silent_install=True):
            _GUI.QMessageBox.warning(self, "更新准备失败",
                                "无法生成 update.cmd（目录可能不可写），请稍后重试。")
            return False
        # 体检 🔴17：在**启动安装器之前**把「这次更新怎么回滚」写下来。
        # 安装器会先删程序目录，装失败时程序已经不在了，唯一还活着的就是这个说明。
        _note = write_update_note(os.path.dirname(setup_path), _GUI.APP_VERSION,
                                  str((manifest or {}).get("version") or ""),
                                  setup_path, install_dir)
        if _note:
            self._log(f"☁ 已写回滚说明：{_note}")
        self._pending_update_install = {"cmd_path": cmd_path}
        return True

    def _run_pending_update_install(self) -> None:
        """退出流程最后一刻才真正启动 update.cmd（由 closeEvent 收尾调用）。

        位置就是安全边界：早一步，用户还可能改主意（「稍后安装」、或在攒批/打印确认里
        选「不退出」），而安装器已经在等主进程退出；update.cmd 的等待循环有上限，
        到点会在程序仍在运行时静默安装，把正在跑的 exe / _internal 删掉。
        """
        spec = getattr(self, "_pending_update_install", None)
        self._pending_update_install = None
        if not spec:
            return
        cmd_path = str(spec.get("cmd_path") or "")
        try:
            from updater import _run_cmd_minimized
            if not _run_cmd_minimized(cmd_path):
                _GUI.logger.error(f"启动更新安装器失败：{cmd_path}")
        except Exception as e:  # noqa: BLE001
            _GUI.logger.error(f"启动更新安装器失败：{e}（可手动运行 {cmd_path} 完成安装）")

    def _open_github_release(self) -> None:
        """打开 GitHub Release 页（公开、免费、不限量的推荐下载渠道）。"""
        try:
            from updater import GITHUB_RELEASE_URL
        except Exception:
            GITHUB_RELEASE_URL = "https://github.com/huonanwholovecomputer/h_n-printer/releases/latest"
        self._log(f"☁ 已打开 GitHub Release 下载页：{GITHUB_RELEASE_URL}")
        _GUI.QDesktopServices.openUrl(QUrl(GITHUB_RELEASE_URL))

    def _on_show_download_code(self):
        """帮助 → 安装包下载码：只读取并展示当前内部下载码（不做创建/轮换）。

        创建、轮换、永不过期开关都在管理端（小程序「我」页 → COS 下载码；结算页 → 授权页）；
        本机只负责「把码抄到另一台机器上去更新」。取不到就照实说，不弹错误框 ——
        这条菜单项不该因为服务器没配 COS、或本机 token 没有 admin scope 而变红。
        """
        client = getattr(self, "_cloud_client", None)
        if client is None:
            _GUI.QMessageBox.information(self, "安装包下载码", "云端未连接，暂时取不到下载码。")
            return
        try:
            res = client.fetch_download_code() or {}
        except Exception as e:  # noqa: BLE001
            res = {"success": False, "message": str(e)}
        if not res.get("success"):
            _GUI.QMessageBox.information(
                self, "安装包下载码",
                "暂时取不到下载码：" + str(res.get("message") or "未知原因")
                + "\n\n（这一项只有超级管理员在管理端可见；"
                "普通用户请直接从 GitHub Release 下载安装包。）")
            return
        code = str(res.get("code") or "")
        mode = str(res.get("mode") or "")
        expires = str(res.get("expires_at") or "")
        if mode == "permanent":
            valid = "永不过期"
        elif expires:
            valid = "有效期至 " + expires
        else:
            valid = "定期更换"
        text = (f"当前安装包下载码：{code}\n{valid}\n\n"
                "更新时点「帮助 → 检查更新」，在「发现新版本」窗口左栏（本站加速通道）\n"
                "填这串码即可（不分大小写）；右栏是 GitHub 免费下载。\n"
                "公开用户请直接从 GitHub Release 下载安装包（免费、不限量）。")
        box = _GUI.QMessageBox(self)
        box.setIcon(_GUI.QMessageBox.Information)
        box.setWindowTitle("安装包下载码")
        box.setText(text)
        btn_copy = box.addButton("复制下载码", _GUI.QMessageBox.ActionRole)
        box.addButton("关闭", _GUI.QMessageBox.RejectRole)
        box.exec()
        if box.clickedButton() is btn_copy:
            _GUI.QApplication.clipboard().setText(code)
            self._log("☁ 安装包下载码已复制到剪贴板")

    def _prompt_update_channel(self, manifest: dict, needs_code=None, error: str = ""):
        """发现新版本 → 弹「左 COS / 右 GitHub」窗口，并按用户点的那一栏分派。

        这是**唯一**能让更新进入「下载 + 静默安装」的入口（_perform_update 的调用点只在这里）：
        用户点了左栏的「用下载码更新」或右栏的「打开 GitHub 下载页」才继续，
        「稍后」/Esc 一律什么都不做。

        `needs_code=None` 时按清单自己判断（没带 url = 必须凭码）；
        传 `error` 表示这是「上一次编码校验失败」的重开，把原因显示在左栏。
        """
        if needs_code is None:
            try:
                from updater import manifest_needs_code
                needs_code = manifest_needs_code(manifest)
            except Exception:
                needs_code = True
        dlg = _GUI.UpdateChannelDialog(
            self,
            version=str((manifest or {}).get("version") or ""),
            current_version=_GUI.APP_VERSION,
            notes=str((manifest or {}).get("notes") or "").strip(),
            needs_code=bool(needs_code),
            error=error)
        accepted = dlg.exec() == QDialog.Accepted
        choice, code = dlg.choice, dlg.code
        dlg.deleteLater()
        if not accepted or not choice:
            return
        # 「重新输入下载码」也要能不重新拉清单：版本信息已经验签过，存下来给重试路径用
        self._update_needs_code_manifest = manifest if needs_code else None
        if choice == _GUI.UpdateChannelDialog.GITHUB:
            self._open_github_release()
            return
        self._perform_update(manifest, code=code)


    # ──────── 外部打印监视（A 档最小版：只检测 + 记账，不阻断出纸）────────

    def _external_store(self) -> "print_watch.ExternalPrintStore":
        """账本单例（位置 = %APPDATA%\\HN打印工具\\external_prints.json，由 paths 同目录推导）。"""
        store = getattr(self, "_ext_store", None)
        if store is None:
            store = _GUI.print_watch.ExternalPrintStore()
            self._ext_store = store
        return store

    def _external_prices(self) -> tuple:
        """外部打印的计价单价 —— 一律取配置对象现值，绝不硬编码（改价金额要跟着变）。"""
        return float(self._config.simplex_price), float(self._config.duplex_price)

    def _ensure_external_bridge(self) -> "ExternalPrintBridge":
        bridge = getattr(self, "_ext_bridge", None)
        if bridge is None:
            bridge = _GUI.ExternalPrintBridge(self)
            bridge.detected.connect(self._on_external_print_detected)
            bridge.logged.connect(self._on_external_watch_log)
            self._ext_bridge = bridge
        return bridge

    def _start_external_watch(self, announce: bool = True) -> bool:
        """启动监视线程（菜单勾选与启动恢复共用）。返回是否真的起来了。

        监视线程只回调、不碰 Qt：回调是 bridge 的 Signal.emit，跨线程排队回主线程。
        排除自家作业有两层：
          ① HN| 前缀 —— GDI 路径在 StartDoc 前加的（HN|xxx.pdf），静态就够；
          ② recent_self_titles() —— SumatraPDF 兜底是它自己起 StartDoc、名字取自 PDF 文件名，
             只能靠"提交前临时登记 + TTL 20 分钟"排除。所以这里必须传**可调用对象**，
             构造时算一次快照会漏掉运行中才登记的作业名。
        """
        watcher = getattr(self, "_ext_watch", None)
        if watcher is not None and watcher.is_running():
            return True
        try:
            bridge = self._ensure_external_bridge()
            watcher = _GUI.print_watch.PrintJobWatcher(
                store=self._external_store(),
                on_external=bridge.detected.emit,
                on_log=bridge.logged.emit,
                self_titles=_GUI.print_watch.recent_self_titles,
            )
            started = watcher.start()
        except Exception as e:
            _GUI.logger.warning(f"外部打印监视启动异常: {e}")
            started = False
        if not started:
            if announce:
                self._log("⚠ 外部打印监视启动失败（winspool 订阅不可用，或本机没有打印队列）")
            return False
        self._ext_watch = watcher
        return True

    def _stop_external_watch(self) -> None:
        watcher = getattr(self, "_ext_watch", None)
        self._ext_watch = None
        if watcher is None:
            return
        try:
            watcher.stop()
        except Exception as e:
            _GUI.logger.warning(f"外部打印监视停止异常: {e}")

    def _set_external_action_checked(self, checked: bool) -> None:
        action = getattr(self, "_ext_print_action", None)
        if action is None:
            return
        action.blockSignals(True)          # 回滚勾选时不许再触发一次 toggled
        action.setChecked(bool(checked))
        action.blockSignals(False)

    def _on_external_watch_toggled(self, checked: bool):
        """菜单勾选 = 开/关监视，状态写 external_watch_enabled（下次启动按它恢复）。"""
        want = bool(checked)
        if want:
            if not self._start_external_watch():
                self._set_external_action_checked(False)   # 起不来就不许显示"已开"
                self._config.external_watch_enabled = False
                self._save_config()
                return
        else:
            self._stop_external_watch()
        self._config.external_watch_enabled = want
        self._save_config()
        self._log("👀 外部打印监视已开启（绕过本工具直接打印的作业会被记账）" if want
                  else "👀 外部打印监视已关闭")

    def _restore_external_watch(self):
        """启动时按配置恢复（老配置没这个键 → 关）。订阅失败只记日志，不弹窗打扰开机。"""
        try:
            want = bool(getattr(self._config, "external_watch_enabled", False))
            self._set_external_action_checked(want)
            if want and not self._start_external_watch(announce=False):
                self._set_external_action_checked(False)
                self._log("⚠ 外部打印监视未能自动恢复（可在「文件」菜单里手动开启）")
        except Exception as e:
            self._log(f"⚠ 外部打印监视恢复失败：{e}")

    # ──────── 智能助手接口（DSH 控制口，见 agent_api.py / agent_ops.py）────────
    # 为什么放在主线程泵：配置、表格、打印 Worker 都不是线程安全的，HTTP 线程只排队，
    # 真正执行由 40ms 的 QTimer 在主线程做（`_pump_agent_api`）。关掉开关 = 停止监听。

    def _agent_api_state(self) -> dict:
        return _GUI.agent_api.read_state()

    def _start_agent_api(self, announce: bool = False) -> bool:
        """按开关启动控制接口。失败只记日志（绝不挡住程序启动）。"""
        if self._agent_api is not None and self._agent_api.running:
            return True
        if not _GUI.agent_api.is_enabled():
            return False
        try:
            self._agent_ops = _GUI.agent_ops.AgentOps(self, app_version=_GUI.APP_VERSION)
            preferred = int((self._agent_api_state().get("port") or 0)
                            or _GUI.agent_api.DEFAULT_PORT)
            server = _GUI.agent_api.AgentApiServer(self._agent_ops, port=preferred,
                                              app_version=_GUI.APP_VERSION)
            port = server.start()
        except Exception as e:
            _GUI.logger.warning(f"[agent-api] 启动失败: {e}")
            self._log(f"⚠ 智能助手接口未能启动：{e}")
            self._set_agent_action_checked(False)
            self._agent_api = None
            return False
        self._agent_api = server
        self._agent_api_timer.start()
        self._set_agent_action_checked(True)   # 真起来了就把菜单勾上（可能在启动后由代码拉起）
        self._refresh_agent_action_text()
        if announce:
            self._log(f"🤖 智能助手接口已启动：http://127.0.0.1:{port}"
                      f"（令牌在同一目录的 agent_api.json）")
        return True

    def _stop_agent_api(self) -> None:
        """停止控制接口（退出前一定要走这里：别指望进程退出时的隐式清理）。"""
        self._agent_api_timer.stop()
        server, self._agent_api = self._agent_api, None
        if server is not None:
            try:
                server.stop()
            except Exception as e:
                _GUI.logger.debug(f"[agent-api] 停止异常: {e}")
        self._refresh_agent_action_text()      # 勾选状态是用户意图，这里只刷新文案/提示

    def _pump_agent_api(self) -> None:
        """主线程泵：执行排队中的控制接口调用（一次最多 32 条，防长时间占住界面）。"""
        server = self._agent_api
        if server is None:
            return
        try:
            server.pump()
        except Exception as e:            # 泵本身出错也绝不能把 QTimer 打死
            _GUI.logger.exception(f"[agent-api] 泵异常: {e}")

    def _set_agent_action_checked(self, checked: bool) -> None:
        action = getattr(self, "_agent_api_action", None)
        if action is None:
            return
        action.blockSignals(True)
        action.setChecked(bool(checked))
        action.blockSignals(False)
        self._refresh_agent_action_text()

    def _refresh_agent_action_text(self) -> None:
        """菜单项文案/提示跟着实际状态走（端口在状态文件里，操作员点开就能核对）。"""
        action = getattr(self, "_agent_api_action", None)
        if action is None:
            return
        server = self._agent_api
        running = bool(server is not None and server.running)
        action.setText("🤖 智能助手接口" + (f"（运行中 · 端口 {server.port}）" if running else ""))
        action.setToolTip("允许本机的智能助手（DSH 私人打印助手）通过本机回环端口接管建单："
                          "新建标签页、加入文件、改份数/单双面/页码范围/附加服务、开始打印。\n"
                          "只监听 127.0.0.1，且调用方必须带上令牌"
                          f"（{_GUI.agent_api.STATE_FILENAME}）；关掉即时生效。")

    def _on_agent_api_toggled(self, checked: bool) -> None:
        try:
            _GUI.agent_api.set_enabled(bool(checked))
        except Exception as e:
            _GUI.logger.warning(f"[agent-api] 写入开关失败: {e}")
        if checked:
            if not self._start_agent_api(announce=True):
                self._set_agent_action_checked(False)
                self._log("⚠ 智能助手接口启动失败，已在本次运行内关闭")
                return
            self._log("🤖 已启用智能助手接口（本机回环，需令牌）")
        else:
            if self._agent_api is not None:
                self._log("🤖 已关闭智能助手接口")
            self._stop_agent_api()
        self._refresh_agent_action_text()

    def _on_external_watch_log(self, message: str):
        """监视线程的一行日志（Signal → 主线程）。"""
        self._log(message)

    def _on_external_print_detected(self, item):
        """检测到一条外部打印（Signal 已回主线程）：记日志 + 需要时弹非模态补录。"""
        try:
            pages = f"{item.pages} 页" if item.pages > 0 else "页数未确认"
            self._log(f"🧾 外部打印：{item.printer} / {item.document or '(无文档名)'} / {pages}"
                      f" / {_GUI.print_watch.duplex_label(item.duplex)}")
        except Exception:
            pass
        dialog = getattr(self, "_ext_dialog", None)
        if dialog is not None and dialog.isVisible():
            dialog.reload()
        # 页数与单双面都读到了 ⇒ print_watch 已直接记为「已确认」，账本里立即计钱，不弹框。
        # 只有缺页数或缺单双面（1020 这类主机型驱动的常态）才提示补录（2026-10-29 用户口径）。
        if not _GUI.print_watch.auto_confirmable(item):
            self._prompt_external_pages(item)

    def _prompt_external_pages(self, item):
        """页数/单双面不全 ⇒ 非模态提示补录。最多同时 3 个（多的关最旧的），绝不阻塞打印现场。"""
        prompts = getattr(self, "_ext_prompts", None)
        if prompts is None:
            prompts = []
            self._ext_prompts = prompts
        prompts[:] = [p for p in prompts if p.isVisible()]
        while len(prompts) >= 3:
            prompts.pop(0).close()
        simplex, duplex_price = self._external_prices()
        dlg = _GUI.ExternalPagesPromptDialog(item, self, simplex, duplex_price,
                                        on_submit=self._on_external_pages_submitted)
        prompts.append(dlg)
        dlg.show()

    def _on_external_pages_submitted(self, item, pages: int, duplex: str):
        """人工补录：页数（来源 → 人工）+ 单双面，落盘后账本按配置单价重算金额。"""
        try:
            if int(pages) > 0:
                item.pages = int(pages)
                item.pages_source = _GUI.print_watch.SOURCE_CONFIRMED
            if duplex in (_GUI.print_watch.DUPLEX_ON, _GUI.print_watch.DUPLEX_OFF):
                item.duplex = duplex
            self._external_store().update(item)
        except Exception as e:
            _GUI.logger.warning(f"外部打印补录失败: {e}")
            return
        dialog = getattr(self, "_ext_dialog", None)
        if dialog is not None and dialog.isVisible():
            dialog.reload()
        self._log(f"✅ 已补录外部打印：{item.document or '(无文档名)'} → "
                  f"{item.pages} 页 / {_GUI.print_watch.duplex_label(item.duplex)}")

    def _open_external_prints_dialog(self):
        """打开外部打印账本窗口（非模态，可一直开着看新检测到的作业）。"""
        try:
            dialog = getattr(self, "_ext_dialog", None)
            if dialog is None:
                simplex, duplex_price = self._external_prices()
                dialog = _GUI.ExternalPrintDialog(self._external_store(), simplex, duplex_price, self)
                self._ext_dialog = dialog
            dialog.set_prices(*self._external_prices())
            dialog.show()
            dialog.raise_()
            dialog.activateWindow()
        except Exception as e:
            self._log(f"⚠ 打开外部打印账本失败：{e}")


    # ---- 本设备所有者（2026-12：收支清算「授权」页绑定的成员姓名）----

    def _get_device_owner_name(self) -> str:
        """本设备所有者姓名：优先实时缓存（后端 printer_state 推送），回退本地配置缓存。
        未绑定/离线/本地模式返回空串（新建标签页时由 _update_owner_combo_items 兜底到第一个成员）。"""
        st = getattr(self, "_cloud_printer_state_cache", None) or {}
        name = (st.get("owner_name") or "").strip()
        if not name:
            client = getattr(self, "_cloud_client", None)
            if client is not None:
                name = ((getattr(client, "last_printer_state", None) or {}).get("owner_name") or "").strip()
        if not name:
            name = (getattr(self._config, "cloud_owner_name", "") or "").strip()
        return name

    def _make_new_tab(self) -> "TabSettings":
        """新建标签页的默认设置（2026-12）：
        · 订单归属者默认 = 本设备所有者（授权页绑定；未绑定时为空，由归属下拉兜底到第一个成员）；
        · 默认关闭「管理员自行打印」（is_admin_print=False）→ 新订单按顾客订单计费。"""
        tab = _GUI.TabSettings()
        tab.owner_name = self._get_device_owner_name()
        tab.is_admin_print = False
        return tab

    def _has_members(self) -> bool:
        """是否有可用成员（无成员时禁止创建订单）。"""
        return bool(self._member_names())

    def _show_no_member_hint(self):
        """无成员提示：引导到「文件 → 收支统计 → 设置」添加成员。"""
        from PySide6.QtWidgets import QMessageBox
        msg = QMessageBox(self)
        msg.setWindowTitle("暂无成员")
        msg.setIcon(QMessageBox.Information)
        msg.setText("当前没有可用成员，无法创建订单。\n\n请先在「文件 → 收支统计 → 设置」中添加一个成员。")
        go_btn = msg.addButton("去添加成员", QMessageBox.AcceptRole)
        msg.addButton("知道了", QMessageBox.RejectRole)
        msg.exec()
        if msg.clickedButton() is go_btn:
            self._on_open_finance("settings")

    def _on_owner_activated(self, index: int):
        """归属下拉项被用户点击（含再次点击当前项）：无成员时弹添加成员引导。"""
        if self._owner_combo and self._owner_combo.itemText(index) == "(无成员)":
            self._show_no_member_hint()

    def _update_owner_combo_items(self, tab=None):
        """按成员名单重建归属下拉，尽量保持当前选中。
        成员名单来源：云端模式 = 云端收支配置成员（_refresh_owner_names_from_cloud）；
        本地模式 = 本地 print_data.json 成员（_refresh_owner_names_from_local）。
        无成员时下拉仅显示「(无成员)」，且禁止创建订单（复制/开始打印会弹提示）。
        `tab`：要显示归属的标签页（默认当前标签页）—— 必须由调用方显式传入，
        否则「渲染哪个页」和「写回哪个页」会各说各话。"""
        if tab is None:
            tab = self._config.tabs.get(self._current_tab)
        names = self._member_names()
        tab_owner = (tab.owner_name if tab else "") or ""
        # v5.25：未绑定顾客订单的固定归属「普通用户」——即使不在成员名单也作为合法候选，
        # 保证标签页归属不被「落到第一个成员」的兜底覆盖
        candidates = list(names)
        if tab_owner == _GUI.FALLBACK_OWNER_NAME and _GUI.FALLBACK_OWNER_NAME not in candidates:
            candidates.append(_GUI.FALLBACK_OWNER_NAME)
        # v5.26：云端订单标签页的归属来自下单方（绑定成员/普通用户）→ 即使暂不在成员名单
        # （名单尚未同步）也保留，不被「落到第一个成员」覆盖
        # v5.27（2026-11-18）：冻结页同理 —— 归属是已出单的历史事实，成员被删/改名后
        # 只能原样展示，不能被兜底改写成第一个成员。
        locked = bool(tab) and (self._is_cloud_order_tab(tab) or getattr(tab, "frozen", False))
        if locked:
            # 冻结页 / 云端订单页：只展示本页归属，**不做任何兜底替换**。
            # 归属是已经上报、已经出账的事实 —— 哪怕它不在成员名单里（成员被删/改名）、
            # 是空白、或还是旧版占位名，也照原样显示；拿第一个成员冒充本页归属，
            # 就是 2026-11-18 现场「0055/0056/0057 全显示成云端单的成员C」那一幕。
            act_owner = tab_owner
            combo_items = list(candidates)
            if not act_owner:
                # 共享下拉只读：空白必须作为一个候选项存在，否则 setCurrentText("") 无效，
                # 下拉会继续显示上一页（往往正是刚进来的云端订单页）的归属。
                combo_items = [""] + combo_items
            elif act_owner not in combo_items:
                combo_items = [act_owner] + combo_items
        elif candidates:
            # 可编辑页：归属为空/占位名/已不在候选 → 自动落到第一个真实成员（写回标签页，保证建单归属非空）
            if (not tab_owner) or tab_owner in _GUI.PLACEHOLDER_OWNER_NAMES or tab_owner not in candidates:
                act_owner = candidates[0]
            else:
                act_owner = tab_owner
            combo_items = candidates
        else:
            act_owner = "(无成员)"
            combo_items = ["(无成员)"]
        if [self._owner_combo.itemText(i) for i in range(self._owner_combo.count())] != combo_items:
            self._owner_combo.blockSignals(True)
            self._owner_combo.clear()
            self._owner_combo.addItems(combo_items)
            self._owner_combo.blockSignals(False)
        if self._owner_combo.currentText() != act_owner:
            self._owner_combo.blockSignals(True)
            self._owner_combo.setCurrentText(act_owner)
            self._owner_combo.blockSignals(False)
        # 写回标签页归属（真实成员；无成员时置空）
        # 只写「当前且可编辑」的标签页：冻结页/云端订单页的归属是已经上报、已经出账的事实，
        # 成员名单一变（含云端名单瞬时为空/顺序变化）就把它改写成第一个成员，
        # 会让结算归属和云端订单归属一起串页。这类页只展示、不回写。
        if tab and self._is_tab_editable(tab) and tab is self._config.tabs.get(self._current_tab):
            new_owner = act_owner if act_owner != "(无成员)" else ""
            if tab.owner_name != new_owner:
                tab.owner_name = new_owner
                self._save_config()
        # 无成员时「管理员自行打印」无意义，禁用
        if hasattr(self, '_admin_print_check') and self._admin_print_check:
            self._admin_print_check.setEnabled(bool(names))

    def _refresh_owner_names_from_cloud(self):
        """归属下拉弹出时同步成员名单（统一入口）：
        云端已连接 → 后台拉云端成员；否则（本地模式/云端未连）→ 后台读本地 print_data.json 成员。
        完成后经 _ownerComboRefreshed 信号回主线程刷新下拉，避免阻塞 UI。"""
        # 防抖：上下两次请求至少间隔 2s，避免下拉反复 Show 触发并发叠加
        now = time.monotonic()
        if now - self._owner_refresh_last_ts < 2.0:
            return
        self._owner_refresh_last_ts = now
        threading.Thread(
            target=self._owner_refresh_net_thread,
            daemon=True,
            name="owner-name-sync",
        ).start()

    def showEvent(self, event):
        """窗口真正显示后，再按实测高度校正一次输入框高度（幂等、开销只有 4 次 setFixedHeight）。

        空启动路径（构造 → 直接收进托盘）从来没 show 过，那时只量得到 sizeHint；
        真显示之后在这里补一次，保证「静默启动 → 托盘恢复」与「直接启动」长得一样。
        首次显示时把键盘焦点落到打印列表（_table），避免默认落在顶栏打印机下拉框导致按空格误弹列表。
        """
        super().showEvent(event)
        try:
            _GUI.QTimer.singleShot(0, self._normalize_input_heights)
        except Exception:
            pass
        if not getattr(self, "_initial_focus_applied", False):
            self._initial_focus_applied = True
            try:
                tbl = getattr(self, "_table", None)
                if tbl is not None:
                    tbl.setFocus(Qt.OtherFocusReason)
                    _GUI.QTimer.singleShot(0, lambda: tbl.setFocus(Qt.OtherFocusReason))
            except Exception:
                pass

    def changeEvent(self, event):
        """窗口激活（用户从收支统计页切回）→ 重新同步成员名单。
        保证归属下拉严格跟随收支统计的成员管理：删掉成员后切回 GUI 即刷新为「(无成员)」。
        仅触发后台刷新（有防抖），不阻塞 UI。"""
        if event.type() == QEvent.WindowActivate:
            try:
                self._refresh_owner_names_from_cloud()
            except Exception:
                pass
            # 常驻提示窗（翻纸窗 / 攒批列表）已脱离主窗口，系统不再把它们压在 owner 之上
            # （见 _make_resident_tool_window）：主界面一出来就把它们抬回来。
            self._raise_resident_windows()
        super().changeEvent(event)

    def _owner_refresh_net_thread(self):
        """后台线程：拉取成员名单（云端或本地）+ 合并 + 写盘 + 回主线程刷新下拉。"""
        try:
            cloud_ok = bool(
                self._cloud_client and self._cloud_client.is_connected()
                and self._cloud_client.api_url and self._cloud_client.auth_token
            )
            if cloud_ok:
                self._refresh_owner_names_from_cloud_net()
            else:
                self._refresh_owner_names_from_local()
        except Exception as e:
            _GUI.logger.debug(f"同步成员名单失败: {e}")
        finally:
            # 无论是否变化都刷新下拉（保持顺序/一致性）——必须回主线程
            self._ownerComboRefreshed.emit()

    def _refresh_owner_names_from_local(self):
        """本地模式：从本地 print_data.json 读成员名单，严格采用（清洗占位名）。
        收支统计成员管理是唯一权威来源：成员被删除后，归属下拉立即不再显示该名字
        （不保留"标签页仍引用的旧名字"，标签页归属会在 _update_owner_combo_items 中被重置）。
        例外：**云端才是成员权威时**（已配云端 api_url + token），本地这份文件里的
        `members` 通常本来就是空的（成员管理搬到了云端收支清算），读不到成员不等于
        "成员被删光" —— 照抄空名单会把归属下拉、以及可编辑标签页的归属一起清空，
        云端重连后再兜底成第一个成员（2026-11-18 现场：断线窗口里归属被成批改写）。
        这种情况保留原名单，等云端刷新覆盖。
        无 UI 操作，可在后台线程执行；UI 刷新由调用方经 _ownerComboRefreshed 信号。"""
        try:
            data = _GUI.load_local_data_file()
            names = []
            if data:
                for m in (data.get("config") or {}).get("members") or []:
                    n = str(m.get("name", "")).strip() if isinstance(m, dict) else ""
                    if n and n not in names and n not in _GUI.PLACEHOLDER_OWNER_NAMES:
                        names.append(n)
            base = list(self._config.admin_names or [])
            merged = list(names)   # 严格 = 收支统计成员名单（不并入任何其他来源的名字）
            if not merged and base and self._cloud_is_member_authority():
                _GUI.logger.debug("本地成员名单为空但云端才是权威来源 → 保留现有成员名单，等云端覆盖")
                return
            if merged != base:
                self._config.admin_names = merged
                self._save_config(sync_ui=False)   # 后台线程（owner-name-sync）→ 不读 UI 控件
        except Exception as e:
            _GUI.logger.debug(f"同步本地成员名单失败: {e}")

    def _cloud_is_member_authority(self) -> bool:
        """成员名单的权威来源是不是云端：已配云端地址 + 设备 token。
        （纯本地部署返回 False，此时 print_data.json 就是权威，空名单 = 真的没有成员。）"""
        client = getattr(self, "_cloud_client", None)
        if client is None:
            return False
        return bool(getattr(client, "api_url", "") and getattr(client, "auth_token", ""))

    def _refresh_owner_names_from_cloud_net(self):
        """云端成员名单拉取 + 写盘（无 UI 操作，可在后台线程执行）。
        收支统计成员管理是唯一权威来源，归属下拉严格按云端成员名单渲染：
        · 云端尚未保存收支配置（CEO 首次部署，data 为 null）→ 回退本地成员名单；
        · 云端配置已存在 → 严格采用云端成员（云端为空 = 无成员，本地/标签页旧名字不保留）。"""
        if not self._cloud_client or not self._cloud_client.is_connected():
            return
        if not self._cloud_client.api_url or not self._cloud_client.auth_token:
            return
        try:
            resp = _GUI.http_requests.get(
                f"{self._cloud_client.api_url}/api/finance/config",
                headers=_GUI.auth_headers(self._cloud_client.auth_token),
                timeout=4,
            )
            if not resp.ok:
                return
            data = resp.json()
            if not data.get("success"):
                return
            raw = data.get("data")
            if raw is None:
                # 云端尚未保存收支配置（CEO 首次部署、收支数据未迁移）→ 回退本地成员名单
                self._refresh_owner_names_from_local()
                return
            if isinstance(raw, dict):
                cfg = raw.get("config") or {}
            else:
                cfg = {}
            members = cfg.get("members") or []
            names = []
            for m in members:
                n = str(m.get("name", "")).strip() if isinstance(m, dict) else ""
                if n and n not in names and n not in _GUI.PLACEHOLDER_OWNER_NAMES:
                    names.append(n)
            base = list(self._config.admin_names or [])
            merged = list(names)   # 严格 = 云端收支配置成员（云端为空 → 空名单，即「(无成员)」）
            if merged != base:
                self._config.admin_names = merged
                self._save_config(sync_ui=False)   # 后台线程（owner-name-sync）→ 不读 UI 控件
        except Exception as e:
            _GUI.logger.debug(f"同步云端成员名单失败: {e}")

    def _on_owner_changed(self, text: str):
        """归属成员变更 → 写入当前标签页（下拉只允许选择，选择即保存）。
        「(无成员)」仅展示，不写入标签页（写空归属）；点击引导见 _on_owner_activated。"""
        if not self._is_tab_editable():
            return
        if text == "(无成员)":
            return
        tab = self._config.tabs.get(self._current_tab)
        if tab:
            tab.owner_name = (text or "").strip()
        self._save_config()
