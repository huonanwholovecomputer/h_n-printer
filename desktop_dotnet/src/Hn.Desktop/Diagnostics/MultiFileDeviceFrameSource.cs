using System.IO;
using Hn.Core.Printing;
using Hn.Printing;
using Hn.Raster;

namespace Hn.Desktop.Diagnostics;

/// <summary>
/// 多 PDF 批次的真实 WinGdi 逐面帧提供器：按 <see cref="PrintSide.Label"/> 在「标签 → PDF 路径」
/// 映射里取对应文件，每个文件懒建自己的 <see cref="RasterFrameSource"/>（共用设备 DPI/可打印区），
/// 逐面 Render 后立即返回给上层、不跨页持有；Dispose 释放全部 PDFium 文档。
/// 仅用于本机批处理诊断命令（空白页率拆单/攒批等），不改变单文件打印路径。
/// </summary>
internal sealed class MultiFileDeviceFrameSource : IDisposable
{
    private readonly WinGdiPrintBackend _backend;
    private readonly IReadOnlyDictionary<string, string> _pdfByLabel;
    private readonly bool _monochrome;
    private readonly string _colorMode;
    private readonly string _printerName;
    private readonly TextWriter _writer;
    private readonly Dictionary<string, RasterFrameSource> _framesByLabel = new(StringComparer.Ordinal);
    private PrintDeviceMetrics? _metrics;
    private bool _disposed;

    public MultiFileDeviceFrameSource(
        WinGdiPrintBackend backend,
        IReadOnlyDictionary<string, string> pdfByLabel,
        bool monochrome,
        string printerName,
        TextWriter writer,
        string? colorMode = null)
    {
        _backend = backend ?? throw new ArgumentNullException(nameof(backend));
        _pdfByLabel = pdfByLabel ?? throw new ArgumentNullException(nameof(pdfByLabel));
        _colorMode = string.IsNullOrWhiteSpace(colorMode)
            ? (monochrome ? ColorModes.Grayscale : ColorModes.Color)
            : ColorModes.Normalize(colorMode);
        _monochrome = _colorMode != ColorModes.Color;
        _printerName = printerName ?? string.Empty;
        _writer = writer ?? throw new ArgumentNullException(nameof(writer));
    }

    public int Dpi { get; private set; }

    public RenderedPrintFrame? GetFrame(PrintSide side)
    {
        ArgumentNullException.ThrowIfNull(side);
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (side.BlankPlaceholder)
        {
            return null;
        }

        if (_metrics is null)
        {
            var metrics = _backend.DeviceMetrics
                ?? throw new PrintBackendException(PrintErrorCodes.RenderFailed, "设备度量在 BeginJob 之后仍不可用");
            if (metrics.DpiX != metrics.DpiY)
            {
                throw new PrintBackendException(
                    PrintErrorCodes.RenderFailed,
                    $"设备 X/Y DPI 不一致（{metrics.DpiX}/{metrics.DpiY}），当前渲染器只支持等比 DPI");
            }

            _metrics = metrics;
            Dpi = metrics.DpiX;
            _writer.WriteLine(
                $"PRINT DEVICE backend=win-gdi printer=\"{_printerName}\" dpi={metrics.DpiX} "
                + $"printable={metrics.PrintableWidth}x{metrics.PrintableHeight} monochrome={_monochrome} color={_colorMode}");
            _writer.Flush();
        }

        if (!_pdfByLabel.TryGetValue(side.Label ?? string.Empty, out var pdfPath))
        {
            throw new PrintBackendException(
                PrintErrorCodes.RenderFailed,
                $"批次帧源找不到标签「{side.Label}」对应的 PDF");
        }

        if (!_framesByLabel.TryGetValue(side.Label!, out var frames))
        {
            frames = new RasterFrameSource(pdfPath, new PrintRasterSettings
            {
                Dpi = _metrics.DpiX,
                PrintableWidth = _metrics.PrintableWidth,
                PrintableHeight = _metrics.PrintableHeight,
                MonochromeDevice = _monochrome,
                ColorMode = _colorMode,
            });
            _framesByLabel[side.Label!] = frames;
        }

        return frames.Render(side);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        foreach (var frames in _framesByLabel.Values)
        {
            frames.Dispose();
        }

        _framesByLabel.Clear();
    }
}
