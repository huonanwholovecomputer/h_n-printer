using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Hn.Persistence;

public sealed record ProfilesReadResult(
    Dictionary<string, PrinterProfile> Profiles,
    bool Healthy,
    Dictionary<string, JsonElement> TopLevelExtra);

public sealed class ProfilesDocument
{
    [JsonPropertyName("version")]
    public int Version { get; set; } = 1;

    [JsonPropertyName("profiles")]
    public Dictionary<string, PrinterProfile> Profiles { get; set; } = new(StringComparer.Ordinal);

    [JsonExtensionData]
    public Dictionary<string, JsonElement> TopLevelExtra { get; set; } = new();
}

/// <summary>
/// printer_profiles.json 兼容读写（P1-02a）：
///   · 独立文件与 print_config.json 同目录（<see cref="ProfilesPathFor"/>），由调用方传 config 路径，测试不碰 %APPDATA%；
///   · 读容错（缺失/坏 JSON/profiles 非对象 → 空档案 + Healthy=false，绝不抛）；
///   · 兼容无 profiles 外壳的扁平旧格式；未知字段（档案级 + 顶层）原样保留；
///   · 原子写（同目录临时文件 + File.Move overwrite）；保存合并规则：磁盘 ∪ 内存（内存同键优先），内存为空不清盘。
/// </summary>
public static class PrinterProfileStore
{
    public const string FileName = "printer_profiles.json";
    public const int Version = 1;

    public static string ProfilesPathFor(string configPath)
    {
        var full = Path.GetFullPath(string.IsNullOrWhiteSpace(configPath) ? "print_config.json" : configPath);
        var folder = Path.GetDirectoryName(full);
        if (string.IsNullOrEmpty(folder))
        {
            folder = Directory.GetCurrentDirectory();
        }

        return Path.Combine(folder, FileName);
    }

    public static ProfilesReadResult ReadFile(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return new ProfilesReadResult(new Dictionary<string, PrinterProfile>(), false, new Dictionary<string, JsonElement>());
            }

            using var doc = JsonDocument.Parse(File.ReadAllText(path, Encoding.UTF8));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return new ProfilesReadResult(new Dictionary<string, PrinterProfile>(), false, new Dictionary<string, JsonElement>());
            }

            var extra = new Dictionary<string, JsonElement>();
            JsonElement raw;
            if (root.TryGetProperty("profiles", out var profilesEl))
            {
                if (profilesEl.ValueKind != JsonValueKind.Object)
                {
                    return new ProfilesReadResult(new Dictionary<string, PrinterProfile>(), false, new Dictionary<string, JsonElement>());
                }

                raw = profilesEl;
                foreach (var prop in root.EnumerateObject())
                {
                    if (prop.Name is not ("profiles" or "version"))
                    {
                        extra[prop.Name] = prop.Value.Clone();
                    }
                }
            }
            else
            {
                raw = root; // 扁平旧格式 {队列名: 档案}
            }

            var result = new Dictionary<string, PrinterProfile>(StringComparer.Ordinal);
            foreach (var prop in raw.EnumerateObject())
            {
                if (prop.Value.ValueKind == JsonValueKind.Object)
                {
                    result[prop.Name] = ParseProfile(prop.Value);
                }
            }

            return new ProfilesReadResult(result, true, extra);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or ArgumentException or NotSupportedException)
        {
            return new ProfilesReadResult(new Dictionary<string, PrinterProfile>(), false, new Dictionary<string, JsonElement>());
        }
    }

    public static PrinterProfile ParseProfile(JsonElement el)
    {
        var p = new PrinterProfile();
        if (el.ValueKind != JsonValueKind.Object)
        {
            return p;
        }

        foreach (var prop in el.EnumerateObject())
        {
            switch (prop.Name)
            {
                case "auto_duplex":
                    p.AutoDuplex = prop.Value.ValueKind is JsonValueKind.True or JsonValueKind.False ? prop.Value.GetBoolean() : null;
                    break;
                case "capability_source":
                    p.CapabilitySource = AsString(prop.Value);
                    break;
                case "manual_duplex":
                    p.ManualDuplex = BoolOrDefault(prop.Value, false);
                    break;
                case "first":
                    var first = AsString(prop.Value).ToLowerInvariant();
                    p.First = first is "odd" or "even" ? first : "odd";
                    break;
                case "reverse_second":
                    p.ReverseSecond = BoolOrDefault(prop.Value, true);
                    break;
                case "second_rotate_180":
                    p.SecondRotate180 = BoolOrDefault(prop.Value, true);
                    break;
                case "verified_at":
                    p.VerifiedAt = AsString(prop.Value);
                    break;
                case "verified_by":
                    p.VerifiedBy = AsString(prop.Value);
                    break;
                case "note":
                    p.Note = AsString(prop.Value);
                    break;
                case "speed_samples":
                    p.SpeedSamples = ParseSpeedSamples(prop.Value);
                    break;
                case "stack_capacity":
                    p.StackCapacity = Math.Clamp(IntOrDefault(prop.Value, 90), 10, 400);
                    break;
                case "stack_warn_after_sec":
                    p.StackWarnAfterSec = Math.Clamp(IntOrDefault(prop.Value, 1800), 60, 24 * 3600);
                    break;
                case "speed_manual_a":
                    p.SpeedManualA = ClampNumber(prop.Value, 0.0, 0.0, 3600.0);
                    break;
                case "speed_manual_b":
                    p.SpeedManualB = ClampNumber(prop.Value, 0.0, 0.0, 600.0);
                    break;
                case "gate_ratio":
                    p.GateRatio = ClampNumber(prop.Value, 0.5, 0.0, 1.0);
                    break;
                case "flip_ready_sec":
                    p.FlipReadySec = ClampNumber(prop.Value, 0.0, 0.0, 3600.0);
                    break;
                case "landscape_fill":
                    p.LandscapeFill = BoolOrDefault(prop.Value, true);
                    break;
                case "next_order_gate":
                    p.NextOrderGate = BoolOrDefault(prop.Value, false);
                    break;
                case "supports_color":
                    p.SupportsColor = prop.Value.ValueKind is JsonValueKind.True or JsonValueKind.False
                        ? prop.Value.GetBoolean()
                        : null;
                    break;
                case "default_color_mode":
                    p.DefaultColorMode = prop.Value.ValueKind == JsonValueKind.String
                        ? prop.Value.GetString() ?? string.Empty
                        : string.Empty;
                    break;
                default:
                    p.ExtensionData[prop.Name] = prop.Value.Clone();
                    break;
            }
        }

        return p;
    }

    public static void WriteFile(string path, IReadOnlyDictionary<string, PrinterProfile> profiles, IReadOnlyDictionary<string, JsonElement>? topLevelExtra = null)
    {
        var folder = Path.GetDirectoryName(Path.GetFullPath(path)) ?? Directory.GetCurrentDirectory();
        Directory.CreateDirectory(folder);
        var tmp = Path.Combine(folder, "." + Path.GetFileName(path) + "." + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            var options = new JsonWriterOptions { Indented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
            using (var stream = File.Create(tmp))
            using (var writer = new Utf8JsonWriter(stream, options))
            {
                writer.WriteStartObject();
                writer.WriteNumber("version", Version);
                writer.WritePropertyName("profiles");
                writer.WriteStartObject();
                foreach (var pair in profiles)
                {
                    writer.WritePropertyName(pair.Key);
                    WriteProfile(writer, pair.Value);
                }

                writer.WriteEndObject();
                if (topLevelExtra is not null)
                {
                    foreach (var pair in topLevelExtra)
                    {
                        if (pair.Key is "version" or "profiles")
                        {
                            continue;
                        }

                        writer.WritePropertyName(pair.Key);
                        pair.Value.WriteTo(writer);
                    }
                }

                writer.WriteEndObject();
            }

            File.Move(tmp, path, overwrite: true);
        }
        catch
        {
            try
            {
                if (File.Exists(tmp)) File.Delete(tmp);
            }
            catch (Exception)
            {
                // 清理失败不掩盖写错误
            }

            throw;
        }
    }

    /// <summary>W1 设置页保存：先把现有 printer_profiles.json 复制为同目录 .bak，再原子 WriteFile。</summary>
    public static string? WriteFileWithBackup(string path, IReadOnlyDictionary<string, PrinterProfile> profiles, IReadOnlyDictionary<string, JsonElement>? topLevelExtra = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(profiles);
        var full = Path.GetFullPath(path);
        string? backup = null;
        if (File.Exists(full))
        {
            backup = full + ".bak";
            File.Copy(full, backup, overwrite: true);
        }

        WriteFile(full, profiles, topLevelExtra);
        return backup;
    }

    /// <summary>load 合并：旧配置镜像兜底，独立文件同键优先；legacy 非空且文件不健康 ⇒ 迁移写盘（幂等）。</summary>
    public static Dictionary<string, PrinterProfile> MergeOnLoad(
        string configPath,
        IReadOnlyDictionary<string, PrinterProfile> legacyMirror,
        out bool migrated)
    {
        migrated = false;
        var path = ProfilesPathFor(configPath);
        var stored = ReadFile(path);
        var merged = new Dictionary<string, PrinterProfile>(StringComparer.Ordinal);
        foreach (var pair in legacyMirror)
        {
            merged[pair.Key] = pair.Value;
        }

        foreach (var pair in stored.Profiles)
        {
            merged[pair.Key] = pair.Value;
        }

        if (legacyMirror.Count > 0 && !stored.Healthy)
        {
            WriteFile(path, merged, stored.TopLevelExtra);
            migrated = true;
        }

        return merged;
    }

    /// <summary>save 合并：磁盘已有 ∪ 内存（内存同键优先）；内存空不清盘；两边都空且文件不存在不凭空造文件。</summary>
    public static void SaveSynced(string configPath, IReadOnlyDictionary<string, PrinterProfile> memoryProfiles)
    {
        var path = ProfilesPathFor(configPath);
        var disk = ReadFile(path);
        var merged = new Dictionary<string, PrinterProfile>(StringComparer.Ordinal);
        foreach (var pair in disk.Profiles)
        {
            merged[pair.Key] = pair.Value;
        }

        foreach (var pair in memoryProfiles)
        {
            merged[pair.Key] = pair.Value;
        }

        if (merged.Count == 0 && !File.Exists(path))
        {
            return;
        }

        WriteFile(path, merged, disk.TopLevelExtra);
    }

    /// <summary>
    /// 按队列名只更新 <see cref="PrinterProfile.SupportsColor"/> 与
    /// <see cref="PrinterProfile.DefaultColorMode"/>，其余档案字段、其它队列、顶层扩展字段与未知字段原样保留。
    /// <paramref name="configPath"/> 是 print_config.json 的路径（档案文件由 <see cref="ProfilesPathFor"/> 推导）。
    /// </summary>
    public static PrinterProfile UpdateQueueColorSettings(
        string configPath,
        string queueName,
        bool? supportsColor,
        string? defaultColorMode,
        bool createBackup = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(configPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(queueName);
        var path = ProfilesPathFor(configPath);
        var read = ReadFile(path);
        var profiles = new Dictionary<string, PrinterProfile>(StringComparer.Ordinal);
        foreach (var pair in read.Profiles)
        {
            profiles[pair.Key] = pair.Value;
        }

        if (!profiles.TryGetValue(queueName, out var profile))
        {
            profile = new PrinterProfile();
            profiles[queueName] = profile;
        }

        profile.SupportsColor = supportsColor;
        profile.DefaultColorMode = defaultColorMode ?? string.Empty;
        if (createBackup)
        {
            WriteFileWithBackup(path, profiles, read.TopLevelExtra);
        }
        else
        {
            WriteFile(path, profiles, read.TopLevelExtra);
        }

        return profile;
    }

    private static void WriteProfile(Utf8JsonWriter writer, PrinterProfile p)
    {
        writer.WriteStartObject();
        WriteNullableBool(writer, "auto_duplex", p.AutoDuplex);
        writer.WriteString("capability_source", p.CapabilitySource ?? string.Empty);
        writer.WriteBoolean("manual_duplex", p.ManualDuplex);
        writer.WriteString("first", p.First is "even" ? "even" : "odd");
        writer.WriteBoolean("reverse_second", p.ReverseSecond);
        writer.WriteBoolean("second_rotate_180", p.SecondRotate180);
        writer.WriteString("verified_at", p.VerifiedAt ?? string.Empty);
        writer.WriteString("verified_by", p.VerifiedBy ?? string.Empty);
        writer.WriteString("note", p.Note ?? string.Empty);
        writer.WritePropertyName("speed_samples");
        writer.WriteStartArray();
        foreach (var sample in p.SpeedSamples)
        {
            writer.WriteStartArray();
            foreach (var v in sample)
            {
                writer.WriteNumberValue(v);
            }

            writer.WriteEndArray();
        }

        writer.WriteEndArray();
        writer.WriteNumber("stack_capacity", p.StackCapacity);
        writer.WriteNumber("stack_warn_after_sec", p.StackWarnAfterSec);
        writer.WriteNumber("speed_manual_a", p.SpeedManualA);
        writer.WriteNumber("speed_manual_b", p.SpeedManualB);
        writer.WriteNumber("gate_ratio", p.GateRatio);
        writer.WriteNumber("flip_ready_sec", p.FlipReadySec);
        writer.WriteBoolean("landscape_fill", p.LandscapeFill);
        writer.WriteBoolean("next_order_gate", p.NextOrderGate);
        WriteNullableBool(writer, "supports_color", p.SupportsColor);
        writer.WriteString("default_color_mode", PrinterColorPolicy.NormalizeOverride(p.DefaultColorMode));
        foreach (var pair in p.ExtensionData)
        {
            if (IsKnown(pair.Key))
            {
                continue;
            }

            writer.WritePropertyName(pair.Key);
            pair.Value.WriteTo(writer);
        }

        writer.WriteEndObject();
    }

    private static bool IsKnown(string key) => key is
        "auto_duplex" or "capability_source" or "manual_duplex" or "first" or "reverse_second" or
        "second_rotate_180" or "verified_at" or "verified_by" or "note" or "speed_samples" or
        "stack_capacity" or "stack_warn_after_sec" or "speed_manual_a" or "speed_manual_b" or
        "gate_ratio" or "flip_ready_sec" or "landscape_fill" or "next_order_gate" or
        "supports_color" or "default_color_mode";

    private static void WriteNullableBool(Utf8JsonWriter writer, string name, bool? value)
    {
        if (value is null)
        {
            writer.WriteNull(name);
        }
        else
        {
            writer.WriteBoolean(name, value.Value);
        }
    }

    private static string AsString(JsonElement el) => el.ValueKind switch
    {
        JsonValueKind.String => el.GetString() ?? string.Empty,
        JsonValueKind.Null or JsonValueKind.Undefined => string.Empty,
        JsonValueKind.True => "True",
        JsonValueKind.False => "False",
        _ => el.GetRawText(),
    };

    private static bool BoolOrDefault(JsonElement el, bool fallback)
    {
        if (el.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            return el.GetBoolean();
        }

        if (el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out var d) && (d == 0 || d == 1))
        {
            return d == 1;
        }

        return fallback;
    }

    private static int IntOrDefault(JsonElement el, int fallback)
    {
        if (el.ValueKind == JsonValueKind.Number)
        {
            if (el.TryGetInt32(out var i)) return i;
            if (el.TryGetDouble(out var d) && !double.IsNaN(d) && !double.IsInfinity(d)) return (int)d;
        }

        if (el.ValueKind == JsonValueKind.String && int.TryParse(el.GetString(), out var parsed))
        {
            return parsed;
        }

        return fallback;
    }

    private static double ClampNumber(JsonElement el, double fallback, double low, double high)
    {
        double value = fallback;
        if (el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out var d) && !double.IsNaN(d) && !double.IsInfinity(d))
        {
            value = d;
        }

        return Math.Max(low, Math.Min(high, value));
    }

    private static List<List<double>> ParseSpeedSamples(JsonElement el)
    {
        var list = new List<List<double>>();
        if (el.ValueKind != JsonValueKind.Array)
        {
            return list;
        }

        foreach (var item in el.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            var row = new List<double>();
            foreach (var v in item.EnumerateArray())
            {
                if (v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d) && !double.IsNaN(d) && !double.IsInfinity(d))
                {
                    row.Add(d);
                }
                else
                {
                    row.Clear();
                    break;
                }
            }

            if (row.Count == 2)
            {
                list.Add(row);
            }
        }

        return list;
    }
}
