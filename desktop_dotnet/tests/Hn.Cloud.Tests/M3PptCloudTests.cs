using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using Hn.Cloud;
using Hn.Persistence;

namespace Hn.Cloud.Tests;

public class M3PptCloudTests
{
    private sealed class Script : HttpMessageHandler
    {
        public Queue<Func<HttpRequestMessage, HttpResponseMessage>> Responses { get; } = new();
        public List<(string Method, string PathAndQuery, string Body)> Requests { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? "" : request.Content.ReadAsStringAsync(cancellationToken).GetAwaiter().GetResult();
            Requests.Add((request.Method.Method, request.RequestUri!.PathAndQuery, body));
            if (Responses.Count == 0) throw new InvalidOperationException("no scripted response for " + request.Method + " " + request.RequestUri);
            return Task.FromResult(Responses.Dequeue()(request));
        }
    }

    private static HttpResponseMessage Json(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static PublisherClient Client(Script script) =>
        new(new PublisherClientOptions { ApiUrl = "https://hn-space.cn", Token = "TEST-PUB-TOKEN", ClientId = "TEST-CLIENT-01" }, new HttpClient(script));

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

    private static void AssertFull(JsonObject obj, string layout, int spp, string order = "horizontal",
        string orientation = "auto", bool frame = false, bool hidden = false)
    {
        Assert.Equal(6, obj.Count);
        Assert.Equal(layout, obj["layout"]!.GetValue<string>());
        Assert.Equal(spp, obj["slides_per_page"]!.GetValue<int>());
        Assert.Equal(order, obj["handout_order"]!.GetValue<string>());
        Assert.Equal(orientation, obj["handout_orientation"]!.GetValue<string>());
        Assert.Equal(frame, obj["frame_slides"]!.GetValue<bool>());
        Assert.Equal(hidden, obj["print_hidden"]!.GetValue<bool>());
    }

    [Fact]
    public void Parser_reads_ppt_options_object_and_string_and_normalizes_full_six_keys()
    {
        Assert.True(CloudPrintTaskParser.TryParse(JsonNode.Parse("""
        { "task_id": 301, "options": { "ppt_options": { "layout": "handouts", "slides_per_page": 6, "bogus": 1 } } }
        """), out var objTask));
        var objJson = JsonNode.Parse(objTask!.PptOptionsJson)!.AsObject();
        AssertFull(objJson, "handouts", 6);
        Assert.Equal("{\"layout\":\"handouts\",\"slides_per_page\":6,\"handout_order\":\"horizontal\",\"handout_orientation\":\"auto\",\"frame_slides\":false,\"print_hidden\":false}", objTask.PptOptionsJson);

        Assert.True(CloudPrintTaskParser.TryParse(JsonNode.Parse("""
        { "task_id": 302, "options": { "ppt_options": "{\"layout\":\"notes\",\"frame_slides\":\"yes\",\"print_hidden\":\"0\"}" } }
        """), out var strTask));
        var strJson = JsonNode.Parse(strTask!.PptOptionsJson)!.AsObject();
        AssertFull(strJson, "notes", 4, frame: true, hidden: false);

        // 顶层字段同口径（options 缺省时）。
        Assert.True(CloudPrintTaskParser.TryParse(JsonNode.Parse("""
        { "task_id": 303, "ppt_options": { "layout": "outline", "slides_per_page": 9, "frame_slides": true } }
        """), out var topTask));
        var topJson = JsonNode.Parse(topTask!.PptOptionsJson)!.AsObject();
        AssertFull(topJson, "outline", 9, frame: true);
        // 顶层与 options 同时给时 options 优先（与其它任务选项一致）。
        Assert.True(CloudPrintTaskParser.TryParse(JsonNode.Parse("""
        { "task_id": 304, "options": { "ppt_options": { "layout": "notes" } }, "ppt_options": { "layout": "outline" } }
        """), out var precedence));
        Assert.Equal("notes", JsonNode.Parse(precedence!.PptOptionsJson)!["layout"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("{ \"task_id\": 305 }")]
    [InlineData("{ \"task_id\": 305, \"ppt_options\": {} }")]
    [InlineData("{ \"task_id\": 305, \"options\": { \"ppt_options\": {} } }")]
    [InlineData("{ \"task_id\": 305, \"ppt_options\": \"\" }")]
    [InlineData("{ \"task_id\": 305, \"ppt_options\": \"{}\" }")]
    [InlineData("{ \"task_id\": 305, \"ppt_options\": \"not-json\" }")]
    [InlineData("{ \"task_id\": 305, \"ppt_options\": \"[]\" }")]
    [InlineData("{ \"task_id\": 305, \"ppt_options\": [] }")]
    [InlineData("{ \"task_id\": 305, \"ppt_options\": 4 }")]
    [InlineData("{ \"task_id\": 305, \"ppt_options\": null }")]
    public void Parser_missing_empty_or_invalid_ppt_options_is_empty_object(string payloadJson)
    {
        Assert.True(CloudPrintTaskParser.TryParse(JsonNode.Parse(payloadJson), out var task));
        Assert.Equal("{}", task!.PptOptionsJson);
    }

    [Fact]
    public void Old_cloud_print_task_constructor_still_compiles_and_defaults_ppt_options_empty()
    {
        var task = new CloudPrintTask(
            1, null, "", "", "", 1, "on", "", "", "", "", "", "auto", "", false,
            0, 0, false, "now", "", 0, false, "", "", false, false, "", "", false, "低", false, 0.10,
            new JsonObject());
        Assert.Equal("{}", task.PptOptionsJson);
    }

    [Fact]
    public void Success_payload_includes_ppt_options_only_when_nonempty_and_normalized()
    {
        var legacy = CloudTaskReportPayloads.BuildSuccess(401, new CloudTaskSuccessData(1, "on", "", 1));
        Assert.False(legacy.ContainsKey("ppt_options"));

        foreach (var empty in new[] { "", "   ", "{}", "not-json", "[]" })
        {
            var none = CloudTaskReportPayloads.BuildSuccess(402, new CloudTaskSuccessData(1, "on", "", 1, PptOptionsJson: empty));
            Assert.False(none.ContainsKey("ppt_options"));
        }

        var with = CloudTaskReportPayloads.BuildSuccess(403, new CloudTaskSuccessData(
            2, "off", "1-4", 4, PptOptionsJson: "{\"layout\":\"handouts\",\"slides_per_page\":4,\"handout_order\":\"vertical\",\"bogus\":1}"));
        var ppt = with["ppt_options"]!.AsObject();
        AssertFull(ppt, "handouts", 4, order: "vertical");
        Assert.False(with.ContainsKey("source"));

        // 非空但只有未知键：归一成完整默认六键并包含。
        var unknownOnly = CloudTaskReportPayloads.BuildSuccess(404, new CloudTaskSuccessData(1, "on", "", 1, PptOptionsJson: "{\"bogus\":1}"));
        AssertFull(unknownOnly["ppt_options"]!.AsObject(), "slides", 4);
    }

    [Fact]
    public async Task Publisher_store_and_worker_forward_normalized_ppt_options_to_upload_and_order_payload()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hn-m3-pub-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var file = Path.Combine(dir, "TEST-deck.pptx");
            File.WriteAllBytes(file, Encoding.ASCII.GetBytes("TEST-PPT-DATA"));
            var file2 = Path.Combine(dir, "TEST-legacy.pptx");
            File.WriteAllBytes(file2, Encoding.ASCII.GetBytes("TEST-PPT-OLD-DATA"));
            var store = new PublisherStore(Path.Combine(dir, "publisher.db"));
            var (sid, _) = store.CreateSubmission(new[]
            {
                new PublisherFileIntent(file, "TEST-deck.pptx", 1, "off", PptOptionsJson: "{\"layout\":\"handouts\",\"slides_per_page\":6}"),
                new PublisherFileIntent(file2, "TEST-legacy.pptx", 1, "off"),
            }, new PublisherSubmissionOptions("TEST-TARGET", "now"));

            var stored = JsonNode.Parse(store.GetSubmission(sid)!.PayloadJson)!["files"]!.AsArray();
            AssertFull(stored[0]!["ppt_options"]!.AsObject(), "handouts", 6);
            Assert.Empty(stored[1]!["ppt_options"]!.AsObject());

            // 旧调用方不传 PptOptionsJson（尾参默认 "{}"）仍编译，payload 内是空对象。
            var legacyIntent = new PublisherFileIntent(file, "TEST-old.pptx");
            Assert.Equal("{}", legacyIntent.PptOptionsJson);

            var script = new Script();
            script.Responses.Enqueue(_ => Json("{\"success\":true,\"file_id\":\"TEST-FILE-PPT\",\"page_count\":2}"));
            script.Responses.Enqueue(_ => Json("{\"success\":true,\"file_id\":\"TEST-FILE-PPT-OLD\",\"page_count\":2}"));
            script.Responses.Enqueue(_ => Json("{\"success\":true,\"order_id\":701,\"order_number\":\"HN-PPT-701\"}"));
            using var client = Client(script);
            var result = await new PublisherSubmitWorker(client, store).SubmitAsync(sid);
            Assert.True(result.Success, result.Error);
            Assert.Equal(3, script.Requests.Count);

            // 上传 multipart 带 ppt_options 字段（归一后的完整六键 JSON 文本）。
            var uploadBody = script.Requests[0].Body;
            Assert.True(MultipartHas(uploadBody, "ppt_options",
                "{\"layout\":\"handouts\",\"slides_per_page\":6,\"handout_order\":\"horizontal\",\"handout_orientation\":\"auto\",\"frame_slides\":false,\"print_hidden\":false}"),
                uploadBody);

            var order = JsonNode.Parse(script.Requests[2].Body)!.AsObject();
            var orderFiles = order["files"]!.AsArray();
            AssertFull(orderFiles[0]!["ppt_options"]!.AsObject(), "handouts", 6);
            Assert.Empty(orderFiles[1]!["ppt_options"]!.AsObject());
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task Publisher_payload_without_ppt_options_key_falls_back_to_empty_object()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hn-m3-pub-legacy-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var file = Path.Combine(dir, "TEST-legacy.pptx");
            File.WriteAllBytes(file, Encoding.ASCII.GetBytes("TEST-PPT-LEGACY"));
            var store = new PublisherStore(Path.Combine(dir, "publisher.db"));
            var (sid, _) = store.CreateSubmission(new[] { new PublisherFileIntent(file, "TEST-legacy.pptx", 1, "off") },
                new PublisherSubmissionOptions("TEST-TARGET", "now"));
            using (var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={store.DatabasePath}"))
            {
                connection.Open();
                using var read = connection.CreateCommand();
                read.CommandText = "SELECT payload_json FROM submissions WHERE id = $sid";
                read.Parameters.AddWithValue("$sid", sid);
                var payload = JsonNode.Parse((string)read.ExecuteScalar()!)!.AsObject();
                payload["files"]![0]!.AsObject().Remove("ppt_options");
                using var write = connection.CreateCommand();
                write.CommandText = "UPDATE submissions SET payload_json = $json WHERE id = $sid";
                write.Parameters.AddWithValue("$json", payload.ToJsonString());
                write.Parameters.AddWithValue("$sid", sid);
                write.ExecuteNonQuery();
            }

            var script = new Script();
            script.Responses.Enqueue(_ => Json("{\"success\":true,\"file_id\":\"TEST-FILE-LEGACY\",\"page_count\":1}"));
            script.Responses.Enqueue(_ => Json("{\"success\":true,\"order_id\":702,\"order_number\":\"HN-PPT-702\"}"));
            using var client = Client(script);
            var result = await new PublisherSubmitWorker(client, store).SubmitAsync(sid);
            Assert.True(result.Success, result.Error);
            var order = JsonNode.Parse(script.Requests[1].Body)!.AsObject();
            Assert.Empty(order["files"]![0]!["ppt_options"]!.AsObject());
            Assert.True(MultipartHas(script.Requests[0].Body, "ppt_options", "{}"), script.Requests[0].Body);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }
}
