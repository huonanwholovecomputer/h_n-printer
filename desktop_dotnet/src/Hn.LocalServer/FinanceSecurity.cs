using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Runtime.InteropServices;
using Hn.Persistence;

namespace Hn.LocalServer;

/// <summary>只读保护（完整性失败/不可读）：写接口必须拒绝覆盖。</summary>
public sealed class FinanceReadOnlyException : IOException
{
    public FinanceReadOnlyException(string state) : base("数据完整性校验失败（" + state + "），已进入只读保护：本机拒绝覆盖数据") { State = state; }
    public string State { get; }
}

/// <summary>
/// 本地财务安全（对齐 stats_server.FinanceSecurity 的核心契约；数据目录由调用方显式注入）：
///   · 凭据：print_data.json 顶层 `_finance_credentials` + 本地模式同步 `config.passwords`；
///     PBKDF2-HMAC-SHA256 210k 轮 / 16B salt / 格式 pbkdf2_sha256$iter$salt$dk；旧 sha256:/明文只读校验并在解锁后自动升级；
///     默认密码 123456 及其 sha256 指纹、弱口令清单先于校验拒绝；模块：score/expense/income/transfer/settings/auth/orderstatus/orderprinter；
///   · 解锁会话：30 分钟 TTL、本机指纹绑定、随机 32B HMAC 密钥签名 `base64url(payload).hexsig`；
///     verify(module) 返回 required/invalid/expired/forbidden；改密必须已解锁 settings；登出吊销；
///   · 完整性：HMAC-SHA256(canonical JSON, key)；密钥文件 finance_hmac.key（HNRAW001+32B；非 DPAPI 保护，needs pywin32-free）；
///     print_data.json.hmac 基线 + print_data.json.sealed 标记；mismatch/missing_mac/unreadable/key_unavailable 进入只读保护；
///     下一次写前/读状态时校验；仅显式 confirm=true 的 integrity_ack 才按当前内容重建基线；
///   · 数据写：完整性门禁 → 保留/合并服务端凭据 → 原子写 → 重封 HMAC → 审计变化；
///   · 审计：logs/finance_audit.log（JSONL，键名 password/token/key/hash/mac/salt/secret 等脱敏，>2MB 轮转 .1）。
/// </summary>
public sealed class FinanceSecurity
{
    public static readonly string[] Modules = { "score", "expense", "income", "transfer", "settings", "auth", "orderstatus", "orderprinter" };
    private static readonly HashSet<string> WeakPasswords = new(StringComparer.Ordinal) { "123456", "1234567", "12345678", "123456789", "12345", "password", "passwd", "111111", "000000", "666666", "888888", "abc123", "qwerty", "admin", "iloveyou" };
    private const string LegacyDefaultSha256 = "8d969eef6ecad3c29a3a629280e686cf0c3f5d5a86aff3ca12020c923adc6c92";
    private const string CredKey = "_finance_credentials";
    private const int Iterations = 210_000;
    private const int SessionTtl = 30 * 60;
    private const string Scheme = "pbkdf2_sha256";
    private const long AuditMaxBytes = 2 * 1024 * 1024;
    private static readonly byte[] RawMagic = Encoding.ASCII.GetBytes("HNRAW001");
    private static readonly byte[] DpapiMagic = Encoding.ASCII.GetBytes("HNDPAPI1");
    private static readonly JsonSerializerOptions Relaxed = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static readonly System.Text.RegularExpressions.Regex SecretKey = new("(password|passwd|pwd|secret|token|key|mac|hash|salt)", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    private readonly object _gate = new();
    private readonly string _dataFile;
    private readonly string _homeDir;
    private readonly string _keyFile;
    private readonly string _macFile;
    private readonly string _sealFile;
    private readonly string _auditFile;
    private readonly string _financeMode;
    private readonly string _machine;
    private readonly byte[] _secret = RandomNumberGenerator.GetBytes(32);
    private readonly Dictionary<string, (int Exp, string[] Mods, int Iat)> _sessions = new(StringComparer.Ordinal);
    private byte[]? _hmacKey;
    private string _keyMode = "";
    private string _integrity = "unknown";
    private bool _readOnly;

    public FinanceSecurity(string dataFile, string logsDirectory, string financeMode = "local", Func<DateTimeOffset>? clock = null)
    {
        _dataFile = Path.GetFullPath(dataFile);
        _homeDir = Path.GetDirectoryName(_dataFile) ?? AppContext.BaseDirectory;
        _keyFile = Path.Combine(_homeDir, "finance_hmac.key");
        _macFile = _dataFile + ".hmac";
        _sealFile = _dataFile + ".sealed";
        var logs = string.IsNullOrWhiteSpace(logsDirectory) ? Path.Combine(_homeDir, "logs") : logsDirectory;
        _auditFile = Path.Combine(logs, "finance_audit.log");
        _financeMode = financeMode == "cloud" ? "cloud" : "local";
        _machine = (Environment.MachineName ?? "?") + "|" + (Environment.UserName ?? "?");
        _clock = clock ?? (() => DateTimeOffset.Now);
    }

    private readonly Func<DateTimeOffset> _clock;
    public string DataFile => _dataFile;
    public string AuditFile => _auditFile;
    public string Integrity => _integrity;
    public bool ReadOnly => _readOnly;
    public string KeyMode => _keyMode;

    public static string Canonical(JsonNode? node)
    {
        if (node is null) return "null";
        if (node is JsonObject obj)
        {
            var parts = obj.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => JsonSerializer.Serialize(pair.Key, Relaxed) + ":" + Canonical(pair.Value));
            return "{" + string.Join(",", parts) + "}";
        }
        if (node is JsonArray array) return "[" + string.Join(",", array.Select(Canonical)) + "]";
        return node.ToJsonString(Relaxed);
    }

    private JsonObject? ReadJson(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            return JsonNode.Parse(File.ReadAllText(path, Encoding.UTF8)) as JsonObject;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            return null;
        }
    }

    private static void AtomicWriteBytes(string path, byte[] bytes)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(directory)) Directory.CreateDirectory(directory);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temp, bytes);
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch (IOException) { }
        }
    }

    private static void AtomicWriteJson(string path, JsonNode node) => AtomicWriteBytes(path, Encoding.UTF8.GetBytes(node.ToJsonString(new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, WriteIndented = true })));

    private byte[]? LoadOrCreateKey()
    {
        lock (_gate)
        {
            if (_hmacKey is not null) return _hmacKey;
            if (File.Exists(_keyFile))
            {
                try
                {
                    var blob = File.ReadAllBytes(_keyFile);
                    if (blob.AsSpan().StartsWith(DpapiMagic))
                    {
                        if (TryDpapiUnprotect(blob[DpapiMagic.Length..], out var protectedKey) && protectedKey.Length == 32)
                        {
                            _hmacKey = protectedKey;
                            _keyMode = "dpapi";
                            return _hmacKey;
                        }
                        _keyMode = "unreadable";
                        return null;
                    }
                    if (blob.Length == RawMagic.Length + 32 && blob.AsSpan().StartsWith(RawMagic))
                    {
                        _hmacKey = blob[RawMagic.Length..];
                        _keyMode = "raw";
                        return _hmacKey;
                    }
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    _keyMode = "unreadable";
                    return null;
                }
            }

            var key = RandomNumberGenerator.GetBytes(32);
            try
            {
                AtomicWriteBytes(_keyFile, RawMagic.Concat(key).ToArray());
                _hmacKey = key;
                _keyMode = "raw";
                return key;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                _keyMode = "unreadable";
                return null;
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeDataBlob
    {
        public int Length;
        public IntPtr Data;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptProtectData(ref NativeDataBlob dataIn, string? description, IntPtr optionalEntropy, IntPtr reserved, IntPtr prompt, int flags, out NativeDataBlob dataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptUnprotectData(ref NativeDataBlob dataIn, IntPtr description, IntPtr optionalEntropy, IntPtr reserved, IntPtr prompt, int flags, out NativeDataBlob dataOut);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);

    /// <summary>Windows DPAPI（当前用户）加密；等价 Python win32crypt.CryptProtectData(raw, desc, None, None, None, 0)。</summary>
    public static bool TryDpapiProtect(byte[] plain, out byte[] protectedBlob, string description = "HN打印工具 财务完整性密钥")
    {
        protectedBlob = Array.Empty<byte>();
        if (!OperatingSystem.IsWindows() || plain.Length == 0) return false;
        var input = GCHandle.Alloc(plain, GCHandleType.Pinned);
        NativeDataBlob output = default;
        try
        {
            var data = new NativeDataBlob { Length = plain.Length, Data = input.AddrOfPinnedObject() };
            if (!CryptProtectData(ref data, description, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0, out output) || output.Data == IntPtr.Zero || output.Length <= 0) return false;
            protectedBlob = new byte[output.Length];
            Marshal.Copy(output.Data, protectedBlob, 0, output.Length);
            return true;
        }
        finally
        {
            if (output.Data != IntPtr.Zero) LocalFree(output.Data);
            input.Free();
        }
    }

    /// <summary>Windows DPAPI（当前用户）解密；失败/非本机本用户返回 false（对应 key_mode=unreadable）。</summary>
    public static bool TryDpapiUnprotect(byte[] blob, out byte[] plain)
    {
        plain = Array.Empty<byte>();
        if (!OperatingSystem.IsWindows() || blob.Length == 0) return false;
        var input = GCHandle.Alloc(blob, GCHandleType.Pinned);
        NativeDataBlob output = default;
        try
        {
            var data = new NativeDataBlob { Length = blob.Length, Data = input.AddrOfPinnedObject() };
            if (!CryptUnprotectData(ref data, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0, out output) || output.Data == IntPtr.Zero || output.Length <= 0) return false;
            plain = new byte[output.Length];
            Marshal.Copy(output.Data, plain, 0, output.Length);
            return true;
        }
        finally
        {
            if (output.Data != IntPtr.Zero) LocalFree(output.Data);
            input.Free();
        }
    }

    public string MacOf(JsonObject? data)
    {
        if (data is null) return "";
        var key = LoadOrCreateKey();
        if (key is null) return "";
        var raw = Encoding.UTF8.GetBytes(Canonical(data));
        return Convert.ToHexString(HMACSHA256.HashData(key, raw)).ToLowerInvariant();
    }

    private void Seal(JsonObject data, string mac)
    {
        var info = new JsonObject
        {
            ["alg"] = "hmac-sha256",
            ["v"] = 1,
            ["mac"] = mac,
            ["file"] = Path.GetFileName(_dataFile),
            ["sealed_at"] = _clock().ToString("yyyy-MM-ddTHH:mm:sszzz", System.Globalization.CultureInfo.InvariantCulture),
        };
        AtomicWriteJson(_macFile, info);
        AtomicWriteBytes(_sealFile, Encoding.UTF8.GetBytes("sealed\n"));
    }

    public string CheckIntegrity()
    {
        lock (_gate)
        {
            if (!File.Exists(_dataFile))
            {
                _integrity = "absent";
                _readOnly = false;
                return _integrity;
            }
            var data = ReadJson(_dataFile);
            if (data is null)
            {
                _integrity = "unreadable";
                _readOnly = true;
                return _integrity;
            }
            var current = MacOf(data);
            if (current.Length == 0)
            {
                _integrity = "key_unavailable";
                _readOnly = true;
                return _integrity;
            }
            var macInfo = ReadJson(_macFile);
            if (macInfo?["mac"] is JsonValue macValue && macValue.TryGetValue<string>(out var baseline) && baseline.Length > 0)
            {
                var expectedBytes = Encoding.UTF8.GetBytes(baseline);
                var currentBytes = Encoding.UTF8.GetBytes(current);
                if (expectedBytes.Length == currentBytes.Length && CryptographicOperations.FixedTimeEquals(expectedBytes, currentBytes))
                {
                    _integrity = _integrity == "resealed" ? "resealed" : "ok";
                    _readOnly = false;
                }
                else
                {
                    _integrity = "mismatch";
                    _readOnly = true;
                    Audit("integrity_mismatch", "integrity", new JsonObject { ["baseline"] = baseline[..Math.Min(12, baseline.Length)] + "…", ["actual"] = current[..12] + "…" });
                }
                return _integrity;
            }
            if (File.Exists(_sealFile))
            {
                _integrity = "missing_mac";
                _readOnly = true;
                return _integrity;
            }
            // 旧数据首次启用保护：不改数据只补基线
            Seal(data, current);
            _integrity = "sealed";
            _readOnly = false;
            return _integrity;
        }
    }

    public (JsonObject? Data, bool Exists) LoadData()
    {
        lock (_gate)
        {
            if (!File.Exists(_dataFile)) return (null, false);
            return (ReadJson(_dataFile), true);
        }
    }

    public JsonObject WriteData(JsonObject? incoming)
    {
        lock (_gate)
        {
            var state = CheckIntegrity();
            if (state is "mismatch" or "missing_mac" or "unreadable" or "key_unavailable") throw new FinanceReadOnlyException(state);
            var existing = Exists(_dataFile) ? ReadJson(_dataFile) : null;
            var merged = PreserveCredentials(existing, incoming ?? new JsonObject());
            var before = Summary(existing);
            var after = Summary(merged);
            AtomicWriteJson(_dataFile, merged);
            var mac = MacOf(merged);
            if (mac.Length > 0) Seal(merged, mac);
            if (before != after)
            {
                Audit("local_data_write", "data", new JsonObject { ["before"] = before, ["after"] = after });
            }
            return merged;
        }
    }

    public void DeleteData()
    {
        lock (_gate)
        {
            foreach (var path in new[] { _dataFile, _dataFile + ".tmp", _macFile, _sealFile })
            {
                try { if (File.Exists(path)) File.Delete(path); } catch (IOException) { throw; }
            }
            _integrity = "absent";
            _readOnly = false;
            Audit("local_data_delete", "data", new JsonObject { ["files"] = new JsonArray(Path.GetFileName(_dataFile)) });
        }
    }

    private static bool Exists(string path) => File.Exists(path);

    public static JsonObject PreserveCredentials(JsonObject? existing, JsonObject incoming)
    {
        var result = incoming.DeepClone().AsObject();
        var creds = new JsonObject();
        if (existing?[CredKey] is JsonObject old)
        {
            foreach (var pair in old)
            {
                if (pair.Value is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0) creds[pair.Key] = s;
            }
        }
        if (result[CredKey] is JsonObject supplied)
        {
            foreach (var pair in supplied)
            {
                if (pair.Value is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0) creds[pair.Key] = s;
            }
        }
        if (creds.Count == 0) return result;
        result[CredKey] = creds;
        if (result["config"] is not JsonObject config)
        {
            config = new JsonObject();
            result["config"] = config;
        }
        if (config["passwords"] is not JsonObject passwords)
        {
            passwords = new JsonObject();
            config["passwords"] = passwords;
        }
        foreach (var pair in creds) passwords[pair.Key] = pair.Value?.DeepClone();
        return result;
    }

    private static string Summary(JsonObject? data)
    {
        if (data is null) return "empty";
        var credCount = data[CredKey] is JsonObject creds ? creds.Count : 0;
        var rows = data["records"] is JsonArray records ? records.Count : data["orders"] is JsonArray orders ? orders.Count : 0;
        return $"{data.Count}:{rows}:{credCount}";
    }

    public static (bool Ok, string Message) ValidateNewPassword(string? password)
    {
        if (string.IsNullOrEmpty(password)) return (false, "请输入新密码");
        if (password.Length < 6) return (false, "密码至少 6 位");
        if (WeakPasswords.Contains(password)) return (false, "该密码在弱口令清单里（含旧的默认密码），请换一个");
        if (password.Distinct().Count() == 1) return (false, "密码不能是同一个字符重复");
        return (true, "");
    }

    public static bool VerifyPasswordValue(string password, string stored)
    {
        if (string.IsNullOrEmpty(stored)) return false;
        if (stored.StartsWith(Scheme + "$", StringComparison.Ordinal))
        {
            var parts = stored.Split('$');
            if (parts.Length != 4 || !int.TryParse(parts[1], out var iterations) || iterations < 1 || iterations > 5_000_000) return false;
            byte[] salt, expected;
            try { salt = Convert.FromHexString(parts[2]); expected = Convert.FromHexString(parts[3]); }
            catch (FormatException) { return false; }
            var actual = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, iterations, HashAlgorithmName.SHA256, expected.Length);
            return CryptographicOperations.FixedTimeEquals(actual, expected);
        }
        if (stored.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
        {
            var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(password))).ToLowerInvariant();
            return CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(digest), Encoding.ASCII.GetBytes(stored[7..].Trim().ToLowerInvariant()));
        }
        return CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(password), Encoding.UTF8.GetBytes(stored));
    }

    public static string HashPassword(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var dk = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, Iterations, HashAlgorithmName.SHA256, 32);
        return $"{Scheme}${Iterations}${Convert.ToHexString(salt).ToLowerInvariant()}${Convert.ToHexString(dk).ToLowerInvariant()}";
    }

    private static bool IsUnset(string? stored) => string.IsNullOrEmpty(stored) || stored is "123456" || (stored.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) && string.Equals(stored[7..].Trim(), LegacyDefaultSha256, StringComparison.OrdinalIgnoreCase));
    private static bool IsLegacy(string stored) => stored.Length > 0 && !stored.StartsWith(Scheme + "$", StringComparison.Ordinal);
    private static string SchemeOf(string stored) => stored.StartsWith(Scheme + "$", StringComparison.Ordinal) ? Scheme : stored.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) ? "sha256-unsalted" : "plaintext";

    private (string? Stored, string Source) StoredFor(string module)
    {
        var data = ReadJson(_dataFile);
        if (data?[CredKey] is JsonObject creds && creds[module] is JsonValue cv && cv.TryGetValue<string>(out var c) && c.Length > 0) return (c, "local");
        if (data?["config"] is JsonObject cfg && cfg["passwords"] is JsonObject pws && pws[module] is JsonValue pv && pv.TryGetValue<string>(out var p) && p.Length > 0) return (p, "cloud");
        return (null, "");
    }

    private (bool Ok, string Code, string[] Mods) VerifySession(string? token, string? module = null)
    {
        lock (_gate)
        {
            if (string.IsNullOrWhiteSpace(token)) return (false, "finance_session_required", Array.Empty<string>());
            var dot = token.LastIndexOf('.');
            if (dot <= 0) return (false, "finance_session_invalid", Array.Empty<string>());
            string rawB64 = token[..dot], sig = token[(dot + 1)..];
            byte[] raw;
            try { raw = Base64UrlDecode(rawB64); } catch (FormatException) { return (false, "finance_session_invalid", Array.Empty<string>()); }
            var expect = Convert.ToHexString(HMACSHA256.HashData(_secret, raw)).ToLowerInvariant();
            if (!CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(expect), Encoding.ASCII.GetBytes(sig.ToLowerInvariant()))) return (false, "finance_session_invalid", Array.Empty<string>());
            JsonObject? payload;
            try { payload = JsonNode.Parse(raw) as JsonObject; } catch (JsonException) { return (false, "finance_session_invalid", Array.Empty<string>()); }
            if (payload is null || payload["host"]?.GetValue<string>() != _machine) return (false, "finance_session_invalid", Array.Empty<string>());
            var sid = payload["sid"]?.GetValue<string>() ?? "";
            if (!_sessions.TryGetValue(sid, out var session)) return (false, "finance_session_invalid", Array.Empty<string>());
            var now = _clock().ToUnixTimeSeconds();
            var exp = payload["exp"]?.GetValue<int>() ?? 0;
            if (exp <= now || session.Exp <= now)
            {
                _sessions.Remove(sid);
                return (false, "finance_session_expired", Array.Empty<string>());
            }
            if (!string.IsNullOrEmpty(module) && !session.Mods.Contains(module)) return (false, "finance_session_forbidden", Array.Empty<string>());
            return (true, "", session.Mods);
        }
    }

    private static string Base64UrlEncode(byte[] raw) => Convert.ToBase64String(raw).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    private static byte[] Base64UrlDecode(string text)
    {
        var s = text.Replace('-', '+').Replace('_', '/');
        s += new string('=', (4 - s.Length % 4) % 4);
        return Convert.FromBase64String(s);
    }

    private string IssueSession(string[] modules)
    {
        var sid = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        var iat = (int)_clock().ToUnixTimeSeconds();
        var exp = iat + SessionTtl;
        var mods = modules.Where(m => Modules.Contains(m)).Distinct().OrderBy(m => m, StringComparer.Ordinal).ToArray();
        _sessions[sid] = (exp, mods, iat);
        var payload = new JsonObject { ["sid"] = sid, ["iat"] = iat, ["exp"] = exp, ["host"] = _machine, ["mods"] = new JsonArray(mods.Select(m => (JsonNode?)m).ToArray()) };
        var raw = Encoding.UTF8.GetBytes(Canonical(payload));
        var sig = Convert.ToHexString(HMACSHA256.HashData(_secret, raw)).ToLowerInvariant();
        return Base64UrlEncode(raw) + "." + sig;
    }

    public JsonObject StatusPayload(string? sessionToken)
    {
        lock (_gate)
        {
            var status = new JsonObject();
            var modules = new JsonObject();
            var needs = new JsonArray();
            var data = ReadJson(_dataFile);
            foreach (var key in Modules)
            {
                var (stored, source) = StoredFor(key);
                var unset = IsUnset(stored);
                modules[key] = new JsonObject
                {
                    ["configured"] = !unset,
                    ["needs_setup"] = unset,
                    ["legacy"] = !unset && IsLegacy(stored!),
                    ["source"] = source,
                };
                if (unset) needs.Add(key);
            }
            status["modules"] = modules;
            status["needs_setup"] = needs;
            var (ok, _, mods) = VerifySession(sessionToken);
            var exp = 0;
            if (ok && !string.IsNullOrWhiteSpace(sessionToken))
            {
                var dot = sessionToken.LastIndexOf('.');
                try
                {
                    var raw = Base64UrlDecode(sessionToken[..dot]);
                    var payload = JsonNode.Parse(raw) as JsonObject;
                    var sid = payload?["sid"]?.GetValue<string>() ?? "";
                    if (_sessions.TryGetValue(sid, out var session)) exp = Math.Max(0, session.Exp - (int)_clock().ToUnixTimeSeconds());
                }
                catch (Exception exception) when (exception is FormatException or JsonException) { }
            }
            status["session"] = new JsonObject
            {
                ["active"] = ok,
                ["modules"] = new JsonArray(ok ? mods.Select(m => (JsonNode?)m).ToArray() : Array.Empty<JsonNode?>()),
                ["expires_in"] = ok ? exp : 0,
            };
            status["session_ttl"] = SessionTtl;
            status["read_only"] = _readOnly;
            status["integrity"] = _integrity;
            status["key_mode"] = _keyMode;
            return status;
        }
    }

    public (bool Ok, string Code, JsonObject? Info) Setup(string module, string? newPassword)
    {
        lock (_gate)
        {
            var targets = string.IsNullOrEmpty(module) || module == "all" ? Modules.ToList() : new List<string> { module };
            if (targets.Any(m => !Modules.Contains(m))) return (false, "unknown_module", new JsonObject { ["message"] = "未知的密码模块" });
            var allowed = new List<string>();
            foreach (var m in targets)
            {
                var (stored, _) = StoredFor(m);
                if (IsUnset(stored)) allowed.Add(m);
            }
            if (allowed.Count == 0) return (false, "already_configured", new JsonObject { ["message"] = "该模块已设置密码，请先解锁再在「设置」里修改" });
            var (valid, msg) = ValidateNewPassword(newPassword);
            if (!valid) return (false, "weak_password", new JsonObject { ["message"] = msg });
            var storedMap = new JsonObject();
            var persisted = new List<string>();
            foreach (var m in allowed)
            {
                var hash = HashPassword(newPassword!);
                storedMap[m] = hash;
                if (StoreCredential(m, hash)) persisted.Add(m);
            }
            if (persisted.Count == 0) return (false, "read_only", new JsonObject { ["message"] = "数据处于只读保护（完整性校验失败），请先确认后再设置密码" });
            Audit("password_setup", string.Join(",", persisted), new JsonObject { ["modules"] = new JsonArray(persisted.Select(m => (JsonNode?)m).ToArray()) });
            var storedOut = new JsonObject();
            foreach (var m in persisted) storedOut[m] = storedMap[m]?.DeepClone();
            return (true, "", new JsonObject { ["modules"] = new JsonArray(persisted.Select(m => (JsonNode?)m).ToArray()), ["stored"] = storedOut });
        }
    }

    private bool StoreCredential(string module, string storedHash)
    {
        lock (_gate)
        {
            var state = CheckIntegrity();
            if (_readOnly) return false;
            var data = ReadJson(_dataFile) ?? new JsonObject();
            if (data[CredKey] is not JsonObject creds) { creds = new JsonObject(); data[CredKey] = creds; }
            creds[module] = storedHash;
            if (_financeMode != "cloud")
            {
                if (data["config"] is not JsonObject cfg) { cfg = new JsonObject(); data["config"] = cfg; }
                if (cfg["passwords"] is not JsonObject pws) { pws = new JsonObject(); cfg["passwords"] = pws; }
                pws[module] = storedHash;
            }
            try
            {
                AtomicWriteJson(_dataFile, data);
                var mac = MacOf(data);
                if (mac.Length > 0) Seal(data, mac);
                _integrity = "ok";
                _readOnly = false;
                return true;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }
    }

    public (bool Ok, string Code, JsonObject Info) Unlock(string module, string? password)
    {
        lock (_gate)
        {
            var mod = (module ?? "").Trim();
            if (!Modules.Contains(mod)) return (false, "unknown_module", new JsonObject { ["message"] = "未知的密码模块" });
            if (string.IsNullOrEmpty(password)) return (false, "empty_password", new JsonObject { ["message"] = "请输入密码" });
            var (stored, source) = StoredFor(mod);
            if (IsUnset(stored))
            {
                Audit("unlock_denied", mod, new JsonObject { ["reason"] = "needs_setup" });
                return (false, "needs_setup", new JsonObject { ["message"] = "该模块还没有设置密码（默认密码已停用），请先设置新密码" });
            }
            if (WeakPasswords.Contains(password))
            {
                Audit("unlock_denied", mod, new JsonObject { ["reason"] = "default_password" });
                return (false, "default_password", new JsonObject { ["message"] = "默认密码已停用，请先在「设置 → 敏感模块密码」里设置新密码" });
            }
            if (!VerifyPasswordValue(password, stored!))
            {
                Audit("unlock_denied", mod, new JsonObject { ["reason"] = "wrong_password", ["scheme"] = SchemeOf(stored!) });
                return (false, "wrong_password", new JsonObject { ["message"] = "密码错误" });
            }
            var upgraded = false;
            var storedHash = "";
            if (IsLegacy(stored!))
            {
                var newHash = HashPassword(password);
                if (StoreCredential(mod, newHash))
                {
                    upgraded = true;
                    storedHash = newHash;
                }
                Audit("password_upgraded", mod, new JsonObject { ["from"] = SchemeOf(stored!), ["to"] = Scheme, ["persisted"] = upgraded });
            }
            var token = IssueSession(new[] { mod });
            Audit("unlock_ok", mod, new JsonObject { ["source"] = source, ["upgraded"] = upgraded, ["scheme"] = upgraded ? Scheme : SchemeOf(stored!) });
            var info = new JsonObject { ["session"] = token, ["expires_in"] = SessionTtl, ["modules"] = new JsonArray(mod), ["upgraded"] = upgraded };
            if (storedHash.Length > 0) info["stored_hash"] = storedHash;
            return (true, "", info);
        }
    }

    public (bool Ok, string Code, JsonObject Info) ChangePassword(string module, string? newPassword, string? sessionToken)
    {
        lock (_gate)
        {
            var (okS, codeS, mods) = VerifySession(sessionToken, "settings");
            if (!okS) return (false, codeS == "finance_session_expired" ? "finance_session_expired" : "finance_session_forbidden", new JsonObject { ["message"] = codeS == "finance_session_forbidden" ? "修改密码需要先解锁「设置」模块" : "解锁会话无效" });
            if (!Modules.Contains(module)) return (false, "unknown_module", new JsonObject { ["message"] = "未知的密码模块" });
            var (valid, msg) = ValidateNewPassword(newPassword);
            if (!valid) return (false, "weak_password", new JsonObject { ["message"] = msg });
            var hash = HashPassword(newPassword!);
            if (!StoreCredential(module, hash)) return (false, "read_only", new JsonObject { ["message"] = "数据只读，改密未生效" });
            Audit("password_change", module, new JsonObject { ["to"] = Scheme });
            return (true, "", new JsonObject { ["module"] = module, ["stored_hash"] = hash });
        }
    }

    public bool RevokeSession(string? token)
    {
        lock (_gate)
        {
            if (string.IsNullOrWhiteSpace(token)) return false;
            var dot = token.LastIndexOf('.');
            if (dot <= 0) return false;
            try
            {
                var payload = JsonNode.Parse(Base64UrlDecode(token[..dot])) as JsonObject;
                var sid = payload?["sid"]?.GetValue<string>() ?? "";
                return sid.Length > 0 && _sessions.Remove(sid);
            }
            catch (Exception exception) when (exception is FormatException or JsonException) { return false; }
        }
    }

    public (bool Ok, string Code, JsonObject Info) AcknowledgeIntegrity(bool confirm)
    {
        if (!confirm) return (false, "confirm_required", new JsonObject { ["message"] = "需要显式确认（confirm=true）" });
        lock (_gate)
        {
            var data = ReadJson(_dataFile);
            if (data is null) return (false, "unreadable", new JsonObject { ["message"] = "数据文件不可读，无法建立新基线（请人工检查 print_data.json）" });
            _hmacKey = null;
            var mac = MacOf(data);
            if (mac.Length == 0) return (false, "key_unavailable", new JsonObject { ["message"] = "完整性密钥不可用" });
            Seal(data, mac);
            _integrity = "resealed";
            _readOnly = false;
            Audit("integrity_rebaselined", "integrity", new JsonObject { ["mac"] = mac[..12] + "…" });
            return (true, "", new JsonObject { ["integrity"] = "resealed" });
        }
    }

    public string CurrentMac()
    {
        lock (_gate)
        {
            var data = ReadJson(_dataFile);
            return data is null ? "" : MacOf(data);
        }
    }

    public (bool Ok, string Code, string Message, string[] Mods) VerifyWriteSession(string? token, string? requiredModule)
    {
        var (ok, code, mods) = VerifySession(token, requiredModule);
        if (ok) return (true, "", "", mods);
        if (code == "finance_session_expired") return (false, code, "解锁会话已过期（30 分钟），请重新输入密码", mods);
        if (code == "finance_session_forbidden") return (false, code, "该模块需要单独解锁后才能写入", mods);
        return (false, code, "需要先解锁财务模块（finance_session）才能写入", mods);
    }

    public void Audit(string eventName, string module = "", JsonObject? fields = null, JsonObject? extra = null)
    {
        try
        {
            var record = new JsonObject
            {
                ["ts"] = _clock().ToString("yyyy-MM-ddTHH:mm:sszzz", System.Globalization.CultureInfo.InvariantCulture),
                ["event"] = eventName,
                ["module"] = module ?? "",
            };
            if (fields is not null) record["fields"] = Scrub(fields.DeepClone());
            if (extra is not null) record["extra"] = Scrub(extra.DeepClone());
            lock (_gate)
            {
                var dir = Path.GetDirectoryName(_auditFile);
                if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
                if (File.Exists(_auditFile) && new FileInfo(_auditFile).Length > AuditMaxBytes)
                {
                    try { File.Move(_auditFile, _auditFile + ".1", overwrite: true); } catch (IOException) { }
                }
                File.AppendAllText(_auditFile, Canonical(record) + "\n", new UTF8Encoding(false));
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    private static JsonNode? Scrub(JsonNode? value)
    {
        if (value is JsonObject obj)
        {
            var output = new JsonObject();
            foreach (var pair in obj.Take(50))
            {
                output[pair.Key] = SecretKey.IsMatch(pair.Key) ? "***" : Scrub(pair.Value);
            }
            return output;
        }
        if (value is JsonArray array)
        {
            var children = array.Take(50).Select(item => Scrub(item)).ToArray();
            return new JsonArray(children);
        }
        return value?.DeepClone();
    }
}
