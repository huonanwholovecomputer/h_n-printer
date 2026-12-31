using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace Hn.Station.Tests;

public class M5CloudTests
{
    // ------------------------------------------------------------------ 配置 / 账本 / 假传输层

    private static StationConfig NewConfig(
        string apiUrl = "http://127.0.0.1:5000",
        bool dryRun = true,
        double httpTimeoutSeconds = 10.0,
        int maxTasksPerPoll = 2,
        string token = "test-token-abc",
        string stationId = "STATION-TEST-001",
        string pullPath = "/api/pull_queued_orders",
        string eventPath = "/api/station/event") => new()
    {
        StationId = stationId,
        ApiUrl = apiUrl,
        Token = token,
        DryRun = dryRun,
        HttpTimeoutSeconds = httpTimeoutSeconds,
        MaxTasksPerPoll = maxTasksPerPoll,
        PullPath = pullPath,
        EventPath = eventPath,
        DataDir = "data",
    };

    private static StationLedger NewLedger(TempDir temp) =>
        new(Path.Combine(temp.Path, "station_ledger.sqlite3"), "STATION-TEST-001");

    private static StationMessage NewEventMessage(
        string? eventId = null,
        string? eventType = null,
        string? batchId = null,
        string stationId = "STATION-TEST-001",
        JsonObject? data = null) =>
        ProtocolMessages.BuildPush(
            eventType ?? StationEvents.PrintSuccess,
            data ?? new JsonObject { ["task_id"] = "task-1", ["sheets"] = 1 },
            batchId: batchId ?? Guid.NewGuid().ToString("D"),
            stationId: stationId,
            messageId: eventId ?? Guid.NewGuid().ToString("D"));

    private static CloudHttpResponse JsonResponse(int status, string json) =>
        new(status, Encoding.UTF8.GetBytes(json));

    private static JsonObject ParseJson(byte[]? body)
    {
        Assert.NotNull(body);
        return Assert.IsType<JsonObject>(JsonNode.Parse(Encoding.UTF8.GetString(body!)));
    }

    private static string[] PartFiles(string directory) =>
        Directory.Exists(directory)
            ? Directory.GetFiles(directory)
                .Where(path => Path.GetFileName(path).Contains(".part-", StringComparison.Ordinal))
                .ToArray()
            : Array.Empty<string>();

    private static void CorruptOutboxPayload(string ledgerPath, string eventId, string payload)
    {
        using var connection = new SqliteConnection($"Data Source={ledgerPath};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE outbox SET payload = $payload WHERE event_id = $id";
        command.Parameters.AddWithValue("$payload", payload);
        command.Parameters.AddWithValue("$id", eventId);
        Assert.Equal(1, command.ExecuteNonQuery());
    }

    private sealed record RecordedRequest(
        string Method,
        string Url,
        IReadOnlyDictionary<string, string> Headers,
        byte[]? Body);

    private sealed record RecordedDownload(
        string Url,
        string DestinationPath,
        IReadOnlyDictionary<string, string> Headers,
        long MaxBytes);

    private sealed class FakeTransport : ICloudTransport
    {
        public Func<string, string, IReadOnlyDictionary<string, string>?, byte[]?, CancellationToken, Task<CloudHttpResponse>>? OnRequest { get; set; }
        public Func<string, string, IReadOnlyDictionary<string, string>?, long, CancellationToken, Task<CloudDownloadResult>>? OnDownload { get; set; }
        public List<RecordedRequest> Requests { get; } = new();
        public List<RecordedDownload> Downloads { get; } = new();
        public int DisposeCount { get; private set; }

        public Task<CloudHttpResponse> RequestAsync(
            string method,
            string url,
            IReadOnlyDictionary<string, string>? headers = null,
            byte[]? body = null,
            CancellationToken ct = default)
        {
            Requests.Add(new RecordedRequest(
                method,
                url,
                headers is null
                    ? new Dictionary<string, string>()
                    : new Dictionary<string, string>(headers, StringComparer.Ordinal),
                body?.ToArray()));
            var handler = OnRequest;
            return handler is null
                ? Task.FromResult(JsonResponse(200, "{\"success\":true}"))
                : handler(method, url, headers, body, ct);
        }

        public Task<CloudDownloadResult> DownloadToFileAsync(
            string url,
            string destinationPath,
            IReadOnlyDictionary<string, string>? headers = null,
            long maxBytes = 100 * 1024 * 1024,
            CancellationToken ct = default)
        {
            Downloads.Add(new RecordedDownload(
                url,
                destinationPath,
                headers is null
                    ? new Dictionary<string, string>()
                    : new Dictionary<string, string>(headers, StringComparer.Ordinal),
                maxBytes));
            var handler = OnDownload;
            return handler is null
                ? Task.FromResult(new CloudDownloadResult(404, 0, "{}"))
                : handler(url, destinationPath, headers, maxBytes, ct);
        }

        public void Dispose() => DisposeCount++;
    }

    private sealed class FixedClock : TimeProvider
    {
        private DateTimeOffset _now;

        public FixedClock(DateTimeOffset start) => _now = start;

        public override DateTimeOffset GetUtcNow() => _now;

        public double EpochSeconds => (_now - DateTimeOffset.UnixEpoch).TotalSeconds;

        public void Advance(double seconds) => _now = _now.AddSeconds(seconds);
    }

    // ------------------------------------------------------------------ 最小本地 HTTP 服务（TcpListener，只绑定回环）

    private sealed class MiniRequest
    {
        public string Method { get; init; } = "";
        public string Target { get; init; } = "";
        public Dictionary<string, string> Headers { get; init; } = new(StringComparer.OrdinalIgnoreCase);
        public byte[] Body { get; init; } = Array.Empty<byte>();
    }

    private sealed class MiniResponse
    {
        public int Status { get; init; } = 200;
        public byte[] Body { get; init; } = Array.Empty<byte>();
        public Dictionary<string, string> Headers { get; init; } = new(StringComparer.OrdinalIgnoreCase);
        public bool OmitContentLength { get; init; }
        public bool Abort { get; init; }
    }

    private sealed class MiniHttpServer : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _acceptLoop;
        private readonly Func<MiniRequest, MiniResponse> _handler;
        private readonly object _gate = new();
        private readonly List<MiniRequest> _requests = new();

        public MiniHttpServer(Func<MiniRequest, MiniResponse> handler)
        {
            _handler = handler;
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _acceptLoop = Task.Run(AcceptLoopAsync);
        }

        public int Port { get; }

        public string BaseUrl => $"http://127.0.0.1:{Port}";

        public IReadOnlyList<MiniRequest> Requests
        {
            get
            {
                lock (_gate)
                {
                    return _requests.ToList();
                }
            }
        }

        private async Task AcceptLoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (SocketException)
                {
                    break;
                }
                try
                {
                    await HandleClientAsync(client).ConfigureAwait(false);
                }
                catch
                {
                    // 测试服务器容忍客户端主动断开
                }
                finally
                {
                    client.Dispose();
                }
            }
        }

        private async Task HandleClientAsync(TcpClient client)
        {
            var stream = client.GetStream();
            var headerBytes = new List<byte>(1024);
            var one = new byte[1];
            while (true)
            {
                var read = await stream.ReadAsync(one.AsMemory(0, 1), _cts.Token).ConfigureAwait(false);
                if (read == 0)
                {
                    return;
                }
                headerBytes.Add(one[0]);
                if (headerBytes.Count >= 4 &&
                    headerBytes[^4] == '\r' && headerBytes[^3] == '\n' &&
                    headerBytes[^2] == '\r' && headerBytes[^1] == '\n')
                {
                    break;
                }
                if (headerBytes.Count > 64 * 1024)
                {
                    return;
                }
            }

            var headerText = Encoding.ASCII.GetString(headerBytes.ToArray());
            var lines = headerText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
            if (lines.Length == 0)
            {
                return;
            }
            var requestLine = lines[0].Split(' ');
            if (requestLine.Length < 2)
            {
                return;
            }
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (var i = 1; i < lines.Length; i++)
            {
                var index = lines[i].IndexOf(':');
                if (index > 0)
                {
                    headers[lines[i][..index].Trim()] = lines[i][(index + 1)..].Trim();
                }
            }

            var body = Array.Empty<byte>();
            if (headers.TryGetValue("Content-Length", out var lengthText) &&
                int.TryParse(lengthText, out var length) && length > 0)
            {
                body = new byte[length];
                var offset = 0;
                while (offset < length)
                {
                    var read = await stream.ReadAsync(body.AsMemory(offset, length - offset), _cts.Token).ConfigureAwait(false);
                    if (read == 0)
                    {
                        break;
                    }
                    offset += read;
                }
                if (offset < length)
                {
                    body = body[..offset];
                }
            }

            var request = new MiniRequest
            {
                Method = requestLine[0],
                Target = requestLine[1],
                Headers = headers,
                Body = body,
            };
            lock (_gate)
            {
                _requests.Add(request);
            }
            var response = _handler(request);
            if (response.Abort)
            {
                return;
            }

            var builder = new StringBuilder();
            builder.Append($"HTTP/1.1 {response.Status} {ReasonPhrase(response.Status)}\r\n");
            if (!response.Headers.Keys.Any(key => key.Equals("Content-Type", StringComparison.OrdinalIgnoreCase)))
            {
                builder.Append("Content-Type: application/octet-stream\r\n");
            }
            if (!response.OmitContentLength)
            {
                builder.Append($"Content-Length: {response.Body.Length}\r\n");
            }
            foreach (var kv in response.Headers)
            {
                builder.Append($"{kv.Key}: {kv.Value}\r\n");
            }
            builder.Append("Connection: close\r\n\r\n");
            var head = Encoding.ASCII.GetBytes(builder.ToString());
            await stream.WriteAsync(head, _cts.Token).ConfigureAwait(false);
            for (var offset = 0; offset < response.Body.Length; offset += 8192)
            {
                var count = Math.Min(8192, response.Body.Length - offset);
                await stream.WriteAsync(response.Body.AsMemory(offset, count), _cts.Token).ConfigureAwait(false);
            }
            await stream.FlushAsync(_cts.Token).ConfigureAwait(false);
        }

        private static string ReasonPhrase(int status) => status switch
        {
            200 => "OK",
            302 => "Found",
            404 => "Not Found",
            413 => "Payload Too Large",
            500 => "Internal Server Error",
            503 => "Service Unavailable",
            _ => "Status",
        };

        public void Dispose()
        {
            _cts.Cancel();
            try
            {
                _listener.Stop();
            }
            catch
            {
                // 清理失败不影响断言
            }
            try
            {
                _acceptLoop.Wait(TimeSpan.FromSeconds(2));
            }
            catch
            {
                // 忽略
            }
            _cts.Dispose();
        }
    }

    // ------------------------------------------------------------------ CloudException

    [Fact]
    public void CloudException_ExposesStatusCodeRetryable()
    {
        var inner = new InvalidOperationException("inner");
        var ex = new CloudException("bad", 503, "E_DOWN", false, inner);
        Assert.Equal("bad", ex.Message);
        Assert.Equal(503, ex.Status!.Value);
        Assert.Equal("E_DOWN", ex.Code);
        Assert.False(ex.Retryable);
        Assert.Same(inner, ex.InnerException);

        var defaults = new CloudException("plain");
        Assert.Equal("plain", defaults.Message);
        Assert.Null(defaults.Status);
        Assert.Equal("", defaults.Code);
        Assert.True(defaults.Retryable);
    }

    // ------------------------------------------------------------------ Pull

    [Fact]
    public async Task PullAsync_SendsExactRequest_AndParsesFields()
    {
        using var temp = new TempDir();
        using var ledger = NewLedger(temp);
        var config = NewConfig(maxTasksPerPoll: 2);
        var fake = new FakeTransport
        {
            OnRequest = (_, _, _, _, _) => Task.FromResult(JsonResponse(
                200,
                "{\"success\":true,\"orders\":[{\"task_id\":\"t1\",\"n\":1},{\"task_id\":\"t2\"},\"junk\",7,null]," +
                "\"take_orders\":false,\"station_capabilities\":{\"duplex\":\"auto\"},\"extra\":\"keep\"}")),
        };
        using var cloud = new CloudLink(config, ledger, fake);

        var result = await cloud.PullAsync();

        var req = fake.Requests.Single();
        Assert.Equal("GET", req.Method);
        Assert.Equal("http://127.0.0.1:5000/api/pull_queued_orders?client_id=STATION-TEST-001&limit=2", req.Url);
        Assert.Null(req.Body);
        Assert.Equal(5, req.Headers.Count);
        Assert.Equal("application/json", req.Headers["Accept"]);
        Assert.Equal("1", req.Headers["X-Station-API"]);
        Assert.Equal("test-token-abc", req.Headers["X-Printer-Token"]);
        Assert.Equal("STATION-TEST-001", req.Headers["X-Station-Id"]);
        Assert.Equal("hn-station/0.2.0-t4 (dry-run)", req.Headers["User-Agent"]);
        Assert.False(req.Headers.ContainsKey("Content-Type"));

        Assert.Equal(2, result.Orders.Count);
        Assert.Equal("t1", result.Orders[0]["task_id"]!.GetValue<string>());
        Assert.Equal("t2", result.Orders[1]["task_id"]!.GetValue<string>());
        Assert.False(result.TakeOrders);
        var raw = Assert.IsType<JsonObject>(result.Raw);
        Assert.Equal("keep", raw["extra"]!.GetValue<string>());
        var rawOrders = Assert.IsType<JsonArray>(raw["orders"]);
        Assert.Equal(5, rawOrders.Count);
        var caps = Assert.IsType<JsonObject>(result.StationCapabilities);
        Assert.Equal("auto", caps["duplex"]!.GetValue<string>());

        // 返回对象与 Raw 独立（克隆）
        result.Orders[0]["task_id"] = "changed";
        caps["duplex"] = "none";
        Assert.Equal("t1", rawOrders[0]!.AsObject()["task_id"]!.GetValue<string>());
        var rawCaps = Assert.IsType<JsonObject>(raw["station_capabilities"]);
        Assert.Equal("auto", rawCaps["duplex"]!.GetValue<string>());
    }

    [Fact]
    public async Task PullAsync_LimitOverride_And_InvalidLimit()
    {
        using var temp = new TempDir();
        using var ledger = NewLedger(temp);
        var fake = new FakeTransport
        {
            OnRequest = (_, _, _, _, _) => Task.FromResult(JsonResponse(200, "{\"success\":true}")),
        };
        using var cloud = new CloudLink(NewConfig(maxTasksPerPoll: 2), ledger, fake);

        _ = await cloud.PullAsync(limit: 7);
        Assert.Equal("http://127.0.0.1:5000/api/pull_queued_orders?client_id=STATION-TEST-001&limit=7", fake.Requests[0].Url);

        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = cloud.PullAsync(limit: 0); });
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => cloud.PullAsync(limit: -3));
        Assert.Single(fake.Requests);
    }

    [Fact]
    public async Task PullAsync_UrlNormalization_QueryEncoding_AndSingleSidedUserAgent()
    {
        using var temp = new TempDir();
        using var ledger = NewLedger(temp);
        var config = NewConfig(apiUrl: "http://127.0.0.1:5000/", dryRun: false, stationId: "STATION:A-1");
        var fake = new FakeTransport
        {
            OnRequest = (_, _, _, _, _) => Task.FromResult(JsonResponse(200, "{\"success\":true}")),
        };
        using var cloud = new CloudLink(config, ledger, fake);

        _ = await cloud.PullAsync(limit: 1);

        var req = fake.Requests.Single();
        Assert.Equal("http://127.0.0.1:5000/api/pull_queued_orders?client_id=STATION%3AA-1&limit=1", req.Url);
        Assert.Equal("hn-station/0.2.0-t4 (single-sided)", req.Headers["User-Agent"]);
    }

    [Theory]
    [InlineData("{\"success\":true}", true)]
    [InlineData("{\"success\":true,\"take_orders\":true}", true)]
    [InlineData("{\"success\":true,\"take_orders\":false}", false)]
    [InlineData("{\"success\":true,\"take_orders\":0}", false)]
    [InlineData("{\"success\":true,\"take_orders\":1}", true)]
    [InlineData("{\"success\":true,\"take_orders\":\"\"}", false)]
    [InlineData("{\"success\":true,\"take_orders\":\"false\"}", true)]
    [InlineData("{\"success\":true,\"take_orders\":null}", false)]
    [InlineData("{\"success\":true,\"take_orders\":[]}", false)]
    [InlineData("{\"success\":true,\"take_orders\":[0]}", true)]
    public async Task PullAsync_TakeOrders_UsesJsonTruthiness(string body, bool expected)
    {
        using var temp = new TempDir();
        using var ledger = NewLedger(temp);
        var fake = new FakeTransport
        {
            OnRequest = (_, _, _, _, _) => Task.FromResult(JsonResponse(200, body)),
        };
        using var cloud = new CloudLink(NewConfig(), ledger, fake, new FixedClock(DateTimeOffset.UnixEpoch));

        var result = await cloud.PullAsync();

        Assert.Equal(expected, result.TakeOrders);
        Assert.NotNull(result.Raw);
        Assert.Empty(result.Orders);
        Assert.Null(result.StationCapabilities);
    }

    [Fact]
    public async Task PullAsync_EmptyBody_And_NullFields_UseDefaults()
    {
        using var temp = new TempDir();
        using var ledger = NewLedger(temp);
        var responses = new Queue<byte[]>(new[]
        {
            Array.Empty<byte>(),
            Encoding.UTF8.GetBytes("{\"success\":true,\"orders\":null,\"station_capabilities\":\"nope\"}"),
            Encoding.UTF8.GetBytes("{\"orders\":[{\"a\":1}],\"station_capabilities\":[1,2]}"),
        });
        var fake = new FakeTransport
        {
            OnRequest = (_, _, _, _, _) => Task.FromResult(new CloudHttpResponse(200, responses.Dequeue())),
        };
        using var cloud = new CloudLink(NewConfig(), ledger, fake);

        var r1 = await cloud.PullAsync();
        Assert.Empty(r1.Orders);
        Assert.True(r1.TakeOrders);
        Assert.NotNull(r1.Raw);
        Assert.Empty(r1.Raw!);
        Assert.Null(r1.StationCapabilities);

        var r2 = await cloud.PullAsync();
        Assert.Empty(r2.Orders);
        Assert.True(r2.TakeOrders);
        Assert.Null(r2.StationCapabilities);

        var r3 = await cloud.PullAsync();
        Assert.Single(r3.Orders);
        Assert.True(r3.TakeOrders);
        Assert.Null(r3.StationCapabilities);
    }

    [Fact]
    public async Task PullAsync_SuccessFalse_IsRetryableCloudException()
    {
        using var temp = new TempDir();
        using var ledger = NewLedger(temp);
        var fake = new FakeTransport
        {
            OnRequest = (_, _, _, _, _) => Task.FromResult(JsonResponse(
                200,
                "{\"success\":false,\"code\":\"STATION_PAUSED\",\"message\":\"paused now\"}")),
        };
        using var cloud = new CloudLink(NewConfig(), ledger, fake);

        var ex = await Assert.ThrowsAsync<CloudException>(() => cloud.PullAsync());

        Assert.True(ex.Retryable);
        Assert.Equal(200, ex.Status!.Value);
        Assert.Equal("STATION_PAUSED", ex.Code);
        Assert.Contains("拉单被拒", ex.Message);
        Assert.Contains("paused now", ex.Message);
    }

    [Fact]
    public async Task PullAsync_OrdersNotArray_IsNonRetryable()
    {
        using var temp = new TempDir();
        using var ledger = NewLedger(temp);
        var fake = new FakeTransport
        {
            OnRequest = (_, _, _, _, _) => Task.FromResult(JsonResponse(200, "{\"success\":true,\"orders\":{\"a\":1}}")),
        };
        using var cloud = new CloudLink(NewConfig(), ledger, fake);

        var ex = await Assert.ThrowsAsync<CloudException>(() => cloud.PullAsync());

        Assert.False(ex.Retryable);
        Assert.Contains("orders 不是数组", ex.Message);
        Assert.Null(ex.Status);
    }

    [Theory]
    [InlineData("not-json")]
    [InlineData("{\"broken\":")]
    [InlineData("[1,2]")]
    [InlineData("\"hello\"")]
    [InlineData("123")]
    [InlineData("null")]
    [InlineData("true")]
    public async Task PullAsync_BadJsonOrNonObject_IsNonRetryable(string body)
    {
        using var temp = new TempDir();
        using var ledger = NewLedger(temp);
        var fake = new FakeTransport
        {
            OnRequest = (_, _, _, _, _) => Task.FromResult(new CloudHttpResponse(200, Encoding.UTF8.GetBytes(body))),
        };
        using var cloud = new CloudLink(NewConfig(), ledger, fake);

        var ex = await Assert.ThrowsAsync<CloudException>(() => cloud.PullAsync());

        Assert.False(ex.Retryable);
        Assert.Null(ex.Status);
    }

    [Fact]
    public async Task PullAsync_InvalidUtf8_IsNonRetryable()
    {
        using var temp = new TempDir();
        using var ledger = NewLedger(temp);
        var fake = new FakeTransport
        {
            OnRequest = (_, _, _, _, _) => Task.FromResult(new CloudHttpResponse(200, new byte[] { 0xFF, 0xFE, 0xFD })),
        };
        using var cloud = new CloudLink(NewConfig(), ledger, fake);

        var ex = await Assert.ThrowsAsync<CloudException>(() => cloud.PullAsync());

        Assert.False(ex.Retryable);
        Assert.Contains("非 JSON", ex.Message);
    }

    [Theory]
    [InlineData(400, false)]
    [InlineData(401, false)]
    [InlineData(404, false)]
    [InlineData(409, false)]
    [InlineData(422, false)]
    [InlineData(429, true)]
    [InlineData(500, true)]
    [InlineData(502, true)]
    [InlineData(503, true)]
    [InlineData(599, true)]
    public async Task PullAsync_HttpStatus_RetryableMatrix(int status, bool retryable)
    {
        using var temp = new TempDir();
        using var ledger = NewLedger(temp);
        var fake = new FakeTransport
        {
            OnRequest = (_, _, _, _, _) => Task.FromResult(JsonResponse(
                status,
                "{\"code\":\"E_CODE\",\"message\":\"detail here\"}")),
        };
        using var cloud = new CloudLink(NewConfig(), ledger, fake);

        var ex = await Assert.ThrowsAsync<CloudException>(() => cloud.PullAsync());

        Assert.Equal(status, ex.Status!.Value);
        Assert.Equal("E_CODE", ex.Code);
        Assert.Equal(retryable, ex.Retryable);
        Assert.Contains($"拉单 HTTP {status}", ex.Message);
        Assert.Contains("detail here", ex.Message);
    }

    [Fact]
    public async Task PullAsync_HttpError_NonJsonBody_KeepsStatusOnly()
    {
        using var temp = new TempDir();
        using var ledger = NewLedger(temp);
        var fake = new FakeTransport
        {
            OnRequest = (_, _, _, _, _) => Task.FromResult(JsonResponse(500, "oops not json")),
        };
        using var cloud = new CloudLink(NewConfig(), ledger, fake);

        var ex = await Assert.ThrowsAsync<CloudException>(() => cloud.PullAsync());

        Assert.Equal(500, ex.Status!.Value);
        Assert.Equal("", ex.Code);
        Assert.True(ex.Retryable);
        Assert.Equal("拉单 HTTP 500", ex.Message);
    }

    [Fact]
    public async Task PullAsync_TransportNetworkExceptions_WrappedRetryable()
    {
        using var temp = new TempDir();
        using var ledger = NewLedger(temp);
        var fake = new FakeTransport();
        using var cloud = new CloudLink(NewConfig(), ledger, fake);
        var exceptions = new Exception[]
        {
            new HttpRequestException("connection refused"),
            new IOException("connection reset"),
            new TaskCanceledException("timeout"),
        };
        foreach (var exception in exceptions)
        {
            fake.OnRequest = (_, _, _, _, _) => Task.FromException<CloudHttpResponse>(exception);
            var ex = await Assert.ThrowsAsync<CloudException>(() => cloud.PullAsync());
            Assert.True(ex.Retryable);
            Assert.Null(ex.Status);
            Assert.Contains("网络失败", ex.Message);
            Assert.Same(exception, ex.InnerException);
        }
    }

    [Fact]
    public async Task PullAsync_TransportCloudException_PropagatedUnchanged()
    {
        using var temp = new TempDir();
        using var ledger = NewLedger(temp);
        var original = new CloudException("custom", 418, "TEAPOT", false, new InvalidOperationException("inner"));
        var fake = new FakeTransport
        {
            OnRequest = (_, _, _, _, _) => Task.FromException<CloudHttpResponse>(original),
        };
        using var cloud = new CloudLink(NewConfig(), ledger, fake);

        var ex = await Assert.ThrowsAsync<CloudException>(() => cloud.PullAsync());

        Assert.Same(original, ex);
        Assert.Equal(418, ex.Status!.Value);
        Assert.Equal("TEAPOT", ex.Code);
        Assert.False(ex.Retryable);
    }

    [Fact]
    public async Task PullAsync_ExternalCancellation_Propagates()
    {
        using var temp = new TempDir();
        using var ledger = NewLedger(temp);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var fake = new FakeTransport
        {
            OnRequest = (_, _, _, _, _) => Task.FromCanceled<CloudHttpResponse>(cts.Token),
        };
        using var cloud = new CloudLink(NewConfig(), ledger, fake);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cloud.PullAsync(ct: cts.Token));
    }

    // ------------------------------------------------------------------ Commands / Ack

    [Fact]
    public async Task PollCommandsAsync_SendsRequest_AndFiltersObjectElements()
    {
        using var temp = new TempDir();
        using var ledger = NewLedger(temp);
        var fake = new FakeTransport
        {
            OnRequest = (_, _, _, _, _) => Task.FromResult(JsonResponse(
                200,
                "{\"success\":true,\"commands\":[{\"cmd_id\":\"c1\",\"type\":\"pause\"},{\"cmd_id\":\"c2\"}," +
                "\"junk\",3,null,[1],{\"cmd_id\":\"c3\"}]}")),
        };
        using var cloud = new CloudLink(NewConfig(), ledger, fake);

        var commands = await cloud.PollCommandsAsync(limit: 20);

        var req = fake.Requests.Single();
        Assert.Equal("GET", req.Method);
        Assert.Equal("http://127.0.0.1:5000/api/station/commands?client_id=STATION-TEST-001&limit=20", req.Url);
        Assert.Null(req.Body);
        Assert.Equal(5, req.Headers.Count);
        Assert.Equal("1", req.Headers["X-Station-API"]);
        Assert.Equal("test-token-abc", req.Headers["X-Printer-Token"]);
        Assert.Equal("STATION-TEST-001", req.Headers["X-Station-Id"]);
        Assert.Equal("application/json", req.Headers["Accept"]);
        Assert.Equal("hn-station/0.2.0-t4 (dry-run)", req.Headers["User-Agent"]);
        Assert.False(req.Headers.ContainsKey("Content-Type"));

        Assert.Equal(3, commands.Count);
        Assert.Equal("c1", commands[0]["cmd_id"]!.GetValue<string>());
        Assert.Equal("c2", commands[1]["cmd_id"]!.GetValue<string>());
        Assert.Equal("c3", commands[2]["cmd_id"]!.GetValue<string>());
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(-9, 1)]
    [InlineData(1, 1)]
    [InlineData(7, 7)]
    [InlineData(100, 100)]
    public async Task PollCommandsAsync_ClampsLimit(int limit, int expected)
    {
        using var temp = new TempDir();
        using var ledger = NewLedger(temp);
        var fake = new FakeTransport
        {
            OnRequest = (_, _, _, _, _) => Task.FromResult(JsonResponse(200, "{\"success\":true,\"commands\":[]}")),
        };
        using var cloud = new CloudLink(NewConfig(), ledger, fake);

        var commands = await cloud.PollCommandsAsync(limit);

        Assert.Empty(commands);
        Assert.Equal(
            $"http://127.0.0.1:5000/api/station/commands?client_id=STATION-TEST-001&limit={expected}",
            fake.Requests.Single().Url);
    }

    [Fact]
    public async Task PollCommandsAsync_AnyFailure_ReturnsEmpty()
    {
        using var temp = new TempDir();
        using var ledger = NewLedger(temp);
        var responders = new List<Func<CancellationToken, Task<CloudHttpResponse>>>
        {
            _ => Task.FromResult(JsonResponse(404, "{\"success\":true,\"commands\":[{\"cmd_id\":\"c1\"}]}")),
            _ => Task.FromResult(JsonResponse(500, "{}")),
            _ => Task.FromResult(new CloudHttpResponse(200, Encoding.UTF8.GetBytes("not-json"))),
            _ => Task.FromResult(new CloudHttpResponse(200, Encoding.UTF8.GetBytes("[1,2]"))),
            _ => Task.FromResult(JsonResponse(200, "{\"success\":false,\"commands\":[{\"cmd_id\":\"c1\"}]}")),
            _ => Task.FromResult(JsonResponse(200, "{\"commands\":[{\"cmd_id\":\"c1\"}]}")),
            _ => Task.FromResult(JsonResponse(200, "{\"success\":\"\",\"commands\":[{\"cmd_id\":\"c1\"}]}")),
            _ => Task.FromResult(JsonResponse(200, "{\"success\":true,\"commands\":{\"cmd_id\":\"c1\"}}")),
            _ => Task.FromResult(JsonResponse(200, "")),
            _ => Task.FromException<CloudHttpResponse>(new HttpRequestException("boom")),
            _ => Task.FromException<CloudHttpResponse>(new CloudException("cloud down", 503)),
            _ => Task.FromException<CloudHttpResponse>(new IOException("io")),
        };
        var call = 0;
        var fake = new FakeTransport
        {
            OnRequest = (_, _, _, _, ct) => responders[call++](ct),
        };
        using var cloud = new CloudLink(NewConfig(), ledger, fake);

        foreach (var _ in responders)
        {
            var commands = await cloud.PollCommandsAsync();
            Assert.Empty(commands);
        }
        Assert.Equal(responders.Count, fake.Requests.Count);
    }

    [Fact]
    public async Task AckCommandAsync_SendsExactJsonBody_AndTrimsCmdId()
    {
        using var temp = new TempDir();
        using var ledger = NewLedger(temp);
        var fake = new FakeTransport
        {
            OnRequest = (_, _, _, _, _) => Task.FromResult(JsonResponse(200, "{\"success\":true}")),
        };
        using var cloud = new CloudLink(NewConfig(), ledger, fake);

        var ok = await cloud.AckCommandAsync("  cmd-123  ", false, "failed to pause");

        Assert.True(ok);
        var req = fake.Requests.Single();
        Assert.Equal("POST", req.Method);
        Assert.Equal("http://127.0.0.1:5000/api/station/command_ack", req.Url);
        Assert.Equal("application/json", req.Headers["Accept"]);
        Assert.Equal("1", req.Headers["X-Station-API"]);
        Assert.Equal("test-token-abc", req.Headers["X-Printer-Token"]);
        Assert.Equal("STATION-TEST-001", req.Headers["X-Station-Id"]);
        Assert.Equal("hn-station/0.2.0-t4 (dry-run)", req.Headers["User-Agent"]);
        Assert.Equal("application/json; charset=utf-8", req.Headers["Content-Type"]);
        var body = ParseJson(req.Body);
        Assert.Equal("STATION-TEST-001", body["station_id"]!.GetValue<string>());
        Assert.Equal("cmd-123", body["cmd_id"]!.GetValue<string>());
        Assert.False(body["ok"]!.GetValue<bool>());
        Assert.Equal("failed to pause", body["message"]!.GetValue<string>());
        Assert.Equal(4, body.Count);
    }

    [Fact]
    public async Task AckCommandAsync_TruncatesMessageTo200Runes()
    {
        using var temp = new TempDir();
        using var ledger = NewLedger(temp);
        var fake = new FakeTransport
        {
            OnRequest = (_, _, _, _, _) => Task.FromResult(JsonResponse(200, "{\"success\":true}")),
        };
        using var cloud = new CloudLink(NewConfig(), ledger, fake);
        var message = string.Concat(Enumerable.Repeat("中", 201));

        var ok = await cloud.AckCommandAsync("c1", true, message);

        Assert.True(ok);
        var body = ParseJson(fake.Requests.Single().Body);
        Assert.Equal(new string('中', 200), body["message"]!.GetValue<string>());
        Assert.Equal(200, body["message"]!.GetValue<string>().Length);
        Assert.True(body["ok"]!.GetValue<bool>());
    }

    [Fact]
    public async Task AckCommandAsync_EmptyCmdId_ReturnsFalseWithoutRequest()
    {
        using var temp = new TempDir();
        using var ledger = NewLedger(temp);
        var fake = new FakeTransport();
        using var cloud = new CloudLink(NewConfig(), ledger, fake);

        Assert.False(await cloud.AckCommandAsync("", true));
        Assert.False(await cloud.AckCommandAsync("   ", true));
        Assert.False(await cloud.AckCommandAsync(null!, true));
        Assert.Empty(fake.Requests);
    }

    [Fact]
    public async Task AckCommandAsync_Failures_ReturnFalseWithoutThrowing()
    {
        using var temp = new TempDir();
        using var ledger = NewLedger(temp);
        var responders = new List<Func<Task<CloudHttpResponse>>>
        {
            () => Task.FromResult(JsonResponse(404, "{\"success\":true}")),
            () => Task.FromResult(JsonResponse(500, "{\"success\":true}")),
            () => Task.FromResult(new CloudHttpResponse(200, Encoding.UTF8.GetBytes("not-json"))),
            () => Task.FromResult(new CloudHttpResponse(200, Encoding.UTF8.GetBytes("[1]"))),
            () => Task.FromResult(JsonResponse(200, "{\"success\":false}")),
            () => Task.FromResult(JsonResponse(200, "{}")),
            () => Task.FromResult(JsonResponse(200, "")),
            () => Task.FromResult(JsonResponse(200, "{\"success\":true}")),
            () => Task.FromException<CloudHttpResponse>(new HttpRequestException("boom")),
            () => Task.FromException<CloudHttpResponse>(new CloudException("down", 503)),
            () => Task.FromException<CloudHttpResponse>(new IOException("io")),
        };
        var call = 0;
        var fake = new FakeTransport
        {
            OnRequest = (_, _, _, _, _) => responders[call++](),
        };
        using var cloud = new CloudLink(NewConfig(), ledger, fake);

        for (var i = 0; i < 7; i++)
        {
            Assert.False(await cloud.AckCommandAsync("cmd-1", true));
        }
        Assert.True(await cloud.AckCommandAsync("cmd-1", false, "x"));
        for (var i = 0; i < 3; i++)
        {
            Assert.False(await cloud.AckCommandAsync("cmd-1", true));
        }
        Assert.Equal(responders.Count, fake.Requests.Count);
    }

    // ------------------------------------------------------------------ Report / SendNow

    [Fact]
    public async Task ReportAsync_Success_SendsWireEnvelope_WithoutOutbox()
    {
        using var temp = new TempDir();
        using var ledger = NewLedger(temp);
        var fake = new FakeTransport
        {
            OnRequest = (_, _, _, _, _) => Task.FromResult(JsonResponse(200, "{\"success\":true}")),
        };
        using var cloud = new CloudLink(NewConfig(), ledger, fake);
        var batchId = Guid.NewGuid().ToString("D");
        var eventId = Guid.NewGuid().ToString("D");
        var message = NewEventMessage(eventId: eventId, batchId: batchId);
        var before = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var outcome = await cloud.ReportAsync(message);
        var after = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        Assert.True(outcome.Sent);
        Assert.False(outcome.Queued);
        Assert.Equal("", outcome.Error);
        Assert.Equal(0, ledger.OutboxPendingCount());
        Assert.Null(ledger.GetOutbox(eventId));
        Assert.Empty(fake.Downloads);

        var req = fake.Requests.Single();
        Assert.Equal("POST", req.Method);
        Assert.Equal("http://127.0.0.1:5000/api/station/event", req.Url);
        Assert.Equal("application/json; charset=utf-8", req.Headers["Content-Type"]);
        Assert.Equal("test-token-abc", req.Headers["X-Printer-Token"]);
        Assert.Equal("1", req.Headers["X-Station-API"]);
        Assert.Equal("STATION-TEST-001", req.Headers["X-Station-Id"]);
        Assert.Equal("application/json", req.Headers["Accept"]);
        Assert.Equal("hn-station/0.2.0-t4 (dry-run)", req.Headers["User-Agent"]);
        var body = ParseJson(req.Body);
        Assert.Equal(1, body["v"]!.GetValue<int>());
        Assert.Equal("push", body["kind"]!.GetValue<string>());
        Assert.Equal("print_success", body["t"]!.GetValue<string>());
        Assert.Equal(eventId, body["id"]!.GetValue<string>());
        Assert.Equal(batchId, body["batch_id"]!.GetValue<string>());
        Assert.Equal("STATION-TEST-001", body["station_id"]!.GetValue<string>());
        var data = Assert.IsType<JsonObject>(body["data"]);
        Assert.Equal("task-1", data["task_id"]!.GetValue<string>());
        Assert.Equal(1, data["sheets"]!.GetValue<int>());
        var ts = body["ts"]!.GetValue<double>();
        Assert.InRange(ts, (double)before, (double)after);
        Assert.Equal(StationProtocolCodec.Encode(message), Encoding.UTF8.GetString(req.Body!));
    }

    [Fact]
    public async Task ReportAsync_Empty200Body_CountsAsSuccess_AndCustomEventPathUsed()
    {
        using var temp = new TempDir();
        using var ledger = NewLedger(temp);
        var fake = new FakeTransport
        {
            OnRequest = (_, _, _, _, _) => Task.FromResult(new CloudHttpResponse(200, Array.Empty<byte>())),
        };
        using var cloud = new CloudLink(NewConfig(eventPath: "/api/custom/event"), ledger, fake);
        var message = NewEventMessage();

        var outcome = await cloud.ReportAsync(message);

        Assert.True(outcome.Sent);
        Assert.False(outcome.Queued);
        Assert.Equal("", outcome.Error);
        Assert.Equal(0, ledger.OutboxPendingCount());
        Assert.Equal("http://127.0.0.1:5000/api/custom/event", fake.Requests.Single().Url);
    }

    [Fact]
    public async Task ReportAsync_HttpFailure_EnqueuesOnce_WithBackoff_AndDedupesSameEvent()
    {
        using var temp = new TempDir();
        using var ledger = NewLedger(temp);
        var clock = new FixedClock(new DateTimeOffset(2030, 1, 2, 3, 4, 5, TimeSpan.Zero));
        var fake = new FakeTransport
        {
            OnRequest = (_, _, _, _, _) => Task.FromResult(JsonResponse(
                500,
                "{\"code\":\"E_DOWN\",\"message\":\"server down\"}")),
        };
        using var cloud = new CloudLink(NewConfig(), ledger, fake, clock);
        var message = NewEventMessage();
        var now = clock.EpochSeconds;

        var outcome = await cloud.ReportAsync(message);

        Assert.False(outcome.Sent);
        Assert.True(outcome.Queued);
        Assert.Contains("事件回报 HTTP 500", outcome.Error);
        Assert.Contains("server down", outcome.Error);
        Assert.Equal(1, ledger.OutboxPendingCount());
        var entry = ledger.GetOutbox(message.MessageId);
        Assert.NotNull(entry);
        Assert.Equal(message.MessageId, entry!.EventId);
        Assert.Equal(0, entry.Attempts);
        Assert.InRange(entry.NextAttemptAt, now + 1.0 - 1e-6, now + 1.0 + 1e-6);
        Assert.Equal(StationProtocolCodec.Encode(message), entry.Payload);

        var second = await cloud.ReportAsync(message);

        Assert.False(second.Sent);
        Assert.False(second.Queued);
        Assert.NotEqual("", second.Error);
        Assert.Equal(1, ledger.OutboxPendingCount());
        var entryAgain = ledger.GetOutbox(message.MessageId)!;
        Assert.Equal(0, entryAgain.Attempts);
        Assert.Equal(entry.NextAttemptAt, entryAgain.NextAttemptAt);
        Assert.Equal(entry.Payload, entryAgain.Payload);
        Assert.Equal(2, fake.Requests.Count);
    }

    [Fact]
    public async Task ReportAsync_Http400_And_SuccessFalse_EnqueueOutbox()
    {
        using var temp = new TempDir();
        using var ledger = NewLedger(temp);
        var responses = new Queue<CloudHttpResponse>(new[]
        {
            JsonResponse(400, "{\"code\":\"E_BAD\",\"message\":\"bad request\"}"),
            JsonResponse(200, "{\"success\":false,\"code\":\"REJECTED\",\"message\":\"nope\"}"),
        });
        var fake = new FakeTransport
        {
            OnRequest = (_, _, _, _, _) => Task.FromResult(responses.Dequeue()),
        };
        using var cloud = new CloudLink(NewConfig(), ledger, fake);

        var m1 = NewEventMessage();
        var o1 = await cloud.ReportAsync(m1);
        Assert.False(o1.Sent);
        Assert.True(o1.Queued);
        Assert.Contains("事件回报 HTTP 400", o1.Error);

        var m2 = NewEventMessage();
        var o2 = await cloud.ReportAsync(m2);
        Assert.False(o2.Sent);
        Assert.True(o2.Queued);
        Assert.Contains("事件回报被拒", o2.Error);
        Assert.Equal(2, ledger.OutboxPendingCount());
    }

    [Fact]
    public async Task ReportAsync_InvalidMessage_EnqueueFails_ReturnsBothFalseWithError()
    {
        using var temp = new TempDir();
        using var ledger = NewLedger(temp);
        var fake = new FakeTransport();
        using var cloud = new CloudLink(NewConfig(), ledger, fake);
        var invalid = NewEventMessage(stationId: "");

        var outcome = await cloud.ReportAsync(invalid);

        Assert.False(outcome.Sent);
        Assert.False(outcome.Queued);
        Assert.Contains("入队失败", outcome.Error);
        Assert.Equal(0, ledger.OutboxPendingCount());
        Assert.Empty(fake.Requests);
    }

    [Fact]
    public async Task ReportAsync_ZeroTimestamp_FilledWithCurrentTime()
    {
        using var temp = new TempDir();
        using var ledger = NewLedger(temp);
        var fake = new FakeTransport
        {
            OnRequest = (_, _, _, _, _) => Task.FromResult(JsonResponse(200, "{\"success\":true}")),
        };
        using var cloud = new CloudLink(NewConfig(), ledger, fake);
        var message = NewEventMessage();
        message.Ts = 0;
        var before = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        var outcome = await cloud.ReportAsync(message);
        var after = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        Assert.True(outcome.Sent);
        var body = ParseJson(fake.Requests.Single().Body);
        var ts = body["ts"]!.GetValue<double>();
        Assert.InRange(ts, (double)before, (double)after);
        Assert.True(ts > 0);
    }

    [Fact]
    public async Task SendNowAsync_Success_DoesNotEnqueue_AndFailureThrowsWithoutOutbox()
    {
        using var temp = new TempDir();
        using var ledger = NewLedger(temp);
        var clock = new FixedClock(new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var fake = new FakeTransport
        {
            OnRequest = (_, _, _, _, _) => Task.FromResult(JsonResponse(200, "{\"success\":true}")),
        };
        using var cloud = new CloudLink(NewConfig(), ledger, fake, clock);
        await cloud.SendNowAsync(NewEventMessage());
        Assert.Equal(0, ledger.OutboxPendingCount());

        fake.OnRequest = (_, _, _, _, _) => Task.FromResult(JsonResponse(
            503,
            "{\"code\":\"E_503\",\"message\":\"later\"}"));
        var m2 = NewEventMessage();
        var ex = await Assert.ThrowsAsync<CloudException>(() => cloud.SendNowAsync(m2));
        Assert.Equal(503, ex.Status!.Value);
        Assert.Equal("E_503", ex.Code);
        Assert.True(ex.Retryable);
        Assert.Contains("later", ex.Message);
        Assert.Equal(0, ledger.OutboxPendingCount());
        Assert.Null(ledger.GetOutbox(m2.MessageId));

        fake.OnRequest = (_, _, _, _, _) => Task.FromResult(JsonResponse(
            200,
            "{\"success\":false,\"code\":\"E_REJECT\",\"message\":\"rejected\"}"));
        var m3 = NewEventMessage();
        var ex2 = await Assert.ThrowsAsync<CloudException>(() => cloud.SendNowAsync(m3));
        Assert.Equal(200, ex2.Status!.Value);
        Assert.Equal("E_REJECT", ex2.Code);
        Assert.False(ex2.Retryable);
        Assert.Contains("事件回报被拒", ex2.Message);
        Assert.Equal(0, ledger.OutboxPendingCount());

        fake.OnRequest = (_, _, _, _, _) => Task.FromResult(JsonResponse(200, "not-json"));
        var m4 = NewEventMessage();
        var ex3 = await Assert.ThrowsAsync<CloudException>(() => cloud.SendNowAsync(m4));
        Assert.False(ex3.Retryable);
        Assert.Equal(0, ledger.OutboxPendingCount());

        fake.OnRequest = (_, _, _, _, _) => Task.FromException<CloudHttpResponse>(new HttpRequestException("down"));
        var m5 = NewEventMessage();
        var ex4 = await Assert.ThrowsAsync<CloudException>(() => cloud.SendNowAsync(m5));
        Assert.True(ex4.Retryable);
        Assert.Null(ex4.Status);
        Assert.Equal(0, ledger.OutboxPendingCount());
    }

    [Fact]
    public async Task SendNowAsync_InvalidMessage_ThrowsProtocolException_NoRequest()
    {
        using var temp = new TempDir();
        using var ledger = NewLedger(temp);
        var fake = new FakeTransport();
        using var cloud = new CloudLink(NewConfig(), ledger, fake);
        var invalid = NewEventMessage(stationId: "");

        await Assert.ThrowsAsync<ProtocolException>(() => cloud.SendNowAsync(invalid));

        Assert.Empty(fake.Requests);
        Assert.Equal(0, ledger.OutboxPendingCount());
    }

    // ------------------------------------------------------------------ FlushOutbox

    [Fact]
    public async Task FlushOutbox_Fifo_StopsAtHeadFailure_AndRespectsNextAttempt()
    {
        using var temp = new TempDir();
        using var ledger = NewLedger(temp);
        var start = new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var clock = new FixedClock(start);
        var m1 = NewEventMessage();
        var m2 = NewEventMessage();
        var m3 = NewEventMessage();
        ledger.EnqueueOutbox(m1, 0);
        ledger.EnqueueOutbox(m2, 0);
        ledger.EnqueueOutbox(m3, 0);
        var shouldFail = true;
        var fake = new FakeTransport
        {
            OnRequest = (_, _, _, _, _) => Task.FromResult(shouldFail
                ? JsonResponse(500, "{\"code\":\"E_DOWN\",\"message\":\"down\"}")
                : JsonResponse(200, "{\"success\":true}")),
        };
        using var cloud = new CloudLink(NewConfig(), ledger, fake, clock);
        var now = clock.EpochSeconds;

        var first = await cloud.FlushOutboxAsync();

        Assert.Equal(0, first.Sent);
        Assert.Equal(1, first.Failed);
        Assert.Equal(3, first.Pending);
        Assert.True(first.NextWait.HasValue);
        Assert.InRange(first.NextWait!.Value, 1.0 - 1e-6, 1.0 + 1e-6);
        Assert.Contains("事件回报 HTTP 500", first.LastError);
        var firstRequest = fake.Requests.Single();
        Assert.Equal(m1.MessageId, ParseJson(firstRequest.Body)["id"]!.GetValue<string>());
        var e1 = ledger.GetOutbox(m1.MessageId)!;
        Assert.Equal(1, e1.Attempts);
        Assert.InRange(e1.NextAttemptAt, now + 1.0 - 1e-6, now + 1.0 + 1e-6);
        Assert.Equal(0, ledger.GetOutbox(m2.MessageId)!.Attempts);
        Assert.Equal(0, ledger.GetOutbox(m3.MessageId)!.Attempts);

        clock.Advance(0.5);
        var notDue = await cloud.FlushOutboxAsync();
        Assert.Equal(0, notDue.Sent);
        Assert.Equal(0, notDue.Failed);
        Assert.Equal(3, notDue.Pending);
        Assert.True(notDue.NextWait.HasValue);
        Assert.InRange(notDue.NextWait!.Value, 0.5 - 1e-6, 0.5 + 1e-6);
        Assert.Equal("", notDue.LastError);
        Assert.Single(fake.Requests);

        shouldFail = false;
        var forced = await cloud.FlushOutboxAsync(force: true);
        Assert.Equal(3, forced.Sent);
        Assert.Equal(0, forced.Failed);
        Assert.Equal(0, forced.Pending);
        Assert.Null(forced.NextWait);
        Assert.Equal("", forced.LastError);
        Assert.Equal(4, fake.Requests.Count);
        var ids = fake.Requests
            .Skip(1)
            .Select(request => ParseJson(request.Body)["id"]!.GetValue<string>())
            .ToArray();
        Assert.Equal(new[] { m1.MessageId, m2.MessageId, m3.MessageId }, ids);
        Assert.Equal(0, ledger.OutboxPendingCount());
        Assert.True(ledger.GetOutbox(m1.MessageId)!.SentAt > 0);
        Assert.True(ledger.GetOutbox(m2.MessageId)!.SentAt > 0);
        Assert.True(ledger.GetOutbox(m3.MessageId)!.SentAt > 0);
    }

    [Fact]
    public async Task FlushOutbox_FailureBackoff_1_3_6_180_ThenSuccess()
    {
        using var temp = new TempDir();
        using var ledger = NewLedger(temp);
        var clock = new FixedClock(new DateTimeOffset(2030, 2, 3, 4, 5, 6, TimeSpan.Zero));
        var message = NewEventMessage();
        ledger.EnqueueOutbox(message, 0);
        var succeed = false;
        var fake = new FakeTransport
        {
            OnRequest = (_, _, _, _, _) => Task.FromResult(succeed
                ? JsonResponse(200, "{\"success\":true}")
                : JsonResponse(503, "{\"code\":\"E_BUSY\",\"message\":\"busy\"}")),
        };
        using var cloud = new CloudLink(NewConfig(), ledger, fake, clock);
        var expectedDelays = new[] { 1.0, 3.0, 6.0, 180.0 };

        for (var i = 0; i < expectedDelays.Length; i++)
        {
            var now = clock.EpochSeconds;
            var result = await cloud.FlushOutboxAsync();
            Assert.Equal(0, result.Sent);
            Assert.Equal(1, result.Failed);
            Assert.Equal(1, result.Pending);
            Assert.True(result.NextWait.HasValue);
            Assert.InRange(result.NextWait!.Value, expectedDelays[i] - 1e-6, expectedDelays[i] + 1e-6);
            Assert.Contains("503", result.LastError);
            var entry = ledger.GetOutbox(message.MessageId)!;
            Assert.Equal(i + 1, entry.Attempts);
            Assert.InRange(entry.NextAttemptAt, now + expectedDelays[i] - 1e-6, now + expectedDelays[i] + 1e-6);
            Assert.Equal(i + 1, fake.Requests.Count);
            if (i < expectedDelays.Length - 1)
            {
                clock.Advance(expectedDelays[i]);
            }
        }

        clock.Advance(180.5);
        succeed = true;
        var final = await cloud.FlushOutboxAsync();
        Assert.Equal(1, final.Sent);
        Assert.Equal(0, final.Failed);
        Assert.Equal(0, final.Pending);
        Assert.Null(final.NextWait);
        Assert.Equal("", final.LastError);
        Assert.Equal(5, fake.Requests.Count);
        Assert.True(ledger.GetOutbox(message.MessageId)!.SentAt > 0);
    }

    [Fact]
    public async Task FlushOutbox_RespectsLimit_And_DoesNotSkipNotDueHead()
    {
        using var temp = new TempDir();
        using var ledger = NewLedger(temp);
        var clock = new FixedClock(new DateTimeOffset(2030, 3, 1, 0, 0, 0, TimeSpan.Zero));
        var m1 = NewEventMessage();
        var m2 = NewEventMessage();
        var m3 = NewEventMessage();
        ledger.EnqueueOutbox(m1, 0);
        ledger.EnqueueOutbox(m2, 0);
        ledger.EnqueueOutbox(m3, 0);
        var fake = new FakeTransport
        {
            OnRequest = (_, _, _, _, _) => Task.FromResult(JsonResponse(200, "{\"success\":true}")),
        };
        using var cloud = new CloudLink(NewConfig(), ledger, fake, clock);

        var one = await cloud.FlushOutboxAsync(limit: 1);
        Assert.Equal(1, one.Sent);
        Assert.Equal(0, one.Failed);
        Assert.Equal(2, one.Pending);
        Assert.Null(one.NextWait);
        var first = fake.Requests.Single();
        Assert.Equal(m1.MessageId, ParseJson(first.Body)["id"]!.GetValue<string>());
        Assert.Equal(0, ledger.GetOutbox(m2.MessageId)!.SentAt);

        var zero = await cloud.FlushOutboxAsync(limit: 0);
        Assert.Equal(1, zero.Sent);
        Assert.Equal(1, zero.Pending);
        Assert.Equal(2, fake.Requests.Count);
        Assert.Equal(m2.MessageId, ParseJson(fake.Requests[1].Body)["id"]!.GetValue<string>());

        var rest = await cloud.FlushOutboxAsync(limit: 100);
        Assert.Equal(1, rest.Sent);
        Assert.Equal(0, rest.Pending);
        Assert.Equal(m3.MessageId, ParseJson(fake.Requests[2].Body)["id"]!.GetValue<string>());

        using var temp2 = new TempDir();
        using var ledger2 = NewLedger(temp2);
        var clock2 = new FixedClock(new DateTimeOffset(2030, 3, 2, 0, 0, 0, TimeSpan.Zero));
        var b1 = NewEventMessage();
        var b2 = NewEventMessage();
        ledger2.EnqueueOutbox(b1, clock2.EpochSeconds + 10.0);
        ledger2.EnqueueOutbox(b2, 0);
        var fake2 = new FakeTransport
        {
            OnRequest = (_, _, _, _, _) => Task.FromResult(JsonResponse(200, "{\"success\":true}")),
        };
        using var cloud2 = new CloudLink(NewConfig(), ledger2, fake2, clock2);

        var blocked = await cloud2.FlushOutboxAsync();
        Assert.Equal(0, blocked.Sent);
        Assert.Equal(0, blocked.Failed);
        Assert.Equal(2, blocked.Pending);
        Assert.True(blocked.NextWait.HasValue);
        Assert.InRange(blocked.NextWait!.Value, 10.0 - 1e-6, 10.0 + 1e-6);
        Assert.Empty(fake2.Requests);
        Assert.Equal(0, ledger2.GetOutbox(b2.MessageId)!.SentAt);
    }

    [Fact]
    public async Task FlushOutbox_CorruptPayload_CountsFailure_AndUpdatesAttempt()
    {
        using var temp = new TempDir();
        using var ledger = NewLedger(temp);
        var clock = new FixedClock(new DateTimeOffset(2030, 4, 1, 0, 0, 0, TimeSpan.Zero));
        var bad = NewEventMessage();
        var good = NewEventMessage();
        ledger.EnqueueOutbox(bad, 0);
        ledger.EnqueueOutbox(good, 0);
        CorruptOutboxPayload(ledger.Path, bad.MessageId, "{broken");
        var fake = new FakeTransport
        {
            OnRequest = (_, _, _, _, _) => Task.FromResult(JsonResponse(200, "{\"success\":true}")),
        };
        using var cloud = new CloudLink(NewConfig(), ledger, fake, clock);
        var now = clock.EpochSeconds;

        var result = await cloud.FlushOutboxAsync();

        Assert.Equal(0, result.Sent);
        Assert.Equal(1, result.Failed);
        Assert.Equal(2, result.Pending);
        Assert.NotEqual("", result.LastError);
        Assert.True(result.NextWait.HasValue);
        Assert.InRange(result.NextWait!.Value, 1.0 - 1e-6, 1.0 + 1e-6);
        Assert.Empty(fake.Requests);
        var entry = ledger.GetOutbox(bad.MessageId)!;
        Assert.Equal(1, entry.Attempts);
        Assert.InRange(entry.NextAttemptAt, now + 1.0 - 1e-6, now + 1.0 + 1e-6);
        Assert.NotEqual("", entry.LastError);
        Assert.Equal(0, ledger.GetOutbox(good.MessageId)!.Attempts);
    }

    // ------------------------------------------------------------------ 下载 URL 校验

    [Fact]
    public void ResolveDownloadUrl_AcceptsSameOriginRelativeAndNormalized()
    {
        using var temp = new TempDir();
        using var ledger = NewLedger(temp);
        var fake = new FakeTransport();
        using var cloud = new CloudLink(NewConfig(apiUrl: "https://api.example.com:8443"), ledger, fake);

        Assert.Equal("https://api.example.com:8443/api/download/x?t=abc", cloud.ResolveDownloadUrl("/api/download/x?t=abc"));
        Assert.Equal("https://api.example.com:8443/api/download/x?t=abc", cloud.ResolveDownloadUrl("  /api/download/x?t=abc  "));
        Assert.Equal("https://API.EXAMPLE.COM:8443/d/x", cloud.ResolveDownloadUrl("https://API.EXAMPLE.COM:8443/d/x"));
        Assert.Equal("https://api.example.com:8443", cloud.ResolveDownloadUrl("https://api.example.com:8443"));
        Assert.Equal("https://api.example.com:8443/api/download/x", new CloudLink(NewConfig(apiUrl: "https://api.example.com:8443/"), ledger, fake)
            .ResolveDownloadUrl("/api/download/x"));

        using var cloudHttp = new CloudLink(NewConfig(apiUrl: "http://api.example.com"), ledger, fake);
        Assert.Equal("http://api.example.com/api/download/x", cloudHttp.ResolveDownloadUrl("/api/download/x"));
        Assert.Equal("http://api.example.com:80/x", cloudHttp.ResolveDownloadUrl("http://api.example.com:80/x"));
        Assert.Equal("http://API.EXAMPLE.COM/x", cloudHttp.ResolveDownloadUrl("http://API.EXAMPLE.COM/x"));
        // Python 口径：只要求 http/https + 主机 + 有效端口一致（同端口不同 scheme 也接受）
        Assert.Equal("https://api.example.com:80/x", cloudHttp.ResolveDownloadUrl("https://api.example.com:80/x"));

        using var cloudHttps = new CloudLink(NewConfig(apiUrl: "https://api.example.com"), ledger, fake);
        Assert.Equal("https://api.example.com:443/x", cloudHttps.ResolveDownloadUrl("https://api.example.com:443/x"));
        Assert.Equal("https://api.example.com/x", cloudHttps.ResolveDownloadUrl("https://api.example.com/x"));
    }

    [Fact]
    public void ResolveDownloadUrl_RejectsMissingEmptyAndOtherOrigins()
    {
        using var temp = new TempDir();
        using var ledger = NewLedger(temp);
        var fake = new FakeTransport();
        using var cloud = new CloudLink(NewConfig(apiUrl: "https://api.example.com:8443"), ledger, fake);

        foreach (var empty in new[] { "", "   ", "\t\n" })
        {
            var ex = Assert.Throws<CloudException>(() => cloud.ResolveDownloadUrl(empty));
            Assert.Equal("DOWNLOAD_URL_MISSING", ex.Code);
            Assert.False(ex.Retryable);
            Assert.Contains("download_url", ex.Message);
        }

        foreach (var bad in new[]
        {
            "//evil.com/x",
            "http://evil.com/x",
            "https://evil.com:8443/x",
            "https://api.example.com:8444/x",
            "https://api.example.com/x",
            "ftp://api.example.com:8443/x",
            "file:///C:/windows/win.ini",
            "https://user:pass" + "@" + "api.example.com:8443/x",
            "https://user" + "@" + "api.example.com:8443/x",
            "https://api.example.com.evil.com:8443/x",
            "https://api.example.com" + "@" + "evil.com:8443/x",
            "api/download/x",
            "../api/download/x",
            "javascript:alert(1)",
        })
        {
            var ex = Assert.Throws<CloudException>(() => cloud.ResolveDownloadUrl(bad));
            Assert.False(ex.Retryable);
            Assert.Contains("拒绝下载", ex.Message);
        }

        using var cloudPlainHttp = new CloudLink(NewConfig(apiUrl: "http://api.example.com"), ledger, fake);
        var schemeMismatch = Assert.Throws<CloudException>(() => cloudPlainHttp.ResolveDownloadUrl("https://api.example.com/x"));
        Assert.False(schemeMismatch.Retryable);
        var portMismatch = Assert.Throws<CloudException>(() => cloudPlainHttp.ResolveDownloadUrl("http://api.example.com:8080/x"));
        Assert.False(portMismatch.Retryable);
        Assert.Equal("", portMismatch.Code);
    }

    // ------------------------------------------------------------------ 下载

    [Fact]
    public async Task DownloadToFileAsync_Success_ComputesHashes_AndSendsTokenlessHeaders()
    {
        using var temp = new TempDir();
        using var ledger = NewLedger(temp);
        var config = NewConfig();
        var content = new byte[150_000];
        for (var i = 0; i < content.Length; i++)
        {
            content[i] = (byte)(i * 37 % 251);
        }
        var sha = Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();
        var md5 = Convert.ToHexString(MD5.HashData(content)).ToLowerInvariant();
        var fake = new FakeTransport
        {
            OnDownload = (_, path, _, _, _) =>
            {
                File.WriteAllBytes(path, content);
                return Task.FromResult(new CloudDownloadResult(200, content.Length));
            },
        };
        using var cloud = new CloudLink(config, ledger, fake);
        var destination = Path.Combine(temp.Path, "nested", "dir", "file.pdf");

        var info = await cloud.DownloadToFileAsync(
            "/api/download/x?t=sig",
            destination,
            maxBytes: 1_000_000,
            expectedSha256: "  " + sha.ToUpperInvariant() + " ",
            expectedMd5: md5.ToUpperInvariant());

        Assert.Equal(destination, info.Path);
        Assert.Equal(content.Length, info.Bytes);
        Assert.Equal(sha, info.Sha256);
        Assert.Equal(md5, info.Md5);
        Assert.Equal(64, info.Sha256.Length);
        Assert.Equal(32, info.Md5.Length);
        Assert.Equal(content, File.ReadAllBytes(destination));
        Assert.Empty(PartFiles(Path.GetDirectoryName(destination)!));
        Assert.Empty(fake.Requests);

        var download = fake.Downloads.Single();
        Assert.Equal("http://127.0.0.1:5000/api/download/x?t=sig", download.Url);
        Assert.Equal(1_000_000L, download.MaxBytes);
        Assert.NotEqual(destination, download.DestinationPath);
        Assert.Contains(".part-", Path.GetFileName(download.DestinationPath));
        Assert.Equal(Path.GetDirectoryName(destination), Path.GetDirectoryName(download.DestinationPath));
        Assert.Equal(2, download.Headers.Count);
        Assert.Equal("application/octet-stream, */*", download.Headers["Accept"]);
        Assert.Equal("hn-station/0.2.0-t4 (dry-run)", download.Headers["User-Agent"]);
        Assert.False(download.Headers.ContainsKey("X-Printer-Token"));
        Assert.False(download.Headers.ContainsKey("X-Station-API"));
        Assert.False(download.Headers.ContainsKey("X-Station-Id"));
    }

    [Fact]
    public async Task DownloadToFileAsync_Sha256Mismatch_FailsNonRetryable_KeepsOldDestination_NoParts()
    {
        using var temp = new TempDir();
        using var ledger = NewLedger(temp);
        var destination = Path.Combine(temp.Path, "target.pdf");
        await File.WriteAllTextAsync(destination, "OLD-CONTENT");
        var content = Encoding.UTF8.GetBytes("fresh download bytes");
        var fake = new FakeTransport
        {
            OnDownload = (_, tmp, _, _, _) =>
            {
                File.WriteAllBytes(tmp, content);
                return Task.FromResult(new CloudDownloadResult(200, content.Length));
            },
        };
        using var cloud = new CloudLink(NewConfig(), ledger, fake);

        var ex = await Assert.ThrowsAsync<CloudException>(() => cloud.DownloadToFileAsync(
            "/api/download/x",
            destination,
            maxBytes: 100_000,
            expectedSha256: new string('0', 64)));

        Assert.Equal("SHA256_MISMATCH", ex.Code);
        Assert.False(ex.Retryable);
        Assert.Equal("OLD-CONTENT", await File.ReadAllTextAsync(destination));
        Assert.Empty(PartFiles(temp.Path));

        var shortHash = await Assert.ThrowsAsync<CloudException>(() => cloud.DownloadToFileAsync(
            "/api/download/x",
            destination,
            maxBytes: 100_000,
            expectedSha256: "abc"));
        Assert.Equal("SHA256_MISMATCH", shortHash.Code);
        Assert.False(shortHash.Retryable);
        Assert.Equal("OLD-CONTENT", await File.ReadAllTextAsync(destination));
        Assert.Empty(PartFiles(temp.Path));
        Assert.Equal(2, fake.Downloads.Count);
    }

    [Fact]
    public async Task DownloadToFileAsync_Md5Mismatch_FailsNonRetryable_KeepsOldDestination_NoParts()
    {
        using var temp = new TempDir();
        using var ledger = NewLedger(temp);
        var destination = Path.Combine(temp.Path, "target.pdf");
        await File.WriteAllTextAsync(destination, "OLD-CONTENT");
        var content = Encoding.UTF8.GetBytes("fresh download bytes");
        var sha = Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();
        var fake = new FakeTransport
        {
            OnDownload = (_, tmp, _, _, _) =>
            {
                File.WriteAllBytes(tmp, content);
                return Task.FromResult(new CloudDownloadResult(200, content.Length));
            },
        };
        using var cloud = new CloudLink(NewConfig(), ledger, fake);

        var ex = await Assert.ThrowsAsync<CloudException>(() => cloud.DownloadToFileAsync(
            "/api/download/x",
            destination,
            maxBytes: 100_000,
            expectedSha256: sha,
            expectedMd5: new string('f', 32)));

        Assert.Equal("MD5_MISMATCH", ex.Code);
        Assert.False(ex.Retryable);
        Assert.Equal("OLD-CONTENT", await File.ReadAllTextAsync(destination));
        Assert.Empty(PartFiles(temp.Path));
    }

    [Fact]
    public async Task DownloadToFileAsync_EmptyMissingOrOversize_FailWithoutLeavingFiles()
    {
        using var temp = new TempDir();
        using var ledger = NewLedger(temp);
        var fake = new FakeTransport();
        using var cloud = new CloudLink(NewConfig(), ledger, fake);

        fake.OnDownload = (_, tmp, _, _, _) =>
        {
            File.WriteAllBytes(tmp, Array.Empty<byte>());
            return Task.FromResult(new CloudDownloadResult(200, 0));
        };
        var emptyDestination = Path.Combine(temp.Path, "empty.bin");
        var exEmpty = await Assert.ThrowsAsync<CloudException>(() => cloud.DownloadToFileAsync("/api/download/x", emptyDestination));
        Assert.Equal("EMPTY_DOWNLOAD", exEmpty.Code);
        Assert.False(exEmpty.Retryable);
        Assert.False(File.Exists(emptyDestination));
        Assert.Empty(PartFiles(temp.Path));

        fake.OnDownload = (_, _, _, _, _) => Task.FromResult(new CloudDownloadResult(200, 0));
        var missingDestination = Path.Combine(temp.Path, "missing.bin");
        var exMissing = await Assert.ThrowsAsync<CloudException>(() => cloud.DownloadToFileAsync("/api/download/x", missingDestination));
        Assert.False(exMissing.Retryable);
        Assert.False(File.Exists(missingDestination));
        Assert.Empty(PartFiles(temp.Path));

        fake.OnDownload = (_, tmp, _, _, _) =>
        {
            File.WriteAllBytes(tmp, new byte[101]);
            return Task.FromResult(new CloudDownloadResult(200, 101));
        };
        var bigDestination = Path.Combine(temp.Path, "big.bin");
        await File.WriteAllTextAsync(bigDestination, "OLD");
        var exBig = await Assert.ThrowsAsync<CloudException>(() => cloud.DownloadToFileAsync(
            "/api/download/x",
            bigDestination,
            maxBytes: 100));
        Assert.Equal("DOWNLOAD_TOO_LARGE", exBig.Code);
        Assert.False(exBig.Retryable);
        Assert.Equal("OLD", await File.ReadAllTextAsync(bigDestination));
        Assert.Empty(PartFiles(temp.Path));
    }

    [Fact]
    public async Task DownloadToFileAsync_Non2xx_ParsesErrorAndUsesStatusRetryability()
    {
        using var temp = new TempDir();
        using var ledger = NewLedger(temp);
        var fake = new FakeTransport();
        using var cloud = new CloudLink(NewConfig(), ledger, fake);
        var destination = Path.Combine(temp.Path, "file.bin");
        await File.WriteAllTextAsync(destination, "OLD");

        fake.OnDownload = (_, _, _, _, _) => Task.FromResult(new CloudDownloadResult(
            404,
            0,
            "{\"code\":\"NOT_FOUND\",\"message\":\"missing file\"}"));
        var ex404 = await Assert.ThrowsAsync<CloudException>(() => cloud.DownloadToFileAsync("/api/download/x", destination));
        Assert.Equal(404, ex404.Status!.Value);
        Assert.Equal("NOT_FOUND", ex404.Code);
        Assert.False(ex404.Retryable);
        Assert.Contains("下载文件 HTTP 404", ex404.Message);
        Assert.Contains("missing file", ex404.Message);
        Assert.Equal("OLD", await File.ReadAllTextAsync(destination));
        Assert.Empty(PartFiles(temp.Path));

        fake.OnDownload = (_, _, _, _, _) => Task.FromResult(new CloudDownloadResult(503, 0, "<html>busy</html>"));
        var ex503 = await Assert.ThrowsAsync<CloudException>(() => cloud.DownloadToFileAsync("/api/download/x", destination));
        Assert.Equal(503, ex503.Status!.Value);
        Assert.Equal("", ex503.Code);
        Assert.True(ex503.Retryable);
        Assert.Equal("下载文件 HTTP 503", ex503.Message);
        Assert.Equal("OLD", await File.ReadAllTextAsync(destination));
        Assert.Empty(PartFiles(temp.Path));

        fake.OnDownload = (_, _, _, _, _) => Task.FromResult(new CloudDownloadResult(302, 0, null));
        var ex302 = await Assert.ThrowsAsync<CloudException>(() => cloud.DownloadToFileAsync("/api/download/x", destination));
        Assert.Equal(302, ex302.Status!.Value);
        Assert.False(ex302.Retryable);
        Assert.Equal("OLD", await File.ReadAllTextAsync(destination));
        Assert.Empty(PartFiles(temp.Path));
    }

    [Fact]
    public async Task DownloadToFileAsync_TransportFailures_CleanTemp_AndWrapAppropriately()
    {
        using var temp = new TempDir();
        using var ledger = NewLedger(temp);
        var destination = Path.Combine(temp.Path, "target.pdf");
        await File.WriteAllTextAsync(destination, "OLD");
        var fake = new FakeTransport();
        using var cloud = new CloudLink(NewConfig(), ledger, fake);

        // 传输层抛 CloudException（如下载超限）→ 原样传播并清理临时文件
        var limitEx = new CloudException("下载文件超过上限", 413, "DOWNLOAD_TOO_LARGE", retryable: false);
        fake.OnDownload = (_, tmp, _, _, _) =>
        {
            File.WriteAllBytes(tmp, new byte[100]);
            return Task.FromException<CloudDownloadResult>(limitEx);
        };
        var actual = await Assert.ThrowsAsync<CloudException>(() => cloud.DownloadToFileAsync(
            "/api/download/x",
            destination,
            maxBytes: 10));
        Assert.Same(limitEx, actual);
        Assert.Equal("OLD", await File.ReadAllTextAsync(destination));
        Assert.Empty(PartFiles(temp.Path));

        // 传输层抛网络异常 → 包装为可重试 CloudException
        var ioEx = new HttpRequestException("connection reset");
        fake.OnDownload = async (_, tmp, _, _, _) =>
        {
            await File.WriteAllBytesAsync(tmp, new byte[] { 1, 2, 3 });
            throw ioEx;
        };
        var wrapped = await Assert.ThrowsAsync<CloudException>(() => cloud.DownloadToFileAsync(
            "/api/download/x",
            destination,
            maxBytes: 1000));
        Assert.True(wrapped.Retryable);
        Assert.Null(wrapped.Status);
        Assert.Contains("网络失败", wrapped.Message);
        Assert.Same(ioEx, wrapped.InnerException);
        Assert.Equal("OLD", await File.ReadAllTextAsync(destination));
        Assert.Empty(PartFiles(temp.Path));

        // 外部取消 → 原样抛 OperationCanceledException 并清理临时文件
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        fake.OnDownload = async (_, tmp, _, _, ct) =>
        {
            await File.WriteAllBytesAsync(tmp, new byte[] { 1, 2, 3 }, CancellationToken.None);
            ct.ThrowIfCancellationRequested();
            return new CloudDownloadResult(200, 3);
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cloud.DownloadToFileAsync(
            "/api/download/x",
            destination,
            maxBytes: 1000,
            ct: cts.Token));
        Assert.Equal("OLD", await File.ReadAllTextAsync(destination));
        Assert.Empty(PartFiles(temp.Path));
    }

    // ------------------------------------------------------------------ CloudLink 生命周期 / 传输层所有权

    [Fact]
    public void CloudLink_InjectedTransport_NotDisposed_AndPropertiesExposed()
    {
        using var temp = new TempDir();
        using var ledger = NewLedger(temp);
        var config = NewConfig();
        var fake = new FakeTransport();

        var cloud = new CloudLink(config, ledger, fake);
        Assert.Same(config, cloud.Config);
        Assert.Same(ledger, cloud.Ledger);
        cloud.Close();
        cloud.Dispose();
        cloud.Close();

        Assert.Equal(0, fake.DisposeCount);
    }

    [Fact]
    public async Task CloudLink_DefaultTransports_OwnedTimeouts_AndDisposedAfterClose()
    {
        using var temp = new TempDir();
        using var ledger = NewLedger(temp);
        var flags = BindingFlags.Instance | BindingFlags.NonPublic;

        var cloud = new CloudLink(NewConfig(httpTimeoutSeconds: 10.0), ledger);
        try
        {
            var control = Assert.IsType<HttpCloudTransport>(typeof(CloudLink).GetField("_transport", flags)!.GetValue(cloud));
            var download = Assert.IsType<HttpCloudTransport>(typeof(CloudLink).GetField("_downloadTransport", flags)!.GetValue(cloud));
            Assert.NotSame(control, download);
            Assert.Equal(TimeSpan.FromSeconds(10), control.Timeout);
            Assert.Equal(TimeSpan.FromSeconds(120), download.Timeout);
            Assert.True((bool)typeof(CloudLink).GetField("_ownsTransport", flags)!.GetValue(cloud)!);
        }
        finally
        {
            cloud.Close();
            cloud.Close();
        }

        var shortCloud = new CloudLink(NewConfig(httpTimeoutSeconds: 3.0), ledger);
        try
        {
            var control = Assert.IsType<HttpCloudTransport>(typeof(CloudLink).GetField("_transport", flags)!.GetValue(shortCloud));
            var download = Assert.IsType<HttpCloudTransport>(typeof(CloudLink).GetField("_downloadTransport", flags)!.GetValue(shortCloud));
            Assert.Equal(TimeSpan.FromSeconds(3), control.Timeout);
            Assert.Equal(TimeSpan.FromSeconds(120), download.Timeout);
        }
        finally
        {
            shortCloud.Close();
        }

        // 关闭后控制通道拒绝请求（不触网）
        var closedCloud = new CloudLink(NewConfig(httpTimeoutSeconds: 1.0), ledger);
        closedCloud.Close();
        var ex = await Assert.ThrowsAsync<CloudException>(() => closedCloud.PullAsync());
        Assert.True(ex.Retryable);
    }

    // ------------------------------------------------------------------ 真实 HttpCloudTransport（本地最小 HTTP 服务）

    [Fact]
    public async Task HttpCloudTransport_RequestAsync_PostsBodyAndHeaders_AndReturnsResponse()
    {
        using var server = new MiniHttpServer(request =>
        {
            if (request.Target == "/echo?x=1")
            {
                return new MiniResponse
                {
                    Status = 200,
                    Body = Encoding.UTF8.GetBytes("{\"success\":true}"),
                    Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["Content-Type"] = "application/json; charset=utf-8",
                    },
                };
            }
            return new MiniResponse { Status = 404, Body = Encoding.UTF8.GetBytes("{}") };
        });
        using var transport = new HttpCloudTransport(5.0);
        var payload = Encoding.UTF8.GetBytes("{\"a\":1}");
        var headers = new Dictionary<string, string>
        {
            ["Accept"] = "application/json",
            ["X-Station-API"] = "1",
            ["X-Printer-Token"] = "test-token",
            ["X-Station-Id"] = "STATION-TEST-001",
            ["User-Agent"] = "hn-station/0.2.0-t4 (dry-run)",
            ["Content-Type"] = "application/json; charset=utf-8",
        };

        var response = await transport.RequestAsync("post", server.BaseUrl + "/echo?x=1", headers, payload);

        Assert.Equal(200, response.Status);
        Assert.Equal("{\"success\":true}", Encoding.UTF8.GetString(response.Body));
        Assert.NotNull(response.Headers);
        var request = server.Requests.Single();
        Assert.Equal("POST", request.Method);
        Assert.Equal("/echo?x=1", request.Target);
        Assert.Equal(payload, request.Body);
        Assert.Equal("1", request.Headers["X-Station-API"]);
        Assert.Equal("test-token", request.Headers["X-Printer-Token"]);
        Assert.Equal("STATION-TEST-001", request.Headers["X-Station-Id"]);
        Assert.Equal("application/json; charset=utf-8", request.Headers["Content-Type"]);
        Assert.Equal("hn-station/0.2.0-t4 (dry-run)", request.Headers["User-Agent"]);
        Assert.Equal("application/json", request.Headers["Accept"]);
    }

    [Fact]
    public async Task HttpCloudTransport_DoesNotFollowRedirects()
    {
        using var server = new MiniHttpServer(request =>
        {
            if (request.Target == "/start" || request.Target == "/download-redirect")
            {
                return new MiniResponse
                {
                    Status = 302,
                    Body = Encoding.UTF8.GetBytes(request.Target == "/start" ? "moved" : "moved-download"),
                    Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["Location"] = "/elsewhere",
                    },
                };
            }
            return new MiniResponse { Status = 200, Body = Encoding.UTF8.GetBytes("should-not-be-requested") };
        });
        using var transport = new HttpCloudTransport(5.0);

        var response = await transport.RequestAsync("GET", server.BaseUrl + "/start");
        Assert.Equal(302, response.Status);
        Assert.Equal("moved", Encoding.UTF8.GetString(response.Body));

        using var temp = new TempDir();
        var destination = Path.Combine(temp.Path, "x.bin");
        var download = await transport.DownloadToFileAsync(server.BaseUrl + "/download-redirect", destination, maxBytes: 1000);
        Assert.Equal(302, download.Status);
        Assert.Equal(0, download.Bytes);
        Assert.Equal("moved-download", download.ErrorBody);
        Assert.False(File.Exists(destination));

        var requests = server.Requests;
        Assert.Equal(2, requests.Count);
        Assert.Equal(new[] { "/start", "/download-redirect" }, requests.Select(request => request.Target).ToArray());
        Assert.DoesNotContain(requests, request => request.Target == "/elsewhere");
    }

    [Fact]
    public async Task HttpCloudTransport_DownloadToFileAsync_StreamsFile_WithoutContentLength()
    {
        var content = new byte[150_000];
        for (var i = 0; i < content.Length; i++)
        {
            content[i] = (byte)(i * 31 % 251);
        }
        using var server = new MiniHttpServer(_ => new MiniResponse
        {
            Status = 200,
            Body = content,
            OmitContentLength = true,
            Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Content-Type"] = "application/pdf",
            },
        });
        using var transport = new HttpCloudTransport(5.0);
        using var temp = new TempDir();
        var destination = Path.Combine(temp.Path, "streamed.bin");
        var headers = new Dictionary<string, string>
        {
            ["Accept"] = "application/octet-stream, */*",
            ["User-Agent"] = "hn-station/0.2.0-t4 (dry-run)",
        };

        var result = await transport.DownloadToFileAsync(server.BaseUrl + "/file", destination, headers, maxBytes: 200_000);

        Assert.Equal(200, result.Status);
        Assert.Equal(content.Length, result.Bytes);
        Assert.Equal(content, File.ReadAllBytes(destination));
        var request = server.Requests.Single();
        Assert.Equal("GET", request.Method);
        Assert.Equal("/file", request.Target);
        Assert.Equal("application/octet-stream, */*", request.Headers["Accept"]);
        Assert.Equal("hn-station/0.2.0-t4 (dry-run)", request.Headers["User-Agent"]);
        Assert.False(request.Headers.ContainsKey("X-Printer-Token"));
    }

    [Fact]
    public async Task HttpCloudTransport_DownloadToFileAsync_RejectsDeclaredAndStreamedOverLimit()
    {
        var declared = new byte[1000];
        var streamed = new byte[200_000];
        using var server = new MiniHttpServer(request => request.Target == "/declared"
            ? new MiniResponse { Status = 200, Body = declared }
            : new MiniResponse { Status = 200, Body = streamed, OmitContentLength = true });
        using var transport = new HttpCloudTransport(5.0);
        using var temp = new TempDir();

        var declaredDestination = Path.Combine(temp.Path, "declared.bin");
        var exDeclared = await Assert.ThrowsAsync<CloudException>(() => transport.DownloadToFileAsync(
            server.BaseUrl + "/declared",
            declaredDestination,
            maxBytes: 100));
        Assert.False(exDeclared.Retryable);
        Assert.Equal("DOWNLOAD_TOO_LARGE", exDeclared.Code);
        Assert.Equal(413, exDeclared.Status!.Value);
        Assert.False(File.Exists(declaredDestination));
        Assert.Empty(PartFiles(temp.Path));

        var streamedDestination = Path.Combine(temp.Path, "streamed.bin");
        var exStreamed = await Assert.ThrowsAsync<CloudException>(() => transport.DownloadToFileAsync(
            server.BaseUrl + "/streamed",
            streamedDestination,
            maxBytes: 64 * 1024));
        Assert.False(exStreamed.Retryable);
        Assert.Equal("DOWNLOAD_TOO_LARGE", exStreamed.Code);
        Assert.Equal(413, exStreamed.Status!.Value);
        Assert.False(File.Exists(streamedDestination));
        Assert.Empty(PartFiles(temp.Path));
    }

    [Fact]
    public async Task HttpCloudTransport_DownloadToFileAsync_Non2xx_ReturnsErrorBodyUpTo16KB()
    {
        const string smallJson = "{\"code\":\"NOT_FOUND\",\"message\":\"missing\"}";
        var hugeBody = Enumerable.Repeat((byte)(byte)'x', 20_000).ToArray();
        using var server = new MiniHttpServer(request => request.Target == "/missing"
            ? new MiniResponse
            {
                Status = 404,
                Body = Encoding.UTF8.GetBytes(smallJson),
                Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["Content-Type"] = "application/json",
                },
            }
            : new MiniResponse { Status = 500, Body = hugeBody });
        using var transport = new HttpCloudTransport(5.0);
        using var temp = new TempDir();

        var missingDestination = Path.Combine(temp.Path, "missing.bin");
        var r1 = await transport.DownloadToFileAsync(server.BaseUrl + "/missing", missingDestination, maxBytes: 1000);
        Assert.Equal(404, r1.Status);
        Assert.Equal(0, r1.Bytes);
        Assert.Equal(smallJson, r1.ErrorBody);
        Assert.False(File.Exists(missingDestination));

        var hugeDestination = Path.Combine(temp.Path, "huge.bin");
        var r2 = await transport.DownloadToFileAsync(server.BaseUrl + "/huge", hugeDestination, maxBytes: 1000);
        Assert.Equal(500, r2.Status);
        Assert.Equal(0, r2.Bytes);
        Assert.NotNull(r2.ErrorBody);
        Assert.Equal(16 * 1024, r2.ErrorBody!.Length);
        Assert.False(File.Exists(hugeDestination));
    }

    [Fact]
    public async Task HttpCloudTransport_NetworkFailure_ThrowsRetryableCloudException()
    {
        using var server = new MiniHttpServer(_ => new MiniResponse { Abort = true });
        using var transport = new HttpCloudTransport(5.0);

        var ex = await Assert.ThrowsAsync<CloudException>(() => transport.RequestAsync("GET", server.BaseUrl + "/x"));
        Assert.True(ex.Retryable);
        Assert.Null(ex.Status);
        Assert.Contains("网络失败", ex.Message);

        using var temp = new TempDir();
        var destination = Path.Combine(temp.Path, "x.bin");
        var ex2 = await Assert.ThrowsAsync<CloudException>(() => transport.DownloadToFileAsync(
            server.BaseUrl + "/x",
            destination,
            maxBytes: 1000));
        Assert.True(ex2.Retryable);
        Assert.Null(ex2.Status);
        Assert.Contains("网络失败", ex2.Message);
        Assert.False(File.Exists(destination));
    }

    [Fact]
    public async Task HttpCloudTransport_ValidatesArguments_AndDisposeIsIdempotent()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new HttpCloudTransport(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new HttpCloudTransport(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new HttpCloudTransport(double.NaN));
        using var transport = new HttpCloudTransport(5.0);
        using var temp = new TempDir();
        var destination = Path.Combine(temp.Path, "x.bin");

        await Assert.ThrowsAsync<ArgumentException>(() => transport.RequestAsync("", "http://127.0.0.1:1/x"));
        await Assert.ThrowsAsync<ArgumentException>(() => transport.RequestAsync("GET", " "));
        await Assert.ThrowsAsync<ArgumentException>(() => transport.DownloadToFileAsync("ftp://127.0.0.1/x", destination));
        await Assert.ThrowsAsync<ArgumentException>(() => transport.DownloadToFileAsync("http://127.0.0.1/x", ""));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => transport.DownloadToFileAsync(
            "http://127.0.0.1/x",
            destination,
            maxBytes: 0));

        transport.Dispose();
        transport.Dispose();

        var ex = await Assert.ThrowsAsync<CloudException>(() => transport.RequestAsync("GET", "http://127.0.0.1:1/x"));
        Assert.True(ex.Retryable);
        var ex2 = await Assert.ThrowsAsync<CloudException>(() => transport.DownloadToFileAsync("http://127.0.0.1/x", destination));
        Assert.True(ex2.Retryable);
    }

    [Fact]
    public async Task CloudLink_WithRealHttpTransport_PullAndDownload_EndToEnd()
    {
        using var temp = new TempDir();
        using var ledger = NewLedger(temp);
        var content = Encoding.UTF8.GetBytes("pdf-bytes-" + new string('z', 1000));
        using var server = new MiniHttpServer(request =>
        {
            if (request.Target.StartsWith("/api/pull_queued_orders", StringComparison.Ordinal))
            {
                return new MiniResponse
                {
                    Status = 200,
                    Body = Encoding.UTF8.GetBytes("{\"success\":true,\"orders\":[{\"task_id\":\"t1\"}],\"take_orders\":true}"),
                    Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["Content-Type"] = "application/json; charset=utf-8",
                    },
                };
            }
            if (request.Target.StartsWith("/api/download/task-file", StringComparison.Ordinal))
            {
                return new MiniResponse { Status = 200, Body = content };
            }
            return new MiniResponse { Status = 404, Body = Encoding.UTF8.GetBytes("{}") };
        });
        var config = NewConfig(apiUrl: server.BaseUrl, dryRun: false);

        using (var cloud = new CloudLink(config, ledger))
        {
            var pulled = await cloud.PullAsync(limit: 3);
            Assert.Single(pulled.Orders);
            Assert.Equal("t1", pulled.Orders[0]["task_id"]!.GetValue<string>());

            var destination = Path.Combine(temp.Path, "files", "a.bin");
            var info = await cloud.DownloadToFileAsync("/api/download/task-file?t=sig", destination);
            Assert.Equal(content.Length, info.Bytes);
            Assert.Equal(content, File.ReadAllBytes(destination));
            Assert.Empty(PartFiles(Path.GetDirectoryName(destination)!));
        }

        var requests = server.Requests;
        Assert.Equal(2, requests.Count);
        var pullRequest = requests[0];
        Assert.Equal("GET", pullRequest.Method);
        Assert.Equal("/api/pull_queued_orders?client_id=STATION-TEST-001&limit=3", pullRequest.Target);
        Assert.Equal("1", pullRequest.Headers["X-Station-API"]);
        Assert.Equal("test-token-abc", pullRequest.Headers["X-Printer-Token"]);
        Assert.Equal("STATION-TEST-001", pullRequest.Headers["X-Station-Id"]);
        Assert.Equal("hn-station/0.2.0-t4 (single-sided)", pullRequest.Headers["User-Agent"]);
        Assert.Equal("application/json", pullRequest.Headers["Accept"]);

        var downloadRequest = requests[1];
        Assert.Equal("GET", downloadRequest.Method);
        Assert.Equal("/api/download/task-file?t=sig", downloadRequest.Target);
        Assert.Equal("application/octet-stream, */*", downloadRequest.Headers["Accept"]);
        Assert.Equal("hn-station/0.2.0-t4 (single-sided)", downloadRequest.Headers["User-Agent"]);
        Assert.False(downloadRequest.Headers.ContainsKey("X-Printer-Token"));
        Assert.False(downloadRequest.Headers.ContainsKey("X-Station-API"));
        Assert.False(downloadRequest.Headers.ContainsKey("X-Station-Id"));
    }
}
