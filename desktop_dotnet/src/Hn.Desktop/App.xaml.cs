using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Hn.Desktop.Diagnostics;
using Hn.Desktop.Engine;
using Hn.Desktop.Preferences;
using Hn.Persistence;

namespace Hn.Desktop;

/// <summary>
/// 应用入口：
///   · 默认：显示一屏主窗口（无打印能力，只有引擎页序预演/页数读取）；
///   · 自检已拆离到独立宿主 <c>tests/Hn.SelfTestHost</c>（P0-03），正式发布程序集不再捆绑 SelfTestRunner；
///   · <c>--engine-probe</c>：只 ping 引擎并打印人话结果（引擎缺失模拟用；可控失败也 exit 0）；
///   · <c>--render &lt;png&gt;</c>：真文件/真引擎把主窗口渲染成 PNG（夜间证据留档，不依赖屏幕）。
/// </summary>
public partial class App : Application
{
    private SingleInstanceGuard? _instanceGuard;
    private SingleInstanceSignal? _instanceSignal;
    private LegacyPythonSingleInstance? _pythonInstance;
    private const string InstanceMutexName = @"Local\HN-PrinterTool-Desktop";
    private const string InstanceActivateEventName = @"Local\HN-PrinterTool-Desktop-Activate";
    private static BitmapFrame? _appIcon;

    /// <summary>自检宿主专用：跳过正式启动流程（单实例/迁移/日志/主窗口）。正式入口保持 false。</summary>
    internal bool SuppressStartup { get; set; }

    /// <summary>测试隔离用命名覆盖；正式入口恒使用默认名称。</summary>
    internal string StartupInstanceMutexName { get; set; } = InstanceMutexName;
    internal string StartupActivateEventName { get; set; } = InstanceActivateEventName;
    internal PythonInstanceNames StartupPythonInstanceNames { get; set; } = PythonInstanceNames.Default;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (SuppressStartup)
        {
            return;
        }

        HookWindowIcons();
        // 原生标题栏跟随应用深浅色：Loaded 类处理器统一给每个窗口套用 DWM immersive dark mode。
        Hn.Desktop.Themes.TitleBarTheme.HookAllWindows();
        var args = e.Args ?? Array.Empty<string>();

        if (HasArgument(args, "--engine-probe"))
        {
            Environment.Exit(RunEngineProbe());
            return;
        }

        if (HasArgument(args, "--agent-probe"))
        {
            Environment.Exit(RunAgentProbe());
            return;
        }

        if (HasArgument(args, "--convert-doc"))
        {
            TryUseUtf8Console();
            Environment.Exit(DocumentConvertCommand.Run(args));
            return;
        }

        if (HasArgument(args, "--print-worker-probe"))
        {
            TryUseUtf8Console();
            Environment.Exit(PrintWorkerProbeCommand.Run());
            return;
        }

        if (HasArgument(args, "--print-file"))
        {
            TryUseUtf8Console();
            Environment.Exit(PrintFileCommand.Run(args));
            return;
        }

        if (HasArgument(args, "--print-batch"))
        {
            TryUseUtf8Console();
            Environment.Exit(BatchPrintCommand.Run(args));
            return;
        }

        if (HasArgument(args, "--print-stack"))
        {
            TryUseUtf8Console();
            Environment.Exit(StackPrintCommand.Run(args));
            return;
        }

        if (HasArgument(args, "--queue-resume"))
        {
            TryUseUtf8Console();
            Environment.Exit(QueueResumeCommand.Run(args));
            return;
        }

        if (HasArgument(args, "--reprint-remedy"))
        {
            TryUseUtf8Console();
            Environment.Exit(RemedyReprintCommand.Run(args));
            return;
        }

        if (HasArgument(args, "--abandon-remedy"))
        {
            TryUseUtf8Console();
            Environment.Exit(RemedyAbandonCommand.Run(args));
            return;
        }

        if (HasArgument(args, "--stamp-capability"))
        {
            TryUseUtf8Console();
            Environment.Exit(CapabilityStampCommand.Run(args));
            return;
        }

        if (HasArgument(args, "--settlement-server"))
        {
            TryUseUtf8Console();
            Environment.Exit(SettlementServeCommand.Run(args));
            return;
        }

        if (HasArgument(args, "--agent-server"))
        {
            TryUseUtf8Console();
            Environment.Exit(AgentServeCommand.Run(args));
            return;
        }

        if (HasArgument(args, "--upgrade-probe"))
        {
            TryUseUtf8Console();
            Environment.Exit(UpgradeRehearsalCommand.Run(args));
            return;
        }

        if (HasArgument(args, "--dry-run-shadow"))
        {
            Environment.Exit(RunDryRunShadow(args));
            return;
        }

        if (HasArgument(args, "--dry-run"))
        {
            Environment.Exit(RunDryRun(args));
            return;
        }

        if (HasArgument(args, "--update-probe"))
        {
            TryUseUtf8Console();
            try { Environment.Exit(UpdateDiagnosticsCommand.RunProbe()); }
            catch (Exception exception) { Console.WriteLine("UPDATE PROBE FAIL " + exception); Environment.Exit(1); }
            return;
        }

        if (HasArgument(args, "--render-update"))
        {
            TryUseUtf8Console();
            try { Environment.Exit(UpdateDiagnosticsCommand.RunRender(ArgumentValue(args, "--render-update") ?? Path.Combine(Directory.GetCurrentDirectory(), "artifacts", "phase3", "update_window.png"), HasArgument(args, "--dark"))); }
            catch (Exception exception) { Console.WriteLine("UPDATE RENDER FAIL " + exception); Environment.Exit(1); }
            return;
        }

        if (HasArgument(args, "--settings-probe"))
        {
            TryUseUtf8Console();
            var workDir = ArgumentValue(args, "--settings-probe")
                ?? Path.Combine(Directory.GetCurrentDirectory(), "artifacts", "phase3");
            try
            {
                Environment.Exit(SettingsDiagnosticsCommand.RunProbe(workDir));
            }
            catch (Exception exception)
            {
                Console.WriteLine("SETTINGS PROBE FAIL " + exception);
                Environment.Exit(1);
            }

            return;
        }

        if (HasArgument(args, "--render-settings"))
        {
            TryUseUtf8Console();
            var output = ArgumentValue(args, "--render-settings") ?? Path.Combine("artifacts", "phase3", "w1-settings-window.png");
            try
            {
            Environment.Exit(SettingsDiagnosticsCommand.RunRender(output, HasArgument(args, "--dark"),
                int.TryParse(ArgumentValue(args, "--settings-page"), out var settingsPage) ? settingsPage : 0,
                HasArgument(args, "--min-size")));
            }
            catch (Exception exception)
            {
                Console.WriteLine("SETTINGS RENDER FAIL " + exception);
                Environment.Exit(1);
            }

            return;
        }

        if (HasArgument(args, "--task-options-probe"))
        {
            TryUseUtf8Console();
            var workDir = ArgumentValue(args, "--task-options-probe")
                ?? Path.Combine(Directory.GetCurrentDirectory(), "artifacts", "phase3");
            try
            {
                Environment.Exit(DefaultTaskOptionsDiagnosticsCommand.RunProbe(workDir));
            }
            catch (Exception exception)
            {
                Console.WriteLine("TASK OPTIONS PROBE FAIL " + exception);
                Environment.Exit(1);
            }

            return;
        }

        if (HasArgument(args, "--render-task-options"))
        {
            TryUseUtf8Console();
            var output = ArgumentValue(args, "--render-task-options") ?? Path.Combine("artifacts", "phase3", "w1-task-options-window.png");
            try
            {
                Environment.Exit(DefaultTaskOptionsDiagnosticsCommand.RunRender(output, HasArgument(args, "--dark")));
            }
            catch (Exception exception)
            {
                Console.WriteLine("TASK OPTIONS RENDER FAIL " + exception);
                Environment.Exit(1);
            }

            return;
        }

        if (HasArgument(args, "--profiles-probe"))
        {
            TryUseUtf8Console();
            var workDir = ArgumentValue(args, "--profiles-probe")
                ?? Path.Combine(Directory.GetCurrentDirectory(), "artifacts", "phase3");
            try
            {
                Environment.Exit(PrinterProfilesDiagnosticsCommand.RunProbe(workDir));
            }
            catch (Exception exception)
            {
                Console.WriteLine("PROFILES PROBE FAIL " + exception);
                Environment.Exit(1);
            }

            return;
        }

        if (HasArgument(args, "--render-profiles"))
        {
            TryUseUtf8Console();
            var output = ArgumentValue(args, "--render-profiles") ?? Path.Combine("artifacts", "phase3", "w1-profiles-window.png");
            try
            {
                Environment.Exit(PrinterProfilesDiagnosticsCommand.RunRender(output, HasArgument(args, "--dark")));
            }
            catch (Exception exception)
            {
                Console.WriteLine("PROFILES RENDER FAIL " + exception);
                Environment.Exit(1);
            }

            return;
        }

        if (HasArgument(args, "--cloud-tasks-probe"))
        {
            TryUseUtf8Console();
            var workDir = ArgumentValue(args, "--cloud-tasks-probe")
                ?? Path.Combine(Directory.GetCurrentDirectory(), "artifacts", "phase3");
            try
            {
                Environment.Exit(CloudTasksDiagnosticsCommand.RunProbe(workDir));
            }
            catch (Exception exception)
            {
                Console.WriteLine("CLOUD TASKS PROBE FAIL " + exception);
                Environment.Exit(1);
            }

            return;
        }

        if (HasArgument(args, "--render-cloud-tasks"))
        {
            TryUseUtf8Console();
            var output = ArgumentValue(args, "--render-cloud-tasks") ?? Path.Combine("artifacts", "phase3", "w2-cloud-tasks-window.png");
            try
            {
                Environment.Exit(CloudTasksDiagnosticsCommand.RunRender(output, HasArgument(args, "--dark")));
            }
            catch (Exception exception)
            {
                Console.WriteLine("CLOUD TASKS RENDER FAIL " + exception);
                Environment.Exit(1);
            }

            return;
        }

        if (HasArgument(args, "--render-publisher"))
        {
            TryUseUtf8Console();
            var output = ArgumentValue(args, "--render-publisher") ?? Path.Combine("artifacts", "phase3", "publisher-window.png");
            try
            {
                Environment.Exit(PublisherDiagnosticsCommand.RunRender(output, HasArgument(args, "--dark"), HasArgument(args, "--min-size")));
            }
            catch (Exception exception)
            {
                Console.WriteLine("PUBLISHER RENDER FAIL " + exception);
                Environment.Exit(1);
            }

            return;
        }

        if (HasArgument(args, "--logs-probe"))
        {
            TryUseUtf8Console();
            var workDir = ArgumentValue(args, "--logs-probe")
                ?? Path.Combine(Directory.GetCurrentDirectory(), "artifacts", "phase3");
            try
            {
                Environment.Exit(LogsDiagnosticsCommand.RunProbe(workDir));
            }
            catch (Exception exception)
            {
                Console.WriteLine("LOGS PROBE FAIL " + exception);
                Environment.Exit(1);
            }

            return;
        }

        if (HasArgument(args, "--render-logs"))
        {
            TryUseUtf8Console();
            var output = ArgumentValue(args, "--render-logs") ?? Path.Combine("artifacts", "phase3", "w4a-logs-window.png");
            try
            {
                Environment.Exit(LogsDiagnosticsCommand.RunRender(output, HasArgument(args, "--dark")));
            }
            catch (Exception exception)
            {
                Console.WriteLine("LOGS RENDER FAIL " + exception);
                Environment.Exit(1);
            }

            return;
        }

        if (HasArgument(args, "--cloud-fonts-probe"))
        {
            TryUseUtf8Console();
            var workDir = ArgumentValue(args, "--cloud-fonts-probe")
                ?? Path.Combine(Directory.GetCurrentDirectory(), "artifacts", "phase3");
            try
            {
                Environment.Exit(CloudFontsDiagnosticsCommand.RunProbe(workDir));
            }
            catch (Exception exception)
            {
                Console.WriteLine("CLOUD FONTS PROBE FAIL " + exception);
                Environment.Exit(1);
            }

            return;
        }

        if (HasArgument(args, "--render-cloud-fonts"))
        {
            TryUseUtf8Console();
            var output = ArgumentValue(args, "--render-cloud-fonts") ?? Path.Combine("artifacts", "phase3", "w4a-cloud-fonts-window.png");
            try
            {
                Environment.Exit(CloudFontsDiagnosticsCommand.RunRender(output, HasArgument(args, "--dark")));
            }
            catch (Exception exception)
            {
                Console.WriteLine("CLOUD FONTS RENDER FAIL " + exception);
                Environment.Exit(1);
            }

            return;
        }

        if (HasArgument(args, "--render") || HasArgument(args, "--render-m2") || HasArgument(args, "--render-m3") || HasArgument(args, "--render-readme"))
        {
            RunRender(args);
            return;
        }

        if (HasArgument(args, "--render-dialog"))
        {
            TryUseUtf8Console();
            var kind = ArgumentValue(args, "--render-dialog") ?? "tabs";
            var dialogOutput = ArgumentValue(args, "--out") ?? Path.Combine("artifacts", "phase4", kind + ".png");
            try
            {
                Environment.Exit(Phase4DialogsDiagnosticsCommand.RunRender(kind, dialogOutput, HasArgument(args, "--dark"), HasArgument(args, "--min-size")));
            }
            catch (Exception exception)
            {
                Console.WriteLine("DIALOG RENDER FAIL " + exception);
                Environment.Exit(1);
            }

            return;
        }

        if (HasArgument(args, "--render-split-dialogs"))
        {
            TryUseUtf8Console();
            var splitOut = ArgumentValue(args, "--render-split-dialogs")
                ?? Path.Combine("docs", "screenshots", "split_print_window");
            try
            {
                Environment.Exit(SplitDialogsRenderCommand.Run(splitOut));
            }
            catch (Exception exception)
            {
                Console.WriteLine("SPLIT DIALOGS RENDER FAIL " + exception);
                Environment.Exit(1);
            }

            return;
        }

        if (HasArgument(args, "--render-flip"))
        {
            RunRenderFlip(args);
            return;
        }

        if (HasArgument(args, "--render-stack"))
        {
            RunRenderStack(args);
            return;
        }

        // 平滑滚轮：所有窗口（主窗/设置/各对话框/内嵌表单）统一 180ms OutCubic 鼠标滚轮过渡。
        Hn.Desktop.Interaction.SmoothScroll.InstallGlobal();

        // H-4：先探测 Python 4.9.x（临时句柄，立即关闭不留自锁）；占用则通知其前端事件并退出。
        var pythonInstance = new LegacyPythonSingleInstance(StartupPythonInstanceNames);
        if (pythonInstance.IsOtherInstanceRunning())
        {
            pythonInstance.SignalFrontEvents();
            SingleInstanceSignal.Signal(StartupActivateEventName);
            pythonInstance.Dispose();
            Shutdown(0);
            return;
        }

        _instanceGuard = SingleInstanceGuard.TryAcquire(StartupInstanceMutexName);
        if (_instanceGuard is null)
        {
            SingleInstanceSignal.Signal(StartupActivateEventName);
            pythonInstance.Dispose();
            Shutdown(0);
            return;
        }

        // 持有 Python 兼容 Mutex（legacy + SID Local；Global 尝试失败忽略），阻止随后启动的 Python 4.9.x。
        if (!pythonInstance.TryAcquire())
        {
            SingleInstanceSignal.Signal(StartupActivateEventName);
            _instanceGuard.Dispose();
            _instanceGuard = null;
            pythonInstance.Dispose();
            Shutdown(0);
            return;
        }

        _pythonInstance = pythonInstance;
        _instanceSignal = new SingleInstanceSignal(StartupActivateEventName);
        _instanceSignal.StartListening(ActivateMainWindow);
        DesktopLog.Cleanup(AppPaths.DataDirectory);
        MigrateLegacyDataOnStartup();
        DesktopLog.Append(AppPaths.DataDirectory, "HN 打印工具 C# 桌面端启动");
        var window = new MainWindow();
        MainWindow = window;
        SessionEnding += (_, _) => window.AllowCloseForShutdown();
        ShowMainWindowWhenFirstFrameReady(window);
        try
        {
            var config = Hn.Persistence.PrintConfigStore.Read(AppPaths.PrintConfigPath);
            if (config.Root["silent_start"] is System.Text.Json.Nodes.JsonValue silentValue
                && silentValue.TryGetValue<bool>(out var silentStart) && silentStart)
            {
                window.Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.ApplicationIdle,
                    new Action(() => window.EnterSilentTrayMode()));
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            DesktopLog.Append(AppPaths.DataDirectory, "静默启动读取配置失败（按正常显示处理）：" + exception.Message);
        }
    }

    /// <summary>
    /// 启动时不把 WPF 首帧渲染前的系统白底露给用户（深色主题下就是「启动闪白」）：
    /// 在 SourceInitialized（HWND 刚创建、尚未显示）时给窗口披上 DWM 披风，
    /// 等 ContentRendered（首帧真正画完）再揭开，窗口一出现就是画好的界面；
    /// ApplicationIdle 兜底保证极端情况下窗口不会一直隐藏。
    /// 注意：不能在这里做启动耗时操作，首帧越快出来窗口越快可见。
    /// </summary>
    internal static void ShowMainWindowWhenFirstFrameReady(Window window)
    {
        var cloaked = false;
        var revealed = false;
        void Reveal()
        {
            if (revealed) return;
            revealed = true;
            if (cloaked)
            {
                Hn.Desktop.Themes.WindowCloak.Set(window, false);
            }
        }

        window.SourceInitialized += (_, _) => cloaked = Hn.Desktop.Themes.WindowCloak.Set(window, true);
        window.ContentRendered += (_, _) => Reveal();
        // ApplicationIdle 优先级低于 Render：首帧先画完，兜底才不会揭开白底。
        window.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(Reveal));
        window.Show();
    }

    /// <summary>启动时幂等迁移绿色版/程序目录旧数据到新数据目录；新数据优先，已存在文件跳过，源不删。</summary>
    private static void MigrateLegacyDataOnStartup()
    {
        try
        {
            var destination = AppPaths.DataDirectory;
            var source = Environment.GetEnvironmentVariable("HN_LEGACY_DATA_DIR");
            if (string.IsNullOrWhiteSpace(source)) source = AppContext.BaseDirectory;
            if (string.IsNullOrWhiteSpace(source) || !Directory.Exists(source)) return;
            var sourceFull = Path.GetFullPath(source);
            if (string.Equals(sourceFull, Path.GetFullPath(destination), StringComparison.OrdinalIgnoreCase)) return;
            var result = LegacyDataMigrator.Migrate(sourceFull, destination);
            if (result.Copied > 0 || result.Skipped > 0)
            {
                DesktopLog.Append(destination, $"旧数据迁移：复制 {result.Copied} 项、已存在跳过 {result.Skipped} 项、缺失 {result.Missing} 项（源：{sourceFull}）");
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            DesktopLog.Append(AppPaths.DataDirectory, "旧数据迁移失败（不影响启动）：" + exception.Message);
        }
    }

    private void ActivateMainWindow()
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (MainWindow is not Window window) return;
            if (window.WindowState == WindowState.Minimized)
            {
                window.WindowState = WindowState.Normal;
            }

            window.Show();
            window.Activate();
            window.Topmost = true;
            window.Topmost = false;
        }));
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _instanceSignal?.Dispose();
        _instanceGuard?.Dispose();
        _pythonInstance?.Dispose();
        _pythonInstance = null;
        base.OnExit(e);
    }

    private static bool HasArgument(IEnumerable<string> args, string expected) =>
        args.Any(arg => string.Equals(arg, expected, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// S-5：所有 WPF 窗口统一用 HN_printer.ico（与 Python 版同图）；窗口若已显式设置 Icon 则不覆盖。
    /// 用 Loaded 类处理器而不是逐个 XAML：新增窗口自动继承同一枚图标。
    /// </summary>
    private static void HookWindowIcons()
    {
        EventManager.RegisterClassHandler(
            typeof(Window),
            FrameworkElement.LoadedEvent,
            new RoutedEventHandler((sender, _) =>
            {
                if (sender is not Window window || window.Icon is not null)
                {
                    return;
                }

                try
                {
                    _appIcon ??= BitmapFrame.Create(new Uri("pack://application:,,,/Assets/HN_printer.ico", UriKind.Absolute));
                    window.Icon = _appIcon;
                }
                catch (Exception exception) when (exception is IOException or ArgumentException or UriFormatException or NotSupportedException)
                {
                }
            }));
    }

    private static string? ArgumentValue(IReadOnlyList<string> args, string name)
    {
        for (var i = 0; i < args.Count - 1; i++)
        {
            if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase))
            {
                return args[i + 1];
            }
        }

        return null;
    }

    /// <summary><c>--render-stack &lt;png&gt;</c>：攒批窗（演示数据）截图。</summary>
    private void RunRenderStack(IReadOnlyList<string> args)
    {
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        TryUseUtf8Console();
        var outputPath = ArgumentValue(args, "--render-stack")
            ?? Path.Combine("docs", "overnight_cs", "ui-stack-window.png");
        try
        {
            Environment.Exit(StackRenderCommand.Run(outputPath, HasArgument(args, "--min-size")));
        }
        catch (Exception exception)
        {
            Console.WriteLine("RENDER-STACK FAIL " + exception);
            Environment.Exit(1);
        }
    }

    /// <summary><c>--render-flip &lt;png&gt; [--at 秒]</c>：翻纸窗预演截图（假时钟，可复现）。</summary>
    private void RunRenderFlip(IReadOnlyList<string> args)
    {
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        TryUseUtf8Console();
        var outputPath = ArgumentValue(args, "--render-flip")
            ?? Path.Combine("docs", "overnight_cs", "ui-flip-window.png");
        var at = ParseDouble(ArgumentValue(args, "--at"), 9.0);
        try
        {
            Environment.Exit(FlipRenderCommand.Run(outputPath, at));
        }
        catch (Exception exception)
        {
            Console.WriteLine("RENDER-FLIP FAIL " + exception);
            Environment.Exit(1);
        }
    }

    /// <summary>
    /// <c>--render docs\overnight_cs\ui-render2.png</c>：无头渲染一屏 UI 到 PNG。
    /// 可选 <c>--dark</c>（深色主题）与 <c>--no-preview</c>（不跑预演，看默认折叠状态）。
    /// </summary>
    private void RunRender(IReadOnlyList<string> args)
    {
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        TryUseUtf8Console();
        var outputPath = ArgumentValue(args, "--render-readme")
            ?? ArgumentValue(args, "--render")
            ?? ArgumentValue(args, "--render-m2")
            ?? ArgumentValue(args, "--render-m3")
            ?? Path.Combine("docs", "overnight_cs", "ui-render2.png");
        var readmeShowcase = HasArgument(args, "--render-readme");
        var dark = HasArgument(args, "--dark") || (readmeShowcase && !HasArgument(args, "--light"));
        var runPreview = !HasArgument(args, "--no-preview");
        var m2Showcase = HasArgument(args, "--m2") || HasArgument(args, "--render-m2");
        var m3Showcase = HasArgument(args, "--m3") || HasArgument(args, "--render-m3");

        var frame = new DispatcherFrame();
        var exitCode = 1;
        Dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(async () =>
        {
            try
            {
                exitCode = readmeShowcase
                    ? await UiRenderCommand.RunReadmeAsync(outputPath, dark).ConfigureAwait(true)
                    : await UiRenderCommand.RunAsync(outputPath, dark, runPreview, m2Showcase, m3Showcase, HasArgument(args, "--min-size")).ConfigureAwait(true);
            }
            catch (Exception exception)
            {
                Console.WriteLine("RENDER FAIL " + exception);
                exitCode = 1;
            }
            finally
            {
                frame.Continue = false;
            }
        }));

        Dispatcher.PushFrame(frame);
        try
        {
            Console.Out.Flush();
        }
        catch (Exception)
        {
            // 无控制台宿主时忽略
        }

        Environment.Exit(exitCode);
    }

    /// <summary>
    /// <c>--dry-run &lt;输出目录&gt; &lt;pdf&gt; [--pages 1-3] [--dpi 100] [--copies 1] [--first even]
    /// [--no-reverse] [--no-rotate]</c>：把两趟页序真渲成 PNG + manifest.json（不打印）。
    /// 失败 exit 1（诊断命令，不能假装成功）。
    /// </summary>
    private static int RunDryRun(IReadOnlyList<string> args)
    {
        TryUseUtf8Console();

        var flagIndex = -1;
        for (var i = 0; i < args.Count; i++)
        {
            if (string.Equals(args[i], "--dry-run", StringComparison.OrdinalIgnoreCase))
            {
                flagIndex = i;
                break;
            }
        }

        if (flagIndex < 0 || args.Count < flagIndex + 3)
        {
            Console.WriteLine(
                "用法：--dry-run <输出目录> <pdf> [--pages 1-3] [--dpi 100] [--copies 1] "
                + "[--first odd|even] [--no-reverse] [--no-rotate]");
            return 2;
        }

        var outputDirectory = args[flagIndex + 1];
        var pdfPath = args[flagIndex + 2];
        var pageRange = ArgumentValue(args, "--pages") ?? string.Empty;
        var dpi = ParseDouble(ArgumentValue(args, "--dpi"), 100);
        var copies = (int)ParseDouble(ArgumentValue(args, "--copies"), 1);
        var first = ArgumentValue(args, "--first") ?? "odd";
        var reverseSecond = !HasArgument(args, "--no-reverse");
        var secondRotate180 = !HasArgument(args, "--no-rotate");

        using var gateway = EngineGateway.CreateDefault();
        try
        {
            var manifest = DryRunCommand.ExecuteAsync(
                    gateway,
                    pdfPath,
                    outputDirectory,
                    pageRange,
                    Math.Max(1, copies),
                    first,
                    reverseSecond,
                    secondRotate180,
                    dpi)
                .GetAwaiter()
                .GetResult();
            Console.WriteLine(
                $"DRYRUN OK sheets={manifest.SheetCount} slots={manifest.Slots.Count} "
                + $"files={manifest.RenderedFiles} dpi={manifest.Dpi:0.###} first={manifest.First} "
                + $"reverseSecond={manifest.ReverseSecond} rotateSecond={manifest.SecondRotate180} "
                + $"out={Path.GetFullPath(outputDirectory)}");
            return 0;
        }
        catch (Exception exception)
        {
            Console.WriteLine("DRYRUN FAILED " + UiErrorText.Describe(exception));
            return 1;
        }
    }

    /// <summary>
    /// <c>--dry-run-shadow &lt;输出目录&gt; &lt;pdf&gt; [--pages 1-3] [--dpi 100] [--copies 1] [--first odd|even]
    /// [--no-reverse] [--no-rotate] [--mode manual|auto|simplex]</c>：录单影子全链路（不打印、不出纸）。
    /// </summary>
    private static int RunDryRunShadow(IReadOnlyList<string> args)
    {
        TryUseUtf8Console();
        var flagIndex = -1;
        for (var i = 0; i < args.Count; i++)
        {
            if (string.Equals(args[i], "--dry-run-shadow", StringComparison.OrdinalIgnoreCase))
            {
                flagIndex = i;
                break;
            }
        }

        if (flagIndex < 0 || args.Count < flagIndex + 3)
        {
            Console.WriteLine(
                "用法：--dry-run-shadow <输出目录> <pdf> [--pages 1-3] [--dpi 100] [--copies 1] "
                + "[--first odd|even] [--no-reverse] [--no-rotate] [--mode manual|auto|simplex]");
            return 2;
        }

        var outputDirectory = args[flagIndex + 1];
        var pdfPath = args[flagIndex + 2];
        var pageRange = ArgumentValue(args, "--pages") ?? string.Empty;
        var dpi = ParseDouble(ArgumentValue(args, "--dpi"), 100);
        var copies = (int)ParseDouble(ArgumentValue(args, "--copies"), 1);
        var first = ArgumentValue(args, "--first") ?? "odd";
        var reverseSecond = !HasArgument(args, "--no-reverse");
        var secondRotate180 = !HasArgument(args, "--no-rotate");
        var mode = ArgumentValue(args, "--mode") ?? "manual";
        try
        {
            var manifest = ShadowRunCommand.Execute(
                pdfPath,
                outputDirectory,
                pageRange,
                Math.Max(1, copies),
                first,
                reverseSecond,
                secondRotate180,
                dpi,
                mode);
            Console.WriteLine(
                $"SHADOWDRYRUN OK sheets={manifest.SheetCount} slots={manifest.Slots.Count} "
                + $"rendered={manifest.RenderedFiles} uniquePages={manifest.UniquePagesRendered} "
                + $"dpi={manifest.Dpi:0.###} mode={manifest.Mode} first={manifest.First} "
                + $"events={manifest.Events.Count} printAttempted={manifest.PrintAttempted} "
                + $"out={Path.GetFullPath(outputDirectory)}");
            return 0;
        }
        catch (Exception exception)
        {
            Console.WriteLine("SHADOWDRYRUN FAILED " + UiErrorText.Describe(exception));
            return 1;
        }
    }

    private static double ParseDouble(string? text, double fallback)
    {
        return double.TryParse(
            text,
            System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture,
            out var value)
            ? value
            : fallback;
    }

    /// <summary>
    /// <c>--agent-probe</c>：读 agent_api.json 调一次 status + tabs_list，证明 C# 能连上
    /// 正在运行的 Python 主程序。连接失败也 exit 0（可控失败，不重试、不出纸）。
    /// </summary>
    private static int RunAgentProbe()
    {
        TryUseUtf8Console();
        try
        {
            using var client = new Hn.Agent.Client.AgentClient();
            var status = client.StatusAsync().GetAwaiter().GetResult();
            var tabs = client.TabsListAsync().GetAwaiter().GetResult();
            Console.WriteLine(
                $"AGENT OK version={status.Version} pid={status.Pid} "
                + $"port={client.LastState?.Port} busy={status.Busy} stack={status.StackMode} "
                + $"tabs={status.TabCount} current={status.CurrentTab}");
            foreach (var tab in tabs.Tabs.Take(10))
            {
                Console.WriteLine(
                    $"  tab={tab.Tab} files={tab.Files} pages={tab.Pages} "
                    + $"cost={tab.Cost:0.00} frozen={tab.Frozen} owner={tab.OwnerName}");
            }

            return 0;
        }
        catch (Hn.Agent.Client.AgentException exception)
        {
            Console.WriteLine($"AGENT HANDLED-FAILURE [{exception.Code}] {exception.Message}");
            Console.WriteLine("（已捕获：没重试、没出纸；exit 0 表示这是一次可控失败）");
            return 0;
        }
    }

    private static int RunEngineProbe()    {
        TryUseUtf8Console();
        using var gateway = EngineGateway.CreateDefault();
        try
        {
            var ping = gateway.PingAsync().GetAwaiter().GetResult();
            Console.WriteLine(
                $"ENGINE OK engine={ping.Engine} version={ping.Version} apiVersion={ping.ApiVersion} pid={ping.Pid} ops={string.Join(",", ping.Ops)}");
            return 0;
        }
        catch (Exception exception)
        {
            Console.WriteLine("ENGINE HANDLED-FAILURE " + UiErrorText.Describe(exception));
            Console.WriteLine("（已捕获：没有崩溃、没有挂死；exit 0 表示这是一次可控失败）");
            return 0;
        }
    }

    private static void TryUseUtf8Console()
    {
        // WinExe 从管道/终端继承的 stdout 不一定算「控制台」，Console.OutputEncoding 可能不生效，
        // 所以直接给标准输出挂一个 UTF-8 writer（诊断命令的中文输出要能原样读出来）。
        try
        {
            var writer = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false))
            {
                AutoFlush = true,
            };
            Console.SetOut(writer);
        }
        catch (Exception)
        {
            // 没有可用的标准输出：忽略
        }

        try
        {
            Console.OutputEncoding = Encoding.UTF8;
        }
        catch (Exception)
        {
            // 某些无控制台宿主会抛，忽略
        }
    }
}
