using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace Hn.Persistence;

public sealed record FileRetentionSweepResult(
    int Hours,
    int Removed,
    int SkippedReferenced,
    long BytesFreed,
    IReadOnlyList<string> Names);

/// <summary>
/// W3 暂存/下载副本保留期（对齐 Python local_print_tool/retention.py 的 file_cache 部分）：
///   · 上限 168h（7 天）、缺省/0/负数 → 24h（不再允许“永不过期”）；
///   · cloud 任务目录可带 .retention 侧车 {"retention_hours":N}（只存小时数，不含顾客内容）；无效/缺失回落全局；
///   · SweepFileCache：按目录 TTL 清理过期且不在 keepPaths 中的文件；仍被引用而超期的计数 skippedReferenced 不删除；
///     .part/.tmp 残留按 min(TTL, 1h) 清理；带 .retention 的空目录（仅侧车）超过 300s 宽限时删侧车并删除目录；
///   · 文件被占用/删除失败静默留待下次；不跟随 reparse point 目录；时间/时钟可注入便于确定性测试。
/// </summary>
public static class FileRetention
{
    public const int MaxRetentionHours = 168;
    public const int DefaultRetentionHours = 24;
    public const string SidecarName = ".retention";
    public const string KeepMarkerName = ".keep";
    public const double PartMaxAgeSeconds = 3600;
    public const double EmptyDirectoryGraceSeconds = 300;

    public static int ClampHours(int? value, int defaultHours = DefaultRetentionHours, int maximum = MaxRetentionHours)
    {
        if (value is null || value.Value <= 0) return defaultHours;
        return value.Value > maximum ? maximum : value.Value;
    }

    public static int EffectiveHours(int? serverHours, int defaultHours = DefaultRetentionHours) =>
        ClampHours(serverHours, defaultHours);

    public static string SidecarPath(string targetPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetPath);
        return Path.Combine(Path.GetDirectoryName(Path.GetFullPath(targetPath))!, SidecarName);
    }

    /// <summary>写/清除目录侧车；hours≤0/空 → 删除侧车并返回 false；写失败返回 false（不影响下载）。</summary>
    public static bool WriteSidecar(string targetPath, int? retentionHours)
    {
        if (string.IsNullOrWhiteSpace(targetPath)) return false;
        var path = SidecarPath(targetPath);
        var hours = retentionHours ?? 0;
        if (hours <= 0)
        {
            try { if (File.Exists(path)) File.Delete(path); } catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
            return false;
        }

        var tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var payload = new JsonObject { ["retention_hours"] = ClampHours(hours) };
            File.WriteAllText(tmp, payload.ToJsonString(), new UTF8Encoding(false));
            File.Move(tmp, path, overwrite: true);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch (IOException) { }
            return false;
        }
    }

    /// <summary>读目录侧车小时数；缺失/损坏/非正数/无效 → 0（调用方回落全局口径）。</summary>
    public static int ReadSidecar(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory)) return 0;
        try
        {
            var path = Path.Combine(Path.GetFullPath(directory), SidecarName);
            if (!File.Exists(path)) return 0;
            if (JsonNode.Parse(File.ReadAllText(path, Encoding.UTF8)) is not JsonObject root) return 0;
            var node = root["retention_hours"];
            int value;
            if (node is JsonValue jv)
            {
                if (jv.TryGetValue<int>(out var i)) value = i;
                else if (jv.TryGetValue<long>(out var l) && l is >= int.MinValue and <= int.MaxValue) value = (int)l;
                else if (jv.TryGetValue<double>(out var d) && double.IsFinite(d)) value = (int)d;
                else if (jv.TryGetValue<string>(out var s) && int.TryParse(s.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)) value = parsed;
                else return 0;
            }
            else
            {
                return 0;
            }

            return value > 0 ? ClampHours(value) : 0;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or ArgumentException or NotSupportedException or PathTooLongException)
        {
            return 0;
        }
    }

    public static FileRetentionSweepResult SweepFileCache(
        string root,
        IEnumerable<string>? keepPaths = null,
        int? hours = null,
        DateTimeOffset? now = null)
    {
        var effectiveHours = ClampHours(hours);
        var result = new FileRetentionSweepResult(effectiveHours, 0, 0, 0, Array.Empty<string>());
        if (string.IsNullOrWhiteSpace(root)) return result;
        string fullRoot;
        try { fullRoot = Path.GetFullPath(root); } catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException) { return result; }
        if (!Directory.Exists(fullRoot)) return result;

        var current = (now ?? DateTimeOffset.UtcNow).UtcDateTime;
        var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (keepPaths is not null)
        {
            foreach (var path in keepPaths)
            {
                if (string.IsNullOrWhiteSpace(path)) continue;
                try { keep.Add(Normalize(path)); } catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException) { }
            }
        }

        var removed = 0;
        var skipped = 0;
        long freed = 0;
        var names = new List<string>();

        void Consider(string path, double ttlSeconds)
        {
            try
            {
                var info = new FileInfo(path);
                if (!info.Exists) return;
                var age = (current - info.LastWriteTimeUtc).TotalSeconds;
                if (age < 0) return;
                var name = info.Name;
                if (name.EndsWith(".part", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                {
                    if (age > Math.Min(ttlSeconds, PartMaxAgeSeconds))
                    {
                        var len = info.Length;
                        try
                        {
                            File.Delete(path);
                            removed++;
                            freed += len;
                        }
                        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                        {
                        }
                    }

                    return;
                }

                if (age <= ttlSeconds) return;
                if (keep.Contains(Normalize(path)))
                {
                    skipped++;
                    if (names.Count < 20) names.Add(name);
                    return;
                }

                var length = info.Length;
                try
                {
                    File.Delete(path);
                    removed++;
                    freed += length;
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
            }
        }

        void MaybeDropDirectory(string dir)
        {
            try
            {
                var entries = Directory.EnumerateFileSystemEntries(dir).Select(Path.GetFileName).ToList();
                var others = entries.Where(n => !string.Equals(n, SidecarName, StringComparison.OrdinalIgnoreCase)).ToList();
                if (others.Count > 0) return;
                if ((current - Directory.GetLastWriteTimeUtc(dir)).TotalSeconds < EmptyDirectoryGraceSeconds) return;
                var sidecar = Path.Combine(dir, SidecarName);
                if (File.Exists(sidecar))
                {
                    try { File.Delete(sidecar); } catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
                }

                try { Directory.Delete(dir, recursive: false); } catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
            }
        }

        IEnumerable<string> topEntries;
        try { topEntries = Directory.EnumerateFileSystemEntries(fullRoot).ToList(); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return result; }

        foreach (var entry in topEntries)
        {
            FileAttributes attributes;
            try { attributes = File.GetAttributes(entry); } catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { continue; }
            if ((attributes & FileAttributes.Directory) == 0)
            {
                Consider(entry, effectiveHours * 3600.0);
                continue;
            }

            if ((attributes & FileAttributes.ReparsePoint) != 0) continue;
            var dirHours = ReadSidecar(entry);
            if (dirHours <= 0) dirHours = effectiveHours;
            var dirTtl = dirHours * 3600.0;
            List<string> files;
            try { files = Directory.EnumerateFiles(entry).ToList(); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { continue; }
            foreach (var file in files)
            {
                if (string.Equals(Path.GetFileName(file), SidecarName, StringComparison.OrdinalIgnoreCase)) continue;
                Consider(file, dirTtl);
            }

            MaybeDropDirectory(entry);
        }

        return new FileRetentionSweepResult(effectiveHours, removed, skipped, freed, names.ToArray());
    }

    private static string Normalize(string path) =>
        Path.GetFullPath(path).Replace('/', '\\').ToLowerInvariant();
}
