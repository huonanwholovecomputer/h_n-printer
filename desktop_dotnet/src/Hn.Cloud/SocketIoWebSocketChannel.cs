using System.Text.Json.Nodes;

namespace Hn.Cloud;

/// <summary>
/// Socket.IO v4 客户端适配器（Engine.IO v4 直连 WebSocket）：
///   · 连接：ClientWebSocket 连 `/socket.io/?EIO=4&transport=websocket`，`X-Printer-Token`/`X-Client-Id` 走握手头；
///     拒绝 token 放在 query（硬规矩 18 的日志泄密防线）；
///   · 握手：收 Engine.IO open(0) → 发 Socket.IO namespace connect("40") → 收 40{...} 才算 Connected；
///     收 auth_fail 事件或 token/认证类 CONNECT_ERROR → RealtimeChannelException(403)，供 CloudRealtimeSession 自愈；
///   · 运行：Engine.IO ping(2) 自动回 pong("3")；每 HeartbeatInterval（默认 30s，对齐 Python HEARTBEAT_INTERVAL）
///     发送业务 ping 事件 `42["ping"]`（服务端回 pong 事件）；把 42[...] 事件转发为 EventReceived；
///   · 断线/IO 异常 → Faulted(Error) 或 Disconnected，上层可重新 ConnectAsync（每次重新走最新 headers）。
/// 通过 Func&lt;IRealtimeWebSocket&gt; 注入传输，测试用脚本化 fake，无需真实网络/云端。
/// </summary>
public sealed class SocketIoWebSocketChannel : IRealtimeChannel
{
    private readonly Func<IRealtimeWebSocket> _transportFactory;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private IRealtimeWebSocket? _transport;
    private CancellationTokenSource? _loopsCts;
    private Task? _receiveLoop;
    private Task? _heartbeatLoop;
    private bool _disposed;

    public SocketIoWebSocketChannel(Func<IRealtimeWebSocket> transportFactory, string name = "socket.io")
    {
        _transportFactory = transportFactory ?? throw new ArgumentNullException(nameof(transportFactory));
        Name = name;
    }

    /// <summary>生产默认：ClientWebSocket 直连实现。</summary>
    public static SocketIoWebSocketChannel CreateDefault() => new(() => new ClientWebSocketTransport());

    public string Name { get; }
    public RealtimeChannelState State { get; private set; } = RealtimeChannelState.Disconnected;
    public TimeSpan HeartbeatInterval { get; set; } = TimeSpan.FromSeconds(30);
    public TimeSpan HandshakeTimeout { get; set; } = TimeSpan.FromSeconds(25);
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
        if (request.Query.Keys.Any(k => k.Equals("token", StringComparison.OrdinalIgnoreCase)))
        {
            throw new RealtimeChannelException("拒绝将认证 token 放进 URL query；必须走请求头", null);
        }

        if (State is RealtimeChannelState.Connected or RealtimeChannelState.Connecting)
        {
            throw new InvalidOperationException("实时通道已连接或正在连接");
        }

        await CleanupTransportAsync().ConfigureAwait(false);
        SetState(RealtimeChannelState.Connecting);
        var transport = _transportFactory();
        try
        {
            await transport.ConnectAsync(request.Endpoint, request.Headers, request.Query, cancellationToken).ConfigureAwait(false);

            var pendingEvents = new List<RealtimeEvent>();
            var sentNamespaceConnect = false;
            using var handshakeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            if (HandshakeTimeout > TimeSpan.Zero)
            {
                handshakeCts.CancelAfter(HandshakeTimeout);
            }

            try
            {
                while (true)
                {
                    var frame = await transport.ReceiveTextAsync(handshakeCts.Token).ConfigureAwait(false);
                    if (frame is null)
                    {
                        throw new RealtimeChannelException(frame == null ? "Socket.IO 在命名空间握手前关闭连接" : "未知", null);
                    }

                    var packet = SocketIoCodec.Parse(frame);
                    switch (packet.EngineType)
                    {
                        case EngineIoPacketType.Open:
                            if (!sentNamespaceConnect)
                            {
                                await SendRawAsync(transport, SocketIoCodec.NamespaceConnectFrame, handshakeCts.Token).ConfigureAwait(false);
                                sentNamespaceConnect = true;
                            }

                            break;
                        case EngineIoPacketType.Ping:
                            await SendRawAsync(transport, SocketIoCodec.PongFrame, handshakeCts.Token).ConfigureAwait(false);
                            break;
                        case EngineIoPacketType.Close:
                            throw new RealtimeChannelException("Socket.IO 在命名空间握手前关闭", null);
                        case EngineIoPacketType.Message when packet.IsConnect:
                            goto handshakeDone;
                        case EngineIoPacketType.Message when packet.SocketIoType == 4:
                            var connectError = packet.ErrorMessage ?? "Socket.IO CONNECT_ERROR";
                            var isAuth = connectError.Contains("token", StringComparison.OrdinalIgnoreCase)
                                || connectError.Contains("认证", StringComparison.Ordinal)
                                || connectError.Contains("auth", StringComparison.OrdinalIgnoreCase);
                            throw new RealtimeChannelException("Socket.IO 连接被拒：" + connectError, isAuth ? 403 : null);
                        case EngineIoPacketType.Message when packet.IsEvent:
                            if (packet.EventName == CloudEventNames.AuthFail)
                            {
                                var authMessage = packet.Payload?["message"]?.GetValue<string>() ?? "token 无效";
                                throw new RealtimeChannelException("云端认证失败：" + authMessage, 403, null, isAuthFailEvent: true);
                            }

                            pendingEvents.Add(new RealtimeEvent(packet.EventName!, packet.Payload?.DeepClone()));
                            break;
                    }
                }
            }
            catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
            {
                throw new RealtimeChannelException("Socket.IO 握手超时", null, exception);
            }
            catch (OperationCanceledException)
            {
                throw;
            }

        handshakeDone:
            _transport = transport;
            _loopsCts = new CancellationTokenSource();
            SetState(RealtimeChannelState.Connected);
            foreach (var pending in pendingEvents)
            {
                EventReceived?.Invoke(this, pending);
            }

            var loopToken = _loopsCts.Token;
            _receiveLoop = Task.Run(() => ReceiveLoopAsync(transport, loopToken));
            _heartbeatLoop = HeartbeatInterval > TimeSpan.Zero
                ? Task.Run(() => HeartbeatLoopAsync(loopToken))
                : Task.CompletedTask;
        }
        catch
        {
            try
            {
                await transport.CloseAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception)
            {
            }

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
                    {
                        SetState(RealtimeChannelState.Disconnected);
                    }

                    return;
                }

                var packet = SocketIoCodec.Parse(frame);
                switch (packet.EngineType)
                {
                    case EngineIoPacketType.Ping:
                        await SendRawAsync(transport, SocketIoCodec.PongFrame, cancellationToken).ConfigureAwait(false);
                        break;
                    case EngineIoPacketType.Close:
                        if (!cancellationToken.IsCancellationRequested && ReferenceEquals(_transport, transport))
                        {
                            SetState(RealtimeChannelState.Disconnected);
                        }

                        return;
                    case EngineIoPacketType.Message when packet.IsEvent:
                        if (packet.EventName == CloudEventNames.Pong)
                        {
                            LastPongAt = DateTimeOffset.UtcNow;
                        }

                        EventReceived?.Invoke(this, new RealtimeEvent(packet.EventName!, packet.Payload?.DeepClone()));
                        break;
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            if (!cancellationToken.IsCancellationRequested && ReferenceEquals(_transport, transport))
            {
                SetState(RealtimeChannelState.Faulted, exception);
            }
        }
    }

    private async Task HeartbeatLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var timer = new PeriodicTimer(HeartbeatInterval);
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                if (State != RealtimeChannelState.Connected)
                {
                    return;
                }

                LastHeartbeatSentAt = DateTimeOffset.UtcNow;
                await SendEventAsync(CloudEventNames.Ping, null, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            if (!cancellationToken.IsCancellationRequested)
            {
                SetState(RealtimeChannelState.Faulted, exception);
            }
        }
    }

    public async Task SendEventAsync(string eventName, JsonNode? payload = null, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(eventName);
        if (State != RealtimeChannelState.Connected || _transport is null)
        {
            throw new InvalidOperationException("实时通道未连接");
        }

        await SendRawAsync(_transport, SocketIoCodec.EncodeEvent(eventName, payload), cancellationToken).ConfigureAwait(false);
    }

    private async Task SendRawAsync(IRealtimeWebSocket transport, string frame, CancellationToken cancellationToken)
    {
        await _sendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await transport.SendTextAsync(frame, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    public async Task DisconnectAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed)
        {
            return;
        }

        await CleanupTransportAsync().ConfigureAwait(false);
        if (State != RealtimeChannelState.Disconnected)
        {
            SetState(RealtimeChannelState.Disconnected);
        }
    }

    private async Task CleanupTransportAsync()
    {
        var cts = _loopsCts;
        _loopsCts = null;
        if (cts is not null)
        {
            cts.Cancel();
        }

        var receive = _receiveLoop;
        var heartbeat = _heartbeatLoop;
        _receiveLoop = null;
        _heartbeatLoop = null;
        var transport = _transport;
        _transport = null;

        if (transport is not null)
        {
            try
            {
                await transport.CloseAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception)
            {
            }

            try
            {
                await transport.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception)
            {
            }
        }

        try
        {
            await Task.WhenAll(receive ?? Task.CompletedTask, heartbeat ?? Task.CompletedTask).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        catch (Exception)
        {
        }

        cts?.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        await CleanupTransportAsync().ConfigureAwait(false);
        _disposed = true;
        _sendLock.Dispose();
    }
}
