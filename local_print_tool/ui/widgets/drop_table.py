# -*- coding: utf-8 -*-
"""DropTableWidget：支持文件拖放排序的表格控件。

2026-12-22 单文件巨石拆分：自 gui.py 纯搬运。对外类名 / 行为不变。
依赖解析：gui.py 自定义的模块级名字 / 本地模块导入 / 测试会 monkeypatch 的名字通过 ``_GUI.<name>``
在调用时动态读取，保证测试 monkeypatch 与运行时重赋值语义等价；标准库与 PySide6 常规控件按需直接 import。
"""
from __future__ import annotations

import os
from PySide6.QtCore import Signal, Qt
from PySide6.QtGui import QFont, QPainter, QPen
from PySide6.QtWidgets import QTableWidget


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

class DropTableWidget(QTableWidget):
    """支持从资源管理器拖放文件到表格中。"""

    filesDropped = Signal(list)
    # 内部拖动排序（Phase 1，2026-12-01）：`(落点行, 插入下标)`。
    # `插入下标` 已按「落点行的上半 = 插到它之前 / 下半 = 插到它之后」换算好
    # （见 `drop_target_index`）—— 画插入线用的是同一个数，线与落点不会各算一套。
    internalMove = Signal(int, int)
    # 回车 = 用系统默认程序打开选中的文件（2026-12-11 用户需求）。表格是只读的、回车本来
    # 没有任何含义，所以就地接住再发信号；**不做成全局 QShortcut** —— 全局回车会把
    # 「页码范围 / 份数 / 备注」这些输入框里的回车也一起吃掉。
    openRequested = Signal()

    def __init__(self, parent=None):
        super().__init__(parent)
        self.setAcceptDrops(True)
        # ── 内部拖动排序状态 ──
        # 刻意**不用** Qt 的 setDragEnabled(True)：那样从行内按住拖动会被 Qt 判成内部拖动
        # 而吃掉拖框多选（见 _setup_file_table 的注释）。这里自己认手势：按下在选区内 →
        # 超过 startDragDistance 才进移动模式，否则一律是普通点选/拖框。
        self._reorder_enabled = False   # 由 MainWindow 按「冻结/在飞/排队/云端单」置位
        self._press_row = -1            # 按下时的行（-1 = 没在按）
        self._press_pos = None          # 按下时的视口坐标
        self._moving = False            # 已进入移动模式
        self._move_index = -1           # 当前插入下标（-1 = 不画线）
        self._move_pos = None           # 移动模式下的鼠标视口坐标（跟随鼠标的拖拽牌用）
        self._drag_names = []           # 本次拖动的文件显示名（进入移动模式那刻定格）

    def keyPressEvent(self, event):
        """回车 = 打开选中的文件（与鼠标双击同一落点，多选时逐个打开）。

        为什么不交给 QAbstractItemView 的 `activated` 信号：双击行同样会发 `activated`，
        而双击已经有 `cellDoubleClicked` 在开文件了 —— 挂在 `activated` 上会出现
        「双击一下弹两个窗口」。这里只认回车本身，双击路径原样不动。

        Ctrl / Alt / Meta 一律放行给上层：Ctrl+Enter 是「开始打印」（ApplicationShortcut，
        通常轮不到 keyPressEvent，这里再让一道保险），Alt+Enter 留给以后。
        """
        if (event.key() in (Qt.Key_Return, Qt.Key_Enter)
                and not (event.modifiers()
                         & (Qt.ControlModifier | Qt.AltModifier | Qt.MetaModifier))
                and self.selectedIndexes()):
            self.openRequested.emit()
            event.accept()
            return
        super().keyPressEvent(event)

    def dragEnterEvent(self, event):
        if event.mimeData().hasUrls():
            event.acceptProposedAction()
        else:
            event.ignore()

    def dragMoveEvent(self, event):
        if event.mimeData().hasUrls():
            event.acceptProposedAction()
        else:
            event.ignore()

    def dropEvent(self, event):
        urls = event.mimeData().urls()
        if urls:
            files = []
            for url in urls:
                path = url.toLocalFile()
                if path and os.path.isfile(path):
                    files.append(path)
            if files:
                self.filesDropped.emit(files)
            event.acceptProposedAction()
        else:
            event.ignore()

    # ──────── 内部拖动排序（Phase 1）────────
    def set_reorder_enabled(self, enabled: bool) -> None:
        """允许/禁止拖动排序。禁用时立刻收掉拖动状态（否则会留一条画到一半的插入线）。"""
        self._reorder_enabled = bool(enabled)
        if not self._reorder_enabled:
            self._reset_move_state()

    def reorder_enabled(self) -> bool:
        return bool(self._reorder_enabled)

    def _reset_move_state(self) -> None:
        self._press_row = -1
        self._press_pos = None
        self._moving = False
        self._move_index = -1
        self._move_pos = None
        self._drag_names = []
        try:
            self.unsetCursor()
            self.viewport().update()
        except (AttributeError, RuntimeError):
            pass

    def drop_target_index(self, row: int, y: int) -> int:
        """把「落点行 + 落点纵坐标」换算成插入下标（0 = 最顶，rowCount = 最底）。

        上半 = 插到该行之前（下标 = row），下半 = 之后（下标 = row + 1）。
        落点在空白区（row < 0）= 拖到末尾。
        """
        if row < 0:
            return self.rowCount()
        model = self.model()
        try:
            rect = self.visualRect(model.index(row, 0))
        except (AttributeError, RuntimeError):
            return row
        if rect.height() <= 0:
            return row
        return row if y < rect.center().y() else row + 1

    def _move_line_y(self, index: int) -> int:
        """插入下标 → 插入线的大致纵坐标（视口坐标）。"""
        rows = self.rowCount()
        model = self.model()
        if rows <= 0:
            return 0
        try:
            if index <= 0:
                return max(0, self.visualRect(model.index(0, 0)).top())
            if index >= rows:
                return min(self.viewport().height() - 1,
                           self.visualRect(model.index(rows - 1, 0)).bottom())
            return self.visualRect(model.index(index, 0)).top()
        except (AttributeError, RuntimeError):
            return 0

    def mousePressEvent(self, event):
        if event.button() == Qt.LeftButton and self._reorder_enabled:
            pos = event.position().toPoint()
            row = self.rowAt(pos.y())
            # 只有按在**已选中**的行上才可能进入移动模式：按在未选中行上是"点选这一行"
            # （此刻它还没被选中），同时也是拖框多选的起点 —— 那两种手势都不能被排序吃掉。
            if row >= 0 and row in {i.row() for i in self.selectedIndexes()}:
                self._press_row = row
                self._press_pos = pos
        super().mousePressEvent(event)
        # Ctrl+点击已选中的行会被 Qt 在本函数里反选掉；那一下之后就不该再当拖动起点。
        if self._press_row >= 0 and not any(
                i.row() == self._press_row for i in self.selectedIndexes()):
            self._press_row = -1
            self._press_pos = None

    def mouseMoveEvent(self, event):
        if (self._reorder_enabled and self._press_row >= 0
                and self._press_pos is not None
                and (event.buttons() & Qt.LeftButton)):
            pos = event.position().toPoint()
            if not self._moving:
                try:
                    moved = (pos - self._press_pos).manhattanLength()
                except (AttributeError, TypeError):
                    moved = 0
                if moved >= _GUI.QApplication.startDragDistance():
                    self._moving = True
                    self.setCursor(Qt.ClosedHandCursor)
                    # 多选拖动：把整片选区定格成一张"拖拽牌"，松手后整块一起落地。
                    # 名字在进入移动模式这一刻取，拖动途中不再随鼠标下的行变化。
                    self._drag_names = [
                        self.item(r, 0).text() if self.item(r, 0) is not None else ""
                        for r in sorted({i.row() for i in self.selectedIndexes()})
                    ]
            if self._moving:
                self._move_pos = pos
                index = self.drop_target_index(self.rowAt(pos.y()), pos.y())
                self._move_index = index
                self.viewport().update()
                # 移动模式下**不**把鼠标移动交给基类：否则会拖框选中一整片、还可能触发
                # 自动滚动把落点甩飞。松手时统一按插入下标落地。
                event.accept()
                return
            # 还没越过阈值也**不能**交回基类：QAbstractItemView 在按下后的第一个 MouseMove
            # 就会把"多选中的一行"扩成鼠标经过的那一片（现场：选 1/3/5 拖 3，5px 后只剩 3），
            # 选区一塌，后面的 _selected_rows() 就只拖得动一行。点选/拖框那一类手势的
            # _press_row 是 -1，不会走到这里，原行为不受影响。
            event.accept()
            return
        super().mouseMoveEvent(event)

    def mouseReleaseEvent(self, event):
        was_moving = self._moving and event.button() == Qt.LeftButton
        index = self._move_index
        pos = event.position().toPoint()
        self._reset_move_state()
        if was_moving:
            self.internalMove.emit(self.rowAt(pos.y()), index)
            event.accept()
            return
        super().mouseReleaseEvent(event)

    def paintEvent(self, event):
        super().paintEvent(event)
        if self._move_index < 0 or self.rowCount() <= 0:
            return
        painter = None
        try:
            painter = QPainter(self.viewport())
            painter.setRenderHint(QPainter.RenderHint.Antialiasing, True)
            pen = painter.pen()
            pen.setWidth(2)
            try:
                pen.setColor(self.palette().highlight().color())
            except (AttributeError, RuntimeError):
                pass
            painter.setPen(pen)
            y = self._move_line_y(self._move_index)
            painter.drawLine(0, y, max(0, self.viewport().width() - 1), y)
            if self._moving:
                self._paint_drag_ghost(painter)
        except Exception as e:            # 画一条线失败绝不能打断拖动或打印
            _GUI.logger.debug("拖拽插入线绘制失败（忽略）: %s", e)
        finally:
            if painter is not None:
                try:
                    painter.end()
                except RuntimeError:
                    pass

    def _paint_drag_ghost(self, painter: QPainter) -> None:
        """跟随鼠标的「拖拽牌」：几张叠起来的卡片 + 文件数 + 前几个文件名。

        多选拖动时只画一条插入线，操作员看不出「另外几个文件也跟着走」；这块小牌子就是
        把整片选区"抓在手里"的视觉反馈。纯绘制，不接事件、不影响命中。
        """
        if self._move_pos is None:
            return
        names = [str(n) for n in (self._drag_names or []) if str(n)]
        count = len(names)
        if count <= 0:
            return
        vw, vh = self.viewport().width(), self.viewport().height()
        if vw < 80 or vh < 60:
            return
        card_w = max(150, min(280, vw - 24))
        line_h = 17
        shown = names[:3]
        card_h = 12 + 20 + line_h * len(shown) + (line_h if count > len(shown) else 0) + 10
        x = min(max(4, self._move_pos.x() + 16), max(4, vw - card_w - 6))
        y = min(max(4, self._move_pos.y() + 18), max(4, vh - card_h - 6))

        try:
            base = self.palette().highlight().color()
        except (AttributeError, RuntimeError):
            base = Qt.blue
        # 卡片本体用窗口色打底 + 主题高亮描边，保证深色/浅色主题都看得清
        body = self.palette().window().color()
        body.setAlpha(242)
        border = base
        border.setAlpha(230)
        text = self.palette().windowText().color()

        # 先画后面两层"叠起来的卡片"，暗示这一把抓了好几个文件
        for depth, offset in ((2, 8), (1, 4)):
            shadow = body
            shadow.setAlpha(140 if depth == 2 else 190)
            painter.setPen(Qt.NoPen)
            painter.setBrush(shadow)
            painter.drawRoundedRect(x + offset, y + offset, card_w, card_h, 7, 7)

        painter.setPen(QPen(border, 1.4))
        painter.setBrush(body)
        painter.drawRoundedRect(x, y, card_w, card_h, 7, 7)

        painter.setPen(text)
        head_font = QFont(painter.font())
        head_font.setBold(True)
        painter.setFont(head_font)
        head = f"拖动 {count} 个文件"
        if count > 1:
            head += "（整块一起移动）"
        painter.drawText(x + 10, y + 8, card_w - 20, 20,
                         Qt.AlignLeft | Qt.AlignVCenter,
                         painter.fontMetrics().elidedText(head, Qt.ElideRight, card_w - 20))

        body_font = QFont(painter.font())
        body_font.setBold(False)
        painter.setFont(body_font)
        fm = painter.fontMetrics()
        ty = y + 32
        for name in shown:
            painter.drawText(x + 10, ty, card_w - 20, line_h,
                             Qt.AlignLeft | Qt.AlignVCenter,
                             fm.elidedText(name, Qt.ElideMiddle, card_w - 20))
            ty += line_h
        if count > len(shown):
            painter.setPen(text.lighter(130) if text.lightness() < 128 else text.darker(130))
            painter.drawText(x + 10, ty, card_w - 20, line_h,
                             Qt.AlignLeft | Qt.AlignVCenter,
                             f"… 另外 {count - len(shown)} 个")


_EXPORT_NAMES = (
    "DropTableWidget",
)
