using Hn.Core.Duplex;

namespace Hn.Core.Tests.Duplex;

/// <summary>
/// 逐条吃 other/tests/fixtures/parity/duplex_plans.json（586 条），一条不跳过、不抽样。
/// 两种 input 形态各一个 Theory：files（582 条）与 fromPages（4 条）。
/// </summary>
public class DuplexPlansTests
{
    public static IEnumerable<object[]> FilesCaseIds => DuplexFixtureData.FilesCaseIds;

    public static IEnumerable<object[]> FromPagesCaseIds => DuplexFixtureData.FromPagesCaseIds;

    [Theory]
    [MemberData(nameof(FilesCaseIds))]
    public void PlanPasses_files_form(string caseId)
    {
        var testCase = DuplexFixtureData.GetPlanCase(caseId);
        var files = testCase.Files!;
        Assert.NotNull(files);
        var filePlans = files
            .Select(f => new FilePlan(f.Label, f.Pages, f.Duplex, f.SecondRotate))
            .ToList();

        var plan = ManualDuplexPlanner.PlanPasses(
            filePlans,
            testCase.Copies,
            testCase.First,
            testCase.ReverseSecond,
            testCase.SecondRotate180);

        PlanAssertions.AssertPlan(caseId, testCase.Expected, plan);
    }

    [Theory]
    [MemberData(nameof(FromPagesCaseIds))]
    public void FilePlansForPages_then_PlanPasses_fromPages_form(string caseId)
    {
        var testCase = DuplexFixtureData.GetPlanCase(caseId);
        var input = testCase.FromPages!;
        Assert.NotNull(input);

        var filePlans = ManualDuplexPlanner.FilePlansForPages(
            input.Label,
            input.Pages,
            input.Duplex,
            input.SimplexPages,
            input.SecondRotate);
        PlanAssertions.AssertFilePlans(caseId, testCase.Expected.FilePlans, filePlans);

        var plan = ManualDuplexPlanner.PlanPasses(filePlans);
        PlanAssertions.AssertPlan(caseId, testCase.Expected, plan);
    }

    [Fact]
    public void Fixture_covers_all_586_plan_cases()
    {
        Assert.Equal(586, DuplexFixtureData.PlanCaseCount);
        Assert.Equal(582, DuplexFixtureData.FilesCaseIds.Count());
        Assert.Equal(4, DuplexFixtureData.FromPagesCaseIds.Count());
    }
}
