using System.Text;
using Hn.Documents.External;

namespace Hn.Documents.Tests;

public class HeadlessBrowserConverterTests
{
    private sealed class BrowserRunner : IExternalProcessRunner
    {
        public List<ExternalProcessSpec> Specs { get; } = new();
        public string? WrittenHtml { get; private set; }
        public string? ProfileDirectory { get; private set; }
        public string Mode { get; set; } = "ok";

        public Task<ExternalProcessResult> RunAsync(ExternalProcessSpec spec, CancellationToken cancellationToken = default)
        {
            Specs.Add(spec);
            if (Mode == "start-fail")
            {
                return Task.FromResult(new ExternalProcessResult(false, -1, string.Empty, string.Empty, false, false, false, "浏览器不存在"));
            }

            WrittenHtml = File.ReadAllText(new Uri(spec.Arguments[^1]).LocalPath);
            ProfileDirectory = spec.Arguments.Single(a => a.StartsWith("--user-data-dir=", StringComparison.Ordinal))["--user-data-dir=".Length..];
            var pdfPath = spec.Arguments.Single(a => a.StartsWith("--print-to-pdf=", StringComparison.Ordinal))["--print-to-pdf=".Length..];
            if (Mode == "timeout")
            {
                return Task.FromResult(new ExternalProcessResult(true, -1, string.Empty, string.Empty, true, false, true));
            }

            if (Mode == "cancel")
            {
                return Task.FromResult(new ExternalProcessResult(true, -1, string.Empty, string.Empty, false, true, true));
            }

            if (Mode == "bad-pdf")
            {
                File.WriteAllText(pdfPath, "not a pdf");
                return Task.FromResult(new ExternalProcessResult(true, 0, string.Empty, string.Empty, false, false, false));
            }

            File.WriteAllText(pdfPath, "%PDF-browser-test");
            return Task.FromResult(new ExternalProcessResult(true, 0, string.Empty, string.Empty, false, false, false));
        }
    }

    [Fact]
    public async Task Math_true_injects_embedded_katex_only_trusted_scripts_and_cleans_workdir()
    {
        using var temp = new TempDirectory();
        var output = temp.Combine("math.pdf");
        var runner = new BrowserRunner();
        var result = await HeadlessBrowserConverter.ConvertHtmlAsync(
            "<html><head></head><body><p>公式 $x+1$</p><img src=\"https://remote.invalid/x.png\"></body></html>",
            output,
            math: true,
            baseDirectory: temp.Path,
            runner: runner,
            executablePath: "C:\\fake\\msedge.exe");
        Assert.True(result.Ok, result.Error);
        Assert.Equal("%PDF-browser-test", File.ReadAllText(output));
        Assert.Equal(1, result.RemovedRemoteRefs);
        var spec = Assert.Single(runner.Specs);
        Assert.Equal("C:\\fake\\msedge.exe", spec.FileName);
        Assert.Contains("--headless=new", spec.Arguments);
        Assert.Contains("--virtual-time-budget=15000", spec.Arguments);
        Assert.DoesNotContain("--blink-settings=scriptEnabled=false", spec.Arguments);
        Assert.NotNull(runner.WrittenHtml);
        Assert.Contains("renderMathInElement", runner.WrittenHtml);
        Assert.Contains(".katex-display", runner.WrittenHtml);
        Assert.Contains("$x+1$", runner.WrittenHtml);
        Assert.True(runner.WrittenHtml.Length > 600_000, "应内联完整 KaTeX CSS/JS 资源");
        Assert.Contains("<script>", runner.WrittenHtml);
        Assert.DoesNotContain("remote.invalid", runner.WrittenHtml);
        Assert.NotNull(runner.ProfileDirectory);
        Assert.False(Directory.Exists(Path.GetDirectoryName(runner.ProfileDirectory)));
    }

    [Fact]
    public async Task Non_math_browser_disables_script_engine_and_does_not_inject_katex()
    {
        using var temp = new TempDirectory();
        var output = temp.Combine("plain.pdf");
        var runner = new BrowserRunner();
        var result = await HeadlessBrowserConverter.ConvertHtmlAsync(
            "<html><head></head><body><h1>普通</h1></body></html>",
            output,
            math: false,
            baseDirectory: temp.Path,
            runner: runner,
            executablePath: "chrome.exe");
        Assert.True(result.Ok, result.Error);
        var spec = Assert.Single(runner.Specs);
        Assert.DoesNotContain("--blink-settings=scriptEnabled=false", spec.Arguments);
        Assert.Contains("Content-Security-Policy", runner.WrittenHtml);
        Assert.Contains("script-src 'none'", runner.WrittenHtml);
        Assert.DoesNotContain("renderMathInElement", runner.WrittenHtml);
        Assert.DoesNotContain("katex-display", runner.WrittenHtml);
        Assert.Equal("browser", result.Engine);
        Assert.Equal("%PDF-browser-test", File.ReadAllText(output));
    }

    [Fact]
    public async Task Unsafe_html_fails_before_runner_and_failures_keep_existing_output()
    {
        using var temp = new TempDirectory();
        var output = temp.Combine("out.pdf");
        File.WriteAllText(output, "OLD-OUTPUT");
        var runner = new BrowserRunner();
        var unsafeResult = await HeadlessBrowserConverter.ConvertHtmlAsync(
            "<html><body><script>alert(1)</script></body></html>",
            output,
            math: true,
            baseDirectory: temp.Path,
            runner: runner,
            executablePath: "edge.exe");
        Assert.False(unsafeResult.Ok);
        Assert.Equal("UNSAFE_CONTENT", unsafeResult.Code);
        Assert.Empty(runner.Specs);

        foreach (var mode in new[] { "timeout", "cancel", "bad-pdf", "start-fail" })
        {
            runner.Mode = mode;
            var failed = await HeadlessBrowserConverter.ConvertHtmlAsync(
                "<html><body><h1>x</h1></body></html>",
                output,
                math: false,
                baseDirectory: temp.Path,
                runner: runner,
                executablePath: "edge.exe");
            Assert.False(failed.Ok, mode);
            Assert.Equal(mode == "timeout" ? "TIMEOUT" : mode == "cancel" ? "CANCELLED" : mode == "start-fail" ? "BROWSER_NOT_FOUND" : "CONVERT_FAILED", failed.Code);
            Assert.Equal("OLD-OUTPUT", File.ReadAllText(output));
            if (runner.ProfileDirectory is not null)
            {
                Assert.False(Directory.Exists(Path.GetDirectoryName(runner.ProfileDirectory)));
            }
        }
    }
}
