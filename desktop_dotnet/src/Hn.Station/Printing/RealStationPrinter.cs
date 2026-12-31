using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using Hn.Core.Duplex;
using Hn.Core.Pages;
using Hn.Core.Presentation;
using Hn.Core.Printing;
using Hn.Documents.Conversion;
using Hn.Printing;
using Hn.Raster;

namespace Hn.Station;

/// <summary>站点打印准备（转换/拼版/页数）失败：带稳定错误码，供 Runner 记账与上报。</summary>
public sealed class StationPrintException : Exception
{
    public StationPrintException(string code, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        Code = string.IsNullOrWhiteSpace(code) ? "PRINT_FAILED" : code;
    }

    public string Code { get; }
}

/// <summary>
/// 站点真实打印适配层（镜像 <c>local_print_tool/station/printer_real.py</c>）：
///   1. 转换：所有站点文件 FromCloud=true；仅 uploader_is_admin 才允许 AllowCloudCom；
///   2. 页数/页码范围：复用 <see cref="PageRange"/>，N-up 复用 <see cref="NupPdfComposer"/>；
///   3. 打印：只经 <see cref="PrintSequencePlanner"/> / <see cref="ManualDuplexPlanner"/> /
///      <see cref="ChunkedPrintOrchestrator"/>，绝不另写页序，也不自动重试/降级。
/// 本类不引用 WPF，不直接触碰打印机队列（除 CheckReady 的只读 OpenPrinter/GetPrinter 探测）。
/// </summary>
public sealed class RealStationPrinter : IStationPrinter
{
    private const int RasterDpi = 600;
    private readonly string _printerName;
    private readonly string _paper;
    private readonly Func<IPrintBackend>? _backendFactory;
    private readonly Func<string, string, DocumentConversionOptions, DocumentConversionResult>? _converter;
    private readonly Func<string, int> _pageCounter;
    private readonly Func<string, bool>? _queueChecker;
    private readonly Func<string, StationCheckResult>? _readinessProbe;
    private bool _disposed;

    public RealStationPrinter(
        string printerName,
        string paper = "A4",
        Func<IPrintBackend>? backendFactory = null,
        Func<string, string, DocumentConversionOptions, DocumentConversionResult>? converter = null,
        Func<string, int>? pageCounter = null,
        Func<string, bool>? queueChecker = null,
        Func<string, StationCheckResult>? readinessProbe = null)
    {
        if (string.IsNullOrWhiteSpace(printerName))
        {
            throw new ArgumentException("RealStationPrinter 需要明确的 printerName", nameof(printerName));
        }

        _printerName = printerName.Trim();
        var normalizedPaper = (paper ?? string.Empty).Trim().ToUpperInvariant();
        _paper = normalizedPaper.Length == 0 ? "A4" : normalizedPaper;
        _backendFactory = backendFactory;
        _converter = converter;
        _pageCounter = pageCounter ?? DefaultPageCount;
        _queueChecker = queueChecker;
        _readinessProbe = readinessProbe;
    }

    public string PrinterName => _printerName;

    public string Paper => _paper;

    // ------------------------------------------------------------------ 自检
    public StationCheckResult CheckReady()
    {
        if (_disposed)
        {
            return new StationCheckResult(false, "打印机适配层已释放");
        }

        try
        {
            if (!QueueExists(out var queueDetail))
            {
                return new StationCheckResult(false, queueDetail);
            }

            // OS 层硬不可用态：WorkOffline / Offline / 卡纸缺纸门未关等。
            // 正常 CLI 路径（未注入 queueChecker）读取 real spooler 状态；测试可通过 readinessProbe 注入。
            if (_readinessProbe is not null)
            {
                StationCheckResult readiness;
                try
                {
                    readiness = _readinessProbe(_printerName);
                }
                catch (Exception exception)
                {
                    return new StationCheckResult(
                        false,
                        $"打印机状态检查失败：\"{_printerName}\"（{exception.GetType().Name}: {exception.Message}）");
                }
                if (readiness is null || !readiness.Ok)
                {
                    return readiness ?? new StationCheckResult(false, $"打印机状态检查失败：\"{_printerName}\"");
                }
            }
            else if (_queueChecker is null)
            {
                var readiness = ReadPrinterReadiness(_printerName);
                if (!readiness.Ok)
                {
                    return readiness;
                }
            }

            // PDFium 可加载最小合法 PDF（用 dry-run 生成一个 1 页样本），不触碰打印队列、不做真实转换。
            var probePath = Path.Combine(
                Path.GetTempPath(),
                "hn-station-ready-" + Guid.NewGuid().ToString("N") + ".pdf");
            try
            {
                File.WriteAllBytes(
                    probePath,
                    DryRunPdf.BuildPdf(
                        1,
                        title: "ready probe",
                        batchId: "00000000-0000-0000-0000-000000000000"));
                using var document = new PdfiumGrayDocument(probePath);
                if (document.PageCount != 1)
                {
                    return new StationCheckResult(false, $"PDFium 探测异常：页数 {document.PageCount} != 1");
                }
            }
            finally
            {
                TryDelete(probePath);
            }

            return new StationCheckResult(true, $"ok（队列存在：{_printerName}；PDFium 可用）");
        }
        catch (Exception exception)
        {
            return new StationCheckResult(false, $"自检失败：{exception.GetType().Name}: {exception.Message}");
        }
    }

    private bool QueueExists(out string detail)
    {
        if (_queueChecker is not null)
        {
            try
            {
                var exists = _queueChecker(_printerName);
                detail = exists ? "打印队列存在" : $"找不到打印机队列 \"{_printerName}\"";
                return exists;
            }
            catch (Exception exception)
            {
                detail = $"打印队列检查失败：\"{_printerName}\"（{exception.Message}）";
                return false;
            }
        }

        if (!OperatingSystem.IsWindows())
        {
            detail = $"当前不是 Windows 环境，无法检查打印队列 \"{_printerName}\"";
            return false;
        }

        var handle = IntPtr.Zero;
        try
        {
            if (!Native.OpenPrinterW(_printerName, out handle, IntPtr.Zero) || handle == IntPtr.Zero)
            {
                var error = Marshal.GetLastWin32Error();
                detail = $"找不到打印机队列 \"{_printerName}\"（Win32 {error}：{new Win32Exception(error).Message}）";
                return false;
            }

            detail = "打印队列存在";
            return true;
        }
        catch (Exception exception)
        {
            detail = $"打印队列检查失败：\"{_printerName}\"（{exception.GetType().Name}: {exception.Message}）";
            return false;
        }
        finally
        {
            if (handle != IntPtr.Zero)
            {
                try
                {
                    Native.ClosePrinter(handle);
                }
                catch (Exception)
                {
                }
            }
        }
    }

    /// <summary>
    /// 纯函数：将 Win32 PRINTER_INFO_2 的 Attributes/Status 位映射为可读可用性。
    /// 用于 CheckReady 的 OS 层脱机/缺纸/卡纸/门未关等硬不可用态判断。
    /// </summary>
    public static StationCheckResult EvaluatePrinterState(uint attributes, uint status)
    {
        const uint WorkOffline = 0x00000400;
        const uint Paused = 0x00000001;
        const uint Error = 0x00000002;
        const uint PendingDeletion = 0x00000004;
        const uint PaperJam = 0x00000008;
        const uint PaperOut = 0x00000010;
        const uint ManualFeed = 0x00000020;
        const uint PaperProblem = 0x00000040;
        const uint Offline = 0x00000080;
        const uint OutputBinFull = 0x00000800;
        const uint NotAvailable = 0x00001000;
        const uint NoToner = 0x00040000;
        const uint PagePunt = 0x00080000;
        const uint UserIntervention = 0x00100000;
        const uint OutOfMemory = 0x00200000;
        const uint DoorOpen = 0x00400000;
        const uint ServerUnknown = 0x00800000;
        const uint ServerOffline = 0x02000000;

        var reasons = new List<string>();
        if ((attributes & WorkOffline) != 0) reasons.Add("WorkOffline（队列已设为脱机）");
        if ((status & Offline) != 0) reasons.Add("Offline（打印机脱机）");
        if ((status & PaperJam) != 0) reasons.Add("卡纸（PaperJam）");
        if ((status & PaperOut) != 0) reasons.Add("缺纸（PaperOut）");
        if ((status & PaperProblem) != 0) reasons.Add("纸张问题（PaperProblem）");
        if ((status & DoorOpen) != 0) reasons.Add("门未关（DoorOpen）");
        if ((status & Paused) != 0) reasons.Add("已暂停（Paused）");
        if ((status & Error) != 0) reasons.Add("错误（Error）");
        if ((status & PendingDeletion) != 0) reasons.Add("待删除（PendingDeletion）");
        if ((status & ManualFeed) != 0) reasons.Add("需要手动进纸（ManualFeed）");
        if ((status & OutputBinFull) != 0) reasons.Add("出纸槽满（OutputBinFull）");
        if ((status & NotAvailable) != 0) reasons.Add("不可用（NotAvailable）");
        if ((status & NoToner) != 0) reasons.Add("缺墨粉（NoToner）");
        if ((status & PagePunt) != 0) reasons.Add("页面无法打印（PagePunt）");
        if ((status & UserIntervention) != 0) reasons.Add("需人工干预（UserIntervention）");
        if ((status & OutOfMemory) != 0) reasons.Add("内存不足（OutOfMemory）");
        if ((status & ServerUnknown) != 0) reasons.Add("打印服务状态未知（ServerUnknown）");
        if ((status & ServerOffline) != 0) reasons.Add("打印服务离线（ServerOffline）");

        return reasons.Count > 0
            ? new StationCheckResult(false, "打印机不可用：" + string.Join("、", reasons))
            : new StationCheckResult(true, "打印机状态正常");
    }

    private static StationCheckResult ReadPrinterReadiness(string printerName)
    {
        var handle = IntPtr.Zero;
        try
        {
            if (!Native.OpenPrinterW(printerName, out handle, IntPtr.Zero) || handle == IntPtr.Zero)
            {
                var error = Marshal.GetLastWin32Error();
                return new StationCheckResult(
                    false,
                    $"无法读取打印机状态 \"{printerName}\"（Win32 {error}：{new Win32Exception(error).Message}）");
            }

            uint needed = 0;
            if (!Native.GetPrinterW(handle, 2, IntPtr.Zero, 0, out needed))
            {
                var error = Marshal.GetLastWin32Error();
                if (error != 122)
                {
                    return new StationCheckResult(
                        false,
                        $"无法读取打印机状态 \"{printerName}\"（Win32 {error}：{new Win32Exception(error).Message}）");
                }
            }
            if (needed == 0 || needed > 16 * 1024 * 1024)
            {
                return new StationCheckResult(false, $"无法读取打印机状态 \"{printerName}\"（GetPrinter 缓冲区异常：{needed} 字节）");
            }

            var buffer = Marshal.AllocHGlobal(checked((int)needed));
            try
            {
                if (!Native.GetPrinterW(handle, 2, buffer, needed, out needed))
                {
                    var error = Marshal.GetLastWin32Error();
                    return new StationCheckResult(
                        false,
                        $"无法读取打印机状态 \"{printerName}\"（Win32 {error}：{new Win32Exception(error).Message}）");
                }
                var info = Marshal.PtrToStructure<Native.PRINTER_INFO_2>(buffer);
                var evaluated = EvaluatePrinterState(info.Attributes, info.Status);
                if (evaluated.Ok)
                {
                    return evaluated;
                }
                return new StationCheckResult(
                    false,
                    $"{evaluated.Detail}（printer={printerName}，attributes=0x{info.Attributes:X8}，status=0x{info.Status:X8}）");
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        catch (Exception exception)
        {
            return new StationCheckResult(
                false,
                $"无法读取打印机状态 \"{printerName}\"（{exception.GetType().Name}: {exception.Message}）");
        }
        finally
        {
            if (handle != IntPtr.Zero)
            {
                try
                {
                    Native.ClosePrinter(handle);
                }
                catch (Exception)
                {
                }
            }
        }
    }

    // ------------------------------------------------------------------ 准备 PDF
    public StationPreparedPdf PreparePdf(
        string sourcePath,
        string outputPdfPath,
        string sourceMd5,
        StationPrintOptions options,
        CancellationToken ct = default)
    {
        ObjectDisposedCheck();
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(sourcePath))
        {
            throw new StationPrintException("SOURCE_NOT_FOUND", "源文件路径为空");
        }

        var sourceFull = Path.GetFullPath(sourcePath);
        if (!File.Exists(sourceFull))
        {
            throw new StationPrintException("SOURCE_NOT_FOUND", $"源文件不存在：{sourceFull}");
        }

        if (string.IsNullOrWhiteSpace(outputPdfPath))
        {
            throw new ArgumentException("outputPdfPath 不能为空", nameof(outputPdfPath));
        }

        var outputFull = Path.GetFullPath(outputPdfPath);
        var outputDirectory = Path.GetDirectoryName(outputFull);
        if (!string.IsNullOrEmpty(outputDirectory))
        {
            Directory.CreateDirectory(outputDirectory);
        }

        var isPdf = string.Equals(Path.GetExtension(sourceFull), ".pdf", StringComparison.OrdinalIgnoreCase);
        var nup = NupLayout.NormalizePagesPerSheet(options.PagesPerSheet);
        var nupApplies = nup > 1 && NupLayout.Applies(options.FileName);
        string? cleanupTemp = null;

        try
        {
            ThrowIfCancelled(ct);

            string basePdf;
            if (isPdf)
            {
                basePdf = sourceFull;
            }
            else
            {
                var conversionPart = outputFull + ".part.pdf";
                TryDelete(conversionPart);
                cleanupTemp = conversionPart;
                var conversionOptions = BuildConversionOptions(sourceFull, options);
                ThrowIfCancelled(ct);

                DocumentConversionResult result;
                try
                {
                    result = _converter is not null
                        ? _converter(sourceFull, conversionPart, conversionOptions)
                        : DocumentConversionService
                            .ConvertFileAsync(sourceFull, conversionPart, conversionOptions, cancellationToken: ct)
                            .GetAwaiter()
                            .GetResult();
                }
                catch (OperationCanceledException exception)
                {
                    throw new StationPrintException("CANCELLED", "转换已取消", exception);
                }
                catch (StationPrintException)
                {
                    throw;
                }
                catch (Exception exception)
                {
                    throw new StationPrintException(
                        "CONVERT_FAILED",
                        $"转换失败：{exception.GetType().Name}: {exception.Message}",
                        exception);
                }

                if (!result.Ok)
                {
                    var code = string.IsNullOrWhiteSpace(result.Code) ? "CONVERT_FAILED" : result.Code!;
                    var message = string.IsNullOrWhiteSpace(result.Error) ? "文档转换失败" : result.Error!;
                    throw new StationPrintException(code, message, result.Failure);
                }

                var producedPath = string.IsNullOrWhiteSpace(result.OutputPath)
                    ? conversionPart
                    : Path.GetFullPath(result.OutputPath);
                if (!File.Exists(producedPath) || new FileInfo(producedPath).Length <= 0)
                {
                    throw new StationPrintException("CONVERT_FAILED", "转换未生成有效 PDF 输出");
                }

                if (!string.Equals(producedPath, conversionPart, StringComparison.OrdinalIgnoreCase))
                {
                    // 转换器返回了另一路径：清理约定临时件；若其直接写了最终路径则由最终路径接管。
                    TryDelete(conversionPart);
                    cleanupTemp = string.Equals(producedPath, outputFull, StringComparison.OrdinalIgnoreCase)
                        ? null
                        : producedPath;
                }

                ThrowIfCancelled(ct);
                basePdf = producedPath;
            }

            int totalPages;
            try
            {
                totalPages = _pageCounter(basePdf);
            }
            catch (StationPrintException)
            {
                throw;
            }
            catch (Exception exception)
            {
                throw new StationPrintException(
                    "PDF_INVALID",
                    $"读取 PDF 页数失败：{exception.GetType().Name}: {exception.Message}",
                    exception);
            }

            if (totalPages < 1)
            {
                throw new StationPrintException("PDF_INVALID", $"PDF 无有效页面（页数 {totalPages}）");
            }

            var sourceIndices = PageRange.SelectedPages(options.PageRange, totalPages);
            if (sourceIndices.Count == 0)
            {
                throw new StationPrintException("PAGE_RANGE_EMPTY", "页码范围无有效页");
            }

            if (nupApplies)
            {
                ThrowIfCancelled(ct);
                var pageIndicesZeroBased = sourceIndices.Select(page => page - 1).ToList();
                var nupTemp = outputFull + "." + Guid.NewGuid().ToString("N") + ".nup.tmp.pdf";
                try
                {
                    try
                    {
                        NupPdfComposer.Compose(basePdf, nupTemp, nup, pageIndicesZeroBased);
                    }
                    catch (Exception exception) when (exception is not StationPrintException)
                    {
                        throw new StationPrintException(
                            "NUP_FAILED",
                            $"N-up 拼版失败：{exception.GetType().Name}: {exception.Message}",
                            exception);
                    }

                    if (!File.Exists(nupTemp) || new FileInfo(nupTemp).Length <= 0)
                    {
                        throw new StationPrintException("NUP_FAILED", "N-up 拼版未生成有效 PDF");
                    }

                    int nupPages;
                    try
                    {
                        nupPages = _pageCounter(nupTemp);
                    }
                    catch (Exception exception)
                    {
                        throw new StationPrintException(
                            "PDF_INVALID",
                            $"读取拼版 PDF 页数失败：{exception.Message}",
                            exception);
                    }

                    if (nupPages < 1)
                    {
                        throw new StationPrintException("NUP_FAILED", $"N-up 拼版页数无效（{nupPages}）");
                    }

                    MoveReplace(nupTemp, outputFull);
                    nupTemp = string.Empty;
                    return new StationPreparedPdf(
                        PdfPath: outputFull,
                        TotalPages: totalPages,
                        SourcePageIndices: sourceIndices,
                        EffectivePageIndices: Enumerable.Range(1, nupPages).ToList(),
                        EffectivePageRange: string.Empty,
                        PagesPerSheet: nup,
                        NupApplied: true);
                }
                finally
                {
                    if (nupTemp.Length > 0)
                    {
                        TryDelete(nupTemp);
                    }
                }
            }

            if (isPdf)
            {
                if (!string.Equals(sourceFull, outputFull, StringComparison.OrdinalIgnoreCase))
                {
                    CopyAtomic(sourceFull, outputFull);
                }
            }
            else
            {
                ThrowIfCancelled(ct);
                if (!string.Equals(basePdf, outputFull, StringComparison.OrdinalIgnoreCase))
                {
                    MoveReplace(basePdf, outputFull);
                }

                cleanupTemp = null;
            }

            return new StationPreparedPdf(
                PdfPath: outputFull,
                TotalPages: totalPages,
                SourcePageIndices: sourceIndices,
                EffectivePageIndices: sourceIndices,
                EffectivePageRange: options.PageRange ?? string.Empty,
                PagesPerSheet: 1,
                NupApplied: false);
        }
        finally
        {
            if (cleanupTemp is not null)
            {
                TryDelete(cleanupTemp);
            }
        }
    }

    private static DocumentConversionOptions BuildConversionOptions(string sourceFull, StationPrintOptions options)
    {
        PptLayoutOptions? pptLayout = null;
        var pptJson = (options.PptOptionsJson ?? string.Empty).Trim();
        if (PptOptions.IsPresentation(sourceFull) && pptJson.Length > 0 && pptJson != "{}")
        {
            pptLayout = PptOptions.FromJson(pptJson);
        }

        return new DocumentConversionOptions
        {
            // 站点来的文件一律从云端来源口径处理：FromCloud 恒 true。
            FromCloud = true,
            // 仅当 uploader_is_admin=true 且任务显式允许时才放行 COM；普通用户即使传 true 也无效。
            AllowCloudCom = options.UploaderIsAdmin && options.AllowCloudCom,
            ImageOrientation = NormalizeImageOrientation(options.ImageOrientation),
            PptLayout = pptLayout,
        };
    }

    // ------------------------------------------------------------------ 打印单趟
    public StationPrintResult PrintPdf(
        string pdfPath,
        StationPreparedPdf prepared,
        StationPrintOptions options,
        CancellationToken ct = default)
    {
        ObjectDisposedCheck();
        ArgumentNullException.ThrowIfNull(options);
        if (prepared is null)
        {
            return new StationPrintResult(false, "打印准备结果为空");
        }

        if (ct.IsCancellationRequested)
        {
            return new StationPrintResult(false, "打印已取消");
        }

        try
        {
            if (prepared.EffectivePageIndices is null || prepared.EffectivePageIndices.Count == 0)
            {
                return new StationPrintResult(false, "没有可打印的有效页");
            }

            var effectivePages = prepared.EffectivePageIndices;
            var colorMode = ColorModes.Normalize(options.ColorMode);
            var duplexMode = NormalizeDuplexMode(options.DuplexMode);
            var orientation = NormalizeOrientation(options.Orientation);
            // 硬规矩 1：单页硬闸门 —— 有效页数 ≤ 1 时即使请求 duplex=on 也按单面 off 打印。
            var useAutoDuplex = effectivePages.Count > 1
                && string.Equals((options.Duplex ?? string.Empty).Trim(), "on", StringComparison.OrdinalIgnoreCase);

            // 封面/单面页拆分（对齐桌面 MainWindow.SplitJobForSimplexPages）：
            // 仅自动双面、非 N-up 且 simplex_pages 与当前有效页有交集时拆分。
            // 先打单面页（Simplex），再打剩余页（保持原顺序的 AutoDuplex）；两者各自走 planner + 现有执行器。
            if (useAutoDuplex
                && !prepared.NupApplied
                && !string.IsNullOrWhiteSpace(options.SimplexPages))
            {
                var simplexSet = PageRange.SimplexPageSet(
                    options.PageRange,
                    prepared.TotalPages,
                    options.SimplexPages);
                var simplexPages = effectivePages.Where(simplexSet.Contains).ToList();
                if (simplexPages.Count > 0)
                {
                    if (simplexPages.Count == effectivePages.Count)
                    {
                        var allSimplexPlan = PrintSequencePlanner.Build(MakeSequenceOptions(
                            options,
                            effectivePages,
                            PrintSequenceMode.Simplex,
                            colorMode,
                            orientation,
                            duplexMode));
                        if (allSimplexPlan.SingleJob is null || allSimplexPlan.SingleSides is null)
                        {
                            return new StationPrintResult(false, "打印计划缺少单趟作业");
                        }

                        return ExecuteAndMap(
                            pdfPath,
                            allSimplexPlan.SingleJob,
                            allSimplexPlan.SingleSides,
                            colorMode,
                            orientation,
                            ct);
                    }

                    var bodyPages = effectivePages.Where(page => !simplexSet.Contains(page)).ToList();
                    var coverPlan = PrintSequencePlanner.Build(MakeSequenceOptions(
                        options,
                        simplexPages,
                        PrintSequenceMode.Simplex,
                        colorMode,
                        orientation,
                        duplexMode));
                    var bodyPlan = PrintSequencePlanner.Build(MakeSequenceOptions(
                        options,
                        bodyPages,
                        PrintSequenceMode.AutoDuplex,
                        colorMode,
                        orientation,
                        duplexMode));
                    if (coverPlan.SingleJob is null || coverPlan.SingleSides is null
                        || bodyPlan.SingleJob is null || bodyPlan.SingleSides is null)
                    {
                        return new StationPrintResult(false, "打印计划缺少单趟作业");
                    }

                    var coverResult = ExecuteAndMap(
                        pdfPath,
                        coverPlan.SingleJob,
                        coverPlan.SingleSides,
                        colorMode,
                        orientation,
                        ct);
                    if (!coverResult.Ok)
                    {
                        return coverResult;
                    }

                    return ExecuteAndMap(
                        pdfPath,
                        bodyPlan.SingleJob,
                        bodyPlan.SingleSides,
                        colorMode,
                        orientation,
                        ct);
                }
            }

            var sequencePlan = PrintSequencePlanner.Build(MakeSequenceOptions(
                options,
                effectivePages,
                useAutoDuplex ? PrintSequenceMode.AutoDuplex : PrintSequenceMode.Simplex,
                colorMode,
                orientation,
                duplexMode));
            if (sequencePlan.SingleJob is null || sequencePlan.SingleSides is null)
            {
                return new StationPrintResult(false, "打印计划缺少单趟作业");
            }

            return ExecuteAndMap(
                pdfPath,
                sequencePlan.SingleJob,
                sequencePlan.SingleSides,
                colorMode,
                orientation,
                ct);
        }
        catch (PrintBackendException exception)
        {
            return FromBackendException(exception);
        }
        catch (OperationCanceledException)
        {
            return new StationPrintResult(false, "打印已取消");
        }
        catch (Exception exception)
        {
            return new StationPrintResult(false, $"打印失败：{exception.GetType().Name}: {exception.Message}");
        }
    }

    private PrintSequenceOptions MakeSequenceOptions(
        StationPrintOptions options,
        IReadOnlyList<int> pages,
        PrintSequenceMode mode,
        string colorMode,
        string orientation,
        string duplexMode) => new()
        {
            Label = LabelFor(options),
            Pages = pages,
            Copies = Math.Clamp(options.Copies, 1, 100),
            Mode = mode,
            PrinterName = _printerName,
            JobName = JobNameFor(options),
            Paper = _paper,
            Orientation = orientation,
            DuplexMode = duplexMode,
            ColorMode = colorMode,
            Monochrome = colorMode != ColorModes.Color,
            Collate = options.Collate,
        };

    // ------------------------------------------------------------------ 手动双面
    public PrintPlan PlanManualDuplex(
        StationPreparedPdf prepared,
        StationPrintOptions options,
        bool secondRotate180 = true)
    {
        ObjectDisposedCheck();
        ArgumentNullException.ThrowIfNull(prepared);
        ArgumentNullException.ThrowIfNull(options);

        var pages = prepared.EffectivePageIndices ?? Array.Empty<int>();
        var colorMode = ColorModes.Normalize(options.ColorMode);
        var duplexMode = NormalizeDuplexMode(options.DuplexMode);
        var secondRotate = ManualDuplexPlanner.RotateSecondFor(secondRotate180, duplexMode);
        var label = LabelFor(options);
        var copies = Math.Clamp(options.Copies, 1, 100);

        IEnumerable<int>? simplexPages = null;
        if (!prepared.NupApplied && !string.IsNullOrWhiteSpace(options.SimplexPages) && pages.Count > 0)
        {
            var maxPage = prepared.SourcePageIndices.Count > 0
                ? prepared.SourcePageIndices.Max()
                : pages.Max();
            var simplex = PageRange.SimplexPageSet(options.PageRange, maxPage, options.SimplexPages);
            if (simplex.Count > 0)
            {
                simplexPages = simplex;
            }
        }

        // 硬规矩 2：页序/旋转/单面页切段全部由 ManualDuplexPlanner 唯一真相决定。
        // 单页（有效页数 ≤ 1）不进双面配对：按单面 FilePlan 生成（第二趟全空白，Runner 不会走 manual）。
        var filePlans = ManualDuplexPlanner.FilePlansForPages(
            label,
            pages,
            duplex: pages.Count > 1,
            simplexPages: simplexPages,
            secondRotate: secondRotate,
            colorMode: colorMode);

        return ManualDuplexPlanner.PlanPasses(
            filePlans,
            copies: copies,
            first: ManualDuplexPlanner.FirstOdd,
            reverseSecond: true,
            secondRotate180: secondRotate180,
            collate: options.Collate);
    }

    public StationPrintResult PrintPlanPass(
        string pdfPath,
        PrintPlan plan,
        int which,
        bool secondRotate180,
        StationPrintOptions options,
        CancellationToken ct = default)
    {
        ObjectDisposedCheck();
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(options);
        if (ct.IsCancellationRequested)
        {
            return new StationPrintResult(false, "打印已取消");
        }

        try
        {
            var optionColor = ColorModes.Normalize(options.ColorMode);
            var orientation = NormalizeOrientation(options.Orientation);
            var label = LabelFor(options);
            var slots = plan.PassSlots(which);
            var sides = new List<PrintSide>(slots.Count);
            foreach (var slot in slots)
            {
                var color = string.IsNullOrWhiteSpace(slot.ColorMode)
                    ? optionColor
                    : ColorModes.Normalize(slot.ColorMode);
                sides.Add(new PrintSide
                {
                    PageNumber = slot.Page,
                    SheetIndex = slot.SheetIndex,
                    Pass = which,
                    Rotation = slot.Rotate ? PrintRotation.Rotate180 : PrintRotation.None,
                    Label = string.IsNullOrEmpty(slot.Label) ? label : slot.Label,
                    Monochrome = color != ColorModes.Color,
                    ColorMode = color,
                });
            }

            if (sides.Count == 0)
            {
                return new StationPrintResult(false, "没有任何面可打印");
            }

            var job = new PrintJobSpec
            {
                JobName = $"{JobNameFor(options)} [pass {which}]",
                PrinterName = _printerName,
                Duplex = "off",
                DuplexMode = string.Empty,
                Paper = _paper,
                Orientation = orientation,
                Copies = 1,
                Monochrome = optionColor != ColorModes.Color,
                ColorMode = optionColor,
                SplitAllowed = false,
            };

            return ExecuteAndMap(pdfPath, job, sides, optionColor, orientation, ct);
        }
        catch (PrintBackendException exception)
        {
            return FromBackendException(exception);
        }
        catch (OperationCanceledException)
        {
            return new StationPrintResult(false, "打印已取消");
        }
        catch (Exception exception)
        {
            return new StationPrintResult(false, $"打印失败：{exception.GetType().Name}: {exception.Message}");
        }
    }

    // ------------------------------------------------------------------ 执行
    private StationPrintResult ExecuteAndMap(
        string pdfPath,
        PrintJobSpec job,
        IReadOnlyList<PrintSide> sides,
        string colorMode,
        string orientation,
        CancellationToken ct)
    {
        IPrintBackend? backend = null;
        try
        {
            if (ct.IsCancellationRequested)
            {
                return new StationPrintResult(false, "打印已取消");
            }

            if (sides.Count == 0)
            {
                return new StationPrintResult(false, "没有任何面可打印");
            }

            backend = _backendFactory is not null ? _backendFactory() : WinGdiPrintBackend.CreateReal();
            if (backend is null)
            {
                return new StationPrintResult(false, "无法创建打印后端");
            }

            if (backend.RecordOnly)
            {
                // RecordOnly 后端不持有像素也不触碰 PDFium：不提供 frameProvider。
                ChunkedPrintOrchestrator.Execute(backend, job, sides, ct);
            }
            else
            {
                var anyColorSide = sides.Any(side =>
                    ColorModes.Normalize(
                        string.IsNullOrWhiteSpace(side.ColorMode) ? colorMode : side.ColorMode) == ColorModes.Color);
                var deviceColorMode = anyColorSide ? ColorModes.Color : colorMode;
                using var frames = new RasterFrameSource(
                    pdfPath,
                    BuildRasterSettings(deviceColorMode, orientation));
                ChunkedPrintOrchestrator.Execute(backend, job, sides, side => frames.Render(side), ct);
            }

            return new StationPrintResult(true, "ok");
        }
        catch (PrintBackendException exception)
        {
            return FromBackendException(exception);
        }
        catch (OperationCanceledException)
        {
            return new StationPrintResult(false, "打印已取消");
        }
        catch (Exception exception)
        {
            return new StationPrintResult(false, $"打印失败：{exception.GetType().Name}: {exception.Message}");
        }
        finally
        {
            if (backend is not null)
            {
                try
                {
                    backend.Dispose();
                }
                catch (Exception)
                {
                }
            }
        }
    }

    private PrintRasterSettings BuildRasterSettings(string deviceColorMode, string orientation)
    {
        var (width, height) = PaperPixels(_paper, RasterDpi);
        if (string.Equals(orientation, "landscape", StringComparison.OrdinalIgnoreCase))
        {
            (width, height) = (height, width);
        }

        return new PrintRasterSettings
        {
            Dpi = RasterDpi,
            PrintableWidth = width,
            PrintableHeight = height,
            MonochromeDevice = deviceColorMode != ColorModes.Color,
            ColorMode = deviceColorMode,
        };
    }

    private static StationPrintResult FromBackendException(PrintBackendException exception)
    {
        var hasPartial = exception.PartialOutput
            || exception.Code == PrintErrorCodes.PartialMarker
            || exception.Message.Contains("[部分出纸]", StringComparison.Ordinal)
            || exception.Message.Contains("[已出纸]", StringComparison.Ordinal);
        var marker = hasPartial ? "[部分出纸] " : PrintErrorCodes.LegacyMarkerText(exception.Code);
        return new StationPrintResult(
            false,
            $"{marker}{exception.Code}: {exception.Message}");
    }

    // ------------------------------------------------------------------ 工具
    private static int DefaultPageCount(string pdfPath)
    {
        using var document = new PdfiumGrayDocument(pdfPath);
        return document.PageCount;
    }

    private static string NormalizeImageOrientation(string? value)
    {
        var raw = (value ?? string.Empty).Trim().ToLowerInvariant();
        return raw is "auto" or "portrait" or "landscape" ? raw : "auto";
    }

    private static string NormalizeOrientation(string? value)
    {
        var raw = (value ?? string.Empty).Trim().ToLowerInvariant();
        return raw is "portrait" or "landscape" ? raw : "portrait";
    }

    private static string NormalizeDuplexMode(string? value)
    {
        var raw = (value ?? string.Empty).Trim().ToLowerInvariant().Replace('_', '-');
        return raw is "short-edge" or "shortedge" ? "short-edge" : "long-edge";
    }

    private static string LabelFor(StationPrintOptions options)
    {
        if (!string.IsNullOrWhiteSpace(options.FileName))
        {
            return options.FileName;
        }

        return string.IsNullOrWhiteSpace(options.JobName) ? "document" : options.JobName;
    }

    private static string JobNameFor(StationPrintOptions options) =>
        string.IsNullOrWhiteSpace(options.JobName) ? "HN station" : options.JobName;

    private static (int Width, int Height) PaperPixels(string paper, int dpi)
    {
        var (widthMm, heightMm) = paper switch
        {
            "A3" => (297.0, 420.0),
            "A4" => (210.0, 297.0),
            "A5" => (148.0, 210.0),
            "A6" => (105.0, 148.0),
            "B5" => (176.0, 250.0),
            "LETTER" => (215.9, 279.4),
            "LEGAL" => (215.9, 355.6),
            _ => (210.0, 297.0),
        };
        return (
            (int)Math.Round(widthMm / 25.4 * dpi, MidpointRounding.AwayFromZero),
            (int)Math.Round(heightMm / 25.4 * dpi, MidpointRounding.AwayFromZero));
    }

    private static void ThrowIfCancelled(CancellationToken ct)
    {
        if (ct.IsCancellationRequested)
        {
            throw new StationPrintException("CANCELLED", "操作已取消");
        }
    }

    private static void CopyAtomic(string sourcePath, string destinationPath)
    {
        var directory = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var tempPath = destinationPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.Copy(sourcePath, tempPath, overwrite: false);
            File.Move(tempPath, destinationPath, overwrite: true);
            tempPath = string.Empty;
        }
        finally
        {
            if (tempPath.Length > 0)
            {
                TryDelete(tempPath);
            }
        }
    }

    private static void MoveReplace(string sourcePath, string destinationPath)
    {
        var directory = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        File.Move(sourcePath, destinationPath, overwrite: true);
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (!string.IsNullOrEmpty(path) && File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private void ObjectDisposedCheck()
    {
        if (_disposed)
        {
            throw new ObjectDisposedException(nameof(RealStationPrinter));
        }
    }

    public void Dispose()
    {
        _disposed = true;
    }

    private static class Native
    {
        [DllImport("winspool.drv", EntryPoint = "OpenPrinterW", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool OpenPrinterW(string pPrinterName, out IntPtr phPrinter, IntPtr pDefault);

        [DllImport("winspool.drv", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool ClosePrinter(IntPtr hPrinter);

        [DllImport("winspool.drv", EntryPoint = "GetPrinterW", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool GetPrinterW(IntPtr hPrinter, uint dwLevel, IntPtr pPrinter, uint cbBuf, out uint pcbNeeded);

        [StructLayout(LayoutKind.Sequential)]
        internal struct PRINTER_INFO_2
        {
            internal IntPtr pServerName;
            internal IntPtr pPrinterName;
            internal IntPtr pShareName;
            internal IntPtr pPortName;
            internal IntPtr pDriverName;
            internal IntPtr pComment;
            internal IntPtr pLocation;
            internal IntPtr pDevMode;
            internal IntPtr pSepFile;
            internal IntPtr pPrintProcessor;
            internal IntPtr pDatatype;
            internal IntPtr pParameters;
            internal IntPtr pSecurityDescriptor;
            internal uint Attributes;
            internal uint Priority;
            internal uint DefaultPriority;
            internal uint StartTime;
            internal uint UntilTime;
            internal uint Status;
            internal uint cJobs;
            internal uint AveragePPM;
        }
    }
}
