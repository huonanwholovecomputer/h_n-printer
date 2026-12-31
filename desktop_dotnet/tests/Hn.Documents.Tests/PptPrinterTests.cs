using System.Text;
using Hn.Core.Presentation;
using Hn.Documents.External;
using Hn.Documents.Presentation;

namespace Hn.Documents.Tests;

public class PptPrinterTests
{
    private static PptPrinterBackend Backend(
        bool powerpoint = false,
        bool wps = false,
        bool libreOffice = false,
        IPptComRunner? com = null,
        IExternalProcessRunner? external = null)
    {
        return new PptPrinterBackend
        {
            Probe = () => new PptEngineAvailability(powerpoint, wps, libreOffice),
            ComRunner = com,
            ExternalRunner = external,
            LibreOfficeLocator = _ => "soffice.exe",
            ComTimeout = TimeSpan.FromSeconds(5),
        };
    }

    private static string ValidPptx(TempDirectory temp, string name = "deck.pptx", string application = "Microsoft Office PowerPoint")
    {
        var path = temp.Combine(name);
        PptFixtures.CreatePptxWithApplication(path, application);
        return path;
    }

    [Fact]
    public void Validate_checks_empty_encrypted_headers_and_zip_structure_with_stable_codes()
    {
        using var temp = new TempDirectory();

        var missing = PptSourceValidator.Check(temp.Combine("missing.pptx"));
        Assert.False(missing.Ok);
        Assert.Equal(PptErrorCodes.DocumentNotFound, missing.Code);

        var empty = temp.Combine("empty.pptx");
        File.WriteAllBytes(empty, Array.Empty<byte>());
        Assert.Equal(PptErrorCodes.EmptyFile, PptSourceValidator.Check(empty).Code);

        var encryptedAscii = temp.Combine("enc-ai.pptx");
        File.WriteAllBytes(encryptedAscii, Encoding.ASCII.GetBytes("....EncryptedPackage...."));
        Assert.Equal(PptErrorCodes.Encrypted, PptSourceValidator.Check(encryptedAscii).Code);
        Assert.Throws<PptExportException>(() => PptPrinter.Validate(encryptedAscii));

        var encryptedUnicode = temp.Combine("enc-uni.ppt");
        File.WriteAllBytes(encryptedUnicode, Encoding.Unicode.GetBytes("EncryptedPackage"));
        Assert.Equal(PptErrorCodes.Encrypted, PptSourceValidator.Check(encryptedUnicode).Code);

        var badPpt = temp.Combine("bad.ppt");
        File.WriteAllText(badPpt, "not ole");
        var badPptResult = PptSourceValidator.Check(badPpt);
        Assert.Equal(PptErrorCodes.InvalidFormat, badPptResult.Code);
        Assert.Contains(".ppt", badPptResult.Error);
        Assert.Contains("OLE", badPptResult.Error);

        var goodPpt = temp.Combine("good.ppt");
        PptFixtures.CreateOle(goodPpt);
        Assert.True(PptSourceValidator.Check(goodPpt).Ok);

        var badDps = temp.Combine("bad.dps");
        File.WriteAllText(badDps, "not ole");
        Assert.Equal(PptErrorCodes.InvalidFormat, PptSourceValidator.Check(badDps).Code);
        var goodDps = temp.Combine("good.dps");
        PptFixtures.CreateOle(goodDps);
        Assert.True(PptSourceValidator.Check(goodDps).Ok);

        var badPptx = temp.Combine("bad.pptx");
        File.WriteAllText(badPptx, "not zip");
        Assert.Equal(PptErrorCodes.InvalidFormat, PptSourceValidator.Check(badPptx).Code);

        var corruptPptx = temp.Combine("corrupt.pptx");
        File.WriteAllBytes(corruptPptx, new byte[] { (byte)'P', (byte)'K', 3, 4, 0, 1, 2, 3, 4 });
        Assert.Equal(PptErrorCodes.CorruptFile, PptSourceValidator.Check(corruptPptx).Code);

        var noPresentation = temp.Combine("nopres.pptx");
        using (var zip = System.IO.Compression.ZipFile.Open(noPresentation, System.IO.Compression.ZipArchiveMode.Create))
        {
            using var writer = new StreamWriter(zip.CreateEntry("other.xml").Open());
            writer.Write("<x/>");
        }

        Assert.Equal(PptErrorCodes.InvalidFormat, PptSourceValidator.Check(noPresentation).Code);

        var goodPptx = ValidPptx(temp, "good.pptx");
        Assert.True(PptSourceValidator.Check(goodPptx).Ok);

        var badOdp = temp.Combine("bad.odp");
        File.WriteAllText(badOdp, "not zip");
        Assert.Equal(PptErrorCodes.InvalidFormat, PptSourceValidator.Check(badOdp).Code);

        var goodOdp = temp.Combine("good.odp");
        PptFixtures.CreateOdp(goodOdp);
        Assert.True(PptSourceValidator.Check(goodOdp).Ok);

        var odpWithPresentation = temp.Combine("pres.odp");
        using (var zip = System.IO.Compression.ZipFile.Open(odpWithPresentation, System.IO.Compression.ZipArchiveMode.Create))
        {
            using var writer = new StreamWriter(zip.CreateEntry("presentation.xml").Open());
            writer.Write("<p:presentation/>");
        }

        Assert.True(PptSourceValidator.Check(odpWithPresentation).Ok);

        var wrong = temp.Combine("page.pdf");
        File.WriteAllText(wrong, "x");
        var wrongResult = PptSourceValidator.Check(wrong);
        Assert.Equal(PptErrorCodes.UnsupportedFormat, wrongResult.Code);
        Assert.Contains("演示文稿", wrongResult.Error);
    }

    [Fact]
    public void Author_engine_reads_pptx_app_xml_and_scans_ppt_bytes()
    {
        using var temp = new TempDirectory();
        var pptPptx = temp.Combine("pp.pptx");
        PptFixtures.CreatePptxWithApplication(pptPptx, "Microsoft Office PowerPoint");
        Assert.Equal(PptOptions.EnginePowerPoint, PptPrinter.AuthorEngine(pptPptx));

        var wpsPptx = temp.Combine("wps.pptx");
        PptFixtures.CreatePptxWithApplication(wpsPptx, "WPS 演示");
        Assert.Equal(PptOptions.EngineWps, PptPrinter.AuthorEngine(wpsPptx));

        var kingsoftPptx = temp.Combine("ks.pptx");
        PptFixtures.CreatePptxWithApplication(kingsoftPptx, "Kingsoft Office");
        Assert.Equal(PptOptions.EngineWps, PptPrinter.AuthorEngine(kingsoftPptx));

        var unknownPptx = temp.Combine("unknown.pptx");
        PptFixtures.CreatePptx(unknownPptx);
        Assert.Equal(string.Empty, PptPrinter.AuthorEngine(unknownPptx));

        var ppPpt = temp.Combine("pp.ppt");
        PptFixtures.CreateOle(ppPpt, "PowerPoint");
        Assert.Equal(PptOptions.EnginePowerPoint, PptPrinter.AuthorEngine(ppPpt));

        // WPS 也写通用词 PowerPoint，但 UTF-16LE 的 WPP 痕迹优先判 wps。
        var wpsPpt = temp.Combine("wps.ppt");
        PptFixtures.CreateOle(wpsPpt, "PowerPointWPP");
        Assert.Equal(PptOptions.EngineWps, PptPrinter.AuthorEngine(wpsPpt));

        var dps = temp.Combine("deck.dps");
        File.WriteAllBytes(dps, new byte[] { 1, 2, 3 });
        Assert.Equal(PptOptions.EngineWps, PptPrinter.AuthorEngine(dps));

        var odp = temp.Combine("deck.odp");
        File.WriteAllBytes(odp, new byte[] { 1, 2, 3 });
        Assert.Equal(string.Empty, PptPrinter.AuthorEngine(odp));

        Assert.Equal(string.Empty, PptPrinter.AuthorEngine(temp.Combine("missing.pptx")));
        Assert.Equal(string.Empty, PptPrinter.AuthorEngine(null));
    }

    [Fact]
    public void Probe_respects_test_environment_and_is_cached_until_reset()
    {
        var previousNoProbe = Environment.GetEnvironmentVariable("HN_NO_ENGINE_PROBE");
        var previousCom = Environment.GetEnvironmentVariable("HN_OFFICE_COM");
        try
        {
            Environment.SetEnvironmentVariable("HN_NO_ENGINE_PROBE", "1");
            Environment.SetEnvironmentVariable("HN_OFFICE_COM", null);
            PptPrinter.ResetProbeCache();
            var disabled = PptPrinter.GetAvailability();
            Assert.False(disabled.PowerPoint);
            Assert.False(disabled.Wps);
            Assert.False(disabled.LibreOffice);
            Assert.False(disabled.Any);
            Assert.Equal(disabled, PptPrinter.ProbeEngines());

            Environment.SetEnvironmentVariable("HN_NO_ENGINE_PROBE", null);
            Environment.SetEnvironmentVariable("HN_OFFICE_COM", "0");
            PptPrinter.ResetProbeCache();
            var comDisabled = PptPrinter.GetAvailability();
            Assert.False(comDisabled.PowerPoint);
            Assert.False(comDisabled.Wps);
            Assert.Equal(comDisabled, PptPrinter.ProbeEngines());

            Environment.SetEnvironmentVariable("HN_OFFICE_COM", "1");
            PptPrinter.ResetProbeCache();
            var fresh = PptPrinter.ProbeEngines();
            Assert.Equal(fresh, PptPrinter.GetAvailability());
            Assert.Equal(fresh.PowerPoint, PptPrinter.GetLiveEngines().Contains(PptOptions.EnginePowerPoint));
            Assert.Equal(fresh.Wps, PptPrinter.GetLiveEngines().Contains(PptOptions.EngineWps));
            Assert.Equal(fresh.LibreOffice, PptPrinter.GetLiveEngines().Contains(PptOptions.EngineLibreOffice));
        }
        finally
        {
            Environment.SetEnvironmentVariable("HN_NO_ENGINE_PROBE", previousNoProbe);
            Environment.SetEnvironmentVariable("HN_OFFICE_COM", previousCom);
            PptPrinter.ResetProbeCache();
        }
    }

    [Fact]
    public void Engine_order_follows_python_rules_for_extensions_preference_and_cloud()
    {
        Assert.Equal(
            new[] { "powerpoint", "wps", "libreoffice" },
            PptPrinter.BuildEngineOrder(".pptx", "", false, false));
        Assert.Equal(
            new[] { "wps", "libreoffice" },
            PptPrinter.BuildEngineOrder(".dps", "", false, false));
        Assert.Equal(
            new[] { "libreoffice", "wps" },
            PptPrinter.BuildEngineOrder(".dps", "libreoffice", false, false));
        Assert.Equal(
            new[] { "wps", "libreoffice" },
            PptPrinter.BuildEngineOrder(".dps", "powerpoint", false, false));
        Assert.Equal(
            new[] { "powerpoint", "wps", "libreoffice" },
            PptPrinter.BuildEngineOrder(".odp", "", false, false));
        Assert.Equal(
            new[] { "wps", "powerpoint", "libreoffice" },
            PptPrinter.BuildEngineOrder(".pptx", "wps", false, false));
        Assert.Equal(
            new[] { "libreoffice" },
            PptPrinter.BuildEngineOrder(".pptx", "wps", true, false));
        Assert.Equal(
            new[] { "wps", "powerpoint", "libreoffice" },
            PptPrinter.BuildEngineOrder(".pptx", "wps", true, true));
    }

    [Theory]
    [InlineData("slides", 4, 1)]
    [InlineData("handouts", 1, 10)]
    [InlineData("handouts", 2, 2)]
    [InlineData("handouts", 3, 3)]
    [InlineData("handouts", 4, 8)]
    [InlineData("handouts", 6, 4)]
    [InlineData("handouts", 9, 9)]
    [InlineData("notes", 4, 5)]
    [InlineData("outline", 4, 6)]
    public void Output_type_mapping_matches_python(string layout, int slidesPerPage, int expected)
    {
        Assert.Equal(expected, PptPrinter.OutputTypeCode(layout, slidesPerPage));
    }

    [Fact]
    public async Task Export_copies_source_to_private_temp_file_and_cleans_it_up()
    {
        using var temp = new TempDirectory();
        var input = ValidPptx(temp);
        var originalBytes = File.ReadAllBytes(input);
        var output = temp.Combine("out.pdf");
        var com = new FakePptComRunner();
        var result = await PptPrinter.ExportToPdfAsync(
            Backend(powerpoint: true, com: com),
            input,
            output,
            options: null,
            cancellationToken: CancellationToken.None);

        Assert.True(result.Ok, result.Error);
        Assert.Equal("powerpoint", result.Engine);
        Assert.Equal("slides", result.Layout);
        Assert.Equal("powerpoint", result.AuthorEngine);
        Assert.False(result.CacheHit);
        var call = Assert.Single(com.Calls);
        Assert.NotEqual(input, call.InputPath);
        Assert.True(call.InputExists);
        Assert.Equal(originalBytes, call.InputBytes);
        Assert.False(File.Exists(call.InputPath));
        Assert.Equal(originalBytes, File.ReadAllBytes(input));
        Assert.True(PdfProductValidator.LooksLikePdf(output));
    }

    [Fact]
    public async Task Chain_falls_back_powerpoint_wps_then_libreoffice_and_marks_degraded_options()
    {
        using var temp = new TempDirectory();
        var input = ValidPptx(temp);
        var output = temp.Combine("out.pdf");
        var com = new FakePptComRunner
        {
            Handler = call =>
            {
                if (call.Engine == PptOptions.EnginePowerPoint)
                {
                    return new PptComRunResult(false, "PowerPoint 不可用", PptErrorCodes.ComFailed);
                }

                PptTestPdf.Write(call.OutputPdfPath, text: "WPS");
                return new PptComRunResult(
                    true,
                    null,
                    OptionsApplied: FakePptComRunner.DefaultApplied(call.Options),
                    Layout: call.Options.Layout,
                    SlideCount: 4);
            },
        };
        var options = new PptLayoutOptions
        {
            Layout = PptOptions.LayoutHandouts,
            SlidesPerPage = 6,
            HandoutOrder = PptOptions.OrderVertical,
        };
        var result = await PptPrinter.ExportToPdfAsync(
            Backend(powerpoint: true, wps: true, com: com),
            input,
            output,
            options: options,
            cancellationToken: CancellationToken.None);
        Assert.True(result.Ok, result.Error);
        Assert.Equal("wps", result.Engine);
        Assert.Equal("handouts", result.Layout);
        Assert.True(result.OptionsHonored);
        Assert.Null(result.Warning);
        Assert.Equal(new[] { "powerpoint", "wps" }, com.Calls.Select(call => call.Engine).ToArray());

        // PowerPoint/WPS 都失败 → LibreOffice 兜底：只支持 1-up slides，版式选项明写未生效。
        var fallbackCom = new FakePptComRunner
        {
            Handler = call => new PptComRunResult(false, call.Engine + " 失败", PptErrorCodes.ComFailed),
        };
        var lo = new FakeSofficeRunner();
        var fallbackOutput = temp.Combine("fallback.pdf");
        var fallback = await PptPrinter.ExportToPdfAsync(
            Backend(powerpoint: true, wps: true, libreOffice: true, com: fallbackCom, external: lo),
            input,
            fallbackOutput,
            options: options,
            cancellationToken: CancellationToken.None);
        Assert.True(fallback.Ok, fallback.Error);
        Assert.Equal("libreoffice", fallback.Engine);
        Assert.Equal("slides", fallback.Layout);
        Assert.True(fallback.Fallback);
        Assert.False(fallback.OptionsHonored);
        Assert.Contains("LibreOffice", fallback.Warning);
        Assert.Contains("每页 1 张幻灯片", fallback.Warning);
        Assert.NotNull(fallback.OptionsApplied);
        Assert.False(fallback.OptionsApplied!["layout"]);
        Assert.False(fallback.OptionsApplied["slides_per_page"]);
        Assert.False(fallback.OptionsApplied["handout_order"]);
        Assert.Equal(1, lo.Calls);
        Assert.NotNull(fallbackCom);
        Assert.True(PdfProductValidator.LooksLikePdf(fallbackOutput));
    }

    [Fact]
    public async Task Libreoffice_with_default_options_is_honored_and_has_no_warning()
    {
        using var temp = new TempDirectory();
        var input = ValidPptx(temp);
        var output = temp.Combine("out.pdf");
        var lo = new FakeSofficeRunner();
        var result = await PptPrinter.ExportToPdfAsync(
            Backend(libreOffice: true, external: lo),
            input,
            output,
            options: new PptLayoutOptions(),
            cancellationToken: CancellationToken.None);
        Assert.True(result.Ok, result.Error);
        Assert.Equal("libreoffice", result.Engine);
        Assert.True(result.OptionsHonored);
        Assert.Null(result.Warning);
        Assert.Equal(1, lo.Calls);
        Assert.True(PdfProductValidator.LooksLikePdf(output));
    }

    [Fact]
    public async Task Dps_skips_powerpoint_and_odp_uses_full_chain()
    {
        using var temp = new TempDirectory();
        var dps = temp.Combine("deck.dps");
        PptFixtures.CreateOle(dps);
        var com = new FakePptComRunner
        {
            Handler = call => new PptComRunResult(false, call.Engine + " 失败", PptErrorCodes.ComFailed),
        };
        var lo = new FakeSofficeRunner();
        var dpsResult = await PptPrinter.ExportToPdfAsync(
            Backend(powerpoint: true, wps: true, libreOffice: true, com: com, external: lo),
            dps,
            temp.Combine("dps.pdf"),
            cancellationToken: CancellationToken.None);
        Assert.True(dpsResult.Ok, dpsResult.Error);
        Assert.Equal("libreoffice", dpsResult.Engine);
        Assert.Equal(new[] { "wps" }, com.Calls.Select(call => call.Engine).ToArray());

        var odp = temp.Combine("deck.odp");
        PptFixtures.CreateOdp(odp);
        var odpCom = new FakePptComRunner
        {
            Handler = call => new PptComRunResult(false, call.Engine + " 失败", PptErrorCodes.ComFailed),
        };
        var odpLo = new FakeSofficeRunner();
        var odpResult = await PptPrinter.ExportToPdfAsync(
            Backend(powerpoint: true, wps: true, libreOffice: true, com: odpCom, external: odpLo),
            odp,
            temp.Combine("odp.pdf"),
            cancellationToken: CancellationToken.None);
        Assert.True(odpResult.Ok, odpResult.Error);
        Assert.Equal("libreoffice", odpResult.Engine);
        Assert.Equal(new[] { "powerpoint", "wps" }, odpCom.Calls.Select(call => call.Engine).ToArray());
        Assert.Equal(1, odpLo.Calls);
    }

    [Fact]
    public async Task Preferred_engine_moves_to_front_but_still_falls_back()
    {
        using var temp = new TempDirectory();
        var input = ValidPptx(temp);
        var com = new FakePptComRunner();
        var result = await PptPrinter.ExportToPdfAsync(
            Backend(powerpoint: true, wps: true, com: com),
            input,
            temp.Combine("out.pdf"),
            preferredEngine: "wps",
            cancellationToken: CancellationToken.None);
        Assert.True(result.Ok, result.Error);
        Assert.Equal("wps", result.Engine);
        Assert.Equal(new[] { "wps" }, com.Calls.Select(call => call.Engine).ToArray());

        var lo = new FakeSofficeRunner();
        var loResult = await PptPrinter.ExportToPdfAsync(
            Backend(powerpoint: true, wps: true, libreOffice: true, com: new FakePptComRunner(), external: lo),
            input,
            temp.Combine("lo.pdf"),
            preferredEngine: "libreoffice",
            cancellationToken: CancellationToken.None);
        Assert.True(loResult.Ok, loResult.Error);
        Assert.Equal("libreoffice", loResult.Engine);
        Assert.Equal(0, loResult.SlideCount);
    }

    [Fact]
    public async Task Cloud_without_allow_cloud_com_only_uses_libreoffice_and_never_calls_com()
    {
        using var temp = new TempDirectory();
        var input = ValidPptx(temp);
        var com = new FakePptComRunner();
        var lo = new FakeSofficeRunner();
        var result = await PptPrinter.ExportToPdfAsync(
            Backend(powerpoint: true, wps: true, libreOffice: true, com: com, external: lo),
            input,
            temp.Combine("cloud.pdf"),
            fromCloud: true,
            allowCloudCom: false,
            cancellationToken: CancellationToken.None);
        Assert.True(result.Ok, result.Error);
        Assert.Equal("libreoffice", result.Engine);
        Assert.Empty(com.Calls);
        Assert.Equal(1, lo.Calls);

        // 管理员显式 AllowCloudCom：允许 COM，但来源标记透传给 COM runner（要求 AutomationSecurity=3 fail-closed）。
        var allowedCom = new FakePptComRunner();
        var allowed = await PptPrinter.ExportToPdfAsync(
            Backend(powerpoint: true, wps: true, libreOffice: true, com: allowedCom, external: new FakeSofficeRunner()),
            input,
            temp.Combine("allowed.pdf"),
            fromCloud: true,
            allowCloudCom: true,
            cancellationToken: CancellationToken.None);
        Assert.True(allowed.Ok, allowed.Error);
        Assert.Equal("powerpoint", allowed.Engine);
        var call = Assert.Single(allowedCom.Calls);
        Assert.True(call.FromCloud);

        // AllowCloudCom 但 COM 因 AutomationSecurity=3 不可设而 fail-closed → 降级 LO。
        var hardeningFail = new FakePptComRunner
        {
            Handler = _ => new PptComRunResult(false, "无法设置 AutomationSecurity=3", PptErrorCodes.ComHardeningFailed),
        };
        var hardeningLo = new FakeSofficeRunner();
        var hardeningResult = await PptPrinter.ExportToPdfAsync(
            Backend(powerpoint: true, wps: true, libreOffice: true, com: hardeningFail, external: hardeningLo),
            input,
            temp.Combine("hardening.pdf"),
            fromCloud: true,
            allowCloudCom: true,
            cancellationToken: CancellationToken.None);
        Assert.True(hardeningResult.Ok, hardeningResult.Error);
        Assert.Equal("libreoffice", hardeningResult.Engine);
        Assert.Equal(1, hardeningLo.Calls);
    }

    [Fact]
    public async Task All_engine_failures_keep_existing_output_and_report_chinese_summary()
    {
        using var temp = new TempDirectory();
        var input = ValidPptx(temp);
        var output = temp.Combine("existing.pdf");
        File.WriteAllText(output, "KEEP-ME");
        var com = new FakePptComRunner
        {
            Handler = call =>
            {
                File.WriteAllText(call.OutputPdfPath, "not a pdf");
                return new PptComRunResult(true, null, OptionsApplied: FakePptComRunner.DefaultApplied(call.Options));
            },
        };
        var lo = new FakeSofficeRunner { ShouldFail = _ => true };
        var result = await PptPrinter.ExportToPdfAsync(
            Backend(powerpoint: true, wps: true, libreOffice: true, com: com, external: lo),
            input,
            output,
            cancellationToken: CancellationToken.None);
        Assert.False(result.Ok);
        Assert.Equal(PptErrorCodes.AllEnginesFailed, result.Code);
        Assert.Equal("KEEP-ME", File.ReadAllText(output));
        Assert.Contains("演示文稿转 PDF 失败", result.Error);
        Assert.Contains("PowerPoint", result.Error);
        Assert.Contains("WPS", result.Error);
        Assert.Contains("LibreOffice", result.Error);
        Assert.Contains("产物无效", result.Error);
        Assert.Equal(2, com.Calls.Count);
        Assert.Equal(1, lo.Calls);

        var none = await PptPrinter.ExportToPdfAsync(
            Backend(),
            input,
            temp.Combine("none.pdf"),
            cancellationToken: CancellationToken.None);
        Assert.False(none.Ok);
        Assert.Equal(PptErrorCodes.NoEngineAvailable, none.Code);
        Assert.Contains("没有可用的演示文稿转换引擎", none.Error);
        Assert.False(File.Exists(temp.Combine("none.pdf")));

        // 云端未放行 COM 且 LibreOffice 不可用：不允许回退到 PowerPoint/WPS COM。
        var cloudNoEngine = await PptPrinter.ExportToPdfAsync(
            Backend(powerpoint: true, wps: true, libreOffice: false),
            input,
            temp.Combine("cloud-none.pdf"),
            fromCloud: true,
            allowCloudCom: false,
            cancellationToken: CancellationToken.None);
        Assert.False(cloudNoEngine.Ok);
        Assert.Equal(PptErrorCodes.NoEngineAvailable, cloudNoEngine.Code);
        Assert.Contains("云端来源已禁用", cloudNoEngine.Error);
    }

    [Fact]
    public async Task Cancellation_returns_cancelled_without_calling_engines()
    {
        using var temp = new TempDirectory();
        var input = ValidPptx(temp);
        var output = temp.Combine("cancelled.pdf");
        var com = new FakePptComRunner();
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var result = await PptPrinter.ExportToPdfAsync(
            Backend(powerpoint: true, com: com),
            input,
            output,
            cancellationToken: cts.Token);
        Assert.False(result.Ok);
        Assert.Equal(PptErrorCodes.Cancelled, result.Code);
        Assert.Empty(com.Calls);
        Assert.False(File.Exists(output));
    }
}
