using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Hn.Persistence.Tests;

public class DuplexRemedyLedgerTests
{
    [Fact]
    public void Models_carry_json_extension_data_attributes()
    {
        Assert.NotNull(typeof(DuplexRemedyRecord)
            .GetProperty(nameof(DuplexRemedyRecord.ExtensionData))!
            .GetCustomAttribute<JsonExtensionDataAttribute>());
        Assert.NotNull(typeof(DuplexRemedyFilePlan)
            .GetProperty(nameof(DuplexRemedyFilePlan.ExtensionData))!
            .GetCustomAttribute<JsonExtensionDataAttribute>());
        Assert.NotNull(typeof(DuplexRemedyItem)
            .GetProperty(nameof(DuplexRemedyItem.ExtensionData))!
            .GetCustomAttribute<JsonExtensionDataAttribute>());
    }

    [Fact]
    public void Roundtrip_preserves_unknown_fields_at_all_levels_and_chinese_text()
    {
        using var temp = new DuplexRemedyTempDirectory();
        var ledger = DuplexRemedyLedger.ForConfig(Path.Combine(temp.Path, "print_config.json"));
        var raw = """
        {
          "version": 1,
          "saved_at": "2026-12-18 09:00:00",
          "future_top": { "中文": [1, { "deep": "嵌套值" }] },
          "records": [
            {
              "version": 1,
              "id": "keep-1",
              "created_at": "2026-12-18 08:00:00",
              "updated_at": "2026-12-18 08:05:00",
              "state": "pending",
              "stage": "pass1_done",
              "reason": "原始中文原因",
              "printer": "Fake Print",
              "paper": "A4",
              "dpi": 600,
              "scale_mode": "fit",
              "scale_percent": 100,
              "rotate_mode": "per_file",
              "rotate": false,
              "first": "odd",
              "reverse_second": true,
              "second_rotate_180": true,
              "landscape_fill": true,
              "tray_foreign": 1,
              "sheet_count": 2,
              "total_sides": 4,
              "file_plans": [
                { "label": "a.pdf", "pages": [1, 2, 3, 4], "duplex": true,
                  "second_rotate": null, "future_plan": "计划中文" }
              ],
              "items": [
                { "idx": 0, "tab_key": "t1", "task_id": 4321, "order_id": 99,
                  "order_number": "HN20261218-0099", "display_name": "论文.pdf",
                  "file_path": "D:/x/论文.pdf", "copies": 1, "duplex": "on",
                  "page_range": "", "page_count": 4, "owner_name": "张三",
                  "is_admin_print": false, "future_item": { "x": "条目中文" } }
              ],
              "pdf": "",
              "attempts": 0,
              "last_error": "",
              "future_record": { "note": "中文备注", "arr": [true, null, 3] }
            }
          ]
        }
        """;
        File.WriteAllText(ledger.ManifestPath, raw);

        var read = ledger.ReadManifest(DuplexRemedyTestSupport.FixedNow);
        Assert.True(read.Healthy);
        var record = Assert.Single(read.Records);
        Assert.Equal("keep-1", record.Id);
        Assert.Equal("keep-1", ledger.Pending(DuplexRemedyTestSupport.FixedNow)[0].Id);
        Assert.Equal("中文备注", record.ExtensionData["future_record"].GetProperty("note").GetString());
        Assert.Equal(3, record.ExtensionData["future_record"].GetProperty("arr")[2].GetInt32());
        Assert.Equal("计划中文", record.FilePlans[0].ExtensionData["future_plan"].GetString());
        Assert.Equal("条目中文", record.Items[0].ExtensionData["future_item"].GetProperty("x").GetString());
        Assert.Equal("嵌套值", read.TopLevelExtra["future_top"].GetProperty("中文")[1].GetProperty("deep").GetString());

        var updated = ledger.Update("keep-1", rec => rec.Reason = "更新后的中文原因", DuplexRemedyTestSupport.FixedNow.AddMinutes(5));
        Assert.NotNull(updated);
        var added = DuplexRemedyTestSupport.RecordWithPlan(id: "add-1");
        using (var extraDoc = JsonDocument.Parse("{\"词\":\"新增\"}"))
        {
            added.ExtensionData["future_added"] = extraDoc.RootElement.Clone();
        }
        added.FilePlans[0].ExtensionData["future_plan_model"] =
            JsonDocument.Parse("\"模型计划\"").RootElement.Clone();

        var saved = ledger.Add(added, DuplexRemedyTestSupport.FixedNow.AddMinutes(6));
        Assert.NotNull(saved);

        var text = File.ReadAllText(ledger.ManifestPath);
        Assert.Contains("中文备注", text);
        Assert.Contains("嵌套值", text);
        Assert.Contains("计划中文", text);
        Assert.Contains("条目中文", text);
        Assert.Contains("新增", text);
        Assert.DoesNotContain("\\u4e2d", text);

        var again = ledger.ReadManifest(DuplexRemedyTestSupport.FixedNow.AddMinutes(7));
        Assert.True(again.Healthy);
        Assert.Equal(2, again.Records.Count);
        var keep = again.Records.Single(r => r.Id == "keep-1");
        Assert.Equal("更新后的中文原因", keep.Reason);
        Assert.Equal("2026-12-18 10:05:00", keep.UpdatedAt);
        Assert.Equal("中文备注", keep.ExtensionData["future_record"].GetProperty("note").GetString());
        Assert.Equal("计划中文", keep.FilePlans[0].ExtensionData["future_plan"].GetString());
        Assert.Equal("条目中文", keep.Items[0].ExtensionData["future_item"].GetProperty("x").GetString());
        var addedRead = again.Records.Single(r => r.Id == "add-1");
        Assert.Equal("新增", addedRead.ExtensionData["future_added"].GetProperty("词").GetString());
        Assert.Equal("模型计划", addedRead.FilePlans[0].ExtensionData["future_plan_model"].GetString());
        Assert.Equal("嵌套值", again.TopLevelExtra["future_top"].GetProperty("中文")[1].GetProperty("deep").GetString());

        Assert.True(ledger.Save(again.Records, DuplexRemedyTestSupport.FixedNow.AddMinutes(8)));
        var afterSave = ledger.ReadManifest(DuplexRemedyTestSupport.FixedNow.AddMinutes(9));
        Assert.Equal("嵌套值", afterSave.TopLevelExtra["future_top"].GetProperty("中文")[1].GetProperty("deep").GetString());
        Assert.Equal("模型计划", afterSave.Records.Single(r => r.Id == "add-1").FilePlans[0].ExtensionData["future_plan_model"].GetString());
    }

    [Fact]
    public void Old_versions_and_malformed_values_are_normalized_like_python()
    {
        using var temp = new DuplexRemedyTempDirectory();
        var ledger = DuplexRemedyLedger.ForConfigDirectory(temp.Path);
        File.WriteAllText(ledger.ManifestPath, """
        {
          "version": 77,
          "legacy_top": "旧",
          "records": [
            { "id": "old-1", "legacy_flag": true },
            {
              "id": 123,
              "created_at": 456,
              "state": "weird",
              "stage": "weird",
              "first": "EVEN",
              "scale_mode": "PERCENT",
              "scale_percent": "151.5",
              "rotate_mode": "weird",
              "rotate": "yes",
              "reverse_second": "0",
              "second_rotate_180": "bad",
              "landscape_fill": 0,
              "tray_foreign": -3,
              "sheet_count": "7",
              "total_sides": 2.9,
              "attempts": -2,
              "dpi": "600",
              "pdf": 123,
              "file_plans": [
                { "label": "", "pages": ["2", 0, -1, 3.9, "bad"], "duplex": 0,
                  "second_rotate": null, "extra_p": { "k": "值" } },
                "junk",
                { "label": "x", "pages": [0] }
              ],
              "items": [
                { "idx": "2", "task_id": "4321", "order_id": 9.8,
                  "order_number": 123, "display_name": null, "file_path": 5,
                  "copies": "0", "duplex": "", "page_range": null,
                  "page_count": "bad", "owner_name": false, "is_admin_print": "0",
                  "extra_i": [1, "二"] },
                "junk"
              ],
              "unknown_r": { "中": [1, 2] }
            }
          ]
        }
        """);

        var read = ledger.ReadManifest(DuplexRemedyTestSupport.FixedNow);
        Assert.True(read.Healthy);
        Assert.Equal(2, read.Records.Count);

        var old = read.Records.Single(r => r.Id == "old-1");
        Assert.Equal(1, old.Version);
        Assert.Equal("2026-12-18 10:00:00", old.CreatedAt);
        Assert.Equal("2026-12-18 10:00:00", old.UpdatedAt);
        Assert.Equal(DuplexRemedyLedger.StatePending, old.State);
        Assert.Equal(DuplexRemedyLedger.StagePass1Done, old.Stage);
        Assert.Equal(DuplexRemedyLedger.ScaleFit, old.ScaleMode);
        Assert.Equal(100, old.ScalePercent);
        Assert.Equal(DuplexRemedyLedger.RotatePerFile, old.RotateMode);
        Assert.Equal(DuplexRemedyLedger.FirstOdd, old.First);
        Assert.True(old.ReverseSecond);
        Assert.True(old.SecondRotate180);
        Assert.True(old.LandscapeFill);
        Assert.Equal(0, old.Attempts);
        Assert.Empty(old.FilePlans);
        Assert.Empty(old.Items);
        Assert.True(old.ExtensionData["legacy_flag"].GetBoolean());

        var rec = read.Records.Single(r => r.Id == "123");
        Assert.Equal("456", rec.CreatedAt);
        Assert.Equal("456", rec.UpdatedAt);
        Assert.Equal(DuplexRemedyLedger.StatePending, rec.State);
        Assert.Equal(DuplexRemedyLedger.StagePass1Done, rec.Stage);
        Assert.Equal(DuplexRemedyLedger.FirstOdd, rec.First);
        Assert.Equal("percent", rec.ScaleMode);
        Assert.Equal(152, rec.ScalePercent);
        Assert.Equal(DuplexRemedyLedger.RotatePerFile, rec.RotateMode);
        Assert.True(rec.Rotate);
        Assert.False(rec.ReverseSecond);
        Assert.False(rec.SecondRotate180);
        Assert.False(rec.LandscapeFill);
        Assert.Equal(0, rec.TrayForeign);
        Assert.Equal(7, rec.SheetCount);
        Assert.Equal(2, rec.TotalSides);
        Assert.Equal(0, rec.Attempts);
        Assert.Equal(600, rec.Dpi);
        Assert.Equal("123", rec.Pdf);
        var plan = Assert.Single(rec.FilePlans);
        Assert.Equal("文件", plan.Label);
        Assert.Equal(new[] { 2, 3 }, plan.Pages);
        Assert.False(plan.Duplex);
        Assert.Null(plan.SecondRotate);
        Assert.Equal("值", plan.ExtensionData["extra_p"].GetProperty("k").GetString());
        var item = Assert.Single(rec.Items);
        Assert.Equal(2, item.Idx);
        Assert.Equal(4321, item.TaskId);
        Assert.Equal(9, item.OrderId);
        Assert.Equal("123", item.OrderNumber);
        Assert.Equal(string.Empty, item.DisplayName);
        Assert.Equal("5", item.FilePath);
        Assert.Equal(1, item.Copies);
        Assert.Equal("off", item.Duplex);
        Assert.Equal(string.Empty, item.PageRange);
        Assert.Equal(0, item.PageCount);
        Assert.Equal("False", item.OwnerName);
        Assert.False(item.IsAdminPrint);
        Assert.Equal("二", item.ExtensionData["extra_i"][1].GetString());
        Assert.Equal(2, rec.ExtensionData["unknown_r"].GetProperty("中")[1].GetInt32());
        Assert.Equal(2, ledger.Load(now: DuplexRemedyTestSupport.FixedNow).Count);

        Assert.True(ledger.Save(read.Records, DuplexRemedyTestSupport.FixedNow, read.TopLevelExtra));
        var saved = ledger.ReadManifest(DuplexRemedyTestSupport.FixedNow);
        Assert.True(saved.Healthy);
        Assert.Equal("旧", saved.TopLevelExtra["legacy_top"].GetString());
        Assert.Equal("值", saved.Records.Single(r => r.Id == "123").FilePlans[0].ExtensionData["extra_p"].GetProperty("k").GetString());
        Assert.Equal(2, saved.Records.Single(r => r.Id == "123").ExtensionData["unknown_r"].GetProperty("中")[1].GetInt32());
    }

    [Fact]
    public void Missing_manifest_is_empty_unhealthy_and_add_creates_it()
    {
        using var temp = new DuplexRemedyTempDirectory();
        var configPath = Path.Combine(temp.Path, "print_config.json");
        var ledger = DuplexRemedyLedger.ForConfig(configPath, () => DuplexRemedyTestSupport.FixedNow);
        Assert.Equal(Path.Combine(temp.Path, DuplexRemedyLedger.ManifestName), ledger.ManifestPath);
        Assert.Equal(DuplexRemedyLedger.PendingPdfDirectory(temp.Path), ledger.PdfDirectory);
        Assert.Equal(
            Path.Combine(Path.GetFullPath(temp.Path), DuplexRemedyLedger.PdfDirectoryName),
            DuplexRemedyLedger.PendingPdfDirectory(temp.Path));

        var read = ledger.ReadManifest();
        Assert.False(read.Healthy);
        Assert.Empty(read.Records);
        Assert.Empty(read.TopLevelExtra);
        Assert.Empty(ledger.Load());
        Assert.Empty(ledger.LoadAll());
        Assert.Empty(ledger.Pending());
        Assert.Equal(0, ledger.PendingCount());
        Assert.Null(ledger.Get("nope"));
        Assert.Null(ledger.Get("nope", includeDone: false));

        var made = DuplexRemedyTestSupport.RecordWithPlan(pdf: "");
        var added = ledger.Add(made, DuplexRemedyTestSupport.FixedNow);
        Assert.NotNull(added);
        Assert.Equal("20261218-100000-" + (Environment.ProcessId % 10000).ToString("0000"), added.Id);
        Assert.Equal("2026-12-18 10:00:00", added.CreatedAt);
        Assert.Equal("2026-12-18 10:00:00", added.UpdatedAt);
        Assert.Equal(DuplexRemedyLedger.StatePending, added.State);
        Assert.True(File.Exists(ledger.ManifestPath));
        Assert.False(Directory.Exists(ledger.PdfDirectory));
        Assert.Equal(1, ledger.PendingCount());
        Assert.True(ledger.ReadManifest().Healthy);

        var older = DuplexRemedyTestSupport.RecordWithPlan(id: "older", now: DuplexRemedyTestSupport.FixedNow.AddHours(-3));
        var olderAdded = ledger.Add(older, DuplexRemedyTestSupport.FixedNow.AddMinutes(1));
        Assert.NotNull(olderAdded);
        Assert.Equal("2026-12-18 07:00:00", olderAdded.CreatedAt);
        Assert.Equal("2026-12-18 10:01:00", olderAdded.UpdatedAt);
        Assert.Equal(2, ledger.PendingCount());
    }

    [Fact]
    public void Corrupt_json_is_quarantined_and_returns_empty_without_throwing()
    {
        using var temp = new DuplexRemedyTempDirectory();
        var ledger = DuplexRemedyLedger.ForConfigDirectory(temp.Path);
        const string broken = "{\"version\": 1, \"records\": [";
        File.WriteAllText(ledger.ManifestPath, broken);

        var read = ledger.ReadManifest(DuplexRemedyTestSupport.FixedNow);
        Assert.False(read.Healthy);
        Assert.Empty(read.Records);
        Assert.False(File.Exists(ledger.ManifestPath));
        var quarantined = ledger.ManifestPath + ".bad-20261218100000";
        Assert.True(File.Exists(quarantined));
        Assert.Equal(broken, File.ReadAllText(quarantined));

        var added = ledger.Add(DuplexRemedyTestSupport.RecordWithPlan(), DuplexRemedyTestSupport.FixedNow);
        Assert.NotNull(added);
        Assert.True(File.Exists(ledger.ManifestPath));
        Assert.Equal(1, ledger.PendingCount());
        Assert.True(ledger.ReadManifest().Healthy);
        Assert.True(File.Exists(quarantined));
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("123")]
    [InlineData("\"text\"")]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("{\"version\":1}")]
    [InlineData("{\"records\":{}}")]
    [InlineData("{\"records\":\"x\"}")]
    [InlineData("{\"records\":null}")]
    public void Non_object_or_wrong_structure_is_empty_unhealthy_without_throwing(string content)
    {
        using var temp = new DuplexRemedyTempDirectory();
        var ledger = DuplexRemedyLedger.ForConfigDirectory(temp.Path);
        File.WriteAllText(ledger.ManifestPath, content);

        var read = ledger.ReadManifest(DuplexRemedyTestSupport.FixedNow);
        Assert.False(read.Healthy);
        Assert.Empty(read.Records);
        Assert.Empty(ledger.Pending());
        Assert.Equal(0, ledger.PendingCount());
    }

    [Fact]
    public void Legacy_bare_array_records_are_read_but_not_current_healthy_format()
    {
        using var temp = new DuplexRemedyTempDirectory();
        var ledger = DuplexRemedyLedger.ForConfigDirectory(temp.Path);
        File.WriteAllText(ledger.ManifestPath, """
        [{"id":"legacy-1","state":"pending","created_at":"2026-12-01 00:00:00"}]
        """);
        var read = ledger.ReadManifest(DuplexRemedyTestSupport.FixedNow);
        Assert.False(read.Healthy);
        var record = Assert.Single(read.Records);
        Assert.Equal("legacy-1", record.Id);
        Assert.Equal("2026-12-01 00:00:00", record.CreatedAt);
        Assert.Single(ledger.Pending());
    }

    [Fact]
    public void Malformed_entries_are_dropped_or_coerced_like_python()
    {
        using var temp = new DuplexRemedyTempDirectory();
        var ledger = DuplexRemedyLedger.ForConfigDirectory(temp.Path);
        File.WriteAllText(ledger.ManifestPath, """
        {"version":1,"records":[
          "not a dict",
          {"id": ""},
          {"id": "ok-1", "items": "坏", "file_plans": "坏"},
          {"id": "ok-2", "items": [{"tab_key": "t"}, "junk"], "file_plans": [{"pages": [1, 2]}]}
        ]}
        """);
        var read = ledger.ReadManifest(DuplexRemedyTestSupport.FixedNow);
        Assert.True(read.Healthy);
        Assert.Equal(2, read.Records.Count);
        var ok1 = read.Records.Single(r => r.Id == "ok-1");
        Assert.Empty(ok1.Items);
        Assert.Empty(ok1.FilePlans);
        var ok2 = read.Records.Single(r => r.Id == "ok-2");
        var plan = Assert.Single(ok2.FilePlans);
        Assert.Equal("文件", plan.Label);
        Assert.Equal(new[] { 1, 2 }, plan.Pages);
        Assert.True(plan.Duplex);
        Assert.Null(plan.SecondRotate);
        var item = Assert.Single(ok2.Items);
        Assert.Equal("t", item.TabKey);
        Assert.Equal(-1, item.Idx);
        Assert.Equal(1, item.Copies);
        Assert.Equal("off", item.Duplex);
        Assert.True(item.IsAdminPrint);
    }

    [Fact]
    public void Save_is_atomic_and_failed_write_leaves_no_temp_files()
    {
        using var temp = new DuplexRemedyTempDirectory();
        var ledger = new DuplexRemedyLedger(
            Path.Combine(temp.Path, "duplex_pending.json"),
            () => DuplexRemedyTestSupport.FixedNow);
        var record = DuplexRemedyTestSupport.RecordWithPlan(id: "atom-1");
        Assert.NotNull(ledger.Add(record, DuplexRemedyTestSupport.FixedNow));

        var text = File.ReadAllText(ledger.ManifestPath);
        using (var doc = JsonDocument.Parse(text))
        {
            Assert.Equal(1, doc.RootElement.GetProperty("version").GetInt32());
            Assert.Equal("2026-12-18 10:00:00", doc.RootElement.GetProperty("saved_at").GetString());
            Assert.Equal(1, doc.RootElement.GetProperty("records").GetArrayLength());
        }

        var files = Directory.GetFiles(temp.Path).Select(Path.GetFileName).ToList();
        Assert.Single(files);
        Assert.Equal("duplex_pending.json", files[0]);

        var blocked = Path.Combine(temp.Path, "blocked.json");
        Directory.CreateDirectory(blocked);
        var failingLedger = new DuplexRemedyLedger(blocked, () => DuplexRemedyTestSupport.FixedNow);
        var ok = failingLedger.Save(
            new[] { DuplexRemedyTestSupport.RecordWithPlan(id: "blocked-1") },
            DuplexRemedyTestSupport.FixedNow,
            new Dictionary<string, JsonElement>());
        Assert.False(ok);
        Assert.True(Directory.Exists(blocked));
        Assert.DoesNotContain(
            Directory.GetFiles(temp.Path),
            file => file.EndsWith(".tmp", StringComparison.Ordinal));
    }

    [Fact]
    public void Update_sets_updated_at_preserves_extensions_and_cannot_cross_ids()
    {
        using var temp = new DuplexRemedyTempDirectory();
        var ledger = DuplexRemedyLedger.ForConfigDirectory(temp.Path, () => DuplexRemedyTestSupport.FixedNow);
        var r1 = DuplexRemedyTestSupport.RecordWithPlan(id: "r1");
        using (var doc = JsonDocument.Parse("{\"a\":1}"))
        {
            r1.ExtensionData["custom"] = doc.RootElement.Clone();
        }

        var r2 = DuplexRemedyTestSupport.RecordWithPlan(id: "r2");
        r2.Reason = "第二条";
        Assert.NotNull(ledger.Add(r1, DuplexRemedyTestSupport.FixedNow));
        Assert.NotNull(ledger.Add(r2, DuplexRemedyTestSupport.FixedNow));

        var updated = ledger.Update("r1", rec =>
        {
            rec.Reason = "改一下原因";
            rec.Id = "hijack";
        }, DuplexRemedyTestSupport.FixedNow.AddMinutes(5));
        Assert.NotNull(updated);
        Assert.Equal("r1", updated.Id);
        Assert.Equal("改一下原因", updated.Reason);
        Assert.Equal("2026-12-18 10:00:00", updated.CreatedAt);
        Assert.Equal("2026-12-18 10:05:00", updated.UpdatedAt);
        Assert.Equal(1, updated.ExtensionData["custom"].GetProperty("a").GetInt32());
        Assert.Null(ledger.Get("hijack"));
        Assert.Equal("第二条", ledger.Get("r2")!.Reason);
        Assert.Equal("改一下原因", ledger.Get("r1")!.Reason);
        Assert.Equal("2026-12-18 10:05:00", ledger.Get("r1")!.UpdatedAt);

        var withError = ledger.SetLastError("r1", "补打失败原因", DuplexRemedyTestSupport.FixedNow.AddMinutes(6));
        Assert.NotNull(withError);
        Assert.Equal("补打失败原因", withError.LastError);
        Assert.Equal("2026-12-18 10:06:00", withError.UpdatedAt);
        Assert.Equal(0, withError.Attempts);
        Assert.Null(ledger.Update("missing", rec => rec.Reason = "x"));
        Assert.Null(ledger.SetLastError("missing", "x"));

        var reread = ledger.ReadManifest(DuplexRemedyTestSupport.FixedNow.AddMinutes(7));
        Assert.Equal("补打失败原因", reread.Records.Single(r => r.Id == "r1").LastError);
        Assert.Equal(1, reread.Records.Single(r => r.Id == "r1").ExtensionData["custom"].GetProperty("a").GetInt32());
        Assert.Contains("\"custom\"", File.ReadAllText(ledger.ManifestPath));
    }

    [Fact]
    public void Mark_stalled_increments_attempts_and_keeps_pending()
    {
        using var temp = new DuplexRemedyTempDirectory();
        var ledger = DuplexRemedyLedger.ForConfigDirectory(temp.Path, () => DuplexRemedyTestSupport.FixedNow);
        var record = DuplexRemedyTestSupport.RecordWithPlan(id: "stall-1");
        record.Reason = "初始原因";
        Assert.NotNull(ledger.Add(record, DuplexRemedyTestSupport.FixedNow));

        var st1 = ledger.MarkStalled(
            "stall-1",
            reason: "补打时纸没放回去",
            stage: DuplexRemedyLedger.StagePass2Partial,
            now: DuplexRemedyTestSupport.FixedNow.AddMinutes(1));
        Assert.NotNull(st1);
        Assert.Equal(DuplexRemedyLedger.StatePending, st1.State);
        Assert.Equal(1, st1.Attempts);
        Assert.Equal("补打时纸没放回去", st1.Reason);
        Assert.Equal(DuplexRemedyLedger.StagePass2Partial, st1.Stage);
        Assert.Equal(string.Empty, st1.LastError);
        Assert.Equal("2026-12-18 10:01:00", st1.UpdatedAt);

        var st2 = ledger.MarkStalled(
            "stall-1",
            reason: "",
            stage: "bogus",
            now: DuplexRemedyTestSupport.FixedNow.AddMinutes(2));
        Assert.NotNull(st2);
        Assert.Equal(DuplexRemedyLedger.StatePending, st2.State);
        Assert.Equal(2, st2.Attempts);
        Assert.Equal("补打时纸没放回去", st2.Reason);
        Assert.Equal(DuplexRemedyLedger.StagePass2Partial, st2.Stage);
        Assert.Equal("2026-12-18 10:02:00", st2.UpdatedAt);
        Assert.Equal(1, ledger.PendingCount());

        Assert.Null(ledger.MarkStalled("missing"));
        Assert.NotNull(ledger.Resolve("stall-1", "补完", DuplexRemedyTestSupport.FixedNow.AddMinutes(3)));
        var reopened = ledger.MarkStalled("stall-1", "又出半成品", now: DuplexRemedyTestSupport.FixedNow.AddMinutes(4));
        Assert.NotNull(reopened);
        Assert.Equal(DuplexRemedyLedger.StatePending, reopened.State);
        Assert.Equal(3, reopened.Attempts);
        Assert.Equal(1, ledger.PendingCount());
    }

    [Fact]
    public void Resolve_and_abandon_close_record_and_delete_pdf()
    {
        using var temp = new DuplexRemedyTempDirectory();
        var ledger = DuplexRemedyLedger.ForConfigDirectory(temp.Path, () => DuplexRemedyTestSupport.FixedNow);
        var source = DuplexRemedyTestSupport.WriteFakePdf(temp.Path, "merged.pdf");
        var pdf = ledger.KeepPdf(source, "resolve-1");
        Assert.NotEqual(string.Empty, pdf);
        Assert.Equal(ledger.PdfDirectory, Path.GetDirectoryName(pdf));
        Assert.True(File.Exists(pdf));
        Assert.True(File.Exists(source));
        Assert.NotNull(ledger.Add(DuplexRemedyTestSupport.RecordWithPlan(id: "resolve-1", pdf: pdf), DuplexRemedyTestSupport.FixedNow));

        var resolved = ledger.Resolve("resolve-1", "补打第 2 趟完成", DuplexRemedyTestSupport.FixedNow.AddMinutes(1));
        Assert.NotNull(resolved);
        Assert.Equal(DuplexRemedyLedger.StateResolved, resolved.State);
        Assert.Equal("补打第 2 趟完成", resolved.LastError);
        Assert.Equal("2026-12-18 10:01:00", resolved.UpdatedAt);
        Assert.Empty(ledger.Pending());
        Assert.Equal(0, ledger.PendingCount());
        Assert.False(File.Exists(pdf));
        Assert.True(File.Exists(source));
        Assert.NotNull(ledger.Get("resolve-1"));
        Assert.Single(ledger.LoadAll());
        Assert.Empty(ledger.Load());

        var pdf2 = ledger.KeepPdf(source, "abandon-1");
        Assert.NotNull(ledger.Add(DuplexRemedyTestSupport.RecordWithPlan(id: "abandon-1", pdf: pdf2), DuplexRemedyTestSupport.FixedNow));
        Assert.NotNull(ledger.SetLastError("abandon-1", "之前失败", DuplexRemedyTestSupport.FixedNow.AddMinutes(2)));
        var abandoned = ledger.Abandon("abandon-1", "", DuplexRemedyTestSupport.FixedNow.AddMinutes(3));
        Assert.NotNull(abandoned);
        Assert.Equal(DuplexRemedyLedger.StateAbandoned, abandoned.State);
        Assert.Equal("之前失败", abandoned.LastError);
        Assert.Equal("2026-12-18 10:03:00", abandoned.UpdatedAt);
        Assert.False(File.Exists(pdf2));
        Assert.Equal(2, ledger.LoadAll().Count);
        Assert.Equal(0, ledger.PendingCount());

        var pdf3 = ledger.KeepPdf(source, "abandon-2");
        Assert.NotNull(ledger.Add(DuplexRemedyTestSupport.RecordWithPlan(id: "abandon-2", pdf: pdf3), DuplexRemedyTestSupport.FixedNow));
        var abandonedWithNote = ledger.Abandon("abandon-2", "操作员放弃，纸已丢", DuplexRemedyTestSupport.FixedNow.AddMinutes(4));
        Assert.NotNull(abandonedWithNote);
        Assert.Equal("操作员放弃，纸已丢", abandonedWithNote.LastError);
        Assert.False(File.Exists(pdf3));
        Assert.Null(ledger.Resolve("missing"));
        Assert.Null(ledger.Abandon("missing"));
    }

    [Fact]
    public void Remove_deletes_record_and_optionally_pdf()
    {
        using var temp = new DuplexRemedyTempDirectory();
        var ledger = DuplexRemedyLedger.ForConfigDirectory(temp.Path, () => DuplexRemedyTestSupport.FixedNow);
        var pdf = Path.Combine(temp.Path, "keep-me.pdf");
        File.WriteAllText(pdf, "pdf");
        Assert.NotNull(ledger.Add(DuplexRemedyTestSupport.RecordWithPlan(id: "rm-1", pdf: pdf), DuplexRemedyTestSupport.FixedNow));
        Assert.True(ledger.Remove("rm-1", deletePdf: false));
        Assert.Null(ledger.Get("rm-1"));
        Assert.True(File.Exists(pdf));
        Assert.Equal(0, ledger.PendingCount());

        Assert.NotNull(ledger.Add(DuplexRemedyTestSupport.RecordWithPlan(id: "rm-2", pdf: pdf), DuplexRemedyTestSupport.FixedNow));
        Assert.True(ledger.Remove("rm-2", deletePdf: true));
        Assert.Null(ledger.Get("rm-2"));
        Assert.False(File.Exists(pdf));
        Assert.Equal(0, ledger.PendingCount());
    }

    [Fact]
    public void Prune_keeps_pending_and_removes_done_older_than_30_days_only()
    {
        using var temp = new DuplexRemedyTempDirectory();
        var ledger = DuplexRemedyLedger.ForConfigDirectory(temp.Path, () => DuplexRemedyTestSupport.FixedNow);
        var now = DuplexRemedyTestSupport.FixedNow;
        var pdfs = new Dictionary<string, string>();

        string AddDone(string id, int secondsAgo, string state)
        {
            var created = now.AddSeconds(-secondsAgo);
            var pdf = Path.Combine(temp.Path, id + ".pdf");
            File.WriteAllText(pdf, "pdf");
            pdfs[id] = pdf;
            Assert.NotNull(ledger.Add(DuplexRemedyTestSupport.RecordWithPlan(id: id, pdf: pdf, now: created), created));
            if (state != DuplexRemedyLedger.StatePending)
            {
                // 直接改状态（不删 PDF）以便验证 prune 自己会删掉被清理记录的 PDF。
                Assert.NotNull(ledger.Update(id, r => r.State = state, created));
            }

            return pdf;
        }

        AddDone("done-29", 29 * 86400, DuplexRemedyLedger.StateResolved);
        AddDone("done-30", 30 * 86400, DuplexRemedyLedger.StateResolved);
        AddDone("done-30-1s", 30 * 86400 + 1, DuplexRemedyLedger.StateAbandoned);
        AddDone("done-31", 31 * 86400, DuplexRemedyLedger.StateResolved);
        AddDone("done-45", 45 * 86400, DuplexRemedyLedger.StateResolved);
        AddDone("done-badtime", 60 * 86400, DuplexRemedyLedger.StateResolved);
        Assert.NotNull(ledger.Update("done-badtime", r => r.CreatedAt = "not a date", now));
        AddDone("pending-old", 100 * 86400, DuplexRemedyLedger.StatePending);

        var removed = ledger.Prune(now: now);
        Assert.Equal(3, removed);
        var remaining = ledger.LoadAll(now).Select(r => r.Id).ToHashSet(StringComparer.Ordinal);
        Assert.Contains("done-29", remaining);
        Assert.Contains("done-30", remaining);
        Assert.Contains("done-badtime", remaining);
        Assert.Contains("pending-old", remaining);
        Assert.DoesNotContain("done-30-1s", remaining);
        Assert.DoesNotContain("done-31", remaining);
        Assert.DoesNotContain("done-45", remaining);
        Assert.Equal(1, ledger.PendingCount(now));
        Assert.True(File.Exists(pdfs["done-29"]));
        Assert.True(File.Exists(pdfs["done-30"]));
        Assert.True(File.Exists(pdfs["done-badtime"]));
        Assert.True(File.Exists(pdfs["pending-old"]));
        Assert.False(File.Exists(pdfs["done-30-1s"]));
        Assert.False(File.Exists(pdfs["done-31"]));
        Assert.False(File.Exists(pdfs["done-45"]));
        Assert.Equal(0, ledger.Prune(now: now));
    }

    [Fact]
    public void Prune_clamps_days_to_at_least_one_and_uses_strict_cutoff()
    {
        using var temp = new DuplexRemedyTempDirectory();
        var ledger = DuplexRemedyLedger.ForConfigDirectory(temp.Path, () => DuplexRemedyTestSupport.FixedNow);
        var now = DuplexRemedyTestSupport.FixedNow;
        foreach (var (id, secondsAgo) in new[]
                 {
                     ("h23", 23 * 3600),
                     ("d1", 86400),
                     ("d1s", 86401),
                 })
        {
            var created = now.AddSeconds(-secondsAgo);
            Assert.NotNull(ledger.Add(DuplexRemedyTestSupport.RecordWithPlan(id: id, now: created), created));
            Assert.NotNull(ledger.Resolve(id, "完成", created));
        }

        Assert.Equal(1, ledger.Prune(days: 0, now: now));
        var remaining = ledger.LoadAll(now).Select(r => r.Id).ToHashSet(StringComparer.Ordinal);
        Assert.Contains("h23", remaining);
        Assert.Contains("d1", remaining);
        Assert.DoesNotContain("d1s", remaining);
        Assert.Equal(0, ledger.Prune(days: int.MaxValue, now: now));
        Assert.Equal(2, ledger.LoadAll(now).Count);
    }

    [Fact]
    public void Load_filters_done_and_pending_sorts_newest_first()
    {
        using var temp = new DuplexRemedyTempDirectory();
        var ledger = DuplexRemedyLedger.ForConfigDirectory(temp.Path, () => DuplexRemedyTestSupport.FixedNow);
        var now = DuplexRemedyTestSupport.FixedNow;
        Assert.NotNull(ledger.Add(DuplexRemedyTestSupport.RecordWithPlan(id: "a", now: now.AddHours(-2)), now));
        Assert.NotNull(ledger.Add(DuplexRemedyTestSupport.RecordWithPlan(id: "b", now: now.AddHours(-1)), now));
        Assert.NotNull(ledger.Add(DuplexRemedyTestSupport.RecordWithPlan(id: "c", now: now), now));
        Assert.NotNull(ledger.Resolve("b", "完成", now));

        Assert.Equal(new[] { "c", "a" }, ledger.Pending(now).Select(r => r.Id));
        Assert.Equal(new[] { "a", "c" }, ledger.Load(false, now).Select(r => r.Id));
        Assert.Equal(3, ledger.Load(true, now).Count);
        Assert.Equal(2, ledger.PendingCount(now));
        var pendingIds = ledger.PendingIds(now);
        Assert.Equal(2, pendingIds.Count);
        Assert.Contains("c", pendingIds);
        Assert.Contains("a", pendingIds);
        Assert.DoesNotContain("b", pendingIds);
    }

    [Fact]
    public void Add_generates_collision_free_ids_and_replaces_same_explicit_id()
    {
        using var temp = new DuplexRemedyTempDirectory();
        var ledger = DuplexRemedyLedger.ForConfigDirectory(temp.Path, () => DuplexRemedyTestSupport.FixedNow);
        var now = DuplexRemedyTestSupport.FixedNow;
        var baseId = DuplexRemedyLedger.GenerateId(now: now);
        var pid = (Environment.ProcessId % 10000).ToString("0000");
        Assert.Equal("20261218-100000-" + pid, baseId);
        Assert.Equal(baseId + "-1", DuplexRemedyLedger.GenerateId(new[] { baseId }, now));
        Assert.Equal(baseId + "-2", DuplexRemedyLedger.GenerateId(new[] { baseId, baseId + "-1" }, now));

        var first = ledger.Add(DuplexRemedyTestSupport.RecordWithPlan(), now);
        var second = ledger.Add(DuplexRemedyTestSupport.RecordWithPlan(), now);
        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.NotEqual(first.Id, second.Id);
        Assert.Equal(baseId, first.Id);
        Assert.Equal(baseId + "-1", second.Id);
        Assert.Equal(2, ledger.PendingCount(now));

        var explicitOne = DuplexRemedyTestSupport.RecordWithPlan(id: "dup");
        explicitOne.Reason = "one";
        var explicitTwo = DuplexRemedyTestSupport.RecordWithPlan(id: "dup");
        explicitTwo.Reason = "two";
        Assert.NotNull(ledger.Add(explicitOne, now));
        Assert.NotNull(ledger.Add(explicitTwo, now));
        Assert.Equal(3, ledger.PendingCount(now));
        Assert.Equal("two", ledger.Get("dup")!.Reason);
    }

    [Fact]
    public void Is_remedy_pending_blocks_any_nonblank_mark()
    {
        Assert.True(DuplexRemedyLedger.IsRemedyPending("rid-1"));
        Assert.True(DuplexRemedyLedger.IsRemedyPending("rid-1", new[] { "rid-1" }));
        Assert.True(DuplexRemedyLedger.IsRemedyPending("rid-1", Array.Empty<string>()));
        Assert.True(DuplexRemedyLedger.IsRemedyPending("rid-1", new[] { "other" }));
        Assert.False(DuplexRemedyLedger.IsRemedyPending(null));
        Assert.False(DuplexRemedyLedger.IsRemedyPending(string.Empty));
        Assert.False(DuplexRemedyLedger.IsRemedyPending("   "));
        Assert.False(DuplexRemedyLedger.IsRemedyPending("\t\n"));
        Assert.False(DuplexRemedyLedger.IsRemedyPending(string.Empty, new[] { "rid-1" }));

        using var temp = new DuplexRemedyTempDirectory();
        var ledger = DuplexRemedyLedger.ForConfigDirectory(temp.Path, () => DuplexRemedyTestSupport.FixedNow);
        var added = ledger.Add(DuplexRemedyTestSupport.RecordWithPlan(id: "mark-1"), DuplexRemedyTestSupport.FixedNow);
        Assert.NotNull(added);
        Assert.Contains("mark-1", ledger.PendingIds());
        Assert.True(DuplexRemedyLedger.IsRemedyPending(added.Id, ledger.PendingIds()));
        Assert.NotNull(ledger.Resolve("mark-1", "完成", DuplexRemedyTestSupport.FixedNow));
        Assert.DoesNotContain("mark-1", ledger.PendingIds());
    }
}
