using System.IO;
using System.Text.Json;
using Hn.Desktop.Diagnostics;
using Hn.Desktop.Engine;
using Hn.Printing.ShadowRun;

namespace Hn.Desktop.Tests;

/// <summary>P1-04：影子录单与现有 dry-run 清单逐字段一致（固定混合 3 页夹具 + 多份/双趟/旋转）。</summary>
public class ShadowRunComparisonTests
{
    private static string Fixture(string name) => Path.Combine(AppContext.BaseDirectory, "Fixtures", name);

    [Fact]
    public async Task Shadow_manifest_matches_dry_run_manifest_field_by_field_with_zero_differences()
    {
        var fixture = Fixture("mixed_sizes.pdf");
        var root = Path.Combine(Path.GetTempPath(), "hn-shadow-compare-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            using var gateway = EngineGateway.CreateDefault();
            var dry = await DryRunCommand.ExecuteAsync(
                gateway, fixture, Path.Combine(root, "dry"), pageRange: "", copies: 2,
                first: "odd", reverseSecond: true, secondRotate180: true, dpi: 100);
            var shadow = ShadowRunCommand.Execute(
                fixture, Path.Combine(root, "shadow"), pageRange: "", copies: 2,
                first: "odd", reverseSecond: true, secondRotate180: true, dpi: 100, modeText: "manual");

            Assert.Equal(dry.PageCount, shadow.PageCount);
            Assert.Equal(dry.Pages, shadow.Pages);
            Assert.Equal(dry.Copies, shadow.Copies);
            Assert.Equal(dry.First, shadow.First);
            Assert.Equal(dry.ReverseSecond, shadow.ReverseSecond);
            Assert.Equal(dry.SheetCount, shadow.SheetCount);
            Assert.Equal(dry.BlankSlotsFirst, shadow.BlankSlotsFirst);
            Assert.Equal(dry.BlankSlotsSecond, shadow.BlankSlotsSecond);
            Assert.Equal(dry.Notes, shadow.Notes);
            Assert.Equal(dry.RenderedFiles, shadow.RenderedFiles);
            Assert.Equal(dry.Slots.Count, shadow.Slots.Count);
            Assert.False(shadow.PrintAttempted);
            Assert.False(dry.PrintAttempted);
            Assert.Equal("record-only", shadow.Backend);

            var differences = new List<string>();
            for (var i = 0; i < dry.Slots.Count; i++)
            {
                var a = dry.Slots[i];
                var b = shadow.Slots[i];
                if (a.Pass != b.Pass) differences.Add($"slot[{i}].pass {a.Pass}≠{b.Pass}");
                if (a.Index != b.Index) differences.Add($"slot[{i}].index {a.Index}≠{b.Index}");
                if (a.Sheet != b.Sheet) differences.Add($"slot[{i}].sheet {a.Sheet}≠{b.Sheet}");
                if (a.Page != b.Page) differences.Add($"slot[{i}].page {a.Page}≠{b.Page}");
                if (a.Rotated != b.Rotated) differences.Add($"slot[{i}].rotated {a.Rotated}≠{b.Rotated}");
                if (a.PixelWidth != b.PixelWidth) differences.Add($"slot[{i}].width {a.PixelWidth}≠{b.PixelWidth}");
                if (a.PixelHeight != b.PixelHeight) differences.Add($"slot[{i}].height {a.PixelHeight}≠{b.PixelHeight}");
                if ((a.Page is null) != (b.Page is null)) differences.Add($"slot[{i}].blank 判定不一致");
                if (a.Page is not null && b.Page is not null)
                {
                    if (b.Sha256 is not { Length: 64 }) differences.Add($"slot[{i}] 缺少渲染 SHA");
                    if (b.CoverageMilli is null) differences.Add($"slot[{i}] 缺少覆盖率");
                }
                else if (b.Sha256 is not null || b.CoverageMilli is not null)
                {
                    differences.Add($"slot[{i}] 空白占位不应有渲染度量");
                }
            }

            Assert.Empty(differences);
            // 两趟共 6 个非空槽（3 页 × 2 份），空白占位 2 个；渲染页度量按 3 个源页去重
            Assert.Equal(6, dry.RenderedFiles);
            Assert.Equal(2, dry.Slots.Count(s => s.Page is null));
            Assert.Equal(3, shadow.UniquePagesRendered);
            Assert.Equal(3, shadow.Slots.Where(s => s.Page != null).Select(s => s.Sha256).Distinct().Count());
            Assert.Equal(12, shadow.Events.Count);
            Assert.Equal(8, shadow.Events.Count(e => e.Kind == Hn.Printing.PrintRecordKind.PrintPage));
            Assert.Equal(1, shadow.Events.Count(e => e.Kind == Hn.Printing.PrintRecordKind.BeginJob));
            Assert.Equal(1, shadow.Events.Count(e => e.Kind == Hn.Printing.PrintRecordKind.EndJob));
            Assert.Equal(0, shadow.Events.Count(e => e.Kind == Hn.Printing.PrintRecordKind.WaitDrained));

            var manifestText = File.ReadAllText(Path.Combine(root, "shadow", "manifest.json"));
            Assert.Contains("\"printAttempted\": false", manifestText);
            Assert.Contains("\"sha256\"", manifestText);
            Assert.Contains("\"coverageMilli\"", manifestText);
            var eventLines = File.ReadAllLines(Path.Combine(root, "shadow", "record-events.ndjson"));
            Assert.Equal(shadow.Events.Count, eventLines.Length);
            using var parsed = JsonDocument.Parse(manifestText);
            Assert.Equal("record-only", parsed.RootElement.GetProperty("backend").GetString());
            Assert.False(parsed.RootElement.GetProperty("printAttempted").GetBoolean());
            Assert.Equal(12, parsed.RootElement.GetProperty("events").GetArrayLength());
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Shadow_even_first_no_reverse_matches_dry_run_and_auto_mode_handles_large_range()
    {
        var fixture = Fixture("mixed_sizes.pdf");
        var root = Path.Combine(Path.GetTempPath(), "hn-shadow-compare-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            using var gateway = EngineGateway.CreateDefault();
            var dry = await DryRunCommand.ExecuteAsync(
                gateway, fixture, Path.Combine(root, "dry"), pageRange: "1-3", copies: 1,
                first: "even", reverseSecond: false, secondRotate180: false, dpi: 72);
            var shadow = ShadowRunCommand.Execute(
                fixture, Path.Combine(root, "shadow"), pageRange: "1-3", copies: 1,
                first: "even", reverseSecond: false, secondRotate180: false, dpi: 72, modeText: "manual");
            Assert.Equal(
                dry.Slots.Select(s => (s.Pass, s.Index, s.Sheet, s.Page, s.Rotated, s.PixelWidth, s.PixelHeight)),
                shadow.Slots.Select(s => (s.Pass, s.Index, s.Sheet, s.Page, s.Rotated, s.PixelWidth, s.PixelHeight)));
            Assert.Equal(dry.SheetCount, shadow.SheetCount);
            Assert.Equal(dry.BlankSlotsFirst, shadow.BlankSlotsFirst);
            Assert.Equal(dry.BlankSlotsSecond, shadow.BlankSlotsSecond);

            // auto 模式（单趟自动双面）允许分块：3 页 @ 600dpi 阈值 2/块 2 自动切块
            var auto = RecordOnlyShadowRunner.Run(new ShadowRunOptions
            {
                PdfPath = fixture,
                Pages = new[] { 1, 2, 3 },
                Copies = 1,
                Dpi = 72,
                Mode = ShadowPrintMode.AutoDuplex,
                ChunkSides = 2,
                ChunkThreshold = 2,
            });
            Assert.Equal(2, auto.Chunks.Count);
            Assert.Equal(3, auto.Slots.Count);
            Assert.Equal(1, auto.Events.Count(e => e.Kind == Hn.Printing.PrintRecordKind.WaitDrained));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Shadow_matches_dry_run_on_generated_1_7_31_page_fixtures()
    {
        using var fixtures = PdfFixtures.Create();
        var root = Path.Combine(Path.GetTempPath(), "hn-shadow-counts-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            using var gateway = EngineGateway.CreateDefault();
            foreach (var (label, path, expectedPages) in new[]
                     {
                         ("one", fixtures.OnePagePath, 1),
                         ("seven", fixtures.SevenPagePath, 7),
                         ("thirtyone", fixtures.ThirtyOnePagePath, 31),
                     })
            {
                var dry = await DryRunCommand.ExecuteAsync(
                    gateway, path, Path.Combine(root, label + "-dry"), pageRange: "", copies: 2,
                    first: "even", reverseSecond: true, secondRotate180: false, dpi: 50);
                var shadow = ShadowRunCommand.Execute(
                    path, Path.Combine(root, label + "-shadow"), pageRange: "", copies: 2,
                    first: "even", reverseSecond: true, secondRotate180: false, dpi: 50, modeText: "manual");
                Assert.Equal(expectedPages, dry.PageCount);
                Assert.Equal(expectedPages, shadow.PageCount);
                Assert.Equal(dry.Copies, shadow.Copies);
                Assert.Equal(dry.First, shadow.First);
                Assert.Equal(dry.ReverseSecond, shadow.ReverseSecond);
                Assert.Equal(dry.SheetCount, shadow.SheetCount);
                Assert.Equal(dry.BlankSlotsFirst, shadow.BlankSlotsFirst);
                Assert.Equal(dry.BlankSlotsSecond, shadow.BlankSlotsSecond);
                Assert.Equal(dry.RenderedFiles, shadow.RenderedFiles);
                Assert.Equal(dry.Notes, shadow.Notes);
                Assert.False(shadow.PrintAttempted);
                Assert.Equal(
                    dry.Slots.Select(s => (s.Pass, s.Index, s.Sheet, s.Page, s.Rotated, s.PixelWidth, s.PixelHeight)).ToArray(),
                    shadow.Slots.Select(s => (s.Pass, s.Index, s.Sheet, s.Page, s.Rotated, s.PixelWidth, s.PixelHeight)).ToArray());
                Assert.NotEmpty(shadow.Slots);
                if (expectedPages == 1)
                {
                    // 1 页夹具同样必须与 dry-run 的槽位/空白策略逐项一致（硬闸门由 CapabilityResolver 单测覆盖）。
                    Assert.Equal(dry.Slots.Count, shadow.Slots.Count);
                }
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Shadow_auto_duplex_100_pages_splits_chunks_drains_between_and_keeps_page_order()
    {
        var fixture = Fixture("hundred_pages.pdf");
        var manifest = RecordOnlyShadowRunner.Run(new ShadowRunOptions
        {
            PdfPath = fixture,
            Copies = 1,
            Dpi = 36,
            Mode = ShadowPrintMode.AutoDuplex,
            ChunkSides = 40,
            ChunkThreshold = 60,
            DrainTimeoutSeconds = 5,
        });
        Assert.Equal(100, manifest.PageCount);
        Assert.Equal(100, manifest.Slots.Count);
        Assert.Equal(Enumerable.Range(1, 100).Cast<int?>(), manifest.Slots.Select(s => s.Page));
        Assert.Equal(3, manifest.Chunks.Count);
        Assert.Equal((0, 40), (manifest.Chunks[0].StartSide, manifest.Chunks[0].EndSide));
        Assert.Equal((40, 80), (manifest.Chunks[1].StartSide, manifest.Chunks[1].EndSide));
        Assert.Equal((80, 100), (manifest.Chunks[2].StartSide, manifest.Chunks[2].EndSide));
        Assert.Equal(2, manifest.Events.Count(e => e.Kind == Hn.Printing.PrintRecordKind.WaitDrained));
        Assert.Equal(100, manifest.Events.Count(e => e.Kind == Hn.Printing.PrintRecordKind.PrintPage));
        Assert.Equal(3, manifest.Events.Count(e => e.Kind == Hn.Printing.PrintRecordKind.BeginChunk));
        Assert.Equal(3, manifest.Events.Count(e => e.Kind == Hn.Printing.PrintRecordKind.EndChunk));
        Assert.Equal(1, manifest.Events.Count(e => e.Kind == Hn.Printing.PrintRecordKind.BeginJob));
        Assert.Equal(1, manifest.Events.Count(e => e.Kind == Hn.Printing.PrintRecordKind.EndJob));
        Assert.Equal(100, manifest.UniquePagesRendered);
        Assert.Equal(100, manifest.RenderedFiles);
        Assert.False(manifest.PrintAttempted);
        Assert.Equal("record-only", manifest.Backend);
    }

    [Fact]
    public async Task Shadow_and_dry_run_reject_2001_page_document_with_TOO_MANY_PAGES()
    {
        var root = Path.Combine(Path.GetTempPath(), "hn-shadow-2001-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var pdf = Path.Combine(root, "many-2001.pdf");
            File.WriteAllBytes(pdf, PdfFixtures.BuildMinimalPdf(2001, new[] { 1000 }));
            using var gateway = EngineGateway.CreateDefault();
            var dryEx = await Assert.ThrowsAsync<InvalidOperationException>(() => DryRunCommand.ExecuteAsync(
                gateway, pdf, Path.Combine(root, "dry"), pageRange: "1,1000,2001", copies: 1,
                first: "odd", reverseSecond: true, secondRotate180: true, dpi: 72));
            Assert.Contains("TOO_MANY_PAGES", dryEx.Message);
            Assert.Contains("2001", dryEx.Message);
            var shadowEx = Assert.Throws<InvalidOperationException>(() => ShadowRunCommand.Execute(
                pdf, Path.Combine(root, "shadow"), pageRange: "1,1000,2001", copies: 1,
                first: "odd", reverseSecond: true, secondRotate180: true, dpi: 72, modeText: "manual"));
            Assert.Contains("TOO_MANY_PAGES", shadowEx.Message);
            Assert.Contains("2001", shadowEx.Message);
            Assert.False(File.Exists(Path.Combine(root, "dry", "manifest.json")));
            Assert.False(File.Exists(Path.Combine(root, "shadow", "manifest.json")));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
