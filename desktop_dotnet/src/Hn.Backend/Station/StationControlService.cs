using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Hn.Backend.Data;
using Hn.Backend.Users;
using Microsoft.Data.Sqlite;

namespace Hn.Backend.Station;

/// <summary>站控操作者（管理员 Bearer 或设备令牌）。</summary>
public sealed record StationActor(string Kind, string Name, string DeviceClientId, IReadOnlySet<string> Scopes, string OpenId = "");

/// <summary>
/// 常驻站点 D2 双端控制接口（station_api.py 的 list/claim/command/commands/command_ack）。
/// 新列 status/owner_name/capabilities_json/... 为真相，同时兼容旧列（name/location/duplex/capabilities/
/// auto_start/panel/paused/pause_mode/pause_reason/registered_at/updated_at），写入时两边同步。
/// </summary>
public sealed class StationControlService
{
    private static readonly TimeSpan Beijing = TimeSpan.FromHours(8);
    private static readonly Regex StationIdPattern = new("^[A-Za-z0-9_.:-]{1,64}$", RegexOptions.Compiled);
    private static readonly HashSet<string> DuplexUnsupported = new(StringComparer.Ordinal)
    {
        "on", "true", "1", "auto", "manual", "long-edge", "short-edge", "long_edge", "short_edge", "duplex",
    };
    private static readonly Dictionary<string, (int DefaultTtl, int MaxTtl)> CommandTtl = new(StringComparer.Ordinal)
    {
        ["start_print"] = (120, 300),
        ["flip_confirm"] = (15, 60),
        ["flip_skip"] = (60, 180),
        ["pause"] = (60, 180),
        ["resume"] = (60, 180),
    };
    private static readonly JsonSerializerOptions JsonOptions = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private const string DefaultStationCapsJson = "{\"auto_start\":true,\"duplex\":\"none\",\"panel\":false}";
    private readonly SqliteConnectionFactory _factory;
    private readonly BackendOptions _options;
    private readonly TimeProvider _clock;

    public StationControlService(SqliteConnectionFactory factory, BackendOptions options, TimeProvider? clock = null)
    {
        _factory = factory;
        _options = options;
        _clock = clock ?? TimeProvider.System;
    }

    public StationControlService(SqliteConnectionFactory factory, TimeProvider? clock = null)
        : this(factory, new BackendOptions(), clock)
    {
    }

    private DateTimeOffset Now => _clock.GetUtcNow().ToOffset(Beijing);
    private string NowText() => Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    private static ServiceResult Fail(string code, string message)
    {
        var status = code switch
        {
            "TOKEN_INVALID" => 403,
            "STATION_NOT_FOUND" => 404,
            "EXPIRED" or "CANCEL_AFTER_PAPER" => 409,
            _ => 400,
        };
        return new ServiceResult(status, new JsonObject { ["success"] = false, ["code"] = code, ["message"] = message });
    }

    private static ServiceResult Ok(JsonObject body) => new(200, body);

    private static string NodeText(JsonNode? node)
    {
        if (node is null) return "";
        if (node is JsonValue value && value.TryGetValue<string>(out var text)) return text;
        return (node.ToJsonString() ?? "").Trim('"');
    }

    private static string MapStr(Dictionary<string, object?> row, string key)
    {
        if (!row.TryGetValue(key, out var value) || value is null) return "";
        return Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";
    }

    private static long MapLong(Dictionary<string, object?> row, string key, long fallback = 0)
    {
        if (!row.TryGetValue(key, out var value) || value is null) return fallback;
        try { return Convert.ToInt64(value, CultureInfo.InvariantCulture); }
        catch (Exception exception) when (exception is FormatException or InvalidCastException or OverflowException)
        {
            return long.TryParse(Convert.ToString(value, CultureInfo.InvariantCulture), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : fallback;
        }
    }

    private static bool MapFlag(Dictionary<string, object?> row, string key)
    {
        var text = MapStr(row, key).Trim().ToLowerInvariant();
        if (text is "1" or "true" or "yes" or "on") return true;
        if (text.Length == 0) return MapLong(row, key) != 0;
        return MapLong(row, key) != 0;
    }

    private static async Task<HashSet<string>> TableColumnsAsync(SqliteConnection conn, SqliteTransaction? tx, string table, CancellationToken ct)
    {
        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = $"PRAGMA table_info({table})";
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
            if (!r.IsDBNull(1)) columns.Add(r.GetString(1));
        return columns;
    }

    private static async Task<Dictionary<string, object?>?> ReadRowAsync(SqliteConnection conn, SqliteTransaction? tx, string sql,
        Action<SqliteCommand> bind, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        bind(cmd);
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await r.ReadAsync(ct).ConfigureAwait(false)) return null;
        var map = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < r.FieldCount; i++) map[r.GetName(i)] = r.IsDBNull(i) ? null : r.GetValue(i);
        return map;
    }

    private static async Task<List<Dictionary<string, object?>>> ReadRowsAsync(SqliteConnection conn, SqliteTransaction? tx, string sql,
        Action<SqliteCommand>? bind, CancellationToken ct)
    {
        var list = new List<Dictionary<string, object?>>();
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        bind?.Invoke(cmd);
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            var map = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < r.FieldCount; i++) map[r.GetName(i)] = r.IsDBNull(i) ? null : r.GetValue(i);
            list.Add(map);
        }
        return list;
    }

    private static async Task<Dictionary<string, object?>?> LoadStationRowAsync(SqliteConnection conn, SqliteTransaction? tx, string sid, CancellationToken ct)
        => await ReadRowAsync(conn, tx, "SELECT * FROM stations WHERE id=$s", cmd => cmd.Parameters.AddWithValue("$s", sid), ct).ConfigureAwait(false);

    private static async Task EnsureStationRowAsync(SqliteConnection conn, SqliteTransaction? tx, string sid, string now, CancellationToken ct)
    {
        var columns = await TableColumnsAsync(conn, tx, "stations", ct).ConfigureAwait(false);
        var defaults = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["id"] = sid,
            ["name"] = sid,
            ["location"] = "",
            ["duplex"] = "none",
            ["capabilities"] = "{\"duplex\":\"none\"}",
            ["auto_start"] = 1,
            ["panel"] = 0,
            ["paused"] = 0,
            ["pause_mode"] = "",
            ["pause_reason"] = "",
            ["registered_at"] = now,
            ["updated_at"] = now,
            ["owner_name"] = "",
            ["status"] = "offline",
            ["schedule_json"] = "{}",
            ["max_queue"] = 20,
            ["capabilities_json"] = DefaultStationCapsJson,
            ["last_seen"] = now,
            ["created_at"] = now,
        };
        var use = defaults.Keys.Where(columns.Contains).ToList();
        if (use.Count == 0) return;
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = $"INSERT OR IGNORE INTO stations({string.Join(",", use)}) VALUES({string.Join(",", use.Select(c => "$" + c))})";
        foreach (var column in use) cmd.Parameters.AddWithValue("$" + column, defaults[column] ?? DBNull.Value);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static JsonObject ParseCapabilities(Dictionary<string, object?>? row)
    {
        var duplex = "none";
        var autoStart = true;
        var panel = false;
        if (row is not null)
        {
            var capsText = MapStr(row, "capabilities_json").Trim();
            // v7 迁移给旧行补的默认值不代表真实能力：只有旧列时回退旧列（双列兼容）。
            if (string.Equals(capsText, DefaultStationCapsJson, StringComparison.Ordinal)) capsText = "";
            var hasCapsDuplex = false;
            var hasCapsAutoStart = false;
            var hasCapsPanel = false;
            if (capsText.Length > 0)
            {
                try
                {
                    if (JsonNode.Parse(capsText) is JsonObject caps)
                    {
                        if (caps.TryGetPropertyValue("duplex", out var duplexNode) && duplexNode is not null)
                        {
                            var rawDuplex = (duplexNode.ToString() ?? "").Trim().ToLowerInvariant();
                            if (rawDuplex is "none" or "auto" or "manual")
                            {
                                duplex = rawDuplex;
                                hasCapsDuplex = true;
                            }
                        }
                        if (caps.TryGetPropertyValue("auto_start", out var asNode) && asNode is not null)
                        {
                            autoStart = ToLooseBool(asNode);
                            hasCapsAutoStart = true;
                        }
                        if (caps.TryGetPropertyValue("panel", out var panelNode) && panelNode is not null)
                        {
                            panel = ToLooseBool(panelNode);
                            hasCapsPanel = true;
                        }
                    }
                }
                catch (JsonException) { }
            }
            if (!hasCapsDuplex)
            {
                var oldDuplex = MapStr(row, "duplex").Trim().ToLowerInvariant();
                if (oldDuplex is "none" or "auto" or "manual") duplex = oldDuplex;
            }
            if (!hasCapsAutoStart) autoStart = MapFlag(row, "auto_start");
            if (!hasCapsPanel) panel = MapFlag(row, "panel");
        }
        if (duplex is not ("none" or "auto" or "manual")) duplex = "none";
        return new JsonObject { ["duplex"] = duplex, ["auto_start"] = autoStart, ["panel"] = panel };
    }

    private static bool ToLooseBool(JsonNode node)
    {
        if (node is JsonValue value)
        {
            if (value.TryGetValue<bool>(out var flag)) return flag;
            if (value.TryGetValue<long>(out var longValue)) return longValue != 0;
            if (value.TryGetValue<int>(out var intValue)) return intValue != 0;
            if (value.TryGetValue<double>(out var doubleValue)) return doubleValue != 0;
            if (value.TryGetValue<string>(out var text))
            {
                var s = text.Trim().ToLowerInvariant();
                if (s is "0" or "false" or "no" or "off" or "") return false;
                if (s is "1" or "true" or "yes" or "on") return true;
            }
        }
        var raw = NodeText(node).Trim().ToLowerInvariant();
        return raw is "1" or "true" or "yes" or "on";
    }

    private static bool IsSimplexDuplex(string? duplex)
        => !DuplexUnsupported.Contains((duplex ?? "").Trim().ToLowerInvariant());

    private static async Task ExpireStaleCommandsAsync(SqliteConnection conn, SqliteTransaction? tx, string? sid, string now, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        if (sid is null)
        {
            cmd.CommandText = "UPDATE station_commands SET status='expired' WHERE status='pending' AND expires_at <= $now";
        }
        else
        {
            cmd.CommandText = "UPDATE station_commands SET status='expired' WHERE station_id=$s AND status='pending' AND expires_at <= $now";
            cmd.Parameters.AddWithValue("$s", sid);
        }
        cmd.Parameters.AddWithValue("$now", now);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static JsonObject CommandRowToJson(Dictionary<string, object?> row)
    {
        JsonObject payload;
        try { payload = JsonNode.Parse(MapStr(row, "payload_json")) as JsonObject ?? new JsonObject(); }
        catch (JsonException) { payload = new JsonObject(); }
        return new JsonObject
        {
            ["cmd_id"] = MapStr(row, "cmd_id"),
            ["station_id"] = MapStr(row, "station_id"),
            ["command"] = MapStr(row, "command"),
            ["task_id"] = MapLong(row, "task_id"),
            ["order_id"] = MapLong(row, "order_id"),
            ["batch_id"] = MapStr(row, "batch_id"),
            ["payload"] = payload,
            ["source"] = MapStr(row, "source"),
            ["issued_by"] = MapStr(row, "issued_by"),
            ["status"] = MapStr(row, "status"),
            ["ack_message"] = MapStr(row, "ack_message"),
            ["ttl_seconds"] = MapLong(row, "ttl_seconds", 60),
            ["created_at"] = MapStr(row, "created_at"),
            ["expires_at"] = MapStr(row, "expires_at"),
            ["acked_at"] = MapStr(row, "acked_at"),
        };
    }

    private static async Task<List<JsonObject>> ListPendingCommandsAsync(SqliteConnection conn, SqliteTransaction? tx, string sid, string now, int limit, CancellationToken ct)
    {
        var rows = await ReadRowsAsync(conn, tx,
            "SELECT * FROM station_commands WHERE station_id=$s AND status='pending' AND expires_at > $now ORDER BY created_at ASC, rowid ASC LIMIT $l",
            cmd =>
            {
                cmd.Parameters.AddWithValue("$s", sid);
                cmd.Parameters.AddWithValue("$now", now);
                cmd.Parameters.AddWithValue("$l", limit);
            }, ct).ConfigureAwait(false);
        return rows.Select(CommandRowToJson).ToList();
    }

    private static bool IsOnline(string lastSeen, DateTimeOffset now, int timeoutSeconds)
    {
        var text = (lastSeen ?? "").Trim();
        if (text.Length == 0) return false;
        var cutoff = now.AddSeconds(-Math.Max(1, timeoutSeconds));
        if (DateTime.TryParseExact(text, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var local))
        {
            var at = new DateTimeOffset(DateTime.SpecifyKind(local, DateTimeKind.Unspecified), Beijing);
            return at >= cutoff;
        }
        if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed))
            return parsed >= cutoff;
        return false;
    }

    private static string DeriveStatus(Dictionary<string, object?>? stationRow)
    {
        if (stationRow is null) return "offline";
        var status = MapStr(stationRow, "status").Trim().ToLowerInvariant();
        var legacyPaused = MapFlag(stationRow, "paused");
        if (status.Length == 0) status = legacyPaused ? "paused" : "offline";
        if (legacyPaused && status is not ("paused" or "fault")) status = "paused";
        return status;
    }

    private sealed record StationView(string Sled, string StationId, string Name, string OwnerName, string Location, string Status,
        JsonObject Capabilities, bool AutoStart, int MaxQueue, string PauseReason, string LastSeen, string CreatedAt, string UpdatedAt);

    private static StationView BuildView(Dictionary<string, object?>? row, Dictionary<string, object?>? device, string sid)
    {
        var caps = ParseCapabilities(row);
        var status = DeriveStatus(row);
        var name = row is null ? "" : MapStr(row, "name");
        if (name.Length == 0 && device is not null) name = MapStr(device, "device_name");
        if (name.Length == 0) name = sid;
        var owner = row is null ? "" : MapStr(row, "owner_name");
        if (owner.Length == 0 && device is not null) owner = MapStr(device, "owner_name");
        var location = row is null ? "" : MapStr(row, "location");
        var rawMaxQueue = row is null ? 20 : MapLong(row, "max_queue", 20);
        var maxQueue = rawMaxQueue > 0 && rawMaxQueue <= int.MaxValue ? (int)rawMaxQueue : 20;
        var pauseReason = row is null ? "" : MapStr(row, "pause_reason");
        var lastSeen = row is null ? "" : MapStr(row, "last_seen");
        if (lastSeen.Length == 0 && device is not null) lastSeen = MapStr(device, "last_seen");
        var createdAt = row is null ? "" : MapStr(row, "created_at");
        var updatedAt = row is null ? "" : MapStr(row, "updated_at");
        var autoStart = caps["auto_start"]?.GetValue<bool>() ?? false;
        return new StationView("", sid, name, owner, location, status, caps, autoStart, maxQueue, pauseReason, lastSeen, createdAt, updatedAt);
    }

    private static int DuplexOrder(string? duplex)
    {
        // 保持与 Python is_simplex_duplex 相同语义（不在不支持集合里即单面）。
        return IsSimplexDuplex(duplex) ? 0 : 1;
    }

    private async Task<(List<JsonObject> Preview, int Total)> QueueForStationAsync(SqliteConnection conn, string sid, JsonObject caps,
        int maxQueue, bool blocked, bool claiming, CancellationToken ct)
    {
        if (blocked || !claiming) return (new List<JsonObject>(), 0);
        var onlySimplex = (caps["duplex"]?.ToString() ?? "none") == "none";
        var rows = await ReadRowsAsync(conn, null, """
            SELECT of.id AS task_id, of.order_id, COALESCE(of.file_id,'') AS file_id, COALESCE(of.file_name,'') AS file_name,
                   COALESCE(of.copies,1) AS copies, COALESCE(of.page_range,'') AS page_range, COALESCE(of.duplex,'') AS duplex,
                   COALESCE(of.stage,'') AS stage, COALESCE(of.status,'') AS status, COALESCE(of.created_at,'') AS created_at,
                   COALESCE(o.order_number,'') AS order_number, COALESCE(o.auto_print,1) AS auto_print
            FROM order_files of JOIN orders o ON of.order_id=o.id
            WHERE of.status='queued' AND (COALESCE(o.target_client,'')='' OR COALESCE(o.target_client,'')=$s)
            ORDER BY of.created_at ASC, of.id ASC LIMIT 500
            """, cmd => cmd.Parameters.AddWithValue("$s", sid), ct).ConfigureAwait(false);
        var total = 0;
        var items = new List<JsonObject>();
        foreach (var row in rows)
        {
            var duplex = MapStr(row, "duplex");
            if (onlySimplex && DuplexOrder(duplex) != 0) continue;
            total++;
            if (items.Count >= maxQueue) continue;
            var normalizedDuplex = duplex.Length > 0 ? duplex : "on";
            items.Add(new JsonObject
            {
                ["task_id"] = MapLong(row, "task_id"),
                ["order_id"] = MapLong(row, "order_id"),
                ["order_number"] = MapStr(row, "order_number"),
                ["file_id"] = MapStr(row, "file_id"),
                ["file_name"] = MapStr(row, "file_name"),
                ["copies"] = MapLong(row, "copies", 1),
                ["duplex"] = normalizedDuplex,
                ["simplex"] = IsSimplexDuplex(duplex),
                ["auto_print"] = MapLong(row, "auto_print", 1) != 0,
                ["page_range"] = MapStr(row, "page_range"),
                ["stage"] = MapStr(row, "stage"),
                ["status"] = MapStr(row, "status"),
                ["created_at"] = MapStr(row, "created_at"),
            });
        }
        return (items, total);
    }

    private static async Task<JsonObject?> CurrentTaskAsync(SqliteConnection conn, string sid, CancellationToken ct)
    {
        var row = await ReadRowAsync(conn, null, """
            SELECT of.id AS task_id, of.order_id, COALESCE(of.file_name,'') AS file_name, COALESCE(of.stage,'') AS stage,
                   COALESCE(of.status,'') AS status, COALESCE(of.locked_at,'') AS locked_at
            FROM order_files of WHERE of.status IN ('printing','accepted') AND COALESCE(of.operator_client,'')=$s
            ORDER BY of.locked_at DESC, of.id DESC LIMIT 1
            """, cmd => cmd.Parameters.AddWithValue("$s", sid), ct).ConfigureAwait(false);
        if (row is null) return null;
        return new JsonObject
        {
            ["task_id"] = MapLong(row, "task_id"),
            ["order_id"] = MapLong(row, "order_id"),
            ["file_name"] = MapStr(row, "file_name"),
            ["stage"] = MapStr(row, "stage"),
            ["status"] = MapStr(row, "status"),
            ["locked_at"] = MapStr(row, "locked_at"),
        };
    }

    private static async Task<JsonObject?> AwaitingFlipAsync(SqliteConnection conn, string sid, CancellationToken ct)
    {
        var orderColumns = await TableColumnsAsync(conn, null, "orders", ct).ConfigureAwait(false);
        var stationClause = orderColumns.Contains("station_id") ? " OR COALESCE(o.station_id,'')=$s" : "";
        var row = await ReadRowAsync(conn, null, $"""
            SELECT of.id AS task_id, of.order_id, COALESCE(o.order_number,'') AS order_number, COALESCE(of.file_name,'') AS file_name,
                   COALESCE(of.batch_id,'') AS batch_id, COALESCE(of.stage,'') AS stage, COALESCE(of.status,'') AS status,
                   COALESCE(of.pass1_done_at,'') AS pass1_done_at, COALESCE(of.sheets_expected,0) AS sheets_expected,
                   COALESCE(of.sheets_counted,0) AS sheets_counted
            FROM order_files of LEFT JOIN orders o ON o.id=of.order_id
            WHERE of.stage='awaiting_flip' AND of.status IN ('printing','accepted')
              AND (COALESCE(of.operator_client,'')=$s{stationClause})
            ORDER BY of.pass1_done_at DESC, of.id DESC LIMIT 1
            """, cmd => cmd.Parameters.AddWithValue("$s", sid), ct).ConfigureAwait(false);
        if (row is null) return null;
        return new JsonObject
        {
            ["task_id"] = MapLong(row, "task_id"),
            ["order_id"] = MapLong(row, "order_id"),
            ["order_number"] = MapStr(row, "order_number"),
            ["file_name"] = MapStr(row, "file_name"),
            ["batch_id"] = MapStr(row, "batch_id"),
            ["stage"] = MapStr(row, "stage"),
            ["status"] = MapStr(row, "status"),
            ["pass1_done_at"] = MapStr(row, "pass1_done_at"),
            ["sheets_expected"] = MapLong(row, "sheets_expected"),
            ["sheets_counted"] = MapLong(row, "sheets_counted"),
        };
    }

    public async Task<ServiceResult> ListAsync(StationActor actor, CancellationToken ct = default)
    {
        if (actor.Kind != "admin" && !actor.Scopes.Contains("admin"))
            return Fail("TOKEN_INVALID", "仅管理员或带 admin 权限的设备可查看全部站点");
        var now = Now;
        var nowText = now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        await using var conn = await _factory.OpenAsync(cancellationToken: ct).ConfigureAwait(false);
        try { await ExpireStaleCommandsAsync(conn, null, null, nowText, ct).ConfigureAwait(false); }
        catch (SqliteException) { }
        var stationRows = await ReadRowsAsync(conn, null, "SELECT * FROM stations", null, ct).ConfigureAwait(false);
        var deviceRows = await ReadRowsAsync(conn, null,
            "SELECT client_id, device_name, last_seen, owner_name, claiming FROM devices WHERE COALESCE(deleted_at,'')=''", null, ct).ConfigureAwait(false);
        var stationMap = new Dictionary<string, Dictionary<string, object?>>(StringComparer.Ordinal);
        foreach (var row in stationRows)
        {
            var id = MapStr(row, "id");
            if (id.Length > 0) stationMap[id] = row;
        }
        var deviceMap = new Dictionary<string, Dictionary<string, object?>>(StringComparer.Ordinal);
        foreach (var row in deviceRows)
        {
            var cid = MapStr(row, "client_id");
            if (cid.Length > 0) deviceMap[cid] = row;
        }
        var ids = new HashSet<string>(stationMap.Keys, StringComparer.Ordinal);
        foreach (var cid in deviceMap.Keys)
            if (cid.StartsWith("station", StringComparison.OrdinalIgnoreCase)) ids.Add(cid);
        var items = new List<(bool Online, bool Claiming, string Sid, JsonObject Item)>();
        foreach (var sid in ids)
        {
            stationMap.TryGetValue(sid, out var srow);
            deviceMap.TryGetValue(sid, out var drow);
            var view = BuildView(srow, drow, sid);
            var online = drow is not null && IsOnline(MapStr(drow, "last_seen"), now, _options.DeviceOnlineTimeoutSeconds);
            var status = view.Status;
            if (status is not ("paused" or "fault"))
            {
                if (!online && status == "online") status = "offline";
                else if (online && status == "offline") status = "online";
            }
            var blocked = status is "paused" or "fault";
            var claiming = drow is not null && MapFlag(drow, "claiming");
            var (queueItems, queueDepth) = await QueueForStationAsync(conn, sid, view.Capabilities, view.MaxQueue, blocked, claiming, ct).ConfigureAwait(false);
            var queuePreview = new JsonArray(queueItems.Take(5).Select(x => (JsonNode?)x).ToArray());
            var current = await CurrentTaskAsync(conn, sid, ct).ConfigureAwait(false);
            var awaiting = await AwaitingFlipAsync(conn, sid, ct).ConfigureAwait(false);
            List<JsonObject> pending;
            try { pending = await ListPendingCommandsAsync(conn, null, sid, nowText, 10, ct).ConfigureAwait(false); }
            catch (SqliteException) { pending = new List<JsonObject>(); }
            var item = new JsonObject
            {
                ["station_id"] = sid,
                ["name"] = view.Name,
                ["owner_name"] = view.OwnerName,
                ["location"] = view.Location,
                ["status"] = status,
                ["online"] = online,
                ["claiming"] = claiming,
                ["paused"] = status == "paused",
                ["pause_reason"] = view.PauseReason,
                ["take_orders"] = claiming && !blocked,
                ["capabilities"] = view.Capabilities.DeepClone(),
                ["auto_start"] = view.AutoStart,
                ["queue_depth"] = queueDepth,
                ["max_queue"] = view.MaxQueue,
                ["queue_preview"] = queuePreview,
                ["current"] = current?.DeepClone(),
                ["awaiting_flip"] = awaiting?.DeepClone(),
                ["pending_commands"] = new JsonArray(pending.Select(x => (JsonNode?)x).ToArray()),
                ["last_seen"] = view.LastSeen,
            };
            items.Add((online, claiming, sid, item));
        }
        var ordered = items.OrderByDescending(x => x.Online).ThenByDescending(x => x.Claiming).ThenBy(x => x.Sid, StringComparer.OrdinalIgnoreCase).ToList();
        var stations = new JsonArray(ordered.Select(x => (JsonNode?)x.Item).ToArray());
        return Ok(new JsonObject { ["success"] = true, ["stations"] = stations, ["count"] = ordered.Count });
    }

    /// <summary>
    /// M4 向后兼容：为 GET /api/station/state 提供与 /api/station/list 同源的
    /// queue_preview / awaiting_flip / pending_commands 三字段（不修改既有 state 字段）。
    /// </summary>
    public async Task<JsonObject> StateExtrasAsync(string stationId, CancellationToken ct = default)
    {
        var now = Now;
        var nowText = now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        await using var conn = await _factory.OpenAsync(readOnly: true, cancellationToken: ct).ConfigureAwait(false);
        var srow = await LoadStationRowAsync(conn, null, stationId, ct).ConfigureAwait(false);
        var drow = await ReadRowAsync(conn, null,
            "SELECT client_id, device_name, last_seen, owner_name, claiming FROM devices WHERE client_id=$s AND COALESCE(deleted_at,'')=''",
            cmd => cmd.Parameters.AddWithValue("$s", stationId), ct).ConfigureAwait(false);
        var view = BuildView(srow, drow, stationId);
        var online = drow is not null && IsOnline(MapStr(drow, "last_seen"), now, _options.DeviceOnlineTimeoutSeconds);
        var status = view.Status;
        if (status is not ("paused" or "fault"))
        {
            if (!online && status == "online") status = "offline";
            else if (online && status == "offline") status = "online";
        }
        var blocked = status is "paused" or "fault";
        var claiming = drow is not null && MapFlag(drow, "claiming");
        var (queueItems, _) = await QueueForStationAsync(conn, stationId, view.Capabilities, view.MaxQueue, blocked, claiming, ct).ConfigureAwait(false);
        var awaiting = await AwaitingFlipAsync(conn, stationId, ct).ConfigureAwait(false);
        List<JsonObject> pending;
        try { pending = await ListPendingCommandsAsync(conn, null, stationId, nowText, 10, ct).ConfigureAwait(false); }
        catch (SqliteException) { pending = new List<JsonObject>(); }
        return new JsonObject
        {
            ["queue_preview"] = new JsonArray(queueItems.Take(5).Select(x => (JsonNode?)x).ToArray()),
            ["awaiting_flip"] = awaiting?.DeepClone(),
            ["pending_commands"] = new JsonArray(pending.Select(x => (JsonNode?)x).ToArray()),
            // 供 GET /api/station/state（Python fetch_cloud_state / Hn.Station.StationControl）归一化使用。
            ["online"] = online,
            ["claiming"] = claiming,
            ["take_orders"] = claiming && !blocked,
            ["status"] = status,
            ["capabilities"] = view.Capabilities?.DeepClone(),
            ["auto_start"] = view.AutoStart,
            ["max_queue"] = view.MaxQueue,
            ["station_name"] = view.Name,
            ["owner_name"] = view.OwnerName,
            ["location"] = view.Location,
            ["last_seen"] = view.LastSeen,
        };
    }

    private async Task<(string? Sid, ServiceResult? Failure)> ResolveStationAsync(StationActor actor, JsonObject? body, string? queryStationId,
        string? queryClientId, CancellationToken ct)
    {
        var sid = "";
        if (body is not null) sid = NodeText(body["station_id"]).Trim();
        if (sid.Length == 0) sid = (queryClientId ?? "").Trim();
        if (sid.Length == 0) sid = (queryStationId ?? "").Trim();
        if (sid.Length == 0) sid = (actor.DeviceClientId ?? "").Trim();
        if (sid.Length == 0) return (null, Fail("CODE_INVALID", "缺少 station_id"));
        if (!string.IsNullOrWhiteSpace(actor.DeviceClientId) && !string.Equals(actor.DeviceClientId, sid, StringComparison.Ordinal))
            return (null, Fail("TOKEN_INVALID", "token 与 station_id 不匹配"));
        if (!StationIdPattern.IsMatch(sid)) return (null, Fail("CODE_INVALID", "station_id 格式不合法"));
        await using var conn = await _factory.OpenAsync(readOnly: true, cancellationToken: ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT CASE WHEN EXISTS(SELECT 1 FROM devices WHERE client_id=$s AND COALESCE(deleted_at,'')='')
                        OR EXISTS(SELECT 1 FROM stations WHERE id=$s) THEN 1 ELSE 0 END
            """;
        cmd.Parameters.AddWithValue("$s", sid);
        var exists = Convert.ToInt32(await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) ?? 0, CultureInfo.InvariantCulture) != 0;
        if (!exists) return (null, Fail("STATION_NOT_FOUND", $"未知站点: {sid}"));
        return (sid, null);
    }

    public async Task<ServiceResult> ClaimAsync(StationActor actor, JsonObject body, CancellationToken ct = default)
        => await ClaimAsync(actor, body, null, null, ct).ConfigureAwait(false);

    public async Task<ServiceResult> ClaimAsync(StationActor actor, JsonObject body, string? queryClientId, string? queryStationId, CancellationToken ct = default)
    {
        if (actor.Kind != "admin" && !(actor.Kind == "device" && actor.Scopes.Contains("print")))
            return Fail("TOKEN_INVALID", "仅管理员或设备令牌可操作站点");
        var (sid, resolveFailure) = await ResolveStationAsync(actor, body, queryStationId, queryClientId, ct).ConfigureAwait(false);
        if (resolveFailure is not null) return resolveFailure!;
        var rawEnable = body["enable"] is JsonValue ev ? ev.ToJsonString() : null;
        if (rawEnable is not ("true" or "false")) return Fail("CODE_INVALID", "enable 必须是布尔值 true/false");
        var enable = rawEnable == "true";
        var deviceName = "";
        if (body.TryGetPropertyValue("device_name", out var dnNode) && dnNode is not null)
        {
            if (dnNode is not JsonValue dv || !dv.TryGetValue<string>(out var dn))
                return Fail("CODE_INVALID", "device_name 必须为字符串");
            deviceName = dn.Trim();
            if (deviceName.Length > 64) return Fail("CODE_INVALID", "device_name 不能超过 64 字符");
        }
        var now = NowText();
        await using var conn = await _factory.OpenAsync(cancellationToken: ct).ConfigureAwait(false);
        await using var tx = conn.BeginTransaction(deferred: false);
        await EnsureStationRowAsync(conn, tx, sid!, now, ct).ConfigureAwait(false);
        await using (var up = conn.CreateCommand())
        {
            up.Transaction = tx;
            up.CommandText = """
                INSERT INTO devices(client_id, device_name, first_seen, last_seen, claiming, claimed_at)
                VALUES($c,$n,$now,$now,$claim,$claimed)
                ON CONFLICT(client_id) DO UPDATE SET
                    device_name = CASE WHEN $n <> '' THEN $n ELSE devices.device_name END,
                    claiming = $claim,
                    claimed_at = CASE WHEN $claim = 1 THEN $now ELSE '' END,
                    last_seen = CASE WHEN $claim = 1 THEN $now ELSE devices.last_seen END
                """;
            up.Parameters.AddWithValue("$c", sid!);
            up.Parameters.AddWithValue("$n", deviceName);
            up.Parameters.AddWithValue("$now", now);
            up.Parameters.AddWithValue("$claim", enable ? 1 : 0);
            up.Parameters.AddWithValue("$claimed", enable ? now : "");
            await up.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        long claimingCount;
        await using (var cnt = conn.CreateCommand())
        {
            cnt.Transaction = tx;
            cnt.CommandText = "SELECT COUNT(*) FROM devices WHERE claiming=1 AND COALESCE(deleted_at,'')=''";
            claimingCount = Convert.ToInt64(await cnt.ExecuteScalarAsync(ct).ConfigureAwait(false) ?? 0, CultureInfo.InvariantCulture);
        }
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return Ok(new JsonObject
        {
            ["success"] = true,
            ["station_id"] = sid,
            ["claiming"] = enable,
            ["claiming_count"] = claimingCount,
            ["message"] = enable ? "已启用接单" : "已关闭接单",
        });
    }

    private static bool TryReadNonNegativeInt(JsonNode? node, string field, out long value, out ServiceResult? failure)
    {
        value = 0;
        failure = null;
        if (node is null) return true;
        if (node is JsonValue jv)
        {
            if (jv.TryGetValue<bool>(out _))
            {
                failure = Fail("CODE_INVALID", $"{field} 必须为非负整数");
                return false;
            }
            if (jv.TryGetValue<long>(out var longValue))
            {
                if (longValue >= 0) { value = longValue; return true; }
                failure = Fail("CODE_INVALID", $"{field} 必须为非负整数");
                return false;
            }
            if (jv.TryGetValue<int>(out var intValue))
            {
                if (intValue >= 0) { value = intValue; return true; }
                failure = Fail("CODE_INVALID", $"{field} 必须为非负整数");
                return false;
            }
            if (jv.TryGetValue<double>(out var doubleValue))
            {
                if (doubleValue >= 0 && Math.Floor(doubleValue) == doubleValue && doubleValue <= long.MaxValue)
                {
                    value = (long)doubleValue;
                    return true;
                }
                failure = Fail("CODE_INVALID", $"{field} 必须为非负整数");
                return false;
            }
            if (jv.TryGetValue<string>(out var text))
            {
                var raw = text.Trim();
                if (raw.Length > 0 && long.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed))
                {
                    value = parsed;
                    return true;
                }
                failure = Fail("CODE_INVALID", $"{field} 必须为非负整数");
                return false;
            }
        }
        failure = Fail("CODE_INVALID", $"{field} 必须为非负整数");
        return false;
    }

    private static bool TryReadOptionalText(JsonObject body, string key, int maxLength, out string value, out ServiceResult? failure)
    {
        value = "";
        failure = null;
        if (!body.TryGetPropertyValue(key, out var node) || node is null) return true;
        if (node is not JsonValue jv || !jv.TryGetValue<string>(out var text))
        {
            failure = Fail("CODE_INVALID", $"{key} 必须为字符串");
            return false;
        }
        var trimmed = text.Trim();
        if (trimmed.Length > maxLength)
        {
            failure = Fail("CODE_INVALID", $"{key} 不能超过 {maxLength} 字符");
            return false;
        }
        value = trimmed;
        return true;
    }

    private static string? ReadStrictJsonIntegerRaw(JsonNode? node)
    {
        if (node is null || node is not JsonValue jv) return null;
        var raw = jv.ToJsonString();
        if (raw.Length == 0) return null;
        for (var i = 0; i < raw.Length; i++)
        {
            var c = raw[i];
            if (i == 0 && c == '-') continue;
            if (c < '0' || c > '9') return null;
        }
        return raw;
    }

    public async Task<ServiceResult> CommandAsync(StationActor actor, JsonObject body, CancellationToken ct = default)
        => await CommandAsync(actor, body, null, null, ct).ConfigureAwait(false);

    public async Task<ServiceResult> CommandAsync(StationActor actor, JsonObject body, string? queryClientId, string? queryStationId, CancellationToken ct = default)
    {
        if (actor.Kind != "admin" && !(actor.Kind == "device" && actor.Scopes.Contains("print")))
            return Fail("TOKEN_INVALID", "仅管理员或设备令牌可操作站点");
        var (sid, resolveFailure) = await ResolveStationAsync(actor, body, queryStationId, queryClientId, ct).ConfigureAwait(false);
        if (resolveFailure is not null) return resolveFailure!;
        var cmd = NodeText(body["command"]).Trim().ToLowerInvariant();
        if (!CommandTtl.TryGetValue(cmd, out var ttlRange))
            return Fail("CODE_INVALID", $"不支持的 command: {cmd}");
        var ttl = ttlRange.DefaultTtl;
        if (body.TryGetPropertyValue("ttl_seconds", out var ttlNode) && ttlNode is not null)
        {
            var rawTtl = ReadStrictJsonIntegerRaw(ttlNode);
            if (rawTtl is null || !int.TryParse(rawTtl, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedTtl)
                || parsedTtl < 1 || parsedTtl > ttlRange.MaxTtl)
                return Fail("CODE_INVALID", $"ttl_seconds 必须是 1..{ttlRange.MaxTtl} 的整数");
            ttl = parsedTtl;
        }
        if (!TryReadOptionalText(body, "cmd_id", 128, out var cmdId, out var cmdIdFailure)) return cmdIdFailure!;
        if (cmdId.Length == 0) cmdId = "cmd-" + Guid.NewGuid().ToString("N")[..16];
        if (!TryReadNonNegativeInt(body["task_id"], "task_id", out var taskId, out var taskFailure)) return taskFailure!;
        if (!TryReadNonNegativeInt(body["order_id"], "order_id", out var orderId, out var orderFailure)) return orderFailure!;
        if (!TryReadOptionalText(body, "batch_id", 128, out var batchId, out var batchFailure)) return batchFailure!;
        if (!TryReadOptionalText(body, "reason", 200, out var reason, out var reasonFailure)) return reasonFailure!;
        if (!TryReadOptionalText(body, "source", 32, out var source, out var sourceFailure)) return sourceFailure!;
        if (source.Length == 0) source = actor.Kind == "admin" ? "mobile" : "host_ui";
        if (cmd is "flip_confirm" or "flip_skip" && batchId.Length == 0 && taskId == 0)
            return Fail("CODE_INVALID", $"{cmd} 需要提供 batch_id 或 task_id");
        if (cmd == "start_print" && taskId == 0 && orderId == 0)
            return Fail("CODE_INVALID", "start_print 需要提供 task_id 或 order_id");
        var issuedBy = actor.Name.Trim();
        if (issuedBy.Length == 0) issuedBy = source;
        if (issuedBy.Length > 64) issuedBy = issuedBy[..64];
        var now = Now;
        var nowText = now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        var expiresAt = now.AddSeconds(ttl).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        var payloadJson = new JsonObject { ["reason"] = reason }.ToJsonString(JsonOptions);
        var duplicate = false;
        JsonObject? commandObj = null;
        await using var conn = await _factory.OpenAsync(cancellationToken: ct).ConfigureAwait(false);
        await using var tx = conn.BeginTransaction(deferred: false);
        try
        {
            var stationColumns = await TableColumnsAsync(conn, tx, "stations", ct).ConfigureAwait(false);
            await EnsureStationRowAsync(conn, tx, sid!, nowText, ct).ConfigureAwait(false);
            await ExpireStaleCommandsAsync(conn, tx, sid, nowText, ct).ConfigureAwait(false);
            var existing = await ReadRowAsync(conn, tx, "SELECT * FROM station_commands WHERE cmd_id=$c",
                c => c.Parameters.AddWithValue("$c", cmdId), ct).ConfigureAwait(false);
            if (existing is not null)
            {
                if (!string.Equals(MapStr(existing, "station_id"), sid, StringComparison.Ordinal))
                {
                    await tx.RollbackAsync(ct).ConfigureAwait(false);
                    return Fail("CODE_INVALID", "cmd_id 已被其他站点占用");
                }
                commandObj = CommandRowToJson(existing);
                duplicate = true;
            }
            else
            {
                Dictionary<string, object?>? dupRow = null;
                if (cmd is "flip_confirm" or "flip_skip" && batchId.Length > 0)
                {
                    dupRow = await ReadRowAsync(conn, tx, """
                        SELECT * FROM station_commands
                        WHERE station_id=$s AND command=$c AND batch_id=$b AND status IN ('pending','acked')
                        ORDER BY created_at DESC, rowid DESC LIMIT 1
                        """, c =>
                        {
                            c.Parameters.AddWithValue("$s", sid!);
                            c.Parameters.AddWithValue("$c", cmd);
                            c.Parameters.AddWithValue("$b", batchId);
                        }, ct).ConfigureAwait(false);
                }
                else if (cmd == "start_print" && taskId > 0)
                {
                    dupRow = await ReadRowAsync(conn, tx, """
                        SELECT * FROM station_commands
                        WHERE station_id=$s AND command='start_print' AND task_id=$t AND status IN ('pending','acked')
                        ORDER BY created_at DESC, rowid DESC LIMIT 1
                        """, c =>
                        {
                            c.Parameters.AddWithValue("$s", sid!);
                            c.Parameters.AddWithValue("$t", taskId);
                        }, ct).ConfigureAwait(false);
                }
                if (dupRow is not null)
                {
                    commandObj = CommandRowToJson(dupRow);
                    duplicate = true;
                }
                else
                {
                    if (cmd is "pause" or "resume")
                    {
                        var sets = new List<string>();
                        if (cmd == "pause")
                        {
                            if (stationColumns.Contains("status")) sets.Add("status='paused'");
                            if (stationColumns.Contains("pause_reason")) sets.Add("pause_reason=$reason");
                            if (stationColumns.Contains("paused")) sets.Add("paused=1");
                            if (stationColumns.Contains("pause_mode")) sets.Add("pause_mode='soft'");
                        }
                        else
                        {
                            if (stationColumns.Contains("status")) sets.Add("status=CASE WHEN status='fault' THEN status ELSE 'online' END");
                            if (stationColumns.Contains("pause_reason")) sets.Add("pause_reason=''");
                            if (stationColumns.Contains("paused")) sets.Add("paused=0");
                            if (stationColumns.Contains("pause_mode")) sets.Add("pause_mode=''");
                        }
                        if (stationColumns.Contains("updated_at")) sets.Add("updated_at=$now");
                        if (sets.Count > 0)
                        {
                            await using var up = conn.CreateCommand();
                            up.Transaction = tx;
                            up.CommandText = $"UPDATE stations SET {string.Join(", ", sets)} WHERE id=$s";
                            up.Parameters.AddWithValue("$s", sid!);
                            up.Parameters.AddWithValue("$now", nowText);
                            if (cmd == "pause") up.Parameters.AddWithValue("$reason", reason);
                            await up.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                        }
                    }
                    await using (var ins = conn.CreateCommand())
                    {
                        ins.Transaction = tx;
                        ins.CommandText = """
                            INSERT INTO station_commands
                            (cmd_id, station_id, command, task_id, order_id, batch_id, payload_json, source, issued_by,
                             status, ack_message, ttl_seconds, created_at, expires_at, acked_at)
                            VALUES($cmd,$sid,$command,$task,$order,$batch,$payload,$source,$by,'pending','',$ttl,$created,$expires,'')
                            """;
                        ins.Parameters.AddWithValue("$cmd", cmdId);
                        ins.Parameters.AddWithValue("$sid", sid!);
                        ins.Parameters.AddWithValue("$command", cmd);
                        ins.Parameters.AddWithValue("$task", taskId);
                        ins.Parameters.AddWithValue("$order", orderId);
                        ins.Parameters.AddWithValue("$batch", batchId);
                        ins.Parameters.AddWithValue("$payload", payloadJson);
                        ins.Parameters.AddWithValue("$source", source);
                        ins.Parameters.AddWithValue("$by", issuedBy);
                        ins.Parameters.AddWithValue("$ttl", ttl);
                        ins.Parameters.AddWithValue("$created", nowText);
                        ins.Parameters.AddWithValue("$expires", expiresAt);
                        await ins.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                    }
                    var inserted = await ReadRowAsync(conn, tx, "SELECT * FROM station_commands WHERE cmd_id=$c",
                        c => c.Parameters.AddWithValue("$c", cmdId), ct).ConfigureAwait(false);
                    commandObj = inserted is null ? null : CommandRowToJson(inserted);
                }
            }
            await tx.CommitAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            try { await tx.RollbackAsync(ct).ConfigureAwait(false); } catch (Exception) { }
            throw;
        }
        if (commandObj is null) return Fail("CODE_INVALID", "指令写入失败");
        return Ok(new JsonObject { ["success"] = true, ["station_id"] = sid, ["duplicate"] = duplicate, ["command"] = commandObj });
    }

    public async Task<ServiceResult> ListCommandsAsync(StationActor actor, string? limitRaw, CancellationToken ct = default)
        => await ListCommandsAsync(actor, limitRaw, null, null, ct).ConfigureAwait(false);

    public async Task<ServiceResult> ListCommandsAsync(StationActor actor, string? limitRaw, string? queryClientId, string? queryStationId, CancellationToken ct = default)
    {
        if (actor.Kind != "device" || !actor.Scopes.Contains("print"))
            return Fail("TOKEN_INVALID", "仅设备令牌可读取站点指令");
        var (sid, resolveFailure) = await ResolveStationAsync(actor, null, queryStationId, queryClientId, ct).ConfigureAwait(false);
        if (resolveFailure is not null) return resolveFailure!;
        var limit = 20;
        var rawLimit = (limitRaw ?? "").Trim();
        if (rawLimit.Length > 0)
        {
            if (!int.TryParse(rawLimit, NumberStyles.Integer, CultureInfo.InvariantCulture, out limit) || limit < 1 || limit > 50)
                return Fail("CODE_INVALID", "limit 必须是 1..50 的整数");
        }
        var nowText = NowText();
        await using var conn = await _factory.OpenAsync(cancellationToken: ct).ConfigureAwait(false);
        await using var tx = conn.BeginTransaction(deferred: false);
        await ExpireStaleCommandsAsync(conn, tx, sid, nowText, ct).ConfigureAwait(false);
        var commands = await ListPendingCommandsAsync(conn, tx, sid!, nowText, limit, ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return Ok(new JsonObject
        {
            ["success"] = true,
            ["station_id"] = sid,
            ["commands"] = new JsonArray(commands.Select(x => (JsonNode?)x).ToArray()),
            ["count"] = commands.Count,
        });
    }

    public async Task<ServiceResult> AckAsync(StationActor actor, JsonObject body, CancellationToken ct = default)
        => await AckAsync(actor, body, null, null, ct).ConfigureAwait(false);

    public async Task<ServiceResult> AckAsync(StationActor actor, JsonObject body, string? queryClientId, string? queryStationId, CancellationToken ct = default)
    {
        if (actor.Kind != "device" || !actor.Scopes.Contains("print"))
            return Fail("TOKEN_INVALID", "仅设备令牌可确认站点指令");
        var (sid, resolveFailure) = await ResolveStationAsync(actor, body, queryStationId, queryClientId, ct).ConfigureAwait(false);
        if (resolveFailure is not null) return resolveFailure!;
        if (!TryReadOptionalText(body, "cmd_id", 128, out var cmdId, out var cmdIdFailure) || cmdId.Length == 0)
        {
            if (cmdIdFailure is not null) return cmdIdFailure!;
            return Fail("CODE_INVALID", "cmd_id 不能为空");
        }
        var rawOk = body["ok"] is JsonValue ov ? ov.ToJsonString() : null;
        if (rawOk is not ("true" or "false")) return Fail("CODE_INVALID", "ok 必须是布尔值 true/false");
        var ok = rawOk == "true";
        if (!TryReadOptionalText(body, "message", 200, out var message, out var messageFailure)) return messageFailure!;
        var nowText = NowText();
        await using var conn = await _factory.OpenAsync(cancellationToken: ct).ConfigureAwait(false);
        await using var tx = conn.BeginTransaction(deferred: false);
        var row = await ReadRowAsync(conn, tx, "SELECT * FROM station_commands WHERE cmd_id=$c AND station_id=$s", c =>
        {
            c.Parameters.AddWithValue("$c", cmdId);
            c.Parameters.AddWithValue("$s", sid!);
        }, ct).ConfigureAwait(false);
        if (row is null)
        {
            await tx.RollbackAsync(ct).ConfigureAwait(false);
            return Fail("CODE_INVALID", $"未知指令 cmd_id: {cmdId}");
        }
        if (string.Equals(MapStr(row, "status"), "pending", StringComparison.Ordinal))
        {
            await using (var up = conn.CreateCommand())
            {
                up.Transaction = tx;
                up.CommandText = "UPDATE station_commands SET status=$st, ack_message=$msg, acked_at=$now WHERE cmd_id=$c AND station_id=$s";
                up.Parameters.AddWithValue("$st", ok ? "acked" : "rejected");
                up.Parameters.AddWithValue("$msg", message);
                up.Parameters.AddWithValue("$now", nowText);
                up.Parameters.AddWithValue("$c", cmdId);
                up.Parameters.AddWithValue("$s", sid!);
                await up.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
            row = await ReadRowAsync(conn, tx, "SELECT * FROM station_commands WHERE cmd_id=$c AND station_id=$s", c =>
            {
                c.Parameters.AddWithValue("$c", cmdId);
                c.Parameters.AddWithValue("$s", sid!);
            }, ct).ConfigureAwait(false) ?? row;
        }
        if (ok && string.Equals(MapStr(row, "status"), "acked", StringComparison.Ordinal)
            && string.Equals(MapStr(row, "command"), "flip_skip", StringComparison.Ordinal))
        {
            var taskId = MapLong(row, "task_id");
            var batchId = MapStr(row, "batch_id");
            await using var move = conn.CreateCommand();
            move.Transaction = tx;
            move.CommandText = """
                UPDATE order_files SET stage='remedy_pending'
                WHERE status IN ('printing','accepted')
                  AND operator_client=$s
                  AND stage='awaiting_flip'
                  AND (($task_id > 0 AND id=$task_id) OR ($batch_id <> '' AND batch_id=$batch_id))
                """;
            move.Parameters.AddWithValue("$s", sid!);
            move.Parameters.AddWithValue("$task_id", taskId);
            move.Parameters.AddWithValue("$batch_id", batchId);
            await move.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return Ok(new JsonObject { ["success"] = true, ["station_id"] = sid, ["command"] = CommandRowToJson(row) });
    }

    /// <summary>stations 表中存在该设备且 status 为 paused/fault（或旧列 paused=1）→ 不接单；未登记站点视为可接单。</summary>
    public async Task<bool> IsStationAcceptingAsync(string clientId, CancellationToken ct = default)
    {
        var sid = (clientId ?? "").Trim();
        if (sid.Length == 0) return true;
        await using var conn = await _factory.OpenAsync(readOnly: true, cancellationToken: ct).ConfigureAwait(false);
        var row = await LoadStationRowAsync(conn, null, sid, ct).ConfigureAwait(false);
        if (row is null) return true;
        var status = DeriveStatus(row);
        if (status is "paused" or "fault") return false;
        return !MapFlag(row, "paused");
    }
}
