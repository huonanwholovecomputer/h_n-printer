using Hn.Documents.External;

namespace Hn.Documents.Tests;

public class ComOfficeEngineTests
{
    [Theory]
    [InlineData("KET.Application", "wps")]
    [InlineData("KWps.Application", "wps")]
    [InlineData("Excel.Application", "excel")]
    [InlineData("Word.Application", "word")]
    [InlineData("KET.Application.1", "wps")]
    [InlineData("Unknown.ProgId", "wps")]
    public void Process_family_mapping_separates_wps_ket_from_excel_and_word(string progId, string expected)
    {
        Assert.Equal(expected, OutOfProcessComOfficeRunner.ResolveProcessFamily(progId));
    }

    private sealed class FakeComRunner : IComOfficeRunner
    {
        public List<string> Calls { get; } = new();
        public Func<string, string, ComOfficeRunResult> Handler { get; set; } = (_, output) =>
        {
            File.WriteAllText(output, "%PDF-com-fake");
            return new ComOfficeRunResult(true, null);
        };

        public ComOfficeRunResult Run(string progId, string inputPath, string outputPdfPath, TimeSpan timeout, CancellationToken cancellationToken)
        {
            Calls.Add(progId + ":" + Path.GetExtension(inputPath));
            return Handler(inputPath, outputPdfPath);
        }
    }

    private static string TempFile(string name, string content = "x")
    {
        var dir = Path.Combine(Path.GetTempPath(), "hn-com-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, name);
        File.WriteAllText(path, content);
        return path;
    }

    [Fact]
    public async Task Com_engine_writes_pdf_reports_engine_name_and_validates_product()
    {
        var input = TempFile("doc.docx");
        var output = Path.Combine(Path.GetDirectoryName(input)!, "out.pdf");
        var runner = new FakeComRunner();
        var engine = new ComOfficeEngine("word", "Word.Application", runner);
        var result = await engine.ConvertAsync(input, output);
        Assert.True(result.Ok, result.Error);
        Assert.Equal("word", result.Engine);
        Assert.Equal("%PDF-com-fake", File.ReadAllText(output));
        Assert.Equal(new[] { "Word.Application:.docx" }, runner.Calls);
        Directory.Delete(Path.GetDirectoryName(input)!, true);
    }

    [Fact]
    public async Task Invalid_com_product_is_deleted_and_timeout_cancel_busy_map_to_codes()
    {
        var input = TempFile("doc.docx");
        var dir = Path.GetDirectoryName(input)!;
        var output = Path.Combine(dir, "bad.pdf");
        var runner = new FakeComRunner
        {
            Handler = (_, p) => { File.WriteAllText(p, "not pdf"); return new ComOfficeRunResult(true, null); },
        };
        var engine = new ComOfficeEngine("word", "Word.Application", runner);
        var bad = await engine.ConvertAsync(input, output);
        Assert.False(bad.Ok);
        Assert.Equal("CONVERT_FAILED", bad.Code);
        Assert.Contains("产物无效", bad.Error);
        Assert.False(File.Exists(output));

        runner.Handler = (_, p) => { File.WriteAllText(p, "partial"); return new ComOfficeRunResult(false, "timeout", TimedOut: true, KilledProcesses: 2); };
        var timeout = await engine.ConvertAsync(input, output);
        Assert.Equal("TIMEOUT", timeout.Code);
        Assert.Contains("清理进程 2", timeout.Error);
        Assert.False(File.Exists(output));

        runner.Handler = (_, p) => { File.WriteAllText(p, "partial"); return new ComOfficeRunResult(false, "cancel", Cancelled: true, KilledProcesses: 1); };
        var cancel = await engine.ConvertAsync(input, output);
        Assert.Equal("CANCELLED", cancel.Code);
        Assert.False(File.Exists(output));

        runner.Handler = (_, _) => new ComOfficeRunResult(false, "已有 WINWORD 进程，跳过", "COM_BUSY");
        var busy = await engine.ConvertAsync(input, output);
        Assert.False(busy.Ok);
        Assert.Equal("COM_BUSY", busy.Code);
        Assert.Contains("WINWORD", busy.Error);
        Directory.Delete(dir, true);
    }

    private sealed class ScriptedOfficeEngine : IOfficeConversionEngine
    {
        private readonly Func<string, string, ExternalConversionResult> _convert;
        public ScriptedOfficeEngine(string name, bool isCom, Func<string, string, ExternalConversionResult> convert, bool spreadsheet = false)
        {
            Name = name;
            IsComEngine = isCom;
            IsSpreadsheetComEngine = spreadsheet;
            _convert = convert;
        }

        public string Name { get; }
        public bool IsComEngine { get; }
        public bool IsSpreadsheetComEngine { get; }
        public int Calls { get; private set; }

        public Task<ExternalConversionResult> ConvertAsync(string inputPath, string outputPdfPath, CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult(_convert(inputPath, outputPdfPath));
        }
    }

    [Fact]
    public async Task Orchestrator_prefers_word_wps_then_libreoffice_and_skips_com_for_cloud_without_consent()
    {
        var input = TempFile("doc.docx");
        var dir = Path.GetDirectoryName(input)!;
        var output = Path.Combine(dir, "out.pdf");
        var order = new List<string>();
        var word = new ScriptedOfficeEngine("word", true, (_, _) => { order.Add("word"); return new ExternalConversionResult(false, "word fail", "x", "CONVERT_FAILED"); });
        var wps = new ScriptedOfficeEngine("wps", true, (_, _) => { order.Add("wps"); return new ExternalConversionResult(false, "wps fail", "x", "CONVERT_FAILED"); });
        var lo = new ScriptedOfficeEngine("libreoffice", false, (_, pdf) => { order.Add("libreoffice"); File.WriteAllText(pdf, "%PDF-lo"); return new ExternalConversionResult(true, null, pdf); });
        var orchestrator = new OfficeConversionOrchestrator(new IOfficeConversionEngine[] { word, wps, lo });
        var result = await orchestrator.ConvertAsync(input, output);
        Assert.True(result.Ok, result.Error);
        Assert.Equal("libreoffice", result.Engine);
        Assert.Equal(new[] { "word", "wps", "libreoffice" }, order);

        var cloudOrder = new List<string>();
        var cloudWord = new ScriptedOfficeEngine("cloud-word", true, (_, _) => { cloudOrder.Add("word"); return new ExternalConversionResult(false, "no", "x", "CONVERT_FAILED"); });
        var cloudLo = new ScriptedOfficeEngine("cloud-lo", false, (_, pdf) => { cloudOrder.Add("lo"); File.WriteAllText(pdf, "%PDF-cloud"); return new ExternalConversionResult(true, null, pdf); });
        var cloudOrchestrator = new OfficeConversionOrchestrator(
            new IOfficeConversionEngine[] { cloudWord, cloudLo },
            new OfficeConversionOptions(FromCloud: true, AllowCloudCom: false));
        var cloudResult = await cloudOrchestrator.ConvertAsync(input, Path.Combine(dir, "cloud.pdf"));
        Assert.True(cloudResult.Ok, cloudResult.Error);
        Assert.Equal(new[] { "lo" }, cloudOrder); // 云端未放行：COM 引擎一次都不调用
        Assert.Equal(0, cloudWord.Calls);

        var allowedOrder = new List<string>();
        var allowedWord = new ScriptedOfficeEngine("allowed-word", true, (_, pdf) => { allowedOrder.Add("word"); File.WriteAllText(pdf, "%PDF-word"); return new ExternalConversionResult(true, null, pdf); });
        var allowedLo = new ScriptedOfficeEngine("allowed-lo", false, (_, pdf) => { allowedOrder.Add("lo"); File.WriteAllText(pdf, "%PDF-lo"); return new ExternalConversionResult(true, null, pdf); });
        var allowedOrchestrator = new OfficeConversionOrchestrator(
            new IOfficeConversionEngine[] { allowedWord, allowedLo },
            new OfficeConversionOptions(FromCloud: true, AllowCloudCom: true));
        var allowedResult = await allowedOrchestrator.ConvertAsync(input, Path.Combine(dir, "allowed.pdf"));
        Assert.True(allowedResult.Ok, allowedResult.Error);
        Assert.Equal("allowed-word", allowedResult.Engine);
        Assert.Equal(new[] { "word" }, allowedOrder);
        Directory.Delete(dir, true);
    }

    [Fact]
    public async Task Orchestrator_routes_spreadsheet_extensions_only_to_spreadsheet_com_engine()
    {
        var input = TempFile("book.xlsx");
        var dir = Path.GetDirectoryName(input)!;
        var word = new ScriptedOfficeEngine("word", true, (_, _) => throw new InvalidOperationException("Word 不应接收 xlsx"));
        var excel = new ScriptedOfficeEngine("excel", true, (_, pdf) => { File.WriteAllText(pdf, "%PDF-excel"); return new ExternalConversionResult(true, null, pdf); }, spreadsheet: true);
        var lo = new ScriptedOfficeEngine("libreoffice", false, (_, pdf) => { File.WriteAllText(pdf, "%PDF-lo"); return new ExternalConversionResult(true, null, pdf); });
        var orchestrator = new OfficeConversionOrchestrator(new IOfficeConversionEngine[] { word, excel, lo });
        var result = await orchestrator.ConvertAsync(input, Path.Combine(dir, "book.pdf"));
        Assert.True(result.Ok, result.Error);
        Assert.Equal("excel", result.Engine);
        Assert.Equal(0, word.Calls);
        Assert.Equal(1, excel.Calls);
        Assert.Equal(0, lo.Calls);

        var wordInput = TempFile("doc.docx");
        var wordDir = Path.GetDirectoryName(wordInput)!;
        var excelDocx = new ScriptedOfficeEngine("excel", true, (_, _) => throw new InvalidOperationException("Excel 不应接收 docx"), spreadsheet: true);
        var wordDocx = new ScriptedOfficeEngine("word", true, (_, pdf) => { File.WriteAllText(pdf, "%PDF-word"); return new ExternalConversionResult(true, null, pdf); });
        var orchestrator2 = new OfficeConversionOrchestrator(new IOfficeConversionEngine[] { wordDocx, excelDocx, lo });
        var docxResult = await orchestrator2.ConvertAsync(wordInput, Path.Combine(wordDir, "doc.pdf"));
        Assert.True(docxResult.Ok, docxResult.Error);
        Assert.Equal("word", docxResult.Engine);
        Assert.Equal(0, excelDocx.Calls);
        Directory.Delete(dir, true);
        Directory.Delete(wordDir, true);
    }
}
