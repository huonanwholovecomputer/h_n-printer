using System.IO;
using System.Windows;
using System.Text.Json.Nodes;
using Hn.Cloud;

namespace Hn.Desktop.Interaction;

/// <summary>离线队列一行的展示模型（只读）。</summary>
public sealed record OfflineOrderRow(CloudStatusItem Item)
{
    public string OrderIdText => Item.OrderId > 0 ? Item.OrderId.ToString() : "—";
    public string StatusText => Item.Status switch
    {
        "accepted" => "✅ 已接单",
        "sent" => "✅ 已发送（回执）",
        "failed" => "❌ 失败回执",
        "abandoned" => "↩ 已放弃",
        _ => Item.Status,
    };
    public string TaskIdText => Item.TaskId is > 0 ? "#" + Item.TaskId : "—";
    public string QueuedAtText => Item.QueuedAt;
    public string SummaryText
    {
        get
        {
            var payload = Item.Payload;
            if (payload is null) return "—";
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
            if (parts.Count == 0)
            {
                var raw = payload.ToJsonString();
                return raw.Length > 90 ? raw[..90] + "…" : raw;
            }

            return string.Join(" · ", parts);
        }
    }
}

/// <summary>
/// D-8 离线未同步订单窗：读取 status_queue.json 的本机离线出站条目并展示；
/// 「一键重试上传」复用 CloudDesktopRuntime.SyncOnceAsync（在线重放 outbox：Delivered/Rejected 移出，Retry 保留）。
/// 未配置云端时不发起任何网络请求；不改写原始载荷（硬规矩 5：订单来源/回执原样重放）。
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
        IReadOnlyList<CloudStatusItem> items;
        try
        {
            items = new CloudStatusOutbox(_queuePath).ReadAll();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            OfflineGrid.ItemsSource = Array.Empty<OfflineOrderRow>();
            SummaryText.Text = "读取离线队列失败：" + exception.Message;
            return;
        }

        var rows = items.Select(item => new OfflineOrderRow(item)).ToList();
        OfflineGrid.ItemsSource = rows;
        if (rows.Count > 0) OfflineGrid.SelectedIndex = 0;
        SummaryText.Text = rows.Count == 0
            ? "没有离线未同步的订单（队列为空）。"
            : $"离线未同步：{rows.Count} 条（订单号去重 {items.Select(i => i.OrderId).Distinct().Count()} 单）；最后入队 {rows[^1].QueuedAtText}。";
        RetryButton.IsEnabled = rows.Count > 0;
    }

    private void OnRefreshClick(object sender, RoutedEventArgs e)
    {
        RefreshRows();
        StatusText.Text = "已重新读取 status_queue.json。";
    }

    private async void OnRetryClick(object sender, RoutedEventArgs e)
    {
        RetryButton.IsEnabled = false;
        StatusText.Text = "正在连接云端并重试上传离线队列…";
        try
        {
            await _window.EnsureCloudRuntimeAsync().ConfigureAwait(true);
            var runtime = _window.CloudRuntimeForTest;
            if (runtime is null || !runtime.IsRunning)
            {
                StatusText.Text = "云端未配置或运行时未启动，无法上传；请先在 选项 → 设置… 填写云端地址与令牌。";
                return;
            }

            await runtime.SyncOnceAsync().ConfigureAwait(true);
            RefreshRows();
            StatusText.Text = $"重试完成：剩余 {new CloudStatusOutbox(_queuePath).ReadAll().Count} 条待同步。";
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
