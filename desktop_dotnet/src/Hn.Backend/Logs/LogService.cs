using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Hn.Backend.Data;
using Hn.Backend.Users;
using Microsoft.Data.Sqlite;

namespace Hn.Backend.Logs;

/// <summary>P4-F 日志：前端/设备上报、后端拉取、按设备汇总、日志设备下拉、48KB 分片浏览（持久化在 app_logs；无 SocketIO 实时拉取）。</summary>
public sealed class LogService
{
    private static readonly TimeSpan Beijing = TimeSpan.FromHours(8);
    private static readonly string[] Levels = { "debug", "info", "warn", "warning", "error" };
    private readonly SqliteConnectionFactory _factory;
    private readonly TimeProvider _clock;

    public LogService(SqliteConnectionFactory factory, TimeProvider? clock = null)
    { _factory = factory; _clock = clock ?? TimeProvider.System; }

    private DateTimeOffset Now => _clock.GetUtcNow().ToOffset(Beijing);
    private string NowText() => Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
    private static ServiceResult Fail(int status, string message) => new(status, new JsonObject { ["success"] = false, ["message"] = message });
    private static string Col(SqliteDataReader r, int i) => r.IsDBNull(i) ? "" : r.GetString(i);

    public async Task<ServiceResult> ReportAsync(JsonObject data, string defaultSource, string clientId, string openId, CancellationToken ct = default)
    {
        var level = (data["level"]?.ToString() ?? "info").Trim().ToLowerInvariant();
        if (level == "warning") level = "warn";
        if (!Levels.Contains(level)) return Fail(400, "level 不合法（debug/info/warn/error）");
        var message = (data["message"]?.ToString() ?? "").Trim();
        if (message.Length == 0) return Fail(400, "message 不能为空");
        if (message.Length > 4000) message = message[..4000];
        var source = (data["source"]?.ToString() ?? defaultSource).Trim().ToLowerInvariant();
        if (source is not ("backend" or "frontend" or "device" or "app" or "report")) source = defaultSource;
        await using var conn = await _factory.OpenAsync(cancellationToken: ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "INSERT INTO app_logs(at, level, message, source, client_id, openid) VALUES($t,$l,$m,$s,$c,$o)";
        cmd.Parameters.AddWithValue("$t", NowText()); cmd.Parameters.AddWithValue("$l", level); cmd.Parameters.AddWithValue("$m", message);
        cmd.Parameters.AddWithValue("$s", source); cmd.Parameters.AddWithValue("$c", clientId); cmd.Parameters.AddWithValue("$o", openId);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        return new ServiceResult(200, new JsonObject { ["success"] = true, ["message"] = "日志已记录" });
    }

    public async Task<ServiceResult> FetchAsync(string? typeRaw, string? tailRaw, CancellationToken ct = default)
    {
        var type = (typeRaw ?? "").Trim().ToLowerInvariant();
        if (type.Length == 0) type = "backend";
        if (type is not ("backend" or "server" or "frontend" or "device" or "app" or "all" or "report")) return Fail(400, "不支持的日志类型（支持 backend/server/frontend/device/all）");
        var tail = 200;
        if (!string.IsNullOrWhiteSpace(tailRaw) && (!int.TryParse(tailRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out tail) || tail <= 0)) return Fail(400, "tail 必须是正整数");
        tail = Math.Clamp(tail, 1, 2000);
        await using var conn = await _factory.OpenAsync(readOnly: true, cancellationToken: ct).ConfigureAwait(false);
        var lines = new List<string>();
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = type switch
            {
                "backend" or "server" or "app" => "SELECT at, level, source, message, client_id FROM app_logs WHERE source IN ('backend','server') ORDER BY id DESC LIMIT $l",
                "frontend" => "SELECT at, level, source, message, client_id FROM app_logs WHERE source IN ('frontend','report') ORDER BY id DESC LIMIT $l",
                "device" => "SELECT at, level, source, message, client_id FROM app_logs WHERE source='device' ORDER BY id DESC LIMIT $l",
                _ => "SELECT at, level, source, message, client_id FROM app_logs ORDER BY id DESC LIMIT $l",
            };
            cmd.Parameters.AddWithValue("$l", tail);
            await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false))
            {
                var cid = Col(r, 4);
                lines.Add($"[{Col(r, 0)}] [{Col(r, 1).ToUpperInvariant()}] [{Col(r, 2)}{(cid.Length > 0 ? ":" + cid : "")}] {Col(r, 3)}");
            }
        }
        lines.Reverse();
        var content = string.Join("\n", lines);
        var bytes = Encoding.UTF8.GetByteCount(content);
        return new ServiceResult(200, new JsonObject { ["success"] = true, ["message"] = "ok", ["size"] = bytes, ["content"] = content, ["source"] = type });
    }

    public async Task<ServiceResult> CollectAllAsync(string? timeoutRaw, CancellationToken ct = default)
    {
        var timeout = 3;
        if (!string.IsNullOrWhiteSpace(timeoutRaw) && int.TryParse(timeoutRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var t)) timeout = Math.Clamp(t, 1, 15);
        await using var conn = await _factory.OpenAsync(readOnly: true, cancellationToken: ct).ConfigureAwait(false);
        var logs = new JsonObject(); var collected = 0;
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT client_id, at, level, message FROM app_logs WHERE source='device' ORDER BY id DESC LIMIT 200";
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            var cid = Col(r, 0); var line = $"[{Col(r, 1)}] [{Col(r, 2).ToUpperInvariant()}] {Col(r, 3)}";
            var existing = logs[cid]?.GetValue<string>() ?? "";
            logs[cid] = existing.Length == 0 ? line : existing + "\n" + line;
            collected++;
        }
        return new ServiceResult(200, new JsonObject { ["success"] = true, ["message"] = $"已汇总 {collected} 条设备日志（实时拉取协议留待 socket 对端）", ["logs"] = logs, ["collected"] = collected, ["timeout"] = timeout });
    }

    public async Task<ServiceResult> DevicesAsync(CancellationToken ct = default)
    {
        await using var conn = await _factory.OpenAsync(readOnly: true, cancellationToken: ct).ConfigureAwait(false);
        var cutoff = Now.AddSeconds(-120).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        var devices = new JsonArray();
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT client_id, COALESCE(device_name,''), COALESCE(last_seen,''), COALESCE(sched_proto,0) FROM devices WHERE deleted_at='' ORDER BY client_id";
            await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false))
                devices.Add(new JsonObject { ["client_id"] = Col(r, 0), ["device_name"] = Col(r, 1).Length > 0 ? Col(r, 1) : Col(r, 0), ["online"] = Col(r, 2).Length > 0 && string.CompareOrdinal(Col(r, 2), cutoff) >= 0, ["sched_proto"] = r.GetInt64(3) });
        }
        return new ServiceResult(200, new JsonObject { ["success"] = true, ["message"] = "ok", ["devices"] = devices, ["proto"] = new JsonObject { ["log"] = 2, ["sched"] = 1 } });
    }

    private static async Task<string?> BuildDeviceLogAsync(SqliteConnection conn, string clientId, string name, CancellationToken ct)
    {
        if (name.Length == 0) return null;
        if (name is not ("device.log" or "backend.log")) return null;
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = name == "backend.log"
            ? "SELECT at, level, message FROM app_logs WHERE source IN ('backend','server') ORDER BY id"
            : "SELECT at, level, message FROM app_logs WHERE source='device' AND client_id=$c ORDER BY id";
        cmd.Parameters.AddWithValue("$c", clientId);
        var sb = new StringBuilder();
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false)) sb.Append('[').Append(Col(r, 0)).Append("] [").Append(Col(r, 1).ToUpperInvariant()).Append("] ").Append(Col(r, 2)).Append('\n');
        return sb.ToString();
    }

    public async Task<ServiceResult> BrowseAsync(JsonObject data, CancellationToken ct = default)
    {
        var clientId = (data["client_id"]?.ToString() ?? "").Trim();
        if (clientId.Length == 0) return Fail(400, "缺少 client_id");
        var action = (data["action"]?.ToString() ?? "list").Trim().ToLowerInvariant();
        await using var conn = await _factory.OpenAsync(readOnly: true, cancellationToken: ct).ConfigureAwait(false);
        if (action == "list")
        {
            var files = new JsonArray();
            foreach (var name in new[] { "device.log", "backend.log" })
            {
                var content = await BuildDeviceLogAsync(conn, clientId, name, ct).ConfigureAwait(false) ?? "";
                var size = Encoding.UTF8.GetByteCount(content);
                if (size > 0) files.Add(new JsonObject { ["name"] = name, ["size"] = size });
            }
            return new ServiceResult(200, new JsonObject { ["success"] = true, ["message"] = "ok", ["client_id"] = clientId, ["files"] = files, ["proto"] = 2 });
        }
        if (action != "read") return Fail(400, "action 只支持 list / read");
        var fileName = (data["name"]?.ToString() ?? "").Trim();
        if (fileName.Length == 0 || fileName.Contains("..", StringComparison.Ordinal) || fileName.IndexOfAny(new[] { '/', '\\', ':' }) >= 0)
            return Fail(400, "文件名不合法");
        var offset = 0;
        if (data["offset"] is not null && (!int.TryParse(data["offset"]!.ToJsonString().Trim('"'), NumberStyles.Integer, CultureInfo.InvariantCulture, out offset) || offset < 0)) return Fail(400, "offset 必须是非负整数");
        var maxBytes = 48 * 1024;
        if (data["max_bytes"] is not null && int.TryParse(data["max_bytes"]!.ToJsonString().Trim('"'), NumberStyles.Integer, CultureInfo.InvariantCulture, out var mb)) maxBytes = Math.Clamp(mb, 1, 48 * 1024);
        var full = await BuildDeviceLogAsync(conn, clientId, fileName, ct).ConfigureAwait(false);
        if (full is null) return Fail(404, "日志文件不存在");
        var bytes = Encoding.UTF8.GetBytes(full);
        if (offset > bytes.Length) offset = bytes.Length;
        var count = Math.Min(maxBytes, bytes.Length - offset);
        var slice = new byte[count];
        Array.Copy(bytes, offset, slice, 0, count);
        var next = offset + count;
        var eof = next >= bytes.Length;
        return new ServiceResult(200, new JsonObject
        {
            ["success"] = true, ["message"] = "ok", ["client_id"] = clientId, ["name"] = fileName, ["offset"] = offset, ["next_offset"] = next,
            ["eof"] = eof, ["size"] = bytes.Length, ["bytes"] = count, ["content"] = Encoding.UTF8.GetString(slice), ["truncated"] = !eof, ["proto"] = 2,
        });
    }
}
