#!/usr/bin/env python
# -*- coding: utf-8 -*-
"""T3 站点骨架：dry-run 出纸替身。

只做一件事：把一个批次渲染成 ``<data_dir>/dryrun/<batch_id>.pdf``，页数与任务一致。
**绝不** import / 调用 spooler、winspool、Sumatra、PySide6 或任何真实打印机；
本模块仅用标准库与 ``pathlib``，便于在无打印环境的 CI/验收里跑。

PDF 是手写的最小合法结构（每页一个 /Page，共用 Helvetica 字体），能被常见
PDF 阅读器打开；内容只用于证明「这一批该出几页」，不作为产品输出。
"""
from __future__ import annotations

import os
import time
from pathlib import Path
from typing import Iterable, Sequence

try:  # 作为 ``local_print_tool.station`` 包导入
    from . import protocol as P
    from .ledger import Ledger, LedgerError
except ImportError:  # pragma: no cover - 兼容直接以目录形态加载
    import protocol as P  # type: ignore[no-redef]
    from ledger import Ledger, LedgerError  # type: ignore[no-redef]

__all__ = [
    "batch_pdf_path",
    "build_pdf",
    "escape_pdf_text",
    "render_batch",
    "write_dryrun_pdf",
]

_PAGE_WIDTH = 595
_PAGE_HEIGHT = 842


def escape_pdf_text(text: object) -> str:
    """把任意文本变成 PDF 字面量里的安全 ASCII（括号/反斜杠转义，非 ASCII 变 ?）。"""
    raw = str(text)
    out: list[str] = []
    for ch in raw:
        code = ord(ch)
        if ch in ("\\", "(", ")"):
            out.append("\\" + ch)
        elif 32 <= code <= 126:
            out.append(ch)
        elif ch in ("\r", "\n", "\t"):
            out.append(" ")
        else:
            out.append("?")
    return "".join(out)


def _content_stream(
    page_no: int,
    page_count: int,
    *,
    title: str,
    batch_id: str,
    lines: Sequence[str],
) -> bytes:
    chunks = [
        "BT",
        "/F1 22 Tf",
        "72 %d Td" % (_PAGE_HEIGHT - 80),
        "(HN STATION - DRY RUN) Tj",
        "0 -36 Td",
        "/F1 12 Tf",
        "(batch: %s) Tj" % escape_pdf_text(batch_id),
        "0 -20 Td",
        "(title: %s) Tj" % escape_pdf_text(title),
        "0 -20 Td",
        "(page: %d / %d) Tj" % (page_no, page_count),
    ]
    offset = -20
    for line in lines:
        chunks.append("%d Td" % offset)
        chunks.append("(%s) Tj" % escape_pdf_text(line))
        offset = -18
    chunks.append("ET")
    return ("\n".join(chunks) + "\n").encode("latin-1")


def build_pdf(
    page_count: int,
    *,
    title: str = "",
    batch_id: str = "",
    lines: Iterable[str] = (),
) -> bytes:
    """生成最小合法 PDF 字节串；``page_count`` 必须 >= 1。"""
    if isinstance(page_count, bool) or not isinstance(page_count, int):
        raise TypeError("page_count 必须是 int")
    if page_count < 1:
        raise ValueError("page_count 必须 >= 1")
    if page_count > 5000:
        raise ValueError("page_count 过大（>5000），拒绝生成")
    label_lines = [str(item) for item in lines]
    objects: list[bytes] = []

    # 1: catalog, 2: pages tree, 3: font；之后每页两个对象（page, content）。
    first_page_obj = 4
    kids = " ".join(
        "%d 0 R" % (first_page_obj + 2 * index) for index in range(page_count)
    )
    objects.append(b"<< /Type /Catalog /Pages 2 0 R >>")
    objects.append(
        ("<< /Type /Pages /Kids [%s] /Count %d >>" % (kids, page_count)).encode("ascii")
    )
    objects.append(b"<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>")

    for index in range(page_count):
        page_obj = first_page_obj + 2 * index
        content_obj = page_obj + 1
        objects.append(
            (
                "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 %d %d]"
                " /Resources << /Font << /F1 3 0 R >> >> /Contents %d 0 R >>"
                % (_PAGE_WIDTH, _PAGE_HEIGHT, content_obj)
            ).encode("ascii")
        )
        stream = _content_stream(
            index + 1,
            page_count,
            title=title,
            batch_id=batch_id,
            lines=label_lines,
        )
        objects.append(
            b"<< /Length %d >>\nstream\n" % len(stream) + stream + b"endstream"
        )

    out = bytearray(b"%PDF-1.4\n%\xe2\xe3\xcf\xd3\n")
    offsets: list[int] = [0]
    for number, body in enumerate(objects, start=1):
        offsets.append(len(out))
        out += b"%d 0 obj\n" % number + body + b"\nendobj\n"
    xref_at = len(out)
    size = len(objects) + 1
    out += b"xref\n0 %d\n" % size
    out += b"0000000000 65535 f \n"
    for number in range(1, size):
        out += b"%010d 00000 n \n" % offsets[number]
    out += (
        b"trailer\n<< /Size %d /Root 1 0 R >>\nstartxref\n%d\n%%%%EOF\n"
        % (size, xref_at)
    )
    return bytes(out)


def batch_pdf_path(data_dir: str | os.PathLike[str], batch_id: str) -> Path:
    P.validate_batch_id(batch_id)
    return Path(data_dir) / "dryrun" / ("%s.pdf" % batch_id)


def write_dryrun_pdf(
    data_dir: str | os.PathLike[str],
    batch_id: str,
    page_count: int,
    *,
    title: str = "",
    lines: Iterable[str] = (),
    overwrite: bool = False,
) -> tuple[Path, bool]:
    """原子写 dry-run PDF。返回 ``(path, created)``；默认绝不覆盖已有文件。"""
    P.validate_batch_id(batch_id)
    path = batch_pdf_path(data_dir, batch_id)
    if path.exists() and not overwrite:
        return path, False
    data = build_pdf(page_count, title=title, batch_id=batch_id, lines=lines)
    path.parent.mkdir(parents=True, exist_ok=True)
    tmp = path.with_name(".%s.%d.tmp" % (path.name, os.getpid()))
    with open(tmp, "wb") as handle:
        handle.write(data)
        handle.flush()
        os.fsync(handle.fileno())
    os.replace(tmp, path)
    return path, True


def render_batch(
    ledger: Ledger,
    batch_id: str,
    *,
    data_dir: str | os.PathLike[str],
    page_count: int | None = None,
    title: str = "",
    lines: Iterable[str] = (),
    overwrite: bool = False,
) -> tuple[Path, bool]:
    """按账本记录渲染批次。页数默认取账本 ``page_count``（缺失则 expected_sheets/1）。"""
    record = ledger.get_batch(batch_id)
    if record is None:
        raise LedgerError("批次不存在：%s" % batch_id)
    pages = page_count if page_count is not None else record.page_count
    if not pages:
        pages = record.expected_sheets or 1
    if not title:
        title = "order %s" % record.order_id if record.order_id else "batch %s" % batch_id
    return write_dryrun_pdf(
        data_dir,
        batch_id,
        int(pages),
        title=title,
        lines=lines,
        overwrite=overwrite,
    )
