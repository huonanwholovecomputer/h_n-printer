using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using Hn.Cloud;
using Hn.Persistence;
using Microsoft.Data.Sqlite;

namespace Hn.Cloud.Tests;

public class PublisherTests
{
    private sealed class Script : HttpMessageHandler
    {
        public Queue<Func<HttpRequestMessage, HttpResponseMessage>> Responses { get; } = new();
        public List<(string Method, string PathAndQuery, string? Token, string? ClientId, string Body)> Requests { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? "" : request.Content.ReadAsStringAsync(cancellationToken).GetAwaiter().GetResult();
            Requests.Add((request.Method.Method, request.RequestUri!.PathAndQuery,
                request.Headers.TryGetValues("X-Printer-Token", out var token) ? string.Join(",", token) : null,
                request.Headers.TryGetValues("X-Client-Id", out var client) ? string.Join(",", client) : null,
                body));
            if (Responses.Count == 0) throw new InvalidOperationException("no scripted response for " + request.Method + " " + request.RequestUri);
            return Task.FromResult(Responses.Dequeue()(request));
        }
    }

    private static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hn-publisher-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static PublisherClient Client(Script script, string clientId = "TEST-CLIENT-01") =>
        new(new PublisherClientOptions { ApiUrl = "https://hn-space.cn", Token = "TEST-PUB-TOKEN", ClientId = clientId }, new HttpClient(script));

    private static PublisherStore NewStore(string dir) => new(Path.Combine(dir, "publisher.db"));

    private static bool MultipartHas(string body, string name, string value)
    {
        var idx = body.IndexOf("name=" + name, StringComparison.Ordinal);
        if (idx < 0) return false;
        var sep = body.IndexOf("\r\n\r\n", idx, StringComparison.Ordinal);
        if (sep < 0) return false;
        var start = sep + 4;
        return body.AsSpan(start).StartsWith(value, StringComparison.Ordinal)
            && (start + value.Length == body.Length || body[start + value.Length] is '\r' or '\n');
    }

    [Fact]
    public void Store_persists_submission_and_files_with_idempotency_key_wal_and_unknown_payload_fields()
    {
        var dir = TempDir();
        try
        {
            var file = Path.Combine(dir, "TEST-local-submit.pdf");
            File.WriteAllBytes(file, Encoding.ASCII.GetBytes("TEST-SUBMIT-DATA-123"));
            var store = NewStore(dir);
            var (sid, key) = store.CreateSubmission(new[]
            {
                new PublisherFileIntent(file, "TEST-显示名.pdf", 2, "on", "1-3", "1", true, "auto", 0, "bundle-a", "TEST-Bundle", 3),
            }, new PublisherSubmissionOptions("TEST-TARGET", "at", "2026-12-21 18:30", 0, true, 24, "TEST-REMARK", "server"));
            Assert.False(string.IsNullOrWhiteSpace(sid));
            Assert.False(string.IsNullOrWhiteSpace(key));
            var sub = store.GetSubmission(sid);
            Assert.NotNull(sub);
            Assert.Equal(key, sub!.ClientRequestId);
            Assert.Equal("TEST-TARGET", sub.TargetClientId);
            Assert.Equal("at", sub.Mode);
            Assert.Equal("2026-12-21 18:30", sub.ScheduledAt);
            Assert.True(sub.AutoPrint);
            Assert.Equal(PublisherStates.Draft, sub.State);
            Assert.Equal(sub, store.GetByKey(key));
            Assert.Contains(store.ListUnfinished(), item => item.Id == sid);
            var files = store.ListFiles(sid);
            var row = Assert.Single(files);
            Assert.Equal(Path.GetFullPath(file), row.Path);
            Assert.Equal(new FileInfo(file).Length, row.Size);
            Assert.Equal(3, row.PageCount);
            Assert.Equal("pending", row.State);
            var payload = JsonNode.Parse(sub.PayloadJson)!.AsObject();
            Assert.Equal("TEST-REMARK", payload["remark"]!.GetValue<string>());
            Assert.Equal(24, payload["retention_hours"]!.GetValue<int>());
            var savedFile = payload["files"]!.AsArray()[0]!.AsObject();
            Assert.Equal("TEST-显示名.pdf", savedFile["file"]!.GetValue<string>());
            Assert.Equal(2, savedFile["copies"]!.GetValue<int>());
            Assert.Equal("1", savedFile["simplex_pages"]!.GetValue<string>());
            Assert.True(savedFile["blank_tail_exclude"]!.GetValue<bool>());
            Assert.Equal("TEST-Bundle", savedFile["bundle_label"]!.GetValue<string>());
            // 旧构造默认值：灰度 / 对照 / 1-up
            Assert.Equal("grayscale", savedFile["color_mode"]!.GetValue<string>());
            Assert.True(savedFile["collate"]!.GetValue<bool>());
            Assert.Equal(1, savedFile["pages_per_sheet"]!.GetValue<int>());

            // reopen separately (WAL read) and update file/submission state
            var reopened = NewStore(dir);
            reopened.SetFileState(sid, file, "uploaded", null, "TEST-FILE-9", "TESTMD5", 18, 3);
            var updatedFile = Assert.Single(reopened.ListFiles(sid));
            Assert.Equal("uploaded", updatedFile.State);
            Assert.Equal("TEST-FILE-9", updatedFile.FileId);
            Assert.Equal(3, updatedFile.PageCount);
            reopened.SetState(sid, PublisherStates.Uploading);
            Assert.Equal(PublisherStates.Uploading, NewStore(dir).GetSubmission(sid)!.State);
            reopened.CachePut("TEST-CLIENT-01", "TESTMD5", "TEST-FILE-9", 18);
            Assert.Equal("TEST-FILE-9", reopened.CacheGet("TEST-CLIENT-01", "TESTMD5")!.FileId);
            Assert.Null(reopened.CacheGet("OTHER-CLIENT", "TESTMD5"));
        }
        finally { try { Directory.Delete(dir, recursive: true); } catch (IOException) { } }
    }

    [Fact]
    public async Task Submit_worker_uploads_once_reuses_upload_cache_builds_payload_and_marks_submitted()
    {
        var dir = TempDir();
        try
        {
            var file = Path.Combine(dir, "TEST-upload.pdf");
            File.WriteAllBytes(file, Encoding.ASCII.GetBytes("TEST-UPLOAD-CONTENT"));
            var store = NewStore(dir);
            var (sid, key) = store.CreateSubmission(new[] { new PublisherFileIntent(file, FileName: "TEST-upload.pdf", Copies: 2, Duplex: "on", PageRange: "1-2", BlankTailExclude: true, PageCount: 3) },
                new PublisherSubmissionOptions("TEST-TARGET", "now", "", 0, true, 12, "TEST-REMARK"));
            var script = new Script();
            script.Responses.Enqueue(_ => Json("{\"success\":true,\"file_id\":\"TEST-FILE-1\",\"page_count\":3,\"size\":18,\"server_ts\":1766282400}"));
            script.Responses.Enqueue(_ => Json("{\"success\":true,\"order_id\":501,\"order_number\":\"HN20261221-0501\",\"scheduled_ts\":1766282500,\"server_ts\":1766282400}"));
            using var client = Client(script);
            var worker = new PublisherSubmitWorker(client, store);
            var result = await worker.SubmitAsync(sid);
            Assert.True(result.Success, result.Error);
            Assert.Equal(501, result.OrderId);
            Assert.Equal("HN20261221-0501", result.OrderNumber);
            Assert.Equal(2, script.Requests.Count);
            Assert.Equal("/api/publisher/upload", script.Requests[0].PathAndQuery);
            Assert.Equal("POST", script.Requests[0].Method);
            Assert.Equal("TEST-PUB-TOKEN", script.Requests[0].Token);
            Assert.Equal("TEST-CLIENT-01", script.Requests[0].ClientId);
            Assert.Contains("name=file", script.Requests[0].Body);
            Assert.Contains("filename=TEST-upload.pdf", script.Requests[0].Body);
            Assert.Contains("name=retention_hours", script.Requests[0].Body);
            Assert.Contains("name=target_client_id", script.Requests[0].Body);
            Assert.Equal("/api/publisher/orders", script.Requests[1].PathAndQuery);
            var payload = JsonNode.Parse(script.Requests[1].Body)!.AsObject();
            Assert.Equal(key, payload["client_request_id"]!.GetValue<string>());
            Assert.Equal("TEST-TARGET", payload["target_client_id"]!.GetValue<string>());
            Assert.Equal("now", payload["schedule_mode"]!.GetValue<string>());
            Assert.Equal(1, payload["auto_print"]!.GetValue<int>());
            Assert.Equal("TEST-REMARK", payload["remark"]!.GetValue<string>());
            Assert.Equal("TEST-FILE-1", payload["files"]![0]!["file_id"]!.GetValue<string>());
            Assert.Equal(2, payload["files"]![0]!["copies"]!.GetValue<int>());
            Assert.Equal("1-2", payload["files"]![0]!["page_range"]!.GetValue<string>());
            Assert.Equal(1, payload["files"]![0]!["blank_tail_exclude"]!.GetValue<int>());
            Assert.Equal("on", payload["duplex"]!.GetValue<string>());
            Assert.DoesNotContain("source", payload.Select(pair => pair.Key), StringComparer.OrdinalIgnoreCase);

            var submitted = store.GetSubmission(sid)!;
            Assert.Equal(PublisherStates.Submitted, submitted.State);
            Assert.Equal(501, submitted.OrderId);
            Assert.Equal("HN20261221-0501", submitted.OrderNumber);
            Assert.Equal(1, submitted.Attempts);
            Assert.Equal(1766282500, submitted.ScheduledTs);
            var uploaded = Assert.Single(store.ListFiles(sid));
            Assert.Equal("uploaded", uploaded.State);
            Assert.Equal("TEST-FILE-1", uploaded.FileId);
            Assert.Equal(PublisherHashes.Md5File(file), uploaded.Md5);
            Assert.Equal(3, uploaded.PageCount);
            Assert.NotNull(store.CacheGet("TEST-CLIENT-01", uploaded.Md5));

            // second submission with same content: upload cache hit → only create_order (no second upload)
            var (sid2, _) = store.CreateSubmission(new[] { new PublisherFileIntent(file, "TEST-upload.pdf", 1, "off") }, new PublisherSubmissionOptions("", "now"));
            script.Responses.Enqueue(_ => Json("{\"success\":true,\"order_id\":502,\"order_number\":\"HN20261221-0502\"}"));
            var worker2 = new PublisherSubmitWorker(client, store);
            var result2 = await worker2.SubmitAsync(sid2);
            Assert.True(result2.Success, result2.Error + " requests=" + string.Join(" || ", script.Requests.Select(item => item.Method + " " + item.PathAndQuery + " => " + item.Body.Substring(0, Math.Min(80, item.Body.Length)))));
            Assert.Equal(3, script.Requests.Count);
            Assert.Equal("/api/publisher/orders", script.Requests[2].PathAndQuery);
            Assert.Equal("TEST-FILE-1", JsonNode.Parse(script.Requests[2].Body)!["files"]![0]!["file_id"]!.GetValue<string>());
        }
        finally { try { Directory.Delete(dir, recursive: true); } catch (IOException) { } }
    }

    [Fact]
    public async Task Submit_worker_does_not_retry_business_4xx_but_adopts_existing_order_on_network_failure()
    {
        var dir = TempDir();
        try
        {
            var file = Path.Combine(dir, "TEST-fail.pdf");
            File.WriteAllBytes(file, Encoding.ASCII.GetBytes("TEST-FAIL-DATA"));
            var store = NewStore(dir);
            var script = new Script();
            using var client = Client(script);

            var (sid, _) = store.CreateSubmission(new[] { new PublisherFileIntent(file) }, new PublisherSubmissionOptions());
            script.Responses.Enqueue(_ => Json("{\"success\":true,\"file_id\":\"TEST-FILE-A\"}"));
            script.Responses.Enqueue(_ => Json("{\"success\":false,\"code\":\"INVALID\",\"message\":\"TEST 参数错误\"}", HttpStatusCode.BadRequest));
            var result = await new PublisherSubmitWorker(client, store).SubmitAsync(sid);
            Assert.False(result.Success);
            Assert.Contains("TEST 参数错误", result.Error);
            Assert.Equal(2, script.Requests.Count); // upload + one create_order; 4xx no retry
            Assert.Equal(PublisherStates.Failed, store.GetSubmission(sid)!.State);

            var file2 = Path.Combine(dir, "TEST-fail-2.pdf");
            File.WriteAllBytes(file2, Encoding.ASCII.GetBytes("TEST-FAIL-DATA-SECOND"));
            var (sid2, key2) = store.CreateSubmission(new[] { new PublisherFileIntent(file2) }, new PublisherSubmissionOptions());
            script.Responses.Enqueue(_ => Json("{\"success\":true,\"file_id\":\"TEST-FILE-B\"}"));
            script.Responses.Enqueue(_ => throw new HttpRequestException("TEST simulated connection reset"));
            script.Responses.Enqueue(_ => Json("{\"success\":true,\"orders\":[{\"order_id\":777,\"order_number\":\"HN-ADOPTED\",\"scheduled_ts\":99,\"server_ts\":100}]}"));
            var delays = new List<TimeSpan>();
            var result2 = await new PublisherSubmitWorker(client, store, delay: (span, _) => { delays.Add(span); return Task.CompletedTask; }).SubmitAsync(sid2);
            Assert.True(result2.Success, result2.Error + " requests=" + string.Join(" || ", script.Requests.Select(item => item.Method + " " + item.PathAndQuery + " => " + item.Body.Substring(0, Math.Min(80, item.Body.Length)))));
            Assert.Equal(777, result2.OrderId);
            Assert.Empty(delays); // adopted before any retry delay
            var adopted = store.GetSubmission(sid2)!;
            Assert.Equal(PublisherStates.Submitted, adopted.State);
            Assert.Equal(777, adopted.OrderId);
            Assert.Equal("HN-ADOPTED", adopted.OrderNumber);
            Assert.Equal(5, script.Requests.Count);
            Assert.Equal("/api/publisher/orders?client_request_id=" + key2, script.Requests[4].PathAndQuery);
            Assert.Equal("GET", script.Requests[4].Method);
        }
        finally { try { Directory.Delete(dir, recursive: true); } catch (IOException) { } }
    }

    [Fact]
    public async Task Poll_service_updates_local_tracking_states_and_client_surfaces_contract_errors_and_query_encoding()
    {
        var dir = TempDir();
        try
        {
            var file = Path.Combine(dir, "TEST-poll.pdf");
            File.WriteAllBytes(file, Encoding.ASCII.GetBytes("TEST-POLL"));
            var store = NewStore(dir);
            var (sid, _) = store.CreateSubmission(new[] { new PublisherFileIntent(file) }, new PublisherSubmissionOptions());
            store.MarkSubmitted(sid, 900, "HN20261221-0900");
            var script = new Script();
            using var client = Client(script);
            script.Responses.Enqueue(_ => Json("{\"success\":true,\"orders\":[{\"order_id\":900,\"status\":\"printing\",\"scheduled_ts\":1234}]}"));
            var poll = new PublisherPollService(client, store);
            var first = await poll.PollOnceAsync();
            Assert.True(first.Success, first.Error);
            Assert.Single(first.Orders);
            var tracking = store.GetByOrderId(900)!;
            Assert.Equal(PublisherStates.Tracking, tracking.State);
            Assert.Equal(1234, tracking.ScheduledTs);
            Assert.Equal("/api/publisher/orders", script.Requests[0].PathAndQuery);

            script.Responses.Enqueue(_ => Json("{\"success\":true,\"orders\":[{\"order_id\":900,\"status\":\"sent\"}]}"));
            var second = await poll.PollOnceAsync();
            Assert.True(second.Success);
            Assert.Equal(PublisherStates.Done, store.GetByOrderId(900)!.State);

            // explicit ids query encoding still works on client
            script.Responses.Enqueue(_ => Json("{\"success\":true,\"orders\":[]}"));
            await client.ListOrdersAsync(ids: new long[] { 900, 901 });
            Assert.Equal("/api/publisher/orders?ids=900,901", script.Requests[^1].PathAndQuery);

            store.UpdateStatus(900, "canceled");
            Assert.Equal(PublisherStates.Canceled, store.GetByOrderId(900)!.State);
            store.UpdateStatus(900, "timeout");
            Assert.Equal(PublisherStates.Failed, store.GetByOrderId(900)!.State);

            script.Responses.Enqueue(_ => Json("{\"success\":false,\"code\":\"FORBIDDEN\",\"message\":\"TEST 禁止\"}", HttpStatusCode.Forbidden));
            var error = await Assert.ThrowsAsync<PublisherException>(() => client.CreateOrderAsync(new JsonObject()));
            Assert.Equal("FORBIDDEN", error.Code);
            Assert.Equal(403, error.Status);
            Assert.Equal("TEST 禁止", error.Message);

            script.Responses.Enqueue(_ => Json("{\"success\":true,\"order_id\":900}"));
            await client.CancelAsync(900);
            var cancelBody = JsonNode.Parse(script.Requests[^1].Body)!.AsObject();
            Assert.Equal(900, cancelBody["order_id"]!.GetValue<int>());
            Assert.Equal("/api/publisher/cancel", script.Requests[^1].PathAndQuery);
        }
        finally { try { Directory.Delete(dir, recursive: true); } catch (IOException) { } }
    }

    [Fact]
    public async Task Submit_worker_forwards_standard_order_services_and_device_loader_fetches_pricing()
    {
        var dir = TempDir();
        try
        {
            var file = Path.Combine(dir, "TEST-std.pdf");
            File.WriteAllBytes(file, Encoding.ASCII.GetBytes("%PDF-1.4 TEST-STD"));
            var store = NewStore(dir);
            store.SetPreference("last_target_client_id", "MINI-HOST");
            Assert.Equal("MINI-HOST", store.GetPreference("last_target_client_id"));

            var opts = new PublisherSubmissionOptions(
                TargetClientId: "MINI-HOST",
                Mode: "now",
                AutoPrint: false,
                Remark: "TEST-放前台",
                RetentionMode: "immediate",
                IsAdminPrint: false,
                DeliveryEnabled: true,
                DeliveryLocation: "图书馆",
                DeliveryPercentage: 15.0,
                Urgency: "高",
                UrgencyPrice: 0.15,
                CoverPage: true,
                CoverPagePrice: 0.10,
                PickupAddress: "1号楼北楼");
            var (sid, _) = store.CreateSubmission(new[] { new PublisherFileIntent(file, "TEST-std.pdf", 2, "on", "1-4", "1", true, PageCount: 4) }, opts);
            var script = new Script();
            script.Responses.Enqueue(_ => Json("{\"success\":true,\"file_id\":\"TEST-FILE-STD\",\"page_count\":4}"));
            script.Responses.Enqueue(_ => Json("{\"success\":true,\"order_id\":888,\"order_number\":\"HN-STD-888\"}"));
            using var client = Client(script);
            var res = await new PublisherSubmitWorker(client, store).SubmitAsync(sid);
            Assert.True(res.Success, res.Error);
            var body = JsonNode.Parse(script.Requests[1].Body)!.AsObject();
            Assert.Equal(0, body["is_admin_print"]!.GetValue<int>());
            Assert.Equal(0, body["auto_print"]!.GetValue<int>());
            Assert.Equal(1, body["delivery_enabled"]!.GetValue<int>());
            Assert.Equal("图书馆", body["delivery_location"]!.GetValue<string>());
            Assert.Equal(15.0, body["delivery_percentage"]!.GetValue<double>());
            Assert.Equal("高", body["urgency"]!.GetValue<string>());
            Assert.Equal(0.15, body["urgency_price"]!.GetValue<double>());
            Assert.Equal(1, body["cover_page"]!.GetValue<int>());
            Assert.Equal(0.10, body["cover_page_price"]!.GetValue<double>());
            Assert.Equal("1号楼北楼", body["pickup_address"]!.GetValue<string>());
            Assert.Equal("immediate", body["retention_mode"]!.GetValue<string>());
            Assert.Equal("TEST-放前台", body["remark"]!.GetValue<string>());

            // DeviceLoader fetches time + claiming_devices + devices + pricing
            script.Responses.Enqueue(_ => Json("{\"success\":true,\"server_time\":\"2026-12-28 10:00:00\",\"tz\":\"UTC+08:00\",\"server_ts\":1798423200}"));
            script.Responses.Enqueue(_ => Json("{\"success\":true,\"devices\":[{\"client_id\":\"MINI-HOST\",\"label\":\"小型主机\",\"online\":true}]}"));
            script.Responses.Enqueue(_ => Json("{\"success\":true,\"devices\":[{\"client_id\":\"TEST-CLIENT-01\",\"owner_name\":\"TEST-店主\"}]}"));
            script.Responses.Enqueue(_ => Json("{\"success\":true,\"pricing\":{\"simplex_price\":0.3,\"duplex_price\":0.4,\"cover_page_price\":0.1}}"));
            var loaded = await PublisherDeviceLoader.LoadAsync(client);
            Assert.True(loaded.Success, loaded.Error);
            Assert.Single(loaded.Devices);
            Assert.NotNull(loaded.Me);
            Assert.NotNull(loaded.Pricing);
            Assert.Equal(0.3, PublisherSubmitWorker.ReadDouble(loaded.Pricing!["simplex_price"], 0));
        }
        finally { try { Directory.Delete(dir, recursive: true); } catch (IOException) { } }
    }

    [Fact]
    public async Task Submit_worker_forwards_color_collate_nup_to_upload_and_order_and_defaults_old_payloads()
    {
        var dir = TempDir();
        try
        {
            var file = Path.Combine(dir, "TEST-color-nup.pdf");
            File.WriteAllBytes(file, Encoding.ASCII.GetBytes("TEST-COLOR-NUP-DATA"));
            var store = NewStore(dir);
            var (sid, _) = store.CreateSubmission(new[]
            {
                new PublisherFileIntent(
                    file, "TEST-color-nup.pdf", 2, "on", "1-6", "", false, "auto", 0, "", "", 8,
                    ColorMode: "color", Collate: false, PagesPerSheet: 4),
            }, new PublisherSubmissionOptions("TEST-TARGET", "at", "2026-12-30 18:30", 0, false, 24, "TEST-COLOR"));

            var storedFile = JsonNode.Parse(store.GetSubmission(sid)!.PayloadJson)!["files"]![0]!.AsObject();
            Assert.Equal("color", storedFile["color_mode"]!.GetValue<string>());
            Assert.False(storedFile["collate"]!.GetValue<bool>());
            Assert.Equal(4, storedFile["pages_per_sheet"]!.GetValue<int>());

            var script = new Script();
            script.Responses.Enqueue(_ => Json("{\"success\":true,\"file_id\":\"TEST-FILE-COLOR\",\"page_count\":8}"));
            script.Responses.Enqueue(_ => Json("{\"success\":true,\"order_id\":601,\"order_number\":\"HN-COLOR-601\"}"));
            using var client = Client(script);
            var result = await new PublisherSubmitWorker(client, store).SubmitAsync(sid);
            Assert.True(result.Success, result.Error);

            var uploadBody = script.Requests[0].Body;
            Assert.True(MultipartHas(uploadBody, "color_mode", "color"), uploadBody);
            Assert.True(MultipartHas(uploadBody, "collate", "false"), uploadBody);
            Assert.True(MultipartHas(uploadBody, "pages_per_sheet", "4"), uploadBody);

            var orderPayload = JsonNode.Parse(script.Requests[1].Body)!.AsObject();
            var orderFile = orderPayload["files"]![0]!.AsObject();
            Assert.Equal("color", orderFile["color_mode"]!.GetValue<string>());
            Assert.False(orderFile["collate"]!.GetValue<bool>());
            Assert.Equal(4, orderFile["pages_per_sheet"]!.GetValue<int>());

            // 旧持久化文件（payload_json 的 files[] 缺新键）→ 上传/建单按灰度/对照/1-up 兼容
            var (sid2, _) = store.CreateSubmission(new[]
            {
                new PublisherFileIntent(file, "TEST-legacy.pdf", 1, "off"),
            }, new PublisherSubmissionOptions("TEST-TARGET", "now"));
            using (var connection = new SqliteConnection($"Data Source={store.DatabasePath}"))
            {
                connection.Open();
                using var read = connection.CreateCommand();
                read.CommandText = "SELECT payload_json FROM submissions WHERE id = $sid";
                read.Parameters.AddWithValue("$sid", sid2);
                var raw = (string)read.ExecuteScalar()!;
                var payload = JsonNode.Parse(raw)!.AsObject();
                var legacyFile = payload["files"]![0]!.AsObject();
                legacyFile.Remove("color_mode");
                legacyFile.Remove("collate");
                legacyFile.Remove("pages_per_sheet");
                using var write = connection.CreateCommand();
                write.CommandText = "UPDATE submissions SET payload_json = $json WHERE id = $sid";
                write.Parameters.AddWithValue("$json", payload.ToJsonString());
                write.Parameters.AddWithValue("$sid", sid2);
                write.ExecuteNonQuery();
            }

            script.Responses.Enqueue(_ => Json("{\"success\":true,\"order_id\":602,\"order_number\":\"HN-LEGACY-602\"}"));
            var legacyResult = await new PublisherSubmitWorker(client, store).SubmitAsync(sid2);
            Assert.True(legacyResult.Success, legacyResult.Error);
            Assert.Equal("/api/publisher/orders", script.Requests[^1].PathAndQuery); // 命中上传缓存，仅建单
            var legacyPayload = JsonNode.Parse(script.Requests[^1].Body)!.AsObject();
            var legacyFileNode = legacyPayload["files"]![0]!.AsObject();
            Assert.Equal("grayscale", legacyFileNode["color_mode"]!.GetValue<string>());
            Assert.True(legacyFileNode["collate"]!.GetValue<bool>());
            Assert.Equal(1, legacyFileNode["pages_per_sheet"]!.GetValue<int>());
        }
        finally { try { Directory.Delete(dir, recursive: true); } catch (IOException) { } }
    }
}
