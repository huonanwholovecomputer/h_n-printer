using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Hn.Cloud;

public sealed class PublisherException : Exception
{
    public string Code { get; }
    public int Status { get; }

    public PublisherException(string message, string code = "", int status = 0) : base(message)
    {
        Code = code ?? "";
        Status = status;
    }
}

public sealed record PublisherClientOptions
{
    public string ApiUrl { get; init; } = "";
    public string Token { get; init; } = "";
    public string ClientId { get; init; } = "";
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(20);
}

public static class PublisherHashes
{
    public static string Md5File(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return Convert.ToHexString(MD5.HashData(stream)).ToLowerInvariant();
    }
}

/// <summary>
/// 「提交到云端设备」HTTP 客户端（对齐 Python publisher_client.PublisherClient）：
///   · 身份：X-Printer-Token + X-Client-Id（调用方传入 api_url/token/client_id，不读全局配置）；
///   · /api/publisher/time、/api/claiming_devices（公开）、/api/printer/devices、/api/publisher/upload（multipart，retention_hours/target_client_id/file）、
///     /api/publisher/orders POST/GET（ids、client_request_id）、/api/publisher/cancel；
///   · 所有响应要求 success:true，否则抛 PublisherException(message, code, status)；网络异常/超时归一为 NETWORK_ERROR/NETWORK_TIMEOUT；
///   · server_ts 记录 ClockOffset（用于展示/倒计时）。
/// </summary>
public sealed class PublisherClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly string _apiUrl;
    private readonly string _token;
    private readonly string _clientId;
    private readonly TimeSpan _timeout;
    private readonly Func<DateTimeOffset> _clock;

    public PublisherClient(PublisherClientOptions options, HttpClient? http = null, Func<DateTimeOffset>? clock = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        _apiUrl = (options.ApiUrl ?? "").Trim().TrimEnd('/');
        if (!Uri.TryCreate(_apiUrl, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            throw new ArgumentException("publisher api_url 必须是 http/https 绝对地址", nameof(options));
        _token = options.Token ?? "";
        _clientId = options.ClientId ?? "";
        _timeout = options.Timeout > TimeSpan.Zero ? options.Timeout : TimeSpan.FromSeconds(20);
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        if (http is null)
        {
            _http = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { Timeout = Timeout.InfiniteTimeSpan };
            _ownsHttp = true;
        }
        else
        {
            _http = http;
            _ownsHttp = false;
        }
    }

    public string ApiUrl => _apiUrl;
    public string Token => _token;
    public string ClientId => _clientId;
    public int ClockOffset { get; private set; }

    public long NowTs() => _clock().ToUnixTimeSeconds() + ClockOffset;

    private HttpRequestMessage Request(HttpMethod method, string path)
    {
        var request = new HttpRequestMessage(method, _apiUrl + path);
        request.Headers.TryAddWithoutValidation("X-Printer-Token", _token);
        request.Headers.TryAddWithoutValidation("X-Client-Id", _clientId);
        return request;
    }

    private async Task<JsonObject> SendAsync(HttpMethod method, string path, HttpContent? content = null, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        using var request = Request(method, path);
        request.Content = content;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(timeout ?? _timeout);
        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
        }
        catch (TaskCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw new PublisherException("请求超时，请检查网络后重试", "NETWORK_TIMEOUT", 0) { Source = exception.Source };
        }
        catch (HttpRequestException exception)
        {
            throw new PublisherException("网络错误：" + exception.Message, "NETWORK_ERROR", 0);
        }

        using (response)
        {
            string text;
            try { text = await response.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false); }
            catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested) { throw new PublisherException("请求超时，请检查网络后重试", "NETWORK_TIMEOUT", 0); }
            catch (HttpRequestException exception) { throw new PublisherException("网络错误：" + exception.Message, "NETWORK_ERROR", 0); }
            JsonObject? body = null;
            try { body = JsonNode.Parse(text) as JsonObject; } catch (JsonException) { }
            body ??= new JsonObject();
            var success = body["success"] is JsonValue value && value.TryGetValue<bool>(out var ok) && ok;
            if (response.IsSuccessStatusCode && success)
            {
                if (body["server_ts"] is JsonValue ts && ts.TryGetValue<long>(out var serverTs) && serverTs > 0)
                {
                    ClockOffset = (int)(serverTs - _clock().ToUnixTimeSeconds());
                }
                else if (body["server_ts"] is JsonValue tsInt && tsInt.TryGetValue<int>(out var serverTsInt) && serverTsInt > 0)
                {
                    ClockOffset = serverTsInt - (int)_clock().ToUnixTimeSeconds();
                }

                return body;
            }

            var code = body["code"] is JsonValue cv && cv.TryGetValue<string>(out var codeText) ? codeText : "";
            var message = body["message"] is JsonValue mv && mv.TryGetValue<string>(out var messageText) ? messageText : $"服务器返回 {(int)response.StatusCode}";
            throw new PublisherException(message, code, (int)response.StatusCode);
        }
    }

    public Task<JsonObject> GetTimeAsync(CancellationToken ct = default) => SendAsync(HttpMethod.Get, "/api/publisher/time", null, null, ct);
    public Task<JsonObject> ClaimingDevicesAsync(CancellationToken ct = default) => SendAsync(HttpMethod.Get, "/api/claiming_devices", null, null, ct);
    public Task<JsonObject> PricingAsync(CancellationToken ct = default) => SendAsync(HttpMethod.Get, "/api/pricing", null, null, ct);
    public Task<JsonObject> DevicesAsync(CancellationToken ct = default) => SendAsync(HttpMethod.Get, "/api/printer/devices", null, null, ct);

    public async Task<JsonObject> UploadAsync(
        string path,
        string? fileName = null,
        int retentionHours = 0,
        string? targetClientId = null,
        CancellationToken ct = default,
        string? colorMode = null,
        bool? collate = null,
        int? pagesPerSheet = null,
        string? pptOptionsJson = null)
    {
        if (!File.Exists(path)) throw new PublisherException("文件不存在：" + path, "FILE_MISSING", 0);
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(retentionHours.ToString(CultureInfo.InvariantCulture)), "retention_hours");
        if (!string.IsNullOrWhiteSpace(targetClientId)) form.Add(new StringContent(targetClientId!), "target_client_id");
        if (!string.IsNullOrWhiteSpace(colorMode)) form.Add(new StringContent(colorMode!), "color_mode");
        if (collate.HasValue) form.Add(new StringContent(collate.Value ? "true" : "false"), "collate");
        if (pagesPerSheet.HasValue) form.Add(new StringContent(pagesPerSheet.Value.ToString(CultureInfo.InvariantCulture)), "pages_per_sheet");
        if (pptOptionsJson is not null) form.Add(new StringContent(pptOptionsJson), "ppt_options");
        var fileContent = new StreamContent(stream);
        fileContent.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        form.Add(fileContent, "file", string.IsNullOrWhiteSpace(fileName) ? Path.GetFileName(path) : fileName!);
        return await SendAsync(HttpMethod.Post, "/api/publisher/upload", form, TimeSpan.FromSeconds(Math.Max(120, _timeout.TotalSeconds)), ct).ConfigureAwait(false);
    }

    public Task<JsonObject> CreateOrderAsync(JsonObject payload, CancellationToken ct = default)
    {
        var content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json");
        return SendAsync(HttpMethod.Post, "/api/publisher/orders", content, null, ct);
    }

    public Task<JsonObject> ListOrdersAsync(IEnumerable<long>? ids = null, string? clientRequestId = null, CancellationToken ct = default)
    {
        var query = new List<string>();
        if (ids is not null)
        {
            var list = ids.ToList();
            if (list.Count > 0) query.Add("ids=" + string.Join(",", list.Select(id => id.ToString(CultureInfo.InvariantCulture))));
        }

        if (!string.IsNullOrWhiteSpace(clientRequestId)) query.Add("client_request_id=" + Uri.EscapeDataString(clientRequestId!));
        var path = "/api/publisher/orders" + (query.Count > 0 ? "?" + string.Join("&", query) : "");
        return SendAsync(HttpMethod.Get, path, null, null, ct);
    }

    public Task<JsonObject> CancelAsync(long orderId, CancellationToken ct = default)
    {
        var payload = new JsonObject { ["order_id"] = orderId };
        var content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json");
        return SendAsync(HttpMethod.Post, "/api/publisher/cancel", content, null, ct);
    }

    public void Dispose()
    {
        if (_ownsHttp) _http.Dispose();
    }
}
