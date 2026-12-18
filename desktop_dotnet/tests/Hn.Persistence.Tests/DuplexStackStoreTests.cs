using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Hn.Persistence.Tests;

public class DuplexStackStoreTests
{
    private static DuplexStack MakeStack(string title = "原始单", string batchId = "batch_store", int seq = 1)
    {
        var stack = new DuplexStack(capacity: 42, warnAfterSec: 600, printerName: "占位打印机");
        stack.NewBatch(batchId, DuplexStackTestSupport.FixedNow);
        stack.AddEntry(
            new[]
            {
                DuplexStackTestSupport.Plan("单面S", new[] { 1, 2, 3 }, duplex: false),
                DuplexStackTestSupport.Plan("双面D", new[] { 4, 5, 6, 7 }, duplex: true),
            },
            title: title,
            pageCount: 7,
            seq: seq,
            now: DuplexStackTestSupport.FixedNow);
        return stack;
    }

    [Fact]
    public void Save_and_load_roundtrip_preserves_counts_taken_and_inflight()
    {
        using var temp = new DuplexStackTempDirectory();
        var stack = MakeStack("原始单");
        stack.MarkPass1Done(1);
        Assert.True(stack.ToggleTaken(1, 0, true).Ok);
        stack.Taint("测试标记");
        var inflight = stack.MarkPass2Inflight(DuplexStackTestSupport.FixedNow);

        var batchDir = temp.Combine("duplex_stack", "batch_store");
        Assert.True(DuplexStackStore.SaveManifest(batchDir, stack));
        var manifest = DuplexStackStore.ManifestPath(batchDir);
        Assert.True(File.Exists(manifest));
        Assert.False(File.Exists(manifest + ".tmp"));

        var back = DuplexStackStore.LoadManifest(batchDir);
        Assert.NotNull(back);
        var reloaded = back!;
        Assert.Equal(stack.ToJson(indented: false), reloaded.ToJson(indented: false));
        Assert.Equal(42, reloaded.Capacity);
        Assert.Equal(600, reloaded.WarnAfterSec);
        Assert.Equal("占位打印机", reloaded.PrinterName);
        Assert.True(reloaded.Rotate);
        Assert.Equal("odd", reloaded.First);
        Assert.True(reloaded.ReverseSecond);
        Assert.True(reloaded.Tainted);
        Assert.Equal("测试标记", reloaded.TaintReason);
        var entry = Assert.Single(reloaded.Entries);
        Assert.Equal(new[] { 0 }, entry.TakenPlans.ToArray());
        Assert.Equal(2, entry.SheetCount);
        Assert.Equal(5, entry.OriginalSheetCount);
        Assert.Equal(2, entry.PresentSheetValue());
        Assert.Equal(5, entry.OriginalSheetValue());
        Assert.Equal(2, reloaded.PresentSheetCount);
        Assert.Equal(5, reloaded.OriginalSheetsCount);
        Assert.Equal(3, reloaded.TakenSheetCount);
        Assert.Equal(40, reloaded.Remaining);
        Assert.Equal(
            stack.BuildPlan().PassPages(2).ToArray(),
            reloaded.BuildPlan().PassPages(2).ToArray());
        Assert.True(reloaded.Pass2InflightActive());
        Assert.Equal(inflight.Stage, reloaded.Pass2Inflight!.Stage);
        Assert.Equal("batch_store", reloaded.Pass2Inflight.BatchId);
        Assert.Equal("2026-12-18 10:00:00", reloaded.Pass2Inflight.At);
        Assert.Equal(inflight.Ts, reloaded.Pass2Inflight.Ts, 3);
        Assert.False(reloaded.SecondPassCompleted);
    }

    [Fact]
    public void Save_and_load_support_explicit_manifest_path_and_utf8_without_bom()
    {
        using var temp = new DuplexStackTempDirectory();
        var stack = MakeStack("原始单");
        var manifestPath = temp.Combine("custom", "nested", "my_stack.json");
        Assert.True(DuplexStackStore.SaveManifestFile(manifestPath, stack));
        Assert.True(File.Exists(manifestPath));
        Assert.False(File.Exists(manifestPath + ".tmp"));

        var bytes = File.ReadAllBytes(manifestPath);
        Assert.Equal((byte)'{', bytes[0]);
        Assert.False(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF);
        var text = File.ReadAllText(manifestPath, Encoding.UTF8);
        Assert.Contains("原始单", text);
        Assert.Contains("\"file_plans\"", text);

        var loaded = DuplexStackStore.LoadManifestFile(manifestPath);
        Assert.NotNull(loaded);
        Assert.Equal("原始单", loaded!.Entries[0].Title);
        Assert.Null(DuplexStackStore.LoadManifestFile(temp.Combine("missing.json")));
        Assert.True(DuplexStackStore.LoadManifestFileOrEmpty(temp.Combine("missing.json")).IsEmpty);
        Assert.Null(DuplexStackStore.LoadManifest(string.Empty));
        Assert.Null(DuplexStackStore.LoadManifestFile("   "));
        Assert.Equal(Path.Combine("根", "batch_unknown"), DuplexStackStore.BatchDirectory("根"));
        Assert.Equal(Path.Combine("根", "b"), DuplexStackStore.BatchDirectory("根", "b"));
        var batch = DuplexStackStore.BatchDirectory("根", "b");
        Assert.Equal(Path.Combine(batch, "stack.json"), DuplexStackStore.ManifestPath(batch));
        Assert.Equal(Path.Combine(batch, ".keep"), DuplexStackStore.KeepMarkerPath(batch));
    }

    [Fact]
    public void Load_manifest_tolerates_missing_corrupt_and_empty_manifests()
    {
        using var temp = new DuplexStackTempDirectory();
        Assert.Null(DuplexStackStore.LoadManifest(temp.Combine("missing_batch")));
        var emptyDir = temp.Combine("empty_batch");
        Directory.CreateDirectory(emptyDir);
        Assert.Null(DuplexStackStore.LoadManifest(emptyDir));

        var corrupt = temp.Combine("corrupt_batch");
        Directory.CreateDirectory(corrupt);
        File.WriteAllText(DuplexStackStore.ManifestPath(corrupt), "{不是 JSON");
        Assert.Null(DuplexStackStore.LoadManifest(corrupt));
        Assert.True(DuplexStackStore.LoadManifestOrEmpty(corrupt).IsEmpty);

        var rootArray = temp.Combine("root_array");
        Directory.CreateDirectory(rootArray);
        File.WriteAllText(DuplexStackStore.ManifestPath(rootArray), "[]");
        Assert.Null(DuplexStackStore.LoadManifest(rootArray));

        var emptyEntries = temp.Combine("empty_entries");
        Directory.CreateDirectory(emptyEntries);
        File.WriteAllText(DuplexStackStore.ManifestPath(emptyEntries), "{\"entries\":[]}");
        Assert.Null(DuplexStackStore.LoadManifest(emptyEntries));

        var scalar = temp.Combine("scalar");
        Directory.CreateDirectory(scalar);
        File.WriteAllText(DuplexStackStore.ManifestPath(scalar), "\"text\"");
        Assert.Null(DuplexStackStore.LoadManifest(scalar));

        var empty = DuplexStackStore.LoadManifestFileOrEmpty(temp.Combine("missing.json"));
        Assert.True(empty.IsEmpty);
        Assert.Equal(DuplexStack.DefaultCapacity, empty.Capacity);
        Assert.Equal(DuplexStack.DefaultWarnAfterSec, empty.WarnAfterSec);
        Assert.Null(DuplexStackStore.LoadLatest(temp.Combine("no_such_store")));
        Assert.True(DuplexStackStore.LoadLatestOrEmpty(temp.Combine("no_such_store")).IsEmpty);
    }

    [Fact]
    public void Load_manifest_taints_inconsistent_counts_and_broken_plan_lists_with_exact_text()
    {
        using var temp = new DuplexStackTempDirectory();

        var wrongCount = MakeStack("张数单", "batch_counts");
        var countDict = wrongCount.ToDict();
        countDict["entries"]!.AsArray()[0]!.AsObject()["sheet_count"] = 99;
        var countDir = temp.Combine("bad_count");
        Directory.CreateDirectory(countDir);
        File.WriteAllText(DuplexStackStore.ManifestPath(countDir), countDict.ToJsonString());
        var countLoaded = DuplexStackStore.LoadManifest(countDir);
        Assert.NotNull(countLoaded);
        Assert.True(countLoaded!.Tainted);
        Assert.Equal("第 1 单的纸张数与页序不一致（清单 99 / 实算 5）", countLoaded.TaintReason);
        Assert.Equal(5, countLoaded.BuildPlan().SheetCount);

        var badPlanDict = MakeStack("计划单", "batch_plans").ToDict();
        badPlanDict["entries"]!.AsArray()[0]!.AsObject()["file_plans"]!.AsArray()
            .Add(JsonNode.Parse("{\"label\":\"坏\",\"pages\":[\"坏\"]}"));
        var badPlanDir = temp.Combine("bad_plan");
        Directory.CreateDirectory(badPlanDir);
        File.WriteAllText(DuplexStackStore.ManifestPath(badPlanDir), badPlanDict.ToJsonString());
        var planLoaded = DuplexStackStore.LoadManifest(badPlanDir);
        Assert.NotNull(planLoaded);
        Assert.True(planLoaded!.Tainted);
        Assert.Equal("第 1 单的文件计划有损坏（2/3）", planLoaded.TaintReason);

        var nonListDict = MakeStack("非列表单", "batch_nonlist").ToDict();
        nonListDict["entries"]!.AsArray()[0]!.AsObject()["file_plans"] = "abcd";
        var nonListDir = temp.Combine("non_list");
        Directory.CreateDirectory(nonListDir);
        File.WriteAllText(DuplexStackStore.ManifestPath(nonListDir), nonListDict.ToJsonString());
        var nonListLoaded = DuplexStackStore.LoadManifest(nonListDir);
        Assert.NotNull(nonListLoaded);
        Assert.True(nonListLoaded!.Tainted);
        Assert.Equal("第 1 单的文件计划有损坏（0/4）", nonListLoaded.TaintReason);
        Assert.Empty(nonListLoaded.Entries[0].FilePlans);
    }

    [Fact]
    public void All_taken_manifest_is_still_loaded_and_distinguishable()
    {
        using var temp = new DuplexStackTempDirectory();
        var stack = new DuplexStack(capacity: 30);
        stack.NewBatch("batch_all_taken", DuplexStackTestSupport.FixedNow);
        stack.AddEntry(
            new[] { DuplexStackTestSupport.Plan("单面S", new[] { 1, 2, 3 }, duplex: false) },
            title: "全取走",
            pageCount: 3,
            seq: 1);
        stack.MarkPass1Done(1);
        Assert.True(stack.ToggleTaken(1, 0, true).Ok);

        var root = temp.Combine("store");
        var batchDir = DuplexStackStore.BatchDirectory(root, "batch_all_taken");
        Assert.True(DuplexStackStore.SaveManifest(batchDir, stack));
        var found = DuplexStackStore.LoadLatest(root);
        Assert.NotNull(found);
        var batch = found!;
        Assert.Equal(batchDir, batch.BatchDirectory);
        Assert.Equal(DuplexStackStore.ManifestPath(batchDir), batch.ManifestPath);
        var loaded = batch.Stack;
        Assert.False(loaded.Tainted);
        Assert.Equal(0, loaded.PresentSheetCount);
        Assert.Equal(0, loaded.TotalSheets);
        Assert.Equal(3, loaded.OriginalSheetsCount);
        Assert.Equal(3, loaded.TakenSheetCount);
        Assert.Empty(loaded.ActiveEntries());
        Assert.Empty(loaded.BuildPlan().SecondPass);
        Assert.Equal(0, loaded.BuildPlan().SheetCount);
        Assert.True(loaded.Reconcile().SecondPassIsEmpty);
        Assert.Equal(new[] { 0 }, loaded.Entries[0].TakenPlans.ToArray());
    }

    [Fact]
    public void Load_latest_selects_newest_mtime_parseable_batch_and_skips_corrupt()
    {
        using var temp = new DuplexStackTempDirectory();
        var root = temp.Combine("store");
        Assert.True(DuplexStackStore.SaveManifest(
            DuplexStackStore.BatchDirectory(root, "batch_old"), MakeStack("旧批次", "batch_old")));
        Assert.True(DuplexStackStore.SaveManifest(
            DuplexStackStore.BatchDirectory(root, "batch_new"), MakeStack("新批次", "batch_new")));
        var corruptDir = DuplexStackStore.BatchDirectory(root, "batch_corrupt");
        Directory.CreateDirectory(corruptDir);
        File.WriteAllText(DuplexStackStore.ManifestPath(corruptDir), "{broken");

        void SetMtime(string batch, DateTime utc) => File.SetLastWriteTimeUtc(
            DuplexStackStore.ManifestPath(DuplexStackStore.BatchDirectory(root, batch)),
            utc);

        SetMtime("batch_old", new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        SetMtime("batch_new", new DateTime(2026, 1, 3, 0, 0, 0, DateTimeKind.Utc));
        SetMtime("batch_corrupt", new DateTime(2026, 1, 5, 0, 0, 0, DateTimeKind.Utc));

        var latest = DuplexStackStore.LoadLatest(root);
        Assert.NotNull(latest);
        Assert.Equal(Path.Combine(root, "batch_new"), latest!.BatchDirectory);
        Assert.Equal("新批次", latest.Stack.Entries[0].Title);

        SetMtime("batch_new", new DateTime(2025, 12, 31, 0, 0, 0, DateTimeKind.Utc));
        var older = DuplexStackStore.FindPendingBatch(root);
        Assert.NotNull(older);
        Assert.Equal(Path.Combine(root, "batch_old"), older!.BatchDirectory);
        Assert.Equal("旧批次", older.Stack.Entries[0].Title);

        using var onlyCorrupt = new DuplexStackTempDirectory();
        var corruptOnly = DuplexStackStore.BatchDirectory(onlyCorrupt.Path, "batch_bad");
        Directory.CreateDirectory(corruptOnly);
        File.WriteAllText(DuplexStackStore.ManifestPath(corruptOnly), "{broken");
        Assert.Null(DuplexStackStore.LoadLatest(onlyCorrupt.Path));
        Assert.True(DuplexStackStore.LoadLatestOrEmpty(onlyCorrupt.Path).IsEmpty);
    }

    [Fact]
    public void Save_manifest_is_atomic_and_failed_replace_keeps_existing_manifest()
    {
        using var temp = new DuplexStackTempDirectory();
        var stack = MakeStack("原始单");
        var batchDir = temp.Combine("atomic_batch");
        var manifest = DuplexStackStore.ManifestPath(batchDir);
        Assert.True(DuplexStackStore.SaveManifest(batchDir, stack));
        var originalText = File.ReadAllText(manifest);
        Assert.False(File.Exists(manifest + ".tmp"));

        var tmpAsDir = manifest + ".tmp";
        Directory.CreateDirectory(tmpAsDir);
        var changed = stack.Clone();
        changed.Entries[0].Title = "改过的清单";
        Assert.False(DuplexStackStore.SaveManifest(batchDir, changed));
        Assert.Equal(originalText, File.ReadAllText(manifest));
        var afterFailure = DuplexStackStore.LoadManifest(batchDir);
        Assert.NotNull(afterFailure);
        Assert.Equal("原始单", afterFailure!.Entries[0].Title);
        Directory.Delete(tmpAsDir);
        Assert.True(DuplexStackStore.SaveManifest(batchDir, changed));
        var afterSuccess = DuplexStackStore.LoadManifest(batchDir);
        Assert.NotNull(afterSuccess);
        Assert.Equal("改过的清单", afterSuccess!.Entries[0].Title);
        Assert.False(File.Exists(manifest + ".tmp"));

        var blocked = temp.Combine("blocked");
        File.WriteAllText(blocked, "x");
        Assert.False(DuplexStackStore.SaveManifest(Path.Combine(blocked, "batch"), stack));
        Assert.False(DuplexStackStore.SaveManifestFile(string.Empty, stack));
        Assert.False(DuplexStackStore.SaveManifest(batchDir, null!));
    }

    [Fact]
    public void Unknown_fields_survive_load_save_load_cycle()
    {
        using var temp = new DuplexStackTempDirectory();
        const string rawJson =
            """
            {
              "version": 2,
              "batch_id": "batch_unknown_store",
              "created_at": "2026-12-18 09:00:00",
              "printer": "占位打印机",
              "capacity": 33,
              "warn_after_sec": 600,
              "rotate": true,
              "first": "odd",
              "reverse_second": true,
              "tainted": false,
              "taint_reason": "",
              "future_top": {"num": 42},
              "entries": [{
                "seq": 1,
                "title": "未知字段单",
                "page_count": 3,
                "sheet_count": 2,
                "original_sheet_count": 2,
                "state": "pass1_done",
                "rotate": true,
                "file_plans": [{
                  "label": "双面A",
                  "pages": [1, 2, 3],
                  "duplex": true,
                  "second_rotate": true,
                  "future_plan": {"x": "值"}
                }],
                "tasks": [{"task_id": 101, "future_task": "保留"}],
                "job_keys": [[101, "占位文件.pdf"]],
                "future_entry": "保留"
              }]
            }
            """;
        var dir = temp.Combine("unknown_batch");
        Directory.CreateDirectory(dir);
        File.WriteAllText(DuplexStackStore.ManifestPath(dir), rawJson);
        var loaded = DuplexStackStore.LoadManifest(dir);
        Assert.NotNull(loaded);
        Assert.False(loaded!.Tainted);
        Assert.True(loaded.ExtensionData.ContainsKey("future_top"));
        var entry = Assert.Single(loaded.Entries);
        Assert.True(entry.ExtensionData.ContainsKey("future_entry"));
        var plan = Assert.Single(entry.FilePlans);
        Assert.Equal<bool?>(true, plan.SecondRotate);
        Assert.True(plan.ExtensionData.ContainsKey("future_plan"));

        Assert.True(DuplexStackStore.SaveManifest(dir, loaded));
        var savedRoot = DuplexStackTestSupport.ParseJson(File.ReadAllText(DuplexStackStore.ManifestPath(dir)));
        Assert.Equal(2, savedRoot.GetProperty("version").GetInt32());
        Assert.Equal(42, savedRoot.GetProperty("future_top").GetProperty("num").GetInt32());
        var savedEntry = savedRoot.GetProperty("entries")[0];
        Assert.Equal("保留", savedEntry.GetProperty("future_entry").GetString());
        Assert.Equal("保留", savedEntry.GetProperty("tasks")[0].GetProperty("future_task").GetString());
        Assert.Equal(101, savedEntry.GetProperty("job_keys")[0][0].GetInt32());
        var savedPlan = savedEntry.GetProperty("file_plans")[0];
        Assert.True(savedPlan.GetProperty("second_rotate").GetBoolean());
        Assert.Equal("值", savedPlan.GetProperty("future_plan").GetProperty("x").GetString());

        var again = DuplexStackStore.LoadManifest(dir);
        Assert.NotNull(again);
        Assert.Equal(
            loaded.ToJson(indented: false),
            again!.ToJson(indented: false));
    }

    [Fact]
    public void Discard_keep_only_and_marker_semantics_match_python()
    {
        using var temp = new DuplexStackTempDirectory();
        var root = temp.Combine("store");
        Directory.CreateDirectory(root);
        foreach (var name in new[] { "batch_a", "batch_b", "batch_c", "batch_kept" })
        {
            Assert.True(DuplexStackStore.SaveManifest(
                DuplexStackStore.BatchDirectory(root, name),
                new DuplexStack()));
        }

        var keepDir = DuplexStackStore.BatchDirectory(root, "batch_b");
        var keptDir = DuplexStackStore.BatchDirectory(root, "batch_kept");
        Assert.True(DuplexStackStore.MarkKeep(keptDir, true));
        Assert.True(DuplexStackStore.IsKept(keptDir));
        Assert.Equal(
            "manual keep — 人工核对中，勿自动清理\n",
            File.ReadAllText(DuplexStackStore.KeepMarkerPath(keptDir)));
        Assert.False(DuplexStackStore.MarkKeep(temp.Combine("no_such_dir"), true));
        Assert.False(DuplexStackStore.MarkKeep(string.Empty, true));

        Assert.Equal(2, DuplexStackStore.KeepOnlyBatch(root, keepDir));
        Assert.True(Directory.Exists(keepDir));
        Assert.True(Directory.Exists(keptDir));
        Assert.False(Directory.Exists(DuplexStackStore.BatchDirectory(root, "batch_a")));
        Assert.False(Directory.Exists(DuplexStackStore.BatchDirectory(root, "batch_c")));

        Assert.True(DuplexStackStore.MarkKeep(keptDir, false));
        Assert.False(DuplexStackStore.IsKept(keptDir));
        Assert.Equal(1, DuplexStackStore.KeepOnlyBatch(root, keepDir));
        Assert.False(Directory.Exists(keptDir));

        Assert.True(DuplexStackStore.DiscardBatch(keepDir));
        Assert.False(Directory.Exists(keepDir));
        Assert.True(DuplexStackStore.DiscardBatch(keepDir));
        Assert.Equal(0, DuplexStackStore.KeepOnlyBatch(temp.Combine("missing_root"), keepDir));
        Assert.Equal(0, DuplexStackStore.KeepOnlyBatch(root, null));
    }
}
