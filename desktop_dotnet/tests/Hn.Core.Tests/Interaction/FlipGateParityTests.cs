using System.Text.Json;
using Hn.Core.Interaction;

namespace Hn.Core.Tests.Interaction;

/// <summary>
/// 全量吃 <c>other/tests/fixtures/parity/flip_gates.json</c>（522 条，不抽样）。
///
/// 真值来源是 Python 的 <c>gui.ManualDuplexDialog.flip_gate_at / _pass2_gate_at /
/// _pass2_gate_wait / _prev2_confirm_gate</c>；这一份夹具让「放行比例」六个版本的
/// 边界（预估/比例/翻页准备/超时钳制/已用秒数）在 C# 侧逐条对齐。
/// </summary>
public sealed class FlipGateParityTests
{
    private const double Tolerance = 1e-9;

    [Fact]
    public void FlipGate_matches_python_oracle()
    {
        using var doc = ParityFixture.Load("flip_gates.json");
        var cases = doc.RootElement.GetProperty("cases").EnumerateArray().ToList();
        Assert.True(cases.Count >= 500, $"flip_gates 用例太少：{cases.Count}");

        foreach (var c in cases)
        {
            var id = c.GetProperty("id").GetString() ?? "?";
            var input = c.GetProperty("input");
            var expected = c.GetProperty("expected");

            var estimate = input.GetProperty("estimate").GetDouble();
            var ratio = input.TryGetProperty("ratio", out var ratioEl) && ratioEl.ValueKind != JsonValueKind.Null
                ? ratioEl.GetDouble()
                : (double?)null;
            var extra = input.GetProperty("extra").GetDouble();
            var timeout = input.GetProperty("flipTimeout").GetInt32();
            var seen = input.GetProperty("seenSeconds").GetDouble();
            var deadline = input.TryGetProperty("prevDeadline", out var dlEl) && dlEl.ValueKind != JsonValueKind.Null
                ? dlEl.GetDouble()
                : (double?)null;

            var gate = FlipGate.Compute(estimate, ratio, extra);
            var effective = FlipGate.Effective(gate, timeout);
            var wait = FlipGate.Wait(effective, seen);

            AssertNear(id, "gate", expected.GetProperty("gate").GetDouble(), gate);
            AssertNear(id, "effectiveGate", expected.GetProperty("effectiveGate").GetDouble(), effective);
            AssertNear(id, "wait", expected.GetProperty("wait").GetDouble(), wait);

            var prev2Expected = expected.GetProperty("prev2Gate");
            if (deadline is { } d)
            {
                var prev2 = FlipGate.Prev2ConfirmGate(estimate, ratio, d);
                AssertNear(id, "prev2Gate", prev2Expected.GetDouble(), prev2);
            }
            else
            {
                Assert.Equal(JsonValueKind.Null, prev2Expected.ValueKind);
            }
        }
    }

    private static void AssertNear(string id, string name, double expected, double actual)
    {
        var delta = Math.Abs(expected - actual);
        Assert.True(
            delta <= Tolerance,
            $"[{id}] {name} 不等：actual={actual:R} expected={expected:R} delta={delta:R}");
    }
}
