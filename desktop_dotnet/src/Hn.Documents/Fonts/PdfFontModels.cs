namespace Hn.Documents.Fonts;

/// <summary>一份 PDF 中单个字体的结构化信息。</summary>
/// <param name="Name">去掉了 6 位子集前缀（如 <c>ABCDEF+</c>）和首尾空白后的字体名。</param>
/// <param name="Subtype">字体子类型；Type0 组合为 <c>Type0/CIDFontType0</c>、<c>Type0/CIDFontType2</c> 等。</param>
/// <param name="Embedded">是否嵌入字形数据：FontDescriptor 的 FontFile/FontFile2/FontFile3 存在非空流；Type3 恒为 true。</param>
/// <param name="IsType3">是否 Type3 字体（字形由页面内容流中的绘制指令组成，没有独立字体文件，可按可打印处理）。</param>
public sealed record PdfFontInfo(string Name, string Subtype, bool Embedded, bool IsType3);

/// <summary>某一页引用的字体列表（页内按字体名去重，保留首次出现顺序）。</summary>
/// <param name="PageNumber">从 1 开始的页号。</param>
/// <param name="Fonts">该页引用的字体。</param>
public sealed record PdfPageFonts(int PageNumber, IReadOnlyList<PdfFontInfo> Fonts);

/// <summary>
/// 整份 PDF 的字体汇总：所有列表按字体名去重并保持首次出现顺序。
/// </summary>
/// <param name="Fonts">去重后的字体明细。</param>
/// <param name="UsedFontNames">引用到的字体名（包含嵌入、非嵌入与 Type3）。</param>
/// <param name="NonEmbeddedFontNames">未嵌入且非 Type3 的字体名（这些字体会被渲染器替换）。</param>
/// <param name="MissingFontNames">未嵌入、非 Type3 且 isInstalled 返回 false 的字体名；未提供 isInstalled 时恒为空。</param>
/// <param name="Pages">每页的字体列表（每页一条，即使该页没有字体）。</param>
public sealed record PdfFontSummary(
    IReadOnlyList<PdfFontInfo> Fonts,
    IReadOnlyList<string> UsedFontNames,
    IReadOnlyList<string> NonEmbeddedFontNames,
    IReadOnlyList<string> MissingFontNames,
    IReadOnlyList<PdfPageFonts> Pages)
{
    /// <summary>解析失败或无字体时的空汇总。</summary>
    public static PdfFontSummary Empty { get; } = new([], [], [], [], []);

    /// <summary>PDF 总页数（等于 <see cref="Pages"/> 的条数）。</summary>
    public int PageCount => Pages.Count;
}

/// <summary>
/// 字体检查结果。损坏、加密或根本无法打开的 PDF 不会抛出异常，而是返回 <see cref="Ok"/> = false 和可读的 <see cref="Error"/>。
/// </summary>
/// <param name="Ok">是否成功解析。</param>
/// <param name="Error">失败原因；成功时为 null。</param>
/// <param name="Summary">字体汇总；失败时为空汇总。</param>
public sealed record PdfFontInspectResult(bool Ok, string? Error, PdfFontSummary Summary)
{
    /// <summary>去重后的字体明细。</summary>
    public IReadOnlyList<PdfFontInfo> Fonts => Summary.Fonts;

    /// <summary>每页字体列表。</summary>
    public IReadOnlyList<PdfPageFonts> Pages => Summary.Pages;

    /// <summary>引用到的字体名（去重，保持首次出现顺序）。</summary>
    public IReadOnlyList<string> UsedFontNames => Summary.UsedFontNames;

    /// <summary>未嵌入且非 Type3 的字体名（去重，保持首次出现顺序）。</summary>
    public IReadOnlyList<string> NonEmbeddedFontNames => Summary.NonEmbeddedFontNames;

    /// <summary>未嵌入、非 Type3 且本机未安装的字体名（去重）；未传入 isInstalled 时为空。</summary>
    public IReadOnlyList<string> MissingFontNames => Summary.MissingFontNames;

    /// <summary>PDF 总页数。</summary>
    public int PageCount => Summary.PageCount;

    /// <summary>构造成功结果。</summary>
    public static PdfFontInspectResult Success(PdfFontSummary summary) => new(true, null, summary);

    /// <summary>构造失败结果。</summary>
    public static PdfFontInspectResult Fail(string error) => new(false, error, PdfFontSummary.Empty);
}
