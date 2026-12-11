using Hn.Core.Duplex;

namespace Hn.Core.Tests.Duplex;

/// <summary>
/// 逐条吃 other/tests/fixtures/parity/sheet_counts.json（41 条）：
/// sheetCount 与 duplexSheets/singleSheets 三条口径都要对上。
/// </summary>
public class SheetCountsTests
{
    public static IEnumerable<object[]> SheetCountCaseIds => DuplexFixtureData.SheetCountCaseIds;

    [Theory]
    [MemberData(nameof(SheetCountCaseIds))]
    public void CountSheets_and_ChargeUnits_match_fixture(string caseId)
    {
        var testCase = DuplexFixtureData.GetSheetCountCase(caseId);

        var sheetCount = ManualDuplexPlanner.CountSheets(testCase.Pages, testCase.SimplexPages);
        var (duplexSheets, singleSheets) = ManualDuplexPlanner.ChargeUnits(testCase.Pages, testCase.SimplexPages);

        Assert.True(
            testCase.SheetCount == sheetCount,
            $"{caseId} sheetCount mismatch: expected {testCase.SheetCount}, actual {sheetCount}");
        Assert.True(
            testCase.DuplexSheets == duplexSheets,
            $"{caseId} duplexSheets mismatch: expected {testCase.DuplexSheets}, actual {duplexSheets}");
        Assert.True(
            testCase.SingleSheets == singleSheets,
            $"{caseId} singleSheets mismatch: expected {testCase.SingleSheets}, actual {singleSheets}");
        Assert.True(
            sheetCount == duplexSheets + singleSheets,
            $"{caseId} count vs charge mismatch: sheets {sheetCount}, "
            + $"duplex {duplexSheets} + single {singleSheets} = {duplexSheets + singleSheets}");
    }

    [Fact]
    public void Fixture_covers_all_41_sheet_count_cases()
    {
        Assert.Equal(41, DuplexFixtureData.SheetCountCaseCount);
    }
}
