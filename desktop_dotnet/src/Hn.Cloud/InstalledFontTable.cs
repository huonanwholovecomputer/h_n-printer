using System.Text.RegularExpressions;

namespace Hn.Cloud;

/// <summary>
/// W4a 本机已装字体表（对齐 Python system_fonts.font_files 的纯逻辑部分）：
///   · 输入注册表 Fonts 的 (值名, 值数据) 列表（HKLM 先、HKCU 后）；值名去掉尾部
///     ` (TrueType|OpenType|Type1|TrueType Collection|Bitmap)`（忽略大小写），并按 ` & ` 拆出多个族名；
///   · 每个值解析为存在的字体文件：绝对路径只认自身；相对路径依次尝试
///     windowsFontsDir / userFontsDir / systemRoot\System32 / systemRoot；去引号、trim；
///   · 键用 FontName.Key 归一（小写/去空格/中文别名）；同一 key 先到先得（系统级优先）；
///   · 文件不存在/空值跳过；本类不读注册表，由平台层采集后传入（便于测试）。
/// </summary>
public sealed class InstalledFontTable
{
    private static readonly Regex Suffix = new(@"\s*\((?:TrueType|OpenType|Type1|TrueType Collection|Bitmap)\)\s*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private readonly Dictionary<string, string> _paths;

    private InstalledFontTable(Dictionary<string, string> paths) => _paths = paths;

    public int Count => _paths.Count;

    public IReadOnlyDictionary<string, string> Paths => _paths;

    public static InstalledFontTable Build(
        IEnumerable<(string Name, string Value)>? entries,
        string windowsFontsDirectory,
        string? userFontsDirectory = null,
        string? systemRoot = null)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (rawName, rawValue) in entries ?? Array.Empty<(string, string)>())
        {
            var value = (rawValue ?? "").Trim().Trim('"');
            if (value.Length == 0) continue;
            var resolved = ResolvePath(value, windowsFontsDirectory, userFontsDirectory, systemRoot);
            if (resolved is null) continue;
            var name = Suffix.Replace(rawName ?? "", "");
            foreach (var part in Regex.Split(name, @"\s*&\s*"))
            {
                var key = FontName.Key(part);
                if (key.Length == 0) continue;
                map.TryAdd(key, resolved);
            }
        }

        return new InstalledFontTable(map);
    }

    public static string? ResolvePath(string? value, string windowsFontsDirectory, string? userFontsDirectory = null, string? systemRoot = null)
    {
        var name = (value ?? "").Trim().Trim('"');
        if (name.Length == 0) return null;
        var candidates = new List<string>();
        if (Path.IsPathRooted(name))
        {
            candidates.Add(name);
        }
        else
        {
            if (!string.IsNullOrWhiteSpace(windowsFontsDirectory)) candidates.Add(Path.Combine(windowsFontsDirectory, name));
            if (!string.IsNullOrWhiteSpace(userFontsDirectory)) candidates.Add(Path.Combine(userFontsDirectory, name));
            if (!string.IsNullOrWhiteSpace(systemRoot))
            {
                candidates.Add(Path.Combine(systemRoot, "System32", name));
                candidates.Add(Path.Combine(systemRoot, name));
            }
        }

        foreach (var candidate in candidates)
        {
            try
            {
                if (File.Exists(candidate)) return Path.GetFullPath(candidate);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or PathTooLongException)
            {
            }
        }

        return null;
    }

    public bool TryGetPath(string? name, out string path)
    {
        var key = FontName.Key(name ?? "");
        if (key.Length > 0 && _paths.TryGetValue(key, out var found))
        {
            path = found;
            return true;
        }

        path = "";
        return false;
    }

    /// <summary>已装族名 key 列表（去重后的归一 key；供云端字体名匹配/上报持有用）。</summary>
    public IReadOnlyList<string> Keys => _paths.Keys.ToArray();
}
