using Hn.Documents.External;
using Hn.Documents.Html;

namespace Hn.Documents.Tests;

public class MarkdownRendererTests
{
    [Fact]
    public void Render_headings_paragraphs_inline_and_escapes_raw_html()
    {
        var md = "# 标题 <script>alert(1)</script>\n\n"
                 + "段落 **粗体** *斜体* `a<b>c` [链接](https://example.invalid/a?x=1&y=2 \"标题\") "
                 + "![图片](img.png) <https://example.invalid/auto> \\*不是斜体\\*";
        var html = MarkdownRenderer.Render(md);
        Assert.Contains("<h1>标题 &lt;script&gt;alert(1)&lt;/script&gt;</h1>", html);
        Assert.Contains("<strong>粗体</strong>", html);
        Assert.Contains("<em>斜体</em>", html);
        Assert.Contains("<code>a&lt;b&gt;c</code>", html);
        Assert.Contains("<a href=\"https://example.invalid/a?x=1&amp;y=2\" title=\"标题\">链接</a>", html);
        Assert.Contains("<img src=\"img.png\" alt=\"图片\" />", html);
        Assert.Contains("<a href=\"https://example.invalid/auto\">https://example.invalid/auto</a>", html);
        Assert.Contains("*不是斜体*", html);
        Assert.DoesNotContain("<script>", html);
        Assert.Contains("<title>测试</title>", MarkdownRenderer.Render("x", "测试"));
        Assert.Contains("@page { size: A4; margin: 12mm; }", html);
    }

    [Fact]
    public void Render_underscore_emphasis_and_escaped_pipes_in_tables()
    {
        var md = "| 名称 | 数值 | 备注 |\n"
                 + "|:---|:---:|---:|\n"
                 + "| **甲** | `12` | a\\|b |\n"
                 + "| 乙 | 34 |\n\n"
                 + "前 __粗__ 后 _斜_ snake_case_name";
        var html = MarkdownRenderer.Render(md);
        Assert.Contains("<table>", html);
        Assert.Contains("<th align=\"left\">名称</th>", html);
        Assert.Contains("<th align=\"center\">数值</th>", html);
        Assert.Contains("<th align=\"right\">备注</th>", html);
        Assert.Contains("<td align=\"left\"><strong>甲</strong></td>", html);
        Assert.Contains("<td align=\"center\"><code>12</code></td>", html);
        Assert.Contains("<td align=\"right\">a|b</td>", html);
        Assert.Contains("<td align=\"right\"></td>", html);
        Assert.Contains("<strong>粗</strong>", html);
        Assert.Contains("<em>斜</em>", html);
        Assert.Contains("snake_case_name", html);
    }

    [Fact]
    public void Render_fenced_code_quotes_lists_and_rules()
    {
        var md = "```csharp\nConsole.WriteLine(\"<tag>\");\nvar x = 1;\n```\n\n"
                 + "> 引用一\n> **引用二**\n\n"
                 + "- 甲\n- 乙\n  续行\n\n"
                 + "1. 一\n2. 二\n\n"
                 + "---\n\n"
                 + "~~~\nunclosed <b>\n";
        var html = MarkdownRenderer.Render(md);
        Assert.Contains("<pre><code class=\"language-csharp\">Console.WriteLine(&quot;&lt;tag&gt;&quot;);\nvar x = 1;</code></pre>", html);
        Assert.Contains("<blockquote>", html);
        Assert.Contains("<strong>引用二</strong>", html);
        Assert.Contains("<ul>", html);
        Assert.Contains("<li>甲</li>", html);
        Assert.Contains("<li>乙 续行</li>", html);
        Assert.Contains("<ol>", html);
        Assert.Contains("<li>二</li>", html);
        Assert.Contains("<hr />", html);
        Assert.Contains("<pre><code>unclosed &lt;b&gt;</code></pre>", html);
    }

    [Fact]
    public void Render_soft_and_hard_line_breaks()
    {
        var html = MarkdownRenderer.Render("第一行\n第二行  \n第三行");
        Assert.Contains("<p>第一行\n第二行<br />\n第三行</p>", html);
    }

    [Fact]
    public void Render_ordered_list_start_attribute_matches_first_marker_and_defaults_to_one()
    {
        Assert.Contains("<ol start=\"3\">\n<li>三</li>\n<li>四</li>\n</ol>", MarkdownRenderer.Render("3. 三\n7. 四"));
        Assert.Contains("<ol>\n<li>一</li>\n</ol>", MarkdownRenderer.Render("1. 一"));
        Assert.Contains("<ul>\n<li>点</li>\n</ul>", MarkdownRenderer.Render("- 点"));
    }

    [Fact]
    public void Render_indented_code_blocks_preserve_inner_blank_lines_and_escape_html()
    {
        var html = MarkdownRenderer.Render("    int a = 1; <tag>\n\n    a += 2;\n\n正文 *斜体*\n");
        Assert.Contains("<pre><code>int a = 1; &lt;tag&gt;\n\na += 2;</code></pre>", html);
        Assert.Contains("<p>正文 <em>斜体</em></p>", html);
        Assert.Contains("<pre><code>tab</code></pre>", MarkdownRenderer.Render("\ttab\n"));
    }

    [Fact]
    public void Render_setext_headings_for_equals_and_dash_underlines()
    {
        var html = MarkdownRenderer.Render("主标题\n===\n\n副标题\n---\n\n正文 **粗体**\n");
        Assert.Contains("<h1>主标题</h1>", html);
        Assert.Contains("<h2>副标题</h2>", html);
        Assert.Contains("<p>正文 <strong>粗体</strong></p>", html);
        Assert.DoesNotContain("<p>主标题", html);
        Assert.DoesNotContain("<hr />", html);
    }

    [Fact]
    public void Render_nested_lists_preserve_ordered_start_and_parent_continuation()
    {
        var md = "- 父项\n  父项续行\n  - 子项\n    子项续行\n  - 子二\n- 第二父\n  1. 有序子\n  2. 第二\n";
        var html = MarkdownRenderer.Render(md);
        Assert.Contains("<li>父项 父项续行\n<ul>", html);
        Assert.Contains("<li>子项 子项续行</li>", html);
        Assert.Contains("<li>子二</li>", html);
        Assert.Contains("<li>第二父\n<ol>", html);
        Assert.Contains("<li>有序子</li>", html);
        Assert.Contains("<li>第二</li>", html);
        Assert.Contains("<ol start=\"4\">", MarkdownRenderer.Render("- x\n  4. 四\n  5. 五\n"));
    }

    [Fact]
    public void Render_reference_links_definitions_and_fenced_code_are_not_consumed()
    {
        var md = "[链接][ref] 与 [折叠][] 和 [快捷] 以及 ![图][IMG]\n\n"
                 + "[ref]: https://example.test/a?x=1&y=2 \"标题\"\n"
                 + "[折叠]: /collapsed\n"
                 + "[快捷]: /quick '快'\n"
                 + "[img]: /pic.png\n";
        var html = MarkdownRenderer.Render(md);
        Assert.Contains("<a href=\"https://example.test/a?x=1&amp;y=2\" title=\"标题\">链接</a>", html);
        Assert.Contains("<a href=\"/collapsed\">折叠</a>", html);
        Assert.Contains("<a href=\"/quick\" title=\"快\">快捷</a>", html);
        Assert.Contains("<img src=\"/pic.png\" alt=\"图\" />", html);
        Assert.DoesNotContain("[ref]:", html);

        var fenced = MarkdownRenderer.Render("```\n[x]: /not-a-def\n```\n\n[x]\n");
        Assert.Contains("<pre><code>[x]: /not-a-def</code></pre>", fenced);
        Assert.Contains("<p>[x]</p>", fenced);
    }

    [Fact]
    public void Render_multi_backtick_code_spans_allow_inner_backticks_and_strip_padding_space()
    {
        var html = MarkdownRenderer.Render("Use ``a ` b`` and `` x `` and `y`.");
        Assert.Contains("<code>a ` b</code>", html);
        Assert.Contains("<code>x</code>", html);
        Assert.Contains("<code>y</code>", html);
        Assert.DoesNotContain("``", html);
    }

    [Fact]
    public void Render_preserves_html_entities_without_double_escaping_and_still_escapes_raw_tags()
    {
        var html = MarkdownRenderer.Render("&copy; &amp; &lt;b&gt; &#169; &#xA9; &bogus; <script>alert(1)</script> `&copy;`");
        Assert.Contains("&copy; &amp; &lt;b&gt; &#169; &#xA9; &bogus;", html);
        Assert.Contains("&lt;script&gt;alert(1)&lt;/script&gt;", html);
        Assert.DoesNotContain("<script>", html);
        Assert.Contains("<code>&copy;</code>", html);
    }

    [Fact]
    public void Render_fence_info_string_uses_first_language_and_ignores_extra_attributes()
    {
        var html = MarkdownRenderer.Render("```python title=\"demo\"\nprint(1)\n```\n\n~~~js extra\nlet x = 2;\n~~~\n");
        Assert.Contains("<pre><code class=\"language-python\">print(1)</code></pre>", html);
        Assert.Contains("<pre><code class=\"language-js\">let x = 2;</code></pre>", html);
        Assert.DoesNotContain("title=&quot;demo&quot;", html);
        Assert.DoesNotContain("<p>```python", html);
    }

    [Theory]
    [InlineData("$$x^2$$")]
    [InlineData("前 \\[a+b\\] 后")]
    [InlineData("\\(c\\)")]
    [InlineData("价格 $x+1$ 元")]
    public void Contains_math_matches_python_delimiters(string md)
    {
        Assert.True(MarkdownRenderer.ContainsMath(md));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("价格 100 元，转义 \\$5 无公式")]
    [InlineData("单个 $ 不闭合")]
    public void Contains_math_ignores_plain_or_escaped_dollar(string? md)
    {
        Assert.False(MarkdownRenderer.ContainsMath(md));
    }

    private sealed class CaptureRunner : IExternalProcessRunner
    {
        public List<ExternalProcessSpec> Specs { get; } = new();
        public string? Html { get; private set; }
        public bool WriteValidPdf { get; set; } = true;
        public bool BrowserStartFails { get; set; }

        public Task<ExternalProcessResult> RunAsync(ExternalProcessSpec spec, CancellationToken cancellationToken = default)
        {
            Specs.Add(spec);
            var isBrowser = spec.Arguments.Contains("--headless=new");
            if (isBrowser)
            {
                if (BrowserStartFails)
                {
                    return Task.FromResult(new ExternalProcessResult(false, -1, string.Empty, string.Empty, false, false, false, "fake browser missing"));
                }

                Html = File.ReadAllText(new Uri(spec.Arguments[^1]).LocalPath);
                var pdfArg = spec.Arguments.Single(a => a.StartsWith("--print-to-pdf=", StringComparison.Ordinal));
                if (WriteValidPdf)
                {
                    File.WriteAllText(pdfArg["--print-to-pdf=".Length..], "%PDF-markdown-fake");
                }
            }
            else
            {
                Html = File.ReadAllText(spec.Arguments[^2]);
                if (WriteValidPdf)
                {
                    File.WriteAllText(spec.Arguments[^1], "%PDF-markdown-fake");
                }
            }

            return Task.FromResult(new ExternalProcessResult(true, 0, string.Empty, string.Empty, false, false, false));
        }
    }

    [Fact]
    public async Task Markdown_to_pdf_renders_tables_images_and_remote_strip_via_wkhtmltopdf_pipeline()
    {
        using var temp = new TempDirectory();
        var baseDir = temp.Combine("md");
        Directory.CreateDirectory(baseDir);
        var png = new byte[] { 1, 2, 3 };
        File.WriteAllBytes(Path.Combine(baseDir, "pic.png"), png);
        var output = temp.Combine("out.pdf");
        var runner = new CaptureRunner();
        var md = "# 标题\n\n| A | B |\n|---|---|\n| 1 | 2 |\n\n"
                 + "![本地](pic.png)\n\n![远程](https://remote.invalid/x.png)";
        var result = await MarkdownToPdfConverter.ConvertAsync(md, output, baseDir, runner, "wk.exe");
        Assert.True(result.Ok, result.Error);
        Assert.Equal(1, result.RemovedRemoteRefs);
        Assert.Equal("%PDF-markdown-fake", File.ReadAllText(output));
        Assert.NotNull(runner.Html);
        Assert.Contains("<h1>标题</h1>", runner.Html);
        Assert.Contains("<table>", runner.Html);
        Assert.Contains("data:image/png;base64," + Convert.ToBase64String(png), runner.Html);
        Assert.DoesNotContain("remote.invalid", runner.Html);
        var spec = Assert.Single(runner.Specs);
        Assert.Contains("--disable-javascript", spec.Arguments);
        Assert.DoesNotContain(spec.Arguments, a => a.Contains("local-file-access", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Markdown_math_uses_browser_katex_browser_mode_disables_js_and_missing_math_browser_falls_back()
    {
        using var temp = new TempDirectory();
        var output = temp.Combine("out.pdf");
        var runner = new CaptureRunner();
        var math = await MarkdownToPdfConverter.ConvertAsync(
            "公式 $x+1$ 与 $$y$$",
            output,
            temp.Path,
            runner,
            "wk.exe",
            browserPath: "edge.exe");
        Assert.True(math.Ok, math.Error);
        var browserSpec = Assert.Single(runner.Specs);
        Assert.Equal("edge.exe", browserSpec.FileName);
        Assert.Contains("--headless=new", browserSpec.Arguments);
        Assert.DoesNotContain("--blink-settings=scriptEnabled=false", browserSpec.Arguments);
        Assert.NotNull(runner.Html);
        Assert.Contains("renderMathInElement", runner.Html);
        Assert.Contains(".katex-display", runner.Html);
        Assert.Contains("$x+1$", runner.Html);
        Assert.Equal("%PDF-markdown-fake", File.ReadAllText(output));

        var plainRunner = new CaptureRunner();
        var plainOutput = temp.Combine("plain.pdf");
        var browserMode = await MarkdownToPdfConverter.ConvertAsync(
            "普通文档",
            plainOutput,
            temp.Path,
            plainRunner,
            "wk.exe",
            markdownEngine: "browser",
            browserPath: "edge.exe");
        Assert.True(browserMode.Ok, browserMode.Error);
        var plainSpec = Assert.Single(plainRunner.Specs);
        Assert.DoesNotContain("--blink-settings=scriptEnabled=false", plainSpec.Arguments);
        Assert.Contains("Content-Security-Policy", plainRunner.Html);
        Assert.Contains("script-src 'none'", plainRunner.Html);
        Assert.DoesNotContain("renderMathInElement", plainRunner.Html);

        // 浏览器失败时对齐 Python：回落 wkhtmltopdf（公式按原始 LaTeX 文本输出）。
        var fallbackRunner = new CaptureRunner { BrowserStartFails = true };
        var fallbackOutput = temp.Combine("fallback.pdf");
        var fallback = await MarkdownToPdfConverter.ConvertAsync(
            "公式 $$z^2$$",
            fallbackOutput,
            temp.Path,
            fallbackRunner,
            "wk.exe",
            browserPath: "missing-edge.exe");
        Assert.True(fallback.Ok, fallback.Error);
        Assert.Equal(2, fallbackRunner.Specs.Count);
        Assert.Equal("missing-edge.exe", fallbackRunner.Specs[0].FileName);
        Assert.Equal("wk.exe", fallbackRunner.Specs[1].FileName);
        Assert.Contains("--disable-javascript", fallbackRunner.Specs[1].Arguments);
        Assert.Contains("$$z^2$$", fallbackRunner.Html);
        Assert.Equal("%PDF-markdown-fake", File.ReadAllText(fallbackOutput));

        var fileImage = await MarkdownToPdfConverter.ConvertAsync("![x](file:///C:/Windows/win.ini)", output, temp.Path, runner, "wk.exe");
        Assert.False(fileImage.Ok);
        Assert.Equal("UNSAFE_CONTENT", fileImage.Code);
        Assert.Single(runner.Specs);

        var missing = await MarkdownToPdfConverter.ConvertFileAsync(temp.Combine("missing.md"), output, runner, "wk.exe");
        Assert.False(missing.Ok);
        Assert.Equal("DOCUMENT_NOT_FOUND", missing.Code);

        var mdPath = temp.Combine("doc.md");
        File.WriteAllText(mdPath, "# 文件\n\n正文");
        var fileResult = await MarkdownToPdfConverter.ConvertFileAsync(mdPath, output, runner, "wk.exe");
        Assert.True(fileResult.Ok, fileResult.Error);
        Assert.Contains("<h1>文件</h1>", runner.Html);
    }
}
