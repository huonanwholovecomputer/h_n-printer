using System.Text.Json.Nodes;

namespace Hn.Cloud;

/// <summary>
/// W2 实时连接会话：把 <see cref="IRealtimeChannel"/> 与 <see cref="CloudDeviceTokenRecovery"/> 串起来。
///   · 每次建连都用 recovery.BuildHeaders() 重新构造 RealtimeConnectRequest（重签后握手头必然是新的 token）；
///   · 握手抛 RealtimeChannelException(401/403) → recovery.RecoverAsync 尝试救一次 → 成功则立即再连一次；
///   · 救不了（无本机 token / 已救过 / 签发失败 / 重签后仍 403）→ Faulted 并抛出，不无限自签；
///   · 连接成功调 recovery.OnConnected() 清零「每次断线只救一次」标志。
/// 不负责 I/O 层心跳/退避重连（由通道适配器/上层调度）。
/// </summary>
public sealed class CloudRealtimeSession : IAsyncDisposable
{
    private readonly IRealtimeChannel _channel;
    private readonly CloudRealtimeEndpoint _endpoint;
    private readonly CloudDeviceTokenRecovery _recovery;
    private bool _disposed;

    public CloudRealtimeSession(
        IRealtimeChannel channel,
        CloudRealtimeEndpoint endpoint,
        CloudDeviceTokenRecovery recovery)
    {
        _channel = channel ?? throw new ArgumentNullException(nameof(channel));
        _endpoint = endpoint ?? throw new ArgumentNullException(nameof(endpoint));
        _recovery = recovery ?? throw new ArgumentNullException(nameof(recovery));
        _channel.StateChanged += OnChannelStateChanged;
        _channel.EventReceived += OnChannelEventReceived;
    }

    public string ChannelName => _channel.Name;
    public RealtimeChannelState State { get; private set; } = RealtimeChannelState.Disconnected;
    public CloudCredentials Credentials => _recovery.Credentials;

    public event EventHandler<RealtimeChannelStateChanged>? StateChanged;
    public event EventHandler<RealtimeEvent>? EventReceived;

    private void OnChannelStateChanged(object? sender, RealtimeChannelStateChanged e)
    {
        if (e.State == RealtimeChannelState.Connected)
        {
            _recovery.OnConnected();
        }

        SetState(e.State, e.Error);
    }

    private void OnChannelEventReceived(object? sender, RealtimeEvent e) => EventReceived?.Invoke(this, e);

    private void SetState(RealtimeChannelState state, Exception? error)
    {
        State = state;
        StateChanged?.Invoke(this, new RealtimeChannelStateChanged(state, error));
    }

    /// <summary>
    /// 建连（最多两次握手：首次 + 一次 401/403 重签后的重试）。响应取消；其它失败转发为原异常。
    /// </summary>
    public async Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        Exception? lastAuthError = null;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            SetState(attempt == 0 ? RealtimeChannelState.Connecting : RealtimeChannelState.Reconnecting, null);
            // 关键：每次 attempt 重新取 headers（不是循环外缓存一份）。
            var request = new RealtimeConnectRequest(_endpoint.Endpoint, _recovery.BuildHeaders(), _endpoint.Query);
            try
            {
                await _channel.ConnectAsync(request, cancellationToken).ConfigureAwait(false);
                _recovery.OnConnected();
                SetState(RealtimeChannelState.Connected, null);
                return;
            }
            catch (RealtimeChannelException exception) when (exception.IsAuthReject)
            {
                lastAuthError = exception;
                var healed = await _recovery.RecoverAsync(exception.HttpStatusCode!.Value, cancellationToken).ConfigureAwait(false);
                if (!healed)
                {
                    SetState(RealtimeChannelState.Faulted, exception);
                    throw;
                }
            }
            catch (Exception exception)
            {
                SetState(RealtimeChannelState.Faulted, exception);
                throw;
            }
        }

        var failure = lastAuthError as RealtimeChannelException
            ?? new RealtimeChannelException("云端认证在重签后仍被拒绝", 403);
        SetState(RealtimeChannelState.Faulted, failure);
        throw failure;
    }

    public Task DisconnectAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return DisconnectCoreAsync(cancellationToken);
    }

    private async Task DisconnectCoreAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _channel.DisconnectAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            SetState(RealtimeChannelState.Disconnected, null);
        }
    }

    public async Task SendEventAsync(string eventName, JsonNode? payload = null, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(eventName);
        await _channel.SendEventAsync(eventName, payload, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _channel.StateChanged -= OnChannelStateChanged;
        _channel.EventReceived -= OnChannelEventReceived;
        await _channel.DisposeAsync().ConfigureAwait(false);
    }
}
