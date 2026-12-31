using System.Net;
using System.Text;

namespace Hn.Station;

/// <summary>
/// ICloudTransport 的 HttpClient 实现（与 Python <c>HttpTransport</c> 语义对齐）：
/// 显式禁用环境代理与自动重定向（3xx 原状态返回，便于上层当非 2xx 错误）；
/// 控制请求整包读回，下载请求边读边计数、超限立即中断并清理目标文件；
/// 失败抛出可重试的 <see cref="CloudException"/>（外部取消原样传播）。
/// </summary>
public sealed class HttpCloudTransport : ICloudTransport
{
    private const int StreamBufferSize = 81920;
    private const int MaxErrorBodyBytes = 16 * 1024;

    private readonly HttpClient _client;
    private int _disposed;

    /// <summary>构造时给定的超时（秒，已转换为 TimeSpan）。</summary>
    public TimeSpan Timeout { get; }

    /// <summary>默认/生产构造：timeout 秒，显式禁代理、禁自动重定向。</summary>
    public HttpCloudTransport(double timeout = 10.0)
        : this(timeout, handler: null)
    {
    }

    /// <summary>
    /// 测试用构造：可注入 <paramref name="handler"/>（null 时创建禁用代理/重定向的
    /// <see cref="SocketsHttpHandler"/>）。HttpClient 会负责释放该 handler。
    /// </summary>
    public HttpCloudTransport(double timeout, HttpMessageHandler? handler)
    {
        if (!double.IsFinite(timeout) || timeout <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout), "timeout 必须 > 0");
        }
        var timeoutSpan = TimeSpan.FromSeconds(timeout);
        Timeout = timeoutSpan;
        HttpMessageHandler effectiveHandler = handler ?? new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            UseCookies = false,
            ConnectTimeout = timeoutSpan,
        };
        _client = new HttpClient(effectiveHandler, disposeHandler: true)
        {
            Timeout = timeoutSpan,
        };
    }

    private void ThrowIfDisposed()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            throw new CloudException("传输层已关闭", retryable: true);
        }
    }

    private static void ApplyHeaders(HttpRequestMessage request, IReadOnlyDictionary<string, string>? headers)
    {
        if (headers is null)
        {
            return;
        }
        foreach (var kv in headers)
        {
            if (string.IsNullOrEmpty(kv.Key))
            {
                continue;
            }
            if (!request.Headers.TryAddWithoutValidation(kv.Key, kv.Value))
            {
                // Content-Type 等内容头必须挂在 Content.Headers 上，否则会被静默丢弃
                if (request.Content is not null)
                {
                    request.Content.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
                }
            }
        }
    }

    private static IReadOnlyDictionary<string, string> CollectHeaders(HttpResponseMessage response)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var header in response.Headers)
        {
            headers[header.Key] = string.Join(", ", header.Value);
        }
        if (response.Content is not null)
        {
            foreach (var header in response.Content.Headers)
            {
                headers[header.Key] = string.Join(", ", header.Value);
            }
        }
        return headers;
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
            // 清理失败不覆盖原始结果/异常
        }
    }

    public async Task<CloudHttpResponse> RequestAsync(
        string method,
        string url,
        IReadOnlyDictionary<string, string>? headers = null,
        byte[]? body = null,
        CancellationToken ct = default)
    {
        ThrowIfDisposed();
        if (string.IsNullOrWhiteSpace(method))
        {
            throw new ArgumentException("method 不能为空", nameof(method));
        }
        if (string.IsNullOrWhiteSpace(url))
        {
            throw new ArgumentException("url 不能为空", nameof(url));
        }

        var verb = method.Trim().ToUpperInvariant();

        try
        {
            using var request = new HttpRequestMessage(new HttpMethod(verb), url);
            if (body is not null)
            {
                request.Content = new ByteArrayContent(body);
            }
            ApplyHeaders(request, headers);
            using var response = await _client
                .SendAsync(request, HttpCompletionOption.ResponseContentRead, ct)
                .ConfigureAwait(false);
            var payload = response.Content is null
                ? Array.Empty<byte>()
                : await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            return new CloudHttpResponse((int)response.StatusCode, payload, CollectHeaders(response));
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

    public async Task<CloudDownloadResult> DownloadToFileAsync(
        string url,
        string destinationPath,
        IReadOnlyDictionary<string, string>? headers = null,
        long maxBytes = 100 * 1024 * 1024,
        CancellationToken ct = default)
    {
        ThrowIfDisposed();
        if (string.IsNullOrWhiteSpace(url))
        {
            throw new ArgumentException("url 不能为空", nameof(url));
        }
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new ArgumentException("url 必须是 http(s) 绝对地址", nameof(url));
        }
        if (maxBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxBytes), "maxBytes 必须 > 0");
        }
        if (string.IsNullOrWhiteSpace(destinationPath))
        {
            throw new ArgumentException("destinationPath 不能为空", nameof(destinationPath));
        }

        var fullDestination = Path.GetFullPath(destinationPath);
        var directory = Path.GetDirectoryName(fullDestination);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }
        // 传进来的是临时路径，一般不存在；若存在先删以便干净写
        TryDeleteFile(destinationPath);

        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        ApplyHeaders(request, headers);

        HttpResponseMessage response;
        try
        {
            response = await _client
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            TryDeleteFile(destinationPath);
            throw;
        }
        catch (Exception ex)
        {
            TryDeleteFile(destinationPath);
            throw new CloudException($"网络失败：{ex.Message}", retryable: true, innerException: ex);
        }

        using (response)
        {
            var status = (int)response.StatusCode;
            if (status < 200 || status > 299)
            {
                // 3xx 不跟随；错误体最多读 16KB，不创建/留下目标文件
                var errorBody = await ReadErrorBodyAsync(response, ct).ConfigureAwait(false);
                return new CloudDownloadResult(status, 0, errorBody);
            }

            var contentLength = response.Content?.Headers.ContentLength;
            if (contentLength.HasValue && contentLength.Value > maxBytes)
            {
                TryDeleteFile(destinationPath);
                throw new CloudException(
                    $"下载文件超过上限（{contentLength.Value} 字节 > {maxBytes}）",
                    status: 413,
                    code: "DOWNLOAD_TOO_LARGE",
                    retryable: false);
            }

            long total = 0;
            try
            {
                await using var stream = await response.Content!.ReadAsStreamAsync(ct).ConfigureAwait(false);
                await using var output = new FileStream(
                    destinationPath,
                    FileMode.Create,
                    FileAccess.Write,
                    FileShare.None,
                    StreamBufferSize,
                    FileOptions.Asynchronous | FileOptions.SequentialScan);
                var buffer = new byte[StreamBufferSize];
                int read;
                while ((read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false)) > 0)
                {
                    total += read;
                    if (total > maxBytes)
                    {
                        // 边读边计数，超限立即停止读取并让外层清理半成品
                        throw new CloudException(
                            $"下载文件超过上限（{total} 字节 > {maxBytes}）",
                            status: 413,
                            code: "DOWNLOAD_TOO_LARGE",
                            retryable: false);
                    }
                    await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                }
                await output.FlushAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                TryDeleteFile(destinationPath);
                throw;
            }
            catch (CloudException)
            {
                TryDeleteFile(destinationPath);
                throw;
            }
            catch (Exception ex)
            {
                TryDeleteFile(destinationPath);
                throw new CloudException($"网络失败：{ex.Message}", retryable: true, innerException: ex);
            }

            return new CloudDownloadResult(status, total);
        }
    }

    private static async Task<string> ReadErrorBodyAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            if (response.Content is null)
            {
                return "";
            }
            await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            var buffer = new byte[MaxErrorBodyBytes];
            var total = 0;
            while (total < buffer.Length)
            {
                var read = await stream
                    .ReadAsync(buffer.AsMemory(total, buffer.Length - total), ct)
                    .ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }
                total += read;
            }
            return Encoding.UTF8.GetString(buffer, 0, total);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return "";
        }
    }

    /// <summary>幂等释放 HttpClient 与底层 handler。</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        try
        {
            _client.Dispose();
        }
        catch
        {
            // 吞掉释放异常，避免影响调用方关闭流程
        }
    }
}
