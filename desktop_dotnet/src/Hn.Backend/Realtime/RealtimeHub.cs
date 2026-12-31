using System.Collections.Concurrent;
using System.Globalization;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Hn.Backend.Auth;
using Hn.Backend.Data;
using Hn.Backend.Devices;
using Hn.Backend.Orders;
using Hn.Backend.Users;

namespace Hn.Backend.Realtime;

/// <summary>
/// P4-04 原生 WebSocket 实时通道（/ws/printer）：
///   · 握手认证只认请求头 X-Printer-Token + X-Client-Id（绝不读 query/body 的 token），失败 403 明确 JSON；
///   · 帧协议对称 JSON：{type, payload}；ping→pong 心跳、ack 回执、print_success 复用 OrderLifecycleService 终裁仲裁（硬规矩 6）、
///     print_fail 记录失败；服务端事件 print_task / start_print / printer_state / auth_fail 由 Push 接口下发；
///   · 每个 client_id 可有多条连接；发送串行化。
/// </summary>
public sealed class RealtimeHub
{
    private sealed class Connection
    {
        public required Guid Id { get; init; }
        public required WebSocket Socket { get; init; }
        public required string ClientId { get; init; }
        public SemaphoreSlim SendLock { get; } = new(1, 1);
    }

    private readonly ConcurrentDictionary<string, ConcurrentDictionary<Guid, Connection>> _connections = new(StringComparer.Ordinal);
    private readonly DeviceTokenService _tokens;
    private readonly DeviceRegistryService _devices;
    private readonly DeviceModeService _modes;
    private readonly OrderLifecycleService _orders;
    private readonly SqliteConnectionFactory _factory;
    private readonly ILogger<RealtimeHub> _logger;
    private static readonly JsonSerializerOptions JsonOptions = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public RealtimeHub(DeviceTokenService tokens, DeviceRegistryService devices, DeviceModeService modes, OrderLifecycleService orders, SqliteConnectionFactory factory, ILogger<RealtimeHub> logger)
    { _tokens = tokens; _devices = devices; _modes = modes; _orders = orders; _factory = factory; _logger = logger; }

    public int ConnectionCount(string clientId) => _connections.TryGetValue(clientId, out var set) ? set.Count : 0;
    public int TotalConnections => _connections.Values.Sum(s => s.Count);
    public string? FirstConnectedClient()
    {
        foreach (var kv in _connections)
            if (!kv.Value.IsEmpty) return kv.Key;
        return null;
    }

    private static async Task WriteJsonAsync(HttpContext context, int status, JsonObject body)
    {
        context.Response.StatusCode = status;
        context.Response.ContentType = "application/json; charset=utf-8";
        await context.Response.WriteAsync(body.ToJsonString(JsonOptions), context.RequestAborted).ConfigureAwait(false);
    }

    public async Task HandleAsync(HttpContext context)
    {
        if (!context.WebSockets.IsWebSocketRequest)
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["success"] = false, ["message"] = "需要 WebSocket 连接" }).ConfigureAwait(false);
            return;
        }
        var token = context.Request.Headers["X-Printer-Token"].ToString();
        var clientHeader = context.Request.Headers["X-Client-Id"].ToString().Trim();
        if (string.IsNullOrWhiteSpace(token) || clientHeader.Length == 0)
        {
            await WriteJsonAsync(context, 403, new JsonObject { ["success"] = false, ["code"] = "TOKEN_INVALID", ["message"] = "token 无效" }).ConfigureAwait(false);
            return;
        }
        var principal = await _tokens.AuthenticateAsync(token, clientHeader, context.RequestAborted).ConfigureAwait(false);
        if (principal is null || principal.Legacy || principal.ClientId.Length == 0)
        {
            await WriteJsonAsync(context, 403, new JsonObject { ["success"] = false, ["code"] = "TOKEN_INVALID", ["message"] = "token 无效" }).ConfigureAwait(false);
            return;
        }
        WebSocket socket;
        try { socket = await context.WebSockets.AcceptWebSocketAsync().ConfigureAwait(false); }
        catch (WebSocketException) { return; }
        var id = Guid.NewGuid();
        var connection = new Connection { Id = id, Socket = socket, ClientId = principal.ClientId };
        _connections.GetOrAdd(principal.ClientId, _ => new ConcurrentDictionary<Guid, Connection>())[id] = connection;
        try { await _devices.TouchDeviceAsync(principal.ClientId, null, null, context.RequestAborted).ConfigureAwait(false); } catch (Microsoft.Data.Sqlite.SqliteException) { }
        _logger.LogInformation("realtime connected client_id={ClientId} connections={Count}", principal.ClientId, ConnectionCount(principal.ClientId));
        var connectedFrame = new JsonObject { ["type"] = "connected", ["payload"] = new JsonObject { ["client_id"] = principal.ClientId, ["server_ts"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds() } };
        await SendFrameAsync(connection, connectedFrame, context.RequestAborted).ConfigureAwait(false);
        try
        {
            var buffer = new byte[16 * 1024];
            while (socket.State == WebSocketState.Open && !context.RequestAborted.IsCancellationRequested)
            {
                using var ms = new MemoryStream();
                WebSocketReceiveResult result;
                do
                {
                    result = await socket.ReceiveAsync(buffer, context.RequestAborted).ConfigureAwait(false);
                    if (result.MessageType == WebSocketMessageType.Close) return;
                    if (ms.Length + result.Count > 256 * 1024) { await socket.CloseAsync(WebSocketCloseStatus.MessageTooBig, "message too big", CancellationToken.None).ConfigureAwait(false); return; }
                    ms.Write(buffer, 0, result.Count);
                } while (!result.EndOfMessage);
                if (result.MessageType == WebSocketMessageType.Binary) continue;
                JsonObject? frame;
                try { frame = JsonNode.Parse(Encoding.UTF8.GetString(ms.ToArray())) as JsonObject; }
                catch (JsonException) { await SendFrameAsync(connection, new JsonObject { ["type"] = "error", ["code"] = "BAD_MESSAGE", ["message"] = "消息不是合法 JSON" }, context.RequestAborted).ConfigureAwait(false); continue; }
                if (frame is null) { await SendFrameAsync(connection, new JsonObject { ["type"] = "error", ["code"] = "BAD_MESSAGE", ["message"] = "消息必须是 JSON 对象" }, context.RequestAborted).ConfigureAwait(false); continue; }
                await DispatchAsync(connection, frame, context.RequestAborted).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        catch (WebSocketException) { }
        catch (IOException) { }
        finally
        {
            if (_connections.TryGetValue(principal.ClientId, out var set)) { set.TryRemove(id, out _); if (set.IsEmpty) _connections.TryRemove(principal.ClientId, out _); }
            // SemaphoreSlim 不在此处 Dispose：并发发送方可能刚拿到 Connection 引用等待 SendLock，
            // 提前 Dispose 会让发送/重连路径抛 ObjectDisposedException；对象随连接引用释放由 GC 回收。
            try { if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived) await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "closed", CancellationToken.None).ConfigureAwait(false); } catch (Exception exception) when (exception is WebSocketException or IOException or ObjectDisposedException or OperationCanceledException) { }
            socket.Dispose();
            _logger.LogInformation("realtime disconnected client_id={ClientId} connections={Count}", principal.ClientId, ConnectionCount(principal.ClientId));
        }
    }

    private async Task DispatchAsync(Connection connection, JsonObject root, CancellationToken ct)
    {
        var type = (root["type"]?.ToString() ?? root["event"]?.ToString() ?? "").Trim();
        var data = root["payload"] as JsonObject ?? root["data"] as JsonObject ?? root;
        try
        {
            switch (type)
            {
                case "ping":
                {
                    var pong = new JsonObject { ["type"] = "pong", ["ts"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds() };
                    if (data["ts"] is not null) pong["echo"] = data["ts"]!.DeepClone();
                    await SendFrameAsync(connection, pong, ct).ConfigureAwait(false);
                    break;
                }
                case "ack":
                    await _devices.TouchDeviceAsync(connection.ClientId, null, null, ct).ConfigureAwait(false);
                    break;
                case "print_success":
                {
                    var taskId = ReadLong(data, "task_id", "order_file_id", "id");
                    if (taskId is null or <= 0)
                    {
                        await SendFrameAsync(connection, Ack("print_success", null, false, "error", "缺少 task_id", ct), ct).ConfigureAwait(false);
                        break;
                    }
                    // 不丢设备实际上报的 copies/duplex/page_range/page_count/owner_name/is_admin_print/coverage：
                    // 完整 payload 交给订单生命周期落库（重算价格快照、覆盖率；绝不改写 source，终裁覆盖不变）。
                    var (result, orderId, previous) = await _orders.ApplyDevicePrintSuccessAsync((int)taskId.Value, connection.ClientId, data, ct: ct).ConfigureAwait(false);
                    var ok = result.Status == 200 && result.Body["success"]?.GetValue<bool>() == true;
                    var status = result.Body["status"]?.ToString() ?? (ok ? "sent" : "error");
                    var message = result.Body["message"]?.ToString() ?? "";
                    var ack = new JsonObject { ["type"] = "ack", ["event"] = "print_success", ["task_id"] = taskId.Value, ["order_id"] = orderId, ["ok"] = ok, ["status"] = status, ["previous_status"] = previous, ["message"] = message, ["ts"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds() };
                    await SendFrameAsync(connection, ack, ct).ConfigureAwait(false);
                    await _devices.TouchDeviceAsync(connection.ClientId, null, null, ct).ConfigureAwait(false);
                    break;
                }
                case "print_fail":
                {
                    var taskId = ReadLong(data, "task_id", "order_file_id", "id");
                    var reason = (data["reason"]?.ToString() ?? data["message"]?.ToString() ?? "print_fail").Trim();
                    if (reason.Length > 200) reason = reason[..200];
                    var ok = false; string message = "任务不归属本设备或状态不可失败"; long orderId = 0;
                    if (taskId is > 0)
                    {
                        await using var conn = await _factory.OpenAsync(cancellationToken: ct).ConfigureAwait(false);
                        await using var tx = conn.BeginTransaction(deferred: false);
                        await using (var find = conn.CreateCommand())
                        {
                            find.Transaction = tx;
                            find.CommandText = "SELECT order_id, COALESCE(operator_client,''), COALESCE(status,'') FROM order_files WHERE id=$id";
                            find.Parameters.AddWithValue("$id", taskId.Value);
                            await using var r = await find.ExecuteReaderAsync(ct).ConfigureAwait(false);
                            if (await r.ReadAsync(ct).ConfigureAwait(false))
                            {
                                orderId = r.GetInt64(0); var op = r.IsDBNull(1) ? "" : r.GetString(1); var status = r.IsDBNull(2) ? "" : r.GetString(2);
                                if (op == connection.ClientId && status is "printing" or "accepted" or "queued" or "waiting" or "downloading")
                                {
                                    await r.DisposeAsync().ConfigureAwait(false);
                                    await using var upd = conn.CreateCommand();
                                    upd.Transaction = tx;
                                    upd.CommandText = "UPDATE order_files SET status='failed', reject_reason=$reason, locked_at='' WHERE id=$id";
                                    upd.Parameters.AddWithValue("$reason", reason); upd.Parameters.AddWithValue("$id", taskId.Value);
                                    await upd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                                    await using var cl = conn.CreateCommand();
                                    cl.Transaction = tx; cl.CommandText = "DELETE FROM order_claims WHERE order_file_id=$id"; cl.Parameters.AddWithValue("$id", taskId.Value);
                                    await cl.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                                    var statuses = new List<string>();
                                    await using (var q = conn.CreateCommand())
                                    {
                                        q.Transaction = tx; q.CommandText = "SELECT status FROM order_files WHERE order_id=$o"; q.Parameters.AddWithValue("$o", orderId);
                                        await using var rr = await q.ExecuteReaderAsync(ct).ConfigureAwait(false);
                                        while (await rr.ReadAsync(ct).ConfigureAwait(false)) statuses.Add(rr.GetString(0));
                                    }
                                    var aggregated = OrderStatusRules.Aggregate(statuses) ?? "failed";
                                    await using (var uo = conn.CreateCommand())
                                    {
                                        uo.Transaction = tx; uo.CommandText = "UPDATE orders SET status=$s WHERE id=$o"; uo.Parameters.AddWithValue("$s", aggregated); uo.Parameters.AddWithValue("$o", orderId);
                                        await uo.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                                    }
                                    await tx.CommitAsync(ct).ConfigureAwait(false);
                                    ok = true; message = "失败回报已记录";
                                }
                            }
                        }
                        if (!ok) await tx.RollbackAsync(ct).ConfigureAwait(false);
                    }
                    await SendFrameAsync(connection, new JsonObject { ["type"] = "ack", ["event"] = "print_fail", ["task_id"] = taskId ?? 0, ["order_id"] = orderId, ["ok"] = ok, ["status"] = ok ? "failed" : "error", ["message"] = message, ["ts"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds() }, ct).ConfigureAwait(false);
                    break;
                }
                case "auth_ok":
                case "hello":
                    await _devices.TouchDeviceAsync(connection.ClientId, null, null, ct).ConfigureAwait(false);
                    break;
                case "device_mode_state":
                {
                    var result = await _modes.UpdateModeAsync(connection.ClientId, data, ct).ConfigureAwait(false);
                    if (result.Status == 200 && result.Body["success"]?.GetValue<bool>() == true)
                    {
                        var payload = new JsonObject { ["client_id"] = connection.ClientId };
                        foreach (var kv in result.Body)
                            if (kv.Key is not ("success" or "client_id")) payload[kv.Key] = kv.Value?.DeepClone();
                        await BroadcastAsync("device_mode_state", payload, ct).ConfigureAwait(false);
                    }
                    break;
                }
                case "pause_deferred":
                {
                    var result = await _modes.RequeuePausedAsync(connection.ClientId, data["task_ids"], data["task_id"], ct).ConfigureAwait(false);
                    if (result.Status == 200 && result.Body["success"]?.GetValue<bool>() == true)
                    {
                        var requeued = ReadInt(result.Body["requeued"]) ?? 0;
                        if (requeued > 0)
                        {
                            var reason = ReadText(data["reason"]).Trim();
                            if (reason.Length == 0) reason = "pause_deferred";
                            var payload = new JsonObject
                            {
                                ["client_id"] = connection.ClientId,
                                ["task_ids"] = DeviceModeService.NormalizeTaskIds(data["task_ids"], data["task_id"]),
                                ["requeued"] = requeued,
                                ["reason"] = reason,
                            };
                            await BroadcastAsync("pause_deferred", payload, ct).ConfigureAwait(false);
                        }
                    }
                    break;
                }
                case "page_count_result":
                {
                    var fileId = ReadText(data["file_id"]).Trim();
                    if (fileId.Length == 0)
                    {
                        var taskId = ReadLong(data, "task_id", "order_file_id", "id");
                        if (taskId is > 0)
                        {
                            await using var conn = await _factory.OpenAsync(readOnly: true, cancellationToken: ct).ConfigureAwait(false);
                            await using var q = conn.CreateCommand();
                            q.CommandText = "SELECT COALESCE(file_id,'') FROM order_files WHERE id=$id LIMIT 1";
                            q.Parameters.AddWithValue("$id", taskId.Value);
                            fileId = (await q.ExecuteScalarAsync(ct).ConfigureAwait(false) as string ?? "").Trim();
                        }
                    }
                    var pageCount = ReadInt(data["page_count"]);
                    var success = true;
                    if (data.TryGetPropertyValue("success", out var successNode) && successNode is not null)
                    {
                        if (successNode is JsonValue sv && sv.TryGetValue<bool>(out var boolValue)) success = boolValue;
                        else
                        {
                            var rawSuccess = ReadText(successNode).Trim().ToLowerInvariant();
                            if (rawSuccess is "false" or "0" or "no" or "off") success = false;
                        }
                    }
                    if (!success || fileId.Length == 0 || pageCount is null or < 1 or > 1_000_000)
                    {
                        _logger.LogWarning("realtime page_count_result ignored client_id={ClientId} file_id={FileId} page_count={PageCount}",
                            connection.ClientId, fileId, pageCount);
                        break;
                    }
                    try
                    {
                        var result = await _orders.ApplyPageCountResultAsync(fileId, pageCount.Value, ct).ConfigureAwait(false);
                        if (result.Status == 200 && result.Body["success"]?.GetValue<bool>() == true)
                        {
                            await BroadcastAsync("page_count_result", new JsonObject { ["file_id"] = fileId, ["page_count"] = pageCount.Value }, ct).ConfigureAwait(false);
                        }
                        else
                        {
                            _logger.LogWarning("realtime page_count_result rejected client_id={ClientId} file_id={FileId} status={Status}",
                                connection.ClientId, fileId, result.Status);
                        }
                    }
                    catch (Microsoft.Data.Sqlite.SqliteException exception)
                    {
                        _logger.LogWarning("realtime page_count_result failed client_id={ClientId} type={Type}", connection.ClientId, exception.GetType().Name);
                    }
                    break;
                }
                default:
                    await SendFrameAsync(connection, new JsonObject { ["type"] = "error", ["code"] = "UNKNOWN_EVENT", ["message"] = "未知事件类型", ["event"] = type }, ct).ConfigureAwait(false);
                    break;
            }
        }
        catch (Exception exception) when (exception is Microsoft.Data.Sqlite.SqliteException or InvalidOperationException or FormatException)
        {
            _logger.LogWarning("realtime dispatch error type={Type} client_id={ClientId}", exception.GetType().Name, connection.ClientId);
            await SendFrameAsync(connection, new JsonObject { ["type"] = "error", ["code"] = "INTERNAL", ["message"] = "处理失败" }, CancellationToken.None).ConfigureAwait(false);
        }
    }

    private static JsonObject Ack(string eventName, long? taskId, bool ok, string status, string message, CancellationToken ct) => new()
    {
        ["type"] = "ack", ["event"] = eventName, ["ok"] = ok, ["status"] = status, ["message"] = message,
        ["task_id"] = taskId ?? 0, ["ts"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
    };

    private static long? ReadLong(JsonObject data, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (!data.TryGetPropertyValue(key, out var node) || node is null) continue;
            var raw = node is JsonValue v && v.TryGetValue<string>(out var s) ? s : node.ToJsonString();
            if (long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)) return value;
        }
        return null;
    }

    private static string ReadText(JsonNode? node)
    {
        if (node is null) return "";
        if (node is JsonValue value && value.TryGetValue<string>(out var text)) return text;
        return (node.ToJsonString() ?? "").Trim('"');
    }

    private static int? ReadInt(JsonNode? node)
    {
        if (node is null) return null;
        if (node is JsonValue value)
        {
            if (value.TryGetValue<int>(out var intValue)) return intValue;
            if (value.TryGetValue<long>(out var longValue) && longValue is >= int.MinValue and <= int.MaxValue) return (int)longValue;
            if (value.TryGetValue<double>(out var doubleValue) && Math.Floor(doubleValue) == doubleValue
                && doubleValue >= int.MinValue && doubleValue <= int.MaxValue) return (int)doubleValue;
            if (value.TryGetValue<string>(out var text) && int.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)) return parsed;
        }
        return int.TryParse(ReadText(node).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var fallback) ? fallback : null;
    }

    private static async Task SendFrameAsync(Connection connection, JsonObject frame, CancellationToken ct)
    {
        var bytes = Encoding.UTF8.GetBytes(frame.ToJsonString(JsonOptions));
        await connection.SendLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (connection.Socket.State == WebSocketState.Open)
                await connection.Socket.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, ct).ConfigureAwait(false);
        }
        finally { connection.SendLock.Release(); }
    }

    /// <summary>向指定设备的所有连接推送事件；返回成功发出的连接数。</summary>
    public async Task<int> SendEventAsync(string clientId, string eventName, JsonNode? payload = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(clientId) || !_connections.TryGetValue(clientId, out var set)) return 0;
        var frame = new JsonObject { ["type"] = eventName };
        if (payload is not null) frame["payload"] = payload.DeepClone();
        var sent = 0;
        foreach (var connection in set.Values)
        {
            try { await SendFrameAsync(connection, frame, ct).ConfigureAwait(false); sent++; }
            catch (Exception exception) when (exception is WebSocketException or IOException or ObjectDisposedException or OperationCanceledException) { }
        }
        return sent;
    }

    public async Task<int> BroadcastAsync(string eventName, JsonNode? payload = null, CancellationToken ct = default)
    {
        var sent = 0;
        foreach (var client in _connections.Keys) sent += await SendEventAsync(client, eventName, payload, ct).ConfigureAwait(false);
        return sent;
    }

    /// <summary>建单成功后向目标设备（或全部在线设备）推送 print_task；返回送达连接数。</summary>
    public async Task<int> PushOrderCreatedAsync(ServiceResult result, JsonObject? request, CancellationToken ct = default)
    {
        if (result.Status != 200 || result.Body["success"]?.GetValue<bool>() != true) return 0;
        var target = (request?["target_client_id"]?.ToString() ?? result.Body["target_client_id"]?.ToString() ?? "").Trim();
        var orderId = result.Body["order_id"] ?? result.Body["id"];
        if (orderId is null) return 0;
        var payload = new JsonObject
        {
            ["order_id"] = orderId.DeepClone(), ["order_number"] = result.Body["order_number"]?.DeepClone() ?? "",
            ["target_client_id"] = target, ["schedule_mode"] = request?["schedule_mode"]?.ToString() ?? "now",
            ["server_ts"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
        };
        if (result.Body["status"] is not null) payload["status"] = result.Body["status"]!.DeepClone();
        if (target.Length > 0) return await SendEventAsync(target, "print_task", payload, ct).ConfigureAwait(false);
        return await BroadcastAsync("print_task", payload, ct).ConfigureAwait(false);
    }

    public Task<int> PushPrinterStateAsync(JsonObject state, CancellationToken ct = default) => BroadcastAsync("printer_state", state, ct);
}
