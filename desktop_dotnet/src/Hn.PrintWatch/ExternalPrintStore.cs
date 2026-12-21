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
///   · 类不自行决定默认路径（构造必须显式 path），测试不碰真实 %APPDATA%。
/// </summary>
public sealed class ExternalPrintStore
{
    public const int MaxEntries = 2000;
    private readonly string _path;
    private readonly object _gate = new();
    private List<ExternalPrintRecord>? _items;

    public ExternalPrintStore(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("账本路径不能为空", nameof(path));
        _path = Path.GetFullPath(path);
    }

    public string LedgerPath => _path;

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
        lock (_gate) return LoadUnlocked(force).ToArray();
    }

    public IReadOnlyList<ExternalPrintRecord> Items() => Load();

    public int Count => Load().Count;

    public HashSet<(string Printer, int JobId, long Submitted)> KnownJobKeys()
    {
        lock (_gate) return LoadUnlocked().Select(i => i.Identity).ToHashSet();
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
        lock (_gate)
        {
            var items = LoadUnlocked();
            if (items.Any(x => x.Key == normalized.Key)) return false;
            items.Add(normalized);
            if (items.Count > MaxEntries) items.RemoveRange(0, items.Count - MaxEntries);
            _items = items;
            SaveUnlocked(items);
            return true;
        }
    }

    public bool Update(ExternalPrintRecord item)
    {
        ArgumentNullException.ThrowIfNull(item);
        var normalized = ExternalPrintRules.Normalize(item);
        lock (_gate)
        {
            var items = LoadUnlocked();
            var index = items.FindIndex(x => x.Key == normalized.Key);
            if (index < 0) return false;
            items[index] = normalized;
            SaveUnlocked(items);
            return true;
        }
    }

    private ExternalPrintRecord? Mutate(int index, Func<ExternalPrintRecord, ExternalPrintRecord> change)
    {
        lock (_gate)
        {
            var items = LoadUnlocked();
            if (index < 0 || index >= items.Count) return null;
            var updated = ExternalPrintRules.Normalize(change(items[index]));
            items[index] = updated;
            SaveUnlocked(items);
            return updated;
        }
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
        lock (_gate)
        {
            _items = new List<ExternalPrintRecord>();
            SaveUnlocked(_items);
        }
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
        lock (_gate) SaveUnlocked(LoadUnlocked());
    }
}
