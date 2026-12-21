using System.Globalization;
using System.IO;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Threading;
using Hn.Cloud;
using Hn.Desktop.Preferences;
using Hn.Desktop.ViewModels;

namespace Hn.Desktop.Cloud;

public sealed record PublisherTrackerRow(long OrderId, string OrderNumber, string Target, string ModeText, string ScheduledAt, string Status, string StatusText, string PriceText)
{
    public bool CanCancel => Status is "scheduled" or "downloading" or "waiting" or "queued" or "accepted" or "printing" or "timeout";
}

/// <summary>「我提交的云端订单」追踪窗（对齐 publisher_tracker）：只读 /api/publisher/orders（本机提交单），定时轮询并更新本地 outbox 状态；取消需确认，printing 额外警示。</summary>
public partial class PublisherTrackerWindow : Window
{
    private static readonly Dictionary<string, string> StatusText = new()
    {
        ["scheduled"] = "等待下发文件", ["downloading"] = "目标设备下载中", ["waiting"] = "等待定时开始",
        ["queued"] = "排队等待目标设备", ["accepted"] = "已接单，准备打印", ["printing"] = "打印中",
        ["sent"] = "已完成", ["failed"] = "失败", ["timeout"] = "超时", ["canceled"] = "已取消",
        ["rejected"] = "已打回", ["abandoned"] = "操作员放弃",
    };
    private static readonly Dictionary<string, string> ModeText = new() { ["now"] = "立即", ["at"] = "指定时间", ["countdown"] = "倒计时" };

    private readonly PublisherSession _session;
    private readonly DispatcherTimer _timer;
    private readonly List<PublisherTrackerRow> _rows = new();
    private bool _busy;

    public PublisherTrackerWindow(string dataDirectory)
    {
        InitializeComponent();
        _session = PublisherSessionFactory.Create(dataDirectory);
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _timer.Tick += async (_, _) => await PollAsync().ConfigureAwait(true);
        Loaded += async (_, _) =>
        {
            if (!_session.IsConfigured || _session.Client is null)
            {
                StatusBlock.Text = _session.Error;
                return;
            }

            await PollAsync().ConfigureAwait(true);
            _timer.Start();
        };
        Closed += (_, _) =>
        {
            _timer.Stop();
            _session.Dispose();
        };
    }

    public PublisherTrackerWindow() : this(AppPaths.DataDirectory) { }

    private async Task PollAsync()
    {
        if (_busy || _session.Client is null) return;
        _busy = true;
        try
        {
            var result = await new PublisherPollService(_session.Client, _session.Store).PollOnceAsync().ConfigureAwait(true);
            if (!result.Success)
            {
                StatusBlock.Text = "轮询失败：" + result.Error;
                return;
            }

            _rows.Clear();
            var orders = result.Orders;
            if (orders.Count == 0)
            {
                foreach (var sub in _session.Store.ListTracking())
                {
                    if (sub.OrderId is not long orderId) continue;
                    _rows.Add(new PublisherTrackerRow(orderId, sub.OrderNumber.Length > 0 ? sub.OrderNumber : "#" + orderId, "—", "—", "—", sub.State, sub.State, "—"));
                }
            }
            else
            {
                foreach (var order in orders)
                {
                    var orderId = PublisherSubmitWorker.ReadLong(order["order_id"], 0);
                    var number = PublisherSubmitWorker.Text(order["order_number"]);
                    var target = PublisherSubmitWorker.Text(order["target_client_id"]);
                    var mode = PublisherSubmitWorker.Text(order["schedule_mode"]);
                    var scheduled = PublisherSubmitWorker.Text(order["scheduled_at"]);
                    var status = PublisherSubmitWorker.Text(order["status"]);
                    var reason = PublisherSubmitWorker.Text(order["status_reason"]);
                    var price = PublisherSubmitWorker.ReadLong(order["total_price"], 0);
                    var row = new PublisherTrackerRow(
                        orderId,
                        number.Length > 0 ? number : "#" + orderId,
                        target.Length > 0 ? target : "任意",
                        ModeText.TryGetValue(mode, out var modeLabel) ? modeLabel : "立即",
                        scheduled.Length > 0 ? scheduled : "—",
                        status,
                        (StatusText.TryGetValue(status, out var statusLabel) ? statusLabel : status) + (reason.Length > 0 ? "（" + reason + "）" : ""),
                        "¥" + price.ToString("0.00", CultureInfo.InvariantCulture));
                    _rows.Add(row);
                }
            }

            OrdersList.ItemsSource = null;
            OrdersList.ItemsSource = _rows.ToList();
            StatusBlock.Text = $"共 {_rows.Count} 条；只列出本机提交的内部单。";
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or PublisherException)
        {
            StatusBlock.Text = "轮询失败：" + exception.Message;
        }
        finally
        {
            _busy = false;
        }
    }

    private async void OnRefreshClick(object sender, RoutedEventArgs e) => await PollAsync().ConfigureAwait(true);

    private async void OnCancelClick(object sender, RoutedEventArgs e)
    {
        if (_session.Client is null || OrdersList.SelectedItem is not PublisherTrackerRow row || !row.CanCancel || _busy) return;
        var question = $"确认取消订单 #{row.OrderId}？";
        if (row.Status == "printing") question += "\n\n目标设备可能已经开始打印：取消不一定能阻止出纸。";
        if (MessageBox.Show(this, question, "取消订单", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        _busy = true;
        try
        {
            await _session.Client.CancelAsync(row.OrderId).ConfigureAwait(true);
            StatusBlock.Text = $"已发送取消请求：订单 #{row.OrderId}。";
            _busy = false;
            await PollAsync().ConfigureAwait(true);
        }
        catch (PublisherException exception)
        {
            StatusBlock.Text = "取消失败：" + exception.Message;
        }
        finally
        {
            _busy = false;
        }
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();
}
