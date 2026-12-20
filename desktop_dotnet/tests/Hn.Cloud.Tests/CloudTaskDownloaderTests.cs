using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Hn.Cloud.Tests;

public class CloudTaskDownloaderTests
{
    private sealed class ScriptedHandler : HttpMessageHandler
    {
        public Queue<Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>> Script { get; } = new();
        public List<string> Urls { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Urls.Add(request.RequestUri!.AbsoluteUri);
            if (Script.Count == 0)
            {
                throw new InvalidOperationException("unexpected HTTP request (cache hit should skip network)");
            }

            return Script.Dequeue()(request, cancellationToken);
        }

        public static Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> Bytes(byte[] bytes) =>
            (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) });

        public static Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> Status(HttpStatusCode code) =>
            (_, _) => Task.FromResult(new HttpResponseMessage(code) { Content = new StringContent("error") });

        public static Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> Throw(Exception exception) =>
            (_, _) => Task.FromException<HttpResponseMessage>(exception);
    }

    private static string Md5Hex(byte[] bytes) => Convert.ToHexString(MD5.HashData(bytes)).ToLowerInvariant();

    private static CloudPrintTask MakeTask(int id, string fileName, string md5 = "", string? url = "https://cloud.example.test/file") 
    {
        var json = new JsonObject
        {
            ["task_id"] = id,
            ["file_name"] = fileName,
            ["source_md5"] = md5,
            ["source"] = "wechat",
        };
        if (url is not null) json["download_url"] = url;
        Assert.True(CloudPrintTaskParser.TryParse(json, out var task));
        return task!;
    }

    private static string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hn-download-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void Cleanup(string dir)
    {
        try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
    }

    private static CloudTaskDownloader MakeDownloader(ScriptedHandler handler, CloudFileDownloadStore store, List<TimeSpan>? delays = null, int attempts = 3) =>
        new(new HttpClient(handler), store, maxNetAttempts: attempts,
            backoff: new[] { TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2) },
            delay: (d, _) => { delays?.Add(d); return Task.CompletedTask; });

    [Fact]
    public async Task Download_verifies_md5_stores_shared_cache_and_task_owned_copy()
    {
        var dir = TempDir();
        try
        {
            var store = new CloudFileDownloadStore(Path.Combine(dir, "pdf_cache"), Path.Combine(dir, "file_cache"));
            var bytes = Encoding.UTF8.GetBytes("TEST-CLOUD-FILE-CONTENT");
            var md5 = Md5Hex(bytes);
            var task = MakeTask(7, "TEST-报告.pdf", md5);
            var handler = new ScriptedHandler();
            handler.Script.Enqueue(ScriptedHandler.Bytes(bytes));
            var downloader = MakeDownloader(handler, store);

            var result = await downloader.DownloadAsync(task);

            Assert.True(result.Success, result.Error);
            Assert.False(result.FromCache);
            Assert.Equal(md5, result.SourceMd5);
            Assert.NotNull(result.LocalPath);
            Assert.StartsWith(store.StagingRoot, result.LocalPath);
            Assert.Equal("TEST-报告.pdf", Path.GetFileName(result.LocalPath));
            Assert.Equal(bytes, await File.ReadAllBytesAsync(result.LocalPath!));
            var cachePath = Path.Combine(store.CacheDirectory, md5 + ".pdf");
            Assert.True(File.Exists(cachePath));
            Assert.Equal(bytes, await File.ReadAllBytesAsync(cachePath));
            Assert.Single(handler.Urls);
            Assert.Equal("https://cloud.example.test/file", handler.Urls[0]);
            Assert.Empty(Directory.GetFiles(store.StagingRoot, "*.tmp", SearchOption.AllDirectories));
        }
        finally
        {
            Cleanup(dir);
        }
    }

    [Fact]
    public async Task Cache_hit_skips_network_and_materializes_independent_task_copy_but_docx_is_isolated()
    {
        var dir = TempDir();
        try
        {
            var store = new CloudFileDownloadStore(Path.Combine(dir, "pdf_cache"), Path.Combine(dir, "file_cache"));
            var cachedBytes = Encoding.UTF8.GetBytes("TEST-CACHED-PDF");
            var md5 = Md5Hex(cachedBytes);
            Directory.CreateDirectory(store.CacheDirectory);
            var cachePath = Path.Combine(store.CacheDirectory, md5 + ".pdf");
            await File.WriteAllBytesAsync(cachePath, cachedBytes);
            var handler = new ScriptedHandler();
            var downloader = MakeDownloader(handler, store);
            var result = await downloader.DownloadAsync(MakeTask(8, "TEST-缓存.pdf", md5));

            Assert.True(result.Success, result.Error);
            Assert.True(result.FromCache);
            Assert.Empty(handler.Urls);
            Assert.NotNull(result.LocalPath);
            Assert.StartsWith(Path.Combine(store.StagingRoot, "cloud_8"), result.LocalPath);
            Assert.Equal(cachedBytes, await File.ReadAllBytesAsync(result.LocalPath!));
            await File.WriteAllTextAsync(result.LocalPath!, "task copy changed");
            Assert.Equal(cachedBytes, await File.ReadAllBytesAsync(cachePath)); // 共享缓存不受任务副本影响

            var docxBytes = Encoding.UTF8.GetBytes("TEST-DOCX-NEW");
            var docxMd5 = Md5Hex(docxBytes);
            const string oldDocxContent = "OLD-DOCX";
            var oldDocx = Encoding.UTF8.GetBytes(oldDocxContent);
            await File.WriteAllBytesAsync(Path.Combine(store.CacheDirectory, docxMd5 + ".docx"), oldDocx);
            handler.Script.Enqueue(ScriptedHandler.Bytes(docxBytes));
            var docxTask = MakeTask(9, "TEST-合同.docx", docxMd5);
            var docxResult = await downloader.DownloadAsync(docxTask);
            Assert.True(docxResult.Success, docxResult.Error);
            Assert.False(docxResult.FromCache); // .docx 不命中缓存（转换引擎隔离）
            Assert.Single(handler.Urls);
            Assert.Equal(docxMd5, docxResult.SourceMd5);
            Assert.Equal(docxBytes, await File.ReadAllBytesAsync(docxResult.LocalPath!));
        }
        finally
        {
            Cleanup(dir);
        }
    }

    [Fact]
    public async Task Md5_mismatch_retries_once_then_fails_and_leaves_no_partial_or_cached_files()
    {
        var dir = TempDir();
        try
        {
            var store = new CloudFileDownloadStore(Path.Combine(dir, "pdf_cache"), Path.Combine(dir, "file_cache"));
            var expected = Md5Hex(Encoding.UTF8.GetBytes("TEST-GOOD-CONTENT"));
            var handler = new ScriptedHandler();
            handler.Script.Enqueue(ScriptedHandler.Bytes(Encoding.UTF8.GetBytes("TEST-BAD-1")));
            handler.Script.Enqueue(ScriptedHandler.Bytes(Encoding.UTF8.GetBytes("TEST-BAD-2")));
            var downloader = MakeDownloader(handler, store);

            var result = await downloader.DownloadAsync(MakeTask(7, "TEST-坏文件.pdf", expected));

            Assert.False(result.Success);
            Assert.Contains("MD5 校验失败", result.Error);
            Assert.Contains("重试后仍不一致", result.Error);
            Assert.Equal(2, handler.Urls.Count);
            Assert.Empty(Directory.GetFiles(store.StagingRoot, "*", SearchOption.AllDirectories));
            Assert.True(!Directory.Exists(store.CacheDirectory)
                || Directory.GetFiles(store.CacheDirectory, "*", SearchOption.AllDirectories).Length == 0);
        }
        finally
        {
            Cleanup(dir);
        }
    }

    [Fact]
    public async Task Md5_mismatch_then_good_retry_succeeds()
    {
        var dir = TempDir();
        try
        {
            var store = new CloudFileDownloadStore(Path.Combine(dir, "pdf_cache"), Path.Combine(dir, "file_cache"));
            var good = Encoding.UTF8.GetBytes("TEST-GOOD-CONTENT");
            var md5 = Md5Hex(good);
            var handler = new ScriptedHandler();
            handler.Script.Enqueue(ScriptedHandler.Bytes(Encoding.UTF8.GetBytes("TEST-BAD")));
            handler.Script.Enqueue(ScriptedHandler.Bytes(good));
            var downloader = MakeDownloader(handler, store);

            var result = await downloader.DownloadAsync(MakeTask(7, "TEST-恢复.pdf", md5));

            Assert.True(result.Success, result.Error);
            Assert.Equal(md5, result.SourceMd5);
            Assert.Equal(2, handler.Urls.Count);
            Assert.Equal(good, await File.ReadAllBytesAsync(result.LocalPath!));
            Assert.True(File.Exists(Path.Combine(store.CacheDirectory, md5 + ".pdf")));
        }
        finally
        {
            Cleanup(dir);
        }
    }

    [Fact]
    public async Task Transient_503_and_network_exception_retry_with_backoff_then_succeed()
    {
        var dir = TempDir();
        try
        {
            var store = new CloudFileDownloadStore(Path.Combine(dir, "pdf_cache"), Path.Combine(dir, "file_cache"));
            var good = Encoding.UTF8.GetBytes("TEST-RETRY-CONTENT");
            var md5 = Md5Hex(good);
            var handler = new ScriptedHandler();
            handler.Script.Enqueue(ScriptedHandler.Status(HttpStatusCode.ServiceUnavailable));
            handler.Script.Enqueue(ScriptedHandler.Throw(new HttpRequestException("connection reset")));
            handler.Script.Enqueue(ScriptedHandler.Bytes(good));
            var delays = new List<TimeSpan>();
            var downloader = MakeDownloader(handler, store, delays);

            var result = await downloader.DownloadAsync(MakeTask(7, "TEST-瞬时.pdf", md5));

            Assert.True(result.Success, result.Error);
            Assert.Equal(3, handler.Urls.Count);
            Assert.Equal(new[] { TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2) }, delays.ToArray());
            Assert.Equal(good, await File.ReadAllBytesAsync(result.LocalPath!));
        }
        finally
        {
            Cleanup(dir);
        }
    }

    [Fact]
    public async Task Retries_exhaust_on_5xx_but_404_is_not_retried()
    {
        var dir = TempDir();
        try
        {
            var store = new CloudFileDownloadStore(Path.Combine(dir, "pdf_cache"), Path.Combine(dir, "file_cache"));
            var handler = new ScriptedHandler();
            handler.Script.Enqueue(ScriptedHandler.Status(HttpStatusCode.InternalServerError));
            handler.Script.Enqueue(ScriptedHandler.Status(HttpStatusCode.InternalServerError));
            handler.Script.Enqueue(ScriptedHandler.Status(HttpStatusCode.InternalServerError));
            var delays = new List<TimeSpan>();
            var downloader = MakeDownloader(handler, store, delays);
            var failed = await downloader.DownloadAsync(MakeTask(7, "TEST-500.pdf"));
            Assert.False(failed.Success);
            Assert.Contains("HTTP 500", failed.Error);
            Assert.Equal(3, handler.Urls.Count);
            Assert.Equal(2, delays.Count);
            Assert.Empty(Directory.GetFiles(store.StagingRoot, "*", SearchOption.AllDirectories));

            var handler404 = new ScriptedHandler();
            handler404.Script.Enqueue(ScriptedHandler.Status(HttpStatusCode.NotFound));
            var delays404 = new List<TimeSpan>();
            var notFound = await MakeDownloader(handler404, store, delays404).DownloadAsync(MakeTask(8, "TEST-404.pdf"));
            Assert.False(notFound.Success);
            Assert.Contains("HTTP 404", notFound.Error);
            Assert.Single(handler404.Urls);
            Assert.Empty(delays404);
        }
        finally
        {
            Cleanup(dir);
        }
    }

    [Fact]
    public async Task Invalid_or_missing_url_fails_without_network_and_filename_is_sanitized_into_task_directory()
    {
        var dir = TempDir();
        try
        {
            var store = new CloudFileDownloadStore(Path.Combine(dir, "pdf_cache"), Path.Combine(dir, "file_cache"));
            var handler = new ScriptedHandler();
            var downloader = MakeDownloader(handler, store);

            var missing = await downloader.DownloadAsync(MakeTask(7, "TEST.pdf", url: null));
            Assert.False(missing.Success);
            Assert.Contains("缺少下载链接", missing.Error);
            var ftp = await downloader.DownloadAsync(MakeTask(7, "TEST.pdf", url: "ftp://cloud.example.test/file"));
            Assert.False(ftp.Success);
            Assert.Contains("http/https", ftp.Error);
            Assert.Empty(handler.Urls);

            var bytes = Encoding.UTF8.GetBytes("TEST-PATH-SAFE");
            handler.Script.Enqueue(ScriptedHandler.Bytes(bytes));
            var result = await downloader.DownloadAsync(MakeTask(9, "../../TEST-报告?.pdf"));
            Assert.True(result.Success, result.Error);
            var expectedDir = Path.Combine(store.StagingRoot, "cloud_9");
            Assert.Equal(expectedDir, Path.GetDirectoryName(result.LocalPath));
            var name = Path.GetFileName(result.LocalPath!);
            Assert.DoesNotContain("?", name);
            Assert.DoesNotContain("..", name);
            Assert.EndsWith(".pdf", name);
            Assert.Equal(bytes, await File.ReadAllBytesAsync(result.LocalPath!));
        }
        finally
        {
            Cleanup(dir);
        }
    }

    [Fact]
    public async Task Pre_cancelled_token_throws_without_network_or_files()
    {
        var dir = TempDir();
        try
        {
            var store = new CloudFileDownloadStore(Path.Combine(dir, "pdf_cache"), Path.Combine(dir, "file_cache"));
            var handler = new ScriptedHandler();
            var downloader = MakeDownloader(handler, store);
            using var cts = new CancellationTokenSource();
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => downloader.DownloadAsync(MakeTask(7, "TEST-CANCEL.pdf"), cts.Token));
            Assert.Empty(handler.Urls);
            Assert.False(Directory.Exists(store.StagingRoot));
        }
        finally
        {
            Cleanup(dir);
        }
    }
}
