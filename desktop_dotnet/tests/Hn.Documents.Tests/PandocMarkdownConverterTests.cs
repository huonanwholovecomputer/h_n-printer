using System.Text;
using Hn.Documents.External;

namespace Hn.Documents.Tests;

public class PandocMarkdownConverterTests
{
    private sealed class PandocRunner : IExternalProcessRunner
    {
        public List<ExternalProcessSpec> Specs { get; } = new();
        public string? WkHtml { get; private set; }
        public bool InputExisted { get; private set; }
        public string? InputText { get; private set; }
        public string PandocHtml { get; set; } = "<html><head><title>x</title></head><body><h1>Pandoc 标题</h1><img src=\"pic.png\"><img src=\"https://remote.invalid/x.png\"></body></html>";
        public string Mode { get; set; } = "ok";

        public Task<ExternalProcessResult> RunAsync(ExternalProcessSpec spec, CancellationToken cancellationToken = default)
        {
            Specs.Add(spec);
            if (spec.FileName.EndsWith("pandoc.exe", StringComparison.OrdinalIgnoreCase))
            {
                if (Mode == "missing")
                {
                    return Task.FromResult(new ExternalProcessResult(false, -1, string.Empty, string.Empty, false, false, false, "pandoc missing"));
                }

                if (Mode == "timeout")
                {
                    return Task.FromResult(new ExternalProcessResult(true, -1, string.Empty, string.Empty, true, false, true));
                }

                if (Mode == "failed")
                {
                    return Task.FromResult(new ExternalProcessResult(true, 2, string.Empty, "pandoc error detail", false, false, false));
                }

                var input = spec.Arguments[0];
                InputExisted = File.Exists(input);
                InputText = File.ReadAllText(input);
                var output = spec.Arguments[spec.Arguments.ToList().IndexOf("-o") + 1];
                File.WriteAllText(output, PandocHtml, new UTF8Encoding(false));
                return Task.FromResult(new ExternalProcessResult(true, 0, string.Empty, string.Empty, false, false, false));
            }

            if (spec.FileName.EndsWith("wk.exe", StringComparison.OrdinalIgnoreCase))
            {
                WkHtml = File.ReadAllText(spec.Arguments[^2]);
                File.WriteAllText(spec.Arguments[^1], "%PDF-pandoc-route");
                return Task.FromResult(new ExternalProcessResult(true, 0, string.Empty, string.Empty, false, false, false));
            }

            return Task.FromResult(new ExternalProcessResult(false, -1, string.Empty, string.Empty, false, false, false, "unexpected"));
        }
    }

    [Fact]
    public async Task Pandoc_engine_embeds_html_then_applies_safety_css_and_wkhtmltopdf_pipeline()
    {
        using var temp = new TempDirectory();
        var pic = new byte[] { 9, 8, 7, 6 };
        File.WriteAllBytes(temp.Combine("pic.png"), pic);
        var output = temp.Combine("out.pdf");
        var runner = new PandocRunner();
        var result = await PandocMarkdownConverter.ConvertAsync(
            "# 原文\n\n正文",
            output,
            temp.Path,
            runner,
            "pandoc.exe",
            "wk.exe",
            "文档标题");
        Assert.True(result.Ok, result.Error);
        Assert.Equal("pandoc", result.Engine);
        Assert.Equal("%PDF-pandoc-route", File.ReadAllText(output));
        Assert.Equal(2, runner.Specs.Count);
        var pandoc = runner.Specs[0];
        Assert.Equal("pandoc.exe", pandoc.FileName);
        Assert.True(runner.InputExisted);
        Assert.Contains("# 原文", runner.InputText);
        Assert.Contains("html5", pandoc.Arguments);
        Assert.Contains("--standalone", pandoc.Arguments);
        // H-1/Y11：pandoc 不得自行内嵌资源/抓取远程资源，所有资源统一交给后面的 HtmlSafety 处理。
        Assert.DoesNotContain("--embed-resources", pandoc.Arguments);
        Assert.DoesNotContain(pandoc.Arguments, argument => argument.StartsWith("--resource-path", StringComparison.Ordinal));
        Assert.Contains("title=文档标题", pandoc.Arguments);
        Assert.False(File.Exists(pandoc.Arguments[0])); // 临时 input.md 目录已清理
        Assert.False(Directory.Exists(Path.GetDirectoryName(pandoc.Arguments[0])!));

        var wk = runner.Specs[1];
        Assert.Equal("wk.exe", wk.FileName);
        Assert.Contains("--disable-javascript", wk.Arguments);
        Assert.Contains("<h1>Pandoc 标题</h1>", runner.WkHtml);
        Assert.Contains("@page { size: A4; margin: 12mm; }", runner.WkHtml);
        Assert.Contains("data:image/png;base64," + Convert.ToBase64String(pic), runner.WkHtml);
        Assert.DoesNotContain("remote.invalid", runner.WkHtml);
        Assert.Equal(1, result.RemovedRemoteRefs);
    }

    [Fact]
    public async Task Pandoc_timeout_and_failure_map_to_readable_codes_without_output()
    {
        using var temp = new TempDirectory();
        var output = temp.Combine("out.pdf");
        var runner = new PandocRunner { Mode = "timeout" };
        var timeout = await PandocMarkdownConverter.ConvertAsync("x", output, temp.Path, runner, "pandoc.exe", "wk.exe");
        Assert.False(timeout.Ok);
        Assert.Equal("TIMEOUT", timeout.Code);
        Assert.False(File.Exists(output));

        runner.Mode = "failed";
        var failed = await PandocMarkdownConverter.ConvertAsync("x", output, temp.Path, runner, "pandoc.exe", "wk.exe");
        Assert.False(failed.Ok);
        Assert.Equal("CONVERT_FAILED", failed.Code);
        Assert.Contains("pandoc error detail", failed.Error);
        Assert.False(File.Exists(output));
    }

    [Fact]
    public async Task Markdown_pandoc_missing_falls_back_to_auto_and_unsafe_pandoc_html_is_rejected()
    {
        using var temp = new TempDirectory();
        var output = temp.Combine("fallback.pdf");
        var runner = new PandocRunner { Mode = "missing" };
        var fallback = await MarkdownToPdfConverter.ConvertAsync(
            "普通 Markdown",
            output,
            temp.Path,
            runner,
            "wk.exe",
            markdownEngine: "pandoc",
            browserPath: "edge.exe",
            pandocPath: "missing-pandoc.exe");
        Assert.True(fallback.Ok, fallback.Error);
        Assert.Equal(2, runner.Specs.Count);
        Assert.Equal("missing-pandoc.exe", runner.Specs[0].FileName);
        Assert.Equal("wk.exe", runner.Specs[1].FileName);
        Assert.Equal("%PDF-pandoc-route", File.ReadAllText(output));

        var unsafeOutput = temp.Combine("unsafe.pdf");
        var unsafeRunner = new PandocRunner
        {
            PandocHtml = "<html><head></head><body><script>alert(1)</script></body></html>",
        };
        var rejected = await PandocMarkdownConverter.ConvertAsync(
            "正文",
            unsafeOutput,
            temp.Path,
            unsafeRunner,
            "pandoc.exe",
            "wk.exe");
        Assert.False(rejected.Ok);
        Assert.Equal("UNSAFE_CONTENT", rejected.Code);
        Assert.Equal("pandoc.exe", Assert.Single(unsafeRunner.Specs).FileName);
        Assert.False(File.Exists(unsafeOutput));
    }
}
