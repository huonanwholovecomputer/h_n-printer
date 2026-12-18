using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Hn.Persistence.Tests;

public class PrinterProfileStoreTests
{
    private static string TempConfigPath()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hn-profile-store-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, "print_config.json");
    }

    [Fact]
    public void Profile_model_carries_json_extension_data_attribute()
    {
        var property = typeof(PrinterProfile).GetProperty(nameof(PrinterProfile.ExtensionData))!;
        Assert.NotNull(property.GetCustomAttribute<JsonExtensionDataAttribute>());
        Assert.NotNull(typeof(ProfilesDocument).GetProperty(nameof(ProfilesDocument.TopLevelExtra))!
            .GetCustomAttribute<JsonExtensionDataAttribute>());
    }

    [Fact]
    public void Write_read_roundtrip_preserves_unknown_profile_and_top_level_fields()
    {
        var config = TempConfigPath();
        try
        {
            var path = PrinterProfileStore.ProfilesPathFor(config);
            Assert.Equal(Path.Combine(Path.GetDirectoryName(config)!, "printer_profiles.json"), path);
            var profile = new PrinterProfile
            {
                AutoDuplex = false,
                CapabilitySource = "manual",
                ManualDuplex = true,
                First = "even",
                ReverseSecond = false,
                SecondRotate180 = false,
                VerifiedAt = "2026-12-08 10:00:00",
                VerifiedBy = "店长",
                Note = "1020 虚报",
                SpeedSamples = new List<List<double>> { new() { 3, 12.5 } },
                StackCapacity = 60,
                StackWarnAfterSec = 900,
                SpeedManualA = 1.2,
                SpeedManualB = 0.3,
                GateRatio = 0.6,
                FlipReadySec = 5,
                LandscapeFill = false,
                NextOrderGate = true,
            };
            profile.ExtensionData["future_flag"] = JsonDocument.Parse("{\"a\":[1,2,3],\"b\":\"中文\"}").RootElement.Clone();
            var topExtra = new Dictionary<string, JsonElement>
            {
                ["future_top"] = JsonDocument.Parse("[true,null,7]").RootElement.Clone(),
            };
            PrinterProfileStore.WriteFile(path, new Dictionary<string, PrinterProfile> { ["HP LaserJet 1020"] = profile }, topExtra);
            var text = File.ReadAllText(path);
            Assert.Contains("future_flag", text);
            Assert.Contains("future_top", text);
            Assert.Contains("\"version\": 1", text);
            Assert.Contains("中文", text); // UnsafeRelaxedJsonEscaping：不转成 \uXXXX
            Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(path)!, "*.tmp"));

            var read = PrinterProfileStore.ReadFile(path);
            Assert.True(read.Healthy);
            var loaded = read.Profiles["HP LaserJet 1020"];
            Assert.False(loaded.AutoDuplex);
            Assert.Equal("manual", loaded.CapabilitySource);
            Assert.True(loaded.ManualDuplex);
            Assert.Equal("even", loaded.First);
            Assert.False(loaded.ReverseSecond);
            Assert.False(loaded.SecondRotate180);
            Assert.Equal("2026-12-08 10:00:00", loaded.VerifiedAt);
            Assert.Equal("店长", loaded.VerifiedBy);
            Assert.Equal("1020 虚报", loaded.Note);
            Assert.Equal(new[] { 3.0, 12.5 }, loaded.SpeedSamples[0]);
            Assert.Equal(60, loaded.StackCapacity);
            Assert.Equal(900, loaded.StackWarnAfterSec);
            Assert.Equal(1.2, loaded.SpeedManualA);
            Assert.Equal(0.3, loaded.SpeedManualB);
            Assert.Equal(0.6, loaded.GateRatio);
            Assert.Equal(5, loaded.FlipReadySec);
            Assert.False(loaded.LandscapeFill);
            Assert.True(loaded.NextOrderGate);
            Assert.Equal("中文", loaded.ExtensionData["future_flag"].GetProperty("b").GetString());
            Assert.Equal(7, read.TopLevelExtra["future_top"][2].GetInt32());
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(config)!, recursive: true);
        }
    }

    [Fact]
    public void Parse_is_tolerant_like_python_profile_from_dict()
    {
        var json = """
        {
          "auto_duplex": 1,
          "capability_source": 3,
          "manual_duplex": 0,
          "first": "EVEN",
          "reverse_second": 0,
          "second_rotate_180": "bad",
          "verified_at": null,
          "note": null,
          "stack_capacity": 9999,
          "stack_warn_after_sec": 1,
          "speed_manual_a": 99999,
          "speed_manual_b": -5,
          "gate_ratio": 5,
          "flip_ready_sec": "bad",
          "landscape_fill": 0,
          "next_order_gate": 1,
          "speed_samples": [[3, 10.5], ["x", 1], "junk", [1], [2, 7]],
          "unknown_keep": {"deep": [1, "二"]}
        }
        """;
        using var doc = JsonDocument.Parse(json);
        var p = PrinterProfileStore.ParseProfile(doc.RootElement);
        Assert.Null(p.AutoDuplex); // 1 不是 bool → None（auto_duplex 只认 bool）
        Assert.Equal("3", p.CapabilitySource);
        Assert.False(p.ManualDuplex);
        Assert.Equal("even", p.First);
        Assert.False(p.ReverseSecond);
        Assert.True(p.SecondRotate180);
        Assert.Equal(string.Empty, p.VerifiedAt);
        Assert.Equal(400, p.StackCapacity);
        Assert.Equal(60, p.StackWarnAfterSec);
        Assert.Equal(3600, p.SpeedManualA);
        Assert.Equal(0, p.SpeedManualB);
        Assert.Equal(1.0, p.GateRatio);
        Assert.Equal(0, p.FlipReadySec);
        Assert.False(p.LandscapeFill);
        Assert.True(p.NextOrderGate);
        Assert.Equal(2, p.SpeedSamples.Count);
        Assert.Equal(new[] { 3.0, 10.5 }, p.SpeedSamples[0]);
        Assert.Equal(new[] { 2.0, 7.0 }, p.SpeedSamples[1]);
        Assert.Equal("二", p.ExtensionData["unknown_keep"].GetProperty("deep")[1].GetString());
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("{ broken", false)]
    [InlineData("[]", false)]
    [InlineData("{\"profiles\": []}", false)]
    [InlineData("{\"profiles\": null}", false)]
    [InlineData("{\"profiles\": \"x\"}", false)]
    public void Unhealthy_forms_return_empty_without_throwing(string? content, bool expectedHealthy)
    {
        var config = TempConfigPath();
        try
        {
            var path = PrinterProfileStore.ProfilesPathFor(config);
            if (content is not null)
            {
                File.WriteAllText(path, content);
            }

            var read = PrinterProfileStore.ReadFile(path);
            Assert.Equal(expectedHealthy, read.Healthy);
            Assert.Empty(read.Profiles);
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(config)!, recursive: true);
        }
    }

    [Fact]
    public void Flat_legacy_format_is_healthy_and_profiles_non_object_entries_are_skipped()
    {
        var config = TempConfigPath();
        try
        {
            var path = PrinterProfileStore.ProfilesPathFor(config);
            File.WriteAllText(path, """
            { "Queue A": { "auto_duplex": true, "capability_source": "probe" },
              "Queue B": "not a profile",
              "Queue C": { "auto_duplex": false } }
            """);
            var read = PrinterProfileStore.ReadFile(path);
            Assert.True(read.Healthy);
            Assert.Equal(2, read.Profiles.Count);
            Assert.True(read.Profiles["Queue A"].AutoDuplex);
            Assert.False(read.Profiles["Queue C"].AutoDuplex);
            Assert.False(read.Profiles.ContainsKey("Queue B"));
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(config)!, recursive: true);
        }
    }

    [Fact]
    public void Merge_on_load_prefers_store_over_legacy_and_migrates_once_when_unhealthy()
    {
        var config = TempConfigPath();
        try
        {
            var legacy = new Dictionary<string, PrinterProfile>
            {
                ["Q1"] = new() { AutoDuplex = true, CapabilitySource = "probe" },
                ["Q2"] = new() { AutoDuplex = false, CapabilitySource = "manual" },
            };
            var merged = PrinterProfileStore.MergeOnLoad(config, legacy, out var migrated);
            Assert.True(migrated);
            Assert.Equal(2, merged.Count);
            var path = PrinterProfileStore.ProfilesPathFor(config);
            Assert.True(File.Exists(path));

            File.WriteAllText(path, "{ bad json");
            var mergedBroken = PrinterProfileStore.MergeOnLoad(config, legacy, out migrated);
            Assert.True(migrated);
            Assert.Equal(2, mergedBroken.Count);
            var healed = PrinterProfileStore.ReadFile(path);
            Assert.True(healed.Healthy);
            Assert.Equal(2, healed.Profiles.Count);

            healed.Profiles["Q1"].AutoDuplex = false;
            PrinterProfileStore.WriteFile(path, healed.Profiles, healed.TopLevelExtra);
            var merged2 = PrinterProfileStore.MergeOnLoad(config, legacy, out migrated);
            Assert.False(migrated);
            Assert.False(merged2["Q1"].AutoDuplex); // 独立文件权威覆盖旧镜像同键
            Assert.False(merged2["Q2"].AutoDuplex);
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(config)!, recursive: true);
        }
    }

    [Fact]
    public void Save_synced_never_clears_disk_with_empty_memory_and_merges_memory_wins()
    {
        var config = TempConfigPath();
        try
        {
            var path = PrinterProfileStore.ProfilesPathFor(config);
            PrinterProfileStore.SaveSynced(config, new Dictionary<string, PrinterProfile>());
            Assert.False(File.Exists(path)); // 两边都空且文件不存在：不凭空造

            var disk = new Dictionary<string, PrinterProfile>
            {
                ["Q1"] = new() { AutoDuplex = true, CapabilitySource = "probe" },
                ["Q2"] = new() { AutoDuplex = false, CapabilitySource = "manual" },
            };
            PrinterProfileStore.WriteFile(path, disk);
            PrinterProfileStore.SaveSynced(config, new Dictionary<string, PrinterProfile>());
            Assert.Equal(2, PrinterProfileStore.ReadFile(path).Profiles.Count); // 内存空不清盘

            PrinterProfileStore.SaveSynced(config, new Dictionary<string, PrinterProfile>
            {
                ["Q1"] = new() { AutoDuplex = false, CapabilitySource = "manual", VerifiedBy = "章" },
                ["Q3"] = new() { AutoDuplex = true, CapabilitySource = "probe" },
            });
            var after = PrinterProfileStore.ReadFile(path);
            Assert.Equal(3, after.Profiles.Count);
            Assert.False(after.Profiles["Q1"].AutoDuplex);
            Assert.Equal("manual", after.Profiles["Q1"].CapabilitySource);
            Assert.Equal("章", after.Profiles["Q1"].VerifiedBy);
            Assert.False(after.Profiles["Q2"].AutoDuplex);
            Assert.True(after.Profiles["Q3"].AutoDuplex);

            File.WriteAllText(path, "{ corrupted");
            PrinterProfileStore.SaveSynced(config, new Dictionary<string, PrinterProfile>());
            var healed = PrinterProfileStore.ReadFile(path);
            Assert.True(healed.Healthy);
            Assert.Empty(healed.Profiles); // 文件存在但损坏 + 内存空 → 写空结构自愈
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(config)!, recursive: true);
        }
    }
}
