# -*- coding: utf-8 -*-
"""纯 UI 辅助函数：滚轮拦截 / 截断文件名 / 平滑滚动 / 窗口贴屏 / client_id / 对话框 body 接管等。

2026-12-22 单文件巨石拆分：自 gui.py 纯搬运。对外类名 / 行为不变。
依赖解析：gui.py 自定义的模块级名字 / 本地模块导入 / 测试会 monkeypatch 的名字通过 ``_GUI.<name>``
在调用时动态读取，保证测试 monkeypatch 与运行时重赋值语义等价；标准库与 PySide6 常规控件按需直接 import。
"""
from __future__ import annotations

import os
from datetime import datetime
from PySide6.QtCore import Qt, QObject, QEvent, QPropertyAnimation, QEasingCurve
from PySide6.QtWidgets import QWidget, QVBoxLayout, QLayout, QComboBox, QAbstractSpinBox, QPushButton, QDialog, QAbstractScrollArea, QAbstractItemView

import uuid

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

def _disable_combo_wheel(combo: QComboBox) -> None:
    """禁止 QComboBox 响应鼠标滚轮事件，改为转发给父 QScrollArea 实现滚动。"""
    combo.installEventFilter(_GUI._WheelToScrollAreaFilter(combo))


def _disable_spin_wheel(spin: QAbstractSpinBox) -> None:
    """禁止数字输入框响应鼠标滚轮（与 _disable_combo_wheel 同一套转发行为）。

    同时过滤 spin 本体与其内部 lineEdit，确保无论焦点是否在输入光标上，
    滚轮都只滚动父级 QScrollArea、绝不修改数值。
    """
    if getattr(spin, "_hn_spin_wheel_disabled", False):
        return
    try:
        from ui.widgets.common_widgets import _WheelToScrollAreaFilter as _FilterCls
    except Exception:
        _FilterCls = _GUI._WheelToScrollAreaFilter
    flt = _FilterCls(spin)
    spin.installEventFilter(flt)
    le = spin.lineEdit() if hasattr(spin, "lineEdit") else None
    if le is not None:
        le.installEventFilter(flt)
    spin._hn_spin_wheel_disabled = True


def _hide_spin_buttons(spin: QAbstractSpinBox) -> None:
    """把数字框变成纯输入框：不画上下箭头（按钮压成 0 宽，**不是** NoButtons）。

    验收：other/tests/verify_options_menu.py 会检查编辑区宽度 —— 用了 NoButtons 就是 1px。
    """
    spin.setButtonSymbols(QAbstractSpinBox.UpDownArrows)
    spin.setStyleSheet(_GUI._NO_BUTTONS_QSS)


def _soft_wrap_text(text: str) -> str:
    """在长 token（路径/文件名）中插入零宽空格(U+200B)，让 QLabel wordWrap 可换行。
    路径与云端临时文件名常为无空格长串，wordWrap 默认断不开会撑宽整个布局。"""
    if not text:
        return text
    for sep in ("\\", "/", "_", "-"):
        text = text.replace(sep, sep + "​")
    return text


def _now_stamp() -> str:
    """订单时间字段的统一时间戳（本地时区 "%Y-%m-%d %H:%M:%S"）。

    单独抽一处的理由：创建/发起时间都要能被 tests 用同一格式断言，散落各处
    `datetime.now().strftime(...)` 迟早有一处格式不同（少一位/带 T），对账就出错。
    """
    return datetime.now().strftime("%Y-%m-%d %H:%M:%S")


def _format_engine_label(ext: str) -> str:
    """返回某文件格式实际使用的 PDF 转换引擎名（参数面板灰色显示用）。"""
    if ext in (".doc", ".docx", ".rtf"):
        return "Word"
    if ext == ".wps":
        return "WPS"
    if ext == ".et":
        return "WPS 表格"
    if ext == ".md":
        return "markdown 库"
    if ext in (".txt", ".csv"):
        return "reportlab"
    if ext in (".jpg", ".jpeg", ".png", ".bmp", ".gif", ".webp", ".tiff", ".tif"):
        return "图片渲染"
    if ext in (".xls", ".xlsx"):
        # 2026-11-02：表格走 Excel/WPS 自己的排版（ExportAsFixedFormat），
        # 与用户在 Excel 里「打印」出来的结果一致；LibreOffice 只在两者都没装时兜底。
        return "Excel"
    if ext in (".ppt", ".pptx"):
        # 2026-12：演示文稿走 PowerPoint / WPS 演示原生导出（见 ppt_printer.py），
        # LibreOffice 只在两者都没装时兜底。
        return "PowerPoint"
    if ext == ".dps":
        return "WPS 演示"
    if ext == ".pdf":
        return "直接打印"
    return "—"


def _format_cn_duration(seconds: float) -> str:
    """把秒数写成口语时长：「1分3秒」/「2分」/「1小时5分」。

    与 `printer_config.format_duration`（mm:ss 计时器口径）分开：那个是给翻纸窗正计时用的
    机器读数，这里是底部「耗纸 / 预估打印时间」给人做预算的写法 —— 2026-11-28 用户现场
    指定的格式就是「1分3秒」。0 秒写「0秒」（没有文件时整块隐藏，正常看不到它）。
    """
    try:
        sec = int(round(float(seconds or 0)))
    except (TypeError, ValueError):
        sec = 0
    sec = max(0, sec)
    hh, rem = divmod(sec, 3600)
    mm, ss = divmod(rem, 60)
    # 整点/整分不写零分量（3600 秒 ⇒「1小时」，不是「1小时0分0秒」）
    parts = []
    if hh:
        parts.append(f"{hh}小时")
    if mm:
        parts.append(f"{mm}分")
    if ss:
        parts.append(f"{ss}秒")
    return "".join(parts) if parts else "0秒"


def _truncate_filename(filename: str, max_width: int = 52) -> str:
    """截断文件名到指定显示宽度（中文=1.5，ASCII=1）。

    格式: base.ext，超出部分用...替代。
    例: "PixPin_2026-06-30_20-24-28.jpg" → "PixPin_2026-06-30....jpg"
    """
    def _display_width(s: str) -> float:
        w = 0.0
        for ch in s:
            if ord(ch) > 0x2000:
                w += 1.5
            else:
                w += 1.0
        return w

    base, ext = os.path.splitext(filename)
    suffix = ext  # 含点，如 ".pdf"
    suffix_w = _display_width(suffix)

    full_w = _display_width(base) + suffix_w
    if full_w <= max_width:
        return f"{base}{suffix}"

    # 需要截断：预留 "..." (3) 和 suffix 的空间
    available = max_width - 3 - suffix_w
    if available <= 0:
        return f"...{suffix}"

    # 逐字符截断 base
    truncated = ""
    w = 0.0
    for ch in base:
        cw = 1.5 if ord(ch) > 0x2000 else 1.0
        if w + cw > available:
            break
        truncated += ch
        w += cw

    return f"{truncated}...{suffix}"


def _get_persistent_client_id() -> str:
    """生成持久化客户端 ID：优先用户级目录（%APPDATA%\\HN打印工具），
    升级/覆盖安装应用目录时不丢失 .client_id，避免同一台机器每次升级生成新 ID
    （否则收支清算「授权」页会堆积同机旧设备，如 DESKTOP-xxx-aaaa 与 DESKTOP-xxx-bbbb 并存）。
    兼容旧版：应用目录已存在的 .client_id 优先复用并迁移到用户级目录（升级后 ID 保持不变）。

    同机多实例共用 hostname 会导致云端 client_id 冲突（任务可能被错误派发/回滚），
    因此追加一个随机后缀并持久化，重启后保持不变。
    """
    import socket as _socket
    import uuid
    hostname = _socket.gethostname()
    app_dir = os.path.dirname(os.path.abspath(__file__))
    user_dir = os.path.join(os.environ.get("APPDATA", ""), "HN打印工具") if os.environ.get("APPDATA") else ""
    user_file = os.path.join(user_dir, ".client_id") if user_dir else ""
    app_file = os.path.join(app_dir, ".client_id")
    suffix = ""
    # 读取：用户级优先，其次旧版应用目录（读到即迁移）
    for candidate in (user_file, app_file):
        if not candidate:
            continue
        try:
            if os.path.isfile(candidate):
                with open(candidate, "r", encoding="utf-8") as f:
                    s = f.read().strip()
                if s:
                    suffix = s
                    break
        except OSError:
            continue
    if not suffix:
        suffix = uuid.uuid4().hex[:10]
    # 写入：用户级优先（升级不丢）；失败退回应用目录
    written = False
    if user_dir:
        try:
            os.makedirs(user_dir, exist_ok=True)
            with open(user_file, "w", encoding="utf-8") as f:
                f.write(suffix)
            written = True
        except OSError:
            pass
    if not written:
        try:
            with open(app_file, "w", encoding="utf-8") as f:
                f.write(suffix)
        except OSError:
            pass
    return f"{hostname}-{suffix}" if suffix else hostname


def _enable_smooth_scroll(view: QAbstractScrollArea) -> None:
    """为可滚动区域启用平滑滚动：拦截滚轮事件并用动画过渡。

    支持连续滚轮目标累加（快速滚轮不掉速）、高分辨率触控板小增量，
    以及 QTableWidget / QListWidget / QTreeWidget 的逐像素平滑滚动。
    """
    if view is None or getattr(view, "_hn_smooth_scroll_installed", False):
        return
    if isinstance(view, QAbstractItemView):
        try:
            view.setVerticalScrollMode(QAbstractItemView.ScrollPerPixel)
        except Exception:
            pass

    class _SmoothFilter(QObject):
        def __init__(self, area):
            super().__init__(area)
            self._area = area
            self._anim: QPropertyAnimation | None = None
            self._target: int | None = None

        def eventFilter(self, obj, event):
            if event.type() == QEvent.Wheel:
                vbar = self._area.verticalScrollBar()
                if vbar is None or vbar.maximum() <= vbar.minimum():
                    return False
                delta = event.angleDelta().y()
                if delta == 0:
                    return False

                # 每次标准滚轮格（120）滚动 3 倍单步步长；支持触控板小增量与连续滚轮累加
                step = max(12, vbar.singleStep() or 15)
                current = vbar.value()
                running = bool(self._anim and self._anim.state() == QPropertyAnimation.Running)
                base = self._target if (running and self._target is not None) else current
                move = int(round((delta / 120.0) * step * 3))
                if move == 0:
                    move = 1 if delta > 0 else -1
                target = max(vbar.minimum(), min(vbar.maximum(), base - move))
                if target == current and not running:
                    return True
                self._target = target

                if running and self._anim is not None:
                    self._anim.stop()

                self._anim = QPropertyAnimation(vbar, b"value", self)
                self._anim.setDuration(180)
                self._anim.setStartValue(current)
                self._anim.setEndValue(target)
                self._anim.setEasingCurve(QEasingCurve.OutCubic)
                self._anim.start()
                return True  # 已处理，阻止默认滚动
            return super().eventFilter(obj, event)

    view.viewport().installEventFilter(_SmoothFilter(view))
    view._hn_smooth_scroll_installed = True


def _fit_message_box_buttons(box: _GUI.QMessageBox | None) -> None:
    """把 QMessageBox 的自定义按钮按**文字实际宽度**撑开（2026-10-23 用户截图反馈）。

    现象：「关闭攒批列表」那个三选框底部按钮只剩中间几个字（"留（纸叠与订单都留着）"、
    "弃整叠（1 单全部按失败收尾）"），首尾被裁掉 → 最容易选错的三个选项恰好读不全。

    成因：Qt 的 QMessageBox 把整行按钮压进对话框宽度里，**不换行、也不为按钮撑宽对话框**
    ——文字比可用宽度长时按比例把每个按钮压窄（实测 sizeHint 190px 的文字被压成 114px，
    而 minimumSizeHint 仍是 190px，即布局被 forced）。所以这里显式把每个按钮的最小宽度
    设成它自己的 sizeHint ⇒ 对话框随按钮一起变宽（实测 400 → 589px）。

    只对**手写文字**的按钮有意义（标准 Yes/No 很短，设了也不会变宽）；调用点在
    `box.exec()` 之前（`addButton` 之后）。
    """
    if box is None:
        return
    try:
        for b in box.buttons():
            need = int(b.sizeHint().width())
            if need > int(b.minimumWidth()):
                b.setMinimumWidth(need)
    except Exception as e:      # 纯版式辅助：失败也不能影响对话框照常弹出
        _GUI.logger.debug(f"调整对话框按钮宽度失败（忽略）: {e}")


def _make_resident_tool_window(dlg: "QDialog") -> None:
    """把常驻提示窗从「主窗口的被拥有子窗口」改成独立顶层窗（2026-11-17 用户要求）。

    现场问题：翻纸窗、攒批列表原来是 QDialog(parent=MainWindow)。Windows 的 owner 规则是
    「激活被拥有的窗口 → 系统连带激活并抬升它的 owner」，于是操作员只是想点一下翻纸窗看一眼，
    藏在后面的主界面就被一起顶到最前（干活时被反复打断）。Qt 里这条关系只由 parent 决定，
    所以必须在构造时就把 parent 传 None —— setParent(None) 会销毁并重建原生句柄，
    窗口位置、置顶标志、已设的样式全丢。

    Qt.Tool：不进任务栏、不进 Alt+Tab。用户要的是「两个窗别绑在一起」，不是「主界面旁边多出
    两个任务栏按钮」。主题是 QApplication 级 QSS（theme_manager._apply），图标同理，
    去掉 parent 都不受影响。

    ⚠ 代价与配套：① 系统不再负责「子窗永远压在 owner 之上」，改为主窗口激活时 raise 一下
    （MainWindow._raise_resident_windows）；② 系统不再随 owner 隐藏/销毁它们，退出前要显式
    收掉（MainWindow._close_resident_windows，否则会留下孤岛窗口、没有托盘时事件循环不退出）。
    """
    dlg.setWindowFlag(Qt.Tool, True)


def _fit_resident_window_on_screen(dlg: "QDialog", margin: int = 8) -> bool:
    """把「够不着」的常驻窗拉回屏幕可用区域；够得着就一个像素都不挪。

    2026-11-24 现场（用户报「攒批窗口怎么没有边框了，我无法移动它」）：攒批列表被摆到
    y=-31，30px 标题栏整条落在屏幕上方，屏幕上只剩客户区从 y=0 开始显示 —— 看起来就像
    无边框窗口，而原生窗口**只有标题栏能拖**，于是操作员彻底动不了它。根因在
    MainWindow._place_resident_window：按主窗口中心摆位时没夹屏幕，主窗口靠上（或比屏幕
    还高）时算出来的 y 是负数。

    判据只认「标题栏够不着」：标题栏整条在屏幕上/下边缘之外，或整窗与屏幕没有横向交集。
    够得着就一律不动 —— 操作员故意把窗口停在屏幕边缘是常态，别每次弹窗都给人拽回来。
    """
    try:
        # 已最大化/全屏的窗口 frameGeometry 会越出可用区（标题栏顶到 -7 之类），若继续
        # move() 会把 Qt 窗口状态打回普通并破坏最大化 —— 必须直接放行，不动几何。
        if dlg.isMaximized() or dlg.isFullScreen():
            return False
        fg = dlg.frameGeometry()
        if fg.width() <= 0 or fg.height() <= 0:      # 还没显示过，没有真实几何
            return False
        scr = _GUI.QApplication.screenAt(fg.center()) or _GUI.QApplication.primaryScreen()
        if scr is None:
            return False
        avail = scr.availableGeometry()
        caption_ok = avail.top() <= fg.top() <= avail.bottom() - 24
        overlap_x = fg.right() >= avail.left() + 24 and fg.left() <= avail.right() - 24
        if caption_ok and overlap_x:
            return False
        x = min(max(fg.left(), avail.left() + margin),
                max(avail.left() + margin, avail.right() - margin - fg.width() + 1))
        y = min(max(fg.top(), avail.top() + margin),
                max(avail.top() + margin, avail.bottom() - margin - fg.height() + 1))
        dlg.move(int(x), int(y))
        _GUI.logger.info(f"常驻窗越出屏幕可用区，已拉回：{dlg.windowTitle() or type(dlg).__name__} "
                    f"({fg.left()},{fg.top()}) → ({int(x)},{int(y)})")
        return True
    except Exception as e:
        _GUI.logger.debug(f"常驻窗拉回屏幕失败（忽略）: {e}")
        return False


def _fmt_page_seq(seq) -> str:
    """页序 → 人话：「1 3 5」/「2 4 [空]」。

    空白占位页**固定写 `[空]`**（2026-10-20 用户要求）：它对应程序真的会走的一张空白纸
    （手动双面里每张纸两趟各占一个槽位），既不跳过、也不省纸，写清楚才好数纸。
    """
    try:
        items = list(seq or [])
    except TypeError:
        return "—"
    if not items:
        return "—"
    return " ".join("[空]" if p is None else str(p) for p in items)


def _file_pass_text(pages, duplex: bool = True, first: str = "odd") -> tuple[str, str]:
    """一个文件计划的两趟页号文本 → (第 1 趟, 第 2 趟)。

    页序**只走 manual_duplex**（唯一真相）：这里不自己配对，否则攒批列表显示的页号会和
    真正打印的页号各说一套 —— 那比不显示更糟（现场会照清单去数纸）。
    """
    try:
        pages = [int(p) for p in (pages or [])]
    except (TypeError, ValueError):
        pages = []
    if not pages:
        return "—", "—"
    try:
        plan = _GUI.manual_duplex.plan_passes(
            [_GUI.manual_duplex.FilePlan("", pages, bool(duplex))],
            copies=1, first=(first or _GUI.manual_duplex.FIRST_ODD))
        return _GUI._fmt_page_seq(plan.pass_pages(1)), _GUI._fmt_page_seq(plan.pass_pages(2))
    except Exception as e:
        _GUI.logger.debug(f"攒批列表：页序计算失败（{pages!r}）: {type(e).__name__}: {e}")
        return "—", "—"


def _combo(labels) -> "QComboBox":
    """按文案列表建下拉。

    注意：`QComboBox(list)` **不是**合法构造签名（PySide6 直接 TypeError），
    必须先建空控件再 addItems —— 收口成一个函数，免得再踩。
    """
    box = QComboBox()
    box.addItems([str(x) for x in labels])
    return box


def _index_of(values, value, default: int = 0) -> int:
    """枚举值 → 下拉索引（配置被手改/枚举改过也不越界）。"""
    try:
        return list(values).index(value)
    except (TypeError, ValueError):
        return default


def _adopt_dialog_body(dlg: QDialog) -> QWidget:
    """把设置对话框的 layout 内容搬进一个普通 QWidget，并丢掉底部的 保存/取消/关闭。

    QDialog 不能直接当页面用：`setWindowFlags(Qt.Widget)` 塞进 QStackedWidget 确实能显示，
    但 QDialog 的 Esc/Enter 语义还在 —— Enter 会点那个已经藏起来的默认按钮、Esc 会
    reject()，而 QDialog.done() 会把这一页 hide 掉（页面「消失」，操作员以为程序坏了）。
    搬控件则是干净的：页面是普通 QWidget，键盘事件不会再落到 QDialog 那套语义上。

    被搬空的 dlg 仍由页面持引用：`values()` / `_on_reset()` 读的是 dlg 自己的控件属性，
    与 parent 无关，所以设置窗口可以直接调它们。
    """
    # 要丢的按钮：保存/取消/关闭（含各页自己的「恢复默认」，它由窗口底部统一提供），
    # 其余按钮（例如「▶ 打印测速」）必须留着 —— 它们是有副作用的动作，不是保存。
    doomed: list = []
    seen: set = set()
    for attr in ("_btn_save", "_btn_cancel", "_btn_reset"):
        btn = getattr(dlg, attr, None)
        # `_btn_reset` 在不同对话框里语义不同：设置页自己的「恢复默认」按钮由设置窗底栏
        # 统一提供，要丢弃；但打印速度窗的「恢复自动学习」是页面内专属动作（只清手动 A/B），
        # 不是底栏的「恢复本页默认」，必须保留。
        if (attr == "_btn_reset" and isinstance(btn, QPushButton)
                and btn.text().strip() not in ("恢复默认", "恢复本页默认")):
            continue
        if isinstance(btn, QPushButton) and id(btn) not in seen:
            seen.add(id(btn))
            doomed.append(btn)
    for btn in dlg.findChildren(QPushButton):
        if btn.text().strip() in _GUI._SETTINGS_DEAD_BUTTONS and id(btn) not in seen:
            seen.add(id(btn))
            doomed.append(btn)

    # 先去引用，再搬控件：被 removeWidget 摘掉的按钮不会跟着 layout 一起搬走
    layouts = [dlg.layout()] + [lay for lay in dlg.findChildren(QLayout) if lay is not None]
    for btn in doomed:
        for lay in layouts:
            if lay is not None and lay.indexOf(btn) >= 0:
                lay.removeWidget(btn)
                break
        btn.setParent(None)
        btn.deleteLater()

    src = dlg.layout()
    page = QWidget()
    page.setObjectName("settingsForm")
    dst = QVBoxLayout(page)
    margin = src.contentsMargins()
    dst.setContentsMargins(margin.left(), margin.top(), margin.right(), margin.bottom())
    dst.setSpacing(src.spacing())
    while src.count():
        item = src.takeAt(0)
        widget = item.widget()
        child = item.layout()
        spacer = item.spacerItem()
        if widget is not None:
            widget.setParent(page)
            dst.addWidget(widget)
        elif child is not None:
            dst.addLayout(child)      # QLayout 允许被重新 parent
        elif spacer is not None:
            continue                  # 空白弹簧交给页面末尾的统一拉伸
    dst.addStretch(1)                 # 余量留在底部，别把控件拉开成一片空白
    return page


_EXPORT_NAMES = (
    "_adopt_dialog_body",
    "_combo",
    "_disable_combo_wheel",
    "_disable_spin_wheel",
    "_enable_smooth_scroll",
    "_file_pass_text",
    "_fit_message_box_buttons",
    "_fit_resident_window_on_screen",
    "_fmt_page_seq",
    "_format_cn_duration",
    "_format_engine_label",
    "_get_persistent_client_id",
    "_hide_spin_buttons",
    "_index_of",
    "_make_resident_tool_window",
    "_now_stamp",
    "_soft_wrap_text",
    "_truncate_filename",
)
