using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Hn.Cloud;

public sealed record CloudFontMatch(
    string Raw,
    string Key,
    string Status,
    JsonObject? Font,
    bool Installable,
    string Reason);

/// <summary>
/// 云字体库缺失名匹配（对齐 Python font_cloud.FontCloud.match_names，纯函数不触网）：
///   · 输入本机缺的字体名，按 FontName.Key 归一、按 key 去重、保持传入顺序；
///   · 别名地图 = 每个字体 aliases（数组或 JSON 字符串）+ family/full_name/ps_name；
///     同一 key 命中多个字体时按状态优先级 available &gt; subset &gt; mismatch &gt; 其它；
///   · 对每个名字依次尝试 FontName.Candidates（自身/PS 变体/去字重尾缀），挑优先级最高的字体；
///   · 未命中别名时看 catalog.wants[key]：available+font_id 回查字体；exempt→exempt；unfixable→unfixable；
///   · 仍无 → missing（wants 中已有此 key 时提示“已上报”，否则“云端还没有”）；
///   · subset/mismatch/exempt/unfixable 永远 installable=false；ok 视同 available。
/// </summary>
public static class CloudFontMatcher
{
    public const string Available = "available";
    public const string Subset = "subset";
    public const string Mismatch = "mismatch";
    public const string Missing = "missing";
    public const string Exempt = "exempt";
    public const string Unfixable = "unfixable";

    private static int Rank(string? status) => (status ?? "") switch
    {
        Available => 0,
        Subset => 1,
        Mismatch => 2,
        _ => 3,
    };

    private static string? StringOf(JsonNode? node)
    {
        if (node is JsonValue value && value.TryGetValue<string>(out var text)) return text;
        return null;
    }

    private static int? IntOf(JsonNode? node)
    {
        if (node is not JsonValue value) return null;
        if (value.TryGetValue<int>(out var i)) return i;
        if (value.TryGetValue<long>(out var l) && l is >= int.MinValue and <= int.MaxValue) return (int)l;
        return null;
    }

    private static IEnumerable<string> AliasList(JsonObject font)
    {
        var node = font["aliases"];
        if (node is JsonArray array)
        {
            foreach (var item in array)
            {
                var text = StringOf(item);
                if (!string.IsNullOrWhiteSpace(text)) yield return text;
            }

            yield break;
        }

        var raw = StringOf(node);
        if (string.IsNullOrWhiteSpace(raw)) yield break;
        JsonArray? parsed = null;
        try { parsed = JsonNode.Parse(raw) as JsonArray; } catch (JsonException) { }
        if (parsed is null) yield break;
        foreach (var item in parsed)
        {
            var text = StringOf(item);
            if (!string.IsNullOrWhiteSpace(text)) yield return text;
        }
    }

    public static IReadOnlyList<CloudFontMatch> Match(IEnumerable<string?>? names, JsonObject? catalog)
    {
        var fonts = new List<JsonObject>();
        var byId = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        var wants = new Dictionary<string, JsonObject>(StringComparer.Ordinal);

        if (catalog?["fonts"] is JsonArray fontArray)
        {
            foreach (var node in fontArray)
            {
                if (node is not JsonObject font) continue;
                var id = StringOf(font["id"]) ?? "";
                fonts.Add(font);
                if (id.Length > 0) byId[id] = font;
            }
        }

        if (catalog?["wants"] is JsonArray wantArray)
        {
            foreach (var node in wantArray)
            {
                if (node is not JsonObject want) continue;
                var key = StringOf(want["key"]) ?? "";
                if (key.Length > 0) wants[key] = want;
            }
        }

        var aliasMap = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        foreach (var font in fonts)
        {
            var namesForFont = AliasList(font).ToList();
            foreach (var field in new[] { "family", "full_name", "ps_name" })
            {
                var text = StringOf(font[field]);
                if (!string.IsNullOrWhiteSpace(text)) namesForFont.Add(text);
            }

            foreach (var alias in namesForFont)
            {
                var k = FontName.Key(alias);
                if (k.Length == 0) continue;
                if (!aliasMap.TryGetValue(k, out var old) || Rank(StringOf(font["status"])) < Rank(StringOf(old["status"])))
                {
                    aliasMap[k] = font;
                }
            }
        }

        var output = new List<CloudFontMatch>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var rawItem in names ?? Array.Empty<string?>())
        {
            var raw = (rawItem ?? "").Trim();
            var k0 = FontName.Key(raw);
            if (k0.Length == 0 || !seen.Add(k0)) continue;

            JsonObject? hit = null;
            foreach (var candidate in FontName.Candidates(k0))
            {
                if (aliasMap.TryGetValue(candidate, out var font)
                    && (hit is null || Rank(StringOf(font["status"])) < Rank(StringOf(hit["status"]))))
                {
                    hit = font;
                }
            }

            if (hit is null && wants.TryGetValue(k0, out var want))
            {
                var status = StringOf(want["status"]) ?? "";
                var fontId = StringOf(want["font_id"]) ?? "";
                if (status == Available && fontId.Length > 0 && byId.TryGetValue(fontId, out var byWantId))
                {
                    hit = byWantId;
                }
                else if (status == Exempt)
                {
                    output.Add(new CloudFontMatch(raw, k0, Exempt, null, false, "Word 云字体，不需要安装"));
                    continue;
                }
                else if (status == Unfixable)
                {
                    output.Add(new CloudFontMatch(raw, k0, Unfixable, null, false, "云端标记为无法修复"));
                    continue;
                }
            }

            if (hit is null)
            {
                var reason = wants.ContainsKey(k0) ? "云端还没有，已上报（等别的设备装上）" : "云端还没有";
                output.Add(new CloudFontMatch(raw, k0, Missing, null, false, reason));
                continue;
            }

            var hitStatus = StringOf(hit["status"]) ?? "ok";
            if (hitStatus is Available or "ok")
            {
                output.Add(new CloudFontMatch(raw, k0, Available, hit, true, "名字对得上，可一键安装"));
            }
            else if (hitStatus == Subset)
            {
                var glyphs = IntOf(hit["glyphs"]) ?? 0;
                var reason = glyphs > 0
                    ? $"只有 {glyphs.ToString(CultureInfo.InvariantCulture)} 个字形（从 PDF 抽的子集），装了可能仍缺字"
                    : "只有子集，装了可能仍缺字";
                output.Add(new CloudFontMatch(raw, k0, Subset, hit, false, reason));
            }
            else
            {
                var family = StringOf(hit["family"]);
                if (string.IsNullOrEmpty(family)) family = "别的字体";
                output.Add(new CloudFontMatch(raw, k0, Mismatch, hit, false, $"名字对不上（实为 {family}），装上也救不了"));
            }
        }

        return output;
    }
}
