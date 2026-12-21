using System.Collections.Concurrent;
using System.Globalization;
using Hn.Backend.Data;
using Microsoft.Data.Sqlite;

namespace Hn.Backend.Auth;

public sealed record AuthenticatedUser(string OpenId, string Role, bool IsSuperAdmin, string TempUntil)
{
    public bool IsAdmin => Role == "admin";
    public bool HasPrinterAccess => Role is "admin" or "user";
}

public sealed record AuthFailure(int StatusCode, string Message, string Code = "");

/// <summary>
/// 统一鉴权入口：Bearer 登录 token（token_versions 防踢下线 + ADMIN_OPENIDS/超管 + 临时授权）、
/// 设备 X-Printer-Token（仅请求头；per-device 哈希或配置的 legacy 全局迁移 token；X-Client-Id 若给出必须匹配）。
/// 只返回结构化失败，由端点统一包 {success:false,message}。
/// </summary>
public sealed class AuthService
{
    private readonly SqliteConnectionFactory _factory;
    private readonly BackendOptions _options;
    private readonly LoginTokenService _loginTokens;
    private readonly DeviceTokenService _deviceTokens;

    public AuthService(SqliteConnectionFactory factory, BackendOptions options, LoginTokenService loginTokens, DeviceTokenService deviceTokens)
    {
        _factory = factory;
        _options = options;
        _loginTokens = loginTokens;
        _deviceTokens = deviceTokens;
    }

    public static string NowBeijing() => DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    public async Task<AuthenticatedUser> ResolveUserAsync(string openId, CancellationToken cancellationToken = default)
    {
        var isSuper = _options.SuperAdminOpenId.Length > 0 && string.Equals(openId, _options.SuperAdminOpenId, StringComparison.Ordinal);
        var roleFromConfig = isSuper || _options.AdminOpenIds.Contains(openId, StringComparer.Ordinal);
        await using var conn = await _factory.OpenAsync(readOnly: true, cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT role, COALESCE(temp_until,''), COALESCE(removed_at,''), COALESCE(removed_by,'') FROM users WHERE openid=$o";
        cmd.Parameters.AddWithValue("$o", openId);
        string? dbRole = null; string temp = ""; string removedAt = "";
        await using (var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                dbRole = reader.IsDBNull(0) ? "" : reader.GetString(0);
                temp = reader.IsDBNull(1) ? "" : reader.GetString(1);
                removedAt = reader.IsDBNull(2) ? "" : reader.GetString(2);
            }
        }
        var role = "guest";
        if (roleFromConfig || string.Equals(dbRole, "admin", StringComparison.Ordinal)) role = "admin";
        else if (string.Equals(dbRole, "user", StringComparison.Ordinal)) role = "user";
        else if (removedAt.Length == 0 && temp.Length > 0 && string.CompareOrdinal(temp, NowBeijing()) > 0) role = "user";
        return new AuthenticatedUser(openId, role, isSuper, temp);
    }

    public async Task<(AuthenticatedUser? User, AuthFailure? Failure)> AuthenticateUserAsync(HttpContext context, CancellationToken cancellationToken = default)
    {
        var header = context.Request.Headers.Authorization.ToString();
        if (!header.StartsWith("Bearer ", StringComparison.Ordinal))
            return (null, new AuthFailure(401, "未登录，请先授权"));
        var token = header["Bearer ".Length..].Trim();
        if (token.Length == 0) return (null, new AuthFailure(401, "未登录，请先授权"));
        var validation = await _loginTokens.ValidateAsync(token, cancellationToken).ConfigureAwait(false);
        if (!validation.Ok)
        {
            return validation.Status switch
            {
                TokenValidationStatus.Expired => (null, new AuthFailure(401, "登录已过期，请重新登录")),
                TokenValidationStatus.Revoked => (null, new AuthFailure(401, "登录已失效，请重新登录")),
                _ => (null, new AuthFailure(401, "无效的登录凭证")),
            };
        }
        return (await ResolveUserAsync(validation.OpenId, cancellationToken).ConfigureAwait(false), null);
    }

    /// <summary>
    /// 媒体端点鉴权（小程序 &lt;image src&gt; / WebView &lt;img&gt; 带不了请求头）：Authorization Bearer 优先，
    /// 其次查询串 ?token= / ?access_token=（同一套登录令牌校验，过期/撤销/被移除用户一律 401；不回显具体失败原因）。
    /// </summary>
    public async Task<(AuthenticatedUser? User, AuthFailure? Failure)> AuthenticateMediaUserAsync(HttpContext context, CancellationToken cancellationToken = default)
    {
        var header = context.Request.Headers.Authorization.ToString();
        var token = header.StartsWith("Bearer ", StringComparison.Ordinal) ? header["Bearer ".Length..].Trim() : "";
        if (token.Length == 0) token = (context.Request.Query["token"].ToString() ?? "").Trim();
        if (token.Length == 0) token = (context.Request.Query["access_token"].ToString() ?? "").Trim();
        if (token.Length == 0) return (null, new AuthFailure(401, "未登录，请先授权"));
        try
        {
            var validation = await _loginTokens.ValidateAsync(token, cancellationToken).ConfigureAwait(false);
            if (!validation.Ok) return (null, new AuthFailure(401, "未登录，请先授权"));
            var user = await ResolveUserAsync(validation.OpenId, cancellationToken).ConfigureAwait(false);
            return (user, null);
        }
        catch (Exception exception) when (exception is FormatException or ArgumentException)
        {
            return (null, new AuthFailure(401, "未登录，请先授权"));
        }
    }

    public async Task<(AuthenticatedUser? User, AuthFailure? Failure)> RequirePrinterAccessAsync(HttpContext context, CancellationToken cancellationToken = default)
    {
        var (user, failure) = await AuthenticateUserAsync(context, cancellationToken).ConfigureAwait(false);
        if (user is null) return (null, failure);
        if (!user.HasPrinterAccess) return (null, new AuthFailure(403, "请先出示管理员许可"));
        return (user, null);
    }

    public async Task<(AuthenticatedUser? User, AuthFailure? Failure)> RequireAdminAsync(HttpContext context, CancellationToken cancellationToken = default)
    {
        var (user, failure) = await AuthenticateUserAsync(context, cancellationToken).ConfigureAwait(false);
        if (user is null) return (null, failure);
        if (!user.IsAdmin) return (null, new AuthFailure(403, "仅限管理员操作"));
        return (user, null);
    }

    public async Task<(AuthenticatedUser? User, AuthFailure? Failure)> RequireSuperAdminAsync(HttpContext context, CancellationToken cancellationToken = default)
    {
        var (user, failure) = await RequireAdminAsync(context, cancellationToken).ConfigureAwait(false);
        if (user is null) return (null, failure);
        if (!user.IsSuperAdmin) return (null, new AuthFailure(403, "仅限超级管理员操作"));
        return (user, null);
    }

    public async Task<(DevicePrincipal? Device, AuthFailure? Failure)> AuthenticateDeviceAsync(HttpContext context, CancellationToken cancellationToken = default)
    {
        // 安全口径：token 只认 X-Printer-Token 请求头，绝不受 ?token= 或 body token 影响。
        var token = context.Request.Headers["X-Printer-Token"].ToString();
        if (string.IsNullOrWhiteSpace(token)) return (null, new AuthFailure(403, "token 无效"));
        var clientHeader = context.Request.Headers["X-Client-Id"].ToString();
        var principal = await _deviceTokens.AuthenticateAsync(token, clientHeader, cancellationToken).ConfigureAwait(false);
        if (principal is null) return (null, new AuthFailure(403, "token 无效"));
        return (principal, null);
    }

    public async Task<(DevicePrincipal? Device, AuthFailure? Failure)> RequireDeviceScopeAsync(HttpContext context, string scope, CancellationToken cancellationToken = default)
    {
        var (device, failure) = await AuthenticateDeviceAsync(context, cancellationToken).ConfigureAwait(false);
        if (device is null) return (null, failure);
        if (!device.HasScope(scope)) return (null, new AuthFailure(403, "token 无效或缺少 " + scope + " 权限"));
        return (device, null);
    }
}

public sealed class InMemoryRateLimiter
{
    private sealed class Bucket
    {
        public readonly Queue<DateTimeOffset> Times = new();
        public DateTimeOffset LastSeen;
    }
    private readonly ConcurrentDictionary<string, Bucket> _buckets = new(StringComparer.Ordinal);
    private readonly TimeProvider _clock;
    private long _ops;
    public InMemoryRateLimiter(TimeProvider? clock = null) => _clock = clock ?? TimeProvider.System;

    public bool TryAcquire(string key, int maxCount, TimeSpan window)
    {
        if (maxCount <= 0 || window <= TimeSpan.Zero) return true;
        var now = _clock.GetUtcNow();
        var bucket = _buckets.GetOrAdd(key, _ => new Bucket());
        bool allowed;
        lock (bucket)
        {
            var q = bucket.Times;
            while (q.Count > 0 && now - q.Peek() >= window) q.Dequeue();
            bucket.LastSeen = now;
            if (q.Count >= maxCount) allowed = false;
            else { q.Enqueue(now); allowed = true; }
        }
        // 定期清理长期不再被访问的空桶，防止 2 GB 机器上无限增长的限流 key 泄漏内存。
        if ((Interlocked.Increment(ref _ops) & 127) == 0) SweepStale(now);
        return allowed;
    }

    private void SweepStale(DateTimeOffset now)
    {
        var cutoff = now - TimeSpan.FromHours(1);
        foreach (var kv in _buckets)
        {
            var stale = false;
            lock (kv.Value)
            {
                if (kv.Value.LastSeen <= cutoff)
                {
                    // 防御性裁剪：只移除所有条目均已超过最长常见窗口且桶长期空闲的 key。
                    if (kv.Value.Times.Count == 0) stale = true;
                    else if (now - kv.Value.Times.Peek() > TimeSpan.FromHours(1) && now - kv.Value.LastSeen > TimeSpan.FromHours(1)) stale = true;
                }
            }
            if (stale) ((ICollection<KeyValuePair<string, Bucket>>)_buckets).Remove(kv);
        }
    }
}
