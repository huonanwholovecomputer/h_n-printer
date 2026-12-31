using Hn.Core.Printing;

namespace Hn.Persistence;

/// <summary>
/// 颜色模式持久化策略 —— 对齐 Python <c>printer_config.py</c> 的
/// <c>normalize_printer_color_mode</c> / <c>effective_default_color_mode</c>：
///   · 队列档案覆写只接受 ""(跟随全局) / "grayscale" / "bw" / "color"，非法归一为 ""；
///   · 新任务实际生效：队列覆写 &gt; 全局默认任务参数 &gt; grayscale。
/// </summary>
public static class PrinterColorPolicy
{
    public static string NormalizeOverride(string? value)
    {
        var raw = (value ?? string.Empty).Trim().ToLowerInvariant();
        return raw is ColorModes.Grayscale or ColorModes.Bw or ColorModes.Color ? raw : string.Empty;
    }

    public static string EffectiveDefaultColorMode(DefaultTaskOptions? options, PrinterProfile? profile)
    {
        var own = profile is null ? string.Empty : NormalizeOverride(profile.DefaultColorMode);
        if (own.Length > 0)
        {
            return own;
        }

        return options is null ? ColorModes.Default : ColorModes.Normalize(options.ColorMode);
    }
}
