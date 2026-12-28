using System.Text.Json.Nodes;

namespace Hn.Cloud.Tests;

public class CloudRealtimeTests
{
    private sealed class FakeIssuer : ICloudDeviceTokenIssuer
    {
        public List<CloudCredentials> Calls { get; } = new();
        public Queue<CloudTokenIssueResult> Results { get; } = new();
        public Func<CloudCredentials, int, CloudTokenIssueResult>? Handler { get; set; }
        public bool Throw { get; set; }

        public Task<CloudTokenIssueResult> IssueAsync(CloudCredentials deadCredentials, CancellationToken cancellationToken = default)
        {
            Calls.Add(deadCredentials);
            if (Throw)
            {
                throw new InvalidOperationException("issuer down");
            }

            if (Handler is not null)
            {
                return Task.FromResult(Handler(deadCredentials, Calls.Count));
            }

            return Task.FromResult(Results.Count > 0 ? Results.Dequeue() : CloudTokenIssueResult.Succeeded("fresh-token"));
        }
    }

    private sealed class FakeChannel : IRealtimeChannel
    {
        public string Name => "fake-realtime";
        public RealtimeChannelState State { get; private set; } = RealtimeChannelState.Disconnected;
        public List<RealtimeConnectRequest> Requests { get; } = new();
        public Queue<Exception?> ConnectOutcomes { get; } = new();
        public List<(string Name, JsonNode? Payload)> Sent { get; } = new();
        public bool Disposed { get; private set; }

        public event EventHandler<RealtimeChannelStateChanged>? StateChanged;
        public event EventHandler<RealtimeEvent>? EventReceived;

        public Task ConnectAsync(RealtimeConnectRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            State = RealtimeChannelState.Connecting;
            StateChanged?.Invoke(this, new RealtimeChannelStateChanged(State));
            if (ConnectOutcomes.Count > 0)
            {
                var exception = ConnectOutcomes.Dequeue();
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
            State = RealtimeChannelState.Disconnected;
            StateChanged?.Invoke(this, new RealtimeChannelStateChanged(State));
            return Task.CompletedTask;
        }

        public Task SendEventAsync(string eventName, JsonNode? payload = null, CancellationToken cancellationToken = default)
        {
            Sent.Add((eventName, payload?.DeepClone()));
            return Task.CompletedTask;
        }

        public void RaiseEvent(string name, JsonNode? payload = null) => EventReceived?.Invoke(this, new RealtimeEvent(name, payload));

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }

    private static CloudRealtimeEndpoint Endpoint() =>
        CloudRealtimeEndpoint.ForSocketIo("https://cloud.example.test", "client-1", "PC-01");

    [Fact]
    public void Credentials_headers_priority_redaction_and_endpoint_never_contains_token()
    {
        var creds = new CloudCredentials("device-secret-123", "legacy-secret-456", "client-1");
        Assert.Equal("device-secret-123", creds.AuthToken);
        var headers = creds.BuildHeaders();
        Assert.Equal("device-secret-123", headers[CloudCredentials.PrinterTokenHeader]);
        Assert.Equal("client-1", headers[CloudCredentials.ClientIdHeader]);

        var legacy = creds.WithoutDeviceToken();
        Assert.Equal("legacy-secret-456", legacy.AuthToken);
        Assert.Equal("legacy-secret-456", legacy.BuildHeaders()[CloudCredentials.PrinterTokenHeader]);

        var text = creds.ToString();
        Assert.DoesNotContain("device-secret-123", text);
        Assert.DoesNotContain("legacy-secret-456", text);

        var endpoint = Endpoint();
        Assert.Equal("https", endpoint.Endpoint.Scheme);
        Assert.Equal("/socket.io/", endpoint.Endpoint.AbsolutePath);
        Assert.Contains("EIO=4", endpoint.Endpoint.Query);
        Assert.Contains("transport=websocket", endpoint.Endpoint.Query);
        Assert.DoesNotContain("secret", endpoint.Endpoint.Query, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("client-1", endpoint.Query["client_id"]);
        Assert.Equal("PC-01", endpoint.Query["device_name"]);
        Assert.Equal("2", endpoint.Query["log_proto"]);
        Assert.Equal("1", endpoint.Query["sched_proto"]);
        Assert.DoesNotContain("token", string.Join("&", endpoint.Query.Select(p => p.Key + "=" + p.Value)), StringComparison.OrdinalIgnoreCase);
        Assert.Throws<ArgumentException>(() => CloudRealtimeEndpoint.ForSocketIo("ftp://cloud.example.test", "client-1"));
        Assert.Throws<ArgumentException>(() => CloudRealtimeEndpoint.ForSocketIo("https://cloud.example.test", ""));
        Assert.Throws<ArgumentException>(() => CloudRealtimeEndpoint.ForSocketIo("https://cloud.example.test", new string('a', 65)));

        // cloud_ws_url 为 ws:// / wss:// 时（与 Python 版 print_config.json 同口径）必须正常构建端点
        var wssSio = CloudRealtimeEndpoint.ForSocketIo("wss://cloud.example.test", "client-1", "PC-01");
        Assert.Equal("wss", wssSio.Endpoint.Scheme);
        Assert.Equal("/socket.io/", wssSio.Endpoint.AbsolutePath);

        var wsNative = CloudRealtimeEndpoint.ForNative("ws://cloud.example.test:8080", "client-1");
        Assert.Equal("ws", wsNative.Endpoint.Scheme);
        Assert.Equal(8080, wsNative.Endpoint.Port);
        Assert.Equal("/ws/printer", wsNative.Endpoint.AbsolutePath);

        var wssNative = CloudRealtimeEndpoint.ForNative("wss://cloud.example.test", "client-1");
        Assert.Equal("wss", wssNative.Endpoint.Scheme);
        Assert.True(wssNative.Endpoint.IsDefaultPort);
        Assert.Equal("/ws/printer", wssNative.Endpoint.AbsolutePath);
    }

    [Fact]
    public async Task Recovery_only_401_403_once_per_disconnect_until_connected_and_requires_device_token()
    {
        var issuer = new FakeIssuer();
        issuer.Handler = (_, n) => CloudTokenIssueResult.Succeeded("new-dev-" + n, new[] { "print" });
        CloudCredentials? persisted = null;
        var recovery = new CloudDeviceTokenRecovery(
            new CloudCredentials("old-dev", "legacy", "client-1"),
            issuer,
            (creds, _) => { persisted = creds; return Task.CompletedTask; });

        Assert.False(await recovery.RecoverAsync(500));
        Assert.False(await recovery.RecoverAsync(0));
        Assert.Empty(issuer.Calls);
        Assert.Equal("old-dev", recovery.BuildHeaders()[CloudCredentials.PrinterTokenHeader]);

        Assert.True(await recovery.RecoverAsync(403));
        Assert.Single(issuer.Calls);
        Assert.Equal("old-dev", issuer.Calls[0].DeviceToken);
        Assert.Equal("legacy", issuer.Calls[0].LegacyToken);
        Assert.Equal("new-dev-1", recovery.Credentials.DeviceToken);
        Assert.Equal("new-dev-1", recovery.BuildHeaders()[CloudCredentials.PrinterTokenHeader]);
        Assert.Equal("new-dev-1", persisted?.DeviceToken);
        Assert.True(recovery.HealDone);

        Assert.False(await recovery.RecoverAsync(401));
        Assert.Single(issuer.Calls);

        recovery.OnConnected();
        Assert.False(recovery.HealDone);
        Assert.True(await recovery.RecoverAsync(401));
        Assert.Equal(2, issuer.Calls.Count);
        Assert.Equal("new-dev-2", recovery.Credentials.DeviceToken);
        Assert.Equal("new-dev-2", persisted?.DeviceToken);

        var noLocalIssuer = new FakeIssuer();
        var legacyOnly = new CloudDeviceTokenRecovery(new CloudCredentials(null, "legacy", "c"), noLocalIssuer);
        Assert.False(await legacyOnly.RecoverAsync(403));
        Assert.Empty(noLocalIssuer.Calls);
        Assert.True(legacyOnly.HealDone);
        legacyOnly.OnConnected();
        Assert.False(await legacyOnly.RecoverAsync(401));
        Assert.Empty(noLocalIssuer.Calls);
    }

    [Fact]
    public async Task Recovery_clears_dead_device_token_falls_back_to_legacy_and_is_silent_on_issuer_failure()
    {
        var failingIssuer = new FakeIssuer { Throw = true };
        var recovery = new CloudDeviceTokenRecovery(new CloudCredentials("dead-dev", "legacy", "c"), failingIssuer);
        Assert.False(await recovery.RecoverAsync(403));
        Assert.Null(recovery.Credentials.DeviceToken);
        Assert.Equal("legacy", recovery.Credentials.AuthToken);
        Assert.Equal("legacy", recovery.BuildHeaders()[CloudCredentials.PrinterTokenHeader]);
        Assert.Single(failingIssuer.Calls);
        Assert.False(await recovery.RecoverAsync(403));
        Assert.Single(failingIssuer.Calls);

        var declinedIssuer = new FakeIssuer();
        declinedIssuer.Results.Enqueue(CloudTokenIssueResult.Failed(500, "server error"));
        var declined = new CloudDeviceTokenRecovery(new CloudCredentials("dead-dev", "legacy", "c"), declinedIssuer);
        Assert.False(await declined.RecoverAsync(401));
        Assert.Null(declined.Credentials.DeviceToken);
        Assert.Equal("legacy", declined.Credentials.AuthToken);
    }

    [Fact]
    public async Task Session_retries_once_with_fresh_headers_after_auth_reject_and_resets_after_connect()
    {
        var channel = new FakeChannel();
        channel.ConnectOutcomes.Enqueue(new RealtimeChannelException("403 handshake", 403));
        channel.ConnectOutcomes.Enqueue(null); // after heal: success

        var issuer = new FakeIssuer
        {
            Handler = (_, n) => CloudTokenIssueResult.Succeeded("fresh-" + n, new[] { "print", "admin" }),
        };
        CloudCredentials? persisted = null;
        var recovery = new CloudDeviceTokenRecovery(
            new CloudCredentials("dead-token", "legacy-token", "client-1"),
            issuer,
            (c, _) => { persisted = c; return Task.CompletedTask; });
        await using var session = new CloudRealtimeSession(channel, Endpoint(), recovery);
        var states = new List<RealtimeChannelState>();
        session.StateChanged += (_, e) => states.Add(e.State);

        await session.ConnectAsync();

        Assert.Equal(2, channel.Requests.Count);
        Assert.Equal("dead-token", channel.Requests[0].Headers[CloudCredentials.PrinterTokenHeader]);
        Assert.Equal("fresh-1", channel.Requests[1].Headers[CloudCredentials.PrinterTokenHeader]);
        Assert.Equal("client-1", channel.Requests[1].Headers[CloudCredentials.ClientIdHeader]);
        Assert.Equal("client-1", channel.Requests[1].Query["client_id"]);
        Assert.Single(issuer.Calls);
        Assert.Equal("fresh-1", persisted?.DeviceToken);
        Assert.Equal(RealtimeChannelState.Connected, session.State);
        Assert.Contains(RealtimeChannelState.Reconnecting, states);
        Assert.Contains(RealtimeChannelState.Connected, states);
        Assert.False(recovery.HealDone);

        // 断线后再遇 403：新的一轮可以再救一次
        await session.DisconnectAsync();
        channel.ConnectOutcomes.Enqueue(new RealtimeChannelException("401 again", 401));
        channel.ConnectOutcomes.Enqueue(null);
        await session.ConnectAsync();
        Assert.Equal(4, channel.Requests.Count);
        Assert.Equal("fresh-1", channel.Requests[2].Headers[CloudCredentials.PrinterTokenHeader]);
        Assert.Equal("fresh-2", channel.Requests[3].Headers[CloudCredentials.PrinterTokenHeader]);
        Assert.Equal(2, issuer.Calls.Count);
        Assert.Equal("fresh-2", session.Credentials.DeviceToken);
    }

    [Fact]
    public async Task Session_does_not_heal_on_non_auth_error_or_without_local_token_and_does_not_loop_after_failed_retry()
    {
        var serverErrorChannel = new FakeChannel();
        serverErrorChannel.ConnectOutcomes.Enqueue(new RealtimeChannelException("502", 502));
        var issuer = new FakeIssuer();
        await using (var session = new CloudRealtimeSession(
                         serverErrorChannel,
                         Endpoint(),
                         new CloudDeviceTokenRecovery(new CloudCredentials("dev", "legacy", "c"), issuer)))
        {
            await Assert.ThrowsAsync<RealtimeChannelException>(() => session.ConnectAsync());
            Assert.Single(serverErrorChannel.Requests);
            Assert.Empty(issuer.Calls);
            Assert.Equal(RealtimeChannelState.Faulted, session.State);
        }

        var legacyChannel = new FakeChannel();
        legacyChannel.ConnectOutcomes.Enqueue(new RealtimeChannelException("403", 403));
        var legacyIssuer = new FakeIssuer();
        await using (var session = new CloudRealtimeSession(
                         legacyChannel,
                         Endpoint(),
                         new CloudDeviceTokenRecovery(new CloudCredentials(null, "legacy", "c"), legacyIssuer)))
        {
            await Assert.ThrowsAsync<RealtimeChannelException>(() => session.ConnectAsync());
            Assert.Single(legacyChannel.Requests);
            Assert.Empty(legacyIssuer.Calls);
            Assert.Equal(RealtimeChannelState.Faulted, session.State);
        }

        var persistent403 = new FakeChannel();
        persistent403.ConnectOutcomes.Enqueue(new RealtimeChannelException("403 first", 403));
        persistent403.ConnectOutcomes.Enqueue(new RealtimeChannelException("403 second", 403));
        var onceIssuer = new FakeIssuer();
        await using (var session = new CloudRealtimeSession(
                         persistent403,
                         Endpoint(),
                         new CloudDeviceTokenRecovery(new CloudCredentials("dead", "legacy", "c"), onceIssuer)))
        {
            await Assert.ThrowsAsync<RealtimeChannelException>(() => session.ConnectAsync());
            Assert.Equal(2, persistent403.Requests.Count);
            Assert.Single(onceIssuer.Calls);
            Assert.Equal("fresh-token", persistent403.Requests[1].Headers[CloudCredentials.PrinterTokenHeader]);
            Assert.Equal(RealtimeChannelState.Faulted, session.State);
        }
    }

    [Fact]
    public async Task Session_forwards_events_and_sent_events_and_disposes_channel()
    {
        var channel = new FakeChannel();
        var issuer = new FakeIssuer();
        var session = new CloudRealtimeSession(
            channel,
            Endpoint(),
            new CloudDeviceTokenRecovery(new CloudCredentials("dev", "legacy", "c"), issuer));
        var received = new List<RealtimeEvent>();
        session.EventReceived += (_, e) => received.Add(e);
        await session.ConnectAsync();

        channel.RaiseEvent(CloudEventNames.PrintTask, new JsonObject { ["task_id"] = 7 });
        Assert.Single(received);
        Assert.Equal("print_task", received[0].Name);
        Assert.Equal(7, received[0].Payload!["task_id"]!.GetValue<int>());

        await session.SendEventAsync(CloudEventNames.Ping);
        await session.SendEventAsync(CloudEventNames.PrintSuccess, new JsonObject { ["task_id"] = 7, ["source"] = "cloud" });
        Assert.Equal(2, channel.Sent.Count);
        Assert.Equal("ping", channel.Sent[0].Name);
        Assert.Null(channel.Sent[0].Payload);
        Assert.Equal("cloud", channel.Sent[1].Payload!["source"]!.GetValue<string>());

        await session.DisposeAsync();
        Assert.True(channel.Disposed);
        channel.RaiseEvent("after-dispose");
        Assert.Single(received);
    }

    [Fact]
    public void SocketIoCodec_encodes_events_and_parses_engine_socket_packets()
    {
        Assert.Equal("42[\"ping\"]", SocketIoCodec.EncodeEvent("ping"));
        var encoded = SocketIoCodec.EncodeEvent("print_success", new JsonObject { ["task_id"] = 7, ["source"] = "cloud" });
        Assert.StartsWith("42[", encoded);
        var roundtrip = SocketIoCodec.Parse(encoded);
        Assert.True(roundtrip.IsEvent);
        Assert.Equal("print_success", roundtrip.EventName);
        Assert.Equal("cloud", roundtrip.Payload!["source"]!.GetValue<string>());

        var open = SocketIoCodec.Parse("0{\"sid\":\"abc\",\"upgrades\":[],\"pingInterval\":25000,\"pingTimeout\":20000}");
        Assert.Equal(EngineIoPacketType.Open, open.EngineType);
        Assert.Equal("abc", open.ConnectSid);
        Assert.Equal(EngineIoPacketType.Ping, SocketIoCodec.Parse("2").EngineType);
        Assert.Equal(EngineIoPacketType.Pong, SocketIoCodec.Parse("3").EngineType);
        Assert.Equal("3", SocketIoCodec.PongFrame);

        var connect = SocketIoCodec.Parse("40{\"sid\":\"namespace-sid\"}");
        Assert.True(connect.IsConnect);
        Assert.Equal("namespace-sid", connect.ConnectSid);

        var task = SocketIoCodec.Parse("42[\"print_task\",{\"task_id\":7,\"file_name\":\"test.pdf\"}]");
        Assert.True(task.IsEvent);
        Assert.Equal("print_task", task.EventName);
        Assert.Equal(7, task.Payload!["task_id"]!.GetValue<int>());

        var pong = SocketIoCodec.Parse("42[\"pong\"]");
        Assert.True(pong.IsEvent);
        Assert.Equal("pong", pong.EventName);
        Assert.Null(pong.Payload);

        var connectError = SocketIoCodec.Parse("44{\"message\":\"token 无效\"}");
        Assert.Equal(EngineIoPacketType.Message, connectError.EngineType);
        Assert.Equal(4, connectError.SocketIoType);
        Assert.Equal("token 无效", connectError.ErrorMessage);

        foreach (var bad in new[] { "", "42notjson", "42[123]", "42[]", "9bad", null })
        {
            var parsed = SocketIoCodec.Parse(bad);
            Assert.False(parsed.IsEvent);
            Assert.False(parsed.IsConnect);
        }
    }
}
