using System.ComponentModel;
using System.Runtime.InteropServices;
using Hn.Printing.Capabilities;
using Hn.Printing.Win32;

namespace Hn.Printing;

/// <summary>
/// 真实 GDI/winspool 打印后端（P1-02 基础实现；Phase 2 才允许默认启用）。
/// 唯一开关：环境变量 <c>HN_PRINT_BACKEND=win-gdi</c>（<see cref="TryCreateFromEnvironment"/>）；
/// 未设置时永远返回 null，产品走 <see cref="RecordOnlyBackend"/>。不经过 WPF；外部可独立测试。
///
/// 当前能力：CreateDC("WINSPOOL")→每块 StartDoc/EndDoc→每面 StartPage/StretchDIBits/EndPage；
/// 块间用 EnumJobs 只读轮询等队列排空；硬错误按结构化码抛出（Win32 错误号保留在 Win32Error）；
/// 已发过面后的失败一律 PARTIAL_MARKER。DEVMODE/能力判定（P1-02a）与渲染（P1-02b）在后续补齐。
/// </summary>
public sealed unsafe class WinGdiPrintBackend : IPrintBackend
{
    public const string BackendSwitchEnv = "HN_PRINT_BACKEND";
    public const string BackendSwitchValue = "win-gdi";

    private IntPtr _hdc;
    private IntPtr _devModePtr;
    private readonly IWinGdiNativeApi _native;
    private bool _jobActive;
    private bool _chunkActive;
    private PrintJobSpec? _job;
    private int _pagesEmittedThisJob;
    private int _chunksStarted;
    private int _printableWidth;
    private int _printableHeight;
    private int _nativeDpiX;
    private int _nativeDpiY;

    public string Name => "win-gdi";
    public bool RecordOnly => false;

    internal WinGdiPrintBackend(IWinGdiNativeApi native)
    {
        _native = native ?? throw new ArgumentNullException(nameof(native));
    }

    internal int PrintableWidth => _printableWidth;
    internal int PrintableHeight => _printableHeight;
    internal int NativeDpiX => _nativeDpiX;
    internal int NativeDpiY => _nativeDpiY;

    /// <summary>仅在显式开关 HN_PRINT_BACKEND=win-gdi 时创建真实后端；否则返回 null（不抛）。</summary>
    public static WinGdiPrintBackend? TryCreateFromEnvironment()
    {
        var value = Environment.GetEnvironmentVariable(BackendSwitchEnv);
        return string.Equals(value, BackendSwitchValue, StringComparison.OrdinalIgnoreCase)
            ? CreateReal()
            : null;
    }

    /// <summary>显式创建真实后端（Phase 2 受控真机入口；调用方负责先确认操作员/打印机/开关）。</summary>
    public static WinGdiPrintBackend CreateReal() => new(RealWinGdiNativeApi.Instance);

    /// <summary>当前作业的驱动可打印区与原生 DPI；未 BeginJob 时为 null。</summary>
    public PrintDeviceMetrics? DeviceMetrics =>
        _hdc != IntPtr.Zero && _printableWidth > 0 && _printableHeight > 0 && _nativeDpiX > 0 && _nativeDpiY > 0
            ? new PrintDeviceMetrics(_printableWidth, _printableHeight, _nativeDpiX, _nativeDpiY)
            : null;

    public void BeginJob(PrintJobSpec job)
    {
        ArgumentNullException.ThrowIfNull(job);
        if (string.IsNullOrWhiteSpace(job.PrinterName))
        {
            throw new PrintBackendException(PrintErrorCodes.PrintFailed, "打印机队列名为空");
        }

        if (_jobActive)
        {
            throw new PrintBackendException(PrintErrorCodes.InvalidState, "WinGdi: BeginJob 前一个作业尚未结束");
        }

        _job = job;
        _pagesEmittedThisJob = 0;
        _chunksStarted = 0;
        _printableWidth = 0;
        _printableHeight = 0;
        _nativeDpiX = 0;
        _nativeDpiY = 0;
        _hdc = CreateConfiguredDc(job);
        if (_hdc == IntPtr.Zero)
        {
            throw Fail(PrintErrorCodes.PrintFailed, "CreateDC(WINSPOOL) 失败");
        }

        RefreshDeviceCaps();
        _jobActive = true;
    }

    private void RefreshDeviceCaps()
    {
        _printableWidth = _native.GetDeviceCaps(_hdc, GdiNative.HORZRES);
        _printableHeight = _native.GetDeviceCaps(_hdc, GdiNative.VERTRES);
        _nativeDpiX = _native.GetDeviceCaps(_hdc, GdiNative.LOGPIXELSX);
        _nativeDpiY = _native.GetDeviceCaps(_hdc, GdiNative.LOGPIXELSY);
    }

    public void BeginChunk(PrintChunkPlan chunk, PrintJobSpec job)
    {
        if (!_jobActive || _job is null)
        {
            throw new PrintBackendException(PrintErrorCodes.InvalidState, "WinGdi: BeginChunk 前没有 BeginJob");
        }

        if (_chunkActive)
        {
            throw new PrintBackendException(PrintErrorCodes.InvalidState, "WinGdi: 上一块尚未 EndChunk");
        }

        // P1-02c 健康硬闸门：卡纸/缺纸/门未关等阻断位在 StartDoc 之前拦截，不降级、不继续后续块（受 job.HealthGate 控制）。
        if (job.HealthGate && !_native.IsVirtualPrinter(job.PrinterName))
        {
            var status = _native.QueryStatus(job.PrinterName);
            if (!status.Ok)
            {
                throw new PrintBackendException(
                    PrintErrorCodes.PrinterUnhealthyMarker,
                    "打印机状态阻断：" + string.Join("；", status.Blocking),
                    _pagesEmittedThisJob,
                    _chunksStarted);
            }
        }

        // 大作业多块：上一块 EndDoc 后已释放 DC；每块用独立 DC + DEVMODE（对齐 Python _reopen_printer_dc），
        // 避免驱动拒绝同 HDC 二次 StartDoc 或丢失 DEVMODE。
        if (_hdc == IntPtr.Zero)
        {
            _hdc = CreateConfiguredDc(job);
            if (_hdc == IntPtr.Zero)
            {
                throw Fail(PrintErrorCodes.PrintFailed, "分块重开 CreateDC(WINSPOOL) 失败");
            }

            RefreshDeviceCaps();
        }

        var namePtr = Marshal.StringToHGlobalUni($"{job.JobName} [{chunk.Index + 1}/{chunk.TotalChunks}]");
        try
        {
            var di = new DocInfoW
            {
                cbSize = Marshal.SizeOf<DocInfoW>(),
                lpszDocName = namePtr,
                lpszOutput = IntPtr.Zero,
                lpszDatatype = IntPtr.Zero,
                fwType = 0,
            };
            var jobId = _native.StartDoc(_hdc, ref di);
            if (jobId <= 0)
            {
                throw Fail(PickFailureCode(), "StartDoc 失败");
            }
        }
        finally
        {
            Marshal.FreeHGlobal(namePtr);
        }

        _chunksStarted++;
        _chunkActive = true;
    }

    public void PrintPage(PrintPageCommand page, PrintJobSpec job)
    {
        if (!_chunkActive)
        {
            throw new PrintBackendException(PrintErrorCodes.InvalidState, "WinGdi: PrintPage 前没有 BeginChunk");
        }

        if (_native.StartPage(_hdc) <= 0)
        {
            throw Fail(PickFailureCode(), "StartPage 失败");
        }

        if (page.Side.BlankPlaceholder)
        {
            // 空白占位页不能只 StartPage/EndPage：驱动「跳过空白页」会把纸吞掉导致双面翻纸错位。
            // 与 Python 一致，把 8x8 纯白 DIB 拉伸铺满可打印区，保证该页真实送纸且不着墨。
            if (_printableWidth <= 0 || _printableHeight <= 0)
            {
                _native.EndPage(_hdc);
                throw new PrintBackendException(PrintErrorCodes.RenderFailed, "WinGdi: 空白占位页缺少可打印区尺寸", _pagesEmittedThisJob, _chunksStarted);
            }

            var white = new byte[64];
            Array.Fill(white, (byte)0xFF);
            var whitePtr = GCHandle.Alloc(white, GCHandleType.Pinned);
            var whiteInfo = BuildBitmapInfo(8, 8, PrintBitmapFormat.Gray8);
            try
            {
                var result = _native.StretchDIBits(
                    _hdc, 0, 0, _printableWidth, _printableHeight, 0, 0, 8, 8,
                    whitePtr.AddrOfPinnedObject(), whiteInfo, GdiNative.DIB_RGB_COLORS, GdiNative.SRCCOPY);
                if (result == GdiNative.GDI_ERROR || result <= 0)
                {
                    _native.EndPage(_hdc);
                    throw Fail(PickFailureCode(), "空白占位页 StretchDIBits 失败");
                }
            }
            finally
            {
                if (whitePtr.IsAllocated)
                {
                    whitePtr.Free();
                }

                Marshal.FreeHGlobal(whiteInfo);
            }
        }
        else
        {
            var bits = page.PixelBytes;
            if ((page.PixelPointer == IntPtr.Zero && (bits is null || bits.Length == 0))
                || page.Side.PixelWidth <= 0 || page.Side.PixelHeight <= 0)
            {
                _native.EndPage(_hdc);
                throw new PrintBackendException(PrintErrorCodes.RenderFailed, "WinGdi: 页面缺少位图数据", _pagesEmittedThisJob, _chunksStarted);
            }

            var stride = page.Stride > 0 ? page.Stride : ComputeStride(page.Side.PixelWidth, page.BitmapFormat);
            var pinned = default(GCHandle);
            var bitsPointer = page.PixelPointer;
            if (bitsPointer == IntPtr.Zero)
            {
                pinned = GCHandle.Alloc(bits, GCHandleType.Pinned);
                bitsPointer = pinned.AddrOfPinnedObject();
            }

            var drawWidth = page.DrawWidth > 0 ? page.DrawWidth : page.Side.PixelWidth;
            var drawHeight = page.DrawHeight > 0 ? page.DrawHeight : page.Side.PixelHeight;
            var info = BuildBitmapInfo(page.Side.PixelWidth, page.Side.PixelHeight, page.BitmapFormat);
            try
            {
                var destX = _printableWidth > 0 ? (_printableWidth - drawWidth) / 2 : 0;
                var destY = _printableHeight > 0 ? (_printableHeight - drawHeight) / 2 : 0;
                var result = _native.StretchDIBits(
                    _hdc,
                    destX,
                    destY,
                    drawWidth,
                    drawHeight,
                    0,
                    0,
                    page.Side.PixelWidth,
                    page.Side.PixelHeight,
                    bitsPointer,
                    info,
                    GdiNative.DIB_RGB_COLORS,
                    GdiNative.SRCCOPY);
                if (result == GdiNative.GDI_ERROR || result <= 0)
                {
                    _native.EndPage(_hdc);
                    throw Fail(PickFailureCode(), "StretchDIBits 失败");
                }
            }
            finally
            {
                if (pinned.IsAllocated)
                {
                    pinned.Free();
                }

                Marshal.FreeHGlobal(info);
            }
        }

        if (_native.EndPage(_hdc) <= 0)
        {
            throw Fail(PickFailureCode(), "EndPage 失败");
        }

        _pagesEmittedThisJob++;
    }

    public void EndChunk(PrintChunkPlan chunk, PrintJobSpec job)
    {
        if (!_chunkActive)
        {
            throw new PrintBackendException(PrintErrorCodes.InvalidState, "WinGdi: EndChunk 前没有 BeginChunk");
        }

        _chunkActive = false;
        if (_native.EndDoc(_hdc) <= 0)
        {
            throw Fail(PickFailureCode(), "EndDoc 失败");
        }

        if (chunk.Index + 1 < chunk.TotalChunks)
        {
            ReleaseHdc();
        }
    }

    public DrainResult WaitChunkDrained(PrintChunkPlan chunk, PrintJobSpec job, CancellationToken cancellationToken)
    {
        var started = System.Diagnostics.Stopwatch.StartNew();
        var timeout = TimeSpan.FromSeconds(Math.Max(1, job.DrainTimeoutSeconds));
        while (true)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return new DrainResult(false, false, false, true, started.Elapsed);
            }

        var count = PendingJobCount(job.PrinterName);
            if (count == 0)
            {
                return new DrainResult(true, false, false, false, started.Elapsed);
            }

            if (count < 0)
            {
                return new DrainResult(false, false, true, false, started.Elapsed); // fail-open
            }

            if (started.Elapsed >= timeout)
            {
                return new DrainResult(false, true, false, false, started.Elapsed); // fail-open
            }

            if (cancellationToken.WaitHandle.WaitOne(300))
            {
                return new DrainResult(false, false, false, true, started.Elapsed);
            }
        }
    }

    public void EndJob(PrintJobSpec job)
    {
        ReleaseHdc();
        _jobActive = false;
        _job = null;
    }

    public void AbortJob(PrintJobSpec job, string reason)
    {
        if (_hdc != IntPtr.Zero)
        {
            try
            {
                // 硬错误/取消/部分出纸：无论是否正在块内，都必须 AbortDoc 丢弃未完成 spool，
                // 不能 EndDoc 把残块当成功作业交给驱动。
                _native.AbortDoc(_hdc);
            }
            catch (Exception)
            {
                // 清理失败不覆盖原始错误
            }
        }

        _chunkActive = false;
        ReleaseHdc();
        _jobActive = false;
        _job = null;
    }

    public void Dispose() => ReleaseHdc();

    private void ReleaseHdc()
    {
        if (_hdc != IntPtr.Zero)
        {
            _native.DeleteDC(_hdc);
            _hdc = IntPtr.Zero;
        }

        if (_devModePtr != IntPtr.Zero)
        {
            Marshal.FreeHGlobal(_devModePtr);
            _devModePtr = IntPtr.Zero;
        }

        _printableWidth = 0;
        _printableHeight = 0;
        _nativeDpiX = 0;
        _nativeDpiY = 0;
    }

    /// <summary>
    /// 读取驱动默认 DEVMODE（只读 DM_OUT_BUFFER）→ 纯函数写入双面/颜色/纸张/方向/份数=1
    /// → DocumentProperties(DM_IN_BUFFER|DM_OUT_BUFFER) 合并回读 → 校验双面是否被驱动采纳
    /// （双面被改回单面时在 StartDoc 前抛 DUPLEX_UNSUPPORTED_MARKER；虚拟打印机豁免）→ CreateDC。
    /// 单面/虚拟打印机在 DEVMODE 读取/合并失败时可回退默认 DEVMODE；双面请求绝不静默降级出单面。
    /// </summary>
    private IntPtr CreateConfiguredDc(PrintJobSpec job)
    {
        var duplexOn = string.Equals(job.Duplex, "on", StringComparison.OrdinalIgnoreCase);
        var virtualPrinter = _native.IsVirtualPrinter(job.PrinterName);
        if (!_native.OpenPrinter(job.PrinterName, out var hPrinter, IntPtr.Zero))
        {
            return FallbackDefaultDc(job, duplexOn, virtualPrinter, "OpenPrinter 失败");
        }

        var devMode = IntPtr.Zero;
        var handedOff = false;
        try
        {
            var size = _native.DocumentProperties(IntPtr.Zero, hPrinter, job.PrinterName, IntPtr.Zero, IntPtr.Zero, 0);
            if (size < Marshal.SizeOf<DevModeW>())
            {
                return FallbackDefaultDc(job, duplexOn, virtualPrinter, "DocumentProperties 取 DEVMODE 长度失败");
            }

            devMode = Marshal.AllocHGlobal(size);
            if (_native.DocumentProperties(IntPtr.Zero, hPrinter, job.PrinterName, devMode, IntPtr.Zero, DevModeConstants.DM_OUT_BUFFER) < 0)
            {
                return FallbackDefaultDc(job, duplexOn, virtualPrinter, "DocumentProperties 读取默认 DEVMODE 失败");
            }

            var dm = Marshal.PtrToStructure<DevModeW>(devMode);
            // 份数已由上层展开到 sides；DEVMODE 固定 Copies=1 防止份数平方。
            dm = DevModePlanner.Apply(dm, duplexOn, job.DuplexMode, copies: 1, job.Monochrome, job.Paper, job.Orientation, job.EffectiveColorMode);
            Marshal.StructureToPtr(dm, devMode, false);
            var merged = _native.DocumentProperties(
                IntPtr.Zero,
                hPrinter,
                job.PrinterName,
                devMode,
                devMode,
                DevModeConstants.DM_IN_BUFFER | DevModeConstants.DM_OUT_BUFFER);
            if (merged <= 0)
            {
                return FallbackDefaultDc(job, duplexOn, virtualPrinter, "DocumentProperties 合并 DEVMODE 失败");
            }

            var readBack = Marshal.PtrToStructure<DevModeW>(devMode);
            if (duplexOn && !virtualPrinter)
            {
                var expected = DevModePlanner.LongEdgeDuplex(true, job.DuplexMode)
                    ? DevModeConstants.DMDUP_VERTICAL
                    : DevModeConstants.DMDUP_HORIZONTAL;
                if (readBack.dmDuplex != expected)
                {
                    var message = $"驱动未采纳双面设置（请求 Duplex={expected}，驱动回读 Duplex={readBack.dmDuplex}）—— 不能静默出单面";
                    throw new PrintBackendException(
                        PrintErrorCodes.DuplexUnsupportedMarker,
                        message,
                        _pagesEmittedThisJob,
                        _chunksStarted);
                }
            }

            var hdc = _native.CreateDC("WINSPOOL", job.PrinterName, null, devMode);
            if (hdc == IntPtr.Zero)
            {
                return IntPtr.Zero;
            }

            _devModePtr = devMode;
            handedOff = true;
            return hdc;
        }
        finally
        {
            if (!handedOff && devMode != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(devMode);
            }

            _native.ClosePrinter(hPrinter);
        }
    }

    private IntPtr FallbackDefaultDc(PrintJobSpec job, bool duplexOn, bool virtualPrinter, string reason)
    {
        if (duplexOn && !virtualPrinter)
        {
            throw new PrintBackendException(
                PrintErrorCodes.DuplexUnsupportedMarker,
                $"无法保证双面设置（{reason}）；已中止，绝不静默改单面",
                _pagesEmittedThisJob,
                _chunksStarted);
        }

        return _native.CreateDC("WINSPOOL", job.PrinterName, null, IntPtr.Zero);
    }

    private PrintBackendException Fail(string code, string message)
    {
        var err = Marshal.GetLastWin32Error();
        var finalCode = code;
        if (_pagesEmittedThisJob > 0 && !PrintErrorCodes.IsHardStop(code))
        {
            finalCode = PrintErrorCodes.PartialMarker;
        }

        return new PrintBackendException(
            finalCode,
            $"{message} (Win32 {err}: {new Win32Exception(err).Message})",
            _pagesEmittedThisJob,
            _chunksStarted,
            err);
    }

    private string PickFailureCode() => _pagesEmittedThisJob > 0 ? PrintErrorCodes.PartialMarker : PrintErrorCodes.PrintFailed;

    private static int ComputeStride(int width, PrintBitmapFormat format) => format switch
    {
        PrintBitmapFormat.Mono1 => ((width + 31) / 32) * 4,
        PrintBitmapFormat.Bgra32 => width * 4,
        _ => (width + 3) & ~3,
    };

    private static IntPtr BuildBitmapInfo(int width, int height, PrintBitmapFormat format)
    {
        if (width <= 0 || height <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(width), "位图宽高必须为正");
        }

        var bpp = format switch { PrintBitmapFormat.Mono1 => 1, PrintBitmapFormat.Bgra32 => 32, _ => 8 };
        var colors = format switch { PrintBitmapFormat.Mono1 => 2, PrintBitmapFormat.Bgra32 => 0, _ => 256 };
        var paletteBytes = colors * Marshal.SizeOf<RgbQuad>();
        var total = Marshal.SizeOf<BitmapInfoHeader>() + paletteBytes;
        var buffer = Marshal.AllocHGlobal(total);
        var header = new BitmapInfoHeader
        {
            biSize = (uint)Marshal.SizeOf<BitmapInfoHeader>(),
            biWidth = width,
            // negative = top-down：PDFium/渲染层缓冲首行是页面顶部，正高度会让 GDI 上下倒置。
            biHeight = -height,
            biPlanes = 1,
            biBitCount = (ushort)bpp,
            biCompression = GdiNative.BI_RGB,
            biSizeImage = (uint)(ComputeStride(width, format) * height),
            biClrUsed = (uint)colors,
        };
        Marshal.StructureToPtr(header, buffer, false);
        var quad = IntPtr.Add(buffer, Marshal.SizeOf<BitmapInfoHeader>());
        if (format == PrintBitmapFormat.Mono1)
        {
            Marshal.StructureToPtr(new RgbQuad { rgbBlue = 0, rgbGreen = 0, rgbRed = 0 }, quad, false);
            Marshal.StructureToPtr(new RgbQuad { rgbBlue = 255, rgbGreen = 255, rgbRed = 255 }, IntPtr.Add(quad, 4), false);
        }
        else if (format == PrintBitmapFormat.Gray8)
        {
            for (var i = 0; i < 256; i++)
            {
                Marshal.StructureToPtr(new RgbQuad { rgbBlue = (byte)i, rgbGreen = (byte)i, rgbRed = (byte)i }, IntPtr.Add(quad, i * 4), false);
            }
        }

        return buffer;
    }

    /// <summary>只读 EnumJobs 计数：0=队列空，>0=仍在排队/打印，-1=探测失败（fail-open）。</summary>
    private int PendingJobCount(string printerName)
    {
        if (!_native.OpenPrinter(printerName, out var hPrinter, IntPtr.Zero))
        {
            return -1;
        }

        try
        {
            var ok = _native.EnumJobs(hPrinter, 0, 1, 1, IntPtr.Zero, 0, out var needed, out _);
            if (ok)
            {
                return 0;
            }

            var err = Marshal.GetLastWin32Error();
            const int ERROR_INSUFFICIENT_BUFFER = 122;
            if (err != ERROR_INSUFFICIENT_BUFFER || needed == 0)
            {
                return -1;
            }

            var buffer = Marshal.AllocHGlobal((int)needed);
            try
            {
                if (!_native.EnumJobs(hPrinter, 0, 1, 1, buffer, needed, out _, out var returned))
                {
                    return -1;
                }

                return (int)returned;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        finally
        {
            _native.ClosePrinter(hPrinter);
        }
    }
}
