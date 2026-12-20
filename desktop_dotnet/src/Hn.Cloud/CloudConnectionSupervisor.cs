using System.Text.Json.Nodes;

namespace Hn.Cloud;

/// <summary>
/// 云端实时连接监督器：把 CloudRealtimeSession + CloudReconnectPolicy 串成自动重连循环。
///   · 建连成功 → policy.OnConnected(now)，等待通道 Disconnected/Faulted（或取消）；
///   · 断线/建连失败 → 若本次连接稳定满 StableDuration 先 CheckStabilityReset（等价于 Python 连上 10s 定时器在断线前触发）；
///     再 OnConnectionLost(authFail: 收到过 auth_fail 事件或异常 IsAuthFailEvent)；
///   · 按 decision.Delay 等待（delay 可注入，测试无需真实 sleep）后重连；ShouldStop（auth_fail 上限）则退出循环；
///   · 取消时退出并断开 session；RunAsync 可直接 await，Start() 后台运行，StopAsync 取消并断开；
///   · 事件转发：StateChanged（session 透传）、ConnectionLost、ReconnectScheduled、StabilityReset；
///   · 业务 ack/超时由上层 CloudStatusReporter 处理（本类只管连接）。
/// </summary>
public sealed class CloudConnectionSupervisor : IAsyncDisposable
{
    private readonly CloudRealtimeSession _session;
    private readonly CloudReconnectPolicy _policy;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly Func<DateTimeOffset> _clock;
    private readonly object _gate = new();
    private CancellationTokenSource? _loopCts;
    private Task? _loopTask;
    private int _running;
    private volatile bool _authFailObserved;
    private bool _disposed;

    public CloudConnectionSupervisor(
        CloudRealtimeSession session,
        CloudReconnectPolicy policy,
        Func<TimeSpan, CancellationToken, Task>? delay = null,
        Func<DateTimeOffset>? clock = null)
    {
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _policy = policy ?? throw new ArgumentNullException(nameof(policy));
        _delay = delay ?? ((timeSpan, token) => Task.Delay(timeSpan, token));
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _session.StateChanged += OnSessionStateChanged;
        _session.EventReceived += OnSessionEventReceived;
    }

    public CloudRealtimeSession Session => _session;
    public CloudReconnectPolicy Policy => _policy;
    public CloudReconnectDecision? LastDecision { get; private set; }
    public Exception? LastError { get; private set; }
    public bool IsRunning => Volatile.Read(ref _running) == 1;

    public event EventHandler<RealtimeChannelStateChanged>? StateChanged;
    public event EventHandler<CloudReconnectDecision>? ReconnectScheduled;
    public event EventHandler<Exception>? ConnectionLost;
    public event EventHandler<CloudReconnectPolicy>? StabilityReset;

    private void OnSessionStateChanged(object? sender, RealtimeChannelStateChanged e) => StateChanged?.Invoke(this, e);

    private void OnSessionEventReceived(object? sender, RealtimeEvent e)
    {
        if (e.Name == CloudEventNames.AuthFail)
        {
            _authFailObserved = true;
        }
    }

    /// <summary>后台启动自动重连循环；已在运行时抛 InvalidOperationException。</summary>
    public void Start(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        lock (_gate)
        {
            if (_loopTask is { IsCompleted: false })
            {
                throw new InvalidOperationException("云端连接监督器正在运行");
            }

            _loopCts?.Dispose();
            _loopCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _loopTask = Task.Run(() => RunAsync(_loopCts.Token));
        }
    }

    /// <summary>取消后台循环并等待退出、断开连接。没有启动过则安全返回。</summary>
    public async Task StopAsync()
    {
        Task? task;
        lock (_gate)
        {
            _loopCts?.Cancel();
            task = _loopTask;
        }

        if (task is not null)
        {
            try
            {
                await task.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception)
            {
            }
        }

        try
        {
            await _session.DisconnectAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is ObjectDisposedException or InvalidOperationException or OperationCanceledException)
        {
        }
    }

    /// <summary>
    /// 前台运行自动重连循环直到取消或 auth_fail 达到上限停止。同一实例不允许并发 RunAsync。
    /// 退出时总是尽力断开当前连接；取消不抛 OperationCanceledException（正常返回）。
    /// </summary>
    public async Task RunAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (Interlocked.CompareExchange(ref _running, 1, 0) != 0)
        {
            throw new InvalidOperationException("云端连接监督器正在运行");
        }

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                _authFailObserved = false;
                Exception? failure = null;
                var connectedThisAttempt = false;
                var lostTcs = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
                void OnState(object? sender, RealtimeChannelStateChanged e)
                {
                    if (e.State is RealtimeChannelState.Disconnected or RealtimeChannelState.Faulted)
                    {
                        lostTcs.TrySetResult(e.Error);
                    }
                }

                _session.StateChanged += OnState;
                try
                {
                    try
                    {
                        await _session.ConnectAsync(cancellationToken).ConfigureAwait(false);
                        connectedThisAttempt = true;
                        _policy.OnConnected(_clock());
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        break;
                    }
                    catch (Exception exception)
                    {
                        failure = exception;
                    }

                    if (failure is null)
                    {
                        using var registration = cancellationToken.Register(() => lostTcs.TrySetCanceled(cancellationToken));
                        try
                        {
                            var lostError = await lostTcs.Task.ConfigureAwait(false);
                            failure = lostError ?? new RealtimeChannelException("云端连接已断开");
                        }
                        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                        {
                            break;
                        }
                    }
                }
                finally
                {
                    _session.StateChanged -= OnState;
                }

                if (cancellationToken.IsCancellationRequested)
                {
                    break;
                }

                var lossTime = _clock();
                if (connectedThisAttempt && _policy.CheckStabilityReset(lossTime))
                {
                    StabilityReset?.Invoke(this, _policy);
                }

                var authFail = _authFailObserved || failure is RealtimeChannelException { IsAuthFailEvent: true };
                _authFailObserved = false;
                var effectiveFailure = failure ?? new RealtimeChannelException("云端连接失败");
                LastError = effectiveFailure;
                ConnectionLost?.Invoke(this, effectiveFailure);
                var decision = _policy.OnConnectionLost(authFail, lossTime);
                LastDecision = decision;
                ReconnectScheduled?.Invoke(this, decision);
                if (decision.ShouldStop)
                {
                    break;
                }

                var delay = decision.Delay ?? TimeSpan.Zero;
                if (delay > TimeSpan.Zero)
                {
                    try
                    {
                        await _delay(delay, cancellationToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        break;
                    }
                }
            }
        }
        finally
        {
            try
            {
                await _session.DisconnectAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is ObjectDisposedException or InvalidOperationException or OperationCanceledException)
            {
            }

            Interlocked.Exchange(ref _running, 0);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        await StopAsync().ConfigureAwait(false);
        _session.StateChanged -= OnSessionStateChanged;
        _session.EventReceived -= OnSessionEventReceived;
        lock (_gate)
        {
            _loopCts?.Dispose();
            _loopCts = null;
            _loopTask = null;
        }

        await _session.DisposeAsync().ConfigureAwait(false);
    }
}
