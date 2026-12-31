using System.IO;
using System.Text;
using System.Text.Json.Nodes;

namespace Hn.Station.Console;

/// <summary>
/// 主机控制台主题偏好（对齐 Python status_ui：默认深色；持久化到
/// <c>&lt;data_dir&gt;/ui_theme.json</c>，内容 {"theme":"light"|"dark"}；
/// 配置不可读时回退 <c>~/.hn_station_ui_theme.json</c>；损坏/未知值回落 dark）。
/// </summary>
public static class ConsoleThemePreferences
{
    public const string FileName = "ui_theme.json";
    public const bool DefaultDark = true;

    public static string PreferencePath(string? configPath = null)
    {
        try
        {
            var cfg = StationConfig.Load(configPath);
            return Path.Combine(cfg.DataDirPath, FileName);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                                       or InvalidOperationException or FormatException)
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return Path.Combine(home, ".hn_station_ui_theme.json");
        }
    }

    public static bool LoadDark(string? configPath = null)
    {
        try
        {
            var path = PreferencePath(configPath);
            if (!File.Exists(path)) return DefaultDark;
            var text = File.ReadAllText(path, new UTF8Encoding(false, true));
            if (text.Length > 0 && text[0] == '\uFEFF') text = text[1..];
            if (JsonNode.Parse(text) is not JsonObject obj) return DefaultDark;
            if (obj["theme"] is JsonValue value && value.TryGetValue<string>(out var theme))
            {
                return string.Equals(theme.Trim(), "light", StringComparison.OrdinalIgnoreCase) ? false : true;
            }

            return DefaultDark;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException
                                       or ArgumentException or InvalidOperationException)
        {
            return DefaultDark;
        }
    }

    public static bool TrySave(string? configPath, bool dark)
    {
        try
        {
            var path = PreferencePath(configPath);
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var tmp = path + ".tmp";
            var bytes = new UTF8Encoding(false).GetBytes(new JsonObject
            {
                ["theme"] = dark ? "dark" : "light",
            }.ToJsonString());
            using (var stream = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush(flushToDisk: true);
            }
            File.Move(tmp, path, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                                       or InvalidOperationException)
        {
            return false;
        }
    }
}
