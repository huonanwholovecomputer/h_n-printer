using Hn.Core.Presentation;
using Hn.Documents.External;
using Hn.Documents.Presentation;
using Hn.Raster;

namespace Hn.Documents.Tests;

public class PresentationComRunnerTests
{
    private static OutOfProcessPresentationComRunner Runner(FakePptComWorld world) =>
        new(world.CreateApp);

    private static string InputFile(TempDirectory temp, string name = "deck.pptx")
    {
        var path = temp.Combine(name);
        PptFixtures.CreatePptx(path);
        return path;
    }

    private static PptComRunResult Run(
        OutOfProcessPresentationComRunner runner,
        string engine,
        string inputPath,
        string outputPath,
        PptLayoutOptions options,
        bool fromCloud = false,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        var progId = engine == PptOptions.EnginePowerPoint ? "PowerPoint.Application" : "KWPP.Application";
        return runner.Run(engine, progId, inputPath, outputPath, options, fromCloud, timeout ?? TimeSpan.FromSeconds(10), cancellationToken);
    }

    [Fact]
    public void PowerPoint_handouts_passes_exact_export_arguments_print_options_and_hardening()
    {
        using var temp = new TempDirectory();
        var input = InputFile(temp);
        var output = temp.Combine("out.pdf");
        var world = new FakePptComWorld();
        var options = new PptLayoutOptions
        {
            Layout = PptOptions.LayoutHandouts,
            SlidesPerPage = 4,
            HandoutOrder = PptOptions.OrderHorizontal,
        };

        var result = Run(Runner(world), PptOptions.EnginePowerPoint, input, output, options);

        Assert.True(result.Ok, result.Error);
        Assert.Equal("handouts", result.Layout);
        Assert.Equal(4, result.SlideCount);
        Assert.Equal(720.0 / 540.0, result.SlideAspect, 3);
        Assert.True(result.OptionsHonored);
        Assert.Null(result.Warning);

        var open = Assert.Single(world.OpenCalls);
        Assert.Equal(input, open.FileName);
        Assert.True(open.ReadOnly);
        Assert.False(open.Untitled);
        Assert.False(open.WithWindow);

        var args = world.ExportArgsByProgId["PowerPoint.Application"];
        Assert.Equal(15, args.Count);
        Assert.Equal(output, args[0]);
        Assert.Equal(2, Assert.IsType<int>(args[1]));
        Assert.Equal(2, Assert.IsType<int>(args[2]));
        Assert.Equal(0, Assert.IsType<int>(args[3]));
        Assert.Equal(2, Assert.IsType<int>(args[4]));
        Assert.Equal(8, Assert.IsType<int>(args[5]));
        Assert.Equal(0, Assert.IsType<int>(args[6]));
        Assert.Null(args[7]);
        Assert.Equal(1, Assert.IsType<int>(args[8]));
        Assert.Equal(string.Empty, Assert.IsType<string>(args[9]));
        Assert.False(Assert.IsType<bool>(args[10]));
        Assert.True(Assert.IsType<bool>(args[11]));
        Assert.True(Assert.IsType<bool>(args[12]));
        Assert.True(Assert.IsType<bool>(args[13]));
        Assert.False(Assert.IsType<bool>(args[14]));

        var po = world.PrintOptionsSets["PowerPoint.Application"].ToDictionary(pair => pair.Name, pair => pair.Value);
        Assert.Equal(8, Assert.IsType<int>(po["OutputType"]));
        Assert.Equal(2, Assert.IsType<int>(po["HandoutOrder"]));
        Assert.Equal(0, Assert.IsType<int>(po["FrameSlides"]));
        Assert.Equal(0, Assert.IsType<int>(po["PrintHiddenSlides"]));

        var props = world.AppPropertySets["PowerPoint.Application"].ToDictionary(pair => pair.Name, pair => pair.Value);
        Assert.False(Assert.IsType<bool>(props["Visible"]));
        Assert.Equal(1, Assert.IsType<int>(props["DisplayAlerts"]));
        Assert.Equal(3, Assert.IsType<int>(props["AutomationSecurity"]));

        Assert.NotNull(result.Hardened);
        Assert.True(result.Hardened!["Visible=False"]);
        Assert.True(result.Hardened["DisplayAlerts=ppAlertsNone"]);
        Assert.True(result.Hardened["AutomationSecurity=3"]);

        Assert.NotNull(result.OptionsApplied);
        Assert.True(result.OptionsApplied!["layout"]);
        Assert.True(result.OptionsApplied["slides_per_page"]);
        Assert.True(result.OptionsApplied["handout_order"]);
        Assert.True(result.OptionsApplied["frame_slides"]);
        Assert.True(result.OptionsApplied["print_hidden"]);
        Assert.False(result.OptionsApplied.ContainsKey("handout_orientation"));

        Assert.Single(world.CloseCalls);
        Assert.Single(world.QuitCalls);
        Assert.True(world.Log.IndexOf("PowerPoint.Application:Close") < world.Log.IndexOf("PowerPoint.Application:Quit"));
        Assert.True(PdfProductValidator.LooksLikePdf(output));
    }

    [Theory]
    [InlineData("slides", 4, "horizontal", 0, 1, 2)]
    [InlineData("notes", 4, "horizontal", 0, 5, 2)]
    [InlineData("outline", 4, "horizontal", 0, 6, 2)]
    [InlineData("handouts", 1, "horizontal", 0, 10, 2)]
    [InlineData("handouts", 2, "horizontal", 0, 2, 2)]
    [InlineData("handouts", 3, "horizontal", 0, 3, 2)]
    [InlineData("handouts", 4, "horizontal", 0, 8, 2)]
    [InlineData("handouts", 6, "vertical", 0, 4, 1)]
    [InlineData("handouts", 9, "horizontal", 0, 9, 2)]
    public void PowerPoint_output_type_and_handout_order_matrix(
        string layout,
        int slidesPerPage,
        string order,
        int frameArg,
        int expectedOutputType,
        int expectedOrder)
    {
        using var temp = new TempDirectory();
        var input = InputFile(temp);
        var output = temp.Combine("out.pdf");
        var world = new FakePptComWorld();
        var options = new PptLayoutOptions
        {
            Layout = layout,
            SlidesPerPage = slidesPerPage,
            HandoutOrder = order,
        };

        var result = Run(Runner(world), PptOptions.EnginePowerPoint, input, output, options);

        Assert.True(result.Ok, result.Error);
        var args = world.ExportArgsByProgId["PowerPoint.Application"];
        Assert.Equal(frameArg, Assert.IsType<int>(args[3]));
        Assert.Equal(expectedOrder, Assert.IsType<int>(args[4]));
        Assert.Equal(expectedOutputType, Assert.IsType<int>(args[5]));
        Assert.Equal(0, Assert.IsType<int>(args[6]));

        var po = world.PrintOptionsSets["PowerPoint.Application"].ToDictionary(pair => pair.Name, pair => pair.Value);
        Assert.Equal(expectedOutputType, Assert.IsType<int>(po["OutputType"]));
        if (layout == "handouts")
        {
            Assert.Equal(expectedOrder, Assert.IsType<int>(po["HandoutOrder"]));
            Assert.True(result.OptionsApplied!["slides_per_page"]);
            Assert.True(result.OptionsApplied["handout_order"]);
        }
        else
        {
            Assert.False(po.ContainsKey("HandoutOrder"));
        }
    }

    [Fact]
    public void Notes_orientation_sets_page_setup_only_for_explicit_orientation_and_layouts()
    {
        using var temp = new TempDirectory();
        var input = InputFile(temp);

        var portraitWorld = new FakePptComWorld();
        var portrait = Run(
            Runner(portraitWorld),
            PptOptions.EnginePowerPoint,
            input,
            temp.Combine("portrait.pdf"),
            new PptLayoutOptions { Layout = PptOptions.LayoutNotes, HandoutOrientation = PptOptions.OrientationPortrait });
        Assert.True(portrait.Ok, portrait.Error);
        Assert.Equal(new[] { 1 }, portraitWorld.NotesOrientationSets);
        Assert.True(portrait.OptionsApplied!["handout_orientation"]);
        Assert.True(portrait.OptionsHonored);

        var landscapeWorld = new FakePptComWorld();
        var landscape = Run(
            Runner(landscapeWorld),
            PptOptions.EnginePowerPoint,
            input,
            temp.Combine("landscape.pdf"),
            new PptLayoutOptions { Layout = PptOptions.LayoutHandouts, HandoutOrientation = PptOptions.OrientationLandscape });
        Assert.True(landscape.Ok, landscape.Error);
        Assert.Equal(new[] { 2 }, landscapeWorld.NotesOrientationSets);
        Assert.True(landscape.OptionsApplied!["handout_orientation"]);

        var outlineWorld = new FakePptComWorld();
        var outline = Run(
            Runner(outlineWorld),
            PptOptions.EnginePowerPoint,
            input,
            temp.Combine("outline.pdf"),
            new PptLayoutOptions { Layout = PptOptions.LayoutOutline, HandoutOrientation = PptOptions.OrientationAuto });
        Assert.True(outline.Ok, outline.Error);
        Assert.Empty(outlineWorld.NotesOrientationSets);
        Assert.False(outline.OptionsApplied!.ContainsKey("handout_orientation"));

        // slides 不用方向：即使传 portrait 也不碰 PageSetup。
        var slidesWorld = new FakePptComWorld();
        var slides = Run(
            Runner(slidesWorld),
            PptOptions.EnginePowerPoint,
            input,
            temp.Combine("slides.pdf"),
            new PptLayoutOptions { Layout = PptOptions.LayoutSlides, HandoutOrientation = PptOptions.OrientationPortrait });
        Assert.True(slides.Ok, slides.Error);
        Assert.Empty(slidesWorld.NotesOrientationSets);
        Assert.False(slides.OptionsApplied!.ContainsKey("handout_orientation"));

        // 设置失败：逐项记 false、Warning 中文，但导出仍继续。
        var rejectWorld = new FakePptComWorld { RejectNotesOrientation = true };
        var rejected = Run(
            Runner(rejectWorld),
            PptOptions.EnginePowerPoint,
            input,
            temp.Combine("rejected.pdf"),
            new PptLayoutOptions { Layout = PptOptions.LayoutHandouts, HandoutOrientation = PptOptions.OrientationLandscape });
        Assert.True(rejected.Ok, rejected.Error);
        Assert.False(rejected.OptionsApplied!["handout_orientation"]);
        Assert.False(rejected.OptionsHonored);
        Assert.Contains("NotesOrientation", rejected.Warning);
    }

    [Fact]
    public void PowerPoint_print_hidden_unhides_slides_in_opened_copy()
    {
        using var temp = new TempDirectory();
        var input = InputFile(temp);
        var originalBytes = File.ReadAllBytes(input);
        var output = temp.Combine("hidden.pdf");
        var world = new FakePptComWorld { SlideCount = 4 };
        world.HiddenSlides.Add(2);
        world.HiddenSlides.Add(3);

        var result = Run(
            Runner(world),
            PptOptions.EnginePowerPoint,
            input,
            output,
            new PptLayoutOptions { PrintHidden = true });

        Assert.True(result.Ok, result.Error);
        Assert.True(result.OptionsApplied!["print_hidden"]);
        Assert.True(result.OptionsHonored);
        Assert.Empty(world.HiddenSlides);
        Assert.Equal(
            new[] { ("PowerPoint.Application", 2, 0), ("PowerPoint.Application", 3, 0) },
            world.TransitionHiddenSets.ToArray());
        var args = world.ExportArgsByProgId["PowerPoint.Application"];
        Assert.Equal(-1, Assert.IsType<int>(args[6]));
        var po = world.PrintOptionsSets["PowerPoint.Application"].ToDictionary(pair => pair.Name, pair => pair.Value);
        Assert.Equal(-1, Assert.IsType<int>(po["PrintHiddenSlides"]));
        Assert.Equal(originalBytes, File.ReadAllBytes(input));

        // 未要求隐藏页：不遍历 Slides，打印隐藏页参数为 0。
        var plainWorld = new FakePptComWorld { SlideCount = 4 };
        plainWorld.HiddenSlides.Add(2);
        var plain = Run(Runner(plainWorld), PptOptions.EnginePowerPoint, input, temp.Combine("plain.pdf"), new PptLayoutOptions());
        Assert.True(plain.Ok, plain.Error);
        Assert.Empty(plainWorld.TransitionHiddenSets);
        Assert.Contains(2, plainWorld.HiddenSlides);
        Assert.Equal(0, Assert.IsType<int>(plainWorld.ExportArgsByProgId["PowerPoint.Application"][6]));
    }

    [Fact]
    public void WPS_handouts_writes_print_options_and_honors_frame_natively()
    {
        using var temp = new TempDirectory();
        var input = InputFile(temp);
        var output = temp.Combine("wps.pdf");
        var world = new FakePptComWorld();
        var options = new PptLayoutOptions
        {
            Layout = PptOptions.LayoutHandouts,
            SlidesPerPage = 2,
            HandoutOrder = PptOptions.OrderVertical,
            FrameSlides = true,
        };

        var result = Run(Runner(world), PptOptions.EngineWps, input, output, options);

        Assert.True(result.Ok, result.Error);
        Assert.True(result.OptionsHonored);
        Assert.True(result.OptionsApplied!["layout"]);
        Assert.True(result.OptionsApplied["slides_per_page"]);
        Assert.True(result.OptionsApplied["handout_order"]);
        Assert.True(result.OptionsApplied["frame_slides"]);
        Assert.True(result.OptionsApplied["print_hidden"]);

        var args = world.ExportArgsByProgId["KWPP.Application"];
        Assert.Equal(-1, Assert.IsType<int>(args[3]));
        Assert.Equal(1, Assert.IsType<int>(args[4]));
        Assert.Equal(2, Assert.IsType<int>(args[5]));
        Assert.Equal(0, Assert.IsType<int>(args[6]));

        var po = world.PrintOptionsSets["KWPP.Application"].ToDictionary(pair => pair.Name, pair => pair.Value);
        Assert.Equal(2, Assert.IsType<int>(po["OutputType"]));
        Assert.Equal(1, Assert.IsType<int>(po["HandoutOrder"]));
        Assert.Equal(-1, Assert.IsType<int>(po["FrameSlides"]));
        Assert.Equal(0, Assert.IsType<int>(po["PrintHiddenSlides"]));

        // WPS 原生加框：WPS 路径不调用 PDF 后处理（对无框页再 Apply slides 仍能画上）。
        Assert.True(PdfFrameOverlay.Apply(output, 4.0 / 3.0, "slides"));
    }

    [Fact]
    public async Task WPS_notes_fails_with_unsupported_and_chain_falls_back_to_powerpoint()
    {
        using var temp = new TempDirectory();
        var input = InputFile(temp);

        // 直接跑 runner：WPS notes → 明确失败，不调用 ExportAsFixedFormat。
        var directWorld = new FakePptComWorld();
        var directOutput = temp.Combine("direct.pdf");
        var direct = Run(
            Runner(directWorld),
            PptOptions.EngineWps,
            input,
            directOutput,
            new PptLayoutOptions { Layout = PptOptions.LayoutNotes });
        Assert.False(direct.Ok);
        Assert.Equal(PptErrorCodes.WpsNotesUnsupported, direct.Code);
        Assert.Contains("备注页", direct.Error);
        Assert.Empty(directWorld.ExportArgsByProgId);

        // 高优先级 WPS 失败 → 链降到 PowerPoint 并正常导出 notes。
        var world = new FakePptComWorld();
        var backend = new PptPrinterBackend
        {
            Probe = () => new PptEngineAvailability(true, true, false),
            ComRunner = Runner(world),
            ComTimeout = TimeSpan.FromSeconds(10),
        };
        var output = temp.Combine("fallback.pdf");
        var result = await PptPrinter.ExportToPdfAsync(
            backend,
            input,
            output,
            new PptLayoutOptions { Layout = PptOptions.LayoutNotes },
            preferredEngine: "wps");
        Assert.True(result.Ok, result.Error);
        Assert.Equal("powerpoint", result.Engine);
        Assert.Equal("notes", result.Layout);
        Assert.True(result.OptionsHonored);
        Assert.Contains("PowerPoint.Application", world.ExportArgsByProgId.Keys);
        Assert.DoesNotContain("KWPP.Application", world.ExportArgsByProgId.Keys);
        Assert.Equal(5, Assert.IsType<int>(world.ExportArgsByProgId["PowerPoint.Application"][5]));
        Assert.Equal(2, world.OpenCalls.Count);
        Assert.True(PdfProductValidator.LooksLikePdf(output));
    }

    [Fact]
    public void Automation_security_failure_is_fail_closed_for_cloud_but_tolerated_locally()
    {
        using var temp = new TempDirectory();
        var input = InputFile(temp);

        var cloudWorld = new FakePptComWorld { RejectAutomationSecurity = true };
        var cloud = Run(
            Runner(cloudWorld),
            PptOptions.EnginePowerPoint,
            input,
            temp.Combine("cloud.pdf"),
            new PptLayoutOptions(),
            fromCloud: true);
        Assert.False(cloud.Ok);
        Assert.Equal(PptErrorCodes.ComHardeningFailed, cloud.Code);
        Assert.Contains("AutomationSecurity", cloud.Error);
        Assert.Contains("fail-closed", cloud.Error);
        Assert.Empty(cloudWorld.OpenCalls);
        Assert.Empty(cloudWorld.ExportArgsByProgId);
        Assert.NotNull(cloud.Hardened);
        Assert.False(cloud.Hardened!["AutomationSecurity=3"]);

        var localWorld = new FakePptComWorld { RejectAutomationSecurity = true };
        var localOutput = temp.Combine("local.pdf");
        var local = Run(
            Runner(localWorld),
            PptOptions.EnginePowerPoint,
            input,
            localOutput,
            new PptLayoutOptions());
        Assert.True(local.Ok, local.Error);
        Assert.False(local.Hardened!["AutomationSecurity=3"]);
        Assert.True(local.OptionsHonored);
        Assert.NotEmpty(localWorld.ExportArgsByProgId);
        Assert.True(PdfProductValidator.LooksLikePdf(localOutput));
    }

    [Fact]
    public void Visible_failure_is_tolerated_for_local_conversion()
    {
        using var temp = new TempDirectory();
        var input = InputFile(temp);
        var world = new FakePptComWorld { RejectVisible = true };
        var result = Run(
            Runner(world),
            PptOptions.EnginePowerPoint,
            input,
            temp.Combine("out.pdf"),
            new PptLayoutOptions());
        Assert.True(result.Ok, result.Error);
        Assert.False(result.Hardened!["Visible=False"]);
        Assert.Single(world.OpenCalls);
        Assert.NotEmpty(world.ExportArgsByProgId);
    }

    [Fact]
    public void PowerPoint_frame_draws_vector_border_after_export_and_reports_failure_when_unmatched()
    {
        using var temp = new TempDirectory();
        var input = InputFile(temp);
        var output = temp.Combine("framed.pdf");
        var world = new FakePptComWorld
        {
            PdfWriter = path => PptTestPdf.Write(path, 540, 720, "SLIDE"),
        };
        var result = Run(
            Runner(world),
            PptOptions.EnginePowerPoint,
            input,
            output,
            new PptLayoutOptions { Layout = PptOptions.LayoutSlides, FrameSlides = true });

        Assert.True(result.Ok, result.Error);
        Assert.True(result.OptionsApplied!["frame_slides"]);
        Assert.True(result.OptionsHonored);
        Assert.Null(result.Warning);
        using (var document = new PdfiumGrayDocument(output))
        {
            Assert.Equal(1, document.PageCount);
            Assert.Equal("SLIDE", document.ExtractPageText(0));
        }

        // 已画过框：再次 Apply 应识别已有描边（idempotent → false）。
        Assert.False(PdfFrameOverlay.Apply(output, 4.0 / 3.0, "slides"));

        // 讲义页面里找不到匹配 4:3 的白色块 → 加框失败，选项记 false + 中文 Warning，但 PDF 成功。
        var unmatchedWorld = new FakePptComWorld
        {
            PdfWriter = path => PptTestPdf.Write(path, 540, 720, "HANDOUT"),
        };
        var unmatched = Run(
            Runner(unmatchedWorld),
            PptOptions.EnginePowerPoint,
            input,
            temp.Combine("unmatched.pdf"),
            new PptLayoutOptions { Layout = PptOptions.LayoutHandouts, SlidesPerPage = 4, FrameSlides = true });
        Assert.True(unmatched.Ok, unmatched.Error);
        Assert.False(unmatched.OptionsApplied!["frame_slides"]);
        Assert.False(unmatched.OptionsHonored);
        Assert.Contains("加框", unmatched.Warning);
    }

    [Fact]
    public void Open_and_export_errors_return_com_failed_and_always_close_quit()
    {
        using var temp = new TempDirectory();
        var input = InputFile(temp);

        var openWorld = new FakePptComWorld { ThrowOnOpen = true };
        var openOutput = temp.Combine("open.pdf");
        var openFail = Run(Runner(openWorld), PptOptions.EnginePowerPoint, input, openOutput, new PptLayoutOptions());
        Assert.False(openFail.Ok);
        Assert.Equal(PptErrorCodes.ComFailed, openFail.Code);
        Assert.Contains("Open failed", openFail.Error);
        Assert.False(File.Exists(openOutput));
        Assert.Empty(openWorld.CloseCalls);
        Assert.Single(openWorld.QuitCalls);

        var exportWorld = new FakePptComWorld { ThrowOnExport = true };
        var exportOutput = temp.Combine("export.pdf");
        var exportFail = Run(Runner(exportWorld), PptOptions.EnginePowerPoint, input, exportOutput, new PptLayoutOptions());
        Assert.False(exportFail.Ok);
        Assert.Equal(PptErrorCodes.ComFailed, exportFail.Code);
        Assert.Contains("ExportAsFixedFormat 失败", exportFail.Error);
        Assert.False(File.Exists(exportOutput));
        Assert.Single(exportWorld.CloseCalls);
        Assert.Single(exportWorld.QuitCalls);
    }

    [Fact]
    public void Timeout_and_cancellation_return_stable_codes_without_hanging()
    {
        using var temp = new TempDirectory();
        var input = InputFile(temp);

        var timeoutWorld = new FakePptComWorld { OpenGate = new ManualResetEventSlim(false) };
        var timeoutOutput = temp.Combine("timeout.pdf");
        var timedOut = Run(
            new OutOfProcessPresentationComRunner(timeoutWorld.CreateApp),
            PptOptions.EnginePowerPoint,
            input,
            timeoutOutput,
            new PptLayoutOptions(),
            timeout: TimeSpan.FromMilliseconds(150));
        Assert.False(timedOut.Ok);
        Assert.True(timedOut.TimedOut);
        Assert.Equal(PptErrorCodes.Timeout, timedOut.Code);
        Assert.Contains("超时", timedOut.Error);
        timeoutWorld.OpenGate!.Set();
        timeoutWorld.OpenGate.Dispose();

        var cancelWorld = new FakePptComWorld { OpenGate = new ManualResetEventSlim(false) };
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));
        var cancelled = Run(
            new OutOfProcessPresentationComRunner(cancelWorld.CreateApp),
            PptOptions.EnginePowerPoint,
            input,
            temp.Combine("cancel.pdf"),
            new PptLayoutOptions(),
            cancellationToken: cts.Token);
        Assert.False(cancelled.Ok);
        Assert.True(cancelled.Cancelled);
        Assert.Equal(PptErrorCodes.Cancelled, cancelled.Code);
        Assert.Contains("取消", cancelled.Error);
        cancelWorld.OpenGate!.Set();
        cancelWorld.OpenGate.Dispose();
    }

    [Fact]
    public async Task Cloud_allow_cloud_com_with_real_runner_hardening_failure_falls_back_to_libreoffice()
    {
        using var temp = new TempDirectory();
        var input = InputFile(temp);
        var world = new FakePptComWorld { RejectAutomationSecurity = true };
        var lo = new FakeSofficeRunner { PdfText = "LO-CLOUD" };
        var backend = new PptPrinterBackend
        {
            Probe = () => new PptEngineAvailability(true, true, true),
            ComRunner = Runner(world),
            ExternalRunner = lo,
            LibreOfficeLocator = _ => "soffice.exe",
            ComTimeout = TimeSpan.FromSeconds(10),
        };
        var result = await PptPrinter.ExportToPdfAsync(
            backend,
            input,
            temp.Combine("cloud-hardening.pdf"),
            new PptLayoutOptions { Layout = PptOptions.LayoutHandouts, SlidesPerPage = 4 },
            fromCloud: true,
            allowCloudCom: true);
        Assert.True(result.Ok, result.Error);
        Assert.Equal("libreoffice", result.Engine);
        Assert.Contains("LibreOffice", result.Warning);
        Assert.False(result.OptionsHonored);
        Assert.Empty(world.ExportArgsByProgId);
        Assert.Single(lo.Specs);
    }

    [Fact]
    public async Task WPS_notes_without_powerpoint_falls_back_to_libreoffice_with_warning()
    {
        using var temp = new TempDirectory();
        var input = InputFile(temp);
        var world = new FakePptComWorld();
        var lo = new FakeSofficeRunner { PdfText = "LO-NOTES" };
        var backend = new PptPrinterBackend
        {
            Probe = () => new PptEngineAvailability(false, true, true),
            ComRunner = Runner(world),
            ExternalRunner = lo,
            LibreOfficeLocator = _ => "soffice.exe",
            ComTimeout = TimeSpan.FromSeconds(10),
        };
        var result = await PptPrinter.ExportToPdfAsync(
            backend,
            input,
            temp.Combine("notes-fallback.pdf"),
            new PptLayoutOptions { Layout = PptOptions.LayoutNotes },
            preferredEngine: "wps");
        Assert.True(result.Ok, result.Error);
        Assert.Equal("libreoffice", result.Engine);
        Assert.Equal("slides", result.Layout);
        Assert.False(result.OptionsHonored);
        Assert.Contains("备注页", result.Warning);
        Assert.Contains("LibreOffice", result.Warning);
        Assert.Empty(world.ExportArgsByProgId);
        Assert.Single(lo.Specs);
    }
}
