using System.Text;
using Hn.Documents.Fonts;
using Hn.Documents.Generation;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Graphics.Operations;

namespace Hn.Documents.Tests;

public class PdfCsvTests
{
    [Fact]
    public void CreateFromCsv_generates_chinese_table_with_embedded_font_and_quoted_cells()
    {
        using var temp = new TempDirectory();
        var csvPath = temp.Combine("table.csv");
        const string csv =
            "项目,数量,说明\r\n"
            + "打印机,2,普通纸张与耗材\r\n"
            + "扫描仪,1,\"带,逗号与\"\"引号\"\"的说明\"\r\n";
        File.WriteAllText(csvPath, csv, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        var output = temp.Combine("table.pdf");

        var result = PdfGenerator.CreateFromCsv(csvPath, output);

        Assert.True(result.Ok, result.Error);
        Assert.Equal(1, result.PageCount);
        Assert.True(File.Exists(output));
        Assert.True(new FileInfo(output).Length > 1000);
        using (var document = PdfDocument.Open(output))
        {
            // 对齐 Python _convert_csv_to_pdf：A4 横版 landscape(A4)
            Assert.InRange(document.GetPage(1).Width, 841.0, 842.0);
            Assert.InRange(document.GetPage(1).Height, 594.0, 596.0);
        }

        var inspected = PdfFontInspector.Inspect(output, _ => false);
        Assert.True(inspected.Ok, inspected.Error);
        Assert.NotEmpty(inspected.Fonts);
        Assert.All(inspected.Fonts, font => Assert.True(font.Embedded, $"{font.Name} 应嵌入"));
        Assert.Empty(inspected.NonEmbeddedFontNames);
        Assert.Empty(inspected.MissingFontNames);

        var read = PdfTestUtil.Read(output);
        var allText = PdfTestUtil.WithoutWhitespace(string.Concat(read.PageTexts));
        Assert.Contains("项目", allText);
        Assert.Contains("数量", allText);
        Assert.Contains("说明", allText);
        Assert.Contains("打印机", allText);
        Assert.Contains("普通纸张与耗材", allText);
        Assert.Contains("扫描仪", allText);
        Assert.Contains("带,逗号与\"引号\"的说明", allText);
    }

    [Fact]
    public void CreateFromCsv_many_rows_paginate_and_repeat_header_on_every_page()
    {
        using var temp = new TempDirectory();
        var csvPath = temp.Combine("rows.csv");
        var builder = new StringBuilder("编号,名称,备注\n");
        for (var i = 1; i <= 80; i++)
        {
            builder.Append(i).Append(",测试项目").Append(i)
                .Append(",这是一段会占用一定宽度的备注文字用于推进分页\n");
        }

        File.WriteAllText(csvPath, builder.ToString(), new UTF8Encoding(false));
        var output = temp.Combine("rows.pdf");

        var result = PdfGenerator.CreateFromCsv(csvPath, output);

        Assert.True(result.Ok, result.Error);
        Assert.True(result.PageCount > 1, $"80 行表格应分页，实际 {result.PageCount} 页");
        var read = PdfTestUtil.Read(output);
        Assert.Equal(result.PageCount, read.PageCount);
        Assert.True(read.PageCount > 1);
        Assert.All(read.PageTexts, pageText =>
        {
            Assert.Contains("编号", pageText);
            Assert.Contains("备注", pageText);
        });
        var allText = PdfTestUtil.WithoutWhitespace(string.Concat(read.PageTexts));
        Assert.Contains("测试项目1", allText);
        Assert.Contains("测试项目80", allText);
    }

    [Fact]
    public void CreateFromCsv_header_and_grid_use_python_palette_and_invalid_style_options_fail()
    {
        using var temp = new TempDirectory();
        var csvPath = temp.Combine("style.csv");
        File.WriteAllText(csvPath, "项目,数量\n打印机,2\n", new UTF8Encoding(false));
        var output = temp.Combine("style.pdf");
        var result = PdfGenerator.CreateFromCsv(csvPath, output);
        Assert.True(result.Ok, result.Error);

        using (var document = PdfDocument.Open(output))
        {
            var operations = document.GetPage(1).Operations;
            var fills = operations.OfType<SetNonStrokeColorDeviceRgb>().ToList();
            var strokes = operations.OfType<SetStrokeColorDeviceRgb>().ToList();
            // Python TableStyle：BACKGROUND #45475a（表头矩形）、TEXTCOLOR white（表头文字）、GRID #888888。
            Assert.Contains(fills, c => Near(c.R, 0x45 / 255.0) && Near(c.G, 0x47 / 255.0) && Near(c.B, 0x5A / 255.0));
            Assert.Contains(fills, c => Near(c.R, 1.0) && Near(c.G, 1.0) && Near(c.B, 1.0));
            Assert.Contains(strokes, c => Near(c.R, 0x88 / 255.0) && Near(c.G, 0x88 / 255.0) && Near(c.B, 0x88 / 255.0));
        }

        var invalidOptions = new[]
        {
            new PdfCsvOptions { CellHorizontalPadding = -1 },
            new PdfCsvOptions { GridLineWidth = 0 },
            new PdfCsvOptions { HeaderBackgroundColor = "45475A" },
            new PdfCsvOptions { HeaderTextColor = "#GGGGGG" },
            new PdfCsvOptions { GridColor = "#88888" },
        };
        for (var i = 0; i < invalidOptions.Length; i++)
        {
            var badOutput = temp.Combine("bad-style-" + i + ".pdf");
            var bad = PdfGenerator.CreateFromCsv(csvPath, badOutput, invalidOptions[i]);
            Assert.False(bad.Ok, "样式选项 " + i + " 应被拒绝");
            Assert.False(string.IsNullOrWhiteSpace(bad.Error));
            Assert.False(File.Exists(badOutput));
        }

        static bool Near(double actual, double expected) => Math.Abs(actual - expected) < 0.01;
    }

    [Fact]
    public void CreateFromCsv_long_cell_splits_across_pages_and_repeats_header()
    {
        using var temp = new TempDirectory();
        var csvPath = temp.Combine("long-cell.csv");
        var longText = string.Concat(Enumerable.Repeat("超长单元格内容需要跨页拆分。", 270));
        File.WriteAllText(
            csvPath,
            "标题,内容\n行一,\"" + longText + "\"\n",
            new UTF8Encoding(false));
        var output = temp.Combine("long-cell.pdf");

        // 该用例专测「超高单元格跨页」：固定纵向 A4/9pt 布局使 270 行长文本必然超过单页高度，
        // 不随默认 CSV 版式（Python 对齐：A4 横版/8pt/10mm）变化而失效。
        var result = PdfGenerator.CreateFromCsv(csvPath, output, new PdfCsvOptions
        {
            CellPadding = 3,
            Text = new PdfTextOptions
            {
                FontSize = 9,
                LineSpacing = 1.5,
                MarginLeft = 36,
                MarginRight = 36,
                MarginTop = 36,
                MarginBottom = 36,
                PageWidth = 595.276,
                PageHeight = 841.89,
            },
        });

        Assert.True(result.Ok, result.Error);
        Assert.True(result.PageCount > 1, $"超高单元格应跨页，实际 {result.PageCount} 页");
        var read = PdfTestUtil.Read(output);
        Assert.Equal(result.PageCount, read.PageCount);
        Assert.All(read.PageTexts, pageText => Assert.Contains("标题", pageText));

        // 续页顶部会重复表头「标题 内容」，因此逐页剥掉表头后拼接，验证单元格内容完整且有序。
        var firstPage = PdfTestUtil.WithoutWhitespace(read.PageTexts[0]);
        const string header = "标题内容";
        Assert.StartsWith(header + "行一", firstPage);
        var cellContent = firstPage[(header.Length + 2)..];
        for (var pageIndex = 1; pageIndex < read.PageCount; pageIndex++)
        {
            var pageText = PdfTestUtil.WithoutWhitespace(read.PageTexts[pageIndex]);
            Assert.StartsWith(header, pageText);
            cellContent += pageText[header.Length..];
        }

        Assert.Equal(PdfTestUtil.WithoutWhitespace(longText), cellContent);
    }

    [Fact]
    public void CreateFromCsv_empty_file_header_only_and_headerless_options()
    {
        using var temp = new TempDirectory();

        var emptyCsv = temp.Combine("empty.csv");
        File.WriteAllText(emptyCsv, string.Empty);
        var emptyOutput = temp.Combine("empty.pdf");
        var empty = PdfGenerator.CreateFromCsv(emptyCsv, emptyOutput);
        Assert.True(empty.Ok, empty.Error);
        Assert.Equal(1, empty.PageCount);
        var emptyRead = PdfTestUtil.Read(emptyOutput);
        Assert.Equal(1, emptyRead.PageCount);
        Assert.Empty(emptyRead.Letters);

        var headerOnlyCsv = temp.Combine("header-only.csv");
        File.WriteAllText(headerOnlyCsv, "列一,列二\n");
        var headerOutput = temp.Combine("header-only.pdf");
        var headerOnly = PdfGenerator.CreateFromCsv(headerOnlyCsv, headerOutput);
        Assert.True(headerOnly.Ok, headerOnly.Error);
        Assert.Equal(1, headerOnly.PageCount);
        Assert.Contains("列一", PdfTestUtil.Read(headerOutput).PageTexts[0]);

        var semiCsv = temp.Combine("semi.csv");
        File.WriteAllText(semiCsv, "A;B\n1;2\n");
        var semiOutput = temp.Combine("semi.pdf");
        var headerless = PdfGenerator.CreateFromCsv(
            semiCsv,
            semiOutput,
            new PdfCsvOptions { Delimiter = ';', HasHeader = false, DrawGrid = false });
        Assert.True(headerless.Ok, headerless.Error);
        var semiRead = PdfTestUtil.Read(semiOutput);
        var semiText = PdfTestUtil.WithoutWhitespace(semiRead.PageTexts[0]);
        Assert.Contains("A", semiText);
        Assert.Contains("B", semiText);
        Assert.Contains("1", semiText);
        Assert.Contains("2", semiText);
    }

    [Fact]
    public void CreateFromCsv_missing_file_and_invalid_options_return_failure()
    {
        using var temp = new TempDirectory();
        var output = temp.Combine("missing.pdf");

        var missing = PdfGenerator.CreateFromCsv(temp.Combine("missing.csv"), output);
        Assert.False(missing.Ok);
        Assert.False(string.IsNullOrWhiteSpace(missing.Error));
        Assert.False(File.Exists(output));

        var csvPath = temp.Combine("valid.csv");
        File.WriteAllText(csvPath, "A,B\n1,2\n");
        var badDelimiter = PdfGenerator.CreateFromCsv(
            csvPath,
            temp.Combine("bad-delimiter.pdf"),
            new PdfCsvOptions { Delimiter = '"' });
        Assert.False(badDelimiter.Ok);
        Assert.False(string.IsNullOrWhiteSpace(badDelimiter.Error));

        var badPadding = PdfGenerator.CreateFromCsv(
            csvPath,
            temp.Combine("bad-padding.pdf"),
            new PdfCsvOptions { CellPadding = -1 });
        Assert.False(badPadding.Ok);

        var badHeight = PdfGenerator.CreateFromCsv(
            csvPath,
            temp.Combine("bad-height.pdf"),
            new PdfCsvOptions { Text = new PdfTextOptions { MarginTop = 420, MarginBottom = 420 } });
        Assert.False(badHeight.Ok);
        Assert.False(string.IsNullOrWhiteSpace(badHeight.Error));
    }
}
