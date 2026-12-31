using Hn.Core.Presentation;
using Hn.Documents.Conversion;
using Hn.Documents.External;
using Hn.Documents.Presentation;

namespace Hn.Documents.Tests;

public class PptDocumentConversionServiceTests
{
    private static PptPrinterBackend Backend(
        bool powerpoint,
        bool wps,
        bool libreOffice,
        IPptComRunner? com = null)
    {
        return new PptPrinterBackend
        {
            Probe = () => new PptEngineAvailability(powerpoint, wps, libreOffice),
            ComRunner = com,
            LibreOfficeLocator = _ => "soffice.exe",
            ComTimeout = TimeSpan.FromSeconds(5),
        };
    }

    private static string ValidPptx(TempDirectory temp, string name = "deck.pptx")
    {
        var path = temp.Combine(name);
        PptFixtures.CreatePptx(path);
        return path;
    }

    [Fact]
    public void Printable_source_includes_all_four_presentation_extensions()
    {
        foreach (var name in new[] { "a.ppt", "a.pptx", "a.dps", "a.odp", "A.PPTX", "A.ODP" })
        {
            Assert.True(DocumentConversionService.IsPrintableSource(name), name);
        }

        Assert.False(DocumentConversionService.IsPrintableSource("a.html"));
        Assert.False(DocumentConversionService.IsPrintableSource("a.exe"));
    }

    [Fact]
    public async Task Pptx_routes_to_ppt_printer_applies_layout_and_returns_new_result_fields()
    {
        using var temp = new TempDirectory();
        var input = ValidPptx(temp);
        var output = temp.Combine("out.pdf");
        var com = new FakePptComRunner();
        var options = new DocumentConversionOptions
        {
            PptLayout = new PptLayoutOptions
            {
                Layout = PptOptions.LayoutHandouts,
                SlidesPerPage = 6,
                HandoutOrder = PptOptions.OrderVertical,
                FrameSlides = true,
                PrintHidden = true,
            },
            OfficeEngine = "powerpoint",
            PptBackend = Backend(true, false, false, com),
        };

        var result = await DocumentConversionService.ConvertFileAsync(input, output, options);

        Assert.True(result.Ok, result.Error);
        Assert.Equal("powerpoint", result.Engine);
        Assert.Null(result.Code);
        Assert.Equal(1, result.PageCount);
        Assert.True(result.OptionsHonored);
        Assert.Null(result.Warning);
        Assert.False(result.CacheHit);
        var call = Assert.Single(com.Calls);
        Assert.Equal(PptOptions.LayoutHandouts, call.Options.Layout);
        Assert.Equal(6, call.Options.SlidesPerPage);
        Assert.Equal(PptOptions.OrderVertical, call.Options.HandoutOrder);
        Assert.True(call.Options.FrameSlides);
        Assert.True(call.Options.PrintHidden);
        Assert.Equal("powerpoint", call.Engine);
        Assert.True(PdfProductValidator.LooksLikePdf(output));
    }

    [Fact]
    public async Task Ppt_cache_hit_on_second_call_does_not_invoke_engine()
    {
        using var temp = new TempDirectory();
        var input = ValidPptx(temp);
        var cacheDir = temp.Combine("pptcache");
        var com = new FakePptComRunner
        {
            Handler = call =>
            {
                PptTestPdf.Write(call.OutputPdfPath, text: "CACHED-DECK");
                return new PptComRunResult(true, null, OptionsApplied: FakePptComRunner.DefaultApplied(call.Options));
            },
        };
        var options = new DocumentConversionOptions
        {
            PptLayout = new PptLayoutOptions { Layout = PptOptions.LayoutHandouts, SlidesPerPage = 4 },
            ConversionCacheDirectory = cacheDir,
            PptBackend = Backend(true, false, false, com),
        };

        var firstOutput = temp.Combine("first.pdf");
        var first = await DocumentConversionService.ConvertFileAsync(input, firstOutput, options);
        Assert.True(first.Ok, first.Error);
        Assert.Equal("powerpoint", first.Engine);
        Assert.False(first.CacheHit);
        Assert.Single(com.Calls);
        Assert.Equal(1, first.PageCount);

        var secondOutput = temp.Combine("second.pdf");
        var second = await DocumentConversionService.ConvertFileAsync(input, secondOutput, options);
        Assert.True(second.Ok, second.Error);
        Assert.True(second.CacheHit);
        Assert.Equal("powerpoint", second.Engine);
        Assert.Equal(1, second.PageCount);
        Assert.True(second.OptionsHonored);
        Assert.Null(second.Warning);
        Assert.Single(com.Calls);
        Assert.Equal(File.ReadAllBytes(firstOutput), File.ReadAllBytes(secondOutput));

        var md5 = PptConversionCache.ComputeMd5(input);
        var key = PptOptions.CacheKey(md5, "auto", "powerpoint", options.PptLayout);
        Assert.True(File.Exists(Path.Combine(cacheDir, key + ".pdf")));
        Assert.False(File.Exists(Path.Combine(cacheDir, md5 + ".pdf")));
        Assert.Contains(key, new PdfConversionCacheIndex(cacheDir).ReadAll().Keys);
    }

    [Fact]
    public async Task Ppt_cloud_without_allow_cloud_com_uses_libreoffice_and_runner_injection()
    {
        using var temp = new TempDirectory();
        var input = ValidPptx(temp);
        var output = temp.Combine("cloud.pdf");
        var com = new FakePptComRunner();
        var soffice = new FakeSofficeRunner { PdfText = "CLOUD-LO" };
        var options = new DocumentConversionOptions
        {
            FromCloud = true,
            AllowCloudCom = false,
            LibreOfficePath = "soffice.exe",
            PptBackend = Backend(true, true, true, com),
        };

        var result = await DocumentConversionService.ConvertFileAsync(input, output, options, soffice);
        Assert.True(result.Ok, result.Error);
        Assert.Equal("libreoffice", result.Engine);
        Assert.Empty(com.Calls);
        Assert.Single(soffice.Specs);
        Assert.True(PdfProductValidator.LooksLikePdf(output));
    }

    [Fact]
    public async Task Ppt_libreoffice_fallback_propagates_options_honored_warning_and_cache_hit()
    {
        using var temp = new TempDirectory();
        var input = ValidPptx(temp);
        var cacheDir = temp.Combine("cache");
        var soffice = new FakeSofficeRunner { PdfText = "DEGRADED" };
        var options = new DocumentConversionOptions
        {
            PptLayout = new PptLayoutOptions { Layout = PptOptions.LayoutHandouts, SlidesPerPage = 4 },
            ConversionCacheDirectory = cacheDir,
            LibreOfficePath = "soffice.exe",
            PptBackend = Backend(false, false, true),
        };

        var first = await DocumentConversionService.ConvertFileAsync(input, temp.Combine("first.pdf"), options, soffice);
        Assert.True(first.Ok, first.Error);
        Assert.Equal("libreoffice", first.Engine);
        Assert.False(first.OptionsHonored);
        Assert.False(first.CacheHit);
        Assert.Contains("LibreOffice", first.Warning);
        Assert.Single(soffice.Specs);

        var second = await DocumentConversionService.ConvertFileAsync(input, temp.Combine("second.pdf"), options, soffice);
        Assert.True(second.Ok, second.Error);
        Assert.True(second.CacheHit);
        Assert.Equal("libreoffice", second.Engine);
        Assert.False(second.OptionsHonored);
        Assert.Equal(first.Warning, second.Warning);
        Assert.Equal(1, soffice.Calls);
    }

    [Fact]
    public async Task Ppt_dps_and_odp_route_through_ppt_printer_not_legacy_office_route()
    {
        using var temp = new TempDirectory();
        var dps = temp.Combine("deck.dps");
        PptFixtures.CreateOle(dps);
        var wpsCom = new FakePptComRunner
        {
            Handler = call =>
            {
                PptTestPdf.Write(call.OutputPdfPath, text: "WPS-COM");
                return new PptComRunResult(true, null, OptionsApplied: FakePptComRunner.DefaultApplied(call.Options), Layout: call.Options.Layout);
            },
        };
        var dpsResult = await DocumentConversionService.ConvertFileAsync(
            dps,
            temp.Combine("dps.pdf"),
            new DocumentConversionOptions { PptBackend = Backend(true, true, true, wpsCom) });
        Assert.True(dpsResult.Ok, dpsResult.Error);
        Assert.Equal("wps", dpsResult.Engine);
        Assert.Equal("wps", Assert.Single(wpsCom.Calls).Engine);

        var odp = temp.Combine("deck.odp");
        PptFixtures.CreateOdp(odp);
        var pptCom = new FakePptComRunner
        {
            Handler = call =>
            {
                PptTestPdf.Write(call.OutputPdfPath, text: "PPT-COM");
                return new PptComRunResult(true, null, OptionsApplied: FakePptComRunner.DefaultApplied(call.Options), Layout: call.Options.Layout);
            },
        };
        var odpResult = await DocumentConversionService.ConvertFileAsync(
            odp,
            temp.Combine("odp.pdf"),
            new DocumentConversionOptions { PptBackend = Backend(true, true, true, pptCom) });
        Assert.True(odpResult.Ok, odpResult.Error);
        Assert.Equal("powerpoint", odpResult.Engine);
        Assert.Equal("powerpoint", Assert.Single(pptCom.Calls).Engine);
    }

    [Fact]
    public async Task Ppt_failure_returns_chinese_error_and_preserves_existing_output()
    {
        using var temp = new TempDirectory();
        var input = ValidPptx(temp);
        var output = temp.Combine("existing.pdf");
        File.WriteAllText(output, "KEEP");
        var result = await DocumentConversionService.ConvertFileAsync(
            input,
            output,
            new DocumentConversionOptions { PptBackend = Backend(false, false, false) });
        Assert.False(result.Ok);
        Assert.Equal("none", result.Engine);
        Assert.Equal(PptErrorCodes.NoEngineAvailable, result.Code);
        Assert.Contains("没有可用的演示文稿转换引擎", result.Error);
        Assert.Equal("KEEP", File.ReadAllText(output));
        Assert.True(result.OptionsHonored);
        Assert.False(result.CacheHit);
    }
}
