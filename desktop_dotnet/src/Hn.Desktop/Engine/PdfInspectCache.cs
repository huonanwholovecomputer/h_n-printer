using System.Globalization;
using System.IO;
using Hn.Engine.Client;

namespace Hn.Desktop.Engine;

/// <summary>
/// <c>pdf.inspect</c> 的按路径缓存（LRU，上限 512 条）。
///
/// 键 = 完整路径 + 文件长度 + 最后写入时间（UTC ticks）：文件被替换/追加/重新生成后键就变了，
/// 因此**不需要失效逻辑**，也不会把旧页数喂给新内容。只缓存**成功**结果（<c>error == null</c> 且
/// <c>pages != null</c>）—— 失败（不存在/损坏/加密/超时）每次重试，避免把「文件刚出现」这种
/// 瞬时状态钉死成永久错误。
///
/// 为什么在 Gateway 层而不是引擎层：缓存的是**这次界面会话**的读取结果，不是引擎语义；
/// 引擎保持无状态（契约 v1 不变），缓存命中与否也不影响 op 的返回形状。
/// </summary>
internal sealed class PdfInspectCache
{
    /// <summary>条目上限（一条 ≈ 路径 + 页数 + 横向页号，量级几百字节）。</summary>
    public const int MaxEntries = 512;

    private readonly object _lock = new();
    private readonly Dictionary<string, LinkedListNode<Entry>> _index =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<Entry> _order = new();

    private int _hits;
    private int _misses;

    /// <summary>累计命中次数。</summary>
    public int Hits
    {
        get
        {
            lock (_lock)
            {
                return _hits;
            }
        }
    }

    /// <summary>累计未命中次数。</summary>
    public int Misses
    {
        get
        {
            lock (_lock)
            {
                return _misses;
            }
        }
    }

    /// <summary>当前缓存条目数（验收/日志用）。</summary>
    public int Count
    {
        get
        {
            lock (_lock)
            {
                return _index.Count;
            }
        }
    }

    /// <summary>按路径 + 文件快照查缓存；返回**副本**，调用方改结果不会污染缓存。</summary>
    public bool TryGet(string path, out PdfInspectItem item)
    {
        var key = SnapshotKey(path);

        lock (_lock)
        {
            if (key is not null && _index.TryGetValue(key, out var node) && node is not null)
            {
                _order.Remove(node);
                _order.AddFirst(node);
                _hits++;
                item = node.Value.Item.Clone();
                return true;
            }

            _misses++;
        }

        item = null!;
        return false;
    }

    /// <summary>写入一条成功结果；失败结果与「文件已不在」一律不缓存。</summary>
    public void Put(string path, PdfInspectItem item)
    {
        if (item is null || item.Error is not null || item.Pages is null)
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
                existing.Value = new Entry(item.Clone(), path, key);
                _order.Remove(existing);
                _order.AddFirst(existing);
                return;
            }

            // 同一路径的旧快照（旧 mtime/size）先清掉：避免同一文件留下多条历史条目。
            var staleKeys = _index
                .Where(pair => pair.Value.Value.SourcePath.Equals(path, StringComparison.OrdinalIgnoreCase))
                .Select(pair => pair.Key)
                .ToList();
            foreach (var staleKey in staleKeys)
            {
                if (_index.Remove(staleKey, out var staleNode))
                {
                    _order.Remove(staleNode);
                }
            }

            var node = _order.AddFirst(new Entry(item.Clone(), path, key));
            _index[key] = node;

            while (_index.Count > MaxEntries && _order.Last is { } last)
            {
                _order.RemoveLast();
                _index.Remove(last.Value.SnapshotKey);
            }
        }
    }

    /// <summary>清空（设置变更/诊断用）。</summary>
    public void Clear()
    {
        lock (_lock)
        {
            _index.Clear();
            _order.Clear();
        }
    }

    /// <summary>键：路径 + 长度 + mtime。文件不在/无法 stat ⇒ null（不缓存）。</summary>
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

    private sealed class Entry
    {
        public Entry(PdfInspectItem item, string sourcePath, string snapshotKey)
        {
            Item = item;
            SourcePath = sourcePath;
            SnapshotKey = snapshotKey;
        }

        public PdfInspectItem Item { get; set; }

        public string SourcePath { get; }

        public string SnapshotKey { get; }
    }
}

/// <summary>结果副本：缓存永不把同一个实例交给两个调用方。</summary>
internal static class PdfInspectItemClone
{
    public static PdfInspectItem Clone(this PdfInspectItem item) => new()
    {
        Path = item.Path,
        Pages = item.Pages,
        LandscapePages = item.LandscapePages is null ? new List<int>() : new List<int>(item.LandscapePages),
        Encrypted = item.Encrypted,
        ElapsedMs = item.ElapsedMs,
        Error = item.Error is null
            ? null
            : new PdfInspectItemError { Code = item.Error.Code, Message = item.Error.Message },
    };
}
