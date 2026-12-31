using System.Text.Json;
using Hn.Core.Duplex;

namespace Hn.Persistence.Tests;

public class M2DuplexColorPropagationTests
{
    [Fact]
    public void Remedy_FilePlansToModels_and_BuildPlan_preserve_color_with_record_fallback()
    {
        var corePlans = new[]
        {
            new FilePlan("a.pdf", new[] { 1, 2, 3 }, true, null, "color"),
            new FilePlan("b.pdf", new[] { 4, 5 }, false, null, "bw"),
            new FilePlan("c.pdf", new[] { 6 }, true, null, ""),
        };
        var models = DuplexRemedyLedger.FilePlansToModels(corePlans);

        Assert.Equal("color", models[0].ExtensionData["color_mode"].GetString());
        Assert.Equal("bw", models[1].ExtensionData["color_mode"].GetString());
        Assert.False(models[2].ExtensionData.ContainsKey("color_mode"));

        var record = DuplexRemedyLedger.MakeRecord(
            stage: DuplexRemedyLedger.StagePass1Done,
            reason: "测试",
            printer: "Fake Print",
            filePlans: models,
            now: DuplexRemedyTestSupport.FixedNow);
        // c.pdf 没有逐文件颜色，回落记录级 color_mode；大小写/空白归一。
        record.ExtensionData["color_mode"] = JsonSerializer.SerializeToElement(" GRAYSCALE ");

        var result = DuplexRemedyLedger.BuildPlan(record);
        Assert.True(result.Success, result.Error);
        Assert.NotNull(result.Plan);
        Assert.Equal(
            new[] { "color", "color", "bw", "bw", "grayscale" },
            result.Plan!.Sheets.Select(s => s.ColorMode).ToArray());
        Assert.Equal(
            new[] { "color", "color", "bw", "bw", "grayscale" },
            result.Plan.PassColorModes(1).ToArray());
        Assert.Equal(
            new[] { "grayscale", "bw", "bw", "color", "color" },
            result.Plan.PassColorModes(2).ToArray());
    }

    [Fact]
    public void Remedy_BuildPlan_prefers_plan_color_then_record_color_and_handles_missing()
    {
        var record = DuplexRemedyLedger.MakeRecord(
            stage: DuplexRemedyLedger.StagePass1Done,
            reason: "测试",
            printer: "Fake Print",
            filePlans: new[]
            {
                new DuplexRemedyFilePlan
                {
                    Label = "a.pdf",
                    Pages = new List<int> { 1, 2 },
                    Duplex = true,
                    ExtensionData = { ["color_mode"] = JsonSerializer.SerializeToElement("color") },
                },
                new DuplexRemedyFilePlan
                {
                    Label = "b.pdf",
                    Pages = new List<int> { 3, 4 },
                    Duplex = false,
                    ExtensionData = { ["color_mode"] = JsonSerializer.SerializeToElement("  ") },
                },
            },
            now: DuplexRemedyTestSupport.FixedNow);
        record.ExtensionData["color_mode"] = JsonSerializer.SerializeToElement("BW");

        var result = DuplexRemedyLedger.BuildPlan(record);
        Assert.True(result.Success);
        Assert.Equal(new[] { "color", "bw", "bw" }, result.Plan!.Sheets.Select(s => s.ColorMode).ToArray());
        Assert.Equal(new[] { "color", "bw", "bw" }, result.Plan.PassColorModes(1).ToArray());

        // 旧记录：逐文件与记录都没有 color_mode ⇒ 沿用 FilePlan 默认空串
        var legacyRecord = DuplexRemedyLedger.MakeRecord(
            stage: DuplexRemedyLedger.StagePass1Done,
            reason: "旧记录",
            printer: "Fake Print",
            filePlans: new[] { DuplexRemedyTestSupport.Plan("legacy.pdf", new[] { 1, 2 }) },
            now: DuplexRemedyTestSupport.FixedNow);
        var legacy = DuplexRemedyLedger.BuildPlan(legacyRecord);
        Assert.True(legacy.Success);
        Assert.All(legacy.Plan!.PassColorModes(1), color => Assert.Equal(string.Empty, color));
        Assert.All(legacy.Plan.PassColorModes(2), color => Assert.Equal(string.Empty, color));
    }

    [Fact]
    public void Remedy_color_survives_manifest_save_and_load()
    {
        using var temp = new DuplexRemedyTempDirectory();
        var manifest = Path.Combine(temp.Path, DuplexRemedyLedger.ManifestName);
        var ledger = new DuplexRemedyLedger(manifest, () => DuplexRemedyTestSupport.FixedNow);
        var models = DuplexRemedyLedger.FilePlansToModels(new[]
        {
            new FilePlan("a.pdf", new[] { 1, 2 }, true, null, "color"),
            new FilePlan("b.pdf", new[] { 3, 4 }, false, null, "bw"),
        });
        var record = DuplexRemedyLedger.MakeRecord(
            stage: DuplexRemedyLedger.StagePass1Done,
            reason: "测试",
            printer: "Fake Print",
            filePlans: models,
            now: DuplexRemedyTestSupport.FixedNow);
        record.ExtensionData["color_mode"] = JsonSerializer.SerializeToElement("grayscale");

        var added = ledger.Add(record);
        Assert.NotNull(added);
        var loaded = Assert.Single(ledger.LoadAll());
        Assert.Equal("color", loaded.FilePlans[0].ExtensionData["color_mode"].GetString());
        Assert.Equal("bw", loaded.FilePlans[1].ExtensionData["color_mode"].GetString());
        Assert.Equal("grayscale", loaded.ExtensionData["color_mode"].GetString());
        var rebuilt = DuplexRemedyLedger.BuildPlan(loaded);
        Assert.True(rebuilt.Success);
        Assert.Equal(new[] { "color", "bw", "bw" }, rebuilt.Plan!.Sheets.Select(s => s.ColorMode).ToArray());
    }

    [Fact]
    public void Stack_FilePlan_conversions_and_build_plan_propagate_color()
    {
        var pColor = DuplexStackFilePlan.FromFilePlan(
            new FilePlan("a.pdf", new[] { 1, 2, 3 }, true, null, "color"));
        var pBw = DuplexStackFilePlan.FromFilePlan(
            new FilePlan("b.pdf", new[] { 4, 5 }, false, null, "bw"));
        var pNone = DuplexStackFilePlan.FromFilePlan(
            new FilePlan("c.pdf", new[] { 6 }, true, null, ""));

        Assert.Equal("color", pColor.ExtensionData["color_mode"].GetString());
        Assert.Equal("bw", pBw.ExtensionData["color_mode"].GetString());
        Assert.False(pNone.ExtensionData.ContainsKey("color_mode"));

        var stack = new DuplexStack();
        var entry = stack.AddEntry(
            new[] { pColor, pBw },
            title: "color stack",
            pageCount: 5,
            now: DuplexStackTestSupport.FixedNow);

        var globals = stack.FilePlans();
        Assert.Equal(new[] { "color", "bw" }, globals.Select(p => p.ColorMode).ToArray());
        var plan = stack.BuildPlan();
        Assert.Equal(new[] { "color", "color", "bw", "bw" }, plan.Sheets.Select(s => s.ColorMode).ToArray());
        Assert.Equal(new[] { "color", "color", "bw", "bw" }, plan.PassColorModes(1).ToArray());
        Assert.Equal(new[] { "bw", "bw", "color", "color" }, plan.PassColorModes(2).ToArray());

        // SecondPlan 经 ToCorePlan 读取同一份 ExtensionData
        var secondPlan = entry.SecondPlan();
        Assert.Equal(new[] { "color", "color", "bw", "bw" }, secondPlan.PassColorModes(1).ToArray());
        Assert.Equal(new[] { "bw", "bw", "color", "color" }, secondPlan.PassColorModes(2).ToArray());

        // 持久化往返（清单 JSON 保留 color_mode 并驱动 BuildPlan）
        var loaded = DuplexStack.FromJson(stack.ToJson());
        Assert.NotNull(loaded);
        var loadedPlan = loaded!.BuildPlan();
        Assert.Equal(new[] { "color", "color", "bw", "bw" }, loadedPlan.Sheets.Select(s => s.ColorMode).ToArray());
        Assert.Equal(new[] { "color", "color", "bw", "bw" }, loadedPlan.PassColorModes(1).ToArray());
        Assert.Equal(new[] { "bw", "bw", "color", "color" }, loadedPlan.PassColorModes(2).ToArray());
        var loadedSecond = loaded.Entries[0].SecondPlan();
        Assert.Equal(new[] { "color", "color", "bw", "bw" }, loadedSecond.PassColorModes(1).ToArray());
    }

    [Fact]
    public void Stack_missing_or_invalid_color_mode_falls_back_to_empty_and_legacy_stays_supported()
    {
        var stack = new DuplexStack();
        stack.AddEntry(
            new[]
            {
                DuplexStackTestSupport.Plan("old.pdf", new[] { 1, 2 }),
            },
            title: "legacy",
            pageCount: 2,
            now: DuplexStackTestSupport.FixedNow);
        var plan = stack.BuildPlan();
        Assert.All(plan.PassColorModes(1), color => Assert.Equal(string.Empty, color));
        Assert.All(plan.PassColorModes(2), color => Assert.Equal(string.Empty, color));
        Assert.All(stack.FilePlans(), p => Assert.Equal(string.Empty, p.ColorMode));

        var rawStack = new DuplexStack();
        var rawPlan = DuplexStackTestSupport.Plan("raw.pdf", new[] { 1, 2 });
        rawPlan.ExtensionData["color_mode"] = JsonSerializer.SerializeToElement(" COLOR ");
        rawStack.AddEntry(new[] { rawPlan }, pageCount: 2, now: DuplexStackTestSupport.FixedNow);
        Assert.Equal("color", rawStack.FilePlans()[0].ColorMode);
        Assert.Equal(new[] { "color" }, rawStack.BuildPlan().PassColorModes(1).ToArray());

        // 从旧 JSON 读入：color_mode 落在 ExtensionData，非字符串忽略
        var legacy = DuplexStack.FromJson("""
        {
          "version": 2,
          "entries": [
            {
              "seq": 1,
              "page_count": 2,
              "sheet_count": 1,
              "state": "pass1_done",
              "file_plans": [
                {"label": "a.pdf", "pages": [1, 2], "duplex": true, "color_mode": "bw"},
                {"label": "b.pdf", "pages": [3, 4], "duplex": false, "color_mode": 123}
              ]
            }
          ]
        }
        """);
        Assert.NotNull(legacy);
        var legacyPlan = legacy!.BuildPlan();
        Assert.Equal(new[] { "bw", "", "" }, legacyPlan.Sheets.Select(s => s.ColorMode).ToArray());
    }
}
