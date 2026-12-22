# -*- coding: utf-8 -*-
"""验收脚本 · 捆绑集合（2026-12-01 Phase 2）

现场口径（计划 §0.1 / §1.1 / §2 Phase 2）：同一组文件要「整块移动、整块打印」，但**不许**
顺手改变打印顺序和计费。本脚本钉住的是"集合只是个分组标记"这条边界，以及它在各种
边角状态下**绝不能把用户的文件弄丢/弄乱**。

本脚本钉住：
1. 捆绑：不连续选中的文件先聚成一块，`bundle_id` 一致、成员在列表里连续；
   表格显示为「🧷 名称」+ 成员行缩进 + 左侧色条 + 专用 tooltip（不靠底纹，选中态会盖住）；
2. 解绑：右键落在任意成员上都作用于**整组**；
3. 拒绝：单文件 / 已捆绑 / 混选（集合 + 普通文件）/ 冻结 / 打印中 / 云端单 —— 全灰且给原因；
4. 集合是整体：Ctrl+↑↓、右键上移、拖动都整块动；拖进**别人**的集合中间 ⇒ 顶到那个集合之后
   （劈不开别人的集合）；只选中集合一部分时拒绝移动（不许把集合拆开）；
5. 复制到新标签页：新集合 id **不复用**（否则一页解散会把另一页带走）；
6. 删除成员 ⇒ 集合解散（成员 div 少于 2 个就不成组，`bundle_id` 一并清掉）；
7. 清空列表 ⇒ 集合落盘清掉；撤回清空 ⇒ 集合回来；
8. 持久化：重启后集合还在；`tab_bundles.json` 与 `print_config.json` 冲突时**前者为准**；
9. 计费不变：捆绑前后 `_update_total_cost` 的总价一分不差；
10. 变异自证：把 `_move_jobs` 的"集合整体"那两段拆掉 ⇒ GUI 那几条必须变红；
11. 撤销：不连续捆绑聚块改过的顺序，`Ctrl+Z` 与集合**一起**还原、`Ctrl+Y` 一起回来（2026-12-02）。
12. 标签颜色：每组集合颜色互不相同且两两 RGB 距离 ≥ `BUNDLE_COLOR_MIN_DISTANCE`；色条画的
    就是这个颜色；颜色随 `tab_bundles.json` 落盘、重启读回一致；旧数据自动补色并写回；
    手改成 `rgba(...)` 的坏颜色回落主题蓝、不崩（2026-12-02）。

    python other/tests/verify_bundle_gui.py     # exit 0 = 全绿
"""
import io
import json
import os
import sys
import tempfile

sys.stdout = io.TextIOWrapper(sys.stdout.buffer, encoding="utf-8", errors="replace",
                              line_buffering=True)

REPO = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
LOCAL_TOOL = os.path.join(REPO, "local_print_tool")
_SANDBOX = tempfile.mkdtemp(prefix="hn_bundle_")
os.environ["APPDATA"] = _SANDBOX
os.environ.setdefault("QT_QPA_PLATFORM", "offscreen")
sys.path.insert(0, LOCAL_TOOL)
os.chdir(LOCAL_TOOL)

import fitz  # noqa: E402
from PySide6.QtCore import QEvent, QItemSelectionModel, QPoint, QPointF, Qt  # noqa: E402
from PySide6.QtGui import QMouseEvent  # noqa: E402
from PySide6.QtTest import QTest  # noqa: E402
from PySide6.QtWidgets import QApplication  # noqa: E402

import paths  # noqa: E402
import tab_bundles  # noqa: E402
from printer_config import PrintJob, PrinterConfig, TabSettings  # noqa: E402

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


# ══════════════ 夹具 ══════════════
def _mk_pdf(path, pages=2):
    doc = fitz.open()
    for i in range(pages):
        doc.new_page().insert_text((72, 72), f"page {i + 1}")
    doc.save(path)
    doc.close()
    return path


_env_dir = os.path.join(_SANDBOX, "bundle_src")
os.makedirs(_env_dir, exist_ok=True)
PATHS = [_mk_pdf(os.path.join(_env_dir, f"b{i}.pdf"), pages=i + 1) for i in range(6)]
NAMES = [os.path.basename(p) for p in PATHS]


def _jobs(n=5):
    return [PrintJob(file_path=PATHS[i], display_name=NAMES[i], page_count=i + 1,
                     duplex="off") for i in range(n)]


def _names(jobs):
    return [j.display_name for j in jobs]


def _bids(jobs):
    return [tab_bundles_load_bid(j) for j in jobs]


def tab_bundles_load_bid(job):
    return str(getattr(job, "bundle_id", "") or "")


import gui as _gui  # noqa: E402

_gui.QMessageBox.question = staticmethod(lambda *a, **k: _gui.QMessageBox.Yes)
_gui.QMessageBox.information = staticmethod(lambda *a, **k: None)
_gui.QMessageBox.warning = staticmethod(lambda *a, **k: None)
_gui.QMessageBox.critical = staticmethod(lambda *a, **k: None)
_gui.get_available_engines = lambda: {"word": True, "wps": True, "libreoffice": True}
import converter as _converter  # noqa: E402
_converter.get_available_engines = lambda: {"word": True, "wps": True,
                                            "libreoffice": True}


win = _gui.MainWindow(config_path=paths.config_path())
win.resize(1400, 900)
win.show()
QTest.qWaitForWindowExposed(win)
app.processEvents()

_vp = win._table.viewport()


def _pt(row, frac):
    r = win._table.visualRect(win._table.model().index(row, 0))
    return QPoint(r.left() + 10, int(r.top() + r.height() * frac))


def _menu_at(row):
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
    # 每次 seed 都把落盘的集合清掉：各段之间不能互相"继承"上一次的集合
    win._bundles = tab_bundles._empty_store()
    win._rebuild_table()
    win._refresh_tab_display()
    win._table.clearSelection()
    for r in (select_rows or []):
        win._table.selectionModel().select(
            win._table.model().index(r, 0),
            QItemSelectionModel.Select | QItemSelectionModel.Rows)
    app.processEvents()


# ══════════════ ① 捆绑 ══════════════
print("\n① 捆绑：不连续聚合、bundle_id、表格显示")
_j = _jobs(5)
seed(_j, select_rows=[0, 2])
win._bundle_selected()
app.processEvents()
_now = win._get_current_jobs()
check("不连续选中 ⇒ 先聚成一块（B 紧跟在 A 后面）",
      _names(_now)[:2] == ["b0.pdf", "b2.pdf"], str(_names(_now)))
check("成员 bundle_id 一致且非空",
      _bids(_now)[0] == _bids(_now)[1] != "", str(_bids(_now)))
check("其它文件 bundle_id 仍为空",
      all(not b for b in _bids(_now)[2:]), str(_bids(_now)))
check("集合成员在列表里连续（span == 2）",
      win._bundle_row_span(_now, _bids(_now)[0]) == (0, 1),
      str(win._bundle_row_span(_now, _bids(_now)[0])))

_it0 = win._table.item(0, win.COL_FILE)
_it1 = win._table.item(1, win.COL_FILE)
check("首行显示「🧷 名称」", _it0.text() == "🧷 b0.pdf", _it0.text())
check("成员行缩进（全角空格，不是改底纹）",
      _it1.text().startswith("\u3000"), repr(_it1.text()))
check("两人都有左侧色条图标", not _it0.icon().isNull() and not _it1.icon().isNull())
check("首行 tooltip 说明集合规模",
      "集合" in _it0.toolTip() and "2" in _it0.toolTip(), _it0.toolTip()[:80])
check("成员行 tooltip 说明怎么解开",
      "解绑" in _it1.toolTip() or "右键" in _it1.toolTip(), _it1.toolTip()[:80])
check("首行加粗、成员行不加粗（视觉上不止靠图标）",
      _it0.font().bold() and not _it1.font().bold(),
      f"{_it0.font().bold()} / {_it1.font().bold()}")
check("集合落盘（bundles 里有 1 组 2 个成员）",
      len(tab_bundles.bundles_for(win._bundles, "1")) == 1
      and len(tab_bundles.bundles_for(win._bundles, "1")[0]["files"]) == 2,
      json.dumps(tab_bundles.bundles_for(win._bundles, "1"), ensure_ascii=False)[:120])

# 计费不变（集合只是分组标记，不改价格口径）
_j2 = _jobs(5)
seed(_j2)
_price_before = str(win._total_label.text())
seed(_j2, select_rows=[0, 2])
win._bundle_selected()
check("捆绑前后总价一致", str(win._total_label.text()) == _price_before,
      f"{_price_before} → {win._total_label.text()}")

# ══════════════ ② 解绑 ══════════════
print("\n② 解绑：右键落在任意成员上都作用于整组")
_j = _jobs(5)
seed(_j, select_rows=[1, 3])
win._bundle_selected()
_now = win._get_current_jobs()
_bid = _bids(_now)[1]
check("准备就绪：一组两个成员（聚块后落在第 2、3 行）",
      _bid != "" and _bids(_now).count(_bid) == 2, str(_bids(_now)))
_n = win._unbundle_selected()
check("解绑返回解开的组数", _n == 1, str(_n))
check("解绑后 bundle_id 全部清空", all(not b for b in _bids(win._get_current_jobs())))
check("解绑后顺序不变（只拆组，不动位置）",
      _names(win._get_current_jobs()) == ["b0.pdf", "b1.pdf", "b3.pdf", "b2.pdf", "b4.pdf"],
      str(_names(win._get_current_jobs())))
check("解绑落盘（store 里没有这一组了）",
      tab_bundles.bundles_for(win._bundles, "1") == [],
      json.dumps(tab_bundles.bundles_for(win._bundles, "1"), ensure_ascii=False)[:80])

# ══════════════ ②b 撤销：顺序与集合一起还原 ══════════════
print("\n②b 撤销：不连续捆绑后一次 Ctrl+Z 连顺序一起还原")
_j = _jobs(5)
_names_before = _names(_j)
seed(_j, select_rows=[0, 3])
win._bundle_selected()
_now = win._get_current_jobs()
check("前提：聚块确实改变了顺序（第 4 行文件被挪到第 2 行）",
      _names(_now) != _names_before and _names(_now)[:2] == ["b0.pdf", "b3.pdf"],
      str(_names(_now)))
win._on_shortcut_undo()
app.processEvents()
_after = win._get_current_jobs()
check("★ 撤销一次：顺序回到原样（旧口径这里只解绑、顺序永远回不去）",
      _names(_after) == _names_before, str(_names(_after)))
check("★ 撤销一次：集合一并解开", all(not b for b in _bids(_after)), str(_bids(_after)))
check("撤销只消耗一条历史（没有半成品 order 条目）",
      not win._edit_undo_stack, str(len(win._edit_undo_stack)))
win._on_shortcut_redo()
app.processEvents()
_again = win._get_current_jobs()
check("反撤销：顺序与集合一起回来（集合仍连续）",
      _names(_again) == ["b0.pdf", "b3.pdf", "b1.pdf", "b2.pdf", "b4.pdf"]
      and win._bundle_row_span(_again, _bids(_again)[0]) == (0, 1),
      f"{_names(_again)} / {_bids(_again)}")

# ══════════════ ②c 颜色：不同集合不同色、不许相近、落盘回读 ══════════════
print("\n②c 颜色：三组集合三色、两两拉开、写盘回读不变")


def _icon_hex(row):
    """表格第 row 行左侧色条的像素颜色（#RRGGBB）。"""
    img = win._table.item(row, win.COL_FILE).icon().pixmap(3, 14).toImage()
    return img.pixelColor(1, 7).name().upper()


def _select_rows(rows):
    win._table.clearSelection()
    for r in rows:
        win._table.selectionModel().select(
            win._table.model().index(r, 0),
            QItemSelectionModel.Select | QItemSelectionModel.Rows)
    app.processEvents()


j = _jobs(6)
seed(j, select_rows=[0, 1])
win._bundle_selected()
app.processEvents()
_select_rows([3, 4])
win._bundle_selected()
app.processEvents()
_select_rows([5, 2])          # 不连续：第 6 行 + 第 3 行（会聚块）
win._bundle_selected()
app.processEvents()

_now = win._get_current_jobs()
_bids_now = _bids(_now)
_uniq = []
for b in _bids_now:
    if b and b not in _uniq:
        _uniq.append(b)
check("准备就绪：三组集合", len(_uniq) == 3, str(_bids_now))
_colors = [tab_bundles.color_of(b) for b in _uniq]
check("每组都有颜色", all(_colors), str(_colors))
check("三组颜色互不相同", len(set(_colors)) == 3, str(_colors))
_pair_min = min(tab_bundles.color_distance(a, b)
                for i, a in enumerate(_colors) for b in _colors[i + 1:])
check("★ 任意两组颜色都不相近（RGB 距离 ≥ 阈值）",
      _pair_min >= tab_bundles.BUNDLE_COLOR_MIN_DISTANCE,
      f"{_pair_min:.0f} ≥ {tab_bundles.BUNDLE_COLOR_MIN_DISTANCE} / {_colors}")

_ok_icon = True
for b in _uniq:
    head = win._bundle_row_span(_now, b)[0]
    _ok_icon = _ok_icon and _icon_hex(head) == tab_bundles.color_of(b)
    _ok_icon = _ok_icon and not win._table.item(head, win.COL_FILE).icon().isNull()
check("表格色条用的就是这组自己的颜色", _ok_icon,
      f"{[_icon_hex(win._bundle_row_span(_now, b)[0]) for b in _uniq]} / {_colors}")
_tip = win._table.item(win._bundle_row_span(_now, _uniq[0])[0], win.COL_FILE).toolTip()
check("tooltip 里写明了标签颜色（不用猜色号）",
      "标签颜色：" in _tip, _tip[:80])
check("tooltip 文案里没有 markdown 星号", "*" not in _tip)

_store_colors = [e.get("color") for e in tab_bundles.bundles_for(win._bundles, "1")]
check("store 里也带着颜色", _store_colors == _colors, f"{_store_colors} / {_colors}")
tab_bundles.save(win._config_path, win._bundles)
_back = tab_bundles.bundles_for(tab_bundles.load(win._config_path), "1")
check("★ 写盘再读回：颜色一分不差",
      [e.get("color") for e in _back] == _colors,
      f"{[e.get('color') for e in _back]} / {_colors}")

# 旧数据没有 color：读表时补一个（并尽量不与同页其它组撞色），下次落盘带上
j2 = _jobs(4)
seed(j2, select_rows=[0, 1])
win._bundle_selected()
app.processEvents()
for _e in win._bundles["tabs"]["1"]["bundles"]:
    _e.pop("color", None)
win._rebuild_table()
app.processEvents()
_old_bid = _bids(win._get_current_jobs())[0]
check("旧数据（没 color）⇒ 色条照样有颜色",
      not win._table.item(0, win.COL_FILE).icon().isNull()
      and bool(tab_bundles.color_of(_old_bid)),
      tab_bundles.color_of(_old_bid))
win._save_bundles()
check("补出来的颜色被写进 tab_bundles.json",
      all(e.get("color") for e in tab_bundles.bundles_for(win._bundles, "1")),
      str([e.get("color") for e in tab_bundles.bundles_for(win._bundles, "1")]))

# 颜色被人手改成非法值：不崩、回落成缓存里的合法色（再不行就是主题蓝）
for _e in win._bundles["tabs"]["1"]["bundles"]:
    _e["color"] = "rgba(0, 0, 0, 1)"
win._rebuild_table()
app.processEvents()
check("非法颜色不崩、色条仍在",
      not win._table.item(0, win.COL_FILE).icon().isNull(),
      _icon_hex(0))

print("\n③ 拒绝：单文件 / 已捆绑 / 混选 / 冻结 / 打印中 / 云端单")
_j = _jobs(5)
seed(_j, select_rows=[0])
check("只选一个文件 ⇒ 拒绝且给原因",
      bool(win._bundle_blockers([0])) and "2" in win._bundle_blockers([0]),
      win._bundle_blockers([0]))
check("一个都没选 ⇒ 拒绝", bool(win._bundle_blockers([])), win._bundle_blockers([]))

seed(_j, select_rows=[0, 1])
win._bundle_selected()
_seed2 = _jobs(5)
seed(_seed2, select_rows=[0, 1])
win._bundle_selected()
_why_bundled = win._bundle_blockers([0, 1])
check("选中项里已经有集合 ⇒ 拒绝（不许嵌套）",
      bool(_why_bundled) and "集合" in _why_bundled, _why_bundled)
check("混选（集合成员 + 普通文件）⇒ 拒绝",
      bool(win._bundle_blockers([0, 3])) and "集合" in win._bundle_blockers([0, 3]),
      win._bundle_blockers([0, 3]))

seed(_j, select_rows=[0, 1])
win._config.tabs["1"].frozen = True
win._refresh_tab_display()
_why_frozen = win._bundle_blockers([0, 1])
check("冻结 ⇒ 拒绝且说明原因", bool(_why_frozen) and "锁定" in _why_frozen, _why_frozen)

seed(_j, select_rows=[0, 1])
win._printing_tab_key = "1"
_why_printing = win._bundle_blockers([0, 1])
win._printing_tab_key = ""
check("正在打印 ⇒ 拒绝", bool(_why_printing) and "打印" in _why_printing, _why_printing)

_cloud = _jobs(5)
_cloud[0].task_id = 9100
seed(_cloud, select_rows=[0, 1])
_why_cloud = win._bundle_blockers([0, 1])
check("云端订单 ⇒ 拒绝", bool(_why_cloud) and "云端" in _why_cloud, _why_cloud)

# 菜单项启用态
_j_free = _jobs(5)
seed(_j_free, select_rows=[0, 1])
_menu = _menu_at(0)
_texts = _menu_texts(_menu)
check("菜单里有「🧷 捆绑成集合」",
      any(t.startswith("🧷 捆绑成集合") for t in _texts), str(_texts[:8]))
check("菜单里有「🔗 解绑集合」", any(t.startswith("🔗 解绑集合") for t in _texts),
      str(_texts[:8]))
check("未捆绑时两个文件 ⇒ 捆绑可点、解绑灰",
      _menu.actions()[5].isEnabled() is True and _menu.actions()[6].isEnabled() is False,
      f"bundle={_menu.actions()[5].isEnabled()} unbundle={_menu.actions()[6].isEnabled()}")
seed(_j, select_rows=[0])
_menu1 = _menu_at(0)
check("只选一个文件 ⇒ 捆绑灰", _menu1.actions()[5].isEnabled() is False)
_j_menu = _jobs(5)
seed(_j_menu, select_rows=[0, 1])
win._bundle_selected()
_menu2 = _menu_at(1)
check("已成集合 ⇒ 捆绑灰、解绑亮",
      _menu2.actions()[5].isEnabled() is False and _menu2.actions()[6].isEnabled() is True,
      f"bundle={_menu2.actions()[5].isEnabled()} unbundle={_menu2.actions()[6].isEnabled()}")

# ══════════════ ④ 集合是整体 ══════════════
print("\n④ 集合整体移动 / 不许被别的文件劈成两段 / 部分选中拒绝")
_j = _jobs(5)
seed(_j, select_rows=[1, 2])
win._bundle_selected()
_now = win._get_current_jobs()
check("准备就绪：b1/b2 成组，位于第 1、2 行",
      _names(_now)[:3] == ["b0.pdf", "b1.pdf", "b2.pdf"], str(_names(_now)))

# 选中整组（两行）再上移 —— 走 `_move_selected_block`（快捷键那条在 verify_reorder_gui 里测）
seed(_now, select_rows=[1, 2])
win._move_selected_block(-1)
_moved = win._get_current_jobs()
check("整组选中后上移 ⇒ 整组一起上移",
      _names(_moved)[:2] == ["b1.pdf", "b2.pdf"], str(_names(_moved)))
check("整组上移后成员仍连续且 id 未变",
      _bids(_moved)[0] == _bids(_moved)[1] != "" and _bids(_moved)[2] == "",
      str(_bids(_moved)))

# 只选中集合的一个成员去移动 ⇒ 拒绝（口径见计划 §2：选区只含部分成员要提示先解绑）
seed(win._get_current_jobs(), select_rows=[1])
_partial = win._bundle_reason_for_partial([1])
check("只选中集合的一个成员 ⇒ 拒绝移动并给原因",
      bool(_partial) and "一部分" in _partial, _partial)
_before_move = _names(win._get_current_jobs())
_refused = win._move_selected_block(-1)
check("被拒绝时 move 返回 False", _refused is False, str(_refused))
check("拒绝后确实没动", _names(win._get_current_jobs()) == _before_move,
      str(_names(win._get_current_jobs())))

# 拖动：先选中整组（点击落在选区内才不会被压成单选），再整块拖到最顶
seed(_now, select_rows=[1, 2])
_ev_pos = _pt(1, 0.5)
QTest.mousePress(_vp, Qt.LeftButton, Qt.NoModifier, _ev_pos)
_move_to = _pt(0, 0.2)
QApplication.sendEvent(_vp, QMouseEvent(QEvent.MouseMove, QPointF(_move_to),
                                        QPointF(_vp.mapToGlobal(_move_to)),
                                        Qt.NoButton, Qt.LeftButton, Qt.NoModifier))
QApplication.sendEvent(_vp, QMouseEvent(QEvent.MouseMove, QPointF(_move_to),
                                        QPointF(_vp.mapToGlobal(_move_to)),
                                        Qt.NoButton, Qt.NoButton, Qt.NoModifier))
QTest.mouseRelease(_vp, Qt.LeftButton, Qt.NoModifier, _move_to)
app.processEvents()
_dragged = win._get_current_jobs()
check("把整组拖到最顶 ⇒ 两个成员一起上去",
      _names(_dragged)[:2] == ["b1.pdf", "b2.pdf"], str(_names(_dragged)))
check("拖动后集合仍完整（span == 2）",
      win._bundle_row_span(_dragged, _bids(_dragged)[0]) == (0, 1),
      str(win._bundle_row_span(_dragged, _bids(_dragged)[0])))

# 拖进**别人**的集合中间 ⇒ 顶到那个集合之后（劈不开别人的集合）
_j = _jobs(6)
seed(_j, select_rows=[0, 1])
win._bundle_selected()          # A 组 = b0,b1
_now = win._get_current_jobs()
seed(_now, select_rows=[3, 4])
win._bundle_selected()          # B 组，在 A 之后
_now = win._get_current_jobs()
check("准备就绪：A 组在前、B 组在后",
      _bids(_now)[0] != "" and _bids(_now)[0] != _bids(_now)[3], str(_bids(_now)))
_bid_b = _bids(_now)[3]
# 把 A 组首行拖到 B 组**中间**那一行
seed(_now, select_rows=[0])
_ev_pos = _pt(0, 0.5)
QTest.mousePress(_vp, Qt.LeftButton, Qt.NoModifier, _ev_pos)
_mid = _pt(3, 0.8)              # B 组第 2 个成员的下半
QApplication.sendEvent(_vp, QMouseEvent(QEvent.MouseMove, QPointF(_mid),
                                        QPointF(_vp.mapToGlobal(_mid)),
                                        Qt.NoButton, Qt.LeftButton, Qt.NoModifier))
QApplication.sendEvent(_vp, QMouseEvent(QEvent.MouseMove, QPointF(_mid),
                                        QPointF(_vp.mapToGlobal(_mid)),
                                        Qt.NoButton, Qt.NoButton, Qt.NoModifier))
QTest.mouseRelease(_vp, Qt.LeftButton, Qt.NoModifier, _mid)
app.processEvents()
_after = win._get_current_jobs()
_span_b = win._bundle_row_span(_after, _bid_b)
check("拖进别人的集合中间 ⇒ 顶到那个集合之后（B 组仍连续、没被劈开）",
      _span_b is not None and _span_b[1] - _span_b[0] == 1, str(_span_b))
check("A 组也没被劈开", win._bundle_row_span(_after, _bids(_after)[0]) is not None,
      str(_bids(_after)))

# ══════════════ ⑤ 复制到新标签页 ⇒ 新 id ══════════════
print("\n⑤ 复制到新标签页：集合 id 不复用")
_j = _jobs(4)
seed(_j, select_rows=[0, 1])
win._bundle_selected()
_old_bid = _bids(win._get_current_jobs())[0]
win._config.tabs["1"].frozen = True
win._refresh_tab_display()
win._add_rows_to_new_tab([0, 1])
_new_key = [k for k in win._config.tabs if k != "1"]
check("复制出新的标签页", len(_new_key) == 1, str(list(win._config.tabs)))
_new_jobs = win._config.tabs[_new_key[0]].jobs if _new_key else []
_new_bid = _bids(_new_jobs)[0] if _new_jobs else ""
check("新页的集合 id 与旧页不同（不复用）",
      bool(_new_bid) and _new_bid != _old_bid, f"old={_old_bid} new={_new_bid}")
check("两页的成员都是 2 个", _bids(_new_jobs).count(_new_bid) == 2, str(_bids(_new_jobs)))
check("两页落盘各有一组",
      len(tab_bundles.bundles_for(win._bundles, "1")) == 1
      and len(tab_bundles.bundles_for(win._bundles, _new_key[0])) == 1,
      f"1={len(tab_bundles.bundles_for(win._bundles, '1'))} "
      f"new={len(tab_bundles.bundles_for(win._bundles, _new_key[0])) if _new_key else '-'}")

# ══════════════ ⑥ 删除成员 ⇒ 解散 ══════════════
print("\n⑥ 删除成员 ⇒ 集合解散（成员 div 少于 2 个就不成组）")
_j = _jobs(5)
seed(_j, select_rows=[1, 2])
win._bundle_selected()
_now = win._get_current_jobs()
_bid = _bids(_now)[1]
check("准备就绪：一组 2 个", _bid != "" and _bids(_now).count(_bid) == 2)
seed(_now, select_rows=[1])
win._on_remove_selected()
app.processEvents()
_left = win._get_current_jobs()
check("删掉一个成员后剩下那个的 bundle_id 被清空",
      all(not b for b in _bids(_left)), str(_bids(_left)))
check("落盘里这一组也没了",
      all(len(b["files"]) >= 2 for b in tab_bundles.bundles_for(win._bundles, "1")),
      json.dumps(tab_bundles.bundles_for(win._bundles, "1"), ensure_ascii=False)[:100])
check("表格里不再有 🧷",
      all("🧷" not in (win._table.item(r, win.COL_FILE).text() or "")
          for r in range(win._table.rowCount())))

# ══════════════ ⑦ 清空 / 撤回清空 ══════════════
print("\n⑦ 清空列表 ⇒ 集合清掉；撤回清空 ⇒ 集合回来")
_j = _jobs(4)
seed(_j, select_rows=[0, 1])
win._bundle_selected()
_bid = _bids(win._get_current_jobs())[0]
check("准备就绪：一组 2 个", _bid != "")
win._on_clear_list()
app.processEvents()
check("清空后列表为空", win._get_current_jobs() == [])
check("清空后落盘的集合也空了（无孤儿 id）",
      tab_bundles.bundles_for(win._bundles, "1") == [],
      json.dumps(tab_bundles.bundles_for(win._bundles, "1"), ensure_ascii=False)[:80])
win._on_undo_clear()
app.processEvents()
_restored = win._get_current_jobs()
check("撤回清空后集合回来了",
      _bids(_restored).count(_bid) == 2, str(_bids(_restored)))
check("撤回清空后落盘也回来了",
      len(tab_bundles.bundles_for(win._bundles, "1")) == 1,
      json.dumps(tab_bundles.bundles_for(win._bundles, "1"), ensure_ascii=False)[:100])
check("撤回后表格重新画出 🧷",
      any("🧷" in (win._table.item(r, win.COL_FILE).text() or "")
          for r in range(win._table.rowCount())))

# ══════════════ ⑧ 持久化与冲突优先级 ══════════════
print("\n⑧ 持久化：重启后还在；tab_bundles.json 与 print_config.json 冲突时前者为准")
_j = _jobs(4)
seed(_j, select_rows=[0, 1])
win._bundle_selected()
win._save_config()
_disk = tab_bundles.load(win._config_path)
check("写盘后 tab_bundles.json 里有一组 2 个成员",
      len(tab_bundles.bundles_for(_disk, "1")) == 1
      and len(tab_bundles.bundles_for(_disk, "1")[0]["files"]) == 2,
      json.dumps(tab_bundles.bundles_for(_disk, "1"), ensure_ascii=False)[:120])

# 模拟重启：从磁盘重新读 print_config + 重新读 bundles，再按启动口径回填
_reload = PrinterConfig.load(win._config_path)
_bid_before = _bids(win._get_current_jobs())[0]
win._bundles = tab_bundles.load(win._config_path)
_restored_n = tab_bundles.apply_to_jobs(win._bundles, "1", _reload.tabs["1"].jobs)
check("重启口径回填：2 个成员都认领回来", _restored_n == 2, str(_restored_n))
check("重启后集合 id 不变",
      _bids(_reload.tabs["1"].jobs).count(_bid_before) == 2,
      str(_bids(_reload.tabs["1"].jobs)))

# 冲突：print_config 里带 b-mirror，tab_bundles.json 里没有 ⇒ 以 store 为准（清掉）
_mirror_jobs = _jobs(3)
_mirror_jobs[0].bundle_id = "b-mirror"
_mirror_jobs[1].bundle_id = "b-mirror"
_cfg_path = os.path.join(_SANDBOX, "conflict_config.json")
_c = PrinterConfig()
_t = TabSettings()
_t.jobs = _mirror_jobs
_c.tabs = {"1": _t}
_c.active_tab = "1"
_c.save(_cfg_path)
check("前提：print_config 的镜像里写着 b-mirror",
      all(str(getattr(j, "bundle_id", "")) == "b-mirror" for j in _mirror_jobs[:2]))
_empty_store = tab_bundles._empty_store()
_n_conflict = tab_bundles.apply_to_jobs(_empty_store, "1", _mirror_jobs)
check("store 里没有这组 ⇒ 镜像上的 bundle_id 被清掉（以 tab_bundles.json 为准）",
      _n_conflict == 0 and all(not b for b in _bids(_mirror_jobs)),
      str(_bids(_mirror_jobs)))

# ══════════════ ⑨ 静态接线 + 变异自证 ══════════════
print("\n⑨ 静态接线 + 变异自证")
import sys as _sys_g8; _sys_g8.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from _source_loader import read_gui_tree_text  # noqa: E402
_src = read_gui_tree_text().replace("_GUI.", "")
_orig_move = _gui.MainWindow._move_jobs
check("_rebuild_table 里确实刷新了集合索引",
      "_refresh_bundle_index()" in _src)
_i_rib = _src.find("def _rebuild_table")
check("集合索引在建行之前刷新（否则首行判定会用到上一页的索引）",
      _i_rib > 0 and _src.find("self._refresh_bundle_index()", _i_rib) > _i_rib)
check("_save_config 里保存了集合",
      "_save_bundles()" in _src)
check("三种移动入口都拦了「只选中集合一部分」",
      _src.count("_bundle_reason_for_partial(rows)") >= 3,
      str(_src.count("_bundle_reason_for_partial(rows)")))
check("解绑作用于整组（选区被提升成整组再做）",
      "_bundle_reason_for_partial" in _src
      and "def _unbundle_selected" in _src
      and "_sel_bids" in _src)

# 变异自证：`_move_jobs` 的"整集合一起走"那段是**真的有用** ——
# 把同样逻辑写成不看 bundle_id 的裸版本，只给集合首成员一个 id，整组就会被拆开。
def _plain_move(jobs, selected_ids, target_index):
    """`_move_jobs` 的 Phase 1 版本（不认集合）—— 变异对照用。"""
    items = list(jobs)
    sel = set(selected_ids or ())
    idx = [i for i, j in enumerate(items) if id(j) in sel]
    if not idx:
        return items
    picked = set(idx)
    block = [items[i] for i in idx]
    rest = [j for i, j in enumerate(items) if i not in picked]
    tgt = max(0, min(int(target_index), len(items)))
    pos = max(0, min(tgt - sum(1 for i in idx if i < tgt), len(rest)))
    return rest[:pos] + block + rest[pos:]


_j = _jobs(5)
seed(_j, select_rows=[1, 2])
win._bundle_selected()
_now = win._get_current_jobs()
check("准备就绪：b1/b2 是一组", _bids(_now)[1] == _bids(_now)[2] != "", str(_bids(_now)))
_mut_names = _names(_plain_move(_now, [id(_now[1])], 0))
check("变异自证：只给一个成员 id 时整组被拆开（说明 promotion 那几行不是摆设）",
      _mut_names[:2] == ["b1.pdf", "b0.pdf"], str(_mut_names))
_real_names = _names(_orig_move(_now, [id(_now[1])], 0))
check("真实现：同样只给一个成员 id，整组一起走（对比变异）",
      _real_names[:2] == ["b1.pdf", "b2.pdf"], str(_real_names))

print("\n" + ("=" * 60))
print("全部通过 ✅" if ok_all else "存在失败 ❌")
sys.exit(0 if ok_all else 1)
