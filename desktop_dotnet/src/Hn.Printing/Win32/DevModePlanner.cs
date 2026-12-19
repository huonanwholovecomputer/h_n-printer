using Hn.Printing.Win32;

namespace Hn.Printing.Win32;

/// <summary>
/// DEVMODE 作业参数规划（纯函数，P1-02b/c）：在驱动返回的默认 DEVMODE 副本上写入双面/份数/颜色，
/// 只改内存缓冲（不改打印机默认设置），随后交给 CreateDC("WINSPOOL", ..., devmode)。
/// 双面：请求 on ⇒ 长边=VERTICAL(2)、短边=HORIZONTAL(3)；off ⇒ SIMPLEX(1)；
/// 纸张/方向固定 A4 纵向（DMPAPER_A4=9 / DMORIENT_PORTRAIT=1，物理横向由渲染器转 90° 铺满）；
/// 份数夹 1..99（真实后端传 1，份数已由展开的 sides 体现，避免双倍份数）；
/// 单色=MONOCHROME(1)/彩色=COLOR(2)；未知方向按长边。
/// </summary>
public static class DevModePlanner
{
    public static DevModeW Apply(DevModeW baseDevMode, bool duplexOn, string? duplexMode, int copies, bool monochrome)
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
        dm.dmColor = monochrome ? DevModeConstants.DMCOLOR_MONOCHROME : DevModeConstants.DMCOLOR_COLOR;
        dm.dmFields |= DevModeConstants.DM_PAPERSIZE | DevModeConstants.DM_ORIENTATION;
        dm.u.Print.PaperSize = (short)DevModeConstants.DMPAPER_A4;
        dm.u.Print.Orientation = (short)DevModeConstants.DMORIENT_PORTRAIT;
        return dm;
    }

    public static bool LongEdgeDuplex(bool duplexOn, string? duplexMode) =>
        duplexOn && !string.Equals((duplexMode ?? string.Empty).Trim(), "short-edge", StringComparison.OrdinalIgnoreCase);
}
