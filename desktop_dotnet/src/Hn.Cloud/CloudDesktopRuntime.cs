using System.Collections.Concurrent;
using System.Net.Http;
using System.Text.Json.Nodes;

namespace Hn.Cloud;

/// <summary>本地单成功上报 /api/local_orders 后的通知（供桌面端补传本机 LocalThumbStore 中该单缩略图）。</summary>
public sealed record CloudLocalOrderSubmitted(string OrderNumber, JsonObject Payload);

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
        _httpApi = new CloudHttpClient(_http, _options.ApiUrl, _options.ClientId, _recovery, delay);

        var wsBaseUrl = !string.IsNullOrWhiteSpace(_options.WsUrl)
            && Uri.TryCreate(_options.WsUrl, UriKind.Absolute, out var parsedWsUri)
            && (parsedWsUri.Scheme == Uri.UriSchemeHttp
                || parsedWsUri.Scheme == Uri.UriSchemeHttps
                || parsedWsUri.Scheme == Uri.UriSchemeWs
                || parsedWsUri.Scheme == Uri.UriSchemeWss)
            ? _options.WsUrl
            : _options.ApiUrl;
        var protocol = (_options.RealtimeProtocol ?? "auto").Trim().ToLowerInvariant();
        CloudRealtimeEndpoint endpoint;
        if (protocol == "native")
        {
            endpoint = CloudRealtimeEndpoint.ForNative(wsBaseUrl, _options.ClientId);
            _channel = channelFactory?.Invoke() ?? NativeWebSocketChannel.CreateDefault();
        }
        else if (protocol == "socketio")
        {
            endpoint = CloudRealtimeEndpoint.ForSocketIo(wsBaseUrl, _options.ClientId, _options.DeviceName);
            _channel = channelFactory?.Invoke() ?? SocketIoWebSocketChannel.CreateDefault();
        }
        else
        {
            // auto：先试 C# 原生 /ws/printer；非认证失败再回落 Socket.IO（旧 Python 后端）。
            endpoint = CloudRealtimeEndpoint.ForSocketIo(wsBaseUrl, _options.ClientId, _options.DeviceName);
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
    public event EventHandler<JsonObject>? PricingUpdated;
    public event EventHandler<JsonObject>? PrinterStateReceived;
    public event EventHandler<JsonObject>? OrderCanceled;
    /// <summary>本地单成功上报后触发（在线打印收尾与离线补报共用；上层据此补传本机缩略图）。</summary>
    public event EventHandler<CloudLocalOrderSubmitted>? LocalOrderSubmitted;
    /// <summary>云端下发储存保留期（storage_config_updated）时触发，参数为夹紧后的 1..168 小时。</summary>
    public event EventHandler<int>? StorageRetentionChanged;
    /// <summary>管理员清空服务器缓存（clear_local_cache）推送时触发；上层同步清空本机缩略图等缓存。</summary>
    public event EventHandler<string>? ClearLocalCacheRequested;

    /// <summary>由上层注入当前接单/转换/暂停模式；设置后每次连上与切换暂停时上报后端。</summary>
    public Func<(bool AcceptOrders, bool ConvertWorker, string PauseSource, string PauseReason, string PauseUntil)>? DeviceModeProvider { get; set; }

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
            return;
        }

        if (e.Name == CloudEventNames.PrinterState && e.Payload is JsonObject stateObj)
        {
            PrinterStateReceived?.Invoke(this, (JsonObject)stateObj.DeepClone());
            return;
        }

        if (e.Name == CloudEventNames.OrderCanceled && e.Payload is JsonObject cancelObj)
        {
            int? oid = cancelObj["order_id"] is JsonValue ov && ov.TryGetValue<int>(out var parsedOid) ? parsedOid : null;
            var onum = cancelObj["order_number"] is JsonValue nv && nv.TryGetValue<string>(out var s) ? s : null;
            _inbox.RemovePendingByOrder(oid, onum);
            OrderCanceled?.Invoke(this, (JsonObject)cancelObj.DeepClone());
            return;
        }

        if (e.Name == "storage_config_updated" && e.Payload is JsonObject storageObj)
        {
            var days = storageObj["retention_days"] is JsonValue dv && dv.TryGetValue<int>(out var parsedDays) ? parsedDays : (int?)null;
            var hours = storageObj["retention_hours"] is JsonValue hv && hv.TryGetValue<int>(out var parsedHours) ? parsedHours : (int?)null;
            if (days is not null && hours is not null)
            {
                // 对齐 Python retention.effective_hours：0/负数回落 24h，封顶 168h（本地副本不得永久驻留）。
                var raw = days.Value * 24 + hours.Value;
                var clamped = raw <= 0 ? 24 : Math.Min(raw, 168);
                StorageRetentionChanged?.Invoke(this, clamped);
            }
            return;
        }

        if (e.Name == "clear_local_cache")
        {
            var message = e.Payload is JsonObject cacheObj && cacheObj["message"] is JsonValue mv && mv.TryGetValue<string>(out var text)
                ? text
                : (e.Payload is JsonValue sv && sv.TryGetValue<string>(out var plain) ? plain : "管理员清空缓存");
            ClearLocalCacheRequested?.Invoke(this, message);
            return;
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

    /// <summary>在线同步一轮：上报设备模式 → HTTP 拉单（入 inbox 去重）→ 拉定价写缓存并广播 → 重放离线 outbox。</summary>
    public async Task SyncOnceAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await ReportDeviceModeAsync(cancellationToken).ConfigureAwait(false);
        await EnsureTakeOrdersAsync(cancellationToken).ConfigureAwait(false);
        await _httpApi.PullQueuedOrdersAsync(_inbox, cancellationToken: cancellationToken).ConfigureAwait(false);
        var pricingResult = await _httpApi.FetchAndSavePricingAsync(_pricingCache, cancellationToken).ConfigureAwait(false);
        if (pricingResult.Success && pricingResult.Pricing is not null)
        {
            PricingUpdated?.Invoke(this, (JsonObject)pricingResult.Pricing.DeepClone());
        }
        await _httpApi.ReplayOutboxAsync(_outbox, ReplayOutboxItemAsync, cancellationToken).ConfigureAwait(false);
        if (OnOfflineOrdersFlushAsync is not null)
        {
            try { await OnOfflineOrdersFlushAsync(cancellationToken).ConfigureAwait(false); }
            catch (Exception exception) when (exception is not OutOfMemoryException) { }
        }
    }

    /// <summary>向云端上报本机当前接单/转换/暂停模式（实时事件 + HTTP /api/printer/mode 双通道）。</summary>
    public async Task ReportDeviceModeAsync(CancellationToken cancellationToken = default)
    {
        if (DeviceModeProvider is null) return;
        var mode = DeviceModeProvider();
        var payload = new JsonObject
        {
            ["client_id"] = _options.ClientId,
            ["accept_orders"] = mode.AcceptOrders,
            ["convert_worker"] = mode.ConvertWorker,
            ["pause_source"] = mode.PauseSource ?? "",
            ["pause_reason"] = mode.PauseReason ?? "",
            ["pause_until"] = mode.PauseUntil ?? "",
        };
        if (_session.State == RealtimeChannelState.Connected)
        {
            await SendRealtimeEventAsync(CloudEventNames.DeviceModeState, 0, payload, cancellationToken).ConfigureAwait(false);
        }
        try
        {
            await _httpApi.PostDeviceModeAsync(
                mode.AcceptOrders,
                mode.ConvertWorker,
                mode.PauseSource ?? "",
                mode.PauseReason ?? "",
                mode.PauseUntil ?? "",
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or TaskCanceledException or InvalidOperationException)
        {
        }
    }

    /// <summary>暂停接单期间收到新任务时退回服务端排队并移出本机待确认列表。</summary>
    public async Task DeferPausedTaskAsync(CloudPrintTask task, string reason, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(task);
        _inbox.RemovePending(task.TaskId);
        var payload = new JsonObject
        {
            ["client_id"] = _options.ClientId,
            ["task_id"] = task.TaskId,
            ["reason"] = string.IsNullOrWhiteSpace(reason) ? "paused" : reason.Trim(),
        };
        if (task.OrderId is > 0) payload["order_id"] = task.OrderId.Value;
        if (_session.State == RealtimeChannelState.Connected)
        {
            await SendRealtimeEventAsync(CloudEventNames.PauseDeferred, task.TaskId, payload, cancellationToken).ConfigureAwait(false);
        }
        await _httpApi.PostPauseDeferredAsync(task.TaskId, task.OrderId, reason, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>将已被操作员接单进标签页的任务移出待确认列表（避免阻塞 CloudTasksWindow 自动关闭）。</summary>
    public void MarkTasksAccepted(IEnumerable<int> taskIds)
    {
        foreach (var id in taskIds)
        {
            _inbox.TryBegin(id, out _);
        }
    }

    /// <summary>打回整单：调用 POST /api/reject_order（后端记为 rejected 而非 failed），并移出本机待确认列表。</summary>
    public async Task<CloudTakeOrdersResult> RejectOrderAsync(int? orderId, IEnumerable<int> taskIds, string reason = "", CancellationToken cancellationToken = default)
    {
        var ids = taskIds.Distinct().ToList();
        CloudTakeOrdersResult result;
        if (orderId is > 0)
        {
            result = await _httpApi.PostRejectOrderAsync(orderId.Value, reason, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            // 极少数无 order_id 的孤立任务兜底走 FailTaskAsync
            foreach (var tid in ids)
            {
                await FailTaskAsync(tid, string.IsNullOrWhiteSpace(reason) ? "操作员打回" : reason, cancellationToken).ConfigureAwait(false);
            }
            return new CloudTakeOrdersResult(true, 200, "已打回");
        }

        if (result.Success)
        {
            foreach (var tid in ids)
            {
                _inbox.RemovePending(tid);
            }
        }
        return result;
    }

    /// <summary>实时/重连或手动重试时追加执行的离线本地订单补报回调（连接 SQLite OfflineOrderStore）。</summary>
    public Func<CancellationToken, Task>? OnOfflineOrdersFlushAsync { get; set; }

    /// <summary>主动从云端拉取收支配置里记录的全部成员（GET /api/finance/config）；null=请求失败/未保存配置。</summary>
    public Task<IReadOnlyList<string>?> FetchMembersAsync(CancellationToken cancellationToken = default) =>
        _httpApi.GetMembersAsync(cancellationToken);

    /// <summary>向云端预占正式订单号（POST /api/next_order_number）。</summary>
    public Task<CloudOrderNumberResult> ReserveOrderNumberAsync(JsonObject payload, CancellationToken cancellationToken = default) =>
        _httpApi.PostNextOrderNumberAsync(payload, cancellationToken);

    /// <summary>上报本地打印订单（POST /api/local_orders）；成功后通知上层（在线与离线补报共用补传缩略图入口）。</summary>
    public async Task<CloudLocalOrderResult> SubmitLocalOrderAsync(JsonObject payload, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(payload);
        var result = await _httpApi.PostLocalOrderAsync(payload, cancellationToken).ConfigureAwait(false);
        if (result.Success)
        {
            var orderNumber = !string.IsNullOrWhiteSpace(result.OrderNumber)
                ? result.OrderNumber
                : (payload["order_number"] is JsonValue nv && nv.TryGetValue<string>(out var number) ? number : "").Trim();
            try
            {
                LocalOrderSubmitted?.Invoke(this, new CloudLocalOrderSubmitted(orderNumber, payload));
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                SyncFailed?.Invoke(this, exception);
            }
        }
        return result;
    }

    /// <summary>放弃已预占但未打印的云端订单号（POST /api/abandon_reserved_order）。</summary>
    public Task<CloudTakeOrdersResult> AbandonReservedOrderAsync(string orderNumber, CancellationToken cancellationToken = default) =>
        _httpApi.PostAbandonReservedOrderAsync(orderNumber, cancellationToken);

    /// <summary>上报本机打印队列双面能力到云端（硬规矩 20）。</summary>
    public Task<CloudTakeOrdersResult> ReportCapabilitiesAsync(JsonObject payload, CancellationToken cancellationToken = default) =>
        _httpApi.PostPrinterCapabilityAsync(payload, cancellationToken);

    /// <summary>主动签发/轮换本机设备 token（由设置窗手动触发；测试环境受 HN_NO_DEVICE_TOKEN_ROTATE 保护）。</summary>
    public async Task<CloudTokenIssueResult> IssueNewDeviceTokenAsync(CancellationToken cancellationToken = default)
    {
        var issuer = new CloudHttpDeviceTokenIssuer(_http, _options.ApiUrl, _options.ClientId, _options.DeviceName);
        var result = await issuer.IssueAsync(_recovery.Credentials, cancellationToken).ConfigureAwait(false);
        if (result.Success && !string.IsNullOrWhiteSpace(result.DeviceToken))
        {
            var updated = _options.WithDeviceToken(result.DeviceToken);
            _options = updated;
            if (_onTokenIssued is not null)
            {
                await _onTokenIssued(updated).ConfigureAwait(false);
            }
        }
        return result;
    }

    /// <summary>
    /// 配置 cloud_take_orders=true 且未处于暂停态时向后端 claim 本机；每个连接只成功后标记一次。
    /// </summary>
    public async Task<bool> EnsureTakeOrdersAsync(CancellationToken cancellationToken = default)
    {
        var acceptOrders = DeviceModeProvider is not null ? DeviceModeProvider().AcceptOrders : _options.TakeOrders;
        if (!_options.TakeOrders || !acceptOrders)
        {
            if (Interlocked.Exchange(ref _claimActive, 0) == 1)
            {
                Interlocked.Exchange(ref _takeOrdersSynced, 0);
                try { await _httpApi.ReleasePrinterAsync(cancellationToken).ConfigureAwait(false); }
                catch (Exception) { }
            }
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
