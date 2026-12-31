using System.IO;
using System.Text.Json;

namespace Hn.Persistence.Tests;

public class M2PrinterColorProfileTests
{
    private static string TempConfigPath(out string dir)
    {
        dir = Path.Combine(Path.GetTempPath(), "hn-m2-profile-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, "print_config.json");
    }

    private static void Cleanup(string dir)
    {
        try
        {
            Directory.Delete(dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Theory]
    [InlineData("true", true)]
    [InlineData("false", false)]
    [InlineData("1", null)]
    [InlineData("0", null)]
    [InlineData("\"true\"", null)]
    [InlineData("null", null)]
    [InlineData("[]", null)]
    public void ParseProfile_supports_color_only_accepts_bool_or_null(string rawJson, bool? expected)
    {
        using var doc = JsonDocument.Parse("{\"supports_color\":" + rawJson + "}");
        var profile = PrinterProfileStore.ParseProfile(doc.RootElement);
        Assert.Equal(expected, profile.SupportsColor);
    }

    [Theory]
    [InlineData("\"color\"", "color")]
    [InlineData("\" COLOR \"", "color")]
    [InlineData("\"GRAYSCALE\"", "grayscale")]
    [InlineData("\"bw\"", "bw")]
    [InlineData("\"mono\"", "")]
    [InlineData("\"gray\"", "")]
    [InlineData("\"grey\"", "")]
    [InlineData("\"auto\"", "")]
    [InlineData("\"invalid\"", "")]
    [InlineData("\"\"", "")]
    [InlineData("null", "")]
    [InlineData("123", "")]
    [InlineData("true", "")]
    public void ParseProfile_default_color_mode_normalizes_invalid_to_empty(string rawJson, string expected)
    {
        using var doc = JsonDocument.Parse("{\"default_color_mode\":" + rawJson + "}");
        var profile = PrinterProfileStore.ParseProfile(doc.RootElement);
        Assert.Equal(expected, profile.DefaultColorMode);
    }

    [Fact]
    public void ParseProfile_keeps_new_color_fields_and_unknown_fields()
    {
        using var doc = JsonDocument.Parse("""
        {
          "auto_duplex": false,
          "supports_color": true,
          "default_color_mode": " BW ",
          "unknown_keep": {"deep": [1, "二"]}
        }
        """);
        var profile = PrinterProfileStore.ParseProfile(doc.RootElement);
        Assert.True(profile.SupportsColor);
        Assert.Equal("bw", profile.DefaultColorMode);
        Assert.False(profile.AutoDuplex);
        Assert.Equal("二", profile.ExtensionData["unknown_keep"].GetProperty("deep")[1].GetString());
    }

    [Fact]
    public void New_color_fields_roundtrip_with_unknown_fields_and_null_supports_color()
    {
        var config = TempConfigPath(out var dir);
        try
        {
            var path = PrinterProfileStore.ProfilesPathFor(config);
            var p1 = new PrinterProfile
            {
                SupportsColor = false,
                DefaultColorMode = "bw",
                AutoDuplex = true,
                CapabilitySource = "probe",
                Note = "keep",
            };
            p1.ExtensionData["future_flag"] = JsonDocument.Parse("{\"k\":[1,2]}").RootElement.Clone();

            var p2 = new PrinterProfile
            {
                SupportsColor = null,
                DefaultColorMode = "color",
                AutoDuplex = null,
            };

            PrinterProfileStore.WriteFile(
                path,
                new Dictionary<string, PrinterProfile> { ["Q1"] = p1, ["Q2"] = p2 });
            var text = File.ReadAllText(path);
            Assert.Contains("\"supports_color\": false", text);
            Assert.Contains("\"default_color_mode\": \"bw\"", text);
            Assert.Contains("\"supports_color\": null", text);
            Assert.Contains("\"default_color_mode\": \"color\"", text);
            Assert.Contains("future_flag", text);

            var read = PrinterProfileStore.ReadFile(path);
            Assert.True(read.Healthy);
            var loaded1 = read.Profiles["Q1"];
            Assert.False(loaded1.SupportsColor);
            Assert.Equal("bw", loaded1.DefaultColorMode);
            Assert.True(loaded1.AutoDuplex);
            Assert.Equal("probe", loaded1.CapabilitySource);
            Assert.Equal("keep", loaded1.Note);
            Assert.Equal(2, loaded1.ExtensionData["future_flag"].GetProperty("k")[1].GetInt32());
            var loaded2 = read.Profiles["Q2"];
            Assert.Null(loaded2.SupportsColor);
            Assert.Equal("color", loaded2.DefaultColorMode);
            Assert.Null(loaded2.AutoDuplex);
        }
        finally
        {
            Cleanup(dir);
        }
    }

    [Fact]
    public void Profile_property_normalizes_color_override_and_write_normalizes_invalid()
    {
        var profile = new PrinterProfile { DefaultColorMode = " COLOR " };
        Assert.Equal("color", profile.DefaultColorMode);
        profile.DefaultColorMode = "invalid";
        Assert.Equal("", profile.DefaultColorMode);
        profile.DefaultColorMode = "bw";
        Assert.Equal("bw", profile.DefaultColorMode);
        profile.DefaultColorMode = null!;
        Assert.Equal("", profile.DefaultColorMode);

        var config = TempConfigPath(out var dir);
        try
        {
            var path = PrinterProfileStore.ProfilesPathFor(config);
            var p = new PrinterProfile { DefaultColorMode = "bad" };
            PrinterProfileStore.WriteFile(path, new Dictionary<string, PrinterProfile> { ["Q"] = p });
            var text = File.ReadAllText(path);
            Assert.Contains("\"default_color_mode\": \"\"", text);
            Assert.Equal("", PrinterProfileStore.ReadFile(path).Profiles["Q"].DefaultColorMode);
        }
        finally
        {
            Cleanup(dir);
        }
    }

    [Fact]
    public void UpdateQueueColorSettings_updates_only_color_fields_and_preserves_everything_else()
    {
        var config = TempConfigPath(out var dir);
        try
        {
            var path = PrinterProfileStore.ProfilesPathFor(config);
            var q1 = new PrinterProfile
            {
                AutoDuplex = false,
                CapabilitySource = "manual",
                ManualDuplex = true,
                Note = "keep q1",
                SpeedSamples = new List<List<double>> { new() { 2, 9.5 } },
                SupportsColor = false,
                DefaultColorMode = "grayscale",
            };
            q1.ExtensionData["future_q1"] = JsonDocument.Parse("{\"pin\":7}").RootElement.Clone();
            var q2 = new PrinterProfile { Note = "keep q2", AutoDuplex = true, DefaultColorMode = "bw" };
            var topExtra = new Dictionary<string, JsonElement>
            {
                ["future_top"] = JsonDocument.Parse("[1,2,3]").RootElement.Clone(),
            };
            PrinterProfileStore.WriteFile(
                path,
                new Dictionary<string, PrinterProfile> { ["Q1"] = q1, ["Q2"] = q2 },
                topExtra);

            var updated = PrinterProfileStore.UpdateQueueColorSettings(config, "Q1", true, " COLOR ");
            Assert.True(updated.SupportsColor);
            Assert.Equal("color", updated.DefaultColorMode);
            Assert.False(updated.AutoDuplex);

            var read = PrinterProfileStore.ReadFile(path);
            Assert.True(read.Healthy);
            var loaded1 = read.Profiles["Q1"];
            Assert.True(loaded1.SupportsColor);
            Assert.Equal("color", loaded1.DefaultColorMode);
            Assert.False(loaded1.AutoDuplex);
            Assert.Equal("manual", loaded1.CapabilitySource);
            Assert.True(loaded1.ManualDuplex);
            Assert.Equal("keep q1", loaded1.Note);
            Assert.Equal(new[] { 2.0, 9.5 }, loaded1.SpeedSamples[0]);
            Assert.Equal(7, loaded1.ExtensionData["future_q1"].GetProperty("pin").GetInt32());
            Assert.Equal("keep q2", read.Profiles["Q2"].Note);
            Assert.True(read.Profiles["Q2"].AutoDuplex);
            Assert.Equal("bw", read.Profiles["Q2"].DefaultColorMode);
            Assert.Equal(3, read.TopLevelExtra["future_top"][2].GetInt32());

            // 新建队列：未知能力 + 跟随全局；不碰已有队列
            var created = PrinterProfileStore.UpdateQueueColorSettings(config, "Q3", null, "invalid");
            Assert.Null(created.SupportsColor);
            Assert.Equal("", created.DefaultColorMode);
            var read2 = PrinterProfileStore.ReadFile(path);
            Assert.Equal(3, read2.Profiles.Count);
            Assert.Equal("color", read2.Profiles["Q1"].DefaultColorMode);
            Assert.Equal("keep q2", read2.Profiles["Q2"].Note);

            var backup = PrinterProfileStore.UpdateQueueColorSettings(config, "Q2", false, "bw", createBackup: true);
            Assert.False(backup.SupportsColor);
            Assert.True(File.Exists(path + ".bak"));
            Assert.Contains("\"default_color_mode\": \"color\"", File.ReadAllText(path + ".bak"));
        }
        finally
        {
            Cleanup(dir);
        }
    }

    [Theory]
    [InlineData(null, "")]
    [InlineData("", "")]
    [InlineData(" COLOR ", "color")]
    [InlineData("grayscale", "grayscale")]
    [InlineData(" GRAYSCALE ", "grayscale")]
    [InlineData("bw", "bw")]
    [InlineData("mono", "")]
    [InlineData("gray", "")]
    [InlineData("grey", "")]
    [InlineData("auto", "")]
    [InlineData("invalid", "")]
    public void PrinterColorPolicy_NormalizeOverride_matches_python(string? raw, string expected)
    {
        Assert.Equal(expected, PrinterColorPolicy.NormalizeOverride(raw));
    }

    [Fact]
    public void EffectiveDefaultColorMode_priority_profile_override_then_global_then_grayscale()
    {
        var globalColor = DefaultTaskOptions.Default with { ColorMode = "color" };
        var globalBw = DefaultTaskOptions.Default with { ColorMode = "bw" };
        var globalGray = DefaultTaskOptions.Default with { ColorMode = "grayscale" };

        Assert.Equal(
            "grayscale",
            PrinterColorPolicy.EffectiveDefaultColorMode(
                globalColor, new PrinterProfile { DefaultColorMode = "grayscale" }));
        Assert.Equal(
            "bw",
            PrinterColorPolicy.EffectiveDefaultColorMode(
                globalColor, new PrinterProfile { DefaultColorMode = " BW " }));
        Assert.Equal(
            "color",
            PrinterColorPolicy.EffectiveDefaultColorMode(globalColor, new PrinterProfile()));
        Assert.Equal(
            "color",
            PrinterColorPolicy.EffectiveDefaultColorMode(globalColor, null));
        Assert.Equal(
            "bw",
            PrinterColorPolicy.EffectiveDefaultColorMode(globalBw, new PrinterProfile()));
        Assert.Equal(
            "color",
            PrinterColorPolicy.EffectiveDefaultColorMode(
                globalColor, new PrinterProfile { DefaultColorMode = "mono" }));
        Assert.Equal(
            "color",
            PrinterColorPolicy.EffectiveDefaultColorMode(
                null, new PrinterProfile { DefaultColorMode = "COLOR" }));
        Assert.Equal(
            "bw",
            PrinterColorPolicy.EffectiveDefaultColorMode(
                null, new PrinterProfile { DefaultColorMode = "bw" }));
        Assert.Equal(
            "grayscale",
            PrinterColorPolicy.EffectiveDefaultColorMode(null, null));
        Assert.Equal(
            "grayscale",
            PrinterColorPolicy.EffectiveDefaultColorMode(globalGray, null));
    }
}
