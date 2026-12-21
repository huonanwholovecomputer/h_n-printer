using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Hn.Core.Duplex;
using Hn.Core.Pages;
using Hn.Backend.Auth;
using Hn.Backend.Data;
using Hn.Backend.Orders;
using Hn.Backend.Users;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Hn.Backend.Tests;

/// <summary>P4-C 订单状态机/人工订正/结算与硬规矩 5/6/7 可红集成测试（临时 Kestrel + SQLite）。</summary>
public class BackendP4CTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "hn-backend-p4c-" + Guid.NewGuid().ToString("N"));
    public BackendP4CTests() => Directory.CreateDirectory(_root);
    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private sealed class CaptureLoggerProvider : ILoggerProvider
    {
        public System.Collections.Concurrent.ConcurrentQueue<string> Entries { get; } = new();
        public ILogger CreateLogger(string categoryName) => new CaptureLogger(categoryName, Entries);
        public void Dispose() { }
        private sealed class CaptureLogger : ILogger
        {
            private readonly string _category; private readonly System.Collections.Concurrent.ConcurrentQueue<string> _entries;
            public CaptureLogger(string category, System.Collections.Concurrent.ConcurrentQueue<string> entries) { _category = category; _entries = entries; }
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
                => _entries.Enqueue(_category + ":" + logLevel + ":" + formatter(state, exception));
        }
    }

    private sealed class FakeWeChat : IWeChatSessionClient
    {
        public Task<WeChatSessionResult> ExchangeAsync(string code, string appId, string appSecret, CancellationToken cancellationToken = default)
        {
            if (code.StartsWith("TEST-CODE-", StringComparison.Ordinal))
                return Task.FromResult(WeChatSessionResult.Success(code["TEST-CODE-".Length..]));
            return Task.FromResult(WeChatSessionResult.Success("wx-" + code));
        }
    }

    private sealed class TestHost : IAsyncDisposable
    {
        public required WebApplication App { get; init; }
        public required HttpClient Http { get; init; }
        public required SqliteConnectionFactory Factory { get; init; }
        public required CaptureLoggerProvider Logs { get; init; }
        public BackendOptions Options { get; init; } = null!;
        public async ValueTask DisposeAsync()
        {
            Http.Dispose();
            try { await App.StopAsync(); } catch (ObjectDisposedException) { }
            await App.DisposeAsync();
        }
    }

    private static async Task<TestHost> StartAsync(string root, Func<BackendOptions, BackendOptions>? configure = null)
    {
        var logs = new CaptureLoggerProvider();
        var options = new BackendOptions
        {
            DatabasePath = Path.Combine(root, "backend.db"), ConversionLockDirectory = Path.Combine(root, "locks"),
            PricingPath = Path.Combine(root, "pricing.json"), RetentionConfigPath = Path.Combine(root, "retention_config.json"),
            AvatarDirectory = Path.Combine(root, "avatars"), PublicBaseUrl = "https://cloud.example.test",
            LoginTokenSecret = "TEST-LOGIN-SECRET-NOT-REAL-0123456789", SuperAdminOpenId = "TEST-SUPER-OPENID",
            AdminOpenIds = new[] { "TEST-ADMIN-A", "TEST-ADMIN-B" }, LegacyPrinterToken = "TEST-LEGACY-PRINTER-TOKEN",
            WeChatAppId = "TEST-WX-APPID", WeChatAppSecret = "TEST-WX-SECRET-NOT-REAL", SchedulerEnabled = false,
        };
        if (configure is not null) options = configure(options);
        var app = BackendApplication.Create(new[] { "--urls", "http://127.0.0.1:0" }, options, new FakeWeChat(), new[] { logs });
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        var http = new HttpClient { BaseAddress = new Uri(address), Timeout = TimeSpan.FromSeconds(20) };
        return new TestHost { App = app, Http = http, Factory = app.Services.GetRequiredService<SqliteConnectionFactory>(), Logs = logs, Options = options };
    }

    private static async Task<(HttpStatusCode Status, JsonObject Body, string Raw)> SendAsync(TestHost host, HttpMethod method, string path,
        object? body = null, string? bearer = null, string? printerToken = null, string? clientId = null, string? rawContent = null)
    {
        using var request = new HttpRequestMessage(method, path);
        if (rawContent is not null) request.Content = new StringContent(rawContent, Encoding.UTF8, "application/json");
        else if (body is JsonObject jo) request.Content = new StringContent(jo.ToJsonString(), Encoding.UTF8, "application/json");
        else if (body is not null) request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        if (bearer is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        if (printerToken is not null) request.Headers.TryAddWithoutValidation("X-Printer-Token", printerToken);
        if (clientId is not null) request.Headers.TryAddWithoutValidation("X-Client-Id", clientId);
        using var response = await host.Http.SendAsync(request);
        var raw = await response.Content.ReadAsStringAsync();
        JsonObject obj;
        try { obj = JsonNode.Parse(raw) as JsonObject ?? new JsonObject(); } catch (JsonException) { obj = new JsonObject(); }
        return (response.StatusCode, obj, raw);
    }

    private static void Ok((HttpStatusCode Status, JsonObject Body, string Raw) r)
        => Assert.True(r.Status == HttpStatusCode.OK && r.Body["success"]?.GetValue<bool>() == true, $"期望成功，实际 {r.Status}: {r.Raw}");

    private static void Fail((HttpStatusCode Status, JsonObject Body, string Raw) r, HttpStatusCode expected, string? contains = null)
    {
        Assert.True(r.Status == expected, $"期望 {expected} 实际 {r.Status}: {r.Raw}");
        Assert.False(r.Body["success"]!.GetValue<bool>());
        if (contains is not null) Assert.Contains(contains, r.Body["message"]?.GetValue<string>() ?? r.Raw);
    }

    private static async Task<string> LoginAsync(TestHost host, string openid)
    {
        var r = await SendAsync(host, HttpMethod.Post, "/api/login", new { code = "TEST-CODE-" + openid });
        Ok(r);
        return r.Body["token"]!.GetValue<string>();
    }

    private static async Task<string> IssueDeviceAsync(TestHost host, string clientId, params string[] scopes)
    {
        var svc = host.App.Services.GetRequiredService<DeviceTokenService>();
        return (await svc.IssueAsync(clientId, "TEST-" + clientId, scopes.Length == 0 ? null : scopes)).Token;
    }

    private static async Task<string> LicensedUserTokenAsync(TestHost host, string openid)
    {
        var super = await LoginAsync(host, "TEST-SUPER-OPENID");
        var user = await LoginAsync(host, openid);
        var made = await SendAsync(host, HttpMethod.Post, "/api/license/create", new { type = "temp", validity_minutes = 30 }, bearer: super);
        Ok(made);
        var redeemed = await SendAsync(host, HttpMethod.Post, "/api/license/redeem", new { key = made.Body["key"]!.GetValue<string>() }, bearer: user);
        Ok(redeemed);
        // P4-G：临时授权在下单时一次性消费；这里把夹具用户提升为长期许可用户（多次下单场景），
        // 临时授权一次性消费另有 BackendP4GAuditTests 专门覆盖。
        await using (var conn = await host.Factory.OpenAsync())
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "UPDATE users SET role='user', temp_until=NULL WHERE openid=$o";
            cmd.Parameters.AddWithValue("$o", openid);
            await cmd.ExecuteNonQueryAsync();
        }
        return user;
    }

    private static async Task<JsonObject> SubmitAsync(TestHost host, string bearer, string sourceClient = "wechat", object? extra = null)
    {
        var files = new JsonArray
        {
            new JsonObject { ["file_name"] = "TEST-A.pdf", ["page_count"] = 10, ["copies"] = 2, ["duplex"] = "on", ["page_range"] = "1-5", ["simplex_pages"] = "1" },
            new JsonObject { ["file_name"] = "TEST-B.pdf", ["page_count"] = 1, ["copies"] = 1, ["duplex"] = "on" },
        };
        var body = new JsonObject { ["client"] = sourceClient, ["duplex"] = "on", ["files"] = files, ["remark"] = "TEST-REMARK" };
        if (extra is JsonObject eo) foreach (var kv in eo) body[kv.Key] = kv.Value?.DeepClone();
        var r = await SendAsync(host, HttpMethod.Post, "/api/submit_order", body, bearer: bearer);
        Ok(r);
        return r.Body;
    }

    private static async Task<string> RepoFileAsync(string relative)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, relative);
            if (File.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }
        await Task.CompletedTask;
        Assert.Fail("找不到仓库夹具: " + relative);
        return "";
    }

    // ==================== 1. 生命周期/鉴权 ====================

    [Fact]
    public async Task Order_lifecycle_parent_child_query_cancel_accept_reject_abandon_and_auth()
    {
        await using var host = await StartAsync(_root);
        var userA = await LicensedUserTokenAsync(host, "TEST-ORDER-USER-A");
        var userB = await LoginAsync(host, "TEST-ORDER-USER-B");
        var guest = await LoginAsync(host, "TEST-GUEST-C");
        var printToken = await IssueDeviceAsync(host, "TEST-CLIENT-PRINT", "print");
        var adminOnly = await IssueDeviceAsync(host, "TEST-CLIENT-ADMIN", "admin");

        // guest 未授权不可建单；接受/拒绝/放弃等设备接口只认 X-Printer-Token 且需 print scope。
        var guestSubmit = await SendAsync(host, HttpMethod.Post, "/api/submit_order", new { files = new[] { new { file_name = "TEST-G.pdf", page_count = 2 } } }, bearer: guest);
        Fail(guestSubmit, HttpStatusCode.Forbidden, "许可");
        Fail(await SendAsync(host, HttpMethod.Post, "/api/submit_order", new { files = new[] { new { file_name = "TEST-G.pdf" } } }, printerToken: printToken), HttpStatusCode.Unauthorized);
        Fail(await SendAsync(host, HttpMethod.Post, "/api/accept_order", new { order_id = 1 }, printerToken: adminOnly), HttpStatusCode.Forbidden, "print");
        Fail(await SendAsync(host, HttpMethod.Post, "/api/accept_order", new { order_id = 1 }), HttpStatusCode.Forbidden, "token");
        Fail(await SendAsync(host, HttpMethod.Get, "/api/orders"), HttpStatusCode.Unauthorized, "未登录");

        var created = await SubmitAsync(host, userA, "wechat", new JsonObject { ["source"] = "local" });
        var orderId = created["order_id"]!.GetValue<long>();
        Assert.Equal("wechat", created["source"]!.GetValue<string>()); // payload 的 source 不能改写入口来源
        Assert.Equal(1.60 + 0.20, created["total_price"]!.GetValue<double>(), 6);
        var files = created["files"]!.AsArray();
        Assert.Equal(2, files.Count);
        var f0 = files[0]!.AsObject();
        Assert.Equal(5, f0["effective_pages"]!.GetValue<int>());
        Assert.Equal(10, f0["total_pages"]!.GetValue<int>()); // 5 有效页/份 ×2 份
        Assert.Equal(6, f0["total_sheets"]!.GetValue<int>()); // 单面 1 页 + 双面 4 页=3 张/份 ×2
        Assert.Equal(2, f0["calc_dup_sheets"]!.GetValue<int>());
        Assert.Equal(1, f0["calc_single_sheets"]!.GetValue<int>());
        var f1 = files[1]!.AsObject();
        Assert.Equal("off", f1["duplex"]!.GetValue<string>()); // 1 页硬闸门
        Assert.Equal(1, f1["total_pages"]!.GetValue<int>());

        // 我的订单列表分页/字段
        var listed = await SendAsync(host, HttpMethod.Get, "/api/orders?page=1&per_page=10", bearer: userA);
        Ok(listed);
        Assert.Equal(1, listed.Body["total"]!.GetValue<int>());
        var row = listed.Body["orders"]![0]!.AsObject();
        Assert.Equal(orderId, row["order_id"]!.GetValue<long>());
        Assert.Equal(11, row["total_pages"]!.GetValue<int>());
        Assert.Equal(7, row["total_sheets"]!.GetValue<int>());
        Assert.Equal(2, row["file_count"]!.GetValue<int>());
        Fail(await SendAsync(host, HttpMethod.Get, "/api/orders?source=invalid", bearer: userA), HttpStatusCode.BadRequest);
        // 他人不可读取详情/价格/取消：非管理员不泄露存在性 404，取消为 403。
        Fail(await SendAsync(host, HttpMethod.Get, $"/api/order/{orderId}", bearer: userB), HttpStatusCode.NotFound);
        Fail(await SendAsync(host, HttpMethod.Get, $"/api/order_price/{orderId}", bearer: userB), HttpStatusCode.NotFound);
        Fail(await SendAsync(host, HttpMethod.Post, "/api/cancel_order", new { order_id = orderId }, bearer: userB), HttpStatusCode.Forbidden);
        var super = await LoginAsync(host, "TEST-SUPER-OPENID");
        Ok(await SendAsync(host, HttpMethod.Get, $"/api/order/{orderId}", bearer: super)); // 管理员/超管可读详情（审计修复）
        // 对账价格接口管理员可读他人订单（Python get_order_price 的 admin 分支），普通他人仍 404。
        Ok(await SendAsync(host, HttpMethod.Get, $"/api/order_price/{orderId}", bearer: super));

        // 接单 → accepted
        Fail(await SendAsync(host, HttpMethod.Post, "/api/accept_order", new { order_id = "01" }, printerToken: printToken), HttpStatusCode.BadRequest, "order_id");
        Ok(await SendAsync(host, HttpMethod.Post, "/api/accept_order", new { order_id = orderId }, printerToken: printToken));
        var accepted = await SendAsync(host, HttpMethod.Get, $"/api/order/{orderId}", bearer: userA);
        Assert.Equal("accepted", accepted.Body["status"]!.GetValue<string>());
        Assert.All(accepted.Body["files"]!.AsArray(), f => Assert.Equal("accepted", f!["status"]!.GetValue<string>()));
        // 放弃打印（已 accepted 的非 sent 子任务）→ abandoned
        Ok(await SendAsync(host, HttpMethod.Post, "/api/abandon_order", new { order_id = orderId }, printerToken: printToken));
        Assert.Equal("abandoned", (await SendAsync(host, HttpMethod.Get, $"/api/order/{orderId}", bearer: userA)).Body["status"]!.GetValue<string>());
        // 已放弃终态不能再被用户取消
        Fail(await SendAsync(host, HttpMethod.Post, "/api/cancel_order", new { order_id = orderId }, bearer: userA), HttpStatusCode.BadRequest);

        // 第二单：接单后用户取消 → canceled，取消不可重复，设备不可接受已取消单（409）。
        var o2 = await SubmitAsync(host, userA);
        var id2 = o2["order_id"]!.GetValue<long>();
        // 未接单前设备可拒绝 → rejected
        Ok(await SendAsync(host, HttpMethod.Post, "/api/reject_order", new { order_id = id2 }, printerToken: printToken));
        Assert.Equal("rejected", (await SendAsync(host, HttpMethod.Get, $"/api/order/{id2}", bearer: userA)).Body["status"]!.GetValue<string>());
        Fail(await SendAsync(host, HttpMethod.Post, "/api/cancel_order", new { order_id = id2 }, bearer: userA), HttpStatusCode.BadRequest);

        var o3 = await SubmitAsync(host, userA, "app", new JsonObject { ["schedule_mode"] = "countdown", ["countdown_seconds"] = 3600 });
        var id3 = o3["order_id"]!.GetValue<long>();
        Assert.Equal("scheduled", o3["status"]!.GetValue<string>());
        Assert.Equal("app", o3["source"]!.GetValue<string>());
        var sch = await SendAsync(host, HttpMethod.Get, $"/api/order/{id3}", bearer: userA);
        Assert.False(string.IsNullOrEmpty(sch.Body["order"]!["scheduled_at"]!.GetValue<string>()));
        Ok(await SendAsync(host, HttpMethod.Post, "/api/cancel_order", new { order_id = id3 }, bearer: userA));
        Assert.Equal("canceled", (await SendAsync(host, HttpMethod.Get, $"/api/order/{id3}", bearer: userA)).Body["status"]!.GetValue<string>());
        Fail(await SendAsync(host, HttpMethod.Post, "/api/accept_order", new { order_id = id3 }, printerToken: printToken), HttpStatusCode.Conflict);
        Fail(await SendAsync(host, HttpMethod.Post, "/api/reject_order", new { order_id = id3 }, printerToken: printToken), HttpStatusCode.Conflict);
        Fail(await SendAsync(host, HttpMethod.Post, "/api/cancel_order", new { order_id = id3 }, bearer: userA), HttpStatusCode.BadRequest);

        var o4 = await SubmitAsync(host, userA);
        var id4 = o4["order_id"]!.GetValue<long>();
        Ok(await SendAsync(host, HttpMethod.Post, "/api/accept_order", new { order_id = id4 }, printerToken: printToken));
        Ok(await SendAsync(host, HttpMethod.Post, "/api/cancel_order", new { order_id = id4 }, bearer: userA));
        var canceled = await SendAsync(host, HttpMethod.Get, $"/api/order/{id4}", bearer: userA);
        Assert.Equal("canceled", canceled.Body["status"]!.GetValue<string>());
        Assert.All(canceled.Body["files"]!.AsArray(), f => Assert.Equal("canceled", f!["status"]!.GetValue<string>()));

        // 下一订单号幂等 + 预留单纯关闭删除 / 已报价关闭保留 abandoned
        var n1 = await SendAsync(host, HttpMethod.Get, "/api/next_order_number?request_id=TEST-REQ-1&owner_name=%E6%B5%8B%E8%AF%95%E5%BA%97", printerToken: printToken);
        Ok(n1);
        var num1 = n1.Body["order_number"]!.GetValue<string>();
        Assert.Matches(@"^HN\d{8}-\d{4}$", num1);
        Assert.False(n1.Body["reused"]!.GetValue<bool>());
        var n1b = await SendAsync(host, HttpMethod.Get, "/api/next_order_number?request_id=TEST-REQ-1", printerToken: printToken);
        Assert.True(n1b.Body["reused"]!.GetValue<bool>());
        Assert.Equal(num1, n1b.Body["order_number"]!.GetValue<string>());
        var abandonPure = await SendAsync(host, HttpMethod.Post, "/api/abandon_reserved_order", new { order_number = num1 }, printerToken: printToken);
        Ok(abandonPure);
        await using (var conn = await host.Factory.OpenAsync(readOnly: true))
        {
            await using var q = conn.CreateCommand(); q.CommandText = "SELECT COUNT(*) FROM orders WHERE order_number=$n"; q.Parameters.AddWithValue("$n", num1);
            Assert.Equal(0L, (long)(await q.ExecuteScalarAsync())!);
        }
        var n2 = await SendAsync(host, HttpMethod.Get, "/api/next_order_number?request_id=TEST-REQ-2", printerToken: printToken);
        var num2 = n2.Body["order_number"]!.GetValue<string>();
        Ok(await SendAsync(host, HttpMethod.Post, "/api/abandon_reserved_order", new { order_number = num2, total_price = 2.5, owner_name = "TEST-OWNER", is_admin_print = false }, printerToken: printToken));
        await using (var conn = await host.Factory.OpenAsync(readOnly: true))
        {
            await using var q = conn.CreateCommand(); q.CommandText = "SELECT status,total_price,owner_name,is_admin_print,source FROM orders WHERE order_number=$n"; q.Parameters.AddWithValue("$n", num2);
            await using var r = await q.ExecuteReaderAsync(); Assert.True(await r.ReadAsync());
            Assert.Equal("abandoned", r.GetString(0)); Assert.Equal(2.5, r.GetDouble(1)); Assert.Equal("TEST-OWNER", r.GetString(2)); Assert.Equal(0, r.GetInt32(3)); Assert.Equal("local", r.GetString(4));
        }
        // order_id 严格十进制 + 不存在的单
        Fail(await SendAsync(host, HttpMethod.Get, "/api/order/abc", bearer: userA), HttpStatusCode.NotFound);
        Fail(await SendAsync(host, HttpMethod.Post, "/api/accept_order", new { order_id = 999999 }, printerToken: printToken), HttpStatusCode.NotFound);
        Fail(await SendAsync(host, HttpMethod.Post, "/api/accept_order", new { order_id = "1.0" }, printerToken: printToken), HttpStatusCode.BadRequest);
        Fail(await SendAsync(host, HttpMethod.Post, "/api/accept_order", rawContent: "{\"order_id\":1.0}", printerToken: printToken), HttpStatusCode.BadRequest);
        Fail(await SendAsync(host, HttpMethod.Post, "/api/accept_order", rawContent: "{\"order_id\":\"01\"}", printerToken: printToken), HttpStatusCode.BadRequest);
    }

    // ==================== 2. 硬规矩 5 来源锁 + 本地单 ====================

    [Fact]
    public async Task HardRule5_source_locked_and_local_order_report_status_stage_coverage()
    {
        await using var host = await StartAsync(_root);
        var userA = await LicensedUserTokenAsync(host, "TEST-SOURCE-USER");
        var printToken = await IssueDeviceAsync(host, "TEST-CLIENT-LOCAL", "print");
        var cloud = await SubmitAsync(host, userA, "app");
        var cloudId = cloud["order_id"]!.GetValue<long>();
        var cloudNumber = cloud["order_number"]!.GetValue<string>();
        Assert.Equal("app", cloud["source"]!.GetValue<string>());

        // 本地单上报尝试改已有云端单：必须忽略并留日志，source/openid/子任务均不变。
        var mutation = new JsonObject
        {
            ["order_number"] = cloudNumber, ["source"] = "local", ["status"] = "sent", ["total_price"] = 999,
            ["owner_name"] = "TEST-HIJACK", ["is_admin_print"] = false,
            ["files"] = new JsonArray(new JsonObject { ["file_name"] = "TEST-HIJACK.pdf", ["copies"] = 1, ["page_count"] = 1, ["duplex"] = "on", ["cost"] = 999 }),
        };
        var hijack = await SendAsync(host, HttpMethod.Post, "/api/local_orders", mutation, printerToken: printToken);
        Ok(hijack);
        Assert.True(hijack.Body["ignored"]!.GetValue<bool>());
        var detailAfter = await SendAsync(host, HttpMethod.Get, $"/api/order/{cloudId}", bearer: userA);
        Assert.Equal("app", detailAfter.Body["source"]!.GetValue<string>());
        Assert.Equal(2, detailAfter.Body["files"]!.AsArray().Count);
        Assert.NotEqual(999d, detailAfter.Body["total_price"]!.GetValue<double>());
        Assert.Contains(host.Logs.Entries, e => e.Contains("local_orders rejected source mutation") && e.Contains(cloudNumber));
        Assert.DoesNotContain(host.Logs.Entries, e => e.Contains("TEST-SECRET-LEAK"));

        // 同一云单通过 local_order_status / metrics / order_stage 也被忽略并留证。
        var cloudFail = await SendAsync(host, HttpMethod.Post, "/api/local_order_status", new { order_number = cloudNumber, status = "failed", reason = "TEST-HIJACK" }, printerToken: printToken);
        Ok(cloudFail); Assert.True(cloudFail.Body["ignored"]!.GetValue<bool>());
        var cloudMetrics = await SendAsync(host, HttpMethod.Post, "/api/local_order_metrics", new { order_number = cloudNumber, files = new[] { new { file_name = "TEST-A.pdf", run_id = "TEST-RUN-0", cov_milli = "500,500" } } }, printerToken: printToken);
        Ok(cloudMetrics); Assert.True(cloudMetrics.Body["ignored"]!.GetValue<bool>());
        var cloudStage = await SendAsync(host, HttpMethod.Post, "/api/local/order_stage", new { order_number = cloudNumber, stage = "pass2_skipped" }, printerToken: printToken);
        Ok(cloudStage); Assert.True(cloudStage.Body["ignored"]!.GetValue<bool>());
        Assert.Equal("app", (await SendAsync(host, HttpMethod.Get, $"/api/order/{cloudId}", bearer: userA)).Body["source"]!.GetValue<string>());

        // 本地预留号（source=local）上报完整文件：reserved → sent；重复上报已 sent 幂等跳过。
        var next = await SendAsync(host, HttpMethod.Get, "/api/next_order_number?request_id=TEST-LOCAL-1&owner_name=TEST-STAFF", printerToken: printToken);
        var localNo = next.Body["order_number"]!.GetValue<string>();
        var reservedBody = new JsonObject
        {
            ["order_number"] = localNo, ["status"] = "reserved", ["total_price"] = 1.0, ["owner_name"] = "TEST-STAFF", ["is_admin_print"] = false, ["remark"] = "TEST-LOCAL-REMARK",
            ["source"] = "wechat", // 即使 payload 声称 wechat，本地入口也只能写/保持 local（硬规矩 5）
            ["files"] = new JsonArray(new JsonObject { ["file_name"] = "TEST-Local-A.pdf", ["copies"] = 2, ["page_count"] = 4, ["duplex"] = "on", ["page_range"] = "1-3", ["simplex_pages"] = "2", ["cost"] = 1.0 }),
        };
        var reserved = await SendAsync(host, HttpMethod.Post, "/api/local_orders", reservedBody, printerToken: printToken);
        Ok(reserved);
        Assert.Equal("local", reserved.Body["source"]!.GetValue<string>());
        Assert.Equal("reserved", reserved.Body["status"]!.GetValue<string>());
        var localId = reserved.Body["order_id"]!.GetValue<long>();
        Assert.Equal(6, reserved.Body["page_count"]!.GetValue<int>()); // 3 有效页×2 份
        Assert.Equal(6, reserved.Body["total_sheets"]!.GetValue<int>()); // 含第2页单面：3张/份×2
        // 重复上报同一已 sent 状态直接跳过
        reservedBody["status"] = "sent"; reservedBody["total_price"] = 1.6;
        Ok(await SendAsync(host, HttpMethod.Post, "/api/local_orders", reservedBody, printerToken: printToken));
        var again = await SendAsync(host, HttpMethod.Post, "/api/local_orders", reservedBody, printerToken: printToken);
        Ok(again);
        Assert.Equal("订单已存在，跳过同步", again.Body["message"]!.GetValue<string>());
        await using (var conn = await host.Factory.OpenAsync(readOnly: true))
        {
            await using var q = conn.CreateCommand(); q.CommandText = "SELECT source,status,openid,created_at,total_price,is_admin_print,remark FROM orders WHERE id=$id"; q.Parameters.AddWithValue("$id", localId);
            await using var r = await q.ExecuteReaderAsync(); Assert.True(await r.ReadAsync());
            Assert.Equal("local", r.GetString(0)); Assert.Equal("sent", r.GetString(1)); Assert.Equal("local", r.GetString(2));
            Assert.Equal(1.6, r.GetDouble(4)); Assert.Equal(0, r.GetInt32(5)); Assert.Equal("TEST-LOCAL-REMARK", r.GetString(6));
        }

        // 本地单失败上报 → failed/reject_reason；重复幂等；终态 canceled 不覆盖。
        var failed = await SendAsync(host, HttpMethod.Post, "/api/local_order_status", new { order_number = localNo, status = "failed", reason = "TEST-PAPER-JAM" }, printerToken: printToken);
        Ok(failed); Assert.True(failed.Body["changed"]!.GetValue<bool>());
        Assert.Equal("failed", failed.Body["status"]!.GetValue<string>());
        var failedAgain = await SendAsync(host, HttpMethod.Post, "/api/local_order_status", new { order_number = localNo, status = "failed" }, printerToken: printToken);
        Ok(failedAgain); Assert.False(failedAgain.Body["changed"]!.GetValue<bool>());
        Fail(await SendAsync(host, HttpMethod.Post, "/api/local_order_status", new { order_number = localNo, status = "sent" }, printerToken: printToken), HttpStatusCode.BadRequest);
        // 手动双面显示层阶段：pass1 → pass2_wait → 清空不改变 status；恢复仅显式 restore+清空才 failed→sent。
        Ok(await SendAsync(host, HttpMethod.Post, "/api/local/order_stage", new { order_number = localNo, stage = "pass1" }, printerToken: printToken));
        var waitStage = await SendAsync(host, HttpMethod.Post, "/api/local/order_stage", new { order_number = localNo, stage = "pass2_wait", reason = "等待翻纸" }, printerToken: printToken);
        Ok(waitStage); Assert.Equal("failed", waitStage.Body["status"]!.GetValue<string>());
        Assert.Equal("pass1", waitStage.Body["previous_stage"]!.GetValue<string>());
        Fail(await SendAsync(host, HttpMethod.Post, "/api/local/order_stage", new { order_number = localNo, stage = "bogus" }, printerToken: printToken), HttpStatusCode.BadRequest);
        var noRestore = await SendAsync(host, HttpMethod.Post, "/api/local/order_stage", new { order_number = localNo, stage = "", restore = false }, printerToken: printToken);
        Assert.Equal("failed", noRestore.Body["status"]!.GetValue<string>());
        var restored = await SendAsync(host, HttpMethod.Post, "/api/local/order_stage", new { order_number = localNo, stage = "", restore = true }, printerToken: printToken);
        Ok(restored); Assert.Equal("sent", restored.Body["status"]!.GetValue<string>());
        Assert.Equal("failed", restored.Body["previous_status"]!.GetValue<string>());

        // 覆盖率：同 run_id 重放不翻倍；ms 值 0..1000；avg_cov 百分比 0..100；equiv5=sum/50。
        var metric = new JsonObject
        {
            ["order_number"] = localNo,
            ["files"] = new JsonArray(new JsonObject
            {
                ["file_name"] = "TEST-Local-A.pdf", ["run_id"] = "TEST-RUN-1", ["printed_at"] = "2026-12-21 12:00:00",
                ["page_count"] = 6, ["cov_milli"] = new JsonArray(120, 300, 500, 200, 0, 99999),
            }),
        };
        var m1 = await SendAsync(host, HttpMethod.Post, "/api/local_order_metrics", metric, printerToken: printToken);
        Ok(m1); Assert.Equal(1, m1.Body["inserted"]!.GetValue<int>());
        var m1b = await SendAsync(host, HttpMethod.Post, "/api/local_order_metrics", metric, printerToken: printToken);
        Ok(m1b); Assert.Equal(0, m1b.Body["inserted"]!.GetValue<int>());
        // mili clamped [120,300,500,200,0,1000]: sum=2120, avg=2120/6/10=35.33, equiv5=2120/50=42.40
        Assert.Equal(35.33, m1b.Body["coverage_avg"]!.GetValue<double>(), 2);
        Assert.Equal(42.40, m1b.Body["coverage_equiv"]!.GetValue<double>(), 2);
        await using (var conn = await host.Factory.OpenAsync(readOnly: true))
        {
            await using var q = conn.CreateCommand(); q.CommandText = "SELECT id FROM order_files WHERE order_id=$id ORDER BY id LIMIT 1"; q.Parameters.AddWithValue("$id", localId);
            var fileId = (long)(await q.ExecuteScalarAsync())!;
            var cov = await SendAsync(host, HttpMethod.Get, $"/api/order_file/{fileId}/coverage", printerToken: printToken);
            Ok(cov);
            Assert.Equal("TEST-Local-A.pdf", cov.Body["file_name"]!.GetValue<string>());
            var runs = cov.Body["runs"]!.AsArray();
            Assert.Single(runs);
            Assert.Equal(6, runs[0]!["pages"]!.GetValue<int>());
            Assert.Equal(1000, runs[0]!["cov_milli"]!.AsArray()[5]!.GetValue<int>());
            Assert.Equal(35.33, runs[0]!["avg_cov"]!.GetValue<double>(), 2);
        }
        Fail(await SendAsync(host, HttpMethod.Get, "/api/order_file/999999/coverage", printerToken: printToken), HttpStatusCode.NotFound);
        Fail(await SendAsync(host, HttpMethod.Post, "/api/local_order_metrics", new { order_number = localNo, files = Array.Empty<object>() }, printerToken: printToken), HttpStatusCode.BadRequest);
        Fail(await SendAsync(host, HttpMethod.Post, "/api/local_order_metrics", new { order_number = localNo, files = new[] { new { file_name = "TEST-Local-A.pdf", run_id = "TEST-R", cov_milli = "bad" } } }, printerToken: printToken), HttpStatusCode.BadRequest);

        // 本地单只写 local：无占位时直接上报创建 source 也为 local，不允许 payload 篡改。
        var offline = new JsonObject
        {
            ["order_number"] = "TEST-LOCAL-OFFLINE-001", ["status"] = "sent", ["total_price"] = 0.5, ["owner_name"] = "TEST-STAFF", ["source"] = "app",
            ["files"] = new JsonArray(new JsonObject { ["file_name"] = "TEST-Off.pdf", ["copies"] = 1, ["page_count"] = 2, ["duplex"] = "on", ["cost"] = 0.5 }),
        };
        var off = await SendAsync(host, HttpMethod.Post, "/api/local_orders", offline, printerToken: printToken);
        Ok(off); Assert.Equal("local", off.Body["source"]!.GetValue<string>());
        // 本地单源被恶意手动改成云端后被来源闸门拒绝（SQL guarded UPDATE + 日志）。
        await using (var conn = await host.Factory.OpenAsync())
        {
            await using var cmd = conn.CreateCommand(); cmd.CommandText = "UPDATE orders SET source='wechat', openid='TEST-OTHER', status='reserved' WHERE id=$id"; cmd.Parameters.AddWithValue("$id", off.Body["order_id"]!.GetValue<long>());
            await cmd.ExecuteNonQueryAsync();
        }
        offline["order_number"] = "TEST-LOCAL-OFFLINE-001";
        var rejected = await SendAsync(host, HttpMethod.Post, "/api/local_orders", offline, printerToken: printToken);
        Ok(rejected); Assert.True(rejected.Body["ignored"]!.GetValue<bool>());
        await using (var conn = await host.Factory.OpenAsync(readOnly: true))
        {
            await using var cmd = conn.CreateCommand(); cmd.CommandText = "SELECT source FROM orders WHERE id=$id"; cmd.Parameters.AddWithValue("$id", off.Body["order_id"]!.GetValue<long>());
            Assert.Equal("wechat", await cmd.ExecuteScalarAsync() as string);
        }
    }

    // ==================== 3. 硬规矩 6 人工订正 + 设备终裁 ====================

    [Fact]
    public async Task HardRule6_manual_fix_terminal_only_and_device_print_success_overrides_any_terminal()
    {
        await using var host = await StartAsync(_root);
        var user = await LicensedUserTokenAsync(host, "TEST-RULE6-USER");
        var printToken = await IssueDeviceAsync(host, "TEST-CLIENT-PRINT6", "print");
        var adminToken = await IssueDeviceAsync(host, "TEST-CLIENT-ADMIN6", "admin");
        var printOnly = await IssueDeviceAsync(host, "TEST-CLIENT-PRINTONLY6", "print");

        // 与前端静态页 ORDER_FIXABLE_STATUSES 同源：6 个终态不多不少。
        var htmlPath = await RepoFileAsync(Path.Combine("desktop_dotnet", "src", "Hn.Desktop", "Static", "finance", "settlement.html"));
        var html = await File.ReadAllTextAsync(htmlPath);
        Assert.Contains("var ORDER_FIXABLE_STATUSES = ['sent', 'failed', 'abandoned', 'canceled', 'rejected', 'timeout'];", html);
        Assert.Equal(new[] { "sent", "failed", "abandoned", "canceled", "rejected", "timeout" }, OrderStatusRules.ManualFixStatuses);
        Assert.Equal("canceled", OrderStatusRules.Aggregate(new[] { "sent", "canceled", "timeout" }));
        Assert.Equal("failed", OrderStatusRules.Aggregate(new[] { "sent", "timeout", "failed" }));
        Assert.Equal("timeout", OrderStatusRules.Aggregate(new[] { "sent", "timeout" }));
        Assert.Equal("rejected", OrderStatusRules.Aggregate(new[] { "rejected" }));
        Assert.Equal("canceled", OrderStatusRules.Aggregate(new[] { "canceled", "rejected" }));
        Assert.Equal("printing", OrderStatusRules.Aggregate(new[] { "queued", "printing", "sent" }));

        var order = await SubmitAsync(host, user);
        var id = order["order_id"]!.GetValue<long>();
        var taskId = order["files"]![0]!["id"]!.GetValue<int>();
        var taskIds = order["files"]!.AsArray().Select(f => f!["id"]!.GetValue<int>()).ToArray();
        // 非终态 queued：人工订正必须被 409 拒绝，不做任何写。
        var active = await SendAsync(host, HttpMethod.Post, "/api/admin/order_status", new { order_id = id, status = "failed", by = "TEST-BY" }, printerToken: adminToken);
        Fail(active, HttpStatusCode.Conflict, "终态");
        Assert.Equal("ORDER_NOT_TERMINAL", active.Body["code"]!.GetValue<string>());
        // 非终态目标、非法类型、非规范 id 一律 400；权限不足 403。
        Fail(await SendAsync(host, HttpMethod.Post, "/api/admin/order_status", new { order_id = id, status = "queued" }, printerToken: adminToken), HttpStatusCode.BadRequest, "不允许");
        Fail(await SendAsync(host, HttpMethod.Post, "/api/admin/order_status", new { order_id = id, status = "printing" }, printerToken: adminToken), HttpStatusCode.BadRequest);
        Fail(await SendAsync(host, HttpMethod.Post, "/api/admin/order_status", new { order_id = "0" + id, status = "failed" }, printerToken: adminToken), HttpStatusCode.BadRequest, "order_id");
        Fail(await SendAsync(host, HttpMethod.Post, "/api/admin/order_status", new { order_id = id + ".0", status = "failed" }, printerToken: adminToken), HttpStatusCode.BadRequest);
        Fail(await SendAsync(host, HttpMethod.Post, "/api/admin/order_status", new { order_id = id, status = "failed" }, printerToken: printOnly), HttpStatusCode.Forbidden, "admin");
        Fail(await SendAsync(host, HttpMethod.Post, "/api/admin/order_status", new { order_id = id, status = "failed" }, bearer: await LoginAsync(host, "TEST-ADMIN-A")), HttpStatusCode.Forbidden);
        Fail(await SendAsync(host, HttpMethod.Post, "/api/admin/order_status", new { order_id = 999999, status = "failed" }, printerToken: adminToken), HttpStatusCode.NotFound);

        // 设备接单获得归属，用户取消进入终态 canceled（子任务 canceled，operator_client 保留）。
        Ok(await SendAsync(host, HttpMethod.Post, "/api/accept_order", new { order_id = id }, printerToken: printToken));
        Ok(await SendAsync(host, HttpMethod.Post, "/api/cancel_order", new { order_id = id }, bearer: user));
        // 终态 canceled 可人工订正为 failed；全子任务与父单一起改、留痕 by/at、清 locked_at。
        var fixedFailed = await SendAsync(host, HttpMethod.Post, "/api/admin/order_status", new { order_id = id, status = "failed", by = "TEST-BY" }, printerToken: adminToken);
        Ok(fixedFailed);
        Assert.Equal("canceled", fixedFailed.Body["previous_status"]!.GetValue<string>());
        Assert.Equal("failed", fixedFailed.Body["status"]!.GetValue<string>());
        Assert.Equal("TEST-BY", fixedFailed.Body["manual_status_by"]!.GetValue<string>());
        var afterFix = await SendAsync(host, HttpMethod.Get, $"/api/order/{id}", bearer: user);
        Assert.Equal("failed", afterFix.Body["status"]!.GetValue<string>());
        Assert.Equal("TEST-BY", afterFix.Body["order"]!["manual_status_by"]!.GetValue<string>());
        Assert.All(afterFix.Body["files"]!.AsArray(), f => Assert.Equal("failed", f!["status"]!.GetValue<string>()));

        // 设备最终裁决：错误设备 403 不改；归属设备 print_success 覆盖人工 failed → 父/子 sent，清人工痕迹与拒绝原因。
        var svc = host.App.Services.GetRequiredService<OrderLifecycleService>();
        var wrong = await svc.ApplyDevicePrintSuccessAsync(taskId, "TEST-WRONG-DEVICE");
        Assert.Equal(403, wrong.Result.Status);
        Assert.Equal("failed", (await SendAsync(host, HttpMethod.Get, $"/api/order/{id}", bearer: user)).Body["status"]!.GetValue<string>());
        var rescue = await svc.ApplyDevicePrintSuccessAsync(taskId, "TEST-CLIENT-PRINT6");
        Assert.Equal(200, rescue.Result.Status);
        Assert.Equal("failed", rescue.PreviousStatus);
        Assert.Equal("failed", rescue.Result.Body["status"]!.GetValue<string>()); // 另一子任务仍 failed，聚合保持 failed
        var rescueRest = await svc.ApplyDevicePrintSuccessAsync(taskIds[1], "TEST-CLIENT-PRINT6");
        Assert.Equal(200, rescueRest.Result.Status);
        Assert.Equal("failed", rescueRest.PreviousStatus);
        Assert.Equal("sent", rescueRest.Result.Body["status"]!.GetValue<string>());
        var afterRescue = await SendAsync(host, HttpMethod.Get, $"/api/order/{id}", bearer: user);
        Assert.Equal("sent", afterRescue.Body["status"]!.GetValue<string>());
        Assert.Equal("", afterRescue.Body["order"]!["manual_status_by"]!.GetValue<string>());
        Assert.Equal("", afterRescue.Body["order"]!["manual_status_at"]!.GetValue<string>());
        Assert.Equal("", afterRescue.Body["files"]![0]!["reject_reason"]!.GetValue<string>());

        // 再次人工订正为 canceled；迟到的设备成功仍必须覆盖（包括 canceled 等 NO_LONGER_PRINTABLE 终态）。
        Ok(await SendAsync(host, HttpMethod.Post, "/api/admin/order_status", new { order_id = id, status = "canceled", by = "TEST-BY2" }, printerToken: adminToken));
        Assert.Equal("canceled", (await SendAsync(host, HttpMethod.Get, $"/api/order/{id}", bearer: user)).Body["status"]!.GetValue<string>());
        var overrideCanceled = await svc.ApplyDevicePrintSuccessAsync(taskIds[0], "TEST-CLIENT-PRINT6");
        Assert.Equal(200, overrideCanceled.Result.Status);
        Assert.Equal("canceled", overrideCanceled.PreviousStatus);
        Assert.Equal("canceled", overrideCanceled.Result.Body["status"]!.GetValue<string>());
        var overrideCanceledRest = await svc.ApplyDevicePrintSuccessAsync(taskIds[1], "TEST-CLIENT-PRINT6");
        Assert.Equal(200, overrideCanceledRest.Result.Status);
        Assert.Equal("canceled", overrideCanceledRest.PreviousStatus);
        Assert.Equal("sent", overrideCanceledRest.Result.Body["status"]!.GetValue<string>());
        var final = await SendAsync(host, HttpMethod.Get, $"/api/order/{id}", bearer: user);
        Assert.Equal("sent", final.Body["status"]!.GetValue<string>());
        Assert.Equal("", final.Body["order"]!["manual_status_by"]!.GetValue<string>());
        Assert.All(final.Body["files"]!.AsArray(), f => Assert.Equal("sent", f!["status"]!.GetValue<string>()));

        // 人工订正为 sent 后设备再报成功保留人工 sent 记录（只救回场景清痕）。
        Ok(await SendAsync(host, HttpMethod.Post, "/api/admin/order_status", new { order_id = id, status = "sent", by = "TEST-BY3" }, printerToken: adminToken));
        var second = await svc.ApplyDevicePrintSuccessAsync(taskId, "TEST-CLIENT-PRINT6");
        Assert.Equal(200, second.Result.Status);
        Assert.Equal("sent", second.PreviousStatus);
        var manualSent = await SendAsync(host, HttpMethod.Get, $"/api/order/{id}", bearer: user);
        Assert.Equal("TEST-BY3", manualSent.Body["order"]!["manual_status_by"]!.GetValue<string>());
        Assert.Equal(404, (await svc.ApplyDevicePrintSuccessAsync(999999, "TEST-CLIENT-PRINT6")).Result.Status);

        // 订单类型人工订正：normal/admin 双向 + 改收益归属；非法 400；不存在 404。
        var oType = await SubmitAsync(host, user);
        var tid = oType["order_id"]!.GetValue<long>();
        Assert.False(oType["is_admin_print"]!.GetValue<bool>());
        Fail(await SendAsync(host, HttpMethod.Post, "/api/admin/order_type", new { order_id = tid, order_type = "bogus" }, printerToken: adminToken), HttpStatusCode.BadRequest);
        Fail(await SendAsync(host, HttpMethod.Post, "/api/admin/order_type", new { order_id = tid, order_type = "admin" }, printerToken: printOnly), HttpStatusCode.Forbidden);
        var toAdmin = await SendAsync(host, HttpMethod.Post, "/api/admin/order_type", new { order_id = tid, order_type = "admin", by = "TEST-BY" }, printerToken: adminToken);
        Ok(toAdmin); Assert.True(toAdmin.Body["is_admin_print"]!.GetValue<bool>());
        Assert.Equal("admin", toAdmin.Body["order_type"]!.GetValue<string>());
        Assert.True((await SendAsync(host, HttpMethod.Get, $"/api/order/{tid}", bearer: user)).Body["is_admin_print"]!.GetValue<bool>());
        var toNormal = await SendAsync(host, HttpMethod.Post, "/api/admin/order_type", new { order_id = tid, is_admin_print = false }, printerToken: adminToken);
        Ok(toNormal); Assert.False(toNormal.Body["is_admin_print"]!.GetValue<bool>());
        Fail(await SendAsync(host, HttpMethod.Post, "/api/admin/order_type", new { order_id = 999999, order_type = "admin" }, printerToken: adminToken), HttpStatusCode.NotFound);

        // 订单归属人工调整：写 manual_user_by/at，原用户不可再访问，新用户可读，旧不泄露。
        var oUser = await SubmitAsync(host, user);
        var uid = oUser["order_id"]!.GetValue<long>();
        var target = await LoginAsync(host, "TEST-ORDER-NEW-OWNER");
        Fail(await SendAsync(host, HttpMethod.Post, "/api/admin/order_user", new { order_id = uid, openid = "" }, printerToken: adminToken), HttpStatusCode.BadRequest);
        Fail(await SendAsync(host, HttpMethod.Post, "/api/admin/order_user", new { order_id = uid, openid = "TEST-ORDER-NEW-OWNER" }, printerToken: printOnly), HttpStatusCode.Forbidden);
        var moved = await SendAsync(host, HttpMethod.Post, "/api/admin/order_user", new { order_id = uid, openid = "TEST-ORDER-NEW-OWNER", by = "TEST-BY" }, printerToken: adminToken);
        Ok(moved);
        Assert.Equal("TEST-ORDER-NEW-OWNER", moved.Body["openid"]!.GetValue<string>());
        Assert.Equal("TEST-RULE6-USER", moved.Body["previous_openid"]!.GetValue<string>());
        Fail(await SendAsync(host, HttpMethod.Get, $"/api/order/{uid}", bearer: user), HttpStatusCode.NotFound);
        Ok(await SendAsync(host, HttpMethod.Get, $"/api/order/{uid}", bearer: target));
        await using var conn = await host.Factory.OpenAsync(readOnly: true);
        await using var cmd = conn.CreateCommand(); cmd.CommandText = "SELECT openid,manual_user_by,manual_user_at FROM orders WHERE id=$id"; cmd.Parameters.AddWithValue("$id", uid);
        await using var r = await cmd.ExecuteReaderAsync(); Assert.True(await r.ReadAsync());
        Assert.Equal("TEST-ORDER-NEW-OWNER", r.GetString(0)); Assert.Equal("TEST-BY", r.GetString(1)); Assert.False(string.IsNullOrEmpty(r.GetString(2)));
    }

    // ==================== 4. 硬规矩 7 Python 夹具交叉比对 + 周期统计 ====================

    [Fact]
    public async Task HardRule7_python_parity_fixtures_and_revenue_period_summary_zero_diff()
    {
        // 全量吃真实 Python 生成的 parity 夹具：不抽样。
        var pricingPath = await RepoFileAsync(Path.Combine("other", "tests", "fixtures", "parity", "pricing.json"));
        var effectivePath = await RepoFileAsync(Path.Combine("other", "tests", "fixtures", "parity", "effective_pages.json"));
        var sheetsPath = await RepoFileAsync(Path.Combine("other", "tests", "fixtures", "parity", "sheet_counts.json"));
        using var pricingDoc = JsonDocument.Parse(await File.ReadAllTextAsync(pricingPath));
        using var effectiveDoc = JsonDocument.Parse(await File.ReadAllTextAsync(effectivePath));
        using var sheetsDoc = JsonDocument.Parse(await File.ReadAllTextAsync(sheetsPath));
        var pricingCases = pricingDoc.RootElement.GetProperty("cases");
        Assert.Equal(525, pricingCases.GetArrayLength());
        var totalDiffs = 0;
        var sample = new List<(JsonElement Input, double Cost)>();
        foreach (var c in pricingCases.EnumerateArray())
        {
            var i = c.GetProperty("input");
            var pc = i.GetProperty("pageCount").GetInt32();
            var copies = i.GetProperty("copies").GetInt32();
            var duplex = i.GetProperty("duplex").GetString() ?? "off";
            var sp = i.GetProperty("simplexPrice").GetDecimal();
            var dp = i.GetProperty("duplexPrice").GetDecimal();
            var range = i.GetProperty("pageRange").GetString() ?? "";
            var simplex = i.GetProperty("simplexPages").GetString() ?? "";
            var expected = c.GetProperty("expected").GetProperty("cost").GetDouble();
            var actual = OrderMath.Compute(pc, copies, duplex, range, simplex, sp, dp).TotalPrice;
            if (Math.Abs(actual - expected) > 0.0001) totalDiffs++;
            if (sample.Count < 10 && pc > 0 && sp == 0.2m && dp == 0.3m && !(pc <= 1 && duplex == "on") && Math.Abs(actual - expected) <= 0.0001) sample.Add((i.Clone(), expected));
        }
        Assert.Equal(0, totalDiffs);
        var effCases = effectiveDoc.RootElement.GetProperty("cases");
        Assert.Equal(48, effCases.GetArrayLength());
        foreach (var c in effCases.EnumerateArray())
        {
            var i = c.GetProperty("input");
            var range = i.GetProperty("pageRange").GetString();
            var total = i.GetProperty("totalPages").GetInt32();
            var exp = c.GetProperty("expected");
            Assert.Equal(exp.GetProperty("count").GetInt32(), PageRange.EffectivePages(range, total));
            var actualPages = PageRange.SelectedPages(range, total).Select(p => (long)p).ToArray();
            var fixturePages = exp.GetProperty("pages").EnumerateArray().Select(p => p.GetInt64()).ToArray();
            Assert.Equal(fixturePages, actualPages);
        }
        var sheetCases = sheetsDoc.RootElement.GetProperty("cases");
        Assert.Equal(41, sheetCases.GetArrayLength());
        foreach (var c in sheetCases.EnumerateArray())
        {
            var i = c.GetProperty("input");
            var pages = i.GetProperty("pages").EnumerateArray().Select(p => p.GetInt32()).ToList();
            var simplex = i.GetProperty("simplexPages").EnumerateArray().Select(p => p.GetInt32()).ToHashSet();
            var exp = c.GetProperty("expected");
            var (dup, single) = ManualDuplexPlanner.ChargeUnits(pages, simplex);
            Assert.Equal(exp.GetProperty("duplexSheets").GetInt32(), dup);
            Assert.Equal(exp.GetProperty("singleSheets").GetInt32(), single);
            Assert.Equal(exp.GetProperty("sheetCount").GetInt32(), dup + single);
            Assert.Equal(exp.GetProperty("sheetCount").GetInt32(), ManualDuplexPlanner.CountSheets(pages, simplex));
        }

        // HTTP 端到端：用夹具输入建真实订单，/api/order_price 逐文件对照 Python 金额；再走终态订正进入周期汇总。
        await using var host = await StartAsync(_root);
        var user = await LicensedUserTokenAsync(host, "TEST-PARITY-USER");
        var adminToken = await IssueDeviceAsync(host, "TEST-CLIENT-ADMIN7", "admin");
        var files = new JsonArray();
        for (var idx = 0; idx < sample.Count; idx++)
        {
            var i = sample[idx].Input;
            files.Add(new JsonObject
            {
                ["file_name"] = $"TEST-P{idx}.pdf",
                ["page_count"] = i.GetProperty("pageCount").GetInt32(),
                ["copies"] = i.GetProperty("copies").GetInt32(),
                ["duplex"] = i.GetProperty("duplex").GetString(),
                ["page_range"] = i.GetProperty("pageRange").GetString(),
                ["simplex_pages"] = i.GetProperty("simplexPages").GetString(),
            });
        }
        var submit = await SendAsync(host, HttpMethod.Post, "/api/submit_order", new { client = "wechat", duplex = "on", files, owner_name = "TEST-OWNER-STAT" }, bearer: user);
        Ok(submit);
        var orderId = submit.Body["order_id"]!.GetValue<long>();
        var orderNo = submit.Body["order_number"]!.GetValue<string>();
        var expectedTotal = Math.Round(sample.Sum(s => s.Cost), 2, MidpointRounding.AwayFromZero);
        Assert.Equal(expectedTotal, submit.Body["total_price"]!.GetValue<double>(), 4);
        var price = await SendAsync(host, HttpMethod.Get, $"/api/order_price/{orderId}", bearer: user);
        Ok(price);
        Assert.Equal(expectedTotal, price.Body["total_price"]!.GetValue<double>(), 4);
        var returned = price.Body["files"]!.AsArray();
        Assert.Equal(sample.Count, returned.Count);
        long expectedPages = 0, expectedSheets = 0;
        for (var idx = 0; idx < sample.Count; idx++)
        {
            var i = sample[idx].Input;
            var pc = i.GetProperty("pageCount").GetInt32();
            var copies = i.GetProperty("copies").GetInt32();
            var duplex = i.GetProperty("duplex").GetString() ?? "on";
            // 后端对已确认单页执行硬闸门 off（与 Python 提交前 effective_duplex 一致）；夹具样本统一选非单页或按生效值核对。
            if (duplex == "on" && pc > 1)
            {
                var selected = PageRange.SelectedPages(i.GetProperty("pageRange").GetString(), pc);
                var simplex = PageRange.SimplexPageSet(i.GetProperty("pageRange").GetString(), pc, i.GetProperty("simplexPages").GetString());
                Assert.Equal(i.GetProperty("pageCount").GetInt32(), PageRange.EffectivePages(i.GetProperty("pageRange").GetString(), pc));
                expectedSheets += (long)ManualDuplexPlanner.CountSheets(selected, simplex) * copies;
            }
            else
            {
                expectedSheets += (long)PageRange.EffectivePages(i.GetProperty("pageRange").GetString(), pc) * copies;
            }
            expectedPages += (long)PageRange.EffectivePages(i.GetProperty("pageRange").GetString(), pc) * copies;
            var f = returned[idx]!.AsObject();
            if (duplex == "off" || pc <= 1)
            {
                // 单页提交生效 duplex=off；夹具金额可能仍按 on 计算，因此单页双面不用于 HTTP 金额样本。
                Assert.Equal("off", f["duplex"]!.GetValue<string>());
            }
            else
            {
                Assert.Equal("on", f["duplex"]!.GetValue<string>());
                Assert.Equal(sample[idx].Cost, f["calc_price"]!.GetValue<double>(), 4);
            }
        }
        Assert.Equal(expectedPages, price.Body["files"]!.AsArray().Sum(f => f!["total_pages"]!.GetValue<long>()));
        Assert.Equal(expectedSheets, price.Body["files"]!.AsArray().Sum(f => f!["total_sheets"]!.GetValue<long>()));

        // 送入终态并人工订正为 sent（queued → canceled → fixed sent），周期汇总与 Python 夹具金额/有效页/张数逐项一致。
        Ok(await SendAsync(host, HttpMethod.Post, "/api/cancel_order", new { order_id = orderId }, bearer: user));
        var fixedSent = await SendAsync(host, HttpMethod.Post, "/api/admin/order_status", new { order_id = orderId, status = "sent", by = "TEST-BY" }, printerToken: adminToken);
        Ok(fixedSent);
        var now = DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(8));
        var today = now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var rev = await SendAsync(host, HttpMethod.Get, $"/api/admin/statistics/revenue?start_date={today}&end_date={today}", printerToken: adminToken);
        Ok(rev);
        var data = rev.Body["data"]!.AsObject();
        var orders = data["orders"]!.AsArray();
        var mine = orders.Single(o => o!["order_number"]!.GetValue<string>() == orderNo)!.AsObject();
        Assert.Equal("sent", mine["status"]!.GetValue<string>());
        Assert.Equal(expectedPages, mine["total_page_count"]!.GetValue<long>());
        Assert.Equal(expectedSheets, mine["total_sheet_count"]!.GetValue<long>());
        var expectedHttpTotal = price.Body["files"]!.AsArray().Sum(f => f!["calc_price"]!.GetValue<double>());
        Assert.Equal(Math.Round(expectedHttpTotal, 2), mine["revenue"]!.GetValue<double>(), 2);
        Assert.Equal(0d, mine["receivable"]!.GetValue<double>(), 2);
        Assert.Equal("wechat", mine["source"]!.GetValue<string>());
        Assert.Equal("TEST-PARITY-USER", mine["openid"]!.GetValue<string>());
        Assert.Equal(0, orders.Count(o => o!["order_number"]!.GetValue<string>() == orderNo && o["status"]!.GetValue<string>() != "sent"));
        var summary = data["revenue_summary"]!.AsObject();
        Assert.Equal(expectedHttpTotal, summary["total"]!.GetValue<double>(), 2);
        Assert.Equal(expectedHttpTotal, summary["wechat"]!.GetValue<double>(), 2);
        Assert.Equal(1, summary["wechat_orders"]!.GetValue<int>());
        Assert.Equal(expectedPages, summary["total_pages"]!.GetValue<long>());
        var byUser = data["by_user"]!.AsArray().Single(u => u!["openid"]!.GetValue<string>() == "TEST-PARITY-USER")!.AsObject();
        Assert.Equal(expectedHttpTotal, byUser["revenue"]!.GetValue<double>(), 2);
        Assert.Equal(1, byUser["order_count"]!.GetValue<int>());
        Assert.Contains(data["assignable_users"]!.AsArray(), u => u!["openid"]!.GetValue<string>() == "TEST-PARITY-USER");

        // 用户月度统计（同样使用 Hn.Core 范围折算，而不是旧的整份 page_count*copies）。
        var my = await SendAsync(host, HttpMethod.Get, $"/api/statistics/my?year={now.Year}&month={now.Month}", bearer: user);
        Ok(my);
        Assert.Equal((int)expectedPages, my.Body["stats"]!["total_pages"]!.GetValue<int>());
        Assert.Equal(1, my.Body["stats"]!["total_orders"]!.GetValue<int>());
        Fail(await SendAsync(host, HttpMethod.Get, "/api/statistics/my?year=abc&month=12", bearer: user), HttpStatusCode.BadRequest);
        Fail(await SendAsync(host, HttpMethod.Get, "/api/statistics/my?year=2026&month=13", bearer: user), HttpStatusCode.BadRequest);
        Fail(await SendAsync(host, HttpMethod.Get, $"/api/statistics/my?year={now.Year}&month={now.Month}"), HttpStatusCode.Unauthorized);

        // 管理员归属统计：非自打归 accepted_revenue；月份趋势只统计 sent 子任务金额。
        var own = await SendAsync(host, HttpMethod.Get, $"/api/admin/statistics/owners?start_date={today}&end_date={today}", printerToken: adminToken);
        Ok(own);
        var owners = own.Body["data"]!["owners"]!.AsArray();
        var ownerRow = owners.OfType<JsonObject>().Single(o => o["owner_name"]!.GetValue<string>() == "TEST-OWNER-STAT");
        Assert.Equal(expectedHttpTotal, ownerRow["accepted_revenue"]!.GetValue<double>(), 2);
        Assert.Equal(0d, ownerRow["own_revenue"]!.GetValue<double>(), 2);
        var months = await SendAsync(host, HttpMethod.Get, "/api/admin/statistics/months", printerToken: adminToken);
        Ok(months);
        var monthRow = months.Body["data"]!["months"]!.AsArray().OfType<JsonObject>().Single(m => m["month"]!.GetValue<string>() == now.ToString("yyyy-MM"));
        Assert.Equal(expectedHttpTotal, monthRow["revenue"]!.GetValue<double>(), 2);
        Assert.Equal(1, monthRow["orders"]!.GetValue<int>());
        Fail(await SendAsync(host, HttpMethod.Get, "/api/admin/statistics/revenue?end_date=2026-12-31", printerToken: adminToken), HttpStatusCode.BadRequest);
        Fail(await SendAsync(host, HttpMethod.Get, "/api/admin/statistics/revenue?start_date=bad&end_date=2026-12-31", printerToken: adminToken), HttpStatusCode.BadRequest);
        Fail(await SendAsync(host, HttpMethod.Get, $"/api/admin/statistics/revenue?start_date={today}&end_date={today}", bearer: await LoginAsync(host, "TEST-SUPER-OPENID")), HttpStatusCode.Forbidden);
    }

    // ==================== 5. 财务配置/最近订单/缩略图边界 ====================

    [Fact]
    public async Task Finance_config_recent_orders_limit_and_thumbnail_boundary()
    {
        await using var host = await StartAsync(_root);
        var super = await LoginAsync(host, "TEST-SUPER-OPENID");
        var adminA = await LoginAsync(host, "TEST-ADMIN-A");
        var user = await LicensedUserTokenAsync(host, "TEST-MISC-USER");
        var other = await LoginAsync(host, "TEST-MISC-OTHER");
        var printToken = await IssueDeviceAsync(host, "TEST-CLIENT-PRINTM", "print");
        var adminDevice = await IssueDeviceAsync(host, "TEST-CLIENT-ADMINM", "admin");

        // 财务配置：设备 token only；缺 data 400；rev 单调递增并回写 meta.version；_filepath 被剥离；损坏 JSON 500。
        Fail(await SendAsync(host, HttpMethod.Get, "/api/finance/config", bearer: super), HttpStatusCode.Forbidden);
        var empty = await SendAsync(host, HttpMethod.Get, "/api/finance/config", printerToken: adminDevice);
        Ok(empty); Assert.True(empty.Body.ContainsKey("data")); Assert.Null(empty.Body["data"]); Assert.Equal(0, empty.Body["server_version"]!.GetValue<int>());
        Fail(await SendAsync(host, HttpMethod.Post, "/api/finance/config", new { }, printerToken: adminDevice), HttpStatusCode.BadRequest, "data");
        Fail(await SendAsync(host, HttpMethod.Post, "/api/finance/config", new JsonObject { ["data"] = new JsonObject { ["meta"] = new JsonObject { ["version"] = 0 } }, ["token"] = "TEST-BODY-TOKEN" }), HttpStatusCode.Forbidden);
        var body1 = new JsonObject { ["data"] = new JsonObject { ["_filepath"] = "/etc/TEST", ["meta"] = new JsonObject { ["version"] = 0 }, ["ledger"] = "TEST" } };
        var s1 = await SendAsync(host, HttpMethod.Post, "/api/finance/config", body1, printerToken: adminDevice);
        Ok(s1); Assert.Equal(1, s1.Body["server_version"]!.GetValue<int>());
        var g1 = await SendAsync(host, HttpMethod.Get, "/api/finance/config", printerToken: printToken); // 任何有效设备 token 可读
        Ok(g1); Assert.Equal(1, g1.Body["server_version"]!.GetValue<int>());
        Assert.Equal(1, g1.Body["data"]!["meta"]!["version"]!.GetValue<int>());
        Assert.Equal("TEST", g1.Body["data"]!["ledger"]!.GetValue<string>());
        Assert.False(g1.Body["data"]!.AsObject().ContainsKey("_filepath"));
        var s2 = await SendAsync(host, HttpMethod.Post, "/api/finance/config", new { data = new { meta = new { version = 1 }, ledger = "TEST2" } }, printerToken: adminDevice);
        Ok(s2); Assert.Equal(2, s2.Body["server_version"]!.GetValue<int>());
        Assert.Equal(2, (await SendAsync(host, HttpMethod.Get, "/api/finance/config", printerToken: adminDevice)).Body["data"]!["meta"]!["version"]!.GetValue<int>());
        var s3 = await SendAsync(host, HttpMethod.Post, "/api/finance/config", new { data = new[] { 1, 2, 3 } }, printerToken: adminDevice);
        Ok(s3); Assert.Equal(3, s3.Body["server_version"]!.GetValue<int>());
        var g3 = await SendAsync(host, HttpMethod.Get, "/api/finance/config", printerToken: adminDevice);
        Assert.Equal(3, g3.Body["server_version"]!.GetValue<int>());
        Assert.Equal(2, g3.Body["data"]![1]!.GetValue<int>());
        await using (var conn = await host.Factory.OpenAsync())
        {
            await using var cmd = conn.CreateCommand(); cmd.CommandText = "UPDATE finance_config SET data='{broken' WHERE id=1"; await cmd.ExecuteNonQueryAsync();
        }
        Fail(await SendAsync(host, HttpMethod.Get, "/api/finance/config", printerToken: adminDevice), HttpStatusCode.InternalServerError, "损坏");

        // 最近订单：管理员 Bearer；默认 limit 可调整（仅超管写）；分页结构与校验。
        var created = await SubmitAsync(host, user, "wechat", new JsonObject { ["owner_name"] = "TEST-OWNER-R" });
        var orderNo = created["order_number"]!.GetValue<string>();
        Fail(await SendAsync(host, HttpMethod.Get, "/api/admin/recent_orders"), HttpStatusCode.Unauthorized);
        Fail(await SendAsync(host, HttpMethod.Get, "/api/admin/recent_orders", bearer: user), HttpStatusCode.Forbidden);
        var recent = await SendAsync(host, HttpMethod.Get, "/api/admin/recent_orders", bearer: adminA);
        Ok(recent);
        Assert.Equal(10, recent.Body["limit"]!.GetValue<int>());
        Assert.True(recent.Body["total"]!.GetValue<int>() >= 1);
        var recentOrder = recent.Body["orders"]!.AsArray().Single(o => o!["order_number"]!.GetValue<string>() == orderNo)!.AsObject();
        Assert.Equal(2, recentOrder["file_count"]!.GetValue<int>());
        Assert.Equal(11, recentOrder["page_count"]!.GetValue<int>());
        Assert.Equal(7, recentOrder["sheet_count"]!.GetValue<int>());
        Assert.Equal("TEST-OWNER-R", recentOrder["owner"]!.GetValue<string>());
        Assert.Equal("T***", recentOrder["owner_masked"]!.GetValue<string>());
        Assert.Equal("queued", recentOrder["status"]!.GetValue<string>());
        Assert.Equal("TEST-REMARK", recentOrder["remark"]?.GetValue<string>() ?? "");
        var paged = await SendAsync(host, HttpMethod.Get, "/api/admin/recent_orders?page=1&per_page=20", bearer: adminA);
        Ok(paged);
        Assert.Equal(20, paged.Body["per_page"]!.GetValue<int>());
        Assert.Equal(1, paged.Body["page"]!.GetValue<int>());
        Assert.True(paged.Body["total_pages"]!.GetValue<int>() >= 1);
        Fail(await SendAsync(host, HttpMethod.Get, "/api/admin/recent_orders?page=0", bearer: adminA), HttpStatusCode.BadRequest);
        Fail(await SendAsync(host, HttpMethod.Get, "/api/admin/recent_orders?per_page=15", bearer: adminA), HttpStatusCode.BadRequest);
        Fail(await SendAsync(host, HttpMethod.Get, "/api/admin/recent_orders?limit=101", bearer: adminA), HttpStatusCode.BadRequest);
        Fail(await SendAsync(host, HttpMethod.Get, "/api/admin/recent_orders?limit=x", bearer: adminA), HttpStatusCode.BadRequest);
        var limGet = await SendAsync(host, HttpMethod.Get, "/api/admin/recent_orders_limit", bearer: adminA);
        Ok(limGet); Assert.Equal(10, limGet.Body["limit"]!.GetValue<int>());
        Assert.Equal(new[] { 1, 100 }, limGet.Body["range"]!.AsArray().Select(x => x!.GetValue<int>()).ToArray());
        Fail(await SendAsync(host, HttpMethod.Post, "/api/admin/recent_orders_limit", new { limit = 25 }, bearer: adminA), HttpStatusCode.Forbidden, "超级管理员");
        Fail(await SendAsync(host, HttpMethod.Post, "/api/admin/recent_orders_limit", new { limit = 0 }, bearer: super), HttpStatusCode.BadRequest);
        Fail(await SendAsync(host, HttpMethod.Post, "/api/admin/recent_orders_limit", new { limit = "x" }, bearer: super), HttpStatusCode.BadRequest);
        var limSet = await SendAsync(host, HttpMethod.Post, "/api/admin/recent_orders_limit", new { limit = 25 }, bearer: super);
        Ok(limSet); Assert.Equal(25, limSet.Body["limit"]!.GetValue<int>());
        var limAfter = await SendAsync(host, HttpMethod.Get, "/api/admin/recent_orders_limit", bearer: adminA);
        Assert.Equal(25, limAfter.Body["limit"]!.GetValue<int>());
        Assert.Equal(25, (await SendAsync(host, HttpMethod.Get, "/api/admin/recent_orders", bearer: adminA)).Body["limit"]!.GetValue<int>());

        // 本地单缩略图：协议只读缓存（未迁图片生成）；本人可见返回 0 页/空 preview_url，GET 404；他人 403；未登录 401。
        Fail(await SendAsync(host, HttpMethod.Get, $"/api/local_order_thumb/info?order_number={orderNo}&name=TEST-A.pdf"), HttpStatusCode.Unauthorized);
        Fail(await SendAsync(host, HttpMethod.Get, $"/api/local_order_thumb/info?order_number={orderNo}&name=TEST-A.pdf", bearer: other), HttpStatusCode.Forbidden, "无权");
        Fail(await SendAsync(host, HttpMethod.Get, $"/api/local_order_thumb/info?order_number={Uri.EscapeDataString(orderNo)}", bearer: user), HttpStatusCode.BadRequest);
        var info = await SendAsync(host, HttpMethod.Get, $"/api/local_order_thumb/info?order_number={Uri.EscapeDataString(orderNo)}&name=TEST-A.pdf", bearer: user);
        Ok(info); Assert.Equal(0, info.Body["pages"]!.GetValue<int>()); Assert.Equal("", info.Body["preview_url"]!.GetValue<string>());
        Fail(await SendAsync(host, HttpMethod.Get, $"/api/local_order_thumb?order_number={Uri.EscapeDataString(orderNo)}&name=TEST-A.pdf&page=1", bearer: user), HttpStatusCode.NotFound, "缩略图");
        Fail(await SendAsync(host, HttpMethod.Get, $"/api/local_order_thumb?order_number={Uri.EscapeDataString(orderNo)}&name=TEST-A.pdf&page=1", bearer: other), HttpStatusCode.Forbidden);
            }

    [Fact]
    public async Task Migration_v3_order_snapshot_finance_and_print_run_columns_exist()
    {
        await using var host = await StartAsync(_root);
        await using var conn = await host.Factory.OpenAsync(readOnly: true);
        async Task<HashSet<string>> ColumnsAsync(string table)
        {
            var set = new HashSet<string>(StringComparer.Ordinal);
            await using var q = conn.CreateCommand();
            q.CommandText = $"PRAGMA table_info({table})";
            await using var r = await q.ExecuteReaderAsync();
            while (await r.ReadAsync()) set.Add(r.GetString(1));
            return set;
        }
        var orders = await ColumnsAsync("orders");
        foreach (var c in new[] { "source", "owner_name", "is_admin_print", "client_request_id", "print_started_at", "received_client", "target_client", "submitted_by_client", "duplex_stage", "duplex_note", "coverage_avg", "coverage_equiv", "coverage_pages", "coverage_source" })
            Assert.Contains(c, orders);
        var files = await ColumnsAsync("files");
        foreach (var c in new[] { "md5", "page_count_verified", "publisher_client", "retention_hours", "openid" }) Assert.Contains(c, files);
        var orderFiles = await ColumnsAsync("order_files");
        foreach (var c in new[] { "page_range_original", "page_range_truncated", "image_orientation", "simplex_pages", "blank_tail_exclude", "reject_reason", "locked_at", "last_operator_client", "needs_repricing", "page_count_verified" })
            Assert.Contains(c, orderFiles);
        var finance = await ColumnsAsync("finance_config");
        Assert.Contains("rev", finance);
        var runs = await ColumnsAsync("print_runs");
        foreach (var c in new[] { "order_id", "order_file_id", "file_key", "client_run_id", "pages", "cov_milli", "avg_cov", "equiv5", "estimated_pages", "source" }) Assert.Contains(c, runs);
        await using var vq = conn.CreateCommand();
        vq.CommandText = "SELECT MAX(version) FROM _hn_schema_migrations";
        Assert.Equal(6L, Convert.ToInt64(await vq.ExecuteScalarAsync()));
    }
}
