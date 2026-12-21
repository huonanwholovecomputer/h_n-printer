using System.Text.Json.Nodes;
using Hn.Backend.Auth;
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
            var q = context.Request.Query;
            var paging = q.ContainsKey("page") || q.ContainsKey("per_page");
            return WebJson.Result(await svc.GetRecentOrdersAsync(q["limit"], q["page"], q["per_page"], paging, context.RequestAborted).ConfigureAwait(false));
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
}
