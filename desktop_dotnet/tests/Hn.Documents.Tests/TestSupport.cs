using System.Text;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;

namespace Hn.Documents.Tests;

internal static class TestPaths
{
    public static string Fixture(string fileName) =>
        Path.Combine(AppContext.BaseDirectory, "Fixtures", fileName);
}

internal sealed record PdfReadResult(
    int PageCount,
    IReadOnlyList<string> PageTexts,
    IReadOnlyList<Letter> Letters);

internal static class PdfTestUtil
{
    public static PdfReadResult Read(string path)
    {
        using var document = PdfDocument.Open(path);
        var pageTexts = new List<string>();
        var letters = new List<Letter>();
        foreach (var page in document.GetPages())
        {
            var pageLetters = page.Letters;
            pageTexts.Add(string.Concat(pageLetters.Select(letter => letter.Value)));
            letters.AddRange(pageLetters);
        }

        return new PdfReadResult(document.NumberOfPages, pageTexts, letters);
    }

    public static string WithoutWhitespace(string value) =>
        new(value.Where(ch => !char.IsWhiteSpace(ch)).ToArray());
}

internal sealed class TempDirectory : IDisposable
{
    public TempDirectory()
    {
        Path = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(),
            "hn-documents-tests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path);
    }

    public string Path { get; }

    public string Combine(string name) => System.IO.Path.Combine(Path, name);

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(Path))
            {
                Directory.Delete(Path, recursive: true);
            }
        }
        catch (IOException)
        {
            // 测试清理失败不掩盖真正的断言结果。
        }
        catch (UnauthorizedAccessException)
        {
            // 同上。
        }
    }
}

/// <summary>测试用最小 PDF 拼装器：记录真实字节偏移生成 xref 表，让 PdfPig 可以正常打开。</summary>
internal sealed class RawPdfBuilder
{
    private static readonly Encoding Latin1 = Encoding.Latin1;
    private readonly List<byte[]> _objects = new();

    public int ReserveObject()
    {
        _objects.Add(Array.Empty<byte>());
        return _objects.Count;
    }

    public void SetObject(int objectNumber, string body)
    {
        _objects[objectNumber - 1] = Latin1.GetBytes(body);
    }

    public int AddObject(string body)
    {
        _objects.Add(Latin1.GetBytes(body));
        return _objects.Count;
    }

    public int AddStreamObject(string dictionaryEntries, byte[] data)
    {
        var prefix = Latin1.GetBytes($"<< {dictionaryEntries} /Length {data.Length} >>\nstream\n");
        var suffix = Latin1.GetBytes("\nendstream");
        var body = new byte[prefix.Length + data.Length + suffix.Length];
        Buffer.BlockCopy(prefix, 0, body, 0, prefix.Length);
        Buffer.BlockCopy(data, 0, body, prefix.Length, data.Length);
        Buffer.BlockCopy(suffix, 0, body, prefix.Length + data.Length, suffix.Length);
        _objects.Add(body);
        return _objects.Count;
    }

    public int AddStreamObject(string dictionaryEntries, string asciiData) =>
        AddStreamObject(dictionaryEntries, Latin1.GetBytes(asciiData));

    public byte[] Build(int catalogObjectNumber)
    {
        using var stream = new MemoryStream();
        void Write(string text)
        {
            var bytes = Latin1.GetBytes(text);
            stream.Write(bytes, 0, bytes.Length);
        }

        Write("%PDF-1.4\n%\u00E2\u00E3\u00CF\u00D3\n");
        var offsets = new long[_objects.Count + 1];
        for (var i = 1; i <= _objects.Count; i++)
        {
            offsets[i] = stream.Position;
            Write($"{i} 0 obj\n");
            stream.Write(_objects[i - 1], 0, _objects[i - 1].Length);
            Write("\nendobj\n");
        }

        var xrefOffset = stream.Position;
        Write($"xref\n0 {_objects.Count + 1}\n");
        Write("0000000000 65535 f \n");
        for (var i = 1; i <= _objects.Count; i++)
        {
            Write($"{offsets[i]:D10} 00000 n \n");
        }

        Write($"trailer\n<< /Size {_objects.Count + 1} /Root {catalogObjectNumber} 0 R >>\n");
        Write($"startxref\n{xrefOffset}\n%%EOF\n");
        return stream.ToArray();
    }
}

internal static class CraftedPdfFactory
{
    /// <summary>两页 PDF：同一字体（带子集前缀）以不同资源名在两页出现，另有一份不同的子集字体；第一页同资源名重复引用。</summary>
    public static byte[] TwoPageSubsetAndDuplicate()
    {
        var pdf = new RawPdfBuilder();
        var catalog = pdf.ReserveObject();
        var pages = pdf.ReserveObject();
        var page1 = pdf.ReserveObject();
        var page2 = pdf.ReserveObject();
        var font1 = pdf.AddObject("<< /Type /Font /Subtype /Type1 /BaseFont /ABCDEF+MyFont >>");
        var font2 = pdf.AddObject("<< /Type /Font /Subtype /Type1 /BaseFont /GHIJKL+OtherFont >>");
        var content1 = pdf.AddStreamObject(string.Empty, "BT /F1 12 Tf 72 700 Td (First) Tj ET");
        var content2 = pdf.AddStreamObject(string.Empty, "BT /F2 12 Tf 72 700 Td (Second) Tj ET");
        pdf.SetObject(catalog, $"<< /Type /Catalog /Pages {pages} 0 R >>");
        pdf.SetObject(pages, $"<< /Type /Pages /Kids [{page1} 0 R {page2} 0 R] /Count 2 >>");
        pdf.SetObject(
            page1,
            $"<< /Type /Page /Parent {pages} 0 R /MediaBox [0 0 595 842] /Resources << /Font << /F1 {font1} 0 R /F1b {font1} 0 R >> >> /Contents {content1} 0 R >>");
        pdf.SetObject(
            page2,
            $"<< /Type /Page /Parent {pages} 0 R /MediaBox [0 0 595 842] /Resources << /Font << /F2 {font1} 0 R /F3 {font2} 0 R >> >> /Contents {content2} 0 R >>");
        return pdf.Build(catalog);
    }

    /// <summary>页字典自身没有 Resources，只能沿 Parent 继承 Pages 节点的字体资源。</summary>
    public static byte[] InheritedResources()
    {
        var pdf = new RawPdfBuilder();
        var catalog = pdf.ReserveObject();
        var pages = pdf.ReserveObject();
        var page = pdf.ReserveObject();
        var font = pdf.AddObject("<< /Type /Font /Subtype /Type1 /BaseFont /Base14Inherited >>");
        var content = pdf.AddStreamObject(string.Empty, "BT /F1 12 Tf 72 700 Td (Inherited) Tj ET");
        pdf.SetObject(catalog, $"<< /Type /Catalog /Pages {pages} 0 R >>");
        pdf.SetObject(
            pages,
            $"<< /Type /Pages /Kids [{page} 0 R] /Count 1 /MediaBox [0 0 595 842] /Resources << /Font << /F1 {font} 0 R >> >> >>");
        pdf.SetObject(page, $"<< /Type /Page /Parent {pages} 0 R /Contents {content} 0 R >>");
        return pdf.Build(catalog);
    }

    /// <summary>最小合法 Type3 字体 PDF：字形由 CharProcs 内容流绘制，无 FontDescriptor。</summary>
    public static byte[] Type3()
    {
        var pdf = new RawPdfBuilder();
        var catalog = pdf.ReserveObject();
        var pages = pdf.ReserveObject();
        var page = pdf.ReserveObject();
        var type3Font = pdf.AddObject(
            "<< /Type /Font /Subtype /Type3 /Name /F1 /BaseFont /Type3Font /FontBBox [0 0 1000 1000] "
            + "/FontMatrix [0.001 0 0 0.001 0 0] /CharProcs << /a 5 0 R >> "
            + "/Encoding << /Type /Encoding /Differences [97 /a] >> /FirstChar 97 /LastChar 97 "
            + "/Widths [500] /Resources << >> >>");
        var charProc = pdf.AddStreamObject(string.Empty, "500 0 d0 0 0 500 500 re f");
        var content = pdf.AddStreamObject(string.Empty, "BT /F1 24 Tf 72 700 Td (a) Tj ET");
        pdf.SetObject(catalog, $"<< /Type /Catalog /Pages {pages} 0 R >>");
        pdf.SetObject(pages, $"<< /Type /Pages /Kids [{page} 0 R] /Count 1 >>");
        pdf.SetObject(
            page,
            $"<< /Type /Page /Parent {pages} 0 R /MediaBox [0 0 595 842] /Resources << /Font << /F1 {type3Font} 0 R >> >> /Contents {content} 0 R >>");
        _ = charProc;
        return pdf.Build(catalog);
    }

    /// <summary>嵌入 TrueType 字体 PDF：FontDescriptor/FontFile2 指向非空流时 Embedded 应为 true，空流则为 false。</summary>
    public static byte[] TrueTypeWithFontFile2(bool nonEmptyStream)
    {
        var pdf = new RawPdfBuilder();
        var catalog = pdf.ReserveObject();
        var pages = pdf.ReserveObject();
        var page = pdf.ReserveObject();
        var descriptor = pdf.ReserveObject();
        var font = pdf.AddObject(
            $"<< /Type /Font /Subtype /TrueType /BaseFont /EmbeddedTest /FirstChar 65 /LastChar 65 "
            + $"/Widths [500] /FontDescriptor {descriptor} 0 R /Encoding /WinAnsiEncoding >>");
        var fontFile = pdf.AddStreamObject(string.Empty, nonEmptyStream ? "fake-font-program-bytes" : string.Empty);
        pdf.SetObject(catalog, $"<< /Type /Catalog /Pages {pages} 0 R >>");
        pdf.SetObject(pages, $"<< /Type /Pages /Kids [{page} 0 R] /Count 1 >>");
        pdf.SetObject(
            page,
            $"<< /Type /Page /Parent {pages} 0 R /MediaBox [0 0 595 842] /Resources << /Font << /F1 {font} 0 R >> >> >>");
        pdf.SetObject(
            descriptor,
            $"<< /Type /FontDescriptor /FontName /EmbeddedTest /Flags 32 /FontBBox [0 0 1000 1000] "
            + $"/ItalicAngle 0 /Ascent 800 /Descent -200 /CapHeight 700 /StemV 80 /FontFile2 {fontFile} 0 R >>");
        return pdf.Build(catalog);
    }

    /// <summary>字体只出现在页面 Form XObject 的 Resources 里，页面自身 Resources/Font 为空。</summary>
    public static byte[] FontInsideFormXObject()
    {
        var pdf = new RawPdfBuilder();
        var catalog = pdf.ReserveObject();
        var pages = pdf.ReserveObject();
        var page = pdf.ReserveObject();
        var form = pdf.ReserveObject();
        var font = pdf.AddObject("<< /Type /Font /Subtype /Type1 /BaseFont /FormFont >>");
        var formStream = pdf.AddStreamObject(
            $"/Type /XObject /Subtype /Form /BBox [0 0 595 842] /Resources << /Font << /F1 {font} 0 R >> >>",
            "BT /F1 12 Tf 72 700 Td (Form) Tj ET");
        var content = pdf.AddStreamObject(string.Empty, "/Fm1 Do");
        pdf.SetObject(catalog, $"<< /Type /Catalog /Pages {pages} 0 R >>");
        pdf.SetObject(pages, $"<< /Type /Pages /Kids [{page} 0 R] /Count 1 >>");
        pdf.SetObject(
            page,
            $"<< /Type /Page /Parent {pages} 0 R /MediaBox [0 0 595 842] /Resources << /XObject << /Fm1 {formStream} 0 R >> >> /Contents {content} 0 R >>");
        _ = form;
        return pdf.Build(catalog);
    }

    /// <summary>合法但没有任何字体/资源的单页 PDF。</summary>
    public static byte[] EmptyPage()
    {
        var pdf = new RawPdfBuilder();
        var catalog = pdf.ReserveObject();
        var pages = pdf.ReserveObject();
        var page = pdf.ReserveObject();
        pdf.SetObject(catalog, $"<< /Type /Catalog /Pages {pages} 0 R >>");
        pdf.SetObject(pages, $"<< /Type /Pages /Kids [{page} 0 R] /Count 1 >>");
        pdf.SetObject(page, $"<< /Type /Page /Parent {pages} 0 R /MediaBox [0 0 595 842] >>");
        return pdf.Build(catalog);
    }
}
