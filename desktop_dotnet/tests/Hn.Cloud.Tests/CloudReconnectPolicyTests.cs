namespace Hn.Cloud.Tests;

public class CloudReconnectPolicyTests
{
    [Fact]
    public void Normal_disconnect_starts_2s_doubles_and_caps_120s_with_jitter()
    {
        var noJitter = new CloudReconnectPolicy(jitter: () => 0.0);
        Assert.Equal(TimeSpan.FromSeconds(2), noJitter.ReconnectBaseDelay);
        Assert.Equal(TimeSpan.FromSeconds(120), noJitter.ReconnectMaxDelay);
        Assert.Equal(6, noJitter.MaxAuthFailRetries);
        Assert.Equal(TimeSpan.FromSeconds(10), noJitter.StableDuration);

        var d1 = noJitter.OnConnectionLost();
        Assert.Equal(TimeSpan.FromSeconds(2), d1.Delay);
        Assert.Equal(1, d1.ReconnectCount);
        Assert.False(d1.ShouldStop);
        Assert.Equal("connection_lost", d1.Reason);
        var d2 = noJitter.OnConnectionLost();
        Assert.Equal(TimeSpan.FromSeconds(4), d2.Delay);
        Assert.Equal(2, d2.ReconnectCount);
        var d3 = noJitter.OnConnectionLost();
        Assert.Equal(TimeSpan.FromSeconds(8), d3.Delay);
        var d4 = noJitter.OnConnectionLost();
        Assert.Equal(TimeSpan.FromSeconds(16), d4.Delay);
        var d5 = noJitter.OnConnectionLost();
        Assert.Equal(TimeSpan.FromSeconds(32), d5.Delay);
        var d6 = noJitter.OnConnectionLost();
        Assert.Equal(TimeSpan.FromSeconds(64), d6.Delay);
        var d7 = noJitter.OnConnectionLost();
        Assert.Equal(TimeSpan.FromSeconds(120), d7.Delay); // 128 → 封顶 120
        var d8 = noJitter.OnConnectionLost();
        Assert.Equal(TimeSpan.FromSeconds(120), d8.Delay);
        Assert.Equal(8, d8.ReconnectCount);

        var half = new CloudReconnectPolicy(jitter: () => 0.5);
        Assert.Equal(TimeSpan.FromSeconds(3), half.OnConnectionLost().Delay); // 2 * (1 + 0.5)
        Assert.Equal(TimeSpan.FromSeconds(6), half.OnConnectionLost().Delay); // 4 * 1.5
        var jitteredAuth = new CloudReconnectPolicy(jitter: () => 0.5);
        var a1 = jitteredAuth.OnConnectionLost(authFail: true);
        Assert.Equal(TimeSpan.FromSeconds(11.5), a1.Delay); // 10 * (1 + 0.5*0.3)
        var a2 = jitteredAuth.OnConnectionLost(authFail: true);
        Assert.Equal(TimeSpan.FromSeconds(23), a2.Delay);
        Assert.Equal(TimeSpan.FromSeconds(4), new CloudReconnectPolicy(jitter: () => 1.0).OnConnectionLost().Delay); // 2*(1+1)=4
        var capAuth = new CloudReconnectPolicy(jitter: () => 1.0);
        for (var i = 0; i < 3; i++) capAuth.OnConnectionLost(authFail: true);
        var third = capAuth.OnConnectionLost(authFail: true);
        Assert.Equal(TimeSpan.FromSeconds(60), third.Delay); // 80*1.3 封顶 60
    }

    [Fact]
    public void Stability_reset_happens_only_after_10_seconds_connected_and_only_once()
    {
        var now = new DateTimeOffset(2026, 12, 20, 23, 10, 0, TimeSpan.Zero);
        var policy = new CloudReconnectPolicy(jitter: () => 0.0, clock: () => now);
        Assert.False(policy.CheckStabilityReset());

        policy.OnConnectionLost();
        policy.OnConnectionLost();
        Assert.Equal(2, policy.ReconnectCount);

        policy.OnConnected();
        Assert.Equal(2, policy.ReconnectCount); // 连上不立即清零
        now = now.AddSeconds(9);
        Assert.Equal(TimeSpan.FromSeconds(1), policy.TimeUntilStabilityReset());
        Assert.False(policy.CheckStabilityReset());
        Assert.Equal(2, policy.ReconnectCount);
        now = now.AddSeconds(1);
        Assert.Equal(TimeSpan.Zero, policy.TimeUntilStabilityReset());
        Assert.True(policy.CheckStabilityReset());
        Assert.Equal(0, policy.ReconnectCount);
        Assert.Null(policy.TimeUntilStabilityReset());
        Assert.False(policy.CheckStabilityReset());
        Assert.False(policy.CheckStabilityReset(now.AddMinutes(5)));

        // 稳定清零后下一次普通断线从 2s 重新开始
        Assert.Equal(TimeSpan.FromSeconds(2), policy.OnConnectionLost().Delay);

        // 连上不足 10s 又断：计时取消，不计清零
        policy.OnConnected(now);
        now = now.AddSeconds(5);
        var earlyLoss = policy.OnConnectionLost();
        Assert.Equal(TimeSpan.FromSeconds(4), earlyLoss.Delay); // 上次断线后 count=1，本次使用 2^1
        Assert.Equal(2, policy.ReconnectCount);
        Assert.False(policy.CheckStabilityReset(now.AddSeconds(30)));

        // 重新连上并满 10s 才清零
        policy.OnConnected(now);
        now = now.AddSeconds(10);
        Assert.True(policy.CheckStabilityReset());
        Assert.Equal(0, policy.ReconnectCount);
    }

    [Fact]
    public void Auth_fail_backoff_is_10s_capped_60s_and_stops_at_6_until_reset()
    {
        var policy = new CloudReconnectPolicy(jitter: () => 0.0);
        var expected = new[] { 10, 20, 40, 60, 60 };
        for (var i = 0; i < expected.Length; i++)
        {
            var decision = policy.OnConnectionLost(authFail: true);
            Assert.Equal(TimeSpan.FromSeconds(expected[i]), decision.Delay);
            Assert.False(decision.ShouldStop);
            Assert.Equal("auth_fail", decision.Reason);
            Assert.Equal(i + 1, decision.AuthFailCount);
            Assert.Equal(0, decision.ReconnectCount);
        }

        var stop = policy.OnConnectionLost(authFail: true);
        Assert.True(stop.ShouldStop);
        Assert.Null(stop.Delay);
        Assert.Equal("auth_fail_limit", stop.Reason);
        Assert.Equal(6, stop.AuthFailCount);
        Assert.True(policy.AuthFailStopped);

        var again = policy.OnConnectionLost();
        Assert.True(again.ShouldStop);
        Assert.Null(again.Delay);
        Assert.Equal(6, again.AuthFailCount);

        policy.OnConnected();
        Assert.True(policy.AuthFailStopped); // OnConnected 不恢复 auth_fail 停止状态
        Assert.True(policy.CheckStabilityReset(DateTimeOffset.UtcNow.AddHours(1)));
        Assert.Equal(6, policy.AuthFailCount);

        policy.Reset();
        Assert.False(policy.AuthFailStopped);
        Assert.Equal(0, policy.AuthFailCount);
        Assert.Equal(0, policy.ReconnectCount);
        var normal = policy.OnConnectionLost();
        Assert.Equal(TimeSpan.FromSeconds(2), normal.Delay);
        Assert.Equal(1, normal.ReconnectCount);
    }

    [Fact]
    public void Auth_fail_history_keeps_auth_backoff_for_later_normal_disconnect_until_reset()
    {
        var now = new DateTimeOffset(2026, 12, 20, 23, 20, 0, TimeSpan.Zero);
        var policy = new CloudReconnectPolicy(jitter: () => 0.0, clock: () => now);
        var auth = policy.OnConnectionLost(authFail: true);
        Assert.Equal(TimeSpan.FromSeconds(10), auth.Delay);

        policy.OnConnected(now);
        now = now.AddSeconds(10);
        Assert.True(policy.CheckStabilityReset());
        Assert.Equal(0, policy.ReconnectCount);
        Assert.Equal(1, policy.AuthFailCount);

        var later = policy.OnConnectionLost();
        Assert.Equal(TimeSpan.FromSeconds(10), later.Delay); // 对齐 Python：auth_fail_count>0 时仍走 auth 档
        Assert.Equal("auth_fail_backoff", later.Reason);
        Assert.Equal(0, later.ReconnectCount);
        Assert.Equal(1, later.AuthFailCount);

        policy.Reset();
        var afterReset = policy.OnConnectionLost();
        Assert.Equal(TimeSpan.FromSeconds(2), afterReset.Delay);
        Assert.Equal("connection_lost", afterReset.Reason);
        Assert.Equal(1, afterReset.ReconnectCount);
    }

    [Fact]
    public void Custom_bounds_clock_and_stability_duration_are_respected()
    {
        var now = new DateTimeOffset(2026, 12, 20, 23, 30, 0, TimeSpan.Zero);
        var policy = new CloudReconnectPolicy(
            reconnectBase: TimeSpan.FromSeconds(1),
            reconnectMax: TimeSpan.FromSeconds(5),
            authFailBase: TimeSpan.FromSeconds(2),
            authFailMax: TimeSpan.FromSeconds(4),
            stableDuration: TimeSpan.FromSeconds(3),
            maxAuthFailRetries: 2,
            jitter: () => 0.0,
            clock: () => now);

        Assert.Equal(TimeSpan.FromSeconds(1), policy.OnConnectionLost().Delay);
        Assert.Equal(TimeSpan.FromSeconds(2), policy.OnConnectionLost().Delay);
        Assert.Equal(TimeSpan.FromSeconds(4), policy.OnConnectionLost().Delay);
        Assert.Equal(TimeSpan.FromSeconds(5), policy.OnConnectionLost().Delay);
        Assert.Equal(TimeSpan.FromSeconds(5), policy.OnConnectionLost().Delay);

        policy.Reset();
        policy.OnConnected();
        now = now.AddSeconds(1);
        Assert.Equal(TimeSpan.FromSeconds(2), policy.TimeUntilStabilityReset());
        now = now.AddSeconds(2);
        Assert.True(policy.CheckStabilityReset());

        var first = policy.OnConnectionLost(authFail: true);
        Assert.Equal(TimeSpan.FromSeconds(2), first.Delay);
        Assert.False(first.ShouldStop);
        var second = policy.OnConnectionLost(authFail: true);
        Assert.True(second.ShouldStop);
        Assert.Null(second.Delay);
        Assert.Equal("auth_fail_limit", second.Reason);

        Assert.Throws<ArgumentOutOfRangeException>(() => new CloudReconnectPolicy(reconnectBase: TimeSpan.FromSeconds(2), reconnectMax: TimeSpan.FromSeconds(1)));
        Assert.Throws<ArgumentOutOfRangeException>(() => new CloudReconnectPolicy(maxAuthFailRetries: 0));
    }
}
