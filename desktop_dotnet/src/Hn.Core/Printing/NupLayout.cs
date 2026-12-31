using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Hn.Core.Printing;

/// <summary>
/// 通用「每版打印 N 页」(N-up) 纯逻辑 —— 逐字镜像 <c>local_print_tool/nup_layout.py</c>
/// 与 <c>printer_config.py</c> 中的纯函数部分（不涉及 PyMuPDF 拼版与文件 I/O）。
/// </summary>
public static class NupLayout
{
    public static readonly IReadOnlyList<int> Choices = new[] { 1, 2, 4, 6, 8, 16 };

    private static readonly HashSet<int> ChoiceSet = new(Choices);

    private static readonly HashSet<string> NupExts = new(StringComparer.Ordinal)
    {
        ".pdf", ".doc", ".docx", ".wps", ".rtf", ".txt", ".csv", ".md",
    };

    /// <summary>
    /// 将每版页数归一到 {1,2,4,6,8,16}；非法值一律回落 1。
    /// 对齐 Python <c>int(value)</c> 的容错：int/float/decimal/bool/数字字符串（去空白、可带符号）；浮点向零截断。
    /// </summary>
    public static int NormalizePagesPerSheet(object? value)
    {
        if (value is null)
        {
            return 1;
        }

        var parsed = value switch
        {
            bool b => b ? 1 : 0,
            byte b => (int)b,
            sbyte sb => (int)sb,
            short s => (int)s,
            ushort us => (int)us,
            int i => i,
            uint ui => ui <= int.MaxValue ? (int)ui : (int?)null,
            long l => l is >= int.MinValue and <= int.MaxValue ? (int)l : (int?)null,
            ulong ul => ul <= int.MaxValue ? (int)ul : (int?)null,
            float f => TruncateToInt(f),
            double d => TruncateToInt(d),
            decimal m => TruncateToInt(m),
            string s when int.TryParse(s.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var parsedInt)
                => parsedInt,
            _ => (int?)null,
        };

        return parsed is { } n && ChoiceSet.Contains(n) ? n : 1;
    }

    /// <summary>供 int 调用方使用的强类型入口（仍按同一枚举归一，非法回落 1）。</summary>
    public static int NormalizePages(int value) => NormalizePagesPerSheet(value);

    /// <summary>该文件格式是否适用通用 N-up；可传扩展名（如 <c>.pdf</c>）或完整路径。</summary>
    public static bool Applies(string? pathOrExt)
    {
        var s = (pathOrExt ?? string.Empty).Trim().ToLowerInvariant();
        if (s.Length == 0)
        {
            return false;
        }

        var ext = s.StartsWith('.') && s.Count(c => c == '.') == 1 ? s : GetExtension(s);
        return NupExts.Contains(ext);
    }

    /// <summary>源有效页数 → 拼版后的物理版面数（= ceil(sourcePages / N)）。</summary>
    public static int PageCount(int sourcePages, int pagesPerSheet = 1)
    {
        var m = Math.Max(0, sourcePages);
        if (m <= 0)
        {
            return 0;
        }

        var n = NormalizePagesPerSheet(pagesPerSheet);
        return n <= 1 ? m : (m - 1) / n + 1;
    }

    /// <summary>网格布局：<see cref="Cols"/> 列 × <see cref="Rows"/> 行，目标纸张是否横向。</summary>
    public sealed record NupGrid(int Cols, int Rows, bool Landscape);

    /// <summary>返回 (cols, rows, target_landscape)，完全对齐 Python <c>nup_grid</c>。</summary>
    public static NupGrid Grid(int pagesPerSheet, bool sourceLandscape = false)
    {
        var n = NormalizePagesPerSheet(pagesPerSheet);
        return n switch
        {
            2 => sourceLandscape ? new NupGrid(1, 2, false) : new NupGrid(2, 1, true),
            4 => new NupGrid(2, 2, sourceLandscape),
            6 => sourceLandscape ? new NupGrid(2, 3, false) : new NupGrid(3, 2, true),
            8 => sourceLandscape ? new NupGrid(2, 4, false) : new NupGrid(4, 2, true),
            16 => new NupGrid(4, 4, sourceLandscape),
            _ => new NupGrid(1, 1, sourceLandscape),
        };
    }

    /// <summary>
    /// 生成 N-up 拼版 PDF 缓存键（对齐 Python <c>nup_cache_key</c>）：
    /// n&lt;=1 或空 source_id 返回 base（trim 后）；否则 <c>{base}_nup{n}</c>，
    /// page_range 非空再追加 <c>_r{md5(utf8(page_range.Trim()))[:8]}</c>（小写十六进制）。
    /// </summary>
    public static string CacheKey(string? sourceId, int pagesPerSheet, string? pageRange = "")
    {
        var n = NormalizePagesPerSheet(pagesPerSheet);
        var baseId = (sourceId ?? string.Empty).Trim();
        if (baseId.Length == 0 || n <= 1)
        {
            return baseId;
        }

        var rng = (pageRange ?? string.Empty).Trim();
        if (rng.Length > 0)
        {
            var hash = Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(rng)))
                .ToLowerInvariant()[..8];
            return $"{baseId}_nup{n}_r{hash}";
        }

        return $"{baseId}_nup{n}";
    }

    /// <summary>下拉/日志文案：“每版打印 N 页”（N 归一后）。</summary>
    public static string NupLabel(int n) => $"每版打印 {NormalizePagesPerSheet(n)} 页";

    private static int? TruncateToInt(double value)
    {
        if (double.IsNaN(value) || double.IsInfinity(value))
        {
            return null;
        }

        var truncated = Math.Truncate(value);
        if (truncated < int.MinValue || truncated > int.MaxValue)
        {
            return null;
        }

        return (int)truncated;
    }

    private static int? TruncateToInt(decimal value)
    {
        var truncated = decimal.Truncate(value);
        if (truncated < int.MinValue || truncated > int.MaxValue)
        {
            return null;
        }

        return (int)truncated;
    }

    private static string GetExtension(string s)
    {
        var sep = Math.Max(s.LastIndexOf('/'), s.LastIndexOf('\\'));
        var dot = s.LastIndexOf('.');
        if (dot <= sep)
        {
            return string.Empty;
        }

        // Python os.path.splitext：基名以点开头且点前无其它字符时不算扩展名（如 dir/.pdf）。
        var i = sep + 1;
        while (i < dot && s[i] == '.')
        {
            i++;
        }

        return i == dot ? string.Empty : s[dot..];
    }
}
