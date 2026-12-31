using System.Globalization;
using System.Text.Json.Nodes;
using Hn.Backend.Auth;
using Hn.Backend.Devices;
using Hn.Backend.Files;
using Hn.Backend.Http;
using Hn.Backend.Publisher;
using Hn.Backend.Realtime;
using Hn.Backend.Station;
using Hn.Backend.Users;

namespace Hn.Backend.Endpoints;

/// <summary>P4-E 设备同步/接单/能力（硬规矩 20）+ publisher 5 条（独立设备 admin token 且 X-Client-Id 匹配）。</summary>
public static class DeviceSyncEndpoints
{
    private static async Task<(string ClientId, ServiceResult? Failure)> RequirePublisherAsync(HttpContext context, DeviceTokenService tokens)
    {
        var token = context.Request.Headers["X-Printer-Token"].ToString();
        var supplied = context.Request.Headers["X-Client-Id"].ToString().Trim();
        var principal = await tokens.AuthenticateAsync(token, null, context.RequestAborted).ConfigureAwait(false);
        ServiceResult Fail(string code, string message) => new(403, new JsonObject { ["success"] = false, ["code"] = code, ["message"] = message });
        if (principal is null) return ("", Fail("TOKEN_INVALID", "token 无效"));
        if (principal.Legacy || principal.ClientId.Length == 0) return ("", Fail("DEVICE_TOKEN_REQUIRED", "本机没有独立设备令牌：请先在「云端连接设置」重新签发本机 token"));
        if (!principal.HasScope("admin")) return ("", Fail("SCOPE_REQUIRED", "设备令牌缺少 admin 权限"));
        if (supplied.Length == 0) return ("", Fail("CLIENT_ID_REQUIRED", "缺少 X-Client-Id"));
        if (!string.Equals(supplied, principal.ClientId, StringComparison.Ordinal)) return ("", Fail("CLIENT_ID_MISMATCH", "X-Client-Id 与 token 不匹配"));
        return (principal.ClientId, null);
    }

    public static void Map(WebApplication app)
    {
        var auth = app.Services.GetRequiredService<AuthService>();
        var devices = app.Services.GetRequiredService<DeviceRegistryService>();
        var publisher = app.Services.GetRequiredService<PublisherService>();
        var files = app.Services.GetRequiredService<FileStorageService>();
        var tokens = app.Services.GetRequiredService<DeviceTokenService>();
        var limiter = app.Services.GetRequiredService<InMemoryRateLimiter>();
        var modes = app.Services.GetRequiredService<DeviceModeService>();
        var stationControl = app.Services.GetRequiredService<StationControlService>();
        var realtime = app.Services.GetRequiredService<RealtimeHub>();

        app.MapGet("/api/printer_status", async (HttpContext context) =>
        {
            var result = await devices.PrinterStatusAsync(context.RequestAborted).ConfigureAwait(false);
            return WebJson.Result(result);
        });

        app.MapGet("/api/pull_queued_orders", async (HttpContext context) =>
        {
            var (device, failure) = await auth.RequireDeviceScopeAsync(context, "print").ConfigureAwait(false);
            if (device is null) return WebJson.AuthFailure(failure!);
            var principalClientId = (device.ClientId ?? "").Trim();
            var queryClientId = context.Request.Query["client_id"].ToString().Trim();
            var modeClientId = principalClientId.Length > 0 ? principalClientId : queryClientId;
            if (modeClientId.Length == 0) modeClientId = Environment.MachineName;
            var mode = await modes.GetModeAsync(modeClientId, context.RequestAborted).ConfigureAwait(false);
            if (mode["accept_orders"] is JsonValue acceptValue && acceptValue.TryGetValue<bool>(out var accept) && !accept)
            {
                var publicFields = await modes.PublicModeFieldsAsync(modeClientId, context.RequestAborted).ConfigureAwait(false);
                var blocked = new JsonObject
                {
                    ["success"] = true, ["orders"] = new JsonArray(), ["count"] = 0, ["take_orders"] = false, ["order_paused"] = true,
                };
                foreach (var kv in publicFields) blocked[kv.Key] = kv.Value?.DeepClone();
                return WebJson.Result(new ServiceResult(200, blocked));
            }
            if (!await stationControl.IsStationAcceptingAsync(modeClientId, context.RequestAborted).ConfigureAwait(false))
            {
                return WebJson.Result(new ServiceResult(200, new JsonObject
                {
                    ["success"] = true, ["orders"] = new JsonArray(), ["count"] = 0, ["take_orders"] = false,
                    ["paused"] = true, ["active_client_id"] = "",
                }));
            }
            var result = await devices.PullQueuedOrdersAsync(context.Request.Query["client_id"], context.Request.Query["device_name"], context.Request.Query["sched_proto"], device.ClientId, context.RequestAborted).ConfigureAwait(false);
            return WebJson.Result(result);
        });

        app.MapPost("/api/printer/mode", async (HttpContext context) =>
        {
            var (device, failure) = await auth.AuthenticateDeviceAsync(context).ConfigureAwait(false);
            if (device is null) return WebJson.AuthFailure(failure!);
            var data = await WebJson.ReadJsonObjectAsync(context, context.RequestAborted).ConfigureAwait(false);
            if (data is null) return WebJson.Fail(400, "请求体必须是 JSON 对象");
            var (clientId, badRequest) = ResolveModeClientId(data, context);
            if (badRequest is not null) return WebJson.Result(badRequest);
            var result = await modes.UpdateModeAsync(clientId, data, context.RequestAborted).ConfigureAwait(false);
            if (result.Status == 200 && result.Body["success"]?.GetValue<bool>() == true)
            {
                var payload = new JsonObject { ["client_id"] = clientId };
                foreach (var kv in result.Body)
                    if (kv.Key is not ("success" or "client_id")) payload[kv.Key] = kv.Value?.DeepClone();
                try { await realtime.BroadcastAsync("device_mode_state", payload, context.RequestAborted).ConfigureAwait(false); }
                catch (Exception exception) when (exception is Microsoft.Data.Sqlite.SqliteException or System.Net.WebSockets.WebSocketException or IOException or InvalidOperationException or ObjectDisposedException) { }
            }
            return WebJson.Result(result);
        });

        app.MapPost("/api/printer/pause_deferred", async (HttpContext context) =>
        {
            var (device, failure) = await auth.AuthenticateDeviceAsync(context).ConfigureAwait(false);
            if (device is null) return WebJson.AuthFailure(failure!);
            var data = await WebJson.ReadJsonObjectAsync(context, context.RequestAborted).ConfigureAwait(false);
            if (data is null)
            {
                if (context.Request.ContentLength is null or 0) data = new JsonObject();
                else return WebJson.Fail(400, "请求体必须是 JSON 对象");
            }
            var (clientId, badRequest) = ResolveModeClientId(data, context);
            if (badRequest is not null) return WebJson.Result(badRequest);
            var result = await modes.RequeuePausedAsync(clientId, data["task_ids"], data["task_id"], context.RequestAborted).ConfigureAwait(false);
            if (result.Status == 200 && result.Body["success"]?.GetValue<bool>() == true)
            {
                var requeued = result.Body["requeued"] is JsonValue rv && rv.TryGetValue<int>(out var count) ? count : 0;
                var reason = ReadLooseText(data["reason"]).Trim();
                if (reason.Length == 0) reason = "pause_deferred";
                var payload = new JsonObject
                {
                    ["client_id"] = clientId,
                    ["task_ids"] = DeviceModeService.NormalizeTaskIds(data["task_ids"], data["task_id"]),
                    ["requeued"] = requeued,
                    ["reason"] = reason,
                };
                try { await realtime.BroadcastAsync("pause_deferred", payload, context.RequestAborted).ConfigureAwait(false); }
                catch (Exception exception) when (exception is Microsoft.Data.Sqlite.SqliteException or System.Net.WebSockets.WebSocketException or IOException or InvalidOperationException or ObjectDisposedException) { }
            }
            return WebJson.Result(result);
        });

        app.MapPost("/api/printer/claim", async (HttpContext context) =>
        {
            var (device, failure) = await auth.RequireDeviceScopeAsync(context, "print").ConfigureAwait(false);
            if (device is null) return WebJson.AuthFailure(failure!);
            var data = await WebJson.ReadJsonObjectAsync(context, context.RequestAborted).ConfigureAwait(false);
            if (data is null) return WebJson.Fail(400, "请提供 JSON 数据");
            return WebJson.Result(await devices.ClaimAsync(data, context.RequestAborted).ConfigureAwait(false));
        });

        app.MapPost("/api/printer/release", async (HttpContext context) =>
        {
            var (device, failure) = await auth.RequireDeviceScopeAsync(context, "print").ConfigureAwait(false);
            if (device is null) return WebJson.AuthFailure(failure!);
            var data = await WebJson.ReadJsonObjectAsync(context, context.RequestAborted).ConfigureAwait(false) ?? new JsonObject();
            return WebJson.Result(await devices.ReleaseAsync(data, context.RequestAborted).ConfigureAwait(false));
        });

        app.MapGet("/api/printer/devices", async (HttpContext context) =>
        {
            var (device, failure) = await auth.RequireDeviceScopeAsync(context, "print").ConfigureAwait(false);
            if (device is null) return WebJson.AuthFailure(failure!);
            return WebJson.Result(await devices.ListDevicesAsync(context.RequestAborted).ConfigureAwait(false));
        });

        app.MapPost("/api/printer/stack_mode", async (HttpContext context) =>
        {
            var (user, failure) = await auth.AuthenticateUserAsync(context).ConfigureAwait(false);
            if (user is null) return WebJson.AuthFailure(failure!);
            var data = await WebJson.ReadJsonObjectAsync(context, context.RequestAborted).ConfigureAwait(false) ?? new JsonObject();
            return WebJson.Result(await devices.StackModeAsync(user, data, context.RequestAborted).ConfigureAwait(false));
        });

        app.MapPost("/api/printer/capability", async (HttpContext context) =>
        {
            var (device, failure) = await auth.RequireDeviceScopeAsync(context, "print").ConfigureAwait(false);
            if (device is null) return WebJson.AuthFailure(failure!);
            var data = await WebJson.ReadJsonObjectAsync(context, context.RequestAborted).ConfigureAwait(false);
            if (data is null) return WebJson.Fail(400, "请提供 JSON 数据");
            return WebJson.Result(await devices.SetCapabilityAsync(data, context.RequestAborted).ConfigureAwait(false));
        });

        app.MapGet("/api/claiming_devices", async (HttpContext context) =>
        {
            var result = await devices.ClaimingDevicesAsync(context.RequestAborted).ConfigureAwait(false);
            return WebJson.Result(result);
        });

        app.MapPost("/api/admin/device_pin_order", async (HttpContext context) =>
        {
            var (admin, failure) = await auth.RequireAdminAsync(context).ConfigureAwait(false);
            if (admin is null) return WebJson.AuthFailure(failure!);
            var data = await WebJson.ReadJsonObjectAsync(context, context.RequestAborted).ConfigureAwait(false);
            if (data is null) return WebJson.Fail(400, "请求体必须是 JSON 对象");
            return WebJson.Result(await devices.SetPinOrderAsync(data, context.RequestAborted).ConfigureAwait(false));
        });

        app.MapPost("/api/printer/bind_owner", async (HttpContext context) =>
        {
            var (device, failure) = await auth.RequireDeviceScopeAsync(context, "print").ConfigureAwait(false);
            if (device is null) return WebJson.AuthFailure(failure!);
            var data = await WebJson.ReadJsonObjectAsync(context, context.RequestAborted).ConfigureAwait(false);
            if (data is null) return WebJson.Fail(400, "请提供 JSON 数据");
            return WebJson.Result(await devices.BindOwnerAsync(data, context.RequestAborted).ConfigureAwait(false));
        });

        app.MapPost("/api/printer/devices/delete", async (HttpContext context) =>
        {
            var (device, failure) = await auth.RequireDeviceScopeAsync(context, "admin").ConfigureAwait(false);
            if (device is null) return WebJson.AuthFailure(failure!);
            var data = await WebJson.ReadJsonObjectAsync(context, context.RequestAborted).ConfigureAwait(false) ?? new JsonObject();
            return WebJson.Result(await devices.DeleteDeviceAsync(data, context.RequestAborted).ConfigureAwait(false));
        });

        app.MapPost("/api/printer/devices/cleanup", async (HttpContext context) =>
        {
            var (device, failure) = await auth.RequireDeviceScopeAsync(context, "admin").ConfigureAwait(false);
            if (device is null) return WebJson.AuthFailure(failure!);
            var data = await WebJson.ReadJsonObjectAsync(context, context.RequestAborted).ConfigureAwait(false) ?? new JsonObject();
            return WebJson.Result(await devices.CleanupDevicesAsync(data, context.RequestAborted).ConfigureAwait(false));
        });

        app.MapGet("/api/printer/orders", async (HttpContext context) =>
        {
            var (device, failure) = await auth.RequireDeviceScopeAsync(context, "admin").ConfigureAwait(false);
            if (device is null) return WebJson.AuthFailure(failure!);
            var key = context.Request.Headers["X-Client-Id"].ToString().Trim();
            if (key.Length == 0) key = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            if (!limiter.TryAcquire("printer_orders:" + key, 60, TimeSpan.FromMinutes(1)))
                return WebJson.Fail(429, "请求过于频繁，请稍后再试");
            var q = context.Request.Query;
            return WebJson.Result(await devices.PrinterOrdersViewAsync(q["since"], q["until"], q["limit"], q["offset"], q["order"], q["source"], q["owner"], q["file"], q["status"], context.RequestAborted).ConfigureAwait(false));
        });

        app.MapGet("/api/printer/dl/code", async (HttpContext context) =>
        {
            var (device, failure) = await auth.RequireDeviceScopeAsync(context, "admin").ConfigureAwait(false);
            if (device is null) return WebJson.AuthFailure(failure!);
            return WebJson.Result(await devices.CurrentInternalCodeAsync(context.RequestAborted).ConfigureAwait(false));
        });

        // ---------- publisher 5 条 ----------
        app.MapPost("/api/publisher/upload", async (HttpContext context) =>
        {
            var (clientId, failure) = await RequirePublisherAsync(context, tokens).ConfigureAwait(false);
            if (failure is not null) return WebJson.Result(failure);
            if (!limiter.TryAcquire("publisher_upload:" + clientId, 30, TimeSpan.FromMinutes(1)))
                return WebJson.Result(new ServiceResult(429, new JsonObject { ["success"] = false, ["code"] = "RATE_LIMITED", ["message"] = "上传过于频繁，请稍后再试" }));
            return WebJson.Result(await files.UploadAsync(context, "local", clientId, context.RequestAborted).ConfigureAwait(false));
        });

        app.MapPost("/api/publisher/orders", async (HttpContext context) =>
        {
            var (clientId, failure) = await RequirePublisherAsync(context, tokens).ConfigureAwait(false);
            if (failure is not null) return WebJson.Result(failure);
            if (!limiter.TryAcquire("publisher_submit:" + clientId, 20, TimeSpan.FromMinutes(1)))
                return WebJson.Result(new ServiceResult(429, new JsonObject { ["success"] = false, ["code"] = "RATE_LIMITED", ["message"] = "提交过于频繁，请稍后再试" }));
            var data = await WebJson.ReadJsonObjectAsync(context, context.RequestAborted).ConfigureAwait(false);
            if (data is null || data.Count == 0)
                return WebJson.Result(new ServiceResult(400, new JsonObject { ["success"] = false, ["code"] = "BAD_REQUEST", ["message"] = "请提供 JSON 数据" }));
            return WebJson.Result(await publisher.CreateOrderAsync(clientId, data, context.RequestAborted).ConfigureAwait(false));
        });

        app.MapGet("/api/publisher/time", async (HttpContext context) =>
        {
            var (clientId, failure) = await RequirePublisherAsync(context, tokens).ConfigureAwait(false);
            if (failure is not null) return WebJson.Result(failure);
            if (!limiter.TryAcquire("publisher_time:" + clientId, 60, TimeSpan.FromMinutes(1)))
                return WebJson.Result(new ServiceResult(429, new JsonObject { ["success"] = false, ["code"] = "RATE_LIMITED", ["message"] = "查询过于频繁" }));
            return WebJson.Result(publisher.Time());
        });

        app.MapGet("/api/publisher/orders", async (HttpContext context) =>
        {
            var (clientId, failure) = await RequirePublisherAsync(context, tokens).ConfigureAwait(false);
            if (failure is not null) return WebJson.Result(failure);
            if (!limiter.TryAcquire("publisher_query:" + clientId, 60, TimeSpan.FromMinutes(1)))
                return WebJson.Result(new ServiceResult(429, new JsonObject { ["success"] = false, ["code"] = "RATE_LIMITED", ["message"] = "查询过于频繁" }));
            return WebJson.Result(await publisher.ListOrdersAsync(clientId, context.Request.Query["ids"], context.Request.Query["client_request_id"], context.RequestAborted).ConfigureAwait(false));
        });

        app.MapPost("/api/publisher/cancel", async (HttpContext context) =>
        {
            var (clientId, failure) = await RequirePublisherAsync(context, tokens).ConfigureAwait(false);
            if (failure is not null) return WebJson.Result(failure);
            if (!limiter.TryAcquire("publisher_cancel:" + clientId, 10, TimeSpan.FromMinutes(1)))
                return WebJson.Result(new ServiceResult(429, new JsonObject { ["success"] = false, ["code"] = "RATE_LIMITED", ["message"] = "操作过于频繁，请稍后再试" }));
            var data = await WebJson.ReadJsonObjectAsync(context, context.RequestAborted).ConfigureAwait(false) ?? new JsonObject();
            return WebJson.Result(await publisher.CancelAsync(clientId, data, context.RequestAborted).ConfigureAwait(false));
        });
    }

    private static ServiceResult Fail(int status, string message)
        => new(status, new JsonObject { ["success"] = false, ["message"] = message });

    private static string ReadLooseText(JsonNode? node)
    {
        if (node is null) return "";
        if (node is JsonValue value && value.TryGetValue<string>(out var text)) return text;
        return (node.ToJsonString() ?? "").Trim('"');
    }

    /// <summary>client_id 取 body["client_id"]，空则 X-Client-Id 头；1..64 字符。Python 不校验 token 与 client_id 一致。</summary>
    private static (string ClientId, ServiceResult? Failure) ResolveModeClientId(JsonObject data, HttpContext context)
    {
        var bodyClient = "";
        if (data.TryGetPropertyValue("client_id", out var node) && node is not null)
        {
            if (node is not JsonValue value || !value.TryGetValue<string>(out var text))
                return ("", Fail(400, "client_id 无效"));
            bodyClient = text.Trim();
        }
        var clientId = bodyClient.Length > 0 ? bodyClient : context.Request.Headers["X-Client-Id"].ToString().Trim();
        if (clientId.Length == 0 || clientId.Length > 64) return ("", Fail(400, "client_id 无效"));
        return (clientId, null);
    }
}
