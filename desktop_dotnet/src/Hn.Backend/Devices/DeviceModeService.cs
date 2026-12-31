using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Hn.Backend.Data;
using Hn.Backend.Orders;
using Hn.Backend.Users;
using Microsoft.Data.Sqlite;

namespace Hn.Backend.Devices;

/// <summary>
/// 设备接单/转换模式（printer_bp.py /api/printer/mode + /api/printer/pause_deferred）：
/// 状态存 app_flags[key='printer_mode:&lt;client_id&gt;'] 的 JSON，避免额外表结构依赖；
/// 读复用默认值（可接单、转换开启），写在一个 IMMEDIATE 事务里合并保存。
/// </summary>
public sealed class DeviceModeService
{
    private const string FlagPrefix = "printer_mode:";
    private static readonly TimeSpan Beijing = TimeSpan.FromHours(8);
    private readonly SqliteConnectionFactory _factory;
    private readonly TimeProvider _clock;

    public DeviceModeService(SqliteConnectionFactory factory, TimeProvider? clock = null)
    {
        _factory = factory;
        _clock = clock ?? TimeProvider.System;
    }

    private DateTimeOffset Now => _clock.GetUtcNow().ToOffset(Beijing);
    private string NowText() => Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
    private static string FlagKey(string clientId) => FlagPrefix + clientId;
    private static ServiceResult Fail(int status, string message) => new(status, new JsonObject { ["success"] = false, ["message"] = message });
    private static ServiceResult Ok(JsonObject body) => new(200, body);

    private static string NodeText(JsonNode? node)
    {
        if (node is null) return "";
        if (node is JsonValue value && value.TryGetValue<string>(out var text)) return text;
        return (node.ToJsonString() ?? "").Trim('"');
    }

    /// <summary>与 Python _parse_mode_flag 对齐：bool/数字/true/false/yes/no/on/off，未知值回退 true。</summary>
    private static bool ParseModeFlag(JsonNode? node)
    {
        if (node is null) return true;
        if (node is JsonValue value)
        {
            if (value.TryGetValue<bool>(out var flag)) return flag;
            if (value.TryGetValue<long>(out var longValue)) return longValue != 0;
            if (value.TryGetValue<int>(out var intValue)) return intValue != 0;
            if (value.TryGetValue<double>(out var doubleValue)) return doubleValue != 0;
            if (value.TryGetValue<decimal>(out var decimalValue)) return decimalValue != 0;
            if (value.TryGetValue<string>(out var text))
            {
                return text.Trim().ToLowerInvariant() switch
                {
                    "0" or "false" or "no" or "off" => false,
                    "1" or "true" or "yes" or "on" => true,
                    _ => true,
                };
            }
        }
        var raw = NodeText(node).Trim().ToLowerInvariant();
        return raw switch
        {
            "0" or "false" or "no" or "off" => false,
            "1" or "true" or "yes" or "on" => true,
            _ => true,
        };
    }

    private static JsonObject DefaultMode() => new()
    {
        ["accept_orders"] = true,
        ["convert_worker"] = true,
        ["pause_source"] = "",
        ["pause_reason"] = "",
        ["pause_until"] = "",
        ["updated_at"] = "",
    };

    private static JsonObject NormalizeMode(JsonObject? stored)
    {
        var mode = DefaultMode();
        if (stored is null) return mode;
        if (stored.ContainsKey("accept_orders")) mode["accept_orders"] = ParseModeFlag(stored["accept_orders"]);
        if (stored.ContainsKey("convert_worker")) mode["convert_worker"] = ParseModeFlag(stored["convert_worker"]);
        if (stored.ContainsKey("pause_source")) mode["pause_source"] = NodeText(stored["pause_source"]).Trim();
        if (stored.ContainsKey("pause_reason")) mode["pause_reason"] = NodeText(stored["pause_reason"]).Trim();
        if (stored.ContainsKey("pause_until")) mode["pause_until"] = NodeText(stored["pause_until"]).Trim();
        if (stored.ContainsKey("updated_at")) mode["updated_at"] = NodeText(stored["updated_at"]);
        return mode;
    }

    private static JsonObject? ParseStored(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        try { return JsonNode.Parse(raw) as JsonObject; }
        catch (JsonException) { return null; }
    }

    private static async Task<JsonObject> ReadModeAsync(SqliteConnection conn, SqliteTransaction? tx, string clientId, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT value FROM app_flags WHERE key=$k";
        cmd.Parameters.AddWithValue("$k", FlagKey(clientId));
        var raw = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) as string;
        return NormalizeMode(ParseStored(raw));
    }

    public async Task<JsonObject> GetModeAsync(string clientId, CancellationToken ct = default)
    {
        var cid = (clientId ?? "").Trim();
        if (cid.Length == 0) return DefaultMode();
        await using var conn = await _factory.OpenAsync(readOnly: true, cancellationToken: ct).ConfigureAwait(false);
        return await ReadModeAsync(conn, null, cid, ct).ConfigureAwait(false);
    }

    private static JsonObject BuildPublicFields(JsonObject mode)
    {
        var accept = ParseModeFlag(mode["accept_orders"]);
        var convert = ParseModeFlag(mode["convert_worker"]);
        var paused = !accept;
        return new JsonObject
        {
            ["accept_orders"] = accept,
            ["order_paused"] = paused,
            ["pause_source"] = NodeText(mode["pause_source"]),
            ["pause_reason"] = NodeText(mode["pause_reason"]),
            ["pause_until"] = NodeText(mode["pause_until"]),
            ["convert_worker"] = convert,
            ["convert_only"] = paused && convert,
        };
    }

    public async Task<JsonObject> PublicModeFieldsAsync(string clientId, CancellationToken ct = default)
    {
        var mode = await GetModeAsync(clientId, ct).ConfigureAwait(false);
        return BuildPublicFields(mode);
    }

    private static Dictionary<string, JsonNode?> ExtractFields(JsonObject data)
    {
        var fields = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
        if (data.ContainsKey("accept_orders")) fields["accept_orders"] = ParseModeFlag(data["accept_orders"]);
        if (data.ContainsKey("convert_worker")) fields["convert_worker"] = ParseModeFlag(data["convert_worker"]);
        foreach (var (key, limit) in new[] { ("pause_source", 32), ("pause_reason", 160), ("pause_until", 32) })
        {
            if (!data.ContainsKey(key)) continue;
            var text = NodeText(data[key]).Trim();
            if (text.Length > limit) text = text[..limit];
            fields[key] = text;
        }
        return fields;
    }

    public async Task<ServiceResult> UpdateModeAsync(string clientId, JsonObject data, CancellationToken ct = default)
    {
        var cid = (clientId ?? "").Trim();
        if (cid.Length == 0) return Fail(400, "client_id 无效");
        var fields = ExtractFields(data);
        if (fields.Count == 0) return Fail(400, "缺少模式字段");
        await using var conn = await _factory.OpenAsync(cancellationToken: ct).ConfigureAwait(false);
        await using var tx = conn.BeginTransaction(deferred: false);
        var mode = await ReadModeAsync(conn, tx, cid, ct).ConfigureAwait(false);
        foreach (var kv in fields) mode[kv.Key] = kv.Value is JsonValue ? kv.Value!.DeepClone() : kv.Value?.DeepClone();
        mode["updated_at"] = NowText();
        await using (var upsert = conn.CreateCommand())
        {
            upsert.Transaction = tx;
            upsert.CommandText = """
                INSERT INTO app_flags(key, value, updated_at) VALUES($k,$v,$t)
                ON CONFLICT(key) DO UPDATE SET value=excluded.value, updated_at=excluded.updated_at
                """;
            upsert.Parameters.AddWithValue("$k", FlagKey(cid));
            upsert.Parameters.AddWithValue("$v", mode.ToJsonString());
            upsert.Parameters.AddWithValue("$t", NowText());
            await upsert.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        await tx.CommitAsync(ct).ConfigureAwait(false);
        var body = new JsonObject { ["success"] = true, ["client_id"] = cid };
        foreach (var kv in BuildPublicFields(mode)) body[kv.Key] = kv.Value?.DeepClone();
        return Ok(body);
    }

    private static long? TryPositiveLong(JsonNode? node)
    {
        if (node is null) return null;
        if (node is JsonValue value)
        {
            if (value.TryGetValue<long>(out var longValue)) return longValue > 0 ? longValue : null;
            if (value.TryGetValue<int>(out var intValue)) return intValue > 0 ? intValue : null;
            if (value.TryGetValue<double>(out var doubleValue) && doubleValue > 0 && Math.Floor(doubleValue) == doubleValue && doubleValue <= long.MaxValue)
                return (long)doubleValue;
            if (value.TryGetValue<string>(out var text))
            {
                if (long.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed > 0) return parsed;
                return null;
            }
            if (value.TryGetValue<bool>(out _)) return null;
        }
        var raw = NodeText(node).Trim();
        return long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedRaw) && parsedRaw > 0 ? parsedRaw : null;
    }

    /// <summary>task_ids 数组和/或 task_id 单值 → 去重正整数（最多 200 个）。</summary>
    public static JsonArray NormalizeTaskIds(JsonNode? taskIdsNode, JsonNode? singleTaskIdNode = null)
    {
        var ids = new List<long>();
        var seen = new HashSet<long>();
        void Add(JsonNode? node)
        {
            var parsed = TryPositiveLong(node);
            if (parsed is null || ids.Count >= 200 || !seen.Add(parsed.Value)) return;
            ids.Add(parsed.Value);
        }
        if (taskIdsNode is JsonArray array)
            foreach (var node in array) Add(node);
        if (singleTaskIdNode is not null) Add(singleTaskIdNode);
        return new JsonArray(ids.Select(id => (JsonNode?)JsonValue.Create(id)).ToArray());
    }

    /// <summary>
    /// 设备暂停接单/转转换时，把在途 printing/downloading 任务退回队列（预约非 now 的 downloading → scheduled），
    /// 清 operator_client/locked_at、删 order_claims，并刷新受影响父订单聚合状态。
    /// </summary>
    public async Task<ServiceResult> RequeuePausedAsync(string clientId, JsonNode? taskIdsNode, JsonNode? singleTaskIdNode = null, CancellationToken ct = default)
    {
        var cid = (clientId ?? "").Trim();
        var idNodes = NormalizeTaskIds(taskIdsNode, singleTaskIdNode);
        if (cid.Length == 0 || idNodes.Count == 0)
            return Ok(new JsonObject { ["success"] = true, ["requeued"] = 0 });
        var ids = idNodes.Select(n => n!.GetValue<long>()).ToList();
        var requeued = 0;
        var affectedOrders = new HashSet<long>();
        await using var conn = await _factory.OpenAsync(cancellationToken: ct).ConfigureAwait(false);
        await using var tx = conn.BeginTransaction(deferred: false);
        foreach (var taskId in ids)
        {
            long orderId = 0;
            var oldStatus = "";
            var scheduleMode = "now";
            await using (var q = conn.CreateCommand())
            {
                q.Transaction = tx;
                q.CommandText = """
                    SELECT of.order_id, COALESCE(of.status,''), COALESCE(o.schedule_mode,'now')
                    FROM order_files of LEFT JOIN orders o ON o.id=of.order_id
                    WHERE of.id=$id AND COALESCE(of.operator_client,'')=$c
                    """;
                q.Parameters.AddWithValue("$id", taskId);
                q.Parameters.AddWithValue("$c", cid);
                await using var r = await q.ExecuteReaderAsync(ct).ConfigureAwait(false);
                if (await r.ReadAsync(ct).ConfigureAwait(false))
                {
                    orderId = r.IsDBNull(0) ? 0 : r.GetInt64(0);
                    oldStatus = r.IsDBNull(1) ? "" : r.GetString(1);
                    scheduleMode = r.IsDBNull(2) || string.IsNullOrWhiteSpace(r.GetString(2)) ? "now" : r.GetString(2);
                }
            }
            if (orderId == 0 || oldStatus is not ("printing" or "downloading")) continue;
            var newStatus = oldStatus == "downloading" && scheduleMode != "now" ? "scheduled" : "queued";
            var changed = 0;
            await using (var upd = conn.CreateCommand())
            {
                upd.Transaction = tx;
                upd.CommandText = """
                    UPDATE order_files SET status=$st, operator_client='', locked_at=''
                    WHERE id=$id AND operator_client=$c AND status IN ('printing','downloading')
                    """;
                upd.Parameters.AddWithValue("$st", newStatus);
                upd.Parameters.AddWithValue("$id", taskId);
                upd.Parameters.AddWithValue("$c", cid);
                changed = await upd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
            if (changed == 0) continue;
            requeued++;
            affectedOrders.Add(orderId);
            await using (var del = conn.CreateCommand())
            {
                del.Transaction = tx;
                del.CommandText = "DELETE FROM order_claims WHERE order_file_id=$id";
                del.Parameters.AddWithValue("$id", taskId);
                await del.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
        }
        foreach (var orderId in affectedOrders)
        {
            var statuses = new List<string>();
            await using (var q = conn.CreateCommand())
            {
                q.Transaction = tx;
                q.CommandText = "SELECT status FROM order_files WHERE order_id=$o";
                q.Parameters.AddWithValue("$o", orderId);
                await using var r = await q.ExecuteReaderAsync(ct).ConfigureAwait(false);
                while (await r.ReadAsync(ct).ConfigureAwait(false))
                    if (!r.IsDBNull(0)) statuses.Add(r.GetString(0));
            }
            var aggregated = OrderStatusRules.Aggregate(statuses);
            if (aggregated is null) continue;
            await using var updOrder = conn.CreateCommand();
            updOrder.Transaction = tx;
            updOrder.CommandText = "UPDATE orders SET status=$s WHERE id=$o";
            updOrder.Parameters.AddWithValue("$s", aggregated);
            updOrder.Parameters.AddWithValue("$o", orderId);
            await updOrder.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return Ok(new JsonObject { ["success"] = true, ["requeued"] = requeued });
    }
}
