using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;

namespace Hn.Cloud.Tests;

public class CloudFontWantQueueTests
{
    private sealed class Handler : HttpMessageHandler
    {
        public Queue<Func<HttpRequestMessage, HttpResponseMessage>> Responses { get; } = new();
        public List<string> Bodies { get; } = new();
        public Action? OnRequest { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Bodies.Add(request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
            OnRequest?.Invoke();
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

    private static CloudFontClient Client(Handler handler)
    {
        var recovery = new CloudDeviceTokenRecovery(
            new CloudCredentials("TEST-DEVICE-TOKEN", "TEST-LEGACY-TOKEN", "client-1"), new StubIssuer());
        return new CloudFontClient(new HttpClient(handler), "https://cloud.example.test", "client-1", recovery);
    }

    private static string TempQueue()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hn-fontqueue-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, "font_wants_queue.json");
    }

    private static void Cleanup(string queuePath)
    {
        try { Directory.Delete(Path.GetDirectoryName(queuePath)!, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public void Enqueue_dedupes_by_key_merges_fields_and_persists_across_instances()
    {
        var path = TempQueue();
        try
        {
            var now = new DateTimeOffset(2026, 12, 21, 10, 0, 0, TimeSpan.FromHours(8));
            var tokenSeq = 0;
            var queue = new CloudFontWantQueue(path, () => now, () => "tok-" + (++tokenSeq));
            Assert.Equal(0, queue.QueueSize());
            Assert.Equal(1, queue.Enqueue(new[] { new CloudFontWantInput(" 黑体 ", null, "TEST-文档.docx") }));
            var first = Assert.Single(queue.Snapshot());
            Assert.Equal("黑体", first.Raw);
            Assert.Equal("黑体", first.Key);
            Assert.Equal("TEST-文档.docx", first.File);
            Assert.Equal("tok-1", first.Token);
            var firstSeen = first.FirstSeen;

            now = now.AddMinutes(5);
            Assert.Equal(1, queue.Enqueue(new[]
            {
                new CloudFontWantInput("黑体", null, null),
                new CloudFontWantInput("var(--font-family)", null, null),
                new CloudFontWantInput("Aptos", null, null),
                new CloudFontWantInput("黑体;宋体", null, null),
                new CloudFontWantInput("   ", null, null),
            }, file: "fallback.docx"));
            var second = Assert.Single(queue.Snapshot());
            Assert.Equal(firstSeen, second.FirstSeen);
            Assert.NotEqual(firstSeen, second.LastSeen);
            Assert.Equal("TEST-文档.docx", second.File);
            Assert.Equal("tok-2", second.Token);

            var reloaded = new CloudFontWantQueue(path, () => now, () => "tok-new");
            var persisted = Assert.Single(reloaded.Snapshot());
            Assert.Equal(second, persisted);
            Assert.True(File.Exists(path));
            Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(path)!, "*.tmp"));
            var root = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
            Assert.Equal("黑体", root["items"]!["黑体"]!["raw"]!.GetValue<string>());
            Assert.Equal(0, root["items"]!["黑体"]!["attempts"]!.GetValue<int>());
            Assert.True(root["updated_at"]!.GetValue<string>().Length > 0);
        }
        finally
        {
            Cleanup(path);
        }
    }

    [Fact]
    public void Enqueue_accepts_explicit_key_fallback_file_and_preserves_order_and_tolerates_corrupt_file()
    {
        var path = TempQueue();
        try
        {
            File.WriteAllText(path, "{broken");
            var queue = new CloudFontWantQueue(path);
            Assert.Equal(0, queue.QueueSize());
            queue.Enqueue(new[]
            {
                new CloudFontWantInput(" SimSun ", "custom-key", null),
                new CloudFontWantInput("Arial", null, null),
            }, file: "fallback.docx");
            var items = queue.Snapshot();
            Assert.Equal(new[] { "custom-key", "arial" }, items.Select(i => i.Key).ToArray());
            Assert.Equal("SimSun", items[0].Raw);
            Assert.Equal("fallback.docx", items[0].File);
            Assert.Equal("Arial", items[1].Raw);
            Assert.Equal("fallback.docx", items[1].File);
        }
        finally
        {
            Cleanup(path);
        }
    }

    [Fact]
    public async Task Flush_sends_at_most_200_and_removes_only_successful_snapshot()
    {
        var path = TempQueue();
        try
        {
            var queue = new CloudFontWantQueue(path);
            var inputs = Enumerable.Range(0, 250).Select(i => new CloudFontWantInput("font" + i, "f" + i, "")).ToList();
            Assert.Equal(250, queue.Enqueue(inputs));
            var handler = new Handler();
            handler.Responses.Enqueue(_ => Json(HttpStatusCode.OK, "{\"success\":true,\"status\":{},\"newly\":[]}"));
            handler.Responses.Enqueue(_ => Json(HttpStatusCode.OK, "{\"success\":true,\"status\":{},\"newly\":[]}"));
            var client = Client(handler);

            var first = await queue.FlushAsync(client);
            Assert.True(first.Ok, first.Message);
            Assert.Equal(200, first.Sent);
            Assert.Equal(50, first.Remaining);
            Assert.Single(handler.Bodies);
            var body = JsonNode.Parse(handler.Bodies[0])!.AsObject();
            Assert.Equal(200, body["items"]!.AsArray().Count);
            Assert.Equal("f0", body["items"]![0]!["key"]!.GetValue<string>());
            Assert.Equal("f199", body["items"]![199]!["key"]!.GetValue<string>());
            Assert.Equal("client-1", body["client_id"]!.GetValue<string>());

            var second = await queue.FlushAsync(client);
            Assert.True(second.Ok);
            Assert.Equal(50, second.Sent);
            Assert.Equal(0, second.Remaining);
            Assert.Equal("f200", JsonNode.Parse(handler.Bodies[1])!["items"]![0]!["key"]!.GetValue<string>());

            var third = await queue.FlushAsync(client);
            Assert.True(third.Ok);
            Assert.Equal(0, third.Sent);
            Assert.Equal(0, third.Remaining);
            Assert.Equal(2, handler.Bodies.Count);
        }
        finally
        {
            Cleanup(path);
        }
    }

    [Fact]
    public async Task Flush_failure_keeps_queue_increments_attempts_and_never_loses_items()
    {
        var path = TempQueue();
        try
        {
            var queue = new CloudFontWantQueue(path);
            queue.Enqueue(new[]
            {
                new CloudFontWantInput("黑体", null, "a.docx"),
                new CloudFontWantInput("Arial", null, "b.docx"),
            });
            var handler = new Handler();
            handler.Responses.Enqueue(_ => Json(HttpStatusCode.InternalServerError, ""));
            handler.Responses.Enqueue(_ => throw new HttpRequestException("offline"));
            handler.Responses.Enqueue(_ => Json(HttpStatusCode.OK, "{\"success\":true,\"status\":{},\"newly\":[]}"));
            var client = Client(handler);

            var first = await queue.FlushAsync(client);
            Assert.False(first.Ok);
            Assert.Equal(0, first.Sent);
            Assert.Equal(2, first.Remaining);
            Assert.All(queue.Snapshot(), i => Assert.Equal(1, i.Attempts));
            var tokens = queue.Snapshot().Select(i => i.Token).ToArray();

            var second = await queue.FlushAsync(client);
            Assert.False(second.Ok);
            Assert.Equal(2, second.Remaining);
            Assert.All(queue.Snapshot(), i => Assert.Equal(2, i.Attempts));
            Assert.Equal(tokens, queue.Snapshot().Select(i => i.Token).ToArray());

            var third = await queue.FlushAsync(client);
            Assert.True(third.Ok);
            Assert.Equal(2, third.Sent);
            Assert.Equal(0, third.Remaining);
            Assert.Equal(0, queue.QueueSize());
        }
        finally
        {
            Cleanup(path);
        }
    }

    [Fact]
    public async Task Flush_keeps_item_that_is_re_enqueued_during_request()
    {
        var path = TempQueue();
        try
        {
            var queue = new CloudFontWantQueue(path);
            queue.Enqueue(new[]
            {
                new CloudFontWantInput("黑体", null, "old-a.docx"),
                new CloudFontWantInput("Arial", null, "old-b.docx"),
            });
            var handler = new Handler();
            var reenqueued = false;
            handler.OnRequest = () =>
            {
                if (reenqueued) return;
                reenqueued = true;
                queue.Enqueue(new[] { new CloudFontWantInput("黑体", null, "new-a.docx") });
            };
            handler.Responses.Enqueue(_ => Json(HttpStatusCode.OK, "{\"success\":true,\"status\":{},\"newly\":[\"f1\"]}"));
            var client = Client(handler);

            var result = await queue.FlushAsync(client);
            Assert.True(result.Ok, result.Message);
            Assert.Equal(2, result.Sent);
            Assert.Equal(1, result.Remaining);
            var left = Assert.Single(queue.Snapshot());
            Assert.Equal("黑体", left.Key);
            Assert.Equal("new-a.docx", left.File);
            Assert.Equal(0, left.Attempts);
        }
        finally
        {
            Cleanup(path);
        }
    }
}
