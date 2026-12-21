using System.Buffers.Binary;
using System.Text;

namespace Hn.Cloud;

public sealed record FontInstallPlan(
    string Path,
    bool Ok,
    string? Reason,
    string? Name = null,
    string? Dest = null,
    long Size = 0,
    bool Subset = false);

/// <summary>
/// W4a 用户级字体安装「纯规划 + 名称解析」部分（对齐 Python font_install.py 的 read_name_table/font_display_name/is_subset_candidate/plan_install/_safe_dest）：
///   · 文件扩展名允许 .ttf/.otf/.ttc/.otc/.fon（不区分大小写）；
///   · 手写最小 sfnt 解析（前 4MB）：支持 TTC/OTC 集合取第一个字体偏移；表目录最多 64 个；name 表最多 256 条记录；
///     读 nameID 1=族名/4=全名/6=PostScript 名，platform 3 用 UTF-16BE，其它 platform 用 Latin-1；去 NUL、trim、含控制字符(<32)丢弃；
///     解析失败/文件损坏一律返回空表，显示名退回文件名去扩展名（不因读不出名字拒绝安装）；
///   · 显示名优先 4 全名 → 1 族名 → 6 PS 名 → 文件名；
///   · 目标目录为 `<LOCALAPPDATA>/Microsoft/Windows/Fonts`（可注入）；目标文件名 = 清理非法字符/首尾空格点后的显示名 + 源扩展名；
///     同名已存在且大小不同 → 追加 -2/-3…；同名已存在且大小相同 → 复用已有；
///   · 子集提示：0 < size < 120KB；
///   · 本类只算「会装成什么」不动系统；实际复制/注册由后续 Windows 安装执行层负责（需四步：复制、AddFontResourceW、HKCU Fonts 注册、WM_FONTCHANGE）。
/// </summary>
public static class FontInstallPlanner
{
    public const long SubsetHintBytes = 120 * 1024;
    private static readonly string[] FontExtensions = { ".ttf", ".otf", ".ttc", ".otc", ".fon" };

    public static bool IsFontFile(string? path)
    {
        if (string.IsNullOrEmpty(path)) return false;
        var ext = Path.GetExtension(path);
        return FontExtensions.Any(e => string.Equals(e, ext, StringComparison.OrdinalIgnoreCase));
    }

    private static ushort U16(byte[] b, int offset) => BinaryPrimitives.ReadUInt16BigEndian(b.AsSpan(offset, 2));
    private static uint U32(byte[] b, int offset) => BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(offset, 4));

    public static IReadOnlyDictionary<int, string> ReadNameTable(string? path)
    {
        var output = new Dictionary<int, string>();
        if (string.IsNullOrWhiteSpace(path)) return output;
        byte[] buffer;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var length = (int)Math.Min(stream.Length, 4L * 1024 * 1024);
            buffer = new byte[length];
            var total = 0;
            while (total < length)
            {
                var read = stream.Read(buffer, total, length - total);
                if (read <= 0) break;
                total += read;
            }

            if (total != length) Array.Resize(ref buffer, total);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or PathTooLongException)
        {
            return output;
        }

        try
        {
            var baseOffset = 0;
            if (buffer.Length >= 16 && buffer[0] == 0x74 && buffer[1] == 0x74 && buffer[2] == 0x63 && buffer[3] == 0x66)
            {
                var first = U32(buffer, 12);
                if (first < (uint)buffer.Length) baseOffset = (int)first;
            }

            if (baseOffset + 12 > buffer.Length) return output;
            var tableCount = U16(buffer, baseOffset + 4);
            var tables = new Dictionary<string, (int Offset, int Length)>(StringComparer.Ordinal);
            for (var i = 0; i < Math.Min((int)tableCount, 64); i++)
            {
                var record = baseOffset + 12 + i * 16;
                if (record + 16 > buffer.Length) break;
                var tag = Encoding.ASCII.GetString(buffer, record, 4);
                var tableOffset = U32(buffer, record + 8);
                var tableLength = U32(buffer, record + 12);
                if (tableOffset <= int.MaxValue && tableLength <= int.MaxValue)
                {
                    tables[tag] = ((int)tableOffset, (int)tableLength);
                }
            }

            if (!tables.TryGetValue("name", out var nameTable)) return output;
            var noff = nameTable.Offset;
            if (noff < 0 || noff + 6 > buffer.Length) return output;
            var count = U16(buffer, noff + 2);
            var stringOffset = U16(buffer, noff + 4);
            for (var i = 0; i < Math.Min((int)count, 256); i++)
            {
                var rec = noff + 6 + i * 12;
                if (rec + 12 > buffer.Length) break;
                var platform = U16(buffer, rec);
                var nameId = U16(buffer, rec + 6);
                var length = U16(buffer, rec + 8);
                var offset = U16(buffer, rec + 10);
                if (nameId is not (1 or 4 or 6) || output.ContainsKey(nameId)) continue;
                var start = (long)noff + stringOffset + offset;
                if (start < 0 || start >= buffer.Length || length == 0) continue;
                var actual = (int)Math.Min(length, buffer.Length - start);
                if (actual <= 0) continue;
                string text;
                try
                {
                    if (platform == 3)
                    {
                        text = Encoding.BigEndianUnicode.GetString(buffer, (int)start, actual & ~1);
                    }
                    else
                    {
                        text = Encoding.Latin1.GetString(buffer, (int)start, actual);
                    }
                }
                catch (Exception exception) when (exception is ArgumentException or DecoderFallbackException)
                {
                    continue;
                }

                text = text.Replace("\0", "").Trim();
                if (text.Length > 0 && text.All(ch => ch >= 32)) output[nameId] = text;
            }
        }
        catch (Exception exception) when (exception is ArgumentException or IndexOutOfRangeException or OverflowException or DecoderFallbackException)
        {
            return new Dictionary<int, string>();
        }

        return output;
    }

    public static string DisplayName(string? path)
    {
        var names = ReadNameTable(path);
        foreach (var id in new[] { 4, 1, 6 })
        {
            if (names.TryGetValue(id, out var name) && !string.IsNullOrWhiteSpace(name)) return name;
        }

        var stem = Path.GetFileNameWithoutExtension(path ?? "");
        return string.IsNullOrWhiteSpace(stem) ? "font" : stem;
    }

    public static bool IsSubsetCandidate(string? path, long hintBytes = SubsetHintBytes)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path)) return false;
            var length = new FileInfo(path).Length;
            return length > 0 && length < hintBytes;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    public static string DefaultFontsDirectory(string? localAppData = null)
    {
        var baseDir = !string.IsNullOrWhiteSpace(localAppData)
            ? localAppData
            : Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(baseDir))
        {
            baseDir = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        }

        return Path.Combine(baseDir, "Microsoft", "Windows", "Fonts");
    }

    private static string SanitizeStem(string? name)
    {
        var builder = new StringBuilder();
        foreach (var ch in name ?? "")
        {
            if (ch < 32 || "<>:\"/\\|?*".IndexOf(ch) >= 0) builder.Append('_');
            else builder.Append(ch);
        }

        var stem = builder.ToString().Trim(' ', '.');
        return stem.Length == 0 ? "font" : stem;
    }

    public static string SafeDestination(string? displayName, string sourcePath, string fontsDirectory)
    {
        var ext = Path.GetExtension(sourcePath);
        if (string.IsNullOrEmpty(ext)) ext = ".ttf";
        var stem = SanitizeStem(displayName);
        var sourceSize = File.Exists(sourcePath) ? new FileInfo(sourcePath).Length : -1;
        var candidate = Path.Combine(fontsDirectory, stem + ext);
        var index = 2;
        while (File.Exists(candidate) && new FileInfo(candidate).Length != sourceSize && index < 10_000)
        {
            candidate = Path.Combine(fontsDirectory, stem + "-" + index + ext);
            index++;
        }

        return candidate;
    }

    public static IReadOnlyList<FontInstallPlan> PlanInstall(IEnumerable<string?>? paths, string? fontsDirectory = null)
    {
        var fontsDir = string.IsNullOrWhiteSpace(fontsDirectory) ? DefaultFontsDirectory() : fontsDirectory!;
        var output = new List<FontInstallPlan>();
        foreach (var raw in paths ?? Array.Empty<string?>())
        {
            var path = raw ?? "";
            if (path.Length == 0 || !File.Exists(path))
            {
                output.Add(new FontInstallPlan(path, false, "文件不存在"));
                continue;
            }

            if (!IsFontFile(path))
            {
                output.Add(new FontInstallPlan(path, false, "不是字体文件（.ttf/.otf/.ttc）"));
                continue;
            }

            try
            {
                var name = DisplayName(path);
                var size = new FileInfo(path).Length;
                var dest = SafeDestination(name, path, fontsDir);
                output.Add(new FontInstallPlan(path, true, null, name, dest, size, size > 0 && size < SubsetHintBytes));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                output.Add(new FontInstallPlan(path, false, exception.Message));
            }
        }

        return output;
    }
}
