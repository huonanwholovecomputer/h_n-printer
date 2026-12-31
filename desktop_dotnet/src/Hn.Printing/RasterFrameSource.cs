using System.Runtime.InteropServices;
using Hn.Core.Printing;
using Hn.Raster;

namespace Hn.Printing;

/// <summary>真实打印渲染参数（设备原生 DPI/可打印区；P1-02b）。</summary>
public sealed record PrintRasterSettings
{
    public double Dpi { get; init; } = 600;
    public int PrintableWidth { get; init; } = 4960;
    public int PrintableHeight { get; init; } = 7015;
    public bool MonochromeDevice { get; init; } = true;
    /// <summary>颜色模式：grayscale(默认)/bw/color；逐面 PrintSide.ColorMode 非空时优先。</summary>
    public string ColorMode { get; init; } = ColorModes.Default;
    public bool LandscapeFill { get; init; } = true;
    public int DpiCap { get; init; }
    public int PixelLimit { get; init; }
    public string ScaleMode { get; init; } = RasterPlanner.ScaleFit;
    public double ScalePercent { get; init; } = RasterPlanner.ScalePercentDefault;
}

/// <summary>
/// 原生 PDF 页 → 可直接送 GDI DC 的打印帧（P1-02b 完整连接）：
///   · 规划：RasterPlanner.PlanPageDraw（设备 DPI 1:1、fit/actual/percent、横页 90°、dpiCap/pixelLimit）；
///   · 三色模式（PrintSide.ColorMode 优先于 Settings.ColorMode，默认 grayscale）：
///       grayscale：黑白机按对象判定自适应硬阈值/抖动，渲染到 8bit 灰度表面后量化 1bit；
///                  彩色机渲染 BGRA 后按 ITU-R 601 反饱和（R=G=B 无彩，仍为 BGRA32）；
///       bw：任意设备强制硬阈值 1bit（不因图片/彩色内容切抖动）；
///       color：彩色机原生 BGRA 真彩；黑白机安全降级为抖动 1bit；
///   · 旋转：横页 90° 与手动第 2 趟 180° 合并后由 PDFium 直接渲染到最终方向（不生成 PNG 中间文件）；
///   · 每帧 Dispose 立即释放非托管缓冲，不跨页持有 pix/Dib；本类只缓存页尺寸，不缓存位图。
/// </summary>
public sealed class RasterFrameSource : IDisposable
{
    private readonly PdfiumGrayDocument _document;
    private readonly PrintRasterSettings _settings;
    private readonly Dictionary<int, (float WidthPoints, float HeightPoints)> _pageSizes = new();
    private bool _disposed;

    public RasterFrameSource(string pdfPath, PrintRasterSettings? settings = null)
    {
        if (string.IsNullOrWhiteSpace(pdfPath) || !File.Exists(pdfPath))
        {
            throw new FileNotFoundException($"PDF 不存在：{pdfPath}", pdfPath);
        }

        _settings = settings ?? new PrintRasterSettings();
        RasterGeometry.ValidateDpi(_settings.Dpi);
        if (_settings.PrintableWidth <= 0 || _settings.PrintableHeight <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(settings), "可打印区宽高必须为正");
        }

        if (_settings.DpiCap < 0 || _settings.PixelLimit < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(settings), "dpiCap/pixelLimit 不得为负");
        }

        _document = new PdfiumGrayDocument(pdfPath);
    }

    public int PageCount => _document.PageCount;

    /// <summary>渲染一面；空白占位页返回 null（不测覆盖率、不出位图）。返回帧由调用方在 PrintPage 后 Dispose。</summary>
    public RenderedPrintFrame? Render(PrintSide side)
    {
        ArgumentNullException.ThrowIfNull(side);
        if (_disposed)
        {
            throw new ObjectDisposedException(nameof(RasterFrameSource));
        }

        if (side.BlankPlaceholder)
        {
            return null;
        }

        var pageNumber = side.PageNumber!.Value;
        if (pageNumber < 1 || pageNumber > _document.PageCount)
        {
            throw new PrintBackendException(PrintErrorCodes.RenderFailed, $"页码 {pageNumber} 超出 1..{_document.PageCount}");
        }

        var pageIndex = pageNumber - 1;
        if (!_pageSizes.TryGetValue(pageIndex, out var size))
        {
            if (!_document.TryGetPageSize(pageIndex, out var w, out var h))
            {
                throw new PrintBackendException(PrintErrorCodes.RenderFailed, $"读取第 {pageNumber} 页尺寸失败");
            }

            size = (w, h);
            _pageSizes[pageIndex] = size;
        }

        var plan = RasterPlanner.PlanPageDraw(
            size.WidthPoints,
            size.HeightPoints,
            _settings.Dpi,
            _settings.Dpi,
            _settings.PrintableWidth,
            _settings.PrintableHeight,
            _settings.LandscapeFill,
            _settings.DpiCap,
            _settings.PixelLimit,
            _settings.ScaleMode,
            _settings.ScalePercent);
        var rotation = (plan.Angle + (int)side.Rotation) % 360;
        if (side.Rotation is PrintRotation.Rotate90 or PrintRotation.Rotate270)
        {
            throw new PrintBackendException(PrintErrorCodes.RenderFailed, $"槽位旋转只支持 0/180（横页 90° 由规划器处理），收到 {side.Rotation}");
        }

        var colorMode = ColorModes.Normalize(string.IsNullOrWhiteSpace(side.ColorMode) ? _settings.ColorMode : side.ColorMode);
        if (_settings.MonochromeDevice)
        {
            return RenderMonochrome(pageIndex, plan, rotation, ComputeVisibleBox(plan, rotation), colorMode);
        }

        return colorMode switch
        {
            ColorModes.Bw => RenderMonochrome(pageIndex, plan, rotation, ComputeVisibleBox(plan, rotation), colorMode),
            ColorModes.Color => RenderColor(pageIndex, plan, rotation, ComputeVisibleBox(plan, rotation)),
            _ => RenderGrayscaleOnColorDevice(pageIndex, plan, rotation, ComputeVisibleBox(plan, rotation)),
        };
    }

    /// <summary>
    /// 旋转前渲染尺寸 + visible_image_box 换算可见裁剪盒，再映射到最终旋转后的表面坐标。
    /// 旋转只改变像素位置，不改变灰度均值；覆盖率始终在灰度量化/抖动之前统计。
    /// </summary>
    private (int Left, int Top, int Right, int Bottom)? ComputeVisibleBox(PageDrawPlan plan, int rotationDegrees)
    {
        var rotated90 = plan.Angle == 90;
        var preWidth = rotated90 ? plan.RenderHeight : plan.RenderWidth;
        var preHeight = rotated90 ? plan.RenderWidth : plan.RenderHeight;
        var box = InkCoverage.VisibleImageBox(
            preWidth,
            preHeight,
            plan.DrawWidth,
            plan.DrawHeight,
            _settings.PrintableWidth,
            _settings.PrintableHeight,
            rotated90);
        if (box is null)
        {
            return null;
        }

        var (l, t, r, b) = box.Value;
        // FPDF_RenderPageBitmap 的 rotate 为顺时针 90° 倍数；把未旋转位图的矩形映射到旋转后的表面。
        return (rotationDegrees % 360) switch
        {
            0 => (l, t, r, b),
            90 => (preHeight - b, l, preHeight - t, r),
            180 => (preWidth - r, preHeight - b, preWidth - l, preHeight - t),
            270 => (t, preWidth - r, b, preWidth - l),
            _ => null,
        };
    }

    private RenderedPrintFrame RenderMonochrome(
        int pageIndex,
        PageDrawPlan plan,
        int rotation,
        (int Left, int Top, int Right, int Bottom)? coverageBox,
        string colorMode)
    {
        MonochromeRenderChoice choice;
        if (colorMode == ColorModes.Bw)
        {
            // bw：强制硬阈值 1bit，不因图片/彩色内容切抖动。
            choice = MonochromeRenderChoice.GrayHardMono1;
        }
        else if (colorMode == ColorModes.Color)
        {
            // 黑白机选 color：安全降级为抖动 1bit（Python 同口径）。
            choice = MonochromeRenderChoice.GrayDitherMono1;
        }
        else
        {
            var summary = _document.InspectObjects(pageIndex);
            var needsDither = RasterPlanner.PageNeedsDither(
                summary.ImageCount > 0,
                summary.NonBlackText,
                summary.NonBlackFill,
                summary.NonBlackStroke,
                summary.ShadingCount > 0);
            choice = RasterPlanner.ChooseColorMode(true, needsDither);
        }

        using var gray = new PdfiumGraySurface(plan.RenderWidth, plan.RenderHeight);
        _document.RenderPage(pageIndex, gray, rotation);
        var coverage = coverageBox is { } cb
            ? gray.CoverageMilliCore(cb.Left, cb.Top, cb.Right, cb.Bottom)
            : 0;
        var monoStride = PdfiumGraySurface.Mono1Stride(plan.RenderWidth);
        var bytes = (long)monoStride * plan.RenderHeight;
        if (bytes > int.MaxValue)
        {
            throw new PrintBackendException(PrintErrorCodes.RenderFailed, $"1bit 页面缓冲过大：{bytes} 字节");
        }

        var buffer = Marshal.AllocHGlobal((int)bytes);
        try
        {
            if (choice == MonochromeRenderChoice.GrayDitherMono1)
            {
                gray.QuantizeDitherToMono1(buffer, monoStride, 128);
            }
            else
            {
                gray.QuantizeHardToMono1(buffer, monoStride, PdfiumGraySurface.MonoThreshold);
            }
        }
        catch
        {
            Marshal.FreeHGlobal(buffer);
            throw;
        }

        return new RenderedPrintFrame(
            buffer,
            plan.RenderWidth,
            plan.RenderHeight,
            monoStride,
            1,
            PrintBitmapFormat.Mono1,
            plan.DrawWidth,
            plan.DrawHeight,
            () => Marshal.FreeHGlobal(buffer),
            coverage);
    }

    /// <summary>
    /// 彩色机 + grayscale：先按 BGRA 渲染真彩再按 ITU-R 601 亮度反饱和为 R=G=B（8bit 灰度语义，
    /// 输出仍为 BGRA32 供 GDI 直送，无任何彩色分量；对齐 Python 彩色设备 grayscale 的语义）。
    /// </summary>
    private RenderedPrintFrame RenderGrayscaleOnColorDevice(
        int pageIndex,
        PageDrawPlan plan,
        int rotation,
        (int Left, int Top, int Right, int Bottom)? coverageBox)
    {
        var surface = new PdfiumBgraSurface(plan.RenderWidth, plan.RenderHeight);
        try
        {
            _document.RenderPage(pageIndex, surface, rotation);
            surface.DesaturateToLuminance();
            var coverage = coverageBox is { } cb
                ? surface.CoverageMilliCore(cb.Left, cb.Top, cb.Right, cb.Bottom)
                : 0;
            return new RenderedPrintFrame(
                surface.BufferAddress,
                plan.RenderWidth,
                plan.RenderHeight,
                surface.Stride,
                32,
                PrintBitmapFormat.Bgra32,
                plan.DrawWidth,
                plan.DrawHeight,
                surface.Dispose,
                coverage);
        }
        catch
        {
            surface.Dispose();
            throw;
        }
    }

    private RenderedPrintFrame RenderColor(
        int pageIndex,
        PageDrawPlan plan,
        int rotation,
        (int Left, int Top, int Right, int Bottom)? coverageBox)
    {
        var surface = new PdfiumBgraSurface(plan.RenderWidth, plan.RenderHeight);
        try
        {
            _document.RenderPage(pageIndex, surface, rotation);
            var coverage = coverageBox is { } cb
                ? surface.CoverageMilliCore(cb.Left, cb.Top, cb.Right, cb.Bottom)
                : 0;
            return new RenderedPrintFrame(
                surface.BufferAddress,
                plan.RenderWidth,
                plan.RenderHeight,
                surface.Stride,
                32,
                PrintBitmapFormat.Bgra32,
                plan.DrawWidth,
                plan.DrawHeight,
                surface.Dispose,
                coverage);
        }
        catch
        {
            surface.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _document.Dispose();
    }
}
