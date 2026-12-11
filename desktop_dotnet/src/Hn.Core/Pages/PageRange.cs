using System.Globalization;

namespace Hn.Core.Pages;

/// <summary>
/// 页码范围解析 —— 1:1 镜像 <c>local_print_tool/printer_config.py</c> 的
/// <c>_parse_range_parts</c> / <c>_count_pages_in_range</c> / <c>selected_pages</c> /
/// <c>simplex_page_set</c>。口径唯一真相仍在 Python 端；本类只做逐字复刻，
/// 包括「空/非法范围 = 全部」与「越界静默裁剪」的旧行为。
/// </summary>
public static class PageRange
{
    /// <summary>
    /// 归一化：去首尾空白，把全角分隔符 <c>、，；</c> 换成半角逗号，
    /// 并删除所有半角空格（与 Python 端 <c>.replace(" ", "")</c> 一致）。
    /// </summary>
    public static string Normalize(string? pageRange)
    {
        var raw = (pageRange ?? string.Empty).Trim();
        return raw
            .Replace("、", ",")
            .Replace("，", ",")
            .Replace("；", ",")
            .Replace(" ", string.Empty);
    }

    /// <summary>
    /// 解析页码范围，返回升序页集合；非法片段直接忽略（不抛异常）。
    /// 支持智能拆分：<c>"23-4"</c> → <c>{2, 3, 4}</c>；<c>"5-3"</c>（片段长度 1）忽略。
    /// </summary>
    public static SortedSet<int> Parse(string? pageRange, int totalPages)
        => ParseNormalized(Normalize(pageRange), totalPages);

    internal static SortedSet<int> ParseNormalized(string raw, int totalPages)
    {
        var pages = new SortedSet<int>();
        foreach (var rawPart in raw.Split(','))
        {
            var part = rawPart.Trim();
            if (part.Length == 0)
            {
                continue;
            }

            var dash = part.IndexOf('-');
            if (dash >= 0)
            {
                var a = part[..dash];
                var b = part[(dash + 1)..];
                if (!int.TryParse(a, NumberStyles.Integer, CultureInfo.InvariantCulture, out var start)
                    || !int.TryParse(b, NumberStyles.Integer, CultureInfo.InvariantCulture, out var end))
                {
                    continue; // 非法片段忽略
                }

                if (start < end)
                {
                    AddRange(pages, Math.Max(start, 1), Math.Min(end, totalPages));
                }
                else if (start > end && a.Length > 1)
                {
                    // 智能拆分: "23-4" → 页码 2 + 范围 3-4。
                    if (!int.TryParse(a[..^1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var prefix)
                        || !int.TryParse(a[^1..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var last))
                    {
                        continue;
                    }

                    if (prefix < end)
                    {
                        AddRange(pages, Math.Max(last, 1), Math.Min(end, totalPages));
                        if (prefix >= 1 && prefix <= totalPages)
                        {
                            pages.Add(prefix);
                        }
                    }
                }
                // start == end，或倒序但片段长度为 1 ⇒ 忽略。
            }
            else
            {
                if (!int.TryParse(part, NumberStyles.Integer, CultureInfo.InvariantCulture, out var p))
                {
                    continue;
                }

                if (p >= 1 && p <= totalPages)
                {
                    pages.Add(p);
                }
            }
        }

        return pages;
    }

    /// <summary>
    /// 实际打印页数 = <c>_count_pages_in_range</c>：
    /// 空/空白 ⇒ <paramref name="totalPages"/>；解析结果为空 ⇒ 回落 <paramref name="totalPages"/>。
    /// </summary>
    public static int Count(string? pageRange, int totalPages)
    {
        if (string.IsNullOrWhiteSpace(pageRange))
        {
            return totalPages;
        }

        var pages = Parse(pageRange, totalPages);
        return pages.Count > 0 ? pages.Count : totalPages;
    }

    /// <summary><see cref="Count"/> 的语义出口：生效页数（结算/计费的唯一入口）。</summary>
    public static int EffectivePages(string? pageRange, int totalPages)
        => Count(pageRange, totalPages);

    /// <summary>
    /// 本次要打的页（升序、1-based）= <c>selected_pages</c>。
    /// 空/非法范围 = 全部；<paramref name="pageCount"/> &lt;= 0 时返回空。
    /// </summary>
    public static IReadOnlyList<int> SelectedPages(string? pageRange, int pageCount)
    {
        var total = pageCount;
        if (total <= 0)
        {
            return Array.Empty<int>();
        }

        var raw = Normalize(pageRange);
        var pages = raw.Length > 0 ? ParseNormalized(raw, total) : new SortedSet<int>();
        if (pages.Count == 0) // 空/非法范围 = 全部
        {
            for (var p = 1; p <= total; p++)
            {
                pages.Add(p);
            }
        }

        return pages.ToArray();
    }

    /// <summary>
    /// 「要单面打的页」= 用户填的单面页 ∩ 本次页码范围 = <c>simplex_page_set</c>。
    /// 范围外的页静默忽略（不报错）。
    /// </summary>
    public static IReadOnlySet<int> SimplexPageSet(string? pageRange, int pageCount, string? simplexPages)
    {
        var selected = SelectedPages(pageRange, pageCount);
        var raw = Normalize(simplexPages);
        if (selected.Count == 0 || raw.Length == 0)
        {
            return new HashSet<int>();
        }

        var allowed = ParseNormalized(raw, pageCount);
        allowed.IntersectWith(selected);
        return allowed;
    }

    private static void AddRange(SortedSet<int> pages, int from, int to)
    {
        for (var p = from; p <= to; p++)
        {
            pages.Add(p);
            if (p == to)
            {
                break; // 防止 to == int.MaxValue 时自增溢出
            }
        }
    }
}
