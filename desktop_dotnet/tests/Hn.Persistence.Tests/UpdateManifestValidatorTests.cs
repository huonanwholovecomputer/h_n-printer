using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Hn.Persistence.Tests;

public class UpdateManifestValidatorTests
{
    private const string PublicKey = "CIwAsHEcYc9fuYCc2fh9f5i6ZaXAtM5vo4XPcEJb1AM=";
    private const string Signature = "EXqdovUGZ6E4urEYp1DlBbhmcjWYMW8/M2Xu0J5sp+3CzuDiwMbOH25usuKGXr0RwdDrbgKON49ZaaXAq2psAg==";
    private const string Canonical = "{\"nested\":{\"a\":[true,\"x\"],\"b\":1},\"notes\":\"中文说明 & <test>\",\"sha256\":\"abababababababababababababababababababababababababababababababab\",\"url\":\"https://hn-space.cn/updates/h_n-printer_setup_9.9.9.exe\",\"version\":\"9.9.9\"}";

    private static JsonObject SignedManifest()
    {
        var obj = new JsonObject
        {
            ["version"] = "9.9.9",
            ["url"] = "https://hn-space.cn/updates/h_n-printer_setup_9.9.9.exe",
            ["sha256"] = new string('a', 64).Replace("aaaaaaaa", "abababab"),
            ["notes"] = "中文说明 & <test>",
            ["nested"] = new JsonObject { ["b"] = 1, ["a"] = new JsonArray(true, "x") },
            ["sig_algo"] = "ed25519",
            ["sig"] = Signature,
        };
        return obj;
    }

    [Fact]
    public void Canonical_payload_matches_python_and_valid_signed_manifest_passes()
    {
        var manifest = SignedManifest();
        Assert.Equal(Canonical, UpdateManifestValidator.CanonicalPayload(manifest));
        var validated = UpdateManifestValidator.Validate(manifest.ToJsonString(), PublicKey);
        Assert.Equal("9.9.9", validated.Version);
        Assert.Equal("https://hn-space.cn/updates/h_n-printer_setup_9.9.9.exe", validated.Url);
        Assert.Equal("sha256", validated.HashAlgorithm);
        Assert.Equal("abababababababababababababababababababababababababababababababab", validated.ExpectedHash);
        Assert.Equal("ed25519", validated.SigAlgo);
        Assert.Equal("中文说明 & <test>", validated.Notes);

        var reordered = SignedManifest();
        var compact = reordered.ToJsonString();
        Assert.NotNull(UpdateManifestValidator.Validate(compact, PublicKey));
        Assert.NotNull(UpdateManifestValidator.ValidateDownloadUrl("https://HN-SPACE.CN./updates/x.exe"));
        Assert.NotNull(UpdateManifestValidator.ValidateDownloadUrl("https://hn-space.cn:443/x.exe"));
        Assert.NotNull(UpdateManifestValidator.ValidateDownloadUrl("https://hn-printer-updates-1324480550.cos.ap-guangzhou.myqcloud.com/a.exe"));
    }

    [Fact]
    public void Url_whitelist_rejects_http_userinfo_other_hosts_ports_and_empty()
    {
        foreach (var bad in new[]
        {
            "", "http://hn-space.cn/x.exe", "ftp://hn-space.cn/x.exe", "https://user:pass" + "@" + "hn-space.cn/x.exe",
            "https://hn-space.cn.evil.test/x.exe", "https://example.com/x.exe", "https://127.0.0.1/x.exe",
            "https://hn-space.cn:8443/x.exe", "not a url",
        })
        {
            Assert.Throws<UpdateManifestException>(() => UpdateManifestValidator.ValidateDownloadUrl(bad));
        }
    }

    [Fact]
    public void Validate_requires_version_url_and_valid_hashes_and_keeps_sha256_priority()
    {
        var noVersion = new JsonObject { ["url"] = "https://hn-space.cn/x.exe", ["sha256"] = new string('a', 64) };
        Assert.Throws<UpdateManifestException>(() => UpdateManifestValidator.Validate(noVersion.ToJsonString(), PublicKey, allowUnsigned: true));
        var noUrl = new JsonObject { ["version"] = "1.0", ["sha256"] = new string('a', 64) };
        Assert.Throws<UpdateManifestException>(() => UpdateManifestValidator.Validate(noUrl.ToJsonString(), PublicKey, allowUnsigned: true));
        var discovery = UpdateManifestValidator.Validate(noUrl.ToJsonString(), PublicKey, requireUrl: false, allowUnsigned: true);
        Assert.Null(discovery.Url);

        var noHash = new JsonObject { ["version"] = "1.0", ["url"] = "https://hn-space.cn/x.exe" };
        Assert.Throws<UpdateManifestException>(() => UpdateManifestValidator.Validate(noHash.ToJsonString(), PublicKey, allowUnsigned: true));
        var badShaWithMd5 = new JsonObject { ["version"] = "1.0", ["url"] = "https://hn-space.cn/x.exe", ["sha256"] = "bad", ["md5"] = new string('b', 32) };
        Assert.Throws<UpdateManifestException>(() => UpdateManifestValidator.Validate(badShaWithMd5.ToJsonString(), PublicKey, allowUnsigned: true));
        var md5Only = new JsonObject { ["version"] = "1.0", ["url"] = "https://hn-space.cn/x.exe", ["md5"] = new string('B', 32) };
        var validated = UpdateManifestValidator.Validate(md5Only.ToJsonString(), PublicKey, allowUnsigned: true);
        Assert.Equal("md5", validated.HashAlgorithm);
        Assert.Equal(new string('b', 32), validated.ExpectedHash);
        Assert.Throws<UpdateManifestException>(() => UpdateManifestValidator.Validate("[]", PublicKey));
        Assert.Throws<UpdateManifestException>(() => UpdateManifestValidator.Validate("{broken", PublicKey));
        Assert.Throws<UpdateManifestException>(() => UpdateManifestValidator.Validate("{\"version\":\"1.0\",\"pad\":\"" + new string('x', 512 * 1024) + "\"}", PublicKey));
    }

    [Fact]
    public void Validate_rejects_missing_or_tampered_signatures_and_allows_unsigned_only_when_explicit()
    {
        var unsigned = SignedManifest();
        unsigned.Remove("sig");
        unsigned.Remove("sig_algo");
        Assert.Throws<UpdateManifestException>(() => UpdateManifestValidator.Validate(unsigned.ToJsonString(), PublicKey));
        Assert.Equal("9.9.9", UpdateManifestValidator.Validate(unsigned.ToJsonString(), PublicKey, allowUnsigned: true).Version);

        var tamperedNotes = SignedManifest();
        tamperedNotes["notes"] = "中文说明 & <test>!";
        Assert.Throws<UpdateManifestException>(() => UpdateManifestValidator.Validate(tamperedNotes.ToJsonString(), PublicKey));
        var tamperedSha = SignedManifest();
        tamperedSha["sha256"] = new string('c', 64);
        Assert.Throws<UpdateManifestException>(() => UpdateManifestValidator.Validate(tamperedSha.ToJsonString(), PublicKey));

        var badAlgo = SignedManifest();
        badAlgo["sig_algo"] = "rsa";
        Assert.Throws<UpdateManifestException>(() => UpdateManifestValidator.Validate(badAlgo.ToJsonString(), PublicKey));
        var badBase64 = SignedManifest();
        badBase64["sig"] = "not base64 !!!";
        Assert.Throws<UpdateManifestException>(() => UpdateManifestValidator.Validate(badBase64.ToJsonString(), PublicKey));
        Assert.Throws<UpdateManifestException>(() => UpdateManifestValidator.Validate(SignedManifest().ToJsonString(), "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA="));
    }

    [Fact]
    public void VerifyFileHash_checks_sha256_and_md5_streaming_and_handles_missing_or_unknown()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hn-updatehash-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "TEST-update.exe");
            var bytes = Encoding.UTF8.GetBytes("TEST-UPDATE-PAYLOAD-0123456789");
            File.WriteAllBytes(path, bytes);
            var sha = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            var md5 = Convert.ToHexString(MD5.HashData(bytes)).ToLowerInvariant();
            Assert.True(UpdateManifestValidator.VerifyFileHash(path, "sha256", sha));
            Assert.True(UpdateManifestValidator.VerifyFileHash(path, "sha256", sha.ToUpperInvariant()));
            Assert.True(UpdateManifestValidator.VerifyFileHash(path, "md5", md5));
            Assert.False(UpdateManifestValidator.VerifyFileHash(path, "sha256", new string('0', 64)));
            Assert.False(UpdateManifestValidator.VerifyFileHash(path, "md5", new string('0', 32)));
            Assert.False(UpdateManifestValidator.VerifyFileHash(Path.Combine(dir, "missing.exe"), "sha256", sha));
            Assert.False(UpdateManifestValidator.VerifyFileHash(path, "sha1", sha));
            Assert.False(UpdateManifestValidator.VerifyFileHash(null, "sha256", sha));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }
}
