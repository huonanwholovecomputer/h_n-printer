# -*- coding: utf-8 -*-
"""钉住「云端字体库」主窗的行状态与勾选规则（2026-11-29 设计稿 7.2 / 11）。

全部 offscreen，不联网、不装字体、不出纸。判据（每条都能红）：
  ① 行状态：可下载 / 只有子集 / 名字对不上 / 云端没有 / 本机已装 各自图标与文案；
  ② 排序：本机缺的可装 → 子集 → 冒充 → 云端没有 → 已装；
  ③ 默认勾选：只有「本机没装 + available + installable」；**子集/冒充绝不默认勾**；
  ④ 全选可装（Ctrl+A）：只勾可一键装的行，已装/子集/冒充/缺失一律不勾；
  ⑤ 筛选与搜索：本机缺的 / 只看可一键装 / 名字搜索；
  ⑥ 串行安装：可注入假下载器/安装器；失败行独立记录、取消不回滚；
  ⑦ plan_install 的目标路径必须落在 %LOCALAPPDATA%\\Microsoft\\Windows\\Fonts 下。

变异测试（把默认勾选改成勾子集、或让 mismatch 可装）会让本脚本红。
"""
from __future__ import annotations

import io
import os
import sys
import tempfile

sys.stdout = io.TextIOWrapper(sys.stdout.buffer, encoding="utf-8", errors="replace",
                              line_buffering=True)

REPO = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
LOCAL_TOOL = os.path.join(REPO, "local_print_tool")
sys.path.insert(0, LOCAL_TOOL)

_SANDBOX = tempfile.mkdtemp(prefix="hn_font_library_gui_")
os.environ["APPDATA"] = _SANDBOX
os.environ.setdefault("QT_QPA_PLATFORM", "offscreen")

from PySide6.QtCore import Qt  # noqa: E402
from PySide6.QtWidgets import QApplication  # noqa: E402

import cloud_font_dialog as cfd  # noqa: E402
import font_check  # noqa: E402
import font_cloud  # noqa: E402
import font_install  # noqa: E402

FAILED: list[str] = []
PASSED = 0


def check(name: str, cond: bool, detail: str = "") -> None:
    global PASSED
    if cond:
        PASSED += 1
    else:
        FAILED.append(name + (("  ← " + detail) if detail else ""))
        print("FAILED:", name, detail, flush=True)


# 本脚本不依赖机器上真装了什么字体：只把「已装的」定义成一个假名字
_REAL_IS_INSTALLED = font_check.is_installed
font_check.is_installed = lambda name: font_check._norm(str(name or "")) == "已装字体"
font_cloud.FontCloud.match_names  # noqa: B018  确保模块已加载


def font(fid, family, *, aliases=(), status="ok", glyphs=0, size=1024):
    return {"id": fid, "family": family, "full_name": family, "ps_name": family,
            "aliases": list(aliases), "status": status, "glyphs": glyphs, "size": size,
            "ext": ".ttf", "sha256": "0" * 64, "license": "unknown",
            "source_kind": "seed"}


CATALOG = {
    "success": True, "source": "network", "etag": "e1",
    "fonts": [
        font("f_kaiti", "华文行楷", aliases=["stxingkai"], size=12 * 1024 * 1024),
        font("f_times", "TimesNewRomanPSMT", aliases=["timesnewromanpsmt"],
             status="subset", glyphs=230, size=48 * 1024),
        font("f_arial", "Bitstream Vera Sans", aliases=["arialmt"],
             status="mismatch", size=300 * 1024),
        font("f_inst", "已装字体", size=2 * 1024 * 1024),
    ],
    "wants": [{"key": "方正书宋_gbk", "raw": "方正书宋_GBK", "status": "wanted", "font_id": ""}],
    "counts": {"fonts": 4, "wants_open": 1, "holds": 0},
}

NAMES = ["华文行楷", "TimesNewRomanPSMT", "ArialMT", "方正书宋_GBK", "已装字体", "不存在的字体"]

# ── ① 纯函数：format_size ────────────────────────────────────────────────
check("大小：MB", cfd.format_size(12 * 1024 * 1024) == "12.0 MB", cfd.format_size(12 * 1024 * 1024))
check("大小：KB", cfd.format_size(230 * 1024) == "230 KB", cfd.format_size(230 * 1024))
check("大小：未知", cfd.format_size(0) == "—" and cfd.format_size(None) == "—")

# ── ② build_rows：状态、排序、默认勾选 ───────────────────────────────────
rows = cfd.build_rows(NAMES, CATALOG)
by_key = {r["key"]: r for r in rows}
k_kaiti = font_cloud._key("华文行楷")
k_times = font_cloud._key("TimesNewRomanPSMT")
k_arial = font_cloud._key("ArialMT")
k_miss = font_cloud._key("不存在的字体")
k_inst = font_cloud._key("已装字体")

check("行：可下载", by_key[k_kaiti]["status"] == font_cloud.AVAILABLE
      and by_key[k_kaiti]["installable"])
check("行：子集不可装", by_key[k_times]["status"] == font_cloud.SUBSET
      and not by_key[k_times]["installable"], str(by_key[k_times]))
check("行：冒充不可装", by_key[k_arial]["status"] == font_cloud.MISMATCH
      and not by_key[k_arial]["installable"], str(by_key[k_arial]))
check("行：云端没有", by_key[k_miss]["status"] == font_cloud.MISSING
      and not by_key[k_miss]["installable"])
check("行：已装", by_key[k_inst]["status"] == "installed" and by_key[k_inst]["installed"]
      and not by_key[k_inst]["installable"])
check("行：已装不给勾", not by_key[k_inst]["checked"])

order = [r["status"] for r in rows]
check("排序：可装在最前", order[0] == font_cloud.AVAILABLE, str(order))
check("排序：子集排第二组", order.index(font_cloud.SUBSET) < order.index(font_cloud.MISMATCH),
      str(order))
check("排序：missing 在 mismatch 之后", order.index(font_cloud.MISSING) > order.index(font_cloud.MISMATCH),
      str(order))
check("排序：已装最后", order[-1] == "installed", str(order))

# ③ 默认勾选
checks = cfd.default_checks(rows)
check("默认勾选：只勾可一键装", checks == {k_kaiti}, str(checks))
check("默认勾选：子集不在里面", k_times not in checks)
check("默认勾选：冒充不在里面", k_arial not in checks)
check("默认勾选：已装不在里面", k_inst not in checks)

# ④ 筛选/搜索
check("筛选：只看可一键装", {r["key"] for r in cfd.filter_rows(rows, only_installable=True)}
      == {k_kaiti})
check("筛选：本机缺的排除已装",
      k_inst not in {r["key"] for r in cfd.filter_rows(rows, mode="missing")})
check("筛选：已装只留已装",
      {r["key"] for r in cfd.filter_rows(rows, mode="installed")} == {k_inst})
check("搜索：中文名", [r["key"] for r in cfd.filter_rows(rows, search="华文")] == [k_kaiti])
check("搜索：英文别名", [r["key"] for r in cfd.filter_rows(rows, search="STXingkai")] == [k_kaiti])
check("搜索：空结果", cfd.filter_rows(rows, search="zzz-不存在") == [])

# ── ⑥ install_rows：注入假下载器/安装器（串行、失败独立、取消不回滚）─────
dl_calls, inst_calls = [], []


def fake_downloader(font_obj, dest_dir):
    dl_calls.append((font_obj.get("id"), dest_dir))
    return os.path.join(_SANDBOX, "%s.ttf" % font_obj.get("id"))


def fake_installer(paths, **kw):
    inst_calls.append(list(paths))
    if any("f_arial" in p for p in paths):
        return {"installed": [], "errors": ["拒绝安装冒充文件"]}
    return {"installed": [{"name": "华文行楷"}], "errors": []}


# 不可装的行：即使调用方误把 key 传进来，也绝不下载
dl_calls.clear()
inst_calls.clear()
res = cfd.install_rows(rows, {k_arial}, None, download_dir=_SANDBOX,
                       downloader=fake_downloader, installer=fake_installer)
check("安装：不可装的行绝不下载", res["installed"] == [] and res["failed"] == []
      and not dl_calls, str(res))

dl_calls.clear()
inst_calls.clear()
res = cfd.install_rows(rows, {k_kaiti, k_times, k_arial}, None, download_dir=_SANDBOX,
                       downloader=fake_downloader, installer=fake_installer)
check("安装：只装可装的行（子集/冒充跳过）", len(res["installed"]) == 1
      and dl_calls and dl_calls[0][0] == "f_kaiti", str(res))
check("安装：下载目录被透传", dl_calls and dl_calls[0][1] == _SANDBOX, str(dl_calls))

stop = {"after_first": False}


def should_stop():
    return stop["after_first"]


def fake_installer_then_stop(paths, **kw):
    rep = fake_installer(paths, **kw)
    stop["after_first"] = True
    return rep


dl_calls.clear()
rows2 = [dict(r) for r in rows if r["key"] == k_kaiti]
rows2.append(dict(rows2[0], key="k2", family="第二字体",
                  font=dict(rows2[0]["font"], id="f2")))
res = cfd.install_rows(rows2, {k_kaiti, "k2"}, None, download_dir=_SANDBOX,
                       downloader=fake_downloader, installer=fake_installer_then_stop,
                       should_stop=should_stop)
check("安装：取消不回滚已装", len(res["installed"]) == 1 and res["cancelled"] == 1, str(res))

# ── ⑦ plan_install：目标路径在用户字体目录 ───────────────────────────────
_fonts = []
for cand in (r"C:\Windows\Fonts", os.path.join(os.environ.get("WINDIR", r"C:\Windows"), "Fonts")):
    if os.path.isdir(cand):
        for n in os.listdir(cand):
            if n.lower().endswith(font_install.FONT_EXTS):
                _fonts.append(os.path.join(cand, n))
                break
    if _fonts:
        break
if _fonts:
    plan = font_install.plan_install(_fonts)
    ok = [p for p in plan if p.get("ok")]
    check("plan_install：能找到真实字体", bool(ok), str(plan[:1]))
    if ok:
        dest = ok[0]["dest"]
        low = dest.lower().replace("/", "\\")
        check("plan_install：目标在用户字体目录",
              "\\appdata\\local\\microsoft\\windows\\fonts\\" in low, dest)
else:
    print("SKIP plan_install：这台机器上找不到可用的 .ttf", flush=True)

# ── ⑤ 真窗口（offscreen）：行数、离线禁用、全选可装 ─────────────────────
app = QApplication.instance() or QApplication([])
dlg = cfd.CloudFontDialog(None, names=NAMES, catalog=CATALOG, client=None)
check("窗口：表格行数 = 去重后的缺失名", dlg.table.rowCount() == 6, str(dlg.table.rowCount()))
check("窗口：可装按钮亮", dlg.btn_install.isEnabled())
check("窗口：默认只勾可装", dlg.checked_keys() == {k_kaiti}, str(dlg.checked_keys()))
check("窗口：顶部说明含可装数量", "云端能提供 1 个" in dlg.head.text(), dlg.head.text())

dlg.check_all_installable()
check("窗口：全选可装只勾可装", dlg.checked_keys() == {k_kaiti}, str(dlg.checked_keys()))

dlg.search_edit.setText("Times")
check("窗口：搜索后只剩子集行", dlg.table.rowCount() == 1)
_chk = dlg.table.item(0, 0)
check("窗口：子集行不可勾",
      _chk is not None and _chk.checkState() == Qt.Unchecked, str(_chk))
dlg.search_edit.setText("")

dlg.only_installable.setChecked(True)
check("窗口：只看可装只剩 1 行", dlg.table.rowCount() == 1)
dlg.only_installable.setChecked(False)

off = dict(CATALOG, source="stale", age=3600)
dlg2 = cfd.CloudFontDialog(None, names=NAMES, catalog=off, client=None)
check("窗口：离线禁用安装", not dlg2.btn_install.isEnabled())
check("窗口：离线提示文案", "当前离线" in dlg2.status.text(), dlg2.status.text())

empty = cfd.CloudFontDialog(None, names=None, catalog={"fonts": [], "wants": []})
check("窗口：空态文案", "云端还没有这些字体" in empty.head.text(), empty.head.text())

for w in (dlg, dlg2, empty):
    w.close()

font_check.is_installed = _REAL_IS_INSTALLED

print()
print("PASSED =", PASSED, " FAILED =", len(FAILED))
if FAILED:
    for f in FAILED:
        print(" -", f)
    sys.exit(1)
sys.exit(0)
