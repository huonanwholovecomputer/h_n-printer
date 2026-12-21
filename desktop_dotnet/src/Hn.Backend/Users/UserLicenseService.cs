using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Hn.Backend.Auth;
using Hn.Backend.Data;
using Hn.Contracts.Json;
using Microsoft.Data.Sqlite;

namespace Hn.Backend.Users;

public sealed record ServiceResult(int Status, JsonObject Body)
{
    public static ServiceResult Ok(JsonObject body) => new(200, body);
    public static ServiceResult Fail(int status, string message, string? code = null)
    {
        var b = new JsonObject { ["success"] = false, ["message"] = message };
        if (!string.IsNullOrEmpty(code)) b["code"] = code;
        return new ServiceResult(status, b);
    }
}

/// <summary>
/// 鉴权/用户/许可域 SQLite 业务：所有密钥与授权记录只增不硬删（硬规矩 10）。
/// 已使用（含过期/归档/完成）许可密钥永久保留；临时用户移除写 users.removed_* + user_removal_records；
/// 管理员移除若无历史密钥补 ARCHIVED 归档记录，确保历史授权用户可查。
/// </summary>
public sealed class UserLicenseService
{
    public const int BindDeviceLimit = 3;
    public const int BindUnusedLimit = 3;
    private const string KeyAlphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789";
    private readonly SqliteConnectionFactory _factory;
    private readonly BackendOptions _options;
    private readonly LoginTokenService _tokens;
    private readonly AuthService _auth;
    private readonly ILogger<UserLicenseService> _logger;

    public UserLicenseService(SqliteConnectionFactory factory, BackendOptions options, LoginTokenService tokens, AuthService auth, ILogger<UserLicenseService> logger)
    {
        _factory = factory;
        _options = options;
        _tokens = tokens;
        _auth = auth;
        _logger = logger;
    }

    private static string Now() => AuthService.NowBeijing();

    private string? AvatarUrl(string openid, string avatarPath)
    {
        if (string.IsNullOrWhiteSpace(avatarPath) || !File.Exists(avatarPath)) return "";
        var mtime = new DateTimeOffset(File.GetLastWriteTimeUtc(avatarPath)).ToUnixTimeSeconds();
        return $"{_options.PublicBaseUrl}/api/avatar?openid={Uri.EscapeDataString(openid)}&v={mtime}";
    }

    private static string RandomFrom(string alphabet, int len)
    {
        var chars = new char[len];
        for (var i = 0; i < len; i++) chars[i] = alphabet[RandomNumberGenerator.GetInt32(alphabet.Length)];
        return new string(chars);
    }

    private static string? NullableString(SqliteDataReader reader, int index) => reader.IsDBNull(index) ? null : reader.GetString(index);

    private static async Task<bool> ExistsAsync(SqliteConnection conn, SqliteTransaction? tx, string table, string column, string value, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        var safeTable = table is "users" or "bind_keys" or "license_keys" ? table : throw new ArgumentException("table");
        var safeColumn = column is "openid" or "key" ? column : throw new ArgumentException("column");
        cmd.CommandText = $"SELECT 1 FROM {safeTable} WHERE {safeColumn}=$v LIMIT 1";
        cmd.Parameters.AddWithValue("$v", value);
        return await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) is not null;
    }

    private async Task EnsureUserAsync(SqliteConnection conn, SqliteTransaction? tx, string openid, string role, string? nickname, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT OR IGNORE INTO users(openid,nickname,avatar_path,updated_at,role,temp_until,theme_mode,bound_openid) VALUES($o,$n,'',$t,$r,NULL,'auto','')";
        cmd.Parameters.AddWithValue("$o", openid);
        cmd.Parameters.AddWithValue("$n", nickname ?? "");
        cmd.Parameters.AddWithValue("$t", Now());
        cmd.Parameters.AddWithValue("$r", role);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task<ServiceResult> CompleteWeChatLoginAsync(string openid, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(openid)) return ServiceResult.Fail(400, "微信登录返回 openid 无效");
        await using var conn = await _factory.OpenAsync(cancellationToken: ct).ConfigureAwait(false);
        await using (var check = conn.CreateCommand())
        {
            check.CommandText = "SELECT 1 FROM users WHERE openid=$o";
            check.Parameters.AddWithValue("$o", openid);
            if (await check.ExecuteScalarAsync(ct).ConfigureAwait(false) is null)
            {
                var nickname = "";
                for (var i = 0; i < 10; i++)
                {
                    var candidate = "user_" + RandomFrom("abcdefghijklmnopqrstuvwxyz0123456789", 8);
                    await using var dup = conn.CreateCommand();
                    dup.CommandText = "SELECT 1 FROM users WHERE nickname=$n LIMIT 1";
                    dup.Parameters.AddWithValue("$n", candidate);
                    if (await dup.ExecuteScalarAsync(ct).ConfigureAwait(false) is null) { nickname = candidate; break; }
                }
                if (nickname.Length == 0) nickname = "user_" + Convert.ToHexString(RandomNumberGenerator.GetBytes(4)).ToLowerInvariant();
                await EnsureUserAsync(conn, null, openid, "guest", nickname, ct);
            }
        }
        var issued = await _tokens.IssueAsync(openid, cancellationToken: ct).ConfigureAwait(false);
        return ServiceResult.Ok(new JsonObject { ["success"] = true, ["message"] = "登录成功", ["token"] = issued.Token, ["openid"] = openid });
    }

    public async Task<ServiceResult> DeviceLoginAsync(JsonObject? data, CancellationToken ct = default)
    {
        if (data is null) return ServiceResult.Fail(400, "请提供 JSON 数据");
        if (data["device_id"] is not JsonValue idValue || !idValue.TryGetValue<string>(out var rawId))
            return ServiceResult.Fail(400, "device_id 无效（至少 10 位）");
        var deviceId = rawId.Trim();
        if (deviceId.Length is < 10 or > 64 || deviceId.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or ':' or '-')))
            return ServiceResult.Fail(400, "device_id 无效（10-64 位字母/数字/._:-）");
        var provided = data["device_secret"] is JsonValue sv && sv.TryGetValue<string>(out var secretText) ? secretText.Trim() : "";
        var idKey = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("device_secret:" + deviceId))).ToLowerInvariant()[..32];
        static string SecretHash(string secret) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(secret))).ToLowerInvariant();
        string? issuedSecret = null;
        await using var conn = await _factory.OpenAsync(cancellationToken: ct).ConfigureAwait(false);
        await using var tx = conn.BeginTransaction(deferred: false);
        string storedHash;
        await using (var read = conn.CreateCommand())
        {
            read.Transaction = tx;
            read.CommandText = "SELECT secret_hash FROM device_credentials WHERE device_id_hash=$k";
            read.Parameters.AddWithValue("$k", idKey);
            storedHash = await read.ExecuteScalarAsync(ct).ConfigureAwait(false) as string ?? "";
        }
        if (storedHash.Length > 0)
        {
            if (provided.Length == 0) return ServiceResult.Fail(403, "请更新 APP 后重新登录（设备凭证已启用）");
            var providedBytes = Encoding.UTF8.GetBytes(SecretHash(provided));
            var storedBytes = Encoding.UTF8.GetBytes(storedHash);
            if (providedBytes.Length != storedBytes.Length || !CryptographicOperations.FixedTimeEquals(providedBytes, storedBytes))
                return ServiceResult.Fail(403, "设备凭证无效，请重新登录");
            await using var touch = conn.CreateCommand();
            touch.Transaction = tx;
            touch.CommandText = "UPDATE device_credentials SET last_used_at=$t WHERE device_id_hash=$k";
            touch.Parameters.AddWithValue("$t", Now());
            touch.Parameters.AddWithValue("$k", idKey);
            await touch.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        else
        {
            issuedSecret = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
            await using var insert = conn.CreateCommand();
            insert.Transaction = tx;
            insert.CommandText = "INSERT INTO device_credentials(device_id_hash,secret_hash,issued_at,last_used_at) VALUES($k,$h,$t,$t)";
            insert.Parameters.AddWithValue("$k", idKey);
            insert.Parameters.AddWithValue("$h", SecretHash(issuedSecret));
            insert.Parameters.AddWithValue("$t", Now());
            await insert.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        await tx.CommitAsync(ct).ConfigureAwait(false);
        var devOpenid = "dev_" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(deviceId))).ToLowerInvariant()[..24];
        string boundOpenid = "";
        bool registered;
        await using (var u = conn.CreateCommand())
        {
            u.CommandText = "SELECT COALESCE(bound_openid,'') FROM users WHERE openid=$o";
            u.Parameters.AddWithValue("$o", devOpenid);
            var row = await u.ExecuteReaderAsync(ct).ConfigureAwait(false);
            registered = await row.ReadAsync(ct).ConfigureAwait(false);
            if (registered) boundOpenid = row.IsDBNull(0) ? "" : row.GetString(0);
        }
        var tokenOpenid = boundOpenid.Length > 0 ? boundOpenid : devOpenid;
        var issued = await _tokens.IssueAsync(tokenOpenid, cancellationToken: ct).ConfigureAwait(false);
        var body = new JsonObject
        {
            ["success"] = true, ["token"] = issued.Token, ["openid"] = tokenOpenid,
            ["bound"] = boundOpenid.Length > 0, ["registered"] = registered,
        };
        if (issuedSecret is not null) body["device_secret"] = issuedSecret;
        return ServiceResult.Ok(body);
    }

    public async Task<ServiceResult> LogoutAllAsync(string openid, CancellationToken ct = default)
    {
        var version = await _tokens.RevokeAllAsync(openid, ct).ConfigureAwait(false);
        return ServiceResult.Ok(new JsonObject { ["success"] = true, ["token_version"] = version, ["message"] = "已退出全部设备" });
    }

    // ==================== 微信账号绑定（个人认证密钥） ====================

    public async Task<ServiceResult> BindCreateAsync(string openid, JsonObject? data, CancellationToken ct = default)
    {
        if (openid.StartsWith("dev_", StringComparison.Ordinal)) return ServiceResult.Fail(400, "请使用微信小程序生成绑定密钥");
        var validity = Math.Clamp(JsonRead.Int(data, "validity_minutes", 5), 1, 10);
        var now = DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(8));
        var nowStr = now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        var expires = now.AddMinutes(validity).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        await using var conn = await _factory.OpenAsync(cancellationToken: ct).ConfigureAwait(false);
        await using var tx = conn.BeginTransaction(deferred: false);
        await using (var used = conn.CreateCommand())
        {
            used.Transaction = tx;
            used.CommandText = "SELECT COUNT(*) FROM bind_keys WHERE created_by=$o AND status='used'";
            used.Parameters.AddWithValue("$o", openid);
            if (Convert.ToInt32(await used.ExecuteScalarAsync(ct).ConfigureAwait(false), CultureInfo.InvariantCulture) >= BindDeviceLimit)
                return ServiceResult.Fail(403, $"绑定设备已达上限（{BindDeviceLimit} 台），请先解绑");
        }
        await using (var unused = conn.CreateCommand())
        {
            unused.Transaction = tx;
            unused.CommandText = "SELECT COUNT(*) FROM bind_keys WHERE created_by=$o AND status='unused' AND expires_at>$n";
            unused.Parameters.AddWithValue("$o", openid);
            unused.Parameters.AddWithValue("$n", nowStr);
            if (Convert.ToInt32(await unused.ExecuteScalarAsync(ct).ConfigureAwait(false), CultureInfo.InvariantCulture) >= BindUnusedLimit)
                return ServiceResult.Fail(429, "未使用密钥过多，请等待过期后再生成");
        }
        string key = "";
        for (var i = 0; i < 20; i++)
        {
            var candidate = RandomFrom(KeyAlphabet, 8);
            if (!await ExistsAsync(conn, tx, "bind_keys", "key", candidate, ct).ConfigureAwait(false)) { key = candidate; break; }
        }
        if (key.Length == 0) return ServiceResult.Fail(500, "生成失败，请重试");
        await using (var insert = conn.CreateCommand())
        {
            insert.Transaction = tx;
            insert.CommandText = "INSERT INTO bind_keys(key,created_by,created_at,expires_at,status) VALUES($k,$o,$c,$e,'unused')";
            insert.Parameters.AddWithValue("$k", key);
            insert.Parameters.AddWithValue("$o", openid);
            insert.Parameters.AddWithValue("$c", nowStr);
            insert.Parameters.AddWithValue("$e", expires);
            await insert.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return ServiceResult.Ok(new JsonObject { ["success"] = true, ["key"] = key, ["expires_at"] = expires, ["validity_minutes"] = validity });
    }

    public async Task<ServiceResult> BindRedeemAsync(string devOpenid, JsonObject? data, CancellationToken ct = default)
    {
        if (!devOpenid.StartsWith("dev_", StringComparison.Ordinal)) return ServiceResult.Fail(400, "请使用 APP 设备账号完成绑定");
        var rawKey = JsonRead.Str(data, "key").Trim().ToUpperInvariant();
        if (rawKey.Length != 8) return ServiceResult.Fail(400, "密钥格式不正确");
        var now = Now();
        await using var conn = await _factory.OpenAsync(cancellationToken: ct).ConfigureAwait(false);
        await using var tx = conn.BeginTransaction(deferred: false);
        await using (var bound = conn.CreateCommand())
        {
            bound.Transaction = tx;
            bound.CommandText = "SELECT COALESCE(bound_openid,'') FROM users WHERE openid=$o";
            bound.Parameters.AddWithValue("$o", devOpenid);
            var existingBound = await bound.ExecuteScalarAsync(ct).ConfigureAwait(false) as string;
            if (!string.IsNullOrEmpty(existingBound)) return ServiceResult.Fail(400, "该设备已绑定微信账号，请先解绑");
        }
        await using (var hist = conn.CreateCommand())
        {
            hist.Transaction = tx;
            hist.CommandText = "SELECT 1 FROM bind_keys WHERE used_by=$d AND status='used' LIMIT 1";
            hist.Parameters.AddWithValue("$d", devOpenid);
            if (await hist.ExecuteScalarAsync(ct).ConfigureAwait(false) is not null) return ServiceResult.Fail(400, "该设备已绑定微信账号，请先解绑");
        }
        int changed;
        await using (var claim = conn.CreateCommand())
        {
            claim.Transaction = tx;
            claim.CommandText = "UPDATE bind_keys SET status='used', used_by=$d, used_at=$t WHERE key=$k AND status='unused' AND expires_at>$t";
            claim.Parameters.AddWithValue("$d", devOpenid);
            claim.Parameters.AddWithValue("$t", now);
            claim.Parameters.AddWithValue("$k", rawKey);
            changed = await claim.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        if (changed == 0)
        {
            await using var inspect = conn.CreateCommand();
            inspect.Transaction = tx;
            inspect.CommandText = "SELECT CAST(used_by AS TEXT), expires_at FROM bind_keys WHERE key=$k";
            inspect.Parameters.AddWithValue("$k", rawKey);
            await using var reader = await inspect.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (!await reader.ReadAsync(ct).ConfigureAwait(false)) return ServiceResult.Fail(404, "密钥不存在");
            if (!reader.IsDBNull(0)) return ServiceResult.Fail(400, "密钥已被使用");
            return ServiceResult.Fail(400, "密钥已过期");
        }
        string wxOpenid;
        await using (var creator = conn.CreateCommand())
        {
            creator.Transaction = tx;
            creator.CommandText = "SELECT created_by FROM bind_keys WHERE key=$k";
            creator.Parameters.AddWithValue("$k", rawKey);
            wxOpenid = await creator.ExecuteScalarAsync(ct).ConfigureAwait(false) as string ?? "";
        }
        await EnsureUserAsync(conn, tx, devOpenid, "guest", "device_" + RandomFrom("abcdefghijklmnopqrstuvwxyz0123456789", 8), ct);
        await using (var update = conn.CreateCommand())
        {
            update.Transaction = tx;
            update.CommandText = "UPDATE users SET bound_openid=$w, updated_at=$t WHERE openid=$d";
            update.Parameters.AddWithValue("$w", wxOpenid);
            update.Parameters.AddWithValue("$t", now);
            update.Parameters.AddWithValue("$d", devOpenid);
            await update.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        await using (var moveOrders = conn.CreateCommand())
        {
            moveOrders.Transaction = tx;
            moveOrders.CommandText = "UPDATE orders SET openid=$w WHERE openid=$d; UPDATE files SET openid=$w WHERE openid=$d;";
            moveOrders.Parameters.AddWithValue("$w", wxOpenid);
            moveOrders.Parameters.AddWithValue("$d", devOpenid);
            try { await moveOrders.ExecuteNonQueryAsync(ct).ConfigureAwait(false); }
            catch (Microsoft.Data.Sqlite.SqliteException) { /* 历史表可能无 source 列：仅迁移归属字段 */ }
        }
        await tx.CommitAsync(ct).ConfigureAwait(false);
        var issued = await _tokens.IssueAsync(wxOpenid, cancellationToken: ct).ConfigureAwait(false);
        string nickname = "";
        await using (var nick = conn.CreateCommand())
        {
            nick.CommandText = "SELECT COALESCE(nickname,'') FROM users WHERE openid=$o";
            nick.Parameters.AddWithValue("$o", wxOpenid);
            nickname = await nick.ExecuteScalarAsync(ct).ConfigureAwait(false) as string ?? "";
        }
        var wxRole = (await _auth.ResolveUserAsync(wxOpenid, ct).ConfigureAwait(false)).Role;
        return ServiceResult.Ok(new JsonObject
        {
            ["success"] = true, ["message"] = "绑定成功，APP 已切换到微信账号身份", ["token"] = issued.Token,
            ["openid"] = wxOpenid, ["dev_openid"] = devOpenid, ["nickname"] = nickname, ["role"] = wxRole,
        });
    }

    public async Task<ServiceResult> BindDevicesAsync(string openid, CancellationToken ct = default)
    {
        await using var conn = await _factory.OpenAsync(readOnly: true, cancellationToken: ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT b.used_by, COALESCE(u.nickname,''), b.key, COALESCE(b.used_at,'')
            FROM bind_keys b LEFT JOIN users u ON b.used_by=u.openid
            WHERE b.created_by=$o AND b.status='used' ORDER BY b.used_at DESC
            """;
        cmd.Parameters.AddWithValue("$o", openid);
        var devices = new JsonArray();
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
            devices.Add(new JsonObject { ["dev_openid"] = reader.GetString(0), ["nickname"] = reader.GetString(1), ["key"] = reader.GetString(2), ["used_at"] = reader.GetString(3) });
        return ServiceResult.Ok(new JsonObject { ["success"] = true, ["devices"] = devices, ["device_count"] = devices.Count });
    }

    public async Task<ServiceResult> BindRenameAsync(string openid, JsonObject? data, CancellationToken ct = default)
    {
        var devOpenid = JsonRead.Str(data, "dev_openid").Trim();
        var nickname = JsonRead.Str(data, "nickname").Trim();
        if (!devOpenid.StartsWith("dev_", StringComparison.Ordinal)) return ServiceResult.Fail(400, "设备账号无效");
        if (nickname.Length == 0) return ServiceResult.Fail(400, "名称不能为空");
        if (nickname.Length > 20) return ServiceResult.Fail(400, "名称最长 20 个字符");
        await using var conn = await _factory.OpenAsync(cancellationToken: ct).ConfigureAwait(false);
        await using var tx = conn.BeginTransaction(deferred: false);
        var (boundWx, hasRow) = await ResolveBoundOwnerAsync(conn, tx, devOpenid, ct).ConfigureAwait(false);
        if (boundWx.Length == 0) return ServiceResult.Fail(404, "该设备未绑定微信账号");
        if (!string.Equals(boundWx, openid, StringComparison.Ordinal)) return ServiceResult.Fail(403, "仅账号本人可重命名");
        var now = Now();
        await using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = hasRow
                ? "UPDATE users SET nickname=$n, updated_at=$t WHERE openid=$d"
                : "INSERT INTO users(openid,nickname,avatar_path,bound_openid,updated_at,role,temp_until,theme_mode) VALUES($d,$n,'',$w,$t,'guest',NULL,'auto')";
            cmd.Parameters.AddWithValue("$n", nickname);
            cmd.Parameters.AddWithValue("$t", now);
            cmd.Parameters.AddWithValue("$d", devOpenid);
            cmd.Parameters.AddWithValue("$w", boundWx);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return ServiceResult.Ok(new JsonObject { ["success"] = true, ["nickname"] = nickname });
    }

    private static async Task<(string BoundWx, bool HasRow)> ResolveBoundOwnerAsync(SqliteConnection conn, SqliteTransaction? tx, string devOpenid, CancellationToken ct)
    {
        await using (var u = conn.CreateCommand())
        {
            u.Transaction = tx;
            u.CommandText = "SELECT COALESCE(bound_openid,'') FROM users WHERE openid=$d";
            u.Parameters.AddWithValue("$d", devOpenid);
            var result = await u.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (await result.ReadAsync(ct).ConfigureAwait(false))
            {
                var bound = result.IsDBNull(0) ? "" : result.GetString(0);
                if (bound.Length > 0) return (bound, true);
                return (await RecentBindCreatorAsync(conn, tx, devOpenid, ct).ConfigureAwait(false), true);
            }
        }
        return (await RecentBindCreatorAsync(conn, tx, devOpenid, ct).ConfigureAwait(false), false);
    }

    private static async Task<string> RecentBindCreatorAsync(SqliteConnection conn, SqliteTransaction? tx, string devOpenid, CancellationToken ct)
    {
        await using var bk = conn.CreateCommand();
        bk.Transaction = tx;
        bk.CommandText = "SELECT created_by FROM bind_keys WHERE used_by=$d AND status='used' ORDER BY used_at DESC LIMIT 1";
        bk.Parameters.AddWithValue("$d", devOpenid);
        return await bk.ExecuteScalarAsync(ct).ConfigureAwait(false) as string ?? "";
    }

    public async Task<ServiceResult> BindRevokeAsync(string openid, JsonObject? data, CancellationToken ct = default)
    {
        var devOpenid = JsonRead.Str(data, "dev_openid").Trim();
        if (!devOpenid.StartsWith("dev_", StringComparison.Ordinal)) return ServiceResult.Fail(400, "设备账号无效");
        await using var conn = await _factory.OpenAsync(cancellationToken: ct).ConfigureAwait(false);
        await using var tx = conn.BeginTransaction(deferred: false);
        var (wx, _) = await ResolveBoundOwnerAsync(conn, tx, devOpenid, ct).ConfigureAwait(false);
        if (wx.Length == 0) return ServiceResult.Fail(404, "该设备未绑定微信账号");
        if (!string.Equals(wx, openid, StringComparison.Ordinal)) return ServiceResult.Fail(403, "仅账号本人可解除绑定");
        await using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "UPDATE users SET bound_openid='' WHERE openid=$d; UPDATE bind_keys SET status='revoked' WHERE created_by=$w AND used_by=$d AND status='used';";
            cmd.Parameters.AddWithValue("$d", devOpenid);
            cmd.Parameters.AddWithValue("$w", openid);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        await tx.CommitAsync(ct).ConfigureAwait(false);
        var devToken = await _tokens.IssueAsync(devOpenid, cancellationToken: ct).ConfigureAwait(false);
        return ServiceResult.Ok(new JsonObject { ["success"] = true, ["message"] = "已解除绑定", ["token"] = devToken.Token, ["openid"] = devOpenid });
    }

    // ==================== 用户信息/主题/资料/头像 ====================

    public async Task<ServiceResult> GetMeAsync(AuthenticatedUser user, CancellationToken ct = default)
    {
        await using var conn = await _factory.OpenAsync(readOnly: true, cancellationToken: ct).ConfigureAwait(false);
        string? tempUntil = null; string? licenseKey = null; string licenseType = ""; string creatorOpenid = ""; string creatorNick = ""; string createdAt = "", usedAt = "", expiresAt = ""; int validity = 0; string roleInDb = "";
        await using (var u = conn.CreateCommand())
        {
            u.CommandText = "SELECT role, temp_until, COALESCE(theme_mode,'auto') FROM users WHERE openid=$o";
            u.Parameters.AddWithValue("$o", user.OpenId);
            await using var r = await u.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (await r.ReadAsync(ct).ConfigureAwait(false))
            {
                roleInDb = r.IsDBNull(0) ? "" : r.GetString(0);
                tempUntil = r.IsDBNull(1) ? null : r.GetString(1);
                var theme = r.IsDBNull(2) || r.GetString(2).Length == 0 ? "auto" : r.GetString(2);
                // theme read again below after close? keep via local not possible; re-query
                roleInDb += "\u0000" + theme;
            }
        }
        var themeMode = "auto";
        if (roleInDb.Contains('\u0000'))
        {
            var split = roleInDb.Split('\u0000', 2);
            roleInDb = split[0]; themeMode = split[1];
        }
        var hasTemp = !string.IsNullOrEmpty(tempUntil) && string.CompareOrdinal(tempUntil, Now()) > 0;
        var configAdmin = _options.AdminOpenIds.Contains(user.OpenId, StringComparer.Ordinal) || (user.IsSuperAdmin);
        var needLicense = hasTemp || (string.Equals(roleInDb, "admin", StringComparison.Ordinal) && !configAdmin);
        JsonObject? licenseInfo = null;
        if (needLicense)
        {
            await using var lk = conn.CreateCommand();
            lk.CommandText = """
                SELECT lk.key, lk.type, lk.created_by, COALESCE(u.nickname,''), lk.created_at, COALESCE(lk.used_at,''), lk.expires_at, lk.validity_minutes
                FROM license_keys lk LEFT JOIN users u ON lk.created_by=u.openid
                WHERE lk.used_by=$o ORDER BY lk.id DESC LIMIT 1
                """;
            lk.Parameters.AddWithValue("$o", user.OpenId);
            await using var r = await lk.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (await r.ReadAsync(ct).ConfigureAwait(false))
            {
                licenseKey = r.GetString(0); licenseType = r.IsDBNull(1) || r.GetString(1).Length == 0 ? "temp" : r.GetString(1);
                creatorOpenid = r.GetString(2); creatorNick = r.GetString(3); createdAt = r.GetString(4); usedAt = r.GetString(5);
                expiresAt = r.GetString(6); validity = r.IsDBNull(7) ? 0 : r.GetInt32(7);
                var permanent = user.Role == "admin" || licenseType == "admin";
                licenseInfo = new JsonObject
                {
                    ["key"] = licenseKey, ["type"] = licenseType, ["creator_openid"] = creatorOpenid, ["creator_nickname"] = creatorNick,
                    ["created_at"] = createdAt, ["used_at"] = usedAt, ["expires_at"] = expiresAt, ["validity_minutes"] = validity,
                    ["expired"] = !permanent && !(expiresAt.Length > 0 && string.CompareOrdinal(expiresAt, Now()) > 0),
                };
            }
        }
        return ServiceResult.Ok(new JsonObject
        {
            ["success"] = true, ["openid"] = user.OpenId, ["is_admin"] = user.IsAdmin, ["is_super_admin"] = user.IsSuperAdmin,
            ["role"] = user.Role, ["temp_until"] = tempUntil is null ? null : tempUntil, ["has_temp_access"] = hasTemp,
            ["license_info"] = licenseInfo, ["theme_mode"] = themeMode,
        });
    }

    public async Task<ServiceResult> UpdateThemeAsync(string openid, JsonObject? data, CancellationToken ct = default)
    {
        if (data is null) return ServiceResult.Fail(400, "请提供 JSON 数据");
        var theme = JsonRead.Str(data, "theme_mode", "auto");
        if (theme is not ("auto" or "light" or "dark")) return ServiceResult.Fail(400, "无效的主题模式");
        await using var conn = await _factory.OpenAsync(cancellationToken: ct).ConfigureAwait(false);
        var now = Now();
        await using (var find = conn.CreateCommand())
        {
            find.CommandText = "SELECT 1 FROM users WHERE openid=$o";
            find.Parameters.AddWithValue("$o", openid);
            var exists = await find.ExecuteScalarAsync(ct).ConfigureAwait(false) is not null;
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = exists
                ? "UPDATE users SET theme_mode=$m, updated_at=$t WHERE openid=$o"
                : "INSERT INTO users(openid,theme_mode,updated_at,role,temp_until,avatar_path,nickname) VALUES($o,$m,$t,'guest',NULL,'','')";
            cmd.Parameters.AddWithValue("$m", theme); cmd.Parameters.AddWithValue("$t", now); cmd.Parameters.AddWithValue("$o", openid);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        return ServiceResult.Ok(new JsonObject { ["success"] = true, ["theme_mode"] = theme });
    }

    public async Task<ServiceResult> GetProfileAsync(string openid, CancellationToken ct = default)
    {
        await using var conn = await _factory.OpenAsync(readOnly: true, cancellationToken: ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COALESCE(nickname,''), COALESCE(avatar_path,'') FROM users WHERE openid=$o";
        cmd.Parameters.AddWithValue("$o", openid);
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await r.ReadAsync(ct).ConfigureAwait(false)) return ServiceResult.Ok(new JsonObject { ["success"] = true, ["nickname"] = "", ["avatar_url"] = "" });
        return ServiceResult.Ok(new JsonObject { ["success"] = true, ["nickname"] = r.GetString(0), ["avatar_url"] = AvatarUrl(openid, r.GetString(1)) });
    }

    public async Task<ServiceResult> UpdateProfileAsync(string openid, string nickname, string? avatarPath = null, CancellationToken ct = default)
    {
        await using var conn = await _factory.OpenAsync(cancellationToken: ct).ConfigureAwait(false);
        var now = Now();
        await EnsureUserAsync(conn, null, openid, "guest", "", ct);
        await using (var cmd = conn.CreateCommand())
        {
            var nick = (nickname ?? "").Trim();
            cmd.CommandText = avatarPath is null
                ? "UPDATE users SET nickname=CASE WHEN $n<>'' THEN $n ELSE nickname END, updated_at=$t WHERE openid=$o"
                : "UPDATE users SET nickname=CASE WHEN $n<>'' THEN $n ELSE nickname END, avatar_path=$a, updated_at=$t WHERE openid=$o";
            cmd.Parameters.AddWithValue("$n", nick); cmd.Parameters.AddWithValue("$t", now); cmd.Parameters.AddWithValue("$o", openid);
            if (avatarPath is not null) cmd.Parameters.AddWithValue("$a", avatarPath);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        string finalNick; string finalAvatar;
        await using (var read = conn.CreateCommand())
        {
            read.CommandText = "SELECT COALESCE(nickname,''), COALESCE(avatar_path,'') FROM users WHERE openid=$o";
            read.Parameters.AddWithValue("$o", openid);
            await using var r = await read.ExecuteReaderAsync(ct).ConfigureAwait(false);
            await r.ReadAsync(ct).ConfigureAwait(false);
            finalNick = r.GetString(0); finalAvatar = r.GetString(1);
        }
        return ServiceResult.Ok(new JsonObject { ["success"] = true, ["nickname"] = (nickname ?? "").Length > 0 ? nickname : finalNick, ["avatar_url"] = AvatarUrl(openid, finalAvatar) });
    }

    public async Task<(string Path, string ContentType)?> ResolveAvatarAsync(string openid, CancellationToken ct = default)
    {
        await using var conn = await _factory.OpenAsync(readOnly: true, cancellationToken: ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COALESCE(avatar_path,'') FROM users WHERE openid=$o";
        cmd.Parameters.AddWithValue("$o", openid);
        var path = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) as string ?? "";
        if (path.Length == 0 || !File.Exists(path)) return null;
        var ext = Path.GetExtension(path).ToLowerInvariant();
        var mime = ext switch { ".png" => "image/png", ".webp" => "image/webp", ".gif" => "image/gif", _ => "image/jpeg" };
        return (path, mime);
    }

    // ==================== 许可密钥（硬规矩 10：永不硬删历史） ====================

    public sealed class HistoricalAuthorizationImmutableException : InvalidOperationException
    {
        public HistoricalAuthorizationImmutableException(string message) : base(message) { }
    }

    /// <summary>硬规矩 10 的写入闸门：任何已使用/历史授权密钥禁止硬删（测试可红；业务不暴露删除端点）。</summary>
    public async Task RejectHistoricalLicenseDeleteAsync(string key, CancellationToken ct = default)
    {
        await using var conn = await _factory.OpenAsync(cancellationToken: ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COALESCE(used_by,''), status, expires_at FROM license_keys WHERE key=$k";
        cmd.Parameters.AddWithValue("$k", (key ?? "").Trim().ToUpperInvariant());
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await r.ReadAsync(ct).ConfigureAwait(false)) return;
        var usedBy = r.GetString(0);
        if (usedBy.Length > 0 || string.Equals(r.GetString(1), "used", StringComparison.OrdinalIgnoreCase))
            throw new HistoricalAuthorizationImmutableException("已使用/历史许可密钥是授权记录，禁止硬删；只能作废/归档/完成并保留历史");
    }

    public async Task<ServiceResult> LicenseCreateAsync(AuthenticatedUser admin, JsonObject? data, CancellationToken ct = default)
    {
        if (!admin.IsAdmin) return ServiceResult.Fail(403, "仅限管理员操作");
        var keyType = JsonRead.Str(data, "type", "temp").Trim().ToLowerInvariant();
        if (keyType is not ("temp" or "admin")) return ServiceResult.Fail(400, "type 只能为 temp 或 admin");
        if (keyType == "admin" && !admin.IsSuperAdmin) return ServiceResult.Fail(403, "仅超级管理员可创建 admin 类型密钥");
        var validity = Math.Clamp(JsonRead.Int(data, "validity_minutes", 5), 1, 10);
        var now = DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(8));
        var created = now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        var expires = now.AddMinutes(validity).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        await using var conn = await _factory.OpenAsync(cancellationToken: ct).ConfigureAwait(false);
        await using var tx = conn.BeginTransaction(deferred: false);
        string key = "";
        for (var i = 0; i < 20; i++)
        {
            var candidate = RandomFrom(KeyAlphabet, 8);
            if (!await ExistsAsync(conn, tx, "license_keys", "key", candidate, ct).ConfigureAwait(false)) { key = candidate; break; }
        }
        if (key.Length == 0) return ServiceResult.Fail(500, "生成失败，请重试");
        await using (var insert = conn.CreateCommand())
        {
            insert.Transaction = tx;
            insert.CommandText = "INSERT INTO license_keys(key,created_by,validity_minutes,created_at,expires_at,type,status) VALUES($k,$c,$v,$t,$e,$ty,'unused')";
            insert.Parameters.AddWithValue("$k", key); insert.Parameters.AddWithValue("$c", admin.OpenId); insert.Parameters.AddWithValue("$v", validity);
            insert.Parameters.AddWithValue("$t", created); insert.Parameters.AddWithValue("$e", expires); insert.Parameters.AddWithValue("$ty", keyType);
            await insert.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return ServiceResult.Ok(new JsonObject { ["success"] = true, ["key"] = key, ["type"] = keyType, ["expires_at"] = expires, ["validity_minutes"] = validity });
    }

    public async Task<ServiceResult> LicenseRedeemAsync(string openid, JsonObject? data, CancellationToken ct = default)
    {
        var rawKey = JsonRead.Str(data, "key").Trim().ToUpperInvariant();
        if (rawKey.Length != 8) return ServiceResult.Fail(400, "密钥格式不正确");
        var now = Now();
        await using var conn = await _factory.OpenAsync(cancellationToken: ct).ConfigureAwait(false);
        await using var tx = conn.BeginTransaction(deferred: false);
        int changed;
        await using (var claim = conn.CreateCommand())
        {
            claim.Transaction = tx;
            claim.CommandText = "UPDATE license_keys SET used_by=$u, used_at=$t, status='used' WHERE key=$k AND used_by IS NULL AND (status IS NULL OR status='unused') AND expires_at>$t";
            claim.Parameters.AddWithValue("$u", openid); claim.Parameters.AddWithValue("$t", now); claim.Parameters.AddWithValue("$k", rawKey);
            changed = await claim.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        if (changed == 0)
        {
            await using var inspect = conn.CreateCommand();
            inspect.Transaction = tx;
            inspect.CommandText = "SELECT COALESCE(status,''), CAST(used_by AS TEXT), COALESCE(expires_at,'') FROM license_keys WHERE key=$k";
            inspect.Parameters.AddWithValue("$k", rawKey);
            await using var r = await inspect.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (!await r.ReadAsync(ct).ConfigureAwait(false)) return ServiceResult.Fail(404, "密钥不存在");
            var st = r.IsDBNull(0) ? "" : r.GetString(0);
            if (st == "revoked") return ServiceResult.Fail(400, "密钥已作废");
            if (!r.IsDBNull(1)) return ServiceResult.Fail(400, "密钥已被使用");
            return ServiceResult.Fail(400, st == "expired" ? "密钥已过期" : "密钥已过期或不可用");
        }
        string type = "temp"; string expiresAt = now;
        await using (var info = conn.CreateCommand())
        {
            info.Transaction = tx;
            info.CommandText = "SELECT COALESCE(type,'temp'), expires_at FROM license_keys WHERE key=$k";
            info.Parameters.AddWithValue("$k", rawKey);
            await using var r = await info.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (await r.ReadAsync(ct).ConfigureAwait(false)) { type = r.IsDBNull(0) || r.GetString(0).Length == 0 ? "temp" : r.GetString(0); expiresAt = r.GetString(1); }
        }
        await EnsureUserAsync(conn, tx, openid, "guest", "", ct);
        await using (var grant = conn.CreateCommand())
        {
            grant.Transaction = tx;
            grant.CommandText = type == "admin"
                ? "UPDATE users SET role='admin', temp_until=NULL, removed_at=NULL, removed_by=NULL, updated_at=$t WHERE openid=$o"
                : "UPDATE users SET temp_until=$e, removed_at=NULL, removed_by=NULL, updated_at=$t WHERE openid=$o";
            grant.Parameters.AddWithValue("$t", now); grant.Parameters.AddWithValue("$o", openid); grant.Parameters.AddWithValue("$e", expiresAt);
            await grant.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return ServiceResult.Ok(new JsonObject { ["success"] = true, ["message"] = "许可验证成功，您已获得打印权限" });
    }

    public async Task<ServiceResult> LicenseActiveAsync(AuthenticatedUser admin, CancellationToken ct = default)
    {
        if (!admin.IsAdmin) return ServiceResult.Fail(403, "仅限管理员操作");
        var now = Now();
        await using var conn = await _factory.OpenAsync(readOnly: true, cancellationToken: ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id,key,COALESCE(type,'temp'),CAST(used_by AS TEXT),order_id,validity_minutes,created_at,expires_at,COALESCE(status,'')
            FROM license_keys WHERE created_by=$c AND expires_at>$n
              AND (status IS NULL OR status NOT IN ('revoked','archived','finished')) ORDER BY id DESC
            """;
        cmd.Parameters.AddWithValue("$c", admin.OpenId); cmd.Parameters.AddWithValue("$n", now);
        var rows = new List<(long Id, string Key, string Type, string UsedBy, long? OrderId, int Validity, string Created, string Expires)>();
        await using (var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            while (await r.ReadAsync(ct).ConfigureAwait(false))
                rows.Add((r.GetInt64(0), r.GetString(1), r.GetString(2), r.IsDBNull(3) ? "" : (r.GetString(3) ?? ""), r.IsDBNull(4) ? null : r.GetInt64(4), r.GetInt32(5), r.GetString(6), r.GetString(7)));
        }
        var keys = new JsonArray();
        foreach (var row in rows)
        {
            var status = "unused"; long? orderId = null; string? orderStatus = null; double? orderTotal = null; string usedNick = ""; string usedAvatar = "";
            if (!string.IsNullOrEmpty(row.UsedBy))
            {
                status = "used_waiting";
                await using var userCmd = conn.CreateCommand();
                userCmd.CommandText = "SELECT COALESCE(nickname,''), COALESCE(avatar_path,'') FROM users WHERE openid=$o";
                userCmd.Parameters.AddWithValue("$o", row.UsedBy);
                await using (var ur = await userCmd.ExecuteReaderAsync(ct).ConfigureAwait(false))
                {
                    if (await ur.ReadAsync(ct).ConfigureAwait(false))
                    {
                        var nk = ur.GetString(0) ?? "";
                        var av = ur.GetString(1) ?? "";
                        usedNick = nk.Length > 0 ? nk : "微信用户";
                        usedAvatar = AvatarUrl(row.UsedBy ?? "", av) ?? "";
                    }
                    else { usedNick = "微信用户"; }
                }
                await using var ord = conn.CreateCommand();
                ord.CommandText = "SELECT id,status,total_price FROM orders WHERE openid=$o ORDER BY id DESC LIMIT 1";
                ord.Parameters.AddWithValue("$o", row.UsedBy);
                await using var or = await ord.ExecuteReaderAsync(ct).ConfigureAwait(false);
                if (await or.ReadAsync(ct).ConfigureAwait(false))
                {
                    orderId = or.GetInt64(0); orderStatus = or.IsDBNull(1) ? null : or.GetString(1);
                    orderTotal = or.IsDBNull(2) ? 0 : or.GetDouble(2); status = "used_done";
                }
            }
            keys.Add(new JsonObject
            {
                ["key"] = row.Key, ["type"] = row.Type, ["status"] = status, ["expires_at"] = row.Expires,
                ["validity_minutes"] = row.Validity, ["created_at"] = row.Created,
                ["used_by"] = (row.UsedBy ?? "").Length == 0 ? null : row.UsedBy,
                ["used_by_nickname"] = usedNick, ["used_by_avatar_url"] = usedAvatar,
                ["order_id"] = orderId is null ? null : orderId.Value, ["order_status"] = orderStatus,
                ["order_total_price"] = orderTotal is null ? null : orderTotal.Value,
            });
        }
        return ServiceResult.Ok(new JsonObject { ["success"] = true, ["active"] = keys.Count > 0, ["keys"] = keys });
    }

    public async Task<ServiceResult> LicenseRevokeAsync(AuthenticatedUser admin, JsonObject? data, CancellationToken ct = default)
    {
        if (!admin.IsAdmin) return ServiceResult.Fail(403, "仅限管理员操作");
        var target = JsonRead.Str(data, "key").Trim().ToUpperInvariant();
        await using var conn = await _factory.OpenAsync(cancellationToken: ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = target.Length > 0
            ? "UPDATE license_keys SET status=CASE WHEN used_by IS NULL THEN 'revoked' ELSE 'archived' END WHERE key=$k AND created_by=$c"
            : "UPDATE license_keys SET status=CASE WHEN used_by IS NULL THEN 'revoked' ELSE 'archived' END WHERE created_by=$c";
        cmd.Parameters.AddWithValue("$k", target); cmd.Parameters.AddWithValue("$c", admin.OpenId);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        return ServiceResult.Ok(new JsonObject { ["success"] = true });
    }

    public async Task<ServiceResult> LicenseFinishAsync(AuthenticatedUser admin, JsonObject? data, CancellationToken ct = default)
    {
        if (!admin.IsAdmin) return ServiceResult.Fail(403, "仅限管理员操作");
        var key = JsonRead.Str(data, "key").Trim().ToUpperInvariant();
        if (key.Length != 8) return ServiceResult.Fail(400, "密钥格式不正确");
        await using var conn = await _factory.OpenAsync(cancellationToken: ct).ConfigureAwait(false);
        long id; long? orderId;
        await using (var find = conn.CreateCommand())
        {
            find.CommandText = "SELECT id, order_id FROM license_keys WHERE key=$k AND created_by=$c";
            find.Parameters.AddWithValue("$k", key); find.Parameters.AddWithValue("$c", admin.OpenId);
            await using var r = await find.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (!await r.ReadAsync(ct).ConfigureAwait(false)) return ServiceResult.Fail(404, "密钥不存在或不属于您");
            id = r.GetInt64(0); orderId = r.IsDBNull(1) ? null : r.GetInt64(1);
        }
        JsonObject? detail = null;
        if (orderId is not null)
        {
            await using var order = conn.CreateCommand();
            order.CommandText = "SELECT id,total_price,is_free FROM orders WHERE id=$id";
            order.Parameters.AddWithValue("$id", orderId.Value);
            await using var or = await order.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (await or.ReadAsync(ct).ConfigureAwait(false))
            {
                var oid = or.GetInt64(0); var total = or.IsDBNull(1) ? 0.0 : or.GetDouble(1); var isFree = !or.IsDBNull(2) && or.GetInt64(2) != 0;
                var files = new JsonArray();
                await using var of = conn.CreateCommand();
                of.CommandText = "SELECT id,file_name,copies,page_count,COALESCE(duplex,'on'),COALESCE(page_range,''),total_price,is_free,status FROM order_files WHERE order_id=$id ORDER BY id ASC";
                of.Parameters.AddWithValue("$id", oid);
                await using var fr = await of.ExecuteReaderAsync(ct).ConfigureAwait(false);
                while (await fr.ReadAsync(ct).ConfigureAwait(false))
                {
                    var copies = fr.GetInt32(2); var ftype = fr.GetString(4); var ftotal = fr.IsDBNull(6) ? 0.0 : fr.GetDouble(6);
                    files.Add(new JsonObject
                    {
                        ["id"] = fr.GetInt64(0), ["file_name"] = fr.GetString(1), ["copies"] = copies, ["page_count"] = fr.GetInt32(3),
                        ["duplex"] = ftype, ["page_range"] = fr.GetString(5), ["total_price"] = ftotal,
                        ["is_free"] = !fr.IsDBNull(7) && fr.GetInt64(7) != 0, ["status"] = fr.GetString(8),
                        ["per_copy_price"] = Math.Round(copies > 0 ? ftotal / copies : ftotal, 2), ["unit"] = ftype == "on" ? "元/张" : "元/页",
                    });
                }
                detail = new JsonObject { ["order_id"] = oid, ["is_free"] = isFree, ["total_price"] = Math.Round(total, 2), ["files"] = files };
            }
        }
        await using (var mark = conn.CreateCommand())
        {
            mark.CommandText = "UPDATE license_keys SET status='finished' WHERE id=$id";
            mark.Parameters.AddWithValue("$id", id);
            await mark.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        return ServiceResult.Ok(new JsonObject { ["success"] = true, ["message"] = "任务已结束", ["price_detail"] = detail });
    }

    // ==================== 历史授权用户 / 临时用户 / 管理员 ====================

    private async Task<(string Role, bool Removed, string RemovedAt, string RemovedBy, string Nickname, string AvatarPath, string TempUntil)> ReadUserSummaryAsync(SqliteConnection conn, string openid, CancellationToken ct)
    {
        var role = (await _auth.ResolveUserAsync(openid, ct).ConfigureAwait(false)).Role;
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COALESCE(removed_at,''), COALESCE(removed_by,''), COALESCE(nickname,''), COALESCE(avatar_path,''), COALESCE(temp_until,'') FROM users WHERE openid=$o";
        cmd.Parameters.AddWithValue("$o", openid);
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await r.ReadAsync(ct).ConfigureAwait(false)) return (role, false, "", "", "未知用户", "", "");
        var removedAt = r.GetString(0);
        return (role, removedAt.Length > 0, removedAt, r.GetString(1), r.GetString(2).Length > 0 ? r.GetString(2) : "未知用户", r.GetString(3), r.GetString(4));
    }

    public async Task<ServiceResult> AuthorizedUsersAsync(AuthenticatedUser admin, CancellationToken ct = default)
    {
        if (!admin.IsAdmin) return ServiceResult.Fail(403, "仅限管理员操作");
        var now = Now();
        await using var conn = await _factory.OpenAsync(readOnly: true, cancellationToken: ct).ConfigureAwait(false);
        var openids = new List<string>();
        await using (var users = conn.CreateCommand())
        {
            users.CommandText = "SELECT DISTINCT used_by FROM license_keys WHERE created_by=$c AND used_by IS NOT NULL";
            users.Parameters.AddWithValue("$c", admin.OpenId);
            await using var r = await users.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false)) openids.Add(r.GetString(0));
        }
        var usersOut = new JsonArray();
        foreach (var openid in openids)
        {
            var sum = await ReadUserSummaryAsync(conn, openid, ct).ConfigureAwait(false);
            var records = new JsonArray();
            await using (var keys = conn.CreateCommand())
            {
                keys.CommandText = "SELECT key,COALESCE(type,'temp'),created_at,CAST(used_at AS TEXT),expires_at,validity_minutes,order_id,COALESCE(status,'') FROM license_keys WHERE created_by=$c AND used_by=$o ORDER BY id DESC";
                keys.Parameters.AddWithValue("$c", admin.OpenId); keys.Parameters.AddWithValue("$o", openid);
                await using var r = await keys.ExecuteReaderAsync(ct).ConfigureAwait(false);
                while (await r.ReadAsync(ct).ConfigureAwait(false))
                {
                    records.Add(new JsonObject
                    {
                        ["key"] = r.GetString(0), ["type"] = r.GetString(1), ["created_at"] = r.GetString(2), ["used_at"] = r.IsDBNull(3) ? null : r.GetString(3),
                        ["expires_at"] = r.GetString(4), ["validity_minutes"] = r.GetInt32(5), ["order_id"] = r.IsDBNull(6) ? null : r.GetInt64(6), ["status"] = r.GetString(7),
                    });
                }
            }
            var types = new HashSet<string>();
            foreach (var node in records.OfType<JsonObject>()) types.Add(node["type"]!.GetValue<string>());
            var licenseType = types.Contains("admin") && types.Contains("temp") ? "both" : types.Contains("admin") ? "admin" : types.Contains("temp") ? "temp" : "";
            var status = sum.Removed ? "removed" : sum.Role == "admin" ? "permanent" : sum.TempUntil.Length > 0 && string.CompareOrdinal(sum.TempUntil, now) > 0 ? "active" : "expired";
            // Differential: orders count/last
            string lastOrder = ""; int orderCount = 0;
            await using (var ord = conn.CreateCommand())
            {
                ord.CommandText = "SELECT COALESCE(MAX(created_at),''), COUNT(*) FROM orders WHERE openid=$o";
                ord.Parameters.AddWithValue("$o", openid);
                await using var r = await ord.ExecuteReaderAsync(ct).ConfigureAwait(false);
                if (await r.ReadAsync(ct).ConfigureAwait(false)) { lastOrder = r.GetString(0); orderCount = r.GetInt32(1); }
            }
            var recs = records.Select(n => n!.DeepClone()).ToArray();
            usersOut.Add(new JsonObject
            {
                ["openid"] = openid, ["openid_short"] = openid.Length > 8 ? openid[..8] + "..." : openid,
                ["nickname"] = sum.Nickname, ["avatar_url"] = AvatarUrl(openid, sum.AvatarPath), ["role"] = sum.Role,
                ["is_super"] = _options.SuperAdminOpenId.Length > 0 && openid == _options.SuperAdminOpenId,
                ["removed"] = sum.Removed, ["removed_at"] = sum.RemovedAt.Length > 0 ? sum.RemovedAt : null, ["removed_by"] = sum.RemovedBy.Length > 0 ? sum.RemovedBy : null,
                ["status"] = status, ["license_type"] = licenseType, ["latest_key"] = records.Count > 0 ? recs[0] : null,
                ["records"] = records, ["last_order"] = lastOrder, ["order_count"] = orderCount,
            });
        }
        var sorted = usersOut.OfType<JsonObject>().OrderByDescending(u => (u["latest_key"] as JsonObject)?["used_at"]?.ToString() ?? "", StringComparer.Ordinal).ToList();
        var result = new JsonArray(); foreach (var u in sorted) result.Add(u!.DeepClone());
        return ServiceResult.Ok(new JsonObject { ["success"] = true, ["users"] = result, ["count"] = result.Count });
    }

    public async Task<ServiceResult> AdminTempUsersAsync(AuthenticatedUser admin, CancellationToken ct = default)
    {
        if (!admin.IsAdmin) return ServiceResult.Fail(403, "仅限管理员操作");
        var now = Now();
        await using var conn = await _factory.OpenAsync(readOnly: true, cancellationToken: ct).ConfigureAwait(false);
        var openids = new List<string>();
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT DISTINCT used_by FROM license_keys WHERE created_by=$c AND type='temp' AND used_by IS NOT NULL";
            cmd.Parameters.AddWithValue("$c", admin.OpenId);
            await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false)) openids.Add(r.GetString(0));
        }
        var list = new List<JsonObject>();
        foreach (var openid in openids)
        {
            var sum = await ReadUserSummaryAsync(conn, openid, ct).ConfigureAwait(false);
            if (sum.Removed || sum.Role == "admin") continue;
            await using var lk = conn.CreateCommand();
            lk.CommandText = "SELECT key,COALESCE(used_at,''),expires_at,order_id FROM license_keys WHERE used_by=$o AND type='temp' ORDER BY id DESC LIMIT 1";
            lk.Parameters.AddWithValue("$o", openid);
            string key = "", usedAt = "", expires = ""; long? orderId = null;
            await using (var r = await lk.ExecuteReaderAsync(ct).ConfigureAwait(false))
            {
                if (await r.ReadAsync(ct).ConfigureAwait(false)) { key = r.GetString(0); usedAt = r.GetString(1); expires = r.GetString(2); orderId = r.IsDBNull(3) ? null : r.GetInt64(3); }
            }
            list.Add(new JsonObject
            {
                ["openid"] = openid, ["openid_short"] = openid.Length > 8 ? openid[..8] + "..." : openid,
                ["nickname"] = sum.Nickname, ["avatar_url"] = AvatarUrl(openid, sum.AvatarPath),
                ["status"] = sum.TempUntil.Length > 0 && string.CompareOrdinal(sum.TempUntil, now) > 0 ? "active" : "expired",
                ["temp_until"] = sum.TempUntil.Length > 0 ? sum.TempUntil : null, ["license_key"] = key,
                ["license_used_at"] = usedAt, ["license_expires_at"] = expires, ["order_id"] = orderId is null ? null : orderId.Value,
            });
        }
        list.Sort((a, b) => string.CompareOrdinal(b["license_used_at"]?.ToString() ?? "", a["license_used_at"]?.ToString() ?? ""));
        var arr = new JsonArray(); foreach (var u in list) arr.Add(u.DeepClone());
        return ServiceResult.Ok(new JsonObject { ["success"] = true, ["users"] = arr, ["count"] = arr.Count });
    }

    public async Task<ServiceResult> AdminRemoveUserAsync(AuthenticatedUser admin, JsonObject? data, CancellationToken ct = default)
    {
        if (!admin.IsAdmin) return ServiceResult.Fail(403, "仅限管理员操作");
        var target = JsonRead.Str(data, "openid").Trim();
        if (target.Length == 0) return ServiceResult.Fail(400, "缺少 openid 参数");
        await using var conn = await _factory.OpenAsync(cancellationToken: ct).ConfigureAwait(false);
        if (!admin.IsSuperAdmin)
        {
            await using var lic = conn.CreateCommand();
            lic.CommandText = "SELECT 1 FROM license_keys WHERE created_by=$c AND used_by=$o AND type='temp' LIMIT 1";
            lic.Parameters.AddWithValue("$c", admin.OpenId); lic.Parameters.AddWithValue("$o", target);
            if (await lic.ExecuteScalarAsync(ct).ConfigureAwait(false) is null) return ServiceResult.Fail(403, "无权移除该用户");
        }
        if (_options.SuperAdminOpenId.Length > 0 && target == _options.SuperAdminOpenId) return ServiceResult.Fail(403, "不能移除超级管理员");
        var now = Now();
        await using var tx = conn.BeginTransaction(deferred: false);
        int changed;
        await using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "UPDATE users SET temp_until=NULL, removed_at=$t, removed_by=$b, updated_at=$t WHERE openid=$o";
            cmd.Parameters.AddWithValue("$t", now); cmd.Parameters.AddWithValue("$b", admin.OpenId); cmd.Parameters.AddWithValue("$o", target);
            changed = await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        if (changed > 0)
        {
            await using var audit = conn.CreateCommand();
            audit.Transaction = tx;
            audit.CommandText = "INSERT INTO user_removal_records(openid,removed_by,removed_at,previous_role,reason) VALUES($o,$b,$t,'','admin_remove_temp_user')";
            audit.Parameters.AddWithValue("$o", target); audit.Parameters.AddWithValue("$b", admin.OpenId); audit.Parameters.AddWithValue("$t", now);
            await audit.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return ServiceResult.Ok(new JsonObject { ["success"] = true, ["message"] = "已移除该用户" });
    }

    public async Task<ServiceResult> AdminUserDetailAsync(AuthenticatedUser admin, string targetOpenid, CancellationToken ct = default)
    {
        if (!admin.IsAdmin) return ServiceResult.Fail(403, "仅限管理员操作");
        if (targetOpenid.Length == 0) return ServiceResult.Fail(400, "缺少 openid 参数");
        await using var conn = await _factory.OpenAsync(readOnly: true, cancellationToken: ct).ConfigureAwait(false);
        if (!admin.IsSuperAdmin)
        {
            await using var lic = conn.CreateCommand();
            lic.CommandText = "SELECT 1 FROM license_keys WHERE created_by=$c AND used_by=$o LIMIT 1";
            lic.Parameters.AddWithValue("$c", admin.OpenId); lic.Parameters.AddWithValue("$o", targetOpenid);
            if (await lic.ExecuteScalarAsync(ct).ConfigureAwait(false) is null) return ServiceResult.Fail(403, "无权查看该用户");
        }
        var sum = await ReadUserSummaryAsync(conn, targetOpenid, ct).ConfigureAwait(false);
        JsonObject? license = null;
        await using (var lk = conn.CreateCommand())
        {
            lk.CommandText = """
                SELECT lk.key,COALESCE(lk.type,'temp'),lk.created_at,CAST(lk.used_at AS TEXT),lk.expires_at,lk.validity_minutes,lk.created_by,COALESCE(u2.nickname,'')
                FROM license_keys lk LEFT JOIN users u2 ON lk.created_by=u2.openid
                WHERE lk.used_by=$o ORDER BY lk.id DESC LIMIT 1
                """;
            lk.Parameters.AddWithValue("$o", targetOpenid);
            await using var r = await lk.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (await r.ReadAsync(ct).ConfigureAwait(false))
            {
                var type = r.GetString(1); var expires = r.GetString(4);
                var permanent = sum.Role == "admin" || type == "admin";
                license = new JsonObject
                {
                    ["key"] = r.GetString(0), ["type"] = type, ["creator_openid"] = r.GetString(6), ["creator_nickname"] = r.GetString(7),
                    ["created_at"] = r.GetString(2), ["used_at"] = r.IsDBNull(3) ? null : r.GetString(3), ["expires_at"] = expires,
                    ["validity_minutes"] = r.GetInt32(5), ["expired"] = !permanent && !(expires.Length > 0 && string.CompareOrdinal(expires, Now()) > 0),
                };
            }
        }
        return ServiceResult.Ok(new JsonObject
        {
            ["success"] = true, ["openid"] = targetOpenid, ["nickname"] = sum.Nickname,
            ["avatar_url"] = AvatarUrl(targetOpenid, sum.AvatarPath), ["role"] = sum.Role,
            ["is_super"] = _options.SuperAdminOpenId.Length > 0 && targetOpenid == _options.SuperAdminOpenId, ["license_info"] = license,
        });
    }

    public async Task<ServiceResult> AdminUsersAsync(AuthenticatedUser admin, CancellationToken ct = default)
    {
        if (!admin.IsAdmin) return ServiceResult.Fail(403, "仅限管理员操作");
        await using var conn = await _factory.OpenAsync(readOnly: true, cancellationToken: ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT u.openid,u.nickname,u.avatar_path,
              (SELECT lk.key FROM license_keys lk WHERE lk.used_by=u.openid ORDER BY lk.used_at DESC LIMIT 1),
              (SELECT lk.used_at FROM license_keys lk WHERE lk.used_by=u.openid ORDER BY lk.used_at DESC LIMIT 1)
            FROM users u WHERE u.role='user' ORDER BY 5 DESC
            """;
        var users = new JsonArray();
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            var openid = r.GetString(0); var avatar = r.IsDBNull(2) ? "" : r.GetString(2); var lkey = r.IsDBNull(3) ? "" : r.GetString(3); var lat = r.IsDBNull(4) ? "" : r.GetString(4);
            users.Add(new JsonObject
            {
                ["openid"] = openid, ["nickname"] = r.IsDBNull(1) || r.GetString(1).Length == 0 ? "微信用户" : r.GetString(1),
                ["avatar_path"] = avatar, ["avatar_url"] = AvatarUrl(openid, avatar),
                ["license_key"] = lkey, ["licence_key"] = lkey, ["licensed_at"] = lat,
            });
        }
        return ServiceResult.Ok(new JsonObject { ["success"] = true, ["users"] = users, ["count"] = users.Count });
    }

    public async Task<ServiceResult> AdminAdminsAsync(AuthenticatedUser admin, int page, int pageSize, CancellationToken ct = default)
    {
        if (!admin.IsSuperAdmin) return ServiceResult.Fail(403, "仅限超级管理员操作");
        page = Math.Max(1, page); pageSize = Math.Clamp(pageSize, 1, 100);
        await using var conn = await _factory.OpenAsync(readOnly: true, cancellationToken: ct).ConfigureAwait(false);
        long total;
        await using (var count = conn.CreateCommand())
        {
            count.CommandText = "SELECT COUNT(*) FROM users WHERE role='admin'";
            total = Convert.ToInt64(await count.ExecuteScalarAsync(ct).ConfigureAwait(false), CultureInfo.InvariantCulture);
        }
        var admins = new JsonArray();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT openid,nickname,avatar_path,updated_at FROM users WHERE role='admin' ORDER BY updated_at DESC LIMIT $l OFFSET $off";
        cmd.Parameters.AddWithValue("$l", pageSize); cmd.Parameters.AddWithValue("$off", (page - 1) * pageSize);
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            var openid = r.GetString(0); var avatar = r.IsDBNull(2) ? "" : r.GetString(2);
            admins.Add(new JsonObject
            {
                ["openid"] = openid, ["nickname"] = r.IsDBNull(1) || r.GetString(1).Length == 0 ? "微信用户" : r.GetString(1),
                ["avatar_path"] = avatar, ["avatar_url"] = AvatarUrl(openid, avatar), ["updated_at"] = r.IsDBNull(3) ? "" : r.GetString(3),
                ["is_super"] = _options.SuperAdminOpenId.Length > 0 && openid == _options.SuperAdminOpenId,
            });
        }
        return ServiceResult.Ok(new JsonObject { ["success"] = true, ["admins"] = admins, ["count"] = admins.Count, ["total"] = total, ["page"] = page, ["page_size"] = pageSize });
    }

    public async Task<ServiceResult> AdminRemoveAdminAsync(AuthenticatedUser admin, JsonObject? data, CancellationToken ct = default)
    {
        if (!admin.IsSuperAdmin) return ServiceResult.Fail(403, "仅限超级管理员操作");
        var target = JsonRead.Str(data, "openid").Trim();
        if (target.Length == 0) return ServiceResult.Fail(400, "缺少 openid 参数");
        if (target == admin.OpenId) return ServiceResult.Fail(400, "不能移除超级管理员自己");
        await using var conn = await _factory.OpenAsync(cancellationToken: ct).ConfigureAwait(false);
        await using var tx = conn.BeginTransaction(deferred: false);
        await using (var exists = conn.CreateCommand())
        {
            exists.Transaction = tx;
            exists.CommandText = "SELECT 1 FROM users WHERE openid=$o AND role='admin'";
            exists.Parameters.AddWithValue("$o", target);
            if (await exists.ExecuteScalarAsync(ct).ConfigureAwait(false) is null) return ServiceResult.Fail(404, "用户不是管理员或不存在");
        }
        var now = Now();
        await using (var update = conn.CreateCommand())
        {
            update.Transaction = tx;
            update.CommandText = "UPDATE users SET role='guest', temp_until=NULL, removed_at=$t, removed_by=$b, updated_at=$t WHERE openid=$o";
            update.Parameters.AddWithValue("$t", now); update.Parameters.AddWithValue("$b", admin.OpenId); update.Parameters.AddWithValue("$o", target);
            await update.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        var hasAdminKey = false;
        await using (var check = conn.CreateCommand())
        {
            check.Transaction = tx;
            check.CommandText = "SELECT 1 FROM license_keys WHERE used_by=$o AND type='admin' LIMIT 1";
            check.Parameters.AddWithValue("$o", target);
            hasAdminKey = await check.ExecuteScalarAsync(ct).ConfigureAwait(false) is not null;
        }
        if (!hasAdminKey)
        {
            var archive = "ARCHIVED" + Convert.ToHexString(RandomNumberGenerator.GetBytes(3)).ToUpperInvariant();
            await using var ins = conn.CreateCommand();
            ins.Transaction = tx;
            ins.CommandText = "INSERT INTO license_keys(key,created_by,used_by,validity_minutes,created_at,expires_at,used_at,type,status) VALUES($k,$c,$u,0,$t,$t,$t,'admin','archived')";
            ins.Parameters.AddWithValue("$k", archive); ins.Parameters.AddWithValue("$c", admin.OpenId); ins.Parameters.AddWithValue("$u", target); ins.Parameters.AddWithValue("$t", now);
            await ins.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        await using (var audit = conn.CreateCommand())
        {
            audit.Transaction = tx;
            audit.CommandText = "INSERT INTO user_removal_records(openid,removed_by,removed_at,previous_role,reason) VALUES($o,$b,$t,'admin','super_admin_remove_admin')";
            audit.Parameters.AddWithValue("$o", target); audit.Parameters.AddWithValue("$b", admin.OpenId); audit.Parameters.AddWithValue("$t", now);
            await audit.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return ServiceResult.Ok(new JsonObject { ["success"] = true, ["message"] = "已移除该管理员权限" });
    }
}

public static class JsonRead
{
    private static JsonElement Element(JsonNode? node)
    {
        if (node is null) return default;
        try { return JsonSerializer.SerializeToElement(node); } catch (JsonException) { return default; }
    }
    public static string Str(JsonObject? obj, string key, string fallback = "")
    {
        var node = obj is not null && obj.TryGetPropertyValue(key, out var n) ? n : null;
        if (node is null) return fallback;
        var text = FlexibleValues.ReadString(Element(node));
        return text.Length == 0 ? fallback : text;
    }
    public static int Int(JsonObject? obj, string key, int fallback = 0)
    {
        var node = obj is not null && obj.TryGetPropertyValue(key, out var n) ? n : null;
        return node is null ? fallback : FlexibleValues.ReadInt(Element(node), fallback);
    }
    public static long Long(JsonObject? obj, string key, long fallback = 0)
    {
        var node = obj is not null && obj.TryGetPropertyValue(key, out var n) ? n : null;
        return node is null ? fallback : FlexibleValues.ReadLong(Element(node), fallback);
    }
    public static double Double(JsonObject? obj, string key, double fallback = 0)
    {
        var node = obj is not null && obj.TryGetPropertyValue(key, out var n) ? n : null;
        return node is null ? fallback : FlexibleValues.ReadDouble(Element(node), fallback);
    }
}
