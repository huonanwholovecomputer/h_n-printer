using System.Security;
using System.Text;
using System.Text.Json;

namespace Hn.Persistence;

/// <summary>N-up 拼版缓存清理结果。</summary>
public sealed record NupCachePruneResult(
    int DeletedCount,
    int KeptCount,
    long DeletedBytes,
    long RemainingBytes,
    IReadOnlyList<string> ActivePaths);

/// <summary>
/// N-up 拼版缓存（<c>&lt;dataDirectory&gt;/nup_cache/*.pdf</c>）清理：
///   · 先扫描 dataDirectory 下全部 JSON 里的字符串（含嵌套 JSON 字符串）收集活跃引用；
///     规范化绝对路径落在 nup_cache 下的 .pdf 永不删除；任何 JSON 无法解析时保守跳过清理；
///   · 再删除非活跃且 LastWriteTimeUtc 早于 now - retentionDays 的缓存（边界严格小于，等于保留）；
///   · 若目录现存总字节（含活跃文件）超过 maxBytes，从非活跃文件按最老优先删除直到不超限或无可删；
///   · 删除失败跳过；不碰目录内非 .pdf 文件；不抛启动异常（调用方仍可再兜一层）。
/// </summary>
public static class NupCacheCleaner
{
    public const int DefaultRetentionDays = 7;
    public const long DefaultMaxBytes = 512L * 1024 * 1024;

    private static readonly StringComparer PathComparer = StringComparer.OrdinalIgnoreCase;

    private sealed record CacheFile(string Path, long Length, DateTime LastWriteTimeUtc);

    public static NupCachePruneResult Prune(
        string dataDirectory,
        DateTimeOffset? now = null,
        int retentionDays = DefaultRetentionDays,
        long maxBytes = DefaultMaxBytes)
    {
        if (string.IsNullOrWhiteSpace(dataDirectory))
        {
            return EmptyResult();
        }

        var dataRoot = Path.GetFullPath(dataDirectory);
        var cacheDir = Path.GetFullPath(Path.Combine(dataRoot, "nup_cache"));
        if (!Directory.Exists(cacheDir))
        {
            return EmptyResult();
        }

        var files = new List<CacheFile>();
        try
        {
            foreach (var path in Directory.EnumerateFiles(cacheDir, "*", SearchOption.TopDirectoryOnly))
            {
                if (!string.Equals(Path.GetExtension(path), ".pdf", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                try
                {
                    var info = new FileInfo(path);
                    if (!info.Exists)
                    {
                        continue;
                    }

                    files.Add(new CacheFile(Path.GetFullPath(path), info.Length, info.LastWriteTimeUtc));
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
                {
                    // 单个条目读不到属性：跳过，不因缓存清理阻塞启动。
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return EmptyResult();
        }

        var (active, referencesUnknown) = ScanActiveReferences(dataRoot, cacheDir);
        var activeSet = new HashSet<string>(active, PathComparer);
        if (referencesUnknown)
        {
            // 有 JSON 解析不了：不知道它引用了哪些缓存，保守把所有现存缓存当作活跃（全部保留）。
            foreach (var file in files)
            {
                activeSet.Add(file.Path);
            }
        }

        var activePaths = files
            .Where(file => activeSet.Contains(file.Path))
            .Select(file => file.Path)
            .OrderBy(path => path, PathComparer)
            .ToList();

        var remaining = files.ToList();
        var deletedCount = 0;
        long deletedBytes = 0;

        var retention = Math.Max(0, retentionDays);
        var cutoffUtc = (now ?? DateTimeOffset.Now).UtcDateTime.AddDays(-retention);

        bool TryDelete(CacheFile file)
        {
            try
            {
                if (!File.Exists(file.Path))
                {
                    return false;
                }

                File.Delete(file.Path);
                return true;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                return false;
            }
        }

        // 1) 过期且非活跃：按最老优先删（对最终结果无影响，便于日志/诊断稳定）。
        var expired = remaining
            .Where(file => !activeSet.Contains(file.Path) && file.LastWriteTimeUtc < cutoffUtc)
            .OrderBy(file => file.LastWriteTimeUtc)
            .ThenBy(file => file.Path, PathComparer)
            .ToList();
        foreach (var file in expired)
        {
            if (!TryDelete(file))
            {
                continue;
            }

            remaining.Remove(file);
            deletedCount++;
            deletedBytes += file.Length;
        }

        // 2) 总量超限：从非活跃最老依次删，直到 <= maxBytes 或无非活跃可删。
        var limit = Math.Max(0, maxBytes);
        long totalBytes = remaining.Sum(file => file.Length);
        if (totalBytes > limit)
        {
            var candidates = remaining
                .Where(file => !activeSet.Contains(file.Path))
                .OrderBy(file => file.LastWriteTimeUtc)
                .ThenBy(file => file.Path, PathComparer)
                .ToList();
            foreach (var file in candidates)
            {
                if (totalBytes <= limit)
                {
                    break;
                }

                if (!TryDelete(file))
                {
                    continue;
                }

                remaining.Remove(file);
                deletedCount++;
                deletedBytes += file.Length;
                totalBytes -= file.Length;
            }
        }

        var remainingBytes = remaining.Sum(file => file.Length);
        return new NupCachePruneResult(
            deletedCount,
            remaining.Count,
            deletedBytes,
            remainingBytes,
            activePaths);
    }

    private static NupCachePruneResult EmptyResult() =>
        new(0, 0, 0, 0, Array.Empty<string>());

    private static (HashSet<string> Active, bool Unknown) ScanActiveReferences(string dataRoot, string cacheDir)
    {
        var active = new HashSet<string>(PathComparer);
        var unknown = false;
        List<string> jsonFiles;
        try
        {
            jsonFiles = Directory.EnumerateFiles(dataRoot, "*.json", SearchOption.AllDirectories)
                .Where(path => !IsInsideDirectory(cacheDir, path))
                .ToList();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return (active, true);
        }

        foreach (var path in jsonFiles)
        {
            string text;
            try
            {
                text = File.ReadAllText(path, Encoding.UTF8);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                unknown = true;
                continue;
            }

            try
            {
                using var document = JsonDocument.Parse(text);
                CollectActivePaths(document.RootElement, dataRoot, cacheDir, active, depth: 0);
            }
            catch (JsonException)
            {
                // 坏 JSON 无法确定引用：保守跳过本次清理（全部保留）。
                unknown = true;
            }
        }

        return (active, unknown);
    }

    private static void CollectActivePaths(
        JsonElement element,
        string dataRoot,
        string cacheDir,
        HashSet<string> active,
        int depth)
    {
        if (depth > 16)
        {
            return;
        }

        switch (element.ValueKind)
        {
            case JsonValueKind.String:
            {
                var value = element.GetString();
                if (string.IsNullOrWhiteSpace(value))
                {
                    return;
                }

                var trimmed = value.Trim();
                if (trimmed.StartsWith('{') || trimmed.StartsWith('['))
                {
                    try
                    {
                        using var nested = JsonDocument.Parse(trimmed);
                        CollectActivePaths(nested.RootElement, dataRoot, cacheDir, active, depth + 1);
                    }
                    catch (JsonException)
                    {
                        // 只是普通字符串，继续按路径尝试。
                    }
                }

                TryReferencePath(trimmed, dataRoot, cacheDir, active);
                break;
            }
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    CollectActivePaths(property.Value, dataRoot, cacheDir, active, depth);
                }

                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    CollectActivePaths(item, dataRoot, cacheDir, active, depth);
                }

                break;
        }
    }

    private static void TryReferencePath(
        string candidate,
        string dataRoot,
        string cacheDir,
        HashSet<string> active)
    {
        var trimmed = candidate.Trim().Trim('"', '\'');
        if (trimmed.Length == 0)
        {
            return;
        }

        TryAdd(trimmed);
        if (!Path.IsPathFullyQualified(trimmed))
        {
            try
            {
                TryAdd(Path.Combine(dataRoot, trimmed));
            }
            catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
            {
            }
        }

        void TryAdd(string raw)
        {
            try
            {
                var full = Path.GetFullPath(raw);
                if (!string.Equals(Path.GetExtension(full), ".pdf", StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                if (IsInsideDirectory(cacheDir, full))
                {
                    active.Add(full);
                }
            }
            catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException or SecurityException)
            {
            }
        }
    }

    private static bool IsInsideDirectory(string directory, string path)
    {
        try
        {
            var dirFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
            var fileFull = Path.GetFullPath(path);
            return fileFull.StartsWith(dirFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }
}
