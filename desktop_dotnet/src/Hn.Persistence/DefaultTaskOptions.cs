using System.Globalization;
using System.Text.Json.Nodes;

namespace Hn.Persistence;

/// <summary>
/// W1 设置与数据：default_task_options（默认任务参数）的完整归一快照。
/// 口径逐项对齐 Python printer_config.DEFAULT_TASK_OPTIONS / normalize_task_options（默认任务参数只作用于
/// 表格/图片等转换默认值；是否“用户配置过”由原文档是否非空判断，见 PrinterConfig.task_options_customized）。
/// 本模型只读视图；写回经 DefaultTaskOptionsWriter（保留未知嵌套键）。
/// </summary>
public sealed record DefaultTaskOptions
{
    public const string DuplexOn = "on";
    public const string DuplexOff = "off";
    public const string OrientationPortrait = "portrait";
    public const string OrientationLandscape = "landscape";
    public const string FitCols = "cols";
    public const string FitNone = "none";
    public const string FitSheet = "sheet";
    public const string FitRows = "rows";
    public const string RangeActive = "active";
    public const string RangeWorkbook = "workbook";
    public const string RangeIgnoreArea = "ignore_area";
    public const string RangeSelection = "selection";
    public const string MdEngineAuto = "auto";

    public required string Duplex { get; init; }
    public required string DuplexMode { get; init; }
    public required string Paper { get; init; }
    public required string Orientation { get; init; }
    public required double MarginTopCm { get; init; }
    public required double MarginBottomCm { get; init; }
    public required double MarginLeftCm { get; init; }
    public required double MarginRightCm { get; init; }
    public required double HeaderCm { get; init; }
    public required double FooterCm { get; init; }
    public required bool CenterH { get; init; }
    public required bool CenterV { get; init; }
    public required string Fit { get; init; }
    public required int Scale { get; init; }
    public required string PrintRange { get; init; }
    public required string Selection { get; init; }
    public required string Worksheet { get; init; }
    public required int Dpi { get; init; }
    public required string ImageOrientation { get; init; }
    public required bool BlankTail { get; init; }
    public required bool SimplexEnabled { get; init; }
    public required string SimplexPages { get; init; }
    public required string MdEngine { get; init; }

    /// <summary>与 Python DEFAULT_TASK_OPTIONS 相同的 23 个默认值。</summary>
    public static DefaultTaskOptions Default { get; } = new()
    {
        Duplex = DuplexOn,
        DuplexMode = "",
        Paper = PrintConfigSettings.DefaultPaperSize,
        Orientation = OrientationPortrait,
        MarginTopCm = 1.0,
        MarginBottomCm = 1.0,
        MarginLeftCm = 1.0,
        MarginRightCm = 1.0,
        HeaderCm = 0.0,
        FooterCm = 0.0,
        CenterH = true,
        CenterV = false,
        Fit = FitCols,
        Scale = 100,
        PrintRange = RangeActive,
        Selection = "",
        Worksheet = "",
        Dpi = 0,
        ImageOrientation = "auto",
        BlankTail = true,
        SimplexEnabled = false,
        SimplexPages = "",
        MdEngine = MdEngineAuto,
    };

    /// <summary>从保真文档读取 default_task_options 并归一；缺失/非对象 → 完整默认值；不改文档。</summary>
    public static DefaultTaskOptions Read(PrintConfigDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        var raw = document.Root.TryGetPropertyValue("default_task_options", out var node) && node is JsonObject obj
            ? obj
            : null;
        return Normalize(raw);
    }

    /// <summary>把（可能残缺/被手改坏的）默认任务参数字典归一成完整一份并夹住取值范围（等价 Python normalize_task_options）。</summary>
    public static DefaultTaskOptions Normalize(JsonObject? src)
    {
        var d = Default;
        if (src is null)
        {
            return d;
        }

        return new DefaultTaskOptions
        {
            Duplex = Choice(src, "duplex", new[] { DuplexOn, DuplexOff }, d.Duplex),
            DuplexMode = Choice(src, "duplex_mode", new[] { "long-edge", "short-edge" }, d.DuplexMode),
            Paper = PrintConfigNormalizer.NormalizePaperSize(Node(src, "paper")),
            Orientation = Choice(src, "orientation", new[] { OrientationPortrait, OrientationLandscape }, d.Orientation),
            MarginTopCm = CoerceNum(src, "margin_top_cm", d.MarginTopCm, 0.0, 20.0),
            MarginBottomCm = CoerceNum(src, "margin_bottom_cm", d.MarginBottomCm, 0.0, 20.0),
            MarginLeftCm = CoerceNum(src, "margin_left_cm", d.MarginLeftCm, 0.0, 20.0),
            MarginRightCm = CoerceNum(src, "margin_right_cm", d.MarginRightCm, 0.0, 20.0),
            HeaderCm = CoerceNum(src, "header_cm", d.HeaderCm, 0.0, 10.0),
            FooterCm = CoerceNum(src, "footer_cm", d.FooterCm, 0.0, 10.0),
            CenterH = PrintConfigNormalizer.BoolOrDefault(Node(src, "center_h"), d.CenterH),
            CenterV = PrintConfigNormalizer.BoolOrDefault(Node(src, "center_v"), d.CenterV),
            Fit = Choice(src, "fit", new[] { FitNone, FitSheet, FitCols, FitRows }, d.Fit),
            Scale = (int)CoerceNum(src, "scale", d.Scale, 10.0, 400.0),
            PrintRange = Choice(src, "print_range", new[] { RangeActive, RangeWorkbook, RangeIgnoreArea, RangeSelection }, d.PrintRange),
            Selection = CoerceSelection(Node(src, "selection")),
            Worksheet = CoerceSheetName(Node(src, "worksheet")),
            Dpi = (int)CoerceNum(src, "dpi", d.Dpi, 0.0, 1200.0),
            ImageOrientation = Choice(src, "image_orientation", new[] { "auto", OrientationLandscape, OrientationPortrait }, d.ImageOrientation),
            BlankTail = PrintConfigNormalizer.BoolOrDefault(Node(src, "blank_tail"), d.BlankTail),
            SimplexEnabled = PrintConfigNormalizer.BoolOrDefault(Node(src, "simplex_enabled"), d.SimplexEnabled),
            SimplexPages = CoerceSimplexPages(Node(src, "simplex_pages")),
            MdEngine = Choice(src, "md_engine", new[] { "auto", "wkhtmltopdf", "browser", "pandoc" }, d.MdEngine),
        };
    }

    public JsonObject ToJsonObject()
    {
        return new JsonObject
        {
            ["duplex"] = Duplex,
            ["duplex_mode"] = DuplexMode,
            ["paper"] = Paper,
            ["orientation"] = Orientation,
            ["margin_top_cm"] = MarginTopCm,
            ["margin_bottom_cm"] = MarginBottomCm,
            ["margin_left_cm"] = MarginLeftCm,
            ["margin_right_cm"] = MarginRightCm,
            ["header_cm"] = HeaderCm,
            ["footer_cm"] = FooterCm,
            ["center_h"] = CenterH,
            ["center_v"] = CenterV,
            ["fit"] = Fit,
            ["scale"] = Scale,
            ["print_range"] = PrintRange,
            ["selection"] = Selection,
            ["worksheet"] = Worksheet,
            ["dpi"] = Dpi,
            ["image_orientation"] = ImageOrientation,
            ["blank_tail"] = BlankTail,
            ["simplex_enabled"] = SimplexEnabled,
            ["simplex_pages"] = SimplexPages,
            ["md_engine"] = MdEngine,
        };
    }

    private static JsonNode? Node(JsonObject src, string key) => src.TryGetPropertyValue(key, out var node) ? node : null;

    /// <summary>Python _choice_or_default：str(value or "").strip().lower() 后查白名单，否则 default。</summary>
    private static string Choice(JsonObject src, string key, string[] choices, string fallback)
    {
        var node = Node(src, key);
        string? raw = null;
        if (node is JsonValue value)
        {
            if (value.TryGetValue<string>(out var text))
            {
                raw = text;
            }
            else if (value.TryGetValue<bool>(out var flag))
            {
                raw = flag ? "true" : "false";
            }
        }

        raw = (raw ?? string.Empty).Trim().ToLowerInvariant();
        return choices.Contains(raw, StringComparer.Ordinal) ? raw : fallback;
    }

    /// <summary>Python _coerce_num：float 转换失败/NaN → default；inf 按上下界夹取；再夹到 [lo, hi]。</summary>
    private static double CoerceNum(JsonObject src, string key, double fallback, double lo, double hi)
    {
        var node = Node(src, key);
        var value = CoerceDouble(node, fallback);
        if (double.IsNaN(value))
        {
            return fallback;
        }

        if (value < lo)
        {
            value = lo;
        }

        if (value > hi)
        {
            value = hi;
        }

        return value;
    }

    private static double CoerceDouble(JsonNode? node, double fallback)
    {
        if (node is not JsonValue value)
        {
            return fallback;
        }

        if (value.TryGetValue<bool>(out var flag))
        {
            return flag ? 1.0 : 0.0;
        }

        if (value.TryGetValue<int>(out var i))
        {
            return i;
        }

        if (value.TryGetValue<long>(out var l))
        {
            return l;
        }

        if (value.TryGetValue<double>(out var d))
        {
            return double.IsNaN(d) ? fallback : d;
        }

        if (value.TryGetValue<string>(out var text))
        {
            var trimmed = text.Trim();
            if (double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
            {
                return double.IsNaN(parsed) ? fallback : parsed;
            }

            // 兼容 Python float("inf") / float("Infinity") 等无穷写法（后续按上下界夹取）
            if (trimmed.Equals("inf", StringComparison.OrdinalIgnoreCase)
                || trimmed.Equals("+inf", StringComparison.OrdinalIgnoreCase)
                || trimmed.Equals("infinity", StringComparison.OrdinalIgnoreCase)
                || trimmed.Equals("+infinity", StringComparison.OrdinalIgnoreCase))
            {
                return double.PositiveInfinity;
            }

            if (trimmed.Equals("-inf", StringComparison.OrdinalIgnoreCase)
                || trimmed.Equals("-infinity", StringComparison.OrdinalIgnoreCase))
            {
                return double.NegativeInfinity;
            }

            return fallback;
        }

        return fallback;
    }

    /// <summary>Python _coerce_selection：只认字符串；去空白、规整逗号/感叹号两侧空格、限长 300。</summary>
    private static string CoerceSelection(JsonNode? node)
    {
        if (node is not JsonValue value || !value.TryGetValue<string>(out var raw))
        {
            return string.Empty;
        }

        var text = raw.Trim();
        if (text.Length == 0)
        {
            return string.Empty;
        }

        text = string.Join(",", text.Split(',').Select(part => part.Trim()));
        text = string.Join("!", text.Split('!').Select(part => part.Trim()));
        return text.Length <= 300 ? text : text[..300];
    }

    /// <summary>Python _coerce_sheet_name：只认字符串；trim；限长 120（不做白名单校验，不猜表名）。</summary>
    private static string CoerceSheetName(JsonNode? node)
    {
        if (node is not JsonValue value || !value.TryGetValue<string>(out var raw))
        {
            return string.Empty;
        }

        var text = raw.Trim();
        return text.Length <= 120 ? text : text[..120];
    }

    /// <summary>Python str(src.get("simplex_pages") or "")[:200] 的容错近似（字符串为主，非字符串按 Python 文本化）。</summary>
    private static string CoerceSimplexPages(JsonNode? node)
    {
        if (node is null)
        {
            return string.Empty;
        }

        if (node is JsonValue value)
        {
            if (value.TryGetValue<string>(out var text))
            {
                return text.Length <= 200 ? text : text[..200];
            }

            if (value.TryGetValue<bool>(out var flag))
            {
                var boolText = flag ? "True" : "False";
                return boolText.Length <= 200 ? boolText : boolText[..200];
            }
        }

        var raw = node.ToJsonString();
        raw = raw.Length >= 2 && raw.StartsWith('"') && raw.EndsWith('"') ? raw[1..^1] : raw;
        return raw.Length <= 200 ? raw : raw[..200];
    }
}

/// <summary>
/// W1 设置与数据：default_task_options 写回器。仅当 dirty=true 时写；把 23 个已知键归一后覆盖/补齐，
/// 同时保留 default_task_options 内用户未来版本新增的未知键（不因 C# 保存而丢字段），
/// 不动 print_config.json 的其它键。
/// </summary>
public static class DefaultTaskOptionsWriter
{
    public static readonly IReadOnlyList<string> KnownKeys = new[]
    {
        "duplex", "duplex_mode", "paper", "orientation",
        "margin_top_cm", "margin_bottom_cm", "margin_left_cm", "margin_right_cm",
        "header_cm", "footer_cm", "center_h", "center_v",
        "fit", "scale", "print_range", "selection", "worksheet", "dpi",
        "image_orientation", "blank_tail", "simplex_enabled", "simplex_pages", "md_engine",
    };

    private static readonly HashSet<string> KnownKeySet = new(KnownKeys, StringComparer.Ordinal);

    /// <summary>
    /// 只把 dirtyKeys 点名的已知键写回归一值；未点名键（含旧版非法/越界原文）与未知嵌套键原样保留。
    /// dirtyKeys 为空或全是未知键时不创建/不改动 default_task_options，返回空。
    /// </summary>
    public static IReadOnlyList<string> ApplyTo(PrintConfigDocument document, DefaultTaskOptions options, IEnumerable<string> dirtyKeys)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(dirtyKeys);
        var keys = dirtyKeys.Distinct(StringComparer.Ordinal).Where(KnownKeySet.Contains).ToList();
        if (keys.Count == 0)
        {
            return Array.Empty<string>();
        }

        var target = document.Root.TryGetPropertyValue("default_task_options", out var existing) && existing is JsonObject obj
            ? obj
            : new JsonObject();
        var normalized = options.ToJsonObject();
        foreach (var key in keys)
        {
            target[key] = normalized[key]?.DeepClone();
        }

        document.Root["default_task_options"] = target;
        return keys;
    }

    /// <summary>兼容入口：dirty=true 时写全部 23 键；false 不写。</summary>
    public static bool ApplyTo(PrintConfigDocument document, DefaultTaskOptions options, bool dirty)
    {
        if (!dirty)
        {
            return false;
        }

        return ApplyTo(document, options, KnownKeys).Count > 0;
    }
}
