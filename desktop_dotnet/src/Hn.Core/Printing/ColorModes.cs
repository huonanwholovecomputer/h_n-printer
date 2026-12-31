namespace Hn.Core.Printing;

/// <summary>
/// 颜色模式归一 —— 逐字镜像 <c>local_print_tool/printer_config.py</c> 的
/// <c>COLOR_MODES</c> / <c>normalize_color_mode</c> / <c>is_color_mode</c>：
/// <c>grayscale</c>（灰度，默认）| <c>bw</c>（纯黑白）| <c>color</c>（彩色）。
/// 别名 <c>mono</c>/<c>gray</c>/<c>grey</c>/<c>auto</c>/空串以及任何非法值一律回落 <c>grayscale</c>。
/// </summary>
public static class ColorModes
{
    public const string Grayscale = "grayscale";
    public const string Bw = "bw";
    public const string Color = "color";
    public const string Default = "grayscale";

    /// <summary>合法颜色模式（顺序与 Python <c>COLOR_MODES</c> 一致）。</summary>
    public static readonly IReadOnlyList<string> Choices = new[] { Grayscale, Bw, Color };

    public static string Normalize(string? value)
    {
        var raw = (value ?? string.Empty).Trim().ToLowerInvariant();
        return raw switch
        {
            Grayscale or Bw or Color => raw,
            _ => Default,
        };
    }

    public static bool IsColor(string? value) => Normalize(value) == Color;

    public static bool IsBw(string? value) => Normalize(value) == Bw;
}
