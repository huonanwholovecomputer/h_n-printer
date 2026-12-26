using System.Globalization;
using System.IO;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using Hn.Desktop.Preferences;
using Hn.Persistence;

namespace Hn.Desktop.Settings;

/// <summary>
/// W1 默认任务参数对话框（default_task_options 的 23 个字段）。
///   · 显示走 DefaultTaskOptions.Read 归一快照；每个控件携带 Tag=Python 键名；
///   · 只有启用控件的用户改动才加入 dirty；禁用的灰控件（翻转轴/缩放/选区/工作表/封面页）不写回；
///   · 保存只写 dirty 键，走 DefaultTaskOptionsWriter.ApplyTo(doc, edited, keys)（保留未知嵌套键与未改旧原文）
///     + PrintConfigStore.Save（.bak + 原子写）；空 dirty 不写盘；配置损坏在打开时由调用方报错、不覆盖。
/// </summary>
public partial class DefaultTaskOptionsWindow : Window
{
    private readonly string _configPath;
    private PrintConfigDocument _document;
    private readonly DefaultTaskOptions _loaded;
    private readonly HashSet<string> _dirty = new(StringComparer.Ordinal);
    private bool _initializing = true;

    public IReadOnlyList<string> WrittenKeys { get; private set; } = Array.Empty<string>();
    public bool SavedAny => WrittenKeys.Count > 0;

    public DefaultTaskOptionsWindow() : this(AppPaths.PrintConfigPath)
    {
    }

    public DefaultTaskOptionsWindow(string configPath)
    {
        _configPath = Path.GetFullPath(configPath);
        InitializeComponent();
        _document = PrintConfigStore.Read(_configPath);
        _loaded = DefaultTaskOptions.Read(_document);
        PopulateFrom(_loaded);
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
        var count = EffectiveDirtyKeys().Count;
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
        if (keys.Count == 0)
        {
            WrittenKeys = Array.Empty<string>();
            return WrittenKeys;
        }

        // 嵌入设置窗时其它分类页可能已先写入/保存过配置：保存前重读最新文档，避免用旧快照覆盖其他键。
        _document = PrintConfigStore.Read(_configPath);
        var written = DefaultTaskOptionsWriter.ApplyTo(_document, edited, keys);
        if (written.Count > 0)
        {
            PrintConfigStore.Save(_configPath, _document);
        }

        WrittenKeys = written;
        return WrittenKeys;
    }

    /// <summary>嵌入设置窗用：把所有默认任务参数控件恢复到内置默认值并标脏（不写盘）。</summary>
    internal void ResetDefaultsToDirty()
    {
        PopulateFrom(DefaultTaskOptions.Default);
        foreach (var key in DefaultTaskOptionsWriter.KnownKeys) _dirty.Add(key);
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
