using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using Hn.Persistence;

namespace Hn.Desktop.Interaction;

/// <summary>每周暂停规则的一行（可切换启用/停用）。</summary>
public sealed class PauseRuleRow : INotifyPropertyChanged
{
    private bool _enabled;

    public PauseRuleRow(string id, string name, string start, string end, IReadOnlyList<int> days, bool enabled)
    {
        Id = id;
        Name = name;
        Start = start;
        End = end;
        Days = days;
        _enabled = enabled;
    }

    public string Id { get; }
    public string Name { get; }
    public string Start { get; }
    public string End { get; }
    public IReadOnlyList<int> Days { get; }

    public bool Enabled
    {
        get => _enabled;
        set
        {
            if (_enabled == value) return;
            _enabled = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(EnabledText));
        }
    }

    public string EnabledText => Enabled ? "✅ 启用" : "⏸ 停用";
    public string TimeText => $"{Start} – {End}";
    public string DaysText => Days.Count == 7 ? "每天" : string.Join("、", Days.Select(DayName));

    public static string DayName(int day) => day switch
    {
        1 => "周一", 2 => "周二", 3 => "周三", 4 => "周四", 5 => "周五", 6 => "周六", 7 => "周日", _ => "?",
    };

    public JsonObject ToJson() => new()
    {
        ["id"] = Id,
        ["name"] = Name,
        ["enabled"] = Enabled,
        ["days"] = new JsonArray(Days.Select(d => (JsonNode?)d).ToArray()),
        ["start"] = Start,
        ["end"] = End,
    };

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>
/// D-11 暂停接单时段窗：编辑 order_schedule（启停 / 每周规则 / 手动覆盖），实时预览当前接单状态。
/// 只改「接收新订单」维度；转换 worker 独立（见 print_config.cloud_convert_worker）。
/// 保存走 CloudOrderScheduleStore（保留未知键、到期手动覆盖自动清理），不直接拼 print_config 全量。
/// </summary>
public partial class PauseScheduleDialog : Window
{
    private readonly MainWindow _window;
    private readonly ObservableCollection<PauseRuleRow> _rules = new();

    public PauseScheduleDialog(MainWindow window)
    {
        _window = window ?? throw new ArgumentNullException(nameof(window));
        InitializeComponent();
        RulesGrid.ItemsSource = _rules;
        LoadFromConfig();
    }

    private void LoadFromConfig()
    {
        var cfg = _window.ReadCloudOrderSchedule();
        EnabledCheck.IsChecked = cfg["enabled"] is JsonValue ev && ev.TryGetValue<bool>(out var enabled) ? enabled : true;
        _rules.Clear();
        if (cfg["rules"] is JsonArray rules)
        {
            foreach (var node in rules.OfType<JsonObject>())
            {
                var id = node["id"]?.GetValue<string>() ?? "rule-" + Guid.NewGuid().ToString("N")[..8];
                var name = node["name"]?.GetValue<string>() ?? "未命名时段";
                var start = node["start"]?.GetValue<string>() ?? "22:00";
                var end = node["end"]?.GetValue<string>() ?? "08:00";
                var days = node["days"] is JsonArray da
                    ? da.Select(d => d is JsonValue v && v.TryGetValue<int>(out var dInt) ? dInt : 0).Where(d => d is >= 1 and <= 7).Distinct().OrderBy(d => d).ToList()
                    : new List<int>();
                var isEnabled = node["enabled"] is JsonValue av && av.TryGetValue<bool>(out var ruleEnabled) ? ruleEnabled : true;
                _rules.Add(new PauseRuleRow(id, name, start, end, days, isEnabled));
            }
        }

        UpdateStateText();
    }

    private void UpdateStateText()
    {
        StateText.Text = "当前：" + _window.CloudOrderScheduleDescription();
    }

    private static bool TryParseClock(string? text, out string normalized)
    {
        normalized = "";
        var raw = (text ?? "").Trim();
        if (!TimeOnly.TryParseExact(raw, new[] { "HH:mm", "H:mm" }, CultureInfo.InvariantCulture, DateTimeStyles.None, out var time))
        {
            return false;
        }

        normalized = time.ToString("HH:mm", CultureInfo.InvariantCulture);
        return true;
    }

    private void OnAddRuleClick(object sender, RoutedEventArgs e)
    {
        if (!TryParseClock(StartBox.Text, out var start) || !TryParseClock(EndBox.Text, out var end))
        {
            StatusText.Text = "时间格式应为 HH:mm（24 小时制，例如 22:00 / 08:00）。";
            return;
        }

        var days = new List<int>();
        foreach (var (check, day) in new[] { (Day1, 1), (Day2, 2), (Day3, 3), (Day4, 4), (Day5, 5), (Day6, 6), (Day7, 7) })
        {
            if (check.IsChecked == true) days.Add(day);
        }

        if (days.Count == 0)
        {
            StatusText.Text = "请至少勾选一个星期（周一~周日）。";
            return;
        }

        var name = (RuleNameBox.Text ?? "").Trim();
        if (name.Length == 0) name = "未命名时段";
        if (name.Length > 60) name = name[..60];
        _rules.Add(new PauseRuleRow("rule-" + Guid.NewGuid().ToString("N")[..8], name, start, end, days, true));
        RulesGrid.ItemsSource = null;
        RulesGrid.ItemsSource = _rules;
        RuleNameBox.Text = "";
        StatusText.Text = $"已添加规则「{name}」{start}–{end}（点「保存并关闭」生效）。";
    }

    private void OnToggleRuleClick(object sender, RoutedEventArgs e)
    {
        if (RulesGrid.SelectedItem is not PauseRuleRow row)
        {
            StatusText.Text = "请先在列表中选择一条规则。";
            return;
        }

        row.Enabled = !row.Enabled;
        StatusText.Text = $"规则「{row.Name}」已{(row.Enabled ? "启用" : "停用")}（点「保存并关闭」生效）。";
    }

    private void OnDeleteRuleClick(object sender, RoutedEventArgs e)
    {
        if (RulesGrid.SelectedItem is not PauseRuleRow row)
        {
            StatusText.Text = "请先在列表中选择一条规则。";
            return;
        }

        _rules.Remove(row);
        StatusText.Text = $"已删除规则「{row.Name}」（点「保存并关闭」生效）。";
    }

    private void OnManualPauseClick(object sender, RoutedEventArgs e)
    {
        var cfg = _window.ReadCloudOrderSchedule();
        var minutes = int.TryParse((MinutesBox.Text ?? "").Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed > 0 ? parsed : (int?)null;
        var now = DateTime.Now;
        var updated = OrderSchedule.SetManualPause(cfg, minutes, null, (ReasonBox.Text ?? "").Trim(), now);
        _window.SaveCloudOrderSchedule(updated, now);
        UpdateStateText();
        StatusText.Text = minutes is { } m ? $"已手动暂停接单 {m} 分钟。" : "已手动暂停接单（持续到手动恢复）。";
    }

    private void OnManualResumeClick(object sender, RoutedEventArgs e)
    {
        var cfg = _window.ReadCloudOrderSchedule();
        var now = DateTime.Now;
        var updated = OrderSchedule.SetManualResume(cfg, now);
        _window.SaveCloudOrderSchedule(updated, now);
        UpdateStateText();
        StatusText.Text = "已手动恢复接单。";
    }

    private void OnSaveClick(object sender, RoutedEventArgs e)
    {
        // 以磁盘当前配置为底（保留 manual_override 与未知键），只替换 enabled / rules。
        var existing = _window.ReadCloudOrderSchedule();
        var next = new JsonObject
        {
            ["enabled"] = EnabledCheck.IsChecked == true,
            ["pause_policy"] = existing["pause_policy"]?.DeepClone() ?? "queue_on_server",
            ["manual_override"] = existing["manual_override"]?.DeepClone() ?? new JsonObject { ["mode"] = "none", ["until"] = "", ["reason"] = "" },
            ["rules"] = new JsonArray(_rules.Select(rule => (JsonNode?)rule.ToJson()).ToArray()),
        };
        _window.SaveCloudOrderSchedule(next, DateTime.Now);
        StatusText.Text = "已保存暂停接单时段。";
        Close();
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();
}
