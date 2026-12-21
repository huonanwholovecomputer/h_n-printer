"""
converter.py — 通用文件转换器 UniversalConverter
将所有可打印文件格式统一转换为 PDF，支持:
  - TXT / CSV  → reportlab
  - 图片 (JPG/PNG/BMP/GIF/WEBP/TIFF) → reportlab
  - Markdown    → markdown → HTML → pdfkit (wkhtmltopdf)
  - Office 文档 → LibreOffice 无头模式
"""

from __future__ import annotations

import atexit
import base64
import contextvars
import logging
import os
import platform
import queue
import re
import shutil
import subprocess
import sys
import tempfile
import threading
import time
from typing import Callable
from urllib.parse import unquote

logger = logging.getLogger(__name__)
com_err_logger = logging.getLogger("com.error")

# 2026-12：把「是否云端来源」经 contextvar 传给 COM 引擎函数，**不改变**
# `_convert_via_word_com(file, out)` / `_convert_via_wps_com(file, out)` 的调用签名
# （老测试桩/外部调用 monkeypatch 都是两参数；加关键字参数会把它们全部打挂）。
_OFFICE_FROM_CLOUD = contextvars.ContextVar("hn_office_from_cloud", default=False)


class office_source_scope:
    """`with office_source_scope(from_cloud): _convert_via_word_com(src, out)`。"""

    def __init__(self, from_cloud: bool):
        self._from_cloud = bool(from_cloud)
        self._token = None

    def __enter__(self):
        self._token = _OFFICE_FROM_CLOUD.set(self._from_cloud)
        return self

    def __exit__(self, exc_type, exc, tb):
        if self._token is not None:
            _OFFICE_FROM_CLOUD.reset(self._token)
        return False

# Office COM/RPC 失联的 HRESULT（2026-11-24 日志体检：7 天 389 条，业务日志只认 2 条）。
#   -2147023174 / 0x800706BA  RPC_S_SERVER_UNAVAILABLE —— 服务端（WINWORD/WPS）没了
#   -2147023170 / 0x800706BE  RPC_S_CALL_FAILED         —— 调用中途断
#   -2147417848 / 0x80010108  RPC_E_DISCONNECTED        —— 对象存在但连接断了
#   -2147023179 / 0x800706B5  RPC_S_UNKNOWN_AUTHN_SERVICE
#   -2147418111 / 0x80010001  RPC_E_CALL_REJECTED       —— 实例忙（通常自带重试）
_RPC_LOST_CODES = frozenset({
    -2147023174, -2147023170, -2147417848, -2147023179, -2147418111,
})
_RPC_LOST_NAMES = ("RPC_S_SERVER_UNAVAILABLE", "RPC_S_CALL_FAILED",
                   "RPC_E_DISCONNECTED", "RPC_S_UNKNOWN_AUTHN_SERVICE",
                   "RPC 服务器不可用", "0x800706ba", "0x800706be",
                   "0x80010108", "0x800706b5")


def _rpc_error_code(exc: BaseException) -> int:
    """从 pywintypes.com_error 里取 HRESULT（取不到返回 0）。"""
    for attr in ("hresult", "args"):
        val = getattr(exc, attr, None)
        if attr == "args":
            if val:
                val = val[0]
            else:
                continue
        try:
            if isinstance(val, int):
                return int(val) if int(val) < 0 else int(val) - (1 << 32)
        except (TypeError, ValueError):
            continue
    return 0


def is_rpc_lost(exc: BaseException) -> bool:
    """这个异常是不是「Office COM 实例失联」（而不是坏文档）。

    用途（本批只用于**分类与记录**，恢复策略见 P1-1）：坏文档抛的是
    `RuntimeError: docx 直转产物无效` / `Package not found` / `Bad CRC-32` 之类，
    它们不该被当成实例失联去重建池实例；反过来 0x800706BA 也不该被当成坏文档。
    """
    if exc is None:
        return False
    if _rpc_error_code(exc) in _RPC_LOST_CODES:
        return True
    text = f"{type(exc).__name__}: {exc}"
    return any(name in text for name in _RPC_LOST_NAMES)


def _com_uninitialize_quietly() -> None:
    """反初始化当前线程的 COM（吞掉异常，绝不影响主流程）。

    P1（审计 2026-12）：pywin32 的 `pythoncom.CoInitialize()` **返回 None**，
    不是 S_OK(0)。因此历史写法 `if com_init == 0: CoUninitialize()` 的条件恒为 False，
    所有正常路径永不反初始化（当前靠避免重复初始化不崩，属巧合）。
    统一改为无条件配对，与 `start_word_warmup` 的 finally 写法一致。
    """
    try:
        import pythoncom
        pythoncom.CoUninitialize()
    except Exception as e:  # 重复反初始化 / 未初始化 → 忽略
        logger.debug(f"CoUninitialize 忽略异常: {e}")


def _engine_probe_disabled() -> bool:
    """`HN_NO_ENGINE_PROBE=1` ⇒ 引擎探测直接判"不可用"（不碰 exe、更不碰 COM）。

    给测试/CI 的硬闸门：run_all.py 会对每个脚本注入该变量，保证**任何**测试构造
    MainWindow / 调 get_available_engines() 都不会启动或附着 Office。
    """
    return (os.environ.get("HN_NO_ENGINE_PROBE") or "").strip().lower() in (
        "1", "true", "yes", "on")


def _dispatch_ex(prog_id: str):
    """用 `DispatchEx` 创建**私有** Office COM 实例（本项目唯一允许的启动方式）。

    为什么不能 Dispatch（2026-10-24 现场事故）：Word/WPS 是单实例 COM 服务器，
    机器上已有用户打开的实例时 `Dispatch` 会**附着**到它；随后 `Quit()` / `Visible=False`
    直接作用在用户的文档上 —— 一次"探测 Word 装没装"就能把用户正在编辑的 Word 关掉。
    `DispatchEx` 强制新进程，生命周期完全归本程序，用户实例不受影响。
    """
    import win32com.client
    return win32com.client.DispatchEx(prog_id)


# ============================================================
# 多引擎转换缓存
# ============================================================

# 引擎可用性缓存 (None=未检测, True=可用, False=不可用)
_engine_cache: dict[str, bool | None] = {
    "word": None,
    "wps": None,
}

# WPS COM ProgID 缓存 (检测到可用时记录)
_wps_progid: str | None = None

# Word COM 后台预热
_warm_word_thread: threading.Thread | None = None
_warm_word_running = False


# ============================================================
# Office COM 自动化安全（S1-04）
# ============================================================
#
# 威胁模型：Office 文档可以带 VBA 宏（.docm/.doc 甚至改后缀的 .docx）。用 COM 打开时
# 默认会**执行**宏（Document_Open / AutoOpen），或者在「禁用宏」提示背后仍可能跑
# 连接/字段更新（DDE、远程模板、外部链接）—— 打印机是长期在线的、以管理员身份跑的
# 终端，云端来的文档由顾客控制内容，绝不能获得这条执行路径。
#
# 这条链上有两个独立的控制点，缺一不可：
#   ① 打开前收紧 COM 实例：Visible=False（不弹主窗）、DisplayAlerts=0（吞掉所有模态框，
#      包括「是否启用宏」——否则自动化会挂在没人点的对话框上）、
#      AutomationSecurity=3（msoAutomationSecurityForceDisable，**禁用所有宏**）、
#      Options.UpdateLinksAtOpen=False（不更新外部链接/远程模板/DDE 字段）；
#   ② **云端来源的 Office 文档不交给 Word/WPS**：直接走 LibreOffice 无头转换
#      （它不执行 VBA，见 `_convert_office_to_pdf(from_cloud=True)`）。
# 只做 ① 是不够的：任何 Office COM 版本差异/注册表策略都可能让宏重新可用。

# MsoAutomationSecurity 枚举：3 = msoAutomationSecurityForceDisable（禁用所有宏，不提示）
MSO_AUTOMATION_SECURITY_FORCE_DISABLE = 3

# 只有这些扩展名会走 **Word/WPS 文档** COM（表格 .xls/.xlsx 走 Excel/WPS 表格 COM，
# 见 `xlsx_printer.py`；.ppt/.pptx 仍只走 LibreOffice）。云端来源的表格同样强制 LibreOffice。
# `.wps` 是 WPS Office 自己的老格式（OLE 复合文档，实测 WPS COM Documents.Open 可直接打开并
# 导出 PDF；Word 打不开它，LibreOffice 也能读但版式可能走样）。默认固定 WPS 优先，见
# `_convert_office_to_pdf`。
# `.rtf` 是通用富文本（Word/WPS/LibreOffice 都能直接打开）；本地按作者程序优先 Word/WPS，
# 云端来源照旧强制 LibreOffice。
COM_OFFICE_EXTS = (".doc", ".docx", ".wps", ".rtf")

# ── S2-03：Office 转换沙箱（默认关闭；默认值必须是 False）──
# 开启后，**本地** .doc/.docx 的 Word/WPS COM 转换改到 Job Object 隔离 worker 里跑
# （office_sandbox.py + convert_worker.py）。默认关闭的原因：它改的是"每一单 Word"的
# 主链路，必须先在真机（Word/WPS/LibreOffice 三引擎）逐项验证再打开。打开方式：
#   ① 客户端配置 conversion_sandbox=true（GUI 启动时调 set_office_sandbox）；
#   ② 环境变量 HN_OFFICE_SANDBOX=1（现场调试/验收用，优先级最高）。
_office_sandbox_enabled = False


def set_office_sandbox(enabled: bool) -> None:
    """设置进程级沙箱开关（GUI 启动时按配置调用）。"""
    global _office_sandbox_enabled
    _office_sandbox_enabled = bool(enabled)


def office_sandbox_enabled() -> bool:
    """生效值：环境变量可强制开关（1/0），否则用配置项。"""
    env = (os.environ.get("HN_OFFICE_SANDBOX") or "").strip().lower()
    if env in ("1", "true", "yes", "on"):
        return True
    if env in ("0", "false", "no", "off"):
        return False
    return bool(_office_sandbox_enabled)


def should_sandbox(file_path: str, from_cloud: bool = False) -> bool:
    """该文件本次转换是否走沙箱：只有**本地**的 .doc/.docx（COM 引擎）才需要。

    · 云端文件默认在 S1-04 已强制 LibreOffice（无宏执行路径），不必再套 COM 沙箱；
      ⚠ 2026-10-26 隐式规则的唯一例外（管理员自打 + 管理员上传）会在**主进程**直接跑 COM，
      **不经过 Job Object 沙箱**（S2-03 的沙箱本来就只覆盖本地
      .doc/.docx；真机验证也证明它对 Word/WPS 基本无效）。要连它一起套，得把
      `allow_cloud_com` 传进来并重做 S2-03 的口径 —— 本批刻意没做；
    · xls/xlsx/ppt/pptx 本来就只走 LibreOffice 子进程（独立进程、无宏），不套；
      （2026-11-02 起本地 xls/xlsx 改走 Excel/WPS 表格 COM，与 Word 同一类风险来源；
       但 S2-03 沙箱只实现了 Word 文档路径，表格这边**尚未**接进沙箱 —— 刻意保持
       `should_sandbox("a.xlsx") == False`，别让 worker 去跑它不认识的转换。）
    · 开关关闭 ⇒ 恒 False（对存量行为零影响）。

    ⚠ **worker 内部恒 False**（2026-10-25 真机验证后修）：沙箱 worker 是父进程用
    `subprocess` 起的，会继承 `HN_OFFICE_SANDBOX=1`；若不做闸门，worker 里的转换又会判定
    "需要沙箱" ⇒ 再起一个 worker ⇒ 无限套娃（实测 11.5 s 内 79 个并发 `convert_worker`，
    最终超时失败）。所以 worker 一律带 `HN_OFFICE_SANDBOX_CHILD=1`，这里见到它就是
    "我已经在沙箱里了，直接转"。
    """
    if (os.environ.get("HN_OFFICE_SANDBOX_CHILD") or "").strip().lower() in (
            "1", "true", "yes", "on"):
        return False
    return (not from_cloud) and ext_of(file_path) in COM_OFFICE_EXTS and office_sandbox_enabled()


def _harden_office_com_app(app, label: str, quiet: bool = False) -> dict[str, bool]:
    """在 `Documents.Open` **之前**把 Word / WPS 的 COM 实例收紧到「不执行宏、不弹窗、不更新链接」。

    返回 `{设置项: 是否真的生效}`，并把它写进日志 —— 属性在某种 Office 版本上不存在时
    不谎报成功（`try/except` 逐项记录）。调用方只需调用，不需要判断返回值。

    `quiet=True` 只把结果日志降到 DEBUG：转换实例池里**每转一份文件都要重新收紧一次**
    （常驻实例不等于可以放松），逐份刷 INFO 会把日志淹掉；真出错（属性取不到）仍走
    `logger.warning`，不会被静音。

    WPS 的实际行为（如实记录，别在文档里夸大成"和 Word 完全一样"）：
      · `Visible` / `DisplayAlerts` —— WPS 的 COM 对象模型是 Word 的克隆，这两个一直可用；
      · `AutomationSecurity`（=3 禁用所有宏）—— 新版本 WPS 提供该属性，老版本可能没有；
        取不到时**这一项在 WPS 侧不生效**，宏拦截退回到 WPS 自身的宏安全级别设置
        （界面「信任中心」/ 注册表项，本程序不越权去改用户的安全策略）；
      · `Options.UpdateLinksAtOpen` —— 同上，取不到时只是不主动关链接更新。
    因此**顾客上传的云端文档根本不会走到这里**（强制 LibreOffice）；这里服务的是用户自己
    从本地拖进来的文件，以及「管理员自打 + 管理员上传」那一条隐式放行路径（2026-10-26）——
    出问题时都能追溯到具体文件，而宏仍被上面两条挡住（Word 侧全生效，WPS 侧尽力而为 +
    新版本生效）。
    """
    applied: dict[str, bool] = {}

    try:
        app.Visible = False
        applied["Visible=False"] = True
    except Exception as e:
        applied["Visible=False"] = False
        logger.debug(f"{label}: Visible=False 未生效 ({e})")

    try:
        app.DisplayAlerts = 0          # wdAlertsNone：不弹任何模态框
        applied["DisplayAlerts=0"] = True
    except Exception as e:
        applied["DisplayAlerts=0"] = False
        logger.debug(f"{label}: DisplayAlerts=0 未生效 ({e})")

    # msoAutomationSecurityForceDisable：**禁用所有宏**（不提示、不执行）
    try:
        app.AutomationSecurity = MSO_AUTOMATION_SECURITY_FORCE_DISABLE
        applied["AutomationSecurity=3"] = True
    except Exception as e:
        applied["AutomationSecurity=3"] = False
        logger.warning(f"{label}: AutomationSecurity=3 未生效（该版本 COM 无此属性）: {e}")

    # 打开时不更新外部链接（远程模板 / DDE / 外链字段）—— 否则打开动作本身就会出网
    try:
        app.Options.UpdateLinksAtOpen = False
        applied["Options.UpdateLinksAtOpen=False"] = True
    except Exception as e:
        applied["Options.UpdateLinksAtOpen=False"] = False
        logger.debug(f"{label}: Options.UpdateLinksAtOpen=False 未生效 ({e})")

    if all(applied.values()):
        if quiet:
            logger.debug(f"{label} COM 安全设置已生效: {', '.join(applied)}")
        else:
            logger.info(f"{label} COM 安全设置已生效: {', '.join(applied)}")
    else:
        if quiet:
            logger.debug(f"{label} COM 安全设置（部分属性该版本不支持）: "
                         + ", ".join(f"{k}={'✓' if v else '✗'}" for k, v in applied.items()))
        else:
            logger.info(f"{label} COM 安全设置（部分属性该版本不支持）: "
                        + ", ".join(f"{k}={'✓' if v else '✗'}" for k, v in applied.items()))
    return applied


def start_word_warmup() -> None:
    """
    后台线程预热 Word COM — 启动 WINWORD.EXE 并保持存活。
    后续所有 COM Dispatch 不再冷启动，显著加速页数统计和打印。

    ⚠ 默认**不启用**（需 `HN_WARM_OFFICE=1`）：预热会在后台常驻一个 Office 进程，
    对"只是开一下工具"的用户是纯资源消耗；而且隔离沙箱/测试环境里更不该自动拉起
    Office。预热用 `DispatchEx` 私有实例，不碰用户已打开的 Word。
    """
    global _warm_word_thread, _warm_word_running
    if _warm_word_running:
        return
    if _engine_probe_disabled() or (os.environ.get("HN_WARM_OFFICE") or "").strip() != "1":
        logger.info("Office 预热未启用（默认关闭；需要时设置 HN_WARM_OFFICE=1）")
        return

    _warm_word_running = True

    def _warm_worker() -> None:
        global _warm_word_running
        import pythoncom
        import win32com.client

        pythoncom.CoInitialize()
        try:
            word = _dispatch_ex("Word.Application")
            # S1-04：预热实例也会被后续转换复用 ⇒ 现在就把宏/弹窗/链接收紧
            _harden_office_com_app(word, "Word(预热)")
            logger.info("Word COM 已预热（后台常驻）")

            # 保持存活，等待外部信号
            while _warm_word_running:
                time.sleep(1)

            try:
                word.Quit()
            except Exception:
                pass
            logger.info("Word COM 预热进程已退出")
        except Exception as e:
            logger.warning(f"Word COM 预热失败（系统可能未安装 Word）: {e}")
            _warm_word_running = False
        finally:
            pythoncom.CoUninitialize()

    _warm_word_thread = threading.Thread(
        target=_warm_worker, daemon=True, name="word-warmup"
    )
    _warm_word_thread.start()


def stop_word_warmup() -> None:
    """停止 Word COM 预热实例。"""
    global _warm_word_running
    _warm_word_running = False


# WPS COM 后台预热
_warm_wps_thread: threading.Thread | None = None
_warm_wps_running = False


def start_wps_warmup() -> None:
    """后台线程预热 WPS COM — 启动 wps.exe 并保持存活（默认不启用，同 Word 预热）。"""
    global _warm_wps_thread, _warm_wps_running
    if _warm_wps_running:
        return
    if _engine_probe_disabled() or (os.environ.get("HN_WARM_OFFICE") or "").strip() != "1":
        logger.info("WPS 预热未启用（默认关闭；需要时设置 HN_WARM_OFFICE=1）")
        return

    _warm_wps_running = True

    def _warm_worker() -> None:
        global _warm_wps_running
        import pythoncom
        import win32com.client

        pythoncom.CoInitialize()
        try:
            # 先检测 WPS ProgID
            for pid in ["WPS.Application", "KWPS.Application"]:
                try:
                    wps = _dispatch_ex(pid)
                    global _wps_progid
                    _wps_progid = pid
                    break
                except Exception:
                    continue
            else:
                raise RuntimeError("WPS COM ProgID 未注册")

            # S1-04：WPS 侧的宏/弹窗/链接收紧（属性缺失时记录实际生效项，不谎报）
            _harden_office_com_app(wps, "WPS(预热)")
            logger.info(f"WPS COM 已预热（后台常驻, ProgID={_wps_progid}）")

            while _warm_wps_running:
                time.sleep(1)

            try:
                wps.Quit()
            except Exception:
                pass
            logger.info("WPS COM 预热进程已退出")
        except Exception as e:
            logger.warning(f"WPS COM 预热失败（系统可能未安装 WPS）: {e}")
            _warm_wps_running = False
        finally:
            pythoncom.CoUninitialize()

    _warm_wps_thread = threading.Thread(
        target=_warm_worker, daemon=True, name="wps-warmup"
    )
    _warm_wps_thread.start()


def stop_wps_warmup() -> None:
    """停止 WPS COM 预热实例。"""
    global _warm_wps_running
    _warm_wps_running = False


def _safe_word_dispatch():
    """获取 Word **私有** COM 实例（DispatchEx；绝不 attach 用户正在用的 Word）。"""
    return _dispatch_ex("Word.Application")


def _safe_wps_dispatch():
    """获取 WPS **私有** COM 实例：依次尝试缓存/两个 ProgID，全部失败才抛错。

    与 Word 同理用 DispatchEx；ProgID 不再在探测阶段确认（探测不碰 COM）。
    """
    global _wps_progid
    candidates: list[str] = []
    if _wps_progid:
        candidates.append(_wps_progid)
    for pid in ("WPS.Application", "KWPS.Application"):
        if pid not in candidates:
            candidates.append(pid)
    last_err = None
    for pid in candidates:
        try:
            app = _dispatch_ex(pid)
            _wps_progid = pid
            return app
        except Exception as e:  # noqa: BLE001
            last_err = e
    raise RuntimeError(f"WPS COM 启动失败（DispatchEx 私有实例）: {last_err}")


def get_available_engines() -> dict[str, bool]:
    """
    检测本机可用的 Word 打印引擎。

    有预热时直接认定 Word 可用（避免主线程冷启动 Dispatch）；
    无预热时才通过 _detect_word() 检测。
    """
    return {
        "word": _warm_word_running or _detect_word(),
        "wps": _warm_wps_running or _detect_wps(),
        "libreoffice": _find_libreoffice() is not None,
    }


def ext_of(file_path: str) -> str:
    """取扩展名（小写，含点）。**点开头的名字特判**：

    `os.path.splitext(".pdf")` 认为"这是隐藏文件、没有扩展名"（返回 ('.pdf', '')）——
    可上游真把文件落成 `.pdf` 时，那就是个 PDF。老写法会让类型判定得到空字符串 →
    报「不支持的文件类型:  (文件: ....pdf)」（线上 2026-10 中文名云端订单事故的最后一环：
    响应头只剩 `.pdf`，即使落到了盘上也照样打不出来）。"""
    base = os.path.basename(str(file_path or ""))
    ext = os.path.splitext(base)[1].lower()
    if not ext and base.startswith(".") and len(base) > 1 and "." not in base[1:]:
        ext = base.lower()
    return ext


def _copy_to_temp(file_path: str) -> str:
    """将文件复制到临时目录，返回临时路径。用于 COM 安全操作。"""
    ext = os.path.splitext(file_path)[1]
    fd, temp_path = tempfile.mkstemp(suffix=ext, prefix="_word_")
    os.close(fd)
    shutil.copy2(file_path, temp_path)
    logger.debug(f"已复制到临时文件: {os.path.basename(temp_path)}")
    return temp_path


# CSV 单元格中的控制字符（\x00-\x08、\x0b、\x0c、\x0e-\x1f），reportlab Paragraph 会因此抛错
_CTRL_RE = re.compile(r"[\x00-\x08\x0b\x0c\x0e-\x1f]")
# 文本文件的 BOM 表（**长 BOM 必须排在前**：UTF-32LE 的 BOM 以 UTF-16LE 的 BOM
#   「\xff\xfe」为前缀，先判短的会让 UTF-32 被半路截胡、读出 \x00 打头的乱码）。
_TEXT_BOMS = (
    (b"\xff\xfe\x00\x00", "utf-32"),   # UTF-32 LE
    (b"\x00\x00\xfe\xff", "utf-32"),   # UTF-32 BE
    (b"\xff\xfe", "utf-16"),           # UTF-16 LE
    (b"\xfe\xff", "utf-16"),           # UTF-16 BE
)


def _read_text_auto(file_path: str) -> str:
    """自动探测编码读取文本文件：BOM（UTF-16/32）→ utf-8-sig → gbk → latin-1(替换)。

    解决 GBK/UTF-16/带 BOM 文本乱码问题；latin-1 兜底永不失败，无法解码的字节替换。
    无 BOM 的 UTF-16 另按「原始字节里的 NUL 分布」识别（见 ②）。
    """
    # ① 先嗅探原始字节决定编码，**必须在编码链之前**：UTF-16/32 的文件若走 utf-8/gbk，
    #    只会解出带 NUL 的乱码（带 BOM 的会落进 latin-1 兜底并打个警告，**无 BOM 的
    #    连警告都没有** —— utf-8 解码器认为那些字节全都合法）。按长→短匹配 BOM，
    #    UTF-32 才不会被 UTF-16 截胡。
    try:
        with open(file_path, "rb") as f:
            raw = f.read(8192)
    except OSError:
        raw = b""
    enc = None
    for bom, _e in _TEXT_BOMS:
        if raw.startswith(bom):
            enc = _e
            break
    # ② 无 BOM 的 UTF-16：看整段字节里 NUL 的分布（UTF-16 的 ASCII 字符 = 字符 + \x00）。
    #    小端把 \x00 放在**奇数位**、大端放在偶数位；用切片 + bytes.count（C 层，够快）。
    #    ⚠ 已知未覆盖：**纯中文且无 BOM** 的 UTF-16（整段没有一个 \x00，此处判不出来，
    #    会退到 latin-1 乱码）—— 现实里这类文件几乎都带 BOM（记事本 / Excel 导出均带）。
    if enc is None and b"\x00" in raw:
        odd = raw[1::2].count(0)
        even = raw[0::2].count(0)
        pairs = len(raw) // 2
        if pairs and (odd * 2 > pairs or even * 2 > pairs):
            enc = "utf-16-le" if odd >= even else "utf-16-be"
    # ③ 按选定的编码用**文本模式**读（保留通用换行转换，与历史行为一致）
    if enc:
        try:
            with open(file_path, "r", encoding=enc) as f:
                return f.read()
        except (UnicodeDecodeError, UnicodeError):
            pass
    # 先 UTF-8（utf-8-sig 顺带剥离 BOM）
    try:
        with open(file_path, "r", encoding="utf-8-sig") as f:
            return f.read()
    except UnicodeDecodeError:
        pass
    # GBK（常见中文编码）
    try:
        with open(file_path, "r", encoding="gbk") as f:
            return f.read()
    except UnicodeDecodeError:
        pass
    # 兜底：latin-1 可解码任意字节序列
    logger.warning(f"文本编码探测失败（非 UTF-8/GBK），按 latin-1 读取并替换无法解码字符: {file_path}")
    with open(file_path, "r", encoding="latin-1", errors="replace") as f:
        return f.read()


# ============================================================
# 工具函数
# ============================================================

def _find_executable(name: str, search_paths: list[str]) -> str | None:
    """在指定路径列表中查找可执行文件，返回首个存在的路径。"""
    for p in search_paths:
        if os.path.isfile(p):
            return p
    # 尝试 PATH 中查找
    which = shutil.which(name)
    return which


def _find_libreoffice() -> str | None:
    """跨平台查找 LibreOffice 可执行文件路径。"""
    system = platform.system()
    if system == "Windows":
        candidates = [
            os.path.expandvars(r"%ProgramFiles%\LibreOffice\program\soffice.exe"),
            os.path.expandvars(r"%ProgramFiles(x86)%\LibreOffice\program\soffice.exe"),
            r"C:\Program Files\LibreOffice\program\soffice.exe",
            r"C:\Program Files (x86)\LibreOffice\program\soffice.exe",
        ]
    elif system == "Darwin":
        candidates = [
            "/Applications/LibreOffice.app/Contents/MacOS/soffice",
        ]
    else:  # Linux
        candidates = [
            "/usr/bin/soffice",
            "/usr/lib/libreoffice/program/soffice",
            "/usr/lib64/libreoffice/program/soffice",
        ]
    return _find_executable("soffice", candidates)


def _find_wkhtmltopdf() -> str | None:
    """查找 wkhtmltopdf 可执行文件。"""
    system = platform.system()
    if system == "Windows":
        candidates = [
            os.path.expandvars(r"%ProgramFiles%\wkhtmltopdf\bin\wkhtmltopdf.exe"),
            os.path.expandvars(r"%ProgramFiles(x86)%\wkhtmltopdf\bin\wkhtmltopdf.exe"),
            r"C:\Program Files\wkhtmltopdf\bin\wkhtmltopdf.exe",
        ]
    elif system == "Darwin":
        candidates = [
            "/usr/local/bin/wkhtmltopdf",
            "/opt/homebrew/bin/wkhtmltopdf",
        ]
    else:
        candidates = [
            "/usr/bin/wkhtmltopdf",
            "/usr/local/bin/wkhtmltopdf",
        ]
    return _find_executable("wkhtmltopdf", candidates)


# ============================================================
# Office 引擎检测 (Word / WPS)
# ============================================================

def _detect_word() -> bool:
    """
    检测 Microsoft Word 是否可用：**只看 exe 是否存在，绝不碰 COM**。

    2026-10-24 现场事故：旧实现用 `Dispatch("Word.Application")` + `Quit()` 做"确认"，
    而 Word 是单实例 COM 服务器 ⇒ 用户正开着 Word 时会被附身，Quit 直接把用户的文档关掉
    （测试只是构造主窗口、界面上什么都看不到）。可用性探测不允许有任何用户可见副作用。
    真正转换时才用 `_dispatch_ex()` 建私有实例，失败由降级链兜底。
    """
    global _engine_cache
    if _engine_cache["word"] is not None:
        return _engine_cache["word"]

    if _engine_probe_disabled():
        logger.info("HN_NO_ENGINE_PROBE=1：跳过 Office 引擎探测（测试/CI 强制）")
        _engine_cache["word"] = False
        return False

    # Step 1: 快速文件检测
    exe_found = False
    word_candidates = [
        os.path.expandvars(r"%ProgramFiles%\Microsoft Office\root\Office16\WINWORD.EXE"),
        os.path.expandvars(r"%ProgramFiles(x86)%\Microsoft Office\root\Office16\WINWORD.EXE"),
        r"C:\Program Files\Microsoft Office\Office16\WINWORD.EXE",
        r"C:\Program Files (x86)\Microsoft Office\Office16\WINWORD.EXE",
        # Office 365 / Click-to-Run 路径
        os.path.expandvars(r"%ProgramFiles%\Microsoft Office\root\Office15\WINWORD.EXE"),
        os.path.expandvars(r"%ProgramFiles(x86)%\Microsoft Office\root\Office15\WINWORD.EXE"),
    ]
    for p in word_candidates:
        if os.path.isfile(p):
            exe_found = True
            break
    if not exe_found and shutil.which("WINWORD.EXE"):
        exe_found = True

    if not exe_found:
        logger.info("未检测到 Microsoft Word (WINWORD.EXE)")
        _engine_cache["word"] = False
        return False

    # exe 在 ⇒ 认为可用（COM 是否真的能起，交给转换时的 DispatchEx + 降级链判定）
    _engine_cache["word"] = True
    logger.info("✓ 检测到 Microsoft Word (WINWORD.EXE，未启动 COM)")
    return True


def _detect_wps() -> bool:
    """
    检测 WPS Office 是否可用：**只看 wps.exe 是否存在，绝不碰 COM**（理由同 _detect_word）。

    ProgID（WPS.Application / KWPS.Application）不再在探测阶段确认；转换时由
    `_safe_wps_dispatch()` 用 DispatchEx 依次尝试。
    """
    global _engine_cache, _wps_progid
    if _engine_cache["wps"] is not None:
        return _engine_cache["wps"]

    if _engine_probe_disabled():
        logger.info("HN_NO_ENGINE_PROBE=1：跳过 Office 引擎探测（测试/CI 强制）")
        _engine_cache["wps"] = False
        return False

    # Step 1: 搜索 wps.exe
    exe_found = False
    wps_candidates = [
        os.path.expandvars(r"%LocalAppData%\Kingsoft\WPS Office\wps.exe"),
        os.path.expandvars(r"%ProgramFiles%\WPS Office\wps.exe"),
        os.path.expandvars(r"%ProgramFiles(x86)%\WPS Office\wps.exe"),
        r"C:\Program Files\WPS Office\wps.exe",
        r"C:\Program Files (x86)\WPS Office\wps.exe",
    ]

    for p in wps_candidates:
        if os.path.isfile(p):
            exe_found = True
            break

    # 在 WPS 目录树中搜索（WPS 路径常带版本号）
    if not exe_found:
        search_bases = []
        for base in [
            os.path.expandvars(r"%ProgramFiles%\WPS Office"),
            os.path.expandvars(r"%ProgramFiles(x86)%\WPS Office"),
            os.path.expandvars(r"%LocalAppData%\Kingsoft\WPS Office"),
        ]:
            if os.path.isdir(base):
                search_bases.append(base)
        for base in search_bases:
            try:
                for root, dirs, files in os.walk(base):
                    if "wps.exe" in files:
                        exe_found = True
                        logger.info(f"搜索到 WPS: {os.path.join(root, 'wps.exe')}")
                        break
            except (PermissionError, OSError):
                continue
            if exe_found:
                break

    if not exe_found and shutil.which("wps.exe"):
        exe_found = True

    if not exe_found:
        logger.info("未检测到 WPS Office (wps.exe)")
        _engine_cache["wps"] = False
        return False

    # exe 在 ⇒ 认为可用；ProgID 留默认值，真正转换时由 _safe_wps_dispatch() 逐个试
    _wps_progid = _wps_progid or "WPS.Application"
    _engine_cache["wps"] = True
    logger.info(f"✓ 检测到 WPS Office (wps.exe，未启动 COM；默认 ProgID={_wps_progid})")
    return True


# ============================================================
# Office COM 转换器 (Word / WPS)
# ============================================================

def _convert_via_word_com(file_path: str, output_pdf: str,
                          from_cloud: bool | None = None) -> None:
    """
    使用 Microsoft Word COM 将 .doc/.docx 文档转为 PDF。
    布局保真度最高 — 使用 Word 自身渲染引擎。
    操作临时副本，不干扰原文件。

    默认交给「转换实例池」（见上方 _ComPool 说明）：复用常驻私有实例，省掉每份文件
    一次 Office 冷启动。`HN_CONVERT_POOL=0` 时走下面的老路径（每文件新实例）。
    """
    if from_cloud is None:
        from_cloud = bool(_OFFICE_FROM_CLOUD.get())
    if _convert_pool_enabled():
        _pool_convert("word", file_path, output_pdf, from_cloud=from_cloud)
        return

    import pythoncom
    import win32com.client

    abs_output = os.path.abspath(output_pdf)
    temp_input = _copy_to_temp(file_path)

    logger.info(f"Word COM: 开始转换 {os.path.basename(file_path)}")

    # COM 线程初始化（finally 中无条件配对 _com_uninitialize_quietly）
    pythoncom.CoInitialize()  # P1: 返回值恒为 None，finally 里无条件配对反初始化

    word = None
    doc = None
    try:
        word = _safe_word_dispatch()
        # S1-04：必须在 Documents.Open 之前收紧（宏在 Open 期间就会跑）
        _applied = _harden_office_com_app(word, "Word")
        # 云端内容（含管理员上传）遇到缺 AutomationSecurity 的老 Word 必须 fail-closed：
        # 不能让"属性取不到"退化成只靠本机信任中心。
        if from_cloud and not _applied.get("AutomationSecurity=3"):
            raise RuntimeError(
                "当前 Word COM 不支持 AutomationSecurity=3，拒绝打开云端文档（fail-closed）")

        # wdOpenFormat = 自动检测, ReadOnly=True 避免修改原文件
        doc = word.Documents.Open(os.path.abspath(temp_input), ReadOnly=True)

        # ExportFormat=17 = wdExportFormatPDF
        doc.ExportAsFixedFormat(abs_output, ExportFormat=17)

        # wdDoNotSaveChanges = 0
        doc.Close(SaveChanges=0)
        doc = None

        if not _warm_word_running:
            word.Quit()
        word = None

        logger.info(f"Word COM → PDF 完成: {output_pdf}")
    except Exception as e:
        logger.error(f"Word COM 转换失败: {e}")
        raise RuntimeError(f"Microsoft Word 转换失败: {e}") from e
    finally:
        # 确保 COM 资源释放
        if doc is not None:
            try:
                doc.Close(SaveChanges=0)
            except Exception:
                pass
        if word is not None:
            try:
                if not _warm_word_running:
                    word.Quit()
            except Exception:
                pass
        # P1: 无条件配对反初始化（CoInitialize 返回 None，比较 0 的旧写法恒不成立）
        _com_uninitialize_quietly()
        if os.path.isfile(temp_input):
            try:
                os.remove(temp_input)
            except OSError:
                pass


def _convert_via_wps_com(file_path: str, output_pdf: str,
                         from_cloud: bool | None = None) -> None:
    """
    使用 WPS Office COM 将 .doc/.docx 文档转为 PDF。
    对中文文档排版兼容性好。

    与 Word 同上：默认走转换实例池（常驻 WPS 实例循环复用）；`HN_CONVERT_POOL=0`
    时走下面的老路径（每文件新实例）。
    """
    if from_cloud is None:
        from_cloud = bool(_OFFICE_FROM_CLOUD.get())
    if _convert_pool_enabled():
        _pool_convert("wps", file_path, output_pdf, from_cloud=from_cloud)
        return

    global _wps_progid
    import pythoncom
    import win32com.client

    abs_output = os.path.abspath(output_pdf)

    # 复用检测阶段缓存的 ProgID
    prog_id = _wps_progid

    logger.info(f"WPS COM: 开始转换 {os.path.basename(file_path)} (ProgID={prog_id})")

    # P2-4: 与 Word 路径对齐 — 打开前先复制到临时副本，避免文件锁，finally 清理
    temp_input = _copy_to_temp(file_path)

    pythoncom.CoInitialize()  # P1: 返回值恒为 None，finally 里无条件配对反初始化

    wps = None
    doc = None
    try:
        wps = _safe_wps_dispatch()
        # S1-04：WPS 打开前同样收紧（宏/弹窗/外链）；属性缺失时日志记录实际生效项
        _applied = _harden_office_com_app(wps, "WPS")
        # 2026-12 审计 M-3：老 WPS 没有 AutomationSecurity=3 ⇒ 宏安全退化为信任中心配置。
        # 云端内容必须 fail-closed；本地文件保持旧降级行为。
        if from_cloud and not _applied.get("AutomationSecurity=3"):
            raise RuntimeError(
                "当前 WPS 版本不支持 AutomationSecurity=3，拒绝打开云端文档（fail-closed）")

        doc = wps.Documents.Open(os.path.abspath(temp_input), ReadOnly=True)

        # WPS 兼容 Word ExportFormat 常量 (17 = PDF)
        doc.ExportAsFixedFormat(abs_output, ExportFormat=17)

        doc.Close(SaveChanges=0)
        doc = None

        if not _warm_wps_running:  # P1-6: 不杀预热线程维持的 WPS 实例
            wps.Quit()
        wps = None

        logger.info(f"WPS COM → PDF 完成: {output_pdf}")
    except Exception as e:
        logger.error(f"WPS COM 转换失败: {e}")
        raise RuntimeError(f"WPS Office 转换失败: {e}") from e
    finally:
        if doc is not None:
            try:
                doc.Close(SaveChanges=0)
            except Exception:
                pass
        if wps is not None:
            try:
                if not _warm_wps_running:
                    wps.Quit()
            except Exception:
                pass
        # P1: 无条件配对反初始化（CoInitialize 返回 None，`== 0` 恒 False）
        _com_uninitialize_quietly()
        if os.path.isfile(temp_input):
            try:
                os.remove(temp_input)
            except OSError:
                pass


# ============================================================
# 转换实例池（2026-11-19）：复用常驻 Word / WPS COM 实例
# ============================================================
#
# 为什么要池（现场实测，数字见 docs/本地打印工具_架构与管线.md「转换实例池」）：
# 老实现每转一份文件就 `DispatchEx` 一个**新** Office 进程、转完 `Quit`。本机同一批
# 6 份同模板文档：老路径总 9.08 s（1.37~1.66 s/份）；复用同一个私有实例循环
# Open/Export/Close，同样 6 份只要 3.15 s（0.19~0.56 s/份）⇒ **瓶颈是进程冷启动，
# 不是并发度**。28 份小文件：1 实例 9.65 s / 2 实例 6.62 s / 3 实例 6.08 s ——
# 实例数超过 2 收益已经很小（还会各占一份内存），所以默认 2。
#
# 语义保证（与老路径逐条对齐，改这里之前先读完）：
#   · 仍然只用 `DispatchEx` 私有实例 —— 绝不附着用户已打开的 Word/WPS（见 `_dispatch_ex`）；
#   · **每次 `Documents.Open` 之前都重新收紧**（harden）—— 实例常驻不等于可以放松；
#   · 单份转换失败 ⇒ 不拖垮实例；连续两次失败或实例已失联 ⇒ 该实例 Quit 后按需重建；
#   · 空闲超过 `_convert_pool_idle_ttl()` 秒自动 Quit 退出，不长期占内存/句柄；
#   · 进程退出（GUI aboutToQuit / 沙箱 worker 结束 / atexit）调 `shutdown_office_pools()`；
#   · `HN_CONVERT_POOL=0` ⇒ 完全回到老路径（每文件新实例），现场回退用。

# 单份文件在池里最长等多久；超时的实例标记为「卡死」不再派活（它会一直占着那个线程），
# 由看门狗在调用方抛错，GUI 照旧降级到 LibreOffice。
_POOL_JOB_TIMEOUT = 600.0
# COM 实例失联后对**同一件**活的重投上限（2026-11-24 P1-1）。1 次足够：失联是环境掉了，
# 重建实例后同一份文件几乎必然成功；给 2 次只会让真坏的文件多等两轮。坏文档（不匹配
# is_rpc_lost）一次都不重投。
_RPC_RETRY_LIMIT = 1


def _convert_pool_enabled() -> bool:
    """实例池开关：默认开；`HN_CONVERT_POOL=0/false/no/off` 回到「每文件新实例」。"""
    env = (os.environ.get("HN_CONVERT_POOL") or "").strip().lower()
    return env not in ("0", "false", "no", "off")


def _convert_pool_size() -> int:
    """每个引擎最多几个常驻实例（`HN_CONVERT_POOL_SIZE`，默认 2，夹在 1~4）。

    为什么默认 2 而不是"有多少核开多少"：实测 28 份小文件 1/2/3 实例 = 9.65/6.62/6.08 s，
    并行收益在 2 之后急剧衰减；而每个实例是一整个 Office 进程（几十~几百 MB），
    在用户的打印前台机上是实打实的内存占用。
    """
    raw = (os.environ.get("HN_CONVERT_POOL_SIZE") or "").strip()
    try:
        n = int(raw)
    except (TypeError, ValueError):
        n = 2
    return max(1, min(4, n))


def _convert_pool_idle_ttl() -> float:
    """常驻实例空闲多久自动退出（`HN_CONVERT_POOL_IDLE`，默认 90 秒，夹在 5~600）。"""
    raw = (os.environ.get("HN_CONVERT_POOL_IDLE") or "").strip()
    try:
        v = float(raw)
    except (TypeError, ValueError):
        v = 90.0
    return max(5.0, min(600.0, v))


class _PoolJob:
    """池里的一件活：把 `src` 转成 `dst`。`done` 由执行线程置位，`error` 原样带回调用方。

    `retries`：COM 实例失联后的重投次数（2026-11-24 P1-1）。只对**实例失联**计数，
    坏文档不重投（重投一次也还是坏，白等一轮）。
    """

    __slots__ = ("src", "dst", "done", "error", "retries", "from_cloud")

    def __init__(self, src: str, dst: str, from_cloud: bool = False):
        self.src = src
        self.dst = dst
        self.from_cloud = bool(from_cloud)
        self.done = threading.Event()
        self.error: BaseException | None = None
        self.retries = 0


# 队列里的两种哨兵：停止（收尾）/ 预热（只建实例，不转文件）
_STOP = object()
_WARM = object()


class _ComPoolWorker(threading.Thread):
    """一个常驻的 Office COM 执行线程：本线程内 CoInitialize + 持有 app，串行干活。

    COM 对象有线程套间亲和性，所以实例必须由**同一个线程**创建和使用 —— 这也是
    "池"是一组线程而不是一组进程的原因（跨线程复用同一个 COM 指针会踩 marshal 坑）。
    """

    def __init__(self, engine: str, label: str, index: int):
        super().__init__(daemon=True, name=f"com-pool-{engine}-{index}")
        self.engine = engine
        self.label = label
        self._q: "queue.Queue" = queue.Queue()
        self._app = None
        self._busy = False
        self._hung = False       # 单份任务超时 ⇒ 这个实例卡死了，别再派活给它
        self._failures = 0       # 连续失败次数（成功一次就清零）
        self._rpc_lost_count = 0  # RPC 失联累计次数（只增，给 com_errors.log 与汇总用）

    # ── 供池（主线程）读取的状态 ──
    def load(self) -> int:
        """当前负载 = 排队数 + 正在转（1）。用来挑最闲的实例。"""
        return self._q.qsize() + (1 if self._busy else 0)

    def usable(self) -> bool:
        return (not self._hung) and self.is_alive()

    def submit(self, job) -> None:
        self._q.put(job)

    def mark_hung(self) -> None:
        self._hung = True

    # ── 实例生命周期（只在本线程里调用）──
    def _ensure_app(self):
        if self._app is not None:
            return self._app
        app = _safe_word_dispatch() if self.engine == "word" else _safe_wps_dispatch()
        self._app = app
        self._failures = 0
        logger.info(f"{self.label} 转换实例已常驻（池化复用，后续文件不再冷启动）")
        return app

    def _app_alive(self) -> bool:
        """轻量探活：读一个属性。实例被系统回收/进程崩掉时这里会抛 com_error。"""
        try:
            _ = self._app.Name
            return True
        except Exception:  # noqa: BLE001
            return False

    def _reset_app(self) -> None:
        """关掉当前实例（尽力而为）。下次拿到任务时按需重建。"""
        app, self._app = self._app, None
        if app is None:
            return
        try:
            for i in range(int(app.Documents.Count), 0, -1):
                try:
                    app.Documents(i).Close(SaveChanges=0)
                except Exception:  # noqa: BLE001
                    pass
        except Exception:  # noqa: BLE001
            pass
        try:
            app.Quit()
            logger.info(f"{self.label} 转换实例已退出")
        except Exception:  # noqa: BLE001
            pass

    def _convert_one(self, job: "_PoolJob") -> None:
        """转一份文件。**必须在 Open 之前重新收紧实例**（宏在 Open 期间就会跑）。"""
        app = self._app
        temp_input = _copy_to_temp(job.src)
        try:
            _applied = _harden_office_com_app(app, self.label, quiet=True)
            if job.from_cloud and not _applied.get("AutomationSecurity=3"):
                raise RuntimeError(
                    f"{self.label} 不支持 AutomationSecurity=3，拒绝打开云端文档（fail-closed）")
            doc = app.Documents.Open(os.path.abspath(temp_input), ReadOnly=True)
            try:
                # ExportFormat=17 = wdExportFormatPDF
                doc.ExportAsFixedFormat(os.path.abspath(job.dst), ExportFormat=17)
            finally:
                try:
                    doc.Close(SaveChanges=0)
                except Exception:  # noqa: BLE001
                    pass
        finally:
            if os.path.isfile(temp_input):
                try:
                    os.remove(temp_input)
                except OSError:
                    pass

    def run(self) -> None:
        import pythoncom

        pythoncom.CoInitialize()
        try:
            while True:
                try:
                    job = self._q.get(timeout=_convert_pool_idle_ttl())
                except queue.Empty:
                    logger.info(f"{self.label} 转换实例空闲 {_convert_pool_idle_ttl():.0f} 秒，"
                                f"退出（下次转换按需重建）")
                    break
                if job is _STOP:
                    break
                if job is _WARM:
                    try:
                        self._ensure_app()
                    except Exception as e:  # noqa: BLE001
                        logger.debug(f"{self.label} 池预热失败: {e}")
                    continue
                self._busy = True
                requeued = False
                try:
                    self._ensure_app()
                    self._convert_one(job)
                    self._failures = 0
                except Exception as e:  # noqa: BLE001
                    lost = is_rpc_lost(e)
                    # 2026-11-24 日志体检：这类失败原来只有 faulthandler 里那行无时间戳的
                    # `Windows fatal exception: code 0x800706ba`，业务日志里只有当它一路
                    # 恶化到降级 LibreOffice 时才留一条 —— 389 条 vs 2 条。这里按「实例失联」
                    # 与「其它」分开记：前者进 com_errors.log 并计入统计，后者保持原样。
                    if lost:
                        self._rpc_lost_count += 1
                        com_err_logger.warning(
                            "%s COM 实例失联（code=0x%08x，第 %d 次，本实例连续失败 %d 次，"
                            "本件已重试 %d 次）：%s",
                            self.label, _rpc_error_code(e) & 0xFFFFFFFF,
                            self._rpc_lost_count, self._failures + 1, job.retries, e)
                    if lost and job.retries < _RPC_RETRY_LIMIT:
                        # P1-1：实例失联是"环境掉了"，不是"这份文件坏了"。立刻重建实例，并把
                        # **同一件**活重投一次（旧逻辑要等 _failures >= 2 才重建，于是第一份
                        # 文件注定跑在死实例上白失败一次，还得靠下一次调度碰巧换实例自愈）。
                        # 重投不置 done：调用方（submit_and_wait）等的还是同一个事件。
                        job.retries += 1
                        self._reset_app()
                        self._q.put(job)
                        requeued = True
                    else:
                        job.error = e
                        self._failures += 1
                        # 单份坏文档不该拖垮池（连续失败阈值留一次容错）；
                        # 但实例真的失联了（探活失败）必须立刻换一个。
                        if self._failures >= 2 or not self._app_alive():
                            self._reset_app()
                finally:
                    if not requeued:
                        job.done.set()
                    self._busy = False
        finally:
            self._reset_app()
            _com_uninitialize_quietly()


class _ComPool:
    """按引擎（word / wps）分池；同一引擎内的实例数不超过 `_convert_pool_size()`。"""

    def __init__(self, engine: str, label: str):
        self.engine = engine
        self.label = label
        self._workers: list[_ComPoolWorker] = []
        self._lock = threading.Lock()

    def _dispatch(self, job) -> _ComPoolWorker:
        """选一个实例并把任务放进它的队列（选+投必须原子，否则并发时都挑到同一个）。"""
        with self._lock:
            self._workers = [w for w in self._workers if w.usable()]
            workers = self._workers
            worker = None
            # 优先复用空闲实例：串行拖一批文件时始终只有 1 个 Office 进程（现场 20~30 份的顺序批）。
            for w in workers:
                if w.load() == 0:
                    worker = w
                    break
            if worker is None:
                if len(workers) < _convert_pool_size():
                    worker = _ComPoolWorker(self.engine, self.label, len(workers))
                    worker.start()
                    workers.append(worker)
                else:
                    worker = min(workers, key=lambda x: x.load())
            worker.submit(job)
            return worker

    def submit_and_wait(self, src: str, dst: str, from_cloud: bool = False) -> None:
        """把一份文件交给池里的实例并等它转完（异常原样抛出）。"""
        job = _PoolJob(src, dst, from_cloud=from_cloud)
        worker = self._dispatch(job)
        deadline = time.monotonic() + _POOL_JOB_TIMEOUT
        while not job.done.wait(0.2):
            if time.monotonic() > deadline:
                worker.mark_hung()
                raise RuntimeError(f"{self.label} 转换超时（{_POOL_JOB_TIMEOUT:.0f} 秒）")
        if job.error is not None:
            name = "Microsoft Word" if self.engine == "word" else "WPS Office"
            raise RuntimeError(f"{name} 转换失败: {job.error}") from job.error

    def warm(self) -> None:
        """后台先把实例建好（只建实例，不转文件）。"""
        try:
            self._dispatch(_WARM)
        except Exception:  # noqa: BLE001
            pass

    def shutdown(self, timeout: float = 3.0) -> None:
        with self._lock:
            workers = [w for w in self._workers if w.usable()]
            self._workers = []
        for w in workers:
            w.submit(_STOP)
        end = time.monotonic() + timeout
        for w in workers:
            w.join(max(0.0, end - time.monotonic()))


_pools: dict[str, _ComPool] = {}
_pools_lock = threading.Lock()


def _get_pool(engine: str) -> _ComPool:
    with _pools_lock:
        pool = _pools.get(engine)
        if pool is None:
            pool = _ComPool(engine, "Word" if engine == "word" else "WPS")
            _pools[engine] = pool
        return pool


def _pool_convert(engine: str, file_path: str, output_pdf: str,
                  from_cloud: bool = False) -> None:
    """把一份文件的转换交给常驻实例池，并同步等结果（异常原样抛出）。"""
    _get_pool(engine).submit_and_wait(file_path, output_pdf, from_cloud=from_cloud)


def warm_office_pool(engine: str) -> None:
    """在后台把该引擎的常驻实例先建好（省掉第一个文件的冷启动）。

    只建实例、不转文件；池关闭（`HN_CONVERT_POOL=0`）时是 no-op。
    """
    if not _convert_pool_enabled():
        return
    try:
        _get_pool(engine).warm()
    except Exception:  # noqa: BLE001
        pass


def shutdown_office_pools(timeout: float = 3.0) -> None:
    """进程退出前收尾：让每个常驻实例 Quit。GUI aboutToQuit / 沙箱 worker 结束都要调。"""
    with _pools_lock:
        pools = list(_pools.values())
        _pools.clear()
    for pool in pools:
        try:
            pool.shutdown(timeout)
        except Exception:  # noqa: BLE001
            pass


# 兜底：解释器退出时也尽量把常驻 Office 进程收掉（线程是 daemon，不能指望它们自己结束）。
atexit.register(shutdown_office_pools)


# ============================================================
# 表格（.xls / .xlsx）→ PDF
# ============================================================

def _convert_xlsx_to_pdf(file_path: str, output_pdf: str,
                         from_cloud: bool = False,
                         allow_cloud_com: bool = False,
                         print_options=None,
                         prefer_engine: str = "") -> None:
    """表格文件 → PDF（引擎链实现在 `xlsx_printer.py`）。

    默认（`print_options=None`）：**让 Excel/WPS 自己排版**。用户先在 Excel 里设好
    「边距 0.5cm / 页眉页脚 0 / 水平居中 / 调整所有列到一页」再打印，工具必须**完全复现**
    那份结果 —— 唯一可靠路径是 Excel 自己的 `Worksheet.ExportAsFixedFormat`，这条路径上
    代码不改写页边距/缩放/打印区域；用 LibreOffice 或自绘都会与用户预览不一致。

    显式 `print_options`（GUI 打印选项面板）：只把选项写进 `xlsx_printer` 内部的**临时副本**
    的 PageSetup，源文件一个字节都不改；选项同时进 PDF 缓存键（改边距不会命中旧 PDF）。

    引擎顺序由 xlsx_printer 决定：Excel → WPS(KET) → LibreOffice 兜底（兜底必写日志
    「LibreOffice 兜底，版式可能与 Excel 不一致」；带 print_options 时还会明写设置未生效）。
    `prefer_engine`（2026-12-01）：按"谁做的这份表"把首选引擎挪到链首 —— WPS 生成的表格
    交给 Excel 会把 WPS 私有公式重算成 `#NAME?`。空串 = 不指定，链序与旧版完全一致。
    云端顾客文件不在这里调用（调用方会把云端的 .xls/.xlsx 继续交给 LibreOffice，
    见 `_convert_office_to_pdf`）。
    """
    import xlsx_printer  # noqa: PLC0415 —— 延迟 import：xlsx_printer 反过来要用本模块的
    # _dispatch_ex / _com_uninitialize_quietly / _find_libreoffice / _convert_office_via_libreoffice

    res = xlsx_printer.export_to_pdf(
        file_path, output_pdf, from_cloud=from_cloud, allow_cloud_com=allow_cloud_com,
        print_options=print_options, prefer_engine=prefer_engine)
    logger.info(
        f"表格引擎: {res.engine_label}（活动工作表「{res.sheet}」，共 {res.sheet_count} 个工作表）"
        f" → PDF 完成: {os.path.basename(output_pdf)}，耗时 {res.elapsed:.2f}s")
    if res.print_options and not res.options_honored:
        logger.warning(
            f"表格页面设置未全部生效（{res.engine_label}）："
            f"{', '.join(k for k, ok in res.options_applied.items() if not ok) or '该引擎不支持 print_options'}"
            "；PDF 可能与打印选项面板不一致")


# ============================================================
# 演示文稿（.ppt / .pptx）→ PDF
# ============================================================

def _convert_ppt_to_pdf(file_path: str, output_pdf: str,
                        from_cloud: bool = False,
                        allow_cloud_com: bool = False,
                        ppt_options=None,
                        prefer_engine: str = "") -> None:
    """演示文稿文件 → PDF（引擎链实现在 `ppt_printer.py`）。

    默认（`ppt_options=None`）：每页一张幻灯片，由 PowerPoint / WPS 演示原生导出
    （比 LibreOffice 更贴近 Office 里看到的版式）；显式 `ppt_options`（右侧「演示文稿版式」
    面板）：讲义（每页 1/2/3/4/6/9 张、水平/垂直顺序、加框）/ 备注页 / 大纲 / 打印隐藏页。
    云端顾客文件强制 LibreOffice（只支持整页幻灯片），只有管理员上传的放行位才走 COM。
    """
    import ppt_printer  # noqa: PLC0415 —— 延迟 import：ppt_printer 反过来要用本模块的
    # _dispatch_ex / _com_uninitialize_quietly / _find_libreoffice / _convert_office_via_libreoffice

    res = ppt_printer.export_to_pdf(
        file_path, output_pdf, from_cloud=from_cloud, allow_cloud_com=allow_cloud_com,
        print_options=ppt_options, prefer_engine=prefer_engine)
    logger.info(
        f"演示文稿引擎: {res.engine_label}（{ppt_printer.describe_print_options(ppt_options)}）"
        f" → PDF 完成: {os.path.basename(output_pdf)}，耗时 {res.elapsed:.2f}s")
    if res.print_options and not res.options_honored:
        logger.warning(
            f"演示文稿版式未全部生效（{res.engine_label}）："
            f"{', '.join(k for k, ok in res.options_applied.items() if not ok) or '该引擎不支持所选版式'}"
            "；PDF 可能与演示文稿版式面板不一致")


# ============================================================
# .docx 元数据检测
# ============================================================

def _read_docx_last_editor(file_path: str) -> str | None:
    """
    读取 .docx 文档最后编辑者。
    优先从 ZIP 内部 docProps/app.xml 的 <Application> 标签获取（WPS 保存时通常含 "WPS"）；
    未命中时再查 docProps/core.xml 的 lastModifiedBy/creator（部分 WPS 兼容保存仅在此留痕）。

    Returns:
        "wps"  — 最后被 WPS 编辑
        "word" — 最后被 Microsoft Word 编辑
        None   — 无法判断（标签缺失、非 .docx 文件、读取失败）
    """
    ext = ext_of(file_path)
    if ext != ".docx":
        return None

    try:
        import zipfile
        import xml.etree.ElementTree as ET

        def _judge(text: str | None) -> str | None:
            if not text:
                return None
            t = text.upper()
            if "WPS" in t:
                return "wps"
            if "MICROSOFT" in t or "WORD" in t:
                return "word"
            return None

        with zipfile.ZipFile(file_path, 'r') as z:
            # 1) docProps/app.xml 的 <Application>（主要来源）
            if 'docProps/app.xml' in z.namelist():
                with z.open('docProps/app.xml') as f:
                    ns = '{http://schemas.openxmlformats.org/officeDocument/2006/extended-properties}'
                    tree = ET.parse(f)
                    app = tree.find(f'{ns}Application')
                    r = _judge(app.text if app is not None else None)
                    if r:
                        return r
            # 2) docProps/core.xml 的 lastModifiedBy / creator（WPS 兼容保存兜底）
            if 'docProps/core.xml' in z.namelist():
                with z.open('docProps/core.xml') as f:
                    ns_cp = '{http://schemas.openxmlformats.org/package/2006/metadata/core-properties}'
                    ns_dc = '{http://purl.org/dc/elements/1.1/}'
                    tree = ET.parse(f)
                    for tag in (f'{ns_cp}lastModifiedBy', f'{ns_dc}creator'):
                        el = tree.find(tag)
                        r = _judge(el.text if el is not None else None)
                        if r:
                            return r
        return None
    except Exception:
        return None


# ── .xlsx 作者程序识别（2026-12-01 用户需求：表格也按"谁做的"选引擎）────────────
# 现场依据（与 Word 那条同源）：WPS 生成的表格里公式/区域写法会在 Excel 里被重算成
# `#NAME?`（WPS 私有函数或 `_xlfn.` 前缀），交给 Excel 导出必带错误值；反过来 Excel 的
# 动态数组/表格对象在 WPS 里也会掉。`.xlsx` 是 OOXML 包，`docProps/app.xml` 的
# `<Application>` 记的是**最后一次保存**的程序 —— 与 `_read_docx_last_editor` 同一判据。
# `.xls`（BIFF）没有 app.xml，本批不强行解析 OLE 属性（那条路 Word 已证明代价高），
# 一律返回 None 走旧链。
def _read_xlsx_last_editor(file_path: str) -> str | None:
    """读取 .xlsx 的作者程序。返回 "wps" / "excel" / None（.xls 或读不出）。

    Args:
        file_path: 表格文件路径（只有 .xlsx 会真的读包）

    Returns:
        "wps"   — 最后被 WPS 表格保存（`<Application>` 含 WPS / Kingsoft / 独立的 ET）
        "excel" — 最后被 Microsoft Excel 保存
        None    — `.xls`、标签缺失、内容认不出、读取失败（调用方回落旧引擎链）
    """
    if ext_of(file_path) != ".xlsx":
        return None
    try:
        import re
        import zipfile
        import xml.etree.ElementTree as ET

        def _judge(text: str | None) -> str | None:
            if not text:
                return None
            t = text.strip().upper()
            if not t:
                return None
            # `ET` 必须按**整词**匹配：裸 substring 会把 SHEET / NET / GET 全算成 WPS
            # （旧版 Word 识别那边踩过同类坑，这里从一开始就按词边界写）。
            if "WPS" in t or "KINGSOFT" in t or re.search(r"\bET\b", t):
                return "wps"
            if "EXCEL" in t or "MICROSOFT" in t:
                return "excel"
            return None

        with zipfile.ZipFile(file_path, "r") as z:
            if "docProps/app.xml" not in z.namelist():
                return None
            with z.open("docProps/app.xml") as f:
                ns = "{http://schemas.openxmlformats.org/officeDocument/2006/extended-properties}"
                tree = ET.parse(f)
                app = tree.find(f"{ns}Application")
                return _judge(app.text if app is not None else None)
    except Exception:  # noqa: BLE001 —— 认不出就当"不知道"，绝不因此转不了
        return None

# ── .doc（OLE 复合文档）作者程序识别 ──────────────────────────────────
# 2026-11-25 现场：`计科2504朱佳琳.doc` 由 WPS 12.1 生成，页码用的是页脚里的**文本框**；
# 用 Word 打开渲染时文本框内的「12」「13」只输出第一位「1」（实测同一份文件：WPS 转出来
# 第 14/15 页页脚 12/13，Word 转出来 1/1）⇒ `.doc` 也必须按「谁生成的」选引擎，
# 不能像原来那样一律 Word 优先、WPS 只在失败后兜底。
# `.doc` 里没有 XML：直接扫字节找程序痕迹。两种编码都要扫（2026-11-25 微信 301 份 .doc 实测）：
#   · CFB 目录里的流名、以及 WPS 写的属性串是 UTF-16LE；
#   · 老 Word / 部分工具把 SummaryInformation 按 ANSI（GBK/codepage 936）存，那里是**裸 ASCII**
#     （71 份 Word 文件只扫 UTF-16LE 会一个标记都找不到 → 只能靠「看不出来 ⇒ Word 兜底」蒙对）。
# 标记名本身全是 ASCII，所以 ASCII 扫不会误命中 UTF-16LE（那边有交错 NUL）。
_DOC_WPS_STREAM_MARKER = "WpsCustomData"   # WPS 私有存储流：Word 不会写，比程序名硬
_DOC_WPS_MARKERS = (_DOC_WPS_STREAM_MARKER, "WPS Office", "Kingsoft")
_DOC_WORD_MARKERS = ("Microsoft Office Word", "Microsoft Word", "MSWordDoc")


def _read_doc_last_editor(file_path: str) -> str | None:
    """读取 .doc（OLE 复合文档）的作者程序。返回 "wps" / "word" / None。

    按 1 MiB 分块扫**两种编码**（标记名全 ASCII，见上）：UTF-16LE 与裸 ASCII（ANSI 属性串）。
    判定优先级（2026-11-25 用微信 301 份 .doc 逐份与 olefile 的 Application 对账校准）：
      1. 命中 Word 程序名 ⇒ word —— Application 记录的是**最后一次保存**的程序，最准；
      2. 否则命中 WPS 痕迹（`WpsCustomData` 流名 / `WPS Office` / `Kingsoft`）⇒ wps；
      3. 都没有（或读失败）⇒ None，调用方按原来的「Word 优先、WPS 兜底」链走，行为不退化。
    ⚠ 不要把 `WpsCustomData` 放回第一优先：实测 39 份 WPS 模板被 Word 另存过的文件里，
    该私有流的目录项/字节都还在，但最后保存者是 Word —— 按「流名优先」会把这些 Word 文档
    错误地路由到 WPS。反过来 Word 程序名在这 290 份可读 Application 的文件里零误判。
    实测该 301 份：wps 226 / word 74 / 非 OLE 1（与 Application 完全一致）。
    """
    if ext_of(file_path) != ".doc":
        return None
    try:
        if not os.path.isfile(file_path) or os.path.getsize(file_path) <= 0:
            return None
    except OSError:
        return None

    def _variants(marker: str) -> list[bytes]:
        out: list[bytes] = []
        for form in (marker, marker.lower(), marker.upper()):
            for enc in ("ascii", "utf-16-le"):
                b = form.encode(enc)
                if b not in out:
                    out.append(b)
        return out

    wps_pats = [b for m in _DOC_WPS_MARKERS for b in _variants(m)]
    word_pats = [b for m in _DOC_WORD_MARKERS for b in _variants(m)]
    overlap = max(len(b) for b in wps_pats + word_pats) + 2
    found_wps = False
    found_word = False
    try:
        with open(file_path, "rb") as f:
            tail = b""
            while True:
                chunk = f.read(1 << 20)
                if not chunk:
                    break
                buf = tail + chunk
                if not found_word and any(p in buf for p in word_pats):
                    found_word = True
                if not found_wps and any(p in buf for p in wps_pats):
                    found_wps = True
                # 分块边界上的标记要跨块检查（UTF-16 串最长 20 字符左右）
                tail = buf[-overlap:] if len(buf) > overlap else buf
    except OSError:
        return None
    if found_word:
        return "word"
    return "wps" if found_wps else None


def _read_pptx_last_editor(file_path: str) -> str | None:
    """读取 .pptx 的作者程序 → "wps" / "powerpoint" / None（委托 ppt_printer 的同一实现）。

    `.pptx` 是 OOXML zip：`docProps/app.xml` 的 `<Application>` 是最后保存它的程序
    （PowerPoint 写 "Microsoft Office PowerPoint…"，WPS 演示写 "WPS 演示"）。
    """
    try:
        import ppt_printer  # noqa: PLC0415
        return ppt_printer.pptx_author_engine(file_path) or None
    except Exception:  # noqa: BLE001 —— 认不出来就走默认引擎链
        return None


def _read_ppt_last_editor(file_path: str) -> str | None:
    """读取 .ppt（OLE 二进制）的作者程序 → "wps" / "powerpoint" / None（字节扫描）。"""
    try:
        import ppt_printer  # noqa: PLC0415
        return ppt_printer._read_ppt_last_editor(file_path) or None
    except Exception:  # noqa: BLE001
        return None


def _read_office_last_editor(file_path: str) -> str | None:
    """.doc / .docx / .wps / .et / .xlsx / .ppt / .pptx 统一入口：按作者程序判首选引擎
    （"wps" / "word" / "excel" / "powerpoint" / None）。

    .docx 仍走 `_read_docx_last_editor`（多处验收脚本 stub 的就是它，名字与语义不能动）；
    .doc 走新加的 `_read_doc_last_editor`（字节扫描，见上）；
    .wps 是 WPS 私有格式（OLE 复合文档，没有可解析的 XML 元数据）⇒ 恒为 "wps"：
    它本来就只有 WPS 能正确渲染（Word 不支持 .wps；LibreOffice 只作兜底）。
    .et（WPS 表格老格式）同理 ⇒ 恒为 "wps"（Excel 不支持 .et）。
    .xlsx 走 `_read_xlsx_last_editor`（app.xml 的 `<Application>`，2026-12-01 起表格也按
    "谁做的"选引擎：WPS 生成 ⇒ WPS 表格优先，Excel 生成 ⇒ Excel 优先）。
    ⚠ `.doc`/`.docx` 的返回值里**不会**出现 "excel"（那是表格的取值），调用方按扩展名分派。
    """
    ext = ext_of(file_path)
    if ext == ".docx":
        return _read_docx_last_editor(file_path)
    if ext == ".doc":
        return _read_doc_last_editor(file_path)
    if ext == ".wps":
        return "wps"
    if ext == ".et":
        # WPS 表格老格式（OLE，Excel 打不开）⇒ 固定 WPS 表格优先
        return "wps"
    if ext == ".xlsx":
        return _read_xlsx_last_editor(file_path)
    if ext == ".pptx":
        return _read_pptx_last_editor(file_path)
    if ext == ".ppt":
        return _read_ppt_last_editor(file_path)
    return None


# ============================================================
# COM 快速页数获取 (Word / WPS ComputeStatistics + 批量)
# ============================================================

def _get_com_page_counts_batch(
    file_paths: list[str],
    prefer_engine: str = "word",
) -> dict[str, int]:
    """
    一次 COM 会话批量获取多个 Word 文件的页数。
    比逐个调用 _get_word_page_count() 快 N 倍（只启动一次 COM 进程）。

    Args:
        file_paths: Word 文件路径列表
        prefer_engine: 首选引擎 "word" | "wps"

    Returns:
        {file_path: page_count}，失败的条目不会出现在结果中
    """
    if not file_paths:
        return {}

    results: dict[str, int] = {}

    def _batch_via_engine(prog_id: str, label: str) -> list[str]:
        """用指定引擎批量处理，返回未成功的文件列表。"""
        import pythoncom
        import win32com.client

        remaining: list[str] = []
        pythoncom.CoInitialize()  # P1: 返回值恒为 None，finally 里无条件配对反初始化

        app = None
        try:
            if prog_id == "Word.Application":
                app = _safe_word_dispatch()
            else:
                app = _safe_wps_dispatch()
            # S1-04：批量数页同样要打开文档 ⇒ 打开前收紧（宏/弹窗/外链更新）
            _harden_office_com_app(app, label)

            for fp in file_paths:
                doc = None
                temp_fp: str | None = None
                try:
                    # 复制到临时文件，避免文件锁冲突
                    temp_fp = _copy_to_temp(fp)
                    doc = app.Documents.Open(os.path.abspath(temp_fp), ReadOnly=True)
                    results[fp] = int(doc.ComputeStatistics(2))  # 2 = wdStatisticPages
                    doc.Close(SaveChanges=0)
                    doc = None
                    logger.info(f"{label} 页数: {os.path.basename(fp)} → {results[fp]} 页")
                except Exception as e:
                    logger.warning(f"{label} 页数获取失败 ({os.path.basename(fp)}): {e}")
                    remaining.append(fp)
                    if doc is not None:
                        try:
                            doc.Close(SaveChanges=0)
                        except Exception:
                            pass
                finally:
                    if temp_fp and os.path.isfile(temp_fp):
                        try:
                            os.remove(temp_fp)
                        except OSError:
                            pass

            # P1-6: 不要杀预热线程维持的进程 — 按实际引擎（label）分别对应各自预热变量
            warm_running = _warm_word_running if label == "Word" else _warm_wps_running
            if not warm_running:
                try:
                    app.Quit()
                except Exception:
                    pass
            app = None
        except Exception as e:
            logger.warning(f"{label} 批量页数初始化失败: {e}")
            remaining = list(file_paths)
        finally:
            if app is not None:
                warm_running = _warm_word_running if label == "Word" else _warm_wps_running
                if not warm_running:
                    try:
                        app.Quit()
                    except Exception:
                        pass
            # P1: 无条件配对反初始化（CoInitialize 返回 None，`== 0` 恒 False）
            _com_uninitialize_quietly()

        return remaining

    # 首选引擎
    first_choice = prefer_engine
    if first_choice == "word":
        remaining = _batch_via_engine("Word.Application", "Word")
        if remaining:
            _batch_via_engine(_wps_progid or "WPS.Application", "WPS")
    elif first_choice == "wps":
        remaining = _batch_via_engine(_wps_progid or "WPS.Application", "WPS")
        if remaining:
            _batch_via_engine("Word.Application", "Word")

    return results


def _get_word_page_count(file_path: str) -> int:
    """
    使用 Microsoft Word COM ComputeStatistics 快速获取页数。
    不生成 PDF，秒级响应。操作临时副本，不干扰原文件。
    """
    import pythoncom
    import win32com.client

    temp_fp = _copy_to_temp(file_path)
    pythoncom.CoInitialize()  # P1: 返回值恒为 None，finally 里无条件配对反初始化
    word = None
    doc = None
    try:
        word = _safe_word_dispatch()
        # S1-04：打开前收紧（宏/弹窗/外链）
        _harden_office_com_app(word, "Word")

        doc = word.Documents.Open(os.path.abspath(temp_fp), ReadOnly=True)
        # 2 = wdStatisticPages
        page_count = doc.ComputeStatistics(2)
        doc.Close(SaveChanges=0)
        doc = None
        if not _warm_word_running:
            word.Quit()
        word = None

        logger.info(f"Word COM 页数: {os.path.basename(file_path)} → {page_count} 页")
        return int(page_count)
    finally:
        if doc is not None:
            try:
                doc.Close(SaveChanges=0)
            except Exception:
                pass
        if word is not None:
            try:
                if not _warm_word_running:
                    word.Quit()
            except Exception:
                pass
        # P1: 无条件配对反初始化（CoInitialize 返回 None，`== 0` 恒 False）
        _com_uninitialize_quietly()
        if os.path.isfile(temp_fp):
            try:
                os.remove(temp_fp)
            except OSError:
                pass


def _get_wps_page_count(file_path: str) -> int:
    """
    使用 WPS Office COM ComputeStatistics 快速获取页数。
    """
    global _wps_progid
    import pythoncom
    import win32com.client

    abs_input = os.path.abspath(file_path)
    prog_id = _wps_progid

    pythoncom.CoInitialize()  # P1: 返回值恒为 None，finally 里无条件配对反初始化
    wps = None
    doc = None
    try:
        wps = _safe_wps_dispatch()
        # S1-04：WPS 打开前同样收紧（宏/弹窗/外链）
        _harden_office_com_app(wps, "WPS")

        doc = wps.Documents.Open(abs_input, ReadOnly=True)
        # 2 = wdStatisticPages (WPS 兼容此常量)
        page_count = doc.ComputeStatistics(2)
        doc.Close(SaveChanges=0)
        doc = None
        if not _warm_wps_running:  # P1-6: 不杀预热线程维持的 WPS 实例
            wps.Quit()
        wps = None

        logger.info(f"WPS COM 页数: {os.path.basename(file_path)} → {page_count} 页")
        return int(page_count)
    finally:
        if doc is not None:
            try:
                doc.Close(SaveChanges=0)
            except Exception:
                pass
        if wps is not None:
            try:
                if not _warm_wps_running:
                    wps.Quit()
            except Exception:
                pass
        # P1: 无条件配对反初始化（CoInitialize 返回 None，`== 0` 恒 False）
        _com_uninitialize_quietly()


# ============================================================
# 各格式转换器
# ============================================================

def _convert_txt_to_pdf(file_path: str, output_pdf: str) -> None:
    """TXT 文本 → PDF（reportlab，支持中文）。"""
    from reportlab.pdfgen import canvas
    from reportlab.lib.pagesizes import A4
    from reportlab.lib.units import mm
    from reportlab.pdfbase import pdfmetrics
    from reportlab.pdfbase.ttfonts import TTFont

    # 注册中文字体
    _register_chinese_font()

    # 读取文本内容（自动探测编码：utf-8-sig → gbk → latin-1）
    text = _read_text_auto(file_path)

    # P0-2: 空文本 → 写一页占位，避免生成 0 页 PDF 报成功漏打
    if not text or not text.strip():
        logger.warning(f"TXT 文件为空，生成占位页: {file_path}")
        text = "（空白文件）"

    c = canvas.Canvas(output_pdf, pagesize=A4)
    width, height = A4

    margin_left = 20 * mm
    margin_right = 20 * mm
    margin_top = 15 * mm
    margin_bottom = 15 * mm
    usable_width = width - margin_left - margin_right
    usable_height = height - margin_top - margin_bottom

    font_name = _get_chinese_font_name()
    font_size = 11
    line_height = font_size + 4

    lines = text.split("\n")
    y = height - margin_top

    for line in lines:
        if not line.strip():
            y -= line_height
        else:
            # 中文自动换行
            wrapped = _wrap_text_line(line, font_name, font_size, usable_width, c)
            for wline in wrapped:
                if y < margin_bottom:
                    c.showPage()
                    c.setFont(font_name, font_size)
                    y = height - margin_top
                c.setFont(font_name, font_size)
                c.drawString(margin_left, y, _sanitize_non_ascii(wline))
                y -= line_height

        if y < margin_bottom:
            c.showPage()
            c.setFont(font_name, font_size)
            y = height - margin_top

    c.save()
    logger.info(f"TXT → PDF 完成: {output_pdf}")


def _convert_csv_to_pdf(file_path: str, output_pdf: str) -> None:
    """CSV 表格 → PDF（reportlab 绘制表格）。"""
    import csv
    from reportlab.platypus import SimpleDocTemplate, Table, TableStyle, Paragraph
    from reportlab.lib.pagesizes import A4, landscape
    from reportlab.lib.units import mm
    from reportlab.lib import colors
    from reportlab.lib.styles import getSampleStyleSheet
    from reportlab.pdfbase import pdfmetrics
    from reportlab.pdfbase.ttfonts import TTFont
    from reportlab.platypus import PageBreak

    _register_chinese_font()
    font_name = _get_chinese_font_name()

    # 读取 CSV（自动探测编码：utf-8-sig 顺带解决 BOM 进首格问题）
    reader = csv.reader(_read_text_auto(file_path).splitlines())
    rows = list(reader)

    if not rows:
        # 空 CSV，写个占位
        from reportlab.pdfgen import canvas as cvs
        c = cvs.Canvas(output_pdf, pagesize=A4)
        c.drawString(100, 500, "(空 CSV 文件)")
        c.save()
        return

    # 使用 landscape 方向（宽表友好）
    doc = SimpleDocTemplate(output_pdf, pagesize=landscape(A4),
                            leftMargin=10*mm, rightMargin=10*mm,
                            topMargin=10*mm, bottomMargin=10*mm)

    styles = getSampleStyleSheet()
    style_normal = styles["Normal"]
    style_normal.fontName = font_name
    style_normal.fontSize = 9

    # 将每格包装为 Paragraph
    def cell(text: str) -> Paragraph:
        # P2-11: 清洗控制字符，避免 reportlab Paragraph 抛错
        clean = _CTRL_RE.sub(" ", str(text))
        # P2-6: 无中文字体回退时替换非 ASCII，避免 UnicodeEncodeError
        clean = _sanitize_non_ascii(clean)
        return Paragraph(clean.replace("&", "&amp;").replace("<", "&lt;").replace(">", "&gt;"), style_normal)

    table_data = [[cell(val) for val in row] for row in rows]

    max_rows_per_page = 40  # 横向每页大约行数
    elements = []

    for i in range(0, len(table_data), max_rows_per_page):
        chunk = table_data[i:i + max_rows_per_page]
        tbl = Table(chunk, repeatRows=1 if i == 0 else 0)
        tbl.setStyle(TableStyle([
            ("BACKGROUND", (0, 0), (-1, 0), colors.HexColor("#45475a")),
            ("TEXTCOLOR", (0, 0), (-1, 0), colors.white),
            ("GRID", (0, 0), (-1, -1), 0.5, colors.HexColor("#888888")),
            ("FONTNAME", (0, 0), (-1, -1), font_name),
            ("FONTSIZE", (0, 0), (-1, -1), 8),
            ("VALIGN", (0, 0), (-1, -1), "MIDDLE"),
            ("TOPPADDING", (0, 0), (-1, -1), 2),
            ("BOTTOMPADDING", (0, 0), (-1, -1), 2),
            ("LEFTPADDING", (0, 0), (-1, -1), 4),
            ("RIGHTPADDING", (0, 0), (-1, -1), 4),
        ]))
        elements.append(tbl)
        if i + max_rows_per_page < len(table_data):
            elements.append(PageBreak())

    doc.build(elements)
    logger.info(f"CSV → PDF 完成: {output_pdf}")


def _convert_image_to_pdf(file_path: str, output_pdf: str, orientation: str = "auto") -> None:
    """图片 → PDF（reportlab，居中适应 A4）。多页图片（TIFF/GIF）每帧一页。

    orientation: 'auto'（宽图横版 / 高图竖版，最大化打印面积）| 'landscape'（恒横版）| 'portrait'（恒竖版）"""
    from PIL import Image as PILImage
    from PIL import ImageSequence, ImageOps
    from reportlab.pdfgen import canvas
    from reportlab.lib.pagesizes import A4, landscape
    from reportlab.lib.units import mm

    img = PILImage.open(file_path)

    # 单帧图片最多渲染 5,000 万像素（防止超大图片 OOM；比 PIL 默认保护更早拒绝，故无需禁用 PIL 保护）
    MAX_IMAGE_PIXELS = 50_000_000

    c = None
    tmp_img_path = None
    page_num = 0
    try:
        for frame in ImageSequence.Iterator(img):
            # P3-?: 应用 EXIF 方向（手机竖拍照片原始像素是横的，靠 EXIF 旋转显示）。
            # 不转置会横着渲染，且宽高判定/方向检测/缩放全部基于错误的原始尺寸
            frame = ImageOps.exif_transpose(frame)
            # P1-7: 超大图片 OOM 保护 — 渲染前手动检查像素量，超限拒绝并抛明确错误
            fw, fh = frame.size
            if fw * fh > MAX_IMAGE_PIXELS:
                raise RuntimeError(
                    f"图片分辨率过大（{fw}×{fh} = {fw * fh:,} 像素，上限 {MAX_IMAGE_PIXELS:,} 像素），无法转换为 PDF: {file_path}"
                )

            # P2-12: 透明图片（RGBA/LA/带透明色板的 P）先合成到白底，避免打印黑底
            if frame.mode in ("RGBA", "LA") or (frame.mode == "P" and "transparency" in frame.info):
                rgba = frame.convert("RGBA")
                background = PILImage.new("RGB", rgba.size, "white")
                background.paste(rgba, mask=rgba.getchannel("A"))
                frame = background
            elif frame.mode not in ("RGB", "L"):
                frame = frame.convert("RGB")

            iw, ih = frame.size
            # 页面方向：auto=按宽高自动（宽图横版/高图竖版），landscape/portrait=固定方向
            if orientation == "landscape":
                page_w, page_h = landscape(A4)
            elif orientation == "portrait":
                page_w, page_h = A4
            else:
                if iw > ih:
                    page_w, page_h = landscape(A4)
                else:
                    page_w, page_h = A4

            if c is None:
                c = canvas.Canvas(output_pdf, pagesize=(page_w, page_h))
            else:
                c.setPageSize((page_w, page_h))

            margin = 10 * mm
            max_w = page_w - 2 * margin
            max_h = page_h - 2 * margin

            scale = min(max_w / iw, max_h / ih, 1.0)
            draw_w = iw * scale
            draw_h = ih * scale

            x = (page_w - draw_w) / 2
            y = (page_h - draw_h) / 2

            # 保存临时图片用于嵌入（逐帧复用同一临时文件）
            tmp_img_path = output_pdf + ".tmp.png"
            frame.save(tmp_img_path)
            c.drawImage(tmp_img_path, x, y, width=draw_w, height=draw_h)
            c.showPage()  # 每帧一页
            page_num += 1
    finally:
        img.close()
        if tmp_img_path and os.path.exists(tmp_img_path):
            try:
                os.remove(tmp_img_path)
            except OSError:
                pass

    if c is None or page_num == 0:
        # 无法读取任何帧 → 兜底生成一页占位，避免 0 页 PDF 报成功漏打
        logger.warning(f"图片无法读取任何帧，生成占位页: {file_path}")
        c = canvas.Canvas(output_pdf, pagesize=A4)
        c.drawString(100, 500, "(空白图片)")
        c.save()
    else:
        c.save()
    logger.info(f"图片 → PDF 完成: {output_pdf} ({page_num} 页)")


# ============================================================
# S0-09（2026-10-23）：Markdown 渲染后 HTML 的安全闸门 + 本地图片内联
# ============================================================
# 背景（DS-01，已动态复现）：wkhtmltopdf 带「允许本地文件访问」开关时，顾客文档里的
# <img src="file:///…/print_config.json"> 或 XHR 能把本机任意文件读进 PDF / 外发。
# D-2 已拍板**永久拒绝 HTML 文件**，`.html/.htm` 的转换入口已从扩展名表删除；只剩
# Markdown 内部仍走 HTML 管线，所以这里做两道闸：
#   ① 转换前扫描危险语法 → 命中**直接拒绝**（不净化、不"尽力而为"）；
#   ② 去掉「允许本地文件访问」开关后本地相对路径图片会被**静默丢弃**（附录 A-7），
#      故先把输入文件同目录（含子目录）里的图片内联成 data: URI。内联做不到（不存在/
#      越界/超限/格式不支持）就**明确失败**，绝不静默少印图片。

# 与后端 S0-05 的 Markdown 扫描同一份判据；顺序无所谓，命中即拒。
_UNSAFE_HTML_PATTERNS: tuple[tuple[str, re.Pattern[str]], ...] = (
    ("file: 协议（可读取本机任意文件）", re.compile(r"file:", re.IGNORECASE)),
    ("UNC 网络路径（\\\\server\\share）", re.compile(r"\\\\")),
    ("<script> 脚本", re.compile(r"<\s*script", re.IGNORECASE)),
    ("<iframe> 内嵌框架", re.compile(r"<\s*iframe", re.IGNORECASE)),
    ("<object> 外部对象", re.compile(r"<\s*object", re.IGNORECASE)),
    ("<embed> 外部嵌入", re.compile(r"<\s*embed", re.IGNORECASE)),
    ("内联事件处理器（on…=）", re.compile(r"\bon\w+\s*=", re.IGNORECASE)),
    ("data:text/html 内联文档", re.compile(r"data\s*:\s*text/html", re.IGNORECASE)),
)

# 本地图片内联上限（附录 A-7）：单文件 ≤10MB、单份文档合计 ≤50MB
_MAX_INLINE_IMAGE_BYTES = 10 * 1024 * 1024
_MAX_INLINE_IMAGE_TOTAL_BYTES = 50 * 1024 * 1024
# 只内联位图。SVG 可内嵌脚本（且属 D-2 的永久拒绝类型）⇒ 一律不内联，直接明确失败。
_INLINE_IMAGE_MIME = {
    ".png": "image/png",
    ".jpg": "image/jpeg",
    ".jpeg": "image/jpeg",
    ".gif": "image/gif",
    ".bmp": "image/bmp",
    ".webp": "image/webp",
    ".tif": "image/tiff",
    ".tiff": "image/tiff",
}

_IMG_SRC_RE = re.compile(
    r"""(<img\b[^>]*?\bsrc\s*=\s*)(?:"([^"]*)"|'([^']*)')""",
    re.IGNORECASE,
)


def _scan_unsafe_html(html: str) -> None:
    """Markdown 渲染后的 HTML 危险语法扫描（命中即拒绝转换，不做净化）。

    命中抛现有的转换失败异常（`RuntimeError`，与 wkhtmltopdf 失败同一族 —— 本模块没有
    也不新增 `ConversionError` 类），文案以「文档包含不安全内容」开头，GUI 会把它原样
    显示在「✗ 错误: …」里，操作员据此请顾客另存 PDF/DOCX 或转人工。
    """
    if not html:
        return
    for label, pattern in _UNSAFE_HTML_PATTERNS:
        m = pattern.search(html)
        if not m:
            continue
        pos = m.start()
        snippet = html[max(0, pos - 20):pos + 60].replace("\n", " ").replace("\r", " ")
        raise RuntimeError(
            f"文档包含不安全内容（{label}），已拒绝转换。"
            f"命中片段: …{snippet}…。"
            f"本工具不允许打印会读取本机文件或执行脚本的文档；"
            f"请让顾客另存为 PDF/DOCX 后重试，或联系管理员人工核对。"
        )


# ── S2-03 外部引用策略：转换过程一律不访问外网 ──
# Markdown 里可以出现指向远程的 `<img src=http…>`、CSS `url(http…)`/`@import`、
# `<link rel=stylesheet href=http…>`、`<base href=…>` 与 `<meta http-equiv=refresh>`
# （后两者能把相对地址/整页跳到攻击者站点）。S0-09 已经禁了 JS 与本地文件访问，
# 但 wkhtmltopdf 仍会去下载这些远程资源 —— 顾客文档可以让店铺机向任意地址发请求
# （内网探测/打点），也会把转换拖到 90 s 超时。策略：**不抓取**，直接剥离并记日志。
_REMOTE_URL_RE = re.compile(r"^\s*(?:https?:)?//", re.IGNORECASE)
_FETCH_ATTR_RE = re.compile(
    r"""(\s(?:src|srcset|poster)\s*=\s*)(?:"([^"]*)"|'([^']*)')""", re.IGNORECASE)
_LINK_TAG_RE = re.compile(r"<\s*link\b[^>]*>", re.IGNORECASE)
_BASE_TAG_RE = re.compile(r"<\s*base\b[^>]*>", re.IGNORECASE)
_META_REFRESH_RE = re.compile(
    r"""<\s*meta\b[^>]*http-equiv\s*=\s*["']?\s*refresh["']?[^>]*>""", re.IGNORECASE)
_CSS_IMPORT_RE = re.compile(r"@import\b[^;]*;", re.IGNORECASE)
_CSS_URL_RE = re.compile(r"""url\(\s*(["']?)([^)"']*)\1\s*\)""", re.IGNORECASE)


def _attr_value(tag: str, name: str) -> str:
    m = re.search(r"""\b%s\s*=\s*(?:"([^"]*)"|'([^']*)')""" % re.escape(name), tag,
                  re.IGNORECASE)
    if not m:
        return ""
    return m.group(1) if m.group(1) is not None else (m.group(2) or "")


def _strip_remote_refs(html: str) -> tuple[str, int]:
    """剥离所有会发起网络请求的外部引用，返回 (净化后 HTML, 移除处数)。

    只处理"会被 wkhtmltopdf 主动抓取"的引用；`<a href>` 只是链接（无 JS、不会自动打开），
    保留不动（不影响打印内容）。本地相对路径/data: URI 原样保留。
    """
    if not html:
        return html, 0
    removed = 0

    html, n = _BASE_TAG_RE.subn("", html)          # <base> 会改变相对地址的解析基准
    removed += n

    def _meta(m: re.Match) -> str:
        nonlocal removed
        removed += 1
        return ""

    html = _META_REFRESH_RE.sub(_meta, html)       # meta refresh 可整页跳转到远程

    def _link(m: re.Match) -> str:
        nonlocal removed
        tag = m.group(0)
        if _REMOTE_URL_RE.search(_attr_value(tag, "href")):
            removed += 1
            return ""
        return tag

    html = _LINK_TAG_RE.sub(_link, html)           # 远程样式表/预加载

    def _fetch_attr(m: re.Match) -> str:
        nonlocal removed
        val = m.group(2) if m.group(2) is not None else (m.group(3) or "")
        parts = [p.strip() for p in val.split(",")] if "srcset" in m.group(1).lower() else [val.strip()]
        if any(_REMOTE_URL_RE.match(p) for p in parts if p):
            removed += 1
            return ""                              # 整个属性移除：没有 src 就不会发请求
        return m.group(0)

    html = _FETCH_ATTR_RE.sub(_fetch_attr, html)   # img/source/video 等

    def _css_url(m: re.Match) -> str:
        nonlocal removed
        val = (m.group(2) or "").strip()
        if _REMOTE_URL_RE.match(val):
            removed += 1
            return 'url("data:,")'                 # data: 不会出网
        return m.group(0)

    html = _CSS_URL_RE.sub(_css_url, html)

    def _css_import(m: re.Match) -> str:
        nonlocal removed
        if _REMOTE_URL_RE.search(m.group(0)):
            removed += 1
            return ""
        return m.group(0)

    html = _CSS_IMPORT_RE.sub(_css_import, html)
    return html, removed


def _inline_local_images(html: str, base_dir: str) -> str:
    """把 `<img src>` 指向的本地文件内联成 data: URI（仅限 base_dir 及其子目录）。

    为什么必须做（附录 A-7）：wkhtmltopdf 0.12 去掉「允许本地文件访问」开关后，
    本地相对路径图片会被**静默丢弃**（不报错、PDF 里就是没有图）—— 顾客文档会少印
    图片，而操作员看不出任何异常。所以转换前把图片自己读进来内联。

    做不到的情况（图片不存在 / 超出输入文件目录 / 单文件 >10MB / 合计 >50MB / 格式
    不支持）一律抛 RuntimeError 明确失败 —— **绝不**允许静默少印。
    """
    base = os.path.abspath(base_dir or ".")
    total = 0

    def _repl(m: re.Match) -> str:
        nonlocal total
        prefix = m.group(1)
        src = m.group(2) if m.group(2) is not None else (m.group(3) or "")
        quote = '"' if m.group(2) is not None else "'"
        raw = src.strip()
        low = raw.lower()
        # 已经是内联数据 / 远程 URL / 协议相对地址：原样保留（远程图仍交给 wkhtmltopdf
        # 按 90s 整体超时去取；取不到属网络问题，不属于"本地文件访问"的范畴）
        if (not raw or low.startswith("data:") or low.startswith("http://")
                or low.startswith("https://") or raw.startswith("//")):
            return m.group(0)
        if low.startswith("file:"):
            # 正常走不到（_scan_unsafe_html 已先拒绝），留着兜底防将来漏审
            raise RuntimeError(
                f"文档包含不安全内容（file: 协议图片 {raw}），已拒绝转换。"
                f"请让顾客把图片嵌入文档后另存为 PDF/DOCX 再打印。")

        rel = raw.split("#", 1)[0].split("?", 1)[0]
        try:
            rel = unquote(rel)
        except Exception:  # noqa: BLE001 — 解码失败就按原样处理
            pass
        target = os.path.abspath(rel if os.path.isabs(rel) else os.path.join(base, rel))
        try:
            inside = os.path.commonpath([base, target]) == base
        except ValueError:
            inside = False
        if not inside:
            raise RuntimeError(
                f"文档引用了输入文件目录之外的本地图片，已中止转换（避免读取本机其它文件）: {raw}。"
                f"请把图片放到文档同目录（或其子目录）后重试，或让顾客另存为 PDF/DOCX。")
        if not os.path.isfile(target):
            raise RuntimeError(
                f"文档引用的本地图片不存在，已中止转换（避免静默少印图片）: {raw}。"
                f"请补齐图片后重试，或让顾客另存为 PDF/DOCX。")
        ext = os.path.splitext(target)[1].lower()
        mime = _INLINE_IMAGE_MIME.get(ext)
        if not mime:
            raise RuntimeError(
                f"文档引用的本地图片格式不支持内联（{ext or '无扩展名'}），已中止转换: {raw}。"
                f"请换成 PNG/JPG 等位图后重试。")
        try:
            size = os.path.getsize(target)
        except OSError as e:
            raise RuntimeError(f"读取本地图片信息失败，已中止转换: {raw} ({e})") from None
        if size > _MAX_INLINE_IMAGE_BYTES:
            raise RuntimeError(
                f"文档引用的本地图片过大（{size / 1024 / 1024:.1f} MB > 10 MB 上限），"
                f"已中止转换（避免静默少印图片）: {raw}。请压缩图片后重试。")
        if total + size > _MAX_INLINE_IMAGE_TOTAL_BYTES:
            raise RuntimeError(
                f"文档引用的本地图片合计超过 50 MB 上限，已中止转换（避免静默少印图片）。"
                f"请压缩/精简图片后重试。")
        try:
            with open(target, "rb") as f:
                data = f.read()
        except OSError as e:
            raise RuntimeError(f"本地图片读取失败，已中止转换: {raw} ({e})") from None
        total += len(data)
        return f"{prefix}{quote}data:{mime};base64,{base64.b64encode(data).decode('ascii')}{quote}"

    return _IMG_SRC_RE.sub(_repl, html)


def _convert_html_to_pdf(html_path_or_content: str, output_pdf: str, is_content: bool = False) -> None:
    """HTML 内容 → PDF（wkhtmltopdf 直接 subprocess 调用 + 90s 超时）。

    ⚠ 自 S0-09 / D-2 起**不再有 HTML 文件打印入口**（`.html/.htm` 已从
    `UniversalConverter.CONVERSION_MAP` 删除），本函数只供 Markdown 内部调用。

    说明：pdfkit 不暴露 timeout 参数（其底层就是调用 wkhtmltopdf 可执行文件），
    故改为直接 subprocess 调用，可加超时与安全选项。S0-09：命令行不含「允许本地
    文件访问」（local-file-access）开关，且带 `--disable-javascript`（顾客文档里的
    JS 一律不执行）；JS 关闭后限制脚本执行时长的两个参数失去意义，已一并移除
    （仍保留 90 s 进程超时）。
    """
    wk_path = _find_wkhtmltopdf()
    if not wk_path:
        raise RuntimeError(
            "未找到 wkhtmltopdf。请安装后加入 PATH。\n"
            "下载地址: https://wkhtmltopdf.org/downloads.html"
        )

    # 内容模式：先写入临时 HTML 文件再转换
    temp_html: str | None = None
    try:
        if is_content:
            # S2-03 外部引用策略：先剥离远程图片/CSS/跳转（转换过程不访问外网）
            html_text, n_remote = _strip_remote_refs(html_path_or_content)
            if n_remote:
                logger.warning(
                    f"已移除 {n_remote} 处外部引用（远程图片/CSS/刷新跳转）："
                    f"转换过程不访问外网，相关图片不会打印")
            fd, temp_html = tempfile.mkstemp(suffix=".html", prefix="_md_")
            with os.fdopen(fd, "w", encoding="utf-8") as f:
                f.write(html_text)
            input_path = temp_html
        else:
            input_path = html_path_or_content

        cmd = [
            wk_path,
            "--page-size", "A4",
            "--encoding", "UTF-8",
            # S0-09 / DS-01：**不许**读本机文件（原先「允许本地文件访问」的参数已删除）。
            # 本地图片由 _inline_local_images 提前内联成 data: URI（附录 A-7）。
            # JS 一律不执行：顾客文档里的脚本无法读文件、也无法外发（XHR/fetch/Image）。
            "--disable-javascript",
            "--no-outline",
            # 页边距 12mm（2026-12-01 与 `_MD_PAGE_CSS` 的 `@page{margin:12mm}` 对齐）：
            # 原先 10mm 在代码块/表格贴边时会被页边界切掉半行字。
            "--margin-top", "12mm",
            "--margin-bottom", "12mm",
            "--margin-left", "12mm",
            "--margin-right", "12mm",
            input_path,
            os.path.abspath(output_pdf),
        ]
        logger.info(f"执行 wkhtmltopdf: {' '.join(cmd[:5])}... (超时 90s)")

        result = subprocess.run(
            cmd,
            capture_output=True,
            text=True,
            encoding="utf-8",
            errors="replace",
            timeout=90,
        )
        if result.returncode != 0:
            raise RuntimeError(
                f"wkhtmltopdf 转换失败 (rc={result.returncode}): {result.stderr.strip()[:300]}"
            )
    except subprocess.TimeoutExpired:
        # 超时 → 抛明确错误，不再挂死（JS 已禁用，通常是文档过大或远程图片下载过慢）
        raise RuntimeError("wkhtmltopdf 转换超时（90 秒），已中止（文档过大或远程图片下载过慢）") from None
    except FileNotFoundError:
        raise RuntimeError(f"wkhtmltopdf 可执行文件未找到: {wk_path}") from None
    finally:
        if temp_html and os.path.isfile(temp_html):
            try:
                os.remove(temp_html)
            except OSError:
                pass

    logger.info(f"HTML → PDF 完成: {output_pdf}")


# ============================================================
# Markdown 里的 LaTeX 公式（2026-11-13 用户反馈：md 不支持 LaTeX）
# ============================================================
# 现场问题：`03_题库_解析几何.md` 里的 $\frac{x^2}{a^2}+\frac{y^2}{b^2}=1$ 被原样打进
# PDF —— python-markdown 不解析 TeX，而 HTML→PDF 那条路带 `--disable-javascript`
# （S0-09 的安全口径），MathJax / KaTeX 这类前端方案根本跑不起来。
# 现在的做法：**只在这份 Markdown 确实含公式时**改用「无头浏览器（Edge / Chrome）+ 本地
# KaTeX」渲染；不含公式的文档继续走 wkhtmltopdf（更快，也是现场跑了一年多的路径）。
# KaTeX 的 js / css / 字体随程序分发（assets/katex/，woff2 字体已内联成 data: URI）⇒
# 转换过程不访问外网、不依赖本机装 Node，也不读顾客机上任何文件。
# 安全口径不变：`_scan_unsafe_html` 已先拒 <script>/on…=/file:/iframe 等危险语法，
# `_strip_remote_refs` 再剥远程引用；浏览器里唯一会执行的脚本就是我们注入的 KaTeX。

_MD_MATH_RES = (
    re.compile(r"\$\$.+?\$\$", re.S),
    re.compile(r"\\\[.+?\\\]", re.S),
    re.compile(r"\\\(.+?\\\)", re.S),
    re.compile(r"(?<![\\$])\$[^$\n]+?\$"),
)

_KATEX_ASSET_CACHE: dict[str, str] = {}

_MATH_PAGE_CSS = """
@page { size: A4; margin: 12mm 12mm; }
html, body { -webkit-print-color-adjust: exact; print-color-adjust: exact; }
.katex-display { margin: 0.55em 0; }
.katex { font-size: 1.02em; }
"""

_MATH_RENDER_JS = (
    "renderMathInElement(document.body,{delimiters:["
    "{left:'$$',right:'$$',display:true},"
    "{left:'\\\\[',right:'\\\\]',display:true},"
    "{left:'$',right:'$',display:false},"
    "{left:'\\\\(',right:'\\\\)',display:false}],"
    "throwOnError:false,strict:false,trust:false});"
)


def _md_has_math(md_text: str) -> bool:
    """这份 Markdown 里有没有 LaTeX 公式（粗判，宁宽勿漏：漏判只是退回老行为）。"""
    if not md_text:
        return False
    return any(rx.search(md_text) for rx in _MD_MATH_RES)


# ── Markdown 转换引擎（2026-12-01 开发计划 Phase 0.3）────────────────────────
# 默认 `auto` = 改动前的老行为：有公式用无头浏览器 + 本地 KaTeX，没公式用 wkhtmltopdf。
# 另外三种是**显式选择**（用户定的口径："缺什么就灰什么"，见 GUI 默认任务参数页）：
#   · wkhtmltopdf —— 与 auto 的非公式路径逐字节一致（更快，跑了一年多）；
#   · browser     —— 一律走无头 Edge/Chrome（非公式时关掉脚本引擎，安全口径不变）；
#   · pandoc      —— 先 pandoc 出「自包含 HTML」，再交给 wkhtmltopdf（不依赖 LaTeX）；
#                    本机没装 pandoc ⇒ RuntimeError → 自动回落 auto。
MD_ENGINES = ("auto", "wkhtmltopdf", "browser", "pandoc")
MD_ENGINE_LABELS = {
    "auto": "自动（有公式用浏览器）",
    "wkhtmltopdf": "wkhtmltopdf（快）",
    "browser": "无头浏览器（Edge / Chrome）",
    "pandoc": "Pandoc",
}


def available_md_engines() -> list[str]:
    """本机实际可用的 Markdown 引擎清单（总是含 auto；供设备能力上报与移动端置灰）。

    探测异常一律按缺失处理（与 GUI `_md_engine_entries` 同口径）。
    """
    out = ["auto"]
    try:
        if _find_wkhtmltopdf():
            out.append("wkhtmltopdf")
    except Exception:  # noqa: BLE001
        pass
    try:
        if _find_headless_browser():
            out.append("browser")
    except Exception:  # noqa: BLE001
        pass
    try:
        if _find_pandoc():
            out.append("pandoc")
    except Exception:  # noqa: BLE001
        pass
    return out

# Markdown 页面的**唯一**样式来源（wkhtmltopdf 与无头浏览器共用同一份）。
# 现场问题与口径（2026-12-01）：
#   · 代码块里的长行原先靠 `overflow-x: auto` —— 那是"屏幕上的横向滚动条"，纸面上
#     直接被裁掉，右半边看不见 ⇒ `pre{white-space: pre-wrap}` 才是折行的正解；
#   · 表格跨页会被拦腰截断、代码块在页边被切断 ⇒ `break-inside: avoid`（wkhtmltopdf
#     的 QtWebKit 认 `page-break-inside`，Chromium 认 `break-inside`，两条都写）；
#   · `@page` 只有浏览器认（能在页面盒子外再留 12mm 边距）；wkhtmltopdf 走命令行
#     `--margin-*`，同一份 CSS 在两边都安全（注释写清楚，免得有人以为 wk 会读 @page）。
_MD_PAGE_CSS = """
@page { size: A4; margin: 12mm; }
html, body { -webkit-print-color-adjust: exact; print-color-adjust: exact; }
body { font-family: "Microsoft YaHei", "Segoe UI", sans-serif; font-size: 12pt;
       line-height: 1.75; max-width: 780px; margin: 0 auto; padding: 0; color: #222; }
pre, table, blockquote, img, .katex-display { break-inside: avoid; page-break-inside: avoid; }
tr { break-inside: avoid; page-break-inside: avoid; }
h1, h2, h3, h4, h5, h6 { break-after: avoid; page-break-after: avoid; }
pre, code { white-space: pre-wrap; word-break: break-all; }
pre { background: #f4f4f4; padding: 12px; border-radius: 4px; }
code { background: #f4f4f4; padding: 2px 6px; border-radius: 3px;
       font-family: "Consolas", "Courier New", monospace; }
table { border-collapse: collapse; width: 100%; }
th, td { border: 1px solid #ccc; padding: 8px; text-align: left; }
th { background: #eee; }
img { max-width: 100%; }
"""


def _md_html_document(md_text: str) -> str:
    """Markdown → 完整 HTML 文档（样式统一取 `_MD_PAGE_CSS`；不再各处拼一份）。"""
    import markdown  # noqa: PLC0415

    md_body = markdown.markdown(md_text, extensions=["tables", "fenced_code", "codehilite"])
    return f"""<!DOCTYPE html>
<html lang="zh-CN">
<head>
<meta charset="utf-8">
<style>{_MD_PAGE_CSS}</style>
</head>
<body>
{md_body}
</body>
</html>"""


def _asset_path(*parts: str) -> str:
    """随程序分发的静态资产（源码运行 = 本文件同级 assets/；打包 = _MEIPASS）。"""
    base = getattr(sys, "_MEIPASS", None) or os.path.dirname(os.path.abspath(__file__))
    return os.path.join(base, "assets", *parts)


def _katex_assets() -> tuple[str, str, str]:
    """读取 KaTeX 资产（进程内只读一次）；缺文件抛 RuntimeError。"""
    if not _KATEX_ASSET_CACHE:
        wanted = {
            "css": _asset_path("katex", "katex-inline.css"),
            "js": _asset_path("katex", "katex.min.js"),
            "auto": _asset_path("katex", "auto-render.min.js"),
        }
        for label, path in wanted.items():
            if not os.path.isfile(path):
                raise RuntimeError(f"缺少 KaTeX 资源（{label}）: {path}")
            with open(path, "r", encoding="utf-8") as f:
                _KATEX_ASSET_CACHE[label] = f.read()
    return (_KATEX_ASSET_CACHE["css"], _KATEX_ASSET_CACHE["js"],
            _KATEX_ASSET_CACHE["auto"])


def _find_headless_browser() -> str:
    """找可用的无头浏览器（Edge 优先，其次 Chrome）。找不到返回 ""。

    为什么用浏览器而不是继续用 wkhtmltopdf：wkhtmltopdf 走的是老 QtWebKit，而且我们的
    命令行固定 `--disable-javascript`（顾客文档里的脚本一律不执行）；KaTeX 是前端库，
    没有 JS 引擎就没有公式。Edge 在 Windows 10/11 上是系统自带组件，比"再装一个转换器"
    更现实；找不到浏览器时退回纯文本公式（不阻断打印）。
    """
    env = (os.environ.get("HN_PRINT_BROWSER") or "").strip()
    if env and os.path.isfile(env):
        return env
    candidates = [
        os.path.expandvars(r"%ProgramFiles(x86)%\Microsoft\Edge\Application\msedge.exe"),
        os.path.expandvars(r"%ProgramFiles%\Microsoft\Edge\Application\msedge.exe"),
        os.path.expandvars(r"%ProgramFiles%\Google\Chrome\Application\chrome.exe"),
        os.path.expandvars(r"%ProgramFiles(x86)%\Google\Chrome\Application\chrome.exe"),
        os.path.expandvars(r"%LOCALAPPDATA%\Google\Chrome\Application\chrome.exe"),
        os.path.expandvars(r"%LOCALAPPDATA%\Microsoft\Edge\Application\msedge.exe"),
        "/usr/bin/microsoft-edge",
        "/usr/bin/google-chrome",
        "/usr/bin/chromium",
    ]
    for path in candidates:
        if path and os.path.isfile(path):
            return path
    return ""


def _convert_html_via_browser(html: str, output_pdf: str, *, math: bool = False) -> None:
    """HTML → PDF（无头 Edge / Chrome）。

    Args:
        html: 完整 HTML 文档（样式已内联；调用方负责先做危险语法扫描与本地图片内联）
        output_pdf: 输出 PDF 路径
        math: True ⇒ 额外注入本地 KaTeX 与其自动渲染脚本（**唯一**允许执行的脚本）；
            False ⇒ 注入严格 CSP（`script-src 'none'; default-src 'none'`）——
            顾客 md 里的 <script> 一律不执行，外网资源也一律不加载。
            ⚠ 不用关闭脚本引擎的 blink 设置：实测本机 Edge（--headless=new
            --print-to-pdf）会以 rc=0 静默退出且**不产出 PDF**（2026-12 现场），
            被迫回落 wkhtmltopdf。CSP 在阻止脚本的同时让 Chromium 正常出图。

    为什么单独开这一条（2026-11-13 起）：wkhtmltopdf 固定 `--disable-javascript`，
    KaTeX 是前端库，没有 JS 引擎就没有公式；而浏览器在 Win10/11 上是系统自带组件。
    """
    browser = _find_headless_browser()
    if not browser:
        raise RuntimeError(
            "没有可用的无头浏览器（Microsoft Edge / Google Chrome），无法渲染 LaTeX 公式")
    # 远程引用照旧剥掉：浏览器同样不该替顾客去外网取图/取样式（内网探测 / 打点）
    html, n_remote = _strip_remote_refs(html)
    if n_remote:
        logger.warning(f"已移除 {n_remote} 处外部引用（远程图片/CSS/跳转）："
                       f"转换过程不访问外网，相关图片不会打印")
    js_flags: list[str] = []
    if math:
        katex_css, katex_js, katex_auto = _katex_assets()
        html = html.replace(
            "</head>",
            f"<style>{katex_css}</style><style>{_MATH_PAGE_CSS}</style></head>", 1)
        html = html.replace(
            "</body>",
            f"<script>{katex_js}</script><script>{katex_auto}</script>"
            f"<script>{_MATH_RENDER_JS}</script></body>", 1)
    else:
        # 严格 CSP：禁止一切脚本与外网资源（样式内联 / 本地图片已转 data: URI）。
        # 注意它必须进 <head> 且排在顾客可控内容之前；Math 分支已经过
        # `_scan_unsafe_html` + `_strip_remote_refs`，并且要执行本地 KaTeX，故不注入。
        _csp = ("<meta http-equiv=\"Content-Security-Policy\" content=\""
                "default-src 'none'; style-src 'unsafe-inline'; img-src data:; "
                "font-src data:; script-src 'none'\">")
        if "</head>" in html:
            html = html.replace("</head>", _csp + "</head>", 1)
        else:
            html = _csp + html
    out_abs = os.path.abspath(output_pdf)
    with tempfile.TemporaryDirectory(prefix="_mdbr_") as td:
        page_path = os.path.join(td, "page.html")
        with open(page_path, "w", encoding="utf-8") as f:
            f.write(html)
        cmd = [
            browser,
            "--headless=new",
            "--disable-gpu",
            "--no-first-run",
            "--no-default-browser-check",
            "--disable-extensions",
            "--mute-audio",
            "--hide-scrollbars",
            "--virtual-time-budget=15000",
            f"--user-data-dir={os.path.join(td, 'profile')}",
            "--no-pdf-header-footer",
            "--print-to-pdf-no-header",
            *js_flags,
            f"--print-to-pdf={out_abs}",
            "file:///" + page_path.replace("\\", "/"),
        ]
        logger.info(f"浏览器渲染：{os.path.basename(browser)} 无头模式 → PDF"
                    f"（{'含公式' if math else '普通文档'}，超时 150s）")
        result = subprocess.run(cmd, capture_output=True, text=True,
                                encoding="utf-8", errors="replace", timeout=150)
        if result.returncode != 0:
            raise RuntimeError(
                f"无头浏览器渲染失败 (rc={result.returncode}): "
                f"{(result.stderr or '').strip()[:300]}")
    if not _pdf_product_ok(output_pdf):
        raise RuntimeError("无头浏览器没有产出可用的 PDF（产物为空或不是 PDF）")


def _convert_math_html_to_pdf(html: str, output_pdf: str) -> None:
    """含公式的 Markdown HTML → PDF（无头浏览器 + 本地 KaTeX，全程离线）。

    保留这个名字：调用点与历史验收脚本都按它判"公式分支"；实现委托给通用入口。
    """
    _convert_html_via_browser(html, output_pdf, math=True)


def _find_pandoc() -> str:
    """本机 pandoc 可执行文件路径；没装返回 ""（GUI 用它决定下拉项是否灰掉）。"""
    try:
        return shutil.which("pandoc") or ""
    except Exception:  # noqa: BLE001
        return ""


def _convert_md_via_pandoc(md_text: str, file_path: str, output_pdf: str) -> None:
    """Pandoc：Markdown → **自包含 HTML** → wkhtmltopdf → PDF。

    为什么不直接 `pandoc -o x.pdf`：那要求本机再有 LaTeX（或 xelatex）引擎，而门店机器
    上只有打印工具的既有依赖。`--embed-resources` 把图片/样式全部内联进 HTML，
    与 `_inline_local_images` 的 data: URI 思路一致，转换过程不访问外网。
    """
    pandoc = _find_pandoc()
    if not pandoc:
        raise RuntimeError("未安装 Pandoc（请安装后加入 PATH，或改用其它引擎）")
    src_dir = os.path.dirname(os.path.abspath(file_path)) or "."
    with tempfile.TemporaryDirectory(prefix="_mdpd_") as td:
        src_md = os.path.join(td, "input.md")
        html_out = os.path.join(td, "output.html")
        with open(src_md, "w", encoding="utf-8") as f:
            f.write(md_text)
        cmd = [
            pandoc,
            src_md,
            "-t", "html5",
            "--standalone",
            "--embed-resources",
            # 相对图片按**源文件所在目录**解析（我们把 md 复制到了临时目录）
            f"--resource-path={src_dir}",
            "--metadata", f"title={os.path.basename(file_path)}",
            "-o", html_out,
        ]
        logger.info(f"执行 pandoc: {' '.join(cmd[:4])}... (超时 90s)")
        result = subprocess.run(cmd, capture_output=True, text=True,
                                encoding="utf-8", errors="replace", timeout=90)
        if result.returncode != 0 or not os.path.isfile(html_out):
            raise RuntimeError(
                f"pandoc 转换失败 (rc={result.returncode}): "
                f"{(result.stderr or '').strip()[:300]}")
        with open(html_out, "r", encoding="utf-8") as f:
            html = f.read()
    # pandoc 的输出是**新的** HTML 文档：样式、安全扫描、本地图片内联都要重做一遍
    html = html.replace("</head>", f"<style>{_MD_PAGE_CSS}</style></head>", 1)
    _scan_unsafe_html(html)
    html = _inline_local_images(html, src_dir)
    _convert_html_to_pdf(html, output_pdf, is_content=True)


def _convert_markdown_to_pdf(file_path: str, output_pdf: str, md_engine: str = "auto") -> None:
    """Markdown → HTML → PDF（S0-09：转换前做危险语法扫描 + 本地图片内联）。

    `md_engine` 取值见 `MD_ENGINES`（Phase 0.3）：
      · auto        —— 有公式用无头浏览器，没公式用 wkhtmltopdf（**改动前的老行为**）；
      · wkhtmltopdf —— 一律 wkhtmltopdf（快，但没有公式渲染）；
      · browser     —— 一律无头 Edge/Chrome（非公式时关掉脚本引擎，安全口径不变）；
      · pandoc      —— pandoc 出自包含 HTML 再交给 wkhtmltopdf。
    非法值按 auto；pandoc 未装、浏览器缺失、渲染失败都**回落 auto**（宁可慢一点也要出纸）。
    """
    md_text = _read_text_auto(file_path)  # 与 TXT/CSV 一致的编码探测链（utf-8-sig → gbk → latin-1）
    html = _md_html_document(md_text)

    _scan_unsafe_html(html)  # 先拒危险语法（file:/脚本/事件处理器…），再谈图片
    # 本地相对路径图片内联成 data: URI —— 必须做在转换**之前**（附录 A-7）
    html = _inline_local_images(html, os.path.dirname(os.path.abspath(file_path)))

    engine = (md_engine or "auto").strip().lower()
    if engine not in MD_ENGINES:
        logger.warning(f"未知的 Markdown 引擎 {md_engine!r}，按自动处理")
        engine = "auto"

    if engine == "pandoc":
        try:
            _convert_md_via_pandoc(md_text, file_path, output_pdf)
            logger.info(f"Markdown（Pandoc）→ PDF 完成: {output_pdf}")
            return
        except Exception as e:  # noqa: BLE001
            logger.warning(f"Pandoc 转换失败，回落到自动引擎：{e}")
            engine = "auto"

    if engine == "wkhtmltopdf":
        _convert_html_to_pdf(html, output_pdf, is_content=True)
        logger.info(f"Markdown（wkhtmltopdf）→ PDF 完成: {output_pdf}")
        return

    if engine == "browser":
        try:
            _convert_html_via_browser(html, output_pdf, math=_md_has_math(md_text))
            logger.info(f"Markdown（无头浏览器）→ PDF 完成: {output_pdf}")
            return
        except Exception as e:  # noqa: BLE001
            logger.warning(
                f"无头浏览器渲染失败，回落到 wkhtmltopdf（公式会保留原始 LaTeX 写法）：{e}")
            _convert_html_to_pdf(html, output_pdf, is_content=True)
            logger.info(f"Markdown（回落 wkhtmltopdf）→ PDF 完成: {output_pdf}")
            return

    # 2026-11-13：含 LaTeX 公式时改走「无头浏览器 + 本地 KaTeX」；否则保持 wkhtmltopdf。
    if _md_has_math(md_text):
        try:
            _convert_math_html_to_pdf(html, output_pdf)
            logger.info(f"Markdown（含 LaTeX 公式）→ PDF 完成: {output_pdf}")
            return
        except Exception as e:  # noqa: BLE001
            logger.warning(
                f"公式渲染失败，回落到纯文本公式输出（公式会保留原始 LaTeX 写法）：{e}")

    _convert_html_to_pdf(html, output_pdf, is_content=True)
    logger.info(f"Markdown → PDF 完成: {output_pdf}")


def _pdf_product_ok(path: str) -> bool:
    """转换产物是否**真的**是一份能用的 PDF：存在、非空、且以 `%PDF` 开头。

    为什么需要（D5 第 4 条）：Word/WPS 的 COM 导出会**静默成功** —— `ExportAsFixedFormat`
    正常返回、不抛异常，但产物可能是 0 字节、半截文件，或压根不是 PDF（写成了别的格式）。
    降级链原先只看"函数没抛异常"就 `return`，而真正的产物校验在**链外**
    （`UniversalConverter.convert_to_pdf` 末尾）⇒ 这类情况 LibreOffice 兜底永远轮不到，
    用户拿到一个打不开的文件（甚至被当成"转换成功"去打印）。

    判定口径与链外**保持同一份实现**（链内外各写一套迟早漂移）：四种转换引擎的产物都是
    真 PDF，多要一个 `%PDF` 头不会误伤。"""
    try:
        if not path or not os.path.isfile(path) or os.path.getsize(path) == 0:
            return False
        with open(path, "rb") as f:
            return f.read(5).startswith(b"%PDF")
    except OSError:
        return False


def _discard_invalid_pdf(path: str) -> None:
    """丢弃被判定为无效的产物（COM 静默成功留下的 0 字节/非 PDF 残次品）。

    必须在降级到下一引擎**之前**删掉：否则半截文件留在原位，下一引擎可能"看到已存在"
    而不覆盖，或最终被当成转换结果交出去。失败只记日志，不影响降级流程。"""
    try:
        if path and os.path.isfile(path):
            os.remove(path)
            logger.warning(f"已丢弃无效的转换产物: {path}")
    except OSError as e:
        logger.warning(f"丢弃无效产物失败（忽略）: {path} ({e})")


_DANGEROUS_FIELD_RE = re.compile(
    rb"(?<![A-Z0-9_])(?:INCLUDEPICTURE|INCLUDETEXT|IMPORT|LINK|DDEAUTO|DDE)(?![A-Z0-9_])")
_FLD_TOKEN_RE = re.compile(
    rb"<w:fldChar\b[^>]*>|<w:instrText\b[^>]*?(?:/>|>.*?</w:instrText>)", re.S | re.I)
_FLDTYPE_RE = re.compile(rb'w:fldCharType\s*=\s*(["\'])(begin|separate|end)\1', re.I)
_INSTR_OPEN_RE = re.compile(rb"<w:instrText\b[^>]*>", re.I)
_INSTR_INNER_RE = re.compile(rb"<w:instrText\b[^>]*>(.*?)</w:instrText>", re.S | re.I)


def _xml_local(tag: str) -> str:
    return tag.rsplit("}", 1)[-1]


def _rels_part_name(rels_name: str) -> str:
    """`word/_rels/document.xml.rels` → `word/document.xml`；根关系返回 ""。"""
    if rels_name == "_rels/.rels":
        return ""
    if "/_rels/" not in rels_name:
        return ""
    base, rels_file = rels_name.rsplit("/_rels/", 1)
    part = rels_file[:-len(".rels")] if rels_file.endswith(".rels") else rels_file
    return (base + "/" if base else "") + part


def _strip_rels_part(raw: bytes) -> tuple[bytes, list[bytes]]:
    """删掉 .rels 里所有 `TargetMode="External"`（不区分引号/自闭合）的关系。

    用 ElementTree 解析而非正则：单引号属性、非自闭合的 `</Relationship>` 写法都是
    合法 XML，正则很容易被它们绕过（2026-12 审计 M-2）。
    """
    import xml.etree.ElementTree as ET  # noqa: PLC0415

    try:
        root = ET.fromstring(raw)
    except Exception:
        return raw, []
    removed_ids: list[bytes] = []
    removed = []
    for rel in list(root):
        if _xml_local(rel.tag) != "Relationship":
            continue
        if (rel.get("TargetMode") or "").strip().lower() == "external":
            rid = rel.get("Id") or ""
            if rid:
                removed_ids.append(rid.encode("utf-8"))
            removed.append(rel)
    if not removed:
        return raw, []
    for rel in removed:
        root.remove(rel)
    # 尽量保留原始默认命名空间，避免输出前缀变 ns0:
    ns = ""
    if isinstance(root.tag, str) and root.tag.startswith("{"):
        ns = root.tag[1:].split("}", 1)[0]
    if ns:
        try:
            ET.register_namespace("", ns)
        except Exception:
            pass
    try:
        out = ET.tostring(root, encoding="utf-8", xml_declaration=True)
    except Exception:
        return raw, []
    return out, removed_ids


def _clear_dangerous_fields(raw: bytes) -> tuple[bytes, int]:
    """清空含远程抓取/链接指令的 `w:instrText` 节点（跨节点拆分的域也能识别）。

    覆盖 INCLUDEPICTURE / INCLUDETEXT / IMPORT / LINK / DDE / DDEAUTO；一条域指令
    常被 Word 拆到多个 `<w:instrText>` 里，所以按 `fldChar` begin/separate/end 聚合
    整段指令后再判。字段结果（separate 之后）不动。
    """
    tokens = list(_FLD_TOKEN_RE.finditer(raw))
    if not tokens:
        return raw, 0
    # 每个字段：{"nodes": [(start, end, inner)], "checked": bool}
    stack: list[dict] = []
    pending_standalone: list[tuple[int, int, bytes]] = []
    field_hits = [0]
    clear_spans: list[tuple[int, int]] = []

    def _finalize(field: dict, count_marker: list[int] | None = None):
        if field.get("checked"):
            return
        field["checked"] = True
        nodes = field["nodes"]
        if not nodes:
            return
        joined = b" ".join(n[2] for n in nodes).upper()
        if not _DANGEROUS_FIELD_RE.search(joined):
            return
        for n in nodes:
            clear_spans.append((n[0], n[1]))
        if count_marker is not None:
            count_marker[0] += 1

    def _flush_standalone():
        if pending_standalone:
            _finalize({"nodes": list(pending_standalone), "checked": False}, field_hits)
            pending_standalone.clear()

    for m in tokens:
        block = m.group(0)
        if block.lstrip().lower().startswith(b"<w:fldchar"):
            _flush_standalone()
            ft = _FLDTYPE_RE.search(block)
            kind = ft.group(2).lower() if ft else b""
            if kind == b"begin":
                if stack:
                    _finalize(stack[-1])
                stack.append({"nodes": [], "checked": False})
            elif kind == b"separate":
                if stack:
                    _finalize(stack[-1])
            elif kind == b"end":
                if stack:
                    _finalize(stack[-1])
                    stack.pop()
            continue
        if not block.lstrip().lower().startswith(b"<w:instrtext"):
            continue
        im = _INSTR_INNER_RE.match(block)
        if not im:
            continue
        inner = re.sub(rb"<[^>]+>", b"", im.group(1))
        node = (m.start(), m.end(), inner)
        if stack:
            stack[-1]["nodes"].append(node)
        else:
            pending_standalone.append(node)

    _flush_standalone()
    for f in stack:
        _finalize(f, field_hits)
    if not clear_spans:
        return raw, 0
    # 逆序替换，保留首标签（含属性）但清空内容
    out = bytearray(raw)
    for start, end in sorted(clear_spans, reverse=True):
        block = raw[start:end]
        om = _INSTR_OPEN_RE.match(block)
        head = om.group(0) if om else b"<w:instrText>"
        replacement = head + b"</w:instrText>"
        out[start:end] = replacement
    return bytes(out), field_hits[0]


def _strip_zip_external_refs(src: str, ext: str = ".docx") -> tuple[str, int]:
    """剥离 OOXML（.docx / .xlsx / .pptx）副本里的外部引用，返回 `(新路径, 剥离条数)`。

    为什么必须做（2026-10-25 真机验证实测）：Office 打开文档时会去抓
    `TargetMode="External"` 的链接图片/外部工作簿（诱捕服务实测 Word 抓 2 次、WPS 1 次、
    LibreOffice 1 次，**开沙箱照样抓**）—— 既是隐私泄露，也是访问内网的入口。

    2026-12 审计 M-2 加固：
      · rels 用 XML 解析（单引号 / 非自闭合标签 / 根 `_rels/.rels` 全覆盖）；
      · 引用 Id 的属性剥离不区分引号；
      · 域指令按字段聚合（跨多个 `<w:instrText>` 的 INCLUDEPICTURE/LINK/DDE 等）；
      · .xlsx 额外删除 `xl/externalLinks/` 部件。
    没有可剥的东西时原样返回原路径（不产生临时文件）。
    """
    import zipfile  # noqa: PLC0415

    stripped = 0
    changed: dict[str, bytes] = {}
    external_ids: dict[str, set[bytes]] = {}
    drop_parts: set[str] = set()
    if ext == ".xlsx":
        drop_parts = {n for n in []}  # 占位，实际在读取 namelist 后填充

    with zipfile.ZipFile(src) as zin:
        names = zin.namelist()
        if ext == ".xlsx":
            drop_parts = {n for n in names if n.startswith("xl/externalLinks/")}
        for name in names:
            if not name.endswith(".rels"):
                continue
            raw = zin.read(name)
            body, hit_ids = _strip_rels_part(raw)
            if not hit_ids:
                continue
            changed[name] = body
            stripped += len(hit_ids)
            part = _rels_part_name(name)
            if part:
                external_ids.setdefault(part, set()).update(hit_ids)

        # 部件里删属性 + 清危险域指令
        targets = set(external_ids)
        if ext == ".docx":
            targets.update(n for n in names
                           if n.startswith("word/") and n.endswith(".xml"))
        for name in sorted(targets):
            if name not in names or name in drop_parts:
                continue
            raw = changed.get(name) or zin.read(name)
            out = raw
            for rid in external_ids.get(name, ()):
                if ext == ".xlsx":
                    # `<externalReference r:id="rIdN"/>` 缺了 r:id 是非法 OOXML（Excel 会提示修复），
                    # 整个元素一起删。
                    out = re.sub(
                        rb"<(?:\w+:)?externalReference\b[^>]*?\b[\w.-]+:id\s*=\s*([\"'])"
                        + re.escape(rid) + rb"\1[^>]*?/>",
                        b"", out, flags=re.I)
                pat = re.compile(
                    rb'\s[\w.-]+:(?:link|embed|id)\s*=\s*(["\'])'
                    + re.escape(rid) + rb"\1")
                out = pat.sub(b"", out)
            instr_hits = 0
            if ext == ".docx":
                out, instr_hits = _clear_dangerous_fields(out)
            stripped += instr_hits
            if out != raw:
                changed[name] = out

    if not changed and not drop_parts:
        return src, 0
    import tempfile  # noqa: PLC0415
    suffix = ext if ext in (".docx", ".xlsx", ".pptx") else ".docx"
    fd, out_path = tempfile.mkstemp(suffix=suffix, prefix="_hn_noref_")
    os.close(fd)
    try:
        with zipfile.ZipFile(src) as zin, zipfile.ZipFile(out_path, "w") as zout:
            for item in zin.infolist():
                if item.filename in drop_parts:
                    continue
                data = changed.get(item.filename)
                if data is None:
                    data = zin.read(item.filename)
                zi = zipfile.ZipInfo(item.filename, date_time=item.date_time)
                zi.compress_type = item.compress_type
                zi.external_attr = item.external_attr
                zout.writestr(zi, data)
    except Exception:
        try:
            os.remove(out_path)
        except OSError:
            pass
        raise
    return out_path, stripped


def _strip_docx_external_refs(src: str) -> tuple[str, int]:
    """兼容入口：只处理 .docx（内部走 `_strip_zip_external_refs`）。"""
    return _strip_zip_external_refs(src, ".docx")


_RFONTS_ELEM_RE = re.compile(rb"<w:rFonts\b[^>]*/?>", re.I)
_RFONTS_NAME_ATTR_RE = re.compile(
    rb'\b(w:ascii|w:hAnsi|w:eastAsia|w:cs)\s*=\s*"([^"]*)"', re.I)


def _repair_docx_font_names(src: str) -> tuple[str, int]:
    """把 .docx 副本里「字体名被写成列表」的引用修成单个族名，返回 `(新路径, 修了几处)`。

    为什么必须做（2026-11-25 现场 eaf27bdc….docx）：那份 docx 的 `word/document.xml` 里
    115 处 `w:eastAsia="黑体;黑体"`。Word 把整串当成**一个**字体名去匹配，永远匹配不上，
    于是静默回落默认字体 —— 本机实测转出来的 PDF 里只剩 `SimSun`（整篇宋体）。装「黑体」
    也救不了，因为文件里写的不是「黑体」。讽刺的是 `word/fontTable.xml` 里登记的是正常单名。

    做法：只改**临时副本**，源文件一个字节都不动。逐个 `<w:rFonts>` 元素，把它四个
    字体名属性（ascii/hAnsi/eastAsia/cs）里含 `;` / `；` 的值拆开取**第一个**族名
    （`黑体;黑体` → `黑体`，`宋体；黑体` → `宋体`，与原书写意图一致）。
    没有可修的就原样返回 `src`、计数 0（不产生临时文件）。
    只认 .docx（OOXML = zip）；.doc 是复合二进制，改不动，调用方记日志说明限制。
    """
    import zipfile  # noqa: PLC0415

    try:
        from font_check import is_broken_family_name, primary_family_name  # noqa: PLC0415
    except Exception:  # noqa: BLE001 —— 修不了就按原文件转，绝不能拦住打印
        return src, 0

    fixed = 0
    changed: dict[str, bytes] = {}

    def _fix_attr(m: re.Match) -> bytes:
        nonlocal fixed
        attr, raw_val = m.group(1), m.group(2)
        val = raw_val.decode("utf-8", "replace")
        if not is_broken_family_name(val):
            return m.group(0)
        first = primary_family_name(val)
        if not first:
            return m.group(0)
        fixed += 1
        return attr + b'="' + first.encode("utf-8") + b'"'

    def _fix_elem(m: re.Match) -> bytes:
        elem = m.group(0)
        out = _RFONTS_NAME_ATTR_RE.sub(_fix_attr, elem)
        return out

    try:
        with zipfile.ZipFile(src) as zin:
            for name in zin.namelist():
                if not (name.startswith("word/") and name.endswith(".xml")):
                    continue
                raw = zin.read(name)
                # 快筛：正文/样式里没有分隔符就不用动这个部件
                if b";" not in raw and "\uff1b".encode("utf-8") not in raw:
                    continue
                out = _RFONTS_ELEM_RE.sub(_fix_elem, raw)
                if out != raw:
                    changed[name] = out
    except (zipfile.BadZipFile, OSError) as e:
        logger.warning(f"修字体名失败，按原文件转换: {e} ({os.path.basename(src)})")
        return src, 0

    if not changed:
        return src, 0

    fd, out_path = tempfile.mkstemp(suffix=".docx", prefix="_hn_fontfix_")
    os.close(fd)
    try:
        with zipfile.ZipFile(src) as zin, zipfile.ZipFile(out_path, "w") as zout:
            for item in zin.infolist():
                data = changed.get(item.filename)
                if data is None:
                    data = zin.read(item.filename)
                zi = zipfile.ZipInfo(item.filename, date_time=item.date_time)
                zi.compress_type = item.compress_type
                zi.external_attr = item.external_attr
                zout.writestr(zi, data)
    except Exception:
        try:
            os.remove(out_path)
        except OSError:
            pass
        raise
    return out_path, fixed


def _prepare_office_src(file_path: str) -> tuple[str, str]:
    """转换前把「要交给引擎的路径」和「需要事后清理的临时副本」算出来。

    返回 `(src, temp_to_clean)`；没有净化/修复动作时 `temp_to_clean == ""`（原样用原文件）。
    两步都只在临时副本上做（源文件永不被改）：
      ① 剥掉指向外部的图片/域引用（S2-03 加固，防打印时外联）；
      ② 把写成列表的字体名修成单名（2026-11-25，否则 Word 静默回落默认字体）。
    """
    ext = ext_of(file_path)
    if ext not in (".docx", ".xlsx"):
        if ext in (".doc", ".wps", ".xls", ".et"):
            logger.warning(f"老格式 {ext} 是复合二进制，无法剥离文档内的外部引用或修正字体名；"
                           "如需彻底隔离/正确字体，请把文档另存为 .docx/.xlsx 再打印")
        return file_path, ""

    src, temp = file_path, ""
    # ① 外部引用
    try:
        _stripped, n = _strip_zip_external_refs(src, ext)
    except Exception as e:  # noqa: BLE001 —— 净化是加固，失败不该拦住打印
        logger.warning(f"剥离 Office 外部引用失败，按原文件转换（风险已记录）: {e}")
        _stripped, n = src, 0
    if _stripped != src:
        logger.info(f"已剥离 {n} 处 Office 外部引用（转换过程不访问外网）"
                    f" ({os.path.basename(file_path)})")
        src, temp = _stripped, _stripped

    if ext == ".xlsx":
        # .xlsx 不参与 docx 的字体名修复（只修 `w:rFonts`），到此为止
        return src, temp

    # ② 写坏的字体名（`黑体;黑体`）—— 在①的副本上继续修，中间副本用完就删
    try:
        _fixed_path, nfix = _repair_docx_font_names(src)
    except Exception as e:  # noqa: BLE001
        logger.warning(f"修正 docx 里的字体名失败，按当前文件转换: {e}")
        return src, temp
    if _fixed_path != src:
        logger.info(f"已修正 {nfix} 处写成列表的字体名（如 黑体;黑体 → 黑体），"
                    f"转换按正常字体渲染 ({os.path.basename(file_path)})")
        if temp:
            try:
                os.remove(temp)
            except OSError:
                pass
        src, temp = _fixed_path, _fixed_path
    return src, temp


def _sanitize_office_refs(func):
    """入口装饰器：先净化（docx 外部引用），再交给引擎链；用完清理临时副本。

    放在装饰器里而不是改函数体：`tests/verify_office_automation_security.py` 会静态取
    `_convert_office_to_pdf` 的函数体核对「云端分支必须走 LibreOffice」，函数体保持不动最安全。
    """
    import functools  # noqa: PLC0415

    @functools.wraps(func)
    def wrapper(file_path: str, output_pdf: str, *args, **kwargs):
        src, temp = _prepare_office_src(file_path)
        try:
            return func(src, output_pdf, *args, **kwargs)
        finally:
            if temp:
                try:
                    os.remove(temp)
                except OSError:
                    pass

    return wrapper


def _call_office_com(fn, file_path: str, output_pdf: str, from_cloud: bool):
    """以两参数调用 COM 引擎，并用 contextvar 传递云端来源（兼容所有两参数测试桩）。"""
    with office_source_scope(from_cloud):
        return fn(file_path, output_pdf)


@_sanitize_office_refs
def _convert_office_to_pdf(file_path: str, output_pdf: str,
                           from_cloud: bool = False,
                           allow_cloud_com: bool = False,
                           print_options=None,
                           ppt_options=None) -> None:
    """
    Office 文档 → PDF（多引擎智能降级）。

    Word 文档 (.doc/.docx):
      .docx 按最后编辑者决定首选引擎（WPS 编辑 → WPS 优先，Word/未知 → Word 优先）：
      WPS 的特殊布局（公式/文本框/域等）用 Word 引擎渲染会错位，必须用 WPS 自身引擎；
      首选引擎不可用时依次降级。
      1. 首选引擎（Word 或 WPS COM）
      2. 另一 COM 引擎
      3. LibreOffice 无头模式 → 兜底
    .doc（老格式，无 XML 元数据）: 也按作者程序决定首选引擎 —— 扫 UTF-16LE 字节找
      `WpsCustomData` / `WPS Office`（WPS 私有痕迹）vs `Microsoft Office Word` / `MSWordDoc`
      （见 `_read_doc_last_editor`）；看不出来才回落到 Word → WPS → LibreOffice。
      2026-11-25 现场：WPS 生成的 `.doc` 页码是页脚里的文本框，Word 渲染会把「12」输出成「1」。
    .wps（WPS Office 老格式，OLE 复合文档）:
      只有 WPS 自己能正确渲染（Word 不支持该格式）。固定 WPS COM 优先；WPS 不可用/失败时
      才降级 LibreOffice（它能读 .wps，但版式可能走样）。
    .rtf（通用富文本）:
      本地按作者程序走 Word → WPS → LibreOffice；云端来源照旧强制 LibreOffice。

    表格 (.xls/.xlsx)（2026-11-02；2026-11-03 起支持显式 print_options）:
      → 默认交给 Excel/WPS **自己排版**（`xlsx_printer.export_to_pdf`：Excel → WPS 表格 →
        LibreOffice），默认只导出**活动工作表**（Excel 打印对话框默认范围）。
      → 显式传 `print_options` 时（GUI 打印选项面板），改用面板版式：纸张/方向/页边距/
        页眉页脚/居中/缩放/打印区域写进**临时副本**的 PageSetup，源文件不动；选项进缓存键。
      → 例外：云端来源的顾客文件（from_cloud 且未放行）仍走 LibreOffice，见上
        （LibreOffice 不认这些设置，日志里会明写未生效）。

    演示文稿 (.ppt/.pptx)（2026-12 起支持打印板式与讲义）:
      → PowerPoint → WPS 演示 → LibreOffice 兜底（`ppt_printer.export_to_pdf`）。
        默认每页一张幻灯片；显式 `ppt_options` 时按面板版式导出讲义（每页 1/2/3/4/6/9 张、
        水平/垂直顺序、加框）/ 备注页 / 大纲 / 打印隐藏页。按作者程序选首选引擎；
        云端顾客文件仍强制 LibreOffice（只支持整页幻灯片）。

    Args:
        from_cloud: **来源标记（S1-04）**。True = 文件来自云端（顾客上传，内容不可信）
            ⇒ 跳过 Word/WPS COM，**强制 LibreOffice**（无 VBA 执行路径）；
            False（默认）= 用户本地文件 ⇒ 保持原三引擎降级链，行为零变化。
            ⚠ **默认值必须是 False**：把本地文件也赶去 LibreOffice 会让「门店装没装
            LibreOffice」从"只影响兜底"变成"直接影响首选渲染"，那是回归。
        allow_cloud_com: **「文件由管理员上传」隐式规则的放行位**（2026-10-28 口径）。
            只看上传者（`uploader_is_admin`）—— 订单类型 `is_admin_print` 是可变结算位，
            不再参与判定。判定本体在 `printer_config.cloud_word_com_allowed()`，
            本函数只消费结论。
            为 True 时云端 .doc/.docx 走与本地文件相同的 COM 降级链（仍带
            AutomationSecurity=3 / DisplayAlerts=0 / UpdateLinksAtOpen=False 硬化）。
            ⚠ **默认值必须是 False**：默认仍强制 LibreOffice，不给顾客文件任何 COM 机会。
        print_options: 表格专用的页面设置字典（见 `xlsx_printer` 模块 docstring）。
            None（默认）⇒ 旧行为逐字节一致；非 None ⇒ 只在表格临时副本上应用并进缓存键。
            非表格格式忽略此参数。
        ppt_options: 演示文稿专用的版式字典（见 `ppt_printer` 模块 docstring）。
            None（默认）⇒ 每页一张幻灯片；非 None ⇒ 按面板版式导出并进缓存键。
            非演示文稿格式忽略此参数。
    """
    ext = ext_of(file_path)

    # ── 表格（.xls/.xlsx）：交给 Excel/WPS 自己排版（默认），显式 print_options 时按面板版式 ──
    # 默认路径 Excel 的「调整所有列到一页 / 0.5cm 边距 / 水平居中 / 打印区域」只有它自己能
    # 正确解释，本工具不自行改写；用户显式给了 print_options 才在临时副本上写 PageSetup。
    # 云端来源的顾客文件仍强制 LibreOffice（S1-04：绝不给 COM 宏/外链执行机会），
    # 那是本次改动前就有的行为，走本函数末尾的 LibreOffice 分支。
    if print_options and ext in (".xls", ".xlsx", ".et") and from_cloud and not allow_cloud_com:
        logger.warning(
            "云端来源的表格强制走 LibreOffice，print_options 设置未生效"
            "（LibreOffice 不认页边距/缩放/打印范围设置）"
            f" ({os.path.basename(file_path)})")
    if ext in (".xls", ".xlsx", ".et") and not (from_cloud and not allow_cloud_com):
        # 按「谁做的这份表」选引擎（2026-12-01）：WPS 生成的表格在 Excel 里会把 WPS 私有
        # 公式重算成 `#NAME?`（反过来 Excel 的动态数组/表格对象在 WPS 里也会掉）。判据与
        # Word 那条完全同源（`_read_office_last_editor`）；认不出/`.xls` ⇒ 空串 = 旧链不变。
        _xlsx_prefer = ""
        try:
            _editor = _read_office_last_editor(file_path)
            if _editor in ("wps", "excel"):
                _xlsx_prefer = _editor
                _label = "WPS 表格" if _editor == "wps" else "Microsoft Excel"
                logger.info(
                    f"表格引擎选择：来源={_label} ⇒ 优先 {_label}"
                    f"（回退链 {'wps→libreoffice' if _editor == 'excel' else 'excel→libreoffice'}）"
                    f" ({os.path.basename(file_path)})")
        except Exception as _e:  # noqa: BLE001 —— 认不出来就走旧链，绝不因此转不了
            logger.debug(f"表格来源识别失败（按旧引擎链）: {_e}")
        _convert_xlsx_to_pdf(file_path, output_pdf, from_cloud=from_cloud,
                             allow_cloud_com=allow_cloud_com,
                             print_options=print_options,
                             prefer_engine=_xlsx_prefer)
        return

    # ── 演示文稿（.ppt/.pptx）：PowerPoint / WPS 演示原生导出（默认每页一张幻灯片）──
    # 2026-12：支持打印板式与讲义（每页张数/顺序/加框/隐藏页/备注页/大纲）。
    # 云端顾客文件由 ppt_printer 强制 LibreOffice（只支持整页幻灯片）；管理员上传的
    # 放行位沿用同一 allow_cloud_com。首选引擎按「谁做的这份演示文稿」挪到链首。
    if ext in (".ppt", ".pptx"):
        _ppt_prefer = ""
        try:
            _editor = _read_office_last_editor(file_path)
            if _editor in ("wps", "powerpoint"):
                _ppt_prefer = _editor
                _label = "WPS 演示" if _editor == "wps" else "Microsoft PowerPoint"
                logger.info(
                    f"演示文稿引擎选择：来源={_label} ⇒ 优先 {_label}"
                    f" ({os.path.basename(file_path)})")
        except Exception as _e:  # noqa: BLE001 —— 认不出来就走旧链，绝不因此转不了
            logger.debug(f"演示文稿来源识别失败（按默认引擎链）: {_e}")
        _convert_ppt_to_pdf(file_path, output_pdf, from_cloud=from_cloud,
                            allow_cloud_com=allow_cloud_com,
                            ppt_options=ppt_options, prefer_engine=_ppt_prefer)
        return

    # ── 云端来源的 Office 文档：默认绝不交给 Word/WPS（S1-04）──
    # LibreOffice 无头转换不执行 VBA（也不跑 AutoOpen/Document_Open 宏），是这条链上
    # 唯一"内容不可信也敢打开"的引擎。装没装 LibreOffice 在这里变成硬前提，见下方报错。
    # ⚠ 唯一例外（2026-10-28 口径：只看上传者）：该文件由**管理员上传**时，调用方会传
    #   allow_cloud_com=True —— 那时走下面的 COM 降级链（仍带宏/弹窗/外链硬化）。
    #   顾客上传的内容永远拿不到这个放行位。
    if from_cloud and ext in COM_OFFICE_EXTS and not allow_cloud_com:
        if not _find_libreoffice():
            raise RuntimeError(
                "云端来源的 Office 文档（.doc/.docx/.wps/.rtf）强制用 LibreOffice 转换（不执行宏），"
                "但本机未安装 / 未找到 LibreOffice。\n"
                "请安装 LibreOffice 后再打印云端 Word 文档。\n"
                "下载地址: https://www.libreoffice.org/download/"
            )
        logger.info(
            f"引擎选择: LibreOffice（云端来源强制，跳过 Word/WPS COM 以杜绝宏执行）"
            f" ({os.path.basename(file_path)})")
        _convert_office_via_libreoffice(file_path, output_pdf)
        return

    # 云端来源 + 隐式放行（管理员上传）：显式记一条 WARNING，事后能从日志分辨
    # 「这份文件为什么没走 LibreOffice」，也让安全口径（谁在什么情况下放开的）可追溯。
    if from_cloud and ext in COM_OFFICE_EXTS and allow_cloud_com:
        logger.warning(
            "引擎策略：云端 Word 文档按「管理员上传」隐式规则允许 Word/WPS COM"
            f"（COM 已硬化：禁用宏/弹窗/外链更新）: {os.path.basename(file_path)}")

    # Word 文档：多引擎降级
    if ext in COM_OFFICE_EXTS:
        # 优先用「生成/最后编辑它」的引擎渲染：docx 的 WPS 特殊布局、.doc 的页脚文本框页码
        # 都会被 Word 渲染错（2026-11-25 现场：WPS 生成的 .doc 页码 12/13 → Word 只出 1）。
        if ext == ".wps":
            # .wps 只有 WPS 能正确打开：跳过 Word（它不认 .wps），失败后直接 LibreOffice
            preferred = "wps"
            engines_order = ["wps"]
        else:
            preferred = "word"
            try:
                if _read_office_last_editor(file_path) == "wps":
                    preferred = "wps"
            except Exception:
                preferred = "word"

            engines_order = [preferred] + [e for e in ("word", "wps") if e != preferred]
        for eng in engines_order:
            if eng == "word" and _detect_word():
                try:
                    logger.info(f"引擎选择: Microsoft Word COM ({os.path.basename(file_path)})")
                    _call_office_com(_convert_via_word_com, file_path, output_pdf,
                                     from_cloud)
                    if _pdf_product_ok(output_pdf):
                        return
                    # COM「静默成功」：没抛异常但产物是空的/不是 PDF ⇒ 丢掉残次品继续降级
                    logger.warning(
                        "Microsoft Word 报告成功但产物无效（空 / 非 PDF），降级到下一引擎")
                    _discard_invalid_pdf(output_pdf)
                except Exception as e:
                    logger.warning(f"Microsoft Word 转换失败，降级到下一引擎: {e}")
            elif eng == "wps" and _detect_wps():
                try:
                    logger.info(f"引擎选择: WPS Office COM ({os.path.basename(file_path)})")
                    _call_office_com(_convert_via_wps_com, file_path, output_pdf,
                                     from_cloud)
                    if _pdf_product_ok(output_pdf):
                        return
                    logger.warning(
                        "WPS Office 报告成功但产物无效（空 / 非 PDF），降级到下一引擎")
                    _discard_invalid_pdf(output_pdf)
                except Exception as e:
                    logger.warning(f"WPS Office 转换失败，降级到下一引擎: {e}")

        # ── 引擎 3: LibreOffice ──
        logger.info(f"引擎选择: LibreOffice (降级) ({os.path.basename(file_path)})")

    # 其他 Office 格式 / Word 文档最终降级
    _convert_office_via_libreoffice(file_path, output_pdf)


def _convert_office_via_libreoffice(file_path: str, output_pdf: str) -> None:
    """
    Office 文档 → PDF（LibreOffice 无头模式）。
    支持 .doc / .docx / .wps / .xls / .xlsx / .ppt / .pptx
    """
    libreoffice = _find_libreoffice()
    if not libreoffice:
        raise RuntimeError(
            "未找到 LibreOffice。请安装 LibreOffice 来转换 Office 文档。\n"
            "下载地址: https://www.libreoffice.org/download/"
        )

    abs_input = os.path.abspath(file_path)

    # P1-5: 每次调用使用独立输出子目录（唯一），避免并发转换同名 basename 互相覆盖
    work_dir = tempfile.mkdtemp(prefix="hn_lo_")

    # P2-5: 超时随文件大小放大（60s 起步，5s/MB，上限 600s）
    file_size_mb = os.path.getsize(abs_input) / (1024 * 1024)
    lo_timeout = min(max(60, int(file_size_mb * 5)), 600)

    cmd = [
        libreoffice,
        "--headless",
        "--convert-to", "pdf",
        "--outdir", work_dir,
        abs_input,
    ]

    logger.info(f"执行 LibreOffice 转换: {' '.join(cmd)} (超时 {lo_timeout}s)")

    try:
        try:
            result = subprocess.run(
                cmd,
                capture_output=True,
                text=True,
                timeout=lo_timeout,
            )
        except subprocess.TimeoutExpired:
            raise RuntimeError(f"LibreOffice 转换超时（{lo_timeout} 秒）")
        except FileNotFoundError:
            raise RuntimeError(f"LibreOffice 可执行文件未找到: {libreoffice}")

        if result.returncode != 0:
            raise RuntimeError(f"LibreOffice 转换失败 (rc={result.returncode}): {result.stderr}")

        # LibreOffice 输出的 PDF 文件名 = 原始文件名（改扩展名 .pdf）
        base_name = os.path.splitext(os.path.basename(file_path))[0]
        generated_pdf = os.path.join(work_dir, base_name + ".pdf")

        if not os.path.isfile(generated_pdf):
            raise RuntimeError(f"LibreOffice 未生成预期的 PDF: {generated_pdf}")

        # 如果输出路径与生成路径不同，移动/重命名
        if os.path.abspath(generated_pdf) != os.path.abspath(output_pdf):
            if os.path.exists(output_pdf):
                os.remove(output_pdf)
            shutil.move(generated_pdf, output_pdf)

        logger.info(f"LibreOffice → PDF 完成: {output_pdf}")
    finally:
        # P1-5: 无论成功失败都清理本次独立输出目录
        shutil.rmtree(work_dir, ignore_errors=True)


# ============================================================
# 字体工具
# ============================================================

_chinese_font_registered = False
_chinese_font_name = "Helvetica"


def _register_chinese_font() -> None:
    """注册系统中可用的中文字体到 reportlab。"""
    global _chinese_font_registered, _chinese_font_name
    if _chinese_font_registered:
        return

    from reportlab.pdfbase import pdfmetrics
    from reportlab.pdfbase.ttfonts import TTFont

    system = platform.system()

    # 字体候选列表：(字体名, 路径列表)
    candidates: list[tuple[str, list[str]]] = []
    if system == "Windows":
        candidates = [
            ("Microsoft YaHei", [
                os.path.expandvars(r"%SystemRoot%\Fonts\msyh.ttc"),
                os.path.expandvars(r"%SystemRoot%\Fonts\msyh.ttf"),
            ]),
            ("SimSun", [
                os.path.expandvars(r"%SystemRoot%\Fonts\simsun.ttc"),
                os.path.expandvars(r"%SystemRoot%\Fonts\simsun.ttf"),
            ]),
            ("SimHei", [
                os.path.expandvars(r"%SystemRoot%\Fonts\simhei.ttf"),
            ]),
        ]
    elif system == "Darwin":
        candidates = [
            ("PingFang SC", [
                "/System/Library/Fonts/PingFang.ttc",
                "/System/Library/Fonts/Supplemental/Arial Unicode.ttf",
            ]),
        ]
    else:
        candidates = [
            ("Noto Sans CJK SC", [
                "/usr/share/fonts/opentype/noto/NotoSansCJK-Regular.ttc",
                "/usr/share/fonts/noto-cjk/NotoSansCJK-Regular.ttc",
            ]),
            ("WenQuanYi Micro Hei", [
                "/usr/share/fonts/wenquanyi/wqy-microhei/wqy-microhei.ttc",
            ]),
            ("Droid Sans Fallback", [
                "/usr/share/fonts/droid/DroidSansFallbackFull.ttf",
            ]),
        ]

    for font_name, paths in candidates:
        for path in paths:
            if os.path.isfile(path):
                try:
                    pdfmetrics.registerFont(TTFont(font_name, path))
                    _chinese_font_name = font_name
                    _chinese_font_registered = True
                    logger.info(f"已注册中文字体: {font_name} ({path})")
                    return
                except Exception as e:
                    logger.warning(f"注册字体失败 {font_name} ({path}): {e}")
                    continue

    # 回退
    logger.warning("未找到任何可用中文字体，将使用 Helvetica（中文可能无法正常显示）")
    _chinese_font_registered = True


def _get_chinese_font_name() -> str:
    return _chinese_font_name


def _sanitize_non_ascii(text: str) -> str:
    """无中文字体（Helvetica 回退）时，将非 ASCII 字符替换为 '□'。

    避免 reportlab drawString/Paragraph 对 Helvetica(WinAnsi) 写中文时抛 UnicodeEncodeError；
    已注册中文字体时原样返回。
    """
    if _chinese_font_name != "Helvetica":
        return text
    try:
        text.encode("latin-1")
        return text
    except UnicodeEncodeError:
        return "".join(ch if ord(ch) < 128 else "□" for ch in text)


def _wrap_text_line(text: str, font_name: str, font_size: int, max_width: float,
                    canvas_obj) -> list[str]:
    """将单行文本按宽度自动换行，返回分行列表。

    先按最长 120 字符切块处理：每次 stringWidth 测宽不超过 120 字符，
    避免超长单词（如 URL）逐字符累加测宽导致 O(n²) 卡死；
    块内仍按原逻辑逐字符断行，`current` 跨块延续，正常断词不受影响。
    """
    result: list[str] = []
    current = ""
    MAX_CHUNK = 120  # 单次测宽的最大字符数（超长词硬截断上限）

    for chunk_start in range(0, len(text), MAX_CHUNK):
        chunk = text[chunk_start:chunk_start + MAX_CHUNK]
        # 快速路径：无未完成行且整块宽度不超限 → 直接成行（避免逐字符测宽）
        if not current and canvas_obj.stringWidth(chunk, font_name, font_size) <= max_width:
            result.append(chunk)
            continue
        for ch in chunk:
            test = current + ch
            w = canvas_obj.stringWidth(test, font_name, font_size)
            if w > max_width and current:
                result.append(current)
                current = ch
            else:
                current = test
        # 安全兜底：即使 stringWidth 异常返回 0，current 也不会无限增长
        if len(current) >= MAX_CHUNK:
            result.append(current)
            current = ""

    if current:
        result.append(current)
    return result if result else [""]


# ============================================================
# UniversalConverter
# ============================================================

class UniversalConverter:
    """
    通用文件转 PDF 转换器。
    根据文件扩展名自动选择转换策略。
    """

    # 扩展名 → 转换函数 映射
    CONVERSION_MAP: dict[str, Callable[[str, str], None]] = {}

    def __init__(self) -> None:
        self._init_conversion_map()

    def _init_conversion_map(self) -> None:
        """初始化扩展名→转换函数映射。"""
        cm = self.CONVERSION_MAP
        # TXT / 文本类
        cm[".txt"] = _convert_txt_to_pdf
        cm[".csv"] = _convert_csv_to_pdf
        # 图片类（TIFF 多帧每帧一页）
        for ext in (".jpg", ".jpeg", ".png", ".bmp", ".gif", ".webp", ".tif", ".tiff"):
            cm[ext] = _convert_image_to_pdf
        # Office 文档
        for ext in (".doc", ".docx", ".wps", ".rtf", ".xls", ".xlsx", ".et", ".ppt", ".pptx"):
            cm[ext] = _convert_office_to_pdf
        # Markdown（HTML 支持按 D-2 **永久删除**：`.html/.htm` 不再注册；
        # `_convert_html_to_pdf` 保留，仅供 Markdown 内部调用）
        cm[".md"] = _convert_markdown_to_pdf

    def convert(self, file_path: str, output_pdf: str | None = None,
                image_orientation: str = "auto", from_cloud: bool = False,
                allow_cloud_com: bool = False, print_options=None,
                md_engine: str = "auto", ppt_options=None) -> str:
        """
        将文件转换为 PDF。

        Args:
            file_path: 源文件路径（含扩展名）
            output_pdf: 输出 PDF 路径；若为 None 则自动生成临时文件
            image_orientation: 图片方向（'auto' | 'landscape' | 'portrait'），
                仅图片类生效；其余文件类型忽略。
            from_cloud: **文件来源（S1-04）**。True = 云端下载来的文件（顾客控制内容）
                ⇒ Office 文档强制走 LibreOffice（无宏执行），绝不交给 Word/WPS COM。
                **默认 False = 本地文件语义**，三引擎降级链与之前完全一致。
                云端调用点：`cloud_client.py` 页数分析、`gui.ConvertWorker`（云端任务
                预转换）、`gui.PrintWorker`（job.task_id > 0 的兜底转换）。
            allow_cloud_com: 仅当该文件**由管理员上传**时置 True（2026-10-28 口径，见
                `_convert_office_to_pdf`）；默认 False = 云端 Word 仍强制 LibreOffice。
                **页数分析路径也传它**：分析用的引擎必须与打印一致，否则回报的页数
                可能小于实际排出来的（2026-10-28 前的"永远不传"让管理员文档的分析与
                打印各用一套引擎）。
            print_options: **表格专用**的页面设置字典（`xlsx_printer` 模块 docstring）。
                None（默认）⇒ 表格走旧行为（Excel 自己排版、旧缓存命中）；非 None ⇒ 表格
                按面板版式在临时副本上应用 PageSetup，并纳入 PDF 缓存键。非表格格式忽略。
            md_engine: **Markdown 专用**引擎（`MD_ENGINES`，Phase 0.3）。默认 `auto`
                = 改动前的老行为；非法值按 auto。非 Markdown 格式忽略。
            ppt_options: **演示文稿专用**的版式字典（`ppt_printer` 模块 docstring）。
                None（默认）⇒ 每页一张幻灯片；非 None ⇒ 按面板版式（讲义/备注/大纲/加框/
                隐藏页）在临时副本上导出，并纳入 PDF 缓存键。非演示文稿格式忽略。

        Returns:
            生成的 PDF 文件路径

        Raises:
            ValueError: 不支持的文件类型
            FileNotFoundError: 源文件不存在
            RuntimeError: 转换失败
        """
        if not os.path.isfile(file_path):
            raise FileNotFoundError(f"文件不存在: {file_path}")

        ext = ext_of(file_path)

        # print_options 只对表格有意义（docx 没有 PageSetup 语义）；其它格式一律按 None
        # 处理，避免把 xlsx 的选项顺手塞进 docx 转换链（也让沙箱分支不必关心它）。
        if ext not in (".xls", ".xlsx", ".et"):
            print_options = None
        # ppt_options 只对演示文稿有意义；其它格式一律按 None 处理。
        if ext not in (".ppt", ".pptx"):
            ppt_options = None

        # PDF 无需转换
        if ext == ".pdf":
            if output_pdf and os.path.abspath(file_path) != os.path.abspath(output_pdf):
                shutil.copy2(file_path, output_pdf)
                return output_pdf
            return file_path

        convert_func = self.CONVERSION_MAP.get(ext)
        if convert_func is None:
            raise ValueError(f"不支持的文件类型: {ext}  (文件: {file_path})")

        created_temp = False
        if output_pdf is None:
            fd, output_pdf = tempfile.mkstemp(suffix=".pdf", prefix="_conv_")
            os.close(fd)
            created_temp = True

        try:
            logger.info(f"开始转换: {os.path.basename(file_path)} ({ext}) → PDF"
                        + ("（云端来源：Office 强制 LibreOffice）"
                           if from_cloud and not allow_cloud_com else "")
                        + ("（云端来源：管理员上传放行 COM）"
                           if from_cloud and allow_cloud_com else ""))
            # 图片方向可配置：把 image_orientation 传给图片渲染函数（其余类型忽略）
            if convert_func is _convert_image_to_pdf:
                convert_func(file_path, output_pdf, image_orientation)
            elif convert_func is _convert_office_to_pdf:
                # print_options 只在**显式传入**时才进调用（None ⇒ 旧调用形态逐字不变，
                # 老调用方/旧缓存路径行为不变；静态接线判据也按这个形态核对）。
                def _call_office_convert():
                    if print_options is None and ppt_options is None:
                        convert_func(file_path, output_pdf, from_cloud=from_cloud,
                                     allow_cloud_com=allow_cloud_com)
                    elif ppt_options is not None:
                        convert_func(file_path, output_pdf, from_cloud=from_cloud,
                                     allow_cloud_com=allow_cloud_com,
                                     print_options=print_options,
                                     ppt_options=ppt_options)
                    else:
                        convert_func(file_path, output_pdf, from_cloud=from_cloud,
                                     allow_cloud_com=allow_cloud_com,
                                     print_options=print_options)

                # S2-03：本地 Office 文件优先在 Job Object 隔离 worker 里转换（默认关闭）。
                # 注意「失败闭环」：沙箱**跑起来后**失败/超时绝不回退进程内转换（恶意文档
                # 正是靠"卡死 → 回退"把风险带回主进程）；只有沙箱本身不可用才回退。
                if should_sandbox(file_path, from_cloud=from_cloud):
                    if print_options is not None:
                        # 沙箱 worker 是独立进程、只接 image_orientation，页面设置没有通道：
                        # 与其静默丢掉用户的面板设置，不如明说"未生效"（与 LibreOffice 兜底同口径）。
                        logger.warning(
                            "隔离转换沙箱不支持表格页面设置：print_options 设置未生效，"
                            f"本次 PDF 按文件自带版式导出 ({os.path.basename(file_path)})")
                    import office_sandbox  # noqa: PLC0415
                    _res = office_sandbox.run_office_conversion(
                        file_path, output_pdf, image_orientation=image_orientation)
                    if _res.status == "ok":
                        logger.info(f"引擎选择: 隔离沙箱 worker（Job Object）"
                                    f" ({os.path.basename(file_path)})")
                        return output_pdf
                    if _res.status == "unavailable":
                        logger.warning(f"转换沙箱不可用，回退进程内转换: {_res.error}")
                        _call_office_convert()
                    else:
                        raise RuntimeError(
                            f"隔离转换失败（{_res.status}）：{_res.error}。"
                            f"若该文档在其它机器能正常转换，请把日志里的 office_sandbox 行交给管理员。")
                else:
                    # S1-04：来源标记只影响 Office 转换引擎的选择（云端 → LibreOffice）
                    # 2026-10-26 方案 B：管理员自打单可按本机策略放行 COM（allow_cloud_com）
                    _call_office_convert()
            elif convert_func is _convert_markdown_to_pdf:
                # Phase 0.3：Markdown 引擎是可选项（缓存键里也带引擎，见 cloud_client）
                convert_func(file_path, output_pdf, md_engine)
            else:
                convert_func(file_path, output_pdf)

            # 口径与降级链内部**同一份实现**（_pdf_product_ok）：存在 + 非空 + %PDF 头
            if not _pdf_product_ok(output_pdf):
                raise RuntimeError(f"转换为 PDF 后产物无效（空 / 不存在 / 非 PDF）: {output_pdf}")

            return output_pdf
        except Exception:
            if created_temp and output_pdf and os.path.isfile(output_pdf):
                try:
                    os.remove(output_pdf)
                    logger.debug(f"已清理失败的临时 PDF: {output_pdf}")
                except OSError:
                    pass
            raise


# 模块级单例
_converter_instance: UniversalConverter | None = None


def get_converter() -> UniversalConverter:
    """获取 UniversalConverter 单例。"""
    global _converter_instance
    if _converter_instance is None:
        _converter_instance = UniversalConverter()
    return _converter_instance
