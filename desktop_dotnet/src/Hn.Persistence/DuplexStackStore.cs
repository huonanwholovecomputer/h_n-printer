using System.Text;
using System.Text.Json;

namespace Hn.Persistence;

/// <summary>
/// 攒批清单/批次目录的持久化（对应 Python <c>duplex_stack.py</c> 的 save_manifest /
/// load_manifest / find_pending_batch / discard_batch / keep_only_batch / mark_keep）。
/// 所有路径都由调用方显式传入，绝不访问真实 <c>%APPDATA%</c>、不创建默认目录。
/// </summary>
public static class DuplexStackStore
{
    /// <summary>store_root/&lt;batch_id&gt;/（batch_id 为空时用 batch_unknown，与 Python batch_dir 一致）。</summary>
    public static string BatchDirectory(string storeRoot, string? batchId = null)
    {
        ArgumentNullException.ThrowIfNull(storeRoot);
        return Path.Combine(storeRoot, string.IsNullOrEmpty(batchId) ? "batch_unknown" : batchId);
    }

    public static string ManifestPath(string batchDirectory) =>
        Path.Combine(batchDirectory, DuplexStack.ManifestName);

    public static string KeepMarkerPath(string batchDirectory) =>
        Path.Combine(batchDirectory, DuplexStack.KeepMarker);

    /// <summary>读取指定批次的 stack.json；损坏/缺失/无 entries/不是对象 → null（不抛）。</summary>
    public static DuplexStack? LoadManifest(string batchDirectory)
    {
        if (string.IsNullOrWhiteSpace(batchDirectory))
        {
            return null;
        }

        return LoadManifestFile(ManifestPath(batchDirectory));
    }

    /// <summary>读取指定清单文件（调用方直接传 manifest path 的入口）。</summary>
    public static DuplexStack? LoadManifestFile(string manifestPath)
    {
        if (string.IsNullOrWhiteSpace(manifestPath))
        {
            return null;
        }

        try
        {
            var full = Path.GetFullPath(manifestPath);
            if (!File.Exists(full))
            {
                return null;
            }

            using var doc = JsonDocument.Parse(File.ReadAllText(full));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var stack = DuplexStack.FromDict(root);
            if (stack.Entries.Count == 0)
            {
                return null;
            }

            var rawEntries = new List<JsonElement>();
            if (root.TryGetProperty("entries", out var rawEntriesEl)
                && rawEntriesEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var raw in rawEntriesEl.EnumerateArray())
                {
                    if (raw.ValueKind == JsonValueKind.Object)
                    {
                        rawEntries.Add(raw);
                    }
                }
            }

            for (var i = 0; i < stack.Entries.Count; i++)
            {
                var entry = stack.Entries[i];
                if (i >= rawEntries.Count)
                {
                    stack.Taint($"第 {entry.Seq} 单的清单条目缺失");
                    break;
                }

                var rawEntry = rawEntries[i];
                var rawPlansValid = rawEntry.TryGetProperty("file_plans", out var rawPlans)
                    && rawPlans.ValueKind == JsonValueKind.Array;
                var rawPlanCount = rawPlansValid ? rawPlans.GetArrayLength() : 0;
                if (!rawPlansValid || rawPlanCount != entry.FilePlans.Count)
                {
                    var displayCount = rawPlansValid
                        ? rawPlanCount
                        : rawEntry.TryGetProperty("file_plans", out var rawPlansDisplay)
                            ? PyLenOrZero(rawPlansDisplay)
                            : 0;
                    stack.Taint(
                        $"第 {entry.Seq} 单的文件计划有损坏（{entry.FilePlans.Count}/{displayCount}）");
                    continue;
                }

                var got = DuplexStackPlans.SheetCountOfPlans(entry.ActivePlans());
                if (got != entry.SheetCount)
                {
                    stack.Taint($"第 {entry.Seq} 单的纸张数与页序不一致（清单 {entry.SheetCount} / 实算 {got}）");
                }
            }

            return stack;
        }
        catch (Exception)
        {
            // 坏 JSON / 读取失败 / 任何畸形字段：与 Python load_manifest 相同，视为无遗留。
            return null;
        }
    }

    /// <summary>读取指定批次；损坏/缺失时返回一份新的空叠（不抛）。</summary>
    public static DuplexStack LoadManifestOrEmpty(string batchDirectory) =>
        LoadManifest(batchDirectory) ?? new DuplexStack();

    /// <summary>读取指定清单文件；损坏/缺失时返回一份新的空叠（不抛）。</summary>
    public static DuplexStack LoadManifestFileOrEmpty(string manifestPath) =>
        LoadManifestFile(manifestPath) ?? new DuplexStack();

    /// <summary>把纸叠清单原子写入批次目录（先建目录，再 tmp + replace）。失败返回 false。</summary>
    public static bool SaveManifest(string batchDirectory, DuplexStack stack)
    {
        if (stack is null || string.IsNullOrWhiteSpace(batchDirectory))
        {
            return false;
        }

        try
        {
            Directory.CreateDirectory(Path.GetFullPath(batchDirectory));
        }
        catch (Exception)
        {
            return false;
        }

        return SaveManifestFile(ManifestPath(batchDirectory), stack);
    }

    /// <summary>把纸叠清单原子写入指定路径（调用方直接传 manifest path 的入口）。</summary>
    public static bool SaveManifestFile(string manifestPath, DuplexStack stack)
    {
        if (stack is null || string.IsNullOrWhiteSpace(manifestPath))
        {
            return false;
        }

        string? tmp = null;
        try
        {
            var full = Path.GetFullPath(manifestPath);
            var dir = Path.GetDirectoryName(full);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            tmp = full + ".tmp";
            var json = stack.ToJson(indented: true);
            File.WriteAllText(tmp, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(tmp, full, overwrite: true);
            tmp = null;
            return true;
        }
        catch (Exception)
        {
            if (tmp is not null)
            {
                try
                {
                    if (File.Exists(tmp))
                    {
                        File.Delete(tmp);
                    }
                }
                catch (Exception)
                {
                    // 清理临时文件失败不影响 false 返回值。
                }
            }

            return false;
        }
    }

    /// <summary>
    /// 扫描批次目录，返回修改时间最新的可解析「有单」批次（Python find_pending_batch）；
    /// store_root 不存在/为空/没有可用批次 → null。全部取走的批次照样返回。
    /// </summary>
    public static DuplexStackLoadedBatch? FindPendingBatch(string storeRoot)
    {
        if (string.IsNullOrWhiteSpace(storeRoot))
        {
            return null;
        }

        List<string> dirs;
        try
        {
            var root = Path.GetFullPath(storeRoot);
            if (!Directory.Exists(root))
            {
                return null;
            }

            dirs = Directory.GetDirectories(root).OrderBy(d => d, StringComparer.Ordinal).ToList();
        }
        catch (Exception)
        {
            return null;
        }

        DuplexStackLoadedBatch? best = null;
        var bestMtime = double.NegativeInfinity;
        foreach (var dir in dirs)
        {
            var stack = LoadManifest(dir);
            if (stack is null)
            {
                continue;
            }

            double mtime;
            try
            {
                var info = new FileInfo(ManifestPath(dir));
                mtime = info.LastWriteTimeUtc.Subtract(DateTime.UnixEpoch).TotalSeconds;
            }
            catch (Exception)
            {
                mtime = 0.0;
            }

            if (best is null || mtime > bestMtime)
            {
                bestMtime = mtime;
                best = new DuplexStackLoadedBatch(dir, ManifestPath(dir), stack);
            }
        }

        return best;
    }

    /// <summary>load_latest(store_root) 的别名：返回最新的待续打批次（含批次目录）。</summary>
    public static DuplexStackLoadedBatch? LoadLatest(string storeRoot) => FindPendingBatch(storeRoot);

    /// <summary>load_latest 的"空叠"版本：损坏/缺失时返回新的空 DuplexStack，不抛。</summary>
    public static DuplexStack LoadLatestOrEmpty(string storeRoot) =>
        FindPendingBatch(storeRoot)?.Stack ?? new DuplexStack();

    /// <summary>删掉一个批次目录下的文件并移除目录（不递归；失败返回 false，不存在返回 true）。</summary>
    public static bool DiscardBatch(string batchDirectory)
    {
        if (string.IsNullOrWhiteSpace(batchDirectory))
        {
            return true;
        }

        string full;
        try
        {
            full = Path.GetFullPath(batchDirectory);
        }
        catch (Exception)
        {
            return false;
        }

        if (!Directory.Exists(full))
        {
            return true;
        }

        var ok = true;
        try
        {
            foreach (var file in Directory.GetFiles(full))
            {
                try
                {
                    File.Delete(file);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    ok = false;
                }
            }

            try
            {
                Directory.Delete(full, recursive: false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                ok = false;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ok = false;
        }

        return ok;
    }

    /// <summary>
    /// 清掉批次根目录下除 keep_dir 以外的遗留批次（带 .keep 的人工保留批次不动），返回清理数量。
    /// </summary>
    public static int KeepOnlyBatch(string storeRoot, string? keepDirectory)
    {
        if (string.IsNullOrWhiteSpace(storeRoot))
        {
            return 0;
        }

        List<string> dirs;
        try
        {
            var root = Path.GetFullPath(storeRoot);
            if (!Directory.Exists(root))
            {
                return 0;
            }

            dirs = Directory.GetDirectories(root).OrderBy(d => d, StringComparer.Ordinal).ToList();
        }
        catch (Exception)
        {
            return 0;
        }

        var keep = string.IsNullOrWhiteSpace(keepDirectory) ? string.Empty : ComparePath(keepDirectory);
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        var removed = 0;
        foreach (var dir in dirs)
        {
            try
            {
                if (!string.IsNullOrEmpty(keep)
                    && string.Equals(ComparePath(dir), keep, comparison))
                {
                    continue;
                }
            }
            catch (Exception)
            {
                continue;
            }

            if (IsKept(dir))
            {
                continue;
            }

            if (DiscardBatch(dir))
            {
                removed++;
            }
        }

        return removed;
    }

    /// <summary>该批次是否被标记为"人工保留、别自动清"（.keep 文件存在即真）。</summary>
    public static bool IsKept(string batchDirectory)
    {
        if (string.IsNullOrWhiteSpace(batchDirectory))
        {
            return false;
        }

        try
        {
            return File.Exists(KeepMarkerPath(batchDirectory));
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>打/清"人工保留"标记。</summary>
    public static bool MarkKeep(string batchDirectory, bool on = true)
    {
        if (string.IsNullOrWhiteSpace(batchDirectory))
        {
            return false;
        }

        try
        {
            var full = Path.GetFullPath(batchDirectory);
            if (!Directory.Exists(full))
            {
                return false;
            }

            var path = KeepMarkerPath(full);
            if (on)
            {
                File.WriteAllText(
                    path,
                    "manual keep — 人工核对中，勿自动清理\n",
                    new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            }
            else if (File.Exists(path))
            {
                File.Delete(path);
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static int PyLenOrZero(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Array => element.GetArrayLength(),
        JsonValueKind.Object => element.EnumerateObject().Count(),
        JsonValueKind.String => (element.GetString() ?? string.Empty).Length,
        _ => 0,
    };

    private static string ComparePath(string path)
    {
        var full = Path.GetFullPath(path);
        var trimmed = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return trimmed.Length == 0 ? full : trimmed;
    }
}
