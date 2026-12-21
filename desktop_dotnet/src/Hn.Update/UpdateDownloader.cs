using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;

namespace Hn.Update;

public sealed record UpdateFetchResult(bool Success, ValidatedUpdateManifest? Manifest, string? Error);

/// <summary>
/// W5 更新清单下载：GET 默认 https://hn-space.cn/updates/update.json；**禁止自动重定向**（调用方须使用
/// AllowAutoRedirect=false 的 HttpClient，可用 CreateHttpClient()）；手动最多 3 跳，每一跳（含首址）都过
/// UpdateManifestValidator.ValidateDownloadUrl（https + host 白名单 + 443 + 无 userinfo）；
/// 清单响应流式读取上限 512KB；读取后交 UpdateManifestValidator.Validate 做结构/验签/哈希校验；
/// 失败返回 Success=false + Error（不抛网络异常，除调用方取消）。
/// </summary>
public sealed class UpdateManifestFetcher
{
    public const int MaxRedirects = 3;
    private readonly HttpClient _http;
    private readonly string? _publicKeyBase64;
    private readonly bool _requireUrl;
    private readonly bool _allowUnsigned;

    public UpdateManifestFetcher(HttpClient http, string? publicKeyBase64 = null, bool requireUrl = true, bool allowUnsigned = false)
    {
        _http = http ?? throw new ArgumentNullException(nameof(http));
        _publicKeyBase64 = publicKeyBase64;
        _requireUrl = requireUrl;
        _allowUnsigned = allowUnsigned;
    }

    public static HttpClient CreateHttpClient(TimeSpan? timeout = null) =>
        new(new HttpClientHandler { AllowAutoRedirect = false })
        {
            Timeout = timeout ?? TimeSpan.FromSeconds(15),
        };

    public async Task<UpdateFetchResult> FetchAsync(
        string manifestUrl = "https://hn-space.cn/updates/update.json",
        CancellationToken cancellationToken = default)
    {
        string current;
        try { current = UpdateManifestValidator.ValidateDownloadUrl(manifestUrl); }
        catch (UpdateManifestException exception) { return new UpdateFetchResult(false, null, exception.Message); }

        for (var hop = 0; hop <= MaxRedirects; hop++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, current);
            request.Headers.TryAddWithoutValidation("User-Agent", "HN-Print-Updater/2.0");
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
                return new UpdateFetchResult(false, null, "拉取更新清单失败：" + exception.Message);
            }

            using (response)
            {
                if ((int)response.StatusCode is >= 300 and < 400)
                {
                    if (hop == MaxRedirects) return new UpdateFetchResult(false, null, "更新清单重定向次数超过上限（3）");
                    var location = response.Headers.Location;
                    if (location is null) return new UpdateFetchResult(false, null, "重定向缺少 Location");
                    string next;
                    try
                    {
                        var resolved = location.IsAbsoluteUri ? location : new Uri(new Uri(current), location);
                        next = UpdateManifestValidator.ValidateDownloadUrl(resolved.AbsoluteUri);
                    }
                    catch (Exception exception) when (exception is UpdateManifestException or UriFormatException or ArgumentException)
                    {
                        return new UpdateFetchResult(false, null, "重定向目标被拒绝：" + exception.Message);
                    }

                    current = next;
                    continue;
                }

                if (!response.IsSuccessStatusCode)
                {
                    return new UpdateFetchResult(false, null, $"更新清单 HTTP {(int)response.StatusCode}");
                }

                string json;
                try
                {
                    await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                    using var memory = new MemoryStream();
                    var buffer = new byte[8192];
                    int read;
                    while ((read = await stream.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false)) > 0)
                    {
                        if (memory.Length + read > UpdateManifestValidator.MaxManifestBytes)
                        {
                            return new UpdateFetchResult(false, null, "更新清单超过 512KB 上限");
                        }

                        memory.Write(buffer, 0, read);
                    }

                    json = Encoding.UTF8.GetString(memory.GetBuffer(), 0, (int)memory.Length);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception exception) when (exception is IOException or HttpRequestException or TaskCanceledException)
                {
                    return new UpdateFetchResult(false, null, "读取更新清单失败：" + exception.Message);
                }

                try
                {
                    var manifest = UpdateManifestValidator.Validate(json, _publicKeyBase64, _requireUrl, _allowUnsigned);
                    return new UpdateFetchResult(true, manifest, null);
                }
                catch (UpdateManifestException exception)
                {
                    return new UpdateFetchResult(false, null, exception.Message);
                }
            }
        }

        return new UpdateFetchResult(false, null, "更新清单重定向次数超过上限（3）");
    }
}

/// <summary>
/// W5 安装包下载器：与清单同样的逐跳白名单校验/最多 3 跳重定向；流式写入 `&lt;dest&gt;.part` 同时计算
/// SHA256 或 MD5，大小上限 1GB；哈希一致后原子改名为 dest；任何失败/哈希不符/取消均删除 .part 并抛
/// UpdateManifestException（取消照抛 OperationCanceledException）；不执行安装包、不写 update.cmd。
/// </summary>
public sealed class UpdatePackageDownloader
{
    public const long MaxPackageBytes = 1L << 30;
    private readonly HttpClient _http;
    public Action<long, long?>? Progress { get; set; }

    public UpdatePackageDownloader(HttpClient http)
    {
        _http = http ?? throw new ArgumentNullException(nameof(http));
    }

    public async Task<string> DownloadAsync(
        string url,
        string algorithm,
        string expectedHex,
        string destinationPath,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(destinationPath)) throw new UpdateManifestException("缺少安装包目标路径");
        var destination = Path.GetFullPath(destinationPath);
        var part = destination + ".part";
        var algo = (algorithm ?? "").Trim().ToLowerInvariant();
        if (algo is not ("sha256" or "md5")) throw new UpdateManifestException("不支持的哈希算法：" + algorithm);
        var expected = (expectedHex ?? "").Trim().ToLowerInvariant();
        if ((algo == "sha256" && expected.Length != 64) || (algo == "md5" && expected.Length != 32) || expected.Any(c => !char.IsAsciiHexDigit(c)))
        {
            throw new UpdateManifestException("期望哈希格式非法");
        }

        var current = UpdateManifestValidator.ValidateDownloadUrl(url);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            for (var hop = 0; hop <= UpdateManifestFetcher.MaxRedirects; hop++)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, current);
                request.Headers.TryAddWithoutValidation("User-Agent", "HN-Print-Updater/2.0");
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
                    throw new UpdateManifestException("下载安装包失败：" + exception.Message);
                }

                using (response)
                {
                    if ((int)response.StatusCode is >= 300 and < 400)
                    {
                        if (hop == UpdateManifestFetcher.MaxRedirects) throw new UpdateManifestException("安装包重定向次数超过上限（3）");
                        var location = response.Headers.Location;
                        if (location is null) throw new UpdateManifestException("重定向缺少 Location");
                        Uri resolved;
                        try { resolved = location.IsAbsoluteUri ? location : new Uri(new Uri(current), location); }
                        catch (UriFormatException exception) { throw new UpdateManifestException("重定向地址非法：" + exception.Message); }
                        current = UpdateManifestValidator.ValidateDownloadUrl(resolved.AbsoluteUri);
                        continue;
                    }

                    if (!response.IsSuccessStatusCode) throw new UpdateManifestException($"下载安装包 HTTP {(int)response.StatusCode}");
                    await using var source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                    await using var file = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
                    using var hasher = algo == "sha256" ? IncrementalHash.CreateHash(HashAlgorithmName.SHA256) : IncrementalHash.CreateHash(HashAlgorithmName.MD5);
                    var buffer = new byte[81920];
                    long total = 0;
                    int read;
                    while ((read = await source.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false)) > 0)
                    {
                        total += read;
                        if (total > MaxPackageBytes) throw new UpdateManifestException("安装包超过 1GB 上限");
                        file.Write(buffer, 0, read);
                        hasher.AppendData(buffer, 0, read);
                        Progress?.Invoke(total, response.Content.Headers.ContentLength);
                    }

                    await file.FlushAsync(cancellationToken).ConfigureAwait(false);
                    var got = Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
                    if (got != expected)
                    {
                        throw new UpdateManifestException("安装包哈希校验失败（文件被截断或被篡改）");
                    }

                    file.Close();
                    File.Move(part, destination, overwrite: true);
                    return destination;
                }
            }

            throw new UpdateManifestException("安装包重定向次数超过上限（3）");
        }
        catch (OperationCanceledException)
        {
            TryDelete(part);
            throw;
        }
        catch (UpdateManifestException)
        {
            TryDelete(part);
            throw;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            TryDelete(part);
            throw new UpdateManifestException("保存安装包失败：" + exception.Message);
        }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }
}
