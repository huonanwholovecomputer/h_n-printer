using System.Text.RegularExpressions;
using System.Net;

namespace Hn.Documents.Html;

/// <summary>
/// Markdown 渲染后 HTML 的安全闸门（P1-03，对应 Python converter._scan_unsafe_html / _strip_remote_refs / _inline_local_images）：
///   · 危险语法（file:/UNC/script/iframe/object/embed/on…=/data:text/html）命中即拒绝，不净化为放行；
///   · 远程引用（img/src/srcset/poster、link 远程样式表、CSS url()/@import、base、meta refresh）剥离，转换过程不访问外网；
///   · 本地相对图片内联成 data: URI（只允许 base 目录及子目录，位图白名单，单文件 ≤10MB、合计 ≤50MB）；
///     读取不到/越界/不支持/超限一律明确失败，绝不静默少印图片。
/// </summary>
public static class HtmlSafety
{
    public const long MaxInlineImageBytes = 10L * 1024 * 1024;
    public const long MaxInlineImageTotalBytes = 50L * 1024 * 1024;

    private static readonly (string Label, Regex Pattern)[] UnsafePatterns =
    {
        ("file: 协议（可读取本机任意文件）", new Regex(@"file:", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)),
        ("UNC 网络路径（\\\\server\\share）", new Regex(@"\\\\", RegexOptions.CultureInvariant)),
        ("<script> 脚本", new Regex(@"<\s*script", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)),
        ("<iframe> 内嵌框架", new Regex(@"<\s*iframe", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)),
        ("<object> 外部对象", new Regex(@"<\s*object", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)),
        ("<embed> 外部嵌入", new Regex(@"<\s*embed", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)),
        ("内联事件处理器（on…=）", new Regex(@"\bon\w+\s*=", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)),
        ("data:text/html 内联文档", new Regex(@"data\s*:\s*text/html", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)),
        ("javascript:/vbscript: 脚本协议", new Regex(@"(?:j\s*a\s*v\s*a\s*s\s*c\s*r\s*i\s*p\s*t|v\s*b\s*s\s*c\s*r\s*i\s*p\s*t)\s*:", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)),
    };

    private static readonly Regex RemoteUrl = new(@"^\s*(?:https?:)?//", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex RemoteUrlSearch = new(@"(?:https?:)?//", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex FetchAttr = new(@"(\s(?:src|srcset|poster)\s*=\s*)(?:""([^""]*)""|'([^']*)')", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex LinkTag = new(@"<\s*link\b[^>]*>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex BaseTag = new(@"<\s*base\b[^>]*>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex MetaRefresh = new(@"<\s*meta\b[^>]*http-equiv\s*=\s*[""']?\s*refresh[""']?[^>]*>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex CssImport = new(@"@import\b[^;]*;", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex CssUrl = new(@"url\(\s*([""']?)([^)""']*)\1\s*\)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex ImgSrc = new(@"(<img\b[^>]*?\bsrc\s*=\s*)(?:""([^""]*)""|'([^']*)')", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex HrefAttr = new(@"\bhref\s*=\s*(?:""([^""]*)""|'([^']*)')", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex UrlAttribute = new(@"\b(?:href|src|action|formaction|poster)\s*=\s*(?:""([^""]*)""|'([^']*)'|([^\s>]+))", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Dictionary<string, string> InlineMimes = new(StringComparer.OrdinalIgnoreCase)
    {
        [".png"] = "image/png",
        [".jpg"] = "image/jpeg",
        [".jpeg"] = "image/jpeg",
        [".gif"] = "image/gif",
        [".bmp"] = "image/bmp",
        [".webp"] = "image/webp",
        [".tif"] = "image/tiff",
        [".tiff"] = "image/tiff",
    };

    /// <summary>危险语法扫描；命中抛 <see cref="DocumentConversionException"/>（Code=UNSAFE_CONTENT），文案与 Python 同口径。</summary>
    public static void ScanUnsafeHtml(string? html)
    {
        if (string.IsNullOrEmpty(html))
        {
            return;
        }

        foreach (var (label, pattern) in UnsafePatterns)
        {
            var match = pattern.Match(html);
            if (!match.Success)
            {
                continue;
            }

            var pos = match.Index;
            var start = Math.Max(0, pos - 20);
            var length = Math.Min(html.Length - start, pos + 60 - start);
            var snippet = html.Substring(start, length).Replace('\n', ' ').Replace('\r', ' ');
            throw new DocumentConversionException(
                "UNSAFE_CONTENT",
                $"文档包含不安全内容（{label}），已拒绝转换。命中片段: …{snippet}…。"
                + "本工具不允许打印会读取本机文件或执行脚本的文档；"
                + "请让顾客另存为 PDF/DOCX 后重试，或联系管理员人工核对。");
        }

        // 属性值先做 HTML 实体解码再去空白/控制字符再判协议：防 javascript&#58; / java&#x09;script: 绕过。
        for (var m = UrlAttribute.Match(html); m.Success; m = m.NextMatch())
        {
            var rawValue = m.Groups[1].Success ? m.Groups[1].Value
                : m.Groups[2].Success ? m.Groups[2].Value : m.Groups[3].Value;
            var decoded = WebUtility.HtmlDecode(rawValue)
                .Replace("&colon;", ":", StringComparison.OrdinalIgnoreCase)
                .Replace("&tab;", "\t", StringComparison.OrdinalIgnoreCase)
                .Replace("&newline;", "\n", StringComparison.OrdinalIgnoreCase);
            var normalized = Regex.Replace(decoded, @"[\s\x00-\x1f]+", string.Empty);
            var rejectedScriptScheme = Regex.IsMatch(normalized, @"^(?:javascript|vbscript):", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            var rejectedDataScheme = Regex.IsMatch(normalized, @"^data:(?!image\/(?:png|jpe?g|gif|bmp|webp|tiff?);base64,)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            if (rejectedScriptScheme || rejectedDataScheme)
            {
                var start = Math.Max(0, m.Index - 20);
                var length = Math.Min(html.Length - start, m.Index + m.Length + 40 - start);
                var snippet = html.Substring(start, length).Replace('\n', ' ').Replace('\r', ' ');
                throw new DocumentConversionException(
                    "UNSAFE_CONTENT",
                    "文档包含不安全内容（javascript:/vbscript: 或非位图 data: 协议），已拒绝转换。"
                    + $"命中片段: …{snippet}…。本工具不允许打印会读取本机文件或执行脚本的文档；"
                    + "请让顾客另存为 PDF/DOCX 后重试，或联系管理员人工核对。");
            }
        }
    }

    /// <summary>剥离会发起网络请求的外部引用，返回 (净化后 HTML, 移除处数)；&lt;a href&gt; 保留。</summary>
    public static (string Html, int Removed) StripRemoteRefs(string? html)
    {
        if (string.IsNullOrEmpty(html))
        {
            return (html ?? string.Empty, 0);
        }

        var removed = 0;
        var result = html;

        result = BaseTag.Replace(result, match =>
        {
            removed++;
            return string.Empty;
        });

        result = MetaRefresh.Replace(result, match =>
        {
            removed++;
            return string.Empty;
        });

        result = LinkTag.Replace(result, match =>
        {
            var tag = match.Value;
            var href = HrefAttr.Match(tag);
            var value = href.Success ? (href.Groups[1].Success ? href.Groups[1].Value : href.Groups[2].Value) : string.Empty;
            if (RemoteUrl.IsMatch(value))
            {
                removed++;
                return string.Empty;
            }

            return tag;
        });

        result = FetchAttr.Replace(result, match =>
        {
            var prefix = match.Groups[1].Value;
            var value = match.Groups[2].Success ? match.Groups[2].Value : match.Groups[3].Value;
            var isSrcSet = prefix.Contains("srcset", StringComparison.OrdinalIgnoreCase);
            var parts = isSrcSet ? value.Split(',').Select(p => p.Trim()) : new[] { value.Trim() };
            if (parts.Any(p => p.Length > 0 && RemoteUrl.IsMatch(p)))
            {
                removed++;
                return string.Empty;
            }

            return match.Value;
        });

        result = CssUrl.Replace(result, match =>
        {
            var value = (match.Groups[2].Success ? match.Groups[2].Value : string.Empty).Trim();
            if (RemoteUrl.IsMatch(value))
            {
                removed++;
                return "url(\"data:,\")";
            }

            return match.Value;
        });

        result = CssImport.Replace(result, match =>
        {
            if (RemoteUrlSearch.IsMatch(match.Value))
            {
                removed++;
                return string.Empty;
            }

            return match.Value;
        });

        return (result, removed);
    }

    /// <summary>本地相对图片内联为 data: URI；默认上限 10MB/文件、50MB/文档。</summary>
    public static string InlineLocalImages(
        string? html,
        string baseDir,
        long maxFileBytes = MaxInlineImageBytes,
        long maxTotalBytes = MaxInlineImageTotalBytes)
    {
        if (string.IsNullOrEmpty(html))
        {
            return html ?? string.Empty;
        }

        var basePath = Path.GetFullPath(string.IsNullOrWhiteSpace(baseDir) ? "." : baseDir);
        if (!Directory.Exists(basePath))
        {
            throw new DocumentConversionException("BAD_BASE_DIR", $"输入文件目录不存在：{basePath}");
        }

        long total = 0;
        return ImgSrc.Replace(html, match =>
        {
            var prefix = match.Groups[1].Value;
            var isDouble = match.Groups[2].Success;
            var src = isDouble ? match.Groups[2].Value : match.Groups[3].Value;
            var quote = isDouble ? "\"" : "'";
            var raw = src.Trim();
            var low = raw.ToLowerInvariant();
            if (raw.Length == 0 || low.StartsWith("data:", StringComparison.Ordinal)
                || low.StartsWith("http://", StringComparison.Ordinal)
                || low.StartsWith("https://", StringComparison.Ordinal)
                || raw.StartsWith("//", StringComparison.Ordinal))
            {
                return match.Value;
            }

            if (low.StartsWith("file:", StringComparison.Ordinal))
            {
                throw new DocumentConversionException(
                    "UNSAFE_CONTENT",
                    $"文档包含不安全内容（file: 协议图片 {raw}），已拒绝转换。"
                    + "请让顾客把图片嵌入文档后另存为 PDF/DOCX 再打印。");
            }

            var rel = raw.Split('#', 2)[0].Split('?', 2)[0];
            try
            {
                rel = Uri.UnescapeDataString(rel);
            }
            catch (Exception)
            {
                // 解码失败按原样处理（与 Python 同口径）
            }

            string target;
            try
            {
                target = Path.GetFullPath(Path.IsPathRooted(rel) ? rel : Path.Combine(basePath, rel));
            }
            catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
            {
                throw new DocumentConversionException("LOCAL_IMAGE", $"文档引用的本地图片路径非法，已中止转换: {raw}");
            }

            var relative = Path.GetRelativePath(basePath, target);
            var inside = !Path.IsPathRooted(relative)
                         && relative != ".."
                         && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                         && !relative.StartsWith("../", StringComparison.Ordinal);
            if (!inside)
            {
                throw new DocumentConversionException(
                    "LOCAL_IMAGE",
                    $"文档引用了输入文件目录之外的本地图片，已中止转换（避免读取本机其它文件）: {raw}。"
                    + "请把图片放到文档同目录（或其子目录）后重试，或让顾客另存为 PDF/DOCX。");
            }

            if (!File.Exists(target))
            {
                throw new DocumentConversionException(
                    "LOCAL_IMAGE",
                    $"文档引用的本地图片不存在，已中止转换（避免静默少印图片）: {raw}。"
                    + "请补齐图片后重试，或让顾客另存为 PDF/DOCX。");
            }

            var ext = Path.GetExtension(target).ToLowerInvariant();
            if (!InlineMimes.TryGetValue(ext, out var mime))
            {
                var extText = ext.Length == 0 ? "无扩展名" : ext;
                throw new DocumentConversionException(
                    "LOCAL_IMAGE",
                    $"文档引用的本地图片格式不支持内联（{extText}），已中止转换: {raw}。请换成 PNG/JPG 等位图后重试。");
            }

            long size;
            try
            {
                size = new FileInfo(target).Length;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                throw new DocumentConversionException("LOCAL_IMAGE", $"读取本地图片信息失败，已中止转换: {raw} ({exception.Message})", exception);
            }

            if (size > maxFileBytes)
            {
                throw new DocumentConversionException(
                    "LOCAL_IMAGE",
                    $"文档引用的本地图片过大（{size / 1024.0 / 1024.0:0.0} MB > {maxFileBytes / 1024.0 / 1024.0:0.#} MB 上限），"
                    + $"已中止转换（避免静默少印图片）: {raw}。请压缩图片后重试。");
            }

            if (total + size > maxTotalBytes)
            {
                throw new DocumentConversionException(
                    "LOCAL_IMAGE",
                    "文档引用的本地图片合计超过 50 MB 上限，已中止转换（避免静默少印图片）。请压缩/精简图片后重试。");
            }

            byte[] data;
            try
            {
                data = File.ReadAllBytes(target);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                throw new DocumentConversionException("LOCAL_IMAGE", $"本地图片读取失败，已中止转换: {raw} ({exception.Message})", exception);
            }

            total += data.Length;
            return prefix + quote + "data:" + mime + ";base64," + Convert.ToBase64String(data) + quote;
        });
    }
}
