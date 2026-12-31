using System.Text;
using Hn.Core.Printing;
using Hn.Raster;

namespace Hn.Raster.Tests;

/// <summary>N-up 矢量拼版（PDFium Form XObject）：页数/尺寸/选页/网格位置/矢量保真/缓存隔离/原子写。</summary>
public class NupPdfComposerTests
{
    private sealed record TestPage(int Width, int Height, string Text, int Rotate = 0);

    private static IReadOnlyList<TestPage> PortraitPages(int count, int width = 300, int height = 400) =>
        Enumerable.Range(1, count)
            .Select(i => new TestPage(width, height, $"PAGE-{i:D2}"))
            .ToList();

    /// <summary>手写最小合法 PDF（Helvetica 文本 + 红色/蓝色矩形 + 可选 /Rotate），避免测试依赖额外 PDF 包。</summary>
    private static string WriteTestPdf(string path, IReadOnlyList<TestPage> pages)
    {
        ArgumentNullException.ThrowIfNull(pages);
        if (pages.Count == 0) throw new ArgumentException("至少一页", nameof(pages));
        var objects = new List<string>();
        var kids = new List<string>();
        // 1 catalog, 2 pages, 3 font；每页两个对象：page = 4+2i, content = 5+2i。
        for (var i = 0; i < pages.Count; i++)
        {
            kids.Add($"{4 + i * 2} 0 R");
        }

        objects.Add("<< /Type /Catalog /Pages 2 0 R >>");
        objects.Add($"<< /Type /Pages /Kids [ {string.Join(" ", kids)} ] /Count {pages.Count} >>");
        objects.Add("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>");
        for (var i = 0; i < pages.Count; i++)
        {
            var page = pages[i];
            var content = string.Join("\n", new[]
            {
                "q",
                "1 0 0 rg",
                $"24 40 140 70 re f",
                "0 0 1 rg",
                $"24 120 40 30 re f",
                "Q",
                "BT",
                "/F1 18 Tf",
                $"24 {page.Height - 60} Td",
                $"({page.Text}) Tj",
                "ET",
            });
            var contentBytes = Encoding.ASCII.GetByteCount(content);
            var rotate = page.Rotate == 0 ? string.Empty : $" /Rotate {page.Rotate}";
            objects.Add(
                $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 {page.Width} {page.Height}] " +
                $"/Resources << /Font << /F1 3 0 R >> >> /Contents {5 + i * 2} 0 R{rotate} >>");
            objects.Add($"<< /Length {contentBytes} >>\nstream\n{content}\nendstream");
        }

        using var stream = new MemoryStream();
        void Write(string text)
        {
            var bytes = Encoding.Latin1.GetBytes(text);
            stream.Write(bytes, 0, bytes.Length);
        }

        Write("%PDF-1.4\n%\u00e2\u00e3\u00cf\u00d3\n");
        var offsets = new long[objects.Count + 1];
        for (var i = 0; i < objects.Count; i++)
        {
            offsets[i + 1] = stream.Position;
            Write($"{i + 1} 0 obj\n{objects[i]}\nendobj\n");
        }

        var xref = stream.Position;
        Write($"xref\n0 {objects.Count + 1}\n");
        Write("0000000000 65535 f \n");
        for (var i = 1; i <= objects.Count; i++)
        {
            Write($"{offsets[i]:D10} 00000 n \n");
        }

        Write($"trailer\n<< /Size {objects.Count + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        File.WriteAllBytes(path, stream.ToArray());
        return path;
    }

    private static string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hn_nup_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static long CountDarkPixels(PdfiumGrayDocument document, int pageIndex, int width, int height, int left, int top, int right, int bottom, int threshold = 245)
    {
        using var surface = new PdfiumGraySurface(width, height);
        document.RenderPage(pageIndex, surface, 0);
        long dark = 0;
        for (var y = Math.Max(0, top); y < Math.Min(height, bottom); y++)
        {
            for (var x = Math.Max(0, left); x < Math.Min(width, right); x++)
            {
                if (surface[x, y] < threshold) dark++;
            }
        }

        return dark;
    }

    [Fact]
    public void Four_up_preserves_vectors_text_page_count_size_and_grid_positions()
    {
        var dir = TempDir();
        try
        {
            var source = WriteTestPdf(Path.Combine(dir, "src.pdf"), PortraitPages(10));
            var output = Path.Combine(dir, "out-4up.pdf");
            var returned = NupPdfComposer.Compose(source, output, 4);

            Assert.Equal(Path.GetFullPath(output), returned);
            Assert.True(File.Exists(output));
            using var doc = new PdfiumGrayDocument(output);
            Assert.Equal(3, doc.PageCount);
            var expectedPages = new[]
            {
                new[] { "PAGE-01", "PAGE-02", "PAGE-03", "PAGE-04" },
                new[] { "PAGE-05", "PAGE-06", "PAGE-07", "PAGE-08" },
                new[] { "PAGE-09", "PAGE-10" },
            };

            for (var i = 0; i < 3; i++)
            {
                Assert.True(doc.TryGetPageSize(i, out var w, out var h));
                Assert.Equal(300f, w, 2);
                Assert.Equal(400f, h, 2);
                var summary = doc.InspectObjects(i);
                Assert.Equal(expectedPages[i].Length, summary.FormCount);
                Assert.Equal(0, summary.ImageCount); // 真矢量：不是位图拼版
                Assert.True(summary.TextCount >= expectedPages[i].Length, $"第 {i} 页文本对象数 {summary.TextCount}");
                var text = doc.ExtractPageText(i);
                foreach (var token in expectedPages[i])
                {
                    Assert.Contains(token, text);
                }

                foreach (var other in new[] { "PAGE-01", "PAGE-05", "PAGE-09" }.Except(expectedPages[i]))
                {
                    Assert.DoesNotContain(other, text);
                }

                // 每页渲染非空。
                Assert.True(CountDarkPixels(doc, i, 300, 400, 0, 0, 300, 400) > 200);
            }

            // 网格位置：4 页在 2×2 四格内都有内容；第 3 页只有上排两格有内容，下排留白。
            // sheet 300×400, margin 12, gap 6 → cell 135×185；cell0=(12,12)-(147,197), cell1=(153,12)-(288,197)
            foreach (var (l, t, r, b) in new[] { (12, 12, 147, 197), (153, 12, 288, 197), (12, 203, 147, 388), (153, 203, 288, 388) })
            {
                Assert.True(CountDarkPixels(doc, 0, 300, 400, l, t, r, b) > 50, $"第 1 页格子 ({l},{t})-({r},{b}) 应有内容");
            }

            Assert.True(CountDarkPixels(doc, 2, 300, 400, 12, 12, 147, 197) > 50);
            Assert.True(CountDarkPixels(doc, 2, 300, 400, 153, 12, 288, 197) > 50);
            Assert.Equal(0, CountDarkPixels(doc, 2, 300, 400, 0, 206, 300, 400)); // 下排空
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }

    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    [InlineData(6)]
    [InlineData(8)]
    [InlineData(16)]
    public void Grid_choices_match_python_page_count_and_sheet_size(int pagesPerSheet)
    {
        var dir = TempDir();
        try
        {
            var source = WriteTestPdf(Path.Combine(dir, "src16.pdf"), PortraitPages(16));
            var output = Path.Combine(dir, $"out-{pagesPerSheet}.pdf");
            NupPdfComposer.Compose(source, output, pagesPerSheet);
            using var doc = new PdfiumGrayDocument(output);
            var expectedCount = NupLayout.PageCount(16, pagesPerSheet);
            Assert.Equal(expectedCount, doc.PageCount);
            var grid = NupLayout.Grid(pagesPerSheet, sourceLandscape: false);
            var expectedW = grid.Landscape ? 400f : 300f;
            var expectedH = grid.Landscape ? 300f : 400f;
            var allText = new StringBuilder();
            for (var i = 0; i < doc.PageCount; i++)
            {
                Assert.True(doc.TryGetPageSize(i, out var w, out var h));
                Assert.Equal(expectedW, w, 2);
                Assert.Equal(expectedH, h, 2);
                var expectedForms = Math.Min(pagesPerSheet, 16 - i * pagesPerSheet);
                var summary = doc.InspectObjects(i);
                Assert.Equal(expectedForms, summary.FormCount);
                Assert.Equal(0, summary.ImageCount);
                Assert.True(summary.TextCount >= expectedForms);
                allText.Append(doc.ExtractPageText(i));
                Assert.True(CountDarkPixels(doc, i, (int)expectedW, (int)expectedH, 0, 0, (int)expectedW, (int)expectedH) > 100);
            }

            for (var page = 1; page <= 16; page++)
            {
                Assert.Contains($"PAGE-{page:D2}", allText.ToString());
            }
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }

    [Fact]
    public void Landscape_first_page_determines_two_up_target_sheet_and_vertical_cells()
    {
        var dir = TempDir();
        try
        {
            var pages = new List<TestPage>
            {
                new(400, 300, "PAGE-01"),
                new(300, 400, "PAGE-02"),
                new(300, 400, "PAGE-03"),
                new(300, 400, "PAGE-04"),
            };
            var source = WriteTestPdf(Path.Combine(dir, "land.pdf"), pages);
            var output = Path.Combine(dir, "out-2up.pdf");
            NupPdfComposer.Compose(source, output, 2);
            using var doc = new PdfiumGrayDocument(output);
            Assert.Equal(2, doc.PageCount);
            for (var i = 0; i < 2; i++)
            {
                Assert.True(doc.TryGetPageSize(i, out var w, out var h));
                Assert.Equal(300f, w, 2); // 源页横版 → 2-up 竖版纸（1 列 × 2 行）
                Assert.Equal(400f, h, 2);
            }

            Assert.Contains("PAGE-01", doc.ExtractPageText(0));
            Assert.Contains("PAGE-02", doc.ExtractPageText(0));
            Assert.Contains("PAGE-03", doc.ExtractPageText(1));
            Assert.Contains("PAGE-04", doc.ExtractPageText(1));
            Assert.Equal(2, doc.InspectObjects(0).FormCount);
            // 竖排：上格 (12..197) 与下格 (203..388) 均有内容。
            Assert.True(CountDarkPixels(doc, 0, 300, 400, 0, 12, 300, 197) > 50);
            Assert.True(CountDarkPixels(doc, 0, 300, 400, 0, 203, 300, 388) > 50);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }

    [Fact]
    public void Subset_page_indices_only_include_selected_pages()
    {
        var dir = TempDir();
        try
        {
            var source = WriteTestPdf(Path.Combine(dir, "src10.pdf"), PortraitPages(10));
            var output = Path.Combine(dir, "subset.pdf");
            NupPdfComposer.Compose(source, output, 4, new[] { 1, 2, 3, 4 });
            using var doc = new PdfiumGrayDocument(output);
            Assert.Equal(1, doc.PageCount);
            var summary = doc.InspectObjects(0);
            Assert.Equal(4, summary.FormCount);
            Assert.Equal(0, summary.ImageCount);
            var text = doc.ExtractPageText(0);
            Assert.Contains("PAGE-02", text);
            Assert.Contains("PAGE-05", text);
            Assert.DoesNotContain("PAGE-01", text);
            Assert.DoesNotContain("PAGE-06", text);
            Assert.True(CountDarkPixels(doc, 0, 300, 400, 0, 0, 300, 400) > 200);

            // n<=1 原样返回源路径、不写输出。
            var passthrough = Path.Combine(dir, "no-write.pdf");
            Assert.Equal(source, NupPdfComposer.Compose(source, passthrough, 1));
            Assert.False(File.Exists(passthrough));
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }

    [Fact]
    public void Cache_hits_same_key_and_isolates_different_page_ranges()
    {
        var dir = TempDir();
        try
        {
            var source = WriteTestPdf(Path.Combine(dir, "src10.pdf"), PortraitPages(10));
            var cache = Path.Combine(dir, "cache");
            var pathA = NupPdfComposer.ComposeCached(
                source, cache, 4,
                pageIndices: new[] { 1, 2, 3, 4 },
                pageRange: "2-5",
                sourceId: "docA");
            Assert.Equal(NupPdfComposer.CachePath(cache, "docA", 4, "2-5"), pathA);
            Assert.Equal(NupLayout.CacheKey("docA", 4, "2-5") + ".pdf", Path.GetFileName(pathA));
            using (var doc = new PdfiumGrayDocument(pathA))
            {
                Assert.Equal(1, doc.PageCount);
                var text = doc.ExtractPageText(0);
                Assert.Contains("PAGE-02", text);
                Assert.Contains("PAGE-05", text);
                Assert.DoesNotContain("PAGE-01", text);
            }

            // 命中：不重写文件（把 mtime 拨到过去，第二次调用后应保持不变）。
            var stamp = new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc);
            File.SetLastWriteTimeUtc(pathA, stamp);
            var pathA2 = NupPdfComposer.ComposeCached(
                source, cache, 4,
                pageIndices: new[] { 1, 2, 3, 4 },
                pageRange: "2-5",
                sourceId: "docA");
            Assert.Equal(pathA, pathA2);
            Assert.Equal(stamp, File.GetLastWriteTimeUtc(pathA));

            var pathB = NupPdfComposer.ComposeCached(
                source, cache, 4,
                pageIndices: new[] { 0, 1, 2, 3 },
                pageRange: "1-4",
                sourceId: "docA");
            Assert.NotEqual(pathA, pathB);
            Assert.Equal(NupLayout.CacheKey("docA", 4, "1-4") + ".pdf", Path.GetFileName(pathB));
            using (var doc = new PdfiumGrayDocument(pathB))
            {
                var text = doc.ExtractPageText(0);
                Assert.Contains("PAGE-01", text);
                Assert.Contains("PAGE-04", text);
                Assert.DoesNotContain("PAGE-05", text);
            }

            var pathC = NupPdfComposer.ComposeCached(
                source, cache, 4,
                pageIndices: null,
                pageRange: "",
                sourceId: "docA");
            Assert.NotEqual(pathA, pathC);
            Assert.NotEqual(pathB, pathC);
            Assert.Equal(NupLayout.CacheKey("docA", 4, "") + ".pdf", Path.GetFileName(pathC));
            using (var doc = new PdfiumGrayDocument(pathC))
            {
                Assert.Equal(3, doc.PageCount);
            }

            // 同 source 不同 n 也隔离。
            var path2up = NupPdfComposer.ComposeCached(
                source, cache, 2,
                pageIndices: null,
                pageRange: "",
                sourceId: "docA");
            Assert.NotEqual(pathC, path2up);

            // 未给 sourceId 时按内容生成稳定 id（同文件重复调用命中同一路径）。
            var auto1 = NupPdfComposer.ComposeCached(source, cache, 2, pageRange: "1-6");
            var auto2 = NupPdfComposer.ComposeCached(source, cache, 2, pageRange: "1-6");
            Assert.Equal(auto1, auto2);
            Assert.True(File.Exists(auto1));
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }

    [Fact]
    public void Invalid_indices_fail_without_corrupting_existing_output_or_leaking_temps()
    {
        var dir = TempDir();
        try
        {
            var source = WriteTestPdf(Path.Combine(dir, "src.pdf"), PortraitPages(4));
            var output = Path.Combine(dir, "existing.pdf");
            var sentinel = Encoding.ASCII.GetBytes("SENTINEL-NOT-REPLACED");
            File.WriteAllBytes(output, sentinel);
            Assert.Throws<InvalidOperationException>(() =>
                NupPdfComposer.Compose(source, output, 4, new[] { 99, 100 }));
            Assert.Equal(sentinel, File.ReadAllBytes(output));
            Assert.Empty(Directory.GetFiles(dir, "*.tmp"));
            Assert.Throws<FileNotFoundException>(() =>
                NupPdfComposer.Compose(Path.Combine(dir, "missing.pdf"), output, 4));
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }

    [Fact]
    public void Rotated_source_page_is_composed_within_its_cell_and_text_preserved()
    {
        var dir = TempDir();
        try
        {
            var source = WriteTestPdf(Path.Combine(dir, "rot.pdf"), new[]
            {
                new TestPage(300, 400, "PAGE-01"),
                new TestPage(300, 400, "PAGE-02", Rotate: 90),
            });
            var output = Path.Combine(dir, "rot-2up.pdf");
            NupPdfComposer.Compose(source, output, 2);
            using var doc = new PdfiumGrayDocument(output);
            Assert.Equal(1, doc.PageCount);
            Assert.True(doc.TryGetPageSize(0, out var w, out var h));
            Assert.Equal(400f, w, 2);
            Assert.Equal(300f, h, 2);
            var summary = doc.InspectObjects(0);
            Assert.Equal(2, summary.FormCount);
            Assert.Equal(0, summary.ImageCount);
            var text = doc.ExtractPageText(0);
            Assert.Contains("PAGE-01", text);
            Assert.Contains("PAGE-02", text);
            // 左格 (12,12)-(197,288)、右格 (203,12)-(388,288) 均有内容。
            Assert.True(CountDarkPixels(doc, 0, 400, 300, 12, 12, 197, 288) > 50);
            Assert.True(CountDarkPixels(doc, 0, 400, 300, 203, 12, 388, 288) > 50);
            Assert.Equal(0, CountDarkPixels(doc, 0, 400, 300, 0, 0, 8, 300)); // 左边距无墨
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }
}
