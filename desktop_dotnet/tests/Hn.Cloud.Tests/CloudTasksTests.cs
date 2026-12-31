using System.Text.Json.Nodes;

namespace Hn.Cloud.Tests;

public class CloudTasksTests
{
    [Fact]
    public void Parser_reads_backend_shaped_options_nested_aliases_and_preserves_source_and_raw_unknowns()
    {
        var payload = JsonNode.Parse("""
        {
          "type": "print_task",
          "task_id": 101,
          "order_id": 5,
          "order_number": "HN20261220-0001",
          "file_url": "https://cloud.example.test/api/file/download?file_id=f1&task_id=101",
          "file_name": "测试文档.pdf",
          "file_id": "f1",
          "source_md5": "abc123",
          "auto_print": 1,
          "schedule_mode": "at",
          "scheduled_at": "2026-12-21 08:00:00",
          "scheduled_ts": 1766275200,
          "schedule_frozen": 0,
          "options": {
            "copies": 2, "duplex": "off", "page_range": "1-2", "image_orientation": "landscape",
            "simplex_pages": " 1 ", "blank_tail_exclude": 1
          },
          "delivery_enabled": true, "delivery_location": "站点A", "urgency": "高",
          "cover_page": true, "cover_page_price": 0, "remark": "备注", "owner_name": "值班员",
          "is_admin_print": true, "uploader_is_admin": false, "bound_owner_name": "成员甲",
          "source": "wechat", "server_ts": 1766275100, "retention_hours": 48,
          "unknown_future": { "keep": [1, 2, 3] }
        }
        """);
        Assert.True(CloudPrintTaskParser.TryParse(payload, out var task));
        Assert.NotNull(task);
        Assert.Equal(101, task!.TaskId);
        Assert.Equal(5, task.OrderId);
        Assert.Equal("HN20261220-0001", task.OrderNumber);
        Assert.Equal("测试文档.pdf", task.FileName);
        Assert.Equal("f1", task.FileId);
        Assert.Equal(2, task.Copies);
        Assert.Equal("off", task.Duplex);
        Assert.Equal("1-2", task.PageRange);
        Assert.Equal("https://cloud.example.test/api/file/download?file_id=f1&task_id=101", task.DownloadUrl);
        Assert.Equal("wechat", task.Source);
        Assert.Equal("abc123", task.SourceMd5);
        Assert.Equal("landscape", task.ImageOrientation);
        Assert.Equal("1", task.SimplexPages);
        Assert.True(task.BlankTailExclude);
        Assert.True(task.AutoPrint);
        Assert.Equal("at", task.ScheduleMode);
        Assert.Equal("2026-12-21 08:00:00", task.ScheduledAt);
        Assert.Equal(1766275200, task.ScheduledTs);
        Assert.False(task.ScheduleFrozen);
        Assert.Equal("备注", task.Remark);
        Assert.Equal("值班员", task.OwnerName);
        Assert.True(task.IsAdminPrint);
        Assert.False(task.UploaderIsAdmin);
        Assert.Equal("成员甲", task.BoundOwnerName);
        Assert.Equal("站点A", task.DeliveryLocation);
        Assert.True(task.DeliveryEnabled);
        Assert.Equal("高", task.Urgency);
        Assert.True(task.CoverPage);
        Assert.Equal(0.10, task.CoverPagePrice, precision: 9); // Python `or 0.10`
        Assert.Equal(1766275100, task.ServerTs);
        Assert.Equal(48, task.RetentionHours);
        Assert.Equal(3, task.Raw["unknown_future"]!["keep"]![2]!.GetValue<int>());
    }

    [Fact]
    public void Parser_supports_legacy_top_level_fields_alias_id_and_rejects_missing_or_invalid_task_id()
    {
        var legacy = JsonNode.Parse("""
        {
          "id": 7, "file": "legacy.pdf", "download_url": "https://cloud.example.test/legacy",
          "copies": 3, "duplex": "off", "page_range": "2-3", "source": "app"
        }
        """);
        Assert.True(CloudPrintTaskParser.TryParse(legacy, out var task));
        Assert.Equal(7, task!.TaskId);
        Assert.Equal("legacy.pdf", task.FileName); // 旧后端 file 别名
        Assert.Equal(3, task.Copies);
        Assert.Equal("off", task.Duplex);
        Assert.Equal("auto", task.ImageOrientation);
        Assert.Equal("now", task.ScheduleMode);
        Assert.Equal("低", task.Urgency);
        Assert.Equal("app", task.Source);
        Assert.Equal(0.10, task.CoverPagePrice, precision: 9);

        Assert.False(CloudPrintTaskParser.TryParse(JsonNode.Parse("{}"), out _));
        Assert.False(CloudPrintTaskParser.TryParse(JsonNode.Parse("{\"task_id\":0}"), out _));
        Assert.False(CloudPrintTaskParser.TryParse(JsonNode.Parse("{\"task_id\":-1}"), out _));
        Assert.False(CloudPrintTaskParser.TryParse(JsonNode.Parse("[1,2]"), out _));
        Assert.False(CloudPrintTaskParser.TryParse(null, out _));

        Assert.True(CloudPrintTaskParser.TryParse(JsonNode.Parse("{\"task_id\":9,\"options\":{\"copies\":0}}"), out var zeroCopies));
        Assert.Equal(0, zeroCopies!.Copies); // Python int(options.get("copies", 1) or 0) -> 0
        Assert.True(CloudPrintTaskParser.TryParse(JsonNode.Parse("{\"task_id\":10}"), out var noSource));
        Assert.Equal("", noSource!.Source); // 缺失不猜来源
    }

    [Fact]
    public void Report_payloads_match_python_fields_and_never_include_or_rewrite_source()
    {
        var task = JsonNode.Parse("{\"task_id\":101,\"source\":\"app\",\"options\":{\"copies\":1,\"duplex\":\"on\"}}");
        Assert.True(CloudPrintTaskParser.TryParse(task, out var parsed));
        var coverage = new JsonObject { ["run_id"] = "run-1", ["pages"] = new JsonArray(12.5, 7.5) };
        var success = CloudTaskReportPayloads.BuildSuccess(101, new CloudTaskSuccessData(2, "off", "1-2", 2, OwnerName: "值班员", IsAdminPrint: true, Coverage: coverage));
        Assert.Equal(101, success["task_id"]!.GetValue<int>());
        Assert.Equal(2, success["copies"]!.GetValue<int>());
        Assert.Equal("off", success["duplex"]!.GetValue<string>());
        Assert.Equal("1-2", success["page_range"]!.GetValue<string>());
        Assert.Equal(2, success["page_count"]!.GetValue<int>());
        Assert.Equal("值班员", success["owner_name"]!.GetValue<string>());
        Assert.True(success["is_admin_print"]!.GetValue<bool>());
        Assert.Equal("run-1", success["coverage"]!["run_id"]!.GetValue<string>());
        Assert.False(success.ContainsKey("source"));

        var withoutOwner = CloudTaskReportPayloads.BuildSuccess(102, new CloudTaskSuccessData(1, "on", "", 1));
        Assert.False(withoutOwner.ContainsKey("owner_name"));
        Assert.False(withoutOwner.ContainsKey("coverage"));
        Assert.False(withoutOwner.ContainsKey("source"));

        var fail = CloudTaskReportPayloads.BuildFailure(101, "下载失败");
        Assert.Equal(101, fail["task_id"]!.GetValue<int>());
        Assert.Equal("下载失败", fail["error"]!.GetValue<string>());
        Assert.False(fail.ContainsKey("source"));
        Assert.Equal("app", parsed!.Source);
        Assert.Equal("app", parsed.Raw["source"]!.GetValue<string>());
    }

    [Fact]
    public void Inbox_dedupes_pending_inflight_and_terminal_and_generates_terminal_report_once()
    {
        var inbox = new CloudTaskInbox();
        var received = new List<int>();
        inbox.TaskReceived += (_, task) => received.Add(task.TaskId);
        Assert.True(CloudPrintTaskParser.TryParse(JsonNode.Parse("{\"task_id\":1,\"source\":\"wechat\"}"), out var t1));
        Assert.True(CloudPrintTaskParser.TryParse(JsonNode.Parse("{\"task_id\":2,\"source\":\"app\"}"), out var t2));

        Assert.True(inbox.TryAccept(t1!, out var reason));
        Assert.Equal("accepted", reason);
        Assert.False(inbox.TryAccept(t1!, out reason));
        Assert.Equal("duplicate", reason);
        Assert.Single(received);
        Assert.Equal(1, inbox.PendingCount);

        Assert.True(inbox.TryBegin(1, out var begun));
        Assert.Equal(1, begun!.TaskId);
        Assert.Equal(0, inbox.PendingCount);
        Assert.Equal(1, inbox.InflightCount);
        Assert.False(inbox.TryBegin(999, out _));
        Assert.False(inbox.TryAccept(t1!, out reason)); // inflight 重复也拒绝

        var success = inbox.ReportSuccess(1, new CloudTaskSuccessData(1, "off", "", 1));
        Assert.NotNull(success);
        Assert.Equal(CloudTaskOutcome.Success, success!.Outcome);
        Assert.Equal(1, success.ReportPayload["task_id"]!.GetValue<int>());
        Assert.Null(inbox.ReportSuccess(1, new CloudTaskSuccessData(1, "off", "", 1)));
        Assert.Null(inbox.ReportFailure(1, "late failure"));
        Assert.Equal(1, inbox.TerminalCount);
        Assert.Equal(0, inbox.InflightCount);
        Assert.False(inbox.TryAccept(t1!, out reason)); // terminal 后推送/重连重推不再接单
        Assert.Single(received);
        Assert.Single(inbox.SnapshotTerminal());

        Assert.True(inbox.TryAccept(t2!, out reason));
        var failure = inbox.ReportFailure(2, "下载失败: 404");
        Assert.NotNull(failure);
        Assert.Equal(CloudTaskOutcome.Failed, failure!.Outcome);
        Assert.Equal("下载失败: 404", failure.Error);
        Assert.Equal("下载失败: 404", failure.ReportPayload["error"]!.GetValue<string>());
        Assert.Equal(CloudTaskOutcome.Failed, inbox.GetTerminal(2)!.Outcome);
        Assert.Null(inbox.GetTerminal(3));
        Assert.Equal(2, inbox.TerminalCount);
        Assert.Equal(2, received.Count);
        Assert.Throws<ArgumentOutOfRangeException>(() => CloudTaskReportPayloads.BuildSuccess(0, new CloudTaskSuccessData(1, "off", "", 1)));
    }

    [Fact]
    public void Parser_and_report_payloads_forward_color_collate_pages_per_sheet_with_defaults()
    {
        var optionsPayload = JsonNode.Parse("""
        {
          "task_id": 201,
          "options": { "color_mode": "COLOR", "collate": false, "pages_per_sheet": "4" }
        }
        """);
        Assert.True(CloudPrintTaskParser.TryParse(optionsPayload, out var optionTask));
        Assert.Equal("color", optionTask!.ColorMode);
        Assert.False(optionTask.Collate);
        Assert.Equal(4, optionTask.PagesPerSheet);

        var rootPayload = JsonNode.Parse("""
        {
          "task_id": 202,
          "color_mode": "bw", "collate": 0, "pages_per_sheet": 3
        }
        """);
        Assert.True(CloudPrintTaskParser.TryParse(rootPayload, out var rootTask));
        Assert.Equal("bw", rootTask!.ColorMode);
        Assert.False(rootTask.Collate);
        Assert.Equal(1, rootTask.PagesPerSheet); // 非 {1,2,4,6,8,16} 回落 1

        var defaultsPayload = JsonNode.Parse("""{ "task_id": 203 }""");
        Assert.True(CloudPrintTaskParser.TryParse(defaultsPayload, out var defaults));
        Assert.Equal("grayscale", defaults!.ColorMode);
        Assert.True(defaults.Collate);
        Assert.Equal(1, defaults.PagesPerSheet);

        var invalidPayload = JsonNode.Parse("""{ "task_id": 204, "color_mode": "bogus", "collate": true, "pages_per_sheet": 8 }""");
        Assert.True(CloudPrintTaskParser.TryParse(invalidPayload, out var invalid));
        Assert.Equal("grayscale", invalid!.ColorMode);
        Assert.True(invalid.Collate);
        Assert.Equal(8, invalid.PagesPerSheet);

        var success = CloudTaskReportPayloads.BuildSuccess(201, new CloudTaskSuccessData(
            2, "on", "1-4", 4, OwnerName: null, IsAdminPrint: false, Coverage: null,
            ColorMode: "color", Collate: false, PagesPerSheet: 4));
        Assert.Equal("color", success["color_mode"]!.GetValue<string>());
        Assert.False(success["collate"]!.GetValue<bool>());
        Assert.Equal(4, success["pages_per_sheet"]!.GetValue<int>());
        Assert.False(success.ContainsKey("source"));

        // 旧构造调用仍兼容，默认输出灰度/对照/1-up
        var legacy = CloudTaskReportPayloads.BuildSuccess(202, new CloudTaskSuccessData(1, "off", "", 1));
        Assert.Equal("grayscale", legacy["color_mode"]!.GetValue<string>());
        Assert.True(legacy["collate"]!.GetValue<bool>());
        Assert.Equal(1, legacy["pages_per_sheet"]!.GetValue<int>());
    }
}
