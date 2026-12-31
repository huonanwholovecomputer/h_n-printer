using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Hn.Persistence.Tests;

public class PrintConfigSettingsTests
{
    private static JsonNode? N(string? json) => json is null ? null : JsonNode.Parse(json);

    [Theory]
    [InlineData("\"A4\"", "A4")]
    [InlineData("\"a4\"", "A4")]
    [InlineData("\" a 4 \"", "A4")]
    [InlineData("\"letter\"", "Letter")]
    [InlineData("\"B5\"", "B5")]
    [InlineData("\"A3\"", "A3")]
    [InlineData("\"bad\"", "A4")]
    [InlineData("\"\"", "A4")]
    [InlineData("123", "A4")]
    [InlineData(null, "A4")]
    public void NormalizePaperSize_matches_python_whitelist(string? raw, string want)
    {
        Assert.Equal(want, PrintConfigNormalizer.NormalizePaperSize(N(raw)));
    }

    [Theory]
    [InlineData("\"fit\"", "100", "fit", 100)]
    [InlineData("\"percent\"", "\"150\"", "percent", 150)]
    [InlineData("\"percent\"", "150.6", "percent", 151)]
    [InlineData("\"percent\"", "150.5", "percent", 150)]
    [InlineData("\"percent\"", "5", "percent", 10)]
    [InlineData("\"percent\"", "999", "percent", 400)]
    [InlineData("\"ZOOM\"", "120", "fit", 120)]
    [InlineData("null", "null", "fit", 100)]
    [InlineData("\"percent\"", "\"abc\"", "percent", 100)]
    [InlineData("\"percent\"", "\"150%\"", "percent", 100)]
    [InlineData("\"ACTUAL\"", "null", "actual", 100)]
    public void NormalizeScale_matches_python(string? mode, string? percent, string wantMode, int wantPercent)
    {
        var (gotMode, gotPercent) = PrintConfigNormalizer.NormalizeScale(N(mode), N(percent));
        Assert.Equal(wantMode, gotMode);
        Assert.Equal(wantPercent, gotPercent);
    }

    [Theory]
    [InlineData(null, false, 0.4)]
    [InlineData("0.4", false, 0.4)]
    [InlineData("0.5", false, 0.5)]
    [InlineData("40", false, 0.4)]
    [InlineData("0", false, 0.4)]
    [InlineData("1", false, 1.0)]
    [InlineData("1.5", false, 0.015)]
    [InlineData("\"bad\"", false, 0.4)]
    [InlineData("-1", false, 0.4)]
    [InlineData("\"0.35\"", false, 0.35)]
    [InlineData(null, true, 0.6)]
    [InlineData("70", true, 0.7)]
    [InlineData("0", true, 0.6)]
    [InlineData("1.2", true, 0.012)]
    public void NormalizeBlankSplitThreshold_matches_python(string? raw, bool autoDuplex, double want)
    {
        Assert.Equal(want, PrintConfigNormalizer.NormalizeBlankSplitThreshold(N(raw), autoDuplex), precision: 9);
    }

    [Fact]
    public void NormalizeBigJobGuard_matches_python_clamps_and_defaults()
    {
        Assert.Equal((40, 60, 400, true), PrintConfigNormalizer.NormalizeBigJobGuard(null, null, null, null));
        Assert.Equal((0, 0, 0, false), PrintConfigNormalizer.NormalizeBigJobGuard(N("-1"), N("-5"), N("-5"), N("false")));
        Assert.Equal((400, 100000, 5000, true), PrintConfigNormalizer.NormalizeBigJobGuard(N("999"), N("999999"), N("9999"), N("1")));
        Assert.Equal((1, 1, 1, true), PrintConfigNormalizer.NormalizeBigJobGuard(N("true"), N("true"), N("true"), N("\"false\"")));
        Assert.Equal((40, 150, 12, false), PrintConfigNormalizer.NormalizeBigJobGuard(N("\"bad\""), N("\"150\""), N("12.9"), N("0")));
        Assert.False(PrintConfigNormalizer.NormalizeBigJobGuard(null, null, null, N("0")).HealthGate);
        Assert.True(PrintConfigNormalizer.NormalizeBigJobGuard(null, null, null, N("2")).HealthGate);
    }

    [Theory]
    [InlineData(null, 30)]
    [InlineData("30", 30)]
    [InlineData("0", 0)]
    [InlineData("-1", 30)]
    [InlineData("999", 999)]
    [InlineData("1000", 999)]
    [InlineData("12.9", 12)]
    [InlineData("true", 1)]
    [InlineData("\"60\"", 60)]
    [InlineData("\"bad\"", 30)]
    public void NormalizeBlankSplitMinBlanks_matches_python(string? raw, int want)
    {
        Assert.Equal(want, PrintConfigNormalizer.NormalizeBlankSplitMinBlanks(N(raw)));
    }

    [Fact]
    public void BlankSplitMinBlanks_defaults_to_30_and_writes_only_when_dirty()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hn-settings-minblanks-" + Guid.NewGuid().ToString("N"));
        try
        {
            var doc = ReadDoc(dir, "{\"paper_size\":\"A4\"}", out var path);
            var loaded = PrintConfigSettings.Read(doc);
            Assert.Equal(30, loaded.BlankSplitMinBlanks);
            Assert.False(doc.Contains(SettingKeys.BlankSplitMinBlanks));

            var edited = loaded with { BlankSplitMinBlanks = 45 };
            var written = PrintConfigSettingsWriter.ApplyTo(doc, edited, new[] { SettingKeys.BlankSplitMinBlanks });
            Assert.Equal(new[] { SettingKeys.BlankSplitMinBlanks }, written);
            Assert.Equal(45, doc.GetNode(SettingKeys.BlankSplitMinBlanks)!.GetValue<int>());
            PrintConfigStore.Save(path, doc);
            Assert.Equal(45, PrintConfigSettings.Read(PrintConfigStore.Read(path)).BlankSplitMinBlanks);
        }
        finally
        {
            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    [Fact]
    public void Normalizers_handle_programmatic_json_values_created_from_clr_numbers()
    {
        // SettingsWindow 从控件取 int/string 后用 JsonValue.Create 构造参数（CLR 背书而非 JsonElement 背书），
        // 归一器必须同样识别，不得回落到默认值（已由设置页探针抓到的真实缺陷）。
        Assert.Equal(("percent", 150), PrintConfigNormalizer.NormalizeScale(JsonValue.Create("percent"), JsonValue.Create(150)));
        Assert.Equal(0.4, PrintConfigNormalizer.NormalizeBlankSplitThreshold(JsonValue.Create(40), autoDuplex: false), precision: 9);
        Assert.Equal(0.35, PrintConfigNormalizer.NormalizeBlankSplitThreshold(JsonValue.Create(0.35), autoDuplex: false), precision: 9);
    }

    private static PrintConfigDocument ReadDoc(string dir, string json, out string path)
    {
        Directory.CreateDirectory(dir);
        path = Path.Combine(dir, "print_config.json");
        File.WriteAllText(path, json, new UTF8Encoding(false));
        return PrintConfigStore.Read(path);
    }

    [Fact]
    public void Read_ApplyTo_writes_only_dirty_keys_and_keeps_gray_or_invalid_values_unchanged()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hn-settings-dirty-" + Guid.NewGuid().ToString("N"));
        try
        {
            const string raw = """
            {
              "paper_size": "a4",
              "scale_mode": "percent",
              "scale_percent": 150,
              "blank_split_ask": 1,
              "blank_split_threshold_manual": 0.55,
              "blank_split_threshold_auto": 70,
              "big_job_chunk_sides": 20,
              "big_job_chunk_threshold": 80,
              "big_job_chunk_pause_ms": 700,
              "printer_health_gate": false,
              "custom_unknown": { "keep": [1, 2, 3] },
              "another_future": "中文"
            }
            """;
            var doc = ReadDoc(dir, raw, out var path);
            var loaded = PrintConfigSettings.Read(doc);
            Assert.Equal("A4", loaded.PaperSize);
            Assert.Equal("percent", loaded.ScaleMode);
            Assert.Equal(150, loaded.ScalePercent);
            Assert.True(loaded.BlankSplitAsk);
            Assert.Equal(0.55, loaded.BlankSplitThresholdManual, precision: 9);
            Assert.Equal(0.7, loaded.BlankSplitThresholdAuto, precision: 9);
            Assert.Equal(20, loaded.BigJobChunkSides);
            Assert.Equal(80, loaded.BigJobChunkThreshold);
            Assert.Equal(700, loaded.BigJobChunkPauseMs);
            Assert.False(loaded.PrinterHealthGate);

            var edited = loaded with { PaperSize = "A5", BlankSplitThresholdManual = 0.45, BigJobChunkThreshold = 90 };
            var written = PrintConfigSettingsWriter.ApplyTo(doc, edited, new[]
            {
                SettingKeys.PaperSize, SettingKeys.BlankSplitThresholdManual, SettingKeys.BigJobChunkThreshold, "not_a_setting",
            });
            Assert.Equal(new[] { SettingKeys.PaperSize, SettingKeys.BlankSplitThresholdManual, SettingKeys.BigJobChunkThreshold }, written);

            // 灰控件/未改键原值不被归一值覆盖：70 / "a4" 等原文只改点名键
            using (var after = JsonDocument.Parse(doc.Root.ToJsonString()))
            {
                var r = after.RootElement;
                Assert.Equal("A5", r.GetProperty("paper_size").GetString());
                Assert.Equal(0.45, r.GetProperty("blank_split_threshold_manual").GetDouble());
                Assert.Equal(90, r.GetProperty("big_job_chunk_threshold").GetInt32());
                Assert.Equal("percent", r.GetProperty("scale_mode").GetString());
                Assert.Equal(150, r.GetProperty("scale_percent").GetInt32());
                Assert.Equal(1, r.GetProperty("blank_split_ask").GetInt32());
                Assert.Equal(70, r.GetProperty("blank_split_threshold_auto").GetInt32());
                Assert.Equal(20, r.GetProperty("big_job_chunk_sides").GetInt32());
                Assert.Equal(700, r.GetProperty("big_job_chunk_pause_ms").GetInt32());
                Assert.False(r.GetProperty("printer_health_gate").GetBoolean());
                Assert.Equal(2, r.GetProperty("custom_unknown").GetProperty("keep")[1].GetInt32());
                Assert.Equal("中文", r.GetProperty("another_future").GetString());
            }

            var backup = PrintConfigStore.Save(path, doc);
            Assert.NotNull(backup);
            Assert.Equal(raw, File.ReadAllText(backup!, Encoding.UTF8));
            Assert.Equal("A5", PrintConfigSettings.Read(PrintConfigStore.Read(path)).PaperSize);
        }
        finally
        {
            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    [Fact]
    public void Invalid_legacy_values_normalize_only_for_display_and_stay_raw_when_not_dirty()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hn-settings-legacy-" + Guid.NewGuid().ToString("N"));
        try
        {
            const string raw = """
            {
              "paper_size": "not-a-paper",
              "scale_mode": "ZOOM",
              "scale_percent": 5,
              "blank_split_ask": "no",
              "blank_split_threshold_manual": 0,
              "blank_split_threshold_auto": 1.5,
              "big_job_chunk_sides": 9999,
              "big_job_chunk_threshold": -1,
              "big_job_chunk_pause_ms": "bad",
              "printer_health_gate": "false"
            }
            """;
            var doc = ReadDoc(dir, raw, out _);
            var settings = PrintConfigSettings.Read(doc);
            Assert.Equal("A4", settings.PaperSize);
            Assert.Equal("fit", settings.ScaleMode);
            Assert.Equal(10, settings.ScalePercent);
            Assert.True(settings.BlankSplitAsk);
            Assert.Equal(0.4, settings.BlankSplitThresholdManual, precision: 9);
            Assert.Equal(0.015, settings.BlankSplitThresholdAuto, precision: 9);
            Assert.Equal(400, settings.BigJobChunkSides);
            Assert.Equal(0, settings.BigJobChunkThreshold);
            Assert.Equal(400, settings.BigJobChunkPauseMs);
            Assert.True(settings.PrinterHealthGate);

            // 什么都不脏：一个键都不写，所有旧值/坏值原样保留
            var written = PrintConfigSettingsWriter.ApplyTo(doc, settings, Array.Empty<string>());
            Assert.Empty(written);
            Assert.Equal("not-a-paper", doc.PaperSize);
            Assert.Equal("ZOOM", doc.ScaleMode);
            Assert.Equal(5, doc.ScalePercent);
            Assert.Equal("no", doc.GetNode(SettingKeys.BlankSplitAsk)!.GetValue<string>());
            Assert.Equal(0.0, doc.BlankSplitThresholdManual);
            Assert.Equal(1.5, doc.BlankSplitThresholdAuto);
            Assert.Equal(9999, doc.BigJobChunkSides);
            Assert.Equal(-1, doc.BigJobChunkThreshold);
            Assert.Equal("bad", doc.GetNode(SettingKeys.BigJobChunkPauseMs)!.GetValue<string>());
            Assert.Equal("false", doc.GetNode(SettingKeys.PrinterHealthGate)!.GetValue<string>());

            // 只把纸型控件改脏：其它坏旧值不得被归一值覆盖
            var edited = settings with { PaperSize = "Letter" };
            PrintConfigSettingsWriter.ApplyTo(doc, edited, new[] { SettingKeys.PaperSize });
            Assert.Equal("Letter", doc.PaperSize);
            Assert.Equal("ZOOM", doc.ScaleMode);
            Assert.Equal(5, doc.ScalePercent);
            Assert.Equal("no", doc.GetNode(SettingKeys.BlankSplitAsk)!.GetValue<string>());
            Assert.Equal(0.0, doc.BlankSplitThresholdManual);
            Assert.Equal(1.5, doc.BlankSplitThresholdAuto);
            Assert.Equal(9999, doc.BigJobChunkSides);
            Assert.Equal(-1, doc.BigJobChunkThreshold);
            Assert.Equal("bad", doc.GetNode(SettingKeys.BigJobChunkPauseMs)!.GetValue<string>());
            Assert.Equal("false", doc.GetNode(SettingKeys.PrinterHealthGate)!.GetValue<string>());
        }
        finally
        {
            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }
}
