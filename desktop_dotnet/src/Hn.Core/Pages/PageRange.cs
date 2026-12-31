using System.Globalization;

namespace Hn.Core.Pages;

/// <summary>
/// 页码范围解析 —— 镜像 <c>local_print_tool/printer_config.py</c> 的
/// <c>_parse_range_parts</c> / <c>_count_pages_in_range</c> / <c>selected_pages</c> /
/// <c>simplex_page_set</c>，并加固未知/超大页数下的资源边界（H-7）：
///   · 先按有效 <c>totalPages</c> 夹紧（不超过 <see cref="MaxPages"/>），绝不按原样展开；
///   · 单个区间最多展开 <see cref="MaxRangeSpan"/> 页，任一结果最多 <see cref="MaxPages"/> 页；
///   · 全入口（Parse/Count/EffectivePages/SelectedPages/SimplexPageSet）共享同一套夹紧，避免
///     <c>1-999999999</c> + 超大 totalPages 造成无界内存/CPU 展开。
/// 正常页数下的旧行为（空/非法范围 = 全部、越界静默裁剪、智能拆分）保持不变。
/// </summary>
public static class PageRange
{
    /// <summary>单页页码上限（对齐 Python <c>SIMPLEX_MAX_PAGE</c>）。</summary>
    public const int MaxPage = 1_000_000;

    /// <summary>单个区间最大展开跨度（对齐 Python <c>SIMPLEX_MAX_RANGE_SPAN</c>）。</summary>
    public const int MaxRangeSpan = 10_000;

    /// <summary>单次结果最大页数 / totalPages 上限（对齐 Python <c>SIMPLEX_MAX_PAGES</c>）。</summary>
    public const int MaxPages = 100_000;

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
    /// 页数上限与区间跨度见 <see cref="MaxPage"/>/<see cref="MaxRangeSpan"/>/<see cref="MaxPages"/>。
    /// </summary>
    public static SortedSet<int> Parse(string? pageRange, int totalPages)
        => ParseNormalized(Normalize(pageRange), totalPages);

    internal static SortedSet<int> ParseNormalized(string raw, int totalPages)
    {
        var total = ClampTotal(totalPages);
        var pages = new SortedSet<int>();
        if (total <= 0)
        {
            return pages;
        }

        // 防御重复超长区间造成的反复插入：总展开预算有界（正常输入远小于此值）。
        var budget = MaxPages * 2;
        foreach (var rawPart in raw.Split(','))
        {
            if (budget <= 0)
            {
                break;
            }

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
                    AddClampedRange(pages, Math.Max(start, 1), Math.Min(end, total), ref budget);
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
                        AddClampedRange(pages, Math.Max(last, 1), Math.Min(end, total), ref budget);
                        AddSingle(pages, prefix, total, ref budget);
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

                AddSingle(pages, p, total, ref budget);
            }
        }

        return pages;
    }

    /// <summary>
    /// 实际打印页数 = <c>_count_pages_in_range</c>：
    /// 空/空白 ⇒ 夹紧后的 <paramref name="totalPages"/>；解析结果为空 ⇒ 回落同样的 totalPages。
    /// </summary>
    public static int Count(string? pageRange, int totalPages)
    {
        var total = ClampTotal(totalPages);
        if (string.IsNullOrWhiteSpace(pageRange))
        {
            return total;
        }

        var pages = Parse(pageRange, total);
        return pages.Count > 0 ? pages.Count : total;
    }

    /// <summary><see cref="Count"/> 的语义出口：生效页数（结算/计费的唯一入口）。</summary>
    public static int EffectivePages(string? pageRange, int totalPages)
        => Count(pageRange, totalPages);

    /// <summary>
    /// 本次要打的页（升序、1-based）= <c>selected_pages</c>。
    /// 空/非法范围 = 全部（最多 <see cref="MaxPages"/> 页）；<paramref name="pageCount"/> &lt;= 0 时返回空。
    /// </summary>
    public static IReadOnlyList<int> SelectedPages(string? pageRange, int pageCount)
    {
        var total = ClampTotal(pageCount);
        if (total <= 0)
        {
            return Array.Empty<int>();
        }

        var raw = Normalize(pageRange);
        var pages = raw.Length > 0 ? ParseNormalized(raw, total) : new SortedSet<int>();
        if (pages.Count == 0) // 空/非法范围 = 全部
        {
            AddRange(pages, 1, total);
        }

        return pages.ToArray();
    }

    /// <summary>
    /// 「要单面打的页」= 用户填的单面页 ∩ 本次页码范围 = <c>simplex_page_set</c>。
    /// 范围外的页静默忽略（不报错）；展开同样受全局页数/跨度上限约束。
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

    private static int ClampTotal(int totalPages)
    {
        if (totalPages <= 0)
        {
            return 0;
        }

        return Math.Min(Math.Min(totalPages, MaxPage), MaxPages);
    }

    private static void AddSingle(SortedSet<int> pages, int page, int total, ref int budget)
    {
        if (budget <= 0 || page < 1 || page > total || page > MaxPage || pages.Count >= MaxPages)
        {
            return;
        }

        budget--;
        pages.Add(page);
    }

    private static void AddClampedRange(SortedSet<int> pages, int from, int to, ref int budget)
    {
        if (budget <= 0 || pages.Count >= MaxPages)
        {
            return;
        }

        if (from < 1) from = 1;
        var maxPage = Math.Min(MaxPage, MaxPages);
        if (to > maxPage) to = maxPage;
        if (from > to)
        {
            return;
        }

        long span = (long)to - from + 1;
        if (span > MaxRangeSpan)
        {
            to = from + MaxRangeSpan - 1;
            span = MaxRangeSpan;
        }

        var remaining = MaxPages - pages.Count;
        if (span > remaining)
        {
            to = from + remaining - 1;
            span = remaining;
        }

        var allowedByBudget = Math.Min(span, budget);
        to = from + (int)allowedByBudget - 1;
        budget -= (int)allowedByBudget;
        AddRange(pages, from, to);
    }

    private static void AddRange(SortedSet<int> pages, int from, int to)
    {
        if (from > to)
        {
            return;
        }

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
