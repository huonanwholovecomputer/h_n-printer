using System.Globalization;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Hn.Cloud;

public sealed class CloudFontException : Exception
{
    public CloudFontException(string message) : base(message) { }
}

public sealed record CloudFontWant(string Raw, string Key, string File = "", string Reason = "missing");

public sealed record CloudFontWantsResult(bool Success, int Sent, string? Message, JsonObject? Status = null, JsonArray? Newly = null);

public sealed record CloudFontHoldsResult(bool Success, string? Message, JsonObject? Body = null);

public sealed record CloudFontUploadResult(bool Success, string? FontId, string? Family, string? Message);

/// <summary>GET /api/fonts/catalog 结果：Source=network/cache/stale/none；断网不抛，返回 stale（有缓存）或 none。</summary>
public sealed record CloudFontCatalogResult(
    bool Success,
    string Source,
    string Etag,
    string GeneratedAt,
    JsonArray Fonts,
    JsonArray Wants,
    JsonObject Counts,
    int AgeSeconds,
    string? Message);

/// <summary>
/// W4a 云端字体库 HTTP 客户端（对齐 Python font_cloud.FontCloud 的 catalog/flush_wants/holds/download）：
///   · API 前缀 `/api/fonts`；认证走 CloudDeviceTokenRecovery.BuildHeaders()（X-Printer-Token/X-Client-Id；不拼 URL）；
///   · catalog：本地缓存 `{fetched_at, etag, catalog:{etag, generated_at, fonts, wants, counts}}`；
///     新鲜缓存不触网返回 cache；带 If-None-Match 304 只续期；网络失败/HTTP 错误/非 success 返回 stale 缓存（success=true）
///     或无缓存 none（success=false），绝不抛；保存原子写 temp+move；
///   · wants：POST /api/fonts/wants `{client_id, items:[{raw,key,file,reason:"missing"}]}`，单批 ≤200；
///   · holds：POST /api/fonts/holds `{client_id, font_ids:[...]}`，上限 500；
///   · download：GET /api/fonts/{id}/file 流式写 `.part` + 实时 SHA-256，校验一致后原子改名 `<id><ext>`；
///     不一致/HTTP/IO 失败删 .part 并抛 CloudFontException；id 做安全字符集校验防路径穿越。
/// </summary>
public sealed class CloudFontClient
{
    public const int MaxWantsPerBatch = 200;
    public const int MaxHolds = 500;
    public const int DefaultCacheMaxAgeSeconds = 3600;
    private readonly HttpClient _http;
    private readonly string _baseUrl;
    private readonly string _clientId;
    private readonly CloudDeviceTokenRecovery _recovery;
    private readonly string? _cachePath;
    private readonly Func<DateTimeOffset> _clock;

    public CloudFontClient(
        HttpClient http,
        string apiBaseUrl,
        string clientId,
        CloudDeviceTokenRecovery recovery,
        string? cachePath = null,
        Func<DateTimeOffset>? clock = null)
    {
        _http = http ?? throw new ArgumentNullException(nameof(http));
        _baseUrl = (apiBaseUrl ?? "").TrimEnd('/');
        _clientId = (clientId ?? "").Trim();
        _recovery = recovery ?? throw new ArgumentNullException(nameof(recovery));
        _cachePath = string.IsNullOrWhiteSpace(cachePath) ? null : cachePath;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    private async Task<(HttpResponseMessage? Response, string? Error)> SendAuthorizedAsync(
        Func<HttpRequestMessage> buildRequest, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            using var request = buildRequest();
            foreach (var header in _recovery.BuildHeaders())
            {
                request.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }

            HttpResponseMessage response;
            try
            {
                response = await _http.SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception) when (exception is HttpRequestException or IOException or TaskCanceledException or InvalidOperationException)
            {
                return (null, exception.Message);
            }

            if ((int)response.StatusCode is 401 or 403 && attempt == 0)
            {
                var status = (int)response.StatusCode;
                response.Dispose();
                if (await _recovery.RecoverAsync(status, cancellationToken).ConfigureAwait(false)) continue;
                return (null, $"HTTP {status}（认证被拒，未重签）");
            }

            return (response, null);
        }

        return (null, "认证重签后重试仍失败");
    }

    // ── catalog 缓存 ───────────────────────────────────────────────────
    private sealed record CacheState(long FetchedAtUnix, string Etag, JsonObject Catalog);

    private CacheState? LoadCache()
    {
        if (_cachePath is null) return null;
        try
        {
            if (!File.Exists(_cachePath)) return null;
            if (JsonNode.Parse(File.ReadAllText(_cachePath, Encoding.UTF8)) is not JsonObject root) return null;
            if (root["catalog"] is not JsonObject catalog) return null;
            var fetched = root["fetched_at"] is JsonValue fv && fv.TryGetValue<double>(out var f) ? (long)f : 0;
            return new CacheState(fetched, root["etag"]?.GetValue<string>() ?? "", (JsonObject)catalog.DeepClone());
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or FormatException or ArgumentException)
        {
            return null;
        }
    }

    private bool SaveCache(long fetchedAtUnix, string etag, JsonObject catalog)
    {
        if (_cachePath is null) return true;
        var tmp = _cachePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(_cachePath));
            if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
            var root = new JsonObject
            {
                ["fetched_at"] = fetchedAtUnix,
                ["etag"] = etag,
                ["catalog"] = catalog.DeepClone(),
            };
            File.WriteAllText(tmp, root.ToJsonString(), new UTF8Encoding(false));
            File.Move(tmp, _cachePath, overwrite: true);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or PathTooLongException)
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch (IOException) { }
            return false;
        }
    }

    private static long NowUnix(DateTimeOffset now) => now.ToUnixTimeSeconds();

    private CloudFontCatalogResult Offline(CacheState? cached, string message, long now)
    {
        if (cached is not null)
        {
            return new CloudFontCatalogResult(true, "stale", cached.Etag,
                cached.Catalog["generated_at"]?.GetValue<string>() ?? "",
                AsArray(cached.Catalog["fonts"]), AsArray(cached.Catalog["wants"]), AsObject(cached.Catalog["counts"]),
                (int)Math.Max(0, now - cached.FetchedAtUnix), message);
        }

        return new CloudFontCatalogResult(false, "none", "", "", new JsonArray(), new JsonArray(), new JsonObject(), 0, message);
    }

    private static JsonArray AsArray(JsonNode? node) => node is JsonArray a ? (JsonArray)a.DeepClone() : new JsonArray();
    private static JsonObject AsObject(JsonNode? node) => node is JsonObject o ? (JsonObject)o.DeepClone() : new JsonObject();

    public async Task<CloudFontCatalogResult> CatalogAsync(
        bool force = false,
        int? maxAgeSeconds = null,
        CancellationToken cancellationToken = default)
    {
        var now = _clock();
        var nowUnix = NowUnix(now);
        var maxAge = Math.Max(0, maxAgeSeconds ?? DefaultCacheMaxAgeSeconds);
        var cached = LoadCache();
        if (!force && cached is not null && nowUnix - cached.FetchedAtUnix < maxAge)
        {
            return new CloudFontCatalogResult(true, "cache", cached.Etag,
                cached.Catalog["generated_at"]?.GetValue<string>() ?? "",
                AsArray(cached.Catalog["fonts"]), AsArray(cached.Catalog["wants"]), AsObject(cached.Catalog["counts"]),
                (int)Math.Max(0, nowUnix - cached.FetchedAtUnix), null);
        }

        if (_baseUrl.Length == 0) return Offline(cached, "云端未配置（缺少 API 地址）", nowUnix);
        var etag = cached?.Etag ?? "";
        var (response, error) = await SendAuthorizedAsync(() =>
        {
            var request = new HttpRequestMessage(HttpMethod.Get, _baseUrl + "/api/fonts/catalog");
            if (etag.Length > 0) request.Headers.TryAddWithoutValidation("If-None-Match", etag);
            return request;
        }, cancellationToken).ConfigureAwait(false);
        if (response is null) return Offline(cached, error ?? "网络错误", nowUnix);

        using (response)
        {
            if ((int)response.StatusCode == 304 && cached is not null)
            {
                SaveCache(nowUnix, cached.Etag, cached.Catalog);
                return new CloudFontCatalogResult(true, "cache", cached.Etag,
                    cached.Catalog["generated_at"]?.GetValue<string>() ?? "",
                    AsArray(cached.Catalog["fonts"]), AsArray(cached.Catalog["wants"]), AsObject(cached.Catalog["counts"]),
                    0, null);
            }

            if (!response.IsSuccessStatusCode) return Offline(cached, $"HTTP 字体清单失败：{(int)response.StatusCode}", nowUnix);
            string text;
            try
            {
                text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception) when (exception is IOException or HttpRequestException or TaskCanceledException)
            {
                return Offline(cached, "响应读取失败：" + exception.Message, nowUnix);
            }

            JsonObject? body;
            try { body = JsonNode.Parse(text) as JsonObject; } catch (JsonException) { body = null; }
            if (body is null || !(body["success"] is JsonValue sv && sv.TryGetValue<bool>(out var ok) && ok))
            {
                var message = body?["message"]?.GetValue<string>() ?? "清单获取失败";
                return Offline(cached, message, nowUnix);
            }

            var newEtag = body["etag"]?.GetValue<string>() ?? "";
            var generatedAt = body["generated_at"]?.GetValue<string>() ?? "";
            var fonts = AsArray(body["fonts"]);
            var wants = AsArray(body["wants"]);
            var counts = AsObject(body["counts"]);
            var catalog = new JsonObject
            {
                ["etag"] = newEtag,
                ["generated_at"] = generatedAt,
                ["fonts"] = fonts.DeepClone(),
                ["wants"] = wants.DeepClone(),
                ["counts"] = counts.DeepClone(),
            };
            SaveCache(nowUnix, newEtag, catalog);
            return new CloudFontCatalogResult(true, "network", newEtag, generatedAt, fonts, wants, counts, 0, null);
        }
    }

    // ── wants / holds ─────────────────────────────────────────────────
    public async Task<CloudFontWantsResult> ReportWantsAsync(
        IReadOnlyList<CloudFontWant>? items,
        CancellationToken cancellationToken = default)
    {
        if (items is null || items.Count == 0) return new CloudFontWantsResult(true, 0, null, new JsonObject(), new JsonArray());
        if (items.Count > MaxWantsPerBatch)
        {
            return new CloudFontWantsResult(false, 0, $"单次上报最多 {MaxWantsPerBatch} 条");
        }

        var payloadItems = new JsonArray();
        var cleaned = new List<CloudFontWant>();
        foreach (var item in items)
        {
            if (string.IsNullOrWhiteSpace(item.Key))
            {
                return new CloudFontWantsResult(false, 0, "需求条目缺少 key");
            }

            cleaned.Add(item);
            payloadItems.Add(new JsonObject
            {
                ["raw"] = string.IsNullOrEmpty(item.Raw) ? item.Key : item.Raw,
                ["key"] = item.Key,
                ["file"] = item.File ?? "",
                ["reason"] = string.IsNullOrEmpty(item.Reason) ? "missing" : item.Reason,
            });
        }

        var payload = new JsonObject { ["client_id"] = _clientId, ["items"] = payloadItems };
        if (_baseUrl.Length == 0) return new CloudFontWantsResult(false, 0, "云端未配置");
        var (response, error) = await SendAuthorizedAsync(() =>
            new HttpRequestMessage(HttpMethod.Post, _baseUrl + "/api/fonts/wants")
            {
                Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json"),
            }, cancellationToken).ConfigureAwait(false);
        if (response is null) return new CloudFontWantsResult(false, 0, error ?? "网络错误");

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                return new CloudFontWantsResult(false, 0, $"HTTP {(int)response.StatusCode}");
            }

            var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            JsonObject? body;
            try { body = JsonNode.Parse(text) as JsonObject; } catch (JsonException) { body = null; }
            if (body is null || !(body["success"] is JsonValue sv && sv.TryGetValue<bool>(out var ok) && ok))
            {
                return new CloudFontWantsResult(false, 0, body?["message"]?.GetValue<string>() ?? "上报失败");
            }

            return new CloudFontWantsResult(true, cleaned.Count, null, AsObject(body["status"]), AsArray(body["newly"]));
        }
    }

    public async Task<CloudFontHoldsResult> HoldsAsync(
        IReadOnlyList<string>? fontIds,
        CancellationToken cancellationToken = default)
    {
        if (_baseUrl.Length == 0) return new CloudFontHoldsResult(false, "云端未配置");
        var ids = new JsonArray();
        foreach (var id in (fontIds ?? Array.Empty<string>()).Where(id => !string.IsNullOrWhiteSpace(id)).Take(MaxHolds))
        {
            ids.Add(id);
        }

        var payload = new JsonObject { ["client_id"] = _clientId, ["font_ids"] = ids };
        var (response, error) = await SendAuthorizedAsync(() =>
            new HttpRequestMessage(HttpMethod.Post, _baseUrl + "/api/fonts/holds")
            {
                Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json"),
            }, cancellationToken).ConfigureAwait(false);
        if (response is null) return new CloudFontHoldsResult(false, error ?? "网络错误");

        using (response)
        {
            if (!response.IsSuccessStatusCode) return new CloudFontHoldsResult(false, $"HTTP {(int)response.StatusCode}");
            var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            JsonObject? body;
            try { body = JsonNode.Parse(text) as JsonObject; } catch (JsonException) { body = null; }
            if (body is null) return new CloudFontHoldsResult(false, "响应不是 JSON 对象");
            var ok = body["success"] is JsonValue sv && sv.TryGetValue<bool>(out var b) && b;
            return new CloudFontHoldsResult(ok, ok ? null : body["message"]?.GetValue<string>() ?? "上报持有失败", body);
        }
    }

    // ── download ──────────────────────────────────────────────────────
    public static bool IsSafeFontId(string? fontId)
    {
        if (string.IsNullOrWhiteSpace(fontId) || fontId.Length > 128) return false;
        if (fontId is "." or "..") return false;
        foreach (var ch in fontId)
        {
            if (!(char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_' or '.')) return false;
        }

        return true;
    }

    public async Task<string> DownloadFontAsync(
        string fontId,
        string sha256,
        string? ext,
        string destDirectory,
        CancellationToken cancellationToken = default)
    {
        if (!IsSafeFontId(fontId)) throw new CloudFontException("字体 id 非法（缺少或包含路径字符）");
        var expected = (sha256 ?? "").Trim().ToLowerInvariant();
        if (expected.Length != 64 || expected.Any(c => !char.IsAsciiHexDigit(c))) throw new CloudFontException("字体条目 sha256 非法（应为 64 位十六进制）");
        if (string.IsNullOrWhiteSpace(destDirectory)) throw new CloudFontException("缺少字体下载目录");
        var normalizedExt = string.IsNullOrWhiteSpace(ext) ? ".ttf" : (ext.StartsWith('.') ? ext : "." + ext);
        if (normalizedExt.Length > 12 || normalizedExt.Skip(1).Any(c => !char.IsAsciiLetterOrDigit(c))) throw new CloudFontException("字体扩展名非法");
        if (_baseUrl.Length == 0) throw new CloudFontException("云端未配置");

        var destination = Path.Combine(Path.GetFullPath(destDirectory), fontId + normalizedExt);
        var part = destination + ".part";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            using var response = await SendStreamAuthorizedAsync(_baseUrl + "/api/fonts/" + Uri.EscapeDataString(fontId) + "/file", cancellationToken).ConfigureAwait(false);
            if ((int)response.StatusCode == 403) throw new CloudFontException("token 无效（403）");
            if ((int)response.StatusCode == 404) throw new CloudFontException("云端已没有这个字体（404）");
            if (!response.IsSuccessStatusCode) throw new CloudFontException($"字体下载 HTTP {(int)response.StatusCode}");

            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
            await using (var file = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                var buffer = new byte[81920];
                int read;
                while ((read = await stream.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false)) > 0)
                {
                    file.Write(buffer, 0, read);
                    hash.AppendData(buffer, 0, read);
                }

                await file.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            var got = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
            if (!string.Equals(got, expected, StringComparison.Ordinal))
            {
                throw new CloudFontException("sha256 不匹配（下载被截断或被篡改）");
            }

            File.Move(part, destination, overwrite: true);
            return destination;
        }
        catch (CloudFontException)
        {
            TryDelete(part);
            throw;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            TryDelete(part);
            throw;
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or UnauthorizedAccessException or TaskCanceledException or InvalidOperationException)
        {
            TryDelete(part);
            throw new CloudFontException("字体下载失败：" + exception.Message);
        }
    }

    private async Task<HttpResponseMessage> SendStreamAuthorizedAsync(string url, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            foreach (var header in _recovery.BuildHeaders())
            {
                request.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }

            HttpResponseMessage response;
            try
            {
                response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception) when (exception is HttpRequestException or IOException or TaskCanceledException or InvalidOperationException)
            {
                throw new CloudFontException("字体下载失败：" + exception.Message);
            }

            if ((int)response.StatusCode is 401 or 403 && attempt == 0)
            {
                var status = (int)response.StatusCode;
                response.Dispose();
                if (await _recovery.RecoverAsync(status, cancellationToken).ConfigureAwait(false)) continue;
                throw new CloudFontException($"HTTP {status}（认证被拒，未重签）");
            }

            return response;
        }

        throw new CloudFontException("认证重签后重试仍失败");
    }

    /// <summary>上传本机字体文件到云端共享字体库（POST /api/fonts/upload，multipart file）。</summary>
    public async Task<CloudFontUploadResult> UploadFontAsync(string filePath, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return new CloudFontUploadResult(false, null, null, "字体文件不存在");
        }

        var fileName = Path.GetFileName(filePath);
        var uri = $"{_baseUrl}/api/fonts/upload";
        var (response, error) = await SendAuthorizedAsync(() =>
        {
            var form = new MultipartFormDataContent();
            var bytes = File.ReadAllBytes(filePath);
            form.Add(new ByteArrayContent(bytes), "file", fileName);
            if (!string.IsNullOrWhiteSpace(_clientId)) form.Add(new StringContent(_clientId, Encoding.UTF8), "client_id");
            return new HttpRequestMessage(HttpMethod.Post, uri) { Content = form };
        }, cancellationToken).ConfigureAwait(false);
        if (response is null) return new CloudFontUploadResult(false, null, null, error ?? "上传请求失败");
        using (response)
        {
            var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            JsonObject? json = null;
            try { json = JsonNode.Parse(text) as JsonObject; } catch (JsonException) { }
            var ok = response.IsSuccessStatusCode && (json?["success"] is JsonValue v ? v.TryGetValue<bool>(out var b) && b : true);
            var id = json?["id"]?.GetValue<string>() ?? json?["font_id"]?.GetValue<string>();
            var family = json?["family"]?.GetValue<string>() ?? json?["name"]?.GetValue<string>();
            var msg = json?["message"]?.GetValue<string>() ?? (ok ? "上传成功" : $"HTTP {(int)response.StatusCode}");
            return new CloudFontUploadResult(ok, id, family, msg);
        }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }
}
