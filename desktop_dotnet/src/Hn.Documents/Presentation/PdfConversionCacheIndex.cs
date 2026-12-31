using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Hn.Documents.Presentation;

/// <summary>
/// PDF 转换缓存索引（<c>{cacheDirectory}/index.json</c>）读写：
///   · 以规范化缓存目录路径生成命名互斥体（Local\HnPdfCacheIndex_&lt;hash&gt;）做跨进程锁，
///     再用进程内按路径的 Monitor 串行同进程线程，避免多线程/多进程并发 read-modify-write 丢条目；
///   · 每次写入唯一临时文件 + Flush(true) + File.Move(overwrite) 原子替换，失败清理临时文件且不破坏旧 index；
///   · 读取容忍缺失/损坏/非对象 JSON（按空索引处理）。
/// 顶层结构：key -> metadata 对象（与 Python pdf_cache/index.json 口径兼容）。
/// </summary>
public sealed class PdfConversionCacheIndex
{
    private static readonly ConcurrentDictionary<string, object> ThreadGates = new(StringComparer.Ordinal);
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public PdfConversionCacheIndex(string cacheDirectory)
    {
        if (string.IsNullOrWhiteSpace(cacheDirectory))
        {
            throw new ArgumentException("缓存目录不能为空", nameof(cacheDirectory));
        }

        CacheDirectory = NormalizeDirectory(cacheDirectory);
        IndexPath = Path.Combine(CacheDirectory, "index.json");
    }

    public string CacheDirectory { get; }

    public string IndexPath { get; }

    public static string NormalizeDirectory(string cacheDirectory) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(cacheDirectory));

    /// <summary>同一规范化缓存目录路径 → 同一把跨进程锁名（大小写/尾斜杠/相对路径归一后一致）。</summary>
    internal static string LockNameFor(string cacheDirectory)
    {
        var normalized = NormalizeDirectory(cacheDirectory);
        if (OperatingSystem.IsWindows())
        {
            normalized = normalized.ToLowerInvariant();
        }

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        return "Local\\HnPdfCacheIndex_" + Convert.ToHexString(hash.AsSpan(0, 16)).ToLowerInvariant();
    }

    /// <summary>取得该缓存目录的独占锁（跨线程 + 跨进程；可重入）。</summary>
    public IDisposable AcquireLock() => CacheLock.Acquire(CacheDirectory);

    /// <summary>读取全部条目（返回深拷贝；锁内读取；损坏/缺失 → 空字典）。</summary>
    public IReadOnlyDictionary<string, JsonObject> ReadAll()
    {
        using var cacheLock = AcquireLock();
        return ReadCore();
    }

    /// <summary>读取单个 key 的元数据（深拷贝）；不存在/损坏 → null。</summary>
    public JsonObject? ReadEntry(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return null;
        }

        using var cacheLock = AcquireLock();
        var all = ReadCore();
        return all.TryGetValue(key, out var entry) ? (JsonObject)entry.DeepClone() : null;
    }

    public PptCacheMetadata? TryGetMetadata(string key)
    {
        var node = ReadEntry(key);
        return node is null ? null : PptCacheMetadataJson.FromJson(node);
    }

    /// <summary>在锁内 read-modify-write 一个条码（原子替换 index.json）。</summary>
    public void Upsert(string key, JsonObject metadata)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            throw new ArgumentException("缓存 key 不能为空", nameof(key));
        }

        ArgumentNullException.ThrowIfNull(metadata);
        using var cacheLock = AcquireLock();
        var index = ReadCore();
        index[key] = (JsonObject)metadata.DeepClone();
        WriteCore(index);
    }

    public void Upsert(string key, PptCacheMetadata metadata)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        Upsert(key, PptCacheMetadataJson.ToJson(metadata));
    }

    /// <summary>整体覆盖写 index（原子替换）。</summary>
    public void WriteAll(IReadOnlyDictionary<string, JsonObject> index)
    {
        ArgumentNullException.ThrowIfNull(index);
        using var cacheLock = AcquireLock();
        var copy = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        foreach (var pair in index)
        {
            if (!string.IsNullOrWhiteSpace(pair.Key) && pair.Value is not null)
            {
                copy[pair.Key] = (JsonObject)pair.Value.DeepClone();
            }
        }

        WriteCore(copy);
    }

    private Dictionary<string, JsonObject> ReadCore()
    {
        var result = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        if (!File.Exists(IndexPath))
        {
            return result;
        }

        try
        {
            var text = File.ReadAllText(IndexPath, Encoding.UTF8);
            if (string.IsNullOrWhiteSpace(text))
            {
                return result;
            }

            var node = JsonNode.Parse(text);
            if (node is JsonObject root)
            {
                foreach (var pair in root)
                {
                    if (pair.Value is JsonObject entry)
                    {
                        result[pair.Key] = (JsonObject)entry.DeepClone();
                    }
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or NotSupportedException)
        {
            // 损坏/读失败按空索引处理（下次写入会重建）。
            result.Clear();
        }

        return result;
    }

    private void WriteCore(Dictionary<string, JsonObject> index)
    {
        Directory.CreateDirectory(CacheDirectory);
        var root = new JsonObject();
        foreach (var key in index.Keys.OrderBy(k => k, StringComparer.Ordinal))
        {
            root[key] = index[key].DeepClone();
        }

        var tempPath = Path.Combine(
            CacheDirectory,
            ".index-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                var bytes = Encoding.UTF8.GetBytes(root.ToJsonString(JsonOptions));
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush(flushToDisk: true);
            }

            File.Move(tempPath, IndexPath, overwrite: true);
            tempPath = string.Empty;
        }
        finally
        {
            if (tempPath.Length > 0)
            {
                try
                {
                    if (File.Exists(tempPath))
                    {
                        File.Delete(tempPath);
                    }
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                }
            }
        }
    }

    private sealed class CacheLock : IDisposable
    {
        private readonly object _gate;
        private readonly Mutex _mutex;
        private bool _disposed;

        private CacheLock(object gate, Mutex mutex)
        {
            _gate = gate;
            _mutex = mutex;
        }

        public static CacheLock Acquire(string cacheDirectory)
        {
            var normalized = NormalizeDirectory(cacheDirectory);
            var gateKey = OperatingSystem.IsWindows() ? normalized.ToLowerInvariant() : normalized;
            var gate = ThreadGates.GetOrAdd(gateKey, _ => new object());
            Monitor.Enter(gate);
            Mutex? mutex = null;
            try
            {
                mutex = new Mutex(initiallyOwned: false, LockNameFor(normalized));
                var acquired = false;
                try
                {
                    acquired = mutex.WaitOne(TimeSpan.FromSeconds(60));
                }
                catch (AbandonedMutexException)
                {
                    // 上一个持有者崩溃：所有权已转到本线程，按已获取处理。
                    acquired = true;
                }

                if (!acquired)
                {
                    throw new TimeoutException($"等待 PDF 缓存索引锁超时：{normalized}");
                }

                return new CacheLock(gate, mutex);
            }
            catch
            {
                mutex?.Dispose();
                Monitor.Exit(gate);
                throw;
            }
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            try
            {
                _mutex.ReleaseMutex();
            }
            catch (ApplicationException)
            {
            }
            finally
            {
                _mutex.Dispose();
                Monitor.Exit(_gate);
            }
        }
    }
}

/// <summary>缓存元数据 JSON 序列化/容错反序列化（snake_case 字段）。</summary>
internal static class PptCacheMetadataJson
{
    public static JsonObject ToJson(PptCacheMetadata metadata)
    {
        var optionsNode = TryParseOptions(metadata.OptionsJson);
        var createdLocal = metadata.CreatedUtc.ToLocalTime();
        var engineTag = metadata.Engine switch
        {
            "powerpoint" => "pp",
            "wps" => "wps",
            "libreoffice" => "lo",
            _ => metadata.Engine,
        };
        return new JsonObject
        {
            ["engine"] = metadata.Engine,
            ["engine_tag"] = engineTag,
            ["layout"] = metadata.Layout,
            ["source_md5"] = metadata.SourceMd5,
            ["image_orientation"] = metadata.ImageOrientation,
            ["options_signature"] = metadata.OptionsSignature,
            ["options"] = optionsNode,
            ["options_honored"] = metadata.OptionsHonored,
            ["warning"] = metadata.Warning,
            ["slide_count"] = metadata.SlideCount,
            ["fallback"] = metadata.Fallback,
            ["pdf_sha256"] = metadata.PdfSha256,
            ["pdf_bytes"] = metadata.PdfBytes,
            ["created_utc"] = metadata.CreatedUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
            // 兼容 Python pdf_cache 的保留期清理（retention.sweep_pdf_cache 读 created_at）。
            ["created_at"] = createdLocal.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
        };
    }

    public static PptCacheMetadata FromJson(JsonObject obj)
    {
        return new PptCacheMetadata
        {
            Engine = GetString(obj, "engine"),
            Layout = GetString(obj, "layout", "slides"),
            SourceMd5 = GetString(obj, "source_md5"),
            ImageOrientation = GetString(obj, "image_orientation", "auto"),
            OptionsSignature = GetString(obj, "options_signature"),
            OptionsJson = obj.TryGetPropertyValue("options", out var optionsNode) && optionsNode is not null
                ? optionsNode.ToJsonString()
                : null,
            OptionsHonored = GetBool(obj, "options_honored", true),
            Warning = obj.TryGetPropertyValue("warning", out var warningNode) && warningNode is not null
                ? warningNode.ToString()
                : null,
            SlideCount = GetInt(obj, "slide_count"),
            Fallback = GetBool(obj, "fallback", false),
            PdfSha256 = obj.TryGetPropertyValue("pdf_sha256", out var shaNode) && shaNode is not null
                ? shaNode.ToString()
                : null,
            PdfBytes = GetLong(obj, "pdf_bytes"),
            CreatedUtc = GetDate(obj, "created_utc"),
        };
    }

    private static JsonNode? TryParseOptions(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            return JsonNode.Parse(json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string GetString(JsonObject obj, string name, string fallback = "")
    {
        if (!obj.TryGetPropertyValue(name, out var node) || node is null)
        {
            return fallback;
        }

        try
        {
            return node.GetValue<string>();
        }
        catch (Exception)
        {
            return node.ToString();
        }
    }

    private static bool GetBool(JsonObject obj, string name, bool fallback)
    {
        if (!obj.TryGetPropertyValue(name, out var node) || node is null)
        {
            return fallback;
        }

        try
        {
            return node.GetValue<bool>();
        }
        catch (Exception)
        {
            return bool.TryParse(node.ToString(), out var parsed) ? parsed : fallback;
        }
    }

    private static int GetInt(JsonObject obj, string name)
    {
        if (!obj.TryGetPropertyValue(name, out var node) || node is null)
        {
            return 0;
        }

        try
        {
            return node.GetValue<int>();
        }
        catch (Exception)
        {
            return int.TryParse(node.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : 0;
        }
    }

    private static long GetLong(JsonObject obj, string name)
    {
        if (!obj.TryGetPropertyValue(name, out var node) || node is null)
        {
            return 0;
        }

        try
        {
            return node.GetValue<long>();
        }
        catch (Exception)
        {
            return long.TryParse(node.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : 0;
        }
    }

    private static DateTimeOffset GetDate(JsonObject obj, string name)
    {
        var text = GetString(obj, name);
        return DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed)
            ? parsed
            : DateTimeOffset.UtcNow;
    }
}
