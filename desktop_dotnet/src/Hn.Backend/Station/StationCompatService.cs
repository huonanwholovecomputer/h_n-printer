using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Hn.Backend.Data;
using Hn.Backend.Orders;
using Hn.Backend.Users;
using Microsoft.Data.Sqlite;

namespace Hn.Backend.Station;

/// <summary>
/// P4-F 常驻站点兼容通道（station_api.py 6 条，默认休眠：只有显式注册站点后才对它生效，不影响普通设备）。
/// 强制 X-Printer-Token(print) + X-Station-API: 1（端点负责），响应带 X-Station-API: 1；
/// 事件幂等去重、stage 单调、print_success 终裁覆盖、duplex=none 过滤双面单。
/// </summary>
public sealed class StationCompatService
{
    private static readonly TimeSpan Beijing = TimeSpan.FromHours(8);
    private readonly SqliteConnectionFactory _factory;
    private readonly OrderLifecycleService _orders;
    private readonly TimeProvider _clock;

    public StationCompatService(SqliteConnectionFactory factory, OrderLifecycleService orders, TimeProvider? clock = null)
    { _factory = factory; _orders = orders; _clock = clock ?? TimeProvider.System; }

    private DateTimeOffset Now => _clock.GetUtcNow().ToOffset(Beijing);
    private string NowText() => Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
    private static ServiceResult Fail(int status, string code, string message) => new(status, new JsonObject { ["success"] = false, ["code"] = code, ["message"] = message });
    private static ServiceResult Ok(JsonObject body) => new(200, body);
    private static string Col(SqliteDataReader r, int i) => r.IsDBNull(i) ? "" : r.GetString(i);
    private static long Long(SqliteDataReader r, int i) => r.IsDBNull(i) ? 0 : r.GetInt64(i);
    private static bool? BoolOrNull(JsonNode? node)
    {
        if (node is null) return null;
        var text = node.ToJsonString().Trim('"').Trim().ToLowerInvariant();
        return text switch { "true" or "1" or "yes" or "on" => true, "false" or "0" or "no" or "off" => false, _ => null };
    }

    public sealed record StationRow(string Id, string Name, string Location, string Duplex, string CapabilitiesJson, bool AutoStart, bool Panel, bool Paused, string PauseMode, string PauseReason, string RegisteredAt, string UpdatedAt);

    private static async Task<StationRow?> LoadStationAsync(SqliteConnection conn, string id, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, name, location, duplex, capabilities, auto_start, panel, paused, pause_mode, pause_reason, registered_at, updated_at FROM stations WHERE id=$id";
        cmd.Parameters.AddWithValue("$id", id);
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await r.ReadAsync(ct).ConfigureAwait(false)) return null;
        return new StationRow(Col(r, 0), Col(r, 1), Col(r, 2), Col(r, 3), Col(r, 4), Long(r, 5) != 0, Long(r, 6) != 0, Long(r, 7) != 0, Col(r, 8), Col(r, 9), Col(r, 10), Col(r, 11));
    }

    private static JsonObject StationJson(StationRow s) => new()
    {
        ["id"] = s.Id, ["name"] = s.Name, ["location"] = s.Location, ["capabilities"] = new JsonObject { ["duplex"] = s.Duplex },
        ["auto_start"] = s.AutoStart, ["panel"] = s.Panel, ["paused"] = s.Paused, ["pause_mode"] = s.PauseMode, ["pause_reason"] = s.PauseReason,
        ["registered_at"] = s.RegisteredAt, ["updated_at"] = s.UpdatedAt,
    };

    public async Task<ServiceResult> RegisterAsync(string tokenClientId, JsonObject data, CancellationToken ct = default)
    {
        var id = tokenClientId.Length > 0 ? tokenClientId : (data["station_id"]?.ToString() ?? data["id"]?.ToString() ?? "").Trim();
        if (id.Length == 0 || id.Length > 64) return Fail(400, "CODE_INVALID", "站点 id 不合法（需要非空且 ≤64 字符的 token client_id 或 station_id）");
        var name = (data["name"]?.ToString() ?? "").Trim();
        if (name.Length == 0 || name.Length > 64) return Fail(400, "CODE_INVALID", "name 必须为 1-64 字符");
        var location = (data["location"]?.ToString() ?? "").Trim(); if (location.Length > 200) location = location[..200];
        var duplex = (data["capabilities"]?["duplex"]?.ToString() ?? data["duplex"]?.ToString() ?? "none").Trim().ToLowerInvariant();
        if (duplex is not ("none" or "auto" or "manual")) return Fail(400, "CODE_INVALID", "capabilities.duplex 只能是 none / auto / manual");
        var autoStart = BoolOrNull(data["auto_start"]) ?? false;
        var panel = BoolOrNull(data["panel"]) ?? false;
        var now = NowText();
        await using var conn = await _factory.OpenAsync(cancellationToken: ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO stations(id, name, location, duplex, capabilities, auto_start, panel, registered_at, updated_at)
            VALUES($id,$n,$loc,$d,$caps,$as,$panel,$now,$now)
            ON CONFLICT(id) DO UPDATE SET name=excluded.name, location=excluded.location, duplex=excluded.duplex, capabilities=excluded.capabilities,
                auto_start=excluded.auto_start, panel=excluded.panel, updated_at=excluded.updated_at
            """;
        cmd.Parameters.AddWithValue("$id", id); cmd.Parameters.AddWithValue("$n", name); cmd.Parameters.AddWithValue("$loc", location);
        cmd.Parameters.AddWithValue("$d", duplex); cmd.Parameters.AddWithValue("$caps", new JsonObject { ["duplex"] = duplex }.ToJsonString());
        cmd.Parameters.AddWithValue("$as", autoStart ? 1 : 0); cmd.Parameters.AddWithValue("$panel", panel ? 1 : 0); cmd.Parameters.AddWithValue("$now", now);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        var row = await LoadStationAsync(conn, id, ct).ConfigureAwait(false);
        return Ok(new JsonObject { ["success"] = true, ["station_id"] = id, ["station"] = StationJson(row!), ["caps"] = new JsonObject { ["duplex"] = duplex }, ["registered"] = true, ["message"] = "站点已注册" });
    }

    public async Task<ServiceResult> EventAsync(string tokenClientId, JsonObject envelope, CancellationToken ct = default)
    {
        if (!int.TryParse((envelope["v"]?.ToString() ?? "").Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var version) || version != 1)
            return Fail(400, "CODE_INVALID", "协议版本 v 必须为 1");
        var kind = (envelope["kind"]?.ToString() ?? "").Trim().ToLowerInvariant();
        var eventId = (envelope["id"]?.ToString() ?? "").Trim();
        if (kind.Length == 0 || eventId.Length == 0 || eventId.Length > 128) return Fail(400, "CODE_INVALID", "kind/id 缺失或不合法");
        var envelopeStationId = (envelope["station_id"]?.ToString() ?? "").Trim();
        if (tokenClientId.Length > 0 && envelopeStationId.Length > 0 && !string.Equals(envelopeStationId, tokenClientId, StringComparison.Ordinal))
            return Fail(403, "STATION_FORBIDDEN", "station_id 与认证站点不一致");
        var stationId = envelopeStationId.Length > 0 ? envelopeStationId : tokenClientId;
        if (stationId.Length == 0) return Fail(400, "CODE_INVALID", "缺少 station_id");
        var batchId = envelope["batch_id"]?.ToString() ?? "";
        var data = envelope["data"] as JsonObject ?? new JsonObject();
        await using var conn = await _factory.OpenAsync(cancellationToken: ct).ConfigureAwait(false);
        var station = await LoadStationAsync(conn, stationId, ct).ConfigureAwait(false);
        if (station is null) return Fail(404, "STATION_NOT_FOUND", "站点未注册");
        // 事件时间过期检查（>24h → 409 EXPIRED）
        var tsRaw = (envelope["ts"]?.ToString() ?? "").Trim();
        if (tsRaw.Length > 0)
        {
            DateTimeOffset? sent = null;
            if (long.TryParse(tsRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var unix))
                sent = unix > 10_000_000_000 ? DateTimeOffset.FromUnixTimeMilliseconds(unix) : DateTimeOffset.FromUnixTimeSeconds(unix);
            else if (DateTimeOffset.TryParse(tsRaw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)) sent = parsed;
            if (sent is not null && Now - sent.Value > TimeSpan.FromHours(24)) return Fail(409, "EXPIRED", "事件已过期（ts 超过 24 小时）");
        }
        // 幂等去重：同 (station_id, event_id) 重复只回原回执，不重复应用副作用
        await using (var dup = conn.CreateCommand())
        {
            dup.CommandText = "SELECT applied, status, response FROM station_events WHERE station_id=$s AND event_id=$e";
            dup.Parameters.AddWithValue("$s", stationId); dup.Parameters.AddWithValue("$e", eventId);
            await using var r = await dup.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (await r.ReadAsync(ct).ConfigureAwait(false))
            {
                JsonObject? stored = null;
                try { stored = JsonNode.Parse(Col(r, 2)) as JsonObject; } catch (JsonException) { }
                stored ??= new JsonObject();
                stored["success"] = true; stored["duplicate"] = true; stored["applied"] = false; stored["event"] = eventId;
                return Ok(stored);
            }
        }
        var response = new JsonObject { ["success"] = true, ["duplicate"] = false, ["applied"] = true, ["event"] = eventId, ["station_id"] = stationId, ["batch_id"] = batchId, ["kind"] = kind };
        var applied = true; var status = "ok"; var failure = (ServiceResult?)null;
        var actor = tokenClientId.Length > 0 ? tokenClientId : stationId;
        switch (kind)
        {
            case "heartbeat":
            case "ping":
            case "ack":
            case "batch_ack":
            case "state":
                break;
            case "stage":
            {
                if (!long.TryParse((data["task_id"]?.ToString() ?? "").Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var taskId) || taskId <= 0)
                { failure = Fail(400, "CODE_INVALID", "stage 事件需要合法 task_id"); break; }
                var stageRaw = (data["stage"]?.ToString() ?? "").Trim().ToLowerInvariant();
                int rank = stageRaw switch
                {
                    "pass1" or "1" or "first" => 1,
                    "pass2" or "2" or "second" => 2,
                    "done" or "3" => 3,
                    _ => int.TryParse(stageRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedRank) && parsedRank >= 0 ? parsedRank : -1,
                };
                if (rank < 0) { failure = Fail(400, "CODE_INVALID", "stage 不合法"); break; }
                int previousRank = -1; string taskStatus = "";
                await using (var q = conn.CreateCommand())
                {
                    q.CommandText = "SELECT stage, status FROM station_task_progress WHERE station_id=$s AND task_id=$t";
                    q.Parameters.AddWithValue("$s", stationId); q.Parameters.AddWithValue("$t", taskId);
                    await using var r = await q.ExecuteReaderAsync(ct).ConfigureAwait(false);
                    if (await r.ReadAsync(ct).ConfigureAwait(false))
                    {
                        int.TryParse(Col(r, 0), NumberStyles.Integer, CultureInfo.InvariantCulture, out previousRank);
                        taskStatus = Col(r, 1);
                    }
                }
                if (previousRank >= 0 && rank < previousRank) { failure = Fail(409, "STAGE_REGRESSION", "stage 不能倒退"); break; }
                await using (var up = conn.CreateCommand())
                {
                    up.CommandText = "INSERT INTO station_task_progress(station_id, task_id, stage, status, updated_at) VALUES($s,$t,$st,$status,$now) ON CONFLICT(station_id, task_id) DO UPDATE SET stage=excluded.stage, status=excluded.status, updated_at=excluded.updated_at";
                    up.Parameters.AddWithValue("$s", stationId); up.Parameters.AddWithValue("$t", taskId); up.Parameters.AddWithValue("$st", rank.ToString(CultureInfo.InvariantCulture));
                    up.Parameters.AddWithValue("$status", data["status"]?.ToString() ?? taskStatus); up.Parameters.AddWithValue("$now", NowText());
                    await up.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }
                status = "staged";
                response["task_id"] = taskId; response["stage"] = data["stage"]?.ToString() ?? rank.ToString(CultureInfo.InvariantCulture);
                break;
            }
            case "print_success":
            {
                if (!long.TryParse((data["task_id"]?.ToString() ?? "").Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var taskId) || taskId <= 0)
                { failure = Fail(400, "CODE_INVALID", "print_success 事件需要合法 task_id"); break; }
                // 完整透传站点上报载荷（copies/duplex/page_range/page_count/owner_name/coverage），不丢实际打印配置。
                var (result, orderId, previous) = await _orders.ApplyDevicePrintSuccessAsync((int)taskId, actor, data, ct: ct).ConfigureAwait(false);
                if (result.Status != 200 || result.Body["success"]?.GetValue<bool>() != true)
                {
                    failure = Fail(result.Status == 403 ? 403 : result.Status, "TASK_NOT_OWNED", result.Body["message"]?.ToString() ?? "任务不归属本站点或状态不可裁决");
                    break;
                }
                status = result.Body["status"]?.ToString() ?? "sent";
                response["task_id"] = taskId; response["order_id"] = orderId; response["status"] = status; response["previous_status"] = previous;
                break;
            }
            case "print_fail":
            {
                if (!long.TryParse((data["task_id"]?.ToString() ?? "").Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var taskId) || taskId <= 0)
                { failure = Fail(400, "CODE_INVALID", "print_fail 事件需要合法 task_id"); break; }
                var reason = (data["reason"]?.ToString() ?? data["message"]?.ToString() ?? "print_fail").Trim(); if (reason.Length > 200) reason = reason[..200];
                await using var tx = conn.BeginTransaction(deferred: false);
                long orderId = 0; var changed = 0;
                await using (var sel = conn.CreateCommand())
                {
                    sel.Transaction = tx; sel.CommandText = "SELECT order_id, COALESCE(operator_client,''), COALESCE(status,'') FROM order_files WHERE id=$t"; sel.Parameters.AddWithValue("$t", taskId);
                    await using var r = await sel.ExecuteReaderAsync(ct).ConfigureAwait(false);
                    if (await r.ReadAsync(ct).ConfigureAwait(false))
                    {
                        orderId = r.GetInt64(0); var op = Col(r, 1); var st = Col(r, 2);
                        if (op == actor && st is "printing" or "accepted" or "queued" or "waiting" or "downloading")
                        {
                            await r.DisposeAsync().ConfigureAwait(false);
                            await using var upd = conn.CreateCommand();
                            upd.Transaction = tx; upd.CommandText = "UPDATE order_files SET status='failed', reject_reason=$r, locked_at='' WHERE id=$t";
                            upd.Parameters.AddWithValue("$r", reason); upd.Parameters.AddWithValue("$t", taskId);
                            changed = await upd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                            await using var cl = conn.CreateCommand();
                            cl.Transaction = tx; cl.CommandText = "DELETE FROM order_claims WHERE order_file_id=$t"; cl.Parameters.AddWithValue("$t", taskId);
                            await cl.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                        }
                    }
                }
                if (changed > 0)
                {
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
                    status = "failed"; response["task_id"] = taskId; response["order_id"] = orderId; response["status"] = status;
                }
                else
                {
                    await tx.RollbackAsync(ct).ConfigureAwait(false);
                    failure = Fail(403, "TASK_NOT_OWNED", "任务不归属本站点或状态不可失败");
                }
                break;
            }
            default:
                applied = true; status = "ok";
                break;
        }
        if (failure is not null) return failure;
        response["applied"] = applied; response["status"] = status;
        await using (var ins = conn.CreateCommand())
        {
            ins.CommandText = "INSERT INTO station_events(station_id, event_id, kind, received_at, applied, status, response) VALUES($s,$e,$k,$t,$a,$st,$resp)";
            ins.Parameters.AddWithValue("$s", stationId); ins.Parameters.AddWithValue("$e", eventId); ins.Parameters.AddWithValue("$k", kind);
            ins.Parameters.AddWithValue("$t", NowText()); ins.Parameters.AddWithValue("$a", applied ? 1 : 0); ins.Parameters.AddWithValue("$st", status); ins.Parameters.AddWithValue("$resp", response.ToJsonString());
            await ins.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        await using (var touch = conn.CreateCommand())
        {
            touch.CommandText = "UPDATE stations SET updated_at=$t WHERE id=$s"; touch.Parameters.AddWithValue("$t", NowText()); touch.Parameters.AddWithValue("$s", stationId);
            await touch.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        return Ok(response);
    }

    public async Task<ServiceResult> StateAsync(string stationId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(stationId)) return Fail(400, "CODE_INVALID", "缺少站点身份");
        await using var conn = await _factory.OpenAsync(readOnly: true, cancellationToken: ct).ConfigureAwait(false);
        var station = await LoadStationAsync(conn, stationId, ct).ConfigureAwait(false);
        if (station is null) return Fail(404, "STATION_NOT_FOUND", "站点未注册");
        var queue = await QueueRowsAsync(conn, station, ct).ConfigureAwait(false);
        JsonObject? current = null;
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT of1.id, of1.order_id, COALESCE(o.order_number,''), of1.file_name, COALESCE(of1.status,'') FROM order_files of1 JOIN orders o ON o.id=of1.order_id WHERE of1.status IN ('printing','accepted') AND of1.operator_client=$s ORDER BY of1.id LIMIT 1";
            cmd.Parameters.AddWithValue("$s", stationId);
            await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (await r.ReadAsync(ct).ConfigureAwait(false)) current = new JsonObject { ["task_id"] = Long(r, 0), ["order_id"] = Long(r, 1), ["order_number"] = Col(r, 2), ["file_name"] = Col(r, 3), ["status"] = Col(r, 4) };
        }
        return Ok(new JsonObject
        {
            ["success"] = true, ["station_id"] = stationId, ["station"] = StationJson(station), ["paused"] = station.Paused,
            ["status"] = station.Paused ? "paused" : current is not null ? "printing" : "idle", ["pause_mode"] = station.PauseMode, ["pause_reason"] = station.PauseReason,
            ["queue_depth"] = queue.Count, ["current_task"] = current, ["eta_seconds"] = null,
        });
    }

    public async Task<ServiceResult> PauseAsync(string stationId, JsonObject data, CancellationToken ct = default)
    {
        var mode = (data["mode"]?.ToString() ?? "soft").Trim().ToLowerInvariant();
        if (mode is not ("soft" or "hard")) return Fail(400, "CODE_INVALID", "mode 只能是 soft / hard");
        var reason = (data["reason"]?.ToString() ?? "").Trim(); if (reason.Length > 200) reason = reason[..200];
        await using var conn = await _factory.OpenAsync(cancellationToken: ct).ConfigureAwait(false);
        var station = await LoadStationAsync(conn, stationId, ct).ConfigureAwait(false);
        if (station is null) return Fail(404, "STATION_NOT_FOUND", "站点未注册");
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "UPDATE stations SET paused=1, pause_mode=$m, pause_reason=$r, updated_at=$t WHERE id=$s";
            cmd.Parameters.AddWithValue("$m", mode); cmd.Parameters.AddWithValue("$r", reason); cmd.Parameters.AddWithValue("$t", NowText()); cmd.Parameters.AddWithValue("$s", stationId);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        return Ok(new JsonObject { ["success"] = true, ["station_id"] = stationId, ["status"] = "paused", ["paused"] = true, ["pause_mode"] = mode, ["pause_reason"] = reason, ["message"] = mode == "hard" ? "站点已硬暂停" : "站点已软暂停" });
    }

    public async Task<ServiceResult> ResumeAsync(string stationId, CancellationToken ct = default)
    {
        await using var conn = await _factory.OpenAsync(cancellationToken: ct).ConfigureAwait(false);
        var station = await LoadStationAsync(conn, stationId, ct).ConfigureAwait(false);
        if (station is null) return Fail(404, "STATION_NOT_FOUND", "站点未注册");
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "UPDATE stations SET paused=0, pause_mode='', pause_reason='', updated_at=$t WHERE id=$s";
            cmd.Parameters.AddWithValue("$t", NowText()); cmd.Parameters.AddWithValue("$s", stationId);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        return Ok(new JsonObject { ["success"] = true, ["station_id"] = stationId, ["status"] = "idle", ["paused"] = false, ["message"] = "站点已恢复" });
    }

    private static async Task<List<JsonObject>> QueueRowsAsync(SqliteConnection conn, StationRow station, CancellationToken ct)
    {
        var list = new List<JsonObject>();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT of1.id, of1.order_id, COALESCE(o.order_number,''), of1.file_name, COALESCE(of1.copies,1), COALESCE(of1.duplex,'on'), COALESCE(o.duplex,'on'),
                   COALESCE(of1.page_count,1), COALESCE(of1.page_range,''), COALESCE(of1.status,''), COALESCE(of1.created_at,''), COALESCE(o.target_client,'')
            FROM order_files of1 JOIN orders o ON o.id=of1.order_id
            WHERE of1.status='queued' AND o.status IN ('queued','printing')
              AND (COALESCE(o.target_client,'')='' OR o.target_client=$s)
              AND NOT EXISTS (SELECT 1 FROM order_claims c WHERE c.order_file_id=of1.id)
            ORDER BY of1.id LIMIT 500
            """;
        cmd.Parameters.AddWithValue("$s", station.Id);
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            var duplex = Col(r, 5);
            var orderDuplex = Col(r, 6);
            // duplex=none 的站点不显示双面单（子任务或父单生效双面为 on 即过滤）
            if (station.Duplex == "none" && (duplex == "on" || orderDuplex == "on")) continue;
            list.Add(new JsonObject
            {
                ["task_id"] = Long(r, 0), ["order_id"] = Long(r, 1), ["order_number"] = Col(r, 2), ["file_name"] = Col(r, 3), ["copies"] = Long(r, 4),
                ["duplex"] = duplex, ["page_count"] = Long(r, 7), ["page_range"] = Col(r, 8), ["status"] = Col(r, 9), ["created_at"] = Col(r, 10), ["target_client_id"] = Col(r, 11),
            });
        }
        return list;
    }

    public async Task<ServiceResult> QueueAsync(string stationId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(stationId)) return Fail(400, "CODE_INVALID", "缺少站点身份");
        await using var conn = await _factory.OpenAsync(readOnly: true, cancellationToken: ct).ConfigureAwait(false);
        var station = await LoadStationAsync(conn, stationId, ct).ConfigureAwait(false);
        if (station is null) return Fail(404, "STATION_NOT_FOUND", "站点未注册");
        var rows = await QueueRowsAsync(conn, station, ct).ConfigureAwait(false);
        return Ok(new JsonObject
        {
            ["success"] = true, ["station_id"] = stationId, ["capabilities"] = new JsonObject { ["duplex"] = station.Duplex },
            ["queue"] = new JsonArray(rows.Select(r => (JsonNode?)r).ToArray()), ["count"] = rows.Count,
        });
    }
}
