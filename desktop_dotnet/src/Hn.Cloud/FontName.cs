using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Hn.Cloud;

/// <summary>
/// 云字体库比较用字体名归一（对齐 Python font_check/font_cloud 的 _clean/_norm/_ps_variants/_candidates/split_family_list）：
///   · _clean：去 NUL、trim、去 PDF 子集前缀 `XXXXXX+`；
///   · Key：NFKC 折叠全角 → clean → 小写 → 去空格/全角空格/@/Tab → 中文内置别名归一；
///   · PsVariants：PostScript 名去厂商后缀（psmt/mt/ps）与样式尾缀，展开字重/斜体候选；
///   · Candidates：自身 + PS 变体 + 去掉样式尾缀（_STYLE_TAILS）去重；
///   · SplitFamilyList：按 ; / ； 拆分并去重（保留原大小写，空跳过）。
/// 服务端把 key 当不透明字符串存；客户端必需 NFKC/别名一致，否则同一字体永远匹配不上。
/// </summary>
public static class FontName
{
    private static readonly string[] StyleTails = { "extralight", "ultralight", "semibold", "demibold", "extrabold", "light", "bold", "medium", "black", "heavy", "thin", "italic", "oblique", "regular" };
    private static readonly string[] PsVendor = { "psmt", "mt", "ps" };
    private static readonly string[] PsStyleWords = { "bolditalic", "boldoblique", "italic", "oblique", "bold", "regular" };
    private static readonly Regex SubsetPrefix = new(@"^[A-Z]{6}\+", RegexOptions.Compiled);
    private static readonly Regex FamilySeparator = new("[;；]", RegexOptions.Compiled);
    private static readonly Dictionary<string, string> Alias = new(StringComparer.Ordinal)
    {
        ["simsun"] = "宋体", ["宋体"] = "宋体",
        ["nsimsun"] = "新宋体", ["新宋体"] = "新宋体",
        ["simhei"] = "黑体", ["黑体"] = "黑体",
        ["kaiti"] = "楷体", ["楷体"] = "楷体", ["kaiti_gb2312"] = "楷体", ["楷体_gb2312"] = "楷体",
        ["fangsong"] = "仿宋", ["仿宋"] = "仿宋", ["fangsong_gb2312"] = "仿宋", ["仿宋_gb2312"] = "仿宋",
        ["microsoftyahei"] = "微软雅黑", ["微软雅黑"] = "微软雅黑",
        ["microsoftyaheiui"] = "微软雅黑ui", ["微软雅黑ui"] = "微软雅黑ui",
        ["simli"] = "隶书", ["隶书"] = "隶书",
        ["simyou"] = "幼圆", ["幼圆"] = "幼圆",
        ["stxihei"] = "华文细黑", ["华文细黑"] = "华文细黑",
        ["stsong"] = "华文宋体", ["华文宋体"] = "华文宋体",
        ["stkaiti"] = "华文楷体", ["华文楷体"] = "华文楷体",
        ["stfangso"] = "华文仿宋", ["华文仿宋"] = "华文仿宋",
        ["stzhongsong"] = "华文中宋", ["华文中宋"] = "华文中宋",
        ["stxingka"] = "华文行楷", ["华文行楷"] = "华文行楷",
        ["stliti"] = "华文隶书", ["华文隶书"] = "华文隶书",
        ["sthupo"] = "华文琥珀", ["华文琥珀"] = "华文琥珀",
        ["dengxian"] = "等线", ["等线"] = "等线",
        ["dengxianlight"] = "等线light", ["等线light"] = "等线light",
    };

    public static string Clean(string? name)
    {
        var text = (name ?? "").Replace("\0", "").Trim();
        text = SubsetPrefix.Replace(text, "");
        return text.Trim();
    }

    /// <summary>比较 key：先 NFKC 折叠全角，再 clean/lower/去空格全角空格@Tab/中文别名归一。</summary>
    public static string Key(string? name)
    {
        var nfkc = (name ?? "").Normalize(NormalizationForm.FormKC);
        var clean = Clean(nfkc).ToLowerInvariant();
        var builder = new StringBuilder(clean.Length);
        foreach (var ch in clean)
        {
            if (ch is ' ' or '\u3000' or '@' or '\t') continue;
            builder.Append(ch);
        }

        var key = builder.ToString();
        return Alias.TryGetValue(key, out var alias) ? alias : key;
    }

    public static IReadOnlyList<string> SplitFamilyList(string? name)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var part in FamilySeparator.Split(Clean(name)))
        {
            var trimmed = part.Trim();
            var key = Key(trimmed);
            if (key.Length == 0 || !seen.Add(key)) continue;
            result.Add(trimmed);
        }

        return result;
    }

    /// <summary>PostScript 名 → 系统字族名候选（不含 key 自身；已去空；_ps_variants 同口径）。</summary>
    public static IReadOnlyList<string> PsVariants(string? rawKey)
    {
        var key = Key(rawKey);
        if (key.Length == 0) return Array.Empty<string>();
        var parts = key.Split('-', 2);
        var head = parts[0];
        var style = parts.Length > 1 ? parts[1] : "";
        var output = new List<string>();
        foreach (var suffix in PsVendor)
        {
            if (head.EndsWith(suffix, StringComparison.Ordinal) && head.Length > suffix.Length + 1)
            {
                output.Add(head[..^suffix.Length]);
                break;
            }
        }

        output.Add(head);
        foreach (var suffix in PsVendor)
        {
            if (style.EndsWith(suffix, StringComparison.Ordinal) && style.Length > suffix.Length)
            {
                style = style[..^suffix.Length];
                break;
            }
        }

        var words = new List<string>();
        foreach (var word in PsStyleWords)
        {
            if (style.EndsWith(word, StringComparison.Ordinal) && style.Length > word.Length)
            {
                words.Add(word);
                style = style[..^word.Length];
                break;
            }
        }

        if (style.EndsWith("bold", StringComparison.Ordinal) || style.EndsWith("italic", StringComparison.Ordinal))
        {
            words.Add(style);
            style = "";
        }

        if (style.Length > 0) output.Add(head + style);
        if (words.Count > 0)
        {
            foreach (var @base in output.ToList())
            {
                foreach (var word in words) output.Add(@base + word);
                output.Add(@base + string.Concat(words));
            }
        }

        var extra = new List<string>();
        foreach (var candidate in output.ToList())
        {
            var tokens = candidate.Split(' ');
            if (tokens.Length == 0) continue;
            var stripped = StripVendor(tokens[0]);
            if (stripped.Length > 0 && stripped != tokens[0])
            {
                extra.Add((stripped + " " + string.Join(" ", tokens.Skip(1))).Trim());
            }
        }

        output.AddRange(extra);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<string>();
        foreach (var candidate in output)
        {
            var trimmed = candidate.Trim();
            if (trimmed.Length == 0 || trimmed == key || !seen.Add(trimmed)) continue;
            result.Add(trimmed);
        }

        return result;
    }

    private static string StripVendor(string word)
    {
        foreach (var suffix in PsVendor)
        {
            if (word.EndsWith(suffix, StringComparison.Ordinal) && word.Length > suffix.Length + 1)
            {
                return word[..^suffix.Length];
            }
        }

        return word;
    }

    private static IEnumerable<string> StripStyle(string key)
    {
        foreach (var tail in StyleTails)
        {
            if (key.EndsWith(tail, StringComparison.Ordinal) && key.Length > tail.Length + 1)
            {
                yield return key[..^tail.Length];
            }
        }
    }

    /// <summary>一个 key 的候选（自身、PS 变体的 Key、再去掉样式尾缀）去重后返回。</summary>
    public static IReadOnlyList<string> Candidates(string? rawKey)
    {
        var key = Key(rawKey);
        if (key.Length == 0) return Array.Empty<string>();
        var output = new List<string> { key };
        foreach (var variant in PsVariants(key))
        {
            output.Add(Key(variant));
        }

        foreach (var candidate in output.ToList())
        {
            output.AddRange(StripStyle(candidate));
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<string>();
        foreach (var candidate in output)
        {
            var trimmed = (candidate ?? "").Trim();
            if (trimmed.Length == 0 || !seen.Add(trimmed)) continue;
            result.Add(trimmed);
        }

        return result;
    }
}
