using System.Text.Json;
using System.Text.Json.Nodes;
using Hn.Core.Presentation;

namespace Hn.Persistence;

/// <summary>
/// 演示文稿版式在「全局默认任务参数（ppt_* 键）」与「任务级覆盖（ppt_options 引擎键）」之间的解析。
/// 对齐 Python <c>printer_config._coerce_ppt_options / resolve_ppt_print_options /
/// task_options_to_ppt_options / resolve_office_layout_options</c>：
///   · 全局默认六项来自 <see cref="DefaultTaskOptions"/> 的 Ppt* 属性；
///   · 任务级覆盖为稀疏对象：只覆盖它显式写下的键，其余沿用全局默认；
///   · 全局与任务级都为空 → null（不传选项，走引擎默认/旧缓存 key）；
///   · 非空覆盖归一成完整六键（未知键丢弃、坏值回退默认），对应 _coerce_ppt_options。
/// </summary>
public static class PptTaskOptions
{
    /// <summary>引擎口径的六个键（顺序对齐 Python PPT_OPTION_KEYS）。</summary>
    public static readonly IReadOnlyList<string> Keys = new[]
    {
        "layout", "slides_per_page", "handout_order", "handout_orientation", "frame_slides", "print_hidden",
    };

    /// <summary>全局默认任务参数 → 引擎口径完整六键。</summary>
    public static JsonObject Defaults(DefaultTaskOptions defaults)
    {
        ArgumentNullException.ThrowIfNull(defaults);
        var options = new PptLayoutOptions
        {
            Layout = defaults.PptLayout,
            SlidesPerPage = defaults.PptSlidesPerPage,
            HandoutOrder = defaults.PptHandoutOrder,
            HandoutOrientation = defaults.PptHandoutOrientation,
            FrameSlides = defaults.PptFrameSlides,
            PrintHidden = defaults.PptPrintHidden,
        };
        return PptOptions.ToJson(options);
    }

    /// <summary>
    /// Python _coerce_ppt_options：null/空对象 → 空对象（= 跟随全局默认）；
    /// 非空 → 容错归一成完整六键（未知键丢弃、坏值回退内置默认）。
    /// </summary>
    public static JsonObject NormalizeOverrideJson(JsonObject? overrides)
    {
        if (overrides is null || overrides.Count == 0)
        {
            return new JsonObject();
        }

        // 对齐 Python _coerce_ppt_options → _normalize_ppt_engine_options：
        // 键映射成 ppt_* 后走 normalize_task_options（其布尔口径只认 bool/0/1，
        // 字符串 "yes" 回退默认 false），再映射回引擎六键。
        var mapped = new JsonObject();
        foreach (var key in Keys)
        {
            if (overrides.TryGetPropertyValue(key, out var node))
            {
                mapped["ppt_" + key] = node?.DeepClone();
            }
        }

        var normalized = DefaultTaskOptions.Normalize(mapped);
        return EngineJson(normalized);
    }

    /// <summary>字符串版 _coerce_ppt_options：空白/{} /非法 JSON/非对象 → 空对象。</summary>
    public static JsonObject NormalizeOverrideJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return new JsonObject();
        }

        try
        {
            return JsonNode.Parse(json) is JsonObject obj && obj.Count > 0
                ? NormalizeOverrideJson(obj)
                : new JsonObject();
        }
        catch (JsonException)
        {
            return new JsonObject();
        }
    }

    /// <summary>
    /// Python resolve_ppt_print_options：任务自身显式写下的键 &gt; 全局默认；两处都没配置 → null。
    /// </summary>
    public static JsonObject? Resolve(DefaultTaskOptions? defaults, JsonObject? overrides)
    {
        var hasOwn = overrides is not null && overrides.Count > 0;
        if (defaults is null && !hasOwn)
        {
            return null;
        }

        var merged = Defaults(defaults ?? DefaultTaskOptions.Default);
        if (hasOwn)
        {
            foreach (var key in Keys)
            {
                if (overrides!.TryGetPropertyValue(key, out var node))
                {
                    merged[key] = node?.DeepClone();
                }
            }
            return NormalizeOverrideJson(merged);
        }

        return merged;
    }

    /// <summary>
    /// 字符串版：perFileJson 为稀疏覆盖 JSON（空/空白/非法 → 无覆盖，不改变全局默认语义）。
    /// </summary>
    public static JsonObject? Resolve(DefaultTaskOptions? defaults, string? perFileJson)
    {
        return Resolve(defaults, ParseOverrides(perFileJson));
    }

    /// <summary>与 <see cref="Resolve(DefaultTaskOptions?, JsonObject?)"/> 同口径；两处都空返回 null。</summary>
    public static JsonObject? ResolveOrNull(DefaultTaskOptions? defaults, JsonObject? overrides)
    {
        return Resolve(defaults, overrides);
    }

    /// <summary>字符串版显式 None 语义入口。</summary>
    public static JsonObject? ResolveOrNull(DefaultTaskOptions? defaults, string? perFileJson)
    {
        return Resolve(defaults, perFileJson);
    }

    private static JsonObject? ParseOverrides(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            return JsonNode.Parse(json) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static JsonObject EngineJson(DefaultTaskOptions o) => new()
    {
        ["layout"] = o.PptLayout,
        ["slides_per_page"] = o.PptSlidesPerPage,
        ["handout_order"] = o.PptHandoutOrder,
        ["handout_orientation"] = o.PptHandoutOrientation,
        ["frame_slides"] = o.PptFrameSlides,
        ["print_hidden"] = o.PptPrintHidden,
    };
}

/// <summary>按扩展名判定 Office 版式类别（H-10 隔离：表格与演示文稿互不串用默认值）。</summary>
public static class PptLayoutScope
{
    private static readonly HashSet<string> SpreadsheetExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".xls", ".xlsx", ".et",
    };

    /// <summary>是否为演示文稿扩展名（委托 Hn.Core.Presentation.PptOptions.IsPresentation）。</summary>
    public static bool IsPresentation(string? pathOrExt) => PptOptions.IsPresentation(pathOrExt);

    /// <summary>是否为 Excel/WPS 表格扩展名（与 xlsx 既有口径一致）。</summary>
    public static bool IsSpreadsheet(string? pathOrExt)
    {
        var ext = Extension(pathOrExt);
        return SpreadsheetExts.Contains(ext);
    }

    /// <summary>是否为需要应用 PPT 版式解析的演示文稿。</summary>
    public static bool IsOfficePresentation(string? pathOrExt) => IsPresentation(pathOrExt);

    private static string Extension(string? pathOrExt)
    {
        var s = (pathOrExt ?? string.Empty).Trim();
        if (s.Length == 0)
        {
            return string.Empty;
        }

        if (s.StartsWith('.') && s.Count(c => c == '.') == 1)
        {
            return s.ToLowerInvariant();
        }

        var sep = Math.Max(s.LastIndexOf('/'), s.LastIndexOf('\\'));
        var dot = s.LastIndexOf('.');
        return dot > sep && dot >= 0 ? s[dot..].ToLowerInvariant() : string.Empty;
    }
}
