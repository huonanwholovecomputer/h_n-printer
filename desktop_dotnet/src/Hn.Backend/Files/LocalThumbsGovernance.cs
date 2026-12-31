using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Hn.Backend.Data;
using Microsoft.Data.Sqlite;

namespace Hn.Backend.Files;

/// <summary>
/// 本地单云端缩略图治理（对照 Python services/files.py _local_thumb_order_dir / _local_thumb_prune）：
///   · 磁盘目录为 &lt;UploadDirectory&gt;/local_thumbs/&lt;order_number&gt;，所有删除严格限定在 root 内，
///     不跟随符号链接/重解析点，拒绝 "." / ".." / 路径分隔符；
///   · SQLite local_order_thumbs 按 order_number 分组，与目录同保留期（days/hours）和 900 单封顶口径；
///   · 保留期优先 app_flags（storage_retention_days/hours，任一存在则缺省 0），其次 retention_config.json 的
///     days/hours，否则默认 7 天 0 小时；ttl=0 表示不按时间删，仅做 maxOrders 封顶。
/// </summary>
public static class LocalThumbsGovernance
{
    public const int DefaultMaxOrders = 900;
    public const int MaxKeepDays = 365;
    private static readonly TimeSpan Beijing = TimeSpan.FromHours(8);

    public static string Root(BackendOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return Path.GetFullPath(Path.Combine(options.UploadDirectory, "local_thumbs"));
    }

    /// <summary>
    /// root 下直接子目录名 → 绝对路径；不安全（空、.、..、首尾点、含 .. 或路径分隔符、绝对路径、越界）返回 null。
    /// 大小写比较在 Windows 上不敏感。
    /// </summary>
    public static string? SafeChildDirectory(string root, string? name)
    {
        if (string.IsNullOrWhiteSpace(root) || string.IsNullOrWhiteSpace(name)) return null;
        if (name == "." || name == "..") return null;
        if (name.StartsWith('.') || name.EndsWith('.')) return null;
        if (name.Contains("..", StringComparison.Ordinal)) return null;
        if (name.IndexOfAny(new[] { '/', '\\', Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }) >= 0) return null;
        if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return null;
        if (Path.IsPathRooted(name)) return null;
        try
        {
            var fullRoot = Path.GetFullPath(root);
            var full = Path.GetFullPath(Path.Combine(fullRoot, name));
            return IsStrictChild(fullRoot, full) ? full : null;
        }
        catch (Exception exception) when (IsFsException(exception) || exception is PathTooLongException)
        {
            return null;
        }
    }

    private static bool IsStrictChild(string fullRoot, string fullCandidate)
    {
        var root = fullRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var prefix = root + Path.DirectorySeparatorChar;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return fullCandidate.Length > prefix.Length && fullCandidate.StartsWith(prefix, comparison);
    }

    private static bool IsReparsePoint(string path)
    {
        try
        {
            var attributes = File.GetAttributes(path);
            return (attributes & FileAttributes.ReparsePoint) != 0;
        }
        catch (Exception exception) when (IsFsException(exception))
        {
            return true;
        }
    }

    private static bool IsFsException(Exception exception)
        => exception is IOException or UnauthorizedAccessException or System.Security.SecurityException
            or ArgumentException or NotSupportedException;

    /// <summary>
    /// 清理 root 下空子目录（含嵌套空目录；非空目录/文件不动；不跟随重解析点）。
    /// 返回删除的目录数；root 不存在返回 0；IO/权限异常吞掉不抛。
    /// </summary>
    public static int RemoveEmptySubdirectories(string root, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(root)) return 0;
        string fullRoot;
        try { fullRoot = Path.GetFullPath(root); }
        catch (Exception exception) when (IsFsException(exception)) { return 0; }
        if (!Directory.Exists(fullRoot)) return 0;
        var removed = 0;
        try
        {
            foreach (var child in new DirectoryInfo(fullRoot).EnumerateDirectories())
            {
                if (ct.IsCancellationRequested) break;
                RemoveEmptyRecursive(fullRoot, child, ct, ref removed);
            }
        }
        catch (Exception exception) when (IsFsException(exception)) { }
        return removed;
    }

    private static void RemoveEmptyRecursive(string fullRoot, DirectoryInfo directory, CancellationToken ct, ref int removed)
    {
        if (ct.IsCancellationRequested) return;
        string full;
        try { full = Path.GetFullPath(directory.FullName); }
        catch (Exception exception) when (IsFsException(exception)) { return; }
        if (!IsStrictChild(fullRoot, full)) return;
        if (IsReparsePoint(full)) return;
        try
        {
            foreach (var child in directory.EnumerateDirectories())
            {
                if (ct.IsCancellationRequested) return;
                RemoveEmptyRecursive(fullRoot, child, ct, ref removed);
            }
        }
        catch (Exception exception) when (IsFsException(exception))
        {
            return; // 无法完整枚举就不删，避免误删仍被占用的目录
        }
        try
        {
            if (!Directory.Exists(full) || IsReparsePoint(full)) return;
            if (Directory.EnumerateFileSystemEntries(full).Any()) return;
            Directory.Delete(full, recursive: false);
            removed++;
        }
        catch (Exception exception) when (IsFsException(exception)) { }
    }

    /// <summary>
    /// 目录治理：先安全清空目录；ttl=keepDays*86400+keepHours*3600 大于 0 时删 LastWriteTimeUtc 早于 now-ttl
    /// 的顶层订单目录，否则不按时间删；剩余超过 maxOrders 时按 mtime 最旧优先删至 maxOrders。
    /// 返回删除的顶层目录数（含空目录；嵌套空目录清理的数量也计入）。失败跳过不抛。
    /// </summary>
    public static int PruneDirectories(string root, int keepDays, int keepHours, DateTimeOffset now, int maxOrders = DefaultMaxOrders)
    {
        if (string.IsNullOrWhiteSpace(root)) return 0;
        string fullRoot;
        try { fullRoot = Path.GetFullPath(root); }
        catch (Exception exception) when (IsFsException(exception)) { return 0; }
        if (!Directory.Exists(fullRoot)) return 0;
        var removed = RemoveEmptySubdirectories(fullRoot);
        var directories = new List<(string Path, DateTime LastWriteUtc)>();
        try
        {
            foreach (var info in new DirectoryInfo(fullRoot).EnumerateDirectories())
            {
                var full = SafeChildDirectory(fullRoot, info.Name);
                if (full is null || !IsStrictChild(fullRoot, full)) continue;
                if (IsReparsePoint(full)) continue;
                try { directories.Add((full, info.LastWriteTimeUtc)); }
                catch (Exception exception) when (IsFsException(exception)) { }
            }
        }
        catch (Exception exception) when (IsFsException(exception)) { }
        directories.Sort((a, b) =>
        {
            var compare = a.LastWriteUtc.CompareTo(b.LastWriteUtc);
            return compare != 0 ? compare : string.CompareOrdinal(a.Path, b.Path);
        });
        var ttlSeconds = (long)keepDays * 86400L + (long)keepHours * 3600L;
        var keep = new List<(string Path, DateTime LastWriteUtc)>();
        if (ttlSeconds > 0)
        {
            var cutoff = now.UtcDateTime.AddSeconds(-ttlSeconds);
            var expired = new List<(string Path, DateTime LastWriteUtc)>();
            foreach (var item in directories)
            {
                if (item.LastWriteUtc < cutoff) expired.Add(item);
                else keep.Add(item);
            }
            removed += DeleteDirectories(fullRoot, expired);
        }
        else
        {
            keep = directories;
        }
        var limit = Math.Max(0, maxOrders);
        if (keep.Count > limit)
        {
            var overflow = keep.Count - limit;
            removed += DeleteDirectories(fullRoot, keep.GetRange(0, overflow));
        }
        return removed;
    }

    private static int DeleteDirectories(string fullRoot, List<(string Path, DateTime LastWriteUtc)> targets)
    {
        var deleted = 0;
        foreach (var (path, _) in targets)
        {
            var safe = SafeChildDirectory(fullRoot, Path.GetFileName(path));
            if (safe is null || !IsStrictChild(fullRoot, safe)) continue;
            if (IsReparsePoint(safe)) continue;
            try
            {
                if (!Directory.Exists(safe)) continue;
                if (IsReparsePoint(safe)) continue;
                Directory.Delete(safe, recursive: true);
                deleted++;
            }
            catch (Exception exception) when (IsFsException(exception)) { }
        }
        return deleted;
    }

    /// <summary>
    /// 治理 SQLite local_order_thumbs：按 order_number 分组取 MAX(updated_at)。
    /// ttl&gt;0 删 MAX(updated_at) &lt; now-ttl 的组，剩余组超过 maxOrders 按时间升序删最旧组；
    /// 返回删除的 order 组数（不是行数）。空表返回 0，SQL 全部参数化。
    /// updated_at 为北京时间 "yyyy-MM-dd HH:mm:ss"。
    /// </summary>
    public static async Task<int> PruneDatabaseAsync(SqliteConnectionFactory factory, int keepDays, int keepHours,
        DateTimeOffset now, int maxOrders = DefaultMaxOrders, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(factory);
        var groups = new List<(string OrderNumber, DateTimeOffset UpdatedAt)>();
        await using (var conn = await factory.OpenAsync(cancellationToken: ct).ConfigureAwait(false))
        {
            await using (var query = conn.CreateCommand())
            {
                query.CommandText = "SELECT order_number, MAX(updated_at) FROM local_order_thumbs GROUP BY order_number";
                await using var reader = await query.ExecuteReaderAsync(ct).ConfigureAwait(false);
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    var orderNumber = reader.IsDBNull(0) ? "" : reader.GetString(0);
                    var raw = reader.IsDBNull(1) ? "" : reader.GetString(1);
                    groups.Add((orderNumber, ParseLocalTimestamp(raw)));
                }
            }
            if (groups.Count == 0) return 0;
            groups.Sort((a, b) =>
            {
                var compare = a.UpdatedAt.CompareTo(b.UpdatedAt);
                return compare != 0 ? compare : string.CompareOrdinal(a.OrderNumber, b.OrderNumber);
            });
            var ttlSeconds = (long)keepDays * 86400L + (long)keepHours * 3600L;
            var targets = new List<string>();
            var keep = new List<(string OrderNumber, DateTimeOffset UpdatedAt)>();
            if (ttlSeconds > 0)
            {
                var cutoff = now.AddSeconds(-ttlSeconds);
                foreach (var group in groups)
                {
                    if (group.UpdatedAt < cutoff) targets.Add(group.OrderNumber);
                    else keep.Add(group);
                }
            }
            else
            {
                keep = groups;
            }
            var limit = Math.Max(0, maxOrders);
            if (keep.Count > limit)
            {
                var overflow = keep.Count - limit;
                for (var i = 0; i < overflow; i++) targets.Add(keep[i].OrderNumber);
            }
            if (targets.Count == 0) return 0;
            await using var tx = conn.BeginTransaction(deferred: false);
            foreach (var chunk in targets.Chunk(500))
            {
                await using var delete = conn.CreateCommand();
                delete.Transaction = tx;
                var marks = string.Join(",", chunk.Select((_, index) => "$p" + index.ToString(CultureInfo.InvariantCulture)));
                delete.CommandText = $"DELETE FROM local_order_thumbs WHERE order_number IN ({marks})";
                for (var index = 0; index < chunk.Length; index++)
                    delete.Parameters.AddWithValue("$p" + index.ToString(CultureInfo.InvariantCulture), chunk[index]);
                await delete.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
            await tx.CommitAsync(ct).ConfigureAwait(false);
            return targets.Count;
        }
    }

    private static DateTimeOffset ParseLocalTimestamp(string raw)
    {
        if (DateTime.TryParseExact(raw, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
            return new DateTimeOffset(DateTime.SpecifyKind(parsed, DateTimeKind.Unspecified), Beijing);
        if (DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.None, out var offset)) return offset;
        return DateTimeOffset.MaxValue; // 无法解析的时间按"最新"保留，避免误删
    }

    /// <summary>
    /// 同步读取保留期：优先连接内 app_flags（任一存在则另一项缺省 0；clamp 非负与上限），
    /// 否则 options.RetentionConfigPath JSON（缺省 7/0），否则默认 7 天 0 小时。
    /// </summary>
    public static (int Days, int Hours) ReadRetention(BackendOptions? options, SqliteConnection? conn)
    {
        if (conn is not null)
        {
            try
            {
                string? daysRaw = null, hoursRaw = null;
                using var query = conn.CreateCommand();
                query.CommandText = "SELECT key, value FROM app_flags WHERE key IN ('storage_retention_days','storage_retention_hours')";
                using var reader = query.ExecuteReader();
                while (reader.Read())
                {
                    var key = reader.IsDBNull(0) ? "" : reader.GetString(0);
                    var value = reader.IsDBNull(1) ? "" : reader.GetString(1);
                    if (key == "storage_retention_days") daysRaw = value;
                    else if (key == "storage_retention_hours") hoursRaw = value;
                }
                if (daysRaw is not null || hoursRaw is not null)
                {
                    var days = int.TryParse(daysRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var d)
                        ? Math.Clamp(d, 0, MaxKeepDays) : 0;
                    var hours = int.TryParse(hoursRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var h)
                        ? Math.Clamp(h, 0, 23) : 0;
                    return (days, hours);
                }
            }
            catch (Exception exception) when (exception is SqliteException or InvalidOperationException or NotSupportedException)
            {
                // 读 flags 失败（表未初始化/连接已破坏）→ 回落文件配置
            }
        }
        try
        {
            var path = options?.RetentionConfigPath ?? "";
            if (!string.IsNullOrWhiteSpace(path) && File.Exists(path)
                && JsonNode.Parse(File.ReadAllText(path, Encoding.UTF8)) is JsonObject config)
            {
                var days = JsonInt(config, "days", 7);
                var hours = JsonInt(config, "hours", 0);
                return (Math.Clamp(days, 0, MaxKeepDays), Math.Clamp(hours, 0, 23));
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException
                                              or NotSupportedException or ArgumentException)
        {
        }
        return (7, 0);
    }

    private static int JsonInt(JsonObject config, string key, int fallback)
    {
        var node = config[key];
        if (node is null) return fallback;
        var raw = node is JsonValue value && value.TryGetValue<string>(out var text) ? text : node.ToJsonString().Trim('"');
        return int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : fallback;
    }

    /// <summary>打开只读连接读取保留期（读失败自动回落 JSON/默认值，不抛）。</summary>
    public static async Task<(int Days, int Hours)> ResolveRetentionAsync(SqliteConnectionFactory factory, BackendOptions options, CancellationToken ct = default)
    {
        if (factory is not null)
        {
            try
            {
                await using var conn = await factory.OpenAsync(readOnly: true, cancellationToken: ct).ConfigureAwait(false);
                var (days, hours) = ReadRetention(options, conn);
                return (days, hours);
            }
            catch (Exception exception) when (exception is SqliteException or IOException or UnauthorizedAccessException
                                                  or InvalidOperationException or ArgumentException or NotSupportedException)
            {
            }
        }
        return ReadRetention(options, null);
    }
}
