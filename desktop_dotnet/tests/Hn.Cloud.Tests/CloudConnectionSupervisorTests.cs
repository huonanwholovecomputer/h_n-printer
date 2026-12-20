using System.Text.Json.Nodes;

namespace Hn.Cloud.Tests;

public class CloudConnectionSupervisorTests
{
    private sealed class ScriptedChannel : IRealtimeChannel
    {
        private readonly Queue<Exception?> _outcomes = new();
        public int ConnectCalls { get; private set; }
        public List<string> SentEvents { get; } = new();
        public string Name => "scripted";
        public RealtimeChannelState State { get; private set; } = RealtimeChannelState.Disconnected;
        public event EventHandler<RealtimeChannelStateChanged>? StateChanged;
        public event EventHandler<RealtimeEvent>? EventReceived;

        public void EnqueueOutcome(Exception? outcome) => _outcomes.Enqueue(outcome);

        public Task ConnectAsync(RealtimeConnectRequest request, CancellationToken cancellationToken = default)
        {
            ConnectCalls++;
            if (_outcomes.Count > 0)
            {
                var exception = _outcomes.Dequeue();
                if (exception is not null)
                {
                    State = RealtimeChannelState.Faulted;
                    StateChanged?.Invoke(this, new RealtimeChannelStateChanged(State, exception));
                    throw exception;
                }
            }

            State = RealtimeChannelState.Connected;
            StateChanged?.Invoke(this, new RealtimeChannelStateChanged(State));
            return Task.CompletedTask;
        }

        public Task DisconnectAsync(CancellationToken cancellationToken = default)
        {
            if (State != RealtimeChannelState.Disconnected)
            {
                State = RealtimeChannelState.Disconnected;
                StateChanged?.Invoke(this, new RealtimeChannelStateChanged(State));
            }

            return Task.CompletedTask;
        }

        public Task SendEventAsync(string eventName, JsonNode? payload = null, CancellationToken cancellationToken = default)
        {
            SentEvents.Add(eventName);
            return Task.CompletedTask;
        }

        public void Drop(Exception? error = null)
        {
            State = error is null ? RealtimeChannelState.Disconnected : RealtimeChannelState.Faulted;
            StateChanged?.Invoke(this, new RealtimeChannelStateChanged(State, error));
        }

        public void Emit(RealtimeEvent evt) => EventReceived?.Invoke(this, evt);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class NoopIssuer : ICloudDeviceTokenIssuer
    {
        public int Calls { get; private set; }
        public Task<CloudTokenIssueResult> IssueAsync(CloudCredentials deadCredentials, CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult(CloudTokenIssueResult.Failed(message: "测试不签发"));
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition, string what, int timeoutMs = 4000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("等待超时：" + what);
            }

            await Task.Delay(10);
        }
    }

    private static (ScriptedChannel Channel, CloudRealtimeSession Session, CloudConnectionSupervisor Supervisor) Create(
        CloudReconnectPolicy policy,
        Func<TimeSpan, CancellationToken, Task> delay,
        Func<DateTimeOffset> clock)
    {
        var channel = new ScriptedChannel();
        var endpoint = CloudRealtimeEndpoint.ForSocketIo("https://cloud.example.test", "client-1", "PC-01");
        var recovery = new CloudDeviceTokenRecovery(new CloudCredentials(null, "legacy-token", "client-1"), new NoopIssuer());
        var session = new CloudRealtimeSession(channel, endpoint, recovery);
        var supervisor = new CloudConnectionSupervisor(session, policy, delay, clock);
        return (channel, session, supervisor);
    }

    [Fact]
    public async Task Reconnects_with_backoff_and_resets_count_only_after_10s_connected()
    {
        var now = new DateTimeOffset(2026, 12, 20, 23, 30, 0, TimeSpan.Zero);
        var policy = new CloudReconnectPolicy(jitter: () => 0.0, clock: () => now);
        var delays = new List<TimeSpan>();
        var (channel, session, supervisor) = Create(policy, (d, _) => { delays.Add(d); return Task.CompletedTask; }, () => now);
        var decisions = new List<CloudReconnectDecision>();
        var lost = new List<Exception>();
        var stabilityResets = 0;
        supervisor.ReconnectScheduled += (_, d) => decisions.Add(d);
        supervisor.ConnectionLost += (_, e) => lost.Add(e);
        supervisor.StabilityReset += (_, _) => stabilityResets++;
        await using var _ = supervisor;
        using var cts = new CancellationTokenSource();
        var runTask = supervisor.RunAsync(cts.Token);

        await WaitUntilAsync(() => channel.ConnectCalls == 1 && session.State == RealtimeChannelState.Connected, "首次连接成功");
        Assert.Equal(0, policy.ReconnectCount);
        Assert.True(supervisor.IsRunning);

        now = now.AddSeconds(5); // 连接仅 5s（<10s）：稳定清零不触发
        channel.Drop(new RealtimeChannelException("网络断开", null));
        await WaitUntilAsync(() => delays.Count == 1, "第一次重连等待");
        Assert.Equal(TimeSpan.FromSeconds(2), delays[0]);
        await WaitUntilAsync(() => channel.ConnectCalls == 2 && session.State == RealtimeChannelState.Connected, "第二次连接成功");
        Assert.Equal(1, policy.ReconnectCount);
        Assert.Single(lost);
        Assert.Equal(0, stabilityResets);
        Assert.Equal("connection_lost", decisions[0].Reason);

        now = now.AddSeconds(10); // 第二次连接稳定满 10s
        channel.Drop();
        await WaitUntilAsync(() => delays.Count == 2, "稳定后断线的重连等待");
        Assert.Equal(TimeSpan.FromSeconds(2), delays[1]); // 稳定清零 → 退避回到 2s 起
        Assert.Equal(1, stabilityResets);
        await WaitUntilAsync(() => channel.ConnectCalls == 3 && session.State == RealtimeChannelState.Connected, "第三次连接成功");
        Assert.Equal(1, policy.ReconnectCount);

        now = now.AddSeconds(4); // 第三次连接不足 10s 又断 → 提交时不清零，沿用 count=1 → 4s
        channel.Drop();
        await WaitUntilAsync(() => delays.Count == 3, "连上即断的重连等待");
        Assert.Equal(TimeSpan.FromSeconds(4), delays[2]);
        Assert.Equal(1, stabilityResets);
        await WaitUntilAsync(() => channel.ConnectCalls == 4 && session.State == RealtimeChannelState.Connected, "第四次连接成功");
        Assert.Equal(2, policy.ReconnectCount); // 第三次断线后 count=2，第四次连接尚未稳定

        cts.Cancel();
        await runTask.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(RealtimeChannelState.Disconnected, channel.State);
        Assert.False(supervisor.IsRunning);
        Assert.Equal(4, channel.ConnectCalls);
    }

    [Fact]
    public async Task Non_auth_connect_failure_is_treated_as_normal_backoff_and_retries()
    {
        var policy = new CloudReconnectPolicy(jitter: () => 0.0);
        var delays = new List<TimeSpan>();
        var (channel, session, supervisor) = Create(policy, (d, _) => { delays.Add(d); return Task.CompletedTask; }, () => DateTimeOffset.UtcNow);
        channel.EnqueueOutcome(new RealtimeChannelException("WebSocket 握手失败：HTTP 503", 503));
        await using var _ = supervisor;
        using var cts = new CancellationTokenSource();
        var runTask = supervisor.RunAsync(cts.Token);

        await WaitUntilAsync(() => channel.ConnectCalls == 2 && session.State == RealtimeChannelState.Connected, "503 后重试成功");
        Assert.Equal(TimeSpan.FromSeconds(2), Assert.Single(delays));
        Assert.Equal(1, policy.ReconnectCount);
        Assert.Equal(0, policy.AuthFailCount);
        Assert.Contains("503", supervisor.LastError!.Message);

        cts.Cancel();
        await runTask.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.False(supervisor.IsRunning);
    }

    [Fact]
    public async Task Auth_fail_events_stop_after_configured_limit_and_record_auth_backoff()
    {
        var policy = new CloudReconnectPolicy(maxAuthFailRetries: 3, jitter: () => 0.0);
        var delays = new List<TimeSpan>();
        var (channel, session, supervisor) = Create(policy, (d, _) => { delays.Add(d); return Task.CompletedTask; }, () => DateTimeOffset.UtcNow);
        for (var i = 0; i < 3; i++)
        {
            channel.EnqueueOutcome(new RealtimeChannelException("云端认证失败：token 无效", 403, null, isAuthFailEvent: true));
        }

        var decisions = new List<CloudReconnectDecision>();
        supervisor.ReconnectScheduled += (_, d) => decisions.Add(d);
        await using var _ = supervisor;
        await supervisor.RunAsync().WaitAsync(TimeSpan.FromSeconds(3));

        Assert.Equal(3, channel.ConnectCalls);
        Assert.Equal(new[] { TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(20) }, delays.ToArray());
        Assert.Equal(3, decisions.Count);
        Assert.Equal("auth_fail", decisions[0].Reason);
        Assert.Equal("auth_fail", decisions[1].Reason);
        Assert.Equal("auth_fail_limit", decisions[2].Reason);
        Assert.Null(decisions[2].Delay);
        Assert.True(decisions[2].ShouldStop);
        Assert.Equal(3, policy.AuthFailCount);
        Assert.True(policy.AuthFailStopped);
        Assert.Equal(0, policy.ReconnectCount);
        Assert.True(supervisor.LastError is RealtimeChannelException { IsAuthFailEvent: true });
        Assert.False(supervisor.IsRunning);
        Assert.Equal(RealtimeChannelState.Disconnected, channel.State);
    }

    [Fact]
    public async Task Auth_fail_event_received_while_connected_is_counted_on_the_following_loss()
    {
        var policy = new CloudReconnectPolicy(jitter: () => 0.0);
        var delays = new List<TimeSpan>();
        var (channel, session, supervisor) = Create(policy, (d, _) => { delays.Add(d); return Task.CompletedTask; }, () => DateTimeOffset.UtcNow);
        await using var _ = supervisor;
        using var cts = new CancellationTokenSource();
        var runTask = supervisor.RunAsync(cts.Token);
        await WaitUntilAsync(() => channel.ConnectCalls == 1 && session.State == RealtimeChannelState.Connected, "首次连接成功");

        channel.Emit(new RealtimeEvent(CloudEventNames.AuthFail, new JsonObject { ["message"] = "token 无效" }));
        channel.Drop();
        await WaitUntilAsync(() => delays.Count == 1, "auth_fail 后重连等待");
        Assert.Equal(TimeSpan.FromSeconds(10), delays[0]);
        Assert.Equal(1, policy.AuthFailCount);
        await WaitUntilAsync(() => channel.ConnectCalls == 2 && session.State == RealtimeChannelState.Connected, "重连成功");

        cts.Cancel();
        await runTask.WaitAsync(TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task Start_and_StopAsync_cancel_a_pending_reconnect_delay_promptly_without_second_connection()
    {
        var policy = new CloudReconnectPolicy(jitter: () => 0.0);
        var delayEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task DelayAsync(TimeSpan d, CancellationToken ct)
        {
            delayEntered.TrySetResult(true);
            await Task.Delay(Timeout.Infinite, ct);
        }

        var (channel, session, supervisor) = Create(policy, DelayAsync, () => DateTimeOffset.UtcNow);
        await using var _ = supervisor;
        supervisor.Start();
        await WaitUntilAsync(() => channel.ConnectCalls == 1 && session.State == RealtimeChannelState.Connected, "后台首次连接成功");
        Assert.True(supervisor.IsRunning);

        channel.Drop();
        await delayEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await supervisor.StopAsync().WaitAsync(TimeSpan.FromSeconds(3));

        Assert.False(supervisor.IsRunning);
        Assert.Equal(RealtimeChannelState.Disconnected, channel.State);
        Assert.Equal(1, channel.ConnectCalls);
    }

    [Fact]
    public async Task RunAsync_rejects_concurrent_execution()
    {
        var policy = new CloudReconnectPolicy(jitter: () => 0.0);
        var (channel, session, supervisor) = Create(policy, (_, _) => Task.CompletedTask, () => DateTimeOffset.UtcNow);
        await using var _ = supervisor;
        using var cts = new CancellationTokenSource();
        var first = supervisor.RunAsync(cts.Token);
        await WaitUntilAsync(() => channel.ConnectCalls == 1 && session.State == RealtimeChannelState.Connected, "首次连接成功");
        await Assert.ThrowsAsync<InvalidOperationException>(() => supervisor.RunAsync(cts.Token));
        cts.Cancel();
        await first.WaitAsync(TimeSpan.FromSeconds(3));
    }
}
