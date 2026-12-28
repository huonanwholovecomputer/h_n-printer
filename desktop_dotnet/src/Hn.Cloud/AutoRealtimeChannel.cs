using System.Text.Json.Nodes;

namespace Hn.Cloud;

/// <summary>
/// 自动协商实时通道（cloud_realtime=auto）：先试 C# Hn.Backend 的原生 /ws/printer，
/// 只要不是认证失败（401/403）就回落旧 Python 后端的 Socket.IO。
///   · 原生成功一次后记住选择，后续重连不再每次先撞 404（直到进程/运行时重建）；
///   · 认证失败原样抛出，交给 CloudRealtimeSession/CloudDeviceTokenRecovery 走硬规矩 18 自愈；
///   · 只转发最终选中通道的状态/事件，避免尝试原生 404 时把 Faulted 暴露给上层。
/// </summary>
public sealed class AutoRealtimeChannel : IRealtimeChannel
{
    private readonly Func<IRealtimeChannel> _socketIoFactory;
    private readonly Func<IRealtimeChannel> _nativeFactory;
    private readonly object _gate = new();
    private IRealtimeChannel? _current;
    private string _preferred = "auto"; // auto | native | socketio（成功一次后固定）
    private RealtimeChannelState _state = RealtimeChannelState.Disconnected;
    private bool _disposed;

    public AutoRealtimeChannel(Func<IRealtimeChannel> socketIoFactory, Func<IRealtimeChannel> nativeFactory)
    {
        _socketIoFactory = socketIoFactory ?? throw new ArgumentNullException(nameof(socketIoFactory));
        _nativeFactory = nativeFactory ?? throw new ArgumentNullException(nameof(nativeFactory));
    }

    public string Name
    {
        get
        {
            lock (_gate)
            {
                return _current?.Name ?? "auto-websocket";
            }
        }
    }

    public RealtimeChannelState State
    {
        get
        {
            lock (_gate)
            {
                return _state;
            }
        }
    }

    public event EventHandler<RealtimeChannelStateChanged>? StateChanged;
    public event EventHandler<RealtimeEvent>? EventReceived;

    private void SetState(RealtimeChannelState state, Exception? error = null)
    {
        lock (_gate)
        {
            _state = state;
        }

        StateChanged?.Invoke(this, new RealtimeChannelStateChanged(state, error));
    }

    private static RealtimeConnectRequest NativeRequest(RealtimeConnectRequest socketIoRequest)
    {
        var uri = socketIoRequest.Endpoint;
        var isSecure = uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            || uri.Scheme.Equals(Uri.UriSchemeWss, StringComparison.OrdinalIgnoreCase);
        var builder = new UriBuilder(uri)
        {
            Scheme = isSecure ? Uri.UriSchemeWss : Uri.UriSchemeWs,
            Port = uri.IsDefaultPort ? -1 : uri.Port,
            Path = "/ws/printer",
            Query = "",
        };
        return new RealtimeConnectRequest(builder.Uri, socketIoRequest.Headers, new Dictionary<string, string>(StringComparer.Ordinal));
    }

    private void OnChildStateChanged(object? sender, RealtimeChannelStateChanged e)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(sender, _current)) return;
            _state = e.State;
        }

        StateChanged?.Invoke(this, e);
    }

    private void OnChildEventReceived(object? sender, RealtimeEvent e)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(sender, _current)) return;
        }

        EventReceived?.Invoke(this, e);
    }

    private async Task<IRealtimeChannel> ConnectOneAsync(
        Func<IRealtimeChannel> factory,
        RealtimeConnectRequest request,
        CancellationToken cancellationToken)
    {
        var channel = factory();
        channel.StateChanged += OnChildStateChanged;
        channel.EventReceived += OnChildEventReceived;
        try
        {
            await channel.ConnectAsync(request, cancellationToken).ConfigureAwait(false);
            return channel;
        }
        catch
        {
            channel.StateChanged -= OnChildStateChanged;
            channel.EventReceived -= OnChildEventReceived;
            try { await channel.DisposeAsync().ConfigureAwait(false); } catch (Exception) { }
            throw;
        }
    }

    public async Task ConnectAsync(RealtimeConnectRequest request, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(request);
        IRealtimeChannel? previous;
        lock (_gate)
        {
            previous = _current;
            _current = null;
        }
        if (previous is not null)
        {
            previous.StateChanged -= OnChildStateChanged;
            previous.EventReceived -= OnChildEventReceived;
            try { await previous.DisposeAsync().ConfigureAwait(false); } catch (Exception) { }
        }

        string preferred;
        lock (_gate)
        {
            preferred = _preferred;
        }

        SetState(RealtimeChannelState.Connecting);
        Exception? nativeError = null;
        if (preferred != "socketio")
        {
            try
            {
                var native = await ConnectOneAsync(_nativeFactory, NativeRequest(request), cancellationToken).ConfigureAwait(false);
                lock (_gate)
                {
                    _current = native;
                    _preferred = "native";
                    _state = RealtimeChannelState.Connected;
                }

                StateChanged?.Invoke(this, new RealtimeChannelStateChanged(RealtimeChannelState.Connected));
                // 原生通道 ConnectAsync 成功时已启动接收循环；补发 Connected 后可能已丢失早期事件，
                // 但 connected/pong/print_task 都在握手之后才到达，时机足够。
                return;
            }
            catch (RealtimeChannelException exception) when (exception.IsAuthReject)
            {
                SetState(RealtimeChannelState.Faulted, exception);
                throw;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                nativeError = exception;
            }
        }

        if (preferred != "native")
        {
            try
            {
                var socketIo = await ConnectOneAsync(_socketIoFactory, request, cancellationToken).ConfigureAwait(false);
                lock (_gate)
                {
                    _current = socketIo;
                    _preferred = "socketio";
                    _state = RealtimeChannelState.Connected;
                }

                StateChanged?.Invoke(this, new RealtimeChannelStateChanged(RealtimeChannelState.Connected));
                return;
            }
            catch (RealtimeChannelException exception) when (exception.IsAuthReject)
            {
                SetState(RealtimeChannelState.Faulted, exception);
                throw;
            }
            catch (Exception socketError)
            {
                var failure = nativeError is null
                    ? socketError
                    : new RealtimeChannelException(
                        "原生 WebSocket 与 Socket.IO 均连接失败：" + nativeError.Message + "；" + socketError.Message,
                        socketError is RealtimeChannelException re ? re.HttpStatusCode : null,
                        socketError);
                SetState(RealtimeChannelState.Faulted, failure);
                throw failure;
            }
        }

        var forcedFailure = nativeError ?? new RealtimeChannelException("强制原生 WebSocket 连接失败");
        SetState(RealtimeChannelState.Faulted, forcedFailure);
        throw forcedFailure;
    }

    public Task SendEventAsync(string eventName, JsonNode? payload = null, CancellationToken cancellationToken = default)
    {
        IRealtimeChannel? current;
        lock (_gate)
        {
            current = _current;
        }

        if (current is null) throw new InvalidOperationException("实时通道尚未连接");
        return current.SendEventAsync(eventName, payload, cancellationToken);
    }

    public async Task DisconnectAsync(CancellationToken cancellationToken = default)
    {
        IRealtimeChannel? current;
        lock (_gate)
        {
            current = _current;
            _current = null;
            _state = RealtimeChannelState.Disconnected;
        }

        try
        {
            if (current is not null)
            {
                current.StateChanged -= OnChildStateChanged;
                current.EventReceived -= OnChildEventReceived;
                try { await current.DisconnectAsync(cancellationToken).ConfigureAwait(false); }
                finally { try { await current.DisposeAsync().ConfigureAwait(false); } catch (Exception) { } }
            }
        }
        finally
        {
            StateChanged?.Invoke(this, new RealtimeChannelStateChanged(RealtimeChannelState.Disconnected));
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        IRealtimeChannel? current;
        lock (_gate)
        {
            current = _current;
            _current = null;
        }

        if (current is not null)
        {
            current.StateChanged -= OnChildStateChanged;
            current.EventReceived -= OnChildEventReceived;
            await current.DisposeAsync().ConfigureAwait(false);
        }
    }
}
