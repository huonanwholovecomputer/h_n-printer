using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;

namespace Hn.Documents.External;

public sealed record ComOfficeRunResult(
    bool Ok,
    string? Error,
    string? Code = null,
    bool TimedOut = false,
    bool Cancelled = false,
    int KilledProcesses = 0);

/// <summary>COM 转换运行器抽象：真实实现 <see cref="OutOfProcessComOfficeRunner"/>，测试注入假实现。</summary>
public interface IComOfficeRunner
{
    ComOfficeRunResult Run(string progId, string inputPath, string outputPdfPath, TimeSpan timeout, CancellationToken cancellationToken);
}

/// <summary>
/// Word/WPS COM 引擎（P1-03 降级链首选，显式 HN_OFFICE_COM=1 才进入默认编排；
/// 云端来源且未 AllowCloudCom 时由编排器跳过）。真实 COM 服务器为 out-of-proc；
/// 同族 Word/WPS 已在运行则 COM_BUSY 避免附着用户文档；独立 STA 线程、超时/取消仅杀本次新起进程；
/// 输出必须为 %PDF 否则删残片交编排器降级。
/// </summary>
public sealed class ComOfficeEngine : IOfficeConversionEngine
{
    private readonly IComOfficeRunner _runner;
    private readonly string _progId;
    private readonly TimeSpan _timeout;

    public ComOfficeEngine(string name, string progId, IComOfficeRunner? runner = null, TimeSpan? timeout = null, bool spreadsheet = false,
        Hn.Documents.Conversion.XlsxLayoutOptions? xlsxLayout = null)
    {
        Name = string.IsNullOrWhiteSpace(name) ? throw new ArgumentException("name 不能为空", nameof(name)) : name;
        _progId = string.IsNullOrWhiteSpace(progId) ? throw new ArgumentException("progId 不能为空", nameof(progId)) : progId;
        _runner = runner ?? new OutOfProcessComOfficeRunner(xlsxLayout);
        _timeout = timeout ?? TimeSpan.FromSeconds(90);
        IsSpreadsheetComEngine = spreadsheet;
    }

    public string Name { get; }
    public bool IsComEngine => true;
    public bool IsSpreadsheetComEngine { get; }

    public async Task<ExternalConversionResult> ConvertAsync(string inputPath, string outputPdfPath, CancellationToken cancellationToken = default)
    {
        await Task.CompletedTask;
        var stopwatch = Stopwatch.StartNew();
        if (string.IsNullOrWhiteSpace(inputPath) || !File.Exists(inputPath))
        {
            return new ExternalConversionResult(false, $"要转换的 Office 文件不存在：{inputPath}", outputPdfPath, "DOCUMENT_NOT_FOUND");
        }

        if (string.IsNullOrWhiteSpace(outputPdfPath))
        {
            return new ExternalConversionResult(false, "输出 PDF 路径不能为空", outputPdfPath ?? string.Empty, "BAD_OUTPUT");
        }

        ComOfficeRunResult run;
        try
        {
            run = _runner.Run(_progId, Path.GetFullPath(inputPath), Path.GetFullPath(outputPdfPath), _timeout, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            TryDelete(outputPdfPath);
            stopwatch.Stop();
            return new ExternalConversionResult(false, $"{Name} COM 转换异常：{exception.Message}", outputPdfPath, "COM_FAILED", exception, stopwatch.ElapsedMilliseconds);
        }

        stopwatch.Stop();
        if (run.Cancelled)
        {
            TryDelete(outputPdfPath);
            return new ExternalConversionResult(false, $"{Name} COM 转换已取消（清理进程 {run.KilledProcesses} 个）", outputPdfPath, "CANCELLED", ElapsedMs: stopwatch.ElapsedMilliseconds);
        }

        if (run.TimedOut)
        {
            TryDelete(outputPdfPath);
            return new ExternalConversionResult(false, $"{Name} COM 转换超时（清理进程 {run.KilledProcesses} 个）", outputPdfPath, "TIMEOUT", ElapsedMs: stopwatch.ElapsedMilliseconds);
        }

        if (!run.Ok)
        {
            TryDelete(outputPdfPath);
            return new ExternalConversionResult(false, run.Error ?? $"{Name} COM 转换失败", outputPdfPath, run.Code ?? "CONVERT_FAILED", ElapsedMs: stopwatch.ElapsedMilliseconds);
        }

        if (!PdfProductValidator.LooksLikePdf(outputPdfPath))
        {
            TryDelete(outputPdfPath);
            return new ExternalConversionResult(false, $"{Name} COM 产物无效（空文件或非 PDF），已丢弃", outputPdfPath, "CONVERT_FAILED", ElapsedMs: stopwatch.ElapsedMilliseconds);
        }

        return new ExternalConversionResult(true, null, Path.GetFullPath(outputPdfPath), ElapsedMs: stopwatch.ElapsedMilliseconds, Engine: Name);
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception)
        {
            // 清理残片失败不覆盖原始错误
        }
    }
}

/// <summary>
/// 真实出进程 COM 运行器（反射 IDispatch，不新增 Interop 包；仅 Windows）：
///   · Word/WPS 同族进程已存在 ⇒ COM_BUSY（不附着/不杀现有进程）；
///   · 独立 STA 线程；超时/取消仅杀本次调用新出现的 WINWORD/wps/wpsoffice/et 进程树；
///   · DisplayAlerts=0、AutomationSecurity=3（禁用宏）、ReadOnly/AddToRecentFiles=false/Visible=false；
///   · 仅显式 HN_OFFICE_COM=1 使用；真实 Word/WPS 冒烟需待无同名进程环境单独验证。
/// </summary>
public sealed class OutOfProcessComOfficeRunner : IComOfficeRunner
{
    private readonly Hn.Documents.Conversion.XlsxLayoutOptions? _xlsxLayout;

    public OutOfProcessComOfficeRunner(Hn.Documents.Conversion.XlsxLayoutOptions? xlsxLayout = null)
    {
        _xlsxLayout = xlsxLayout;
    }

    private static readonly string[] WordProcesses = { "WINWORD" };
    private static readonly string[] WpsProcesses = { "wps", "wpsoffice", "et" };
    private static readonly string[] ExcelProcesses = { "EXCEL" };

    public ComOfficeRunResult Run(string progId, string inputPath, string outputPdfPath, TimeSpan timeout, CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows())
        {
            return new ComOfficeRunResult(false, "COM 引擎仅支持 Windows", "COM_UNSUPPORTED");
        }

        var family = ResolveProcessFamily(progId) switch
        {
            "excel" => ExcelProcesses,
            "word" => WordProcesses,
            _ => WpsProcesses,
        };
        var existing = SnapshotProcessIds(family);
        if (existing.Count > 0)
        {
            return new ComOfficeRunResult(false, $"检测到已运行的 {string.Join("/", family)} 进程，为避免干扰跳过 COM 引擎", "COM_BUSY");
        }

        var type = Type.GetTypeFromProgID(progId);
        if (type is null)
        {
            return new ComOfficeRunResult(false, $"未注册 COM ProgID：{progId}", "COM_NOT_INSTALLED");
        }

        ComOfficeRunResult? outcome = null;
        using var done = new ManualResetEventSlim(false);
        var worker = new Thread(() =>
        {
            try
            {
                if (IsExcelProgId(progId))
                {
                    ConvertExcelViaCom(type, inputPath, outputPdfPath, _xlsxLayout);
                }
                else
                {
                    ConvertViaCom(type, inputPath, outputPdfPath);
                }
                outcome = new ComOfficeRunResult(true, null);
            }
            catch (Exception exception)
            {
                TryDelete(outputPdfPath);
                outcome = new ComOfficeRunResult(false, $"COM 转换失败：{exception.Message}", "CONVERT_FAILED");
            }
            finally
            {
                done.Set();
            }
        })
        {
            IsBackground = true,
            Name = "HnComOffice-" + progId,
        };
        worker.SetApartmentState(ApartmentState.STA);
        worker.Start();

        var deadline = Stopwatch.StartNew();
        while (!done.Wait(50))
        {
            if (cancellationToken.IsCancellationRequested)
            {
                var killed = KillNewProcesses(family, existing);
                TryDelete(outputPdfPath);
                return new ComOfficeRunResult(false, "COM 转换已取消", "CANCELLED", Cancelled: true, KilledProcesses: killed);
            }

            if (deadline.Elapsed >= timeout)
            {
                var killed = KillNewProcesses(family, existing);
                TryDelete(outputPdfPath);
                return new ComOfficeRunResult(false, $"COM 转换超时（{timeout.TotalSeconds:0}s）", "TIMEOUT", TimedOut: true, KilledProcesses: killed);
            }
        }

        return outcome ?? new ComOfficeRunResult(false, "COM 未返回结果", "CONVERT_FAILED");
    }

    private static bool IsExcelProgId(string progId) =>
        progId.Contains("Excel", StringComparison.OrdinalIgnoreCase)
        || progId.StartsWith("KET.", StringComparison.OrdinalIgnoreCase);

    /// <summary>COM 服务器族：WPS 文字/表格共用 wps/wpsoffice/et 守卫，微软 Excel 独立 EXCEL，Word 独立 WINWORD。</summary>
    internal static string ResolveProcessFamily(string progId)
    {
        if (progId.StartsWith("KET.", StringComparison.OrdinalIgnoreCase)
            || progId.StartsWith("KWps", StringComparison.OrdinalIgnoreCase))
        {
            return "wps";
        }

        if (progId.Contains("Excel", StringComparison.OrdinalIgnoreCase))
        {
            return "excel";
        }

        return progId.Contains("Word", StringComparison.OrdinalIgnoreCase) ? "word" : "wps";
    }

    private static void ConvertExcelViaCom(Type type, string inputPath, string outputPath, Hn.Documents.Conversion.XlsxLayoutOptions? layout = null)
    {
        object? application = null;
        object? workbooks = null;
        object? workbook = null;
        object? sheet = null;
        object? pageSetup = null;
        try
        {
            application = Activator.CreateInstance(type) ?? throw new InvalidOperationException($"无法创建 COM 对象 {type.FullName}");
            SetProperty(application, "Visible", false);
            SetProperty(application, "DisplayAlerts", false);
            TrySetProperty(application, "AutomationSecurity", 3);
            TrySetProperty(application, "EnableEvents", false);
            workbooks = GetProperty(application, "Workbooks") ?? throw new InvalidOperationException("Excel COM 没有 Workbooks 属性");
            // Workbooks.Open(FileName, UpdateLinks=0, ReadOnly=true, Format, Password, WriteResPassword, IgnoreReadOnlyRecommended=true)
            workbook = InvokeMethod(workbooks, "Open", inputPath, 0, true, Type.Missing, Type.Missing, Type.Missing, true)
                ?? throw new InvalidOperationException("Workbooks.Open 返回空");
            object exportTarget = workbook;
            if (layout is not null)
            {
                object? sheets = null;
                try
                {
                    sheets = GetProperty(workbook, "Worksheets");
                    if (sheets is not null && !string.IsNullOrWhiteSpace(layout.Sheet))
                    {
                        try { sheet = InvokeMethod(sheets, "Item", layout.Sheet); } catch (Exception) { sheet = null; }
                    }

                    sheet ??= GetProperty(workbook, "ActiveSheet");
                    if (sheet is not null)
                    {
                        pageSetup = GetProperty(sheet, "PageSetup");
                        if (pageSetup is not null) ApplyExcelPageSetup(pageSetup, layout);
                        if (string.Equals(layout.PrintRange, "active", StringComparison.OrdinalIgnoreCase)) exportTarget = sheet;
                    }
                }
                finally
                {
                    if (sheets is not null) TryRelease(sheets);
                }
            }

            // ExportAsFixedFormat(Type=0(xlTypePDF), Filename, Quality=0, IncludeDocProperties=false, IgnorePrintAreas=false, From, To, OpenAfterPublish=false)
            InvokeMethod(exportTarget, "ExportAsFixedFormat", 0, outputPath, 0, false, false, Type.Missing, Type.Missing, false);
        }
        finally
        {
            if (pageSetup is not null) TryRelease(pageSetup);
            if (sheet is not null) TryRelease(sheet);
            if (workbook is not null)
            {
                TryInvoke(workbook, "Close", false);
                TryRelease(workbook);
            }

            if (workbooks is not null)
            {
                TryRelease(workbooks);
            }

            if (application is not null)
            {
                TryInvoke(application, "Quit");
                TryRelease(application);
            }
        }
    }

    /// <summary>
    /// 应用主窗口「表格版式」到 Excel/WPS 表格 PageSetup（属性通过反射晚绑定；个别属性 WPS 不支持时忽略）。
    /// </summary>
    private static void ApplyExcelPageSetup(object pageSetup, Hn.Documents.Conversion.XlsxLayoutOptions layout)
    {
        var paper = layout.PaperSize?.Trim().ToUpperInvariant() switch
        {
            "A3" => 8,
            "A5" => 11,
            "LETTER" => 1,
            "LEGAL" => 5,
            "B5" => 13,
            _ => 9,
        };
        TrySetProperty(pageSetup, "PaperSize", paper);
        if (string.Equals(layout.Orientation, "landscape", StringComparison.OrdinalIgnoreCase)) TrySetProperty(pageSetup, "Orientation", 2);
        else if (string.Equals(layout.Orientation, "portrait", StringComparison.OrdinalIgnoreCase)) TrySetProperty(pageSetup, "Orientation", 1);

        switch ((layout.Fit ?? "").Trim().ToLowerInvariant())
        {
            case "cols":
                TrySetProperty(pageSetup, "Zoom", false);
                TrySetProperty(pageSetup, "FitToPagesWide", 1);
                TrySetProperty(pageSetup, "FitToPagesTall", false);
                break;
            case "rows":
                TrySetProperty(pageSetup, "Zoom", false);
                TrySetProperty(pageSetup, "FitToPagesWide", false);
                TrySetProperty(pageSetup, "FitToPagesTall", 1);
                break;
            case "sheet":
                TrySetProperty(pageSetup, "Zoom", false);
                TrySetProperty(pageSetup, "FitToPagesWide", 1);
                TrySetProperty(pageSetup, "FitToPagesTall", 1);
                break;
            case "none":
                TrySetProperty(pageSetup, "Zoom", true);
                break;
        }

        TrySetProperty(pageSetup, "CenterHorizontally", layout.CenterH);
        TrySetProperty(pageSetup, "LeftHeader", layout.Header ?? "");
        TrySetProperty(pageSetup, "LeftFooter", layout.Footer ?? "");
    }

    private static void ConvertViaCom(Type type, string inputPath, string outputPath)
    {
        object? application = null;
        object? documents = null;
        object? document = null;
        try
        {
            application = Activator.CreateInstance(type) ?? throw new InvalidOperationException($"无法创建 COM 对象 {type.FullName}");
            SetProperty(application, "Visible", false);
            SetProperty(application, "DisplayAlerts", 0);
            TrySetProperty(application, "AutomationSecurity", 3); // msoAutomationSecurityForceDisable
            TrySetProperty(application, "ScreenUpdating", false);
            documents = GetProperty(application, "Documents") ?? throw new InvalidOperationException("COM 服务器没有 Documents 属性");
            document = InvokeMethod(documents, "Open",
                inputPath, false, true, false, Type.Missing, Type.Missing, false, Type.Missing, Type.Missing,
                Type.Missing, Type.Missing, false, true, Type.Missing, true, Type.Missing)
                ?? throw new InvalidOperationException("Documents.Open 返回空");
            InvokeMethod(document, "ExportAsFixedFormat",
                outputPath, 17, false, 0, 0, Type.Missing, Type.Missing, Type.Missing,
                false, false, 0, false, false, false);
        }
        finally
        {
            if (document is not null)
            {
                TryInvoke(document, "Close", false);
                TryRelease(document);
            }

            if (documents is not null)
            {
                TryRelease(documents);
            }

            if (application is not null)
            {
                TryInvoke(application, "Quit", false);
                TryRelease(application);
            }
        }
    }

    private static void SetProperty(object target, string name, object value) =>
        target.GetType().InvokeMember(name, BindingFlags.SetProperty, null, target, new[] { value });

    private static void TrySetProperty(object target, string name, object value)
    {
        try { SetProperty(target, name, value); } catch (Exception) { }
    }

    private static object? GetProperty(object target, string name) =>
        target.GetType().InvokeMember(name, BindingFlags.GetProperty, null, target, null);

    private static object? InvokeMethod(object target, string name, params object?[] arguments) =>
        target.GetType().InvokeMember(name, BindingFlags.InvokeMethod, null, target, arguments);

    private static void TryInvoke(object target, string name, params object?[] arguments)
    {
        try { InvokeMethod(target, name, arguments); } catch (Exception) { }
    }

    private static void TryRelease(object? comObject)
    {
        try
        {
            if (OperatingSystem.IsWindows() && comObject is not null && Marshal.IsComObject(comObject))
            {
                Marshal.FinalReleaseComObject(comObject);
            }
        }
        catch (Exception)
        {
        }
    }

    private static HashSet<int> SnapshotProcessIds(string[] names)
    {
        var ids = new HashSet<int>();
        foreach (var name in names)
        {
            foreach (var process in Process.GetProcessesByName(name))
            {
                using (process)
                {
                    ids.Add(process.Id);
                }
            }
        }

        return ids;
    }

    private static int KillNewProcesses(string[] names, HashSet<int> existing)
    {
        var killed = 0;
        foreach (var name in names)
        {
            foreach (var process in Process.GetProcessesByName(name))
            {
                using (process)
                {
                    if (existing.Contains(process.Id))
                    {
                        continue;
                    }

                    try
                    {
                        process.Kill(entireProcessTree: true);
                        killed++;
                    }
                    catch (Exception)
                    {
                    }
                }
            }
        }

        return killed;
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception)
        {
        }
    }
}
