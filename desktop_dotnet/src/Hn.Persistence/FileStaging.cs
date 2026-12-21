using System.Security.Cryptography;
using System.Text;

namespace Hn.Persistence;

/// <summary>
/// W3 文件暂存（对齐 Python local_print_tool/staging.py）：
///   · 暂存根：显式目录（默认 &lt;dataDir&gt;/file_cache，不自行读 %APPDATA%）；
///   · 本地源文件按规范化路径 SHA1 前 12 位分目录 + 安全 basename（主名 ≤120、扩展名 ≤16、非法字符替换为 _）；
///   · 源文件已在暂存区不二次复制；同源同尺寸且副本不旧于源 → 复用；先写 .part 再原子替换，保留源 mtime；
///   · 复制失败（磁盘满/无权限/被占用）回退原路径，绝不挡住添加文件；临时 .part 清理；
///   · reserve/unreserve 标记写入中的文件，Sweep 时永不删除；
///   · Sweep(keepPaths, minAge)：删除不在引用集合（含 reserved）且超过 minAge 的暂存文件；
///     空子目录超过 300s 宽限才删（有新预留路径位于其下则保留）；被占用/删除失败留待下次；跳过 reparse point 目录；
///   · CacheSize 返回（文件数, 总字节数）。
/// </summary>
public sealed class FileStaging
{
    public const int MaxStemLength = 120;
    public const int MaxExtensionLength = 16;
    public const string PartSuffix = ".part";
    public static readonly TimeSpan EmptyDirectoryGrace = TimeSpan.FromSeconds(300);

    private readonly object _reservedGate = new();
    private readonly HashSet<string> _reserved = new(StringComparer.OrdinalIgnoreCase);
    private readonly Func<DateTime> _clock;

    public FileStaging(string stagingRoot, Func<DateTime>? clock = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(stagingRoot);
        StagingRoot = Path.GetFullPath(stagingRoot);
        _clock = clock ?? (() => DateTime.UtcNow);
    }

    public string StagingRoot { get; }

    public static FileStaging ForDataDirectory(string dataDirectory) =>
        new(Path.Combine(Path.GetFullPath(dataDirectory), "file_cache"));

    private static string Normalize(string path)
    {
        try
        {
            return Path.GetFullPath(path).Replace('/', '\\').ToLowerInvariant();
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException or IOException)
        {
            return path.Replace('/', '\\').ToLowerInvariant();
        }
    }

    public bool IsStaged(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        var normalized = Normalize(path);
        var root = Normalize(StagingRoot);
        return normalized == root || normalized.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase);
    }

    public static string SafeBaseName(string? name)
    {
        var baseName = Path.GetFileName((name ?? "").Replace('\\', '/').Replace('/', Path.DirectorySeparatorChar));
        if (string.IsNullOrEmpty(baseName))
        {
            return "file";
        }

        var invalid = new HashSet<char>(Path.GetInvalidFileNameChars()) { '\\', '/', ':', '*', '?', '"', '<', '>', '|' };
        var builder = new StringBuilder(baseName.Length);
        foreach (var ch in baseName)
        {
            if (ch < 32 || invalid.Contains(ch))
            {
                builder.Append('_');
            }
            else
            {
                builder.Append(ch);
            }
        }

        var cleaned = builder.ToString().Trim();
        if (cleaned.Length == 0)
        {
            return "file";
        }

        var extension = Path.GetExtension(cleaned);
        if (extension.Length > MaxExtensionLength)
        {
            extension = extension[..MaxExtensionLength];
        }

        var stem = Path.GetFileNameWithoutExtension(cleaned);
        if (stem.Length > MaxStemLength)
        {
            stem = stem[..MaxStemLength];
        }

        if (stem.Length == 0)
        {
            stem = "file";
        }

        return stem + extension;
    }

    public string StagedPathFor(string sourcePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);
        var tag = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(Normalize(sourcePath)))).ToLowerInvariant()[..12];
        return Path.Combine(StagingRoot, tag, SafeBaseName(sourcePath));
    }

    public string CloudDownloadPath(int taskId, string? originalName)
    {
        var tag = taskId > 0 ? "cloud_" + taskId : "cloud_unknown";
        return Path.Combine(StagingRoot, tag, SafeBaseName(originalName));
    }

    public static bool EnsureDirectoryFor(string path)
    {
        try
        {
            var parent = Path.GetDirectoryName(path);
            if (string.IsNullOrEmpty(parent)) return false;
            Directory.CreateDirectory(parent);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    public void Reserve(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        lock (_reservedGate)
        {
            _reserved.Add(Normalize(path));
        }
    }

    public void Unreserve(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        lock (_reservedGate)
        {
            _reserved.Remove(Normalize(path));
        }
    }

    private HashSet<string> ReservedSnapshot()
    {
        lock (_reservedGate)
        {
            return new HashSet<string>(_reserved, StringComparer.OrdinalIgnoreCase);
        }
    }

    /// <summary>复制源文件到暂存区并返回任务使用路径；失败/空路径/已在暂存区返回源路径。</summary>
    public string StageFile(string? sourcePath)
    {
        if (string.IsNullOrWhiteSpace(sourcePath)) return sourcePath ?? "";
        string source;
        try
        {
            source = Path.GetFullPath(sourcePath);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException or IOException)
        {
            return sourcePath;
        }

        if (IsStaged(source) || !File.Exists(source))
        {
            return source;
        }

        string destination = "";
        var part = "";
        try
        {
            destination = StagedPathFor(source);
            var sourceInfo = new FileInfo(source);
            var destInfo = new FileInfo(destination);
            if (destInfo.Exists && destInfo.Length == sourceInfo.Length && destInfo.LastWriteTimeUtc >= sourceInfo.LastWriteTimeUtc)
            {
                return destination;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            part = destination + PartSuffix;
            TryDelete(part);
            File.Copy(source, part, overwrite: true);
            try
            {
                File.SetLastWriteTimeUtc(part, sourceInfo.LastWriteTimeUtc);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
            }

            try
            {
                File.Move(part, destination, overwrite: true);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // 目标被占用等：退化为直接覆盖，失败则清理 .part。
                File.Copy(source, destination, overwrite: true);
                TryDelete(part);
            }

            return destination;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            if (!string.IsNullOrEmpty(part)) TryDelete(part);
            return source;
        }
    }

    /// <summary>
    /// 按引用清理：删除暂存根及一级子目录下不在 keepPaths ∪ reserved 中、且修改时间早于 minAge 的文件。
    /// 返回删除文件数；被占用/删除失败静默跳过；空目录超过 300s 且无 reserved 位于其下才删。
    /// </summary>
    public int Sweep(IEnumerable<string>? keepPaths, TimeSpan? minAge = null)
    {
        if (!Directory.Exists(StagingRoot)) return 0;
        var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (keepPaths is not null)
        {
            foreach (var path in keepPaths)
            {
                if (!string.IsNullOrWhiteSpace(path)) keep.Add(Normalize(path));
            }
        }

        foreach (var reserved in ReservedSnapshot())
        {
            keep.Add(reserved);
        }

        var minAgeValue = minAge ?? TimeSpan.Zero;
        var now = _clock();
        var removed = 0;

        IEnumerable<string> topEntries;
        try
        {
            topEntries = Directory.EnumerateFileSystemEntries(StagingRoot).ToList();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return 0;
        }

        bool TryRemoveFile(string path)
        {
            try
            {
                if (keep.Contains(Normalize(path))) return false;
                if (minAgeValue > TimeSpan.Zero && now - File.GetLastWriteTimeUtc(path) < minAgeValue) return false;
                File.Delete(path);
                removed++;
                return true;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or FileNotFoundException or DirectoryNotFoundException)
            {
                return false;
            }
        }

        foreach (var entry in topEntries)
        {
            FileAttributes attributes;
            try
            {
                attributes = File.GetAttributes(entry);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            if ((attributes & FileAttributes.Directory) == 0)
            {
                TryRemoveFile(entry);
                continue;
            }

            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                continue; // 不跟随 junction/symlink，防误删暂存外文件
            }

            try
            {
                foreach (var file in Directory.EnumerateFiles(entry))
                {
                    TryRemoveFile(file);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            try
            {
                if (Directory.EnumerateFileSystemEntries(entry).Any()) continue;
                var normalizedDir = Normalize(entry);
                if (keep.Any(k => k == normalizedDir || k.StartsWith(normalizedDir + "\\", StringComparison.OrdinalIgnoreCase))) continue;
                if (now - Directory.GetLastWriteTimeUtc(entry) < EmptyDirectoryGrace) continue;
                Directory.Delete(entry, recursive: false);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or DirectoryNotFoundException)
            {
            }
        }

        return removed;
    }

    public (int Count, long Bytes) CacheSize()
    {
        if (!Directory.Exists(StagingRoot)) return (0, 0);
        long bytes = 0;
        var count = 0;
        try
        {
            foreach (var file in Directory.EnumerateFiles(StagingRoot, "*", SearchOption.AllDirectories))
            {
                try
                {
                    bytes += new FileInfo(file).Length;
                    count++;
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }

        return (count, bytes);
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }
}
