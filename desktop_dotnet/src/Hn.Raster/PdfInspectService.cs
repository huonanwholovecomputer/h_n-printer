using System.Diagnostics;
using System.Globalization;

namespace Hn.Raster;

/// <summary>pdf.inspect 逐文件错误（item 级，不抛整条请求）。</summary>
public sealed record PdfInspectError(string Code, string Message);

/// <summary>pdf.inspect 一条结果（与 engine-api v1 的 item 字段一一对应）。</summary>
public sealed record PdfInspectEntry(
    string Path,
    int? Pages,
    IReadOnlyList<int> LandscapePages,
    bool Encrypted,
    long ElapsedMs,
    PdfInspectError? Error);

/// <summary>pdf.inspect 批结果（顺序与入参严格一致）。</summary>
public sealed record PdfInspectBatchResult(IReadOnlyList<PdfInspectEntry> Items);

/// <summary>单文件限额（默认 200MB / 2000 页 / 2s，与 engine-api v1 契约一致）。</summary>
public sealed record PdfInspectOptions
{
    public const long DefaultMaxBytes = 200L * 1024 * 1024;
    public const int DefaultMaxPages = 2000;
    public const double DefaultTimeoutSeconds = 2.0;
    public const double MaxTimeoutSeconds = 60.0;
    public const int MaxPaths = 200;

    public long MaxBytes { get; init; } = DefaultMaxBytes;
    public int MaxPages { get; init; } = DefaultMaxPages;
    public double TimeoutSeconds { get; init; } = DefaultTimeoutSeconds;

    public static PdfInspectOptions Default { get; } = new();
}

/// <summary>
/// 进程内 pdf.inspect（P1-01a）：原生 pdfium.dll 读页数/每页真实尺寸/横向页；只读、绝不写文件/改名/移动。
/// 错误码：BAD_PATH / DIRECTORY / NOT_FOUND / TOO_LARGE / NOT_PDF / CORRUPT / ENCRYPTED / TOO_MANY_PAGES / TIMEOUT / ERROR。
/// 成功结果进 LRU 缓存（键 = 路径+长度+LastWriteTimeUtc；失败不缓存）；缓存与输入输出均做副本，不共享可变实例。
/// </summary>
public sealed class PdfInspectService
{
    private static readonly SemaphoreSlim PdfiumGate = new(1, 1);
    private readonly InspectCache _cache = new();

    public int CacheHits => _cache.Hits;
    public int CacheMisses => _cache.Misses;
    public int CacheCount => _cache.Count;
    public void ClearCache() => _cache.Clear();

    public async Task<PdfInspectBatchResult> InspectAsync(
        IReadOnlyList<string> paths,
        PdfInspectOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(paths);
        if (paths.Count > PdfInspectOptions.MaxPaths)
        {
            throw new ArgumentException($"args.paths: at most {PdfInspectOptions.MaxPaths} entries allowed", nameof(paths));
        }

        var opt = options ?? PdfInspectOptions.Default;
        if (opt.MaxBytes < 1) throw new ArgumentOutOfRangeException(nameof(options), "args.maxBytes: must be >= 1");
        if (opt.MaxPages < 1) throw new ArgumentOutOfRangeException(nameof(options), "args.maxPages: must be >= 1");
        if (double.IsNaN(opt.TimeoutSeconds) || double.IsInfinity(opt.TimeoutSeconds) || opt.TimeoutSeconds <= 0)
            throw new ArgumentOutOfRangeException(nameof(options), "args.timeoutSeconds: must be > 0");
        if (opt.TimeoutSeconds > PdfInspectOptions.MaxTimeoutSeconds)
            throw new ArgumentOutOfRangeException(nameof(options), $"args.timeoutSeconds: must be <= {PdfInspectOptions.MaxTimeoutSeconds:g}");

        var results = new List<PdfInspectEntry>(paths.Count);
        foreach (var rawPath in paths)
        {
            var path = rawPath ?? string.Empty;
            var started = Stopwatch.StartNew();
            if (cancellationToken.IsCancellationRequested)
            {
                results.Add(Finish(path, started, "TIMEOUT", "cancelled"));
                continue;
            }

            // 缓存快照要做 stat：同样受单文件墙钟预算约束（坏 UNC 不在调用线程上阻塞）。
            PdfInspectEntry? cached = null;
            string? statProblem = null;
            try
            {
                var lookup = Task.Run(() => _cache.TryGet(path, out var hit) ? hit : null, CancellationToken.None);
                cached = await lookup.WaitAsync(TimeSpan.FromSeconds(opt.TimeoutSeconds), cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                statProblem = $"exceeded {opt.TimeoutSeconds}s budget while stat'ing path";
            }
            catch (OperationCanceledException)
            {
                statProblem = "cancelled";
            }

            if (statProblem is not null)
            {
                results.Add(Finish(path, started, "TIMEOUT", statProblem));
                continue;
            }

            if (cached is not null)
            {
                results.Add(cached);
                continue;
            }

            var entry = await InspectOneAsync(path, opt, cancellationToken).ConfigureAwait(false);
            results.Add(entry);
            if (entry.Error is null && entry.Pages is not null)
            {
                _cache.Put(path, entry);
            }
        }

        return new PdfInspectBatchResult(results);
    }

    private static PdfInspectEntry Finish(
        string path,
        Stopwatch started,
        string? code = null,
        string? message = null,
        int? pages = null,
        List<int>? landscape = null,
        bool encrypted = false)
    {
        started.Stop();
        return new PdfInspectEntry(
            path,
            pages,
            landscape ?? new List<int>(),
            encrypted,
            Math.Max(0, (long)Math.Round(started.Elapsed.TotalMilliseconds, MidpointRounding.AwayFromZero)),
            code is null ? null : new PdfInspectError(code, message ?? code));
    }

    private static async Task<PdfInspectEntry> InspectOneAsync(
        string path,
        PdfInspectOptions opt,
        CancellationToken cancellationToken)
    {
        var started = Stopwatch.StartNew();
        var budget = TimeSpan.FromSeconds(opt.TimeoutSeconds);

        if (string.IsNullOrWhiteSpace(path))
        {
            return Finish(path, started, "BAD_PATH", "path must be a non-empty string");
        }

        try
        {
            if (!Path.IsPathFullyQualified(path))
            {
                return Finish(path, started, "BAD_PATH", "path must be absolute");
            }
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return Finish(path, started, "BAD_PATH", "cannot stat path: " + exception.Message);
        }

        var remaining = budget - started.Elapsed;
        if (remaining <= TimeSpan.Zero)
        {
            return Finish(path, started, "TIMEOUT", $"exceeded {opt.TimeoutSeconds}s budget");
        }

        StatResult stat;
        try
        {
            stat = await Task.Run(() => StatPath(path), CancellationToken.None)
                .WaitAsync(remaining, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return Finish(path, started, "TIMEOUT", $"exceeded {opt.TimeoutSeconds}s budget while stat'ing path");
        }
        catch (OperationCanceledException)
        {
            return Finish(path, started, "TIMEOUT", "cancelled");
        }

        switch (stat.Kind)
        {
            case StatKind.Directory:
                return Finish(path, started, "DIRECTORY", "path is a directory");
            case StatKind.Missing:
                return Finish(path, started, "NOT_FOUND", "file does not exist");
            case StatKind.Error:
                return Finish(path, started, "BAD_PATH", "cannot stat path: " + stat.Message);
        }

        var fileSize = stat.Size;
        if (fileSize > opt.MaxBytes)
        {
            return Finish(path, started, "TOO_LARGE", $"file is {fileSize} bytes (limit {opt.MaxBytes})");
        }

        if (!string.Equals(Path.GetExtension(path), ".pdf", StringComparison.OrdinalIgnoreCase))
        {
            return Finish(path, started, "NOT_PDF", "file extension is not .pdf");
        }

        remaining = budget - started.Elapsed;
        if (remaining <= TimeSpan.Zero)
        {
            return Finish(path, started, "TIMEOUT", $"exceeded {opt.TimeoutSeconds}s budget");
        }

        Task<PdfInspectEntry> scanTask = Task.Run(async () =>
        {
            await PdfiumGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                return ScanWithPdfium(path, opt, started, budget, cancellationToken);
            }
            finally
            {
                PdfiumGate.Release();
            }
        }, CancellationToken.None);

        try
        {
            return await scanTask.WaitAsync(remaining, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return Finish(path, started, "TIMEOUT", $"exceeded {opt.TimeoutSeconds}s budget while opening PDF");
        }
        catch (OperationCanceledException)
        {
            return Finish(path, started, "TIMEOUT", "cancelled");
        }
    }

    private static PdfInspectEntry ScanWithPdfium(
        string path,
        PdfInspectOptions opt,
        Stopwatch started,
        TimeSpan budget,
        CancellationToken cancellationToken)
    {
        PdfiumHandle handle;
        try
        {
            handle = PdfiumHandle.Open(path);
        }
        catch (PdfiumOpenException exception) when (exception.StableCode == "ENCRYPTED")
        {
            return Finish(path, started, "ENCRYPTED", "PDF is encrypted / password protected", encrypted: true);
        }
        catch (PdfiumOpenException exception)
        {
            return Finish(path, started, "CORRUPT", "cannot open PDF: " + exception.Message);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return Finish(path, started, "CORRUPT", "cannot open PDF: " + exception.Message);
        }

        using (handle)
        {
            int pageCount;
            try
            {
                pageCount = handle.PageCount;
            }
            catch (Exception exception)
            {
                return Finish(path, started, "CORRUPT", "cannot read page count: " + exception.Message);
            }

            if (pageCount > opt.MaxPages)
            {
                return Finish(path, started, "TOO_MANY_PAGES", $"{pageCount} pages exceeds limit {opt.MaxPages}", pageCount);
            }

            var landscape = new List<int>();
            for (var index = 0; index < Math.Max(0, pageCount); index++)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    return Finish(path, started, "TIMEOUT", "cancelled", pageCount, landscape);
                }

                if (started.Elapsed > budget)
                {
                    return Finish(path, started, "TIMEOUT",
                        $"exceeded {opt.TimeoutSeconds}s budget after {index} pages", pageCount, landscape);
                }

                try
                {
                    if (!handle.TryGetPageSize(index, out var width, out var height))
                    {
                        return Finish(path, started, "ERROR", $"failed while scanning page {index + 1}", pageCount, landscape);
                    }

                    if (width > height)
                    {
                        landscape.Add(index + 1);
                    }
                }
                catch (Exception exception)
                {
                    return Finish(path, started, "ERROR",
                        $"failed while scanning page {index + 1}: {exception.Message}", pageCount, landscape);
                }
            }

            return Finish(path, started, pages: pageCount, landscape: landscape);
        }
    }

    private enum StatKind { File, Directory, Missing, Error }

    private readonly record struct StatResult(StatKind Kind, long Size, string? Message);

    private static StatResult StatPath(string path)
    {
        try
        {
            // 先验证语法（非法字符/过长 → BAD_PATH，而不是误报 NOT_FOUND）。
            var full = Path.GetFullPath(path);
            if (Directory.Exists(full))
            {
                return new StatResult(StatKind.Directory, 0, null);
            }

            if (!File.Exists(full))
            {
                return new StatResult(StatKind.Missing, 0, null);
            }

            var info = new FileInfo(full);
            return new StatResult(StatKind.File, info.Length, null);
        }
        catch (Exception exception) when (exception is IOException
                                             or UnauthorizedAccessException
                                             or ArgumentException
                                             or NotSupportedException
                                             or PathTooLongException)
        {
            return new StatResult(StatKind.Error, 0, exception.Message);
        }
    }

    private sealed class InspectCache
    {
        private const int MaxEntries = 512;
        private readonly object _lock = new();
        private readonly Dictionary<string, LinkedListNode<Entry>> _index = new(StringComparer.OrdinalIgnoreCase);
        private readonly LinkedList<Entry> _order = new();
        private int _hits;
        private int _misses;

        public int Hits { get { lock (_lock) { return _hits; } } }
        public int Misses { get { lock (_lock) { return _misses; } } }
        public int Count { get { lock (_lock) { return _index.Count; } } }

        public bool TryGet(string path, out PdfInspectEntry entry)
        {
            var key = SnapshotKey(path);
            lock (_lock)
            {
                if (key is not null && _index.TryGetValue(key, out var node) && node is not null)
                {
                    _order.Remove(node);
                    _order.AddFirst(node);
                    _hits++;
                    entry = Clone(node.Value.Item);
                    return true;
                }

                _misses++;
            }

            entry = null!;
            return false;
        }

        public void Put(string path, PdfInspectEntry entry)
        {
            if (entry?.Error is not null || entry?.Pages is null)
            {
                return;
            }

            var key = SnapshotKey(path);
            if (key is null)
            {
                return;
            }

            lock (_lock)
            {
                if (_index.TryGetValue(key, out var existing))
                {
                    existing.Value = new Entry(Clone(entry), path, key);
                    _order.Remove(existing);
                    _order.AddFirst(existing);
                    return;
                }

                var stale = _index
                    .Where(pair => pair.Value.Value.SourcePath.Equals(path, StringComparison.OrdinalIgnoreCase))
                    .Select(pair => pair.Key)
                    .ToList();
                foreach (var staleKey in stale)
                {
                    if (_index.Remove(staleKey, out var staleNode))
                    {
                        _order.Remove(staleNode);
                    }
                }

                var node = _order.AddFirst(new Entry(Clone(entry), path, key));
                _index[key] = node;
                while (_index.Count > MaxEntries && _order.Last is { } last)
                {
                    _order.RemoveLast();
                    _index.Remove(last.Value.SnapshotKey);
                }
            }
        }

        public void Clear()
        {
            lock (_lock)
            {
                _index.Clear();
                _order.Clear();
            }
        }

        private static string? SnapshotKey(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return null;
            }

            try
            {
                var info = new FileInfo(path);
                if (!info.Exists)
                {
                    return null;
                }

                return string.Create(
                    CultureInfo.InvariantCulture,
                    $"{info.FullName}|{info.Length}|{info.LastWriteTimeUtc.Ticks}");
            }
            catch (Exception exception) when (exception is IOException
                                                 or UnauthorizedAccessException
                                                 or ArgumentException
                                                 or NotSupportedException)
            {
                return null;
            }
        }

        private static PdfInspectEntry Clone(PdfInspectEntry entry) => new(
            entry.Path,
            entry.Pages,
            entry.LandscapePages is null ? new List<int>() : new List<int>(entry.LandscapePages),
            entry.Encrypted,
            entry.ElapsedMs,
            entry.Error is null ? null : new PdfInspectError(entry.Error.Code, entry.Error.Message));

        private sealed class Entry
        {
            public Entry(PdfInspectEntry item, string sourcePath, string snapshotKey)
            {
                Item = item;
                SourcePath = sourcePath;
                SnapshotKey = snapshotKey;
            }

            public PdfInspectEntry Item { get; set; }
            public string SourcePath { get; }
            public string SnapshotKey { get; }
        }
    }
}
