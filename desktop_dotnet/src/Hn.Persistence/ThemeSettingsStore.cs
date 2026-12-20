using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Hn.Persistence;

/// <summary>
/// W1 设置与数据：theme_settings.json 的保真文档（Python master 的 ThemeManager 只认 theme_mode:
/// system/light/dark；C# 写入保持同一键名/取值，并保留本模型不认识的键，Python 读时忽略它们）。
/// </summary>
public sealed class ThemeSettingsDocument
{
    public const string ModeSystem = "system";
    public const string ModeLight = "light";
    public const string ModeDark = "dark";

    internal ThemeSettingsDocument(JsonObject root, bool exists)
    {
        Root = root ?? throw new ArgumentNullException(nameof(root));
        Exists = exists;
    }

    public bool Exists { get; internal set; }
    public JsonObject Root { get; }
    public IReadOnlyList<string> Keys => Root.Select(p => p.Key).ToList();

    /// <summary>已存 mode（不合法/缺失时为 null，便于诊断坏值）；写入模式必须为 system/light/dark。</summary>
    public string? StoredMode => Root.TryGetPropertyValue("theme_mode", out var node) && node is JsonValue value
        && value.TryGetValue<string>(out var text) && IsValidMode(text)
            ? text
            : null;

    /// <summary>生效主题模式：缺失/非法旧值回落 system（与 Python ThemeManager 默认一致）。</summary>
    public string ThemeMode
    {
        get => StoredMode ?? ModeSystem;
        set
        {
            if (!IsValidMode(value))
            {
                throw new ArgumentException($"theme_mode 只能是 system/light/dark，收到 '{value}'", nameof(value));
            }

            Root["theme_mode"] = value;
        }
    }

    public static bool IsValidMode(string? mode) => mode is ModeSystem or ModeLight or ModeDark;

    public JsonNode? GetNode(string key) => Root.TryGetPropertyValue(key, out var node) ? node : null;
}

/// <summary>
/// W1 设置与数据：theme_settings.json 读写（格式与 Python master 的 {"theme_mode": ...} 兼容）。
///   · 缺失 → Exists=false、默认 system；损坏 JSON/非对象 → InvalidDataException（不静默覆盖）；
///   · 保存前 .bak 备份（迁移前备份）、同目录临时文件 + 原子替换、UTF-8 无 BOM / 中文不转义；
///   · 保留未知键；恢复 .bak 原子替换。
/// </summary>
public static class ThemeSettingsStore
{
    public const string FileName = "theme_settings.json";
    public const string ModeSystem = ThemeSettingsDocument.ModeSystem;
    public const string ModeLight = ThemeSettingsDocument.ModeLight;
    public const string ModeDark = ThemeSettingsDocument.ModeDark;

    public static bool IsValidMode(string? mode) => ThemeSettingsDocument.IsValidMode(mode);

    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static string BackupPathFor(string path) => Path.GetFullPath(path) + ".bak";

    public static string PathForConfigDirectory(string configDirectory) =>
        Path.Combine(Path.GetFullPath(configDirectory), FileName);

    public static ThemeSettingsDocument Read(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var full = Path.GetFullPath(path);
        if (!File.Exists(full))
        {
            return new ThemeSettingsDocument(new JsonObject(), exists: false);
        }

        var raw = File.ReadAllText(full, Encoding.UTF8);
        JsonNode? parsed;
        try
        {
            parsed = JsonNode.Parse(raw, nodeOptions: new JsonNodeOptions { PropertyNameCaseInsensitive = false });
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException($"theme_settings.json 无法解析，拒绝覆盖：{exception.Message}", exception);
        }

        if (parsed is not JsonObject root)
        {
            throw new InvalidDataException("theme_settings.json 根不是对象，拒绝覆盖");
        }

        return new ThemeSettingsDocument(root, exists: true);
    }

    public static string? Save(string path, ThemeSettingsDocument document, bool createBackup = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(document);
        var full = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(full);
        if (string.IsNullOrWhiteSpace(directory))
        {
            throw new ArgumentException("设置路径缺少目录：" + path, nameof(path));
        }

        Directory.CreateDirectory(directory);
        string? backupPath = null;
        if (createBackup && File.Exists(full))
        {
            backupPath = BackupPathFor(full);
            File.Copy(full, backupPath, overwrite: true);
        }

        var tmp = full + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(tmp, document.Root.ToJsonString(WriteOptions), new UTF8Encoding(false));
            File.Move(tmp, full, overwrite: true);
            document.Exists = true;
            return backupPath;
        }
        catch
        {
            try
            {
                if (File.Exists(tmp))
                {
                    File.Delete(tmp);
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }

            throw;
        }
    }

    public static ThemeSettingsDocument Update(string path, Action<ThemeSettingsDocument> mutate, bool createBackup = true)
    {
        ArgumentNullException.ThrowIfNull(mutate);
        var document = Read(path);
        mutate(document);
        Save(path, document, createBackup);
        return document;
    }

    public static void RestoreBackup(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var full = Path.GetFullPath(path);
        var backup = BackupPathFor(full);
        if (!File.Exists(backup))
        {
            throw new FileNotFoundException("theme_settings.json 备份不存在：" + backup, backup);
        }

        var tmp = full + "." + Guid.NewGuid().ToString("N") + ".restore";
        try
        {
            File.Copy(backup, tmp, overwrite: true);
            File.Move(tmp, full, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(tmp))
                {
                    File.Delete(tmp);
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }
}
