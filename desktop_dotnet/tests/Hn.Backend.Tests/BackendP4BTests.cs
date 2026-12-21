using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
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
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Hn.Backend.Tests;

public class BackendP4BTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "hn-backend-p4b-" + Guid.NewGuid().ToString("N"));

    public BackendP4BTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private sealed class CaptureLoggerProvider : ILoggerProvider
    {
        public ConcurrentQueue<string> Entries { get; } = new();
        public ILogger CreateLogger(string categoryName) => new CaptureLogger(categoryName, Entries);
        public void Dispose() { }
        private sealed class CaptureLogger : ILogger
        {
            private readonly string _category; private readonly ConcurrentQueue<string> _entries;
            public CaptureLogger(string category, ConcurrentQueue<string> entries) { _category = category; _entries = entries; }
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
                => _entries.Enqueue(_category + ":" + logLevel + ":" + formatter(state, exception));
        }
    }

    private sealed class FakeWeChat : IWeChatSessionClient
    {
        public int Calls;
        public Task<WeChatSessionResult> ExchangeAsync(string code, string appId, string appSecret, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Calls);
            if (code.StartsWith("TEST-CODE-", StringComparison.Ordinal))
                return Task.FromResult(WeChatSessionResult.Success(code["TEST-CODE-".Length..]));
            if (code == "TEST-WX-ERR") return Task.FromResult(WeChatSessionResult.Error(40013, "invalid appid"));
            if (code == "TEST-WX-BROKEN") return Task.FromResult(WeChatSessionResult.Error(-3, "unavailable"));
            return Task.FromResult(WeChatSessionResult.Success("wx-" + code));
        }
    }

    private sealed class TestHost : IAsyncDisposable
    {
        public required WebApplication App { get; init; }
        public required HttpClient Http { get; init; }
        public required SqliteConnectionFactory Factory { get; init; }
        public required BackendOptions Options { get; init; }
        public required CaptureLoggerProvider Logs { get; init; }
        public required FakeWeChat WeChat { get; init; }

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
        var fake = new FakeWeChat();
        var options = new BackendOptions
        {
            DatabasePath = Path.Combine(root, "backend.db"),
            ConversionLockDirectory = Path.Combine(root, "locks"),
            PricingPath = Path.Combine(root, "pricing.json"),
            RetentionConfigPath = Path.Combine(root, "retention_config.json"),
            AvatarDirectory = Path.Combine(root, "avatars"),
            PublicBaseUrl = "https://cloud.example.test",
            LoginTokenSecret = "TEST-LOGIN-SECRET-NOT-REAL-0123456789",
            SuperAdminOpenId = "TEST-SUPER-OPENID",
            AdminOpenIds = new[] { "TEST-ADMIN-A", "TEST-ADMIN-B" },
            LegacyPrinterToken = "TEST-LEGACY-PRINTER-TOKEN",
            WeChatAppId = "TEST-WX-APPID",
            WeChatAppSecret = "TEST-WX-SECRET-NOT-REAL",
            SchedulerEnabled = false,
        };
        if (configure is not null) options = configure(options);
        var app = BackendApplication.Create(new[] { "--urls", "http://127.0.0.1:0" }, options, fake, new[] { logs });
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        var http = new HttpClient { BaseAddress = new Uri(address), Timeout = TimeSpan.FromSeconds(15) };
        return new TestHost
        {
            App = app, Http = http, Logs = logs, WeChat = fake, Options = options,
            Factory = app.Services.GetRequiredService<SqliteConnectionFactory>(),
        };
    }

    private static async Task<(HttpStatusCode Status, JsonObject Body, string Raw)> SendAsync(
        TestHost host, HttpMethod method, string path, object? body = null, string? bearer = null,
        string? printerToken = null, string? clientId = null, string? rawContent = null, string contentType = "application/json")
    {
        using var request = new HttpRequestMessage(method, path);
        if (rawContent is not null)
            request.Content = new StringContent(rawContent, Encoding.UTF8, contentType);
        else if (body is JsonObject jo)
            request.Content = new StringContent(jo.ToJsonString(), Encoding.UTF8, "application/json");
        else if (body is string rawBodyText)
            request.Content = new StringContent(rawBodyText, Encoding.UTF8, contentType);
        else if (body is not null)
            request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        if (bearer is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        if (printerToken is not null) request.Headers.TryAddWithoutValidation("X-Printer-Token", printerToken);
        if (clientId is not null) request.Headers.TryAddWithoutValidation("X-Client-Id", clientId);
        using var response = await host.Http.SendAsync(request);
        var raw = await response.Content.ReadAsStringAsync();
        JsonObject obj;
        try { obj = JsonNode.Parse(raw) as JsonObject ?? new JsonObject(); }
        catch (JsonException) { obj = new JsonObject(); }
        return (response.StatusCode, obj, raw);
    }

    private static async Task<string> LoginAsync(TestHost host, string openid)
    {
        var (status, body, raw) = await SendAsync(host, HttpMethod.Post, "/api/login", new { code = "TEST-CODE-" + openid });
        Assert.True(status == HttpStatusCode.OK, raw);
        Assert.True(body["success"]!.GetValue<bool>());
        return body["token"]!.GetValue<string>();
    }

    private static async Task<string> DeviceLoginAsync(TestHost host, string deviceId)
    {
        var (status, body, raw) = await SendAsync(host, HttpMethod.Post, "/api/device_login", new { device_id = deviceId });
        Assert.True(status == HttpStatusCode.OK, raw);
        return body["device_secret"]!.GetValue<string>();
    }

    private static async Task<string> IssueDeviceTokenAsSuper(TestHost host, string clientId, params string[] scopes)
    {
        // 使用配置的本地 legacy 头签发（仅测试临时库），或经测试 DB 直接签发便于场景初始化
        var svc = host.App.Services.GetRequiredService<DeviceTokenService>();
        return (await svc.IssueAsync(clientId, "TEST-" + clientId, scopes.Length == 0 ? null : scopes)).Token;
    }

    private static void AssertFailure((HttpStatusCode Status, JsonObject Body, string Raw) response, HttpStatusCode expected, string? contains = null)
    {
        Assert.True(response.Status == expected, $"期望 {expected} 实际 {response.Status}: {response.Raw}");
        Assert.False(response.Body["success"]!.GetValue<bool>());
        if (contains is not null) Assert.Contains(contains, response.Body["message"]!.GetValue<string>());
    }

    [Fact]
    public async Task Auth_bearer_tokens_roles_permissions_logout_version_and_body_limits()
    {
        await using var host = await StartAsync(_root);
        // 未登录 401
        AssertFailure(await SendAsync(host, HttpMethod.Get, "/api/me"), HttpStatusCode.Unauthorized, "未登录");
        // 微信登录（注入假客户端，无外部网络）
        var (loginStatus, loginBody, loginRaw) = await SendAsync(host, HttpMethod.Post, "/api/login", new { code = "TEST-CODE-wx-user-TEST" });
        Assert.Equal(HttpStatusCode.OK, loginStatus);
        Assert.True(loginBody["success"]!.GetValue<bool>());
        Assert.Equal("登录成功", loginBody["message"]!.GetValue<string>());
        Assert.Equal("wx-user-TEST", loginBody["openid"]!.GetValue<string>());
        var userToken = loginBody["token"]!.GetValue<string>();
        Assert.True(userToken.Length > 50);
        Assert.Equal(1, host.WeChat.Calls);

        var me = await SendAsync(host, HttpMethod.Get, "/api/me", bearer: userToken);
        Assert.Equal(HttpStatusCode.OK, me.Status);
        Assert.Equal("guest", me.Body["role"]!.GetValue<string>());
        Assert.False(me.Body["is_admin"]!.GetValue<bool>());
        Assert.False(me.Body["has_temp_access"]!.GetValue<bool>());
        Assert.True(me.Body.ContainsKey("temp_until"));
        Assert.True(me.Body.ContainsKey("temp_until"));
        Assert.Null(me.Body["temp_until"]);
        Assert.Equal("auto", me.Body["theme_mode"]!.GetValue<string>());
        Assert.True(me.Body.ContainsKey("is_super_admin")); // snake_case Python 契约
        Assert.True(me.Body.ContainsKey("license_info"));
        // guest 不是管理员、无打印许可
        AssertFailure(await SendAsync(host, HttpMethod.Get, "/api/admin/temp_users", bearer: userToken), HttpStatusCode.Forbidden);
        AssertFailure(await SendAsync(host, HttpMethod.Get, "/api/authorized_users", bearer: userToken), HttpStatusCode.Forbidden);
        AssertFailure(await SendAsync(host, HttpMethod.Put, "/api/me/theme", new { theme_mode = "dark" }, bearer: userToken), HttpStatusCode.Forbidden);
        // 坏 token / 篡改
        AssertFailure(await SendAsync(host, HttpMethod.Get, "/api/me", bearer: "TEST-NOT-A-TOKEN"), HttpStatusCode.Unauthorized, "无效");
        AssertFailure(await SendAsync(host, HttpMethod.Get, "/api/me", bearer: userToken[..^1] + (userToken.EndsWith('A') ? "B" : "A")), HttpStatusCode.Unauthorized);
        // 过期 token（签发时直接给过去时间）
        var tokenSvc = host.App.Services.GetRequiredService<LoginTokenService>();
        var expired = await tokenSvc.IssueAsync("wx-user-TEST", DateTimeOffset.UtcNow.AddMinutes(-1));
        AssertFailure(await SendAsync(host, HttpMethod.Get, "/api/me", bearer: expired.Token), HttpStatusCode.Unauthorized, "登录已过期");
        // 旧 token 退出全部设备 → token_version 递增 → 立即失效
        var logout = await SendAsync(host, HttpMethod.Post, "/api/logout_all", bearer: userToken);
        Assert.Equal(HttpStatusCode.OK, logout.Status);
        Assert.Equal(1, logout.Body["token_version"]!.GetValue<int>());
        AssertFailure(await SendAsync(host, HttpMethod.Get, "/api/me", bearer: userToken), HttpStatusCode.Unauthorized, "登录已失效");
        var fresh = await LoginAsync(host, "wx-user-TEST");
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(host, HttpMethod.Get, "/api/me", bearer: fresh)).Status);
        // 管理员配置 / 超级管理员权限
        var adminToken = await LoginAsync(host, "TEST-ADMIN-A");
        var adminMe = await SendAsync(host, HttpMethod.Get, "/api/me", bearer: adminToken);
        Assert.True(adminMe.Body["is_admin"]!.GetValue<bool>());
        Assert.False(adminMe.Body["is_super_admin"]!.GetValue<bool>());
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(host, HttpMethod.Get, "/api/authorized_users", bearer: adminToken)).Status);
        AssertFailure(await SendAsync(host, HttpMethod.Get, "/api/admin/admins", bearer: adminToken), HttpStatusCode.Forbidden, "超级管理员");
        var superToken = await LoginAsync(host, "TEST-SUPER-OPENID");
        var superMe = await SendAsync(host, HttpMethod.Get, "/api/me", bearer: superToken);
        Assert.True(superMe.Body["is_admin"]!.GetValue<bool>());
        Assert.True(superMe.Body["is_super_admin"]!.GetValue<bool>());
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(host, HttpMethod.Get, "/api/admin/admins", bearer: superToken)).Status);
        // 微信 errcode / 未配置 / 业务失败路径
        AssertFailure(await SendAsync(host, HttpMethod.Post, "/api/login", new { code = "TEST-WX-ERR" }), HttpStatusCode.BadRequest, "微信登录失败");
        var errResp = await SendAsync(host, HttpMethod.Post, "/api/login", new { code = "TEST-WX-ERR" });
        Assert.Equal(40013L, errResp.Body["errcode"]!.GetValue<long>());
        AssertFailure(await SendAsync(host, HttpMethod.Post, "/api/login", new { code = "TEST-WX-BROKEN" }), HttpStatusCode.BadGateway);
        AssertFailure(await SendAsync(host, HttpMethod.Post, "/api/login", new { code = "" }), HttpStatusCode.BadRequest, "缺少 code");
        AssertFailure(await SendAsync(host, HttpMethod.Post, "/api/login", rawContent: "[1,2,3]"), HttpStatusCode.BadRequest, "请提供 JSON");
        AssertFailure(await SendAsync(host, HttpMethod.Post, "/api/login", rawContent: "{bad json"), HttpStatusCode.BadRequest);
        // 全局 JSON 1 MiB → 413 统一信封
        var huge = "{\"code\":\"" + new string('A', 1024 * 1024 + 32) + "\"}";
        AssertFailure(await SendAsync(host, HttpMethod.Post, "/api/login", rawContent: huge), HttpStatusCode.RequestEntityTooLarge, "请求体过大");
        // 第 11 次登录触发限速 429（此前共 10 次已计数的登录尝试）
        AssertFailure(await SendAsync(host, HttpMethod.Post, "/api/login", new { code = "TEST-CODE-RATE" }), HttpStatusCode.TooManyRequests, "频繁");
        await using var bodyHost = await StartAsync(Path.Combine(_root, "body-host"));
        // chunked 无 Content-Length 同样必须计入 1 MiB 上限
        using (var streamContent = new StreamContent(new MemoryStream(Encoding.UTF8.GetBytes(huge))))
        {
            streamContent.Headers.ContentType = MediaTypeHeaderValue.Parse("application/json");
            using var chunkReq = new HttpRequestMessage(HttpMethod.Post, "/api/login") { Content = streamContent };
            chunkReq.Headers.TransferEncodingChunked = true;
            using var chunkResp = await bodyHost.Http.SendAsync(chunkReq);
            Assert.Equal(HttpStatusCode.RequestEntityTooLarge, chunkResp.StatusCode);
            Assert.Contains("请求体过大", await chunkResp.Content.ReadAsStringAsync());
        }
        // 过深嵌套 JSON 不得 500/泄堆栈，统一 400 信封
        var deepJson = new string('[', 256) + new string(']', 256);
        AssertFailure(await SendAsync(bodyHost, HttpMethod.Post, "/api/login", rawContent: deepJson), HttpStatusCode.BadRequest);
        // 未配置微信（独立宿主从配置显式清空）
        await using var unconfigured = await StartAsync(Path.Combine(_root, "unconfigured"), o => o with { WeChatAppId = "", WeChatAppSecret = "" });
        AssertFailure(await SendAsync(unconfigured, HttpMethod.Post, "/api/login", new { code = "ANY" }), HttpStatusCode.InternalServerError, "未配置微信");
    }

    [Fact]
    public async Task Device_tokens_rotate_revoke_scope_client_match_and_logs_never_contain_plaintext()
    {
        await using var host = await StartAsync(_root);
        // 第一个令牌由本地配置的 legacy 管理令牌引导（仅测试配置）
        var create1 = await SendAsync(host, HttpMethod.Post, "/api/printer/token/create",
            new { client_id = "TEST-CLIENT-A", label = "门店机A", scopes = new[] { "print", "admin" } }, printerToken: "TEST-LEGACY-PRINTER-TOKEN");
        Assert.Equal(HttpStatusCode.OK, create1.Status);
        Assert.True(create1.Body["success"]!.GetValue<bool>());
        var token1 = create1.Body["token"]!.GetValue<string>();
        Assert.Equal(43, token1.Length);
        Assert.Equal("TEST-CLIENT-A", create1.Body["client_id"]!.GetValue<string>());
        Assert.Equal(2, create1.Body["scopes"]!.AsArray().Count);
        // 轮换：重签即作废旧 token
        var create2 = await SendAsync(host, HttpMethod.Post, "/api/printer/token/create",
            new { client_id = "TEST-CLIENT-A", scopes = new[] { "print", "admin" } }, printerToken: token1, clientId: "TEST-CLIENT-A");
        Assert.Equal(HttpStatusCode.OK, create2.Status);
        var token2 = create2.Body["token"]!.GetValue<string>();
        Assert.NotEqual(token1, token2);
        AssertFailure(await SendAsync(host, HttpMethod.Post, "/api/pricing", new { simplex_price = 0.3 }, printerToken: token1), HttpStatusCode.Forbidden);
        // client_id 不匹配 / 错 token / 未带头 / query/body token 均拒绝
        AssertFailure(await SendAsync(host, HttpMethod.Post, "/api/pricing", new { simplex_price = 0.3 }, printerToken: token2, clientId: "TEST-OTHER-CLIENT"), HttpStatusCode.Forbidden);
        AssertFailure(await SendAsync(host, HttpMethod.Post, "/api/pricing", new { simplex_price = 0.3 }, printerToken: "TEST-WRONG-TOKEN"), HttpStatusCode.Forbidden);
        AssertFailure(await SendAsync(host, HttpMethod.Post, "/api/pricing", new { simplex_price = 0.3, token = token2 }), HttpStatusCode.Forbidden);
        AssertFailure(await SendAsync(host, HttpMethod.Post, "/api/pricing?token=" + Uri.EscapeDataString(token2), new { simplex_price = 0.3 }), HttpStatusCode.Forbidden);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(host, HttpMethod.Post, "/api/pricing", new { simplex_price = 0.3 }, printerToken: token2, clientId: "TEST-CLIENT-A")).Status);
        // scopes 校验：非法/空/非数组拒绝；print-only 令牌不能调用 admin 路由
        AssertFailure(await SendAsync(host, HttpMethod.Post, "/api/printer/token/create", new { client_id = "", scopes = new[] { "print" } }, printerToken: "TEST-LEGACY-PRINTER-TOKEN"), HttpStatusCode.BadRequest);
        AssertFailure(await SendAsync(host, HttpMethod.Post, "/api/printer/token/create", new { client_id = new string('C', 65), scopes = new[] { "print" } }, printerToken: "TEST-LEGACY-PRINTER-TOKEN"), HttpStatusCode.BadRequest);
        AssertFailure(await SendAsync(host, HttpMethod.Post, "/api/printer/token/create", new { client_id = "TEST-SCOPE-BAD", scopes = "print" }, printerToken: "TEST-LEGACY-PRINTER-TOKEN"), HttpStatusCode.BadRequest, "数组");
        AssertFailure(await SendAsync(host, HttpMethod.Post, "/api/printer/token/create", new { client_id = "TEST-SCOPE-BAD", scopes = new[] { "root" } }, printerToken: "TEST-LEGACY-PRINTER-TOKEN"), HttpStatusCode.BadRequest);
        AssertFailure(await SendAsync(host, HttpMethod.Post, "/api/printer/token/create", new { client_id = "TEST-SCOPE-BAD", scopes = Array.Empty<string>() }, printerToken: "TEST-LEGACY-PRINTER-TOKEN"), HttpStatusCode.BadRequest);
        var printOnly = await SendAsync(host, HttpMethod.Post, "/api/printer/token/create",
            new { client_id = "TEST-CLIENT-PRINT", scopes = new[] { "print" } }, printerToken: "TEST-LEGACY-PRINTER-TOKEN");
        Assert.Equal(HttpStatusCode.OK, printOnly.Status);
        var tokenPrint = printOnly.Body["token"]!.GetValue<string>();
        AssertFailure(await SendAsync(host, HttpMethod.Post, "/api/pricing", new { simplex_price = 0.3 }, printerToken: tokenPrint, clientId: "TEST-CLIENT-PRINT"), HttpStatusCode.Forbidden);
        AssertFailure(await SendAsync(host, HttpMethod.Post, "/api/printer/token/create", new { client_id = "TEST-NO", scopes = new[] { "print" } }, printerToken: tokenPrint, clientId: "TEST-CLIENT-PRINT"), HttpStatusCode.Forbidden);
        // 吊销（另一独立管理员设备执行），旧 token 立即失效；不存在 404
        var adminB = await SendAsync(host, HttpMethod.Post, "/api/printer/token/create",
            new { client_id = "TEST-ADMIN-DEVICE-B", scopes = new[] { "print", "admin" } }, printerToken: "TEST-LEGACY-PRINTER-TOKEN");
        var tokenB = adminB.Body["token"]!.GetValue<string>();
        AssertFailure(await SendAsync(host, HttpMethod.Post, "/api/printer/token/revoke", new { client_id = "TEST-NO-SUCH" }, printerToken: tokenB, clientId: "TEST-ADMIN-DEVICE-B"), HttpStatusCode.NotFound);
        var revoke = await SendAsync(host, HttpMethod.Post, "/api/printer/token/revoke", new { client_id = "TEST-CLIENT-A" }, printerToken: tokenB, clientId: "TEST-ADMIN-DEVICE-B");
        Assert.Equal(HttpStatusCode.OK, revoke.Status);
        AssertFailure(await SendAsync(host, HttpMethod.Post, "/api/pricing", new { simplex_price = 0.3 }, printerToken: token2, clientId: "TEST-CLIENT-A"), HttpStatusCode.Forbidden);
        // 明文 token 只在此前成功响应出现；全部日志/错误响应均不得包含任一明文 token/hash
        var allLogs = string.Join("\n", host.Logs.Entries);
        foreach (var secret in new[] { token1, token2, tokenB, tokenPrint, "TEST-LEGACY-PRINTER-TOKEN" })
        {
            Assert.DoesNotContain(secret, allLogs, StringComparison.Ordinal);
            Assert.DoesNotContain(DeviceTokenService.HashToken(secret), allLogs, StringComparison.Ordinal);
        }
        Assert.Contains("device token issued/rotated", allLogs);
        Assert.Contains("TEST-CLIENT-A", allLogs);
        // 仅存哈希：DB 明文列不存在
        await using var conn = await host.Factory.OpenAsync(readOnly: true);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT token_hash FROM device_tokens WHERE client_id='TEST-CLIENT-A'";
        Assert.Equal("", Convert.ToString(await cmd.ExecuteScalarAsync()));
        await using var active = await host.Factory.OpenAsync(readOnly: true);
        await using var activeCmd = active.CreateCommand();
        activeCmd.CommandText = "SELECT token_hash FROM device_tokens WHERE client_id='TEST-CLIENT-PRINT'";
        Assert.Equal(DeviceTokenService.HashToken(tokenPrint), await activeCmd.ExecuteScalarAsync() as string);
    }

    [Fact]
    public async Task Historical_license_keys_survive_expiry_revoke_finish_and_remove_user_writes_history()
    {
        await using var host = await StartAsync(_root);
        var adminA = await LoginAsync(host, "TEST-ADMIN-A");
        var adminB = await LoginAsync(host, "TEST-ADMIN-B");
        var super = await LoginAsync(host, "TEST-SUPER-OPENID");
        var tempUser = await LoginAsync(host, "TEST-TEMP-USER-01");
        // 普通管理员不能创建 admin 类型；超级管理员可以
        AssertFailure(await SendAsync(host, HttpMethod.Post, "/api/license/create", new { type = "admin", validity_minutes = 5 }, bearer: adminA), HttpStatusCode.Forbidden, "超级管理员");
        AssertFailure(await SendAsync(host, HttpMethod.Post, "/api/license/create", new { type = "bogus" }, bearer: adminA), HttpStatusCode.BadRequest);
        var created = await SendAsync(host, HttpMethod.Post, "/api/license/create", new { type = "temp", validity_minutes = 5 }, bearer: adminA);
        Assert.Equal(HttpStatusCode.OK, created.Status);
        var key1 = created.Body["key"]!.GetValue<string>();
        Assert.Equal(8, key1.Length);
        Assert.Equal("temp", created.Body["type"]!.GetValue<string>());
        // 未兑换前出现在 active(unused)，兑换后 used_done/used_waiting
        var activeBefore = await SendAsync(host, HttpMethod.Get, "/api/license/active", bearer: adminA);
        Assert.True(activeBefore.Body["active"]!.GetValue<bool>());
        Assert.Equal("unused", activeBefore.Body["keys"]![0]!["status"]!.GetValue<string>());
        // temp 用户兑换 → 临时打印权限
        AssertFailure(await SendAsync(host, HttpMethod.Post, "/api/license/redeem", new { key = "BAD" }, bearer: tempUser), HttpStatusCode.BadRequest);
        AssertFailure(await SendAsync(host, HttpMethod.Post, "/api/license/redeem", new { key = "ZZZZ9999" }, bearer: tempUser), HttpStatusCode.NotFound);
        var redeem = await SendAsync(host, HttpMethod.Post, "/api/license/redeem", new { key = key1 }, bearer: tempUser);
        Assert.Equal(HttpStatusCode.OK, redeem.Status);
        AssertFailure(await SendAsync(host, HttpMethod.Post, "/api/license/redeem", new { key = key1 }, bearer: adminB), HttpStatusCode.BadRequest, "已被使用");
        var meTemp = await SendAsync(host, HttpMethod.Get, "/api/me", bearer: tempUser);
        Assert.Equal("user", meTemp.Body["role"]!.GetValue<string>());
        Assert.True(meTemp.Body["has_temp_access"]!.GetValue<bool>());
        Assert.True(meTemp.Body["license_info"]!.AsObject().ContainsKey("creator_openid"));
        Assert.False(meTemp.Body["license_info"]!["expired"]!.GetValue<bool>());
        // 管理员历史授权列表 + 临时用户列表
        var auth1 = await SendAsync(host, HttpMethod.Get, "/api/authorized_users", bearer: adminA);
        Assert.Equal(1, auth1.Body["count"]!.GetValue<int>());
        var historyUser = auth1.Body["users"]![0]!.AsObject();
        Assert.Equal("TEST-TEMP-USER-01", historyUser["openid"]!.GetValue<string>());
        Assert.Equal("temp", historyUser["license_type"]!.GetValue<string>());
        Assert.Equal(key1, historyUser["latest_key"]!["key"]!.GetValue<string>());
        Assert.False(historyUser["removed"]!.GetValue<bool>());
        Assert.Equal("active", historyUser["status"]!.GetValue<string>());
        var adminBTemp = await SendAsync(host, HttpMethod.Get, "/api/admin/temp_users", bearer: adminB);
        Assert.Equal(0, adminBTemp.Body["count"]!.GetValue<int>()); // 别的管理员看不到
        var tempList = await SendAsync(host, HttpMethod.Get, "/api/admin/temp_users", bearer: adminA);
        Assert.Equal(1, tempList.Body["count"]!.GetValue<int>());
        Assert.Equal("active", tempList.Body["users"]![0]!["status"]!.GetValue<string>());
        // 模拟过期：密钥历史永不删除，仍按历史授权用户展示（状态 expired），active 列表移除
        var now = AuthService.NowBeijing();
        await using (var conn = await host.Factory.OpenAsync())
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE license_keys SET expires_at='2020-01-01 00:00:00' WHERE key=$k; UPDATE users SET temp_until='2020-01-01 00:00:00' WHERE openid='TEST-TEMP-USER-01'";
            cmd.Parameters.AddWithValue("$k", key1);
            await cmd.ExecuteNonQueryAsync();
        }
        var authExpired = await SendAsync(host, HttpMethod.Get, "/api/authorized_users", bearer: adminA);
        var expUser = authExpired.Body["users"]![0]!.AsObject();
        Assert.Equal("expired", expUser["status"]!.GetValue<string>());
        Assert.Equal(key1, expUser["latest_key"]!["key"]!.GetValue<string>());
        Assert.Equal("used", expUser["records"]![0]!["status"]!.GetValue<string>());
        var activeAfterExpire = await SendAsync(host, HttpMethod.Get, "/api/license/active", bearer: adminA);
        Assert.False(activeAfterExpire.Body["active"]!.GetValue<bool>());
        var meExpired = await SendAsync(host, HttpMethod.Get, "/api/me", bearer: tempUser);
        Assert.False(meExpired.Body["has_temp_access"]!.GetValue<bool>());
        Assert.Equal("guest", meExpired.Body["role"]!.GetValue<string>()); // temp_until 过期且无 admin/user 角色
        // 硬规矩 10 可红：历史已使用（即使过期）密钥硬删必须被拒绝，行仍在
        var svc = host.App.Services.GetRequiredService<UserLicenseService>();
        var ex = await Assert.ThrowsAsync<UserLicenseService.HistoricalAuthorizationImmutableException>(() => svc.RejectHistoricalLicenseDeleteAsync(key1));
        Assert.Contains("禁止硬删", ex.Message);
        await using (var conn = await host.Factory.OpenAsync(readOnly: true))
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM license_keys WHERE key=$k";
            cmd.Parameters.AddWithValue("$k", key1);
            Assert.Equal(1L, Convert.ToInt64(await cmd.ExecuteScalarAsync()));
        }
        // 移除临时用户：写 removed_at/by + user_removal_records，临时列表消失但历史授权用户仍在
        AssertFailure(await SendAsync(host, HttpMethod.Post, "/api/admin/remove_user", new { openid = "TEST-NOT-LICENSED" }, bearer: adminA), HttpStatusCode.Forbidden);
        AssertFailure(await SendAsync(host, HttpMethod.Post, "/api/admin/remove_user", new { }, bearer: adminA), HttpStatusCode.BadRequest);
        var remove = await SendAsync(host, HttpMethod.Post, "/api/admin/remove_user", new { openid = "TEST-TEMP-USER-01" }, bearer: adminA);
        Assert.Equal(HttpStatusCode.OK, remove.Status);
        var tempAfterRemove = await SendAsync(host, HttpMethod.Get, "/api/admin/temp_users", bearer: adminA);
        Assert.Equal(0, tempAfterRemove.Body["count"]!.GetValue<int>());
        var historyAfterRemove = await SendAsync(host, HttpMethod.Get, "/api/authorized_users", bearer: adminA);
        var removedEntry = historyAfterRemove.Body["users"]![0]!.AsObject();
        Assert.True(removedEntry["removed"]!.GetValue<bool>());
        Assert.Equal("removed", removedEntry["status"]!.GetValue<string>());
        Assert.Equal("TEST-ADMIN-A", removedEntry["removed_by"]!.GetValue<string>());
        Assert.NotNull(removedEntry["removed_at"]!.GetValue<string>());
        Assert.Equal(key1, removedEntry["latest_key"]!["key"]!.GetValue<string>());
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(host, HttpMethod.Get, "/api/admin/user_detail?openid=TEST-TEMP-USER-01", bearer: adminA)).Status);
        AssertFailure(await SendAsync(host, HttpMethod.Get, "/api/admin/user_detail?openid=TEST-TEMP-USER-01", bearer: adminB), HttpStatusCode.Forbidden);
        await using (var conn = await host.Factory.OpenAsync(readOnly: true))
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM user_removal_records WHERE openid='TEST-TEMP-USER-01' AND removed_by='TEST-ADMIN-A'";
            Assert.Equal(1L, Convert.ToInt64(await cmd.ExecuteScalarAsync()));
            await using var check = conn.CreateCommand();
            check.CommandText = "SELECT COUNT(*) FROM license_keys WHERE key=$k";
            check.Parameters.AddWithValue("$k", key1);
            Assert.Equal(1L, Convert.ToInt64(await check.ExecuteScalarAsync()));
        }
        // 授予/移除管理员：超管专属；被移除管理员进历史并补 ARCHIVED 记录（密钥仍留）
        var adminKeyResp = await SendAsync(host, HttpMethod.Post, "/api/license/create", new { type = "admin", validity_minutes = 5 }, bearer: super);
        Assert.Equal(HttpStatusCode.OK, adminKeyResp.Status);
        var adminKey = adminKeyResp.Body["key"]!.GetValue<string>();
        var promoted = await LoginAsync(host, "TEST-PROMOTED-ADMIN");
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(host, HttpMethod.Post, "/api/license/redeem", new { key = adminKey }, bearer: promoted)).Status);
        var promotedMe = await SendAsync(host, HttpMethod.Get, "/api/me", bearer: promoted);
        Assert.True(promotedMe.Body["is_admin"]!.GetValue<bool>());
        Assert.Equal("admin", promotedMe.Body["role"]!.GetValue<string>());
        AssertFailure(await SendAsync(host, HttpMethod.Post, "/api/admin/remove_user", new { openid = "TEST-ADMIN-A" }, bearer: adminA), HttpStatusCode.Forbidden);
        AssertFailure(await SendAsync(host, HttpMethod.Post, "/api/admin/remove_admin", new { openid = "TEST-ADMIN-A" }, bearer: adminA), HttpStatusCode.Forbidden, "超级管理员");
        var superAdmins = await SendAsync(host, HttpMethod.Get, "/api/admin/admins?page=1&page_size=10", bearer: super);
        Assert.Contains(superAdmins.Body["admins"]!.AsArray(), a => a!["openid"]!.GetValue<string>() == "TEST-PROMOTED-ADMIN");
        AssertFailure(await SendAsync(host, HttpMethod.Post, "/api/admin/remove_admin", new { openid = "TEST-SUPER-OPENID" }, bearer: super), HttpStatusCode.BadRequest);
        var removeAdmin = await SendAsync(host, HttpMethod.Post, "/api/admin/remove_admin", new { openid = "TEST-PROMOTED-ADMIN" }, bearer: super);
        Assert.Equal(HttpStatusCode.OK, removeAdmin.Status);
        var superHistory = await SendAsync(host, HttpMethod.Get, "/api/authorized_users", bearer: super);
        var promotedEntry = superHistory.Body["users"]!.AsArray().Select(x => x!.AsObject()).Single(u => u["openid"]!.GetValue<string>() == "TEST-PROMOTED-ADMIN");
        Assert.True(promotedEntry["removed"]!.GetValue<bool>());
        Assert.Equal("removed", promotedEntry["status"]!.GetValue<string>());
        Assert.Equal("admin", promotedEntry["license_type"]!.GetValue<string>());
        Assert.Contains(promotedEntry["records"]!.AsArray(), r => r!["type"]!.GetValue<string>() == "admin" && (r["status"]!.GetValue<string>() is "used" or "archived"));
        Assert.Equal("guest", (await SendAsync(host, HttpMethod.Get, "/api/me", bearer: promoted)).Body["role"]!.GetValue<string>());
        // revoke / finish 也不硬删行：状态归档/完成，历史仍可查
        var key2Resp = await SendAsync(host, HttpMethod.Post, "/api/license/create", new { type = "temp", validity_minutes = 5 }, bearer: adminA);
        var key2 = key2Resp.Body["key"]!.GetValue<string>();
        var temp2 = await LoginAsync(host, "TEST-TEMP-USER-02");
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(host, HttpMethod.Post, "/api/license/redeem", new { key = key2 }, bearer: temp2)).Status);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(host, HttpMethod.Post, "/api/license/revoke", new { key = key2 }, bearer: adminA)).Status);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(host, HttpMethod.Post, "/api/license/finish", new { key = key2 }, bearer: adminA)).Status);
        await using (var conn = await host.Factory.OpenAsync(readOnly: true))
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT status FROM license_keys WHERE key=$k";
            cmd.Parameters.AddWithValue("$k", key2);
            Assert.Equal("finished", await cmd.ExecuteScalarAsync() as string);
        }
        var authKeys = (await SendAsync(host, HttpMethod.Get, "/api/authorized_users", bearer: adminA)).Body["users"]!
            .AsArray().Select(x => x!.AsObject()).Single(u => u["openid"]!.GetValue<string>() == "TEST-TEMP-USER-02");
        Assert.Equal(key2, authKeys["latest_key"]!["key"]!.GetValue<string>());
    }

    [Fact]
    public async Task Pricing_public_read_admin_write_strict_validation_and_atomic_persistence()
    {
        await using var host = await StartAsync(_root);
        // 预置未知顶字段，验证保真合并
        var pricingSvc = host.App.Services.GetRequiredService<Hn.Backend.Pricing.PricingConfigService>();
        var current = await pricingSvc.GetAsync();
        Assert.Equal(200, current.Status);
        var pub = await SendAsync(host, HttpMethod.Get, "/api/pricing");
        Assert.Equal(HttpStatusCode.OK, pub.Status);
        Assert.True(pub.Body["success"]!.GetValue<bool>());
        Assert.True(pub.Body["pricing"]!.AsObject().ContainsKey("simplex_price"));
        var ping = await SendAsync(host, HttpMethod.Get, "/api/ping");
        Assert.Equal(HttpStatusCode.OK, ping.Status);
        Assert.Equal("pong", ping.Body["msg"]!.GetValue<string>());
        Assert.Equal("ok", ping.Body["status"]!.GetValue<string>());
        // retention_config 公开
        var retention = await SendAsync(host, HttpMethod.Get, "/api/retention_config");
        Assert.Equal(HttpStatusCode.OK, retention.Status);
        Assert.True(retention.Body["success"]!.GetValue<bool>());
        Assert.Equal(168, retention.Body["max_retention_hours"]!.GetValue<int>());
        Assert.Equal(0, retention.Body["default_retention_hours"]!.GetValue<int>());
        Assert.Equal(-1, retention.Body["choices_hours"]![0]!.GetValue<int>());
        Assert.Equal(168, retention.Body["server_retention_hours"]!.GetValue<int>());
        // 预写未知字段直接改文件（保留当前受控默认值）
        var file = host.Options.PricingPath;
        var rawObj = JsonNode.Parse(await File.ReadAllTextAsync(file))!.AsObject();
        rawObj["unknown_legacy_key"] = "TEST-KEEP";
        await File.WriteAllTextAsync(file, rawObj.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        // 未认证 / 用户 Bearer / print-only 均不得改价
        AssertFailure(await SendAsync(host, HttpMethod.Post, "/api/pricing", new { simplex_price = 0.4 }), HttpStatusCode.Forbidden);
        var userToken = await LoginAsync(host, "TEST-PRICING-USER");
        AssertFailure(await SendAsync(host, HttpMethod.Post, "/api/pricing", new { simplex_price = 0.4 }, bearer: userToken), HttpStatusCode.Forbidden);
        var printOnly = await IssueDeviceTokenAsSuper(host, "TEST-PRINT-PRICING", "print");
        AssertFailure(await SendAsync(host, HttpMethod.Post, "/api/pricing", new { simplex_price = 0.4 }, printerToken: printOnly, clientId: "TEST-PRINT-PRICING"), HttpStatusCode.Forbidden);
        // 合法部分更新（管理员设备 token 头）
        var adminDevice = await IssueDeviceTokenAsSuper(host, "TEST-ADMIN-PRICING", "print", "admin");
        var valid = new JsonObject
        {
            ["pricing"] = new JsonObject
            {
                ["simplex_price"] = 0.5,
                ["duplex_price"] = 0.6,
                ["cover_page_price"] = 0.15,
                ["delivery_percentages"] = new JsonObject { ["TEST-地点A"] = 10, ["TEST-地点B"] = 0 },
                ["urgency_prices"] = new JsonObject { ["高"] = 0.2, ["中"] = 0.05, ["低"] = 0.0 },
                ["pickup_address"] = "TEST-取件处",
            },
        };
        var saved = await SendAsync(host, HttpMethod.Post, "/api/pricing", valid, printerToken: adminDevice, clientId: "TEST-ADMIN-PRICING");
        Assert.Equal(HttpStatusCode.OK, saved.Status);
        Assert.Equal("定价配置已更新", saved.Body["message"]!.GetValue<string>());
        var pricing = saved.Body["pricing"]!.AsObject();
        Assert.Equal(0.5, pricing["simplex_price"]!.GetValue<double>(), 6);
        Assert.Equal(0.6, pricing["duplex_price"]!.GetValue<double>(), 6);
        Assert.Equal(0.15, pricing["cover_page_price"]!.GetValue<double>(), 6);
        Assert.Equal(2, pricing["delivery_locations"]!.AsArray().Count);
        Assert.Equal(3, pricing["urgency_levels"]!.AsArray().Count);
        Assert.Equal("低", pricing["urgency_levels"]![0]!.GetValue<string>());
        Assert.Equal("TEST-KEEP", pricing["unknown_legacy_key"]!.GetValue<string>());
        var persisted = await SendAsync(host, HttpMethod.Get, "/api/pricing");
        Assert.Equal(0.5, persisted.Body["pricing"]!["simplex_price"]!.GetValue<double>(), 6);
        Assert.Equal("TEST-取件处", persisted.Body["pricing"]!["pickup_address"]!.GetValue<string>());
        var dir = Path.GetDirectoryName(file)!;
        Assert.Empty(Directory.GetFiles(dir, "pricing.json.*.tmp"));
        // 空 dict 不清空现有表
        var emptyMaps = new JsonObject
        {
            ["pricing"] = new JsonObject { ["delivery_percentages"] = new JsonObject(), ["urgency_prices"] = new JsonObject() },
        };
        var kept = await SendAsync(host, HttpMethod.Post, "/api/pricing", emptyMaps, printerToken: adminDevice, clientId: "TEST-ADMIN-PRICING");
        Assert.Equal(HttpStatusCode.OK, kept.Status);
        Assert.Equal(2, kept.Body["pricing"]!["delivery_locations"]!.AsArray().Count);
        Assert.Equal(3, kept.Body["pricing"]!["urgency_levels"]!.AsArray().Count);
        // 非法负价/越界/类型错误：400 且落盘字节完全不变（原子拒绝）
        var before = await File.ReadAllBytesAsync(file);
        var invalidBodies = new[]
        {
            new JsonObject { ["pricing"] = new JsonObject { ["simplex_price"] = -0.01 } },
            new JsonObject { ["pricing"] = new JsonObject { ["duplex_price"] = 0.001 } },
            new JsonObject { ["pricing"] = new JsonObject { ["cover_page_price"] = -1 } },
            new JsonObject { ["pricing"] = new JsonObject { ["simplex_price"] = 100 } },
            new JsonObject { ["pricing"] = new JsonObject { ["simplex_price"] = "abc" } },
            new JsonObject { ["pricing"] = new JsonObject { ["simplex_price"] = true } },
            new JsonObject { ["pricing"] = new JsonObject { ["delivery_percentages"] = new JsonObject { ["TEST-X"] = -1 } } },
            new JsonObject { ["pricing"] = new JsonObject { ["delivery_percentages"] = new JsonObject { ["TEST-X"] = 100.1 } } },
            new JsonObject { ["pricing"] = new JsonObject { ["delivery_percentages"] = new JsonArray(1, 2) } },
            new JsonObject { ["pricing"] = new JsonObject { ["urgency_prices"] = new JsonObject { ["低"] = -0.01 } } },
            new JsonObject { ["pricing"] = new JsonObject { ["urgency_prices"] = new JsonObject { ["高"] = 100 } } },
            new JsonObject { ["pricing"] = new JsonObject { ["urgency_prices"] = "bad" } },
            new JsonObject { ["pricing"] = new JsonObject { ["pickup_address"] = 123 } },
            new JsonObject { ["pricing"] = new JsonArray(1) },
        };
        foreach (var bad in invalidBodies)
        {
            var resp = await SendAsync(host, HttpMethod.Post, "/api/pricing", bad, printerToken: adminDevice, clientId: "TEST-ADMIN-PRICING");
            AssertFailure(resp, HttpStatusCode.BadRequest);
            Assert.Equal(before, await File.ReadAllBytesAsync(file));
        }
    }

    [Fact]
    public async Task Profile_avatar_theme_device_login_and_bind_lifecycle()
    {
        await using var host = await StartAsync(_root);
        var user = await LoginAsync(host, "wx-BIND-USER");
        // 资料 JSON
        var prof = await SendAsync(host, HttpMethod.Post, "/api/profile", new { nickname = "TEST昵称" }, bearer: user);
        Assert.Equal(HttpStatusCode.OK, prof.Status);
        Assert.Equal("TEST昵称", prof.Body["nickname"]!.GetValue<string>());
        var got = await SendAsync(host, HttpMethod.Get, "/api/profile", bearer: user);
        Assert.Equal("TEST昵称", got.Body["nickname"]!.GetValue<string>());
        // 头像 multipart：magic 校验 + 公共读取
        var pngBytes = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3, 4 };
        using (var form = new MultipartFormDataContent())
        {
            form.Add(new StringContent("TEST头像昵称"), "nickname");
            var fileContent = new ByteArrayContent(pngBytes);
            fileContent.Headers.ContentType = MediaTypeHeaderValue.Parse("image/png");
            form.Add(fileContent, "avatar", "TEST-avatar.png");
            using var req = new HttpRequestMessage(HttpMethod.Post, "/api/profile") { Content = form };
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", user);
            using var resp = await host.Http.SendAsync(req);
            var txt = await resp.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            Assert.Contains("/api/avatar?openid=wx-BIND-USER&v=", txt);
        }
        var avatarUrl = (await SendAsync(host, HttpMethod.Get, "/api/profile", bearer: user)).Body["avatar_url"]!.GetValue<string>();
        Assert.StartsWith("https://cloud.example.test/api/avatar?openid=wx-BIND-USER&v=", avatarUrl);
        using (var avatarResp = await host.Http.GetAsync(avatarUrl["https://cloud.example.test".Length..]))
        {
            Assert.Equal(HttpStatusCode.OK, avatarResp.StatusCode);
            Assert.Equal("image/png", avatarResp.Content.Headers.ContentType!.MediaType);
            Assert.Equal(pngBytes, await avatarResp.Content.ReadAsByteArrayAsync());
        }
        AssertFailure(await SendAsync(host, HttpMethod.Get, "/api/avatar"), HttpStatusCode.BadRequest, "缺少 openid");
        AssertFailure(await SendAsync(host, HttpMethod.Get, "/api/avatar?openid=TEST-NO-USER"), HttpStatusCode.NotFound, "无头像");
        using (var badForm = new MultipartFormDataContent())
        {
            badForm.Add(new ByteArrayContent(Encoding.UTF8.GetBytes("not-image")), "avatar", "bad.png");
            using var req = new HttpRequestMessage(HttpMethod.Post, "/api/profile") { Content = badForm };
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", user);
            using var resp = await host.Http.SendAsync(req);
            Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
        }
        // 设备登录：首登发 device_secret + 稳定 dev_ openid；后续必须正确 secret，不带/错误 403
        var firstDevice = await SendAsync(host, HttpMethod.Post, "/api/device_login", new { device_id = "TEST-DEVICE-0001" });
        Assert.Equal(HttpStatusCode.OK, firstDevice.Status);
        Assert.False(string.IsNullOrWhiteSpace(firstDevice.Body["device_secret"]!.GetValue<string>()));
        var devToken = firstDevice.Body["token"]!.GetValue<string>();
        var devOpenid = firstDevice.Body["openid"]!.GetValue<string>();
        Assert.StartsWith("dev_", devOpenid);
        Assert.False(firstDevice.Body["registered"]!.GetValue<bool>());
        AssertFailure(await SendAsync(host, HttpMethod.Post, "/api/device_login", new { device_id = "TEST-DEVICE-0001" }), HttpStatusCode.Forbidden);
        AssertFailure(await SendAsync(host, HttpMethod.Post, "/api/device_login", new { device_id = "TEST-DEVICE-0001", device_secret = "TEST-WRONG" }), HttpStatusCode.Forbidden);
        AssertFailure(await SendAsync(host, HttpMethod.Post, "/api/device_login", new { device_id = "short" }), HttpStatusCode.BadRequest);
        var secondDevice = await SendAsync(host, HttpMethod.Post, "/api/device_login", new { device_id = "TEST-DEVICE-0001", device_secret = firstDevice.Body["device_secret"]!.GetValue<string>() });
        Assert.Equal(HttpStatusCode.OK, secondDevice.Status);
        Assert.False(secondDevice.Body.ContainsKey("device_secret"));
        Assert.Equal(devOpenid, secondDevice.Body["openid"]!.GetValue<string>());
        // 绑定流程：微信账号生成密钥 → 仅 dev_ 账号兑换 → 切换微信身份 → 重命名/解绑回退 dev_
        AssertFailure(await SendAsync(host, HttpMethod.Post, "/api/bind/create", new { validity_minutes = 5 }, bearer: devToken), HttpStatusCode.BadRequest, "微信");
        var bindCreate = await SendAsync(host, HttpMethod.Post, "/api/bind/create", new { validity_minutes = 5 }, bearer: user);
        Assert.Equal(HttpStatusCode.OK, bindCreate.Status);
        var bindKey = bindCreate.Body["key"]!.GetValue<string>();
        Assert.Equal(8, bindKey.Length);
        AssertFailure(await SendAsync(host, HttpMethod.Post, "/api/bind/redeem", new { key = bindKey }, bearer: user), HttpStatusCode.BadRequest, "APP");
        AssertFailure(await SendAsync(host, HttpMethod.Post, "/api/bind/redeem", new { key = "ZZZZ0000" }, bearer: devToken), HttpStatusCode.NotFound);
        var redeemed = await SendAsync(host, HttpMethod.Post, "/api/bind/redeem", new { key = bindKey.ToLowerInvariant() }, bearer: devToken);
        Assert.Equal(HttpStatusCode.OK, redeemed.Status);
        var wxSwitchedToken = redeemed.Body["token"]!.GetValue<string>();
        Assert.Equal("wx-BIND-USER", redeemed.Body["openid"]!.GetValue<string>());
        Assert.Equal(devOpenid, redeemed.Body["dev_openid"]!.GetValue<string>());
        Assert.Equal("guest", redeemed.Body["role"]!.GetValue<string>());
        Assert.Equal("wx-BIND-USER", (await SendAsync(host, HttpMethod.Get, "/api/me", bearer: wxSwitchedToken)).Body["openid"]!.GetValue<string>());
        var devices = await SendAsync(host, HttpMethod.Get, "/api/bind/devices", bearer: user);
        Assert.Equal(1, devices.Body["device_count"]!.GetValue<int>());
        Assert.Equal(bindKey, devices.Body["devices"]![0]!["key"]!.GetValue<string>());
        AssertFailure(await SendAsync(host, HttpMethod.Post, "/api/bind/rename", new { dev_openid = devOpenid, nickname = "" }, bearer: user), HttpStatusCode.BadRequest);
        AssertFailure(await SendAsync(host, HttpMethod.Post, "/api/bind/rename", new { dev_openid = devOpenid, nickname = "超长昵称一二三四五六七八九十一二三四五六七八九十一" }, bearer: user), HttpStatusCode.BadRequest);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(host, HttpMethod.Post, "/api/bind/rename", new { dev_openid = devOpenid, nickname = "TEST平板" }, bearer: user)).Status);
        Assert.Equal("TEST平板", (await SendAsync(host, HttpMethod.Get, "/api/bind/devices", bearer: user)).Body["devices"]![0]!["nickname"]!.GetValue<string>());
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(host, HttpMethod.Post, "/api/bind/revoke", new { dev_openid = devOpenid }, bearer: user)).Status);
        Assert.Equal(0, (await SendAsync(host, HttpMethod.Get, "/api/bind/devices", bearer: user)).Body["device_count"]!.GetValue<int>());
        // 设备资料/临时授权兑换 admin 用户类列表
        var admin = await LoginAsync(host, "TEST-ADMIN-A");
        var lic = await SendAsync(host, HttpMethod.Post, "/api/license/create", new { type = "temp", validity_minutes = 5 }, bearer: admin);
        var licKey = lic.Body["key"]!.GetValue<string>();
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(host, HttpMethod.Post, "/api/license/redeem", new { key = licKey }, bearer: user)).Status);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(host, HttpMethod.Get, "/api/admin/users", bearer: admin)).Status);
        // 临时授权后获得打印机访问权限，可写主题并反映在 /api/me
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(host, HttpMethod.Put, "/api/me/theme", new { theme_mode = "dark" }, bearer: user)).Status);
        Assert.Equal("dark", (await SendAsync(host, HttpMethod.Get, "/api/me", bearer: user)).Body["theme_mode"]!.GetValue<string>());
        // 超管管理员详情/临时用户历史包含关联密钥
        var tempUsers = await SendAsync(host, HttpMethod.Get, "/api/admin/temp_users", bearer: admin);
        Assert.Equal(1, tempUsers.Body["count"]!.GetValue<int>());
        Assert.Equal(licKey, tempUsers.Body["users"]![0]!["license_key"]!.GetValue<string>());
        var detail = await SendAsync(host, HttpMethod.Get, "/api/admin/user_detail?openid=wx-BIND-USER", bearer: admin);
        Assert.Equal(HttpStatusCode.OK, detail.Status);
        Assert.Equal("TEST头像昵称", detail.Body["nickname"]!.GetValue<string>());
        Assert.Equal("temp", detail.Body["license_info"]!["type"]!.GetValue<string>());
    }
}
