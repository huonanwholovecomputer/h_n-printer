using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Hn.Backend.Downloads;

/// <summary>
/// 腾讯云 COS V5 只读 GET 预签名器（纯 .NET、零新增 NuGet；逐字节对齐 mobile_apps/printer-backend/update_cos.py）。
/// 只会签 GET；密钥只留在实例字段，不进日志/ToJson/ToObject；TTL 夹在 1..900 秒。
/// </summary>
public sealed class TencentCosDownloadUrlSigner : IDownloadUrlSigner
{
    public const int DefaultTtlSeconds = 180;
    public const int MaxTtlSeconds = 900;
    private const string SafePath = "/-_.~";
    private const string SafeNone = "";
    private readonly string _secretId;
    private readonly string _secretKey;
    private readonly string _bucket;
    private readonly string _region;
    private readonly string _objectKeyTemplate;
    private readonly TimeProvider _clock;

    private TencentCosDownloadUrlSigner(string secretId, string secretKey, string bucket, string region, string? objectKeyTemplate, TimeProvider? clock)
    {
        if (string.IsNullOrWhiteSpace(secretId) || string.IsNullOrWhiteSpace(secretKey) || string.IsNullOrWhiteSpace(bucket) || string.IsNullOrWhiteSpace(region))
            throw new ArgumentException("COS 配置不完整");
        _secretId = secretId.Trim(); _secretKey = secretKey.Trim(); _bucket = bucket.Trim(); _region = region.Trim();
        _objectKeyTemplate = string.IsNullOrWhiteSpace(objectKeyTemplate) ? "h_n-printer_setup_{version}.exe" : objectKeyTemplate;
        _clock = clock ?? TimeProvider.System;
    }

    /// <summary>四项配置齐全才创建；缺项返回 null（调用方保留 NullDownloadUrlSigner → 503 cos_not_configured）。</summary>
    public static TencentCosDownloadUrlSigner? TryCreate(BackendOptions options, TimeProvider? clock = null)
    {
        if (string.IsNullOrWhiteSpace(options.CosSecretId) || string.IsNullOrWhiteSpace(options.CosSecretKey)
            || string.IsNullOrWhiteSpace(options.CosBucket) || string.IsNullOrWhiteSpace(options.CosRegion))
            return null;
        return new TencentCosDownloadUrlSigner(options.CosSecretId, options.CosSecretKey, options.CosBucket, options.CosRegion, options.CosObjectKeyTemplate, clock);
    }

    public string ObjectHost => $"{_bucket}.cos.{_region}.myqcloud.com";

    public string? Presign(string version, int ttlSeconds)
    {
        if (string.IsNullOrWhiteSpace(version)) return null;
        var key = _objectKeyTemplate.Replace("{version}", version.Trim(), StringComparison.Ordinal);
        if (string.IsNullOrWhiteSpace(key)) return null;
        return BuildSignedUrl(_secretId, _secretKey, _bucket, _region, key, ttlSeconds, _clock.GetUtcNow());
    }

    /// <summary>固定时间戳的确定性签名入口（跨语言向量测试/使用）；与 Python update_cos.presign_get_url(now=...) 同算法。</summary>
    public static string BuildSignedUrl(string secretId, string secretKey, string bucket, string region, string key, int ttlSeconds, DateTimeOffset now)
    {
        var sid = (secretId ?? "").Trim();
        var skey = (secretKey ?? "").Trim();
        var b = (bucket ?? "").Trim();
        var r = (region ?? "").Trim();
        if (sid.Length == 0 || skey.Length == 0) throw new ArgumentException("COS 密钥未配置");
        if (b.Length == 0 || r.Length == 0) throw new ArgumentException("COS 桶名/地域为空");
        if (ttlSeconds <= 0) throw new ArgumentOutOfRangeException(nameof(ttlSeconds), "COS 链接有效期必须为正数");
        var ttl = Math.Min(ttlSeconds, MaxTtlSeconds);
        var host = $"{b}.cos.{r}.myqcloud.com";
        var uri = ObjectUri(key);
        var start = now.ToUnixTimeSeconds();
        var signTime = $"{start.ToString(CultureInfo.InvariantCulture)};{(start + ttl).ToString(CultureInfo.InvariantCulture)}";
        var httpString = $"get\n{uri}\n\nhost={Quote(host, SafeNone)}\n";
        var signKey = HmacSha1Hex(skey, signTime);
        var stringToSign = $"sha1\n{signTime}\n{Sha1Hex(httpString)}\n";
        var signature = HmacSha1Hex(signKey, stringToSign);
        var query = "q-sign-algorithm=sha1"
            + "&q-ak=" + Quote(sid, SafeNone)
            + "&q-sign-time=" + Quote(signTime, SafeNone)
            + "&q-key-time=" + Quote(signTime, SafeNone)
            + "&q-header-list=host"
            + "&q-url-param-list="
            + "&q-signature=" + signature;
        return $"https://{host}{uri}?{query}";
    }

    public static string ObjectUri(string key)
    {
        var k = (key ?? "").Trim().TrimStart('/');
        if (k.Length == 0) throw new ArgumentException("COS 对象名为空", nameof(key));
        return "/" + Quote(k, SafePath);
    }

    private static string Sha1Hex(string message)
        => Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(message))).ToLowerInvariant();

    private static string HmacSha1Hex(string key, string message)
    {
        using var hmac = new HMACSHA1(Encoding.UTF8.GetBytes(key));
        return Convert.ToHexString(hmac.ComputeHash(Encoding.UTF8.GetBytes(message))).ToLowerInvariant();
    }

    /// <summary>等价 Python urllib.parse.quote(text, safe=...)：UTF-8 逐字节，仅保留 unreserved + safe，其余 %XX 大写。</summary>
    internal static string Quote(string text, string safe)
    {
        var bytes = Encoding.UTF8.GetBytes(text ?? "");
        var sb = new StringBuilder(bytes.Length + 8);
        foreach (var b in bytes)
        {
            var c = (char)b;
            if ((c is >= 'A' and <= 'Z') || (c is >= 'a' and <= 'z') || (c is >= '0' and <= '9') || c is '-' or '_' or '.' or '~' || safe.IndexOf(c) >= 0)
                sb.Append(c);
            else
                sb.Append('%').Append(b.ToString("X2", CultureInfo.InvariantCulture));
        }
        return sb.ToString();
    }
}
