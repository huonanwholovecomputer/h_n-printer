using Hn.Core.Duplex;

namespace Hn.Core.Tests.Duplex;

/// <summary>把实测计划与夹具 expected 做全序列比对；失败信息带 case id 与下标。</summary>
internal static class PlanAssertions
{
    public static void AssertPlan(string caseId, ExpectedPlan expected, PrintPlan actual)
    {
        AssertSheets(caseId, expected.Sheets, actual.Sheets);
        AssertSlots(caseId, "firstPass", expected.FirstPass, actual.FirstPass);
        AssertSlots(caseId, "secondPass", expected.SecondPass, actual.SecondPass);
        Assert.True(
            expected.SheetCount == actual.SheetCount,
            $"{caseId} sheetCount mismatch: expected {expected.SheetCount}, actual {actual.SheetCount}");
        Assert.True(
            expected.BlankSlotsFirst == actual.BlankSlotsFirst,
            $"{caseId} blankSlotsFirst mismatch: expected {expected.BlankSlotsFirst}, actual {actual.BlankSlotsFirst}");
        Assert.True(
            expected.BlankSlotsSecond == actual.BlankSlotsSecond,
            $"{caseId} blankSlotsSecond mismatch: expected {expected.BlankSlotsSecond}, actual {actual.BlankSlotsSecond}");
        Assert.True(
            expected.HasNotes == actual.Notes.Count > 0,
            $"{caseId} notes presence mismatch: expectedNonEmpty={expected.HasNotes}, "
            + $"actualCount={actual.Notes.Count}, actual=[{string.Join(" | ", actual.Notes)}]");
    }

    public static void AssertFilePlans(
        string caseId,
        IReadOnlyList<FixtureFilePlan> expected,
        IReadOnlyList<FilePlan> actual)
    {
        Assert.True(
            expected.Count == actual.Count,
            $"{caseId} filePlans count mismatch: expected {expected.Count}, actual {actual.Count}");
        for (var i = 0; i < expected.Count; i++)
        {
            var e = expected[i];
            var a = actual[i];
            Assert.True(
                e.Label == a.Label,
                $"{caseId} filePlans[{i}].label mismatch: expected '{e.Label}', actual '{a.Label}'");
            Assert.True(
                e.Pages.SequenceEqual(a.Pages),
                $"{caseId} filePlans[{i}].pages mismatch: expected [{string.Join(",", e.Pages)}], "
                + $"actual [{string.Join(",", a.Pages)}]");
            Assert.True(
                e.Duplex == a.Duplex,
                $"{caseId} filePlans[{i}].duplex mismatch: expected {e.Duplex}, actual {a.Duplex}");
            Assert.True(
                e.SecondRotate == a.SecondRotate,
                $"{caseId} filePlans[{i}].secondRotate mismatch: "
                + $"expected {(e.SecondRotate is null ? "null" : e.SecondRotate.ToString())}, "
                + $"actual {(a.SecondRotate is null ? "null" : a.SecondRotate.ToString())}");
        }
    }

    private static void AssertSheets(
        string caseId,
        IReadOnlyList<ExpectedSheet> expected,
        IReadOnlyList<Sheet> actual)
    {
        Assert.True(
            expected.Count == actual.Count,
            $"{caseId} sheets count mismatch: expected {expected.Count}, actual {actual.Count}");
        for (var i = 0; i < expected.Count; i++)
        {
            var e = expected[i];
            var a = actual[i];
            Assert.True(
                e.Label == a.Label && e.A == a.SideA && e.B == a.SideB && e.Rot == a.RotateSecond,
                $"{caseId} sheets[{i}] mismatch: expected ({e.Label}, a={Format(e.A)}, b={Format(e.B)}, rot={e.Rot}), "
                + $"actual ({a.Label}, a={Format(a.SideA)}, b={Format(a.SideB)}, rot={a.RotateSecond})");
        }
    }

    private static void AssertSlots(
        string caseId,
        string passName,
        IReadOnlyList<ExpectedSlot> expected,
        IReadOnlyList<PassSlot> actual)
    {
        Assert.True(
            expected.Count == actual.Count,
            $"{caseId} {passName} count mismatch: expected {expected.Count}, actual {actual.Count}");
        for (var i = 0; i < expected.Count; i++)
        {
            var e = expected[i];
            var a = actual[i];
            Assert.True(
                e.Label == a.Label && e.Page == a.Page && e.Sheet == a.SheetIndex && e.Rot == a.Rotate,
                $"{caseId} {passName}[{i}] mismatch: expected ({e.Label}, page={Format(e.Page)}, "
                + $"sheet={e.Sheet}, rot={e.Rot}), actual ({a.Label}, page={Format(a.Page)}, "
                + $"sheet={a.SheetIndex}, rot={a.Rotate})");
        }
    }

    private static string Format(int? value) => value is null ? "null" : value.Value.ToString();
}
