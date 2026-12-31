using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Hn.Backend;
using Hn.Backend.Auth;
using Hn.Backend.Data;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace Hn.Station.Tests;

/// <summary>Fake WeChat: code "TEST-CODE-&lt;openid&gt;" → openid（与 M4RoutesTests 同口径）。</summary>
internal sealed class E2EFakeWeChat : IWeChatSessionClient
{
    public Task<WeChatSessionResult> ExchangeAsync(string code, string appId, string appSecret, CancellationToken cancellationToken = default)
        => Task.FromResult(WeChatSessionResult.Success(
            code.StartsWith("TEST-CODE-", StringComparison.Ordinal) ? code["TEST-CODE-".Length..] : "wx-" + code));
}

internal sealed record E2ERawResponse(
    HttpStatusCode Status,
    string Text,
    byte[] Bytes,
    IReadOnlyDictionary<string, string> Headers);

internal sealed record E2EResponse(HttpStatusCode Status, JsonObject Body, E2ERawResponse Raw);

/// <summary>
/// 真实 Kestrel Hn.Backend + 真实 StationControl / StationConfig 夹具。
/// 隔离在唯一临时目录；设备 token 仅通过测试进程内 DeviceTokenService 签发（绝不经 HTTP /api/printer/token/create）。
/// </summary>
internal sealed class M5E2EHost : IAsyncDisposable
{
    public string Root { get; private set; } = "";
    public WebApplication App { get; private set; } = null!;
    public HttpClient Http { get; private set; } = null!;
    public SqliteConnectionFactory Factory { get; private set; } = null!;
    public BackendOptions Options { get; private set; } = null!;
    public string BaseAddress { get; private set; } = "";
    public string AdminToken { get; private set; } = "";
    public string StationId { get; private set; } = "";
    public string DeviceToken { get; private set; } = "";
    public string ConfigPath { get; private set; } = "";
    public StationConfig Config { get; private set; } = null!;
    public StationControl Control { get; private set; } = null!;

    public static BackendOptions BaseOptions(string root) => new()
    {
        DatabasePath = Path.Combine(root, "backend.db"),
        ConversionLockDirectory = Path.Combine(root, "locks"),
        PricingPath = Path.Combine(root, "pricing.json"),
        RetentionConfigPath = Path.Combine(root, "retention_config.json"),
        AvatarDirectory = Path.Combine(root, "avatars"),
        UploadDirectory = Path.Combine(root, "uploads"),
        FontDirectory = Path.Combine(root, "fonts"),
        PublicBaseUrl = "https://cloud.example.test",
        LoginTokenSecret = "TEST-LOGIN-SECRET-NOT-REAL-0123456789",
        SuperAdminOpenId = "TEST-SUPER-OPENID",
        AdminOpenIds = new[] { "TEST-ADMIN-A" },
        LegacyPrinterToken = "TEST-LEGACY-PRINTER-TOKEN",
        WeChatAppId = "TEST-WX-APPID",
        WeChatAppSecret = "TEST-WX-SECRET-NOT-REAL",
        SchedulerEnabled = false,
        DeviceOnlineTimeoutSeconds = 300,
    };

    public static async Task<M5E2EHost> StartAsync(string stationSuffix)
    {
        var host = new M5E2EHost();
        await host.InitializeAsync(stationSuffix);
        return host;
    }

    private async Task InitializeAsync(string stationSuffix)
    {
        Root = Path.Combine(Path.GetTempPath(), "hn-m5-e2e-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Root);
        try
        {
            Options = BaseOptions(Root);
            App = BackendApplication.Create(new[] { "--urls", "http://127.0.0.1:0" }, Options, new E2EFakeWeChat(), timeProvider: null);
            await App.StartAsync();
            BaseAddress = App.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
            Http = new HttpClient { BaseAddress = new Uri(BaseAddress), Timeout = TimeSpan.FromSeconds(30) };
            Factory = App.Services.GetRequiredService<SqliteConnectionFactory>();

            // 管理员登录（FakeWeChat code → openid TEST-ADMIN-A）
            var login = await SendJsonAsync(HttpMethod.Post, "/api/login", new JsonObject { ["code"] = "TEST-CODE-TEST-ADMIN-A" });
            Assert.True(login.Status == HttpStatusCode.OK && login.Body["success"]?.GetValue<bool>() == true,
                $"管理员登录失败 {login.Status}: {login.Raw.Text}");
            AdminToken = login.Body["token"]!.GetValue<string>();
            Assert.False(string.IsNullOrWhiteSpace(AdminToken), $"登录未返回 token: {login.Raw.Text}");

            StationId = "station-e2e-" + stationSuffix;
            var tokenService = App.Services.GetRequiredService<DeviceTokenService>();
            DeviceToken = (await tokenService.IssueAsync(StationId, "TEST-" + StationId, new[] { "print" })).Token;
            Assert.False(string.IsNullOrWhiteSpace(DeviceToken));

            // 设备必须在 devices 表里（StationGuard / claiming / online 以该行为准）。
            var nowText = DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(8))
                .ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
            await ExecSqlAsync(
                "INSERT INTO devices(client_id, device_name, first_seen, last_seen, claiming) VALUES($c,$n,$t,$t,0)",
                ("$c", StationId), ("$n", "TEST-" + StationId), ("$t", nowText));

            ConfigPath = Path.Combine(Root, "station_config.json");
            var seed = new StationConfig
            {
                StationId = StationId,
                StationName = "TEST E2E Station",
                ApiUrl = BaseAddress,
                Token = DeviceToken,
                DryRun = true,
                DataDir = "data",
                AutoStart = false,
                DuplexMode = "manual",
                PollIntervalSeconds = 0.1,
                MaxTasksPerPoll = 1,
                AllowRemote = false,
                Paper = "A4",
            };
            seed.Save(ConfigPath);
            Config = StationConfig.Load(ConfigPath);
            Control = new StationControl(StationConfig.Load(ConfigPath));
        }
        catch
        {
            await DisposeAsync();
            throw;
        }
    }

    // ------------------------------------------------------------------ HTTP

    public async Task<E2ERawResponse> SendRawAsync(
        HttpMethod method,
        string path,
        HttpContent? content = null,
        string? bearer = null,
        string? printerToken = null,
        string? clientId = null,
        bool stationApi = false,
        IReadOnlyDictionary<string, string>? extraHeaders = null)
    {
        using var request = new HttpRequestMessage(method, path) { Content = content };
        if (bearer is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        if (printerToken is not null) request.Headers.TryAddWithoutValidation("X-Printer-Token", printerToken);
        if (clientId is not null) request.Headers.TryAddWithoutValidation("X-Client-Id", clientId);
        if (stationApi) request.Headers.TryAddWithoutValidation("X-Station-API", "1");
        if (extraHeaders is not null)
        {
            foreach (var kv in extraHeaders)
            {
                request.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
            }
        }

        using var response = await Http.SendAsync(request);
        var bytes = await response.Content.ReadAsByteArrayAsync();
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in response.Headers) headers[kv.Key] = string.Join(",", kv.Value);
        foreach (var kv in response.Content.Headers) headers[kv.Key] = string.Join(",", kv.Value);
        return new E2ERawResponse(response.StatusCode, Encoding.UTF8.GetString(bytes), bytes, headers);
    }

    public async Task<E2EResponse> SendJsonAsync(
        HttpMethod method,
        string path,
        object? body = null,
        string? bearer = null,
        string? printerToken = null,
        string? clientId = null,
        bool stationApi = false,
        IReadOnlyDictionary<string, string>? extraHeaders = null)
    {
        HttpContent? content = null;
        if (body is JsonObject jo)
        {
            content = new StringContent(jo.ToJsonString(), Encoding.UTF8, "application/json");
        }
        else if (body is not null)
        {
            content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        }

        var raw = await SendRawAsync(method, path, content, bearer, printerToken, clientId, stationApi, extraHeaders);
        JsonObject parsed;
        try
        {
            parsed = JsonNode.Parse(raw.Text) as JsonObject ?? new JsonObject();
        }
        catch (JsonException)
        {
            parsed = new JsonObject();
        }
        return new E2EResponse(raw.Status, parsed, raw);
    }

    /// <summary>直接 GET /api/station/state（设备 token + X-Station-API: 1 + X-Station-Id）。</summary>
    public Task<E2EResponse> GetStationStateRawAsync()
        => SendJsonAsync(
            HttpMethod.Get,
            "/api/station/state?client_id=" + Uri.EscapeDataString(StationId),
            printerToken: DeviceToken,
            stationApi: true,
            extraHeaders: new Dictionary<string, string> { ["X-Station-Id"] = StationId });

    /// <summary>POST /api/submit_order（bearer 管理员）+ 从后台 DB 查首个 order_files.id。</summary>
    public async Task<(long OrderId, long TaskId, string OrderNumber)> SubmitOrderAsync(
        string fileName, int pageCount, string duplex, string colorMode)
    {
        var order = new JsonObject
        {
            ["target_client_id"] = StationId,
            ["schedule_mode"] = "now",
            ["auto_print"] = true,
            ["client_request_id"] = "TEST-E2E-" + Guid.NewGuid().ToString("N"),
            ["files"] = new JsonArray(new JsonObject
            {
                ["file_name"] = fileName,
                ["page_count"] = pageCount,
                ["copies"] = 1,
                ["duplex"] = duplex,
                ["color_mode"] = colorMode,
                ["pages_per_sheet"] = 1,
                ["collate"] = true,
            }),
        };
        var res = await SendJsonAsync(HttpMethod.Post, "/api/submit_order", order, bearer: AdminToken);
        Assert.True(res.Status == HttpStatusCode.OK && res.Body["success"]?.GetValue<bool>() == true,
            $"submit_order 失败 {res.Status}: {res.Raw.Text}");
        var orderId = E2EValues.Long(res.Body["order_id"]);
        Assert.True(orderId > 0, $"submit_order 未返回 order_id: {res.Raw.Text}");
        var orderNumber = res.Body["order_number"]?.ToString() ?? "";
        Assert.False(string.IsNullOrWhiteSpace(orderNumber), $"submit_order 未返回 order_number: {res.Raw.Text}");
        var taskId = await ScalarAsync<long>(
            "SELECT id FROM order_files WHERE order_id=$o ORDER BY id LIMIT 1", ("$o", orderId));
        Assert.True(taskId > 0, $"order_files 未生成任务 (order_id={orderId})");
        return (orderId, taskId, orderNumber);
    }

    // ------------------------------------------------------------------ SQL（后台库）

    public async Task ExecSqlAsync(string sql, params (string Name, object? Value)[] args)
    {
        await using var conn = await Factory.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        E2EValues.Bind(cmd, args);
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task<T> ScalarAsync<T>(string sql, params (string Name, object? Value)[] args)
    {
        await using var conn = await Factory.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        E2EValues.Bind(cmd, args);
        var value = await cmd.ExecuteScalarAsync();
        return E2EValues.Convert<T>(value);
    }

    public Task<long> CountEventsAsync(string? kind = null)
        => kind is null
            ? ScalarAsync<long>("SELECT COUNT(*) FROM station_events WHERE station_id=$s", ("$s", StationId))
            : ScalarAsync<long>("SELECT COUNT(*) FROM station_events WHERE station_id=$s AND kind=$k",
                ("$s", StationId), ("$k", kind));

    /// <summary>某批次相关事件数（station_events.response 里带 batch_id，用于按批次断言）。</summary>
    public Task<long> CountBatchEventsAsync(string kind, string batchId, bool appliedOnly = true)
    {
        var sql = "SELECT COUNT(*) FROM station_events WHERE station_id=$s AND kind=$k AND response LIKE '%'||$b||'%'"
                  + (appliedOnly ? " AND applied=1" : "");
        return ScalarAsync<long>(sql, ("$s", StationId), ("$k", kind), ("$b", batchId));
    }

    public Task<long> CountCommandsAsync()
        => ScalarAsync<long>("SELECT COUNT(*) FROM station_commands WHERE station_id=$s", ("$s", StationId));

    public Task<long> CountClaimsAsync(long taskId)
        => ScalarAsync<long>("SELECT COUNT(*) FROM order_claims WHERE order_file_id=$t", ("$t", taskId));

    // ------------------------------------------------------------------ 清理

    public async ValueTask DisposeAsync()
    {
        try
        {
            Http?.Dispose();
        }
        catch
        {
            // 忽略
        }

        if (App is not null)
        {
            try
            {
                await App.StopAsync();
            }
            catch
            {
                // 已停止/未启动
            }
            try
            {
                await App.DisposeAsync();
            }
            catch
            {
                // 忽略
            }
        }

        SqliteConnection.ClearAllPools();
        try
        {
            if (!string.IsNullOrEmpty(Root) && Directory.Exists(Root))
            {
                Directory.Delete(Root, recursive: true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}

/// <summary>E2E 取值 / SQL 绑定 / PDF 页数 / 账本只读查询辅助。</summary>
internal static class E2EValues
{
    public static long Long(JsonNode? node)
    {
        if (node is JsonValue value)
        {
            if (value.TryGetValue<long>(out var l)) return l;
            if (value.TryGetValue<int>(out var i)) return i;
        }
        return long.TryParse(node?.ToString() ?? "", out var parsed) ? parsed : 0;
    }

    public static void Bind(SqliteCommand cmd, params (string Name, object? Value)[] args)
    {
        foreach (var (name, value) in args)
        {
            cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }
    }

    public static T Convert<T>(object? value)
    {
        if (value is null or DBNull) return default!;
        var target = Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T);
        return (T)System.Convert.ChangeType(value, target, CultureInfo.InvariantCulture);
    }

    /// <summary>读 dry-run PDF 本身校验页数：/Pages /Count 与逐页 /Type /Page 对象必须一致。</summary>
    public static int PdfPageCount(string path)
    {
        Assert.True(File.Exists(path), $"dry-run PDF 不存在：{path}");
        var text = Encoding.ASCII.GetString(File.ReadAllBytes(path));
        Assert.Contains("%PDF-1.4", text);
        var pageObjects = Regex.Matches(text, @"/Type\s*/Page\b").Count;
        var countMatch = Regex.Match(text, @"/Type\s*/Pages\b[^>]*?/Count\s+(\d+)");
        Assert.True(countMatch.Success, $"PDF 缺少 /Pages /Count：{path}");
        var declared = int.Parse(countMatch.Groups[1].Value, CultureInfo.InvariantCulture);
        Assert.Equal(declared, pageObjects);
        return pageObjects;
    }

    /// <summary>直接读账本 SQLite（只读业务；独立连接，WAL 下可与运行中的账本并存）。</summary>
    public static async Task<T> LedgerScalarAsync<T>(string ledgerPath, string sql,
        params (string Name, object? Value)[] args)
    {
        await using var conn = new SqliteConnection($"Data Source={ledgerPath};Pooling=False");
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        Bind(cmd, args);
        var value = await cmd.ExecuteScalarAsync();
        return Convert<T>(value);
    }
}
