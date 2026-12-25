using System.Text.Json.Nodes;

namespace Hn.Cloud.Tests;

public class AutoRealtimeChannelTests
{
    private sealed class FakeChannel : IRealtimeChannel
    {
        private readonly int? _failStatus;
        public FakeChannel(string name, int? failStatus = null)
        {
            Name = name;
            _failStatus = failStatus;
        }

        public string Name { get; }
        public RealtimeChannelState State { get; private set; } = RealtimeChannelState.Disconnected;
        public int ConnectCalls { get; private set; }
        public Uri? LastEndpoint { get; private set; }
        public IReadOnlyDictionary<string, string>? LastQuery { get; private set; }
        public List<string> Sent { get; } = new();
        public event EventHandler<RealtimeChannelStateChanged>? StateChanged;
        public event EventHandler<RealtimeEvent>? EventReceived;

        public Task ConnectAsync(RealtimeConnectRequest request, CancellationToken cancellationToken = default)
        {
            ConnectCalls++;
            LastEndpoint = request.Endpoint;
            LastQuery = request.Query;
            State = RealtimeChannelState.Connecting;
            StateChanged?.Invoke(this, new RealtimeChannelStateChanged(State));
            if (_failStatus is { } status)
            {
                State = RealtimeChannelState.Faulted;
                StateChanged?.Invoke(this, new RealtimeChannelStateChanged(State));
                throw new RealtimeChannelException("TEST connect failed " + status, status);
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
            Sent.Add(eventName);
            return Task.CompletedTask;
        }

        public void Emit(string name, JsonNode? payload = null) => EventReceived?.Invoke(this, new RealtimeEvent(name, payload));
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static RealtimeConnectRequest SocketRequest() => new(
        new Uri("http://cloud.example.test/socket.io/?EIO=4&transport=websocket"),
        new Dictionary<string, string> { ["X-Printer-Token"] = "TEST-TOKEN", ["X-Client-Id"] = "TEST-CLIENT" },
        new Dictionary<string, string> { ["EIO"] = "4", ["transport"] = "websocket", ["client_id"] = "TEST-CLIENT" });

    [Fact]
    public async Task Native_404_falls_back_to_socketio_and_remembers_socketio_for_reconnect()
    {
        var nativeChannels = new List<FakeChannel>();
        var socketChannels = new List<FakeChannel>();
        var states = new List<RealtimeChannelState>();
        await using var auto = new AutoRealtimeChannel(
            () => { var c = new FakeChannel("socket.io"); socketChannels.Add(c); return c; },
            () => { var c = new FakeChannel("native-websocket", failStatus: 404); nativeChannels.Add(c); return c; });
        auto.StateChanged += (_, e) => states.Add(e.State);

        await auto.ConnectAsync(SocketRequest());
        Assert.Equal("socket.io", auto.Name);
        Assert.Equal(RealtimeChannelState.Connected, auto.State);
        Assert.Single(nativeChannels);
        Assert.Single(socketChannels);
        Assert.Equal("/ws/printer", nativeChannels[0].LastEndpoint!.AbsolutePath);
        Assert.Equal("ws", nativeChannels[0].LastEndpoint!.Scheme);
        Assert.NotNull(nativeChannels[0].LastQuery);
        Assert.Empty(nativeChannels[0].LastQuery!);
        Assert.Equal("/socket.io/", socketChannels[0].LastEndpoint!.AbsolutePath);
        // 原生探测失败的 Faulted 不应泄露给上层；对外只看到 Connecting→Connected。
        Assert.Equal(new[] { RealtimeChannelState.Connecting, RealtimeChannelState.Connected }, states);

        await auto.DisconnectAsync();
        await auto.ConnectAsync(SocketRequest());
        Assert.Single(nativeChannels); // 已记住 socketio，重连不再先撞原生 404
        Assert.Equal(2, socketChannels.Count);
        Assert.All(socketChannels, channel => Assert.Equal(1, channel.ConnectCalls));
    }

    [Fact]
    public async Task Native_success_is_preferred_and_forwards_events_and_states()
    {
        var native = new FakeChannel("native-websocket");
        var socketCalls = 0;
        await using var auto = new AutoRealtimeChannel(
            () => { socketCalls++; return new FakeChannel("socket.io"); },
            () => native);
        var received = new List<string>();
        var states = new List<RealtimeChannelState>();
        auto.EventReceived += (_, e) => received.Add(e.Name);
        auto.StateChanged += (_, e) => states.Add(e.State);

        await auto.ConnectAsync(SocketRequest());
        Assert.Equal("native-websocket", auto.Name);
        Assert.Equal(0, socketCalls);
        native.Emit("print_task", new JsonObject { ["task_id"] = 1 });
        Assert.Contains("print_task", received);
        await auto.SendEventAsync("print_success", new JsonObject { ["task_id"] = 1 });
        Assert.Contains("print_success", native.Sent);

        await auto.DisconnectAsync();
        Assert.Equal(RealtimeChannelState.Disconnected, auto.State);
    }

    [Fact]
    public async Task Auth_rejection_on_native_propagates_and_does_not_fallback()
    {
        var socketCalls = 0;
        await using var auto = new AutoRealtimeChannel(
            () => { socketCalls++; return new FakeChannel("socket.io"); },
            () => new FakeChannel("native-websocket", failStatus: 403));
        var exception = await Assert.ThrowsAsync<RealtimeChannelException>(() => auto.ConnectAsync(SocketRequest()));
        Assert.Equal(403, exception.HttpStatusCode);
        Assert.True(exception.IsAuthReject);
        Assert.Equal(0, socketCalls);
        Assert.Equal(RealtimeChannelState.Faulted, auto.State);
    }
}
