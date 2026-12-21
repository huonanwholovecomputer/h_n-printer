using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Hn.Cloud;

public sealed record CloudFontWantInput(string? Raw, string? Key = null, string? File = null);

public sealed record CloudFontWantQueueItem(
    string Raw,
    string Key,
    string File,
    string FirstSeen,
    string LastSeen,
    int Attempts,
    string Token);

public sealed record CloudFontWantFlushResult(
    bool Ok,
    int Sent,
    int Remaining,
    string? Message = null,
    JsonObject? Status = null,
    JsonArray? Newly = null);

/// <summary>
/// 云字体缺字需求离线队列（对齐 Python font_cloud.enqueue_wants/flush_wants 的持久化语义）：
///   · 文件格式 `{"items":{key:{raw,file,first_seen,last_seen,attempts,token}},"updated_at":"yyyy-MM-dd HH:mm:ss"}`；
///   · 同名 key 合并只保留最后一次 raw/file，首见时间保留，attempts 累计，token 每次入队重生成；
///   · Enqueue 过滤空 raw/key、CSS 变量 `var(--…)`、Word 云字体 aptos、坏复合名（含 `;`/`；`）；
///   · FlushAsync 每次取队列前 ≤200 条经 CloudFontClient.ReportWantsAsync 上报；
///     成功仅删除「token 与提交快照相同」的条目（上报期间被重新入队的保留），失败不清队列只给对应条目 attempts+1；
///     CloudFontClient 已负责 401/403 自愈与网络错误转 Failure（不抛）；
///   · 文件读写全部容错：缺失/损坏视为空队列；临时文件+原子替换。
/// </summary>
public sealed class CloudFontWantQueue
{
    public const int MaxBatchItems = 200;
    private readonly string _queuePath;
    private readonly Func<DateTimeOffset> _clock;
    private readonly Func<string> _tokenFactory;
    private readonly object _gate = new();
    private List<CloudFontWantQueueItem>? _items;

    public CloudFontWantQueue(string queuePath, Func<DateTimeOffset>? clock = null, Func<string>? tokenFactory = null)
    {
        if (string.IsNullOrWhiteSpace(queuePath)) throw new ArgumentException("queuePath 不能为空", nameof(queuePath));
        _queuePath = Path.GetFullPath(queuePath);
        _clock = clock ?? (() => DateTimeOffset.Now);
        _tokenFactory = tokenFactory ?? (() => Guid.NewGuid().ToString("N"));
    }

    private static string TimeText(DateTimeOffset now) => now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    private List<CloudFontWantQueueItem> LoadUnlocked()
    {
        if (_items is not null) return _items;
        var loaded = new List<CloudFontWantQueueItem>();
        try
        {
            if (File.Exists(_queuePath)
                && JsonNode.Parse(File.ReadAllText(_queuePath, Encoding.UTF8)) is JsonObject root
                && root["items"] is JsonObject items)
            {
                foreach (var pair in items)
                {
                    if (pair.Value is not JsonObject item) continue;
                    var key = item["key"]?.GetValue<string>() ?? pair.Key;
                    var raw = item["raw"]?.GetValue<string>() ?? key;
                    if (string.IsNullOrWhiteSpace(key)) continue;
                    var attempts = 0;
                    if (item["attempts"] is JsonValue av)
                    {
                        if (av.TryGetValue<int>(out var ai)) attempts = ai;
                        else if (av.TryGetValue<long>(out var al) && al is >= int.MinValue and <= int.MaxValue) attempts = (int)al;
                    }

                    loaded.Add(new CloudFontWantQueueItem(
                        raw,
                        key,
                        item["file"]?.GetValue<string>() ?? "",
                        item["first_seen"]?.GetValue<string>() ?? "",
                        item["last_seen"]?.GetValue<string>() ?? "",
                        attempts,
                        item["token"]?.GetValue<string>() ?? ""));
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or FormatException or ArgumentException)
        {
            loaded.Clear();
        }

        _items = loaded;
        return _items;
    }

    private bool SaveUnlocked(List<CloudFontWantQueueItem> items)
    {
        var tmp = _queuePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var dir = Path.GetDirectoryName(_queuePath);
            if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
            var map = new JsonObject();
            foreach (var item in items)
            {
                map[item.Key] = new JsonObject
                {
                    ["raw"] = item.Raw,
                    ["key"] = item.Key,
                    ["file"] = item.File,
                    ["first_seen"] = item.FirstSeen,
                    ["last_seen"] = item.LastSeen,
                    ["attempts"] = item.Attempts,
                    ["token"] = item.Token,
                };
            }

            var root = new JsonObject { ["items"] = map, ["updated_at"] = TimeText(_clock()) };
            File.WriteAllText(tmp, root.ToJsonString(), new UTF8Encoding(false));
            File.Move(tmp, _queuePath, overwrite: true);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or PathTooLongException)
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch (IOException) { }
            return false;
        }
    }

    private static bool IsReportable(string raw, string key)
    {
        if (raw.Length == 0 || key.Length == 0) return false;
        if (raw.StartsWith("var(", StringComparison.OrdinalIgnoreCase)) return false;
        if (raw.Contains(';') || raw.Contains('；')) return false;
        if (string.Equals(key, "aptos", StringComparison.Ordinal) || key.StartsWith("aptos", StringComparison.Ordinal)) return false;
        return true;
    }

    /// <summary>入队/合并需求；返回队列当前条数。</summary>
    public int Enqueue(IEnumerable<CloudFontWantInput>? inputs, string? file = "")
    {
        if (inputs is null) return QueueSize();
        var now = TimeText(_clock());
        lock (_gate)
        {
            var items = LoadUnlocked();
            var changed = false;
            foreach (var input in inputs)
            {
                var raw = (input.Raw ?? "").Trim();
                var key = (input.Key ?? "").Trim();
                if (key.Length == 0) key = FontName.Key(raw);
                if (!IsReportable(raw, key)) continue;
                changed = true;
                var index = items.FindIndex(i => string.Equals(i.Key, key, StringComparison.Ordinal));
                var old = index >= 0 ? items[index] : null;
                var explicitFile = input.File;
                var mergedFile = !string.IsNullOrEmpty(explicitFile) ? explicitFile : (!string.IsNullOrEmpty(old?.File) ? old!.File : file ?? "");
                var merged = new CloudFontWantQueueItem(
                    raw,
                    key,
                    mergedFile,
                    string.IsNullOrEmpty(old?.FirstSeen) ? now : old!.FirstSeen,
                    now,
                    old?.Attempts ?? 0,
                    _tokenFactory());
                if (index >= 0) items[index] = merged;
                else items.Add(merged);
            }

            if (changed) SaveUnlocked(items);
            return items.Count;
        }
    }

    public int QueueSize()
    {
        lock (_gate) return LoadUnlocked().Count;
    }

    public IReadOnlyList<CloudFontWantQueueItem> Snapshot()
    {
        lock (_gate) return LoadUnlocked().ToArray();
    }

    /// <summary>取前 ≤200 条上报；成功按 token 快照删除，失败对应条目 attempts+1 且队列不变。</summary>
    public async Task<CloudFontWantFlushResult> FlushAsync(CloudFontClient client, int maxItems = MaxBatchItems, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        var limit = Math.Clamp(maxItems, 1, MaxBatchItems);
        List<CloudFontWantQueueItem> batch;
        lock (_gate)
        {
            var items = LoadUnlocked();
            batch = items.Take(limit).ToList();
        }

        if (batch.Count == 0) return new CloudFontWantFlushResult(true, 0, 0, null, new JsonObject(), new JsonArray());

        var reported = await client.ReportWantsAsync(
            batch.Select(i => new CloudFontWant(i.Raw, i.Key, i.File, "missing")).ToList(),
            cancellationToken).ConfigureAwait(false);
        lock (_gate)
        {
            var items = LoadUnlocked();
            if (!reported.Success)
            {
                var submitted = new HashSet<string>(batch.Select(i => i.Key), StringComparer.Ordinal);
                for (var i = 0; i < items.Count; i++)
                {
                    if (submitted.Contains(items[i].Key))
                    {
                        items[i] = items[i] with { Attempts = items[i].Attempts + 1 };
                    }
                }

                SaveUnlocked(items);
                return new CloudFontWantFlushResult(false, 0, items.Count, reported.Message, null, null);
            }

            var snapshotTokens = batch.ToDictionary(i => i.Key, i => i.Token, StringComparer.Ordinal);
            items.RemoveAll(item => snapshotTokens.TryGetValue(item.Key, out var token)
                                   && string.Equals(item.Token, token, StringComparison.Ordinal));
            SaveUnlocked(items);
            return new CloudFontWantFlushResult(true, batch.Count, items.Count, null, reported.Status, reported.Newly);
        }
    }
}
