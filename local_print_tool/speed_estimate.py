# -*- coding: utf-8 -*-
"""speed_estimate.py — 「上一单还要出多久」的粗略预估（纯逻辑，不碰 Qt / 不碰打印机）。

为什么单独一个模块
------------------
打印速度的学习样本（`PrinterProfile.speed_samples`）本身是给**手动双面的第 1 趟**量的：
`estimate_first_pass(sheets) = 启动开销 + 每张纸耗时 × 张数`。这套模型对「自动双面机型刚
打出去的一单还要在纸路上走多久」同样成立（走纸时间一样，只是没有翻纸），所以这里**复用同一
套拟合值**，不另造一套 —— 参数只有一个真相。

与 `pass2_watch` 的分工
-----------------------
- 本模块只回答"大概多少秒"，纯函数，好测；
- `pass2_watch.Pass2Watch` 负责"窗口内不许发下一单"的时机判定（含 `GRACE_SEC` 宽限）；
- `pass2_watch.estimate_auto` 是本模块的薄转发，保持老调用点不变。

口径（写死，别改）
------------------
- 无样本：`DEFAULT_BOOT_SECONDS + DEFAULT_SHEET_SECONDS * 张数`（保守值，宁可多等）；
- 有样本：走 `fit_print_speed` 的线性拟合；拟合失败/样本不可用 ⇒ 退回保守值；
- 张数为 0 或负数 ⇒ 只算启动开销（不返回 0，避免"0 秒"被当成"不用等"）；
- 结果向下取整到 1 位小数，绝不为 0。
"""

from __future__ import annotations

import logging

logger = logging.getLogger(__name__)

# 出厂保守值：没有实测样本时用它（26 张 A4 双面 ≈ 8 + 3.5×26 ≈ 99 秒，与现场观感接近）
DEFAULT_BOOT_SECONDS = 8.0
DEFAULT_SHEET_SECONDS = 3.5


def _fit_linear(samples: list, auto_duplex: bool = True) -> tuple[float, float]:
    """从实测样本拟合 (启动开销, 每张纸耗时)；拟合不出来给保守默认值。

    `auto_duplex` 只用于日志文案（自动双面没有"第 1 趟"，但走纸模型一样）。
    """
    try:
        from printer_config import fit_print_speed, usable_speed_samples
    except Exception:                       # 极端：档案模块没起来（首启/被裁剪）
        logger.debug("printer_config 不可用，速度预估退回保守默认值", exc_info=True)
        return DEFAULT_BOOT_SECONDS, DEFAULT_SHEET_SECONDS
    try:
        usable = usable_speed_samples(samples)
    except Exception:
        logger.debug("速度样本甄别失败，按无样本处理", exc_info=True)
        usable = []
    if not usable:
        return DEFAULT_BOOT_SECONDS, DEFAULT_SHEET_SECONDS
    try:
        a, b = fit_print_speed(usable)
        a, b = float(a), float(b)
    except Exception:
        logger.debug("速度拟合失败，退回保守默认值", exc_info=True)
        return DEFAULT_BOOT_SECONDS, DEFAULT_SHEET_SECONDS
    if not (a == a) or not (b == b) or a < 0 or b <= 0:   # NaN / 负数 / 零斜率
        return DEFAULT_BOOT_SECONDS, DEFAULT_SHEET_SECONDS
    return a, b


def estimate_auto(sheets: int, samples: list | None = None,
                  auto_duplex: bool = True, oue_ok: bool = True) -> float:
    """估「这一单打出去之后，纸还要在纸路上走多久」（秒）。

    参数：
        sheets      张数（纸的张数，不是面数）
        samples     速度样本（`profile.speed_samples`）；None/空 ⇒ 保守默认值
        auto_duplex 是否自动双面机型（只影响日志口径）
        oue_ok      是否允许用"出纸完成"回报（保留参数，当前不参与计算）
    """
    try:
        n = int(sheets or 0)
    except (TypeError, ValueError):
        n = 0
    a, b = _fit_linear(list(samples or []), auto_duplex=auto_duplex)
    seconds = a + b * max(0, n)
    return max(1.0, round(float(seconds), 1))


def describe_seconds(seconds: float) -> str:
    """把秒数写成「1 分 20 秒」/「42 秒」这种人话（倒计时用 `mm:ss` 另算）。"""
    try:
        s = float(seconds or 0)
    except (TypeError, ValueError):
        s = 0.0
    if s <= 0:
        return "0 秒"
    total = int(round(s))
    if total < 60:
        return f"{total} 秒"
    if total % 60 == 0:
        return f"{total // 60} 分"
    return f"{total // 60} 分 {total % 60} 秒"
