using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Hn.Backend.Auth;
using Hn.Backend.Data;
using Hn.Backend.Downloads;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Hn.Backend.Tests;

/// <summary>P4-G1：腾讯云 COS V5 只读预签名器（跨语言向量 + DI 自动替换/缺失回退 + /api/dl/grant → /dl/&lt;token&gt; 302 全链路）。</summary>
public class BackendP4GCosTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "hn-backend-cos-" + Guid.NewGuid().ToString("N"));
    public BackendP4GCosTests() => Directory.CreateDirectory(_root);
    public void Dispose() { try { Directory.Delete(_root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }

    private sealed class LoggerProvider : ILoggerProvider
    {
        public readonly ConcurrentQueue<string> Lines = new();
        public ILogger CreateLogger(string categoryName) => new Capture(categoryName, Lines);
        public void Dispose() { }
        private sealed class Capture(string category, ConcurrentQueue<string> lines) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel level) => true;
            public void Log<TState>(LogLevel level, EventId id, TState state, Exception? ex, Func<TState, Exception?, string> formatter)
                => lines.Enqueue(category + "|" + level + "|" + formatter(state, ex));
        }
    }

    private sealed class Host : IAsyncDisposable
    {
        public required WebApplication App { get; init; }
        public required HttpClient Http { get; init; }
        public required HttpClient NoRedirect { get; init; }
        public required SqliteConnectionFactory Factory { get; init; }
        public required IEnumerable<string> Logs { get; init; }
        public async ValueTask DisposeAsync() { Http.Dispose(); NoRedirect.Dispose(); try { await App.StopAsync(); } catch (ObjectDisposedException) { } await App.DisposeAsync(); }
    }

    private async Task<Host> StartAsync(string sub, BackendOptions configure)
    {
        var root = Path.Combine(_root, sub); Directory.CreateDirectory(root);
        var options = configure with
        {
            DatabasePath = Path.Combine(root, "backend.db"), ConversionLockDirectory = Path.Combine(root, "locks"),
            PricingPath = Path.Combine(root, "pricing.json"), RetentionConfigPath = Path.Combine(root, "retention_config.json"),
            AvatarDirectory = Path.Combine(root, "avatars"), UploadDirectory = Path.Combine(root, "uploads"), FontDirectory = Path.Combine(root, "fonts"),
            PublicBaseUrl = "https://cloud.example.test", LoginTokenSecret = "TEST-LOGIN-SECRET-NOT-REAL-0123456789",
            SuperAdminOpenId = "TEST-SUPER-OPENID", AdminOpenIds = new[] { "TEST-ADMIN-A" }, LegacyPrinterToken = "TEST-LEGACY-PRINTER-TOKEN",
            WeChatAppId = "TEST-WX-APPID", WeChatAppSecret = "TEST-WX-SECRET-NOT-REAL", SchedulerEnabled = false,
        };
        var logs = new LoggerProvider();
        var app = BackendApplication.Create(new[] { "--urls", "http://127.0.0.1:0" }, options, loggerProviders: new[] { logs });
        await app.StartAsync();
        var addr = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First());
        return new Host
        {
            App = app, Http = new HttpClient { BaseAddress = addr, Timeout = TimeSpan.FromSeconds(20) },
            NoRedirect = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = addr, Timeout = TimeSpan.FromSeconds(20) },
            Factory = app.Services.GetRequiredService<SqliteConnectionFactory>(), Logs = logs.Lines,
        };
    }

    private static async Task<(HttpStatusCode Status, JsonObject Body)> PostJsonAsync(Host host, string path, JsonObject body)
    {
        using var res = await host.Http.PostAsync(path, new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"));
        var text = await res.Content.ReadAsStringAsync();
        return (res.StatusCode, JsonNode.Parse(text) as JsonObject ?? new JsonObject());
    }

    [Fact]
    public void Cos_v5_signature_matches_python_update_cos_reference_vectors()
    {
        // 向量由 Python mobile_apps/printer-backend/update_cos.py presign_get_url(now=...) 生成（只读对照，不改源文件）。
        var vectors = new (string Sid, string Skey, string Bucket, string Region, string Key, int Ttl, DateTimeOffset Now, string Expected)[]
        {
            ("TEST-COS-SECRET-ID-A", "TEST-COS-SECRET-KEY-A", "test-bucket-1250000000", "ap-guangzhou", "h_n-printer_setup_5.0.0.exe", 180, DateTimeOffset.FromUnixTimeSeconds(1700000000),
             "https://test-bucket-1250000000.cos.ap-guangzhou.myqcloud.com/h_n-printer_setup_5.0.0.exe?q-sign-algorithm=sha1&q-ak=TEST-COS-SECRET-ID-A&q-sign-time=1700000000%3B1700000180&q-key-time=1700000000%3B1700000180&q-header-list=host&q-url-param-list=&q-signature=09536556ea6d9b580f56dd0063d7cdee35d94486"),
            ("TEST-COS-SECRET-ID-B", "TEST-COS-SECRET-KEY-B", "test-bucket-1250000000", "ap-shanghai", "updates/v1.2.3/安装 包+test.exe", 900, DateTimeOffset.FromUnixTimeMilliseconds(1767225600900),
             "https://test-bucket-1250000000.cos.ap-shanghai.myqcloud.com/updates/v1.2.3/%E5%AE%89%E8%A3%85%20%E5%8C%85%2Btest.exe?q-sign-algorithm=sha1&q-ak=TEST-COS-SECRET-ID-B&q-sign-time=1767225600%3B1767226500&q-key-time=1767225600%3B1767226500&q-header-list=host&q-url-param-list=&q-signature=4d7361e140e31e56763b972b9b380043311c07e8"),
            ("TEST-COS-SECRET-ID-C", "TEST-COS-SECRET-KEY-C", "test-bucket-1250000000", "ap-beijing", "中文 目录/a+b~c_d.e.exe", 1200, DateTimeOffset.UnixEpoch.AddSeconds(1767225600),
             "https://test-bucket-1250000000.cos.ap-beijing.myqcloud.com/%E4%B8%AD%E6%96%87%20%E7%9B%AE%E5%BD%95/a%2Bb~c_d.e.exe?q-sign-algorithm=sha1&q-ak=TEST-COS-SECRET-ID-C&q-sign-time=1767225600%3B1767226500&q-key-time=1767225600%3B1767226500&q-header-list=host&q-url-param-list=&q-signature=990f898ccf4f2298321086a78350e945c6ea7e0b"),
        };
        foreach (var v in vectors)
            Assert.Equal(v.Expected, TencentCosDownloadUrlSigner.BuildSignedUrl(v.Sid, v.Skey, v.Bucket, v.Region, v.Key, v.Ttl, v.Now));
        // TTL 夹到 900；对象路径首部斜杠归一；非法输入明确失败（不生成坏链接）。
        Assert.Throws<ArgumentOutOfRangeException>(() => TencentCosDownloadUrlSigner.BuildSignedUrl("TEST-ID", "TEST-KEY", "test-bucket-1", "ap-guangzhou", "a.exe", 0, DateTimeOffset.UnixEpoch));
        Assert.Throws<ArgumentException>(() => TencentCosDownloadUrlSigner.ObjectUri("  /  "));
        Assert.Equal("/a/b%20c.exe", TencentCosDownloadUrlSigner.ObjectUri(" /a/b c.exe "));
        Assert.Null(TencentCosDownloadUrlSigner.TryCreate(new BackendOptions { CosSecretId = "TEST-ID", CosSecretKey = "TEST-KEY", CosBucket = "test-bucket-1" }));
        var fixedNow = DateTimeOffset.FromUnixTimeSeconds(1767225600);
        var signer = TencentCosDownloadUrlSigner.TryCreate(new BackendOptions
        {
            CosSecretId = "TEST-COS-SECRET-ID-C", CosSecretKey = "TEST-COS-SECRET-KEY-C", CosBucket = "test-bucket-1250000000", CosRegion = "ap-beijing",
            CosObjectKeyTemplate = "中文 目录/a+b~c_d.e.exe", CosUrlTtlSeconds = 1200,
        }, new FixedTimeProvider(fixedNow))!;
        Assert.Equal(vectors[2].Expected, signer.Presign("5.0.0", 1200));
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    [Fact]
    public async Task Grant_and_fetch_302_full_chain_auto_registers_real_cos_signer_when_configured_and_falls_back_503_when_missing()
    {
        const string key = "TEST-COS-SECRET-KEY-A";
        var host = await StartAsync("configured", new BackendOptions
        {
            CosSecretId = "TEST-COS-SECRET-ID-A", CosSecretKey = key, CosBucket = "test-bucket-1250000000", CosRegion = "ap-guangzhou",
            CosObjectKeyTemplate = "updates/v{version}/h_n-setup.exe", DownloadTokenTtlSeconds = 120, CosUrlTtlSeconds = 150, DownloadDailyQuota = 100,
            DownloadBaseUrl = "https://cloud.example.test", DownloadGithubUrl = "https://github.example.test/TEST/releases",
        });
        await using var guard = host;
        Assert.IsType<TencentCosDownloadUrlSigner>(host.App.Services.GetRequiredService<IDownloadUrlSigner>());
        Assert.True(host.App.Services.GetRequiredService<BackendOptions>().DownloadCosReady);
        await using (var conn = await host.Factory.OpenAsync())
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "INSERT INTO download_codes(code,family,created_at,expires_at,status,max_uses,used_count,max_devices) VALUES('COSV5CD2','temp','2026-12-21 00:00:00','2099-01-01 00:00:00','active',5,0,0)";
            await cmd.ExecuteNonQueryAsync();
        }
        var before = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var (status, grant) = await PostJsonAsync(host, "/api/dl/grant", new JsonObject { ["code"] = "cosv5-cd2", ["version"] = "5.0.0", ["hwid"] = "TEST-COS-HW" });
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.True(grant["success"]!.GetValue<bool>(), grant.ToJsonString());
        Assert.Equal(120, grant["expires_in"]!.GetValue<int>());
        var url = grant["url"]!.GetValue<string>();
        const string prefix = "https://cloud.example.test/dl/";
        Assert.StartsWith(prefix, url);
        var token = url[prefix.Length..];

        using var redirect = await host.NoRedirect.GetAsync("/dl/" + token);
        Assert.Equal(HttpStatusCode.Redirect, redirect.StatusCode);
        var after = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var location = redirect.Headers.Location!.ToString();
        Assert.Equal("no-store", redirect.Headers.CacheControl!.NoStore ? "no-store" : "");

        const string expectedHost = "test-bucket-1250000000.cos.ap-guangzhou.myqcloud.com";
        var uri = new Uri(location);
        Assert.Equal("https", uri.Scheme);
        Assert.Equal(expectedHost, uri.Host);
        Assert.Equal("/updates/v5.0.0/h_n-setup.exe", uri.AbsolutePath);
        var query = uri.Query.TrimStart('?');
        Assert.Contains("q-sign-algorithm=sha1", query);
        Assert.Contains("q-ak=TEST-COS-SECRET-ID-A", query);
        Assert.Contains("q-header-list=host", query);
        Assert.Contains("q-url-param-list=&q-signature=", query);
        var m = Regex.Match(query, @"q-sign-time=(\d+)%3B(\d+)&q-key-time=\1%3B\2");
        Assert.True(m.Success, query);
        var start = long.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
        var end = long.Parse(m.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture);
        Assert.InRange(start, before - 2, after + 2);
        Assert.Equal(150L, end - start); // COS 直链 TTL 用 CosUrlTtlSeconds（与下载令牌 120s 分离）
        var sigMatch = Regex.Match(query, @"&q-signature=([0-9a-f]{40})$");
        Assert.True(sigMatch.Success, query);
        var recomputed = TencentCosDownloadUrlSigner.BuildSignedUrl("TEST-COS-SECRET-ID-A", key, "test-bucket-1250000000", "ap-guangzhou", "updates/v5.0.0/h_n-setup.exe", 150, DateTimeOffset.FromUnixTimeSeconds(start));
        Assert.Equal(recomputed, location);
        Assert.DoesNotContain(key, location);
        Assert.DoesNotContain(key, grant.ToJsonString());
        var allLogs = string.Join("\n", host.Logs);
        Assert.DoesNotContain(key, allLogs);
        Assert.DoesNotContain("TEST-COS-SECRET-ID-A", allLogs);

        // 配置缺失（哪怕 DL_COS_READY=1）仍安全回退 Null → 503 cos_not_configured，绝不伪造/吐密钥。
        var missing = await StartAsync("missing", new BackendOptions { DownloadCosReady = true, DownloadDailyQuota = 100 });
        await using var guard2 = missing;
        Assert.IsType<NullDownloadUrlSigner>(missing.App.Services.GetRequiredService<IDownloadUrlSigner>());
        var (s503, body503) = await PostJsonAsync(missing, "/api/dl/grant", new JsonObject { ["code"] = "COSV5CD2", ["version"] = "5.0.0", ["hwid"] = "TEST-COS-HW" });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, s503);
        Assert.Equal("cos_not_configured", body503["code"]!.GetValue<string>());
        Assert.False(body503["success"]!.GetValue<bool>());

        // 显式注入 signer 时优先注入（测试/部署替换扩展点不被自动配置覆盖）。
        var root3 = Path.Combine(_root, "injected"); Directory.CreateDirectory(root3);
        var custom = new RecordingSigner();
        var app3 = BackendApplication.Create(new[] { "--urls", "http://127.0.0.1:0" }, new BackendOptions { DatabasePath = Path.Combine(root3, "backend.db"), PricingPath = Path.Combine(root3, "pricing.json"), RetentionConfigPath = Path.Combine(root3, "retention_config.json"), SchedulerEnabled = false, CosSecretId = "TEST-COS-SECRET-ID-A", CosSecretKey = key, CosBucket = "test-bucket-1250000000", CosRegion = "ap-guangzhou" }, downloadSigner: custom);
        await using (app3) { Assert.Same(custom, app3.Services.GetRequiredService<IDownloadUrlSigner>()); }
    }

    private sealed class RecordingSigner : IDownloadUrlSigner
    {
        public string? Presign(string version, int ttlSeconds) => "https://cos.example.test/TEST-OBJECT/" + version;
    }
}
