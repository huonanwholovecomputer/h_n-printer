using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Hn.Backend.Auth;
using Hn.Backend.Downloads;
using Hn.Backend.Files;
using Hn.Backend.Data;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Hn.Backend.Tests;

/// <summary>P4-D 文件上传/预览/缩略图(硬规矩16)/审计/字体库 11 条/下载令牌 可红集成测试。</summary>
public class BackendP4DTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "hn-backend-p4d-" + Guid.NewGuid().ToString("N"));
    public BackendP4DTests() => Directory.CreateDirectory(_root);
    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private sealed class FakePreviewConverter : IPreviewConverter
    {
        public int Calls; public int Active; public int MaxActive; public int DelayMs = 80;
        public async Task<PreviewPage?> RenderAsync(string sourcePath, string extension, int page, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Calls);
            var current = Interlocked.Increment(ref Active);
            lock (this) if (current > MaxActive) MaxActive = current;
            try
            {
                await Task.Delay(DelayMs, cancellationToken).ConfigureAwait(false);
                if (extension is ".txt" or ".csv") return null;
                return new PreviewPage(new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, (byte)page }, "jpeg", 3);
            }
            finally { Interlocked.Decrement(ref Active); }
        }
    }

    private sealed class FakeSigner : IDownloadUrlSigner
    {
        public string? Presign(string version, int ttlSeconds) => $"https://cos.example.test/TEST-OBJECT/{Uri.EscapeDataString(version)}?sig=TEST-SIGNATURE&ttl={ttlSeconds}";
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
        public FakePreviewConverter? Converter { get; init; }
        public System.Collections.Concurrent.ConcurrentQueue<string> Logs { get; init; } = new();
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
        SchedulerEnabled = false, UserQuotaBytes = 8L * 1024 * 1024, PublisherQuotaBytes = 8L * 1024 * 1024,
    };

    private async Task<TestHost> StartAsync(string sub, Func<BackendOptions, BackendOptions>? configure = null, FakePreviewConverter? converter = null, IDownloadUrlSigner? signer = null)
    {
        var root = Path.Combine(_root, sub);
        Directory.CreateDirectory(root);
        var options = configure is null ? BaseOptions(root) : configure(BaseOptions(root));
        converter ??= new FakePreviewConverter();
        var logQueue = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var app = BackendApplication.Create(new[] { "--urls", "http://127.0.0.1:0" }, options, new FakeWeChat(), new[] { new QueueLoggerProvider(logQueue) }, converter, signer);
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        return new TestHost
        {
            App = app, Http = new HttpClient { BaseAddress = new Uri(address), Timeout = TimeSpan.FromSeconds(30) },
            Factory = app.Services.GetRequiredService<SqliteConnectionFactory>(), Options = options, Converter = converter, Logs = logQueue,
        };
    }

    private sealed class QueueLoggerProvider : ILoggerProvider
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<string> _queue;
        public QueueLoggerProvider(System.Collections.Concurrent.ConcurrentQueue<string> queue) => _queue = queue;
        public ILogger CreateLogger(string categoryName) => new QLogger(categoryName, _queue);
        public void Dispose() { }
        private sealed class QLogger(string category, System.Collections.Concurrent.ConcurrentQueue<string> queue) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel level) => true;
            public void Log<TState>(LogLevel level, EventId id, TState state, Exception? ex, Func<TState, Exception?, string> formatter)
                => queue.Enqueue(category + ":" + level + ":" + formatter(state, ex) + (ex is null ? "" : " EX=" + ex.GetType().Name + ":" + ex.Message));
        }
    }

    private static async Task<(HttpStatusCode Status, string Text, byte[] Bytes, HttpResponseMessage Raw)> SendRawAsync(TestHost host, HttpMethod method, string path,
        HttpContent? content = null, string? bearer = null, string? printerToken = null, string? clientId = null, bool allowRedirect = true)
    {
        using var request = new HttpRequestMessage(method, path) { Content = content };
        if (bearer is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        if (printerToken is not null) request.Headers.TryAddWithoutValidation("X-Printer-Token", printerToken);
        if (clientId is not null) request.Headers.TryAddWithoutValidation("X-Client-Id", clientId);
        HttpClient client = host.Http;
        HttpClient? temp = null;
        if (!allowRedirect)
        {
            temp = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = host.Http.BaseAddress, Timeout = TimeSpan.FromSeconds(30) };
            client = temp;
        }
        try
        {
            var response = await client.SendAsync(request);
            var bytes = await response.Content.ReadAsByteArrayAsync();
            var text = Encoding.UTF8.GetString(bytes);
            return (response.StatusCode, text, bytes, response);
        }
        finally { temp?.Dispose(); }
    }

    private static JsonObject Json(string text) => JsonNode.Parse(text) as JsonObject ?? new JsonObject();

    private static async Task<JsonObject> SendJsonAsync(TestHost host, HttpMethod method, string path, object? body = null, string? bearer = null, string? printerToken = null, string? clientId = null)
    {
        HttpContent? content = null;
        if (body is JsonObject jo) content = new StringContent(jo.ToJsonString(), Encoding.UTF8, "application/json");
        else if (body is not null) content = new StringContent(System.Text.Json.JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        var result = await SendRawAsync(host, method, path, content, bearer, printerToken, clientId);
        return Json(result.Text);
    }

    private static MultipartFormDataContent Multipart(byte[] fileBytes, string fileName, params (string Key, string Value)[] fields)
    {
        var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(fileBytes);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        form.Add(file, "file", fileName);
        foreach (var (key, value) in fields) form.Add(new StringContent(value, Encoding.UTF8), key);
        return form;
    }

    private static async Task<string> LoginAsync(TestHost host, string openId)
    {
        var body = await SendJsonAsync(host, HttpMethod.Post, "/api/login", new JsonObject { ["code"] = "TEST-CODE-" + openId });
        Assert.True(body["success"]?.GetValue<bool>() == true, body.ToJsonString());
        return body["token"]!.GetValue<string>();
    }

    private static async Task<string> UploadAsync(TestHost host, string bearer, string fileName, byte[] bytes, string? fileFieldName = null)
    {
        var fields = fileFieldName is null ? Array.Empty<(string, string)>() : new[] { ("file_name", fileFieldName) };
        var result = await SendRawAsync(host, HttpMethod.Post, "/api/upload", Multipart(bytes, fileName, fields), bearer: bearer);
        Assert.Equal(HttpStatusCode.OK, result.Status);
        var body = Json(result.Text);
        Assert.True(body["success"]?.GetValue<bool>() == true, result.Text);
        return body["file_id"]!.GetValue<string>();
    }

    private static byte[] Jpeg(int length = 32)
    {
        var data = new byte[length];
        data[0] = 0xFF; data[1] = 0xD8; data[2] = 0xFF; data[3] = 0xE0;
        for (var i = 4; i < length; i++) data[i] = (byte)(i % 251);
        return data;
    }

    [Fact]
    public async Task Upload_list_detail_delete_audit_and_quota_guard()
    {
        var host = await StartAsync("h1");
        await using var hostGuard = host;
        var admin = await LoginAsync(host, "TEST-ADMIN-A");
        var guest = await LoginAsync(host, "TEST-GUEST-A");

        // 危险类型/白名单外类型在落盘前拒绝
        var html = await SendRawAsync(host, HttpMethod.Post, "/api/upload", Multipart(Encoding.UTF8.GetBytes("<script>") , "TEST-evil.html"), bearer: admin);
        Assert.Equal(HttpStatusCode.BadRequest, html.Status);
        Assert.Contains("不支持", html.Text);
        var exe = await SendRawAsync(host, HttpMethod.Post, "/api/upload", Multipart(new byte[] { 1, 2, 3 }, "TEST-evil.exe"), bearer: admin);
        Assert.Equal(HttpStatusCode.BadRequest, exe.Status);
        // waiter: 未登录 401、guest 无许可 403
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendRawAsync(host, HttpMethod.Post, "/api/upload", Multipart(new byte[] { 1 }, "TEST-a.pdf"))).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendRawAsync(host, HttpMethod.Post, "/api/upload", Multipart(new byte[] { 1 }, "TEST-a.pdf"), bearer: guest)).Status);

        var id1 = await UploadAsync(host, admin, "TEST-one.pdf", Encoding.UTF8.GetBytes("%PDF-1.4 TEST-ONE " + new string('A', 200)));
        var id2 = await UploadAsync(host, admin, "tmp_hex.pdf", Encoding.UTF8.GetBytes("%PDF-1.4 TEST-TWO " + new string('B', 100)), "展板文件.pdf");
        Assert.NotEqual(id1, id2);

        var mine = await SendJsonAsync(host, HttpMethod.Get, "/api/my_files?page=1&per_page=20", bearer: admin);
        Assert.True(mine["success"]!.GetValue<bool>());
        Assert.Equal(2, mine["total"]!.GetValue<int>());
        var files = mine["files"]!.AsArray();
        var names = files.Select(f => f!["original_name"]!.GetValue<string>()).ToList();
        Assert.Contains("TEST-one.pdf", names);
        Assert.Contains("展板文件.pdf", names);

        var detail = await SendJsonAsync(host, HttpMethod.Get, "/api/file_detail/" + id1, bearer: admin);
        Assert.True(detail["success"]!.GetValue<bool>());
        Assert.Equal("TEST-one.pdf", detail["file"]!["original_name"]!.GetValue<string>());
        var forbiddenDetail = await SendJsonAsync(host, HttpMethod.Get, "/api/file_detail/" + id1, bearer: guest);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendRawAsync(host, HttpMethod.Get, "/api/file_detail/" + id1, bearer: guest)).Status);
        _ = forbiddenDetail;

        // 签名下载：有效令牌 200 原字节；无/篡改/过期/换文件/绑定任务归属不符一律 403；审计留痕
        var signed = host.App.Services.GetRequiredService<SignedDownloadService>();
        var payloadBytes = Encoding.UTF8.GetBytes("%PDF-1.4 TEST-ONE " + new string('A', 200));
        var okToken = signed.Sign(id1, "TEST-ADMIN-A");
        var dl = await SendRawAsync(host, HttpMethod.Get, "/api/download/" + id1 + "?t=" + Uri.EscapeDataString(okToken));
        Assert.Equal(HttpStatusCode.OK, dl.Status);
        Assert.Equal(payloadBytes, dl.Bytes);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendRawAsync(host, HttpMethod.Get, "/api/download/" + id1)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendRawAsync(host, HttpMethod.Get, "/api/download/" + id1 + "?t=" + Uri.EscapeDataString(okToken + "x"))).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendRawAsync(host, HttpMethod.Get, "/api/download/" + id1 + "?t=" + Uri.EscapeDataString(signed.Sign(id2, "TEST-ADMIN-A")))).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendRawAsync(host, HttpMethod.Get, "/api/download/" + id1 + "?t=" + Uri.EscapeDataString(signed.Sign(id1, "TEST-ADMIN-A", null, DateTimeOffset.UtcNow.AddMinutes(-1))))).Status);
        await using (var conn = await host.Factory.OpenAsync())
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "INSERT INTO orders(id,file,created_at,openid,status,order_number,source) VALUES(9101,'TEST-x',$t,'TEST-ADMIN-A','sent','TEST-DL-ORDER','wechat'); INSERT INTO order_files(id,order_id,file_id,file_name,created_at,status) VALUES(9201,9101,$f,'TEST-one.pdf',$t,'sent');";
            cmd.Parameters.AddWithValue("$t", "2026-12-21 10:00:00"); cmd.Parameters.AddWithValue("$f", id1);
            await cmd.ExecuteNonQueryAsync();
        }
        var taskOk = await SendRawAsync(host, HttpMethod.Get, "/api/download/" + id1 + "?t=" + Uri.EscapeDataString(signed.Sign(id1, "TEST-ADMIN-A", 9201)));
        Assert.Equal(HttpStatusCode.OK, taskOk.Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendRawAsync(host, HttpMethod.Get, "/api/download/" + id1 + "?t=" + Uri.EscapeDataString(signed.Sign(id1, "TEST-OTHER-USER", 9201)))).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendRawAsync(host, HttpMethod.Get, "/api/download/" + id1 + "?t=" + Uri.EscapeDataString(signed.Sign(id1, "TEST-ADMIN-A", 999999)))).Status);

        var page = await SendJsonAsync(host, HttpMethod.Get, "/api/file_page/" + id1, bearer: admin);
        Assert.True(page["success"]!.GetValue<bool>());
        Assert.Equal(0, page["page_count"]!.GetValue<int>());
        Assert.False(page["verified"]!.GetValue<bool>());
        Assert.True((await SendJsonAsync(host, HttpMethod.Post, "/api/cancel_page_analysis", new JsonObject(), bearer: admin))["success"]!.GetValue<bool>());

        // 删除：非本人(guest) 403；本人 ok；再删 404；列表只剩一条
        Assert.Equal(HttpStatusCode.Forbidden, (await SendRawAsync(host, HttpMethod.Delete, "/api/file/" + id2, bearer: guest)).Status);
        var deleted = await SendJsonAsync(host, HttpMethod.Delete, "/api/file/" + id2, bearer: admin);
        Assert.True(deleted["success"]!.GetValue<bool>());
        Assert.Equal(HttpStatusCode.NotFound, (await SendRawAsync(host, HttpMethod.Delete, "/api/file/" + id2, bearer: admin)).Status);
        var mine2 = await SendJsonAsync(host, HttpMethod.Get, "/api/my_files", bearer: admin);
        Assert.Equal(1, mine2["total"]!.GetValue<int>());

        // 审计完整性：上传/列表/删除/失败都有记录，筛选与 stats 生效；非管理员 403
        var auditUpload = await SendJsonAsync(host, HttpMethod.Get, "/api/admin/file_audit?action=upload&file_id=" + id2, bearer: admin);
        Assert.Equal(1, auditUpload["count"]!.GetValue<int>());
        var entry = auditUpload["entries"]![0]!;
        Assert.Equal("ok", entry["result"]!.GetValue<string>());
        Assert.Equal(".pdf", entry["ext"]!.GetValue<string>());
        var auditDenied = await SendJsonAsync(host, HttpMethod.Get, "/api/admin/file_audit?action=delete&result=denied", bearer: admin);
        Assert.True(auditDenied["count"]!.GetValue<int>() >= 1);
        var auditStats = await SendJsonAsync(host, HttpMethod.Get, "/api/admin/file_audit?stats=1&since=2020-01-01", bearer: admin);
        var auditDownloadOk = await SendJsonAsync(host, HttpMethod.Get, "/api/admin/file_audit?action=download&result=ok", bearer: admin);
        Assert.True(auditDownloadOk["count"]!.GetValue<int>() >= 2);
        var auditDownloadDenied = await SendJsonAsync(host, HttpMethod.Get, "/api/admin/file_audit?action=download&result=denied", bearer: admin);
        Assert.True(auditDownloadDenied["count"]!.GetValue<int>() >= 4);
        Assert.True(auditStats["stats"]!["lines"]!.GetValue<int>() >= 4);
        Assert.True(auditStats["stats"]!["by_action"]!["upload"]!.GetValue<int>() >= 1);
        Assert.True(auditStats["stats"]!["denied"]!.GetValue<int>() >= 1);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendRawAsync(host, HttpMethod.Get, "/api/admin/file_audit", bearer: guest)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await SendRawAsync(host, HttpMethod.Get, "/api/admin/file_audit?since=not-a-date", bearer: admin)).Status);
        var auditText = auditUpload.ToJsonString();
        Assert.DoesNotContain("TEST-one.pdf", auditText);
        Assert.DoesNotContain("展板文件", auditText);

        // 配额：另一台配额 1KB 的实例，第一份 700B 成功，第二份 700B 413 QUOTA_EXCEEDED
        var small = await StartAsync("h1-quota", o => o with { UserQuotaBytes = 1024 });
        await using var __ = small;
        var smallAdmin = await LoginAsync(small, "TEST-ADMIN-A");
        _ = await UploadAsync(small, smallAdmin, "TEST-q1.pdf", new byte[700]);
        var over = await SendRawAsync(small, HttpMethod.Post, "/api/upload", Multipart(new byte[700], "TEST-q2.pdf"), bearer: smallAdmin);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, over.Status);
        Assert.Equal("QUOTA_EXCEEDED", Json(over.Text)["code"]!.GetValue<string>());
        Assert.False(File.Exists(Path.Combine(small.Options.UploadDirectory, "TEST-q2.pdf")));
    }

    [Fact]
    public async Task Preview_converter_serialized_by_memory_gate_and_local_thumb_upload()
    {
        var host = await StartAsync("h2");
        await using var hostGuard = host;
        var admin = await LoginAsync(host, "TEST-ADMIN-A");
        var guest = await LoginAsync(host, "TEST-GUEST-B");
        var pdfId = await UploadAsync(host, admin, "TEST-preview.pdf", Encoding.UTF8.GetBytes("%PDF-1.4 TEST-PREVIEW"));
        var txtId = await UploadAsync(host, admin, "TEST-note.txt", Encoding.UTF8.GetBytes("hello preview"));

        // 未带凭证 401；其他普通用户 403
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendRawAsync(host, HttpMethod.Get, "/api/file_preview/" + pdfId)).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendRawAsync(host, HttpMethod.Get, "/api/file_preview/" + pdfId + "/info")).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendRawAsync(host, HttpMethod.Get, "/api/file_preview/" + pdfId, bearer: guest)).Status);

        // ?token= 媒体鉴权（<image> 用）：成功出图，第二次命中缓存不再调用转换器
        var first = await SendRawAsync(host, HttpMethod.Get, "/api/file_preview/" + pdfId + "?token=" + Uri.EscapeDataString(admin));
        Assert.Equal(HttpStatusCode.OK, first.Status);
        Assert.Equal("image/jpeg", first.Raw.Content.Headers.ContentType!.MediaType);
        Assert.Equal(new byte[] { 0xFF, 0xD8, 0xFF, 0xE0 }, first.Bytes.Take(4).ToArray());
        var callsAfterFirst = host.Converter!.Calls;
        Assert.Equal(1, callsAfterFirst);
        var second = await SendRawAsync(host, HttpMethod.Get, "/api/file_preview/" + pdfId, bearer: admin);
        Assert.Equal(HttpStatusCode.OK, second.Status);
        Assert.Equal(callsAfterFirst, host.Converter!.Calls);

        var info = await SendJsonAsync(host, HttpMethod.Get, "/api/file_preview/" + pdfId + "/info", bearer: admin);
        Assert.True(info["success"]!.GetValue<bool>());
        Assert.Equal(3, info["pages"]!.GetValue<int>());
        Assert.Equal(1, info["rendered"]!.GetValue<int>());

        // 管理端设备 admin scope 预览：txt 无转换器 → 415（JSON），不伪造图片；print-only 设备 403
        var legacy = "TEST-LEGACY-PRINTER-TOKEN";
        var noToken = await SendRawAsync(host, HttpMethod.Get, "/api/admin/file_preview/" + txtId, printerToken: legacy);
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, noToken.Status);
        var printTok = await SendJsonAsync(host, HttpMethod.Post, "/api/printer/token/create", new JsonObject { ["client_id"] = "TEST-PRINT-DEV", ["scopes"] = new JsonArray("print") }, printerToken: legacy);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendRawAsync(host, HttpMethod.Get, "/api/admin/file_preview/" + txtId, printerToken: printTok["token"]!.GetValue<string>(), clientId: "TEST-PRINT-DEV")).Status);

        // 本地工具回传云端文件缩略图 → txt 也能看到首页图（P4-D 接管）
        var badBase64 = await SendRawAsync(host, HttpMethod.Post, "/api/local/file_thumb", new StringContent(new JsonObject { ["file_id"] = txtId, ["data"] = "!!!not-base64" }.ToJsonString(), Encoding.UTF8, "application/json"), printerToken: legacy);
        Assert.Equal(HttpStatusCode.BadRequest, badBase64.Status);
        var badMagic = await SendJsonAsync(host, HttpMethod.Post, "/api/local/file_thumb", new JsonObject { ["file_id"] = txtId, ["page"] = 1, ["data"] = Convert.ToBase64String(new byte[] { 1, 2, 3, 4 }) }, printerToken: legacy);
        Assert.False(badMagic["success"]!.GetValue<bool>());
        var tooBig = await SendJsonAsync(host, HttpMethod.Post, "/api/local/file_thumb", new JsonObject { ["file_id"] = txtId, ["page"] = 1, ["data"] = Convert.ToBase64String(Jpeg(ThumbnailService.MaxBytes + 1)) }, printerToken: legacy);
        Assert.False(tooBig["success"]!.GetValue<bool>());
        Assert.Contains("过大", tooBig["message"]!.GetValue<string>());
        Assert.Equal(HttpStatusCode.NotFound, (await SendRawAsync(host, HttpMethod.Post, "/api/local/file_thumb", new StringContent(new JsonObject { ["file_id"] = "no-such-file", ["data"] = Convert.ToBase64String(Jpeg()) }.ToJsonString(), Encoding.UTF8, "application/json"), printerToken: legacy)).Status);
        var thumbUp = await SendJsonAsync(host, HttpMethod.Post, "/api/local/file_thumb", new JsonObject { ["file_id"] = txtId, ["page"] = 1, ["data"] = Convert.ToBase64String(Jpeg(64)) }, printerToken: legacy);
        Assert.True(thumbUp["success"]!.GetValue<bool>(), thumbUp.ToJsonString());
        Assert.Equal(64, thumbUp["bytes"]!.GetValue<int>());
        var txtPreview = await SendRawAsync(host, HttpMethod.Get, "/api/admin/file_preview/" + txtId, printerToken: legacy);
        Assert.Equal(HttpStatusCode.OK, txtPreview.Status);
        Assert.Equal("image/jpeg", txtPreview.Raw.Content.Headers.ContentType!.MediaType);

        // 并发 3 个预览请求：内存闸门 1 槽 + 跨进程锁 → 串行转换、最大并发 1、结束后槽位全部释放
        var pdf2 = await UploadAsync(host, admin, "TEST-preview-2.pdf", Encoding.UTF8.GetBytes("%PDF-1.4 TEST-PREVIEW-TWO"));
        var before = host.Converter!.Calls;
        var tasks = Enumerable.Range(0, 3).Select(i => SendRawAsync(host, HttpMethod.Get, $"/api/file_preview/{pdf2}?page={i + 1}", bearer: admin)).ToArray();
        var results = await Task.WhenAll(tasks);
        Assert.All(results, r => Assert.Equal(HttpStatusCode.OK, r.Status));
        Assert.Equal(1, host.Converter!.MaxActive);
        Assert.True(host.Converter!.Calls - before is >= 1 and <= 3);
        var gate = host.App.Services.GetRequiredService<Hn.Backend.Runtime.MemoryBudgetGate>();
        Assert.Equal(0, gate.Active);
        Assert.Equal(0, gate.ReservedBytes);
    }

    [Fact]
    public async Task Preview_disk_cache_fallback_reads_legacy_previews_without_sqlite_write()
    {
        var host = await StartAsync("h2-disk-preview");
        await using var guard = host;
        var admin = await LoginAsync(host, "TEST-ADMIN-A");
        var pdfId = await UploadAsync(host, admin, "TEST-disk-preview.pdf", Encoding.UTF8.GetBytes("%PDF-1.4 TEST-DISK-PREVIEW"));
        string filePath;
        await using (var conn = await host.Factory.OpenAsync(readOnly: true))
        await using (var q = conn.CreateCommand())
        {
            q.CommandText = "SELECT path FROM files WHERE id=$id";
            q.Parameters.AddWithValue("$id", pdfId);
            filePath = Convert.ToString(await q.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture) ?? "";
        }
        if (!Path.IsPathRooted(filePath)) filePath = Path.Combine(host.Options.UploadDirectory, filePath);
        var safeId = System.Text.RegularExpressions.Regex.Replace(pdfId, "[^0-9A-Za-z_-]", "");
        if (safeId.Length > 64) safeId = safeId[..64];
        var mtime = new DateTimeOffset(File.GetLastWriteTimeUtc(filePath)).ToUnixTimeSeconds()
            .ToString(System.Globalization.CultureInfo.InvariantCulture);
        var previewDir = Path.Combine(host.Options.UploadDirectory, "previews");
        Directory.CreateDirectory(previewDir);
        var diskBytes = new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0x11, 0x22, 0x33 };
        await File.WriteAllBytesAsync(Path.Combine(previewDir, $"{safeId}_{mtime}.jpg"), diskBytes);

        var callsBefore = host.Converter!.Calls;
        var preview = await SendRawAsync(host, HttpMethod.Get, "/api/file_preview/" + pdfId + "?page=1", bearer: admin);
        Assert.Equal(HttpStatusCode.OK, preview.Status);
        Assert.Equal(diskBytes, preview.Bytes);
        Assert.Equal(callsBefore, host.Converter!.Calls); // 磁盘旧缓存命中，不再跑转换器
        await using var conn2 = await host.Factory.OpenAsync(readOnly: true);
        await using var count = conn2.CreateCommand();
        count.CommandText = "SELECT COUNT(*) FROM file_previews WHERE file_id=$id";
        count.Parameters.AddWithValue("$id", pdfId);
        Assert.Equal(0L, Convert.ToInt64(await count.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public async Task Local_order_thumbnail_key_is_order_number_and_normalized_file_name()
    {
        var host = await StartAsync("h3");
        await using var hostGuard = host;
        var admin = await LoginAsync(host, "TEST-ADMIN-A");
        var legacy = "TEST-LEGACY-PRINTER-TOKEN";
        await using (var conn = await host.Factory.OpenAsync())
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "INSERT INTO orders(id,file,created_at,openid,status,order_number,source) VALUES(9001,'TEST-order.pdf',$t,$o,'sent','TEST-ORDER-P4D-01','local')";
            cmd.Parameters.AddWithValue("$t", "2026-12-21 10:00:00"); cmd.Parameters.AddWithValue("$o", "TEST-ADMIN-A");
            await cmd.ExecuteNonQueryAsync();
        }
        // 设备权限：不带 token 403；print-only 不能上传缩略图（admin scope 必需）
        Assert.Equal(HttpStatusCode.Forbidden, (await SendRawAsync(host, HttpMethod.Post, "/api/local/order_thumb", new StringContent("{}", Encoding.UTF8, "application/json"))).Status);
        var printTok = await SendJsonAsync(host, HttpMethod.Post, "/api/printer/token/create", new JsonObject { ["client_id"] = "TEST-PRINT-DEV2", ["scopes"] = new JsonArray("print") }, printerToken: legacy);
        var denied = await SendRawAsync(host, HttpMethod.Post, "/api/local/order_thumb", new StringContent(new JsonObject { ["order_number"] = "TEST-ORDER-P4D-01", ["name"] = "TEST-Report.PDF", ["data"] = Convert.ToBase64String(Jpeg()) }.ToJsonString(), Encoding.UTF8, "application/json"), printerToken: printTok["token"]!.GetValue<string>(), clientId: "TEST-PRINT-DEV2");
        Assert.Equal(HttpStatusCode.Forbidden, denied.Status);

        var jpeg = Jpeg(48);
        var up1 = await SendJsonAsync(host, HttpMethod.Post, "/api/local/order_thumb", new JsonObject { ["order_number"] = "TEST-ORDER-P4D-01", ["name"] = "TEST-Report.PDF", ["page"] = 1, ["data"] = Convert.ToBase64String(jpeg) }, printerToken: legacy);
        Assert.True(up1["success"]!.GetValue<bool>(), up1.ToJsonString());
        Assert.Equal("jpeg", up1["fmt"]!.GetValue<string>());
        Assert.Equal(1, up1["pages"]!.GetValue<int>());
        var up2 = await SendJsonAsync(host, HttpMethod.Post, "/api/local/order_thumb", new JsonObject { ["order_number"] = "TEST-ORDER-P4D-01", ["name"] = "  test-report.pdf  ", ["page"] = 2, ["data"] = Convert.ToBase64String(Jpeg(50)) }, printerToken: legacy);
        Assert.Equal(2, up2["pages"]!.GetValue<int>());
        // 幂等覆盖第 1 页不增加页数
        _ = await SendJsonAsync(host, HttpMethod.Post, "/api/local/order_thumb", new JsonObject { ["order_number"] = "TEST-ORDER-P4D-01", ["name"] = "TEST-Report.PDF", ["page"] = 1, ["data"] = Convert.ToBase64String(Jpeg(60)) }, printerToken: legacy);

        // 键 = (order_number, md5(name.strip().lower())[:16])：大小写/空白归一后命中同一份
        var info = await SendJsonAsync(host, HttpMethod.Get, "/api/local_order_thumb/info?order_number=TEST-ORDER-P4D-01&name=" + Uri.EscapeDataString("  test-report.pdf "), bearer: admin);
        Assert.True(info["success"]!.GetValue<bool>(), info.ToJsonString());
        Assert.Equal(2, info["pages"]!.GetValue<int>());
        var hit = await SendRawAsync(host, HttpMethod.Get, "/api/local_order_thumb?order_number=TEST-ORDER-P4D-01&name=" + Uri.EscapeDataString("TEST-REPORT.pdf") + "&page=1", bearer: admin);
        Assert.Equal(HttpStatusCode.OK, hit.Status);
        Assert.Equal(60, hit.Bytes.Length);
        Assert.Equal("1", hit.Raw.Headers.GetValues("X-Preview-Page").First());
        Assert.Equal("2", hit.Raw.Headers.GetValues("X-Preview-Pages").First());
        // 换成别的文件名（硬规矩 16 换键）必然 404，不能串到同订单其它文件
        var miss = await SendRawAsync(host, HttpMethod.Get, "/api/local_order_thumb?order_number=TEST-ORDER-P4D-01&name=" + Uri.EscapeDataString("TEST-Other.PDF") + "&page=1", bearer: admin);
        Assert.Equal(HttpStatusCode.NotFound, miss.Status);
        // 未登录 401；非本人普通账号 403；订单不存在上传 404
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendRawAsync(host, HttpMethod.Get, "/api/local_order_thumb/info?order_number=TEST-ORDER-P4D-01&name=x")).Status);
        var guest = await LoginAsync(host, "TEST-GUEST-C");
        Assert.Equal(HttpStatusCode.Forbidden, (await SendRawAsync(host, HttpMethod.Get, "/api/local_order_thumb/info?order_number=TEST-ORDER-P4D-01&name=x", bearer: guest)).Status);
        var noOrder = await SendJsonAsync(host, HttpMethod.Post, "/api/local/order_thumb", new JsonObject { ["order_number"] = "TEST-NO-ORDER", ["name"] = "a.pdf", ["data"] = Convert.ToBase64String(Jpeg()) }, printerToken: legacy);
        Assert.Equal(HttpStatusCode.NotFound, (await SendRawAsync(host, HttpMethod.Post, "/api/local/order_thumb", new StringContent(new JsonObject { ["order_number"] = "TEST-NO-ORDER", ["name"] = "a.pdf", ["data"] = Convert.ToBase64String(Jpeg()) }.ToJsonString(), Encoding.UTF8, "application/json"), printerToken: legacy)).Status);
        Assert.False(noOrder["success"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Download_grant_fetch_redirect_expiry_revoke_and_hit_limits()
    {
        var converter = new FakePreviewConverter();
        var host = await StartAsync("h4", o => o with
        {
            DownloadCosReady = true, DownloadChannelEnabled = true, DownloadDailyQuota = 100, DownloadTokenTtlSeconds = 120,
            DownloadTokenMaxHits = 2, DownloadBaseUrl = "https://cloud.example.test", DownloadGithubUrl = "https://github.example.test/TEST/releases",
        }, converter, new FakeSigner());
        await using var hostGuard = host;
        await using (var conn = await host.Factory.OpenAsync())
        {
            foreach (var (code, status, expires, maxUses, used, maxDev) in new[]
            {
                ("ACTVCD23", "active", "2099-01-01 00:00:00", 5, 0, 2), ("REVOCD23", "revoked", "2099-01-01 00:00:00", 5, 0, 0),
                ("EXPDCD23", "active", "2020-01-01 00:00:00", 5, 0, 0), ("USEDCD23", "active", "2099-01-01 00:00:00", 1, 1, 0),
                ("DEV1CD23", "active", "2099-01-01 00:00:00", 5, 0, 1),
            })
            {
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = "INSERT INTO download_codes(code, family, created_at, expires_at, status, max_uses, used_count, max_devices) VALUES($c,'temp',$t,$e,$s,$m,$u,$d)";
                cmd.Parameters.AddWithValue("$c", code); cmd.Parameters.AddWithValue("$t", "2026-12-21 00:00:00"); cmd.Parameters.AddWithValue("$e", expires);
                cmd.Parameters.AddWithValue("$s", status); cmd.Parameters.AddWithValue("$m", maxUses); cmd.Parameters.AddWithValue("$u", used); cmd.Parameters.AddWithValue("$d", maxDev);
                await cmd.ExecuteNonQueryAsync();
            }
        }
        // 参数校验
        Assert.Equal("invalid_code", (await SendJsonAsync(host, HttpMethod.Post, "/api/dl/grant", new JsonObject { ["code"] = "SHORT", ["version"] = "5.0.0", ["hwid"] = "TEST-HW" }))["code"]!.GetValue<string>());
        Assert.Equal("bad_version", (await SendJsonAsync(host, HttpMethod.Post, "/api/dl/grant", new JsonObject { ["code"] = "ACTVCD23", ["version"] = "not-version", ["hwid"] = "TEST-HW" }))["code"]!.GetValue<string>());
        Assert.Equal("code_revoked", (await SendJsonAsync(host, HttpMethod.Post, "/api/dl/grant", new JsonObject { ["code"] = "REVOCD23", ["version"] = "5.0.0", ["hwid"] = "TEST-HW" }))["code"]!.GetValue<string>());
        Assert.Equal("code_expired", (await SendJsonAsync(host, HttpMethod.Post, "/api/dl/grant", new JsonObject { ["code"] = "EXPDCD23", ["version"] = "5.0.0", ["hwid"] = "TEST-HW" }))["code"]!.GetValue<string>());
        Assert.Equal("code_exhausted", (await SendJsonAsync(host, HttpMethod.Post, "/api/dl/grant", new JsonObject { ["code"] = "USEDCD23", ["version"] = "5.0.0", ["hwid"] = "TEST-HW" }))["code"]!.GetValue<string>());
        Assert.Equal("device_required", (await SendJsonAsync(host, HttpMethod.Post, "/api/dl/grant", new JsonObject { ["code"] = "ACTVCD23", ["version"] = "5.0.0" }))["code"]!.GetValue<string>());
        // 设备上限 1：同一 hwid 可多次申请；换第二台设备被拒 device_limit
        var gDevice = await SendJsonAsync(host, HttpMethod.Post, "/api/dl/grant", new JsonObject { ["code"] = "DEV1CD23", ["version"] = "5.0.0", ["hwid"] = "TEST-HW-1" });
        Assert.True(gDevice["success"]!.GetValue<bool>());
        Assert.Equal("device_limit", (await SendJsonAsync(host, HttpMethod.Post, "/api/dl/grant", new JsonObject { ["code"] = "DEV1CD23", ["version"] = "5.0.0", ["hwid"] = "TEST-HW-2" }))["code"]!.GetValue<string>());

        var grant = await SendJsonAsync(host, HttpMethod.Post, "/api/dl/grant", new JsonObject { ["code"] = "actv-cd23", ["version"] = "5.0.0", ["hwid"] = "TEST-HW" });
        Assert.True(grant["success"]!.GetValue<bool>(), grant.ToJsonString());
        Assert.Equal(120, grant["expires_in"]!.GetValue<int>());
        Assert.Equal("https://github.example.test/TEST/releases", grant["github_url"]!.GetValue<string>());
        var url = grant["url"]!.GetValue<string>();
        Assert.StartsWith("https://cloud.example.test/dl/", url);
        var token = url["https://cloud.example.test/dl/".Length..];

        // 302 → 预签名直链；Cache-Control: no-store；每次命中计数
        var redirect = await SendRawAsync(host, HttpMethod.Get, "/dl/" + token, allowRedirect: false);
        Assert.Equal(HttpStatusCode.Redirect, redirect.Status);
        Assert.StartsWith("https://cos.example.test/TEST-OBJECT/5.0.0?sig=TEST-SIGNATURE", redirect.Raw.Headers.Location!.ToString());
        Assert.Contains("no-store", redirect.Raw.Headers.CacheControl!.ToString());
        var second = await SendRawAsync(host, HttpMethod.Get, "/dl/" + token, allowRedirect: false);
        Assert.Equal(HttpStatusCode.Redirect, second.Status);
        var third = await SendRawAsync(host, HttpMethod.Get, "/dl/" + token, allowRedirect: false);
        Assert.Equal((HttpStatusCode)429, third.Status);
        Assert.Contains("使用次数过多", third.Text);

        // 过期令牌 → 410；不存在 → 404；令牌只存哈希不落明文
        var expiredGrant = await SendJsonAsync(host, HttpMethod.Post, "/api/dl/grant", new JsonObject { ["code"] = "ACTVCD23", ["version"] = "5.0.0", ["hwid"] = "TEST-HW" });
        var expiredToken = expiredGrant["url"]!.GetValue<string>()["https://cloud.example.test/dl/".Length..];
        await using (var conn = await host.Factory.OpenAsync())
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "UPDATE download_grants SET expires_at='2020-01-01 00:00:00' WHERE token_hash=$h";
            cmd.Parameters.AddWithValue("$h", DownloadTokenService.HashToken(expiredToken));
            Assert.Equal(1, await cmd.ExecuteNonQueryAsync());
            await using var check = conn.CreateCommand();
            check.CommandText = "SELECT COUNT(*) FROM download_grants WHERE token_hash=$h AND token_hash<>$plain";
            check.Parameters.AddWithValue("$h", DownloadTokenService.HashToken(expiredToken)); check.Parameters.AddWithValue("$plain", expiredToken);
            Assert.Equal(1, Convert.ToInt32(await check.ExecuteScalarAsync()));
        }
        var gone = await SendRawAsync(host, HttpMethod.Get, "/dl/" + expiredToken, allowRedirect: false);
        Assert.Equal(HttpStatusCode.Gone, gone.Status);
        Assert.Equal(HttpStatusCode.NotFound, (await SendRawAsync(host, HttpMethod.Get, "/dl/TEST-NO-SUCH-TOKEN", allowRedirect: false)).Status);

        // 通道关闭 / COS 未配置
        var offHost = await StartAsync("h4-off", o => o with { DownloadCosReady = true, DownloadChannelEnabled = false }, converter, new FakeSigner());
        await using var __ = offHost;
        Assert.Equal(HttpStatusCode.Forbidden, (await SendRawAsync(offHost, HttpMethod.Post, "/api/dl/grant", new StringContent(new JsonObject { ["code"] = "ACTVCD23", ["version"] = "5.0.0" }.ToJsonString(), Encoding.UTF8, "application/json"))).Status);
        var noCos = await StartAsync("h4-nocos", o => o with { DownloadCosReady = false }, converter, null);
        await using var ___ = noCos;
        var noCosBody = await SendJsonAsync(noCos, HttpMethod.Post, "/api/dl/grant", new JsonObject { ["code"] = "ACTVCD23", ["version"] = "5.0.0" });
        Assert.Equal("cos_not_configured", noCosBody["code"]!.GetValue<string>());
    }

    private static byte[] FakeSfnt(string family, string fullName, string psName)
    {
        // 只含 name 表的合法 SFNT 头（magic 00 01 00 00 + 1 table record + name 表：平台 3 Unicode/UTF-16BE）
        var names = new List<(int Id, string Text)> { (1, family), (4, fullName), (6, psName) };
        var records = new MemoryStream(); var strings = new MemoryStream();
        foreach (var (id, text) in names)
        {
            var bytes = Encoding.BigEndianUnicode.GetBytes(text);
            var rec = new byte[12];
            rec[0] = 0; rec[1] = 3; rec[2] = 0; rec[3] = 1; rec[4] = 0x04; rec[5] = 0x09;
            rec[6] = 0; rec[7] = (byte)id; rec[8] = (byte)(bytes.Length >> 8); rec[9] = (byte)bytes.Length;
            var off = strings.Position; rec[10] = (byte)(off >> 8); rec[11] = (byte)off;
            records.Write(rec); strings.Write(bytes);
        }
        var nameTable = new MemoryStream();
        var header = new byte[6]; header[2] = (byte)(names.Count >> 8); header[3] = (byte)names.Count; header[4] = 0; header[5] = 42;
        nameTable.Write(header); nameTable.Write(records.ToArray()); nameTable.Write(strings.ToArray());
        var nameBytes = nameTable.ToArray();
        var tableOffset = 12 + 16;
        var font = new byte[tableOffset + nameBytes.Length];
        font[0] = 0; font[1] = 1; font[2] = 0; font[3] = 0; font[4] = 0; font[5] = 1;
        Array.Copy("name"u8.ToArray(), 0, font, 12, 4);
        font[12 + 8] = (byte)(tableOffset >> 24); font[12 + 9] = (byte)(tableOffset >> 16); font[12 + 10] = (byte)(tableOffset >> 8); font[12 + 11] = (byte)tableOffset;
        font[12 + 12] = (byte)(nameBytes.Length >> 24); font[12 + 13] = (byte)(nameBytes.Length >> 16); font[12 + 14] = (byte)(nameBytes.Length >> 8); font[12 + 15] = (byte)nameBytes.Length;
        Array.Copy(nameBytes, 0, font, tableOffset, nameBytes.Length);
        return font;
    }

    [Fact]
    public async Task Fonts_catalog_wants_holds_upload_dedup_download_admin_and_stats()
    {
        var host = await StartAsync("h5");
        await using var hostGuard = host;
        var legacy = "TEST-LEGACY-PRINTER-TOKEN";
        var dev = await SendJsonAsync(host, HttpMethod.Post, "/api/printer/token/create", new JsonObject { ["client_id"] = "TEST-FONT-DEV", ["scopes"] = new JsonArray("print") }, printerToken: legacy);
        var devToken = dev["token"]!.GetValue<string>();
        var printDev = await SendJsonAsync(host, HttpMethod.Post, "/api/printer/token/create", new JsonObject { ["client_id"] = "TEST-PRINT-ONLY", ["scopes"] = new JsonArray("print") }, printerToken: legacy);
        var printToken = printDev["token"]!.GetValue<string>();

        // 未授权 403
        Assert.Equal(HttpStatusCode.Forbidden, (await SendRawAsync(host, HttpMethod.Get, "/api/fonts/catalog")).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendRawAsync(host, HttpMethod.Get, "/api/fonts/admin/list", printerToken: printToken, clientId: "TEST-PRINT-ONLY")).Status);

        // 设备上报缺字体：幂等去重，第二次不新增 newly；非法 key 静默跳过；超过 200 截断
        var want1 = await SendJsonAsync(host, HttpMethod.Post, "/api/fonts/wants", new JsonObject
        {
            ["items"] = new JsonArray(new JsonObject { ["key"] = "missing-key", ["raw"] = "缺失字体" }, new JsonObject { ["key"] = "bad key!", ["raw"] = "x" }),
        }, printerToken: devToken, clientId: "TEST-FONT-DEV");
        Assert.True(want1["success"]!.GetValue<bool>());
        Assert.Equal(1, want1["accepted"]!.GetValue<int>());
        Assert.Single(want1["newly"]!.AsArray());
        Assert.Equal("wanted", want1["status"]!["missing-key"]!.GetValue<string>());
        var want2 = await SendJsonAsync(host, HttpMethod.Post, "/api/fonts/wants", new JsonObject { ["items"] = new JsonArray(new JsonObject { ["key"] = "missing-key", ["raw"] = "缺失字体2" }) }, printerToken: devToken, clientId: "TEST-FONT-DEV");
        Assert.Empty(want2["newly"]!.AsArray());
        var bigItems = new JsonArray();
        for (var i = 0; i < 205; i++) bigItems.Add(new JsonObject { ["key"] = "bulk-key-" + i });
        var bigWant = await SendJsonAsync(host, HttpMethod.Post, "/api/fonts/wants", new JsonObject { ["items"] = bigItems }, printerToken: devToken, clientId: "TEST-FONT-DEV");
        Assert.Equal(5, bigWant["truncated"]!.GetValue<int>());
        Assert.Equal(200, bigWant["accepted"]!.GetValue<int>());

        // holds：缺设备标识失败（legacy 无 client_id）；带设备成功登记但**不改** wants.status
        var holdsNoDev = await SendJsonAsync(host, HttpMethod.Post, "/api/fonts/holds", new JsonObject { ["font_ids"] = new JsonArray() }, printerToken: legacy);
        Assert.False(holdsNoDev["success"]!.GetValue<bool>());
        var holds = await SendJsonAsync(host, HttpMethod.Post, "/api/fonts/holds", new JsonObject { ["font_ids"] = new JsonArray("f_whatever", "bad id!") }, printerToken: devToken, clientId: "TEST-FONT-DEV");
        Assert.True(holds["success"]!.GetValue<bool>());
        Assert.Equal(1, holds["recorded"]!.GetValue<int>());

        // 字体上传校验失败统一 200 success=false
        var font = FakeSfnt("TEST Sans", "TEST Sans Regular", "TESTSans-Regular");
        var sha = Convert.ToHexString(SHA256.HashData(font)).ToLowerInvariant();
        async Task<JsonObject> UploadFont(byte[] bytes, string fileName, params (string, string)[] fields) => Json((await SendRawAsync(host, HttpMethod.Post, "/api/fonts/upload", Multipart(bytes, fileName, fields), printerToken: legacy)).Text);
        var wrongExtUpload = await UploadFont(font, "TEST-font.exe");
        Assert.False(wrongExtUpload["success"]!.GetValue<bool>());
        Assert.Contains("不支持的字体格式", wrongExtUpload["message"]!.GetValue<string>());
        Assert.Contains("magic", (await UploadFont(Encoding.UTF8.GetBytes("not a font"), "TEST-font.ttf"))["message"]!.GetValue<string>());
        Assert.Contains("sha256", (await UploadFont(font, "TEST-font.ttf", ("sha256", new string('0', 64))))["message"]!.GetValue<string>());
        var badAliases1 = await UploadFont(font, "TEST-font.ttf", ("aliases", "not-json"));
        Assert.Contains("aliases", badAliases1["message"]!.GetValue<string>());
        var badAliases2 = await UploadFont(font, "TEST-font.ttf", ("aliases", "[\"UPPER BAD!\"]"));
        Assert.Contains("aliases", badAliases2["message"]!.GetValue<string>());
        var tooManyAliases = new JsonArray(); for (var i = 0; i < 9; i++) tooManyAliases.Add("alias-" + i);
        var badAliases3 = await UploadFont(font, "TEST-font.ttf", ("aliases", tooManyAliases.ToJsonString()));
        Assert.Contains("最多 8 个", badAliases3["message"]!.GetValue<string>());
        Assert.False((await UploadFont(Array.Empty<byte>(), "TEST-font.ttf"))["success"]!.GetValue<bool>());

        var uploaded = await UploadFont(font, "TEST-font.ttf", ("sha256", sha), ("aliases", "[\"alias-a\"]"), ("want_keys", "[\"missing-key\"]"));
        Assert.True(uploaded["success"]!.GetValue<bool>(), uploaded.ToJsonString());
        var fontId = uploaded["id"]!.GetValue<string>();
        Assert.StartsWith("f_", fontId);
        Assert.False(uploaded["dedup"]!.GetValue<bool>());
        Assert.Contains("missing-key", uploaded["linked"]!.AsArray().Select(x => x!.GetValue<string>()));
        // 重传同内容：安全去重（不写新文件/不新增行），sha 参数仍必须匹配
        var dup = await UploadFont(font, "TEST-font-again.ttf", ("sha256", sha));
        Assert.True(dup["success"]!.GetValue<bool>());
        Assert.True(dup["dedup"]!.GetValue<bool>());
        Assert.Equal(fontId, dup["id"]!.GetValue<string>());
        Assert.True(File.Exists(Path.Combine(host.Options.FontDirectory, fontId + ".ttf")));

        // 目录 + ETag/304
        var catRes = await SendRawAsync(host, HttpMethod.Get, "/api/fonts/catalog", printerToken: devToken, clientId: "TEST-FONT-DEV");
        Assert.Equal(HttpStatusCode.OK, catRes.Status);
        var cat = Json(catRes.Text);
        Assert.True(cat["success"]!.GetValue<bool>());
        var etag = cat["etag"]!.GetValue<string>();
        var item = cat["fonts"]!.AsArray().Single(f => f!["id"]!.GetValue<string>() == fontId)!;
        Assert.Equal("TEST Sans", item["family"]!.GetValue<string>());
        Assert.Equal("TEST Sans Regular", item["full_name"]!.GetValue<string>());
        Assert.Equal(sha, item["sha256"]!.GetValue<string>());
        Assert.Equal("alias-a", item["aliases"]![0]!.GetValue<string>());
        Assert.True(cat["counts"]!["wants_open"]!.GetValue<int>() >= 1);
        var notModified = await SendRawAsync(host, HttpMethod.Get, "/api/fonts/catalog", printerToken: devToken, clientId: "TEST-FONT-DEV");
        // 手动带 If-None-Match
        using (var req = new HttpRequestMessage(HttpMethod.Get, "/api/fonts/catalog"))
        {
            req.Headers.TryAddWithoutValidation("X-Printer-Token", devToken); req.Headers.TryAddWithoutValidation("X-Client-Id", "TEST-FONT-DEV");
            req.Headers.TryAddWithoutValidation("If-None-Match", etag);
            var resp = await host.Http.SendAsync(req);
            Assert.Equal(HttpStatusCode.NotModified, resp.StatusCode);
            Assert.Empty(await resp.Content.ReadAsByteArrayAsync());
        }
        _ = notModified;

        // 下载二进制 + 计数入库 + 非法 id 404
        var dl = await SendRawAsync(host, HttpMethod.Get, "/api/fonts/" + fontId + "/file", printerToken: devToken, clientId: "TEST-FONT-DEV");
        Assert.Equal(HttpStatusCode.OK, dl.Status);
        Assert.Equal(font, dl.Bytes);
        Assert.Equal(sha, dl.Raw.Headers.GetValues("X-Font-Sha256").First());
        Assert.Equal(HttpStatusCode.NotFound, (await SendRawAsync(host, HttpMethod.Get, "/api/fonts/f_no_such/file", printerToken: devToken, clientId: "TEST-FONT-DEV")).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await SendRawAsync(host, HttpMethod.Get, "/api/fonts/bad!id/file", printerToken: devToken, clientId: "TEST-FONT-DEV")).Status);

        // 公开清单：无 token 可读，不含 sha256/source_client_id/wants
        var pubRes = await SendRawAsync(host, HttpMethod.Get, "/api/fonts/public");
        Assert.Equal(HttpStatusCode.OK, pubRes.Status);
        Assert.True(pubRes.Text.Length > 0, $"status={pubRes.Status} len={pubRes.Bytes.Length} respHeaders=[{pubRes.Raw.Headers}] contentHeaders=[{pubRes.Raw.Content.Headers}] logs={string.Join(" || ", host.Logs.Where(l => !l.Contains("Now listening") && !l.Contains("Application")).TakeLast(6))}");
        var pub = Json(pubRes.Text);
        Assert.True(pub["success"]!.GetValue<bool>());
        Assert.Equal(1, pub["counts"]!["fonts"]!.GetValue<int>());
        Assert.True(pub["counts"]!["downloads"]!.GetValue<int>() >= 1);
        Assert.Null(pub["fonts"]![0]!["sha256"]);
        Assert.Null(pub["fonts"]![0]!["source_client_id"]);
        Assert.Null(pub["wants"]);

        // 管理端 list / update / bind / stats / delete
        var list = await SendJsonAsync(host, HttpMethod.Get, "/api/fonts/admin/list", printerToken: legacy);
        Assert.True(list["success"]!.GetValue<bool>());
        Assert.Equal(1, list["counts"]!["fonts"]!.GetValue<int>());
        Assert.True(list["wants"]!.AsArray().Count >= 2);
        var upd = await SendJsonAsync(host, HttpMethod.Post, "/api/fonts/admin/update", new JsonObject { ["id"] = fontId, ["status"] = "subset", ["license"] = "ofl", ["aliases"] = new JsonArray("alias-b"), ["family"] = "ignored" }, printerToken: legacy);
        Assert.True(upd["success"]!.GetValue<bool>(), upd.ToJsonString());
        Assert.Equal("subset", upd["font"]!["status"]!.GetValue<string>());
        Assert.Equal("ofl", upd["font"]!["license"]!.GetValue<string>());
        Assert.Equal("alias-b", upd["font"]!["aliases"]![0]!.GetValue<string>());
        Assert.False((await SendJsonAsync(host, HttpMethod.Post, "/api/fonts/admin/update", new JsonObject { ["id"] = fontId, ["status"] = "bogus" }, printerToken: legacy))["success"]!.GetValue<bool>());
        Assert.False((await SendJsonAsync(host, HttpMethod.Post, "/api/fonts/admin/update", new JsonObject { ["id"] = "f_missing", ["status"] = "ok" }, printerToken: legacy))["success"]!.GetValue<bool>());
        Assert.False((await SendJsonAsync(host, HttpMethod.Post, "/api/fonts/admin/update", new JsonObject { ["id"] = fontId }, printerToken: legacy))["success"]!.GetValue<bool>());

        var bind = await SendJsonAsync(host, HttpMethod.Post, "/api/fonts/admin/bind", new JsonObject { ["key"] = "another-key", ["font_id"] = fontId }, printerToken: legacy);
        Assert.True(bind["success"]!.GetValue<bool>(), bind.ToJsonString());
        Assert.Contains("another-key", bind["aliases"]!.AsArray().Select(x => x!.GetValue<string>()));
        Assert.True(bind["wants_updated"]!.GetValue<int>() >= 0);

        var stats = await SendJsonAsync(host, HttpMethod.Get, "/api/fonts/admin/stats?days=7", printerToken: legacy);
        Assert.True(stats["success"]!.GetValue<bool>(), stats.ToJsonString());
        Assert.Equal(7, stats["days"]!.GetValue<int>());
        Assert.Equal(7, stats["downloads"]!["by_day"]!.AsArray().Count);
        Assert.True(stats["downloads"]!["total"]!.GetValue<int>() >= 1);
        Assert.Equal(1, stats["library"]!["fonts"]!.GetValue<int>());
        Assert.True(stats["library"]!["downloads"]!.GetValue<int>() >= 1);

        var del = await SendJsonAsync(host, HttpMethod.Post, "/api/fonts/admin/delete", new JsonObject { ["id"] = fontId }, printerToken: legacy);
        Assert.True(del["success"]!.GetValue<bool>());
        Assert.True(del["deleted"]!.GetValue<bool>());
        Assert.True(del["wants_reopened"]!.GetValue<int>() >= 1);
        Assert.False(File.Exists(Path.Combine(host.Options.FontDirectory, fontId + ".ttf")));
        Assert.False((await SendJsonAsync(host, HttpMethod.Post, "/api/fonts/admin/delete", new JsonObject { ["id"] = fontId }, printerToken: legacy))["success"]!.GetValue<bool>());
        var pub2 = await SendJsonAsync(host, HttpMethod.Get, "/api/fonts/public");
        Assert.Empty(pub2["fonts"]!.AsArray());
        // 删除后该字体相关需求退回 wanted
        var list2 = await SendJsonAsync(host, HttpMethod.Get, "/api/fonts/admin/list", printerToken: legacy);
        var reopened = list2["wants"]!.AsArray().FirstOrDefault(w => w!["key"]!.GetValue<string>() == "missing-key");
        Assert.NotNull(reopened);
        Assert.Equal("wanted", reopened!["status"]!.GetValue<string>());
    }
}
