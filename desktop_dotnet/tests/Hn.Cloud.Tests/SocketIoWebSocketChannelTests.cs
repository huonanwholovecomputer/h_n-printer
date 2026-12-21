using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace Hn.Cloud.Tests;

public class SocketIoWebSocketChannelTests
{
    private sealed class ScriptedWebSocket : IRealtimeWebSocket
    {
        private readonly Channel<string> _inbound = Channel.CreateUnbounded<string>();
        public List<RealtimeConnectRequest> Connections { get; } = new();
        public List<string> Sent { get; } = new();
        public Exception? ConnectError { get; set; }
        public bool AutoAckNamespaceConnect { get; set; } = true;
        public Action<ScriptedWebSocket, string>? OnSend { get; set; }
        public bool Closed { get; private set; }
        public bool Disposed { get; private set; }

        public void Enqueue(string frame) => _inbound.Writer.TryWrite(frame);
        public void Complete() => _inbound.Writer.TryComplete();

        public Task ConnectAsync(Uri endpoint, IReadOnlyDictionary<string, string> headers, IReadOnlyDictionary<string, string> query, CancellationToken cancellationToken = default)
        {
            Connections.Add(new RealtimeConnectRequest(endpoint, new Dictionary<string, string>(headers), new Dictionary<string, string>(query)));
            if (ConnectError is not null)
            {
                throw ConnectError;
            }

            return Task.CompletedTask;
        }

        public Task SendTextAsync(string text, CancellationToken cancellationToken = default)
        {
            Sent.Add(text);
            if (text == "40" && AutoAckNamespaceConnect)
            {
                Enqueue("40{\"sid\":\"namespace-sid\"}");
            }

            OnSend?.Invoke(this, text);
            return Task.CompletedTask;
        }

        public async Task<string?> ReceiveTextAsync(CancellationToken cancellationToken = default)
        {
            try
            {
                if (await _inbound.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false)
                    && _inbound.Reader.TryRead(out var frame))
                {
                    return frame;
                }

                return null;
            }
            catch (ChannelClosedException)
            {
                return null;
            }
        }

        public Task CloseAsync(CancellationToken cancellationToken = default)
        {
            Closed = true;
            _inbound.Writer.TryComplete();
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            _inbound.Writer.TryComplete();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class StubIssuer : ICloudDeviceTokenIssuer
    {
        public int Calls { get; private set; }
        public string Token { get; set; } = "fresh-token";
        public Task<CloudTokenIssueResult> IssueAsync(CloudCredentials deadCredentials, CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult(CloudTokenIssueResult.Succeeded(Token));
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition, string what, int timeoutMs = 3000)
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

    private static CloudRealtimeEndpoint Endpoint() =>
        CloudRealtimeEndpoint.ForSocketIo("https://cloud.example.test", "client-1", "PC-01");

    [Fact]
    public async Task Connect_handshakes_with_header_auth_sends_40_answers_engine_ping_and_forwards_events()
    {
        var transport = new ScriptedWebSocket();
        transport.Enqueue("0{\"sid\":\"eio-1\",\"pingInterval\":25000,\"pingTimeout\":20000}");
        var channel = new SocketIoWebSocketChannel(() => transport) { HeartbeatInterval = TimeSpan.Zero };
        var received = new List<RealtimeEvent>();
        channel.EventReceived += (_, e) => received.Add(e);
        await using (channel)
        {
            var credentials = new CloudCredentials("dev-token-abc", "legacy", "client-1");
            await channel.ConnectAsync(new RealtimeConnectRequest(Endpoint().Endpoint, credentials.BuildHeaders(), Endpoint().Query));

            Assert.Equal(RealtimeChannelState.Connected, channel.State);
            var connection = Assert.Single(transport.Connections);
            Assert.Equal("dev-token-abc", connection.Headers[CloudCredentials.PrinterTokenHeader]);
            Assert.Equal("client-1", connection.Headers[CloudCredentials.ClientIdHeader]);
            Assert.Equal("client-1", connection.Query["client_id"]);
            Assert.Equal("/socket.io/", connection.Endpoint.AbsolutePath);
            Assert.Contains("EIO=4", connection.Endpoint.Query);
            Assert.DoesNotContain("token", string.Join("&", connection.Query.Select(p => p.Key + "=" + p.Value)), StringComparison.OrdinalIgnoreCase);
            Assert.Contains("40", transport.Sent);

            transport.Enqueue("2");
            await WaitUntilAsync(() => transport.Sent.Contains("3"), "Engine.IO ping 应回 pong 3");

            transport.Enqueue("42[\"print_task\",{\"task_id\":7,\"file_name\":\"test.pdf\"}]");
            await WaitUntilAsync(() => received.Any(e => e.Name == "print_task"), "应转发 print_task 事件");
            var task = received.First(e => e.Name == "print_task");
            Assert.Equal(7, task.Payload!["task_id"]!.GetValue<int>());

            await channel.SendEventAsync(CloudEventNames.PrintSuccess, new JsonObject { ["task_id"] = 7, ["source"] = "cloud" });
            var sentEvent = transport.Sent.Last(f => f.StartsWith("42[\"print_success\"", StringComparison.Ordinal));
            var parsed = SocketIoCodec.Parse(sentEvent);
            Assert.Equal("print_success", parsed.EventName);
            Assert.Equal("cloud", parsed.Payload!["source"]!.GetValue<string>());

            await channel.DisconnectAsync();
            Assert.Equal(RealtimeChannelState.Disconnected, channel.State);
            Assert.True(transport.Closed);
        }

        Assert.True(transport.Disposed);
    }

    [Fact]
    public async Task Auth_fail_event_and_auth_connect_error_map_to_403_and_dispose_transport()
    {
        var authFailTransport = new ScriptedWebSocket();
        authFailTransport.Enqueue("0{\"sid\":\"eio-1\"}");
        authFailTransport.AutoAckNamespaceConnect = false;
        authFailTransport.OnSend = (s, text) =>
        {
            if (text == "40")
            {
                s.Enqueue("42[\"auth_fail\",{\"message\":\"token 无效\"}]");
            }
        };
        var authFailChannel = new SocketIoWebSocketChannel(() => authFailTransport) { HeartbeatInterval = TimeSpan.Zero };
        var ex = await Assert.ThrowsAsync<RealtimeChannelException>(() =>
            authFailChannel.ConnectAsync(new RealtimeConnectRequest(Endpoint().Endpoint, new Dictionary<string, string>(), Endpoint().Query)));
        Assert.Equal(403, ex.HttpStatusCode);
        Assert.True(ex.IsAuthReject);
        Assert.Equal(RealtimeChannelState.Faulted, authFailChannel.State);
        Assert.True(authFailTransport.Disposed);
        await authFailChannel.DisposeAsync();

        var tokenErrorTransport = new ScriptedWebSocket();
        tokenErrorTransport.Enqueue("0{\"sid\":\"eio-1\"}");
        tokenErrorTransport.AutoAckNamespaceConnect = false;
        tokenErrorTransport.OnSend = (s, text) =>
        {
            if (text == "40")
            {
                s.Enqueue("44{\"message\":\"token 无效\"}");
            }
        };
        await using (var channel = new SocketIoWebSocketChannel(() => tokenErrorTransport) { HeartbeatInterval = TimeSpan.Zero })
        {
            var tokenEx = await Assert.ThrowsAsync<RealtimeChannelException>(() =>
                channel.ConnectAsync(new RealtimeConnectRequest(Endpoint().Endpoint, new Dictionary<string, string>(), Endpoint().Query)));
            Assert.Equal(403, tokenEx.HttpStatusCode);
            Assert.Equal(RealtimeChannelState.Faulted, channel.State);
        }

        var clientIdErrorTransport = new ScriptedWebSocket();
        clientIdErrorTransport.Enqueue("0{\"sid\":\"eio-1\"}");
        clientIdErrorTransport.AutoAckNamespaceConnect = false;
        clientIdErrorTransport.OnSend = (s, text) =>
        {
            if (text == "40")
            {
                s.Enqueue("44{\"message\":\"client_id 无效\"}");
            }
        };
        await using (var channel = new SocketIoWebSocketChannel(() => clientIdErrorTransport) { HeartbeatInterval = TimeSpan.Zero })
        {
            var otherEx = await Assert.ThrowsAsync<RealtimeChannelException>(() =>
                channel.ConnectAsync(new RealtimeConnectRequest(Endpoint().Endpoint, new Dictionary<string, string>(), Endpoint().Query)));
            Assert.Null(otherEx.HttpStatusCode);
            Assert.False(otherEx.IsAuthReject);
        }
    }

    [Fact]
    public async Task Session_heals_handshake_403_and_retries_with_fresh_header_token()
    {
        var first = new ScriptedWebSocket { ConnectError = new RealtimeChannelException("handshake 403", 403) };
        var second = new ScriptedWebSocket();
        second.Enqueue("0{\"sid\":\"eio-2\"}");
        var transports = new Queue<ScriptedWebSocket>(new[] { first, second });
        var channel = new SocketIoWebSocketChannel(() => transports.Dequeue()) { HeartbeatInterval = TimeSpan.Zero };
        var issuer = new StubIssuer();
        var recovery = new CloudDeviceTokenRecovery(new CloudCredentials("dead-token", "legacy-token", "client-1"), issuer);
        await using var session = new CloudRealtimeSession(channel, Endpoint(), recovery);

        await session.ConnectAsync();

        Assert.Equal(RealtimeChannelState.Connected, session.State);
        Assert.Equal("dead-token", first.Connections.Single().Headers[CloudCredentials.PrinterTokenHeader]);
        Assert.Equal("fresh-token", second.Connections.Single().Headers[CloudCredentials.PrinterTokenHeader]);
        Assert.Equal("client-1", second.Connections.Single().Headers[CloudCredentials.ClientIdHeader]);
        Assert.Equal(1, issuer.Calls);
        await session.DisconnectAsync();
    }

    [Fact]
    public async Task Rejects_token_in_query_sends_heartbeat_and_tracks_pong_without_real_network()
    {
        var factoryCalls = 0;
        await using var channel = new SocketIoWebSocketChannel(() =>
        {
            factoryCalls++;
            return new ScriptedWebSocket();
        }) { HeartbeatInterval = TimeSpan.FromMilliseconds(30) };

        var badQuery = new Dictionary<string, string> { ["EIO"] = "4", ["transport"] = "websocket", ["token"] = "leaked" };
        await Assert.ThrowsAsync<RealtimeChannelException>(() =>
            channel.ConnectAsync(new RealtimeConnectRequest(Endpoint().Endpoint, new Dictionary<string, string>(), badQuery)));
        Assert.Equal(0, factoryCalls);

        await Assert.ThrowsAsync<InvalidOperationException>(() => channel.SendEventAsync("ping"));

        var transport = new ScriptedWebSocket();
        transport.Enqueue("0{\"sid\":\"eio-hb\"}");
        transport.OnSend = (s, text) =>
        {
            if (text == "42[\"ping\"]")
            {
                s.Enqueue("42[\"pong\"]");
            }
        };
        var goodChannel = new SocketIoWebSocketChannel(() => transport)
        {
            HeartbeatInterval = TimeSpan.FromMilliseconds(30),
            HandshakeTimeout = TimeSpan.FromSeconds(2),
        };
        await using (goodChannel)
        {
            var endpoint = Endpoint();
            await goodChannel.ConnectAsync(new RealtimeConnectRequest(endpoint.Endpoint, new Dictionary<string, string>(), endpoint.Query));
            await WaitUntilAsync(() => transport.Sent.Any(f => f == "42[\"ping\"]"), "应按 HeartbeatInterval 发业务 ping 事件");
            await WaitUntilAsync(() => goodChannel.LastPongAt is not null, "应记录收到业务 pong 事件的时间");
            Assert.NotNull(goodChannel.LastHeartbeatSentAt);
            await goodChannel.DisconnectAsync();
            Assert.Equal(RealtimeChannelState.Disconnected, goodChannel.State);
        }
    }

    [Fact]
    public void BuildUri_appends_escaped_query_without_duplicate_delimiters()
    {
        var endpoint = new Uri("https://cloud.example.test/socket.io/?EIO=4&transport=websocket");
        var uri = ClientWebSocketTransport.BuildUri(endpoint, new Dictionary<string, string>
        {
            ["client_id"] = "client one",
            ["device_name"] = "PC 01",
        });
        Assert.Equal("https://cloud.example.test/socket.io/?EIO=4&transport=websocket&client_id=client%20one&device_name=PC%2001", uri.AbsoluteUri);
        Assert.DoesNotContain("token", uri.Query, StringComparison.OrdinalIgnoreCase);

        var deduped = ClientWebSocketTransport.BuildUri(
            new Uri("https://cloud.example.test/socket.io/?EIO=4&transport=websocket&client_id=old"),
            new Dictionary<string, string> { ["client_id"] = "new", ["EIO"] = "4", ["transport"] = "websocket" });
        Assert.Equal("https://cloud.example.test/socket.io/?EIO=4&transport=websocket&client_id=new", deduped.AbsoluteUri);
    }

    [Fact]
    public void ToWebSocketUri_converts_http_and_https_api_schemes_for_ClientWebSocket()
    {
        Assert.Equal("ws://cloud.example.test:1234/socket.io/", ClientWebSocketTransport.ToWebSocketUri(new Uri("http://cloud.example.test:1234/socket.io/")).ToString());
        Assert.Equal("wss://cloud.example.test/socket.io/", ClientWebSocketTransport.ToWebSocketUri(new Uri("https://cloud.example.test/socket.io/")).ToString());
        var already = new Uri("wss://cloud.example.test/socket.io/");
        Assert.Same(already, ClientWebSocketTransport.ToWebSocketUri(already));
        Assert.Throws<InvalidOperationException>(() => ClientWebSocketTransport.ToWebSocketUri(new Uri("ftp://cloud.example.test/")));
    }
}
