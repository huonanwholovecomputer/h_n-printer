using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Hn.Persistence;

public sealed class UpdateManifestException : Exception
{
    public UpdateManifestException(string message) : base(message) { }
}

public sealed record ValidatedUpdateManifest(
    string Version,
    string? Url,
    string HashAlgorithm,
    string ExpectedHash,
    string? SigAlgo,
    string? Sig,
    string? Notes,
    JsonObject Raw);

/// <summary>
/// W5 更新清单安全校验（对齐 Python updater.py 的 validate_manifest / validate_download_url / expected_hash /
/// canonical_manifest_payload / verify_manifest_signature）：
///   · 结构：JSON 对象、体积 ≤512KB、version 非空；requireUrl=true 或缺 url 时校验 URL；
///   · URL 白名单：https only、host 仅 hn-space.cn 与 COS 桶（小写/去尾点，拒绝 userinfo/非默认端口/IP/仿冒域）；
///   · 验签顺序在哈希之前：sig 缺失默认硬拒绝（allowUnsigned=true 仅供兼容期/测试，绝不可以静默降级）；
///     sig_algo 省略=ed25519，其他算法拒绝；base64 严格；canonical payload = 去掉 sig/sig_algo 后
///     sort_keys+紧凑+ensure_ascii=False 的 UTF-8 JSON（自己实现递归排序与 relaxed 转义，与 Python 输出一致）；
///     Ed25519 验证失败拒绝；
///   · 哈希必填：sha256（64 hex）优先；sha256 存在但格式非法时**不回落 md5**；否则 md5（32 hex）；都缺拒绝并小写；
///   · VerifyFileHash 流式 SHA256/MD5 校验落盘安装包；读不到/算法未知返回 false。
/// </summary>
public static class UpdateManifestValidator
{
    public const int MaxManifestBytes = 512 * 1024;
    public const string SigAlgoEd25519 = "ed25519";
    public const string BuiltinUpdatePublicKeyB64 = "gs0Y8Jwqnq11s8lKFHjV8a+0J4GneboDpqJbMBLTPos=";
    public static readonly string[] DefaultAllowedHosts =
    {
        "hn-space.cn",
        "hn-printer-updates-1324480550.cos.ap-guangzhou.myqcloud.com",
    };
    private static readonly Regex Sha256Hex = new("^[0-9a-fA-F]{64}$", RegexOptions.Compiled);
    private static readonly Regex Md5Hex = new("^[0-9a-fA-F]{32}$", RegexOptions.Compiled);
    private static readonly JsonSerializerOptions RelaxedJson = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = false,
    };

    public static string NormalizeHost(string? host) => (host ?? "").Trim().ToLowerInvariant().TrimEnd('.');

    public static string ValidateDownloadUrl(string? url, IEnumerable<string>? allowedHosts = null, IEnumerable<int>? allowedPorts = null)
    {
        var raw = (url ?? "").Trim();
        if (raw.Length == 0) throw new UpdateManifestException("下载地址为空");
        if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri))
        {
            throw new UpdateManifestException("下载地址不是合法绝对 URL");
        }

        var scheme = uri.Scheme.ToLowerInvariant();
        if (scheme != "https")
        {
            throw new UpdateManifestException($"拒绝非 HTTPS 下载地址（scheme={scheme}）");
        }

        if (uri.UserInfo.Length > 0)
        {
            throw new UpdateManifestException("下载地址不允许携带用户名/口令");
        }

        var host = NormalizeHost(uri.Host);
        var hosts = new HashSet<string>((allowedHosts ?? DefaultAllowedHosts).Select(NormalizeHost), StringComparer.Ordinal);
        if (host.Length == 0 || !hosts.Contains(host))
        {
            throw new UpdateManifestException($"下载地址 host 不在白名单（{host}）");
        }

        var allowed = new HashSet<int>(allowedPorts ?? new[] { 443 });
        var port = uri.IsDefaultPort ? 443 : uri.Port;
        if (!allowed.Contains(port))
        {
            throw new UpdateManifestException($"下载地址端口不在允许范围（得到 {port}）");
        }

        return raw;
    }

    public static string CanonicalPayload(JsonObject manifest)
    {
        var filtered = new JsonObject();
        foreach (var pair in manifest)
        {
            if (pair.Key is "sig" or "sig_algo") continue;
            filtered[pair.Key] = pair.Value?.DeepClone();
        }

        return CanonicalNode(filtered);
    }

    private static string CanonicalNode(JsonNode? node)
    {
        switch (node)
        {
            case null:
                return "null";
            case JsonObject obj:
                var parts = obj.OrderBy(p => p.Key, StringComparer.Ordinal)
                    .Select(p => JsonSerializer.Serialize(p.Key, RelaxedJson) + ":" + CanonicalNode(p.Value));
                return "{" + string.Join(",", parts) + "}";
            case JsonArray array:
                return "[" + string.Join(",", array.Select(CanonicalNode)) + "]";
            default:
                return node.ToJsonString(RelaxedJson);
        }
    }

    private static string? TextOf(JsonNode? node)
    {
        if (node is JsonValue value && value.TryGetValue<string>(out var text)) return text;
        return null;
    }

    public static ValidatedUpdateManifest Validate(
        string json,
        string? publicKeyBase64 = null,
        bool requireUrl = true,
        bool allowUnsigned = false)
    {
        if (json is null) throw new UpdateManifestException("更新清单不是 JSON 对象");
        if (Encoding.UTF8.GetByteCount(json) > MaxManifestBytes) throw new UpdateManifestException("更新清单超过 512KB 上限");
        JsonNode? parsed;
        try { parsed = JsonNode.Parse(json); }
        catch (JsonException exception) { throw new UpdateManifestException("更新清单不是合法 JSON：" + exception.Message); }
        if (parsed is not JsonObject manifest) throw new UpdateManifestException("更新清单不是 JSON 对象");
        return ValidateObject(manifest, publicKeyBase64, requireUrl, allowUnsigned);
    }

    public static ValidatedUpdateManifest ValidateObject(
        JsonObject manifest,
        string? publicKeyBase64 = null,
        bool requireUrl = true,
        bool allowUnsigned = false)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        var version = (TextOf(manifest["version"]) ?? "").Trim();
        if (version.Length == 0) throw new UpdateManifestException("更新清单缺少 version 字段");

        var copy = (JsonObject)manifest.DeepClone();
        var rawUrl = TextOf(copy["url"]);
        var hasUrl = !string.IsNullOrWhiteSpace(rawUrl);
        string? validatedUrl = null;
        if (requireUrl || hasUrl)
        {
            validatedUrl = ValidateDownloadUrl(rawUrl);
            copy["url"] = validatedUrl;
        }
        else
        {
            copy.Remove("url");
        }

        var sig = (TextOf(copy["sig"]) ?? "").Trim();
        var sigAlgoText = (TextOf(copy["sig_algo"]) ?? SigAlgoEd25519).Trim().ToLowerInvariant();
        string? sigAlgo = null;
        if (sig.Length == 0)
        {
            if (!allowUnsigned) throw new UpdateManifestException("清单缺少 sig 字段（签名已强制，验签失败即拒绝更新）");
        }
        else
        {
            if (sigAlgoText != SigAlgoEd25519)
            {
                throw new UpdateManifestException($"不支持的清单签名算法：{sigAlgoText}（只接受 {SigAlgoEd25519}）");
            }

            sigAlgo = sigAlgoText;
            var keyB64 = string.IsNullOrWhiteSpace(publicKeyBase64) ? BuiltinUpdatePublicKeyB64 : publicKeyBase64!.Trim();
            if (keyB64.Length == 0 || keyB64.StartsWith("__", StringComparison.Ordinal))
            {
                throw new UpdateManifestException("客户端未内置更新公钥，无法校验清单签名");
            }

            byte[] signature;
            byte[] publicKey;
            try
            {
                signature = Convert.FromBase64String(sig);
                publicKey = Convert.FromBase64String(keyB64);
            }
            catch (FormatException)
            {
                throw new UpdateManifestException("清单 sig 或内置公钥不是合法 base64");
            }

            var payload = Encoding.UTF8.GetBytes(CanonicalPayload(copy));
            if (!Ed25519.Verify(payload, signature, publicKey))
            {
                throw new UpdateManifestException("清单签名校验失败（sig 与清单内容不匹配，已拒绝更新）");
            }
        }

        var sha = (TextOf(copy["sha256"]) ?? "").Trim();
        var md5 = (TextOf(copy["md5"]) ?? "").Trim();
        string algorithm;
        string expectedHash;
        if (sha.Length > 0)
        {
            if (!Sha256Hex.IsMatch(sha)) throw new UpdateManifestException("sha256 字段格式非法（应为 64 位十六进制）");
            algorithm = "sha256";
            expectedHash = sha.ToLowerInvariant();
        }
        else if (md5.Length > 0)
        {
            if (!Md5Hex.IsMatch(md5)) throw new UpdateManifestException("md5 字段格式非法（应为 32 位十六进制）");
            algorithm = "md5";
            expectedHash = md5.ToLowerInvariant();
        }
        else
        {
            throw new UpdateManifestException("清单缺少 sha256/md5 字段（哈希必填：缺失即拒绝更新）");
        }

        return new ValidatedUpdateManifest(version, validatedUrl, algorithm, expectedHash, sigAlgo, sig.Length > 0 ? sig : null,
            TextOf(copy["notes"]), copy);
    }

    public static bool VerifyFileHash(string? filePath, string? algorithm, string? expectedHex)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return false;
        var expected = (expectedHex ?? "").Trim().ToLowerInvariant();
        try
        {
            using Stream stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            byte[] hash;
            if (string.Equals(algorithm, "sha256", StringComparison.OrdinalIgnoreCase))
            {
                hash = SHA256.HashData(stream);
            }
            else if (string.Equals(algorithm, "md5", StringComparison.OrdinalIgnoreCase))
            {
                hash = MD5.HashData(stream);
            }
            else
            {
                return false;
            }

            return string.Equals(Convert.ToHexString(hash).ToLowerInvariant(), expected, StringComparison.Ordinal);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }
}
