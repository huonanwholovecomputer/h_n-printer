# -*- coding: utf-8 -*-
"""通用控件：滚轮转发过滤器 / 时间变体标签 / 计数控件 / 范围列表控件。

2026-12-22 单文件巨石拆分：自 gui.py 纯搬运。对外类名 / 行为不变。
依赖解析：gui.py 自定义的模块级名字 / 本地模块导入 / 测试会 monkeypatch 的名字通过 ``_GUI.<name>``
在调用时动态读取，保证测试 monkeypatch 与运行时重赋值语义等价；标准库与 PySide6 常规控件按需直接 import。
"""
from __future__ import annotations

from PySide6.QtCore import Signal, Qt, QObject, QEvent, QSize
from PySide6.QtWidgets import QApplication, QWidget, QVBoxLayout, QHBoxLayout, QLabel, QLineEdit, QSizePolicy, QPushButton, QScrollArea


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

class _WheelToScrollAreaFilter(QObject):
    """把控件上的滚轮事件转发给最近的 QScrollArea（找不到就吞掉）。

    QComboBox / QAbstractSpinBox 默认会吃掉滚轮：在可滚动的参数面板里，滚轮压在下拉框或
    数字框上就变成「改值」（换档位、页边距 ±0.1），面板反而不滚 —— 等于「一滚就改参数」。
    两种控件共用这一个过滤器（父对象挂到被过滤的控件上，生命周期与之相同）。
    """

    def __init__(self, parent=None):
        super().__init__(parent)

    def eventFilter(self, obj, event):
        if event.type() == QEvent.Wheel:
            # 查找最近的 QScrollArea 并转发滚轮事件
            w = obj.parent()
            while w is not None:
                if isinstance(w, QScrollArea):
                    QApplication.sendEvent(w.viewport(), event)
                    return True
                w = w.parent()
            return True  # 找不到 ScrollArea 则吞掉
        return super().eventFilter(obj, event)


class _OwnerComboRefreshFilter(QObject):
    """归属下拉弹出时触发一次回调（用于从云端同步收支清算成员名单，保证选项一致）。
    监听弹出视图 viewport 的 Show 事件 —— 无论点击下拉箭头还是编辑框都会先 Show。"""

    def __init__(self, callback):
        super().__init__()
        self._callback = callback

    def eventFilter(self, obj, event):
        if event.type() == QEvent.Show and self._callback:
            try:
                self._callback()
            except Exception:
                pass
        return super().eventFilter(obj, event)


class _TimeVariantsLabel(QLabel):
    """单行只读标签：宽度不够时**换用更短的候选文案**，仍不够才用 … 截断。

    为什么不直接用 QLabel：主窗口很窄时标签会撑破 tab 行（或者反过来把 −/+ 按钮挤走）。
    也不做成"省略秒"的静态切换 —— 那要看窗口宽度，而 QLabel 本身没有 elide 能力。
    注意：本类在 resizeEvent 里 setText，任何异常都会让 PySide6 6.11 在槽里崩掉进程，
    所以 _apply 全程 try/except 兜住（见 CLAUDE.md 的 6.11 崩溃教训）。
    """

    def __init__(self, parent: QWidget | None = None):
        super().__init__(parent)
        self._variants: list[str] = [""]
        self.setWordWrap(False)
        self.setMinimumWidth(0)
        # 2026-11-04 现场：原来是 Ignored 策略（sizeHint 被当 0）→ 布局把两个标签压成
        # width=0、text=""，用户从来看不见它们（「明明提过但界面上没有」的真凶）。
        # 现在按 Preferred 给真实 sizeHint（完整文案宽度），最小宽度只留最短档 ——
        # 宽了就显示完整时间，窄了由 _apply 退化成「省略秒 / 仅日期」，不会撑破工具条。
        self.setSizePolicy(QSizePolicy.Preferred, QSizePolicy.Preferred)
        self.setTextInteractionFlags(Qt.NoTextInteraction)

    def _text_px(self, text: str) -> int:
        try:
            return self.fontMetrics().horizontalAdvance(text) + 2
        except Exception:
            return 0

    def sizeHint(self) -> QSize:
        base = super().sizeHint()
        text = self._variants[0] if self._variants else ""
        return QSize(max(self._text_px(text), 0), base.height())

    def minimumSizeHint(self) -> QSize:
        base = super().minimumSizeHint()
        text = min(self._variants, key=len) if self._variants else ""
        return QSize(self._text_px(text), base.height())

    def set_variants(self, variants) -> None:
        cands = [str(v) for v in (variants or []) if str(v)]
        self._variants = cands or [""]
        self._apply()

    def full_text(self) -> str:
        return self._variants[0] if self._variants else ""

    def resizeEvent(self, event):
        super().resizeEvent(event)
        self._apply()

    def _apply(self) -> None:
        try:
            fm = self.fontMetrics()
            width = max(0, self.width() - 2)
            chosen = self._variants[-1] if self._variants else ""
            for cand in self._variants:
                if fm.horizontalAdvance(cand) <= width:
                    chosen = cand
                    break
            else:
                chosen = fm.elidedText(chosen, Qt.ElideRight, width)
            if chosen != self.text():
                self.setText(chosen)
        except Exception:
            pass


class CounterWidget(QWidget):
    """自定义计数器：[−] 按钮 + 数字标签 + [+] 按钮，替代默认 QSpinBox。"""

    valueChanged = Signal(int)

    def __init__(self, min_val: int = 1, max_val: int = 99, parent: QWidget | None = None):
        super().__init__(parent)
        self._min = min_val
        self._max = max_val
        self._value = min_val

        layout = QHBoxLayout(self)
        layout.setContentsMargins(0, 0, 0, 0)
        layout.setSpacing(0)

        self._btn_minus = QPushButton("−")  # minus sign (−)
        self._btn_minus.setObjectName("counterMinus")
        self._btn_minus.setFixedSize(32, 32)
        self._btn_minus.clicked.connect(self._decrease)

        self._label = QLabel(str(self._value))
        self._label.setObjectName("counterLabel")
        self._label.setAlignment(Qt.AlignCenter)
        self._label.setFixedHeight(32)

        self._btn_plus = QPushButton("+")
        self._btn_plus.setObjectName("counterPlus")
        self._btn_plus.setFixedSize(32, 32)
        self._btn_plus.clicked.connect(self._increase)

        layout.addWidget(self._btn_minus)
        layout.addWidget(self._label, 1)
        layout.addWidget(self._btn_plus)

        self._update_state()

    # -- 公开 API（与 QSpinBox 兼容）--

    def value(self) -> int:
        return self._value

    def setValue(self, v: int) -> None:
        if self._min <= v <= self._max:
            self._value = v
            self._label.setText(str(v))
            self._update_state()

    def setRange(self, min_val: int, max_val: int) -> None:
        self._min = min_val
        self._max = max_val
        clamped = max(min_val, min(max_val, self._value))
        if clamped != self._value:
            self._value = clamped
            self._label.setText(str(self._value))
            self.valueChanged.emit(self._value)
        self._update_state()

    # -- 内部逻辑 --

    def _increase(self) -> None:
        if self._value < self._max:
            self._value += 1
            self._label.setText(str(self._value))
            self._update_state()
            self.valueChanged.emit(self._value)

    def _decrease(self) -> None:
        if self._value > self._min:
            self._value -= 1
            self._label.setText(str(self._value))
            self._update_state()
            self.valueChanged.emit(self._value)

    def _update_state(self) -> None:
        self._btn_minus.setEnabled(self._value > self._min)
        self._btn_plus.setEnabled(self._value < self._max)


class RangeListWidget(QWidget):
    """
    多行页码范围输入：每行一个范围，自动增减行，检测重叠和超限。
    始终保留一个空行供用户输入。
    """

    rangesChanged = Signal()  # 有效范围变更时发出

    def __init__(self, parent: QWidget | None = None):
        super().__init__(parent)
        self._layout = QVBoxLayout(self)
        self._layout.setContentsMargins(0, 0, 0, 0)
        self._layout.setSpacing(2)
        self._inputs: list[QLineEdit] = []
        self._total_pages: int = 0
        self._rebuilding = False
        self._valid = True  # 空输入视为有效

        self._add_row()

    # -- 公开 API --

    def set_total_pages(self, n: int) -> None:
        self._total_pages = n
        self._check_all()

    def set_ranges(self, text: str) -> None:
        """从逗号分隔的字符串恢复多行。"""
        self._rebuilding = True
        self._remove_all()
        parts = []
        if text and text.strip():
            parts = [p.strip() for p in
                     text.replace("、", ",").replace("，", ",").replace("；", ",").replace(" ", "").split(",")
                     if p.strip()]
        for p in parts:
            inp = self._add_row()
            inp.setText(p)
        # 确保末尾有空行
        if not self._inputs or self._inputs[-1].text().strip():
            self._add_row()
        self._rebuilding = False
        self._check_all()

    def get_ranges(self) -> str:
        """获取合并后的范围字符串。"""
        parts = []
        for inp in self._inputs:
            t = inp.text().strip()
            if t:
                parts.append(t)
        return ",".join(parts)

    def is_valid(self) -> bool:
        """当前输入是否全部有效（无格式错误、无重叠、无超限）。"""
        return self._valid

    def clear(self) -> None:
        self.set_ranges("")

    # -- 内部逻辑 --

    def _add_row(self) -> QLineEdit:
        inp = QLineEdit()
        inp.setPlaceholderText("如: 1-5 或 7")
        inp.textChanged.connect(lambda t, i=inp: self._on_text(i, t))
        inp.editingFinished.connect(lambda i=inp: self._on_focus_lost(i))
        self._inputs.append(inp)
        self._layout.addWidget(inp)
        return inp

    def _remove_all(self) -> None:
        for inp in self._inputs:
            inp.blockSignals(True)
            self._layout.removeWidget(inp)
            inp.deleteLater()
        self._inputs.clear()

    def _sort_inputs(self) -> None:
        """按页码范围起始值升序排列非空输入行，保持末尾空行。"""
        if self._rebuilding:
            return
        # 收集非空行，附带排序键
        entries: list[tuple[int, str]] = []
        for inp in self._inputs:
            t = inp.text().strip()
            if not t:
                continue
            pages = self._parse_range(t, self._total_pages)
            key = min(pages) if pages else 10 ** 9  # 解析失败排末尾
            entries.append((key, t))
        if len(entries) <= 1:
            return
        # 判断是否需要排序
        sorted_entries = sorted(entries, key=lambda x: x[0])
        if entries == sorted_entries:
            return
        # 重建：排序后内容 + 一个空行
        self._rebuilding = True
        for inp in self._inputs:
            inp.blockSignals(True)
            self._layout.removeWidget(inp)
            inp.deleteLater()
        self._inputs.clear()
        for _, text in sorted_entries:
            new_inp = self._add_row()
            new_inp.setText(text)
        self._add_row()  # 底部空行
        self._rebuilding = False

    def _rebuild_lines(self) -> None:
        """重建行列表：移除多余空行，排序后保证末尾一个空行。"""
        self._rebuilding = True
        # 收集非空行，附带排序键
        entries: list[tuple[int, str]] = []
        for inp in self._inputs:
            t = inp.text().strip()
            if not t:
                continue
            pages = self._parse_range(t, self._total_pages)
            key = min(pages) if pages else 10 ** 9
            entries.append((key, t))
        # 排序
        entries.sort(key=lambda x: x[0])
        # 移除所有旧行
        for inp in self._inputs:
            inp.blockSignals(True)
            self._layout.removeWidget(inp)
            inp.deleteLater()
        self._inputs.clear()
        # 添加排序后的非空行 + 一个空行
        for _, text in entries:
            new_inp = self._add_row()
            new_inp.setText(text)
        self._add_row()  # 底部空行
        self._rebuilding = False

    def _on_text(self, sender: QLineEdit, text: str) -> None:
        if self._rebuilding:
            return
        # 最后一行有内容 → 追加新空行
        if text.strip() and sender is self._inputs[-1]:
            self._rebuilding = True
            self._add_row()
            self._rebuilding = False
        self._check_all()
        if self._valid:
            self.rangesChanged.emit()

    def _on_focus_lost(self, sender: QLineEdit) -> None:
        if self._rebuilding:
            return
        # 统计非空行数
        filled = sum(1 for inp in self._inputs if inp.text().strip())
        empty_count = len(self._inputs) - filled
        # 多于 1 个空行时重建
        if empty_count > 1:
            self._rebuild_lines()
        # 没有空行时追加
        elif empty_count == 0:
            self._rebuilding = True
            self._add_row()
            self._rebuilding = False
        self._check_all()
        # 验证通过后自动排序，然后通知表格更新
        if self._valid:
            self._sort_inputs()
            self.rangesChanged.emit()

    def _check_all(self) -> None:
        """检测格式、重叠、超限。"""
        # 清除所有错误样式
        for inp in self._inputs:
            inp.setProperty("invalid", False)
            inp.style().unpolish(inp)
            inp.style().polish(inp)

        parsed: list[tuple[QLineEdit, set[int]]] = []
        has_error = False

        for inp in self._inputs:
            t = inp.text().strip()
            if not t:
                continue
            pages = self._parse_range(t, self._total_pages)
            if pages is None:
                self._mark_invalid(inp)
                has_error = True
            elif self._total_pages > 0 and max(pages) > self._total_pages:
                self._mark_invalid(inp)
                has_error = True
            else:
                parsed.append((inp, pages))

        # 检查重叠
        for i in range(len(parsed)):
            for j in range(i + 1, len(parsed)):
                if parsed[i][1] & parsed[j][1]:
                    self._mark_invalid(parsed[i][0])
                    self._mark_invalid(parsed[j][0])
                    has_error = True

        self._valid = not has_error

    @staticmethod
    def _mark_invalid(inp: QLineEdit) -> None:
        """标记输入框为错误状态（通过 QSS 动态属性驱动样式）。"""
        inp.setProperty("invalid", True)
        inp.style().unpolish(inp)
        inp.style().polish(inp)

    @staticmethod
    def _parse_range(text: str, total_pages: int = 0) -> set[int] | None:
        """解析单个范围字符串（如 "1-5"、"7"），start > end 视为格式错误。

        P0（2026-10 审查 🔴-1）：迭代前先收窄区间再建集合。
          · total_pages > 0：收窄到 [1, total_pages]；越界时额外塞一个哨兵
            `total_pages + 1`，让调用方 `max(pages) > total_pages` 的「超限」判据
            与改前**完全一致**（合法输入得到的集合与改前逐元素相同）。
          · total_pages == 0（页数未知）：按 `_RANGE_SPAN_CAP` 截断，只防内存炸弹。
        """
        text = text.strip()
        if not text:
            return None
        try:
            if "-" in text:
                a, b = text.split("-", 1)
                start, end = int(a), int(b)
                if 1 <= start < end:
                    if total_pages > 0:
                        pages = set(range(start, min(end, total_pages) + 1))
                        if end > total_pages:
                            pages.add(total_pages + 1)   # 越界哨兵
                        return pages
                    return set(range(start, min(end, start + _GUI._RANGE_SPAN_CAP - 1) + 1))
                return None
            else:
                v = int(text)
                return {v} if v >= 1 else None
        except ValueError:
            return None


_EXPORT_NAMES = (
    "CounterWidget",
    "RangeListWidget",
    "_OwnerComboRefreshFilter",
    "_TimeVariantsLabel",
    "_WheelToScrollAreaFilter",
)
