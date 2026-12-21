using System.Globalization;
using System.Text.Json.Nodes;
using Hn.Backend.Data;
using Hn.Backend.Users;
using Microsoft.Data.Sqlite;

namespace Hn.Backend.Files;

/// <summary>
/// 文件访问审计（对齐 file_audit.py）：只追加不改写；只记 file_id/扩展名，绝不记原文件名/绝对路径；
/// record 为 fail-open（写失败吞掉，不影响业务），query/stats 只读。SQLite 承载（同一 WAL 库）。
/// </summary>
public sealed class FileAuditService
{
    private readonly SqliteConnectionFactory _factory;
    private readonly TimeProvider _clock;

    public FileAuditService(SqliteConnectionFactory factory, TimeProvider? clock = null)
    {
        _factory = factory;
        _clock = clock ?? TimeProvider.System;
    }

    private string NowIso() => _clock.GetUtcNow().ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-ddTHH:mm:ss+08:00", CultureInfo.InvariantCulture);

    public async Task<bool> RecordAsync(string action, string result, string fileId = "", string openid = "", string actor = "",
        string ext = "", int? count = null, string ip = "", CancellationToken ct = default)
    {
        try
        {
            await using var conn = await _factory.OpenAsync(cancellationToken: ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO file_audit(ts, action, result, file_id, openid, actor, task_id, ip, ext, count)
                VALUES($ts,$a,$r,$f,$o,$ac,NULL,$ip,$e,$c)
                """;
            cmd.Parameters.AddWithValue("$ts", NowIso());
            cmd.Parameters.AddWithValue("$a", Clip(action, 32));
            cmd.Parameters.AddWithValue("$r", Clip(result, 16));
            cmd.Parameters.AddWithValue("$f", Clip(fileId, 64));
            cmd.Parameters.AddWithValue("$o", Clip(openid, 128));
            cmd.Parameters.AddWithValue("$ac", Clip(actor, 32));
            cmd.Parameters.AddWithValue("$ip", Clip(ip, 64));
            cmd.Parameters.AddWithValue("$e", SafeExt(ext));
            cmd.Parameters.AddWithValue("$c", (object?)count ?? DBNull.Value);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            return true;
        }
        catch (Exception exception) when (exception is SqliteException or InvalidOperationException or ArgumentException)
        {
            return false;
        }
    }

    private static string Clip(string? value, int max)
    {
        var text = (value ?? "").Trim();
        return text.Length <= max ? text : text[..max];
    }

    private static string SafeExt(string? ext)
    {
        var raw = (ext ?? "").Trim().ToLowerInvariant();
        if (raw.Length == 0) return "";
        if (!raw.StartsWith('.')) raw = "." + raw;
        if (raw.Length > 16) return "";
        return raw.Skip(1).All(c => char.IsAsciiLetterOrDigit(c)) ? raw : "";
    }

    private static DateTimeOffset? ParseBound(string? raw, bool endOfDay)
    {
        var text = (raw ?? "").Trim();
        if (text.Length == 0) return null;
        var zone = TimeSpan.FromHours(8);
        if (DateTime.TryParseExact(text, new[] { "yyyy-MM-dd", "yyyy-MM-dd HH:mm:ss", "yyyy-MM-dd HH:mm" },
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
        {
            var at = new DateTimeOffset(DateTime.SpecifyKind(parsed, DateTimeKind.Unspecified), zone);
            return endOfDay && text.Length == 10 ? at.AddDays(1).AddSeconds(-1) : at;
        }
        if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var iso))
            return iso;
        throw new FormatException("bad time");
    }

    public async Task<ServiceResult> QueryAsync(string? fileId, string? openid, string? action, string? result,
        string? since, string? until, int limit, bool stats, CancellationToken ct = default)
    {
        limit = Math.Clamp(limit, 1, 500);
        DateTimeOffset? sinceAt, untilAt;
        try
        {
            sinceAt = ParseBound(since, false);
            untilAt = ParseBound(until, true);
        }
        catch (FormatException)
        {
            return Error(400, "时间参数格式不合法（支持 ISO8601 / YYYY-MM-DD[ HH:MM:SS]）");
        }
        var where = new List<string>();
        var filters = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["file_id"] = (fileId ?? "").Trim(), ["openid"] = (openid ?? "").Trim(),
            ["action"] = (action ?? "").Trim(), ["result"] = (result ?? "").Trim(),
        };
        await using var conn = await _factory.OpenAsync(readOnly: true, cancellationToken: ct).ConfigureAwait(false);
        var entries = new JsonArray();
        await using (var cmd = conn.CreateCommand())
        {
            foreach (var kv in filters.Where(kv => kv.Value!.Length > 0))
            {
                where.Add($"{kv.Key}=${kv.Key}");
                cmd.Parameters.AddWithValue("$" + kv.Key, kv.Value);
            }
            cmd.CommandText = "SELECT ts, action, result, file_id, openid, actor, task_id, ip, ext, count FROM file_audit" +
                (where.Count > 0 ? " WHERE " + string.Join(" AND ", where) : "") + " ORDER BY id DESC";
            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var ts = reader.GetString(0);
                if (!InRange(ts, sinceAt, untilAt)) continue;
                var item = new JsonObject
                {
                    ["ts"] = ts, ["action"] = reader.GetString(1), ["result"] = reader.GetString(2),
                    ["file_id"] = reader.GetString(3), ["openid"] = reader.GetString(4), ["actor"] = reader.GetString(5),
                    ["task_id"] = reader.IsDBNull(6) ? null : reader.GetInt32(6), ["ip"] = reader.GetString(7),
                    ["ext"] = reader.GetString(8), ["count"] = reader.IsDBNull(9) ? null : reader.GetInt32(9),
                };
                entries.Add(item);
                if (entries.Count >= limit) break;
            }
        }
        var body = new JsonObject { ["success"] = true, ["entries"] = entries, ["count"] = entries.Count };
        if (stats)
        {
            var statsObj = await StatsAsync(sinceAt, untilAt, ct).ConfigureAwait(false);
            body["stats"] = statsObj;
        }
        return new ServiceResult(200, body);
    }

    private static bool InRange(string ts, DateTimeOffset? since, DateTimeOffset? until)
    {
        if (since is null && until is null) return true;
        if (!DateTimeOffset.TryParse(ts, CultureInfo.InvariantCulture, DateTimeStyles.None, out var at)) return false;
        if (since is not null && at < since) return false;
        if (until is not null && at > until) return false;
        return true;
    }

    private async Task<JsonObject> StatsAsync(DateTimeOffset? since, DateTimeOffset? until, CancellationToken ct)
    {
        var byAction = new JsonObject();
        var byResult = new JsonObject();
        var lines = 0; var denied = 0;
        var days = new HashSet<string>(StringComparer.Ordinal);
        await using var conn = await _factory.OpenAsync(readOnly: true, cancellationToken: ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT ts, action, result FROM file_audit ORDER BY id DESC";
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var ts = reader.GetString(0);
            if (!InRange(ts, since, until)) continue;
            lines++;
            days.Add(ts.Length >= 10 ? ts[..10] : ts);
            var action = reader.GetString(1); var result = reader.GetString(2);
            if (action.Length > 0) byAction[action] = (int)(byAction[action] ?? 0) + 1;
            if (result.Length > 0) byResult[result] = (int)(byResult[result] ?? 0) + 1;
            if (result == "denied") denied++;
        }
        return new JsonObject { ["files"] = days.Count, ["lines"] = lines, ["by_action"] = byAction, ["by_result"] = byResult, ["denied"] = denied };
    }

    private static ServiceResult Error(int status, string message) => new(status, new JsonObject { ["success"] = false, ["message"] = message });
}
