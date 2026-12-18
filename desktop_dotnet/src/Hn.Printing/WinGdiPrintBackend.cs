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
    private bool _jobActive;
    private bool _chunkActive;
    private PrintJobSpec? _job;
    private int _pagesEmittedThisJob;
    private int _chunksStarted;

    public string Name => "win-gdi";
    public bool RecordOnly => false;

    private WinGdiPrintBackend()
    {
    }

    /// <summary>仅在显式开关 HN_PRINT_BACKEND=win-gdi 时创建真实后端；否则返回 null（不抛）。</summary>
    public static WinGdiPrintBackend? TryCreateFromEnvironment()
    {
        var value = Environment.GetEnvironmentVariable(BackendSwitchEnv);
        return string.Equals(value, BackendSwitchValue, StringComparison.OrdinalIgnoreCase)
            ? new WinGdiPrintBackend()
            : null;
    }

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
        _hdc = CreateConfiguredDc(job);
        if (_hdc == IntPtr.Zero)
        {
            throw Fail(PrintErrorCodes.PrintFailed, "CreateDC(WINSPOOL) 失败");
        }

        _jobActive = true;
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

        // P1-02c 健康硬闸门：卡纸/缺纸/门未关等阻断位在 StartDoc 之前拦截，不降级、不继续后续块。
        if (!CapabilityResolver.IsVirtualPrinter(job.PrinterName))
        {
            var status = WinPrinterProbe.QueryStatus(job.PrinterName);
            if (!status.Ok)
            {
                throw new PrintBackendException(
                    PrintErrorCodes.PrinterUnhealthyMarker,
                    "打印机状态阻断：" + string.Join("；", status.Blocking),
                    _pagesEmittedThisJob,
                    _chunksStarted);
            }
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
            var jobId = GdiNative.StartDoc(_hdc, ref di);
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

        if (GdiNative.StartPage(_hdc) <= 0)
        {
            throw Fail(PickFailureCode(), "StartPage 失败");
        }

        if (!page.Side.BlankPlaceholder)
        {
            var bits = page.PixelBytes;
            if ((page.PixelPointer == IntPtr.Zero && (bits is null || bits.Length == 0))
                || page.Side.PixelWidth <= 0 || page.Side.PixelHeight <= 0)
            {
                GdiNative.EndPage(_hdc);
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
                var result = GdiNative.StretchDIBits(
                    _hdc,
                    0,
                    0,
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
                    GdiNative.EndPage(_hdc);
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

        if (GdiNative.EndPage(_hdc) <= 0)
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
        if (GdiNative.EndDoc(_hdc) <= 0)
        {
            throw Fail(PickFailureCode(), "EndDoc 失败");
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
                if (_chunkActive)
                {
                    GdiNative.EndDoc(_hdc);
                }
                else
                {
                    GdiNative.AbortDoc(_hdc);
                }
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
            GdiNative.DeleteDC(_hdc);
            _hdc = IntPtr.Zero;
        }

        if (_devModePtr != IntPtr.Zero)
        {
            Marshal.FreeHGlobal(_devModePtr);
            _devModePtr = IntPtr.Zero;
        }
    }

    /// <summary>读取驱动默认 DEVMODE（只读 DM_OUT_BUFFER）→ 纯函数写入双面/份数/颜色 → CreateDC；查询失败回退默认 DEVMODE。</summary>
    private IntPtr CreateConfiguredDc(PrintJobSpec job)
    {
        if (!WinSpoolNative.OpenPrinter(job.PrinterName, out var hPrinter, IntPtr.Zero))
        {
            return GdiNative.CreateDC("WINSPOOL", job.PrinterName, null, IntPtr.Zero);
        }

        try
        {
            var size = WinSpoolNative.DocumentProperties(IntPtr.Zero, hPrinter, job.PrinterName, IntPtr.Zero, IntPtr.Zero, 0);
            if (size < Marshal.SizeOf<DevModeW>())
            {
                return GdiNative.CreateDC("WINSPOOL", job.PrinterName, null, IntPtr.Zero);
            }

            var devMode = Marshal.AllocHGlobal(size);
            try
            {
                if (WinSpoolNative.DocumentProperties(IntPtr.Zero, hPrinter, job.PrinterName, devMode, IntPtr.Zero, DevModeConstants.DM_OUT_BUFFER) < 0)
                {
                    Marshal.FreeHGlobal(devMode);
                    return GdiNative.CreateDC("WINSPOOL", job.PrinterName, null, IntPtr.Zero);
                }

                var dm = Marshal.PtrToStructure<DevModeW>(devMode);
                dm = DevModePlanner.Apply(dm, job.Duplex == "on", job.DuplexMode, job.Copies, job.Monochrome);
                Marshal.StructureToPtr(dm, devMode, false);
                var hdc = GdiNative.CreateDC("WINSPOOL", job.PrinterName, null, devMode);
                if (hdc == IntPtr.Zero)
                {
                    Marshal.FreeHGlobal(devMode);
                    return IntPtr.Zero;
                }

                _devModePtr = devMode;
                return hdc;
            }
            catch
            {
                Marshal.FreeHGlobal(devMode);
                throw;
            }
        }
        finally
        {
            WinSpoolNative.ClosePrinter(hPrinter);
        }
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
        var bpp = format switch { PrintBitmapFormat.Mono1 => 2, PrintBitmapFormat.Bgra32 => 32, _ => 8 };
        var colors = format switch { PrintBitmapFormat.Mono1 => 2, PrintBitmapFormat.Bgra32 => 0, _ => 256 };
        var paletteBytes = colors * Marshal.SizeOf<RgbQuad>();
        var total = Marshal.SizeOf<BitmapInfoHeader>() + paletteBytes;
        var buffer = Marshal.AllocHGlobal(total);
        var header = new BitmapInfoHeader
        {
            biSize = (uint)Marshal.SizeOf<BitmapInfoHeader>(),
            biWidth = width,
            biHeight = height, // positive = bottom-up；调用方位图为 top-down 时渲染层需翻转或传负值（P1-02b 统一）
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
    private static int PendingJobCount(string printerName)
    {
        if (!WinSpoolNative.OpenPrinter(printerName, out var hPrinter, IntPtr.Zero))
        {
            return -1;
        }

        try
        {
            var ok = WinSpoolNative.EnumJobs(hPrinter, 0, 1, 1, IntPtr.Zero, 0, out var needed, out _);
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
                if (!WinSpoolNative.EnumJobs(hPrinter, 0, 1, 1, buffer, needed, out _, out var returned))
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
            WinSpoolNative.ClosePrinter(hPrinter);
        }
    }
}
