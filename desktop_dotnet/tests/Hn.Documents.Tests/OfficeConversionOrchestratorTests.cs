using Hn.Documents.External;

namespace Hn.Documents.Tests;

public class OfficeConversionOrchestratorTests
{
    private sealed class FakeEngine : IOfficeConversionEngine
    {
        private readonly Func<string, string, CancellationToken, Task<ExternalConversionResult>> _handler;

        public FakeEngine(string name, Func<string, string, CancellationToken, Task<ExternalConversionResult>> handler)
        {
            Name = name;
            _handler = handler;
        }

        public string Name { get; }
        public int Calls { get; private set; }
        public List<string> AttemptPaths { get; } = new();

        public Task<ExternalConversionResult> ConvertAsync(string inputPath, string outputPdfPath, CancellationToken cancellationToken = default)
        {
            Calls++;
            AttemptPaths.Add(outputPdfPath);
            return _handler(inputPath, outputPdfPath, cancellationToken);
        }
    }

    [Fact]
    public async Task Invalid_product_from_first_engine_is_discarded_and_next_engine_wins()
    {
        using var temp = new TempDirectory();
        var input = temp.Combine("input.doc");
        File.WriteAllText(input, "dummy");
        var output = temp.Combine("out.pdf");
        File.WriteAllText(output, "old");
        var first = new FakeEngine("word", (_, attempt, _) =>
        {
            File.WriteAllText(attempt, "not a pdf");
            return Task.FromResult(new ExternalConversionResult(true, null, attempt));
        });
        var second = new FakeEngine("libreoffice", (_, attempt, _) =>
        {
            File.WriteAllText(attempt, "%PDF-second-engine");
            return Task.FromResult(new ExternalConversionResult(true, null, attempt));
        });
        var orchestrator = new OfficeConversionOrchestrator(new IOfficeConversionEngine[] { first, second });
        var result = await orchestrator.ConvertAsync(input, output);
        Assert.True(result.Ok, result.Error);
        Assert.Equal("libreoffice", result.Engine);
        Assert.Equal("%PDF-second-engine", File.ReadAllText(output));
        Assert.Equal(1, first.Calls);
        Assert.Equal(1, second.Calls);
        Assert.All(first.AttemptPaths.Concat(second.AttemptPaths), path => Assert.False(File.Exists(path)));
        Assert.Empty(Directory.GetFiles(temp.Path, "*.hn_stage_*"));
    }

    [Fact]
    public async Task Exceptions_errors_and_empty_products_fall_through_and_keep_existing_output()
    {
        using var temp = new TempDirectory();
        var input = temp.Combine("legacy.doc");
        File.WriteAllText(input, "dummy");
        var output = temp.Combine("existing.pdf");
        File.WriteAllText(output, "keep-me");
        var attempted = new List<string>();
        var throwing = new FakeEngine("word", (_, _, _) => throw new InvalidOperationException("COM 崩溃"));
        var failing = new FakeEngine("wps", (_, attempt, _) =>
        {
            attempted.Add(attempt);
            return Task.FromResult(new ExternalConversionResult(false, "转换失败 (rc=9)", attempt, "CONVERT_FAILED"));
        });
        var empty = new FakeEngine("libreoffice", (_, attempt, _) =>
        {
            attempted.Add(attempt);
            File.WriteAllBytes(attempt, Array.Empty<byte>());
            return Task.FromResult(new ExternalConversionResult(true, null, attempt));
        });
        var orchestrator = new OfficeConversionOrchestrator(new IOfficeConversionEngine[] { throwing, failing, empty });
        var result = await orchestrator.ConvertAsync(input, output);
        Assert.False(result.Ok);
        Assert.Equal("ALL_ENGINES_FAILED", result.Code);
        Assert.Equal("keep-me", File.ReadAllText(output));
        Assert.Contains("word", result.Error);
        Assert.Contains("COM 崩溃", result.Error);
        Assert.Contains("wps", result.Error);
        Assert.Contains("rc=9", result.Error);
        Assert.Contains("libreoffice", result.Error);
        Assert.Contains("产物无效", result.Error);
        Assert.Equal(1, throwing.Calls);
        Assert.Equal(1, failing.Calls);
        Assert.Equal(1, empty.Calls);
        Assert.All(attempted, path => Assert.False(File.Exists(path)));
    }

    [Fact]
    public async Task Cancellation_stops_fallback_and_preserves_existing_output()
    {
        using var temp = new TempDirectory();
        var input = temp.Combine("a.doc");
        File.WriteAllText(input, "x");
        var output = temp.Combine("out.pdf");
        File.WriteAllText(output, "old");
        var cancelled = new FakeEngine("word", (_, attempt, _) =>
        {
            File.WriteAllText(attempt, "%PDF-partial");
            return Task.FromResult(new ExternalConversionResult(false, "取消", attempt, "CANCELLED"));
        });
        var second = new FakeEngine("libreoffice", (_, attempt, _) =>
        {
            File.WriteAllText(attempt, "%PDF-should-not-run");
            return Task.FromResult(new ExternalConversionResult(true, null, attempt));
        });
        var result = await new OfficeConversionOrchestrator(new IOfficeConversionEngine[] { cancelled, second }).ConvertAsync(input, output);
        Assert.False(result.Ok);
        Assert.Equal("CANCELLED", result.Code);
        Assert.Equal(0, second.Calls);
        Assert.Equal("old", File.ReadAllText(output));
        Assert.All(cancelled.AttemptPaths, path => Assert.False(File.Exists(path)));

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var preCancelled = await new OfficeConversionOrchestrator(new IOfficeConversionEngine[] { second }).ConvertAsync(input, output, cts.Token);
        Assert.False(preCancelled.Ok);
        Assert.Equal("CANCELLED", preCancelled.Code);
        Assert.Equal("old", File.ReadAllText(output));
    }

    [Fact]
    public async Task Success_replaces_output_and_validation_errors_are_readable()
    {
        using var temp = new TempDirectory();
        var input = temp.Combine("doc.doc");
        File.WriteAllText(input, "x");
        var output = temp.Combine("new.pdf");
        var good = new FakeEngine("libreoffice", (_, attempt, _) =>
        {
            File.WriteAllText(attempt, "%PDF-good");
            return Task.FromResult(new ExternalConversionResult(true, null, attempt));
        });
        var orchestrator = new OfficeConversionOrchestrator(new IOfficeConversionEngine[] { good });
        var ok = await orchestrator.ConvertAsync(input, output);
        Assert.True(ok.Ok, ok.Error);
        Assert.Equal("libreoffice", ok.Engine);
        Assert.Equal("%PDF-good", File.ReadAllText(output));

        var missingInput = await orchestrator.ConvertAsync(temp.Combine("missing.doc"), output);
        Assert.Equal("DOCUMENT_NOT_FOUND", missingInput.Code);
        var same = await orchestrator.ConvertAsync(input, input);
        Assert.Equal("BAD_OUTPUT", same.Code);
        var emptyOutput = await orchestrator.ConvertAsync(input, "  ");
        Assert.Equal("BAD_OUTPUT", emptyOutput.Code);
        var none = new OfficeConversionOrchestrator(Array.Empty<IOfficeConversionEngine>());
        var noEngine = await none.ConvertAsync(input, output);
        Assert.Equal("NO_ENGINE_AVAILABLE", noEngine.Code);
        Assert.Single(OfficeConversionOrchestrator.CreateDefault().Engines);
        Assert.Equal("libreoffice", OfficeConversionOrchestrator.CreateDefault().Engines[0].Name);
        // 表格版式：即使未显式开启 HN_OFFICE_COM，也会为本次转换加入 Excel/WPS 表格 COM 引擎（排在 LibreOffice 之前），
        // 仅新增表格引擎，不连带启用 Word COM。
        var withLayout = OfficeConversionOrchestrator.CreateDefault(null, null,
            new OfficeConversionOptions { XlsxLayout = new Hn.Documents.Conversion.XlsxLayoutOptions() });
        Assert.Contains(withLayout.Engines, engine => engine.Name == "excel" && engine.IsSpreadsheetComEngine);
        if (!string.Equals(Environment.GetEnvironmentVariable("HN_OFFICE_COM"), "1", StringComparison.Ordinal))
        {
            Assert.Equal("excel", withLayout.Engines[0].Name);
            Assert.DoesNotContain(withLayout.Engines, engine => engine.Name == "word");
        }
    }

    [Fact]
    public async Task Wps_and_et_extensions_prioritize_wps_engines_and_preferred_engine_controls_chain()
    {
        using var temp = new TempDirectory();
        var wpsInput = temp.Combine("doc.wps");
        var etInput = temp.Combine("sheet.et");
        File.WriteAllText(wpsInput, "dummy");
        File.WriteAllText(etInput, "dummy");

        var callOrder = new List<string>();
        var word = new FakeEngine("word", (_, attempt, _) => { callOrder.Add("word"); File.WriteAllText(attempt, "%PDF-word"); return Task.FromResult(new ExternalConversionResult(true, null, attempt)); });
        var wps = new FakeEngine("wps", (_, attempt, _) => { callOrder.Add("wps"); File.WriteAllText(attempt, "%PDF-wps"); return Task.FromResult(new ExternalConversionResult(true, null, attempt)); });
        var wpsRes = await new OfficeConversionOrchestrator(new IOfficeConversionEngine[] { word, wps }, new OfficeConversionOptions { PromoteExtensionEngines = true }).ConvertAsync(wpsInput, temp.Combine("wps.pdf"));
        Assert.True(wpsRes.Ok, wpsRes.Error);
        Assert.Equal("wps", wpsRes.Engine);
        Assert.Equal(new[] { "wps" }, callOrder);

        callOrder.Clear();
        var excel = new FakeEngine("excel", (_, attempt, _) => { callOrder.Add("excel"); File.WriteAllText(attempt, "%PDF-excel"); return Task.FromResult(new ExternalConversionResult(true, null, attempt)); });
        var ket = new FakeEngine("wps-excel", (_, attempt, _) => { callOrder.Add("wps-excel"); File.WriteAllText(attempt, "%PDF-ket"); return Task.FromResult(new ExternalConversionResult(true, null, attempt)); });
        var etRes = await new OfficeConversionOrchestrator(new IOfficeConversionEngine[] { excel, ket }, new OfficeConversionOptions { PromoteExtensionEngines = true }).ConvertAsync(etInput, temp.Combine("et.pdf"));
        Assert.True(etRes.Ok, etRes.Error);
        Assert.Equal("wps-excel", etRes.Engine);
        Assert.Equal(new[] { "wps-excel" }, callOrder);

        var loOnly = OfficeConversionOrchestrator.CreateDefault(options: new OfficeConversionOptions { PreferredEngine = "libreoffice" });
        Assert.Single(loOnly.Engines);
        Assert.Equal("libreoffice", loOnly.Engines[0].Name);

        var wpsPreferred = OfficeConversionOrchestrator.CreateDefault(options: new OfficeConversionOptions { PreferredEngine = "wps" });
        Assert.Equal("wps", wpsPreferred.Engines[0].Name);
        Assert.Equal("word", wpsPreferred.Engines[1].Name);
        Assert.Equal("libreoffice", wpsPreferred.Engines[^1].Name);
    }
}
