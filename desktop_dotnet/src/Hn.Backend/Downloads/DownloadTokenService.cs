using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Hn.Backend.Auth;
using Hn.Backend.Data;
using Hn.Backend.Users;

namespace Hn.Backend.Downloads;

/// <summary>对象存储预签名直链生成抽象（真实 COS 不可在本机闭环；默认未配置返回 null）。</summary>
public interface IDownloadUrlSigner
{
    string? Presign(string version, int ttlSeconds);
}

public sealed class NullDownloadUrlSigner : IDownloadUrlSigner
{
    public string? Presign(string version, int ttlSeconds) => null;
}

/// <summary>
/// 下载令牌通道（P4-D）：/api/dl/grant 用下载码换 10 分钟令牌；/dl/&lt;token&gt; 校验过期/次数/作废后 302 到预签名直链。
/// 令牌只存 SHA-256 哈希；真实 COS 经可注入 IDownloadUrlSigner，测试用 Fake 验 302/过期/作废/410。
/// </summary>
public sealed partial class DownloadTokenService
{
    public const int CodeLength = 8;
    private static readonly TimeSpan Beijing = TimeSpan.FromHours(8);
    private readonly SqliteConnectionFactory _factory;
    private readonly BackendOptions _options;
    private readonly IDownloadUrlSigner _signer;
    private readonly InMemoryRateLimiter _limiter;
    private readonly TimeProvider _clock;

    public DownloadTokenService(SqliteConnectionFactory factory, BackendOptions options, IDownloadUrlSigner? signer, InMemoryRateLimiter limiter, TimeProvider? clock = null)
    { _factory = factory; _options = options; _signer = signer ?? new NullDownloadUrlSigner(); _limiter = limiter; _clock = clock ?? TimeProvider.System; }

    private DateTimeOffset Now => _clock.GetUtcNow().ToOffset(Beijing);
    private string NowText() => Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
    private string TodayStart() => Now.ToString("yyyy-MM-dd 00:00:00", CultureInfo.InvariantCulture);
    private bool Ready => _options.DownloadCosReady && _signer is not NullDownloadUrlSigner;

    [GeneratedRegex("^\\d+(\\.\\d+){1,3}$")] private static partial Regex VersionRegex();
    public static string NormalizeCode(string? raw) => new string((raw ?? "").Trim().ToUpperInvariant().Where(c => char.IsAsciiLetterOrDigit(c)).ToArray());
    public static string HashToken(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token))).ToLowerInvariant();

    private static ServiceResult Fail(string code, string message, int status) =>
        new(status, new JsonObject { ["success"] = false, ["code"] = code, ["message"] = message });

    public async Task<ServiceResult> GrantAsync(JsonObject? data, string? ip, string? remoteIp, CancellationToken ct = default)
    {
        var github = _options.DownloadGithubUrl;
        if (!Ready) return Fail("cos_not_configured", "COS 下载通道未配置，请改从 GitHub Release 下载", 503);
        if (!_limiter.TryAcquire("dl_grant:" + (ip ?? remoteIp ?? "unknown"), 20, TimeSpan.FromSeconds(600)))
            return Fail("rate_limited", "请求过于频繁，请稍后再试", 429);
        data ??= new JsonObject();
        var code = NormalizeCode(data["code"]?.ToString());
        var version = (data["version"]?.ToString() ?? "").Trim();
        var hwid = Regex.Replace(data["hwid"]?.ToString() ?? "", "[^0-9A-Za-z_\\-]", "");
        if (hwid.Length > 96) hwid = hwid[..96];
        if (code.Length != CodeLength) return Fail("invalid_code", "下载码不正确", 400);
        if (!VersionRegex().IsMatch(version)) return Fail("bad_version", "版本号不正确", 400);
        var now = Now; var nowText = NowText();
        await using var conn = await _factory.OpenAsync(cancellationToken: ct).ConfigureAwait(false);
        // 配额/使用次数/设备上限/写令牌/更新 used_count 全部在同一 BEGIN IMMEDIATE 事务内，
        // 并发申请不能超发（SQLite 写锁串行化 + 条件更新二次守卫）。
        await using var tx = conn.BeginTransaction(deferred: false);
        if (!await ChannelEnabledAsync(conn, tx, ct).ConfigureAwait(false)) return Fail("channel_closed", "下载通道已关闭，请改从 GitHub Release 下载", 403);
        long codeId; int maxUses, maxDevices, usedCount; string expiresAt, status;
        await using (var find = conn.CreateCommand())
        {
            find.Transaction = tx;
            find.CommandText = "SELECT id, status, expires_at, max_uses, used_count, max_devices FROM download_codes WHERE code=$c";
            find.Parameters.AddWithValue("$c", code);
            await using var r = await find.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (!await r.ReadAsync(ct).ConfigureAwait(false)) return Fail("invalid_code", "下载码不正确", 400);
            codeId = r.GetInt64(0); status = r.IsDBNull(1) ? "" : r.GetString(1); expiresAt = r.IsDBNull(2) ? "" : r.GetString(2);
            maxUses = r.IsDBNull(3) ? 0 : r.GetInt32(3); usedCount = r.IsDBNull(4) ? 0 : r.GetInt32(4); maxDevices = r.IsDBNull(5) ? 0 : r.GetInt32(5);
        }
        if (status == "revoked") return Fail("code_revoked", "该下载码已作废，请联系管理员", 403);
        if (expiresAt.Length > 0 && (!DateTime.TryParseExact(expiresAt, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var exp) || exp <= now.DateTime))
            return Fail("code_expired", "下载码已过期，请向管理员索取新码", 403);
        if (maxUses > 0 && usedCount >= maxUses) return Fail("code_exhausted", "该下载码的使用次数已用完", 403);
        if (_options.DownloadDailyQuota > 0)
        {
            await using var quota = conn.CreateCommand();
            quota.Transaction = tx;
            quota.CommandText = "SELECT COUNT(*) FROM download_grants WHERE created_at>=$t";
            quota.Parameters.AddWithValue("$t", TodayStart());
            if (Convert.ToInt32(await quota.ExecuteScalarAsync(ct).ConfigureAwait(false), CultureInfo.InvariantCulture) >= _options.DownloadDailyQuota)
                return Fail("daily_quota", "今日 COS 下载额度已用完，请改从 GitHub Release 下载", 429);
        }
        if (maxDevices > 0)
        {
            if (hwid.Length == 0) return Fail("device_required", "缺少设备标识，请重新打开客户端", 400);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            await using var sc = conn.CreateCommand();
            sc.Transaction = tx;
            sc.CommandText = "SELECT DISTINCT hwid FROM download_grants WHERE code_id=$id AND hwid<>''";
            sc.Parameters.AddWithValue("$id", codeId);
            await using var r = await sc.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false)) seen.Add(r.GetString(0));
            if (!seen.Contains(hwid) && seen.Count >= maxDevices) return Fail("device_limit", "该下载码已绑定其他设备，请联系管理员", 403);
        }
        var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var ttl = Math.Clamp(_options.DownloadTokenTtlSeconds, 30, 3600);
        var expires = now.AddSeconds(ttl);
        await using (var ins = conn.CreateCommand())
        {
            ins.Transaction = tx;
            ins.CommandText = "INSERT INTO download_grants(token_hash, code_id, version, hwid, ip, ua, created_at, expires_at) VALUES($h,$id,$v,$hw,$ip,$ua,$c,$e)";
            ins.Parameters.AddWithValue("$h", HashToken(token)); ins.Parameters.AddWithValue("$id", codeId); ins.Parameters.AddWithValue("$v", version);
            ins.Parameters.AddWithValue("$hw", hwid); ins.Parameters.AddWithValue("$ip", ip ?? remoteIp ?? ""); ins.Parameters.AddWithValue("$ua", "");
            ins.Parameters.AddWithValue("$c", nowText); ins.Parameters.AddWithValue("$e", expires.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
            await ins.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        int devices;
        await using (var count = conn.CreateCommand())
        {
            count.Transaction = tx; count.CommandText = "SELECT COUNT(DISTINCT hwid) FROM download_grants WHERE code_id=$id AND hwid<>''";
            count.Parameters.AddWithValue("$id", codeId);
            devices = Convert.ToInt32(await count.ExecuteScalarAsync(ct).ConfigureAwait(false), CultureInfo.InvariantCulture);
        }
        await using (var upd = conn.CreateCommand())
        {
            upd.Transaction = tx; upd.CommandText = "UPDATE download_codes SET used_count=used_count+1, last_used_at=$t, device_count=$d WHERE id=$id AND (max_uses<=0 OR used_count < max_uses)";
            upd.Parameters.AddWithValue("$t", nowText); upd.Parameters.AddWithValue("$d", devices); upd.Parameters.AddWithValue("$id", codeId);
            var affected = await upd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            // 条件更新兜底：并发事务下仍保证 max_uses 不被突破（否则回滚刚插入的 grant）。
            if (affected != 1)
                return Fail("code_exhausted", "该下载码的使用次数已用完", 403);
        }
        await tx.CommitAsync(ct).ConfigureAwait(false);
        var baseUrl = (_options.DownloadBaseUrl ?? "").TrimEnd('/');
        return new ServiceResult(200, new JsonObject
        {
            ["success"] = true, ["version"] = version, ["url"] = $"{baseUrl}/dl/{token}", ["expires_in"] = ttl,
            ["expires_at"] = expires.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture), ["github_url"] = github,
        });
    }

    public sealed record DownloadFetch(int Status, string? Location, string? ErrorMessage);

    public async Task<DownloadFetch> FetchAsync(string token, CancellationToken ct = default)
    {
        if (!Ready) return new DownloadFetch(503, null, "COS 下载通道未配置");
        await using var conn = await _factory.OpenAsync(cancellationToken: ct).ConfigureAwait(false);
        await using var tx = conn.BeginTransaction(deferred: false);
        if (!await ChannelEnabledAsync(conn, tx, ct).ConfigureAwait(false)) return new DownloadFetch(403, null, "下载通道已关闭，请改从 GitHub Release 下载");
        long id, codeId; string expiresAt; int hits, maxHits = _options.DownloadTokenMaxHits; string version;
        await using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT id, code_id, expires_at, hit_count, version FROM download_grants WHERE token_hash=$h";
            cmd.Parameters.AddWithValue("$h", HashToken(token ?? ""));
            await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (!await r.ReadAsync(ct).ConfigureAwait(false)) return new DownloadFetch(404, null, "下载链接无效或已被清理");
            id = r.GetInt64(0); codeId = r.GetInt64(1); expiresAt = r.IsDBNull(2) ? "" : r.GetString(2); hits = r.IsDBNull(3) ? 0 : r.GetInt32(3); version = r.IsDBNull(4) ? "" : r.GetString(4);
        }
        var now = Now;
        if (!DateTime.TryParseExact(expiresAt, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var exp) || exp <= now.DateTime)
            return new DownloadFetch(410, null, "下载链接已过期，请回到客户端重新申请");
        await using (var code = conn.CreateCommand())
        {
            code.Transaction = tx;
            code.CommandText = "SELECT status FROM download_codes WHERE id=$id"; code.Parameters.AddWithValue("$id", codeId);
            var status = await code.ExecuteScalarAsync(ct).ConfigureAwait(false) as string;
            if (status is null || status == "revoked") return new DownloadFetch(403, null, "该下载码已作废，请联系管理员");
        }
        if (hits >= maxHits) return new DownloadFetch(429, null, "下载链接使用次数过多，请回到客户端重新申请");
        var updateText = NowText();
        await using (var upd = conn.CreateCommand())
        {
            // 原子条件自增：并发点击不能突破 DownloadTokenMaxHits。
            upd.CommandText = "UPDATE download_grants SET hit_count=hit_count+1, consumed_at=CASE WHEN consumed_at='' THEN $t ELSE consumed_at END WHERE id=$id AND hit_count < $max";
            upd.Parameters.AddWithValue("$t", updateText); upd.Parameters.AddWithValue("$id", id); upd.Parameters.AddWithValue("$max", Math.Max(1, maxHits));
            if (await upd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) != 1)
                return new DownloadFetch(429, null, "下载链接使用次数过多，请回到客户端重新申请");
        }
        // COS 预签名直链短 TTL 走 UPDATE_COS_URL_TTL 配置（默认 180s，最长 900s），与下载令牌自身有效期分离。
        var ttl = Math.Clamp(_options.CosUrlTtlSeconds, 30, 900);
        var url = _signer.Presign(version, ttl);
        if (string.IsNullOrEmpty(url)) return new DownloadFetch(503, null, "COS 下载通道未配置");
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return new DownloadFetch(302, url, null);
    }

    /// <summary>下载总闸：app_flags `dl_channel_enabled` 有值时优先（管理端 switch 持久化），否则取配置默认。</summary>
    private async Task<bool> ChannelEnabledAsync(Microsoft.Data.Sqlite.SqliteConnection conn, Microsoft.Data.Sqlite.SqliteTransaction tx, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT value FROM app_flags WHERE key='dl_channel_enabled'";
        var raw = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) as string;
        if (raw is null) return _options.DownloadChannelEnabled;
        return raw.Trim().ToLowerInvariant() is "1" or "true" or "yes" or "on";
    }
}
