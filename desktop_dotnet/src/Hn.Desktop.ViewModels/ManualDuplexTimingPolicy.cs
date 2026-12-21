using Hn.Persistence;
using Hn.Printing;

namespace Hn.Desktop.ViewModels;

/// <summary>
/// 手动双面闸门参数解析（对齐 Python PrinterProfile.estimate_first_pass / gate_unlock_seconds）：
///   · 按打印队列名从 PrinterProfileStore 读取档案；无档案/档案无任何可用速度样本且无 manual speed 覆盖 → Estimate=0,
///     GateRatio=null, GateExtra=0（不设闸门，按钮当刻可点）；
///   · 有样本/手动覆盖：两参数线性模型（启动 a + 每张 b × 张数）；样本物理可信度下限同 Python
///     speed_sample_plausible（首张 ≥2s，其后每张 ≥0.8s）、至少两种张数才能最小二乘拟合；只有一种张数且非 1 张时
///     用中位数求斜率（a 用默认 8s）；manual speed_manual_a/b >0 覆盖对应分量；默认 a=8s,b=3.5s；结果钳制 a∈[0,120], b∈[0.2,60]；
///   · GateRatio=档案 gate_ratio（夹到 [0,1]，坏值→0.5）；GateExtra=flip_ready_sec（≥0，坏值→0）；
///   · 实际闸门时刻仍由 Hn.Core.Interaction.FlipGate.Compute(estimate, ratio, extra) 统一计算；到点只让
///     ManualDuplexSession.ContinueEnabled 变 true，绝不自动发第 2 趟。
/// </summary>
public static class ManualDuplexTimingPolicy
{
    public const double DefaultStartupSeconds = 8.0;
    public const double DefaultPerSheetSeconds = 3.5;
    public const double MinFirstSampleSeconds = 2.0;
    public const double MinPerSheetSampleSeconds = 0.8;

    public sealed record Timing(double EstimateSeconds, double? GateRatio, double GateExtra, string Source, double FitA, double FitB);

    public static Timing Resolve(PrinterProfile? profile, int sheets)
    {
        if (profile is null) return new Timing(0.0, null, 0.0, "no-profile", 0.0, 0.0);
        var usable = UsableSamples(profile.SpeedSamples);
        var manualA = profile.SpeedManualA > 0 ? profile.SpeedManualA : 0.0;
        var manualB = profile.SpeedManualB > 0 ? profile.SpeedManualB : 0.0;
        if (usable.Count == 0 && manualA <= 0 && manualB <= 0)
        {
            return new Timing(0.0, null, 0.0, "no-samples", 0.0, 0.0);
        }

        var (a, b) = Fit(usable);
        if (manualA > 0) a = manualA;
        if (manualB > 0) b = manualB;
        var estimate = Math.Round(Math.Max(1.0, a + b * Math.Max(0, sheets)), 1, MidpointRounding.AwayFromZero);
        var ratioValue = double.IsNaN(profile.GateRatio) ? 0.5 : Math.Clamp(profile.GateRatio, 0.0, 1.0);
        var extra = double.IsNaN(profile.FlipReadySec) ? 0.0 : Math.Max(0.0, profile.FlipReadySec);
        var source = manualA > 0 || manualB > 0 ? "profile-manual-override" : "profile-samples";
        return new Timing(estimate, ratioValue, extra, source, a, b);
    }

    public static double GateAt(PrinterProfile? profile, int sheets) =>
        Hn.Core.Interaction.FlipGate.Compute(Resolve(profile, sheets).EstimateSeconds, Resolve(profile, sheets).GateRatio, Resolve(profile, sheets).GateExtra);

    private static List<(int Sheets, double Seconds)> UsableSamples(IReadOnlyList<List<double>>? samples)
    {
        var result = new List<(int, double)>();
        if (samples is null) return result;
        foreach (var row in samples)
        {
            if (row is null || row.Count < 2) continue;
            var n = row[0];
            var t = row[1];
            if (!double.IsFinite(n) || !double.IsFinite(t)) continue;
            var sheets = (int)n;
            if (sheets < 1 || t <= 0.5 || t > 3600) continue;
            if (t < MinFirstSampleSeconds + MinPerSheetSampleSeconds * (sheets - 1)) continue;
            result.Add((sheets, t));
        }

        return result;
    }

    private static (double A, double B) Fit(List<(int Sheets, double Seconds)> points)
    {
        double a = DefaultStartupSeconds, b = DefaultPerSheetSeconds;
        if (points.Count == 0) return (a, b);
        var counts = points.Select(p => p.Sheets).Distinct().ToList();
        if (counts.Count >= 2)
        {
            var k = (double)points.Count;
            var sx = points.Sum(p => (double)p.Sheets);
            var sy = points.Sum(p => p.Seconds);
            var sxx = points.Sum(p => (double)p.Sheets * p.Sheets);
            var sxy = points.Sum(p => p.Sheets * p.Seconds);
            var den = k * sxx - sx * sx;
            if (Math.Abs(den) > 1e-9)
            {
                b = (k * sxy - sx * sy) / den;
                a = (sy - b * sx) / k;
            }
        }
        else if (counts.Count == 1 && counts[0] != 1)
        {
            var n0 = (double)counts[0];
            var sorted = points.Select(p => p.Seconds).OrderBy(t => t).ToList();
            var med = sorted[sorted.Count / 2];
            b = (med - DefaultStartupSeconds) / Math.Max(1.0, n0);
        }

        a = double.IsNaN(a) || double.IsInfinity(a) ? DefaultStartupSeconds : Math.Clamp(a, 0.0, 120.0);
        b = double.IsNaN(b) || double.IsInfinity(b) ? DefaultPerSheetSeconds : Math.Clamp(b, 0.2, 60.0);
        return (a, b);
    }
}
