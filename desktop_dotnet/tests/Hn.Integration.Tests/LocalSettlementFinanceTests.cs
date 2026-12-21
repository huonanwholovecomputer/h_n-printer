using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using Hn.LocalServer;
using Microsoft.Data.Sqlite;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace Hn.Integration.Tests;

public class LocalSettlementFinanceTests
{
    private static string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hn-fin-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static LocalSettlementOptions Options(string dir, string launch = "TEST-LAUNCH-TOKEN") => new()
    {
        Port = 0,
        DataDirectory = dir,
        StaticDirectory = Path.Combine(dir, "finance"),
        LaunchToken = launch,
        OwnerName = "TEST-Owner",
        FinanceMode = "local",
    };

    private static async Task<HttpResponseMessage> Send(HttpClient client, HttpMethod method, string path, string? launch = null, string? body = null, string? finance = null)
    {
        using var request = new HttpRequestMessage(method, path);
        if (launch is not null) request.Headers.TryAddWithoutValidation("X-Launch-Token", launch);
        if (finance is not null) request.Headers.TryAddWithoutValidation("X-Finance-Session", finance);
        if (body is not null) request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        return await client.SendAsync(request);
    }

    private static async Task<string> SetupAndUnlock(HttpClient client, LocalSettlementServer server, string module, string password = "TEST-Pass-123")
    {
        var setup = await Send(client, HttpMethod.Post, "/api/local/finance_auth/setup", server.LaunchToken,
            $"{{\"module\":\"{module}\",\"new_password\":\"{password}\"}}");
        Assert.Equal(HttpStatusCode.OK, setup.StatusCode);
        var unlock = await Send(client, HttpMethod.Post, "/api/local/finance_auth/unlock", server.LaunchToken,
            $"{{\"module\":\"{module}\",\"password\":\"{password}\"}}");
        Assert.Equal(HttpStatusCode.OK, unlock.StatusCode);
        return JsonNode.Parse(await unlock.Content.ReadAsStringAsync())!["session"]!.GetValue<string>();
    }

    [Fact]
    public void Finance_security_pbkdf2_sessions_module_scope_expiry_and_revoke()
    {
        var dir = TempDir();
        try
        {
            var now = new DateTimeOffset(2026, 12, 21, 10, 0, 0, TimeSpan.FromHours(8));
            var finance = new FinanceSecurity(Path.Combine(dir, "print_data.json"), Path.Combine(dir, "logs"), "local", () => now);
            Assert.Equal("absent", finance.CheckIntegrity());
            var weak = finance.Setup("settings", "123456");
            Assert.False(weak.Ok);
            Assert.Equal("weak_password", weak.Code);
            var weakRepeat = finance.Setup("auth", "aaaaaa");
            Assert.Equal("weak_password", weakRepeat.Code);
            var setup = finance.Setup("settings", "TEST-Pass-123");
            Assert.True(setup.Ok, setup.Code);
            var stored = setup.Info!["stored"]!["settings"]!.GetValue<string>();
            Assert.StartsWith("pbkdf2_sha256$210000$", stored);
            Assert.True(FinanceSecurity.VerifyPasswordValue("TEST-Pass-123", stored));
            Assert.False(FinanceSecurity.VerifyPasswordValue("TEST-pass-123", stored));
            Assert.True(FinanceSecurity.VerifyPasswordValue("TEST-old", "TEST-old"));
            Assert.True(FinanceSecurity.VerifyPasswordValue("TEST-sha", "sha256:" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes("TEST-sha"))).ToLowerInvariant()));
            Assert.Equal("already_configured", finance.Setup("settings", "TEST-Other-456").Code);
            Assert.Matches("pbkdf2_sha256\\$210000\\$[0-9a-f]{32}\\$[0-9a-f]{64}", stored);

            var unlockWeak = finance.Unlock("settings", "123456");
            Assert.Equal("default_password", unlockWeak.Code);
            Assert.Equal("wrong_password", finance.Unlock("settings", "TEST-Wrong-999").Code);
            Assert.Equal("unknown_module", finance.Unlock("user_unknown", "TEST-Pass-123").Code);
            var unlock = finance.Unlock("settings", "TEST-Pass-123");
            Assert.True(unlock.Ok);
            var token = unlock.Info["session"]!.GetValue<string>();
            Assert.Equal(1800, unlock.Info["expires_in"]!.GetValue<int>());
            Assert.True(finance.VerifyWriteSession(token, "settings").Ok);
            var wrongModule = finance.VerifyWriteSession(token, "auth");
            Assert.False(wrongModule.Ok);
            Assert.Equal("finance_session_forbidden", wrongModule.Code);
            Assert.True(finance.VerifyWriteSession(token, null).Ok);
            var status = finance.StatusPayload(token);
            Assert.True(status["session"]!["active"]!.GetValue<bool>());
            Assert.Equal("settings", status["session"]!["modules"]![0]!.GetValue<string>());
            Assert.Equal(1800, status["session"]!["expires_in"]!.GetValue<int>());
            Assert.True(status["modules"]!["settings"]!["configured"]!.GetValue<bool>());
            Assert.True(status["modules"]!["auth"]!["needs_setup"]!.GetValue<bool>());

            now = now.AddSeconds(1801);
            var expired = finance.VerifyWriteSession(token, "settings");
            Assert.False(expired.Ok);
            Assert.Equal("finance_session_expired", expired.Code);
            var fresh = finance.Unlock("settings", "TEST-Pass-123");
            Assert.True(fresh.Ok);
            var freshToken = fresh.Info["session"]!.GetValue<string>();
            Assert.True(finance.RevokeSession(freshToken));
            Assert.False(finance.RevokeSession(freshToken));
            Assert.Equal("finance_session_invalid", finance.VerifyWriteSession(freshToken, "settings").Code);
            var data = JsonNode.Parse(File.ReadAllText(Path.Combine(dir, "print_data.json")))!.AsObject();
            Assert.Equal(stored, data["config"]!["passwords"]!["settings"]!.GetValue<string>());
        }
        finally { try { Directory.Delete(dir, recursive: true); } catch (IOException) { } }
    }

    [Fact]
    public async Task Local_data_guard_setup_unlock_write_preserve_credentials_tamper_readonly_ack_delete_and_audit()
    {
        var dir = TempDir();
        try
        {
            await using var server = await LocalSettlementServer.StartAsync(Options(dir));
            using var client = new HttpClient { BaseAddress = new Uri(server.BaseUrl) };
            var status0 = JsonNode.Parse(await (await Send(client, HttpMethod.Get, "/api/local/finance_auth/status", server.LaunchToken)).Content.ReadAsStringAsync())!.AsObject();
            Assert.True(status0["success"]!.GetValue<bool>());
            Assert.Equal(8, status0["needs_setup"]!.AsArray().Count);
            Assert.True(status0["modules"]!["orderstatus"]!["needs_setup"]!.GetValue<bool>());
            var weak = await Send(client, HttpMethod.Post, "/api/local/finance_auth/setup", server.LaunchToken, "{\"module\":\"settings\",\"new_password\":\"123456\"}");
            Assert.Equal(HttpStatusCode.BadRequest, weak.StatusCode);
            Assert.Equal("weak_password", JsonNode.Parse(await weak.Content.ReadAsStringAsync())!["code"]!.GetValue<string>());

            var session = await SetupAndUnlock(client, server, "settings");
            var again = await Send(client, HttpMethod.Post, "/api/local/finance_auth/setup", server.LaunchToken, "{\"module\":\"settings\",\"new_password\":\"TEST-Other-456\"}");
            Assert.Equal(HttpStatusCode.Forbidden, again.StatusCode);
            Assert.Equal("already_configured", JsonNode.Parse(await again.Content.ReadAsStringAsync())!["code"]!.GetValue<string>());
            var status1 = JsonNode.Parse(await (await Send(client, HttpMethod.Get, "/api/local/finance_auth/status", server.LaunchToken, null, session)).Content.ReadAsStringAsync())!.AsObject();
            Assert.False(status1["modules"]!["settings"]!["needs_setup"]!.GetValue<bool>());
            Assert.True(status1["session"]!["active"]!.GetValue<bool>());
            Assert.Equal("ok", status1["integrity"]!.GetValue<string>());
            Assert.Equal("raw", status1["key_mode"]!.GetValue<string>());

            var noSession = await Send(client, HttpMethod.Post, "/api/local/data", server.LaunchToken, "{\"data\":{\"x\":1}}");
            Assert.Equal(HttpStatusCode.Forbidden, noSession.StatusCode);
            Assert.Equal("finance_session_required", JsonNode.Parse(await noSession.Content.ReadAsStringAsync())!["code"]!.GetValue<string>());

            var write = await Send(client, HttpMethod.Post, "/api/local/data", server.LaunchToken,
                "{\"data\":{\"orders\":[{\"id\":1,\"unknown_extra\":\"keep-me\"}],\"custom_blob\":{\"k\":\"v\"}}}", session);
            Assert.Equal(HttpStatusCode.OK, write.StatusCode);
            var dataPath = Path.Combine(dir, "print_data.json");
            var stored = JsonNode.Parse(File.ReadAllText(dataPath))!.AsObject();
            Assert.Equal("keep-me", stored["orders"]![0]!["unknown_extra"]!.GetValue<string>());
            Assert.Equal("v", stored["custom_blob"]!["k"]!.GetValue<string>());
            Assert.StartsWith("pbkdf2_sha256$", stored["_finance_credentials"]!["settings"]!.GetValue<string>());
            Assert.True(File.Exists(dataPath + ".hmac"));
            Assert.True(File.Exists(dataPath + ".sealed"));

            var read = JsonNode.Parse(await (await Send(client, HttpMethod.Get, "/api/local/data", server.LaunchToken)).Content.ReadAsStringAsync())!.AsObject();
            Assert.True(read["exists"]!.GetValue<bool>());
            Assert.Null(read["data"]!["_finance_credentials"]);
            Assert.Equal("keep-me", read["data"]!["orders"]![0]!["unknown_extra"]!.GetValue<string>());
            Assert.Equal("ok", read["integrity"]!.GetValue<string>());
            Assert.False(read["read_only"]!.GetValue<bool>());

            // 外部篡改 → 只读保护；写拒绝 423，数据原样保留
            stored["tampered"] = "outside-change";
            File.WriteAllText(dataPath, stored.ToJsonString());
            var tamperedRead = JsonNode.Parse(await (await Send(client, HttpMethod.Get, "/api/local/data", server.LaunchToken)).Content.ReadAsStringAsync())!.AsObject();
            Assert.Equal("mismatch", tamperedRead["integrity"]!.GetValue<string>());
            Assert.True(tamperedRead["read_only"]!.GetValue<bool>());
            Assert.Equal(16, tamperedRead["current_mac"]!.GetValue<string>().Length);
            Assert.Equal("outside-change", tamperedRead["data"]!["tampered"]!.GetValue<string>());
            var tamperedText = File.ReadAllText(dataPath);
            var refused = await Send(client, HttpMethod.Post, "/api/local/data", server.LaunchToken, "{\"data\":{\"orders\":[]}}", session);
            Assert.Equal((HttpStatusCode)423, refused.StatusCode);
            var refusedJson = JsonNode.Parse(await refused.Content.ReadAsStringAsync())!.AsObject();
            Assert.Equal("integrity_readonly", refusedJson["code"]!.GetValue<string>());
            Assert.True(refusedJson["read_only"]!.GetValue<bool>());
            Assert.Equal(tamperedText, File.ReadAllText(dataPath));

            var ackNoSession = await Send(client, HttpMethod.Post, "/api/local/finance_integrity/ack", server.LaunchToken, "{\"confirm\":true}");
            Assert.Equal(HttpStatusCode.Forbidden, ackNoSession.StatusCode);
            var ackNoConfirm = await Send(client, HttpMethod.Post, "/api/local/finance_integrity/ack", server.LaunchToken, "{\"confirm\":false}", session);
            Assert.Equal(HttpStatusCode.BadRequest, ackNoConfirm.StatusCode);
            Assert.Equal("confirm_required", JsonNode.Parse(await ackNoConfirm.Content.ReadAsStringAsync())!["code"]!.GetValue<string>());
            var ack = await Send(client, HttpMethod.Post, "/api/local/finance_integrity/ack", server.LaunchToken, "{\"confirm\":true}", session);
            Assert.Equal(HttpStatusCode.OK, ack.StatusCode);
            Assert.Equal("resealed", JsonNode.Parse(await ack.Content.ReadAsStringAsync())!["integrity"]!.GetValue<string>());
            var recheck = JsonNode.Parse(await (await Send(client, HttpMethod.Get, "/api/local/data", server.LaunchToken)).Content.ReadAsStringAsync())!.AsObject();
            Assert.False(recheck["read_only"]!.GetValue<bool>());
            Assert.Equal("resealed", recheck["integrity"]!.GetValue<string>());
            var writeAgain = await Send(client, HttpMethod.Post, "/api/local/data", server.LaunchToken, "{\"data\":{\"orders\":[{\"id\":2}]}}", session);
            Assert.Equal(HttpStatusCode.OK, writeAgain.StatusCode);

            var auditLines = File.ReadAllLines(Path.Combine(dir, "logs", "finance_audit.log"));
            var events = auditLines.Select(line => JsonNode.Parse(line)!["event"]!.GetValue<string>()).ToList();
            Assert.Contains("password_setup", events);
            Assert.Contains("unlock_ok", events);
            Assert.Contains("write_denied", events);
            Assert.Contains("local_data_write", events);
            Assert.Contains("integrity_mismatch", events);
            Assert.Contains("integrity_rebaselined", events);
            var allAudit = string.Join("\n", auditLines);
            Assert.DoesNotContain("TEST-Pass-123", allAudit);
            Assert.DoesNotContain("pbkdf2_sha256$", allAudit);

            var deleteNoSession = await Send(client, HttpMethod.Delete, "/api/local/data", server.LaunchToken);
            Assert.Equal(HttpStatusCode.Forbidden, deleteNoSession.StatusCode);
            var delete = await Send(client, HttpMethod.Delete, "/api/local/data", server.LaunchToken, null, session);
            Assert.Equal(HttpStatusCode.OK, delete.StatusCode);
            Assert.False(File.Exists(dataPath));
            Assert.False(File.Exists(dataPath + ".hmac"));
            Assert.False(File.Exists(dataPath + ".sealed"));
            var afterDelete = JsonNode.Parse(await (await Send(client, HttpMethod.Get, "/api/local/data", server.LaunchToken)).Content.ReadAsStringAsync())!.AsObject();
            Assert.False(afterDelete["exists"]!.GetValue<bool>());
            Assert.Contains(File.ReadAllLines(Path.Combine(dir, "logs", "finance_audit.log")), line => line.Contains("local_data_delete", StringComparison.Ordinal));
        }
        finally { try { Directory.Delete(dir, recursive: true); } catch (IOException) { } }
    }

    [Fact]
    public async Task Password_change_requires_settings_session_and_logout_revokes_session()
    {
        var dir = TempDir();
        try
        {
            await using var server = await LocalSettlementServer.StartAsync(Options(dir));
            using var client = new HttpClient { BaseAddress = new Uri(server.BaseUrl) };
            var orderSession = await SetupAndUnlock(client, server, "orderstatus", "TEST-Pass-123");
            var denied = await Send(client, HttpMethod.Post, "/api/local/finance_auth/password", server.LaunchToken,
                "{\"module\":\"orderstatus\",\"new_password\":\"TEST-New-456\"}", orderSession);
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
            var deniedJson = JsonNode.Parse(await denied.Content.ReadAsStringAsync())!.AsObject();
            Assert.Equal("finance_session_forbidden", deniedJson["code"]!.GetValue<string>());
            Assert.Contains("设置", deniedJson["message"]!.GetValue<string>());

            var settingsSession = await SetupAndUnlock(client, server, "settings", "TEST-Pass-123");
            var weak = await Send(client, HttpMethod.Post, "/api/local/finance_auth/password", server.LaunchToken,
                "{\"module\":\"orderstatus\",\"new_password\":\"111111\"}", settingsSession);
            Assert.Equal(HttpStatusCode.BadRequest, weak.StatusCode);
            var changed = await Send(client, HttpMethod.Post, "/api/local/finance_auth/password", server.LaunchToken,
                "{\"module\":\"orderstatus\",\"new_password\":\"TEST-New-456\"}", settingsSession);
            Assert.Equal(HttpStatusCode.OK, changed.StatusCode);
            Assert.StartsWith("pbkdf2_sha256$", JsonNode.Parse(await changed.Content.ReadAsStringAsync())!["stored_hash"]!.GetValue<string>());
            var oldUnlock = await Send(client, HttpMethod.Post, "/api/local/finance_auth/unlock", server.LaunchToken, "{\"module\":\"orderstatus\",\"password\":\"TEST-Pass-123\"}");
            Assert.Equal(HttpStatusCode.Forbidden, oldUnlock.StatusCode);
            Assert.Equal("wrong_password", JsonNode.Parse(await oldUnlock.Content.ReadAsStringAsync())!["code"]!.GetValue<string>());
            var newUnlock = await Send(client, HttpMethod.Post, "/api/local/finance_auth/unlock", server.LaunchToken, "{\"module\":\"orderstatus\",\"password\":\"TEST-New-456\"}");
            Assert.Equal(HttpStatusCode.OK, newUnlock.StatusCode);
            var newSession = JsonNode.Parse(await newUnlock.Content.ReadAsStringAsync())!["session"]!.GetValue<string>();
            var logout = await Send(client, HttpMethod.Post, "/api/local/finance_auth/logout", server.LaunchToken, null, newSession);
            Assert.True(JsonNode.Parse(await logout.Content.ReadAsStringAsync())!["revoked"]!.GetValue<bool>());
            var status = JsonNode.Parse(await (await Send(client, HttpMethod.Get, "/api/local/finance_auth/status", server.LaunchToken, null, newSession)).Content.ReadAsStringAsync())!.AsObject();
            Assert.False(status["session"]!["active"]!.GetValue<bool>());
            var afterLogout = await Send(client, HttpMethod.Post, "/api/local/external_prints/status", server.LaunchToken, "{\"order_id\":\"ext:1:x\",\"status\":\"failed\"}", newSession);
            Assert.Equal(HttpStatusCode.Forbidden, afterLogout.StatusCode);
        }
        finally { try { Directory.Delete(dir, recursive: true); } catch (IOException) { } }
    }

    [Fact]
    public async Task Bindings_read_write_guard_and_device_info()
    {
        var dir = TempDir();
        try
        {
            await using var server = await LocalSettlementServer.StartAsync(Options(dir) with { ClientId = "TEST-CLIENT", DeviceName = "TEST-DEVICE", TakeOrders = true });
            using var client = new HttpClient { BaseAddress = new Uri(server.BaseUrl) };
            var empty = JsonNode.Parse(await (await Send(client, HttpMethod.Get, "/api/local/bindings", server.LaunchToken)).Content.ReadAsStringAsync())!.AsObject();
            Assert.Empty(empty["bindings"]!.AsObject());
            var denied = await Send(client, HttpMethod.Post, "/api/local/bindings", server.LaunchToken, "{\"openid_TEST\":\"TEST-Member\"}");
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
            var session = await SetupAndUnlock(client, server, "settings");
            var save = await Send(client, HttpMethod.Post, "/api/local/bindings", server.LaunchToken, "{\"openid_TEST\":\"TEST-Member\",\"extra\":{\"keep\":true}}", session);
            Assert.Equal(HttpStatusCode.OK, save.StatusCode);
            var loaded = JsonNode.Parse(await (await Send(client, HttpMethod.Get, "/api/local/bindings", server.LaunchToken)).Content.ReadAsStringAsync())!.AsObject();
            Assert.Equal("TEST-Member", loaded["bindings"]!["openid_TEST"]!.GetValue<string>());
            Assert.True(loaded["bindings"]!["extra"]!["keep"]!.GetValue<bool>());
            Assert.True(File.Exists(Path.Combine(dir, "user_bindings.json")));
            var bad = await Send(client, HttpMethod.Post, "/api/local/bindings", server.LaunchToken, "[1,2,3]", session);
            Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
            var device = JsonNode.Parse(await (await Send(client, HttpMethod.Get, "/api/local/device", server.LaunchToken)).Content.ReadAsStringAsync())!.AsObject();
            Assert.Equal("TEST-CLIENT", device["device"]!["client_id"]!.GetValue<string>());
            Assert.Equal("TEST-DEVICE", device["device"]!["device_name"]!.GetValue<string>());
            Assert.True(device["device"]!["take_orders"]!.GetValue<bool>());
        }
        finally { try { Directory.Delete(dir, recursive: true); } catch (IOException) { } }
    }

    [Fact]
    public async Task Local_orders_sqlite_projection_uses_effective_pages_sheets_and_sync_status_rules()
    {
        var dir = TempDir();
        try
        {
            var db = Path.Combine(dir, "printer-local.db");
            using (var connection = new SqliteConnection($"Data Source={db}"))
            {
                connection.Open();
                using var create = connection.CreateCommand();
                create.CommandText = """
                    CREATE TABLE offline_orders (
                      id INTEGER PRIMARY KEY AUTOINCREMENT,
                      order_number TEXT NOT NULL,
                      files_json TEXT NOT NULL,
                      total_price REAL DEFAULT 0,
                      created_at TEXT NOT NULL,
                      synced INTEGER DEFAULT 0,
                      owner_name TEXT DEFAULT '',
                      is_admin_print INTEGER DEFAULT 1,
                      status TEXT DEFAULT 'pending'
                    );
                    INSERT INTO offline_orders(order_number,files_json,total_price,created_at,synced,owner_name,is_admin_print,status) VALUES
                    ('HN20261221-0001','[{"seq":"f1","file_name":"TEST-a.pdf","copies":2,"page_count":6,"cost":1.2,"duplex":"on","page_range":"1-4,6","simplex_pages":"1","coverage_pages":2,"coverage_avg":0.3,"coverage_equiv":1.1,"coverage_estimated_pages":4}]',1.2,'2026-12-21 09:00:00',1,'TEST-Owner',0,'synced'),
                    ('HN20261221-0002','[{"seq":"f2","file_name":"TEST-b.pdf","copies":1,"page_count":3,"cost":0.6,"duplex":"off","page_range":"1-2","is_free":true}]',0.6,'2026-12-21 10:00:00',0,'TEST-Owner',1,'pending'),
                    ('HN20261220-0003','[{"seq":"f3","file_name":"TEST-c.pdf","copies":1,"page_count":4,"cost":0.0,"duplex":"on"}]',0.0,'2026-12-20 08:00:00',1,'TEST-Owner',0,'rejected'),
                    ('HN20261221-0004','{broken',0.0,'2026-12-21 11:00:00',1,'TEST-Other',0,'synced');
                    """;
                create.ExecuteNonQuery();
            }

            await using var server = await LocalSettlementServer.StartAsync(Options(dir));
            using var client = new HttpClient { BaseAddress = new Uri(server.BaseUrl) };
            var all = JsonNode.Parse(await (await Send(client, HttpMethod.Get, "/api/local/orders", server.LaunchToken)).Content.ReadAsStringAsync())!.AsObject();
            Assert.True(all["success"]!.GetValue<bool>());
            var orders = all["data"]!["orders"]!.AsArray().Select(node => node!.AsObject()).ToList();
            Assert.Equal(4, orders.Count);
            Assert.Equal(new long[] { 4, 2, 1, 3 }, orders.Select(o => o["order_id"]!.GetValue<long>()).ToArray());
            var first = orders.Single(o => o["order_number"]!.GetValue<string>() == "HN20261221-0001");
            Assert.Equal("sent", first["status"]!.GetValue<string>());
            Assert.False(first["unsynced"]!.GetValue<bool>());
            Assert.Equal("synced", first["sync_status"]!.GetValue<string>());
            Assert.Equal(10, first["total_page_count"]!.GetValue<int>());
            Assert.Equal(6, first["total_sheet_count"]!.GetValue<int>());
            Assert.Equal(2, first["coverage_pages"]!.GetValue<int>());
            Assert.Equal(0.3, first["coverage_avg"]!.GetValue<double>(), 6);
            Assert.Equal(1.1, first["coverage_equiv"]!.GetValue<double>(), 6);
            Assert.Equal(4, first["coverage_estimated_pages"]!.GetValue<int>());
            Assert.Equal("gdi", first["coverage_source"]!.GetValue<string>());
            Assert.Equal("TEST-Owner", first["owner_name"]!.GetValue<string>());
            Assert.Equal("local", first["source"]!.GetValue<string>());
            Assert.False(first["is_admin_print"]!.GetValue<bool>());
            var f1 = first["files"]![0]!.AsObject();
            Assert.Equal("f1", f1["id"]!.GetValue<string>());
            Assert.Equal(5, f1["effective_pages"]!.GetValue<int>()); // 1-4,6 = 5 页
            Assert.Equal(3, f1["sheets"]!.GetValue<int>()); // 双面 on + simplex_pages 1：2 对 + 1 单面
            Assert.Equal(10, f1["total_pages"]!.GetValue<int>());
            Assert.Equal(6, f1["total_sheets"]!.GetValue<int>());
            Assert.Equal("sent", f1["status"]!.GetValue<string>());
            Assert.Equal(0.3, f1["coverage_avg"]!.GetValue<double>(), 6);

            var second = orders.Single(o => o["order_number"]!.GetValue<string>() == "HN20261221-0002");
            Assert.Equal("unsynced", second["status"]!.GetValue<string>());
            Assert.True(second["unsynced"]!.GetValue<bool>());
            Assert.Equal("pending", second["sync_status"]!.GetValue<string>());
            Assert.Equal(2, second["total_page_count"]!.GetValue<int>()); // 1-2 有效 2 页
            Assert.Equal(2, second["total_sheet_count"]!.GetValue<int>());
            Assert.True(second["is_admin_print"]!.GetValue<bool>());
            Assert.True(second["files"]![0]!["is_free"]!.GetValue<bool>());
            Assert.Equal("unsynced", second["files"]![0]!["status"]!.GetValue<string>());

            var third = orders.Single(o => o["order_number"]!.GetValue<string>() == "HN20261220-0003");
            Assert.Equal("unsynced_rejected", third["status"]!.GetValue<string>());
            Assert.True(third["unsynced"]!.GetValue<bool>());
            Assert.Equal("rejected", third["sync_status"]!.GetValue<string>());
            var corrupt = orders.Single(o => o["order_number"]!.GetValue<string>() == "HN20261221-0004");
            Assert.Empty(corrupt["files"]!.AsArray());
            Assert.Equal(0, corrupt["files_count"]!.GetValue<int>());

            var filtered = JsonNode.Parse(await (await Send(client, HttpMethod.Get, "/api/local/orders?owner=TEST-Owner&start_date=2026-12-21&end_date=2026-12-21", server.LaunchToken)).Content.ReadAsStringAsync())!.AsObject();
            var filteredOrders = filtered["data"]!["orders"]!.AsArray();
            Assert.Equal(2, filteredOrders.Count);
            Assert.DoesNotContain(filteredOrders, node => node!["order_number"]!.GetValue<string>() == "HN20261220-0003");
            Assert.DoesNotContain(filteredOrders, node => node!["order_number"]!.GetValue<string>() == "HN20261221-0004");
        }
        finally { try { Directory.Delete(dir, recursive: true); } catch (IOException) { } }
    }

    [Fact]
    public async Task Local_order_thumb_uses_order_and_file_name_key_serves_pages_and_is_never_proxy_whitelisted()
    {
        var dir = TempDir();
        try
        {
            var expectedKey = Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(Encoding.UTF8.GetBytes("test-a.pdf"))).ToLowerInvariant()[..20];
            Assert.Equal(expectedKey, LocalThumbStore.NameKey("C:\\incoming\\TEST-A.PDF"));
            var p1 = LocalThumbStore.Save(dir, "HN20261221-0001", "TEST-a.pdf", new byte[] { 82, 73, 70, 70, 1, 2, 3 }, "webp", 1);
            var p2 = LocalThumbStore.Save(dir, "HN20261221-0001", "TEST-a.pdf", new byte[] { 82, 73, 70, 70, 4, 5, 6 }, "webp", 2);
            Assert.EndsWith(expectedKey + ".webp", p1);
            Assert.EndsWith(expectedKey + "_p2.webp", p2);
            var badOrderDir = new LocalThumbStore(dir).OrderDirectory("../escape", create: false);
            Assert.StartsWith(Path.Combine(dir, "order_thumbs", "x"), badOrderDir, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("..", Path.GetFileName(badOrderDir));

            await using var server = await LocalSettlementServer.StartAsync(Options(dir));
            using var client = new HttpClient { BaseAddress = new Uri(server.BaseUrl) };
            var denied = await Send(client, HttpMethod.Get, "/api/local/order_thumb/HN20261221-0001?name=TEST-a.pdf&page=1");
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
            var page1 = await Send(client, HttpMethod.Get, "/api/local/order_thumb/HN20261221-0001?name=TEST-a.pdf&page=1", server.LaunchToken);
            Assert.Equal(HttpStatusCode.OK, page1.StatusCode);
            Assert.Equal("image/webp", page1.Content.Headers.ContentType?.MediaType);
            Assert.Equal(new byte[] { 82, 73, 70, 70, 1, 2, 3 }, await page1.Content.ReadAsByteArrayAsync());
            Assert.Equal("1", page1.Headers.GetValues("X-Preview-Page").Single());
            Assert.Equal("2", page1.Headers.GetValues("X-Preview-Pages").Single());
            Assert.Contains("no-store", page1.Headers.CacheControl?.ToString() ?? "");
            var page2 = await Send(client, HttpMethod.Get, "/api/local/order_thumb/HN20261221-0001?name=TEST-a.pdf&page=2", server.LaunchToken);
            Assert.Equal(new byte[] { 82, 73, 70, 70, 4, 5, 6 }, await page2.Content.ReadAsByteArrayAsync());
            var missingPage = await Send(client, HttpMethod.Get, "/api/local/order_thumb/HN20261221-0001?name=TEST-a.pdf&page=3", server.LaunchToken);
            Assert.Equal(HttpStatusCode.NotFound, missingPage.StatusCode);
            Assert.Contains("共 2 页", JsonNode.Parse(await missingPage.Content.ReadAsStringAsync())!["message"]!.GetValue<string>());
            var wrongName = await Send(client, HttpMethod.Get, "/api/local/order_thumb/HN20261221-0001?name=TEST-other.pdf&page=1", server.LaunchToken);
            Assert.Equal(HttpStatusCode.NotFound, wrongName.StatusCode);
            var wrongOrder = await Send(client, HttpMethod.Get, "/api/local/order_thumb/HN20261221-9999?name=TEST-a.pdf&page=1", server.LaunchToken);
            Assert.Equal(HttpStatusCode.NotFound, wrongOrder.StatusCode);
            Assert.Equal("not_allowed", SettlementProxyPolicy.Normalize("/api/proxy/local/order_thumb/HN20261221-0001").Code);
        }
        finally { try { Directory.Delete(dir, recursive: true); } catch (IOException) { } }
    }

    [Fact]
    public async Task Cloud_pricing_write_mirrors_pricing_cache_and_touch_marker()
    {
        var dir = TempDir();
        try
        {
            await using var upstream = await LocalHttpHost.StartAsync(new LocalHttpHostOptions { Port = 0 }, app =>
            {
                app.MapPost("/api/pricing", async (HttpContext ctx) =>
                {
                    using var reader = new StreamReader(ctx.Request.Body, Encoding.UTF8);
                    await reader.ReadToEndAsync();
                    return Results.Json(new { success = true, data = new { saved = true } });
                });
            });
            await using var server = await LocalSettlementServer.StartAsync(Options(dir) with { CloudApiUrl = upstream.BaseUrl, CloudToken = "TEST-CLOUD-TOKEN" });
            using var client = new HttpClient { BaseAddress = new Uri(server.BaseUrl) };
            var session = await SetupAndUnlock(client, server, "settings");
            var noSession = await Send(client, HttpMethod.Post, "/api/proxy/pricing", server.LaunchToken, "{\"pricing\":{\"bw\":0.1}}");
            Assert.Equal(HttpStatusCode.Forbidden, noSession.StatusCode);
            var write = await Send(client, HttpMethod.Post, "/api/proxy/pricing", server.LaunchToken, "{\"pricing\":{\"bw\":0.1,\"color\":0.5}}", session);
            Assert.Equal(HttpStatusCode.OK, write.StatusCode);
            var cache = JsonNode.Parse(File.ReadAllText(Path.Combine(dir, "pricing_cache.json")))!.AsObject();
            Assert.Equal("cloud", cache["source"]!.GetValue<string>());
            Assert.Equal(0.1, cache["pricing"]!["bw"]!.GetValue<double>());
            Assert.Equal(0.5, cache["pricing"]!["color"]!.GetValue<double>());
            Assert.True(File.Exists(Path.Combine(dir, "pricing_touch.json")));
            Assert.True(long.TryParse(File.ReadAllText(Path.Combine(dir, "pricing_touch.json")).Trim(), out var touch) && touch > 0);
            Assert.Contains(File.ReadAllLines(Path.Combine(dir, "logs", "finance_audit.log")), line => line.Contains("pricing_write", StringComparison.Ordinal));
        }
        finally { try { Directory.Delete(dir, recursive: true); } catch (IOException) { } }
    }

    [Fact]
    public void Dpapi_hndpapi1_key_is_read_verified_written_preserving_unknown_and_rejects_bad_blob()
    {
        Assert.True(OperatingSystem.IsWindows());
        var dir = TempDir();
        try
        {
            var key = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
            Assert.True(FinanceSecurity.TryDpapiProtect(key, out var blob));
            Assert.True(FinanceSecurity.TryDpapiUnprotect(blob, out var roundtrip));
            Assert.Equal(key, roundtrip);
            var keyFile = Path.Combine(dir, "finance_hmac.key");
            File.WriteAllBytes(keyFile, Encoding.ASCII.GetBytes("HNDPAPI1").Concat(blob).ToArray());
            var dataFile = Path.Combine(dir, "print_data.json");
            var original = new JsonObject
            {
                ["records"] = new JsonObject { ["TEST-MANAGER"] = new JsonObject { ["duplex"] = 30, ["unknown_legacy_field"] = "TEST-KEEP" } },
                ["unknown_top"] = "TEST-TOP",
                ["_finance_credentials"] = new JsonObject { ["settings"] = "pbkdf2_sha256$210000$TEST$TEST" },
                ["config"] = new JsonObject { ["passwords"] = new JsonObject { ["settings"] = "pbkdf2_sha256$210000$TEST$TEST" } },
            };
            File.WriteAllText(dataFile, original.ToJsonString(), Encoding.UTF8);
            var keyBytesBefore = File.ReadAllBytes(keyFile);
            var finance = new FinanceSecurity(dataFile, Path.Combine(dir, "logs"));
            Assert.Equal("sealed", finance.CheckIntegrity()); // 旧数据无基线 → 用既有 DPAPI 密钥补封
            Assert.Equal("dpapi", finance.KeyMode);
            var incoming = (JsonObject)finance.LoadData().Data!.DeepClone();
            incoming["csharp_probe"] = "TEST-KEEP-PROBE";
            finance.WriteData(incoming);
            Assert.Equal("ok", finance.CheckIntegrity());
            Assert.Equal("dpapi", finance.KeyMode);
            var reread = finance.LoadData().Data!;
            Assert.Equal("TEST-TOP", reread["unknown_top"]!.GetValue<string>());
            Assert.Equal("TEST-KEEP", reread["records"]!["TEST-MANAGER"]!["unknown_legacy_field"]!.GetValue<string>());
            Assert.Equal("TEST-KEEP-PROBE", reread["csharp_probe"]!.GetValue<string>());
            Assert.Equal("pbkdf2_sha256$210000$TEST$TEST", reread["_finance_credentials"]!["settings"]!.GetValue<string>());
            Assert.Equal(keyBytesBefore, File.ReadAllBytes(keyFile)); // 不重写/不降级密钥

            // 损坏 DPAPI 密文/换用户加密无法解开：进入只读保护，不重建覆盖旧数据。
            var corrupt = (byte[])keyBytesBefore.Clone();
            corrupt[^1] ^= 0x7F;
            File.WriteAllBytes(keyFile, corrupt);
            var broken = new FinanceSecurity(dataFile, Path.Combine(dir, "logs"));
            Assert.Equal("key_unavailable", broken.CheckIntegrity());
            Assert.True(broken.ReadOnly);
            Assert.Throws<FinanceReadOnlyException>(() => broken.WriteData(new JsonObject { ["records"] = new JsonObject() }));
        }
        finally { try { Directory.Delete(dir, recursive: true); } catch (IOException) { } }
    }
}
