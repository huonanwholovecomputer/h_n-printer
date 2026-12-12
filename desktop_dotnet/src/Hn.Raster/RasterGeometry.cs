namespace Hn.Raster;

/// <summary>
/// 页尺寸 → 像素尺寸的**唯一口径**：`floor(pt × dpi / 72)`。
///
/// 为什么必须是 floor 而不是 round/ceil（2026-12-12 spike 实测，见
/// `docs/overnight_cs/spike-findings.md` §③）：
///   · PDFium（Docnet.Core）对 595×842pt @300dpi 给 2479×3508 = floor；
///   · 自造 597/598/599pt 三档证明它**不是 round**（597pt：2487.5 → 2487；598pt：2491.67 → 2491）；
///   · PyMuPDF 同页给 2480×3509 = ceil ⇒ 两侧结构上最多差 1px，**不能把 round 写成断言**。
///
/// 单位：入参是 PDF 点（1/72 英寸），不是像素；调用方不要自己再乘 72。
/// </summary>
public static class RasterGeometry
{
    /// <summary>允许的 DPI 下限（再低字会糊到无法核对页序）。</summary>
    public const double MinDpi = 36;

    /// <summary>允许的 DPI 上限（防误传 30000 之类把内存打爆：单页 300dpi A4 已 34.8 MB）。</summary>
    public const double MaxDpi = 1200;

    /// <summary>按 PDFium 口径算页面像素尺寸：<c>floor(widthPoints × dpi / 72)</c>。</summary>
    /// <param name="widthPoints">页宽（PDF 点）。</param>
    /// <param name="heightPoints">页高（PDF 点）。</param>
    /// <param name="dpi">目标分辨率。</param>
    public static (int Width, int Height) PixelSize(double widthPoints, double heightPoints, double dpi)
    {
        ValidateDpi(dpi);
        if (!(widthPoints > 0) || !(heightPoints > 0))
        {
            throw new ArgumentOutOfRangeException(
                nameof(widthPoints),
                $"页面尺寸必须为正（收到 {widthPoints}×{heightPoints} pt）");
        }

        return (ScaleToPixels(widthPoints, dpi), ScaleToPixels(heightPoints, dpi));
    }

    /// <summary>单边换算（与 <see cref="PixelSize"/> 同一口径）。</summary>
    public static int ScaleToPixels(double points, double dpi)
    {
        ValidateDpi(dpi);
        var pixels = Math.Floor(points * dpi / 72.0);
        if (pixels < 1)
        {
            throw new ArgumentOutOfRangeException(
                nameof(points),
                $"{points} pt @ {dpi} dpi 不足 1 像素");
        }

        return (int)pixels;
    }

    /// <summary>DPI 校验（渲染前先挡，避免花 50ms 才发现参数非法）。</summary>
    public static void ValidateDpi(double dpi)
    {
        if (double.IsNaN(dpi) || double.IsInfinity(dpi) || dpi < MinDpi || dpi > MaxDpi)
        {
            throw new ArgumentOutOfRangeException(
                nameof(dpi),
                $"dpi 必须在 [{MinDpi}, {MaxDpi}] 之间（收到 {dpi}）");
        }
    }
}
