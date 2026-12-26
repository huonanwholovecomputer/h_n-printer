using System.Collections.Concurrent;
using System.Net.Http;
using System.Text.Json.Nodes;

namespace Hn.Cloud;

/// <summary>
/// W2 桌面云端运行时组合根：把配置 → 实时连接（Supervisor）→ 事件分发/任务箱 → HTTP 拉单/定价/outbox 重放
/// → 下载缓存 → ACK 超时转 outbox 串成一条线，供桌面 UI/探针直接使用。
///   · 仅负责连接与任务数据；不自动打印（出纸入口仍由主窗口打印管线控制，遵守现有安全边界）；
///   · Start()：连接成功后自动 SyncOnceAsync（拉排队任务、拉定价写兜底缓存、重放离线 outbox），并启动 ACK 周期 Sweep；
///   · 实时收到 print_task → 解析入 CloudTaskInbox 去重并触发 TaskReceived；
///     收到 ack 事件 → CloudStatusReporter 清待确认；
///   · CompleteTaskAsync/FailTaskAsync：入终态 + 在线发回执待 ack / 离线写 outbox；
///   · DownloadTaskAsync：按 taskId 从任务箱取任务，经 CloudTaskDownloader 下载/缓存；记录结果；
///   · 所有网络/时钟/通道/延迟可注入，单测不触真实网络。
/// </summary>
public sealed class CloudDesktopRuntime : ICloudPrintRuntime, IAsyncDisposable
{
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly Func<DateTimeOffset> _clock;
    private readonly CloudClientOptions _initialOptions;
    private CloudClientOptions _options;
    private readonly CloudDeviceTokenRecovery _recovery;
    private readonly IRealtimeChannel _channel;
    private readonly CloudRealtimeSession _session;
    private readonly CloudConnectionSupervisor _supervisor;
    private readonly CloudTaskInbox _inbox = new();
    private readonly CloudStatusOutbox _outbox;
    private readonly CloudAckTracker _ackTracker;
    private readonly CloudStatusReporter _reporter;
    private readonly CloudHttpClient _httpApi;
    private readonly CloudPricingCache _pricingCache;
    private readonly CloudFileDownloadStore _downloadStore;
    private readonly CloudTaskDownloader _downloader;
    private readonly ConcurrentDictionary<int, CloudDownloadResult> _downloads = new();
    private readonly CancellationTokenSource _lifetimeCts = new();
    private readonly TimeSpan _sweepInterval;
    private readonly Func<CloudClientOptions, Task>? _onTokenIssued;
    private readonly object _startGate = new();
    private readonly SemaphoreSlim _claimGate = new(1, 1);
    private int _takeOrdersSynced;
    private int _claimActive;
    private bool _started;
    private bool _stopped;
    private bool _disposed;
    private Task? _sweepTask;
    private int _syncRunning;

    public CloudDesktopRuntime(
        CloudClientOptions options,
        string dataDirectory,
        HttpClient? httpClient = null,
        Func<IRealtimeChannel>? channelFactory = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null,
        Func<DateTimeOffset>? clock = null,
        TimeSpan? sweepInterval = null,
        Func<CloudClientOptions, Task>? onTokenIssued = null)
    {
        _initialOptions = options ?? throw new ArgumentNullException(nameof(options));
        if (!Uri.TryCreate(options.ApiUrl, UriKind.Absolute, out var baseUri)
            || (baseUri.Scheme != Uri.UriSchemeHttp && baseUri.Scheme != Uri.UriSchemeHttps))
        {
            throw new ArgumentException("云端地址必须是 http/https 绝对地址", nameof(options));
        }

        if (string.IsNullOrWhiteSpace(options.ClientId) || options.ClientId.Length > 64)
        {
            throw new ArgumentException("client_id 必须非空且不超过 64 字符", nameof(options));
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        var root = Path.GetFullPath(dataDirectory);
        _options = options with { ApiUrl = options.ApiUrl.TrimEnd('/') };
        _http = httpClient ?? new HttpClient();
        _ownsHttp = httpClient is null;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _sweepInterval = sweepInterval ?? TimeSpan.FromSeconds(1);
        _onTokenIssued = onTokenIssued;

        _outbox = new CloudStatusOutbox(CloudStatusOutbox.PathForDataDirectory(root));
        _pricingCache = new CloudPricingCache(root);
        _downloadStore = new CloudFileDownloadStore(Path.Combine(root, "pdf_cache"), Path.Combine(root, "file_cache"));
        _ackTracker = new CloudAckTracker(TimeSpan.FromSeconds(15), _clock);
        _reporter = new CloudStatusReporter(_outbox, _ackTracker, SendRealtimeEventAsync);

        var issuer = new CloudHttpDeviceTokenIssuer(_http, _options.ApiUrl, _options.ClientId, _options.DeviceName);
        _recovery = new CloudDeviceTokenRecovery(_options.ToCredentials(), issuer, OnTokenPersistedAsync);
        _httpApi = new CloudHttpClient(_http, _options.ApiUrl, _options.ClientId, _recovery);

        var protocol = (_options.RealtimeProtocol ?? "auto").Trim().ToLowerInvariant();
        CloudRealtimeEndpoint endpoint;
        if (protocol == "native")
        {
            endpoint = CloudRealtimeEndpoint.ForNative(_options.ApiUrl, _options.ClientId);
            _channel = channelFactory?.Invoke() ?? NativeWebSocketChannel.CreateDefault();
        }
        else if (protocol == "socketio")
        {
            endpoint = CloudRealtimeEndpoint.ForSocketIo(_options.ApiUrl, _options.ClientId, _options.DeviceName);
            _channel = channelFactory?.Invoke() ?? SocketIoWebSocketChannel.CreateDefault();
        }
        else
        {
            // auto：先试 C# 原生 /ws/printer；非认证失败再回落 Socket.IO（旧 Python 后端）。
            endpoint = CloudRealtimeEndpoint.ForSocketIo(_options.ApiUrl, _options.ClientId, _options.DeviceName);
            _channel = channelFactory?.Invoke() ?? new AutoRealtimeChannel(
                SocketIoWebSocketChannel.CreateDefault,
                NativeWebSocketChannel.CreateDefault);
        }
        _session = new CloudRealtimeSession(_channel, endpoint, _recovery);
        _supervisor = new CloudConnectionSupervisor(_session, new CloudReconnectPolicy(clock: _clock), delay, _clock);
        _downloader = new CloudTaskDownloader(_http, _downloadStore);

        _inbox.TaskReceived += OnInboxTaskReceived;
        _session.EventReceived += OnSessionEventReceived;
        _supervisor.StateChanged += OnSupervisorStateChanged;
        _supervisor.ConnectionLost += OnSupervisorConnectionLost;
        _supervisor.ReconnectScheduled += OnSupervisorReconnectScheduled;
    }

    public CloudClientOptions Options => _options;
    public CloudRealtimeSession Session => _session;
    public CloudConnectionSupervisor Supervisor => _supervisor;
    public CloudTaskInbox Inbox => _inbox;
    public CloudStatusOutbox Outbox => _outbox;

    /// <summary>安装包下载码只读查询（管理员 scope；不创建/不轮换）。</summary>
    public Task<CloudDownloadCodeResult> FetchDownloadCodeAsync(CancellationToken cancellationToken = default) =>
        _httpApi.FetchDownloadCodeAsync(cancellationToken);
    public CloudAckTracker AckTracker => _ackTracker;
    public CloudStatusReporter Reporter => _reporter;
    public CloudHttpClient Http => _httpApi;
    public CloudTaskDownloader Downloader => _downloader;
    public CloudPricingCache PricingCache => _pricingCache;
    public CloudFileDownloadStore DownloadStore => _downloadStore;
    public bool IsRunning => _started && !_stopped;
    public bool IsConfigured => _options.IsConfigured;
    public bool AuthFailStopped => _supervisor.Policy.AuthFailStopped;
    public Exception? LastError => _supervisor.LastError;
    public CloudReconnectDecision? LastDecision => _supervisor.LastDecision;
    public bool TakeOrdersActive => Volatile.Read(ref _claimActive) == 1;
    public string LastTakeOrdersMessage { get; private set; } = "";

    public event EventHandler<RealtimeChannelStateChanged>? ConnectionStateChanged;
    public event EventHandler<RealtimeEvent>? EventReceived;
    public event EventHandler<CloudPrintTask>? TaskReceived;
    public event EventHandler<CloudClientOptions>? DeviceTokenIssued;
    public event EventHandler<CloudReconnectDecision>? ReconnectScheduled;
    public event EventHandler<Exception>? ConnectionLost;
    public event EventHandler<int>? OfflineItemsQueued;
    public event EventHandler<Exception>? SyncFailed;
    public event EventHandler<string>? TakeOrdersMessage;

    private async Task OnTokenPersistedAsync(CloudCredentials credentials, CancellationToken cancellationToken)
    {
        var updated = _options.WithDeviceToken(credentials.DeviceToken);
        _options = updated;
        DeviceTokenIssued?.Invoke(this, updated);
        if (_onTokenIssued is not null)
        {
            await _onTokenIssued(updated).ConfigureAwait(false);
        }
    }

    private async Task<bool> SendRealtimeEventAsync(string eventName, int taskId, JsonObject payload, CancellationToken cancellationToken)
    {
        if (_session.State != RealtimeChannelState.Connected)
        {
            return false;
        }

        try
        {
            await _session.SendEventAsync(eventName, payload, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private void OnInboxTaskReceived(object? sender, CloudPrintTask task) => TaskReceived?.Invoke(this, task);

    private void OnSessionEventReceived(object? sender, RealtimeEvent e)
    {
        EventReceived?.Invoke(this, e);
        if (_reporter.HandleEvent(e))
        {
            return;
        }

        if (e.Name == CloudEventNames.PrintTask && CloudPrintTaskParser.TryParse(e.Payload, out var task))
        {
            _inbox.TryAccept(task!, out _);
            return;
        }

        // C# Hn.Backend 的 print_task 推送是“新单通知”（只有 order_id/target_client_id 等，
        // 不含完整 task 字段）；桌面收到后立即 HTTP 拉取完整任务（与旧 Python 后端完整推送兼容）。
        if (e.Name == CloudEventNames.PrintTask
            && e.Payload is JsonObject notice
            && (notice.ContainsKey("order_id") || notice.ContainsKey("target_client_id") || notice.ContainsKey("order_number")))
        {
            TriggerAutoSync();
        }
    }

    private void OnSupervisorStateChanged(object? sender, RealtimeChannelStateChanged e)
    {
        ConnectionStateChanged?.Invoke(this, e);
        if (e.State == RealtimeChannelState.Connected)
        {
            // 每次重连重新 claim（对齐 Python _post_connect_sync：掉线期间被他人接管会被拒）。
            Interlocked.Exchange(ref _takeOrdersSynced, 0);
            TriggerAutoSync();
        }
    }

    private void OnSupervisorConnectionLost(object? sender, Exception e) => ConnectionLost?.Invoke(this, e);

    private void OnSupervisorReconnectScheduled(object? sender, CloudReconnectDecision d)
    {
        ReconnectScheduled?.Invoke(this, d);
        if (d.ShouldStop)
        {
            OfflineItemsQueued?.Invoke(this, 0);
        }
    }

    public void Start()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_options.IsConfigured)
        {
            throw new InvalidOperationException("云端未启用或配置不完整（需要启用、http/https 地址、token 与 client_id）");
        }

        lock (_startGate)
        {
            if (_started)
            {
                throw new InvalidOperationException("云端运行时已启动");
            }

            _started = true;
            _stopped = false;
        }

        _sweepTask = Task.Run(() => SweepLoopAsync(_lifetimeCts.Token));
        _supervisor.Start(_lifetimeCts.Token);
    }

    public async Task StopAsync()
    {
        if (_disposed)
        {
            return;
        }

        lock (_startGate)
        {
            if (_stopped) return;
            _stopped = true;
        }

        _lifetimeCts.Cancel();
        await _supervisor.StopAsync().ConfigureAwait(false);
        if (Interlocked.Exchange(ref _claimActive, 0) == 1)
        {
            try
            {
                using var releaseCts = CancellationTokenSource.CreateLinkedTokenSource(CancellationToken.None);
                releaseCts.CancelAfter(TimeSpan.FromSeconds(3));
                var released = await _httpApi.ReleasePrinterAsync(releaseCts.Token).ConfigureAwait(false);
                LastTakeOrdersMessage = released.Success ? "接单已关闭" : "关闭接单失败：" + released.Message;
                TakeOrdersMessage?.Invoke(this, LastTakeOrdersMessage);
            }
            catch (Exception exception) when (exception is OperationCanceledException or HttpRequestException or IOException or InvalidOperationException)
            {
                LastTakeOrdersMessage = "关闭接单失败：" + exception.Message;
            }
        }

        Interlocked.Exchange(ref _takeOrdersSynced, 0);
        var sweep = _sweepTask;
        if (sweep is not null)
        {
            try
            {
                await sweep.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            }
            catch (Exception)
            {
            }
        }
    }

    private async Task SweepLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var timer = new PeriodicTimer(_sweepInterval);
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                var moved = _reporter.Sweep();
                if (moved > 0)
                {
                    OfflineItemsQueued?.Invoke(this, moved);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            SyncFailed?.Invoke(this, exception);
        }
    }

    /// <summary>连接成功后自动执行一次同步（并发调用合并为一次）。</summary>
    private void TriggerAutoSync()
    {
        if (Interlocked.CompareExchange(ref _syncRunning, 1, 0) != 0)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await SyncOnceAsync(_lifetimeCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested)
            {
            }
            catch (Exception exception)
            {
                SyncFailed?.Invoke(this, exception);
            }
            finally
            {
                Interlocked.Exchange(ref _syncRunning, 0);
            }
        });
    }

    /// <summary>在线同步一轮：HTTP 拉单（入 inbox 去重）→ 拉定价写缓存 → 重放离线 outbox。</summary>
    public async Task SyncOnceAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await EnsureTakeOrdersAsync(cancellationToken).ConfigureAwait(false);
        await _httpApi.PullQueuedOrdersAsync(_inbox, cancellationToken: cancellationToken).ConfigureAwait(false);
        await _httpApi.FetchAndSavePricingAsync(_pricingCache, cancellationToken).ConfigureAwait(false);
        await _httpApi.ReplayOutboxAsync(_outbox, ReplayOutboxItemAsync, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// 配置 cloud_take_orders=true 时向后端 claim 本机，成功后顺序做拉单；每个连接只成功后标记一次。
    /// 允许手动刷新/自动同步重复调用（幂等），并发合并。失败不抛网络异常，返回 false 并保留错误文案。
    /// </summary>
    public async Task<bool> EnsureTakeOrdersAsync(CancellationToken cancellationToken = default)
    {
        if (!_options.TakeOrders)
        {
            return false;
        }

        if (Volatile.Read(ref _takeOrdersSynced) == 1)
        {
            return true;
        }

        await _claimGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _takeOrdersSynced) == 1)
            {
                return true;
            }

            CloudTakeOrdersResult result;
            try
            {
                result = await _httpApi.ClaimPrinterAsync(_options.DeviceName, _options.OwnerName, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception) when (exception is HttpRequestException or IOException or InvalidOperationException or TaskCanceledException)
            {
                result = new CloudTakeOrdersResult(false, 0, exception.Message);
            }

            LastTakeOrdersMessage = result.Message;
            Interlocked.Exchange(ref _takeOrdersSynced, result.Success ? 1 : 0);
            Interlocked.Exchange(ref _claimActive, result.Success ? 1 : 0);
            TakeOrdersMessage?.Invoke(this, result.Success ? "接单已启用：" + result.Message : "接单启用失败：" + result.Message);
            return result.Success;
        }
        finally
        {
            _claimGate.Release();
        }
    }

    private async Task<bool> ReplayOutboxItemAsync(CloudStatusItem item, CancellationToken cancellationToken)
    {
        if (_session.State != RealtimeChannelState.Connected || item.Payload is null)
        {
            return false;
        }

        var taskId = item.TaskId ?? 0;
        if (taskId <= 0 && item.Payload["task_id"] is JsonValue tv && tv.TryGetValue<int>(out var parsed))
        {
            taskId = parsed;
        }

        if (taskId <= 0)
        {
            return false;
        }

        var eventName = item.Status == "sent" ? CloudEventNames.PrintSuccess : CloudEventNames.PrintFail;
        var delivered = await SendRealtimeEventAsync(eventName, taskId, item.Payload, cancellationToken).ConfigureAwait(false);
        if (delivered)
        {
            _ackTracker.Register(taskId, item.Status, item.Payload);
        }

        return delivered;
    }

    public async Task<CloudPullResult> PullPendingAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await EnsureTakeOrdersAsync(cancellationToken).ConfigureAwait(false);
        return await _httpApi.PullQueuedOrdersAsync(_inbox, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    public Task<CloudPricingSyncResult> SyncPricingAsync(CancellationToken cancellationToken = default) =>
        _httpApi.FetchAndSavePricingAsync(_pricingCache, cancellationToken);

    public bool TryGetPending(int taskId, out CloudPrintTask? task) => _inbox.TryGetPending(taskId, out task);

    public IReadOnlyList<CloudPrintTask> SnapshotPending() => _inbox.SnapshotPending();

    public async Task<CloudDownloadResult> DownloadTaskAsync(int taskId, CancellationToken cancellationToken = default)
    {
        if (!_inbox.TryGetPending(taskId, out var task) || task is null)
        {
            return new CloudDownloadResult(false, null, null, false, "任务不在待处理列表");
        }

        var result = await _downloader.DownloadAsync(task, cancellationToken).ConfigureAwait(false);
        _downloads[taskId] = result;
        return result;
    }

    public CloudDownloadResult? TryGetDownloaded(int taskId) => _downloads.TryGetValue(taskId, out var r) ? r : null;

    /// <summary>任务成功终态：生成回执并按在线/离线策略发回执或写 outbox；已终态返回 null（幂等）。</summary>
    public async Task<CloudReportSubmission?> CompleteTaskAsync(int taskId, CloudTaskSuccessData data, CancellationToken cancellationToken = default)
    {
        var terminal = _inbox.ReportSuccess(taskId, data);
        if (terminal is null)
        {
            return null;
        }

        return await _reporter.ReportSuccessAsync(taskId, data, _session.State == RealtimeChannelState.Connected, cancellationToken).ConfigureAwait(false);
    }

    public async Task<CloudReportSubmission?> FailTaskAsync(int taskId, string error, CancellationToken cancellationToken = default)
    {
        var terminal = _inbox.ReportFailure(taskId, error);
        if (terminal is null)
        {
            return null;
        }

        return await _reporter.ReportFailureAsync(taskId, error, _session.State == RealtimeChannelState.Connected, cancellationToken).ConfigureAwait(false);
    }

    public Task<CloudReportSubmission> ReportTaskSuccessUncheckedAsync(int taskId, CloudTaskSuccessData data, CancellationToken cancellationToken = default) =>
        _reporter.ReportSuccessAsync(taskId, data, _session.State == RealtimeChannelState.Connected, cancellationToken);

    public Task<CloudReportSubmission> ReportTaskFailureUncheckedAsync(int taskId, string error, CancellationToken cancellationToken = default) =>
        _reporter.ReportFailureAsync(taskId, error, _session.State == RealtimeChannelState.Connected, cancellationToken);

    public Task<CloudThumbnailResult> UploadCloudThumbAsync(string fileId, int page, string size, string fmt, byte[] data, CancellationToken cancellationToken = default) =>
        _httpApi.UploadCloudThumbAsync(fileId, page, size, fmt, data, cancellationToken);
    public Task<CloudThumbnailResult> UploadCloudThumbAsync(string fileId, int page, string size, string fmt, byte[] data, string engine, CancellationToken cancellationToken = default) =>
        _httpApi.UploadCloudThumbAsync(fileId, page, size, fmt, data, engine, cancellationToken);

    public Task<CloudThumbnailResult> UploadLocalOrderThumbAsync(string orderNumber, string fileName, int page, string fmt, byte[] data, CancellationToken cancellationToken = default) =>
        _httpApi.UploadLocalOrderThumbAsync(orderNumber, fileName, page, fmt, data, cancellationToken);

    public async ValueTask DisposeAsync()
    {
        try
        {
            await StopAsync().ConfigureAwait(false);
        }
        catch (Exception)
        {
        }

        _disposed = true;
        _inbox.TaskReceived -= OnInboxTaskReceived;
        _session.EventReceived -= OnSessionEventReceived;
        _supervisor.StateChanged -= OnSupervisorStateChanged;
        _supervisor.ConnectionLost -= OnSupervisorConnectionLost;
        _supervisor.ReconnectScheduled -= OnSupervisorReconnectScheduled;
        await _supervisor.DisposeAsync().ConfigureAwait(false);
        _lifetimeCts.Dispose();
        _claimGate.Dispose();
        if (_ownsHttp)
        {
            _http.Dispose();
        }
    }
}
