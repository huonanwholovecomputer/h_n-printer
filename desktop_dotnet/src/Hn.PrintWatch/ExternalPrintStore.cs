using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Hn.PrintWatch;

/// <summary>
/// W4b 外部打印账本（对齐 Python print_watch.ExternalPrintStore）：
///   · JSON 文件（默认形态为数组；兼容 {"items":[...]}）；记录按 ExternalPrintRecord.Key=(Printer,JobId,DetectedAt) 去重；
///   · 损坏文件保留 .corrupt 副本后从空账本继续；坏行/非对象行跳过；最多 2000 条（超限丢最旧）；
///   · 作业已记录判断 Has(printer,jobId,submitted)：带 submitted 用 Identity=(printer,jobId,submitted)，不带则只比 (printer,jobId)；
///   · Add 幂等（重复 key 返回 false）；Update 按 key 整条替换并归一 single-page duplex；
///   · SetPages（pages_source=confirmed）、SetStatus（new/confirmed/ignored）、SetManualStatus（sent/pending/failed/cancelled，不动 status）、
///     SetManualMeta（owner trim/≤32、type receive/self）均原子落盘；索引无效返回 null；非法状态抛 ArgumentException；
///   · Save/Clear 原子写（同目录临时文件 + 覆盖移动），UTF-8 无 BOM、缩进；
///   · 跨线程 + 跨进程共享锁：以规范化全路径（case-insensitive）的 SHA256 命名 Mutex，
///     同进程多实例共享进程内锁；写操作锁内强制重读合并磁盘最新记录后再原子替换；
///     锁对象创建/获取异常时保留进程内锁降级，不让缓存清理/写入损坏文件；
///   · 类不自行决定默认路径（构造必须显式 path），测试不碰真实 %APPDATA%。
/// </summary>
public sealed class ExternalPrintStore
{
    public const int MaxEntries = 2000;
    private static readonly ConcurrentDictionary<string, object> ProcessPathGates = new(StringComparer.OrdinalIgnoreCase);
    private readonly string _path;
    private readonly object _gate = new();
    private readonly object _processGate;
    private readonly string _sharedLockName;
    private List<ExternalPrintRecord>? _items;

    public ExternalPrintStore(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("账本路径不能为空", nameof(path));
        _path = Path.GetFullPath(path);
        var normalizedKey = NormalizePathForLock(_path);
        _sharedLockName = LockNameForPath(_path);
        _processGate = ProcessPathGates.GetOrAdd(normalizedKey, _ => new object());
    }

    public string LedgerPath => _path;
    public string SharedLockName => _sharedLockName;

    /// <summary>规范化全路径（case-insensitive）的 SHA256 → Windows 命名 Mutex 名。</summary>
    public static string LockNameForPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("账本路径不能为空", nameof(path));
        var normalized = NormalizePathForLock(Path.GetFullPath(path));
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized))).ToLowerInvariant();
        return @"Local\HN_ExternalPrintStore_Lock_" + hash;
    }

    private static string NormalizePathForLock(string fullPath)
    {
        // 要求 full path + case-insensitive：Windows 同一文件的大小写/相对路径写法必须落到同一把锁。
        return fullPath.Replace('/', '\\').ToUpperInvariant();
    }

    private StoreLock AcquireLock() => StoreLock.Acquire(_gate, _processGate, _sharedLockName);

    /// <summary>实例锁（_gate）+ 同路径进程内锁 + 命名 Mutex（跨进程）；异常安全降级。</summary>
    private sealed class StoreLock : IDisposable
    {
        private readonly object _instanceGate;
        private readonly object? _processGate;
        private Mutex? _mutex;
        private bool _holdsMutex;
        private bool _disposed;

        private StoreLock(object instanceGate, object? processGate, Mutex? mutex, bool holdsMutex)
        {
            _instanceGate = instanceGate;
            _processGate = processGate;
            _mutex = mutex;
            _holdsMutex = holdsMutex;
        }

        public static StoreLock Acquire(object instanceGate, object processGate, string mutexName)
        {
            Monitor.Enter(instanceGate);
            var processEntered = false;
            Mutex? mutex = null;
            var holds = false;
            try
            {
                Monitor.Enter(processGate);
                processEntered = true;
                try
                {
                    mutex = new Mutex(false, mutexName);
                    try
                    {
                        holds = mutex.WaitOne();
                    }
                    catch (AbandonedMutexException)
                    {
                        // 前一个持锁进程崩溃：Mutex 所有权已转到本线程，可安全继续。
                        holds = true;
                    }
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    // 命名对象不可用（权限/系统异常）：降级为仅进程内锁，不损坏文件也不阻断写入。
                    try { mutex?.Dispose(); } catch (Exception) { }
                    mutex = null;
                    holds = false;
                }
            }
            catch (Exception)
            {
                // 实际只会在 Monitor.Enter 极端失败时抛出；清理已获取的部分并继续上抛由调用方处理。
                if (processEntered) Monitor.Exit(processGate);
                Monitor.Exit(instanceGate);
                throw;
            }

            return new StoreLock(instanceGate, processGate, mutex, holds);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try
            {
                if (_holdsMutex && _mutex is not null)
                {
                    try { _mutex.ReleaseMutex(); } catch (ApplicationException) { }
                }
            }
            finally
            {
                try { _mutex?.Dispose(); } catch (Exception) { }
                _mutex = null;
                if (_processGate is not null) Monitor.Exit(_processGate);
                Monitor.Exit(_instanceGate);
            }
        }
    }

    public static JsonObject ToJson(ExternalPrintRecord record)
    {
        var r = ExternalPrintRules.Normalize(record);
        return new JsonObject
        {
            ["job_id"] = r.JobId,
            ["printer"] = r.Printer,
            ["document"] = r.Document,
            ["user"] = r.User,
            ["pages"] = r.Pages,
            ["pages_source"] = r.PagesSource,
            ["duplex"] = r.Duplex,
            ["simplex_pages"] = r.SimplexPages,
            ["color"] = r.Color,
            ["copies"] = r.Copies,
            ["size_bytes"] = r.SizeBytes,
            ["detected_at"] = r.DetectedAt,
            ["submitted"] = r.Submitted,
            ["printer_virtual"] = r.PrinterVirtual,
            ["status"] = r.Status,
            ["manual_status"] = r.ManualStatus,
            ["manual_status_by"] = r.ManualStatusBy,
            ["manual_status_at"] = r.ManualStatusAt,
            ["manual_owner"] = r.ManualOwner,
            ["manual_type"] = r.ManualType,
        };
    }

    private List<ExternalPrintRecord> LoadUnlocked(bool force = false)
    {
        if (_items is not null && !force) return _items;
        _items = ReadFileUnlocked();
        return _items;
    }

    private List<ExternalPrintRecord> ReadFileUnlocked()
    {
        var result = new List<ExternalPrintRecord>();
        if (!File.Exists(_path)) return result;
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(File.ReadAllText(_path, Encoding.UTF8));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or DecoderFallbackException)
        {
            try { File.Copy(_path, _path + ".corrupt", overwrite: true); } catch (Exception copyEx) when (copyEx is IOException or UnauthorizedAccessException) { }
            return result;
        }

        JsonArray? rows;
        if (root is JsonObject obj && obj["items"] is JsonArray wrapped) rows = wrapped;
        else if (root is JsonArray direct) rows = direct;
        else return result;

        var seen = new HashSet<(string, int, string)>();
        foreach (var row in rows)
        {
            var record = ExternalPrintRules.TryFromJson(row);
            if (record is null || !seen.Add(record.Key)) continue;
            result.Add(record);
        }

        if (result.Count > MaxEntries) result.RemoveRange(0, result.Count - MaxEntries);
        return result;
    }

    public IReadOnlyList<ExternalPrintRecord> Load(bool force = false)
    {
        using var _ = AcquireLock();
        return LoadUnlocked(force).ToArray();
    }

    public IReadOnlyList<ExternalPrintRecord> Items() => Load();

    public int Count => Load().Count;

    public HashSet<(string Printer, int JobId, long Submitted)> KnownJobKeys()
    {
        using var _ = AcquireLock();
        return LoadUnlocked().Select(i => i.Identity).ToHashSet();
    }

    public bool Has(string printer, int jobId, long? submitted = null)
    {
        var name = printer ?? "";
        var keys = KnownJobKeys();
        return submitted is null
            ? keys.Any(k => k.Printer == name && k.JobId == jobId)
            : keys.Contains((name, jobId, submitted.Value));
    }

    public bool Add(ExternalPrintRecord item)
    {
        ArgumentNullException.ThrowIfNull(item);
        var normalized = ExternalPrintRules.Normalize(item);
        using var _ = AcquireLock();
        var items = LoadUnlocked(force: true); // 锁内强制重读，合并其它实例/进程刚写入的记录
        if (items.Any(x => x.Key == normalized.Key)) return false;
        items.Add(normalized);
        if (items.Count > MaxEntries) items.RemoveRange(0, items.Count - MaxEntries);
        _items = items;
        SaveUnlocked(items);
        return true;
    }

    public bool Update(ExternalPrintRecord item)
    {
        ArgumentNullException.ThrowIfNull(item);
        var normalized = ExternalPrintRules.Normalize(item);
        using var _ = AcquireLock();
        var items = LoadUnlocked(force: true);
        var index = items.FindIndex(x => x.Key == normalized.Key);
        if (index < 0) return false;
        items[index] = normalized;
        SaveUnlocked(items);
        return true;
    }

    private ExternalPrintRecord? Mutate(int index, Func<ExternalPrintRecord, ExternalPrintRecord> change)
    {
        using var _ = AcquireLock();
        var items = LoadUnlocked(force: true);
        if (index < 0 || index >= items.Count) return null;
        var updated = ExternalPrintRules.Normalize(change(items[index]));
        items[index] = updated;
        SaveUnlocked(items);
        return updated;
    }

    public ExternalPrintRecord? SetPages(int index, int pages) =>
        Mutate(index, item => item with { Pages = pages, PagesSource = ExternalPrintConstants.SourceConfirmed });

    public ExternalPrintRecord? SetStatus(int index, string? status)
    {
        var normalized = (status ?? "").Trim();
        if (!ExternalPrintConstants.Statuses.Contains(normalized)) throw new ArgumentException("未知状态: " + status, nameof(status));
        return Mutate(index, item => item with { Status = normalized });
    }

    public ExternalPrintRecord? SetManualStatus(int index, string? status, string? by = "", string? at = "")
    {
        var normalized = (status ?? "").Trim();
        if (!ExternalPrintConstants.ManualStatuses.Contains(normalized)) throw new ArgumentException("不允许订正为: " + status, nameof(status));
        return Mutate(index, item => item with { ManualStatus = normalized, ManualStatusBy = (by ?? "").Trim(), ManualStatusAt = at ?? "" });
    }

    public ExternalPrintRecord? SetManualMeta(int index, string? owner = null, string? orderType = null)
    {
        if (owner is null && orderType is null) return null;
        if (orderType is not null && !ExternalPrintConstants.ManualOrderTypes.Contains(orderType))
        {
            throw new ArgumentException("不允许的类型: " + orderType, nameof(orderType));
        }

        return Mutate(index, item =>
        {
            var updated = item;
            if (owner is not null)
            {
                var trimmed = owner.Trim();
                updated = updated with { ManualOwner = trimmed.Length > 32 ? trimmed[..32] : trimmed };
            }

            if (orderType is not null) updated = updated with { ManualType = orderType };
            return updated;
        });
    }

    public void Clear()
    {
        using var _ = AcquireLock();
        var items = LoadUnlocked(force: true);
        items.Clear();
        _items = items;
        SaveUnlocked(_items);
    }

    private void SaveUnlocked(List<ExternalPrintRecord> items)
    {
        var array = new JsonArray();
        foreach (var item in items) array.Add(ToJson(item));
        var dir = System.IO.Path.GetDirectoryName(_path);
        if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
        var temp = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var options = new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
            File.WriteAllText(temp, array.ToJsonString(options), new UTF8Encoding(false));
            File.Move(temp, _path, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch (IOException) { }
        }
    }

    public void Save()
    {
        using var _ = AcquireLock();
        var items = LoadUnlocked(force: true);
        _items = items;
        SaveUnlocked(items);
    }
}
