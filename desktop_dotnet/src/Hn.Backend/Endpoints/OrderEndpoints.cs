using System.Globalization;
using System.Text.Json.Nodes;
using Hn.Backend.Auth;
using Hn.Backend.Http;
using Hn.Backend.Orders;
using Hn.Backend.Users;

namespace Hn.Backend.Endpoints;

/// <summary>P4-C 订单/父子单状态机、本地单同步、设备最终裁决与管理员订单人工订正路由。</summary>
public static class OrderEndpoints
{
    private static JsonObject QueryJson(HttpContext context)
    {
        var obj = new JsonObject();
        foreach (var kv in context.Request.Query) obj[kv.Key] = kv.Value.ToString();
        return obj;
    }

    private static bool TryPositiveLong(string raw, out long id)
        => long.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out id) && id > 0 && (raw.Length == 1 || raw[0] != '0');

    private static bool TryOrderId(JsonNode? node, out long id)
    {
        id = 0;
        var raw = node is JsonValue v && v.TryGetValue<string>(out var s) ? s : node?.ToJsonString() ?? "";
        if (raw.Length == 0 || raw.Any(c => c < '0' || c > '9') || (raw.Length > 1 && raw[0] == '0')) return false;
        return long.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out id) && id > 0;
    }

    public static void Map(WebApplication app)
    {
        var auth = app.Services.GetRequiredService<AuthService>();
        var orders = app.Services.GetRequiredService<OrderLifecycleService>();
        var limiter = app.Services.GetRequiredService<InMemoryRateLimiter>();
        var realtime = app.Services.GetRequiredService<Hn.Backend.Realtime.RealtimeHub>();

        app.MapGet("/api/next_order_number", async (HttpContext context) =>
        {
            var (device, failure) = await auth.RequireDeviceScopeAsync(context, "print").ConfigureAwait(false);
            if (device is null) return WebJson.AuthFailure(failure!);
            return WebJson.Result(await orders.NextOrderNumberAsync(device.ClientId, QueryJson(context), context.RequestAborted).ConfigureAwait(false));
        });

        app.MapPost("/api/submit_order", async (HttpContext context) =>
        {
            var (user, failure) = await auth.RequirePrinterAccessAsync(context).ConfigureAwait(false);
            if (user is null) return WebJson.AuthFailure(failure!);
            if (!limiter.TryAcquire("submit_order:" + user.OpenId, 30, TimeSpan.FromMinutes(1)))
                return WebJson.Fail(429, "提交过于频繁，请稍后再试");
            var data = await WebJson.ReadJsonObjectAsync(context, context.RequestAborted).ConfigureAwait(false);
            if (data is null) return WebJson.Fail(400, "请提供 JSON 数据");
            var result = await orders.CreateOrderAsync(user, data, context.RequestAborted).ConfigureAwait(false);
            try { await realtime.PushOrderCreatedAsync(result, data, context.RequestAborted).ConfigureAwait(false); }
            catch (Exception exception) when (exception is Microsoft.Data.Sqlite.SqliteException or System.Net.WebSockets.WebSocketException or IOException or InvalidOperationException) { }
            return WebJson.Result(result);
        });

        app.MapGet("/api/orders", async (HttpContext context) =>
        {
            var (user, failure) = await auth.AuthenticateUserAsync(context).ConfigureAwait(false);
            if (user is null) return WebJson.AuthFailure(failure!);
            var page = WebJson.QueryInt(context, "page", 1);
            var perPage = WebJson.QueryInt(context, "per_page", 20);
            return WebJson.Result(await orders.ListOrdersAsync(user, page, perPage, context.Request.Query["view"].ToString(), context.Request.Query["source"].ToString(), context.RequestAborted).ConfigureAwait(false));
        });

        app.MapGet("/api/order/{orderId}", async (HttpContext context, string orderId) =>
        {
            var (user, failure) = await auth.AuthenticateUserAsync(context).ConfigureAwait(false);
            if (user is null) return WebJson.AuthFailure(failure!);
            if (!TryPositiveLong(orderId, out var id)) return WebJson.Fail(404, "任务不存在或无权访问");
            return WebJson.Result(await orders.GetOrderDetailAsync(id, user, context.RequestAborted).ConfigureAwait(false));
        });

        app.MapGet("/api/order_price/{orderId}", async (HttpContext context, string orderId) =>
        {
            var (user, failure) = await auth.AuthenticateUserAsync(context).ConfigureAwait(false);
            if (user is null) return WebJson.AuthFailure(failure!);
            if (!TryPositiveLong(orderId, out var id)) return WebJson.Fail(404, "任务不存在或无权访问");
            return WebJson.Result(await orders.GetOrderPriceAsync(id, user, context.RequestAborted).ConfigureAwait(false));
        });

        app.MapPost("/api/cancel_order", async (HttpContext context) =>
        {
            var (user, failure) = await auth.AuthenticateUserAsync(context).ConfigureAwait(false);
            if (user is null) return WebJson.AuthFailure(failure!);
            var data = await WebJson.ReadJsonObjectAsync(context, context.RequestAborted).ConfigureAwait(false);
            if (data is null) return WebJson.Fail(400, "请提供 JSON 数据");
            return WebJson.Result(await orders.CancelUserOrderAsync(user, data, context.RequestAborted).ConfigureAwait(false));
        });

        app.MapPost("/api/accept_order", async (HttpContext context) =>
        {
            var (device, failure) = await auth.RequireDeviceScopeAsync(context, "print").ConfigureAwait(false);
            if (device is null) return WebJson.AuthFailure(failure!);
            var data = await WebJson.ReadJsonObjectAsync(context, context.RequestAborted).ConfigureAwait(false);
            if (data is null) return WebJson.Fail(400, "order_id 不合法");
            if (!TryOrderId(data["order_id"], out var id)) return WebJson.Fail(400, "order_id 不合法");
            return WebJson.Result(await orders.AcceptOrderAsync(id, device.ClientId, context.RequestAborted).ConfigureAwait(false));
        });

        app.MapPost("/api/reject_order", async (HttpContext context) =>
        {
            var (device, failure) = await auth.RequireDeviceScopeAsync(context, "print").ConfigureAwait(false);
            if (device is null) return WebJson.AuthFailure(failure!);
            var data = await WebJson.ReadJsonObjectAsync(context, context.RequestAborted).ConfigureAwait(false);
            if (data is null) return WebJson.Fail(400, "order_id 不合法");
            if (!TryOrderId(data["order_id"], out var id)) return WebJson.Fail(400, "order_id 不合法");
            return WebJson.Result(await orders.RejectOrderAsync(id, device.ClientId, context.RequestAborted).ConfigureAwait(false));
        });

        app.MapPost("/api/abandon_order", async (HttpContext context) =>
        {
            var (device, failure) = await auth.RequireDeviceScopeAsync(context, "print").ConfigureAwait(false);
            if (device is null) return WebJson.AuthFailure(failure!);
            var data = await WebJson.ReadJsonObjectAsync(context, context.RequestAborted).ConfigureAwait(false);
            if (data is null) return WebJson.Fail(400, "order_id 不合法");
            if (!TryOrderId(data["order_id"], out var id)) return WebJson.Fail(400, "order_id 不合法");
            return WebJson.Result(await orders.AbandonOrderAsync(id, context.RequestAborted).ConfigureAwait(false));
        });

        app.MapPost("/api/abandon_reserved_order", async (HttpContext context) =>
        {
            var (device, failure) = await auth.RequireDeviceScopeAsync(context, "print").ConfigureAwait(false);
            if (device is null) return WebJson.AuthFailure(failure!);
            var data = await WebJson.ReadJsonObjectAsync(context, context.RequestAborted).ConfigureAwait(false);
            if (data is null) return WebJson.Fail(400, "order_number 不合法");
            return WebJson.Result(await orders.AbandonReservedAsync(data, context.RequestAborted).ConfigureAwait(false));
        });

        app.MapPost("/api/local_orders", async (HttpContext context) =>
        {
            var (device, failure) = await auth.RequireDeviceScopeAsync(context, "print").ConfigureAwait(false);
            if (device is null) return WebJson.AuthFailure(failure!);
            var data = await WebJson.ReadJsonObjectAsync(context, context.RequestAborted).ConfigureAwait(false);
            if (data is null) return WebJson.Fail(400, "请提供 JSON 数据");
            var clientHeader = context.Request.Headers["X-Client-Id"].ToString();
            return WebJson.Result(await orders.LocalOrdersAsync(data, clientHeader, context.RequestAborted).ConfigureAwait(false));
        });

        app.MapPost("/api/local_order_status", async (HttpContext context) =>
        {
            var (device, failure) = await auth.RequireDeviceScopeAsync(context, "print").ConfigureAwait(false);
            if (device is null) return WebJson.AuthFailure(failure!);
            var data = await WebJson.ReadJsonObjectAsync(context, context.RequestAborted).ConfigureAwait(false);
            if (data is null) return WebJson.Fail(400, "order_number 不合法");
            return WebJson.Result(await orders.LocalOrderStatusAsync(data, context.RequestAborted).ConfigureAwait(false));
        });

        app.MapPost("/api/local_order_metrics", async (HttpContext context) =>
        {
            var (device, failure) = await auth.RequireDeviceScopeAsync(context, "print").ConfigureAwait(false);
            if (device is null) return WebJson.AuthFailure(failure!);
            var data = await WebJson.ReadJsonObjectAsync(context, context.RequestAborted).ConfigureAwait(false);
            if (data is null) return WebJson.Fail(400, "files 不合法");
            return WebJson.Result(await orders.LocalOrderMetricsAsync(data, context.RequestAborted).ConfigureAwait(false));
        });

        app.MapGet("/api/order_file/{orderFileId}/coverage", async (HttpContext context, string orderFileId) =>
        {
            var (device, failure) = await auth.AuthenticateDeviceAsync(context).ConfigureAwait(false);
            if (device is null) return WebJson.AuthFailure(failure!);
            if (!TryPositiveLong(orderFileId, out var id)) return WebJson.Fail(404, "文件不存在");
            return WebJson.Result(await orders.GetFileCoverageAsync(id, context.RequestAborted).ConfigureAwait(false));
        });

        app.MapPost("/api/local/order_stage", async (HttpContext context) =>
        {
            var (device, failure) = await auth.RequireDeviceScopeAsync(context, "print").ConfigureAwait(false);
            if (device is null) return WebJson.AuthFailure(failure!);
            var data = await WebJson.ReadJsonObjectAsync(context, context.RequestAborted).ConfigureAwait(false);
            if (data is null) return WebJson.Fail(400, "order_number 不合法");
            return WebJson.Result(await orders.LocalOrderStageAsync(data, context.RequestAborted).ConfigureAwait(false));
        });

        // 管理员订单人工订正：与 Python 一致，仅设备 X-Printer-Token 且 admin scope。
        app.MapPost("/api/admin/order_status", async (HttpContext context) =>
        {
            var (device, failure) = await auth.RequireDeviceScopeAsync(context, "admin").ConfigureAwait(false);
            if (device is null) return WebJson.AuthFailure(failure!);
            var data = await WebJson.ReadJsonObjectAsync(context, context.RequestAborted).ConfigureAwait(false);
            if (data is null) return WebJson.Fail(400, "请提供 JSON 数据");
            return WebJson.Result(await orders.AdminFixStatusAsync(data, context.RequestAborted).ConfigureAwait(false));
        });
        app.MapPost("/api/admin/order_type", async (HttpContext context) =>
        {
            var (device, failure) = await auth.RequireDeviceScopeAsync(context, "admin").ConfigureAwait(false);
            if (device is null) return WebJson.AuthFailure(failure!);
            var data = await WebJson.ReadJsonObjectAsync(context, context.RequestAborted).ConfigureAwait(false);
            if (data is null) return WebJson.Fail(400, "请提供 JSON 数据");
            return WebJson.Result(await orders.AdminFixOrderTypeAsync(data, context.RequestAborted).ConfigureAwait(false));
        });
        app.MapPost("/api/admin/order_user", async (HttpContext context) =>
        {
            var (device, failure) = await auth.RequireDeviceScopeAsync(context, "admin").ConfigureAwait(false);
            if (device is null) return WebJson.AuthFailure(failure!);
            var data = await WebJson.ReadJsonObjectAsync(context, context.RequestAborted).ConfigureAwait(false);
            if (data is null) return WebJson.Fail(400, "请提供 JSON 数据");
            return WebJson.Result(await orders.AdminFixOrderUserAsync(data, context.RequestAborted).ConfigureAwait(false));
        });
    }
}
