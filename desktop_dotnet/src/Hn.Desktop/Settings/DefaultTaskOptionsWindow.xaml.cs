using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using Hn.Core.Presentation;
using Hn.Core.Printing;
using Hn.Desktop.Interaction;
using Hn.Desktop.Preferences;
using Hn.Persistence;

namespace Hn.Desktop.Settings;

/// <summary>
/// W1 默认任务参数对话框（default_task_options 的 32 个字段）。
///   · 显示走 DefaultTaskOptions.Read 归一快照；每个控件携带 Tag=Python 键名；
///   · 只有启用控件的用户改动才加入 dirty；禁用的灰控件（翻转轴/缩放/选区/工作表/封面页/演示文稿版式联动项）不写回；
///   · 保存只写 dirty 键，走 DefaultTaskOptionsWriter.ApplyTo(doc, edited, keys)（保留未知嵌套键与未改旧原文）
///     + PrintConfigStore.Save（.bak + 原子写）；空 dirty 不写盘；配置损坏在打开时由调用方报错、不覆盖。
/// </summary>
public partial class DefaultTaskOptionsWindow : Window
{
    internal sealed class PrinterColorRow
    {
        public required string QueueName { get; init; }
        public required bool? SupportsColor { get; init; }
        public required ComboBox Combo { get; init; }
        public required TextBlock CapabilityText { get; init; }
        public required TextBlock QueueText { get; init; }

        public string SelectedOverride =>
            Combo.SelectedItem is ComboBoxItem item ? (item.Tag as string ?? string.Empty) : string.Empty;

        public string CapabilityLabel => SupportsColor switch
        {
            true => "支持彩色",
            false => "不支持彩色",
            _ => "未知",
        };
    }

    private readonly string _configPath;
    private readonly string _profilesPath;
    private PrintConfigDocument _document;
    private DefaultTaskOptions _loaded;
    private readonly HashSet<string> _dirty = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PrinterProfile> _profiles = new(StringComparer.Ordinal);
    private readonly Dictionary<string, bool?> _capsByQueue = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _originalOverrides = new(StringComparer.Ordinal);
    private readonly List<PrinterColorRow> _printerColorRows = new();
    private readonly Func<string, bool?>? _colorProbe;
    private bool _profilesReadable = true;
    private bool _initializing = true;

    public IReadOnlyList<string> WrittenKeys { get; private set; } = Array.Empty<string>();
    public bool SavedAny => WrittenKeys.Count > 0;
    internal IReadOnlyList<PrinterColorRow> PrinterColorRows => _printerColorRows;
    internal IReadOnlyDictionary<string, string> PrinterColorOverrides =>
        _printerColorRows.ToDictionary(row => row.QueueName, row => row.SelectedOverride, StringComparer.Ordinal);

    public DefaultTaskOptionsWindow() : this(AppPaths.PrintConfigPath)
    {
    }

    public DefaultTaskOptionsWindow(string configPath) : this(configPath, null, null)
    {
    }

    /// <summary>
    /// <paramref name="explicitQueues"/> 非 null 时只展示这些队列（诊断渲染/测试注入示例队列，不读写真实环境）；
    /// <paramref name="colorProbe"/> 非 null 时替代 Win32 彩色能力探测（返回 true/false/null）。
    /// </summary>
    internal DefaultTaskOptionsWindow(string configPath, IReadOnlyList<string>? explicitQueues, Func<string, bool?>? colorProbe)
    {
        _configPath = Path.GetFullPath(configPath);
        _profilesPath = PrinterProfileStore.ProfilesPathFor(_configPath);
        _colorProbe = colorProbe;
        InitializeComponent();
        SmoothScroll.Attach(this);
        _document = PrintConfigStore.Read(_configPath);
        _loaded = DefaultTaskOptions.Read(_document);
        LoadProfiles();
        var queues = explicitQueues is not null ? explicitQueues : DiscoverQueues();
        PopulateFrom(_loaded);
        BuildPrinterRows(queues);
        UpdateDirtyHint();
    }

    private void LoadProfiles()
    {
        var stored = PrinterProfileStore.ReadFile(_profilesPath);
        if (File.Exists(_profilesPath) && !stored.Healthy)
        {
            _profilesReadable = false;
        }

        if (stored.Healthy)
        {
            foreach (var pair in stored.Profiles) _profiles[pair.Key] = pair.Value;
        }

        // 旧配置镜像兜底（打印配置文件中的 printer_profiles）：独立文件同键优先。
        if (_document.Root["printer_profiles"] is JsonObject mirror)
        {
            foreach (var pair in mirror)
            {
                if (pair.Value is null || _profiles.ContainsKey(pair.Key)) continue;
                try
                {
                    var element = JsonSerializer.SerializeToElement(pair.Value);
                    if (element.ValueKind == JsonValueKind.Object)
                    {
                        _profiles[pair.Key] = PrinterProfileStore.ParseProfile(element);
                    }
                }
                catch (Exception exception) when (exception is JsonException or InvalidOperationException or NotSupportedException)
                {
                }
            }
        }
    }

    private IReadOnlyList<string> DiscoverQueues()
    {
        var queues = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string? name)
        {
            var trimmed = (name ?? string.Empty).Trim();
            if (trimmed.Length == 0 || trimmed == "（系统默认打印机）") return;
            if (seen.Add(trimmed)) queues.Add(trimmed);
        }

        try
        {
            var configured = _document.Root["printer_name"] is JsonValue pv && pv.TryGetValue<string>(out var configuredName)
                ? configuredName
                : "";
            Add(configured);
        }
        catch (InvalidOperationException)
        {
        }

        try
        {
            foreach (string name in System.Drawing.Printing.PrinterSettings.InstalledPrinters) Add(name);
        }
        catch (Exception)
        {
            // 无打印服务/无队列环境：仅展示已建档队列。
        }

        foreach (var name in _profiles.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase)) Add(name);
        return queues;
    }

    private void BuildPrinterRows(IReadOnlyList<string> queues)
    {
        _initializing = true;
        try
        {
            _printerColorRows.Clear();
            PrinterColorRowsPanel.Children.Clear();
            _originalOverrides.Clear();
            _capsByQueue.Clear();
            foreach (var queue in queues)
            {
                var name = (queue ?? string.Empty).Trim();
                if (name.Length == 0) continue;
                _profiles.TryGetValue(name, out var profile);
                var supports = profile?.SupportsColor;
                if (supports is null)
                {
                    bool? probed = null;
                    try
                    {
                        probed = _colorProbe is not null ? _colorProbe(name) : PrinterColorProbe.Probe(name);
                    }
                    catch (Exception)
                    {
                        probed = null;
                    }

                    supports = probed;
                }

                _capsByQueue[name] = supports;
                var original = PrinterColorPolicy.NormalizeOverride(profile?.DefaultColorMode);
                _originalOverrides[name] = original;

                var grid = new Grid { Margin = new Thickness(0, 0, 0, 6) };
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(3, GridUnitType.Star) });
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2, GridUnitType.Star) });
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2, GridUnitType.Star) });

                var queueText = new TextBlock
                {
                    Text = name,
                    VerticalAlignment = VerticalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    ToolTip = "打印队列：" + name,
                    Margin = new Thickness(0, 0, 6, 0),
                };
                Grid.SetColumn(queueText, 0);
                grid.Children.Add(queueText);

                var capabilityText = new TextBlock
                {
                    VerticalAlignment = VerticalAlignment.Center,
                    Foreground = (System.Windows.Media.Brush)FindResource("SubtleForegroundBrush"),
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 0, 6, 0),
                };
                Grid.SetColumn(capabilityText, 1);
                grid.Children.Add(capabilityText);

                var combo = new ComboBox { Margin = new Thickness(0) };
                combo.Items.Add(new ComboBoxItem { Content = "跟随全局", Tag = "" });
                combo.Items.Add(new ComboBoxItem { Content = "灰度", Tag = ColorModes.Grayscale });
                combo.Items.Add(new ComboBoxItem { Content = "纯黑白", Tag = ColorModes.Bw });
                combo.Items.Add(new ComboBoxItem { Content = "彩色", Tag = ColorModes.Color });
                combo.ToolTip = "仅对所选打印队列生效：跟随全局默认；或为该队列单独指定新任务默认颜色模式。";
                SelectTag(combo, original);
                Grid.SetColumn(combo, 2);
                grid.Children.Add(combo);

                var row = new PrinterColorRow
                {
                    QueueName = name,
                    SupportsColor = supports,
                    Combo = combo,
                    CapabilityText = capabilityText,
                    QueueText = queueText,
                };
                combo.SelectionChanged += (_, _) => OnPrinterColorOverrideChanged(row);
                _printerColorRows.Add(row);
                PrinterColorRowsPanel.Children.Add(grid);
                UpdatePrinterCapabilityText(row);
            }

            NoPrintersHint.Visibility = _printerColorRows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        finally
        {
            _initializing = false;
        }
    }

    private void OnPrinterColorOverrideChanged(PrinterColorRow row)
    {
        UpdatePrinterCapabilityText(row);
        if (_initializing) return;
        UpdateDirtyHint();
    }

    private void UpdatePrinterCapabilityText(PrinterColorRow row)
    {
        var label = row.CapabilityLabel;
        if (row.SupportsColor == false && row.SelectedOverride == ColorModes.Color)
        {
            label = "不支持彩色（选彩色仍按彩打计费，出纸自动以灰度平滑出纸）";
        }

        row.CapabilityText.Text = label;
        row.CapabilityText.ToolTip = row.SupportsColor switch
        {
            true => "驱动探测/档案记录该队列支持彩色输出。",
            false => "驱动探测/档案记录该队列为黑白机；选彩色仍按彩打计费，实际以灰度平滑出纸。",
            _ => "未能确定该队列是否支持彩色（无真实队列或探测失败）。",
        };
    }

    private IEnumerable<PrinterColorRow> DirtyColorRows() =>
        _printerColorRows.Where(row =>
            !string.Equals(row.SelectedOverride, _originalOverrides.GetValueOrDefault(row.QueueName, string.Empty), StringComparison.Ordinal));

    internal string OverrideLabelFor(string queue)
    {
        var row = _printerColorRows.FirstOrDefault(r => string.Equals(r.QueueName, queue, StringComparison.OrdinalIgnoreCase));
        return row is null ? string.Empty : row.SelectedOverride;
    }

    internal string CapabilityLabelFor(string queue)
    {
        var row = _printerColorRows.FirstOrDefault(r => string.Equals(r.QueueName, queue, StringComparison.OrdinalIgnoreCase));
        return row?.CapabilityText.Text ?? string.Empty;
    }

    private void PopulateFrom(DefaultTaskOptions options)
    {
        _initializing = true;
        try
        {
            PaperBox.ItemsSource = PrintConfigSettings.PaperSizes;
            SelectTag(DuplexBox, options.Duplex);
            SelectTag(DuplexModeBox, options.DuplexMode);
            SelectByItem(PaperBox, options.Paper);
            SelectTag(OrientationBox, options.Orientation);
            SelectTag(FitBox, options.Fit);
            SelectTag(PrintRangeBox, options.PrintRange);
            SelectTag(ImageOrientationBox, options.ImageOrientation);
            SelectTag(MdEngineBox, options.MdEngine);
            SelectTag(ColorModeBox, ColorModes.Normalize(options.ColorMode));
            SelectTag(PagesPerSheetBox, NupLayout.NormalizePagesPerSheet(options.PagesPerSheet).ToString(CultureInfo.InvariantCulture));
            SelectTag(CollateBox, options.Collate ? "true" : "false");

            MarginTopBox.Text = options.MarginTopCm.ToString("0.####", CultureInfo.InvariantCulture);
            MarginBottomBox.Text = options.MarginBottomCm.ToString("0.####", CultureInfo.InvariantCulture);
            MarginLeftBox.Text = options.MarginLeftCm.ToString("0.####", CultureInfo.InvariantCulture);
            MarginRightBox.Text = options.MarginRightCm.ToString("0.####", CultureInfo.InvariantCulture);
            HeaderBox.Text = options.HeaderCm.ToString("0.####", CultureInfo.InvariantCulture);
            FooterBox.Text = options.FooterCm.ToString("0.####", CultureInfo.InvariantCulture);
            CenterHBox.IsChecked = options.CenterH;
            CenterVBox.IsChecked = options.CenterV;
            ScaleBox.Text = options.Scale.ToString(CultureInfo.InvariantCulture);
            DpiBox.Text = options.Dpi.ToString(CultureInfo.InvariantCulture);
            SelectionBox.Text = options.Selection;
            WorksheetBox.Text = options.Worksheet;
            BlankTailBox.IsChecked = options.BlankTail;
            SimplexEnabledBox.IsChecked = options.SimplexEnabled;
            SimplexPagesBox.Text = options.SimplexPages;
            SelectTag(PptLayoutBox, options.PptLayout);
            SelectTag(PptSlidesPerPageBox, options.PptSlidesPerPage.ToString(CultureInfo.InvariantCulture));
            SelectTag(PptHandoutOrderBox, options.PptHandoutOrder);
            SelectTag(PptOrientationBox, options.PptHandoutOrientation);
            PptFrameSlidesCheck.IsChecked = options.PptFrameSlides;
            PptPrintHiddenCheck.IsChecked = options.PptPrintHidden;
            UpdateEnableStates();
        }
        finally
        {
            _initializing = false;
        }

        UpdateDirtyHint();
    }

    private static void SelectTag(ComboBox box, string tag)
    {
        for (var i = 0; i < box.Items.Count; i++)
        {
            if (box.Items[i] is ComboBoxItem item && (item.Tag as string ?? string.Empty) == tag)
            {
                box.SelectedIndex = i;
                return;
            }
        }

        box.SelectedIndex = box.Items.Count > 0 ? 0 : -1;
    }

    private static void SelectByItem(ComboBox box, string value)
    {
        for (var i = 0; i < box.Items.Count; i++)
        {
            if (Equals(box.Items[i], value))
            {
                box.SelectedIndex = i;
                return;
            }
        }

        box.SelectedIndex = box.Items.Count > 0 ? 0 : -1;
    }

    private static string SelectedTag(ComboBox box) =>
        box.SelectedItem is ComboBoxItem item ? (item.Tag as string ?? string.Empty) : string.Empty;

    private static string? TagOf(object sender) => (sender as FrameworkElement)?.Tag as string;

    private void UpdateEnableStates()
    {
        DuplexModeBox.IsEnabled = SelectedTag(DuplexBox) == DefaultTaskOptions.DuplexOn;
        ScaleBox.IsEnabled = SelectedTag(FitBox) == DefaultTaskOptions.FitNone;
        var range = SelectedTag(PrintRangeBox);
        SelectionBox.IsEnabled = range == DefaultTaskOptions.RangeSelection;
        WorksheetBox.IsEnabled = range != DefaultTaskOptions.RangeWorkbook;
        SimplexPagesBox.IsEnabled = SimplexEnabledBox.IsChecked == true;
        SimplexPagesLabel.IsEnabled = SimplexPagesBox.IsEnabled;

        // 演示文稿版式联动（对齐 Python 默认任务参数对话框 + 主窗口面板口径）：
        //   每页张数仅在讲义可用；讲义顺序还要求每页 4 / 6 / 9 张（2/3 张只有单列，顺序无意义）；
        //   纸张方向在讲义 / 备注页 / 大纲可用；加框与隐藏页仅幻灯片 / 讲义 / 备注页可用（大纲不支持）。
        var pptLayout = SelectedTag(PptLayoutBox);
        var pptHandouts = pptLayout == PptOptions.LayoutHandouts;
        PptSlidesPerPageBox.IsEnabled = pptHandouts;
        PptSlidesPerPageLabel.IsEnabled = PptSlidesPerPageBox.IsEnabled;
        var pptSlidesPerPage = int.TryParse(SelectedTag(PptSlidesPerPageBox), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedSlidesPerPage)
            ? parsedSlidesPerPage
            : 0;
        PptHandoutOrderBox.IsEnabled = pptHandouts && pptSlidesPerPage is 4 or 6 or 9;
        PptHandoutOrderLabel.IsEnabled = PptHandoutOrderBox.IsEnabled;
        PptOrientationBox.IsEnabled = pptLayout is PptOptions.LayoutHandouts or PptOptions.LayoutNotes or PptOptions.LayoutOutline;
        PptOrientationLabel.IsEnabled = PptOrientationBox.IsEnabled;
        var pptFrameEnabled = pptLayout is PptOptions.LayoutSlides or PptOptions.LayoutHandouts or PptOptions.LayoutNotes;
        PptFrameSlidesCheck.IsEnabled = pptFrameEnabled;
        PptPrintHiddenCheck.IsEnabled = pptFrameEnabled;
    }

    private List<string> EffectiveDirtyKeys()
    {
        var keys = _dirty.ToList();
        if (!DuplexModeBox.IsEnabled)
        {
            keys.Remove("duplex_mode");
        }

        if (!ScaleBox.IsEnabled)
        {
            keys.Remove("scale");
        }

        if (!SelectionBox.IsEnabled)
        {
            keys.Remove("selection");
        }

        if (!WorksheetBox.IsEnabled)
        {
            keys.Remove("worksheet");
        }

        if (!SimplexPagesBox.IsEnabled)
        {
            keys.Remove("simplex_pages");
        }

        if (!PptSlidesPerPageBox.IsEnabled)
        {
            keys.Remove("ppt_slides_per_page");
        }

        if (!PptHandoutOrderBox.IsEnabled)
        {
            keys.Remove("ppt_handout_order");
        }

        if (!PptOrientationBox.IsEnabled)
        {
            keys.Remove("ppt_handout_orientation");
        }

        if (!PptFrameSlidesCheck.IsEnabled)
        {
            keys.Remove("ppt_frame_slides");
        }

        if (!PptPrintHiddenCheck.IsEnabled)
        {
            keys.Remove("ppt_print_hidden");
        }

        return keys;
    }

    private void MarkDirty(string? key)
    {
        if (_initializing || string.IsNullOrEmpty(key))
        {
            return;
        }

        _dirty.Add(key);
        UpdateDirtyHint();
    }

    private void UpdateDirtyHint()
    {
        var count = EffectiveDirtyKeys().Count + DirtyColorRows().Count();
        FooterHint.Text = count == 0
            ? "保存前会备份为 print_config.json.bak，再原子写入；未改动的项不写回。"
            : $"已修改 {count} 项；只保存这些修改项（保存前备份为 print_config.json.bak）。";
    }

    private void OnTrackedSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializing)
        {
            return;
        }

        MarkDirty(TagOf(sender));
        UpdateEnableStates();
        UpdateDirtyHint();
    }

    private void OnTrackedBooleanChanged(object sender, RoutedEventArgs e)
    {
        if (_initializing)
        {
            return;
        }

        MarkDirty(TagOf(sender));
        UpdateEnableStates();
        UpdateDirtyHint();
    }

    private void OnTrackedTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_initializing || sender is not TextBox box || !box.IsEnabled)
        {
            return;
        }

        MarkDirty(TagOf(sender));
    }

    private bool TryBuildEditedOptions(out DefaultTaskOptions edited, out string error)
    {
        edited = _loaded;
        error = string.Empty;
        if (!TryDouble(MarginTopBox.Text, out var marginTop) || !TryDouble(MarginBottomBox.Text, out var marginBottom)
            || !TryDouble(MarginLeftBox.Text, out var marginLeft) || !TryDouble(MarginRightBox.Text, out var marginRight)
            || !TryDouble(HeaderBox.Text, out var header) || !TryDouble(FooterBox.Text, out var footer))
        {
            error = "页边距、页眉、页脚必须是数字。";
            return false;
        }

        if (!int.TryParse(ScaleBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var scale))
        {
            error = "自定义缩放百分比必须是整数（10 到 400）。";
            return false;
        }

        if (!int.TryParse(DpiBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var dpi))
        {
            error = "DPI 必须是整数（0 到 1200）。";
            return false;
        }

        var pptSlidesPerPage = int.TryParse(SelectedTag(PptSlidesPerPageBox), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedPptSlidesPerPage)
            ? parsedPptSlidesPerPage
            : DefaultTaskOptions.Default.PptSlidesPerPage;
        var raw = new JsonObject
        {
            ["duplex"] = SelectedTag(DuplexBox),
            ["duplex_mode"] = SelectedTag(DuplexModeBox),
            ["paper"] = PaperBox.SelectedItem as string ?? PrintConfigSettings.DefaultPaperSize,
            ["orientation"] = SelectedTag(OrientationBox),
            ["margin_top_cm"] = marginTop,
            ["margin_bottom_cm"] = marginBottom,
            ["margin_left_cm"] = marginLeft,
            ["margin_right_cm"] = marginRight,
            ["header_cm"] = header,
            ["footer_cm"] = footer,
            ["center_h"] = CenterHBox.IsChecked == true,
            ["center_v"] = CenterVBox.IsChecked == true,
            ["fit"] = SelectedTag(FitBox),
            ["scale"] = scale,
            ["print_range"] = SelectedTag(PrintRangeBox),
            ["selection"] = SelectionBox.Text,
            ["worksheet"] = WorksheetBox.Text,
            ["dpi"] = dpi,
            ["image_orientation"] = SelectedTag(ImageOrientationBox),
            ["blank_tail"] = BlankTailBox.IsChecked == true,
            ["simplex_enabled"] = SimplexEnabledBox.IsChecked == true,
            ["simplex_pages"] = SimplexPagesBox.Text,
            ["md_engine"] = SelectedTag(MdEngineBox),
            ["color_mode"] = SelectedTag(ColorModeBox),
            ["collate"] = string.Equals(SelectedTag(CollateBox), "true", StringComparison.Ordinal),
            ["pages_per_sheet"] = NupLayout.NormalizePagesPerSheet(SelectedTag(PagesPerSheetBox)),
            ["ppt_layout"] = SelectedTag(PptLayoutBox),
            ["ppt_slides_per_page"] = pptSlidesPerPage,
            ["ppt_handout_order"] = SelectedTag(PptHandoutOrderBox),
            ["ppt_handout_orientation"] = SelectedTag(PptOrientationBox),
            ["ppt_frame_slides"] = PptFrameSlidesCheck.IsChecked == true,
            ["ppt_print_hidden"] = PptPrintHiddenCheck.IsChecked == true,
        };
        edited = DefaultTaskOptions.Normalize(raw);
        return true;
    }

    private static bool TryDouble(string text, out double value) =>
        double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out value)
        && !double.IsNaN(value) && !double.IsInfinity(value);

    internal IReadOnlyList<string> SaveDirtyOptions()
    {
        if (!TryBuildEditedOptions(out var edited, out var error))
        {
            throw new InvalidOperationException(error);
        }

        var keys = EffectiveDirtyKeys();
        var dirtyColorRows = DirtyColorRows().ToList();
        if (dirtyColorRows.Count > 0 && !_profilesReadable)
        {
            throw new InvalidDataException("printer_profiles.json 损坏或结构非法，拒绝覆盖（原文件已保留）");
        }

        var written = new List<string>();
        if (keys.Count > 0)
        {
            // 嵌入设置窗时其它分类页可能已先写入/保存过配置：保存前重读最新文档，避免用旧快照覆盖其他键。
            _document = PrintConfigStore.Read(_configPath);
            var configWritten = DefaultTaskOptionsWriter.ApplyTo(_document, edited, keys);
            if (configWritten.Count > 0)
            {
                PrintConfigStore.Save(_configPath, _document);
            }

            written.AddRange(configWritten);
            _loaded = edited;
        }

        if (dirtyColorRows.Count > 0)
        {
            foreach (var row in dirtyColorRows)
            {
                var next = PrinterColorPolicy.NormalizeOverride(row.SelectedOverride);
                _profiles.TryGetValue(row.QueueName, out var existing);
                if (next.Length == 0 && existing is null)
                {
                    _originalOverrides[row.QueueName] = string.Empty;
                    continue;
                }

                // 只改 default_color_mode；supports_color 保持档案原值（探测结果不写回档案）。
                var updated = PrinterProfileStore.UpdateQueueColorSettings(
                    _configPath, row.QueueName, existing?.SupportsColor, next, createBackup: true);
                _profiles[row.QueueName] = updated;
                _originalOverrides[row.QueueName] = next;
                written.Add("profiles:" + row.QueueName + ".default_color_mode");
            }

            foreach (var row in dirtyColorRows) UpdatePrinterCapabilityText(row);
        }

        WrittenKeys = written;
        UpdateDirtyHint();
        return WrittenKeys;
    }

    /// <summary>嵌入设置窗用：把所有默认任务参数控件恢复到内置默认值并标脏（不写盘）。</summary>
    internal void ResetDefaultsToDirty()
    {
        PopulateFrom(DefaultTaskOptions.Default);
        foreach (var key in DefaultTaskOptionsWriter.KnownKeys) _dirty.Add(key);
        if (_printerColorRows.Count > 0)
        {
            _initializing = true;
            try
            {
                foreach (var row in _printerColorRows)
                {
                    SelectTag(row.Combo, string.Empty);
                    UpdatePrinterCapabilityText(row);
                }
            }
            finally
            {
                _initializing = false;
            }
        }

        UpdateDirtyHint();
    }

    private void OnSaveClick(object sender, RoutedEventArgs e)
    {
        try
        {
            SaveDirtyOptions();
            DialogResult = true;
        }
        catch (InvalidOperationException exception)
        {
            MessageBox.Show(this, exception.Message, "默认任务参数", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or NotSupportedException)
        {
            MessageBox.Show(this, "保存默认任务参数失败（原文件已保留）：" + exception.Message, "默认任务参数", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
    }
}
