using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Hn.Cloud;
using Hn.Desktop.Batch;
using Hn.Desktop.Preferences;
using Hn.Desktop.ViewModels;
using Hn.Persistence;
using Hn.Raster;
using Microsoft.Win32;

namespace Hn.Desktop.Cloud;

/// <summary>
/// 「云端下单工作台」一体化对话框（对齐 Python publisher_dialog.PublisherDialog 2026-12 双场景重设计）：
///   1) 直发打印主机：面向小型 Windows 打印主机 / 常驻终端，默认优先选非本机在线主机并记住常用目标；
///      默认「推入目标主机队列」(auto_print=0)，手动双面主机人工控模式下放行双面文件；
///   2) 标准云端订单：支持「接单（计入营收）/ 内部自打」、逐文件页码范围/版式选项、附加服务（派送/加急/首页封面）、
///      文件保留期、订单备注与实时预估金额；
///   3) 内置「已提交追踪」标签页：自适应 2s/12s/60s 轮询本机全部提交单，支持筛选与取消。
/// </summary>
public partial class PublisherSubmitWindow : Window
{
    private const string LastTargetPrefKey = "last_target_client_id";

    private readonly PublisherSession _session;
    private readonly PdfInspectService _pdfInspector = new();
    private readonly ObservableCollection<PublisherFileRow> _files = new();
    private readonly List<PublisherDeviceInfo> _devices = new();
    private readonly List<JsonObject> _trackedOrders = new();
    private readonly PublisherPricingConfig _pricing = new();
    private readonly DispatcherTimer _clockTimer;
    private readonly DispatcherTimer _pollTimer;
    private readonly Stopwatch _serverStopwatch = new();
    private readonly CancellationTokenSource _lifetimeCts = new();
    private readonly int _initialPage;

    private DateTime? _serverBase;
    private DateTime? _dayBaseDate;
    private int _serverOffsetSeconds;
    private string _serverTz = "";
    private string _devicesError = "";
    private string _ownerName = "";
    private bool _ownerChecked;
    private bool _atInited;
    private bool _suppressUiEvents;
    private bool _loadingServer;
    private bool _submitting;
    private bool _polling;
    private bool _cloudEnabledOverride;
    private bool _hasCloudEnabledOverride;
    private string _clientIdOverride = "";
    private string _tokenOverride = "";
    private string _scenario = "host"; // "host" | "standard"
    private PublisherFeeEstimate? _lastFeeEstimate;
    private DispatcherTimer? _copyPriceFeedbackTimer;
    private DispatcherTimer? _copyDetailFeedbackTimer;

    internal bool SuppressNetworkForTesting { get; set; }

    public PublisherSubmitWindow(
        string dataDirectory,
        IEnumerable<FileRow>? rows,
        BatchOptions? options,
        int initialPage = 0,
        bool suppressNetwork = false)
    {
        InitializeComponent();
        _initialPage = initialPage == 1 ? 1 : 0;
        SuppressNetworkForTesting = suppressNetwork;
        _session = PublisherSessionFactory.Create(dataDirectory);
        _ownerName = _session.OwnerName;
        _pricing.SimplexPrice = _session.SimplexPrice > 0 ? _session.SimplexPrice : 0.30m;
        _pricing.DuplexPrice = _session.DuplexPrice > 0 ? _session.DuplexPrice : 0.40m;
        _pricing.ColorSimplexPrice = _session.ColorSimplexPrice > 0 ? _session.ColorSimplexPrice : 0.40m;
        _pricing.ColorDuplexPrice = _session.ColorDuplexPrice > 0 ? _session.ColorDuplexPrice : 0.60m;

        FilesGrid.ItemsSource = _files;
        InitStaticCombos();

        _clockTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _clockTimer.Tick += (_, _) => TickServerClock();

        _pollTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
        _pollTimer.Tick += async (_, _) => await PollTrackerOnceAsync().ConfigureAwait(true);

        ApplyScenario("host", init: true);
        PopulateServiceOptions();
        AddInitialRows(rows, options);

        OwnerLabel.Text = "归属：" + (_ownerName.Length > 0 ? _ownerName : "未绑定");

        if (!_session.IsConfigured && !SuppressNetworkForTesting)
        {
            WarningLabel.Text = _session.Error ?? "云端未配置。";
            NoteLabel.Text = _session.Error ?? "请先在 设置 → 云端连接 配置服务器。";
        }

        if (_initialPage == 1)
        {
            SwitchPage(1, triggerRefresh: false);
        }

        Loaded += OnWindowLoaded;
        Closed += OnWindowClosed;
    }

    public PublisherSubmitWindow() : this(AppPaths.DataDirectory, Array.Empty<FileRow>(), new BatchOptions()) { }

    internal string Scenario => _scenario;
    internal string SelfClientId => _clientIdOverride.Length > 0 ? _clientIdOverride : (_session.Client?.ClientId ?? "");
    private string ActiveToken => _tokenOverride.Length > 0 ? _tokenOverride : (_session.Client?.Token ?? "");
    private bool IsCloudEnabled => _hasCloudEnabledOverride ? _cloudEnabledOverride : _session.CloudEnabled;
    internal ObservableCollection<PublisherFileRow> FileRows => _files;

    internal void ConfigureTestIdentity(bool cloudEnabled, string clientId, string token, string ownerName = "")
    {
        _hasCloudEnabledOverride = true;
        _cloudEnabledOverride = cloudEnabled;
        _clientIdOverride = clientId ?? "";
        _tokenOverride = token ?? "";
        if (!string.IsNullOrEmpty(ownerName))
        {
            _ownerName = ownerName;
            OwnerLabel.Text = "归属：" + _ownerName;
        }
    }

    private void InitStaticCombos()
    {
        _suppressUiEvents = true;
        try
        {
            AtDayCombo.ItemsSource = PublisherWorkbenchLogic.DayOptionLabels(DateTime.Now);
            AtDayCombo.SelectedIndex = 0;

            RetentionCombo.ItemsSource = new[]
            {
                new PublisherServiceOption("server", "遵从服务器管理（默认）"),
                new PublisherServiceOption("immediate", "打印完成后立即删除"),
            };
            RetentionCombo.SelectedIndex = 0;

            TrackFilterCombo.ItemsSource = new[]
            {
                new PublisherServiceOption("all", "全部订单"),
                new PublisherServiceOption("active", "仅进行中"),
                new PublisherServiceOption("done", "已结束"),
            };
            TrackFilterCombo.SelectedIndex = 0;

            TargetCombo.ItemsSource = new[]
            {
                new PublisherDeviceInfo("", "任意在线接单设备", true, false, "", null, 0, true, "任意在线接单设备（仅立即单）"),
            };
            TargetCombo.SelectedIndex = 0;
        }
        finally
        {
            _suppressUiEvents = false;
        }
    }

    private void AddInitialRows(IEnumerable<FileRow>? rows, BatchOptions? options)
    {
        if (rows is null) return;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows)
        {
            if (_files.Count >= PublisherWorkbenchLogic.MaxFiles) break;
            var path = !string.IsNullOrWhiteSpace(row.Path) ? row.Path : row.StagedPath;
            if (string.IsNullOrWhiteSpace(path)) continue;
            var key = PublisherWorkbenchLogic.PathKey(path);
            if (!seen.Add(key)) continue;

            var duplex = !string.IsNullOrWhiteSpace(row.AgentDuplex)
                ? row.EffectiveDuplex
                : (options?.BatchDuplex == true ? "on" : "off");
            var item = new PublisherFileRow(
                path,
                row.Label,
                row.PageCount ?? 0,
                row.Copies ?? 1,
                duplex,
                row.PageRange ?? "",
                row.SimplexPages ?? (row.FirstPageSimplex ? "1" : ""),
                row.BlankTailExclude,
                row.AgentImageOrientation,
                row.BundleId,
                "",
                OnFileRowChanged,
                row.ColorMode,
                row.EffectivePagesPerSheet,
                row.Collate,
                row.AgentPptOptionsJson);
            _files.Add(item);
            if (item.PageCount <= 0 && File.Exists(path))
            {
                _ = ProbeRowPagesAsync(item);
            }
        }

        RefreshFileCount();
        RefreshFee();
        RefreshHints();
    }

    private async Task ProbeRowPagesAsync(PublisherFileRow row)
    {
        var pages = await PublisherWorkbenchLogic.ProbeLocalPagesAsync(row.Path, _pdfInspector, _lifetimeCts.Token).ConfigureAwait(false);
        if (pages > 0 && !_lifetimeCts.IsCancellationRequested)
        {
            await Dispatcher.InvokeAsync(() =>
            {
                if (row.PageCount <= 0)
                {
                    row.PageCount = pages;
                }
            });
        }
    }

    private async void OnWindowLoaded(object sender, RoutedEventArgs e)
    {
        if (SuppressNetworkForTesting) return;
        if (!_session.IsConfigured || _session.Client is null) return;

        await LoadServerAsync().ConfigureAwait(true);
        _pollTimer.Start();
        await PollTrackerOnceAsync().ConfigureAwait(true);
        await Task.Delay(300).ConfigureAwait(true);
        if (!_lifetimeCts.IsCancellationRequested)
        {
            _ = ResumeUnfinishedAsync();
        }
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        _clockTimer.Stop();
        _pollTimer.Stop();
        _copyPriceFeedbackTimer?.Stop();
        _copyDetailFeedbackTimer?.Stop();
        try { _lifetimeCts.Cancel(); } catch (ObjectDisposedException) { }
        _lifetimeCts.Dispose();
        _session.Dispose();
    }

    // ---------------- 视图与情景切换 ----------------

    internal void SwitchPage(int pageIndex, bool triggerRefresh = true)
    {
        var isTrack = pageIndex == 1;
        ComposePage.Visibility = isTrack ? Visibility.Collapsed : Visibility.Visible;
        TrackerPage.Visibility = isTrack ? Visibility.Visible : Visibility.Collapsed;
        NavNewButton.IsChecked = !isTrack;
        NavTrackButton.IsChecked = isTrack;
        SubmitButton.Visibility = isTrack ? Visibility.Collapsed : Visibility.Visible;
        if (isTrack)
        {
            GotoTrackButton.Visibility = Visibility.Collapsed;
            if (triggerRefresh && !SuppressNetworkForTesting)
            {
                _ = PollTrackerOnceAsync();
            }
        }
    }

    private void OnNavNewClick(object sender, RoutedEventArgs e) => SwitchPage(0);
    private void OnNavTrackClick(object sender, RoutedEventArgs e) => SwitchPage(1);
    private void OnGotoTrackClick(object sender, RoutedEventArgs e) => SwitchPage(1);

    internal void ApplyScenario(string mode, bool init = false)
    {
        _scenario = string.Equals(mode, "standard", StringComparison.OrdinalIgnoreCase) ? "standard" : "host";
        var isStd = _scenario == "standard";
        ModeHostButton.IsChecked = !isStd;
        ModeStandardButton.IsChecked = isStd;
        StandardOptionsCard.Visibility = isStd ? Visibility.Visible : Visibility.Collapsed;

        if (!init && isStd)
        {
            KindReceiveRadio.IsChecked = true;
        }

        UpdateAutoHint();
        RefreshSubmitButton();
        RefreshFee();
        RefreshHints();
    }

    private void OnModeHostClick(object sender, RoutedEventArgs e) => ApplyScenario("host");
    private void OnModeStandardClick(object sender, RoutedEventArgs e) => ApplyScenario("standard");

    private void OnKindChanged(object sender, RoutedEventArgs e)
    {
        if (KindHintLabel is null) return;
        KindHintLabel.Text = KindReceiveRadio.IsChecked == true
            ? PublisherWorkbenchLogic.ReceiveKindHint
            : PublisherWorkbenchLogic.SelfKindHint;
        RefreshFee();
    }

    private void OnAutoPrintChanged(object sender, RoutedEventArgs e)
    {
        UpdateAutoHint();
        RefreshSubmitButton();
        RefreshHints();
    }

    private void UpdateAutoHint()
    {
        if (AutoHintLabel is null) return;
        AutoHintLabel.Text = AutoPrintCheck.IsChecked == true
            ? "自动出纸：订单到达目标主机后自动开始打印，无需主机端点击。"
            : "推入主机队列：订单发送到小型主机后停留在其标签页，由主机端人工控制出纸与翻纸。";
    }

    private void RefreshSubmitButton()
    {
        if (SubmitButton is null) return;
        if (_scenario == "standard")
        {
            SubmitButton.Content = "提交标准云端订单";
        }
        else if (AutoPrintCheck.IsChecked == true || CurrentMode() != "now")
        {
            SubmitButton.Content = "提交并由主机自动出纸";
        }
        else
        {
            SubmitButton.Content = "推入目标主机队列";
        }
    }

    private void OnServiceOptionChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        DeliveryLocCombo.IsEnabled = DeliveryCheck.IsChecked == true && DeliveryLocCombo.Items.Count > 0;
        RefreshFee();
    }

    private void OnFeeControlChanged(object sender, EventArgs e)
    {
        if (_suppressUiEvents) return;
        RefreshFee();
    }

    private void PopulateServiceOptions()
    {
        _suppressUiEvents = true;
        try
        {
            var prevLoc = (DeliveryLocCombo.SelectedItem as PublisherServiceOption)?.Key ?? "";
            var locItems = new List<PublisherServiceOption>();
            foreach (var loc in _pricing.DeliveryLocations)
            {
                var pct = _pricing.GetDeliveryPercentage(loc);
                var label = pct > 0
                    ? string.Create(CultureInfo.InvariantCulture, $"{loc}（+{pct:G}%）")
                    : $"{loc}（免费）";
                locItems.Add(new PublisherServiceOption(loc, label));
            }
            DeliveryLocCombo.ItemsSource = locItems;
            if (locItems.Count > 0)
            {
                var locIdx = locItems.FindIndex(item => item.Key == prevLoc);
                DeliveryLocCombo.SelectedIndex = locIdx >= 0 ? locIdx : 0;
            }
            DeliveryLocCombo.IsEnabled = DeliveryCheck.IsChecked == true && locItems.Count > 0;

            var prevUrg = (UrgencyCombo.SelectedItem as PublisherServiceOption)?.Key ?? "";
            var urgItems = new List<PublisherServiceOption>();
            foreach (var lv in _pricing.UrgencyLevels)
            {
                var up = _pricing.GetUrgencyPrice(lv);
                var label = up > 0
                    ? string.Create(CultureInfo.InvariantCulture, $"{lv}（+¥{up:0.00}）")
                    : $"{lv}（免费）";
                urgItems.Add(new PublisherServiceOption(lv, label));
            }
            UrgencyCombo.ItemsSource = urgItems;
            if (urgItems.Count > 0)
            {
                var urgIdx = urgItems.FindIndex(item => item.Key == prevUrg);
                UrgencyCombo.SelectedIndex = urgIdx >= 0 ? urgIdx : 0;
            }

            CoverPageCheck.Content = string.Create(CultureInfo.InvariantCulture, $"首页封面（+¥{_pricing.CoverPagePrice:0.00}）");
        }
        finally
        {
            _suppressUiEvents = false;
        }
    }

    // ---------------- 服务器 / 设备 / 定价 ----------------

    private async void OnSyncServerClick(object sender, RoutedEventArgs e)
    {
        if (!SuppressNetworkForTesting)
        {
            await LoadServerAsync().ConfigureAwait(true);
        }
    }

    private async Task LoadServerAsync()
    {
        if (_loadingServer || _session.Client is null) return;
        _loadingServer = true;
        ServerClockLabel.Text = "服务器时间：正在获取…";
        try
        {
            var result = await PublisherDeviceLoader.LoadAsync(_session.Client, _lifetimeCts.Token).ConfigureAwait(true);
            if (result.Server is null)
            {
                ApplyServerFailed(result.Error ?? "网络错误");
                return;
            }

            ApplyServerLoaded(
                result.Server,
                result.Devices,
                result.Me,
                result.Pricing,
                result.Error ?? "",
                _session.Client.ClockOffset);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            _loadingServer = false;
        }
    }

    internal void ApplyServerLoaded(
        JsonObject? server,
        IReadOnlyList<JsonObject>? devices,
        JsonObject? me,
        JsonObject? pricing,
        string devicesError = "",
        int clockOffsetSeconds = 0)
    {
        _serverOffsetSeconds = clockOffsetSeconds;
        var serverTimeText = PublisherSubmitWorker.Text(server?["server_time"]);
        if (!DateTime.TryParseExact(serverTimeText, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsedNow))
        {
            parsedNow = DateTime.Now;
        }
        _serverBase = parsedNow;
        _serverStopwatch.Restart();
        _serverTz = PublisherSubmitWorker.Text(server?["tz"]);
        ModeAtRadio.IsEnabled = true;

        RefreshDayOptions(force: true);
        if (!_atInited)
        {
            ResetAtDefaults();
        }
        else
        {
            RefreshAtLabel();
        }

        _devices.Clear();
        if (devices is not null)
        {
            foreach (var d in devices)
            {
                var info = PublisherDeviceInfo.FromJson(d, SelfClientId);
                if (info.ClientId.Length > 0)
                {
                    _devices.Add(info);
                }
            }
        }
        _devicesError = devicesError ?? "";

        if (me is not null)
        {
            _ownerName = PublisherSubmitWorker.Text(me["owner_name"]);
            _ownerChecked = true;
        }
        OwnerLabel.Text = "归属：" + (_ownerName.Length > 0 ? _ownerName : "未绑定");

        if (pricing is not null && pricing.Count > 0)
        {
            _pricing.ApplyJson(pricing);
            PopulateServiceOptions();
        }

        PopulateDevices();
        TickServerClock();
        if (!_clockTimer.IsEnabled && !SuppressNetworkForTesting)
        {
            _clockTimer.Start();
        }
        RefreshCountdownLabel();
        RefreshFee();
        RefreshHints();
    }

    internal void ApplyServerFailed(string message)
    {
        ServerClockLabel.Text = $"服务器时间：获取失败（{message}）";
        _serverBase = null;
        _clockTimer.Stop();
        _devicesError = message ?? "获取失败";
        ModeAtRadio.IsEnabled = false;
        if (ModeAtRadio.IsChecked == true)
        {
            ModeNowRadio.IsChecked = true;
        }
        PopulateDevices();
        RefreshHints();
    }

    private DateTime CurrentServerNow()
    {
        if (_serverBase is DateTime baseTime)
        {
            return baseTime.AddSeconds(Math.Max(0.0, _serverStopwatch.Elapsed.TotalSeconds));
        }
        return DateTime.Now;
    }

    private void TickServerClock()
    {
        if (_serverBase is null) return;
        var now = CurrentServerNow();
        var text = string.Create(CultureInfo.InvariantCulture, $"服务器时间：{now:yyyy-MM-dd HH:mm:ss}（{_serverTz}）");
        if (Math.Abs(_serverOffsetSeconds) > 60)
        {
            text += string.Create(CultureInfo.InvariantCulture, $"　偏差 {_serverOffsetSeconds:+#;-#;0}s");
        }
        ServerClockLabel.Text = text;
        RefreshDayOptions(force: false);
        if (CurrentMode() == "at") RefreshAtLabel();
        if (ModeCountdownRadio.IsChecked == true) RefreshCountdownLabel();
    }

    internal string LoadLastTargetId()
    {
        try { return _session.Store.GetPreference(LastTargetPrefKey); }
        catch (Exception) { return ""; }
    }

    internal void SaveLastTargetId(string clientId)
    {
        try { _session.Store.SetPreference(LastTargetPrefKey, clientId ?? ""); }
        catch (Exception) { }
    }

    private void PopulateDevices()
    {
        _suppressUiEvents = true;
        try
        {
            var items = new List<PublisherDeviceInfo>
            {
                new("", "任意在线接单设备", true, false, "", null, 0, true, "任意在线接单设备（仅立即单）"),
            };
            items.AddRange(_devices);
            TargetCombo.ItemsSource = items;

            var saved = LoadLastTargetId();
            var idx = PublisherWorkbenchLogic.PickDefaultTargetIndex(_devices, SelfClientId, saved);
            TargetCombo.SelectedIndex = Math.Clamp(idx, 0, items.Count - 1);
        }
        finally
        {
            _suppressUiEvents = false;
        }
    }

    private void OnTargetSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents) return;
        var cid = SelectedTargetClientId();
        if (cid.Length > 0) SaveLastTargetId(cid);
        RefreshHints();
    }

    internal string SelectedTargetClientId() =>
        TargetCombo.SelectedItem is PublisherDeviceInfo dev ? dev.ClientId : "";

    private PublisherDeviceInfo? SelectedDevice()
    {
        var cid = SelectedTargetClientId();
        if (cid.Length == 0) return null;
        return _devices.FirstOrDefault(d => string.Equals(d.ClientId, cid, StringComparison.Ordinal));
    }

    // ---------------- 文件清单与拖放 ----------------

    private void OnFileRowChanged()
    {
        RefreshFee();
        RefreshHints();
    }

    private void OnAddFilesClick(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "选择要提交的文件",
            Filter = "所有文件 (*.*)|*.*",
            Multiselect = true,
        };
        if (dialog.ShowDialog(this) == true && dialog.FileNames.Length > 0)
        {
            AddPaths(dialog.FileNames);
        }
    }

    internal int AddPaths(IEnumerable<string> paths, bool showNotice = true)
    {
        var keys = new HashSet<string>(_files.Select(f => PublisherWorkbenchLogic.PathKey(f.Path)), StringComparer.OrdinalIgnoreCase);
        int added = 0, dirs = 0, missing = 0, dups = 0, overflow = 0;

        foreach (var raw in paths ?? Enumerable.Empty<string>())
        {
            var trimmed = (raw ?? "").Trim();
            if (trimmed.Length == 0) continue;
            string full;
            try { full = Path.GetFullPath(trimmed); }
            catch (Exception) { missing++; continue; }

            if (Directory.Exists(full)) { dirs++; continue; }
            if (!File.Exists(full)) { missing++; continue; }
            var key = PublisherWorkbenchLogic.PathKey(full);
            if (keys.Contains(key)) { dups++; continue; }
            if (_files.Count >= PublisherWorkbenchLogic.MaxFiles) { overflow++; continue; }

            var row = new PublisherFileRow(full, Path.GetFileName(full), 0, 1, "on", "", "", false, onChanged: OnFileRowChanged);
            _files.Add(row);
            keys.Add(key);
            added++;
            _ = ProbeRowPagesAsync(row);
        }

        RefreshFileCount();
        RefreshFee();
        RefreshHints();

        if (showNotice)
        {
            var notes = new List<string>();
            if (dirs > 0) notes.Add($"跳过 {dirs} 个文件夹：请拖入具体文件（可一次多选）。");
            if (missing > 0) notes.Add($"跳过 {missing} 个找不到的路径。");
            if (dups > 0) notes.Add($"跳过 {dups} 个已在列表里的文件。");
            if (overflow > 0) notes.Add($"一次最多 {PublisherWorkbenchLogic.MaxFiles} 个文件：{overflow} 个没有加入。");
            if (notes.Count > 0)
            {
                AppMessageBox.Show(this, string.Join("\n", notes), "添加文件", MessageBoxButton.OK, MessageBoxImage.Information);
            }
        }

        return added;
    }

    private void OnRemoveFilesClick(object sender, RoutedEventArgs e)
    {
        var selected = FilesGrid.SelectedItems.Cast<PublisherFileRow>().ToList();
        if (selected.Count == 0) return;
        foreach (var row in selected)
        {
            _files.Remove(row);
        }
        RefreshFileCount();
        RefreshFee();
        RefreshHints();
    }

    private void OnMoveUpClick(object sender, RoutedEventArgs e) => MoveSelected(-1);
    private void OnMoveDownClick(object sender, RoutedEventArgs e) => MoveSelected(1);

    private void MoveSelected(int delta)
    {
        if (FilesGrid.SelectedItems.Count != 1 || FilesGrid.SelectedItem is not PublisherFileRow row) return;
        var idx = _files.IndexOf(row);
        var next = idx + delta;
        if (idx < 0 || next < 0 || next >= _files.Count) return;
        _files.Move(idx, next);
        FilesGrid.SelectedItem = row;
    }

    private void OnAllDuplexClick(object sender, RoutedEventArgs e) => BatchSetDuplex("on");
    private void OnAllSimplexClick(object sender, RoutedEventArgs e) => BatchSetDuplex("off");

    private void BatchSetDuplex(string value)
    {
        foreach (var row in _files)
        {
            if (row.IsDuplexEditable)
            {
                row.Duplex = value;
            }
        }
        RefreshFee();
        RefreshHints();
    }

    private void SetDragActive(bool active)
    {
        if (active)
        {
            FileTableBorder.BorderBrush = (Brush)FindResource("AccentBrush");
            FileTableBorder.BorderThickness = new Thickness(2);
            FileCountLabel.Text = "松开鼠标即可添加文件";
        }
        else
        {
            FileTableBorder.SetResourceReference(Border.BorderBrushProperty, "BorderBrush");
            FileTableBorder.SetResourceReference(Border.BorderThicknessProperty, "HairlineBorder");
            RefreshFileCount();
        }
    }

    private void OnWindowDragEnter(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            e.Effects = DragDropEffects.Copy;
            e.Handled = true;
            SetDragActive(true);
        }
        else
        {
            e.Effects = DragDropEffects.None;
        }
    }

    private void OnWindowDragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            e.Effects = DragDropEffects.Copy;
            e.Handled = true;
        }
        else
        {
            e.Effects = DragDropEffects.None;
        }
    }

    private void OnWindowDragLeave(object sender, DragEventArgs e) => SetDragActive(false);

    private void OnWindowDrop(object sender, DragEventArgs e)
    {
        SetDragActive(false);
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        if (e.Data.GetData(DataFormats.FileDrop) is string[] dropped && dropped.Length > 0)
        {
            e.Handled = true;
            AddPaths(dropped);
        }
    }

    private void RefreshFileCount()
    {
        FileCountLabel.Text = _files.Count > 0
            ? $"{_files.Count} 个文件"
            : "0 个文件（也可把文件拖到这里）";
    }

    internal IReadOnlyList<PublisherFileIntent> CollectFiles()
    {
        var list = new List<PublisherFileIntent>(_files.Count);
        for (var i = 0; i < _files.Count; i++)
        {
            list.Add(_files[i].ToIntent(i));
        }
        return list;
    }

    internal PublisherFeeEstimate ComputeCurrentFee()
    {
        var files = CollectFiles();
        var loc = DeliveryLocCombo?.SelectedItem is PublisherServiceOption locOpt ? locOpt.Key : "";
        var urg = UrgencyCombo?.SelectedItem is PublisherServiceOption urgOpt ? urgOpt.Key : "";
        return PublisherWorkbenchLogic.EvaluateFee(
            files,
            _pricing,
            _scenario == "standard",
            DeliveryCheck?.IsChecked == true,
            loc,
            urg,
            CoverPageCheck?.IsChecked == true);
    }

    internal string CurrentPriceCopyText() => (_lastFeeEstimate ?? ComputeCurrentFee()).PriceText;

    internal string CurrentPriceDetailText() => (_lastFeeEstimate ?? ComputeCurrentFee()).DetailText;

    /// <summary>复制价格 / 详细价格的页数闸门（空串=允许；非空=中文拦截原因）。</summary>
    internal string CopyPriceBlockMessage(bool detail = false) =>
        PublisherWorkbenchLogic.CopyBlockMessage(
            CollectFiles(),
            detail ? "复制详细价格" : "复制价格");

    private void RefreshFee()
    {
        if (FeeSummaryLabel is null || FeeTotalLabel is null) return;
        var est = ComputeCurrentFee();
        _lastFeeEstimate = est;

        FeeSummaryLabel.Text = est.SummaryText;
        FeeSummaryLabel.ToolTip = est.SummaryText;
        FeeTotalLabel.Text = est.PriceText;

        var priceBlock = CopyPriceBlockMessage(false);
        var detailBlock = CopyPriceBlockMessage(true);
        if (priceBlock.Length == 0 && est.Total <= 0m)
        {
            priceBlock = "当前合计金额为 ¥0.00，不允许复制";
        }
        if (CopyPriceButton is not null)
        {
            if (priceBlock.Length > 0)
            {
                CopyPriceButton.IsEnabled = false;
                CopyPriceButton.ToolTip = priceBlock;
            }
            else if (_copyPriceFeedbackTimer is null || !_copyPriceFeedbackTimer.IsEnabled)
            {
                CopyPriceButton.IsEnabled = true;
                CopyPriceButton.ToolTip = "复制当前价格到剪贴板";
            }
        }
        if (CopyDetailPriceButton is not null)
        {
            if (detailBlock.Length > 0)
            {
                CopyDetailPriceButton.IsEnabled = false;
                CopyDetailPriceButton.ToolTip = detailBlock;
            }
            else if (_copyDetailFeedbackTimer is null || !_copyDetailFeedbackTimer.IsEnabled)
            {
                CopyDetailPriceButton.IsEnabled = true;
                CopyDetailPriceButton.ToolTip = "复制逐文件计费明细与合计到剪贴板";
            }
        }
    }

    private void OnCopyPriceClick(object sender, RoutedEventArgs e)
    {
        var est = ComputeCurrentFee();
        _lastFeeEstimate = est;
        var block = CopyPriceBlockMessage(false);
        if (block.Length == 0 && est.Total <= 0m)
        {
            block = "当前合计金额为 ¥0.00，不允许复制";
        }
        if (block.Length > 0)
        {
            NoteLabel.Text = block;
            RefreshFee();
            return;
        }
        try
        {
            Clipboard.SetText(est.PriceText);
            NoteLabel.Text = $"已复制价格：{est.PriceText}";
            StartCopyButtonFeedback(CopyPriceButton, "复制价格", ref _copyPriceFeedbackTimer);
        }
        catch (Exception exception) when (exception is COMException or InvalidOperationException or ExternalException)
        {
            NoteLabel.Text = "复制价格失败（剪贴板被占用）：" + exception.Message;
        }
    }

    private void OnCopyDetailPriceClick(object sender, RoutedEventArgs e)
    {
        var block = CopyPriceBlockMessage(true);
        if (block.Length > 0)
        {
            NoteLabel.Text = block;
            RefreshFee();
            return;
        }
        var est = ComputeCurrentFee();
        _lastFeeEstimate = est;
        try
        {
            Clipboard.SetText(est.DetailText);
            NoteLabel.Text = $"已复制详细价格（合计 {est.PriceText}）。";
            StartCopyButtonFeedback(CopyDetailPriceButton, "复制详细价格", ref _copyDetailFeedbackTimer);
        }
        catch (Exception exception) when (exception is COMException or InvalidOperationException or ExternalException)
        {
            NoteLabel.Text = "复制详细价格失败（剪贴板被占用）：" + exception.Message;
        }
    }

    private void StartCopyButtonFeedback(Button button, string defaultLabel, ref DispatcherTimer? timerField)
    {
        button.Content = "已复制";
        button.IsEnabled = false;
        timerField?.Stop();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        timerField = timer;
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            button.Content = defaultLabel;
            RefreshFee();
        };
        timer.Start();
    }

    // ---------------- 开始方式 / 预约 ----------------

    internal string CurrentMode()
    {
        if (ModeAtRadio.IsChecked == true) return "at";
        if (ModeCountdownRadio.IsChecked == true) return "countdown";
        return "now";
    }

    private void OnScheduleModeChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents || AtDayCombo is null) return;
        var mode = CurrentMode();
        var atMode = mode == "at";
        var cdMode = mode == "countdown";
        AtDayCombo.IsEnabled = atMode;
        AtTimeBox.IsEnabled = atMode;
        CountdownDaysBox.IsEnabled = cdMode;
        CountdownHoursBox.IsEnabled = cdMode;
        CountdownMinsBox.IsEnabled = cdMode;

        var scheduled = mode != "now";
        if (scheduled)
        {
            AutoPrintCheck.IsChecked = true;
        }
        AutoPrintCheck.IsEnabled = !scheduled;

        if (scheduled && SelectedTargetClientId().Length == 0 && TargetCombo.Items.Count > 1)
        {
            TargetCombo.SelectedIndex = 1;
        }

        UpdateAutoHint();
        RefreshSubmitButton();
        RefreshAtLabel();
        RefreshCountdownLabel();
        RefreshHints();
    }

    private int AtDayIndex() => Math.Clamp(AtDayCombo.SelectedIndex, 0, PublisherWorkbenchLogic.AtMaxDays);

    private bool TryGetAtDateTime(out DateTime result)
    {
        if (!PublisherWorkbenchLogic.TryParseTime(AtTimeBox.Text, out var h, out var m))
        {
            result = default;
            return false;
        }
        result = PublisherWorkbenchLogic.AtDateTime(CurrentServerNow(), AtDayIndex(), h, m);
        return true;
    }

    private void RefreshDayOptions(bool force)
    {
        var baseNow = CurrentServerNow();
        var today = baseNow.Date;
        if (!force && _dayBaseDate == today) return;
        _dayBaseDate = today;
        var keep = Math.Max(0, AtDayCombo.SelectedIndex);
        _suppressUiEvents = true;
        try
        {
            var labels = PublisherWorkbenchLogic.DayOptionLabels(baseNow);
            AtDayCombo.ItemsSource = labels;
            AtDayCombo.SelectedIndex = Math.Clamp(keep, 0, labels.Count - 1);
        }
        finally
        {
            _suppressUiEvents = false;
        }
    }

    private void ResetAtDefaults()
    {
        var baseNow = CurrentServerNow();
        var target = baseNow.AddMinutes(10);
        var days = Math.Clamp((target.Date - baseNow.Date).Days, 0, PublisherWorkbenchLogic.AtMaxDays);
        _suppressUiEvents = true;
        try
        {
            AtDayCombo.SelectedIndex = days;
            AtTimeBox.Text = target.ToString("HH:mm", CultureInfo.InvariantCulture);
        }
        finally
        {
            _suppressUiEvents = false;
        }
        _atInited = true;
        RefreshAtLabel();
    }

    private void OnAtDayChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents) return;
        BumpAtTimeIntoFuture();
        RefreshAtLabel();
        RefreshHints();
    }

    private void OnAtTimeTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressUiEvents) return;
        RefreshAtLabel();
        RefreshHints();
    }

    private void BumpAtTimeIntoFuture()
    {
        if (AtDayIndex() != 0) return;
        var baseNow = CurrentServerNow();
        if (TryGetAtDateTime(out var dt) && dt > baseNow.AddSeconds(PublisherWorkbenchLogic.AtMinLeadSeconds))
        {
            return;
        }
        var target = baseNow.AddMinutes(5);
        var days = (target.Date - baseNow.Date).Days;
        _suppressUiEvents = true;
        try
        {
            if (days > 0) AtDayCombo.SelectedIndex = Math.Min(days, PublisherWorkbenchLogic.AtMaxDays);
            AtTimeBox.Text = target.ToString("HH:mm", CultureInfo.InvariantCulture);
        }
        finally
        {
            _suppressUiEvents = false;
        }
    }

    private void RefreshAtLabel()
    {
        if (AtHintLabel is null) return;
        if (CurrentMode() != "at")
        {
            AtHintLabel.Text = "只能选今天 / 明天 / 后天；今天至少提前 1 分钟。";
            return;
        }
        if (!TryGetAtDateTime(out var when))
        {
            AtHintLabel.Text = "请输入正确的时间格式（HH:mm，如 18:30）。";
            return;
        }
        var text = string.Create(CultureInfo.InvariantCulture, $"按服务器时间 {when:yyyy-MM-dd HH:mm} 开始");
        if (when <= CurrentServerNow().AddSeconds(PublisherWorkbenchLogic.AtMinLeadSeconds))
        {
            text += "（太近了：至少提前 1 分钟）";
        }
        AtHintLabel.Text = text;
    }

    private static int ParseNonNegative(string? text, int max) =>
        int.TryParse((text ?? "").Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v)
            ? Math.Clamp(v, 0, max)
            : 0;

    internal int CountdownSeconds() =>
        ParseNonNegative(CountdownDaysBox.Text, 7) * 86400
        + ParseNonNegative(CountdownHoursBox.Text, 23) * 3600
        + ParseNonNegative(CountdownMinsBox.Text, 59) * 60;

    private void OnCountdownTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressUiEvents) return;
        RefreshCountdownLabel();
        RefreshHints();
    }

    private void RefreshCountdownLabel()
    {
        if (CountdownHintLabel is null) return;
        if (ModeCountdownRadio.IsChecked != true)
        {
            CountdownHintLabel.Text = "";
            return;
        }
        CountdownHintLabel.Text = PublisherWorkbenchLogic.CountdownText(CurrentServerNow(), CountdownSeconds());
    }

    private bool IsAutoPrintIntent() => CurrentMode() != "now" || AutoPrintCheck.IsChecked == true;

    private bool AnyDuplex() => CollectFiles().Any(f => f.Duplex == "on");

    private void RefreshHints()
    {
        if (TargetHintLabel is null || WarningLabel is null) return;
        var d = SelectedDevice();
        var target = SelectedTargetClientId();
        var mode = CurrentMode();
        var autoOn = IsAutoPrintIntent();
        var warns = new List<string>();
        var info = new List<string>();

        if (_devicesError.Length > 0) warns.Add("设备列表获取失败：" + _devicesError);
        if (target.Length == 0 && mode != "now") warns.Add("定时打印必须选择一台目标设备。");
        if (target.Length == 0 && mode == "now") info.Add("未指定具体主机：将交给任一在线接单设备。");
        if (d is not null)
        {
            if (d.OrderPaused) warns.Add("目标设备当前已暂停接单。");
            if (!d.Online) info.Add(PublisherWorkbenchLogic.OfflineHint);
            if (string.Equals(d.Duplex, "none", StringComparison.OrdinalIgnoreCase)) info.Add("该目标声明仅支持单面出纸。");
            else if (d.AutoDuplex == false) info.Add(PublisherWorkbenchLogic.ManualDuplexHint);
            if (mode != "now" && d.SchedProto < 1) warns.Add("目标设备版本不支持定时打印，请升级目标设备或改选其他设备。");
            if (AnyDuplex())
            {
                if (string.Equals(d.Duplex, "none", StringComparison.OrdinalIgnoreCase))
                {
                    warns.Add(PublisherWorkbenchLogic.ErrorText["TARGET_NO_DUPLEX"]);
                }
                else if (d.AutoDuplex == false && autoOn)
                {
                    warns.Add("目标设备为手动双面：自动出纸模式下不能无人翻纸；如需发往主机人工翻纸，请取消勾选「目标主机自动出纸」。");
                }
            }
        }

        TargetHintLabel.Text = info.Count > 0 ? string.Join("　", info) : "";
        WarningLabel.Text = warns.Count > 0 ? string.Join("　", warns) : "";
    }

    // ---------------- 校验 / 提交 ----------------

    internal List<string> ValidateSubmission()
    {
        var errors = new List<string>();
        if (!IsCloudEnabled)
        {
            errors.Add("云端未连接：请先在 选项 → 设置 → 云端连接中配置服务器。");
        }
        if (ActiveToken.Length == 0 || SelfClientId.Length == 0)
        {
            errors.Add("本机没有设备令牌：请重新签发本机 token。");
        }
        if (_ownerChecked && _ownerName.Length == 0)
        {
            errors.Add(PublisherWorkbenchLogic.ErrorText["OWNER_NOT_BOUND"]);
        }
        if (_devicesError.Length > 0 && _devices.Count == 0)
        {
            errors.Add("设备列表获取失败：请检查云端连接后重试。");
        }

        var files = CollectFiles();
        if (files.Count == 0)
        {
            errors.Add("请至少选择一个文件。");
        }
        if (files.Count > PublisherWorkbenchLogic.MaxFiles)
        {
            errors.Add($"一次最多提交 {PublisherWorkbenchLogic.MaxFiles} 个文件。");
        }
        foreach (var f in files)
        {
            if (string.IsNullOrWhiteSpace(f.Path) || !File.Exists(f.Path))
            {
                errors.Add($"文件已不存在，请重新选择：{f.FileName}");
            }
        }

        var mode = CurrentMode();
        var target = SelectedTargetClientId();
        var autoOn = IsAutoPrintIntent();
        if (mode != "now" && target.Length == 0)
        {
            errors.Add(PublisherWorkbenchLogic.ErrorText["TARGET_REQUIRED"]);
        }
        if (target.Length > 0)
        {
            var d = SelectedDevice();
            if (d is null)
            {
                errors.Add(PublisherWorkbenchLogic.ErrorText["TARGET_NOT_CLAIMING"]);
            }
            else
            {
                if (!d.IsActive) errors.Add(PublisherWorkbenchLogic.ErrorText["TARGET_NOT_CLAIMING"]);
                if (d.OrderPaused) errors.Add(PublisherWorkbenchLogic.ErrorText["TARGET_PAUSED"]);
                if (mode != "now" && d.SchedProto < 1) errors.Add(PublisherWorkbenchLogic.ErrorText["TARGET_NO_SCHEDULE"]);
                var hasDuplex = files.Any(f => f.Duplex == "on");
                // 无人站点声明 duplex='none' 或 自动出纸模式 + 非自动双面 → 拦住；
                // 推入小型 Windows 主机人工控制出纸（auto_print=0）时放行手动双面！
                if (hasDuplex && (string.Equals(d.Duplex, "none", StringComparison.OrdinalIgnoreCase) || (d.AutoDuplex == false && autoOn)))
                {
                    errors.Add(PublisherWorkbenchLogic.ErrorText["TARGET_NO_DUPLEX"]);
                }
            }
        }

        if (mode == "at")
        {
            if (!TryGetAtDateTime(out var when))
            {
                errors.Add(PublisherWorkbenchLogic.ErrorText["SCHEDULE_INVALID"]);
            }
            else
            {
                var baseNow = CurrentServerNow();
                if (when <= baseNow.AddSeconds(PublisherWorkbenchLogic.AtMinLeadSeconds))
                {
                    errors.Add(PublisherWorkbenchLogic.ErrorText["SCHEDULE_IN_PAST"]);
                }
                else if (when > baseNow.AddDays(7))
                {
                    errors.Add(PublisherWorkbenchLogic.ErrorText["SCHEDULE_TOO_FAR"]);
                }
            }
        }

        if (mode == "countdown")
        {
            var secs = CountdownSeconds();
            if (secs is < 1 or > 604800)
            {
                errors.Add(PublisherWorkbenchLogic.ErrorText["COUNTDOWN_RANGE"]);
            }
        }

        return errors;
    }

    internal PublisherSubmissionOptions BuildSubmissionOptions()
    {
        var mode = CurrentMode();
        var autoPrint = mode != "now" || AutoPrintCheck.IsChecked == true;
        var isAdminPrint = KindReceiveRadio.IsChecked != true;
        var scheduledAt = mode == "at" && TryGetAtDateTime(out var dt)
            ? dt.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)
            : "";
        var countdown = mode == "countdown" ? CountdownSeconds() : 0;
        var retentionMode = _scenario == "standard" && RetentionCombo.SelectedItem is PublisherServiceOption retOpt
            ? retOpt.Key
            : "server";
        var remark = (RemarkBox.Text ?? "").Trim();
        if (remark.Length > 100) remark = remark[..100];

        var deliveryEnabled = false;
        var deliveryLocation = "";
        var deliveryPct = 0.0;
        var urgency = "";
        var urgencyPrice = 0.0;
        var coverPage = false;
        var coverPagePrice = (double)_pricing.CoverPagePrice;
        var pickupAddress = "";

        if (_scenario == "standard")
        {
            if (DeliveryCheck.IsChecked == true && DeliveryLocCombo.SelectedItem is PublisherServiceOption locOpt)
            {
                deliveryEnabled = true;
                deliveryLocation = locOpt.Key;
                deliveryPct = _pricing.GetDeliveryPercentage(locOpt.Key);
            }
            if (UrgencyCombo.SelectedItem is PublisherServiceOption urgOpt)
            {
                urgency = urgOpt.Key;
                urgencyPrice = _pricing.GetUrgencyPrice(urgOpt.Key);
            }
            if (CoverPageCheck.IsChecked == true)
            {
                coverPage = true;
            }
            if (_pricing.PickupAddress.Length > 0)
            {
                pickupAddress = _pricing.PickupAddress;
            }
        }

        return new PublisherSubmissionOptions(
            TargetClientId: SelectedTargetClientId(),
            Mode: mode,
            ScheduledAt: scheduledAt,
            CountdownSeconds: countdown,
            AutoPrint: autoPrint,
            RetentionHours: 0,
            Remark: remark,
            RetentionMode: retentionMode,
            IsAdminPrint: isAdminPrint,
            DeliveryEnabled: deliveryEnabled,
            DeliveryLocation: deliveryLocation,
            DeliveryPercentage: deliveryPct,
            Urgency: urgency,
            UrgencyPrice: urgencyPrice,
            CoverPage: coverPage,
            CoverPagePrice: coverPagePrice,
            PickupAddress: pickupAddress);
    }

    private async void OnSubmitClick(object sender, RoutedEventArgs e)
    {
        var errors = ValidateSubmission();
        if (errors.Count > 0)
        {
            AppMessageBox.Show(this, string.Join("\n", errors), "无法提交", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (_submitting || _session.Client is null)
        {
            AppMessageBox.Show(this, "上一次提交还在进行，请稍候。", "提交中", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var files = CollectFiles();
        var options = BuildSubmissionOptions();
        try
        {
            var (sid, _) = _session.Store.CreateSubmission(files, options);
            await RunSubmissionAsync(sid).ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or Microsoft.Data.Sqlite.SqliteException or InvalidOperationException)
        {
            NoteLabel.Text = "提交失败：" + exception.Message;
            AppMessageBox.Show(this, exception.Message, "提交失败", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async Task RunSubmissionAsync(string submissionId)
    {
        if (_session.Client is null) return;
        _submitting = true;
        SubmitButton.IsEnabled = false;
        GotoTrackButton.Visibility = Visibility.Collapsed;
        BusyBar.Visibility = Visibility.Visible;
        NoteLabel.Text = "正在上传文件并提交订单，请稍候…";
        try
        {
            var worker = new PublisherSubmitWorker(
                _session.Client,
                _session.Store,
                msg => Dispatcher.BeginInvoke(new Action(() => NoteLabel.Text = msg)));
            var result = await Task.Run(() => worker.SubmitAsync(submissionId, _lifetimeCts.Token)).ConfigureAwait(true);
            if (result.Success)
            {
                GotoTrackButton.Visibility = Visibility.Visible;
                NoteLabel.Text = $"提交成功：订单 #{result.OrderId} 已发往目标主机，可切到「已提交追踪」实时查看。";
                RefreshHints();
                await PollTrackerOnceAsync().ConfigureAwait(true);
            }
            else
            {
                NoteLabel.Text = "提交失败：" + result.Error;
                AppMessageBox.Show(this, result.Error ?? "提交失败", "提交失败", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            _submitting = false;
            SubmitButton.IsEnabled = true;
            BusyBar.Visibility = Visibility.Collapsed;
        }

        if (!_lifetimeCts.IsCancellationRequested)
        {
            await Task.Delay(600).ConfigureAwait(true);
            _ = ResumeUnfinishedAsync();
        }
    }

    private async Task ResumeUnfinishedAsync()
    {
        if (_submitting || _session.Client is null || _lifetimeCts.IsCancellationRequested) return;
        IReadOnlyList<PublisherSubmission> rows;
        try { rows = _session.Store.ListUnfinished(); }
        catch (Exception) { return; }
        if (rows.Count == 0) return;

        var first = rows[0];
        var label = first.OrderNumber.Length > 0 ? first.OrderNumber : first.Id[..Math.Min(8, first.Id.Length)];
        NoteLabel.Text = $"正在续传上次未完成的提交（{label}），共 {rows.Count} 个…";
        await RunSubmissionAsync(first.Id).ConfigureAwait(true);
    }

    // ---------------- 内置追踪页 ----------------

    private async void OnTrackRefreshClick(object sender, RoutedEventArgs e)
    {
        if (!SuppressNetworkForTesting)
        {
            await PollTrackerOnceAsync().ConfigureAwait(true);
        }
    }

    private void OnTrackFilterChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents) return;
        RenderTrackedOrders();
    }

    private async Task PollTrackerOnceAsync()
    {
        if (_polling || _session.Client is null || _lifetimeCts.IsCancellationRequested) return;
        _polling = true;
        try
        {
            var poll = new PublisherPollService(_session.Client, _session.Store);
            var result = await poll.PollOnceAsync(_lifetimeCts.Token).ConfigureAwait(true);
            if (!result.Success)
            {
                TrackTipLabel.Text = "追踪同步失败：" + result.Error;
                _pollTimer.Interval = TimeSpan.FromSeconds(IsVisible ? 15 : 60);
                return;
            }

            ApplyTrackedOrders(result.Orders);
            var intervalSec = PublisherPollService.HasActiveOrders(result.Orders) ? 2 : 12;
            if (!IsVisible) intervalSec = Math.Max(intervalSec, 60);
            _pollTimer.Interval = TimeSpan.FromSeconds(intervalSec);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            _polling = false;
        }
    }

    internal void ApplyTrackedOrders(IEnumerable<JsonObject>? orders)
    {
        _trackedOrders.Clear();
        if (orders is not null)
        {
            foreach (var o in orders)
            {
                _trackedOrders.Add((JsonObject)o.DeepClone());
            }
        }

        var activeCount = _trackedOrders.Count(o => PublisherPollService.ActiveStatuses.Contains(PublisherSubmitWorker.Text(o["status"])));
        NavTrackButton.Content = activeCount > 0 ? $"已提交追踪 ({activeCount})" : "已提交追踪";
        RenderTrackedOrders();
    }

    private void RenderTrackedOrders()
    {
        var filterKey = (TrackFilterCombo.SelectedItem as PublisherServiceOption)?.Key ?? "all";
        var rows = new List<PublisherTrackedOrderRow>();
        foreach (var o in _trackedOrders)
        {
            var formatted = PublisherWorkbenchLogic.FormatTrackedOrder(o);
            if (filterKey == "active" && !formatted.IsActive) continue;
            if (filterKey == "done" && formatted.IsActive) continue;
            rows.Add(formatted);
        }

        TrackGrid.ItemsSource = rows;
        TrackTipLabel.Text = $"共 {_trackedOrders.Count} 条记录（筛选后 {rows.Count} 条）；本机发出的订单均在此实时追踪。";
    }

    private async void OnCancelTrackedOrderClick(object sender, RoutedEventArgs e)
    {
        if (_session.Client is null || sender is not Button btn || btn.DataContext is not PublisherTrackedOrderRow row || !row.CanCancel)
        {
            return;
        }

        var question = $"确认取消订单 #{row.OrderId}？";
        if (string.Equals(row.Status, "printing", StringComparison.OrdinalIgnoreCase))
        {
            question += "\n\n目标主机可能已经开始打印：取消不一定能阻止出纸。";
        }

        if (AppMessageBox.Show(this, question, "取消订单", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
        {
            return;
        }

        try
        {
            await _session.Client.CancelAsync(row.OrderId, _lifetimeCts.Token).ConfigureAwait(true);
            await PollTrackerOnceAsync().ConfigureAwait(true);
        }
        catch (PublisherException exception)
        {
            AppMessageBox.Show(this, exception.Message, "取消失败", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();
}
