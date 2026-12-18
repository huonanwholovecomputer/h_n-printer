using Hn.Persistence;
using Hn.Printing.Capabilities;

namespace Hn.Printing.Tests;

public class CapabilityTests
{
    [Fact]
    public void Single_page_hard_gate_forces_off_but_unknown_page_count_keeps_request()
    {
        Assert.Equal("off", CapabilityResolver.EffectiveDuplex("on", 1));
        Assert.Equal("on", CapabilityResolver.EffectiveDuplex("on", 2));
        Assert.Equal("on", CapabilityResolver.EffectiveDuplex("on", 0));
        Assert.Equal("off", CapabilityResolver.EffectiveDuplex(null, 5));
        Assert.Equal("off", CapabilityResolver.EffectiveDuplex("on", 5, simplexCoversAll: true));
        Assert.Equal("on", CapabilityResolver.EffectiveDuplex("on", 5, simplexCoversAll: false));
        Assert.Equal("off", CapabilityResolver.EffectiveDuplex("off", 5));
    }

    [Fact]
    public void Virtual_printer_is_exempt_from_single_page_and_simplex_gates()
    {
        Assert.True(CapabilityResolver.IsVirtualPrinter("Microsoft Print to PDF"));
        Assert.True(CapabilityResolver.IsVirtualPrinter("OneNote"));
        Assert.True(CapabilityResolver.IsVirtualPrinter("Random Queue", driver: "WPS PDF"));
        Assert.True(CapabilityResolver.IsVirtualPrinter("Random Queue", port: "PORTPROMPT:"));
        Assert.True(CapabilityResolver.IsVirtualPrinter("Random Queue", port: "FILE:"));
        Assert.True(CapabilityResolver.IsVirtualPrinter("Random Queue", port: "nul:"));
        Assert.True(CapabilityResolver.IsVirtualPrinter("Random Queue", port: "C:\\out\\x.pdf"));
        Assert.False(CapabilityResolver.IsVirtualPrinter("HP LaserJet MFP M232-M237"));
        Assert.False(CapabilityResolver.IsVirtualPrinter("HP LaserJet 1020", driver: "hp LaserJet 1020", port: "USB005"));
        Assert.Equal("on", CapabilityResolver.EffectiveDuplex("on", 1, isVirtualPrinter: true));
        Assert.Equal("on", CapabilityResolver.EffectiveDuplex("on", 5, simplexCoversAll: true, isVirtualPrinter: true));
        Assert.Equal("off", CapabilityResolver.EffectiveDuplex("off", 5, isVirtualPrinter: true));
    }

    [Fact]
    public void Manual_override_beats_probe_and_probe_cannot_overwrite_manual()
    {
        var p = new PrinterProfile();
        Assert.Equal((null, "unknown"), CapabilityResolver.Effective(p));

        Assert.True(CapabilityResolver.ApplyProbe(p, true, "DC_DUPLEX=1"));
        Assert.Equal((true, "probe"), CapabilityResolver.Effective(p));

        CapabilityResolver.ApplyManual(p, autoDuplex: false, "店长", "2026-12-08 10:00:00", "1020 虚报");
        Assert.Equal((false, "manual"), CapabilityResolver.Effective(p));
        Assert.True(p.ManualDuplex);
        Assert.Equal("manual", p.CapabilitySource);
        Assert.Equal("店长", p.VerifiedBy);
        Assert.False(CapabilityResolver.ApplyProbe(p, true));
        Assert.False(p.AutoDuplex);
        Assert.Equal("manual", p.CapabilitySource);
        Assert.Equal("1020 虚报", p.Note);
    }

    [Fact]
    public void Queue_is_the_key_two_queues_do_not_override_each_other()
    {
        var profiles = new Dictionary<string, PrinterProfile>
        {
            ["HP LaserJet MFP M232-M237"] = new() { AutoDuplex = true, CapabilitySource = "probe" },
            ["HP LaserJet 1020"] = new() { AutoDuplex = false, CapabilitySource = "manual", ManualDuplex = true, VerifiedBy = "店长" },
        };
        Assert.Equal((true, "probe"), CapabilityResolver.Effective(profiles["HP LaserJet MFP M232-M237"]));
        Assert.Equal((false, "manual"), CapabilityResolver.Effective(profiles["HP LaserJet 1020"]));
    }

    [Fact]
    public void Build_report_only_reports_known_capabilities_and_current_queue_unknown()
    {
        var profiles = new Dictionary<string, PrinterProfile>
        {
            ["Q-Manual"] = new() { AutoDuplex = true, CapabilitySource = "manual", VerifiedBy = "云端：云端：张三", VerifiedAt = "2026-12-08 10:00:00" },
            ["Q-Probe"] = new() { AutoDuplex = false, CapabilitySource = "probe", VerifiedBy = "x" },
            ["Q-Unknown"] = new() { AutoDuplex = null },
            ["  "] = new() { AutoDuplex = true },
        };
        var report = CapabilityResolver.BuildReport(profiles, "Q-Current");
        Assert.Equal(3, report.Count);
        Assert.Equal(new CapabilityReportItem("Q-Manual", true, "manual", "张三", "2026-12-08 10:00:00"), report[0]);
        Assert.Equal(new CapabilityReportItem("Q-Probe", false, "probe", "x", ""), report[1]);
        var current = Assert.Single(report, r => r.Queue == "Q-Current");
        Assert.Null(current.AutoDuplex);
        Assert.Equal("probe", current.Source);
        var many = new Dictionary<string, PrinterProfile>();
        for (var i = 0; i < 40; i++)
        {
            many[$"Q-{i:D2}"] = new PrinterProfile { AutoDuplex = i % 2 == 0, CapabilitySource = i % 3 == 0 ? "manual" : "probe" };
        }

        Assert.Equal(32, CapabilityResolver.BuildReport(many, "Q-Current").Count);
    }

    [Fact]
    public void Cloud_updates_only_accept_manual_and_respect_newer_local_stamp()
    {
        var profiles = new Dictionary<string, PrinterProfile>
        {
            ["Q1"] = new() { AutoDuplex = true, CapabilitySource = "manual", VerifiedAt = "2026-12-09 10:00:00", VerifiedBy = "本机" },
            ["Q2"] = new() { AutoDuplex = false, CapabilitySource = "manual", VerifiedAt = "2026-12-08 10:00:00", VerifiedBy = "本机" },
            ["Q3"] = new() { AutoDuplex = true, CapabilitySource = "probe", VerifiedAt = "" },
            ["Q4"] = new() { AutoDuplex = true, CapabilitySource = "manual", VerifiedAt = "2026-12-07 10:00:00" },
        };
        var cloud = new Dictionary<string, CapabilityRecord>
        {
            ["Q1"] = new(false, "manual", "云端甲", "2026-12-08 10:00:00"),  // 本地更新 → 不翻案
            ["Q2"] = new(true, "manual", "云端乙", "2026-12-09 10:00:00"),   // 云端更新 → 写
            ["Q3"] = new(false, "probe", "探测", "2026-12-09 10:00:00"),     // 非 manual → 忽略
            ["Q4"] = new(false, "manual", "", ""),                           // 本地 manual 无时间? local has time & cloud empty → cloudAt empty => write
            ["Q5"] = new(true, "manual", "云端丙", "2026-12-09 10:00:00"),   // 本地无档案 → 新建
            ["Q6"] = new(null, "manual", "x", "2026-12-09 10:00:00"),        // 无结论 → 忽略
        };
        var updates = CapabilityResolver.PlanCloudUpdates(cloud, profiles, new DateTime(2026, 12, 10, 8, 0, 0));
        Assert.Equal(new[] { "Q2", "Q4", "Q5" }, updates.Select(u => u.Queue));
        foreach (var u in updates)
        {
            Assert.Equal("manual", u.CapabilitySource);
            Assert.Equal(!u.AutoDuplex, u.ManualDuplex);
            Assert.True(u.VerifiedBy == "云端" || u.VerifiedBy.StartsWith("云端：", StringComparison.Ordinal));
            Assert.Equal(CapabilityResolver.CloudNote, u.Note);
        }

        var count = CapabilityResolver.ApplyCloudUpdates(profiles, cloud, new DateTime(2026, 12, 10, 8, 0, 0));
        Assert.Equal(3, count);
        Assert.Equal(true, profiles["Q2"].AutoDuplex);
        Assert.Equal("云端：云端乙", profiles["Q2"].VerifiedBy);
        Assert.Equal(false, profiles["Q2"].ManualDuplex);
        Assert.True(profiles["Q1"].AutoDuplex);
        Assert.Equal("本机", profiles["Q1"].VerifiedBy);
        Assert.Equal(true, profiles["Q3"].AutoDuplex);
        Assert.Equal("probe", profiles["Q3"].CapabilitySource);
        Assert.True(profiles.ContainsKey("Q5"));
        Assert.Equal(true, profiles["Q5"].AutoDuplex);
        Assert.Equal("manual", profiles["Q5"].CapabilitySource);
    }

    [Fact]
    public void Cloud_update_without_cloud_time_uses_injected_now_and_manual_wins_same_time_different_verdict()
    {
        var profiles = new Dictionary<string, PrinterProfile>
        {
            ["Q"] = new() { AutoDuplex = false, CapabilitySource = "manual", VerifiedAt = "2026-12-09 10:00:00" },
        };
        var cloud = new Dictionary<string, CapabilityRecord>
        {
            ["Q"] = new(true, "manual", "甲", "2026-12-09 10:00:00"), // 同时间且结论不同 → 本地 >= 云端 → 不写
            ["R"] = new(true, "manual", "乙", ""),
        };
        var updates = CapabilityResolver.PlanCloudUpdates(cloud, profiles, new DateTime(2026, 12, 10, 8, 9, 10));
        Assert.Single(updates);
        Assert.Equal("R", updates[0].Queue);
        Assert.Equal("2026-12-10 08:09:10", updates[0].VerifiedAt);
    }
}
