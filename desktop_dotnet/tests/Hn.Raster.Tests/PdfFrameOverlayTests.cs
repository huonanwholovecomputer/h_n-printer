using System.Text;

namespace Hn.Raster.Tests;

/// <summary>PDF 加框（PdfFrameOverlay）：slides 边框、handouts 白块检测、幂等、比例不匹配、页数/文本/矢量不变。</summary>
public class PdfFrameOverlayTests
{
    private sealed record PageSpec(int Width, int Height, string Text, string ExtraContent = "");

    private static string TempPdf(string name, IReadOnlyList<PageSpec> pages)
    {
        var dir = Path.Combine(Path.GetTempPath(), "hn_frame_tests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, name);
        File.WriteAllBytes(path, BuildPdf(pages));
        return path;
    }

    private static byte[] BuildPdf(IReadOnlyList<PageSpec> pages)
    {
        var objects = new List<string>
        {
            "<< /Type /Catalog /Pages 2 0 R >>",
            $"<</Type /Pages /Kids [{string.Join(" ", pages.Select((_, i) => $"{4 + i * 2} 0 R"))}] /Count {pages.Count} >>",
            "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>",
        };
        for (var i = 0; i < pages.Count; i++)
        {
            var page = pages[i];
            var content = string.Join("\n", new[]
            {
                "q",
                page.ExtraContent,
                "Q",
                "BT",
                "/F1 18 Tf",
                $"24 30 Td",
                $"({page.Text}) Tj",
                "ET",
            });
            objects.Add(
                $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 {page.Width} {page.Height}] " +
                "/Resources << /Font << /F1 3 0 R >> >> /Contents " + (5 + i * 2) + " 0 R >>");
            objects.Add($"<</Length {Encoding.ASCII.GetByteCount(content)}>>\nstream\n{content}\nendstream");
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
        Write($"xref\n0 {objects.Count + 1}\n0000000000 65535 f \n");
        for (var i = 1; i <= objects.Count; i++)
        {
            Write($"{offsets[i]:D10} 00000 n \n");
        }

        Write($"trailer\n<< /Size {objects.Count + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        return stream.ToArray();
    }

    private static string PageText(string path, int pageIndex)
    {
        using var document = new PdfiumGrayDocument(path);
        return document.ExtractPageText(pageIndex);
    }

    private static int PageCount(string path)
    {
        using var document = new PdfiumGrayDocument(path);
        return document.PageCount;
    }

    private static void AssertClose(double expected, double actual, double tolerance = 0.01) =>
        Assert.InRange(actual, expected - tolerance, expected + tolerance);

    [Fact]
    public void Slides_layout_draws_inset_stroke_frame_preserves_text_and_is_idempotent()
    {
        var pages = new[]
        {
            new PageSpec(540, 720, "SLIDE-ONE"),
            new PageSpec(540, 720, "SLIDE-TWO"),
        };
        var path = TempPdf("slides.pdf", pages);
        Assert.Equal(2, PageCount(path));
        Assert.Equal("SLIDE-ONE", PageText(path, 0));
        Assert.Equal("SLIDE-TWO", PageText(path, 1));
        Assert.Empty(PdfFrameOverlay.InspectPageShapes(path, 0));

        var applied = PdfFrameOverlay.Apply(path, 4.0 / 3.0, "slides");
        Assert.True(applied);

        Assert.Equal(2, PageCount(path));
        Assert.Equal("SLIDE-ONE", PageText(path, 0));
        Assert.Equal("SLIDE-TWO", PageText(path, 1));

        for (var pageIndex = 0; pageIndex < 2; pageIndex++)
        {
            var shapes = PdfFrameOverlay.InspectPageShapes(path, pageIndex);
            var frame = Assert.Single(shapes);
            Assert.True(frame.IsStroke);
            Assert.False(frame.IsFill);
            Assert.True(frame.IsStrokeOnly);
            Assert.Equal(0u, frame.StrokeR);
            Assert.Equal(0u, frame.StrokeG);
            Assert.Equal(0u, frame.StrokeB);
            Assert.Equal(255u, frame.StrokeA);
            AssertClose(0.75, frame.StrokeWidth);
            // GetBounds 含描边外扩：目标矩形内缩 0.75、描边 0.75 → 页面范围。
            AssertClose(0, frame.Left, 0.05);
            AssertClose(0, frame.Bottom, 0.05);
            AssertClose(540, frame.Right, 0.05);
            AssertClose(720, frame.Top, 0.05);
        }

        var afterFirst = File.ReadAllBytes(path);
        var shapesBeforeSecond = PdfFrameOverlay.InspectPageShapes(path, 0).Count;

        // 幂等：再次调用不叠框、不改写文件。
        Assert.False(PdfFrameOverlay.Apply(path, 4.0 / 3.0, "slides"));
        Assert.Equal(shapesBeforeSecond, PdfFrameOverlay.InspectPageShapes(path, 0).Count);
        Assert.Equal(afterFirst, File.ReadAllBytes(path));
        Assert.Equal("SLIDE-ONE", PageText(path, 0));
    }

    [Fact]
    public void Handouts_detects_white_blocks_matching_slide_aspect_and_draws_frames()
    {
        // 4:3 幻灯片：540x720 讲义页上两块 216x162 白色填充块（坐标原点左下），另加干扰块。
        var extra = string.Join("\n", new[]
        {
            "1 1 1 rg 36 400 216 162 re f",
            "1 1 1 rg 288 400 216 162 re f",
            "0.2 0.4 0.8 rg 36 180 216 162 re f", // 非白填充同比例：不框
            "1 1 1 rg 36 40 300 100 re f",         // 白但比例 3:1：不框
            "1 1 1 rg 100 100 300 100 re f",       // 白但比例 3:1：不框
        });
        var path = TempPdf("handouts.pdf", new[] { new PageSpec(540, 720, "HANDOUT", extra) });
        var beforeShapes = PdfFrameOverlay.InspectPageShapes(path, 0);
        Assert.Equal(5, beforeShapes.Count);
        Assert.Equal(5, beforeShapes.Count(shape => shape.IsFill));
        Assert.Equal(5, beforeShapes.Count(shape => shape.IsFill || shape.IsStroke));

        var applied = PdfFrameOverlay.Apply(path, 4.0 / 3.0, "handouts");
        Assert.True(applied);

        var shapes = PdfFrameOverlay.InspectPageShapes(path, 0);
        Assert.Equal(7, shapes.Count);
        var strokes = shapes.Where(shape => shape.IsStrokeOnly).ToList();
        Assert.Equal(2, strokes.Count);
        Assert.All(strokes, stroke =>
        {
            Assert.True(stroke.IsStroke);
            Assert.False(stroke.IsFill);
            AssertClose(0.75, stroke.StrokeWidth);
            Assert.Equal(0u, stroke.StrokeR);
            Assert.Equal(0u, stroke.StrokeG);
            Assert.Equal(0u, stroke.StrokeB);
            Assert.Equal(255u, stroke.StrokeA);
        });

        // 两块白底都被框住（描边外扩与 0.6 内缩相抵，落在白块边界 ±1pt 内）。
        Assert.Contains(strokes, stroke =>
            Math.Abs(stroke.Left - 36) <= 1.0 && Math.Abs(stroke.Bottom - 400) <= 1.0
            && Math.Abs(stroke.Right - 252) <= 1.0 && Math.Abs(stroke.Top - 562) <= 1.0);
        Assert.Contains(strokes, stroke =>
            Math.Abs(stroke.Left - 288) <= 1.0 && Math.Abs(stroke.Bottom - 400) <= 1.0
            && Math.Abs(stroke.Right - 504) <= 1.0 && Math.Abs(stroke.Top - 562) <= 1.0);

        // 原矢量白块与文本保留。
        Assert.Equal(5, shapes.Count(shape => shape.IsFill));
        Assert.Equal(1, PageCount(path));
        Assert.Equal("HANDOUT", PageText(path, 0));

        var afterFirst = File.ReadAllBytes(path);
        Assert.False(PdfFrameOverlay.Apply(path, 4.0 / 3.0, "handouts"));
        Assert.Equal(7, PdfFrameOverlay.InspectPageShapes(path, 0).Count);
        Assert.Equal(afterFirst, File.ReadAllBytes(path));
    }

    [Fact]
    public void Existing_stroke_rectangle_is_skipped_without_duplicate()
    {
        // 白块 216x162 @ (36,400)；预先存在内缩 0.6 的 0.75pt 描边矩形 → 视为已有框。
        var extra = "1 1 1 rg 36 400 216 162 re f 0 0 0 RG 0.75 w 36.6 400.6 214.8 160.8 re S";
        var path = TempPdf("existing_stroke.pdf", new[] { new PageSpec(540, 720, "DONE", extra) });
        var before = PdfFrameOverlay.InspectPageShapes(path, 0);
        Assert.Equal(2, before.Count);
        var bytesBefore = File.ReadAllBytes(path);

        Assert.False(PdfFrameOverlay.Apply(path, 4.0 / 3.0, "handouts"));
        var after = PdfFrameOverlay.InspectPageShapes(path, 0);
        Assert.Equal(before.Count, after.Count);
        Assert.Equal(1, after.Count(shape => shape.IsStrokeOnly));
        Assert.Equal(bytesBefore, File.ReadAllBytes(path));

        // 已有描边宽度不是 0.75（例如 2pt）也能按路径几何识别为已框，不重复画。
        var thickExtra = "1 1 1 rg 36 400 216 162 re f 0 0 0 RG 2 w 36.6 400.6 214.8 160.8 re S";
        var thickPath = TempPdf("existing_thick_stroke.pdf", new[] { new PageSpec(540, 720, "DONE", thickExtra) });
        Assert.False(PdfFrameOverlay.Apply(thickPath, 4.0 / 3.0, "handouts"));
        Assert.Equal(1, PdfFrameOverlay.InspectPageShapes(thickPath, 0).Count(shape => shape.IsStrokeOnly));
    }

    [Fact]
    public void Aspect_mismatch_and_unsupported_layout_do_not_draw()
    {
        var extra = "1 1 1 rg 36 400 216 162 re f";
        var path = TempPdf("mismatch.pdf", new[] { new PageSpec(540, 720, "NOFRAME", extra) });
        var bytesBefore = File.ReadAllBytes(path);
        var before = PdfFrameOverlay.InspectPageShapes(path, 0).Count;

        // 4:3 白块 vs 16:9 源幻灯片：比例对不上不画。
        Assert.False(PdfFrameOverlay.Apply(path, 16.0 / 9.0, "handouts"));
        Assert.False(PdfFrameOverlay.Apply(path, 4.0 / 3.0, "outline"));
        Assert.False(PdfFrameOverlay.Apply(path, 0, "slides"));
        Assert.False(PdfFrameOverlay.Apply(path, double.NaN, "slides"));
        Assert.Equal(before, PdfFrameOverlay.InspectPageShapes(path, 0).Count);
        Assert.Equal(bytesBefore, File.ReadAllBytes(path));
    }

    [Fact]
    public void Notes_layout_frames_white_blocks_and_preserves_multi_page_text()
    {
        var pages = new[]
        {
            new PageSpec(540, 720, "NOTES-1", "1 1 1 rg 36 400 216 162 re f"),
            new PageSpec(540, 720, "NOTES-2", "1 1 1 rg 36 400 216 162 re f"),
            new PageSpec(540, 720, "NOTES-3", "1 1 1 rg 36 400 216 162 re f"),
        };
        var path = TempPdf("notes.pdf", pages);
        Assert.Equal(3, PageCount(path));

        Assert.True(PdfFrameOverlay.Apply(path, 4.0 / 3.0, "notes"));
        Assert.Equal(3, PageCount(path));
        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(pages[i].Text, PageText(path, i));
            var shapes = PdfFrameOverlay.InspectPageShapes(path, i);
            Assert.Single(shapes, shape => shape.IsStrokeOnly);
            Assert.Single(shapes, shape => shape.IsFill);
        }

        // 重复调用全部跳过（不叠框），文件不再被改写。
        var bytes = File.ReadAllBytes(path);
        Assert.False(PdfFrameOverlay.Apply(path, 4.0 / 3.0, "notes"));
        Assert.Equal(bytes, File.ReadAllBytes(path));
        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(2, PdfFrameOverlay.InspectPageShapes(path, i).Count);
        }
    }
}
