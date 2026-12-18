using System.Text.Json;
using Hn.Core.Duplex;

namespace Hn.Persistence.Tests;

public class DuplexRemedyTextAndPathsTests
{
    [Fact]
    public void MakeRecord_and_file_plans_to_models_follow_python_shape()
    {
        var corePlans = new List<FilePlan>
        {
            new(string.Empty, new[] { 1, 2, 3 }, true, null),
            new("b.pdf", new[] { 4, 5 }, false, true),
        };
        var models = DuplexRemedyLedger.FilePlansToModels(corePlans);
        Assert.Equal(2, models.Count);
        Assert.Equal("文件", models[0].Label);
        Assert.Equal(new[] { 1, 2, 3 }, models[0].Pages);
        Assert.True(models[0].Duplex);
        Assert.Null(models[0].SecondRotate);
        Assert.Equal("b.pdf", models[1].Label);
        Assert.Equal(new[] { 4, 5 }, models[1].Pages);
        Assert.False(models[1].Duplex);
        Assert.True(models[1].SecondRotate);
        Assert.Empty(DuplexRemedyLedger.FilePlansToModels(null));

        var items = new List<DuplexRemedyItem>
        {
            new() { TabKey = "t1", OrderNumber = "HN-1" },
        };
        var record = DuplexRemedyLedger.MakeRecord(
            stage: "bad-stage",
            reason: "原因",
            printer: "P",
            paper: "A4",
            dpi: 600,
            scaleMode: "PERCENT",
            scalePercent: 999,
            rotateMode: "bad",
            rotate: true,
            first: "EVEN",
            reverseSecond: false,
            secondRotate180: false,
            landscapeFill: false,
            trayForeign: -3,
            sheetCount: -1,
            totalSides: -2,
            filePlans: models,
            items: items,
            pdf: "p.pdf",
            now: DuplexRemedyTestSupport.FixedNow);
        Assert.Equal(1, record.Version);
        Assert.Equal(string.Empty, record.Id);
        Assert.Equal("2026-12-18 10:00:00", record.CreatedAt);
        Assert.Equal("2026-12-18 10:00:00", record.UpdatedAt);
        Assert.Equal(DuplexRemedyLedger.StatePending, record.State);
        Assert.Equal(DuplexRemedyLedger.StagePass1Done, record.Stage);
        Assert.Equal("原因", record.Reason);
        Assert.Equal("P", record.Printer);
        Assert.Equal("A4", record.Paper);
        Assert.Equal(600, record.Dpi);
        Assert.Equal("percent", record.ScaleMode);
        Assert.Equal(400, record.ScalePercent);
        Assert.Equal(DuplexRemedyLedger.RotatePerFile, record.RotateMode);
        Assert.True(record.Rotate);
        Assert.Equal(DuplexRemedyLedger.FirstOdd, record.First);
        Assert.False(record.ReverseSecond);
        Assert.False(record.SecondRotate180);
        Assert.False(record.LandscapeFill);
        Assert.Equal(0, record.TrayForeign);
        Assert.Equal(0, record.SheetCount);
        Assert.Equal(0, record.TotalSides);
        Assert.Equal(2, record.FilePlans.Count);
        Assert.Single(record.Items);
        Assert.Equal("p.pdf", record.Pdf);
        Assert.Equal(0, record.Attempts);
        Assert.Equal(string.Empty, record.LastError);
        Assert.Empty(record.ExtensionData);
        Assert.True(DuplexRemedyLedger.BuildPlan(record).Success);

        var partial = DuplexRemedyLedger.MakeRecord(
            stage: DuplexRemedyLedger.StagePass2Partial,
            reason: string.Empty,
            printer: string.Empty,
            scaleMode: "fit",
            scalePercent: 5,
            rotateMode: DuplexRemedyLedger.RotateFixed,
            rotate: true,
            first: DuplexRemedyLedger.FirstEven,
            now: DuplexRemedyTestSupport.FixedNow);
        Assert.Equal(DuplexRemedyLedger.StagePass2Partial, partial.Stage);
        Assert.Equal(DuplexRemedyLedger.ScaleFit, partial.ScaleMode);
        Assert.Equal(10, partial.ScalePercent);
        Assert.Equal(DuplexRemedyLedger.RotateFixed, partial.RotateMode);
        Assert.True(partial.Rotate);
        Assert.Equal(DuplexRemedyLedger.FirstEven, partial.First);

        var actual = DuplexRemedyLedger.MakeRecord(
            stage: DuplexRemedyLedger.StagePass1Done,
            reason: string.Empty,
            printer: string.Empty,
            scaleMode: "actual",
            scalePercent: 150,
            now: DuplexRemedyTestSupport.FixedNow);
        Assert.Equal("actual", actual.ScaleMode);
        Assert.Equal(150, actual.ScalePercent);
        Assert.True(actual.ReverseSecond);
        Assert.True(actual.SecondRotate180);
        Assert.True(actual.LandscapeFill);
    }

    [Fact]
    public void NormalizeRecord_clamps_defaults_and_preserves_unknown_fields()
    {
        Assert.Null(DuplexRemedyLedger.NormalizeRecord(null));
        Assert.Null(DuplexRemedyLedger.NormalizeRecord(new DuplexRemedyRecord { Id = string.Empty }));

        var raw = new DuplexRemedyRecord
        {
            Id = "n1",
            State = "bad",
            Stage = "bad",
            ScaleMode = "PERCENT",
            ScalePercent = 999,
            RotateMode = "bad",
            First = "bad",
            TrayForeign = -5,
            SheetCount = -2,
            TotalSides = -3,
            Attempts = -4,
            FilePlans = new List<DuplexRemedyFilePlan>
            {
                new()
                {
                    Label = string.Empty,
                    Pages = new List<int> { 0, -1, 2 },
                    Duplex = false,
                    ExtensionData =
                    {
                        ["plan_extra"] = JsonDocument.Parse("{\"x\":\"计划\"}").RootElement.Clone(),
                    },
                },
            },
            Items = new List<DuplexRemedyItem>
            {
                new() { Copies = 0, Duplex = string.Empty },
            },
            ExtensionData =
            {
                ["record_extra"] = JsonDocument.Parse("{\"y\":\"记录\"}").RootElement.Clone(),
            },
        };
        var normalized = DuplexRemedyLedger.NormalizeRecord(raw, DuplexRemedyTestSupport.FixedNow);
        Assert.NotNull(normalized);
        Assert.Equal(1, normalized.Version);
        Assert.Equal("n1", normalized.Id);
        Assert.Equal("2026-12-18 10:00:00", normalized.CreatedAt);
        Assert.Equal("2026-12-18 10:00:00", normalized.UpdatedAt);
        Assert.Equal(DuplexRemedyLedger.StatePending, normalized.State);
        Assert.Equal(DuplexRemedyLedger.StagePass1Done, normalized.Stage);
        Assert.Equal("percent", normalized.ScaleMode);
        Assert.Equal(400, normalized.ScalePercent);
        Assert.Equal(DuplexRemedyLedger.RotatePerFile, normalized.RotateMode);
        Assert.Equal(DuplexRemedyLedger.FirstOdd, normalized.First);
        Assert.Equal(0, normalized.TrayForeign);
        Assert.Equal(0, normalized.SheetCount);
        Assert.Equal(0, normalized.TotalSides);
        Assert.Equal(0, normalized.Attempts);
        var plan = Assert.Single(normalized.FilePlans);
        Assert.Equal("文件", plan.Label);
        Assert.Equal(new[] { 2 }, plan.Pages);
        Assert.False(plan.Duplex);
        Assert.Equal("计划", plan.ExtensionData["plan_extra"].GetProperty("x").GetString());
        var item = Assert.Single(normalized.Items);
        Assert.Equal(1, item.Copies);
        Assert.Equal("off", item.Duplex);
        Assert.Equal("记录", normalized.ExtensionData["record_extra"].GetProperty("y").GetString());
    }

    [Fact]
    public void KeepPdf_copies_into_pdf_directory_and_sanitizes_id()
    {
        using var temp = new DuplexRemedyTempDirectory();
        var ledger = DuplexRemedyLedger.ForConfigDirectory(temp.Path, () => DuplexRemedyTestSupport.FixedNow);
        var pdfDirectory = DuplexRemedyLedger.PendingPdfDirectory(temp.Path);
        Assert.Equal(pdfDirectory, ledger.PdfDirectory);
        Assert.False(Directory.Exists(pdfDirectory));
        var source = DuplexRemedyTestSupport.WriteFakePdf(temp.Path, "src.pdf");
        var kept = ledger.KeepPdf(source, "20261218-100000-1234");
        Assert.Equal(Path.Combine(pdfDirectory, "20261218-100000-1234.pdf"), kept);
        Assert.True(File.Exists(kept));
        Assert.True(File.Exists(source));
        Assert.Equal(File.ReadAllBytes(source), File.ReadAllBytes(kept));
        Assert.Equal(string.Empty, ledger.KeepPdf(Path.Combine(temp.Path, "missing.pdf"), "rid"));

        var escaped = ledger.KeepPdf(source, "../evil/id");
        Assert.NotEqual(string.Empty, escaped);
        Assert.Equal(pdfDirectory, Path.GetDirectoryName(escaped));
        Assert.StartsWith(pdfDirectory + Path.DirectorySeparatorChar, escaped);
        Assert.False(Directory.Exists(Path.Combine(temp.Path, "evil")));

        var customDirectory = Path.Combine(temp.Path, "custom-pdf");
        Assert.False(Directory.Exists(customDirectory));
        var custom = DuplexRemedyLedger.KeepPdfTo(source, "x/y", customDirectory);
        Assert.True(Directory.Exists(customDirectory));
        Assert.Equal(customDirectory, Path.GetDirectoryName(custom));
        Assert.Equal(customDirectory, Path.GetDirectoryName(DuplexRemedyLedger.KeepPdfTo(source, "x", customDirectory)));

        Assert.Equal("record", DuplexRemedyLedger.SanitizeRecordId(null));
        Assert.Equal("record", DuplexRemedyLedger.SanitizeRecordId(".."));
        Assert.Equal("normal-id", DuplexRemedyLedger.SanitizeRecordId("normal-id"));
        var sanitized = DuplexRemedyLedger.SanitizeRecordId("a/b\\c:d");
        Assert.DoesNotContain("/", sanitized);
        Assert.DoesNotContain("\\", sanitized);
        Assert.DoesNotContain(":", sanitized);
        Assert.StartsWith("a_b_c_d", sanitized);

        Assert.True(DuplexRemedyLedger.DeletePdfFile(kept));
        Assert.False(File.Exists(kept));
        Assert.False(DuplexRemedyLedger.DeletePdfFile(kept));
        Assert.False(DuplexRemedyLedger.DeletePdfFile(null));
        Assert.False(DuplexRemedyLedger.DeletePdfFile(string.Empty));
    }

    [Fact]
    public void Describe_and_summary_match_python_operator_copy()
    {
        using var temp = new DuplexRemedyTempDirectory();
        var pdf = DuplexRemedyTestSupport.WriteFakePdf(temp.Path, "merged.pdf");
        var plans = new[]
        {
            DuplexRemedyTestSupport.Plan("a.pdf", new[] { 1, 2, 3, 4, 5 }),
            DuplexRemedyTestSupport.Plan("b.pdf", new[] { 6, 7, 8 }),
        };
        var items = new[]
        {
            new DuplexRemedyItem
            {
                Idx = 0,
                TabKey = "t1",
                TaskId = 1,
                OrderId = 2,
                OrderNumber = "HN20261110-0002",
                DisplayName = "论文.pdf",
                FilePath = "D:/x/论文.pdf",
                Copies = 1,
                Duplex = "on",
                PageCount = 5,
                IsAdminPrint = false,
            },
            new DuplexRemedyItem
            {
                Idx = 1,
                TabKey = "t2",
                OrderId = 2,
                OrderNumber = "HN20261110-0002",
                FilePath = "D:\\x\\图片.jpg",
            },
        };
        var record = DuplexRemedyLedger.MakeRecord(
            stage: DuplexRemedyLedger.StagePass1Done,
            reason: "翻纸未确认/被跳过（第 1 趟已打出，第 2 趟未打）",
            printer: "Fake Print",
            paper: "A4",
            sheetCount: 5,
            totalSides: 10,
            trayForeign: 2,
            filePlans: plans,
            items: items,
            pdf: pdf,
            now: DuplexRemedyTestSupport.FixedNow);
        var text = DuplexRemedyLedger.Describe(record);
        Assert.Contains("【第 1 趟已打 · 第 2 趟未打】2026-12-18 10:00:00", text);
        Assert.Contains("打印机：Fake Print", text);
        Assert.Contains("纸张：A4", text);
        Assert.Contains("缩放：调整为可打印区域大小", text);
        Assert.Contains("本批 5 张纸（出纸槽里当时还压着 2 张别的纸，不在本批里）", text);
        Assert.Contains("订单：HN20261110-0002", text);
        Assert.Contains("文件：论文.pdf、图片.jpg", text);
        Assert.Contains("第 1 趟已打页：1 3 5 6 8", text);
        Assert.Contains("第 2 趟应打页：空白 7 空白 4 2", text);
        Assert.Contains("原因：翻纸未确认/被跳过（第 1 趟已打出，第 2 趟未打）", text);
        Assert.Contains("1. 从出纸槽取出这批 5 张纸", text);
        Assert.Contains("下面那 2 张别动", text);
        Assert.Contains("2. 保持相同方向插入纸盘 2，让已打印面朝下。", text);
        Assert.Contains("3. 点「▶ 补打第 2 趟」", text);
        Assert.DoesNotContain("**", text);

        var summary = DuplexRemedyLedger.SummaryLine(record);
        Assert.DoesNotContain("\n", summary);
        Assert.Contains("HN20261110-0002", summary);
        Assert.Contains("张纸", summary);
        Assert.Contains("第 1 趟已打 · 第 2 趟未打", summary);
        Assert.DoesNotContain("**", summary);

        record.Stage = DuplexRemedyLedger.StagePass2Partial;
        record.Attempts = 2;
        record.LastError = "卡纸";
        var partial = DuplexRemedyLedger.Describe(record);
        Assert.Equal("第 2 趟打了一半失败", DuplexRemedyLedger.StageLabel(record));
        Assert.Contains("【第 2 趟打了一半失败】", partial);
        Assert.Contains("纸叠不能再用", partial);
        Assert.Contains("整单重打", partial);
        Assert.Contains("作废", partial);
        Assert.Contains("已尝试补救 2 次（最近一次：卡纸）", partial);
        Assert.Contains("第 2 趟打了一半失败", DuplexRemedyLedger.SummaryLine(record));
        Assert.DoesNotContain("**", partial);
    }

    [Fact]
    public void Text_helpers_dedupe_limit_and_format_pages()
    {
        var manyItems = Enumerable.Range(1, 5)
            .Select(i => new DuplexRemedyItem
            {
                DisplayName = $"f{i}.pdf",
                OrderNumber = i % 2 == 0 ? "O2" : "O1",
            })
            .ToList();
        var record = DuplexRemedyLedger.MakeRecord(
            stage: DuplexRemedyLedger.StagePass1Done,
            reason: string.Empty,
            printer: string.Empty,
            items: manyItems,
            now: DuplexRemedyTestSupport.FixedNow);
        Assert.Equal("f1.pdf、f2.pdf、f3.pdf、f4.pdf 等 5 个文件", DuplexRemedyLedger.FilesText(record));
        Assert.Equal("f1.pdf、f2.pdf 等 5 个文件", DuplexRemedyLedger.FilesText(record, 2));
        Assert.Equal("f1.pdf、f2.pdf、f3.pdf、f4.pdf、f5.pdf", DuplexRemedyLedger.FilesText(record, 10));
        Assert.Equal("O1、O2", DuplexRemedyLedger.OrderText(record));
        Assert.Equal("1 空白 3", DuplexRemedyLedger.FormatPages(new int?[] { 1, null, 3 }));
        Assert.Equal(string.Empty, DuplexRemedyLedger.FormatPages(null));
        Assert.Equal(string.Empty, DuplexRemedyLedger.FormatPages(Array.Empty<int?>()));
        Assert.Equal(string.Empty, DuplexRemedyLedger.FilesText(null));
        Assert.Equal(string.Empty, DuplexRemedyLedger.OrderText(null));
        Assert.Equal(string.Empty, DuplexRemedyLedger.SummaryLine(null));
        Assert.Equal("第 1 趟已打 · 第 2 趟未打", DuplexRemedyLedger.StageLabel(null));
    }

    [Fact]
    public void Describe_handles_damaged_record_without_throwing()
    {
        var weird = new DuplexRemedyRecord
        {
            Id = "broken",
            CreatedAt = "bad-time",
            SheetCount = 3,
            TrayForeign = -2,
            Pdf = "missing.pdf",
            FilePlans = null!,
        };
        var text = DuplexRemedyLedger.Describe(weird);
        Assert.Contains("页序重建失败", text);
        Assert.Contains("记录里没有页序计划", text);
        Assert.Contains("这条记录不能直接补打", text);
        Assert.Contains("PDF", text);
        Assert.Contains("本批 3 张纸", text);
        Assert.DoesNotContain("出纸槽里当时还压着", text);
        Assert.DoesNotContain("**", text);
        Assert.Equal("记录损坏", DuplexRemedyLedger.Describe(null));
    }
}
