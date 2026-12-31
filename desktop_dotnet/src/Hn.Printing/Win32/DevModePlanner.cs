using Hn.Printing.Win32;
using Hn.Core.Printing;

namespace Hn.Printing.Win32;

/// <summary>
/// DEVMODE 作业参数规划（纯函数，P1-02b/c）：在驱动返回的默认 DEVMODE 副本上写入双面/份数/颜色，
/// 只改内存缓冲（不改打印机默认设置），随后交给 CreateDC("WINSPOOL", ..., devmode)。
/// 双面：请求 on ⇒ 长边=VERTICAL(2)、短边=HORIZONTAL(3)；off ⇒ SIMPLEX(1)；
/// 纸张/方向由作业参数决定（对齐 Python DMPAPER_BY_NAME / orientation）：空或未知值不写对应字段、沿用驱动默认；
/// 默认 A4 纵向保持既有调用兼容（A4=9/A3=8/A5=11/LETTER=1/LEGAL=5/B5=13；物理横向由渲染器转 90° 铺满）；
/// 份数夹 1..99（真实后端传 1，份数已由展开的 sides 体现，避免双倍份数）；
/// 单色=MONOCHROME(1)/彩色=COLOR(2)；未知方向按长边。
/// </summary>
public static class DevModePlanner
{
    public static DevModeW Apply(
        DevModeW baseDevMode,
        bool duplexOn,
        string? duplexMode,
        int copies,
        bool monochrome,
        string? paper = "A4",
        string? orientation = "portrait",
        string? colorMode = null)
    {
        var dm = baseDevMode;
        if (dm.dmSize == 0)
        {
            dm.dmSize = (ushort)System.Runtime.InteropServices.Marshal.SizeOf<DevModeW>();
        }

        dm.dmFields |= DevModeConstants.DM_DUPLEX;
        if (!duplexOn)
        {
            dm.dmDuplex = DevModeConstants.DMDUP_SIMPLEX;
        }
        else
        {
            dm.dmDuplex = string.Equals((duplexMode ?? string.Empty).Trim(), "short-edge", StringComparison.OrdinalIgnoreCase)
                ? DevModeConstants.DMDUP_HORIZONTAL
                : DevModeConstants.DMDUP_VERTICAL;
        }

        dm.dmFields |= DevModeConstants.DM_COPIES;
        dm.u.Print.Copies = (short)Math.Clamp(copies, 1, 99);
        dm.dmFields |= DevModeConstants.DM_COLOR;
        // colorMode 非空时按三态覆盖：color ⇒ COLOR，grayscale/bw ⇒ MONOCHROME；空=沿用旧 bool 入参。
        var effectiveMonochrome = string.IsNullOrWhiteSpace(colorMode)
            ? monochrome
            : ColorModes.Normalize(colorMode) != ColorModes.Color;
        dm.dmColor = effectiveMonochrome ? DevModeConstants.DMCOLOR_MONOCHROME : DevModeConstants.DMCOLOR_COLOR;
        var paperCode = PaperCodeFor(paper);
        if (paperCode is not null)
        {
            dm.dmFields |= DevModeConstants.DM_PAPERSIZE;
            dm.u.Print.PaperSize = (short)paperCode.Value;
        }

        var orientationCode = OrientationCodeFor(orientation);
        if (orientationCode is not null)
        {
            dm.dmFields |= DevModeConstants.DM_ORIENTATION;
            dm.u.Print.Orientation = (short)orientationCode.Value;
        }

        return dm;
    }

    /// <summary>与 Python normalize_paper_name 同口径：去空白/转大写，支持 A4(210x297)/A4纸；未知或空返回 null（不设字段）。</summary>
    public static uint? PaperCodeFor(string? paper)
    {
        var raw = (paper ?? string.Empty).Trim().ToUpperInvariant().Replace(" ", string.Empty);
        if (raw.Length == 0)
        {
            return null;
        }

        foreach (var (name, code) in new[]
                 {
                     ("A4", DevModeConstants.DMPAPER_A4),
                     ("A3", DevModeConstants.DMPAPER_A3),
                     ("A5", DevModeConstants.DMPAPER_A5),
                     ("LETTER", DevModeConstants.DMPAPER_LETTER),
                     ("LEGAL", DevModeConstants.DMPAPER_LEGAL),
                     ("B5", DevModeConstants.DMPAPER_B5),
                 })
        {
            if (raw == name || raw.StartsWith(name + "(", StringComparison.Ordinal)
                || raw.StartsWith(name + "（", StringComparison.Ordinal)
                || raw.StartsWith(name + "纸", StringComparison.Ordinal))
            {
                return code;
            }
        }

        return null;
    }

    public static int? OrientationCodeFor(string? orientation)
    {
        var raw = (orientation ?? string.Empty).Trim().ToLowerInvariant();
        return raw switch
        {
            "portrait" => DevModeConstants.DMORIENT_PORTRAIT,
            "landscape" => DevModeConstants.DMORIENT_LANDSCAPE,
            _ => null,
        };
    }

    public static bool LongEdgeDuplex(bool duplexOn, string? duplexMode) =>
        duplexOn && !string.Equals((duplexMode ?? string.Empty).Trim(), "short-edge", StringComparison.OrdinalIgnoreCase);
}
