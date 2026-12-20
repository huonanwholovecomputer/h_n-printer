using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;

namespace Hn.Cloud.Tests;

public class CloudHttpClientTests
{
    private sealed class ScriptedHandler : HttpMessageHandler
    {
        public Queue<Func<HttpRequestMessage, HttpResponseMessage>> Responses { get; } = new();
        public List<(string Method, string Url, Dictionary<string, string> Headers, string Body)> Requests { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var h in request.Headers)
            {
                headers[h.Key] = string.Join(",", h.Value);
            }

            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            Requests.Add((request.Method.Method, request.RequestUri!.AbsoluteUri, headers, body));
            if (Responses.Count == 0)
            {
                throw new InvalidOperationException("no scripted response");
            }

            return Responses.Dequeue()(request);
        }
    }

    private sealed class StubIssuer : ICloudDeviceTokenIssuer
    {
        public int Calls { get; private set; }
        public List<CloudCredentials> DeadCredentials { get; } = new();
        public Task<CloudTokenIssueResult> IssueAsync(CloudCredentials deadCredentials, CancellationToken cancellationToken = default)
        {
            Calls++;
            DeadCredentials.Add(deadCredentials);
            return Task.FromResult(CloudTokenIssueResult.Succeeded("fresh-token"));
        }
    }

    private static HttpResponseMessage Json(HttpStatusCode code, string json) =>
        new(code) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Pull(params string[] orders) =>
        Json(HttpStatusCode.OK, "{\"success\":true,\"orders\":[" + string.Join(",", orders) + "]}");

    private static HttpResponseMessage EmptyPull() => Pull();

    private static CloudHttpClient Create(ScriptedHandler handler, CloudDeviceTokenRecovery recovery, string api = "https://cloud.example.test") =>
        new(new HttpClient(handler), api, "client-1", recovery);

    [Fact]
    public async Task Pull_loop_accepts_orders_dedupes_and_skips_invalid_uses_header_auth_not_query_token()
    {
        var handler = new ScriptedHandler();
        var task1 = "{\"task_id\":1,\"order_id\":10,\"file_name\":\"a.pdf\",\"source\":\"wechat\",\"options\":{\"copies\":2,\"duplex\":\"off\"}}";
        var task2 = "{\"task_id\":2,\"order_id\":11,\"file_name\":\"b.pdf\",\"source\":\"app\"}";
        handler.Responses.Enqueue(_ => Pull(task1, task1, "{\"task_id\":0}", task2));
        handler.Responses.Enqueue(_ => EmptyPull());
        handler.Responses.Enqueue(_ => Pull(task1));
        var recovery = new CloudDeviceTokenRecovery(new CloudCredentials("dev-token", "legacy", "client-1"), new StubIssuer());
        var client = Create(handler, recovery);
        var inbox = new CloudTaskInbox();
        var events = new List<int>();
        inbox.TaskReceived += (_, t) => events.Add(t.TaskId);

        var first = await client.PullQueuedOrdersAsync(inbox);
        Assert.True(first.Success);
        Assert.Equal(2, first.Accepted);
        Assert.Equal(1, first.Duplicates);
        Assert.Equal(1, first.Invalid);
        Assert.Equal(2, first.Requests);
        Assert.Null(first.Error);
        Assert.Equal(new[] { 1, 2 }, events.ToArray());
        Assert.Equal(2, inbox.PendingCount);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal("GET", handler.Requests[0].Method);
        Assert.Contains("/api/pull_queued_orders?client_id=client-1&sched_proto=1", handler.Requests[0].Url);
        Assert.Equal("dev-token", handler.Requests[0].Headers[CloudCredentials.PrinterTokenHeader]);
        Assert.Equal("client-1", handler.Requests[0].Headers[CloudCredentials.ClientIdHeader]);
        Assert.DoesNotContain("token=", handler.Requests[0].Url, StringComparison.OrdinalIgnoreCase);
        var pending = inbox.TryBegin(1, out var accepted);
        Assert.True(pending);
        Assert.Equal("wechat", accepted!.Source);
        Assert.Equal("off", accepted.Duplex);
        Assert.Equal(2, accepted.Copies);

        var second = await client.PullQueuedOrdersAsync(inbox);
        Assert.True(second.Success);
        Assert.Equal(0, second.Accepted);
        Assert.Equal(1, second.Duplicates);
        Assert.Equal(1, second.Requests);
        Assert.Equal(2, events.Count);
        Assert.Equal(3, handler.Requests.Count);
    }

    [Fact]
    public async Task Pull_heals_403_with_fresh_header_and_does_not_reissue_when_retry_still_403_or_without_local_token()
    {
        var handler = new ScriptedHandler();
        handler.Responses.Enqueue(_ => Json(HttpStatusCode.Forbidden, "Forbidden"));
        handler.Responses.Enqueue(_ => EmptyPull());
        var issuer = new StubIssuer();
        var recovery = new CloudDeviceTokenRecovery(new CloudCredentials("dead-token", "legacy", "client-1"), issuer);
        var client = Create(handler, recovery);
        var inbox = new CloudTaskInbox();
        var ok = await client.PullQueuedOrdersAsync(inbox);
        Assert.True(ok.Success);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal("dead-token", handler.Requests[0].Headers[CloudCredentials.PrinterTokenHeader]);
        Assert.Equal("fresh-token", handler.Requests[1].Headers[CloudCredentials.PrinterTokenHeader]);
        Assert.Equal(1, issuer.Calls);
        Assert.Equal("dead-token", issuer.DeadCredentials[0].DeviceToken);

        var stillDenied = new ScriptedHandler();
        stillDenied.Responses.Enqueue(_ => Json(HttpStatusCode.Forbidden, "Forbidden"));
        stillDenied.Responses.Enqueue(_ => Json(HttpStatusCode.Forbidden, "Forbidden"));
        var stillIssuer = new StubIssuer();
        var stillRecovery = new CloudDeviceTokenRecovery(new CloudCredentials("dead-token", "legacy", "client-1"), stillIssuer);
        var denied = await Create(stillDenied, stillRecovery).PullQueuedOrdersAsync(new CloudTaskInbox());
        Assert.False(denied.Success);
        Assert.Equal(2, stillDenied.Requests.Count);
        Assert.Equal(1, stillIssuer.Calls);
        Assert.Contains("403", denied.Error);

        var legacyOnly = new ScriptedHandler();
        legacyOnly.Responses.Enqueue(_ => Json(HttpStatusCode.Forbidden, "Forbidden"));
        var legacyIssuer = new StubIssuer();
        var legacyRecovery = new CloudDeviceTokenRecovery(new CloudCredentials(null, "legacy", "client-1"), legacyIssuer);
        var legacyDenied = await Create(legacyOnly, legacyRecovery).PullQueuedOrdersAsync(new CloudTaskInbox());
        Assert.False(legacyDenied.Success);
        Assert.Single(legacyOnly.Requests);
        Assert.Equal(0, legacyIssuer.Calls);
        Assert.Contains("403", legacyDenied.Error);
    }

    [Fact]
    public async Task Pull_reports_failure_for_http_error_invalid_json_and_success_false()
    {
        var recovery = new CloudDeviceTokenRecovery(new CloudCredentials("dev", "legacy", "client-1"), new StubIssuer());
        var h1 = new ScriptedHandler();
        h1.Responses.Enqueue(_ => Json(HttpStatusCode.InternalServerError, "{}"));
        var r1 = await Create(h1, recovery).PullQueuedOrdersAsync(new CloudTaskInbox());
        Assert.False(r1.Success);
        Assert.Contains("500", r1.Error);

        var h2 = new ScriptedHandler();
        h2.Responses.Enqueue(_ => Json(HttpStatusCode.OK, "not json"));
        var r2 = await Create(h2, recovery).PullQueuedOrdersAsync(new CloudTaskInbox());
        Assert.False(r2.Success);
        Assert.Contains("JSON", r2.Error);

        var h3 = new ScriptedHandler();
        h3.Responses.Enqueue(_ => Json(HttpStatusCode.OK, "{\"success\":false,\"message\":\"token 无效\"}"));
        var r3 = await Create(h3, recovery).PullQueuedOrdersAsync(new CloudTaskInbox());
        Assert.False(r3.Success);
        Assert.Contains("token 无效", r3.Error);
        Assert.Equal(1, r3.Requests);
    }

    [Fact]
    public async Task Post_actions_map_status_codes_and_heal_403_with_fresh_header()
    {
        var handler = new ScriptedHandler();
        handler.Responses.Enqueue(_ => Json(HttpStatusCode.OK, "{\"success\":true}"));
        handler.Responses.Enqueue(_ => Json(HttpStatusCode.BadRequest, "{\"message\":\"bad\"}"));
        handler.Responses.Enqueue(_ => Json(HttpStatusCode.InternalServerError, "{}"));
        handler.Responses.Enqueue(_ => Json(HttpStatusCode.Forbidden, "Forbidden"));
        handler.Responses.Enqueue(_ => Json(HttpStatusCode.OK, "{\"success\":true}"));
        var issuer = new StubIssuer();
        var recovery = new CloudDeviceTokenRecovery(new CloudCredentials("dead", "legacy", "client-1"), issuer);
        var client = Create(handler, recovery);

        Assert.Equal(CloudStatusSendOutcome.Delivered, await client.PostAcceptOrderAsync(5));
        Assert.Equal(CloudStatusSendOutcome.Rejected, await client.PostAbandonOrderAsync(6));
        Assert.Equal(CloudStatusSendOutcome.Retry, await client.PostAbandonOrderAsync(7));
        Assert.Equal(CloudStatusSendOutcome.Delivered, await client.PostAcceptOrderAsync(8));
        Assert.Equal(5, handler.Requests.Count);
        Assert.EndsWith("/api/accept_order", handler.Requests[0].Url);
        Assert.EndsWith("/api/abandon_order", handler.Requests[1].Url);
        Assert.Equal("{\"order_id\":5}", handler.Requests[0].Body);
        Assert.Equal("{\"order_id\":8}", handler.Requests[4].Body);
        Assert.Equal("dead", handler.Requests[3].Headers[CloudCredentials.PrinterTokenHeader]);
        Assert.Equal("fresh-token", handler.Requests[4].Headers[CloudCredentials.PrinterTokenHeader]);
        Assert.Equal(1, issuer.Calls);
        Assert.Equal(CloudStatusSendOutcome.Rejected, await client.PostAcceptOrderAsync(0));
        Assert.Equal(5, handler.Requests.Count);
    }

    [Fact]
    public async Task Replay_outbox_uses_realtime_for_sent_failed_with_payload_and_http_for_accept_abandon()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hn-http-replay-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var outbox = new CloudStatusOutbox(Path.Combine(dir, "status_queue.json"));
            var sentPayload = new JsonObject
            {
                ["task_id"] = 7, ["copies"] = 2, ["duplex"] = "off", ["page_range"] = "1-2", ["page_count"] = 2,
                ["owner_name"] = "值班员", ["is_admin_print"] = true,
            };
            outbox.Enqueue(3, "sent", taskId: 7, payload: sentPayload);
            outbox.Enqueue(3, "failed", taskId: 8, payload: new JsonObject { ["task_id"] = 8, ["error"] = "下载失败" });
            outbox.Enqueue(5, "accepted");
            outbox.Enqueue(6, "abandoned");
            outbox.Enqueue(4, "sent", taskId: 9, payload: new JsonObject { ["copies"] = 1 }); // 缺 task_id 时由 item.TaskId 补

            var handler = new ScriptedHandler();
            handler.Responses.Enqueue(_ => Json(HttpStatusCode.OK, "{\"success\":true}"));
            handler.Responses.Enqueue(_ => Json(HttpStatusCode.BadRequest, "{\"message\":\"订单已取消\"}"));
            var recovery = new CloudDeviceTokenRecovery(new CloudCredentials("dev", "legacy", "client-1"), new StubIssuer());
            var client = Create(handler, recovery);
            var sent = new List<CloudStatusItem>();
            var summary = await client.ReplayOutboxAsync(outbox, (item, _) =>
            {
                sent.Add(item);
                return Task.FromResult(true);
            });

            Assert.Equal(new CloudStatusReplaySummary(5, 4, 1, 0), summary);
            Assert.Equal(0, outbox.Count);
            Assert.Equal(3, sent.Count);
            Assert.Equal("sent", sent[0].Status);
            Assert.Equal(2, sent[0].Payload!["copies"]!.GetValue<int>());
            Assert.Equal("off", sent[0].Payload!["duplex"]!.GetValue<string>());
            Assert.Equal("1-2", sent[0].Payload!["page_range"]!.GetValue<string>());
            Assert.Equal("值班员", sent[0].Payload!["owner_name"]!.GetValue<string>());
            Assert.False(sent[0].Payload!.ContainsKey("source"));
            Assert.Equal("failed", sent[1].Status);
            Assert.Equal("下载失败", sent[1].Payload!["error"]!.GetValue<string>());
            Assert.Equal("sent", sent[2].Status);
            Assert.Equal(9, sent[2].Payload!["task_id"]!.GetValue<int>());
            Assert.Equal(2, handler.Requests.Count);
            Assert.EndsWith("/api/accept_order", handler.Requests[0].Url);
            Assert.EndsWith("/api/abandon_order", handler.Requests[1].Url);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task Replay_outbox_keeps_retry_and_rejects_sent_without_payload_or_task_id()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hn-http-replay2-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var outbox = new CloudStatusOutbox(Path.Combine(dir, "status_queue.json"));
            outbox.Enqueue(5, "accepted");
            var handler = new ScriptedHandler();
            handler.Responses.Enqueue(_ => Json(HttpStatusCode.InternalServerError, "{}"));
            var recovery = new CloudDeviceTokenRecovery(new CloudCredentials("dev", "legacy", "client-1"), new StubIssuer());
            var client = Create(handler, recovery);
            var first = await client.ReplayOutboxAsync(outbox, (_, _) => Task.FromResult(true));
            Assert.Equal(new CloudStatusReplaySummary(1, 0, 0, 1), first);
            Assert.Equal(1, outbox.Count);

            outbox.Clear();
            outbox.Enqueue(3, "sent", taskId: 0, payload: new JsonObject { ["copies"] = 1 });
            var called = 0;
            var second = await client.ReplayOutboxAsync(outbox, (_, _) =>
            {
                called++;
                return Task.FromResult(true);
            });
            Assert.Equal(new CloudStatusReplaySummary(1, 0, 1, 0), second);
            Assert.Equal(0, called);
            Assert.Equal(0, outbox.Count);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }
}
