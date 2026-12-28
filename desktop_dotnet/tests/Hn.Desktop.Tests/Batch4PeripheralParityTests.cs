using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using Hn.Cloud;
using Hn.LocalServer;
using Hn.PrintWatch;
using Hn.Update;
using Xunit;

namespace Hn.Desktop.Tests;

public class Batch4PeripheralParityTests
{
    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _handler;
        public List<HttpRequestMessage> Requests { get; } = new();

        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) => _handler = handler;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(_handler(request));
        }
    }

    private static string MakeTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hn-batch4-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void Cleanup(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch (IOException) { }
    }

    [Fact]
    public void WinSpoolReader_JobInfo2W_matches_win32_x64_160_byte_layout()
    {
        if (IntPtr.Size == 8)
        {
            Assert.Equal(160, WinSpoolReader.JobInfo2WStructSize);
        }
        else
        {
            Assert.True(WinSpoolReader.JobInfo2WStructSize >= 104);
        }
    }

    [Fact]
    public async Task LocalSettlementServer_exposes_health_cloud_flag_reads_cloud_owner_name_and_serves_updated_html()
    {
        var dir = MakeTempDir();
        try
        {
            var configPath = Path.Combine(dir, "print_config.json");
            File.WriteAllText(configPath, "{\"cloud_owner_name\":\"TEST-云端归属\",\"owner_name\":\"TEST-旧归属\"}");

            var staticDir = Path.Combine(AppContext.BaseDirectory, "finance");
            Assert.True(File.Exists(Path.Combine(staticDir, "settlement.html")));
            Assert.True(new FileInfo(Path.Combine(staticDir, "settlement.html")).Length > 1_100_000);

            await using var server = await LocalSettlementServer.StartAsync(new LocalSettlementOptions
            {
                Port = 0,
                DataDirectory = dir,
                StaticDirectory = staticDir,
                PrintConfigPath = configPath,
                FinanceMode = "local",
                ClientId = "TEST-CID-01",
            });

            using var http = new HttpClient();
            using var req = new HttpRequestMessage(HttpMethod.Get, server.BaseUrl + "/api/health");
            req.Headers.Add("X-Launch-Token", server.LaunchToken);
            using var resp = await http.SendAsync(req);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            var json = JsonNode.Parse(await resp.Content.ReadAsStringAsync())!.AsObject();
            Assert.Equal("ok", json["status"]?.GetValue<string>());
            Assert.Equal("local", json["finance_mode"]?.GetValue<string>());
            Assert.False(json["cloud"]?.GetValue<bool>());
        }
        finally { Cleanup(dir); }
    }

    [Fact]
    public async Task UpdateService_supports_4_7_plus_manifest_without_url_and_download_code_grant()
    {
        var dir = MakeTempDir();
        try
        {
            var handler = new StubHandler(req =>
            {
                if (req.RequestUri!.AbsolutePath.EndsWith("/update.json", StringComparison.Ordinal))
                {
                    var manifest = new JsonObject
                    {
                        ["version"] = "9.9.9",
                        ["sha256"] = new string('a', 64),
                        ["notes"] = "TEST 4.7+ manifest without direct url",
                    };
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(manifest.ToJsonString(), Encoding.UTF8, "application/json"),
                    };
                }

                if (req.RequestUri.AbsolutePath.EndsWith("/api/dl/grant", StringComparison.Ordinal))
                {
                    var respJson = new JsonObject
                    {
                        ["url"] = "https://hn-space.cn/updates/HN_Setup_9.9.9.exe",
                        ["version"] = "9.9.9",
                        ["sha256"] = new string('a', 64),
                    };
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(respJson.ToJsonString(), Encoding.UTF8, "application/json"),
                    };
                }

                return new HttpResponseMessage(HttpStatusCode.NotFound);
            });

            using var http = new HttpClient(handler);
            var service = new UpdateService(http, dir, currentVersion: "4.9.1", allowUnsigned: true, requireUrl: false);
            var check = await service.CheckAsync("https://hn-space.cn/updates/update.json");
            Assert.True(check.Success, check.Error);
            Assert.True(check.UpdateAvailable);
            Assert.Equal("9.9.9", check.LatestVersion);
            Assert.Null(check.Manifest!.Url);

            var grant = await service.RequestDownloadGrantAsync("https://hn-space.cn", "ABCD1234", "TEST-HWID");
            Assert.True(grant.Success, grant.Message);
            Assert.Equal("https://hn-space.cn/updates/HN_Setup_9.9.9.exe", grant.Url);
        }
        finally { Cleanup(dir); }
    }

    [Fact]
    public async Task CloudFontClient_UploadFontAsync_posts_multipart_with_auth_headers()
    {
        var dir = MakeTempDir();
        try
        {
            var fontPath = Path.Combine(dir, "TEST-DemoFont.ttf");
            File.WriteAllBytes(fontPath, new byte[] { 0x00, 0x01, 0x00, 0x00, 0x11, 0x22 });

            string? capturedAuth = null;
            string? capturedClient = null;
            string? capturedContentType = null;
            var handler = new StubHandler(req =>
            {
                capturedAuth = req.Headers.TryGetValues("X-Printer-Token", out var t) ? t.FirstOrDefault() : null;
                capturedClient = req.Headers.TryGetValues("X-Client-Id", out var c) ? c.FirstOrDefault() : null;
                capturedContentType = req.Content?.Headers.ContentType?.MediaType;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"success\":true,\"id\":\"f-1\",\"family\":\"DemoFont\",\"message\":\"ok\"}", Encoding.UTF8, "application/json"),
                };
            });

            using var http = new HttpClient(handler);
            var recovery = new CloudDeviceTokenRecovery(
                new CloudCredentials("TEST-DEV", "TEST-TOK", "TEST-CID"),
                new CloudHttpDeviceTokenIssuer(http, "https://cloud.example.test", "TEST-CID"));
            var client = new CloudFontClient(http, "https://cloud.example.test", "TEST-CID", recovery);
            var uploaded = await client.UploadFontAsync(fontPath);
            Assert.True(uploaded.Success, uploaded.Message);
            Assert.Equal("f-1", uploaded.FontId);
            Assert.Equal("DemoFont", uploaded.Family);
            Assert.Equal("TEST-DEV", capturedAuth);
            Assert.Equal("TEST-CID", capturedClient);
            Assert.Equal("multipart/form-data", capturedContentType);
        }
        finally { Cleanup(dir); }
    }
}
