using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Hn.Persistence;

/// <summary>主窗口普通态位置/大小与是否最大化（屏幕坐标/像素，C# WPF 自己保存；Python master 不持久化窗口几何）。</summary>
public sealed record WindowPlacement(int Left, int Top, int Width, int Height, bool Maximized);

/// <summary>
/// W1 设置与数据：window_state.json 保真文档。
/// 结构：{"main_window":{"left":..,"top":..,"width":..,"height":..,"maximized":false}, 未知键...}
/// 未知根键/main_window 内未知键在 SetMainWindow 时保留；坏几何按缺失处理（不抛），由窗口层决定居中/默认尺寸。
/// </summary>
public sealed class WindowStateDocument
{
    internal WindowStateDocument(JsonObject root, bool exists)
    {
        Root = root ?? throw new ArgumentNullException(nameof(root));
        Exists = exists;
    }

    public bool Exists { get; internal set; }
    public JsonObject Root { get; }
    public IReadOnlyList<string> Keys => Root.Select(p => p.Key).ToList();

    public WindowPlacement? MainWindow
    {
        get
        {
            if (Root.TryGetPropertyValue("main_window", out var node) && node is JsonObject window)
            {
                if (ReadInt(window, "left") is { } left && ReadInt(window, "top") is { } top
                    && ReadInt(window, "width") is { } width && ReadInt(window, "height") is { } height
                    && width > 0 && height > 0)
                {
                    var maximized = window.TryGetPropertyValue("maximized", out var maxNode)
                        && maxNode is JsonValue mv && mv.TryGetValue<bool>(out var isMax) && isMax;
                    return new WindowPlacement(left, top, width, height, maximized);
                }
            }

            return null;
        }
    }

    public void SetMainWindow(WindowPlacement placement)
    {
        if (placement.Width <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(placement), "窗口宽度必须大于 0");
        }

        if (placement.Height <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(placement), "窗口高度必须大于 0");
        }

        var window = Root.TryGetPropertyValue("main_window", out var existing) && existing is JsonObject obj
            ? obj
            : new JsonObject();
        window["left"] = placement.Left;
        window["top"] = placement.Top;
        window["width"] = placement.Width;
        window["height"] = placement.Height;
        window["maximized"] = placement.Maximized;
        Root["main_window"] = window;
    }

    public void ClearMainWindow() => Root.Remove("main_window");

    private static int? ReadInt(JsonObject obj, string key)
    {
        if (!obj.TryGetPropertyValue(key, out var node) || node is not JsonValue value)
        {
            return null;
        }

        if (value.TryGetValue<int>(out var i))
        {
            return i;
        }

        if (value.TryGetValue<double>(out var d) && d == Math.Truncate(d) && d is >= int.MinValue and <= int.MaxValue)
        {
            return (int)d;
        }

        return null;
    }
}

/// <summary>
/// W1 设置与数据：window_state.json 原子读写 + .bak 备份 + 恢复。
/// 文件缺失 → Exists=false 空文档；损坏/根非对象 → InvalidDataException，不静默覆盖。
/// </summary>
public static class WindowStateStore
{
    public const string FileName = "window_state.json";

    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static string BackupPathFor(string path) => Path.GetFullPath(path) + ".bak";

    public static string PathForConfigDirectory(string configDirectory) =>
        Path.Combine(Path.GetFullPath(configDirectory), FileName);

    public static WindowStateDocument Read(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var full = Path.GetFullPath(path);
        if (!File.Exists(full))
        {
            return new WindowStateDocument(new JsonObject(), exists: false);
        }

        var raw = File.ReadAllText(full, Encoding.UTF8);
        JsonNode? parsed;
        try
        {
            parsed = JsonNode.Parse(raw, nodeOptions: new JsonNodeOptions { PropertyNameCaseInsensitive = false });
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException($"window_state.json 无法解析，拒绝覆盖：{exception.Message}", exception);
        }

        if (parsed is not JsonObject root)
        {
            throw new InvalidDataException("window_state.json 根不是对象，拒绝覆盖");
        }

        return new WindowStateDocument(root, exists: true);
    }

    public static string? Save(string path, WindowStateDocument document, bool createBackup = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(document);
        var full = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(full);
        if (string.IsNullOrWhiteSpace(directory))
        {
            throw new ArgumentException("窗口状态路径缺少目录：" + path, nameof(path));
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

    public static WindowStateDocument Update(string path, Action<WindowStateDocument> mutate, bool createBackup = true)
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
            throw new FileNotFoundException("window_state.json 备份不存在：" + backup, backup);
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
