using System.Globalization;
using System.Text.Json.Nodes;
using Hn.Backend.Auth;
using Hn.Backend.Data;
using Hn.Backend.Http;
using Hn.Backend.Orders;
using Hn.Backend.Realtime;
using Hn.Backend.Users;
using Microsoft.Data.Sqlite;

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
        var realtime = app.Services.GetRequiredService<RealtimeHub>();
        var factory = app.Services.GetRequiredService<SqliteConnectionFactory>();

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

        // 移动端管理员人工订正：Bearer + 管理员；唯一核心仍是 orders.AdminFixStatusAsync。
        app.MapPost("/api/admin/mobile_order_status", async (HttpContext context) =>
        {
            var (admin, failure) = await auth.RequireAdminAsync(context).ConfigureAwait(false);
            if (admin is null) return WebJson.AuthFailure(failure!);
            if (!limiter.TryAcquire("mobile_order_status:" + admin.OpenId, 30, TimeSpan.FromMinutes(1)))
                return WebJson.Fail(429, "请求过于频繁，请稍后再试");
            var data = await WebJson.ReadJsonObjectAsync(context, context.RequestAborted).ConfigureAwait(false) ?? new JsonObject();
            var payload = new JsonObject();
            foreach (var kv in data) payload[kv.Key] = kv.Value?.DeepClone();
            var by = ReadLooseText(data["by"]).Trim();
            if (by.Length > 32) by = by[..32];
            if (by.Length == 0)
            {
                try
                {
                    await using var conn = await factory.OpenAsync(readOnly: true, cancellationToken: context.RequestAborted).ConfigureAwait(false);
                    await using var cmd = conn.CreateCommand();
                    cmd.CommandText = "SELECT COALESCE(nickname,'') FROM users WHERE openid=$o LIMIT 1";
                    cmd.Parameters.AddWithValue("$o", admin.OpenId);
                    var nickname = (await cmd.ExecuteScalarAsync(context.RequestAborted).ConfigureAwait(false) as string ?? "").Trim();
                    if (nickname.Length > 32) nickname = nickname[..32];
                    by = nickname;
                }
                catch (SqliteException) { }
            }
            if (by.Length == 0) by = "管理员";
            payload["by"] = by;
            var result = await orders.AdminFixStatusAsync(payload, context.RequestAborted).ConfigureAwait(false);
            if (result.Status == 200 && result.Body["success"]?.GetValue<bool>() == true && result.Body["notify_devices"]?.GetValue<bool>() == true)
            {
                try { await NotifyOrderNoLongerPrintableAsync(factory, realtime, result.Body, context.RequestAborted).ConfigureAwait(false); }
                catch (Exception exception) when (exception is SqliteException or System.Net.WebSockets.WebSocketException or IOException or InvalidOperationException) { }
            }
            return WebJson.Result(result);
        });
    }

    private static string ReadLooseText(JsonNode? node)
    {
        if (node is null) return "";
        if (node is JsonValue value && value.TryGetValue<string>(out var text)) return text;
        return (node.ToJsonString() ?? "").Trim('"');
    }

    private static async Task NotifyOrderNoLongerPrintableAsync(SqliteConnectionFactory factory, RealtimeHub realtime, JsonObject body, CancellationToken ct)
    {
        var rawId = body["order_id"]?.ToString() ?? "";
        if (!long.TryParse(rawId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var orderId) || orderId <= 0) return;
        var status = body["status"]?.ToString() ?? "";
        var candidates = new HashSet<string>(StringComparer.Ordinal);
        var taskIds = new JsonArray();
        await using var conn = await factory.OpenAsync(readOnly: true, cancellationToken: ct).ConfigureAwait(false);
        await using (var q = conn.CreateCommand())
        {
            q.CommandText = "SELECT COALESCE(target_client,'') FROM orders WHERE id=$id";
            q.Parameters.AddWithValue("$id", orderId);
            var target = (await q.ExecuteScalarAsync(ct).ConfigureAwait(false) as string ?? "").Trim();
            if (target.Length > 0) candidates.Add(target);
        }
        await using (var q = conn.CreateCommand())
        {
            q.CommandText = "SELECT id, COALESCE(operator_client,''), COALESCE(last_operator_client,'') FROM order_files WHERE order_id=$id";
            q.Parameters.AddWithValue("$id", orderId);
            await using var r = await q.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false))
            {
                taskIds.Add(r.GetInt64(0));
                var op = r.GetString(1).Trim();
                var last = r.GetString(2).Trim();
                if (op.Length > 0) candidates.Add(op);
                if (last.Length > 0) candidates.Add(last);
            }
        }
        if (candidates.Count == 0) return;
        var payload = new JsonObject
        {
            ["order_id"] = orderId, ["task_ids"] = taskIds, ["reason"] = "manual_fix", ["status"] = status,
        };
        foreach (var clientId in candidates)
            await realtime.SendEventAsync(clientId, "order_canceled", payload, ct).ConfigureAwait(false);
    }
}
