using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Hn.Backend.Auth;
using Hn.Backend.Data;
using Hn.Backend.Runtime;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace Hn.Backend.Tests;

/// <summary>P4-G 多源 Python 旧库迁移 CLI：真实结构夹具、只读源、历史/人工订正/硬规矩 20 保全、失败原子性、宿主启动。</summary>
public class BackendP4GMigrationTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "hn-backend-mig-" + Guid.NewGuid().ToString("N"));
    public BackendP4GMigrationTests() => Directory.CreateDirectory(_root);
    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private sealed class FakeWeChat : IWeChatSessionClient
    {
        public Task<WeChatSessionResult> ExchangeAsync(string code, string appId, string appSecret, CancellationToken cancellationToken = default)
            => Task.FromResult(WeChatSessionResult.Success(code.StartsWith("TEST-CODE-", StringComparison.Ordinal) ? code["TEST-CODE-".Length..] : "wx-" + code));
    }

    private static string Hex(char c, int n = 64) => new(c, n);
    private static string Sha256Hex(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    private static async Task ExecAsync(string dbPath, string sql)
    {
        var dir = Path.GetDirectoryName(dbPath); if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        await using var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false }.ToString());
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
        SqliteConnection.ClearAllPools();
    }

    private static async Task<Dictionary<string, JsonObject>> CreateRealisticSourcesAsync(string root)
    {
        Directory.CreateDirectory(root);
        var t = "2026-12-21 09:30:00";
        var financeJson = "{\"config\":{\"members\":[]}}";
        var oldSecJson = "{\"queued_timeout_hours\":99}";
        await ExecAsync(Path.Combine(root, "orders.db"), $"""
            CREATE TABLE files (id TEXT PRIMARY KEY, original_name TEXT NOT NULL, saved_name TEXT NOT NULL, path TEXT NOT NULL, size INTEGER NOT NULL, created_at TEXT NOT NULL,
                retention_hours INTEGER DEFAULT 0, page_count INTEGER DEFAULT 0, page_count_verified INTEGER DEFAULT 0, md5 TEXT DEFAULT '', openid TEXT DEFAULT '', publisher_client TEXT DEFAULT '', legacy_note TEXT);
            CREATE TABLE orders (id INTEGER PRIMARY KEY AUTOINCREMENT, file_id TEXT, file TEXT NOT NULL, copies INTEGER NOT NULL DEFAULT 1, status TEXT NOT NULL DEFAULT 'printing', created_at TEXT NOT NULL,
                openid TEXT DEFAULT '', duplex TEXT DEFAULT 'on', page_count INTEGER DEFAULT 1, price_per_page REAL DEFAULT 0.25, total_price REAL DEFAULT 0, is_free INTEGER DEFAULT 0,
                manual_status_by TEXT DEFAULT '', manual_status_at TEXT DEFAULT '', order_number TEXT DEFAULT '', remark TEXT DEFAULT '', delivery_enabled INTEGER DEFAULT 0,
                delivery_location TEXT DEFAULT '', delivery_percentage REAL DEFAULT 0, urgency TEXT DEFAULT '低', urgency_price REAL DEFAULT 0, cover_page INTEGER DEFAULT 0,
                cover_page_price REAL DEFAULT 0.10, pickup_address TEXT DEFAULT '', auto_print INTEGER DEFAULT 0, schedule_mode TEXT DEFAULT 'now', scheduled_at TEXT DEFAULT '',
                schedule_frozen INTEGER DEFAULT 0, schedule_frozen_at TEXT DEFAULT '', manual_user_by TEXT DEFAULT '', manual_user_at TEXT DEFAULT '',
                source TEXT DEFAULT '', owner_name TEXT DEFAULT '', is_admin_print INTEGER DEFAULT 0, client_request_id TEXT DEFAULT '', print_started_at TEXT DEFAULT '',
                received_client TEXT DEFAULT '', target_client TEXT DEFAULT '', submitted_by_client TEXT DEFAULT '', duplex_stage TEXT DEFAULT '', duplex_note TEXT DEFAULT '',
                coverage_avg REAL DEFAULT 0, coverage_equiv REAL DEFAULT 0, coverage_pages INTEGER DEFAULT 0, coverage_source TEXT DEFAULT '', reservation_date TEXT, reservation_time TEXT);
            CREATE TABLE order_files (id INTEGER PRIMARY KEY AUTOINCREMENT, order_id INTEGER NOT NULL, file_id TEXT, file_name TEXT NOT NULL, copies INTEGER DEFAULT 1, page_count INTEGER DEFAULT 1,
                price_per_page REAL DEFAULT 0.25, total_price REAL DEFAULT 0, is_free INTEGER DEFAULT 0, status TEXT NOT NULL DEFAULT 'printing', created_at TEXT NOT NULL,
                page_range TEXT DEFAULT '', operator_client TEXT DEFAULT '', duplex TEXT DEFAULT 'on', sort_index INTEGER DEFAULT 0, bundle_id TEXT DEFAULT '', bundle_label TEXT DEFAULT '',
                md_engine TEXT DEFAULT '', stage TEXT DEFAULT '', batch_id TEXT DEFAULT '', pass1_done_at TEXT DEFAULT '', sheets_expected INTEGER DEFAULT 0, sheets_counted INTEGER DEFAULT 0,
                image_orientation TEXT DEFAULT 'auto', simplex_pages TEXT DEFAULT '', blank_tail_exclude INTEGER DEFAULT 0, reject_reason TEXT DEFAULT '', locked_at TEXT DEFAULT '',
                last_operator_client TEXT DEFAULT '', needs_repricing INTEGER DEFAULT 0, page_count_verified INTEGER DEFAULT 0, legacy_note TEXT);
            CREATE TABLE print_runs (id INTEGER PRIMARY KEY AUTOINCREMENT, order_id INTEGER NOT NULL, order_file_id INTEGER NOT NULL DEFAULT 0, file_key TEXT NOT NULL DEFAULT '',
                client_run_id TEXT NOT NULL DEFAULT '', printed_at TEXT NOT NULL DEFAULT '', pages INTEGER NOT NULL DEFAULT 0, blanks INTEGER NOT NULL DEFAULT 0,
                cov_milli TEXT NOT NULL DEFAULT '', avg_cov REAL NOT NULL DEFAULT 0, equiv5 REAL NOT NULL DEFAULT 0, estimated_pages INTEGER NOT NULL DEFAULT 0,
                source TEXT NOT NULL DEFAULT 'gdi', measured_at TEXT NOT NULL DEFAULT '', UNIQUE(order_id, order_file_id, file_key, client_run_id));
            CREATE TABLE finance_config (id INTEGER PRIMARY KEY, data TEXT NOT NULL, updated_at TEXT NOT NULL, rev INTEGER DEFAULT 0);

            INSERT INTO files VALUES('f-cn', '合同.pdf', 'f-cn.pdf', 'uploads/f-cn.pdf', 2048, '{t}', 48, 6, 1, '{Hex('a')}', 'TEST-MIG-USER-A', 'TEST-PUB-CLIENT', 'legacy');
            INSERT INTO files VALUES('f-local', '本地单.pdf', 'f-local.pdf', '/legacy/local/f-local.pdf', 1024, '{t}', -1, 1, 0, '{Hex('b')}', 'local', 'TEST-PUB-CLIENT', 'legacy');

            INSERT INTO orders(id,file_id,file,copies,status,created_at,openid,duplex,page_count,price_per_page,total_price,is_free,manual_status_by,manual_status_at,order_number,remark,
                delivery_enabled,delivery_location,delivery_percentage,urgency,urgency_price,cover_page,cover_page_price,pickup_address,auto_print,schedule_mode,scheduled_at,
                schedule_frozen,schedule_frozen_at,manual_user_by,manual_user_at,source,owner_name,is_admin_print,client_request_id,print_started_at,received_client,target_client,
                submitted_by_client,duplex_stage,duplex_note,coverage_avg,coverage_equiv,coverage_pages,coverage_source,reservation_date,reservation_time)
                VALUES(101,'f-cn','合同.pdf',2,'sent','{t}','TEST-MIG-USER-A','on',6,0.3,3.6,0,'值班员甲','2026-12-21 10:01:00','HN-M-0001','历史订单',
                1,'前台',0.2,'高',0.5,1,0.10,'门口',0,'at','2026-12-22 09:00:00',1,'2026-12-22 09:00:05','管理员乙','2026-12-21 10:02:00',
                'wechat','门店甲',0,'REQ-1','2026-12-21 10:03:00','dev-a','dev-a','','done','',0.12,0.5,6,'gdi','old','old');
            INSERT INTO orders(id,file_id,file,copies,status,created_at,openid,duplex,page_count,price_per_page,total_price,is_free,order_number,remark,
                manual_status_by,manual_status_at,manual_user_by,manual_user_at,source,owner_name,is_admin_print,client_request_id,reservation_date)
                VALUES(102,NULL,'本地单.pdf',1,'sent','{t}','local','off',1,0.2,0.2,0,'HN-L-0002','本地历史单','','','门店管理员','2026-12-21 10:05:00','local','门店甲',1,'REQ-2','old');
            INSERT INTO orders(id,file_id,file,copies,status,created_at,openid,duplex,page_count,price_per_page,total_price,is_free,order_number,source,owner_name,is_admin_print,schedule_mode)
                VALUES(103,NULL,'内部测试.pdf',1,'failed','{t}','local','on',3,0.2,0.6,0,'HN-I-0003','local','门店甲',1,'now');

            INSERT INTO order_files(id,order_id,file_id,file_name,copies,page_count,price_per_page,total_price,is_free,status,created_at,page_range,operator_client,duplex,
                sort_index,bundle_id,bundle_label,image_orientation,simplex_pages,blank_tail_exclude,reject_reason,page_count_verified,legacy_note)
                VALUES(1001,101,'f-cn','合同.pdf',2,6,0.3,3.6,0,'sent','{t}','1-3,5','dev-a','on',1,'b1','集合 1','auto','1',0,'',1,'old');
            INSERT INTO order_files(id,order_id,file_id,file_name,copies,page_count,price_per_page,total_price,is_free,status,created_at,duplex,simplex_pages,reject_reason,page_count_verified)
                VALUES(1002,102,NULL,'本地单.pdf',1,1,0.2,0.2,0,'sent','{t}','off','', '',0);
            INSERT INTO order_files(id,order_id,file_id,file_name,copies,page_count,price_per_page,total_price,is_free,status,created_at,duplex,reject_reason)
                VALUES(1003,103,NULL,'内部测试.pdf',1,3,0.2,0.6,0,'failed','{t}','on','设备拒绝');

            INSERT INTO print_runs VALUES(2001,101,1001,'合同.pdf','run-1','{t}',6,1,'11,22,33',0.25,0.75,6,'gdi','{t}');
            INSERT INTO finance_config VALUES(1,'{financeJson}','{t}',7);
            """);

        await ExecAsync(Path.Combine(root, "users.db"), $"""
            CREATE TABLE users (openid TEXT PRIMARY KEY, nickname TEXT DEFAULT '', avatar_path TEXT DEFAULT '', updated_at TEXT NOT NULL, role TEXT DEFAULT 'guest', temp_until TEXT DEFAULT NULL,
                theme_mode TEXT DEFAULT 'auto', bound_openid TEXT DEFAULT '', removed_at TEXT DEFAULT NULL, removed_by TEXT DEFAULT '');
            CREATE TABLE license_keys (id INTEGER PRIMARY KEY AUTOINCREMENT, key TEXT UNIQUE NOT NULL, created_by TEXT NOT NULL, used_by TEXT DEFAULT NULL, validity_minutes INTEGER NOT NULL,
                created_at TEXT NOT NULL, expires_at TEXT NOT NULL, used_at TEXT DEFAULT NULL, type TEXT DEFAULT 'temp', order_id INTEGER DEFAULT NULL, status TEXT DEFAULT 'used');
            CREATE TABLE download_codes (id INTEGER PRIMARY KEY AUTOINCREMENT, code TEXT UNIQUE NOT NULL, family TEXT NOT NULL DEFAULT 'temp', mode TEXT NOT NULL DEFAULT 'periodic',
                created_by TEXT NOT NULL DEFAULT '', created_at TEXT NOT NULL, expires_at TEXT DEFAULT NULL, rotate_every_days INTEGER DEFAULT 0, grace_hours INTEGER DEFAULT 0,
                max_uses INTEGER DEFAULT NULL, max_devices INTEGER DEFAULT NULL, used_count INTEGER NOT NULL DEFAULT 0, device_count INTEGER NOT NULL DEFAULT 0, status TEXT NOT NULL DEFAULT 'active',
                superseded_by INTEGER DEFAULT NULL, note TEXT DEFAULT '', revoked_at TEXT DEFAULT NULL, revoked_by TEXT DEFAULT NULL, last_used_at TEXT DEFAULT NULL);
            CREATE TABLE download_grants (id INTEGER PRIMARY KEY AUTOINCREMENT, token_hash TEXT UNIQUE NOT NULL, code_id INTEGER NOT NULL, version TEXT NOT NULL, hwid TEXT DEFAULT '',
                ip TEXT DEFAULT '', ua TEXT DEFAULT '', created_at TEXT NOT NULL, expires_at TEXT NOT NULL, consumed_at TEXT DEFAULT NULL, hit_count INTEGER NOT NULL DEFAULT 0);
            CREATE TABLE app_flags (name TEXT PRIMARY KEY, value TEXT NOT NULL DEFAULT '', updated_at TEXT NOT NULL DEFAULT '', updated_by TEXT NOT NULL DEFAULT '');
            CREATE TABLE token_versions (openid TEXT PRIMARY KEY, version INTEGER NOT NULL DEFAULT 0, updated_at TEXT NOT NULL DEFAULT '');
            CREATE TABLE bind_keys (id INTEGER PRIMARY KEY AUTOINCREMENT, key TEXT UNIQUE NOT NULL, created_by TEXT NOT NULL, created_at TEXT NOT NULL, expires_at TEXT NOT NULL,
                status TEXT NOT NULL DEFAULT 'unused', used_by TEXT DEFAULT NULL, used_at TEXT DEFAULT NULL);

            INSERT INTO users VALUES('TEST-MIG-USER-A','迁移用户甲','uploads/avatars/a.png','{t}','user',NULL,'dark','wx-a',NULL,'');
            INSERT INTO users VALUES('TEST-MIG-TEMP','临时用户','','{t}',NULL,'2027-01-01 00:00:00',NULL,'',NULL,'');
            INSERT INTO users VALUES('TEST-MIG-REMOVED','已移除用户','','{t}','user',NULL,'auto','','2026-12-01 10:00:00','TEST-ADMIN-A');
            INSERT INTO license_keys(id,key,created_by,used_by,validity_minutes,created_at,expires_at,used_at,type,order_id,status)
                VALUES(1,'AAAA1111','TEST-SUPER-OPENID','TEST-MIG-USER-A',43200,'{t}','2027-01-20 00:00:00','2026-12-21 09:31:00','user',101,'used');
            INSERT INTO license_keys(id,key,created_by,used_by,validity_minutes,created_at,expires_at,used_at,type,order_id,status)
                VALUES(2,'BBBB2222','TEST-SUPER-OPENID',NULL,60,'{t}','2026-12-22 12:00:00',NULL,'temp',NULL,'unused');
            INSERT INTO license_keys(id,key,created_by,used_by,validity_minutes,created_at,expires_at,used_at,type,order_id,status)
                VALUES(3,'CCCC3333','TEST-SUPER-OPENID',NULL,60,'{t}','2027-12-22 12:00:00',NULL,'temp',NULL,'revoked');
            INSERT INTO license_keys(id,key,created_by,used_by,validity_minutes,created_at,expires_at,used_at,type,order_id,status)
                VALUES(4,'DDDD4444','TEST-SUPER-OPENID','TEST-MIG-REMOVED',43200,'2025-12-01 00:00:00','2026-01-01 00:00:00','2026-08-01 00:00:00','user',NULL,'used');
            INSERT INTO download_codes(id,code,family,created_by,created_at,expires_at,rotate_every_days,grace_hours,max_uses,max_devices,used_count,device_count,status,note,revoked_at,revoked_by,last_used_at)
                VALUES(1,'INTERNAL','internal','TEST-SUPER-OPENID','{t}',NULL,7,24,NULL,NULL,5,2,'active','内部码',NULL,NULL,'{t}');
            INSERT INTO download_codes(id,code,family,created_by,created_at,expires_at,grace_hours,max_uses,max_devices,used_count,device_count,status,note)
                VALUES(2,'TEMPCODE','temp','TEST-SUPER-OPENID','{t}','2026-12-25 00:00:00',0,2,2,2,1,'active','临时码');
            INSERT INTO download_codes(id,code,family,created_by,created_at,expires_at,grace_hours,max_uses,max_devices,used_count,device_count,status,note,revoked_at,revoked_by)
                VALUES(3,'OLDCODE0','temp','TEST-SUPER-OPENID','{t}','2026-12-30 00:00:00',12,9,0,0,0,'revoked','轮换旧码','2026-12-20 10:00:00','TEST-ADMIN-A');
            """);
        // 补齐 grants/app_flags/token_versions/bind_keys。
        await ExecAsync(Path.Combine(root, "users.db"), $"""
            INSERT INTO download_grants VALUES(301,'{Hex('c')}',1,'5.0.0','hw-1','TEST-IP','UA','{t}','2026-12-22 12:00:00',NULL,3);
            INSERT INTO download_grants VALUES(302,'{Hex('d')}',2,'5.0.0','hw-2','TEST-IP','UA','{t}','2026-12-22 12:00:00','{t}',1);
            INSERT INTO app_flags VALUES('download_channel_enabled','1','2026-12-01 00:00:00','TEST-ADMIN-A');
            INSERT INTO app_flags VALUES('security_config','{oldSecJson}','2026-12-01 00:00:00','TEST-ADMIN-A');
            INSERT INTO token_versions VALUES('TEST-MIG-USER-A',7,'{t}');
            INSERT INTO bind_keys VALUES(1,'BINDKEY1','TEST-MIG-USER-A','{t}','2027-01-01 00:00:00','unused',NULL,NULL);
            INSERT INTO bind_keys VALUES(2,'BINDKEY2','TEST-MIG-USER-A','{t}','2027-01-01 00:00:00','used','TEST-MIG-USER-A','{t}');
            """);

        await ExecAsync(Path.Combine(root, "fonts", "fonts.db"), $"""
            CREATE TABLE fonts (id TEXT PRIMARY KEY, sha256 TEXT NOT NULL UNIQUE, size INTEGER NOT NULL, ext TEXT NOT NULL, family TEXT, full_name TEXT, ps_name TEXT, aliases TEXT NOT NULL,
                status TEXT NOT NULL DEFAULT 'ok', glyphs INTEGER DEFAULT 0, variable INTEGER DEFAULT 0, license TEXT DEFAULT 'unknown', source_kind TEXT NOT NULL, source_client_id TEXT,
                created_at TEXT NOT NULL, download_count INTEGER DEFAULT 0);
            CREATE TABLE font_wants (key TEXT PRIMARY KEY, raw TEXT NOT NULL, raws TEXT NOT NULL, status TEXT NOT NULL, font_id TEXT, note TEXT, first_seen TEXT NOT NULL, last_seen TEXT NOT NULL,
                request_count INTEGER DEFAULT 0, device_count INTEGER DEFAULT 0);
            CREATE TABLE font_want_devices (key TEXT, client_id TEXT, first_seen TEXT, last_seen TEXT, hits INTEGER DEFAULT 0, PRIMARY KEY(key, client_id));
            CREATE TABLE font_holds (font_id TEXT, client_id TEXT, declared_at TEXT, PRIMARY KEY(font_id, client_id));
            CREATE TABLE font_downloads (id INTEGER PRIMARY KEY AUTOINCREMENT, font_id TEXT NOT NULL, client_id TEXT, at TEXT NOT NULL, ok INTEGER DEFAULT 1);
            INSERT INTO fonts VALUES('font1','{Sha256Hex("font-fixture-1")}',12345,'ttf','思源黑体','Source Han Sans','SourceHanSansCN', '["思源黑体","Source Han"]', 'ok', 123, 0, 'OFL', 'seed', NULL, '{t}', 2);
            INSERT INTO font_wants VALUES('w1','缺字一','["缺字一"]','missing',NULL,'缺字','{t}','{t}',2,1);
            INSERT INTO font_want_devices VALUES('w1','dev-a','{t}','{t}',2);
            INSERT INTO font_holds VALUES('font1','dev-a','{t}');
            INSERT INTO font_downloads VALUES(1,'font1','dev-a','{t}',1);
            """);

        var devId = "TEST-MIG-DEV-A";
        var secretKey = Sha256Hex("device_secret:" + devId)[..32];
        var issuedTs = new DateTimeOffset(2026, 12, 21, 10, 0, 0, TimeSpan.FromHours(8)).ToUnixTimeSeconds();
        var devices = new JsonObject
        {
            [devId] = new JsonObject
            {
                ["device_name"] = "门店电脑甲", ["owner_name"] = "门店甲", ["first_seen"] = "2026-11-01 08:00:00", ["last_seen"] = "2026-12-21 10:00:00",
                ["sched_proto"] = 3, ["token_hash"] = Sha256Hex("token-fixture-a"), ["scopes"] = new JsonArray("print", "admin"),
                ["token_issued_at"] = "2026-12-01 08:00:00", ["revoked_at"] = "", ["label"] = "门店机",
                ["printer"] = new JsonObject
                {
                    ["queue"] = "M232", ["driver"] = "驱动A", ["port"] = "USB001", ["probe_auto_duplex"] = false, ["probe_at"] = "2026-12-20 09:00:00",
                    ["manual_auto_duplex"] = true, ["manual_by"] = "值班员甲", ["manual_at"] = "2026-12-21 09:00:00",
                    ["queues"] = new JsonObject
                    {
                        ["M232"] = new JsonObject { ["driver"] = "驱动A", ["port"] = "USB001", ["manual_auto_duplex"] = true, ["manual_by"] = "值班员甲", ["manual_at"] = "2026-12-21 09:00:00", ["probe_auto_duplex"] = false, ["probe_at"] = "2026-12-20 09:00:00" },
                        ["LaserJet 1020"] = new JsonObject { ["driver"] = "驱动B", ["port"] = "USB002", ["probe_auto_duplex"] = false, ["probe_at"] = "2026-12-20 09:05:00" },
                        ["HP Only"] = new JsonObject { ["driver"] = "驱动C", ["port"] = "USB003" },
                    },
                },
            },
            ["TEST-MIG-DEV-B"] = new JsonObject
            {
                ["device_name"] = "门店电脑乙", ["first_seen"] = "2026-11-02 08:00:00", ["last_seen"] = "2026-12-21 09:00:00",
                ["token_hash"] = "", ["scopes"] = new JsonArray("print"), ["token_issued_at"] = "2026-12-01 08:00:00", ["revoked_at"] = "2026-12-20 08:00:00",
                ["printer"] = new JsonObject { ["queue"] = "HP 1018", ["manual_auto_duplex"] = false, ["manual_by"] = "值班员乙", ["manual_at"] = "2026-12-19 08:00:00" },
            },
        };
        var devicesFile = Path.Combine(root, "devices.json");
        File.WriteAllText(devicesFile, devices.ToJsonString(), new UTF8Encoding(false));
        var secretsFile = Path.Combine(root, "device_secrets.json");
        File.WriteAllText(secretsFile, new JsonObject
        {
            [secretKey] = new JsonObject { ["secret_hash"] = Sha256Hex("secret-fixture-a"), ["issued_at_ts"] = issuedTs, ["last_used_at"] = issuedTs + 60, ["rotated_for_legacy"] = true },
        }.ToJsonString(), new UTF8Encoding(false));
        Directory.CreateDirectory(Path.Combine(root, "uploads"));
        var securityFile = Path.Combine(root, "uploads", "security_config.json");
        File.WriteAllText(securityFile, new JsonObject
        {
            ["user_quota_mb"] = 1024, ["publisher_quota_mb"] = 2048, ["disk_min_free_mb"] = 5120, ["queued_timeout_hours"] = 12,
            ["upload_rate_limit"] = 25, ["submit_order_rate_limit"] = 21, ["device_login_rate_limit"] = 31, ["redeem_rate_limit"] = 9, ["log_report_rate_limit"] = 33,
        }.ToJsonString(), new UTF8Encoding(false));
        var claimFile = Path.Combine(root, "printer_claim.json");
        File.WriteAllText(claimFile, new JsonObject
        {
            ["claiming_devices"] = new JsonObject { [devId] = new JsonObject { ["claimed_at"] = "2026-12-21 09:59:00", ["owner_name"] = "门店甲" } },
        }.ToJsonString(), new UTF8Encoding(false));
        var retentionFile = Path.Combine(root, "uploads", "retention_config.json");
        File.WriteAllText(retentionFile, "{\"days\":5,\"hours\":6}", new UTF8Encoding(false));
        return new Dictionary<string, JsonObject>();
    }

    private static string HashFile(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    private static async Task<SqliteConnectionFactory> StartHostAsync(string dst, string workRoot)
    {
        var options = new BackendOptions
        {
            DatabasePath = dst, ConversionLockDirectory = Path.Combine(workRoot, "locks"),
            PricingPath = Path.Combine(workRoot, "pricing.json"), RetentionConfigPath = Path.Combine(workRoot, "retention_config.json"),
            AvatarDirectory = Path.Combine(workRoot, "avatars"), UploadDirectory = Path.Combine(workRoot, "uploads"), FontDirectory = Path.Combine(workRoot, "fonts"),
            PublicBaseUrl = "https://cloud.example.test", LoginTokenSecret = "TEST-MIGRATION-LOGIN-SECRET-0123456789",
            SuperAdminOpenId = "TEST-SUPER-OPENID", AdminOpenIds = new[] { "TEST-ADMIN-A", "TEST-ADMIN-B" },
            LegacyPrinterToken = "TEST-LEGACY-PRINTER-TOKEN", WeChatAppId = "TEST-WX-APPID", WeChatAppSecret = "TEST-WX-SECRET-NOT-REAL",
            SchedulerEnabled = false, DownloadCosReady = false,
        };
        Directory.CreateDirectory(workRoot);
        var app = BackendApplication.Create(new[] { "--urls", "http://127.0.0.1:0" }, options, new FakeWeChat());
        await app.StartAsync();
        try
        {
            var addr = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
            using var http = new HttpClient { BaseAddress = new Uri(addr), Timeout = TimeSpan.FromSeconds(30) };
            using (var loginReq = new HttpRequestMessage(HttpMethod.Post, "/api/login") { Content = new StringContent(new JsonObject { ["code"] = "TEST-CODE-TEST-MIG-USER-A" }.ToJsonString(), Encoding.UTF8, "application/json") })
            {
                using var login = await http.SendAsync(loginReq);
                var txt = await login.Content.ReadAsStringAsync();
                Assert.True(login.StatusCode == System.Net.HttpStatusCode.OK, txt);
                var token = JsonNode.Parse(txt)!["token"]!.GetValue<string>();
                using var meReq = new HttpRequestMessage(HttpMethod.Get, "/api/profile");
                meReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                using var me = await http.SendAsync(meReq);
                var meTxt = await me.Content.ReadAsStringAsync();
                Assert.True(me.StatusCode == System.Net.HttpStatusCode.OK, meTxt);
                Assert.Equal("迁移用户甲", JsonNode.Parse(meTxt)!["nickname"]!.GetValue<string>());
                using var profReq = new HttpRequestMessage(HttpMethod.Post, "/api/profile") { Content = new StringContent(new JsonObject { ["nickname"] = "迁移后昵称" }.ToJsonString(), Encoding.UTF8, "application/json") };
                profReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                using var prof = await http.SendAsync(profReq);
                Assert.Equal(System.Net.HttpStatusCode.OK, prof.StatusCode);
                using var retReq = new HttpRequestMessage(HttpMethod.Get, "/api/retention_config");
                using var ret = await http.SendAsync(retReq);
                var retText = await ret.Content.ReadAsStringAsync();
                Assert.True(ret.StatusCode == System.Net.HttpStatusCode.OK, retText);
                Assert.Equal(126, JsonNode.Parse(retText)!["server_retention_hours"]!.GetValue<int>());
            }
            return app.Services.GetRequiredService<SqliteConnectionFactory>();
        }
        finally
        {
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }

    [Fact]
    public async Task Migrates_multi_source_python_fixtures_preserves_history_source_integrity_and_host_can_boot_rw()
    {
        var src = Path.Combine(_root, "src"); await CreateRealisticSourcesAsync(src);
        var dstDir = Path.Combine(_root, "out"); Directory.CreateDirectory(dstDir);
        var dst = Path.Combine(dstDir, "backend.db");
        var sourceFiles = Directory.GetFiles(src, "*", SearchOption.AllDirectories).OrderBy(p => p, StringComparer.Ordinal).ToList();
        var before = sourceFiles.ToDictionary(p => p, HashFile, StringComparer.Ordinal);

        var stdout = new StringWriter(); var stderr = new StringWriter();
        var exit = await PythonDbMigrator.RunAsync(new[] { "--migrate-python-db", src, dst }, stdout, stderr);
        Assert.True(exit == 0, $"exit={exit} stderr={stderr} stdout={stdout}");
        Assert.Equal("", stderr.ToString());
        var after = sourceFiles.ToDictionary(p => p, HashFile, StringComparer.Ordinal);
        foreach (var kv in before) Assert.Equal(kv.Value, after[kv.Key]);
        Assert.Equal(sourceFiles.Count, Directory.GetFiles(src, "*", SearchOption.AllDirectories).Length); // 源库/JSON 未被创建 WAL/SHM 等新文件
        Assert.Empty(Directory.GetFiles(dstDir, "*.migrating-*"));
        var summary = JsonNode.Parse(stdout.ToString())!.AsObject();
        Assert.True(summary["success"]!.GetValue<bool>());
        Assert.Equal("ok", summary["integrity_check"]!.GetValue<string>());
        Assert.Equal(8, summary["schema_version"]!.GetValue<int>());

        await using (var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dst, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString()))
        {
            await conn.OpenAsync();
            async Task<long> Count(string t) { await using var q = conn.CreateCommand(); q.CommandText = $"SELECT COUNT(*) FROM \"{t}\""; return Convert.ToInt64(await q.ExecuteScalarAsync(), CultureInfo.InvariantCulture); }
            async Task<string> Text(string sql) { await using var q = conn.CreateCommand(); q.CommandText = sql; return Convert.ToString(await q.ExecuteScalarAsync(), CultureInfo.InvariantCulture) ?? ""; }
            Assert.Equal(2, await Count("files"));
            Assert.Equal(3, await Count("orders"));
            Assert.Equal(3, await Count("order_files"));
            Assert.Equal(1, await Count("print_runs"));
            Assert.Equal(4, await Count("license_keys"));
            Assert.Equal(1, await Count("user_removal_records"));
            Assert.Equal(3, await Count("download_codes"));
            Assert.Equal(2, await Count("download_grants"));
            Assert.Equal(1, await Count("token_versions"));
            Assert.Equal(2, await Count("bind_keys"));
            Assert.Equal(1, await Count("fonts"));
            Assert.Equal(1, await Count("font_wants"));
            Assert.Equal(1, await Count("font_want_devices"));
            Assert.Equal(1, await Count("font_holds"));
            Assert.Equal(1, await Count("font_downloads"));
            Assert.Equal(2, await Count("devices"));
            Assert.Equal(2, await Count("device_tokens"));
            Assert.Equal(4, await Count("device_capabilities"));
            Assert.Equal(1, await Count("device_credentials"));

            Assert.Equal("合同.pdf", await Text("SELECT original_name FROM files WHERE id='f-cn'"));
            Assert.Equal("application/pdf", await Text("SELECT mime FROM files WHERE id='f-cn'"));
            Assert.Equal("48", await Text("SELECT retention_hours FROM files WHERE id='f-cn'"));
            Assert.Equal("1", await Text("SELECT page_count_verified FROM files WHERE id='f-cn'"));
            Assert.Equal("门店管理员", await Text("SELECT manual_user_by FROM orders WHERE id=102"));
            Assert.Equal("管理员乙", await Text("SELECT manual_user_by FROM orders WHERE id=101"));
            Assert.Equal("值班员甲", await Text("SELECT manual_status_by FROM orders WHERE id=101"));
            Assert.Equal("0.1", await Text("SELECT cover_page_price FROM orders WHERE id=101"));
            Assert.Equal("1", await Text("SELECT schedule_frozen FROM orders WHERE id=101"));
            Assert.Equal("wechat", await Text("SELECT source FROM orders WHERE id=101"));
            Assert.Equal("local", await Text("SELECT source FROM orders WHERE id=102"));
            Assert.Equal("1", await Text("SELECT is_admin_print FROM orders WHERE id=102"));
            Assert.Equal("1-3,5", await Text("SELECT page_range FROM order_files WHERE id=1001"));
            Assert.Equal("1", await Text("SELECT sort_index FROM order_files WHERE id=1001"));
            Assert.Equal("b1", await Text("SELECT bundle_id FROM order_files WHERE id=1001"));
            Assert.Equal("1-3,5", await Text("SELECT page_range_original FROM order_files WHERE id=1001"));
            Assert.Equal("0.25", await Text("SELECT avg_cov FROM print_runs WHERE id=2001"));
            Assert.Equal("7", await Text("SELECT rev FROM finance_config WHERE id=1"));
            Assert.Equal("已移除用户", await Text("SELECT u.nickname FROM user_removal_records r JOIN users u ON u.openid=r.openid"));
            Assert.Equal("TEST-ADMIN-A", await Text("SELECT removed_by FROM user_removal_records"));
            Assert.Equal("user", await Text("SELECT previous_role FROM user_removal_records"));
            Assert.Equal("user", await Text("SELECT role FROM users WHERE openid='TEST-MIG-USER-A'"));
            Assert.Equal("dark", await Text("SELECT theme_mode FROM users WHERE openid='TEST-MIG-USER-A'"));
            Assert.Equal("used", await Text("SELECT status FROM license_keys WHERE key='AAAA1111'"));
            Assert.Equal("101", await Text("SELECT order_id FROM license_keys WHERE key='AAAA1111'"));
            Assert.Equal("unused", await Text("SELECT status FROM license_keys WHERE key='BBBB2222'"));
            Assert.Equal("revoked", await Text("SELECT status FROM license_keys WHERE key='CCCC3333'"));
            Assert.Equal("2026-01-01 00:00:00", await Text("SELECT expires_at FROM license_keys WHERE key='DDDD4444'")); // 历史过期密钥保留
            Assert.Equal("1", await Text("SELECT permanent FROM download_codes WHERE id=1"));
            Assert.Equal("0", await Text("SELECT permanent FROM download_codes WHERE id=2"));
            Assert.Equal("2026-12-20 22:00:00", await Text("SELECT grace_expires_at FROM download_codes WHERE id=3")); // revoked_at + grace_hours 12
            Assert.Equal("3", await Text("SELECT hit_count FROM download_grants WHERE id=301"));
            Assert.Equal("2026-12-21 09:30:00", await Text("SELECT consumed_at FROM download_grants WHERE id=302"));
            Assert.Equal("1", await Text("SELECT value FROM app_flags WHERE key='download_channel_enabled'"));
            Assert.Equal("12", await Text("SELECT json_extract(value,'$.queued_timeout_hours') FROM app_flags WHERE key='security_config'"));
            Assert.Equal("5", await Text("SELECT value FROM app_flags WHERE key='storage_retention_days'"));
            Assert.Equal("6", await Text("SELECT value FROM app_flags WHERE key='storage_retention_hours'"));
            Assert.Equal("7", await Text("SELECT version FROM token_versions WHERE openid='TEST-MIG-USER-A'"));
            Assert.Equal("used", await Text("SELECT status FROM bind_keys WHERE id=2"));
            Assert.Equal("思源黑体", await Text("SELECT family FROM fonts WHERE id='font1'"));
            Assert.Equal("2", await Text("SELECT request_count FROM font_wants WHERE key='w1'"));
            Assert.Equal("1", await Text("SELECT device_count FROM font_wants WHERE key='w1'"));
            Assert.Equal("门店电脑甲", await Text("SELECT device_name FROM devices WHERE client_id='TEST-MIG-DEV-A'"));
            Assert.Equal("1", await Text("SELECT claiming FROM devices WHERE client_id='TEST-MIG-DEV-A'"));
            Assert.Equal("2026-12-21 09:59:00", await Text("SELECT claimed_at FROM devices WHERE client_id='TEST-MIG-DEV-A'"));
            Assert.Equal("门店甲", await Text("SELECT owner_name FROM devices WHERE client_id='TEST-MIG-DEV-A'"));
            Assert.Equal("3", await Text("SELECT sched_proto FROM devices WHERE client_id='TEST-MIG-DEV-A'"));
            Assert.Equal("print,admin", await Text("SELECT scopes FROM device_tokens WHERE client_id='TEST-MIG-DEV-A'"));
            Assert.Equal("", await Text("SELECT token_hash FROM device_tokens WHERE client_id='TEST-MIG-DEV-B'"));
            Assert.Equal("2026-12-20 08:00:00", await Text("SELECT revoked_at FROM device_tokens WHERE client_id='TEST-MIG-DEV-B'"));
            Assert.Equal("2026-12-21 10:00:00", await Text("SELECT issued_at FROM device_credentials"));
            Assert.Equal("2026-12-21 10:01:00", await Text("SELECT last_used_at FROM device_credentials"));
            Assert.Equal("1", await Text("SELECT auto_duplex FROM device_capabilities WHERE client_id='TEST-MIG-DEV-A' AND queue_name='m232'"));
            Assert.Equal("manual", await Text("SELECT source FROM device_capabilities WHERE client_id='TEST-MIG-DEV-A' AND queue_name='m232'"));
            Assert.Equal("值班员甲", await Text("SELECT updated_by FROM device_capabilities WHERE client_id='TEST-MIG-DEV-A' AND queue_name='m232'"));
            Assert.Equal("0", await Text("SELECT auto_duplex FROM device_capabilities WHERE client_id='TEST-MIG-DEV-A' AND queue_name='laserjet 1020'"));
            Assert.Equal("probe", await Text("SELECT source FROM device_capabilities WHERE client_id='TEST-MIG-DEV-A' AND queue_name='laserjet 1020'"));
            Assert.Equal("unknown", await Text("SELECT source FROM device_capabilities WHERE client_id='TEST-MIG-DEV-A' AND queue_name='hp only'"));
            Assert.Equal("", await Text("SELECT COALESCE(auto_duplex,'') FROM device_capabilities WHERE client_id='TEST-MIG-DEV-A' AND queue_name='hp only'"));
            Assert.Equal("0", await Text("SELECT auto_duplex FROM device_capabilities WHERE client_id='TEST-MIG-DEV-B' AND queue_name='hp 1018'"));
            Assert.Equal("manual", await Text("SELECT source FROM device_capabilities WHERE client_id='TEST-MIG-DEV-B' AND queue_name='hp 1018'"));
        }

        // 宿主直接启动迁移库：schema 不再变更、读迁移用户/订单、写昵称均正常。
        var factory = await StartHostAsync(dst, Path.Combine(_root, "host"));
        await using var hconn = await factory.OpenAsync(readOnly: true);
        await using var hcmd = hconn.CreateCommand();
        hcmd.CommandText = "SELECT nickname FROM users WHERE openid='TEST-MIG-USER-A'";
        Assert.Equal("迁移后昵称", (string?)await hcmd.ExecuteScalarAsync());
    }

    [Fact]
    public async Task Migrates_legacy_missing_columns_with_defaults_and_skips_missing_optional_sources()
    {
        var src = Path.Combine(_root, "old-src"); Directory.CreateDirectory(src);
        await ExecAsync(Path.Combine(src, "orders.db"), """
            CREATE TABLE files (id TEXT PRIMARY KEY, original_name TEXT NOT NULL, saved_name TEXT NOT NULL, path TEXT NOT NULL, size INTEGER NOT NULL, created_at TEXT NOT NULL);
            CREATE TABLE orders (id INTEGER PRIMARY KEY AUTOINCREMENT, file_id TEXT, file TEXT NOT NULL, copies INTEGER NOT NULL, status TEXT NOT NULL DEFAULT 'printing', created_at TEXT NOT NULL, openid TEXT DEFAULT '');
            CREATE TABLE order_files (id INTEGER PRIMARY KEY AUTOINCREMENT, order_id INTEGER NOT NULL, file_id TEXT, file_name TEXT NOT NULL, copies INTEGER DEFAULT 1, page_count INTEGER DEFAULT 1,
                price_per_page REAL DEFAULT 0.25, total_price REAL DEFAULT 0, is_free INTEGER DEFAULT 0, status TEXT NOT NULL DEFAULT 'printing', created_at TEXT NOT NULL);
            INSERT INTO files VALUES('old-f1','旧文件.pdf','old-f1.pdf','uploads/old-f1.pdf',100,'2025-01-01 00:00:00');
            INSERT INTO orders(id,file_id,file,copies,status,created_at) VALUES(11,'old-f1','旧文件.pdf',2,'sent','2025-01-01 00:00:00');
            INSERT INTO orders(id,file_id,file,copies,status,created_at,openid) VALUES(12,'old-f1','旧本地.pdf',1,'sent','2025-01-01 00:00:00','local');
            INSERT INTO order_files(id,order_id,file_id,file_name,copies,page_count,price_per_page,total_price,is_free,status,created_at)
                VALUES(21,11,'old-f1','旧文件.pdf',2,4,0.25,2.0,0,'sent','2025-01-01 00:00:00');
            """);
        await ExecAsync(Path.Combine(src, "users.db"), """
            CREATE TABLE users (openid TEXT PRIMARY KEY, nickname TEXT DEFAULT '', avatar_path TEXT DEFAULT '', updated_at TEXT NOT NULL);
            CREATE TABLE license_keys (id INTEGER PRIMARY KEY AUTOINCREMENT, key TEXT UNIQUE NOT NULL, created_by TEXT NOT NULL, used_by TEXT DEFAULT NULL, validity_minutes INTEGER NOT NULL,
                created_at TEXT NOT NULL, expires_at TEXT NOT NULL, used_at TEXT DEFAULT NULL);
            INSERT INTO users VALUES('OLD-USER','旧用户','','2025-01-01 00:00:00');
            INSERT INTO license_keys VALUES(1,'OLDUNUSED','OLD-USER',NULL,60,'2025-01-01 00:00:00','2026-01-01 00:00:00',NULL);
            INSERT INTO license_keys VALUES(2,'OLDUSED00','OLD-USER','OLD-USER',60,'2025-01-01 00:00:00','2026-01-01 00:00:00','2025-01-01 00:00:01');
            """);
        var dst = Path.Combine(_root, "old-out", "backend.db");
        var stdout = new StringWriter(); var stderr = new StringWriter();
        var exit = await PythonDbMigrator.RunAsync(new[] { "--migrate-python-db", src, dst }, stdout, stderr);
        Assert.True(exit == 0, $"exit={exit} stderr={stderr} stdout={stdout}");
        var summary = JsonNode.Parse(stdout.ToString())!.AsObject();
        var warnings = summary["warnings"]!.AsArray().Select(n => n!.GetValue<string>()).ToList();
        Assert.Contains(warnings, w => w.Contains("users.db 不存在", StringComparison.Ordinal) || w.Contains("fonts.db 不存在", StringComparison.Ordinal) || w.Contains("devices.json", StringComparison.Ordinal));
        await using (var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dst, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString()))
        {
            await conn.OpenAsync();
            async Task<string> Text(string sql) { await using var q = conn.CreateCommand(); q.CommandText = sql; return Convert.ToString(await q.ExecuteScalarAsync(), CultureInfo.InvariantCulture) ?? ""; }
            Assert.Equal("wechat", await Text("SELECT source FROM orders WHERE id=11"));
            Assert.Equal("local", await Text("SELECT source FROM orders WHERE id=12"));
            Assert.Equal("now", await Text("SELECT schedule_mode FROM orders WHERE id=11"));
            Assert.Equal("on", await Text("SELECT duplex FROM orders WHERE id=11"));
            Assert.Equal("", await Text("SELECT owner_name FROM orders WHERE id=11"));
            Assert.Equal("0", await Text("SELECT page_count FROM files WHERE id='old-f1'"));
            Assert.Equal("0", await Text("SELECT page_count_verified FROM files WHERE id='old-f1'"));
            Assert.Equal("0", await Text("SELECT sort_index FROM order_files WHERE id=21"));
            Assert.Equal("1", await Text("SELECT page_count_verified FROM order_files WHERE id=21"));
            Assert.Equal("guest", await Text("SELECT role FROM users WHERE openid='OLD-USER'"));
            Assert.Equal("auto", await Text("SELECT theme_mode FROM users WHERE openid='OLD-USER'"));
            Assert.Equal("", await Text("SELECT COALESCE(temp_until,'') FROM users WHERE openid='OLD-USER'"));
            Assert.Equal("unused", await Text("SELECT status FROM license_keys WHERE key='OLDUNUSED'"));
            Assert.Equal("used", await Text("SELECT status FROM license_keys WHERE key='OLDUSED00'"));
            Assert.Equal("temp", await Text("SELECT type FROM license_keys WHERE key='OLDUNUSED'"));
            Assert.Equal("0", await Text("SELECT COUNT(*) FROM user_removal_records"));
        }
    }

    [Fact]
    public async Task Failed_migration_preserves_existing_destination_and_leaves_no_temp_files()
    {
        var src = Path.Combine(_root, "bad-src"); Directory.CreateDirectory(src);
        File.WriteAllText(Path.Combine(src, "orders.db"), "not a sqlite database");
        var dstDir = Path.Combine(_root, "bad-out"); Directory.CreateDirectory(dstDir);
        var dst = Path.Combine(dstDir, "backend.db");
        var sentinel = Encoding.UTF8.GetBytes("EXISTING-DESTINATION-MUST-SURVIVE");
        await File.WriteAllBytesAsync(dst, sentinel);
        var stdout = new StringWriter(); var stderr = new StringWriter();
        var exit = await PythonDbMigrator.RunAsync(new[] { "--migrate-python-db", src, dst }, stdout, stderr);
        Assert.Equal(1, exit);
        Assert.False(string.IsNullOrWhiteSpace(stderr.ToString()));
        Assert.Equal(sentinel, await File.ReadAllBytesAsync(dst));
        Assert.Empty(Directory.GetFiles(dstDir, "*.migrating-*"));

        // 输出目录中留下的其他普通文件不应被误判：换成一个合法 orders.db + 损坏 devices.json，验证同样保留原目标。
        var src2 = Path.Combine(_root, "bad-json"); Directory.CreateDirectory(src2);
        await ExecAsync(Path.Combine(src2, "orders.db"), "CREATE TABLE files (id TEXT PRIMARY KEY, original_name TEXT, saved_name TEXT, path TEXT, size INTEGER, created_at TEXT);");
        File.WriteAllText(Path.Combine(src2, "devices.json"), "{broken json");
        stdout = new StringWriter(); stderr = new StringWriter();
        exit = await PythonDbMigrator.RunAsync(new[] { "--migrate-python-db", src2, dst }, stdout, stderr);
        Assert.Equal(1, exit);
        Assert.Equal(sentinel, await File.ReadAllBytesAsync(dst));
        Assert.Empty(Directory.GetFiles(dstDir, "*.migrating-*"));

        // 输出与输入同一文件必须拒绝，绝不覆盖源库。
        var srcHash = HashFile(Path.Combine(src2, "orders.db"));
        exit = await PythonDbMigrator.RunAsync(new[] { "--migrate-python-db", src2, Path.Combine(src2, "orders.db") }, stdout, stderr);
        Assert.Equal(1, exit);
        Assert.Equal(srcHash, HashFile(Path.Combine(src2, "orders.db")));
    }

    [Fact]
    public async Task Overwrites_existing_wal_destination_removing_stale_sidecars_keeps_integrity()
    {
        var src = Path.Combine(_root, "wal-src"); Directory.CreateDirectory(src);
        await ExecAsync(Path.Combine(src, "orders.db"), """
            CREATE TABLE files (id TEXT PRIMARY KEY, original_name TEXT, saved_name TEXT, path TEXT, size INTEGER, created_at TEXT);
            CREATE TABLE orders (id INTEGER PRIMARY KEY AUTOINCREMENT, file_id TEXT, file TEXT NOT NULL, copies INTEGER DEFAULT 1, status TEXT NOT NULL DEFAULT 'queued', created_at TEXT NOT NULL);
            CREATE TABLE order_files (id INTEGER PRIMARY KEY AUTOINCREMENT, order_id INTEGER NOT NULL, file_id TEXT, file_name TEXT NOT NULL, copies INTEGER DEFAULT 1, page_count INTEGER DEFAULT 1, price_per_page REAL DEFAULT 0.25, total_price REAL DEFAULT 0, is_free INTEGER DEFAULT 0, status TEXT NOT NULL DEFAULT 'queued', created_at TEXT NOT NULL);
            INSERT INTO orders(id,file,status,created_at) VALUES(1,'TEST-new-order.pdf','queued','2026-12-21 10:00:00');
            """);
        var dstDir = Path.Combine(_root, "wal-out"); Directory.CreateDirectory(dstDir);
        var dst = Path.Combine(dstDir, "backend.db");
        await SqliteDatabase.InitializeAsync(new SqliteConnectionFactory(dst));
        await ExecAsync(dst, "INSERT INTO app_flags(key,value,updated_at) VALUES('old_marker','1','2026-12-01 00:00:00'); PRAGMA wal_checkpoint(TRUNCATE);");
        SqliteConnection.ClearAllPools();
        // 模拟已有 WAL 库留下的边车（若旧库关闭后未清理/断电恢复残留），替换必须移走而不能让旧页回放到新库。
        await File.WriteAllTextAsync(dst + "-wal", "STALE-WAL-MUST-NOT-SURVIVE");
        await File.WriteAllTextAsync(dst + "-shm", "STALE-SHM-MUST-NOT-SURVIVE");
        await File.WriteAllTextAsync(dst + "-journal", "STALE-JOURNAL-MUST-NOT-SURVIVE");
        var stdout = new StringWriter(); var stderr = new StringWriter();
        var exit = await PythonDbMigrator.RunAsync(new[] { "--migrate-python-db", src, dst }, stdout, stderr);
        Assert.True(exit == 0, $"exit={exit} stderr={stderr} stdout={stdout}");
        Assert.False(File.Exists(dst + "-wal"));
        Assert.False(File.Exists(dst + "-shm"));
        Assert.False(File.Exists(dst + "-journal"));
        Assert.Empty(Directory.GetFiles(dstDir, "*.prevmove-*"));
        await using var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dst, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        await conn.OpenAsync();
        await using (var ic = conn.CreateCommand()) { ic.CommandText = "PRAGMA integrity_check"; Assert.Equal("ok", (string?)await ic.ExecuteScalarAsync()); }
        await using (var cnt = conn.CreateCommand())
        {
            cnt.CommandText = "SELECT COUNT(*) FROM orders WHERE id=1 AND file='TEST-new-order.pdf'";
            Assert.Equal(1L, Convert.ToInt64(await cnt.ExecuteScalarAsync(), CultureInfo.InvariantCulture));
        }
        await using (var old = conn.CreateCommand())
        {
            old.CommandText = "SELECT COUNT(*) FROM app_flags WHERE key='old_marker'";
            Assert.Equal(0L, Convert.ToInt64(await old.ExecuteScalarAsync(), CultureInfo.InvariantCulture));
        }
    }

    [Fact]
    public async Task V8_migration_preserves_station_batches_station_events_all_audit_columns_and_counts_fk_warnings()
    {
        var src = Path.Combine(_root, "v8-src");
        Directory.CreateDirectory(src);
        await ExecAsync(Path.Combine(src, "orders.db"), """
            CREATE TABLE files (id TEXT PRIMARY KEY, original_name TEXT NOT NULL, saved_name TEXT NOT NULL, path TEXT NOT NULL, size INTEGER NOT NULL, created_at TEXT NOT NULL);
            CREATE TABLE orders (id INTEGER PRIMARY KEY AUTOINCREMENT, file_id TEXT, file TEXT NOT NULL, copies INTEGER NOT NULL DEFAULT 1,
                status TEXT NOT NULL DEFAULT 'printing', created_at TEXT NOT NULL, openid TEXT DEFAULT '');
            CREATE TABLE order_files (id INTEGER PRIMARY KEY AUTOINCREMENT, order_id INTEGER NOT NULL, file_id TEXT, file_name TEXT NOT NULL,
                copies INTEGER DEFAULT 1, page_count INTEGER DEFAULT 1, price_per_page REAL DEFAULT 0.25, total_price REAL DEFAULT 0,
                is_free INTEGER DEFAULT 0, status TEXT NOT NULL DEFAULT 'printing', created_at TEXT NOT NULL);
            CREATE TABLE station_batches (
                batch_id TEXT PRIMARY KEY, station_id TEXT NOT NULL DEFAULT '', task_id INTEGER NOT NULL DEFAULT 0, order_id INTEGER NOT NULL DEFAULT 0,
                stage TEXT NOT NULL DEFAULT 'planned', sheets_expected INTEGER NOT NULL DEFAULT 0, sheets_counted INTEGER NOT NULL DEFAULT 0,
                printed_at TEXT NOT NULL DEFAULT '', created_at TEXT NOT NULL DEFAULT '', updated_at TEXT NOT NULL DEFAULT '');
            CREATE TABLE station_events (
                id INTEGER PRIMARY KEY AUTOINCREMENT, dedupe_key TEXT NOT NULL UNIQUE, event_id TEXT NOT NULL DEFAULT '',
                station_id TEXT NOT NULL DEFAULT '', batch_id TEXT NOT NULL DEFAULT '', order_id INTEGER NOT NULL DEFAULT 0,
                task_id INTEGER NOT NULL DEFAULT 0, kind TEXT NOT NULL DEFAULT '', fingerprint TEXT NOT NULL DEFAULT '',
                outcome TEXT NOT NULL DEFAULT 'applied', stage_before TEXT NOT NULL DEFAULT '', stage_after TEXT NOT NULL DEFAULT '',
                created_at TEXT NOT NULL);
            INSERT INTO orders(id,file_id,file,copies,status,created_at,openid) VALUES
                (1,'missing-a','TEST-v8-a.pdf',1,'sent','2026-12-21 10:00:00','TEST-V8-USER'),
                (2,'missing-b','TEST-v8-b.pdf',1,'sent','2026-12-21 10:00:00','TEST-V8-USER');
            INSERT INTO station_batches VALUES('batch-v8','station-v8',71,1,'done',4,4,'2026-12-21 10:05:00','2026-12-21 10:00:00','2026-12-21 10:05:00');
            INSERT INTO station_events(id,dedupe_key,event_id,station_id,batch_id,order_id,task_id,kind,fingerprint,outcome,stage_before,stage_after,created_at) VALUES
                (88,'dk-1','ev-1','station-v8','batch-v8',1,71,'print_success','fp-1','applied','printed','done','2026-12-21 10:05:00'),
                (89,'dk-2','ev-2','station-v8','batch-v8',1,71,'print_fail','fp-2','rejected','queued','','2026-12-21 10:06:00');
            """);
        await ExecAsync(Path.Combine(src, "users.db"), """
            CREATE TABLE users (openid TEXT PRIMARY KEY, updated_at TEXT NOT NULL);
            CREATE TABLE download_codes (
                id INTEGER PRIMARY KEY AUTOINCREMENT, code TEXT UNIQUE NOT NULL, family TEXT NOT NULL DEFAULT 'temp', mode TEXT NOT NULL DEFAULT 'periodic',
                created_by TEXT NOT NULL DEFAULT '', created_at TEXT NOT NULL, expires_at TEXT DEFAULT NULL, rotate_every_days INTEGER DEFAULT 0,
                grace_hours INTEGER DEFAULT 0, max_uses INTEGER DEFAULT NULL, max_devices INTEGER DEFAULT NULL, used_count INTEGER NOT NULL DEFAULT 0,
                device_count INTEGER NOT NULL DEFAULT 0, status TEXT NOT NULL DEFAULT 'active', superseded_by INTEGER DEFAULT NULL, note TEXT DEFAULT '',
                revoked_at TEXT DEFAULT NULL, revoked_by TEXT DEFAULT NULL, last_used_at TEXT DEFAULT NULL);
            CREATE TABLE app_flags (name TEXT PRIMARY KEY, value TEXT NOT NULL DEFAULT '', updated_at TEXT NOT NULL DEFAULT '', updated_by TEXT NOT NULL DEFAULT '');
            INSERT INTO download_codes(id,code,family,mode,created_by,created_at,expires_at,rotate_every_days,grace_hours,max_uses,max_devices,
                used_count,device_count,status,superseded_by,note,revoked_at,revoked_by,last_used_at)
                VALUES(9,'TESTCODEV8','temp','periodic','TEST-CREATOR-V8','2026-12-01 00:00:00','2099-01-01 00:00:00',30,12,0,0,
                    0,0,'revoked',10,'TEST audit note','2026-12-20 10:00:00','TEST-REVOKER-V8',NULL);
            INSERT INTO app_flags VALUES('TEST_V8_FLAG','1','2026-12-21 09:00:00','TEST-AUDIT-UPDATER');
            """);
        var dst = Path.Combine(_root, "v8-out", "backend.db");
        var stdout = new StringWriter(); var stderr = new StringWriter();
        var exit = await PythonDbMigrator.RunAsync(new[] { "--migrate-python-db", src, dst }, stdout, stderr);
        Assert.True(exit == 0, $"exit={exit} stderr={stderr} stdout={stdout}");
        var summary = JsonNode.Parse(stdout.ToString())!.AsObject();
        Assert.Equal(8, summary["schema_version"]!.GetValue<int>());
        var warnings = summary["warnings"]!.AsArray().Select(n => n!.GetValue<string>()).ToList();
        Assert.Contains(warnings, w => w.Contains("共 2 行", StringComparison.Ordinal) && w.Contains("首条 orders;", StringComparison.Ordinal));
        Assert.Equal(1, summary["tables"]!["station_batches"]!.GetValue<int>());
        Assert.Equal(2, summary["tables"]!["station_events"]!.GetValue<int>());

        await using var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dst, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        await conn.OpenAsync();
        async Task<string> Text(string sql)
        {
            await using var q = conn.CreateCommand(); q.CommandText = sql;
            return Convert.ToString(await q.ExecuteScalarAsync(), CultureInfo.InvariantCulture) ?? "";
        }
        Assert.Equal("batch-v8|station-v8|71|1|done|4|4|2026-12-21 10:05:00|2026-12-21 10:00:00|2026-12-21 10:05:00",
            await Text("SELECT batch_id||'|'||station_id||'|'||task_id||'|'||order_id||'|'||stage||'|'||sheets_expected||'|'||sheets_counted||'|'||printed_at||'|'||created_at||'|'||updated_at FROM station_batches"));
        Assert.Equal("88|dk-1|ev-1|station-v8|batch-v8|1|71|print_success|fp-1|applied|printed|done|2026-12-21 10:05:00|2026-12-21 10:05:00|1|done|{}",
            await Text("SELECT id||'|'||dedupe_key||'|'||event_id||'|'||station_id||'|'||batch_id||'|'||order_id||'|'||task_id||'|'||kind||'|'||fingerprint||'|'||outcome||'|'||stage_before||'|'||stage_after||'|'||created_at||'|'||received_at||'|'||applied||'|'||status||'|'||response FROM station_events WHERE id=88"));
        Assert.Equal("89|0|rejected", await Text("SELECT id||'|'||applied||'|'||status FROM station_events WHERE id=89"));
        Assert.Equal("TEST-CREATOR-V8|30|10|TEST-REVOKER-V8|2026-12-20 22:00:00",
            await Text("SELECT created_by||'|'||rotate_every_days||'|'||superseded_by||'|'||revoked_by||'|'||grace_expires_at FROM download_codes WHERE id=9"));
        Assert.Equal("TEST-AUDIT-UPDATER", await Text("SELECT updated_by FROM app_flags WHERE key='TEST_V8_FLAG'"));
    }
}
