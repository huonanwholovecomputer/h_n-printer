using System.Globalization;
using System.Text.Json.Nodes;
using Hn.Backend.Auth;
using Hn.Backend.Data;
using Hn.Backend.Files;
using Hn.Backend.Http;
using Hn.Backend.Settlement;

namespace Hn.Backend.Endpoints;

/// <summary>P4-C 财务配置、统计报表、管理员订单视图与本地单缩略图边界路由。</summary>
public static class SettlementEndpoints
{
    public static void Map(WebApplication app)
    {
        var auth = app.Services.GetRequiredService<AuthService>();
        var svc = app.Services.GetRequiredService<SettlementService>();
        var limiter = app.Services.GetRequiredService<InMemoryRateLimiter>();
        var thumbs = app.Services.GetRequiredService<ThumbnailService>();
        var audit = app.Services.GetRequiredService<FileAuditService>();
        var factory = app.Services.GetRequiredService<SqliteConnectionFactory>();

        app.MapGet("/api/finance/config", async (HttpContext context) =>
        {
            var (device, failure) = await auth.AuthenticateDeviceAsync(context).ConfigureAwait(false);
            if (device is null) return WebJson.AuthFailure(failure!);
            return WebJson.Result(await svc.GetFinanceConfigAsync(context.RequestAborted).ConfigureAwait(false));
        });
        app.MapPost("/api/finance/config", async (HttpContext context) =>
        {
            var (device, failure) = await auth.AuthenticateDeviceAsync(context).ConfigureAwait(false);
            if (device is null) return WebJson.AuthFailure(failure!);
            var data = await WebJson.ReadJsonObjectAsync(context, context.RequestAborted).ConfigureAwait(false);
            if (data is null) return WebJson.Fail(400, "请提供 JSON 数据");
            return WebJson.Result(await svc.SaveFinanceConfigAsync(data, context.RequestAborted).ConfigureAwait(false));
        });

        app.MapGet("/api/local_order_thumb/info", async (HttpContext context) =>
        {
            var (user, failure) = await auth.AuthenticateMediaUserAsync(context).ConfigureAwait(false);
            if (user is null) return WebJson.AuthFailure(failure!);
            return WebJson.Result(await svc.LocalThumbInfoAsync(user, context.Request.Query["order_number"], context.Request.Query["name"], context.RequestAborted).ConfigureAwait(false));
        });
        app.MapGet("/api/local_order_thumb", async (HttpContext context) =>
        {
            var (user, failure) = await auth.AuthenticateMediaUserAsync(context).ConfigureAwait(false);
            if (user is null) return WebJson.AuthFailure(failure!);
            var fetch = await svc.FetchLocalThumbAsync(user, context.Request.Query["order_number"], context.Request.Query["name"], context.Request.Query["page"], context.RequestAborted).ConfigureAwait(false);
            if (fetch.Error is not null) return WebJson.Result(fetch.Error);
            context.Response.Headers["X-Preview-Page"] = fetch.Page.ToString(System.Globalization.CultureInfo.InvariantCulture);
            context.Response.Headers["X-Preview-Pages"] = fetch.Pages.ToString(System.Globalization.CultureInfo.InvariantCulture);
            context.Response.Headers.CacheControl = "private, max-age=86400";
            return Results.Bytes(fetch.Data!, fetch.Mime);
        });

        app.MapGet("/api/admin/recent_orders", async (HttpContext context) =>
        {
            var (admin, failure) = await auth.RequireAdminAsync(context).ConfigureAwait(false);
            if (admin is null) return WebJson.AuthFailure(failure!);
            if (!limiter.TryAcquire("recent_orders:" + admin.OpenId, 60, TimeSpan.FromMinutes(1)))
                return WebJson.Fail(429, "请求过于频繁，请稍后再试");
            var q = context.Request.Query;
            var paging = q.ContainsKey("page") || q.ContainsKey("per_page");
            return WebJson.Result(await svc.GetRecentOrdersAsync(q["limit"], q["page"], q["per_page"], paging,
                q["q"], q["status"], q["source"], q["date"], context.RequestAborted).ConfigureAwait(false));
        });

        // 管理端读取本地单云缩略图（设备 admin token；按客户端 IP 限流；严格参数/穿越校验）。
        app.MapGet("/api/admin/local_order_thumb", async (HttpContext context) =>
        {
            var (device, failure) = await auth.RequireDeviceScopeAsync(context, "admin").ConfigureAwait(false);
            if (device is null) return WebJson.AuthFailure(failure!);
            var ip = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            if (ip.Length > 64) ip = ip[..64];
            if (!limiter.TryAcquire("admin_local_thumb:" + ip, 180, TimeSpan.FromMinutes(1)))
                return WebJson.Fail(429, "请求过于频繁，请稍后再试", "rate_limited");
            var q = context.Request.Query;
            var rawOrder = q["order_number"].ToString();
            var rawName = q["name"].ToString();
            var orderNumber = rawOrder.Trim();
            var name = rawName.Trim();
            if (orderNumber.Length == 0 || name.Length == 0)
                return WebJson.Fail(400, "缺少 order_number 或 name", "bad_args");
            if (orderNumber.Length > 64 || name.Length > 200)
                return WebJson.Fail(400, "order_number 或 name 过长", "bad_args");
            if (!IsSafeOrderNumber(orderNumber))
                return WebJson.Fail(400, "order_number 不合法", "bad_args");
            if (!IsSafeThumbName(rawName, name))
                return WebJson.Fail(400, "name 不合法", "bad_args");
            var page = 1;
            var pageRaw = q["page"].ToString().Trim();
            if (pageRaw.Length > 0 && !int.TryParse(pageRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out page)) page = 1;
            page = Math.Clamp(page, 1, 999);
            var (data, mime, pages) = await thumbs.GetOrderThumbAsync(orderNumber, name, page, context.RequestAborted).ConfigureAwait(false);
            if (data is null)
            {
                if (page > 1 && pages > 0)
                {
                    return Results.Json(new JsonObject
                    {
                        ["success"] = false, ["code"] = "page_out_of_range", ["pages"] = pages,
                        ["message"] = $"第 {page} 页没有云端缩略图（云端仅保存了前 {pages} 页）",
                    }, statusCode: 404);
                }
                if (!await OrderExistsAsync(factory, orderNumber, context.RequestAborted).ConfigureAwait(false))
                {
                    return Results.Json(new JsonObject
                    {
                        ["success"] = false, ["code"] = "order_not_found",
                        ["message"] = "云端未找到该本地订单记录，无法获取缩略图",
                    }, statusCode: 404);
                }
                return Results.Json(new JsonObject
                {
                    ["success"] = false, ["code"] = "thumb_missing",
                    ["message"] = "云端暂无该本地单缩略图（可能打印时该电脑离线、工具版本过旧未回传，或已按保留期自动/手动清理）",
                }, statusCode: 404);
            }
            var isWebp = string.Equals(mime, "image/webp", StringComparison.OrdinalIgnoreCase);
            await audit.RecordAsync("local_order_thumb", "ok", orderNumber, "", "printer", isWebp ? ".webp" : ".jpeg",
                ct: context.RequestAborted).ConfigureAwait(false);
            context.Response.Headers["X-Preview-Page"] = page.ToString(CultureInfo.InvariantCulture);
            context.Response.Headers["X-Preview-Pages"] = (pages > 0 ? pages : page).ToString(CultureInfo.InvariantCulture);
            context.Response.Headers["X-Thumb-Source"] = "cloud";
            context.Response.Headers.CacheControl = "private, max-age=3600";
            return Results.Bytes(data, isWebp ? "image/webp" : "image/jpeg");
        });

        app.MapGet("/api/admin/recent_orders_limit", async (HttpContext context) =>
        {
            var (admin, failure) = await auth.RequireAdminAsync(context).ConfigureAwait(false);
            if (admin is null) return WebJson.AuthFailure(failure!);
            return WebJson.Result(await svc.GetRecentOrdersLimitAsync(admin, context.RequestAborted).ConfigureAwait(false));
        });
        app.MapPost("/api/admin/recent_orders_limit", async (HttpContext context) =>
        {
            var (admin, failure) = await auth.RequireAdminAsync(context).ConfigureAwait(false);
            if (admin is null) return WebJson.AuthFailure(failure!);
            var data = await WebJson.ReadJsonObjectAsync(context, context.RequestAborted).ConfigureAwait(false);
            if (data is null) return WebJson.Fail(400, "limit 必须为整数");
            return WebJson.Result(await svc.SaveRecentOrdersLimitAsync(admin, data, context.RequestAborted).ConfigureAwait(false));
        });

        app.MapGet("/api/statistics/my", async (HttpContext context) =>
        {
            var (user, failure) = await auth.AuthenticateUserAsync(context).ConfigureAwait(false);
            if (user is null) return WebJson.AuthFailure(failure!);
            return WebJson.Result(await svc.StatisticsMyAsync(user, context.Request.Query["year"], context.Request.Query["month"], context.RequestAborted).ConfigureAwait(false));
        });

        app.MapGet("/api/admin/statistics/revenue", async (HttpContext context) =>
        {
            var (device, failure) = await auth.RequireDeviceScopeAsync(context, "admin").ConfigureAwait(false);
            if (device is null) return WebJson.AuthFailure(failure!);
            var q = context.Request.Query;
            var (result, _) = await svc.StatisticsRevenueAsync(q["start_date"], q["end_date"], q["status"], context.RequestAborted).ConfigureAwait(false);
            return WebJson.Result(result);
        });
        app.MapGet("/api/admin/statistics/owners", async (HttpContext context) =>
        {
            var (device, failure) = await auth.RequireDeviceScopeAsync(context, "admin").ConfigureAwait(false);
            if (device is null) return WebJson.AuthFailure(failure!);
            var q = context.Request.Query;
            return WebJson.Result(await svc.StatisticsOwnersAsync(q["start_date"], q["end_date"], q["status"], context.RequestAborted).ConfigureAwait(false));
        });
        app.MapGet("/api/admin/statistics/months", async (HttpContext context) =>
        {
            var (device, failure) = await auth.RequireDeviceScopeAsync(context, "admin").ConfigureAwait(false);
            if (device is null) return WebJson.AuthFailure(failure!);
            return WebJson.Result(await svc.StatisticsMonthsAsync(context.RequestAborted).ConfigureAwait(false));
        });
    }

    private static bool IsSafeOrderNumber(string value)
    {
        if (value.Length is < 1 or > 64) return false;
        if (value.StartsWith('.') || value.EndsWith('.') || value.Contains("..", StringComparison.Ordinal)) return false;
        foreach (var c in value)
            if (!(char.IsAsciiLetterOrDigit(c) || c is '_' or '.' or ':' or '-')) return false;
        return true;
    }

    private static bool IsSafeThumbName(string raw, string trimmed)
    {
        if (trimmed.Length is < 1 or > 200) return false;
        foreach (var c in raw)
            if (c is '/' or '\\' or '\0' || char.IsControl(c)) return false;
        if (raw.Contains("..", StringComparison.Ordinal) || trimmed.Contains("..", StringComparison.Ordinal)) return false;
        return true;
    }

    private static async Task<bool> OrderExistsAsync(SqliteConnectionFactory factory, string orderNumber, CancellationToken ct)
    {
        await using var conn = await factory.OpenAsync(readOnly: true, cancellationToken: ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM orders WHERE order_number=$n LIMIT 1";
        cmd.Parameters.AddWithValue("$n", orderNumber);
        return await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) is not null;
    }
}
