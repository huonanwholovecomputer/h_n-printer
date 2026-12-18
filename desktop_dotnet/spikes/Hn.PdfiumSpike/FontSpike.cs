using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using PdfSharp.Drawing;
using PdfSharp.Fonts;
using PdfSharpDocument = PdfSharp.Pdf.PdfDocument;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Tokens;
using UglyToad.PdfPig.Writer;

namespace Hn.PdfiumSpike;

/// <summary>
/// 纯 C# PDF 字体检查（PdfPig 结构 Token 层）+ 中文 PDF 生成（PdfPig Writer）Spike。
/// 不依赖 PyMuPDF/reportlab，不新写 C/C++ 代码。
/// </summary>
internal static class FontSpike
{
    internal sealed record FontRow(string Name, string Subtype, bool Embedded, bool Type3, string Source);

    private static readonly Regex SubsetPrefix = new(@"^[A-Z]{6}\+", RegexOptions.Compiled);

    public static void Run(string fixtures, string outDir)
    {
        Directory.CreateDirectory(outDir);
        foreach (var file in new[] { "fonts_embedded_cjk.pdf", "fonts_nonembedded_cjk.pdf", "fonts_base14.pdf", "cad_zero_width_lines.pdf" })
        {
            var path = Path.Combine(fixtures, file);
            var sw = Stopwatch.StartNew();
            try
            {
                var rows = InspectFonts(path);
                sw.Stop();
                var summary = string.Join("; ", rows.Select(r => $"{r.Name}|{r.Subtype}|embedded={r.Embedded}|type3={r.Type3}"));
                Console.WriteLine($"FONTSPIKE inspect {file} ms={sw.ElapsedMilliseconds} fonts=[{summary}]");
                if (file == "fonts_embedded_cjk.pdf")
                {
                    Check("fonts/embedded-cjk-detected", rows.Any(r => r.Embedded && !r.Type3), summary);
                }
                else if (file == "fonts_nonembedded_cjk.pdf")
                {
                    Check("fonts/nonembedded-cjk-detected", rows.Any(r => !r.Embedded && !r.Type3), summary);
                }
                else if (file == "fonts_base14.pdf")
                {
                    Check("fonts/base14-nonembedded", rows.Any(r => !r.Embedded), summary);
                }
            }
            catch (Exception exception)
            {
                sw.Stop();
                Check($"fonts/inspect/{file}", false, exception.GetType().Name + ": " + exception.Message);
            }
        }

        // 生成中文 PDF：PDFsharp 6.2.0 + 本机 simhei.ttf（嵌入 TrueType 子集）。
        // 注：实测 PdfPig 0.1.16 的 AddTrueTypeFont 对 simhei.ttf 在 Build() 的
        // TrueTypeGlyphTableSubsetter 抛 IndexOutOfRange（见 pdfium_spike_fonts 日志），
        // 因此字体结构检查用 PdfPig、生成用 PDFsharp。
        var outPdf = Path.Combine(outDir, "pdfsharp_generated_cjk.pdf");
        try
        {
            var fontPath = @"C:\Windows\Fonts\simhei.ttf";
            var fontBytes = File.ReadAllBytes(fontPath);
            GlobalFontSettings.FontResolver = new SimHeiFontResolver(fontBytes);
            using (var document = new PdfSharpDocument())
            {
                var pdfPage = document.AddPage();
                pdfPage.Width = XUnit.FromPoint(595.276);
                pdfPage.Height = XUnit.FromPoint(841.89);
                using (var gfx = XGraphics.FromPdfPage(pdfPage))
                {
                    var title = new XFont(SimHeiFontResolver.Family, 20);
                    var body = new XFont(SimHeiFontResolver.Family, 11);
                    gfx.DrawString("中文字体嵌入测试：打印系统 P1-00 纯 C# 生成", title, XBrushes.Black, new XPoint(60, 80));
                    gfx.DrawString("第二行：黑白激光 600dpi 小字清晰度验证 0123456789", body, XBrushes.Black, new XPoint(60, 120));
                }

                document.Save(outPdf);
            }

            var bytes = File.ReadAllBytes(outPdf);
            Console.WriteLine($"FONTSPIKE generate {outPdf} bytes={bytes.Length} fontBytes={fontBytes.Length} engine=PDFsharp-6.2.0");

            // 校验 1：PdfPig 重新打开能读到中文文本 + 字体为嵌入
            using (var doc = PdfDocument.Open(outPdf))
            {
                var text = string.Concat(doc.GetPages().SelectMany(p => p.Letters).Select(l => l.Value));
                var rows = InspectFonts(outPdf);
                var contains = text.Contains("中文字体嵌入测试", StringComparison.Ordinal);
                Console.WriteLine($"FONTSPIKE reparse textLen={text.Length} containsCjk={contains} fonts=[{string.Join("; ", rows.Select(r => $"{r.Name}|{r.Subtype}|embedded={r.Embedded}"))}]");
                Check("fonts/pdfsharp-generated-cjk-reparse", contains && rows.Any(r => r.Embedded), $"textLen={text.Length}");
            }

            // 校验 2：PDFium 直接打开并渲染生成的中文 PDF，应出现真实墨迹（不是空白）
            using (var doc = PdfiumDocument.Load(outPdf))
            using (var pdfPage = doc.LoadPage(0))
            using (var bitmap = new GrayBitmap(4960, 7015))
            {
                bitmap.Fill(255);
                bitmap.Render(pdfPage);
                var hist = MonoOps.Histogram(bitmap);
                var coverage = MonoOps.CoverageMilli(hist);
                var black = MonoOps.CountHardThresholdBlack(bitmap);
                Console.WriteLine($"FONTSPIKE pdfium-render {Path.GetFileName(outPdf)} pages={doc.PageCount} coverageMilli={coverage} hardBlackPct={100.0 * black / MonoOps.TotalPixels(bitmap):F3}");
                Check("fonts/pdfsharp-generated-cjk-pdfium-renders-ink", doc.PageCount == 1 && coverage > 0 && black > 1000,
                    $"coverageMilli={coverage} hardBlackPct={100.0 * black / MonoOps.TotalPixels(bitmap):F3}");
            }
        }
        catch (Exception exception)
        {
            Console.WriteLine("FONTSPIKE generate-stack " + exception); Check("fonts/pdfsharp-generate-cjk", false, exception.GetType().Name + ": " + exception.Message);
        }
    }

    private sealed class SimHeiFontResolver : IFontResolver
    {
        public const string Family = "HnSimHei";
        private readonly byte[] _fontBytes;

        public SimHeiFontResolver(byte[] fontBytes) => _fontBytes = fontBytes;

        public FontResolverInfo? ResolveTypeface(string familyName, bool isBold, bool isItalic) =>
            string.Equals(familyName, Family, StringComparison.OrdinalIgnoreCase) ? new FontResolverInfo(Family) : null;

        public byte[]? GetFont(string faceName) =>
            string.Equals(faceName, Family, StringComparison.OrdinalIgnoreCase) ? _fontBytes : null;
    }

    private static void Check(string name, bool ok, string detail)
    {
        if (ok)
        {
            Program.Pass(name, detail);
        }
        else
        {
            Program.Fail(name, detail);
        }
    }

    /// <summary>枚举每页 Resources/Font 的字体字典：BaseFont、Subtype、FontDescriptor/FontFile*、Type3 判定。</summary>
    public static List<FontRow> InspectFonts(string path)
    {
        var rows = new List<FontRow>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        using var doc = PdfDocument.Open(path);
        foreach (var page in doc.GetPages())
        {
            if (!TryGetDict(doc, page.Dictionary, "Resources", out var resources))
            {
                continue;
            }

            if (!TryGetDict(doc, resources, "Font", out var fonts))
            {
                continue;
            }

            foreach (var pair in fonts.Data)
            {
                var fontDict = Resolve(doc, pair.Value) as DictionaryToken;
                if (fontDict is null)
                {
                    continue;
                }

                var baseName = GetName(doc, fontDict, "BaseFont") ?? pair.Key;
                var subtype = GetName(doc, fontDict, "Subtype") ?? "?";
                var descriptor = fontDict;
                if (subtype == "Type0"
                    && GetValue(doc, fontDict, "DescendantFonts") is ArrayToken descendants
                    && descendants.Data.Count > 0)
                {
                    var first = Resolve(doc, descendants.Data[0]) as DictionaryToken;
                    if (first is not null)
                    {
                        descriptor = first;
                        subtype += "/" + (GetName(doc, first, "Subtype") ?? "?");
                        baseName = GetName(doc, first, "BaseFont") ?? baseName;
                    }
                }

                var type3 = subtype.StartsWith("Type3", StringComparison.Ordinal);
                var embedded = type3;
                if (!type3 && TryGetDict(doc, descriptor, "FontDescriptor", out var fd))
                {
                    embedded = HasStream(doc, fd, "FontFile") || HasStream(doc, fd, "FontFile2") || HasStream(doc, fd, "FontFile3");
                }

                var clean = SubsetPrefix.Replace(baseName, string.Empty);
                var key = $"{pair.Key}|{clean}|{subtype}";
                if (seen.Add(key))
                {
                    rows.Add(new FontRow(clean, subtype, embedded, type3, pair.Key));
                }
            }
        }

        return rows;
    }

    private static IToken Resolve(PdfDocument doc, IToken token)
    {
        var guard = 0;
        while (token is IndirectReferenceToken reference && guard++ < 16)
        {
            var obj = doc.Structure.GetObject(reference.Data);
            if (obj is null)
            {
                break;
            }

            token = obj.Data;
        }

        return token;
    }

    private static IToken? GetValue(PdfDocument doc, DictionaryToken dict, string key)
    {
        foreach (var pair in dict.Data)
        {
            if (pair.Key == key)
            {
                return Resolve(doc, pair.Value);
            }
        }

        return null;
    }

    private static bool TryGetDict(PdfDocument doc, DictionaryToken dict, string key, out DictionaryToken value)
    {
        value = null!;
        foreach (var pair in dict.Data)
        {
            if (pair.Key != key)
            {
                continue;
            }

            if (Resolve(doc, pair.Value) is DictionaryToken resolved)
            {
                value = resolved;
                return true;
            }
        }

        return false;
    }

    private static string? GetName(PdfDocument doc, DictionaryToken dict, string key)
    {
        foreach (var pair in dict.Data)
        {
            if (pair.Key == key && Resolve(doc, pair.Value) is NameToken name)
            {
                return name.Data;
            }
        }

        return null;
    }

    private static bool HasStream(PdfDocument doc, DictionaryToken descriptor, string key)
    {
        foreach (var pair in descriptor.Data)
        {
            if (pair.Key != key)
            {
                continue;
            }

            var token = Resolve(doc, pair.Value);
            if (token is StreamToken stream && stream.Data.Length > 0)
            {
                return true;
            }

            if (token is DictionaryToken)
            {
                return true; // 间接流对象
            }
        }

        return false;
    }
}
