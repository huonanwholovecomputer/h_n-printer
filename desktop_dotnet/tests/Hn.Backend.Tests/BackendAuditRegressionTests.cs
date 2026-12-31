using System.Net;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;
using Hn.Backend.Auth;
using Hn.Backend.Data;
using Hn.Backend.Files;
using Hn.Backend.Orders;
using Hn.Backend.Realtime;
using Hn.Core.Duplex;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;

namespace Hn.Backend.Tests;

/// <summary>审计 6 项真实 bug 的可红回归测试（P4-G 前置修复）。</summary>
public class BackendAuditRegressionTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "hn-backend-audit-" + Guid.NewGuid().ToString("N"));
    public BackendAuditRegressionTests() => Directory.CreateDirectory(_root);
    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private sealed class FakeWeChat : IWeChatSessionClient
    {
        public Task<WeChatSessionResult> ExchangeAsync(string code, string appId, string appSecret, CancellationToken cancellationToken = default)
            => Task.FromResult(WeChatSessionResult.Success(code.StartsWith("TEST-CODE-", StringComparison.Ordinal) ? code["TEST-CODE-".Length..] : "wx-" + code));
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
        }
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

    private async Task<TestHost> StartAsync(string sub)
    {
        var root = Path.Combine(_root, sub); Directory.CreateDirectory(root);
        var options = BaseOptions(root);
        var app = BackendApplication.Create(new[] { "--urls", "http://127.0.0.1:0" }, options, new FakeWeChat());
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        return new TestHost { App = app, Http = new HttpClient { BaseAddress = new Uri(address), Timeout = TimeSpan.FromSeconds(30) }, Factory = app.Services.GetRequiredService<SqliteConnectionFactory>(), Options = options, BaseAddress = address };
    }

    private static async Task<(HttpStatusCode Status, string Text)> SendRawAsync(TestHost host, HttpMethod method, string path, HttpContent? content = null, string? bearer = null, string? printerToken = null, string? clientId = null)
    {
        using var request = new HttpRequestMessage(method, path) { Content = content };
        if (bearer is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        if (printerToken is not null) request.Headers.TryAddWithoutValidation("X-Printer-Token", printerToken);
        if (clientId is not null) request.Headers.TryAddWithoutValidation("X-Client-Id", clientId);
        using var response = await host.Http.SendAsync(request);
        return (response.StatusCode, Encoding.UTF8.GetString(await response.Content.ReadAsByteArrayAsync()));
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

    private static async Task ExecSqlAsync(TestHost host, string sql, Action<Microsoft.Data.Sqlite.SqliteCommand>? bind = null)
    {
        await using var conn = await host.Factory.OpenAsync();
        await using var cmd = conn.CreateCommand(); cmd.CommandText = sql; bind?.Invoke(cmd);
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<T> ScalarAsync<T>(TestHost host, string sql, Action<Microsoft.Data.Sqlite.SqliteCommand>? bind = null)
    {
        await using var conn = await host.Factory.OpenAsync();
        await using var cmd = conn.CreateCommand(); cmd.CommandText = sql; bind?.Invoke(cmd);
        var value = await cmd.ExecuteScalarAsync();
        return (T)Convert.ChangeType(value!, typeof(T), System.Globalization.CultureInfo.InvariantCulture);
    }

    private static async Task<JsonObject> SubmitAsync(TestHost host, string bearer, string fileId, string targetClient, string? fileName = null, bool coverPage = false, int pageCount = 2)
    {
        var item = new JsonObject { ["file_id"] = fileId, ["copies"] = 1, ["duplex"] = "on", ["page_count"] = pageCount, ["page_count_verified"] = true };
        if (fileName is not null) item["file_name"] = fileName; else item["file"] = "TEST-audit.pdf";
        var body = await SendJsonAsync(host, HttpMethod.Post, "/api/submit_order", new JsonObject
        {
            ["target_client_id"] = targetClient, ["schedule_mode"] = "now", ["client_request_id"] = "TEST-REQ-" + Guid.NewGuid().ToString("N"),
            ["cover_page"] = coverPage ? 1 : 0, ["files"] = new JsonArray(item),
        }, bearer: bearer);
        Assert.True(body["success"]?.GetValue<bool>() == true, body.ToJsonString());
        return body;
    }

    [Fact]
    public async Task Pull_queued_orders_fills_uploader_admin_bound_owner_scheduled_ts_and_real_cover_page_price()
    {
        var host = await StartAsync("pull");
        await using var guard = host;
        var cid = "dev-audit-pull";
        var token = await IssueDeviceTokenAsync(host, cid, "print");
        var adminBearer = await LoginAsync(host, "TEST-ADMIN-A");
        var normalBearer = await LoginAsync(host, "TEST-AUDIT-NORMAL");
        await ExecSqlAsync(host, "UPDATE users SET role='user' WHERE openid='TEST-AUDIT-NORMAL'");
        // 定价配置封面页费 0.35（既不同于 simplex/duplex，也不是默认 0.10）；旧 bug 读 of.price_per_page。
        File.WriteAllText(host.Options.PricingPath, new JsonObject { ["simplex_price"] = 0.2, ["duplex_price"] = 0.3, ["cover_page_price"] = 0.35 }.ToJsonString());
        var bind = await SendJsonAsync(host, HttpMethod.Post, "/api/printer/bind_owner", new JsonObject { ["client_id"] = cid, ["owner_name"] = "设备店主" }, printerToken: token, clientId: cid);
        Assert.True(bind["success"]?.GetValue<bool>() == true, bind.ToJsonString());
        var claim = await SendJsonAsync(host, HttpMethod.Post, "/api/printer/claim", new JsonObject { ["client_id"] = cid, ["device_name"] = "PullAudit" }, printerToken: token, clientId: cid);
        Assert.True(claim["success"]?.GetValue<bool>() == true, claim.ToJsonString());

        var fileByAdmin = await UploadAsync(host, adminBearer, "TEST-admin-upload.pdf", Encoding.UTF8.GetBytes("%PDF-1.4 TEST-AUDIT-ADMIN"));
        var fileByNormal = await UploadAsync(host, normalBearer, "TEST-normal-upload.pdf", Encoding.UTF8.GetBytes("%PDF-1.4 TEST-AUDIT-NORMAL"));
        // 收支成员绑定：NORMAL 用户绑定为「成员甲」；管理员未绑定 → 回退设备绑定 owner_name。
        var finance = new JsonObject { ["config"] = new JsonObject {
            ["members"] = new JsonArray(new JsonObject { ["id"] = "m1", ["name"] = "成员甲" }),
            ["memberBindings"] = new JsonArray(new JsonObject { ["openid"] = "TEST-AUDIT-NORMAL", ["memberId"] = "m1" }),
        } };
        await ExecSqlAsync(host, "INSERT INTO finance_config(id,data,updated_at,rev) VALUES(1,$d,'2026-12-21 10:00:00',1)", c => c.Parameters.AddWithValue("$d", finance.ToJsonString()));

        // 订单 A：普通用户提交管理员上传的文件 → uploader_is_admin=true（内容归属看上传者）；绑定成员名「成员甲」。
        var a = await SubmitAsync(host, normalBearer, fileByAdmin, cid, coverPage: true);
        var aId = a["order_id"]!.GetValue<long>();
        // 订单 B：管理员提交普通用户上传的文件 → uploader_is_admin=false（不受订单提交者/is_admin_print 影响）；回退设备 owner。
        var b = await SubmitAsync(host, adminBearer, fileByNormal, cid, pageCount: 1);
        var bId = b["order_id"]!.GetValue<long>();
        // 预约时间用北京时间墙钟字符串，scheduled_ts 应转成 UNIX 秒。
        await ExecSqlAsync(host, "UPDATE orders SET scheduled_at='2020-01-02 03:04:05' WHERE id=$id", c => c.Parameters.AddWithValue("$id", aId));
        var expectedTs = new DateTimeOffset(2020, 1, 2, 3, 4, 5, TimeSpan.FromHours(8)).ToUnixTimeSeconds();

        var pull1 = await SendJsonAsync(host, HttpMethod.Get, "/api/pull_queued_orders?client_id=" + cid + "&sched_proto=3", printerToken: token, clientId: cid);
        Assert.Equal(1, pull1["count"]!.GetValue<int>());
        var oa = pull1["orders"]![0]!.AsObject();
        Assert.Equal(aId, oa["order_id"]!.GetValue<long>());
        Assert.True(oa["uploader_is_admin"]!.GetValue<bool>());
        Assert.Equal("成员甲", oa["bound_owner_name"]!.GetValue<string>());
        Assert.Equal(expectedTs, oa["scheduled_ts"]!.GetValue<long>());
        Assert.Equal("2020-01-02 03:04:05", oa["scheduled_at"]!.GetValue<string>());
        Assert.Equal(0.35, oa["cover_page_price"]!.GetValue<double>(), 2);

        var pull2 = await SendJsonAsync(host, HttpMethod.Get, "/api/pull_queued_orders?client_id=" + cid + "&sched_proto=3", printerToken: token, clientId: cid);
        Assert.Equal(1, pull2["count"]!.GetValue<int>());
        var ob = pull2["orders"]![0]!.AsObject();
        Assert.Equal(bId, ob["order_id"]!.GetValue<long>());
        Assert.False(ob["uploader_is_admin"]!.GetValue<bool>());
        Assert.Equal("设备店主", ob["bound_owner_name"]!.GetValue<string>());
        Assert.Equal(0L, ob["scheduled_ts"]!.GetValue<long>());
        Assert.Equal(0.35, ob["cover_page_price"]!.GetValue<double>(), 2); // 快照 0 → 定价配置 0.35

        // 配置也为 0/缺失 → 回退 0.10。
        File.WriteAllText(host.Options.PricingPath, new JsonObject { ["simplex_price"] = 0.2, ["duplex_price"] = 0.3, ["cover_page_price"] = 0 }.ToJsonString());
        var c = await SubmitAsync(host, adminBearer, fileByNormal, cid, coverPage: true, pageCount: 1);
        await ExecSqlAsync(host, "UPDATE orders SET cover_page_price=0 WHERE id=$id", cmd => cmd.Parameters.AddWithValue("$id", c["order_id"]!.GetValue<long>()));
        var pull3 = await SendJsonAsync(host, HttpMethod.Get, "/api/pull_queued_orders?client_id=" + cid + "&sched_proto=3", printerToken: token, clientId: cid);
        Assert.Equal(1, pull3["count"]!.GetValue<int>());
        var oc = pull3["orders"]![0]!.AsObject();
        Assert.Equal(0.10, oc["cover_page_price"]!.GetValue<double>(), 2);
    }

    [Fact]
    public async Task Realtime_print_success_persists_full_payload_price_coverage_owner_keeps_source_and_final_override()
    {
        var host = await StartAsync("ws");
        await using var guard = host;
        var cid = "dev-audit-ws";
        var token = await IssueDeviceTokenAsync(host, cid, "print");
        var userBearer = await LoginAsync(host, "TEST-AUDIT-WSUSER");
        await ExecSqlAsync(host, "UPDATE users SET role='user' WHERE openid='TEST-AUDIT-WSUSER'");
        File.WriteAllText(host.Options.PricingPath, new JsonObject { ["simplex_price"] = 0.2, ["duplex_price"] = 0.3, ["cover_page_price"] = 0.1 }.ToJsonString());
        var fileId = await UploadAsync(host, userBearer, "TEST-ws-payload.pdf", Encoding.UTF8.GetBytes("%PDF-1.4 TEST-AUDIT-WS"));
        var created = await SubmitAsync(host, userBearer, fileId, cid, fileName: "TEST-ws-payload.pdf", pageCount: 2);
        var orderId = created["order_id"]!.GetValue<long>();
        // 设备接单占位后，制造「人工订正为 failed」终态，以同时验证终裁覆盖仍成立。
        var accept = await SendJsonAsync(host, HttpMethod.Post, "/api/accept_order", new JsonObject { ["order_id"] = orderId }, printerToken: token, clientId: cid);
        Assert.True(accept["success"]?.GetValue<bool>() == true, accept.ToJsonString());
        var taskId = await ScalarAsync<long>(host, "SELECT id FROM order_files WHERE order_id=$o ORDER BY id LIMIT 1", c => c.Parameters.AddWithValue("$o", orderId));
        await ExecSqlAsync(host, "UPDATE order_files SET status='failed' WHERE id=$t; UPDATE orders SET status='failed', manual_status_by='TEST-OP', manual_status_at='2026-12-21 09:00:00' WHERE id=$o;", c => { c.Parameters.AddWithValue("$t", taskId); c.Parameters.AddWithValue("$o", orderId); });

        using var ws = new ClientWebSocket();
        ws.Options.SetRequestHeader("X-Printer-Token", token);
        ws.Options.SetRequestHeader("X-Client-Id", cid);
        var wsUri = new Uri(host.BaseAddress.Replace("http://", "ws://").TrimEnd('/') + "/ws/printer");
        await ws.ConnectAsync(wsUri, CancellationToken.None);
        async Task<JsonObject> ReadFrameAsync()
        {
            var buf = new byte[16384]; var ms = new MemoryStream();
            while (true)
            {
                var r = await ws.ReceiveAsync(buf, CancellationToken.None);
                ms.Write(buf, 0, r.Count);
                if (r.EndOfMessage) break;
            }
            return Json(Encoding.UTF8.GetString(ms.ToArray()));
        }
        var connected = await ReadFrameAsync();
        Assert.Equal("connected", connected["type"]!.GetValue<string>());
        var payload = new JsonObject
        {
            ["task_id"] = taskId, ["copies"] = 2, ["duplex"] = "off", ["page_range"] = "1-2", ["page_count"] = 4,
            ["owner_name"] = "值班员甲", ["is_admin_print"] = true,
            ["coverage"] = new JsonObject { ["run_id"] = "TEST-RUN-AUDIT-1", ["pages"] = new JsonArray(100, 200, 300, 400), ["blanks"] = 1, ["printed_at"] = "2026-12-21 12:00:00" },
            // 设备 payload 永不改写 source（硬规矩 5）。
            ["source"] = "evil-override",
        };
        await ws.SendAsync(Encoding.UTF8.GetBytes(new JsonObject { ["type"] = "print_success", ["payload"] = payload }.ToJsonString()), WebSocketMessageType.Text, true, CancellationToken.None);
        var ack = await ReadFrameAsync();
        Assert.Equal("ack", ack["type"]!.GetValue<string>());
        Assert.Equal("print_success", ack["event"]!.GetValue<string>());
        Assert.True(ack["ok"]!.GetValue<bool>(), ack.ToJsonString());
        Assert.Equal("sent", ack["status"]!.GetValue<string>());

        var expectedTotal = Math.Round(OrderMath.Compute(4, 1, "off", "1-2", "", 0.2m, 0.3m).TotalPrice * 2, 2);
        await using (var conn = await host.Factory.OpenAsync())
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT of.copies, of.duplex, of.page_range, of.page_count, of.page_count_verified, of.total_price,
                       o.total_price, o.page_count, o.owner_name, o.is_admin_print, o.source, o.openid,
                       o.manual_status_by, o.manual_status_at, o.coverage_pages, o.coverage_avg, o.coverage_equiv, o.coverage_source
                FROM order_files of JOIN orders o ON o.id=of.order_id WHERE of.id=$t
                """;
            cmd.Parameters.AddWithValue("$t", taskId);
            await using var r = await cmd.ExecuteReaderAsync();
            Assert.True(await r.ReadAsync());
            Assert.Equal(2, r.GetInt32(0)); Assert.Equal("off", r.GetString(1)); Assert.Equal("1-2", r.GetString(2));
            Assert.Equal(4, r.GetInt32(3)); Assert.Equal(1, r.GetInt32(4));
            Assert.Equal((double)expectedTotal, r.GetDouble(5), 2); Assert.Equal((double)expectedTotal, r.GetDouble(6), 2);
            Assert.Equal((long)OrderMath.Compute(4, 2, "off", "1-2", "", 0.2m, 0.3m).TotalPackedPages, r.GetInt64(7));
            Assert.Equal("值班员甲", r.GetString(8)); Assert.Equal(1, r.GetInt32(9));
            Assert.Equal("wechat", r.GetString(10)); Assert.Equal("TEST-AUDIT-WSUSER", r.GetString(11));
            Assert.Equal("", r.GetString(12)); Assert.Equal("", r.GetString(13));
            Assert.Equal(4, r.GetInt32(14)); Assert.Equal(25.0, r.GetDouble(15), 2); Assert.Equal(20.0, r.GetDouble(16), 2);
            Assert.Equal("gdi", r.GetString(17));
        }
        await using (var conn = await host.Factory.OpenAsync())
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT pages, blanks, cov_milli, avg_cov, equiv5, source, client_run_id, order_file_id, file_key FROM print_runs WHERE order_id=$o";
            cmd.Parameters.AddWithValue("$o", orderId);
            await using var r = await cmd.ExecuteReaderAsync();
            Assert.True(await r.ReadAsync());
            Assert.Equal(4, r.GetInt32(0)); Assert.Equal(1, r.GetInt32(1)); Assert.Equal("100,200,300,400", r.GetString(2));
            Assert.Equal(25.0, r.GetDouble(3), 2); Assert.Equal(20.0, r.GetDouble(4), 2); Assert.Equal("gdi", r.GetString(5));
            Assert.Equal("TEST-RUN-AUDIT-1", r.GetString(6)); Assert.Equal(taskId, r.GetInt64(7));
            Assert.Equal(OrderLifecycleService.CoverageKey("TEST-ws-payload.pdf"), r.GetString(8));
        }
        try { await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", CancellationToken.None); } catch (WebSocketException) { }
    }

    [Fact]
    public async Task Rescue_by_device_print_success_clears_manual_status_but_preserves_manual_user_trail()
    {
        var host = await StartAsync("manual");
        await using var guard = host;
        await ExecSqlAsync(host, """
            INSERT INTO orders(id,file,copies,status,created_at,openid,duplex,page_count,total_price,order_number,source,owner_name,manual_status_by,manual_status_at,manual_user_by,manual_user_at)
            VALUES(88001,'TEST-manual.pdf',1,'failed','2026-12-21 10:00:00','TEST-OLD-USER','on',2,0.6,'TEST-MANUAL-RESCUE-1','wechat','原用户','人工订正员','2026-12-21 10:01:00','归属调整员','2026-12-21 10:02:00');
            INSERT INTO order_files(id,order_id,file_name,copies,page_count,status,created_at,duplex,operator_client,total_price,reject_reason)
            VALUES(88011,88001,'TEST-manual.pdf',1,2,'failed','2026-12-21 10:00:00','on','TEST-CLIENT-RESCUE',0.6,'TEST-人工拒因');
            """);
        var svc = host.App.Services.GetRequiredService<OrderLifecycleService>();
        var rescue = await svc.ApplyDevicePrintSuccessAsync(88011, "TEST-CLIENT-RESCUE");
        Assert.Equal(200, rescue.Result.Status);
        Assert.Equal("failed", rescue.PreviousStatus);
        Assert.True(rescue.Result.Body["changed"]?.GetValue<bool>() == true, rescue.Result.Body.ToJsonString());
        await using (var conn = await host.Factory.OpenAsync())
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT o.status, o.manual_status_by, o.manual_status_at, o.manual_user_by, o.manual_user_at, of.status, of.reject_reason FROM orders o JOIN order_files of ON of.order_id=o.id WHERE o.id=88001";
            await using var r = await cmd.ExecuteReaderAsync();
            Assert.True(await r.ReadAsync());
            Assert.Equal("sent", r.GetString(0));
            Assert.Equal("", r.GetString(1)); Assert.Equal("", r.GetString(2));
            Assert.Equal("归属调整员", r.GetString(3)); Assert.Equal("2026-12-21 10:02:00", r.GetString(4));
            Assert.Equal("sent", r.GetString(5)); Assert.Equal("", r.GetString(6));
        }
    }

    [Fact]
    public async Task Manual_capability_missing_or_invalid_auto_duplex_returns_400_and_does_not_write_false()
    {
        var host = await StartAsync("cap");
        await using var guard = host;
        var cid = "dev-audit-cap";
        var token = await IssueDeviceTokenAsync(host, cid, "print");
        await ExecSqlAsync(host, "INSERT INTO devices(client_id,first_seen,last_seen) VALUES($c,'2026-12-21 10:00:00','2026-12-21 10:00:00')", c => c.Parameters.AddWithValue("$c", cid));
        foreach (var bad in new (string Label, JsonNode? Value)[] { ("缺失", null), ("非法字符串", "maybe"), ("null", null) })
        {
            var body = new JsonObject { ["client_id"] = cid, ["source"] = "manual", ["printer_name"] = "Queue-A" };
            if (bad.Label != "缺失") body["auto_duplex"] = bad.Value;
            else body.Remove("auto_duplex");
            var res = await SendRawAsync(host, HttpMethod.Post, "/api/printer/capability", new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"), printerToken: token, clientId: cid);
            Assert.Equal(HttpStatusCode.BadRequest, res.Status);
            Assert.Equal(0L, await ScalarAsync<long>(host, "SELECT COUNT(*) FROM device_capabilities WHERE client_id=$c", c => c.Parameters.AddWithValue("$c", cid)));
        }
        var withNull = new JsonObject { ["client_id"] = cid, ["source"] = "manual", ["printer_name"] = "Queue-A", ["auto_duplex"] = null };
        Assert.Equal(HttpStatusCode.BadRequest, (await SendRawAsync(host, HttpMethod.Post, "/api/printer/capability", new StringContent(withNull.ToJsonString(), Encoding.UTF8, "application/json"), printerToken: token, clientId: cid)).Status);
        var ok = await SendJsonAsync(host, HttpMethod.Post, "/api/printer/capability", new JsonObject { ["client_id"] = cid, ["source"] = "manual", ["auto_duplex"] = false, ["printer_name"] = "Queue-A", ["by"] = "店员" }, printerToken: token, clientId: cid);
        Assert.True(ok["success"]!.GetValue<bool>(), ok.ToJsonString());
        Assert.Equal(0, ok["capability"]!["auto_duplex"]!.GetValue<int>());
        // probe 永不翻案 manual。
        var probe = await SendJsonAsync(host, HttpMethod.Post, "/api/printer/capability", new JsonObject { ["client_id"] = cid, ["source"] = "probe", ["auto_duplex"] = true, ["printer_name"] = "Queue-A" }, printerToken: token, clientId: cid);
        Assert.Equal(0, probe["capabilities"]!["queue-a"]!["auto_duplex"]!.GetValue<int>());
        Assert.Equal("manual", probe["capabilities"]!["queue-a"]!["source"]!.GetValue<string>());
    }

    [Fact]
    public async Task Font_download_stats_uses_parameterized_since_boundary()
    {
        var host = await StartAsync("fonts");
        await using var guard = host;
        var cid = "dev-audit-fonts";
        var token = await IssueDeviceTokenAsync(host, cid, "print", "admin");
        var today = DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(8)).Date;
        var since = today.AddDays(-1).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        var before = today.AddDays(-2).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        await ExecSqlAsync(host, $"""
            INSERT INTO fonts(id,sha256,size,ext,family,aliases,status,source_kind,created_at,download_count)
            VALUES('font-a','TEST-SHA-A',100,'ttf','FontA','[]','ok','user','2026-12-01 00:00:00',2),
                  ('font-b','TEST-SHA-B',100,'ttf','FontB','[]','ok','user','2026-12-01 00:00:00',1);
            INSERT INTO font_downloads(font_id,client_id,at,ok) VALUES
              ('font-a','dev-in','{since} 00:00:00',1),
              ('font-a','dev-in','{today:yyyy-MM-dd} 08:00:00',1),
              ('font-a','dev-old','{before} 23:59:59',1),
              ('font-b','dev-fail','{today:yyyy-MM-dd} 09:00:00',0);
            """);
        var res = await SendJsonAsync(host, HttpMethod.Get, "/api/fonts/admin/stats?days=2", printerToken: token, clientId: cid);
        Assert.True(res["success"]?.GetValue<bool>() == true, res.ToJsonString());
        Assert.Equal(2, res["downloads"]!["total"]!.GetValue<int>());
        var byFont = res["downloads"]!["by_font"]!.AsArray();
        Assert.Single(byFont);
        Assert.Equal("font-a", byFont[0]!["id"]!.GetValue<string>());
        Assert.Equal(2L, byFont[0]!["count"]!.GetValue<long>());
        var byDevice = res["downloads"]!["by_device"]!.AsArray();
        Assert.Single(byDevice);
        Assert.Equal("dev-in", byDevice[0]!["client_id"]!.GetValue<string>());
        Assert.Equal(2L, byDevice[0]!["count"]!.GetValue<long>());
    }

    [Fact]
    public async Task Temp_license_consumed_once_links_history_and_non_admin_cannot_set_admin_print()
    {
        var host = await StartAsync("temp-consume");
        await using var guard = host;
        var super = await LoginAsync(host, "TEST-SUPER-OPENID");
        var user = await LoginAsync(host, "TEST-AUDIT-TEMP-USER");
        var made = await SendJsonAsync(host, HttpMethod.Post, "/api/license/create", new JsonObject { ["type"] = "temp", ["validity_minutes"] = 30 }, bearer: super);
        Assert.True(made["success"]?.GetValue<bool>() == true, made.ToJsonString());
        var key = made["key"]!.GetValue<string>();
        var redeemed = await SendJsonAsync(host, HttpMethod.Post, "/api/license/redeem", new JsonObject { ["key"] = key }, bearer: user);
        Assert.True(redeemed["success"]?.GetValue<bool>() == true, redeemed.ToJsonString());

        var body = new JsonObject
        {
            ["client"] = "wechat", ["is_admin_print"] = true, ["cover_page"] = 2,
            ["files"] = new JsonArray(new JsonObject { ["file_name"] = "TEST-audit-temp.pdf", ["page_count"] = 2, ["copies"] = 1, ["duplex"] = "on" }),
        };
        var created = await SendJsonAsync(host, HttpMethod.Post, "/api/submit_order", body, bearer: user);
        Assert.True(created["success"]?.GetValue<bool>() == true, created.ToJsonString());
        var orderId = created["order_id"]!.GetValue<long>();
        Assert.Equal(0L, await ScalarAsync<long>(host, "SELECT is_admin_print FROM orders WHERE id=$id", c => c.Parameters.AddWithValue("$id", orderId)));
        Assert.Equal(2L, await ScalarAsync<long>(host, "SELECT cover_page FROM orders WHERE id=$id", c => c.Parameters.AddWithValue("$id", orderId)));
        Assert.Equal(0L, await ScalarAsync<long>(host, "SELECT COUNT(*) FROM users WHERE openid='TEST-AUDIT-TEMP-USER' AND temp_until IS NOT NULL"));
        Assert.Equal("used", await ScalarAsync<string>(host, "SELECT status FROM license_keys WHERE key=$k", c => c.Parameters.AddWithValue("$k", key)));
        Assert.Equal(orderId, await ScalarAsync<long>(host, "SELECT order_id FROM license_keys WHERE key=$k", c => c.Parameters.AddWithValue("$k", key)));
        var ordersBefore = await ScalarAsync<long>(host, "SELECT COUNT(*) FROM orders");
        var rawSecond = await SendRawAsync(host, HttpMethod.Post, "/api/submit_order", new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"), bearer: user);
        Assert.Equal(HttpStatusCode.Forbidden, rawSecond.Status);
        Assert.Equal(ordersBefore, await ScalarAsync<long>(host, "SELECT COUNT(*) FROM orders"));

        // 管理员仍可按 payload 设置 is_admin_print=true（仅非管理员被强制归零），也允许重复下单。
        var adminBody = new JsonObject
        {
            ["client"] = "wechat", ["is_admin_print"] = true, ["cover_page"] = true,
            ["files"] = new JsonArray(new JsonObject { ["file_name"] = "TEST-audit-admin.pdf", ["page_count"] = 2, ["copies"] = 1, ["duplex"] = "on" }),
        };
        var adminCreated = await SendJsonAsync(host, HttpMethod.Post, "/api/submit_order", adminBody, bearer: super);
        Assert.True(adminCreated["success"]?.GetValue<bool>() == true, adminCreated.ToJsonString());
        var adminOrderId = adminCreated["order_id"]!.GetValue<long>();
        Assert.Equal(1L, await ScalarAsync<long>(host, "SELECT is_admin_print FROM orders WHERE id=$id", c => c.Parameters.AddWithValue("$id", adminOrderId)));
        Assert.Equal(1L, await ScalarAsync<long>(host, "SELECT cover_page FROM orders WHERE id=$id", c => c.Parameters.AddWithValue("$id", adminOrderId)));
    }

    [Fact]
    public async Task Revoked_license_rejected_and_avatar_only_update_keeps_nickname_with_webp_at_offset_8()
    {
        var host = await StartAsync("license-avatar");
        await using var guard = host;
        var super = await LoginAsync(host, "TEST-SUPER-OPENID");
        var user = await LoginAsync(host, "TEST-AUDIT-AVATAR");
        var made = await SendJsonAsync(host, HttpMethod.Post, "/api/license/create", new JsonObject { ["type"] = "temp", ["validity_minutes"] = 30 }, bearer: super);
        var key = made["key"]!.GetValue<string>();
        await ExecSqlAsync(host, "UPDATE license_keys SET status='revoked' WHERE key=$k", c => c.Parameters.AddWithValue("$k", key));
        var redeemRaw = await SendRawAsync(host, HttpMethod.Post, "/api/license/redeem", new StringContent(new JsonObject { ["key"] = key }.ToJsonString(), Encoding.UTF8, "application/json"), bearer: user);
        Assert.Equal(HttpStatusCode.BadRequest, redeemRaw.Status);
        Assert.Contains("作废", redeemRaw.Text);
        Assert.Equal("revoked", await ScalarAsync<string>(host, "SELECT status FROM license_keys WHERE key=$k", c => c.Parameters.AddWithValue("$k", key)));
        Assert.Equal(0L, await ScalarAsync<long>(host, "SELECT COUNT(*) FROM license_keys WHERE key=$k AND used_by IS NOT NULL", c => c.Parameters.AddWithValue("$k", key)));

        var named = await SendRawAsync(host, HttpMethod.Post, "/api/profile", new StringContent(new JsonObject { ["nickname"] = "头像昵称" }.ToJsonString(), Encoding.UTF8, "application/json"), bearer: user);
        Assert.Equal(HttpStatusCode.OK, named.Status);
        byte[] webp = new byte[24];
        "RIFF"u8.ToArray().CopyTo(webp, 0); webp[4] = 12; webp[8] = (byte)'W'; webp[9] = (byte)'E'; webp[10] = (byte)'B'; webp[11] = (byte)'P';
        "VP8 "u8.ToArray().CopyTo(webp, 12);
        using (var form = new MultipartFormDataContent())
        {
            var fc = new ByteArrayContent(webp); fc.Headers.ContentType = new MediaTypeHeaderValue("image/webp");
            form.Add(fc, "avatar", "avatar.webp");
            var uploaded = await SendRawAsync(host, HttpMethod.Post, "/api/profile", form, bearer: user);
            Assert.Equal(HttpStatusCode.OK, uploaded.Status);
        }
        var profile = await SendJsonAsync(host, HttpMethod.Get, "/api/profile", bearer: user);
        Assert.True(profile["success"]?.GetValue<bool>() == true, profile.ToJsonString());
        Assert.Equal("头像昵称", profile["nickname"]!.GetValue<string>());
        Assert.False(string.IsNullOrEmpty(profile["avatar_url"]!.GetValue<string>()));
        var avatarBefore = await ScalarAsync<string>(host, "SELECT COALESCE(avatar_path,'') FROM users WHERE openid='TEST-AUDIT-AVATAR'");
        Assert.EndsWith(".webp", avatarBefore);

        // RIFF+WAVE 不是 WebP：photo 字节偏移必须看 [8..12]，不能把 RIFF 后的任意 4 字节当 WEBP。
        webp[8] = (byte)'W'; webp[9] = (byte)'A'; webp[10] = (byte)'V'; webp[11] = (byte)'E';
        using (var badForm = new MultipartFormDataContent())
        {
            var fc = new ByteArrayContent(webp); fc.Headers.ContentType = new MediaTypeHeaderValue("image/webp");
            badForm.Add(fc, "avatar", "fake.webp");
            var rejected = await SendRawAsync(host, HttpMethod.Post, "/api/profile", badForm, bearer: user);
            Assert.Equal(HttpStatusCode.BadRequest, rejected.Status);
        }
        var afterBad = await SendJsonAsync(host, HttpMethod.Get, "/api/profile", bearer: user);
        Assert.Equal("头像昵称", afterBad["nickname"]!.GetValue<string>());
        Assert.Equal(avatarBefore, await ScalarAsync<string>(host, "SELECT COALESCE(avatar_path,'') FROM users WHERE openid='TEST-AUDIT-AVATAR'"));
    }

    [Fact]
    public async Task Local_thumb_media_query_token_and_bound_member_visibility()
    {
        var host = await StartAsync("local-thumb");
        await using var guard = host;
        var userToken = await LoginAsync(host, "TEST-AUDIT-BOUND");
        var otherToken = await LoginAsync(host, "TEST-AUDIT-OTHER");
        var adminToken = await LoginAsync(host, "TEST-ADMIN-A");
        var adminDeviceToken = await IssueDeviceTokenAsync(host, "dev-audit-stats", "admin");
        await ExecSqlAsync(host, "INSERT INTO orders(id,file,copies,status,created_at,openid,owner_name,order_number,source) VALUES(9901,'audit-local.pdf',1,'sent','2026-12-21 10:00:00','local','成员甲','HN-LOCAL-AUDIT','local')");
        await ExecSqlAsync(host, "INSERT INTO order_files(order_id,file_id,file_name,copies,page_count,price_per_page,total_price,is_free,status,created_at) VALUES(9901,'','audit-local.pdf',1,1,0.2,0.2,0,'sent','2026-12-21 10:00:00')");
        var finance = new JsonObject
        {
            ["config"] = new JsonObject
            {
                ["members"] = new JsonArray(new JsonObject { ["id"] = "m1", ["name"] = "成员甲" }),
                ["memberBindings"] = new JsonArray(new JsonObject { ["openid"] = "TEST-AUDIT-BOUND", ["memberId"] = "m1" }),
            },
        };
        await ExecSqlAsync(host, "INSERT OR REPLACE INTO finance_config(id,data,updated_at,rev) VALUES(1,$d,'2026-12-21 10:00:00',1)", c => c.Parameters.AddWithValue("$d", finance.ToJsonString()));
        var jpeg = new byte[48]; jpeg[0] = 0xFF; jpeg[1] = 0xD8; jpeg[2] = 0xFF; jpeg[3] = 0xE0;
        for (var i = 4; i < jpeg.Length; i++) jpeg[i] = (byte)(i % 251);
        var up = await SendJsonAsync(host, HttpMethod.Post, "/api/local/order_thumb",
            new JsonObject { ["order_number"] = "HN-LOCAL-AUDIT", ["name"] = "Audit-Local.PDF", ["page"] = 1, ["data"] = Convert.ToBase64String(jpeg) },
            printerToken: "TEST-LEGACY-PRINTER-TOKEN");
        Assert.True(up["success"]?.GetValue<bool>() == true, up.ToJsonString());

        var encName = Uri.EscapeDataString("audit-local.pdf");
        var infoUrl = $"/api/local_order_thumb/info?order_number=HN-LOCAL-AUDIT&name={encName}";
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendRawAsync(host, HttpMethod.Get, infoUrl)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendRawAsync(host, HttpMethod.Get, infoUrl, bearer: otherToken)).Status);
        var info = await SendJsonAsync(host, HttpMethod.Get, infoUrl + "&token=" + Uri.EscapeDataString(userToken));
        Assert.True(info["success"]?.GetValue<bool>() == true, info.ToJsonString());
        Assert.Equal(1, info["pages"]!.GetValue<int>());
        var fetchUrl = $"/api/local_order_thumb?order_number=HN-LOCAL-AUDIT&name={encName}&page=1";
        using (var r = await host.Http.GetAsync(fetchUrl + "&token=" + Uri.EscapeDataString(userToken)))
        {
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);
            Assert.Equal(48, (await r.Content.ReadAsByteArrayAsync()).Length);
            Assert.Equal("1", r.Headers.GetValues("X-Preview-Pages").First());
        }
        using (var r = await host.Http.GetAsync(fetchUrl + "&access_token=" + Uri.EscapeDataString(userToken)))
        {
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);
            Assert.Equal(48, (await r.Content.ReadAsByteArrayAsync()).Length);
        }
        var otherRaw = await SendRawAsync(host, HttpMethod.Get, fetchUrl + "&token=" + Uri.EscapeDataString(otherToken));
        Assert.Equal(HttpStatusCode.Forbidden, otherRaw.Status);
        var adminRaw = await SendRawAsync(host, HttpMethod.Get, fetchUrl, bearer: adminToken);
        Assert.Equal(HttpStatusCode.OK, adminRaw.Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendRawAsync(host, HttpMethod.Get, fetchUrl)).Status);
        // 结算页 has_preview 对本地单文件名大小写/空白归一后命中缩略图（硬规矩 16）。
        var revenue = await SendJsonAsync(host, HttpMethod.Get, "/api/admin/statistics/revenue?start_date=2026-12-21&end_date=2026-12-21", printerToken: adminDeviceToken);
        Assert.True(revenue["success"]?.GetValue<bool>() == true, revenue.ToJsonString());
        var localStat = revenue["data"]!["orders"]!.AsArray().OfType<JsonObject>().Single(o => o["order_number"]!.GetValue<string>() == "HN-LOCAL-AUDIT");
        Assert.True(localStat["files"]![0]!["has_preview"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Saved_price_revenue_and_disk_preview_fallbacks_share_consistent_has_preview()
    {
        var host = await StartAsync("saved-price-preview-fallback");
        await using var guard = host;
        var adminDevice = await IssueDeviceTokenAsync(host, "dev-audit-fix", "admin");
        var adminBearer = await LoginAsync(host, "TEST-ADMIN-A");
        await File.WriteAllTextAsync(host.Options.PricingPath, new JsonObject
        {
            ["simplex_price"] = 0.3, ["duplex_price"] = 0.4, ["cover_page_price"] = 0.1,
            ["color_simplex_price"] = 0.4, ["color_duplex_price"] = 0.6,
        }.ToJsonString());
        await ExecSqlAsync(host, """
            INSERT INTO orders(id,file_id,file,copies,status,created_at,openid,duplex,page_count,price_per_page,total_price,is_free,order_number,source,owner_name,is_admin_print)
            VALUES
                (9910,NULL,'TEST-saved.pdf',1,'sent','2026-12-21 10:00:00','TEST-AUDIT-SAVED','on',8,0.25,1.8,0,'TEST-ORDER-SAVED','wechat','TEST-OWNER-SAVED',0),
                (9911,NULL,'TEST-Disk.PDF',1,'sent','2026-12-21 10:00:00','local','off',1,0.2,0.2,0,'TEST-ORDER-DISK','local','TEST-OWNER-SAVED',0),
                (9912,NULL,'TEST-no-cache.pdf',1,'sent','2026-12-21 10:00:00','local','off',1,0.2,0,0,'TEST-ORDER-NOCACHE','local','TEST-OWNER-SAVED',0);
            INSERT INTO order_files(id,order_id,file_id,file_name,copies,page_count,price_per_page,total_price,is_free,status,created_at,duplex)
            VALUES
                (9920,9910,'','TEST-saved.pdf',1,8,0.25,1.8,0,'sent','2026-12-21 10:00:00','on'),
                (9921,9911,'','TEST-Disk.PDF',1,1,0.2,0.2,0,'sent','2026-12-21 10:00:00','off'),
                (9922,9912,'TEST-NO-CACHE-FILE','TEST-no-cache.pdf',1,1,0.2,0,0,'sent','2026-12-21 10:00:00','off');
            """);
        var thumbDir = Path.Combine(host.Options.UploadDirectory, "local_thumbs", "TEST-ORDER-DISK");
        Directory.CreateDirectory(thumbDir);
        var thumbBytes = new byte[40];
        thumbBytes[0] = 0xFF; thumbBytes[1] = 0xD8; thumbBytes[2] = 0xFF; thumbBytes[3] = 0xE0;
        var key = ThumbnailService.NameKey("TEST-Disk.PDF");
        await File.WriteAllBytesAsync(Path.Combine(thumbDir, key + "_p1.jpg"), thumbBytes);

        // 穿越/符号链接式目录名不得被读：转发到 local_thumbs 外的同名文件也不能命中。
        var outsideDir = Path.Combine(host.Options.UploadDirectory, "evil");
        Directory.CreateDirectory(outsideDir);
        await File.WriteAllBytesAsync(Path.Combine(outsideDir, key + "_p1.jpg"), thumbBytes);
        var unsafeDir = Path.Combine(host.Options.UploadDirectory, "local_thumbs", ".._evil");
        Directory.CreateDirectory(unsafeDir);
        await File.WriteAllBytesAsync(Path.Combine(unsafeDir, key + "_p1.jpg"), thumbBytes);
        Assert.False(ThumbnailService.TryReadLocalThumbFromDisk(host.Options, "../evil", "TEST-Disk.PDF", 1, out _, out _));
        Assert.Equal(0, ThumbnailService.CountLocalThumbPagesOnDisk(host.Options, "../evil", "TEST-Disk.PDF"));
        Assert.True(ThumbnailService.LocalThumbExistsOnDisk(host.Options, "TEST-ORDER-DISK", "TEST-Disk.PDF"));

        var info = await SendJsonAsync(host, HttpMethod.Get,
            "/api/local_order_thumb/info?order_number=TEST-ORDER-DISK&name=" + Uri.EscapeDataString("TEST-Disk.PDF"), bearer: adminBearer);
        Assert.True(info["success"]!.GetValue<bool>(), info.ToJsonString());
        Assert.Equal(1, info["pages"]!.GetValue<int>());
        var fetchPath = "/api/local_order_thumb?order_number=TEST-ORDER-DISK&name=" + Uri.EscapeDataString("TEST-Disk.PDF") + "&page=1";
        using (var mediaReq = new HttpRequestMessage(HttpMethod.Get, fetchPath))
        {
            mediaReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", adminBearer);
            using var mediaResp = await host.Http.SendAsync(mediaReq);
            Assert.Equal(HttpStatusCode.OK, mediaResp.StatusCode);
            Assert.Equal(thumbBytes, await mediaResp.Content.ReadAsByteArrayAsync());
        }
        using (var deviceReq = new HttpRequestMessage(HttpMethod.Get,
                   "/api/admin/local_order_thumb?order_number=TEST-ORDER-DISK&name=" + Uri.EscapeDataString("TEST-Disk.PDF") + "&page=1"))
        {
            deviceReq.Headers.TryAddWithoutValidation("X-Printer-Token", adminDevice);
            using var deviceResp = await host.Http.SendAsync(deviceReq);
            Assert.Equal(HttpStatusCode.OK, deviceResp.StatusCode);
            Assert.Equal(thumbBytes, await deviceResp.Content.ReadAsByteArrayAsync());
        }

        var rev = await SendJsonAsync(host, HttpMethod.Get,
            "/api/admin/statistics/revenue?start_date=2026-12-21&end_date=2026-12-21", printerToken: adminDevice);
        Assert.True(rev["success"]!.GetValue<bool>(), rev.ToJsonString());
        var data = rev["data"]!.AsObject();
        var orders = data["orders"]!.AsArray().OfType<JsonObject>().ToList();
        var saved = orders.Single(o => o["order_number"]!.GetValue<string>() == "TEST-ORDER-SAVED");
        Assert.Equal(1.8, saved["revenue"]!.GetValue<double>(), 2);
        Assert.Equal(1.6, saved["files"]![0]!["calc_price"]!.GetValue<double>(), 2);
        var savedResponse = data["revenue_summary"]!;
        Assert.Equal(2.0, savedResponse["total"]!.GetValue<double>(), 2);
        var byUser = data["by_user"]!.AsArray().OfType<JsonObject>().Single(u => u["openid"]!.GetValue<string>() == "TEST-AUDIT-SAVED");
        Assert.Equal(1.8, byUser["revenue"]!.GetValue<double>(), 2);
        Assert.True(orders.Single(o => o["order_number"]!.GetValue<string>() == "TEST-ORDER-DISK")["files"]![0]!["has_preview"]!.GetValue<bool>());
        Assert.True(orders.Single(o => o["order_number"]!.GetValue<string>() == "TEST-ORDER-NOCACHE")["files"]![0]!["has_preview"]!.GetValue<bool>());

        var owners = await SendJsonAsync(host, HttpMethod.Get,
            "/api/admin/statistics/owners?start_date=2026-12-21&end_date=2026-12-21", printerToken: adminDevice);
        var owner = owners["data"]!["owners"]!.AsArray().OfType<JsonObject>().Single(o => o["owner_name"]!.GetValue<string>() == "TEST-OWNER-SAVED");
        Assert.Equal(2.0, owner["accepted_revenue"]!.GetValue<double>(), 2);
        var months = await SendJsonAsync(host, HttpMethod.Get, "/api/admin/statistics/months", printerToken: adminDevice);
        var month = months["data"]!["months"]!.AsArray().OfType<JsonObject>().Single(m => m["month"]!.GetValue<string>() == "2026-12");
        Assert.Equal(2.0, month["revenue"]!.GetValue<double>(), 2);
    }

    [Fact]
    public async Task Print_success_enforces_single_page_off_direct_price_and_effective_parent_pages_and_cleans_claims()
    {
        var host = await StartAsync("print-gate");
        await using var guard = host;
        var cid = "dev-audit-gate";
        var deviceToken = await IssueDeviceTokenAsync(host, cid, "print", "admin");
        var userToken = await LoginAsync(host, "TEST-AUDIT-GATE");
        await ExecSqlAsync(host, "UPDATE users SET role='user' WHERE openid='TEST-AUDIT-GATE'");
        File.WriteAllText(host.Options.PricingPath, new JsonObject { ["simplex_price"] = 0.2, ["duplex_price"] = 0.3, ["cover_page_price"] = 0.1 }.ToJsonString());
        async Task<long> CreateOrderAsync(string name)
        {
            var body = new JsonObject
            {
                ["target_client_id"] = cid, ["schedule_mode"] = "now", ["client_request_id"] = "TEST-REQ-" + Guid.NewGuid().ToString("N"),
                ["files"] = new JsonArray(new JsonObject { ["file_name"] = name, ["copies"] = 1, ["page_count"] = 2, ["duplex"] = "on", ["page_count_verified"] = true }),
            };
            var created = await SendJsonAsync(host, HttpMethod.Post, "/api/submit_order", body, bearer: userToken);
            Assert.True(created["success"]?.GetValue<bool>() == true, created.ToJsonString());
            return created["order_id"]!.GetValue<long>();
        }
        var orderId = await CreateOrderAsync("TEST-audit-gate.pdf");
        var accept = await SendJsonAsync(host, HttpMethod.Post, "/api/accept_order", new JsonObject { ["order_id"] = orderId }, printerToken: deviceToken, clientId: cid);
        Assert.True(accept["success"]?.GetValue<bool>() == true, accept.ToJsonString());
        var taskId = await ScalarAsync<long>(host, "SELECT id FROM order_files WHERE order_id=$o ORDER BY id LIMIT 1", c => c.Parameters.AddWithValue("$o", orderId));
        await ExecSqlAsync(host, "INSERT OR REPLACE INTO order_claims(order_file_id,client_id,claimed_at) VALUES($t,$c,'2026-12-21 10:00:00')", c => { c.Parameters.AddWithValue("$t", taskId); c.Parameters.AddWithValue("$c", cid); });
        var lifecycle = host.App.Services.GetRequiredService<OrderLifecycleService>();
        var report = new JsonObject { ["page_count"] = 1, ["copies"] = 2, ["duplex"] = "on", ["page_range"] = "" };
        var applied = await lifecycle.ApplyDevicePrintSuccessAsync((int)taskId, cid, report, "新店主", 1);
        Assert.Equal(200, applied.Result.Status);
        var expected = OrderMath.Compute(1, 2, "off", "", "", 0.2m, 0.3m);
        Assert.Equal("off", await ScalarAsync<string>(host, "SELECT duplex FROM order_files WHERE id=$t", c => c.Parameters.AddWithValue("$t", taskId)));
        Assert.Equal(2L, await ScalarAsync<long>(host, "SELECT copies FROM order_files WHERE id=$t", c => c.Parameters.AddWithValue("$t", taskId)));
        Assert.Equal((double)expected.TotalPrice, await ScalarAsync<double>(host, "SELECT total_price FROM order_files WHERE id=$t", c => c.Parameters.AddWithValue("$t", taskId)), 2);
        Assert.Equal(0.2, await ScalarAsync<double>(host, "SELECT price_per_page FROM order_files WHERE id=$t", c => c.Parameters.AddWithValue("$t", taskId)), 2);
        Assert.Equal((double)expected.TotalPrice, await ScalarAsync<double>(host, "SELECT total_price FROM orders WHERE id=$o", c => c.Parameters.AddWithValue("$o", orderId)), 2);
        Assert.Equal((long)expected.TotalPackedPages, await ScalarAsync<long>(host, "SELECT page_count FROM orders WHERE id=$o", c => c.Parameters.AddWithValue("$o", orderId)));
        Assert.Equal("新店主", await ScalarAsync<string>(host, "SELECT owner_name FROM orders WHERE id=$o", c => c.Parameters.AddWithValue("$o", orderId)));
        Assert.Equal(1L, await ScalarAsync<long>(host, "SELECT is_admin_print FROM orders WHERE id=$o", c => c.Parameters.AddWithValue("$o", orderId)));
        Assert.Equal(0L, await ScalarAsync<long>(host, "SELECT COUNT(*) FROM order_claims WHERE order_file_id=$t", c => c.Parameters.AddWithValue("$t", taskId)));

        // reject / abandon / cancel 路径也必须清理领取记录。
        var rOrder = await CreateOrderAsync("TEST-audit-reject.pdf");
        var rTask = await ScalarAsync<long>(host, "SELECT id FROM order_files WHERE order_id=$o ORDER BY id LIMIT 1", c => c.Parameters.AddWithValue("$o", rOrder));
        await ExecSqlAsync(host, "INSERT OR REPLACE INTO order_claims(order_file_id,client_id,claimed_at) VALUES($t,$c,'2026-12-21 10:00:00')", c => { c.Parameters.AddWithValue("$t", rTask); c.Parameters.AddWithValue("$c", cid); });
        Assert.Equal(200, (await lifecycle.RejectOrderAsync(rOrder, cid)).Status);
        Assert.Equal(0L, await ScalarAsync<long>(host, "SELECT COUNT(*) FROM order_claims WHERE order_file_id=$t", c => c.Parameters.AddWithValue("$t", rTask)));

        var aOrder = await CreateOrderAsync("TEST-audit-abandon.pdf");
        var aTask = await ScalarAsync<long>(host, "SELECT id FROM order_files WHERE order_id=$o ORDER BY id LIMIT 1", c => c.Parameters.AddWithValue("$o", aOrder));
        await ExecSqlAsync(host, "INSERT OR REPLACE INTO order_claims(order_file_id,client_id,claimed_at) VALUES($t,$c,'2026-12-21 10:00:00')", c => { c.Parameters.AddWithValue("$t", aTask); c.Parameters.AddWithValue("$c", cid); });
        Assert.Equal(200, (await lifecycle.AbandonOrderAsync(aOrder)).Status);
        Assert.Equal(0L, await ScalarAsync<long>(host, "SELECT COUNT(*) FROM order_claims WHERE order_file_id=$t", c => c.Parameters.AddWithValue("$t", aTask)));

        var cOrder = await CreateOrderAsync("TEST-audit-cancel.pdf");
        var cTask = await ScalarAsync<long>(host, "SELECT id FROM order_files WHERE order_id=$o ORDER BY id LIMIT 1", c => c.Parameters.AddWithValue("$o", cOrder));
        await ExecSqlAsync(host, "INSERT OR REPLACE INTO order_claims(order_file_id,client_id,claimed_at) VALUES($t,$c,'2026-12-21 10:00:00')", c => { c.Parameters.AddWithValue("$t", cTask); c.Parameters.AddWithValue("$c", cid); });
        var cancel = await SendJsonAsync(host, HttpMethod.Post, "/api/cancel_order", new JsonObject { ["order_id"] = cOrder }, bearer: userToken);
        Assert.True(cancel["success"]?.GetValue<bool>() == true, cancel.ToJsonString());
        Assert.Equal(0L, await ScalarAsync<long>(host, "SELECT COUNT(*) FROM order_claims WHERE order_file_id=$t", c => c.Parameters.AddWithValue("$t", cTask)));
    }

    [Fact]
    public async Task Rate_limiter_sweeps_stale_buckets_scheduler_keeps_future_scheduled_and_station_rejects_cross_site()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 21, 0, 0, 0, TimeSpan.Zero));
        var limiter = new InMemoryRateLimiter(clock);
        for (var i = 0; i < 200; i++) Assert.True(limiter.TryAcquire("old:" + i, 1, TimeSpan.FromMinutes(1)));
        clock.Now = clock.Now.AddHours(2);
        for (var i = 0; i < 128; i++) Assert.True(limiter.TryAcquire("new:" + i, 1, TimeSpan.FromMinutes(1)));
        var field = typeof(InMemoryRateLimiter).GetField("_buckets", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        var buckets = field.GetValue(limiter)!;
        var count = (int)buckets.GetType().GetProperty("Count")!.GetValue(buckets)!;
        Assert.Equal(128, count);

        var host = await StartAsync("scheduler-station");
        await using var guard = host;
        await ExecSqlAsync(host, """
            INSERT INTO orders(id,file,copies,status,created_at,order_number,scheduled_at,schedule_mode) VALUES(9101,'TEST-future.pdf',1,'scheduled','2026-12-21 00:00:00','HN-FUTURE-1','2099-01-01 00:00:00','at');
            INSERT INTO order_files(id,order_id,file_name,copies,page_count,status,created_at) VALUES(9201,9101,'TEST-future.pdf',1,1,'scheduled','2020-01-01 00:00:00');
            INSERT INTO orders(id,file,copies,status,created_at,order_number) VALUES(9102,'TEST-past.pdf',1,'queued','2020-01-01 00:00:00','HN-PAST-1');
            INSERT INTO order_files(id,order_id,file_name,copies,page_count,status,created_at) VALUES(9202,9102,'TEST-past.pdf',1,1,'queued','2020-01-01 00:00:00');
            """);
        var timeoutJob = host.App.Services.GetRequiredService<Hn.Backend.Scheduler.TimeoutTasksReclaimJob>();
        await timeoutJob.ExecuteAsync(CancellationToken.None);
        Assert.Equal("scheduled", await ScalarAsync<string>(host, "SELECT status FROM order_files WHERE id=9201"));
        Assert.Equal("timeout", await ScalarAsync<string>(host, "SELECT status FROM order_files WHERE id=9202"));

        var station = host.App.Services.GetRequiredService<Hn.Backend.Station.StationCompatService>();
        var denied = await station.EventAsync("station-a", new JsonObject { ["v"] = 1, ["kind"] = "heartbeat", ["id"] = "TEST-EVT-1", ["station_id"] = "station-b" });
        Assert.Equal(403, denied.Status);
        Assert.Equal("STATION_FORBIDDEN", denied.Body["code"]!.GetValue<string>());

        // 旧版全局 token 带 X-Client-Id 兼容非 publisher 路由；publisher 仍明确拒绝 legacy。
        var pull = await SendJsonAsync(host, HttpMethod.Get, "/api/pull_queued_orders?client_id=dev-legacy&sched_proto=3", printerToken: "TEST-LEGACY-PRINTER-TOKEN", clientId: "dev-legacy");
        Assert.NotEqual(false, pull["success"]?.GetValue<bool>());
        var pub = await SendRawAsync(host, HttpMethod.Get, "/api/publisher/time", printerToken: "TEST-LEGACY-PRINTER-TOKEN", clientId: "dev-legacy");
        Assert.Equal(HttpStatusCode.Forbidden, pub.Status);
        Assert.Contains("DEVICE_TOKEN_REQUIRED", pub.Text);
    }

    private sealed class FakeTimeProvider : TimeProvider
    {
        public DateTimeOffset Now;
        public FakeTimeProvider(DateTimeOffset now) => Now = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
