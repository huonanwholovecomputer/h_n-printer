using Hn.Documents.External;

namespace Hn.Documents.Tests;

public class MarkdownEngineCatalogTests
{
    [Fact]
    public void Available_always_has_auto_and_reports_only_existing_tools_in_stable_order()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hn-md-catalog-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var wk = Path.Combine(dir, "wk.exe"); var browser = Path.Combine(dir, "browser.exe"); var pandoc = Path.Combine(dir, "pandoc.exe");
            File.WriteAllBytes(wk, new byte[] { 1 }); File.WriteAllBytes(browser, new byte[] { 1 });
            Assert.Equal(new[] { "auto", "wkhtmltopdf", "browser" }, MarkdownEngineCatalog.Available(() => wk, () => browser, () => pandoc));
            File.WriteAllBytes(pandoc, new byte[] { 1 });
            Assert.Equal(new[] { "auto", "wkhtmltopdf", "browser", "pandoc" }, MarkdownEngineCatalog.Available(() => wk, () => browser, () => pandoc));
            Assert.Equal("auto,wkhtmltopdf,browser,pandoc", string.Join(",", MarkdownEngineCatalog.Available(() => wk, () => browser, () => pandoc)));
            Assert.Equal(new[] { "auto", "browser" }, MarkdownEngineCatalog.Available(() => null, () => browser, () => ""));
            Assert.Equal(new[] { "auto" }, MarkdownEngineCatalog.Available(() => Path.Combine(dir, "missing.exe"), () => null, () => null));
        }
        finally { try { Directory.Delete(dir, true); } catch (IOException) { } }
    }
}
