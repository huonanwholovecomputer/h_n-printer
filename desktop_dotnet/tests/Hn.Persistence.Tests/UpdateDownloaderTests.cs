using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;

namespace Hn.Persistence.Tests;

public class UpdateDownloaderTests
{
    private const string PublicKey = "CIwAsHEcYc9fuYCc2fh9f5i6ZaXAtM5vo4XPcEJb1AM=";
    private const string Signature = "EXqdovUGZ6E4urEYp1DlBbhmcjWYMW8/M2Xu0J5sp+3CzuDiwMbOH25usuKGXr0RwdDrbgKON49ZaaXAq2psAg==";
    private const string SignedManifestJson = "{\"version\":\"9.9.9\",\"url\":\"https://hn-space.cn/updates/h_n-printer_setup_9.9.9.exe\",\"sha256\":\"abababababababababababababababababababababababababababababababab\",\"notes\":\"中文说明 & <test>\",\"nested\":{\"b\":1,\"a\":[true,\"x\"]},\"sig_algo\":\"ed25519\",\"sig\":\"" + Signature + "\"}";

    private sealed class Handler : HttpMessageHandler
    {
        public Queue<Func<HttpRequestMessage, HttpResponseMessage>> Responses { get; } = new();
        public List<string> Urls { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Urls.Add(request.RequestUri!.AbsoluteUri);
            if (Responses.Count == 0) throw new InvalidOperationException("no scripted response");
            return Task.FromResult(Responses.Dequeue()(request));
        }
    }

    private static HttpResponseMessage Redirect(string location)
    {
        var response = new HttpResponseMessage(HttpStatusCode.Found);
        response.Headers.Location = new Uri(location, UriKind.RelativeOrAbsolute);
        return response;
    }

    private static HttpResponseMessage Text(string text, HttpStatusCode code = HttpStatusCode.OK) =>
        new(code) { Content = new StringContent(text, Encoding.UTF8, "application/json") };

    private static string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hn-update-dl-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    [Fact]
    public async Task Fetcher_validates_signed_manifest_reports_http_errors_and_rejects_bad_signature()
    {
        var handler = new Handler();
        handler.Responses.Enqueue(_ => Text(SignedManifestJson));
        handler.Responses.Enqueue(_ => Text("error", HttpStatusCode.InternalServerError));
        handler.Responses.Enqueue(_ => Text(SignedManifestJson.Replace("中文说明", "被篡改")));
        var fetcher = new UpdateManifestFetcher(new HttpClient(handler), PublicKey);

        var ok = await fetcher.FetchAsync();
        Assert.True(ok.Success, ok.Error);
        Assert.Equal("9.9.9", ok.Manifest!.Version);
        Assert.Equal("https://hn-space.cn/updates/update.json", handler.Urls[0]);

        var serverError = await fetcher.FetchAsync();
        Assert.False(serverError.Success);
        Assert.Contains("HTTP 500", serverError.Error);

        var tampered = await fetcher.FetchAsync();
        Assert.False(tampered.Success);
        Assert.Contains("签名校验失败", tampered.Error);
    }

    [Fact]
    public async Task Fetcher_follows_only_whitelisted_redirects_revalidating_each_hop_and_limits_count()
    {
        var handler = new Handler();
        handler.Responses.Enqueue(_ => Redirect("https://hn-printer-updates-1324480550.cos.ap-guangzhou.myqcloud.com/update.json"));
        handler.Responses.Enqueue(_ => Text(SignedManifestJson));
        var fetcher = new UpdateManifestFetcher(new HttpClient(handler), PublicKey);
        var ok = await fetcher.FetchAsync();
        Assert.True(ok.Success, ok.Error);
        Assert.Equal(2, handler.Urls.Count);
        Assert.Equal("https://hn-printer-updates-1324480550.cos.ap-guangzhou.myqcloud.com/update.json", handler.Urls[1]);

        foreach (var bad in new[]
        {
            "https://evil.example/update.json",
            "http://hn-space.cn/update.json",
            "https://hn-space.cn:8443/update.json",
        })
        {
            var rejectHandler = new Handler();
            rejectHandler.Responses.Enqueue(_ => Redirect(bad));
            var result = await new UpdateManifestFetcher(new HttpClient(rejectHandler), PublicKey).FetchAsync();
            Assert.False(result.Success);
            Assert.Contains("重定向目标被拒绝", result.Error);
            Assert.Single(rejectHandler.Urls);
        }

        var loop = new Handler();
        for (var i = 0; i < 4; i++) loop.Responses.Enqueue(_ => Redirect("https://hn-space.cn/updates/update.json"));
        loop.Responses.Enqueue(_ => Text(SignedManifestJson));
        var tooMany = await new UpdateManifestFetcher(new HttpClient(loop), PublicKey).FetchAsync();
        Assert.False(tooMany.Success);
        Assert.Contains("重定向次数超过上限", tooMany.Error);
        Assert.Equal(4, loop.Urls.Count);
    }

    [Fact]
    public async Task Fetcher_rejects_oversize_manifest_and_invalid_url()
    {
        var handler = new Handler();
        handler.Responses.Enqueue(_ => Text("{\"pad\":\"" + new string('x', UpdateManifestValidator.MaxManifestBytes) + "\"}"));
        var fetcher = new UpdateManifestFetcher(new HttpClient(handler), PublicKey);
        var oversize = await fetcher.FetchAsync();
        Assert.False(oversize.Success);
        Assert.Contains("512KB", oversize.Error);

        var badUrl = await fetcher.FetchAsync("http://hn-space.cn/updates/update.json");
        Assert.False(badUrl.Success);
        Assert.Single(handler.Urls);
    }

    [Fact]
    public async Task Downloader_follows_redirects_verifies_hash_streams_to_part_then_replaces_and_cleans_on_failure()
    {
        var dir = TempDir();
        try
        {
            var data = Encoding.UTF8.GetBytes("TEST-INSTALLER-PAYLOAD-0123456789");
            var sha = Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
            var md5 = Convert.ToHexString(MD5.HashData(data)).ToLowerInvariant();
            var dest = Path.Combine(dir, "ready", "setup.exe");
            var handler = new Handler();
            handler.Responses.Enqueue(_ => Redirect("https://hn-printer-updates-1324480550.cos.ap-guangzhou.myqcloud.com/setup.exe"));
            handler.Responses.Enqueue(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(data) });
            var downloader = new UpdatePackageDownloader(new HttpClient(handler));

            var path = await downloader.DownloadAsync("https://hn-space.cn/updates/setup.exe", "sha256", sha.ToUpperInvariant(), dest);
            Assert.Equal(dest, path);
            Assert.Equal(data, await File.ReadAllBytesAsync(dest));
            Assert.False(File.Exists(dest + ".part"));
            Assert.Equal(2, handler.Urls.Count);
            Assert.Equal("https://hn-printer-updates-1324480550.cos.ap-guangzhou.myqcloud.com/setup.exe", handler.Urls[1]);

            var md5Dest = Path.Combine(dir, "ready", "setup-md5.exe");
            handler.Responses.Enqueue(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(data) });
            Assert.Equal(md5Dest, await downloader.DownloadAsync("https://hn-space.cn/updates/setup.exe", "md5", md5, md5Dest));

            var mismatchDest = Path.Combine(dir, "ready", "bad.exe");
            handler.Responses.Enqueue(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(data) });
            var mismatch = await Assert.ThrowsAsync<UpdateManifestException>(() =>
                downloader.DownloadAsync("https://hn-space.cn/updates/setup.exe", "sha256", new string('0', 64), mismatchDest));
            Assert.Contains("哈希校验失败", mismatch.Message);
            Assert.False(File.Exists(mismatchDest));
            Assert.False(File.Exists(mismatchDest + ".part"));

            handler.Responses.Enqueue(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
            var notFound = await Assert.ThrowsAsync<UpdateManifestException>(() =>
                downloader.DownloadAsync("https://hn-space.cn/updates/setup.exe", "sha256", sha, Path.Combine(dir, "ready", "missing.exe")));
            Assert.Contains("HTTP 404", notFound.Message);
            Assert.False(File.Exists(Path.Combine(dir, "ready", "missing.exe.part")));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task Downloader_rejects_bad_redirects_inputs_and_unsupported_algorithms_before_or_during_fetch()
    {
        var dir = TempDir();
        try
        {
            var sha = new string('a', 64);
            var dest = Path.Combine(dir, "setup.exe");
            var handler = new Handler();
            handler.Responses.Enqueue(_ => Redirect("https://evil.example/setup.exe"));
            var downloader = new UpdatePackageDownloader(new HttpClient(handler));
            var rejected = await Assert.ThrowsAsync<UpdateManifestException>(() =>
                downloader.DownloadAsync("https://hn-space.cn/setup.exe", "sha256", sha, dest));
            Assert.Contains("host 不在白名单", rejected.Message);
            Assert.Single(handler.Urls);

            handler.Responses.Enqueue(_ => Redirect("http://hn-space.cn/setup.exe"));
            var downgrade = await Assert.ThrowsAsync<UpdateManifestException>(() =>
                downloader.DownloadAsync("https://hn-space.cn/setup.exe", "sha256", sha, dest));
            Assert.Contains("非 HTTPS", downgrade.Message);
            Assert.False(File.Exists(dest + ".part"));

            foreach (var action in new Func<Task>[]
            {
                () => downloader.DownloadAsync("https://hn-space.cn/setup.exe", "sha1", sha, dest),
                () => downloader.DownloadAsync("https://hn-space.cn/setup.exe", "sha256", "not-hex", dest),
                () => downloader.DownloadAsync("https://evil.example/setup.exe", "sha256", sha, dest),
            })
            {
                await Assert.ThrowsAsync<UpdateManifestException>(action);
            }

            Assert.Equal(2, handler.Urls.Count);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }
}
