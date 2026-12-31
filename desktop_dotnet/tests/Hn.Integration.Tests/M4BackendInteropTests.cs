using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Hn.Backend;
using Hn.Backend.Data;
using Hn.Cloud;
using Hn.LocalServer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Hn.Integration.Tests;

/// <summary>
/// M4 真实跨组件联调：桌面 LocalSettlementServer ↔ 真实 Hn.Backend（跨机本地单缩略图回源），
/// 以及桌面 CloudHttpClient ↔ 真实 Hn.Backend（mode / pause_deferred 与拉单四字段）。
/// </summary>
public class M4BackendInteropTests
{
    private const string LegacyToken = "TEST-M4-INTEROP-LEGACY-TOKEN";

    private sealed class BackendHost : IAsyncDisposable
    {
        public required WebApplication App { get; init; }
        public required string BaseAddress { get; init; }
        public required SqliteConnectionFactory Factory { get; init; }
        public required BackendOptions Options { get; init; }

        public async ValueTask DisposeAsync()
        {
            try { await App.StopAsync(); } catch (Exception) { }
            await App.DisposeAsync();
        }
    }

    private static BackendOptions BaseOptions(string root) => new()
    {
        DatabasePath = Path.Combine(root, "backend.db"),
        ConversionLockDirectory = Path.Combine(root, "locks"),
        PricingPath = Path.Combine(root, "pricing.json"),
        RetentionConfigPath = Path.Combine(root, "retention_config.json"),
        AvatarDirectory = Path.Combine(root, "avatars"),
        UploadDirectory = Path.Combine(root, "uploads"),
        FontDirectory = Path.Combine(root, "fonts"),
        PublicBaseUrl = "http://127.0.0.1",
        LoginTokenSecret = "TEST-M4-INTEROP-LOGIN-SECRET-0123456789",
        LegacyPrinterToken = LegacyToken,
        AdminOpenIds = new[] { "TEST-M4-ADMIN" },
        WeChatAppId = "TEST-WX-APPID",
        WeChatAppSecret = "TEST-WX-SECRET",
        SchedulerEnabled = false,
        DeviceOnlineTimeoutSeconds = 300,
    };

    private static async Task<BackendHost> StartBackendAsync(string root)
    {
        var options = BaseOptions(root);
        var app = BackendApplication.Create(new[] { "--urls", "http://127.0.0.1:0" }, options);
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        return new BackendHost
        {
            App = app,
            BaseAddress = address.TrimEnd('/'),
            Factory = app.Services.GetRequiredService<SqliteConnectionFactory>(),
            Options = options,
        };
    }

    private static async Task<string> IssueDeviceTokenAsync(BackendHost host, string clientId)
    {
        using var client = new HttpClient { BaseAddress = new Uri(host.BaseAddress), Timeout = TimeSpan.FromSeconds(20) };
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/printer/token/create")
        {
            Content = new StringContent(new JsonObject
            {
                ["client_id"] = clientId,
                ["scopes"] = new JsonArray("print", "admin"),
            }.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        request.Headers.TryAddWithoutValidation("X-Printer-Token", LegacyToken);
        using var response = await client.SendAsync(request);
        var body = JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(body["success"]!.GetValue<bool>(), body.ToJsonString());
        return body["token"]!.GetValue<string>();
    }

    private static byte[] TestWebp()
    {
        var bytes = new byte[44];
        bytes[0] = (byte)'R'; bytes[1] = (byte)'I'; bytes[2] = (byte)'F'; bytes[3] = (byte)'F';
        bytes[8] = (byte)'W'; bytes[9] = (byte)'E'; bytes[10] = (byte)'B'; bytes[11] = (byte)'P';
        for (var i = 12; i < bytes.Length; i++) bytes[i] = (byte)(i * 3 % 251);
        return bytes;
    }

    [Fact]
    public async Task Local_settlement_server_proxies_missing_local_thumb_from_real_backend_and_backend_audits()
    {
        var root = Path.Combine(Path.GetTempPath(), "hn-m4-interop-thumb-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var backendDir = Path.Combine(root, "backend");
        var localDir = Path.Combine(root, "local");
        Directory.CreateDirectory(backendDir);
        Directory.CreateDirectory(localDir);
        BackendHost? host = null;
        try
        {
            host = await StartBackendAsync(backendDir);
            var token = await IssueDeviceTokenAsync(host, "TEST-M4-THUMB-PC");
            using var backendHttp = new HttpClient { BaseAddress = new Uri(host.BaseAddress), Timeout = TimeSpan.FromSeconds(20) };

            async Task<HttpResponseMessage> PostJsonAsync(string path, JsonObject body, string? printerToken = null, string? clientId = null)
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, path)
                {
                    Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
                };
                if (printerToken is not null) req.Headers.TryAddWithoutValidation("X-Printer-Token", printerToken);
                if (clientId is not null) req.Headers.TryAddWithoutValidation("X-Client-Id", clientId);
                return await backendHttp.SendAsync(req);
            }

            var orderNumber = "TEST-M4-INTEROP-001";
            const string fileName = "TEST-m4-interop.pdf";
            using (var localOrder = await PostJsonAsync("/api/local_orders", new JsonObject
                   {
                       ["order_number"] = orderNumber,
                       ["status"] = "sent",
                       ["created_at"] = "2026-12-30 10:00:00",
                       ["total_price"] = 0.4,
                       ["owner_name"] = "TEST-Owner",
                       ["is_admin_print"] = false,
                       ["files"] = new JsonArray(new JsonObject
                       {
                           ["file_name"] = fileName, ["copies"] = 1, ["page_count"] = 2,
                           ["cost"] = 0.4, ["duplex"] = "off", ["color_mode"] = "color",
                           ["collate"] = true, ["pages_per_sheet"] = 1,
                       }),
                   }, token, "TEST-M4-THUMB-PC"))
            {
                var body = JsonNode.Parse(await localOrder.Content.ReadAsStringAsync())!.AsObject();
                Assert.Equal(HttpStatusCode.OK, localOrder.StatusCode);
                Assert.True(body["success"]!.GetValue<bool>(), body.ToJsonString());
            }

            var webp = TestWebp();
            using (var uploaded = await PostJsonAsync("/api/local/order_thumb", new JsonObject
                   {
                       ["order_number"] = orderNumber,
                       ["name"] = fileName,
                       ["page"] = 1,
                       ["data"] = Convert.ToBase64String(webp),
                   }, token, "TEST-M4-THUMB-PC"))
            {
                var body = JsonNode.Parse(await uploaded.Content.ReadAsStringAsync())!.AsObject();
                Assert.Equal(HttpStatusCode.OK, uploaded.StatusCode);
                Assert.True(body["success"]!.GetValue<bool>(), body.ToJsonString());
                Assert.Equal("webp", body["fmt"]!.GetValue<string>());
            }

            var staticDir = Path.Combine(localDir, "finance");
            Directory.CreateDirectory(staticDir);
            File.WriteAllText(Path.Combine(staticDir, "settlement.html"), "<!doctype html><html><body>TEST</body></html>", Encoding.UTF8);
            File.WriteAllText(Path.Combine(staticDir, "chart.umd.min.js"), "window.TEST_CHART=1;", Encoding.UTF8);

            await using var localServer = await LocalSettlementServer.StartAsync(new LocalSettlementOptions
            {
                Port = 0,
                DataDirectory = localDir,
                StaticDirectory = staticDir,
                FinanceMode = "cloud",
                LaunchToken = "TEST-M4-LAUNCH",
                CloudApiUrl = host.BaseAddress,
                CloudToken = token,
                ClientId = "TEST-M4-THUMB-PC",
                ThumbProxyTimeout = TimeSpan.FromSeconds(10),
            });
            using var localHttp = new HttpClient { BaseAddress = new Uri(localServer.BaseUrl), Timeout = TimeSpan.FromSeconds(20) };
            using var get = new HttpRequestMessage(HttpMethod.Get,
                $"/api/local/order_thumb/{orderNumber}?name={Uri.EscapeDataString(fileName)}&page=1");
            get.Headers.TryAddWithoutValidation("X-Launch-Token", localServer.LaunchToken);
            using var proxied = await localHttp.SendAsync(get);
            Assert.Equal(HttpStatusCode.OK, proxied.StatusCode);
            Assert.Equal("image/webp", proxied.Content.Headers.ContentType?.MediaType);
            Assert.Equal(webp, await proxied.Content.ReadAsByteArrayAsync());
            Assert.Equal("cloud", proxied.Headers.GetValues("X-Thumb-Source").Single());
            Assert.Equal("1", proxied.Headers.GetValues("X-Preview-Page").Single());
            Assert.Equal("1", proxied.Headers.GetValues("X-Preview-Pages").Single());
            Assert.Contains("no-store", proxied.Headers.CacheControl?.ToString() ?? "");

            await using var conn = await host.Factory.OpenAsync(readOnly: true);
            await using var audit = conn.CreateCommand();
            audit.CommandText = "SELECT COUNT(*) FROM file_audit WHERE action='local_order_thumb' AND result='ok' AND file_id=$n AND actor='printer' AND ext='.webp'";
            audit.Parameters.AddWithValue("$n", orderNumber);
            Assert.Equal(1L, Convert.ToInt64(await audit.ExecuteScalarAsync()));
        }
        finally
        {
            if (host is not null) await host.DisposeAsync();
            try { Directory.Delete(root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private sealed class NoopIssuer : ICloudDeviceTokenIssuer
    {
        public Task<CloudTokenIssueResult> IssueAsync(CloudCredentials deadCredentials, CancellationToken cancellationToken = default) =>
            Task.FromResult(CloudTokenIssueResult.Failed(500, "TEST-NOOP-ISSUER"));
    }

    [Fact]
    public async Task Cloud_http_client_mode_pause_deferred_and_four_fields_roundtrip_against_real_backend()
    {
        var root = Path.Combine(Path.GetTempPath(), "hn-m4-interop-mode-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var backendDir = Path.Combine(root, "backend");
        Directory.CreateDirectory(backendDir);
        BackendHost? host = null;
        try
        {
            host = await StartBackendAsync(backendDir);
            const string clientId = "TEST-M4-MODE-PC";
            var deviceToken = await IssueDeviceTokenAsync(host, clientId);
            using var http = new HttpClient { BaseAddress = new Uri(host.BaseAddress), Timeout = TimeSpan.FromSeconds(20) };
            var recovery = new CloudDeviceTokenRecovery(
                new CloudCredentials(deviceToken, LegacyToken, clientId), new NoopIssuer());
            var client = new CloudHttpClient(http, host.BaseAddress, clientId, recovery);

            var claim = await client.ClaimPrinterAsync("TEST-M4-Mode-PC", "TEST-Owner");
            Assert.True(claim.Success, claim.Message);

            var paused = await client.PostDeviceModeAsync(false, true, "manual", "TEST-pause-reason", "2026-12-30 20:00:00");
            Assert.True(paused.Success, paused.Message);

            await using (var conn = await host.Factory.OpenAsync())
            await using (var seed = conn.CreateCommand())
            {
                seed.CommandText = """
                    INSERT INTO orders(id,file,copies,status,created_at,openid,duplex,page_count,price_per_page,total_price,order_number,source,auto_print,target_client)
                    VALUES(9501,'TEST-m4.pptx',1,'queued','2026-12-30 10:00:00','TEST-M4-USER','on',4,0.3,1.2,'TEST-M4-MODE-ORD','wechat',1,$cid);
                    INSERT INTO order_files(id,order_id,file_id,file_name,copies,page_count,status,created_at,duplex,color_mode,pages_per_sheet,"collate",ppt_options,page_count_verified)
                    VALUES(9601,9501,NULL,'TEST-m4.pptx',1,4,'queued','2026-12-30 10:00:00','off','color',4,0,'{"layout":"handouts","slides_per_page":4}','1');
                    """;
                seed.Parameters.AddWithValue("$cid", clientId);
                await seed.ExecuteNonQueryAsync();
            }

            using (var request = new HttpRequestMessage(HttpMethod.Get, "/api/pull_queued_orders?client_id=" + clientId + "&sched_proto=3"))
            {
                request.Headers.TryAddWithoutValidation("X-Printer-Token", deviceToken);
                request.Headers.TryAddWithoutValidation("X-Client-Id", clientId);
                using var response = await http.SendAsync(request);
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                var body = JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();
                Assert.True(body["accept_orders"]!.GetValue<bool>() == false);
                Assert.True(body["order_paused"]!.GetValue<bool>());
                Assert.False(body["take_orders"]!.GetValue<bool>());
                Assert.Equal("TEST-pause-reason", body["pause_reason"]!.GetValue<string>());
                Assert.Equal("manual", body["pause_source"]!.GetValue<string>());
                Assert.True(body["convert_worker"]!.GetValue<bool>());
                Assert.True(body["convert_only"]!.GetValue<bool>());
                Assert.Empty(body["orders"]!.AsArray());
            }

            var resumed = await client.PostDeviceModeAsync(true, true);
            Assert.True(resumed.Success, resumed.Message);
            var inbox = new CloudTaskInbox();
            var pulled = await client.PullQueuedOrdersAsync(inbox);
            Assert.True(pulled.Success, pulled.Error);
            Assert.Equal(1, pulled.Accepted);
            var task = inbox.SnapshotPending().Single();
            Assert.Equal("color", task.ColorMode);
            Assert.Equal(4, task.PagesPerSheet);
            Assert.False(task.Collate);
            var ppt = JsonNode.Parse(task.PptOptionsJson)!.AsObject();
            Assert.Equal("handouts", ppt["layout"]!.GetValue<string>());
            Assert.Equal(4, ppt["slides_per_page"]!.GetValue<int>());

            var deferred = await client.PostPauseDeferredAsync(9601, 9501, "TEST-paused");
            Assert.True(deferred.Success, deferred.Message);
            await using (var conn = await host.Factory.OpenAsync(readOnly: true))
            await using (var check = conn.CreateCommand())
            {
                check.CommandText = "SELECT status, COALESCE(operator_client,''), COALESCE(locked_at,''), COALESCE((SELECT COUNT(*) FROM order_claims WHERE order_file_id=9601),0) FROM order_files WHERE id=9601";
                await using var reader = await check.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                Assert.Equal("queued", reader.GetString(0));
                Assert.Equal("", reader.GetString(1));
                Assert.Equal("", reader.GetString(2));
                Assert.Equal(0L, reader.GetInt64(3));
            }
        }
        finally
        {
            if (host is not null) await host.DisposeAsync();
            try { Directory.Delete(root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}
