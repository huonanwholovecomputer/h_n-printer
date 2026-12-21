using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Hn.Backend.Data;
using Microsoft.Data.Sqlite;

namespace Hn.Backend.Auth;

public enum TokenValidationStatus { Ok, Invalid, Expired, Revoked }

public sealed record LoginTokenValidation(TokenValidationStatus Status, string OpenId, int Version)
{
    public bool Ok => Status == TokenValidationStatus.Ok;
}

public sealed record IssuedLoginToken(string Token, string OpenId, int Version, DateTimeOffset ExpiresAt);

/// <summary>
/// 登录 Bearer 签名 token（HMAC-SHA256 header.payload.signature，载荷 o/v/j/exp；不依赖第三方包）。
/// 每次校验都按 token_versions 当前版本核对（退出全部设备/轮换后旧 token 立即 Revoked）。
/// 无时区时间统一北京时间字符串。
/// </summary>
public sealed class LoginTokenService
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromDays(7);
    private readonly SqliteConnectionFactory _factory;
    private readonly byte[] _key;
    private readonly TimeProvider _clock;
    private static readonly string HeaderPart = Base64Url(Encoding.UTF8.GetBytes("{\"alg\":\"HS256\",\"typ\":\"HN-LOGIN\"}"));

    public LoginTokenService(SqliteConnectionFactory factory, BackendOptions options, TimeProvider? clock = null)
    {
        _factory = factory;
        _key = Encoding.UTF8.GetBytes(options.LoginTokenSecret);
        if (_key.Length == 0) throw new ArgumentException("登录 token 签名密钥不能为空");
        _clock = clock ?? TimeProvider.System;
    }

    public async Task<IssuedLoginToken> IssueAsync(string openId, DateTimeOffset? expiresAt = null, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(openId)) throw new ArgumentException("openid 不能为空", nameof(openId));
        var version = await ReadVersionAsync(openId, cancellationToken).ConfigureAwait(false);
        var now = _clock.GetUtcNow();
        var expiry = expiresAt ?? now.Add(Lifetime);
        var payload = new JsonObject
        {
            ["o"] = openId,
            ["v"] = version,
            ["j"] = Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant(),
            ["exp"] = expiry.ToUnixTimeSeconds(),
        };
        var body = Base64Url(Encoding.UTF8.GetBytes(payload.ToJsonString()));
        var signed = HeaderPart + "." + body;
        var sig = Base64Url(HMACSHA256.HashData(_key, Encoding.UTF8.GetBytes(signed)));
        return new IssuedLoginToken(signed + "." + sig, openId, version, expiry);
    }

    public async Task<LoginTokenValidation> ValidateAsync(string? token, CancellationToken cancellationToken = default)
    {
        var raw = (token ?? "").Trim();
        var parts = raw.Split('.');
        if (parts.Length != 3 || parts[0] != HeaderPart) return new LoginTokenValidation(TokenValidationStatus.Invalid, "", 0);
        string expected;
        try
        {
            expected = Base64Url(HMACSHA256.HashData(_key, Encoding.UTF8.GetBytes(parts[0] + "." + parts[1])));
        }
        catch (Exception exception) when (exception is FormatException or ArgumentException)
        {
            return new LoginTokenValidation(TokenValidationStatus.Invalid, "", 0);
        }
        var actualBytes = Encoding.ASCII.GetBytes(parts[2]);
        var expectedBytes = Encoding.ASCII.GetBytes(expected);
        if (actualBytes.Length != expectedBytes.Length || !CryptographicOperations.FixedTimeEquals(actualBytes, expectedBytes))
            return new LoginTokenValidation(TokenValidationStatus.Invalid, "", 0);
        try
        {
            var json = Encoding.UTF8.GetString(FromBase64Url(parts[1]));
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var openId = root.TryGetProperty("o", out var o) && o.ValueKind == JsonValueKind.String ? o.GetString() ?? "" : "";
            var version = root.TryGetProperty("v", out var vEl) ? Hn.Contracts.Json.FlexibleJson.ReadInt(vEl) : 0;
            var exp = root.TryGetProperty("exp", out var expEl) ? Hn.Contracts.Json.FlexibleJson.ReadLong(expEl) : 0;
            if (openId.Length == 0) return new LoginTokenValidation(TokenValidationStatus.Invalid, "", 0);
            var now = _clock.GetUtcNow().ToUnixTimeSeconds();
            if (exp <= now) return new LoginTokenValidation(TokenValidationStatus.Expired, openId, version);
            var current = await ReadVersionAsync(openId, cancellationToken).ConfigureAwait(false);
            if (version != current) return new LoginTokenValidation(TokenValidationStatus.Revoked, openId, version);
            return new LoginTokenValidation(TokenValidationStatus.Ok, openId, version);
        }
        catch (Exception exception) when (exception is FormatException or JsonException or ArgumentException)
        {
            return new LoginTokenValidation(TokenValidationStatus.Invalid, "", 0);
        }
    }

    public async Task<int> ReadVersionAsync(string openId, CancellationToken cancellationToken = default)
    {
        await using var conn = await _factory.OpenAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT version FROM token_versions WHERE openid=$o";
        cmd.Parameters.AddWithValue("$o", openId);
        var value = await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return value is null or DBNull ? 0 : Convert.ToInt32(value, CultureInfo.InvariantCulture);
    }

    /// <summary>退出全部设备：递增 token_version，旧 signed token 立即失效；返回新版本。</summary>
    public async Task<int> RevokeAllAsync(string openId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(openId)) throw new ArgumentException("openid 不能为空", nameof(openId));
        await using var conn = await _factory.OpenAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        await using var tx = conn.BeginTransaction(deferred: false);
        int next;
        await using (var read = conn.CreateCommand())
        {
            read.Transaction = tx;
            read.CommandText = "SELECT version FROM token_versions WHERE openid=$o";
            read.Parameters.AddWithValue("$o", openId);
            var v = await read.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            next = (v is null or DBNull ? 0 : Convert.ToInt32(v, CultureInfo.InvariantCulture)) + 1;
        }
        await using (var write = conn.CreateCommand())
        {
            write.Transaction = tx;
            write.CommandText = """
                INSERT INTO token_versions(openid,version,updated_at) VALUES($o,$v,$t)
                ON CONFLICT(openid) DO UPDATE SET version=excluded.version, updated_at=excluded.updated_at
                """;
            write.Parameters.AddWithValue("$o", openId);
            write.Parameters.AddWithValue("$v", next);
            write.Parameters.AddWithValue("$t", DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
            await write.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return next;
    }

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    private static byte[] FromBase64Url(string value)
    {
        var s = value.Replace('-', '+').Replace('_', '/');
        s = (s.Length % 4) switch { 2 => s + "==", 3 => s + "=", 0 => s, _ => throw new FormatException("bad base64url") };
        return Convert.FromBase64String(s);
    }
}

public sealed record DeviceTokenIssue(string ClientId, string Token, IReadOnlyList<string> Scopes, string Label, string IssuedAt);
public sealed record DevicePrincipal(string ClientId, IReadOnlySet<string> Scopes, bool Legacy, string Label)
{
    public bool HasScope(string scope) => Scopes.Contains(scope);
}

/// <summary>
/// 设备 token 主权：只落 SHA-256 域分离哈希，明文只在签发响应一次；重签覆盖旧哈希（旧 token 立即失效），
/// 吊销清空哈希并写 revoked_at。日志只记 client_id/scopes，绝不记明文 token/哈希。
/// </summary>
public sealed class DeviceTokenService
{
    private static readonly string[] AllowedScopes = { "print", "admin" };
    private readonly SqliteConnectionFactory _factory;
    private readonly BackendOptions _options;
    private readonly ILogger<DeviceTokenService> _logger;

    public DeviceTokenService(SqliteConnectionFactory factory, BackendOptions options, ILogger<DeviceTokenService> logger)
    {
        _factory = factory;
        _options = options;
        _logger = logger;
    }

    public static string HashToken(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("hn-printer:" + token))).ToLowerInvariant();

    public async Task<DeviceTokenIssue> IssueAsync(string clientId, string? label, IReadOnlyList<string>? scopes, CancellationToken cancellationToken = default)
    {
        var cid = (clientId ?? "").Trim();
        if (cid.Length is < 1 or > 64) throw new ArgumentException("client_id 无效（1-64 字符）", nameof(clientId));
        var normalizedScopes = scopes is null ? AllowedScopes.ToList() : scopes.Select(s => (s ?? "").Trim().ToLowerInvariant()).Distinct().ToList();
        if (normalizedScopes.Count == 0 || normalizedScopes.Any(s => !AllowedScopes.Contains(s)))
            throw new ArgumentException("scopes 只能包含 print/admin 且不能为空", nameof(scopes));
        var cleanLabel = (label ?? "").Trim();
        if (cleanLabel.Length > 64) cleanLabel = cleanLabel[..64];
        var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var now = DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        await using var conn = await _factory.OpenAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        await using var tx = conn.BeginTransaction(deferred: false);
        await using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO device_tokens(client_id,token_hash,scopes,label,issued_at,revoked_at)
                VALUES($c,$h,$s,$l,$i,'')
                ON CONFLICT(client_id) DO UPDATE SET
                    token_hash=excluded.token_hash, scopes=excluded.scopes,
                    label=CASE WHEN excluded.label<>'' THEN excluded.label ELSE device_tokens.label END,
                    issued_at=excluded.issued_at, revoked_at=''
                """;
            cmd.Parameters.AddWithValue("$c", cid);
            cmd.Parameters.AddWithValue("$h", HashToken(token));
            cmd.Parameters.AddWithValue("$s", string.Join(",", normalizedScopes));
            cmd.Parameters.AddWithValue("$l", cleanLabel);
            cmd.Parameters.AddWithValue("$i", now);
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        _logger.LogInformation("device token issued/rotated client_id={ClientId} scopes={Scopes}", cid, string.Join(",", normalizedScopes));
        return new DeviceTokenIssue(cid, token, normalizedScopes, cleanLabel, now);
    }

    public async Task<DevicePrincipal?> AuthenticateAsync(string? token, string? clientIdHeader, CancellationToken cancellationToken = default)
    {
        var raw = (token ?? "").Trim();
        var suppliedClient = (clientIdHeader ?? "").Trim();
        if (raw.Length == 0) return null;
        if (!string.IsNullOrEmpty(_options.LegacyPrinterToken) &&
            CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(raw), Encoding.UTF8.GetBytes(_options.LegacyPrinterToken)))
        {
            // 全局迁移 token（灰度过渡）：兼容携带 X-Client-Id 的老客户端，principal.ClientId 取该头值；
            // 仅 publisher 域由 RequirePublisherAsync 依据 principal.Legacy 明确拒绝（返回 DEVICE_TOKEN_REQUIRED）。
            return new DevicePrincipal(suppliedClient, new HashSet<string>(AllowedScopes, StringComparer.Ordinal), true, "legacy");
        }
        await using var conn = await _factory.OpenAsync(readOnly: false, cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT client_id, scopes, label, revoked_at FROM device_tokens WHERE token_hash=$h AND token_hash<>'' AND revoked_at=''";
        cmd.Parameters.AddWithValue("$h", HashToken(raw));
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) return null;
        var cid = reader.GetString(0);
        if (!string.IsNullOrEmpty(suppliedClient) && !string.Equals(suppliedClient, cid, StringComparison.Ordinal)) return null;
        var scopes = new HashSet<string>((reader.IsDBNull(1) ? "" : reader.GetString(1)).Split(',', StringSplitOptions.RemoveEmptyEntries).Select(s => s.Trim()).Where(s => AllowedScopes.Contains(s)), StringComparer.Ordinal);
        if (scopes.Count == 0) return null;
        return new DevicePrincipal(cid, scopes, false, reader.IsDBNull(2) ? "" : reader.GetString(2));
    }

    public async Task<bool> RevokeAsync(string clientId, CancellationToken cancellationToken = default)
    {
        var cid = (clientId ?? "").Trim();
        if (cid.Length == 0) return false;
        var now = DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        await using var conn = await _factory.OpenAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE device_tokens SET revoked_at=$r, token_hash='' WHERE client_id=$c AND token_hash<>''";
        cmd.Parameters.AddWithValue("$r", now);
        cmd.Parameters.AddWithValue("$c", cid);
        var changed = await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        if (changed > 0) _logger.LogInformation("device token revoked client_id={ClientId}", cid);
        return changed > 0;
    }
}
