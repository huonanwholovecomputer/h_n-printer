using System.IO;
using System.Windows;
using System.Text.Json.Nodes;
using Hn.Cloud;
using Hn.Persistence;

namespace Hn.Desktop.Interaction;

/// <summary>离线未同步队列一行的展示模型（合并展示 SQLite 本地未同步订单 + status_queue.json 云单回执）。</summary>
public sealed record OfflineOrderRow(
    string OrderIdText,
    string StatusText,
    string TaskIdText,
    string QueuedAtText,
    string SummaryText)
{
    public static OfflineOrderRow FromOutbox(CloudStatusItem item)
    {
        var summary = "—";
        var payload = item.Payload;
        if (payload is not null)
        {
            var parts = new List<string>();
            void Add(string key, string label)
            {
                if (payload[key] is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0) parts.Add($"{label} {s}");
                else if (payload[key] is JsonValue n && n.TryGetValue<int>(out var i)) parts.Add($"{label} {i}");
            }

            Add("page_count", "页数");
            Add("copies", "份数");
            Add("duplex", "双面");
            Add("page_range", "范围");
            Add("owner_name", "归属");
            Add("error", "原因");
            if (parts.Count > 0) summary = string.Join(" · ", parts);
            else
            {
                var raw = payload.ToJsonString();
                summary = raw.Length > 90 ? raw[..90] + "…" : raw;
            }
        }

        var statusText = item.Status switch
        {
            "accepted" => "已接单",
            "sent" => "已发送（回执）",
            "failed" => "失败回执",
            "abandoned" => "↩ 已放弃",
            _ => item.Status,
        };
        return new OfflineOrderRow(
            item.OrderId > 0 ? item.OrderId.ToString() : "—",
            statusText,
            item.TaskId is > 0 ? "#" + item.TaskId : "—",
            item.QueuedAt,
            summary);
    }

    public static OfflineOrderRow FromLocalOrder(OfflineOrderRecord record)
    {
        var summary = $"归属 {(string.IsNullOrWhiteSpace(record.OwnerName) ? "—" : record.OwnerName)} · 已重试 {record.Attempts} 次";
        if (!string.IsNullOrWhiteSpace(record.LastError)) summary += $" · {record.LastError}";
        return new OfflineOrderRow(
            record.LocalOrderNumber,
            "本地单待补报",
            "本地",
            record.CreatedAt,
            summary);
    }
}

/// <summary>
/// D-8 离线未同步订单窗：合并读取 SQLite offline_orders.db（本地未同步订单）与 status_queue.json（云单回执队列）；
/// 「一键重试上传」同时重放本地离线订单（POST /api/local_orders）与云端回执 outbox。
/// </summary>
public partial class OfflineOrdersDialog : Window
{
    private readonly MainWindow _window;
    private readonly string _queuePath;

    public OfflineOrdersDialog(MainWindow window)
    {
        _window = window ?? throw new ArgumentNullException(nameof(window));
        _queuePath = CloudStatusOutbox.PathForDataDirectory(window.SprintDataDirectory);
        InitializeComponent();
        RefreshRows();
    }

    private void RefreshRows()
    {
        var rows = new List<OfflineOrderRow>();
        var localCount = 0;
        var outboxCount = 0;
        try
        {
            var localPending = OfflineOrderStore.ForDataDirectory(_window.SprintDataDirectory).ListPending();
            localCount = localPending.Count;
            rows.AddRange(localPending.Select(OfflineOrderRow.FromLocalOrder));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
        }

        try
        {
            var items = new CloudStatusOutbox(_queuePath).ReadAll();
            outboxCount = items.Count;
            rows.AddRange(items.Select(OfflineOrderRow.FromOutbox));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            SummaryText.Text = "读取离线队列失败：" + exception.Message;
        }

        OfflineGrid.ItemsSource = rows;
        if (rows.Count > 0) OfflineGrid.SelectedIndex = 0;
        SummaryText.Text = rows.Count == 0
            ? "没有离线未同步的订单（本地单与云端回执队列均为空）。"
            : $"离线未同步：共 {rows.Count} 条（本地未补报 {localCount} 单 + 云端回执 {outboxCount} 条）。";
        RetryButton.IsEnabled = rows.Count > 0;
    }

    private void OnRefreshClick(object sender, RoutedEventArgs e)
    {
        RefreshRows();
        StatusText.Text = "已重新读取 offline_orders.db 与 status_queue.json。";
    }

    private async void OnRetryClick(object sender, RoutedEventArgs e)
    {
        RetryButton.IsEnabled = false;
        StatusText.Text = "正在连接云端并重试上传离线订单与回执…";
        try
        {
            await _window.EnsureCloudRuntimeAsync().ConfigureAwait(true);
            var runtime = _window.CloudRuntimeForTest;
            if (runtime is null || !runtime.IsRunning)
            {
                StatusText.Text = "云端未配置或运行时未启动，无法上传；请先在 选项 → 设置… 填写云端地址与令牌。";
                return;
            }

            await _window.FlushOfflineLocalOrdersAsync().ConfigureAwait(true);
            await runtime.SyncOnceAsync().ConfigureAwait(true);
            RefreshRows();
            StatusText.Text = $"重试完成：剩余 {OfflineGrid.Items.Count} 条待同步。";
            _window.UpdateCloudBadge();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            StatusText.Text = "重试上传失败（条目已保留，稍后可再次重试）：" + exception.Message;
        }
        finally
        {
            RetryButton.IsEnabled = OfflineGrid.Items.Count > 0;
        }
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();
}
