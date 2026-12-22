# -*- coding: utf-8 -*-
"""MainWindow · 字体 Mixin（G7）：字体缺失检测 / 字体闸门 / 云字体提示与自动上报 / 字体库入口。

2026-12-22 单文件巨石拆分：自 gui.py MainWindow 纯搬运（方法体零改动）。
依赖契约：只依赖 self（MainWindow 实例状态）与 gui.py 模块级名字（经 _GUI.<name> 动态读取）。
"""
from __future__ import annotations

import json
import os
import queue
import threading
import time
from PySide6.QtGui import QFontDatabase, QColor

import sys as _sys
_GUI = _sys.modules.get("gui")
if _GUI is None or not hasattr(_GUI, "APP_VERSION"):
    _GUI = _sys.modules.get("__main__")
if _GUI is None or not hasattr(_GUI, "APP_VERSION"):
    class _GuiProxy:
        """gui 模块尚未注册进 sys.modules 时延迟解析。"""
        def __getattr__(self, name):
            mod = _sys.modules.get("gui") or _sys.modules.get("__main__")
            return getattr(mod, name)
    _GUI = _GuiProxy()

class FontMixin:
    """字体缺失检测 / 字体闸门 / 云字体提示与自动上报。"""

    def _init_font_check(self) -> None:
        """启动时的字体检测初始化（2026-10-31 用户需求）。

        ① 把 Qt 认到的字族补进 font_check 的已装集合（GDI/注册表之外的兜底）；
        ② 字体集合变过就作废 PDF 缓存（见 _font_sync_epoch）；
        ③ 给上次退出时留下的任务排一次检查（它们的 font_checked 是旧指纹，可能已过期）。

        不弹任何框：启动阶段弹模态会卡住整条启动流程，这里只记日志。
        """
        self._font_check_worker = None
        self._font_check_queue = []
        self._font_epoch_fp = ""
        try:
            _GUI.font_check.set_installed(QFontDatabase.families())
        except Exception:
            _GUI.logger.debug("QFontDatabase.families() 失败", exc_info=True)
        self._font_sync_epoch()
        try:
            _all = []
            for _tab in (self._config.tabs or {}).values():
                _all.extend(getattr(_tab, "jobs", None) or [])
            if _all:
                self._queue_font_checks(_all)
        except Exception:
            _GUI.logger.debug("排队字体检查失败", exc_info=True)

    def _font_sync_epoch(self, selective: bool = False) -> bool:
        """比对系统字体指纹：装/删过字体就作废转换缓存与所有检查结果。返回 True=变了。

        selective=True（打印前闸门用）：**只清内存里的 cached_pdf 引用，绝不删 PDF 文件**。
        2026-11-11 现场：18:22:14 点「开始打印」→ 这里发现新装了字体「华文琥珀」→
        `purge_pdf_cache()` 把 pdf_cache 里 34 份 PDF（含刚预览过的那两个表格）全删了 ⇒
        ① 预览立刻失效（弹「还没有可预览的转换产物」）；② 打印路径只能把三个文件重转一遍。
        现在只清"确实用到新增/移除字体"那些文件的 cached_pdf（它们本来就该按新字体重排），
        其余原样保留 ⇒ 预览随时可用，重转产物落回同一个 key 覆盖旧文件。

        为什么必须作废：Word 遇到缺字体是**静默替换**的，用户中途装上 `方正书宋_GBK` 后，
        缓存里那份 PDF 还是拿宋体排的版 —— 不重转就等于"装了字体也没用"。
        只删 PDF 不删索引：读侧 `_get_cached_pdf` 本来就先看文件在不在，索引留着能省一次解析。
        """
        try:
            _rep = _GUI.font_check.check_epoch()
        except Exception:
            _GUI.logger.debug("字体指纹检查失败", exc_info=True)
            return False
        try:
            self._font_epoch_fp = str(_rep.get("fingerprint") or "")
        except Exception:
            pass
        if not _rep.get("changed"):
            return False
        _add = "、".join(list(_rep.get("added_names") or [])[:5])
        _rm = "、".join(list(_rep.get("removed_names") or [])[:5])
        _parts = []
        if _add:
            _parts.append(f"新增 {_add}")
        if _rm:
            _parts.append(f"移除 {_rm}")
        if selective:
            _changed = {str(x).strip().lower()
                        for x in (list(_rep.get("added_names") or [])
                                  + list(_rep.get("removed_names") or []))
                        if str(x).strip()}
            _n = 0
            try:
                for _tab in (self._config.tabs or {}).values():
                    for _job in (getattr(_tab, "jobs", None) or []):
                        _fonts = {str(x).strip().lower()
                                  for x in (list(getattr(_job, "missing_fonts", []) or [])
                                            + list(getattr(_job, "nonembedded_fonts", []) or []))
                                  if str(x).strip()}
                        if getattr(_job, "cached_pdf", "") and (_fonts & _changed):
                            _job.cached_pdf = ""
                            _n += 1
                        # 字体集合变了：下一次打印前要按新指纹重新查一遍缺字体
                        _job.font_checked = False
                        _job.font_fp = ""
            except Exception:
                _GUI.logger.debug("作废 cached_pdf 引用失败", exc_info=True)
            self._log("🖋 检测到本机字体有变化"
                      + (f"（{'；'.join(_parts)}）" if _parts else "")
                      + (f"：{_n} 个文件会按新字体重新转换（旧 PDF 保留，预览不受影响）"
                         if _n else "：现有 PDF 缓存都没用到这些字体，不必重转"))
            return True
        self._log("🖋 检测到本机字体有变化"
                  + (f"（{'；'.join(_parts)}）" if _parts else "")
                  + "：已作废 PDF 转换缓存，下次打印会按新字体重新转换")
        try:
            _n = _GUI.font_check.purge_pdf_cache()
            if _n:
                self._log(f"🖋 已删除 {_n} 个用旧字体排版的 PDF 缓存")
        except Exception:
            _GUI.logger.debug("清理 PDF 缓存失败", exc_info=True)
        try:
            for _tab in (self._config.tabs or {}).values():
                for _job in (getattr(_tab, "jobs", None) or []):
                    _job.cached_pdf = ""
                    _job.font_checked = False
                    _job.font_fp = ""
                    _job.missing_fonts = []
                    _job.nonembedded_fonts = []
                    _job.bad_font_names = []
        except Exception:
            _GUI.logger.debug("清空 cached_pdf 失败", exc_info=True)
        return True


    def _font_cloud_client(self):
        """构造云端字体库客户端（用本机 token，归属本机 client_id）。

        没配置云端时返回一个「未配置」的客户端：界面照样能打开，只是清单为空、
        按钮禁用 —— 不让「没开云端」变成第二个崩溃点。
        """
        cfg = self._config
        token = (getattr(cfg, "cloud_device_token", "") or "").strip() \
            or (getattr(cfg, "cloud_token", "") or "").strip()
        return _GUI.font_cloud.FontCloud(getattr(cfg, "cloud_api_url", "") or "", token,
                                    self._local_client_id())

    def _show_cloud_font_notice(self) -> None:
        """启动时的一次性状态栏提示（只读本地清单缓存，不触网、不弹窗）。"""
        try:
            msg = self._font_cloud_client().new_fonts_notice()
        except Exception:
            _GUI.logger.debug("云端字体提示失败", exc_info=True)
            return
        if msg:
            self.statusBar().showMessage(msg, 12000)

    def _on_cloud_font_available(self, payload) -> None:
        """别的设备刚上传了本机在等的字体：说一声 + 丢掉旧清单缓存（不弹模态）。"""
        try:
            data = dict(payload or {})
        except Exception:
            data = {}
        family = str(data.get("family") or data.get("font_id") or "").strip()
        if family:
            self.statusBar().showMessage(
                f"☁ 云端新增字体「{family}」，可在云端字体库一键安装", 12000)
        try:
            self._font_cloud_client().invalidate_catalog()
        except Exception:
            _GUI.logger.debug("云端字体清单缓存清理失败", exc_info=True)
        # 字体库窗开着就顺手刷新那一行（不打断、不弹模态）
        dlg = getattr(self, "_cloud_font_dlg", None)
        try:
            if dlg is not None and dlg.isVisible():
                dlg.reload(force=True)
        except RuntimeError:
            pass
        if bool(getattr(self._config, "cloud_font_auto_install", False)):
            _GUI.QTimer.singleShot(300, self._auto_install_missing)

    def _report_cloud_font_holds(self) -> None:
        """把「本机已经装着」的云端字体 id 报回去（启动一次 + 装完一次）。

        用途：别的设备缺这几个字体时，能看到「已有 N 台设备装着，等上传」。
        只读本地清单缓存；网络调用放后台线程，最多 15s 超时，绝不卡界面。
        """
        try:
            if not bool(getattr(self._config, "cloud_enabled", False)):
                return
            client = self._font_cloud_client()
            if not getattr(client, "configured", False):
                return
            cat = client.cached_catalog()
            ids = _GUI.font_cloud.held_font_ids(cat)
            if not ids:
                return
        except Exception:
            _GUI.logger.debug("云端字体 holds 取清单失败", exc_info=True)
            return

        def _run():
            try:
                client.holds(ids)
            except Exception:
                _GUI.logger.debug("云端字体 holds 上报失败", exc_info=True)

        threading.Thread(target=_run, name="font-cloud-holds", daemon=True).start()

    def _on_auto_upload_done(self, res: dict) -> None:
        res = res or {}
        for _path, name in (res.get("uploaded") or []):
            self._log(f"☁ 已上传本机字体到云端：{name}（别的设备可一键安装）")
        for _path, name in (res.get("skipped") or []):
            self._log(f"☁ 云端已有同一字体，跳过上传：{name}")
        for _path, err in (res.get("failed") or []):
            _GUI.logger.debug("云端字体自动上传失败 %s: %s", _path, err)

    def _auto_upload_wanted_fonts(self) -> None:
        """设置「自动上传云端缺的、本机装着的字体」= 开时，把本机用户字体补给云端。

        只扫当前用户字体目录（系统字体不传、子集不传）；每个 key 本会话只试一次。
        """
        if not bool(getattr(self._config, "cloud_font_auto_upload", False)):
            return
        try:
            w = getattr(self, "_auto_upload_worker", None)
            if w is not None and w.isRunning():
                return
        except RuntimeError:
            pass
        try:
            client = self._font_cloud_client()
            if not getattr(client, "configured", False):
                return
            cat = client.cached_catalog()
            wanted = {str(w.get("key") or "") for w in (cat.get("wants") or [])
                      if isinstance(w, dict) and w.get("status") == _GUI.font_cloud.WANTED}
            wanted.discard("")
            if not wanted:
                return
            tried = getattr(self, "_auto_upload_tried", None)
            if tried is None:
                tried = set()
                self._auto_upload_tried = tried
        except Exception:
            _GUI.logger.debug("云端字体自动上传准备失败", exc_info=True)
            return

        items = []
        try:
            folder = _GUI.font_install._fonts_dir()
            names = sorted(os.listdir(folder))
        except Exception:
            _GUI.logger.debug("本机用户字体目录不可读", exc_info=True)
            return
        for fn in names:
            if len(items) >= 10:
                break
            path = os.path.join(folder, fn)
            try:
                if not os.path.isfile(path) or not _GUI.font_install.is_font_file(path):
                    continue
                if os.path.getsize(path) > 32 * 1024 * 1024:
                    continue
                if _GUI.font_install.is_subset_candidate(path):
                    continue            # 子集永不参与安装，传上去也没用
                table = _GUI.font_install.read_name_table(path) or {}
                full_name = str(table.get(4) or "").strip()
                ps_name = str(table.get(6) or "").strip()
                family = str(table.get(1) or "").strip() or full_name
                if not family:
                    continue
                hit = None
                for value in (family, full_name, ps_name):
                    if not value:
                        continue
                    for cand in _GUI.font_cloud._candidates(_GUI.font_cloud._key(value)):
                        if cand in wanted and cand not in tried:
                            hit = cand
                            break
                    if hit:
                        break
                if not hit:
                    continue
                tried.add(hit)
                items.append((path, {
                    "family": family,
                    "full_name": full_name or family,
                    "ps_name": ps_name,
                    "aliases": json.dumps([_GUI.font_cloud._key(family)], ensure_ascii=False),
                    "status": "ok",
                    "license": "unknown",
                    "source": "auto",
                    "want_keys": json.dumps([hit], ensure_ascii=False),
                }))
            except Exception:
                _GUI.logger.debug("扫描本机字体失败 %s", fn, exc_info=True)
                continue
        if not items:
            return
        worker = _GUI.CloudAutoUploadWorker(items, client, self)
        worker.done.connect(self._on_auto_upload_done)
        worker.finished.connect(worker.deleteLater)
        self._auto_upload_worker = worker
        worker.start()

    def _auto_install_missing(self) -> None:
        """设置「缺字体时自动从云端装」= 开时，后台把可一键装的那几个装掉（默认关）。

        只在字体检查跑完、队列空时触发一次；同一批 key 本会话不重试（失败就等用户去
        云端字体库窗里手动重试），免得下载失败后每次加文件都再来一轮。
        """
        if not bool(getattr(self._config, "cloud_font_auto_install", False)):
            return
        try:
            w = getattr(self, "_auto_install_worker", None)
            if w is not None and w.isRunning():
                return
        except RuntimeError:
            pass
        try:
            client = self._font_cloud_client()
            if not getattr(client, "configured", False):
                return
            cat = client.cached_catalog()
            if not cat or not cat.get("fonts"):
                return
            names: list = []
            jobs: list = []
            for tab in (self._config.tabs or {}).values():
                for job in (getattr(tab, "jobs", None) or []):
                    jobs.append(job)
                    for n in (getattr(job, "missing_fonts", None) or []):
                        n = str(n).strip()
                        if n and n not in names:
                            names.append(n)
            if not names:
                return
            rows = _GUI.cloud_font_dialog.build_rows(names, cat)
            tried = getattr(self, "_auto_install_tried", None)
            if tried is None:
                tried = set()
                self._auto_install_tried = tried
            targets = [r for r in rows
                       if r.get("key") not in tried
                       and r.get("installable") and not r.get("installed")
                       and r.get("status") == _GUI.font_cloud.AVAILABLE]
            if not targets:
                return
            tried.update(r["key"] for r in targets)
            worker = _GUI.CloudAutoInstallWorker(targets, client, self)
            worker.done.connect(lambda res: self._on_auto_install_done(res, jobs))
            worker.finished.connect(worker.deleteLater)
            self._auto_install_worker = worker
            worker.start()
        except Exception:
            _GUI.logger.debug("云端字体自动安装启动失败", exc_info=True)

    def _on_auto_install_done(self, res: dict, jobs: list) -> None:
        res = res or {}
        installed = res.get("installed") or []
        failed = res.get("failed") or []
        if installed:
            try:
                _GUI.font_check.refresh_installed(QFontDatabase.families())
                _GUI.font_check.purge_pdf_cache()
            except Exception:
                _GUI.logger.debug("自动装完刷新字体缓存失败", exc_info=True)
            self._log("☁ 已从云端自动安装字体：" + "、".join(str(x[1]) for x in installed))
            try:
                self._font_recheck_jobs(jobs)
            except Exception:
                _GUI.logger.debug("自动装完重查字体失败", exc_info=True)
            # 装完再报一次 holds：别的设备缺这几个字体时能看到「已有人装着」
            _GUI.QTimer.singleShot(600, self._report_cloud_font_holds)
        for item in failed:
            try:
                self._log(f"⚠ 云端字体自动安装失败：{item[1]}（{item[2]}）")
            except Exception:
                pass
        if res.get("error"):
            _GUI.logger.debug("云端字体自动安装异常: %s", res.get("error"))

    def _open_font_cloud(self, names=None) -> None:
        """☁ 云端字体库窗口（帮助菜单 / 字体详情窗都能进；无缺失也能逛）。"""
        try:
            jobs = self._get_current_jobs() or []
        except Exception:
            jobs = []
        if names is None:
            names = []
            for job in jobs:
                try:
                    miss, _ne, _bad = _GUI._font_help_names(job)
                except Exception:
                    continue
                for n in miss:
                    if n not in names:
                        names.append(n)
        try:
            dlg = _GUI.cloud_font_dialog.CloudFontDialog(
                self, names=names or None, client=self._font_cloud_client(),
                theme_manager=self._theme_manager)
        except Exception:
            _GUI.logger.debug("打开云端字体库失败", exc_info=True)
            return
        self._cloud_font_dlg = dlg
        try:
            dlg.exec()
        finally:
            self._cloud_font_dlg = None
        if dlg.installed_any or dlg.recheck_requested:
            self._font_recheck_jobs(jobs)
            try:
                _GUI.font_check.purge_pdf_cache()
            except Exception:
                _GUI.logger.debug("清 PDF 缓存失败", exc_info=True)
            _GUI.QTimer.singleShot(600, self._report_cloud_font_holds)


    # ──────── 字体缺失检测（2026-10-31 用户需求，见 font_check.py）────────
    # 三件事：
    #   ① 文件用到的字体本机没装 ⇒ 表格文件名标黄 ⚠️（Word 会**静默替换**，字形/字宽变样）
    #   ② 打印前确认一次（自动打印线只记日志、不弹模态 —— 那台机器要能无人值守）
    #   ③ 用户中途装了字体 ⇒ 之前转出来的 PDF 是用替换字体排的，必须作废重转（_init_font_check）

    def _font_theme_colors(self) -> tuple:
        """(背景, 前景)：浅色=浅黄底深黄字；深色=暗黄底亮黄字。"""
        try:
            dark = bool(self._theme_manager
                        and self._theme_manager.effective_theme == _GUI.MODE_DARK)
        except Exception:
            dark = False
        return ((QColor("#4a3d14"), QColor("#ffd66b")) if dark
                else (QColor("#fff3cd"), QColor("#8a6d00")))

    def _font_tip_blocks(self, job) -> list:
        """行 tooltip 里"字体"那几段（纯字符串、不碰控件 ⇒ 验收可以直接跑）。

        三类"缺"分开写，各自给「原因 + 后果 + 怎么办」：
        · 本机没装   → 装字体能救（装上再右键「🔄 重新转换」，提示就没了）
        · PDF 没嵌入 → 装字体救不了（字形不在文件里，只能让生成方重导带字形的 PDF）
        · 名字写坏了 → 装「这个名字」的字体救不了；但转换前会在副本上修成单名，
                       纸面按修好后的字体渲染，源文件仍是坏的
        2026-11-01 现场反馈：原来一句话把两者混成"没嵌入这些字体"，用户既不知道
        该去装字体还是该找生成方，也不知道装字体到底有没有用。
        2026-11-02 现场：装了字体、把文件重新添加一遍提示照旧（转换缓存与字体指纹都命中）
        ⇒ 台词改成指路右键「🔄 重新转换」，那条路径会重新枚举字体并清掉转换缓存。
        """
        _miss = _GUI._font_name_list(getattr(job, "missing_fonts", []))
        _ne = _GUI._font_name_list(getattr(job, "nonembedded_fonts", []))
        _bad = _GUI._font_name_list(getattr(job, "bad_font_names", []))
        blocks = []
        if _ne:
            # 2026-11-18 现场：装好 SimSun 后 tooltip 照旧说「没装 ⇒ 用内置字形代替」，
            # 用户以为装了个寂寞。这里逐个名字标出本机到底装没装：
            # 已装 = 这条只是「文件没带字形」，打印用的是系统字形，纸面不会走样。
            _ne_no = [n for n in _ne[:8] if not _GUI.font_check.is_installed(n)]
            _sys = [n for n in _ne[:8] if _GUI.font_check.uses_system_glyphs(n)]
            _west = [n for n in _ne[:8] if not _GUI.font_check.uses_system_glyphs(n)]
            _lines = []
            for n in _ne[:8]:
                if not _GUI.font_check.is_installed(n):
                    _lines.append(f"· {n}（本机也没装 ⇒ 用内置字形代替）")
                elif _GUI.font_check.uses_system_glyphs(n):
                    _lines.append(f"· {n}（本机已装 ✓ 用系统字形）")
                else:
                    _lines.append(f"· {n}（本机已装 ✓ 西文不替换，用内置等价字形）")
            _head = ("ℹ 这份 PDF 生成时没把字体嵌进文件（只写了字体名，没带字形）—— "
                     "这不是「本机没装」。" if not _ne_no else
                     "⚠ 这份 PDF 生成时没把字体嵌进文件（只写了字体名，没带字形）：")
            if not _ne_no:
                _parts = []
                if _sys:
                    _parts.append("中文/日韩字体本机都装了 ⇒ 打印时用系统字形渲染")
                if _west:
                    _parts.append(_GUI.FONT_NOTE_BUILTIN_GLYPH)
                _what = "；".join(_parts) + "；"
            else:
                _what = ("本机装了的中文/日韩字体 ⇒ " + _GUI.FONT_NOTE_SYSTEM_GLYPH + "（2026-11-01 起）；"
                         "西文不做字形替换；没装的一律用内置字形代替，笔画/字宽可能和屏幕上看到的不同；")
            blocks.append(
                _head + "\n"
                + "\n".join(_lines)
                + ("\n…" if len(_ne) > 8 else "")
                + "\n" + _what
                + "页数、位置、分页不受影响。要纸面与原件完全一致，"
                  "最稳的还是让生成方重新导出「嵌入字体」的 PDF。"
                + ("" if _ne_no else
                   "\n（上面这些本机都装了，不用再装一遍。）"))
        if _miss:
            _cloud_note = ""
            try:
                _fc = self._font_cloud_client()
                _cat = _fc.cached_catalog()
                if _cat:
                    _n_cloud = 0
                    for _m in _fc.match_names(_miss, _cat):
                        if not _m.get("installable"):
                            continue
                        _fam = (_m.get("font") or {}).get("family") or _m.get("raw") or ""
                        if _fam and _GUI.font_check.is_installed(_fam):
                            continue
                        _n_cloud += 1
                    if _n_cloud:
                        _cloud_note = ("\n☁ 云端有 %d 个可一键装：帮助 → ☁ 云端字体库…"
                                       % _n_cloud)
            except Exception:
                _GUI.logger.debug("tooltip 云端标记失败", exc_info=True)
            blocks.append(
                "⚠ 本机没装这些字体：\n"
                + "\n".join(f"· {n}" for n in _miss[:8])
                + ("\n…" if len(_miss) > 8 else "")
                + "\n转换/打印时会用相近字体替换，字形、字宽、换行可能变样。\n"
                  "右键这份文件 → 🖋 字体缺失详情… 可以把字体名一键复制、直接装字体文件；\n"
                  "装上后在那里面点「已装好，重新检查」，或右键 → 🔄 重新转换。\n"
                  "注意：几十 KB 的字体多半是从 PDF 里抽出来的子集（只含那份文件用到的字），"
                  "或干脆是别的字体改名冒充的 —— 装上也救不了别的文件。"
                + _cloud_note)
        if _bad:
            # 第三类（2026-11-25）：名字本身就被写坏了，装「黑体;黑体」这个字体永远救不了 ——
            # 必须跟「本机没装」分开说，否则用户会照着名字去搜这个不存在的字体，装完告警还挂着。
            # 2026-11-25 追加：转换前 converter 会在副本上修成单名，纸面不再回落；源文件仍坏的。
            # 2026-11-30：CSS 变量名（var(--…)）没有可修的族名，不能再说「会自动修正副本」。
            _bad_is_sep = any(_GUI.font_check.is_broken_family_name(n) for n in _bad)
            _bad_is_css = any(_GUI.font_check.is_css_var_family_name(n) for n in _bad)
            _bad_txt = "⚠ 文件里的字体名写坏了"
            if _bad_is_sep:
                _bad_txt += "（打印时会自动修正副本）"
            _bad_txt += (":\n" + "\n".join(f"· {n}" for n in _bad[:8])
                         + ("\n…" if len(_bad) > 8 else ""))
            if _bad_is_sep:
                _bad_txt += (
                    "\n这是生成 docx 的软件写进去的：正常 Word 只写单个字体名（「黑体」），"
                    "不会写成「黑体;黑体」。\n"
                    "打印时本工具会先在副本上把它修成「黑体」再交给 Word，纸面不受影响；"
                    "源文件本身仍是坏的，别的软件打开可能整篇回落默认字体"
                    "（本机实测不修直接用 Word 转 ⇒ 整篇宋体）。\n"
                    "装「黑体;黑体」这个名字的字体救不了（不存在这个名字）；要装的是修好后的「黑体」，"
                    "本机没装时请按上面「本机没装」那条补。")
            if _bad_is_css:
                _bad_txt += (
                    "\n其中 var(--…) 是网页/HTML 转 docx 时抄进来的 CSS 变量，不是字体名："
                    "Word 永远匹配不上、整篇回落默认字体，装任何字体都救不了；"
                    "本工具也不会为它上报云端字体需求。")
            _bad_txt += (
                "\n想彻底修好源文件：打开这份 docx → 全选（Ctrl+A）→ 字体框里重选一次字体 → 另存，"
                "再重新加进来；或让对方用 Word 重新导出。")
            blocks.append(_bad_txt)
        return blocks

    def _queue_font_checks(self, jobs: list, tab_key: str = "") -> None:
        """给新加进来的文件排一次字体检查（只查能静态查的格式：.docx / .pdf）。

        查不了的（图片/TXT/MD/旧 .doc）就地标 `font_checked=True`：它们要么没有字体概念，
        要么得靠 COM 才拿得到（`<w:font>` 只存在于 docx 里）—— 标掉才不会每次加文件都重排队。

        2026-11-15 现场：18:38 装完字体、18:43 加文件仍然报「本机没装」——
        `refresh_installed()` 全仓只有右键「🔄 重新转换」那条路会调，进程内快照还是
        启动那一刻的。这里补一次**节流枚举**（GDI 全量约 10 ms，别每个文件都来一趟）。
        """
        try:
            _now = time.monotonic()
            _last = float(getattr(self, "_font_refresh_at", 0.0) or 0.0)
            if _now - _last >= 0.5:
                self._font_refresh_at = _now
                _GUI.font_check.refresh_installed(QFontDatabase.families())
        except Exception:
            _GUI.logger.debug("字体枚举刷新失败（沿用旧快照）", exc_info=True)
        try:
            fp = _GUI.font_check.fonts_fingerprint()
        except Exception:
            return
        queue = getattr(self, "_font_check_queue", None)
        if queue is None:
            queue = []
            self._font_check_queue = queue
        queued = {p for p, _k in queue}
        running = getattr(self, "_font_check_worker", None)
        if running is not None:
            try:
                if running.isRunning():
                    queued |= set(getattr(running, "_paths", []) or [])
            except RuntimeError:
                pass
        added = 0
        for job in (jobs or []):
            path = getattr(job, "file_path", "") or ""
            if not path:
                continue
            try:
                ok = _GUI.font_check.checkable(path)
            except Exception:
                ok = False
            if not ok:
                job.font_checked = True
                job.missing_fonts = []
                job.nonembedded_fonts = []
                job.bad_font_names = []
                job.font_fp = fp
                continue
            if getattr(job, "font_checked", False) and getattr(job, "font_fp", "") == fp:
                continue
            if path in queued:
                continue
            queued.add(path)
            queue.append((path, tab_key or ""))
            added += 1
        if added:
            self._pump_font_checks()

    def _pump_font_checks(self) -> None:
        """把排队的路径**一次性**交给一个后台线程（同时只跑一个，避免线程爆炸）。"""
        try:
            w = getattr(self, "_font_check_worker", None)
            if w is not None and w.isRunning():
                return
        except RuntimeError:
            pass
        queue = getattr(self, "_font_check_queue", None) or []
        if not queue:
            # 这一批查完了：如果用户开了「缺字体时自动从云端装」，后台装掉能装的那几个
            _GUI.QTimer.singleShot(0, self._auto_install_missing)
            return
        batch = list(queue)
        self._font_check_queue = []
        try:
            fp = _GUI.font_check.fonts_fingerprint()
        except Exception:
            fp = ""
        w = _GUI.FontCheckWorker([p for p, _k in batch], fp, self)
        w.checked.connect(self._on_font_checked)
        w.finished.connect(self._pump_font_checks)
        w.finished.connect(w.deleteLater)   # 每批一个线程对象，别攒着
        self._font_check_worker = w
        w.start()

    def _on_font_checked(self, file_path: str, missing: list, fp: str,
                         nonembedded: list | None = None,
                         bad_names: list | None = None) -> None:
        """后台查完一份 → 回写任务对象，**只重画受影响的那一行**（整表重建会丢选区）。

        `nonembedded`：PDF 里没有字形数据的字体 —— 这时"缺"不是本机没装，而是文件没嵌入，
        打印时只能被替换（查看器有东方字体包所以屏幕上正常）。日志要分开说，别让人误以为
        装了字体就能解决。
        `bad_names`：文件里字体名被写成列表（`黑体;黑体`）—— Word 认不出、回落默认字体；
        转换前 converter 会在副本上修成单名，所以纸面不受影响，但装「黑体;黑体」这个名字的
        字体救不了。只提示、不拦截（2026-11-25）。
        """
        try:
            # 注意：这里不能拿 missing ∩ nonembedded 当"未嵌入"清单 —— 字体装上了 missing 就空了，
            # 可"文件没嵌入"这件事照样成立（2026-11-01 现场：STSong 已装，PDF 仍未嵌入）。
            _ne_names = [str(x) for x in (nonembedded or []) if str(x).strip()]
            _bad_names = [str(x) for x in (bad_names or []) if str(x).strip()]
            _dropped: list = []      # 因字体名写坏而作废旧缓存 PDF 引用的文件（下面记日志）
            hits = []
            for key, tab in (self._config.tabs or {}).items():
                for idx, job in enumerate(getattr(tab, "jobs", None) or []):
                    if (getattr(job, "file_path", "") or "") != file_path:
                        continue
                    # 两种"缺"分开存：本机没装的（能靠装字体救）与 PDF 自身没嵌入的
                    # （装字体也救不了）—— tooltip 要按这两条分别说话，混在一起就有歧义。
                    job.missing_fonts = [str(x) for x in (missing or []) if str(x).strip()]
                    job.nonembedded_fonts = [str(x) for x in (nonembedded or []) if str(x).strip()]
                    job.bad_font_names = [str(x) for x in (bad_names or []) if str(x).strip()]
                    # 旧版本按「回落字体」转出来的缓存 PDF 不能再用（见 drop_stale_pdf_…）
                    if _GUI.drop_stale_pdf_for_broken_fonts(job):
                        _dropped.append(job)
                    job.font_checked = True
                    job.font_fp = fp or ""
                    if key == self._current_tab:
                        hits.append((idx, job))
            for idx, job in hits:
                try:
                    self._fill_table_row(idx, job)
                except Exception:
                    _GUI.logger.debug("刷新字体检出行失败", exc_info=True)
            _name = os.path.basename(file_path)
            if _ne_names:
                _names = "、".join(str(x) for x in _ne_names[:5])
                _more = f" 等 {len(_ne_names)} 种" if len(_ne_names) > 5 else ""
                self._log(f"🖋 {_name} 这份 PDF 生成时没把字体嵌进文件：{_names}{_more}"
                          "（本机装了这个字体会自动用它渲染；没装则用内置字形代替）")
            _miss_only = [str(x) for x in (missing or []) if str(x).strip()]
            if _miss_only:
                _names = "、".join(_miss_only[:5])
                _more = f" 等 {len(_miss_only)} 种" if len(_miss_only) > 5 else ""
                self._log(f"🖋 {_name} 用到本机没有的字体：{_names}{_more}"
                          "（转换/打印会被相近字体替换，装上字体后重新添加文件即可）")
            if _bad_names:
                _names = "、".join(_bad_names[:5])
                _more = f" 等 {len(_bad_names)} 种" if len(_bad_names) > 5 else ""
                self._log(f"🖋 {_name} 文件里的字体名写坏了：{_names}{_more}"
                          "（Word 认不出这种名字；打印时会自动修正副本，源文件仍是坏的，"
                          "只提示不拦打印。要改就在 Word 里全选重设字体后另存）")
            for _job in _dropped:
                self._log(f"♻ {os.path.basename(_job.file_path)} 的缓存 PDF 是旧字体名写坏时"
                          "转出来的（整篇回落字体），已作废 —— 下次打印会按修正后的副本重转")
        except Exception:
            _GUI.logger.debug("字体检出回写失败", exc_info=True)

    def _open_font_help(self, rows) -> None:
        """右键 → 🖋 字体缺失详情…（2026-11-15 用户需求：字体名要能复制、字体文件要能一键装）。"""
        try:
            jobs = self._get_current_jobs() or []
        except Exception:
            jobs = []
        picked = [jobs[r] for r in (rows or []) if 0 <= int(r) < len(jobs)]
        if not picked:
            return
        try:
            dlg = _GUI.FontHelpDialog(self, picked, cloud=self._font_cloud_client(),
                                 theme_manager=self._theme_manager)
        except Exception:
            _GUI.logger.debug("打开字体详情窗失败", exc_info=True)
            return
        dlg.exec()
        if dlg.recheck_requested or dlg.installed_any:
            self._font_recheck_jobs(picked)
            # 手动装了字体文件也算「装完一次」：报一次 holds，别的设备能看到已有人持有
            if dlg.installed_any:
                _GUI.QTimer.singleShot(600, self._report_cloud_font_holds)

    def _font_recheck_jobs(self, jobs) -> None:
        """重新枚举本机字体，再重查这一批文件的字体提示（装完字体后走这条路）。"""
        try:
            _GUI.font_check.refresh_installed(QFontDatabase.families())
        except Exception:
            _GUI.logger.debug("字体枚举刷新失败", exc_info=True)
        self._font_refresh_at = time.monotonic()   # 别让 _queue_font_checks 立刻再枚举一遍
        try:
            all_jobs = self._get_current_jobs() or []
        except Exception:
            all_jobs = []
        rows: list = []
        fresh: list = []
        for job in (jobs or []):
            try:
                job.font_checked = False
                job.font_fp = ""
            except Exception:
                continue
            try:
                idx = all_jobs.index(job)
            except ValueError:
                continue
            rows.append(idx)
            fresh.append(job)
        if fresh:
            self._queue_font_checks(fresh, tab_key=self._current_tab)
            for idx in rows:
                try:
                    self._fill_table_row(idx, all_jobs[idx])
                except Exception:
                    _GUI.logger.debug("刷新字体检出行失败", exc_info=True)
            self._log("🖋 已按当前已装字体重查 %d 个文件的字体提示" % len(fresh))

    def _font_gate(self, flat_jobs: list, interactive: bool = True) -> bool:
        """打印前拦一道：这批文件里有**本机确实没装**的字体就问一句。返回 False = 用户取消。

        两种"缺"要分开讲，别混成一句话：
          · `.docx` 缺字体＝本机没装这个字体，Word 转换时会静默替换（排版真的会变）；
          · `.pdf` 没嵌入字体＝文件里只有字体名、没有字形数据，**本机又没装** ⇒ 谁渲染谁替
            （查看器自带东方字体包所以屏幕上正常，我们走 MuPDF 光栅化就换成内置兜底字形）。
        所以这里**查源文件、不查转换后的 PDF**（对 docx 而言）：转换出来的 PDF 里写的已经是
        替换后的字体名 —— 查它永远查不出缺字体。

        2026-11-22 现场：`C++第四次作业(1).pdf` 只有两页的 SimSun 没嵌字形，本机却装着
        SimSun（`system_fonts` 给 MuPDF 装了 CJK 回调，按本机字形渲染，纸面与原件一致）。
        表格行按设计不标黄，点开始打印却弹「字体缺失」——同一件事两套判据。现在闸门与表格行
        （`_fill_table_row` 的 `_ne_all_ok`）用**同一口径**：文件没带字形、本机装着 ⇒ 不拦，
        只记一行日志；只有「本机确实没有」的字体才提醒。
        """
        # 会话中途装了/删了字体：旧缓存是按替换字体排的版 ⇒ 只作废这些文件的
        # cached_pdf 引用（**不删文件**：删了预览就再也打不开，2026-11-11 现场）。
        try:
            self._font_sync_epoch(selective=True)
        except Exception:
            _GUI.logger.debug("打印前字体指纹比对失败", exc_info=True)
        try:
            fp = _GUI.font_check.fonts_fingerprint()
        except Exception:
            fp = ""
        # [(显示名, 要提醒的字体名列表, 是不是 PDF, 其中没嵌入的字体名小写集合)]
        entries: list = []
        _settled: list = []     # 没带字形但本机装着：不拦，放行时只记一行日志
        _broken: list = []      # 字体名写坏了（装这个名字的字体救不了）⇒ 只记日志，不拦
        for job in (flat_jobs or []):
            path = getattr(job, "file_path", "") or ""
            if not path:
                continue
            need = not (getattr(job, "font_checked", False)
                        and getattr(job, "font_fp", "") == fp)
            if need:
                try:
                    if _GUI.font_check.checkable(path):
                        _rep = _GUI.font_check.check_file(path)
                        job.missing_fonts = list(_rep.get("missing") or [])
                        # 写坏的字体名也要顺手回写（它不属于「缺」，但详情窗/行 tooltip 要显示）
                        job.bad_font_names = [str(x) for x in (_rep.get("bad_font_names") or [])
                                              if str(x).strip()]
                        # 旧版本按回落字体转出来的缓存 PDF 不能拿去打（否则界面说「自动修正」、
                        # 纸面仍是宋体）⇒ 清掉引用，PrintWorker 会按修好的副本现转一次。
                        if _GUI.drop_stale_pdf_for_broken_fonts(job):
                            self._log(f"♻ {job.display_name or os.path.basename(path)} 的缓存 PDF "
                                      "是旧字体名写坏时转的，已作废，本次会按修正后的副本重转")
                except Exception:
                    _GUI.logger.debug("打印前字体检查失败: %s", path, exc_info=True)
                job.font_checked = True
                job.font_fp = fp
            _is_pdf = path.lower().endswith(".pdf")
            _ne: set = set()
            _ne_names: list = []
            if _is_pdf:
                try:                    # 只在 PDF 上多读一次，0.02s 量级
                    _ne_names = list(dict.fromkeys(
                        str(x) for x in _GUI.font_check.pdf_nonembedded_fonts(path)
                        if str(x).strip()))
                    _ne = {x.strip().lower() for x in _ne_names}
                    # 顺手回写，让表格 tooltip 与闸门口径一致（行不会重画也不影响，下次重画即对齐）
                    job.nonembedded_fonts = list(_ne_names)
                except Exception:
                    _ne, _ne_names = set(), []
            # 与表格行（_fill_table_row 的 _ne_all_ok）**同一判据**：文件没带字形、但本机
            # 字体都装着 ⇒ system_fonts 用本机字形渲染，纸面和原件一致，没有要修的东西，
            # 不拦也不弹。真正要提醒的只有「本机确实没有」的字体。
            # 2026-11-22 现场：SimSun 只在两页没嵌字形、本机却装着，行上不标黄，开打却弹框。
            _missing_fonts = _GUI._font_name_list(getattr(job, "missing_fonts", []))
            _ne_bad = [n for n in _ne_names if not _GUI.font_check.is_installed(n)]
            _bad_names = [str(x).strip() for x in (getattr(job, "bad_font_names", []) or [])
                          if str(x).strip()]
            _show = list(dict.fromkeys(_missing_fonts + _ne_bad))
            if not _show:
                if _ne_names:
                    _settled.append(job.display_name or os.path.basename(path))
                if _bad_names:
                    # 名字被写坏 ⇒ Word 认不出。转换前会修副本，拦下来也没意义
                    # （拦了 Word 照样能打），所以只记一行日志，不进 entries。
                    _broken.append(job.display_name or os.path.basename(path))
                continue
            # 用 list 而不是按显示名做 key：同名文件（两个「作业(1).docx」）不许互相顶掉
            entries.append((job.display_name or os.path.basename(path), _show, _is_pdf, _ne))
        for _name in _broken:
            self._log("ℹ " + str(_name) + "：文件里的字体名写坏了（如 黑体;黑体），"
                      "Word 认不出；打印时会自动修正副本，不拦打印。"
                      "要改就在 Word 里全选重设字体后另存。")
        if not entries:
            for _name in _settled:
                self._log("ℹ " + str(_name) + "：PDF 没把字体嵌进文件，但本机装着"
                          "（中文用系统字形、西文用内置等价字形），不提示、不拦。")
            return True

        def _all_nonembedded(_job_fonts, _ne) -> bool:
            return bool(_ne) and all(str(f).strip().lower() in _ne for f in _job_fonts)

        lines = []
        for name, fonts, _is_pdf, _ne in entries[:6]:
            _tag = "（PDF 未嵌入字体）" if (_is_pdf and _all_nonembedded(fonts, _ne)) else ""
            lines.append(f"· {name}{_tag}：{'、'.join(str(f) for f in list(fonts)[:4])}"
                         + (f" 等 {len(fonts)} 种" if len(fonts) > 4 else ""))
        if len(entries) > 6:
            lines.append(f"…共 {len(entries)} 个文件")
        detail = "\n".join(lines)
        _pure_pdf = all(_is_pdf and _all_nonembedded(fonts, _ne)
                        for _n, fonts, _is_pdf, _ne in entries)
        if _pure_pdf:
            self._log("⚠ 下列 PDF 没把字体嵌进文件、本机也没装（打印时用内置字形代替）：\n"
                      + detail)
            _title = "PDF 没有嵌入字体"
            _intro = ("以下 PDF 生成时没有把字体嵌进文件里（文件里只有字体名，没有字形数据）：\n\n"
                      + detail
                      + "\n\n打印时只能用替代字形 —— 你在 PDF 查看器里看是正常的，是因为查看器"
                        "自带那套字体；本工具走光栅化渲染，会换成另一套字形，所以纸上的字体"
                        "可能和你屏幕上看到的不同。\n"
                        "页数、位置、分页不受影响，只是字形不同。\n"
                        "想让纸面完全一致：让生成方重新导出「嵌入字体」的 PDF，或先把上面这些"
                        "字体装到本机再打（装了以后中文按本机字形渲染）。\n\n仍要继续打印吗？")
        else:
            self._log("⚠ 本机缺少下列字体（转换/渲染时会被相近字体替换，排版可能有出入）：\n"
                      + detail)
            _title = "缺少字体"
            _intro = ("以下文件用到了本机没有安装的字体：\n\n" + detail
                      + "\n\nWord 转换 PDF 时会用相近字体替换（PDF 则看生成方有没有把字体嵌进去），"
                        "打印结果的字形/字宽/换行可能与该文件原样不同。\n"
                        "装好字体后重新添加文件（或重新转换）即可消除此提示。\n\n仍要继续打印吗？")
        if not interactive:
            # 自动打印线（云端自动开始 / 无障碍预约 / 空闲补打）**不许**弹模态：
            # 无人值守时一个等不到人点的对话框能把整条队列堵到第二天。
            self._log("▶ 自动打印任务：已记录字体问题，继续打印")
            return True
        reply = _GUI.QMessageBox.question(
            self, _title, _intro,
            _GUI.QMessageBox.Yes | _GUI.QMessageBox.No, _GUI.QMessageBox.No,
        )
        if reply != _GUI.QMessageBox.Yes:
            self._log("🛑 用户取消打印：文件缺少字体")
            return False
        return True
