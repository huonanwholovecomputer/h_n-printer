using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;

namespace Hn.Cloud.Tests;

public class CloudFontServiceTests
{
    private sealed class Handler : HttpMessageHandler
    {
        public Queue<Func<HttpRequestMessage, HttpResponseMessage>> Responses { get; } = new();
        public List<(string Method, string Url, string Body)> Requests { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            Requests.Add((request.Method.Method, request.RequestUri!.AbsoluteUri, body));
            if (Responses.Count == 0) throw new InvalidOperationException("no scripted response");
            return Responses.Dequeue()(request);
        }
    }

    private sealed class StubIssuer : ICloudDeviceTokenIssuer
    {
        public Task<CloudTokenIssueResult> IssueAsync(CloudCredentials deadCredentials, CancellationToken cancellationToken = default) =>
            Task.FromResult(CloudTokenIssueResult.Succeeded("TEST-FRESH-DEVICE-TOKEN"));
    }

    private static HttpResponseMessage Json(HttpStatusCode code, string json) =>
        new(code) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static CloudFontService Create(Handler handler, string dir)
    {
        var recovery = new CloudDeviceTokenRecovery(
            new CloudCredentials("TEST-DEVICE-TOKEN", "TEST-LEGACY-TOKEN", "client-1"), new StubIssuer());
        var client = new CloudFontClient(new HttpClient(handler), "https://cloud.example.test", "client-1", recovery,
            Path.Combine(dir, "font_catalog.json"));
        var queue = new CloudFontWantQueue(Path.Combine(dir, "font_wants_queue.json"));
        return new CloudFontService(client, queue, Path.Combine(dir, "font_state.json"));
    }

    private static JsonObject Catalog(string json) => JsonNode.Parse(json)!.AsObject();

    [Fact]
    public void New_fonts_notice_is_silent_first_run_reports_only_later_new_ids_and_persists_seen()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hn-fontservice-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var service = Create(new Handler(), dir);
            var statePath = Path.Combine(dir, "font_state.json");
            var cat1 = Catalog("{\"fonts\":[{\"id\":\"a\",\"family\":\"黑体\"},{\"id\":\"b\",\"family\":\"宋体\"}]}");
            Assert.Equal("", service.ComputeNewFontsNotice(cat1));
            Assert.True(File.Exists(statePath));
            var state = JsonNode.Parse(File.ReadAllText(statePath))!.AsObject();
            Assert.Equal(new[] { "a", "b" }, state["seen_font_ids"]!.AsArray().Select(x => x!.GetValue<string>()).ToArray());
            Assert.Empty(Directory.GetFiles(dir, "*.tmp"));

            Assert.Equal("", service.ComputeNewFontsNotice(cat1));

            var cat2 = Catalog("{\"fonts\":[{\"id\":\"a\",\"family\":\"黑体\"},{\"id\":\"b\",\"family\":\"宋体\"},{\"id\":\"c\",\"family\":\"新字体C\"}]}");
            Assert.Equal("☁ 云端新增字体「新字体C」，可在云端字体库一键安装", service.ComputeNewFontsNotice(cat2));
            Assert.Equal("", service.ComputeNewFontsNotice(cat2));

            var cat3 = Catalog("{\"fonts\":[{\"id\":\"a\"},{\"id\":\"b\"},{\"id\":\"c\"},{\"id\":\"d\",\"family\":\"字体D\"},{\"id\":\"e\",\"full_name\":\"Full E\"}]}");
            Assert.Equal("☁ 云端新增「字体D」等 2 个字体，可在云端字体库一键安装", service.ComputeNewFontsNotice(cat3));
            Assert.Equal("", service.ComputeNewFontsNotice(cat3));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task Lookup_fetches_catalog_matches_enqueues_only_missing_and_flushes_them()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hn-fontservice-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var handler = new Handler();
            handler.Responses.Enqueue(_ => Json(HttpStatusCode.OK,
                "{\"success\":true,\"etag\":\"v1\",\"fonts\":[{\"id\":\"f1\",\"family\":\"黑体\",\"status\":\"available\"}],\"wants\":[],\"counts\":{\"fonts\":1}}"));
            handler.Responses.Enqueue(_ => Json(HttpStatusCode.OK, "{\"success\":true,\"status\":{},\"newly\":[\"f2\"]}"));
            var service = Create(handler, dir);

            var result = await service.LookupAsync(new[] { "黑体", "Unknown Font", "Unknown Font" });
            Assert.True(result.Success, result.Message);
            Assert.Equal("network", result.Source);
            Assert.Equal(2, result.Matches.Count);
            Assert.Equal("available", result.Matches[0].Status);
            Assert.Equal("missing", result.Matches[1].Status);
            Assert.Equal(1, result.Queued);
            Assert.NotNull(result.Flush);
            Assert.True(result.Flush!.Ok);
            Assert.Equal(1, result.Flush.Sent);
            Assert.Equal(0, result.Flush.Remaining);
            Assert.Equal("f2", result.Flush.Newly![0]!.GetValue<string>());
            Assert.Equal(2, handler.Requests.Count);
            Assert.Equal("GET", handler.Requests[0].Method);
            Assert.Equal("https://cloud.example.test/api/fonts/catalog", handler.Requests[0].Url);
            Assert.Equal("POST", handler.Requests[1].Method);
            var wantsBody = JsonNode.Parse(handler.Requests[1].Body)!.AsObject();
            var item = Assert.Single(wantsBody["items"]!.AsArray());
            Assert.Equal("Unknown Font", item!["raw"]!.GetValue<string>());
            Assert.Equal("unknownfont", item["key"]!.GetValue<string>());
            Assert.Equal("missing", item["reason"]!.GetValue<string>());
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task Lookup_can_skip_reporting_or_defer_flush_leaving_queue_on_disk()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hn-fontservice-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var handler = new Handler();
            handler.Responses.Enqueue(_ => Json(HttpStatusCode.OK, "{\"success\":true,\"etag\":\"v1\",\"fonts\":[],\"wants\":[]}"));
            var service = Create(handler, dir);

            var noReport = await service.LookupAsync(new[] { "Missing A" }, reportMissing: false, flush: true);
            Assert.True(noReport.Success);
            Assert.Equal(0, noReport.Queued);
            Assert.Null(noReport.Flush);
            Assert.Equal(0, new CloudFontWantQueue(Path.Combine(dir, "font_wants_queue.json")).QueueSize());
            Assert.Single(handler.Requests);

            var deferred = await service.LookupAsync(new[] { "Missing A", "Missing B" }, reportMissing: true, flush: false);
            Assert.True(deferred.Success);
            Assert.Equal("cache", deferred.Source);
            Assert.Equal(2, deferred.Queued);
            Assert.Null(deferred.Flush);
            var queue = new CloudFontWantQueue(Path.Combine(dir, "font_wants_queue.json"));
            Assert.Equal(2, queue.QueueSize());
            Assert.Equal(new[] { "missinga", "missingb" }, queue.Snapshot().Select(i => i.Key).ToArray());
            Assert.Single(handler.Requests); // 缓存命中 + 未 flush：不再发请求
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task Lookup_returns_failure_when_catalog_unavailable_and_does_not_touch_queue()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hn-fontservice-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var handler = new Handler();
            handler.Responses.Enqueue(_ => throw new HttpRequestException("offline-test"));
            var service = Create(handler, dir);
            var result = await service.LookupAsync(new[] { "Missing A" }, force: true);
            Assert.False(result.Success);
            Assert.Equal("none", result.Source);
            Assert.Empty(result.Matches);
            Assert.Equal(0, result.Queued);
            Assert.Null(result.Flush);
            Assert.Contains("offline-test", result.Message);
            Assert.Equal(0, new CloudFontWantQueue(Path.Combine(dir, "font_wants_queue.json")).QueueSize());
            Assert.Single(handler.Requests);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task NewFontsNoticeAsync_uses_client_catalog_and_corrupt_state_is_treated_as_first_run()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hn-fontservice-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "font_state.json"), "{broken");
            var handler = new Handler();
            handler.Responses.Enqueue(_ => Json(HttpStatusCode.OK,
                "{\"success\":true,\"etag\":\"v1\",\"fonts\":[{\"id\":\"a\",\"family\":\"黑体\"}],\"wants\":[]}"));
            var service = Create(handler, dir);
            Assert.Equal("", await service.NewFontsNoticeAsync());
            var state = JsonNode.Parse(File.ReadAllText(Path.Combine(dir, "font_state.json")))!.AsObject();
            Assert.Equal("a", state["seen_font_ids"]![0]!.GetValue<string>());
            Assert.Equal("", service.ComputeNewFontsNotice(Catalog("{\"fonts\":[{\"id\":\"a\"}]}")));
            Assert.Equal("", await service.NewFontsNoticeAsync()); // 缓存命中且无新增
            Assert.Single(handler.Requests);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }
}
