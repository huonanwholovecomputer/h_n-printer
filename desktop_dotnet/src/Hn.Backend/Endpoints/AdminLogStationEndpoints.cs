using System.Globalization;
using System.Text.Json.Nodes;
using Hn.Backend.Admin;
using Hn.Backend.Auth;
using Hn.Backend.Data;
using Hn.Backend.Downloads;
using Hn.Backend.Http;
using Hn.Backend.Logs;
using Hn.Backend.Station;
using Hn.Backend.Users;

namespace Hn.Backend.Endpoints;

/// <summary>P4-F 下载码管理 8 条 + 存储/安全 5 方法 + 日志 5 条 + 站点兼容 6 条（默认休眠）。</summary>
public static class AdminLogStationEndpoints
{
    private static bool TryId(string raw, out long id)
        => long.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out id) && id > 0 && (raw.Length == 1 || raw[0] != '0');

    public static void Map(WebApplication app)
    {
        var auth = app.Services.GetRequiredService<AuthService>();
        var codes = app.Services.GetRequiredService<DownloadCodeAdminService>();
        var storage = app.Services.GetRequiredService<StorageSecurityService>();
        var logs = app.Services.GetRequiredService<LogService>();
        var station = app.Services.GetRequiredService<StationCompatService>();
        var stationControl = app.Services.GetRequiredService<StationControlService>();
        var factory = app.Services.GetRequiredService<SqliteConnectionFactory>();
        var limiter = app.Services.GetRequiredService<InMemoryRateLimiter>();

        // ---------- 下载码管理（8 函数 / 8 方法） ----------
        app.MapGet("/api/admin/dl/codes", async (HttpContext context) =>
        {
            var (admin, failure) = await auth.RequireSuperAdminAsync(context).ConfigureAwait(false);
            if (admin is null) return WebJson.AuthFailure(failure!);
            return WebJson.Result(await codes.ListAsync(context.RequestAborted).ConfigureAwait(false));
        });
        app.MapPost("/api/admin/dl/codes", async (HttpContext context) =>
        {
            var (admin, failure) = await auth.RequireSuperAdminAsync(context).ConfigureAwait(false);
            if (admin is null) return WebJson.AuthFailure(failure!);
            var data = await WebJson.ReadJsonObjectAsync(context, context.RequestAborted).ConfigureAwait(false);
            if (data is null) return WebJson.Fail(400, "请提供 JSON 数据");
            return WebJson.Result(await codes.CreateAsync(data, context.RequestAborted).ConfigureAwait(false));
        });
        app.MapPost("/api/admin/dl/codes/{cid}/rotate", async (HttpContext context, string cid) =>
        {
            var (admin, failure) = await auth.RequireSuperAdminAsync(context).ConfigureAwait(false);
            if (admin is null) return WebJson.AuthFailure(failure!);
            if (!TryId(cid, out var id)) return WebJson.Fail(404, "下载码不存在");
            var data = await WebJson.ReadJsonObjectAsync(context, context.RequestAborted).ConfigureAwait(false) ?? new JsonObject();
            return WebJson.Result(await codes.RotateAsync(id, data, context.RequestAborted).ConfigureAwait(false));
        });
        app.MapPost("/api/admin/dl/codes/{cid}/extend", async (HttpContext context, string cid) =>
        {
            var (admin, failure) = await auth.RequireSuperAdminAsync(context).ConfigureAwait(false);
            if (admin is null) return WebJson.AuthFailure(failure!);
            if (!TryId(cid, out var id)) return WebJson.Fail(404, "下载码不存在");
            var data = await WebJson.ReadJsonObjectAsync(context, context.RequestAborted).ConfigureAwait(false) ?? new JsonObject();
            return WebJson.Result(await codes.ExtendAsync(id, data, context.RequestAborted).ConfigureAwait(false));
        });
        app.MapPost("/api/admin/dl/codes/{cid}/revoke", async (HttpContext context, string cid) =>
        {
            var (admin, failure) = await auth.RequireSuperAdminAsync(context).ConfigureAwait(false);
            if (admin is null) return WebJson.AuthFailure(failure!);
            if (!TryId(cid, out var id)) return WebJson.Fail(404, "下载码不存在");
            return WebJson.Result(await codes.RevokeAsync(id, context.RequestAborted).ConfigureAwait(false));
        });
        app.MapDelete("/api/admin/dl/codes/{cid}", async (HttpContext context, string cid) =>
        {
            var (admin, failure) = await auth.RequireSuperAdminAsync(context).ConfigureAwait(false);
            if (admin is null) return WebJson.AuthFailure(failure!);
            if (!TryId(cid, out var id)) return WebJson.Fail(404, "下载码不存在");
            return WebJson.Result(await codes.DeleteAsync(id, context.RequestAborted).ConfigureAwait(false));
        });
        app.MapPost("/api/admin/dl/switch", async (HttpContext context) =>
        {
            var (admin, failure) = await auth.RequireSuperAdminAsync(context).ConfigureAwait(false);
            if (admin is null) return WebJson.AuthFailure(failure!);
            var data = await WebJson.ReadJsonObjectAsync(context, context.RequestAborted).ConfigureAwait(false) ?? new JsonObject();
            return WebJson.Result(await codes.SwitchAsync(data, context.RequestAborted).ConfigureAwait(false));
        });
        app.MapGet("/api/admin/dl/grants", async (HttpContext context) =>
        {
            var (admin, failure) = await auth.RequireSuperAdminAsync(context).ConfigureAwait(false);
            if (admin is null) return WebJson.AuthFailure(failure!);
            return WebJson.Result(await codes.GrantsAsync(context.Request.Query["limit"], context.RequestAborted).ConfigureAwait(false));
        });

        // ---------- 存储与安全（5 方法） ----------
        app.MapMethods("/api/admin/storage", new[] { "GET", "POST", "DELETE" }, async (HttpContext context) =>
        {
            var (admin, failure) = await auth.RequireAdminAsync(context).ConfigureAwait(false);
            if (admin is null) return WebJson.AuthFailure(failure!);
            if (HttpMethods.IsGet(context.Request.Method))
                return WebJson.Result(await storage.GetStorageAsync(context.RequestAborted).ConfigureAwait(false));
            var data = await WebJson.ReadJsonObjectAsync(context, context.RequestAborted).ConfigureAwait(false) ?? new JsonObject();
            if (HttpMethods.IsPost(context.Request.Method))
                return WebJson.Result(await storage.SaveStorageAsync(data, context.RequestAborted).ConfigureAwait(false));
            return WebJson.Result(await storage.CleanupStorageAsync(data, context.RequestAborted).ConfigureAwait(false));
        });
        app.MapMethods("/api/admin/security", new[] { "GET", "POST" }, async (HttpContext context) =>
        {
            var (admin, failure) = await auth.RequireAdminAsync(context).ConfigureAwait(false);
            if (admin is null) return WebJson.AuthFailure(failure!);
            if (HttpMethods.IsGet(context.Request.Method))
                return WebJson.Result(await storage.GetSecurityAsync(context.RequestAborted).ConfigureAwait(false));
            var data = await WebJson.ReadJsonObjectAsync(context, context.RequestAborted).ConfigureAwait(false) ?? new JsonObject();
            return WebJson.Result(await storage.SaveSecurityAsync(data, context.RequestAborted).ConfigureAwait(false));
        });

        // ---------- 日志 5 条 ----------
        app.MapPost("/api/log/report", async (HttpContext context) =>
        {
            var data = await WebJson.ReadJsonObjectAsync(context, context.RequestAborted).ConfigureAwait(false);
            if (data is null) return WebJson.Fail(400, "请提供 JSON 数据");
            string source, clientId, openId, key;
            var (device, _) = await auth.AuthenticateDeviceAsync(context).ConfigureAwait(false);
            if (device is not null) { source = "device"; clientId = device.ClientId; openId = ""; key = "dev:" + (device.ClientId.Length > 0 ? device.ClientId : "legacy"); }
            else
            {
                var (user, _) = await auth.AuthenticateUserAsync(context).ConfigureAwait(false);
                if (user is null) return WebJson.Fail(403, "token 无效或未登录");
                source = (data["source"]?.ToString() ?? "frontend").Trim().ToLowerInvariant();
                if (source is not ("frontend" or "backend" or "app" or "report")) source = "frontend";
                clientId = ""; openId = user.OpenId; key = "user:" + user.OpenId;
            }
            if (!limiter.TryAcquire("log_report:" + key, 30, TimeSpan.FromMinutes(1))) return WebJson.Fail(429, "日志上报过于频繁，请稍后再试");
            return WebJson.Result(await logs.ReportAsync(data, source, clientId, openId, context.RequestAborted).ConfigureAwait(false));
        });
        app.MapGet("/api/log/fetch", async (HttpContext context) =>
        {
            var (device, failure) = await auth.RequireDeviceScopeAsync(context, "admin").ConfigureAwait(false);
            if (device is null) return WebJson.AuthFailure(failure!);
            return WebJson.Result(await logs.FetchAsync(context.Request.Query["type"], context.Request.Query["tail"], context.RequestAborted).ConfigureAwait(false));
        });
        app.MapPost("/api/log/collect_all", async (HttpContext context) =>
        {
            var (device, failure) = await auth.RequireDeviceScopeAsync(context, "admin").ConfigureAwait(false);
            if (device is null) return WebJson.AuthFailure(failure!);
            var data = await WebJson.ReadJsonObjectAsync(context, context.RequestAborted).ConfigureAwait(false) ?? new JsonObject();
            return WebJson.Result(await logs.CollectAllAsync(data["timeout"]?.ToString(), context.RequestAborted).ConfigureAwait(false));
        });
        app.MapGet("/api/log/devices", async (HttpContext context) =>
        {
            var (device, failure) = await auth.RequireDeviceScopeAsync(context, "admin").ConfigureAwait(false);
            if (device is null) return WebJson.AuthFailure(failure!);
            return WebJson.Result(await logs.DevicesAsync(context.RequestAborted).ConfigureAwait(false));
        });
        app.MapPost("/api/log/browse", async (HttpContext context) =>
        {
            var (device, failure) = await auth.RequireDeviceScopeAsync(context, "admin").ConfigureAwait(false);
            if (device is null) return WebJson.AuthFailure(failure!);
            var data = await WebJson.ReadJsonObjectAsync(context, context.RequestAborted).ConfigureAwait(false);
            if (data is null) return WebJson.Fail(400, "请提供 JSON 数据");
            return WebJson.Result(await logs.BrowseAsync(data, context.RequestAborted).ConfigureAwait(false));
        });

        // ---------- 站点兼容 6 条（默认休眠；显式注册才生效） ----------
        async Task<(DevicePrincipal? Device, IResult? Failure)> StationGuardAsync(HttpContext context)
        {
            context.Response.Headers["X-Station-API"] = "1";
            var (device, failure) = await auth.RequireDeviceScopeAsync(context, "print").ConfigureAwait(false);
            if (device is null) return (null, WebJson.Fail(403, failure!.Message, "TOKEN_INVALID"));
            if (!string.Equals(context.Request.Headers["X-Station-API"].ToString().Trim(), "1", StringComparison.Ordinal))
                return (null, WebJson.Fail(403, "缺少 X-Station-API: 1 请求头", "STATION_API_REQUIRED"));
            return (device, null);
        }

        app.MapPost("/api/station/register", async (HttpContext context) =>
        {
            var (device, failure) = await StationGuardAsync(context).ConfigureAwait(false);
            if (device is null) return failure!;
            var data = await WebJson.ReadJsonObjectAsync(context, context.RequestAborted).ConfigureAwait(false);
            if (data is null) return WebJson.Fail(400, "请提供 JSON 数据", "CODE_INVALID");
            return WebJson.Result(await station.RegisterAsync(device.ClientId, data, context.RequestAborted).ConfigureAwait(false));
        });
        app.MapPost("/api/station/event", async (HttpContext context) =>
        {
            var (device, failure) = await StationGuardAsync(context).ConfigureAwait(false);
            if (device is null) return failure!;
            var data = await WebJson.ReadJsonObjectAsync(context, context.RequestAborted).ConfigureAwait(false);
            if (data is null) return WebJson.Fail(400, "请提供 JSON 数据", "CODE_INVALID");
            return WebJson.Result(await station.EventAsync(device.ClientId, data, context.RequestAborted).ConfigureAwait(false));
        });
        app.MapGet("/api/station/state", async (HttpContext context) =>
        {
            var (device, failure) = await StationGuardAsync(context).ConfigureAwait(false);
            if (device is null) return failure!;
            return WebJson.Result(await station.StateAsync(device.ClientId, context.RequestAborted).ConfigureAwait(false));
        });
        app.MapPost("/api/station/pause", async (HttpContext context) =>
        {
            var (device, failure) = await StationGuardAsync(context).ConfigureAwait(false);
            if (device is null) return failure!;
            var data = await WebJson.ReadJsonObjectAsync(context, context.RequestAborted).ConfigureAwait(false) ?? new JsonObject();
            return WebJson.Result(await station.PauseAsync(device.ClientId, data, context.RequestAborted).ConfigureAwait(false));
        });
        app.MapPost("/api/station/resume", async (HttpContext context) =>
        {
            var (device, failure) = await StationGuardAsync(context).ConfigureAwait(false);
            if (device is null) return failure!;
            return WebJson.Result(await station.ResumeAsync(device.ClientId, context.RequestAborted).ConfigureAwait(false));
        });
        app.MapGet("/api/station/queue", async (HttpContext context) =>
        {
            var (device, failure) = await StationGuardAsync(context).ConfigureAwait(false);
            if (device is null) return failure!;
            return WebJson.Result(await station.QueueAsync(device.ClientId, context.RequestAborted).ConfigureAwait(false));
        });

        // ---------- D2 站控 5 条（双通道管理员/设备 + 设备令牌读取指令） ----------
        async Task<(StationActor? Actor, IResult? Failure)> StationControlAuthAsync(HttpContext context, bool allowAdmin, bool requireAdminForDevice)
        {
            context.Response.Headers["X-Station-API"] = "1";
            var printerToken = context.Request.Headers["X-Printer-Token"].ToString();
            if (!string.IsNullOrWhiteSpace(printerToken))
            {
                var (principal, failure) = await auth.AuthenticateDeviceAsync(context).ConfigureAwait(false);
                if (principal is null)
                    return (null, WebJson.Fail(403, failure?.Message ?? "token 无效", "TOKEN_INVALID"));
                if (!principal.HasScope("print"))
                    return (null, WebJson.Fail(403, "token 缺少 print 权限", "TOKEN_INVALID"));
                if (!string.Equals(context.Request.Headers["X-Station-API"].ToString().Trim(), "1", StringComparison.Ordinal))
                    return (null, WebJson.Fail(400, "缺少 X-Station-API: 1 请求头", "CODE_INVALID"));
                if (requireAdminForDevice && !principal.HasScope("admin"))
                    return (null, WebJson.Fail(403, "仅管理员或带 admin 权限的设备可查看全部站点", "TOKEN_INVALID"));
                var name = principal.Label.Trim();
                if (name.Length == 0) name = principal.ClientId.Trim();
                if (name.Length == 0) name = "device";
                if (name.Length > 64) name = name[..64];
                return (new StationActor("device", name, principal.Legacy ? "" : principal.ClientId, principal.Scopes), null);
            }
            if (!allowAdmin)
                return (null, WebJson.Fail(403, "仅设备令牌可访问", "TOKEN_INVALID"));
            var (user, userFailure) = await auth.RequireAdminAsync(context).ConfigureAwait(false);
            if (user is null)
                return (null, WebJson.Fail(403, userFailure?.Message ?? "仅管理员可操作打印站点", "TOKEN_INVALID"));
            var nickname = "";
            try
            {
                await using var conn = await factory.OpenAsync(readOnly: true, cancellationToken: context.RequestAborted).ConfigureAwait(false);
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT COALESCE(nickname,'') FROM users WHERE openid=$o LIMIT 1";
                cmd.Parameters.AddWithValue("$o", user.OpenId);
                nickname = (await cmd.ExecuteScalarAsync(context.RequestAborted).ConfigureAwait(false) as string ?? "").Trim();
            }
            catch (Microsoft.Data.Sqlite.SqliteException) { }
            if (nickname.Length > 64) nickname = nickname[..64];
            if (nickname.Length == 0) nickname = user.Role.Length > 0 ? user.Role : "admin";
            return (new StationActor("admin", nickname, "", new HashSet<string>(new[] { "print", "admin" }, StringComparer.Ordinal), user.OpenId), null);
        }

        async Task<(JsonObject? Body, IResult? Failure)> ReadStationBodyAsync(HttpContext context)
        {
            var data = await WebJson.ReadJsonObjectAsync(context, context.RequestAborted).ConfigureAwait(false);
            if (data is not null) return (data, null);
            if (context.Request.ContentLength is null or 0) return (new JsonObject(), null);
            return (null, WebJson.Fail(400, "请求体必须是 JSON 对象", "CODE_INVALID"));
        }

        app.MapGet("/api/station/list", async (HttpContext context) =>
        {
            context.Response.Headers["X-Station-API"] = "1";
            var (actor, failure) = await StationControlAuthAsync(context, allowAdmin: true, requireAdminForDevice: true).ConfigureAwait(false);
            if (actor is null) return failure!;
            return WebJson.Result(await stationControl.ListAsync(actor, context.RequestAborted).ConfigureAwait(false));
        });
        app.MapPost("/api/station/claim", async (HttpContext context) =>
        {
            context.Response.Headers["X-Station-API"] = "1";
            var (actor, failure) = await StationControlAuthAsync(context, allowAdmin: true, requireAdminForDevice: false).ConfigureAwait(false);
            if (actor is null) return failure!;
            var (data, bodyFailure) = await ReadStationBodyAsync(context).ConfigureAwait(false);
            if (data is null) return bodyFailure!;
            var q = context.Request.Query;
            return WebJson.Result(await stationControl.ClaimAsync(actor, data, q["client_id"], q["station_id"], context.RequestAborted).ConfigureAwait(false));
        });
        app.MapPost("/api/station/command", async (HttpContext context) =>
        {
            context.Response.Headers["X-Station-API"] = "1";
            var (actor, failure) = await StationControlAuthAsync(context, allowAdmin: true, requireAdminForDevice: false).ConfigureAwait(false);
            if (actor is null) return failure!;
            var (data, bodyFailure) = await ReadStationBodyAsync(context).ConfigureAwait(false);
            if (data is null) return bodyFailure!;
            var q = context.Request.Query;
            return WebJson.Result(await stationControl.CommandAsync(actor, data, q["client_id"], q["station_id"], context.RequestAborted).ConfigureAwait(false));
        });
        app.MapGet("/api/station/commands", async (HttpContext context) =>
        {
            context.Response.Headers["X-Station-API"] = "1";
            var (actor, failure) = await StationControlAuthAsync(context, allowAdmin: false, requireAdminForDevice: false).ConfigureAwait(false);
            if (actor is null) return failure!;
            var q = context.Request.Query;
            return WebJson.Result(await stationControl.ListCommandsAsync(actor, q["limit"], q["client_id"], q["station_id"], context.RequestAborted).ConfigureAwait(false));
        });
        app.MapPost("/api/station/command_ack", async (HttpContext context) =>
        {
            context.Response.Headers["X-Station-API"] = "1";
            var (actor, failure) = await StationControlAuthAsync(context, allowAdmin: false, requireAdminForDevice: false).ConfigureAwait(false);
            if (actor is null) return failure!;
            var (data, bodyFailure) = await ReadStationBodyAsync(context).ConfigureAwait(false);
            if (data is null) return bodyFailure!;
            var q = context.Request.Query;
            return WebJson.Result(await stationControl.AckAsync(actor, data, q["client_id"], q["station_id"], context.RequestAborted).ConfigureAwait(false));
        });
    }
}
