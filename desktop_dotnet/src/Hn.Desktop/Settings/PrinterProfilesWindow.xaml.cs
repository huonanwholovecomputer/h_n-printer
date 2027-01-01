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
    /// <summary>嵌入设置窗时：表单值/选中队列变化后通知外部刷新「已修改」标记。</summary>
    internal event Action? FormStateChanged;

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
        FormStateChanged?.Invoke();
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
            var answer = AppMessageBox.Show(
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

    internal bool HasSelectedProfile => _originalCurrent is not null;

    /// <summary>当前页表单是否偏离模型默认值（用于「恢复本页默认」可用态；非法数字算偏离，便于用默认值恢复）。</summary>
    internal bool SectionDiffersFromDefaults(string section)
    {
        if (_originalCurrent is null) return false;
        var def = new PrinterProfile();
        if (string.Equals(section, "capability", StringComparison.Ordinal))
        {
            return (ManualDuplexBox.IsChecked == true) != def.ManualDuplex
                   || SelectedTag(FirstBox) != def.First
                   || (ReverseSecondBox.IsChecked == true) != def.ReverseSecond
                   || (SecondRotateBox.IsChecked == true) != def.SecondRotate180;
        }

        return !TryParseDouble(SpeedManualABox.Text, out var speedA) || speedA != def.SpeedManualA
               || !TryParseDouble(SpeedManualBBox.Text, out var speedB) || speedB != def.SpeedManualB
               || !TryParseDouble(GateRatioBox.Text, out var gate) || gate != def.GateRatio
               || !TryParseDouble(FlipReadySecBox.Text, out var flip) || flip != def.FlipReadySec
               || !int.TryParse(StackCapacityBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var capacity) || capacity != def.StackCapacity
               || !int.TryParse(StackWarnAfterSecBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var warn) || warn != def.StackWarnAfterSec
               || (LandscapeFillBox.IsChecked == true) != def.LandscapeFill
               || (NextOrderGateBox.IsChecked == true) != def.NextOrderGate
               || !string.Equals(NoteBox.Text ?? string.Empty, def.Note, StringComparison.Ordinal);
    }

    /// <summary>
    /// 嵌入设置窗用：把当前选中队列在本页的可编辑字段恢复为模型默认值并标脏（不写盘）。
    /// section="capability" 只重置双面能力/手动页序；section="speed" 只重置速度/闸门/攒批行为；null=全部。
    /// 自动双面人工结论（含显示选择）保持原值。没有选中任何队列时返回 false。
    /// </summary>
    internal bool ResetSelectedProfileToDefaults(string? section = null)
    {
        if (_originalCurrent is null || string.IsNullOrEmpty(_currentQueue)) return false;
        var def = new PrinterProfile();
        var resetAll = string.IsNullOrEmpty(section);
        var resetCapability = resetAll || string.Equals(section, "capability", StringComparison.Ordinal);
        var resetSpeed = resetAll || string.Equals(section, "speed", StringComparison.Ordinal);
        var keepAutoCapability = SelectedTag(AutoCapabilityBox);
        _initializing = true;
        try
        {
            if (resetCapability)
            {
                ManualDuplexBox.IsChecked = def.ManualDuplex;
                SelectTag(FirstBox, def.First);
                ReverseSecondBox.IsChecked = def.ReverseSecond;
                SecondRotateBox.IsChecked = def.SecondRotate180;
                // 已盖的人工双面结论不会被“恢复默认”改写：保存时不把 auto_capability 计入 dirty，显示也保持原选择。
                SelectTag(AutoCapabilityBox, keepAutoCapability);
            }

            if (resetSpeed)
            {
                SpeedManualABox.Text = def.SpeedManualA.ToString("0.####", CultureInfo.InvariantCulture);
                SpeedManualBBox.Text = def.SpeedManualB.ToString("0.####", CultureInfo.InvariantCulture);
                GateRatioBox.Text = def.GateRatio.ToString("0.####", CultureInfo.InvariantCulture);
                FlipReadySecBox.Text = def.FlipReadySec.ToString("0.####", CultureInfo.InvariantCulture);
                StackCapacityBox.Text = def.StackCapacity.ToString(CultureInfo.InvariantCulture);
                StackWarnAfterSecBox.Text = def.StackWarnAfterSec.ToString(CultureInfo.InvariantCulture);
                LandscapeFillBox.IsChecked = def.LandscapeFill;
                NextOrderGateBox.IsChecked = def.NextOrderGate;
                NoteBox.Text = def.Note;
            }
        }
        finally
        {
            _initializing = false;
        }

        if (resetCapability)
        {
            foreach (var key in new[] { "manual_duplex", "first", "reverse_second", "second_rotate_180" }) _dirty.Add(key);
        }

        if (resetSpeed)
        {
            foreach (var key in new[]
                     {
                         "speed_manual_a", "speed_manual_b", "gate_ratio", "flip_ready_sec",
                         "stack_capacity", "stack_warn_after_sec", "landscape_fill", "next_order_gate", "note",
                     })
            {
                _dirty.Add(key);
            }
        }

        UpdateDirtyHint();
        return true;
    }

    private static readonly HashSet<string> CapabilitySectionKeys = new(StringComparer.Ordinal)
    {
        "manual_duplex", "auto_capability", "first", "reverse_second", "second_rotate_180",
    };

    private static readonly HashSet<string> SpeedSectionKeys = new(StringComparer.Ordinal)
    {
        "speed_manual_a", "speed_manual_b", "gate_ratio", "flip_ready_sec",
        "stack_capacity", "stack_warn_after_sec", "landscape_fill", "next_order_gate", "note",
    };

    /// <summary>
    /// 嵌入设置窗用：按分类页只显示对应卡片（打印速度页=速度/闸门+攒批行为；打印机双面能力页=能力/手动页序）。
    /// 独立打开完整窗口时不调用（全部显示）。
    /// </summary>
    internal void ShowEmbeddedSections(string section)
    {
        var showCapability = !string.Equals(section, "speed", StringComparison.Ordinal);
        var showSpeed = !string.Equals(section, "capability", StringComparison.Ordinal);
        CapabilityCard.Visibility = showCapability ? Visibility.Visible : Visibility.Collapsed;
        SpeedCard.Visibility = showSpeed ? Visibility.Visible : Visibility.Collapsed;
        BehaviorCard.Visibility = showSpeed ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>
    /// 嵌入设置窗用：当前选中队列的表单是否存在未保存改动（相对上次读入/保存的档案；改回原值不算脏，非法数字算脏）。
    /// section 为 "speed"/"capability" 时只统计该页对应字段；null=全部。
    /// </summary>
    internal bool HasUnsavedChanges(string? section = null)
    {
        if (_originalCurrent is null) return false;
        var keys = EffectiveDirtyKeys();
        if (string.Equals(section, "speed", StringComparison.Ordinal)) keys = keys.Where(SpeedSectionKeys.Contains).ToList();
        else if (string.Equals(section, "capability", StringComparison.Ordinal)) keys = keys.Where(CapabilitySectionKeys.Contains).ToList();
        if (keys.Count == 0) return false;
        if (!TryBuildUpdatedProfile(out var updated, out _)) return true;
        return keys.Any(key => !SameEditableField(updated, _originalCurrent, key));
    }

    /// <summary>嵌入设置窗用：未保存改动涉及的字段数（按实际偏离原档案的字段累计，改回原值不计）。</summary>
    internal int CountUnsavedChanges()
    {
        if (_originalCurrent is null) return 0;
        var keys = EffectiveDirtyKeys();
        if (keys.Count == 0) return 0;
        if (!TryBuildUpdatedProfile(out var updated, out _)) return keys.Count;
        return keys.Count(key => !SameEditableField(updated, _originalCurrent, key));
    }

    private static bool SameEditableField(PrinterProfile a, PrinterProfile b, string key) => key switch
    {
        "manual_duplex" => a.ManualDuplex == b.ManualDuplex,
        "auto_capability" => a.AutoDuplex == b.AutoDuplex
                             && string.Equals(a.CapabilitySource ?? string.Empty, b.CapabilitySource ?? string.Empty, StringComparison.Ordinal),
        "first" => string.Equals(a.First ?? string.Empty, b.First ?? string.Empty, StringComparison.Ordinal),
        "reverse_second" => a.ReverseSecond == b.ReverseSecond,
        "second_rotate_180" => a.SecondRotate180 == b.SecondRotate180,
        "speed_manual_a" => a.SpeedManualA == b.SpeedManualA,
        "speed_manual_b" => a.SpeedManualB == b.SpeedManualB,
        "gate_ratio" => a.GateRatio == b.GateRatio,
        "flip_ready_sec" => a.FlipReadySec == b.FlipReadySec,
        "stack_capacity" => a.StackCapacity == b.StackCapacity,
        "stack_warn_after_sec" => a.StackWarnAfterSec == b.StackWarnAfterSec,
        "landscape_fill" => a.LandscapeFill == b.LandscapeFill,
        "next_order_gate" => a.NextOrderGate == b.NextOrderGate,
        "note" => string.Equals(a.Note ?? string.Empty, b.Note ?? string.Empty, StringComparison.Ordinal),
        _ => true,
    };

    private void OnSaveClick(object sender, RoutedEventArgs e)
    {
        try
        {
            SaveDirtyProfiles();
            DialogResult = true;
        }
        catch (InvalidOperationException exception)
        {
            AppMessageBox.Show(this, exception.Message, "双面能力与速度标定", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or NotSupportedException)
        {
            AppMessageBox.Show(this, "保存打印队列档案失败（原文件已保留）：" + exception.Message, "双面能力与速度标定", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
    }
}
