using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Hn.Core.Duplex;
using Hn.Core.Pages;
using Hn.Raster;
using Hn.Station;

namespace Hn.Station.Tests;

public class M5RunnerTests
{
    private const string StationId = "STATION-TEST-1";

    // ================================================================== A. IncomingTask

    [Fact]
    public void A_IncomingTask_defaults_and_minimal_parse()
    {
        var order = new JsonObject { ["task_id"] = 101, ["order_id"] = 2001 };
        var task = IncomingTask.FromOrder(order, StationId);

        Assert.Equal("101", task.TaskId);
        Assert.Equal("2001", task.OrderId);
        Assert.Equal("", task.Fingerprint);
        Assert.Equal(1, task.Pages);
        Assert.Equal(1, task.Copies);
        Assert.Equal("off", task.Duplex);
        Assert.Equal("", task.FileName);
        Assert.Equal("", task.DownloadUrl);
        Assert.Equal("", task.SourceMd5);
        Assert.Equal("", task.SourceSha256);
        Assert.Equal("", task.PageRange);
        Assert.Equal("auto", task.ImageOrientation);
        Assert.False(task.UploaderIsAdmin);
        Assert.True(task.AutoPrint);
        Assert.Equal("wechat", task.Source);
        Assert.Equal("long-edge", task.DuplexMode);
        Assert.Equal("grayscale", task.ColorMode);
        Assert.Equal(1, task.PagesPerSheet);
        Assert.True(task.Collate);
        Assert.Equal("{}", task.PptOptionsJson);
        Assert.Equal("", task.SimplexPages);
        Assert.True(task.SupportsSimplex);
        Assert.False(task.WantsDuplex);
        Assert.Equal(1, task.ExpectedSheets);
        Assert.Equal(IncomingTask.DeriveBatchId(StationId, "2001", "101", ""), task.BatchId);
        Assert.Equal(2, task.Raw.Count);
        Assert.Equal(101, task.Raw["task_id"]!.GetValue<int>());

        // task_id fallback: 0 is kept (only null / "" fall through).
        var zero = IncomingTask.FromOrder(new JsonObject { ["task_id"] = 0, ["id"] = 7, ["order_id"] = 9 }, StationId);
        Assert.Equal("0", zero.TaskId);
        Assert.Equal("9", zero.OrderId);

        var byId = IncomingTask.FromOrder(new JsonObject { ["id"] = 7, ["order_id"] = 0 }, StationId);
        Assert.Equal("7", byId.TaskId);
        Assert.Equal("7", byId.OrderId);

        var empty = IncomingTask.FromOrder(new JsonObject(), StationId);
        Assert.Equal("", empty.TaskId);
        Assert.Equal("", empty.OrderId);
        Assert.Equal(IncomingTask.DeriveBatchId(StationId, "", "", ""), empty.BatchId);

        Assert.Throws<ArgumentNullException>(() => IncomingTask.FromOrder(null!, StationId));
    }

    [Fact]
    public void A_IncomingTask_full_fields_and_raw_clone()
    {
        var order = RunnerTestData.Json("""
        {
          "task_id": 123,
          "order_id": 456,
          "id": 999,
          "batch_id": "11111111-1111-4111-8111-111111111111",
          "page_count": 3,
          "pages": 9,
          "copies": 2,
          "duplex": " ON ",
          "file_name": "顾客 文件.docx",
          "file": "ignored.docx",
          "download_url": "http://127.0.0.1:5000/dl/abc",
          "file_id": "F-1",
          "source_md5": " ABCDEF0123456789ABCDEF0123456789 ",
          "source_sha256": " AABBCCDD ",
          "file_sha256": "EEFF",
          "page_range": "1-3",
          "image_orientation": "LANDSCAPE",
          "uploader_is_admin": true,
          "auto_print": "false",
          "source": " LOCAL ",
          "duplex_mode": "short_edge",
          "color_mode": "COLOR",
          "pages_per_sheet": "4",
          "collate": "no",
          "ppt_options_json": "{\"layout\":\"notes\"}",
          "simplex_pages": "1,3",
          "owner_name": "张三",
          "is_admin_print": true,
          "cover_page": true,
          "options": {
            "copies": 99,
            "color_mode": "bw",
            "pages_per_sheet": 2,
            "collate": true,
            "duplex": "off",
            "ppt_options": { "layout": "outline" }
          }
        }
        """);
        var snapshot = order.ToJsonString();
        var task = IncomingTask.FromOrder(order, StationId);

        Assert.Equal("123", task.TaskId);
        Assert.Equal("456", task.OrderId);
        Assert.Equal("11111111-1111-4111-8111-111111111111", task.BatchId);
        Assert.Equal(3, task.Pages);
        Assert.Equal(2, task.Copies);
        Assert.Equal("on", task.Duplex);
        Assert.False(task.SupportsSimplex);
        Assert.True(task.WantsDuplex);
        Assert.Equal("顾客 文件.docx", task.FileName);
        Assert.Equal("http://127.0.0.1:5000/dl/abc", task.DownloadUrl);
        Assert.Equal(" ABCDEF0123456789ABCDEF0123456789 ", task.Fingerprint);
        Assert.Equal("ABCDEF0123456789ABCDEF0123456789", task.SourceMd5);
        Assert.Equal("aabbccdd", task.SourceSha256);
        Assert.Equal("1-3", task.PageRange);
        Assert.Equal("landscape", task.ImageOrientation);
        Assert.True(task.UploaderIsAdmin);
        Assert.False(task.AutoPrint);
        Assert.Equal("local", task.Source);
        Assert.Equal("short-edge", task.DuplexMode);
        Assert.Equal("color", task.ColorMode);
        Assert.Equal(4, task.PagesPerSheet);
        Assert.False(task.Collate);
        Assert.Equal("{\"layout\":\"notes\"}", task.PptOptionsJson);
        Assert.Equal("1,3", task.SimplexPages);
        Assert.Equal(6, task.ExpectedSheets);
        Assert.Equal("张三", task.Raw["owner_name"]!.GetValue<string>());
        Assert.True(task.Raw["is_admin_print"]!.GetValue<bool>());
        Assert.True(task.Raw["cover_page"]!.GetValue<bool>());

        // Raw is a deep clone of the original order.
        order["owner_name"] = "李四";
        order["options"]!["copies"] = 123;
        Assert.Equal(snapshot, task.Raw.ToJsonString());
        Assert.Equal("张三", task.Raw["owner_name"]!.GetValue<string>());
    }

    [Fact]
    public void A_IncomingTask_fallbacks_and_options_precedence()
    {
        var order = RunnerTestData.Json("""
        {
          "task_id": "77",
          "order_number": "ORD-77",
          "file": "TEST-fallback.docx",
          "file_id": "FILE-77",
          "download_url": "http://127.0.0.1:5000/dl/77",
          "page_count": 0,
          "pages": 5,
          "duplex": "",
          "auto_print": null,
          "uploader_is_admin": "true",
          "options": {
            "copies": 3,
            "duplex": "manual",
            "page_range": "2-4",
            "image_orientation": "sideways",
            "auto_print": "0",
            "color_mode": "bw",
            "pages_per_sheet": 8,
            "collate": 0,
            "ppt_options": { "layout": "notes" },
            "simplex_pages": "2",
            "source_sha256": " AABB "
          }
        }
        """);
        var task = IncomingTask.FromOrder(order, StationId);

        Assert.Equal("77", task.TaskId);
        Assert.Equal("ORD-77", task.OrderId);
        Assert.Equal("FILE-77", task.Fingerprint);
        Assert.Equal("TEST-fallback.docx", task.FileName);
        Assert.Equal(5, task.Pages);
        Assert.Equal(3, task.Copies);
        Assert.Equal("manual", task.Duplex);
        Assert.Equal("2-4", task.PageRange);
        Assert.Equal("auto", task.ImageOrientation);
        Assert.False(task.AutoPrint);
        Assert.False(task.UploaderIsAdmin);
        Assert.Equal("bw", task.ColorMode);
        Assert.Equal(8, task.PagesPerSheet);
        Assert.False(task.Collate);
        Assert.Equal("{\"layout\":\"notes\"}", task.PptOptionsJson);
        Assert.Equal("2", task.SimplexPages);
        Assert.Equal("aabb", task.SourceSha256);
        Assert.Equal("", task.SourceMd5);
        Assert.Equal("http://127.0.0.1:5000/dl/77", task.DownloadUrl);

        // options fallback for page_range / image_orientation when top is absent.
        var order2 = RunnerTestData.Json("""
        {
          "task_id": "78",
          "download_url": "http://127.0.0.1:5000/dl/78",
          "options": { "page_range": "3", "image_orientation": "portfolio", "duplex": "long_edge" }
        }
        """);
        var task2 = IncomingTask.FromOrder(order2, StationId);
        Assert.Equal("3", task2.PageRange);
        Assert.Equal("auto", task2.ImageOrientation);
        Assert.Equal("long_edge", task2.Duplex);
        Assert.Equal("long-edge", task2.DuplexMode);
        Assert.Equal("http://127.0.0.1:5000/dl/78", task2.Fingerprint);

        // duplex_mode 取 duplex 的短边；source 空串回落 wechat。
        var order3 = RunnerTestData.Json("""
        { "task_id": "79", "duplex": "short-edge", "source": "   ", "uploader_is_admin": 1 }
        """);
        var task3 = IncomingTask.FromOrder(order3, StationId);
        Assert.Equal("short-edge", task3.DuplexMode);
        Assert.Equal("wechat", task3.Source);
        Assert.False(task3.UploaderIsAdmin);
    }

    [Fact]
    public void A_IncomingTask_pages_and_copies_clamping()
    {
        IncomingTask Parse(string json) => IncomingTask.FromOrder(RunnerTestData.Json(json), StationId);

        Assert.Equal(5, Parse("""{"task_id":1,"page_count":0,"pages":5}""").Pages);
        Assert.Equal(4, Parse("""{"task_id":1,"page_count":0,"pages":0,"total_pages":4}""").Pages);
        Assert.Equal(1, Parse("""{"task_id":1,"page_count":"abc"}""").Pages);
        Assert.Equal(1, Parse("""{"task_id":1,"page_count":2.5}""").Pages);
        Assert.Equal(1, Parse("""{"task_id":1,"page_count":true}""").Pages);
        Assert.Equal(6, Parse("""{"task_id":1,"page_count":"6"}""").Pages);
        Assert.Equal(2, Parse("""{"task_id":1,"page_count":2.0}""").Pages);

        Assert.Equal(1, Parse("""{"task_id":1,"copies":0}""").Copies);
        Assert.Equal(4, Parse("""{"task_id":1,"copies":0,"options":{"copies":4}}""").Copies);
        Assert.Equal(1, Parse("""{"task_id":1,"copies":-3}""").Copies);
        Assert.Equal(100, Parse("""{"task_id":1,"copies":101}""").Copies);
        Assert.Equal(7, Parse("""{"task_id":1,"copies":"7"}""").Copies);
        Assert.Equal(2, Parse("""{"task_id":1,"copies":2.0}""").Copies);
        Assert.Equal(1, Parse("""{"task_id":1,"copies":5.5}""").Copies);

        Assert.Equal(6, new IncomingTask { Pages = 3, Copies = 2 }.ExpectedSheets);
        Assert.Equal(1, new IncomingTask { Pages = 0, Copies = 0 }.ExpectedSheets);
    }

    [Fact]
    public void A_IncomingTask_auto_print_and_collate_loose_bools()
    {
        var cases = new (string Raw, bool Expected)[]
        {
            ("true", true), ("false", false), ("0", false), ("0.5", false), ("1", true),
            ("2.9", true), ("-1", true),
            ("\"true\"", true), ("\"false\"", false), ("\"0\"", false), ("\"off\"", false),
            ("\"OFF\"", false), ("\"no\"", false), ("\"No\"", false), ("\"1\"", true),
            ("\"\"", true), ("\"yes\"", true),
        };
        foreach (var (raw, expected) in cases)
        {
            var order = RunnerTestData.Json("{\"task_id\":1,\"auto_print\":" + raw + "}");
            Assert.Equal(expected, IncomingTask.FromOrder(order, StationId).AutoPrint);

            var collateOrder = RunnerTestData.Json("{\"task_id\":1,\"collate\":" + raw + "}");
            Assert.Equal(expected, IncomingTask.FromOrder(collateOrder, StationId).Collate);
        }

        // order null -> options; explicit false at top must NOT fall through to options.
        var optFalse = RunnerTestData.Json("""{"task_id":1,"auto_print":null,"options":{"auto_print":"no"}}""");
        Assert.False(IncomingTask.FromOrder(optFalse, StationId).AutoPrint);

        var topFalse = RunnerTestData.Json("""{"task_id":1,"auto_print":false,"options":{"auto_print":true}}""");
        Assert.False(IncomingTask.FromOrder(topFalse, StationId).AutoPrint);

        var topCollateFalse = RunnerTestData.Json("""{"task_id":1,"collate":false,"options":{"collate":true}}""");
        Assert.False(IncomingTask.FromOrder(topCollateFalse, StationId).Collate);

        var collateDefault = RunnerTestData.Json("""{"task_id":1,"options":{"collate":"0"}}""");
        Assert.False(IncomingTask.FromOrder(collateDefault, StationId).Collate);
    }

    [Fact]
    public void A_IncomingTask_uploader_is_admin_is_strict_json_bool()
    {
        Assert.True(IncomingTask.FromOrder(
            RunnerTestData.Json("""{"task_id":1,"uploader_is_admin":true}"""), StationId).UploaderIsAdmin);

        foreach (var raw in new[] { "\"true\"", "1", "false", "null", "{}" })
        {
            var order = RunnerTestData.Json("{\"task_id\":1,\"uploader_is_admin\":" + raw + "}");
            Assert.False(IncomingTask.FromOrder(order, StationId).UploaderIsAdmin, raw);
        }
    }

    [Fact]
    public void A_IncomingTask_duplex_vocabulary()
    {
        foreach (var word in new[]
                 {
                     "on", "true", "1", "auto", "manual", "long-edge", "short-edge",
                     "long_edge", "short_edge", "duplex", " ON ", "Manual",
                 })
        {
            var order = new JsonObject { ["task_id"] = 1, ["duplex"] = word };
            var task = IncomingTask.FromOrder(order, StationId);
            Assert.False(task.SupportsSimplex, word);
            Assert.True(task.WantsDuplex, word);
        }
        foreach (var word in new[] { "off", "", "false", "0", "simplex", "none", "single", "xyz" })
        {
            var order = new JsonObject { ["task_id"] = 1, ["duplex"] = word };
            var task = IncomingTask.FromOrder(order, StationId);
            Assert.True(task.SupportsSimplex, word);
            Assert.False(task.WantsDuplex, word);
        }
    }

    [Fact]
    public void A_IncomingTask_ppt_options_variants()
    {
        IncomingTask Parse(string json) => IncomingTask.FromOrder(RunnerTestData.Json(json), StationId);

        Assert.Equal("{\"layout\":\"notes\"}",
            Parse("""{"task_id":1,"ppt_options_json":"{\"layout\":\"notes\"}"}""").PptOptionsJson);
        Assert.Equal("{}",
            Parse("""{"task_id":1,"ppt_options_json":""}""").PptOptionsJson);
        Assert.Equal("{\"layout\":\"notes\"}",
            Parse("""{"task_id":1,"ppt_options":"{\"layout\":\"notes\"}"}""").PptOptionsJson);
        Assert.Equal("{\"a\": 1}",
            Parse("""{"task_id":1,"ppt_options":"{\"a\": 1}"}""").PptOptionsJson);
        Assert.Equal("{\"layout\":\"notes\"}",
            Parse("""{"task_id":1,"ppt_options":{"layout":"notes"}}""").PptOptionsJson);
        Assert.Equal("{\"layout\":\"outline\"}",
            Parse("""{"task_id":1,"options":{"ppt_options":{"layout":"outline"}}}""").PptOptionsJson);
        Assert.Equal("{\"b\":2}",
            Parse("""{"task_id":1,"options":{"ppt_options_json":"{\"b\":2}"}}""").PptOptionsJson);
        Assert.Equal("{\"layout\":\"notes\"}",
            Parse("""{"task_id":1,"ppt_options_json":"{\"layout\":\"notes\"}","ppt_options":{"layout":"outline"}}""").PptOptionsJson);

        foreach (var json in new[]
                 {
                     """{"task_id":1,"ppt_options_json":"[]"}""",
                     """{"task_id":1,"ppt_options_json":"not-json"}""",
                     """{"task_id":1,"ppt_options_json":"4"}""",
                     """{"task_id":1,"ppt_options":[]}""",
                     """{"task_id":1,"ppt_options":4}""",
                     """{"task_id":1}""",
                 })
        {
            Assert.Equal("{}", Parse(json).PptOptionsJson);
        }

        // 空对象顶层 ppt_options 按 Python 真值回落 options。
        Assert.Equal("{\"x\":true}",
            Parse("""{"task_id":1,"ppt_options":{},"options":{"ppt_options":{"x":true}}}""").PptOptionsJson);
    }

    [Fact]
    public void A_IncomingTask_batch_id_vectors_and_validation()
    {
        // 向量来自真实 Python: uuid.uuid5(uuid.NAMESPACE_URL, "hn-station|...")。
        Assert.Equal("4e438a4c-4455-5a5c-b3d0-eb886c582d6a",
            IncomingTask.DeriveBatchId("station-modes-01", "ORD-AUTO-1", "101", "abc"));
        Assert.Equal("c0e772e8-789d-5900-8805-1a7a066f4c44",
            IncomingTask.DeriveBatchId("STATION-A-1", "order-1", "task-1"));
        Assert.Equal("c0e772e8-789d-5900-8805-1a7a066f4c44",
            StationIds.DeriveBatchId("STATION-A-1", "order-1", "task-1", ""));
        Assert.NotEqual(
            IncomingTask.DeriveBatchId("STATION-TEST-1", "o1", "t1", "f1"),
            IncomingTask.DeriveBatchId("STATION-TEST-1", "o1", "t1", "f2"));
        Assert.Matches(
            "^[0-9a-f]{8}-[0-9a-f]{4}-5[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$",
            IncomingTask.DeriveBatchId("STATION-TEST-1", "o1", "t1"));

        const string valid = "abcdefab-cdef-4abc-8abc-abcdefabcdef";
        Assert.Equal(valid, IncomingTask.FromOrder(
            new JsonObject { ["task_id"] = 1, ["batch_id"] = valid }, StationId).BatchId);

        var derived = IncomingTask.DeriveBatchId(StationId, "2", "1", "");
        Assert.Equal(derived, IncomingTask.FromOrder(
            new JsonObject { ["task_id"] = 1, ["order_id"] = 2, ["batch_id"] = "NOT-A-UUID" }, StationId).BatchId);
        Assert.Equal(derived, IncomingTask.FromOrder(
            new JsonObject { ["task_id"] = 1, ["order_id"] = 2, ["batch_id"] = valid.ToUpperInvariant() }, StationId).BatchId);

        Assert.Throws<ProtocolException>(() => IncomingTask.FromOrder(
            new JsonObject { ["task_id"] = 1 }, "bad station!"));
        Assert.Throws<ProtocolException>(() => IncomingTask.DeriveBatchId("bad station!", "1", "1"));
    }

    [Fact]
    public void A_RunSummary_json_contract_is_snake_case_and_unescaped()
    {
        var summary = new RunSummary
        {
            Polled = 1,
            Printed = 2,
            Skipped = 3,
            Repaired = 4,
            Failed = 5,
            ReportsSent = 6,
            ReportsPending = 7,
            PullError = "拉单错误",
        };
        summary.Outcomes.Add(new OrderOutcome("b-1", "printed", "详情", true));

        var json = summary.ToJsonObject();
        Assert.Equal(
            new[]
            {
                "polled", "printed", "skipped", "repaired", "failed",
                "reports_sent", "reports_pending", "pull_error", "outcomes",
            },
            json.Select(kv => kv.Key).ToArray());
        var item = json["outcomes"]!.AsArray()[0]!.AsObject();
        Assert.Equal(
            new[] { "batch_id", "action", "detail", "reported" },
            item.Select(kv => kv.Key).ToArray());
        Assert.Equal("b-1", item["batch_id"]!.GetValue<string>());
        Assert.True(item["reported"]!.GetValue<bool>());

        var text = summary.ToJsonString();
        Assert.Contains("拉单错误", text);
        Assert.Contains("详情", text);
        Assert.DoesNotContain("\\u", text);
        var parsed = JsonNode.Parse(text)!.AsObject();
        Assert.Equal(6, parsed["reports_sent"]!.GetValue<int>());
        Assert.Equal(2, parsed["printed"]!.GetValue<int>());
    }

    // ================================================================== B. Dry-run

    [Fact]
    public async Task B_DryRun_simplex_3pages_2copies()
    {
        using var h = new RunnerHarness();
        var order = RunnerTestData.Json("""
        {
          "task_id": 7001, "order_id": 3001, "page_count": 3, "copies": 2,
          "duplex": "off", "file_name": "TEST-simplex.pdf"
        }
        """);
        h.Cloud.EnqueuePull(order);

        var summary = await h.Runner.RunOnceAsync();

        Assert.Equal(1, summary.Polled);
        Assert.Equal(1, summary.Printed);
        Assert.Equal(0, summary.Skipped);
        Assert.Equal(0, summary.Failed);
        var outcome = Assert.Single(summary.Outcomes);
        Assert.Equal("printed", outcome.Action);
        Assert.True(outcome.Reported);
        Assert.True(summary.ReportsSent >= 1);
        Assert.Equal(0, summary.ReportsPending);
        var summaryJson = JsonNode.Parse(summary.ToJsonString())!.AsObject();
        Assert.True(summaryJson["reports_sent"]!.GetValue<int>() >= 1);

        var batch = RunnerTestData.BatchIdOf(order);
        Assert.Equal(batch, outcome.BatchId);
        var record = h.Ledger.GetBatch(batch);
        Assert.NotNull(record);
        Assert.Equal(StationBatchStages.Done, record!.Stage);
        Assert.Equal(6, record.ExpectedSheets);
        Assert.Equal(6, record.CountedSheets);
        Assert.Equal(3, record.PageCount);
        Assert.True(File.Exists(record.DryrunPath));
        using (var doc = new PdfiumGrayDocument(record.DryrunPath))
        {
            Assert.Equal(3, doc.PageCount);
        }

        var success = Assert.Single(h.Cloud.EventsOf(StationEvents.PrintSuccess));
        Assert.Equal(batch, success.BatchId);
        Assert.Equal(StationId, success.StationId);
        Assert.Equal(7001, success.Data["task_id"]!.GetValue<int>());
        Assert.Equal(batch, success.Data["batch_id"]!.GetValue<string>());
        Assert.Equal("3001", success.Data["order_id"]!.GetValue<string>());
        Assert.Equal(3, success.Data["page_count"]!.GetValue<int>());
        Assert.Equal(6, success.Data["sheets"]!.GetValue<int>());
        Assert.True(success.Data["dry_run"]!.GetValue<bool>());
        Assert.Equal("TEST-simplex.pdf", success.Data["file_name"]!.GetValue<string>());
        foreach (var key in new[] { "copies", "duplex", "page_range", "is_admin_print", "owner_name" })
        {
            Assert.False(success.Data.ContainsKey(key), key);
        }

        Assert.False(File.Exists(Path.Combine(h.DataDir, "FAULT")));
        Assert.True(File.Exists(Path.Combine(h.DataDir, "station.alive")));
        var alive = File.ReadAllText(Path.Combine(h.DataDir, "station.alive")).Trim();
        Assert.True(double.TryParse(alive, NumberStyles.Float, CultureInfo.InvariantCulture, out var ts) && ts > 0);
    }

    [Fact]
    public async Task B_DryRun_auto_duplex_4pages_2sheets()
    {
        using var h = new RunnerHarness(duplexMode: "auto");
        var order = RunnerTestData.Order(taskId: "7002", orderId: "3002", pages: 4, duplex: "on");
        h.Cloud.EnqueuePull(order);

        var summary = await h.Runner.RunOnceAsync();

        Assert.Equal(1, summary.Printed);
        var batch = RunnerTestData.BatchIdOf(order);
        var record = h.Ledger.GetBatch(batch)!;
        Assert.Equal(StationBatchStages.Done, record.Stage);
        Assert.Equal(2, record.ExpectedSheets);
        Assert.Equal(2, record.CountedSheets);
        Assert.Equal(4, record.PageCount);
        Assert.Equal("演练自动双面：4 页 × 1 份 = 2 张", record.Note);

        var success = Assert.Single(h.Cloud.EventsOf(StationEvents.PrintSuccess));
        Assert.Equal(2, success.Data["sheets"]!.GetValue<int>());
        Assert.Equal(4, success.Data["page_count"]!.GetValue<int>());
        Assert.True(success.Data["dry_run"]!.GetValue<bool>());
        Assert.False(success.Data.ContainsKey("duplex"));
        Assert.False(success.Data.ContainsKey("copies"));
    }

    [Fact]
    public async Task B_DryRun_manual_3pages_awaiting_then_confirm()
    {
        using var h = new RunnerHarness(duplexMode: "manual");
        var order = RunnerTestData.Json("""
        {
          "task_id": 7003, "order_id": 3003, "page_count": 3, "copies": 1,
          "duplex": "on", "file_name": "TEST-manual.pdf"
        }
        """);
        var batch = RunnerTestData.BatchIdOf(order);
        h.Cloud.EnqueuePull(order);

        var s1 = await h.Runner.RunOnceAsync();
        Assert.Equal(1, s1.Polled);
        Assert.Equal(0, s1.Printed);
        Assert.Equal(0, s1.Failed);
        var outcome = Assert.Single(s1.Outcomes);
        Assert.Equal("awaiting_flip", outcome.Action);
        Assert.Equal(batch, outcome.BatchId);
        Assert.True(h.Runner.AwaitingFlip);
        var info = h.Runner.AwaitingFlipInfo;
        Assert.NotNull(info);
        Assert.Equal(batch, info!.BatchId);
        Assert.Equal("7003", info.TaskId);
        Assert.Equal("3003", info.OrderId);
        Assert.Equal("TEST-manual.pdf", info.FileName);
        Assert.Equal(2, info.Sheets);
        Assert.Equal(3, info.TotalPages);
        Assert.Equal(3, info.EffectivePages);
        Assert.True(info.DryRun);
        Assert.True(info.EnteredAt > 0);
        Assert.Equal(1, h.Cloud.PullCalls);

        var record = h.Ledger.GetBatch(batch)!;
        Assert.Equal(StationBatchStages.AwaitingFlip, record.Stage);
        Assert.Equal(2, record.ExpectedSheets);
        Assert.Equal(3, record.PageCount);
        var pass1 = Assert.Single(h.Cloud.EventsOf(StationEvents.Pass1Done));
        Assert.Equal(batch, pass1.BatchId);
        Assert.Equal(7003, pass1.Data["task_id"]!.GetValue<int>());
        Assert.Equal(batch, pass1.Data["batch_id"]!.GetValue<string>());
        Assert.Equal("3003", pass1.Data["order_id"]!.GetValue<string>());
        Assert.Equal(2, pass1.Data["sheets_expected"]!.GetValue<int>());
        Assert.Equal(2, pass1.Data["sheets_counted"]!.GetValue<int>());
        Assert.Equal("TEST-manual.pdf", pass1.Data["file_name"]!.GetValue<string>());
        Assert.Empty(h.Cloud.EventsOf(StationEvents.PrintSuccess));
        Assert.Empty(h.Cloud.EventsOf(StationEvents.Pass2Start));

        // 未确认前再跑一轮：不自动打第 2 趟、不拉新单。
        var s2 = await h.Runner.RunOnceAsync();
        Assert.Equal(0, s2.Polled);
        Assert.Equal(1, h.Cloud.PullCalls);
        Assert.True(h.Runner.AwaitingFlip);
        Assert.Empty(h.Cloud.EventsOf(StationEvents.Pass2Start));

        // flip_confirm（cmd_id 允许 cmd- 前缀的非 UUID）：先 ACK，再执行第 2 趟。
        h.Cloud.EnqueueCommand(RunnerTestData.Cmd(
            "flip_confirm", cmdId: "cmd-confirm-1", taskId: 7003, orderId: 3003, batchId: batch));
        var s3 = await h.Runner.RunOnceAsync();
        Assert.Equal(1, s3.Printed);
        Assert.Equal(0, s3.Failed);
        Assert.False(h.Runner.AwaitingFlip);
        Assert.Null(h.Runner.AwaitingFlipInfo);
        Assert.Contains(h.Cloud.Acks, a => a == ("cmd-confirm-1", true, "已收到翻纸确认，开始第 2 趟"));

        var timeline = h.Cloud.Timeline;
        var ackIdx = timeline.FindIndex(x => x.StartsWith("ack:cmd-confirm-1:true", StringComparison.Ordinal));
        var pass2Idx = timeline.FindIndex(x => x == "report:" + StationEvents.Pass2Start);
        Assert.True(ackIdx >= 0 && pass2Idx > ackIdx, string.Join(" | ", timeline));

        var pass2 = Assert.Single(h.Cloud.EventsOf(StationEvents.Pass2Start));
        Assert.Equal(7003, pass2.Data["task_id"]!.GetValue<int>());
        Assert.Equal(batch, pass2.Data["batch_id"]!.GetValue<string>());

        var done = h.Ledger.GetBatch(batch)!;
        Assert.Equal(StationBatchStages.Done, done.Stage);
        Assert.Equal(3, done.PageCount);
        Assert.Equal(2, done.ExpectedSheets);
        Assert.Equal(2, done.CountedSheets);
        var success = Assert.Single(h.Cloud.EventsOf(StationEvents.PrintSuccess));
        Assert.True(success.Data["dry_run"]!.GetValue<bool>());
        Assert.Equal(2, success.Data["sheets"]!.GetValue<int>());
        Assert.Equal(3, success.Data["page_count"]!.GetValue<int>());
        Assert.Equal(7003, success.Data["task_id"]!.GetValue<int>());
        Assert.False(success.Data.ContainsKey("duplex"));
    }

    [Fact]
    public async Task B_DryRun_manual_1page_duplex_forced_simplex()
    {
        using var h = new RunnerHarness(duplexMode: "manual");
        var order = RunnerTestData.Json("""
        {"task_id": 7004, "order_id": 3004, "page_count": 1, "copies": 1, "duplex": "on", "file_name": "TEST-one.pdf"}
        """);
        var batch = RunnerTestData.BatchIdOf(order);
        h.Cloud.EnqueuePull(order);

        var summary = await h.Runner.RunOnceAsync();

        Assert.Equal(1, summary.Printed);
        Assert.False(h.Runner.AwaitingFlip);
        var record = h.Ledger.GetBatch(batch)!;
        Assert.Equal(StationBatchStages.Done, record.Stage);
        Assert.Equal(1, record.ExpectedSheets);
        Assert.Equal(1, record.PageCount);
        Assert.Equal("T3 dry-run；页数来自任务字段", record.Note);
        Assert.Empty(h.Cloud.EventsOf(StationEvents.Pass1Done));
        var success = Assert.Single(h.Cloud.EventsOf(StationEvents.PrintSuccess));
        Assert.Equal(1, success.Data["sheets"]!.GetValue<int>());
    }

    [Fact]
    public async Task B_DryRun_manual_flip_skip_remedy_and_continue()
    {
        using var h = new RunnerHarness(duplexMode: "manual");
        var order = RunnerTestData.Json("""
        {
          "task_id": 7005, "order_id": 3005, "page_count": 3, "copies": 1,
          "duplex": "on", "file_name": "顾客单.pdf"
        }
        """);
        var batch = RunnerTestData.BatchIdOf(order);
        h.Cloud.EnqueuePull(order);
        var s1 = await h.Runner.RunOnceAsync();
        Assert.Equal("awaiting_flip", Assert.Single(s1.Outcomes).Action);

        h.Cloud.EnqueueCommand(RunnerTestData.Cmd(
            "flip_skip",
            cmdId: "cmd-skip-1",
            taskId: 7005,
            orderId: 3005,
            batchId: batch,
            payload: new JsonObject { ["reason"] = "纸盒空了稍后补打" }));
        var s2 = await h.Runner.RunOnceAsync();

        Assert.Equal(1, s2.Skipped);
        Assert.Equal(0, s2.Failed);
        Assert.Equal(0, s2.Printed);
        Assert.False(h.Runner.AwaitingFlip);
        var outcome = Assert.Single(s2.Outcomes);
        Assert.Equal("skip", outcome.Action);
        var expectedNote = "[REMEDY_SKIP] 纸盒空了稍后补打（已记入半成品补救，未判失败）";
        Assert.Equal(expectedNote, outcome.Detail);
        Assert.Contains(h.Cloud.Acks, a => a == ("cmd-skip-1", true, "已跳过第 2 趟，记入半成品补救（不判失败）"));

        var record = h.Ledger.GetBatch(batch)!;
        Assert.Equal(StationBatchStages.Aborted, record.Stage);
        Assert.Equal(expectedNote, record.Note);
        Assert.Empty(h.Cloud.EventsOf(StationEvents.PrintFail));
        Assert.Empty(h.Cloud.EventsOf(StationEvents.Pass2Start));
        Assert.Empty(h.Cloud.EventsOf(StationEvents.PrintSuccess));
        Assert.False(File.Exists(Path.Combine(h.DataDir, "FAULT")));

        var remedyPath = Path.Combine(h.DataDir, "remedy_pending.json");
        Assert.True(File.Exists(remedyPath));
        var remedyText = File.ReadAllText(remedyPath, Encoding.UTF8);
        Assert.Contains("顾客单.pdf", remedyText);
        Assert.DoesNotContain("\\u", remedyText);
        var items = JsonNode.Parse(remedyText)!.AsArray();
        var item = Assert.Single(items)!.AsObject();
        Assert.Equal(batch, item["batch_id"]!.GetValue<string>());
        Assert.Equal("7005", item["task_id"]!.GetValue<string>());
        Assert.Equal("3005", item["order_id"]!.GetValue<string>());
        Assert.Equal("顾客单.pdf", item["file_name"]!.GetValue<string>());
        Assert.Equal(2, item["sheets"]!.GetValue<int>());
        Assert.Contains("[REMEDY_SKIP]", item["reason"]!.GetValue<string>());
        Assert.Matches(@"^\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}$", item["created_at"]!.GetValue<string>());

        // 释放后下一轮可领新单。
        var order2 = RunnerTestData.Order(taskId: "7006", orderId: "3006", pages: 1);
        h.Cloud.EnqueuePull(order2);
        var s3 = await h.Runner.RunOnceAsync();
        Assert.Equal(1, s3.Polled);
        Assert.Equal(1, s3.Printed);
        Assert.Equal(StationBatchStages.Done, h.Ledger.GetBatch(RunnerTestData.BatchIdOf(order2))!.Stage);
    }

    [Fact]
    public async Task B_DryRun_remedy_file_keeps_last_200()
    {
        using var h = new RunnerHarness(duplexMode: "manual");
        var remedyPath = Path.Combine(h.DataDir, "remedy_pending.json");
        var seeded = new JsonArray();
        for (var i = 0; i < 205; i++)
        {
            seeded.Add(new JsonObject { ["batch_id"] = $"old-{i}", ["reason"] = "seed" });
        }
        File.WriteAllText(remedyPath, seeded.ToJsonString(), new UTF8Encoding(false));

        var order = RunnerTestData.Order(taskId: "7010", orderId: "3010", pages: 3, duplex: "on");
        var batch = RunnerTestData.BatchIdOf(order);
        h.Cloud.EnqueuePull(order);
        var s1 = await h.Runner.RunOnceAsync();
        Assert.True(h.Runner.AwaitingFlip);

        var outcome = await h.Runner.SkipFlipAsync("收尾");
        Assert.NotNull(outcome);
        Assert.Equal("skip", outcome!.Action);

        var items = JsonNode.Parse(File.ReadAllText(remedyPath, Encoding.UTF8))!.AsArray();
        Assert.Equal(200, items.Count);
        Assert.Equal(batch, items[^1]!["batch_id"]!.GetValue<string>());
        Assert.Equal("old-6", items[0]!["batch_id"]!.GetValue<string>());
    }

    [Fact]
    public async Task B_DryRun_manual_simplex_pages_affects_sheets_when_nup_not_applicable()
    {
        using var h = new RunnerHarness(duplexMode: "manual");
        var order = RunnerTestData.Json("""
        {
          "task_id": 7011, "order_id": 3011, "page_count": 4, "copies": 1,
          "duplex": "on", "file_name": "TEST-deck.pptx", "simplex_pages": "1"
        }
        """);
        var batch = RunnerTestData.BatchIdOf(order);
        h.Cloud.EnqueuePull(order);
        var summary = await h.Runner.RunOnceAsync();
        Assert.Equal("awaiting_flip", Assert.Single(summary.Outcomes).Action);
        var record = h.Ledger.GetBatch(batch)!;
        Assert.Equal(StationBatchStages.AwaitingFlip, record.Stage);
        Assert.Equal(3, record.ExpectedSheets);
        Assert.Equal(3, h.Runner.AwaitingFlipInfo!.Sheets);
        var pass1 = Assert.Single(h.Cloud.EventsOf(StationEvents.Pass1Done));
        Assert.Equal(3, pass1.Data["sheets_expected"]!.GetValue<int>());
        Assert.Equal(3, pass1.Data["sheets_counted"]!.GetValue<int>());

        // Nup 适用（.pdf）时 dry-run 手动计划忽略 simplex_pages。
        var order2 = RunnerTestData.Json("""
        {
          "task_id": 7012, "order_id": 3012, "page_count": 4, "copies": 1,
          "duplex": "on", "file_name": "TEST-doc.pdf", "simplex_pages": "1"
        }
        """);
        h.Cloud.EnqueueCommand(RunnerTestData.Cmd(
            "flip_skip", cmdId: "cmd-skip-2", batchId: batch, taskId: 7011));
        await h.Runner.RunOnceAsync();
        h.Cloud.EnqueuePull(order2);
        var s2 = await h.Runner.RunOnceAsync();
        Assert.Equal("awaiting_flip", Assert.Single(s2.Outcomes).Action);
        Assert.Equal(2, h.Ledger.GetBatch(RunnerTestData.BatchIdOf(order2))!.ExpectedSheets);
    }

    [Fact]
    public async Task B_DryRun_duplicate_done_skips_without_rerender()
    {
        int renders = 0;
        using var h = new RunnerHarness(renderer: (ledger, batchId, cfg, pages) =>
        {
            Interlocked.Increment(ref renders);
            return DryRunPdf.RenderBatch(ledger, batchId, cfg.DataDirPath, pages, title: "TEST");
        });
        var order = RunnerTestData.Order(taskId: "7020", orderId: "3020", pages: 2);
        h.Cloud.EnqueuePull(order);

        var s1 = await h.Runner.RunOnceAsync();
        Assert.Equal(1, s1.Printed);
        Assert.Equal(1, renders);

        h.Cloud.EnqueuePull(order);
        var s2 = await h.Runner.RunOnceAsync();
        Assert.Equal(0, s2.Printed);
        Assert.Equal(1, s2.Skipped);
        Assert.Equal(1, renders);
        var outcome = Assert.Single(s2.Outcomes);
        Assert.Equal("skip", outcome.Action);
        Assert.Contains("账本 DONE", outcome.Detail);
        Assert.Contains("已发送", outcome.Detail);
        Assert.Single(h.Cloud.EventsOf(StationEvents.PrintSuccess));

        // 同一次拉单里重复投递同一任务：只出一次纸、只发一条 print_success。
        var order2 = RunnerTestData.Order(taskId: "7021", orderId: "3021", pages: 2);
        h.Cloud.EnqueuePull(order2, (JsonObject)order2.DeepClone());
        var s3 = await h.Runner.RunOnceAsync();
        Assert.Equal(1, s3.Printed);
        Assert.Equal(1, s3.Skipped);
        Assert.Equal(2, renders);
        Assert.Equal(2, h.Cloud.EventsOf(StationEvents.PrintSuccess).Count);
    }

    [Fact]
    public async Task B_DryRun_restart_recovery_aborts_without_fault_and_skips_redelivery()
    {
        using var h = new RunnerHarness();
        var order = RunnerTestData.Order(taskId: "7030", orderId: "3030", pages: 2);
        var batch = RunnerTestData.BatchIdOf(order);
        h.Ledger.BeginBatch(batch, orderId: "3030", taskIds: new[] { "7030" }, expectedSheets: 2, pageCount: 2);
        h.Ledger.SetStage(batch, StationBatchStages.PrintingPass1);

        // 模拟重启：关闭旧账本/云端，用同一 data_dir 新建 runner。
        h.Cloud.Close();
        h.Ledger.Close();
        var ledger2 = new StationLedger(h.Config.LedgerPath, h.Config.StationId);
        var cloud2 = new FakeCloud(h.Config, ledger2);
        var printer2 = new FakePrinter();
        var renders2 = 0;
        var runner2 = new StationRunner(
            h.Config,
            ledger2,
            cloud2,
            printer: printer2,
            renderer: (ledger, batchId, cfg, pages) =>
            {
                Interlocked.Increment(ref renders2);
                return DryRunPdf.RenderBatch(ledger, batchId, cfg.DataDirPath, pages, title: "TEST");
            },
            log: h.Log);
        try
        {
            cloud2.EnqueuePull(order);
            var summary = await runner2.RunOnceAsync();

            Assert.Equal("", summary.PullError);
            Assert.Equal(1, summary.Polled);
            Assert.Equal(1, summary.Skipped);
            Assert.Equal(0, summary.Failed);
            Assert.Equal(0, renders2);
            Assert.Equal(1, cloud2.PullCalls);
            Assert.Empty(printer2.PrintPdfCalls);
            var record = ledger2.GetBatch(batch)!;
            Assert.Equal(StationBatchStages.Aborted, record.Stage);
            Assert.Contains("重启恢复：批次停在 printing_pass1", record.Note);
            Assert.Contains("不自动重打", record.Note);
            Assert.False(File.Exists(Path.Combine(h.DataDir, "FAULT")));
            var outcome = Assert.Single(summary.Outcomes);
            Assert.Equal("skip", outcome.Action);
            Assert.Equal("账本 aborted，不自动重打", outcome.Detail);
            Assert.True(h.Log.HasLevel("WARNING", batch));
        }
        finally
        {
            runner2.Dispose();
            cloud2.Close();
            ledger2.Dispose();
        }
    }

    [Fact]
    public async Task B_DryRun_renderer_failure_fails_with_print_fail()
    {
        var renders = 0;
        using var h = new RunnerHarness(renderer: (ledger, batchId, cfg, pages) =>
        {
            Interlocked.Increment(ref renders);
            throw new InvalidOperationException("boom");
        });
        var order = RunnerTestData.Order(taskId: "7040", orderId: "3040", pages: 2);
        var batch = RunnerTestData.BatchIdOf(order);
        h.Cloud.EnqueuePull(order);

        var summary = await h.Runner.RunOnceAsync();
        Assert.Equal(1, summary.Failed);
        var outcome = Assert.Single(summary.Outcomes);
        Assert.Equal("failed", outcome.Action);
        Assert.Contains("dry-run 渲染失败：boom", outcome.Detail);
        Assert.Equal(1, renders);

        var record = h.Ledger.GetBatch(batch)!;
        Assert.Equal(StationBatchStages.Aborted, record.Stage);
        Assert.Equal("T3 dry-run 渲染失败", record.Note);
        var fail = Assert.Single(h.Cloud.EventsOf(StationEvents.PrintFail));
        Assert.Equal("DRYRUN_RENDER_FAILED", fail.Data["code"]!.GetValue<string>());
        Assert.Contains("dry-run 渲染失败：boom", fail.Data["message"]!.GetValue<string>());
        Assert.Equal(7040, fail.Data["task_id"]!.GetValue<int>());
        Assert.False(File.Exists(Path.Combine(h.DataDir, "FAULT")));

        h.Cloud.EnqueuePull(order);
        var s2 = await h.Runner.RunOnceAsync();
        Assert.Equal(1, s2.Skipped);
        Assert.Equal(1, renders);
    }

    // ================================================================== C. Ledger / recovery

    [Fact]
    public async Task C_RealRecovery_aborts_writes_fault_and_stops_then_clear_fault_resumes()
    {
        using var h = new RunnerHarness(dryRun: false);
        var order = RunnerTestData.Order(
            taskId: "7201", orderId: "3201", fileName: "顾客秘密文件.pdf", pages: 3,
            md5: RunnerTestData.Md5Hex("PK crash-body"));
        var batch = RunnerTestData.BatchIdOf(order);
        h.Ledger.BeginBatch(batch, orderId: "3201", taskIds: new[] { "7201" }, expectedSheets: 3, pageCount: 3, note: "simulate crash");
        h.Ledger.SetStage(batch, StationBatchStages.PrintingPass1);
        h.Cloud.EnqueuePull(order);

        var summary = await h.Runner.RunOnceAsync();

        Assert.True(h.Runner.Faulted);
        Assert.Contains("站点处于 fault", summary.PullError);
        Assert.Contains("重启恢复发现 1 个未完成批次已 aborted", summary.PullError);
        Assert.Equal(0, summary.Polled);
        Assert.Equal(0, summary.Failed);
        var record = h.Ledger.GetBatch(batch)!;
        Assert.Equal(StationBatchStages.Aborted, record.Stage);
        Assert.Contains("重启恢复：批次停在 printing_pass1", record.Note);
        Assert.Contains("按设计 §6.5 不自动重打", record.Note);
        Assert.Equal(0, h.Cloud.FlushCount);
        Assert.Equal(0, h.Cloud.CommandPollCalls);
        Assert.Equal(0, h.Cloud.PullCalls);
        Assert.Empty(h.Cloud.EventsOf(StationEvents.PrintSuccess));
        Assert.Empty(h.Cloud.EventsOf(StationEvents.PrintFail));

        var faultPath = Path.Combine(h.DataDir, "FAULT");
        Assert.True(File.Exists(faultPath));
        var faultText = File.ReadAllText(faultPath, Encoding.UTF8);
        Assert.Contains(batch, faultText);
        Assert.DoesNotContain("顾客秘密文件.pdf", faultText);
        Assert.DoesNotContain("顾客秘密文件", faultText);
        Assert.Empty(h.Printer.PrintPdfCalls);
        Assert.Empty(h.Printer.PrepareCalls);
        Assert.True(h.Log.HasLevel("WARNING", batch));
        Assert.Contains(h.Log.Entries, e => e.Message.Contains("重启恢复") && e.Message.Contains("printing_pass1"));
        Assert.Contains(h.Cloud.EventsOf(StationEvents.StationState), m => m.Data["paused"]!.GetValue<bool>());
        Assert.Contains(batch, h.Log.Entries.First(e => e.Level == "WARNING" && e.Message.Contains(batch)).Message);

        // 人工删除 FAULT 后：下一轮恢复拉单；账本 aborted 仍不重打。
        File.Delete(faultPath);
        var s2 = await h.Runner.RunOnceAsync();
        Assert.False(h.Runner.Faulted);
        Assert.Equal("", s2.PullError);
        Assert.Equal(1, s2.Polled);
        Assert.Equal(1, s2.Skipped);
        Assert.Equal(0, s2.Failed);
        Assert.Equal(1, h.Cloud.PullCalls);
        Assert.Empty(h.Printer.PrepareCalls);
        Assert.Empty(h.Printer.PrintPdfCalls);
        var outcome = Assert.Single(s2.Outcomes);
        Assert.Equal("skip", outcome.Action);
        Assert.Equal("账本 aborted，不自动重打", outcome.Detail);
        var states = h.Cloud.EventsOf(StationEvents.StationState);
        Assert.Contains(states, m => m.Data["paused"]!.GetValue<bool>() == false);
    }

    [Fact]
    public async Task C_DryRun_FAULT_stops_pull_and_clearing_fault_recovers()
    {
        using var h = new RunnerHarness(dryRun: true);
        var faultPath = Path.Combine(h.DataDir, "FAULT");
        File.WriteAllText(faultPath, "TEST-PARTIAL_PRINT 等待人工核对", Encoding.UTF8);
        var order = RunnerTestData.Order(taskId: "7211", orderId: "3211", pages: 2);
        var batch = RunnerTestData.BatchIdOf(order);
        h.Cloud.EnqueuePull(order);

        var blocked = await h.Runner.RunOnceAsync();
        Assert.True(h.Runner.Faulted);
        Assert.Contains("站点处于 fault", blocked.PullError);
        Assert.Contains("TEST-PARTIAL_PRINT", blocked.PullError);
        Assert.Equal(0, blocked.Polled);
        Assert.Equal(0, blocked.Printed);
        Assert.Equal(0, h.Cloud.PullCalls);
        Assert.Null(h.Ledger.GetBatch(batch));
        Assert.Empty(h.Cloud.EventsOf(StationEvents.PrintSuccess));

        File.Delete(faultPath);
        var recovered = await h.Runner.RunOnceAsync();
        Assert.False(h.Runner.Faulted);
        Assert.Equal("", recovered.PullError);
        Assert.Equal(1, recovered.Polled);
        Assert.Equal(1, recovered.Printed);
        Assert.Equal(1, h.Cloud.PullCalls);
        Assert.Equal(StationBatchStages.Done, h.Ledger.GetBatch(batch)!.Stage);
        Assert.Single(h.Cloud.EventsOf(StationEvents.PrintSuccess));
    }

    [Fact]
    public async Task C_HandleDone_sent_skips_without_render_or_print()
    {
        using var h = new RunnerHarness(renderer: (_, _, _, _) => throw new InvalidOperationException("renderer must not run"));
        var order = RunnerTestData.Order(taskId: "801", orderId: "9001", pages: 2);
        var task = IncomingTask.FromOrder(order, StationId);
        h.Ledger.BeginBatch(task.BatchId, task.OrderId, new[] { task.TaskId }, expectedSheets: 2, pageCount: 2);
        h.Ledger.SetStage(task.BatchId, StationBatchStages.PrintingPass1);
        var message = ProtocolMessages.BuildPush(
            StationEvents.PrintSuccess,
            new JsonObject
            {
                ["task_id"] = 801, ["batch_id"] = task.BatchId, ["order_id"] = task.OrderId,
                ["page_count"] = 2, ["sheets"] = 2, ["dry_run"] = true, ["file_name"] = task.FileName,
            },
            batchId: task.BatchId, stationId: StationId);
        h.Ledger.FinishSuccess(task.BatchId, "/tmp/seed.pdf", 2, 2, message, "seed");
        h.Ledger.MarkOutboxSent(message.MessageId);
        h.Cloud.EnqueuePull(order);

        var summary = await h.Runner.RunOnceAsync();

        Assert.Equal(0, summary.Printed);
        Assert.Equal(1, summary.Skipped);
        var outcome = Assert.Single(summary.Outcomes);
        Assert.Equal("skip", outcome.Action);
        Assert.Equal("账本 DONE 且 print_success 已发送，重启不重复出纸", outcome.Detail);
        Assert.Empty(h.Cloud.EventsOf(StationEvents.PrintSuccess));
        Assert.Empty(h.Printer.PrintPdfCalls);
        Assert.Empty(h.Printer.PrepareCalls);
        Assert.Equal("sent", h.Ledger.PrintSuccessState(task.BatchId));
    }

    [Fact]
    public async Task C_HandleDone_pending_forces_flush_and_reports()
    {
        using var h = new RunnerHarness(renderer: (_, _, _, _) => throw new InvalidOperationException("renderer must not run"));
        var order = RunnerTestData.Order(taskId: "802", orderId: "9002", pages: 2);
        var task = IncomingTask.FromOrder(order, StationId);
        h.Ledger.BeginBatch(task.BatchId, task.OrderId, new[] { task.TaskId }, expectedSheets: 2, pageCount: 2);
        h.Ledger.SetStage(task.BatchId, StationBatchStages.PrintingPass1);
        var message = ProtocolMessages.BuildPush(
            StationEvents.PrintSuccess,
            new JsonObject
            {
                ["task_id"] = 802, ["batch_id"] = task.BatchId, ["order_id"] = task.OrderId,
                ["page_count"] = 2, ["sheets"] = 2, ["dry_run"] = true, ["file_name"] = task.FileName,
            },
            batchId: task.BatchId, stationId: StationId);
        h.Ledger.FinishSuccess(task.BatchId, "/tmp/seed.pdf", 2, 2, message, "seed");
        var forced = false;
        h.Cloud.OnFlush = (force, _) =>
        {
            if (force) forced = true;
            return new FlushResult(0, 0, 1);
        };
        h.Cloud.EnqueuePull(order);

        var summary = await h.Runner.RunOnceAsync();

        Assert.Equal(0, summary.Printed);
        Assert.Equal(1, summary.Repaired);
        var outcome = Assert.Single(summary.Outcomes);
        Assert.Equal("repaired", outcome.Action);
        Assert.Equal("账本 DONE，补发 print_success（pending）", outcome.Detail);
        Assert.False(outcome.Reported);
        Assert.True(forced);
        Assert.Empty(h.Cloud.EventsOf(StationEvents.PrintSuccess));
        Assert.Empty(h.Printer.PrintPdfCalls);
        Assert.Empty(h.Printer.PrepareCalls);
    }

    [Fact]
    public async Task C_HandleDone_missing_rebuilds_print_success_dry()
    {
        using var h = new RunnerHarness(renderer: (_, _, _, _) => throw new InvalidOperationException("renderer must not run"));
        var order = RunnerTestData.Order(taskId: "803", orderId: "9003", pages: 2);
        var task = IncomingTask.FromOrder(order, StationId);
        h.Ledger.BeginBatch(task.BatchId, task.OrderId, new[] { task.TaskId }, expectedSheets: 2, pageCount: 2);
        h.Ledger.SetStage(task.BatchId, StationBatchStages.Done);
        Assert.Equal("missing", h.Ledger.PrintSuccessState(task.BatchId));
        h.Cloud.EnqueuePull(order);

        var summary = await h.Runner.RunOnceAsync();

        Assert.Equal(0, summary.Printed);
        Assert.Equal(1, summary.Repaired);
        var outcome = Assert.Single(summary.Outcomes);
        Assert.Equal("repaired", outcome.Action);
        Assert.Equal("账本 DONE 但缺少 print_success，已补建并补发", outcome.Detail);
        Assert.True(outcome.Reported);
        var success = Assert.Single(h.Cloud.EventsOf(StationEvents.PrintSuccess));
        Assert.Equal(803, success.Data["task_id"]!.GetValue<int>());
        Assert.Equal(task.BatchId, success.Data["batch_id"]!.GetValue<string>());
        Assert.Equal("9003", success.Data["order_id"]!.GetValue<string>());
        Assert.Equal(2, success.Data["page_count"]!.GetValue<int>());
        Assert.Equal(2, success.Data["sheets"]!.GetValue<int>());
        Assert.True(success.Data["dry_run"]!.GetValue<bool>());
        Assert.Equal("TEST-doc.pdf", success.Data["file_name"]!.GetValue<string>());
        Assert.False(success.Data.ContainsKey("copies"));
        Assert.False(success.Data.ContainsKey("owner_name"));
        Assert.Equal("sent", h.Ledger.PrintSuccessState(task.BatchId));
        Assert.Empty(h.Printer.PrintPdfCalls);
        Assert.Empty(h.Printer.PrepareCalls);
    }

    [Fact]
    public async Task C_HandleDone_missing_rebuilds_print_success_real()
    {
        using var h = new RunnerHarness(dryRun: false, renderer: (_, _, _, _) => throw new InvalidOperationException("renderer must not run"));
        var order = RunnerTestData.Order(taskId: "804", orderId: "9004", pages: 3, copies: 2, fileName: "TEST-done.pdf");
        order["owner_name"] = "张三";
        order["is_admin_print"] = true;
        var task = IncomingTask.FromOrder(order, StationId);
        h.Ledger.BeginBatch(task.BatchId, task.OrderId, new[] { task.TaskId }, expectedSheets: 0, pageCount: 0, note: "seed");
        h.Ledger.SetPlan(task.BatchId, 6, 3, "seed");
        h.Ledger.SetStage(task.BatchId, StationBatchStages.Done);
        Assert.Equal("missing", h.Ledger.PrintSuccessState(task.BatchId));
        h.Cloud.EnqueuePull(order);

        var summary = await h.Runner.RunOnceAsync();

        Assert.Equal(1, summary.Repaired);
        var outcome = Assert.Single(summary.Outcomes);
        Assert.Equal("repaired", outcome.Action);
        Assert.True(outcome.Reported);
        var success = Assert.Single(h.Cloud.EventsOf(StationEvents.PrintSuccess));
        Assert.Equal(804, success.Data["task_id"]!.GetValue<int>());
        Assert.Equal(3, success.Data["page_count"]!.GetValue<int>());
        Assert.Equal(6, success.Data["sheets"]!.GetValue<int>());
        Assert.False(success.Data["dry_run"]!.GetValue<bool>());
        Assert.Equal(2, success.Data["copies"]!.GetValue<int>());
        Assert.Equal("off", success.Data["duplex"]!.GetValue<string>());
        Assert.Equal("", success.Data["page_range"]!.GetValue<string>());
        Assert.True(success.Data["is_admin_print"]!.GetValue<bool>());
        Assert.Equal("张三", success.Data["owner_name"]!.GetValue<string>());
        Assert.Empty(h.Printer.PrintPdfCalls);
        Assert.Empty(h.Printer.PrepareCalls);
    }

    [Fact]
    public async Task C_FinishAborted_keeps_print_fail_in_outbox()
    {
        using var h = new RunnerHarness(renderer: (_, _, _, _) => throw new InvalidOperationException("boom"));
        h.Cloud.OnFlush = (_, _) => new FlushResult(0, 0, h.Ledger.OutboxPendingCount());
        var order = RunnerTestData.Order(taskId: "805", orderId: "9005", pages: 1);
        var batch = RunnerTestData.BatchIdOf(order);
        h.Cloud.EnqueuePull(order);

        var summary = await h.Runner.RunOnceAsync();
        Assert.Equal(1, summary.Failed);
        Assert.Equal(StationBatchStages.Aborted, h.Ledger.GetBatch(batch)!.Stage);

        var pending = h.Ledger.PendingOutbox();
        var entry = Assert.Single(pending);
        Assert.Equal("print_fail", entry.EventType);
        Assert.Equal(batch, entry.BatchId);
        var decoded = StationProtocolCodec.DecodeMessage(entry.Payload);
        Assert.Equal(StationEvents.PrintFail, decoded.Type);
        Assert.Equal(batch, decoded.BatchId);
        Assert.Equal(StationId, decoded.StationId);
        Assert.Equal("DRYRUN_RENDER_FAILED", decoded.Data["code"]!.GetValue<string>());
        Assert.Contains("dry-run 渲染失败：boom", decoded.Data["message"]!.GetValue<string>());
        Assert.Equal(805, decoded.Data["task_id"]!.GetValue<int>());
        // dry-run 失败事件口径与 Python `_fail` 一致：携带 task_id/batch_id/code/message，不带 order_id。
        Assert.False(decoded.Data.ContainsKey("order_id"));
    }

    // ================================================================== D. Real printing

    [Fact]
    public async Task D_Real_success_simplex_page_range_options_and_success_message()
    {
        using var h = new RunnerHarness(dryRun: false, duplexMode: "none");
        var contentMd5 = RunnerTestData.Md5Hex("PK fake docx body");
        var order = RunnerTestData.Json($$"""
        {
          "task_id": 7001, "order_id": 3001, "page_count": 5, "copies": 2,
          "duplex": "off", "file_name": "TEST-ok.docx",
          "download_url": "http://127.0.0.1:5000/dl/ok",
          "source_md5": "{{contentMd5}}",
          "source_sha256": " AABBCCDD ",
          "page_range": "1,3-4", "color_mode": "color", "pages_per_sheet": 4,
          "collate": false, "ppt_options_json": "{\"layout\":\"notes\"}",
          "simplex_pages": "2", "image_orientation": "landscape",
          "uploader_is_admin": true, "owner_name": " 张三 ", "is_admin_print": true
        }
        """);
        var batch = RunnerTestData.BatchIdOf(order);
        h.Printer.TotalPages = 5;
        h.Printer.EffectivePages = new[] { 1, 3, 4 };
        h.Printer.SourcePages = new[] { 1, 3, 4 };
        h.Printer.NupApplied = false;
        h.Cloud.EnqueuePull(order);

        var summary = await h.Runner.RunOnceAsync();

        Assert.Equal(1, summary.Polled);
        Assert.Equal(1, summary.Printed);
        Assert.Equal(0, summary.Failed);
        var outcome = Assert.Single(summary.Outcomes);
        Assert.Equal("printed", outcome.Action);
        Assert.True(outcome.Reported);
        Assert.Equal(batch, outcome.BatchId);
        Assert.True(summary.ReportsSent >= 1);
        Assert.Equal(0, summary.ReportsPending);

        var download = Assert.Single(h.Cloud.Downloads);
        var sourcePath = Path.Combine(h.Config.FilesDir, contentMd5 + ".docx");
        Assert.Equal("http://127.0.0.1:5000/dl/ok", download.Url);
        Assert.Equal(sourcePath, download.DestinationPath);
        Assert.Equal(100L * 1024 * 1024, download.MaxBytes);
        Assert.Equal("aabbccdd", download.ExpectedSha256);
        Assert.Equal(contentMd5, download.ExpectedMd5);
        Assert.True(File.Exists(sourcePath));

        var prepare = Assert.Single(h.Printer.PrepareCalls);
        var finalPdf = Path.Combine(h.Config.FilesDir, contentMd5 + ".pdf");
        Assert.Equal(sourcePath, prepare.SourcePath);
        Assert.Equal(finalPdf, prepare.OutputPdfPath);
        Assert.Equal(contentMd5, prepare.SourceMd5);
        var po = prepare.Options;
        Assert.Equal("color", po.ColorMode);
        Assert.Equal(4, po.PagesPerSheet);
        Assert.False(po.Collate);
        Assert.Equal("{\"layout\":\"notes\"}", po.PptOptionsJson);
        Assert.Equal("1,3-4", po.PageRange);
        Assert.Equal("2", po.SimplexPages);
        Assert.True(po.UploaderIsAdmin);
        Assert.True(po.AllowCloudCom);
        Assert.Equal("landscape", po.ImageOrientation);
        Assert.Equal("landscape", po.Orientation);
        Assert.Equal(2, po.Copies);
        Assert.Equal("long-edge", po.DuplexMode);
        Assert.Equal("off", po.Duplex);
        Assert.Equal("A4", po.Paper);
        Assert.Equal("FAKE-PRINTER", po.PrinterName);
        Assert.Equal("HN station 3001 7001", po.JobName);
        Assert.Equal(contentMd5, po.SourceMd5);
        Assert.Equal("TEST-ok.docx", po.FileName);

        var print = Assert.Single(h.Printer.PrintPdfCalls);
        Assert.Equal(finalPdf, print.PdfPath);
        Assert.Equal("off", print.Options.Duplex);
        Assert.Equal(2, print.Options.Copies);
        Assert.Equal("color", print.Options.ColorMode);
        Assert.Equal("1,3-4", print.Options.PageRange);
        Assert.Equal("2", print.Options.SimplexPages);
        Assert.Empty(h.Printer.PlanCalls);
        Assert.Empty(h.Printer.PrintPassCalls);

        var record = h.Ledger.GetBatch(batch)!;
        Assert.Equal(StationBatchStages.Done, record.Stage);
        Assert.Equal(5, record.PageCount);
        Assert.Equal(6, record.ExpectedSheets);
        Assert.Equal(6, record.CountedSheets);
        Assert.Equal(finalPdf, record.DryrunPath);
        Assert.Equal("sent", h.Ledger.PrintSuccessState(batch));
        Assert.Equal(0, h.Ledger.OutboxPendingCount());

        var success = Assert.Single(h.Cloud.EventsOf(StationEvents.PrintSuccess));
        Assert.Equal(batch, success.BatchId);
        Assert.Equal(StationId, success.StationId);
        Assert.Equal(7001, success.Data["task_id"]!.GetValue<int>());
        Assert.Equal(batch, success.Data["batch_id"]!.GetValue<string>());
        Assert.Equal("3001", success.Data["order_id"]!.GetValue<string>());
        Assert.Equal(5, success.Data["page_count"]!.GetValue<int>());
        Assert.Equal(6, success.Data["sheets"]!.GetValue<int>());
        Assert.False(success.Data["dry_run"]!.GetValue<bool>());
        Assert.Equal("TEST-ok.docx", success.Data["file_name"]!.GetValue<string>());
        Assert.Equal(2, success.Data["copies"]!.GetValue<int>());
        Assert.Equal("off", success.Data["duplex"]!.GetValue<string>());
        Assert.Equal("1,3-4", success.Data["page_range"]!.GetValue<string>());
        Assert.True(success.Data["is_admin_print"]!.GetValue<bool>());
        Assert.Equal("张三", success.Data["owner_name"]!.GetValue<string>());
        Assert.False(File.Exists(Path.Combine(h.DataDir, "FAULT")));
        Assert.Contains(h.Cloud.EventsOf(StationEvents.StationState), m => m.Data["paused"]!.GetValue<bool>() == false);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task D_Real_options_AllowCloudCom_only_when_uploader_is_admin(bool admin)
    {
        using var h = new RunnerHarness(dryRun: false);
        var md5 = RunnerTestData.Md5Hex("doc-" + admin);
        var order = RunnerTestData.Order(
            taskId: admin ? "7011" : "7012", orderId: "3011", fileName: "TEST-a.pdf", pages: 1, md5: md5);
        order["uploader_is_admin"] = admin;
        h.Printer.TotalPages = 1;
        h.Cloud.EnqueuePull(order);

        var summary = await h.Runner.RunOnceAsync();
        Assert.Equal(1, summary.Printed);

        var options = Assert.Single(h.Printer.PrepareCalls).Options;
        Assert.Equal(admin, options.UploaderIsAdmin);
        Assert.Equal(admin, options.AllowCloudCom);
        Assert.Equal("auto", options.ImageOrientation);
        Assert.Equal("", options.Orientation);
        var print = Assert.Single(h.Printer.PrintPdfCalls);
        Assert.Equal("off", print.Options.Duplex);
    }

    [Fact]
    public async Task D_Real_auto_duplex_4pages_and_single_page_gate()
    {
        using var h = new RunnerHarness(dryRun: false, duplexMode: "auto");
        var md5 = RunnerTestData.Md5Hex("auto");
        var order4 = RunnerTestData.Order(
            taskId: "7021", orderId: "3021", fileName: "TEST-auto.pdf", pages: 4, duplex: "on", md5: md5);
        var batch4 = RunnerTestData.BatchIdOf(order4);
        h.Printer.TotalPages = 4;
        h.Printer.EffectivePages = new[] { 1, 2, 3, 4 };
        h.Printer.SourcePages = new[] { 1, 2, 3, 4 };
        h.Cloud.EnqueuePull(order4);

        var s1 = await h.Runner.RunOnceAsync();
        Assert.Equal(1, s1.Printed);
        var rec4 = h.Ledger.GetBatch(batch4)!;
        Assert.Equal(StationBatchStages.Done, rec4.Stage);
        Assert.Equal(2, rec4.ExpectedSheets);
        Assert.Equal(4, rec4.PageCount);
        var print1 = Assert.Single(h.Printer.PrintPdfCalls);
        Assert.Equal("on", print1.Options.Duplex);
        var success1 = Assert.Single(h.Cloud.EventsOf(StationEvents.PrintSuccess));
        Assert.Equal(2, success1.Data["sheets"]!.GetValue<int>());
        Assert.Equal("on", success1.Data["duplex"]!.GetValue<string>());
        Assert.Empty(h.Printer.PlanCalls);
        Assert.Empty(h.Printer.PrintPassCalls);

        // 硬规矩 1：1 页文件即使 duplex=on 也按单面出纸。
        h.Printer.TotalPages = 1;
        h.Printer.EffectivePages = null;
        h.Printer.SourcePages = null;
        var order1 = RunnerTestData.Order(
            taskId: "7022", orderId: "3022", fileName: "TEST-one.pdf", pages: 1, duplex: "on", md5: md5);
        var batch1 = RunnerTestData.BatchIdOf(order1);
        h.Cloud.EnqueuePull(order1);
        var s2 = await h.Runner.RunOnceAsync();
        Assert.Equal(1, s2.Printed);
        Assert.False(h.Runner.AwaitingFlip);
        var rec1 = h.Ledger.GetBatch(batch1)!;
        Assert.Equal(StationBatchStages.Done, rec1.Stage);
        Assert.Equal(1, rec1.ExpectedSheets);
        Assert.Equal(1, rec1.PageCount);
        var print2 = h.Printer.PrintPdfCalls[1];
        Assert.Equal("off", print2.Options.Duplex);
        Assert.Empty(h.Printer.PlanCalls);
        Assert.Empty(h.Printer.PrintPassCalls);
        Assert.Empty(h.Cloud.EventsOf(StationEvents.Pass1Done));
        var success2 = h.Cloud.EventsOf(StationEvents.PrintSuccess)[1];
        Assert.Equal(1, success2.Data["sheets"]!.GetValue<int>());
        Assert.Equal("off", success2.Data["duplex"]!.GetValue<string>());
    }

    [Fact]
    public async Task D_Real_auto_duplex_with_simplex_pages_uses_CountSheets()
    {
        using var h = new RunnerHarness(dryRun: false, duplexMode: "auto");
        var md5 = RunnerTestData.Md5Hex("simplex-auto");
        var order = RunnerTestData.Order(
            taskId: "7031", orderId: "3031", fileName: "TEST-simplex-auto.pdf",
            pages: 5, copies: 2, duplex: "on", md5: md5);
        order["simplex_pages"] = "1";
        var batch = RunnerTestData.BatchIdOf(order);
        h.Printer.TotalPages = 5;
        h.Printer.EffectivePages = new[] { 1, 2, 3, 4, 5 };
        h.Printer.SourcePages = new[] { 1, 2, 3, 4, 5 };
        h.Printer.NupApplied = false;
        h.Cloud.EnqueuePull(order);

        var expectedSheets = ManualDuplexPlanner.CountSheets(
            new[] { 1, 2, 3, 4, 5 },
            PageRange.SimplexPageSet("", 5, "1")) * 2;
        Assert.Equal(6, expectedSheets);

        var summary = await h.Runner.RunOnceAsync();
        Assert.Equal(1, summary.Printed);

        var record = h.Ledger.GetBatch(batch)!;
        Assert.Equal(StationBatchStages.Done, record.Stage);
        Assert.Equal(expectedSheets, record.ExpectedSheets);
        Assert.Equal(expectedSheets, record.CountedSheets);
        Assert.Equal(5, record.PageCount);

        var prepare = Assert.Single(h.Printer.PrepareCalls);
        Assert.Equal("1", prepare.Options.SimplexPages);
        var print = Assert.Single(h.Printer.PrintPdfCalls);
        Assert.Equal("on", print.Options.Duplex);
        Assert.Equal("1", print.Options.SimplexPages);
        Assert.Equal(2, print.Options.Copies);
        var success = Assert.Single(h.Cloud.EventsOf(StationEvents.PrintSuccess));
        Assert.Equal(expectedSheets, success.Data["sheets"]!.GetValue<int>());
        Assert.Equal("on", success.Data["duplex"]!.GetValue<string>());
        Assert.Equal(2, success.Data["copies"]!.GetValue<int>());
    }

    [Fact]
    public async Task D_Real_nup_applied_uses_effective_pages_and_ignores_simplex_pages()
    {
        using var h = new RunnerHarness(dryRun: false, duplexMode: "auto");
        var md5 = RunnerTestData.Md5Hex("nup");
        var order = RunnerTestData.Order(
            taskId: "7041", orderId: "3041", fileName: "TEST-nup.pdf",
            pages: 5, copies: 1, duplex: "on", md5: md5);
        order["simplex_pages"] = "1";
        order["pages_per_sheet"] = 4;
        var batch = RunnerTestData.BatchIdOf(order);
        h.Printer.TotalPages = 5;
        h.Printer.SourcePages = new[] { 1, 2, 3, 4, 5 };
        h.Printer.EffectivePages = new[] { 1, 2 };
        h.Printer.NupApplied = true;
        h.Printer.PreparedPagesPerSheet = 4;
        h.Cloud.EnqueuePull(order);

        var summary = await h.Runner.RunOnceAsync();
        Assert.Equal(1, summary.Printed);

        var record = h.Ledger.GetBatch(batch)!;
        Assert.Equal(StationBatchStages.Done, record.Stage);
        Assert.Equal(5, record.PageCount);
        Assert.Equal(1, record.ExpectedSheets);
        Assert.Equal(1, record.CountedSheets);
        var prepare = Assert.Single(h.Printer.PrepareCalls);
        Assert.Equal(4, prepare.Options.PagesPerSheet);
        var print = Assert.Single(h.Printer.PrintPdfCalls);
        Assert.Equal("on", print.Options.Duplex);
        var success = Assert.Single(h.Cloud.EventsOf(StationEvents.PrintSuccess));
        Assert.Equal(1, success.Data["sheets"]!.GetValue<int>());
    }

    [Fact]
    public async Task D_Real_manual_two_passes_second_rotate_and_confirm()
    {
        using var h = new RunnerHarness(dryRun: false, duplexMode: "manual", secondRotate180: false);
        var md5 = RunnerTestData.Md5Hex("manual-real");
        var order = RunnerTestData.Order(
            taskId: "7051", orderId: "3051", fileName: "TEST-manual-real.pdf",
            pages: 3, copies: 1, duplex: "on", md5: md5);
        var batch = RunnerTestData.BatchIdOf(order);
        h.Printer.TotalPages = 3;
        h.Printer.EffectivePages = new[] { 1, 2, 3 };
        h.Printer.SourcePages = new[] { 1, 2, 3 };
        h.Cloud.EnqueuePull(order);

        var s1 = await h.Runner.RunOnceAsync();
        Assert.Equal(0, s1.Printed);
        var outcome = Assert.Single(s1.Outcomes);
        Assert.Equal("awaiting_flip", outcome.Action);
        Assert.True(h.Runner.AwaitingFlip);
        var info = h.Runner.AwaitingFlipInfo!;
        Assert.Equal(batch, info.BatchId);
        Assert.Equal(2, info.Sheets);
        Assert.Equal(3, info.TotalPages);
        Assert.Equal(3, info.EffectivePages);
        Assert.False(info.DryRun);
        Assert.True(info.EnteredAt > 0);

        var prepare = Assert.Single(h.Printer.PrepareCalls);
        var finalPdf = Path.Combine(h.Config.FilesDir, md5 + ".pdf");
        var planCall = Assert.Single(h.Printer.PlanCalls);
        Assert.False(planCall.SecondRotate180);
        Assert.Equal("on", planCall.Options.Duplex);
        Assert.Equal(1, planCall.Options.Copies);

        var pass1Call = Assert.Single(h.Printer.PrintPassCalls);
        Assert.Equal(1, pass1Call.Which);
        Assert.False(pass1Call.SecondRotate180);
        Assert.Equal(finalPdf, pass1Call.PdfPath);
        Assert.Equal("on", pass1Call.Options.Duplex);
        Assert.Equal(2, pass1Call.Plan.SheetCount);
        Assert.Equal(new int?[] { 1, 3 }, pass1Call.Plan.PassPages(1).ToArray());
        Assert.Equal(new int?[] { null, 2 }, pass1Call.Plan.PassPages(2).ToArray());

        var record = h.Ledger.GetBatch(batch)!;
        Assert.Equal(StationBatchStages.AwaitingFlip, record.Stage);
        Assert.Equal(2, record.ExpectedSheets);
        Assert.Equal(3, record.PageCount);
        var pass1 = Assert.Single(h.Cloud.EventsOf(StationEvents.Pass1Done));
        Assert.Equal(2, pass1.Data["sheets_expected"]!.GetValue<int>());
        Assert.Equal(2, pass1.Data["sheets_counted"]!.GetValue<int>());
        Assert.Equal(7051, pass1.Data["task_id"]!.GetValue<int>());
        Assert.Empty(h.Cloud.EventsOf(StationEvents.PrintSuccess));

        // 等待态不拉单、不打第 2 趟。
        var s2 = await h.Runner.RunOnceAsync();
        Assert.Equal(0, s2.Polled);
        Assert.Equal(1, h.Cloud.PullCalls);
        Assert.Single(h.Printer.PrintPassCalls);
        Assert.Empty(h.Cloud.EventsOf(StationEvents.Pass2Start));

        // 本地 ConfirmFlipAsync（无云端指令）。
        var confirm = await h.Runner.ConfirmFlipAsync();
        Assert.NotNull(confirm);
        Assert.Equal("printed", confirm!.Action);
        Assert.Equal(2, h.Printer.PrintPassCalls.Count);
        var pass2Call = h.Printer.PrintPassCalls[1];
        Assert.Equal(2, pass2Call.Which);
        Assert.False(pass2Call.SecondRotate180);
        Assert.Equal("on", pass2Call.Options.Duplex);
        Assert.Equal(finalPdf, pass2Call.PdfPath);
        Assert.Same(pass1Call.Plan, pass2Call.Plan);
        Assert.False(h.Runner.AwaitingFlip);

        var pass2Start = Assert.Single(h.Cloud.EventsOf(StationEvents.Pass2Start));
        Assert.Equal(7051, pass2Start.Data["task_id"]!.GetValue<int>());
        Assert.Equal(batch, pass2Start.Data["batch_id"]!.GetValue<string>());
        var simple = Assert.Single(h.Cloud.EventsOf(StationEvents.Pass1Done));
        Assert.Equal(batch, simple.BatchId);

        var done = h.Ledger.GetBatch(batch)!;
        Assert.Equal(StationBatchStages.Done, done.Stage);
        Assert.Equal(3, done.PageCount);
        Assert.Equal(2, done.ExpectedSheets);
        Assert.Equal(2, done.CountedSheets);
        var success = Assert.Single(h.Cloud.EventsOf(StationEvents.PrintSuccess));
        Assert.False(success.Data["dry_run"]!.GetValue<bool>());
        Assert.Equal(2, success.Data["sheets"]!.GetValue<int>());
        Assert.Equal(3, success.Data["page_count"]!.GetValue<int>());
        Assert.Equal("on", success.Data["duplex"]!.GetValue<string>());
        Assert.Equal(1, success.Data["copies"]!.GetValue<int>());
        Assert.False(File.Exists(Path.Combine(h.DataDir, "FAULT")));
    }

    [Fact]
    public async Task D_Real_manual_pass2_failure_records_remedy_and_fault_without_print_fail()
    {
        using var h = new RunnerHarness(dryRun: false, duplexMode: "manual");
        var md5 = RunnerTestData.Md5Hex("pass2-fail");
        var order = RunnerTestData.Order(
            taskId: "7061", orderId: "3061", fileName: "顾客手册.pdf",
            pages: 3, copies: 1, duplex: "on", md5: md5);
        var batch = RunnerTestData.BatchIdOf(order);
        h.Printer.TotalPages = 3;
        h.Printer.EffectivePages = new[] { 1, 2, 3 };
        h.Printer.SourcePages = new[] { 1, 2, 3 };
        h.Cloud.EnqueuePull(order);
        var s1 = await h.Runner.RunOnceAsync();
        Assert.True(h.Runner.AwaitingFlip);

        h.Printer.PrintPlanPassResult = which => which == 2
            ? new StationPrintResult(false, "[部分出纸] 顾客手册.pdf pass2 jam")
            : new StationPrintResult(true, "ok");
        var outcome = await h.Runner.ConfirmFlipAsync();

        Assert.NotNull(outcome);
        Assert.Equal("failed", outcome!.Action);
        Assert.Contains("第 2 趟打印失败（半成品已进补救台账，禁止自动重打）", outcome.Detail);
        Assert.Contains("[部分出纸] 顾客手册.pdf pass2 jam", outcome.Detail);
        Assert.Equal(2, h.Printer.PrintPassCalls.Count);

        var record = h.Ledger.GetBatch(batch)!;
        Assert.Equal(StationBatchStages.Aborted, record.Stage);
        Assert.StartsWith("[REMEDY_PASS2_FAIL] 第 2 趟打印失败", record.Note);
        Assert.Empty(h.Cloud.EventsOf(StationEvents.PrintFail));
        Assert.Empty(h.Cloud.EventsOf(StationEvents.PrintSuccess));
        Assert.Single(h.Cloud.EventsOf(StationEvents.Pass2Start));

        var faultPath = Path.Combine(h.DataDir, "FAULT");
        Assert.True(File.Exists(faultPath));
        var faultText = File.ReadAllText(faultPath, Encoding.UTF8);
        Assert.Contains("PASS2_REMEDY 批次 " + batch, faultText);
        Assert.Contains("[部分出纸]", faultText);
        Assert.Contains("[file]", faultText);
        Assert.DoesNotContain("顾客手册.pdf", faultText);
        File.Delete(faultPath);

        var remedyPath = Path.Combine(h.DataDir, "remedy_pending.json");
        Assert.True(File.Exists(remedyPath));
        var items = JsonNode.Parse(File.ReadAllText(remedyPath, Encoding.UTF8))!.AsArray();
        var item = Assert.Single(items)!.AsObject();
        Assert.Equal(batch, item["batch_id"]!.GetValue<string>());
        Assert.Equal(2, item["sheets"]!.GetValue<int>());
        Assert.Contains("第 2 趟打印失败", item["reason"]!.GetValue<string>());

        // 重投同一任务：账本 aborted 跳过，不再打第 2 趟。
        h.Cloud.EnqueuePull(order);
        var s2 = await h.Runner.RunOnceAsync(flushForce: false);
        Assert.Equal("账本 aborted，不自动重打", Assert.Single(s2.Outcomes).Detail);
        Assert.Equal(2, h.Printer.PrintPassCalls.Count);
    }

    [Theory]
    [InlineData("打印机不可用：缺纸", "PRINT_FAILED")]
    [InlineData("[部分出纸] 顾客秘密.pdf 卡纸", "PARTIAL_PRINT")]
    public async Task D_Real_manual_pass1_failure_faults_with_sanitized_message(string message, string expectedCode)
    {
        using var h = new RunnerHarness(dryRun: false, duplexMode: "manual");
        var md5 = RunnerTestData.Md5Hex("pass1-fail-" + expectedCode);
        var order = RunnerTestData.Order(
            taskId: "7071", orderId: "3071", fileName: "顾客秘密.pdf",
            pages: 3, copies: 1, duplex: "on", md5: md5);
        var batch = RunnerTestData.BatchIdOf(order);
        h.Printer.TotalPages = 3;
        h.Printer.EffectivePages = new[] { 1, 2, 3 };
        h.Printer.SourcePages = new[] { 1, 2, 3 };
        h.Printer.PrintPlanPassResult = _ => new StationPrintResult(false, message);
        h.Cloud.EnqueuePull(order);

        var summary = await h.Runner.RunOnceAsync();

        Assert.Equal(1, summary.Failed);
        Assert.False(h.Runner.AwaitingFlip);
        var outcome = Assert.Single(summary.Outcomes);
        Assert.Equal("failed", outcome.Action);
        Assert.Contains("第 1 趟打印失败", outcome.Detail);
        var record = h.Ledger.GetBatch(batch)!;
        Assert.Equal(StationBatchStages.Aborted, record.Stage);
        var fail = Assert.Single(h.Cloud.EventsOf(StationEvents.PrintFail));
        Assert.StartsWith(expectedCode, fail.Data["code"]!.GetValue<string>());
        var faultText = File.ReadAllText(Path.Combine(h.DataDir, "FAULT"), Encoding.UTF8);
        Assert.Contains($"{expectedCode} 批次 {batch}", faultText);
        if (message.Contains("顾客秘密.pdf", StringComparison.Ordinal))
        {
            Assert.Contains("[file]", faultText);
        }
        Assert.DoesNotContain("顾客秘密.pdf", faultText);
        Assert.Single(h.Printer.PrintPassCalls);
        Assert.Equal(1, h.Printer.PrintPassCalls[0].Which);
    }

    [Fact]
    public async Task D_Real_print_failure_faults_and_blocks_until_cleared()
    {
        using var h = new RunnerHarness(dryRun: false, duplexMode: "none");
        var md5 = RunnerTestData.Md5Hex("partial-body");
        var order = RunnerTestData.Order(
            taskId: "7081", orderId: "3081", fileName: "顾客秘密.pdf",
            pages: 1, copies: 1, duplex: "off", md5: md5);
        var batch = RunnerTestData.BatchIdOf(order);
        h.Printer.TotalPages = 1;
        h.Printer.PrintPdfResult = new StationPrintResult(false, "[部分出纸] 顾客秘密.pdf 卡纸");
        h.Cloud.EnqueuePull(order);

        var summary = await h.Runner.RunOnceAsync();

        Assert.Equal(1, summary.Failed);
        Assert.Equal("", summary.PullError);
        Assert.Single(h.Printer.PrintPdfCalls);
        var record = h.Ledger.GetBatch(batch)!;
        Assert.Equal(StationBatchStages.Aborted, record.Stage);
        var fail = Assert.Single(h.Cloud.EventsOf(StationEvents.PrintFail));
        Assert.StartsWith("PARTIAL_PRINT", fail.Data["code"]!.GetValue<string>());
        Assert.Contains("可能已有部分页面出纸", fail.Data["message"]!.GetValue<string>());
        var faultPath = Path.Combine(h.DataDir, "FAULT");
        Assert.True(File.Exists(faultPath));
        var faultText = File.ReadAllText(faultPath, Encoding.UTF8);
        Assert.Contains("PARTIAL_PRINT 批次 " + batch, faultText);
        Assert.Contains("[file]", faultText);
        Assert.DoesNotContain("顾客秘密.pdf", faultText);
        Assert.True(h.Runner.Faulted);

        var flushCount = h.Cloud.FlushCount;
        var commandPolls = h.Cloud.CommandPollCalls;
        var s2 = await h.Runner.RunOnceAsync();
        Assert.Contains("站点处于 fault，已停止领单", s2.PullError);
        Assert.Equal(0, s2.Polled);
        Assert.Equal(1, h.Cloud.PullCalls);
        Assert.Equal(flushCount, h.Cloud.FlushCount);
        Assert.Equal(commandPolls, h.Cloud.CommandPollCalls);
        Assert.Single(h.Printer.PrintPdfCalls);
        Assert.Single(h.Cloud.EventsOf(StationEvents.StationState).Where(m => m.Data["paused"]!.GetValue<bool>()));
        var pauseState = h.Cloud.EventsOf(StationEvents.StationState).Last();
        Assert.True(pauseState.Data["paused"]!.GetValue<bool>());
        Assert.Contains(batch, pauseState.Data["reason"]!.GetValue<string>());

        // 清 FAULT 后同一单由账本 aborted 跳过，不重打。
        File.Delete(faultPath);
        h.Cloud.EnqueuePull(order);
        var s3 = await h.Runner.RunOnceAsync();
        Assert.False(h.Runner.Faulted);
        Assert.Equal("", s3.PullError);
        Assert.Equal(1, s3.Polled);
        Assert.Equal(1, s3.Skipped);
        Assert.Equal(0, s3.Failed);
        Assert.Equal("账本 aborted，不自动重打", Assert.Single(s3.Outcomes).Detail);
        Assert.Single(h.Printer.PrintPdfCalls);
        Assert.Single(h.Printer.PrepareCalls);
        Assert.Single(h.Cloud.EventsOf(StationEvents.PrintFail));
        var stateAfter = h.Cloud.EventsOf(StationEvents.StationState).Last();
        Assert.False(stateAfter.Data["paused"]!.GetValue<bool>());
    }

    [Fact]
    public async Task D_Real_print_failure_non_partial_and_thrown_exception()
    {
        using var h = new RunnerHarness(dryRun: false);
        var md5 = RunnerTestData.Md5Hex("print-fail");
        var order = RunnerTestData.Order(
            taskId: "7091", orderId: "3091", fileName: "TEST-fail.pdf", pages: 1, md5: md5);
        var batch = RunnerTestData.BatchIdOf(order);
        h.Printer.TotalPages = 1;
        h.Printer.PrintPdfResult = new StationPrintResult(false, "打印机不可用：缺纸");
        h.Cloud.EnqueuePull(order);
        var summary = await h.Runner.RunOnceAsync();

        Assert.Equal(1, summary.Failed);
        Assert.Equal(StationBatchStages.Aborted, h.Ledger.GetBatch(batch)!.Stage);
        var fail = Assert.Single(h.Cloud.EventsOf(StationEvents.PrintFail));
        Assert.StartsWith("PRINT_FAILED", fail.Data["code"]!.GetValue<string>());
        Assert.Equal("打印失败：打印机不可用：缺纸", fail.Data["message"]!.GetValue<string>());
        var faultPath = Path.Combine(h.DataDir, "FAULT");
        Assert.True(File.Exists(faultPath));
        Assert.Contains("PRINT_FAILED 批次 " + batch, File.ReadAllText(faultPath, Encoding.UTF8));
        Assert.False(h.Runner.Faulted == false);

        // 清 FAULT 后，打印调用抛异常同样按 PRINT_FAILED 记账并写 FAULT。
        File.Delete(faultPath);
        h.Printer.PrintPdfResult = new StationPrintResult(true, "ok");
        h.Printer.PrintPdfException = new InvalidOperationException("boom");
        var order2 = RunnerTestData.Order(
            taskId: "7092", orderId: "3092", fileName: "TEST-fail2.pdf", pages: 1, md5: md5);
        var batch2 = RunnerTestData.BatchIdOf(order2);
        h.Cloud.EnqueuePull(order2);
        var s2 = await h.Runner.RunOnceAsync();
        Assert.Equal(1, s2.Failed);
        Assert.Equal(StationBatchStages.Aborted, h.Ledger.GetBatch(batch2)!.Stage);
        var fail2 = h.Cloud.EventsOf(StationEvents.PrintFail).Last();
        Assert.StartsWith("PRINT_FAILED", fail2.Data["code"]!.GetValue<string>());
        Assert.Contains("打印调用异常：InvalidOperationException: boom", fail2.Data["message"]!.GetValue<string>());
        Assert.Contains("PRINT_FAILED 批次 " + batch2, File.ReadAllText(faultPath, Encoding.UTF8));
    }

    [Fact]
    public async Task D_Real_download_prechecks_and_cloud_exception_mapping()
    {
        using var h = new RunnerHarness(dryRun: false);
        var codes = new List<string>();

        async Task RunOneAsync(JsonObject order, Exception? downloadException)
        {
            h.Cloud.DownloadException = downloadException;
            h.Cloud.EnqueuePull(order);
            var summary = await h.Runner.RunOnceAsync();
            Assert.Equal(1, summary.Failed);
            var fail = h.Cloud.EventsOf(StationEvents.PrintFail).Last();
            codes.Add(fail.Data["code"]!.GetValue<string>());
            var batch = RunnerTestData.BatchIdOf(order);
            Assert.Equal(StationBatchStages.Aborted, h.Ledger.GetBatch(batch)!.Stage);
        }

        var validMd5 = RunnerTestData.Md5Hex("valid");
        await RunOneAsync(RunnerTestData.Order(
            taskId: "7101", orderId: "3101", fileName: "malware.exe", pages: 1, md5: validMd5), null);
        await RunOneAsync(RunnerTestData.Order(
            taskId: "7102", orderId: "3102", fileName: "TEST-nomd5.pdf", pages: 1), null);
        var shortMd5 = RunnerTestData.Order(
            taskId: "7103", orderId: "3103", fileName: "TEST-short.pdf", pages: 1);
        shortMd5["source_md5"] = "xyz";
        await RunOneAsync(shortMd5, null);

        Assert.Empty(h.Cloud.Downloads);
        Assert.Empty(h.Printer.PrepareCalls);
        Assert.Empty(h.Printer.PrintPdfCalls);
        Assert.StartsWith("UNSUPPORTED_FILE", codes[0]);
        Assert.StartsWith("MD5_MISSING", codes[1]);
        Assert.StartsWith("MD5_MISSING", codes[2]);
        Assert.False(File.Exists(Path.Combine(h.DataDir, "FAULT")));

        codes.Clear();
        await RunOneAsync(RunnerTestData.Order(
            taskId: "7104", orderId: "3104", fileName: "TEST-dl.pdf", pages: 1, md5: validMd5),
            new CloudException("md5 mismatch", code: "MD5_MISMATCH"));
        await RunOneAsync(RunnerTestData.Order(
            taskId: "7105", orderId: "3105", fileName: "TEST-dl.pdf", pages: 1, md5: validMd5),
            new CloudException("sha mismatch", code: "SHA256_MISMATCH"));
        await RunOneAsync(RunnerTestData.Order(
            taskId: "7106", orderId: "3106", fileName: "TEST-dl.pdf", pages: 1, md5: validMd5),
            new CloudException("too large", code: "DOWNLOAD_TOO_LARGE"));
        await RunOneAsync(RunnerTestData.Order(
            taskId: "7107", orderId: "3107", fileName: "TEST-dl.pdf", pages: 1, md5: validMd5),
            new CloudException("network down"));
        await RunOneAsync(RunnerTestData.Order(
            taskId: "7108", orderId: "3108", fileName: "TEST-dl.pdf", pages: 1, md5: validMd5),
            new IOException("io failed"));

        Assert.StartsWith("MD5_MISMATCH", codes[0]);
        Assert.StartsWith("SHA256_MISMATCH", codes[1]);
        Assert.StartsWith("DOWNLOAD_FAILED", codes[2]);
        Assert.StartsWith("DOWNLOAD_FAILED", codes[3]);
        Assert.StartsWith("DOWNLOAD_FAILED", codes[4]);
        Assert.Equal(5, h.Cloud.Downloads.Count);
        Assert.Empty(h.Printer.PrepareCalls);
        Assert.Empty(h.Printer.PrintPdfCalls);
        Assert.False(File.Exists(Path.Combine(h.DataDir, "FAULT")));
        Assert.Empty(h.Ledger.UnfinishedBatches());
    }

    [Theory]
    [InlineData("CONVERT_FAILED")]
    [InlineData("PDF_INVALID")]
    [InlineData("PAGE_RANGE_EMPTY")]
    public async Task D_Real_prepare_exception_codes_do_not_write_fault(string code)
    {
        using var h = new RunnerHarness(dryRun: false);
        var md5 = RunnerTestData.Md5Hex("prepare-" + code);
        var order = RunnerTestData.Order(
            taskId: "7111", orderId: "3111", fileName: "TEST-prep.pdf", pages: 2, md5: md5);
        var batch = RunnerTestData.BatchIdOf(order);
        h.Printer.TotalPages = 2;
        h.Printer.PrepareException = new StationPrintException(code, "模拟准备失败");
        h.Cloud.EnqueuePull(order);

        var summary = await h.Runner.RunOnceAsync();

        Assert.Equal(1, summary.Failed);
        Assert.Equal(StationBatchStages.Aborted, h.Ledger.GetBatch(batch)!.Stage);
        var fail = Assert.Single(h.Cloud.EventsOf(StationEvents.PrintFail));
        Assert.StartsWith(code, fail.Data["code"]!.GetValue<string>());
        Assert.Contains("模拟准备失败", fail.Data["message"]!.GetValue<string>());
        Assert.False(File.Exists(Path.Combine(h.DataDir, "FAULT")));
        Assert.Empty(h.Printer.PrintPdfCalls);
        Assert.Single(h.Printer.PrepareCalls);

        h.Cloud.EnqueuePull(order);
        var s2 = await h.Runner.RunOnceAsync();
        Assert.Equal(1, s2.Skipped);
        Assert.Single(h.Printer.PrepareCalls);
    }

    [Fact]
    public async Task D_Real_prepare_generic_and_invalid_pdf_codes()
    {
        using var h = new RunnerHarness(dryRun: false);
        var md5 = RunnerTestData.Md5Hex("prepare-generic");
        h.Printer.TotalPages = 2;
        h.Printer.PrepareException = new InvalidOperationException("boom");
        var order = RunnerTestData.Order(
            taskId: "7121", orderId: "3121", fileName: "TEST-prep.pdf", pages: 2, md5: md5);
        h.Cloud.EnqueuePull(order);
        var s1 = await h.Runner.RunOnceAsync();
        Assert.Equal(1, s1.Failed);
        var fail1 = Assert.Single(h.Cloud.EventsOf(StationEvents.PrintFail));
        Assert.StartsWith("PREPARE_FAILED", fail1.Data["code"]!.GetValue<string>());
        Assert.Contains("打印准备失败：InvalidOperationException: boom", fail1.Data["message"]!.GetValue<string>());
        Assert.False(File.Exists(Path.Combine(h.DataDir, "FAULT")));

        // Prepared 返回 0 页 -> PDF_INVALID；有效页为空 -> PAGE_RANGE_EMPTY。
        h.Printer.PrepareException = null;
        h.Printer.TotalPages = 0;
        h.Printer.EffectivePages = Array.Empty<int>();
        var order2 = RunnerTestData.Order(
            taskId: "7122", orderId: "3122", fileName: "TEST-prep2.pdf", pages: 2, md5: md5);
        h.Cloud.EnqueuePull(order2);
        var s2 = await h.Runner.RunOnceAsync();
        Assert.Equal(1, s2.Failed);
        Assert.StartsWith("PDF_INVALID",
            h.Cloud.EventsOf(StationEvents.PrintFail).Last().Data["code"]!.GetValue<string>());
        Assert.False(File.Exists(Path.Combine(h.DataDir, "FAULT")));

        h.Printer.TotalPages = 3;
        h.Printer.EffectivePages = Array.Empty<int>();
        var order3 = RunnerTestData.Order(
            taskId: "7123", orderId: "3123", fileName: "TEST-prep3.pdf", pages: 3, md5: md5);
        h.Cloud.EnqueuePull(order3);
        var s3 = await h.Runner.RunOnceAsync();
        Assert.Equal(1, s3.Failed);
        Assert.StartsWith("PAGE_RANGE_EMPTY",
            h.Cloud.EventsOf(StationEvents.PrintFail).Last().Data["code"]!.GetValue<string>());
        Assert.False(File.Exists(Path.Combine(h.DataDir, "FAULT")));
    }

    [Fact]
    public async Task D_Real_finish_success_failure_writes_fault_without_print_fail()
    {
        using var h = new RunnerHarness(dryRun: false);
        var md5 = RunnerTestData.Md5Hex("finish-fail");
        var order = RunnerTestData.Order(
            taskId: "7131", orderId: "3131", fileName: "TEST-finish.pdf", pages: 1, md5: md5);
        var batch = RunnerTestData.BatchIdOf(order);
        h.Printer.TotalPages = 1;
        h.Printer.PrintPdfCallback = () => h.Ledger.Close();
        h.Cloud.EnqueuePull(order);

        var summary = await h.Runner.RunOnceAsync();

        Assert.Equal(1, summary.Failed);
        var outcome = Assert.Single(summary.Outcomes);
        Assert.Equal("failed", outcome.Action);
        Assert.Contains("账本完成写入失败（需人工核对是否已出纸）", outcome.Detail);
        Assert.True(h.Runner.Faulted);
        var faultPath = Path.Combine(h.DataDir, "FAULT");
        Assert.True(File.Exists(faultPath));
        Assert.Contains("完成落账失败（纸可能已出）批次 " + batch, File.ReadAllText(faultPath, Encoding.UTF8));
        Assert.Empty(h.Cloud.EventsOf(StationEvents.PrintFail));
        Assert.Empty(h.Cloud.EventsOf(StationEvents.PrintSuccess));
        Assert.Single(h.Printer.PrintPdfCalls);
    }

    // ================================================================== E. Modes / gates / commands

    [Fact]
    public async Task E_AutoStartFalse_without_approval_does_not_pull()
    {
        using var h = new RunnerHarness(autoStart: false);
        var order = RunnerTestData.Order(taskId: "101", orderId: "2001", pages: 1);
        var batch = RunnerTestData.BatchIdOf(order);
        h.Cloud.EnqueuePull(order);

        var summary = await h.Runner.RunOnceAsync();

        Assert.Equal(0, summary.Polled);
        Assert.Equal(0, h.Cloud.PullCalls);
        Assert.Equal(0, summary.Printed);
        Assert.Empty(summary.Outcomes);
        Assert.Equal(2, h.Cloud.Flushes.Count); // 启动补发 + 收尾补发
        Assert.Null(h.Ledger.GetBatch(batch));
        Assert.Empty(h.Printer.PrintPdfCalls);
    }

    [Fact]
    public async Task E_StartPrint_unmatched_registers_approval_then_same_round_pulls_and_acks()
    {
        using var h = new RunnerHarness(autoStart: false);
        var order = RunnerTestData.Order(taskId: "101", orderId: "2001", pages: 1);
        var batch = RunnerTestData.BatchIdOf(order);
        h.Cloud.EnqueueCommand(RunnerTestData.Cmd(
            "start_print", cmdId: "cmd-start-1", taskId: 101, orderId: 2001, ttl: 60));
        h.Cloud.EnqueuePull(order);

        var summary = await h.Runner.RunOnceAsync();

        Assert.Equal(1, summary.Polled);
        Assert.Equal(1, summary.Printed);
        var ack = Assert.Single(h.Cloud.Acks);
        Assert.Equal(("cmd-start-1", true, "已放行开始出纸"), ack);
        Assert.Single(h.Cloud.EventsOf(StationEvents.PrintSuccess));
        Assert.Equal(StationBatchStages.Done, h.Ledger.GetBatch(batch)!.Stage);

        // 只按 order_id 匹配（task_id=0 视为空）。
        using var h2 = new RunnerHarness(autoStart: false);
        var order2 = RunnerTestData.Order(taskId: "102", orderId: "3001", pages: 1);
        h2.Cloud.EnqueueCommand(RunnerTestData.Cmd(
            "start_print", cmdId: "cmd-start-2", taskId: 0, orderId: 3001, ttl: 60));
        h2.Cloud.EnqueuePull(order2);
        var s2 = await h2.Runner.RunOnceAsync();
        Assert.Equal(1, s2.Printed);
        var ack2 = Assert.Single(h2.Cloud.Acks);
        Assert.Equal(("cmd-start-2", true, "已放行开始出纸"), ack2);
    }

    [Fact]
    public async Task E_StartPrint_approval_expires_after_ttl()
    {
        var clock = new MutableTimeProvider();
        using var h = new RunnerHarness(autoStart: false, clock: clock);
        h.Cloud.EnqueueCommand(RunnerTestData.Cmd(
            "start_print", cmdId: "cmd-ttl", taskId: 101, orderId: 2001, ttl: 30));

        var s1 = await h.Runner.RunOnceAsync();
        Assert.Equal(1, h.Cloud.PullCalls);
        Assert.Empty(h.Cloud.Acks);
        Assert.Equal(0, s1.Polled);

        clock.Advance(TimeSpan.FromSeconds(31));
        var order = RunnerTestData.Order(taskId: "101", orderId: "2001", pages: 1);
        h.Cloud.EnqueuePull(order);
        var s2 = await h.Runner.RunOnceAsync();
        Assert.Equal(0, s2.Polled);
        Assert.Equal(1, h.Cloud.PullCalls);
        Assert.Equal(0, s2.Printed);
        Assert.Empty(h.Cloud.Acks);
        Assert.Null(h.Ledger.GetBatch(RunnerTestData.BatchIdOf(order)));
        Assert.Empty(h.Runner.HeldTasks);

        // 重新发一条 start_print（未过期）可以正常拉单出纸。
        clock.Advance(TimeSpan.FromSeconds(0)); // 保持在 30s TTL 内
        h.Cloud.EnqueueCommand(RunnerTestData.Cmd(
            "start_print", cmdId: "cmd-ttl-2", taskId: 101, orderId: 2001, ttl: 30));
        h.Cloud.EnqueuePull(order);
        var s3 = await h.Runner.RunOnceAsync();
        Assert.Equal(1, s3.Printed);
        Assert.Equal(1, s3.Polled);
    }

    [Fact]
    public async Task E_AutoStartTrue_local_auto_print_false_holds_then_start_print_command_executes()
    {
        using var h = new RunnerHarness(autoStart: true);
        var order = RunnerTestData.Order(
            taskId: "201", orderId: "3001", fileName: "顾客单.pdf", pages: 2);
        order["source"] = "local";
        order["auto_print"] = 0;
        var batch = RunnerTestData.BatchIdOf(order);
        h.Cloud.EnqueuePull(order);

        var s1 = await h.Runner.RunOnceAsync();
        Assert.Equal(1, s1.Polled);
        Assert.Equal(0, s1.Printed);
        Assert.Equal(0, s1.Skipped);
        var outcome = Assert.Single(s1.Outcomes);
        Assert.Equal("awaiting_start", outcome.Action);
        Assert.Equal(batch, outcome.BatchId);
        Assert.Null(h.Ledger.GetBatch(batch));
        var held = Assert.Single(h.Runner.HeldTasks);
        Assert.Equal("201", held.TaskId);

        var heldPath = Path.Combine(h.DataDir, "held_tasks.json");
        Assert.True(File.Exists(heldPath));
        var heldText = File.ReadAllText(heldPath, Encoding.UTF8);
        Assert.Contains("顾客单.pdf", heldText);
        Assert.DoesNotContain("\\u", heldText);
        Assert.False(heldText.StartsWith('\uFEFF'));
        var item = Assert.Single(JsonNode.Parse(heldText)!.AsArray())!.AsObject();
        Assert.Equal("201", item["task_id"]!.GetValue<string>());
        Assert.Equal("3001", item["order_id"]!.GetValue<string>());
        Assert.Equal(batch, item["batch_id"]!.GetValue<string>());
        Assert.Equal("顾客单.pdf", item["file_name"]!.GetValue<string>());
        Assert.Equal(1, item["copies"]!.GetValue<int>());
        Assert.Equal("off", item["duplex"]!.GetValue<string>());

        // 等待态：pulse keepalive + station_state；不建账本/不出纸。
        var s2 = await h.Runner.RunOnceAsync();
        Assert.Equal(0, s2.Polled);
        Assert.Equal(0, s2.Printed);
        Assert.Null(h.Ledger.GetBatch(batch));
        Assert.Contains(
            h.Cloud.EventsOf(StationEvents.PrintKeepalive),
            m => m.BatchId == batch && m.Data["task_id"]!.GetValue<int>() == 201);
        Assert.Contains(
            h.Cloud.EventsOf(StationEvents.StationState),
            m => m.Data["paused"]!.GetValue<bool>() == false);
        Assert.Single(h.Runner.HeldTasks);

        h.Cloud.EnqueueCommand(RunnerTestData.Cmd(
            "start_print", cmdId: "cmd-held-1", taskId: 201, orderId: 3001));
        var s3 = await h.Runner.RunOnceAsync();
        Assert.Equal(1, s3.Printed);
        Assert.Equal(0, s3.Skipped);
        var ack = Assert.Single(h.Cloud.Acks);
        Assert.Equal(("cmd-held-1", true, "已收到开始出纸指令，立即执行"), ack);
        Assert.Empty(h.Runner.HeldTasks);
        Assert.Empty(JsonNode.Parse(File.ReadAllText(heldPath, Encoding.UTF8))!.AsArray());
        Assert.Equal(StationBatchStages.Done, h.Ledger.GetBatch(batch)!.Stage);
        Assert.Single(h.Cloud.EventsOf(StationEvents.PrintSuccess));
    }

    [Fact]
    public async Task E_CloudCaps_duplex_manual_overrides_config_none()
    {
        using var h = new RunnerHarness(duplexMode: "none", autoStart: true);
        var order = RunnerTestData.Order(taskId: "301", orderId: "4001", pages: 3, duplex: "on");
        var batch = RunnerTestData.BatchIdOf(order);
        h.Cloud.EnqueuePullResult(new CloudPullResult(
            new[] { order }, true, null, new JsonObject { ["duplex"] = "manual" }));

        var summary = await h.Runner.RunOnceAsync();

        Assert.Equal(0, summary.Skipped);
        Assert.Equal(0, summary.Printed);
        var outcome = Assert.Single(summary.Outcomes);
        Assert.Equal("awaiting_flip", outcome.Action);
        Assert.True(h.Runner.AwaitingFlip);
        Assert.Equal(StationBatchStages.AwaitingFlip, h.Ledger.GetBatch(batch)!.Stage);
        Assert.Single(h.Cloud.EventsOf(StationEvents.Pass1Done));
    }

    [Fact]
    public async Task E_CloudCaps_auto_start_false_overrides_config_true()
    {
        using var h = new RunnerHarness(autoStart: true);
        var order = RunnerTestData.Order(taskId: "302", orderId: "4002", pages: 1);
        h.Cloud.EnqueuePullResult(new CloudPullResult(
            new[] { order }, true, null, new JsonObject { ["auto_start"] = false }));

        var s1 = await h.Runner.RunOnceAsync();
        Assert.Equal(1, s1.Polled);
        var outcome = Assert.Single(s1.Outcomes);
        Assert.Equal("awaiting_start", outcome.Action);
        Assert.Equal(0, s1.Printed);
        Assert.Null(h.Ledger.GetBatch(RunnerTestData.BatchIdOf(order)));
        Assert.Single(h.Runner.HeldTasks);

        var s2 = await h.Runner.RunOnceAsync();
        Assert.Equal(0, s2.Polled);
        Assert.Equal(1, h.Cloud.PullCalls);
        Assert.Equal(0, s2.Printed);
    }

    [Fact]
    public async Task E_FlipConfirm_mismatch_acks_and_alias_confirm_flip()
    {
        using var h = new RunnerHarness(duplexMode: "manual");
        var wrongBatch = Guid.NewGuid().ToString("D");
        h.Cloud.EnqueueCommand(RunnerTestData.Cmd(
            "flip_confirm", cmdId: "cmd-none", batchId: wrongBatch, taskId: 1));
        var s0 = await h.Runner.RunOnceAsync();
        var a0 = Assert.Single(h.Cloud.Acks);
        Assert.Equal(("cmd-none", false, "当前没有等待翻纸的批次"), a0);
        Assert.Equal(0, s0.Printed);

        h.Cloud.EnqueueCommand(RunnerTestData.Cmd(
            "flip_skip", cmdId: "cmd-skip-none", batchId: wrongBatch));
        await h.Runner.RunOnceAsync();
        Assert.Equal(("cmd-skip-none", false, "当前没有等待翻纸的批次"), h.Cloud.Acks[^1]);

        var order = RunnerTestData.Order(taskId: "401", orderId: "5001", pages: 3, duplex: "on");
        var batch = RunnerTestData.BatchIdOf(order);
        h.Cloud.EnqueuePull(order);
        var s1 = await h.Runner.RunOnceAsync();
        Assert.True(h.Runner.AwaitingFlip);
        Assert.Equal("awaiting_flip", Assert.Single(s1.Outcomes).Action);

        h.Cloud.EnqueueCommand(RunnerTestData.Cmd(
            "flip_confirm", cmdId: "cmd-badbatch", batchId: wrongBatch, taskId: 401));
        var s2 = await h.Runner.RunOnceAsync();
        Assert.True(h.Runner.AwaitingFlip);
        Assert.Equal(0, s2.Printed);
        Assert.Equal(("cmd-badbatch", false, "批次号不匹配"), h.Cloud.Acks[^1]);

        h.Cloud.EnqueueCommand(RunnerTestData.Cmd(
            "flip_confirm", cmdId: "cmd-badtask", batchId: batch, taskId: 999));
        var s3 = await h.Runner.RunOnceAsync();
        Assert.True(h.Runner.AwaitingFlip);
        Assert.Equal(0, s3.Printed);
        Assert.Equal(("cmd-badtask", false, "任务号不匹配"), h.Cloud.Acks[^1]);

        h.Cloud.EnqueueCommand(RunnerTestData.Cmd(
            "flip_skip", cmdId: "cmd-skipbad", batchId: wrongBatch, taskId: 401));
        var s4 = await h.Runner.RunOnceAsync();
        Assert.True(h.Runner.AwaitingFlip);
        Assert.Equal(("cmd-skipbad", false, "批次号不匹配"), h.Cloud.Acks[^1]);
        Assert.Equal(0, s4.Skipped);

        h.Cloud.EnqueueCommand(RunnerTestData.Cmd(
            "confirm_flip", cmdId: "cmd-alias", batchId: batch, taskId: 401));
        var s5 = await h.Runner.RunOnceAsync();
        Assert.False(h.Runner.AwaitingFlip);
        Assert.Equal(1, s5.Printed);
        Assert.Single(s5.Outcomes);
        Assert.Equal(("cmd-alias", true, "已收到翻纸确认，开始第 2 趟"), h.Cloud.Acks[^1]);
        Assert.Equal(StationBatchStages.Done, h.Ledger.GetBatch(batch)!.Stage);
        Assert.Single(h.Cloud.EventsOf(StationEvents.Pass2Start));
        Assert.Single(h.Cloud.EventsOf(StationEvents.PrintSuccess));
        var timeline = h.Cloud.Timeline;
        Assert.True(
            timeline.FindIndex(x => x.StartsWith("ack:cmd-alias:true", StringComparison.Ordinal)) <
            timeline.FindIndex(x => x == "report:" + StationEvents.Pass2Start));
    }

    [Fact]
    public async Task E_PauseResume_ack_and_unknown_command_ignored()
    {
        using var h = new RunnerHarness();
        h.Cloud.EnqueueCommand(RunnerTestData.Cmd("pause", cmdId: "cmd-pause"));
        h.Cloud.EnqueueCommand(RunnerTestData.Cmd("resume", cmdId: "cmd-resume"));
        h.Cloud.EnqueueCommand(RunnerTestData.Cmd("some_unknown", cmdId: "cmd-unknown"));
        var summary = await h.Runner.RunOnceAsync();
        Assert.Equal(2, h.Cloud.Acks.Count);
        Assert.Equal(("cmd-pause", true, "已同步暂停状态"), h.Cloud.Acks[0]);
        Assert.Equal(("cmd-resume", true, "已同步恢复状态"), h.Cloud.Acks[1]);
        Assert.DoesNotContain(h.Cloud.Acks, a => a.CmdId == "cmd-unknown");
        Assert.True(h.Config.AutoStart);
        Assert.Equal(0, summary.Printed);
        Assert.Equal(1, h.Cloud.CommandPollCalls);
    }

    [Fact]
    public async Task E_Poll_and_ack_failures_are_swallowed()
    {
        using var h = new RunnerHarness();
        h.Cloud.PollCommandsException = new CloudException("commands down");
        var s1 = await h.Runner.RunOnceAsync();
        Assert.Equal(0, s1.Printed);
        Assert.Equal(1, h.Cloud.PullCalls);

        h.Cloud.PollCommandsException = null;
        h.Cloud.AckException = new CloudException("ack down");
        h.Cloud.EnqueueCommand(RunnerTestData.Cmd("pause", cmdId: "cmd-pause-x"));
        var s2 = await h.Runner.RunOnceAsync();
        Assert.Equal(0, s2.Printed);
        Assert.Equal(2, h.Cloud.PullCalls);
        Assert.Single(h.Cloud.Acks);
    }

    [Fact]
    public async Task E_Local_Confirm_Skip_and_StartHeld_methods()
    {
        using var h = new RunnerHarness(duplexMode: "manual");
        Assert.Null(await h.Runner.ConfirmFlipAsync());
        Assert.Null(await h.Runner.SkipFlipAsync("x"));
        Assert.Null(await h.Runner.StartHeldTaskAsync("nope"));
        Assert.Null(await h.Runner.StartHeldTaskAsync(""));

        var order = RunnerTestData.Order(taskId: "501", orderId: "6001", pages: 3, duplex: "on");
        var batch = RunnerTestData.BatchIdOf(order);
        h.Cloud.EnqueuePull(order);
        await h.Runner.RunOnceAsync();
        Assert.True(h.Runner.AwaitingFlip);

        var skipped = await h.Runner.SkipFlipAsync("本地跳过");
        Assert.NotNull(skipped);
        Assert.Equal("skip", skipped!.Action);
        Assert.Equal("[REMEDY_SKIP] 本地跳过（已记入半成品补救，未判失败）", skipped.Detail);
        Assert.False(h.Runner.AwaitingFlip);
        Assert.Equal(StationBatchStages.Aborted, h.Ledger.GetBatch(batch)!.Stage);
        Assert.Empty(h.Cloud.EventsOf(StationEvents.PrintFail));
        Assert.False(File.Exists(Path.Combine(h.DataDir, "FAULT")));
        Assert.True(File.Exists(Path.Combine(h.DataDir, "remedy_pending.json")));

        var order2 = RunnerTestData.Order(taskId: "502", orderId: "6002", pages: 3, duplex: "on");
        var batch2 = RunnerTestData.BatchIdOf(order2);
        h.Cloud.EnqueuePull(order2);
        await h.Runner.RunOnceAsync();
        Assert.True(h.Runner.AwaitingFlip);
        var confirmed = await h.Runner.ConfirmFlipAsync();
        Assert.NotNull(confirmed);
        Assert.Equal("printed", confirmed!.Action);
        Assert.False(h.Runner.AwaitingFlip);
        Assert.Equal(StationBatchStages.Done, h.Ledger.GetBatch(batch2)!.Stage);
        Assert.Single(h.Cloud.EventsOf(StationEvents.Pass2Start));
    }

    [Fact]
    public async Task E_Local_StartHeldTask_by_task_and_order_id_without_ack()
    {
        using var h = new RunnerHarness(autoStart: true);
        var order = RunnerTestData.Order(taskId: "511", orderId: "6011", pages: 1);
        order["source"] = "local";
        order["auto_print"] = false;
        var batch = RunnerTestData.BatchIdOf(order);
        h.Cloud.EnqueuePull(order);
        var s1 = await h.Runner.RunOnceAsync();
        Assert.Equal("awaiting_start", Assert.Single(s1.Outcomes).Action);
        Assert.Single(h.Runner.HeldTasks);

        var outcome = await h.Runner.StartHeldTaskAsync("511");
        Assert.NotNull(outcome);
        Assert.Equal("printed", outcome!.Action);
        Assert.Empty(h.Runner.HeldTasks);
        Assert.Equal(StationBatchStages.Done, h.Ledger.GetBatch(batch)!.Stage);
        Assert.Empty(h.Cloud.Acks);

        var order2 = RunnerTestData.Order(taskId: "512", orderId: "6012", pages: 1);
        order2["source"] = "local";
        order2["auto_print"] = false;
        var batch2 = RunnerTestData.BatchIdOf(order2);
        h.Cloud.EnqueuePull(order2);
        await h.Runner.RunOnceAsync();
        Assert.Single(h.Runner.HeldTasks);
        var outcome2 = await h.Runner.StartHeldTaskAsync("6012");
        Assert.NotNull(outcome2);
        Assert.Equal("printed", outcome2!.Action);
        Assert.Equal(StationBatchStages.Done, h.Ledger.GetBatch(batch2)!.Stage);
        Assert.Empty(h.Runner.HeldTasks);
        Assert.Empty(h.Printer.PrintPdfCalls);
    }

    [Fact]
    public async Task E_AwaitingFlip_waiting_keepalive_and_no_pull_until_confirm()
    {
        using var h = new RunnerHarness(duplexMode: "manual", keepaliveInterval: 0.05);
        var order = RunnerTestData.Order(taskId: "521", orderId: "6021", pages: 3, duplex: "on");
        var batch = RunnerTestData.BatchIdOf(order);
        h.Cloud.EnqueuePull(order);

        var s1 = await h.Runner.RunOnceAsync();
        Assert.True(h.Runner.AwaitingFlip);
        Assert.Equal(1, h.Cloud.PullCalls);

        var s2 = await h.Runner.RunOnceAsync();
        Assert.Equal(0, s2.Polled);
        Assert.Equal(1, h.Cloud.PullCalls);
        await Task.Delay(120);
        var s3 = await h.Runner.RunOnceAsync();
        Assert.Equal(0, s3.Polled);
        Assert.Equal(1, h.Cloud.PullCalls);
        Assert.True(h.Runner.AwaitingFlip);

        var keeps = h.Cloud.EventsOf(StationEvents.PrintKeepalive);
        Assert.NotEmpty(keeps);
        Assert.All(keeps, k =>
        {
            Assert.Equal(batch, k.BatchId);
            Assert.Equal(521, k.Data["task_id"]!.GetValue<int>());
            Assert.Equal(StationId, k.StationId);
        });
        Assert.Contains(
            h.Cloud.EventsOf(StationEvents.StationState),
            m => m.Data["paused"]!.GetValue<bool>() == false);
        Assert.Empty(h.Cloud.EventsOf(StationEvents.Pass2Start));

        var outcome = await h.Runner.ConfirmFlipAsync();
        Assert.Equal("printed", outcome!.Action);
        Assert.False(h.Runner.AwaitingFlip);

        var next = RunnerTestData.Order(taskId: "522", orderId: "6022", pages: 1);
        h.Cloud.EnqueuePull(next);
        var s4 = await h.Runner.RunOnceAsync();
        Assert.Equal(1, s4.Printed);
        Assert.Equal(2, h.Cloud.PullCalls);
        Assert.Equal(StationBatchStages.Done, h.Ledger.GetBatch(RunnerTestData.BatchIdOf(next))!.Stage);
    }

    [Fact]
    public async Task E_SendStationStateNow_public_method_and_dispose_semantics()
    {
        using var h = new RunnerHarness(dryRun: false);
        Assert.True(await h.Runner.SendStationStateNowAsync());
        var state = h.Cloud.EventsOf(StationEvents.StationState).Last();
        Assert.False(state.Data["paused"]!.GetValue<bool>());
        Assert.Equal(StationId, state.StationId);

        h.Cloud.SendNowException = new CloudException("send down");
        Assert.False(await h.Runner.SendStationStateNowAsync());

        h.Runner.Dispose();
        h.Runner.Dispose();
        Assert.Equal(0, h.Printer.DisposeCount);
        Assert.False(h.Cloud.Closed);
        var record = h.Ledger.GetBatch("00000000-0000-0000-0000-000000000000");
        Assert.Null(record);
    }

    // ================================================================== F. Keepalive during real printing

    [Fact]
    public async Task F_Real_print_keepalive_periodic_and_station_state()
    {
        using var h = new RunnerHarness(dryRun: false, keepaliveInterval: 0.05);
        var md5 = RunnerTestData.Md5Hex("keepalive");
        var order = RunnerTestData.Order(
            taskId: "7301", orderId: "3301", fileName: "TEST-keep.pdf", pages: 1, md5: md5);
        var batch = RunnerTestData.BatchIdOf(order);
        h.Printer.TotalPages = 1;
        h.Printer.EffectivePages = new[] { 1 };
        h.Printer.SourcePages = new[] { 1 };
        var aliveDuringPrint = false;
        var aliveContent = "";
        h.Printer.PrintPdfCallback = () =>
        {
            var alivePath = Path.Combine(h.DataDir, "station.alive");
            aliveDuringPrint = File.Exists(alivePath);
            try
            {
                if (aliveDuringPrint) aliveContent = File.ReadAllText(alivePath);
            }
            catch (IOException)
            {
            }
            // 2026-12-31 门禁抖动修复：原来固定 Thread.Sleep(200) 再断言 keepalive >= 2，
            // 整套测试并行跑时 50ms 心跳定时器可能被饿死，导致偶发红。改成「打印期间
            // 等到至少 2 次心跳」的条件等待（带 5s 硬上限），既保住「打印中周期上报」
            // 这个语义，又不再赌线程调度时序；上限到点后仍由下面的 Count 断言判红。
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (h.Cloud.EventsOf(StationEvents.PrintKeepalive).Count < 2
                   && DateTime.UtcNow < deadline)
            {
                Thread.Sleep(10);
            }
        };
        h.Cloud.EnqueuePull(order);

        var summary = await h.Runner.RunOnceAsync();

        Assert.Equal(1, summary.Printed);
        Assert.True(aliveDuringPrint);
        Assert.True(double.TryParse(aliveContent.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var aliveTs) && aliveTs > 0);

        var keeps = h.Cloud.EventsOf(StationEvents.PrintKeepalive);
        Assert.True(keeps.Count >= 2, "keepalive count=" + keeps.Count);
        Assert.All(keeps, k =>
        {
            Assert.Equal(batch, k.BatchId);
            Assert.Equal(7301, k.Data["task_id"]!.GetValue<int>());
            Assert.Equal(StationId, k.StationId);
        });
        Assert.Contains(
            h.Cloud.EventsOf(StationEvents.StationState),
            m => m.Data["paused"]!.GetValue<bool>() == false);
        var success = Assert.Single(h.Cloud.EventsOf(StationEvents.PrintSuccess));
        Assert.Equal(batch, success.BatchId);
        Assert.Equal("sent", h.Ledger.PrintSuccessState(batch));
    }

    [Fact]
    public async Task F_Keepalive_send_failures_do_not_break_print_or_failure_accounting()
    {
        using var h = new RunnerHarness(dryRun: false, keepaliveInterval: 0.05);
        var md5 = RunnerTestData.Md5Hex("keepalive-fail");
        var order = RunnerTestData.Order(
            taskId: "7311", orderId: "3311", fileName: "TEST-keep2.pdf", pages: 1, md5: md5);
        var batch = RunnerTestData.BatchIdOf(order);
        h.Printer.TotalPages = 1;
        h.Printer.PrintPdfCallback = () => Thread.Sleep(150);
        h.Cloud.SendNowException = new CloudException("keepalive boom");
        h.Cloud.EnqueuePull(order);

        var summary = await h.Runner.RunOnceAsync();
        Assert.Equal(1, summary.Printed);
        Assert.Equal(StationBatchStages.Done, h.Ledger.GetBatch(batch)!.Stage);
        Assert.Single(h.Cloud.EventsOf(StationEvents.PrintSuccess));
        Assert.True(h.Cloud.SendNowAttempts.Count(a => a.Type == StationEvents.PrintKeepalive) >= 2);

        // 打印失败时 keepalive 发送失败也不改变失败分类/FAULT。
        h.Printer.PrintPdfCallback = null;
        h.Printer.PrintPdfResult = new StationPrintResult(false, "打印机不可用：缺纸");
        var order2 = RunnerTestData.Order(
            taskId: "7312", orderId: "3312", fileName: "TEST-keep3.pdf", pages: 1, md5: md5);
        var batch2 = RunnerTestData.BatchIdOf(order2);
        h.Cloud.EnqueuePull(order2);
        var s2 = await h.Runner.RunOnceAsync();
        Assert.Equal(1, s2.Failed);
        Assert.Equal(StationBatchStages.Aborted, h.Ledger.GetBatch(batch2)!.Stage);
        var fail = Assert.Single(h.Cloud.EventsOf(StationEvents.PrintFail));
        Assert.StartsWith("PRINT_FAILED", fail.Data["code"]!.GetValue<string>());
        Assert.True(File.Exists(Path.Combine(h.DataDir, "FAULT")));
        Assert.Contains("PRINT_FAILED 批次 " + batch2, File.ReadAllText(Path.Combine(h.DataDir, "FAULT"), Encoding.UTF8));
    }

    // ================================================================== G. RunForever

    [Fact]
    public async Task G_RunForever_maxRounds_flush_force_and_poll_interval_delay()
    {
        var waits = new List<TimeSpan>();
        using var h = new RunnerHarness(
            pollInterval: 0.2,
            delay: (span, _) =>
            {
                waits.Add(span);
                return Task.CompletedTask;
            });

        var rounds = await h.Runner.RunForeverAsync(maxRounds: 3);

        Assert.Equal(3, rounds);
        Assert.Equal(2, waits.Count);
        Assert.All(waits, w => Assert.Equal(TimeSpan.FromSeconds(0.2), w));
        Assert.Equal(3, h.Cloud.PullCalls);
        var flushes = h.Cloud.Flushes;
        Assert.True(flushes.Count >= 4);
        Assert.True(flushes[0].Force);
        Assert.All(flushes.Skip(1), f => Assert.False(f.Force));
    }

    [Fact]
    public async Task G_RunForever_pull_error_backoff_sequence()
    {
        var waits = new List<TimeSpan>();
        using var h = new RunnerHarness(
            pollInterval: 1.25,
            delay: (span, _) =>
            {
                waits.Add(span);
                return Task.CompletedTask;
            });
        for (var i = 0; i < 6; i++)
        {
            h.Cloud.EnqueuePullFailure(new CloudException("拉单失败", retryable: true));
        }

        var rounds = await h.Runner.RunForeverAsync(maxRounds: 6);

        Assert.Equal(6, rounds);
        Assert.Equal(5, waits.Count);
        var expected = new[] { 45.0, 67.5, 101.25, 151.875, 180.0 };
        for (var i = 0; i < expected.Length; i++)
        {
            Assert.Equal(expected[i], waits[i].TotalSeconds, 6);
        }
        Assert.Equal(6, h.Cloud.PullCalls);
        var flushes = h.Cloud.Flushes;
        Assert.True(flushes[0].Force);
        Assert.All(flushes.Skip(1), f => Assert.False(f.Force));
        // pull 失败轮没有收尾 flush：每轮只 flush 一次。
        Assert.Equal(6, flushes.Count);
    }

    [Fact]
    public async Task G_RunForever_success_resets_backoff_state()
    {
        var waits = new List<TimeSpan>();
        using var h = new RunnerHarness(
            pollInterval: 1.25,
            delay: (span, _) =>
            {
                waits.Add(span);
                return Task.CompletedTask;
            });
        h.Cloud.EnqueuePullFailure(new CloudException("fail-1", retryable: true));
        h.Cloud.EnqueuePullFailure(new CloudException("fail-2", retryable: true));
        h.Cloud.EnqueuePullFailure(null);
        h.Cloud.EnqueuePullFailure(new CloudException("fail-3", retryable: true));
        h.Cloud.EnqueuePullFailure(null);

        var rounds = await h.Runner.RunForeverAsync(maxRounds: 5);

        Assert.Equal(5, rounds);
        Assert.Equal(4, waits.Count);
        var expected = new[] { 45.0, 67.5, 1.25, 45.0 };
        for (var i = 0; i < expected.Length; i++)
        {
            Assert.Equal(expected[i], waits[i].TotalSeconds, 6);
        }
    }

    [Fact]
    public async Task G_RunForever_cancel_during_delay_returns_completed_rounds()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var h = new RunnerHarness(
            pollInterval: 5.0,
            delay: async (_, ct) =>
            {
                entered.TrySetResult();
                await Task.Delay(Timeout.Infinite, ct);
            });
        using var cts = new CancellationTokenSource();
        var running = h.Runner.RunForeverAsync(cts.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cts.Cancel();
        var rounds = await running.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, rounds);

        using var h2 = new RunnerHarness();
        var rounds2 = await h2.Runner.RunForeverAsync(new CancellationToken(canceled: true), maxRounds: 5);
        Assert.Equal(0, rounds2);
        Assert.Equal(0, h2.Cloud.PullCalls);
    }

    [Fact]
    public void G_Sync_wrappers_RunOnce_and_RunForever()
    {
        using var h = new RunnerHarness();
        var order = RunnerTestData.Order(taskId: "7401", orderId: "3401", pages: 1);
        h.Cloud.EnqueuePull(order);
        var summary = h.Runner.RunOnce();
        Assert.Equal(1, summary.Printed);
        Assert.Equal(StationBatchStages.Done, h.Ledger.GetBatch(RunnerTestData.BatchIdOf(order))!.Stage);

        var rounds = h.Runner.RunForever(maxRounds: 1);
        Assert.Equal(1, rounds);
    }

    // ================================================================== H. Hot reload

    [Fact]
    public async Task H_HotReload_auto_start_and_second_rotate_and_invalid_file()
    {
        var configPath = Path.Combine(
            Path.GetTempPath(), "hn-m5-runner-config-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            using var h = new RunnerHarness(
                dryRun: true, duplexMode: "none", autoStart: true, secondRotate180: true,
                configPath: configPath);
            Assert.Equal(Path.GetFullPath(configPath), h.Config.ConfigPath);

            var s1 = await h.Runner.RunOnceAsync();
            Assert.Equal(1, h.Cloud.PullCalls);
            Assert.True(h.Config.AutoStart);
            Assert.True(h.Config.SecondRotate180);
            Assert.Equal(0, s1.Polled);

            var fresh = StationConfig.Load(configPath);
            fresh.AutoStart = false;
            fresh.SecondRotate180 = false;
            fresh.Save(configPath);
            File.SetLastWriteTimeUtc(configPath, DateTime.UtcNow.AddSeconds(5));

            var s2 = await h.Runner.RunOnceAsync();
            Assert.False(h.Config.AutoStart);
            Assert.False(h.Config.SecondRotate180);
            Assert.Equal(0, s2.Polled);
            Assert.Equal(1, h.Cloud.PullCalls);

            // 坏配置（非法 JSON）保留旧值且不能拉单（auto_start 仍为 false）。
            File.WriteAllText(configPath, "{ not valid json");
            File.SetLastWriteTimeUtc(configPath, DateTime.UtcNow.AddSeconds(10));
            var s3 = await h.Runner.RunOnceAsync();
            Assert.False(h.Config.AutoStart);
            Assert.False(h.Config.SecondRotate180);
            Assert.Equal(0, s3.Polled);
            Assert.Equal(1, h.Cloud.PullCalls);
            Assert.True(h.Log.Contains("热加载配置失败"));
        }
        finally
        {
            try { File.Delete(configPath); } catch { }
        }
    }

    [Fact]
    public async Task H_HotReload_duplex_manual_makes_dry_duplex_order_await_flip()
    {
        var configPath = Path.Combine(
            Path.GetTempPath(), "hn-m5-runner-config-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            using var h = new RunnerHarness(
                dryRun: true, duplexMode: "none", autoStart: true, configPath: configPath);
            var order = RunnerTestData.Order(taskId: "901", orderId: "9501", pages: 3, duplex: "on");
            var batch = RunnerTestData.BatchIdOf(order);
            h.Cloud.EnqueuePull(order);

            var s1 = await h.Runner.RunOnceAsync();
            var o1 = Assert.Single(s1.Outcomes);
            Assert.Equal("unsupported", o1.Action);
            Assert.Equal(1, s1.Skipped);
            Assert.Equal(0, s1.Printed);
            Assert.Null(h.Ledger.GetBatch(batch));

            var fresh = StationConfig.Load(configPath);
            fresh.DuplexMode = "manual";
            fresh.Save(configPath);
            File.SetLastWriteTimeUtc(configPath, DateTime.UtcNow.AddSeconds(5));
            h.Cloud.EnqueuePull(order);

            var s2 = await h.Runner.RunOnceAsync();
            Assert.Equal("manual", h.Config.DuplexMode);
            Assert.Equal(0, s2.Skipped);
            Assert.Equal(1, s2.Polled);
            var o2 = Assert.Single(s2.Outcomes);
            Assert.Equal("awaiting_flip", o2.Action);
            Assert.True(h.Runner.AwaitingFlip);
            Assert.Equal(StationBatchStages.AwaitingFlip, h.Ledger.GetBatch(batch)!.Stage);
        }
        finally
        {
            try { File.Delete(configPath); } catch { }
        }
    }
}
