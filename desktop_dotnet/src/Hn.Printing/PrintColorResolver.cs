using Hn.Core.Printing;

namespace Hn.Printing;

/// <summary>
/// 三色模式公共解析（grayscale/bw/color）：
///   · 显式 color / bw 永远优先；
///   · grayscale 且旧 Monochrome=false（兼容旧调用方未填 ColorMode 直接要彩色）⇒ color；
///   · 其余 ⇒ grayscale（默认）。
/// 与 PrintSprintJob 的“有效颜色规则”一致，供 PrintJobSpec/PrintSequenceOptions/协调器共用。
/// </summary>
public static class PrintColorResolver
{
    public static string Normalize(string? colorMode) => ColorModes.Normalize(colorMode);

    public static string Effective(string? colorMode, bool legacyMonochrome)
    {
        var normalized = ColorModes.Normalize(colorMode);
        return normalized switch
        {
            ColorModes.Color => ColorModes.Color,
            ColorModes.Bw => ColorModes.Bw,
            _ => legacyMonochrome ? ColorModes.Grayscale : ColorModes.Color,
        };
    }

    /// <summary>无逐面渲染帧时的 fallback 位图格式/位深（RecordOnly/影子/缺帧审计口径）。</summary>
    public static (PrintBitmapFormat Format, int BitsPerPixel) FallbackFormat(string? effectiveColorMode, bool monochromeSide)
    {
        return ColorModes.Normalize(effectiveColorMode) switch
        {
            ColorModes.Color => (PrintBitmapFormat.Bgra32, 32),
            ColorModes.Bw => (PrintBitmapFormat.Mono1, 1),
            _ => monochromeSide ? (PrintBitmapFormat.Mono1, 1) : (PrintBitmapFormat.Gray8, 8),
        };
    }
}
