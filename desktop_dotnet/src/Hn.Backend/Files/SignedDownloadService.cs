using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Hn.Backend.Data;
using Hn.Backend.Users;

namespace Hn.Backend.Files;

/// <summary>
/// 签名下载令牌（/api/download/&lt;file_id&gt;?t=）：HMAC-SHA256 绑定 file_id + openid + 可选 task_id，1 小时过期。
/// 与登录 token 域分离（不同派生密钥）；校验失败/过期/绑定不符 403 并写文件访问审计 denied。
/// </summary>
public sealed class SignedDownloadService
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromHours(1);
    private readonly byte[] _key;
    private readonly SqliteConnectionFactory _factory;
    private readonly FileStorageService _storage;
    private readonly FileAuditService _audit;
    private readonly TimeProvider _clock;

    public SignedDownloadService(BackendOptions options, SqliteConnectionFactory factory, FileStorageService storage, FileAuditService audit, TimeProvider? clock = null)
    {
        _key = SHA256.HashData(Encoding.UTF8.GetBytes("hn-download:" + options.LoginTokenSecret));
        _factory = factory; _storage = storage; _audit = audit; _clock = clock ?? TimeProvider.System;
    }

    private static string B64(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    private static byte[] FromB64(string text)
    {
        var s = text.Replace('-', '+').Replace('_', '/');
        s = (s.Length % 4) switch { 2 => s + "==", 3 => s + "=", 0 => s, _ => throw new FormatException("bad base64url") };
        return Convert.FromBase64String(s);
    }

    public string Sign(string fileId, string openId, long? taskId = null, DateTimeOffset? expiresAt = null)
    {
        var exp = (expiresAt ?? _clock.GetUtcNow().Add(Lifetime)).ToUnixTimeSeconds();
        var payload = new JsonObject { ["f"] = fileId, ["o"] = openId ?? "", ["t"] = taskId, ["exp"] = exp };
        var body = B64(Encoding.UTF8.GetBytes(payload.ToJsonString()));
        var sig = B64(HMACSHA256.HashData(_key, Encoding.UTF8.GetBytes(body)));
        return body + "." + sig;
    }

    public sealed record SignedPayload(string FileId, string OpenId, long? TaskId, bool Valid);

    public SignedPayload Parse(string? token)
    {
        var raw = (token ?? "").Trim();
        var parts = raw.Split('.');
        if (parts.Length != 2) return new SignedPayload("", "", null, false);
        try
        {
            var expected = B64(HMACSHA256.HashData(_key, Encoding.UTF8.GetBytes(parts[0])));
            var a = Encoding.ASCII.GetBytes(expected); var b = Encoding.ASCII.GetBytes(parts[1]);
            if (a.Length != b.Length || !CryptographicOperations.FixedTimeEquals(a, b)) return new SignedPayload("", "", null, false);
            var root = JsonNode.Parse(Encoding.UTF8.GetString(FromB64(parts[0]))) as JsonObject;
            if (root is null) return new SignedPayload("", "", null, false);
            var fid = root["f"]?.ToString() ?? "";
            var openid = root["o"]?.ToString() ?? "";
            long? taskId = root["t"] is JsonValue tv && long.TryParse(tv.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var t) ? t : null;
            var exp = root["exp"] is JsonValue ev && long.TryParse(ev.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var e) ? e : 0;
            if (exp <= _clock.GetUtcNow().ToUnixTimeSeconds()) return new SignedPayload(fid, openid, taskId, false);
            return new SignedPayload(fid, openid, taskId, fid.Length > 0);
        }
        catch (Exception exception) when (exception is FormatException or JsonException or ArgumentException) { return new SignedPayload("", "", null, false); }
    }

    public sealed record DownloadOutcome(ServiceResult? Error, string? PhysicalPath, string? OriginalName);

    public async Task<DownloadOutcome> OpenAsync(string fileId, string? token, CancellationToken ct = default)
    {
        var payload = Parse(token);
        if (!payload.Valid || !string.Equals(payload.FileId, fileId, StringComparison.Ordinal))
        {
            await _audit.RecordAsync("download", "denied", fileId, payload.OpenId, "signed_url", ct: ct).ConfigureAwait(false);
            return new DownloadOutcome(Fail(403, "下载链接无效或已过期"), null, null);
        }
        if (payload.TaskId is not null)
        {
            await using var conn = await _factory.OpenAsync(readOnly: true, cancellationToken: ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT o.openid FROM order_files of1 JOIN orders o ON o.id=of1.order_id WHERE of1.id=$t AND of1.file_id=$f";
            cmd.Parameters.AddWithValue("$t", payload.TaskId.Value); cmd.Parameters.AddWithValue("$f", fileId);
            var owner = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) as string;
            if (owner is null || (payload.OpenId.Length > 0 && !string.Equals(owner, payload.OpenId, StringComparison.Ordinal)))
            {
                await _audit.RecordAsync("download", "denied", fileId, payload.OpenId, "signed_url", ct: ct).ConfigureAwait(false);
                return new DownloadOutcome(Fail(403, "下载链接无效或已过期"), null, null);
            }
        }
        var row = await _storage.FindAsync(fileId, ct).ConfigureAwait(false);
        if (row is null || !File.Exists(row.Path))
        {
            await _audit.RecordAsync("download", "not_found", fileId, payload.OpenId, "signed_url", Path.GetExtension(row?.OriginalName ?? ""), ct: ct).ConfigureAwait(false);
            return new DownloadOutcome(Fail(404, "文件不存在"), null, null);
        }
        await _audit.RecordAsync("download", "ok", fileId, payload.OpenId, "signed_url", Path.GetExtension(row.OriginalName), ct: ct).ConfigureAwait(false);
        return new DownloadOutcome(null, row.Path, row.OriginalName);
    }

    private static ServiceResult Fail(int status, string message) => new(status, new JsonObject { ["success"] = false, ["message"] = message });
}
