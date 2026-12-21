using System.IO;
using System.Windows;
using Hn.Cloud;
using Hn.Desktop.Preferences;
using Hn.Persistence;

namespace Hn.Desktop.Cloud;

/// <summary>云端任务列表行（只读绑定模型）。</summary>
public sealed record CloudTaskRow
{
    public int TaskId { get; init; }
    public string OrderNumber { get; init; } = "";
    public string FileName { get; init; } = "";
    public string Source { get; init; } = "";
    public int Copies { get; init; }
    public string Duplex { get; init; } = "";
    public string PageRange { get; init; } = "";
    public string Status { get; init; } = "";
}

/// <summary>成功下载并带完整云端任务元数据的交接项（主窗口据此建打印任务/回执；不自动打印）。</summary>
public sealed record DownloadedCloudTask(CloudPrintTask Task, string LocalPath);

/// <summary>
/// W2 云端任务窗：显示云端连接状态与任务收件箱（来源/份数/双面/页码范围原样），
/// 支持刷新（HTTP 拉取待打印任务，按 task_id 去重）与下载选中任务文件（MD5 校验/缓存去重，只下载不自动打印）。
/// 打印仍由主窗口文件列表与既有打印管线控制，避免在无打印结果的情况下误报成功。
/// 配置来自 print_config.json 的 cloud_* 键（CloudClientOptions.FromConfig），不在此窗口改写配置；
/// 设备 token 自愈签发成功后只回写 cloud_device_token 键（PrintConfigStore 保真原子写）。
/// </summary>
public partial class CloudTasksWindow : Window
{
    private readonly CloudClientOptions _options;
    private readonly string _dataDirectory;
    private readonly bool _autoStart;
    private readonly bool _disposeRuntimeOnClose;
    private CloudDesktopRuntime? _runtime;
    private bool _initialized;
    private bool _busy;
    private bool _diagnostic;

    public CloudTasksWindow()
        : this(CloudClientOptions.FromConfig(null, AppPaths.DataDirectory), AppPaths.DataDirectory)
    {
    }

    public CloudTasksWindow(
        CloudClientOptions options,
        string dataDirectory,
        CloudDesktopRuntime? runtime = null,
        bool autoStart = true,
        bool disposeRuntimeOnClose = true)
    {
        InitializeComponent();
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _dataDirectory = Path.GetFullPath(dataDirectory);
        _autoStart = autoStart;
        _disposeRuntimeOnClose = disposeRuntimeOnClose;
        if (runtime is not null)
        {
            _runtime = runtime;
            AttachRuntime();
        }

        Loaded += OnLoaded;
        Closed += OnClosed;
    }

    public CloudDesktopRuntime? Runtime => _runtime;

    /// <summary>本次窗口内成功下载到本机的文件（供主窗口接续加入文件列表；不自动打印、不伪造回执）。</summary>
    public List<string> DownloadedPaths { get; } = new();

    public List<DownloadedCloudTask> DownloadedTasks { get; } = new();

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_initialized || _diagnostic)
        {
            return;
        }

        _initialized = true;
        if (_runtime is null)
        {
            if (!_options.IsConfigured)
            {
                ConnectionText.Text = "云端未启用或配置不完整：请在设置的云端配置中填写地址与令牌后重新打开。";
                RefreshButton.IsEnabled = false;
                DownloadButton.IsEnabled = false;
                StatusText.Text = "未连接云端；未发起任何网络请求。";
                return;
            }

            try
            {
                _runtime = new CloudDesktopRuntime(_options, _dataDirectory, onTokenIssued: PersistDeviceTokenAsync);
                AttachRuntime();
            }
            catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException)
            {
                ConnectionText.Text = "云端配置无效：" + exception.Message;
                RefreshButton.IsEnabled = false;
                DownloadButton.IsEnabled = false;
                StatusText.Text = "未连接云端。";
                return;
            }
        }

        try
        {
            if (_autoStart && !_runtime.IsRunning)
            {
                _runtime.Start();
            }

            UpdateConnectionText();
            RefreshRows();
            SetBusy(false);
        }
        catch (Exception exception) when (exception is InvalidOperationException or ArgumentException or IOException or UnauthorizedAccessException)
        {
            ConnectionText.Text = "云端启动失败：" + exception.Message;
            StatusText.Text = "云端未连接。";
            RefreshButton.IsEnabled = false;
            DownloadButton.IsEnabled = false;
        }
    }

    private void AttachRuntime()
    {
        if (_runtime is null) return;
        _runtime.TaskReceived += OnTaskReceived;
        _runtime.ConnectionStateChanged += OnConnectionStateChanged;
        _runtime.ConnectionLost += OnConnectionLost;
        _runtime.SyncFailed += OnSyncFailed;
        _runtime.ReconnectScheduled += OnReconnectScheduled;
    }

    private void DetachRuntime(CloudDesktopRuntime? runtime)
    {
        if (runtime is null) return;
        runtime.TaskReceived -= OnTaskReceived;
        runtime.ConnectionStateChanged -= OnConnectionStateChanged;
        runtime.ConnectionLost -= OnConnectionLost;
        runtime.SyncFailed -= OnSyncFailed;
        runtime.ReconnectScheduled -= OnReconnectScheduled;
    }

    private void PostUi(Action action)
    {
        if (Dispatcher.CheckAccess())
        {
            action();
        }
        else
        {
            Dispatcher.BeginInvoke(action);
        }
    }

    private void OnTaskReceived(object? sender, CloudPrintTask e) => PostUi(() =>
    {
        RefreshRows();
        StatusText.Text = $"收到云端任务 #{e.TaskId}（来源 {e.Source}）。";
    });

    private void OnConnectionStateChanged(object? sender, RealtimeChannelStateChanged e) => PostUi(() =>
    {
        UpdateConnectionText();
        if (e.State == RealtimeChannelState.Connected)
        {
            StatusText.Text = "云端已连接，正在同步待打印任务与定价…";
        }
    });

    private void OnConnectionLost(object? sender, Exception e) => PostUi(() =>
    {
        UpdateConnectionText();
        StatusText.Text = "云端连接中断：" + e.Message;
    });

    private void OnSyncFailed(object? sender, Exception e) => PostUi(() =>
    {
        UpdateConnectionText();
        StatusText.Text = "云端同步失败：" + e.Message;
    });

    private void OnReconnectScheduled(object? sender, CloudReconnectDecision decision) => PostUi(() =>
    {
        UpdateConnectionText();
        if (decision.ShouldStop)
        {
            StatusText.Text = "云端认证失败次数已达上限，自动重连已停止；请在设置中更新 token 后重新打开。";
        }
        else if (decision.Delay is { } delay)
        {
            StatusText.Text = $"云端将在 {Math.Max(1, (int)Math.Ceiling(delay.TotalSeconds))} 秒后重连。";
        }
    });

    private async Task PersistDeviceTokenAsync(CloudClientOptions updated)
    {
        try
        {
            var path = Path.Combine(_dataDirectory, "print_config.json");
            var document = PrintConfigStore.Read(path);
            document.SetString("cloud_device_token", updated.DeviceToken);
            PrintConfigStore.Save(path, document);
            PostUi(() => StatusText.Text = "本机专用 token 已重新签发并保存。");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            // 不把 token 写进任何日志；落盘失败时仍使用内存中新 token，下次启动会重试。
            PostUi(() => StatusText.Text = "新设备 token 未能写入配置文件（本机设置只读或配置损坏）：" + exception.Message);
        }

        await Task.CompletedTask;
    }

    private void UpdateConnectionText()
    {
        if (_runtime is null)
        {
            return;
        }

        var state = _runtime.Session.State;
        ConnectionText.Text = state switch
        {
            RealtimeChannelState.Connected => $"已连接云端：{_runtime.Options.ApiUrl}（设备 {_runtime.Options.ClientId}）",
            RealtimeChannelState.Connecting => "正在连接云端…",
            RealtimeChannelState.Reconnecting => "正在重新连接云端…",
            RealtimeChannelState.Faulted => "云端连接失败：" + (_runtime.LastError?.Message ?? "未知错误"),
            _ => _runtime.IsRunning ? "云端未连接，等待重连…" : "云端未连接。",
        };
    }

    private void RefreshRows()
    {
        if (_runtime is null)
        {
            return;
        }

        var selectedId = (TasksList.SelectedItem as CloudTaskRow)?.TaskId;
        var rows = _runtime.SnapshotPending()
            .OrderBy(task => task.TaskId)
            .Select(task =>
            {
                var downloaded = _runtime.TryGetDownloaded(task.TaskId);
                var status = downloaded is null ? "待下载" : downloaded.Success ? "已下载" : "下载失败";
                return new CloudTaskRow
                {
                    TaskId = task.TaskId,
                    OrderNumber = task.OrderNumber,
                    FileName = task.FileName,
                    Source = task.Source,
                    Copies = task.Copies,
                    Duplex = task.Duplex,
                    PageRange = task.PageRange,
                    Status = status,
                };
            })
            .ToList();
        TasksList.ItemsSource = rows;
        if (selectedId is { } id)
        {
            TasksList.SelectedItem = rows.FirstOrDefault(row => row.TaskId == id);
        }
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        var available = !busy && _runtime is not null && _runtime.IsRunning;
        RefreshButton.IsEnabled = available;
        DownloadButton.IsEnabled = available;
    }

    private async void OnRefreshClick(object sender, RoutedEventArgs e)
    {
        if (_runtime is null || _busy) return;
        SetBusy(true);
        try
        {
            var result = await _runtime.PullPendingAsync();
            StatusText.Text = result.Success
                ? $"已刷新：新增 {result.Accepted}，重复 {result.Duplicates}，无效 {result.Invalid}。"
                : "刷新失败：" + result.Error;
            RefreshRows();
        }
        catch (Exception exception)
        {
            StatusText.Text = "刷新失败：" + exception.Message;
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async void OnDownloadClick(object sender, RoutedEventArgs e)
    {
        if (_runtime is null || _busy) return;
        if (TasksList.SelectedItem is not CloudTaskRow row)
        {
            StatusText.Text = "请先在列表中选择一个云端任务。";
            return;
        }

        SetBusy(true);
        try
        {
            var result = await _runtime.DownloadTaskAsync(row.TaskId);
            StatusText.Text = result.Success
                ? $"已下载任务 #{row.TaskId}：{result.LocalPath}（{(result.FromCache ? "缓存命中" : "新下载")}，MD5 {result.SourceMd5}）"
                : $"任务 #{row.TaskId} 下载失败：{result.Error}";
            if (result.Success && !string.IsNullOrWhiteSpace(result.LocalPath)
                && !DownloadedPaths.Contains(result.LocalPath!, StringComparer.OrdinalIgnoreCase))
            {
                DownloadedPaths.Add(result.LocalPath!);
                if (_runtime is not null && _runtime.TryGetPending(row.TaskId, out var downloadedTask) && downloadedTask is not null
                    && !DownloadedTasks.Any(item => item.Task.TaskId == downloadedTask.TaskId))
                {
                    DownloadedTasks.Add(new DownloadedCloudTask(downloadedTask, result.LocalPath!));
                }
            }
            RefreshRows();
        }
        catch (Exception exception)
        {
            StatusText.Text = $"任务 #{row.TaskId} 下载失败：" + exception.Message;
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    private async void OnClosed(object? sender, EventArgs e)
    {
        var runtime = _runtime;
        _runtime = null;
        DetachRuntime(runtime);
        if (runtime is not null && _disposeRuntimeOnClose)
        {
            try
            {
                await runtime.DisposeAsync();
            }
            catch (Exception)
            {
            }
        }
    }

    /// <summary>仅诊断/渲染使用：注入演示行并跳过真实网络/运行时启动。</summary>
    internal void InitializeForDiagnostics() => OnLoaded(this, new RoutedEventArgs());

    /// <summary>仅诊断/渲染使用：注入演示行并跳过真实网络/运行时启动。</summary>
    internal void LoadDiagnosticRows(string connectionText, IEnumerable<CloudTaskRow> rows, string statusText)
    {
        _diagnostic = true;
        ConnectionText.Text = connectionText;
        TasksList.ItemsSource = rows.ToList();
        StatusText.Text = statusText;
        RefreshButton.IsEnabled = false;
        DownloadButton.IsEnabled = false;
    }
}
