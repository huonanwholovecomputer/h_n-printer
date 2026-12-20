using System.Net;
using System.Net.Http;
using System.Security.Cryptography;

namespace Hn.Cloud;

public sealed record CloudDownloadResult(bool Success, string? LocalPath, string? SourceMd5, bool FromCache, string? Error);

/// <summary>
/// 云端下载文件缓存与任务自持副本：
///   · 共享下载缓存按 (source_md5, 扩展名) 存 `<cacheDir>/<md5><ext>`；
///   · 任务自持副本在 `<stagingRoot>/cloud_<taskId>/<安全文件名>`（文件名净化、防路径穿越）；
///   · 缓存命中时复制到任务目录（复制失败才回退共享缓存本体），任务取消/清理共享缓存不影响已挂任务；
///   · MD5 必须 32 位十六进制才用于路径（防服务端 source_md5 路径注入）。
/// </summary>
public sealed class CloudFileDownloadStore
{
    public CloudFileDownloadStore(string cacheDirectory, string stagingRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(cacheDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(stagingRoot);
        CacheDirectory = System.IO.Path.GetFullPath(cacheDirectory);
        StagingRoot = System.IO.Path.GetFullPath(stagingRoot);
    }

    public string CacheDirectory { get; }
    public string StagingRoot { get; }

    public static bool IsMd5Hex(string? value) =>
        value is { Length: 32 } && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f' or >= 'A' and <= 'F');

    public static string ExtensionFor(string? fileName)
    {
        var ext = System.IO.Path.GetExtension(fileName ?? string.Empty).ToLowerInvariant();
        if (ext.Length is < 2 or > 12 || ext.Skip(1).Any(c => !char.IsLetterOrDigit(c)))
        {
            return ".dat";
        }

        return ext;
    }

    public string? TryGetCached(string? sourceMd5, string? fileName)
    {
        if (!IsMd5Hex(sourceMd5))
        {
            return null;
        }

        var path = System.IO.Path.Combine(CacheDirectory, sourceMd5!.ToLowerInvariant() + ExtensionFor(fileName));
        return File.Exists(path) && new FileInfo(path).Length > 0 ? path : null;
    }

    public string CachePathFor(string sourceMd5, string? fileName)
    {
        if (!IsMd5Hex(sourceMd5))
        {
            throw new ArgumentException("MD5 必须是 32 位十六进制", nameof(sourceMd5));
        }

        return System.IO.Path.Combine(CacheDirectory, sourceMd5.ToLowerInvariant() + ExtensionFor(fileName));
    }

    public string TaskPathFor(int taskId, string? fileName)
    {
        if (taskId <= 0) throw new ArgumentOutOfRangeException(nameof(taskId));
        return System.IO.Path.Combine(StagingRoot, "cloud_" + taskId, SanitizeFileName(fileName, taskId));
    }

    /// <summary>把共享缓存复制为任务自持副本（同目录 tmp→原子替换）；复制失败返回 null（调用方可回退缓存本体）。</summary>
    public string? Materialize(string cachedPath, int taskId, string? fileName)
    {
        if (!File.Exists(cachedPath))
        {
            return null;
        }

        var finalPath = TaskPathFor(taskId, fileName);
        var dir = System.IO.Path.GetDirectoryName(finalPath)!;
        Directory.CreateDirectory(dir);
        var tmp = System.IO.Path.Combine(dir, ".materialize-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            File.Copy(cachedPath, tmp, overwrite: true);
            File.Move(tmp, finalPath, overwrite: true);
            return finalPath;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch (IOException) { }
            return null;
        }
    }

    /// <summary>把任务副本写入共享缓存（同目录 tmp→原子替换；已存在则不覆盖）。</summary>
    public string StoreToCache(string sourcePath, string sourceMd5, string? fileName)
    {
        var dest = CachePathFor(sourceMd5, fileName);
        if (File.Exists(dest) && new FileInfo(dest).Length > 0)
        {
            return dest;
        }

        Directory.CreateDirectory(CacheDirectory);
        var tmp = System.IO.Path.Combine(CacheDirectory, ".cache-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            File.Copy(sourcePath, tmp, overwrite: true);
            File.Move(tmp, dest, overwrite: true);
            return dest;
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch (IOException) { }
        }
    }

    public static string SanitizeFileName(string? fileName, int taskId)
    {
        var raw = System.IO.Path.GetFileName((fileName ?? string.Empty).Replace('\\', '/'));
        var invalid = System.IO.Path.GetInvalidFileNameChars();
        var chars = raw.Select(c => invalid.Contains(c) || c is '\r' or '\n' or '\t' ? '_' : c).ToArray();
        var clean = new string(chars).Trim().TrimEnd('.', ' ');
        if (string.IsNullOrWhiteSpace(clean))
        {
            clean = "cloud_task_" + taskId + ".dat";
        }

        if (clean.Length > 180)
        {
            var ext = System.IO.Path.GetExtension(clean);
            var stem = System.IO.Path.GetFileNameWithoutExtension(clean);
            var keep = Math.Max(1, 180 - ext.Length);
            clean = stem.Length > keep ? stem[..keep] + ext : clean;
        }

        return clean;
    }
}

/// <summary>
/// 云端任务文件下载器（对齐 Python CloudClient._download_file_inner/_download_with_retry）：
///   · source_md5 + 非 .doc/.docx（引擎隔离扩展名）命中共享缓存 → 跳过下载，复制成任务自持副本；
///   · 下载到任务暂存目录临时文件，边下边算 MD5；声明 MD5 不符删半截重下一次，仍不符失败；
///   · 瞬时网络/5xx/408/429 按 1s/3s/6s 退避最多 3 次尝试；4xx 业务拒绝不重试；用户取消立即抛；
///   · 成功后把文件落为任务自持副本，并把原始文件按 (md5, ext) 存入共享缓存；失败清所有残留。
/// </summary>
public sealed class CloudTaskDownloader
{
    private static readonly HashSet<string> EngineIsolatedExts = new(StringComparer.OrdinalIgnoreCase) { ".doc", ".docx" };
    private static readonly TimeSpan[] DefaultBackoff = { TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(6) };
    private readonly HttpClient _http;
    private readonly CloudFileDownloadStore _store;
    private readonly int _maxNetAttempts;
    private readonly IReadOnlyList<TimeSpan> _backoff;
    private readonly Func<TimeSpan, CancellationToken, Task>? _delay;

    public CloudTaskDownloader(
        HttpClient http,
        CloudFileDownloadStore store,
        int maxNetAttempts = 3,
        IReadOnlyList<TimeSpan>? backoff = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        _http = http ?? throw new ArgumentNullException(nameof(http));
        _store = store ?? throw new ArgumentNullException(nameof(store));
        if (maxNetAttempts <= 0) throw new ArgumentOutOfRangeException(nameof(maxNetAttempts));
        _maxNetAttempts = maxNetAttempts;
        _backoff = backoff ?? DefaultBackoff;
        if (_backoff.Count == 0) throw new ArgumentException("退避表不能为空", nameof(backoff));
        _delay = delay;
    }

    public async Task<CloudDownloadResult> DownloadAsync(CloudPrintTask task, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(task);
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(task.DownloadUrl))
        {
            return new CloudDownloadResult(false, null, task.SourceMd5, false, "缺少下载链接");
        }

        if (!Uri.TryCreate(task.DownloadUrl, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return new CloudDownloadResult(false, null, task.SourceMd5, false, "下载链接不是 http/https 绝对地址");
        }

        if (task.TaskId <= 0)
        {
            return new CloudDownloadResult(false, null, task.SourceMd5, false, "task_id 无效");
        }

        var ext = Path.GetExtension(task.FileName ?? string.Empty).ToLowerInvariant();
        var cacheAllowed = !EngineIsolatedExts.Contains(ext);
        if (cacheAllowed && CloudFileDownloadStore.IsMd5Hex(task.SourceMd5))
        {
            var cached = _store.TryGetCached(task.SourceMd5, task.FileName);
            if (cached is not null)
            {
                var owned = _store.Materialize(cached, task.TaskId, task.FileName);
                return owned is not null
                    ? new CloudDownloadResult(true, owned, task.SourceMd5!.ToLowerInvariant(), true, null)
                    : new CloudDownloadResult(true, cached, task.SourceMd5!.ToLowerInvariant(), true, null);
            }
        }

        var finalPath = _store.TaskPathFor(task.TaskId, task.FileName);
        var dir = Path.GetDirectoryName(finalPath)!;
        Directory.CreateDirectory(dir);
        var md5Tries = 0;
        var netTries = 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var tempPath = Path.Combine(dir, ".download-" + Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                using var response = await _http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    var code = (int)response.StatusCode;
                    var transient = code >= 500 || code is 408 or 429;
                    throw new DownloadAttemptException($"HTTP 下载失败：HTTP {code}", transient, null);
                }

                byte[] hash;
                using (var source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
                using (var target = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, useAsync: true))
                using (var md5 = MD5.Create())
                {
                    var buffer = new byte[65536];
                    int read;
                    while ((read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                    {
                        await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                        md5.TransformBlock(buffer, 0, read, buffer, 0);
                    }

                    md5.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                    hash = md5.Hash!;
                }

                var actualMd5 = Convert.ToHexString(hash).ToLowerInvariant();
                if (!string.IsNullOrWhiteSpace(task.SourceMd5)
                    && !actualMd5.Equals(task.SourceMd5.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    try { File.Delete(tempPath); } catch (IOException) { }
                    md5Tries++;
                    if (md5Tries >= 2)
                    {
                        return new CloudDownloadResult(false, null, actualMd5,
                            false, $"MD5 校验失败：期望 {task.SourceMd5}，实际 {actualMd5}（重试后仍不一致）");
                    }

                    continue;
                }

                File.Move(tempPath, finalPath, overwrite: true);
                if (cacheAllowed)
                {
                    try
                    {
                        _store.StoreToCache(finalPath, actualMd5, task.FileName);
                    }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                    {
                        // 写共享缓存失败不否决已落盘的任务副本。
                    }
                }

                return new CloudDownloadResult(true, finalPath, actualMd5, false, null);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                Purge(tempPath);
                throw;
            }
            catch (Exception exception) when (exception is DownloadAttemptException or HttpRequestException or IOException or TaskCanceledException)
            {
                Purge(tempPath);
                var transient = exception switch
                {
                    DownloadAttemptException attempt => attempt.Transient,
                    HttpRequestException http => http.StatusCode is null || (int)http.StatusCode >= 500 || http.StatusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests,
                    TaskCanceledException => true,
                    IOException => true,
                    _ => false,
                };
                if (transient && netTries < _maxNetAttempts - 1)
                {
                    var delay = _backoff[Math.Min(netTries, _backoff.Count - 1)];
                    netTries++;
                    if (delay > TimeSpan.Zero)
                    {
                        if (_delay is not null)
                        {
                            await _delay(delay, cancellationToken).ConfigureAwait(false);
                        }
                        else
                        {
                            await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                        }
                    }

                    continue;
                }

                return new CloudDownloadResult(false, null, task.SourceMd5, false, exception.Message);
            }
        }
    }

    private static void Purge(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    private sealed class DownloadAttemptException : Exception
    {
        public bool Transient { get; }
        public DownloadAttemptException(string message, bool transient, Exception? inner) : base(message, inner) => Transient = transient;
    }
}
