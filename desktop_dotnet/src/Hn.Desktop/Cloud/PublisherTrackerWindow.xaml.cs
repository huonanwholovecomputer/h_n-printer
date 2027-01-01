using System.IO;
using System.Windows;
using System.Windows.Threading;
using Hn.Cloud;
using Hn.Desktop.Preferences;

namespace Hn.Desktop.Cloud;

/// <summary>「我提交的云端订单」独立追踪窗（复用 PublisherWorkbenchLogic 与 PublisherPollService 口径；主窗口已优先集成进工作台追踪页）。</summary>
public partial class PublisherTrackerWindow : Window
{
    private readonly PublisherSession _session;
    private readonly DispatcherTimer _timer;
    private readonly List<PublisherTrackedOrderRow> _rows = new();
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
            foreach (var order in result.Orders)
            {
                _rows.Add(PublisherWorkbenchLogic.FormatTrackedOrder(order));
            }

            OrdersList.ItemsSource = null;
            OrdersList.ItemsSource = _rows.ToList();
            StatusBlock.Text = $"共 {_rows.Count} 条记录；本机发出的订单均在此实时追踪。";
            _timer.Interval = TimeSpan.FromSeconds(PublisherPollService.HasActiveOrders(result.Orders) ? 2 : 12);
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
        if (_session.Client is null || OrdersList.SelectedItem is not PublisherTrackedOrderRow row || !row.CanCancel || _busy) return;
        var question = $"确认取消订单 #{row.OrderId}？";
        if (string.Equals(row.Status, "printing", StringComparison.OrdinalIgnoreCase))
        {
            question += "\n\n目标主机可能已经开始打印：取消不一定能阻止出纸。";
        }
        if (AppMessageBox.Show(this, question, "取消订单", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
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
