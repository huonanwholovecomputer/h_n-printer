using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace Hn.Cloud.Tests;

/// <summary>Phase 4 原生 WebSocket 通道（Hn.Cloud.NativeWebSocketChannel）单测：握手头/心跳/事件/403 自愈/断线。</summary>
public class NativeWebSocketChannelTests
{
    private sealed class ScriptedWebSocket : IRealtimeWebSocket
    {
        public ConcurrentQueue<(Uri Endpoint, Dictionary<string, string> Headers, Dictionary<string, string> Query)> Connects { get; } = new();
        public ConcurrentQueue<string> Sent { get; } = new();
        public RealtimeChannelException? ConnectError { get; set; }
        private readonly Channel<string?> _incoming = Channel.CreateUnbounded<string?>();
        public bool Closed { get; private set; }
        public bool Disposed { get; private set; }

        public Task ConnectAsync(Uri endpoint, IReadOnlyDictionary<string, string> headers, IReadOnlyDictionary<string, string> query, CancellationToken cancellationToken = default)
        {
            Connects.Enqueue((endpoint, new Dictionary<string, string>(headers), new Dictionary<string, string>(query)));
            if (ConnectError is not null) throw ConnectError;
            return Task.CompletedTask;
        }

        public Task SendTextAsync(string text, CancellationToken cancellationToken = default)
        {
            Sent.Enqueue(text);
            return Task.CompletedTask;
        }

        public async Task<string?> ReceiveTextAsync(CancellationToken cancellationToken = default)
        {
            var item = await _incoming.Reader.ReadAsync(cancellationToken).ConfigureAwait(false);
            return item;
        }

        public void Push(string frame) => _incoming.Writer.TryWrite(frame);
        public void CloseFromServer() => _incoming.Writer.TryWrite(null);

        public Task CloseAsync(CancellationToken cancellationToken = default)
        {
            Closed = true;
            _incoming.Writer.TryWrite(null);
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class ScriptedIssuer : ICloudDeviceTokenIssuer
    {
        private readonly string? _token;
        public int Calls;
        public ScriptedIssuer(string? token) => _token = token;
        public Task<CloudTokenIssueResult> IssueAsync(CloudCredentials deadCredentials, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Calls);
            return Task.FromResult(_token is null ? CloudTokenIssueResult.Failed(500, "TEST-ISSUE-FAIL") : CloudTokenIssueResult.Succeeded(_token, new[] { "print", "admin" }));
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition, string what, int timeoutMs = 4000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("等待超时：" + what);
            await Task.Delay(15);
        }
    }

    private static RealtimeConnectRequest Request(string token = "TEST-DEVICE-TOKEN", string clientId = "dev-native-1") => new(
        new Uri("ws://127.0.0.1:9/ws/printer"),
        new Dictionary<string, string> { ["X-Printer-Token"] = token, ["X-Client-Id"] = clientId },
        new Dictionary<string, string>());

    [Fact]
    public async Task Native_channel_connects_with_headers_heartbeats_forwards_events_and_disconnects()
    {
        var transport = new ScriptedWebSocket();
        await using var channel = new NativeWebSocketChannel(() => transport) { HeartbeatInterval = TimeSpan.FromMilliseconds(60) };
        var states = new ConcurrentQueue<RealtimeChannelState>();
        var events = new ConcurrentQueue<RealtimeEvent>();
        channel.StateChanged += (_, e) => states.Enqueue(e.State);
        channel.EventReceived += (_, e) => events.Enqueue(e);

        // 未连接时发送必须明确报错
        await Assert.ThrowsAsync<InvalidOperationException>(() => channel.SendEventAsync("ping"));

        // token 绝不允许进 URL query
        var badRequest = new RealtimeConnectRequest(new Uri("ws://127.0.0.1:9/ws/printer"), new Dictionary<string, string>(),
            new Dictionary<string, string> { ["token"] = "TEST-TOKEN-IN-QUERY" });
        await Assert.ThrowsAsync<RealtimeChannelException>(() => channel.ConnectAsync(badRequest));
        Assert.Empty(transport.Connects);

        await channel.ConnectAsync(Request());
        Assert.Equal(RealtimeChannelState.Connected, channel.State);
        Assert.True(transport.Connects.TryDequeue(out var connect));
        Assert.Equal(new Uri("ws://127.0.0.1:9/ws/printer"), connect.Endpoint);
        Assert.Equal("TEST-DEVICE-TOKEN", connect.Headers["X-Printer-Token"]);
        Assert.Equal("dev-native-1", connect.Headers["X-Client-Id"]);
        Assert.False(connect.Query.ContainsKey("token"));
        Assert.Equal("native-websocket", channel.Name);
        Assert.Contains(RealtimeChannelState.Connecting, states);
        Assert.Contains(RealtimeChannelState.Connected, states);
        await Assert.ThrowsAsync<InvalidOperationException>(() => channel.ConnectAsync(Request()));

        // 服务端事件 → RealtimeEvent(Name=type, Payload=payload)
        transport.Push("{\"type\":\"print_task\",\"payload\":{\"order_id\":501,\"order_number\":\"TEST-501\",\"target_client_id\":\"dev-native-1\"}}");
        transport.Push("{\"type\":\"printer_state\",\"payload\":{\"online\":true}}");
        transport.Push("{\"type\":\"auth_fail\",\"payload\":{\"message\":\"token 无效\"}}");
        transport.Push("not-json-at-all");
        await WaitUntilAsync(() => events.Any(e => e.Name == "print_task") && events.Any(e => e.Name == "printer_state") && events.Any(e => e.Name == "auth_fail"), "转发三类服务端事件（并忽略坏帧）");
        var task = events.First(e => e.Name == "print_task");
        Assert.Equal(501, task.Payload!["order_id"]!.GetValue<int>());
        Assert.Equal("dev-native-1", task.Payload!["target_client_id"]!.GetValue<string>());
        Assert.Equal("token 无效", events.First(e => e.Name == "auth_fail").Payload!["message"]!.GetValue<string>());

        // 心跳：周期性发出 {type:"ping"}；收到 {type:"pong"} 更新 LastPongAt
        await WaitUntilAsync(() => transport.Sent.Any(s => JsonNode.Parse(s)?["type"]?.GetValue<string>() == "ping"), "客户端心跳 ping");
        Assert.NotNull(channel.LastHeartbeatSentAt);
        Assert.Null(channel.LastPongAt);
        transport.Push("{\"type\":\"pong\",\"ts\":123}");
        await WaitUntilAsync(() => channel.LastPongAt is not null, "收到 pong 更新 LastPongAt");
        Assert.Contains(events, e => e.Name == "pong");

        // 发送事件 → 对称 JSON {type, payload}
        await channel.SendEventAsync("print_success", new JsonObject { ["task_id"] = 501, ["copies"] = 2 });
        await WaitUntilAsync(() => transport.Sent.Any(s => s.Contains("\"print_success\"") && s.Contains("\"task_id\"")), "发送 print_success 帧");
        var sent = transport.Sent.First(s => s.Contains("\"print_success\""));
        var sentRoot = JsonNode.Parse(sent)!.AsObject();
        Assert.Equal("print_success", sentRoot["type"]!.GetValue<string>());
        Assert.Equal(501, sentRoot["payload"]!["task_id"]!.GetValue<int>());
        Assert.Equal(2, sentRoot["payload"]!["copies"]!.GetValue<int>());
        await channel.SendEventAsync("ack", null);
        await WaitUntilAsync(() => transport.Sent.Any(s => s == "{\"type\":\"ack\"}"), "payload 为空只发 type");

        // 服务端关闭 → Disconnected；可重新连接（新传输）后正常断开
        transport.CloseFromServer();
        await WaitUntilAsync(() => channel.State == RealtimeChannelState.Disconnected, "服务端关闭 → Disconnected");
        await channel.DisconnectAsync();
        var transport2 = new ScriptedWebSocket();
        await using var channel2 = new NativeWebSocketChannel(() => transport2) { HeartbeatInterval = TimeSpan.FromSeconds(30) };
        await channel2.ConnectAsync(Request("TEST-DEVICE-TOKEN-2", "dev-native-2"));
        Assert.Equal(RealtimeChannelState.Connected, channel2.State);
        await channel2.DisconnectAsync();
        Assert.Equal(RealtimeChannelState.Disconnected, channel2.State);
        Assert.True(transport2.Closed);
        await channel2.DisposeAsync();
        await channel2.DisposeAsync(); // 幂等
    }

    [Fact]
    public async Task Native_channel_403_heals_once_with_fresh_handshake_headers_via_realtime_session()
    {
        var first = new ScriptedWebSocket { ConnectError = new RealtimeChannelException("WebSocket 握手失败：403", 403) };
        var second = new ScriptedWebSocket();
        var queue = new Queue<ScriptedWebSocket>(new[] { first, second });
        await using var channel = new NativeWebSocketChannel(() => queue.Dequeue()) { HeartbeatInterval = TimeSpan.Zero };
        var issuer = new ScriptedIssuer("TEST-FRESH-DEVICE-TOKEN");
        CloudCredentials? persisted = null;
        var recovery = new CloudDeviceTokenRecovery(
            new CloudCredentials("TEST-DEAD-DEVICE-TOKEN", "TEST-LEGACY-ADMIN-TOKEN", "dev-heal-1"), issuer,
            (updated, _) => { persisted = updated; return Task.CompletedTask; });
        var endpoint = new CloudRealtimeEndpoint(new Uri("ws://127.0.0.1:9/ws/printer"), new Dictionary<string, string>());
        await using var session = new CloudRealtimeSession(channel, endpoint, recovery);
        await session.ConnectAsync();
        Assert.Equal(RealtimeChannelState.Connected, session.State);
        Assert.Equal(1, issuer.Calls);
        // 第一次握手用旧 token → 403 → 重签 → 第二次握手头必须已经换成新 token（旧 token 不在第二个请求里）
        Assert.Single(first.Connects);
        Assert.Equal("TEST-DEAD-DEVICE-TOKEN", first.Connects.First().Headers["X-Printer-Token"]);
        Assert.Single(second.Connects);
        Assert.Equal("TEST-FRESH-DEVICE-TOKEN", second.Connects.First().Headers["X-Printer-Token"]);
        Assert.Equal("dev-heal-1", second.Connects.First().Headers["X-Client-Id"]);
        Assert.DoesNotContain("TEST-DEAD-DEVICE-TOKEN", second.Connects.First().Headers.Values);
        Assert.False(second.Connects.First().Query.ContainsKey("token"));
        Assert.Equal("TEST-FRESH-DEVICE-TOKEN", persisted?.DeviceToken);
        Assert.Equal("TEST-FRESH-DEVICE-TOKEN", session.Credentials.DeviceToken);
        Assert.Equal("TEST-LEGACY-ADMIN-TOKEN", session.Credentials.LegacyToken);

        // 重签后仍 403：不再无限自签（只救一次），抛出 403
        var always403 = new Queue<ScriptedWebSocket>(new[]
        {
            new ScriptedWebSocket { ConnectError = new RealtimeChannelException("403", 403) },
            new ScriptedWebSocket { ConnectError = new RealtimeChannelException("403", 403) },
        });
        await using var channel2 = new NativeWebSocketChannel(() => always403.Dequeue()) { HeartbeatInterval = TimeSpan.Zero };
        var issuer2 = new ScriptedIssuer("TEST-STILL-REJECTED-TOKEN");
        var recovery2 = new CloudDeviceTokenRecovery(new CloudCredentials("TEST-DEAD-TOKEN", "TEST-LEGACY", "dev-heal-2"), issuer2);
        await using var session2 = new CloudRealtimeSession(channel2, endpoint, recovery2);
        var ex = await Assert.ThrowsAsync<RealtimeChannelException>(() => session2.ConnectAsync());
        Assert.Equal(403, ex.HttpStatusCode);
        Assert.Equal(1, issuer2.Calls);
        Assert.Equal(RealtimeChannelState.Faulted, session2.State);

        // 没有本机 DeviceToken（只有全局 legacy）：不硬签，直接失败
        var only403 = new Queue<ScriptedWebSocket>(new[] { new ScriptedWebSocket { ConnectError = new RealtimeChannelException("403", 403) } });
        await using var channel3 = new NativeWebSocketChannel(() => only403.Dequeue()) { HeartbeatInterval = TimeSpan.Zero };
        var issuer3 = new ScriptedIssuer("TEST-NEVER-ISSUED");
        var recovery3 = new CloudDeviceTokenRecovery(new CloudCredentials(null, "TEST-LEGACY", "dev-heal-3"), issuer3);
        await using var session3 = new CloudRealtimeSession(channel3, endpoint, recovery3);
        await Assert.ThrowsAsync<RealtimeChannelException>(() => session3.ConnectAsync());
        Assert.Equal(0, issuer3.Calls);
        Assert.Equal(RealtimeChannelState.Faulted, session3.State);
    }
}
