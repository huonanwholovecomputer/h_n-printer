using System.Globalization;
using System.Text.Json.Nodes;
using Hn.Persistence;

namespace Hn.Cloud;

public sealed record PublisherSubmitResult(bool Success, string? Error, long? OrderId = null, string? OrderNumber = null);

/// <summary>
/// 「提交订单」后台流程（对齐 Python publisher_worker.SubmitWorker，无 Qt 线程）：
///   · 先逐文件检查存在性/MD5 → 上传缓存按 (client_id, md5) 命中复用 file_id（不重传）→ 未命中调 PublisherClient.UploadAsync 并写缓存；
///   · 文件行状态 uploaded + file_id/md5/size/page_count；全部完成后 state=ready → 构造 payload（client_request_id 永久幂等键）→ state=submitting；
///   · create_order 重试最多 5 次（延迟默认可注入；业务 4xx 除 429 立即失败，不重复改参数）；超时/5xx 先按 client_request_id 回查，查到接管；
///   · 成功要求 order_id>0，store.MarkSubmitted 落 order_id/order_number/scheduled_ts/server_ts；失败落 state=failed + last_error，不吞。
/// </summary>
public sealed class PublisherSubmitWorker
{
    public const int MaxSubmitAttempts = 5;
    private static readonly TimeSpan[] DefaultRetryDelays =
    {
        TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30),
    };

    private readonly PublisherClient _client;
    private readonly PublisherStore _store;
    private readonly Action<string>? _progress;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;

    public PublisherSubmitWorker(PublisherClient client, PublisherStore store, Action<string>? progress = null, Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _progress = progress;
        _delay = delay ?? ((span, ct) => Task.Delay(span, ct));
    }

    public async Task<PublisherSubmitResult> SubmitAsync(string submissionId, CancellationToken cancellationToken = default)
    {
        try
        {
            var submission = _store.GetSubmission(submissionId);
            if (submission is null) return Fail(submissionId, "本地提交记录不存在");
            var rows = _store.ListFiles(submissionId);
            if (rows.Count == 0) return Fail(submissionId, "没有可提交的文件");
            _store.SetState(submissionId, PublisherStates.Uploading);
            JsonObject opts;
            try { opts = JsonNode.Parse(submission.PayloadJson) as JsonObject ?? new JsonObject(); }
            catch (System.Text.Json.JsonException) { opts = new JsonObject(); }
            var retention = ReadInt(opts["retention_hours"], 0);
            var fileOptions = opts["files"] as JsonArray;
            for (var idx = 0; idx < rows.Count; idx++)
            {
                var row = rows[idx];
                cancellationToken.ThrowIfCancellationRequested();
                var fileOpt = fileOptions is not null && idx < fileOptions.Count ? fileOptions[idx] as JsonObject : null;
                if (!File.Exists(row.Path))
                {
                    _store.SetFileState(submissionId, row.Path, "failed", "文件已不存在，请重新选择");
                    return Fail(submissionId, "文件已不存在：" + Path.GetFileName(row.Path));
                }

                var md5 = string.IsNullOrWhiteSpace(row.Md5) ? PublisherHashes.Md5File(row.Path) : row.Md5;
                var size = row.Size > 0 ? row.Size : new FileInfo(row.Path).Length;
                var cached = _store.CacheGet(_client.ClientId, md5);
                if (cached is not null && !string.IsNullOrWhiteSpace(cached.FileId))
                {
                    _store.SetFileState(submissionId, row.Path, "uploaded", null, cached.FileId, md5, size, null);
                    _progress?.Invoke("复用已上传：" + Path.GetFileName(row.Path));
                    continue;
                }

                _progress?.Invoke("正在上传：" + Path.GetFileName(row.Path));
                var response = await _client.UploadAsync(
                    row.Path,
                    Path.GetFileName(row.Path),
                    retention,
                    submission.TargetClientId,
                    cancellationToken,
                    NormalizeColorMode(Text(fileOpt?["color_mode"])),
                    ReadCollate(fileOpt?["collate"]),
                    NormalizePagesPerSheet(ReadInt(fileOpt?["pages_per_sheet"], 1)),
                    NormalizePptOptionsJson(fileOpt?["ppt_options"])).ConfigureAwait(false);
                var fileId = Text(response["file_id"]);
                if (fileId.Length == 0) throw new PublisherException("服务器没有返回 file_id", "BAD_RESPONSE", 0);
                var pageCount = ReadInt(response["page_count"], row.PageCount);
                if (pageCount <= 0) pageCount = row.PageCount;
                _store.CachePut(_client.ClientId, md5, fileId, size);
                _store.SetFileState(submissionId, row.Path, "uploaded", null, fileId, md5, size, pageCount);
            }

            _store.SetState(submissionId, PublisherStates.Ready);
            var payload = BuildPayload(submission, opts);
            _store.SetState(submissionId, PublisherStates.Submitting);
            _store.BumpAttempts(submissionId);
            JsonObject? created = null;
            PublisherException? lastError = null;
            for (var attempt = 0; attempt < MaxSubmitAttempts; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    created = await _client.CreateOrderAsync(payload, cancellationToken).ConfigureAwait(false);
                    break;
                }
                catch (PublisherException exception)
                {
                    lastError = exception;
                    if (exception.Status is >= 400 and < 500 and not 429) throw;
                    var adopted = await TryAdoptAsync(submission, cancellationToken).ConfigureAwait(false);
                    if (adopted is not null)
                    {
                        created = adopted;
                        break;
                    }

                    if (attempt >= MaxSubmitAttempts - 1) throw;
                    var delay = DefaultRetryDelays[Math.Min(attempt, DefaultRetryDelays.Length - 1)];
                    _progress?.Invoke($"提交未确认（{exception.Message}），{delay.TotalSeconds:0}s 后按原键重试");
                    await _delay(delay, cancellationToken).ConfigureAwait(false);
                }
            }

            if (created is null) throw lastError ?? new PublisherException("提交失败", "SUBMIT_FAILED", 0);
            var orderId = ReadLong(created["order_id"], 0);
            if (orderId <= 0) throw new PublisherException("服务器没有返回 order_id", "BAD_RESPONSE", 0);
            var orderNumber = Text(created["order_number"]);
            _store.MarkSubmitted(submissionId, orderId, orderNumber, ReadLong(created["scheduled_ts"], 0), ReadLong(created["server_ts"], 0));
            _progress?.Invoke($"提交成功：订单 {orderNumber}（#{orderId}）");
            return new PublisherSubmitResult(true, null, orderId, orderNumber);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new PublisherSubmitResult(false, "已取消提交");
        }
        catch (PublisherException exception)
        {
            return Fail(submissionId, exception.Message);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or System.Text.Json.JsonException)
        {
            return Fail(submissionId, "提交失败：" + exception.Message);
        }
    }

    private PublisherSubmitResult Fail(string submissionId, string message)
    {
        try { _store.SetState(submissionId, PublisherStates.Failed, message); } catch (Microsoft.Data.Sqlite.SqliteException) { }
        _progress?.Invoke(message);
        return new PublisherSubmitResult(false, message);
    }

    private async Task<JsonObject?> TryAdoptAsync(PublisherSubmission submission, CancellationToken ct)
    {
        try
        {
            var data = await _client.ListOrdersAsync(clientRequestId: submission.ClientRequestId, ct: ct).ConfigureAwait(false);
            if (data["orders"] is JsonArray orders && orders.Count > 0 && orders[0] is JsonObject first) return (JsonObject)first.DeepClone();
        }
        catch (PublisherException)
        {
        }

        return null;
    }

    private JsonObject BuildPayload(PublisherSubmission submission, JsonObject opts)
    {
        var rows = _store.ListFiles(submission.Id);
        var filesOpts = opts["files"] as JsonArray;
        var files = new JsonArray();
        for (var idx = 0; idx < rows.Count; idx++)
        {
            var row = rows[idx];
            var fileOpt = idx < (filesOpts?.Count ?? 0) ? filesOpts![idx] as JsonObject : null;
            var name = Text(fileOpt?["file"]);
            if (name.Length == 0) name = Path.GetFileName(row.Path);
            files.Add(new JsonObject
            {
                ["file_id"] = row.FileId,
                ["file"] = name,
                ["copies"] = Math.Max(1, ReadInt(fileOpt?["copies"], 1)),
                ["page_range"] = Text(fileOpt?["page_range"]),
                ["duplex"] = Text(fileOpt?["duplex"]) is { Length: > 0 } duplex ? duplex : "on",
                ["simplex_pages"] = Text(fileOpt?["simplex_pages"]),
                ["blank_tail_exclude"] = ReadBool(fileOpt?["blank_tail_exclude"]) ? 1 : 0,
                ["image_orientation"] = Text(fileOpt?["image_orientation"]) is { Length: > 0 } orientation ? orientation : "auto",
                ["sort_index"] = ReadInt(fileOpt?["sort_index"], idx),
                ["bundle_id"] = Text(fileOpt?["bundle_id"]),
                ["bundle_label"] = Text(fileOpt?["bundle_label"]),
                ["color_mode"] = NormalizeColorMode(Text(fileOpt?["color_mode"])),
                ["collate"] = ReadCollate(fileOpt?["collate"]),
                ["pages_per_sheet"] = NormalizePagesPerSheet(ReadInt(fileOpt?["pages_per_sheet"], 1)),
                ["ppt_options"] = NormalizePptOptionsObject(fileOpt?["ppt_options"]),
            });
        }

        var payload = new JsonObject
        {
            ["client_request_id"] = submission.ClientRequestId,
            ["target_client_id"] = submission.TargetClientId,
            ["schedule_mode"] = submission.Mode,
            ["scheduled_at"] = submission.ScheduledAt,
            ["countdown_seconds"] = submission.CountdownSeconds,
            ["auto_print"] = submission.AutoPrint ? 1 : 0,
            ["duplex"] = files.Count > 0 && files[0] is JsonObject first ? Text(first["duplex"]) : "on",
            ["files"] = files,
            ["remark"] = Text(opts["remark"]),
            ["retention_mode"] = Text(opts["retention_mode"]) is { Length: > 0 } retentionMode ? retentionMode : "server",
        };
        if (opts.ContainsKey("is_admin_print") && opts["is_admin_print"] is not null)
        {
            payload["is_admin_print"] = ReadBool(opts["is_admin_print"]) ? 1 : 0;
        }
        if (ReadBool(opts["delivery_enabled"]))
        {
            payload["delivery_enabled"] = 1;
            payload["delivery_location"] = Text(opts["delivery_location"]);
            payload["delivery_percentage"] = ReadDouble(opts["delivery_percentage"], 0.0);
        }
        var urgency = Text(opts["urgency"]);
        if (urgency.Length > 0)
        {
            payload["urgency"] = urgency;
            payload["urgency_price"] = ReadDouble(opts["urgency_price"], 0.0);
        }
        if (ReadBool(opts["cover_page"]))
        {
            payload["cover_page"] = 1;
            payload["cover_page_price"] = ReadDouble(opts["cover_page_price"], 0.10);
        }
        var pickupAddress = Text(opts["pickup_address"]);
        if (pickupAddress.Length > 0)
        {
            payload["pickup_address"] = pickupAddress;
        }

        return payload;
    }

    public static string Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : "";

    private static JsonObject NormalizePptOptionsObject(JsonNode? node)
    {
        return node switch
        {
            JsonObject obj => PptTaskOptions.NormalizeOverrideJson(obj),
            JsonValue value when value.TryGetValue<string>(out var text) => PptTaskOptions.NormalizeOverrideJson(text),
            _ => new JsonObject(),
        };
    }

    private static string NormalizePptOptionsJson(JsonNode? node)
    {
        var normalized = NormalizePptOptionsObject(node);
        return normalized.Count == 0 ? "{}" : normalized.ToJsonString();
    }

    public static int ReadInt(JsonNode? node, int fallback)
    {
        if (node is JsonValue value)
        {
            if (value.TryGetValue<int>(out var i)) return i;
            if (value.TryGetValue<long>(out var l) && l is >= int.MinValue and <= int.MaxValue) return (int)l;
            if (value.TryGetValue<double>(out var d) && double.IsFinite(d)) return (int)d;
            if (value.TryGetValue<string>(out var s) && int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)) return parsed;
        }

        return fallback;
    }

    public static long ReadLong(JsonNode? node, long fallback)
    {
        if (node is JsonValue value)
        {
            if (value.TryGetValue<long>(out var l)) return l;
            if (value.TryGetValue<int>(out var i)) return i;
            if (value.TryGetValue<double>(out var d) && double.IsFinite(d)) return (long)d;
            if (value.TryGetValue<string>(out var s) && long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)) return parsed;
        }

        return fallback;
    }

    public static double ReadDouble(JsonNode? node, double fallback)
    {
        if (node is JsonValue value)
        {
            if (value.TryGetValue<double>(out var d) && double.IsFinite(d)) return d;
            if (value.TryGetValue<decimal>(out var m)) return (double)m;
            if (value.TryGetValue<long>(out var l)) return l;
            if (value.TryGetValue<int>(out var i)) return i;
            if (value.TryGetValue<string>(out var s) && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) && double.IsFinite(parsed)) return parsed;
        }

        return fallback;
    }

    public static bool ReadBool(JsonNode? node)
    {
        if (node is JsonValue value)
        {
            if (value.TryGetValue<bool>(out var b)) return b;
            if (value.TryGetValue<int>(out var i)) return i != 0;
            if (value.TryGetValue<long>(out var l)) return l != 0;
            if (value.TryGetValue<string>(out var s)) return s.Trim().ToLowerInvariant() is "1" or "true" or "yes" or "on";
        }

        return false;
    }

    /// <summary>多份对照：缺省（旧载荷）保持 true；bool / 0-1 / 常见字符串均容错。</summary>
    public static bool ReadCollate(JsonNode? node)
    {
        if (node is JsonValue value)
        {
            if (value.TryGetValue<bool>(out var b)) return b;
            if (value.TryGetValue<int>(out var i)) return i != 0;
            if (value.TryGetValue<long>(out var l)) return l != 0;
            if (value.TryGetValue<string>(out var s))
            {
                var text = s.Trim().ToLowerInvariant();
                if (text is "0" or "false" or "no" or "off") return false;
                if (text is "1" or "true" or "yes" or "on") return true;
            }
        }

        return true;
    }

    /// <summary>颜色模式 wire 归一（与 Python COLOR_MODES 同口径）。</summary>
    public static string NormalizeColorMode(string? value)
    {
        var raw = (value ?? "").Trim().ToLowerInvariant();
        return raw is "grayscale" or "bw" or "color" ? raw : "grayscale";
    }

    /// <summary>每版页数 wire 归一（与 Python NUP_CHOICES 同口径）。</summary>
    public static int NormalizePagesPerSheet(int value) => value is 1 or 2 or 4 or 6 or 8 or 16 ? value : 1;
}

public sealed record PublisherPollResult(bool Success, string? Error, IReadOnlyList<JsonObject> Orders);

/// <summary>轮询「我提交的云端订单」（对齐 publisher_worker.PollWorker 的单轮）：直接拉本机提交的全部云端订单并同步更新本地 outbox 状态；由调用方按节奏调度（2s/12s/60s）。</summary>
public sealed class PublisherPollService
{
    public static readonly HashSet<string> ActiveStatuses = new(StringComparer.OrdinalIgnoreCase)
    {
        "scheduled", "downloading", "waiting", "queued", "accepted", "printing",
    };

    private readonly PublisherClient _client;
    private readonly PublisherStore _store;

    public PublisherPollService(PublisherClient client, PublisherStore store)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _store = store ?? throw new ArgumentNullException(nameof(store));
    }

    public static bool HasActiveOrders(IEnumerable<JsonObject> orders) =>
        orders.Any(order => ActiveStatuses.Contains(PublisherSubmitWorker.Text(order["status"])));

    public async Task<PublisherPollResult> PollOnceAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var data = await _client.ListOrdersAsync(ct: cancellationToken).ConfigureAwait(false);
            var orders = new List<JsonObject>();
            if (data["orders"] is JsonArray array)
            {
                foreach (var item in array)
                {
                    if (item is not JsonObject order) continue;
                    orders.Add((JsonObject)order.DeepClone());
                    var orderId = PublisherSubmitWorker.ReadLong(order["order_id"], 0);
                    if (orderId <= 0) orderId = PublisherSubmitWorker.ReadLong(order["id"], 0);
                    if (orderId <= 0) continue;
                    var status = PublisherSubmitWorker.Text(order["status"]);
                    long? scheduled = order["scheduled_ts"] is { } scheduledNode && !(scheduledNode is JsonValue sv && sv.TryGetValue<string>(out var s) && s.Length == 0)
                        ? PublisherSubmitWorker.ReadLong(scheduledNode, 0)
                        : null;
                    try { _store.UpdateStatus(orderId, status, scheduled); } catch (Microsoft.Data.Sqlite.SqliteException) { }
                }
            }

            return new PublisherPollResult(true, null, orders);
        }
        catch (PublisherException exception)
        {
            return new PublisherPollResult(false, exception.Message, Array.Empty<JsonObject>());
        }
    }
}

public sealed record PublisherDeviceLoadResult(
    bool Success,
    string? Error,
    JsonObject? Server,
    IReadOnlyList<JsonObject> Devices,
    JsonObject? Me,
    JsonObject? Pricing = null);

public static class PublisherDeviceLoader
{
    public static async Task<PublisherDeviceLoadResult> LoadAsync(PublisherClient client, CancellationToken ct = default)
    {
        JsonObject server;
        try { server = await client.GetTimeAsync(ct).ConfigureAwait(false); }
        catch (PublisherException exception) { return new PublisherDeviceLoadResult(false, exception.Message, null, Array.Empty<JsonObject>(), null, null); }
        IReadOnlyList<JsonObject> devices = Array.Empty<JsonObject>();
        string? error = null;
        try
        {
            var claiming = await client.ClaimingDevicesAsync(ct).ConfigureAwait(false);
            devices = (claiming["devices"] as JsonArray)?.OfType<JsonObject>().Select(item => (JsonObject)item.DeepClone()).ToList() ?? new List<JsonObject>();
        }
        catch (PublisherException exception)
        {
            error = exception.Message;
        }

        JsonObject? me = null;
        try
        {
            var mine = await client.DevicesAsync(ct).ConfigureAwait(false);
            me = (mine["devices"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault(item => PublisherSubmitWorker.Text(item["client_id"]) == client.ClientId);
            if (me is not null) me = (JsonObject)me.DeepClone();
        }
        catch (PublisherException)
        {
        }

        JsonObject? pricing = null;
        try
        {
            var pr = await client.PricingAsync(ct).ConfigureAwait(false);
            if (pr["pricing"] is JsonObject nested)
            {
                pricing = (JsonObject)nested.DeepClone();
            }
            else if (pr.ContainsKey("simplex_price"))
            {
                pricing = (JsonObject)pr.DeepClone();
            }
        }
        catch (PublisherException)
        {
        }

        return new PublisherDeviceLoadResult(error is null, error, server, devices, me, pricing);
    }
}
