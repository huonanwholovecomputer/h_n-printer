using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Threading;
using Hn.Cloud;
using Hn.Desktop.Preferences;
using Hn.Persistence;

namespace Hn.Desktop.Cloud;

/// <summary>云端任务文件行（诊断/演示与旧版兼容用的只读绑定模型）。</summary>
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
/// 云端任务窗的订单行（对齐 Python CloudTaskListWindow 按订单分组）：
///   · 订单号 / 文件数 / 总页数 / 成员 / 来源 / 备注 / 状态；来源一律中文人话，绝不暴露 wechat/app/local；
///   · 同一订单的多份文件合并成一行，操作（添加到新标签页 / 打回）以整单为单位；
///   · StatusText / CanOperate 可通知界面，添加成功后该行保留为「已添加到标签页」且按钮禁用。
/// </summary>
public sealed class CloudOrderRow : INotifyPropertyChanged
{
    private string _statusText;
    private bool _canOperate = true;

    public CloudOrderRow(IReadOnlyList<CloudPrintTask> tasks)
    {
        ArgumentNullException.ThrowIfNull(tasks);
        if (tasks.Count == 0) throw new ArgumentException("订单至少包含一个任务", nameof(tasks));
        Tasks = tasks.OrderBy(t => t.TaskId).ToList();
        DiagnosticRows = Array.Empty<CloudTaskRow>();
        FirstTaskId = Tasks.Min(t => t.TaskId);
        OrderNumber = Tasks.Select(t => (t.OrderNumber ?? "").Trim()).FirstOrDefault(n => n.Length > 0) ?? "";
        OrderId = Tasks.Select(t => t.OrderId).FirstOrDefault(id => id is > 0);
        OrderKey = OrderNumber.Length > 0 ? "order:" + OrderNumber : $"task:{FirstTaskId}";
        DisplayOrder = OrderNumber.Length > 0 ? OrderNumber : $"任务 #{FirstTaskId}";
        FileCount = Tasks.Count;
        var sumPages = 0;
        var allPagesKnown = true;
        foreach (var t in Tasks)
        {
            var p = t.Raw["page_count"] is System.Text.Json.Nodes.JsonValue pv && pv.TryGetValue<int>(out var pi) ? pi : 0;
            if (p > 0) sumPages += p * Math.Max(1, t.Copies);
            else allPagesKnown = false;
        }
        TotalPagesText = sumPages > 0 ? (allPagesKnown ? sumPages.ToString(System.Globalization.CultureInfo.InvariantCulture) : $"{sumPages}+") : "—";
        // 对齐 Python cloud_dialogs.py:201-208：优先展示 bound_owner_name，回退 owner_name
        MemberText = FirstNonEmpty(Tasks.Select(t => t.BoundOwnerName).Concat(Tasks.Select(t => t.OwnerName))) ?? "—";
        SourceText = MapSource(Tasks.Select(t => t.Source).FirstOrDefault(s => !string.IsNullOrWhiteSpace(s)));
        RemarkText = FirstNonEmpty(Tasks.Select(t => t.Remark)) ?? "—";
        _statusText = "待确认";
    }

    /// <summary>诊断/演示用：把若干 CloudTaskRow 合成一个订单行（不触网、不真实下载）。</summary>
    internal CloudOrderRow(IReadOnlyList<CloudTaskRow> rows)
    {
        if (rows.Count == 0) throw new ArgumentException("订单至少包含一个任务行", nameof(rows));
        DiagnosticRows = rows.ToList();
        Tasks = Array.Empty<CloudPrintTask>();
        FirstTaskId = DiagnosticRows.Min(r => r.TaskId);
        OrderNumber = DiagnosticRows.Select(r => (r.OrderNumber ?? "").Trim()).FirstOrDefault(n => n.Length > 0) ?? "";
        OrderKey = OrderNumber.Length > 0 ? "order:" + OrderNumber : $"task:{FirstTaskId}";
        DisplayOrder = OrderNumber.Length > 0 ? OrderNumber : $"任务 #{FirstTaskId}";
        FileCount = DiagnosticRows.Count;
        TotalPagesText = "—";
        MemberText = "—";
        SourceText = MapSource(DiagnosticRows.Select(r => r.Source).FirstOrDefault(s => !string.IsNullOrWhiteSpace(s)));
        RemarkText = "—";
        _statusText = DiagnosticRows.All(r => r.Status == "已下载") ? "已下载，待添加": "待确认";
    }

    public IReadOnlyList<CloudPrintTask> Tasks { get; }
    internal IReadOnlyList<CloudTaskRow> DiagnosticRows { get; }
    public string OrderKey { get; }
    public int? OrderId { get; }
    public string OrderNumber { get; }
    public string DisplayOrder { get; }
    public int FirstTaskId { get; }
    public int FileCount { get; }
    public string TotalPagesText { get; }
    public string MemberText { get; }
    public string SourceText { get; }
    public string RemarkText { get; }
    public string FileNamesText => DiagnosticRows.Count > 0
        ? string.Join("、", DiagnosticRows.Select(r => r.FileName))
        : string.Join("、", Tasks.Select(t => t.FileName));

    public string StatusText
    {
        get => _statusText;
        set
        {
            if (_statusText == value) return;
            _statusText = value;
            OnPropertyChanged();
        }
    }

    public bool CanOperate
    {
        get => _canOperate;
        set
        {
            if (_canOperate == value) return;
            _canOperate = value;
            OnPropertyChanged();
        }
    }

    public static string MapSource(string? source) => (source ?? "").Trim() switch
    {
        "" => "—",
        "wechat" => "微信小程序",
        "app" => "手机端",
        "local" => "本机",
        "admin" => "管理员",
        "miniprogram" => "微信小程序",
        _ => source!.Trim(),
    };

    private static string? FirstNonEmpty(IEnumerable<string?> values) =>
        values.Select(v => (v ?? "").Trim()).FirstOrDefault(v => v.Length > 0);

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>
/// 云端任务列表窗口（对齐 Python CloudTaskListWindow）：按订单分组管理待确认的云端打印任务。
///   · 每单显示订单号/文件数/总页数/成员/来源/备注/状态，支持单单「添加到新标签页」与「打回」；
///   · 底部「全部添加到新标签页」「全部打回」；待确认任务清空后按设定分钟/秒自动关闭；
///   · 添加到新标签页 = 下载全部文件并交给主窗口入列，仍由操作员点「开始打印」，不自动打印；
///   · 打回 = 对该订单全部任务调用 FailTaskAsync 上报云端失败并移出待确认列表。
/// 配置来自 print_config.json 的 cloud_* 键；设备 token 自愈签发成功后只回写 cloud_device_token 键。
/// </summary>
public partial class CloudTasksWindow : Window
{
    private readonly CloudClientOptions _options;
    private readonly string _dataDirectory;
    private readonly bool _autoStart;
    private readonly bool _disposeRuntimeOnClose;
    private readonly Func<DownloadedCloudTask, Task>? _addToTabHandler;
    private readonly Func<CloudOrderRow, IReadOnlyList<DownloadedCloudTask>, Task<(bool Ok, string? Error)>>? _acceptOrderHandler;
    private readonly HashSet<int> _deliveredTaskIds = new();
    private readonly Dictionary<string, string> _statusOverrides = new(StringComparer.Ordinal);
    private readonly DispatcherTimer _autoCloseTimer;
    private CloudDesktopRuntime? _runtime;
    private IReadOnlyList<CloudOrderRow> _orders = Array.Empty<CloudOrderRow>();
    private bool _initialized;
    private bool _busy;
    private bool _diagnostic;
    private bool _everHadPending;
    private bool _forceClosing;
    private DateTimeOffset? _idleDeadline;

    public CloudTasksWindow()
        : this(CloudClientOptions.FromConfig(null, AppPaths.DataDirectory), AppPaths.DataDirectory)
    {
    }

    public CloudTasksWindow(
        CloudClientOptions options,
        string dataDirectory,
        CloudDesktopRuntime? runtime = null,
        bool autoStart = true,
        bool disposeRuntimeOnClose = true,
        Func<DownloadedCloudTask, Task>? addToTabHandler = null,
        Func<CloudOrderRow, IReadOnlyList<DownloadedCloudTask>, Task<(bool Ok, string? Error)>>? acceptOrderHandler = null)
    {
        InitializeComponent();
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _dataDirectory = Path.GetFullPath(dataDirectory);
        _autoStart = autoStart;
        _disposeRuntimeOnClose = disposeRuntimeOnClose;
        _addToTabHandler = addToTabHandler;
        _acceptOrderHandler = acceptOrderHandler;
        if (runtime is not null)
        {
            _runtime = runtime;
            AttachRuntime();
        }

        _autoCloseTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _autoCloseTimer.Tick += OnAutoCloseTick;
        _autoCloseTimer.Start();
        Loaded += OnLoaded;
        Closing += OnClosingGuard;
        Closed += OnClosed;
    }

    /// <summary>外部通知（例如非模态常驻窗在后台收到新下载任务后）即时刷新订单列表。</summary>
    internal void RefreshFromRuntime(string? statusMessage = null)
    {
        PostUi(() =>
        {
            UpdateConnectionText();
            RefreshRows();
            if (!string.IsNullOrWhiteSpace(statusMessage))
            {
                StatusText.Text = statusMessage;
            }
        });
    }

    public CloudDesktopRuntime? Runtime => _runtime;

    /// <summary>本次窗口内成功下载到本机的文件（供主窗口接续加入文件列表；不自动打印、不伪造回执）。</summary>
    public List<string> DownloadedPaths { get; } = new();

    public List<DownloadedCloudTask> DownloadedTasks { get; } = new();

    /// <summary>该任务是否已通过「添加到新标签页」回调即时交付给主窗口（避免关窗后重复入列）。</summary>
    public bool WasDelivered(int taskId) => _deliveredTaskIds.Contains(taskId);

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
                AddAllButton.IsEnabled = false;
                RejectAllButton.IsEnabled = false;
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
                AddAllButton.IsEnabled = false;
                RejectAllButton.IsEnabled = false;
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
            AddAllButton.IsEnabled = false;
            RejectAllButton.IsEnabled = false;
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
        _runtime.OrderCanceled += OnOrderCanceled;
    }

    private void DetachRuntime(CloudDesktopRuntime? runtime)
    {
        if (runtime is null) return;
        runtime.TaskReceived -= OnTaskReceived;
        runtime.ConnectionStateChanged -= OnConnectionStateChanged;
        runtime.ConnectionLost -= OnConnectionLost;
        runtime.SyncFailed -= OnSyncFailed;
        runtime.ReconnectScheduled -= OnReconnectScheduled;
        runtime.OrderCanceled -= OnOrderCanceled;
    }

    private void OnOrderCanceled(object? sender, System.Text.Json.Nodes.JsonObject e) => PostUi(() =>
    {
        var orderNum = e["order_number"]?.ToString() ?? e["order_id"]?.ToString() ?? "";
        StatusText.Text = string.IsNullOrWhiteSpace(orderNum)
            ? "有云端订单已被取消，列表已刷新。"
            : $"云端订单 {orderNum} 已被取消，已从待确认列表移出。";
        RefreshRows();
    });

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
        StatusText.Text = $"收到云端任务 #{e.TaskId}（来源 {CloudOrderRow.MapSource(e.Source)}）。";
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
            _ => _runtime.IsRunning ? "云端未连接，等待重连…": "云端未连接。",
        };
    }

    /// <summary>把待确认任务按订单（订单号优先；缺订单号按单任务成单）分组并排序。</summary>
    public static List<CloudOrderRow> BuildOrders(IEnumerable<CloudPrintTask> tasks) =>
        tasks
            .GroupBy(t => string.IsNullOrWhiteSpace(t.OrderNumber) ? $"task:{t.TaskId}": "order:" + t.OrderNumber.Trim())
            .Select(g => new CloudOrderRow(g.ToList()))
            .OrderBy(o => o.FirstTaskId)
            .ToList();

    private void RefreshRows()
    {
        if (_runtime is null)
        {
            return;
        }

        var selectedKey = (OrdersGrid.SelectedItem as CloudOrderRow)?.OrderKey;
        var pending = _runtime.SnapshotPending();
        var orders = BuildOrders(pending);
        foreach (var order in orders)
        {
            if (_statusOverrides.TryGetValue(order.OrderKey, out var status))
            {
                order.StatusText = status;
                order.CanOperate = !status.StartsWith("已添加到标签页", StringComparison.Ordinal);
                continue;
            }

            var downloaded = order.Tasks.Count(t => _runtime.TryGetDownloaded(t.TaskId) is { Success: true });
            order.StatusText = downloaded == 0
                ? "待确认"
                : downloaded >= order.Tasks.Count
                    ? "已下载，待添加"
                    : $"已下载 {downloaded}/{order.Tasks.Count}";
            order.CanOperate = true;
        }

        _orders = orders;
        OrdersGrid.ItemsSource = orders;
        if (selectedKey is not null)
        {
            OrdersGrid.SelectedItem = orders.FirstOrDefault(o => o.OrderKey == selectedKey);
        }

        OrdersSummary.Text = $"待确认：{orders.Count(o => o.CanOperate)} 单 · {orders.Where(o => o.CanOperate).Sum(o => o.Tasks.Count)} 个文件";
        if (pending.Count > 0)
        {
            _everHadPending = true;
            _idleDeadline = null;
        }
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        var available = !busy && (_diagnostic || (_runtime is not null && _runtime.IsRunning));
        RefreshButton.IsEnabled = available;
        AddAllButton.IsEnabled = available;
        RejectAllButton.IsEnabled = available && _orders.Any(o => o.CanOperate);
    }

    // ── 自动关闭 ───────────────────────────────────────────────

    private TimeSpan AutoCloseDelay()
    {
        var minutes = int.TryParse((AutoCloseMinutesBox.Text ?? "").Trim(), out var m) ? Math.Clamp(m, 0, 1440) : 0;
        var seconds = int.TryParse((AutoCloseSecondsBox.Text ?? "").Trim(), out var s) ? Math.Clamp(s, 0, 59) : 0;
        return TimeSpan.FromSeconds(minutes * 60 + seconds);
    }

    private void OnAutoCloseTick(object? sender, EventArgs e)
    {
        if (_diagnostic || _runtime is null) return;
        var activePending = _orders.Any(o => o.CanOperate) || _runtime.SnapshotPending().Count > 0;
        if (activePending)
        {
            _everHadPending = true;
            _idleDeadline = null;
            return;
        }

        if (!_everHadPending) return;
        var delay = AutoCloseDelay();
        if (delay <= TimeSpan.Zero) return;
        _idleDeadline ??= DateTimeOffset.UtcNow.Add(delay);
        var remaining = _idleDeadline.Value - DateTimeOffset.UtcNow;
        if (remaining <= TimeSpan.Zero)
        {
            _autoCloseTimer.Stop();
            _forceClosing = true;
            Close();
            return;
        }

        var sec = Math.Max(0, (int)Math.Ceiling(remaining.TotalSeconds));
        OrdersSummary.Text = $"待确认：0 单 · 将在 {sec / 60:D2}:{sec % 60:D2} 后自动关闭";
    }

    // ── 订单操作 ───────────────────────────────────────────────

    private async Task<(bool Ok, string? Error)> DownloadOrderAsync(CloudOrderRow order)
    {
        if (_runtime is null) return (false, "云端未连接");
        var batch = new List<DownloadedCloudTask>(order.Tasks.Count);
        foreach (var task in order.Tasks)
        {
            if (_deliveredTaskIds.Contains(task.TaskId)) continue;
            var existing = _runtime.TryGetDownloaded(task.TaskId);
            var result = existing is { Success: true, LocalPath: not null }
                ? existing
                : await _runtime.DownloadTaskAsync(task.TaskId).ConfigureAwait(true);
            if (!result.Success || string.IsNullOrWhiteSpace(result.LocalPath))
            {
                return (false, $"任务 #{task.TaskId} 下载失败：{result.Error ?? "未知错误"}");
            }

            var localPath = result.LocalPath!;
            if (!DownloadedPaths.Contains(localPath, StringComparer.OrdinalIgnoreCase))
            {
                DownloadedPaths.Add(localPath);
            }

            var delivered = new DownloadedCloudTask(task, localPath);
            if (!DownloadedTasks.Any(item => item.Task.TaskId == task.TaskId))
            {
                DownloadedTasks.Add(delivered);
            }
            batch.Add(delivered);
        }

        if (_acceptOrderHandler is not null && batch.Count > 0)
        {
            var (ok, error) = await _acceptOrderHandler(order, batch).ConfigureAwait(true);
            if (!ok)
            {
                return (false, error ?? "接单失败");
            }
            foreach (var item in batch) _deliveredTaskIds.Add(item.Task.TaskId);
            _runtime.MarkTasksAccepted(order.Tasks.Select(t => t.TaskId));
            return (true, null);
        }

        if (_addToTabHandler is not null)
        {
            foreach (var item in batch)
            {
                _deliveredTaskIds.Add(item.Task.TaskId);
                await _addToTabHandler(item).ConfigureAwait(true);
            }
        }

        foreach (var task in order.Tasks) _deliveredTaskIds.Add(task.TaskId);
        _runtime.MarkTasksAccepted(order.Tasks.Select(t => t.TaskId));
        return (true, null);
    }

    private async void OnAddOrderClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not CloudOrderRow order || !order.CanOperate) return;
        if (_diagnostic)
        {
            _statusOverrides[order.OrderKey] = "已添加到标签页";
            order.StatusText = "已添加到标签页";
            order.CanOperate = false;
            StatusText.Text = $"[诊断] 订单 {order.DisplayOrder}：已添加到新标签页（演示，不联网）。";
            OrdersSummary.Text = $"待确认：{_orders.Count(o => o.CanOperate)} 单 · {_orders.Where(o => o.CanOperate).Sum(o => o.Tasks.Count)} 个文件";
            return;
        }

        if (_runtime is null || _busy)
        {
            StatusText.Text = "云端未连接或正在处理，请稍候。";
            return;
        }

        SetBusy(true);
        try
        {
            var (ok, error) = await DownloadOrderAsync(order).ConfigureAwait(true);
            if (!ok)
            {
                StatusText.Text = $"订单 {order.DisplayOrder}：{error}";
                return;
            }

            _statusOverrides[order.OrderKey] = "已添加到标签页";
            StatusText.Text = $"订单 {order.DisplayOrder}：已下载 {order.Tasks.Count} 个文件并添加到新标签页（不自动打印）。";
            RefreshRows();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            StatusText.Text = $"订单 {order.DisplayOrder} 添加到新标签页失败：" + exception.Message;
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async void OnRejectOrderClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not CloudOrderRow order || !order.CanOperate) return;
        if (_diagnostic)
        {
            order.StatusText = "↩ 已打回";
            order.CanOperate = false;
            StatusText.Text = $"[诊断] 订单 {order.DisplayOrder}：已打回（演示，不联网）。";
            OrdersSummary.Text = $"待确认：{_orders.Count(o => o.CanOperate)} 单 · {_orders.Where(o => o.CanOperate).Sum(o => o.Tasks.Count)} 个文件";
            return;
        }

        if (_runtime is null || _busy)
        {
            StatusText.Text = "云端未连接或正在处理，请稍候。";
            return;
        }

        SetBusy(true);
        try
        {
            var res = await _runtime.RejectOrderAsync(order.OrderId, order.Tasks.Select(t => t.TaskId), "操作员在云端任务窗口打回").ConfigureAwait(true);
            if (!res.Success)
            {
                StatusText.Text = $"订单 {order.DisplayOrder} 打回失败：{res.Message}";
                return;
            }

            _statusOverrides.Remove(order.OrderKey);
            StatusText.Text = $"订单 {order.DisplayOrder}：已打回（已上报云端 rejected 并移出待确认）。";
            RefreshRows();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            StatusText.Text = $"订单 {order.DisplayOrder} 打回失败：" + exception.Message;
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async void OnAddAllClick(object sender, RoutedEventArgs e)
    {
        var targets = _orders.Where(o => o.CanOperate).ToList();
        if (targets.Count == 0)
        {
            StatusText.Text = "没有待确认的订单。";
            return;
        }

        if (_diagnostic)
        {
            foreach (var order in targets)
            {
                _statusOverrides[order.OrderKey] = "已添加到标签页";
                order.StatusText = "已添加到标签页";
                order.CanOperate = false;
            }

            StatusText.Text = $"[诊断] 已把 {targets.Count} 个订单添加到新标签页（演示，不联网）。";
            OrdersSummary.Text = "待确认：0 单 · 0 个文件";
            return;
        }

        if (_runtime is null || _busy)
        {
            StatusText.Text = "云端未连接或正在处理，请稍候。";
            return;
        }

        if (targets.Count > 1)
        {
            var totalFiles = targets.Sum(o => o.Tasks.Count);
            if (AppMessageBox.Show(this, $"确认将全部 {targets.Count} 个订单（共 {totalFiles} 个文件）分别添加到新标签页？",
                    "全部添加到新标签页", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            {
                return;
            }
        }

        SetBusy(true);
        var done = 0;
        string? failure = null;
        try
        {
            foreach (var order in targets)
            {
                var (ok, error) = await DownloadOrderAsync(order).ConfigureAwait(true);
                if (!ok)
                {
                    failure = error;
                    break;
                }

                _statusOverrides[order.OrderKey] = "已添加到标签页";
                done++;
            }

            if (failure is null)
            {
                StatusText.Text = $"已添加 {done} 个订单到新标签页（不自动打印）。";
                RefreshRows();
            }
            else
            {
                StatusText.Text = $"全部添加中止：{failure}（已完成的 {done} 个订单已入列，其余仍待确认）";
                RefreshRows();
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            StatusText.Text = "全部添加失败：" + exception.Message;
            RefreshRows();
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async void OnRejectAllClick(object sender, RoutedEventArgs e)
    {
        var targets = _orders.Where(o => o.CanOperate).ToList();
        if (targets.Count == 0)
        {
            StatusText.Text = "没有待确认的订单。";
            return;
        }

        if (_diagnostic)
        {
            foreach (var order in targets)
            {
                order.StatusText = "↩ 已打回";
                order.CanOperate = false;
            }

            StatusText.Text = $"[诊断] 已把 {targets.Count} 个订单全部打回（演示，不联网）。";
            OrdersSummary.Text = "待确认：0 单 · 0 个文件";
            return;
        }

        if (_runtime is null || _busy)
        {
            StatusText.Text = "云端未连接或正在处理，请稍候。";
            return;
        }

        var totalFiles = targets.Sum(o => o.Tasks.Count);
        var confirm = AppMessageBox.Show(this,
            $"将打回 {targets.Count} 个待确认订单（共 {totalFiles} 个文件），确定吗？",
            "全部打回", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (confirm != MessageBoxResult.Yes) return;

        SetBusy(true);
        var rejectedOrders = 0;
        var rejectedTasks = 0;
        try
        {
            foreach (var order in targets)
            {
                var res = await _runtime.RejectOrderAsync(order.OrderId, order.Tasks.Select(t => t.TaskId), "操作员在云端任务窗口全部打回").ConfigureAwait(true);
                if (res.Success)
                {
                    rejectedOrders++;
                    rejectedTasks += order.Tasks.Count;
                    _statusOverrides.Remove(order.OrderKey);
                }
            }

            StatusText.Text = $"已全部打回：{rejectedOrders}/{targets.Count} 个订单（{rejectedTasks} 个任务）已上报云端 rejected 并移出待确认。";
            RefreshRows();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            StatusText.Text = $"全部打回中止（已打回 {rejectedOrders} 个订单）：" + exception.Message;
            RefreshRows();
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async void OnRefreshClick(object sender, RoutedEventArgs e)
    {
        if (_diagnostic)
        {
            StatusText.Text = "[诊断] 不发起网络刷新。";
            return;
        }

        if (_runtime is null || _busy) return;
        SetBusy(true);
        try
        {
            var result = await _runtime.PullPendingAsync().ConfigureAwait(true);
            StatusText.Text = result.Success
                ? $"已刷新：新增 {result.Accepted}，重复 {result.Duplicates}，无效 {result.Invalid}。"
                : "刷新失败：" + result.Error;
            RefreshRows();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            StatusText.Text = "刷新失败：" + exception.Message;
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    private void OnClosingGuard(object? sender, CancelEventArgs e)
    {
        if (_forceClosing || _diagnostic || _runtime is null) return;
        var pendingOrders = _orders.Where(o => o.CanOperate).ToList();
        if (pendingOrders.Count == 0) return;

        var res = AppMessageBox.Show(
            this,
            $"还有 {pendingOrders.Count} 个待确认订单未处理。\n\n关闭窗口将把这些订单打回云端；点「取消」留在窗口继续处理。",
            "关闭云端任务列表",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        if (res != MessageBoxResult.Yes)
        {
            e.Cancel = true;
            return;
        }

        _forceClosing = true;
        var rt = _runtime;
        foreach (var order in pendingOrders)
        {
            _ = Task.Run(async () =>
            {
                try { await rt.RejectOrderAsync(order.OrderId, order.Tasks.Select(t => t.TaskId), "操作员关闭云端任务窗口放弃").ConfigureAwait(false); }
                catch (Exception) { }
            });
        }
    }

    private async void OnClosed(object? sender, EventArgs e)
    {
        _autoCloseTimer.Stop();
        var runtime = _runtime;
        _runtime = null;
        DetachRuntime(runtime);
        if (runtime is not null && _disposeRuntimeOnClose)
        {
            try
            {
                await runtime.DisposeAsync().ConfigureAwait(true);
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
        var orders = rows
            .GroupBy(r => string.IsNullOrWhiteSpace(r.OrderNumber) ? $"task:{r.TaskId}": "order:" + r.OrderNumber.Trim())
            .Select(g => new CloudOrderRow(g.ToList()))
            .OrderBy(o => o.FirstTaskId)
            .ToList();
        _orders = orders;
        OrdersGrid.ItemsSource = orders;
        if (orders.Count > 0) OrdersGrid.SelectedIndex = 0;
        ConnectionText.Text = connectionText;
        StatusText.Text = statusText;
        OrdersSummary.Text = $"待确认：{orders.Count(o => o.CanOperate)} 单 · {orders.Where(o => o.CanOperate).Sum(o => o.Tasks.Count)} 个文件";
        RefreshButton.IsEnabled = true;
        AddAllButton.IsEnabled = true;
        RejectAllButton.IsEnabled = true;
    }
}
