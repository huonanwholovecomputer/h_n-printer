# -*- coding: utf-8 -*-
"""验收脚本 · 禁用/无数据只读标签的置灰样式（offscreen，含深浅两套 QSS 实拍取色）

覆盖范围：
1. 优先级为「低」（或加价为 0）时，`_urgency_price_label` 显示 `0.00 元` 且 `isEnabled() == False`；
   切到非「低」且加价 > 0 时恢复可用与真实价格。
2. 首页选「否」时，`_cover_page_price_label` 显示 `0.00 元` 且 `isEnabled() == False`；
   选「是」时恢复可用与当前标签页首页价；直接调 `_update_price_labels()` 不得把「否」覆盖回原价。
3. 「首次添加 / 打印发起」无值（`—`）时 `isEnabled() == False`（并保留 `WA_AlwaysShowToolTips`）；
   写入时间戳后恢复可用，清空/复位后回到置灰。
4. 深色（#6e6e6e / #cccccc）与浅色（#9ca0b0 / #4c4f69）两套 QSS 下实际渲染像素颜色确实随态切换。

    python other/tests/verify_disabled_label_styles.py     # exit 0 = 全绿
"""
import io
import os
import sys
import tempfile

sys.stdout = io.TextIOWrapper(sys.stdout.buffer, encoding="utf-8", errors="replace",
                              line_buffering=True)

REPO = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
LOCAL_TOOL = os.path.join(REPO, "local_print_tool")

os.environ["APPDATA"] = tempfile.mkdtemp(prefix="hn_disabled_lbl_")
os.environ.setdefault("QT_QPA_PLATFORM", "offscreen")
sys.path.insert(0, LOCAL_TOOL)
os.chdir(LOCAL_TOOL)

from PySide6.QtCore import Qt  # noqa: E402
from PySide6.QtWidgets import QApplication  # noqa: E402

app = QApplication.instance() or QApplication([])

import converter  # noqa: E402
import paths  # noqa: E402

converter.get_available_engines = lambda: {"word": True, "wps": True, "libreoffice": True}

from gui import MainWindow  # noqa: E402

ok_all = True


def check(name, cond, extra=""):
    global ok_all
    if not cond:
        ok_all = False
        print(f"❌ {name}" + (f"  [{extra}]" if extra else ""))
    else:
        print(f"✅ {name}")


def sample_fg(widget) -> str:
    img = widget.grab().toImage()
    bg = img.pixelColor(0, 0)
    best = bg
    best_d = -1
    for y in range(img.height()):
        for x in range(img.width()):
            c = img.pixelColor(x, y)
            d = abs(c.red() - bg.red()) + abs(c.green() - bg.green()) + abs(c.blue() - bg.blue())
            if d > best_d:
                best_d = d
                best = c
    return best.name()


# 各主题下预期颜色（深色：暗灰禁用 / 浅灰正文 / 时间标签次级灰；
# 浅色：中性锌灰板 — 禁用 #9ca3af / 标题 #18181b / 次级值 #3f3f46 / 时间标签 #6b7280）
THEMES = (
    ("dark", "#6e6e6e", {
        "delivery_label": "#cccccc",
        "delivery_combo": "#cccccc",
        "delivery_pct": "#cccccc",
        "urgency": "#cccccc",
        "cover": "#cccccc",
        "first": "#9d9d9d",
        "started": "#9d9d9d",
    }),
    ("light", "#9ca3af", {
        "delivery_label": "#18181b",
        "delivery_combo": "#18181b",
        "delivery_pct": "#3f3f46",
        "urgency": "#3f3f46",
        "cover": "#3f3f46",
        "first": "#6b7280",
        "started": "#6b7280",
    }),
)

for mode, disabled_hex, enabled_map in THEMES:
    print(f"\n=== 主题：{mode} ===")
    with open(os.path.join(LOCAL_TOOL, f"styles_{mode}.qss"), encoding="utf-8") as f:
        app.setStyleSheet(f.read())

    win = MainWindow(config_path=paths.config_path())
    tab = win._config.tabs[win._current_tab]
    tab.frozen = False
    tab.delivery_enabled = False
    tab.urgency = "低"
    tab.cover_page = False
    tab.cover_page_price = 0.10
    tab.first_added_at = ""
    tab.started_at = ""
    win._refresh_tab_display()
    win.show()
    app.processEvents()

    check("派送=否 ⇒ 地点标签/下拉/百分比整体禁用",
          not win._delivery_location_label.isEnabled()
          and not win._delivery_location_combo.isEnabled()
          and not win._delivery_percent_label.isEnabled())
    check("优先级=低 ⇒ 0.00 元且禁用",
          win._urgency_price_label.text() == "0.00 元" and not win._urgency_price_label.isEnabled(),
          f"{win._urgency_price_label.text()} / {win._urgency_price_label.isEnabled()}")
    check("首页=否 ⇒ 0.00 元且禁用",
          win._cover_page_price_label.text() == "0.00 元" and not win._cover_page_price_label.isEnabled(),
          f"{win._cover_page_price_label.text()} / {win._cover_page_price_label.isEnabled()}")
    check("首次添加/打印发起无数据 ⇒ 禁用且保留 tooltip 属性",
          not win._tab_created_label.isEnabled()
          and not win._tab_started_label.isEnabled()
          and win._tab_created_label.testAttribute(Qt.WA_AlwaysShowToolTips)
          and win._tab_started_label.testAttribute(Qt.WA_AlwaysShowToolTips))

    fg_disabled = {
        "delivery_label": sample_fg(win._delivery_location_label),
        "delivery_combo": sample_fg(win._delivery_location_combo),
        "delivery_pct": sample_fg(win._delivery_percent_label),
        "urgency": sample_fg(win._urgency_price_label),
        "cover": sample_fg(win._cover_page_price_label),
        "first": sample_fg(win._tab_created_label),
        "started": sample_fg(win._tab_started_label),
    }
    check(f"禁用/无数据实拍颜色全为 {disabled_hex}",
          all(v == disabled_hex for v in fg_disabled.values()),
          str(fg_disabled))

    # 切到可用状态
    win._delivery_onoff_combo.setCurrentIndex(1)
    win._cover_page_onoff_combo.setCurrentIndex(1)
    idx_hi = win._urgency_combo.findText("高")
    win._urgency_combo.setCurrentIndex(idx_hi)
    win._mark_tab_first_added(win._current_tab)
    win._mark_print_started(win._current_tab)
    win._refresh_tab_display()
    app.processEvents()

    check("派送=是 ⇒ 地点标签/下拉/百分比整体启用",
          win._delivery_location_label.isEnabled()
          and win._delivery_location_combo.isEnabled()
          and win._delivery_percent_label.isEnabled())
    check("优先级=高 ⇒ 启用且显示真实加价",
          win._urgency_price_label.isEnabled() and win._urgency_price_label.text() != "0.00 元",
          win._urgency_price_label.text())
    check("首页=是 ⇒ 启用且显示 0.10 元",
          win._cover_page_price_label.isEnabled() and win._cover_page_price_label.text() == "0.10 元",
          win._cover_page_price_label.text())
    check("首次添加/打印发起有数据 ⇒ 启用",
          win._tab_created_label.isEnabled() and win._tab_started_label.isEnabled())

    fg_enabled = {
        "delivery_label": sample_fg(win._delivery_location_label),
        "delivery_combo": sample_fg(win._delivery_location_combo),
        "delivery_pct": sample_fg(win._delivery_percent_label),
        "urgency": sample_fg(win._urgency_price_label),
        "cover": sample_fg(win._cover_page_price_label),
        "first": sample_fg(win._tab_created_label),
        "started": sample_fg(win._tab_started_label),
    }
    check("启用/有数据实拍颜色均符合该主题启用态且与禁用态区分",
          all(fg_enabled[k] == enabled_map[k] and fg_enabled[k] != disabled_hex for k in fg_enabled),
          f"got={fg_enabled} want={enabled_map}")

    # 切回禁用状态 + 直接调 _update_price_labels() 防回归
    win._delivery_onoff_combo.setCurrentIndex(0)
    win._cover_page_onoff_combo.setCurrentIndex(0)
    win._urgency_combo.setCurrentText("低")
    win._reset_tab_order_times(win._current_tab)
    win._refresh_tab_display()
    win._update_price_labels()
    app.processEvents()

    check("切回派送=否 ⇒ 地点标签/下拉/百分比整体再次禁用",
          not win._delivery_location_label.isEnabled()
          and not win._delivery_location_combo.isEnabled()
          and not win._delivery_percent_label.isEnabled())
    check("切回禁用并调 _update_price_labels 后，首页仍为 0.00 元且禁用",
          win._cover_page_price_label.text() == "0.00 元"
          and not win._cover_page_price_label.isEnabled(),
          f"{win._cover_page_price_label.text()} / {win._cover_page_price_label.isEnabled()}")
    check("切回禁用并调 _update_price_labels 后，优先级仍为 0.00 元且禁用",
          win._urgency_price_label.text() == "0.00 元"
          and not win._urgency_price_label.isEnabled(),
          f"{win._urgency_price_label.text()} / {win._urgency_price_label.isEnabled()}")
    check("复位时间后两个时间标签回到禁用",
          not win._tab_created_label.isEnabled() and not win._tab_started_label.isEnabled())

    win._cloud_client = None
    win.close()

print("\n" + "=" * 60)
print("禁用/无数据只读标签样式验收:", "全部通过 ✅" if ok_all else "存在失败 ❌")
sys.exit(0 if ok_all else 1)
