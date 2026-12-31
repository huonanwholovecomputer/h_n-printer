using System.Net.Http.Headers;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Hn.Backend.Auth;
using Hn.Backend.Data;
using Hn.Backend.Users;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace Hn.Backend.Tests;

internal sealed class M4DataHost : IAsyncDisposable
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
        SqliteConnection.ClearAllPools();
    }
}

internal sealed class M4FakeWeChat : IWeChatSessionClient
{
    public Task<WeChatSessionResult> ExchangeAsync(string code, string appId, string appSecret, CancellationToken cancellationToken = default)
        => Task.FromResult(WeChatSessionResult.Success(code.StartsWith("TEST-CODE-", StringComparison.Ordinal) ? code["TEST-CODE-".Length..] : "wx-" + code));
}

internal static class M4DataSupport
{
    public static async Task<M4DataHost> StartAsync(string root)
    {
        var options = new BackendOptions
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
            AdminOpenIds = new[] { "TEST-ADMIN-A", "TEST-ADMIN-B" },
            LegacyPrinterToken = "TEST-LEGACY-PRINTER-TOKEN",
            WeChatAppId = "TEST-WX-APPID",
            WeChatAppSecret = "TEST-WX-SECRET-NOT-REAL",
            SchedulerEnabled = false,
        };
        var app = BackendApplication.Create(new[] { "--urls", "http://127.0.0.1:0" }, options, new M4FakeWeChat(), null);
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        var http = new HttpClient { BaseAddress = new Uri(address), Timeout = TimeSpan.FromSeconds(20) };
        return new M4DataHost
        {
            App = app, Http = http, Factory = app.Services.GetRequiredService<SqliteConnectionFactory>(), Options = options,
        };
    }

    public static async Task<(HttpStatusCode Status, JsonObject Body, string Raw)> SendAsync(M4DataHost host, HttpMethod method, string path,
        object? body = null, string? bearer = null, string? printerToken = null, string? clientId = null)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is JsonObject jo) request.Content = new StringContent(jo.ToJsonString(), Encoding.UTF8, "application/json");
        else if (body is not null) request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        if (bearer is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        if (printerToken is not null) request.Headers.TryAddWithoutValidation("X-Printer-Token", printerToken);
        if (clientId is not null) request.Headers.TryAddWithoutValidation("X-Client-Id", clientId);
        using var response = await host.Http.SendAsync(request);
        var raw = await response.Content.ReadAsStringAsync();
        JsonObject obj;
        try { obj = JsonNode.Parse(raw) as JsonObject ?? new JsonObject(); }
        catch (JsonException) { obj = new JsonObject(); }
        return (response.StatusCode, obj, raw);
    }

    public static void Ok((HttpStatusCode Status, JsonObject Body, string Raw) r)
        => Assert.True(r.Status == HttpStatusCode.OK && r.Body["success"]?.GetValue<bool>() == true, $"期望成功，实际 {r.Status}: {r.Raw}");

    public static void Fail((HttpStatusCode Status, JsonObject Body, string Raw) r, HttpStatusCode expected, string? contains = null)
    {
        Assert.True(r.Status == expected, $"期望 {expected} 实际 {r.Status}: {r.Raw}");
        Assert.False(r.Body["success"]?.GetValue<bool>() ?? false);
        if (contains is not null) Assert.Contains(contains, r.Body["message"]?.GetValue<string>() ?? r.Raw);
    }

    public static async Task<string> LoginAsync(M4DataHost host, string openid)
    {
        var r = await SendAsync(host, HttpMethod.Post, "/api/login", new { code = "TEST-CODE-" + openid });
        Ok(r);
        return r.Body["token"]!.GetValue<string>();
    }

    public static async Task<string> IssueDeviceAsync(M4DataHost host, string clientId, params string[] scopes)
    {
        var svc = host.App.Services.GetRequiredService<DeviceTokenService>();
        return (await svc.IssueAsync(clientId, "TEST-" + clientId, scopes.Length == 0 ? null : scopes)).Token;
    }

    public static async Task<string> LicensedUserTokenAsync(M4DataHost host, string openid)
    {
        var super = await LoginAsync(host, "TEST-SUPER-OPENID");
        var user = await LoginAsync(host, openid);
        var made = await SendAsync(host, HttpMethod.Post, "/api/license/create", new { type = "temp", validity_minutes = 30 }, bearer: super);
        Ok(made);
        var redeemed = await SendAsync(host, HttpMethod.Post, "/api/license/redeem", new { key = made.Body["key"]!.GetValue<string>() }, bearer: user);
        Ok(redeemed);
        await ExecSqlAsync(host, "UPDATE users SET role='user', temp_until=NULL WHERE openid=$o", c => c.Parameters.AddWithValue("$o", openid));
        return user;
    }

    public static async Task ExecSqlAsync(M4DataHost host, string sql, Action<SqliteCommand>? configure = null)
    {
        await using var conn = await host.Factory.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        configure?.Invoke(cmd);
        await cmd.ExecuteNonQueryAsync();
    }

    public static async Task<T> ScalarAsync<T>(M4DataHost host, string sql, Action<SqliteCommand>? configure = null)
    {
        await using var conn = await host.Factory.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        configure?.Invoke(cmd);
        return (T)Convert.ChangeType(await cmd.ExecuteScalarAsync() ?? default!, typeof(T));
    }
}
