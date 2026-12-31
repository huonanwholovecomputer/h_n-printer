using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Hn.Backend.Auth;
using Hn.Backend.Data;
using Hn.Backend.Downloads;
using Hn.Backend.Scheduler;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;

namespace Hn.Backend.Tests;

/// <summary>P4-F 管理/统计/下载码/存储/安全/日志/站点兼容/定时清理任务 可红集成测试。</summary>
public class BackendP4FTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "hn-backend-p4f-" + Guid.NewGuid().ToString("N"));
    public BackendP4FTests() => Directory.CreateDirectory(_root);
    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private sealed class FakeWeChat : IWeChatSessionClient
    {
        public Task<WeChatSessionResult> ExchangeAsync(string code, string appId, string appSecret, CancellationToken cancellationToken = default)
            => Task.FromResult(WeChatSessionResult.Success(code.StartsWith("TEST-CODE-", StringComparison.Ordinal) ? code["TEST-CODE-".Length..] : "wx-" + code));
    }
    private sealed class FakeSigner : IDownloadUrlSigner
    {
        public string? Presign(string version, int ttlSeconds) => $"https://cos.example.test/TEST-OBJECT/{Uri.EscapeDataString(version)}?sig=TEST-SIGNATURE&ttl={ttlSeconds}";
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
        LegacyPrinterToken = "TEST-LEGACY-PRINTER-TOKEN", WeChatAppId = "TEST-WX-APPID", WeChatAppSecret = "TEST-WX-SECRET-NOT-REAL",
        SchedulerEnabled = false, DownloadBaseUrl = "https://cloud.example.test", DownloadGithubUrl = "https://github.example.test/TEST/releases",
    };
    private async Task<TestHost> StartAsync(string sub, Func<BackendOptions, BackendOptions>? configure = null, IDownloadUrlSigner? signer = null)
    {
        var root = Path.Combine(_root, sub); Directory.CreateDirectory(root);
        var options = configure is null ? BaseOptions(root) : configure(BaseOptions(root));
        var app = BackendApplication.Create(new[] { "--urls", "http://127.0.0.1:0" }, options, new FakeWeChat(), null, null, signer);
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        return new TestHost { App = app, Http = new HttpClient { BaseAddress = new Uri(address), Timeout = TimeSpan.FromSeconds(30) }, Factory = app.Services.GetRequiredService<SqliteConnectionFactory>(), Options = options };
    }

    private static async Task<(HttpStatusCode Status, string Text, byte[] Bytes, HttpResponseMessage Raw)> SendRawFullAsync(TestHost host, HttpMethod method, string path, HttpContent? content = null,
        string? bearer = null, string? printerToken = null, string? clientId = null, string? stationApi = null, bool allowRedirect = true)
    {
        using var request = new HttpRequestMessage(method, path) { Content = content };
        if (bearer is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        if (printerToken is not null) request.Headers.TryAddWithoutValidation("X-Printer-Token", printerToken);
        if (clientId is not null) request.Headers.TryAddWithoutValidation("X-Client-Id", clientId);
        if (stationApi is not null) request.Headers.TryAddWithoutValidation("X-Station-API", stationApi);
        HttpClient client = host.Http; HttpClient? temp = null;
        if (!allowRedirect) { temp = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = host.Http.BaseAddress, Timeout = TimeSpan.FromSeconds(30) }; client = temp; }
        try
        {
            var response = await client.SendAsync(request);
            var bytes = await response.Content.ReadAsByteArrayAsync();
            return (response.StatusCode, Encoding.UTF8.GetString(bytes), bytes, response);
        }
        finally { temp?.Dispose(); }
    }
    private static async Task<(HttpStatusCode Status, string Text, HttpResponseMessage Raw)> SendFullAsync(TestHost host, HttpMethod method, string path, object? body = null, string? bearer = null, string? printerToken = null, string? clientId = null, string? stationApi = null)
    {
        HttpContent? content = null;
        if (body is JsonObject jo) content = new StringContent(jo.ToJsonString(), Encoding.UTF8, "application/json");
        var r = await SendRawFullAsync(host, method, path, content, bearer, printerToken, clientId, stationApi);
        return (r.Status, r.Text, r.Raw);
    }
    private static JsonObject Json(string text) => JsonNode.Parse(text) as JsonObject ?? new JsonObject();
    private static async Task<JsonObject> SendJsonAsync(TestHost host, HttpMethod method, string path, object? body = null, string? bearer = null, string? printerToken = null, string? clientId = null, string? stationApi = null, bool allowRedirect = true)
    {
        HttpContent? content = null;
        if (body is JsonObject jo) content = new StringContent(jo.ToJsonString(), Encoding.UTF8, "application/json");
        else if (body is not null) content = new StringContent(System.Text.Json.JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        var r = await SendRawFullAsync(host, method, path, content, bearer, printerToken, clientId, stationApi, allowRedirect);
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
        var result = await SendRawFullAsync(host, HttpMethod.Post, "/api/upload", form, bearer: bearer);
        Assert.Equal(HttpStatusCode.OK, result.Status);
        var body = Json(result.Text);
        Assert.True(body["success"]?.GetValue<bool>() == true, result.Text);
        return body["file_id"]!.GetValue<string>();
    }

    [Fact]
    public async Task Admin_download_codes_lifecycle_used_codes_revoked_not_deleted_grants_and_switch_gate()
    {
        var host = await StartAsync("h1", o => o with { DownloadCosReady = true, DownloadChannelEnabled = true, DownloadDailyQuota = 100 }, new FakeSigner());
        await using var hostGuard = host;
        var admin = await LoginAsync(host, "TEST-SUPER-OPENID");
        var ordinaryAdmin = await LoginAsync(host, "TEST-ADMIN-A");
        var guest = await LoginAsync(host, "TEST-GUEST-P4F");

        // 鉴权：无登录 401、普通用户/普通管理员 403（下载码管理 8 条仅超级管理员）
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendRawFullAsync(host, HttpMethod.Get, "/api/admin/dl/codes")).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendRawFullAsync(host, HttpMethod.Get, "/api/admin/dl/codes", bearer: guest)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendRawFullAsync(host, HttpMethod.Get, "/api/admin/dl/codes", bearer: ordinaryAdmin)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendRawFullAsync(host, HttpMethod.Post, "/api/admin/dl/codes", new StringContent("{\"family\":\"temp\"}", Encoding.UTF8, "application/json"), bearer: ordinaryAdmin)).Status);
        var empty = await SendJsonAsync(host, HttpMethod.Get, "/api/admin/dl/codes", bearer: admin);
        Assert.True(empty["success"]!.GetValue<bool>());
        Assert.Empty(empty["codes"]!.AsArray());
        Assert.True(empty["enabled"]!.GetValue<bool>());
        Assert.True(empty["cos_ready"]!.GetValue<bool>());
        Assert.Equal(100, empty["daily_quota"]!.GetValue<int>());

        // 新建校验
        Assert.Equal(HttpStatusCode.BadRequest, (await SendRawFullAsync(host, HttpMethod.Post, "/api/admin/dl/codes", new StringContent("{\"days\":-1}", Encoding.UTF8, "application/json"), bearer: admin)).Status);
        var created = await SendJsonAsync(host, HttpMethod.Post, "/api/admin/dl/codes", new JsonObject { ["family"] = "temp", ["note"] = "测试临时码", ["max_uses"] = 2, ["hours"] = 48 }, bearer: admin);
        Assert.True(created["success"]!.GetValue<bool>(), created.ToJsonString());
        var cdkey = created["cdkey"]!.GetValue<string>();
        Assert.Equal(8, cdkey.Length);
        Assert.Equal(cdkey[..4] + "-" + cdkey[4..], created["code"]!.GetValue<string>());
        var codeId = created["item"]!["id"]!.GetValue<long>();
        Assert.Equal("active", created["item"]!["status"]!.GetValue<string>());
        Assert.Equal(2, created["item"]!["remaining_uses"]!.GetValue<int>());

        // 使用 2 次（max_uses=2）→ 第三次 code_exhausted
        var g1 = await SendJsonAsync(host, HttpMethod.Post, "/api/dl/grant", new JsonObject { ["code"] = cdkey, ["version"] = "5.0.0", ["hwid"] = "TEST-HW-1" });
        Assert.True(g1["success"]!.GetValue<bool>(), g1.ToJsonString());
        var g2 = await SendJsonAsync(host, HttpMethod.Post, "/api/dl/grant", new JsonObject { ["code"] = cdkey, ["version"] = "5.0.0", ["hwid"] = "TEST-HW-2" });
        Assert.True(g2["success"]!.GetValue<bool>());
        var g3 = await SendJsonAsync(host, HttpMethod.Post, "/api/dl/grant", new JsonObject { ["code"] = cdkey, ["version"] = "5.0.0", ["hwid"] = "TEST-HW-3" });
        Assert.Equal("code_exhausted", g3["code"]!.GetValue<string>());
        // 用第一个令牌真实下载一次（标记 consumed/hit_count），再查 grants
        var token = g1["url"]!.GetValue<string>()["https://cloud.example.test/dl/".Length..];
        var fetch = await SendRawFullAsync(host, HttpMethod.Get, "/dl/" + token, allowRedirect: false);
        Assert.Equal(HttpStatusCode.Redirect, fetch.Status);
        var grants = await SendJsonAsync(host, HttpMethod.Get, "/api/admin/dl/grants?limit=10", bearer: admin);
        Assert.True(grants["success"]!.GetValue<bool>());
        Assert.Equal(2, grants["items"]!.AsArray().Count);
        Assert.Equal(cdkey[..4] + "-" + cdkey[4..], grants["items"]![0]!["code"]!.GetValue<string>());
        Assert.Equal("5.0.0", grants["items"]![0]!["version"]!.GetValue<string>());
        Assert.Equal(0, grants["items"]![0]!["hit_count"]!.GetValue<int>());
        Assert.False(grants["items"]![0]!["used"]!.GetValue<bool>());
        Assert.Equal(1, grants["items"]![1]!["hit_count"]!.GetValue<int>());
        Assert.True(grants["items"]![1]!["used"]!.GetValue<bool>());
        Assert.True(grants["used_today"]!.GetValue<int>() >= 2);
        Assert.Equal(HttpStatusCode.BadRequest, (await SendRawFullAsync(host, HttpMethod.Get, "/api/admin/dl/grants?limit=abc", bearer: admin)).Status);

        // 已使用过的码删除 → 只作废不删除（记录与授权流水保留）
        var deleted = await SendJsonAsync(host, HttpMethod.Delete, "/api/admin/dl/codes/" + codeId, bearer: admin);
        Assert.True(deleted["success"]!.GetValue<bool>());
        Assert.False(deleted["deleted"]!.GetValue<bool>());
        Assert.True(deleted["revoked"]!.GetValue<bool>());
        await using (var conn = await host.Factory.OpenAsync())
        {
            await using var q = conn.CreateCommand(); q.CommandText = "SELECT status, used_count FROM download_codes WHERE id=$id"; q.Parameters.AddWithValue("$id", codeId);
            await using var r = await q.ExecuteReaderAsync(); Assert.True(await r.ReadAsync());
            Assert.Equal("revoked", r.GetString(0)); Assert.Equal(2L, r.GetInt64(1));
        }
        Assert.Equal(HttpStatusCode.Conflict, (await SendRawFullAsync(host, HttpMethod.Post, $"/api/admin/dl/codes/{codeId}/extend", new StringContent("{\"days\":1}", Encoding.UTF8, "application/json"), bearer: admin)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await SendRawFullAsync(host, HttpMethod.Delete, "/api/admin/dl/codes/999999", bearer: admin)).Status);

        // 未使用的码 DELETE 真删除
        var unused = await SendJsonAsync(host, HttpMethod.Post, "/api/admin/dl/codes", new JsonObject { ["family"] = "temp", ["max_uses"] = 5, ["hours"] = 1 }, bearer: admin);
        var unusedId = unused["item"]!["id"]!.GetValue<long>();
        var delUnused = await SendJsonAsync(host, HttpMethod.Delete, "/api/admin/dl/codes/" + unusedId, bearer: admin);
        Assert.True(delUnused["deleted"]!.GetValue<bool>());
        await using (var conn = await host.Factory.OpenAsync())
        {
            await using var q = conn.CreateCommand(); q.CommandText = "SELECT COUNT(*) FROM download_codes WHERE id=$id"; q.Parameters.AddWithValue("$id", unusedId);
            Assert.Equal(0L, Convert.ToInt64(await q.ExecuteScalarAsync()));
        }

        // 续期 / 作废 / 轮换（临时码：旧码立即作废）
        var temp = await SendJsonAsync(host, HttpMethod.Post, "/api/admin/dl/codes", new JsonObject { ["family"] = "temp", ["note"] = "续期测试", ["max_uses"] = 5, ["hours"] = 2 }, bearer: admin);
        var tempId = temp["item"]!["id"]!.GetValue<long>(); var beforeExp = temp["item"]!["expires_at"]!.GetValue<string>();
        var extended = await SendJsonAsync(host, HttpMethod.Post, $"/api/admin/dl/codes/{tempId}/extend", new JsonObject { ["days"] = 2, ["hours"] = 3 }, bearer: admin);
        Assert.True(extended["success"]!.GetValue<bool>(), extended.ToJsonString());
        Assert.True(string.CompareOrdinal(extended["item"]!["expires_at"]!.GetValue<string>(), beforeExp) > 0);
        Assert.Equal(HttpStatusCode.BadRequest, (await SendRawFullAsync(host, HttpMethod.Post, $"/api/admin/dl/codes/{tempId}/extend", new StringContent("{}", Encoding.UTF8, "application/json"), bearer: admin)).Status);
        var revoked = await SendJsonAsync(host, HttpMethod.Post, $"/api/admin/dl/codes/{tempId}/revoke", new JsonObject(), bearer: admin);
        Assert.Equal("revoked", revoked["status"]!.GetValue<string>());
        var afterRevoke = await SendJsonAsync(host, HttpMethod.Get, "/api/admin/dl/codes", bearer: admin);
        var revokedItem = afterRevoke["codes"]!.AsArray().First(c => c!["id"]!.GetValue<long>() == tempId)!;
        Assert.Equal("revoked", revokedItem["status"]!.GetValue<string>());
        Assert.Equal("code_revoked", (await SendJsonAsync(host, HttpMethod.Post, "/api/dl/grant", new JsonObject { ["code"] = temp["cdkey"]!.GetValue<string>(), ["version"] = "5.0.0", ["hwid"] = "TEST-HW-9" }))["code"]!.GetValue<string>());

        var temp2 = await SendJsonAsync(host, HttpMethod.Post, "/api/admin/dl/codes", new JsonObject { ["family"] = "temp", ["max_uses"] = 5, ["hours"] = 24 }, bearer: admin);
        var temp2Id = temp2["item"]!["id"]!.GetValue<long>(); var oldTemp2Key = temp2["cdkey"]!.GetValue<string>();
        var rotatedTemp = await SendJsonAsync(host, HttpMethod.Post, $"/api/admin/dl/codes/{temp2Id}/rotate", new JsonObject { ["days"] = 3 }, bearer: admin);
        Assert.NotEqual(oldTemp2Key, rotatedTemp["cdkey"]!.GetValue<string>());
        Assert.Equal(HttpStatusCode.NotFound, (await SendRawFullAsync(host, HttpMethod.Post, "/api/admin/dl/codes/999999/rotate", new StringContent("{}", Encoding.UTF8, "application/json"), bearer: admin)).Status);
        var listAfterRotate = await SendJsonAsync(host, HttpMethod.Get, "/api/admin/dl/codes", bearer: admin);
        Assert.Equal("revoked", listAfterRotate["codes"]!.AsArray().First(c => c!["id"]!.GetValue<long>() == temp2Id)!["status"]!.GetValue<string>());
        Assert.Equal("code_revoked", (await SendJsonAsync(host, HttpMethod.Post, "/api/dl/grant", new JsonObject { ["code"] = oldTemp2Key, ["version"] = "5.0.0", ["hwid"] = "TEST-HW-9" }))["code"]!.GetValue<string>());

        // 内部码：懒生成/创建切换；轮换走过渡期（旧码 grace 内仍可授权）
        var internal1 = await SendJsonAsync(host, HttpMethod.Post, "/api/admin/dl/codes", new JsonObject { ["family"] = "internal", ["note"] = "内部一" }, bearer: admin);
        var internal1Key = internal1["cdkey"]!.GetValue<string>(); var internal1Id = internal1["item"]!["id"]!.GetValue<long>();
        Assert.True(internal1["item"]!["permanent"]!.GetValue<bool>());
        var internal2 = await SendJsonAsync(host, HttpMethod.Post, "/api/admin/dl/codes", new JsonObject { ["family"] = "internal", ["note"] = "内部二" }, bearer: admin);
        var internal2Key = internal2["cdkey"]!.GetValue<string>(); var internal2Id = internal2["item"]!["id"]!.GetValue<long>();
        var codeList = await SendJsonAsync(host, HttpMethod.Get, "/api/admin/dl/codes", bearer: admin);
        Assert.Equal(internal2Key, codeList["current"]!.GetValue<string>());
        Assert.Equal("revoked", codeList["codes"]!.AsArray().First(c => c!["id"]!.GetValue<long>() == internal1Id)!["status"]!.GetValue<string>());
        var printerCode = await SendJsonAsync(host, HttpMethod.Get, "/api/printer/dl/code", printerToken: "TEST-LEGACY-PRINTER-TOKEN");
        Assert.Equal(internal2Key, printerCode["cdkey"]!.GetValue<string>());
        var rotatedInternal = await SendJsonAsync(host, HttpMethod.Post, $"/api/admin/dl/codes/{internal2Id}/rotate", new JsonObject(), bearer: admin);
        var internal3Key = rotatedInternal["cdkey"]!.GetValue<string>();
        Assert.NotEqual(internal2Key, internal3Key);
        var oldGrace = await SendJsonAsync(host, HttpMethod.Post, "/api/dl/grant", new JsonObject { ["code"] = internal2Key, ["version"] = "5.0.0", ["hwid"] = "TEST-HW-1" });
        Assert.True(oldGrace["success"]!.GetValue<bool>(), oldGrace.ToJsonString());
        var newInternalGrant = await SendJsonAsync(host, HttpMethod.Post, "/api/dl/grant", new JsonObject { ["code"] = internal3Key, ["version"] = "5.0.0", ["hwid"] = "TEST-HW-1" });
        Assert.True(newInternalGrant["success"]!.GetValue<bool>());
        Assert.Equal(internal3Key, (await SendJsonAsync(host, HttpMethod.Get, "/api/printer/dl/code", printerToken: "TEST-LEGACY-PRINTER-TOKEN"))["cdkey"]!.GetValue<string>());

        // 通道总闸 switch：关 → /api/dl/grant 403 channel_closed；开 → 恢复
        Assert.Equal(HttpStatusCode.BadRequest, (await SendRawFullAsync(host, HttpMethod.Post, "/api/admin/dl/switch", new StringContent("{\"enabled\":\"maybe\"}", Encoding.UTF8, "application/json"), bearer: admin)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendRawFullAsync(host, HttpMethod.Post, "/api/admin/dl/switch", new StringContent("{\"enabled\":false}", Encoding.UTF8, "application/json"), bearer: guest)).Status);
        var off = await SendJsonAsync(host, HttpMethod.Post, "/api/admin/dl/switch", new JsonObject { ["enabled"] = false }, bearer: admin);
        Assert.False(off["enabled"]!.GetValue<bool>());
        var listOff = await SendJsonAsync(host, HttpMethod.Get, "/api/admin/dl/codes", bearer: admin);
        Assert.False(listOff["enabled"]!.GetValue<bool>());
        var closed = await SendRawFullAsync(host, HttpMethod.Post, "/api/dl/grant", new StringContent(new JsonObject { ["code"] = internal3Key, ["version"] = "5.0.0", ["hwid"] = "TEST-HW-1" }.ToJsonString(), Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.Forbidden, closed.Status);
        Assert.Equal("channel_closed", Json(closed.Text)["code"]!.GetValue<string>());
        var on = await SendJsonAsync(host, HttpMethod.Post, "/api/admin/dl/switch", new JsonObject { ["enabled"] = true }, bearer: admin);
        Assert.True(on["enabled"]!.GetValue<bool>());
        var reopened = await SendJsonAsync(host, HttpMethod.Post, "/api/dl/grant", new JsonObject { ["code"] = internal3Key, ["version"] = "5.0.0", ["hwid"] = "TEST-HW-1" });
        Assert.True(reopened["success"]!.GetValue<bool>(), reopened.ToJsonString());
    }

    [Fact]
    public async Task Storage_security_logs_and_scheduler_jobs_respect_switch_lease_and_retention()
    {
        var host = await StartAsync("h2");
        await using var hostGuard = host;
        var admin = await LoginAsync(host, "TEST-ADMIN-A");
        var guest = await LoginAsync(host, "TEST-GUEST-P4F2");
        var legacy = "TEST-LEGACY-PRINTER-TOKEN";

        // ---------- 存储 ----------
        Assert.Equal(HttpStatusCode.Forbidden, (await SendRawFullAsync(host, HttpMethod.Get, "/api/admin/storage", bearer: guest)).Status);
        var st0 = await SendJsonAsync(host, HttpMethod.Get, "/api/admin/storage", bearer: admin);
        Assert.True(st0["success"]!.GetValue<bool>());
        Assert.Equal(0, st0["total_files"]!.GetValue<int>());
        Assert.Equal(7, st0["retention_days"]!.GetValue<int>());
        var f1 = await UploadAsync(host, admin, "TEST-store-1.pdf", Encoding.UTF8.GetBytes("%PDF-1.4 " + new string('S', 300)));
        var f2 = await UploadAsync(host, admin, "TEST-store-2.pdf", Encoding.UTF8.GetBytes("%PDF-1.4 " + new string('T', 700)));
        var st1 = await SendJsonAsync(host, HttpMethod.Get, "/api/admin/storage", bearer: admin);
        Assert.Equal(2, st1["total_files"]!.GetValue<int>());
        Assert.Equal(1000 + 18, st1["total_size"]!.GetValue<long>());
        Assert.Equal(2, st1["samples"]!.AsArray().Count);
        var saved = await SendJsonAsync(host, HttpMethod.Post, "/api/admin/storage", new JsonObject { ["retention_days"] = 2, ["retention_hours"] = 5 }, bearer: admin);
        Assert.Equal(2, saved["retention_days"]!.GetValue<int>()); Assert.Equal(5, saved["retention_hours"]!.GetValue<int>());
        var pubRetention = await SendJsonAsync(host, HttpMethod.Get, "/api/retention_config");
        Assert.Equal(2 * 24 + 5, pubRetention["server_retention_hours"]!.GetValue<int>());
        Assert.Equal(HttpStatusCode.BadRequest, (await SendRawFullAsync(host, HttpMethod.Post, "/api/admin/storage", new StringContent("{\"retention_days\":99}", Encoding.UTF8, "application/json"), bearer: admin)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await SendRawFullAsync(host, HttpMethod.Post, "/api/admin/storage", new StringContent("{}", Encoding.UTF8, "application/json"), bearer: admin)).Status);
        // 回拨一个文件时间 → DELETE 清理过期文件（活跃订单引用不删）
        await using (var conn = await host.Factory.OpenAsync())
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE files SET created_at='2020-01-01 00:00:00' WHERE id=$id"; cmd.Parameters.AddWithValue("$id", f1); await cmd.ExecuteNonQueryAsync();
            await using var ord = conn.CreateCommand();
            ord.CommandText = "INSERT INTO orders(id,file_id,file,status,created_at,openid,source,order_number) VALUES(8301,$fid,'TEST-store-1.pdf','sent','2020-01-01 00:00:00','TEST-ADMIN-A','wechat','TEST-STORE-ORD')";
            ord.Parameters.AddWithValue("$fid", f1); await ord.ExecuteNonQueryAsync();
        }
        var cleaned = await SendJsonAsync(host, HttpMethod.Delete, "/api/admin/storage", new JsonObject { ["force"] = true }, bearer: admin);
        Assert.True(cleaned["success"]!.GetValue<bool>(), cleaned.ToJsonString());
        Assert.Equal(1, cleaned["deleted_count"]!.GetValue<int>());
        Assert.Equal(1, cleaned["total_files"]!.GetValue<int>());
        await using (var conn = await host.Factory.OpenAsync())
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT COALESCE(path,'') FROM files WHERE id=$id"; cmd.Parameters.AddWithValue("$id", f1);
            Assert.Equal("", (string?)await cmd.ExecuteScalarAsync());
            await using var audit = conn.CreateCommand();
            audit.CommandText = "SELECT COUNT(*) FROM file_audit WHERE action='delete' AND actor='storage-cleanup' AND file_id=$id"; audit.Parameters.AddWithValue("$id", f1);
            Assert.Equal(1L, Convert.ToInt64(await audit.ExecuteScalarAsync()));
        }
        Assert.False(File.Exists(Path.Combine(host.Options.UploadDirectory, f1 + ".pdf")));
        Assert.True(File.Exists(Path.Combine(host.Options.UploadDirectory, f2 + ".pdf")));

        // ---------- 安全阈值 ----------
        Assert.Equal(HttpStatusCode.Forbidden, (await SendRawFullAsync(host, HttpMethod.Get, "/api/admin/security", bearer: guest)).Status);
        var sec0 = await SendJsonAsync(host, HttpMethod.Get, "/api/admin/security", bearer: admin);
        Assert.True(sec0["success"]!.GetValue<bool>());
        Assert.Equal(2048, sec0["security"]!["user_quota_mb"]!.GetValue<int>());
        Assert.Equal(24, sec0["security"]!["queued_timeout_hours"]!.GetValue<int>());
        var secSaved = await SendJsonAsync(host, HttpMethod.Post, "/api/admin/security", new JsonObject { ["user_quota_mb"] = 4096, ["queued_timeout_hours"] = 12 }, bearer: admin);
        Assert.True(secSaved["success"]!.GetValue<bool>(), secSaved.ToJsonString());
        Assert.Equal(4096, secSaved["security"]!["user_quota_mb"]!.GetValue<int>());
        Assert.Equal(12, (await SendJsonAsync(host, HttpMethod.Get, "/api/admin/security", bearer: admin))["security"]!["queued_timeout_hours"]!.GetValue<int>());
        Assert.Equal(HttpStatusCode.BadRequest, (await SendRawFullAsync(host, HttpMethod.Post, "/api/admin/security", new StringContent("{\"upload_rate_limit\":0}", Encoding.UTF8, "application/json"), bearer: admin)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await SendRawFullAsync(host, HttpMethod.Post, "/api/admin/security", new StringContent("{}", Encoding.UTF8, "application/json"), bearer: admin)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendRawFullAsync(host, HttpMethod.Post, "/api/admin/security", new StringContent("{\"user_quota_mb\":1}", Encoding.UTF8, "application/json"), bearer: guest)).Status);

        // ---------- 日志 ----------
        Assert.Equal(HttpStatusCode.Forbidden, (await SendRawFullAsync(host, HttpMethod.Post, "/api/log/report", new StringContent("{\"level\":\"info\",\"message\":\"x\"}", Encoding.UTF8, "application/json"))).Status);
        var logUser = await SendJsonAsync(host, HttpMethod.Post, "/api/log/report", new JsonObject { ["level"] = "warn", ["message"] = "TEST-前端告警", ["source"] = "frontend" }, bearer: guest);
        Assert.True(logUser["success"]!.GetValue<bool>(), logUser.ToJsonString());
        Assert.Equal(HttpStatusCode.BadRequest, (await SendRawFullAsync(host, HttpMethod.Post, "/api/log/report", new StringContent("{\"level\":\"critical\",\"message\":\"x\"}", Encoding.UTF8, "application/json"), bearer: guest)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await SendRawFullAsync(host, HttpMethod.Post, "/api/log/report", new StringContent("{\"level\":\"info\",\"message\":\"\"}", Encoding.UTF8, "application/json"), bearer: guest)).Status);
        var logDevTok = await IssueDeviceTokenAsync(host, "dev-log-1", "print");
        var logDevice = await SendJsonAsync(host, HttpMethod.Post, "/api/log/report", new JsonObject { ["level"] = "error", ["message"] = "TEST-设备错误" }, printerToken: logDevTok, clientId: "dev-log-1");
        Assert.True(logDevice["success"]!.GetValue<bool>(), logDevice.ToJsonString());
        var longMsg = "TEST-LONG-" + new string('L', 600);
        _ = await SendJsonAsync(host, HttpMethod.Post, "/api/log/report", new JsonObject { ["level"] = "info", ["message"] = longMsg }, printerToken: logDevTok, clientId: "dev-log-1");

        var printOnly = await IssueDeviceTokenAsync(host, "dev-log-printonly", "print");
        Assert.Equal(HttpStatusCode.Forbidden, (await SendRawFullAsync(host, HttpMethod.Get, "/api/log/fetch", printerToken: printOnly, clientId: "dev-log-printonly")).Status);
        var fetched = await SendJsonAsync(host, HttpMethod.Get, "/api/log/fetch?type=frontend&tail=50", printerToken: legacy);
        Assert.True(fetched["success"]!.GetValue<bool>(), fetched.ToJsonString());
        Assert.Contains("TEST-前端告警", fetched["content"]!.GetValue<string>());
        Assert.Equal("frontend", fetched["source"]!.GetValue<string>());
        Assert.True(fetched["size"]!.GetValue<int>() > 0);
        Assert.Equal(HttpStatusCode.BadRequest, (await SendRawFullAsync(host, HttpMethod.Get, "/api/log/fetch?type=bogus", printerToken: legacy)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await SendRawFullAsync(host, HttpMethod.Get, "/api/log/fetch?tail=abc", printerToken: legacy)).Status);

        var collectedAll = await SendJsonAsync(host, HttpMethod.Post, "/api/log/collect_all", new JsonObject { ["timeout"] = 3 }, printerToken: legacy);
        Assert.True(collectedAll["success"]!.GetValue<bool>(), collectedAll.ToJsonString());
        Assert.True(collectedAll["collected"]!.GetValue<int>() >= 2);
        Assert.Contains("TEST-设备错误", collectedAll["logs"]!["dev-log-1"]!.GetValue<string>());

        // 设备登记后 log/devices 列出（online 需心跳/活动；此处只断言登记存在）
        _ = await SendJsonAsync(host, HttpMethod.Post, "/api/printer/bind_owner", new JsonObject { ["client_id"] = "dev-log-1", ["owner_name"] = "日志设备" }, printerToken: logDevTok, clientId: "dev-log-1");
        var logDevices = await SendJsonAsync(host, HttpMethod.Get, "/api/log/devices", printerToken: legacy);
        Assert.True(logDevices["success"]!.GetValue<bool>());
        Assert.Contains(logDevices["devices"]!.AsArray(), d => d!["client_id"]!.GetValue<string>() == "dev-log-1");
        Assert.Equal(2, logDevices["proto"]!["log"]!.GetValue<int>());

        // 分片浏览：list/read、48KB 上限、路径穿越拒绝、未知文件 404
        var list = await SendJsonAsync(host, HttpMethod.Post, "/api/log/browse", new JsonObject { ["client_id"] = "dev-log-1", ["action"] = "list" }, printerToken: legacy);
        Assert.True(list["success"]!.GetValue<bool>(), list.ToJsonString());
        var files = list["files"]!.AsArray();
        Assert.Contains(files, f => f!["name"]!.GetValue<string>() == "device.log");
        var size = files.First(f => f!["name"]!.GetValue<string>() == "device.log")!["size"]!.GetValue<int>();
        Assert.True(size > 600);
        var part1 = await SendJsonAsync(host, HttpMethod.Post, "/api/log/browse", new JsonObject { ["client_id"] = "dev-log-1", ["action"] = "read", ["name"] = "device.log", ["offset"] = 0, ["max_bytes"] = 100 }, printerToken: legacy);
        Assert.True(part1["success"]!.GetValue<bool>(), part1.ToJsonString());
        Assert.Equal(100, part1["bytes"]!.GetValue<int>());
        Assert.Equal(100, part1["next_offset"]!.GetValue<int>());
        Assert.False(part1["eof"]!.GetValue<bool>());
        Assert.True(part1["truncated"]!.GetValue<bool>());
        Assert.Equal(100, Encoding.UTF8.GetBytes(part1["content"]!.GetValue<string>()).Length);
        var part2 = await SendJsonAsync(host, HttpMethod.Post, "/api/log/browse", new JsonObject { ["client_id"] = "dev-log-1", ["action"] = "read", ["name"] = "device.log", ["offset"] = 100, ["max_bytes"] = 100000 }, printerToken: legacy);
        Assert.True(part2["success"]!.GetValue<bool>());
        Assert.True(part2["eof"]!.GetValue<bool>());
        Assert.Equal(size - 100, part2["bytes"]!.GetValue<int>());
        Assert.Equal(size, part2["size"]!.GetValue<int>());
        Assert.Equal(HttpStatusCode.BadRequest, (await SendRawFullAsync(host, HttpMethod.Post, "/api/log/browse", new StringContent(new JsonObject { ["client_id"] = "dev-log-1", ["action"] = "read", ["name"] = "../secret" }.ToJsonString(), Encoding.UTF8, "application/json"), printerToken: legacy)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await SendRawFullAsync(host, HttpMethod.Post, "/api/log/browse", new StringContent(new JsonObject { ["client_id"] = "dev-log-1", ["action"] = "read", ["name"] = "nope.log" }.ToJsonString(), Encoding.UTF8, "application/json"), printerToken: legacy)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await SendRawFullAsync(host, HttpMethod.Post, "/api/log/browse", new StringContent(new JsonObject { ["client_id"] = "dev-log-1", ["action"] = "read", ["name"] = "device.log", ["offset"] = -1 }.ToJsonString(), Encoding.UTF8, "application/json"), printerToken: legacy)).Status);

        // ---------- 定时清理任务：关闭时零写入；开启并取得租约才清理 ----------
        var jobHost = await StartAsync("h2-jobs-off");
        await using var jobOffGuard = jobHost;
        var schedOff = jobHost.App.Services.GetRequiredService<SchedulerBackgroundService>();
        var filesJobOff = jobHost.App.Services.GetRequiredService<ExpiredFilesCleanupJob>();
        var timeoutsJobOff = jobHost.App.Services.GetRequiredService<TimeoutTasksReclaimJob>();
        var dlJobOff = jobHost.App.Services.GetRequiredService<ExpiredDownloadTokensCleanupJob>();
        await SeedExpiredFixturesAsync(jobHost, "off");
        Assert.False(await schedOff.ExecuteTickAsync());
        Assert.Equal(0, filesJobOff.RunCount); Assert.Equal(0, timeoutsJobOff.RunCount); Assert.Equal(0, dlJobOff.RunCount);
        await AssertExpiredFixturesUntouchedAsync(jobHost, "off");

        var jobHostOn = await StartAsync("h2-jobs-on", o => o with { SchedulerEnabled = true, SchedulerInterval = TimeSpan.FromHours(1), SchedulerInstanceId = "TEST-JOB-OWNER-A" });
        await using var jobOnGuard = jobHostOn;
        var schedOn = jobHostOn.App.Services.GetRequiredService<SchedulerBackgroundService>();
        await SeedExpiredFixturesAsync(jobHostOn, "on");
        Assert.True(await schedOn.ExecuteTickAsync());
        Assert.True(schedOn.JobRuns >= 3);
        await AssertExpiredFixturesCleanedAsync(jobHostOn, "on");
        // 清理后仍有效的数据不被误删：未过期文件/未来令牌/新排队任务保留
        await using (var conn = await jobHostOn.Factory.OpenAsync())
        {
            await using var q = conn.CreateCommand();
            q.CommandText = "SELECT (SELECT COUNT(*) FROM files WHERE id='keep-file-on') + (SELECT COUNT(*) FROM download_grants WHERE token_hash='keep-grant-on') + (SELECT COUNT(*) FROM order_files WHERE id=8892 AND status='queued')";
            Assert.Equal(3L, Convert.ToInt64(await q.ExecuteScalarAsync()));
        }
    }

    private static async Task SeedExpiredFixturesAsync(TestHost host, string tag)
    {
        var oldFile = Path.Combine(host.Options.UploadDirectory, "TEST-expired-" + tag + ".pdf");
        var keepFile = Path.Combine(host.Options.UploadDirectory, "TEST-keep-" + tag + ".pdf");
        Directory.CreateDirectory(host.Options.UploadDirectory);
        await File.WriteAllTextAsync(oldFile, "%PDF-1.4 TEST-EXPIRED");
        await File.WriteAllTextAsync(keepFile, "%PDF-1.4 TEST-KEEP");
        await using var conn = await host.Factory.OpenAsync();
        foreach (var sql in new[]
        {
            $"INSERT INTO files(id, original_name, saved_name, path, size, created_at, page_count, openid, retention_hours, deleted_at, publisher_client) VALUES('exp-file-{tag}','TEST-expired.pdf','TEST-expired-{tag}.pdf','{oldFile.Replace("'", "''")}',100,'2020-01-01 00:00:00',1,'TEST-ADMIN-A',1,'','')",
            $"INSERT INTO files(id, original_name, saved_name, path, size, created_at, page_count, openid, retention_hours, deleted_at, publisher_client) VALUES('keep-file-{tag}','TEST-keep.pdf','TEST-keep-{tag}.pdf','{keepFile.Replace("'", "''")}',100,'2099-01-01 00:00:00',1,'TEST-ADMIN-A',1,'','')",
            $"INSERT INTO files(id, original_name, saved_name, path, size, created_at, page_count, openid, retention_hours, deleted_at, publisher_client) VALUES('timeout-file-{tag}','TEST-timeout.pdf','TEST-timeout-{tag}.pdf','',100,'2099-01-01 00:00:00',1,'TEST-ADMIN-A',1,'','')",
            $"INSERT INTO orders(id,file_id,file,status,created_at,openid,source,order_number) VALUES(8801,'timeout-file-{tag}','TEST-timeout.pdf','queued','2020-01-01 00:00:00','TEST-ADMIN-A','wechat','TEST-JOB-ORD-{tag}')",
            $"INSERT INTO order_files(id,order_id,file_id,file_name,copies,page_count,status,created_at,duplex,sort_index) VALUES(8811,8801,'timeout-file-{tag}','TEST-timeout.pdf',1,1,'queued','2020-01-01 00:00:00','off',0)",
            $"INSERT INTO order_files(id,order_id,file_id,file_name,copies,page_count,status,created_at,duplex,sort_index) VALUES(8892,8801,'timeout-file-{tag}','TEST-keep.pdf',1,1,'queued','2099-01-01 00:00:00','off',1)",
            "INSERT INTO download_codes(id,code,family,note,created_at,status,expires_at) VALUES(8701,'JOBCODE1','temp','job test','2020-01-01 00:00:00','active','2020-01-02 00:00:00')",
            $"INSERT INTO download_grants(token_hash, code_id, version, created_at, expires_at) VALUES('expired-grant-{tag}',8701,'5.0.0','2020-01-01 00:00:00','2020-01-01 00:10:00')",
            $"INSERT INTO download_grants(token_hash, code_id, version, created_at, expires_at) VALUES('keep-grant-{tag}',8701,'5.0.0','2099-01-01 00:00:00','2099-01-01 00:10:00')",
        })
        {
            await using var cmd = conn.CreateCommand(); cmd.CommandText = sql; await cmd.ExecuteNonQueryAsync();
        }
    }

    private static async Task AssertExpiredFixturesUntouchedAsync(TestHost host, string tag)
    {
        await using var conn = await host.Factory.OpenAsync();
        await using var q = conn.CreateCommand();
        q.CommandText = $"SELECT (SELECT COUNT(*) FROM files WHERE id='exp-file-{tag}' AND path<>'' AND deleted_at='') + (SELECT COUNT(*) FROM order_files WHERE id=8811 AND status='queued') + (SELECT COUNT(*) FROM download_grants WHERE token_hash='expired-grant-{tag}')";
        Assert.Equal(3L, Convert.ToInt64(await q.ExecuteScalarAsync()));
    }

    private static async Task AssertExpiredFixturesCleanedAsync(TestHost host, string tag)
    {
        await using var conn = await host.Factory.OpenAsync();
        await using var q = conn.CreateCommand();
        q.CommandText = "SELECT path FROM files WHERE id=$id"; q.Parameters.AddWithValue("$id", "exp-file-" + tag);
        Assert.Equal("", (string?)await q.ExecuteScalarAsync());
        Assert.False(File.Exists(Path.Combine(host.Options.UploadDirectory, "TEST-expired-" + tag + ".pdf")));
        await using var t = conn.CreateCommand();
        t.CommandText = "SELECT status, reject_reason FROM order_files WHERE id=8811"; await using var tr = await t.ExecuteReaderAsync();
        Assert.True(await tr.ReadAsync()); Assert.Equal("timeout", tr.GetString(0)); Assert.Equal("timeout", tr.GetString(1));
        await using var o = conn.CreateCommand(); o.CommandText = "SELECT status FROM orders WHERE id=8801";
        // 8801 还有 8892 仍 queued（未超时），按聚合仍为 queued；超时子任务已独立 mark timeout
        Assert.Equal("queued", (string?)await o.ExecuteScalarAsync());
        await using var g = conn.CreateCommand();
        g.CommandText = "SELECT (SELECT COUNT(*) FROM download_grants WHERE token_hash=$exp) + (SELECT COUNT(*) FROM download_grants WHERE token_hash=$keep)";
        g.Parameters.AddWithValue("$exp", "expired-grant-" + tag); g.Parameters.AddWithValue("$keep", "keep-grant-" + tag);
        Assert.Equal(1L, Convert.ToInt64(await g.ExecuteScalarAsync()));
    }

    [Fact]
    public async Task Station_register_persists_max_queue_validates_and_updates_only_when_provided()
    {
        var host = await StartAsync("station-maxq");
        await using var hostGuard = host;
        var token = await IssueDeviceTokenAsync(host, "dev-station-maxq", "print");
        var client = "dev-station-maxq";

        foreach (var invalid in new JsonNode?[]
                 {
                     0, 101, "12", 12.5, true, null,
                 })
        {
            var body = new JsonObject
            {
                ["name"] = "测试站点", ["capabilities"] = new JsonObject { ["duplex"] = "none" },
                ["max_queue"] = invalid,
            };
            var raw = await SendRawFullAsync(host, HttpMethod.Post, "/api/station/register",
                new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
                printerToken: token, clientId: client, stationApi: "1");
            Assert.True(raw.Status == HttpStatusCode.BadRequest, $"invalid max_queue={invalid?.ToJsonString() ?? "null"}: {raw.Status} {raw.Text}");
            Assert.Equal("CODE_INVALID", Json(raw.Text)["code"]!.GetValue<string>());
        }

        var reg12 = await SendJsonAsync(host, HttpMethod.Post, "/api/station/register", new JsonObject
        {
            ["name"] = "测试站点", ["capabilities"] = new JsonObject { ["duplex"] = "none" },
            ["owner_name"] = "站点甲", ["max_queue"] = 12,
        }, printerToken: token, clientId: client, stationApi: "1");
        Assert.True(reg12["success"]!.GetValue<bool>(), reg12.ToJsonString());
        await using (var conn = await host.Factory.OpenAsync())
        {
            await using var q = conn.CreateCommand();
            q.CommandText = "SELECT max_queue, owner_name FROM stations WHERE id=$s";
            q.Parameters.AddWithValue("$s", client);
            await using var r = await q.ExecuteReaderAsync();
            Assert.True(await r.ReadAsync());
            Assert.Equal(12, r.GetInt32(0));
            Assert.Equal("站点甲", r.GetString(1));
        }
        var state12 = await SendJsonAsync(host, HttpMethod.Get, "/api/station/state", printerToken: token, clientId: client, stationApi: "1");
        Assert.Equal(12, state12["max_queue"]!.GetValue<int>());
        Assert.Equal("站点甲", state12["owner_name"]!.GetValue<string>());

        // 不带 max_queue 的重新注册保留已保存值。
        var regKeep = await SendJsonAsync(host, HttpMethod.Post, "/api/station/register", new JsonObject
        {
            ["name"] = "测试站点", ["capabilities"] = new JsonObject { ["duplex"] = "none" },
        }, printerToken: token, clientId: client, stationApi: "1");
        Assert.True(regKeep["success"]!.GetValue<bool>(), regKeep.ToJsonString());
        var stateKeep = await SendJsonAsync(host, HttpMethod.Get, "/api/station/state", printerToken: token, clientId: client, stationApi: "1");
        Assert.Equal(12, stateKeep["max_queue"]!.GetValue<int>());

        var reg17 = await SendJsonAsync(host, HttpMethod.Post, "/api/station/register", new JsonObject
        {
            ["name"] = "测试站点", ["capabilities"] = new JsonObject { ["duplex"] = "none" }, ["max_queue"] = 17,
        }, printerToken: token, clientId: client, stationApi: "1");
        Assert.True(reg17["success"]!.GetValue<bool>(), reg17.ToJsonString());
        var state17 = await SendJsonAsync(host, HttpMethod.Get, "/api/station/state", printerToken: token, clientId: client, stationApi: "1");
        Assert.Equal(17, state17["max_queue"]!.GetValue<int>());
    }

    [Fact]
    public async Task Station_compat_six_routes_auth_idempotency_stage_monotonic_duplex_filter_and_final_override()
    {
        var host = await StartAsync("h3");
        await using var hostGuard = host;
        var legacy = "TEST-LEGACY-PRINTER-TOKEN";
        var stationA = await IssueDeviceTokenAsync(host, "dev-station-a", "print");
        var stationB = await IssueDeviceTokenAsync(host, "dev-station-b", "print");
        var adminDev = await IssueDeviceTokenAsync(host, "dev-admin-a", "print", "admin");
        var adminOnly = await IssueDeviceTokenAsync(host, "dev-admin-only", "admin");

        // 头部/权限闸门：响应都带 X-Station-API: 1
        var noHeader = await SendRawFullAsync(host, HttpMethod.Post, "/api/station/register", new StringContent(new JsonObject { ["name"] = "缺头站点", ["capabilities"] = new JsonObject { ["duplex"] = "none" } }.ToJsonString(), Encoding.UTF8, "application/json"), printerToken: stationA, clientId: "dev-station-a");
        Assert.Equal(HttpStatusCode.Forbidden, noHeader.Status);
        Assert.Equal("1", noHeader.Raw.Headers.GetValues("X-Station-API").First());
        var noToken = await SendRawFullAsync(host, HttpMethod.Get, "/api/station/queue", stationApi: "1");
        Assert.Equal(HttpStatusCode.Forbidden, noToken.Status);
        Assert.Equal("TOKEN_INVALID", Json(noToken.Text)["code"]!.GetValue<string>());
        Assert.Equal(HttpStatusCode.Forbidden, (await SendRawFullAsync(host, HttpMethod.Get, "/api/station/state", printerToken: adminOnly, clientId: "dev-admin-only", stationApi: "1")).Status);

        // 无站点注册时：站点路由 404 STATION_NOT_FOUND；普通设备通道完全不受影响
        var stateNone = await SendFullAsync(host, HttpMethod.Get, "/api/station/state", printerToken: stationA, clientId: "dev-station-a", stationApi: "1");
        Assert.Equal(HttpStatusCode.NotFound, stateNone.Status);
        Assert.Equal("1", stateNone.Raw.Headers.GetValues("X-Station-API").First());
        Assert.Equal("STATION_NOT_FOUND", Json(stateNone.Text)["code"]!.GetValue<string>());
        Assert.Equal("STATION_NOT_FOUND", (await SendJsonAsync(host, HttpMethod.Post, "/api/station/event", new JsonObject { ["v"] = 1, ["kind"] = "heartbeat", ["id"] = "e0", ["station_id"] = "dev-station-a" }, printerToken: stationA, clientId: "dev-station-a", stationApi: "1"))["code"]!.GetValue<string>());
        Assert.True((await SendJsonAsync(host, HttpMethod.Get, "/api/printer_status"))["success"]!.GetValue<bool>());

        // 注册：非法能力/名称 400；正确注册返回档案 + caps + 响应头
        Assert.Equal("STATION_NOT_FOUND", (await SendJsonAsync(host, HttpMethod.Post, "/api/station/event", new JsonObject { ["v"] = 1, ["kind"] = "heartbeat", ["id"] = "e0b" }, printerToken: stationA, clientId: "dev-station-a", stationApi: "1"))["code"]!.GetValue<string>());
        var badDuplex = await SendRawFullAsync(host, HttpMethod.Post, "/api/station/register", new StringContent(new JsonObject { ["name"] = "坏站点", ["capabilities"] = new JsonObject { ["duplex"] = "double" } }.ToJsonString(), Encoding.UTF8, "application/json"), printerToken: stationA, clientId: "dev-station-a", stationApi: "1");
        Assert.Equal(HttpStatusCode.BadRequest, badDuplex.Status);
        Assert.Equal("CODE_INVALID", Json(badDuplex.Text)["code"]!.GetValue<string>());
        Assert.Equal(HttpStatusCode.BadRequest, (await SendRawFullAsync(host, HttpMethod.Post, "/api/station/register", new StringContent(new JsonObject { ["name"] = "" }.ToJsonString(), Encoding.UTF8, "application/json"), printerToken: stationA, clientId: "dev-station-a", stationApi: "1")).Status);
        var regA = await SendFullAsync(host, HttpMethod.Post, "/api/station/register", new JsonObject { ["name"] = "一楼站点", ["location"] = "前台", ["capabilities"] = new JsonObject { ["duplex"] = "none" }, ["auto_start"] = true, ["panel"] = true }, printerToken: stationA, clientId: "dev-station-a", stationApi: "1");
        Assert.Equal(HttpStatusCode.OK, regA.Status);
        Assert.Equal("1", regA.Raw.Headers.GetValues("X-Station-API").First());
        var regAJson = Json(regA.Text);
        Assert.True(regAJson["success"]!.GetValue<bool>(), regA.Text);
        Assert.Equal("dev-station-a", regAJson["station_id"]!.GetValue<string>());
        Assert.Equal("none", regAJson["caps"]!["duplex"]!.GetValue<string>());
        Assert.Equal("一楼站点", regAJson["station"]!["name"]!.GetValue<string>());
        var regB = await SendJsonAsync(host, HttpMethod.Post, "/api/station/register", new JsonObject { ["name"] = "二楼站点", ["capabilities"] = new JsonObject { ["duplex"] = "auto" } }, printerToken: stationB, clientId: "dev-station-b", stationApi: "1");
        Assert.True(regB["success"]!.GetValue<bool>(), regB.ToJsonString());

        // 队列准备：双面单 + 单面单 + 指定本站点单
        await using (var conn = await host.Factory.OpenAsync())
        {
            foreach (var (oid, ofid, num, duplex, target) in new[] { (8401L, 8411L, "TEST-ST-DUPLEX", "on", ""), (8402L, 8412L, "TEST-ST-SIMPLEX", "off", ""), (8403L, 8413L, "TEST-ST-TARGET", "off", "dev-station-a") })
            {
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = "INSERT INTO orders(id,file,duplex,copies,status,created_at,openid,source,order_number,target_client) VALUES($id,'TEST-st.pdf',$d,1,'queued','2026-12-21 10:00:00','TEST-ADMIN-A','wechat',$num,$target); INSERT INTO order_files(id,order_id,file_name,copies,page_count,status,created_at,duplex,sort_index) VALUES($ofid,$id,'TEST-st.pdf',1,2,'queued','2026-12-21 10:00:00',$d,0);";
                cmd.Parameters.AddWithValue("$id", oid); cmd.Parameters.AddWithValue("$ofid", ofid); cmd.Parameters.AddWithValue("$num", num); cmd.Parameters.AddWithValue("$d", duplex); cmd.Parameters.AddWithValue("$target", target);
                await cmd.ExecuteNonQueryAsync();
            }
        }
        // duplex=none 站点过滤双面单：A 只看到 8412/8413；B（auto）看到全部 3 条
        var queueA = await SendJsonAsync(host, HttpMethod.Get, "/api/station/queue", printerToken: stationA, clientId: "dev-station-a", stationApi: "1");
        Assert.True(queueA["success"]!.GetValue<bool>(), queueA.ToJsonString());
        var idsA = queueA["queue"]!.AsArray().Select(x => x!["task_id"]!.GetValue<long>()).ToList();
        Assert.Equal(new[] { 8412L, 8413L }, idsA);
        Assert.Equal("none", queueA["capabilities"]!["duplex"]!.GetValue<string>());
        var queueB = await SendJsonAsync(host, HttpMethod.Get, "/api/station/queue", printerToken: stationB, clientId: "dev-station-b", stationApi: "1");
        Assert.Equal(new[] { 8411L, 8412L }, queueB["queue"]!.AsArray().Select(x => x!["task_id"]!.GetValue<long>()).ToArray());

        // state / pause / resume
        var stateA = await SendJsonAsync(host, HttpMethod.Get, "/api/station/state", printerToken: stationA, clientId: "dev-station-a", stationApi: "1");
        Assert.True(stateA["success"]!.GetValue<bool>());
        Assert.False(stateA["paused"]!.GetValue<bool>());
        Assert.Equal("idle", stateA["status"]!.GetValue<string>());
        Assert.Equal(2, stateA["queue_depth"]!.GetValue<int>());
        Assert.Null(stateA["eta_seconds"]);
        Assert.Equal(HttpStatusCode.BadRequest, (await SendRawFullAsync(host, HttpMethod.Post, "/api/station/pause", new StringContent("{\"mode\":\"weird\"}", Encoding.UTF8, "application/json"), printerToken: stationA, clientId: "dev-station-a", stationApi: "1")).Status);
        var paused = await SendJsonAsync(host, HttpMethod.Post, "/api/station/pause", new JsonObject { ["mode"] = "hard", ["reason"] = "换纸" }, printerToken: stationA, clientId: "dev-station-a", stationApi: "1");
        Assert.True(paused["paused"]!.GetValue<bool>()); Assert.Equal("paused", paused["status"]!.GetValue<string>()); Assert.Equal("hard", paused["pause_mode"]!.GetValue<string>());
        var statePaused = await SendJsonAsync(host, HttpMethod.Get, "/api/station/state", printerToken: stationA, clientId: "dev-station-a", stationApi: "1");
        Assert.True(statePaused["paused"]!.GetValue<bool>()); Assert.Equal("换纸", statePaused["pause_reason"]!.GetValue<string>());
        var resumed = await SendJsonAsync(host, HttpMethod.Post, "/api/station/resume", new JsonObject(), printerToken: stationA, clientId: "dev-station-a", stationApi: "1");
        Assert.False(resumed["paused"]!.GetValue<bool>()); Assert.Equal("idle", resumed["status"]!.GetValue<string>());

        // 事件信封校验
        Assert.Equal("CODE_INVALID", (await SendJsonAsync(host, HttpMethod.Post, "/api/station/event", new JsonObject { ["v"] = 2, ["kind"] = "stage", ["id"] = "bad-v", ["station_id"] = "dev-station-a", ["data"] = new JsonObject { ["task_id"] = 8412, ["stage"] = "pass1" } }, printerToken: stationA, clientId: "dev-station-a", stationApi: "1"))["code"]!.GetValue<string>());
        Assert.Equal("CODE_INVALID", (await SendJsonAsync(host, HttpMethod.Post, "/api/station/event", new JsonObject { ["v"] = 1, ["kind"] = "stage", ["station_id"] = "dev-station-a", ["data"] = new JsonObject { ["task_id"] = 8412, ["stage"] = "pass1" } }, printerToken: stationA, clientId: "dev-station-a", stationApi: "1"))["code"]!.GetValue<string>());
        var expiredEvent = await SendJsonAsync(host, HttpMethod.Post, "/api/station/event", new JsonObject { ["v"] = 1, ["kind"] = "heartbeat", ["id"] = "evt-old", ["station_id"] = "dev-station-a", ["ts"] = DateTimeOffset.UtcNow.AddHours(-26).ToUnixTimeSeconds() }, printerToken: stationA, clientId: "dev-station-a", stationApi: "1");
        Assert.Equal("EXPIRED", expiredEvent["code"]!.GetValue<string>());

        // stage 单调 + 事件幂等
        var stage1 = await SendJsonAsync(host, HttpMethod.Post, "/api/station/event", new JsonObject { ["v"] = 1, ["kind"] = "stage", ["id"] = "evt-stage-1", ["station_id"] = "dev-station-a", ["data"] = new JsonObject { ["task_id"] = 8412, ["stage"] = "pass2" } }, printerToken: stationA, clientId: "dev-station-a", stationApi: "1");
        Assert.True(stage1["applied"]!.GetValue<bool>(), stage1.ToJsonString());
        Assert.Equal("pass2", stage1["stage"]!.GetValue<string>());
        var dupStage = await SendJsonAsync(host, HttpMethod.Post, "/api/station/event", new JsonObject { ["v"] = 1, ["kind"] = "stage", ["id"] = "evt-stage-1", ["station_id"] = "dev-station-a", ["data"] = new JsonObject { ["task_id"] = 8412, ["stage"] = "pass1" } }, printerToken: stationA, clientId: "dev-station-a", stationApi: "1");
        Assert.True(dupStage["duplicate"]!.GetValue<bool>()); Assert.False(dupStage["applied"]!.GetValue<bool>());
        var regression = await SendRawFullAsync(host, HttpMethod.Post, "/api/station/event", new StringContent(new JsonObject { ["v"] = 1, ["kind"] = "stage", ["id"] = "evt-stage-2", ["station_id"] = "dev-station-a", ["data"] = new JsonObject { ["task_id"] = 8412, ["stage"] = "pass1" } }.ToJsonString(), Encoding.UTF8, "application/json"), printerToken: stationA, clientId: "dev-station-a", stationApi: "1");
        Assert.Equal(HttpStatusCode.Conflict, regression.Status);
        Assert.Equal("STAGE_REGRESSION", Json(regression.Text)["code"]!.GetValue<string>());
        var equalStage = await SendJsonAsync(host, HttpMethod.Post, "/api/station/event", new JsonObject { ["v"] = 1, ["kind"] = "stage", ["id"] = "evt-stage-3", ["station_id"] = "dev-station-a", ["data"] = new JsonObject { ["task_id"] = 8412, ["stage"] = "pass2" } }, printerToken: stationA, clientId: "dev-station-a", stationApi: "1");
        Assert.True(equalStage["applied"]!.GetValue<bool>());

        // print_success 终裁（硬规矩 6）+ 非归属拒绝
        await using (var conn = await host.Factory.OpenAsync())
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE order_files SET status='printing', operator_client='dev-station-a', last_operator_client='dev-station-a', locked_at='2026-12-21 10:01:00' WHERE id IN (8412,8413); UPDATE orders SET status='printing' WHERE id IN (8402,8403);";
            await cmd.ExecuteNonQueryAsync();
        }
        var ps1 = await SendJsonAsync(host, HttpMethod.Post, "/api/station/event", new JsonObject { ["v"] = 1, ["kind"] = "print_success", ["id"] = "evt-ps-1", ["station_id"] = "dev-station-a", ["data"] = new JsonObject { ["task_id"] = 8412 } }, printerToken: stationA, clientId: "dev-station-a", stationApi: "1");
        Assert.True(ps1["applied"]!.GetValue<bool>(), ps1.ToJsonString());
        Assert.Equal("sent", ps1["status"]!.GetValue<string>());
        await using (var conn = await host.Factory.OpenAsync())
        {
            await using var q = conn.CreateCommand(); q.CommandText = "SELECT status, source FROM orders WHERE id=8402";
            await using var r = await q.ExecuteReaderAsync(); Assert.True(await r.ReadAsync());
            Assert.Equal("sent", r.GetString(0)); Assert.Equal("wechat", r.GetString(1));
        }
        // 人工订正为 failed（终态）→ 站点 print_success 仍可终裁覆盖回 sent
        var fix = await SendJsonAsync(host, HttpMethod.Post, "/api/admin/order_status", new JsonObject { ["order_id"] = 8402, ["status"] = "failed", ["by"] = "值班员" }, printerToken: legacy);
        Assert.True(fix["success"]!.GetValue<bool>(), fix.ToJsonString());
        var ps2 = await SendJsonAsync(host, HttpMethod.Post, "/api/station/event", new JsonObject { ["v"] = 1, ["kind"] = "print_success", ["id"] = "evt-ps-2", ["station_id"] = "dev-station-a", ["data"] = new JsonObject { ["task_id"] = 8412 } }, printerToken: stationA, clientId: "dev-station-a", stationApi: "1");
        Assert.True(ps2["applied"]!.GetValue<bool>(), ps2.ToJsonString());
        Assert.Equal("sent", ps2["status"]!.GetValue<string>());
        await using (var conn = await host.Factory.OpenAsync())
        {
            await using var q = conn.CreateCommand(); q.CommandText = "SELECT status, source FROM orders WHERE id=8402";
            await using var r = await q.ExecuteReaderAsync(); Assert.True(await r.ReadAsync());
            Assert.Equal("sent", r.GetString(0)); Assert.Equal("wechat", r.GetString(1));
        }
        // 幂等重放不再触发副作用
        var replay = await SendJsonAsync(host, HttpMethod.Post, "/api/station/event", new JsonObject { ["v"] = 1, ["kind"] = "print_success", ["id"] = "evt-ps-1", ["station_id"] = "dev-station-a", ["data"] = new JsonObject { ["task_id"] = 8412 } }, printerToken: stationA, clientId: "dev-station-a", stationApi: "1");
        Assert.True(replay["duplicate"]!.GetValue<bool>()); Assert.False(replay["applied"]!.GetValue<bool>());
        // 非归属站点冒报 print_success → 403 且不改库
        var wrongOwner = await SendRawFullAsync(host, HttpMethod.Post, "/api/station/event", new StringContent(new JsonObject { ["v"] = 1, ["kind"] = "print_success", ["id"] = "evt-ps-wrong", ["station_id"] = "dev-station-b", ["data"] = new JsonObject { ["task_id"] = 8413 } }.ToJsonString(), Encoding.UTF8, "application/json"), printerToken: stationB, clientId: "dev-station-b", stationApi: "1");
        Assert.Equal(HttpStatusCode.Forbidden, wrongOwner.Status);
        Assert.Equal("TASK_NOT_OWNED", Json(wrongOwner.Text)["code"]!.GetValue<string>());

        // print_fail：归属站点记录失败；父单聚合 failed
        var pf = await SendJsonAsync(host, HttpMethod.Post, "/api/station/event", new JsonObject { ["v"] = 1, ["kind"] = "print_fail", ["id"] = "evt-pf-1", ["station_id"] = "dev-station-a", ["data"] = new JsonObject { ["task_id"] = 8413, ["reason"] = "卡纸" } }, printerToken: stationA, clientId: "dev-station-a", stationApi: "1");
        Assert.True(pf["applied"]!.GetValue<bool>(), pf.ToJsonString());
        await using (var conn = await host.Factory.OpenAsync())
        {
            await using var q = conn.CreateCommand(); q.CommandText = "SELECT of1.status, of1.reject_reason, o.status FROM order_files of1 JOIN orders o ON o.id=of1.order_id WHERE of1.id=8413";
            await using var r = await q.ExecuteReaderAsync(); Assert.True(await r.ReadAsync());
            Assert.Equal("failed", r.GetString(0)); Assert.Equal("卡纸", r.GetString(1)); Assert.Equal("failed", r.GetString(2));
        }

        // 队列反映结果：A 剩余 0 条（8412 sent / 8413 failed / 8411 双面被过滤）；B 只剩 8411
        Assert.Empty((await SendJsonAsync(host, HttpMethod.Get, "/api/station/queue", printerToken: stationA, clientId: "dev-station-a", stationApi: "1"))["queue"]!.AsArray());
        Assert.Equal(new[] { 8411L }, (await SendJsonAsync(host, HttpMethod.Get, "/api/station/queue", printerToken: stationB, clientId: "dev-station-b", stationApi: "1"))["queue"]!.AsArray().Select(x => x!["task_id"]!.GetValue<long>()).ToArray());
        // 未注册站点（永久休眠）不影响普通设备状态端点
        // — adminDev token 只用于确认未注册的第三个站点身份不干扰普通通道 —
        var third = await IssueDeviceTokenAsync(host, "dev-station-c", "print");
        Assert.Equal("STATION_NOT_FOUND", (await SendJsonAsync(host, HttpMethod.Get, "/api/station/state", printerToken: third, clientId: "dev-station-c", stationApi: "1"))["code"]!.GetValue<string>());
        Assert.True((await SendJsonAsync(host, HttpMethod.Get, "/api/printer_status"))["success"]!.GetValue<bool>());
        _ = adminDev;
    }
}
