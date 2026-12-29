#!/usr/bin/env python
# -*- coding: utf-8 -*-
"""T4 站点真实打印后端适配层（方案 S：单面自动）。

只做三件事，把「已下载的源文件」变成「单面打印任务」：

1. 转换：``local_print_tool.converter.UniversalConverter``。站点来的文件一律
   ``from_cloud=True``（顾客文件强制 LibreOffice，不给宏/外链执行机会）；
   只当 ``uploader_is_admin=True`` 时允许 ``allow_cloud_com=True``（与本地打印
   工具同口径，见 ``printer_config.cloud_word_com_allowed``）。
2. 页数/页码范围：复用 ``pdf_printer._parse_page_range``（与计费、实际出纸同源）。
3. 打印：``pdf_printer.print_pdf(duplex="off", copies=..., page_range=..., ...)``。
   该函数自带 GDI → Sumatra → 应用层循环的降级链，并区分「未出纸失败」与
   ``[部分出纸]``（已出过纸，绝不能自动重打）。

本模块不在 import 时加载重依赖（fitz / pywin32 / PySide6 等）；只有真正调用
convert/page_count/print_pdf 时才把 ``local_print_tool`` 目录加入 sys.path 并
import 现有模块。dry-run 路径完全不会 import 本模块。
"""
from __future__ import annotations

import os
import sys
from pathlib import Path
from typing import Callable, Optional


class RealPrinter:
    """方案 S 的真实打印机适配层；只做单面。"""

    def __init__(self, printer_name: str, paper: str = "A4") -> None:
        name = str(printer_name or "").strip()
        if not name:
            raise ValueError("RealPrinter 需要明确的 printer_name")
        self.printer_name = name
        self.paper = str(paper or "").strip().upper()
        self._pdf_printer = None

    # ------------------------------------------------------------------ 依赖
    @staticmethod
    def _ensure_tool_path() -> None:
        # 仓库开发形态：converter.py 与 station/ 同在上层 local_print_tool 目录；
        # 部署形态：安装器把它们放 $Root\lib。两处都找，找到含 converter.py +
        # pdf_printer.py 的目录后加入 sys.path（这些模块内部用顶层 import，如
        # import ink_coverage；converter 延迟 import xlsx_printer/ppt_printer 也是顶层形式）。
        base = Path(__file__).resolve().parents[1]
        for cand in (base, base / "lib"):
            if (cand / "converter.py").is_file() and (cand / "pdf_printer.py").is_file():
                tool_dir = str(cand)
                if tool_dir not in sys.path:
                    sys.path.insert(0, tool_dir)
                return
        raise RuntimeError(
            "找不到 converter.py / pdf_printer.py（已找 %s 与 %s）；"
            "请确认站点部署包含 lib 目录" % (base, base / "lib")
        )

    def _load_pdf_printer(self):
        if self._pdf_printer is None:
            self._ensure_tool_path()
            import pdf_printer  # noqa: PLC0415

            self._pdf_printer = pdf_printer
        return self._pdf_printer

    def check_ready(self) -> tuple[bool, str]:
        """安装/启动前自检（不联网、不领单、不出纸）。

        校验转换/打印依赖可 import、打印队列存在；不发送任何任务。
        """
        try:
            self._load_pdf_printer()
            self._ensure_tool_path()
            import converter  # noqa: F401, PLC0415
            for mod in ("pymupdf", "win32print", "win32ui", "win32com.client", "PIL"):
                __import__(mod)
            import win32print  # noqa: PLC0415

            try:
                handle = win32print.OpenPrinter(self.printer_name)
            except Exception as exc:  # noqa: BLE001
                return False, "找不到打印机队列 %r：%s" % (self.printer_name, exc)
            try:
                win32print.ClosePrinter(handle)
            except Exception:
                pass
            return True, "ok（队列存在、转换/打印依赖可 import）"
        except Exception as exc:  # noqa: BLE001
            return False, "依赖自检失败：%s: %s" % (type(exc).__name__, exc)

    # ------------------------------------------------------------------ 转换
    def convert(
        self,
        source_path: Path,
        output_pdf: Path,
        *,
        allow_cloud_com: bool = False,
        image_orientation: str = "auto",
    ) -> None:
        """源文件 → PDF。所有站点文件按云端来源处理（顾客内容强制 LibreOffice）。"""
        self._ensure_tool_path()
        from converter import UniversalConverter  # noqa: PLC0415

        orient = str(image_orientation or "auto").strip().lower()
        if orient not in ("auto", "portrait", "landscape"):
            orient = "auto"
        UniversalConverter().convert(
            str(source_path),
            str(output_pdf),
            image_orientation=orient,
            from_cloud=True,
            allow_cloud_com=bool(allow_cloud_com),
        )

    # ------------------------------------------------------------------ 页数
    def page_count(self, pdf_path: Path) -> int:
        pp = self._load_pdf_printer()
        try:
            return int(pp.count_pdf_pages(str(pdf_path)))
        except Exception:
            return 0

    def page_indices(self, page_range: str, total_pages: int) -> list[int]:
        """返回按页码范围生效后的 0-based 页号列表（与打印/计费同源）。"""
        pp = self._load_pdf_printer()
        return list(pp._parse_page_range(page_range or "", int(total_pages)))

    # ------------------------------------------------------------------ 打印
    def print_pdf(
        self,
        pdf_path: Path,
        *,
        copies: int,
        duplex: str = "off",
        duplex_mode: str = "long-edge",
        page_range: str = "",
        orientation: str = "",
        progress_callback: Optional[Callable[[int, int], None]] = None,
    ) -> tuple[bool, str]:
        """单面或自动双面打印；``print_pdf`` 的返回值原样透传（含 [部分出纸] 标记）。"""
        pp = self._load_pdf_printer()
        orient = str(orientation or "").strip().lower()
        if orient not in ("portrait", "landscape"):
            orient = ""
        eff_duplex = "on" if str(duplex or "off").strip().lower() == "on" else "off"
        eff_mode = "short-edge" if str(duplex_mode or "").strip().lower() in ("short-edge", "short_edge") else "long-edge"
        ok, message = pp.print_pdf(
            str(pdf_path),
            printer_name=self.printer_name,
            copies=max(1, int(copies)),
            duplex=eff_duplex,
            duplex_mode=eff_mode,
            page_range=page_range or "",
            orientation=orient,
            progress_callback=progress_callback,
            dpi=0,
            paper=self.paper,
        )
        return bool(ok), str(message or "")

    def plan_manual_duplex(
        self,
        pages: list[int],
        *,
        copies: int = 1,
        label: str = "",
        duplex_mode: str = "long-edge",
        second_rotate_180: bool = True,
    ):
        """生成手动双面两趟计划（硬规矩 2：页序唯一真相来自 manual_duplex.py）。"""
        self._ensure_tool_path()
        import manual_duplex  # noqa: PLC0415

        eff_mode = "short-edge" if str(duplex_mode or "").strip().lower() in ("short-edge", "short_edge") else "long-edge"
        rot = manual_duplex.rotate_second_for(bool(second_rotate_180), eff_mode)
        fp = manual_duplex.FilePlan(
            label=str(label or ""),
            pages=[int(p) for p in pages],
            duplex=True,
            second_rotate=rot,
        )
        return manual_duplex.plan_passes(
            [fp],
            copies=max(1, int(copies)),
            second_rotate_180=bool(second_rotate_180),
        )

    def print_plan_pass(
        self,
        plan,
        pdf_path: Path,
        *,
        which: int,
        second_rotate_180: bool = True,
        progress_callback: Optional[Callable[[int, int], None]] = None,
    ) -> tuple[bool, str]:
        """按 manual_duplex.PrintPlan 打印第 1/2 趟（硬规矩 2）。"""
        pp = self._load_pdf_printer()
        ok, message = pp.print_plan_pass(
            plan,
            str(pdf_path),
            printer_name=self.printer_name,
            which=int(which),
            second_rotate_180=bool(second_rotate_180),
            progress_callback=progress_callback,
            dpi=0,
            paper=self.paper,
        )
        return bool(ok), str(message or "")
