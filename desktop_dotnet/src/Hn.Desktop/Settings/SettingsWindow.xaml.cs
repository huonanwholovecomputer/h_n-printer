using System.Globalization;
using System.IO;
using System.Text.Json.Nodes;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Hn.Desktop.Preferences;
using Hn.Persistence;

namespace Hn.Desktop.Settings;

/// <summary>
/// W1 设置页（print_config.json 的纸张/缩放/空白拆单/大作业守护）。
///   · 读取走 PrintConfigStore（保真文档），显示走 PrintConfigSettings（与 Python master 同口径归一）；
///   · 事件处理只把用户实际改动的控件加入 dirty 集合；初始化期间的赋值不标脏；
///   · 保存时只写 dirty 键；灰掉的缩放百分比不写回（硬规矩 8）；未改动任何键时不写盘；
///   · 保存走 PrintConfigStore.Save（.bak 备份 + 原子写）；坏配置在打开时即报错、不覆盖。
/// </summary>
public partial class SettingsWindow : Window
{
    private readonly string _configPath;
    private PrintConfigDocument _document;
    private readonly PrintConfigSettings _loaded;
    private readonly HashSet<string> _dirty = new(StringComparer.Ordinal);
    private bool _initializing = true;
    private bool _startupDirty;
    private bool _startupInitialChecked;
    private bool _closeConfirmed;
    private int _currentPage;
    private DefaultTaskOptionsWindow? _embeddedDefaultTask;
    private PrinterProfilesWindow? _embeddedProfiles;
    private static readonly string[] NavTitles =
    {
        "常规", "云端连接", "默认任务参数", "打印缩放", "空白页率拆单", "大作业保护", "打印速度", "打印机双面能力",
    };

    /// <summary>由主窗口注入：打开暂停接单时段窗（设置窗内按钮）。</summary>
    public Action? OpenPauseSchedule { get; set; }

    /// <summary>由主窗口注入：打开默认任务参数窗。</summary>
    public Action? OpenDefaultTaskOptions { get; set; }

    /// <summary>由主窗口注入：打开双面能力/速度标定窗。</summary>
    public Action? OpenPrinterProfiles { get; set; }

    /// <summary>由主窗口注入：设置保存（含「应用」和「确认」）后即时生效回调。</summary>
    public Func<IReadOnlyList<string>, Task>? OnSettingsApplied { get; set; }

    /// <summary>由主窗口注入：查询当前云端实时连接状态（文案、是否正在运行）。</summary>
    public Func<(string StatusText, bool IsRunning)>? GetCloudConnectionState { get; set; }

    /// <summary>由主窗口注入：切换连接/断开云端。</summary>
    public Func<Task>? OnToggleCloudConnection { get; set; }

    /// <summary>由主窗口注入：重新签发本机设备 token。</summary>
    public Func<Task<(bool Success, string Message)>>? OnReissueDeviceToken { get; set; }

    /// <summary>上次保存实际写入的键（未改动时为空）。</summary>
    public IReadOnlyList<string> WrittenKeys { get; private set; } = Array.Empty<string>();

    /// <summary>保存后是否实际写过文件（false = 未改动、未写盘）。</summary>
    public bool SavedAny => WrittenKeys.Count > 0;

    /// <summary>本次保存是否成功写入了开机启动项。</summary>
    public bool StartupChanged { get; private set; }

    /// <summary>恢复默认前的确认（测试可注入；默认弹主题化确认框，默认按钮为「取消」）。</summary>
    internal Func<string, bool>? ConfirmResetHandler { get; set; }

    /// <summary>关闭/取消/Esc 时存在未保存修改的确认（测试可注入；默认弹「保存并关闭/不保存/取消」三选一）。</summary>
    internal Func<IReadOnlyList<string>, SettingsUnsavedChoice>? ConfirmUnsavedCloseHandler { get; set; }

    /// <summary>测试用：读取第 2 页内嵌的默认任务参数表单。</summary>
    internal DefaultTaskOptionsWindow? DefaultTaskForTest => _embeddedDefaultTask;

    /// <summary>测试用：读取第 6/7 页内嵌的打印队列档案表单。</summary>
    internal PrinterProfilesWindow? ProfilesForTest => _embeddedProfiles;

    public SettingsWindow() : this(AppPaths.PrintConfigPath, 0)
    {
    }

    public SettingsWindow(string configPath, int initialPage = 0)
    {
        _configPath = Path.GetFullPath(configPath);
        InitializeComponent();
        _document = PrintConfigStore.Read(_configPath);
        _loaded = PrintConfigSettings.Read(_document);
        PopulateFrom(_loaded);
        EmbedDefaultTaskPanel();
        EmbedProfilesPanel();
        SelectPage(initialPage);
        UpdateSummaryTexts();
        RefreshProfileSummaries();
        Loaded += (_, _) => RefreshCloudLiveStatus();
    }

    /// <summary>把原「默认任务参数」独立窗的内容内嵌到第 2 页（隐藏其标题与底部按钮，保存交给设置窗统一处理）。</summary>
    private void EmbedDefaultTaskPanel()
    {
        try
        {
            var embedded = new DefaultTaskOptionsWindow(_configPath);
            if (embedded.Content is not Grid root) return;
            if (root.Children.Count >= 3)
            {
                if (root.Children[0] is UIElement header) header.Visibility = Visibility.Collapsed;
                if (root.Children[2] is UIElement footer) footer.Visibility = Visibility.Collapsed;
            }

            embedded.Content = null;
            root.Margin = new Thickness(0);
            DefaultTaskHost.Content = root;
            _embeddedDefaultTask = embedded;
            embedded.FormStateChanged += OnEmbeddedFormStateChanged;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            DefaultTaskHost.Content = new TextBlock
            {
                Text = "内嵌默认任务参数表单失败（" + exception.Message + "）；可点上方「在独立窗口打开…」编辑。",
                TextWrapping = TextWrapping.Wrap,
            };
        }
    }

    /// <summary>把「双面能力与速度标定」独立窗的档案表单内嵌到第 6/7 页（打印速度与双面能力共用同一表单）。</summary>
    private void EmbedProfilesPanel()
    {
        try
        {
            var embedded = new PrinterProfilesWindow(_configPath);
            if (embedded.Content is not Grid root) return;
            if (root.Children.Count >= 3)
            {
                if (root.Children[0] is UIElement header) header.Visibility = Visibility.Collapsed;
                if (root.Children[2] is UIElement footer) footer.Visibility = Visibility.Collapsed;
            }

            embedded.Content = null;
            root.Margin = new Thickness(0);
            ProfilesHost.Content = root;
            _embeddedProfiles = embedded;
            if (_currentPage == 6) embedded.ShowEmbeddedSections("speed");
            else if (_currentPage == 7) embedded.ShowEmbeddedSections("capability");
            embedded.FormStateChanged += OnEmbeddedFormStateChanged;
            ProfilesEmbedErrorText.Visibility = Visibility.Collapsed;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or InvalidOperationException)
        {
            ProfilesEmbedErrorText.Text = "内嵌双面能力与速度标定表单失败（" + exception.Message + "）；可点上方「在独立窗口打开…」编辑。";
            ProfilesEmbedErrorText.Visibility = Visibility.Visible;
        }
    }

    private void PopulateFrom(PrintConfigSettings settings)
    {
        _initializing = true;
        try
        {
            PaperSizeBox.ItemsSource = PrintConfigSettings.PaperSizes;
            PaperSizeBox.SelectedItem = settings.PaperSize;
            ScaleModeBox.SelectedValuePath = "Tag";
            ScaleModeBox.SelectedValue = settings.ScaleMode;
            ScalePercentBox.Text = settings.ScalePercent.ToString(CultureInfo.InvariantCulture);
            ScalePercentBox.IsEnabled = settings.ScaleMode == PrintConfigSettings.ScalePercentMode;
            ScalePercentLabel.IsEnabled = ScalePercentBox.IsEnabled;
            BlankSplitAskBox.IsChecked = settings.BlankSplitAsk;
            BlankManualBox.Text = settings.BlankSplitThresholdManual.ToString("0.####", CultureInfo.InvariantCulture);
            BlankAutoBox.Text = settings.BlankSplitThresholdAuto.ToString("0.####", CultureInfo.InvariantCulture);
            BlankMinBlanksBox.Text = settings.BlankSplitMinBlanks.ToString(CultureInfo.InvariantCulture);
            ChunkSidesBox.Text = settings.BigJobChunkSides.ToString(CultureInfo.InvariantCulture);
            ChunkThresholdBox.Text = settings.BigJobChunkThreshold.ToString(CultureInfo.InvariantCulture);
            ChunkPauseBox.Text = settings.BigJobChunkPauseMs.ToString(CultureInfo.InvariantCulture);
            HealthGateBox.IsChecked = settings.PrinterHealthGate;
            StartupCheckBox.IsChecked = StartupRegistration.IsEnabledFor(StartupRegistration.CurrentExecutablePath());
            _startupInitialChecked = StartupCheckBox.IsChecked == true;
            SilentStartCheckBox.IsChecked = _document.Root["silent_start"] is JsonValue sv && sv.TryGetValue<bool>(out var silentOn) && silentOn;
            UpdateSilentStartEnabled();

            // 云端连接页（print_config.json 顶层 cloud_* 键；设备令牌只读展示不回写）。
            string Str(string key) => _document.Root[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";
            bool Bool(string key, bool fallback = false) => _document.Root[key] is JsonValue v && v.TryGetValue<bool>(out var b) ? b : fallback;
            var cloudOn = Bool("cloud_enabled");
            CloudEnabledCheck.IsChecked = cloudOn;
            CloudApiUrlBox.Text = Str("cloud_api_url");
            CloudWsUrlBox.Text = Str("cloud_ws_url");
            var tok = Str("cloud_token");
            CloudTokenBox.Text = tok;
            CloudTokenPasswordBox.Password = tok;
            CloudOwnerNameBox.Text = Str("cloud_owner_name");
            CloudTakeOrdersCheck.IsChecked = Bool("cloud_take_orders");
            CloudConvertWorkerCheck.IsChecked = Bool("cloud_convert_worker", fallback: true);
            CloudTakeOrdersCheck.IsEnabled = cloudOn;
            CloudConvertWorkerCheck.IsEnabled = cloudOn;
            RefreshDeviceTokenHint();
            CloudPauseSummaryText.Text = "当前接单状态：" + OrderSchedule.DescribeState(CloudOrderScheduleStore.Read(_document), DateTime.Now);
        }
        finally
        {
            _initializing = false;
        }

        UpdateDirtyHint();
    }

    private void RefreshDeviceTokenHint()
    {
        var devTok = _document.Root["cloud_device_token"] is JsonValue v && v.TryGetValue<string>(out var s) ? s.Trim() : "";
        CloudDeviceTokenText.Text = devTok.Length > 0
            ? "本机设备令牌（cloud_device_token）：已配置；修改主令牌时自动清除以便重新签发。"
            : "本机设备令牌（cloud_device_token）：未配置；首次认证或点右侧按钮可签发。";
    }

    internal void RefreshCloudLiveStatus()
    {
        if (GetCloudConnectionState is null)
        {
            CloudToggleConnectButton.Visibility = Visibility.Collapsed;
            CloudLiveStatusText.Text = "";
            return;
        }
        var (text, running) = GetCloudConnectionState();
        CloudLiveStatusText.Text = text;
        CloudToggleConnectButton.Visibility = Visibility.Visible;
        CloudToggleConnectButton.Content = running ? "断开云端" : "连接云端";
    }

    private void UpdateSummaryTexts()
    {
        DeviceInfoText.Text = $"设备名：{Environment.MachineName}　用户：{Environment.UserName}　数据目录：{Path.GetDirectoryName(_configPath)}";
        try
        {
            var options = DefaultTaskOptions.Read(_document);
            var colorLabel = Hn.Core.Printing.ColorModes.Normalize(options.ColorMode) switch
            {
                Hn.Core.Printing.ColorModes.Color => "彩色",
                Hn.Core.Printing.ColorModes.Bw => "纯黑白",
                _ => "灰度",
            };
            DefaultTaskSummaryText.Text = $"当前默认：单/双面 {options.Duplex} · 双面模式 {(options.DuplexMode.Length > 0 ? options.DuplexMode : "自动")} · 颜色 {colorLabel} · 每版 {options.PagesPerSheet} 页 · {(options.Collate ? "对照" : "非对照")} · Markdown 引擎 {options.MdEngine} · 图片方向 {options.ImageOrientation} · 表格缩放 {options.Fit}";
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or ArgumentException)
        {
            DefaultTaskSummaryText.Text = "读取默认任务参数失败：" + exception.Message;
        }

        SpeedSummaryText.Text = "当前速度样本保存在同目录的 printer_profiles.json；打开标定窗口可查看每个打印队列的速度样本、首趟预估与释放比例。";
        CapabilitySummaryText.Text = "双面能力三态与来源（人工/探测）按打印队列记录在 printer_profiles.json；打开窗口可查看与修改。";
    }

    private void SelectPage(int page)
    {
        _currentPage = Math.Clamp(page, 0, 7);
        if (_currentPage is 6 or 7) RefreshProfileSummaries();
        // 6 打印速度与 7 打印机双面能力共用内嵌的「双面能力与速度标定」整页档案表单。
        // 注意：两页引用同一个 PageProfiles，不能按索引逐个赋可见性（后一项会把前一项刚设的 Visible 覆盖成 Collapsed）；
        // 必须先取出当前激活页，再按控件引用比较决定显隐。
        FrameworkElement[] pages = { PageGeneral, PageCloud, PageDefaultTask, PageScale, PageBlankSplit, PageBigJob, PageProfiles, PageProfiles };
        var activePage = pages[_currentPage];
        for (var i = 0; i < pages.Length; i++)
        {
            pages[i].Visibility = ReferenceEquals(pages[i], activePage) ? Visibility.Visible : Visibility.Collapsed;
        }

        // 6 打印速度与 7 打印机双面能力虽然共用同一份档案编辑器，但各自只展示/校验对应分区，
        // 标题、说明与可用按钮也随页变化，避免「两个入口打开却是同一个界面」。
        if (_currentPage == 6)
        {
            _embeddedProfiles?.ShowEmbeddedSections("speed");
            ProfilesPageTitle.Text = "打印速度（按打印队列档案）";
            ProfilesPageDescription.Text = "按打印队列维护速度 A / B、第 2 趟闸门比例、翻页准备秒，以及攒批容量、提醒与下一单前闸门等运行行为；只写改动项，档案存于同目录 printer_profiles.json。";
            OpenProfilesWindowButton.Content = "打开完整档案窗口（速度与双面能力）…";
            CalibrationWizardButton.Visibility = Visibility.Collapsed;
        }
        else if (_currentPage == 7)
        {
            _embeddedProfiles?.ShowEmbeddedSections("capability");
            ProfilesPageTitle.Text = "打印机双面能力（按打印队列）";
            ProfilesPageDescription.Text = "按打印队列维护自动双面人工结论、手动双面开关、第 1 趟页序与第 2 趟逆序 / 旋转补偿；只写改动项，档案存于同目录 printer_profiles.json。";
            OpenProfilesWindowButton.Content = "打开完整档案窗口（速度与双面能力）…";
            CalibrationWizardButton.Visibility = Visibility.Visible;
        }

        var navs = new[] { Nav0, Nav1, Nav2, Nav3, Nav4, Nav5, Nav6, Nav7 };
        var accent = TryFindResource("SettingsNavSelectedBackgroundBrush") as Brush;
        var accentForeground = TryFindResource("SettingsNavSelectedForegroundBrush") as Brush;
        var normalForeground = TryFindResource("ForegroundBrush") as Brush;
        for (var i = 0; i < navs.Length; i++)
        {
            var selected = i == _currentPage;
            navs[i].Background = selected && accent is not null ? accent : Brushes.Transparent;
            navs[i].Foreground = selected && accentForeground is not null
                ? accentForeground
                : normalForeground ?? Brushes.Black;
            navs[i].FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal;
            if (FindNavIcon(navs[i]) is { } icon)
            {
                icon.SetResourceReference(
                    System.Windows.Shapes.Shape.StrokeProperty,
                    selected ? "SettingsNavSelectedForegroundBrush" : "IconForegroundBrush");
            }
        }

        UpdateResetPageState();
        UpdateNavDirtyMarkers();
    }

    /// <summary>
    /// 底栏「已修改 N 项」：逐个字段对照已保存值累计（含内嵌默认任务参数/打印队列档案），不按页粗略计 1；
    /// 改回原值、灰控件不计，非法数字视为已修改。
    /// </summary>
    private int CountDirtyFields()
    {
        var count = 0;
        var saved = PrintConfigSettings.Read(_document);

        // 常规：开机启动（相对打开时注册表状态）+ 静默启动（仅开机自启开启时生效）
        if ((StartupCheckBox.IsChecked == true) != _startupInitialChecked) count++;
        var savedSilent = _document.Root["silent_start"] is JsonValue silentValue
                          && silentValue.TryGetValue<bool>(out var silentOn)
                          && silentOn;
        if (SilentStartCheckBox.IsEnabled && (SilentStartCheckBox.IsChecked == true) != savedSilent) count++;

        count += CountCloudDirtyFields();

        // 打印缩放：纸张 / 缩放模式 /（自定义模式下的）百分比
        var paper = PaperSizeBox.SelectedItem as string ?? saved.PaperSize;
        if (paper != saved.PaperSize) count++;
        var mode = ScaleModeBox.SelectedValue as string ?? saved.ScaleMode;
        if (mode != saved.ScaleMode) count++;
        if (mode == PrintConfigSettings.ScalePercentMode
            && (!int.TryParse(ScalePercentBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var scalePercent)
                || scalePercent != saved.ScalePercent))
        {
            count++;
        }

        // 空白页率拆单：4 个字段
        if ((BlankSplitAskBox.IsChecked == true) != saved.BlankSplitAsk) count++;
        if (!TryParseDouble(BlankManualBox.Text, out var manual) || Math.Abs(manual - saved.BlankSplitThresholdManual) > 1e-9) count++;
        if (!TryParseDouble(BlankAutoBox.Text, out var auto) || Math.Abs(auto - saved.BlankSplitThresholdAuto) > 1e-9) count++;
        if (!int.TryParse(BlankMinBlanksBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var minBlanks)
            || minBlanks != saved.BlankSplitMinBlanks) count++;

        // 大作业保护：4 个字段
        if (!int.TryParse(ChunkSidesBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var chunkSides)
            || chunkSides != saved.BigJobChunkSides) count++;
        if (!int.TryParse(ChunkThresholdBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var chunkThreshold)
            || chunkThreshold != saved.BigJobChunkThreshold) count++;
        if (!int.TryParse(ChunkPauseBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var chunkPause)
            || chunkPause != saved.BigJobChunkPauseMs) count++;
        if ((HealthGateBox.IsChecked == true) != saved.PrinterHealthGate) count++;

        count += _embeddedDefaultTask?.CountUnsavedChanges() ?? 0;
        count += _embeddedProfiles?.CountUnsavedChanges() ?? 0;
        return count;
    }

    private int CountCloudDirtyFields()
    {
        string Str(string key) => _document.Root[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : string.Empty;
        bool Bool(string key, bool fallback = false) => _document.Root[key] is JsonValue v && v.TryGetValue<bool>(out var b) ? b : fallback;
        var count = 0;
        if ((CloudEnabledCheck.IsChecked == true) != Bool("cloud_enabled")) count++;
        if ((CloudApiUrlBox.Text ?? string.Empty).Trim().TrimEnd('/') != Str("cloud_api_url").Trim().TrimEnd('/')) count++;
        if ((CloudWsUrlBox.Text ?? string.Empty).Trim().TrimEnd('/') != Str("cloud_ws_url").Trim().TrimEnd('/')) count++;
        if ((CloudTokenBox.Text ?? string.Empty).Trim() != Str("cloud_token").Trim()) count++;
        if ((CloudOwnerNameBox.Text ?? string.Empty).Trim() != Str("cloud_owner_name").Trim()) count++;
        if ((CloudTakeOrdersCheck.IsChecked == true) != Bool("cloud_take_orders")) count++;
        if ((CloudConvertWorkerCheck.IsChecked == true) != Bool("cloud_convert_worker", true)) count++;
        return count;
    }

    private static System.Windows.Shapes.Path? FindNavIcon(Button button) =>
        button.Content is StackPanel panel
        && panel.Children.Count > 0
        && panel.Children[0] is Viewbox box
        && box.Child is System.Windows.Shapes.Path path
            ? path
            : null;

    /// <summary>诊断渲染用：切换到指定分类页后 Measure/Render。</summary>
    internal void ShowPageForRender(int page) => SelectPage(page);

    private void OnNavClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button button && int.TryParse(button.Tag as string, out var page)) SelectPage(page);
    }

    private void OnCloudFieldChanged(object sender, RoutedEventArgs e)
    {
        if (_initializing) return;
        if (ReferenceEquals(sender, CloudEnabledCheck))
        {
            var on = CloudEnabledCheck.IsChecked == true;
            CloudTakeOrdersCheck.IsEnabled = on;
            CloudConvertWorkerCheck.IsEnabled = on;
            MarkDirty("cloud_enabled");
        }
        else if (ReferenceEquals(sender, CloudTakeOrdersCheck))
        {
            MarkDirty("cloud_take_orders");
        }
        else if (ReferenceEquals(sender, CloudConvertWorkerCheck))
        {
            MarkDirty("cloud_convert_worker");
        }
    }

    private void OnCloudFieldChanged(object sender, TextChangedEventArgs e)
    {
        if (_initializing) return;
        if (ReferenceEquals(sender, CloudTokenBox))
        {
            if (CloudTokenPasswordBox.Password != CloudTokenBox.Text)
            {
                _initializing = true;
                try { CloudTokenPasswordBox.Password = CloudTokenBox.Text; }
                finally { _initializing = false; }
            }
            MarkDirty("cloud_token");
            return;
        }

        var key = ReferenceEquals(sender, CloudApiUrlBox) ? "cloud_api_url"
            : ReferenceEquals(sender, CloudWsUrlBox) ? "cloud_ws_url"
            : "cloud_owner_name";
        MarkDirty(key);
    }

    private void OnCloudTokenPasswordChanged(object sender, RoutedEventArgs e)
    {
        if (_initializing) return;
        if (CloudTokenBox.Text != CloudTokenPasswordBox.Password)
        {
            _initializing = true;
            try { CloudTokenBox.Text = CloudTokenPasswordBox.Password; }
            finally { _initializing = false; }
        }
        MarkDirty("cloud_token");
    }

    private void OnShowCloudTokenToggled(object sender, RoutedEventArgs e)
    {
        var show = ShowCloudTokenCheck.IsChecked == true;
        CloudTokenBox.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        CloudTokenPasswordBox.Visibility = show ? Visibility.Collapsed : Visibility.Visible;
    }

    private async void OnCloudToggleConnectClick(object sender, RoutedEventArgs e)
    {
        if (OnToggleCloudConnection is null) return;
        CloudToggleConnectButton.IsEnabled = false;
        try
        {
            await OnToggleCloudConnection().ConfigureAwait(true);
            RefreshCloudLiveStatus();
        }
        finally
        {
            CloudToggleConnectButton.IsEnabled = true;
        }
    }

    private async void OnReissueDeviceTokenClick(object sender, RoutedEventArgs e)
    {
        if (OnReissueDeviceToken is null)
        {
            AppMessageBox.Show(this, "请先保存有效的云端配置并连接后再重新签发。", "重新签发本机 token", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (AppMessageBox.Show(this, "重新签发本机设备 token 后，旧 token 将立即失效并重新建立云端连接。是否继续？",
                "重新签发本机 token", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
        {
            return;
        }
        ReissueDeviceTokenButton.IsEnabled = false;
        try
        {
            var (ok, message) = await OnReissueDeviceToken().ConfigureAwait(true);
            _document = PrintConfigStore.Read(_configPath);
            RefreshDeviceTokenHint();
            RefreshCloudLiveStatus();
            AppMessageBox.Show(this, message, "重新签发本机 token", MessageBoxButton.OK, ok ? MessageBoxImage.Information : MessageBoxImage.Warning);
        }
        finally
        {
            ReissueDeviceTokenButton.IsEnabled = true;
        }
    }

    private void OnOpenPauseScheduleClick(object sender, RoutedEventArgs e)
    {
        if (OpenPauseSchedule is null)
        {
            AppMessageBox.Show(this, "请在主窗口 选项 → 暂停接单时段… 设置。", "暂停接单时段", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        OpenPauseSchedule();
        CloudPauseSummaryText.Text = "当前接单状态：" + OrderSchedule.DescribeState(CloudOrderScheduleStore.Read(PrintConfigStore.Read(_configPath)), DateTime.Now);
    }

    private void OnOpenDefaultTaskClick(object sender, RoutedEventArgs e)
    {
        if (OpenDefaultTaskOptions is null)
        {
            AppMessageBox.Show(this, "请在主窗口 帮助 → 开发与预演 → 默认任务参数… 打开。", "默认任务参数", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        OpenDefaultTaskOptions();
        UpdateSummaryTexts();
    }

    private void OnOpenPrinterProfilesClick(object sender, RoutedEventArgs e)
    {
        if (OpenPrinterProfiles is null)
        {
            AppMessageBox.Show(this, "请在主窗口 帮助 → 开发与预演 → 双面能力与速度标定… 打开。", "双面能力与速度标定", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        OpenPrinterProfiles();
        RefreshProfileSummaries();
    }

    private void OnCalibrationWizardClick(object sender, RoutedEventArgs e)
    {
        var wizard = new Hn.Desktop.Interaction.PrinterCalibrationWizardDialog(_configPath, RebuildEmbeddedProfiles) { Owner = this };
        wizard.ShowDialog();
    }

    /// <summary>实机验证写入档案后重建内嵌档案表单（丢弃尚未保存的旧控件状态，显示最新磁盘档案）。</summary>
    private void RebuildEmbeddedProfiles()
    {
        ProfilesHost.Content = null;
        _embeddedProfiles = null;
        EmbedProfilesPanel();
        RefreshProfileSummaries();
    }

    private List<string> EffectiveDirtyKeys()
    {
        var keys = _dirty.ToList();
        if (!ScalePercentBox.IsEnabled)
        {
            // 灰控件不回写：即使之前改过缩放百分比，切到非自定义缩放后也不写。
            keys.Remove(SettingKeys.ScalePercent);
        }

        if (!SilentStartCheckBox.IsEnabled)
        {
            // 未勾选开机自启时「静默启动」置灰不可用，灰控件不回写。
            keys.Remove("silent_start");
        }

        return keys;
    }

    private void MarkDirty(string key)
    {
        if (_initializing)
        {
            return;
        }

        _dirty.Add(key);
        UpdateDirtyHint();
    }

    private void UpdateDirtyHint()
    {
        var total = CountDirtyFields();
        FooterHint.Text = total == 0
            ? "保存前会备份为 print_config.json.bak，再原子写入；未改动的项不写回。"
            : $"已修改 {total} 项；只保存这些修改项（保存前备份为 print_config.json.bak）。";
        UpdateResetPageState();
        UpdateNavDirtyMarkers();
    }

    private void OnPaperSizeChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e) => MarkDirty(SettingKeys.PaperSize);

    private void OnScaleModeChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (_initializing)
        {
            return;
        }

        MarkDirty(SettingKeys.ScaleMode);
        var mode = ScaleModeBox.SelectedValue as string;
        ScalePercentBox.IsEnabled = mode == PrintConfigSettings.ScalePercentMode;
        ScalePercentLabel.IsEnabled = ScalePercentBox.IsEnabled;
        UpdateDirtyHint();
    }

    private void OnScalePercentChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        if (!ScalePercentBox.IsEnabled)
        {
            return;
        }

        MarkDirty(SettingKeys.ScalePercent);
    }

    private void OnBlankSplitAskChanged(object sender, RoutedEventArgs e) => MarkDirty(SettingKeys.BlankSplitAsk);

    private void OnBlankManualChanged(object sender, System.Windows.Controls.TextChangedEventArgs e) => MarkDirty(SettingKeys.BlankSplitThresholdManual);

    private void OnBlankAutoChanged(object sender, System.Windows.Controls.TextChangedEventArgs e) => MarkDirty(SettingKeys.BlankSplitThresholdAuto);

    private void OnBlankMinBlanksChanged(object sender, System.Windows.Controls.TextChangedEventArgs e) => MarkDirty(SettingKeys.BlankSplitMinBlanks);

    private void OnChunkSidesChanged(object sender, System.Windows.Controls.TextChangedEventArgs e) => MarkDirty(SettingKeys.BigJobChunkSides);

    private void OnChunkThresholdChanged(object sender, System.Windows.Controls.TextChangedEventArgs e) => MarkDirty(SettingKeys.BigJobChunkThreshold);

    private void OnChunkPauseChanged(object sender, System.Windows.Controls.TextChangedEventArgs e) => MarkDirty(SettingKeys.BigJobChunkPauseMs);

    private void OnHealthGateChanged(object sender, RoutedEventArgs e) => MarkDirty(SettingKeys.PrinterHealthGate);

    private void OnStartupChanged(object sender, RoutedEventArgs e)
    {
        UpdateSilentStartEnabled();
        if (_initializing)
        {
            return;
        }

        _startupDirty = true;
        UpdateDirtyHint();
    }

    private void OnSilentStartChanged(object sender, RoutedEventArgs e)
    {
        if (_initializing || !SilentStartCheckBox.IsEnabled) return;
        MarkDirty("silent_start");
    }

    /// <summary>静默启动只在开机自启开启时有意义：未勾选开机自启时禁用复选框并灰显说明。</summary>
    private void UpdateSilentStartEnabled()
    {
        var enabled = StartupCheckBox.IsChecked == true;
        SilentStartCheckBox.IsEnabled = enabled;
        if (SilentStartHint is not null)
        {
            SilentStartHint.IsEnabled = enabled;
            SilentStartHint.SetResourceReference(
                System.Windows.Controls.TextBlock.ForegroundProperty,
                enabled ? "SubtleForegroundBrush" : "DisabledForegroundBrush");
        }
    }

    private void ApplyStartupSetting()
    {
        if (!_startupDirty)
        {
            return;
        }

        try
        {
            StartupRegistration.SetEnabled(StartupCheckBox.IsChecked == true, StartupRegistration.CurrentExecutablePath());
            _startupDirty = false;
            _startupInitialChecked = StartupCheckBox.IsChecked == true;
            StartupChanged = true;
        }
        catch (Exception exception)
        {
            throw new InvalidOperationException("配置已保存，但开机启动设置失败：" + exception.Message);
        }
    }

    private bool TryBuildEditedSettings(out PrintConfigSettings edited, out string error)
    {
        edited = _loaded;
        error = string.Empty;

        var paper = PaperSizeBox.SelectedItem as string ?? _loaded.PaperSize;
        var mode = ScaleModeBox.SelectedValue as string ?? _loaded.ScaleMode;

        var percent = _loaded.ScalePercent;
        if (ScalePercentBox.IsEnabled
            && !int.TryParse(ScalePercentBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out percent))
        {
            error = "缩放百分比必须是整数（10 到 400）。";
            return false;
        }

        var (normalizedMode, normalizedPercent) = PrintConfigNormalizer.NormalizeScale(
            JsonValue.Create(mode), JsonValue.Create(percent));

        if (!TryParseDouble(BlankManualBox.Text, out var manual))
        {
            error = "手动双面空白率阈值必须是数字。";
            return false;
        }

        if (!TryParseDouble(BlankAutoBox.Text, out var auto))
        {
            error = "自动双面空白率阈值必须是数字。";
            return false;
        }

        if (!int.TryParse(BlankMinBlanksBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var minBlanks))
        {
            error = "空白页张数阈值必须是整数（0 到 999）。";
            return false;
        }

        if (!int.TryParse(ChunkSidesBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var sides)
            || !int.TryParse(ChunkThresholdBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var threshold)
            || !int.TryParse(ChunkPauseBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var pause))
        {
            error = "大作业守护的每块面数、触发阈值、块间停顿都必须是整数。";
            return false;
        }

        var healthGate = HealthGateBox.IsChecked == true;
        var (normalizedSides, normalizedThreshold, normalizedPause, normalizedHealth) = PrintConfigNormalizer.NormalizeBigJobGuard(
            JsonValue.Create(sides), JsonValue.Create(threshold), JsonValue.Create(pause), JsonValue.Create(healthGate));

        edited = _loaded with
        {
            PaperSize = PrintConfigNormalizer.NormalizePaperSize(JsonValue.Create(paper)),
            ScaleMode = normalizedMode,
            ScalePercent = normalizedPercent,
            BlankSplitAsk = BlankSplitAskBox.IsChecked == true,
            BlankSplitThresholdManual = PrintConfigNormalizer.NormalizeBlankSplitThreshold(JsonValue.Create(manual), autoDuplex: false),
            BlankSplitThresholdAuto = PrintConfigNormalizer.NormalizeBlankSplitThreshold(JsonValue.Create(auto), autoDuplex: true),
            BlankSplitMinBlanks = PrintConfigNormalizer.NormalizeBlankSplitMinBlanks(JsonValue.Create(minBlanks)),
            BigJobChunkSides = normalizedSides,
            BigJobChunkThreshold = normalizedThreshold,
            BigJobChunkPauseMs = normalizedPause,
            PrinterHealthGate = normalizedHealth,
        };
        return true;
    }

    private static bool TryParseDouble(string text, out double value) =>
        double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out value)
        && !double.IsNaN(value) && !double.IsInfinity(value);

    /// <summary>「确认」：保存所有页中改动过的设置项（含内嵌默认任务参数/打印队列档案与开机启动）并关闭设置窗。</summary>
    private void OnConfirmClick(object sender, RoutedEventArgs e) => ConfirmAndSaveAndClose();

    private void ConfirmAndSaveAndClose()
    {
        try
        {
            var written = new List<string>();
            written.AddRange(SaveDirtySettings());
            if (_embeddedDefaultTask is not null)
            {
                written.AddRange(_embeddedDefaultTask.SaveDirtyOptions());
            }

            if (_embeddedProfiles is not null)
            {
                written.AddRange(_embeddedProfiles.SaveDirtyProfiles().Select(k => "profiles:" + k));
            }

            WrittenKeys = written;
            ApplyStartupSetting();
            CloseWithResult(true);
        }
        catch (InvalidOperationException exception)
        {
            AppMessageBox.Show(this, exception.Message, "设置", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or NotSupportedException)
        {
            AppMessageBox.Show(this, "保存设置失败（原文件已保留）：" + exception.Message, "设置", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void CloseWithResult(bool result)
    {
        _closeConfirmed = true;
        try
        {
            DialogResult = result;
        }
        catch (InvalidOperationException)
        {
            // 非模态/测试宿主没有 DialogResult：直接关闭。
            Close();
        }
    }

    /// <summary>
    /// 核心保存逻辑（不碰 DialogResult/不弹框，供按钮与自动化探针共用）：
    /// 校验并归一 → 仅按 dirty 键写回 → 备份 + 原子保存；校验失败抛 InvalidOperationException(中文提示)。
    /// </summary>
    internal IReadOnlyList<string> SaveDirtySettings(ISet<string>? onlyKeys = null)
    {
        if (!TryBuildEditedSettings(out var edited, out var error))
        {
            throw new InvalidOperationException(error);
        }

        var keys = EffectiveDirtyKeys();
        if (onlyKeys is not null) keys = keys.Where(onlyKeys.Contains).ToList();
        if (keys.Count == 0)
        {
            WrittenKeys = Array.Empty<string>();
            return WrittenKeys;
        }

        // 内嵌页或独立窗口可能已先写过配置：写盘前重读最新文档，只把本次脏键叠加到最新内容上。
        _document = PrintConfigStore.Read(_configPath);

        // 云端连接页：写入顶层 cloud_* 键（启用时做地址/令牌的最低校验；不触碰 cloud_device_token）。
        var cloudKeys = keys.Where(k => k.StartsWith("cloud_", StringComparison.Ordinal)).ToList();
        if (cloudKeys.Count > 0)
        {
            var enabled = CloudEnabledCheck.IsChecked == true;
            var api = (CloudApiUrlBox.Text ?? "").Trim().TrimEnd('/');
            var token = (CloudTokenBox.Text ?? "").Trim();
            var hasDeviceToken = _document.Root["cloud_device_token"] is JsonValue dv && dv.TryGetValue<string>(out var ds) && !string.IsNullOrWhiteSpace(ds);
            if (enabled && (!Uri.TryCreate(api, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)))
            {
                throw new InvalidOperationException("启用云端需要填写有效的服务器地址（http:// 或 https:// 开头）。");
            }

            if (enabled && token.Length == 0 && !hasDeviceToken)
            {
                throw new InvalidOperationException("启用云端需要填写访问令牌（cloud_token），或先完成一次设备令牌签发。");
            }
        }

        var silentKeys = keys.Where(k => string.Equals(k, "silent_start", StringComparison.Ordinal)).ToList();
        var written = PrintConfigSettingsWriter.ApplyTo(_document, edited, keys.Where(k => !k.StartsWith("cloud_", StringComparison.Ordinal) && !string.Equals(k, "silent_start", StringComparison.Ordinal)).ToList()).ToList();
        foreach (var key in cloudKeys)
        {
            _document.Root[key] = key switch
            {
                "cloud_enabled" => JsonValue.Create(CloudEnabledCheck.IsChecked == true),
                "cloud_take_orders" => JsonValue.Create(CloudTakeOrdersCheck.IsChecked == true),
                "cloud_convert_worker" => JsonValue.Create(CloudConvertWorkerCheck.IsChecked == true),
                "cloud_api_url" => JsonValue.Create((CloudApiUrlBox.Text ?? "").Trim().TrimEnd('/')),
                "cloud_ws_url" => JsonValue.Create((CloudWsUrlBox.Text ?? "").Trim().TrimEnd('/')),
                "cloud_token" => JsonValue.Create((CloudTokenBox.Text ?? "").Trim()),
                _ => JsonValue.Create((CloudOwnerNameBox.Text ?? "").Trim()),
            };
            written.Add(key);
        }
        if (cloudKeys.Contains("cloud_token", StringComparer.Ordinal))
        {
            // 主令牌变更后清掉旧的本机设备令牌，避免继续拿已失效凭据重连（对齐 Python _apply_cloud_settings）。
            _document.Root["cloud_device_token"] = JsonValue.Create("");
            written.Add("cloud_device_token");
        }

        foreach (var key in silentKeys)
        {
            _document.Root[key] = JsonValue.Create(SilentStartCheckBox.IsChecked == true);
            written.Add(key);
        }

        if (written.Count > 0)
        {
            PrintConfigStore.Save(_configPath, _document);
        }

        WrittenKeys = written;
        _dirty.ExceptWith(written.Where(k => !k.StartsWith("cloud_", StringComparison.Ordinal)));
        _dirty.ExceptWith(cloudKeys);
        UpdateDirtyHint();
        return WrittenKeys;
    }

    /// <summary>
    /// 刷新「恢复本页默认」：常规/默认任务参数/打印缩放/空白页率拆单/大作业保护，以及已选中打印队列档案的
    /// 打印速度/打印机双面能力页显示；云端连接（用户已填写的地址与令牌）没有出厂默认，隐藏该按钮。
    /// 当前页表单已是默认值时按钮灰显禁用。
    /// </summary>
    private void UpdateResetPageState()
    {
        var hasReset = _currentPage is 0 or 3 or 4 or 5
                       || (_currentPage == 2 && _embeddedDefaultTask is not null)
                       || (_currentPage is 6 or 7 && _embeddedProfiles is { HasSelectedProfile: true });
        ResetPageButton.Visibility = hasReset ? Visibility.Visible : Visibility.Collapsed;
        ResetPageButton.IsEnabled = hasReset && PageDiffersFromDefaults(_currentPage);
    }

    /// <summary>当前页表单的生效值是否偏离该页默认值（用于「恢复本页默认」可用态；非法数字视为偏离，便于用默认值恢复）。</summary>
    internal bool PageDiffersFromDefaults(int page) => page switch
    {
        0 => StartupCheckBox.IsChecked == true || (SilentStartCheckBox.IsEnabled && SilentStartCheckBox.IsChecked == true),
        2 => _embeddedDefaultTask is not null && _embeddedDefaultTask.DiffersFromDefaults(),
        3 => (PaperSizeBox.SelectedItem as string) != PrintConfigSettings.DefaultPaperSize
             || (ScaleModeBox.SelectedValue as string) != PrintConfigSettings.ScaleFit
             || ((ScaleModeBox.SelectedValue as string) == PrintConfigSettings.ScalePercentMode
                 && (!int.TryParse(ScalePercentBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var scalePercent)
                     || scalePercent != PrintConfigSettings.ScalePercentDefault)),
        4 => BlankSplitAskBox.IsChecked != true
             || !TryParseDouble(BlankManualBox.Text, out var manualThreshold)
             || Math.Abs(manualThreshold - PrintConfigSettings.BlankThresholdManualDefault) > 1e-9
             || !TryParseDouble(BlankAutoBox.Text, out var autoThreshold)
             || Math.Abs(autoThreshold - PrintConfigSettings.BlankThresholdAutoDefault) > 1e-9
             || !int.TryParse(BlankMinBlanksBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var minBlanks)
             || minBlanks != PrintConfigSettings.BlankSplitMinBlanksDefault,
        5 => !int.TryParse(ChunkSidesBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var chunkSides)
             || chunkSides != PrintConfigSettings.ChunkSidesDefault
             || !int.TryParse(ChunkThresholdBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var chunkThreshold)
             || chunkThreshold != PrintConfigSettings.ChunkThresholdDefault
             || !int.TryParse(ChunkPauseBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var chunkPause)
             || chunkPause != PrintConfigSettings.ChunkPauseDefault
             || HealthGateBox.IsChecked != true,
        6 => _embeddedProfiles is not null && _embeddedProfiles.SectionDiffersFromDefaults("speed"),
        7 => _embeddedProfiles is not null && _embeddedProfiles.SectionDiffersFromDefaults("capability"),
        _ => false,
    };

    private bool ConfirmReset(string message) =>
        ConfirmResetHandler is not null
            ? ConfirmResetHandler(message)
            : AppMessageBox.Show(this, message, "恢复本页默认", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;

    private void OnEmbeddedFormStateChanged()
    {
        UpdateDirtyHint();
    }

    /// <summary>
    /// 参照 Python 设置窗的“已修改”标记：某分类页当前值与已保存值不同时，在侧栏标题后点亮「●」；
    /// 改回原值、恢复默认回到已保存值、点击确认/应用落盘后自动熄灭。
    /// </summary>
    private void UpdateNavDirtyMarkers()
    {
        var labels = new[] { Nav0Text, Nav1Text, Nav2Text, Nav3Text, Nav4Text, Nav5Text, Nav6Text, Nav7Text };
        for (var i = 0; i < labels.Length; i++)
        {
            labels[i].Text = NavTitles[i] + (IsPageDirty(i) ? "  ●" : string.Empty);
        }
    }

    /// <summary>指定分类页是否存在未保存的修改（相对磁盘上已保存的值；嵌入页同样按当前表单比较）。</summary>
    internal bool IsPageDirty(int page)
    {
        if (page == 2) return _embeddedDefaultTask?.HasUnsavedChanges() ?? false;
        if (page == 6) return _embeddedProfiles?.HasUnsavedChanges("speed") ?? false;
        if (page == 7) return _embeddedProfiles?.HasUnsavedChanges("capability") ?? false;
        if (page == 0)
        {
            var savedSilent = _document.Root["silent_start"] is JsonValue silentValue
                              && silentValue.TryGetValue<bool>(out var silentOn)
                              && silentOn;
            return (StartupCheckBox.IsChecked == true) != _startupInitialChecked
                   || (SilentStartCheckBox.IsEnabled && (SilentStartCheckBox.IsChecked == true) != savedSilent);
        }

        if (page == 1) return CloudFieldsDifferFromDocument();
        var saved = PrintConfigSettings.Read(_document);
        return page switch
        {
            3 => ScalePageDiffersFromSaved(saved),
            4 => BlankSplitPageDiffersFromSaved(saved),
            5 => BigJobPageDiffersFromSaved(saved),
            _ => false,
        };
    }

    private bool CloudFieldsDifferFromDocument()
    {
        string Str(string key) => _document.Root[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : string.Empty;
        bool Bool(string key, bool fallback = false) => _document.Root[key] is JsonValue v && v.TryGetValue<bool>(out var b) ? b : fallback;
        return (CloudEnabledCheck.IsChecked == true) != Bool("cloud_enabled")
               || (CloudApiUrlBox.Text ?? string.Empty).Trim().TrimEnd('/') != Str("cloud_api_url").Trim().TrimEnd('/')
               || (CloudWsUrlBox.Text ?? string.Empty).Trim().TrimEnd('/') != Str("cloud_ws_url").Trim().TrimEnd('/')
               || (CloudTokenBox.Text ?? string.Empty).Trim() != Str("cloud_token").Trim()
               || (CloudOwnerNameBox.Text ?? string.Empty).Trim() != Str("cloud_owner_name").Trim()
               || (CloudTakeOrdersCheck.IsChecked == true) != Bool("cloud_take_orders")
               || (CloudConvertWorkerCheck.IsChecked == true) != Bool("cloud_convert_worker", true);
    }

    private bool ScalePageDiffersFromSaved(PrintConfigSettings saved)
    {
        var paper = PaperSizeBox.SelectedItem as string ?? saved.PaperSize;
        var mode = ScaleModeBox.SelectedValue as string ?? saved.ScaleMode;
        if (paper != saved.PaperSize || mode != saved.ScaleMode) return true;
        if (mode != PrintConfigSettings.ScalePercentMode) return false;
        return !int.TryParse(ScalePercentBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var percent)
               || percent != saved.ScalePercent;
    }

    private bool BlankSplitPageDiffersFromSaved(PrintConfigSettings saved) =>
        (BlankSplitAskBox.IsChecked == true) != saved.BlankSplitAsk
        || !TryParseDouble(BlankManualBox.Text, out var manual) || Math.Abs(manual - saved.BlankSplitThresholdManual) > 1e-9
        || !TryParseDouble(BlankAutoBox.Text, out var auto) || Math.Abs(auto - saved.BlankSplitThresholdAuto) > 1e-9
        || !int.TryParse(BlankMinBlanksBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var minBlanks)
        || minBlanks != saved.BlankSplitMinBlanks;

    private bool BigJobPageDiffersFromSaved(PrintConfigSettings saved) =>
        !int.TryParse(ChunkSidesBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var sides) || sides != saved.BigJobChunkSides
        || !int.TryParse(ChunkThresholdBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var threshold) || threshold != saved.BigJobChunkThreshold
        || !int.TryParse(ChunkPauseBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var pause) || pause != saved.BigJobChunkPauseMs
        || (HealthGateBox.IsChecked == true) != saved.PrinterHealthGate;

    /// <summary>
     /// 「恢复本页默认」：只把当前分类页的控件恢复为默认值并标脏，不立即写盘。
    /// 云端连接不显示该按钮（涉及用户已填写的凭据，无统一默认）。
    /// 默认任务参数、打印速度、打印机双面能力涉及大量已填写/标定内容，恢复前必须二次确认。
    /// </summary>
    private void OnResetPageClick(object sender, RoutedEventArgs e)
    {
        switch (_currentPage)
        {
            case 0:
                StartupCheckBox.IsChecked = false;
                SilentStartCheckBox.IsChecked = false;
                break;
            case 2:
                if (_embeddedDefaultTask is null) return;
                if (!ConfirmReset("恢复本页默认会把「默认任务参数」里已填写的页边距、缩放、打印范围、打印队列颜色覆盖等内容替换为内置默认值。\n\n这些改动尚未写盘，恢复后仍需点「确认」或「应用」才会保存。是否继续？"))
                {
                    return;
                }

                _embeddedDefaultTask.ResetDefaultsToDirty();
                break;
            case 3:
                ScaleModeBox.SelectedValue = PrintConfigSettings.ScaleFit;
                PaperSizeBox.SelectedItem = PrintConfigSettings.DefaultPaperSize;
                ScalePercentBox.Text = PrintConfigSettings.ScalePercentDefault.ToString(CultureInfo.InvariantCulture);
                break;
            case 4:
                BlankSplitAskBox.IsChecked = true;
                BlankManualBox.Text = PrintConfigSettings.BlankThresholdManualDefault.ToString("0.##", CultureInfo.InvariantCulture);
                BlankAutoBox.Text = PrintConfigSettings.BlankThresholdAutoDefault.ToString("0.##", CultureInfo.InvariantCulture);
                BlankMinBlanksBox.Text = PrintConfigSettings.BlankSplitMinBlanksDefault.ToString(CultureInfo.InvariantCulture);
                break;
            case 5:
                ChunkSidesBox.Text = PrintConfigSettings.ChunkSidesDefault.ToString(CultureInfo.InvariantCulture);
                ChunkThresholdBox.Text = PrintConfigSettings.ChunkThresholdDefault.ToString(CultureInfo.InvariantCulture);
                ChunkPauseBox.Text = PrintConfigSettings.ChunkPauseDefault.ToString(CultureInfo.InvariantCulture);
                HealthGateBox.IsChecked = true;
                break;
            case 6:
            case 7:
                if (_embeddedProfiles is null || !_embeddedProfiles.HasSelectedProfile) return;
                var pageTitle = _currentPage == 6 ? "打印速度" : "打印机双面能力";
                var queue = _embeddedProfiles.CurrentQueue ?? "";
                if (!ConfirmReset($"恢复本页默认会把打印队列「{queue}」在「{pageTitle}」页填写/标定的内容替换为模型默认值（自动双面人工结论保留不变）。\n\n这些改动尚未写盘，恢复后仍需点「确认」或「应用」才会保存。是否继续？"))
                {
                    return;
                }

                _embeddedProfiles.ResetSelectedProfileToDefaults(_currentPage == 6 ? "speed" : "capability");
                break;
            default:
                return;
        }

        UpdateDirtyHint();
    }

    /// <summary>
    /// 「应用」：保存所有页中改动过的设置项（含内嵌默认任务参数、打印队列档案与开机启动），
    /// 触发即时生效回调，但不关闭设置窗；成功时不弹模态框，结果写在底部提示行。
    /// </summary>
    private async void OnApplyClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var written = new List<string>();
            written.AddRange(SaveDirtySettings());
            if (_embeddedDefaultTask is not null)
            {
                written.AddRange(_embeddedDefaultTask.SaveDirtyOptions());
            }

            if (_embeddedProfiles is not null)
            {
                written.AddRange(_embeddedProfiles.SaveDirtyProfiles().Select(k => "profiles:" + k));
            }

            var startupApplied = _startupDirty;
            ApplyStartupSetting();
            WrittenKeys = written;
            if (written.Count > 0 && OnSettingsApplied is not null)
            {
                await OnSettingsApplied(written).ConfigureAwait(true);
            }

            RefreshDeviceTokenHint();
            RefreshCloudLiveStatus();
            UpdateSummaryTexts();
            if (_currentPage is 6 or 7) RefreshProfileSummaries();
            UpdateDirtyHint();
            FooterHint.Text = written.Count > 0
                ? $"已应用 {written.Count} 项{(startupApplied ? "（含开机启动）" : "")}并即时生效；旧配置已备份为 .bak。"
                : startupApplied ? "已应用开机启动设置（不写 print_config.json）。" : "没有需要应用的修改。";
        }
        catch (InvalidOperationException exception)
        {
            AppMessageBox.Show(this, exception.Message, "应用", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or NotSupportedException)
        {
            AppMessageBox.Show(this, "应用设置失败（原文件已保留）：" + exception.Message, "应用", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    /// <summary>读取 printer_profiles.json 展示各打印队列的能力/速度摘要（只读；详细编辑在独立标定窗）。</summary>
    private void RefreshProfileSummaries()
    {
        try
        {
            var profilesPath = PrinterProfileStore.ProfilesPathFor(_configPath);
            if (!File.Exists(profilesPath))
            {
                SpeedProfileList.ItemsSource = Array.Empty<PrinterProfileSummary>();
                CapabilityProfileList.ItemsSource = Array.Empty<PrinterProfileSummary>();
                SpeedEmptyText.Text = "尚无速度标定档案；打开标定窗口并保存后会生成 printer_profiles.json。";
                CapabilityEmptyText.Text = "尚无打印机能力档案；打开能力窗口并保存后会生成 printer_profiles.json。";
                SpeedEmptyText.Visibility = Visibility.Visible;
                CapabilityEmptyText.Visibility = Visibility.Visible;
                return;
            }

            var read = PrinterProfileStore.ReadFile(profilesPath);
            if (!read.Healthy)
            {
                SpeedEmptyText.Text = "速度档案损坏或结构非法（原文件已保留，请打开标定窗检查）。";
                CapabilityEmptyText.Text = "双面能力档案损坏或结构非法（原文件已保留，请打开能力窗检查）。";
                SpeedProfileList.ItemsSource = Array.Empty<PrinterProfileSummary>();
                CapabilityProfileList.ItemsSource = Array.Empty<PrinterProfileSummary>();
                SpeedEmptyText.Visibility = Visibility.Visible;
                CapabilityEmptyText.Visibility = Visibility.Visible;
                return;
            }

            var items = read.Profiles
                .OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
                .Select(pair => new PrinterProfileSummary(pair.Key, pair.Value))
                .ToList();
            SpeedProfileList.ItemsSource = items;
            CapabilityProfileList.ItemsSource = items;
            SpeedEmptyText.Text = "尚无速度标定档案；打开标定窗口并保存后会生成 printer_profiles.json。";
            CapabilityEmptyText.Text = "尚无打印机能力档案；打开能力窗口并保存后会生成 printer_profiles.json。";
            SpeedEmptyText.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            CapabilityEmptyText.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            SpeedEmptyText.Text = "读取档案失败：" + exception.Message;
            CapabilityEmptyText.Text = "读取档案失败：" + exception.Message;
            SpeedEmptyText.Visibility = Visibility.Visible;
            CapabilityEmptyText.Visibility = Visibility.Visible;
        }
    }

    /// <summary>当前有未保存修改的分类页标题（用于关闭前确认）。</summary>
    private List<string> UnsavedPageTitles()
    {
        var dirty = new List<string>();
        for (var i = 0; i < NavTitles.Length; i++)
        {
            if (IsPageDirty(i)) dirty.Add(NavTitles[i]);
        }

        return dirty;
    }

    private SettingsUnsavedChoice AskUnsavedClose(IReadOnlyList<string> dirtyPages)
    {
        if (ConfirmUnsavedCloseHandler is not null) return ConfirmUnsavedCloseHandler(dirtyPages);
        var dialog = new UnsavedSettingsDialog(dirtyPages) { Owner = IsVisible ? this : null };
        dialog.ShowDialog();
        return dialog.Choice;
    }

    /// <summary>
    /// 取消 / Esc / 右上角关闭：有未保存修改时先确认「保存并关闭 / 不保存 / 取消」，
    /// 隐藏的测试/诊断窗口不弹框直接关闭。
    /// </summary>
    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_closeConfirmed)
        {
            var dirty = UnsavedPageTitles();
            if (dirty.Count > 0 && IsVisible)
            {
                var choice = AskUnsavedClose(dirty);
                if (choice == SettingsUnsavedChoice.Cancel)
                {
                    e.Cancel = true;
                    return;
                }

                if (choice == SettingsUnsavedChoice.Save)
                {
                    e.Cancel = true;
                    Dispatcher.BeginInvoke(new Action(ConfirmAndSaveAndClose));
                    return;
                }
            }

            _closeConfirmed = true;
        }

        base.OnClosing(e);
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        if (_closeConfirmed)
        {
            CloseWithResult(false);
            return;
        }

        var dirty = UnsavedPageTitles();
        if (dirty.Count > 0 && IsVisible)
        {
            var choice = AskUnsavedClose(dirty);
            if (choice == SettingsUnsavedChoice.Cancel) return;
            if (choice == SettingsUnsavedChoice.Save)
            {
                ConfirmAndSaveAndClose();
                return;
            }
        }

        CloseWithResult(false);
    }
}

/// <summary>设置窗「打印速度/双面能力」页的只读队列摘要行。</summary>
public sealed record PrinterProfileSummary(string Queue, PrinterProfile Profile)
{
    public string SpeedAText => Profile.SpeedManualA > 0 ? Profile.SpeedManualA.ToString("0.##", CultureInfo.InvariantCulture) : "自动";
    public string SpeedBText => Profile.SpeedManualB > 0 ? Profile.SpeedManualB.ToString("0.##", CultureInfo.InvariantCulture) : "自动";
    public string GateRatioText => Profile.GateRatio.ToString("0.##", CultureInfo.InvariantCulture);
    public string SamplesText => Profile.SpeedSamples.Count.ToString(CultureInfo.InvariantCulture) + " 组";
    public string CapabilityText => Profile.AutoDuplex switch
    {
        true => "支持自动双面",
        false => "不支持 / 手动",
        null => "未知",
    };
    public string SourceText => Profile.CapabilitySource switch
    {
        "manual" => "人工",
        "probe" => "探测",
        "" => "未定",
        _ => Profile.CapabilitySource,
    };
    public string ManualText => Profile.ManualDuplex ? "支持" : "不支持";
    public string VerifiedText => string.IsNullOrWhiteSpace(Profile.VerifiedAt)
        ? "未验证"
        : Profile.VerifiedAt + (string.IsNullOrWhiteSpace(Profile.VerifiedBy) ? "" : " · " + Profile.VerifiedBy);
}
