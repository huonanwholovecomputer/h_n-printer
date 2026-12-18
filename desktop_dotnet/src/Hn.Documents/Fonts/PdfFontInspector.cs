using System.Security;
using System.Text.RegularExpressions;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Tokens;

namespace Hn.Documents.Fonts;

/// <summary>
/// 纯 C# PDF 字体结构检查（基于 PdfPig 的 Token 层，不依赖 MuPDF/PyMuPDF）。
///
/// 语义与 Python <c>font_check._fonts_in_pdf_detail</c> 对齐：
/// <list type="bullet">
/// <item>遍历每页的 <c>Resources → Font</c> 字体字典（并沿 <c>Parent</c> 继承链补全缺失的 Resources，
/// 同时尽力扫描页面 Form XObject 内的字体）；</item>
/// <item>Type0 字体读取 <c>DescendantFonts</c> 第一个后代，得到 <c>Type0/CIDFontTypeX</c> 子类型与嵌套的 FontDescriptor；</item>
/// <item>嵌入判定只看 FontDescriptor 的 <c>FontFile</c>/<c>FontFile2</c>/<c>FontFile3</c> 是否指向非空流；</item>
/// <item>Type3 的字形是内容流里的绘制指令，没有独立字体文件，因此视为 <c>Embedded = true</c>，
/// 永远不进入 <c>NonEmbeddedFontNames</c> / <c>MissingFontNames</c>；</item>
/// <item>字体名去掉 6 位大写子集前缀（<c>ABCDEF+</c>）后按名去重，保留首次出现顺序；同名多处引用只出一行。</item>
/// </list>
///
/// 使用说明：
/// <list type="bullet">
/// <item><c>isInstalled</c> 只对“非嵌入且非 Type3”的字体调用（传入的是去掉子集前缀的字体名），返回 false 表示本机缺字体；
/// 未传入时 <c>MissingFontNames</c> 恒为空列表（不做 Base14 白名单或系统字体枚举，这些属于调用方/后续迁移范围）。</item>
/// <item>损坏、加密或无法打开的 PDF 返回 <c>Ok = false</c> 与可读的 <c>Error</c>，不抛异常；
/// 单个坏字体资源/坏页会跳过，不拖垮整份文件。异常只可能来自调用方传入的 <c>isInstalled</c> 回调本身。</item>
/// </list>
/// </summary>
public static class PdfFontInspector
{
    private const int MaxResolveDepth = 32;
    private const int MaxInheritanceDepth = 64;

    private static readonly Regex SubsetPrefix = new(
        @"^[A-Z]{6}\+",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>检查指定路径的 PDF 文件字体；打不开/损坏时返回失败结果而不抛出。</summary>
    /// <param name="pdfPath">PDF 文件路径。</param>
    /// <param name="isInstalled">本机字体是否已安装的判定函数；只对非嵌入且非 Type3 的字体调用。为 null 时 MissingFontNames 为空。</param>
    public static PdfFontInspectResult Inspect(string pdfPath, Func<string, bool>? isInstalled = null)
    {
        if (string.IsNullOrWhiteSpace(pdfPath))
        {
            return PdfFontInspectResult.Fail("PDF 路径为空");
        }

        byte[] bytes;
        try
        {
            if (!File.Exists(pdfPath))
            {
                return PdfFontInspectResult.Fail($"PDF 文件不存在：{pdfPath}");
            }

            bytes = File.ReadAllBytes(pdfPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                                       or NotSupportedException or SecurityException)
        {
            return PdfFontInspectResult.Fail($"读取 PDF 失败：{ex.GetType().Name}: {ex.Message}");
        }

        return InspectCore(bytes, isInstalled);
    }

    /// <summary>检查内存中的 PDF 字节；损坏或为空时返回失败结果而不抛出。</summary>
    /// <param name="pdfBytes">完整 PDF 字节。</param>
    /// <param name="isInstalled">本机字体是否已安装的判定函数；只对非嵌入且非 Type3 的字体调用。为 null 时 MissingFontNames 为空。</param>
    public static PdfFontInspectResult Inspect(byte[] pdfBytes, Func<string, bool>? isInstalled = null)
    {
        if (pdfBytes is null || pdfBytes.Length == 0)
        {
            return PdfFontInspectResult.Fail("PDF 字节为空");
        }

        return InspectCore(pdfBytes, isInstalled);
    }

    /// <summary>检查流中的 PDF（从流当前位置读到末尾，复制后解析，不关闭也不归还调用方的流）；损坏时返回失败结果而不抛出。</summary>
    /// <param name="stream">PDF 数据流。</param>
    /// <param name="isInstalled">本机字体是否已安装的判定函数；只对非嵌入且非 Type3 的字体调用。为 null 时 MissingFontNames 为空。</param>
    public static PdfFontInspectResult Inspect(Stream stream, Func<string, bool>? isInstalled = null)
    {
        if (stream is null)
        {
            return PdfFontInspectResult.Fail("PDF 数据流为空");
        }

        try
        {
            using var buffer = new MemoryStream();
            stream.CopyTo(buffer);
            if (buffer.Length == 0)
            {
                return PdfFontInspectResult.Fail("PDF 字节为空");
            }

            return InspectCore(buffer.ToArray(), isInstalled);
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException or ObjectDisposedException
                                       or ArgumentException)
        {
            return PdfFontInspectResult.Fail($"读取 PDF 流失败：{ex.GetType().Name}: {ex.Message}");
        }
    }

    private static PdfFontInspectResult InspectCore(byte[] bytes, Func<string, bool>? isInstalled)
    {
        List<PdfFontInfo> fonts;
        List<PdfPageFonts> pages;

        try
        {
            using var document = PdfDocument.Open(bytes);
            if (document.IsEncrypted)
            {
                return PdfFontInspectResult.Fail("PDF 已加密，无法检查字体");
            }

            fonts = new List<PdfFontInfo>();
            var fontIndex = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            pages = new List<PdfPageFonts>();

            var pageNumber = 0;
            foreach (var page in document.GetPages())
            {
                pageNumber++;
                var pageFonts = new List<PdfFontInfo>();
                try
                {
                    var resources = GetPageResources(document, page.Dictionary);
                    if (resources is not null)
                    {
                        var collected = CollectFonts(document, resources);
                        var pageIndex = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                        foreach (var font in collected)
                        {
                            AddOrMerge(pageFonts, pageIndex, font);
                        }
                    }
                }
                catch (Exception)
                {
                    // 单页结构损坏时该页字体记为空，继续检查其余页面。
                }

                pages.Add(new PdfPageFonts(pageNumber, pageFonts));
                foreach (var font in pageFonts)
                {
                    AddOrMerge(fonts, fontIndex, font);
                }
            }
        }
        catch (Exception ex)
        {
            return PdfFontInspectResult.Fail($"解析 PDF 失败：{ex.GetType().Name}: {ex.Message}");
        }

        var used = fonts.Select(font => font.Name).ToList();
        var nonEmbedded = fonts
            .Where(font => !font.IsType3 && !font.Embedded)
            .Select(font => font.Name)
            .ToList();

        // 回调放在解析 try 之外：PDF 问题一律返回失败结果，但调用方回调自身的异常不被吞掉。
        var missing = new List<string>();
        if (isInstalled is not null)
        {
            foreach (var font in fonts)
            {
                if (font.IsType3 || font.Embedded)
                {
                    continue;
                }

                if (!isInstalled(font.Name))
                {
                    missing.Add(font.Name);
                }
            }
        }

        var summary = new PdfFontSummary(fonts, used, nonEmbedded, missing, pages);
        return PdfFontInspectResult.Success(summary);
    }

    /// <summary>
    /// 同名多引用合并为一行：保留首次出现的顺序、Subtype 与 Name；
    /// Embedded 与 IsType3 取更保守的交集（只要有一处未嵌入就不算嵌入，只要有一处不是 Type3 就不算 Type3）。
    /// </summary>
    private static void AddOrMerge(List<PdfFontInfo> list, Dictionary<string, int> index, PdfFontInfo info)
    {
        if (index.TryGetValue(info.Name, out var existingIndex))
        {
            var existing = list[existingIndex];
            var merged = existing with
            {
                Embedded = existing.Embedded && info.Embedded,
                IsType3 = existing.IsType3 && info.IsType3,
            };
            if (!Equals(merged, existing))
            {
                list[existingIndex] = merged;
            }

            return;
        }

        index[info.Name] = list.Count;
        list.Add(info);
    }

    /// <summary>读取页面 Resources；页面自身没有时沿 Parent 链继承（PDF 规范允许 Resources 挂在 Pages 节点上）。</summary>
    private static DictionaryToken? GetPageResources(PdfDocument document, DictionaryToken pageDictionary)
    {
        var dictionary = pageDictionary;
        var visited = new HashSet<DictionaryToken>(ReferenceEqualityComparer.Instance);
        for (var depth = 0; depth < MaxInheritanceDepth; depth++)
        {
            if (!visited.Add(dictionary))
            {
                break;
            }

            try
            {
                if (TryGetValue(document, dictionary, "Resources", out var token) && token is DictionaryToken resources)
                {
                    return resources;
                }

                if (TryGetValue(document, dictionary, "Parent", out var parent) && parent is DictionaryToken parentDictionary)
                {
                    dictionary = parentDictionary;
                    continue;
                }
            }
            catch (Exception)
            {
                return null;
            }

            break;
        }

        return null;
    }

    /// <summary>从一个 Resources 字典开始收集字体，并递归扫描 Form XObject 的 Resources（带环检测）。</summary>
    private static List<PdfFontInfo> CollectFonts(PdfDocument document, DictionaryToken rootResources)
    {
        var result = new List<PdfFontInfo>();
        var visitedResources = new HashSet<DictionaryToken>(ReferenceEqualityComparer.Instance);
        var pending = new Stack<DictionaryToken>();
        pending.Push(rootResources);

        while (pending.Count > 0)
        {
            var resources = pending.Pop();
            if (!visitedResources.Add(resources))
            {
                continue;
            }

            if (TryGetValue(document, resources, "Font", out var fontToken) && fontToken is DictionaryToken fontDictionary)
            {
                foreach (var pair in fontDictionary.Data)
                {
                    try
                    {
                        if (Resolve(document, pair.Value) is not DictionaryToken resolvedFont)
                        {
                            continue;
                        }

                        var info = ParseFont(document, pair.Key, resolvedFont);
                        if (info is not null)
                        {
                            result.Add(info);
                        }
                    }
                    catch (Exception)
                    {
                        // 单个字体字典损坏时跳过，继续检查同一页的其它字体。
                    }
                }
            }

            if (!TryGetValue(document, resources, "XObject", out var xobjectToken)
                || xobjectToken is not DictionaryToken xobjects)
            {
                continue;
            }

            foreach (var pair in xobjects.Data)
            {
                try
                {
                    var resolved = Resolve(document, pair.Value);
                    var xobjectDictionary = resolved switch
                    {
                        StreamToken stream => stream.StreamDictionary,
                        DictionaryToken dictionary => dictionary,
                        _ => null,
                    };

                    if (xobjectDictionary is null)
                    {
                        continue;
                    }

                    if (!string.Equals(GetName(document, xobjectDictionary, "Subtype"), "Form", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    if (TryGetValue(document, xobjectDictionary, "Resources", out var nested)
                        && nested is DictionaryToken nestedResources)
                    {
                        pending.Push(nestedResources);
                    }
                }
                catch (Exception)
                {
                    // 坏 XObject 跳过。
                }
            }
        }

        return result;
    }

    private static PdfFontInfo? ParseFont(PdfDocument document, string resourceKey, DictionaryToken fontDictionary)
    {
        var subtype = GetName(document, fontDictionary, "Subtype");
        var combinedSubtype = string.IsNullOrWhiteSpace(subtype) ? "Unknown" : subtype;
        var isType3 = string.Equals(subtype, "Type3", StringComparison.Ordinal);
        var baseName = GetName(document, fontDictionary, "BaseFont");
        var descriptorTarget = fontDictionary;

        if (string.Equals(subtype, "Type0", StringComparison.Ordinal)
            && TryGetValue(document, fontDictionary, "DescendantFonts", out var descendantToken)
            && descendantToken is ArrayToken descendants
            && descendants.Data.Count > 0
            && Resolve(document, descendants.Data[0]) is DictionaryToken descendant)
        {
            descriptorTarget = descendant;
            var descendantSubtype = GetName(document, descendant, "Subtype");
            combinedSubtype = "Type0/" + (string.IsNullOrWhiteSpace(descendantSubtype) ? "Unknown" : descendantSubtype);
            if (string.IsNullOrWhiteSpace(baseName))
            {
                baseName = GetName(document, descendant, "BaseFont");
            }
        }

        var rawName = FirstNonEmpty(baseName, resourceKey);
        var name = CleanFontName(rawName);
        if (name.Length == 0)
        {
            name = "(unnamed)";
        }

        var embedded = isType3;
        if (!isType3
            && TryGetValue(document, descriptorTarget, "FontDescriptor", out var descriptorToken)
            && descriptorToken is DictionaryToken descriptor)
        {
            embedded = HasNonEmptyStream(document, descriptor, "FontFile")
                       || HasNonEmptyStream(document, descriptor, "FontFile2")
                       || HasNonEmptyStream(document, descriptor, "FontFile3");
        }

        return new PdfFontInfo(name, combinedSubtype, embedded, isType3);
    }

    /// <summary>去掉 NUL、首尾空白与 6 位大写字母子集前缀（如 <c>ABCDEF+</c>）。</summary>
    private static string CleanFontName(string? rawName)
    {
        if (string.IsNullOrEmpty(rawName))
        {
            return string.Empty;
        }

        var cleaned = rawName.Replace("\0", string.Empty, StringComparison.Ordinal).Trim();
        cleaned = SubsetPrefix.Replace(cleaned, string.Empty);
        return cleaned.Trim();
    }

    private static string FirstNonEmpty(string? first, string? second)
    {
        if (!string.IsNullOrWhiteSpace(first))
        {
            return first;
        }

        return second ?? string.Empty;
    }

    private static bool HasNonEmptyStream(PdfDocument document, DictionaryToken dictionary, string key)
    {
        return TryGetValue(document, dictionary, key, out var token)
               && token is StreamToken stream
               && stream.Data.Length > 0;
    }

    private static bool TryGetValue(PdfDocument document, DictionaryToken dictionary, string key, out IToken value)
    {
        if (dictionary.Data.TryGetValue(key, out var raw))
        {
            value = Resolve(document, raw);
            return true;
        }

        value = default!;
        return false;
    }

    private static string? GetName(PdfDocument document, DictionaryToken dictionary, string key)
    {
        if (!dictionary.Data.TryGetValue(key, out var raw))
        {
            return null;
        }

        var token = Resolve(document, raw);
        return token is NameToken name ? name.Data : null;
    }

    /// <summary>解开间接引用（带深度上限，防止损坏文件里的引用环导致死循环）。</summary>
    private static IToken Resolve(PdfDocument document, IToken token)
    {
        var current = token;
        for (var depth = 0; depth < MaxResolveDepth && current is IndirectReferenceToken reference; depth++)
        {
            ObjectToken? resolved;
            try
            {
                resolved = document.Structure.GetObject(reference.Data);
            }
            catch (Exception)
            {
                break;
            }

            if (resolved is null || ReferenceEquals(resolved.Data, current))
            {
                break;
            }

            current = resolved.Data;
        }

        return current;
    }
}
