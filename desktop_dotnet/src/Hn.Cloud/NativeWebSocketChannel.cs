using System.Text.Json;
using System.Text.Json.Nodes;

namespace Hn.Cloud;

/// <summary>
/// Phase 4 原生 WebSocket 实时通道适配器（零移动端/桌面客户端改发版，对接 C# Hn.Backend 的 /ws/printer）。
/// 帧协议为对称 JSON：{type, payload}。
///   · 握手认证只认请求头 X-Printer-Token / X-Client-Id（to query 含 token 直接拒绝；403 映射为 RealtimeChannelException(403) 供 CloudRealtimeSession/CloudDeviceTokenRecovery 自愈）；
///   · 连接成功即 Connected（原生 WebSocket 升级完成即握手成功）；
///   · 心跳：每 HeartbeatInterval 发送 {type:"ping"}，收到 {type:"pong"} 更新 LastPongAt；
///   · 服务端事件（print_task/start_print/printer_state/auth_fail/pong/ack…）按 type 转为 RealtimeEvent(Name=type, Payload=payload)；
///   · SendEventAsync(eventName, payload) 编码为 {type:eventName, payload}（print_success/print_fail/ack/ping）。
/// 不修改既有 SocketIoWebSocketChannel；仍通过 Func&lt;IRealtimeWebSocket&gt; 注入传输，测试使用脚本化 Fake。
/// </summary>
public sealed class NativeWebSocketChannel : IRealtimeChannel
{
    private readonly Func<IRealtimeWebSocket> _transportFactory;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private IRealtimeWebSocket? _transport;
    private CancellationTokenSource? _loopsCts;
    private Task? _receiveLoop;
    private Task? _heartbeatLoop;
    private bool _disposed;

    public NativeWebSocketChannel(Func<IRealtimeWebSocket> transportFactory, string name = "native-websocket")
    {
        _transportFactory = transportFactory ?? throw new ArgumentNullException(nameof(transportFactory));
        Name = name;
    }

    public static NativeWebSocketChannel CreateDefault() => new(() => new ClientWebSocketTransport());

    public string Name { get; }
    public RealtimeChannelState State { get; private set; } = RealtimeChannelState.Disconnected;
    public TimeSpan HeartbeatInterval { get; set; } = TimeSpan.FromSeconds(30);
    public DateTimeOffset? LastPongAt { get; private set; }
    public DateTimeOffset? LastHeartbeatSentAt { get; private set; }

    public event EventHandler<RealtimeChannelStateChanged>? StateChanged;
    public event EventHandler<RealtimeEvent>? EventReceived;

    private void SetState(RealtimeChannelState state, Exception? error = null)
    {
        State = state;
        StateChanged?.Invoke(this, new RealtimeChannelStateChanged(state, error));
    }

    public async Task ConnectAsync(RealtimeConnectRequest request, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(request);
        if (request.Query.Keys.Any(k => k.Equals("token", StringComparison.OrdinalIgnoreCase) || k.Equals("access_token", StringComparison.OrdinalIgnoreCase)))
            throw new RealtimeChannelException("拒绝将认证 token 放进 URL query；必须走请求头", null);
        if (State is RealtimeChannelState.Connected or RealtimeChannelState.Connecting)
            throw new InvalidOperationException("实时通道已连接或正在连接");

        await CleanupTransportAsync().ConfigureAwait(false);
        SetState(RealtimeChannelState.Connecting);
        var transport = _transportFactory();
        try
        {
            await transport.ConnectAsync(request.Endpoint, request.Headers, request.Query, cancellationToken).ConfigureAwait(false);
            _transport = transport;
            _loopsCts = new CancellationTokenSource();
            SetState(RealtimeChannelState.Connected);
            var loopToken = _loopsCts.Token;
            _receiveLoop = Task.Run(() => ReceiveLoopAsync(transport, loopToken));
            _heartbeatLoop = HeartbeatInterval > TimeSpan.Zero
                ? Task.Run(() => HeartbeatLoopAsync(loopToken))
                : Task.CompletedTask;
        }
        catch
        {
            try { await transport.CloseAsync(CancellationToken.None).ConfigureAwait(false); }
            catch (Exception) { }
            await transport.DisposeAsync().ConfigureAwait(false);
            SetState(RealtimeChannelState.Faulted);
            throw;
        }
    }

    private async Task ReceiveLoopAsync(IRealtimeWebSocket transport, CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var frame = await transport.ReceiveTextAsync(cancellationToken).ConfigureAwait(false);
                if (frame is null)
                {
                    if (!cancellationToken.IsCancellationRequested && ReferenceEquals(_transport, transport))
                        SetState(RealtimeChannelState.Disconnected);
                    return;
                }
                JsonObject? root;
                try { root = JsonNode.Parse(frame) as JsonObject; }
                catch (JsonException) { continue; }
                if (root is null) continue;
                var type = (root["type"]?.ToString() ?? root["event"]?.ToString() ?? "").Trim();
                if (type.Length == 0) continue;
                JsonNode? payload = root["payload"] is { } p ? p.DeepClone() : root.DeepClone();
                if (type == CloudEventNames.Pong) LastPongAt = DateTimeOffset.UtcNow;
                EventReceived?.Invoke(this, new RealtimeEvent(type, payload));
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            if (!cancellationToken.IsCancellationRequested && ReferenceEquals(_transport, transport))
                SetState(RealtimeChannelState.Faulted, exception);
        }
    }

    private async Task HeartbeatLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var timer = new PeriodicTimer(HeartbeatInterval);
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                if (State != RealtimeChannelState.Connected) return;
                LastHeartbeatSentAt = DateTimeOffset.UtcNow;
                await SendEventAsync(CloudEventNames.Ping, null, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            if (!cancellationToken.IsCancellationRequested) SetState(RealtimeChannelState.Faulted, exception);
        }
    }

    public async Task SendEventAsync(string eventName, JsonNode? payload = null, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(eventName);
        if (State != RealtimeChannelState.Connected || _transport is null)
            throw new InvalidOperationException("实时通道未连接");
        var frame = new JsonObject { ["type"] = eventName };
        if (payload is not null) frame["payload"] = payload.DeepClone();
        await SendRawAsync(_transport, frame.ToJsonString(), cancellationToken).ConfigureAwait(false);
    }

    private async Task SendRawAsync(IRealtimeWebSocket transport, string frame, CancellationToken cancellationToken)
    {
        await _sendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { await transport.SendTextAsync(frame, cancellationToken).ConfigureAwait(false); }
        finally { _sendLock.Release(); }
    }

    public async Task DisconnectAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed) return;
        await CleanupTransportAsync().ConfigureAwait(false);
        if (State != RealtimeChannelState.Disconnected) SetState(RealtimeChannelState.Disconnected);
    }

    private async Task CleanupTransportAsync()
    {
        var cts = _loopsCts;
        _loopsCts = null;
        if (cts is not null) cts.Cancel();
        var receive = _receiveLoop;
        var heartbeat = _heartbeatLoop;
        _receiveLoop = null;
        _heartbeatLoop = null;
        var transport = _transport;
        _transport = null;
        if (transport is not null)
        {
            try { await transport.CloseAsync(CancellationToken.None).ConfigureAwait(false); } catch (Exception) { }
            try { await transport.DisposeAsync().ConfigureAwait(false); } catch (Exception) { }
        }
        try { await Task.WhenAll(receive ?? Task.CompletedTask, heartbeat ?? Task.CompletedTask).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
        catch (Exception) { }
        cts?.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        await CleanupTransportAsync().ConfigureAwait(false);
        _disposed = true;
        _sendLock.Dispose();
    }
}
