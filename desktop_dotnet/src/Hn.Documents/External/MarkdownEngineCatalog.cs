namespace Hn.Documents.External;

/// <summary>本机实际可用的 Markdown 引擎清单（对齐 Python converter.available_md_engines；auto 恒可用）。</summary>
public static class MarkdownEngineCatalog
{
    public static IReadOnlyList<string> Available() => Available(
        () => ExternalToolLocator.FindWkhtmltopdf(),
        () => ExternalToolLocator.FindHeadlessBrowser(),
        () => ExternalToolLocator.FindPandoc());

    public static IReadOnlyList<string> Available(Func<string?> findWkhtmltopdf, Func<string?> findBrowser, Func<string?> findPandoc)
    {
        var result = new List<string> { "auto" };
        bool Exists(string? p) => !string.IsNullOrWhiteSpace(p) && File.Exists(p);
        if (Exists(findWkhtmltopdf())) result.Add("wkhtmltopdf");
        if (Exists(findBrowser())) result.Add("browser");
        if (Exists(findPandoc())) result.Add("pandoc");
        return result;
    }

    public static string AvailableCsv() => string.Join(",", Available());
}
