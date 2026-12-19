namespace Hn.Documents.Generation;

/// <summary>纯文本生成 PDF 的版式选项（单位均为 PDF 点，1 英寸 = 72 点）。</summary>
public sealed record PdfTextOptions
{
    /// <summary>A4 纵向宽度（595.276 点）。</summary>
    public const double DefaultPageWidth = 595.276;

    /// <summary>A4 纵向高度（841.89 点）。</summary>
    public const double DefaultPageHeight = 841.89;

    /// <summary>默认页边距 56.7 点（约 2 厘米）。</summary>
    public const double DefaultMargin = 56.7;

    /// <summary>正文字号（点），默认 11。</summary>
    public double FontSize { get; init; } = 11;

    /// <summary>左页边距（点），默认 56.7。</summary>
    public double MarginLeft { get; init; } = DefaultMargin;

    /// <summary>右页边距（点），默认 56.7。</summary>
    public double MarginRight { get; init; } = DefaultMargin;

    /// <summary>上页边距（点），默认 56.7。</summary>
    public double MarginTop { get; init; } = DefaultMargin;

    /// <summary>下页边距（点），默认 56.7。</summary>
    public double MarginBottom { get; init; } = DefaultMargin;

    /// <summary>行距倍数（相对于字号），默认 1.5。</summary>
    public double LineSpacing { get; init; } = 1.5;

    /// <summary>页面宽度（点），默认 A4 纵向 595.276。</summary>
    public double PageWidth { get; init; } = DefaultPageWidth;

    /// <summary>页面高度（点），默认 A4 纵向 841.89。</summary>
    public double PageHeight { get; init; } = DefaultPageHeight;

    /// <summary>
    /// 显式指定的 TrueType 字体文件路径。指定后只使用该文件，不会回落到默认候选；
    /// 文件不存在时生成返回明确失败。为 null 时按 <see cref="FontCandidates"/> 顺序探测默认字体。
    /// </summary>
    public string? FontPath { get; init; }

    /// <summary>
    /// 默认字体候选（按顺序取第一个存在的文件）。未指定时为
    /// <c>C:\Windows\Fonts\simhei.ttf</c>、<c>C:\Windows\Fonts\simfang.ttf</c>；显式传空列表表示不使用任何候选（生成失败）。
    /// 仅在 <see cref="FontPath"/> 为空时生效。
    /// </summary>
    public IReadOnlyList<string>? FontCandidates { get; init; }
}

/// <summary>CSV 生成 PDF 表格的选项。</summary>
public sealed record PdfCsvOptions
{
    /// <summary>字段分隔符，默认逗号；支持分号、制表符等单字符分隔符。</summary>
    public char Delimiter { get; init; } = ',';

    /// <summary>第一行是否为表头；表头在多页表格的每一页顶部重复绘制（极端超高表头退化为普通行）。</summary>
    public bool HasHeader { get; init; } = true;

    /// <summary>是否绘制网格线与表头浅灰底色。</summary>
    public bool DrawGrid { get; init; } = true;

    /// <summary>单元格上下内边距（点），默认 2，对齐 Python CSV 表格 TOPPADDING/BOTTOMPADDING=2。</summary>
    public double CellPadding { get; init; } = 2;

    /// <summary>单元格左右内边距（点），默认 4，对齐 Python CSV 表格 LEFTPADDING/RIGHTPADDING=4。</summary>
    public double CellHorizontalPadding { get; init; } = 4;

    /// <summary>表头背景色（#RRGGBB），默认 #45475A（Python TableStyle BACKGROUND）。</summary>
    public string HeaderBackgroundColor { get; init; } = "#45475A";

    /// <summary>表头文字色（#RRGGBB），默认 #FFFFFF（Python TEXTCOLOR white）。</summary>
    public string HeaderTextColor { get; init; } = "#FFFFFF";

    /// <summary>网格线颜色（#RRGGBB），默认 #888888（Python GRID color）。</summary>
    public string GridColor { get; init; } = "#888888";

    /// <summary>网格线宽（点），默认 0.5（Python GRID width）。</summary>
    public double GridLineWidth { get; init; } = 0.5;

    /// <summary>CSV 默认四边页边距：10 毫米（28.3464567 点），对齐 Python landscape(A4) + 10mm。</summary>
    public const double DefaultCsvMargin = 10 * 72 / 25.4;

    /// <summary>
    /// 表格使用的文字版式：默认 A4 横版（841.89×595.276 点）、四边 10mm 边距、字号 8 点，
    /// 对齐 Python converter._convert_csv_to_pdf 的 landscape(A4) + 10mm + FONTSIZE 8。
    /// </summary>
    public PdfTextOptions Text { get; init; } = new()
    {
        FontSize = 8,
        MarginLeft = DefaultCsvMargin,
        MarginRight = DefaultCsvMargin,
        MarginTop = DefaultCsvMargin,
        MarginBottom = DefaultCsvMargin,
        PageWidth = 841.89,
        PageHeight = 595.276,
    };
}
