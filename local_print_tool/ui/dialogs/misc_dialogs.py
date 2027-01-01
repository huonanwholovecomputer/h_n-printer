# -*- coding: utf-8 -*-
"""杂项弹窗：字体帮助窗口 + 帮助文本 / 更新通道选择窗口。

2026-12-22 单文件巨石拆分：自 gui.py 纯搬运。对外类名 / 行为不变。
依赖解析：gui.py 自定义的模块级名字 / 本地模块导入 / 测试会 monkeypatch 的名字通过 ``_GUI.<name>``
在调用时动态读取，保证测试 monkeypatch 与运行时重赋值语义等价；标准库与 PySide6 常规控件按需直接 import。
"""
from __future__ import annotations

import os
from PySide6.QtCore import Qt
from PySide6.QtGui import QFontDatabase
from PySide6.QtWidgets import (QVBoxLayout, QHBoxLayout, QGroupBox, QLabel, QLineEdit,
                               QPushButton, QPlainTextEdit, QDialog, QFrame)
from window_state_guard import lock_resize

import startup
import paths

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

def font_help_text(jobs, cloud_map: dict | None = None) -> str:
    """「字体缺失详情」正文（纯字符串 ⇒ 验收脚本可以直接断言，不用建控件）。

    cloud_map: 字体名 → font_cloud.match_names() 的一条结果。传了才在每行后面标
    「☁ 云端有，可一键装」；不传时输出与旧版逐字一致（避免影响已有验收）。
    """
    jobs = list(jobs or [])
    body: list = []
    for job in jobs:
        miss, ne, bad = _GUI._font_help_names(job)
        if not miss and not ne and not bad:
            continue
        label = os.path.basename(getattr(job, "file_path", "") or "") or "（未知文件）"
        body.append("■ " + label)
        if miss:
            body.append("  本机没装（装上就能救）：")
            for n in miss:
                body.append("    · " + n + _GUI._cloud_annot(n, cloud_map))
        if ne:
            body.append("  PDF 生成时没嵌进字形（装不装字体都改不了这一条）：")
            for n in ne:
                if not _GUI.font_check.is_installed(n):
                    body.append("    · " + n + "    ← 本机也没装，先把它装上"
                                + _GUI._cloud_annot(n, cloud_map))
                elif _GUI.font_check.uses_system_glyphs(n):
                    body.append("    · " + n + "    ← 本机已装 ✓ " + _GUI.FONT_NOTE_SYSTEM_GLYPH)
                else:
                    body.append("    · " + n + "    ← 本机已装 ✓ " + _GUI.FONT_NOTE_BUILTIN_GLYPH)
        if bad:
            # 2026-11-25 现场：文件里写的是「黑体;黑体」，以前被当成缺字体，让用户去装
            # 「黑体;黑体」这个字体 —— 装多少遍也没用，告警永远清不掉。
            # 2026-11-25 追加：转换前会在副本上把它修成单名再交给 Word，纸面不再回落；
            # 源文件仍是坏的（别的软件打开仍可能整篇变宋体），所以还要照原样列出来。
            # 2026-11-30 追加：另一种坏名字是网页 CSS 变量（var(--…)），没有可修的族名，
            # 不能跟着说「会自动修正副本」。
            _sep_here = any(_GUI.font_check.is_broken_family_name(n) for n in bad)
            _css_here = any(_GUI.font_check.is_css_var_family_name(n) for n in bad)
            _bad_head = "  文件里的字体名写坏了"
            if _sep_here:
                _bad_head += "（打印时会自动修正副本，源文件仍是坏的）"
            body.append(_bad_head + "：")
            for n in bad:
                _tag = "    ← 网页 CSS 变量，不是字体名" if _GUI.font_check.is_css_var_family_name(n) else ""
                body.append("    · " + n + _tag)
        body.append("")
    _n_tip = sum(1 for j in jobs if any(_GUI._font_help_names(j)))
    # 三类各自有没有：抬头分支与下面「怎么救」都按它判（写在前面，空列表时也不会未定义）
    _has_miss = any(_GUI._font_help_names(j)[0] for j in jobs)
    _has_ne = any(_GUI._font_help_names(j)[1] for j in jobs)
    _has_bad = any(_GUI._font_help_names(j)[2] for j in jobs)
    # 坏名字有两种：被写成列表的（黑体;黑体，转换时能修）与网页 CSS 变量（var(--…)，修不了）。
    # 两种都不能说成「本机没装」，但解释完全不同 —— 文案按实际出现的种类拼，别一律套用。
    _bad_names_all = [n for j in jobs for n in _GUI._font_help_names(j)[2]]
    _has_sep_bad = any(_GUI.font_check.is_broken_family_name(n) for n in _bad_names_all)
    _has_css_bad = any(_GUI.font_check.is_css_var_family_name(n) for n in _bad_names_all)
    lines = ["共 %d 个文件有字体提示。" % _n_tip, ""]
    if _n_tip:
        # 2026-11-18 现场：用户装好 SimSun 后仍看见清单里列着 SimSun，以为「装了还是没装」。
        # 两类必须当场分开说：① 本机没装（装了就好）② 文件自己没嵌字形（装不装都改不了）。
        # 只有 ① 真的存在时才把两条都摆出来 —— 西文那类本来就没有「装了没装」的问题，
        # 清单下面只挂一条「本机没装」会把用户又绕回「是不是装错了」。
        if _has_miss:
            lines += ["这三类不要混：" if _has_bad else "这两类不要混：",
                      "  ① 本机没装 —— 装了就修好，表格里的 ⚠ 会消失；",
                      "  ② PDF 生成时没嵌字形 —— 文件里只写了字体名、没带字形，"
                      "装不装都改不了这一条；打印时中文用「系统字形」、西文用「内置兜底字形」。"]
            if _has_bad:
                _bad_why = "  ③ 文件里的字体名写坏了"
                if _has_sep_bad:
                    _bad_why += (" —— 名字被写成了一串（如 黑体;黑体），Word 认不出这种名字；"
                                 "打印时本工具会自动修正副本再转换（源文件仍是坏的），"
                                 "装「黑体;黑体」这个字体救不了。")
                if _has_css_bad:
                    _bad_why += ((" " if _has_sep_bad else " —— ")
                                 + "有的写的是网页 CSS 变量（如 var(--typography-fontFamily-heading)），"
                                 "那不是字体名，装任何字体都救不了，也不会当成缺字体上报云端。")
                lines += [_bad_why]
            lines += [""]
        elif _has_ne:
            lines += ["这一类不是「本机没装」：文件生成时就没带字形，装不装字体都改不了这一条 —— "
                      "打印时中文用「系统字形」、西文用「内置兜底字形」。"]
            if _has_bad:
                if _has_sep_bad:
                    lines += ["另外，文件里的字体名被写成了一串（如 黑体;黑体）：Word 认不出这种名字，"
                              "打印时本工具会自动修正副本再转换，源文件仍是坏的。"]
                if _has_css_bad:
                    lines += ["另外，文件里的字体名写的是网页 CSS 变量（var(--…)）：那不是字体名，"
                              "本工具不会为它上报云端需求，也装不上。"]
            lines += [""]
        elif _has_bad:
            _bad_only = "这一类不是「本机没装」：文件里的字体名写坏了"
            if _has_sep_bad:
                _bad_only += (" —— 名字被写成了一串（如 黑体;黑体），Word 认不出这种名字；"
                              "打印时本工具会自动把副本里的名字修正再转换，源文件仍是坏的。"
                              "装「黑体;黑体」这个字体救不了（不存在这个名字）。")
            if _has_css_bad:
                _bad_only += ((" " if _has_sep_bad else " —— ")
                              + "有的写的是网页 CSS 变量（如 var(--typography-fontFamily-heading)），"
                              "那不是字体名，装任何字体都救不了；也不会当成缺字体上报云端。")
            lines += [_bad_only, ""]
    lines += body or ["（这些文件当前没有字体提示）", ""]
    # 「怎么补字体」只在真的还有要补的字体时才给：本机没装的，或中文/日韩字形本机也缺的。
    # 2026-11-18 现场：Times/Arial 全装齐了，清单下面仍跟着这四步，用户以为要自己动手替换。
    _need: list = []
    for j in jobs:
        _miss_n, _ne_n, _bad_n = _GUI._font_help_names(j)
        _need += _miss_n
        _need += [n for n in _ne_n
                  if _GUI.font_check.uses_system_glyphs(n) and not _GUI.font_check.is_installed(n)]
    if _need:
        lines += [
            "怎么补字体",
            "1) 点下方「⧉ 复制字体名」：上面列出的名字会一起进剪贴板（每行一个）。",
            "2) 拿去搜下载：搜「字体名 字体 ttf」就行（Google / GitHub / 字体站都可以）。",
            "   要装名字对得上的那一份 —— 有的站把别的字体改名冒充：本机实测一份"
            "「ArialMT.ttf」实际是 Bitstream Vera Sans，装上也没用。",
            "3) 下载到 .ttf / .otf 后点「📂 安装字体文件…」：装进当前用户，不需要管理员。",
            "4) 装完这里会自动按新字体重判（想再判一遍就点「✅ 已装好，重新检查」）。",
            "",
        ]
    elif _n_tip and not _has_bad:
        lines += [
            "要补的字体：没有。",
            "上面这些本机都装了 —— 中文用系统字形打印，西文用内置等价字形，"
            "直接打就行，不用再装一遍字体。",
            "",
        ]
    if _has_bad:
        # 2026-11-25 现场：整篇 docx 的字体名都是「黑体;黑体」这种，Word 全量回落宋体。
        # 2026-11-25 追加：converter._prepare_office_src 在转换前会把副本里的名字修成单名，
        # 所以这里的主语从「你必须自己去 Word 里改」改成「打印已经替你改好了，源文件仍是坏的」。
        # 2026-11-30：CSS 变量名（var(--…)）没有可修的族名，不能套用上面这段「已经修好」。
        _help_bad = ["字体名写坏了怎么办"]
        if _has_sep_bad:
            _help_bad += [
                "· 打印不受影响：转换前本工具会在临时副本上把这些名字修成单名"
                "（黑体;黑体 → 黑体）再交给 Word，纸面按正确字体渲染；你的源文件不会被改动。",
                "· 但这种名字是别的软件生成 docx 时写坏的：正常 Word 只写单个字体名（「黑体」），"
                "不会写成「黑体;黑体」。别的软件/别的电脑打开这份文件时，仍会整篇回落默认字体 —— "
                "本机实测不修直接用 Word 转，整篇都变成了宋体。",
                "· 「⧉ 复制字体名」不会列出这些写坏的名字（不存在这个名字的字体，装了也匹配不上）；"
                "真正要装的是上面「本机没装」里那些，修好之后它们才是文档实际要用的字体。",
            ]
        if _has_css_bad:
            _help_bad += [
                "· 写成 var(--…) 的是网页/HTML 转 docx 时把 CSS 变量原样抄进了字体名"
                "（Word 按字体名处理，永远匹配不上，整篇回落默认字体）。世上没有这种字体，"
                "装什么、装多少遍都救不了 —— 本工具也不会把它上报成云端需求。",
                "· 这种文件只能从源头修：让导出方改用真实字体名重新导出，或在 Word 里"
                "全选后重新指定字体；本工具能正常打印，但字形会按默认回退字体呈现。",
            ]
        _help_bad += [
            "· 想把源文件也彻底修好：打开这份 docx → 全选（Ctrl+A）→ 在字体框里重选一次字体 → "
            "另存；或让对方用 Word 重新导出。",
            "",
        ]
        lines += _help_bad
    lines += [
        "两点要知道",
        "· 西文（Times New Roman / Arial 这一类）本工具不做替换（排版风险大）：PDF 没嵌入时"
        "一律用内置等价字形，笔画略有差别，页数/分页不受影响。装齐字体主要解决中文"
        "（宋体/黑体被换成无衬线兜底）和 .docx 的字体替换。",
        "· 几十 KB 的字体多半是从 PDF 里抽出来的子集，只含那一份文件用到的字；"
        "要通用就得装完整的正版字体。",
    ]
    return "\n".join(lines)


class FontHelpDialog(QDialog):
    """字体缺失详情窗：名字可复制 + 一键装字体文件 + 装完重新检查。

    只负责展示与装文件；重判交给 MainWindow._font_recheck_jobs（要重新枚举字体 + 重排队）。
    """

    def __init__(self, parent, jobs, text: str = "", cloud=None, cloud_map=None,
                 theme_manager=None):
        super().__init__(parent)
        self.setWindowTitle("🖋 字体缺失详情")
        lock_resize(self)
        self.resize(680, 470)
        self.setMinimumSize(560, 380)
        self._jobs = list(jobs or [])
        self._cloud = cloud
        self._theme_manager = theme_manager
        self.recheck_requested = False      # 用户点了「已装好，重新检查」
        self.installed_any = False          # 这次会话里确实装进了字体
        if cloud_map is None and cloud is not None:
            try:
                cloud_map = {m["raw"]: m for m in cloud.match_names(self._all_names())}
            except Exception:
                _GUI.logger.debug("云端字体匹配失败", exc_info=True)
                cloud_map = {}
        self._cloud_map = dict(cloud_map or {})
        if self._cloud is not None and getattr(self._cloud, "configured", False):
            # 详情窗每行标的「已上报 / 还没有」必须真话：打开窗口就把 missing 入队，
            # 由 font_cloud 的 60s 防抖批量发（离线落盘，重启不丢）。
            try:
                miss_raw = [m.get("raw") for m in self._cloud_map.values()
                            if m.get("status") == _GUI.font_cloud.MISSING and m.get("raw")]
                if miss_raw:
                    self._cloud.enqueue_wants(miss_raw, file="")
                    self._cloud.schedule_flush()
            except Exception:
                _GUI.logger.debug("详情窗自动上报缺失字体失败", exc_info=True)
        self.view = QPlainTextEdit(self)
        _GUI._enable_smooth_scroll(self.view)
        self.view.setReadOnly(True)
        self.view.setPlainText(text or _GUI.font_help_text(self._jobs, self._cloud_map))
        self.status = QLabel("")
        self.status.setWordWrap(True)
        self.btn_copy = QPushButton("⧉ 复制字体名", self)
        self.btn_copy.setToolTip("把上面列出的所有字体名按行拷到剪贴板，直接粘到搜索框")
        self.btn_install = QPushButton("📂 安装字体文件…", self)
        self.btn_install.setToolTip(
            "选下载好的 .ttf/.otf 文件，装进当前用户（拷到 "
            "%LOCALAPPDATA%\\Microsoft\\Windows\\Fonts + 写 HKCU 注册表），不需要管理员")
        self.btn_cloud = QPushButton("☁ 云端字体库", self)
        self.btn_cloud.clicked.connect(self._open_cloud)
        self.btn_recheck = QPushButton("✅ 已装好，重新检查", self)
        self.btn_recheck.setToolTip("按刚装的字体重排这批文件的字体提示")
        self.btn_close = QPushButton("关闭", self)
        self.btn_close.setDefault(True)
        self.btn_copy.clicked.connect(self._copy_names)
        self.btn_install.clicked.connect(self._install_files)
        self.btn_recheck.clicked.connect(self._recheck)
        self.btn_close.clicked.connect(self.reject)
        lay = QVBoxLayout(self)
        head = QLabel("字体提示清单在下面，可以整段复制。装字体文件后这里会当场按新字体重判。")
        head.setWordWrap(True)
        lay.addWidget(head)
        lay.addWidget(self.view, 1)
        lay.addWidget(self.status)
        row = QHBoxLayout()
        row.addWidget(self.btn_copy)
        row.addWidget(self.btn_install)
        row.addWidget(self.btn_cloud)
        row.addWidget(self.btn_recheck)
        row.addStretch(1)
        row.addWidget(self.btn_close)
        lay.addLayout(row)
        self._update_cloud_button()

    def _update_cloud_button(self) -> None:
        """≥1 个能一键装才亮；否则写明为什么进不去（不是所有缺字体都在云端）。"""
        n = 0
        for m in self._cloud_map.values():
            if not m.get("installable"):
                continue
            fam = (m.get("font") or {}).get("family") or m.get("raw") or ""
            try:
                if fam and _GUI.font_check.is_installed(fam):
                    continue
            except Exception:
                pass
            n += 1
        self.btn_cloud.setText("☁ 云端字体库（可装 %d）" % n if n else "☁ 云端字体库")
        self.btn_cloud.setEnabled(n >= 1)
        self.btn_cloud.setToolTip(
            "云端有 %d 个可以一键安装，点这里挑选并安装" % n if n
            else "云端暂时没有可一键装的字体（缺失已自动上报，等别的设备上传）")

    def _open_cloud(self) -> None:
        dlg = _GUI.cloud_font_dialog.CloudFontDialog(
            self, names=self._all_names(), client=self._cloud,
            theme_manager=self._theme_manager)
        dlg.exec()
        if dlg.installed_any or dlg.recheck_requested:
            self.installed_any = True
            self._refresh_reports()
            if self._cloud is not None:
                try:
                    self._cloud_map = {m["raw"]: m for m in
                                       self._cloud.match_names(self._all_names())}
                except Exception:
                    _GUI.logger.debug("云端字体重匹配失败", exc_info=True)
            self._update_cloud_button()

    def _all_names(self) -> list:
        out: list = []
        for job in self._jobs:
            miss, ne, _bad = _GUI._font_help_names(job)
            # 写坏的名字（`黑体;黑体`）刻意不进复制清单：搜出来也没有「对得上名字」的字体可装
            for n in list(miss) + list(ne):
                if n not in out:
                    out.append(n)
        return out

    def _refresh_reports(self) -> list:
        """按**当前**已装字体重新判定这批文件，并把正文清单换成新结果。

        2026-11-18 现场：用户装完 SimSun，窗口里那份清单还是装之前的快照 ——
        正文照旧列着 SimSun，看起来就像「装了还是没装」。装完必须当场重判一次：
        新枚举本机字体 → 逐个文件 `font_check.check_file` 回写两个字段 → 重画正文。
        返回仍有提示的文件列表（给调用方决定状态行怎么说）。
        """
        try:
            _GUI.font_check.refresh_installed(QFontDatabase.families())
        except Exception:
            _GUI.logger.debug("字体枚举刷新失败", exc_info=True)
        try:
            fp = _GUI.font_check.fonts_fingerprint()
        except Exception:
            fp = ""
        for job in self._jobs:
            path = getattr(job, "file_path", "") or ""
            if not path or not _GUI.font_check.checkable(path):
                continue
            try:
                rep = _GUI.font_check.check_file(path)
            except Exception:
                _GUI.logger.debug("重判字体失败：%s", path, exc_info=True)
                continue
            try:
                job.missing_fonts = [str(x) for x in (rep.get("missing") or []) if str(x).strip()]
                job.nonembedded_fonts = [str(x) for x in (rep.get("nonembedded") or [])
                                         if str(x).strip()]
                job.bad_font_names = [str(x) for x in (rep.get("bad_font_names") or [])
                                      if str(x).strip()]
                job.font_checked = True
                job.font_fp = fp
            except Exception:
                _GUI.logger.debug("回写字体判定失败：%s", path, exc_info=True)
        self.view.setPlainText(_GUI.font_help_text(self._jobs, self._cloud_map))
        return [j for j in self._jobs if any(_GUI._font_help_names(j))]

    def _copy_names(self) -> None:
        names = self._all_names()
        if not names:
            self.status.setText("这些文件当前没有字体提示，没什么可复制的。")
            return
        try:
            _GUI.QApplication.clipboard().setText("\n".join(names))
        except Exception:
            _GUI.logger.debug("复制字体名失败", exc_info=True)
            self.status.setText("复制失败（剪贴板不可用），可以在正文里手动选中复制。")
            return
        self.status.setText("已复制 %d 个字体名到剪贴板 ✅" % len(names))

    def _install_files(self) -> None:
        """选文件 → 装进当前用户 → 把结果写进正文（用户能看见装到哪、有没有坑）。"""
        try:
            paths, _f = _GUI.QFileDialog.getOpenFileNames(
                self, "选择要安装的字体文件", "",
                "字体文件 (*.ttf *.otf *.ttc *.otc);;所有文件 (*)")
        except Exception:
            paths = []
        if not paths:
            return
        try:
            plan = _GUI.font_install.plan_install(list(paths))
        except Exception:
            plan = []
        subsets = [str(it.get("name") or "") for it in plan
                   if it.get("ok") and it.get("subset")]
        try:
            rep = _GUI.font_install.install(list(paths))
        except Exception as exc:
            _GUI.logger.debug("安装字体失败", exc_info=True)
            _GUI.QMessageBox.warning(self, "安装失败", "安装字体时出错：%s" % exc)
            return
        ok = [str(x) for x in (rep.get("installed") or [])]
        skipped = [tuple(x) for x in (rep.get("skipped") or [])]
        errors = [tuple(x) for x in (rep.get("errors") or [])]
        msg: list = []
        if ok:
            msg.append("已装进当前用户：" + "、".join(ok))
        if subsets:
            msg.append("⚠ 这些文件只有几十 KB，多半是子集字体（只含那份文件用到的字），"
                        "别的文件未必够用：" + "、".join([s for s in subsets if s]))
        for _p, why in skipped:
            msg.append("· 跳过 %s：%s" % (os.path.basename(str(_p)), why))
        for _p, why in errors:
            msg.append("· 失败 %s：%s" % (os.path.basename(str(_p)), why))
        if not msg:
            msg.append("没有装进任何字体。")
        self.installed_any = bool(ok) or bool(skipped)
        if ok:
            # 装完立刻重判：否则正文还是装之前那份清单，用户会以为「装了没生效」
            _left = self._refresh_reports()
            _left_missing = sorted({n for j in _left for n in _GUI._font_help_names(j)[0]})
            _left_ne = sorted({n for j in _left for n in _GUI._font_help_names(j)[1]})
            _left_bad = sorted({n for j in _left for n in _GUI._font_help_names(j)[2]})
            if _left_missing:
                msg.append("重判结果：仍缺 " + "、".join(_left_missing)
                           + "（本机还是没装到这几个，或者是改名的冒牌字体）")
            elif not _left_bad:
                msg.append("重判结果：这批文件不再缺字体了 ✓")
            if _left_ne:
                msg.append("仍会列在「PDF 生成时没嵌进字形」里的：" + "、".join(_left_ne)
                           + " —— 那是文件本身没带字形，装不装都改不了；"
                             "本机装了就用系统字形打印，纸面跟原件一致。")
            if _left_bad:
                msg.append("仍会列在「文件里的字体名写坏了」里的：" + "、".join(_left_bad)
                           + " —— 那是文件自己写坏的名字，装字体改不了；"
                             "打印时会自动修正副本再转换，源文件仍是坏的；"
                             "要改只能在 Word 里全选重设一次字体后另存。")
        self.status.setText(msg[0])
        self.view.appendPlainText("")
        self.view.appendPlainText("── 安装结果 ──")
        for line in msg:
            self.view.appendPlainText(line)
        if ok:
            self.view.appendPlainText("关闭这个窗口后，表格里的字体提示也会跟着更新。")
        else:
            _GUI.QMessageBox.warning(self, "安装失败", "\n".join(msg))

    def _recheck(self) -> None:
        self.recheck_requested = True
        self.accept()


class DownloadCodeDialog(QDialog):
    """安装包下载码只读窗（对齐 C# DownloadCodeDialog 的「大号下载码」展示）。

    下载码单独用 30px 加粗等宽字体居中显示在一张卡片里，下面给出有效期；
    右侧「读取下载码」只读刷新、「复制下载码」一键复制；取不到时如实显示原因。
    """

    def __init__(self, parent=None, fetch_callback=None, log_callback=None):
        super().__init__(parent)
        self._fetch_callback = fetch_callback
        self._log_callback = log_callback
        self._code = ""
        self.setWindowTitle("安装包下载码")
        lock_resize(self)
        self.resize(640, 430)
        self.setMinimumSize(560, 390)
        self.setStyleSheet(
            "QFrame#downloadCodeCard { background: rgba(127,127,127,0.06);"
            " border: 1px solid rgba(127,127,127,0.20); border-radius: 6px; }"
            " QLabel#downloadCodeHint { color: #8b909e; }")

        root = QVBoxLayout(self)
        root.setContentsMargins(12, 12, 12, 12)
        root.setSpacing(10)

        header = QVBoxLayout()
        header.setSpacing(4)
        title = QLabel("安装包下载码")
        title.setStyleSheet("font-size: 18px; font-weight: 600;")
        header.addWidget(title)
        subtitle = QLabel(
            "只读展示当前内部下载码（仅超级管理员可用）：本机不创建、不轮换；"
            "创建/轮换/永不过期开关请在管理端（小程序「我」页 → COS 下载码）操作。")
        subtitle.setObjectName("downloadCodeHint")
        subtitle.setWordWrap(True)
        header.addWidget(subtitle)
        root.addLayout(header)

        card = QFrame()
        card.setObjectName("downloadCodeCard")
        card_lay = QHBoxLayout(card)
        card_lay.setContentsMargins(12, 12, 12, 12)
        card_lay.setSpacing(10)

        left = QVBoxLayout()
        left.setSpacing(6)
        left.addStretch(1)
        self.code_label = QLabel("尚未读取")
        self.code_label.setObjectName("downloadCodeValue")
        self.code_label.setAlignment(Qt.AlignCenter)
        self.code_label.setTextInteractionFlags(Qt.TextSelectableByMouse)
        code_font = QFontDatabase.systemFont(QFontDatabase.FixedFont)
        code_font.setPixelSize(30)
        code_font.setBold(True)
        self.code_label.setFont(code_font)
        left.addWidget(self.code_label)
        self.validity_label = QLabel("")
        self.validity_label.setObjectName("downloadCodeHint")
        self.validity_label.setAlignment(Qt.AlignCenter)
        left.addWidget(self.validity_label)
        left.addStretch(1)
        card_lay.addLayout(left, 1)

        actions = QVBoxLayout()
        actions.setSpacing(6)
        actions.addStretch(1)
        self.btn_refresh = QPushButton("读取下载码")
        self.btn_refresh.setMinimumWidth(112)
        self.btn_refresh.clicked.connect(self._load)
        actions.addWidget(self.btn_refresh)
        self.btn_copy = QPushButton("复制下载码")
        self.btn_copy.setMinimumWidth(112)
        self.btn_copy.setEnabled(False)
        self.btn_copy.clicked.connect(self._on_copy)
        actions.addWidget(self.btn_copy)
        actions.addStretch(1)
        card_lay.addLayout(actions)
        root.addWidget(card)

        self.status_label = QLabel("点击「读取下载码」从云端只读获取。")
        self.status_label.setObjectName("downloadCodeStatus")
        self.status_label.setWordWrap(True)
        root.addWidget(self.status_label)
        self.availability_label = QLabel(
            "提示：读取下载码需要云端已连接且令牌具备管理员 scope；"
            "取不到时可直接到 GitHub Release 下载安装包。")
        self.availability_label.setObjectName("downloadCodeHint")
        self.availability_label.setWordWrap(True)
        root.addWidget(self.availability_label)
        root.addStretch(1)

        foot = QHBoxLayout()
        foot.addStretch(1)
        btn_close = QPushButton("关闭")
        btn_close.setMinimumWidth(92)
        btn_close.clicked.connect(self.accept)
        foot.addWidget(btn_close)
        root.addLayout(foot)

        if callable(self._fetch_callback):
            self._load()

    def _load(self) -> None:
        if not callable(self._fetch_callback):
            self.status_label.setText("点击「读取下载码」从云端只读获取。")
            return
        self.btn_refresh.setEnabled(False)
        self.status_label.setText("正在从云端只读读取下载码…")
        try:
            res = self._fetch_callback() or {}
        except Exception as e:  # noqa: BLE001
            res = {"success": False, "message": str(e)}
        self._apply_result(res if isinstance(res, dict) else {})
        self.btn_refresh.setEnabled(True)

    def _apply_result(self, res: dict) -> None:
        code = str(res.get("code") or "")
        if res.get("success") and code:
            self._code = code
            self.code_label.setText(code)
            mode = str(res.get("mode") or "")
            expires = str(res.get("expires_at") or "")
            if mode == "permanent":
                valid = "永不过期"
            elif expires:
                valid = "有效期至 " + expires
            else:
                valid = "定期更换"
            self.validity_label.setText(valid)
            self.btn_copy.setEnabled(True)
            self.status_label.setText(
                "已读取当前安装包下载码（只读）；可在需要更新的机器上填入。")
            github_url = str(res.get("github_url") or "")
            if github_url:
                self.availability_label.setText("公开安装包地址：" + github_url)
            else:
                self.availability_label.setText(
                    "更新时点「帮助 → 检查更新」，在「发现新版本」窗口左栏（本站加速通道）"
                    "填这串码即可（不分大小写）；右栏是 GitHub 免费下载。\n"
                    "公开用户请直接从 GitHub Release 下载安装包（免费、不限量）。")
        else:
            self._code = ""
            self.code_label.setText("取不到下载码")
            self.validity_label.setText("")
            self.btn_copy.setEnabled(False)
            msg = str(res.get("message") or "未知原因")
            self.status_label.setText("暂时取不到下载码：" + msg)
            self.availability_label.setText(
                "（这一项只有超级管理员在管理端可见；"
                "普通用户请直接从 GitHub Release 下载安装包。）")

    def _on_copy(self) -> None:
        if not self._code:
            self.status_label.setText("当前没有可复制的下载码。")
            return
        try:
            _GUI.QApplication.clipboard().setText(self._code)
            self.status_label.setText(f"已复制下载码：{self._code}")
            if callable(self._log_callback):
                self._log_callback()
        except Exception as e:  # noqa: BLE001
            self.status_label.setText("复制失败（剪贴板被占用）：" + str(e))


class UpdateChannelDialog(QDialog):
    """「发现新版本」窗口：左边本站加速通道（要下载码），右边 GitHub Release。

    2026-11-24 用户要求（依据现场三连框太碎）：点「帮助 → 检查更新」发现新版本时，
    **只弹这一个窗口**，左右两栏摊开两条下载渠道：
      · 左 COS：内部工作人员用，填 8 位下载码（形如 ABCD-EFGH）就从本站直连下载；
      · 右 GitHub：公开、免费、不限量，打开 Release 页在浏览器里手动下载（本工具不退出）。
    原来的「一句话 + 三选一按钮」提示框、独立的 QInputDialog 要码框、以及事后那个
    「下载码未通过校验」框都收进这里：校验失败时用 `error` 参数把原因直接显示在左栏，
    用户要么改码重试，要么改走右栏 —— 不再是"关一个框再开一个框"。

    `choice` 只有三种结果：`"cos"`（附 `code`）/ `"github"` / `""`（稍后或按 Esc）。
    """

    COS = "cos"
    GITHUB = "github"

    def __init__(self, parent=None, *, version: str = "", current_version: str = "",
                 notes: str = "", needs_code: bool = True, error: str = "",
                 startup: bool = False):
        super().__init__(parent)
        self.setWindowTitle("发现新版本")
        lock_resize(self)
        self.resize(680, 500)
        self.setMinimumSize(560, 420)
        self.choice = ""
        self.code = ""
        self._needs_code = bool(needs_code)

        root = QVBoxLayout(self)
        root.setContentsMargins(18, 16, 18, 14)
        root.setSpacing(12)

        head = QLabel(
            f"<span style='font-size:16pt;'><b>发现新版本 v{version}</b></span>"
            f"<span style='color:#8a8a8a;'>　当前 v{current_version}</span>")
        root.addWidget(head)

        if startup:
            tip = QLabel("启动时只提示、不自动安装：选好渠道后还要点一下按钮才会开始。")
            tip.setWordWrap(True)
            tip.setStyleSheet("color:#8a8a8a;")
            root.addWidget(tip)

        if notes:
            root.addWidget(QLabel("更新说明"))
            note_box = QPlainTextEdit(notes)
            _GUI._enable_smooth_scroll(note_box)
            note_box.setReadOnly(True)
            note_box.setMaximumHeight(112)
            note_box.setLineWrapMode(QPlainTextEdit.WidgetWidth)
            note_box.setFocusPolicy(Qt.NoFocus)   # 只读说明不该抢焦点（否则蓝框落在它身上）
            root.addWidget(note_box)

        cards = QHBoxLayout()
        cards.setSpacing(14)
        root.addLayout(cards, 1)

        # ── 左栏：本站加速通道 ─────────────────────────────────
        grp_cos = QGroupBox("🚀 本站加速通道（COS）")
        v_cos = QVBoxLayout(grp_cos)
        v_cos.setSpacing(8)
        if self._needs_code:
            d_cos = QLabel("内部工作人员使用。填入下载码后从本站直连下载，国内通常比 GitHub 快。")
        else:
            d_cos = QLabel("这次更新由本站直接提供安装包（旧版清单自带下载地址），点下面按钮即可。")
        d_cos.setWordWrap(True)
        v_cos.addWidget(d_cos)
        self._code_edit = None
        if self._needs_code:
            self._code_edit = QLineEdit()
            self._code_edit.setPlaceholderText("ABCD-EFGH（8 位，不分大小写）")
            self._code_edit.setMaxLength(16)
            self._code_edit.textEdited.connect(self._on_code_edited)
            self._code_edit.returnPressed.connect(self._on_use_cos)
            v_cos.addWidget(self._code_edit)
            hint = QLabel("没有下载码？找超级管理员要；本机是已授权设备时，可在"
                          "「帮助 → 安装包下载码」里看到当前这一串。")
            hint.setWordWrap(True)
            hint.setStyleSheet("color:#8a8a8a;")
            v_cos.addWidget(hint)
        self._err = QLabel(str(error or ""))
        self._err.setWordWrap(True)
        self._err.setStyleSheet("color:#d9534f;")
        self._err.setVisible(bool(error))
        v_cos.addWidget(self._err)
        v_cos.addStretch(1)
        self._btn_cos = QPushButton("用下载码更新" if self._needs_code else "从本站下载")
        self._btn_cos.clicked.connect(self._on_use_cos)
        v_cos.addWidget(self._btn_cos)
        cards.addWidget(grp_cos, 1)

        # ── 右栏：GitHub Release ──────────────────────────────
        grp_gh = QGroupBox("🐙 GitHub Release")
        v_gh = QVBoxLayout(grp_gh)
        v_gh.setSpacing(8)
        d_gh = QLabel("公开、免费、不限量。打开 Release 页面在浏览器里下载安装包，"
                      "下好双击安装即可（本工具不会退出）。")
        d_gh.setWordWrap(True)
        v_gh.addWidget(d_gh)
        gh_hint = QLabel("国内直连较慢时，可以先试左栏的加速通道。")
        gh_hint.setWordWrap(True)
        gh_hint.setStyleSheet("color:#8a8a8a;")
        v_gh.addWidget(gh_hint)
        v_gh.addStretch(1)
        self._btn_gh = QPushButton("打开 GitHub 下载页")
        self._btn_gh.clicked.connect(self._on_use_github)
        v_gh.addWidget(self._btn_gh)
        cards.addWidget(grp_gh, 1)

        foot = QHBoxLayout()
        foot.addWidget(QLabel("选一个渠道；点「稍后」下次再升。"))
        foot.addStretch(1)
        btn_later = QPushButton("稍后")
        btn_later.clicked.connect(self.reject)
        foot.addWidget(btn_later)
        root.addLayout(foot)

        # 推荐渠道是 GitHub（免费公开）：默认焦点给它，回车也落在它上面
        self._btn_gh.setDefault(True)
        self._btn_gh.setAutoDefault(True)
        self._btn_cos.setAutoDefault(False)
        btn_later.setAutoDefault(False)
        # 需要码时把光标放进输入框：用户打开窗口就能直接粘码，不用先用鼠标点一下
        if self._code_edit is not None:
            self._code_edit.setFocus()

    # ── 交互 ────────────────────────────────────────────────
    def _on_code_edited(self, text: str) -> None:
        """输入时把字母转大写、自动补连字符，省得用户记格式。"""
        raw = "".join(ch for ch in str(text or "").upper() if ch.isalnum())
        pretty = raw if len(raw) <= 4 else f"{raw[:4]}-{raw[4:12]}"
        if pretty != text:
            self._code_edit.setText(pretty)
            self._code_edit.setCursorPosition(len(pretty))

    def _on_use_cos(self) -> None:
        if self._needs_code:
            try:
                from updater import normalize_download_code
                code = normalize_download_code(self._code_edit.text())
            except Exception as e:  # noqa: BLE001 —— 长度不对（ValueError）/导入失败都按"码不对"提示
                self._err.setText(f"{e}。没有下载码就改走右边 GitHub。")
                self._err.setVisible(True)
                self._code_edit.setFocus()
                return
            self.code = code
        self.choice = self.COS
        self.accept()

    def _on_use_github(self) -> None:
        self.choice = self.GITHUB
        self.accept()


_EXPORT_NAMES = (
    "DownloadCodeDialog",
    "FontHelpDialog",
    "UpdateChannelDialog",
    "font_help_text",
)
