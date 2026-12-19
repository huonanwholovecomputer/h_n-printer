using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Hn.Documents.Html;

/// <summary>
/// 纯 C# Markdown→HTML 渲染（P1-03 部分实现，替代 Python markdown + tables/fenced_code/codehilite 的常用子集）：
///   · 块：ATX 标题、段落、围栏/缩进代码块（围栏可选 language class；缩进保留内部空行并转义 HTML）、缩进引用块、无序/有序列表（保留首编号 start）、分隔线、GFM 表格（左/中/右对齐）；
///   · 行内：反斜杠转义、`code`、**粗体**/__粗体__、*斜体*/_斜体_、[链接](url "title")、![图片](src "title")、&lt;http…&gt; 自动链接；
///   · 安全：所有原始 HTML 标签一律实体转义成文字显示（绝不放行脚本/事件处理器/iframe），图片/链接 URL 经 HtmlSafety 后续扫描；
///   · 数学公式（$$…$$、\\[…\\]、\\(…\\)、$…$）由 <see cref="ContainsMath"/> 识别，由上层拒绝交给未实现的 KaTeX 路径，绝不把公式原样误印。
/// 支持一层及以上缩进嵌套列表（子列表递归渲染、保留有序 start、续行归入所在项）。
/// 支持引用式链接定义（[id]: url "title"，含完整/折叠/快捷/图片引用；围栏内定义不提取）。
/// 不支持：脚注/目录/代码高亮配色/KaTeX 数学渲染（会在上层明确报错或按文字渲染）。
/// </summary>
public static class MarkdownRenderer
{
    private static readonly Regex FenceOpen = new(@"^ {0,3}(`{3,}|~{3,})\s*([\w+#.-]*)(?:\s+[^`]*)?\s*$", RegexOptions.CultureInvariant);
    private static readonly Regex Heading = new(@"^ {0,3}(#{1,6})\s+(.*?)\s*#*\s*$", RegexOptions.CultureInvariant);
    private static readonly Regex SetextUnderline = new(@"^ {0,3}(=+|-+)\s*$", RegexOptions.CultureInvariant);
    private static readonly Regex HorizontalRule = new(@"^ {0,3}(?:(?:-\s*){3,}|(?:\*\s*){3,}|(?:_\s*){3,})$", RegexOptions.CultureInvariant);
    private static readonly Regex ListItem = new(@"^(\s*)([-*+]|\d+[.)])\s+(.*)$", RegexOptions.CultureInvariant);
    private static readonly Regex BlockQuotePrefix = new(@"^ {0,3}>\s?", RegexOptions.CultureInvariant);
    private static readonly Regex TableSeparatorCell = new(@"^:?-+:?$", RegexOptions.CultureInvariant);
    private static readonly Regex BackslashEscape = new(@"\\([\\`*_{}\[\]()#+\-.!~>|])", RegexOptions.CultureInvariant);
    private static readonly Regex CodeSpan = new(@"`([^`\n]+)`", RegexOptions.CultureInvariant);
    private static readonly Regex CodeSpanMulti = new(@"(?<!`)(`{2,})(.+?)\1(?!`)", RegexOptions.CultureInvariant);
    private static readonly Regex ImageSyntax = new(@"!\[([^\]]*)\]\(\s*([^\s\)]+)(?:\s+[""']([^""']*)[""'])?\s*\)", RegexOptions.CultureInvariant);
    private static readonly Regex LinkSyntax = new(@"\[([^\]]+)\]\(\s*([^\s\)]+)(?:\s+[""']([^""']*)[""'])?\s*\)", RegexOptions.CultureInvariant);
    private static readonly Regex ReferenceDefinition = new(@"^ {0,3}\[([^\]]+)\]:\s*<?([^\s>]+)>?(?:\s+(?:""([^""]*)""|'([^']*)'|\(([^)]*)\)))?\s*$", RegexOptions.CultureInvariant);
    private static readonly Regex ImageReference = new(@"!\[([^\]]*)\]\[([^\]]*)\]", RegexOptions.CultureInvariant);
    private static readonly Regex LinkReference = new(@"\[([^\]]+)\]\[([^\]]*)\]", RegexOptions.CultureInvariant);
    private static readonly Regex ShortcutReference = new(@"(?<!!)\[([^\]]+)\](?![\(\[])", RegexOptions.CultureInvariant);
    private static readonly Regex HtmlEntityReference = new(@"&amp;(#[0-9]{1,7}|#[xX][0-9A-Fa-f]{1,6}|[A-Za-z][A-Za-z0-9]{1,31});", RegexOptions.CultureInvariant);
    private static readonly Regex AutoLink = new(@"<((?:https?://|mailto:)[^ >]+)>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex BoldStar = new(@"\*\*(.+?)\*\*", RegexOptions.CultureInvariant);
    private static readonly Regex BoldUnderscore = new(@"__(.+?)__", RegexOptions.CultureInvariant);
    private static readonly Regex ItalicStar = new(@"\*(.+?)\*", RegexOptions.CultureInvariant);
    private static readonly Regex ItalicUnderscore = new(@"(?<![\w])_(.+?)_(?![\w])", RegexOptions.CultureInvariant);

    private static readonly Regex[] MathPatterns =
    {
        new(@"\$\$.+?\$\$", RegexOptions.Singleline | RegexOptions.CultureInvariant),
        new(@"\\\[.+?\\\]", RegexOptions.Singleline | RegexOptions.CultureInvariant),
        new(@"\\\(.+?\\\)", RegexOptions.Singleline | RegexOptions.CultureInvariant),
        new(@"(?<![\\$])\$[^$\n]+?\$", RegexOptions.CultureInvariant),
    };

    /// <summary>Markdown 页面统一样式（wkhtmltopdf 与无头浏览器共享；pandoc 输出也注入这一份）。</summary>
    public const string PageCss = """
        @page { size: A4; margin: 12mm; }
        html, body { -webkit-print-color-adjust: exact; print-color-adjust: exact; }
        body { font-family: "Microsoft YaHei", "SimSun", "Noto Sans CJK SC", sans-serif; font-size: 10.5pt; line-height: 1.65; color: #111; }
        h1, h2, h3, h4, h5, h6 { line-height: 1.3; margin: 0.8em 0 0.45em; }
        h1 { font-size: 22pt; } h2 { font-size: 18pt; } h3 { font-size: 15pt; } h4 { font-size: 13pt; }
        p { margin: 0.45em 0; }
        code { font-family: "Consolas", "Courier New", monospace; background: #f3f3f3; padding: 0.1em 0.3em; border-radius: 2px; }
        pre { background: #f6f8fa; border: 1px solid #e1e4e8; padding: 8px 10px; overflow: hidden; white-space: pre-wrap; word-break: break-word; }
        pre code { background: transparent; padding: 0; }
        table { border-collapse: collapse; margin: 0.6em 0; max-width: 100%; }
        th, td { border: 1px solid #bbb; padding: 4px 8px; vertical-align: top; }
        th { background: #f2f2f2; }
        blockquote { border-left: 3px solid #bbb; margin: 0.5em 0; padding: 0.1em 0 0.1em 0.8em; color: #444; }
        img { max-width: 100%; }
        """;

    public static bool ContainsMath(string? markdown)
    {
        if (string.IsNullOrEmpty(markdown))
        {
            return false;
        }

        return MathPatterns.Any(pattern => pattern.IsMatch(markdown));
    }

    public static string Render(string? markdown, string? title = null)
    {
        var normalized = (markdown ?? string.Empty).Replace("\r\n", "\n").Replace('\r', '\n');
        var lines = normalized.Split('\n');
        if (lines.Length > 0 && lines[^1].Length == 0)
        {
            lines = lines[..^1];
        }

        var references = new Dictionary<string, MarkdownReference>(StringComparer.OrdinalIgnoreCase);
        var contentLines = ExtractReferences(lines, references);
        var body = RenderBlocks(contentLines, references);
        var titleHtml = string.IsNullOrWhiteSpace(title) ? string.Empty : $"<title>{Enc(title)}</title>";
        return "<!DOCTYPE html>\n<html lang=\"zh-CN\"><head><meta charset=\"utf-8\">"
               + titleHtml + "<style>" + PageCss + "</style></head><body>\n" + body + "\n</body></html>";
    }

    private static string RenderBlocks(string[] lines, IReadOnlyDictionary<string, MarkdownReference>? references = null)
    {
        var output = new StringBuilder();
        var i = 0;
        while (i < lines.Length)
        {
            var line = lines[i];
            if (line.Trim().Length == 0)
            {
                i++;
                continue;
            }

            var fence = FenceOpen.Match(line);
            if (fence.Success)
            {
                var marker = fence.Groups[1].Value;
                var language = fence.Groups[2].Value;
                var close = new Regex("^ {0,3}" + Regex.Escape(marker[..1]) + "{" + marker.Length + ",}\\s*$");
                var code = new List<string>();
                i++;
                while (i < lines.Length && !close.IsMatch(lines[i]))
                {
                    code.Add(lines[i]);
                    i++;
                }

                if (i < lines.Length)
                {
                    i++;
                }

                var classAttr = language.Length > 0 ? $" class=\"language-{Enc(language)}\"" : string.Empty;
                output.Append("<pre><code").Append(classAttr).Append('>').Append(Enc(string.Join("\n", code))).Append("</code></pre>\n");
                continue;
            }

            var heading = Heading.Match(line);
            if (heading.Success)
            {
                var level = heading.Groups[1].Value.Length;
                output.Append("<h").Append(level).Append('>').Append(RenderInline(heading.Groups[2].Value, references)).Append("</h").Append(level).Append(">\n");
                i++;
                continue;
            }

            if (HorizontalRule.IsMatch(line))
            {
                output.Append("<hr />\n");
                i++;
                continue;
            }

            if (i + 1 < lines.Length && line.Contains('|') && IsTableSeparator(lines[i + 1]))
            {
                var header = SplitRow(line);
                var sep = SplitRow(lines[i + 1]);
                if (header.Count == sep.Count && header.Count > 0)
                {
                    output.Append(RenderTable(lines, ref i, header, sep, references));
                    continue;
                }
            }

            // CommonMark Setext 标题：普通段落行紧跟 === / ---（表格判定优先，避免吞掉表头/分隔行）。
            if (i + 1 < lines.Length && line.Trim().Length > 0 && SetextUnderline.IsMatch(lines[i + 1]))
            {
                var setextLevel = lines[i + 1].TrimStart()[0] == '=' ? 1 : 2;
                output.Append("<h").Append(setextLevel).Append('>').Append(RenderInline(line.Trim(), references)).Append("</h").Append(setextLevel).Append(">\n");
                i += 2;
                continue;
            }

            if (BlockQuotePrefix.IsMatch(line))
            {
                var quoted = new List<string>();
                while (i < lines.Length && BlockQuotePrefix.IsMatch(lines[i]))
                {
                    quoted.Add(BlockQuotePrefix.Replace(lines[i], string.Empty, 1));
                    i++;
                }

                output.Append("<blockquote>\n").Append(RenderBlocks(quoted.ToArray(), references)).Append("</blockquote>\n");
                continue;
            }

            // CommonMark 缩进代码块：4 空格或 1 个 Tab 起头，保留内部空行，去掉尾部空行，不解释行内语法。
            if (line.StartsWith("    ", StringComparison.Ordinal) || line.StartsWith('\t'))
            {
                var indentedCode = new List<string>();
                var pendingBlank = new List<string>();
                while (i < lines.Length)
                {
                    var current = lines[i];
                    if (current.StartsWith("    ", StringComparison.Ordinal))
                    {
                        indentedCode.AddRange(pendingBlank);
                        pendingBlank.Clear();
                        indentedCode.Add(current[4..]);
                        i++;
                    }
                    else if (current.StartsWith('\t'))
                    {
                        indentedCode.AddRange(pendingBlank);
                        pendingBlank.Clear();
                        indentedCode.Add(current[1..]);
                        i++;
                    }
                    else if (current.Trim().Length == 0)
                    {
                        pendingBlank.Add(string.Empty);
                        i++;
                    }
                    else
                    {
                        break;
                    }
                }

                output.Append("<pre><code>").Append(Enc(string.Join("\n", indentedCode))).Append("</code></pre>\n");
                continue;
            }

            var listMatch = ListItem.Match(line);
            if (listMatch.Success)
            {
                var ordered = char.IsDigit(listMatch.Groups[2].Value[0]);
                var baseIndent = listMatch.Groups[1].Value.Length;
                var startNumber = 1;
                if (ordered)
                {
                    var marker = listMatch.Groups[2].Value;
                    _ = int.TryParse(marker[..^1], NumberStyles.None, CultureInfo.InvariantCulture, out startNumber);
                    if (startNumber < 1)
                    {
                        startNumber = 1;
                    }
                }

                var items = new List<(string Text, List<string> Children)>();
                while (i < lines.Length)
                {
                    var item = ListItem.Match(lines[i]);
                    if (!item.Success || char.IsDigit(item.Groups[2].Value[0]) != ordered
                        || item.Groups[1].Value.Length != baseIndent)
                    {
                        break;
                    }

                    var text = item.Groups[3].Value;
                    var children = new List<string>();
                    i++;
                    while (i < lines.Length && lines[i].Trim().Length > 0)
                    {
                        var continuation = lines[i];
                        var nestedItem = ListItem.Match(continuation);
                        if (nestedItem.Success && nestedItem.Groups[1].Value.Length > baseIndent)
                        {
                            var cut = Math.Min(baseIndent + 2, continuation.Length);
                            children.Add(continuation[cut..]);
                            i++;
                            continue;
                        }

                        if (nestedItem.Success)
                        {
                            break;
                        }

                        if (children.Count > 0 && continuation.Length > baseIndent + 2
                            && (continuation.StartsWith("  ", StringComparison.Ordinal) || continuation.StartsWith('\t')))
                        {
                            children.Add(continuation[Math.Min(baseIndent + 2, continuation.Length)..]);
                            i++;
                            continue;
                        }

                        if (!continuation.StartsWith("  ", StringComparison.Ordinal) && !continuation.StartsWith('\t'))
                        {
                            break;
                        }

                        text += " " + continuation.Trim();
                        i++;
                    }

                    items.Add((text, children));
                }

                var tag = ordered ? "ol" : "ul";
                output.Append('<').Append(tag);
                if (ordered && startNumber != 1)
                {
                    output.Append(" start=\"").Append(startNumber.ToString(CultureInfo.InvariantCulture)).Append('"');
                }

                output.Append(">\n");
                foreach (var item in items)
                {
                    output.Append("<li>").Append(RenderInline(item.Text, references));
                    if (item.Children.Count > 0)
                    {
                        output.Append('\n').Append(RenderBlocks(item.Children.ToArray(), references).TrimEnd('\n'));
                    }

                    output.Append("</li>\n");
                }

                output.Append("</").Append(tag).Append(">\n");
                continue;
            }

            // 段落：直到空行或下一个块起点
            var paragraph = new List<string>();
            while (i < lines.Length && lines[i].Trim().Length > 0)
            {
                if (paragraph.Count > 0 && (FenceOpen.IsMatch(lines[i]) || Heading.IsMatch(lines[i]) || HorizontalRule.IsMatch(lines[i])
                                            || BlockQuotePrefix.IsMatch(lines[i]) || ListItem.IsMatch(lines[i])
                                            || (i + 1 < lines.Length && lines[i].Contains('|') && IsTableSeparator(lines[i + 1]))))
                {
                    break;
                }

                paragraph.Add(lines[i]);
                i++;
            }

            var rendered = new List<string>();
            for (var p = 0; p < paragraph.Count; p++)
            {
                var raw = paragraph[p];
                var hardBreak = raw.EndsWith("  ", StringComparison.Ordinal);
                var inline = RenderInline(raw.TrimEnd(), references);
                var suffix = p == paragraph.Count - 1 ? string.Empty : (hardBreak ? "<br />\n" : "\n");
                rendered.Add(inline + suffix);
            }

            output.Append("<p>").Append(string.Concat(rendered)).Append("</p>\n");
        }

        return output.ToString();
    }

    private static string RenderTable(string[] lines, ref int i, List<string> header, List<string> sep, IReadOnlyDictionary<string, MarkdownReference>? references = null)
    {
        var alignments = sep.Select(cell =>
        {
            var t = cell.Trim();
            var left = t.StartsWith(':');
            var right = t.EndsWith(':');
            return left && right ? "center" : right ? "right" : left ? "left" : string.Empty;
        }).ToList();
        var table = new StringBuilder();
        table.Append("<table>\n<thead>\n<tr>");
        for (var c = 0; c < header.Count; c++)
        {
        table.Append("<th").Append(AlignAttr(alignments[c])).Append('>').Append(RenderInline(header[c].Trim(), references)).Append("</th>");
        }

        table.Append("</tr>\n</thead>\n<tbody>\n");
        i += 2;
        while (i < lines.Length && lines[i].Trim().Length > 0 && lines[i].Contains('|'))
        {
            var cells = SplitRow(lines[i]);
            table.Append("<tr>");
            for (var c = 0; c < header.Count; c++)
            {
                var value = c < cells.Count ? cells[c].Trim() : string.Empty;
                table.Append("<td").Append(AlignAttr(alignments[c])).Append('>').Append(RenderInline(value, references)).Append("</td>");
            }

            table.Append("</tr>\n");
            i++;
        }

        table.Append("</tbody>\n</table>\n");
        return table.ToString();
    }

    private static string AlignAttr(string alignment) => alignment.Length == 0 ? string.Empty : $" align=\"{alignment}\"";

    private static bool IsTableSeparator(string line)
    {
        if (!line.Contains('-'))
        {
            return false;
        }

        var cells = SplitRow(line);
        return cells.Count > 0 && cells.All(c => TableSeparatorCell.IsMatch(c.Trim()));
    }

    private static List<string> SplitRow(string line)
    {
        var trimmed = line.Trim();
        if (trimmed.StartsWith('|'))
        {
            trimmed = trimmed[1..];
        }

        if (trimmed.EndsWith('|') && !trimmed.EndsWith("\\|", StringComparison.Ordinal))
        {
            trimmed = trimmed[..^1];
        }

        var cells = new List<string>();
        var current = new StringBuilder();
        for (var index = 0; index < trimmed.Length; index++)
        {
            var ch = trimmed[index];
            if (ch == '\\' && index + 1 < trimmed.Length && trimmed[index + 1] == '|')
            {
                current.Append('|');
                index++;
            }
            else if (ch == '|')
            {
                cells.Add(current.ToString());
                current.Clear();
            }
            else
            {
                current.Append(ch);
            }
        }

        cells.Add(current.ToString());
        return cells;
    }

    private static string RenderInline(string text, IReadOnlyDictionary<string, MarkdownReference>? references = null)
    {
        var stash = new List<string>();
        string Hold(string html)
        {
            var placeholder = "\uE000" + stash.Count.ToString(CultureInfo.InvariantCulture) + "\uE001";
            stash.Add(html);
            return placeholder;
        }

        text = BackslashEscape.Replace(text, m => Hold(Enc(m.Groups[1].Value)));
        text = CodeSpanMulti.Replace(text, m =>
        {
            var code = m.Groups[2].Value;
            if (code.Length >= 2 && code[0] == ' ' && code[^1] == ' ' && code.Any(c => c != ' '))
            {
                code = code[1..^1];
            }

            return Hold("<code>" + Enc(code) + "</code>");
        });
        text = CodeSpan.Replace(text, m => Hold("<code>" + Enc(m.Groups[1].Value) + "</code>"));
        text = ImageSyntax.Replace(text, m =>
        {
            var alt = Enc(m.Groups[1].Value);
            var src = Enc(m.Groups[2].Value);
            var title = m.Groups[3].Success ? $" title=\"{Enc(m.Groups[3].Value)}\"" : string.Empty;
            return Hold($"<img src=\"{src}\" alt=\"{alt}\"{title} />");
        });
        if (references is { Count: > 0 })
        {
            text = ImageReference.Replace(text, m =>
            {
                var label = m.Groups[2].Value.Length == 0 ? m.Groups[1].Value : m.Groups[2].Value;
                if (!TryGetReference(references, label, out var reference))
                {
                    return m.Value;
                }

                var alt = Enc(m.Groups[1].Value);
                var title = string.IsNullOrEmpty(reference.Title) ? string.Empty : $" title=\"{Enc(reference.Title)}\"";
                return Hold($"<img src=\"{Enc(reference.Url)}\" alt=\"{alt}\"{title} />");
            });
        }

        text = LinkSyntax.Replace(text, m =>
        {
            var inner = RenderInline(m.Groups[1].Value, references);
            var href = Enc(m.Groups[2].Value);
            var title = m.Groups[3].Success ? $" title=\"{Enc(m.Groups[3].Value)}\"" : string.Empty;
            return Hold($"<a href=\"{href}\"{title}>{inner}</a>");
        });
        if (references is { Count: > 0 })
        {
            text = LinkReference.Replace(text, m =>
            {
                var label = m.Groups[2].Value.Length == 0 ? m.Groups[1].Value : m.Groups[2].Value;
                return TryGetReference(references, label, out var reference)
                    ? RenderReferenceLink(m.Groups[1].Value, reference, references, Hold)
                    : m.Value;
            });
            text = ShortcutReference.Replace(text, m =>
                TryGetReference(references, m.Groups[1].Value, out var reference)
                    ? RenderReferenceLink(m.Groups[1].Value, reference, references, Hold)
                    : m.Value);
        }

        text = AutoLink.Replace(text, m =>
        {
            var url = Enc(m.Groups[1].Value);
            return Hold($"<a href=\"{url}\">{url}</a>");
        });

        text = Enc(text);
        text = BoldStar.Replace(text, "<strong>$1</strong>");
        text = BoldUnderscore.Replace(text, "<strong>$1</strong>");
        text = ItalicStar.Replace(text, "<em>$1</em>");
        text = ItalicUnderscore.Replace(text, "<em>$1</em>");

        for (var pass = 0; pass < 8 && text.Contains('\uE000'); pass++)
        {
            text = Regex.Replace(text, "\uE000(\\d+)\uE001", m =>
            {
                var index = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
                return index >= 0 && index < stash.Count ? stash[index] : string.Empty;
            });
        }

        return text;
    }

    private sealed record MarkdownReference(string Url, string? Title);

    private static string RenderReferenceLink(
        string labelHtml,
        MarkdownReference reference,
        IReadOnlyDictionary<string, MarkdownReference> references,
        Func<string, string> hold)
    {
        var inner = RenderInline(labelHtml, references);
        var title = string.IsNullOrEmpty(reference.Title) ? string.Empty : $" title=\"{Enc(reference.Title)}\"";
        return hold($"<a href=\"{Enc(reference.Url)}\"{title}>{inner}</a>");
    }

    private static string NormalizeReferenceLabel(string label) =>
        Regex.Replace(label.Trim(), @"\s+", " ").ToLowerInvariant();

    private static bool TryGetReference(
        IReadOnlyDictionary<string, MarkdownReference> references,
        string label,
        out MarkdownReference reference) =>
        references.TryGetValue(NormalizeReferenceLabel(label), out reference!);

    private static string[] ExtractReferences(string[] lines, Dictionary<string, MarkdownReference> references)
    {
        var kept = new List<string>();
        var inFence = false;
        var fenceChar = '`';
        var fenceLength = 3;
        foreach (var line in lines)
        {
            if (inFence)
            {
                kept.Add(line);
                if (Regex.IsMatch(line, "^ {0,3}" + Regex.Escape(fenceChar.ToString()) + "{" + fenceLength + ",}\\s*$"))
                {
                    inFence = false;
                }

                continue;
            }

            var fence = FenceOpen.Match(line);
            if (fence.Success)
            {
                inFence = true;
                fenceLength = fence.Groups[1].Value.Length;
                fenceChar = fence.Groups[1].Value[0];
                kept.Add(line);
                continue;
            }

            var definition = ReferenceDefinition.Match(line);
            if (definition.Success)
            {
                var title = definition.Groups[3].Success ? definition.Groups[3].Value
                    : definition.Groups[4].Success ? definition.Groups[4].Value
                    : definition.Groups[5].Success ? definition.Groups[5].Value : null;
                var key = NormalizeReferenceLabel(definition.Groups[1].Value);
                if (key.Length > 0 && !references.ContainsKey(key))
                {
                    references[key] = new MarkdownReference(definition.Groups[2].Value, title);
                }

                continue;
            }

            kept.Add(line);
        }

        return kept.ToArray();
    }

    private static string Enc(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var escaped = text.Replace("&", "&amp;", StringComparison.Ordinal)
            .Replace("<", "&lt;", StringComparison.Ordinal)
            .Replace(">", "&gt;", StringComparison.Ordinal)
            .Replace("\"", "&quot;", StringComparison.Ordinal)
            .Replace("'", "&#39;", StringComparison.Ordinal);
        // 与 Python markdown 一致：输入中合法的字符实体原样保留，避免二次转义成 &amp;copy;。
        return HtmlEntityReference.Replace(escaped, "&$1;");
    }
}
