using System.Text;
using Hn.Documents.Conversion;
using Hn.Documents.External;
using UglyToad.PdfPig;

namespace Hn.Documents.Tests;

public class DocumentConversionServiceTests
{
    private sealed class FakeRunner : IExternalProcessRunner
    {
        public List<ExternalProcessSpec> Specs { get; } = new();
        public string? CapturedHtml { get; private set; }

        public Task<ExternalProcessResult> RunAsync(ExternalProcessSpec spec, CancellationToken cancellationToken = default)
        {
            Specs.Add(spec);
            if (spec.FileName.EndsWith("wk.exe", StringComparison.OrdinalIgnoreCase))
            {
                CapturedHtml = File.ReadAllText(spec.Arguments[^2]);
                File.WriteAllText(spec.Arguments[^1], "%PDF-md-route");
            }
            else if (spec.FileName.EndsWith("soffice.exe", StringComparison.OrdinalIgnoreCase))
            {
                var outDirIndex = spec.Arguments.ToList().IndexOf("--outdir");
                var outDir = spec.Arguments[outDirIndex + 1];
                var input = spec.Arguments[^1];
                Assert.True(File.Exists(input));
                File.WriteAllText(Path.Combine(outDir, Path.GetFileNameWithoutExtension(input) + ".pdf"), "%PDF-office-route");
            }
            else if (spec.FileName.EndsWith("browser.exe", StringComparison.OrdinalIgnoreCase))
            {
                CapturedHtml = File.ReadAllText(new Uri(spec.Arguments[^1]).LocalPath);
                var pdfArg = spec.Arguments.Single(a => a.StartsWith("--print-to-pdf=", StringComparison.Ordinal));
                File.WriteAllText(pdfArg["--print-to-pdf=".Length..], "%PDF-browser-route");
            }

            return Task.FromResult(new ExternalProcessResult(true, 0, string.Empty, string.Empty, false, false, false));
        }
    }

    [Fact]
    public async Task Txt_and_csv_route_to_pure_csharp_generators()
    {
        using var temp = new TempDirectory();
        var txt = temp.Combine("note.txt");
        File.WriteAllText(txt, "你好，C# 转换\n第二行", new UTF8Encoding(true));
        var txtPdf = temp.Combine("note.pdf");
        var textResult = await DocumentConversionService.ConvertFileAsync(txt, txtPdf);
        Assert.True(textResult.Ok, textResult.Error);
        Assert.Equal("text", textResult.Engine);
        Assert.True(textResult.PageCount >= 1);
        Assert.StartsWith("%PDF", File.ReadAllText(txtPdf, Encoding.Latin1)[..4]);
        Assert.Contains("你好", string.Concat(PdfTestUtil.Read(txtPdf).PageTexts));

        var csv = temp.Combine("table.csv");
        File.WriteAllText(csv, "名称,数量\n甲,2\n乙,3\n", new UTF8Encoding(false));
        var csvPdf = temp.Combine("table.pdf");
        var csvResult = await DocumentConversionService.ConvertFileAsync(csv, csvPdf);
        Assert.True(csvResult.Ok, csvResult.Error);
        Assert.Equal("csv", csvResult.Engine);
        Assert.True(csvResult.PageCount >= 1);
        Assert.True(new FileInfo(csvPdf).Length > 100);
    }

    [Fact]
    public async Task Text_gbk_is_auto_decoded_and_unknown_bytes_fall_back_to_latin1()
    {
        using var temp = new TempDirectory();
        var gbk = temp.Combine("gbk.txt");
        File.WriteAllBytes(gbk, new byte[] { 0xC4, 0xE3, 0xBA, 0xC3 }); // GBK「你好」
        var output = temp.Combine("gbk.pdf");
        var result = await DocumentConversionService.ConvertFileAsync(gbk, output);
        Assert.True(result.Ok, result.Error);
        Assert.Equal("text", result.Engine);
        Assert.Contains("你好", string.Concat(PdfTestUtil.Read(output).PageTexts));

        var fallback = temp.Combine("fallback.txt");
        File.WriteAllBytes(fallback, new byte[] { 0xFF, 0xFF });
        var fallbackOut = temp.Combine("fallback.pdf");
        var fallbackResult = await DocumentConversionService.ConvertFileAsync(fallback, fallbackOut);
        Assert.True(fallbackResult.Ok, fallbackResult.Error);
        Assert.True(File.Exists(fallbackOut));
    }

    private static string LocateImageFixtures()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            var candidate = Path.Combine(directory.FullName, "Fixtures");
            if (File.Exists(Path.Combine(candidate, "quadrants_200x400.png")))
            {
                return candidate;
            }

            directory = directory.Parent;
        }

        throw new DirectoryNotFoundException("找不到图像夹具目录");
    }

    [Fact]
    public async Task Image_route_applies_orientation_option_and_exif_converter()
    {
        using var temp = new TempDirectory();
        var source = temp.Combine("portrait.png");
        File.Copy(Path.Combine(LocateImageFixtures(), "quadrants_200x400.png"), source);
        var autoPdf = temp.Combine("auto.pdf");
        var auto = await DocumentConversionService.ConvertFileAsync(source, autoPdf);
        Assert.True(auto.Ok, auto.Error);
        Assert.Equal("image", auto.Engine);
        Assert.Equal(1, auto.PageCount);
        using (var doc = PdfDocument.Open(autoPdf))
        {
            Assert.True(doc.GetPage(1).Height > doc.GetPage(1).Width);
        }

        var landscapePdf = temp.Combine("land.pdf");
        var landscape = await DocumentConversionService.ConvertFileAsync(source, landscapePdf, new DocumentConversionOptions
        {
            ImageOrientation = "landscape",
        });
        Assert.True(landscape.Ok, landscape.Error);
        using (var doc = PdfDocument.Open(landscapePdf))
        {
            Assert.True(doc.GetPage(1).Width > doc.GetPage(1).Height);
        }
    }

    [Fact]
    public async Task Markdown_and_office_routes_use_external_pipeline_with_paths()
    {
        using var temp = new TempDirectory();
        var md = temp.Combine("doc.md");
        File.WriteAllText(md, "# 门面\n\n正文");
        var mdPdf = temp.Combine("doc.pdf");
        var runner = new FakeRunner();
        var mdResult = await DocumentConversionService.ConvertFileAsync(md, mdPdf, new DocumentConversionOptions
        {
            WkhtmltopdfPath = "wk.exe",
            LibreOfficePath = "soffice.exe",
        }, runner);
        Assert.True(mdResult.Ok, mdResult.Error);
        Assert.Equal("markdown", mdResult.Engine);
        Assert.Equal("%PDF-md-route", File.ReadAllText(mdPdf));
        Assert.Contains("<h1>门面</h1>", runner.CapturedHtml);

        var mathMd = temp.Combine("math.md");
        File.WriteAllText(mathMd, "公式 $x+1$");
        var math = await DocumentConversionService.ConvertFileAsync(mathMd, temp.Combine("math.pdf"), new DocumentConversionOptions
        {
            WkhtmltopdfPath = "wk.exe",
            BrowserPath = "browser.exe",
        }, runner);
        Assert.True(math.Ok, math.Error);
        Assert.Equal("markdown", math.Engine);
        Assert.Equal(2, runner.Specs.Count);
        Assert.Equal("browser.exe", runner.Specs[1].FileName);
        Assert.Contains("renderMathInElement", runner.CapturedHtml);
        Assert.Equal("%PDF-browser-route", File.ReadAllText(temp.Combine("math.pdf")));

        var explicitWkRunner = new FakeRunner();
        var wkMathPdf = temp.Combine("wk-math.pdf");
        var explicitWk = await DocumentConversionService.ConvertFileAsync(mathMd, wkMathPdf, new DocumentConversionOptions
        {
            WkhtmltopdfPath = "wk.exe",
            BrowserPath = "browser.exe",
            MarkdownEngine = "wkhtmltopdf",
        }, explicitWkRunner);
        Assert.True(explicitWk.Ok, explicitWk.Error);
        Assert.Equal("wk.exe", Assert.Single(explicitWkRunner.Specs).FileName);
        Assert.Equal("%PDF-md-route", File.ReadAllText(wkMathPdf));

        var doc = temp.Combine("legacy.doc");
        File.WriteAllBytes(doc, new byte[] { 1, 2, 3 });
        var officePdf = temp.Combine("legacy.pdf");
        var office = await DocumentConversionService.ConvertFileAsync(doc, officePdf, new DocumentConversionOptions
        {
            LibreOfficePath = "soffice.exe",
        }, runner);
        Assert.True(office.Ok, office.Error);
        Assert.Equal("libreoffice", office.Engine);
        Assert.Equal("%PDF-office-route", File.ReadAllText(officePdf));
    }

    [Fact]
    public async Task Html_is_permanently_rejected_and_unsupported_extensions_are_clear()
    {
        using var temp = new TempDirectory();
        var html = temp.Combine("page.html");
        File.WriteAllText(html, "<html><body>hello</body></html>");
        var runner = new FakeRunner();
        var htmlResult = await DocumentConversionService.ConvertFileAsync(html, temp.Combine("page.pdf"), null, runner);
        Assert.False(htmlResult.Ok);
        Assert.Equal("HTML_FILE_REJECTED", htmlResult.Code);
        Assert.Equal("none", htmlResult.Engine);
        Assert.Contains("D-2", htmlResult.Error);
        Assert.Empty(runner.Specs);
        Assert.False(File.Exists(temp.Combine("page.pdf")));

        var htm = temp.Combine("page2.htm");
        File.WriteAllText(htm, "<p>x</p>");
        var htmResult = await DocumentConversionService.ConvertFileAsync(htm, temp.Combine("page2.pdf"), null, runner);
        Assert.Equal("HTML_FILE_REJECTED", htmResult.Code);

        foreach (var ext in new[] { ".xyz", ".pdf" })
        {
            var input = temp.Combine("sample" + ext);
            File.WriteAllText(input, "x");
            var output = temp.Combine("out" + ext.Replace('.', '_') + ".pdf");
            var result = await DocumentConversionService.ConvertFileAsync(input, output, null, runner);
            Assert.False(result.Ok);
            Assert.Equal("UNSUPPORTED_FORMAT", result.Code);
            Assert.Equal("none", result.Engine);
            Assert.False(File.Exists(output));
        }

        Assert.Empty(runner.Specs);
    }

    [Fact]
    public async Task Gif_webp_and_tiff_images_route_through_libreoffice_engine()
    {
        using var temp = new TempDirectory();
        var runner = new FakeRunner();
        foreach (var ext in new[] { ".gif", ".webp", ".tif", ".tiff" })
        {
            var input = temp.Combine("sample" + ext);
            File.WriteAllBytes(input, new byte[] { 1, 2, 3 });
            var output = temp.Combine("sample" + ext.Replace('.', '_') + ".pdf");
            var result = await DocumentConversionService.ConvertFileAsync(input, output, new DocumentConversionOptions
            {
                LibreOfficePath = "soffice.exe",
            }, runner);
            Assert.True(result.Ok, ext + ": " + result.Error);
            Assert.Equal("libreoffice", result.Engine);
            Assert.True(File.Exists(output));
        }

        Assert.Equal(4, runner.Specs.Count);
        Assert.All(runner.Specs, spec => Assert.Equal("soffice.exe", spec.FileName));
        Assert.All(runner.Specs, spec => Assert.Contains("--convert-to", spec.Arguments));
    }

    [Fact]
    public async Task Wps_rtf_and_et_route_to_office_orchestrator_and_cloud_com_policy_is_reserved()
    {
        using var temp = new TempDirectory();
        var runner = new FakeRunner();
        foreach (var ext in new[] { ".wps", ".rtf", ".et" })
        {
            var input = temp.Combine("legacy" + ext);
            File.WriteAllBytes(input, new byte[] { 1, 2, 3 });
            var output = temp.Combine("legacy" + ext.Replace('.', '_') + ".pdf");
            var result = await DocumentConversionService.ConvertFileAsync(input, output, new DocumentConversionOptions
            {
                LibreOfficePath = "soffice.exe",
                FromCloud = ext == ".et",
                AllowCloudCom = false,
            }, runner);
            Assert.True(result.Ok, ext + ": " + result.Error);
            Assert.Equal("libreoffice", result.Engine);
            Assert.True(File.Exists(output));
        }

        Assert.Equal(3, runner.Specs.Count);
        Assert.All(runner.Specs, spec => Assert.Equal("soffice.exe", spec.FileName));
        Assert.EndsWith(".wps", runner.Specs[0].Arguments[^1]);
        Assert.EndsWith(".rtf", runner.Specs[1].Arguments[^1]);
        Assert.EndsWith(".et", runner.Specs[2].Arguments[^1]);

        Assert.False(new OfficeConversionOptions(FromCloud: true, AllowCloudCom: false).ComEnginesAllowed);
        Assert.True(new OfficeConversionOptions(FromCloud: true, AllowCloudCom: true).ComEnginesAllowed);
        Assert.True(new OfficeConversionOptions(FromCloud: false, AllowCloudCom: false).ComEnginesAllowed);
        var cloudOrchestrator = OfficeConversionOrchestrator.CreateDefault(
            "soffice.exe", runner, new OfficeConversionOptions(FromCloud: true, AllowCloudCom: false));
        Assert.False(cloudOrchestrator.Options.ComEnginesAllowed);
        Assert.Equal("libreoffice", Assert.Single(cloudOrchestrator.Engines).Name);
    }

    [Fact]
    public async Task Validation_errors_are_readable_and_never_write_output()
    {
        using var temp = new TempDirectory();
        var missing = await DocumentConversionService.ConvertFileAsync(temp.Combine("missing.txt"), temp.Combine("o.pdf"));
        Assert.Equal("DOCUMENT_NOT_FOUND", missing.Code);
        var existing = temp.Combine("a.txt");
        File.WriteAllText(existing, "hello");
        var same = await DocumentConversionService.ConvertFileAsync(existing, existing);
        Assert.Equal("BAD_OUTPUT", same.Code);
        Assert.Equal("hello", File.ReadAllText(existing));
        var dir = temp.Combine("folder");
        Directory.CreateDirectory(dir);
        var dirResult = await DocumentConversionService.ConvertFileAsync(dir, temp.Combine("o.pdf"));
        Assert.False(dirResult.Ok);
        var emptyOutput = await DocumentConversionService.ConvertFileAsync(existing, "   ");
        Assert.Equal("BAD_OUTPUT", emptyOutput.Code);
    }
}
