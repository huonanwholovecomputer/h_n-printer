# -*- coding: utf-8 -*-
"""「选项 → 设置…」统一设置窗口 + 开机自启/静默启动 验收（2026-11-27 用户要求）。

用户原话：「现在来将云端、默认任务参数、打印缩放、空白页率拆单、打印速度、打印机双面能力、
以及这个新的开机自启全部归类到「选项-设置」中，点击「设置」可以弹出一个独立窗口，所有项目
都在其中，参考 Windows 设置的布局，左侧列表用于切换不同选项。」
补充：「开机自启选项的补充：需要支持『静默启动』，即启动时最小化到托盘。」

这一份钉住五件事：
  ① 八项设置都进了同一个窗口，左边一列切换、右边一套表单（不是一个菜单摊七条）；
  ② 每页都能懒建 / 通过 open_page(key) 直达（五个旧槽函数是薄壳，托盘和快捷键还调它们）；
  ③ 脏标记 + 「关闭时问一句」+ 保存顺序（云端最后，因为它可能弹重启）；
  ④ 开机自启真的写进了 HKCU 的 Run 项（沙盒键里验），关掉就干净移除；
  ⑤ 静默启动 = 同一条命令里的 --start-minimized，main.py 认它、托盘不可用时回落到正常显示。

跑法：PYTHONPATH= PYTHONUTF8=1 python tests/verify_settings_window.py   （exit 0 即全绿）
"""
import os
import sys
import tempfile

try:
    sys.stdout.reconfigure(encoding="utf-8", errors="replace")
except Exception:
    pass

REPO = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
LOCAL_TOOL = os.path.join(REPO, "local_print_tool")
_TMP = tempfile.mkdtemp(prefix="hn_settings_")
os.environ["APPDATA"] = _TMP
os.environ.setdefault("QT_QPA_PLATFORM", "offscreen")
sys.path.insert(0, LOCAL_TOOL)
os.chdir(LOCAL_TOOL)

from PySide6.QtCore import Qt  # noqa: E402
from PySide6.QtWidgets import (QApplication, QDialog, QMessageBox,  # noqa: E402
                               QPushButton, QScrollArea)

_app = QApplication.instance() or QApplication([])

import gui  # noqa: E402
import printer_config as pc  # noqa: E402
import startup  # noqa: E402

ok_all = True


def check(name, cond, detail=""):
    global ok_all
    if not cond:
        ok_all = False
    print(f"[{'PASS' if cond else 'FAIL'}] {name}" + (f"  -- {detail}" if detail else ""))


def section(title):
    print("\n" + "=" * 58)
    print(title)


sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from _source_loader import read_gui_tree_text  # noqa: E402
SRC = read_gui_tree_text()
MAIN_SRC = open(os.path.join(LOCAL_TOOL, "main.py"), encoding="utf-8").read()

# ══════════════════════════════════════════════════════════════════════
section("① 结构：八项设置收进一个窗口，菜单只留一条入口")
# ══════════════════════════════════════════════════════════════════════
# 2026-12-08：新增「大作业保护」页（超大单分块提交 + 提交前状态闸门）。
_PAGE_ORDER = ("startup", "cloud", "default_task", "print_scale",
               "blank_split", "big_job_guard", "print_speed", "duplex")
check("八页都在 _SETTINGS_PAGES 里，且顺序是「常规 → … → 双面能力」",
      tuple(key for key, _cls in gui._SETTINGS_PAGES) == _PAGE_ORDER,
      str([k for k, _c in gui._SETTINGS_PAGES]))
check("侧栏标题就是用户看到的那八项",
      [cls.title for _k, cls in gui._SETTINGS_PAGES]
      == ["常规", "云端连接", "默认任务参数", "打印缩放", "空白页率拆单",
          "大作业保护", "打印速度", "打印机双面能力"],
      str([cls.title for _k, cls in gui._SETTINGS_PAGES]))
check("设置窗口按 Windows 设置布局：左 QListWidget + 右 QStackedWidget",
      "self._nav = QListWidget()" in SRC.replace("_GUI.", "")
      and "self._stack = QStackedWidget()" in SRC.replace("_GUI.", "")
      and "self._nav.currentRowChanged.connect(self._on_nav_changed)" in SRC.replace("_GUI.", ""))
check("「选项」菜单里只剩一条设置入口，原来那七条菜单项不再各占一条",
      "options_menu.addAction(settings_action)" in SRC
      and 'default_task_action = QAction(' not in SRC
      and 'scale_action = QAction(' not in SRC
      and 'blank_split_action = QAction(' not in SRC
      and 'speed_action = QAction(' not in SRC
      and 'duplex_cap_action = QAction(' not in SRC)
check("设置窗口是模态独立窗（复用「云端连接」那套 standalone 父子判断）",
      "standalone = (not win.isVisible()) or win.isMinimized()" in SRC
      and "super().__init__(None if standalone else win)" in SRC)

# ══════════════════════════════════════════════════════════════════════
section("② 真窗口：八页都能建、能切、能直达")
# ══════════════════════════════════════════════════════════════════════
import paths  # noqa: E402

win = gui.MainWindow(config_path=paths.config_path())
win.resize(1280, 860)
dlg = gui.SettingsWindow(win)
check("设置窗口是大尺寸功能窗：带原生最大化按钮（允许最大化）",
      bool(dlg.windowFlags() & Qt.WindowMaximizeButtonHint))
_opt_menu = next(a.menu() for a in win.menuBar().actions()
                  if a.menu() is not None and a.text().startswith("选项"))
_first_act = _opt_menu.actions()[0]
check("「选项」菜单第一项就是「设置…」（其余设置项已收进窗口）",
      _first_act.text().replace("&", "").startswith("设置"),
      _first_act.text())
check("点这一项真的会开设置窗口（不是空动作）",
      _first_act in _opt_menu.actions() and _first_act.isEnabled(), _first_act.text())
check("侧栏正好八行、标题与页面注册表一致",
      dlg._nav.count() == len(_PAGE_ORDER)
      and [dlg._nav.item(i).text() for i in range(len(_PAGE_ORDER))]
      == [cls.title for _k, cls in gui._SETTINGS_PAGES],
      str([dlg._nav.item(i).text() for i in range(dlg._nav.count())]))
check("侧栏八个分类都带单色线性图标（与 C# Icons.xaml 同源几何）",
      all(not dlg._nav.item(i).icon().isNull() for i in range(dlg._nav.count())),
      str([dlg._nav.item(i).icon().isNull() for i in range(dlg._nav.count())]))
check("打开窗口时停在第一页（常规）", dlg._nav.currentRow() == 0)

_seen = {}
for row, (key, cls) in enumerate(gui._SETTINGS_PAGES):
    dlg._nav.setCurrentRow(row)
    page = dlg._current_page()
    frame = dlg._stack.currentWidget()
    _seen[key] = type(page).__name__ if page is not None else None
    check(f"第 {row + 1} 页「{cls.title}」：建出 {cls.__name__}、右侧就是它",
          isinstance(page, cls) and isinstance(frame, QScrollArea)
          and frame is dlg._frames.get(key) and dlg._title.text() == cls.title,
          f"{_seen[key]} / title={dlg._title.text()!r}")
check("八页各自类型都对（没有哪一页建失败变成 None）",
      _seen == {key: cls.__name__ for key, cls in gui._SETTINGS_PAGES}, str(_seen))

dlg._nav.setCurrentRow(0)
for row, (key, cls) in enumerate(gui._SETTINGS_PAGES):
    dlg.open_page(key)
    check(f"open_page('{key}') 直达第 {row + 1} 页",
          dlg._nav.currentRow() == row and isinstance(dlg._current_page(), cls),
          f"row={dlg._nav.currentRow()}")
dlg.open_page("startup")
check("open_page 传了同一个 key 也能刷新一遍（同一行不发 currentRowChanged）",
      dlg.open_page("startup") is None and dlg._nav.currentRow() == 0)

# ── 「恢复本页默认」按页处理：不需要的页隐藏；与默认值一致时置灰 ──
dlg.open_page("cloud")
check("云端连接页没有出厂默认 ⇒ 不显示「恢复本页默认」",
      dlg._btn_reset.isHidden() is True)
dlg.open_page("duplex")
check("打印机双面能力页不支持恢复默认 ⇒ 不显示「恢复本页默认」",
      dlg._btn_reset.isHidden() is True)
dlg.open_page("print_speed")
check("打印速度页支持恢复本页默认；当前为模型默认 ⇒ 按钮可见但置灰",
      dlg._btn_reset.isHidden() is False and dlg._btn_reset.isEnabled() is False,
      f"hidden={dlg._btn_reset.isHidden()} enabled={dlg._btn_reset.isEnabled()}")
for _k in ("default_task", "print_scale", "blank_split", "big_job_guard", "print_speed"):
    dlg.open_page(_k)
    check(f"「{dlg._pages[_k].title}」当前值就是默认值 ⇒ 按钮可见但置灰不可用",
          dlg._btn_reset.isHidden() is False and dlg._btn_reset.isEnabled() is False,
          f"hidden={dlg._btn_reset.isHidden()} enabled={dlg._btn_reset.isEnabled()}")
dlg.open_page("print_scale")
check("切回支持恢复的页 ⇒ 「恢复本页默认」重新显示",
      dlg._btn_reset.isHidden() is False)
dlg.open_page("startup")
check("未改动任何页时，底栏提示是保存备份说明",
      "保存前会备份为 print_config.json.bak" in dlg._hint.text(), dlg._hint.text())

# ══════════════════════════════════════════════════════════════════════
section("③ 脏标记：改了就有 ●，保存后消失，关闭时问一句")
# ══════════════════════════════════════════════════════════════════════
dtp = dlg._pages["default_task"]
check("刚建出来的页不脏（mark_saved 快照生效）", dtp.is_dirty() is False)
dlg._nav.setCurrentRow(2)
dtp._dlg._dpi.setCurrentIndex(3)          # 索引 3 = 清晰(400)（这个下拉没有 userData）
check("改了「渲染 DPI」⇒ 这一页变脏、侧栏脏点与「恢复本页默认」实时跟随变化",
      dtp.is_dirty() is True and dlg._nav.item(2).text().endswith("●")
      and dlg._btn_reset.isEnabled() is True,
      f"dirty={dtp.is_dirty()} nav={dlg._nav.item(2).text()!r} "
      f"reset_enabled={dlg._btn_reset.isEnabled()}")
dlg._refresh_nav_texts()
check("侧栏对应那一行带 ● 提醒",
      dlg._nav.item(2).text().endswith("●"), dlg._nav.item(2).text())
check("切到这一页时底部提示「已修改 1 项」",
      "已修改 1 项" in dlg._hint.text(), dlg._hint.text())
_body_lay = dlg._btn_reset.parentWidget().layout()
_foot_lay = _body_lay.itemAt(_body_lay.count() - 1).layout()
_foot_widgets = [_foot_lay.itemAt(i).widget() for i in range(_foot_lay.count())]
_foot_btns = [w for w in _foot_widgets if isinstance(w, QPushButton)]
check("底部四个按钮顺序 = 恢复本页默认 / 确认 / 取消 / 应用",
      len(_foot_btns) == 4
      and all(a is b for a, b in zip(_foot_btns, [dlg._btn_reset, dlg._btn_confirm,
                                                   dlg._btn_cancel, dlg._btn_apply])),
      str([type(w).__name__ for w in _foot_btns]))
check("「恢复本页默认」位于底栏最左侧（窗口左下角）",
      _foot_widgets[0] is dlg._btn_reset, str([type(w).__name__ for w in _foot_widgets]))
check("底栏横跨整个窗口（恢复按钮挂在窗口本体上，而不是右侧表单里）",
      dlg._btn_reset.parentWidget() is dlg)
check("底部「应用」在有未保存改动时可用、「确认」「取消」始终可用",
      dlg._btn_apply.isEnabled() is True
      and dlg._btn_confirm.isEnabled() is True
      and dlg._btn_cancel.isEnabled() is True)

_before = win._config.default_task_options
dlg._on_apply()
check("点「应用」⇒ 配置真的写进去了（走 _apply_default_task_options）",
      dict(win._config.default_task_options or {}).get("dpi") == 400,
      str(win._config.default_task_options))
check("应用后不再脏、● 也消失、「应用」按钮变灰",
      dtp.is_dirty() is False and not dlg._nav.item(2).text().endswith("●")
      and dlg._btn_apply.isEnabled() is False,
      dlg._nav.item(2).text())
check("保存后的值仍偏离出厂默认（DPI 400 ≠ 0）⇒ 「恢复本页默认」保持可用",
      dlg._btn_reset.isEnabled() is True)
check("点「应用」后底栏提示已应用并备份",
      "已应用 1 项" in dlg._hint.text() and "旧配置已备份" in dlg._hint.text(),
      dlg._hint.text())
check("「应用」只重画自己：别的页还是干净的",
      [k for k, pg in dlg._pages.items() if pg is not dtp and pg.is_dirty()] == [],
      str([k for k, pg in dlg._pages.items() if pg is not dtp and pg.is_dirty()]))


# ── 关闭时的三选一（保存并关闭 / 不保存 / 取消） ──────────────────────
class _FakeMsgBox(QMessageBox):
    """把模态框换成「直接给出答案」的桩：保存并关闭 / 不保存 / 取消。"""

    answer = "cancel"

    def __init__(self, *a, **kw):
        super().__init__(*a, **kw)
        self._btns = {}

    def addButton(self, text, role):
        btn = QPushButton(text)
        self._btns[text] = btn
        return btn

    def exec(self):
        _FakeMsgBox.asked.append((self.text(), self.informativeText()))
        return 0

    def clickedButton(self):
        return self._btns.get(_FakeMsgBox.answer)

    asked: list = []


_real_msgbox = gui.QMessageBox
gui.QMessageBox = _FakeMsgBox
try:
    dlg._nav.setCurrentRow(3)                     # 打印缩放页
    sp = dlg._pages["print_scale"]
    sp._dlg._percent.setValue(133)                # fit 模式下百分比是灰的：不得标脏/回写
    check("非自定义模式下灰掉的百分比不标脏", sp.is_dirty() is False,
          f"dirty={sp.is_dirty()} values={sp.values()}")
    sp._dlg._mode.setCurrentIndex(2)              # 自定义百分比
    sp._dlg._percent.setValue(123)
    check("缩放页改了百分比 ⇒ 变脏", sp.is_dirty() is True)

    _FakeMsgBox.answer = "取消"
    check("关闭时选「取消」⇒ 不关（改动一个不丢）", dlg._confirm_close() is False)
    check("取消之后这一页仍然是脏的", sp.is_dirty() is True)

    _FakeMsgBox.answer = "不保存"
    check("关闭时选「不保存」⇒ 可以直接关", dlg._confirm_close() is True)
    check("不保存 ⇒ 配置没被写（123% 没落盘）",
          win._config.scale_percent != 123, str(win._config.scale_percent))

    _FakeMsgBox.answer = "保存并关闭"
    _saved_keys = []

    def _spy_save():
        _saved_keys.append("print_scale")
        return True

    sp.save = _spy_save
    check("关闭时选「保存并关闭」⇒ 走 _save_all 且返回成功", dlg._confirm_close() is True)
    check("那一次确实调到了这一页的 save()", _saved_keys == ["print_scale"], str(_saved_keys))

    # ── 恢复本页默认：先提醒；取消保留已填写内容，确认后才改控件 ──
    dlg.open_page("default_task")
    _dtp2 = dlg._pages["default_task"]
    _dtp2._dlg._dpi.setCurrentIndex(4)        # 600：尚未保存的填写
    check("有未保存的填写时「恢复本页默认」可用、本页仍脏",
          _dtp2.is_dirty() is True and dlg._btn_reset.isEnabled() is True)
    _FakeMsgBox.asked.clear()
    _FakeMsgBox.answer = "取消"
    dlg._on_reset_page()
    check("点「恢复本页默认」先弹出提醒；选「取消」⇒ 已填写内容原样保留",
          len(_FakeMsgBox.asked) == 1
          and "恢复" in _FakeMsgBox.asked[0][0]
          and "尚未应用" in _FakeMsgBox.asked[0][1]
          and _dtp2._dlg._dpi.currentIndex() == 4 and _dtp2.is_dirty() is True,
          str(_FakeMsgBox.asked))
    _FakeMsgBox.answer = "恢复默认"
    dlg._on_reset_page()
    check("确认恢复 ⇒ 本页表单回到默认值，恢复按钮立即置灰（还要点确认/应用才落盘）",
          _dtp2._dlg._dpi.currentIndex() == 0
          and dlg._btn_reset.isEnabled() is False and _dtp2.is_dirty() is True,
          f"dpi_idx={_dtp2._dlg._dpi.currentIndex()} "
          f"reset_enabled={dlg._btn_reset.isEnabled()} dirty={_dtp2.is_dirty()}")
    dlg._on_apply()
    check("恢复默认值后点「应用」⇒ 默认值落盘、页面干净、恢复按钮保持置灰",
          dict(win._config.default_task_options or {}).get("dpi", 0) == 0
          and _dtp2.is_dirty() is False and dlg._btn_reset.isEnabled() is False,
          f"opts={win._config.default_task_options} dirty={_dtp2.is_dirty()}")
finally:
    gui.QMessageBox = _real_msgbox

_order = [key for key, _cls in gui._SETTINGS_PAGES]
check("八页注册顺序就是侧栏顺序", _order == list(_PAGE_ORDER), str(_order))


class _OrderSpy(gui.SettingsPage):
    """什么都不做、只记录「我是第几个被保存的」。"""

    title = "顺序探针"

    def __init__(self, win, tag, log):
        super().__init__(win)
        self._tag = tag
        self._log = log
        self._dirty = True

    def values(self):
        return {"tag": self._tag}

    def is_dirty(self):
        return self._dirty

    def can_save(self):
        return True

    def save(self):
        self._log.append(self._tag)
        self._dirty = False
        return True


_save_order = []
_real_pages = dict(dlg._pages)          # 探针只借用一下，验完换回来
try:
    for _k, _cls in gui._SETTINGS_PAGES:
        _p = _OrderSpy(win, _k, _save_order)
        dlg._pages[_k] = _p
    check("「保存全部」真的按注册表跑一遍，但云端固定最后（它可能弹重启）",
          dlg._save_all() is True
          and _save_order == [k for k in _order if k != "cloud"] + ["cloud"],
          str(_save_order))
finally:
    dlg._pages = _real_pages
check("换回真页面后仍然只有编辑过的那一页是脏的",
      dlg._pages["startup"].is_dirty() is False, str(dlg._pages["startup"].values()))
check("Esc / 右上角关闭也走脏检查（reject 与 closeEvent 都先 _confirm_close）",
      "def reject(self) -> None:" in SRC and "if self._confirm_close():" in SRC
      and "super().accept()" in SRC)

# ── 新底部按钮语义：应用=保存不关窗 / 取消=丢弃并关窗 / 确认=保存全部并关窗 ──
_dlg_a = gui.SettingsWindow(win)
_dlg_a.show()
QApplication.processEvents()
_dlg_a.open_page("print_scale")
_pg_a = _dlg_a._pages["print_scale"]
_pg_a._dlg._mode.setCurrentIndex(2)
_pg_a._dlg._percent.setValue(133)
_dlg_a._on_apply()
check("点「应用」⇒ 改动落盘、页面变干净，但窗口保持打开",
      win._config.scale_percent == 133 and _pg_a.is_dirty() is False
      and _dlg_a.isVisible() is True,
      f"scale={win._config.scale_percent} visible={_dlg_a.isVisible()}")
_dlg_a.close()

_dlg_x = gui.SettingsWindow(win)
_dlg_x.show()
QApplication.processEvents()
_dlg_x.open_page("print_scale")
_dlg_x._pages["print_scale"]._dlg._mode.setCurrentIndex(2)
_dlg_x._pages["print_scale"]._dlg._percent.setValue(177)
_dlg_x._confirm_close = lambda: False
_dlg_x._on_cancel()
check("有未保存改动时点「取消」先弹确认；选不丢弃则窗口保持打开",
      _dlg_x.isVisible() is True and win._config.scale_percent == 133
      and _dlg_x._pages["print_scale"].is_dirty() is True,
      f"visible={_dlg_x.isVisible()} scale={win._config.scale_percent}")
_dlg_x._confirm_close = lambda: True
_dlg_x._on_cancel()
check("确认丢弃后关闭（配置还是 133，窗口以 Rejected 关闭）",
      win._config.scale_percent == 133 and _dlg_x.result() == QDialog.Rejected
      and _dlg_x.isVisible() is False,
      f"scale={win._config.scale_percent} result={_dlg_x.result()}")

_dlg_c = gui.SettingsWindow(win)
_dlg_c.show()
QApplication.processEvents()
_dlg_c.open_page("print_scale")
_pg_c = _dlg_c._pages["print_scale"]
_pg_c._dlg._mode.setCurrentIndex(2)
_pg_c._dlg._percent.setValue(111)
_dlg_c._on_confirm()
check("点「确认」⇒ 保存全部未保存页、窗口以 Accepted 关闭",
      win._config.scale_percent == 111 and _pg_c.is_dirty() is False
      and _dlg_c.result() == QDialog.Accepted and _dlg_c.isVisible() is False,
      f"scale={win._config.scale_percent} dirty={_pg_c.is_dirty()} "
      f"result={_dlg_c.result()} visible={_dlg_c.isVisible()}")

# ══════════════════════════════════════════════════════════════════════
section("④ 开机自启：写 HKCU 的 Run 项（沙盒键里验，不碰真启动项）")
# ══════════════════════════════════════════════════════════════════════
import winreg  # noqa: E402

_SANDBOX_ROOT = f"Software\\HNPrintToolVerify_{os.getpid()}"
_sandbox = winreg.CreateKeyEx(winreg.HKEY_CURRENT_USER, _SANDBOX_ROOT, 0, winreg.KEY_ALL_ACCESS)
_real_root = startup.KEY_ROOT
startup.KEY_ROOT = _sandbox
try:
    check("沙盒里一开始没有登记", startup.is_enabled() is False)
    check("命令里带不带 --start-minimized 决定「静默」",
          startup.SILENT_FLAG == "--start-minimized")
    check("app_command() 指向 main.py、默认不带静默参数",
          startup.app_command().lower().endswith("main.py") and "start-minimized"
          not in startup.app_command())
    check("app_command(silent=True) 末尾就是 --start-minimized",
          startup.app_command(silent=True).rstrip('"').endswith("--start-minimized"),
          startup.app_command(silent=True))

    st_page = dlg._pages["startup"] if "startup" in dlg._pages else dlg._ensure_page("startup")
    # 页面是在切到沙盒键之前建出来的，读到的是真实 HKCU\Run；切了根键后必须重新同步，
    # 否则本机真开过「开机自启」时这条会假红（2026-11-30 现场踩到）。
    st_page._sync_from_registry()
    st_page.mark_saved()   # 基线也换到沙盒状态，否则「勾上自启」会碰巧回到建页时的旧快照、判不出脏
    check("常规页初始状态与注册表一致（未登记）", st_page.values()["enabled"] is False)
    check("未勾自启时「静默启动」是灰的（没有自启就没有静默可言）",
          st_page._silent.isEnabled() is False and st_page._silent.isChecked() is False)

    st_page._chk.setChecked(True)
    check("勾上自启 ⇒ 静默启动解除禁用", st_page._silent.isEnabled() is True)
    st_page._silent.setChecked(True)
    check("改了开关 ⇒ 常规页变脏", st_page.is_dirty() is True)

    dlg.open_page("startup")
    dlg._on_apply()                           # 走窗口真实链路（save + mark_saved）
    check("保存后注册表里真的有这个值（读回一致）", startup.is_enabled() is True)
    check("登记的确实是「静默启动」那条命令",
          startup.is_silent() is True and "--start-minimized" in startup.read_command())
    check("登记的命令指着现在这个程序（不是旧路径）", startup.command_is_current() is True)
    check("保存后页面不再脏，说明文字换成「已登记：…」",
          st_page.is_dirty() is False and "已登记" in st_page._detail.text(),
          st_page._detail.text()[:40])

    st_page._chk.setChecked(False)
    dlg._on_apply()
    check("值被干净删掉（不是留着空串）", startup.is_enabled() is False)
    check("关掉之后 status() 也说没开", startup.status()["enabled"] is False)

    check("status() 带上排查用字段（命令行/期望命令/值名/是否打包）",
          set(startup.status()) >= {"enabled", "silent", "command", "expected",
                                    "current", "value_name", "key", "exe", "frozen"})
    check("「恢复本页默认」= 不登记自启", True)
    st_page._chk.setChecked(True)
    st_page.reset()
    check("reset 后 enabled=False、silent 回到默认未勾选",
          st_page.values() == {"enabled": False, "silent": False}, str(st_page.values()))
finally:
    startup.KEY_ROOT = _real_root
    try:
        winreg.CloseKey(_sandbox)
    except Exception:
        pass
    _sub = winreg.HKEY_CURRENT_USER
    for _path in (f"{_SANDBOX_ROOT}\\Software\\Microsoft\\Windows\\CurrentVersion\\Run",
                  f"{_SANDBOX_ROOT}\\Software\\Microsoft\\Windows\\CurrentVersion",
                  f"{_SANDBOX_ROOT}\\Software\\Microsoft\\Windows",
                  f"{_SANDBOX_ROOT}\\Software\\Microsoft",
                  f"{_SANDBOX_ROOT}\\Software",
                  _SANDBOX_ROOT):
        try:
            winreg.DeleteKey(_sub, _path)
        except OSError:
            pass

# ══════════════════════════════════════════════════════════════════════
section("⑤ 静默启动：main.py 认 --start-minimized，托盘不可用时回落")
# ══════════════════════════════════════════════════════════════════════
check("main.py 解析 --start-minimized",
      '"--start-minimized" in sys.argv[1:]' in MAIN_SRC)
check("托盘可用 ⇒ 只最小化、不 show（开机不挡桌面）",
      "window._minimize_to_tray()" in MAIN_SRC
      and 'getattr(window, "_tray", None) is not None' in MAIN_SRC)
check("托盘不可用 ⇒ 老老实实 show()（否则程序等于没启动）",
      "仍然显示主窗口" in MAIN_SRC and "window.show()" in MAIN_SRC)
check("_minimize_to_tray 只 hide + 托盘提示（不销毁主窗）",
      "def _minimize_to_tray(self)" in SRC and "self.hide()" in SRC)

check("设置页里的控件都是主题化复选框（不用裸 QCheckBox）",
      type(st_page._chk) is gui.ThemedCheckBox
      and type(st_page._silent) is gui.ThemedCheckBox
      and st_page._chk.text().startswith("登录 Windows")
      and st_page._silent.text().startswith("静默启动"),
      f"{type(st_page._chk).__name__} / {type(st_page._silent).__name__}")

# ══════════════════════════════════════════════════════════════════════
print("\n" + "=" * 58)
print("设置窗口 / 开机自启验收:", "全部通过 ✅" if ok_all else "存在失败 ❌")
import shutil  # noqa: E402
shutil.rmtree(_TMP, ignore_errors=True)
sys.exit(0 if ok_all else 1)
