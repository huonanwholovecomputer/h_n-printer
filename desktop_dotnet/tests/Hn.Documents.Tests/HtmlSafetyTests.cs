using Hn.Documents.Html;

namespace Hn.Documents.Tests;

public class HtmlSafetyTests
{
    [Fact]
    public void Reference_style_markdown_link_with_script_scheme_is_rejected_after_rendering()
    {
        var html = MarkdownRenderer.Render("[点击][evil]\n\n[evil]: javascript:alert(1)\n");
        var ex = Assert.Throws<DocumentConversionException>(() => HtmlSafety.ScanUnsafeHtml(html));
        Assert.Equal("UNSAFE_CONTENT", ex.Code);
        Assert.Contains("已拒绝转换", ex.Message);
        var entityColon = MarkdownRenderer.Render("[点击](javascript&#58;alert(1))\n");
        Assert.Throws<DocumentConversionException>(() => HtmlSafety.ScanUnsafeHtml(entityColon));
        var obfuscated = "<a href=\"java&#x09;script&#58;alert(1)\">x</a>";
        Assert.Throws<DocumentConversionException>(() => HtmlSafety.ScanUnsafeHtml(obfuscated));
        var unquoted = "<a href=javascript&#58;alert(1)>x</a>";
        Assert.Throws<DocumentConversionException>(() => HtmlSafety.ScanUnsafeHtml(unquoted));
        var namedColon = "<a href=\"javascript&colon;alert(1)\">x</a>";
        Assert.Throws<DocumentConversionException>(() => HtmlSafety.ScanUnsafeHtml(namedColon));
        var namedWhitespace = "<a href=\"java&Tab;script&NewLine;:alert(1)\">x</a>";
        Assert.Throws<DocumentConversionException>(() => HtmlSafety.ScanUnsafeHtml(namedWhitespace));
        var svgData = "<img src=\"data:image/svg+xml;base64,PHN2Zz48L3N2Zz4=\">";
        Assert.Throws<DocumentConversionException>(() => HtmlSafety.ScanUnsafeHtml(svgData));
        var octetData = "<a href=\"data:application/octet-stream;base64,AA==\">x</a>";
        Assert.Throws<DocumentConversionException>(() => HtmlSafety.ScanUnsafeHtml(octetData));
        foreach (var mime in new[] { "png", "jpeg", "jpg", "gif", "bmp", "webp", "tif", "tiff" })
        {
            HtmlSafety.ScanUnsafeHtml($"<img src='data:image/{mime};base64,AA'>");
        }
    }

    [Theory]
    [InlineData("<a href=\"file:///C:/secret.txt\">x</a>", "file: 协议")]
    [InlineData("<div>\\\\server\\share\\a.png</div>", "UNC 网络路径")]
    [InlineData("<SCRIPT>alert(1)</SCRIPT>", "<script> 脚本")]
    [InlineData("<iframe src=x></iframe>", "<iframe> 内嵌框架")]
    [InlineData("<object data=x></object>", "<object> 外部对象")]
    [InlineData("<embed src=x>", "<embed> 外部嵌入")]
    [InlineData("<img src=\"x\" onerror = \"alert(1)\">", "内联事件处理器")]
    [InlineData("<a href=\"data:text/html,<h1>x</h1>\">x</a>", "data:text/html 内联文档")]
    public void Unsafe_html_is_rejected_with_python_compatible_message(string html, string labelPart)
    {
        var ex = Assert.Throws<DocumentConversionException>(() => HtmlSafety.ScanUnsafeHtml(html));
        Assert.Equal("UNSAFE_CONTENT", ex.Code);
        Assert.StartsWith("文档包含不安全内容（", ex.Message);
        Assert.Contains(labelPart, ex.Message);
        Assert.Contains("已拒绝转换", ex.Message);
        Assert.Contains("命中片段: …", ex.Message);
        Assert.Contains("请让顾客另存为 PDF/DOCX 后重试", ex.Message);
    }

    [Fact]
    public void Unsafe_scan_allows_safe_html_and_replaces_newlines_in_snippet()
    {
        HtmlSafety.ScanUnsafeHtml("<html><body><b>标题</b><a href=\"https://example.invalid/a\">链接</a></body></html>");
        // 正文里的 JavaScript: 书名/技术笔记不是 URL 属性，不能被整篇协议正则误杀。
        HtmlSafety.ScanUnsafeHtml("<p>JavaScript: The Good Parts；vbscript: 科普</p>");
        HtmlSafety.ScanUnsafeHtml(null);
        HtmlSafety.ScanUnsafeHtml(string.Empty);

        var ex = Assert.Throws<DocumentConversionException>(() => HtmlSafety.ScanUnsafeHtml("line1\nline2\n<script>bad</script>tail"));
        Assert.DoesNotContain('\n', ex.Message);
        Assert.DoesNotContain('\r', ex.Message);
        Assert.Contains("line1 line2", ex.Message);
    }

    [Fact]
    public void Strip_remote_refs_removes_only_network_fetches_and_counts_each()
    {
        var html =
            "<html><head><base href=\"https://evil.invalid/\">"
            + "<meta http-equiv=\"refresh\" content=\"0;url=https://evil.invalid/\">"
            + "<link rel=\"stylesheet\" href=\"https://evil.invalid/a.css\">"
            + "<link rel=\"stylesheet\" href=\"local.css\">"
            + "</head><body>"
            + "<a href=\"https://keep.invalid/link\">保留链接</a>"
            + "<img src=\"https://evil.invalid/x.png\" alt=\"remote\">"
            + "<img srcset=\"local.png 1x, https://evil.invalid/y.png 2x\" alt=\"srcset\">"
            + "<img src=\"local.png\" alt=\"local\">"
            + "<div style=\"background:url(https://evil.invalid/bg.png)\">x</div>"
            + "<style>@import \"https://evil.invalid/i.css\"; @import \"local.css\"; "
            + ".a{background:url('local2.png')} .b{background:url(//cdn.invalid/b.png)}</style>"
            + "</body></html>";
        var (cleaned, removed) = HtmlSafety.StripRemoteRefs(html);
        Assert.Equal(8, removed);
        Assert.DoesNotContain("evil.invalid", cleaned);
        Assert.DoesNotContain("cdn.invalid", cleaned);
        Assert.Contains("https://keep.invalid/link", cleaned);
        Assert.Contains("href=\"local.css\"", cleaned);
        Assert.Contains("src=\"local.png\"", cleaned);
        Assert.Contains("@import \"local.css\";", cleaned);
        Assert.Contains("url('local2.png')", cleaned);
        Assert.Contains("url(\"data:,\")", cleaned);
        Assert.Contains("alt=\"remote\"", cleaned);
        Assert.Contains("alt=\"srcset\"", cleaned);
    }

    [Fact]
    public void Strip_remote_refs_keeps_local_srcset_and_handles_empty()
    {
        Assert.Equal((string.Empty, 0), HtmlSafety.StripRemoteRefs(null));
        const string html = "<img srcset=\"a.png 1x, b.png 2x\" src=\"a.png\"><a href=\"http://example.invalid\">x</a>";
        var (cleaned, removed) = HtmlSafety.StripRemoteRefs(html);
        Assert.Equal(0, removed);
        Assert.Equal(html, cleaned);
    }

    [Fact]
    public void Inline_local_images_embeds_bitmaps_with_quotes_encoding_and_subdirectories()
    {
        using var temp = new TempDirectory();
        var baseDir = temp.Combine("base");
        Directory.CreateDirectory(Path.Combine(baseDir, "sub"));
        var pngBytes = new byte[] { 1, 2, 3, 250 };
        var jpgBytes = new byte[] { 9, 8, 7 };
        File.WriteAllBytes(Path.Combine(baseDir, "img.png"), pngBytes);
        File.WriteAllBytes(Path.Combine(baseDir, "sub", "pic.JPG"), jpgBytes);
        File.WriteAllBytes(Path.Combine(baseDir, "my pic.png"), pngBytes);

        var html =
            "<IMG SRC='img.png' alt=x>"
            + "<img src=\"sub/pic.JPG?x=1#frag\">"
            + "<img src=\"my%20pic.png\">"
            + "<img src='data:image/png;base64,AA'>"
            + "<img src=\"https://remote.invalid/x.png\">"
            + "<img src='//cdn.invalid/x.png'>";
        var result = HtmlSafety.InlineLocalImages(html, baseDir);
        Assert.Contains("SRC='data:image/png;base64," + Convert.ToBase64String(pngBytes) + "'", result);
        Assert.Contains("src=\"data:image/jpeg;base64," + Convert.ToBase64String(jpgBytes) + "\"", result);
        Assert.Equal(2, Occurrences(result, "data:image/png;base64," + Convert.ToBase64String(pngBytes)));
        Assert.Contains("src='data:image/png;base64,AA'", result);
        Assert.Contains("src=\"https://remote.invalid/x.png\"", result);
        Assert.Contains("src='//cdn.invalid/x.png'", result);
    }

    [Theory]
    [InlineData("../outside.png", "目录之外")]
    [InlineData("missing.png", "不存在")]
    [InlineData("vector.svg", "格式不支持内联")]
    [InlineData("file:///C:/Windows/win.ini", "不安全内容")]
    public void Inline_local_images_rejects_unsafe_missing_or_unsupported_explicitly(string src, string messagePart)
    {
        using var temp = new TempDirectory();
        var baseDir = temp.Combine("base");
        Directory.CreateDirectory(baseDir);
        File.WriteAllBytes(temp.Combine("outside.png"), new byte[] { 1 });
        File.WriteAllText(Path.Combine(baseDir, "vector.svg"), "<svg/>");
        var ex = Assert.Throws<DocumentConversionException>(() =>
            HtmlSafety.InlineLocalImages($"<img src=\"{src}\">", baseDir));
        Assert.Contains(messagePart, ex.Message);
    }

    [Fact]
    public void Inline_local_images_enforces_single_and_total_size_limits()
    {
        using var temp = new TempDirectory();
        File.WriteAllBytes(temp.Combine("a.png"), new byte[] { 1, 2, 3 });
        File.WriteAllBytes(temp.Combine("b.png"), new byte[] { 4, 5, 6 });
        File.WriteAllBytes(temp.Combine("c.png"), new byte[] { 7, 8, 9 });
        var tooBig = Assert.Throws<DocumentConversionException>(() =>
            HtmlSafety.InlineLocalImages("<img src=\"a.png\">", temp.Path, maxFileBytes: 2));
        Assert.Contains("过大", tooBig.Message);

        var tooMuch = Assert.Throws<DocumentConversionException>(() =>
            HtmlSafety.InlineLocalImages("<img src=\"a.png\"><img src=\"b.png\">", temp.Path, maxFileBytes: 10, maxTotalBytes: 5));
        Assert.Contains("合计超过", tooMuch.Message);
        var ok = HtmlSafety.InlineLocalImages("<img src=\"a.png\"><img src=\"b.png\">", temp.Path, maxFileBytes: 10, maxTotalBytes: 6);
        Assert.Equal(2, Occurrences(ok, "data:image/png;base64,"));
    }

    [Fact]
    public void Inline_local_images_rejects_absolute_path_outside_and_bad_base_dir()
    {
        using var temp = new TempDirectory();
        var baseDir = temp.Combine("base");
        Directory.CreateDirectory(baseDir);
        var outside = temp.Combine("outside.png");
        File.WriteAllBytes(outside, new byte[] { 1 });
        var ex = Assert.Throws<DocumentConversionException>(() =>
            HtmlSafety.InlineLocalImages($"<img src=\"{outside}\">", baseDir));
        Assert.Contains("目录之外", ex.Message);
        var badBase = Assert.Throws<DocumentConversionException>(() =>
            HtmlSafety.InlineLocalImages("<img src=\"a.png\">", temp.Combine("absent")));
        Assert.Equal("BAD_BASE_DIR", badBase.Code);
        Assert.Equal(string.Empty, HtmlSafety.InlineLocalImages(null, baseDir));
    }

    private static int Occurrences(string text, string needle)
    {
        var count = 0;
        var index = 0;
        while ((index = text.IndexOf(needle, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += needle.Length;
        }

        return count;
    }
}
