using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Hn.Backend.Auth;
using Hn.Backend.Data;
using Hn.Backend.Users;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace Hn.Backend.Tests;

/// <summary>
/// M4 缺失 HTTP 路由 / 实时事件 / 站控 / 西图回源 / 移动端状态订正 / file_page 待定页数推送验收。
/// 使用真实 Kestrel + 隔离数据库目录；WebSocket 用 ClientWebSocket。
/// </summary>
public class M4RoutesTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "hn-m4-routes-" + Guid.NewGuid().ToString("N"));
    public M4RoutesTests() => Directory.CreateDirectory(_root);
    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private sealed class FakeWeChat : IWeChatSessionClient
    {
        public Task<WeChatSessionResult> ExchangeAsync(string code, string appId, string appSecret, CancellationToken cancellationToken = default)
            => Task.FromResult(WeChatSessionResult.Success(code.StartsWith("TEST-CODE-", StringComparison.Ordinal) ? code["TEST-CODE-".Length..] : "wx-" + code));
    }

    private sealed class FakeClock : TimeProvider
    {
        public DateTimeOffset UtcNow { get; set; } = new(2026, 12, 29, 15, 40, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => UtcNow;
        public void Advance(TimeSpan delta) => UtcNow += delta;
    }

    private sealed class TestHost : IAsyncDisposable
    {
        public required WebApplication App { get; init; }
        public required HttpClient Http { get; init; }
        public required SqliteConnectionFactory Factory { get; init; }
        public required BackendOptions Options { get; init; }
        public required string BaseAddress { get; init; }
        public async ValueTask DisposeAsync()
        {
            Http.Dispose();
            try { await App.StopAsync(); } catch (ObjectDisposedException) { }
            await App.DisposeAsync();
            SqliteConnection.ClearAllPools();
        }
    }

    private sealed record RawResponse(HttpStatusCode Status, string Text, byte[] Bytes, IReadOnlyDictionary<string, string> Headers)
    {
        public string Header(string name) => Headers.TryGetValue(name, out var value) ? value : "";
    }

    private static BackendOptions BaseOptions(string root) => new()
    {
        DatabasePath = Path.Combine(root, "backend.db"), ConversionLockDirectory = Path.Combine(root, "locks"),
        PricingPath = Path.Combine(root, "pricing.json"), RetentionConfigPath = Path.Combine(root, "retention_config.json"),
        AvatarDirectory = Path.Combine(root, "avatars"), UploadDirectory = Path.Combine(root, "uploads"), FontDirectory = Path.Combine(root, "fonts"),
        PublicBaseUrl = "https://cloud.example.test", LoginTokenSecret = "TEST-LOGIN-SECRET-NOT-REAL-0123456789",
        SuperAdminOpenId = "TEST-SUPER-OPENID", AdminOpenIds = new[] { "TEST-ADMIN-A", "TEST-ADMIN-B" },
        LegacyPrinterToken = "TEST-LEGACY-PRINTER-TOKEN", WeChatAppId = "TEST-WX-APPID", WeChatAppSecret = "TEST-WX-SECRET-NOT-REAL",
        SchedulerEnabled = false, DeviceOnlineTimeoutSeconds = 300,
    };

    private async Task<TestHost> StartAsync(string sub, TimeProvider? clock = null)
    {
        var root = Path.Combine(_root, sub);
        Directory.CreateDirectory(root);
        var options = BaseOptions(root);
        var app = BackendApplication.Create(new[] { "--urls", "http://127.0.0.1:0" }, options, new FakeWeChat(), timeProvider: clock);
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        return new TestHost
        {
            App = app, Http = new HttpClient { BaseAddress = new Uri(address), Timeout = TimeSpan.FromSeconds(30) },
            Factory = app.Services.GetRequiredService<SqliteConnectionFactory>(), Options = options, BaseAddress = address,
        };
    }

    private static async Task<RawResponse> SendRawAsync(TestHost host, HttpMethod method, string path, HttpContent? content = null,
        string? bearer = null, string? printerToken = null, string? clientId = null, bool stationApi = false,
        IReadOnlyDictionary<string, string>? extraHeaders = null)
    {
        using var request = new HttpRequestMessage(method, path) { Content = content };
        if (bearer is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        if (printerToken is not null) request.Headers.TryAddWithoutValidation("X-Printer-Token", printerToken);
        if (clientId is not null) request.Headers.TryAddWithoutValidation("X-Client-Id", clientId);
        if (stationApi) request.Headers.TryAddWithoutValidation("X-Station-API", "1");
        if (extraHeaders is not null)
            foreach (var kv in extraHeaders) request.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
        using var response = await host.Http.SendAsync(request);
        var bytes = await response.Content.ReadAsByteArrayAsync();
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in response.Headers) headers[kv.Key] = string.Join(",", kv.Value);
        foreach (var kv in response.Content.Headers) headers[kv.Key] = string.Join(",", kv.Value);
        return new RawResponse(response.StatusCode, Encoding.UTF8.GetString(bytes), bytes, headers);
    }

    private static async Task<(HttpStatusCode Status, JsonObject Body, RawResponse Raw)> SendAsync(TestHost host, HttpMethod method, string path,
        object? body = null, string? bearer = null, string? printerToken = null, string? clientId = null, bool stationApi = false,
        IReadOnlyDictionary<string, string>? extraHeaders = null)
    {
        HttpContent? content = null;
        if (body is JsonObject jo) content = new StringContent(jo.ToJsonString(), Encoding.UTF8, "application/json");
        else if (body is not null) content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        var raw = await SendRawAsync(host, method, path, content, bearer, printerToken, clientId, stationApi, extraHeaders);
        JsonObject parsed;
        try { parsed = JsonNode.Parse(raw.Text) as JsonObject ?? new JsonObject(); }
        catch (JsonException) { parsed = new JsonObject(); }
        return (raw.Status, parsed, raw);
    }

    private static void Ok((HttpStatusCode Status, JsonObject Body, RawResponse Raw) r)
        => Assert.True(r.Status == HttpStatusCode.OK && r.Body["success"]?.GetValue<bool>() == true, $"期望成功，实际 {r.Status}: {r.Raw.Text}");

    private static void Fail((HttpStatusCode Status, JsonObject Body, RawResponse Raw) r, HttpStatusCode expected, string? contains = null)
    {
        Assert.True(r.Status == expected, $"期望 {expected} 实际 {r.Status}: {r.Raw.Text}");
        Assert.False(r.Body["success"]?.GetValue<bool>() ?? false, r.Raw.Text);
        if (contains is not null) Assert.Contains(contains, r.Body["message"]?.GetValue<string>() ?? r.Raw.Text);
    }

    private static long Long(JsonNode? node)
    {
        if (node is JsonValue value)
        {
            if (value.TryGetValue<long>(out var l)) return l;
            if (value.TryGetValue<int>(out var i)) return i;
        }
        return long.TryParse(node?.ToString() ?? "", out var parsed) ? parsed : 0;
    }

    private static JsonArray NumArray(params long[] values)
        => new(values.Select(v => (JsonNode?)JsonValue.Create(v)).ToArray());

    private static async Task<string> LoginAsync(TestHost host, string openId)
    {
        var body = await SendAsync(host, HttpMethod.Post, "/api/login", new JsonObject { ["code"] = "TEST-CODE-" + openId });
        Ok(body);
        return body.Body["token"]!.GetValue<string>();
    }

    private static async Task<string> IssueDeviceAsync(TestHost host, string clientId, params string[] scopes)
    {
        var service = host.App.Services.GetRequiredService<DeviceTokenService>();
        return (await service.IssueAsync(clientId, "TEST-" + clientId, scopes.Length == 0 ? null : scopes)).Token;
    }

    private static async Task<string> UploadAsync(TestHost host, string bearer, string fileName, byte[] bytes)
    {
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(bytes);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        form.Add(file, "file", fileName);
        var raw = await SendRawAsync(host, HttpMethod.Post, "/api/upload", form, bearer: bearer);
        Assert.Equal(HttpStatusCode.OK, raw.Status);
        var body = JsonNode.Parse(raw.Text) as JsonObject;
        Assert.True(body?["success"]?.GetValue<bool>() == true, raw.Text);
        return body!["file_id"]!.GetValue<string>();
    }

    private static async Task ExecSqlAsync(TestHost host, string sql, Action<SqliteCommand>? configure = null)
    {
        await using var conn = await host.Factory.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        configure?.Invoke(cmd);
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<T> ScalarAsync<T>(TestHost host, string sql, Action<SqliteCommand>? configure = null)
    {
        await using var conn = await host.Factory.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        configure?.Invoke(cmd);
        var value = await cmd.ExecuteScalarAsync();
        if (value is null or DBNull) return default!;
        var target = Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T);
        return (T)Convert.ChangeType(value, target, CultureInfo.InvariantCulture);
    }

    private static async Task<(long OrderId, long TaskId)> SeedOrderTaskAsync(TestHost host, string orderNumber, string taskStatus,
        string operatorClient, string scheduleMode = "now", string duplex = "off", string? orderStatus = null, string stage = "",
        string batchId = "", string targetClient = "", int autoPrint = 1, string fileName = "TEST-file.pdf", bool addClaim = false,
        string? createdAt = null, string? lockedAt = null)
    {
        var created = createdAt ?? "2026-12-29 23:39:00";
        var status = orderStatus ?? taskStatus;
        var locked = lockedAt ?? (taskStatus == "printing" ? "2026-12-29 23:39:50" : "");
        await using var conn = await host.Factory.OpenAsync();
        await using var tx = conn.BeginTransaction(deferred: false);
        long orderId;
        await using (var q = conn.CreateCommand())
        {
            q.Transaction = tx;
            q.CommandText = """
                INSERT INTO orders(file_id, file, copies, status, created_at, openid, duplex, page_count, price_per_page, total_price,
                    order_number, source, auto_print, target_client, schedule_mode, scheduled_at)
                VALUES(NULL, $file, 1, $st, $created, 'TEST-OPENID', $dx, 4, 0.3, 0.3, $num, 'local', $auto, $target, $sched, '');
                SELECT last_insert_rowid();
                """;
            q.Parameters.AddWithValue("$file", fileName);
            q.Parameters.AddWithValue("$st", status);
            q.Parameters.AddWithValue("$created", created);
            q.Parameters.AddWithValue("$dx", duplex);
            q.Parameters.AddWithValue("$num", orderNumber);
            q.Parameters.AddWithValue("$auto", autoPrint);
            q.Parameters.AddWithValue("$target", targetClient);
            q.Parameters.AddWithValue("$sched", scheduleMode);
            orderId = Convert.ToInt64(await q.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
        }
        long taskId;
        await using (var q = conn.CreateCommand())
        {
            q.Transaction = tx;
            q.CommandText = """
                INSERT INTO order_files(order_id, file_id, file_name, copies, duplex, page_count, status, stage, batch_id,
                    operator_client, locked_at, sheets_expected, pass1_done_at, created_at)
                VALUES($oid, '', $name, 1, $dx, 4, $st, $stage, $batch, $op, $locked, 0, '', $created);
                SELECT last_insert_rowid();
                """;
            q.Parameters.AddWithValue("$oid", orderId);
            q.Parameters.AddWithValue("$name", fileName);
            q.Parameters.AddWithValue("$dx", duplex);
            q.Parameters.AddWithValue("$st", taskStatus);
            q.Parameters.AddWithValue("$stage", stage);
            q.Parameters.AddWithValue("$batch", batchId);
            q.Parameters.AddWithValue("$op", operatorClient);
            q.Parameters.AddWithValue("$locked", locked);
            q.Parameters.AddWithValue("$created", created);
            taskId = Convert.ToInt64(await q.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
        }
        if (addClaim && operatorClient.Length > 0)
        {
            await using var q = conn.CreateCommand();
            q.Transaction = tx;
            q.CommandText = "INSERT INTO order_claims(order_file_id, client_id, claimed_at) VALUES($t,$c,$at)";
            q.Parameters.AddWithValue("$t", taskId);
            q.Parameters.AddWithValue("$c", operatorClient);
            q.Parameters.AddWithValue("$at", created);
            await q.ExecuteNonQueryAsync();
        }
        await tx.CommitAsync();
        return (orderId, taskId);
    }

    private static async Task<ClientWebSocket> ConnectWsAsync(TestHost host, string token, string clientId)
    {
        var ws = new ClientWebSocket();
        ws.Options.SetRequestHeader("X-Printer-Token", token);
        ws.Options.SetRequestHeader("X-Client-Id", clientId);
        var baseUri = new Uri(host.BaseAddress);
        var wsUri = new UriBuilder(baseUri) { Scheme = baseUri.Scheme == "https" ? "wss" : "ws", Path = "/ws/printer" }.Uri;
        await ws.ConnectAsync(wsUri, CancellationToken.None);
        return ws;
    }

    private static async Task<JsonObject> ReceiveFrameAsync(ClientWebSocket ws, int timeoutMs = 5000)
    {
        using var cts = new CancellationTokenSource(timeoutMs);
        var buffer = new byte[64 * 1024];
        using var ms = new MemoryStream();
        WebSocketReceiveResult result;
        do
        {
            result = await ws.ReceiveAsync(buffer, cts.Token);
            if (result.MessageType == WebSocketMessageType.Close) throw new InvalidOperationException("WebSocket 已关闭");
            ms.Write(buffer, 0, result.Count);
        } while (!result.EndOfMessage);
        return JsonNode.Parse(Encoding.UTF8.GetString(ms.ToArray())) as JsonObject ?? new JsonObject();
    }

    private static async Task SendWsAsync(ClientWebSocket ws, JsonObject frame)
    {
        var bytes = Encoding.UTF8.GetBytes(frame.ToJsonString());
        await ws.SendAsync(bytes, WebSocketMessageType.Text, true, CancellationToken.None);
    }

    private static async Task<JsonObject> ReceiveUntilAsync(ClientWebSocket ws, string type, int timeoutMs = 5000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (true)
        {
            var remaining = (int)Math.Max(1, (deadline - DateTime.UtcNow).TotalMilliseconds);
            var frame = await ReceiveFrameAsync(ws, remaining);
            if (frame["type"]?.ToString() == type) return frame;
        }
    }

    private static JsonObject? Payload(JsonObject frame) => frame["payload"] as JsonObject ?? frame["data"] as JsonObject;

    [Fact]
    public async Task Mode_and_pause_deferred_http_ws_and_pull_gate()
    {
        var host = await StartAsync("mode");
        await using var _ = host;

        // 无 token → 403；任意有效设备 token 均可（不要求 print scope，也不校验 token client_id 与 body 一致）
        Fail(await SendAsync(host, HttpMethod.Post, "/api/printer/mode", new JsonObject { ["client_id"] = "dev-mode-any", ["accept_orders"] = false }), HttpStatusCode.Forbidden);
        var anyToken = await IssueDeviceAsync(host, "dev-mode-any", "admin");
        var anyMode = await SendAsync(host, HttpMethod.Post, "/api/printer/mode",
            new JsonObject { ["client_id"] = "dev-mode-other", ["accept_orders"] = false, ["pause_source"] = "manual", ["pause_reason"] = "测试" },
            printerToken: anyToken);
        Ok(anyMode);
        Assert.Equal("dev-mode-other", anyMode.Body["client_id"]?.ToString());
        Assert.False(anyMode.Body["accept_orders"]!.GetValue<bool>());
        Assert.True(anyMode.Body["order_paused"]!.GetValue<bool>());
        Assert.True(anyMode.Body["convert_only"]!.GetValue<bool>());

        // legacy token 可用 X-Client-Id 作为 client_id
        var legacy = await SendAsync(host, HttpMethod.Post, "/api/printer/mode", new JsonObject { ["accept_orders"] = false },
            printerToken: "TEST-LEGACY-PRINTER-TOKEN", clientId: "dev-legacy");
        Ok(legacy);
        Assert.Equal("dev-legacy", legacy.Body["client_id"]?.ToString());
        // 非对象 JSON 400 / 缺少模式字段 400 / client_id 无效 400
        var badJson = await SendRawAsync(host, HttpMethod.Post, "/api/printer/mode",
            new StringContent("[]", Encoding.UTF8, "application/json"), printerToken: anyToken);
        Assert.Equal(HttpStatusCode.BadRequest, badJson.Status);
        Fail(await SendAsync(host, HttpMethod.Post, "/api/printer/mode", new JsonObject { ["client_id"] = "dev-mode-any" }, printerToken: anyToken),
            HttpStatusCode.BadRequest, "缺少模式字段");
        Fail(await SendAsync(host, HttpMethod.Post, "/api/printer/mode", new JsonObject { ["accept_orders"] = true }, printerToken: anyToken),
            HttpStatusCode.BadRequest, "client_id");

        var token = await IssueDeviceAsync(host, "dev-mode", "print");
        var mode = await SendAsync(host, HttpMethod.Post, "/api/printer/mode", new JsonObject
        {
            ["client_id"] = "dev-mode", ["accept_orders"] = false, ["convert_worker"] = false,
            ["pause_source"] = "manual", ["pause_reason"] = "纸盒满", ["pause_until"] = "2026-12-31 00:00:00",
        }, printerToken: token);
        Ok(mode);
        Assert.False(mode.Body["accept_orders"]!.GetValue<bool>());
        Assert.False(mode.Body["convert_worker"]!.GetValue<bool>());
        Assert.False(mode.Body["convert_only"]!.GetValue<bool>());
        Assert.Equal("纸盒满", mode.Body["pause_reason"]?.ToString());
        Assert.Equal("2026-12-31 00:00:00", mode.Body["pause_until"]?.ToString());
        var merged = await SendAsync(host, HttpMethod.Post, "/api/printer/mode", new JsonObject { ["client_id"] = "dev-mode", ["convert_worker"] = true }, printerToken: token);
        Ok(merged);
        Assert.False(merged.Body["accept_orders"]!.GetValue<bool>());
        Assert.True(merged.Body["convert_only"]!.GetValue<bool>());
        Assert.Equal("纸盒满", merged.Body["pause_reason"]?.ToString());

        // 模式暂停阻断 pull_queued_orders
        var pullBlocked = await SendAsync(host, HttpMethod.Get, "/api/pull_queued_orders?client_id=dev-mode", printerToken: token);
        Ok(pullBlocked);
        Assert.Equal(0, pullBlocked.Body["count"]!.GetValue<int>());
        Assert.False(pullBlocked.Body["take_orders"]!.GetValue<bool>());
        Assert.True(pullBlocked.Body["order_paused"]!.GetValue<bool>());
        Assert.Empty((pullBlocked.Body["orders"] as JsonArray)!);

        // WebSocket 上报 device_mode_state → 广播且落库
        using var ws = await ConnectWsAsync(host, token, "dev-mode");
        Assert.Equal("connected", (await ReceiveFrameAsync(ws))["type"]?.ToString());
        await SendWsAsync(ws, new JsonObject
        {
            ["type"] = "device_mode_state",
            ["payload"] = new JsonObject { ["accept_orders"] = true, ["convert_worker"] = true, ["pause_reason"] = "" },
        });
        var modeFrame = await ReceiveFrameAsync(ws);
        Assert.Equal("device_mode_state", modeFrame["type"]?.ToString());
        var modePayload = Payload(modeFrame)!;
        Assert.Equal("dev-mode", modePayload["client_id"]?.ToString());
        Assert.True(modePayload["accept_orders"]!.GetValue<bool>());
        Assert.False(modePayload["order_paused"]!.GetValue<bool>());
        Assert.False(modePayload["convert_only"]!.GetValue<bool>());
        var pullOpen = await SendAsync(host, HttpMethod.Get, "/api/pull_queued_orders?client_id=dev-mode", printerToken: token);
        Ok(pullOpen);
        Assert.False(pullOpen.Body["order_paused"]?.GetValue<bool>() ?? false);

        // HTTP pause_deferred：task_ids 数组 + task_id 单值；downloading 且预约非 now → scheduled；清 claim
        var (orderA, taskA) = await SeedOrderTaskAsync(host, "TEST-PD-A", "printing", "dev-mode", scheduleMode: "now", orderStatus: "printing", addClaim: true);
        var (orderB, taskB) = await SeedOrderTaskAsync(host, "TEST-PD-B", "downloading", "dev-mode", scheduleMode: "scheduled", orderStatus: "scheduled", addClaim: true);
        var (orderC, taskC) = await SeedOrderTaskAsync(host, "TEST-PD-C", "downloading", "dev-mode", scheduleMode: "now", orderStatus: "printing", addClaim: true);
        var (_, taskD) = await SeedOrderTaskAsync(host, "TEST-PD-D", "printing", "dev-mode", scheduleMode: "now", orderStatus: "printing");

        var requeue = await SendAsync(host, HttpMethod.Post, "/api/printer/pause_deferred", new JsonObject
        {
            ["client_id"] = "dev-mode", ["task_ids"] = NumArray(taskA), ["task_id"] = taskB, ["reason"] = "测试暂停",
        }, printerToken: token);
        Ok(requeue);
        Assert.Equal(2, requeue.Body["requeued"]!.GetValue<int>());
        var pauseFrame = await ReceiveFrameAsync(ws);
        Assert.Equal("pause_deferred", pauseFrame["type"]?.ToString());
        var pausePayload = Payload(pauseFrame)!;
        Assert.Equal("dev-mode", pausePayload["client_id"]?.ToString());
        Assert.Equal(2, pausePayload["requeued"]!.GetValue<int>());
        Assert.Equal("测试暂停", pausePayload["reason"]?.ToString());
        Assert.Equal(2, (pausePayload["task_ids"] as JsonArray)!.Count);

        Assert.Equal("queued", await ScalarAsync<string>(host, "SELECT status FROM order_files WHERE id=$id", c => c.Parameters.AddWithValue("$id", taskA)));
        Assert.Equal("", await ScalarAsync<string>(host, "SELECT operator_client FROM order_files WHERE id=$id", c => c.Parameters.AddWithValue("$id", taskA)));
        Assert.Equal("", await ScalarAsync<string>(host, "SELECT locked_at FROM order_files WHERE id=$id", c => c.Parameters.AddWithValue("$id", taskA)));
        Assert.Equal(0L, await ScalarAsync<long>(host, "SELECT COUNT(*) FROM order_claims WHERE order_file_id=$id", c => c.Parameters.AddWithValue("$id", taskA)));
        Assert.Equal("queued", await ScalarAsync<string>(host, "SELECT status FROM orders WHERE id=$id", c => c.Parameters.AddWithValue("$id", orderA)));
        Assert.Equal("scheduled", await ScalarAsync<string>(host, "SELECT status FROM order_files WHERE id=$id", c => c.Parameters.AddWithValue("$id", taskB)));
        Assert.Equal(0L, await ScalarAsync<long>(host, "SELECT COUNT(*) FROM order_claims WHERE order_file_id=$id", c => c.Parameters.AddWithValue("$id", taskB)));
        Assert.Equal("scheduled", await ScalarAsync<string>(host, "SELECT status FROM orders WHERE id=$id", c => c.Parameters.AddWithValue("$id", orderB)));
        Assert.Equal("downloading", await ScalarAsync<string>(host, "SELECT status FROM order_files WHERE id=$id", c => c.Parameters.AddWithValue("$id", taskC)));
        Assert.Equal(1L, await ScalarAsync<long>(host, "SELECT COUNT(*) FROM order_claims WHERE order_file_id=$id", c => c.Parameters.AddWithValue("$id", taskC)));
        Assert.Equal("printing", await ScalarAsync<string>(host, "SELECT status FROM orders WHERE id=$id", c => c.Parameters.AddWithValue("$id", orderC)));

        // WS pause_deferred：无 ack，requeued>0 时广播
        await SendWsAsync(ws, new JsonObject { ["type"] = "pause_deferred", ["payload"] = new JsonObject { ["task_ids"] = NumArray(taskD), ["reason"] = "ws暂停" } });
        var wsPause = await ReceiveFrameAsync(ws);
        Assert.Equal("pause_deferred", wsPause["type"]?.ToString());
        Assert.Equal(1, Payload(wsPause)!["requeued"]!.GetValue<int>());
        Assert.Equal("queued", await ScalarAsync<string>(host, "SELECT status FROM order_files WHERE id=$id", c => c.Parameters.AddWithValue("$id", taskD)));
    }

    [Fact]
    public async Task Page_count_result_ws_updates_price_and_file_page_pushes_analyze_event()
    {
        var host = await StartAsync("page");
        await using var _ = host;
        var admin = await LoginAsync(host, "TEST-ADMIN-A");
        var deviceToken = await IssueDeviceAsync(host, "dev-page", "print");
        var fileId = await UploadAsync(host, admin, "TEST-doc.docx", Encoding.UTF8.GetBytes("TEST-DOCX-BYTES"));
        var fileId2 = await UploadAsync(host, admin, "TEST-doc2.docx", Encoding.UTF8.GetBytes("TEST-DOCX-BYTES-2"));

        using var ws = await ConnectWsAsync(host, deviceToken, "dev-page");
        Assert.Equal("connected", (await ReceiveFrameAsync(ws))["type"]?.ToString());

        // file_page 保留原字段并追加 price_pending / pending_analysis，同时推送 analyze_page_count
        var page = await SendAsync(host, HttpMethod.Get, $"/api/file_page/{fileId}?target_client_id=dev-page", bearer: admin);
        Ok(page);
        Assert.True(page.Body.ContainsKey("message"));
        Assert.True(page.Body.ContainsKey("page_count"));
        Assert.True(page.Body.ContainsKey("verified"));
        Assert.True(page.Body.ContainsKey("printer_online"));
        Assert.True(page.Body["price_pending"]!.GetValue<bool>());
        Assert.True(page.Body["pending_analysis"]!.GetValue<bool>());
        var analyzeFrame = await ReceiveFrameAsync(ws);
        Assert.Equal("analyze_page_count", analyzeFrame["type"]?.ToString());
        var analyzePayload = Payload(analyzeFrame)!;
        Assert.Equal(fileId, analyzePayload["file_id"]?.ToString());
        Assert.Equal("TEST-doc.docx", analyzePayload["file_name"]?.ToString());
        Assert.True(analyzePayload["uploader_is_admin"]!.GetValue<bool>());
        Assert.Contains("/api/download/", analyzePayload["download_url"]?.ToString() ?? "");

        // WS page_count_result → ApplyPageCountResultAsync + 广播；价格待定消失
        await SendWsAsync(ws, new JsonObject { ["type"] = "page_count_result", ["payload"] = new JsonObject { ["file_id"] = fileId, ["page_count"] = 3 } });
        var countFrame = await ReceiveFrameAsync(ws);
        Assert.Equal("page_count_result", countFrame["type"]?.ToString());
        Assert.Equal(fileId, Payload(countFrame)!["file_id"]?.ToString());
        Assert.Equal(3, Payload(countFrame)!["page_count"]!.GetValue<int>());
        Assert.Equal(3L, await ScalarAsync<long>(host, "SELECT page_count FROM files WHERE id=$id", c => c.Parameters.AddWithValue("$id", fileId)));
        Assert.Equal(1L, await ScalarAsync<long>(host, "SELECT page_count_verified FROM files WHERE id=$id", c => c.Parameters.AddWithValue("$id", fileId)));
        var pageAfter = await SendAsync(host, HttpMethod.Get, $"/api/file_page/{fileId}", bearer: admin);
        Ok(pageAfter);
        Assert.Equal(3, pageAfter.Body["page_count"]!.GetValue<int>());
        Assert.True(pageAfter.Body["verified"]!.GetValue<bool>());
        Assert.False(pageAfter.Body["price_pending"]!.GetValue<bool>());
        Assert.False(pageAfter.Body["pending_analysis"]!.GetValue<bool>());

        // 无效/越界 page_count 忽略
        await SendWsAsync(ws, new JsonObject { ["type"] = "page_count_result", ["payload"] = new JsonObject { ["file_id"] = fileId, ["page_count"] = 0 } });
        await SendWsAsync(ws, new JsonObject { ["type"] = "page_count_result", ["payload"] = new JsonObject { ["file_id"] = fileId, ["page_count"] = 1_000_001 } });
        await SendWsAsync(ws, new JsonObject { ["type"] = "page_count_result", ["payload"] = new JsonObject { ["file_id"] = fileId, ["page_count"] = 9, ["success"] = false } });
        await Task.Delay(150);
        Assert.Equal(3L, await ScalarAsync<long>(host, "SELECT page_count FROM files WHERE id=$id", c => c.Parameters.AddWithValue("$id", fileId)));

        // 下单后 WS 回报页数 → 订单明细/父单价格回填
        var created = await SendAsync(host, HttpMethod.Post, "/api/submit_order", new JsonObject
        {
            ["duplex"] = "off",
            ["files"] = new JsonArray(new JsonObject { ["file_id"] = fileId2, ["file_name"] = "TEST-doc2.docx", ["copies"] = 1, ["duplex"] = "off" }),
        }, bearer: admin);
        Ok(created);
        var orderId = Long(created.Body["order_id"]);
        Assert.True(orderId > 0, created.Raw.Text);
        var initialPrice = await ScalarAsync<double>(host, "SELECT total_price FROM orders WHERE id=$id", c => c.Parameters.AddWithValue("$id", orderId));
        await SendWsAsync(ws, new JsonObject { ["type"] = "page_count_result", ["payload"] = new JsonObject { ["file_id"] = fileId2, ["page_count"] = 2 } });
        var priceFrame = await ReceiveUntilAsync(ws, "page_count_result");
        Assert.Equal("page_count_result", priceFrame["type"]?.ToString());
        Assert.Equal(2L, await ScalarAsync<long>(host, "SELECT page_count FROM order_files WHERE order_id=$id", c => c.Parameters.AddWithValue("$id", orderId)));
        var finalPrice = await ScalarAsync<double>(host, "SELECT total_price FROM orders WHERE id=$id", c => c.Parameters.AddWithValue("$id", orderId));
        Assert.True(finalPrice > initialPrice, $"initial={initialPrice} final={finalPrice}");
    }

    [Fact]
    public async Task Admin_local_order_thumb_auth_errors_audit_and_path_traversal()
    {
        var host = await StartAsync("thumb");
        await using var _ = host;
        var adminToken = await IssueDeviceAsync(host, "dev-admin", "admin");
        var printToken = await IssueDeviceAsync(host, "dev-print", "print");
        var bearer = await LoginAsync(host, "TEST-ADMIN-A");
        await ExecSqlAsync(host, "INSERT INTO orders(file, copies, status, created_at, order_number) VALUES('TEST-A.pdf',1,'sent','2026-12-29 23:40:00','TEST-LOCAL-1')");

        var jpeg = new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46, 0x00, 0x01, 0xFF, 0xD9 };
        var upload = await SendAsync(host, HttpMethod.Post, "/api/local/order_thumb", new JsonObject
        {
            ["order_number"] = "TEST-LOCAL-1", ["name"] = "TEST-A.pdf", ["page"] = 1, ["data"] = Convert.ToBase64String(jpeg),
        }, printerToken: adminToken);
        Ok(upload);
        Assert.Equal(1, upload.Body["pages"]!.GetValue<int>());

        const string url = "/api/admin/local_order_thumb?order_number=TEST-LOCAL-1&name=TEST-A.pdf";
        Fail(await SendAsync(host, HttpMethod.Get, url), HttpStatusCode.Forbidden);
        Fail(await SendAsync(host, HttpMethod.Get, url, printerToken: printToken), HttpStatusCode.Forbidden);
        Fail(await SendAsync(host, HttpMethod.Get, url, bearer: bearer), HttpStatusCode.Forbidden);
        var hit = await SendAsync(host, HttpMethod.Get, url + "&page=1", printerToken: adminToken);
        Assert.Equal(HttpStatusCode.OK, hit.Status);
        Assert.Equal(jpeg, hit.Raw.Bytes);
        Assert.Equal("cloud", hit.Raw.Header("X-Thumb-Source"));
        Assert.Equal("1", hit.Raw.Header("X-Preview-Page"));
        Assert.Equal("1", hit.Raw.Header("X-Preview-Pages"));
        Assert.Contains("private", hit.Raw.Header("Cache-Control"));
        Assert.Contains("max-age=3600", hit.Raw.Header("Cache-Control"));
        Assert.Equal(1L, await ScalarAsync<long>(host, "SELECT COUNT(*) FROM file_audit WHERE action='local_order_thumb' AND result='ok' AND file_id='TEST-LOCAL-1' AND actor='printer' AND openid='' AND ext='.jpeg'"));

        var pageOut = await SendAsync(host, HttpMethod.Get, url + "&page=2", printerToken: adminToken);
        Assert.Equal(HttpStatusCode.NotFound, pageOut.Status);
        Assert.Equal("page_out_of_range", pageOut.Body["code"]?.ToString());
        Assert.Equal(1, pageOut.Body["pages"]!.GetValue<int>());
        Assert.Contains("第 2 页没有云端缩略图", pageOut.Body["message"]?.ToString());
        Assert.Contains("前 1 页", pageOut.Body["message"]?.ToString());

        var missingThumb = await SendAsync(host, HttpMethod.Get, "/api/admin/local_order_thumb?order_number=TEST-LOCAL-1&name=TEST-Other.pdf", printerToken: adminToken);
        Assert.Equal(HttpStatusCode.NotFound, missingThumb.Status);
        Assert.Equal("thumb_missing", missingThumb.Body["code"]?.ToString());
        var noOrder = await SendAsync(host, HttpMethod.Get, "/api/admin/local_order_thumb?order_number=TEST-NO-ORDER&name=TEST-A.pdf", printerToken: adminToken);
        Assert.Equal(HttpStatusCode.NotFound, noOrder.Status);
        Assert.Equal("order_not_found", noOrder.Body["code"]?.ToString());

        var empty = await SendAsync(host, HttpMethod.Get, "/api/admin/local_order_thumb?order_number=TEST-LOCAL-1", printerToken: adminToken);
        Assert.Equal(HttpStatusCode.BadRequest, empty.Status);
        Assert.Equal("bad_args", empty.Body["code"]?.ToString());
        Assert.Equal("缺少 order_number 或 name", empty.Body["message"]?.ToString());
        foreach (var bad in new[]
                 {
                     "/api/admin/local_order_thumb?order_number=..%2Fevil&name=TEST-A.pdf",
                     "/api/admin/local_order_thumb?order_number=.hidden&name=TEST-A.pdf",
                     "/api/admin/local_order_thumb?order_number=TEST-LOCAL-1&name=a%2Fb.pdf",
                     "/api/admin/local_order_thumb?order_number=TEST-LOCAL-1&name=..%5Cevil.pdf",
                     "/api/admin/local_order_thumb?order_number=TEST-LOCAL-1&name=evil%01.pdf",
                     "/api/admin/local_order_thumb?order_number=TEST-LOCAL-1&name=a..b.pdf",
                 })
        {
            var badResp = await SendAsync(host, HttpMethod.Get, bad, printerToken: adminToken);
            Assert.Equal(HttpStatusCode.BadRequest, badResp.Status);
            Assert.Equal("bad_args", badResp.Body["code"]?.ToString());
        }
    }

    [Fact]
    public async Task Admin_local_order_thumb_rate_limit_180_per_minute()
    {
        var host = await StartAsync("thumb-rate");
        await using var _ = host;
        var adminToken = await IssueDeviceAsync(host, "dev-admin", "admin");
        const string path = "/api/admin/local_order_thumb?order_number=TEST-LOCAL-1&name=TEST-A.pdf";
        for (var i = 0; i < 180; i++)
        {
            var r = await SendAsync(host, HttpMethod.Get, path, printerToken: adminToken);
            Assert.Equal(HttpStatusCode.NotFound, r.Status);
            Assert.NotEqual("rate_limited", r.Body["code"]?.ToString());
        }
        var limited = await SendAsync(host, HttpMethod.Get, path, printerToken: adminToken);
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.Status);
        Assert.Equal("rate_limited", limited.Body["code"]?.ToString());
        Assert.Equal("请求过于频繁，请稍后再试", limited.Body["message"]?.ToString());
    }

    [Fact]
    public async Task Mobile_order_status_auth_core_semantics_nickname_and_print_success_override()
    {
        var host = await StartAsync("mobile-status");
        await using var _ = host;
        var admin = await LoginAsync(host, "TEST-ADMIN-A");
        var user = await LoginAsync(host, "TEST-GUEST-M4");
        await ExecSqlAsync(host, "UPDATE users SET role='user' WHERE openid='TEST-GUEST-M4'");
        await ExecSqlAsync(host, "INSERT INTO users(openid, nickname, updated_at, role) VALUES('TEST-ADMIN-A','测试管理员','2026-12-29 23:40:00','admin') ON CONFLICT(openid) DO UPDATE SET nickname=excluded.nickname, role='admin'");
        var (orderSent, taskSent) = await SeedOrderTaskAsync(host, "TEST-MOB-1", "sent", "", orderStatus: "sent");
        var (_, _) = await SeedOrderTaskAsync(host, "TEST-MOB-2", "printing", "", orderStatus: "printing");
        var (orderPs, taskPs) = await SeedOrderTaskAsync(host, "TEST-MOB-PS", "sent", "dev-print", orderStatus: "sent");

        Fail(await SendAsync(host, HttpMethod.Post, "/api/admin/mobile_order_status", new JsonObject { ["order_id"] = orderSent, ["status"] = "sent" }),
            HttpStatusCode.Unauthorized);
        Fail(await SendAsync(host, HttpMethod.Post, "/api/admin/mobile_order_status", new JsonObject { ["order_id"] = orderSent, ["status"] = "sent" }, bearer: user),
            HttpStatusCode.Forbidden);
        var active = await SendAsync(host, HttpMethod.Post, "/api/admin/mobile_order_status", new JsonObject { ["order_id"] = 2, ["status"] = "sent" }, bearer: admin);
        Fail(active, HttpStatusCode.Conflict);
        var activeMessage = active.Body["message"]?.GetValue<string>() ?? "";
        Assert.Contains("终态", activeMessage);
        Assert.DoesNotContain("*", activeMessage);
        Fail(await SendAsync(host, HttpMethod.Post, "/api/admin/mobile_order_status", new JsonObject { ["order_id"] = orderSent, ["status"] = "printing" }, bearer: admin),
            HttpStatusCode.BadRequest);
        Fail(await SendAsync(host, HttpMethod.Post, "/api/admin/mobile_order_status", new JsonObject { ["order_id"] = 999999, ["status"] = "sent" }, bearer: admin),
            HttpStatusCode.NotFound);
        // 空/非法 body 交给核心返回 400
        Fail(await SendAsync(host, HttpMethod.Post, "/api/admin/mobile_order_status", new JsonObject(), bearer: admin), HttpStatusCode.BadRequest);

        var withBy = await SendAsync(host, HttpMethod.Post, "/api/admin/mobile_order_status",
            new JsonObject { ["order_id"] = orderSent, ["status"] = "sent", ["by"] = "指定操作员" }, bearer: admin);
        Ok(withBy);
        Assert.Equal("指定操作员", withBy.Body["manual_status_by"]?.ToString());
        Assert.False(withBy.Body["notify_devices"]!.GetValue<bool>());

        // 不传 by → 自动填当前登录管理员昵称；canceled 触发 notify_devices=true
        var fixedResp = await SendAsync(host, HttpMethod.Post, "/api/admin/mobile_order_status",
            new JsonObject { ["order_id"] = orderSent, ["status"] = "canceled" }, bearer: admin);
        Ok(fixedResp);
        Assert.Equal( "sent", fixedResp.Body["previous_status"]?.ToString());
        Assert.Equal("canceled", fixedResp.Body["status"]?.ToString());
        Assert.Equal("测试管理员", fixedResp.Body["manual_status_by"]?.ToString());
        Assert.True(fixedResp.Body["notify_devices"]!.GetValue<bool>());
        Assert.False(string.IsNullOrWhiteSpace(fixedResp.Body["manual_status_at"]?.ToString()));
        Assert.Equal("canceled", await ScalarAsync<string>(host, "SELECT status FROM orders WHERE id=$id", c => c.Parameters.AddWithValue("$id", orderSent)));
        Assert.Equal("canceled", await ScalarAsync<string>(host, "SELECT status FROM order_files WHERE id=$id", c => c.Parameters.AddWithValue("$id", taskSent)));
        Assert.Equal("测试管理员", await ScalarAsync<string>(host, "SELECT manual_status_by FROM orders WHERE id=$id", c => c.Parameters.AddWithValue("$id", orderSent)));

        // print_success 设备终裁覆盖人工终态
        var psDevice = await IssueDeviceAsync(host, "dev-print", "print");
        var canceled = await SendAsync(host, HttpMethod.Post, "/api/admin/mobile_order_status",
            new JsonObject { ["order_id"] = orderPs, ["status"] = "canceled", ["by"] = "管理员" }, bearer: admin);
        Ok(canceled);
        using var ws = await ConnectWsAsync(host, psDevice, "dev-print");
        Assert.Equal("connected", (await ReceiveFrameAsync(ws))["type"]?.ToString());
        await SendWsAsync(ws, new JsonObject { ["type"] = "print_success", ["payload"] = new JsonObject { ["task_id"] = taskPs } });
        var ack = await ReceiveFrameAsync(ws);
        Assert.Equal("ack", ack["type"]?.ToString());
        Assert.True(ack["ok"]!.GetValue<bool>());
        Assert.Equal("sent", await ScalarAsync<string>(host, "SELECT status FROM orders WHERE id=$id", c => c.Parameters.AddWithValue("$id", orderPs)));
        Assert.Equal("sent", await ScalarAsync<string>(host, "SELECT status FROM order_files WHERE id=$id", c => c.Parameters.AddWithValue("$id", taskPs)));
        Assert.Equal("", await ScalarAsync<string>(host, "SELECT manual_status_by FROM orders WHERE id=$id", c => c.Parameters.AddWithValue("$id", orderPs)));
    }

    [Fact]
    public async Task Admin_rate_limits_mobile_order_status_and_recent_orders()
    {
        var host = await StartAsync("admin-rate");
        await using var _ = host;
        var admin = await LoginAsync(host, "TEST-ADMIN-B");
        for (var i = 0; i < 60; i++)
        {
            var r = await SendAsync(host, HttpMethod.Get, "/api/admin/recent_orders?limit=5", bearer: admin);
            Assert.Equal(HttpStatusCode.OK, r.Status);
        }
        var recentLimited = await SendAsync(host, HttpMethod.Get, "/api/admin/recent_orders?limit=5", bearer: admin);
        Assert.Equal(HttpStatusCode.TooManyRequests, recentLimited.Status);

        for (var i = 0; i < 30; i++)
        {
            var r = await SendAsync(host, HttpMethod.Post, "/api/admin/mobile_order_status", new JsonObject(), bearer: admin);
            Assert.Equal(HttpStatusCode.BadRequest, r.Status);
        }
        var statusLimited = await SendAsync(host, HttpMethod.Post, "/api/admin/mobile_order_status", new JsonObject(), bearer: admin);
        Assert.Equal(HttpStatusCode.TooManyRequests, statusLimited.Status);
    }

    [Fact]
    public async Task Station_control_auth_list_claim_command_dedupe_ack_and_ttl_expiry()
    {
        var clock = new FakeClock();
        var host = await StartAsync("station-ctl", clock);
        await using var _ = host;
        var admin = await LoginAsync(host, "TEST-ADMIN-A");
        var user = await LoginAsync(host, "TEST-GUEST-ST");
        await ExecSqlAsync(host, "UPDATE users SET role='user' WHERE openid='TEST-GUEST-ST'");
        var printToken = await IssueDeviceAsync(host, "station-console-test", "print");
        var adminDeviceToken = await IssueDeviceAsync(host, "station-admin-dev", "print", "admin");
        var adminOnlyDeviceToken = await IssueDeviceAsync(host, "station-admin-only", "admin");
        await ExecSqlAsync(host, "INSERT INTO devices(client_id, device_name, first_seen, last_seen, claiming) VALUES('station-console-test','控制台','2026-12-29 23:40:00','2026-12-29 23:40:00',0)");
        await ExecSqlAsync(host, "INSERT INTO devices(client_id, device_name, first_seen, last_seen, claiming) VALUES('station-admin-dev','管理设备','2026-12-29 23:40:00','2026-12-29 23:40:00',0)");
        await ExecSqlAsync(host, "INSERT INTO devices(client_id, device_name, first_seen, last_seen, claiming) VALUES('station-admin-only','仅管理','2026-12-29 23:40:00','2026-12-29 23:40:00',0)");
        await ExecSqlAsync(host, "INSERT INTO devices(client_id, device_name, first_seen, last_seen, claiming) VALUES('station-other','另一站点','2026-12-29 23:40:00','2026-12-29 23:40:00',0)");

        // list：无 token 403；普通用户 403；Bearer 管理员 200；设备 list 需 print+admin+头
        var noAuth = await SendAsync(host, HttpMethod.Get, "/api/station/list");
        Assert.Equal(HttpStatusCode.Forbidden, noAuth.Status);
        Assert.Equal("TOKEN_INVALID", noAuth.Body["code"]?.ToString());
        Assert.Equal("1", noAuth.Raw.Header("X-Station-API"));
        Fail(await SendAsync(host, HttpMethod.Get, "/api/station/list", bearer: user), HttpStatusCode.Forbidden);
        var bearerList = await SendAsync(host, HttpMethod.Get, "/api/station/list", bearer: admin);
        Ok(bearerList);
        Assert.Equal("1", bearerList.Raw.Header("X-Station-API"));
        Assert.Contains((bearerList.Body["stations"] as JsonArray)!, s => s?["station_id"]?.ToString() == "station-console-test");
        var printList = await SendAsync(host, HttpMethod.Get, "/api/station/list", printerToken: printToken, stationApi: true);
        Assert.Equal(HttpStatusCode.Forbidden, printList.Status);
        Assert.Equal("TOKEN_INVALID", printList.Body["code"]?.ToString());
        var noHeader = await SendAsync(host, HttpMethod.Get, "/api/station/list", printerToken: adminDeviceToken);
        Assert.Equal(HttpStatusCode.BadRequest, noHeader.Status);
        Assert.Equal("CODE_INVALID", noHeader.Body["code"]?.ToString());
        var devList = await SendAsync(host, HttpMethod.Get, "/api/station/list", printerToken: adminDeviceToken, stationApi: true);
        Ok(devList);
        Assert.Equal("1", devList.Raw.Header("X-Station-API"));

        // claim：strict bool、device_name 类型、站点校验、Bearer/设备通道
        Fail(await SendAsync(host, HttpMethod.Post, "/api/station/claim", new JsonObject { ["station_id"] = "station-console-test", ["enable"] = "true" }, bearer: admin),
            HttpStatusCode.BadRequest, "enable 必须是布尔值");
        Fail(await SendAsync(host, HttpMethod.Post, "/api/station/claim", new JsonObject { ["station_id"] = "station-console-test", ["enable"] = true, ["device_name"] = 12 }, bearer: admin),
            HttpStatusCode.BadRequest, "device_name");
        var unknown = await SendAsync(host, HttpMethod.Post, "/api/station/claim", new JsonObject { ["station_id"] = "station-missing", ["enable"] = true }, bearer: admin);
        Assert.Equal(HttpStatusCode.NotFound, unknown.Status);
        Assert.Equal("STATION_NOT_FOUND", unknown.Body["code"]?.ToString());
        Assert.Contains("未知站点: station-missing", unknown.Body["message"]?.ToString());
        var badId = await SendAsync(host, HttpMethod.Post, "/api/station/claim", new JsonObject { ["station_id"] = "bad id!", ["enable"] = true }, bearer: admin);
        Assert.Equal(HttpStatusCode.BadRequest, badId.Status);
        Assert.Equal("CODE_INVALID", badId.Body["code"]?.ToString());
        var mismatch = await SendAsync(host, HttpMethod.Post, "/api/station/claim", new JsonObject { ["station_id"] = "station-console-test", ["enable"] = true },
            printerToken: adminDeviceToken, stationApi: true);
        Assert.Equal(HttpStatusCode.Forbidden, mismatch.Status);
        Assert.Equal("TOKEN_INVALID", mismatch.Body["code"]?.ToString());
        var claimDeviceNoHeader = await SendAsync(host, HttpMethod.Post, "/api/station/claim", new JsonObject { ["station_id"] = "station-console-test", ["enable"] = true }, printerToken: printToken);
        Assert.Equal(HttpStatusCode.BadRequest, claimDeviceNoHeader.Status);
        Assert.Equal("CODE_INVALID", claimDeviceNoHeader.Body["code"]?.ToString());
        var claim = await SendAsync(host, HttpMethod.Post, "/api/station/claim", new JsonObject { ["station_id"] = "station-console-test", ["enable"] = true, ["device_name"] = "控制台测试" }, bearer: admin);
        Ok(claim);
        Assert.True(claim.Body["claiming"]!.GetValue<bool>());
        Assert.Equal(1, claim.Body["claiming_count"]!.GetValue<int>());
        Assert.Equal("已启用接单", claim.Body["message"]?.ToString());
        Assert.Equal("1", claim.Raw.Header("X-Station-API"));
        Assert.Equal(1L, await ScalarAsync<long>(host, "SELECT claiming FROM devices WHERE client_id='station-console-test'"));
        Assert.Equal(1L, await ScalarAsync<long>(host, "SELECT COUNT(*) FROM stations WHERE id='station-console-test'"));
        // 设备通道（仅 print scope）也可 claim
        var claimByDevice = await SendAsync(host, HttpMethod.Post, "/api/station/claim", new JsonObject { ["enable"] = true },
            printerToken: printToken, stationApi: true);
        Ok(claimByDevice);
        Assert.Equal("station-console-test", claimByDevice.Body["station_id"]?.ToString());

        // command：默认 TTL / 语义去重 / cmd_id 跨站冲突 / 参数校验
        var (orderQ, taskQ) = await SeedOrderTaskAsync(host, "TEST-ST-Q", "queued", "", orderStatus: "queued");
        var cmd1 = await SendAsync(host, HttpMethod.Post, "/api/station/command", new JsonObject
        {
            ["station_id"] = "station-console-test", ["command"] = "start_print", ["task_id"] = taskQ, ["order_id"] = orderQ, ["reason"] = "开始",
        }, bearer: admin);
        Ok(cmd1);
        Assert.False(cmd1.Body["duplicate"]!.GetValue<bool>());
        var cmd1Obj = cmd1.Body["command"] as JsonObject;
        Assert.NotNull(cmd1Obj);
        var startCmdId = cmd1Obj!["cmd_id"]!.GetValue<string>();
        Assert.StartsWith("cmd-", startCmdId);
        Assert.Equal(120, cmd1Obj["ttl_seconds"]!.GetValue<int>());
        Assert.Equal("mobile", cmd1Obj["source"]?.ToString());
        Assert.Equal("pending", cmd1Obj["status"]?.ToString());
        Assert.Equal("开始", cmd1Obj["payload"]?["reason"]?.ToString());
        Assert.Equal("2026-12-29 23:40:00", cmd1Obj["created_at"]?.ToString());
        Assert.Equal("2026-12-29 23:42:00", cmd1Obj["expires_at"]?.ToString());

        var dupByDevice = await SendAsync(host, HttpMethod.Post, "/api/station/command", new JsonObject
        {
            ["command"] = "start_print", ["task_id"] = taskQ, ["order_id"] = orderQ,
        }, printerToken: printToken, stationApi: true);
        Ok(dupByDevice);
        Assert.True(dupByDevice.Body["duplicate"]!.GetValue<bool>());
        Assert.Equal(startCmdId, dupByDevice.Body["command"]!["cmd_id"]?.ToString());
        Assert.Equal(1L, await ScalarAsync<long>(host, "SELECT COUNT(*) FROM station_commands WHERE cmd_id=$c", c => c.Parameters.AddWithValue("$c", startCmdId)));

        Fail(await SendAsync(host, HttpMethod.Post, "/api/station/command", new JsonObject
        {
            ["station_id"] = "station-other", ["command"] = "pause", ["cmd_id"] = startCmdId,
        }, bearer: admin), HttpStatusCode.BadRequest, "cmd_id 已被其他站点占用");

        var flip1 = await SendAsync(host, HttpMethod.Post, "/api/station/command", new JsonObject
        {
            ["station_id"] = "station-console-test", ["command"] = "flip_confirm", ["batch_id"] = "batch-1",
        }, bearer: admin);
        Ok(flip1);
        var flipCmdId = flip1.Body["command"]!["cmd_id"]!.GetValue<string>();
        Assert.Equal(15, flip1.Body["command"]!["ttl_seconds"]!.GetValue<int>());
        var flip2 = await SendAsync(host, HttpMethod.Post, "/api/station/command", new JsonObject
        {
            ["command"] = "flip_confirm", ["batch_id"] = "batch-1",
        }, printerToken: printToken, stationApi: true);
        Ok(flip2);
        Assert.True(flip2.Body["duplicate"]!.GetValue<bool>());
        Assert.Equal(flipCmdId, flip2.Body["command"]!["cmd_id"]?.ToString());

        Fail(await SendAsync(host, HttpMethod.Post, "/api/station/command", new JsonObject { ["station_id"] = "station-console-test", ["command"] = "nope" }, bearer: admin),
            HttpStatusCode.BadRequest, "不支持的 command");
        Fail(await SendAsync(host, HttpMethod.Post, "/api/station/command", new JsonObject { ["station_id"] = "station-console-test", ["command"] = "flip_confirm" }, bearer: admin),
            HttpStatusCode.BadRequest, "batch_id 或 task_id");
        Fail(await SendAsync(host, HttpMethod.Post, "/api/station/command", new JsonObject { ["station_id"] = "station-console-test", ["command"] = "start_print" }, bearer: admin),
            HttpStatusCode.BadRequest, "task_id 或 order_id");
        foreach (var ttlCase in new JsonNode?[] { 0, 181, "30", true })
        {
            var ttlFail = await SendAsync(host, HttpMethod.Post, "/api/station/command", new JsonObject
            {
                ["station_id"] = "station-console-test", ["command"] = "pause", ["ttl_seconds"] = ttlCase,
            }, bearer: admin);
            Assert.Equal(HttpStatusCode.BadRequest, ttlFail.Status);
            Assert.Equal("CODE_INVALID", ttlFail.Body["code"]?.ToString());
        }
        Fail(await SendAsync(host, HttpMethod.Post, "/api/station/command", new JsonObject
        {
            ["station_id"] = "station-console-test", ["command"] = "start_print", ["task_id"] = -1, ["order_id"] = orderQ,
        }, bearer: admin), HttpStatusCode.BadRequest);

        // pause/resume 状态同步 + fault 保留
        var pauseCmd = await SendAsync(host, HttpMethod.Post, "/api/station/command", new JsonObject
        {
            ["station_id"] = "station-console-test", ["command"] = "pause", ["reason"] = "卡纸",
        }, bearer: admin);
        Ok(pauseCmd);
        Assert.Equal("paused", await ScalarAsync<string>(host, "SELECT status FROM stations WHERE id='station-console-test'"));
        Assert.Equal(1L, await ScalarAsync<long>(host, "SELECT paused FROM stations WHERE id='station-console-test'"));
        Assert.Equal("卡纸", await ScalarAsync<string>(host, "SELECT pause_reason FROM stations WHERE id='station-console-test'"));
        var resumeCmd = await SendAsync(host, HttpMethod.Post, "/api/station/command", new JsonObject
        {
            ["station_id"] = "station-console-test", ["command"] = "resume",
        }, bearer: admin);
        Ok(resumeCmd);
        Assert.Equal("online", await ScalarAsync<string>(host, "SELECT status FROM stations WHERE id='station-console-test'"));
        Assert.Equal(0L, await ScalarAsync<long>(host, "SELECT paused FROM stations WHERE id='station-console-test'"));
        await ExecSqlAsync(host, "UPDATE stations SET status='fault' WHERE id='station-console-test'");
        Ok(await SendAsync(host, HttpMethod.Post, "/api/station/command", new JsonObject
        {
            ["station_id"] = "station-console-test", ["command"] = "resume",
        }, bearer: admin));
        Assert.Equal("fault", await ScalarAsync<string>(host, "SELECT status FROM stations WHERE id='station-console-test'"));
        Assert.Equal(0L, await ScalarAsync<long>(host, "SELECT paused FROM stations WHERE id='station-console-test'"));

        // commands GET：仅设备 token + print + 头；limit 校验；pending 列表
        Fail(await SendAsync(host, HttpMethod.Get, "/api/station/commands?station_id=station-console-test", bearer: admin), HttpStatusCode.Forbidden);
        Fail(await SendAsync(host, HttpMethod.Get, "/api/station/commands?station_id=station-console-test", printerToken: adminOnlyDeviceToken, stationApi: true),
            HttpStatusCode.Forbidden);
        var cmdNoHeader = await SendAsync(host, HttpMethod.Get, "/api/station/commands?station_id=station-console-test", printerToken: printToken);
        Assert.Equal(HttpStatusCode.BadRequest, cmdNoHeader.Status);
        var commands = await SendAsync(host, HttpMethod.Get, "/api/station/commands?client_id=station-console-test", printerToken: printToken, stationApi: true);
        Ok(commands);
        Assert.Equal("station-console-test", commands.Body["station_id"]?.ToString());
        Assert.Equal(5, commands.Body["count"]!.GetValue<int>()); // start_print + flip_confirm + pause + resume*2
        Assert.Equal("1", commands.Raw.Header("X-Station-API"));
        foreach (var badLimit in new[] { "0", "51", "abc" })
            Fail(await SendAsync(host, HttpMethod.Get, "/api/station/commands?station_id=station-console-test&limit=" + badLimit, printerToken: printToken, stationApi: true),
                HttpStatusCode.BadRequest);
        Ok(await SendAsync(host, HttpMethod.Get, "/api/station/commands?station_id=station-console-test&limit=50", printerToken: printToken, stationApi: true));

        // ACK 幂等 + 严格 ok bool + 未知命令
        Fail(await SendAsync(host, HttpMethod.Post, "/api/station/command_ack", new JsonObject { ["station_id"] = "station-console-test", ["cmd_id"] = startCmdId, ["ok"] = true }, bearer: admin),
            HttpStatusCode.Forbidden);
        Fail(await SendAsync(host, HttpMethod.Post, "/api/station/command_ack", new JsonObject { ["station_id"] = "station-console-test", ["cmd_id"] = startCmdId, ["ok"] = "true" },
            printerToken: printToken, stationApi: true), HttpStatusCode.BadRequest, "ok 必须是布尔值");
        Fail(await SendAsync(host, HttpMethod.Post, "/api/station/command_ack", new JsonObject { ["station_id"] = "station-console-test", ["ok"] = true },
            printerToken: printToken, stationApi: true), HttpStatusCode.BadRequest);
        Fail(await SendAsync(host, HttpMethod.Post, "/api/station/command_ack", new JsonObject { ["station_id"] = "station-console-test", ["cmd_id"] = "cmd-nope", ["ok"] = true },
            printerToken: printToken, stationApi: true), HttpStatusCode.BadRequest, "未知指令 cmd_id");
        var ack = await SendAsync(host, HttpMethod.Post, "/api/station/command_ack", new JsonObject
        {
            ["station_id"] = "station-console-test", ["cmd_id"] = startCmdId, ["ok"] = true, ["message"] = "已开始",
        }, printerToken: printToken, stationApi: true);
        Ok(ack);
        Assert.Equal("acked", ack.Body["command"]!["status"]?.ToString());
        Assert.Equal("已开始", ack.Body["command"]!["ack_message"]?.ToString());
        Assert.Equal("2026-12-29 23:40:00", ack.Body["command"]!["acked_at"]?.ToString());
        var ackAgain = await SendAsync(host, HttpMethod.Post, "/api/station/command_ack", new JsonObject
        {
            ["station_id"] = "station-console-test", ["cmd_id"] = startCmdId, ["ok"] = false, ["message"] = "改判",
        }, printerToken: printToken, stationApi: true);
        Ok(ackAgain);
        Assert.Equal("acked", ackAgain.Body["command"]!["status"]?.ToString());
        Assert.Equal("已开始", ackAgain.Body["command"]!["ack_message"]?.ToString());

        // TTL 过期：推进 20s，flip_confirm(15s) 自动过期且不再下发；ACK 已过期幂等返回 expired
        clock.Advance(TimeSpan.FromSeconds(20));
        var after = await SendAsync(host, HttpMethod.Get, "/api/station/commands?station_id=station-console-test", printerToken: printToken, stationApi: true);
        Ok(after);
        Assert.Equal(3, after.Body["count"]!.GetValue<int>()); // flip_confirm(15s) 过期；pause + resume*2 仍在
        Assert.Equal("expired", await ScalarAsync<string>(host, "SELECT status FROM station_commands WHERE cmd_id=$c", c => c.Parameters.AddWithValue("$c", flipCmdId)));
        var ackExpired = await SendAsync(host, HttpMethod.Post, "/api/station/command_ack", new JsonObject
        {
            ["station_id"] = "station-console-test", ["cmd_id"] = flipCmdId, ["ok"] = true,
        }, printerToken: printToken, stationApi: true);
        Ok(ackExpired);
        Assert.Equal("expired", ackExpired.Body["command"]!["status"]?.ToString());
    }

    [Fact]
    public async Task Station_list_fields_queue_preview_awaiting_flip_pending_commands_and_pull_gate()
    {
        var clock = new FakeClock();
        var host = await StartAsync("station-list", clock);
        await using var _ = host;
        var admin = await LoginAsync(host, "TEST-ADMIN-B");
        var printToken = await IssueDeviceAsync(host, "station-console-test", "print");
        var adminDeviceToken = await IssueDeviceAsync(host, "station-admin-dev", "print", "admin");
        await ExecSqlAsync(host, "INSERT INTO devices(client_id, device_name, first_seen, last_seen, claiming) VALUES('station-console-test','测试站点','2026-12-29 23:40:00','2026-12-29 23:40:00',0)");
        await ExecSqlAsync(host, "INSERT INTO devices(client_id, device_name, first_seen, last_seen, claiming) VALUES('station-offline','离线站点','2026-12-29 23:00:00','2026-12-29 23:00:00',0)");
        await ExecSqlAsync(host, "INSERT INTO devices(client_id, device_name, first_seen, last_seen, claiming) VALUES('station-admin-dev','管理设备','2026-12-29 23:40:00','2026-12-29 23:40:00',0)");
        // 仅旧列的兼容行（v7 新列由迁移填默认值）：能力/暂停应回退旧列读取
        await ExecSqlAsync(host, """
            INSERT INTO stations(id, name, location, duplex, capabilities, auto_start, panel, paused, pause_mode, pause_reason, registered_at, updated_at)
            VALUES('station-oldstyle','旧站点','二楼','auto','{}',0,1,0,'','','2026-12-29 23:00:00','2026-12-29 23:00:00')
            """);
        await ExecSqlAsync(host, """
            INSERT INTO stations(id, name, location, duplex, capabilities, auto_start, panel, paused, pause_mode, pause_reason, registered_at, updated_at)
            VALUES('station-legacy-paused','旧暂停站','三楼','none','{}',1,0,1,'soft','纸盒满','2026-12-29 23:00:00','2026-12-29 23:00:00')
            """);
        var registered = await SendAsync(host, HttpMethod.Post, "/api/station/register", new JsonObject
        {
            ["name"] = "测试站点", ["duplex"] = "manual", ["auto_start"] = true, ["panel"] = false,
            ["owner_name"] = "测试店主", ["location"] = "一楼",
        }, printerToken: printToken, stationApi: true);
        Ok(registered);
        var claim = await SendAsync(host, HttpMethod.Post, "/api/station/claim", new JsonObject { ["station_id"] = "station-console-test", ["enable"] = true, ["device_name"] = "测试站点" }, bearer: admin);
        Ok(claim);
        await ExecSqlAsync(host, "UPDATE stations SET max_queue=3, capabilities_json='{\"duplex\":\"none\",\"auto_start\":true,\"panel\":false}' WHERE id='station-console-test'");

        // 队列：4 个单面 + 1 个双面（duplex=none 站点过滤双面）；auto_print=0
        var queuedTasks = new List<long>();
        for (var i = 0; i < 4; i++)
        {
            var (_, tid) = await SeedOrderTaskAsync(host, "TEST-Q-" + i, "queued", "", orderStatus: "queued", duplex: "off",
                autoPrint: 0, fileName: "TEST-queue-" + i + ".pdf", createdAt: "2026-12-29 23:39:0" + i);
            queuedTasks.Add(tid);
        }
        var (_, duplexTask) = await SeedOrderTaskAsync(host, "TEST-Q-DUPLEX", "queued", "", orderStatus: "queued", duplex: "on", autoPrint: 1,
            fileName: "TEST-queue-duplex.pdf", createdAt: "2026-12-29 23:39:00");
        // awaiting_flip：operator_client 空，仅 orders.station_id=sid 命中
        var (flipOrder, flipTask) = await SeedOrderTaskAsync(host, "TEST-FLIP", "printing", "", orderStatus: "printing", duplex: "on",
            stage: "awaiting_flip", batchId: "batch-flip", fileName: "TEST-flip.pdf", createdAt: "2026-12-29 23:39:00");
        await ExecSqlAsync(host, "UPDATE orders SET station_id='station-console-test' WHERE id=$id", c => c.Parameters.AddWithValue("$id", flipOrder));
        await ExecSqlAsync(host, "UPDATE order_files SET pass1_done_at='2026-12-29 23:39:30', sheets_expected=2, sheets_counted=1 WHERE id=$id",
            c => c.Parameters.AddWithValue("$id", flipTask));
        // current：printing 且 operator_client=sid
        var (currentOrder, currentTask) = await SeedOrderTaskAsync(host, "TEST-CURRENT", "printing", "station-console-test", orderStatus: "printing",
            duplex: "off", stage: "printing_pass1", fileName: "TEST-current.pdf", createdAt: "2026-12-29 23:39:00", lockedAt: "2026-12-29 23:39:59");

        // 一条 pending 指令 + 一条已过期的 pending 指令（list 应先置 expired 并排除）
        var flipCmd = await SendAsync(host, HttpMethod.Post, "/api/station/command", new JsonObject
        {
            ["station_id"] = "station-console-test", ["command"] = "flip_confirm", ["batch_id"] = "batch-flip", ["task_id"] = flipTask, ["order_id"] = flipOrder,
        }, bearer: admin);
        Ok(flipCmd);
        await ExecSqlAsync(host, """
            INSERT INTO station_commands(cmd_id, station_id, command, task_id, order_id, batch_id, payload_json, source, issued_by,
                status, ack_message, ttl_seconds, created_at, expires_at, acked_at)
            VALUES('cmd-old-pending','station-console-test','pause',0,0,'','{}','mobile','admin','pending','',60,
                '2026-12-29 23:30:00','2026-12-29 23:31:00','')
            """);
        await ExecSqlAsync(host, """
            INSERT INTO station_commands(cmd_id, station_id, command, task_id, order_id, batch_id, payload_json, source, issued_by,
                status, ack_message, ttl_seconds, created_at, expires_at, acked_at)
            VALUES('cmd-acked','station-console-test','start_print',1,1,'','{}','mobile','admin','acked','ok',120,
                '2026-12-29 23:30:00','2026-12-29 23:32:00','2026-12-29 23:30:10')
            """);

        var list = await SendAsync(host, HttpMethod.Get, "/api/station/list", bearer: admin);
        Ok(list);
        var stations = (list.Body["stations"] as JsonArray)!.Select(n => n as JsonObject).Where(n => n is not null).Cast<JsonObject>().ToList();
        Assert.Equal(stations.Count, list.Body["count"]!.GetValue<int>());
        Assert.True(stations.FindIndex(s => s["station_id"]?.ToString() == "station-console-test") <
                    stations.FindIndex(s => s["station_id"]?.ToString() == "station-offline"));
        var online = stations.First(s => s["station_id"]?.ToString() == "station-console-test");
        Assert.Equal("测试站点", online["name"]?.ToString());
        Assert.Equal("online", online["status"]?.ToString());
        Assert.True(online["online"]!.GetValue<bool>());
        Assert.True(online["claiming"]!.GetValue<bool>());
        Assert.False(online["paused"]!.GetValue<bool>());
        Assert.True(online["take_orders"]!.GetValue<bool>());
        Assert.True(online["auto_start"]!.GetValue<bool>());
        Assert.Equal(3, online["max_queue"]!.GetValue<int>());
        Assert.Equal("none", online["capabilities"]!["duplex"]?.ToString());
        Assert.True(online["capabilities"]!["auto_start"]!.GetValue<bool>());
        Assert.False(online["capabilities"]!["panel"]!.GetValue<bool>());
        Assert.Equal(4, online["queue_depth"]!.GetValue<int>());
        var preview = (online["queue_preview"] as JsonArray)!;
        Assert.Equal(3, preview.Count);
        Assert.Equal(queuedTasks[0], Long(preview[0]!["task_id"]));
        Assert.Equal(queuedTasks[1], Long(preview[1]!["task_id"]));
        Assert.Equal(queuedTasks[2], Long(preview[2]!["task_id"]));
        Assert.False(preview[0]!["auto_print"]!.GetValue<bool>());
        Assert.True(preview[0]!["simplex"]!.GetValue<bool>());
        Assert.DoesNotContain(preview, p => Long(p!["task_id"]) == duplexTask);
        var current = online["current"] as JsonObject;
        Assert.NotNull(current);
        Assert.Equal(currentTask, Long(current!["task_id"]));
        Assert.Equal(currentOrder, Long(current["order_id"]));
        Assert.Equal("TEST-current.pdf", current["file_name"]?.ToString());
        var awaiting = online["awaiting_flip"] as JsonObject;
        Assert.NotNull(awaiting);
        Assert.Equal(flipTask, Long(awaiting!["task_id"]));
        Assert.Equal("batch-flip", awaiting["batch_id"]?.ToString());
        Assert.Equal("TEST-FLIP", awaiting["order_number"]?.ToString());
        Assert.Equal(2, awaiting["sheets_expected"]!.GetValue<int>());
        Assert.Equal(1, awaiting["sheets_counted"]!.GetValue<int>());
        Assert.Equal("2026-12-29 23:39:30", awaiting["pass1_done_at"]?.ToString());
        var pending = (online["pending_commands"] as JsonArray)!;
        Assert.Single(pending);
        Assert.Equal(flipCmd.Body["command"]!["cmd_id"]?.ToString(), pending[0]!["cmd_id"]?.ToString());
        Assert.Equal("expired", await ScalarAsync<string>(host, "SELECT status FROM station_commands WHERE cmd_id='cmd-old-pending'"));
        var offline = stations.First(s => s["station_id"]?.ToString() == "station-offline");
        Assert.False(offline["online"]!.GetValue<bool>());
        Assert.Equal("offline", offline["status"]?.ToString());
        Assert.False(offline["take_orders"]!.GetValue<bool>());
        Assert.Equal(0, offline["queue_depth"]!.GetValue<int>());
        Assert.Empty((offline["queue_preview"] as JsonArray)!);
        var oldStyle = stations.First(s => s["station_id"]?.ToString() == "station-oldstyle");
        Assert.Equal("auto", oldStyle["capabilities"]!["duplex"]?.ToString());
        Assert.False(oldStyle["capabilities"]!["auto_start"]!.GetValue<bool>());
        Assert.True(oldStyle["capabilities"]!["panel"]!.GetValue<bool>());
        var legacyPaused = stations.First(s => s["station_id"]?.ToString() == "station-legacy-paused");
        Assert.Equal("paused", legacyPaused["status"]?.ToString());
        Assert.True(legacyPaused["paused"]!.GetValue<bool>());
        Assert.Equal("纸盒满", legacyPaused["pause_reason"]?.ToString());
        Assert.False(legacyPaused["take_orders"]!.GetValue<bool>());

        // 设备 admin token 也能读 list
        var devList = await SendAsync(host, HttpMethod.Get, "/api/station/list", printerToken: adminDeviceToken, stationApi: true);
        Ok(devList);

        // pause → list paused/take_orders=false，pull 被站控阻断
        Ok(await SendAsync(host, HttpMethod.Post, "/api/station/command", new JsonObject
        {
            ["station_id"] = "station-console-test", ["command"] = "pause", ["reason"] = "维护",
        }, bearer: admin));
        var pausedList = await SendAsync(host, HttpMethod.Get, "/api/station/list", bearer: admin);
        Ok(pausedList);
        var paused = (pausedList.Body["stations"] as JsonArray)!.Select(n => n as JsonObject).First(s => s?["station_id"]?.ToString() == "station-console-test")!;
        Assert.Equal("paused", paused["status"]?.ToString());
        Assert.True(paused["paused"]!.GetValue<bool>());
        Assert.False(paused["take_orders"]!.GetValue<bool>());
        Assert.Equal(0, paused["queue_depth"]!.GetValue<int>());
        Assert.Empty((paused["queue_preview"] as JsonArray)!);
        var blockedPull = await SendAsync(host, HttpMethod.Get, "/api/pull_queued_orders?client_id=station-console-test&device_name=test&sched_proto=1", printerToken: printToken);
        Ok(blockedPull);
        Assert.Equal(0, blockedPull.Body["count"]!.GetValue<int>());
        Assert.False(blockedPull.Body["take_orders"]!.GetValue<bool>());
        Assert.True(blockedPull.Body["paused"]!.GetValue<bool>());
        Assert.Equal("", blockedPull.Body["active_client_id"]?.ToString());
        Assert.Empty((blockedPull.Body["orders"] as JsonArray)!);

        // resume（fault 保留测试后手动 online）→ 站点接单，pull 恢复可拉取
        Ok(await SendAsync(host, HttpMethod.Post, "/api/station/command", new JsonObject
        {
            ["station_id"] = "station-console-test", ["command"] = "resume",
        }, bearer: admin));
        var openPull = await SendAsync(host, HttpMethod.Get, "/api/pull_queued_orders?client_id=station-console-test&device_name=test&sched_proto=1", printerToken: printToken);
        Ok(openPull);
        Assert.True(openPull.Body["take_orders"]!.GetValue<bool>());
        Assert.Equal(1, openPull.Body["count"]!.GetValue<int>());
        var pulled = (openPull.Body["orders"] as JsonArray)![0] as JsonObject;
        Assert.NotNull(pulled);
    }

    [Fact]
    public async Task Station_state_backward_compatible_adds_queue_preview_awaiting_flip_pending_commands()
    {
        var clock = new FakeClock();
        var host = await StartAsync("station-state-compat", clock);
        await using var _ = host;
        var admin = await LoginAsync(host, "TEST-ADMIN-A");
        var printToken = await IssueDeviceAsync(host, "station-console-test", "print");
        await ExecSqlAsync(host, "INSERT INTO devices(client_id, device_name, first_seen, last_seen, claiming) VALUES('station-console-test','TEST Console','2026-12-29 23:40:00','2026-12-29 23:40:00',0)");
        Ok(await SendAsync(host, HttpMethod.Post, "/api/station/register", new JsonObject
        {
            ["name"] = "TEST Console", ["duplex"] = "manual", ["auto_start"] = true, ["panel"] = false,
        }, printerToken: printToken, stationApi: true));
        Ok(await SendAsync(host, HttpMethod.Post, "/api/station/claim", new JsonObject
        {
            ["station_id"] = "station-console-test", ["enable"] = true, ["device_name"] = "TEST Console",
        }, bearer: admin));

        var (_, queuedTask) = await SeedOrderTaskAsync(host, "TEST-STATE-Q", "queued", "", orderStatus: "queued",
            duplex: "off", autoPrint: 0, fileName: "TEST-state-queue.pdf", createdAt: "2026-12-29 23:39:00");
        var (flipOrder, flipTask) = await SeedOrderTaskAsync(host, "TEST-STATE-FLIP", "printing", "", orderStatus: "printing",
            duplex: "on", stage: "awaiting_flip", batchId: "batch-state-flip", fileName: "TEST-state-flip.pdf",
            createdAt: "2026-12-29 23:39:00");
        await ExecSqlAsync(host, "UPDATE orders SET station_id='station-console-test' WHERE id=$id",
            c => c.Parameters.AddWithValue("$id", flipOrder));
        await ExecSqlAsync(host, "UPDATE order_files SET pass1_done_at='2026-12-29 23:39:30', sheets_expected=2, sheets_counted=1 WHERE id=$id",
            c => c.Parameters.AddWithValue("$id", flipTask));
        var cmd = await SendAsync(host, HttpMethod.Post, "/api/station/command", new JsonObject
        {
            ["station_id"] = "station-console-test", ["command"] = "start_print",
            ["task_id"] = queuedTask, ["order_id"] = flipOrder, ["reason"] = "TEST state compat",
        }, bearer: admin);
        Ok(cmd);
        var cmdId = cmd.Body["command"]!["cmd_id"]!.GetValue<string>();

        var state = await SendAsync(host, HttpMethod.Get, "/api/station/state?station_id=station-console-test",
            printerToken: printToken, stationApi: true);
        Ok(state);
        // 既有字段保持不变
        Assert.Equal("station-console-test", state.Body["station_id"]?.ToString());
        Assert.NotNull(state.Body["station"]);
        Assert.NotNull(state.Body["paused"]);
        Assert.NotNull(state.Body["status"]);
        Assert.NotNull(state.Body["pause_mode"]);
        Assert.NotNull(state.Body["pause_reason"]);
        Assert.NotNull(state.Body["queue_depth"]);
        Assert.True(state.Body.ContainsKey("current_task"));
        Assert.True(state.Body.ContainsKey("eta_seconds"));

        // M4 增量字段与 /api/station/list 同源
        var list = await SendAsync(host, HttpMethod.Get, "/api/station/list", bearer: admin);
        Ok(list);
        var listed = (list.Body["stations"] as JsonArray)!.Select(n => n as JsonObject)
            .First(s => s?["station_id"]?.ToString() == "station-console-test")!;
        var preview = state.Body["queue_preview"] as JsonArray;
        var flip = state.Body["awaiting_flip"] as JsonObject;
        var pending = state.Body["pending_commands"] as JsonArray;
        Assert.NotNull(preview);
        Assert.NotNull(flip);
        Assert.NotNull(pending);
        Assert.Equal(listed["queue_preview"]!.AsArray().Count, preview!.Count);
        Assert.Contains(preview, n => n?["task_id"]?.GetValue<long>() == queuedTask);
        var listedFlip = listed["awaiting_flip"] as JsonObject;
        Assert.NotNull(listedFlip);
        Assert.Equal(listedFlip!["batch_id"]?.ToString(), flip!["batch_id"]?.ToString());
        Assert.Equal("TEST-STATE-FLIP", flip["order_number"]?.ToString());
        Assert.Contains(pending, n => n?["cmd_id"]?.ToString() == cmdId);
        Assert.Equal(listed["pending_commands"]!.AsArray().Count, pending.Count);
    }

    [Fact]
    public async Task Station_event_accepts_protocol_message_envelope_and_advances_paper_stages()
    {
        var clock = new FakeClock();
        var host = await StartAsync("station-protocol-event", clock);
        await using var _ = host;
        var printToken = await IssueDeviceAsync(host, "station-console-test", "print");
        await ExecSqlAsync(host, "INSERT INTO devices(client_id, device_name, first_seen, last_seen, claiming) VALUES('station-console-test','TEST Console','2026-12-29 23:40:00','2026-12-29 23:40:00',0)");
        Ok(await SendAsync(host, HttpMethod.Post, "/api/station/register", new JsonObject
        {
            ["name"] = "TEST Console", ["duplex"] = "manual", ["auto_start"] = true, ["panel"] = false,
        }, printerToken: printToken, stationApi: true));
        var batchId = "11111111-1111-4111-8111-111111111111";
        var (_, taskId) = await SeedOrderTaskAsync(host, "TEST-PROTO-FLIP", "printing", "station-console-test",
            duplex: "on", orderStatus: "printing", stage: "printing_pass1", fileName: "TEST-proto.pdf", lockedAt: "2026-12-29 23:40:00");

        // CloudLink / Hn.Station 使用 protocol.Message 信封：kind=push，t=事件类型。
        var pass1 = await SendAsync(host, HttpMethod.Post, "/api/station/event", new JsonObject
        {
            ["v"] = 1, ["kind"] = "push", ["t"] = "pass1_done", ["id"] = "evt-proto-pass1",
            ["batch_id"] = batchId, ["station_id"] = "station-console-test",
            ["data"] = new JsonObject { ["task_id"] = taskId, ["batch_id"] = batchId, ["sheets_expected"] = 2, ["sheets_counted"] = 2 },
        }, printerToken: printToken, stationApi: true);
        Ok(pass1);
        Assert.True(pass1.Body["applied"]!.GetValue<bool>(), pass1.Raw.Text);
        Assert.Equal("pass1_done", pass1.Body["kind"]?.ToString());
        var state = await SendAsync(host, HttpMethod.Get, "/api/station/state?client_id=station-console-test", printerToken: printToken, stationApi: true);
        Ok(state);
        var flip = state.Body["awaiting_flip"] as JsonObject;
        Assert.NotNull(flip);
        Assert.Equal(taskId, Long(flip!["task_id"]));
        Assert.Equal(batchId, flip["batch_id"]?.ToString());
        Assert.Equal(2, flip["sheets_expected"]?.GetValue<int>());

        var success = await SendAsync(host, HttpMethod.Post, "/api/station/event", new JsonObject
        {
            ["v"] = 1, ["kind"] = "push", ["t"] = "print_success", ["id"] = "evt-proto-success",
            ["batch_id"] = batchId, ["station_id"] = "station-console-test",
            ["data"] = new JsonObject { ["task_id"] = taskId },
        }, printerToken: printToken, stationApi: true);
        Ok(success);
        Assert.True(success.Body["applied"]!.GetValue<bool>(), success.Raw.Text);
        var stateAfter = await SendAsync(host, HttpMethod.Get, "/api/station/state?client_id=station-console-test", printerToken: printToken, stationApi: true);
        Ok(stateAfter);
        Assert.Null(stateAfter.Body["awaiting_flip"]);
        Assert.Equal("printed", await ScalarAsync<string>(host, "SELECT stage FROM order_files WHERE id=$t", c => c.Parameters.AddWithValue("$t", taskId)));
        Assert.Equal("sent", await ScalarAsync<string>(host, "SELECT status FROM order_files WHERE id=$t", c => c.Parameters.AddWithValue("$t", taskId)));

        // 相同 event_id 重放不重复落地。
        var replay = await SendAsync(host, HttpMethod.Post, "/api/station/event", new JsonObject
        {
            ["v"] = 1, ["kind"] = "push", ["t"] = "pass1_done", ["id"] = "evt-proto-pass1",
            ["batch_id"] = batchId, ["station_id"] = "station-console-test",
            ["data"] = new JsonObject { ["task_id"] = taskId },
        }, printerToken: printToken, stationApi: true);
        Ok(replay);
        Assert.True(replay.Body["duplicate"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Station_flip_skip_ack_moves_awaiting_flip_to_remedy_pending_without_failing()
    {
        var clock = new FakeClock();
        var host = await StartAsync("station-flip-skip-ack", clock);
        await using var _ = host;
        var admin = await LoginAsync(host, "TEST-ADMIN-A");
        var printToken = await IssueDeviceAsync(host, "station-skip-test", "print");
        Ok(await SendAsync(host, HttpMethod.Post, "/api/station/register", new JsonObject
        {
            ["name"] = "TEST Skip Station", ["duplex"] = "manual", ["auto_start"] = true, ["panel"] = false,
        }, printerToken: printToken, stationApi: true));

        var batchId = "22222222-2222-4222-8222-222222222222";
        var (skipOrder, skipTask) = await SeedOrderTaskAsync(host, "TEST-SKIP-ACK", "printing", "station-skip-test",
            duplex: "on", orderStatus: "printing", stage: "awaiting_flip", batchId: batchId,
            fileName: "TEST-skip.pdf", lockedAt: "2026-12-29 23:39:50");
        var (keepOrder, keepTask) = await SeedOrderTaskAsync(host, "TEST-SKIP-NOT-OWNED", "printing", "station-other",
            duplex: "on", orderStatus: "printing", stage: "awaiting_flip", batchId: batchId + "-keep",
            fileName: "TEST-keep.pdf", lockedAt: "2026-12-29 23:39:50");

        var skipCmd = await SendAsync(host, HttpMethod.Post, "/api/station/command", new JsonObject
        {
            ["station_id"] = "station-skip-test", ["command"] = "flip_skip",
            ["task_id"] = skipTask, ["order_id"] = skipOrder, ["batch_id"] = batchId, ["reason"] = "TEST 跳过第二趟",
        }, bearer: admin);
        Ok(skipCmd);
        var skipCmdId = skipCmd.Body["command"]!["cmd_id"]!.GetValue<string>();
        Ok(await SendAsync(host, HttpMethod.Post, "/api/station/command_ack", new JsonObject
        {
            ["station_id"] = "station-skip-test", ["cmd_id"] = skipCmdId, ["ok"] = false, ["message"] = "未跳过",
        }, printerToken: printToken, stationApi: true));
        // 上一行只是确认拒绝回执可成功返回；失败回执不得迁移阶段。
        Assert.Equal("awaiting_flip", await ScalarAsync<string>(host,
            "SELECT stage FROM order_files WHERE id=$t", c => c.Parameters.AddWithValue("$t", skipTask)));

        var skipCmd2 = await SendAsync(host, HttpMethod.Post, "/api/station/command", new JsonObject
        {
            ["station_id"] = "station-skip-test", ["command"] = "flip_skip",
            ["task_id"] = skipTask, ["order_id"] = skipOrder, ["batch_id"] = batchId, ["reason"] = "TEST 跳过第二趟",
        }, bearer: admin);
        Ok(skipCmd2);
        var skipCmdId2 = skipCmd2.Body["command"]!["cmd_id"]!.GetValue<string>();
        Assert.NotEqual(skipCmdId, skipCmdId2);
        Ok(await SendAsync(host, HttpMethod.Post, "/api/station/command_ack", new JsonObject
        {
            ["station_id"] = "station-skip-test", ["cmd_id"] = skipCmdId2, ["ok"] = true, ["message"] = "已跳过第 2 趟",
        }, printerToken: printToken, stationApi: true));

        Assert.Equal("remedy_pending", await ScalarAsync<string>(host,
            "SELECT stage FROM order_files WHERE id=$t", c => c.Parameters.AddWithValue("$t", skipTask)));
        Assert.Equal("printing", await ScalarAsync<string>(host,
            "SELECT status FROM order_files WHERE id=$t", c => c.Parameters.AddWithValue("$t", skipTask)));
        Assert.Equal("printing", await ScalarAsync<string>(host,
            "SELECT status FROM orders WHERE id=$o", c => c.Parameters.AddWithValue("$o", skipOrder)));
        var state = await SendAsync(host, HttpMethod.Get, "/api/station/state?client_id=station-skip-test",
            printerToken: printToken, stationApi: true);
        Ok(state);
        Assert.Null(state.Body["awaiting_flip"]);

        // 非本设备订单即使命令携带其 id/batch 也不被迁移。
        var foreignCmd = await SendAsync(host, HttpMethod.Post, "/api/station/command", new JsonObject
        {
            ["station_id"] = "station-skip-test", ["command"] = "flip_skip",
            ["task_id"] = keepTask, ["order_id"] = keepOrder, ["batch_id"] = batchId + "-keep", ["reason"] = "TEST foreign",
        }, bearer: admin);
        Ok(foreignCmd);
        Ok(await SendAsync(host, HttpMethod.Post, "/api/station/command_ack", new JsonObject
        {
            ["station_id"] = "station-skip-test", ["cmd_id"] = foreignCmd.Body["command"]!["cmd_id"]!.GetValue<string>(), ["ok"] = true,
        }, printerToken: printToken, stationApi: true));
        Assert.Equal("awaiting_flip", await ScalarAsync<string>(host,
            "SELECT stage FROM order_files WHERE id=$t", c => c.Parameters.AddWithValue("$t", keepTask)));
        Assert.Equal("printing", await ScalarAsync<string>(host,
            "SELECT status FROM order_files WHERE id=$t", c => c.Parameters.AddWithValue("$t", keepTask)));
    }
}
