using System.Globalization;
using System.IO;
using System.Text.Json.Nodes;
using System.Windows;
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
    private readonly PrintConfigDocument _document;
    private readonly PrintConfigSettings _loaded;
    private readonly HashSet<string> _dirty = new(StringComparer.Ordinal);
    private bool _initializing = true;
    private bool _startupDirty;

    /// <summary>上次保存实际写入的键（未改动时为空）。</summary>
    public IReadOnlyList<string> WrittenKeys { get; private set; } = Array.Empty<string>();

    /// <summary>保存后是否实际写过文件（false = 未改动、未写盘）。</summary>
    public bool SavedAny => WrittenKeys.Count > 0;

    /// <summary>本次保存是否成功写入了开机启动项。</summary>
    public bool StartupChanged { get; private set; }

    public SettingsWindow() : this(AppPaths.PrintConfigPath)
    {
    }

    public SettingsWindow(string configPath)
    {
        _configPath = Path.GetFullPath(configPath);
        InitializeComponent();
        _document = PrintConfigStore.Read(_configPath);
        _loaded = PrintConfigSettings.Read(_document);
        PopulateFrom(_loaded);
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
            BlankSplitAskBox.IsChecked = settings.BlankSplitAsk;
            BlankManualBox.Text = settings.BlankSplitThresholdManual.ToString("0.####", CultureInfo.InvariantCulture);
            BlankAutoBox.Text = settings.BlankSplitThresholdAuto.ToString("0.####", CultureInfo.InvariantCulture);
            ChunkSidesBox.Text = settings.BigJobChunkSides.ToString(CultureInfo.InvariantCulture);
            ChunkThresholdBox.Text = settings.BigJobChunkThreshold.ToString(CultureInfo.InvariantCulture);
            ChunkPauseBox.Text = settings.BigJobChunkPauseMs.ToString(CultureInfo.InvariantCulture);
            HealthGateBox.IsChecked = settings.PrinterHealthGate;
            StartupCheckBox.IsChecked = StartupRegistration.IsEnabledFor(StartupRegistration.CurrentExecutablePath());
        }
        finally
        {
            _initializing = false;
        }

        UpdateDirtyHint();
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
    internal IReadOnlyList<string> SaveDirtySettings()
    {
        if (!TryBuildEditedSettings(out var edited, out var error))
        {
            throw new InvalidOperationException(error);
        }

        var keys = EffectiveDirtyKeys();
        if (keys.Count == 0)
        {
            WrittenKeys = Array.Empty<string>();
            return WrittenKeys;
        }

        var written = PrintConfigSettingsWriter.ApplyTo(_document, edited, keys);
        if (written.Count > 0)
        {
            PrintConfigStore.Save(_configPath, _document);
        }

        WrittenKeys = written;
        return WrittenKeys;
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
    }
}
