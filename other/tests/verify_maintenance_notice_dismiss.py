# -*- coding: utf-8 -*-
"""验收 · 主窗口维护公告横幅右侧关闭按钮与按版本记忆隐藏（offscreen）

需求（2026-12-29）：
  1. 维护公告横幅右侧提供关闭按钮；
  2. 点击关闭后横幅立即消失；
  3. 当前版本（APP_VERSION）重启后不再显示，更新到新版本（APP_VERSION 变化）后自动重新显示；
  4. 老配置无此字段或字段类型损坏时不崩溃、默认显示。

用法：PYTHONUTF8=1 python other/tests/verify_maintenance_notice_dismiss.py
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

_SANDBOX = tempfile.mkdtemp(prefix="hn_notice_dismiss_")
os.environ["APPDATA"] = _SANDBOX
os.environ.setdefault("QT_QPA_PLATFORM", "offscreen")
os.environ["HN_NO_ENGINE_PROBE"] = "1"
sys.path.insert(0, LOCAL_TOOL)
os.chdir(LOCAL_TOOL)

import paths  # noqa: E402
from PySide6.QtWidgets import QApplication  # noqa: E402

app = QApplication.instance() or QApplication([])

import converter as _converter  # noqa: E402
_converter.get_available_engines = lambda: {"word": True, "wps": True, "libreoffice": True}
import gui as _gui  # noqa: E402
import theme_manager as _tm  # noqa: E402
from printer_config import PrinterConfig  # noqa: E402

ok_all = True


def check(name, cond, extra=""):
    global ok_all
    if not cond:
        ok_all = False
        print(f"❌ {name}" + (f"  [{extra}]" if extra else ""))
    else:
        print(f"✅ {name}")


dark_qss = open(os.path.join(LOCAL_TOOL, "styles_dark.qss"), encoding="utf-8").read()
light_qss = open(os.path.join(LOCAL_TOOL, "styles_light.qss"), encoding="utf-8").read()
tm = _tm.ThemeManager(os.path.join(_SANDBOX, "theme_settings.json"))
tm.init(app, dark_qss, light_qss)
tm.set_mode(_tm.MODE_DARK)

cfg_path = paths.config_path()

print("\n=== ① 首次启动：横幅与右侧关闭按钮正常显示 ===")
win1 = _gui.MainWindow(config_path=cfg_path, theme_manager=tm)
win1.resize(1100, 720)
win1.show()
app.processEvents()

check("首次启动横幅容器可见", win1._maintenance_notice_wrap.isVisible())
check("维护公告文案非空且一致", win1._maintenance_notice.text() == _gui.PYTHON_EOL_NOTICE)
check("关闭按钮可见且可用",
      win1._maintenance_notice_close_btn.isVisible()
      and win1._maintenance_notice_close_btn.isEnabled())
check("关闭按钮已设置矢量图标", not win1._maintenance_notice_close_btn.icon().isNull())
check("关闭按钮 tooltip 不含 markdown 星号",
      "*" not in (win1._maintenance_notice_close_btn.toolTip() or ""))

lbl_geo = win1._maintenance_notice.geometry()
btn_geo = win1._maintenance_notice_close_btn.geometry()
bar_geo = win1._maintenance_notice_bar.geometry()
check("关闭按钮位于文案右侧且在横幅内部",
      btn_geo.left() >= lbl_geo.right() - 2
      and btn_geo.right() <= bar_geo.width(),
      f"lbl={lbl_geo} btn={btn_geo} bar={bar_geo}")

# 切浅色主题后图标仍有效
tm.set_mode(_tm.MODE_LIGHT)
app.processEvents()
check("切换浅色主题后关闭按钮图标仍有效", not win1._maintenance_notice_close_btn.icon().isNull())
tm.set_mode(_tm.MODE_DARK)
app.processEvents()

print("\n=== ② 点击关闭按钮：横幅立即消失并落盘当前版本号 ===")
win1._maintenance_notice_close_btn.click()
app.processEvents()

check("点击关闭后横幅立即隐藏",
      not win1._maintenance_notice_wrap.isVisible()
      and win1._maintenance_notice_wrap.isHidden())
check("内存配置记录当前 APP_VERSION",
      win1._config.dismissed_maintenance_notice_version == _gui.APP_VERSION,
      repr(win1._config.dismissed_maintenance_notice_version))

reloaded = PrinterConfig.load(cfg_path)
check("磁盘配置已持久化当前 APP_VERSION",
      reloaded.dismissed_maintenance_notice_version == _gui.APP_VERSION,
      repr(reloaded.dismissed_maintenance_notice_version))
win1.close()
app.processEvents()

print("\n=== ③ 同版本重启：横幅不再显示 ===")
win2 = _gui.MainWindow(config_path=cfg_path, theme_manager=tm)
win2.resize(1100, 720)
win2.show()
app.processEvents()
check("同版本重启后横幅保持隐藏",
      not win2._maintenance_notice_wrap.isVisible()
      and win2._maintenance_notice_wrap.isHidden())
win2.close()
app.processEvents()

print("\n=== ④ 更新到新版本（APP_VERSION 变更）：横幅重新显示 ===")
orig_ver = _gui.APP_VERSION
try:
    _gui.APP_VERSION = f"{orig_ver}-next"
    win3 = _gui.MainWindow(config_path=cfg_path, theme_manager=tm)
    win3.resize(1100, 720)
    win3.show()
    app.processEvents()
    check("升级到新版本后横幅重新显示", win3._maintenance_notice_wrap.isVisible())
    win3._maintenance_notice_close_btn.click()
    app.processEvents()
    check("新版本再次点击关闭后隐藏并覆盖版本号",
          not win3._maintenance_notice_wrap.isVisible()
          and PrinterConfig.load(cfg_path).dismissed_maintenance_notice_version == _gui.APP_VERSION)
    win3.close()
    app.processEvents()
finally:
    _gui.APP_VERSION = orig_ver

print("\n=== ⑤ 缺键 / 坏类型配置容错 ===")
bad_cfg_path = os.path.join(_SANDBOX, "bad_notice_cfg.json")
with open(bad_cfg_path, "w", encoding="utf-8") as f:
    json.dump({"dismissed_maintenance_notice_version": 12345}, f)
bad_cfg = PrinterConfig.load(bad_cfg_path)
check("非字符串版本号容错回落为空串", bad_cfg.dismissed_maintenance_notice_version == "")
win4 = _gui.MainWindow(config_path=bad_cfg_path, theme_manager=tm)
win4.show()
app.processEvents()
check("容错回落后横幅正常显示", win4._maintenance_notice_wrap.isVisible())
win4.close()
app.processEvents()

print("\n" + "=" * 60)
print("维护公告关闭按钮验收: " + ("全部通过 ✅" if ok_all else "存在失败 ❌"))
sys.exit(0 if ok_all else 1)
