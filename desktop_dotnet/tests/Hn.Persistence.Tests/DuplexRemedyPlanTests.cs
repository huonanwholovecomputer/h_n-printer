using System.Text.Json;
using Hn.Core.Duplex;

namespace Hn.Persistence.Tests;

public class DuplexRemedyPlanTests
{
    [Fact]
    public void BuildPlan_matches_python_oracle_for_all_fixture_cases()
    {
        var path = DuplexRemedyTestSupport.FixturePath("python_build_plan_oracle.json");
        Assert.True(File.Exists(path), path);
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        var cases = doc.RootElement.GetProperty("cases");
        Assert.Equal(10, cases.GetArrayLength());
        Assert.Equal("duplex_remedy_build_plan_oracle", doc.RootElement.GetProperty("kind").GetString());

        foreach (var item in cases.EnumerateArray())
        {
            var name = item.GetProperty("name").GetString()!;
            var recordElement = item.GetProperty("record");
            var record = DuplexRemedyLedger.ParseRecord(recordElement, DuplexRemedyTestSupport.FixedNow);
            Assert.True(record is not null, name + ": ParseRecord 返回 null");
            var result = DuplexRemedyLedger.BuildPlan(record);
            Assert.True(result.Success, name + ": " + result.Error);
            Assert.Null(result.Error);
            var plan = result.Plan;
            Assert.NotNull(plan);
            Assert.Equal(1, plan.Copies);

            var expected = item.GetProperty("expected");
            Assert.Equal(expected.GetProperty("sheetCount").GetInt32(), plan.SheetCount);
            Assert.Equal(expected.GetProperty("totalSides").GetInt32(), plan.TotalSides);
            Assert.Equal(
                DuplexRemedyTestSupport.NullableInts(expected.GetProperty("firstPassPages")).ToArray(),
                plan.PassPages(1).ToArray());
            Assert.Equal(
                DuplexRemedyTestSupport.NullableInts(expected.GetProperty("secondPassPages")).ToArray(),
                plan.PassPages(2).ToArray());
            Assert.Equal(
                DuplexRemedyTestSupport.Bools(expected.GetProperty("firstPassRotate")).ToArray(),
                plan.PassSlots(1).Select(s => s.Rotate).ToArray());
            Assert.Equal(
                DuplexRemedyTestSupport.Bools(expected.GetProperty("secondPassRotate")).ToArray(),
                plan.PassSlots(2).Select(s => s.Rotate).ToArray());
            AssertSlots(plan, 1, expected.GetProperty("firstPass"), name);
            AssertSlots(plan, 2, expected.GetProperty("secondPass"), name);

            if (name == "pass2_partial_same_plan")
            {
                Assert.Equal(DuplexRemedyLedger.StagePass2Partial, result.Stage);
                Assert.False(result.CanReprintSecondPassOnly);
            }
            else
            {
                Assert.Equal(DuplexRemedyLedger.StagePass1Done, result.Stage);
                Assert.True(result.CanReprintSecondPassOnly);
            }
        }
    }

    [Fact]
    public void BuildPlan_rejects_invalid_records_without_throwing()
    {
        var nullResult = DuplexRemedyLedger.BuildPlan(null);
        Assert.False(nullResult.Success);
        Assert.Null(nullResult.Plan);
        Assert.Equal("记录损坏", nullResult.Error);
        Assert.False(nullResult.CanReprintSecondPassOnly);

        var noPlans = DuplexRemedyTestSupport.RecordWithPlan();
        noPlans.FilePlans.Clear();
        var noPlansResult = DuplexRemedyLedger.BuildPlan(noPlans);
        Assert.False(noPlansResult.Success);
        Assert.Null(noPlansResult.Plan);
        Assert.NotNull(noPlansResult.Error);
        Assert.Contains("页序", noPlansResult.Error);

        var zeroPages = new DuplexRemedyRecord
        {
            Id = "zero-pages",
            FilePlans = new List<DuplexRemedyFilePlan>
            {
                new() { Label = "x", Pages = new List<int> { 0, -1 } },
            },
        };
        var zeroResult = DuplexRemedyLedger.BuildPlan(zeroPages);
        Assert.False(zeroResult.Success);
        Assert.Null(zeroResult.Plan);
        Assert.Contains("页序", zeroResult.Error);

        var badFirst = new DuplexRemedyRecord
        {
            Id = "bad-first",
            First = "sideways",
            FilePlans = new List<DuplexRemedyFilePlan>
            {
                DuplexRemedyTestSupport.Plan("a.pdf", new[] { 1, 2 }),
            },
        };
        var badFirstResult = DuplexRemedyLedger.BuildPlan(badFirst);
        Assert.False(badFirstResult.Success);
        Assert.Null(badFirstResult.Plan);
        Assert.NotNull(badFirstResult.Error);
        Assert.Contains("ArgumentException", badFirstResult.Error);

        var blankFirst = new DuplexRemedyRecord
        {
            Id = "blank-first",
            First = string.Empty,
            FilePlans = new List<DuplexRemedyFilePlan>
            {
                DuplexRemedyTestSupport.Plan("a.pdf", new[] { 1, 2 }),
            },
        };
        var blankFirstResult = DuplexRemedyLedger.BuildPlan(blankFirst);
        Assert.True(blankFirstResult.Success);
        Assert.NotNull(blankFirstResult.Plan);
        Assert.Equal(new int?[] { 1 }, blankFirstResult.Plan.PassPages(1).ToArray());

        var nullPlanList = new DuplexRemedyRecord { Id = "null-plans", FilePlans = null! };
        var nullPlansResult = DuplexRemedyLedger.BuildPlan(nullPlanList);
        Assert.False(nullPlansResult.Success);
        Assert.Null(nullPlansResult.Plan);

        var nullEntries = new DuplexRemedyRecord
        {
            Id = "null-entries",
            FilePlans = new List<DuplexRemedyFilePlan> { null! },
        };
        var nullEntriesResult = DuplexRemedyLedger.BuildPlan(nullEntries);
        Assert.False(nullEntriesResult.Success);
        Assert.Null(nullEntriesResult.Plan);

        var mixedNullEntries = new DuplexRemedyRecord
        {
            Id = "mixed-null-entries",
            FilePlans = new List<DuplexRemedyFilePlan>
            {
                DuplexRemedyTestSupport.Plan("a.pdf", new[] { 1, 2 }),
                null!,
            },
        };
        var mixedResult = DuplexRemedyLedger.BuildPlan(mixedNullEntries);
        Assert.False(mixedResult.Success);
        Assert.Null(mixedResult.Plan);
        Assert.Equal("记录的页序计划损坏", mixedResult.Error);
    }

    [Fact]
    public void BuildPlan_keeps_python_stage_semantics_for_pending_pass()
    {
        var plans = new[]
        {
            DuplexRemedyTestSupport.Plan("a.pdf", new[] { 1, 2, 3, 4 }, true, null),
            DuplexRemedyTestSupport.Plan("b.pdf", new[] { 5, 6 }, false, true),
        };
        var done = DuplexRemedyLedger.MakeRecord(
            stage: DuplexRemedyLedger.StagePass1Done,
            reason: "跳过",
            printer: "Fake Print",
            filePlans: plans,
            now: DuplexRemedyTestSupport.FixedNow);
        var partial = DuplexRemedyLedger.MakeRecord(
            stage: DuplexRemedyLedger.StagePass2Partial,
            reason: "第 2 趟打了一半卡纸",
            printer: "Fake Print",
            filePlans: plans,
            now: DuplexRemedyTestSupport.FixedNow);

        var doneResult = DuplexRemedyLedger.BuildPlan(done);
        var partialResult = DuplexRemedyLedger.BuildPlan(partial);
        Assert.True(doneResult.Success);
        Assert.True(partialResult.Success);
        Assert.NotNull(doneResult.Plan);
        Assert.NotNull(partialResult.Plan);
        Assert.Equal(DuplexRemedyLedger.StagePass1Done, doneResult.Stage);
        Assert.Equal(DuplexRemedyLedger.StagePass2Partial, partialResult.Stage);
        Assert.True(doneResult.CanReprintSecondPassOnly);
        Assert.False(partialResult.CanReprintSecondPassOnly);
        Assert.Equal(doneResult.Plan.PassPages(1).ToArray(), partialResult.Plan.PassPages(1).ToArray());
        Assert.Equal(doneResult.Plan.PassPages(2).ToArray(), partialResult.Plan.PassPages(2).ToArray());
        Assert.Equal(
            doneResult.Plan.PassSlots(2).Select(s => s.Rotate).ToArray(),
            partialResult.Plan.PassSlots(2).Select(s => s.Rotate).ToArray());
        Assert.Equal(doneResult.Plan.SheetCount, partialResult.Plan.SheetCount);
    }

    [Fact]
    public void BuildPlan_ignores_record_sheet_counts_and_copies()
    {
        var record = DuplexRemedyTestSupport.RecordWithPlan();
        record.SheetCount = 999;
        record.TotalSides = 123;
        record.Items.Add(new DuplexRemedyItem { Copies = 3 });
        var result = DuplexRemedyLedger.BuildPlan(record);
        Assert.True(result.Success);
        Assert.NotNull(result.Plan);
        Assert.Equal(2, result.Plan.SheetCount);
        Assert.Equal(4, result.Plan.TotalSides);
        Assert.Equal(1, result.Plan.Copies);
    }

    [Fact]
    public void Problems_reports_missing_pdf_and_invalid_plans_without_throwing()
    {
        using var temp = new DuplexRemedyTempDirectory();
        var pdf = Path.Combine(temp.Path, "half.pdf");
        File.WriteAllText(pdf, "pdf");
        var record = DuplexRemedyTestSupport.RecordWithPlan(pdf: pdf);
        Assert.Empty(DuplexRemedyLedger.Problems(record));
        Assert.True(DuplexRemedyLedger.PdfAvailable(record));

        File.Delete(pdf);
        var missingPdfProblems = DuplexRemedyLedger.Problems(record);
        Assert.Single(missingPdfProblems);
        Assert.Contains("PDF", missingPdfProblems[0]);
        Assert.False(DuplexRemedyLedger.PdfAvailable(record));

        var noPlans = DuplexRemedyTestSupport.MakeWithoutPlans(pdf);
        var noPlansProblems = DuplexRemedyLedger.Problems(noPlans);
        Assert.Contains(noPlansProblems, p => p.Contains("PDF", StringComparison.Ordinal));
        Assert.Contains(noPlansProblems, p => p.Contains("页序", StringComparison.Ordinal));

        var pdf2 = Path.Combine(temp.Path, "half2.pdf");
        File.WriteAllText(pdf2, "pdf");
        var badPlan = DuplexRemedyTestSupport.RecordWithPlan(pdf: pdf2);
        badPlan.First = "bogus";
        var badPlanProblems = DuplexRemedyLedger.Problems(badPlan);
        Assert.Contains(badPlanProblems, p => p.Contains("页序计划无法重建", StringComparison.Ordinal));
        Assert.DoesNotContain(badPlanProblems, p => p.Contains("PDF", StringComparison.Ordinal));

        var empty = DuplexRemedyTestSupport.MakeWithoutPlans(string.Empty);
        var emptyProblems = DuplexRemedyLedger.Problems(empty);
        Assert.Equal(2, emptyProblems.Count);
        Assert.Contains(emptyProblems, p => p.Contains("PDF", StringComparison.Ordinal));
        Assert.Contains(emptyProblems, p => p.Contains("页序", StringComparison.Ordinal));

        Assert.Equal(new[] { "记录损坏" }, DuplexRemedyLedger.Problems(null));
        Assert.False(DuplexRemedyLedger.PdfAvailable(null));
    }

    private static void AssertSlots(PrintPlan plan, int which, JsonElement expectedSlots, string caseName)
    {
        var actual = plan.PassSlots(which);
        var expected = expectedSlots.EnumerateArray().ToList();
        Assert.Equal(expected.Count, actual.Count);
        for (var i = 0; i < expected.Count; i++)
        {
            var expectedSlot = expected[i];
            var actualSlot = actual[i];
            Assert.True(
                expectedSlot.GetProperty("label").GetString() == actualSlot.Label,
                $"{caseName} pass{which}[{i}] label");
            var expectedPage = expectedSlot.GetProperty("page");
            var nullableExpectedPage = expectedPage.ValueKind == JsonValueKind.Null
                ? (int?)null
                : expectedPage.GetInt32();
            Assert.Equal(nullableExpectedPage, actualSlot.Page);
            Assert.Equal(expectedSlot.GetProperty("sheetIndex").GetInt32(), actualSlot.SheetIndex);
            Assert.Equal(expectedSlot.GetProperty("rotate").GetBoolean(), actualSlot.Rotate);
        }
    }
}
