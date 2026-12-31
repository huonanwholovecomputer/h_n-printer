using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Hn.Backend.Auth;
using Hn.Backend.Data;
using Hn.Backend.Orders;
using Hn.Backend.Realtime;
using Hn.Cloud;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;

namespace Hn.Backend.Tests;

/// <summary>
/// Wave 5：C#↔C# 零 Python 端到端闭环（真实临时 Kestrel + WAL SQLite + NativeWebSocketChannel 桌面客户端适配器）。
/// 用户登录→上传→建单→实时推单→拉单/MD5 校验下载→(模拟打印 RecordOnly，不出纸)→print_success+ack→覆盖率→缩略图(硬规矩16)
/// →统计/收益(硬规矩7)→人工终态订正 faled→设备 print_success 终裁覆盖(硬规矩6)→source 未改(硬规矩5)→历史记录不删(硬规矩10)→403 重签自愈(硬规矩18)。
/// </summary>
public class BackendZeroPythonEndToEndTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "hn-backend-e2e-" + Guid.NewGuid().ToString("N"));
    public BackendZeroPythonEndToEndTests() => Directory.CreateDirectory(_root);
    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private sealed class FakeWeChat : IWeChatSessionClient
    {
        public Task<WeChatSessionResult> ExchangeAsync(string code, string appId, string appSecret, CancellationToken cancellationToken = default)
            => Task.FromResult(WeChatSessionResult.Success(code.StartsWith("TEST-CODE-", StringComparison.Ordinal) ? code["TEST-CODE-".Length..] : "wx-" + code));
    }

    private sealed class ApiTokenIssuer : ICloudDeviceTokenIssuer
    {
        private readonly HttpClient _http; private readonly string _legacy; private readonly string _clientId;
        public int Calls; public string? LastToken;
        public ApiTokenIssuer(HttpClient http, string legacy, string clientId) { _http = http; _legacy = legacy; _clientId = clientId; }
        public async Task<CloudTokenIssueResult> IssueAsync(CloudCredentials deadCredentials, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Calls);
            using var request = new HttpRequestMessage(HttpMethod.Post, "/api/printer/token/create");
            request.Headers.TryAddWithoutValidation("X-Printer-Token", _legacy);
            request.Content = new StringContent(new JsonObject { ["client_id"] = _clientId, ["scopes"] = new JsonArray("print", "admin") }.ToJsonString(), Encoding.UTF8, "application/json");
            using var response = await _http.SendAsync(request, cancellationToken);
            var body = JsonNode.Parse(await response.Content.ReadAsStringAsync(cancellationToken)) as JsonObject;
            if (response.IsSuccessStatusCode && body?["success"]?.GetValue<bool>() == true)
            {
                LastToken = body["token"]!.GetValue<string>();
                return CloudTokenIssueResult.Succeeded(LastToken, new[] { "print", "admin" });
            }
            return CloudTokenIssueResult.Failed((int)response.StatusCode, "TEST-ISSUE-FAIL");
        }
    }

    private sealed class EventFeed
    {
        private readonly List<RealtimeEvent> _events = new();
        private int _next;
        public void Add(RealtimeEvent e) { lock (_events) _events.Add(e); }
        public string Names() { lock (_events) return string.Join(",", _events.Select(e => e.Name)); }
        public async Task<RealtimeEvent> WaitAsync(Func<RealtimeEvent, bool> predicate, string what, int timeoutMs = 10000)
        {
            var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            while (true)
            {
                lock (_events)
                {
                    for (var i = _next; i < _events.Count; i++)
                    {
                        if (!predicate(_events[i])) continue;
                        _next = i + 1;
                        return _events[i];
                    }
                }
                if (DateTime.UtcNow > deadline) throw new TimeoutException("等待实时事件超时：" + what + "；已收到=[" + Names() + "]");
                await Task.Delay(20);
            }
        }
    }

    private sealed class TestHost : IAsyncDisposable
    {
        public required WebApplication App { get; init; }
        public required HttpClient Http { get; init; }
        public required SqliteConnectionFactory Factory { get; init; }
        public required BackendOptions Options { get; init; }
        public async ValueTask DisposeAsync()
        {
            Http.Dispose();
            try { await App.StopAsync(); } catch (ObjectDisposedException) { }
            await App.DisposeAsync();
        }
    }

    private static BackendOptions BaseOptions(string root) => new()
    {
        DatabasePath = Path.Combine(root, "backend.db"), ConversionLockDirectory = Path.Combine(root, "locks"),
        PricingPath = Path.Combine(root, "pricing.json"), RetentionConfigPath = Path.Combine(root, "retention_config.json"),
        AvatarDirectory = Path.Combine(root, "avatars"), UploadDirectory = Path.Combine(root, "uploads"), FontDirectory = Path.Combine(root, "fonts"),
        PublicBaseUrl = "https://cloud.example.test", LoginTokenSecret = "TEST-LOGIN-SECRET-NOT-REAL-0123456789",
        SuperAdminOpenId = "TEST-SUPER-OPENID", AdminOpenIds = new[] { "TEST-ADMIN-A", "TEST-ADMIN-B" },
        LegacyPrinterToken = "TEST-LEGACY-PRINTER-TOKEN", WeChatAppId = "TEST-WX-APPID", WeChatAppSecret = "TEST-WX-SECRET-NOT-REAL", SchedulerEnabled = false,
    };

    private async Task<TestHost> StartAsync(string sub, BackendOptions? presetOptions = null, bool start = true)
    {
        var root = Path.Combine(_root, sub); Directory.CreateDirectory(root);
        var options = presetOptions ?? BaseOptions(root);
        var app = BackendApplication.Create(new[] { "--urls", "http://127.0.0.1:0" }, options, new FakeWeChat());
        if (!start) return new TestHost { App = app, Http = new HttpClient(), Factory = app.Services.GetRequiredService<SqliteConnectionFactory>(), Options = options };
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        return new TestHost { App = app, Http = new HttpClient { BaseAddress = new Uri(address), Timeout = TimeSpan.FromSeconds(30) }, Factory = app.Services.GetRequiredService<SqliteConnectionFactory>(), Options = options };
    }

    private static async Task<(HttpStatusCode Status, string Text, byte[] Bytes, HttpResponseMessage Raw)> SendRawAsync(TestHost host, HttpMethod method, string path, HttpContent? content = null,
        string? bearer = null, string? printerToken = null, string? clientId = null)
    {
        using var request = new HttpRequestMessage(method, path) { Content = content };
        if (bearer is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        if (printerToken is not null) request.Headers.TryAddWithoutValidation("X-Printer-Token", printerToken);
        if (clientId is not null) request.Headers.TryAddWithoutValidation("X-Client-Id", clientId);
        var response = await host.Http.SendAsync(request);
        var bytes = await response.Content.ReadAsByteArrayAsync();
        return (response.StatusCode, Encoding.UTF8.GetString(bytes), bytes, response);
    }
    private static JsonObject Json(string text) => JsonNode.Parse(text) as JsonObject ?? new JsonObject();
    private static async Task<JsonObject> SendJsonAsync(TestHost host, HttpMethod method, string path, object? body = null, string? bearer = null, string? printerToken = null, string? clientId = null)
    {
        HttpContent? content = null;
        if (body is JsonObject jo) content = new StringContent(jo.ToJsonString(), Encoding.UTF8, "application/json");
        else if (body is not null) content = new StringContent(System.Text.Json.JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        var r = await SendRawAsync(host, method, path, content, bearer, printerToken, clientId);
        return Json(r.Text);
    }
    private static async Task<string> LoginAsync(TestHost host, string openId)
    {
        var body = await SendJsonAsync(host, HttpMethod.Post, "/api/login", new JsonObject { ["code"] = "TEST-CODE-" + openId });
        Assert.True(body["success"]?.GetValue<bool>() == true, body.ToJsonString());
        return body["token"]!.GetValue<string>();
    }
    private static async Task<string> IssueDeviceTokenAsync(TestHost host, string clientId, params string[] scopes)
    {
        var arr = new JsonArray(); foreach (var s in scopes) arr.Add(s);
        var body = await SendJsonAsync(host, HttpMethod.Post, "/api/printer/token/create", new JsonObject { ["client_id"] = clientId, ["scopes"] = arr }, printerToken: "TEST-LEGACY-PRINTER-TOKEN");
        Assert.True(body["success"]?.GetValue<bool>() == true, body.ToJsonString());
        return body["token"]!.GetValue<string>();
    }
    private static async Task<string> UploadAsync(TestHost host, string bearer, string fileName, byte[] bytes)
    {
        var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(bytes); file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        form.Add(file, "file", fileName);
        var result = await SendRawAsync(host, HttpMethod.Post, "/api/upload", form, bearer: bearer);
        Assert.Equal(HttpStatusCode.OK, result.Status);
        var body = Json(result.Text);
        Assert.True(body["success"]?.GetValue<bool>() == true, result.Text);
        return body["file_id"]!.GetValue<string>();
    }
    private static async Task WaitUntilAsync(Func<Task<bool>> condition, string what, int timeoutMs = 8000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!await condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("等待超时：" + what);
            await Task.Delay(25);
        }
    }

    [Fact]
    public async Task Zero_python_closed_loop_login_upload_push_pull_download_print_success_coverage_thumbnail_stats_fix_override_source_locked_history_heal()
    {
        var host = await StartAsync("e2e");
        await using var hostGuard = host;
        var legacy = "TEST-LEGACY-PRINTER-TOKEN";
        var cid = "TEST-E2E-DEV";
        var adminBearer = await LoginAsync(host, "TEST-ADMIN-A");
        var superBearer = await LoginAsync(host, "TEST-SUPER-OPENID");
        var userBearer = await LoginAsync(host, "TEST-E2E-USER");
        await using (var roleConn = await host.Factory.OpenAsync()) { await using var roleCmd = roleConn.CreateCommand(); roleCmd.CommandText = "UPDATE users SET role='user' WHERE openid='TEST-E2E-USER'"; await roleCmd.ExecuteNonQueryAsync(); }

        // WAL 生效（真实 Kestrel + SQLite）
        await using (var conn = await host.Factory.OpenAsync())
        await using (var pragma = conn.CreateCommand())
        {
            pragma.CommandText = "PRAGMA journal_mode";
            Assert.Equal("wal", (string?)(await pragma.ExecuteScalarAsync())!.ToString()!.ToLowerInvariant());
        }

        // ---------- 硬规矩 18：403 重签刷新握手头自愈（NativeWebSocketChannel + CloudRealtimeSession + CloudDeviceTokenRecovery） ----------
        var deadToken = await IssueDeviceTokenAsync(host, cid, "print", "admin");
        _ = await IssueDeviceTokenAsync(host, cid, "print", "admin"); // 轮换：deadToken 立即失效（模拟被云端拒绝的旧 token）
        var issuer = new ApiTokenIssuer(host.Http, legacy, cid);
        var recovery = new CloudDeviceTokenRecovery(new CloudCredentials(deadToken, null, cid), issuer);
        var channel = NativeWebSocketChannel.CreateDefault();
        channel.HeartbeatInterval = TimeSpan.FromMilliseconds(150);
        var feed = new EventFeed();
        await using var session = new CloudRealtimeSession(channel, new CloudRealtimeEndpoint(new Uri(host.Http.BaseAddress!.ToString().Replace("http://", "ws://").TrimEnd('/') + "/ws/printer"), new Dictionary<string, string>()), recovery);
        session.EventReceived += (_, e) => feed.Add(e);
        await session.ConnectAsync();
        Assert.Equal(RealtimeChannelState.Connected, session.State);
        Assert.Equal(1, issuer.Calls);
        var freshToken = issuer.LastToken!;
        Assert.NotEqual(deadToken, freshToken);
        Assert.Equal(freshToken, session.Credentials.DeviceToken);
        Assert.DoesNotContain(deadToken, recovery.BuildHeaders().Values);
        Assert.Equal(freshToken, recovery.BuildHeaders()["X-Printer-Token"]);
        await feed.WaitAsync(e => e.Name == "connected", "connected 握手帧");

        // 心跳 ping → pong（NativeWebSocketChannel 周期发 ping；服务端回 pong，LastPongAt 更新）
        await session.SendEventAsync("ping", new JsonObject { ["ts"] = 1 });
        await feed.WaitAsync(e => e.Name == "pong", "pong 心跳回复");

        // 设备接单 + 绑定所有者
        var claim = await SendJsonAsync(host, HttpMethod.Post, "/api/printer/claim", new JsonObject { ["client_id"] = cid, ["device_name"] = "E2E 桌面" }, printerToken: freshToken, clientId: cid);
        Assert.True(claim["success"]!.GetValue<bool>(), claim.ToJsonString());
        var bind = await SendJsonAsync(host, HttpMethod.Post, "/api/printer/bind_owner", new JsonObject { ["client_id"] = cid, ["owner_name"] = "端到端门店" }, printerToken: freshToken, clientId: cid);
        Assert.True(bind["success"]!.GetValue<bool>(), bind.ToJsonString());

        // 用户登录 → 上传文件（MD5 落库）
        var fileBytes = Encoding.UTF8.GetBytes("%PDF-1.4 TEST-E2E-FILE " + new string('E', 256));
        var expectedMd5 = Convert.ToHexString(MD5.HashData(fileBytes)).ToLowerInvariant();
        var fileId = await UploadAsync(host, userBearer, "TEST-e2e.pdf", fileBytes);
        await using (var conn = await host.Factory.OpenAsync())
        await using (var q = conn.CreateCommand())
        {
            q.CommandText = "SELECT md5 FROM files WHERE id=$id"; q.Parameters.AddWithValue("$id", fileId);
            Assert.Equal(expectedMd5, (string?)await q.ExecuteScalarAsync());
        }

        // 建单（真实 submit_order）→ 实时推单 print_task 给 NativeWebSocketChannel 桌面客户端
        var submit = await SendJsonAsync(host, HttpMethod.Post, "/api/submit_order", new JsonObject
        {
            ["target_client_id"] = cid, ["schedule_mode"] = "now", ["client_request_id"] = "TEST-E2E-REQ-1", ["owner_name"] = "端到端用户",
            ["files"] = new JsonArray(new JsonObject { ["file_id"] = fileId, ["copies"] = 1, ["duplex"] = "on", ["page_count"] = 2, ["page_count_verified"] = true }),
        }, bearer: userBearer);
        Assert.True(submit["success"]!.GetValue<bool>(), submit.ToJsonString());
        var orderId = submit["order_id"]!.GetValue<long>();
        var orderNumber = submit["order_number"]!.GetValue<string>();
        var push = await feed.WaitAsync(e => e.Name == "print_task" && e.Payload?["order_id"]?.GetValue<long>() == orderId, "print_task 推送本单");
        Assert.Equal(cid, push.Payload!["target_client_id"]!.GetValue<string>());

        // 桌面拉单（原子领取）→ MD5 校验下载
        var pulled = await SendJsonAsync(host, HttpMethod.Get, "/api/pull_queued_orders?client_id=" + cid + "&sched_proto=3", printerToken: freshToken, clientId: cid);
        Assert.Equal(1, pulled["count"]!.GetValue<int>());
        var task = pulled["orders"]![0]!.AsObject();
        var taskId = task["task_id"]!.GetValue<long>();
        Assert.Equal(orderId, task["order_id"]!.GetValue<long>());
        Assert.Equal(expectedMd5, task["source_md5"]!.GetValue<string>());
        var downloadUrl = task["download_url"]!.GetValue<string>();
        var relative = downloadUrl["https://cloud.example.test".Length..];
        var downloaded = await SendRawAsync(host, HttpMethod.Get, relative);
        Assert.Equal(HttpStatusCode.OK, downloaded.Status);
        Assert.Equal(fileBytes, downloaded.Bytes);
        Assert.Equal(expectedMd5, Convert.ToHexString(MD5.HashData(downloaded.Bytes)).ToLowerInvariant());

        // 模拟打印（RecordOnly：不发任何真实打印指令）→ NativeWebSocketChannel 上报 print_success → 收到 ack
        await session.SendEventAsync("print_success", new JsonObject { ["task_id"] = taskId, ["copies"] = 1, ["duplex"] = "on" });
        var ack1 = await feed.WaitAsync(e => e.Name == "ack" && e.Payload?["event"]?.GetValue<string>() == "print_success", "print_success ack #1");
        Assert.True(ack1.Payload!["ok"]!.GetValue<bool>(), ack1.Payload.ToJsonString());
        Assert.Equal("sent", ack1.Payload["status"]!.GetValue<string>());
        Assert.Equal(taskId, ack1.Payload["task_id"]!.GetValue<long>());

        // 覆盖率（本地单口径，模拟本机工具上报的 print_runs）：print_runs 落库 + orders 缓存聚合
        var nowText = DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd HH:mm:ss");
        await using (var conn = await host.Factory.OpenAsync())
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "INSERT INTO orders(id,file,duplex,copies,status,created_at,openid,source,order_number,page_count,total_price) VALUES(9501,'TEST-e2e.pdf','off',1,'sent','2020-01-01 00:00:00','local','local','TEST-E2E-LOCAL-1',2,0.5); INSERT INTO order_files(id,order_id,file_name,copies,page_count,status,created_at,duplex,sort_index) VALUES(9511,9501,'TEST-e2e.pdf',1,2,'sent','2020-01-01 00:00:00','off',0);";
            await cmd.ExecuteNonQueryAsync();
        }
        var metrics = await SendJsonAsync(host, HttpMethod.Post, "/api/local_order_metrics", new JsonObject
        {
            ["order_number"] = "TEST-E2E-LOCAL-1",
            ["files"] = new JsonArray(new JsonObject { ["file_name"] = "TEST-e2e.pdf", ["run_id"] = "TEST-RUN-1", ["cov_milli"] = new JsonArray(100, 300), ["blanks"] = 0 }),
        }, printerToken: freshToken, clientId: cid);
        Assert.True(metrics["success"]!.GetValue<bool>(), metrics.ToJsonString());
        Assert.Equal(1, metrics["inserted"]!.GetValue<int>());
        Assert.Equal(20.0, metrics["coverage_avg"]!.GetValue<double>(), 2);
        Assert.Equal(8.0, metrics["coverage_equiv"]!.GetValue<double>(), 2);
        Assert.Equal(2, metrics["coverage_pages"]!.GetValue<int>());

        // 缩略图（硬规矩 16）：云端文件缩略图 → 管理端预览可读；本地单缩略图键 = (order_number, name 归一)
        var jpeg = new byte[64]; jpeg[0] = 0xFF; jpeg[1] = 0xD8; jpeg[2] = 0xFF; jpeg[3] = 0xE0; for (var i = 4; i < jpeg.Length; i++) jpeg[i] = (byte)i;
        var thumbOk = await SendJsonAsync(host, HttpMethod.Post, "/api/local/file_thumb", new JsonObject { ["file_id"] = fileId, ["page"] = 1, ["data"] = Convert.ToBase64String(jpeg) }, printerToken: freshToken, clientId: cid);
        Assert.True(thumbOk["success"]!.GetValue<bool>(), thumbOk.ToJsonString());
        var preview = await SendRawAsync(host, HttpMethod.Get, "/api/admin/file_preview/" + fileId, printerToken: freshToken, clientId: cid);
        Assert.Equal(HttpStatusCode.OK, preview.Status);
        Assert.Equal("image/jpeg", preview.Raw.Content.Headers.ContentType!.MediaType);
        Assert.Equal(jpeg, preview.Bytes);
        var localThumbUp = await SendJsonAsync(host, HttpMethod.Post, "/api/local/order_thumb", new JsonObject { ["order_number"] = "TEST-E2E-LOCAL-1", ["name"] = "TEST-e2e.pdf", ["page"] = 1, ["data"] = Convert.ToBase64String(jpeg) }, printerToken: freshToken, clientId: cid);
        Assert.True(localThumbUp["success"]!.GetValue<bool>(), localThumbUp.ToJsonString());
        var thumbInfo = await SendJsonAsync(host, HttpMethod.Get, "/api/local_order_thumb/info?order_number=TEST-E2E-LOCAL-1&name=" + Uri.EscapeDataString("test-e2e.PDF"), bearer: adminBearer);
        Assert.True(thumbInfo["success"]!.GetValue<bool>()); Assert.Equal(1, thumbInfo["pages"]!.GetValue<int>());
        var thumbGet = await SendRawAsync(host, HttpMethod.Get, "/api/local_order_thumb?order_number=TEST-E2E-LOCAL-1&name=" + Uri.EscapeDataString("test-e2e.pdf") + "&page=1", bearer: adminBearer);
        Assert.Equal(HttpStatusCode.OK, thumbGet.Status); Assert.Equal(jpeg, thumbGet.Bytes);
        Assert.Equal("1", thumbGet.Raw.Headers.GetValues("X-Preview-Pages").First());
        // 硬规矩 16 反例：换文件名必 404
        Assert.Equal(HttpStatusCode.NotFound, (await SendRawAsync(host, HttpMethod.Get, "/api/local_order_thumb?order_number=TEST-E2E-LOCAL-1&name=wrong.pdf&page=1", bearer: adminBearer)).Status);

        // 统计与收益（硬规矩 7：唯一口径 OrderMath → Hn.Core）
        var pricing = await SendJsonAsync(host, HttpMethod.Get, "/api/pricing");
        var simplexPrice = pricing["pricing"]!["simplex_price"]!.GetValue<decimal>(); var duplexPrice = pricing["pricing"]!["duplex_price"]!.GetValue<decimal>();
        var snap = OrderMath.Compute(2, 1, "on", "", "", simplexPrice, duplexPrice);
        var beijingNow = DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(8));
        var today = beijingNow.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        var revenue = await SendJsonAsync(host, HttpMethod.Get, $"/api/admin/statistics/revenue?start_date={today}&end_date={today}", printerToken: freshToken, clientId: cid);
        Assert.True(revenue["success"]!.GetValue<bool>(), revenue.ToJsonString());
        var revData = revenue["data"]!.AsObject();
        var mine = revData["orders"]!.AsArray().Single(o => o!["order_number"]!.GetValue<string>() == orderNumber)!.AsObject();
        Assert.Equal("sent", mine["status"]!.GetValue<string>());
        Assert.Equal(snap.TotalPackedPages, mine["total_page_count"]!.GetValue<int>());
        Assert.Equal(snap.TotalSheets, mine["total_sheet_count"]!.GetValue<int>());
        Assert.Equal(Math.Round(snap.TotalPrice, 2), mine["revenue"]!.GetValue<double>(), 2);
        Assert.Equal(snap.TotalPrice, revData["revenue_summary"]!["total"]!.GetValue<double>(), 2);
        var owners = await SendJsonAsync(host, HttpMethod.Get, $"/api/admin/statistics/owners?start_date={today}&end_date={today}", printerToken: freshToken, clientId: cid);
        Assert.True(owners["success"]!.GetValue<bool>());
        Assert.Contains(owners["data"]!["owners"]!.AsArray(), o => o!["accepted_revenue"]?.GetValue<double>() == Math.Round(snap.TotalPrice, 2));
        var myStats = await SendJsonAsync(host, HttpMethod.Get, $"/api/statistics/my?year={beijingNow.Year}&month={beijingNow.Month}", bearer: userBearer);
        Assert.True(myStats["success"]!.GetValue<bool>(), myStats.ToJsonString());
        Assert.Equal(snap.TotalPackedPages, myStats["stats"]!["total_pages"]!.GetValue<int>());
        Assert.Equal(1, myStats["stats"]!["total_orders"]!.GetValue<int>());

        // 管理员人工订正（硬规矩 6）：订单此刻 terminal sent → 订正为 failed 成功
        var fix = await SendJsonAsync(host, HttpMethod.Post, "/api/admin/order_status", new JsonObject { ["order_id"] = orderId, ["status"] = "failed", ["by"] = "TEST-E2E-OP" }, printerToken: freshToken, clientId: cid);
        Assert.True(fix["success"]!.GetValue<bool>(), fix.ToJsonString());
        var detailFailed = await SendJsonAsync(host, HttpMethod.Get, "/api/order/" + orderId, bearer: userBearer);
        Assert.Equal("failed", detailFailed["order"]!["status"]!.GetValue<string>());

        // 设备再次 print_success → 终裁覆盖回 sent（硬规矩 6）；source 从未被改写（硬规矩 5）
        await session.SendEventAsync("print_success", new JsonObject { ["task_id"] = taskId });
        var ack2 = await feed.WaitAsync(e => e.Name == "ack" && e.Payload?["event"]?.GetValue<string>() == "print_success", "print_success ack #2");
        Assert.True(ack2.Payload!["ok"]!.GetValue<bool>(), ack2.Payload.ToJsonString());
        Assert.Equal("sent", ack2.Payload["status"]!.GetValue<string>());
        var detailFinal = await SendJsonAsync(host, HttpMethod.Get, "/api/order/" + orderId, bearer: userBearer);
        Assert.Equal("sent", detailFinal["order"]!["status"]!.GetValue<string>());
        Assert.Equal("wechat", detailFinal["order"]!["source"]!.GetValue<string>());
        Assert.Equal("TEST-E2E-USER", detailFinal["order"]!["openid"]!.GetValue<string>());
        await using (var conn = await host.Factory.OpenAsync())
        await using (var q = conn.CreateCommand())
        {
            q.CommandText = "SELECT source, openid, owner_name, is_admin_print FROM orders WHERE id=$id"; q.Parameters.AddWithValue("$id", orderId);
            await using var r = await q.ExecuteReaderAsync(); Assert.True(await r.ReadAsync());
            Assert.Equal("wechat", r.GetString(0)); Assert.Equal("TEST-E2E-USER", r.GetString(1));
        }

        // 硬规矩 10：历史授权/下载码记录不删（内部码轮换后旧码记录保留为 revoked + 下载码领取记录可查）
        var internal1 = await SendJsonAsync(host, HttpMethod.Post, "/api/admin/dl/codes", new JsonObject { ["family"] = "internal", ["note"] = "E2E 内部码一" }, bearer: superBearer);
        Assert.True(internal1["success"]!.GetValue<bool>(), internal1.ToJsonString());
        var code1 = internal1["item"]!["cdkey"]!.GetValue<string>(); var code1Id = internal1["item"]!["id"]!.GetValue<long>();
        var internal2 = await SendJsonAsync(host, HttpMethod.Post, "/api/admin/dl/codes", new JsonObject { ["family"] = "internal", ["note"] = "E2E 内部码二" }, bearer: superBearer);
        Assert.True(internal2["success"]!.GetValue<bool>());
        var dlList = await SendJsonAsync(host, HttpMethod.Get, "/api/admin/dl/codes", bearer: superBearer);
        var oldRow = dlList["codes"]!.AsArray().FirstOrDefault(c => c!["id"]!.GetValue<long>() == code1Id);
        Assert.NotNull(oldRow);
        Assert.Equal("revoked", oldRow!["status"]!.GetValue<string>());
        Assert.Equal(code1, oldRow["cdkey"]!.GetValue<string>());

        // 断开连接 → 服务端 Hub 连接数归零；session/channel 干净释放
        await session.DisconnectAsync();
        Assert.Equal(RealtimeChannelState.Disconnected, session.State);
        var hub = host.App.Services.GetRequiredService<RealtimeHub>();
        await WaitUntilAsync(() => Task.FromResult(hub.ConnectionCount(cid) == 0), "服务端连接清理归零");
    }

    [Fact]
    public async Task Cloud_runtime_auto_protocol_claims_receives_notification_pull_and_sent_ack()
    {
        var host = await StartAsync("auto-protocol");
        await using var hostGuard = host;
        var cid = "TEST-AUTO-DESKTOP";
        var deviceToken = await IssueDeviceTokenAsync(host, cid, "print", "admin");
        var options = new CloudClientOptions
        {
            Enabled = true,
            ApiUrl = host.Http.BaseAddress!.ToString().TrimEnd('/'),
            DeviceToken = deviceToken,
            ClientId = cid,
            DeviceName = "AUTO-PC",
            OwnerName = "自动测试",
            TakeOrders = true,
            RealtimeProtocol = "auto",
        };
        var deskDir = Path.Combine(_root, "desk-auto");
        Directory.CreateDirectory(deskDir);
        await using var runtime = new CloudDesktopRuntime(options, deskDir);
        var taskReceived = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        runtime.TaskReceived += (_, task) => taskReceived.TrySetResult(task.TaskId);
        runtime.Start();

        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!(runtime.Session.State == RealtimeChannelState.Connected && runtime.TakeOrdersActive))
        {
            Assert.True(DateTime.UtcNow < deadline, $"等待自动协议连接+claim 超时：state={runtime.Session.State} claim={runtime.LastTakeOrdersMessage} err={runtime.LastError}");
            await Task.Delay(25);
        }
        await using (var conn = await host.Factory.OpenAsync())
        await using (var q = conn.CreateCommand())
        {
            q.CommandText = "SELECT claiming FROM devices WHERE client_id=$c";
            q.Parameters.AddWithValue("$c", cid);
            Assert.Equal(1L, (long)(await q.ExecuteScalarAsync())!);
        }

        var bearer = await LoginAsync(host, "TEST-ADMIN-A");
        var fileId = await UploadAsync(host, bearer, "TEST-auto.pdf", Encoding.UTF8.GetBytes("%PDF-1.4 TEST-AUTO " + new string('A', 512)));
        var submit = await SendJsonAsync(host, HttpMethod.Post, "/api/submit_order", new JsonObject
        {
            ["target_client_id"] = cid, ["schedule_mode"] = "now", ["auto_print"] = true,
            ["client_request_id"] = "TEST-AUTO-REQ-1", ["owner_name"] = "自动测试",
            ["files"] = new JsonArray(new JsonObject
            {
                ["file_id"] = fileId, ["file"] = "TEST-auto.pdf", ["copies"] = 1, ["duplex"] = "off",
                ["page_count"] = 2, ["page_count_verified"] = true,
            }),
        }, bearer: bearer);
        Assert.True(submit["success"]!.GetValue<bool>(), submit.ToJsonString());
        var orderId = submit["order_id"]?.GetValue<long>() ?? submit["order"]!["id"]!.GetValue<long>();
        var orderNumber = submit["order_number"]?.GetValue<string>() ?? submit["order"]!["order_number"]!.GetValue<string>();

        // 不手工 pull：C# 后端的 print_task 是新单通知；客户端应通过原生 WS 收到通知后自行 HTTP 拉单。
        var taskId = await taskReceived.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(runtime.TryGetPending(taskId, out var task));
        Assert.Equal(orderNumber, task!.OrderNumber);
        Assert.True(task.AutoPrint);
        Assert.Equal("wechat", task.Source);

        // 模拟 RecordOnly 打印完成 → print_success → C# 原生 ack 清掉待确认（不是等 15s 超时重放）。
        var submission = await runtime.CompleteTaskAsync(taskId, new CloudTaskSuccessData(1, "off", "", 2, "自动测试", false));
        Assert.Equal(CloudReportResult.SentPendingAck, submission!.Result);
        deadline = DateTime.UtcNow.AddSeconds(6);
        while (runtime.AckTracker.PendingCount != 0)
        {
            Assert.True(DateTime.UtcNow < deadline, "原生 ack 未清掉待确认回执");
            await Task.Delay(25);
        }
        deadline = DateTime.UtcNow.AddSeconds(6);
        string status;
        while (true)
        {
            await using var conn = await host.Factory.OpenAsync();
            await using var q = conn.CreateCommand();
            q.CommandText = "SELECT status FROM orders WHERE id=$id"; q.Parameters.AddWithValue("$id", orderId);
            status = (string?)await q.ExecuteScalarAsync() ?? "";
            if (status == "sent") break;
            Assert.True(DateTime.UtcNow < deadline, $"订单未变 sent（当前 {status}）");
            await Task.Delay(25);
        }
        Assert.Equal(0, runtime.Outbox.Count);

        await runtime.StopAsync();
        await using (var conn = await host.Factory.OpenAsync())
        await using (var q = conn.CreateCommand())
        {
            q.CommandText = "SELECT claiming FROM devices WHERE client_id=$c"; q.Parameters.AddWithValue("$c", cid);
            Assert.Equal(0L, (long)(await q.ExecuteScalarAsync() ?? 0L));
        }
    }

    [Fact]
    public async Task Legacy_v3_database_upgrades_to_v6_and_reads_missing_columns_with_loose_values()
    {
        // 先用旧版本迁移（v1..v3，即 P4-C 时代库）建库并写入旧列行（SQLite 0/1、null/''、北京时间无时区字符串）
        var root = Path.Combine(_root, "legacy");
        Directory.CreateDirectory(root);
        var options = BaseOptions(root);
        var factory = new SqliteConnectionFactory(options.DatabasePath);
        await SqliteMigrator.ApplyAsync(factory, BackendMigrations.All.Take(3));
        await using (var conn = await factory.OpenAsync())
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO files(id, original_name, saved_name, path, size, created_at, page_count) VALUES('TEST-legacy-file','TEST-legacy.pdf','TEST-legacy.pdf','',123,'2026-12-21 10:00:00',1);
                INSERT INTO orders(id, file_id, file, copies, status, created_at, openid, duplex, page_count, price_per_page, total_price, is_free, order_number, source, owner_name, is_admin_print) VALUES(70001,'TEST-legacy-file','TEST-legacy.pdf',1,'sent','2026-12-21 10:00:00','TEST-ADMIN-A','on',1,0.25,0.25,1,'TEST-LEGACY-ORD-1','',NULL,NULL);
                INSERT INTO order_files(id, order_id, file_id, file_name, copies, page_count, price_per_page, total_price, is_free, status, created_at, page_range, duplex) VALUES(70011,70001,'TEST-legacy-file','TEST-legacy.pdf',1,1,0.25,0.25,1,'sent','2026-12-21 10:00:00','',NULL);
                """;
            await cmd.ExecuteNonQueryAsync();
        }
        // 启动真实宿主：初始化会自动把旧库升到 v6（补列全部带默认/可空），WAL 保持
        var legacyOptions = options with { LoginTokenSecret = "TEST-LOGIN-SECRET-NOT-REAL-0123456789" };
        var host = await StartAsync("legacy-host", legacyOptions);
        await using var guard = host;
        var bearer = await LoginAsync(host, "TEST-ADMIN-A");
        var detail = await SendJsonAsync(host, HttpMethod.Get, "/api/order/70001", bearer: bearer);
        Assert.True(detail["success"]?.GetValue<bool>() == true, detail.ToJsonString());
        var order = detail["order"]!.AsObject();
        Assert.Equal("sent", order["status"]!.GetValue<string>());
        Assert.Equal("TEST-LEGACY-ORD-1", order["order_number"]!.GetValue<string>());
        await using (var conn = await host.Factory.OpenAsync())
        {
            await using var q = conn.CreateCommand();
            q.CommandText = "SELECT (SELECT MAX(version) FROM _hn_schema_migrations), (SELECT COUNT(*) FROM pragma_table_info('orders') WHERE name IN ('target_client','submitted_by_client','duplex_stage')), (SELECT COALESCE(source,'<null>') FROM orders WHERE id=70001)";
            await using var r = await q.ExecuteReaderAsync(); Assert.True(await r.ReadAsync());
            Assert.Equal(8L, r.GetInt64(0));
            Assert.Equal(3L, r.GetInt64(1));
            Assert.Equal("", r.GetString(2));
        }
        // 旧行缺列（NULL/'' 混杂）经 FlexibleJson 读取的宽松语义：0/1 布尔、空串兜底、北京时间字符串保持墙钟
        Assert.Equal("", order["owner_name"]?.GetValue<string>() ?? "");
        Assert.Equal("2026-12-21 10:00:00", order["created_at"]!.GetValue<string>());
        Assert.Equal("", order["source"]?.GetValue<string>() ?? "");
    }
}
