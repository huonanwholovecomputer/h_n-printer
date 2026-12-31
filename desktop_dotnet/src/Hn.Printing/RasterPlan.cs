namespace Hn.Printing;

/// <summary>一页的物理绘制框与位图渲染分辨率（像素）；Capped=true 表示因 dpi 上限/像素上限主动降了分辨率。</summary>
public sealed record RasterPlan(
    int DrawWidth,
    int DrawHeight,
    int RenderWidth,
    int RenderHeight,
    bool Capped);

/// <summary>一页最终摆放：Angle ∈ {0,90}，其余是转置后的尺寸。</summary>
public sealed record PageDrawPlan(
    int Angle,
    RasterPlan Raster)
{
    public int DrawWidth => Raster.DrawWidth;
    public int DrawHeight => Raster.DrawHeight;
    public int RenderWidth => Raster.RenderWidth;
    public int RenderHeight => Raster.RenderHeight;
    public bool Capped => Raster.Capped;
}

public enum MonochromeRenderChoice
{
    /// <summary>彩色机：渲 RGB 24bit。</summary>
    ColorRgb,
    /// <summary>彩色机 + grayscale：灰度 8bit 语义，输出等值 R=G=B（无彩）。</summary>
    GrayscaleRgb,
    /// <summary>黑白机 + 纯黑文字/线条：8bit 灰度 → 1bit 硬阈值 136。</summary>
    GrayHardMono1,
    /// <summary>黑白机 + 图片/非黑文字/灰底纹/彩填充/Shading：8bit 灰度 → 1bit Floyd–Steinberg 抖动。</summary>
    GrayDitherMono1,
}

/// <summary>
/// 渲染规划纯逻辑（P1-02b，逐行对齐 Python <c>pdf_printer.plan_page_raster/plan_page_draw/normalize_scale/_page_needs_dither</c>）：
/// 按设备原生 DPI 1:1 算物理像素、fit/actual/percent 缩放、横页转 90° 铺满纵向可打印区、
/// dpi_cap 与单页像素上限保护；不确定缩放用 banker's rounding（与 Python round 一致）。
/// </summary>
public static class RasterPlanner
{
    public const string ScaleFit = "fit";
    public const string ScaleActual = "actual";
    public const string ScalePercent = "percent";
    public const int ScalePercentMin = 10;
    public const int ScalePercentMax = 400;
    public const int ScalePercentDefault = 100;

    public static (string Mode, int Percent) NormalizeScale(string? mode, double? percent)
    {
        var m = (mode ?? string.Empty).Trim().ToLowerInvariant();
        if (m is not (ScaleFit or ScaleActual or ScalePercent))
        {
            m = ScaleFit;
        }

        var p = ScalePercentDefault;
        if (percent is double value && !double.IsNaN(value) && !double.IsInfinity(value))
        {
            p = (int)Math.Round(value, MidpointRounding.ToEven);
        }

        return (m, Math.Clamp(p, ScalePercentMin, ScalePercentMax));
    }

    public static double? ScaleFactor(string? mode, double? percent)
    {
        var (m, p) = NormalizeScale(mode, percent);
        return m switch
        {
            ScaleActual => 1.0,
            ScalePercent => p / 100.0,
            _ => null,
        };
    }

    public static string DescribeScale(string? mode, double? percent)
    {
        var (m, p) = NormalizeScale(mode, percent);
        return m switch
        {
            ScaleActual => "实际大小（100%）",
            ScalePercent => $"自定义缩放 {p}%",
            _ => "调整为可打印区域大小",
        };
    }

    /// <summary>
    /// 返回 (draw_w, draw_h, render_w, render_h, capped)。draw_* 是页面在设备物理像素上的贴图矩形；
    /// render_* 是实际让渲染器出图的像素；默认相等=1:1 零重采样。fit 只缩不放；actual/percent 可超可打印区（由调用方居中裁剪）。
    /// </summary>
    public static RasterPlan PlanPageRaster(
        double pageWidthPts,
        double pageHeightPts,
        double nativeDpiX,
        double nativeDpiY,
        int printableWidth,
        int printableHeight,
        int dpiCap = 0,
        int pixelLimit = 0,
        string? scaleMode = ScaleFit,
        double scalePercent = ScalePercentDefault)
    {
        var devW = pageWidthPts * nativeDpiX / 72.0;
        var devH = pageHeightPts * nativeDpiY / 72.0;
        if (printableWidth <= 0 || printableHeight <= 0)
        {
            printableWidth = Math.Max(1, (int)Math.Round(devW, MidpointRounding.ToEven));
            printableHeight = Math.Max(1, (int)Math.Round(devH, MidpointRounding.ToEven));
        }

        var factor = ScaleFactor(scaleMode, scalePercent);
        if (factor is null)
        {
            factor = Math.Min(1.0, Math.Min(printableWidth / Math.Max(1.0, devW), printableHeight / Math.Max(1.0, devH)));
        }

        var drawW = Math.Max(1, (int)Math.Round(devW * factor.Value, MidpointRounding.ToEven));
        var drawH = Math.Max(1, (int)Math.Round(devH * factor.Value, MidpointRounding.ToEven));
        var renderW = drawW;
        var renderH = drawH;
        var capped = false;

        if (dpiCap > 0)
        {
            var capW = Math.Max(1, (int)Math.Round(pageWidthPts * dpiCap / 72.0, MidpointRounding.ToEven));
            var capH = Math.Max(1, (int)Math.Round(pageHeightPts * dpiCap / 72.0, MidpointRounding.ToEven));
            if (capW < drawW || capH < drawH)
            {
                renderW = capW;
                renderH = capH;
                capped = true;
            }
        }

        if (pixelLimit > 0 && (long)renderW * renderH > pixelLimit)
        {
            var k = Math.Sqrt(pixelLimit / (double)((long)renderW * renderH));
            renderW = Math.Max(1, (int)(renderW * k));
            renderH = Math.Max(1, (int)(renderH * k));
            capped = true;
        }

        return new RasterPlan(drawW, drawH, renderW, renderH, capped);
    }

    /// <summary>
    /// 横页 + 竖纸（或竖页 + 横纸）且 landscape_fill=true ⇒ Angle=90（转完按转置尺寸规划，
    /// 与手动双面第 2 趟 180° 是独立两件事）。
    /// </summary>
    public static PageDrawPlan PlanPageDraw(
        double pageWidthPts,
        double pageHeightPts,
        double nativeDpiX,
        double nativeDpiY,
        int printableWidth,
        int printableHeight,
        bool landscapeFill = true,
        int dpiCap = 0,
        int pixelLimit = 0,
        string? scaleMode = ScaleFit,
        double scalePercent = ScalePercentDefault)
    {
        var paperPortrait = printableWidth <= printableHeight;
        var pageLandscape = pageWidthPts > pageHeightPts;
        var angle = landscapeFill && pageLandscape == paperPortrait ? 90 : 0;
        var effW = angle == 90 ? pageHeightPts : pageWidthPts;
        var effH = angle == 90 ? pageWidthPts : pageHeightPts;
        var raster = PlanPageRaster(effW, effH, nativeDpiX, nativeDpiY, printableWidth, printableHeight,
            dpiCap, pixelLimit, scaleMode, scalePercent);
        return new PageDrawPlan(angle, raster);
    }

    /// <summary>页需要抖动 = 图片 OR 非黑文字 OR 非黑填充 OR 非黑描边 OR shading（CAD 0 宽细线黑描边不算）。</summary>
    public static bool PageNeedsDither(
        bool hasImage,
        bool hasNonBlackText,
        bool hasNonBlackFill,
        bool hasNonBlackStroke,
        bool hasShading) =>
        hasImage || hasNonBlackText || hasNonBlackFill || hasNonBlackStroke || hasShading;

    public static MonochromeRenderChoice ChooseColorMode(bool monochromeDevice, bool needsDither)
    {
        if (!monochromeDevice)
        {
            return MonochromeRenderChoice.ColorRgb;
        }

        return needsDither ? MonochromeRenderChoice.GrayDitherMono1 : MonochromeRenderChoice.GrayHardMono1;
    }

    /// <summary>
    /// 三态颜色规划（对齐 Python pdf_printer 逐面颜色分支）：
    ///   · bw：任意设备都强制硬阈值 1bit（不抖动）；
    ///   · color：彩色机 RGB/BGRA，黑白机降级为抖动 1bit；
    ///   · grayscale：黑白机沿用 NeedsDither 自适应（抖动/硬阈值），彩色机输出 8bit 灰度等值 RGB。
    /// </summary>
    public static MonochromeRenderChoice ChooseColorMode(bool monochromeDevice, bool needsDither, string? colorMode)
    {
        var mode = Hn.Core.Printing.ColorModes.Normalize(colorMode);
        if (!monochromeDevice)
        {
            return mode switch
            {
                Hn.Core.Printing.ColorModes.Color => MonochromeRenderChoice.ColorRgb,
                Hn.Core.Printing.ColorModes.Bw => MonochromeRenderChoice.GrayHardMono1,
                _ => MonochromeRenderChoice.GrayscaleRgb,
            };
        }

        return mode switch
        {
            Hn.Core.Printing.ColorModes.Bw => MonochromeRenderChoice.GrayHardMono1,
            Hn.Core.Printing.ColorModes.Color => MonochromeRenderChoice.GrayDitherMono1,
            _ => needsDither ? MonochromeRenderChoice.GrayDitherMono1 : MonochromeRenderChoice.GrayHardMono1,
        };
    }
}
