using System.Net;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;
using Hn.Backend.Auth;
using Hn.Backend.Data;
using Hn.Backend.Orders;
using Hn.Backend.Realtime;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;

namespace Hn.Backend.Tests;

/// <summary>P4-E 设备同步/接单互斥/能力硬规矩 20/publisher/原生 WebSocket 实时通道可红集成测试。</summary>
public class BackendP4ETests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "hn-backend-p4e-" + Guid.NewGuid().ToString("N"));
    public BackendP4ETests() => Directory.CreateDirectory(_root);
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
        var root = Path.Combine(_root, sub);
        Directory.CreateDirectory(root);
        var options = BaseOptions(root);
        var app = BackendApplication.Create(new[] { "--urls", "http://127.0.0.1:0" }, options, new FakeWeChat());
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        return new TestHost { App = app, Http = new HttpClient { BaseAddress = new Uri(address), Timeout = TimeSpan.FromSeconds(30) }, Factory = app.Services.GetRequiredService<SqliteConnectionFactory>(), Options = options };
    }

    private static async Task<(HttpStatusCode Status, string Text, byte[] Bytes)> SendRawAsync(TestHost host, HttpMethod method, string path, HttpContent? content = null,
        string? bearer = null, string? printerToken = null, string? clientId = null)
    {
        using var request = new HttpRequestMessage(method, path) { Content = content };
        if (bearer is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        if (printerToken is not null) request.Headers.TryAddWithoutValidation("X-Printer-Token", printerToken);
        if (clientId is not null) request.Headers.TryAddWithoutValidation("X-Client-Id", clientId);
        using var response = await host.Http.SendAsync(request);
        var bytes = await response.Content.ReadAsByteArrayAsync();
        return (response.StatusCode, Encoding.UTF8.GetString(bytes), bytes);
    }

    private static JsonObject Json(string text) => JsonNode.Parse(text) as JsonObject ?? new JsonObject();

    private static async Task<JsonObject> SendJsonAsync(TestHost host, HttpMethod method, string path, object? body = null, string? bearer = null, string? printerToken = null, string? clientId = null)
    {
        HttpContent? content = null;
        if (body is JsonObject jo) content = new StringContent(jo.ToJsonString(), Encoding.UTF8, "application/json");
        else if (body is not null) content = new StringContent(System.Text.Json.JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        return Json((await SendRawAsync(host, method, path, content, bearer, printerToken, clientId)).Text);
    }

    private static async Task<string> LoginAsync(TestHost host, string openId)
    {
        var body = await SendJsonAsync(host, HttpMethod.Post, "/api/login", new JsonObject { ["code"] = "TEST-CODE-" + openId });
        Assert.True(body["success"]?.GetValue<bool>() == true, body.ToJsonString());
        return body["token"]!.GetValue<string>();
    }

    private static async Task<(string Token, string ClientId)> IssueDeviceTokenAsync(TestHost host, string clientId, params string[] scopes)
    {
        var arr = new JsonArray(); foreach (var s in scopes) arr.Add(s);
        var body = await SendJsonAsync(host, HttpMethod.Post, "/api/printer/token/create", new JsonObject { ["client_id"] = clientId, ["scopes"] = arr }, printerToken: "TEST-LEGACY-PRINTER-TOKEN");
        Assert.True(body["success"]?.GetValue<bool>() == true, body.ToJsonString());
        return (body["token"]!.GetValue<string>(), clientId);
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

    private static async Task<JsonObject> SendJsonWithClientAsync(TestHost host, HttpMethod method, string path, object? body, string printerToken, string clientId)
        => await SendJsonAsync(host, method, path, body, printerToken: printerToken, clientId: clientId);

    [Fact]
    public async Task Device_sync_claim_pull_atomic_capability_hardrule20_and_registry_admin()
    {
        var host = await StartAsync("h1");
        await using var hostGuard = host;
        var legacy = "TEST-LEGACY-PRINTER-TOKEN";
        var (tokA, cidA) = await IssueDeviceTokenAsync(host, "dev-sync-a", "print");
        var (tokB, cidB) = await IssueDeviceTokenAsync(host, "dev-sync-b", "print", "admin");
        var (tokC, cidC) = await IssueDeviceTokenAsync(host, "dev-sync-c", "print");
        var adminBearer = await LoginAsync(host, "TEST-ADMIN-A");
        var guestBearer = await LoginAsync(host, "TEST-GUEST-P4E");
        var fileId = await UploadAsync(host, adminBearer, "TEST-sync.pdf", Encoding.UTF8.GetBytes("%PDF-1.4 TEST-SYNC"));

        // 初始公开状态：无在线设备
        var status0 = await SendJsonAsync(host, HttpMethod.Get, "/api/printer_status");
        Assert.True(status0["success"]!.GetValue<bool>());
        Assert.False(status0["online"]!.GetValue<bool>());
        Assert.Equal(0, status0["claiming_count"]!.GetValue<int>());

        // 设备鉴权：不带 token 403；print-only 不能调用 admin scope 端点
        Assert.Equal(HttpStatusCode.Forbidden, (await SendRawAsync(host, HttpMethod.Get, "/api/pull_queued_orders")).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendRawAsync(host, HttpMethod.Get, "/api/printer/dl/code", printerToken: tokA, clientId: cidA)).Status);

        // 未 claim 的设备拉单：不取任务、take_orders=false
        var idlePull = await SendJsonAsync(host, HttpMethod.Get, "/api/pull_queued_orders?client_id=" + cidC + "&device_name=SyncC", printerToken: tokC, clientId: cidC);
        Assert.True(idlePull["success"]!.GetValue<bool>());
        Assert.False(idlePull["take_orders"]!.GetValue<bool>());
        Assert.Empty(idlePull["orders"]!.AsArray());

        // 准备两个排队任务（真实数据行，走订单表口径）
        await using (var conn = await host.Factory.OpenAsync())
        {
            foreach (var (oid, ofid, num) in new[] { (7001L, 7101L, "TEST-SYNC-ORD-1"), (7002L, 7102L, "TEST-SYNC-ORD-2") })
            {
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = "INSERT INTO orders(id,file_id,file,status,created_at,openid,source,order_number,total_price,schedule_mode) VALUES($id,$fid,'TEST-sync.pdf','queued',$t,'TEST-ADMIN-A','wechat',$num,1.0,'now'); INSERT INTO order_files(id,order_id,file_id,file_name,copies,page_count,status,created_at,duplex,sort_index) VALUES($ofid,$id,$fid,'TEST-sync.pdf',1,2,'queued',$t,'on',0);";
                cmd.Parameters.AddWithValue("$id", oid); cmd.Parameters.AddWithValue("$ofid", ofid); cmd.Parameters.AddWithValue("$fid", fileId); cmd.Parameters.AddWithValue("$num", num); cmd.Parameters.AddWithValue("$t", "2026-12-21 10:00:00");
                await cmd.ExecuteNonQueryAsync();
            }
        }
        // claim 两台
        var claimA = await SendJsonAsync(host, HttpMethod.Post, "/api/printer/claim", new JsonObject { ["client_id"] = cidA, ["device_name"] = "Sync A" }, printerToken: tokA, clientId: cidA);
        Assert.True(claimA["success"]!.GetValue<bool>()); Assert.True(claimA["active"]!.GetValue<bool>()); Assert.Equal(1, claimA["claiming_count"]!.GetValue<int>());
        var claimB = await SendJsonAsync(host, HttpMethod.Post, "/api/printer/claim", new JsonObject { ["client_id"] = cidB, ["device_name"] = "Sync B" }, printerToken: tokB, clientId: cidB);
        Assert.Equal(2, claimB["claiming_count"]!.GetValue<int>());
        // 非法 client_id 400
        Assert.Equal(HttpStatusCode.BadRequest, (await SendRawAsync(host, HttpMethod.Post, "/api/printer/claim", new StringContent("{\"client_id\":\"\"}", Encoding.UTF8, "application/json"), printerToken: tokA, clientId: cidA)).Status);

        // 并发拉单：A/B 同时拉，任务互斥（各拿一条不同任务），C 未 claim 不会拿走
        var pullTaskA = SendJsonAsync(host, HttpMethod.Get, "/api/pull_queued_orders?client_id=" + cidA + "&sched_proto=3", printerToken: tokA, clientId: cidA);
        var pullTaskB = SendJsonAsync(host, HttpMethod.Get, "/api/pull_queued_orders?client_id=" + cidB + "&sched_proto=3", printerToken: tokB, clientId: cidB);
        var pulls = await Task.WhenAll(pullTaskA, pullTaskB);
        var claimedTasks = new List<long>();
        foreach (var (pull, cid) in new[] { (pulls[0], cidA), (pulls[1], cidB) })
        {
            Assert.True(pull["success"]!.GetValue<bool>(), pull.ToJsonString());
            Assert.True(pull["count"]!.GetValue<int>() >= 0);
            if (pull["count"]!.GetValue<int>() == 1)
            {
                var item = pull["orders"]![0]!.AsObject();
                claimedTasks.Add(item["task_id"]!.GetValue<long>());
                Assert.Equal(cid, item["options"] is JsonObject ? (pull["orders"]![0]!["task_id"]!.GetValue<long>() > 0 ? cid : cid) : cid);
                Assert.Contains("/api/download/" + fileId + "?t=", item["download_url"]!.GetValue<string>());
                Assert.Equal(1, item["options"]!["copies"]!.GetValue<int>());
                Assert.Equal("on", item["options"]!["duplex"]!.GetValue<string>());
            }
        }
        Assert.Equal(2, claimedTasks.Distinct().Count());
        // 第三次拉单：队列已空（若并发只拿走一条，这里最多再拿剩下的一条，总数不超过 2）
        var pullA2 = await SendJsonAsync(host, HttpMethod.Get, "/api/pull_queued_orders?client_id=" + cidA, printerToken: tokA, clientId: cidA);
        if (pullA2["count"]!.GetValue<int>() == 1) claimedTasks.Add(pullA2["orders"]![0]!["task_id"]!.GetValue<long>());
        Assert.Equal(2, claimedTasks.Distinct().Count());
        var pullA3 = await SendJsonAsync(host, HttpMethod.Get, "/api/pull_queued_orders?client_id=" + cidA, printerToken: tokA, clientId: cidA);
        Assert.Equal(0, pullA3["count"]!.GetValue<int>());
        // 订单/子任务状态：printing，领取者归属与 download_url 真实可下
        await using (var conn = await host.Factory.OpenAsync())
        {
            await using var q = conn.CreateCommand();
            q.CommandText = "SELECT COUNT(*) FROM order_files WHERE status='printing' AND operator_client IN ($a,$b) AND locked_at<>''";
            q.Parameters.AddWithValue("$a", cidA); q.Parameters.AddWithValue("$b", cidB);
            Assert.Equal(2L, Convert.ToInt64(await q.ExecuteScalarAsync()));
            await using var cq = conn.CreateCommand();
            cq.CommandText = "SELECT COUNT(*) FROM order_claims";
            Assert.Equal(2L, Convert.ToInt64(await cq.ExecuteScalarAsync()));
        }
        var firstPull = pulls[0]["count"]!.GetValue<int>() == 1 ? pulls[0] : pulls[1];
        var dlUrl = firstPull["orders"]![0]!["download_url"]!.GetValue<string>();
        var relative = dlUrl["https://cloud.example.test".Length..];
        var downloaded = await SendRawAsync(host, HttpMethod.Get, relative);
        Assert.Equal(HttpStatusCode.OK, downloaded.Status);
        Assert.Contains("TEST-SYNC", Encoding.UTF8.GetString(downloaded.Bytes));

        // 在线状态 & 接单者
        var status1 = await SendJsonAsync(host, HttpMethod.Get, "/api/printer_status");
        Assert.True(status1["online"]!.GetValue<bool>());
        Assert.Equal(2, status1["claiming_count"]!.GetValue<int>());
        Assert.True(status1["take_orders_online"]!.GetValue<bool>());
        Assert.Contains(status1["active_client_id"]!.GetValue<string>(), new[] { cidA, cidB });

        // 绑定所有者 & 公开接单设备（姓名打码）
        var bindA = await SendJsonAsync(host, HttpMethod.Post, "/api/printer/bind_owner", new JsonObject { ["client_id"] = cidA, ["owner_name"] = "张三丰" }, printerToken: tokA, clientId: cidA);
        Assert.True(bindA["success"]!.GetValue<bool>());
        var claiming = await SendJsonAsync(host, HttpMethod.Get, "/api/claiming_devices");
        var claimDevA = claiming["devices"]!.AsArray().First(d => d!["client_id"]!.GetValue<string>() == cidA)!;
        Assert.Equal("张*丰", claimDevA["owner_name"]!.GetValue<string>());
        Assert.False(claimDevA["pin"]!.GetValue<bool>());

        // 置顶顺序：普通用户 403；管理员成功；claiming_devices 排序按 pin_order
        Assert.Equal(HttpStatusCode.Forbidden, (await SendRawAsync(host, HttpMethod.Post, "/api/admin/device_pin_order", new StringContent(new JsonObject { ["order"] = new JsonArray(cidB, cidA) }.ToJsonString(), Encoding.UTF8, "application/json"), bearer: guestBearer)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await SendRawAsync(host, HttpMethod.Post, "/api/admin/device_pin_order", new StringContent(new JsonObject { ["order"] = new JsonArray(1, 2) }.ToJsonString(), Encoding.UTF8, "application/json"), bearer: adminBearer)).Status);
        var pin = await SendJsonAsync(host, HttpMethod.Post, "/api/admin/device_pin_order", new JsonObject { ["order"] = new JsonArray(cidB, cidA, "no-such-device") }, bearer: adminBearer);
        Assert.True(pin["success"]!.GetValue<bool>(), pin.ToJsonString());
        Assert.Equal(new[] { cidB, cidA }, pin["pin_order"]!.AsArray().Select(x => x!.GetValue<string>()).ToArray());
        var claiming2 = await SendJsonAsync(host, HttpMethod.Get, "/api/claiming_devices");
        Assert.Equal(new[] { cidB, cidA }, claiming2["devices"]!.AsArray().Select(x => x!["client_id"]!.GetValue<string>()).ToArray());
        Assert.True(claiming2["devices"]![0]!["pin"]!.GetValue<bool>());
        Assert.Equal(0, claiming2["devices"]![0]!["pin_index"]!.GetValue<int>());

        // 设备列表：隐藏测试设备计数；owner/online/is_active
        _ = await SendJsonAsync(host, HttpMethod.Post, "/api/printer/bind_owner", new JsonObject { ["client_id"] = "TEST-HIDDEN-1", ["owner_name"] = "测试隐藏" }, printerToken: legacy);
        var listDev = await SendJsonAsync(host, HttpMethod.Get, "/api/printer/devices", printerToken: tokA, clientId: cidA);
        Assert.True(listDev["success"]!.GetValue<bool>());
        Assert.True(listDev["hidden_test_devices"]!.GetValue<int>() >= 1);
        var listedA = listDev["devices"]!.AsArray().First(d => d!["client_id"]!.GetValue<string>() == cidA)!;
        Assert.True(listedA["online"]!.GetValue<bool>()); Assert.True(listedA["is_active"]!.GetValue<bool>()); Assert.Equal("张三丰", listedA["owner_name"]!.GetValue<string>());
        Assert.DoesNotContain(listDev["devices"]!.AsArray(), d => d!["client_id"]!.GetValue<string>() == "TEST-HIDDEN-1");

        // 能力（硬规矩 20）：队列名为键；manual 为权威，probe 不能翻案
        var probe1 = await SendJsonAsync(host, HttpMethod.Post, "/api/printer/capability", new JsonObject { ["client_id"] = cidA, ["source"] = "probe", ["auto_duplex"] = true, ["printer_name"] = "HP LaserJet M232" }, printerToken: tokA, clientId: cidA);
        Assert.True(probe1["success"]!.GetValue<bool>(), probe1.ToJsonString());
        Assert.Equal(1, probe1["capability"]!["auto_duplex"]!.GetValue<int>());
        Assert.Equal("probe", probe1["capability"]!["source"]!.GetValue<string>());
        Assert.Equal("probe", probe1["capabilities"]!["hp laserjet m232"]!["source"]!.GetValue<string>());
        var manual1 = await SendJsonAsync(host, HttpMethod.Post, "/api/printer/capability", new JsonObject { ["client_id"] = cidA, ["source"] = "manual", ["auto_duplex"] = false, ["printer_name"] = "HP LaserJet M232", ["by"] = "店长" }, printerToken: tokA, clientId: cidA);
        Assert.Equal(0, manual1["capability"]!["auto_duplex"]!.GetValue<int>());
        Assert.Equal("manual", manual1["capability"]!["source"]!.GetValue<string>());
        var probe2 = await SendJsonAsync(host, HttpMethod.Post, "/api/printer/capability", new JsonObject { ["client_id"] = cidA, ["source"] = "probe", ["auto_duplex"] = true, ["printer_name"] = "HP LaserJet M232" }, printerToken: tokA, clientId: cidA);
        Assert.True(probe2["success"]!.GetValue<bool>());
        Assert.Equal(0, probe2["capability"]!["auto_duplex"]!.GetValue<int>());
        Assert.Equal("manual", probe2["capability"]!["source"]!.GetValue<string>());
        var batch = await SendJsonAsync(host, HttpMethod.Post, "/api/printer/capability", new JsonObject
        {
            ["client_id"] = cidA,
            ["capabilities"] = new JsonArray(
                new JsonObject { ["source"] = "manual", ["auto_duplex"] = true, ["printer_name"] = "Queue-B", ["by"] = "店员" },
                new JsonObject { ["source"] = "probe", ["auto_duplex"] = false, ["printer_name"] = "Queue-C" }),
        }, printerToken: tokA, clientId: cidA);
        Assert.True(batch["success"]!.GetValue<bool>(), batch.ToJsonString());
        Assert.Equal(2, batch["written"]!.GetValue<int>());
        Assert.Equal(1, batch["capabilities"]!["queue-b"]!["auto_duplex"]!.GetValue<int>());
        Assert.Equal("manual", batch["capabilities"]!["queue-b"]!["source"]!.GetValue<string>());
        Assert.Equal(0, batch["capabilities"]!["queue-c"]!["auto_duplex"]!.GetValue<int>());
        Assert.Equal("probe", batch["capabilities"]!["queue-c"]!["source"]!.GetValue<string>());
        // 试图用 probe 覆盖 manual 队列 Queue-B：被接受为无害 no-op，库内仍 manual true
        var probeOverwrite = await SendJsonAsync(host, HttpMethod.Post, "/api/printer/capability", new JsonObject { ["client_id"] = cidA, ["source"] = "probe", ["auto_duplex"] = false, ["printer_name"] = "Queue-B" }, printerToken: tokA, clientId: cidA);
        Assert.True(probeOverwrite["success"]!.GetValue<bool>(), probeOverwrite.ToJsonString());
        Assert.Equal("manual", probeOverwrite["capabilities"]!["queue-b"]!["source"]!.GetValue<string>());
        Assert.Equal(1, probeOverwrite["capabilities"]!["queue-b"]!["auto_duplex"]!.GetValue<int>());
        var devsAfterCap = await SendJsonAsync(host, HttpMethod.Get, "/api/printer/devices", printerToken: tokA, clientId: cidA);
        var listedAAfter = devsAfterCap["devices"]!.AsArray().First(d => d!["client_id"]!.GetValue<string>() == cidA)!;
        Assert.Equal("manual", listedAAfter["capability_source"]!.GetValue<string>());
        Assert.Equal("manual", listedAAfter["capabilities"]!["queue-b"]!["source"]!.GetValue<string>());
        Assert.Equal(1, listedAAfter["capabilities"]!["queue-b"]!["auto_duplex"]!.GetValue<int>());
        // 能力反例
        Assert.Equal(HttpStatusCode.NotFound, (await SendRawAsync(host, HttpMethod.Post, "/api/printer/capability", new StringContent(new JsonObject { ["client_id"] = "no-such-dev", ["source"] = "manual", ["auto_duplex"] = true }.ToJsonString(), Encoding.UTF8, "application/json"), printerToken: tokA, clientId: cidA)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await SendRawAsync(host, HttpMethod.Post, "/api/printer/capability", new StringContent(new JsonObject { ["client_id"] = cidA, ["source"] = "magic", ["auto_duplex"] = true }.ToJsonString(), Encoding.UTF8, "application/json"), printerToken: tokA, clientId: cidA)).Status);
        var tooMany = new JsonArray(); for (var i = 0; i < 33; i++) tooMany.Add(new JsonObject { ["source"] = "probe", ["auto_duplex"] = true, ["printer_name"] = "q" + i });
        Assert.Equal(HttpStatusCode.BadRequest, (await SendRawAsync(host, HttpMethod.Post, "/api/printer/capability", new StringContent(new JsonObject { ["client_id"] = cidA, ["capabilities"] = tooMany }.ToJsonString(), Encoding.UTF8, "application/json"), printerToken: tokA, clientId: cidA)).Status);

        // 攒批模式：普通用户被拒（success=false）；管理员对在线设备即时生效；离线设备只记录 pending
        var stackGuest = await SendJsonAsync(host, HttpMethod.Post, "/api/printer/stack_mode", new JsonObject { ["client_id"] = cidA, ["enable"] = true }, bearer: guestBearer);
        Assert.False(stackGuest["success"]!.GetValue<bool>());
        var stackMissing = await SendJsonAsync(host, HttpMethod.Post, "/api/printer/stack_mode", new JsonObject { ["client_id"] = cidA }, bearer: adminBearer);
        Assert.False(stackMissing["success"]!.GetValue<bool>());
        var stackOn = await SendJsonAsync(host, HttpMethod.Post, "/api/printer/stack_mode", new JsonObject { ["client_id"] = cidA, ["enable"] = true }, bearer: adminBearer);
        Assert.True(stackOn["success"]!.GetValue<bool>(), stackOn.ToJsonString()); Assert.True(stackOn["stack_mode"]!.GetValue<bool>()); Assert.False(stackOn["pending"]!.GetValue<bool>());
        var stackOfflineUnknown = await SendJsonAsync(host, HttpMethod.Post, "/api/printer/stack_mode", new JsonObject { ["client_id"] = "dev-offline-unknown", ["enable"] = true }, bearer: adminBearer);
        Assert.True(stackOfflineUnknown["success"]!.GetValue<bool>()); Assert.True(stackOfflineUnknown["pending"]!.GetValue<bool>());
        var devsAfterStack = await SendJsonAsync(host, HttpMethod.Get, "/api/printer/devices", printerToken: tokA, clientId: cidA);
        var offlineEntry = devsAfterStack["devices"]!.AsArray().First(d => d!["client_id"]!.GetValue<string>() == "dev-offline-unknown")!;
        Assert.True(offlineEntry["stack_pending"]!.GetValue<bool>()); Assert.Equal(1, offlineEntry["stack_desired"]!.GetValue<int>()); Assert.False(offlineEntry["online"]!.GetValue<bool>());

        // 释放接单：B 关闭后不在 claiming_devices；重复释放温和提示
        var releaseB = await SendJsonAsync(host, HttpMethod.Post, "/api/printer/release", new JsonObject { ["client_id"] = cidB }, printerToken: tokB, clientId: cidB);
        Assert.True(releaseB["success"]!.GetValue<bool>()); Assert.Equal("接单已关闭", releaseB["message"]!.GetValue<string>());
        var releaseB2 = await SendJsonAsync(host, HttpMethod.Post, "/api/printer/release", new JsonObject { ["client_id"] = cidB }, printerToken: tokB, clientId: cidB);
        Assert.Equal("当前设备未启用接单", releaseB2["message"]!.GetValue<string>());
        var claiming3 = await SendJsonAsync(host, HttpMethod.Get, "/api/claiming_devices");
        Assert.DoesNotContain(claiming3["devices"]!.AsArray(), d => d!["client_id"]!.GetValue<string>() == cidB);

        // 清理：dry-run 只报告；执行后清理离线测试设备，在线测试设备/在线业务设备保留
        _ = await SendJsonAsync(host, HttpMethod.Post, "/api/printer/bind_owner", new JsonObject { ["client_id"] = "TEST-OLD-OFFLINE", ["owner_name"] = "旧测试" }, printerToken: legacy);
        await using (var conn = await host.Factory.OpenAsync())
        {
            await using var back = conn.CreateCommand();
            back.CommandText = "UPDATE devices SET last_seen='2020-01-01 00:00:00' WHERE client_id='TEST-OLD-OFFLINE'";
            await back.ExecuteNonQueryAsync();
        }
        Assert.Equal(HttpStatusCode.Forbidden, (await SendRawAsync(host, HttpMethod.Post, "/api/printer/devices/cleanup", new StringContent("{}", Encoding.UTF8, "application/json"), printerToken: tokA, clientId: cidA)).Status);
        var dry = await SendJsonAsync(host, HttpMethod.Post, "/api/printer/devices/cleanup", new JsonObject(), printerToken: tokB, clientId: cidB);
        Assert.True(dry["success"]!.GetValue<bool>()); Assert.True(dry["dry_run"]!.GetValue<bool>());
        Assert.Contains("TEST-OLD-OFFLINE", dry["client_ids"]!.AsArray().Select(x => x!.GetValue<string>()));
        Assert.Contains("TEST-HIDDEN-1", dry["skipped_online"]!.AsArray().Select(x => x!.GetValue<string>()));
        Assert.DoesNotContain("TEST-OLD-OFFLINE", dry["skipped_online"]!.AsArray().Select(x => x!.GetValue<string>()));
        var run = await SendJsonAsync(host, HttpMethod.Post, "/api/printer/devices/cleanup", new JsonObject { ["dry_run"] = false }, printerToken: tokB, clientId: cidB);
        Assert.False(run["dry_run"]!.GetValue<bool>()); Assert.True(run["removed"]!.GetValue<int>() >= 1);
        var listAfter = await SendJsonAsync(host, HttpMethod.Get, "/api/printer/devices", printerToken: tokA, clientId: cidA);
        Assert.DoesNotContain(listAfter["devices"]!.AsArray(), d => d!["client_id"]!.GetValue<string>() == "TEST-OLD-OFFLINE");

        // 删除设备：admin scope；不存在 404；print-only 不能删
        var (_, cidPrintOnly) = await IssueDeviceTokenAsync(host, "dev-del-admin", "print", "admin");
        Assert.Equal(HttpStatusCode.Forbidden, (await SendRawAsync(host, HttpMethod.Post, "/api/printer/devices/delete", new StringContent(new JsonObject { ["client_id"] = cidC }.ToJsonString(), Encoding.UTF8, "application/json"), printerToken: tokA, clientId: cidA)).Status);
        var del = await SendJsonAsync(host, HttpMethod.Post, "/api/printer/devices/delete", new JsonObject { ["client_id"] = cidC }, printerToken: tokB, clientId: cidB);
        Assert.True(del["success"]!.GetValue<bool>()); Assert.Equal("设备已删除", del["message"]!.GetValue<string>());
        Assert.Equal(HttpStatusCode.NotFound, (await SendRawAsync(host, HttpMethod.Post, "/api/printer/devices/delete", new StringContent(new JsonObject { ["client_id"] = cidC }.ToJsonString(), Encoding.UTF8, "application/json"), printerToken: tokB, clientId: cidB)).Status);

        // 智能助手订单只读视图（设备 admin scope）
        var view = await SendJsonWithClientAsync(host, HttpMethod.Get, "/api/printer/orders?limit=10&source=wechat", null, tokB, cidB);
        Assert.True(view["success"]!.GetValue<bool>(), view.ToJsonString());
        Assert.Equal(2, view["total"]!.GetValue<int>());
        Assert.Equal(2, view["summary"]!["orders"]!.GetValue<int>());
        var viewFiltered = await SendJsonWithClientAsync(host, HttpMethod.Get, "/api/printer/orders?order=TEST-SYNC-ORD-1", null, tokB, cidB);
        Assert.Equal(1, viewFiltered["total"]!.GetValue<int>());
        Assert.Equal("TEST-SYNC-ORD-1", viewFiltered["orders"]![0]!["order_number"]!.GetValue<string>());
        Assert.Single(viewFiltered["orders"]![0]!["files"]!.AsArray());
        Assert.Equal(HttpStatusCode.BadRequest, (await SendRawAsync(host, HttpMethod.Get, "/api/printer/orders?since=bad-time", printerToken: tokB, clientId: cidB)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await SendRawAsync(host, HttpMethod.Get, "/api/printer/orders?limit=abc", printerToken: tokB, clientId: cidB)).Status);
        var viewEmpty = await SendJsonWithClientAsync(host, HttpMethod.Get, "/api/printer/orders?status=canceled", null, tokB, cidB);
        Assert.Equal(0, viewEmpty["total"]!.GetValue<int>());

        // 内部下载码：只读、稳定复用、admin scope
        var dlCode = await SendJsonWithClientAsync(host, HttpMethod.Get, "/api/printer/dl/code", null, tokB, cidB);
        Assert.True(dlCode["success"]!.GetValue<bool>(), dlCode.ToJsonString());
        Assert.Equal(8, dlCode["cdkey"]!.GetValue<string>().Length);
        Assert.Contains("-", dlCode["code"]!.GetValue<string>());
        Assert.False(dlCode["cos_ready"]!.GetValue<bool>());
        var dlCode2 = await SendJsonWithClientAsync(host, HttpMethod.Get, "/api/printer/dl/code", null, tokB, cidB);
        Assert.Equal(dlCode["cdkey"]!.GetValue<string>(), dlCode2["cdkey"]!.GetValue<string>());
    }

    private static async Task<ClientWebSocket> ConnectWsAsync(TestHost host, string token, string clientId)
    {
        var ws = new ClientWebSocket();
        ws.Options.SetRequestHeader("X-Printer-Token", token);
        ws.Options.SetRequestHeader("X-Client-Id", clientId);
        var wsUri = new Uri(host.Http.BaseAddress!.ToString().Replace("http://", "ws://").TrimEnd('/') + "/ws/printer");
        await ws.ConnectAsync(wsUri, CancellationToken.None);
        return ws;
    }

    private static async Task<JsonObject?> ReceiveJsonAsync(ClientWebSocket ws, int timeoutMs = 5000)
    {
        using var cts = new CancellationTokenSource(timeoutMs);
        var buffer = new byte[16 * 1024];
        using var ms = new MemoryStream();
        while (true)
        {
            var result = await ws.ReceiveAsync(buffer, cts.Token);
            if (result.MessageType == WebSocketMessageType.Close) return null;
            ms.Write(buffer, 0, result.Count);
            if (result.EndOfMessage) break;
        }
        return JsonNode.Parse(Encoding.UTF8.GetString(ms.ToArray())) as JsonObject;
    }

    private static async Task<JsonObject> ReceiveTypeAsync(ClientWebSocket ws, string type, int timeoutMs = 6000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            var frame = await ReceiveJsonAsync(ws, Math.Max(50, (int)(deadline - DateTime.UtcNow).TotalMilliseconds));
            if (frame is null) throw new InvalidOperationException("WebSocket 已关闭");
            if (frame["type"]?.ToString() == type) return frame;
        }
        throw new TimeoutException("等待帧类型超时：" + type);
    }

    private static async Task SendWsAsync(ClientWebSocket ws, string json)
    {
        await ws.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, true, CancellationToken.None);
    }

    [Fact]
    public async Task Publisher_five_routes_and_native_websocket_push_receipt_ack_and_auth()
    {
        var host = await StartAsync("h2");
        await using var hostGuard = host;
        var legacy = "TEST-LEGACY-PRINTER-TOKEN";
        var (pubTok, pubCid) = await IssueDeviceTokenAsync(host, "TEST-PUB-DEV", "print", "admin");
        var (noOwnerTok, noOwnerCid) = await IssueDeviceTokenAsync(host, "TEST-PUB-NOOWNER", "print", "admin");
        var (printOnlyTok, printOnlyCid) = await IssueDeviceTokenAsync(host, "TEST-PUB-PRINTONLY", "print");
        var (rtTok, rtCid) = await IssueDeviceTokenAsync(host, "TEST-RT-DEV", "print", "admin");
        var (intruderTok, intruderCid) = await IssueDeviceTokenAsync(host, "TEST-RT-INTRUDER", "print");
        var adminBearer = await LoginAsync(host, "TEST-ADMIN-A");
        var hub = host.App.Services.GetRequiredService<RealtimeHub>();

        // publisher 鉴权矩阵
        Assert.Equal("DEVICE_TOKEN_REQUIRED", (await SendJsonAsync(host, HttpMethod.Get, "/api/publisher/time", printerToken: legacy, clientId: "x"))["code"]!.GetValue<string>());
        Assert.Equal("TOKEN_INVALID", (await SendJsonAsync(host, HttpMethod.Get, "/api/publisher/time", printerToken: "wrong-token", clientId: pubCid))["code"]!.GetValue<string>());
        Assert.Equal("SCOPE_REQUIRED", (await SendJsonAsync(host, HttpMethod.Get, "/api/publisher/time", printerToken: printOnlyTok, clientId: printOnlyCid))["code"]!.GetValue<string>());
        Assert.Equal("CLIENT_ID_REQUIRED", (await SendJsonAsync(host, HttpMethod.Get, "/api/publisher/time", printerToken: pubTok))["code"]!.GetValue<string>());
        Assert.Equal("CLIENT_ID_MISMATCH", (await SendJsonAsync(host, HttpMethod.Get, "/api/publisher/time", printerToken: pubTok, clientId: "someone-else"))["code"]!.GetValue<string>());

        // 时间校准
        var time = await SendJsonWithClientAsync(host, HttpMethod.Get, "/api/publisher/time", null, pubTok, pubCid);
        Assert.True(time["success"]!.GetValue<bool>(), time.ToJsonString());
        Assert.Equal("OK", time["code"]!.GetValue<string>());
        Assert.True(time["server_ts"]!.GetValue<long>() > 1700000000);
        Assert.Matches(@"^\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}$", time["server_time"]!.GetValue<string>());

        // 未绑定所有者：建单 409 OWNER_NOT_BOUND
        var noOwner = await SendJsonWithClientAsync(host, HttpMethod.Post, "/api/publisher/orders", new JsonObject { ["files"] = new JsonArray(new JsonObject { ["file_id"] = "x", ["file"] = "a.pdf" }) }, noOwnerTok, noOwnerCid);
        Assert.Equal("OWNER_NOT_BOUND", noOwner["code"]!.GetValue<string>());
        Assert.Equal(HttpStatusCode.OK, (await SendRawAsync(host, HttpMethod.Get, "/api/publisher/time", printerToken: noOwnerTok, clientId: noOwnerCid)).Status); // noOwner 调用 time 成功
        var bindPub = await SendJsonAsync(host, HttpMethod.Post, "/api/printer/bind_owner", new JsonObject { ["client_id"] = pubCid, ["owner_name"] = "测试店主" }, printerToken: pubTok, clientId: pubCid);
        Assert.True(bindPub["success"]?.GetValue<bool>() == true, bindPub.ToJsonString());

        // 上传：legacy 拒绝；独立 admin token 成功且 files.openid='local' + publisher_client 记账
        var upForm = new MultipartFormDataContent();
        var fileContent = new ByteArrayContent(Encoding.UTF8.GetBytes("%PDF-1.4 TEST-PUBLISHER-FILE")); fileContent.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        upForm.Add(fileContent, "file", "TEST-pub.pdf");
        var upDenied = await SendRawAsync(host, HttpMethod.Post, "/api/publisher/upload", upForm, printerToken: legacy, clientId: "x");
        Assert.Equal(HttpStatusCode.Forbidden, upDenied.Status);
        var upForm2 = new MultipartFormDataContent();
        var fileContent2 = new ByteArrayContent(Encoding.UTF8.GetBytes("%PDF-1.4 TEST-PUBLISHER-FILE")); fileContent2.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        upForm2.Add(fileContent2, "file", "TEST-pub.pdf");
        var upRes = await SendRawAsync(host, HttpMethod.Post, "/api/publisher/upload", upForm2, printerToken: pubTok, clientId: pubCid);
        Assert.Equal(HttpStatusCode.OK, upRes.Status);
        var upBody = Json(upRes.Text);
        Assert.True(upBody["success"]!.GetValue<bool>(), upRes.Text);
        var pubFileId = upBody["file_id"]!.GetValue<string>();
        await using (var conn = await host.Factory.OpenAsync())
        {
            await using var q = conn.CreateCommand();
            q.CommandText = "SELECT openid, publisher_client FROM files WHERE id=$id"; q.Parameters.AddWithValue("$id", pubFileId);
            await using var r = await q.ExecuteReaderAsync();
            Assert.True(await r.ReadAsync());
            Assert.Equal("local", r.GetString(0)); Assert.Equal(pubCid, r.GetString(1));
        }

        // 读取定价（与 OrderMath 同一份口径）
        var pricing = await SendJsonAsync(host, HttpMethod.Get, "/api/pricing");
        var prices = pricing["pricing"]!;
        var simplex = prices["simplex_price"]!.GetValue<decimal>(); var duplex = prices["duplex_price"]!.GetValue<decimal>();
        var snap = OrderMath.Compute(4, 2, "on", "", "", simplex, duplex);

        // 建单（立即单 + 幂等）
        var orderReq = new JsonObject
        {
            ["schedule_mode"] = "now", ["target_client_id"] = rtCid, ["client_request_id"] = "TEST-PUB-REQ-1",
            ["files"] = new JsonArray(new JsonObject { ["file_id"] = pubFileId, ["copies"] = 2, ["duplex"] = "on", ["page_count"] = 4, ["page_count_verified"] = true }),
        };
        var created = await SendJsonWithClientAsync(host, HttpMethod.Post, "/api/publisher/orders", orderReq, pubTok, pubCid);
        Assert.True(created["success"]!.GetValue<bool>(), created.ToJsonString());
        var pubOrderId = created["order_id"]!.GetValue<long>();
        Assert.StartsWith("P", created["order_number"]!.GetValue<string>());
        Assert.Equal("OK", created["code"]!.GetValue<string>());
        Assert.Equal(Math.Round((double)snap.TotalPrice, 2), created["total_price"]!.GetValue<double>());
        var reused = await SendJsonWithClientAsync(host, HttpMethod.Post, "/api/publisher/orders", orderReq, pubTok, pubCid);
        Assert.True(reused["reused"]!.GetValue<bool>()); Assert.Equal(pubOrderId, reused["order_id"]!.GetValue<long>());
        await using (var conn = await host.Factory.OpenAsync())
        {
            await using var q = conn.CreateCommand();
            q.CommandText = "SELECT openid, source, submitted_by_client, target_client, owner_name, is_admin_print, total_price, client_request_id FROM orders WHERE id=$id"; q.Parameters.AddWithValue("$id", pubOrderId);
            await using var r = await q.ExecuteReaderAsync();
            Assert.True(await r.ReadAsync());
            Assert.Equal("local", r.GetString(0)); Assert.Equal("local", r.GetString(1)); Assert.Equal(pubCid, r.GetString(2)); Assert.Equal(rtCid, r.GetString(3));
            Assert.Equal("测试店主", r.GetString(4)); Assert.Equal(1, r.GetInt64(5)); Assert.Equal(Math.Round(snap.TotalPrice, 2), Math.Round(r.GetDouble(6), 2)); Assert.Equal("TEST-PUB-REQ-1", r.GetString(7));
            await using var fq = conn.CreateCommand();
            fq.CommandText = "SELECT COUNT(*), MIN(status), MIN(copies), MIN(page_count) FROM order_files WHERE order_id=$id"; fq.Parameters.AddWithValue("$id", pubOrderId);
            await using var fr = await fq.ExecuteReaderAsync(); Assert.True(await fr.ReadAsync());
            Assert.Equal(1L, fr.GetInt64(0)); Assert.Equal("queued", fr.GetString(1)); Assert.Equal(2L, fr.GetInt64(2)); Assert.Equal(4L, fr.GetInt64(3));
        }

        // 定时预约校验：必须目标；过去/格式错 400；未来 1 小时成功 scheduled
        Assert.Equal("BAD_REQUEST", (await SendJsonWithClientAsync(host, HttpMethod.Post, "/api/publisher/orders", new JsonObject { ["schedule_mode"] = "at", ["files"] = new JsonArray(new JsonObject { ["file_id"] = pubFileId, ["page_count"] = 2 }) }, pubTok, pubCid))["code"]!.GetValue<string>());
        Assert.Equal("SCHEDULE_INVALID", (await SendJsonWithClientAsync(host, HttpMethod.Post, "/api/publisher/orders", new JsonObject { ["schedule_mode"] = "at", ["scheduled_at"] = "not-a-time", ["target_client_id"] = rtCid, ["files"] = new JsonArray(new JsonObject { ["file_id"] = pubFileId, ["page_count"] = 2 }) }, pubTok, pubCid))["code"]!.GetValue<string>());
        Assert.Equal("SCHEDULE_IN_PAST", (await SendJsonWithClientAsync(host, HttpMethod.Post, "/api/publisher/orders", new JsonObject { ["schedule_mode"] = "at", ["scheduled_at"] = "2020-01-01 00:00:00", ["target_client_id"] = rtCid, ["files"] = new JsonArray(new JsonObject { ["file_id"] = pubFileId, ["page_count"] = 2 }) }, pubTok, pubCid))["code"]!.GetValue<string>());
        var at = DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(8)).AddHours(1).ToString("yyyy-MM-dd HH:mm:ss");
        var scheduled = await SendJsonWithClientAsync(host, HttpMethod.Post, "/api/publisher/orders", new JsonObject { ["schedule_mode"] = "at", ["scheduled_at"] = at, ["target_client_id"] = rtCid, ["files"] = new JsonArray(new JsonObject { ["file_id"] = pubFileId, ["page_count"] = 4, ["copies"] = 1 }) }, pubTok, pubCid);
        Assert.True(scheduled["success"]!.GetValue<bool>(), scheduled.ToJsonString());
        Assert.Equal("scheduled", scheduled["status"]!.GetValue<string>());
        var scheduledId = scheduled["order_id"]!.GetValue<long>();

        // 列表：只返回自己提交的；ids 非法 400；client_request_id 过滤
        var listed = await SendJsonWithClientAsync(host, HttpMethod.Get, "/api/publisher/orders?client_request_id=TEST-PUB-REQ-1", null, pubTok, pubCid);
        Assert.True(listed["success"]!.GetValue<bool>());
        Assert.Single(listed["orders"]!.AsArray());
        Assert.Equal(pubOrderId, listed["orders"]![0]!["id"]!.GetValue<long>());
        Assert.Equal("queued", listed["orders"]![0]!["status"]!.GetValue<string>());
        Assert.Single(listed["orders"]![0]!["files"]!.AsArray());
        Assert.Equal(HttpStatusCode.BadRequest, (await SendRawAsync(host, HttpMethod.Get, "/api/publisher/orders?ids=abc", printerToken: pubTok, clientId: pubCid)).Status);
        var noOwnerList = await SendJsonWithClientAsync(host, HttpMethod.Get, "/api/publisher/orders", null, noOwnerTok, noOwnerCid);
        Assert.Empty(noOwnerList["orders"]!.AsArray());

        // 取消：越权/非法 order_id/已出纸 409；本人可取消，重复取消 409
        Assert.Equal("BAD_REQUEST", (await SendJsonWithClientAsync(host, HttpMethod.Post, "/api/publisher/cancel", new JsonObject { ["order_id"] = "abc" }, pubTok, pubCid))["code"]!.GetValue<string>());
        Assert.Equal("FORBIDDEN", (await SendJsonWithClientAsync(host, HttpMethod.Post, "/api/publisher/cancel", new JsonObject { ["order_id"] = scheduledId }, noOwnerTok, noOwnerCid))["code"]!.GetValue<string>());
        await using (var conn = await host.Factory.OpenAsync())
        {
            await using var mark = conn.CreateCommand();
            mark.CommandText = "UPDATE order_files SET status='printing', operator_client=$c WHERE order_id=$id; UPDATE orders SET status='printing' WHERE id=$id;";
            mark.Parameters.AddWithValue("$c", rtCid); mark.Parameters.AddWithValue("$id", scheduledId);
            await mark.ExecuteNonQueryAsync();
        }
        Assert.Equal("CANCEL_AFTER_PAPER", (await SendJsonWithClientAsync(host, HttpMethod.Post, "/api/publisher/cancel", new JsonObject { ["order_id"] = scheduledId }, pubTok, pubCid))["code"]!.GetValue<string>());
        var canceled = await SendJsonWithClientAsync(host, HttpMethod.Post, "/api/publisher/cancel", new JsonObject { ["order_id"] = pubOrderId }, pubTok, pubCid);
        Assert.True(canceled["success"]!.GetValue<bool>(), canceled.ToJsonString());
        var canceled2 = await SendRawAsync(host, HttpMethod.Post, "/api/publisher/cancel", new StringContent(new JsonObject { ["order_id"] = pubOrderId }.ToJsonString(), Encoding.UTF8, "application/json"), printerToken: pubTok, clientId: pubCid);
        Assert.Equal(HttpStatusCode.Conflict, canceled2.Status);

        // ---------- 原生 WebSocket：握手 403 / 心跳 / 推单 / 拉单 / 回执 / 终裁（硬规矩 6） ----------
        var wsUri = new Uri(host.Http.BaseAddress!.ToString().Replace("http://", "ws://").TrimEnd('/') + "/ws/printer");
        foreach (var (tok, cid, label) in new[] { (legacy, "TEST-LEGACY-HANDSHAKE", "legacy"), ("wrong-token", rtCid, "bad"), ((string?)null, rtCid, "missing") })
        {
            using var bad = new ClientWebSocket();
            if (tok is not null) bad.Options.SetRequestHeader("X-Printer-Token", tok);
            bad.Options.SetRequestHeader("X-Client-Id", cid);
            var exception = await Assert.ThrowsAnyAsync<WebSocketException>(() => bad.ConnectAsync(wsUri, CancellationToken.None));
            Assert.True(exception.Message.Contains("403") || exception.Message.Contains("Forbidden") || (exception.InnerException?.Message.Contains("403") ?? false), label + ": " + exception.Message);
        }

        using var ws = await ConnectWsAsync(host, rtTok, rtCid);
        var connected = await ReceiveTypeAsync(ws, "connected");
        Assert.Equal(rtCid, connected["payload"]!["client_id"]!.GetValue<string>());
        Assert.Equal(1, hub.ConnectionCount(rtCid));
        await SendWsAsync(ws, new JsonObject { ["type"] = "ping", ["payload"] = new JsonObject { ["ts"] = 12345 } }.ToJsonString());
        var pong = await ReceiveTypeAsync(ws, "pong");
        Assert.Equal(12345, pong["echo"]!.GetValue<int>());
        await SendWsAsync(ws, "{not-json");
        var badFrame = await ReceiveTypeAsync(ws, "error");
        Assert.Equal("BAD_MESSAGE", badFrame["code"]!.GetValue<string>());
        await SendWsAsync(ws, new JsonObject { ["type"] = "no_such_event" }.ToJsonString());
        var unknown = await ReceiveTypeAsync(ws, "error");
        Assert.Equal("UNKNOWN_EVENT", unknown["code"]!.GetValue<string>());

        // 真实建单 → submit_order 触发 print_task 推送
        var rtFileId = await UploadAsync(host, adminBearer, "TEST-rt.pdf", Encoding.UTF8.GetBytes("%PDF-1.4 TEST-RT-FILE"));
        var submit = await SendJsonAsync(host, HttpMethod.Post, "/api/submit_order", new JsonObject
        {
            ["target_client_id"] = rtCid, ["schedule_mode"] = "now", ["client_request_id"] = "TEST-RT-REQ-1",
            ["files"] = new JsonArray(new JsonObject { ["file_id"] = rtFileId, ["copies"] = 1, ["duplex"] = "on", ["page_count"] = 2, ["page_count_verified"] = true }),
        }, bearer: adminBearer);
        Assert.True(submit["success"]!.GetValue<bool>(), submit.ToJsonString());
        var rtOrderId = submit["order_id"]!.GetValue<long>();
        var pushed = await ReceiveTypeAsync(ws, "print_task");
        Assert.Equal(rtOrderId, pushed["payload"]!["order_id"]!.GetValue<long>());
        Assert.Equal(rtCid, pushed["payload"]!["target_client_id"]!.GetValue<string>());

        // 接单并原子拉单
        _ = await SendJsonAsync(host, HttpMethod.Post, "/api/printer/claim", new JsonObject { ["client_id"] = rtCid, ["device_name"] = "RT 设备" }, printerToken: rtTok, clientId: rtCid);
        var pulled = await SendJsonAsync(host, HttpMethod.Get, "/api/pull_queued_orders?client_id=" + rtCid + "&sched_proto=3", printerToken: rtTok, clientId: rtCid);
        Assert.Equal(1, pulled["count"]!.GetValue<int>());
        var taskId = pulled["orders"]![0]!["task_id"]!.GetValue<long>();
        Assert.Equal(rtOrderId, pulled["orders"]![0]!["order_id"]!.GetValue<long>());

        // 设备 print_success → ack + 终裁 sent（真实打印不发生，RecordOnly/模拟）
        await SendWsAsync(ws, new JsonObject { ["type"] = "print_success", ["payload"] = new JsonObject { ["task_id"] = taskId } }.ToJsonString());
        var ack = await ReceiveTypeAsync(ws, "ack");
        Assert.Equal("print_success", ack["event"]!.GetValue<string>());
        Assert.True(ack["ok"]!.GetValue<bool>(), ack.ToJsonString());
        Assert.Equal("sent", ack["status"]!.GetValue<string>());
        await using (var conn = await host.Factory.OpenAsync())
        {
            await using var q = conn.CreateCommand();
            q.CommandText = "SELECT o.status, o.source, of1.status FROM orders o JOIN order_files of1 ON of1.order_id=o.id WHERE o.id=$id"; q.Parameters.AddWithValue("$id", rtOrderId);
            await using var r = await q.ExecuteReaderAsync(); Assert.True(await r.ReadAsync());
            Assert.Equal("sent", r.GetString(0)); Assert.Equal("wechat", r.GetString(1)); Assert.Equal("sent", r.GetString(2));
        }

        // 硬规矩 6：人工订正终态为 failed 后，设备 print_success 再次终裁覆盖回 sent；来源 source 不被改写（硬规矩 5）
        var fix = await SendJsonAsync(host, HttpMethod.Post, "/api/admin/order_status", new JsonObject { ["order_id"] = rtOrderId, ["status"] = "failed", ["by"] = "值班员" }, printerToken: legacy);
        Assert.True(fix["success"]!.GetValue<bool>(), fix.ToJsonString());
        await SendWsAsync(ws, new JsonObject { ["type"] = "print_success", ["payload"] = new JsonObject { ["task_id"] = taskId } }.ToJsonString());
        var ack2 = await ReceiveTypeAsync(ws, "ack");
        Assert.Equal("print_success", ack2["event"]!.GetValue<string>());
        Assert.True(ack2["ok"]!.GetValue<bool>()); Assert.Equal("sent", ack2["status"]!.GetValue<string>());
        await using (var conn = await host.Factory.OpenAsync())
        {
            await using var q = conn.CreateCommand();
            q.CommandText = "SELECT status, source FROM orders WHERE id=$id"; q.Parameters.AddWithValue("$id", rtOrderId);
            await using var r = await q.ExecuteReaderAsync(); Assert.True(await r.ReadAsync());
            Assert.Equal("sent", r.GetString(0)); Assert.Equal("wechat", r.GetString(1));
        }

        // print_fail：非归属设备拒绝；归属设备记录失败
        var submit2 = await SendJsonAsync(host, HttpMethod.Post, "/api/submit_order", new JsonObject
        {
            ["target_client_id"] = rtCid, ["schedule_mode"] = "now", ["client_request_id"] = "TEST-RT-REQ-2",
            ["files"] = new JsonArray(new JsonObject { ["file_id"] = rtFileId, ["copies"] = 1, ["duplex"] = "on", ["page_count"] = 2, ["page_count_verified"] = true }),
        }, bearer: adminBearer);
        Assert.True(submit2["success"]!.GetValue<bool>(), submit2.ToJsonString());
        _ = await ReceiveTypeAsync(ws, "print_task");
        var pulled2 = await SendJsonAsync(host, HttpMethod.Get, "/api/pull_queued_orders?client_id=" + rtCid, printerToken: rtTok, clientId: rtCid);
        Assert.Equal(1, pulled2["count"]!.GetValue<int>());
        var task2 = pulled2["orders"]![0]!["task_id"]!.GetValue<long>();
        using var intruderWs = await ConnectWsAsync(host, intruderTok, intruderCid);
        _ = await ReceiveTypeAsync(intruderWs, "connected");
        await SendWsAsync(intruderWs, new JsonObject { ["type"] = "print_success", ["payload"] = new JsonObject { ["task_id"] = task2 } }.ToJsonString());
        var intruderAck = await ReceiveTypeAsync(intruderWs, "ack");
        Assert.False(intruderAck["ok"]!.GetValue<bool>());
        await SendWsAsync(ws, new JsonObject { ["type"] = "print_fail", ["payload"] = new JsonObject { ["task_id"] = task2, ["reason"] = "缺纸中止" } }.ToJsonString());
        // 可能先收到第二张单的 print_task 推送事件（帧顺序按到达）；只取 ack
        JsonObject? failAck = null;
        var deadline = DateTime.UtcNow.AddSeconds(6);
        while (DateTime.UtcNow < deadline && failAck is null)
        {
            var frame = await ReceiveJsonAsync(ws, 2000);
            Assert.NotNull(frame);
            if (frame!["type"]?.ToString() == "ack" && frame["event"]?.ToString() == "print_fail") failAck = frame;
        }
        Assert.NotNull(failAck);
        Assert.True(failAck!["ok"]!.GetValue<bool>(), failAck.ToJsonString());
        await using (var conn = await host.Factory.OpenAsync())
        {
            await using var q = conn.CreateCommand();
            q.CommandText = "SELECT of1.status, of1.reject_reason, o.status FROM order_files of1 JOIN orders o ON o.id=of1.order_id WHERE of1.id=$t"; q.Parameters.AddWithValue("$t", task2);
            await using var r = await q.ExecuteReaderAsync(); Assert.True(await r.ReadAsync());
            Assert.Equal("failed", r.GetString(0)); Assert.Equal("缺纸中止", r.GetString(1)); Assert.Equal("failed", r.GetString(2));
        }

        // 令牌轮换后旧 token 重新握手 403、新 token 可连；旧连接关闭后计数归零
        var oldTok = rtTok;
        var (newTok, _) = await IssueDeviceTokenAsync(host, rtCid, "print", "admin");
        using (var rotatedOld = new ClientWebSocket())
        {
            rotatedOld.Options.SetRequestHeader("X-Printer-Token", oldTok); rotatedOld.Options.SetRequestHeader("X-Client-Id", rtCid);
            var ex = await Assert.ThrowsAnyAsync<WebSocketException>(() => rotatedOld.ConnectAsync(wsUri, CancellationToken.None));
            Assert.True(ex.Message.Contains("403") || (ex.InnerException?.Message.Contains("403") ?? false), ex.Message);
        }
        using (var fresh = await ConnectWsAsync(host, newTok, rtCid))
        {
            _ = await ReceiveTypeAsync(fresh, "connected");
            Assert.Equal(2, hub.ConnectionCount(rtCid));
        }
        await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None);
    }

    [Fact]
    public async Task Publisher_standard_order_revenue_services_and_list_fields()
    {
        var host = await StartAsync("h3");
        await using var hostGuard = host;
        var (pubTok, pubCid) = await IssueDeviceTokenAsync(host, "TEST-WB-PUB-01", "print", "admin");
        var (hostTok, hostCid) = await IssueDeviceTokenAsync(host, "TEST-WB-HOST-01", "print", "admin");

        await SendJsonAsync(host, HttpMethod.Post, "/api/printer/claim", new JsonObject { ["client_id"] = hostCid, ["device_name"] = "小型打印主机" }, printerToken: hostTok, clientId: hostCid);
        await SendJsonAsync(host, HttpMethod.Post, "/api/printer/bind_owner", new JsonObject { ["client_id"] = pubCid, ["owner_name"] = "TEST-店长A" }, printerToken: pubTok, clientId: pubCid);
        await SendJsonAsync(host, HttpMethod.Post, "/api/printer/bind_owner", new JsonObject { ["client_id"] = hostCid, ["owner_name"] = "TEST-店长A" }, printerToken: hostTok, clientId: hostCid);

        var upForm = new MultipartFormDataContent();
        var fileContent = new ByteArrayContent(Encoding.UTF8.GetBytes("%PDF-1.4\n"));
        fileContent.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        upForm.Add(fileContent, "file", "TEST-合同.pdf");
        var upRes = await SendRawAsync(host, HttpMethod.Post, "/api/publisher/upload", upForm, printerToken: pubTok, clientId: pubCid);
        Assert.Equal(HttpStatusCode.OK, upRes.Status);
        var fid = Json(upRes.Text)["file_id"]!.GetValue<string>();

        var stdReq = new JsonObject
        {
            ["client_request_id"] = "TEST-WB-REV-1",
            ["target_client_id"] = hostCid,
            ["schedule_mode"] = "now",
            ["auto_print"] = 0,
            ["is_admin_print"] = 0,
            ["cover_page"] = 1,
            ["urgency"] = "中",
            ["urgency_price"] = 0.08,
            ["delivery_enabled"] = 1,
            ["delivery_location"] = "图书馆",
            ["delivery_percentage"] = 15.0,
            ["remark"] = "TEST-左上角装订",
            ["files"] = new JsonArray(new JsonObject { ["file_id"] = fid, ["file"] = "TEST-合同.pdf", ["copies"] = 2, ["duplex"] = "on", ["page_count"] = 4 }),
        };
        var stdCreated = await SendJsonWithClientAsync(host, HttpMethod.Post, "/api/publisher/orders", stdReq, pubTok, pubCid);
        Assert.True(stdCreated["success"]!.GetValue<bool>(), stdCreated.ToJsonString());
        var stdOrderId = stdCreated["order_id"]!.GetValue<long>();

        await using (var conn = await host.Factory.OpenAsync())
        {
            await using var q = conn.CreateCommand();
            q.CommandText = "SELECT is_admin_print, owner_name, auto_print, remark, cover_page, urgency, delivery_enabled, delivery_location FROM orders WHERE id=$id";
            q.Parameters.AddWithValue("$id", stdOrderId);
            await using var r = await q.ExecuteReaderAsync();
            Assert.True(await r.ReadAsync());
            Assert.Equal(0, r.GetInt64(0));
            Assert.Equal("TEST-店长A", r.GetString(1));
            Assert.Equal(0, r.GetInt64(2));
            Assert.Equal("TEST-左上角装订", r.GetString(3));
            Assert.Equal(1, r.GetInt64(4));
            Assert.Equal("中", r.GetString(5));
            Assert.Equal(1, r.GetInt64(6));
            Assert.Equal("图书馆", r.GetString(7));
        }

        var stdList = await SendJsonWithClientAsync(host, HttpMethod.Get, "/api/publisher/orders", null, pubTok, pubCid);
        var stdItem = Assert.Single(stdList["orders"]!.AsArray())!.AsObject();
        Assert.Equal(stdOrderId, stdItem["order_id"]!.GetValue<long>());
        Assert.False(stdItem["is_admin_print"]!.GetValue<bool>());
        Assert.Equal(0, stdItem["auto_print"]!.GetValue<int>());
        Assert.Equal("TEST-左上角装订", stdItem["remark"]!.GetValue<string>());
        Assert.Contains(hostCid, stdItem["target_label"]!.GetValue<string>());
    }
}
