using System.Collections.Concurrent;
using System.Globalization;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using PdfSharp.Drawing;
using PdfSharp.Fonts;
using PdfSharp.Pdf;

namespace Hn.Documents.Generation;

/// <summary>
/// 纯 C# 中文 PDF 生成（PDFsharp 6.2.0 + 自定义 IFontResolver，不依赖 reportlab/Office/外部程序）。
///
/// 版式能力：
/// <list type="bullet">
/// <item>A4 纵向（可配页面尺寸与边距）；中文按字折行、英文按单词折行，超长无空格字符串按字符强制折行；</item>
/// <item>按行高自动分页；空文本仍输出 1 页空白 A4 PDF；制表符转 4 个空格，其余控制字符（保留换行）剔除；</item>
/// <item>字体默认优先 <c>C:\Windows\Fonts\simhei.ttf</c>，缺失时尝试 <c>simfang.ttf</c>；
/// 指定的字体文件不存在/无可用字体/输出失败时返回 <see cref="PdfGenerationResult"/>（Ok=false，含可读 Error 与异常对象），
/// 不会留下半成品或临时文件；</item>
/// <item>CSV 生成简单表格文本：RFC 4180 引号字段、按列宽自动折行、分页并在每页重复表头、超高行跨页拆分。</item>
/// </list>
///
/// 并发：PDFsharp 的 <c>GlobalFontSettings.FontResolver</c> 是进程级状态，本类在进程内用单例解析器 + 互斥锁串行化生成；
/// 若调用方已安装其他解析器则返回明确失败，不覆盖别的组件配置。字体按内容 SHA-256 注册、永久保留（通常只有一两份中文字体）。
/// </summary>
public static class PdfGenerator
{
    private static readonly object GenerationGate = new();
    private static readonly PdfFontResolver Resolver = new();

    private static readonly string[] DefaultFontCandidates =
    {
        @"C:\Windows\Fonts\simhei.ttf",
        @"C:\Windows\Fonts\simfang.ttf",
    };

    /// <summary>
    /// 把纯文本按 A4 纵向（可配）排版生成 PDF：自动折行、自动分页、嵌入中文 TrueType 字体子集。
    /// 空文本/纯空白输出 1 页空白 PDF。失败时返回 Ok=false，不抛异常（含字体缺失、字体文件损坏、输出路径无效等）。
    /// </summary>
    /// <param name="text">要排版的文本；null 按空字符串处理。支持 <c>\n</c>、<c>\r\n</c>、<c>\r</c> 换行。</param>
    /// <param name="outputPdfPath">输出 PDF 路径；父目录不存在会自动创建。</param>
    /// <param name="options">字号、边距、行距、页面尺寸与字体路径；null 使用默认值。</param>
    public static PdfGenerationResult CreateFromText(string text, string outputPdfPath, PdfTextOptions? options = null)
    {
        var opt = options ?? new PdfTextOptions();
        var validationError = ValidateTextOptions(opt);
        if (validationError is not null)
        {
            return PdfGenerationResult.Fail(validationError);
        }

        if (!TryPrepareOutputPath(outputPdfPath, out var fullOutputPath, out var pathError))
        {
            return PdfGenerationResult.Fail(pathError);
        }

        if (!TryLoadFont(opt, out var fontPath, out var fontBytes, out var fontError))
        {
            return PdfGenerationResult.Fail(fontError);
        }

        var normalizedText = NormalizeText(text);
        return ExecuteLocked(fullOutputPath, opt, fontPath, fontBytes,
            (document, faceName) => RenderTextDocument(document, faceName, opt, normalizedText));
    }

    /// <summary>
    /// 读取 CSV 文件并生成简单表格 PDF（支持引号字段、字段内换行/逗号、按列宽折行、分页重复表头）。
    /// CSV 读取按 UTF-8（可带 BOM）解码，不做 GBK 探测；失败时返回 Ok=false，不抛异常。
    /// </summary>
    /// <param name="csvPath">CSV 文件路径。</param>
    /// <param name="outputPdfPath">输出 PDF 路径；父目录不存在会自动创建。</param>
    /// <param name="options">分隔符、表头、网格与字体版式选项；null 使用默认值。</param>
    public static PdfGenerationResult CreateFromCsv(string csvPath, string outputPdfPath, PdfCsvOptions? options = null)
    {
        var opt = options ?? new PdfCsvOptions();
        var textOptions = opt.Text ?? new PdfTextOptions();
        var validationError = ValidateTextOptions(textOptions);
        if (validationError is not null)
        {
            return PdfGenerationResult.Fail(validationError);
        }

        if (opt.Delimiter is '\r' or '\n' or '"' or '\0')
        {
            return PdfGenerationResult.Fail("CSV 分隔符无效：不能是换行、双引号或 NUL");
        }

        if (!double.IsFinite(opt.CellPadding) || opt.CellPadding < 0)
        {
            return PdfGenerationResult.Fail("单元格内边距必须为非负数");
        }

        if (!double.IsFinite(opt.CellHorizontalPadding) || opt.CellHorizontalPadding < 0)
        {
            return PdfGenerationResult.Fail("单元格左右内边距必须为非负数");
        }

        if (!double.IsFinite(opt.GridLineWidth) || opt.GridLineWidth <= 0)
        {
            return PdfGenerationResult.Fail("网格线宽必须为正数");
        }

        if (!TryParseHexColor(opt.HeaderBackgroundColor, out _)
            || !TryParseHexColor(opt.HeaderTextColor, out _)
            || !TryParseHexColor(opt.GridColor, out _))
        {
            return PdfGenerationResult.Fail("CSV 表格颜色必须为 #RRGGBB 格式");
        }

        var contentHeight = textOptions.PageHeight - textOptions.MarginTop - textOptions.MarginBottom;
        var lineHeight = textOptions.FontSize * textOptions.LineSpacing;
        if (contentHeight + 0.001 < lineHeight + 2 * opt.CellPadding)
        {
            return PdfGenerationResult.Fail("版心高度不足以容纳表格一行");
        }

        if (string.IsNullOrWhiteSpace(csvPath))
        {
            return PdfGenerationResult.Fail("CSV 路径为空");
        }

        string csvText;
        try
        {
            if (!File.Exists(csvPath))
            {
                return PdfGenerationResult.Fail($"CSV 文件不存在：{csvPath}");
            }

            csvText = TextFileDecoder.ReadTextAuto(csvPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                                       or NotSupportedException or SecurityException)
        {
            return PdfGenerationResult.Fail($"读取 CSV 失败：{ex.GetType().Name}: {ex.Message}", ex);
        }

        var rows = CsvTextParser.Parse(csvText, opt.Delimiter);

        if (!TryPrepareOutputPath(outputPdfPath, out var fullOutputPath, out var pathError))
        {
            return PdfGenerationResult.Fail(pathError);
        }

        if (!TryLoadFont(textOptions, out var fontPath, out var fontBytes, out var fontError))
        {
            return PdfGenerationResult.Fail(fontError);
        }

        return ExecuteLocked(fullOutputPath, textOptions, fontPath, fontBytes,
            (document, faceName) => RenderCsvDocument(document, faceName, opt, textOptions, rows));
    }

    private static PdfGenerationResult ExecuteLocked(
        string fullOutputPath,
        PdfTextOptions textOptions,
        string fontPath,
        byte[] fontBytes,
        Func<PdfDocument, string, int> render)
    {
        lock (GenerationGate)
        {
            if (!TryEnsureResolverLocked(out var resolverError))
            {
                return PdfGenerationResult.Fail(resolverError);
            }

            var faceName = Resolver.Register(fontBytes);
            var tempPath = fullOutputPath + ".tmp-" + Guid.NewGuid().ToString("N");
            try
            {
                int pageCount;
                using (var document = new PdfDocument())
                {
                    pageCount = render(document, faceName);
                    document.Save(tempPath);
                }

                File.Move(tempPath, fullOutputPath, overwrite: true);
                return new PdfGenerationResult(true, null, fullOutputPath, pageCount, fontPath);
            }
            catch (Exception ex)
            {
                return PdfGenerationResult.Fail($"生成 PDF 失败（{ex.GetType().Name}）：{ex.Message}", ex);
            }
            finally
            {
                TryDeleteFile(tempPath);
            }
        }
    }

    private static int RenderTextDocument(PdfDocument document, string faceName, PdfTextOptions options, string normalizedText)
    {
        var font = new XFont(faceName, options.FontSize, XFontStyleEx.Regular);
        var ascent = GetFontAscent(font);
        var lineHeight = options.FontSize * options.LineSpacing;
        var contentWidth = options.PageWidth - options.MarginLeft - options.MarginRight;
        var contentBottom = options.PageHeight - options.MarginBottom;
        var firstPage = AddPage(document, options);
        var pagesLines = new List<List<string>> { new() };
        var y = options.MarginTop;

        using (var measure = XGraphics.FromPdfPage(firstPage))
        {
            foreach (var paragraph in normalizedText.Split('\n'))
            {
                var lines = WrapParagraph(paragraph, font, measure, contentWidth);
                foreach (var line in lines)
                {
                    if (y + lineHeight > contentBottom + 0.001)
                    {
                        pagesLines.Add(new List<string>());
                        y = options.MarginTop;
                    }

                    pagesLines[^1].Add(line);
                    y += lineHeight;
                }
            }
        }

        for (var pageIndex = 0; pageIndex < pagesLines.Count; pageIndex++)
        {
            var page = pageIndex == 0 ? firstPage : AddPage(document, options);
            using var gfx = XGraphics.FromPdfPage(page);
            var lineY = options.MarginTop;
            foreach (var line in pagesLines[pageIndex])
            {
                if (line.Length > 0)
                {
                    // PDFsharp 的 XPoint.Y 是基线位置；版式按行盒顶部计算，绘制时下移 ascent。
                    gfx.DrawString(line, font, XBrushes.Black, new XPoint(options.MarginLeft, lineY + ascent));
                }

                lineY += lineHeight;
            }
        }

        return document.PageCount;
    }

    private sealed class TableRow
    {
        public TableRow(string[][] cells)
        {
            Cells = cells;
            var maxLines = 1;
            foreach (var cell in cells)
            {
                maxLines = Math.Max(maxLines, Math.Max(1, cell.Length));
            }

            TotalLines = maxLines;
        }

        public string[][] Cells { get; }

        public int TotalLines { get; }
    }

    private sealed record RowChunk(TableRow Row, int StartLine, int LineCount, bool IsHeader);

    private sealed class PagePlan
    {
        public List<(RowChunk Chunk, double Y)> Chunks { get; } = new();
    }

    private static int RenderCsvDocument(
        PdfDocument document,
        string faceName,
        PdfCsvOptions csvOptions,
        PdfTextOptions textOptions,
        List<List<string>> rows)
    {
        var font = new XFont(faceName, textOptions.FontSize, XFontStyleEx.Regular);
        var lineHeight = textOptions.FontSize * textOptions.LineSpacing;
        var padding = csvOptions.CellPadding;
        var horizontalPadding = csvOptions.CellHorizontalPadding;
        var contentWidth = textOptions.PageWidth - textOptions.MarginLeft - textOptions.MarginRight;
        var contentBottom = textOptions.PageHeight - textOptions.MarginBottom;
        var xStart = textOptions.MarginLeft;
        var yStart = textOptions.MarginTop;

        var firstPage = AddPage(document, textOptions);
        if (rows.Count == 0)
        {
            return document.PageCount;
        }

        var columnCount = rows.Max(row => row.Count);
        if (columnCount == 0)
        {
            return document.PageCount;
        }

        var normalized = new List<string[]>(rows.Count);
        foreach (var row in rows)
        {
            var cells = new string[columnCount];
            for (var c = 0; c < columnCount; c++)
            {
                cells[c] = c < row.Count ? NormalizeCell(row[c]) : string.Empty;
            }

            normalized.Add(cells);
        }

        var widths = Array.Empty<double>();
        var pagePlans = new List<PagePlan>();

        // 测量阶段与绘制阶段分开：先释放测量用的 XGraphics，再在同一页上创建绘制用的 XGraphics。
        using (var measure = XGraphics.FromPdfPage(firstPage))
        {
            // 先按各列最长内容求自然列宽，再按可用版心宽度等比压缩到不溢出。
            var natural = new double[columnCount];
            foreach (var row in normalized)
            {
                for (var c = 0; c < columnCount; c++)
                {
                    foreach (var paragraph in row[c].Split('\n'))
                    {
                        if (paragraph.Length > 0)
                        {
                            natural[c] = Math.Max(natural[c], measure.MeasureString(paragraph, font).Width);
                        }
                    }
                }
            }

            for (var c = 0; c < columnCount; c++)
            {
                natural[c] += 2 * horizontalPadding;
            }

            var minWidth = Math.Min(
                Math.Max(textOptions.FontSize * 1.5 + 2 * horizontalPadding, 12),
                contentWidth / columnCount);
            widths = FitColumnWidths(natural, contentWidth, minWidth);

            TableRow BuildRow(string[] cells)
            {
                var wrapped = new string[columnCount][];
                for (var c = 0; c < columnCount; c++)
                {
                    var innerWidth = Math.Max(1.0, widths[c] - 2 * padding);
                    wrapped[c] = WrapCell(cells[c], font, measure, innerWidth);
                }

                return new TableRow(wrapped);
            }

            var headerCells = csvOptions.HasHeader && normalized.Count > 0 ? normalized[0] : null;
            var bodyCells = csvOptions.HasHeader && normalized.Count > 0
                ? normalized.Skip(1).ToList()
                : normalized;

            var headerRow = headerCells is null ? null : BuildRow(headerCells);
            var bodyRows = bodyCells.Select(BuildRow).ToList();
            var contentHeight = textOptions.PageHeight - textOptions.MarginTop - textOptions.MarginBottom;

            double RowHeight(TableRow row) => Math.Max(1, row.TotalLines) * lineHeight + 2 * padding;

            var headerHeight = headerRow is null ? 0 : RowHeight(headerRow);

            // 表头本身高到挤不出一行正文时退化为普通行，保证每页都能推进（避免死循环）。
            if (headerRow is not null && headerHeight + lineHeight + 2 * padding > contentHeight + 0.001)
            {
                bodyRows.Insert(0, headerRow);
                headerRow = null;
                headerHeight = 0;
            }

            var currentPlan = new PagePlan();
            pagePlans.Add(currentPlan);
            var currentY = yStart;

            if (headerRow is not null)
            {
                currentPlan.Chunks.Add((new RowChunk(headerRow, 0, Math.Max(1, headerRow.TotalLines), true), currentY));
                currentY += headerHeight;
            }

            foreach (var row in bodyRows)
            {
                var totalLines = Math.Max(1, row.TotalLines);
                var startLine = 0;
                while (startLine < totalLines)
                {
                    var remaining = contentBottom - currentY;
                    var linesThatFit = (int)Math.Floor((remaining - 2 * padding + 1e-6) / lineHeight);
                    if (linesThatFit <= 0)
                    {
                        currentPlan = new PagePlan();
                        pagePlans.Add(currentPlan);
                        currentY = yStart;
                        if (headerRow is not null)
                        {
                            currentPlan.Chunks.Add((new RowChunk(headerRow, 0, Math.Max(1, headerRow.TotalLines), true), currentY));
                            currentY += headerHeight;
                        }

                        continue;
                    }

                    var drawLines = Math.Min(linesThatFit, totalLines - startLine);
                    currentPlan.Chunks.Add((new RowChunk(row, startLine, drawLines, false), currentY));
                    currentY += drawLines * lineHeight + 2 * padding;
                    startLine += drawLines;
                }
            }
        }

        if (pagePlans.Count == 0)
        {
            return document.PageCount;
        }

        using (var gfx = XGraphics.FromPdfPage(firstPage))
        {
            DrawCsvPage(gfx, pagePlans[0], xStart, widths, font, csvOptions, lineHeight, padding, horizontalPadding);
        }

        for (var pageIndex = 1; pageIndex < pagePlans.Count; pageIndex++)
        {
            var page = AddPage(document, textOptions);
            using var gfx = XGraphics.FromPdfPage(page);
            DrawCsvPage(gfx, pagePlans[pageIndex], xStart, widths, font, csvOptions, lineHeight, padding, horizontalPadding);
        }

        return document.PageCount;
    }

    private static void DrawCsvPage(
        XGraphics gfx,
        PagePlan plan,
        double xStart,
        double[] widths,
        XFont font,
        PdfCsvOptions csvOptions,
        double lineHeight,
        double padding,
        double horizontalPadding)
    {
        TryParseHexColor(csvOptions.HeaderBackgroundColor, out var headerBackgroundColor);
        TryParseHexColor(csvOptions.HeaderTextColor, out var headerTextColor);
        TryParseHexColor(csvOptions.GridColor, out var gridColor);
        var headerBackgroundBrush = new XSolidBrush(headerBackgroundColor);
        var headerTextBrush = new XSolidBrush(headerTextColor);
        var gridPen = new XPen(gridColor, csvOptions.GridLineWidth);
        foreach (var (chunk, y) in plan.Chunks)
        {
            DrawRowChunk(
                gfx,
                chunk.Row,
                chunk.StartLine,
                chunk.LineCount,
                xStart,
                y,
                widths,
                font,
                csvOptions,
                lineHeight,
                padding,
                horizontalPadding,
                headerBackgroundBrush,
                headerTextBrush,
                gridPen,
                chunk.IsHeader);
        }
    }

    private static void DrawRowChunk(
        XGraphics gfx,
        TableRow row,
        int startLine,
        int lineCount,
        double x,
        double y,
        double[] widths,
        XFont font,
        PdfCsvOptions csvOptions,
        double lineHeight,
        double padding,
        double horizontalPadding,
        XBrush headerBackgroundBrush,
        XBrush headerTextBrush,
        XPen gridPen,
        bool isHeader)
    {
        var ascent = GetFontAscent(font);
        var chunkHeight = lineCount * lineHeight + 2 * padding;
        var totalWidth = widths.Sum();

        if (isHeader && csvOptions.DrawGrid)
        {
            gfx.DrawRectangle(headerBackgroundBrush, x, y, totalWidth, chunkHeight);
        }

        var textBrush = isHeader ? headerTextBrush : XBrushes.Black;
        var columnX = x;
        for (var c = 0; c < widths.Length; c++)
        {
            var lines = row.Cells[c];
            for (var k = 0; k < lineCount; k++)
            {
                var lineIndex = startLine + k;
                if (lineIndex < lines.Length && lines[lineIndex].Length > 0)
                {
                    gfx.DrawString(
                        lines[lineIndex],
                        font,
                        textBrush,
                        new XPoint(columnX + horizontalPadding, y + padding + k * lineHeight + ascent));
                }
            }

            columnX += widths[c];
        }

        if (!csvOptions.DrawGrid)
        {
            return;
        }

        gfx.DrawLine(gridPen, x, y, x + totalWidth, y);
        gfx.DrawLine(gridPen, x, y + chunkHeight, x + totalWidth, y + chunkHeight);
        columnX = x;
        for (var c = 0; c <= widths.Length; c++)
        {
            gfx.DrawLine(gridPen, columnX, y, columnX, y + chunkHeight);
            if (c < widths.Length)
            {
                columnX += widths[c];
            }
        }
    }

    private static bool TryParseHexColor(string? text, out XColor color)
    {
        color = XColors.Black;
        if (text is null || text.Length != 7 || text[0] != '#')
        {
            return false;
        }

        if (!byte.TryParse(text.AsSpan(1, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var red)
            || !byte.TryParse(text.AsSpan(3, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var green)
            || !byte.TryParse(text.AsSpan(5, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var blue))
        {
            return false;
        }

        color = XColor.FromArgb(255, red, green, blue);
        return true;
    }

    /// <summary>按自然列宽计算最终列宽：总宽超出版心时优先压缩宽列，必要时整体等比缩放。</summary>
    private static double[] FitColumnWidths(double[] naturalWidths, double availableWidth, double minWidth)
    {
        var count = naturalWidths.Length;
        var result = new double[count];
        for (var i = 0; i < count; i++)
        {
            result[i] = Math.Max(1.0, Math.Min(naturalWidths[i], availableWidth));
        }

        var min = Math.Max(0, Math.Min(minWidth, availableWidth / Math.Max(1, count)));
        for (var iteration = 0; iteration < 16; iteration++)
        {
            var total = result.Sum();
            if (total <= availableWidth + 1e-6)
            {
                break;
            }

            var excess = total - availableWidth;
            var reducible = 0.0;
            for (var i = 0; i < count; i++)
            {
                if (result[i] > min)
                {
                    reducible += result[i] - min;
                }
            }

            if (reducible <= 1e-9)
            {
                var scale = availableWidth / total;
                for (var i = 0; i < count; i++)
                {
                    result[i] *= scale;
                }

                break;
            }

            var cutRatio = Math.Min(1.0, excess / reducible);
            for (var i = 0; i < count; i++)
            {
                if (result[i] > min)
                {
                    result[i] -= (result[i] - min) * cutRatio;
                }
            }
        }

        return result;
    }

    private static string[] WrapCell(string cell, XFont font, XGraphics gfx, double maxWidth)
    {
        var lines = new List<string>();
        foreach (var paragraph in cell.Split('\n'))
        {
            lines.AddRange(WrapParagraph(paragraph, font, gfx, maxWidth));
        }

        if (lines.Count == 0)
        {
            lines.Add(string.Empty);
        }

        return lines.ToArray();
    }

    /// <summary>
    /// 段落折行：中文/全角字符按字符断行，英文按单词断行，超长单词按字符拆分；
    /// 自动换行处丢弃行首空格。空段落返回一个空行（保留显式空行占位）。
    /// </summary>
    private static List<string> WrapParagraph(string paragraph, XFont font, XGraphics gfx, double maxWidth)
    {
        var lines = new List<string>();
        if (paragraph.Length == 0)
        {
            lines.Add(string.Empty);
            return lines;
        }

        var line = new StringBuilder();
        var lineWidth = 0.0;
        var atParagraphStart = true;

        void FlushLine()
        {
            lines.Add(line.ToString().TrimEnd(' ', '\t', '\u3000'));
            line.Clear();
            lineWidth = 0;
        }

        foreach (var (tokenText, isSpace) in TokenizeParagraph(paragraph))
        {
            var tokenWidth = gfx.MeasureString(tokenText, font).Width;

            if (isSpace)
            {
                if (line.Length == 0 && !atParagraphStart)
                {
                    // 自动换行后的行首空格不保留，避免出现空缩进。
                    continue;
                }

                if (lineWidth + tokenWidth <= maxWidth + 0.001)
                {
                    line.Append(tokenText);
                    lineWidth += tokenWidth;
                }
                else if (line.Length > 0)
                {
                    FlushLine();
                }

                atParagraphStart = false;
                continue;
            }

            if (lineWidth + tokenWidth <= maxWidth + 0.001)
            {
                line.Append(tokenText);
                lineWidth += tokenWidth;
                atParagraphStart = false;
                continue;
            }

            if (line.Length > 0)
            {
                FlushLine();
            }

            if (tokenWidth <= maxWidth + 0.001)
            {
                line.Append(tokenText);
                lineWidth = tokenWidth;
                atParagraphStart = false;
                continue;
            }

            // 单词本身比整行还宽：按字符（保持代理对完整）强制拆分。
            foreach (var unit in EnumerateTextUnits(tokenText))
            {
                var unitWidth = gfx.MeasureString(unit, font).Width;
                if (line.Length > 0 && lineWidth + unitWidth > maxWidth + 0.001)
                {
                    FlushLine();
                }

                line.Append(unit);
                lineWidth += unitWidth;
            }

            atParagraphStart = false;
        }

        if (line.Length > 0 || lines.Count == 0)
        {
            FlushLine();
        }

        return lines;
    }

    private static List<(string Text, bool IsSpace)> TokenizeParagraph(string paragraph)
    {
        var tokens = new List<(string Text, bool IsSpace)>();
        var i = 0;
        while (i < paragraph.Length)
        {
            if (char.IsWhiteSpace(paragraph[i]))
            {
                var start = i;
                while (i < paragraph.Length && char.IsWhiteSpace(paragraph[i]))
                {
                    i++;
                }

                tokens.Add((paragraph[start..i], true));
                continue;
            }

            if (IsCjkBreakableAt(paragraph, i, out var cjkLength))
            {
                tokens.Add((paragraph.Substring(i, cjkLength), false));
                i += cjkLength;
                continue;
            }

            var wordStart = i;
            while (i < paragraph.Length)
            {
                if (char.IsWhiteSpace(paragraph[i]) || IsCjkBreakableAt(paragraph, i, out _))
                {
                    break;
                }

                i += TextUnitLengthAt(paragraph, i);
            }

            tokens.Add((paragraph[wordStart..i], false));
        }

        return tokens;
    }

    private static bool IsCjkBreakableAt(string text, int index, out int length)
    {
        var codePoint = CodePointAt(text, index, out length);
        return IsCjkBreakableCodePoint(codePoint);
    }

    private static bool IsCjkBreakableCodePoint(int codePoint)
    {
        return codePoint is >= 0x2E80 and <= 0x9FFF
            or >= 0xAC00 and <= 0xD7AF
            or >= 0xF900 and <= 0xFAFF
            or >= 0xFE30 and <= 0xFE4F
            or >= 0xFF00 and <= 0xFFEF
            or >= 0x20000 and <= 0x3FFFF;
    }

    private static int TextUnitLengthAt(string text, int index)
    {
        return char.IsHighSurrogate(text[index])
               && index + 1 < text.Length
               && char.IsLowSurrogate(text[index + 1])
            ? 2
            : 1;
    }

    private static int CodePointAt(string text, int index, out int length)
    {
        length = TextUnitLengthAt(text, index);
        return length == 2
            ? char.ConvertToUtf32(text[index], text[index + 1])
            : text[index];
    }

    private static IEnumerable<string> EnumerateTextUnits(string text)
    {
        var index = 0;
        while (index < text.Length)
        {
            var length = TextUnitLengthAt(text, index);
            yield return text.Substring(index, length);
            index += length;
        }
    }

    /// <summary>统一换行、制表符转 4 空格、去 BOM 与除换行外的控制字符。</summary>
    private static string NormalizeText(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var builder = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (ch == '\r')
            {
                if (i + 1 < text.Length && text[i + 1] == '\n')
                {
                    i++;
                }

                builder.Append('\n');
            }
            else if (ch == '\t')
            {
                builder.Append("    ");
            }
            else if (ch == '\uFEFF')
            {
                // 丢弃 BOM。
            }
            else if (char.IsControl(ch) && ch != '\n')
            {
                // 丢弃 NUL 等不可见控制字符，避免 PDF 文本绘制异常。
            }
            else
            {
                builder.Append(ch);
            }
        }

        return builder.ToString();
    }

    private static string NormalizeCell(string? cell)
    {
        if (string.IsNullOrEmpty(cell))
        {
            return string.Empty;
        }

        var builder = new StringBuilder(cell.Length);
        for (var i = 0; i < cell.Length; i++)
        {
            var ch = cell[i];
            if (ch == '\r')
            {
                if (i + 1 < cell.Length && cell[i + 1] == '\n')
                {
                    i++;
                }

                builder.Append('\n');
            }
            else if (ch == '\t')
            {
                builder.Append("    ");
            }
            else if (ch == '\uFEFF')
            {
                // 丢弃 BOM。
            }
            else if (char.IsControl(ch) && ch != '\n')
            {
                // 丢弃控制字符。
            }
            else
            {
                builder.Append(ch);
            }
        }

        return builder.ToString();
    }

    private static string? ValidateTextOptions(PdfTextOptions options)
    {
        if (!IsPositiveFinite(options.PageWidth) || !IsPositiveFinite(options.PageHeight))
        {
            return "页面宽度与高度必须为正数";
        }

        if (!IsPositiveFinite(options.FontSize))
        {
            return "字号必须为正数";
        }

        if (!IsPositiveFinite(options.LineSpacing))
        {
            return "行距倍数必须为正数";
        }

        if (!IsNonNegativeFinite(options.MarginLeft)
            || !IsNonNegativeFinite(options.MarginRight)
            || !IsNonNegativeFinite(options.MarginTop)
            || !IsNonNegativeFinite(options.MarginBottom))
        {
            return "页边距必须为非负数";
        }

        var contentWidth = options.PageWidth - options.MarginLeft - options.MarginRight;
        if (!(contentWidth > 0))
        {
            return "左右页边距过大，版心宽度必须大于 0";
        }

        var contentHeight = options.PageHeight - options.MarginTop - options.MarginBottom;
        if (!(contentHeight > 0))
        {
            return "上下页边距过大，版心高度必须大于 0";
        }

        if (contentHeight + 0.001 < options.FontSize * options.LineSpacing)
        {
            return "版心高度不足以容纳一行文字";
        }

        return null;
    }

    private static bool IsPositiveFinite(double value) => double.IsFinite(value) && value > 0;

    private static bool IsNonNegativeFinite(double value) => double.IsFinite(value) && value >= 0;

    private static bool TryPrepareOutputPath(string? outputPdfPath, out string fullPath, out string error)
    {
        fullPath = string.Empty;
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(outputPdfPath))
        {
            error = "输出 PDF 路径为空";
            return false;
        }

        try
        {
            fullPath = Path.GetFullPath(outputPdfPath);
            if (Directory.Exists(fullPath))
            {
                error = $"输出路径是目录：{fullPath}";
                return false;
            }

            var directory = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException
                                       or IOException or UnauthorizedAccessException or SecurityException)
        {
            error = $"无法准备输出路径：{ex.GetType().Name}: {ex.Message}";
            return false;
        }
    }

    private static bool TryLoadFont(
        PdfTextOptions options,
        out string fontPath,
        out byte[] fontBytes,
        out string error)
    {
        fontPath = string.Empty;
        fontBytes = [];
        error = string.Empty;
        string? resolvedPath = null;

        if (!string.IsNullOrWhiteSpace(options.FontPath))
        {
            if (File.Exists(options.FontPath))
            {
                resolvedPath = options.FontPath;
            }
            else
            {
                error = $"指定的字体文件不存在：{options.FontPath}";
                return false;
            }
        }
        else
        {
            // null = 未指定，使用默认候选；显式空列表 = 不使用任何候选（返回失败）。
            var candidates = options.FontCandidates ?? DefaultFontCandidates;
            var tried = new List<string>();
            foreach (var candidate in candidates)
            {
                if (string.IsNullOrWhiteSpace(candidate))
                {
                    continue;
                }

                tried.Add(candidate);
                if (File.Exists(candidate))
                {
                    resolvedPath = candidate;
                    break;
                }
            }

            if (resolvedPath is null)
            {
                error = "未找到可用的中文 TrueType 字体，已尝试：" + string.Join("；", tried);
                return false;
            }
        }

        try
        {
            fontBytes = File.ReadAllBytes(resolvedPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                                       or NotSupportedException or SecurityException)
        {
            error = $"读取字体文件失败（{resolvedPath}）：{ex.GetType().Name}: {ex.Message}";
            return false;
        }

        if (fontBytes.Length == 0)
        {
            error = $"字体文件为空：{resolvedPath}";
            return false;
        }

        fontPath = resolvedPath;
        return true;
    }

    private static bool TryEnsureResolverLocked(out string error)
    {
        try
        {
            var current = GlobalFontSettings.FontResolver;
            if (current is null)
            {
                GlobalFontSettings.FontResolver = Resolver;
            }
            else if (!ReferenceEquals(current, Resolver))
            {
                error = "PDFsharp 已配置其他字体解析器（GlobalFontSettings.FontResolver），无法安装 Hn.Documents 的字体解析器";
                return false;
            }

            error = string.Empty;
            return true;
        }
        catch (Exception ex)
        {
            error = $"安装 PDFsharp 字体解析器失败：{ex.GetType().Name}: {ex.Message}";
            return false;
        }
    }

    private static PdfPage AddPage(PdfDocument document, PdfTextOptions options)
    {
        var page = document.AddPage();
        page.Width = XUnit.FromPoint(options.PageWidth);
        page.Height = XUnit.FromPoint(options.PageHeight);
        return page;
    }

    /// <summary>从字体度量取 ascent（点）；PDFsharp 的 DrawString 以基线定位，版式需要按行盒顶部换算。</summary>
    private static double GetFontAscent(XFont font)
    {
        try
        {
            var metrics = font.Metrics;
            if (metrics is not null && metrics.UnitsPerEm > 0 && metrics.Ascent > 0)
            {
                var ascent = font.Size * metrics.Ascent / metrics.UnitsPerEm;
                if (double.IsFinite(ascent) && ascent > 0)
                {
                    return ascent;
                }
            }
        }
        catch (Exception)
        {
            // 退化到经验值，保证排版不因字体度量读取失败而崩溃。
        }

        return font.Size * 0.8;
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception)
        {
            // 清理临时文件失败不覆盖主流程的错误/结果。
        }
    }

    /// <summary>PDFsharp 进程级字体解析器：按内容哈希注册字体字节，返回唯一 faceName 供 XFont 解析。</summary>
    private sealed class PdfFontResolver : IFontResolver
    {
        private readonly ConcurrentDictionary<string, byte[]> _fonts = new(StringComparer.Ordinal);

        public string Register(byte[] fontBytes)
        {
            var hash = SHA256.HashData(fontBytes);
            var faceName = "HnDocFont_" + Convert.ToHexString(hash.AsSpan(0, 8));
            _fonts.TryAdd(faceName, fontBytes);
            return faceName;
        }

        public FontResolverInfo? ResolveTypeface(string familyName, bool isBold, bool isItalic)
        {
            return _fonts.ContainsKey(familyName) ? new FontResolverInfo(familyName) : null;
        }

        public byte[]? GetFont(string faceName)
        {
            return _fonts.TryGetValue(faceName, out var bytes) ? bytes : null;
        }
    }
}
