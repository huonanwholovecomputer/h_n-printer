using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Hn.Cloud;
using CorePageRange = Hn.Core.Pages.PageRange;
using Hn.Core.Presentation;
using Hn.Core.Printing;
using Hn.Desktop.Batch;
using Hn.Desktop.Cloud;
using Hn.Desktop.Engine;
using Hn.Desktop.Preferences;
using Hn.Desktop.Settings;
using Hn.Desktop.Themes;
using Hn.Desktop.ViewModels;
using Hn.Desktop.Interaction;
using Hn.Documents.Fonts;
using Hn.Documents.Conversion;
using Hn.Documents.Presentation;
using Hn.Raster;
using Hn.Engine.Client;
using Hn.Persistence;
using Hn.Printing;
using Hn.PrintWatch;
using Hn.LocalServer;
using Hn.Agent;
using Hn.Update;

namespace Hn.Desktop;

/// <summary>
/// 一屏 UI：文件列表 / 选项 / 两趟预演 / 日志 / 状态栏。
///
/// 硬口径：
///   · 页序只来自引擎 <c>plan.duplex</c> 返回值，前端不配对、不排序、不补空白页；
///   · 不解析 PDF、不打印、不渲染；仅保存用户显式选择的主题与窗口状态，打印配置不在这里写；
///   · 引擎缺失/崩溃/超时都映射成中文人话，界面不崩、不阻塞。
/// </summary>
public partial class MainWindow : Window
{
    private const int MaxLogEntries = 50;

    /// <summary>文件表格固定列宽合计（份数 / 页码范围 / 页数 / 首页单面，见 MainWindow.xaml）。</summary>
    private const double FixedTableColumnsWidth = 64 + 132 + 72 + 88;

    /// <summary>单次 pdf.inspect 最多 200 条（契约 §4.5），超过分批。</summary>
    public const int InspectBatchSize = 200;

    private readonly EngineGateway _gateway;
    private bool _gatewayDisposed;
    private string _themeMode = ThemeSettingsStore.ModeSystem;
    private bool _windowStateCorrupt;
    private TrayIconService? _tray;
    private bool _allowClose;
    private bool _exitConfirmed;
    private bool _preferencesLoaded;
    private AgentApiServer? _agentApiServer;
    private AgentOpsService? _agentOpsService;
    internal AgentApiServer? AgentApiServerForTest => _agentApiServer;
    internal bool AgentApiEnabled { get; set; } = true;
    internal bool HasVisibleTrayForTest => _tray is { IsVisible: true };
    internal Func<AgentOpsOptions?>? AgentOpsOptionsFactory { get; set; }
    internal string? AgentApiStateFile { get; set; }
    private string? _agentMirroredTab;
    private string _agentPrintingTab = "";
    private readonly Hn.Raster.PdfInspectService _agentPdfInspect = new();
    /// <summary>归属调整操作员显式批准：返回财务密码（仅本次解锁使用），null/取消即 approval_denied。默认拒绝。</summary>
    internal Func<string, string, string, Task<string?>>? AgentOwnerApprovalHandler { get; set; }
    /// <summary>W5 更新窗口可注入 VM 工厂（无头/测试隔离 updates 目录）；默认真实 UpdateService + 本机 LOCALAPPDATA updates。</summary>
    internal Func<UpdateCheckViewModel>? UpdateViewModelFactory { get; set; }
    /// <summary>W5 安装命令启动器（默认受控白名单 update.cmd）；测试注入记录器而不真正执行安装器。</summary>
    internal Func<string, string, bool>? UpdateCmdLauncher { get; set; }
    internal static string DefaultUpdatesRoot => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HN打印工具", "updates");

    /// <summary>读取 cloud_order_schedule（缺省归一为 enabled=true/queue_on_server/空规则）。</summary>
    internal JsonObject ReadCloudOrderSchedule()
    {
        var path = Path.Combine(SprintDataDirectory, "print_config.json");
        return CloudOrderScheduleStore.Read(PrintConfigStore.Read(path));
    }

    /// <summary>当前是否暂停接单（仅接单维度；转换 worker 仍按 cloud_convert_worker 独立运行）。</summary>
    internal bool IsOrderTakingPaused(DateTime? now = null) => OrderSchedule.Evaluate(ReadCloudOrderSchedule(), now).Paused;

    internal string CloudOrderScheduleDescription(DateTime? now = null) => OrderSchedule.DescribeState(ReadCloudOrderSchedule(), now);

    /// <summary>保存暂停规则/手动覆盖（保留 print_config 未知键；写前清理过期覆盖）。</summary>
    internal void SaveCloudOrderSchedule(JsonObject schedule, DateTime? now = null)
    {
        var path = Path.Combine(SprintDataDirectory, "print_config.json");
        var document = PrintConfigStore.Read(path);
        CloudOrderScheduleStore.Save(document, schedule, now);
        PrintConfigStore.Save(path, document);
    }
    private bool _trayHintShown;
    private readonly Dictionary<FileRow, CloudPrintTask> _rowCloudTasks = new();
    /// <summary>拖入/添加非 PDF 时自动转出的 PDF（页数回填用；打印优先复用同一份，避免重复转换）。</summary>
    private readonly Dictionary<FileRow, string> _convertedPreview = new();
    private readonly DesktopPrintSink _defaultPrintSink;
    private FileStaging? _staging;
    private CloudDesktopRuntime? _ownedCloudRuntime;
    private ICloudPrintRuntime? _cloudRuntime;
    private PrintSprintCoordinator? _printCoordinator;
    private readonly SemaphoreSlim _printOperationGate = new(1, 1);

    private string _sprintDataDirectory = AppPaths.DataDirectory;

    /// <summary>冲刺 A 测试钩子：数据目录（含 file_cache/print_config.json/补救台账）；默认 AppPaths.DataDirectory。
    /// 目录变更时重新读取该目录的单价与归属成员/本机所属人缓存（测试/多店铺隔离不串用真实配置）。</summary>
    internal string SprintDataDirectory
    {
        get => _sprintDataDirectory;
        set
        {
            _sprintDataDirectory = string.IsNullOrWhiteSpace(value) ? AppPaths.DataDirectory : value;
            _printerColorCaps.Clear();
            if (_activeTab is not null)
            {
                LoadPricesFromConfig();
                RefreshTotals();
            }
            LoadMembersFromConfig();
        }
    }

    /// <summary>测试可注入假打印结果接收者（云端回执/缩略图）；默认 DesktopPrintSink。</summary>
    internal Func<IPrintSprintSink>? PrintSinkFactory { get; set; }

    internal Func<PrintSprintJob, byte[]?>? PrintThumbnailFactory { get; set; }
    internal Func<PrintSprintJob, IPrintBackend>? PrintBackendFactory { get; set; }
    /// <summary>测试可注入文档转换委托（替代真实 Office/LibreOffice 转换；默认走 DocumentConversionService）。</summary>
    internal Func<FileRow, string, CloudPrintTask?, DocumentConversionOptions, CancellationToken, Task<DocumentConversionResult>>? ConversionDelegate { get; set; }
    /// <summary>测试可替换翻纸确认交互（默认弹 ManualDuplexWindow；测试可模拟操作员显式继续/跳过）。</summary>
    internal Func<PrintSprintCoordinator, Task>? ManualFlipHandler { get; set; }
    /// <summary>测试可替换空白率拆单/取走确认（默认驱动统一拆单常驻窗 SplitPrintDialog）。</summary>
    internal Func<BlankSplitPrompt, Task<bool>>? BlankSplitPromptHandler { get; set; }
    internal string? TrayLedgerPath { get; set; }
    public BlankSplitBatchResult? LastBlankSplitResult { get; private set; }
    private DuplexStackCoordinator? _stackCoordinator;
    private Interaction.StackWindow? _stackWindow;
    internal DuplexStackCoordinator? LastStackCoordinator => _stackCoordinator;
    public DuplexStackSnapshot? LastStackSnapshot { get; private set; }
    internal PrintSprintCoordinator? LastPrintCoordinator => _printCoordinator;
    public PrintSprintSnapshot? LastPrintSnapshot { get; private set; }

    public MainWindow() : this(EngineGateway.CreateDefault(), loadPreferences: true)
    {
    }

    public MainWindow(bool loadPreferences) : this(EngineGateway.CreateDefault(), loadPreferences)
    {
    }

    public MainWindow(EngineGateway gateway) : this(gateway, loadPreferences: true)
    {
    }

    public MainWindow(EngineGateway gateway, bool loadPreferences)
    {
        _gateway = gateway ?? throw new ArgumentNullException(nameof(gateway));
        InitializeComponent();
        Title = $"HN 打印工具 v{BuildVersion.Current}";
        LogList.ItemsSource = Logs;
        // 日志区显式接入平滑滚轮（不依赖事件源父链/根窗口路由；文件表格仍由全局挂载覆盖）。
        SmoothScroll.Attach(this);
        SmoothScroll.Enable(LogList);
        InitializeWorkspace();
        Activated += (_, _) => _ = RefreshCloudMembersAsync();
        Loaded += OnMainWindowLoaded;
        if (loadPreferences)
        {
            _preferencesLoaded = true;
            LoadUiPreferences();
        }
        StatusBlock.Text = "就绪";
        LoadPricesFromConfig();
        if (loadPreferences && !IsHeadlessInvocation())
        {
            RestoreWorkspaceState();
        }
        RefreshTotals();
        _defaultPrintSink = new DesktopPrintSink(() => _cloudRuntime, DispatchLog, () => SprintDataDirectory);
        PushLog("HN 桌面端已启动。");
        PushLog("提示：添加或拖入文件后自动读取页数；点「开始打印」发起打印。");
        ExternalWatchMenuItem.IsChecked = ReadExternalWatchEnabled();
        if (loadPreferences && !IsHeadlessInvocation() && ExternalWatchMenuItem.IsChecked)
        {
            var started = ApplyExternalWatchSetting(true, saveConfig: false);
            if (!started) ExternalWatchMenuItem.IsChecked = false;
        }
    }

    // ============================================================
    // W4b：外部打印监视（WinSpool 只读轮询）与本地收支结算页
    // ============================================================

    private PrintWatchService? _printWatch;
    private LocalSettlementServer? _settlementServer;
    private bool _settlementOpening;

    internal PrintWatchService? LastPrintWatch => _printWatch;
    internal LocalSettlementServer? LastSettlementServer => _settlementServer;
    internal TimeSpan PrintWatchPollInterval { get; set; } = TimeSpan.FromSeconds(2);
    internal Func<ISpoolerReader>? PrintWatchReaderFactory { get; set; }
    internal Func<string, bool>? SettlementUrlLauncher { get; set; }

    private static bool IsHeadlessInvocation()
    {
        if (string.Equals(Environment.GetEnvironmentVariable("HN_DESKTOP_HEADLESS"), "1", StringComparison.Ordinal)) return true;
        var args = Environment.GetCommandLineArgs();
        return args.Any(arg => arg is "--selftest" or "--self-test" or "--diagnostic" or "--engine-probe" or "--render" or "--render-m2" or "--render-m3");
    }

    private string ExternalPrintLedgerPath => Path.Combine(SprintDataDirectory, "external_prints.json");

    private JsonObject? ReadPrintConfigRoot()
    {
        try
        {
            var path = Path.Combine(SprintDataDirectory, "print_config.json");
            return File.Exists(path) ? PrintConfigStore.Read(path).Root : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or System.Text.Json.JsonException)
        {
            return null;
        }
    }

    private bool ReadExternalWatchEnabled()
    {
        var root = ReadPrintConfigRoot();
        return root?["external_watch_enabled"] is System.Text.Json.Nodes.JsonValue value && value.TryGetValue<bool>(out var enabled) && enabled;
    }

    private void WriteExternalWatchConfig(bool enabled)
    {
        try
        {
            var path = Path.Combine(SprintDataDirectory, "print_config.json");
            var document = PrintConfigStore.Read(path);
            document.SetBool("external_watch_enabled", enabled);
            PrintConfigStore.Save(path, document);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or InvalidOperationException)
        {
            PushLog("外部打印监视：保存配置失败（" + exception.Message + "）");
        }
    }

    /// <summary>开启/关闭外部打印监视：配置开启时后台只读轮询，关闭时 dispose 等后台循环优雅退出；无头自检不调用。</summary>
    internal bool ApplyExternalWatchSetting(bool enabled, bool saveConfig = true)
    {
        if (enabled)
        {
            if (_printWatch is { IsRunning: true })
            {
                if (saveConfig) WriteExternalWatchConfig(true);
                return true;
            }

            try
            {
                StopExternalWatch();
                var store = new ExternalPrintStore(ExternalPrintLedgerPath);
                var options = new PrintWatchOptions { PollInterval = PrintWatchPollInterval };
                var reader = PrintWatchReaderFactory?.Invoke();
                var service = new PrintWatchService(
                    store,
                    reader,
                    options,
                    message => DispatchLog(message),
                    record => DispatchLog($"外部打印监视：已记账 #{record.JobId}（{record.Printer}，{record.Document}，{record.Pages} 页，{record.Status}）"),
                    selfTitles: SnapshotSelfPrintTitlesThreadSafe);
                if (!service.Start())
                {
                    service.Dispose();
                    PushLog("外部打印监视：启动失败（未写入开启状态）。");
                    return false;
                }
                _printWatch = service;
                PushLog("外部打印监视：已开启（只读轮询本机 spooler，不提交/暂停/删除任何作业）。");
                if (saveConfig) WriteExternalWatchConfig(true);
                return true;
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                PushLog("外部打印监视：启动异常（" + exception.Message + "）");
                StopExternalWatch();
                return false;
            }
        }

        StopExternalWatch();
        PushLog("外部打印监视：已关闭（后台循环与轮询已优雅停止；账本保留）。");
        if (saveConfig) WriteExternalWatchConfig(false);
        return true;
    }

    private void StopExternalWatch()
    {
        var service = _printWatch;
        _printWatch = null;
        if (service is null) return;
        try { service.Dispose(); } catch (Exception exception) when (exception is InvalidOperationException or ObjectDisposedException) { }
    }

    private void OnExternalWatchToggle(object sender, RoutedEventArgs e)
    {
        var want = ExternalWatchMenuItem.IsChecked;
        if (!ApplyExternalWatchSetting(want, saveConfig: true))
        {
            ExternalWatchMenuItem.IsChecked = false;
        }
    }

    private IReadOnlyList<string> SnapshotSelfPrintTitlesThreadSafe()
    {
        try
        {
            if (Dispatcher.CheckAccess())
            {
                return _tabs.SelectMany(t => t.Files)
                    .SelectMany(row => new[] { row.Path, row.StagedPath, row.Label, Path.GetFileName(row.Path) })
                    .Where(text => !string.IsNullOrWhiteSpace(text))
                    .ToList();
            }

            return Dispatcher.Invoke(() => _tabs.SelectMany(t => t.Files)
                .SelectMany(row => new[] { row.Path, row.StagedPath, row.Label, Path.GetFileName(row.Path) })
                .Where(text => !string.IsNullOrWhiteSpace(text))
                .ToList());
        }
        catch (Exception exception) when (exception is InvalidOperationException or TaskCanceledException)
        {
            return Array.Empty<string>();
        }
    }

    internal async Task<LocalSettlementServer> EnsureSettlementServerAsync()
    {
        if (_settlementServer is not null) return _settlementServer;
        var configPath = Path.Combine(SprintDataDirectory, "print_config.json");
        var apiUrl = "";
        var token = "";
        var owner = "";
        var financeMode = "local";
        var clientId = "";
        var deviceName = "";
        var takeOrders = false;
        try
        {
            var document = PrintConfigStore.Read(configPath);
            var cloud = CloudClientOptions.FromConfig(document.Root, SprintDataDirectory);
            apiUrl = cloud.ApiUrl;
            token = cloud.HasDeviceToken ? cloud.DeviceToken : cloud.Token;
            owner = cloud.OwnerName;
            clientId = cloud.ClientId;
            deviceName = cloud.DeviceName;
            takeOrders = cloud.TakeOrders;
            if (cloud.Enabled && cloud.IsConfigured) financeMode = "cloud";
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or System.Text.Json.JsonException)
        {
        }

        _settlementServer = await LocalSettlementServer.StartAsync(new LocalSettlementOptions
        {
            Port = 0,
            DataDirectory = SprintDataDirectory,
            ExternalLedgerPath = ExternalPrintLedgerPath,
            PrintConfigPath = configPath,
            DataFile = Path.Combine(SprintDataDirectory, "print_data.json"),
            FinanceMode = financeMode,
            OwnerName = owner,
            CloudApiUrl = apiUrl,
            CloudToken = token,
            ClientId = clientId,
            DeviceName = deviceName,
            TakeOrders = takeOrders,
        }).ConfigureAwait(true);
        PushLog($"收支结算页：本地回环服务已启动 {_settlementServer.BaseUrl}（模式={financeMode}，仅 127.0.0.1，启动令牌随页面注入）。");
        return _settlementServer;
    }

    internal async Task<bool> OpenSettlementPageAsync()
    {
        if (_settlementOpening) return false;
        _settlementOpening = true;
        try
        {
            var server = await EnsureSettlementServerAsync().ConfigureAwait(true);
            var launcher = SettlementUrlLauncher ?? ControlledProcessLauncher.TryOpenUrl;
            var opened = launcher(server.LaunchUrl);
            PushLog(opened ? "收支结算页：已通过受控启动器打开本机回环 URL。": "收支结算页：受控启动器未能打开浏览器（本地服务仍在运行）。");
            return opened;
        }
        finally
        {
            _settlementOpening = false;
        }
    }

    private async void OnSettlementPageClick(object sender, RoutedEventArgs e)
    {
        try
        {
            await OpenSettlementPageAsync().ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            PushLog("收支结算页：打开失败（" + exception.Message + "）");
        }
    }

    // ============================================================
    // 状态（--selftest 直接读写这些成员）
    // ============================================================

    // ── 多订单标签页（P0-2）：Files 恒为当前活动标签页的文件集合 ──
    private readonly List<MainTab> _tabs = new();
    private int _nextTabId;
    private MainTab _activeTab = null!;
    private bool _syncingTabUi;
    private bool _syncingRowUi;
    private bool _loadingPrinters;
    private decimal _simplexPrice = 0.2m;
    private decimal _duplexPrice = 0.3m;
    private decimal _colorSimplexPrice = 0.4m;
    private decimal _colorDuplexPrice = 0.6m;
    private readonly Dictionary<string, bool?> _printerColorCaps = new(StringComparer.OrdinalIgnoreCase);
    private int _globalDpi;
    private List<FileRow>? _undoClearFiles;
    private MainTab? _undoClearTab;
    private DateTime _undoClearDeadline;
    private System.Windows.Threading.DispatcherTimer? _undoTimer;
    private string _firstPassText = "";
    private string _secondPassText = "";
    private string _summaryText = "";

    public ObservableCollection<FileRow> Files => _activeTab.Files;

    public IReadOnlyList<MainTab> Tabs => _tabs;

    public ObservableCollection<string> Logs { get; } = new();

    public BatchOptions Options { get; } = new();

    public PlanDuplexResult? LastPlanResult { get; private set; }

    public PlanDuplexResult? LastFromPagesResult { get; private set; }

    public string? LastErrorText { get; private set; }

    /// <summary>"none" / "files" / "fromPages+files"。</summary>
    public string LastPreviewMode { get; private set; } = "none";

    public string FirstPassText => _firstPassText;

    public string SecondPassText => _secondPassText;

    public string SummaryText => _summaryText;

    public string StatusText => StatusBlock.Text;

    public PrintWorkerSnapshot? LastPrintWorkerSnapshot { get; private set; }

    internal EngineGateway Gateway => _gateway;

    /// <summary>
    /// WPF 到 ViewModels PrintWorker 的只录单接线自检（不选打印机、不调 GDI、不出纸）：
    /// 走同一条 ChunkedPrintOrchestrator → RecordOnlyBackend，验证提交/完成快照可读。
    /// </summary>
    public PrintWorkerSnapshot RunPrintWorkerRecordOnlySelfCheck()
    {
        var job = new PrintJobSpec { JobName = "desktop-worker-selfcheck", PrinterName = "record-only", SplitAllowed = false, ChunkPauseMs = 0 };
        var sides = new[] { new PrintSide { PageNumber = 1, SheetIndex = 0, Label = "selfcheck" } };
        using var worker = PrintWorker.ForSinglePass(new RecordOnlyBackend(), job, sides);
        var result = worker.Run();
        LastPrintWorkerSnapshot = worker.Snapshot;
        PushLog($"打印 Worker 接线自检（RecordOnly）：phase={LastPrintWorkerSnapshot.Phase} pages={result.PagesSent} printAttempted=False");
        StatusBlock.Text = "打印 Worker 自检完成（RecordOnly）：未调用任何打印机。";
        return LastPrintWorkerSnapshot;
    }

    private void OnPrintWorkerSelfCheckClick(object sender, RoutedEventArgs e)
    {
        // 保留既有 PrintWorker 只录单接线自检（写日志/状态栏），并像 Python 一样弹出只读自检窗口。
        RunPrintWorkerRecordOnlySelfCheck();
        var dialog = new Hn.Desktop.Interaction.SelfCheckDialog { Owner = IsVisible ? this : null };
        dialog.ShowDialog();
    }

    // ============================================================
    // 文件列表操作（UI 与 selftest 共用）
    // ============================================================

    public void AddPaths(IEnumerable<string> paths, Action<FileRow>? configureNewRow = null)
    {
        var added = 0;
        var skipped = 0;
        var stagedCount = 0;
        var startIndex = Files.Count;
        var addedRows = new List<FileRow>();
        foreach (var path in paths)
        {
            if (string.IsNullOrWhiteSpace(path) || Directory.Exists(path))
            {
                skipped++;
                continue;
            }

            var staged = SprintStaging.StageFile(path);
            if (Files.Any(row => string.Equals(row.StagedPath, staged, StringComparison.OrdinalIgnoreCase)
                                 || string.Equals(row.Path, path, StringComparison.OrdinalIgnoreCase)))
            {
                skipped++;
                continue;
            }

            var row = new FileRow(path, staged);
            ApplyNewRowDefaults(row);
            configureNewRow?.Invoke(row);
            InitializePptRowState(row);
            Files.Add(row);
            addedRows.Add(row);
            added++;
            if (!string.Equals(staged, path, StringComparison.OrdinalIgnoreCase)) stagedCount++;
        }

        if (added > 0)
        {
            RecordFileAddUndo(_activeTab, startIndex, addedRows);
            FileList.SelectedIndex = Files.Count - 1;
            PushLog($"已添加 {added} 个文件" + (stagedCount > 0 ? $"（其中 {stagedCount} 个已暂存到 file_cache）": string.Empty)
                    + (skipped > 0 ? $"（跳过 {skipped} 个目录/重复项）": string.Empty));
            ClearPreview("列表已变化：请重新预演。");
        }
        else if (skipped > 0)
        {
            PushLog($"没有新增文件（跳过 {skipped} 个目录/重复项）。");
        }
    }

    private FileStaging SprintStaging => _staging ??= FileStaging.ForDataDirectory(SprintDataDirectory);

    /// <summary>
    /// 复制价格/计费明细的页数闸门（对齐 Python MainWindow._price_copy_block_message）：
    /// 有文件页数未确认（读取中/失败/损坏）时返回中文拦截原因，非空即不得取号/落预留单/写剪贴板。
    /// </summary>
    internal string PriceCopyBlockMessage(string action = "复制价格", IEnumerable<FileRow>? rows = null)
    {
        var states = (rows ?? Files).Select(row => new Hn.Core.Pricing.PriceCopyJobState(
            row.Label, row.PageCount is > 0 && !row.HasInspectError));
        return Hn.Core.Pricing.PriceCopyGuard.BlockMessage(states, action);
    }

    internal bool PriceCopyAllowed(string action = "复制价格", IEnumerable<FileRow>? rows = null) =>
        string.IsNullOrEmpty(PriceCopyBlockMessage(action, rows));

    private void DispatchLog(string message)
    {
        if (Dispatcher.CheckAccess()) PushLog(message);
        else Dispatcher.BeginInvoke(new Action(() => PushLog(message)));
    }

    /// <summary>添加文件（先同步落列表）→ 再对新增 .pdf 批量调引擎 <c>pdf.inspect</c> 取页数。</summary>
    public async Task AddPathsAsync(IEnumerable<string> paths, Action<FileRow>? configureNewRow = null)
    {
        var list = (paths ?? Enumerable.Empty<string>())
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .ToList();
        if (list.Count == 0)
        {
            return;
        }

        var before = Files.Count;
        AddPaths(list, configureNewRow);
        var added = Files.Skip(before).ToList();
        if (added.Count == 0)
        {
            return;
        }

        await InspectAgentPdfRowsAsync(added).ConfigureAwait(true);
        await CheckMissingPdfFontsAsync(added).ConfigureAwait(true);
        // 新加入的多页文件默认双面（长边）送打印；1 页文件由 EffectiveDuplex 硬闸门降为单面。
        foreach (var row in added)
        {
            if (row.PageCount is > 1)
            {
                row.AgentDuplex = "on";
                row.AgentDuplexMode = "long-edge";
            }
        }

        // 非 PDF（Word/WPS/Excel/Markdown/图片/文本）拖入即转换一次 PDF，回填真实页数/方向/横向提示。
        var convertible = added.Where(row => !row.IsPdf && DocumentConversionService.IsPrintableSource(row.StagedPath)).ToList();
        var conversionIndex = 0;
        foreach (var row in convertible)
        {
            conversionIndex++;
            if (StatusBlock is not null) StatusBlock.Text = $"正在转换：{row.Label}…";
            var converted = await ConvertToPdfAsync(row, null, conversionIndex, CancellationToken.None).ConfigureAwait(true);
            if (converted is null) continue;
            _convertedPreview[row] = converted;
            if (row.IsPresentation) MarkPptAppliedAfterConversion(row);
            CopyConvertedPdfToDesktop(row, converted);
            try
            {
                var inspect = await _agentPdfInspect.InspectAsync(new[] { converted }).ConfigureAwait(true);
                var item = inspect.Items.FirstOrDefault();
                if (item?.Error is { } error)
                {
                    row.ApplyInspectError(error.Code, error.Message);
                }
                else if (item?.Pages is int pages)
                {
                    row.ApplyInspect(pages, item.LandscapePages);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
            {
                row.ApplyInspectFailureText("转换后页数读取失败：" + exception.Message);
            }

            if (row.PageCount is > 1)
            {
                row.AgentDuplex = "on";
                row.AgentDuplexMode = "long-edge";
            }

            PushLog($"转换：{row.Label} 已转 PDF 并回填页数（{row.PageCount ?? 0} 页）。");
        }

        if (convertible.Count > 0)
        {
            await CheckMissingPdfFontsAsync(convertible).ConfigureAwait(true);
        }

        RefreshTotals();
        UpdateRowSelectionUi();
    }

    /// <summary>主窗口加 PDF 统一走进程内 PdfInspectService（与 Agent 页数解析同一实例/同一错误码）。</summary>
    private async Task InspectAgentPdfRowsAsync(IReadOnlyList<FileRow> rows)
    {
        var targets = rows.Where(r => r.IsPdf).ToList();
        if (targets.Count == 0) return;
        try
        {
            var result = await _agentPdfInspect.InspectAsync(targets.Select(r => r.Path).ToList()).ConfigureAwait(true);
            for (var i = 0; i < targets.Count && i < result.Items.Count; i++)
            {
                var row = targets[i]; var item = result.Items[i];
                if (item.Error is { } error) { row.ApplyInspectError(error.Code, error.Message); PushLog($"页数读取失败：{row.Label} → {row.InspectErrorText}"); }
                else if (item.Pages is int pages) { row.ApplyInspect(pages, item.LandscapePages); }
                else row.ApplyInspectError("ERROR", "PdfInspectService 返回 pages=null 且没有 error");
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            foreach (var row in targets) row.ApplyInspectFailureText("页数读取失败：" + exception.Message);
        }
    }

    private static readonly HashSet<string> AlwaysInstalledFontKeys = new(StringComparer.Ordinal)
    {
        "helvetica", "helveticaneue", "times", "timesnewroman", "timesroman", "courier", "couriernew",
        "symbol", "zapfdingbats", "arial", "calibri", "cambria", "segoeui", "tahoma", "verdana", "georgia",
    };

    /// <summary>W4a 接入：新加入的 PDF 用 PdfFontInspector + 本机已装字体表做缺字检查；缺失时写日志并在云端已配置时自动上报。</summary>
    private async Task CheckMissingPdfFontsAsync(IReadOnlyList<FileRow> rows)
    {
        string InspectPath(FileRow row) => _convertedPreview.TryGetValue(row, out var converted) ? converted : row.Path;
        var pdfs = rows.Where(row => (row.IsPdf || _convertedPreview.ContainsKey(row)) && File.Exists(InspectPath(row))).ToList();
        if (pdfs.Count == 0) return;
        InstalledFontTable? table = null;
        try { table = WindowsInstalledFonts.Collect(); } catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or System.Security.SecurityException) { }
        bool IsInstalled(string name)
        {
            var key = FontName.Key(name);
            return key.Length > 0 && (AlwaysInstalledFontKeys.Contains(key) || table?.TryGetPath(key, out _) == true);
        }

        var missing = new List<string>();
        var failed = 0;
        foreach (var row in pdfs.Take(20))
        {
            try
            {
                var result = PdfFontInspector.Inspect(InspectPath(row), IsInstalled);
                if (!result.Ok) { failed++; continue; }
                // 逐文件记录缺失/未嵌入字体（表格 徽标 + 右键「字体缺失详情」）。
                row.SetMissingFonts(result.MissingFontNames);
                foreach (var name in result.MissingFontNames)
                {
                    if (!missing.Contains(name, StringComparer.OrdinalIgnoreCase)) missing.Add(name);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
            {
                failed++;
            }
        }

        if (missing.Count == 0)
        {
            if (failed > 0) PushLog($"字体检查：{pdfs.Count} 个 PDF 中有 {failed} 个无法检查字体（其余未发现缺失）。");
            return;
        }

        PushLog($"字体检查：{pdfs.Count} 个文件发现 {missing.Count} 个缺失字体（{string.Join("、", missing)}）；可右键「字体缺失详情…」或到「帮助→云端字体库…」查看/安装。");
        await TryReportMissingFontsAsync(missing).ConfigureAwait(true);
    }

    private async Task TryReportMissingFontsAsync(IReadOnlyList<string> missing)
    {
        try
        {
            var document = PrintConfigStore.Read(AppPaths.PrintConfigPath);
            var options = CloudClientOptions.FromConfig(document.Root, AppPaths.DataDirectory);
            if (!options.IsConfigured)
            {
                PushLog("云字体：未配置云端，仅本机提示；配置后可到云端字体库查询/上报。");
                return;
            }

            using var http = new HttpClient();
            var recovery = new CloudDeviceTokenRecovery(
                new CloudCredentials(options.DeviceToken, options.Token, options.ClientId),
                new CloudHttpDeviceTokenIssuer(http, options.ApiUrl, options.ClientId));
            var client = new CloudFontClient(http, options.ApiUrl, options.ClientId, recovery, Path.Combine(AppPaths.DataDirectory, "font_catalog.json"));
            var service = new CloudFontService(client,
                new CloudFontWantQueue(Path.Combine(AppPaths.DataDirectory, "font_wants_queue.json")),
                Path.Combine(AppPaths.DataDirectory, "font_state.json"));
            var result = await service.LookupAsync(missing, force: false, reportMissing: true, flush: true);
            if (!result.Success)
            {
                PushLog("云字体上报：清单暂不可用（" + result.Message + "）。");
            }
            else if (result.Flush is { } flush)
            {
                PushLog(flush.Ok
                    ? $"云字体：已上报 {flush.Sent} 条缺失（队列剩余 {flush.Remaining}）。"
                    : $"云字体：上报失败，已离线保存 {flush.Remaining} 条（{flush.Message}）。");
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or HttpRequestException or System.Text.Json.JsonException or InvalidDataException)
        {
            PushLog("云字体上报异常（不影响添加文件）：" + exception.Message);
        }
    }

    /// <summary>
    /// 对指定行（默认全部）批量调 <c>pdf.inspect</c>：≤200 条/次，超了分批；
    /// item 级错误逐行标中文（不影响其它行）；引擎级故障也不崩界面。
    /// 手填过页数的行只记录引擎返回值，不覆盖显示值。
    /// </summary>
    public async Task InspectPdfPagesAsync(IReadOnlyList<FileRow>? rows = null)
    {
        var targets = (rows ?? Files.ToList()).Where(row => row.IsPdf).ToList();
        if (targets.Count == 0)
        {
            return;
        }

        var inspected = 0;
        var failed = 0;
        var cacheHitsBefore = _gateway.InspectCacheHits;
        try
        {
            foreach (var chunk in targets.Chunk(InspectBatchSize))
            {
                var batch = chunk.ToList();
                var result = await _gateway
                    .InspectPdfAsync(batch.Select(row => row.Path).ToList())
                    .ConfigureAwait(true);

                for (var i = 0; i < batch.Count && i < result.Items.Count; i++)
                {
                    var row = batch[i];
                    var item = result.Items[i];
                    if (item.Error is { } error)
                    {
                        row.ApplyInspectError(error.Code, error.Message);
                        failed++;
                        PushLog($"页数读取失败：{row.Label} → {row.InspectErrorText}");
                    }
                    else if (item.Pages is int pages)
                    {
                        row.ApplyInspect(pages, item.LandscapePages);
                        inspected++;
                    }
                    else
                    {
                        row.ApplyInspectError("ERROR", "引擎返回 pages=null 且没有 error（契约 v1 异常）");
                        failed++;
                    }
                }
            }

            var cacheHits = _gateway.InspectCacheHits - cacheHitsBefore;
            var summary = $"页数：引擎 pdf.inspect 读取 {inspected} 份成功"
                          + (cacheHits > 0 ? $"（其中缓存命中 {cacheHits} 份，未重复解析）": string.Empty)
                          + (failed > 0 ? $"，{failed} 份失败（行内已标中文原因）": string.Empty)
                          + "。";
            PushLog(summary);
            StatusBlock.Text = summary;
        }
        catch (Exception exception)
        {
            var human = UiErrorText.Describe(exception);
            foreach (var row in targets)
            {
                row.ApplyInspectFailureText(human);
            }

            PushLog("页数读取失败（整批）：" + human);
            StatusBlock.Text = "页数读取失败（整批，界面未崩）：" + human;
        }
    }

    public bool MoveUp(int index)
    {
        if (index <= 0 || index >= Files.Count)
        {
            return false;
        }

        Files.Move(index, index - 1);
        FileList.SelectedIndex = index - 1;
        ClearPreview("排序已变化：请重新预演。");
        return true;
    }

    public bool MoveDown(int index)
    {
        if (index < 0 || index >= Files.Count - 1)
        {
            return false;
        }

        Files.Move(index, index + 1);
        FileList.SelectedIndex = index + 1;
        ClearPreview("排序已变化：请重新预演。");
        return true;
    }

    public void RemoveFileAt(int index)
    {
        if (index < 0 || index >= Files.Count)
        {
            return;
        }

        var row = Files[index];
        var label = row.Label;
        _rowCloudTasks.Remove(row);
        _convertedPreview.Remove(row);
        Files.RemoveAt(index);
        RecordFileRemoveUndo(_activeTab, index, new[] { row });
        if (Files.Count > 0)
        {
            FileList.SelectedIndex = Math.Min(index, Files.Count - 1);
        }

        PushLog($"已删除：{label}（剩余 {Files.Count} 行）");
        ClearPreview("列表已变化：请重新预演。");
    }

    // ============================================================
    // 请求组装 / 预演
    // ============================================================

    /// <summary>按当前选项组装整批 files 请求（不包含勾了「首页单面」的行）。</summary>
    public PlanDuplexRequest BuildPlanRequest() => PlanRequestBuilder.BuildForRows(Files.ToList(), Options);

    /// <summary>
    /// 跑「预演页序」：只调引擎 plan.duplex，并把返回值原样渲染；
    /// 有「首页单面」行时先走 fromPages 拿到引擎给的 filePlans，再原样回填批次请求。
    /// 任何失败都被捕获成人话文本（不抛给调用方、不崩界面）。
    /// </summary>
    public async Task RunPreviewAsync()
    {
        try
        {
            LastErrorText = null;
            LastPlanResult = null;
            LastFromPagesResult = null;
            LastPreviewMode = "none";
            _summaryText = "预演中…（等待引擎返回）";

            var rows = Files.ToList();
            PlanRequestBuilder.ValidateOptions(Options);

            PlanDuplexRequest request;
            var simplexRows = rows.Where(row => row.FirstPageSimplex).ToList();
            if (simplexRows.Count > 1)
            {
                throw new PlanInputException("「首页单面」一次只支持 1 份文件（引擎 fromPages 是单文件入口）；请只勾一份。");
            }

            if (simplexRows.Count == 1)
            {
                var simplexRow = simplexRows[0];
                var fromPagesRequest = new PlanDuplexRequest
                {
                    FromPages = PlanRequestBuilder.BuildFromPages(simplexRow, Options),
                    Copies = 1,
                    First = Options.First,
                    ReverseSecond = Options.ReverseSecond,
                    SecondRotate180 = Options.SecondRotate180,
                };

                var fromPagesResult = await _gateway.PlanAsync(fromPagesRequest).ConfigureAwait(true);
                LastFromPagesResult = fromPagesResult;
                var filePlans = fromPagesResult.FilePlans;
                if (filePlans is null || filePlans.Count == 0)
                {
                    throw new InvalidOperationException("引擎 fromPages 没有返回 filePlans（封面拆单），无法继续预演。");
                }

                var specs = new List<PlanFileSpec>();
                foreach (var filePlan in filePlans)
                {
                    specs.Add(new PlanFileSpec
                    {
                        Label = filePlan.Label,
                        Pages = new List<int>(filePlan.Pages),
                        Duplex = filePlan.Duplex,
                        SecondRotate = filePlan.SecondRotate ?? PlanRequestBuilder.RotateSecondFor(Options),
                    });
                }

                foreach (var row in rows.Where(row => !ReferenceEquals(row, simplexRow)))
                {
                    specs.AddRange(PlanRequestBuilder.BuildFileSpecs(row, Options));
                }

                request = new PlanDuplexRequest
                {
                    Files = specs,
                    Copies = Options.Copies,
                    First = Options.First,
                    ReverseSecond = Options.ReverseSecond,
                    SecondRotate180 = Options.SecondRotate180,
                };
                LastPreviewMode = "fromPages+files";
                PushLog($"封面拆单：fromPages 返回 filePlans {filePlans.Count} 条（引擎），已原样回填批次请求（前端未改页序）。");
            }
            else
            {
                request = BuildPlanRequest();
                LastPreviewMode = "files";
            }

            var result = await _gateway.PlanAsync(request).ConfigureAwait(true);
            LastPlanResult = result;
            RenderPlan(result);
            StatusBlock.Text =
                $"预演完成：张数 {result.SheetCount}（引擎返回），第 1 趟 {result.FirstPass.Count} 槽 / 第 2 趟 {result.SecondPass.Count} 槽。";
            PushLog($"预演完成：sheetCount={result.SheetCount} firstPass={result.FirstPass.Count} secondPass={result.SecondPass.Count}（引擎 plan.duplex）");
            foreach (var note in result.Notes)
            {
                PushLog("引擎提示：" + note);
            }
        }
        catch (Exception exception)
        {
            LastErrorText = UiErrorText.Describe(exception);
            LastPlanResult = null;
            _firstPassText = string.Empty;
            _secondPassText = string.Empty;
            _summaryText = LastErrorText;
            StatusBlock.Text = "预演失败：已显示中文错误（保留原始 code），界面可继续操作，不会崩、不会挂死。";
            PushLog(LastErrorText);
        }
    }

    private void RenderPlan(PlanDuplexResult result)
    {
        _firstPassText = RenderPass("第 1 趟", result.FirstPass);
        _secondPassText = RenderPass("第 2 趟", result.SecondPass);

        var summary = new StringBuilder();
        summary.AppendLine(
            $"张数：{result.SheetCount} ｜ 第 1 趟空白占位：{result.BlankSlotsFirst} ｜ 第 2 趟空白占位：{result.BlankSlotsSecond}");
        summary.AppendLine(
            $"份数：{result.Copies} ｜ 首页约定：{result.First} ｜ 第 2 趟逆序：{(result.ReverseSecond ? "是": "否")}");
        summary.Append("数据来源：引擎 plan.duplex 返回值（前端未参与页序计算）");
        if (LastFromPagesResult?.FilePlans is { } filePlans)
        {
            summary.Append($"；fromPages 拆单 filePlans：{filePlans.Count} 条（引擎返回）");
        }

        if (result.Notes.Count > 0)
        {
            summary.AppendLine();
            summary.AppendLine("引擎 notes：");
            foreach (var note in result.Notes)
            {
                summary.AppendLine("· " + note);
            }
        }

        _summaryText = summary.ToString();
    }

    private static string RenderPass(string title, IReadOnlyList<PassSlot> slots)
    {
        var text = new StringBuilder();
        text.AppendLine($"{title}（引擎返回值）：共 {slots.Count} 槽");
        for (var i = 0; i < slots.Count; i++)
        {
            var slot = slots[i];
            var page = slot.Page is int value ? $"第 {value} 页": "空白占位";
            var rotate = slot.Rot ? "｜第 2 面旋转 180°": string.Empty;
            text.AppendLine($"槽 {i + 1}：{page}｜纸 {slot.Sheet + 1}{rotate}｜{slot.Label}");
        }

        return text.ToString();
    }

    private void ClearPreview(string summary)
    {
        LastPlanResult = null;
        LastFromPagesResult = null;
        LastErrorText = null;
        _firstPassText = string.Empty;
        _secondPassText = string.Empty;
        _summaryText = summary;
    }

    // ============================================================
    // 日志 / 状态
    // ============================================================

    public void PushLog(string message)
    {
        var line = $"{DateTime.Now:HH:mm:ss} {message}";
        Logs.Add(line);
        DesktopLog.Append(AppPaths.DataDirectory, message);
        while (Logs.Count > MaxLogEntries)
        {
            Logs.RemoveAt(0);
        }

        if (LogList is not null && LogList.Items.Count > 0)
        {
            LogList.ScrollIntoView(LogList.Items[LogList.Items.Count - 1]);
        }
    }

    // ============================================================
    // 事件处理
    // ============================================================

    private async void OnAddFilesClick(object sender, RoutedEventArgs e)
    {
        if (_activeTab.IsFrozen)
        {
            StatusBlock.Text = "当前标签页已冻结（只读），不能添加文件；请点「+」新建标签页。";
            return;
        }

        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "添加打印文件（PDF / Office / 图片 / Markdown / 文本）",
            Filter = "所有支持的文件|*.pdf;*.doc;*.docx;*.wps;*.rtf;*.xls;*.xlsx;*.xlsm;*.xlsb;*.et;*.ppt;*.pptx;*.dps;*.odp;*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.webp;*.tif;*.tiff;*.md;*.txt;*.csv|演示文稿|*.ppt;*.pptx;*.dps;*.odp|PDF 文件|*.pdf|所有文件|*.*",
            Multiselect = true,
        };
        if (dialog.ShowDialog(this) == true)
        {
            await AddPathsAsync(dialog.FileNames);
        }
    }

    private void OnRemoveFilesClick(object sender, RoutedEventArgs e)
    {
        var selected = FileList.SelectedItems.Cast<FileRow>().ToList();
        if (selected.Count == 0)
        {
            PushLog("删除：请先选中至少一行。");
            return;
        }

        foreach (var row in selected)
        {
            RemoveFileAt(Files.IndexOf(row));
        }
    }

    private void OnMoveUpClick(object sender, RoutedEventArgs e)
    {
        if (!MoveUp(FileList.SelectedIndex))
        {
            PushLog("上移：请先选中一行（且不在首位）。");
        }
    }

    private void OnMoveDownClick(object sender, RoutedEventArgs e)
    {
        if (!MoveDown(FileList.SelectedIndex))
        {
            PushLog("下移：请先选中一行（且不在末位）。");
        }
    }

    private void OnFilesDragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(InternalDragFormat))
        {
            e.Effects = DragDropEffects.Move;
            e.Handled = true;
            return;
        }

        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private async void OnFilesDrop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(InternalDragFormat) is List<FileRow> dragged && dragged.Count > 0)
        {
            ApplyInternalRowDrop(dragged, e);
            e.Handled = true;
            return;
        }

        if (e.Data.GetData(DataFormats.FileDrop) is string[] paths)
        {
            await AddPathsAsync(paths);
        }

        e.Handled = true;
    }

    private async void OnPreviewClick(object sender, RoutedEventArgs e)
    {
        await RunPreviewAsync();
    }

    private void OnThemeSystemClick(object sender, RoutedEventArgs e) => SelectThemeMode(ThemeSettingsStore.ModeSystem);

    private void OnThemeLightClick(object sender, RoutedEventArgs e) => SelectThemeMode(ThemeSettingsStore.ModeLight);

    private void OnThemeDarkClick(object sender, RoutedEventArgs e) => SelectThemeMode(ThemeSettingsStore.ModeDark);

    private void OnSettingsClick(object sender, RoutedEventArgs e) => OpenSettingsDialog(initialPage: 0);

    private void OnCloudSettingsClick(object sender, RoutedEventArgs e) => OpenSettingsDialog(initialPage: 1);

    internal void OpenSettingsDialog(int initialPage = 0)
    {
        try
        {
            SettingsWindow? dialog = null;
            var configPath = Path.Combine(SprintDataDirectory, "print_config.json");
            dialog = new SettingsWindow(configPath, initialPage)
            {
                Owner = IsVisible ? this : null,
                OpenPauseSchedule = () =>
                {
                    var pause = new Hn.Desktop.Interaction.PauseScheduleDialog(this) { Owner = dialog! };
                    pause.ShowDialog();
                    _ = SyncCloudModeAsync(report: true);
                },
                OpenDefaultTaskOptions = () =>
                {
                    var options = new DefaultTaskOptionsWindow(configPath) { Owner = dialog };
                    options.ShowDialog();
                },
                OpenPrinterProfiles = () =>
                {
                    var profiles = new PrinterProfilesWindow(configPath) { Owner = dialog };
                    if (profiles.ShowDialog() == true)
                    {
                        _ = ApplySettingsChangesAsync(new[] { "printer_profiles" });
                    }
                },
                OnSettingsApplied = ApplySettingsChangesAsync,
                GetCloudConnectionState = () => (FormatCloudStatusBadgeText(), _ownedCloudRuntime is { IsRunning: true }),
                OnToggleCloudConnection = ToggleCloudConnectionAsync,
                OnReissueDeviceToken = async () =>
                {
                    var rt = _ownedCloudRuntime;
                    if (rt is null)
                    {
                        await EnsureCloudRuntimeAsync().ConfigureAwait(true);
                        rt = _ownedCloudRuntime;
                    }
                    if (rt is null)
                    {
                        return (false, "请先启用云端并填写有效地址与主令牌，保存后再重新签发。");
                    }
                    var issued = await rt.IssueNewDeviceTokenAsync().ConfigureAwait(true);
                    if (!issued.Success)
                    {
                        return (false, "签发失败：" + (issued.Message ?? $"HTTP {issued.StatusCode}"));
                    }
                    await DisconnectCloudRuntimeAsync().ConfigureAwait(true);
                    await EnsureCloudRuntimeAsync().ConfigureAwait(true);
                    return (true, "新设备令牌已签发保存，并已使用新令牌重新连接云端。");
                },
            };
            if (dialog.ShowDialog() == true)
            {
                if (dialog.SavedAny || dialog.StartupChanged)
                {
                    if (dialog.SavedAny)
                    {
                        PushLog($"设置：已保存 {dialog.WrittenKeys.Count} 项（{string.Join("、", dialog.WrittenKeys)}）；旧配置已备份");
                        _ = ApplySettingsChangesAsync(dialog.WrittenKeys);
                    }

                    if (dialog.StartupChanged)
                    {
                        PushLog("设置：开机启动项已更新。");
                    }

                    StatusBlock.Text = "设置已保存并即时生效。";
                }
                else
                {
                    PushLog("设置：未改动任何项，未写盘。");
                    StatusBlock.Text = "设置未改动，未写盘。";
                }
            }
            else
            {
                PushLog("设置：已取消。");
            }
        }
        catch (Exception exception) when (exception is InvalidDataException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            PushLog("设置：读取配置失败（原文件已保留）：" + exception.Message);
            AppMessageBox.Show(this, "读取设置失败（原文件已保留）：" + exception.Message, "设置", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void OnCloudTasksClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var options = ReadCloudOptions();
            if (options.IsConfigured)
            {
                await EnsureCloudRuntimeAsync().ConfigureAwait(true);
            }

            ShowCloudTasksWindowNonModal();
        }
        catch (Exception exception) when (exception is InvalidDataException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            PushLog("云端任务：读取配置失败（原文件已保留）：" + exception.Message);
            AppMessageBox.Show(this, "读取云端配置失败（原文件已保留）：" + exception.Message, "云端任务", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async Task PersistCloudDeviceTokenAsync(CloudClientOptions updated)
    {
        try
        {
            var document = PrintConfigStore.Read(AppPaths.PrintConfigPath);
            document.SetString("cloud_device_token", updated.DeviceToken ?? "");
            PrintConfigStore.Save(AppPaths.PrintConfigPath, document);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            PushLog("云端设备 token 回写失败：" + exception.Message);
        }
        await Task.CompletedTask;
    }

    /// <summary>把已下载的云端任务文件加入主窗口列表并绑定任务元数据（不自动打印）。</summary>
    internal async Task<FileRow?> AddCloudTaskAsync(CloudPrintTask task, string localPath)
    {
        var before = Files.Count;
        await AddPathsAsync(new[] { localPath }, row =>
        {
            // 转换前先落云任务的引擎/版式选项，确保导入后的页数/预览按云端版式转换。
            row.AgentImageOrientation = string.IsNullOrWhiteSpace(task.ImageOrientation) ? "auto" : task.ImageOrientation;
            row.AgentMdEngine = task.MdEngine ?? "";
            row.AgentPptOptionsJson = string.IsNullOrWhiteSpace(task.PptOptionsJson) ? "{}" : task.PptOptionsJson;
        }).ConfigureAwait(true);
        var added = Files.Skip(before).FirstOrDefault();
        if (added is null) return null;
        added.CopiesText = Math.Max(1, task.Copies).ToString(CultureInfo.InvariantCulture);
        added.AgentDuplex = string.Equals(task.Duplex, "off", StringComparison.OrdinalIgnoreCase) ? "off" : "on";
        added.PageRange = task.PageRange ?? "";
        added.SimplexPages = task.SimplexPages ?? "";
        added.PagesPerSheet = added.NupApplies ? NupLayout.NormalizePagesPerSheet(task.PagesPerSheet) : 1;
        added.Collate = task.Collate;
        added.ColorMode = ColorModes.Normalize(task.ColorMode);
        added.BlankTailExclude = task.BlankTailExclude;
        added.AgentImageOrientation = string.IsNullOrWhiteSpace(task.ImageOrientation) ? "auto" : task.ImageOrientation;
        added.AgentMdEngine = task.MdEngine ?? "";
        added.AgentPptOptionsJson = string.IsNullOrWhiteSpace(task.PptOptionsJson) ? "{}" : task.PptOptionsJson;
        if (added.IsPresentation) InitializePptRowState(added);
        _rowCloudTasks[added] = task;
        PushLog($"云端任务 #{task.TaskId}（订单 {task.OrderNumber}）：已加入主窗口列表，等待操作员点击打印。");
        return added;
    }

    private async void OnPrintClick(object sender, RoutedEventArgs e)
    {
        if (Files.Count == 0)
        {
            PushLog("打印：文件列表为空。");
            return;
        }

        var dialog = new PrintConfirmWindow { Owner = this };
        if (dialog.ShowDialog() != true) return;
        try
        {
            await RunPrintSprintAsync(dialog.Gate, dialog.SelectedMode).ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            PushLog("打印流程异常：" + exception.Message);
            AppMessageBox.Show(this, "打印流程异常：" + exception.Message, "打印", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void OnResumeQueueClick(object sender, RoutedEventArgs e)
    {
        var dialog = new PrintConfirmWindow { Owner = this };
        if (dialog.ShowDialog() != true) return;
        try
        {
            await ResumePrintQueueAsync(dialog.Gate).ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            PushLog("继续打印队列异常：" + exception.Message);
        }
    }

    /// <summary>
    /// 主窗口受控打印入口（UI 的打印按钮与无头集成测试共用）：
    ///   · 依据当前文件列表/云端任务元数据构造任务；逐项调用 PrintSprintCoordinator.RunAsync；
    ///   · 手动双面第 1 趟后自动弹出翻纸确认窗，只有操作员点击「继续打第 2 趟」才发第 2 趟；跳过/关窗走补救台账；
    ///   · 忙队列返回 Queued 后不自动续打；由界面「继续队列」或测试显式调用 ResumePrintQueueAsync。
    /// </summary>
    internal Task<PrintSprintSnapshot> RunPrintSprintAsync(PrintSafetyGate gate, PrintSequenceMode mode, CancellationToken cancellationToken = default, bool? interactive = null) =>
        RunPrintSprintAsync(gate, (PrintSequenceMode?)mode, cancellationToken, interactive);

    internal async Task<PrintSprintSnapshot> RunPrintSprintAsync(PrintSafetyGate gate, PrintSequenceMode? modeOverride, CancellationToken cancellationToken = default, bool? interactive = null)
    {
        if (BlockedByPendingPptReconvert(Files, "打印"))
        {
            var blocked = new PrintSprintSnapshot(PrintJobPhase.Failed, null, null, false, false, false, PptPendingGateMessage, null, 0, 0, null, null);
            LastPrintSnapshot = blocked;
            LastErrorText = PptPendingGateMessage;
            return blocked;
        }

        PrintSprintSnapshot result;
        await _printOperationGate.WaitAsync(cancellationToken).ConfigureAwait(true);
        try
        {
            var jobs = await BuildPrintJobsAsync(gate, modeOverride, cancellationToken).ConfigureAwait(true);
            result = await RunPrintJobsAsync(jobs, gate, cancellationToken, interactive).ConfigureAwait(true);
        }
        finally
        {
            _printOperationGate.Release();
        }

        // 同会话忙时自动排队的批次：当前打印结束后按 FIFO 自动接上（重启后队列不在内存集合里，须人工点「继续队列」）。
        await DrainSessionAutoQueueAsync(gate, cancellationToken, interactive).ConfigureAwait(true);
        return result;
    }

    private async Task DrainSessionAutoQueueAsync(PrintSafetyGate gate, CancellationToken cancellationToken, bool? interactive)
    {
        while (_sessionAutoQueueIds.Count > 0 && !cancellationToken.IsCancellationRequested)
        {
            var nextBatchId = _sessionAutoQueueIds.Dequeue();
            var configPath = Path.Combine(SprintDataDirectory, "print_config.json");
            var queuedJobs = PrintSprintCoordinator.TakeQueuedBatch(configPath, nextBatchId);
            if (queuedJobs.Count == 0) continue;
            DispatchLog($"打印队列：开始自动接续本会话排队批次 #{nextBatchId}（{queuedJobs.Count} 个任务）。");
            await _printOperationGate.WaitAsync(cancellationToken).ConfigureAwait(true);
            try
            {
                await RunPrintJobsAsync(queuedJobs, gate, cancellationToken, interactive).ConfigureAwait(true);
            }
            finally
            {
                _printOperationGate.Release();
            }

            if (_stackWindow is not null)
            {
                await _stackWindow.RefreshStackAsync().ConfigureAwait(true);
            }
        }
    }

    /// <summary>串行执行已构建好的打印任务（调用方必须已持有 _printOperationGate）。</summary>
    private async Task<PrintSprintSnapshot> RunPrintJobsAsync(List<PrintSprintJob> jobs, PrintSafetyGate gate, CancellationToken cancellationToken, bool? interactive = null)
    {
        if (jobs.Count == 0)
        {
            var failed = new PrintSprintSnapshot(PrintJobPhase.Failed, null, null, false, false, false, "文件列表没有可打印的 PDF（或页数未就绪）", null, 0, 0, null, null);
            LastPrintSnapshot = failed;
            PushLog("打印：" + failed.Error);
            return failed;
        }

        var configPath = Path.Combine(SprintDataDirectory, "print_config.json");
        var settings = ReadPrintConfigSettings();
        _printCoordinator?.Dispose();
        var sink = PrintSinkFactory?.Invoke() ?? _defaultPrintSink;
        var coordinator = new PrintSprintCoordinator(
            SprintDataDirectory,
            sink,
            PrintThumbnailFactory,
            PrintBackendFactory,
            () => Files.SelectMany(row => new[] { row.Path, row.StagedPath })
                .Concat(jobs.SelectMany(job => new[] { job.SourcePath, job.StagedPath }))
                .Concat(PrintSprintCoordinator.CollectQueuedFilePaths(configPath)));
        _printCoordinator = coordinator;
        // 2026-12-31：blank_split_interactive 跟随 interactive（人工开始打印=true；云端自动/预约/追加/助手=false）；
        // settings.BlankSplitAsk 单独决定「达到拆单条件先询问还是直接拆」（记住过 false 时仍交互拆单）。
        var userInteractive = interactive ?? true;
        var allowBlankInteractive = userInteractive;
        var isAutoDuplexPrinter = !IsManualDuplexPrinter()
            && jobs.All(j => j.Mode != PrintSequenceMode.ManualDuplex)
            && jobs.Any(j => j.Mode == PrintSequenceMode.AutoDuplex);
        var trayPath = TrayLedgerPath ?? Path.Combine(SprintDataDirectory, "tray_sheets.json");
        var bigJobInteractive = userInteractive
            && (BigJobChunkGateHandler is not null || (IsVisible && !IsHeadlessInvocation()));
        _splitFlowActive = false;
        var batch = new BlankSplitBatchCoordinator(async (job, hooks, token) =>
        {
            var runHooks = new PrintChunkHooks(
                OnChunkStart: info =>
                {
                    if (!bigJobInteractive || _splitFlowActive) return;
                    ShowBigJobPrintingStage(info);
                },
                ChunkGate: info =>
                {
                    // 无人值守 / 隐藏的自动化路径 / 空白页拆单进行中的子批次：保持旧行为自动继续。
                    if (!bigJobInteractive || _splitFlowActive) return true;
                    if (BigJobChunkGateHandler is not null) return BigJobChunkGateHandler(info);
                    return WaitForBigJobChunkConfirmation(info, token);
                },
                OnProgress: hooks?.OnProgress);
            LastPrintSnapshot = await coordinator.RunAsync(job, gate, token, runHooks).ConfigureAwait(true);
            var snapshot = LastPrintSnapshot;
            if (bigJobInteractive && !_splitFlowActive)
            {
                RunOnUi(() =>
                {
                    if (_splitDialog is { CurrentMode: "big_job" } dialog) dialog.Finish();
                });
            }
            DispatchLog($"打印：{job.DisplayName} phase={snapshot.Phase} pages={snapshot.PagesSent} backend={(gate.IsPhysical ? "win-gdi": "record-only")}"
                    + (snapshot.Phase == PrintJobPhase.Queued ? $" queueId={snapshot.QueueId}（等待显式续打）": "")
                    + (snapshot.Error is null ? "": " error=" + snapshot.Error));
            if (snapshot.Phase == PrintJobPhase.AwaitingOperator)
            {
                await ShowManualFlipAsync(coordinator).ConfigureAwait(true);
                snapshot = coordinator.CurrentSnapshot;
                LastPrintSnapshot = snapshot;
            }

            // 硬规矩 13：跳过/入补救台账时标记对应行 RemedyPending 并刷新菜单角标，防止普通入口重打。
            if (snapshot.Phase == PrintJobPhase.Skipped && !string.IsNullOrWhiteSpace(snapshot.RemedyId))
            {
                MarkRowRemedyPending(job, snapshot.RemedyId);
                UpdateRemedyMenuBadge();
            }

            return snapshot;
        });
        BlankSplitBatchResult splitResult;
        try
        {
            splitResult = await batch.RunAsync(
                jobs,
                interactive: allowBlankInteractive,
                confirm: null,
                trayLedgerPath: trayPath,
                cancellationToken: cancellationToken,
                thresholdOverride: settings.BlankSplitThresholdManual,
                isAutoDuplexPrinter: isAutoDuplexPrinter,
                minBlanksOverride: settings.BlankSplitMinBlanks,
                ask: settings.BlankSplitAsk,
                decide: DecideBlankSplitAsync,
                onStage: update => RunOnUi(() => HandleBlankSplitStage(update)),
                onProgress: (sent, total) => RunOnUi(() =>
                {
                    if (_splitDialog is { IsVisible: true } dialog) dialog.SetProgress(sent, total);
                })).ConfigureAwait(true);
        }
        finally
        {
            _splitFlowActive = false;
            FinishSplitDialog();
        }

        LastBlankSplitResult = splitResult;
        if (LastBlankSplitResult.UntendedLog is { Length: > 0 } untended) DispatchLog(untended);
        if (LastBlankSplitResult.Error is { Length: > 0 } splitError) DispatchLog("空白拆单/批量打印：" + splitError);
        else if (LastBlankSplitResult.SplitApplied)
        {
            DispatchLog(LastBlankSplitResult.SheetsTaken > 0
                ? $"空白拆单：单面块 {LastBlankSplitResult.SimplexBlockCount} 个先打，取走 {LastBlankSplitResult.SheetsTaken} 张；出纸槽台账 {LastBlankSplitResult.TrayBefore}→{LastBlankSplitResult.TrayAfter}；随后双面/整单块，共 {LastBlankSplitResult.PrintedCount} 个任务。"
                : $"空白拆单：单面块 {LastBlankSplitResult.SimplexBlockCount} 个先打（未取走，照打、不扣台账）；随后双面/整单块，共 {LastBlankSplitResult.PrintedCount} 个任务。");
        }

        if (LastBlankSplitResult.LastSnapshot is not null) LastPrintSnapshot = LastBlankSplitResult.LastSnapshot;
        return LastPrintSnapshot ?? new PrintSprintSnapshot(PrintJobPhase.Failed, null, null, false, false, false, LastBlankSplitResult.Error ?? "没有任务完成", null, 0, 0, null, null);
    }

    private void MarkRowRemedyPending(PrintSprintJob job, string remedyId)
    {
        foreach (var row in Files)
        {
            if (string.Equals(row.Path, job.SourcePath, StringComparison.OrdinalIgnoreCase)
                || string.Equals(row.StagedPath, job.StagedPath, StringComparison.OrdinalIgnoreCase))
            {
                row.RemedyPending = remedyId;
            }
        }
    }

    private bool ReadBlankSplitInteractive()
    {
        try
        {
            var document = PrintConfigStore.Read(Path.Combine(SprintDataDirectory, "print_config.json"));
            if (document.Root["blank_split_interactive"] is System.Text.Json.Nodes.JsonValue value && value.TryGetValue<bool>(out var enabled)) return enabled;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
        }
        return true;
    }

    internal async Task<PrintSprintSnapshot?> ResumePrintQueueAsync(PrintSafetyGate gate, CancellationToken cancellationToken = default)
    {
        if (BlockedByPendingPptReconvert(Files, "继续队列"))
        {
            var blocked = new PrintSprintSnapshot(PrintJobPhase.Failed, null, null, false, false, false, PptPendingGateMessage, null, 0, 0, null, null);
            LastPrintSnapshot = blocked;
            LastErrorText = PptPendingGateMessage;
            return blocked;
        }

        await _printOperationGate.WaitAsync(cancellationToken).ConfigureAwait(true);
        try
        {
            if (_printCoordinator is null)
            {
                var sink = PrintSinkFactory?.Invoke() ?? _defaultPrintSink;
                _printCoordinator = new PrintSprintCoordinator(
                    SprintDataDirectory,
                    sink,
                    PrintThumbnailFactory,
                    PrintBackendFactory,
                    () => Files.SelectMany(row => new[] { row.Path, row.StagedPath }));
            }

            var result = await _printCoordinator.ResumeQueueAsync(gate, cancellationToken).ConfigureAwait(true);
            LastPrintSnapshot = result ?? LastPrintSnapshot;
            PushLog(result is null ? "继续队列：当前有打印任务进行中，未自动续打。": $"继续队列：{result.Label ?? "队列"} phase={result.Phase} pages={result.PagesSent}");
            if (result?.Phase == PrintJobPhase.AwaitingOperator)
            {
                await ShowManualFlipAsync(_printCoordinator).ConfigureAwait(true);
                LastPrintSnapshot = _printCoordinator.CurrentSnapshot;
            }
            return result;
        }
        finally
        {
            _printOperationGate.Release();
        }
    }

    private Task ShowManualFlipAsync(PrintSprintCoordinator coordinator)
    {
        if (Dispatcher.CheckAccess())
        {
            return ShowManualFlipCoreAsync(coordinator);
        }

        return Dispatcher.InvokeAsync(() => ShowManualFlipCoreAsync(coordinator)).Task.Unwrap();
    }

    private async Task ShowManualFlipCoreAsync(PrintSprintCoordinator coordinator)
    {
        // 空白页拆单第 2 批（双面组）进入手动双面流程后，交给「手动双面打印」常驻窗接手翻纸；
        // 两个置顶常驻窗不能同时盖在屏幕上（2026-12-31 同步 Python 口径）。
        HideSplitDialogForHandoff();
        if (ManualFlipHandler is not null)
        {
            await ManualFlipHandler(coordinator).ConfigureAwait(true);
            return;
        }

        var flip = new ManualDuplexWindow(coordinator) { Owner = IsVisible ? this : null };
        flip.ShowDialog();
    }

    private async Task<List<PrintSprintJob>> BuildPrintJobsAsync(PrintSafetyGate gate, PrintSequenceMode? modeOverride, CancellationToken cancellationToken)
    {
        var jobs = new List<PrintSprintJob>();
        var localIndex = 0;
        var rows = Files.ToList();
        foreach (var row in rows)
        {
            localIndex++;
            if (row.HasRemedyPending)
            {
                PushLog($"打印：跳过待补救半成品文件 {row.Label}（{row.RemedyPending}），请在半成品补救窗处理。");
                continue;
            }

            _rowCloudTasks.TryGetValue(row, out var cloudTask);
            var job = await BuildPrintJobAsync(row, cloudTask, gate, modeOverride, localIndex, cancellationToken).ConfigureAwait(true);
            if (job is not null) jobs.AddRange(SplitJobForSimplexPages(row, cloudTask, job));
        }

        if (jobs.Count > 0 && _activeTab.CoverPageEnabled)
        {
            var coverJob = TryBuildCoverPageJob(_activeTab, rows, gate);
            if (coverJob is not null)
            {
                jobs.Insert(0, coverJob);
            }
        }

        return jobs;
    }

    /// <summary>生成订单首页 PDF（勾选「首页」时前置单面出纸，含订单号/归属/派送/文件清单/备注）。</summary>
    private PrintSprintJob? TryBuildCoverPageJob(MainTab tab, IReadOnlyList<FileRow> rows, PrintSafetyGate gate)
    {
        try
        {
            var dir = Path.Combine(SprintDataDirectory, "converted");
            Directory.CreateDirectory(dir);
            var pdfPath = Path.Combine(dir, $"cover_{DateTime.Now:yyyyMMdd_HHmmss}_{Guid.NewGuid():N}.pdf");
            var lines = new List<string>
            {
                "════════════════════════════════════════",
                $"订单号：{(string.IsNullOrWhiteSpace(tab.OrderNumber) ? tab.Title : tab.OrderNumber)}",
                $"打印时间：{DateTime.Now:yyyy-MM-dd HH:mm:ss}",
            };
            if (!string.IsNullOrWhiteSpace(tab.OwnerName)) lines.Add($"归属：{tab.OwnerName}");
            if (tab.DeliveryEnabled) lines.Add($"派送：是（{tab.DeliveryLocation}）");
            if (!string.IsNullOrWhiteSpace(tab.Urgency) && tab.Urgency != "低") lines.Add($"优先级：{tab.Urgency}");
            if (!string.IsNullOrWhiteSpace(tab.Remark)) lines.Add($"备注：{tab.Remark}");
            lines.Add("────────────────────────────────────────");
            lines.Add($"文件清单（共 {rows.Count} 个）：");
            for (var i = 0; i < rows.Count; i++)
            {
                var r = rows[i];
                lines.Add($"  {i + 1}. {r.Label}  [{r.DuplexDisplay} · {r.Copies ?? 1}份 · {r.PageCountDisplay}页]");
            }

            lines.Add("════════════════════════════════════════");
            var generated = Hn.Documents.Generation.PdfGenerator.CreateFromText(string.Join("\n", lines), pdfPath);
            if (!generated.Ok)
            {
                PushLog("首页：生成订单首页 PDF 失败：" + generated.Error);
                return null;
            }

            var settings = ReadPrintConfigSettings();
            PushLog($"首页：已生成订单首页 PDF（{generated.PageCount} 页），将置于本批最前单面打印。");
            return new PrintSprintJob
            {
                SourcePath = pdfPath,
                StagedPath = pdfPath,
                DisplayName = "订单首页.pdf",
                OrderNumber = tab.OrderNumber,
                PageRange = "",
                Pages = Enumerable.Range(1, Math.Max(1, generated.PageCount)).ToList(),
                Copies = 1,
                Mode = PrintSequenceMode.Simplex,
                PrinterName = gate.PrinterName,
                Paper = settings.PaperSize,
                Orientation = "portrait",
                Monochrome = true,
                // 首页为本地生成的黑色文字单页：Python print_pdf 调用未传 color_mode（走默认灰度输出），
                // 不继承用户文件彩色；首页计费走固定 cover_page_price，不按彩打单价。
                ColorMode = ColorModes.Grayscale,
                PagesPerSheet = 1,
                Collate = true,
                SourcePageCount = generated.PageCount,
                ChunkSides = settings.BigJobChunkSides,
                ChunkThreshold = settings.BigJobChunkThreshold,
                ChunkPauseMs = settings.BigJobChunkPauseMs,
                HealthGate = settings.PrinterHealthGate,
                ScaleMode = settings.ScaleMode,
                ScalePercent = settings.ScalePercent,
                RenderDpi = _globalDpi,
            };
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            PushLog("首页：生成订单首页异常：" + exception.Message);
            return null;
        }
    }

    /// <summary>
    /// 封面/单面页多段选择：本地文件若在双面任务中指定了单面页（如 "1" 或 "1,16-23"），
    /// 把所选页拆成先打的单面任务、其余页保持原模式（自动双面/手动双面）随后打印；全部页均为单面页时整单转单面。
    /// 云端任务按云端 simplexPages 同样拆分：单面封面任务不携带 CloudTaskId（不单独发云端回执），
    /// 仅剩余页任务携带 CloudTaskId 在整单末尾发成功回执，避免同一云端任务重复上报。
    /// </summary>
    internal List<PrintSprintJob> SplitJobForSimplexPages(FileRow row, CloudPrintTask? cloudTask, PrintSprintJob job)
    {
        // 每版多页（N-up>1）时封面单面页不适用：不拆分，整单按原任务由协调器拼版。
        if (job.PagesPerSheet > 1)
        {
            return new List<PrintSprintJob> { job };
        }

        var simplexSpec = cloudTask is not null ? cloudTask.SimplexPages : row.SimplexPages;
        if (string.IsNullOrWhiteSpace(simplexSpec) || job.Pages.Count == 0 || job.Mode == PrintSequenceMode.Simplex)
        {
            return new List<PrintSprintJob> { job };
        }

        IReadOnlySet<int> simplex;
        try
        {
            var pageCount = row.PageCount is int known && known > 0 ? known : job.Pages.Max();
            var pageRange = cloudTask is not null ? cloudTask.PageRange : row.PageRange;
            simplex = CorePageRange.SimplexPageSet(pageRange, pageCount, simplexSpec);
        }
        catch (ArgumentException)
        {
            PushLog($"打印：{row.Label} 的封面单面页「{simplexSpec}」无法解析，按整单原模式打印。");
            return new List<PrintSprintJob> { job };
        }

        var simplexPages = job.Pages.Where(simplex.Contains).ToList();
        if (simplexPages.Count == 0)
        {
            PushLog($"打印：{row.Label} 的封面单面页「{simplexSpec}」与当前页码范围无交集，按整单原模式打印。");
            return new List<PrintSprintJob> { job };
        }

        if (simplexPages.Count == job.Pages.Count)
        {
            return new List<PrintSprintJob> { job with { Mode = PrintSequenceMode.Simplex } };
        }

        var bodyPages = job.Pages.Where(page => !simplex.Contains(page)).ToList();
        // 只有剩余页任务保留云端任务号/文件号：整单在末尾只发一次成功回执；封面任务作为本地前置单面出纸。
        var coverJob = job with
        {
            Id = job.Id + "-cover",
            Pages = simplexPages,
            Mode = PrintSequenceMode.Simplex,
            CloudTaskId = null,
            CloudFileId = null,
        };
        return new List<PrintSprintJob>
        {
            coverJob,
            job with { Id = job.Id + "-body", Pages = bodyPages },
        };
    }

    /// <summary>把一行（本地列表行或云端任务自持副本）构造成打印任务；逐文件解析单/双面、读取全部配置键与档案。</summary>
    private async Task<PrintSprintJob?> BuildPrintJobAsync(
        FileRow row,
        CloudPrintTask? cloudTask,
        PrintSafetyGate gate,
        PrintSequenceMode? modeOverride,
        int localIndex,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(row.StagedPath))
        {
            PushLog($"打印：跳过不存在文件：{row.Label}");
            return null;
        }

        var printablePath = row.StagedPath;
        int pageCount;
        if (!row.IsPdf)
        {
            if (!DocumentConversionService.IsPrintableSource(printablePath))
            {
                PushLog($"打印：跳过不支持转换的文件类型：{row.Label}");
                return null;
            }

            // 添加时已自动转换过的文件直接复用（云端任务自持副本 / 本地文件均不重复起 Office）。
            if (cloudTask is null && _convertedPreview.TryGetValue(row, out var previewPdf) && File.Exists(previewPdf))
            {
                printablePath = previewPdf;
                pageCount = row.PageCount ?? 0;
            }
            else
            {
                var converted = await ConvertToPdfAsync(row, cloudTask, localIndex, cancellationToken).ConfigureAwait(true);
                if (converted is null) return null;
                printablePath = converted;
                pageCount = 0;
            }
        }
        else
        {
            pageCount = row.PageCount ?? 0;
        }

        if (pageCount <= 0)
        {
            try { pageCount = PdfRasterizer.GetPageCount(printablePath); }
            catch (Exception exception) when (exception is PdfRasterException or IOException or UnauthorizedAccessException or ArgumentException) { pageCount = 0; }
        }

        if (pageCount <= 0)
        {
            PushLog($"打印：跳过页数未就绪的 {row.Label}（请先添加/读取页数，或转换后重试）。");
            return null;
        }

        var pageRange = cloudTask is null ? row.PageRange : (cloudTask.PageRange ?? "");
        List<int> pages;
        try { pages = CorePageRange.SelectedPages(pageRange, pageCount).ToList(); }
        catch (ArgumentException) { pages = Enumerable.Range(1, pageCount).ToList(); }
        if (pages.Count == 0) pages = Enumerable.Range(1, pageCount).ToList();
        var copies = cloudTask?.Copies > 0 ? cloudTask.Copies : (row.Copies ?? 1);
        var activeProfile = ReadActivePrinterProfile(gate.PrinterName);
        var manualPrinter = activeProfile?.AutoDuplex == false;
        var jobMode = ResolveRowPrintMode(row, cloudTask, modeOverride, manualPrinter);
        var pagesPerSheet = cloudTask is not null
            ? (row.NupApplies || NupLayout.Applies(row.Label) ? NupLayout.NormalizePagesPerSheet(cloudTask.PagesPerSheet) : 1)
            : row.EffectivePagesPerSheet;
        var physicalPages = pagesPerSheet > 1 ? NupLayout.PageCount(pages.Count, pagesPerSheet) : pages.Count;
        if (physicalPages == 1)
        {
            // 单页硬闸门按物理页数判定（含 N-up 折叠后只有 1 版）：一律单面。
            jobMode = PrintSequenceMode.Simplex;
        }

        var colorMode = cloudTask is not null ? ColorModes.Normalize(cloudTask.ColorMode) : row.EffectiveColorMode;
        var collate = cloudTask is not null ? cloudTask.Collate : row.EffectiveCollate;
        if (copies <= 1 || physicalPages <= 1)
        {
            // 多份对照仅在份数 > 1 且物理页数 > 1 时生效；否则强制按对照。
            collate = true;
        }

        var simplexPages = pagesPerSheet > 1
            ? ""
            : (cloudTask is not null ? (cloudTask.SimplexPages ?? "") : (row.SimplexPages ?? ""));
        var orderNumber = cloudTask is not null && !string.IsNullOrWhiteSpace(cloudTask.OrderNumber)
            ? cloudTask.OrderNumber
            : (!string.IsNullOrWhiteSpace(_activeTab.OrderNumber)
                ? _activeTab.OrderNumber
                : $"HN{DateTime.Now:yyyyMMdd}-L{DateTime.Now:HHmmssfff}{localIndex:D2}");
        var settings = ReadPrintConfigSettings();
        var duplexMode = !string.IsNullOrWhiteSpace(row.AgentDuplexMode)
            ? row.AgentDuplexMode.Trim()
            : (row.LandscapePages.Count > 0 && pages.All(p => row.LandscapePages.Contains(p))
                ? "short-edge"
                : Options.Binding);
        var first = !string.IsNullOrWhiteSpace(activeProfile?.First) ? activeProfile.First : Options.First;
        var reverseSecond = activeProfile is not null ? activeProfile.ReverseSecond : Options.ReverseSecond;
        var secondRotate180 = activeProfile is not null ? activeProfile.SecondRotate180 : PlanRequestBuilder.RotateSecondFor(Options);
        return new PrintSprintJob
        {
            SourcePath = row.Path,
            StagedPath = printablePath,
            DisplayName = row.Label,
            OrderNumber = orderNumber,
            CloudTaskId = cloudTask?.TaskId,
            CloudFileId = cloudTask is null ? null : (cloudTask.FileId ?? ""),
            OwnerName = cloudTask?.OwnerName ?? _activeTab.OwnerName,
            IsAdminPrint = cloudTask?.IsAdminPrint ?? _activeTab.IsAdminPrint,
            PageRange = pageRange ?? "",
            Pages = pages,
            Copies = Math.Max(1, copies),
            Mode = jobMode,
            First = first,
            ReverseSecond = reverseSecond,
            SecondRotate180 = secondRotate180,
            PrinterName = gate.PrinterName,
            Paper = settings.PaperSize,
            Orientation = "portrait",
            DuplexMode = duplexMode,
            Monochrome = !ColorModes.IsColor(colorMode), // 兼容旧字段：颜色真相以 ColorMode 为主
            ColorMode = colorMode,
            PagesPerSheet = pagesPerSheet,
            Collate = collate,
            SourcePageCount = pageCount,
            ChunkSides = settings.BigJobChunkSides,
            ChunkThreshold = settings.BigJobChunkThreshold,
            ChunkPauseMs = settings.BigJobChunkPauseMs,
            HealthGate = settings.PrinterHealthGate,
            BundleId = row.BundleId ?? "",
            SimplexPages = simplexPages,
            RetentionHours = cloudTask?.RetentionHours > 0 ? cloudTask.RetentionHours : null,
            MdEngine = EffectiveMdEngine(row, cloudTask),
            ScaleMode = settings.ScaleMode,
            ScalePercent = settings.ScalePercent,
            RenderDpi = row.AgentDpi > 0 ? row.AgentDpi : _globalDpi,
        };
    }

    /// <summary>逐文件解析单/双面路由：云端任务按云端字段+本机是否手动双面；本地行未指定强制覆盖时逐行按 EffectiveDuplex 路由。</summary>
    internal static PrintSequenceMode ResolveRowPrintMode(
        FileRow row,
        CloudPrintTask? cloudTask,
        PrintSequenceMode? modeOverride,
        bool manualDuplexPrinter)
    {
        if (cloudTask is not null)
        {
            return MapCloudDuplex(cloudTask.Duplex, manualDuplexPrinter);
        }

        if (modeOverride is { } forced)
        {
            return forced;
        }

        if (row.EffectiveDuplex != "on")
        {
            return PrintSequenceMode.Simplex;
        }

        return manualDuplexPrinter ? PrintSequenceMode.ManualDuplex : PrintSequenceMode.AutoDuplex;
    }

    /// <summary>兼容旧调用方读取全局打印缩放（转调 ReadPrintConfigSettings）。</summary>
    private (string Mode, double Percent) ReadGlobalPrintScale()
    {
        var settings = ReadPrintConfigSettings();
        return (settings.ScaleMode, settings.ScalePercent);
    }

    /// <summary>读取当前 print_config.json 的完整归一化设置（纸张/缩放/大作业分块/健康硬闸门/空白拆单阈值）。</summary>
    private PrintConfigSettings ReadPrintConfigSettings()
    {
        try
        {
            return PrintConfigSettings.Read(PrintConfigStore.Read(Path.Combine(SprintDataDirectory, "print_config.json")));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            PushLog("打印设置：读取配置失败，按安全默认处理：" + exception.Message);
            return new PrintConfigSettings
            {
                PaperSize = PrintConfigSettings.DefaultPaperSize,
                ScaleMode = PrintConfigSettings.ScaleFit,
                ScalePercent = PrintConfigSettings.ScalePercentDefault,
                BlankSplitAsk = true,
                BlankSplitThresholdManual = PrintConfigSettings.BlankThresholdManualDefault,
                BlankSplitThresholdAuto = PrintConfigSettings.BlankThresholdAutoDefault,
                BlankSplitMinBlanks = PrintConfigSettings.BlankSplitMinBlanksDefault,
                BigJobChunkSides = PrintConfigSettings.ChunkSidesDefault,
                BigJobChunkThreshold = PrintConfigSettings.ChunkThresholdDefault,
                BigJobChunkPauseMs = PrintConfigSettings.ChunkPauseDefault,
                PrinterHealthGate = true,
            };
        }
    }

    /// <summary>打印前文档转换：Word/Excel/WPS/Markdown/图片等经 Hn.Documents 统一管线转 PDF 后再送打印；云端任务禁用 COM。</summary>
    private async Task<string?> ConvertToPdfAsync(FileRow row, CloudPrintTask? cloudTask, int index, CancellationToken cancellationToken)
    {
        try
        {
            var directory = Path.Combine(SprintDataDirectory, "converted");
            Directory.CreateDirectory(directory);
            var stem = FileStaging.SafeBaseName(Path.GetFileNameWithoutExtension(row.Label));
            var output = Path.Combine(directory, $"{index:D3}_{Guid.NewGuid():N}_{stem}.pdf");
            var options = BuildConversionOptions(row, cloudTask);
            var result = ConversionDelegate is not null
                ? await ConversionDelegate(row, output, cloudTask, options, cancellationToken).ConfigureAwait(true)
                : await DocumentConversionService.ConvertFileAsync(row.StagedPath, output, options, cancellationToken: cancellationToken).ConfigureAwait(true);
            if (!result.Ok)
            {
                PushLog($"转换：{row.Label} 转 PDF 失败（{result.Code ?? "UNKNOWN"}）：{result.Error}");
                return null;
            }

            if (!string.IsNullOrWhiteSpace(result.Warning))
            {
                PushLog($"转换：{row.Label} 提示：{result.Warning}");
            }

            PushLog($"转换：{row.Label} 已转换 PDF（engine={result.Engine}, pages={result.PageCount}）");
            return result.OutputPath;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or NotSupportedException)
        {
            PushLog($"转换：{row.Label} 转换 PDF 异常：{exception.Message}");
            return null;
        }
    }

    /// <summary>读取本机 print_config.json 的默认任务参数（损坏/缺失回退完整默认值）。</summary>
    internal DefaultTaskOptions ReadDefaultTaskOptions()
    {
        try
        {
            return DefaultTaskOptions.Read(PrintConfigStore.Read(Path.Combine(SprintDataDirectory, "print_config.json")));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or System.Text.Json.JsonException)
        {
            return DefaultTaskOptions.Default;
        }
    }

    /// <summary>任务级 Markdown/Office 引擎：cloudTask/Row 非空值优先，否则本机 default_task_options（缺省 auto）。</summary>
    internal DocumentConversionOptions BuildConversionOptions(FileRow row, CloudPrintTask? cloudTask)
    {
        var defaults = ReadDefaultTaskOptions();
        return new DocumentConversionOptions
        {
            ImageOrientation = string.IsNullOrWhiteSpace(row.AgentImageOrientation) ? "auto": row.AgentImageOrientation,
            FromCloud = cloudTask is not null,
            AllowCloudCom = CloudTaskSourcePolicy.ComAllowed(cloudTask),
            MarkdownEngine = EffectiveMdEngine(row, cloudTask),
            OfficeEngine = row.AgentEngine ?? "",
            XlsxLayout = ParseXlsxLayout(row, defaults),
            PptLayout = ParsePptLayout(row, defaults),
            ConversionCacheDirectory = Path.Combine(SprintDataDirectory, "pdf_cache"),
        };
    }

    /// <summary>解析右侧「演示文稿版式」+ 全局默认合并后的生效版式（仅演示文稿；两处都没配置返回 null）。</summary>
    internal static PptLayoutOptions? ParsePptLayout(FileRow row, DefaultTaskOptions? defaults = null)
    {
        if (!row.IsPresentation) return null;
        var resolved = PptTaskOptions.Resolve(defaults, row.AgentPptOptionsJson);
        return resolved is null ? null : PptOptions.FromJson(resolved);
    }

    /// <summary>解析右侧「表格版式」保存的 JSON（空对象/非表格/null）；格式不合法按不套用版式处理。</summary>
    internal static XlsxLayoutOptions? ParseXlsxLayout(FileRow row) => ParseXlsxLayout(row, null);

    /// <summary>
    /// 表格版式：每文件 own 覆盖优先，未覆盖项用全局 default_task_options 补齐（H-10）；
    /// 仅当 own 存在或全局显式配置过表格版式时输出，避免给未配置任务强写版式。PPT 默认不参与本解析。
    /// </summary>
    internal static XlsxLayoutOptions? ParseXlsxLayout(FileRow row, DefaultTaskOptions? defaults)
    {
        if (!row.IsSpreadsheet) return null;
        JsonObject? own = null;
        var json = (row.AgentXlsxOptionsJson ?? "").Trim();
        if (json.Length > 0 && json != "{}")
        {
            try
            {
                own = JsonNode.Parse(json) as JsonObject;
                if (own is not null && own.Count == 0) own = null;
            }
            catch (Exception exception) when (exception is System.Text.Json.JsonException or InvalidOperationException or ArgumentException)
            {
                own = null;
            }
        }

        var globalCustomized = defaults is not null && HasNonDefaultXlsxDefaults(defaults);
        if (own is null && !globalCustomized) return null;

        var layout = new XlsxLayoutOptions();
        if (defaults is not null && globalCustomized)
        {
            layout = new XlsxLayoutOptions
            {
                PaperSize = defaults.Paper,
                Orientation = defaults.Orientation,
                Fit = defaults.Fit,
                PrintRange = defaults.PrintRange,
                CenterH = defaults.CenterH,
                Sheet = defaults.Worksheet,
            };
        }

        if (own is not null)
        {
            string S(string key, string fallback) =>
                own.TryGetPropertyValue(key, out var node) && node is JsonValue v && v.TryGetValue<string>(out var s)
                    ? s
                    : fallback;
            bool B(string key, bool fallback) =>
                own.TryGetPropertyValue(key, out var node) && node is JsonValue v && v.TryGetValue<bool>(out var b)
                    ? b
                    : fallback;
            layout = new XlsxLayoutOptions
            {
                PaperSize = S("paper_size", layout.PaperSize),
                Orientation = S("orientation", layout.Orientation),
                Fit = S("fit", layout.Fit),
                PrintRange = S("print_range", layout.PrintRange),
                CenterH = B("center_h", layout.CenterH),
                Header = S("header", layout.Header),
                Footer = S("footer", layout.Footer),
                Sheet = S("sheet", layout.Sheet),
            };
        }

        return layout;
    }

    private static bool HasNonDefaultXlsxDefaults(DefaultTaskOptions options)
    {
        var d = DefaultTaskOptions.Default;
        return options.Paper != d.Paper
            || options.Orientation != d.Orientation
            || options.Fit != d.Fit
            || options.PrintRange != d.PrintRange
            || options.CenterH != d.CenterH
            || options.CenterV != d.CenterV
            || options.Worksheet != d.Worksheet
            || options.Selection != d.Selection
            || options.MarginTopCm != d.MarginTopCm
            || options.MarginBottomCm != d.MarginBottomCm
            || options.MarginLeftCm != d.MarginLeftCm
            || options.MarginRightCm != d.MarginRightCm
            || options.HeaderCm != d.HeaderCm
            || options.FooterCm != d.FooterCm
            || options.Scale != d.Scale;
    }

    internal string EffectiveMdEngine(FileRow row, CloudPrintTask? cloudTask, string? taskOptionsMdEngine = null)
    {
        static string Normalize(string? raw) => (raw ?? "").Trim().ToLowerInvariant() is var e && e is "auto" or "wkhtmltopdf" or "browser" or "pandoc"? e : "";
        var own = Normalize(cloudTask?.MdEngine);
        if (own.Length == 0) own = Normalize(row.AgentMdEngine);
        if (own.Length > 0) return own;
        if (taskOptionsMdEngine is not null) return Normalize(taskOptionsMdEngine) is { Length: > 0 } configured ? configured : "auto";
        try
        {
            var doc = PrintConfigStore.Read(Path.Combine(SprintDataDirectory, "print_config.json"));
            return Normalize(DefaultTaskOptions.Read(doc).MdEngine) is { Length: > 0 } global ? global : "auto";
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException) { return "auto"; }
    }

    internal static PrintSequenceMode MapCloudDuplex(string? duplex, bool manualDuplexPrinter = false)
    {
        var text = (duplex ?? "").Trim().ToLowerInvariant();
        return text switch
        {
            "manual" or "manual-duplex" => PrintSequenceMode.ManualDuplex,
            "auto" or "auto-duplex" => manualDuplexPrinter ? PrintSequenceMode.ManualDuplex : PrintSequenceMode.AutoDuplex,
            "on" or "1" or "true" => manualDuplexPrinter ? PrintSequenceMode.ManualDuplex : PrintSequenceMode.AutoDuplex,
            _ => PrintSequenceMode.Simplex,
        };
    }

    private void OnLogsClick(object sender, RoutedEventArgs e)
    {
        var dialog = new LogsWindow(AppPaths.DataDirectory) { Owner = this };
        dialog.ShowDialog();
    }

    /// <summary>构造更新检查状态机：后台线程的结果统一切回 UI 线程（Dispatcher.Invoke），避免跨线程访问控件。</summary>
    private UpdateCheckViewModel CreateUpdateViewModel(string updatesRoot)
    {
        if (UpdateViewModelFactory is not null) return UpdateViewModelFactory();
        var version = BuildVersion.Current;
        var service = new UpdateService(UpdateManifestFetcher.CreateHttpClient(), updatesRoot, currentVersion: version, installDirectory: UpdateStager.DefaultInstallDirectory);
        UpdateCheckViewModel? created = null;
        service.DownloadProgress = (done, total) => created?.ReportProgress(done, total);
        created = new UpdateCheckViewModel(
            ct => service.CheckAsync(cancellationToken: ct),
            (manifest, ct) => service.PrepareAsync(manifest, cancellationToken: ct),
            service.WriteCommandForExplicitUserAction,
            version,
            UpdateStager.DefaultInstallDirectory,
            dispatch: action =>
            {
                if (Dispatcher.CheckAccess()) action();
                else Dispatcher.Invoke(action);
            });
        return created;
    }

    /// <summary>
    /// W5「检查更新…」：对齐 Python 版——菜单点击后立即检查：
    /// 已是最新 / 检查失败直接弹主题化结果框；只有发现新版本才打开「发现新版本」窗口，
    /// 下载和安装仍需操作员在窗口内显式点击。
    /// </summary>
    private async void OnUpdateClick(object sender, RoutedEventArgs e)
    {
        var updatesRoot = DefaultUpdatesRoot;
        var vm = CreateUpdateViewModel(updatesRoot);
        try
        {
            await vm.CheckAsync().ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            AppMessageBox.Show(this, "检查更新失败，请检查网络连接后重试\n\n" + exception.Message, "检查更新", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (vm.State == UpdateUiState.UpToDate)
        {
            AppMessageBox.Show(this, $"当前已是最新版本 v{vm.CurrentVersion}", "检查更新", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (vm.State == UpdateUiState.Failed)
        {
            var detail = (vm.Error ?? "").Trim();
            var message = detail.Length == 0
                ? "检查更新失败，请检查网络连接后重试"
                : detail.StartsWith("检查更新失败", StringComparison.Ordinal)
                    ? detail + "\n\n请检查网络连接后重试。"
                    : "检查更新失败，请检查网络连接后重试\n\n" + detail;
            AppMessageBox.Show(this, message, "检查更新", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (vm.State != UpdateUiState.Available)
        {
            return;
        }

        var launcher = UpdateCmdLauncher ?? ((cmd, root) => ControlledProcessLauncher.TryStartUpdateCommand(cmd, root));
        var currentExe = Environment.ProcessPath is { Length: > 0 } procPath && File.Exists(procPath)
            ? procPath
            : Path.Combine(AppContext.BaseDirectory, "Hn.Desktop.exe");
        var dialog = new Settings.UpdateWindow(vm, cmd => launcher(cmd, updatesRoot), currentExe) { Owner = this };
        if (dialog.ShowDialog() == true)
        {
            DispatchLog("更新：操作员已显式确认安装，update.cmd 已启动；主窗口安全退出。");
            _allowClose = true;
            Close();
            Application.Current?.Shutdown();
        }
    }

    private List<FileRow> CollectLocalPublisherRows()
    {
        var picked = SelectedRows().Where(row => !_rowCloudTasks.ContainsKey(row)).ToList();
        return picked.Count > 0 ? picked : Files.Where(row => !_rowCloudTasks.ContainsKey(row)).ToList();
    }

    private void OnPublisherSubmitClick(object sender, RoutedEventArgs e)
    {
        var dialog = new PublisherSubmitWindow(SprintDataDirectory, CollectLocalPublisherRows(), Options.Clone(), initialPage: 0) { Owner = this };
        dialog.ShowDialog();
    }

    private void OnCloudFontsClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var document = PrintConfigStore.Read(AppPaths.PrintConfigPath);
            var options = CloudClientOptions.FromConfig(document.Root, AppPaths.DataDirectory);
            var dialog = new Hn.Desktop.Fonts.CloudFontsWindow(options, AppPaths.DataDirectory) { Owner = this };
            dialog.ShowDialog();
        }
        catch (Exception exception) when (exception is InvalidDataException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            PushLog("云端字体库：读取配置失败（原文件已保留）：" + exception.Message);
            AppMessageBox.Show(this, "读取云端配置失败（原文件已保留）：" + exception.Message, "云端字体库", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OnDefaultTaskOptionsClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var dialog = new DefaultTaskOptionsWindow(AppPaths.PrintConfigPath) { Owner = this };
            if (dialog.ShowDialog() == true)
            {
                if (dialog.SavedAny)
                {
                    PushLog($"默认任务参数：已保存 {dialog.WrittenKeys.Count} 项；旧配置已备份");
                    StatusBlock.Text = "默认任务参数已保存。";
                }
                else
                {
                    PushLog("默认任务参数：未改动任何项，未写盘。");
                    StatusBlock.Text = "默认任务参数未改动，未写盘。";
                }
            }
            else
            {
                PushLog("默认任务参数：已取消，未写盘。");
            }
        }
        catch (Exception exception) when (exception is InvalidDataException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            PushLog("默认任务参数：读取配置失败（原文件已保留）：" + exception.Message);
            AppMessageBox.Show(this, "读取默认任务参数失败（原文件已保留）：" + exception.Message, "默认任务参数", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OnPrinterProfilesClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var dialog = new PrinterProfilesWindow(AppPaths.PrintConfigPath) { Owner = this };
            if (dialog.ShowDialog() == true)
            {
                if (dialog.SavedAny)
                {
                    PushLog($"打印队列档案：已保存 {dialog.WrittenKeys.Count} 项（{dialog.CurrentQueue}）；旧配置已备份");
                    StatusBlock.Text = "打印队列档案已保存。";
                }
                else
                {
                    PushLog("打印队列档案：未改动任何项，未写盘。");
                    StatusBlock.Text = "打印队列档案未改动，未写盘。";
                }
            }
            else
            {
                PushLog("打印队列档案：已取消，未写盘。");
            }
        }
        catch (Exception exception) when (exception is InvalidDataException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            PushLog("打印队列档案：读取配置失败（原文件已保留）：" + exception.Message);
            AppMessageBox.Show(this, "读取打印队列档案失败（原文件已保留）：" + exception.Message, "双面能力与速度标定", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    /// <summary>启动时加载主题与窗口状态：损坏文件保留原样并记日志，不静默覆盖。</summary>
    private void LoadUiPreferences()
    {
        try
        {
            _themeMode = UiPreferences.LoadThemeMode(AppPaths.DataDirectory);
            ThemeManager.ApplyMode(Application.Current, _themeMode);
        }
        catch (Exception exception) when (exception is InvalidDataException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            _themeMode = ThemeSettingsStore.ModeSystem;
            ThemeManager.ApplyDark(Application.Current, false);
            PushLog("主题设置读取失败（原文件保留，未覆盖）：" + exception.Message);
        }

        UpdateThemeMenuChecks();

        try
        {
            var placement = UiPreferences.LoadWindowPlacement(SprintDataDirectory);
            if (placement is not null)
            {
                var screenLeft = SystemParameters.VirtualScreenLeft;
                var screenTop = SystemParameters.VirtualScreenTop;
                var screenWidth = SystemParameters.VirtualScreenWidth;
                var screenHeight = SystemParameters.VirtualScreenHeight;
                // 完全离屏的旧记录（如诊断/测试留下的 -20000,-20000）不夹到左上角，直接忽略并保持 XAML 默认 CenterScreen。
                if (UiPreferences.PlacementIntersectsScreen(placement, screenLeft, screenTop, screenWidth, screenHeight))
                {
                    var clamped = UiPreferences.ClampToVirtualScreen(placement, screenLeft, screenTop, screenWidth, screenHeight);
                    WindowStartupLocation = WindowStartupLocation.Manual;
                    Left = clamped.Left;
                    Top = clamped.Top;
                    Width = clamped.Width;
                    Height = clamped.Height;
                    if (clamped.Maximized)
                    {
                        WindowState = WindowState.Maximized;
                    }
                }
            }
        }
        catch (Exception exception) when (exception is InvalidDataException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // 损坏时不覆盖原文件，也不在退出时回写（保留现场供排查）。
            _windowStateCorrupt = true;
            PushLog("窗口状态读取失败（原文件保留，不再覆盖）：" + exception.Message);
        }
    }

    private void UpdateThemeMenuChecks()
    {
        ThemeSystemMenuItem.IsChecked = _themeMode == ThemeSettingsStore.ModeSystem;
        ThemeLightMenuItem.IsChecked = _themeMode == ThemeSettingsStore.ModeLight;
        ThemeDarkMenuItem.IsChecked = _themeMode == ThemeSettingsStore.ModeDark;
    }

    private void SelectThemeMode(string mode)
    {
        _themeMode = mode;
        var systemDark = mode == ThemeSettingsStore.ModeSystem ? ThemeManager.ResolveSystemDark() : (bool?)null;
        var dark = ThemeManager.ApplyMode(Application.Current, mode, systemDark);
        UpdateThemeMenuChecks();

        var saved = true;
        try
        {
            UiPreferences.SaveThemeMode(AppPaths.DataDirectory, mode);
        }
        catch (Exception exception) when (exception is InvalidDataException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            saved = false;
            PushLog("主题设置写入失败（原文件保留）：" + exception.Message);
        }

        var label = mode switch
        {
            ThemeSettingsStore.ModeLight => "浅色",
            ThemeSettingsStore.ModeDark => "深色",
            _ => "跟随系统",
        };
        PushLog($"主题：{label}（当前{(dark ? "深色": "浅色")}；{(saved ? "已保存到 theme_settings.json": "未保存")}）");
    }

    private void OnClearListClick(object sender, RoutedEventArgs e)
    {
        if (_activeTab.IsFrozen)
        {
            StatusBlock.Text = "当前标签页已冻结（只读），不能清空文件。";
            return;
        }
        if (_undoClearFiles is not null && DateTime.UtcNow <= _undoClearDeadline && _undoClearTab is not null)
        {
            var tab = _undoClearTab;
            var restored = _undoClearFiles;
            _undoClearFiles = null;
            _undoClearTab = null;
            SetClearButtonVisual(undoState: false);
            if (_tabs.Contains(tab))
            {
                ActivateTab(tab);
                foreach (var row in restored)
                {
                    if (!tab.Files.Contains(row)) tab.Files.Add(row);
                }
            }

            StatusBlock.Text = $"已撤销清空（恢复 {restored.Count} 个文件）。";
            PushLog($"撤销清空：恢复 {restored.Count} 个文件。");
            return;
        }

        if (Files.Count == 0)
        {
            PushLog("清空列表：列表已为空。");
            return;
        }

        var count = Files.Count;
        _undoClearFiles = Files.ToList();
        _undoClearTab = _activeTab;
        _undoClearDeadline = DateTime.UtcNow.AddSeconds(5);
        SetClearButtonVisual(undoState: true, "5s");
        _undoTimer ??= CreateUndoTimer();
        _undoTimer.Start();
        foreach (var row in _undoClearFiles) _rowCloudTasks.Remove(row);
        Files.Clear();
        ClearPreview("列表已清空：请重新添加文件并预演。");
        StatusBlock.Text = "已清空当前标签页文件（5 秒内可撤销）。";
        PushLog($"清空列表：移除 {count} 个文件。");
    }

    private void OnExitClick(object sender, RoutedEventArgs e)
    {
        _allowClose = true;
        Close();
    }

    private void OnAboutClick(object sender, RoutedEventArgs e)
    {
        var dialog = new AboutDialog { Owner = this };
        dialog.ShowDialog();
    }

    private void OnCopiesMinusClick(object sender, RoutedEventArgs e) => AdjustSelectedCopies(-1);

    private void OnCopiesPlusClick(object sender, RoutedEventArgs e) => AdjustSelectedCopies(1);

    private void AdjustSelectedCopies(int delta)
    {
        if (_activeTab.IsFrozen)
        {
            StatusBlock.Text = "当前标签页已锁定，份数不能改。";
            PushLog("当前标签页已锁定，份数不能改（要改请右键「添加到新标签页」）");
            return;
        }
        var rows = FileList.SelectedItems.Cast<FileRow>().ToList();
        if (rows.Count == 0 && FileList.SelectedItem is FileRow single) rows.Add(single);
        if (rows.Count == 0)
        {
            StatusBlock.Text = "请先在文件表格里选中要改份数的行。";
            return;
        }

        foreach (var row in rows)
        {
            var current = int.TryParse(row.CopiesText.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
                ? value
                : FileRow.MinCopies;
            var next = Math.Clamp(current + delta, FileRow.MinCopies, FileRow.MaxCopies);
            row.CopiesText = next.ToString(CultureInfo.InvariantCulture);
        }

        RefreshTotals();
        // 份数变化会改变「多份对照」可用性（仅份数 > 1 且物理页数 > 1 可启用）。
        UpdateRowDependentControls();
        SaveWorkspaceState();
    }

    /// <summary>统一切换按钮内单色矢量图标 + 文案（图标来自 Themes/Icons.xaml，颜色随主题资源变化）。</summary>
    internal void SetButtonGlyph(
        System.Windows.Shapes.Path icon,
        TextBlock text,
        string iconKey,
        string label,
        string? strokeResourceKey = null)
    {
        if (icon.Data is null || !Equals(icon.Tag, iconKey))
        {
            icon.Data = (Geometry)FindResource(iconKey);
            icon.Tag = iconKey;
        }
        if (!string.Equals(text.Text, label, StringComparison.Ordinal)) text.Text = label;
        if (strokeResourceKey is null)
        {
            icon.ClearValue(System.Windows.Shapes.Shape.StrokeProperty);
        }
        else
        {
            icon.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, strokeResourceKey);
        }
    }

    internal void SetClearButtonVisual(bool undoState, string? countdown = null)
    {
        if (undoState)
        {
            SetButtonGlyph(ClearButtonIcon, ClearButtonText, "IconUndo",
                countdown is null ? "撤销清空" : $"撤销清空（{countdown}）", "IconWarningBrush");
        }
        else
        {
            SetButtonGlyph(ClearButtonIcon, ClearButtonText, "IconClear", "清空列表");
        }
    }

    private void UpdateFileCount()
    {
        RefreshTotals();
    }

    private void RefreshAgentApiMenuItem()
    {
        if (AgentApiMenuItem is null) return;
        var server = _agentApiServer;
        var running = server is not null;
        var port = 0;
        if (running && Uri.TryCreate(server!.BaseUrl, UriKind.Absolute, out var uri)) port = uri.Port;
        AgentApiMenuItem.IsChecked = running;
        AgentApiMenuItem.Header = running && port > 0
            ? $"智能助手接口（运行中 · 端口 {port}）"
            : "智能助手接口";
    }

    private async void OnAgentApiMenuToggle(object sender, RoutedEventArgs e)
    {
        if (AgentApiMenuItem is null) return;
        var enable = AgentApiMenuItem.IsChecked;
        if (enable)
        {
            AgentApiEnabled = true;
            try
            {
                await EnsureAgentApiAsync().ConfigureAwait(true);
                if (_agentApiServer is null)
                {
                    AgentApiEnabled = false;
                    DispatchLog("智能助手接口启动失败，已在本次运行内关闭");
                }
                else
                {
                    DispatchLog("已启用智能助手接口（本机回环，需令牌）");
                }
            }
            catch (Exception exception)
            {
                AgentApiEnabled = false;
                DispatchLog($"智能助手接口启动失败：{exception.Message}");
            }
        }
        else
        {
            AgentApiEnabled = false;
            var wasRunning = _agentApiServer is not null;
            DisposeAgentApi();
            if (wasRunning) DispatchLog("已关闭智能助手接口");
        }
        RefreshAgentApiMenuItem();
    }

    private void OnFlipSimulatorClick(object sender, RoutedEventArgs e)
    {
        var simulator = new Interaction.FlipSimulatorWindow { Owner = this };
        simulator.ShowDialog();
        PushLog("翻纸窗预演：状态机演示结束（未送纸、未调打印机）。");
    }

    private void OnStackWindowClick(object sender, RoutedEventArgs e)
    {
        ShowOrFocusStackWindow();
    }

    private void ShowOrFocusStackWindow()
    {
        if (_stackWindow is not null)
        {
            if (_stackWindow.WindowState == WindowState.Minimized) _stackWindow.WindowState = WindowState.Normal;
            _stackWindow.Activate();
            _ = _stackWindow.RefreshStackAsync();
            return;
        }

        if (_stackCoordinator is null)
        {
            var sink = PrintSinkFactory?.Invoke() ?? _defaultPrintSink;
            _stackCoordinator = new DuplexStackCoordinator(
                SprintDataDirectory,
                sink,
                backendFactory: PrintBackendFactory,
                thumbnailFactory: PrintThumbnailFactory);
            _stackCoordinator.Resume();
        }

        var stackConfigPath = Path.Combine(SprintDataDirectory, "print_config.json");
        var stackWindow = new Interaction.StackWindow(
            _stackCoordinator,
            CreateSelectedPrinterGate,
            PushLog,
            stackConfigPath,
            async gate => await ResumePrintQueueAsync(gate).ConfigureAwait(true)) { Owner = this };
        _stackWindow = stackWindow;
        stackWindow.Closed += (_, _) =>
        {
            if (ReferenceEquals(_stackWindow, stackWindow)) _stackWindow = null;
            PushLog("攒批窗已关闭（纸叠清单保留：第 2 趟仍只由操作员显式点击；崩溃/重启后可点「读取续打」）。");
            SyncStackListButton();
        };
        stackWindow.Show();
        PushLog("攒批窗已打开（非模态常驻；可同时操作主窗口与打印列表）。");
    }

    /// <summary>向正在等待翻纸的活动纸叠追加当前标签页的新订单（仅打印新增单的第 1 趟）。</summary>
    internal async Task<DuplexStackSnapshot> AppendStackBatchAsync(PrintSafetyGate gate, CancellationToken cancellationToken = default)
    {
        if (_stackCoordinator is null || _stackCoordinator.Phase != StackRunPhase.AwaitingFlip)
        {
            return await RunStackBatchAsync(gate, cancellationToken).ConfigureAwait(true);
        }

        var jobs = await BuildPrintJobsAsync(gate, modeOverride: null, cancellationToken).ConfigureAwait(true);
        if (jobs.Count == 0)
        {
            var none = new DuplexStackSnapshot(StackRunPhase.Failed, _stackCoordinator.Stack?.BatchId ?? "", 0, 0, 0, 0, 0, false, false, true, "文件列表没有可追加入叠的 PDF", "没有可攒批任务");
            LastStackSnapshot = none;
            return none;
        }

        var snapshot = await _stackCoordinator.AppendBatchAsync(jobs, gate, cancellationToken).ConfigureAwait(true);
        LastStackSnapshot = snapshot;
        SyncStackListButton();
        return snapshot;
    }

    /// <summary>攒批入口/第 2 趟统一使用顶栏已选打印队列的真实 WinGdi 闸门（无队列时回退 RecordOnly 仅供无头流程）。</summary>
    private PrintSafetyGate CreateSelectedPrinterGate()
    {
        var printer = SelectedPrinterName();
        return string.IsNullOrWhiteSpace(printer)
            ? new PrintSafetyGate(PrintExecutionBackend.RecordOnly, false, "")
            : new PrintSafetyGate(PrintExecutionBackend.WinGdi, PhysicalPrintConfirmed: true, PrinterName: printer);
    }

    /// <summary>主窗口整叠攒批入口（菜单与无头 E2E 共用）：Jobs 来自当前列表，使用同一套 RecordOnly/WinGdi 闸门与云端 sink。</summary>
    internal async Task<DuplexStackSnapshot> RunStackBatchAsync(PrintSafetyGate gate, CancellationToken cancellationToken = default)
    {
        if (_stackCoordinator is not null && _stackCoordinator.Phase is StackRunPhase.AwaitingFlip or StackRunPhase.Running or StackRunPhase.AwaitingPickup or StackRunPhase.Tainted)
        {
            var active = _stackCoordinator.CurrentSnapshot;
            var busy = active with { Phase = StackRunPhase.Busy, Error = "已有活动纸叠（出纸槽独占），不自动开启第二叠。", LockHeld = true };
            LastStackSnapshot = busy;
            return busy;
        }

        var jobs = await BuildPrintJobsAsync(gate, PrintSequenceMode.ManualDuplex, cancellationToken).ConfigureAwait(true);
        if (jobs.Count == 0)
        {
            var none = new DuplexStackSnapshot(StackRunPhase.Failed, "", 0, 0, 0, 0, 0, false, false, false, "文件列表没有可入叠的 PDF", "没有可攒批任务");
            LastStackSnapshot = none;
            return none;
        }

        var previous = _stackCoordinator;
        _stackCoordinator = null;
        previous?.Dispose();
        var sink = PrintSinkFactory?.Invoke() ?? _defaultPrintSink;
        var coordinator = new DuplexStackCoordinator(
            SprintDataDirectory,
            sink,
            backendFactory: PrintBackendFactory,
            thumbnailFactory: PrintThumbnailFactory);
        var snapshot = await coordinator.StartBatchAsync(jobs, gate, cancellationToken).ConfigureAwait(true);
        if (snapshot.Phase is StackRunPhase.AwaitingFlip)
        {
            _stackCoordinator = coordinator;
        }
        else
        {
            coordinator.Dispose();
            PushLog("攒批入叠失败：" + snapshot.Error);
        }

        LastStackSnapshot = snapshot;
        SyncStackListButton();
        return snapshot;
    }

    /// <summary>仅显式调用：整叠第 2 趟；不提供任何定时自动触发的路径。</summary>
    internal async Task<DuplexStackSnapshot> ContinueStackPass2Async(PrintSafetyGate gate, CancellationToken cancellationToken = default)
    {
        if (_stackCoordinator is null)
        {
            var none = new DuplexStackSnapshot(StackRunPhase.Failed, "", 0, 0, 0, 0, 0, false, false, false, "当前没有活动纸叠", "没有活动纸叠");
            LastStackSnapshot = none;
            return none;
        }

        var snapshot = await _stackCoordinator.ContinuePass2Async(gate, cancellationToken).ConfigureAwait(true);
        LastStackSnapshot = snapshot;
        PushLog($"攒批第 2 趟（显式）：phase={snapshot.Phase} 面数={snapshot.LastPass2Sides}" + (snapshot.Error is null ? "": " error=" + snapshot.Error));
        SyncStackListButton();
        return snapshot;
    }

    /// <summary>操作员确认已取走整叠后：Reconcile + 清空清单 + 释放锁；此时才对云端任务报 print_success。</summary>
    internal async Task<DuplexStackSnapshot> CollectStackAndReconcileAsync(CancellationToken cancellationToken = default)
    {
        if (_stackCoordinator is null)
        {
            var none = new DuplexStackSnapshot(StackRunPhase.Failed, "", 0, 0, 0, 0, 0, false, false, false, "当前没有活动纸叠", "没有活动纸叠");
            LastStackSnapshot = none;
            return none;
        }

        var snapshot = await _stackCoordinator.CollectAndReconcileAsync(cancellationToken).ConfigureAwait(true);
        LastStackSnapshot = snapshot;
        DispatchLog($"攒批取走对账：phase={snapshot.Phase} {snapshot.Message}" + (snapshot.Error is null ? "": " error=" + snapshot.Error));
        if (snapshot.Phase == StackRunPhase.Completed)
        {
            _stackCoordinator.Dispose();
            _stackCoordinator = null;
        }
        await Dispatcher.InvokeAsync(SyncStackListButton);
        return snapshot;
    }

    private void OnBatchDuplexChanged(object sender, RoutedEventArgs e)
    {
        if (sender is CheckBox checkBox)
        {
            Options.BatchDuplex = checkBox.IsChecked != false;
        }
    }

    private void OnBatchCopiesChanged(object sender, TextChangedEventArgs e)
    {
        if (sender is not TextBox box)
        {
            return;
        }

        var valid = int.TryParse(box.Text.Trim(), out var copies) && copies is >= 1 and <= 1000;
        Options.CopiesInputValid = valid;
        if (valid)
        {
            Options.Copies = copies;
        }
    }

    private void OnFirstOddChecked(object sender, RoutedEventArgs e) => Options.First = BatchOptions.FirstOdd;

    private void OnFirstEvenChecked(object sender, RoutedEventArgs e) => Options.First = BatchOptions.FirstEven;

    private void OnBindingLongChecked(object sender, RoutedEventArgs e) => Options.Binding = BatchOptions.BindLongEdge;

    private void OnBindingShortChecked(object sender, RoutedEventArgs e) => Options.Binding = BatchOptions.BindShortEdge;

    // ============================================================
    // 释放（--selftest 无头路径也复用）
    // ============================================================

    private void ApplyHairlineBorders(double pixelsPerDip)
    {
        if (!(pixelsPerDip > 0)) pixelsPerDip = 1.0;
        var res = Application.Current?.Resources;
        if (res is null) return;
        // 高分屏（如 150% DPI）下 BorderThickness="1" 会被 UseLayoutRounding 取整为 2 物理像素；
        // 按 1 / PixelsPerDip 刷新 token，让全部边框保持锐利的 1 物理像素（对齐 Qt/Python）。
        var px = 1.0 / pixelsPerDip;
        res["HairlineThickness"] = px;
        res["HairlineBorder"] = new Thickness(px);
        res["HairlineBottomBorder"] = new Thickness(0, 0, 0, px);
        res["HairlineTopBorder"] = new Thickness(0, px, 0, 0);
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        ApplyHairlineBorders(newDpi.PixelsPerDip);
    }

    private void OnMainWindowLoaded(object sender, RoutedEventArgs e)
    {
        ApplyHairlineBorders(System.Windows.Media.VisualTreeHelper.GetDpi(this).PixelsPerDip);
        RefreshAgentApiMenuItem();
        if (SuppressLoadedSideEffects) return;
        TryEnsureTray();
        if (!_preferencesLoaded) return;
        // 首帧渲染完成后（ContextIdle 优先级低于 Render）再启动助手/云端接入：它们进入时同步读配置、
        // 建运行时与监听，放在 Loaded 里会卡住首帧，让窗口以白屏/空白状态停留更久（启动闪白诱因）。
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.ContextIdle, new Action(() =>
        {
            if (SuppressLoadedSideEffects) return;
            if (AgentApiEnabled) _ = EnsureAgentApiAsync();
            if (!IsHeadlessInvocation()) _ = AutoStartCloudRuntimeAsync();
        }));
    }

    /// <summary>静默启动（print_config.json silent_start=true）：创建托盘后隐藏主窗口，仅托盘待命。</summary>
    internal void EnterSilentTrayMode()
    {
        if (SuppressLoadedSideEffects) return;
        TryEnsureTray();
        if (_tray is not null)
        {
            Hide();
        }
    }

    /// <summary>
    /// 主窗口安全启动 W6 AgentApiServer：只绑 127.0.0.1 + Host 校验 + 随机 X-Agent-Token；agent_api.json 落在数据目录
    /// （SprintDataDirectory；无头/诊断不加载偏好，不启动，也不触碰真实 %APPDATA% 状态文件）。
    /// 默认 AgentOpsService 只执行 RecordOnly 账本（tabs.print 仍强制 confirm 并冻结，不向实体打印队列提交）。
    /// </summary>
    internal async Task EnsureAgentApiAsync()
    {
        if (_agentApiServer is not null || !AgentApiEnabled) return;
        var stateFile = AgentApiStateFile ?? Path.Combine(SprintDataDirectory, "agent_api.json");
        var token = AgentApiServer.GenerateToken();
        try
        {
            if (File.Exists(stateFile) && JsonNode.Parse(File.ReadAllText(stateFile)) is JsonObject saved
                && saved["token"] is JsonValue tv && tv.TryGetValue<string>(out var existing) && existing.Length >= 32) token = existing;
            else
            {
                var directory = Path.GetDirectoryName(stateFile);
                if (!string.IsNullOrWhiteSpace(directory)) Directory.CreateDirectory(directory);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) { }
        var baseOptions = AgentOpsOptionsFactory?.Invoke() ?? new AgentOpsOptions
        {
            AppVersion = BuildVersion.Current,
            ConfigPath = Path.Combine(SprintDataDirectory, "print_config.json"),
            Log = DispatchLog,
            MemberCount = 1,
        };
        var opsOptions = baseOptions with
        {
            ReadHostJobs = ReadAgentHostJobs,
            ApplyHostJobsAsync = ApplyAgentHostJobsAsync,
            ReadHostStatus = ReadAgentHostStatus,
            PrintHostAsync = PrintAgentHostAsync,
            InspectPageAsync = InspectAgentPageAsync,
            CloudOrdersAsync = baseOptions.CloudOrdersAsync ?? AgentCloudOrdersAsync,
            CloudOrderOwnerAsync = baseOptions.CloudOrderOwnerAsync ?? AgentCloudOrderOwnerAsync,
            OnChanged = baseOptions.OnChanged ?? (tab => Dispatcher.BeginInvoke(() =>
            {
                try { StatusBlock.Text = $"智能助手已同步标签页 {tab}（RecordOnly；共 {Files.Count} 个本地文件）"; }
                catch (InvalidOperationException) { }
            })),
        };
        _agentOpsService = new AgentOpsService(opsOptions);
        _agentApiServer = await AgentApiServer.StartAsync(new AgentApiOptions
        {
            Token = token,
            StateFile = stateFile,
            Host = "127.0.0.1",
            Port = 0,
            App = "HN 打印工具",
            AppVersion = opsOptions.AppVersion,
        }, _agentOpsService.Handlers()).ConfigureAwait(true);
        DispatchLog($"智能助手控制口已启动：{_agentApiServer.BaseUrl}（仅本机回环，令牌不写日志）");
        RefreshAgentApiMenuItem();
    }

    private static JsonObject ParseAgentXlsx(string json)
    {
        try { return JsonNode.Parse(string.IsNullOrWhiteSpace(json) ? "{}": json) as JsonObject ?? new JsonObject(); }
        catch (System.Text.Json.JsonException) { return new JsonObject(); }
    }

    internal IReadOnlyList<AgentHostJob>? ReadAgentHostJobs(string tab)
    {
        if (_agentMirroredTab is not null && _agentMirroredTab != tab) return null;
        IReadOnlyList<AgentHostJob> Read() => Files.Select(row =>
        {
            var pages = row.PageCount;
            return new AgentHostJob
            {
                Path = row.Path, Name = row.Label,
                Copies = row.Copies ?? 1,
                Duplex = row.AgentDuplex, DuplexMode = row.AgentDuplexMode,
                PageRange = row.PageRange,
                PageCount = pages ?? 0,
                PagesKnown = pages is > 0 && !row.HasInspectError,
                LandscapePages = row.LandscapePages.ToList(),
                InspectErrorCode = row.InspectErrorCode, InspectErrorMessage = row.InspectErrorMessage,
                SimplexEnabled = row.SimplexPages.Length > 0,
                SimplexPages = row.SimplexPages,
                ColorMode = row.EffectiveColorMode,
                Collate = row.EffectiveCollate,
                PagesPerSheet = row.EffectivePagesPerSheet,
                Remark = row.AgentRemark, Engine = row.AgentEngine, Dpi = row.AgentDpi,
                ImageOrientation = row.AgentImageOrientation,
                MdEngine = row.AgentMdEngine,
                XlsxOptions = ParseAgentXlsx(row.AgentXlsxOptionsJson),
                PptOptions = PptTaskOptions.NormalizeOverrideJson(row.AgentPptOptionsJson),
            };
        }).ToList();
        return Dispatcher.CheckAccess() ? Read() : Dispatcher.Invoke(Read);
    }

    private AgentHostStatus ReadAgentHostStatus()
    {
        AgentHostStatus Read()
        {
            if (_cloudRuntime is null)
            {
                try
                {
                    var opts = CloudClientOptions.FromConfig(PrintConfigStore.Read(Path.Combine(SprintDataDirectory, "print_config.json")).Root, SprintDataDirectory);
                    return new AgentHostStatus { Busy = _agentPrintingTab.Length > 0, PrintingTab = _agentPrintingTab, CloudEnabled = opts.IsConfigured, CloudConnected = false, MemberCount = 1 };
                }
                catch (Exception exception) when (exception is IOException or InvalidDataException or ArgumentException) { }
            }
            return new AgentHostStatus { Busy = _agentPrintingTab.Length > 0, PrintingTab = _agentPrintingTab, CloudEnabled = _cloudRuntime is not null, CloudConnected = _cloudRuntime is not null, MemberCount = 1 };
        }
        return Dispatcher.CheckAccess() ? Read() : Dispatcher.Invoke(Read);
    }

    private async Task<AgentPageInfo> InspectAgentPageAsync(string path, CancellationToken cancellationToken)
    {
        var result = await _agentPdfInspect.InspectAsync(new[] { path }, PdfInspectOptions.Default, cancellationToken).ConfigureAwait(false);
        var entry = result.Items.FirstOrDefault();
        if (entry is null) return new AgentPageInfo(null, Array.Empty<int>(), "ERROR", "无解析结果");
        if (entry.Error is { } error) return new AgentPageInfo(null, Array.Empty<int>(), error.Code, error.Message);
        return new AgentPageInfo(entry.Pages, entry.LandscapePages);
    }

    private async Task ApplyAgentHostJobsAsync(string tab, IReadOnlyList<AgentHostJob> jobs, CancellationToken cancellationToken)
    {
        var operation = Dispatcher.InvokeAsync(async () => await ApplyAgentHostJobsOnUiAsync(tab, jobs, cancellationToken).ConfigureAwait(true));
        await (await operation.Task.ConfigureAwait(false)).ConfigureAwait(false);
    }

    internal async Task ApplyAgentHostJobsOnUiAsync(string tab, IReadOnlyList<AgentHostJob> jobs, CancellationToken cancellationToken)
    {
        var wanted = jobs.Select(j => j.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        for (var i = Files.Count - 1; i >= 0; i--)
        {
            if (wanted.Contains(Files[i].Path)) continue;
            _rowCloudTasks.Remove(Files[i]); Files.RemoveAt(i);
        }
        var fresh = new List<FileRow>();
        foreach (var job in jobs)
        {
            var row = Files.FirstOrDefault(r => string.Equals(r.Path, job.Path, StringComparison.OrdinalIgnoreCase));
            if (row is null)
            {
                var staged = SprintStaging.StageFile(job.Path);
                row = new FileRow(job.Path, staged);
                Files.Add(row); fresh.Add(row);
            }
            var previousEngine = row.AgentEngine;
            var previousPptJson = row.AgentPptOptionsJson;
            row.CopiesText = Math.Max(1, job.Copies).ToString(System.Globalization.CultureInfo.InvariantCulture);
            row.PageRange = job.PageRange;
            row.SimplexPages = job.SimplexEnabled ? job.SimplexPages : "";
            row.PagesPerSheet = row.NupApplies ? NupLayout.NormalizePagesPerSheet(job.PagesPerSheet) : 1;
            row.Collate = job.Collate;
            row.ColorMode = ColorModes.Normalize(job.ColorMode);
            row.AgentDuplex = job.Duplex; row.AgentDuplexMode = job.DuplexMode; row.AgentRemark = job.Remark;
            row.AgentEngine = job.Engine ?? ""; row.AgentDpi = job.Dpi; row.AgentImageOrientation = job.ImageOrientation;
            row.AgentMdEngine = job.MdEngine ?? "";
            row.AgentXlsxOptionsJson = job.XlsxOptions.ToJsonString();
            var nextPptJson = job.PptOptions is null || job.PptOptions.Count == 0
                ? "{}"
                : PptTaskOptions.NormalizeOverrideJson(job.PptOptions).ToJsonString();
            if (row.IsPresentation
                && (!string.Equals(previousPptJson, nextPptJson, StringComparison.Ordinal)
                    || !string.Equals(previousEngine ?? "", job.Engine ?? "", StringComparison.OrdinalIgnoreCase)
                    || row.PptPendingReconvert))
            {
                _convertedPreview.Remove(row);
            }
            row.AgentPptOptionsJson = nextPptJson;
            if (row.IsPresentation) InitializePptRowState(row);
            if (job.PagesKnown && job.PageCount > 0) row.ApplyInspect(job.PageCount, job.LandscapePages);
            else if (!string.IsNullOrEmpty(job.InspectErrorCode)) row.ApplyInspectError(job.InspectErrorCode, job.InspectErrorMessage);
        }
        for (var target = 0; target < jobs.Count; target++)
        {
            var current = Files.ToList().FindIndex(r => string.Equals(r.Path, jobs[target].Path, StringComparison.OrdinalIgnoreCase));
            if (current >= 0 && current != target) Files.Move(current, target);
        }
        if (fresh.Count > 0) await CheckMissingPdfFontsAsync(fresh).ConfigureAwait(true);
        _agentMirroredTab = tab;
        ClearPreview("列表已由智能助手同步：请重新预演。");
    }

    private async Task<bool> PrintAgentHostAsync(string tab, IReadOnlyList<AgentHostJob> jobs, CancellationToken cancellationToken)
    {
        var operation = Dispatcher.InvokeAsync(async () =>
        {
            await ApplyAgentHostJobsOnUiAsync(tab, jobs, cancellationToken).ConfigureAwait(true);
            _agentPrintingTab = tab;
            try
            {
                var snapshot = await RunPrintSprintAsync(new PrintSafetyGate(), modeOverride: null, cancellationToken, interactive: false).ConfigureAwait(true);
                return snapshot.Phase != PrintJobPhase.Failed;
            }
            finally { _agentPrintingTab = ""; }
        });
        return await (await operation.Task.ConfigureAwait(false)).ConfigureAwait(false);
    }

    private async Task<JsonObject?> AgentCloudOrdersAsync(JsonObject query)
    {
        var configPath = Path.Combine(SprintDataDirectory, "print_config.json");
        var options = CloudClientOptions.FromConfig(PrintConfigStore.Read(configPath).Root, SprintDataDirectory);
        if (!options.IsConfigured) return null;
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        string QueryText(JsonNode? node)
        {
            if (node is JsonValue v && v.TryGetValue<string>(out var s)) return s;
            return node?.ToJsonString() ?? "";
        }
        using var request = new HttpRequestMessage(HttpMethod.Get, options.ApiUrl.TrimEnd('/') + "/api/printer/orders?" + string.Join("&", query.Select(kv => Uri.EscapeDataString(kv.Key) + "=" + Uri.EscapeDataString(QueryText(kv.Value)))));
        foreach (var header in options.ToCredentials().BuildHeaders()) request.Headers.TryAddWithoutValidation(header.Key, header.Value);
        using var response = await http.SendAsync(request).ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        var root = JsonNode.Parse(text) as JsonObject;
        if (!response.IsSuccessStatusCode || root is null) throw new AgentOpException("cloud_error", $"云端订单查询失败：HTTP {(int)response.StatusCode}", 400);
        return root["data"] as JsonObject ?? root;
    }

    private async Task<JsonObject?> AgentCloudOrderOwnerAsync(JsonObject input)
    {
        var orderRef = input["order"]!.GetValue<string>();
        var configPath = Path.Combine(SprintDataDirectory, "print_config.json");
        var options = CloudClientOptions.FromConfig(PrintConfigStore.Read(configPath).Root, SprintDataDirectory);
        if (!options.IsConfigured) return null;
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        var headers = options.ToCredentials().BuildHeaders();
        async Task<JsonObject> GetAsync(string path)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, options.ApiUrl.TrimEnd('/') + path);
            foreach (var h in headers) req.Headers.TryAddWithoutValidation(h.Key, h.Value);
            using var resp = await http.SendAsync(req).ConfigureAwait(false);
            var text = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) throw new AgentOpException("cloud_error", $"云端查询失败：HTTP {(int)resp.StatusCode}", 400);
            return JsonNode.Parse(text) as JsonObject ?? new JsonObject();
        }
        var today = DateTime.Now.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        var revenue = await GetAsync($"/api/admin/statistics/revenue?start_date={today}&end_date={today}").ConfigureAwait(false);
        var payload = revenue["data"] as JsonObject ?? revenue;
        var users = payload["assignable_users"] as JsonArray ?? new JsonArray();
        JsonObject? target = null;
        if (input["openid"] is { } openNode && openNode.GetValue<string>().Length > 0)
        {
            var oid = openNode.GetValue<string>();
            target = users.OfType<JsonObject>().FirstOrDefault(u => u["openid"]?.GetValue<string>() == oid) ?? new JsonObject { ["openid"] = oid, ["nickname"] = "" };
        }
        else if (input["user"] is { } userNode)
        {
            var needle = userNode.GetValue<string>();
            var hits = users.OfType<JsonObject>().Where(u =>
            {
                var oid = u["openid"]?.GetValue<string>() ?? "";
                var nick = (u["nickname"]?.GetValue<string>() ?? u["remark"]?.GetValue<string>() ?? u["owner"]?.GetValue<string>() ?? "");
                return oid == needle || nick.Contains(needle, StringComparison.OrdinalIgnoreCase);
            }).ToList();
            if (hits.Count == 0) throw new AgentOpException("not_found", $"没找到用户「{needle}」", 404);
            if (hits.Count > 1) throw new AgentOpException("invalid", $"「{needle}」匹配到多个用户，请给更完整昵称或 openid", 400);
            target = hits[0];
        }
        if (target is null) throw new AgentOpException("invalid", "目标用户无效", 400);
        var ordersRoot = await GetAsync($"/api/printer/orders?order={Uri.EscapeDataString(orderRef)}&limit=5").ConfigureAwait(false);
        var orders = ((ordersRoot["data"] as JsonObject)?["orders"] ?? ordersRoot["orders"] ?? new JsonArray()).AsArray().OfType<JsonObject>().ToList();
        if (orders.Count == 0) throw new AgentOpException("not_found", $"没找到订单 {orderRef}", 404);
        var exact = orders.Where(o => o["order_number"]?.GetValue<string>() == orderRef || o["order_id"]?.GetValue<string>() == orderRef).ToList();
        var pick = exact.Count == 1 ? exact[0] : orders.Count == 1 ? orders[0] : throw new AgentOpException("invalid", $"订单 {orderRef} 匹配到 {orders.Count} 张，请给完整订单号", 400);
        var by = input["by"] is { } byNode ? byNode.GetValue<string>() : "智能助手";
        var password = AgentOwnerApprovalHandler is null ? null : await AgentOwnerApprovalHandler(orderRef, target["nickname"]?.GetValue<string>() ?? target["openid"]?.GetValue<string>() ?? "", by);
        if (string.IsNullOrEmpty(password)) throw new AgentOpException("approval_denied", "操作员未批准本次归属调整（取消或未设置批准入口）", 403);
        try
        {
            var server = await EnsureSettlementServerAsync().ConfigureAwait(true);
            using var local = new HttpClient { BaseAddress = new Uri(server.BaseUrl) };
            var unlockReq = new HttpRequestMessage(HttpMethod.Post, "/api/local/finance_auth/unlock")
            {
                Content = new StringContent(new JsonObject { ["module"] = "orderstatus", ["password"] = password }.ToJsonString(), Encoding.UTF8, "application/json"),
            };
            unlockReq.Headers.TryAddWithoutValidation("X-Launch-Token", server.LaunchToken);
            using var unlockResp = await local.SendAsync(unlockReq).ConfigureAwait(false);
            var unlockJson = JsonNode.Parse(await unlockResp.Content.ReadAsStringAsync().ConfigureAwait(false)) as JsonObject;
            if (!unlockResp.IsSuccessStatusCode) throw new AgentOpException("wrong_password", unlockJson?["message"]?.GetValue<string>() ?? "财务密码校验失败", 403);
            var session = unlockJson?["session"]?.GetValue<string>() ?? "";
            try
            {
                var proxyReq = new HttpRequestMessage(HttpMethod.Post, "/api/proxy/admin/order_user")
                {
                    Content = new StringContent(new JsonObject { ["order_id"] = pick["order_id"]?.ToJsonString()?.Trim('"') ?? "", ["openid"] = target["openid"]?.GetValue<string>() ?? "", ["by"] = by }.ToJsonString(), Encoding.UTF8, "application/json"),
                };
                proxyReq.Headers.TryAddWithoutValidation("X-Launch-Token", server.LaunchToken);
                proxyReq.Headers.TryAddWithoutValidation("X-Finance-Session", session);
                using var proxyResp = await local.SendAsync(proxyReq).ConfigureAwait(false);
                var root = JsonNode.Parse(await proxyResp.Content.ReadAsStringAsync().ConfigureAwait(false)) as JsonObject ?? new JsonObject();
                if (!proxyResp.IsSuccessStatusCode || !(root["success"] is JsonValue sv && sv.TryGetValue<bool>(out var ok) && ok))
                    throw new AgentOpException("cloud_error", root["message"]?.GetValue<string>() ?? "代理拒绝了本次调整", 400);
                var result = root["data"] as JsonObject ?? root;
                return new JsonObject
                {
                    ["order_id"] = result["order_id"]?.DeepClone() ?? pick["order_id"]?.DeepClone(),
                    ["order_number"] = pick["order_number"]?.GetValue<string>() ?? "",
                    ["previous_openid"] = result["previous_openid"]?.GetValue<string>() ?? "",
                    ["openid"] = result["openid"]?.GetValue<string>() ?? target["openid"]?.GetValue<string>() ?? "",
                    ["nickname"] = result["nickname"]?.GetValue<string>() ?? target["nickname"]?.GetValue<string>() ?? "",
                    ["manual_user_by"] = result["manual_user_by"]?.GetValue<string>() ?? by,
                    ["manual_user_at"] = result["manual_user_at"]?.GetValue<string>() ?? "",
                };
            }
            finally
            {
                try
                {
                    var logout = new HttpRequestMessage(HttpMethod.Post, "/api/local/finance_auth/logout");
                    logout.Headers.TryAddWithoutValidation("X-Launch-Token", server.LaunchToken);
                    logout.Headers.TryAddWithoutValidation("X-Finance-Session", session);
                    using var ignored = await local.SendAsync(logout).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is HttpRequestException or IOException or TaskCanceledException) { }
            }
        }
        catch (AgentOpException) { throw; }
        catch (Exception exception) when (exception is HttpRequestException or IOException or TaskCanceledException or System.Text.Json.JsonException)
        {
            throw new AgentOpException("finance_error", "归属调整失败：" + exception.Message, 400);
        }
    }

    private void DisposeAgentApi()
    {
        var server = _agentApiServer;
        _agentApiServer = null;
        if (server is null) return;
        try { Task.Run(async () => await server.DisposeAsync().ConfigureAwait(false)).GetAwaiter().GetResult(); }
        catch (Exception exception) when (exception is InvalidOperationException or ObjectDisposedException) { }
    }

    private void TryEnsureTray()
    {
        if (_tray is not null) return;
        try
        {
            _tray = new TrayIconService(
                ShowFromTray,
                ExitFromTray,
                tooltip: $"HN 打印工具 v{BuildVersion.Current}",
                onSettings: () => Dispatcher.BeginInvoke(new Action(() => OpenSettingsDialog(initialPage: 0))),
                onSettlement: () => Dispatcher.BeginInvoke(new Action(() => OnSettlementPageClick(this, new RoutedEventArgs()))),
                onWatchToggle: enabled => Dispatcher.BeginInvoke(new Action(() =>
                {
                    ExternalWatchMenuItem.IsChecked = enabled;
                    if (!ApplyExternalWatchSetting(enabled, saveConfig: true))
                    {
                        ExternalWatchMenuItem.IsChecked = false;
                    }
                })),
                isWatchEnabled: () => ExternalWatchMenuItem.IsChecked,
                onPauseAction: action => Dispatcher.BeginInvoke(new Action(() => ApplyTrayPauseAction(action))),
                isOrderPaused: () => IsOrderTakingPaused());
            _tray.Show();
        }
        catch (Exception exception) when (exception is InvalidOperationException or ArgumentException or System.ComponentModel.Win32Exception or IOException)
        {
            _tray = null;
        }
    }

    private void ShowFromTray()
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            Show();
            if (WindowState == WindowState.Minimized)
            {
                WindowState = WindowState.Normal;
            }

            Activate();
            Topmost = true;
            Topmost = false;
        }));
    }

    private void ExitFromTray()
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            _allowClose = true;
            Close();
        }));
    }

    private void ShowTrayHint()
    {
        if (_trayHintShown) return;
        _trayHintShown = true;
        _tray?.ShowBalloon("HN 打印工具", "已隐藏到系统托盘；点击托盘图标恢复，右键可选择退出。");
    }

    /// <summary>系统注销/关机时放行真正关闭，不再拦截到托盘。</summary>
    public void AllowCloseForShutdown() => _allowClose = true;

    protected override void OnClosing(CancelEventArgs e)
    {
        SaveUiPreferences();
        SaveWorkspaceState();
        if (!_allowClose && _tray is { IsVisible: true })
        {
            e.Cancel = true;
            Hide();
            ShowTrayHint();
            return;
        }

        // D-12 / W-06：真正退出前检查在飞打印、未完成攒批纸叠、未完成标签页（从托盘退出也要先唤起主窗口确认，绝不静默丢单）。
        if (_allowClose && !_exitConfirmed && _preferencesLoaded && !IsHeadlessInvocation())
        {
            var issues = new List<string>();
            if (_printOperationGate.CurrentCount == 0)
            {
                issues.Add("· 当前有打印任务正在进行中");
            }

            if (_stackCoordinator is { Phase: StackRunPhase.AwaitingFlip or StackRunPhase.Running or StackRunPhase.AwaitingPickup } stackCoord)
            {
                issues.Add($"· 攒批纸叠尚未完成对账（阶段：{stackCoord.Phase}，在叠 {stackCoord.Stack?.PresentSheetCount ?? 0} 张）");
            }

            var unfinished = _tabs.Where(t => t.Files.Count > 0 && !t.IsFrozen).ToList();
            if (unfinished.Count > 0)
            {
                var totalFiles = unfinished.Sum(t => t.Files.Count);
                var names = string.Join("、", unfinished.Take(4).Select(t => t.DisplayTitle + $"（{t.Files.Count} 个文件）"))
                            + (unfinished.Count > 4 ? $" 等 {unfinished.Count} 个标签页" : "");
                issues.Add($"· 还有 {unfinished.Count} 个未完成标签页（共 {totalFiles} 个文件）：{names}");
            }

            if (issues.Count > 0)
            {
                if (!IsVisible)
                {
                    Show();
                    if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
                    Activate();
                }

                var answer = AppMessageBox.Show(
                    this,
                    "退出前检测到以下未完成项：\n"
                    + string.Join("\n", issues)
                    + "\n\n确定仍要退出吗？（已预占未打印订单号将通知云端放弃）",
                    "退出确认",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Warning,
                    MessageBoxResult.No);
                if (answer != MessageBoxResult.Yes)
                {
                    e.Cancel = true;
                    _allowClose = false;
                    StatusBlock.Text = "已取消退出：未完成任务仍保留。";
                    return;
                }

                _exitConfirmed = true;
            }
        }

        AbandonAllReservedOrdersOnExit();
        StopExternalWatch();
        DisposeSettlementServer();
        DisposeAgentApi();

        base.OnClosing(e);
    }

    private void DisposeSettlementServer()
    {
        var server = _settlementServer;
        _settlementServer = null;
        if (server is null) return;
        try
        {
            // Kestrel 停止不依赖 UI Dispatcher；放线程池等，避免在 WPF 线程同步阻塞时与宿主停止序互相等待。
            Task.Run(async () => await server.DisposeAsync().ConfigureAwait(false)).GetAwaiter().GetResult();
        }
        catch (Exception exception) when (exception is InvalidOperationException or ObjectDisposedException) { }
    }

    /// <summary>关闭时保存窗口普通态位置/大小/是否最大化；损坏的 window_state.json 不覆盖。</summary>
    private void SaveUiPreferences()
    {
        // 只保存真实用户窗口（loadPreferences:false 的测试/诊断窗口、无头调用不写用户窗口位置）。
        if (!_preferencesLoaded || _windowStateCorrupt || IsHeadlessInvocation())
        {
            return;
        }

        try
        {
            var maximized = WindowState == WindowState.Maximized;
            var bounds = maximized && !RestoreBounds.IsEmpty && RestoreBounds.Width > 0 && RestoreBounds.Height > 0
                ? RestoreBounds
                : new Rect(
                    Left,
                    Top,
                    ActualWidth > 0 ? ActualWidth : Width,
                    ActualHeight > 0 ? ActualHeight : Height);
            if (double.IsNaN(bounds.Left) || double.IsNaN(bounds.Top) || double.IsNaN(bounds.Width) || double.IsNaN(bounds.Height)
                || double.IsInfinity(bounds.Left) || double.IsInfinity(bounds.Top) || double.IsInfinity(bounds.Width) || double.IsInfinity(bounds.Height)
                || bounds.Width <= 0 || bounds.Height <= 0)
            {
                return;
            }

            if (!UiPreferences.PlacementIntersectsScreen(
                    new WindowPlacement((int)Math.Round(bounds.Left), (int)Math.Round(bounds.Top), (int)Math.Round(bounds.Width), (int)Math.Round(bounds.Height), maximized),
                    SystemParameters.VirtualScreenLeft,
                    SystemParameters.VirtualScreenTop,
                    SystemParameters.VirtualScreenWidth,
                    SystemParameters.VirtualScreenHeight))
            {
                // 离屏诊断/测试窗口不把 -20000 之类的位置写进用户 window_state.json。
                return;
            }

            UiPreferences.SaveWindowPlacement(
                SprintDataDirectory,
                new WindowPlacement(
                    (int)Math.Round(bounds.Left),
                    (int)Math.Round(bounds.Top),
                    (int)Math.Round(bounds.Width),
                    (int)Math.Round(bounds.Height),
                    maximized));
        }
        catch (Exception exception) when (exception is InvalidDataException or IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            // 退出阶段写窗口状态失败不应阻断关闭；损坏文件由上方 _windowStateCorrupt 保护。
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        DisposeForSelfTest();
    }

    /// <summary>释放引擎子进程（杀整棵进程树；不留孤儿 python）。</summary>
    public void DisposeForSelfTest()
    {
        if (_gatewayDisposed)
        {
            return;
        }

        _gatewayDisposed = true;
        StopPauseTickTimer();
        if (_cloudTasksWindow is { } cloudTasksWindow)
        {
            _cloudTasksWindow = null;
            try { cloudTasksWindow.Close(); } catch (Exception exception) when (exception is InvalidOperationException or ObjectDisposedException) { }
        }
        if (_stackWindow is { } stackWindow)
        {
            _stackWindow = null;
            try { stackWindow.Close(); } catch (Exception exception) when (exception is InvalidOperationException or ObjectDisposedException) { }
        }
        FinishSplitDialog();
        if (_splitDialog is { } splitDialog)
        {
            _splitDialog = null;
            try { splitDialog.CloseForShutdown(); } catch (Exception exception) when (exception is InvalidOperationException or ObjectDisposedException) { }
        }
        _printCoordinator?.Dispose();
        _printCoordinator = null;
        _stackCoordinator?.Dispose();
        _stackCoordinator = null;
        StopExternalWatch();
        DisposeSettlementServer();
        DisposeAgentApi();
        if (_ownedCloudRuntime is not null)
        {
            try { _ = _ownedCloudRuntime.DisposeAsync().AsTask(); } catch (Exception exception) when (exception is InvalidOperationException or ObjectDisposedException) { }
            _ownedCloudRuntime = null;
            _cloudRuntime = null;
        }
        _tray?.Dispose();
        _tray = null;
        _gateway.Dispose();
    }
}
