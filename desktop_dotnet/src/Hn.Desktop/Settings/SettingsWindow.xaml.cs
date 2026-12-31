using System.Globalization;
using System.IO;
using System.Text.Json.Nodes;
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
    private int _currentPage;
    private DefaultTaskOptionsWindow? _embeddedDefaultTask;
    private PrinterProfilesWindow? _embeddedProfiles;

    /// <summary>由主窗口注入：打开暂停接单时段窗（设置窗内按钮）。</summary>
    public Action? OpenPauseSchedule { get; set; }

    /// <summary>由主窗口注入：打开默认任务参数窗。</summary>
    public Action? OpenDefaultTaskOptions { get; set; }

    /// <summary>由主窗口注入：打开双面能力/速度标定窗。</summary>
    public Action? OpenPrinterProfiles { get; set; }

    /// <summary>由主窗口注入：设置保存（含「保存本页」和「保存」）后即时生效回调。</summary>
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
            SilentStartCheckBox.IsChecked = _document.Root["silent_start"] is JsonValue sv && sv.TryGetValue<bool>(out var silentOn) && silentOn;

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
        FrameworkElement[] pages = { PageGeneral, PageCloud, PageDefaultTask, PageScale, PageBlankSplit, PageBigJob, PageProfiles, PageProfiles };
        for (var i = 0; i < pages.Length; i++)
        {
            pages[i].Visibility = i == _currentPage ? Visibility.Visible : Visibility.Collapsed;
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
            MessageBox.Show(this, "请先保存有效的云端配置并连接后再重新签发。", "重新签发本机 token", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (MessageBox.Show(this, "重新签发本机设备 token 后，旧 token 将立即失效并重新建立云端连接。是否继续？",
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
            MessageBox.Show(this, message, "重新签发本机 token", MessageBoxButton.OK, ok ? MessageBoxImage.Information : MessageBoxImage.Warning);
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
            MessageBox.Show(this, "请在主窗口 选项 → 暂停接单时段… 设置。", "暂停接单时段", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        OpenPauseSchedule();
        CloudPauseSummaryText.Text = "当前接单状态：" + OrderSchedule.DescribeState(CloudOrderScheduleStore.Read(PrintConfigStore.Read(_configPath)), DateTime.Now);
    }

    private void OnOpenDefaultTaskClick(object sender, RoutedEventArgs e)
    {
        if (OpenDefaultTaskOptions is null)
        {
            MessageBox.Show(this, "请在主窗口 帮助 → 开发与预演 → 默认任务参数… 打开。", "默认任务参数", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        OpenDefaultTaskOptions();
        UpdateSummaryTexts();
    }

    private void OnOpenPrinterProfilesClick(object sender, RoutedEventArgs e)
    {
        if (OpenPrinterProfiles is null)
        {
            MessageBox.Show(this, "请在主窗口 帮助 → 开发与预演 → 双面能力与速度标定… 打开。", "双面能力与速度标定", MessageBoxButton.OK, MessageBoxImage.Information);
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
        var count = EffectiveDirtyKeys().Count;
        var total = count + (_startupDirty ? 1 : 0);
        FooterHint.Text = total == 0
            ? "保存前会备份为 print_config.json.bak，再原子写入；未改动的项不写回。"
            : $"已修改 {total} 项；只保存这些修改项（保存前备份为 print_config.json.bak）。";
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
        if (_initializing)
        {
            return;
        }

        _startupDirty = true;
        UpdateDirtyHint();
    }

    private void OnSilentStartChanged(object sender, RoutedEventArgs e)
    {
        if (_initializing) return;
        MarkDirty("silent_start");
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

    private void OnSaveClick(object sender, RoutedEventArgs e)
    {
        try
        {
            SaveDirtySettings();
            if (_embeddedDefaultTask is not null)
            {
                var embeddedWritten = _embeddedDefaultTask.SaveDirtyOptions();
                if (embeddedWritten.Count > 0)
                {
                    WrittenKeys = WrittenKeys.Concat(embeddedWritten).ToList();
                }
            }

            if (_embeddedProfiles is not null)
            {
                var profileWritten = _embeddedProfiles.SaveDirtyProfiles();
                if (profileWritten.Count > 0)
                {
                    WrittenKeys = WrittenKeys.Concat(profileWritten.Select(k => "profiles:" + k)).ToList();
                }
            }

            ApplyStartupSetting();
            DialogResult = true;
        }
        catch (InvalidOperationException exception)
        {
            MessageBox.Show(this, exception.Message, "设置", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or NotSupportedException)
        {
            MessageBox.Show(this, "保存设置失败（原文件已保留）：" + exception.Message, "设置", MessageBoxButton.OK, MessageBoxImage.Warning);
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

    /// <summary>当前分类页对应的配置键（用于「保存本页」只写本页脏键）。</summary>
    private static HashSet<string> KeysForPage(int page) => page switch
    {
        0 => new HashSet<string>(StringComparer.Ordinal) { "silent_start" },
        1 => new HashSet<string>(StringComparer.Ordinal)
        {
            "cloud_enabled", "cloud_api_url", "cloud_ws_url", "cloud_token", "cloud_take_orders", "cloud_convert_worker", "cloud_owner_name",
        },
        3 => new HashSet<string>(StringComparer.Ordinal)
        {
            SettingKeys.PaperSize, SettingKeys.ScaleMode, SettingKeys.ScalePercent,
        },
        4 => new HashSet<string>(StringComparer.Ordinal)
        {
            SettingKeys.BlankSplitAsk, SettingKeys.BlankSplitThresholdManual, SettingKeys.BlankSplitThresholdAuto,
            SettingKeys.BlankSplitMinBlanks,
        },
        5 => new HashSet<string>(StringComparer.Ordinal)
        {
            SettingKeys.BigJobChunkSides, SettingKeys.BigJobChunkThreshold, SettingKeys.BigJobChunkPauseMs, SettingKeys.PrinterHealthGate,
        },
        _ => new HashSet<string>(StringComparer.Ordinal),
    };

    /// <summary>「恢复本页默认」：只把当前内嵌页控件恢复默认值并标脏，不立即写盘。</summary>
    private void OnResetPageClick(object sender, RoutedEventArgs e)
    {
        switch (_currentPage)
        {
            case 0:
                StartupCheckBox.IsChecked = false;
                SilentStartCheckBox.IsChecked = false;
                break;
            case 1:
                // 云端页恢复为已保存的配置（绝不清空已填服务器地址和令牌，对齐 Python settings_pages.py）。
                _document = PrintConfigStore.Read(_configPath);
                _initializing = true;
                try
                {
                    string Str1(string k) => _document.Root[k] is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";
                    bool Bool1(string k, bool fb = false) => _document.Root[k] is JsonValue v && v.TryGetValue<bool>(out var b) ? b : fb;
                    var on1 = Bool1("cloud_enabled");
                    CloudEnabledCheck.IsChecked = on1;
                    CloudApiUrlBox.Text = Str1("cloud_api_url");
                    CloudWsUrlBox.Text = Str1("cloud_ws_url");
                    var tok1 = Str1("cloud_token");
                    CloudTokenBox.Text = tok1;
                    CloudTokenPasswordBox.Password = tok1;
                    CloudOwnerNameBox.Text = Str1("cloud_owner_name");
                    CloudTakeOrdersCheck.IsChecked = Bool1("cloud_take_orders");
                    CloudConvertWorkerCheck.IsChecked = Bool1("cloud_convert_worker", true);
                    CloudTakeOrdersCheck.IsEnabled = on1;
                    CloudConvertWorkerCheck.IsEnabled = on1;
                    _dirty.ExceptWith(KeysForPage(1));
                }
                finally
                {
                    _initializing = false;
                }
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
            case 2:
                if (_embeddedDefaultTask is not null)
                {
                    _embeddedDefaultTask.ResetDefaultsToDirty();
                    MessageBox.Show(this, "已把默认任务参数恢复为内置默认值（尚未写盘）；点「保存本页」或「保存」才会生效。", "恢复本页默认", MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }

                MessageBox.Show(this, "本页的完整表单在独立配置窗口（点上方按钮打开），请在该窗口中恢复默认并保存。", "恢复本页默认", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            case 6:
            case 7:
                if (_embeddedProfiles is not null)
                {
                    if (_embeddedProfiles.ResetSelectedProfileToDefaults())
                    {
                        MessageBox.Show(this, "已把当前选中打印队列的档案字段恢复为默认值（自动双面人工结论保持原值，尚未写盘）；点「保存本页」或「保存」才会生效。", "恢复本页默认", MessageBoxButton.OK, MessageBoxImage.Information);
                    }
                    else
                    {
                        MessageBox.Show(this, "当前没有选中的打印队列档案；请先在上方表单中选择队列。", "恢复本页默认", MessageBoxButton.OK, MessageBoxImage.Information);
                    }

                    return;
                }

                MessageBox.Show(this, "打印队列档案按机型/队列各不相同，没有统一默认值；请直接在下方内嵌表单中修改或保持原值（不会自动覆盖已有档案）。", "恢复本页默认", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
        }

        UpdateDirtyHint();
    }

    /// <summary>「保存本页」：只保存当前内嵌页中改动过的键（不关闭设置窗），并触发实时应用回调。</summary>
    private async void OnSavePageClick(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_currentPage == 0)
            {
                var saved = SaveDirtySettings(KeysForPage(0));
                if (_startupDirty)
                {
                    ApplyStartupSetting();
                    UpdateDirtyHint();
                }

                if (saved.Count > 0 && OnSettingsApplied is not null)
                {
                    await OnSettingsApplied(saved).ConfigureAwait(true);
                }
                MessageBox.Show(this, saved.Count > 0 || StartupChanged ? "已保存本页（开机启动设置不写 print_config.json）。" : "本页没有修改项。",
                    "保存本页", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            var pageKeys = KeysForPage(_currentPage);
            if (_currentPage == 2 && _embeddedDefaultTask is not null)
            {
                var taskWritten = _embeddedDefaultTask.SaveDirtyOptions();
                UpdateSummaryTexts();
                if (taskWritten.Count > 0 && OnSettingsApplied is not null)
                {
                    await OnSettingsApplied(taskWritten).ConfigureAwait(true);
                }
                MessageBox.Show(this, taskWritten.Count == 0
                    ? "本页没有修改项，未写盘。"
                    : $"已保存本页默认任务参数 {taskWritten.Count} 项（{string.Join("、", taskWritten)}）；旧配置已备份为 .bak。",
                    "保存本页", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            if (_currentPage is 6 or 7 && _embeddedProfiles is not null)
            {
                var profileWritten = _embeddedProfiles.SaveDirtyProfiles();
                if (profileWritten.Count > 0 && OnSettingsApplied is not null)
                {
                    await OnSettingsApplied(new[] { "printer_profiles" }).ConfigureAwait(true);
                }
                MessageBox.Show(this, profileWritten.Count == 0
                    ? "本页没有修改项，未写盘。"
                    : $"已保存打印队列档案 {profileWritten.Count} 项（{string.Join("、", profileWritten)}）；旧档案已备份为 .bak。",
                    "保存本页", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            if (pageKeys.Count == 0)
            {
                MessageBox.Show(this, "本页的完整表单在独立配置窗口（点上方按钮打开），请在该窗口中保存。", "保存本页",
                    MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            var written = SaveDirtySettings(pageKeys);
            if (written.Count == 0)
            {
                MessageBox.Show(this, "本页没有修改项，未写盘。", "保存本页", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            if (OnSettingsApplied is not null)
            {
                await OnSettingsApplied(written).ConfigureAwait(true);
            }
            RefreshDeviceTokenHint();
            RefreshCloudLiveStatus();
            UpdateSummaryTexts();
            MessageBox.Show(this, $"已保存本页并即时生效 {written.Count} 项（{string.Join("、", written)}）；旧配置已备份为 .bak。",
                "保存本页", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (InvalidOperationException exception)
        {
            MessageBox.Show(this, exception.Message, "保存本页", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or NotSupportedException)
        {
            MessageBox.Show(this, "保存本页失败（原文件已保留）：" + exception.Message, "保存本页", MessageBoxButton.OK, MessageBoxImage.Warning);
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

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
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
