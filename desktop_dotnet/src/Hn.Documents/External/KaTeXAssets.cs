using System.Text;
using System.IO.Compression;

namespace Hn.Documents.External;

/// <summary>随程序分发的 KaTeX 静态资源（CSS 已内联 woff2 data URI，JS 含 auto-render）；只读一次。</summary>
internal static class KaTeXAssets
{
    private static readonly Lazy<(string Css, string Js, string Auto, string? Error)> Loaded = new(Load);

    public static bool TryGet(out string css, out string js, out string autoRender, out string error)
    {
        var assets = Loaded.Value;
        css = assets.Css;
        js = assets.Js;
        autoRender = assets.Auto;
        error = assets.Error ?? string.Empty;
        return assets.Error is null;
    }

    private static (string Css, string Js, string Auto, string? Error) Load()
    {
        var names = new (string Label, string Resource)[]
        {
            ("css", "Hn.Documents.Assets.katex.katex-inline.css.gz"),
            ("js", "Hn.Documents.Assets.katex.katex.min.js"),
            ("auto", "Hn.Documents.Assets.katex.auto-render.min.js"),
        };
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (label, resource) in names)
        {
            try
            {
                using var stream = typeof(KaTeXAssets).Assembly.GetManifestResourceStream(resource);
                if (stream is null)
                {
                    return (string.Empty, string.Empty, string.Empty, $"缺少随程序分发的 KaTeX 资源（{label}: {resource}）");
                }

                if (resource.EndsWith(".gz", StringComparison.Ordinal))
                {
                    using var gzip = new GZipStream(stream, CompressionMode.Decompress);
                    using var reader = new StreamReader(gzip, Encoding.UTF8, detectEncodingFromByteOrderMarks: false);
                    values[label] = reader.ReadToEnd();
                }
                else
                {
                    using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false);
                    values[label] = reader.ReadToEnd();
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return (string.Empty, string.Empty, string.Empty, $"读取 KaTeX 资源失败（{label}）：{exception.Message}");
            }
        }

        var css = values["css"];
        var js = values["js"];
        var auto = values["auto"];
        if (css.Contains("</style>", StringComparison.OrdinalIgnoreCase)
            || js.Contains("</script>", StringComparison.OrdinalIgnoreCase)
            || auto.Contains("</script>", StringComparison.OrdinalIgnoreCase))
        {
            return (string.Empty, string.Empty, string.Empty, "KaTeX 资源包含不安全的闭合标签，已拒绝注入");
        }

        return (css, js, auto, null);
    }
}
