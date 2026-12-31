using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Hn.Core.Presentation;

/// <summary>
/// 演示文稿打印版式选项。字段/默认值对齐 Python ppt_printer.DEFAULT_PRINT_OPTIONS：
/// 默认「每页 1 张幻灯片」，讲义默认每页 4 张、水平顺序、自动方向、不加框、不打隐藏页。
/// </summary>
public sealed record PptLayoutOptions
{
    public string Layout { get; init; } = "slides";
    public int SlidesPerPage { get; init; } = 4;
    public string HandoutOrder { get; init; } = "horizontal";
    public string HandoutOrientation { get; init; } = "auto";
    public bool FrameSlides { get; init; }
    public bool PrintHidden { get; init; }

    public static PptLayoutOptions Default { get; } = new();
}

/// <summary>
/// 演示文稿（.ppt/.pptx/.dps/.odp）版式纯模型：归一化、稀疏有效键、选项签名、缓存 key、描述。
/// 对齐 Python <c>ppt_printer.normalize_print_options / _effective_options / options_signature /
/// cache_key / describe_print_options / is_ppt / engine_label</c>。
/// </summary>
public static class PptOptions
{
    public const string LayoutSlides = "slides";
    public const string LayoutHandouts = "handouts";
    public const string LayoutNotes = "notes";
    public const string LayoutOutline = "outline";
    public const string Slides = LayoutSlides;
    public const string Handouts = LayoutHandouts;
    public const string Notes = LayoutNotes;
    public const string Outline = LayoutOutline;

    public const string OrderHorizontal = "horizontal";
    public const string OrderVertical = "vertical";

    public const string OrientationAuto = "auto";
    public const string OrientationPortrait = "portrait";
    public const string OrientationLandscape = "landscape";

    public const string EnginePowerPoint = "powerpoint";
    public const string EngineWps = "wps";
    public const string EngineLibreOffice = "libreoffice";

    public static readonly IReadOnlyList<string> Layouts = new[]
    {
        LayoutSlides, LayoutHandouts, LayoutNotes, LayoutOutline,
    };

    public static readonly IReadOnlyList<int> SlidesPerPageChoices = new[] { 1, 2, 3, 4, 6, 9 };

    public static readonly IReadOnlyList<string> HandoutOrders = new[]
    {
        OrderHorizontal, OrderVertical,
    };

    public static readonly IReadOnlyList<string> HandoutOrientations = new[]
    {
        OrientationAuto, OrientationPortrait, OrientationLandscape,
    };

    private static readonly IReadOnlyDictionary<string, string> LayoutLabels =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [LayoutSlides] = "幻灯片（每页 1 张）",
            [LayoutHandouts] = "讲义（每页多张）",
            [LayoutNotes] = "备注页",
            [LayoutOutline] = "大纲",
        };

    private static readonly IReadOnlyDictionary<string, string> EngineLabels =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [EnginePowerPoint] = "Microsoft PowerPoint",
            [EngineWps] = "WPS 演示",
            [EngineLibreOffice] = "LibreOffice",
        };

    private static readonly IReadOnlyDictionary<string, string> CacheTags =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [EnginePowerPoint] = "pp",
            [EngineWps] = "wps",
            [EngineLibreOffice] = "lo",
        };

    private static readonly JsonSerializerOptions SignatureJsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>把（可能残缺/手改坏的）选项归一成完整一份；null → 默认值。</summary>
    public static PptLayoutOptions Normalize(PptLayoutOptions? value)
    {
        if (value is null)
        {
            return PptLayoutOptions.Default;
        }

        var layout = (value.Layout ?? string.Empty).Trim().ToLowerInvariant();
        if (!Layouts.Contains(layout, StringComparer.Ordinal))
        {
            layout = LayoutSlides;
        }

        var slidesPerPage = SlidesPerPageChoices.Contains(value.SlidesPerPage)
            ? value.SlidesPerPage
            : PptLayoutOptions.Default.SlidesPerPage;

        var order = (value.HandoutOrder ?? string.Empty).Trim().ToLowerInvariant();
        if (!HandoutOrders.Contains(order, StringComparer.Ordinal))
        {
            order = OrderHorizontal;
        }

        var orientation = (value.HandoutOrientation ?? string.Empty).Trim().ToLowerInvariant();
        if (!HandoutOrientations.Contains(orientation, StringComparer.Ordinal))
        {
            orientation = OrientationAuto;
        }

        return new PptLayoutOptions
        {
            Layout = layout,
            SlidesPerPage = slidesPerPage,
            HandoutOrder = order,
            HandoutOrientation = orientation,
            FrameSlides = value.FrameSlides,
            PrintHidden = value.PrintHidden,
        };
    }

    /// <summary>6 个 snake_case 键的完整对象（顺序与 Python DEFAULT_PRINT_OPTIONS 一致）。</summary>
    public static JsonObject ToJson(PptLayoutOptions value)
    {
        var norm = Normalize(value);
        return new JsonObject
        {
            ["layout"] = norm.Layout,
            ["slides_per_page"] = norm.SlidesPerPage,
            ["handout_order"] = norm.HandoutOrder,
            ["handout_orientation"] = norm.HandoutOrientation,
            ["frame_slides"] = norm.FrameSlides,
            ["print_hidden"] = norm.PrintHidden,
        };
    }

    /// <summary>某套版式真正用到的稀疏键（对齐 Python _effective_options）。</summary>
    public static JsonObject ToEffectiveJson(PptLayoutOptions? value)
    {
        var norm = Normalize(value);
        var outObj = new JsonObject
        {
            ["layout"] = norm.Layout,
        };

        if (norm.Layout == LayoutHandouts)
        {
            outObj["slides_per_page"] = norm.SlidesPerPage;
            outObj["handout_order"] = norm.HandoutOrder;
        }

        if (norm.Layout is LayoutHandouts or LayoutNotes or LayoutOutline
            && norm.HandoutOrientation is OrientationPortrait or OrientationLandscape)
        {
            outObj["handout_orientation"] = norm.HandoutOrientation;
        }

        if (norm.Layout is LayoutSlides or LayoutHandouts or LayoutNotes)
        {
            outObj["frame_slides"] = norm.FrameSlides;
            outObj["print_hidden"] = norm.PrintHidden;
        }

        return outObj;
    }

    /// <summary>null 或空对象 → null；否则容错归一成完整一套（未知键忽略、坏值回退默认）。</summary>
    public static PptLayoutOptions? FromJson(JsonObject? obj)
    {
        if (obj is null || obj.Count == 0)
        {
            return null;
        }

        return NormalizeFromObject(obj);
    }

    /// <summary>空/空白 → 默认值；非法 JSON / 非对象 → 默认值；对象 → 容错归一。</summary>
    public static PptLayoutOptions FromJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return PptLayoutOptions.Default;
        }

        try
        {
            var node = JsonNode.Parse(json);
            if (node is JsonObject obj && obj.Count > 0)
            {
                return NormalizeFromObject(obj);
            }
        }
        catch (JsonException)
        {
            // 容错：坏 JSON 按默认口径。
        }

        return PptLayoutOptions.Default;
    }

    /// <summary>
    /// 选项签名：有效键按 key 排序、无空格、UTF-8 MD5 前 8 位小写；
    /// None / {} / 默认全量（有效键与默认一致）→ 空串。
    /// </summary>
    public static string Signature(PptLayoutOptions? options)
    {
        var effective = ToEffectiveJson(options);
        var baseline = ToEffectiveJson(null);
        if (JsonNode.DeepEquals(effective, baseline))
        {
            return string.Empty;
        }

        var sorted = new JsonObject();
        foreach (var pair in effective.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            sorted[pair.Key] = pair.Value?.DeepClone();
        }

        var payload = sorted.ToJsonString(SignatureJsonOptions);
        var hash = MD5.HashData(Encoding.UTF8.GetBytes(payload));
        return Convert.ToHexString(hash).ToLowerInvariant()[..8];
    }

    /// <summary>
    /// 演示文稿缓存 key：<c>{md5}[_方向]_ppt{pp|wps|lo}[_o{sig}]</c>。
    /// md5 空白/空串 → ""；未知引擎不追加 tag；默认选项不带 _o 后缀。
    /// </summary>
    public static string CacheKey(string sourceMd5, string imageOrientation, string engine, PptLayoutOptions? options)
    {
        var md5 = (sourceMd5 ?? string.Empty).Trim();
        if (md5.Length == 0)
        {
            return string.Empty;
        }

        var baseKey = md5;
        if (imageOrientation is OrientationLandscape or OrientationPortrait)
        {
            baseKey = $"{baseKey}_{imageOrientation}";
        }

        if (CacheTags.TryGetValue(engine ?? string.Empty, out var tag))
        {
            baseKey = $"{baseKey}_ppt{tag}";
        }

        var sig = Signature(options);
        return sig.Length > 0 ? $"{baseKey}_o{sig}" : baseKey;
    }

    /// <summary>日志用一行人话，对齐 Python describe_print_options。</summary>
    public static string Describe(PptLayoutOptions? options)
    {
        if (options is null)
        {
            return "默认（每页 1 张幻灯片）";
        }

        var norm = Normalize(options);
        var parts = new List<string>
        {
            LayoutLabels.TryGetValue(norm.Layout, out var label) ? label : norm.Layout,
        };

        if (norm.Layout == LayoutHandouts)
        {
            parts.Add($"每页 {norm.SlidesPerPage} 张");
            parts.Add(norm.HandoutOrder == OrderHorizontal ? "水平" : "垂直");
        }

        if (norm.Layout is LayoutHandouts or LayoutNotes or LayoutOutline
            && norm.HandoutOrientation is OrientationPortrait or OrientationLandscape)
        {
            parts.Add(norm.HandoutOrientation == OrientationPortrait ? "纵向" : "横向");
        }

        if (norm.Layout is LayoutSlides or LayoutHandouts or LayoutNotes)
        {
            if (norm.FrameSlides)
            {
                parts.Add("幻灯片加框");
            }

            if (norm.PrintHidden)
            {
                parts.Add("打印隐藏幻灯片");
            }
        }

        return string.Join(" / ", parts);
    }

    /// <summary>演示文稿扩展名：.ppt .pptx .dps .odp（大小写不敏感；也接受裸扩展名）。</summary>
    public static bool IsPresentation(string? pathOrExt)
    {
        var ext = ExtractExtension(pathOrExt);
        return ext is ".ppt" or ".pptx" or ".dps" or ".odp";
    }

    /// <summary>引擎标签；未知引擎原样返回（对齐 Python engine_label）。</summary>
    public static string EngineLabel(string? engine)
    {
        var key = engine ?? string.Empty;
        return EngineLabels.TryGetValue(key, out var label) ? label : key;
    }

    private static string ExtractExtension(string? pathOrExt)
    {
        var s = (pathOrExt ?? string.Empty).Trim();
        if (s.Length == 0)
        {
            return string.Empty;
        }

        // Python ext_of：裸扩展名（只有一个点且以点开头）直接小写返回；
        // 否则取最后一个路径分隔符之后的最后一个点。
        if (s.StartsWith('.') && s.Count(c => c == '.') == 1)
        {
            return s.ToLowerInvariant();
        }

        var sep = Math.Max(s.LastIndexOf('/'), s.LastIndexOf('\\'));
        var dot = s.LastIndexOf('.');
        if (dot <= sep || dot < 0)
        {
            return string.Empty;
        }

        return s[dot..].ToLowerInvariant();
    }

    private static PptLayoutOptions NormalizeFromObject(JsonObject raw)
    {
        var d = PptLayoutOptions.Default;

        var layout = ChoiceFromOr(raw, "layout", d.Layout);
        var slidesPerPage = IntChoiceFrom(raw, "slides_per_page", d.SlidesPerPage);
        var order = ChoiceFromOr(raw, "handout_order", d.HandoutOrder);
        var orientation = ChoiceFromOr(raw, "handout_orientation", d.HandoutOrientation);
        var frame = CoerceBool(Get(raw, "frame_slides"), d.FrameSlides);
        var hidden = CoerceBool(Get(raw, "print_hidden"), d.PrintHidden);

        return new PptLayoutOptions
        {
            Layout = layout,
            SlidesPerPage = slidesPerPage,
            HandoutOrder = order,
            HandoutOrientation = orientation,
            FrameSlides = frame,
            PrintHidden = hidden,
        };
    }

    private static JsonNode? Get(JsonObject raw, string key) =>
        raw.TryGetPropertyValue(key, out var node) ? node : null;

    /// <summary>Python: str(raw.get(key) or default).strip().lower() 后查白名单，否则 default。</summary>
    private static string ChoiceFromOr(JsonObject raw, string key, string fallback)
    {
        var node = Get(raw, key);
        string text;
        if (!IsPyTruthy(node))
        {
            text = fallback;
        }
        else
        {
            text = PyString(node).Trim().ToLowerInvariant();
        }

        var choices = key switch
        {
            "layout" => Layouts,
            "handout_order" => HandoutOrders,
            "handout_orientation" => HandoutOrientations,
            _ => Layouts,
        };
        return choices.Contains(text, StringComparer.Ordinal) ? text : fallback;
    }

    /// <summary>Python: try int(raw.get(key, default)) except → -1，再查 1/2/3/4/6/9。</summary>
    private static int IntChoiceFrom(JsonObject raw, string key, int fallback)
    {
        if (!raw.TryGetPropertyValue(key, out var node))
        {
            return fallback;
        }

        if (!TryPythonInt(node, out var value) || !SlidesPerPageChoices.Contains(value))
        {
            return fallback;
        }

        return value;
    }

    private static bool PythonTruthyNode(JsonNode? node)
    {
        if (node is null)
        {
            return false;
        }

        if (node is JsonObject obj)
        {
            return obj.Count > 0;
        }

        if (node is JsonArray arr)
        {
            return arr.Count > 0;
        }

        if (node is JsonValue value)
        {
            if (value.TryGetValue<bool>(out var flag))
            {
                return flag;
            }

            if (value.TryGetValue<string>(out var text))
            {
                return text.Length > 0;
            }

            if (value.TryGetValue<int>(out var i))
            {
                return i != 0;
            }

            if (value.TryGetValue<long>(out var l))
            {
                return l != 0;
            }

            if (value.TryGetValue<decimal>(out var dec))
            {
                return dec != 0m;
            }

            if (value.TryGetValue<double>(out var d))
            {
                return d != 0.0;
            }
        }

        return true;
    }

    private static bool IsPyTruthy(JsonNode? node) => PythonTruthyNode(node);

    private static string PyString(JsonNode? node)
    {
        if (node is null)
        {
            return "None";
        }

        if (node is JsonValue value)
        {
            if (value.TryGetValue<string>(out var text))
            {
                return text;
            }

            if (value.TryGetValue<bool>(out var flag))
            {
                return flag ? "True" : "False";
            }

            if (value.TryGetValue<int>(out var i))
            {
                return i.ToString(CultureInfo.InvariantCulture);
            }

            if (value.TryGetValue<long>(out var l))
            {
                return l.ToString(CultureInfo.InvariantCulture);
            }

            if (value.TryGetValue<decimal>(out var dec))
            {
                return dec.ToString(CultureInfo.InvariantCulture);
            }

            if (value.TryGetValue<double>(out var d))
            {
                return d.ToString(CultureInfo.InvariantCulture);
            }
        }

        return node.ToJsonString();
    }

    private static bool TryPythonInt(JsonNode? node, out int value)
    {
        value = 0;
        if (node is not JsonValue v)
        {
            return false;
        }

        if (v.TryGetValue<bool>(out var flag))
        {
            value = flag ? 1 : 0;
            return true;
        }

        if (v.TryGetValue<int>(out var i))
        {
            value = i;
            return true;
        }

        if (v.TryGetValue<long>(out var l))
        {
            if (l < int.MinValue || l > int.MaxValue)
            {
                return false;
            }

            value = (int)l;
            return true;
        }

        if (v.TryGetValue<decimal>(out var dec))
        {
            var truncated = decimal.Truncate(dec);
            if (truncated < int.MinValue || truncated > int.MaxValue)
            {
                return false;
            }

            value = (int)truncated;
            return true;
        }

        if (v.TryGetValue<double>(out var d))
        {
            if (double.IsNaN(d) || double.IsInfinity(d))
            {
                return false;
            }

            var truncated = Math.Truncate(d);
            if (truncated < int.MinValue || truncated > int.MaxValue)
            {
                return false;
            }

            value = (int)truncated;
            return true;
        }

        if (v.TryGetValue<string>(out var text))
        {
            var trimmed = text.Trim();
            if (trimmed.Length == 0)
            {
                return false;
            }

            return int.TryParse(trimmed, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value);
        }

        return false;
    }

    /// <summary>Python _coerce_bool：bool / 数值真值 / 字符串 1,true,yes,on,是 / 0,false,no,off,否,""；其余 → default。</summary>
    private static bool CoerceBool(JsonNode? node, bool defaultValue)
    {
        if (node is not JsonValue value)
        {
            return defaultValue;
        }

        if (value.TryGetValue<bool>(out var flag))
        {
            return flag;
        }

        if (value.TryGetValue<int>(out var i))
        {
            return i != 0;
        }

        if (value.TryGetValue<long>(out var l))
        {
            return l != 0;
        }

        if (value.TryGetValue<decimal>(out var dec))
        {
            return dec != 0m;
        }

        if (value.TryGetValue<double>(out var d))
        {
            return d != 0.0;
        }

        if (value.TryGetValue<string>(out var text))
        {
            var raw = text.Trim().ToLowerInvariant();
            if (raw is "1" or "true" or "yes" or "on" or "是")
            {
                return true;
            }

            if (raw is "0" or "false" or "no" or "off" or "否" or "")
            {
                return false;
            }
        }

        return defaultValue;
    }
}
