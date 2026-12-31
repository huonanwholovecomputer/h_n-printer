using System.IO;
using Hn.Core.Printing;
using Hn.Printing;
using Hn.Raster;

namespace Hn.Desktop.Diagnostics;

/// <summary>
/// 真实 WinGdi 作业的逐面帧提供器：首次调用时（BeginJob 之后）读取
/// <see cref="WinGdiPrintBackend.DeviceMetrics"/>，按设备原生 DPI / 可打印区建立
/// <see cref="RasterFrameSource"/>；空白占位页返回 null；Dispose 释放 PDFium 文档。
/// 由调用方（ChunkedPrintOrchestrator）在每面送纸后立即 Dispose 返回的帧，不跨页持有。
/// </summary>
internal sealed class DeviceFrameSource : IDisposable
{
    private readonly WinGdiPrintBackend _backend;
    private readonly string _pdfPath;
    private readonly bool _monochrome;
    private readonly string _colorMode;
    private readonly string _printerName;
    private readonly TextWriter _writer;
    private RasterFrameSource? _frames;
    private bool _disposed;

    public DeviceFrameSource(
        WinGdiPrintBackend backend,
        string pdfPath,
        bool monochrome,
        string printerName,
        TextWriter writer,
        string? colorMode = null)
    {
        _backend = backend ?? throw new ArgumentNullException(nameof(backend));
        _pdfPath = pdfPath ?? throw new ArgumentNullException(nameof(pdfPath));
        // 显式 ColorMode 优先；旧调用只给 monochrome=false 时按彩色兼容。
        _colorMode = string.IsNullOrWhiteSpace(colorMode)
            ? (monochrome ? ColorModes.Grayscale : ColorModes.Color)
            : ColorModes.Normalize(colorMode);
        _monochrome = _colorMode != ColorModes.Color;
        _printerName = printerName ?? string.Empty;
        _writer = writer ?? throw new ArgumentNullException(nameof(writer));
    }

    /// <summary>设备原生 DPI（首次 GetFrame 成功建立渲染器后才有值）。</summary>
    public int Dpi { get; private set; }

    public RenderedPrintFrame? GetFrame(PrintSide side)
    {
        ArgumentNullException.ThrowIfNull(side);
        if (_disposed)
        {
            throw new ObjectDisposedException(nameof(DeviceFrameSource));
        }

        if (side.BlankPlaceholder)
        {
            return null;
        }

        if (_frames is null)
        {
            var metrics = _backend.DeviceMetrics
                ?? throw new PrintBackendException(PrintErrorCodes.RenderFailed, "设备度量在 BeginJob 之后仍不可用");
            if (metrics.DpiX != metrics.DpiY)
            {
                throw new PrintBackendException(
                    PrintErrorCodes.RenderFailed,
                    $"设备 X/Y DPI 不一致（{metrics.DpiX}/{metrics.DpiY}），当前渲染器只支持等比 DPI");
            }

            Dpi = metrics.DpiX;
            _frames = new RasterFrameSource(_pdfPath, new PrintRasterSettings
            {
                Dpi = metrics.DpiX,
                PrintableWidth = metrics.PrintableWidth,
                PrintableHeight = metrics.PrintableHeight,
                MonochromeDevice = _monochrome,
                ColorMode = _colorMode,
            });
            _writer.WriteLine(
                $"PRINT DEVICE backend=win-gdi printer=\"{_printerName}\" dpi={metrics.DpiX} "
                + $"printable={metrics.PrintableWidth}x{metrics.PrintableHeight} monochrome={_monochrome} color={_colorMode}");
            _writer.Flush();
        }

        return _frames.Render(side);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _frames?.Dispose();
    }
}
