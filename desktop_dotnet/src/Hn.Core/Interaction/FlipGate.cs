namespace Hn.Core.Interaction;

/// <summary>
/// 手动双面「▶ 继续打第 2 趟」的放行闸门算术（纯函数，无 UI / 无时钟）。
///
/// 语义唯一真相：<c>local_print_tool/gui.py</c> 的
/// <c>ManualDuplexDialog.flip_gate_at / _pass2_gate_at / _pass2_gate_wait / _prev2_confirm_gate</c>。
/// 这条公式在 2026-10-19 ~ 2026-11-26 之间被改过六次（信号放行 → 时间闸门 → 只按时间 →
/// 只按操作员 → 比例上锁），所以 C# 侧不自己发明边界，全部由
/// <c>other/tests/fixtures/parity/flip_gates.json</c> 用真实 Python 类钉死。
///
/// 关键口径（硬规矩 12 的算术部分）：
///   · 闸门时刻 = 第 1 趟预估 × 放行比例 + 人工翻页准备秒数；
///   · 预估缺失（≤0）⇒ 不设闸门（宁可能点，不许把人卡住）；
///   · 算出 &lt; 1 秒 ⇒ 不设闸门；
///   · 按钮的**生效**闸门还要钳进 worker 的「等翻纸」超时之内（默认 600s，留 30s 余量）；
///   · 到点只放开按钮，**绝不**由时间自己发第 2 趟 —— 那是会话状态机的职责。
/// </summary>
public static class FlipGate
{
    /// <summary>默认放行比例：第 1 趟预估完成 50% 后允许点击。</summary>
    public const double DefaultRatio = 0.5;

    /// <summary>算出来小于该秒数的闸门没有意义，直接放行。</summary>
    public const double MinGateSeconds = 1.0;

    /// <summary>worker 等翻纸回执的默认上限（PrintWorker.FLIP_TIMEOUT_SEC）。</summary>
    public const int DefaultFlipTimeoutSeconds = 600;

    /// <summary>闸门要留在 worker 超时之前的安全余量：最后半分钟点下去仍然算数。</summary>
    public const double GateSafetyMarginSeconds = 30.0;

    /// <summary>「上一批第 2 趟还没出完」确认态的自动放行宽限（pass2_watch.GRACE_SEC）。</summary>
    public const double Prev2GraceSeconds = 30.0;

    /// <summary>
    /// 「▶ 继续打第 2 趟」最早可在第 1 趟第几秒启用（0 = 不设闸门）。
    /// 对应 Python <c>ManualDuplexDialog.flip_gate_at</c>。
    /// </summary>
    /// <param name="estimateSeconds">第 1 趟预估秒数；≤0 / NaN ⇒ 0。</param>
    /// <param name="ratio">放行比例；null ⇒ <see cref="DefaultRatio"/>，越界夹到 [0,1]。</param>
    /// <param name="extraSeconds">人工翻页准备秒数；负数按 0，NaN 按 0。</param>
    public static double Compute(double estimateSeconds, double? ratio = null, double extraSeconds = 0.0)
    {
        // Python: est = float(estimate or 0.0); if est <= 0: return 0.0
        // NaN 在两边都走「比较为假」的路径，最后 gate >= 1 为假 ⇒ 0，故这里不特殊处理 NaN。
        if (estimateSeconds <= 0)
        {
            return 0.0;
        }

        var r = ratio ?? DefaultRatio;
        r = Math.Clamp(r, 0.0, 1.0);

        // Python max(0.0, nan) == 0.0（比较为假返回第一个参数），.NET Math.Max(0, NaN) == NaN，
        // 所以 NaN 必须先归一，否则会算出 NaN 闸门。
        var x = double.IsNaN(extraSeconds) ? 0.0 : Math.Max(0.0, extraSeconds);

        var gate = estimateSeconds * r + x;
        return gate >= MinGateSeconds ? gate : 0.0;
    }

    /// <summary>
    /// 按钮的**生效**闸门：钳进 worker 的等翻纸超时之内（超时前 30 秒松手）。
    /// 对应 Python <c>_pass2_gate_at</c>（超时值 ≤0 时用默认 600）。
    /// </summary>
    public static double Effective(double gateAt, int flipTimeoutSeconds)
    {
        if (gateAt <= 0)
        {
            return 0.0;
        }

        var timeout = flipTimeoutSeconds > 0 ? flipTimeoutSeconds : DefaultFlipTimeoutSeconds;
        var cap = timeout - GateSafetyMarginSeconds;
        return cap > 0 ? Math.Min(gateAt, cap) : gateAt;
    }

    /// <summary>
    /// 距离放行还差几秒（≤0 = 已放行）。对应 Python <c>_pass2_gate_wait</c> 的算术部分；
    /// 「哪些态才上锁」由会话状态机决定。
    /// </summary>
    public static double Wait(double effectiveGate, double seenSeconds)
    {
        if (effectiveGate <= 0)
        {
            return 0.0;
        }

        var seen = double.IsNaN(seenSeconds) ? 0.0 : Math.Max(0.0, seenSeconds);
        return Math.Max(0.0, effectiveGate - seen);
    }

    /// <summary>
    /// 「✔ 确定上一个任务已完成」的放行时刻（0 = 不设闸门）。
    /// 对应 Python <c>_prev2_confirm_gate</c>：不加人工翻页准备时间，
    /// 且必须钳在自动放行时刻（预估 + 宽限）之前 1 秒，否则按钮永远按不动。
    /// </summary>
    public static double Prev2ConfirmGate(
        double estimateSeconds,
        double? ratio,
        double prevDeadlineSeconds)
    {
        var gate = Compute(estimateSeconds, ratio, 0.0);
        if (gate <= 0)
        {
            return 0.0;
        }

        if (prevDeadlineSeconds > 0)
        {
            gate = Math.Min(gate, Math.Max(0.0, prevDeadlineSeconds - 1.0));
        }

        return gate;
    }
}
