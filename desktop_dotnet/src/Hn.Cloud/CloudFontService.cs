using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Hn.Cloud;

public sealed record CloudFontLookupResult(
    bool Success,
    string Source,
    IReadOnlyList<CloudFontMatch> Matches,
    int Queued,
    CloudFontWantFlushResult? Flush,
    string? Message);

/// <summary>
/// W4a 云字体库查询/上报编排（对齐 Python font_cloud 的 catalog→match_names→report_wants/flush 与新字体提示）：
///   · LookupAsync(names, force, reportMissing, flush, maxAge)：拉 catalog（含缓存/离线 stale 语义）→ CloudFontMatcher 匹配
///     → 只把 missing 状态的名字入 CloudFontWantQueue（去重/离线安全）→ 可选立即 flush 队列（≤200 批）；
///   · NewFontsNoticeAsync：取 catalog（不强制）后 ComputeNewFontsNotice；
///   · ComputeNewFontsNotice(catalog)：读本机 `font_state.json`（seen_font_ids）——首次运行不提示只记已见；
///     之后只报新出现的 id（有 family/full_name 样例）：1 个「☁ 云端新增字体「X」，可在云端字体库一键安装」，
///     多个「☁ 云端新增「X」等 N 个字体，可在云端字体库一键安装」；写回 seen 集合（原子替换、容错）。
/// </summary>
public sealed class CloudFontService
{
    private readonly CloudFontClient _client;
    private readonly CloudFontWantQueue _queue;
    private readonly string _statePath;
    private readonly Func<DateTimeOffset> _clock;
    private readonly object _stateGate = new();

    public CloudFontService(CloudFontClient client, CloudFontWantQueue queue, string statePath, Func<DateTimeOffset>? clock = null)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _queue = queue ?? throw new ArgumentNullException(nameof(queue));
        if (string.IsNullOrWhiteSpace(statePath)) throw new ArgumentException("statePath 不能为空", nameof(statePath));
        _statePath = Path.GetFullPath(statePath);
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    public async Task<CloudFontLookupResult> LookupAsync(
        IReadOnlyList<string?>? names,
        bool force = false,
        bool reportMissing = true,
        bool flush = true,
        int? maxAgeSeconds = null,
        CancellationToken cancellationToken = default)
    {
        var catalog = await _client.CatalogAsync(force, maxAgeSeconds, cancellationToken).ConfigureAwait(false);
        if (!catalog.Success)
        {
            return new CloudFontLookupResult(false, catalog.Source, Array.Empty<CloudFontMatch>(), 0, null, catalog.Message);
        }

        var catalogJson = new JsonObject
        {
            ["etag"] = catalog.Etag,
            ["generated_at"] = catalog.GeneratedAt,
            ["fonts"] = catalog.Fonts.DeepClone(),
            ["wants"] = catalog.Wants.DeepClone(),
            ["counts"] = catalog.Counts.DeepClone(),
        };
        var matches = CloudFontMatcher.Match(names, catalogJson);
        var queued = 0;
        if (reportMissing)
        {
            var missing = matches.Where(m => m.Status == CloudFontMatcher.Missing)
                .Select(m => new CloudFontWantInput(m.Raw, m.Key, "")).ToList();
            if (missing.Count > 0) queued = _queue.Enqueue(missing, "");
        }

        CloudFontWantFlushResult? flushResult = null;
        if (reportMissing && flush && _queue.QueueSize() > 0)
        {
            flushResult = await _queue.FlushAsync(_client, cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        return new CloudFontLookupResult(true, catalog.Source, matches, queued,
            flushResult, flushResult is { Ok: false } ? flushResult.Message : null);
    }

    public async Task<string> NewFontsNoticeAsync(bool force = false, CancellationToken cancellationToken = default)
    {
        var catalog = await _client.CatalogAsync(force, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!catalog.Success) return "";
        var json = new JsonObject
        {
            ["etag"] = catalog.Etag,
            ["generated_at"] = catalog.GeneratedAt,
            ["fonts"] = catalog.Fonts.DeepClone(),
            ["wants"] = catalog.Wants.DeepClone(),
            ["counts"] = catalog.Counts.DeepClone(),
        };
        return ComputeNewFontsNotice(json);
    }

    private HashSet<string> LoadSeenUnlocked()
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            if (!File.Exists(_statePath)) return seen;
            if (JsonNode.Parse(File.ReadAllText(_statePath, Encoding.UTF8)) is not JsonObject root) return seen;
            if (root["seen_font_ids"] is not JsonArray array) return seen;
            foreach (var node in array)
            {
                if (node is JsonValue value && value.TryGetValue<string>(out var id) && id.Length > 0) seen.Add(id);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or ArgumentException)
        {
            seen.Clear();
        }

        return seen;
    }

    private void SaveSeenUnlocked(HashSet<string> seen)
    {
        var tmp = _statePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var dir = Path.GetDirectoryName(_statePath);
            if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
            var ids = new JsonArray();
            foreach (var id in seen.OrderBy(x => x, StringComparer.Ordinal)) ids.Add(id);
            var root = new JsonObject
            {
                ["seen_font_ids"] = ids,
                ["updated_at"] = _clock().ToUnixTimeSeconds(),
            };
            File.WriteAllText(tmp, root.ToJsonString(), new UTF8Encoding(false));
            File.Move(tmp, _statePath, overwrite: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or PathTooLongException)
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch (IOException) { }
        }
    }

    private static string? TextOf(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    /// <summary>读缓存/给定清单计算“新增字体”提示文本；首次运行不提示只记录 seen id。</summary>
    public string ComputeNewFontsNotice(JsonObject? catalog)
    {
        var fonts = new List<(string Id, JsonObject Font)>();
        if (catalog?["fonts"] is JsonArray array)
        {
            foreach (var node in array)
            {
                if (node is not JsonObject font) continue;
                var id = TextOf(font["id"]) ?? "";
                if (id.Length > 0) fonts.Add((id, font));
            }
        }

        lock (_stateGate)
        {
            var seen = LoadSeenUnlocked();
            var firstRun = seen.Count == 0;
            var fresh = new List<(string Id, JsonObject Font)>();
            foreach (var entry in fonts)
            {
                if (!seen.Contains(entry.Id)) fresh.Add(entry);
            }

            foreach (var entry in fonts) seen.Add(entry.Id);
            SaveSeenUnlocked(seen);
            if (firstRun || fresh.Count == 0 || fonts.Count == 0) return "";
            var sample = (TextOf(fresh[0].Font["family"]) ?? TextOf(fresh[0].Font["full_name"]) ?? "").Trim();
            if (sample.Length == 0) return "";
            return fresh.Count == 1
                ? $"☁ 云端新增字体「{sample}」，可在云端字体库一键安装"
                : $"☁ 云端新增「{sample}」等 {fresh.Count.ToString(CultureInfo.InvariantCulture)} 个字体，可在云端字体库一键安装";
        }
    }
}
