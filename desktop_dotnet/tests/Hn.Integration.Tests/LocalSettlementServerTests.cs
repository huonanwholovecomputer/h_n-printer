using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using Hn.LocalServer;
using Hn.PrintWatch;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace Hn.Integration.Tests;

public class LocalSettlementServerTests
{
    private static string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hn-settlement-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static ExternalPrintRecord Record(int jobId, string doc, int pages, string duplex, string detectedAt, string status = "confirmed", int copies = 1, string printer = "TEST-Printer") => new()
    {
        JobId = jobId,
        Printer = printer,
        Document = doc,
        User = "TEST-User",
        Pages = pages,
        PagesSource = "auto",
        Duplex = duplex,
        Color = ExternalPrintConstants.ColorMono,
        Copies = copies,
        SizeBytes = 1000,
        DetectedAt = detectedAt,
        Submitted = 1790000000 + jobId,
        PrinterVirtual = false,
        Status = status,
    };

    private static ExternalPrintStore CreateLedger(string dir)
    {
        var store = new ExternalPrintStore(Path.Combine(dir, "external_prints.json"));
        store.Add(Record(1, "TEST-a.pdf", 4, "on", "2026-12-20T10:00:00", copies: 2)); // 2 张双面×2份=1.20
        store.Add(Record(2, "TEST-b.pdf", 3, "off", "2026-12-21T09:00:00")); // 3 张单面=0.60
        store.Add(Record(3, "TEST-new.pdf", 5, "off", "2026-12-21T11:00:00", status: "new")); // 未确认不展示
        store.Add(Record(4, "TEST-unknown-pages.pdf", 0, "", "2026-12-21T12:00:00")); // 未知页数→skipped
        store.Add(Record(5, "TEST-virtual.pdf", 2, "off", "2026-12-21T13:00:00", printer: "TEST-PDF-Printer"));
        return store;
    }

    private static LocalSettlementOptions MakeOptions(string dir, string staticDir, string ledger, string launchToken = "TEST-LAUNCH-TOKEN", string cloudUrl = "", string cloudToken = "") => new()
    {
        Port = 0,
        DataDirectory = dir,
        StaticDirectory = staticDir,
        ExternalLedgerPath = ledger,
        OwnerName = "TEST-Owner",
        LaunchToken = launchToken,
        CloudApiUrl = cloudUrl,
        CloudToken = cloudToken,
        FinanceMode = "local",
    };

    private static string CreateStatic(string dir)
    {
        var staticDir = Path.Combine(dir, "finance");
        Directory.CreateDirectory(staticDir);
        File.WriteAllText(Path.Combine(staticDir, "settlement.html"),
            "<!doctype html><html><head><title>TEST</title></head><body><script>var LAUNCH_TOKEN='__LAUNCH_TOKEN__'; var FINANCE_MODE='__FINANCE_MODE__'; var MODEL='__PRINT_MODEL_JSON__';</script></body></html>",
            Encoding.UTF8);
        File.WriteAllText(Path.Combine(staticDir, "chart.umd.min.js"), "window.TEST_CHART=1;", Encoding.UTF8);
        return staticDir;
    }

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, HttpMethod method, string path, string? token = null, string? body = null, string? financeSession = null)
    {
        using var request = new HttpRequestMessage(method, path);
        if (token is not null) request.Headers.TryAddWithoutValidation("X-Launch-Token", token);
        if (financeSession is not null) request.Headers.TryAddWithoutValidation("X-Finance-Session", financeSession);
        if (body is not null) request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        return await client.SendAsync(request);
    }

    private static async Task<string> UnlockModuleAsync(HttpClient client, LocalSettlementServer server, string module, string password = "TEST-Pass-123")
    {
        var setup = await SendAsync(client, HttpMethod.Post, "/api/local/finance_auth/setup", server.LaunchToken,
            $"{{\"module\":\"{module}\",\"new_password\":\"{password}\"}}");
        Assert.Equal(HttpStatusCode.OK, setup.StatusCode);
        var unlock = await SendAsync(client, HttpMethod.Post, "/api/local/finance_auth/unlock", server.LaunchToken,
            $"{{\"module\":\"{module}\",\"password\":\"{password}\"}}");
        Assert.Equal(HttpStatusCode.OK, unlock.StatusCode);
        return JsonNode.Parse(await unlock.Content.ReadAsStringAsync())!["session"]!.GetValue<string>();
    }

    [Fact]
    public async Task External_prints_payload_matches_python_keys_filters_skipped_and_manual_fields()
    {
        var dir = TempDir();
        try
        {
            var staticDir = CreateStatic(dir);
            CreateLedger(dir);
            File.WriteAllText(Path.Combine(dir, "print_config.json"), "{\"simplex_price\":0.2,\"duplex_price\":0.3}");
            await using var server = await LocalSettlementServer.StartAsync(MakeOptions(dir, staticDir, Path.Combine(dir, "external_prints.json")));
            using var client = new HttpClient { BaseAddress = new Uri(server.BaseUrl) };

            var response = await SendAsync(client, HttpMethod.Get, "/api/local/external_prints", server.LaunchToken);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var root = JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();
            Assert.True(root["success"]!.GetValue<bool>());
            Assert.Equal(3, root["count"]!.GetValue<int>());
            Assert.Equal(1, root["skipped"]!.GetValue<int>());
            Assert.Equal(0.2, root["simplex_price"]!.GetValue<double>());
            Assert.Equal(0.3, root["duplex_price"]!.GetValue<double>());
            Assert.Equal("TEST-Owner", root["owner_name"]!.GetValue<string>());
            var def = root["default_printer"]!.AsObject();
            Assert.Equal("TEST-Printer", def["name"]!.GetValue<string>());
            Assert.Equal(7, def["pages"]!.GetValue<int>()); // 同一队列 TEST-Printer：r1 4 + r2 3；虚拟队列不投票
            Assert.Equal(3, def["orders"]!.GetValue<int>()); // r1+r2+r4（r4 页数未知仍计入页数加权 0；虚拟队列不投票）
            var orders = root["orders"]!.AsArray();
            Assert.Equal(3, orders.Count);
            var newest = orders[0]!.AsObject(); // 按 created_at 倒序
            Assert.Equal("TEST-virtual.pdf", newest["files"]![0]!["file_name"]!.GetValue<string>());
            var a = orders.Select(node => node!.AsObject()).Single(o => o["order_number"]!.GetValue<string>() == "EXT-20261220-100000-1");
            Assert.Equal("ext:1:2026-12-20T10:00:00", a["order_id"]!.GetValue<string>());
            Assert.Equal(1.2, a["total_price"]!.GetValue<double>());
            Assert.Equal(8, a["total_page_count"]!.GetValue<int>());
            Assert.Equal(4, a["total_sheet_count"]!.GetValue<int>()); // 2 张双面×2份
            Assert.Equal("TEST-Printer", a["printer_name"]!.GetValue<string>());
            Assert.True(a["external"]!.GetValue<bool>());
            Assert.Equal("sent", a["status"]!.GetValue<string>());
            var aFile = a["files"]![0]!.AsObject();
            Assert.Equal("ext-1", aFile["id"]!.GetValue<string>());
            Assert.Equal("TEST-a.pdf", aFile["file_name"]!.GetValue<string>());
            Assert.Equal(4, aFile["effective_pages"]!.GetValue<int>());
            Assert.Equal(2, aFile["sheets"]!.GetValue<int>());
            Assert.Equal(8, aFile["total_pages"]!.GetValue<int>());
            Assert.Equal(4, aFile["total_sheets"]!.GetValue<int>());
            Assert.False(a["is_admin_print"]!.GetValue<bool>());
            Assert.DoesNotContain(orders, node => node!["order_id"]!.GetValue<string>().Contains(":3:", StringComparison.Ordinal));
            Assert.DoesNotContain(orders, node => node!["order_id"]!.GetValue<string>().Contains(":4:", StringComparison.Ordinal));

            var ranged = JsonNode.Parse(await (await SendAsync(client, HttpMethod.Get, "/api/local/external_prints?start_date=2026-12-21&end_date=2026-12-21", server.LaunchToken)).Content.ReadAsStringAsync())!.AsObject();
            Assert.Equal(2, ranged["count"]!.GetValue<int>());
            Assert.DoesNotContain(ranged["orders"]!.AsArray(), node => node!["order_id"]!.GetValue<string>().Contains(":1:", StringComparison.Ordinal));
        }
        finally { try { Directory.Delete(dir, recursive: true); } catch (IOException) { } }
    }

    [Fact]
    public async Task Launch_token_host_guard_and_static_injection_work_without_traversal()
    {
        var dir = TempDir();
        try
        {
            var staticDir = CreateStatic(dir);
            var ledger = Path.Combine(dir, "external_prints.json");
            await using var server = await LocalSettlementServer.StartAsync(MakeOptions(dir, staticDir, ledger, "TEST-LAUNCH-TOKEN"));
            using var client = new HttpClient { BaseAddress = new Uri(server.BaseUrl) };

            var noToken = await SendAsync(client, HttpMethod.Get, "/api/local/external_prints");
            Assert.Equal(HttpStatusCode.Forbidden, noToken.StatusCode);
            Assert.Contains("未授权", await noToken.Content.ReadAsStringAsync());
            var wrongToken = await SendAsync(client, HttpMethod.Get, "/api/local/external_prints", "TEST-WRONG-TOKEN");
            Assert.Equal(HttpStatusCode.Forbidden, wrongToken.StatusCode);

            using (var evilHost = new HttpRequestMessage(HttpMethod.Get, "/api/health"))
            {
                evilHost.Headers.Host = "evil.example";
                evilHost.Headers.TryAddWithoutValidation("X-Launch-Token", server.LaunchToken);
                var hostResponse = await client.SendAsync(evilHost);
                Assert.Equal(HttpStatusCode.BadRequest, hostResponse.StatusCode);
            }

            var htmlNoToken = await client.GetAsync("/");
            Assert.Equal(HttpStatusCode.Forbidden, htmlNoToken.StatusCode);
            var html = await client.GetAsync("/?token=" + Uri.EscapeDataString(server.LaunchToken));
            Assert.Equal(HttpStatusCode.OK, html.StatusCode);
            var cacheControl = html.Headers.GetValues("Cache-Control").Single();
            Assert.Contains("no-store", cacheControl);
            Assert.Contains("no-cache", cacheControl);
            Assert.Contains("must-revalidate", cacheControl);
            Assert.Equal("DENY", html.Headers.GetValues("X-Frame-Options").Single());
            var text = await html.Content.ReadAsStringAsync();
            Assert.Contains($"LAUNCH_TOKEN='{server.LaunchToken}'", text);
            Assert.Contains("FINANCE_MODE='local'", text);
            Assert.Contains("\"boot\":8.0", text);
            Assert.DoesNotContain("__LAUNCH_TOKEN__", text);
            Assert.DoesNotContain("__PRINT_MODEL_JSON__", text);

            var chart = await client.GetAsync("/chart.umd.min.js");
            Assert.Equal(HttpStatusCode.OK, chart.StatusCode);
            Assert.Contains("window.TEST_CHART=1", await chart.Content.ReadAsStringAsync());

            var traversal = await client.GetAsync("/..%2fprint_config.json?token=" + Uri.EscapeDataString(server.LaunchToken));
            Assert.NotEqual(HttpStatusCode.OK, traversal.StatusCode);
            var missing = await client.GetAsync("/missing.html?token=" + Uri.EscapeDataString(server.LaunchToken));
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        }
        finally { try { Directory.Delete(dir, recursive: true); } catch (IOException) { } }
    }

    [Fact]
    public async Task Manual_status_only_accepts_terminal_whitelist_on_confirmed_records_and_updates_payload()
    {
        var dir = TempDir();
        try
        {
            var staticDir = CreateStatic(dir);
            var ledger = Path.Combine(dir, "external_prints.json");
            CreateLedger(dir);
            await using var server = await LocalSettlementServer.StartAsync(MakeOptions(dir, staticDir, ledger));
            using var client = new HttpClient { BaseAddress = new Uri(server.BaseUrl) };
            var session = await UnlockModuleAsync(client, server, "orderstatus");

            var ok = await SendAsync(client, HttpMethod.Post, "/api/local/external_prints/status", server.LaunchToken,
                "{\"order_id\":\"ext:1:2026-12-20T10:00:00\",\"status\":\"failed\",\"by\":\"TEST-Member\"}", session);
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
            var okRoot = JsonNode.Parse(await ok.Content.ReadAsStringAsync())!.AsObject();
            Assert.True(okRoot["success"]!.GetValue<bool>());
            Assert.Equal("failed", okRoot["status"]!.GetValue<string>());
            Assert.Equal("sent", okRoot["previous_status"]!.GetValue<string>());
            Assert.Equal("TEST-Member", okRoot["manual_status_by"]!.GetValue<string>());
            Assert.False(string.IsNullOrWhiteSpace(okRoot["manual_status_at"]!.GetValue<string>()));

            var payload = JsonNode.Parse(await (await SendAsync(client, HttpMethod.Get, "/api/local/external_prints", server.LaunchToken)).Content.ReadAsStringAsync())!.AsObject();
            var order = payload["orders"]!.AsArray().Select(n => n!.AsObject()).Single(o => o["order_id"]!.GetValue<string>() == "ext:1:2026-12-20T10:00:00");
            Assert.Equal("failed", order["status"]!.GetValue<string>());
            Assert.Equal("failed", order["files"]![0]!["status"]!.GetValue<string>());
            Assert.Equal("TEST-Member", order["manual_status_by"]!.GetValue<string>());

            var badStatus = await SendAsync(client, HttpMethod.Post, "/api/local/external_prints/status", server.LaunchToken,
                "{\"order_id\":\"ext:1:2026-12-20T10:00:00\",\"status\":\"printing\"}", session);
            Assert.Equal(HttpStatusCode.BadRequest, badStatus.StatusCode);
            Assert.Equal("bad_status", JsonNode.Parse(await badStatus.Content.ReadAsStringAsync())!["code"]!.GetValue<string>());

            var notConfirmed = await SendAsync(client, HttpMethod.Post, "/api/local/external_prints/status", server.LaunchToken,
                "{\"order_id\":\"ext:3:2026-12-21T11:00:00\",\"status\":\"failed\"}", session);
            Assert.Equal(HttpStatusCode.BadRequest, notConfirmed.StatusCode);
            Assert.Equal("not_confirmed", JsonNode.Parse(await notConfirmed.Content.ReadAsStringAsync())!["code"]!.GetValue<string>());

            var badId = await SendAsync(client, HttpMethod.Post, "/api/local/external_prints/status", server.LaunchToken,
                "{\"order_id\":\"ext:abc:2026\",\"status\":\"failed\"}", session);
            Assert.Equal(HttpStatusCode.BadRequest, badId.StatusCode);
            Assert.Equal("bad_order_id", JsonNode.Parse(await badId.Content.ReadAsStringAsync())!["code"]!.GetValue<string>());

            var missing = await SendAsync(client, HttpMethod.Post, "/api/local/external_prints/status", server.LaunchToken,
                "{\"order_id\":\"ext:99:2026-12-20T10:00:00\",\"status\":\"failed\"}", session);
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
            Assert.Equal("not_found", JsonNode.Parse(await missing.Content.ReadAsStringAsync())!["code"]!.GetValue<string>());

            var noToken = await SendAsync(client, HttpMethod.Post, "/api/local/external_prints/status", null, "{\"order_id\":\"ext:2:2026-12-21T09:00:00\",\"status\":\"failed\"}");
            Assert.Equal(HttpStatusCode.Forbidden, noToken.StatusCode);
            var noSession = await SendAsync(client, HttpMethod.Post, "/api/local/external_prints/status", server.LaunchToken, "{\"order_id\":\"ext:2:2026-12-21T09:00:00\",\"status\":\"failed\"}");
            Assert.Equal(HttpStatusCode.Forbidden, noSession.StatusCode);
            Assert.Equal("finance_session_required", JsonNode.Parse(await noSession.Content.ReadAsStringAsync())!["code"]!.GetValue<string>());
            var badJson = await SendAsync(client, HttpMethod.Post, "/api/local/external_prints/status", server.LaunchToken, "{bad", session);
            Assert.Equal(HttpStatusCode.BadRequest, badJson.StatusCode);
            Assert.Equal("bad_json", JsonNode.Parse(await badJson.Content.ReadAsStringAsync())!["code"]!.GetValue<string>());
        }
        finally { try { Directory.Delete(dir, recursive: true); } catch (IOException) { } }
    }

    [Fact]
    public async Task Manual_meta_updates_owner_and_type_only_with_allowed_values_on_confirmed_records()
    {
        var dir = TempDir();
        try
        {
            var staticDir = CreateStatic(dir);
            var ledger = Path.Combine(dir, "external_prints.json");
            CreateLedger(dir);
            await using var server = await LocalSettlementServer.StartAsync(MakeOptions(dir, staticDir, ledger));
            using var client = new HttpClient { BaseAddress = new Uri(server.BaseUrl) };
            var session = await UnlockModuleAsync(client, server, "orderstatus");

            var owner = await SendAsync(client, HttpMethod.Post, "/api/local/external_prints/meta", server.LaunchToken,
                "{\"order_id\":\"ext:1:2026-12-20T10:00:00\",\"owner_name\":\"TEST-Member\"}", session);
            Assert.Equal(HttpStatusCode.OK, owner.StatusCode);
            var ownerInfo = JsonNode.Parse(await owner.Content.ReadAsStringAsync())!.AsObject();
            Assert.Equal("TEST-Member", ownerInfo["owner_name"]!.GetValue<string>());
            Assert.Equal("", ownerInfo["order_type"]!.GetValue<string>());

            var type = await SendAsync(client, HttpMethod.Post, "/api/local/external_prints/meta", server.LaunchToken,
                "{\"order_id\":\"ext:2:2026-12-21T09:00:00\",\"order_type\":\"self\"}", session);
            Assert.Equal(HttpStatusCode.OK, type.StatusCode);
            var payload = JsonNode.Parse(await (await SendAsync(client, HttpMethod.Get, "/api/local/external_prints", server.LaunchToken)).Content.ReadAsStringAsync())!.AsObject();
            var orders = payload["orders"]!.AsArray().Select(n => n!.AsObject()).ToList();
            var r1 = orders.Single(o => o["order_id"]!.GetValue<string>() == "ext:1:2026-12-20T10:00:00");
            Assert.Equal("TEST-Member", r1["owner_name"]!.GetValue<string>());
            Assert.False(r1["is_admin_print"]!.GetValue<bool>());
            var r2 = orders.Single(o => o["order_id"]!.GetValue<string>() == "ext:2:2026-12-21T09:00:00");
            Assert.Equal("self", r2["manual_type"]!.GetValue<string>());
            Assert.True(r2["is_admin_print"]!.GetValue<bool>());

            var badType = await SendAsync(client, HttpMethod.Post, "/api/local/external_prints/meta", server.LaunchToken,
                "{\"order_id\":\"ext:2:2026-12-21T09:00:00\",\"order_type\":\"receive\"}", session);
            Assert.Equal(HttpStatusCode.OK, badType.StatusCode); // receive 合法，改回非自打
            var badType2 = await SendAsync(client, HttpMethod.Post, "/api/local/external_prints/meta", server.LaunchToken,
                "{\"order_id\":\"ext:2:2026-12-21T09:00:00\",\"order_type\":\"free\"}", session);
            Assert.Equal(HttpStatusCode.BadRequest, badType2.StatusCode);
            Assert.Equal("bad_type", JsonNode.Parse(await badType2.Content.ReadAsStringAsync())!["code"]!.GetValue<string>());
            var emptyOwner = await SendAsync(client, HttpMethod.Post, "/api/local/external_prints/meta", server.LaunchToken,
                "{\"order_id\":\"ext:1:2026-12-20T10:00:00\",\"owner_name\":\"  \"}", session);
            Assert.Equal(HttpStatusCode.BadRequest, emptyOwner.StatusCode);
            Assert.Equal("bad_owner", JsonNode.Parse(await emptyOwner.Content.ReadAsStringAsync())!["code"]!.GetValue<string>());
            var notConfirmed = await SendAsync(client, HttpMethod.Post, "/api/local/external_prints/meta", server.LaunchToken,
                "{\"order_id\":\"ext:3:2026-12-21T11:00:00\",\"owner_name\":\"TEST-Member\"}", session);
            Assert.Equal(HttpStatusCode.BadRequest, notConfirmed.StatusCode);
            Assert.Equal("not_confirmed", JsonNode.Parse(await notConfirmed.Content.ReadAsStringAsync())!["code"]!.GetValue<string>());
        }
        finally { try { Directory.Delete(dir, recursive: true); } catch (IOException) { } }
    }

    [Fact]
    public async Task Proxy_policy_blocks_traversal_unknown_and_every_thumbnail_endpoint_without_upstream_call()
    {
        Assert.Equal("bad_path", SettlementProxyPolicy.Normalize("/api/proxy/admin/../pricing").Code);
        Assert.Equal("/api/admin/statistics/revenue", SettlementProxyPolicy.Normalize("/api/proxy/admin/statistics/revenue").Target);
        Assert.Equal("/api/admin/dl/codes/12/rotate", SettlementProxyPolicy.Normalize("/api/proxy/admin/dl/codes/12/rotate").Target);
        Assert.Equal("not_allowed", SettlementProxyPolicy.Normalize("/api/proxy/admin/dl/codes/12/delete").Code);
        Assert.Equal("bad_path", SettlementProxyPolicy.Normalize("/api/proxy/admin/%2e%2e/statistics/revenue").Code);
        Assert.Equal("bad_path", SettlementProxyPolicy.Normalize("/api/proxy/admin//statistics/revenue").Code);
        Assert.Equal("not_allowed", SettlementProxyPolicy.Normalize("/api/proxy/local/file_preview/TEST-ID").Code);
        Assert.Equal("not_allowed", SettlementProxyPolicy.Normalize("/api/proxy/admin/file_preview/TEST-ID").Code);
        Assert.Equal("not_allowed", SettlementProxyPolicy.Normalize("/api/proxy/file_preview/TEST-ID").Code);
        Assert.Equal("not_allowed", SettlementProxyPolicy.Normalize("/api/proxy/local/file_thumb/TEST-ID").Code);
        Assert.Equal("not_allowed", SettlementProxyPolicy.Normalize("/api/proxy/local/order_thumb/HN2026").Code);
        Assert.Equal("", SettlementProxyPolicy.Normalize("/api/proxy/admin/dl/codes").Code); // 精确白名单条目本身允许
        Assert.Equal("not_allowed", SettlementProxyPolicy.Normalize("/api/proxy/admin/file_thumb/TEST-ID").Code);
        Assert.Equal("bad_path", SettlementProxyPolicy.Normalize("/api/proxy\\admin\\order_status").Code);
        Assert.Equal("x=1", SettlementProxyPolicy.StripTokenFromQuery("?token=TEST-SECRET&x=1&t=abc&access_token=z"));
        Assert.Equal("not_allowed", SettlementProxyPolicy.Normalize("/api/proxy/admin/not_in_whitelist").Code);

        var dir = TempDir();
        try
        {
            var staticDir = CreateStatic(dir);
            var ledger = Path.Combine(dir, "external_prints.json");
            var calls = new ConcurrentQueue<string>();
            await using var upstream = await LocalHttpHost.StartAsync(new LocalHttpHostOptions { Port = 0 }, app =>
            {
                app.MapGet("/api/pricing", (HttpContext ctx) =>
                {
                    calls.Enqueue($"GET {ctx.Request.Path}{ctx.Request.QueryString} token={ctx.Request.Headers["X-Printer-Token"]}");
                    return Results.Json(new { success = true, data = new { price = "TEST" } });
                });
            });
            await using var server = await LocalSettlementServer.StartAsync(MakeOptions(dir, staticDir, ledger, "TEST-LAUNCH-TOKEN", upstream.BaseUrl, "TEST-CLOUD-TOKEN"));
            using var client = new HttpClient { BaseAddress = new Uri(server.BaseUrl) };
            foreach (var path in new[] { "/api/proxy/admin/file_preview/TEST-ID", "/api/proxy/local/file_preview/TEST-ID", "/api/proxy/local/file_thumb/TEST-ID", "/api/proxy/local/order_thumb/HN2026", "/api/proxy/admin/%2e%2e/statistics/revenue", "/api/proxy/admin/not_in_whitelist" })
            {
                var blocked = await SendAsync(client, HttpMethod.Get, path, server.LaunchToken);
                Assert.True(blocked.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Forbidden, $"{path} => {(int)blocked.StatusCode}");
            }
            Assert.Empty(calls);

            var ok = await SendAsync(client, HttpMethod.Get, "/api/proxy/pricing?token=TEST-QUERY-SECRET&x=1", server.LaunchToken);
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
            Assert.True(JsonNode.Parse(await ok.Content.ReadAsStringAsync())!["success"]!.GetValue<bool>());
            var seen = Assert.Single(calls);
            Assert.Contains("GET /api/pricing?x=1", seen);
            Assert.Contains("token=TEST-CLOUD-TOKEN", seen);
            Assert.DoesNotContain("TEST-QUERY-SECRET", seen);

            var noToken = await SendAsync(client, HttpMethod.Get, "/api/proxy/pricing", null);
            Assert.Equal(HttpStatusCode.Forbidden, noToken.StatusCode);
            Assert.Single(calls);
        }
        finally { try { Directory.Delete(dir, recursive: true); } catch (IOException) { } }
    }

    [Fact]
    public async Task Proxy_post_forwards_body_and_token_header_and_local_data_read_strips_credentials()
    {
        var dir = TempDir();
        try
        {
            var staticDir = CreateStatic(dir);
            var ledger = Path.Combine(dir, "external_prints.json");
            var received = new ConcurrentQueue<(string Body, string Token)>();
            await using var upstream = await LocalHttpHost.StartAsync(new LocalHttpHostOptions { Port = 0 }, app =>
            {
                app.MapPost("/api/admin/order_status", async (HttpContext ctx) =>
                {
                    using var reader = new StreamReader(ctx.Request.Body, Encoding.UTF8);
                    received.Enqueue((await reader.ReadToEndAsync(), ctx.Request.Headers["X-Printer-Token"].ToString()));
                    return Results.Json(new { success = true });
                });
            });
            var dataFile = Path.Combine(dir, "print_data.json");
            File.WriteAllText(dataFile, "{\"orders\":[],\"_finance_credentials\":{\"hash\":\"TEST-SECRET\"},\"note\":\"TEST-DATA\"}");
            await using var server = await LocalSettlementServer.StartAsync(MakeOptions(dir, staticDir, ledger, "TEST-LAUNCH-TOKEN", upstream.BaseUrl, "TEST-CLOUD-TOKEN") with { DataFile = dataFile });
            using var client = new HttpClient { BaseAddress = new Uri(server.BaseUrl) };
            var session = await UnlockModuleAsync(client, server, "settings");

            var post = await SendAsync(client, HttpMethod.Post, "/api/proxy/admin/order_status", server.LaunchToken, "{\"id\":1,\"status\":\"failed\"}");
            Assert.Equal(HttpStatusCode.Forbidden, post.StatusCode);
            var postOk = await SendAsync(client, HttpMethod.Post, "/api/proxy/admin/order_status", server.LaunchToken, "{\"id\":1,\"status\":\"failed\"}", session);
            Assert.Equal(HttpStatusCode.OK, postOk.StatusCode);
            var seen = Assert.Single(received);
            Assert.Equal("{\"id\":1,\"status\":\"failed\"}", seen.Body);
            Assert.Equal("TEST-CLOUD-TOKEN", seen.Token);

            var data = JsonNode.Parse(await (await SendAsync(client, HttpMethod.Get, "/api/local/data", server.LaunchToken)).Content.ReadAsStringAsync())!.AsObject();
            Assert.True(data["success"]!.GetValue<bool>());
            Assert.True(data["exists"]!.GetValue<bool>());
            Assert.Equal("TEST-DATA", data["data"]!["note"]!.GetValue<string>());
            Assert.Null(data["data"]!["_finance_credentials"]);

            File.Delete(dataFile);
            var absent = JsonNode.Parse(await (await SendAsync(client, HttpMethod.Get, "/api/local/data", server.LaunchToken)).Content.ReadAsStringAsync())!.AsObject();
            Assert.False(absent["exists"]!.GetValue<bool>());
            Assert.Null(absent["data"]);
            Assert.Equal("absent", absent["integrity"]!.GetValue<string>());
        }
        finally { try { Directory.Delete(dir, recursive: true); } catch (IOException) { } }
    }

    [Fact]
    public async Task File_preview_is_independent_binary_route_with_id_validation_and_never_enters_proxy_whitelist()
    {
        var dir = TempDir();
        try
        {
            var staticDir = CreateStatic(dir);
            var ledger = Path.Combine(dir, "external_prints.json");
            await using var upstream = await LocalHttpHost.StartAsync(new LocalHttpHostOptions { Port = 0 }, app =>
            {
                app.MapGet("/api/admin/file_preview/{id}", (HttpContext ctx, string id) =>
                {
                    if (id != "TEST-FILE-1") return Results.NotFound();
                    ctx.Response.Headers["X-Preview-Page"] = "2";
                    ctx.Response.Headers["X-Preview-Pages"] = "3";
                    return Results.Bytes(new byte[] { 1, 2, 3, 4 }, "image/jpeg");
                });
            });
            await using var server = await LocalSettlementServer.StartAsync(MakeOptions(dir, staticDir, ledger, "TEST-LAUNCH-TOKEN", upstream.BaseUrl, "TEST-CLOUD-TOKEN"));
            using var client = new HttpClient { BaseAddress = new Uri(server.BaseUrl) };

            var ok = await SendAsync(client, HttpMethod.Get, "/api/local/file_preview/TEST-FILE-1?page=2", server.LaunchToken);
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
            Assert.Equal("image/jpeg", ok.Content.Headers.ContentType?.MediaType);
            Assert.Equal(new byte[] { 1, 2, 3, 4 }, await ok.Content.ReadAsByteArrayAsync());
            Assert.Equal("2", ok.Headers.GetValues("X-Preview-Page").Single());
            Assert.Equal("3", ok.Headers.GetValues("X-Preview-Pages").Single());
            Assert.NotEqual("", SettlementProxyPolicy.Normalize("/api/proxy/admin/file_preview/TEST-FILE-1").Code);
            var noToken = await SendAsync(client, HttpMethod.Get, "/api/local/file_preview/TEST-FILE-1", null);
            Assert.Equal(HttpStatusCode.Forbidden, noToken.StatusCode);
        }
        finally { try { Directory.Delete(dir, recursive: true); } catch (IOException) { } }
    }

    [Fact]
    public void Effective_pages_and_sheets_use_single_core_truth_for_ranges_simplex_and_copies()
    {
        Assert.Equal(3, SettlementMath.EffectivePages("1-2,4", 5));
        Assert.Equal(5, SettlementMath.EffectivePages("bad-range", 5));
        Assert.Equal(5, SettlementMath.EffectivePages("", 5));
        Assert.Equal((4, 2), SettlementMath.FileSheets(4, "on"));
        Assert.Equal((5, 3), SettlementMath.FileSheets(5, "on"));
        Assert.Equal((5, 5), SettlementMath.FileSheets(5, "off"));
        Assert.Equal((6, 4), SettlementMath.FileSheets(6, "on", "", "1,6")); // 2..5 两对双面 + 1,6 两张单面
        Assert.Equal((3, 2), SettlementMath.FileSheets(5, "on", "1-2,4")); // 3 页=1 对双面向 + 1 张单面向
        Assert.Equal((5, 5), SettlementMath.FileSheets(5, "on", "", "1-5")); // 全部封面单独打印=全单面
    }
}
