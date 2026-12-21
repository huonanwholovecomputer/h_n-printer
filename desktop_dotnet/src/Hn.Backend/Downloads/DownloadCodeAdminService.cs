using System.Globalization;
using System.Text.Json.Nodes;
using Hn.Backend.Data;
using Hn.Backend.Devices;
using Hn.Backend.Users;
using Microsoft.Data.Sqlite;

namespace Hn.Backend.Downloads;

/// <summary>
/// 下载码管理（P4-F）：内部码/临时码列表、新建、轮换、续期、作废、删除（已使用只作废不删，硬规矩 10 留痕）、
/// 通道总闸 switch、令牌领取记录 grants。管理员 Bearer 鉴权由端点负责。
/// </summary>
public sealed class DownloadCodeAdminService
{
    private static readonly TimeSpan Beijing = TimeSpan.FromHours(8);
    private readonly SqliteConnectionFactory _factory;
    private readonly BackendOptions _options;
    private readonly IDownloadUrlSigner _signer;
    private readonly TimeProvider _clock;

    public DownloadCodeAdminService(SqliteConnectionFactory factory, BackendOptions options, IDownloadUrlSigner signer, TimeProvider? clock = null)
    { _factory = factory; _options = options; _signer = signer; _clock = clock ?? TimeProvider.System; }

    private DateTimeOffset Now => _clock.GetUtcNow().ToOffset(Beijing);
    private string NowText() => Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
    private static ServiceResult Fail(int status, string message, string? code = null)
    {
        var body = new JsonObject { ["success"] = false, ["message"] = message };
        if (code is not null) body["code"] = code;
        return new ServiceResult(status, body);
    }
    private static string Col(SqliteDataReader r, int i) => r.IsDBNull(i) ? "" : r.GetString(i);
    private static long Long(SqliteDataReader r, int i) => r.IsDBNull(i) ? 0 : r.GetInt64(i);
    public static string FormatCode(string raw) => raw.Length == 8 ? raw[..4] + "-" + raw[4..] : raw;

    private static JsonObject Item(SqliteDataReader r)
    {
        var code = Col(r, 1); var expiresAt = Col(r, 6); var maxUses = Long(r, 7); var used = Long(r, 8); var dbStatus = Col(r, 10);
        var nowText = DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        string computed;
        if (dbStatus == "revoked") computed = "revoked";
        else if (expiresAt.Length > 0 && string.CompareOrdinal(expiresAt, nowText) <= 0) computed = "expired";
        else if (maxUses > 0 && used >= maxUses) computed = "exhausted";
        else computed = "active";
        return new JsonObject
        {
            ["id"] = Long(r, 0), ["code"] = FormatCode(code), ["cdkey"] = code, ["family"] = Col(r, 2), ["note"] = Col(r, 3),
            ["permanent"] = Long(r, 4) != 0, ["created_at"] = Col(r, 5), ["expires_at"] = expiresAt, ["max_uses"] = maxUses, ["used_count"] = used,
            ["max_devices"] = Long(r, 9), ["device_count"] = Long(r, 11), ["status"] = computed, ["revoked_at"] = Col(r, 12),
            ["last_used_at"] = Col(r, 13), ["mode"] = Col(r, 14), ["grace_expires_at"] = Col(r, 15),
            ["remaining_uses"] = maxUses > 0 ? Math.Max(0, maxUses - used) : null,
        };
    }

    private const string ItemColumns = "id, code, family, note, permanent, created_at, expires_at, max_uses, used_count, max_devices, status, device_count, revoked_at, last_used_at, mode, grace_expires_at";

    private static async Task<JsonObject?> LoadItemAsync(SqliteConnection conn, long id, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT {ItemColumns} FROM download_codes WHERE id=$id"; cmd.Parameters.AddWithValue("$id", id);
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await r.ReadAsync(ct).ConfigureAwait(false) ? Item(r) : null;
    }

    private async Task<bool> ChannelEnabledAsync(SqliteConnection conn, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand(); cmd.CommandText = "SELECT value FROM app_flags WHERE key='dl_channel_enabled'";
        var raw = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) as string;
        if (raw is null) return _options.DownloadChannelEnabled;
        return raw.Trim().ToLowerInvariant() is "1" or "true" or "yes" or "on";
    }

    private async Task<long> UsedTodayAsync(SqliteConnection conn, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM download_grants WHERE created_at>=$t";
        cmd.Parameters.AddWithValue("$t", Now.ToString("yyyy-MM-dd 00:00:00", CultureInfo.InvariantCulture));
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false), CultureInfo.InvariantCulture);
    }

    private bool CosReady => _options.DownloadCosReady && _signer is not NullDownloadUrlSigner;

    public async Task<ServiceResult> ListAsync(CancellationToken ct = default)
    {
        await using var conn = await _factory.OpenAsync(readOnly: true, cancellationToken: ct).ConfigureAwait(false);
        var codes = new JsonArray();
        string current = "";
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = $"SELECT {ItemColumns} FROM download_codes ORDER BY (status='active') DESC, id DESC LIMIT 100";
            await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false))
            {
                var item = Item(r);
                codes.Add(item);
                if (current.Length == 0 && item["family"]!.GetValue<string>() == "internal" && item["status"]!.GetValue<string>() == "active") current = item["cdkey"]!.GetValue<string>();
            }
        }
        var enabled = await ChannelEnabledAsync(conn, ct).ConfigureAwait(false);
        return new ServiceResult(200, new JsonObject
        {
            ["success"] = true, ["message"] = "ok", ["codes"] = codes, ["current"] = current, ["channel"] = "cos", ["enabled"] = enabled,
            ["cos_ready"] = CosReady, ["daily_quota"] = _options.DownloadDailyQuota, ["used_today"] = await UsedTodayAsync(conn, ct).ConfigureAwait(false),
            ["github_url"] = _options.DownloadGithubUrl, ["object_template"] = "updates/{version}",
        });
    }

    private static int? IntOrNull(JsonObject data, string key)
    {
        if (!data.TryGetPropertyValue(key, out var node) || node is null) return null;
        var raw = node.ToJsonString().Trim('"').Trim();
        return int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : null;
    }

    private static bool? BoolOrNull(JsonNode? node)
    {
        if (node is null) return null;
        var text = node.ToJsonString().Trim('"').Trim().ToLowerInvariant();
        return text switch { "true" or "1" or "yes" or "on" => true, "false" or "0" or "no" or "off" => false, _ => null };
    }

    private async Task<string> UniqueCodeAsync(SqliteConnection conn, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 20; attempt++)
        {
            var code = DeviceRegistryService.GenerateCode();
            await using var q = conn.CreateCommand(); q.CommandText = "SELECT 1 FROM download_codes WHERE code=$c"; q.Parameters.AddWithValue("$c", code);
            if (await q.ExecuteScalarAsync(ct).ConfigureAwait(false) is null) return code;
        }
        throw new InvalidOperationException("无法生成唯一下载码");
    }

    public async Task<ServiceResult> CreateAsync(JsonObject data, CancellationToken ct = default)
    {
        var family = (data["family"]?.ToString() ?? "temp").Trim().ToLowerInvariant();
        if (family is not ("temp" or "internal")) family = "temp";
        var note = (data["note"]?.ToString() ?? "").Trim(); if (note.Length > 200) note = note[..200];
        var permanent = BoolOrNull(data["permanent"]) ?? (family == "internal");
        var days = IntOrNull(data, "days"); var hours = IntOrNull(data, "hours"); var grace = IntOrNull(data, "grace_hours");
        if (days is < 1 or > 3650 || hours is < 1 or > 87600) return Fail(400, "days/hours 超出范围");
        if (grace is < 0 or > 720) return Fail(400, "grace_hours 超出范围");
        var maxUses = IntOrNull(data, "max_uses") ?? 0; var maxDevices = IntOrNull(data, "max_devices") ?? 0;
        if (maxUses < 0 || maxUses > 10_000_000) return Fail(400, "max_uses 不合法");
        if (maxDevices < 0 || maxDevices > 10_000) return Fail(400, "max_devices 不合法");
        var now = Now; var nowText = NowText();
        string expiresAt = "";
        if (!permanent)
        {
            var expire = now.AddHours(hours ?? (days ?? (family == "internal" ? 30 : 1)) * (hours.HasValue ? 1 : 24));
            expiresAt = expire.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        }
        await using var conn = await _factory.OpenAsync(cancellationToken: ct).ConfigureAwait(false);
        var code = await UniqueCodeAsync(conn, ct).ConfigureAwait(false);
        await using var tx = conn.BeginTransaction(deferred: false);
        if (family == "internal")
        {
            await using var rev = conn.CreateCommand();
            rev.Transaction = tx; rev.CommandText = "UPDATE download_codes SET status='revoked', revoked_at=$t WHERE family='internal' AND status='active'";
            rev.Parameters.AddWithValue("$t", nowText); await rev.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        long id;
        await using (var ins = conn.CreateCommand())
        {
            ins.Transaction = tx;
            ins.CommandText = "INSERT INTO download_codes(code, family, note, permanent, created_at, expires_at, max_uses, used_count, max_devices, device_count, status, mode) VALUES($c,$fam,$note,$perm,$t,$e,$mu,0,$md,0,'active',$mode); SELECT last_insert_rowid();";
            ins.Parameters.AddWithValue("$c", code); ins.Parameters.AddWithValue("$fam", family); ins.Parameters.AddWithValue("$note", note);
            ins.Parameters.AddWithValue("$perm", permanent ? 1 : 0); ins.Parameters.AddWithValue("$t", nowText); ins.Parameters.AddWithValue("$e", expiresAt);
            ins.Parameters.AddWithValue("$mu", maxUses); ins.Parameters.AddWithValue("$md", maxDevices); ins.Parameters.AddWithValue("$mode", family == "internal" ? "periodic" : "temp");
            id = Convert.ToInt64(await ins.ExecuteScalarAsync(ct).ConfigureAwait(false), CultureInfo.InvariantCulture);
        }
        await tx.CommitAsync(ct).ConfigureAwait(false);
        var item = await LoadItemAsync(conn, id, ct).ConfigureAwait(false);
        return new ServiceResult(200, new JsonObject { ["success"] = true, ["message"] = "创建成功", ["code"] = FormatCode(code), ["cdkey"] = code, ["item"] = item });
    }

    public async Task<ServiceResult> RotateAsync(long id, JsonObject data, CancellationToken ct = default)
    {
        await using var conn = await _factory.OpenAsync(cancellationToken: ct).ConfigureAwait(false);
        string family = "", note = "", oldExpires = ""; long maxUses = 0, maxDevices = 0; var oldPermanent = false;
        await using (var q = conn.CreateCommand())
        {
            q.CommandText = "SELECT family, note, expires_at, max_uses, max_devices, permanent FROM download_codes WHERE id=$id"; q.Parameters.AddWithValue("$id", id);
            await using var r = await q.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (!await r.ReadAsync(ct).ConfigureAwait(false)) return Fail(404, "下载码不存在");
            family = Col(r, 0); note = Col(r, 1); oldExpires = Col(r, 2); maxUses = Long(r, 3); maxDevices = Long(r, 4); oldPermanent = Long(r, 5) != 0;
        }
        var days = IntOrNull(data, "days"); var grace = IntOrNull(data, "grace_hours");
        if (days is < 1 or > 3650) return Fail(400, "days 超出范围");
        if (grace is < 0 or > 720) return Fail(400, "grace_hours 超出范围");
        var now = Now; var nowText = NowText();
        var newCode = await UniqueCodeAsync(conn, ct).ConfigureAwait(false);
        await using var tx = conn.BeginTransaction(deferred: false);
        await using (var old = conn.CreateCommand())
        {
            old.Transaction = tx;
            if (family == "internal")
            {
                // 内部码：轮换 + 过渡期（旧码在 grace 小时内仍可下载）
                var graceHours = grace ?? (_options.DownloadTokenTtlSeconds > 0 ? 24 : 24);
                old.CommandText = "UPDATE download_codes SET expires_at=$e, status='active', grace_expires_at=$e WHERE id=$id";
                old.Parameters.AddWithValue("$e", now.AddHours(graceHours).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
            }
            else
            {
                old.CommandText = "UPDATE download_codes SET status='revoked', revoked_at=$t WHERE id=$id";
                old.Parameters.AddWithValue("$t", nowText);
            }
            old.Parameters.AddWithValue("$id", id);
            await old.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        var newPermanent = family == "internal" || oldPermanent;
        var newExpires = family == "internal" || oldPermanent ? "" : (oldExpires.Length > 0 && oldExpires.CompareTo(nowText) > 0 ? oldExpires : now.AddDays(days ?? 1).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
        long newId;
        await using (var ins = conn.CreateCommand())
        {
            ins.Transaction = tx;
            ins.CommandText = "INSERT INTO download_codes(code, family, note, permanent, created_at, expires_at, max_uses, used_count, max_devices, device_count, status, mode) VALUES($c,$fam,$note,$perm,$t,$e,$mu,0,$md,0,'active',$mode); SELECT last_insert_rowid();";
            ins.Parameters.AddWithValue("$c", newCode); ins.Parameters.AddWithValue("$fam", family); ins.Parameters.AddWithValue("$note", note);
            ins.Parameters.AddWithValue("$perm", newPermanent ? 1 : 0); ins.Parameters.AddWithValue("$t", nowText); ins.Parameters.AddWithValue("$e", newExpires);
            ins.Parameters.AddWithValue("$mu", maxUses); ins.Parameters.AddWithValue("$md", maxDevices); ins.Parameters.AddWithValue("$mode", family == "internal" ? "periodic" : "temp");
            newId = Convert.ToInt64(await ins.ExecuteScalarAsync(ct).ConfigureAwait(false), CultureInfo.InvariantCulture);
        }
        await tx.CommitAsync(ct).ConfigureAwait(false);
        var item = await LoadItemAsync(conn, newId, ct).ConfigureAwait(false);
        return new ServiceResult(200, new JsonObject { ["success"] = true, ["message"] = family == "internal" ? "内部码已轮换（旧码进入过渡期）" : "已更换并作废旧码", ["code"] = FormatCode(newCode), ["cdkey"] = newCode, ["item"] = item });
    }

    public async Task<ServiceResult> ExtendAsync(long id, JsonObject data, CancellationToken ct = default)
    {
        var hours = IntOrNull(data, "hours") ?? 0; var days = IntOrNull(data, "days") ?? 0;
        if (hours < 0 || days < 0 || (hours == 0 && days == 0)) return Fail(400, "请提供 hours 或 days（正数）");
        if (hours > 87600 || days > 3650) return Fail(400, "续期时长超出范围");
        await using var conn = await _factory.OpenAsync(cancellationToken: ct).ConfigureAwait(false);
        string expiresAt, status; var permanent = false;
        await using (var q = conn.CreateCommand())
        {
            q.CommandText = "SELECT expires_at, status, permanent FROM download_codes WHERE id=$id"; q.Parameters.AddWithValue("$id", id);
            await using var r = await q.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (!await r.ReadAsync(ct).ConfigureAwait(false)) return Fail(404, "下载码不存在");
            expiresAt = Col(r, 0); status = Col(r, 1); permanent = Long(r, 2) != 0;
        }
        if (status == "revoked") return Fail(409, "已作废的下载码不能续期");
        var now = Now;
        DateTime baseTime;
        if (permanent && expiresAt.Length == 0) return Fail(400, "永久码无需续期");
        if (!DateTime.TryParseExact(expiresAt, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var old) || old <= now.DateTime) baseTime = now.DateTime;
        else baseTime = old;
        var updated = baseTime.AddHours(hours + days * 24).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        await using (var upd = conn.CreateCommand())
        {
            upd.CommandText = "UPDATE download_codes SET expires_at=$e, permanent=0 WHERE id=$id"; upd.Parameters.AddWithValue("$e", updated); upd.Parameters.AddWithValue("$id", id);
            await upd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        var item = await LoadItemAsync(conn, id, ct).ConfigureAwait(false);
        return new ServiceResult(200, new JsonObject { ["success"] = true, ["message"] = "已续期", ["item"] = item });
    }

    public async Task<ServiceResult> RevokeAsync(long id, CancellationToken ct = default)
    {
        await using var conn = await _factory.OpenAsync(cancellationToken: ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE download_codes SET status='revoked', revoked_at=CASE WHEN revoked_at='' THEN $t ELSE revoked_at END WHERE id=$id";
        cmd.Parameters.AddWithValue("$t", NowText()); cmd.Parameters.AddWithValue("$id", id);
        if (await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 0) return Fail(404, "下载码不存在");
        return new ServiceResult(200, new JsonObject { ["success"] = true, ["message"] = "已作废（记录保留）", ["id"] = id, ["status"] = "revoked" });
    }

    /// <summary>删除气流码：已使用过的只作废、不删除（分发记录必须留痕）。</summary>
    public async Task<ServiceResult> DeleteAsync(long id, CancellationToken ct = default)
    {
        await using var conn = await _factory.OpenAsync(cancellationToken: ct).ConfigureAwait(false);
        long used, grants;
        await using (var q = conn.CreateCommand())
        {
            q.CommandText = "SELECT COALESCE(used_count,0), (SELECT COUNT(*) FROM download_grants WHERE code_id=download_codes.id) FROM download_codes WHERE id=$id";
            q.Parameters.AddWithValue("$id", id);
            await using var r = await q.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (!await r.ReadAsync(ct).ConfigureAwait(false)) return Fail(404, "下载码不存在");
            used = Long(r, 0); grants = Long(r, 1);
        }
        if (used > 0 || grants > 0)
        {
            await using var rev = conn.CreateCommand();
            rev.CommandText = "UPDATE download_codes SET status='revoked', revoked_at=CASE WHEN revoked_at='' THEN $t ELSE revoked_at END WHERE id=$id";
            rev.Parameters.AddWithValue("$t", NowText()); rev.Parameters.AddWithValue("$id", id);
            await rev.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            return new ServiceResult(200, new JsonObject { ["success"] = true, ["message"] = "该下载码已使用过，已作废并保留记录（不删除）", ["deleted"] = false, ["revoked"] = true, ["id"] = id });
        }
        await using var del = conn.CreateCommand();
        del.CommandText = "DELETE FROM download_codes WHERE id=$id AND used_count=0 AND NOT EXISTS (SELECT 1 FROM download_grants WHERE code_id=download_codes.id)";
        del.Parameters.AddWithValue("$id", id);
        var changed = await del.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        if (changed == 0) return Fail(409, "下载码已被使用，无法删除");
        return new ServiceResult(200, new JsonObject { ["success"] = true, ["message"] = "已删除", ["deleted"] = true, ["revoked"] = false, ["id"] = id });
    }

    public async Task<ServiceResult> SwitchAsync(JsonObject data, CancellationToken ct = default)
    {
        var enabled = BoolOrNull(data["enabled"]);
        if (enabled is null) return Fail(400, "enabled 必须是 true 或 false");
        await using var conn = await _factory.OpenAsync(cancellationToken: ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "INSERT INTO app_flags(key, value, updated_at) VALUES('dl_channel_enabled',$v,$t) ON CONFLICT(key) DO UPDATE SET value=excluded.value, updated_at=excluded.updated_at";
        cmd.Parameters.AddWithValue("$v", enabled.Value ? "1" : "0"); cmd.Parameters.AddWithValue("$t", NowText());
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        return new ServiceResult(200, new JsonObject { ["success"] = true, ["message"] = enabled.Value ? "下载通道已开启" : "下载通道已关闭（仅走 GitHub Release）", ["enabled"] = enabled.Value });
    }

    public async Task<ServiceResult> GrantsAsync(string? limitRaw, CancellationToken ct = default)
    {
        var limit = 50;
        if (!string.IsNullOrWhiteSpace(limitRaw) && !int.TryParse(limitRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out limit)) return Fail(400, "limit 必须是整数");
        limit = Math.Clamp(limit, 1, 500);
        await using var conn = await _factory.OpenAsync(readOnly: true, cancellationToken: ct).ConfigureAwait(false);
        var items = new JsonArray();
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT g.id, g.code_id, COALESCE(c.code,''), COALESCE(g.version,''), COALESCE(g.hwid,''), COALESCE(g.created_at,''), COALESCE(g.expires_at,''), COALESCE(g.hit_count,0), COALESCE(g.consumed_at,''), COALESCE(c.status,'') FROM download_grants g LEFT JOIN download_codes c ON c.id=g.code_id ORDER BY g.id DESC LIMIT $l";
            cmd.Parameters.AddWithValue("$l", limit);
            await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false))
                items.Add(new JsonObject
                {
                    ["id"] = Long(r, 0), ["code_id"] = Long(r, 1), ["code"] = FormatCode(Col(r, 2)), ["version"] = Col(r, 3), ["hwid"] = Col(r, 4),
                    ["created_at"] = Col(r, 5), ["expires_at"] = Col(r, 6), ["hit_count"] = Long(r, 7), ["consumed_at"] = Col(r, 8),
                    ["used"] = Col(r, 8).Length > 0, ["code_status"] = Col(r, 9),
                });
        }
        return new ServiceResult(200, new JsonObject { ["success"] = true, ["message"] = "ok", ["items"] = items, ["used_today"] = await UsedTodayAsync(conn, ct).ConfigureAwait(false), ["daily_quota"] = _options.DownloadDailyQuota });
    }
}
