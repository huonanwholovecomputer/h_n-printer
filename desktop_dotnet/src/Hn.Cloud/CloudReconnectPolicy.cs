namespace Hn.Cloud;

public sealed record CloudReconnectDecision(
    TimeSpan? Delay,
    bool ShouldStop,
    string Reason,
    int ReconnectCount,
    int AuthFailCount);

/// <summary>
/// 云端长连重连退避策略（对齐 Python CloudClient._run_loop / _on_auth_fail / _schedule_backoff_reset）：
///   · 普通断线：delay = min(base * 2^reconnectCount * (1 + jitter), max)，默认 base=2s、max=120s；
///     每次计算后 reconnectCount++（首轮 2s 起）；
///   · 连接稳定 10s 后只清零 reconnectCount（防止连上即断时退避被反复重置）；OnConnected 不立即清零；
///   · auth_fail：计数 +1，delay = min(10s * 2^(count-1) * (1 + jitter*0.3), 60s)；
///     count >= 6 后停止自动重连（ShouldStop=true），需人工处理/Reset（Python 为永久停止直至 start() 重置）；
///   · 与 Python 一致：auth_fail_count>0 期间，后续普通断线也沿用 auth_fail 退避档；OnConnected 不清 auth_fail_count，
///     只有 Reset()（对应重新 start/修改配置后重启）清零；
///   · 本类只管决策，不 sleep、不建连，时间/jitter 可注入，便于确定性单测。
/// </summary>
public sealed class CloudReconnectPolicy
{
    public static readonly TimeSpan DefaultReconnectBaseDelay = TimeSpan.FromSeconds(2);
    public static readonly TimeSpan DefaultReconnectMaxDelay = TimeSpan.FromSeconds(120);
    public static readonly TimeSpan DefaultAuthFailBaseDelay = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan DefaultAuthFailMaxDelay = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan DefaultStableDuration = TimeSpan.FromSeconds(10);
    public const int DefaultMaxAuthFailRetries = 6;
    public const double DefaultAuthFailJitterFactor = 0.3;

    private readonly TimeSpan _reconnectBase;
    private readonly TimeSpan _reconnectMax;
    private readonly TimeSpan _authFailBase;
    private readonly TimeSpan _authFailMax;
    private readonly TimeSpan _stableDuration;
    private readonly int _maxAuthFailRetries;
    private readonly double _authFailJitterFactor;
    private readonly Func<double> _jitter;
    private readonly Func<DateTimeOffset> _clock;
    private DateTimeOffset? _connectedAt;
    private bool _stableResetDone;
    private bool _authFailStopped;
    private int _reconnectCount;
    private int _authFailCount;

    public CloudReconnectPolicy(
        TimeSpan? reconnectBase = null,
        TimeSpan? reconnectMax = null,
        TimeSpan? authFailBase = null,
        TimeSpan? authFailMax = null,
        TimeSpan? stableDuration = null,
        int maxAuthFailRetries = DefaultMaxAuthFailRetries,
        double authFailJitterFactor = DefaultAuthFailJitterFactor,
        Func<double>? jitter = null,
        Func<DateTimeOffset>? clock = null)
    {
        _reconnectBase = reconnectBase ?? DefaultReconnectBaseDelay;
        _reconnectMax = reconnectMax ?? DefaultReconnectMaxDelay;
        _authFailBase = authFailBase ?? DefaultAuthFailBaseDelay;
        _authFailMax = authFailMax ?? DefaultAuthFailMaxDelay;
        _stableDuration = stableDuration ?? DefaultStableDuration;
        _maxAuthFailRetries = maxAuthFailRetries;
        _authFailJitterFactor = authFailJitterFactor;
        _jitter = jitter ?? (() => Random.Shared.NextDouble());
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        if (_reconnectBase < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(reconnectBase));
        if (_reconnectMax < _reconnectBase) throw new ArgumentOutOfRangeException(nameof(reconnectMax));
        if (_authFailBase < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(authFailBase));
        if (_authFailMax < _authFailBase) throw new ArgumentOutOfRangeException(nameof(authFailMax));
        if (_stableDuration < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(stableDuration));
        if (_maxAuthFailRetries <= 0) throw new ArgumentOutOfRangeException(nameof(maxAuthFailRetries));
        if (_authFailJitterFactor < 0) throw new ArgumentOutOfRangeException(nameof(authFailJitterFactor));
    }

    public TimeSpan ReconnectBaseDelay => _reconnectBase;
    public TimeSpan ReconnectMaxDelay => _reconnectMax;
    public TimeSpan AuthFailBaseDelay => _authFailBase;
    public TimeSpan AuthFailMaxDelay => _authFailMax;
    public TimeSpan StableDuration => _stableDuration;
    public int MaxAuthFailRetries => _maxAuthFailRetries;
    public int ReconnectCount => _reconnectCount;
    public int AuthFailCount => _authFailCount;
    public bool AuthFailStopped => _authFailStopped;
    public bool IsConnectedObserved => _connectedAt is not null;

    /// <summary>连接建立成功：开始稳定期计时（到 StableDuration 后才由 CheckStabilityReset 清零 reconnectCount）。</summary>
    public void OnConnected(DateTimeOffset? now = null)
    {
        _connectedAt = now ?? _clock();
        _stableResetDone = false;
    }

    /// <summary>
    /// 连接已稳定满 StableDuration → 清零 reconnectCount 并返回 true（同一连接只触发一次）。
    /// 未连接/未到时间/已清零返回 false。
    /// </summary>
    public bool CheckStabilityReset(DateTimeOffset? now = null)
    {
        if (_connectedAt is null || _stableResetDone)
        {
            return false;
        }

        var current = now ?? _clock();
        if (current - _connectedAt.Value < _stableDuration)
        {
            return false;
        }

        _reconnectCount = 0;
        _stableResetDone = true;
        return true;
    }

    public TimeSpan? TimeUntilStabilityReset(DateTimeOffset? now = null)
    {
        if (_connectedAt is null || _stableResetDone)
        {
            return null;
        }

        var remain = _connectedAt.Value + _stableDuration - (now ?? _clock());
        return remain <= TimeSpan.Zero ? TimeSpan.Zero : remain;
    }

    /// <summary>
    /// 记录一次断线/连接失败并给出下一次重连等待。authFail=true 表示收到 auth_fail 事件（计数+1）。
    /// 若 auth_fail 达到上限，返回 ShouldStop=true、Delay=null；之后持续 ShouldStop=true（直到 Reset）。
    /// </summary>
    public CloudReconnectDecision OnConnectionLost(bool authFail = false, DateTimeOffset? now = null)
    {
        _connectedAt = null;
        _stableResetDone = false;
        if (authFail)
        {
            _authFailCount++;
        }

        if (_authFailStopped || (_authFailCount >= _maxAuthFailRetries && authFail))
        {
            _authFailStopped = true;
            return new CloudReconnectDecision(null, true, "auth_fail_limit", _reconnectCount, _authFailCount);
        }

        if (_authFailCount > 0)
        {
            // Python: _run_loop 中 if self._auth_fail_count > 0 → 使用 auth_fail 退避档（10s 起、封顶 60s）
            var exponent = Math.Min(_authFailCount - 1, 30);
            var factor = 1.0 + _jitter() * _authFailJitterFactor;
            var authDelay = Clamp(_authFailBase.TotalMilliseconds * Math.Pow(2, exponent) * factor, _authFailMax.TotalMilliseconds);
            return new CloudReconnectDecision(TimeSpan.FromMilliseconds(authDelay), false, authFail ? "auth_fail" : "auth_fail_backoff", _reconnectCount, _authFailCount);
        }

        var normalFactor = 1.0 + _jitter();
        var delayMs = _reconnectBase.TotalMilliseconds * Math.Pow(2, Math.Min(_reconnectCount, 30)) * normalFactor;
        delayMs = Clamp(delayMs, _reconnectMax.TotalMilliseconds);
        _reconnectCount++;
        return new CloudReconnectDecision(TimeSpan.FromMilliseconds(delayMs), false, "connection_lost", _reconnectCount, _authFailCount);
    }

    /// <summary>对应重新 start（例如用户改云端配置后重启客户端）：清零退避、auth_fail 计数/停止标志与稳定期。</summary>
    public void Reset()
    {
        _connectedAt = null;
        _stableResetDone = false;
        _authFailStopped = false;
        _reconnectCount = 0;
        _authFailCount = 0;
    }

    private static double Clamp(double value, double maxMs)
    {
        if (double.IsNaN(value) || value < 0) return 0;
        if (double.IsInfinity(value)) return maxMs;
        return Math.Min(value, maxMs);
    }
}
