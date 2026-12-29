"""
paths.py — 用户数据目录统一管理（自更新配套）

所有用户数据（云端配置/主题/收支/离线订单库/日志）统一存 %APPDATA%\\HN打印工具\\，
与程序安装目录（C:\\Program Files\\h_n printer）完全解耦：
安装包覆盖/卸载程序目录不影响任何用户数据，自更新无需迁移配置。

首次从旧版（绿色版，数据散在程序目录）升级时，migrate_legacy_data() 自动复制到新目录
（幂等：目标已存在则跳过，源文件保留兜底不删除）。

pdf_cache 属于可重建缓存（丢了只是首次转换变慢），不做全量迁移，避免启动卡顿。
file_cache（添加文件的暂存副本，见 staging.py）同理不迁移：副本本身按引用随用随建。
"""

from __future__ import annotations

import logging
import os
import shutil

logger = logging.getLogger(__name__)

# 安装目录（Inno Setup 安装到 %ProgramFiles%\\h_n printer，英文名避免中文路径问题；
# 更新器/update.cmd 用 sys.executable 定位新 exe，此常量仅作文档/校验参考）
INSTALL_DIR = r"C:\Program Files\h_n printer"


def get_app_data_dir() -> str:
    """用户数据根目录：%APPDATA%\\HN打印工具（与既有 .client_id 同处）"""
    base = os.environ.get("APPDATA") or os.path.expanduser("~")
    d = os.path.join(base, "HN打印工具")
    os.makedirs(d, exist_ok=True)
    return d


def config_path() -> str:
    """云端配置（服务器地址/token/打印机/任务列表）"""
    return os.path.join(get_app_data_dir(), "print_config.json")


# 打印机档案独立存储的固定文件名（与 printer_config.PRINTER_PROFILES_FILENAME 必须一致；
# tests/verify_printer_profile_store.py ⑤ 钉住这一点，防止两处口径漂移）。
PRINTER_PROFILES_FILENAME = "printer_profiles.json"


def printer_profiles_path() -> str:
    """打印机档案（双面能力 / 手动双面实测参数）的独立存储文件。

    为什么独立成文件：printer_profiles 是**机器能力事实**（哪台打印队列支持自动双面、
    手动双面的页序参数），2026-10 现场事故中它被某次 print_config.json 的整体落盘
    静默清空（详见 printer_config.py 顶部说明）。正式运行时 PrinterConfig 按
    「调用方传入的 config 路径同目录 + 固定文件名」推导同一位置，**不直接调用本函数**
    —— 否则测试/沙箱传临时路径时会漏进真实 %APPDATA%（tests 的隔离就失效了）。
    本函数供诊断脚本 / 工具显式定位用。
    """
    return os.path.join(get_app_data_dir(), PRINTER_PROFILES_FILENAME)


def theme_settings_path() -> str:
    return os.path.join(get_app_data_dir(), "theme_settings.json")


def bindings_path() -> str:
    """收支清算「授权」绑定文件（openid → 成员）"""
    return os.path.join(get_app_data_dir(), "user_bindings.json")


def local_db_path() -> str:
    """离线订单 SQLite（OfflineSync 写入，收支清算「本地订单统计」读取）"""
    return os.path.join(get_app_data_dir(), "printer-local.db")


def finance_data_path() -> str:
    """收支清算本地数据 print_data.json（静态页面仍在程序目录/MEIPASS，数据与程序分离）"""
    return os.path.join(get_app_data_dir(), "print_data.json")


def logs_dir() -> str:
    d = os.path.join(get_app_data_dir(), "logs")
    os.makedirs(d, exist_ok=True)
    return d


def pdf_cache_dir() -> str:
    """PDF 转换缓存（可重建；旧版程序目录的缓存不迁移，按需重建）"""
    d = os.path.join(get_app_data_dir(), "pdf_cache")
    os.makedirs(d, exist_ok=True)
    return d


def file_cache_dir() -> str:
    """添加文件的「工作副本」暂存目录（staging.py 管理）。

    从压缩包直接拖出来的文件位于解压软件的临时目录，原文件随时可能消失；
    入列表前复制一份到这里，列表任务只使用副本（详见 staging.py）。
    刻意不用 %TEMP%：系统清理 %TEMP% 正是要规避的问题之一。"""
    d = os.path.join(get_app_data_dir(), "file_cache")
    os.makedirs(d, exist_ok=True)
    return d


def duplex_stack_dir() -> str:
    """手动双面「攒批模式」的批次目录根（duplex_stack.py 管理）。

    刻意**不放在 file_cache 里**：staging.sweep() 会把 file_cache 下所有子目录里
    "没被任务引用"的文件删掉，而攒批期间各单的第 1 趟 PDF 必须活到第 2 趟打完
    （见 gui._staged_reference_paths 的引用口径与 duplex_stack.discard_batch 的清理）。
    """
    d = os.path.join(get_app_data_dir(), "duplex_stack")
    os.makedirs(d, exist_ok=True)
    return d


def order_thumbs_dir() -> str:
    """本地订单文件渲染缩略图目录（order_thumbs.py 管理，含顾客文件缩略图，严禁进包）。"""
    d = os.path.join(get_app_data_dir(), "order_thumbs")
    os.makedirs(d, exist_ok=True)
    return d


def duplex_remedy_manifest_path() -> str:
    """手动双面半成品补救台账（duplex_remedy.py 管理）。"""
    return os.path.join(get_app_data_dir(), "duplex_pending.json")


def duplex_remedy_pdf_dir() -> str:
    """手动双面半成品补救 PDF 目录（duplex_remedy.py 管理，含顾客原始文档，严禁进包）。"""
    d = os.path.join(get_app_data_dir(), "duplex_pending_pdf")
    os.makedirs(d, exist_ok=True)
    return d


def agent_api_state_path() -> str:
    """智能助手（DSH）本地控制口状态与令牌文件（agent_api.py 管理，含本机令牌，严禁进包）。"""
    return os.path.join(get_app_data_dir(), "agent_api.json")


def font_cloud_cache_path() -> str:
    """云端字体库清单缓存（font_cloud.py 管理）。"""
    return os.path.join(get_app_data_dir(), "font_cloud_cache.json")


def font_cloud_queue_path() -> str:
    """云端字体库待上报队列（font_cloud.py 管理）。"""
    return os.path.join(get_app_data_dir(), "font_cloud_queue.json")


def font_cloud_state_path() -> str:
    """云端字体库同步状态（font_cloud.py 管理）。"""
    return os.path.join(get_app_data_dir(), "font_cloud_state.json")


def font_epoch_path() -> str:
    """本机字体扫描缓存纪元（font_check.py 管理）。"""
    return os.path.join(get_app_data_dir(), "font_epoch.json")


def pricing_cache_path() -> str:
    """云端定价本地兜底缓存（pricing_cache.py 管理）。"""
    return os.path.join(get_app_data_dir(), "pricing_cache.json")


# ── 旧版数据迁移（绿色版/程序目录 → %APPDATA%）──


def migrate_legacy_data(script_dir: str) -> None:
    """把旧版程序目录中的用户数据复制到 %APPDATA%\\HN打印工具。
    幂等：目标已存在则跳过（新数据优先）；源文件保留兜底（不删除）。"""
    app_data = get_app_data_dir()
    # .processed_tasks.json = 云端任务「已处理」集合（跨重启防重复打印）。
    # 旧版写在程序目录：装到 C:\Program Files 时该目录不可写 ⇒ 集合无法持久化 ⇒
    # 重启后同一批任务被重复打印（🔴-6）。一并迁移到数据根目录。
    for rel in ("print_config.json", "theme_settings.json", "user_bindings.json",
                "printer-local.db", ".processed_tasks.json"):
        _migrate_file(os.path.join(script_dir, rel), os.path.join(app_data, rel))
    # finance/print_data.json（旧版放程序目录/finance 下，新位置在数据根目录）
    _migrate_file(os.path.join(script_dir, "finance", "print_data.json"),
                  os.path.join(app_data, "print_data.json"))
    _merge_dir(os.path.join(script_dir, "logs"), os.path.join(app_data, "logs"))


def _migrate_file(src: str, dst: str) -> None:
    if os.path.isfile(src) and not os.path.exists(dst):
        try:
            os.makedirs(os.path.dirname(dst), exist_ok=True)
            shutil.copy2(src, dst)
            logger.info(f"[MIGRATE] {os.path.basename(src)} → {dst}")
        except OSError as e:
            logger.warning(f"[MIGRATE] 复制 {src} 失败: {e}")


def _merge_dir(src_dir: str, dst_dir: str) -> None:
    if not os.path.isdir(src_dir):
        return
    os.makedirs(dst_dir, exist_ok=True)
    for name in os.listdir(src_dir):
        s = os.path.join(src_dir, name)
        d = os.path.join(dst_dir, name)
        if os.path.isfile(s) and not os.path.exists(d):
            try:
                shutil.copy2(s, d)
            except OSError as e:
                logger.warning(f"[MIGRATE] 复制 {s} 失败: {e}")
        elif os.path.isdir(s):
            _merge_dir(s, d)
