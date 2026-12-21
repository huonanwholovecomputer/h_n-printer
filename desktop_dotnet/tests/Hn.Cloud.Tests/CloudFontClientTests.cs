using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Hn.Cloud.Tests;

public class CloudFontClientTests
{
    private sealed class ScriptedHandler : HttpMessageHandler
    {
        public Queue<Func<HttpRequestMessage, HttpResponseMessage>> Responses { get; } = new();
        public List<(string Method, string Url, string Token, string ClientId, string Body, string IfNoneMatch)> Requests { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var token = request.Headers.TryGetValues(CloudCredentials.PrinterTokenHeader, out var t) ? string.Join(",", t) : "";
            var clientId = request.Headers.TryGetValues(CloudCredentials.ClientIdHeader, out var c) ? string.Join(",", c) : "";
            var ifNoneMatch = request.Headers.TryGetValues("If-None-Match", out var e) ? string.Join(",", e) : "";
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            Requests.Add((request.Method.Method, request.RequestUri!.AbsoluteUri, token, clientId, body, ifNoneMatch));
            if (Responses.Count == 0) throw new InvalidOperationException("no scripted response");
            return Responses.Dequeue()(request);
        }
    }

    private sealed class StubIssuer : ICloudDeviceTokenIssuer
    {
        public int Calls { get; private set; }
        public Task<CloudTokenIssueResult> IssueAsync(CloudCredentials deadCredentials, CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult(CloudTokenIssueResult.Succeeded("TEST-FRESH-DEVICE-TOKEN"));
        }
    }

    private static HttpResponseMessage Json(HttpStatusCode code, string json) =>
        new(code) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Bytes(byte[] data) =>
        new(HttpStatusCode.OK) { Content = new ByteArrayContent(data) };

    private static string Sha256(byte[] data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    private static (CloudFontClient Client, StubIssuer Issuer) Create(ScriptedHandler handler, string? cachePath = null, Func<DateTimeOffset>? clock = null, bool deadToken = false)
    {
        var issuer = new StubIssuer();
        var recovery = new CloudDeviceTokenRecovery(
            new CloudCredentials(deadToken ? "TEST-DEAD-DEVICE-TOKEN" : "TEST-DEVICE-TOKEN", "TEST-LEGACY-TOKEN", "client-1"), issuer);
        return (new CloudFontClient(new HttpClient(handler), "https://cloud.example.test", "client-1", recovery, cachePath, clock), issuer);
    }

    [Fact]
    public async Task Catalog_uses_cache_sends_if_none_match_and_falls_back_to_stale_or_none()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hn-fontcatalog-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var cache = Path.Combine(dir, "font_catalog.json");
            var now = new DateTimeOffset(2026, 12, 21, 10, 0, 0, TimeSpan.Zero);
            var handler = new ScriptedHandler();
            handler.Responses.Enqueue(_ => Json(HttpStatusCode.OK,
                "{\"success\":true,\"etag\":\"v1\",\"generated_at\":\"2026-12-21\",\"fonts\":[{\"id\":\"font-1\",\"family\":\"黑体\",\"status\":\"available\"}],\"wants\":[],\"counts\":{\"fonts\":1}}"));
            handler.Responses.Enqueue(_ => Json(HttpStatusCode.NotModified, ""));
            handler.Responses.Enqueue(_ => throw new HttpRequestException("offline-test"));
            handler.Responses.Enqueue(_ => Json(HttpStatusCode.OK, "{\"success\":false,\"message\":\"清单获取失败\"}"));
            handler.Responses.Enqueue(_ => Json(HttpStatusCode.InternalServerError, ""));
            var (client, _) = Create(handler, cache, () => now);

            var network = await client.CatalogAsync();
            Assert.True(network.Success);
            Assert.Equal("network", network.Source);
            Assert.Equal("v1", network.Etag);
            Assert.Single(network.Fonts);
            Assert.Equal("黑体", network.Fonts[0]!["family"]!.GetValue<string>());
            Assert.Equal("TEST-DEVICE-TOKEN", handler.Requests[0].Token);
            Assert.Equal("client-1", handler.Requests[0].ClientId);
            Assert.Equal("https://cloud.example.test/api/fonts/catalog", handler.Requests[0].Url);
            Assert.True(File.Exists(cache));
            Assert.Equal(now.ToUnixTimeSeconds(), JsonNode.Parse(File.ReadAllText(cache))!["fetched_at"]!.GetValue<long>());
            Assert.Empty(Directory.GetFiles(dir, "*.tmp"));

            var cached = await client.CatalogAsync();
            Assert.True(cached.Success);
            Assert.Equal("cache", cached.Source);
            Assert.Equal(now.ToUnixTimeSeconds(), cached.AgeSeconds == 0 ? now.ToUnixTimeSeconds() : 0);
            Assert.Single(handler.Requests); // 新鲜缓存不触网

            now = now.AddSeconds(10);
            var notModified = await client.CatalogAsync(force: true);
            Assert.Equal("cache", notModified.Source);
            Assert.Equal(0, notModified.AgeSeconds);
            Assert.Equal("v1", notModified.Etag);
            Assert.Equal(2, handler.Requests.Count);
            Assert.Equal("v1", handler.Requests[1].IfNoneMatch);
            Assert.Equal(now.ToUnixTimeSeconds(), JsonNode.Parse(File.ReadAllText(cache))!["fetched_at"]!.GetValue<long>());

            var stale = await client.CatalogAsync(force: true);
            Assert.True(stale.Success);
            Assert.Equal("stale", stale.Source);
            Assert.Single(stale.Fonts);
            Assert.Contains("offline-test", stale.Message);
            Assert.Equal(3, handler.Requests.Count);

            var failedBody = await client.CatalogAsync(force: true);
            Assert.True(failedBody.Success);
            Assert.Equal("stale", failedBody.Source);
            Assert.Contains("清单获取失败", failedBody.Message);

            var serverError = await client.CatalogAsync(force: true);
            Assert.Equal("stale", serverError.Source);
            Assert.Equal(5, handler.Requests.Count);

            File.Delete(cache);
            var noCache = await client.CatalogAsync(force: true);
            Assert.False(noCache.Success);
            Assert.Equal("none", noCache.Source);
            Assert.Empty(noCache.Fonts);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task ReportWants_posts_fields_heals_403_validates_inputs_and_surfaces_backend_failure()
    {
        var handler = new ScriptedHandler();
        handler.Responses.Enqueue(_ => Json(HttpStatusCode.Forbidden, "Forbidden"));
        handler.Responses.Enqueue(_ => Json(HttpStatusCode.OK, "{\"success\":true,\"status\":{\"missing\":1},\"newly\":[\"font-1\"]}"));
        handler.Responses.Enqueue(_ => Json(HttpStatusCode.OK, "{\"success\":false,\"message\":\"上报失败原因\"}"));
        var (client, issuer) = Create(handler, deadToken: true);

        var result = await client.ReportWantsAsync(new[]
        {
            new CloudFontWant(" 黑体 ", "黑体", "TEST-文档.docx"),
            new CloudFontWant("", "custom-key"),
        });
        Assert.True(result.Success, result.Message);
        Assert.Equal(2, result.Sent);
        Assert.Equal("font-1", result.Newly![0]!.GetValue<string>());
        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal("TEST-DEAD-DEVICE-TOKEN", handler.Requests[0].Token);
        Assert.Equal("TEST-FRESH-DEVICE-TOKEN", handler.Requests[1].Token);
        Assert.Equal(1, issuer.Calls);
        foreach (var request in handler.Requests)
        {
            Assert.Equal("POST", request.Method);
            Assert.Equal("https://cloud.example.test/api/fonts/wants", request.Url);
            var body = JsonNode.Parse(request.Body)!.AsObject();
            Assert.Equal("client-1", body["client_id"]!.GetValue<string>());
            var items = body["items"]!.AsArray();
            Assert.Equal(2, items.Count);
            Assert.Equal(" 黑体 ", items[0]!["raw"]!.GetValue<string>());
            Assert.Equal("黑体", items[0]!["key"]!.GetValue<string>());
            Assert.Equal("TEST-文档.docx", items[0]!["file"]!.GetValue<string>());
            Assert.Equal("missing", items[0]!["reason"]!.GetValue<string>());
            Assert.Equal("custom-key", items[1]!["raw"]!.GetValue<string>());
            Assert.Equal("custom-key", items[1]!["key"]!.GetValue<string>());
            Assert.Equal("", items[1]!["file"]!.GetValue<string>());
        }

        var backendFailure = await client.ReportWantsAsync(new[] { new CloudFontWant("黑体", "黑体") });
        Assert.False(backendFailure.Success);
        Assert.Contains("上报失败原因", backendFailure.Message);
        Assert.Equal(3, handler.Requests.Count);

        var bad = await client.ReportWantsAsync(new[] { new CloudFontWant("x", " ") });
        Assert.False(bad.Success);
        Assert.Equal(3, handler.Requests.Count);
        var tooMany = await client.ReportWantsAsync(Enumerable.Range(0, 201).Select(i => new CloudFontWant("f" + i, "f" + i)).ToList());
        Assert.False(tooMany.Success);
        Assert.Equal(3, handler.Requests.Count);
        var empty = await client.ReportWantsAsync(Array.Empty<CloudFontWant>());
        Assert.True(empty.Success);
        Assert.Equal(0, empty.Sent);
        Assert.Equal(3, handler.Requests.Count);
    }

    [Fact]
    public async Task Holds_posts_client_and_font_ids_capped_at_500()
    {
        var handler = new ScriptedHandler();
        handler.Responses.Enqueue(_ => Json(HttpStatusCode.OK, "{\"success\":true,\"held\":[\"f1\"]}"));
        handler.Responses.Enqueue(_ => Json(HttpStatusCode.OK, "{\"success\":false,\"message\":\"拒绝\"}"));
        var (client, _) = Create(handler);

        var ids = Enumerable.Range(0, 520).Select(i => "f" + i).Append(" ").ToList();
        var result = await client.HoldsAsync(ids);
        Assert.True(result.Success, result.Message);
        Assert.Equal("https://cloud.example.test/api/fonts/holds", handler.Requests[0].Url);
        var body = JsonNode.Parse(handler.Requests[0].Body)!.AsObject();
        Assert.Equal("client-1", body["client_id"]!.GetValue<string>());
        Assert.Equal(500, body["font_ids"]!.AsArray().Count);
        Assert.Equal("f0", body["font_ids"]![0]!.GetValue<string>());
        Assert.Equal("f499", body["font_ids"]![499]!.GetValue<string>());

        var rejected = await client.HoldsAsync(new[] { "f1" });
        Assert.False(rejected.Success);
        Assert.Contains("拒绝", rejected.Message);
    }

    [Fact]
    public async Task DownloadFont_streams_verifies_sha256_replaces_atomically_heals_403_and_cleans_part_on_failure()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hn-fontdl-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var data = Encoding.UTF8.GetBytes("TEST-FONT-BYTES-0123456789");
            var sha = Sha256(data);
            var handler = new ScriptedHandler();
            handler.Responses.Enqueue(_ => Json(HttpStatusCode.Forbidden, "Forbidden"));
            handler.Responses.Enqueue(_ => Bytes(data));
            handler.Responses.Enqueue(_ => Bytes(Encoding.UTF8.GetBytes("TEST-TAMPERED-FONT")));
            handler.Responses.Enqueue(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
            handler.Responses.Enqueue(_ => Bytes(data));
            var (client, issuer) = Create(handler, deadToken: true);

            var path = await client.DownloadFontAsync("font-1", sha, ".ttf", Path.Combine(dir, "dest"));
            Assert.True(File.Exists(path));
            Assert.EndsWith(Path.Combine("dest", "font-1.ttf"), path);
            Assert.Equal(data, await File.ReadAllBytesAsync(path));
            Assert.Empty(Directory.GetFiles(Path.Combine(dir, "dest"), "*.part"));
            Assert.Equal("TEST-DEAD-DEVICE-TOKEN", handler.Requests[0].Token);
            Assert.Equal("TEST-FRESH-DEVICE-TOKEN", handler.Requests[1].Token);
            Assert.Equal("https://cloud.example.test/api/fonts/font-1/file", handler.Requests[1].Url);
            Assert.Equal(1, issuer.Calls);

            var mismatch = await Assert.ThrowsAsync<CloudFontException>(() =>
                client.DownloadFontAsync("font-2", sha, ".ttf", Path.Combine(dir, "dest")));
            Assert.Contains("sha256 不匹配", mismatch.Message);
            Assert.False(File.Exists(Path.Combine(dir, "dest", "font-2.ttf")));
            Assert.False(File.Exists(Path.Combine(dir, "dest", "font-2.ttf.part")));

            var missing = await Assert.ThrowsAsync<CloudFontException>(() =>
                client.DownloadFontAsync("font-3", sha, ".otf", Path.Combine(dir, "dest")));
            Assert.Contains("404", missing.Message);
            Assert.False(File.Exists(Path.Combine(dir, "dest", "font-3.otf.part")));

            var defaultExt = await client.DownloadFontAsync("font-4", sha, null, Path.Combine(dir, "dest"));
            Assert.EndsWith("font-4.ttf", defaultExt);
            Assert.True(File.Exists(defaultExt));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task DownloadFont_rejects_unsafe_inputs_before_network()
    {
        var handler = new ScriptedHandler();
        var (client, _) = Create(handler);
        var sha = Sha256(new byte[] { 1 });
        var dir = Path.GetTempPath();

        Assert.False(CloudFontClient.IsSafeFontId("../font"));
        Assert.False(CloudFontClient.IsSafeFontId("font/1"));
        Assert.False(CloudFontClient.IsSafeFontId(""));
        Assert.True(CloudFontClient.IsSafeFontId("font-1.v2_a"));
        Assert.Contains("id 非法", (await Assert.ThrowsAsync<CloudFontException>(() => client.DownloadFontAsync("../evil", sha, ".ttf", dir))).Message);
        Assert.Contains("sha256 非法", (await Assert.ThrowsAsync<CloudFontException>(() => client.DownloadFontAsync("font-1", "abc", ".ttf", dir))).Message);
        Assert.Contains("扩展名非法", (await Assert.ThrowsAsync<CloudFontException>(() => client.DownloadFontAsync("font-1", sha, "..x", dir))).Message);
        Assert.Empty(handler.Requests);
    }
}
