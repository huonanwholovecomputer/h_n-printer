#!/usr/bin/env python
# -*- coding: utf-8 -*-
"""HN 常驻站点 · 主机控制台（轻量 Tkinter；与后台打印进程严格解耦）。

用途：
- 值守监控：运行模式、主状态、打印机队列、云端在线/接单状态、待发回报、CPU/内存、最近批次、日志。
- 现场操控：启用/停止接单、暂停/恢复接单、站点设置（演练⇄真机、打印队列、纸张、双面与
  起打能力申报、所有者绑定）、清除 FAULT 故障。
- 双端同级控制：展示云端待打队列与待翻纸状态，支持「开始出纸」和「翻纸完成 · 继续打第 2 趟」，
  与移动端控制台共用同一套云端指令接口，状态实时同步。
- 主题体系：对齐本地打印工具的 VS Code Modern 深色主题（styles_dark.qss）与中性浅色主题
  （styles_light.qss），支持右上角一键切换并持久化偏好。

运行（部署形态）：
    venv\\Scripts\\pythonw.exe station\\status_ui.py
键位：F11 全屏切换，Esc 退出全屏。关闭窗口只关控制台，不影响后台站点任务。
"""
from __future__ import annotations

import argparse
import ctypes
import json
import os
import threading
import time
import tkinter as tk
import tkinter.font as tkfont
from pathlib import Path
from tkinter import messagebox, simpledialog, ttk
from typing import Any, Callable

try:  # 作为包导入
    from .config import StationConfig
    from .control import (
        DUPLEX_CHOICES,
        PAPER_CHOICES,
        ControlResult,
        clear_fault_file,
        list_windows_printers,
        pause_station,
        read_recent_logs,
        register_station,
        resume_station,
        send_station_command,
        set_claiming,
        update_local_config,
    )
    from .status_snapshot import (
        build_status_snapshot,
        check_printer_queue,
        describe_status,
        fetch_cloud_state,
    )
except ImportError:  # pragma: no cover - 部署形态（station 目录直跑）
    from config import StationConfig  # type: ignore[no-redef]
    from control import (  # type: ignore[no-redef]
        DUPLEX_CHOICES,
        PAPER_CHOICES,
        ControlResult,
        clear_fault_file,
        list_windows_printers,
        pause_station,
        read_recent_logs,
        register_station,
        resume_station,
        send_station_command,
        set_claiming,
        update_local_config,
    )
    from status_snapshot import (  # type: ignore[no-redef]
        build_status_snapshot,
        check_printer_queue,
        describe_status,
        fetch_cloud_state,
    )

# ----------------------------------------------------------------------
# 主题配色（严格对齐 local_print_tool/styles_dark.qss 与 styles_light.qss）
# ----------------------------------------------------------------------
THEMES: dict[str, dict[str, str]] = {
    # VS Code Dark Modern（与本地打印工具深色主题完全同源）
    "dark": {
        "name": "dark",
        "bg": "#1f1f1f",
        "card": "#262626",
        "card_alt": "#202020",
        "input_bg": "#181818",
        "entry_bg": "#181818",
        "fg": "#e6e6e6",
        "fg_secondary": "#cccccc",
        "muted": "#9a9a9a",
        "disabled_fg": "#6e6e6e",
        "border": "#323232",
        "border_strong": "#454545",
        "btn_bg": "#2b2b2b",
        "btn_active": "#383838",
        "btn_fg": "#e6e6e6",
        "btn_accent_fg": "#ffffff",
        "sel_bg": "#264f78",
        "sel_fg": "#ffffff",
        "green": "#23d18b",
        "green_dark": "#1f7a53",
        "green_active": "#268f62",
        "green_soft": "#23d18b",
        "blue": "#0078d4",
        "blue_dark": "#0078d4",
        "blue_active": "#1b8ae0",
        "blue_soft": "#4fc1ff",
        "amber": "#f5c76a",
        "amber_dark": "#9a6700",
        "amber_active": "#b57b00",
        "amber_soft": "#f5c76a",
        "red": "#f48771",
        "red_dark": "#b91c1c",
        "red_active": "#dc2626",
        "red_soft": "#f48771",
    },
    # 中性浅色主题（与本地打印工具 styles_light.qss 完全同源）
    "light": {
        "name": "light",
        "bg": "#f5f6f8",
        "card": "#ffffff",
        "card_alt": "#f3f4f6",
        "input_bg": "#ffffff",
        "entry_bg": "#ffffff",
        "fg": "#18181b",
        "fg_secondary": "#3f3f46",
        "muted": "#6b7280",
        "disabled_fg": "#9ca3af",
        "border": "#e5e7eb",
        "border_strong": "#d1d5db",
        "btn_bg": "#ffffff",
        "btn_active": "#f3f4f6",
        "btn_fg": "#18181b",
        "btn_accent_fg": "#ffffff",
        "sel_bg": "#dbeafe",
        "sel_fg": "#1d4ed8",
        "green": "#16a34a",
        "green_dark": "#16a34a",
        "green_active": "#15803d",
        "green_soft": "#15803d",
        "blue": "#2563eb",
        "blue_dark": "#2563eb",
        "blue_active": "#1d4ed8",
        "blue_soft": "#1d4ed8",
        "amber": "#d97706",
        "amber_dark": "#d97706",
        "amber_active": "#b45309",
        "amber_soft": "#b45309",
        "red": "#dc2626",
        "red_dark": "#dc2626",
        "red_active": "#b91c1c",
        "red_soft": "#b91c1c",
    },
}

DEFAULT_THEME = "dark"


def get_theme(mode: str | None) -> dict[str, str]:
    key = str(mode or DEFAULT_THEME).strip().lower()
    return THEMES["light"] if key == "light" else THEMES["dark"]


def level_colors_for(theme: dict[str, str]) -> dict[str, tuple[str, str]]:
    return {
        "ok": (theme["green"], theme["green_soft"]),
        "info": (theme["blue"], theme["blue_soft"]),
        "warn": (theme["amber"], theme["amber_soft"]),
        "error": (theme["red"], theme["red_soft"]),
    }


# 向后兼容模块级常量（默认指向 VS Code Modern 深色）
_D = THEMES[DEFAULT_THEME]
BG = _D["bg"]
CARD = _D["card"]
CARD_ALT = _D["card_alt"]
INPUT_BG = _D["input_bg"]
FG = _D["fg"]
MUTED = _D["muted"]
BORDER = _D["border"]
GREEN = _D["green"]
GREEN_DARK = _D["green_dark"]
GREEN_SOFT = _D["green_soft"]
BLUE = _D["blue"]
BLUE_DARK = _D["blue_dark"]
BLUE_SOFT = _D["blue_soft"]
AMBER = _D["amber"]
AMBER_DARK = _D["amber_dark"]
AMBER_SOFT = _D["amber_soft"]
RED = _D["red"]
RED_DARK = _D["red_dark"]
RED_SOFT = _D["red_soft"]
BTN_BG = _D["btn_bg"]
BTN_ACTIVE = _D["btn_active"]

LEVEL_COLORS = level_colors_for(_D)

DUPLEX_SHORT_LABEL = {
    "none": "仅单面",
    "auto": "自动双面",
    "manual": "手动双面",
}
FONT = "Microsoft YaHei UI"


def _theme_pref_path(
    config_path: str | None = None,
    *,
    data_dir: str | Path | None = None,
) -> Path:
    if data_dir is not None:
        return Path(data_dir) / "ui_theme.json"
    try:
        cfg = StationConfig.load(config_path)
        return cfg.data_dir_path / "ui_theme.json"
    except Exception:
        return Path.home() / ".hn_station_ui_theme.json"


def load_ui_theme(
    config_path: str | None = None,
    *,
    data_dir: str | Path | None = None,
) -> str:
    """读取上次保存的主题偏好（'dark' | 'light'），缺省为 'dark'。"""
    try:
        p = _theme_pref_path(config_path, data_dir=data_dir)
        if p.is_file():
            data = json.loads(p.read_text(encoding="utf-8"))
            val = str(data.get("theme") or "").strip().lower()
            if val in THEMES:
                return val
    except Exception:
        pass
    return DEFAULT_THEME


def save_ui_theme(
    mode: str,
    config_path: str | None = None,
    *,
    data_dir: str | Path | None = None,
) -> bool:
    """保存主题偏好到 data_dir/ui_theme.json。"""
    val = "light" if str(mode or "").strip().lower() == "light" else "dark"
    try:
        p = _theme_pref_path(config_path, data_dir=data_dir)
        p.parent.mkdir(parents=True, exist_ok=True)
        p.write_text(json.dumps({"theme": val}, ensure_ascii=False), encoding="utf-8")
        return True
    except Exception:
        return False


def _apply_win_titlebar_theme(window: tk.Misc, is_dark: bool) -> None:
    """在 Windows 10/11 上同步原生标题栏深浅色（失败时静默跳过）。"""
    if os.name != "nt":
        return
    try:
        window.update_idletasks()
        hwnd = ctypes.windll.user32.GetParent(window.winfo_id()) or window.winfo_id()
        val = ctypes.c_int(1 if is_dark else 0)
        dwm = ctypes.windll.dwmapi
        for attr in (20, 19):  # DWMWA_USE_IMMERSIVE_DARK_MODE (Win11/Win10 20H1 & 1903)
            res = dwm.DwmSetWindowAttribute(
                ctypes.c_void_p(hwnd),
                ctypes.c_uint(attr),
                ctypes.byref(val),
                ctypes.sizeof(val),
            )
            if res == 0:
                break
    except Exception:
        pass


def _make_button(
    parent: tk.Widget,
    text: str,
    command: Callable[[], None],
    *,
    theme: dict[str, str] | None = None,
    variant: str = "neutral",
    bg: str | None = None,
    fg: str | None = None,
    activebackground: str | None = None,
    padx: int = 14,
    pady: int = 6,
    font: tuple[Any, ...] = (FONT, 10, "bold"),
) -> tk.Button:
    t = theme or THEMES[DEFAULT_THEME]
    btn = tk.Button(
        parent,
        text=text,
        command=command,
        font=font,
        relief="flat",
        bd=0,
        cursor="hand2",
        padx=padx,
        pady=pady,
    )
    _style_button(
        btn, t, variant=variant,
        bg=bg, fg=fg, activebackground=activebackground,
    )
    return btn


def _style_button(
    btn: tk.Button,
    t: dict[str, str],
    *,
    variant: str = "neutral",
    bg: str | None = None,
    fg: str | None = None,
    activebackground: str | None = None,
) -> None:
    if variant == "green":
        b_bg = bg or t["green_dark"]
        b_act = activebackground or t["green_active"]
        b_fg = fg or t["btn_accent_fg"]
        b_border = b_bg
        b_act_fg = t["btn_accent_fg"]
    elif variant == "blue":
        b_bg = bg or t["blue_dark"]
        b_act = activebackground or t["blue_active"]
        b_fg = fg or t["btn_accent_fg"]
        b_border = b_bg
        b_act_fg = t["btn_accent_fg"]
    elif variant == "amber":
        b_bg = bg or t["amber_dark"]
        b_act = activebackground or t["amber_active"]
        b_fg = fg or t["btn_accent_fg"]
        b_border = b_bg
        b_act_fg = t["btn_accent_fg"]
    elif variant == "red":
        b_bg = bg or t["red_dark"]
        b_act = activebackground or t["red_active"]
        b_fg = fg or t["btn_accent_fg"]
        b_border = b_bg
        b_act_fg = t["btn_accent_fg"]
    else:
        b_bg = bg or t["btn_bg"]
        b_act = activebackground or t["btn_active"]
        b_fg = fg or t["btn_fg"]
        b_border = t["border_strong"]
        b_act_fg = t["fg"]

    btn.configure(
        bg=b_bg,
        fg=b_fg,
        activebackground=b_act,
        activeforeground=b_act_fg,
        disabledforeground=t["disabled_fg"],
        highlightthickness=1,
        highlightbackground=b_border,
        highlightcolor=t["blue"],
    )


class StationSettingsDialog(tk.Toplevel):
    """站点配置与云端能力申报弹窗（演练⇄真机 / 打印机 / 纸张 / 双面与起打模式 / 所有者）。"""

    def __init__(
        self,
        parent: tk.Tk,
        config_path: str | None,
        cloud: dict[str, Any] | None,
        on_saved: Callable[[str], None],
        *,
        theme: str = DEFAULT_THEME,
    ) -> None:
        super().__init__(parent)
        self.config_path = config_path
        self.cloud = cloud if isinstance(cloud, dict) and cloud.get("success") else {}
        self.on_saved = on_saved
        self.t = get_theme(theme)
        self._busy = False

        self.title("站点设置与能力申报")
        self.configure(bg=self.t["bg"])
        self.resizable(False, False)
        self.transient(parent)
        self.grab_set()
        _apply_win_titlebar_theme(self, self.t["name"] == "dark")

        try:
            self._cfg = StationConfig.load(config_path)
        except Exception as exc:  # noqa: BLE001
            messagebox.showerror("读取配置失败", str(exc), parent=self)
            self.destroy()
            return

        self._printers = list_windows_printers()
        self._build_form()
        self.update_idletasks()
        pw, ph = parent.winfo_width(), parent.winfo_height()
        px, py = parent.winfo_rootx(), parent.winfo_rooty()
        w, h = self.winfo_width(), self.winfo_height()
        self.geometry("+%d+%d" % (px + max(20, (pw - w) // 2), py + max(20, (ph - h) // 2)))

    def _build_form(self) -> None:
        t = self.t
        wrap = tk.Frame(self, bg=t["bg"], padx=22, pady=18)
        wrap.pack(fill="both", expand=True)

        tk.Label(
            wrap, text="站点设置（本机配置 + 云端能力申报）",
            font=(FONT, 13, "bold"), bg=t["bg"], fg=t["fg"], anchor="w",
        ).grid(row=0, column=0, columnspan=2, sticky="w", pady=(0, 12))

        caps = self.cloud.get("capabilities") if isinstance(self.cloud.get("capabilities"), dict) else {}
        init_duplex = str(caps.get("duplex") or "none").lower()
        if init_duplex not in DUPLEX_SHORT_LABEL:
            init_duplex = "none"
        init_auto_start = bool(self.cloud.get("auto_start", caps.get("auto_start", True)))
        init_max_queue = int(self.cloud.get("max_queue") or 20)
        init_station_name = str(self.cloud.get("station_name") or self._cfg.station_name or self._cfg.station_id)
        init_owner = str(self.cloud.get("owner_name") or "")
        init_location = str(self.cloud.get("location") or "")

        self.var_dry_run = tk.BooleanVar(value=bool(self._cfg.dry_run))
        self.var_printer = tk.StringVar(value=self._cfg.printer_name)
        self.var_paper = tk.StringVar(value=self._cfg.paper or "A4")
        self.var_name = tk.StringVar(value=init_station_name)
        self.var_owner = tk.StringVar(value=init_owner)
        self.var_location = tk.StringVar(value=init_location)
        self.var_duplex = tk.StringVar(value=init_duplex)
        self.var_auto_start = tk.BooleanVar(value=init_auto_start)
        self.var_max_queue = tk.StringVar(value=str(init_max_queue))

        def add_label(row: int, text: str) -> None:
            tk.Label(wrap, text=text, font=(FONT, 10), bg=t["bg"], fg=t["muted"], anchor="w").grid(
                row=row, column=0, sticky="w", padx=(0, 14), pady=6,
            )

        def make_entry(var: tk.StringVar, width: int = 38) -> tk.Entry:
            return tk.Entry(
                wrap, textvariable=var, width=width,
                bg=t["entry_bg"], fg=t["fg"], insertbackground=t["fg"],
                relief="flat", highlightthickness=1,
                highlightbackground=t["border_strong"], highlightcolor=t["blue"],
            )

        # 1. 运行模式
        add_label(1, "运行模式")
        mode_box = tk.Frame(wrap, bg=t["bg"])
        mode_box.grid(row=1, column=1, sticky="w", pady=6)
        tk.Radiobutton(
            mode_box, text="真机出纸（dry_run=false）", variable=self.var_dry_run, value=False,
            bg=t["bg"], fg=t["green_soft"], selectcolor=t["entry_bg"],
            activebackground=t["bg"], activeforeground=t["fg"],
            font=(FONT, 10, "bold"),
        ).pack(side="left", padx=(0, 14))
        tk.Radiobutton(
            mode_box, text="演练模式（不出纸）", variable=self.var_dry_run, value=True,
            bg=t["bg"], fg=t["amber_soft"], selectcolor=t["entry_bg"],
            activebackground=t["bg"], activeforeground=t["fg"],
            font=(FONT, 10),
        ).pack(side="left")

        # 2. 打印机队列
        add_label(2, "Windows 打印队列")
        printer_vals = list(self._printers)
        if self._cfg.printer_name and self._cfg.printer_name not in printer_vals:
            printer_vals.insert(0, self._cfg.printer_name)
        self.cmb_printer = ttk.Combobox(
            wrap, textvariable=self.var_printer, values=printer_vals,
            width=36, style="Status.TCombobox",
        )
        self.cmb_printer.grid(row=2, column=1, sticky="ew", pady=6)

        # 3. 纸张规格
        add_label(3, "纸张规格")
        self.cmb_paper = ttk.Combobox(
            wrap, textvariable=self.var_paper, values=list(PAPER_CHOICES),
            width=16, state="readonly", style="Status.TCombobox",
        )
        self.cmb_paper.grid(row=3, column=1, sticky="w", pady=6)

        # 分隔线
        tk.Frame(wrap, bg=t["border"], height=1).grid(row=4, column=0, columnspan=2, sticky="ew", pady=10)

        # 4. 站点显示名称
        add_label(5, "站点显示名称")
        make_entry(self.var_name, 38).grid(row=5, column=1, sticky="ew", pady=6, ipady=4)

        # 5. 所有者
        add_label(6, "站点所有者（对账用）")
        make_entry(self.var_owner, 38).grid(row=6, column=1, sticky="ew", pady=6, ipady=4)

        # 6. 站点位置
        add_label(7, "放置位置（可选）")
        make_entry(self.var_location, 38).grid(row=7, column=1, sticky="ew", pady=6, ipady=4)

        # 7. 双面能力声明
        add_label(8, "云端双面能力")
        dup_box = tk.Frame(wrap, bg=t["bg"])
        dup_box.grid(row=8, column=1, sticky="w", pady=6)
        for val, label in DUPLEX_CHOICES:
            tk.Radiobutton(
                dup_box, text=label, variable=self.var_duplex, value=val,
                bg=t["bg"], fg=t["fg"], selectcolor=t["entry_bg"],
                activebackground=t["bg"], activeforeground=t["fg"],
                font=(FONT, 9), anchor="w",
            ).pack(anchor="w")

        # 8. 出纸启动方式
        add_label(9, "出纸启动方式")
        start_box = tk.Frame(wrap, bg=t["bg"])
        start_box.grid(row=9, column=1, sticky="w", pady=6)
        tk.Radiobutton(
            start_box, text="无人值守自动出纸（auto_start=true）",
            variable=self.var_auto_start, value=True,
            bg=t["bg"], fg=t["fg"], selectcolor=t["entry_bg"],
            activebackground=t["bg"], activeforeground=t["fg"],
            font=(FONT, 9),
        ).pack(anchor="w")
        tk.Radiobutton(
            start_box, text="推入队列人工点「开始出纸」（auto_start=false）",
            variable=self.var_auto_start, value=False,
            bg=t["bg"], fg=t["fg"], selectcolor=t["entry_bg"],
            activebackground=t["bg"], activeforeground=t["fg"],
            font=(FONT, 9),
        ).pack(anchor="w")

        # 9. 队列上限
        add_label(10, "最大排队上限")
        make_entry(self.var_max_queue, 10).grid(row=10, column=1, sticky="w", pady=6, ipady=4)

        self.lbl_msg = tk.Label(
            wrap, text="", font=(FONT, 9), bg=t["bg"], fg=t["amber_soft"],
            anchor="w", wraplength=440, justify="left",
        )
        self.lbl_msg.grid(row=11, column=0, columnspan=2, sticky="ew", pady=(8, 4))

        btn_row = tk.Frame(wrap, bg=t["bg"])
        btn_row.grid(row=12, column=0, columnspan=2, sticky="e", pady=(10, 0))
        self.btn_save = _make_button(
            btn_row, "保存并同步云端", self._on_save, theme=t, variant="blue",
        )
        self.btn_save.pack(side="left", padx=(0, 8))
        _make_button(btn_row, "取消", self.destroy, theme=t, variant="neutral").pack(side="left")

    def _on_save(self) -> None:
        if self._busy:
            return
        t = self.t
        dry_run = bool(self.var_dry_run.get())
        printer_name = self.var_printer.get().strip()
        paper = self.var_paper.get().strip().upper()
        name = self.var_name.get().strip() or self._cfg.station_id
        owner = self.var_owner.get().strip()
        location = self.var_location.get().strip()
        duplex = self.var_duplex.get().strip().lower()
        auto_start = bool(self.var_auto_start.get())
        try:
            max_q = int(self.var_max_queue.get().strip() or "20")
        except ValueError:
            self.lbl_msg.configure(text="队列上限必须是整数（1..100）", fg=t["red_soft"])
            return

        if not dry_run and not printer_name:
            self.lbl_msg.configure(text="真机模式必须选择或填写 Windows 打印队列名", fg=t["red_soft"])
            return

        self._busy = True
        self.btn_save.configure(state="disabled", text="正在保存…")
        self.lbl_msg.configure(text="正在写入配置并同步云端档案…", fg=t["blue_soft"])

        def work() -> None:
            local_res = update_local_config(
                self.config_path,
                dry_run=dry_run,
                printer_name=printer_name,
                paper=paper,
                station_name=name,
                duplex_mode=duplex,
                auto_start=auto_start,
                verify_printer_on_real=True,
            )
            if not local_res.ok:
                self._finish(False, local_res.message)
                return
            try:
                cfg = StationConfig.load(self.config_path)
            except Exception as exc:  # noqa: BLE001
                self._finish(False, "重新加载配置失败：%s" % exc)
                return
            cloud_res = register_station(
                cfg,
                name=name,
                owner_name=owner,
                location=location,
                duplex=duplex,
                auto_start=auto_start,
                max_queue=max_q,
                sync_owner_binding=bool(owner),
            )
            if not cloud_res.ok:
                self._finish(
                    False,
                    "本机配置已保存，但云端能力同步失败：%s" % cloud_res.message,
                )
                return
            msg = cloud_res.message
            if local_res.data.get("changed"):
                msg += " · 本机配置已更新（如切换真机/打印机，重启后台任务生效）"
            self._finish(True, msg)

        threading.Thread(target=work, daemon=True, name="hn-station-settings").start()

    def _finish(self, ok: bool, message: str) -> None:
        def ui() -> None:
            self._busy = False
            if not self.winfo_exists():
                return
            if ok:
                self.on_saved(message)
                self.destroy()
            else:
                self.btn_save.configure(state="normal", text="保存并同步云端")
                self.lbl_msg.configure(text=message, fg=self.t["red_soft"])

        try:
            self.after(0, ui)
        except tk.TclError:
            pass


class LogViewerDialog(tk.Toplevel):
    """最近日志查看窗（只读）。"""

    def __init__(
        self,
        parent: tk.Tk,
        cfg: StationConfig,
        *,
        theme: str = DEFAULT_THEME,
    ) -> None:
        super().__init__(parent)
        self.cfg = cfg
        t = get_theme(theme)
        self.t = t
        self.title("站点运行日志（最近 150 行）")
        self.configure(bg=t["bg"])
        self.geometry("920x520")
        self.transient(parent)
        _apply_win_titlebar_theme(self, t["name"] == "dark")

        top = tk.Frame(self, bg=t["bg"], padx=14, pady=10)
        top.pack(fill="x")
        tk.Label(
            top, text=str(cfg.logs_dir / "station.log"),
            font=(FONT, 9), bg=t["bg"], fg=t["muted"], anchor="w",
        ).pack(side="left", fill="x", expand=True)
        _make_button(top, "↻ 刷新", self._reload, theme=t, variant="neutral", padx=10, pady=4).pack(side="right")

        body = tk.Frame(self, bg=t["bg"], padx=14, pady=(0, 12))
        body.pack(fill="both", expand=True)
        self.txt = tk.Text(
            body, bg=t["input_bg"], fg=t["fg"], font=("Consolas", 9),
            relief="flat", wrap="none", highlightthickness=1,
            highlightbackground=t["border"],
        )
        ys = tk.Scrollbar(body, command=self.txt.yview)
        xs = tk.Scrollbar(body, orient="horizontal", command=self.txt.xview)
        self.txt.configure(yscrollcommand=ys.set, xscrollcommand=xs.set)
        self.txt.grid(row=0, column=0, sticky="nsew")
        ys.grid(row=0, column=1, sticky="ns")
        xs.grid(row=1, column=0, sticky="ew")
        body.grid_rowconfigure(0, weight=1)
        body.grid_columnconfigure(0, weight=1)
        self._reload()

    def _reload(self) -> None:
        lines = read_recent_logs(self.cfg, max_lines=150)
        self.txt.configure(state="normal")
        self.txt.delete("1.0", "end")
        self.txt.insert("end", "\n".join(lines) if lines else "暂无日志。")
        self.txt.see("end")
        self.txt.configure(state="disabled")


class StatusWindow:
    def __init__(
        self,
        root: tk.Tk,
        config_path: str | None = None,
        *,
        refresh_ms: int = 2000,
        env_interval: float = 5.0,
        theme: str | None = None,
    ) -> None:
        self.root = root
        self.config_path = config_path
        self.refresh_ms = max(500, int(refresh_ms))
        self.env_interval = max(2.0, float(env_interval))
        self.theme_name = (
            ("light" if str(theme).strip().lower() == "light" else "dark")
            if theme else load_ui_theme(config_path)
        )
        self.t = get_theme(self.theme_name)

        self._env: dict[str, Any] = {"ts": 0.0, "cloud": None, "printer": None}
        self._env_busy = False
        self._env_lock = threading.Lock()
        self._action_busy = False
        self._last_snapshot: dict[str, Any] = {}
        self._last_feedback: tuple[str, str] = ("就绪：可在上方直接启停接单或切换真机模式", "muted")
        self._last_status: tuple[str, str, str] = ("info", "读取中…", "")
        self._queue_items: list[dict[str, Any]] = []
        self._closed = False

        self.root.title("HN 打印站点 · 控制台")
        self.root.configure(bg=self.t["bg"])
        self.root.minsize(960, 640)
        try:
            self.root.state("zoomed")
        except tk.TclError:
            self.root.geometry("1180x740")
        self.root.protocol("WM_DELETE_WINDOW", self._on_close)
        self.root.bind("<F11>", self._toggle_fullscreen)
        self.root.bind("<Escape>", self._leave_fullscreen)

        self._setup_fonts()
        self._build_ui()
        self._apply_theme(persist=False)
        self._start_env_refresh(force=True)
        self._tick()

    # ------------------------------------------------------------------ 样式与主题
    def _setup_fonts(self) -> None:
        default = tkfont.nametofont("TkDefaultFont")
        default.configure(family=FONT, size=10)
        text = tkfont.nametofont("TkTextFont")
        text.configure(family=FONT, size=10)
        self.f_eyebrow = (FONT, 10)
        self.f_title = (FONT, 23, "bold")
        self.f_status_title = (FONT, 24, "bold")
        self.f_status_detail = (FONT, 11)
        self.f_stat_title = (FONT, 10)
        self.f_stat_value = (FONT, 14, "bold")
        self.f_stat_sub = (FONT, 9)
        self.f_section = (FONT, 11, "bold")
        self.f_small = (FONT, 9)

    def _build_ui(self) -> None:
        t = self.t
        self.outer = tk.Frame(self.root, bg=t["bg"])
        self.outer.pack(fill="both", expand=True, padx=24, pady=16)
        self.outer.grid_columnconfigure(0, weight=1)
        self.outer.grid_rowconfigure(4, weight=1)

        # ---- 0. 顶栏（标题 + 状态信息 + 浅/深色切换） ----
        self.header = tk.Frame(self.outer, bg=t["bg"])
        self.header.grid(row=0, column=0, sticky="ew", pady=(0, 10))
        self.header.grid_columnconfigure(0, weight=1)

        self.header_title = tk.Label(
            self.header, text="HN 常驻打印站点 · 控制台", font=(FONT, 17, "bold"),
            bg=t["bg"], fg=t["fg"], anchor="w",
        )
        self.header_title.grid(row=0, column=0, sticky="w")

        self.header_tools = tk.Frame(self.header, bg=t["bg"])
        self.header_tools.grid(row=0, column=1, sticky="e")

        self.header_right = tk.Label(
            self.header_tools, text="", font=self.f_eyebrow,
            bg=t["bg"], fg=t["muted"], anchor="e", justify="right",
        )
        self.header_right.pack(side="left", padx=(0, 12))

        self.btn_theme = _make_button(
            self.header_tools, "☀ 浅色主题", self._on_toggle_theme,
            theme=t, variant="neutral", padx=12, pady=4, font=(FONT, 9, "bold"),
        )
        self.btn_theme.pack(side="left")

        # ---- 1. 主状态卡片 + 情境快捷动作（清 FAULT / 翻纸继续第 2 趟） ----
        self.status_card = tk.Frame(
            self.outer, bg=t["card"], highlightthickness=1, highlightbackground=t["border"],
        )
        self.status_card.grid(row=1, column=0, sticky="ew", pady=(0, 10))
        self.accent = tk.Frame(self.status_card, bg=t["muted"], width=6)
        self.accent.pack(side="left", fill="y")

        self.status_body = tk.Frame(self.status_card, bg=t["card"])
        self.status_body.pack(side="left", fill="both", expand=True, padx=20, pady=14)
        self.status_eyebrow = tk.Label(
            self.status_body, text="当前状态", font=self.f_eyebrow,
            bg=t["card"], fg=t["muted"], anchor="w",
        )
        self.status_eyebrow.pack(fill="x")
        self.status_title = tk.Label(
            self.status_body, text="读取中…", font=self.f_status_title,
            bg=t["card"], fg=t["fg"], anchor="w", justify="left",
        )
        self.status_title.pack(fill="x", pady=(2, 4))
        self.status_detail = tk.Label(
            self.status_body, text="", font=self.f_status_detail,
            bg=t["card"], fg=t["fg_secondary"], anchor="w", justify="left",
            wraplength=760,
        )
        self.status_detail.pack(fill="x")

        self.ctx_actions = tk.Frame(self.status_card, bg=t["card"])
        self.ctx_actions.pack(side="right", padx=16, pady=14)
        self.btn_flip_confirm = _make_button(
            self.ctx_actions, "🖐 翻纸完成 · 继续打第 2 趟", self._on_flip_confirm,
            theme=t, variant="green", padx=16, pady=10, font=(FONT, 11, "bold"),
        )
        self.btn_flip_skip = _make_button(
            self.ctx_actions, "跳过（进补救）", self._on_flip_skip,
            theme=t, variant="amber", padx=12, pady=8, font=(FONT, 9, "bold"),
        )
        self.btn_clear_fault = _make_button(
            self.ctx_actions, "🧹 清除 FAULT 故障", self._on_clear_fault,
            theme=t, variant="red", padx=14, pady=9,
        )

        # ---- 2. 主控操作栏 ----
        self.ctrl_bar = tk.Frame(
            self.outer, bg=t["card"], highlightthickness=1,
            highlightbackground=t["border"], padx=14, pady=9,
        )
        self.ctrl_bar.grid(row=2, column=0, sticky="ew", pady=(0, 10))
        self.btn_claim = _make_button(
            self.ctrl_bar, "启用接单", self._on_toggle_claim, theme=t, variant="green",
        )
        self.btn_claim.pack(side="left", padx=(0, 8))

        self.btn_pause = _make_button(
            self.ctrl_bar, "暂停接单", self._on_toggle_pause, theme=t, variant="amber",
        )
        self.btn_pause.pack(side="left", padx=(0, 8))

        self.btn_settings = _make_button(
            self.ctrl_bar, "⚙ 站点设置与能力", self._on_open_settings, theme=t, variant="blue",
        )
        self.btn_settings.pack(side="left", padx=(0, 8))

        self.btn_logs = _make_button(
            self.ctrl_bar, "📜 日志", self._on_open_logs, theme=t, variant="neutral",
        )
        self.btn_logs.pack(side="left", padx=(0, 8))

        self.btn_refresh = _make_button(
            self.ctrl_bar, "↻ 刷新", self._on_manual_refresh, theme=t, variant="neutral",
        )
        self.btn_refresh.pack(side="left", padx=(0, 12))

        self.feedback_label = tk.Label(
            self.ctrl_bar, text=self._last_feedback[0],
            font=(FONT, 9), bg=t["card"], fg=t["muted"], anchor="w", justify="left",
        )
        self.feedback_label.pack(side="left", fill="x", expand=True)

        # ---- 3. 五个数据卡片（含 CPU / 内存实时监视） ----
        self.stats_frame = tk.Frame(self.outer, bg=t["bg"])
        self.stats_frame.grid(row=3, column=0, sticky="ew", pady=(0, 12))
        specs = [
            ("mode", "运行模式 / 能力"),
            ("printer", "打印机"),
            ("cloud", "云端连接 / 接单"),
            ("outbox", "待发回报"),
            ("sys", "CPU / 内存"),
        ]
        for idx in range(len(specs)):
            self.stats_frame.grid_columnconfigure(idx, weight=1, uniform="stat")
        self._stat_cards: list[tk.Frame] = []
        self._stat_titles: list[tk.Label] = []
        self.stat_values: dict[str, tk.Label] = {}
        self.stat_subs: dict[str, tk.Label] = {}
        for idx, (key, title) in enumerate(specs):
            card = tk.Frame(
                self.stats_frame, bg=t["card"], highlightthickness=1,
                highlightbackground=t["border"], padx=14, pady=10,
            )
            card.grid(row=0, column=idx, sticky="nsew", padx=(0 if idx == 0 else 10, 0))
            lbl_title = tk.Label(
                card, text=title, font=self.f_stat_title, bg=t["card"], fg=t["muted"], anchor="w",
            )
            lbl_title.pack(fill="x")
            val = tk.Label(
                card, text="—", font=self.f_stat_value, bg=t["card"], fg=t["fg"],
                anchor="w", justify="left",
            )
            val.pack(fill="x", pady=(2, 0))
            sub = tk.Label(
                card, text="", font=self.f_stat_sub, bg=t["card"], fg=t["muted"],
                anchor="w", justify="left",
            )
            sub.pack(fill="x", pady=(1, 0))
            self._stat_cards.append(card)
            self._stat_titles.append(lbl_title)
            self.stat_values[key] = val
            self.stat_subs[key] = sub

        # ---- 4. 主体双表区：云端待打队列（可点开始出纸） + 最近批次 ----
        self.main_split = tk.Frame(self.outer, bg=t["bg"])
        self.main_split.grid(row=4, column=0, sticky="nsew")
        self.main_split.grid_columnconfigure(0, weight=1)
        self.main_split.grid_columnconfigure(1, weight=1)
        self.main_split.grid_rowconfigure(0, weight=1)

        self._style = ttk.Style(self.root)
        try:
            self._style.theme_use("clam")
        except tk.TclError:
            pass

        # 左：云端待打队列（同级人工开始出纸）
        self.q_sec = tk.Frame(self.main_split, bg=t["bg"])
        self.q_sec.grid(row=0, column=0, sticky="nsew", padx=(0, 8))
        self.q_sec.grid_columnconfigure(0, weight=1)
        self.q_sec.grid_rowconfigure(1, weight=1)
        self.q_head = tk.Frame(self.q_sec, bg=t["bg"])
        self.q_head.grid(row=0, column=0, sticky="ew", pady=(0, 6))
        self.q_head.grid_columnconfigure(0, weight=1)
        self.queue_title_label = tk.Label(
            self.q_head, text="云端待打队列", font=self.f_section, bg=t["bg"], fg=t["fg"], anchor="w",
        )
        self.queue_title_label.grid(row=0, column=0, sticky="w")
        self.btn_start_print = _make_button(
            self.q_head, "▶ 开始出纸", self._on_start_selected_task,
            theme=t, variant="green", padx=12, pady=3, font=(FONT, 9, "bold"),
        )
        self.btn_start_print.grid(row=0, column=1, sticky="e")

        self.queue_box = tk.Frame(
            self.q_sec, bg=t["input_bg"], highlightthickness=1, highlightbackground=t["border"],
        )
        self.queue_box.grid(row=1, column=0, sticky="nsew")
        self.queue_box.grid_columnconfigure(0, weight=1)
        self.queue_box.grid_rowconfigure(0, weight=1)

        self.queue_tree = ttk.Treeview(
            self.queue_box, columns=("order", "file", "copies", "duplex", "mode"),
            show="headings", height=6, style="Status.Treeview",
        )
        for key, text, width, anchor in [
            ("order", "订单号", 105, "w"),
            ("file", "文件", 170, "w"),
            ("copies", "份", 40, "center"),
            ("duplex", "单/双面", 64, "center"),
            ("mode", "起打", 68, "center"),
        ]:
            self.queue_tree.heading(key, text=text)
            self.queue_tree.column(key, width=width, minwidth=36, anchor=anchor, stretch=(key == "file"))
        self.queue_tree.grid(row=0, column=0, sticky="nsew")

        # 右：最近批次（保留 self.tree 以完全兼容现有接口）
        self.b_sec = tk.Frame(self.main_split, bg=t["bg"])
        self.b_sec.grid(row=0, column=1, sticky="nsew", padx=(8, 0))
        self.b_sec.grid_columnconfigure(0, weight=1)
        self.b_sec.grid_rowconfigure(1, weight=1)
        self.b_head = tk.Frame(self.b_sec, bg=t["bg"])
        self.b_head.grid(row=0, column=0, sticky="ew", pady=(0, 6))
        self.b_head.grid_columnconfigure(0, weight=1)
        self.recent_title_label = tk.Label(
            self.b_head, text="最近批次", font=self.f_section, bg=t["bg"], fg=t["fg"], anchor="w",
        )
        self.recent_title_label.grid(row=0, column=0, sticky="w")
        self.today_label = tk.Label(
            self.b_head, text="", font=self.f_small, bg=t["bg"], fg=t["muted"], anchor="e",
        )
        self.today_label.grid(row=0, column=1, sticky="e")

        self.tree_box = tk.Frame(
            self.b_sec, bg=t["input_bg"], highlightthickness=1, highlightbackground=t["border"],
        )
        self.tree_box.grid(row=1, column=0, sticky="nsew")
        self.tree_box.grid_columnconfigure(0, weight=1)
        self.tree_box.grid_rowconfigure(0, weight=1)

        self.tree = ttk.Treeview(
            self.tree_box, columns=("time", "stage", "pages", "sheets", "batch"),
            show="headings", height=6, style="Status.Treeview",
        )
        headings = [
            ("time", "时间", 125, "w"),
            ("stage", "状态", 80, "center"),
            ("pages", "页数", 56, "center"),
            ("sheets", "张数", 56, "center"),
            ("batch", "批次", 150, "w"),
        ]
        for key, text, width, anchor in headings:
            self.tree.heading(key, text=text)
            self.tree.column(key, width=width, minwidth=46, anchor=anchor, stretch=(key == "batch"))
        self.tree.grid(row=0, column=0, sticky="nsew")

        # ---- 5. 底部：最后一条日志 + 说明 ----
        self.footer = tk.Frame(self.outer, bg=t["bg"])
        self.footer.grid(row=5, column=0, sticky="ew", pady=(10, 0))
        self.log_label = tk.Label(
            self.footer, text="", font=self.f_small, bg=t["bg"], fg=t["muted"],
            anchor="w", justify="left", wraplength=980,
        )
        self.log_label.pack(fill="x")
        self.footer_hint = tk.Label(
            self.footer,
            text="主机控制台与后台打印任务独立运行 · 与手机端同级同步 · 关闭窗口不影响出纸 · F11 全屏",
            font=self.f_small, bg=t["bg"], fg=t["disabled_fg"], anchor="w",
        )
        self.footer_hint.pack(fill="x", pady=(3, 0))

    def _on_toggle_theme(self) -> None:
        self.theme_name = "light" if self.theme_name == "dark" else "dark"
        self.t = get_theme(self.theme_name)
        self._apply_theme(persist=True)
        label = "中性浅色主题" if self.theme_name == "light" else "VS Code Modern 深色主题"
        self._set_feedback("已切换为%s" % label, level="info")

    def _apply_theme(self, *, persist: bool = False) -> None:
        t = self.t
        is_dark = t["name"] == "dark"
        if persist:
            save_ui_theme(self.theme_name, self.config_path)

        _apply_win_titlebar_theme(self.root, is_dark)
        self.root.configure(bg=t["bg"])

        for fr in (
            self.outer, self.header, self.header_tools, self.stats_frame,
            self.main_split, self.q_sec, self.q_head, self.b_sec, self.b_head,
            self.footer,
        ):
            fr.configure(bg=t["bg"])

        self.header_title.configure(bg=t["bg"], fg=t["fg"])
        self.header_right.configure(bg=t["bg"], fg=t["muted"])
        self.btn_theme.configure(text="☀ 浅色主题" if is_dark else "🌙 深色主题")
        _style_button(self.btn_theme, t, variant="neutral")

        # 主状态卡
        self.status_card.configure(bg=t["card"], highlightbackground=t["border"])
        self.status_body.configure(bg=t["card"])
        self.ctx_actions.configure(bg=t["card"])
        self.status_eyebrow.configure(bg=t["card"], fg=t["muted"])
        self.status_title.configure(bg=t["card"])
        self.status_detail.configure(bg=t["card"], fg=t["fg_secondary"])
        _style_button(self.btn_flip_confirm, t, variant="green")
        _style_button(self.btn_flip_skip, t, variant="amber")
        _style_button(self.btn_clear_fault, t, variant="red")

        # 操作栏
        self.ctrl_bar.configure(bg=t["card"], highlightbackground=t["border"])
        _style_button(self.btn_settings, t, variant="blue")
        _style_button(self.btn_logs, t, variant="neutral")
        _style_button(self.btn_refresh, t, variant="neutral")
        self.feedback_label.configure(bg=t["card"])

        # 五张指标卡
        for card in self._stat_cards:
            card.configure(bg=t["card"], highlightbackground=t["border"])
        for lbl in self._stat_titles:
            lbl.configure(bg=t["card"], fg=t["muted"])
        for val in self.stat_values.values():
            val.configure(bg=t["card"])
        for sub in self.stat_subs.values():
            sub.configure(bg=t["card"])

        # 表格区与 ttk 样式（与 styles_dark.qss / styles_light.qss 一致）
        self.queue_title_label.configure(bg=t["bg"], fg=t["fg"])
        self.recent_title_label.configure(bg=t["bg"], fg=t["fg"])
        self.today_label.configure(bg=t["bg"], fg=t["muted"])
        _style_button(self.btn_start_print, t, variant="green")
        self.queue_box.configure(bg=t["input_bg"], highlightbackground=t["border"])
        self.tree_box.configure(bg=t["input_bg"], highlightbackground=t["border"])

        self._style.configure(
            "Status.Treeview",
            background=t["input_bg"],
            fieldbackground=t["input_bg"],
            foreground=t["fg"],
            borderwidth=0,
            relief="flat",
            font=(FONT, 9),
            rowheight=29,
        )
        self._style.configure(
            "Status.Treeview.Heading",
            background=t["card_alt"],
            foreground=t["muted"],
            relief="flat",
            borderwidth=0,
            font=(FONT, 9, "bold"),
        )
        self._style.map(
            "Status.Treeview",
            background=[("selected", t["sel_bg"])],
            foreground=[("selected", t["sel_fg"])],
        )
        self._style.map(
            "Status.Treeview.Heading",
            background=[("active", t["card_alt"])],
        )
        self._style.configure(
            "Status.TCombobox",
            fieldbackground=t["entry_bg"],
            background=t["btn_bg"],
            foreground=t["fg"],
            arrowcolor=t["fg"],
            bordercolor=t["border_strong"],
        )
        self._style.map(
            "Status.TCombobox",
            fieldbackground=[("readonly", t["entry_bg"])],
            foreground=[("readonly", t["fg"])],
        )

        self.queue_tree.tag_configure("manual", foreground=t["amber_soft"])
        self.queue_tree.tag_configure("auto", foreground=t["blue_soft"])
        self.queue_tree.tag_configure("empty", foreground=t["muted"])

        self.tree.tag_configure("done", foreground=t["green_soft"])
        self.tree.tag_configure("aborted", foreground=t["red_soft"])
        self.tree.tag_configure("active", foreground=t["blue_soft"])
        self.tree.tag_configure("planned", foreground=t["amber_soft"])
        self.tree.tag_configure("empty", foreground=t["muted"])

        # 底部
        self.log_label.configure(bg=t["bg"], fg=t["muted"])
        self.footer_hint.configure(bg=t["bg"], fg=t["disabled_fg"])

        # 立即按新主题重刷语义色文本与按钮状态
        fb_txt, fb_lvl = self._last_feedback
        self._set_feedback(fb_txt, level=fb_lvl)
        st_lvl, st_title, st_detail = self._last_status
        self._set_status(st_lvl, st_title, st_detail)
        if self._last_snapshot:
            self._render(self._last_snapshot, self._env)
        else:
            self._sync_control_buttons()

    # ------------------------------------------------------------------ 辅助反馈与后台执行
    def _set_feedback(self, text: str, *, level: str = "info") -> None:
        self._last_feedback = (text, level)
        t = self.t
        colors = {
            "ok": t["green_soft"],
            "info": t["blue_soft"],
            "warn": t["amber_soft"],
            "error": t["red_soft"],
            "muted": t["muted"],
        }
        self.feedback_label.configure(text=text, fg=colors.get(level, t["muted"]))

    def _run_action(
        self,
        label: str,
        fn: Callable[[StationConfig], ControlResult],
    ) -> None:
        if self._action_busy:
            self._set_feedback("上一项操作还在进行中，请稍候…", level="warn")
            return
        try:
            cfg = StationConfig.load(self.config_path)
        except Exception as exc:  # noqa: BLE001
            self._set_feedback("读取配置失败：%s" % exc, level="error")
            return

        self._action_busy = True
        self._set_feedback("正在%s…" % label, level="info")
        self._sync_control_buttons()

        def work() -> None:
            try:
                res = fn(cfg)
            except Exception as exc:  # noqa: BLE001
                res = ControlResult(ok=False, message="%s 异常：%s" % (label, exc))
            self._on_action_done(res)

        threading.Thread(target=work, daemon=True, name="hn-station-act").start()

    def _on_action_done(self, res: ControlResult) -> None:
        def ui() -> None:
            self._action_busy = False
            if self._closed:
                return
            self._set_feedback(res.message, level="ok" if res.ok else "error")
            self._start_env_refresh(force=True)
            self._sync_control_buttons()

        try:
            self.root.after(0, ui)
        except tk.TclError:
            pass

    def _cloud_state(self) -> dict[str, Any] | None:
        c = self._env.get("cloud")
        return c if isinstance(c, dict) and c.get("success") else None

    # ------------------------------------------------------------------ 按钮回调
    def _on_toggle_claim(self) -> None:
        cloud = self._cloud_state()
        claiming = bool(cloud.get("claiming")) if (cloud and cloud.get("claiming") is not None) else (
            bool(cloud.get("take_orders")) if cloud else False
        )
        if claiming:
            if not messagebox.askyesno(
                "停止接单",
                "确认关闭本站云端接单？关闭后，工作台与移动端将看不到本站，也不再派发新单。",
                parent=self.root,
            ):
                return
            self._run_action("停止接单", lambda cfg: set_claiming(cfg, False))
        else:
            self._run_action("启用接单", lambda cfg: set_claiming(cfg, True))

    def _on_toggle_pause(self) -> None:
        cloud = self._cloud_state()
        paused = bool(cloud and cloud.get("paused"))
        if paused:
            self._run_action("恢复接单", lambda cfg: resume_station(cfg))
        else:
            reason = simpledialog.askstring(
                "暂停接单", "请输入暂停原因（可选，如「换纸」「午休」）：",
                parent=self.root,
            )
            if reason is None:
                return
            self._run_action("暂停接单", lambda cfg: pause_station(cfg, reason=reason.strip()))

    def _on_open_settings(self) -> None:
        StationSettingsDialog(
            self.root,
            self.config_path,
            self._cloud_state(),
            on_saved=self._on_settings_saved,
            theme=self.theme_name,
        )

    def _on_settings_saved(self, message: str) -> None:
        self._set_feedback(message, level="ok")
        self._start_env_refresh(force=True)

    def _on_open_logs(self) -> None:
        try:
            cfg = StationConfig.load(self.config_path)
        except Exception as exc:  # noqa: BLE001
            messagebox.showerror("无法打开日志", str(exc), parent=self.root)
            return
        LogViewerDialog(self.root, cfg, theme=self.theme_name)

    def _on_manual_refresh(self) -> None:
        self._set_feedback("正在刷新云端与本机状态…", level="info")
        self._start_env_refresh(force=True)

    def _on_clear_fault(self) -> None:
        fault_txt = str(self._last_snapshot.get("fault") or "").strip()
        if not messagebox.askyesno(
            "清除 FAULT 故障标记",
            "确认已现场排查打印机卡纸/缺纸/出纸槽状态，并清除以下 FAULT 标记？\n\n%s" % (
                fault_txt[:220] or "（FAULT 文件存在）"
            ),
            parent=self.root,
        ):
            return
        self._run_action("清除 FAULT", clear_fault_file)

    def _on_start_selected_task(self) -> None:
        sel = self.queue_tree.selection()
        target: dict[str, Any] | None = None
        if sel:
            idx = self.queue_tree.index(sel[0])
            if 0 <= idx < len(self._queue_items):
                target = self._queue_items[idx]
        elif self._queue_items:
            target = self._queue_items[0]
        if not target:
            self._set_feedback("当前云端队列没有待打任务", level="warn")
            return
        task_id = int(target.get("task_id") or 0)
        order_id = int(target.get("order_id") or 0)
        self._run_action(
            "发送开始出纸指令",
            lambda cfg: send_station_command(
                cfg, "start_print", task_id=task_id, order_id=order_id, source="host_ui",
            ),
        )

    def _on_flip_confirm(self) -> None:
        cloud = self._cloud_state() or {}
        af = cloud.get("awaiting_flip")
        if not isinstance(af, dict):
            self._set_feedback("当前没有等待翻纸的批次", level="warn")
            return
        batch_id = str(af.get("batch_id") or "")
        task_id = int(af.get("task_id") or 0)
        order_id = int(af.get("order_id") or 0)
        self._run_action(
            "确认翻纸并放行第 2 趟",
            lambda cfg: send_station_command(
                cfg, "flip_confirm",
                task_id=task_id, order_id=order_id, batch_id=batch_id, source="host_ui",
            ),
        )

    def _on_flip_skip(self) -> None:
        cloud = self._cloud_state() or {}
        af = cloud.get("awaiting_flip")
        if not isinstance(af, dict):
            return
        if not messagebox.askyesno(
            "跳过第 2 趟",
            "确认跳过本批第 2 趟？（不会判失败，将记入半成品补救）",
            parent=self.root,
        ):
            return
        batch_id = str(af.get("batch_id") or "")
        task_id = int(af.get("task_id") or 0)
        order_id = int(af.get("order_id") or 0)
        self._run_action(
            "跳过第 2 趟",
            lambda cfg: send_station_command(
                cfg, "flip_skip",
                task_id=task_id, order_id=order_id, batch_id=batch_id, source="host_ui",
            ),
        )

    # ------------------------------------------------------------------ 后台：云端/打印机
    def _start_env_refresh(self, *, force: bool = False) -> None:
        now = time.time()
        if self._env_busy:
            return
        if not force and now - float(self._env.get("ts") or 0) < self.env_interval:
            return
        with self._env_lock:
            if self._env_busy:
                return
            self._env_busy = True

        def work() -> None:
            env: dict[str, Any] = {"ts": time.time(), "cloud": None, "printer": None}
            try:
                cfg = StationConfig.load(self.config_path)
                env["cloud"] = fetch_cloud_state(cfg)
                env["printer"] = check_printer_queue(cfg.printer_name)
            except Exception as exc:  # noqa: BLE001
                env["cloud"] = {"success": False, "error": "%s: %s" % (
                    type(exc).__name__, str(exc)[:120])}
            env["ts"] = time.time()
            self._env = env
            self._env_busy = False

        threading.Thread(target=work, daemon=True, name="hn-status-env").start()

    # ------------------------------------------------------------------ 刷新渲染
    def _tick(self) -> None:
        if self._closed:
            return
        try:
            snapshot = build_status_snapshot(self.config_path)
            self._last_snapshot = snapshot
            self._render(snapshot, self._env)
        except Exception as exc:  # noqa: BLE001 —— 控制台自身不能崩
            self._set_status("error", "控制台读取失败",
                             "%s: %s" % (type(exc).__name__, str(exc)[:220]))
            self.status_eyebrow.configure(text="当前状态 · 异常")
        try:
            self._start_env_refresh()
        except Exception:
            pass
        if not self._closed:
            self.root.after(self.refresh_ms, self._tick)

    def _set_status(self, level: str, title: str, detail: str) -> None:
        self._last_status = (level, title, detail)
        t = self.t
        accent, soft = level_colors_for(t).get(level, (t["muted"], t["fg"]))
        self.accent.configure(bg=accent)
        self.status_title.configure(text=title, fg=soft)
        self.status_detail.configure(text=detail or "")
        self.status_eyebrow.configure(text="当前状态 · 正常" if level == "ok" else "当前状态")

    def _sync_control_buttons(self) -> None:
        t = self.t
        cloud = self._cloud_state()
        snap = self._last_snapshot
        cfg_ok = bool(snap.get("config_ok"))
        state = "disabled" if (self._action_busy or not cfg_ok) else "normal"

        claiming = (
            bool(cloud.get("claiming"))
            if (cloud and cloud.get("claiming") is not None)
            else (bool(cloud.get("take_orders")) if cloud else False)
        )
        paused = bool(cloud and cloud.get("paused"))

        if claiming:
            self.btn_claim.configure(text="⏹ 停止接单", state=state)
            _style_button(self.btn_claim, t, variant="red")
        else:
            self.btn_claim.configure(text="🟢 启用接单", state=state)
            _style_button(self.btn_claim, t, variant="green")

        if paused:
            self.btn_pause.configure(text="▶ 恢复接单", state=state)
            _style_button(self.btn_pause, t, variant="green")
        else:
            self.btn_pause.configure(text="⏸ 暂停接单", state=state)
            _style_button(self.btn_pause, t, variant="amber")

        self.btn_settings.configure(state="disabled" if self._action_busy else "normal")
        self.btn_logs.configure(state="normal" if cfg_ok else "disabled")
        self.btn_refresh.configure(state="disabled" if self._action_busy else "normal")

        # 情境按钮：FAULT / 待翻纸
        has_fault = bool(snap.get("fault"))
        af = cloud.get("awaiting_flip") if cloud else None
        has_flip = isinstance(af, dict) and bool(af.get("batch_id"))

        self.btn_clear_fault.pack_forget()
        self.btn_flip_confirm.pack_forget()
        self.btn_flip_skip.pack_forget()
        if has_fault:
            self.btn_clear_fault.configure(state=state)
            self.btn_clear_fault.pack(side="top", pady=2, fill="x")
        if has_flip:
            self.btn_flip_confirm.configure(state=state)
            self.btn_flip_skip.configure(state=state)
            self.btn_flip_confirm.pack(side="top", pady=2, fill="x")
            self.btn_flip_skip.pack(side="top", pady=(4, 0), fill="x")

        self.btn_start_print.configure(
            state=state if (self._queue_items and not has_fault) else "disabled"
        )

    def _render(self, snap: dict[str, Any], env: dict[str, Any]) -> None:
        t = self.t
        cloud = env.get("cloud") if isinstance(env.get("cloud"), dict) else None
        printer = env.get("printer") if isinstance(env.get("printer"), dict) else None
        desc = describe_status(snap, cloud=cloud, printer=printer)

        # 若云端有待翻纸批次且没有 FAULT，在主卡上优先高亮提示翻纸
        af = cloud.get("awaiting_flip") if (cloud and cloud.get("success")) else None
        if not snap.get("fault") and isinstance(af, dict) and af.get("batch_id"):
            fname = str(af.get("file_name") or "双面文件")
            sheets = int(af.get("sheets_expected") or 0)
            desc = {
                "level": "warn",
                "title": "待人工翻纸 · 等待第 2 趟确认",
                "detail": "文件：%s · 预计 %d 张纸。请翻面放回纸盘后点击右侧按钮（或在手机端点击继续第 2 趟）。"
                          % (fname[:60], sheets),
            }

        self._set_status(desc.get("level", "warn"), desc.get("title", "—"),
                         desc.get("detail", ""))

        updated = time.strftime("%H:%M:%S", time.localtime(float(snap.get("generated_at") or time.time())))
        if snap.get("config_ok"):
            owner_str = ""
            if cloud and cloud.get("success") and cloud.get("owner_name"):
                owner_str = "   ·   归属 %s" % cloud.get("owner_name")
            header = "站点 %s%s   ·   更新 %s" % (
                snap.get("station_id") or "—", owner_str, updated)
        else:
            header = "更新 %s" % updated
        self.header_right.configure(text=header)
        wl = max(420, self.root.winfo_width() - 320)
        self.status_detail.configure(wraplength=wl)
        self.log_label.configure(wraplength=max(420, self.root.winfo_width() - 110))

        if not snap.get("config_ok"):
            for key in ("mode", "printer", "cloud", "outbox", "sys"):
                self.stat_values[key].configure(text="—", fg=t["fg"])
                self.stat_subs[key].configure(text="", fg=t["muted"])
            self.today_label.configure(text="")
            self._fill_queue([])
            self._fill_tree([])
            self.log_label.configure(text="")
            self._sync_control_buttons()
            return

        dry = bool(snap.get("dry_run"))
        caps = (cloud.get("capabilities") if (cloud and cloud.get("success")) else None) or {}
        dup_code = str(caps.get("duplex") or "none").lower()
        dup_txt = DUPLEX_SHORT_LABEL.get(dup_code, "仅单面")
        auto_start = bool(cloud.get("auto_start", True)) if (cloud and cloud.get("success")) else True
        start_txt = "自动出纸" if auto_start else "人工点开始"
        if dry:
            self.stat_values["mode"].configure(text="演练模式（不出纸）", fg=t["amber_soft"])
            self.stat_subs["mode"].configure(text="云端申报：%s · %s" % (dup_txt, start_txt), fg=t["muted"])
        else:
            self.stat_values["mode"].configure(text="真机 · %s" % dup_txt, fg=t["green_soft"])
            self.stat_subs["mode"].configure(text="起打：%s（dry_run=false）" % start_txt, fg=t["muted"])

        pname = str(snap.get("printer_name") or "").strip()
        paper = str(snap.get("paper") or "驱动默认")
        if not pname:
            self.stat_values["printer"].configure(text="未设置", fg=t["amber_soft"] if dry else t["red_soft"])
            self.stat_subs["printer"].configure(
                text="演练模式可留空" if dry else "请点「站点设置」选择打印机", fg=t["muted"])
        else:
            val = pname if len(pname) <= 18 else pname[:17] + "…"
            self.stat_values["printer"].configure(text=val, fg=t["fg"])
            if printer is None:
                self.stat_subs["printer"].configure(text="检查中… · 纸张 %s" % paper, fg=t["muted"])
            elif printer.get("exists") is True:
                self.stat_subs["printer"].configure(text="打印队列正常 · %s" % paper, fg=t["green_soft"])
            else:
                self.stat_subs["printer"].configure(
                    text=str(printer.get("message") or "找不到打印队列")[:42], fg=t["red_soft"])

        # 云端状态
        if cloud is None:
            self.stat_values["cloud"].configure(text="读取中…", fg=t["muted"])
            self.stat_subs["cloud"].configure(text="查询 /api/station/state", fg=t["muted"])
            self._fill_queue([])
        elif not cloud.get("success"):
            self.stat_values["cloud"].configure(text="读取失败", fg=t["amber_soft"])
            self.stat_subs["cloud"].configure(
                text=str(cloud.get("error") or "网络错误")[:44], fg=t["muted"])
            self._fill_queue([])
        else:
            qd = int(cloud.get("queue_depth") or 0)
            mq = int(cloud.get("max_queue") or 0)
            if cloud.get("paused"):
                self.stat_values["cloud"].configure(text="站点已暂停", fg=t["amber_soft"])
                self.stat_subs["cloud"].configure(
                    text=str(cloud.get("pause_reason") or "云端 paused")[:44], fg=t["muted"])
            elif not cloud.get("online"):
                self.stat_values["cloud"].configure(text="云端看不到在线", fg=t["red_soft"])
                self.stat_subs["cloud"].configure(text="等待下一轮站点心跳", fg=t["muted"])
            elif cloud.get("take_orders"):
                self.stat_values["cloud"].configure(text="在线 · 已启用接单", fg=t["green_soft"])
                self.stat_subs["cloud"].configure(
                    text="云端队列 %d 单%s" % (qd, (" · 上限 %d" % mq) if mq else ""), fg=t["muted"])
            else:
                self.stat_values["cloud"].configure(text="在线 · 未启用接单", fg=t["amber_soft"])
                self.stat_subs["cloud"].configure(
                    text="点上方「启用接单」后工作台可见", fg=t["amber_soft"])
            self.queue_title_label.configure(
                text="云端待打队列（%d 单）" % qd if qd else "云端待打队列"
            )
            self._fill_queue(cloud.get("queue_preview") or [])

        # outbox
        pending = int(snap.get("outbox_pending") or 0)
        if not snap.get("ledger_ok"):
            self.stat_values["outbox"].configure(text="账本不可用", fg=t["amber_soft"])
            self.stat_subs["outbox"].configure(
                text=str(snap.get("ledger_error") or "")[:44], fg=t["muted"])
        elif pending:
            self.stat_values["outbox"].configure(text="%d 条待发" % pending, fg=t["amber_soft"])
            sub = str(snap.get("outbox_last_error") or "等待网络重试")
            self.stat_subs["outbox"].configure(text=sub[:44], fg=t["muted"])
        else:
            self.stat_values["outbox"].configure(text="0 条 · 已发完", fg=t["green_soft"])
            self.stat_subs["outbox"].configure(text="outbox 正常", fg=t["muted"])

        # CPU / 内存实时监视
        sys_info = snap.get("system") if isinstance(snap.get("system"), dict) else {}
        if sys_info.get("ok"):
            cpu_val = sys_info.get("cpu_pct")
            mem_pct = int(sys_info.get("mem_pct") or 0)
            used_gb = float(sys_info.get("used_mb") or 0) / 1024.0
            total_gb = float(sys_info.get("total_mb") or 0) / 1024.0
            cpu_str = ("%.0f%%" % float(cpu_val)) if cpu_val is not None else "—"
            if (cpu_val is not None and float(cpu_val) >= 85.0) or mem_pct >= 88:
                sys_color = t["red_soft"]
            elif (cpu_val is not None and float(cpu_val) >= 65.0) or mem_pct >= 75:
                sys_color = t["amber_soft"]
            else:
                sys_color = t["green_soft"]
            self.stat_values["sys"].configure(
                text="CPU %s · 内存 %d%%" % (cpu_str, mem_pct), fg=sys_color,
            )
            self.stat_subs["sys"].configure(
                text="内存 %.1f / %.1f GB" % (used_gb, total_gb), fg=t["muted"],
            )
        else:
            self.stat_values["sys"].configure(text="—", fg=t["muted"])
            self.stat_subs["sys"].configure(text="采集不可用", fg=t["muted"])

        if snap.get("ledger_ok"):
            self.today_label.configure(
                text="今日完成 %d · 失败 %d" % (
                    int(snap.get("today_done") or 0), int(snap.get("today_failed") or 0),
                ))
        else:
            self.today_label.configure(
                text="账本读取失败：%s" % str(snap.get("ledger_error") or "")[:50])
        self._fill_tree(snap.get("recent") or [])

        last_line = str(snap.get("last_log_line") or "").strip()
        if last_line:
            self.log_label.configure(text="最近日志：" + last_line[-220:])
        else:
            self.log_label.configure(text="最近日志：暂无")

        self._sync_control_buttons()

    def _fill_queue(self, items: list[dict[str, Any]]) -> None:
        self._queue_items = [it for it in items if isinstance(it, dict)]
        sel_task = None
        sel = self.queue_tree.selection()
        if sel:
            vals = self.queue_tree.item(sel[0], "values")
            if vals:
                sel_task = vals[0]
        for item in self.queue_tree.get_children():
            self.queue_tree.delete(item)
        if not self._queue_items:
            self.queue_tree.insert("", "end", values=("—", "当前无排队任务", "", "", ""), tags=("empty",))
            return
        for row in self._queue_items[:12]:
            dup = "单面" if row.get("simplex", True) else "双面"
            waiting_start = bool(row.get("waiting_start"))
            auto = bool(row.get("auto_print", True))
            if waiting_start:
                mode_txt = "待开始"
                tag = "manual"
            elif not auto:
                mode_txt = "人工起打"
                tag = "manual"
            else:
                mode_txt = "自动"
                tag = "auto"
            oid = self.queue_tree.insert("", "end", values=(
                str(row.get("order_number") or ("#%s" % row.get("order_id", ""))),
                str(row.get("file_name") or "—")[:34],
                int(row.get("copies") or 1),
                dup,
                mode_txt,
            ), tags=(tag,))
            if sel_task and str(row.get("order_number") or "") == sel_task:
                self.queue_tree.selection_set(oid)

    def _fill_tree(self, rows: list[dict[str, Any]]) -> None:
        for item in self.tree.get_children():
            self.tree.delete(item)
        if not rows:
            self.tree.insert("", "end", values=("—", "暂无记录", "", "", ""), tags=("empty",))
            return
        for row in rows[:12]:
            stage = str(row.get("stage") or "")
            if stage == "done":
                tag = "done"
            elif stage == "aborted":
                tag = "aborted"
            elif stage == "planned":
                tag = "planned"
            elif stage in ("printing_pass1", "printing_pass2"):
                tag = "active"
            else:
                tag = "planned"
            pages = row.get("page_count") or 0
            sheets = (row.get("counted_sheets") if stage == "done"
                      else row.get("expected_sheets")) or 0
            self.tree.insert("", "end", values=(
                row.get("time") or "—", row.get("stage_label") or stage or "—",
                pages if pages else "—", sheets if sheets else "—",
                (row.get("batch_id") or "")[:16] + "…",
            ), tags=(tag,))

    # ------------------------------------------------------------------ 键位/退出
    def _toggle_fullscreen(self, _event: Any = None) -> None:
        try:
            self.root.attributes("-fullscreen", not bool(self.root.attributes("-fullscreen")))
        except tk.TclError:
            pass

    def _leave_fullscreen(self, _event: Any = None) -> None:
        try:
            self.root.attributes("-fullscreen", False)
        except tk.TclError:
            pass

    def _on_close(self) -> None:
        self._closed = True
        try:
            self.root.destroy()
        except tk.TclError:
            pass


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description="HN 站点主机控制台")
    parser.add_argument("--config", default=None, help="station_config.json 路径（默认同目录）")
    parser.add_argument("--fullscreen", action="store_true", help="启动即全屏")
    parser.add_argument("--refresh-ms", type=int, default=2000, help="刷新间隔毫秒")
    parser.add_argument("--theme", choices=("dark", "light"), default=None, help="界面主题（默认读取上次偏好）")
    args = parser.parse_args(argv)
    root = tk.Tk()
    if args.fullscreen:
        root.attributes("-fullscreen", True)
    app = StatusWindow(root, args.config, refresh_ms=args.refresh_ms, theme=args.theme)
    del app  # 窗口回调/after 已持有 self
    root.mainloop()
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
