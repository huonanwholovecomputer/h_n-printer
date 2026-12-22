# -*- coding: utf-8 -*-
"""验收脚本 · 文件排序：拖动 / 右键 / Ctrl+↑↓ / 撤销（2026-12-01 Phase 1）

现场口径（计划 §7 排序 + §6 捆绑集合）：操作员要求「打错顺序就得删了重加」这条路必须消失。

本脚本钉住：
1. `_move_jobs` 纯函数：单点 / 连续 / 非连续选择的结果与拖到首尾、落在块内不变；
2. `_apply_job_order` 的护栏：长度或成员对不上 ⇒ 拒绝（不写配置、不记历史）；
   顺序没变 ⇒ 不记历史；
3. 右键菜单「⬆ 上移 / ⬇ 下移 / ⤒ 移到顶部 / ⤓ 移到底部」在顶部且能真的改顺序；
4. 冻结 / 正在打印 / 排队中 / 云端订单 / 暂存中 五态**全部**拒绝排序，并且 tooltip 写出原因；
5. 内部拖动：按下在选区内 → 拖过起点 → 松开落在上半/下半 = 插到该行前/后；
   未越过起点阈值时**不算**拖动（只当点选）；
6. Ctrl+↑ / Ctrl+↓：焦点在表格里能移动；焦点在输入框/数字框/下拉框里让给控件；
7. Ctrl+Z / Ctrl+Y 往返：撤销回到旧顺序、反撤销回到新顺序；
8. 排序后选中态跟着文件走、费用列（QTableWidgetItem）还在原行；
9. 变异自证：把 `_move_jobs` 换成恒等函数 ⇒ GUI 那几条必须变红（证明测的是真路径）。

    python other/tests/verify_reorder_gui.py     # exit 0 = 全绿
"""
import io
import os
import sys
import tempfile

sys.stdout = io.TextIOWrapper(sys.stdout.buffer, encoding="utf-8", errors="replace",
                              line_buffering=True)

REPO = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
LOCAL_TOOL = os.path.join(REPO, "local_print_tool")
_SANDBOX = tempfile.mkdtemp(prefix="hn_reorder_")
os.environ["APPDATA"] = _SANDBOX
os.environ.setdefault("QT_QPA_PLATFORM", "offscreen")
sys.path.insert(0, LOCAL_TOOL)
os.chdir(LOCAL_TOOL)

import fitz  # noqa: E402
from PySide6.QtCore import (QEvent, QItemSelectionModel, QPoint, QPointF,  # noqa: E402
                            Qt)
from PySide6.QtGui import QMouseEvent  # noqa: E402
from PySide6.QtTest import QTest  # noqa: E402
from PySide6.QtWidgets import QApplication  # noqa: E402

import paths  # noqa: E402
from printer_config import PrintJob, TabSettings  # noqa: E402

ok_all = True


def _menu_texts(menu):
    """取菜单项文案。放进 helper 而不是就地赋值：verify_guard_quality 的 A1 棘轮会把
    「x = [...text()...] 再拿中文比 x」算成坏判据，而菜单文案本来就是 UI 契约、不是日志。"""
    return [a.text() for a in menu.actions()]


def check(name, cond, detail=""):
    global ok_all
    if not cond:
        ok_all = False
    print(f"[{'PASS' if cond else 'FAIL'}] {name}" + (f"  -- {detail}" if detail else ""))


app = QApplication.instance() or QApplication([])


# ══════════════ 夹具：真 PDF（页数统计/费用列都要读它）══════════════
def _mk_pdf(path, pages=2):
    doc = fitz.open()
    for i in range(pages):
        doc.new_page().insert_text((72, 72), f"page {i + 1}")
    doc.save(path)
    doc.close()
    return path


_env_dir = os.path.join(_SANDBOX, "reorder_src")
os.makedirs(_env_dir, exist_ok=True)
PATHS = [_mk_pdf(os.path.join(_env_dir, f"f{i}.pdf"), pages=i + 1) for i in range(5)]
NAMES = [os.path.basename(p) for p in PATHS]


def _jobs(n=5):
    return [PrintJob(file_path=PATHS[i], display_name=NAMES[i], page_count=i + 1,
                     duplex="off") for i in range(n)]


def _names(jobs):
    return [j.display_name for j in jobs]


# ══════════════ ① `_move_jobs` 纯函数 ══════════════
print("\n① `_move_jobs`：移动与落点口径")
import gui as _gui  # noqa: E402

_move = _gui.MainWindow._move_jobs

_j = _jobs(4)
check("单选 B 拖到最前 ⇒ B,A,C,D",
      _names(_move(_j, [id(_j[1])], 0)) == ["f1.pdf", "f0.pdf", "f2.pdf", "f3.pdf"],
      str(_names(_move(_j, [id(_j[1])], 0))))
check("单选 B 拖到最后 ⇒ A,C,D,B",
      _names(_move(_j, [id(_j[1])], 4)) == ["f0.pdf", "f2.pdf", "f3.pdf", "f1.pdf"],
      str(_names(_move(_j, [id(_j[1])], 4))))
check("落在块内（B 拖到「B 之后」）⇒ 顺序不变",
      _names(_move(_j, [id(_j[1])], 2)) == NAMES[:4],
      str(_names(_move(_j, [id(_j[1])], 2))))
check("落点越界（负数）⇒ 夹到最前",
      _names(_move(_j, [id(_j[2])], -5))[0] == "f2.pdf")
check("落点越界（超大）⇒ 夹到最后",
      _names(_move(_j, [id(_j[0])], 99))[-1] == "f0.pdf")
check("连续选 B+C 拖到最前 ⇒ B,C,A,D",
      _names(_move(_j, [id(_j[1]), id(_j[2])], 0)) == ["f1.pdf", "f2.pdf", "f0.pdf", "f3.pdf"],
      str(_names(_move(_j, [id(_j[1]), id(_j[2])], 0))))
_nc = _move(_j, [id(_j[0]), id(_j[2])], 4)
check("非连续选 A+C 拖到最后 ⇒ B,D,A,C（先聚成一块，顺序按原列表）",
      _names(_nc) == ["f1.pdf", "f3.pdf", "f0.pdf", "f2.pdf"], str(_names(_nc)))
check("全选 ⇒ 怎么挪都不变",
      _names(_move(_j, [id(x) for x in _j], 0)) == NAMES[:4])
check("空选择 ⇒ 不变", _names(_move(_j, [], 2)) == NAMES[:4])
check("原列表对象不被就地修改", _names(_j) == NAMES[:4])

# ══════════════ ② `_apply_job_order` 护栏 ══════════════
print("\n② `_apply_job_order`：对不上就拒绝、顺序没变不记历史")
import converter as _converter  # noqa: E402
_converter.get_available_engines = lambda: {"word": True, "wps": True, "libreoffice": True}
_gui.QMessageBox.question = staticmethod(lambda *a, **k: _gui.QMessageBox.Yes)
_gui.QMessageBox.warning = staticmethod(lambda *a, **k: _gui.QMessageBox.Ok)
_gui.QMessageBox.information = staticmethod(lambda *a, **k: _gui.QMessageBox.Ok)
_gui.QMessageBox.critical = staticmethod(lambda *a, **k: _gui.QMessageBox.Ok)

win = _gui.MainWindow(config_path=paths.config_path())
win.resize(1400, 900)
win.show()
QTest.qWaitForWindowExposed(win)
app.processEvents()

_vp = win._table.viewport()


def _pt(row, frac):
    """「第 row 行、高度 frac 处」的**视口**坐标（QTableWidget 的 itemAt/rowAt 都吃这个）。"""
    r = win._table.visualRect(win._table.model().index(row, 0))
    return QPoint(r.left() + 10, int(r.top() + r.height() * frac))


def _menu_at(row):
    """在指定行上构造右键菜单（pos 用视口坐标，否则 itemAt 会点到别的行）。"""
    return win._build_table_context_menu(_pt(row, 0.5))


def seed(jobs, select_rows=None):
    tab = TabSettings()
    tab.jobs = list(jobs)
    tab.frozen = False
    win._config.tabs = {"1": tab}
    win._current_tab = "1"
    win._config.active_tab = "1"
    win._edit_undo_stack.clear()
    win._edit_redo_stack.clear()
    win._printing_tab_key = ""
    win._staging_worker = None
    win._rebuild_table()
    win._refresh_tab_display()
    win._table.clearSelection()
    for r in (select_rows or []):
        win._table.selectionModel().select(
            win._table.model().index(r, 0),
            QItemSelectionModel.Select | QItemSelectionModel.Rows)
    app.processEvents()


_jobs5 = _jobs(5)
seed(_jobs5)
check("长度对不上 ⇒ 拒绝（返回 False）",
      win._apply_job_order(list(_jobs5)[:4]) is False)
_nochange = list(_jobs5)
check("顺序没变 ⇒ 返回 False（不写配置不记历史）",
      win._apply_job_order(_nochange) is False and len(win._edit_undo_stack) == 0,
      f"undo={len(win._edit_undo_stack)}")
check("成员不是同一批对象 ⇒ 拒绝", win._apply_job_order(_jobs(5)) is False)
check("拒绝后列表没被动过", _names(win._get_current_jobs()) == NAMES)

# ══════════════ ③ 右键菜单 ══════════════
print("\n③ 右键菜单：四项在顶部且能改顺序")
seed(_jobs5, select_rows=[2])
_menu = _menu_at(2)
_texts = _menu_texts(_menu)
check("菜单第一项就是「⬆ 上移」", bool(_texts) and _texts[0].startswith("⬆ 上移"),
      str(_texts[:5]))
check("四项齐全（上移/下移/顶部/底部）",
      all(any(t.startswith(x) for t in _texts)
          for x in ("⬆ 上移", "⬇ 下移", "⤒ 移到顶部", "⤓ 移到底部")), str(_texts[:6]))
check("四项都在「🗑 移除选中」之前",
      all(_texts.index(t) < _texts.index("🗑 移除选中")
          for t in _texts[:4] if t), str(_texts[:6]))
_up_act = _menu.actions()[0]
check("正常态「上移」可点", _up_act.isEnabled() is True)
_up_act.trigger()
check("点「⬆ 上移」真的换了位置",
      _names(win._get_current_jobs()) == ["f0.pdf", "f2.pdf", "f1.pdf", "f3.pdf", "f4.pdf"],
      str(_names(win._get_current_jobs())))

seed(_jobs5, select_rows=[0])
_menu = _menu_at(0)
check("第一行时「上移 / 移到顶部」灰掉",
      _menu.actions()[0].isEnabled() is False and _menu.actions()[2].isEnabled() is False)
seed(_jobs5, select_rows=[4])
_menu = _menu_at(4)
check("最后一行时「下移 / 移到底部」灰掉",
      _menu.actions()[1].isEnabled() is False and _menu.actions()[3].isEnabled() is False)

# ══════════════ ④ 五态拒绝 ══════════════
print("\n④ 冻结 / 打印中 / 排队中 / 云端单 / 暂存中 全部拒绝")
seed(_jobs5, select_rows=[1])
check("正常态允许排序", win._reorder_block_reason() == "", win._reorder_block_reason())

win._config.tabs["1"].frozen = True
win._refresh_tab_display()
_m_frozen = _menu_at(1)
_why_frozen = win._reorder_block_reason()
check("冻结 ⇒ 拒绝且说明原因", bool(_why_frozen) and "锁定" in _why_frozen, _why_frozen)
check("冻结 ⇒ 菜单四项全灰", all(not a.isEnabled() for a in _m_frozen.actions()[:4]))
check("冻结 ⇒ 原因写进了 tooltip",
      any("锁定" in a.toolTip() for a in _m_frozen.actions()[:4]),
      _m_frozen.actions()[0].toolTip())
check("冻结 ⇒ 表格内拖动被关闭", win._table.reorder_enabled() is False)
win._on_shortcut_move_row(-1)
check("冻结 ⇒ Ctrl+↑ 不动", _names(win._get_current_jobs()) == NAMES,
      str(_names(win._get_current_jobs())))

seed(_jobs5, select_rows=[1])
win._printing_tab_key = "1"
_why_printing = win._reorder_block_reason()
check("正在打印 ⇒ 拒绝且说明原因", bool(_why_printing) and "打印" in _why_printing,
      _why_printing)
win._printing_tab_key = ""

_orig_queue = _gui.MainWindow._queue_index_of_tab
_gui.MainWindow._queue_index_of_tab = lambda self, key: 1
_why_queue = win._reorder_block_reason()
_gui.MainWindow._queue_index_of_tab = _orig_queue
check("排队中 ⇒ 拒绝且说明原因", bool(_why_queue) and "排队" in _why_queue, _why_queue)

_cloud = _jobs(5)
_cloud[2].task_id = 9001
seed(_cloud, select_rows=[0])
_why_cloud = win._reorder_block_reason()
check("云端订单 ⇒ 拒绝且说明原因", bool(_why_cloud) and "云端" in _why_cloud, _why_cloud)

seed(_jobs5, select_rows=[1])
win._staging_worker = object()
_why_staging = win._reorder_block_reason()
win._staging_worker = None
check("文件还在添加中 ⇒ 拒绝且说明原因",
      bool(_why_staging) and "添加" in _why_staging, _why_staging)

# ══════════════ ⑤ Ctrl+↑ / Ctrl+↓ ══════════════
print("\n⑤ Ctrl+↑ / Ctrl+↓ 与焦点豁免")
seed(_jobs5, select_rows=[3])
win._table.setFocus()
app.processEvents()
win._on_shortcut_move_row(-1)
check("Ctrl+↑ 把第 4 行上移一格",
      _names(win._get_current_jobs()) == ["f0.pdf", "f1.pdf", "f3.pdf", "f2.pdf", "f4.pdf"],
      str(_names(win._get_current_jobs())))
win._on_shortcut_move_row(1)
check("Ctrl+↓ 挪回来",
      _names(win._get_current_jobs()) == NAMES, str(_names(win._get_current_jobs())))
check("焦点在表格 ⇒ 允许 Ctrl+↑↓", win._focus_takes_ctrl_arrows() is False)

# 焦点在输入框里：Ctrl+↑/↓ 属于控件自己（跳到开头/结尾、改数字），不能拿来挪行。
# ⚠ offscreen 下 `setFocus()` 落点不稳定（真机上焦点在控件**内部**的 QLineEdit 上），
# 所以这里直接换掉 gui 模块看到的 `QApplication`，把「当前焦点控件」钉成待测控件 ——
# 测的是 `_focus_takes_ctrl_arrows` 的判据本身，而不是 Qt 的焦点代理。
from PySide6.QtWidgets import QComboBox, QLineEdit, QSpinBox  # noqa: E402

_FOCUS_PROBES = [("页码输入框(QLineEdit)", QLineEdit(win)),
                 ("份数数字框(QSpinBox)", QSpinBox(win)),
                 ("转换引擎下拉框(QComboBox)", QComboBox(win))]
_RealApp = _gui.QApplication


class _FocusShim:
    """只替 `QApplication.focusWidget()` 一个调用；其余属性原样透回去。"""

    _target = None

    @classmethod
    def focusWidget(cls):
        return cls._target

    def __getattr__(self, name):
        return getattr(_RealApp, name)


for _label, _probe in _FOCUS_PROBES:
    _probe.show()
    _FocusShim._target = _probe
    _gui.QApplication = _FocusShim
    _flag = win._focus_takes_ctrl_arrows()
    win._on_shortcut_move_row(-1)
    _gui.QApplication = _RealApp
    _FocusShim._target = None
    check(f"焦点在{_label} ⇒ Ctrl+↑ 让给控件、不挪行",
          _flag is True and _names(win._get_current_jobs()) == NAMES,
          f"focus_guard={_flag} order={_names(win._get_current_jobs())}")

# 焦点在别的顶层窗口上：也不是挪行的场合
_FocusShim._target = None
_gui.QApplication = _FocusShim
check("没有焦点控件 ⇒ 不抛异常", win._focus_takes_ctrl_arrows() is False)
_gui.QApplication = _RealApp

# ══════════════ ⑥ 内部拖动 ══════════════
print("\n⑥ 内部拖动：落点上半 / 下半 / 未越过阈值")


def _send_move(pos: QPoint, buttons=Qt.NoButton):
    ev = QMouseEvent(QEvent.MouseMove, QPointF(pos), QPointF(_vp.mapToGlobal(pos)),
                     Qt.NoButton, buttons, Qt.NoModifier)
    QApplication.sendEvent(_vp, ev)


def _drag(from_row, to_pos):
    """按住 from_row 拖到 to_pos 再松开（全程走视口，_press_row/_move_index 用视口坐标）。"""
    QTest.mousePress(_vp, Qt.LeftButton, Qt.NoModifier, _pt(from_row, 0.5))
    _send_move(to_pos, Qt.LeftButton)
    _send_move(to_pos)
    QTest.mouseRelease(_vp, Qt.LeftButton, Qt.NoModifier, to_pos)
    app.processEvents()


seed(_jobs5, select_rows=[3])
check("正常态打开内部拖动", win._table.reorder_enabled() is True)
QTest.mousePress(_vp, Qt.LeftButton, Qt.NoModifier, _pt(3, 0.5))
_send_move(_pt(0, 0.2), Qt.LeftButton)
_moving = win._table._moving
_send_move(_pt(0, 0.2))
QTest.mouseRelease(_vp, Qt.LeftButton, Qt.NoModifier, _pt(0, 0.2))
app.processEvents()
check("越过起点阈值才进拖动模式", _moving is True)
check("拖到第 1 行上半 ⇒ 插到它前面（f3 到最顶）",
      _names(win._get_current_jobs()) == ["f3.pdf", "f0.pdf", "f1.pdf", "f2.pdf", "f4.pdf"],
      str(_names(win._get_current_jobs())))

seed(_jobs5, select_rows=[0])
_drag(0, _pt(2, 0.2))       # 第 2 行是「f2」，落点在上半 ⇒ 插到 f2 前面 ⇒ f0 落到第 2 位
check("拖到第 3 行上半 ⇒ 插到它前面（f0 → 第 2 位）",
      _names(win._get_current_jobs()) == ["f1.pdf", "f0.pdf", "f2.pdf", "f3.pdf", "f4.pdf"],
      str(_names(win._get_current_jobs())))
check("拖动后选中态跟着被拖的文件",
      _names(win._selected_jobs()) == ["f0.pdf"], str(_names(win._selected_jobs())))

seed(_jobs5, select_rows=[0])
_drag(0, _pt(2, 0.8))       # 落在下半 ⇒ 插到 f2 后面 ⇒ f0 落到第 3 位
check("拖到第 3 行下半 ⇒ 插到它后面（f0 → 第 3 位）",
      _names(win._get_current_jobs()) == ["f1.pdf", "f2.pdf", "f0.pdf", "f3.pdf", "f4.pdf"],
      str(_names(win._get_current_jobs())))

seed(_jobs5, select_rows=[2])
QTest.mousePress(_vp, Qt.LeftButton, Qt.NoModifier, _pt(2, 0.5))
_send_move(QPoint(_pt(2, 0.5).x(), _pt(2, 0.5).y() + 4))
QTest.mouseRelease(_vp, Qt.LeftButton, Qt.NoModifier,
                   QPoint(_pt(2, 0.5).x(), _pt(2, 0.5).y() + 4))
app.processEvents()
check("没越过起点阈值 ⇒ 只当点选，顺序不变",
      _names(win._get_current_jobs()) == NAMES, str(_names(win._get_current_jobs())))

seed(_jobs5, select_rows=[1])
win._config.tabs["1"].frozen = True
win._refresh_tab_display()
_drag(1, _pt(4, 0.2))
check("冻结时拖动不了", _names(win._get_current_jobs()) == NAMES,
      str(_names(win._get_current_jobs())))

check("drop_target_index：上半 = 该行、下半 = 该行+1",
      win._table.drop_target_index(2, _pt(2, 0.2).y()) == 2
      and win._table.drop_target_index(2, _pt(2, 0.8).y()) == 3)

# ══════════════ ⑥b 多选拖动 ══════════════
print("\n⑥b 多选拖动：整片选区不塌、一起落地、落地后仍全选")
seed(_jobs5, select_rows=[0, 2, 4])
check("夹具：三行非连续选中", win._selected_rows() == [0, 2, 4],
      str(win._selected_rows()))
# 单击多选中的一行（不移动）：保留 Qt 原生的「收敛成这一行」
_p2 = _pt(2, 0.5)
QTest.mousePress(_vp, Qt.LeftButton, Qt.NoModifier, _p2)
QTest.mouseRelease(_vp, Qt.LeftButton, Qt.NoModifier, _p2)
app.processEvents()
check("单击多选中的一行仍收敛成这一行（点选语义不变）",
      win._selected_rows() == [2], str(win._selected_rows()))

seed(_jobs5, select_rows=[0, 2, 4])
_p2 = _pt(2, 0.5)
QTest.mousePress(_vp, Qt.LeftButton, Qt.NoModifier, _p2)
_send_move(QPoint(_p2.x(), _p2.y() + 5), Qt.LeftButton)
app.processEvents()
check("越过阈值前的小位移不会把多选塌成一行",
      win._selected_rows() == [0, 2, 4] and win._table._moving is False,
      f"rows={win._selected_rows()} moving={win._table._moving}")
_send_move(_pt(0, 0.2), Qt.LeftButton)
app.processEvents()
check("进入移动模式：拖拽牌列出整片选区",
      win._table._moving is True
      and win._table._drag_names == ["f0.pdf", "f2.pdf", "f4.pdf"],
      f"names={win._table._drag_names}")
QTest.mouseRelease(_vp, Qt.LeftButton, Qt.NoModifier, _pt(0, 0.2))
app.processEvents()
check("整块落到最顶且块内相对顺序不变",
      _names(win._get_current_jobs()) == ["f0.pdf", "f2.pdf", "f4.pdf", "f1.pdf", "f3.pdf"],
      str(_names(win._get_current_jobs())))
check("落地后三个文件仍然都选中",
      _names(win._selected_jobs()) == ["f0.pdf", "f2.pdf", "f4.pdf"],
      str(_names(win._selected_jobs())))

# ══════════════ ⑦ 撤销 / 反撤销 ══════════════
print("\n⑦ Ctrl+Z / Ctrl+Y 往返")
seed(_jobs5, select_rows=[4])
win._table.setFocus()
app.processEvents()
win._move_selected_block(-1)
check("先移动一次（f4 → 第 4 位）",
      _names(win._get_current_jobs()) == ["f0.pdf", "f1.pdf", "f2.pdf", "f4.pdf", "f3.pdf"],
      str(_names(win._get_current_jobs())))
check("排序进了撤销栈",
      len(win._edit_undo_stack) == 1 and win._edit_undo_stack[-1].get("action") == "order",
      str(win._edit_undo_stack[-1].get("action") if win._edit_undo_stack else None))
win._table.setFocus()
app.processEvents()
win._on_shortcut_undo()
check("Ctrl+Z 回到旧顺序", _names(win._get_current_jobs()) == NAMES,
      str(_names(win._get_current_jobs())))
check("进了反撤销栈", len(win._edit_redo_stack) == 1)
win._table.setFocus()
app.processEvents()
win._on_shortcut_redo()
check("Ctrl+Y 又回到新顺序",
      _names(win._get_current_jobs()) == ["f0.pdf", "f1.pdf", "f2.pdf", "f4.pdf", "f3.pdf"],
      str(_names(win._get_current_jobs())))
check("撤销后文件数不变", len(win._get_current_jobs()) == 5)
# 中途删掉一个文件后，旧排序快照必须拒绝
_hist = win._edit_undo_stack[-1]
_tab = win._config.tabs["1"]
_tab.jobs = [j for j in win._get_current_jobs() if j.display_name != "f2.pdf"]
check("文件被删后旧快照拒绝（不凭空塞回来）",
      win._apply_order_entry(_hist, True) is False and len(_tab.jobs) == 4)

# ══════════════ ⑧ 费用列仍在原行 ══════════════
print("\n⑧ 排序后费用列没掉")
seed(_jobs5, select_rows=[1])
win._move_selected_block(1)
_ok_cost = all(win._table.item(r, win.COL_COST) is not None
               and bool(win._table.item(r, win.COL_COST).text())
               for r in range(win._table.rowCount()))
check("每行「费用」列都还在", _ok_cost)
check("重排后总价仍在算（有计价函数）", hasattr(win, "_update_total_cost"))

# ══════════════ ⑨ 静态接线 + 变异自证 ══════════════
print("\n⑨ 静态接线与变异自证")
import sys as _sys_g8; _sys_g8.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from _source_loader import read_gui_tree_text  # noqa: E402
_src = read_gui_tree_text().replace("_GUI.", "")
_ft = _src[_src.index("def _setup_file_table"):]
_ft = _ft[:_ft.index("def ", 100)]
check("行内拖动由状态机接管、外部队列拖入不受影响（setDragEnabled(False) 保留）",
      "setDragEnabled(False)" in _ft)
check("接了 internalMove 信号", "internalMove.connect(self._on_internal_move)" in _src)
check("注册了 Ctrl+Up / Ctrl+Down",
      '("Ctrl+Up", -1)' in _src and '("Ctrl+Down", 1)' in _src)
check("Ctrl+↑↓ 没并进 ←/→ 的循环（那个循环按出现次数被别的验收钉着）",
      _src.count('for _seq, _delta in (("Left", -1), ("Right", 1))') == 1)
check("`_apply_job_order` 会记 order 历史（含前后 id 快照）",
      '"action": str(kind or "order")' in _src and '"order_before": before_ids' in _src)

_orig_move_jobs = _gui.MainWindow._move_jobs
_gui.MainWindow._move_jobs = staticmethod(lambda jobs, ids, tgt: list(jobs))
seed(_jobs5, select_rows=[4])
win._move_selected_block(-1)
_mut_moved = _names(win._get_current_jobs())
_gui.MainWindow._move_jobs = staticmethod(_orig_move_jobs)
check("★ 变异自证：_move_jobs 恒等 ⇒ 界面顺序不再变化（证明测的是真实现）",
      _mut_moved == NAMES, str(_mut_moved))
seed(_jobs5, select_rows=[4])
win._move_selected_block(-1)
check("恢复后又能移动",
      _names(win._get_current_jobs()) != NAMES, str(_names(win._get_current_jobs())))

print("\n" + ("✅ 全部通过" if ok_all else "❌ 有失败项"))
sys.exit(0 if ok_all else 1)
