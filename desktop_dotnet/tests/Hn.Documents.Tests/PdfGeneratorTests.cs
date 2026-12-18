using Hn.Documents.Fonts;
using Hn.Documents.Generation;

namespace Hn.Documents.Tests;

public class PdfGeneratorTests
{
    private static string ExistingDefaultFont()
    {
        foreach (var path in new[] { @"C:\Windows\Fonts\simhei.ttf", @"C:\Windows\Fonts\simfang.ttf" })
        {
            if (File.Exists(path))
            {
                return path;
            }
        }

        return string.Empty;
    }

    [Fact]
    public void CreateFromText_generates_readable_chinese_pdf_with_embedded_font()
    {
        using var temp = new TempDirectory();
        var output = temp.Combine("chinese.pdf");
        const string text = "中文字体嵌入测试：打印机\n第二行：黑白激光 600dpi 清晰度验证 0123456789";

        var result = PdfGenerator.CreateFromText(text, output);

        Assert.True(result.Ok, result.Error);
        Assert.Null(result.Error);
        Assert.Equal(Path.GetFullPath(output), result.OutputPath);
        Assert.Equal(1, result.PageCount);
        Assert.True(File.Exists(output));
        Assert.True(new FileInfo(output).Length > 1000);

        var defaultFont = ExistingDefaultFont();
        if (defaultFont.Length > 0)
        {
            Assert.Equal(defaultFont, result.FontPath, ignoreCase: true);
        }

        var inspected = PdfFontInspector.Inspect(output, _ => false);
        Assert.True(inspected.Ok, inspected.Error);
        Assert.NotEmpty(inspected.Fonts);
        Assert.All(inspected.Fonts, font =>
        {
            Assert.True(font.Embedded, $"{font.Name} 应嵌入字体");
            Assert.False(font.IsType3);
            Assert.True(
                font.Subtype is "TrueType" or "Type0/CIDFontType2",
                $"生成的字体子类型应为 TrueType 或 Type0/CIDFontType2，实际：{font.Subtype}");
        });
        Assert.Empty(inspected.NonEmbeddedFontNames);
        Assert.Empty(inspected.MissingFontNames);

        var read = PdfTestUtil.Read(output);
        Assert.Equal(1, read.PageCount);
        Assert.Contains("中文字体嵌入测试", read.PageTexts[0]);
        Assert.Contains("清晰度验证", read.PageTexts[0]);
        Assert.Contains("0123456789", read.PageTexts[0]);
    }

    [Fact]
    public void CreateFromText_honors_custom_font_size_and_margins()
    {
        using var temp = new TempDirectory();
        var path = temp.Combine("styled.pdf");
        const string text =
            "版式测试：较大的字号与左右边距会改变每行容纳的字符数和分页。0123456789 ABCDEFGHIJKLMNOPQRSTUVWXYZ";
        var options = new PdfTextOptions
        {
            FontSize = 18,
            MarginLeft = 100,
            MarginRight = 90,
            MarginTop = 80,
            MarginBottom = 70,
            LineSpacing = 1.6,
        };

        var result = PdfGenerator.CreateFromText(text, path, options);

        Assert.True(result.Ok, result.Error);
        Assert.True(File.Exists(path));
        var read = PdfTestUtil.Read(path);
        Assert.Equal(result.PageCount, read.PageCount);
        Assert.NotEmpty(read.Letters);
        Assert.All(read.Letters, letter =>
        {
            Assert.Equal(18, letter.FontSize, 1);
            Assert.True(
                letter.BoundingBox.Left >= options.MarginLeft - 1.0,
                $"左边距溢出：{letter.BoundingBox.Left}");
            Assert.True(
                letter.BoundingBox.Right <= options.PageWidth - options.MarginRight + 1.0,
                $"右边距溢出：{letter.BoundingBox.Right}");
            Assert.True(
                letter.BoundingBox.Top <= options.PageHeight - options.MarginTop + 2.0,
                $"上边距溢出：{letter.BoundingBox.Top}");
            Assert.True(
                letter.BoundingBox.Bottom >= options.MarginBottom - 1.0,
                $"下边距溢出：{letter.BoundingBox.Bottom}");
        });
        Assert.Equal(PdfTestUtil.WithoutWhitespace(text), PdfTestUtil.WithoutWhitespace(string.Concat(read.PageTexts)));
    }

    [Fact]
    public void CreateFromText_empty_or_null_text_generates_single_blank_page()
    {
        using var temp = new TempDirectory();
        var emptyPath = temp.Combine("empty.pdf");
        var empty = PdfGenerator.CreateFromText(string.Empty, emptyPath);

        Assert.True(empty.Ok, empty.Error);
        Assert.Equal(1, empty.PageCount);
        Assert.True(File.Exists(emptyPath));
        var read = PdfTestUtil.Read(emptyPath);
        Assert.Equal(1, read.PageCount);
        Assert.Empty(read.Letters);
        Assert.Equal(string.Empty, read.PageTexts[0]);

        var nullPath = temp.Combine("null.pdf");
        var nullResult = PdfGenerator.CreateFromText(null!, nullPath);
        Assert.True(nullResult.Ok, nullResult.Error);
        Assert.Equal(1, nullResult.PageCount);
        Assert.True(File.Exists(nullPath));
    }

    [Fact]
    public void Long_chinese_text_wraps_and_paginates_without_horizontal_overflow()
    {
        using var temp = new TempDirectory();
        var path = temp.Combine("long.pdf");
        var paragraph = string.Concat(
            Enumerable.Repeat("中文自动换行与分页测试，包含标点符号和数字12345。", 140));
        var text = "第一段开头\n" + paragraph + "\n最后一行结束";
        var options = new PdfTextOptions();

        var result = PdfGenerator.CreateFromText(text, path, options);

        Assert.True(result.Ok, result.Error);
        Assert.True(result.PageCount > 1, $"超长文本应分页，实际 {result.PageCount} 页");
        var read = PdfTestUtil.Read(path);
        Assert.Equal(result.PageCount, read.PageCount);
        Assert.True(read.PageCount > 1);
        Assert.All(read.PageTexts, pageText => Assert.False(string.IsNullOrEmpty(pageText), "每页都应有文字"));
        Assert.Equal(PdfTestUtil.WithoutWhitespace(text), PdfTestUtil.WithoutWhitespace(string.Concat(read.PageTexts)));
        Assert.All(read.Letters, letter =>
        {
            Assert.True(
                letter.BoundingBox.Left >= options.MarginLeft - 1.0,
                $"左边距溢出：{letter.BoundingBox.Left}");
            Assert.True(
                letter.BoundingBox.Right <= options.PageWidth - options.MarginRight + 1.0,
                $"右边距溢出：{letter.BoundingBox.Right}");
            Assert.True(
                letter.BoundingBox.Top <= options.PageHeight - options.MarginTop + 2.0,
                $"上边距溢出：{letter.BoundingBox.Top}");
            Assert.True(
                letter.BoundingBox.Bottom >= options.MarginBottom - 1.0,
                $"下边距溢出：{letter.BoundingBox.Bottom}");
        });
    }

    [Fact]
    public void Long_unbroken_english_word_is_force_split_by_character()
    {
        using var temp = new TempDirectory();
        var path = temp.Combine("long-word.pdf");
        var word = new string('W', 6000);
        var options = new PdfTextOptions();

        var result = PdfGenerator.CreateFromText(word, path, options);

        Assert.True(result.Ok, result.Error);
        Assert.True(result.PageCount >= 2, $"超长无空格单词应跨页，实际 {result.PageCount} 页");
        var read = PdfTestUtil.Read(path);
        Assert.Equal(result.PageCount, read.PageCount);
        Assert.Equal(word, PdfTestUtil.WithoutWhitespace(string.Concat(read.PageTexts)));
        Assert.All(read.Letters, letter =>
        {
            Assert.True(
                letter.BoundingBox.Right <= options.PageWidth - options.MarginRight + 1.5,
                $"单词强制折行溢出：{letter.BoundingBox.Right}");
        });
    }

    [Fact]
    public void Mixed_english_and_chinese_text_is_preserved_across_wrapping_and_newlines()
    {
        using var temp = new TempDirectory();
        var path = temp.Combine("mixed.pdf");
        const string text =
            "Hello world, this is a mixed-language layout test. 中英文混排与显式换行测试。\n"
            + "Second line with several English words and 中文词语。\r\n"
            + "第三行 12345.";

        var result = PdfGenerator.CreateFromText(text, path);

        Assert.True(result.Ok, result.Error);
        var read = PdfTestUtil.Read(path);
        Assert.Equal(PdfTestUtil.WithoutWhitespace(text), PdfTestUtil.WithoutWhitespace(string.Concat(read.PageTexts)));
        Assert.Contains("Hello", read.PageTexts[0]);
        Assert.Contains("Second", read.PageTexts[0]);
        Assert.Contains("第三行", read.PageTexts[0]);
    }

    [Fact]
    public void Missing_or_invalid_font_returns_clear_failure_without_creating_output()
    {
        using var temp = new TempDirectory();
        var output = temp.Combine("missing-font.pdf");
        var missingFont = temp.Combine("no-such-font.ttf");

        var missing = PdfGenerator.CreateFromText("测试", output, new PdfTextOptions { FontPath = missingFont });

        Assert.False(missing.Ok);
        Assert.False(string.IsNullOrWhiteSpace(missing.Error));
        Assert.Contains("字体", missing.Error);
        Assert.False(File.Exists(output));
        Assert.Empty(Directory.GetFiles(temp.Path, "*.tmp-*"));

        var fakeFont = temp.Combine("fake.ttf");
        File.WriteAllText(fakeFont, "this is definitely not a TrueType font");
        var fakeOutput = temp.Combine("invalid-font.pdf");
        var invalid = PdfGenerator.CreateFromText("测试", fakeOutput, new PdfTextOptions { FontPath = fakeFont });

        Assert.False(invalid.Ok);
        Assert.False(string.IsNullOrWhiteSpace(invalid.Error));
        Assert.NotNull(invalid.Failure);
        Assert.False(File.Exists(fakeOutput));
        Assert.Empty(Directory.GetFiles(temp.Path, "*.tmp-*"));
    }

    [Fact]
    public void Font_candidates_fall_back_to_next_existing_font_and_all_missing_fails()
    {
        var existing = ExistingDefaultFont();
        Assert.False(string.IsNullOrEmpty(existing), "本机应至少存在 simhei.ttf 或 simfang.ttf 才能验证生成");
        using var temp = new TempDirectory();
        var output = temp.Combine("fallback.pdf");

        var result = PdfGenerator.CreateFromText(
            "回退字体测试",
            output,
            new PdfTextOptions { FontCandidates = new[] { temp.Combine("missing-first.ttf"), existing } });

        Assert.True(result.Ok, result.Error);
        Assert.Equal(existing, result.FontPath, ignoreCase: true);
        Assert.True(File.Exists(output));
        Assert.True(PdfFontInspector.Inspect(output).Ok);

        var none = PdfGenerator.CreateFromText(
            "没有字体",
            temp.Combine("none.pdf"),
            new PdfTextOptions
            {
                FontCandidates = new[] { temp.Combine("absent-a.ttf"), temp.Combine("absent-b.ttf") },
            });
        Assert.False(none.Ok);
        Assert.False(string.IsNullOrWhiteSpace(none.Error));
        Assert.Contains("字体", none.Error);
        Assert.False(File.Exists(temp.Combine("none.pdf")));

        var emptyCandidates = PdfGenerator.CreateFromText(
            "没有字体",
            temp.Combine("none-empty-list.pdf"),
            new PdfTextOptions { FontCandidates = Array.Empty<string>() });
        Assert.False(emptyCandidates.Ok);
        Assert.False(string.IsNullOrWhiteSpace(emptyCandidates.Error));
    }

    [Fact]
    public void Invalid_options_return_failure_and_nested_output_directory_is_created()
    {
        using var temp = new TempDirectory();
        var nestedOutput = Path.Combine(temp.Path, "nested", "dir", "out.pdf");
        var ok = PdfGenerator.CreateFromText("自动创建目录", nestedOutput);
        Assert.True(ok.Ok, ok.Error);
        Assert.True(File.Exists(nestedOutput));

        var invalidSize = PdfGenerator.CreateFromText(
            "x",
            temp.Combine("size.pdf"),
            new PdfTextOptions { FontSize = 0 });
        Assert.False(invalidSize.Ok);
        Assert.False(string.IsNullOrWhiteSpace(invalidSize.Error));
        Assert.False(File.Exists(temp.Combine("size.pdf")));

        var invalidSpacing = PdfGenerator.CreateFromText(
            "x",
            temp.Combine("spacing.pdf"),
            new PdfTextOptions { LineSpacing = 0 });
        Assert.False(invalidSpacing.Ok);

        var invalidMargins = PdfGenerator.CreateFromText(
            "x",
            temp.Combine("margins.pdf"),
            new PdfTextOptions { MarginLeft = 400, MarginRight = 400 });
        Assert.False(invalidMargins.Ok);
        Assert.False(File.Exists(temp.Combine("margins.pdf")));

        var nanPage = PdfGenerator.CreateFromText(
            "x",
            temp.Combine("nan.pdf"),
            new PdfTextOptions { PageWidth = double.NaN });
        Assert.False(nanPage.Ok);

        var directoryOutput = PdfGenerator.CreateFromText("x", temp.Path);
        Assert.False(directoryOutput.Ok);
        Assert.False(string.IsNullOrWhiteSpace(directoryOutput.Error));

        var blankOutput = PdfGenerator.CreateFromText("x", "   ");
        Assert.False(blankOutput.Ok);
    }

    [Fact]
    public async Task Concurrent_generation_requests_all_succeed_with_embedded_fonts()
    {
        using var temp = new TempDirectory();
        var tasks = Enumerable.Range(0, 4).Select(index => Task.Run(() =>
        {
            var path = temp.Combine($"concurrent-{index}.pdf");
            var result = PdfGenerator.CreateFromText(
                $"并发生成测试第 {index} 份 PDF。",
                path,
                new PdfTextOptions { FontSize = 10 + index });
            return (Index: index, Path: path, Result: result);
        })).ToArray();

        var results = await Task.WhenAll(tasks);

        foreach (var (index, path, result) in results)
        {
            Assert.True(result.Ok, $"并发任务 {index} 失败：{result.Error}");
            Assert.True(File.Exists(path));
            var inspected = PdfFontInspector.Inspect(path, _ => false);
            Assert.True(inspected.Ok, inspected.Error);
            Assert.NotEmpty(inspected.Fonts);
            Assert.All(inspected.Fonts, font => Assert.True(font.Embedded));
            var read = PdfTestUtil.Read(path);
            Assert.Contains($"并发生成测试第{index}份", PdfTestUtil.WithoutWhitespace(read.PageTexts[0]));
        }
    }
}
