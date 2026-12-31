using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using Hn.Core.Presentation;
using Hn.Raster;

namespace Hn.Documents.Presentation;

/// <summary>
/// PowerPoint / WPS 演示专用 out-of-proc COM 运行器（与 Word/Excel 的 <c>OutOfProcessComOfficeRunner</c> 独立，
/// 不改动既有 Word/Excel 行为）：
///   · 独立 STA 线程；Visible=False、DisplayAlerts=1、AutomationSecurity=3（云端 fail-closed）；
///   · 真实激活用 CoCreateInstance(CLSCTX_LOCAL_SERVER)（对齐 Python DispatchEx 私有实例）；
///     若已有同族进程且未出现新进程，则视为附着风险，直接 COM_BUSY 跳过（绝不调用 Quit 触碰用户实例）；
///   · 超时/取消只结束本次新出现的 POWERPNT/wpp/wps/wpsoffice 进程；
///   · 只读打开临时副本；PowerPoint 隐藏页在副本上取消 SlideShowTransition.Hidden；
///   · 逐项设置 PrintOptions 并记录 applied；PowerPoint 加框导出后由 <see cref="PdfFrameOverlay"/> 补画；
///   · WPS 备注页不支持 → 返回 WPS_NOTES_UNSUPPORTED 交编排降级到 PowerPoint。
/// </summary>
internal sealed class OutOfProcessPresentationComRunner : IPptComRunner
{
    private static readonly Guid IidIDispatch = new("00020400-0000-0000-C000-000000000046");
    private const uint ClsctxLocalServer = 0x4;
    private const uint CoinitApartmentThreaded = 0x2;

    private readonly Func<string, object?>? _applicationFactory;

    public OutOfProcessPresentationComRunner()
    {
    }

    /// <summary>测试注入：按 ProgID 返回假 COM Application，绕过真实进程/CoCreateInstance。</summary>
    internal OutOfProcessPresentationComRunner(Func<string, object?> applicationFactory)
    {
        _applicationFactory = applicationFactory ?? throw new ArgumentNullException(nameof(applicationFactory));
    }

    public PptComRunResult Run(
        string engine,
        string progId,
        string inputPath,
        string outputPdfPath,
        PptLayoutOptions options,
        bool fromCloud,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows())
        {
            return new PptComRunResult(false, "COM 引擎仅支持 Windows", PptErrorCodes.ComUnsupported);
        }

        var family = _applicationFactory is null ? ProcessFamily(engine) : Array.Empty<string>();
        var existing = _applicationFactory is null ? SnapshotProcessIds(family) : new HashSet<int>();
        var state = new RunState();
        PptComRunResult? outcome = null;
        using var done = new ManualResetEventSlim(false);

        var worker = new Thread(() =>
        {
            object? application = null;
            var coInitialized = false;
            try
            {
                if (_applicationFactory is null)
                {
                    var hrInit = CoInitializeEx(IntPtr.Zero, CoinitApartmentThreaded);
                    coInitialized = hrInit is 0 or 1; // S_OK / S_FALSE
                }

                if (_applicationFactory is not null)
                {
                    application = _applicationFactory(progId)
                        ?? throw new InvalidOperationException($"无法创建 COM 应用对象 {progId}");
                }
                else
                {
                    application = CreatePrivateComApplication(progId);
                    if (existing.Count > 0 && !HasNewProcess(family, existing))
                    {
                        // 已有用户在用的同族实例且没有新进程：视为附着风险，不调用任何 setter/Quit。
                        TryRelease(application);
                        application = null;
                        outcome = new PptComRunResult(
                            false,
                            $"检测到已运行的 {string.Join("/", family)} 进程，无法确认私有 COM 实例，已跳过 {PptOptions.EngineLabel(engine)} 以免影响用户文档",
                            PptErrorCodes.ComBusy);
                        return;
                    }
                }

                outcome = ConvertCore(engine, progId, application, inputPath, outputPdfPath, options, fromCloud);
            }
            catch (ComNotInstalledException exception)
            {
                TryDelete(outputPdfPath);
                outcome = new PptComRunResult(false, exception.Message, PptErrorCodes.ComNotInstalled);
            }
            catch (Exception exception)
            {
                TryDelete(outputPdfPath);
                outcome = new PptComRunResult(
                    false,
                    $"{PptOptions.EngineLabel(engine)} COM 转换失败：{DescribeException(exception)}",
                    PptErrorCodes.ComFailed);
            }
            finally
            {
                if (application is not null)
                {
                    TryRelease(application);
                }

                if (coInitialized)
                {
                    CoUninitialize();
                }

                if (state.Abandoned)
                {
                    TryDelete(outputPdfPath);
                }

                done.Set();
            }
        })
        {
            IsBackground = true,
            Name = "HnPptCom-" + progId,
        };
        worker.SetApartmentState(ApartmentState.STA);
        worker.Start();

        var deadline = Stopwatch.StartNew();
        while (!done.Wait(50))
        {
            if (cancellationToken.IsCancellationRequested)
            {
                state.Abandoned = true;
                var killed = KillNewProcesses(family, existing);
                TryDelete(outputPdfPath);
                return new PptComRunResult(false, "COM 转换已取消", PptErrorCodes.Cancelled, Cancelled: true, KilledProcesses: killed);
            }

            if (deadline.Elapsed >= timeout)
            {
                state.Abandoned = true;
                var killed = KillNewProcesses(family, existing);
                TryDelete(outputPdfPath);
                return new PptComRunResult(false, $"COM 转换超时（{timeout.TotalSeconds:0}s）", PptErrorCodes.Timeout, TimedOut: true, KilledProcesses: killed);
            }
        }

        // 正常结束：等我们新起的实例退出，超时只杀新进程（绝不碰既有用户进程）。
        if (_applicationFactory is null && family.Length > 0)
        {
            WaitForNewProcessesExit(family, existing, TimeSpan.FromSeconds(3));
            KillNewProcesses(family, existing);
        }

        return outcome ?? new PptComRunResult(false, "COM 未返回结果", PptErrorCodes.ComFailed);
    }

    private static PptComRunResult ConvertCore(
        string engine,
        string progId,
        object application,
        string inputPath,
        string outputPdfPath,
        PptLayoutOptions options,
        bool fromCloud)
    {
        var label = PptOptions.EngineLabel(engine);
        var normalized = PptOptions.Normalize(options);
        var layout = normalized.Layout;
        var slidesPerPage = normalized.SlidesPerPage;
        var order = normalized.HandoutOrder;
        var orientation = normalized.HandoutOrientation;
        var frame = normalized.FrameSlides;
        var hidden = normalized.PrintHidden;

        var applied = new Dictionary<string, bool>(StringComparer.Ordinal);
        var hardened = new Dictionary<string, bool>(StringComparer.Ordinal);
        var warnings = new List<string>();

        object? presentations = null;
        object? presentation = null;
        object? slides = null;
        object? pageSetup = null;
        object? printOptions = null;
        try
        {
            // 打开前的应用级加固（PowerPoint 枚举：DisplayAlerts ppAlertsNone=1；AutomationSecurity ForceDisable=3）。
            hardened["Visible=False"] = TrySetProperty(application, "Visible", false);
            hardened["DisplayAlerts=ppAlertsNone"] = TrySetProperty(application, "DisplayAlerts", 1);
            hardened["AutomationSecurity=3"] = TrySetProperty(application, "AutomationSecurity", 3);
            if (fromCloud && !hardened["AutomationSecurity=3"])
            {
                return new PptComRunResult(
                    false,
                    $"{label} COM 服务器无法设置 AutomationSecurity=3，拒绝打开云端演示文稿（fail-closed）",
                    PptErrorCodes.ComHardeningFailed,
                    Hardened: hardened,
                    Layout: layout);
            }

            presentations = GetProperty(application, "Presentations")
                ?? throw new InvalidOperationException("COM 服务器没有 Presentations 属性");
            // Presentations.Open(FileName, ReadOnly, Untitled, WithWindow)：只读打开临时副本、不弹窗。
            presentation = InvokeMethod(presentations, "Open", inputPath, true, false, false)
                ?? throw new InvalidOperationException("Presentations.Open 返回空");

            slides = TryGetProperty(presentation, "Slides");
            var slideCount = 0;
            if (slides is not null)
            {
                try
                {
                    slideCount = Convert.ToInt32(GetProperty(slides, "Count") ?? 0);
                }
                catch (Exception)
                {
                    slideCount = 0;
                }
            }

            pageSetup = TryGetProperty(presentation, "PageSetup");
            double slideWidth = 0;
            double slideHeight = 0;
            if (pageSetup is not null)
            {
                slideWidth = SafeDouble(TryGetProperty(pageSetup, "SlideWidth"));
                slideHeight = SafeDouble(TryGetProperty(pageSetup, "SlideHeight"));
            }

            var slideAspect = slideWidth > 0 && slideHeight > 0 ? slideWidth / slideHeight : 0;

            if (engine == PptOptions.EngineWps && layout == PptOptions.LayoutNotes)
            {
                // WPS ExportAsFixedFormat(OutputType=5) 实测 E_FAIL：明确失败，让链降到 PowerPoint。
                return new PptComRunResult(
                    false,
                    "WPS 演示不支持导出备注页（请用 PowerPoint，或改用其他版式）",
                    PptErrorCodes.WpsNotesUnsupported,
                    OptionsApplied: new Dictionary<string, bool> { ["layout"] = false },
                    Hardened: hardened,
                    SlideCount: slideCount,
                    SlideAspect: slideAspect);
            }

            if (layout is PptOptions.LayoutHandouts or PptOptions.LayoutNotes or PptOptions.LayoutOutline
                && orientation is PptOptions.OrientationPortrait or PptOptions.OrientationLandscape)
            {
                // msoOrientationVertical=1 / msoOrientationHorizontal=2
                var ok = pageSetup is not null
                    && TrySetProperty(pageSetup, "NotesOrientation", orientation == PptOptions.OrientationPortrait ? 1 : 2);
                applied["handout_orientation"] = ok;
                if (!ok)
                {
                    warnings.Add(pageSetup is null
                        ? $"{label}: 取不到 PageSetup，方向设置（NotesOrientation）未生效"
                        : $"{label}: PageSetup.NotesOrientation 设置失败");
                }
            }

            var outputType = PptPrinter.OutputTypeCode(layout, slidesPerPage);
            var orderCode = PptPrinter.HandoutOrderCode(order);
            var hiddenCode = hidden ? -1 : 0;

            printOptions = TryGetProperty(presentation, "PrintOptions");
            var poSet = new Dictionary<string, bool>(StringComparer.Ordinal)
            {
                ["OutputType"] = false,
                ["HandoutOrder"] = false,
                ["FrameSlides"] = false,
                ["PrintHiddenSlides"] = false,
            };
            if (printOptions is not null)
            {
                poSet["OutputType"] = TrySetProperty(printOptions, "OutputType", outputType);
                if (!poSet["OutputType"])
                {
                    warnings.Add($"{label}: PrintOptions.OutputType={outputType} 设置失败");
                }

                if (layout == PptOptions.LayoutHandouts)
                {
                    poSet["HandoutOrder"] = TrySetProperty(printOptions, "HandoutOrder", orderCode);
                    if (!poSet["HandoutOrder"])
                    {
                        warnings.Add($"{label}: PrintOptions.HandoutOrder 设置失败");
                    }
                }

                poSet["FrameSlides"] = TrySetProperty(printOptions, "FrameSlides", frame ? -1 : 0);
                if (!poSet["FrameSlides"])
                {
                    warnings.Add($"{label}: PrintOptions.FrameSlides 设置失败");
                }

                poSet["PrintHiddenSlides"] = TrySetProperty(printOptions, "PrintHiddenSlides", hiddenCode);
                if (!poSet["PrintHiddenSlides"])
                {
                    warnings.Add($"{label}: PrintOptions.PrintHiddenSlides 设置失败");
                }
            }
            else
            {
                warnings.Add($"{label}: 取不到 PrintOptions（将只靠 ExportAsFixedFormat 参数）");
            }

            // 逐项记账：WPS 导出靠 PrintOptions（setter 失败记 false）；PowerPoint 的 OutputType/HandoutOrder
            // 由 ExportAsFixedFormat 参数控制（参数传了即算生效）。
            if (engine == PptOptions.EngineWps)
            {
                applied["layout"] = poSet["OutputType"];
            }
            else
            {
                applied["layout"] = true;
            }

            if (layout == PptOptions.LayoutHandouts)
            {
                if (engine == PptOptions.EngineWps)
                {
                    applied["slides_per_page"] = poSet["OutputType"];
                    applied["handout_order"] = poSet["OutputType"] && poSet["HandoutOrder"];
                }
                else
                {
                    applied["slides_per_page"] = true;
                    applied["handout_order"] = true;
                }
            }

            if (layout is PptOptions.LayoutSlides or PptOptions.LayoutHandouts or PptOptions.LayoutNotes)
            {
                if (engine == PptOptions.EnginePowerPoint)
                {
                    // PowerPoint 导出恒不含隐藏页：在临时副本上取消隐藏后再导出（源文件不碰）。
                    var unhideFailed = false;
                    if (hidden && slides is not null && slideCount > 0)
                    {
                        for (var i = 1; i <= slideCount; i++)
                        {
                            try
                            {
                                var slide = GetItem(slides, i)
                                    ?? throw new InvalidOperationException("Slides.Item 返回空");
                                var transition = GetProperty(slide, "SlideShowTransition")
                                    ?? throw new InvalidOperationException("SlideShowTransition 为空");
                                var current = Convert.ToInt32(GetProperty(transition, "Hidden") ?? 0);
                                if (current != 0)
                                {
                                    SetProperty(transition, "Hidden", 0);
                                }
                            }
                            catch (Exception)
                            {
                                unhideFailed = true;
                                warnings.Add($"PowerPoint: 取消第 {i} 页隐藏失败（打印隐藏页可能不完整）");
                            }
                        }
                    }

                    applied["print_hidden"] = !hidden || !unhideFailed;
                    applied["frame_slides"] = !frame; // frame=true 时由导出后补画结果覆盖
                }
                else
                {
                    applied["print_hidden"] = !hidden || poSet["PrintHiddenSlides"];
                    applied["frame_slides"] = !frame || poSet["FrameSlides"];
                }
            }

            // ExportAsFixedFormat 参数与 Python 逐项一致：
            // (Path, 2=PDF, 2=Print, FrameSlides, HandoutOrder, OutputType, PrintHiddenSlides,
            //  PrintRange=None, RangeType=1(ppPrintAll), SlideShowName="",
            //  IncludeDocProperties=False, KeepIRMSettings=True, DocStructureTags=True,
            //  BitmapMissingFonts=True, UseISO19005_1=False)
            var exportArgs = new object?[]
            {
                outputPdfPath, 2, 2,
                frame ? -1 : 0,
                orderCode, outputType,
                hiddenCode,
                null, 1, string.Empty,
                false, true, true, true, false,
            };
            try
            {
                InvokeMethod(presentation, "ExportAsFixedFormat", exportArgs);
            }
            catch (Exception) when (Marshal.IsComObject(presentation))
            {
                // 个别 COM 版本对 VT_NULL 的 PrintRange 敏感：按 COM 省略参数（Type.Missing）重试一次。
                try
                {
                    exportArgs[7] = Type.Missing;
                    InvokeMethod(presentation, "ExportAsFixedFormat", exportArgs);
                }
                catch (Exception retryException)
                {
                    throw new InvalidOperationException(
                        $"{label} ExportAsFixedFormat 失败: {DescribeException(retryException)}", retryException);
                }
            }
            catch (Exception exception)
            {
                throw new InvalidOperationException(
                    $"{label} ExportAsFixedFormat 失败: {DescribeException(exception)}", exception);
            }

            if (!File.Exists(outputPdfPath) || new FileInfo(outputPdfPath).Length <= 0)
            {
                throw new InvalidOperationException(
                    $"{label} 报告成功但没有生成 PDF: {Path.GetFileName(inputPath)}");
            }

            if (engine == PptOptions.EnginePowerPoint
                && layout is PptOptions.LayoutSlides or PptOptions.LayoutHandouts or PptOptions.LayoutNotes
                && frame)
            {
                var framed = slideAspect > 0 && PdfFrameOverlay.Apply(outputPdfPath, slideAspect, layout);
                applied["frame_slides"] = framed;
                if (!framed)
                {
                    warnings.Add("PowerPoint: 幻灯片加框未生效（未能在导出的 PDF 里识别出幻灯片区域）");
                }
            }

            var warning = warnings.Count > 0 ? string.Join("；", warnings) : null;
            return new PptComRunResult(
                true,
                null,
                null,
                OptionsApplied: applied,
                Hardened: hardened,
                Warning: warning,
                SlideCount: slideCount,
                SlideAspect: slideAspect,
                Layout: layout);
        }
        finally
        {
            if (presentation is not null)
            {
                TryInvoke(presentation, "Close");
                TryRelease(presentation);
            }

            if (presentations is not null)
            {
                TryRelease(presentations);
            }

            if (slides is not null)
            {
                TryRelease(slides);
            }

            if (pageSetup is not null)
            {
                TryRelease(pageSetup);
            }

            if (printOptions is not null)
            {
                TryRelease(printOptions);
            }

            if (application is not null)
            {
                TryInvoke(application, "Quit");
                TryRelease(application);
            }
        }
    }

    private static object CreatePrivateComApplication(string progId)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new ComNotInstalledException("COM 引擎仅支持 Windows");
        }

        var hr = CLSIDFromProgID(progId, out var clsid);
        if (hr != 0)
        {
            throw new ComNotInstalledException($"未注册 COM ProgID：{progId}（0x{hr:X8}）");
        }

        var iid = IidIDispatch;
        var createHr = CoCreateInstance(ref clsid, IntPtr.Zero, ClsctxLocalServer, ref iid, out var unknown);
        if (createHr != 0 || unknown == IntPtr.Zero)
        {
            throw new ComNotInstalledException($"无法创建 COM 实例 {progId}（0x{createHr:X8}）");
        }

        try
        {
            return Marshal.GetObjectForIUnknown(unknown);
        }
        finally
        {
            Marshal.Release(unknown);
        }
    }

    private static string[] ProcessFamily(string engine) =>
        engine == PptOptions.EnginePowerPoint
            ? new[] { "POWERPNT", "powerpoint" }
            : new[] { "wpp", "wps", "wpsoffice" };

    private static bool HasNewProcess(string[] family, HashSet<int> existing)
    {
        foreach (var name in family)
        {
            try
            {
                foreach (var process in Process.GetProcessesByName(name))
                {
                    using (process)
                    {
                        if (!existing.Contains(process.Id))
                        {
                            return true;
                        }
                    }
                }
            }
            catch (Exception)
            {
            }
        }

        return false;
    }

    private static void WaitForNewProcessesExit(string[] family, HashSet<int> existing, TimeSpan timeout)
    {
        var deadline = Stopwatch.StartNew();
        while (deadline.Elapsed < timeout && HasNewProcess(family, existing))
        {
            Thread.Sleep(100);
        }
    }

    private static HashSet<int> SnapshotProcessIds(string[] names)
    {
        var ids = new HashSet<int>();
        foreach (var name in names)
        {
            try
            {
                foreach (var process in Process.GetProcessesByName(name))
                {
                    using (process)
                    {
                        ids.Add(process.Id);
                    }
                }
            }
            catch (Exception)
            {
            }
        }

        return ids;
    }

    private static int KillNewProcesses(string[] names, HashSet<int> existing)
    {
        var killed = 0;
        foreach (var name in names)
        {
            try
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
            catch (Exception)
            {
            }
        }

        return killed;
    }

    private static void SetProperty(object target, string name, object value) =>
        target.GetType().InvokeMember(name, BindingFlags.SetProperty, null, target, new[] { value });

    private static bool TrySetProperty(object target, string name, object value)
    {
        try
        {
            SetProperty(target, name, value);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static object? GetProperty(object target, string name) =>
        target.GetType().InvokeMember(name, BindingFlags.GetProperty, null, target, null);

    private static object? TryGetProperty(object target, string name)
    {
        try
        {
            return GetProperty(target, name);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static object? InvokeMethod(object target, string name, params object?[] arguments) =>
        target.GetType().InvokeMember(name, BindingFlags.InvokeMethod, null, target, arguments);

    /// <summary>取 COM 集合项：优先 InvokeMethod("Item")，失败回退按参数化属性 GetProperty（PowerPoint/WPS 均可）。</summary>
    private static object? GetItem(object collection, object index)
    {
        try
        {
            return collection.GetType().InvokeMember("Item", BindingFlags.InvokeMethod, null, collection, new[] { index });
        }
        catch (Exception)
        {
            return collection.GetType().InvokeMember("Item", BindingFlags.GetProperty, null, collection, new[] { index });
        }
    }

    private static void TryInvoke(object target, string name, params object?[] arguments)
    {
        try
        {
            InvokeMethod(target, name, arguments);
        }
        catch (Exception)
        {
        }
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

    private static double SafeDouble(object? value)
    {
        try
        {
            return value is null ? 0 : Convert.ToDouble(value, System.Globalization.CultureInfo.InvariantCulture);
        }
        catch (Exception)
        {
            return 0;
        }
    }

    private static string DescribeException(Exception exception)
    {
        if (exception is TargetInvocationException targetInvocation && targetInvocation.InnerException is not null)
        {
            return DescribeException(targetInvocation.InnerException);
        }

        if (exception is AggregateException aggregate && aggregate.InnerExceptions.Count == 1)
        {
            return DescribeException(aggregate.InnerExceptions[0]);
        }

        return exception.Message;
    }

    [DllImport("ole32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
    private static extern int CLSIDFromProgID([MarshalAs(UnmanagedType.LPWStr)] string progId, out Guid clsid);

    [DllImport("ole32.dll", PreserveSig = true)]
    private static extern int CoCreateInstance(
        ref Guid rclsid,
        IntPtr pUnkOuter,
        uint dwClsContext,
        ref Guid riid,
        out IntPtr ppv);

    [DllImport("ole32.dll", PreserveSig = true)]
    private static extern int CoInitializeEx(IntPtr pvReserved, uint coInit);

    [DllImport("ole32.dll")]
    private static extern void CoUninitialize();

    private sealed class ComNotInstalledException : Exception
    {
        public ComNotInstalledException(string message) : base(message)
        {
        }
    }

    private sealed class RunState
    {
        public volatile bool Abandoned;
    }
}
