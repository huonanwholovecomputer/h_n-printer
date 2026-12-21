using Hn.Desktop.ViewModels;
using Hn.Persistence;

namespace Hn.Desktop.ViewModels.Tests;

public class ManualDuplexTimingPolicyTests
{
    [Fact]
    public void Missing_profile_or_no_samples_and_no_manual_speed_falls_back_to_zero_no_gate()
    {
        var missing = ManualDuplexTimingPolicy.Resolve(null, 10);
        Assert.Equal(0.0, missing.EstimateSeconds);
        Assert.Null(missing.GateRatio);
        Assert.Equal(0.0, missing.GateExtra);
        var empty = ManualDuplexTimingPolicy.Resolve(new PrinterProfile(), 10);
        Assert.Equal(0.0, empty.EstimateSeconds);
        Assert.Null(empty.GateRatio);
        Assert.Equal("no-samples", empty.Source);
        Assert.Equal(0.0, ManualDuplexTimingPolicy.GateAt(new PrinterProfile(), 10));
    }

    [Fact]
    public void Manual_speed_override_and_profile_gate_ratio_and_flip_extra_drive_estimate_and_unlock()
    {
        var profile = new PrinterProfile { SpeedManualA = 2, SpeedManualB = 1, GateRatio = 0.5, FlipReadySec = 3 };
        var timing = ManualDuplexTimingPolicy.Resolve(profile, 4);
        Assert.Equal("profile-manual-override", timing.Source);
        Assert.Equal(6.0, timing.EstimateSeconds, 3); // 2 + 1×4
        Assert.Equal(0.5, timing.GateRatio!.Value, 3);
        Assert.Equal(3.0, timing.GateExtra, 3);
        Assert.Equal(6.0, ManualDuplexTimingPolicy.GateAt(profile, 4), 3); // 6×0.5 + 3
        Assert.Equal(2.0 + 1.0, timing.FitA + timing.FitB, 3);
    }

    [Fact]
    public void Two_or_more_sheet_counts_least_squares_fit_samples_and_clamps_gate_fields()
    {
        var profile = new PrinterProfile
        {
            SpeedSamples = new List<List<double>> { new() { 10, 40 }, new() { 20, 70 } },
            GateRatio = 0.25,
            FlipReadySec = 2,
        };
        var timing = ManualDuplexTimingPolicy.Resolve(profile, 10);
        Assert.Equal("profile-samples", timing.Source);
        Assert.Equal(10.0, timing.FitA, 3);
        Assert.Equal(3.0, timing.FitB, 3);
        Assert.Equal(40.0, timing.EstimateSeconds, 3);
        Assert.Equal(12.0, ManualDuplexTimingPolicy.GateAt(profile, 10), 3); // 40×0.25 + 2
        var clamped = new PrinterProfile { SpeedSamples = profile.SpeedSamples, GateRatio = 9, FlipReadySec = -5 };
        Assert.Equal(1.0, ManualDuplexTimingPolicy.Resolve(clamped, 10).GateRatio!.Value, 3);
        Assert.Equal(0.0, ManualDuplexTimingPolicy.Resolve(clamped, 10).GateExtra, 3);
    }

    [Fact]
    public void Implausible_fast_samples_are_dropped_and_single_sheet_count_uses_default_startup_and_median_slope()
    {
        var implausible = new PrinterProfile { SpeedSamples = new List<List<double>> { new() { 16, 2.1 }, new() { 1, 1.5 } } };
        Assert.Equal(0.0, ManualDuplexTimingPolicy.Resolve(implausible, 10).EstimateSeconds); // 全部丢弃 → 无样本回退 0

        var singleCount = new PrinterProfile { SpeedSamples = new List<List<double>> { new() { 10, 40 }, new() { 10, 50 }, new() { 10, 45 } } };
        var timing = ManualDuplexTimingPolicy.Resolve(singleCount, 10);
        Assert.Equal(8.0, timing.FitA, 3);
        Assert.Equal(3.7, timing.FitB, 3); // 中位数 45：(45-8)/10
        Assert.Equal(45.0, timing.EstimateSeconds, 3);
        Assert.Equal(0.5, timing.GateRatio!.Value, 3); // profile 默认
        Assert.Equal(0.0, timing.GateExtra, 3);
    }
}
