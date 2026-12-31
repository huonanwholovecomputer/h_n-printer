using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Hn.Station;

/// <summary>
/// 云端协议/业务错误（与 Python <c>cloud_link.CloudError</c> 对齐）。
/// <see cref="Status"/> 为 HTTP 状态码（网络失败等场景为 null）；
/// <see cref="Retryable"/> 表示是否值得重试（429/5xx/网络失败为 true）。
/// </summary>
public class CloudException : Exception
{
    public CloudException(
        string message,
        int? status = null,
        string code = "",
        bool retryable = true,
        Exception? innerException = null)
        : base(message, innerException)
    {
        Status = status;
        Code = code ?? "";
        Retryable = retryable;
    }

    public int? Status { get; }

    public string Code { get; }

    public bool Retryable { get; }
}

/// <summary>
/// 站点云端链路（HTTP 拉单 + 指令轮询/回执 + 文件下载 + 事件回报 + outbox），
/// 与 Python <c>local_print_tool/station/cloud_link.py</c> 的 CloudLink 对齐。
/// <para>
/// 传输层可注入（测试用 fake）；未注入时自建两条 <see cref="HttpCloudTransport"/>：
/// 控制通道 timeout=HttpTimeoutSeconds，下载通道 timeout=max(HttpTimeoutSeconds, 120)，
/// 且仅关闭自有传输层。注入的传输层两条链共用同一对象且不由本类关闭。
/// </para>
/// </summary>
public sealed class CloudLink : IStationCloud
{
    public const long DefaultMaxDownloadBytes = 100L * 1024 * 1024;

    private const string UserAgentPrefix = "hn-station/0.2.0-t4";
    private const string DownloadRejectedMessage = "下载地址不是配置的云端主机，拒绝下载";

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private static readonly JsonSerializerOptions WireJsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = false,
    };

    private static readonly JsonDocumentOptions DocumentOptions = new()
    {
        AllowTrailingCommas = false,
        CommentHandling = JsonCommentHandling.Disallow,
        MaxDepth = 256,
    };

    private readonly ICloudTransport _transport;
    private readonly ICloudTransport _downloadTransport;
    private readonly bool _ownsTransport;
    private readonly TimeProvider _clock;
    private int _closed;

    public CloudLink(
        StationConfig config,
        StationLedger ledger,
        ICloudTransport? transport = null,
        TimeProvider? clock = null)
    {
        Config = config ?? throw new ArgumentNullException(nameof(config));
        Ledger = ledger ?? throw new ArgumentNullException(nameof(ledger));
        _clock = clock ?? TimeProvider.System;
        if (transport is null)
        {
            _transport = new HttpCloudTransport(config.HttpTimeoutSeconds);
            _downloadTransport = new HttpCloudTransport(Math.Max(config.HttpTimeoutSeconds, 120.0));
            _ownsTransport = true;
        }
        else
        {
            _transport = transport;
            _downloadTransport = transport;
            _ownsTransport = false;
        }
    }

    public StationConfig Config { get; }

    public StationLedger Ledger { get; }

    /// <summary>config.ApiUrl 去掉末尾 "/"（与 Python base_url 一致）。</summary>
    public string BaseUrl => (Config.ApiUrl ?? "").TrimEnd('/');

    // ------------------------------------------------------------------ 生命周期

    /// <summary>幂等关闭；仅关闭自有传输层，吞掉关闭异常；注入的传输层不关闭。</summary>
    public void Close()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0)
        {
            return;
        }
        if (!_ownsTransport)
        {
            return;
        }
        try
        {
            _transport.Dispose();
        }
        catch
        {
            // 关闭异常不影响调用方
        }
        if (!ReferenceEquals(_downloadTransport, _transport))
        {
            try
            {
                _downloadTransport.Dispose();
            }
            catch
            {
                // 关闭异常不影响调用方
            }
        }
    }

    public void Dispose() => Close();

    // ------------------------------------------------------------------ 基础工具

    private double NowEpochSeconds() => (_clock.GetUtcNow() - DateTimeOffset.UnixEpoch).TotalSeconds;

    private string Url(string path) => BaseUrl + path;

    private string UserAgent => $"{UserAgentPrefix} ({(Config.DryRun ? "dry-run" : "single-sided")})";

    private Dictionary<string, string> BuildHeaders(bool jsonBody)
    {
        var headers = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Accept"] = "application/json",
            ["X-Station-API"] = "1",
            ["X-Printer-Token"] = Config.Token ?? "",
            ["X-Station-Id"] = Config.StationId ?? "",
            ["User-Agent"] = UserAgent,
        };
        if (jsonBody)
        {
            headers["Content-Type"] = "application/json; charset=utf-8";
        }
        return headers;
    }

    private async Task<CloudHttpResponse> SendAsync(
        string method,
        string url,
        IReadOnlyDictionary<string, string>? headers,
        byte[]? body,
        CancellationToken ct)
    {
        try
        {
            return await _transport.RequestAsync(method, url, headers, body, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (CloudException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new CloudException($"网络失败：{ex.Message}", retryable: true, innerException: ex);
        }
    }

    private async Task<CloudDownloadResult> DownloadTransportAsync(
        string url,
        string tmpPath,
        IReadOnlyDictionary<string, string> headers,
        long maxBytes,
        CancellationToken ct)
    {
        try
        {
            return await _downloadTransport
                .DownloadToFileAsync(url, tmpPath, headers, maxBytes, ct)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (CloudException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new CloudException($"网络失败：{ex.Message}", retryable: true, innerException: ex);
        }
    }

    private static bool IsRetryableStatus(int status) => status == 429 || (status >= 500 && status <= 599);

    private static string NodeText(JsonNode? node)
    {
        if (node is null)
        {
            return "";
        }
        if (node is JsonValue value)
        {
            return value.GetValueKind() switch
            {
                JsonValueKind.String => value.TryGetValue<string>(out var text) ? text : "",
                JsonValueKind.Null => "",
                _ => node.ToJsonString(),
            };
        }
        return node.ToJsonString();
    }

    private static bool IsJsonFalse(JsonNode? node) =>
        node is JsonValue value && value.GetValueKind() == JsonValueKind.False;

    /// <summary>JSON 真值（近似 Python <c>bool()</c>：false/null/0/空串/空数组/空对象为假）。</summary>
    private static bool JsonTruthy(JsonNode? node)
    {
        switch (node)
        {
            case null:
                return false;
            case JsonObject obj:
                return obj.Count > 0;
            case JsonArray array:
                return array.Count > 0;
            case JsonValue value:
                switch (value.GetValueKind())
                {
                    case JsonValueKind.True:
                        return true;
                    case JsonValueKind.False:
                    case JsonValueKind.Null:
                        return false;
                    case JsonValueKind.String:
                        return value.TryGetValue<string>(out var text) && text.Length > 0;
                    case JsonValueKind.Number:
                        if (value.TryGetValue<double>(out var d)) return d != 0 && !double.IsNaN(d);
                        if (value.TryGetValue<long>(out var l)) return l != 0;
                        if (value.TryGetValue<int>(out var i)) return i != 0;
                        if (value.TryGetValue<decimal>(out var m)) return m != 0;
                        if (value.TryGetValue<JsonElement>(out var element) &&
                            element.ValueKind == JsonValueKind.Number &&
                            element.TryGetDouble(out var rawDouble))
                        {
                            return rawDouble != 0 && !double.IsNaN(rawDouble);
                        }
                        return true;
                    default:
                        return true;
                }
            default:
                return true;
        }
    }

    private static JsonObject ParseJsonObject(byte[]? body, string context)
    {
        if (body is null || body.Length == 0)
        {
            return new JsonObject();
        }
        string text;
        try
        {
            text = StrictUtf8.GetString(body);
        }
        catch (DecoderFallbackException ex)
        {
            throw new CloudException($"{context} 返回非 JSON：{ex.Message}", retryable: false, innerException: ex);
        }
        JsonNode? parsed;
        try
        {
            parsed = JsonNode.Parse(text, nodeOptions: null, documentOptions: DocumentOptions);
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException)
        {
            throw new CloudException($"{context} 返回非 JSON：{ex.Message}", retryable: false, innerException: ex);
        }
        if (parsed is not JsonObject obj)
        {
            throw new CloudException($"{context} 返回 JSON 不是对象", retryable: false);
        }
        return obj;
    }

    private static CloudException ErrorFrom(int status, byte[]? body, string context)
    {
        var code = "";
        var message = $"{context} HTTP {status.ToString(CultureInfo.InvariantCulture)}";
        try
        {
            if (body is not null && body.Length > 0)
            {
                var parsed = JsonNode.Parse(StrictUtf8.GetString(body), nodeOptions: null, documentOptions: DocumentOptions);
                if (parsed is JsonObject obj)
                {
                    code = NodeText(obj["code"]);
                    var detail = NodeText(obj["message"]).Trim();
                    if (detail.Length > 0)
                    {
                        message = $"{message}（{detail}）";
                    }
                }
            }
        }
        catch
        {
            // 错误体不是合法 JSON 不掩盖状态码错误
        }
        return new CloudException(message, status, code, IsRetryableStatus(status));
    }

    private static CloudException ErrorFrom(int status, string? body, string context)
    {
        var bytes = string.IsNullOrEmpty(body) ? Array.Empty<byte>() : Encoding.UTF8.GetBytes(body);
        return ErrorFrom(status, bytes, context);
    }

    private static string TruncateRunes(string value, int maxRunes)
    {
        if (value.Length <= maxRunes)
        {
            return value;
        }
        var builder = new StringBuilder(maxRunes);
        var count = 0;
        foreach (var rune in value.EnumerateRunes())
        {
            if (count >= maxRunes)
            {
                break;
            }
            builder.Append(rune.ToString());
            count++;
        }
        return builder.ToString();
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // 清理临时文件失败不覆盖原始结果/异常
        }
    }

    // ------------------------------------------------------------------ 拉单

    /// <summary>拉一轮待打印任务。网络/5xx 抛可重试 <see cref="CloudException"/>。</summary>
    public Task<CloudPullResult> PullAsync(int? limit = null, CancellationToken ct = default)
    {
        var count = limit ?? Config.MaxTasksPerPoll;
        if (count < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(limit), "limit 必须 >= 1");
        }
        return PullCoreAsync(count, ct);
    }

    private async Task<CloudPullResult> PullCoreAsync(int count, CancellationToken ct)
    {
        var url = $"{Url(Config.PullPath)}?client_id={Uri.EscapeDataString(Config.StationId ?? "")}" +
                  $"&limit={count.ToString(CultureInfo.InvariantCulture)}";
        var response = await SendAsync("GET", url, BuildHeaders(jsonBody: false), body: null, ct).ConfigureAwait(false);
        if (response.Status < 200 || response.Status > 299)
        {
            throw ErrorFrom(response.Status, response.Body, "拉单");
        }

        var parsed = ParseJsonObject(response.Body, "拉单");
        if (parsed.TryGetPropertyValue("success", out var successNode) && IsJsonFalse(successNode))
        {
            var code = NodeText(parsed["code"]);
            var detail = NodeText(parsed["message"]);
            throw new CloudException($"拉单被拒：{code} {detail}", response.Status, code, retryable: true);
        }

        var orders = new List<JsonObject>();
        if (parsed.TryGetPropertyValue("orders", out var ordersNode) && ordersNode is not null)
        {
            if (ordersNode is not JsonArray ordersArray)
            {
                throw new CloudException("拉单响应 orders 不是数组", retryable: false);
            }
            foreach (var item in ordersArray)
            {
                if (item is JsonObject order)
                {
                    orders.Add((JsonObject)order.DeepClone());
                }
            }
        }

        var takeOrders = true;
        if (parsed.TryGetPropertyValue("take_orders", out var takeNode))
        {
            takeOrders = JsonTruthy(takeNode);
        }

        JsonObject? stationCapabilities = null;
        if (parsed.TryGetPropertyValue("station_capabilities", out var capsNode) && capsNode is JsonObject caps)
        {
            stationCapabilities = (JsonObject)caps.DeepClone();
        }

        return new CloudPullResult(orders, takeOrders, parsed, stationCapabilities);
    }

    // ------------------------------------------------------------------ 指令

    /// <summary>拉取云端控制指令；任何异常/非 2xx/坏 JSON/非 success/非数组都返回空列表，不抛。</summary>
    public async Task<IReadOnlyList<JsonObject>> PollCommandsAsync(int limit = 20, CancellationToken ct = default)
    {
        try
        {
            var count = Math.Max(1, limit);
            var url = $"{Url("/api/station/commands")}?client_id={Uri.EscapeDataString(Config.StationId ?? "")}" +
                      $"&limit={count.ToString(CultureInfo.InvariantCulture)}";
            var response = await SendAsync("GET", url, BuildHeaders(jsonBody: false), body: null, ct).ConfigureAwait(false);
            if (response.Status < 200 || response.Status > 299)
            {
                return Array.Empty<JsonObject>();
            }
            var parsed = ParseJsonObject(response.Body, "拉取指令");
            if (!parsed.TryGetPropertyValue("success", out var successNode) || !JsonTruthy(successNode))
            {
                return Array.Empty<JsonObject>();
            }
            if (!parsed.TryGetPropertyValue("commands", out var commandsNode) || commandsNode is not JsonArray commands)
            {
                return Array.Empty<JsonObject>();
            }
            var result = new List<JsonObject>();
            foreach (var item in commands)
            {
                if (item is JsonObject command)
                {
                    result.Add((JsonObject)command.DeepClone());
                }
            }
            return result;
        }
        catch
        {
            return Array.Empty<JsonObject>();
        }
    }

    /// <summary>回执云端控制指令执行结果；失败只返回 false，不抛异常。</summary>
    public async Task<bool> AckCommandAsync(string cmdId, bool ok, string message = "", CancellationToken ct = default)
    {
        var cid = (cmdId ?? "").Trim();
        if (cid.Length == 0)
        {
            return false;
        }
        try
        {
            var payload = new JsonObject
            {
                ["station_id"] = Config.StationId ?? "",
                ["cmd_id"] = cid,
                ["ok"] = ok,
                ["message"] = TruncateRunes(message ?? "", 200),
            };
            var body = Encoding.UTF8.GetBytes(payload.ToJsonString(WireJsonOptions));
            var response = await SendAsync("POST", Url("/api/station/command_ack"), BuildHeaders(jsonBody: true), body, ct)
                .ConfigureAwait(false);
            if (response.Status < 200 || response.Status > 299)
            {
                return false;
            }
            var parsed = ParseJsonObject(response.Body, "指令回执");
            return parsed.TryGetPropertyValue("success", out var successNode) && JsonTruthy(successNode);
        }
        catch
        {
            return false;
        }
    }

    // ------------------------------------------------------------------ 回报

    private async Task PostEventAsync(StationMessage message, CancellationToken ct)
    {
        StationMessageValidation.ValidateMessage(message, requireStationId: true);
        var body = StationProtocolCodec.EncodeBytes(message);
        var response = await SendAsync("POST", Url(Config.EventPath), BuildHeaders(jsonBody: true), body, ct)
            .ConfigureAwait(false);
        if (response.Status < 200 || response.Status > 299)
        {
            throw ErrorFrom(response.Status, response.Body, "事件回报");
        }
        var parsed = ParseJsonObject(response.Body, "事件回报");
        if (parsed.TryGetPropertyValue("success", out var successNode) && IsJsonFalse(successNode))
        {
            var code = NodeText(parsed["code"]);
            var detail = NodeText(parsed["message"]);
            throw new CloudException($"事件回报被拒：{code} {detail}", response.Status, code, retryable: false);
        }
    }

    /// <summary>
    /// 先尝试直发；失败（含校验失败）则把同一 event_id 落 outbox，next_attempt_at=now+1s。
    /// 同一 event_id 重复 Report 不覆盖不重复入队（由账本 INSERT OR IGNORE 保证）。
    /// </summary>
    public async Task<CloudReportOutcome> ReportAsync(StationMessage message, CancellationToken ct = default)
    {
        try
        {
            await PostEventAsync(message, ct).ConfigureAwait(false);
            return new CloudReportOutcome(true, false);
        }
        catch (Exception ex) when (ex is CloudException or ProtocolException or LedgerException)
        {
            var delay = RetryPolicy.HttpRetry.Delay(1);
            bool queued;
            try
            {
                queued = Ledger.EnqueueOutbox(message!, NowEpochSeconds() + delay);
            }
            catch (Exception ledgerEx)
            {
                return new CloudReportOutcome(false, false, $"{ex.Message}；入队失败：{ledgerEx.Message}");
            }
            return new CloudReportOutcome(false, queued, ex.Message);
        }
    }

    /// <summary>直发一次、不落 outbox（keepalive / 状态心跳）；失败直接抛出。</summary>
    public async Task SendNowAsync(StationMessage message, CancellationToken ct = default)
    {
        await PostEventAsync(message, ct).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------ outbox

    /// <summary>
    /// 按 seq 严格 FIFO 补发；队首失败立即停手（尝试次数+1，按 1/3/6s、超过 3 次 180s 退避）。
    /// force=true 忽略 next_attempt_at，但仍从队首开始。
    /// </summary>
    public async Task<FlushResult> FlushOutboxAsync(bool force = false, int limit = 100, CancellationToken ct = default)
    {
        var entries = Ledger.PendingOutbox(Math.Max(1, limit));
        var now = NowEpochSeconds();
        var sent = 0;
        var failed = 0;
        var lastError = "";
        double? nextWait = null;

        foreach (var entry in entries)
        {
            if (!force && entry.NextAttemptAt > now)
            {
                var wait = entry.NextAttemptAt - now;
                nextWait = nextWait is null ? wait : Math.Min(nextWait.Value, wait);
                break;
            }
            try
            {
                var message = StationProtocolCodec.DecodeMessage(entry.Payload);
                await PostEventAsync(message, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is CloudException or ProtocolException or LedgerException
                                           or JsonException or ArgumentException or InvalidOperationException
                                           or DecoderFallbackException)
            {
                failed++;
                lastError = ex.Message;
                var attempts = entry.Attempts + 1;
                var maxRetries = RetryPolicy.HttpRetry.MaxRetries ?? 0;
                var delay = attempts > maxRetries
                    ? RetryPolicy.PullBackoff.MaxDelay
                    : RetryPolicy.HttpRetry.Delay(attempts);
                Ledger.MarkOutboxAttempt(entry.EventId, lastError, now + delay);
                nextWait = delay;
                break;
            }
            Ledger.MarkOutboxSent(entry.EventId);
            sent++;
        }

        return new FlushResult(sent, failed, Ledger.OutboxPendingCount(), nextWait, lastError);
    }

    // ------------------------------------------------------------------ 下载

    /// <summary>
    /// 把任务里的 download_url 归一为绝对地址，并限定在 config.ApiUrl 主机+有效端口内。
    /// 空串抛 <see cref="CloudException"/>（code=DOWNLOAD_URL_MISSING，不重试）；
    /// 其它主机/端口/非 http(s)/userinfo 一律拒绝（不重试）。
    /// </summary>
    public string ResolveDownloadUrl(string url)
    {
        var raw = (url ?? "").Trim();
        if (raw.Length == 0)
        {
            throw new CloudException("任务缺少 download_url", retryable: false, code: "DOWNLOAD_URL_MISSING");
        }
        if (raw.StartsWith('/') && !raw.StartsWith("//", StringComparison.Ordinal))
        {
            raw = BaseUrl + raw;
        }
        if (!TryParseHttpUri(raw, out var target) || !TryParseHttpUri(Config.ApiUrl ?? "", out var api))
        {
            throw new CloudException(DownloadRejectedMessage, retryable: false);
        }
        if (!string.Equals(target.Host, api.Host, StringComparison.OrdinalIgnoreCase) ||
            target.Port != api.Port ||
            target.UserInfo.Length > 0)
        {
            throw new CloudException(DownloadRejectedMessage, retryable: false);
        }
        return raw;
    }

    private static bool TryParseHttpUri(string text, out Uri uri)
    {
        if (Uri.TryCreate(text, UriKind.Absolute, out var parsed) &&
            (string.Equals(parsed.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
             string.Equals(parsed.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) &&
            !string.IsNullOrEmpty(parsed.Host))
        {
            uri = parsed;
            return true;
        }
        uri = null!;
        return false;
    }

    private static async Task<(string Sha256, string Md5)> ComputeHashesAsync(string path, CancellationToken ct)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        await using var stream = new FileStream(
            path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        var buffer = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false)) > 0)
        {
            sha.AppendData(buffer, 0, read);
            md5.AppendData(buffer, 0, read);
        }
        return (
            Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant(),
            Convert.ToHexString(md5.GetHashAndReset()).ToLowerInvariant());
    }

    /// <summary>
    /// 下载到目标文件：先落到同目录 <c>.part-&lt;guid&gt;</c>，流式校验大小/哈希后原子移动覆盖。
    /// 下载请求只带 Accept 与 User-Agent，绝不带设备 token；任何失败都清理临时文件，
    /// 旧目标在成功覆盖前保持不动。
    /// </summary>
    public async Task<CloudDownloadInfo> DownloadToFileAsync(
        string url,
        string destinationPath,
        long maxBytes = DefaultMaxDownloadBytes,
        string? expectedSha256 = null,
        string? expectedMd5 = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(destinationPath))
        {
            throw new ArgumentException("destinationPath 不能为空", nameof(destinationPath));
        }
        var resolved = ResolveDownloadUrl(url);
        var fullDestination = Path.GetFullPath(destinationPath);
        var directory = Path.GetDirectoryName(fullDestination);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }
        var tmpPath = destinationPath + ".part-" + Guid.NewGuid().ToString("N");
        var headers = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Accept"] = "application/octet-stream, */*",
            ["User-Agent"] = UserAgent,
        };
        var moved = false;
        try
        {
            var result = await DownloadTransportAsync(resolved, tmpPath, headers, maxBytes, ct).ConfigureAwait(false);
            if (result is null)
            {
                throw new CloudException("下载传输层未返回结果", retryable: true);
            }
            if (result.Status < 200 || result.Status > 299)
            {
                throw ErrorFrom(result.Status, result.ErrorBody, "下载文件");
            }
            if (!File.Exists(tmpPath))
            {
                throw new CloudException("下载文件不存在", retryable: false, code: "DOWNLOAD_MISSING");
            }
            var length = new FileInfo(tmpPath).Length;
            if (length <= 0)
            {
                throw new CloudException("下载文件为空", retryable: false, code: "EMPTY_DOWNLOAD");
            }
            if (length > maxBytes)
            {
                throw new CloudException(
                    $"下载文件超过上限（{length.ToString(CultureInfo.InvariantCulture)} 字节 > {maxBytes.ToString(CultureInfo.InvariantCulture)}）",
                    retryable: false,
                    code: "DOWNLOAD_TOO_LARGE");
            }

            var (sha256, md5) = await ComputeHashesAsync(tmpPath, ct).ConfigureAwait(false);
            var expectSha = (expectedSha256 ?? "").Trim().ToLowerInvariant();
            if (expectSha.Length > 0 && !string.Equals(expectSha, sha256, StringComparison.Ordinal))
            {
                throw new CloudException("下载文件 SHA256 不匹配", retryable: false, code: "SHA256_MISMATCH");
            }
            var expectMd5 = (expectedMd5 ?? "").Trim().ToLowerInvariant();
            if (expectMd5.Length > 0 && !string.Equals(expectMd5, md5, StringComparison.Ordinal))
            {
                throw new CloudException("下载文件 MD5 不匹配", retryable: false, code: "MD5_MISMATCH");
            }

            File.Move(tmpPath, destinationPath, overwrite: true);
            moved = true;
            return new CloudDownloadInfo(destinationPath, length, sha256, md5);
        }
        finally
        {
            if (!moved)
            {
                TryDeleteFile(tmpPath);
            }
        }
    }
}
