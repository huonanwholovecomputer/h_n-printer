#!/usr/bin/env python
# -*- coding: utf-8 -*-
"""HN 常驻站点 · 主机状态屏（只读，不控制打印、不改配置/账本）。

给现场的显示器 / UU 远程看的关键信息：
运行模式、主状态（待机/打印/暂停/FAULT/心跳丢失）、打印机队列、云端在线与
是否启用接单、今日完成/失败、最近批次、outbox 待发、最后一条日志。

运行（部署形态）：
    venv\\Scripts\\pythonw.exe station\\status_ui.py
键位：F11 全屏切换，Esc 退出全屏。关闭窗口只关状态屏，不影响站点任务。
数据层见 status_snapshot.py（纯只读）；本模块只负责画窗口。
"""
from __future__ import annotations

import argparse
import threading
import time
import tkinter as tk
import tkinter.font as tkfont
from tkinter import ttk
from typing import Any

try:  # 作为包导入
    from .config import StationConfig
    from .status_snapshot import (
        build_status_snapshot,
        check_printer_queue,
        describe_status,
        fetch_cloud_state,
    )
except ImportError:  # pragma: no cover - 部署形态（station 目录直跑）
    from config import StationConfig  # type: ignore[no-redef]
    from status_snapshot import (  # type: ignore[no-redef]
        build_status_snapshot,
        check_printer_queue,
        describe_status,
        fetch_cloud_state,
    )

# 深色值守屏配色
BG = "#0b1220"
CARD = "#172033"
CARD_ALT = "#1e293b"
FG = "#e5edf7"
MUTED = "#94a3b8"
BORDER = "#2a3a52"
GREEN = "#22c55e"
GREEN_SOFT = "#86efac"
BLUE = "#38bdf8"
BLUE_SOFT = "#7dd3fc"
AMBER = "#f59e0b"
AMBER_SOFT = "#fcd34d"
RED = "#ef4444"
RED_SOFT = "#fca5a5"

LEVEL_COLORS = {
    "ok": (GREEN, GREEN_SOFT),
    "info": (BLUE, BLUE_SOFT),
    "warn": (AMBER, AMBER_SOFT),
    "error": (RED, RED_SOFT),
}
FONT = "Microsoft YaHei UI"


class StatusWindow:
    def __init__(self, root: tk.Tk, config_path: str | None = None, *,
                 refresh_ms: int = 2000, env_interval: float = 10.0) -> None:
        self.root = root
        self.config_path = config_path
        self.refresh_ms = max(500, int(refresh_ms))
        self.env_interval = max(3.0, float(env_interval))
        self._env: dict[str, Any] = {"ts": 0.0, "cloud": None, "printer": None}
        self._env_busy = False
        self._env_lock = threading.Lock()
        self._last_snapshot: dict[str, Any] = {}
        self._closed = False

        self.root.title("HN 打印站点 · 状态")
        self.root.configure(bg=BG)
        self.root.minsize(860, 580)
        try:
            self.root.state("zoomed")
        except tk.TclError:
            self.root.geometry("1100x700")
        self.root.protocol("WM_DELETE_WINDOW", self._on_close)
        self.root.bind("<F11>", self._toggle_fullscreen)
        self.root.bind("<Escape>", self._leave_fullscreen)

        self._setup_fonts()
        self._build_ui()
        self._start_env_refresh(force=True)
        self._tick()

    # ------------------------------------------------------------------ 样式
    def _setup_fonts(self) -> None:
        default = tkfont.nametofont("TkDefaultFont")
        default.configure(family=FONT, size=10)
        text = tkfont.nametofont("TkTextFont")
        text.configure(family=FONT, size=10)
        self.f_eyebrow = (FONT, 10)
        self.f_title = (FONT, 23, "bold")
        self.f_status_title = (FONT, 26, "bold")
        self.f_status_detail = (FONT, 12)
        self.f_stat_title = (FONT, 10)
        self.f_stat_value = (FONT, 15, "bold")
        self.f_stat_sub = (FONT, 9)
        self.f_section = (FONT, 12, "bold")
        self.f_small = (FONT, 9)

    def _build_ui(self) -> None:
        outer = tk.Frame(self.root, bg=BG)
        outer.pack(fill="both", expand=True, padx=28, pady=18)
        outer.grid_columnconfigure(0, weight=1)
        outer.grid_rowconfigure(3, weight=1)

        # 顶栏
        header = tk.Frame(outer, bg=BG)
        header.grid(row=0, column=0, sticky="ew", pady=(0, 12))
        header.grid_columnconfigure(0, weight=1)
        tk.Label(header, text="HN 常驻打印站点", font=(FONT, 18, "bold"),
                 bg=BG, fg=FG, anchor="w").grid(row=0, column=0, sticky="w")
        self.header_right = tk.Label(header, text="", font=self.f_eyebrow,
                                     bg=BG, fg=MUTED, anchor="e", justify="right")
        self.header_right.grid(row=0, column=1, sticky="e")

        # 主状态卡片
        self.status_card = tk.Frame(outer, bg=CARD, highlightthickness=1,
                                    highlightbackground=BORDER)
        self.status_card.grid(row=1, column=0, sticky="ew", pady=(0, 14))
        self.accent = tk.Frame(self.status_card, bg=MUTED, width=8)
        self.accent.pack(side="left", fill="y")
        status_body = tk.Frame(self.status_card, bg=CARD)
        status_body.pack(side="left", fill="both", expand=True, padx=22, pady=16)
        self.status_eyebrow = tk.Label(status_body, text="当前状态", font=self.f_eyebrow,
                                       bg=CARD, fg=MUTED, anchor="w")
        self.status_eyebrow.pack(fill="x")
        self.status_title = tk.Label(status_body, text="读取中…", font=self.f_status_title,
                                     bg=CARD, fg=FG, anchor="w", justify="left")
        self.status_title.pack(fill="x", pady=(2, 4))
        self.status_detail = tk.Label(status_body, text="", font=self.f_status_detail,
                                      bg=CARD, fg=FG, anchor="w", justify="left",
                                      wraplength=980)
        self.status_detail.pack(fill="x")

        # 四个数据卡片
        stats = tk.Frame(outer, bg=BG)
        stats.grid(row=2, column=0, sticky="ew", pady=(0, 14))
        for idx in range(4):
            stats.grid_columnconfigure(idx, weight=1, uniform="stat")
        self.stat_values: dict[str, tk.Label] = {}
        self.stat_subs: dict[str, tk.Label] = {}
        specs = [
            ("mode", "运行模式", ""),
            ("printer", "打印机", ""),
            ("cloud", "云端连接 / 接单", ""),
            ("outbox", "待发回报", ""),
        ]
        for idx, (key, title, _hint) in enumerate(specs):
            card = tk.Frame(stats, bg=CARD, highlightthickness=1,
                            highlightbackground=BORDER, padx=16, pady=11)
            card.grid(row=0, column=idx, sticky="nsew", padx=(0 if idx == 0 else 10, 0))
            tk.Label(card, text=title, font=self.f_stat_title, bg=CARD, fg=MUTED,
                     anchor="w").pack(fill="x")
            val = tk.Label(card, text="—", font=self.f_stat_value, bg=CARD, fg=FG,
                           anchor="w", justify="left")
            val.pack(fill="x", pady=(2, 0))
            sub = tk.Label(card, text="", font=self.f_stat_sub, bg=CARD, fg=MUTED,
                           anchor="w", justify="left")
            sub.pack(fill="x", pady=(1, 0))
            self.stat_values[key] = val
            self.stat_subs[key] = sub

        # 最近批次表
        section = tk.Frame(outer, bg=BG)
        section.grid(row=3, column=0, sticky="nsew")
        section.grid_columnconfigure(0, weight=1)
        section.grid_rowconfigure(1, weight=1)
        head = tk.Frame(section, bg=BG)
        head.grid(row=0, column=0, sticky="ew", pady=(0, 6))
        head.grid_columnconfigure(0, weight=1)
        tk.Label(head, text="最近批次", font=self.f_section, bg=BG, fg=FG,
                 anchor="w").grid(row=0, column=0, sticky="w")
        self.today_label = tk.Label(head, text="", font=self.f_small, bg=BG, fg=MUTED,
                                    anchor="e")
        self.today_label.grid(row=0, column=1, sticky="e")

        style = ttk.Style(self.root)
        try:
            style.theme_use("clam")
        except tk.TclError:
            pass
        style.configure("Status.Treeview", background=CARD, fieldbackground=CARD,
                        foreground=FG, borderwidth=0, relief="flat",
                        font=(FONT, 10), rowheight=30)
        style.configure("Status.Treeview.Heading", background=CARD_ALT, foreground=MUTED,
                        relief="flat", borderwidth=0, font=(FONT, 9))
        style.map("Status.Treeview", background=[("selected", CARD_ALT)],
                  foreground=[("selected", FG)])
        style.map("Status.Treeview.Heading", background=[("active", CARD_ALT)])
        self.tree = ttk.Treeview(section, columns=("time", "stage", "pages", "sheets", "batch"),
                                 show="headings", height=6, style="Status.Treeview")
        headings = [
            ("time", "时间", 140, "w"),
            ("stage", "状态", 100, "center"),
            ("pages", "页数", 70, "center"),
            ("sheets", "张数", 80, "center"),
            ("batch", "批次", 260, "w"),
        ]
        for key, text, width, anchor in headings:
            self.tree.heading(key, text=text)
            self.tree.column(key, width=width, minwidth=60, anchor=anchor, stretch=(key == "batch"))
        self.tree.tag_configure("done", foreground=GREEN_SOFT)
        self.tree.tag_configure("aborted", foreground=RED_SOFT)
        self.tree.tag_configure("active", foreground=BLUE_SOFT)
        self.tree.tag_configure("planned", foreground=AMBER_SOFT)
        self.tree.tag_configure("empty", foreground=MUTED)
        self.tree.grid(row=1, column=0, sticky="nsew")

        # 底部：最后一条日志 + 说明
        footer = tk.Frame(outer, bg=BG)
        footer.grid(row=4, column=0, sticky="ew", pady=(10, 0))
        self.log_label = tk.Label(footer, text="", font=self.f_small, bg=BG, fg=MUTED,
                                  anchor="w", justify="left", wraplength=980)
        self.log_label.pack(fill="x")
        tk.Label(footer, text="只读状态屏 · 不参与打印 · 每 2 秒刷新 · F11 全屏 / Esc 退出全屏",
                 font=self.f_small, bg=BG, fg="#64748b", anchor="w").pack(fill="x", pady=(3, 0))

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

    # ------------------------------------------------------------------ 刷新
    def _tick(self) -> None:
        if self._closed:
            return
        try:
            snapshot = build_status_snapshot(self.config_path)
            self._last_snapshot = snapshot
            self._render(snapshot, self._env)
        except Exception as exc:  # noqa: BLE001 —— 状态屏自身不能崩
            self._set_status("error", "状态屏读取失败",
                             "%s: %s" % (type(exc).__name__, str(exc)[:220]))
            self.status_eyebrow.configure(text="当前状态 · 异常")
        try:
            self._start_env_refresh()
        except Exception:
            pass
        if not self._closed:
            self.root.after(self.refresh_ms, self._tick)

    def _set_status(self, level: str, title: str, detail: str) -> None:
        accent, soft = LEVEL_COLORS.get(level, (MUTED, FG))
        self.accent.configure(bg=accent)
        self.status_title.configure(text=title, fg=soft)
        self.status_detail.configure(text=detail or "")
        self.status_eyebrow.configure(text="当前状态 · 正常" if level == "ok" else "当前状态")

    def _render(self, snap: dict[str, Any], env: dict[str, Any]) -> None:
        cloud = env.get("cloud") if isinstance(env.get("cloud"), dict) else None
        printer = env.get("printer") if isinstance(env.get("printer"), dict) else None
        desc = describe_status(snap, cloud=cloud, printer=printer)
        self._set_status(desc.get("level", "warn"), desc.get("title", "—"),
                         desc.get("detail", ""))

        updated = time.strftime("%H:%M:%S", time.localtime(float(snap.get("generated_at") or time.time())))
        if snap.get("config_ok"):
            header = "站点 %s   ·   只读状态屏   ·   更新 %s" % (
                snap.get("station_id") or "—", updated)
        else:
            header = "更新 %s" % updated
        self.header_right.configure(text=header)
        wl = max(420, self.root.winfo_width() - 180)
        self.status_detail.configure(wraplength=wl)
        self.log_label.configure(wraplength=max(420, self.root.winfo_width() - 110))

        if not snap.get("config_ok"):
            for key in ("mode", "printer", "cloud", "outbox"):
                self.stat_values[key].configure(text="—", fg=FG)
                self.stat_subs[key].configure(text="")
            self.today_label.configure(text="")
            self._fill_tree([])
            self.log_label.configure(text="")
            return

        dry = bool(snap.get("dry_run"))
        self.stat_values["mode"].configure(text="演练模式（不出纸）" if dry else "真机 · 单面自动",
                                           fg=AMBER_SOFT if dry else GREEN_SOFT)
        self.stat_subs["mode"].configure(
            text="dry_run = true" if dry else "dry_run = false")

        pname = str(snap.get("printer_name") or "").strip()
        if not pname:
            self.stat_values["printer"].configure(text="未设置", fg=AMBER_SOFT if dry else RED_SOFT)
            self.stat_subs["printer"].configure(
                text="演练模式可留空" if dry else "真机模式必须填队列名")
        else:
            val = pname if len(pname) <= 18 else pname[:17] + "…"
            self.stat_values["printer"].configure(text=val, fg=FG)
            if printer is None:
                self.stat_subs["printer"].configure(text="检查中…", fg=MUTED)
            elif printer.get("exists") is True:
                self.stat_subs["printer"].configure(text="打印队列正常", fg=GREEN_SOFT)
            else:
                self.stat_subs["printer"].configure(
                    text=str(printer.get("message") or "找不到打印队列")[:42], fg=RED_SOFT)

        # 云端状态
        if cloud is None:
            self.stat_values["cloud"].configure(text="读取中…", fg=MUTED)
            self.stat_subs["cloud"].configure(text="只读查询 /api/station/state", fg=MUTED)
        elif not cloud.get("success"):
            self.stat_values["cloud"].configure(text="读取失败", fg=AMBER_SOFT)
            self.stat_subs["cloud"].configure(
                text=str(cloud.get("error") or "网络错误")[:44], fg=MUTED)
        else:
            qd = int(cloud.get("queue_depth") or 0)
            mq = int(cloud.get("max_queue") or 0)
            if cloud.get("paused"):
                self.stat_values["cloud"].configure(text="站点已暂停", fg=AMBER_SOFT)
                self.stat_subs["cloud"].configure(
                    text=str(cloud.get("pause_reason") or "云端 paused")[:44], fg=MUTED)
            elif not cloud.get("online"):
                self.stat_values["cloud"].configure(text="云端看不到在线", fg=RED_SOFT)
                self.stat_subs["cloud"].configure(text="等待下一轮站点心跳", fg=MUTED)
            elif cloud.get("take_orders"):
                self.stat_values["cloud"].configure(text="在线 · 已启用接单", fg=GREEN_SOFT)
                self.stat_subs["cloud"].configure(
                    text="云端队列 %d 单%s" % (qd, (" · 上限 %d" % mq) if mq else ""), fg=MUTED)
            else:
                self.stat_values["cloud"].configure(text="在线 · 未启用接单", fg=AMBER_SOFT)
                self.stat_subs["cloud"].configure(
                    text="云端尚未允许本站接单", fg=MUTED)

        # outbox
        pending = int(snap.get("outbox_pending") or 0)
        if not snap.get("ledger_ok"):
            self.stat_values["outbox"].configure(text="账本不可用", fg=AMBER_SOFT)
            self.stat_subs["outbox"].configure(
                text=str(snap.get("ledger_error") or "")[:44], fg=MUTED)
        elif pending:
            self.stat_values["outbox"].configure(text="%d 条待发" % pending, fg=AMBER_SOFT)
            sub = str(snap.get("outbox_last_error") or "等待网络重试")
            self.stat_subs["outbox"].configure(text=sub[:44], fg=MUTED)
        else:
            self.stat_values["outbox"].configure(text="0 条 · 已发完", fg=GREEN_SOFT)
            self.stat_subs["outbox"].configure(text="outbox 正常", fg=MUTED)

        if snap.get("ledger_ok"):
            self.today_label.configure(
                text="今日完成 %d 单 · 失败 %d 单 · 显示最近 %d 条" % (
                    int(snap.get("today_done") or 0), int(snap.get("today_failed") or 0),
                    len(snap.get("recent") or []),
                ))
        else:
            self.today_label.configure(
                text="账本读取失败：%s" % str(snap.get("ledger_error") or "")[:70])
        self._fill_tree(snap.get("recent") or [])

        last_line = str(snap.get("last_log_line") or "").strip()
        if last_line:
            self.log_label.configure(text="最近日志：" + last_line[-220:])
        else:
            self.log_label.configure(text="最近日志：暂无")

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
            elif stage in ("printing_pass1",):
                tag = "active"
            else:
                tag = "planned"
            pages = row.get("page_count") or 0
            sheets = (row.get("counted_sheets") if stage == "done"
                      else row.get("expected_sheets")) or 0
            self.tree.insert("", "end", values=(
                row.get("time") or "—", row.get("stage_label") or stage or "—",
                pages if pages else "—", sheets if sheets else "—",
                (row.get("batch_id") or "")[:18] + "…",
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
    parser = argparse.ArgumentParser(description="HN 站点只读状态屏")
    parser.add_argument("--config", default=None, help="station_config.json 路径（默认同目录）")
    parser.add_argument("--fullscreen", action="store_true", help="启动即全屏")
    parser.add_argument("--refresh-ms", type=int, default=2000, help="刷新间隔毫秒")
    args = parser.parse_args(argv)
    root = tk.Tk()
    if args.fullscreen:
        root.attributes("-fullscreen", True)
    app = StatusWindow(root, args.config, refresh_ms=args.refresh_ms)
    del app  # 窗口回调/after 已持有 self
    root.mainloop()
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
