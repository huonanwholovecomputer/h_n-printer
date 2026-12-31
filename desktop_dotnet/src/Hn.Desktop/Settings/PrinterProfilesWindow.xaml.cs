using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Hn.Desktop.Preferences;
using Hn.Persistence;

namespace Hn.Desktop.Settings;

/// <summary>
/// W1 双面能力与速度标定设置页（printer_profiles.json 编辑）：
///   · 按打印队列名读取；独立文件优先，缺失时从 print_config.json 的 printer_profiles 镜像兜底；文件损坏拒绝覆盖；
///   · 未知档案级/顶层字段由 PrinterProfile.ExtensionData / PrinterProfileStore 保真；
///   · 只应用实际改动的字段（dirty）；未改动不写盘；保存走 WriteFileWithBackup（.bak + 原子写）；
///   · 自动双面人工结论仅在用户显式选择 true/false 时写 auto_duplex 并把 capability_source 设为 manual；保持原值不改写；
///   · 切换队列若有未保存修改会先确认，取消则留在当前队列。
/// </summary>
public partial class PrinterProfilesWindow : Window
{
    private readonly string _configPath;
    private readonly string _profilesPath;
    private readonly Dictionary<string, JsonElement> _topLevelExtra;
    private Dictionary<string, PrinterProfile> _profiles;
    private PrinterProfile? _originalCurrent;
    private string? _currentQueue;
    private readonly HashSet<string> _dirty = new(StringComparer.Ordinal);
    private bool _initializing = true;

    public IReadOnlyList<string> WrittenKeys { get; private set; } = Array.Empty<string>();
    public bool SavedAny => WrittenKeys.Count > 0;
    public string? CurrentQueue => _currentQueue;

    public PrinterProfilesWindow() : this(AppPaths.PrintConfigPath)
    {
    }

    public PrinterProfilesWindow(string configPath)
    {
        _configPath = Path.GetFullPath(configPath);
        _profilesPath = PrinterProfileStore.ProfilesPathFor(_configPath);
        InitializeComponent();

        var configDoc = PrintConfigStore.Read(_configPath);
        var stored = PrinterProfileStore.ReadFile(_profilesPath);
        if (File.Exists(_profilesPath) && !stored.Healthy)
        {
            throw new InvalidDataException("printer_profiles.json 损坏或结构非法，拒绝覆盖（原文件已保留）");
        }

        _topLevelExtra = new Dictionary<string, JsonElement>(stored.TopLevelExtra, StringComparer.Ordinal);
        _profiles = new Dictionary<string, PrinterProfile>(stored.Profiles, StringComparer.Ordinal);
        // 独立文件缺失/尚无某队列时，用 print_config.json 的档案镜像兜底（同键独立文件优先）。
        if (configDoc.Root.TryGetPropertyValue("printer_profiles", out var mirrorNode) && mirrorNode is System.Text.Json.Nodes.JsonObject mirror)
        {
            foreach (var pair in mirror)
            {
                if (pair.Value is null || _profiles.ContainsKey(pair.Key))
                {
                    continue;
                }

                var element = JsonSerializer.SerializeToElement(pair.Value);
                if (element.ValueKind == JsonValueKind.Object)
                {
                    _profiles[pair.Key] = PrinterProfileStore.ParseProfile(element);
                }
            }
        }

        var queues = _profiles.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToList();
        _initializing = true;
        try
        {
            ProfileBox.ItemsSource = queues;
            if (queues.Count > 0)
            {
                ProfileBox.SelectedIndex = 0;
            }
            else
            {
                EmptyHintBlock.Visibility = Visibility.Visible;
                ProfileInfoBlock.Visibility = Visibility.Collapsed;
                FooterHint.Text = "没有可编辑的打印队列档案；请先建立档案。";
            }
        }
        finally
        {
            _initializing = false;
        }

        if (queues.Count > 0)
        {
            LoadSelectedProfile();
        }
    }

    private static PrinterProfile CloneProfile(PrinterProfile p) => new()
    {
        AutoDuplex = p.AutoDuplex,
        CapabilitySource = p.CapabilitySource,
        ManualDuplex = p.ManualDuplex,
        First = p.First,
        ReverseSecond = p.ReverseSecond,
        SecondRotate180 = p.SecondRotate180,
        VerifiedAt = p.VerifiedAt,
        VerifiedBy = p.VerifiedBy,
        Note = p.Note,
        SpeedSamples = p.SpeedSamples.Select(row => new List<double>(row)).ToList(),
        StackCapacity = p.StackCapacity,
        StackWarnAfterSec = p.StackWarnAfterSec,
        SpeedManualA = p.SpeedManualA,
        SpeedManualB = p.SpeedManualB,
        GateRatio = p.GateRatio,
        FlipReadySec = p.FlipReadySec,
        LandscapeFill = p.LandscapeFill,
        NextOrderGate = p.NextOrderGate,
        SupportsColor = p.SupportsColor,
        DefaultColorMode = p.DefaultColorMode,
        ExtensionData = new Dictionary<string, JsonElement>(p.ExtensionData),
    };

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

    private static string SelectedTag(ComboBox box) =>
        box.SelectedItem is ComboBoxItem item ? (item.Tag as string ?? string.Empty) : string.Empty;

    private void LoadSelectedProfile()
    {
        _currentQueue = ProfileBox.SelectedItem as string;
        if (string.IsNullOrEmpty(_currentQueue) || !_profiles.TryGetValue(_currentQueue, out var profile))
        {
            _originalCurrent = null;
            return;
        }

        _originalCurrent = CloneProfile(profile);
        PopulateFrom(profile);
        _dirty.Clear();
        UpdateDirtyHint();
    }

    private void PopulateFrom(PrinterProfile p)
    {
        _initializing = true;
        try
        {
            ManualDuplexBox.IsChecked = p.ManualDuplex;
            SelectTag(AutoCapabilityBox, p.CapabilitySource == "manual" && p.AutoDuplex is bool b ? (b ? "true" : "false") : "keep");
            SelectTag(FirstBox, p.First);
            ReverseSecondBox.IsChecked = p.ReverseSecond;
            SecondRotateBox.IsChecked = p.SecondRotate180;
            SpeedManualABox.Text = p.SpeedManualA.ToString("0.####", CultureInfo.InvariantCulture);
            SpeedManualBBox.Text = p.SpeedManualB.ToString("0.####", CultureInfo.InvariantCulture);
            GateRatioBox.Text = p.GateRatio.ToString("0.####", CultureInfo.InvariantCulture);
            FlipReadySecBox.Text = p.FlipReadySec.ToString("0.####", CultureInfo.InvariantCulture);
            StackCapacityBox.Text = p.StackCapacity.ToString(CultureInfo.InvariantCulture);
            StackWarnAfterSecBox.Text = p.StackWarnAfterSec.ToString(CultureInfo.InvariantCulture);
            LandscapeFillBox.IsChecked = p.LandscapeFill;
            NextOrderGateBox.IsChecked = p.NextOrderGate;
            NoteBox.Text = p.Note;
            var autoText = p.AutoDuplex is null ? "未记录" : p.AutoDuplex == true ? "支持" : "不支持";
            var source = string.IsNullOrWhiteSpace(p.CapabilitySource) ? "未记录" : p.CapabilitySource;
            var verified = string.IsNullOrWhiteSpace(p.VerifiedBy) && string.IsNullOrWhiteSpace(p.VerifiedAt)
                ? "未记录"
                : (p.VerifiedBy + " " + p.VerifiedAt).Trim();
            ProfileInfoBlock.Text = $"能力来源：{source}；自动双面结论：{autoText}；验证：{verified}；速度样本：{p.SpeedSamples.Count} 条。";
        }
        finally
        {
            _initializing = false;
        }
    }

    private string? KeyOf(object sender)
    {
        if (ReferenceEquals(sender, ManualDuplexBox)) return "manual_duplex";
        if (ReferenceEquals(sender, AutoCapabilityBox)) return "auto_capability";
        if (ReferenceEquals(sender, FirstBox)) return "first";
        if (ReferenceEquals(sender, ReverseSecondBox)) return "reverse_second";
        if (ReferenceEquals(sender, SecondRotateBox)) return "second_rotate_180";
        if (ReferenceEquals(sender, SpeedManualABox)) return "speed_manual_a";
        if (ReferenceEquals(sender, SpeedManualBBox)) return "speed_manual_b";
        if (ReferenceEquals(sender, GateRatioBox)) return "gate_ratio";
        if (ReferenceEquals(sender, FlipReadySecBox)) return "flip_ready_sec";
        if (ReferenceEquals(sender, StackCapacityBox)) return "stack_capacity";
        if (ReferenceEquals(sender, StackWarnAfterSecBox)) return "stack_warn_after_sec";
        if (ReferenceEquals(sender, LandscapeFillBox)) return "landscape_fill";
        if (ReferenceEquals(sender, NextOrderGateBox)) return "next_order_gate";
        if (ReferenceEquals(sender, NoteBox)) return "note";
        return null;
    }

    private List<string> EffectiveDirtyKeys()
    {
        var keys = _dirty.ToList();
        if (SelectedTag(AutoCapabilityBox) == "keep")
        {
            keys.Remove("auto_capability");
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
            ? "保存前会备份为 printer_profiles.json.bak，再原子写入；未改动的项不写回。"
            : $"已修改 {count} 项；只保存这些修改项（保存前备份为 printer_profiles.json.bak）。";
    }

    private void OnTrackedSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializing || ReferenceEquals(sender, ProfileBox))
        {
            return;
        }

        MarkDirty(KeyOf(sender));
    }

    private void OnTrackedBooleanChanged(object sender, RoutedEventArgs e)
    {
        if (_initializing)
        {
            return;
        }

        MarkDirty(KeyOf(sender));
    }

    private void OnTrackedTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_initializing)
        {
            return;
        }

        MarkDirty(KeyOf(sender));
    }

    private void OnProfileSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializing)
        {
            return;
        }

        if (_dirty.Count > 0 && !string.IsNullOrEmpty(_currentQueue) && ProfileBox.SelectedItem as string != _currentQueue)
        {
            var answer = MessageBox.Show(
                this,
                $"当前队列「{_currentQueue}」有未保存修改，切换后将放弃这些修改。是否继续切换？",
                "双面能力与速度标定",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);
            if (answer != MessageBoxResult.Yes)
            {
                _initializing = true;
                try
                {
                    ProfileBox.SelectedItem = _currentQueue;
                }
                finally
                {
                    _initializing = false;
                }

                return;
            }
        }

        LoadSelectedProfile();
    }

    private static bool TryParseDouble(string text, out double value) =>
        double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out value)
        && !double.IsNaN(value) && !double.IsInfinity(value);

    private bool TryBuildUpdatedProfile(out PrinterProfile updated, out string error)
    {
        error = string.Empty;
        updated = _originalCurrent is null ? new PrinterProfile() : CloneProfile(_originalCurrent);
        if (_originalCurrent is null || string.IsNullOrEmpty(_currentQueue))
        {
            error = "没有可保存的打印队列档案。";
            return false;
        }

        if (!TryParseDouble(SpeedManualABox.Text, out var speedA) || !TryParseDouble(SpeedManualBBox.Text, out var speedB)
            || !TryParseDouble(GateRatioBox.Text, out var gateRatio) || !TryParseDouble(FlipReadySecBox.Text, out var flipReady))
        {
            error = "速度 A、速度 B、闸门比例、翻页准备秒必须是数字。";
            return false;
        }

        if (!int.TryParse(StackCapacityBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var stackCapacity)
            || !int.TryParse(StackWarnAfterSecBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var stackWarn))
        {
            error = "攒批容量、攒批提醒必须是整数（秒）。";
            return false;
        }

        foreach (var key in EffectiveDirtyKeys())
        {
            switch (key)
            {
                case "manual_duplex":
                    updated.ManualDuplex = ManualDuplexBox.IsChecked == true;
                    break;
                case "auto_capability":
                    var tag = SelectedTag(AutoCapabilityBox);
                    if (tag is "true" or "false")
                    {
                        updated.AutoDuplex = tag == "true";
                        updated.CapabilitySource = "manual";
                    }

                    break;
                case "first":
                    updated.First = SelectedTag(FirstBox) == "even" ? "even" : "odd";
                    break;
                case "reverse_second":
                    updated.ReverseSecond = ReverseSecondBox.IsChecked == true;
                    break;
                case "second_rotate_180":
                    updated.SecondRotate180 = SecondRotateBox.IsChecked == true;
                    break;
                case "speed_manual_a":
                    updated.SpeedManualA = Math.Clamp(speedA, 0.0, 3600.0);
                    break;
                case "speed_manual_b":
                    updated.SpeedManualB = Math.Clamp(speedB, 0.0, 600.0);
                    break;
                case "gate_ratio":
                    updated.GateRatio = Math.Clamp(gateRatio, 0.0, 1.0);
                    break;
                case "flip_ready_sec":
                    updated.FlipReadySec = Math.Clamp(flipReady, 0.0, 3600.0);
                    break;
                case "stack_capacity":
                    updated.StackCapacity = Math.Clamp(stackCapacity, 10, 400);
                    break;
                case "stack_warn_after_sec":
                    updated.StackWarnAfterSec = Math.Clamp(stackWarn, 60, 24 * 3600);
                    break;
                case "landscape_fill":
                    updated.LandscapeFill = LandscapeFillBox.IsChecked == true;
                    break;
                case "next_order_gate":
                    updated.NextOrderGate = NextOrderGateBox.IsChecked == true;
                    break;
                case "note":
                    updated.Note = NoteBox.Text ?? string.Empty;
                    break;
            }
        }

        return true;
    }

    internal IReadOnlyList<string> SaveDirtyProfiles()
    {
        if (_originalCurrent is null || string.IsNullOrEmpty(_currentQueue))
        {
            WrittenKeys = Array.Empty<string>();
            return WrittenKeys;
        }

        var keys = EffectiveDirtyKeys();
        if (keys.Count == 0)
        {
            WrittenKeys = Array.Empty<string>();
            return WrittenKeys;
        }

        if (!TryBuildUpdatedProfile(out var updated, out var error))
        {
            throw new InvalidOperationException(error);
        }

        var copy = _profiles.ToDictionary(pair => pair.Key, pair => CloneProfile(pair.Value), StringComparer.Ordinal);
        copy[_currentQueue] = updated;
        PrinterProfileStore.WriteFileWithBackup(_profilesPath, copy, _topLevelExtra);
        _profiles = copy;
        _originalCurrent = CloneProfile(updated);
        _dirty.Clear();
        WrittenKeys = keys;
        UpdateDirtyHint();
        return WrittenKeys;
    }

    /// <summary>
    /// 嵌入设置窗用：把当前选中队列的可编辑档案字段恢复为模型默认值并标脏（不写盘）；自动双面人工结论保持原值。
    /// 没有选中任何队列时返回 false。
    /// </summary>
    internal bool ResetSelectedProfileToDefaults()
    {
        if (_originalCurrent is null || string.IsNullOrEmpty(_currentQueue)) return false;
        PopulateFrom(new PrinterProfile());
        foreach (var key in new[]
                 {
                     "manual_duplex", "first", "reverse_second", "second_rotate_180",
                     "speed_manual_a", "speed_manual_b", "gate_ratio", "flip_ready_sec",
                     "stack_capacity", "stack_warn_after_sec", "landscape_fill", "next_order_gate", "note",
                 })
        {
            _dirty.Add(key);
        }

        UpdateDirtyHint();
        return true;
    }

    private void OnSaveClick(object sender, RoutedEventArgs e)
    {
        try
        {
            SaveDirtyProfiles();
            DialogResult = true;
        }
        catch (InvalidOperationException exception)
        {
            MessageBox.Show(this, exception.Message, "双面能力与速度标定", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or NotSupportedException)
        {
            MessageBox.Show(this, "保存打印队列档案失败（原文件已保留）：" + exception.Message, "双面能力与速度标定", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
    }
}
