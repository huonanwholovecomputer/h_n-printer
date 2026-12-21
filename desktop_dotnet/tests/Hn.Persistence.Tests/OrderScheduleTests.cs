using System.Text.Json.Nodes;

namespace Hn.Persistence.Tests;

public class OrderScheduleTests
{
    private static JsonObject NightRule(bool enabled = true) => new()
    {
        ["enabled"] = enabled,
        ["rules"] = new JsonArray(new JsonObject
        {
            ["id"] = "night", ["name"] = "夜间不接单", ["enabled"] = true,
            ["days"] = new JsonArray(1, 2, 3, 4, 5, 6, 7), ["start"] = "22:30", ["end"] = "08:00",
        }),
    };

    [Fact]
    public void Schedule_pause_evaluates_cross_midnight_and_reports_recovery()
    {
        var cfg = NightRule();
        // 周五 23:00~08:00 属于周五开始时段：周六 02:00 仍命中
        var friLate = OrderSchedule.Evaluate(cfg, new DateTime(2026, 12, 18, 23, 0, 0));
        var satEarly = OrderSchedule.Evaluate(cfg, new DateTime(2026, 12, 19, 2, 0, 0));
        Assert.True(friLate.Paused); Assert.Equal("schedule", friLate.Source);
        Assert.Equal("night", friLate.RuleId); Assert.Equal("夜间不接单", friLate.RuleName);
        Assert.Equal("明日 08:00", friLate.UntilText);
        Assert.True(satEarly.Paused); Assert.Equal("08:00", satEarly.UntilText);
        var satNoon = OrderSchedule.Evaluate(cfg, new DateTime(2026, 12, 19, 12, 0, 0));
        Assert.False(satNoon.Paused);
        var disabled = OrderSchedule.Evaluate(NightRule(false), new DateTime(2026, 12, 19, 2, 0, 0));
        Assert.False(disabled.Paused);
        // 规则衔接：周五 23:00 到周一 08:00 若连续周末规则可合并恢复点
        var full = new JsonObject { ["enabled"] = true, ["rules"] = new JsonArray(new JsonObject { ["id"] = "all", ["name"] = "周末", ["days"] = new JsonArray(6, 7), ["start"] = "00:00", ["end"] = "00:00" }) };
        var sat = OrderSchedule.Evaluate(full, new DateTime(2026, 12, 19, 12, 0, 0));
        Assert.True(sat.Paused); Assert.Equal("12-21 00:00", sat.UntilText);
    }

    [Fact]
    public void Manual_pause_temporary_resume_and_save_cleanup_follow_override_priority()
    {
        var now = new DateTime(2026, 12, 19, 2, 0, 0);
        var manual = OrderSchedule.SetManualPause(NightRule(), minutes: 30, now: now);
        var state = OrderSchedule.Evaluate(manual, now.AddMinutes(10));
        Assert.True(state.Paused); Assert.Equal("manual", state.Source); Assert.Equal("手动暂停接单", state.RuleName);
        Assert.Equal(now.AddMinutes(30).ToString("yyyy-MM-dd HH:mm:ss"), state.UntilIso);
        // force_pause 到期后回到定时规则（02:00+40 仍在夜间规则内）
        var afterExpiry = OrderSchedule.Evaluate(manual, now.AddMinutes(40));
        Assert.True(afterExpiry.Paused); Assert.Equal("schedule", afterExpiry.Source);
        Assert.Equal("none", OrderSchedule.NormalizeForSave(manual, now.AddMinutes(40))["manual_override"]!["mode"]!.GetValue<string>());

        var forever = OrderSchedule.SetManualPause(NightRule(), reason: "TEST-手动恢复", now: now);
        var fs = OrderSchedule.Evaluate(forever, now.AddDays(2));
        Assert.True(fs.Paused); Assert.Equal("手动恢复", fs.UntilText); Assert.Equal("TEST-手动恢复", fs.RuleName);
        var resumed = OrderSchedule.SetManualResume(forever, now);
        Assert.False(OrderSchedule.Evaluate(resumed, now.AddHours(10)).Paused);
        Assert.True(OrderSchedule.Evaluate(resumed, new DateTime(2026, 12, 20, 2, 0, 0)).Paused);

        var tempResume = OrderSchedule.SetManualResume(NightRule(), now);
        var duringResume = OrderSchedule.Evaluate(tempResume, now.AddMinutes(5));
        Assert.False(duringResume.Paused); Assert.Equal("force_resume", duringResume.Source);
        Assert.Equal("夜间不接单", duringResume.RuleName);
        // 本时段结束后临时恢复自动失效，下一夜照旧暂停
        var nextNight = OrderSchedule.Evaluate(tempResume, new DateTime(2026, 12, 19, 22, 30, 0));
        Assert.True(nextNight.Paused); Assert.Equal("schedule", nextNight.Source);
        Assert.Equal("none", OrderSchedule.NormalizeForSave(tempResume, now.AddHours(7))["manual_override"]!["mode"]!.GetValue<string>());
    }

    [Fact]
    public void Normalize_bad_values_and_config_store_preserve_unknown_keys()
    {
        var raw = JsonNode.Parse("""
            {"enabled":"yes","pause_policy":"bogus","manual_override":{"mode":"BOGUS","until":"bad","reason":"TEST"},
             "rules":[{"id":"r1","name":"坏时间","days":[0,9,1,1],"start":"25:00","end":"08:00"},
                      {"id":"r1","name":"正常","days":[2,"3",4,true],"start":"7:05","end":"09:00"}],"unknown_rule_extra":1}
            """);
        var normalized = OrderSchedule.Normalize(raw);
        Assert.True(normalized["enabled"]!.GetValue<bool>());
        Assert.Equal("queue_on_server", normalized["pause_policy"]!.GetValue<string>());
        Assert.Equal("none", normalized["manual_override"]!["mode"]!.GetValue<string>());
        Assert.Single(normalized["rules"]!.AsArray());
        var rule = normalized["rules"]![0]!.AsObject();
        Assert.Equal("正常", rule["name"]!.GetValue<string>());
        Assert.Equal("07:05", rule["start"]!.GetValue<string>());
        Assert.Equal("09:00", rule["end"]!.GetValue<string>());

        var dir = Path.Combine(Path.GetTempPath(), "hn-schedule-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "print_config.json");
            File.WriteAllText(path, """{"unknown_legacy_key":"TEST-KEEP","cloud_convert_worker":false,"cloud_order_schedule":{"enabled":true,"rules":[]}}""");
            var doc = PrintConfigStore.Read(path);
            Assert.False(CloudOrderScheduleStore.ConvertWorkerEnabled(doc));
            var saved = CloudOrderScheduleStore.Save(doc, NightRule());
            PrintConfigStore.Save(path, doc);
            var reread = PrintConfigStore.Read(path);
            Assert.Equal("TEST-KEEP", reread.Root["unknown_legacy_key"]!.GetValue<string>());
            Assert.False(CloudOrderScheduleStore.ConvertWorkerEnabled(reread));
            Assert.Equal("night", CloudOrderScheduleStore.Read(reread)["rules"]![0]!["id"]!.GetValue<string>());
            Assert.Equal("夜间不接单", saved["rules"]![0]!["name"]!.GetValue<string>());
        }
        finally { try { Directory.Delete(dir, true); } catch (IOException) { } }
    }
}
