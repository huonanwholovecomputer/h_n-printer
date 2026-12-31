using System.Globalization;
using System.Text.Json.Nodes;

namespace Hn.Persistence;

/// <summary>W1 设置键名（与 print_config.json / Python master 同名）。</summary>
public static class SettingKeys
{
    public const string PaperSize = "paper_size";
    public const string ScaleMode = "scale_mode";
    public const string ScalePercent = "scale_percent";
    public const string BlankSplitAsk = "blank_split_ask";
    public const string BlankSplitThresholdManual = "blank_split_threshold_manual";
    public const string BlankSplitThresholdAuto = "blank_split_threshold_auto";
    public const string BlankSplitMinBlanks = "blank_split_min_blanks";
    public const string BigJobChunkSides = "big_job_chunk_sides";
    public const string BigJobChunkThreshold = "big_job_chunk_threshold";
    public const string BigJobChunkPauseMs = "big_job_chunk_pause_ms";
    public const string PrinterHealthGate = "printer_health_gate";
    public const string SimplexPrice = "simplex_price";
    public const string DuplexPrice = "duplex_price";
    public const string ColorSimplexPrice = "color_simplex_price";
    public const string ColorDuplexPrice = "color_duplex_price";
}

/// <summary>W1 归一后的设置快照（只读视图；修改经 ApplyTo 且必须先声明 dirty 键）。</summary>
public sealed record PrintConfigSettings
{
    public const string DefaultPaperSize = "A4";
    public static readonly IReadOnlyList<string> PaperSizes = new[] { "A4", "A3", "A5", "Letter", "Legal", "B5" };
    public const string ScaleFit = "fit";
    public const string ScaleActual = "actual";
    public const string ScalePercentMode = "percent";
    public const int ScalePercentDefault = 100;
    public const int ScalePercentMin = 10;
    public const int ScalePercentMax = 400;
    public const double BlankThresholdManualDefault = 0.40;
    public const double BlankThresholdAutoDefault = 0.60;
    public const int BlankSplitMinBlanksDefault = 30;
    public const int BlankSplitMinBlanksMin = 0;
    public const int BlankSplitMinBlanksMax = 999;
    public const int ChunkSidesDefault = 40;
    public const int ChunkSidesMin = 0;
    public const int ChunkSidesMax = 400;
    public const int ChunkThresholdDefault = 60;
    public const int ChunkThresholdMin = 0;
    public const int ChunkThresholdMax = 100000;
    public const int ChunkPauseDefault = 400;
    public const int ChunkPauseMin = 0;
    public const int ChunkPauseMax = 5000;
    public const decimal SimplexPriceDefault = 0.2m;
    public const decimal DuplexPriceDefault = 0.3m;
    public const decimal ColorSimplexPriceDefault = 0.4m;
    public const decimal ColorDuplexPriceDefault = 0.6m;

    public required string PaperSize { get; init; }
    public required string ScaleMode { get; init; }
    public required int ScalePercent { get; init; }
    public required bool BlankSplitAsk { get; init; }
    public required double BlankSplitThresholdManual { get; init; }
    public required double BlankSplitThresholdAuto { get; init; }
    public required int BlankSplitMinBlanks { get; init; }
    public required int BigJobChunkSides { get; init; }
    public required int BigJobChunkThreshold { get; init; }
    public required int BigJobChunkPauseMs { get; init; }
    public required bool PrinterHealthGate { get; init; }
    public decimal SimplexPrice { get; init; } = SimplexPriceDefault;
    public decimal DuplexPrice { get; init; } = DuplexPriceDefault;
    public decimal ColorSimplexPrice { get; init; } = ColorSimplexPriceDefault;
    public decimal ColorDuplexPrice { get; init; } = ColorDuplexPriceDefault;

    /// <summary>从保真文档读取并归一（等价 Python master 的 PrinterConfig.load + 各属性口径）；不改文档。</summary>
    public static PrintConfigSettings Read(PrintConfigDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        var (mode, percent) = PrintConfigNormalizer.NormalizeScale(document.GetNode(SettingKeys.ScaleMode), document.GetNode(SettingKeys.ScalePercent));
        var (sides, threshold, pause, health) = PrintConfigNormalizer.NormalizeBigJobGuard(
            document.GetNode(SettingKeys.BigJobChunkSides),
            document.GetNode(SettingKeys.BigJobChunkThreshold),
            document.GetNode(SettingKeys.BigJobChunkPauseMs),
            document.GetNode(SettingKeys.PrinterHealthGate));
        return new PrintConfigSettings
        {
            PaperSize = PrintConfigNormalizer.NormalizePaperSize(document.GetNode(SettingKeys.PaperSize)),
            ScaleMode = mode,
            ScalePercent = percent,
            BlankSplitAsk = PrintConfigNormalizer.BoolOrDefault(document.GetNode(SettingKeys.BlankSplitAsk), defaultValue: true),
            BlankSplitThresholdManual = PrintConfigNormalizer.NormalizeBlankSplitThreshold(document.GetNode(SettingKeys.BlankSplitThresholdManual), autoDuplex: false),
            BlankSplitThresholdAuto = PrintConfigNormalizer.NormalizeBlankSplitThreshold(document.GetNode(SettingKeys.BlankSplitThresholdAuto), autoDuplex: true),
            BlankSplitMinBlanks = PrintConfigNormalizer.NormalizeBlankSplitMinBlanks(document.GetNode(SettingKeys.BlankSplitMinBlanks)),
            BigJobChunkSides = sides,
            BigJobChunkThreshold = threshold,
            BigJobChunkPauseMs = pause,
            PrinterHealthGate = health,
            SimplexPrice = PrintConfigNormalizer.NormalizePrice(
                document.GetNode(SettingKeys.SimplexPrice), SimplexPriceDefault),
            DuplexPrice = PrintConfigNormalizer.NormalizePrice(
                document.GetNode(SettingKeys.DuplexPrice), DuplexPriceDefault),
            ColorSimplexPrice = PrintConfigNormalizer.NormalizePrice(
                document.GetNode(SettingKeys.ColorSimplexPrice), ColorSimplexPriceDefault),
            ColorDuplexPrice = PrintConfigNormalizer.NormalizePrice(
                document.GetNode(SettingKeys.ColorDuplexPrice), ColorDuplexPriceDefault),
        };
    }
}

/// <summary>
/// W1 设置归一/校验：口径逐项对齐 Python master（printer_config.normalize_paper_size /
/// pdf_printer.normalize_scale / PrinterConfig.blank_split_threshold / big_job_guard / _bool_or_default）。
/// 归一结果只是“界面显示与可写值”；是否落盘由 ApplyTo 的 dirtyKeys 决定（灰控件/未改动控件绝不回写）。
/// </summary>
public static class PrintConfigNormalizer
{
    public static string NormalizePaperSize(JsonNode? value)
    {
        var raw = StringValue(value)?.Trim().Replace(" ", string.Empty) ?? string.Empty;
        if (raw.Length == 0)
        {
            return PrintConfigSettings.DefaultPaperSize;
        }

        foreach (var name in PrintConfigSettings.PaperSizes)
        {
            if (string.Equals(raw, name, StringComparison.OrdinalIgnoreCase))
            {
                return name;
            }
        }

        return PrintConfigSettings.DefaultPaperSize;
    }

    public static (string Mode, int Percent) NormalizeScale(JsonNode? modeNode, JsonNode? percentNode)
    {
        var mode = (StringValue(modeNode) ?? string.Empty).Trim().ToLowerInvariant();
        if (mode is not (PrintConfigSettings.ScaleFit or PrintConfigSettings.ScaleActual or PrintConfigSettings.ScalePercentMode))
        {
            mode = PrintConfigSettings.ScaleFit;
        }

        var percent = PrintConfigSettings.ScalePercentDefault;
        double? numeric = null;
        if (percentNode is JsonValue pv)
        {
            if (pv.TryGetValue<int>(out var i))
            {
                numeric = i;
            }
            else if (pv.TryGetValue<long>(out var l))
            {
                numeric = l;
            }
            else if (pv.TryGetValue<double>(out var d))
            {
                numeric = d;
            }
            else if (pv.TryGetValue<decimal>(out var dec))
            {
                numeric = (double)dec;
            }
            else if (pv.TryGetValue<bool>(out var b))
            {
                numeric = b ? 1.0 : 0.0;
            }
            else if (pv.TryGetValue<string>(out var s)
                     && double.TryParse(s.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
            {
                numeric = parsed;
            }
        }

        if (numeric is { } number && !double.IsNaN(number) && !double.IsInfinity(number))
        {
            // Python round() 是 bankers rounding（四舍六入五成双），默认 Math.Round(ToEven) 同口径。
            var rounded = Math.Round(number, MidpointRounding.ToEven);
            percent = rounded >= int.MaxValue ? int.MaxValue : rounded <= int.MinValue ? int.MinValue : (int)rounded;
        }

        if (percent < PrintConfigSettings.ScalePercentMin)
        {
            percent = PrintConfigSettings.ScalePercentMin;
        }
        else if (percent > PrintConfigSettings.ScalePercentMax)
        {
            percent = PrintConfigSettings.ScalePercentMax;
        }

        return (mode, percent);
    }

    public static double NormalizeBlankSplitThreshold(JsonNode? node, bool autoDuplex)
    {
        var fallback = autoDuplex ? PrintConfigSettings.BlankThresholdAutoDefault : PrintConfigSettings.BlankThresholdManualDefault;
        if (!TryDouble(node, out var value))
        {
            return fallback;
        }

        if (value > 1.0)
        {
            value /= 100.0;
        }

        if (!(value > 0.0 && value <= 1.0))
        {
            return fallback;
        }

        return value;
    }

    /// <summary>
    /// 空白页张数阈值（<c>blank_split_min_blanks</c>）：与比例阈值是「或」关系，0 = 关掉张数触发。
    /// 口径对齐 Python <c>PrinterConfig.blank_split_min_blanks_value()</c>：缺键/坏值/负数回落 30，
    /// 上限 999；浮点按 int 截断，字符串数字可转。
    /// </summary>
    public static int NormalizeBlankSplitMinBlanks(JsonNode? node)
    {
        var value = PrintConfigSettings.BlankSplitMinBlanksDefault;
        if (node is JsonValue v)
        {
            if (v.TryGetValue<int>(out var i))
            {
                value = i;
            }
            else if (v.TryGetValue<long>(out var l))
            {
                value = l > int.MaxValue ? int.MaxValue : l < int.MinValue ? int.MinValue : (int)l;
            }
            else if (v.TryGetValue<bool>(out var b))
            {
                value = b ? 1 : 0;
            }
            else if (v.TryGetValue<double>(out var d) && double.IsFinite(d))
            {
                var truncated = Math.Truncate(d);
                value = truncated >= int.MaxValue ? int.MaxValue : truncated <= int.MinValue ? int.MinValue : (int)truncated;
            }
            else if (v.TryGetValue<decimal>(out var dec))
            {
                var truncated = Math.Truncate(dec);
                value = truncated >= int.MaxValue ? int.MaxValue : truncated <= int.MinValue ? int.MinValue : (int)truncated;
            }
            else if (v.TryGetValue<string>(out var s)
                     && int.TryParse(s.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
            {
                value = parsed;
            }
        }

        if (value < 0)
        {
            return PrintConfigSettings.BlankSplitMinBlanksDefault;
        }

        return Math.Min(PrintConfigSettings.BlankSplitMinBlanksMax, value);
    }

    public static (int Sides, int Threshold, int PauseMs, bool HealthGate) NormalizeBigJobGuard(
        JsonNode? sidesNode,
        JsonNode? thresholdNode,
        JsonNode? pauseNode,
        JsonNode? healthNode)
    {
        return (
            IntInRange(sidesNode, PrintConfigSettings.ChunkSidesDefault, PrintConfigSettings.ChunkSidesMin, PrintConfigSettings.ChunkSidesMax),
            IntInRange(thresholdNode, PrintConfigSettings.ChunkThresholdDefault, PrintConfigSettings.ChunkThresholdMin, PrintConfigSettings.ChunkThresholdMax),
            IntInRange(pauseNode, PrintConfigSettings.ChunkPauseDefault, PrintConfigSettings.ChunkPauseMin, PrintConfigSettings.ChunkPauseMax),
            BoolOrDefault(healthNode, defaultValue: true));
    }

    /// <summary>Python _bool_or_default：只认 bool 与数值 0/1，其余回落 default。</summary>
    public static bool BoolOrDefault(JsonNode? node, bool defaultValue)
    {
        if (node is not JsonValue value)
        {
            return defaultValue;
        }

        if (value.TryGetValue<bool>(out var flag))
        {
            return flag;
        }

        if (value.TryGetValue<int>(out var integer))
        {
            if (integer == 0)
            {
                return false;
            }

            if (integer == 1)
            {
                return true;
            }

            return defaultValue;
        }

        if (value.TryGetValue<long>(out var longNumber))
        {
            if (longNumber == 0)
            {
                return false;
            }

            if (longNumber == 1)
            {
                return true;
            }

            return defaultValue;
        }

        if (value.TryGetValue<decimal>(out var decimalNumber))
        {
            if (decimalNumber == 0m)
            {
                return false;
            }

            if (decimalNumber == 1m)
            {
                return true;
            }

            return defaultValue;
        }

        if (value.TryGetValue<double>(out var number))
        {
            if (number == 0.0)
            {
                return false;
            }

            if (number == 1.0)
            {
                return true;
            }
        }

        return defaultValue;
    }

    /// <summary>
    /// Python <c>_num_or_default(value, default, float)</c>：缺键/null/非数值/NaN/Inf 回落默认，
    /// 数值（bool/int/float）与数字字符串采用原值（不做正数夹取）。
    /// </summary>
    public static decimal NormalizePrice(JsonNode? node, decimal fallback)
    {
        if (node is not JsonValue value)
        {
            return fallback;
        }

        if (value.TryGetValue<bool>(out var flag))
        {
            return flag ? 1m : 0m;
        }

        if (value.TryGetValue<int>(out var i))
        {
            return i;
        }

        if (value.TryGetValue<long>(out var l))
        {
            return l;
        }

        if (value.TryGetValue<decimal>(out var dec))
        {
            return dec;
        }

        if (value.TryGetValue<double>(out var d))
        {
            if (!double.IsFinite(d))
            {
                return fallback;
            }

            try
            {
                return (decimal)d;
            }
            catch (OverflowException)
            {
                return fallback;
            }
        }

        if (value.TryGetValue<string>(out var text))
        {
            var trimmed = text.Trim();
            if (trimmed.Length == 0)
            {
                return fallback;
            }

            if (decimal.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
            {
                return parsed;
            }

            return fallback;
        }

        return fallback;
    }

    private static int IntInRange(JsonNode? node, int defaultValue, int min, int max)
    {
        var value = defaultValue;
        if (node is JsonValue v)
        {
            if (v.TryGetValue<int>(out var i))
            {
                value = i;
            }
            else if (v.TryGetValue<bool>(out var b))
            {
                value = b ? 1 : 0;
            }
            else if (v.TryGetValue<double>(out var d) && !double.IsNaN(d) && !double.IsInfinity(d))
            {
                var truncated = Math.Truncate(d);
                value = truncated >= int.MaxValue ? int.MaxValue : truncated <= int.MinValue ? int.MinValue : (int)truncated;
            }
            else if (v.TryGetValue<string>(out var s)
                     && int.TryParse(s.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
            {
                value = parsed;
            }
        }

        return Math.Max(min, Math.Min(max, value));
    }

    private static bool TryDouble(JsonNode? node, out double value)
    {
        value = 0;
        if (node is not JsonValue v)
        {
            return false;
        }

        if (v.TryGetValue<int>(out var i))
        {
            value = i;
            return true;
        }

        if (v.TryGetValue<long>(out var l))
        {
            value = l;
            return true;
        }

        if (v.TryGetValue<double>(out var d))
        {
            value = d;
            return !double.IsNaN(d) && !double.IsInfinity(d);
        }

        if (v.TryGetValue<bool>(out var b))
        {
            value = b ? 1.0 : 0.0;
            return true;
        }

        if (v.TryGetValue<string>(out var s)
            && double.TryParse(s.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
            && !double.IsNaN(parsed) && !double.IsInfinity(parsed))
        {
            value = parsed;
            return true;
        }

        return false;
    }

    private static string? StringValue(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text)
        ? text
        : null;
}

/// <summary>
/// W1 设置表单 → 保真文档的写回器：只把 dirtyKeys 指定且【启用/被用户改动】的键写回归一值；
/// 灰掉的控件不在 dirtyKeys 中 → 原值（包括旧版非法/越界/未知格式）原样保留，绝不回写默认值覆盖。
/// 未知键与未点名键保持不动。
/// </summary>
public static class PrintConfigSettingsWriter
{
    private static readonly HashSet<string> KnownKeys = new(StringComparer.Ordinal)
    {
        SettingKeys.PaperSize, SettingKeys.ScaleMode, SettingKeys.ScalePercent, SettingKeys.BlankSplitAsk,
        SettingKeys.BlankSplitThresholdManual, SettingKeys.BlankSplitThresholdAuto, SettingKeys.BlankSplitMinBlanks,
        SettingKeys.BigJobChunkSides, SettingKeys.BigJobChunkThreshold, SettingKeys.BigJobChunkPauseMs,
        SettingKeys.PrinterHealthGate,
        SettingKeys.SimplexPrice, SettingKeys.DuplexPrice,
        SettingKeys.ColorSimplexPrice, SettingKeys.ColorDuplexPrice,
    };

    /// <summary>按 dirtyKeys 把 settings 的归一值写回 doc；返回实际写入的键（未知键忽略）。</summary>
    public static IReadOnlyList<string> ApplyTo(PrintConfigDocument document, PrintConfigSettings settings, IEnumerable<string> dirtyKeys)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(dirtyKeys);
        var written = new List<string>();
        foreach (var key in dirtyKeys.Distinct(StringComparer.Ordinal))
        {
            if (!KnownKeys.Contains(key))
            {
                continue;
            }

            switch (key)
            {
                case SettingKeys.PaperSize:
                    document.PaperSize = settings.PaperSize;
                    break;
                case SettingKeys.ScaleMode:
                    document.ScaleMode = settings.ScaleMode;
                    break;
                case SettingKeys.ScalePercent:
                    document.ScalePercent = settings.ScalePercent;
                    break;
                case SettingKeys.BlankSplitAsk:
                    document.BlankSplitAsk = settings.BlankSplitAsk;
                    break;
                case SettingKeys.BlankSplitThresholdManual:
                    document.BlankSplitThresholdManual = settings.BlankSplitThresholdManual;
                    break;
                case SettingKeys.BlankSplitThresholdAuto:
                    document.BlankSplitThresholdAuto = settings.BlankSplitThresholdAuto;
                    break;
                case SettingKeys.BlankSplitMinBlanks:
                    document.BlankSplitMinBlanks = settings.BlankSplitMinBlanks;
                    break;
                case SettingKeys.BigJobChunkSides:
                    document.BigJobChunkSides = settings.BigJobChunkSides;
                    break;
                case SettingKeys.BigJobChunkThreshold:
                    document.BigJobChunkThreshold = settings.BigJobChunkThreshold;
                    break;
                case SettingKeys.BigJobChunkPauseMs:
                    document.BigJobChunkPauseMs = settings.BigJobChunkPauseMs;
                    break;
                case SettingKeys.PrinterHealthGate:
                    document.PrinterHealthGate = settings.PrinterHealthGate;
                    break;
                case SettingKeys.SimplexPrice:
                    document.SimplexPrice = settings.SimplexPrice;
                    break;
                case SettingKeys.DuplexPrice:
                    document.DuplexPrice = settings.DuplexPrice;
                    break;
                case SettingKeys.ColorSimplexPrice:
                    document.ColorSimplexPrice = settings.ColorSimplexPrice;
                    break;
                case SettingKeys.ColorDuplexPrice:
                    document.ColorDuplexPrice = settings.ColorDuplexPrice;
                    break;
            }

            written.Add(key);
        }

        return written;
    }
}

/// <summary>
/// print_config.json 四个单价的保真读写器（主窗/设置页可直接调用）：
/// 读取 Python 配置里的 simplex_price / duplex_price / color_simplex_price / color_duplex_price
/// （缺失/损坏值按 <c>_num_or_default</c> 回落 0.2/0.3/0.4/0.6），
/// 写回只改这四个键并保留其余未知键与嵌套字段。
/// </summary>
public static class PrintConfigPrices
{
    public const decimal SimplexDefault = PrintConfigSettings.SimplexPriceDefault;
    public const decimal DuplexDefault = PrintConfigSettings.DuplexPriceDefault;
    public const decimal ColorSimplexDefault = PrintConfigSettings.ColorSimplexPriceDefault;
    public const decimal ColorDuplexDefault = PrintConfigSettings.ColorDuplexPriceDefault;

    public static (decimal Simplex, decimal Duplex, decimal ColorSimplex, decimal ColorDuplex) ReadPrices(string configPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(configPath);
        var document = PrintConfigStore.Read(configPath);
        return (
            PrintConfigNormalizer.NormalizePrice(document.GetNode(SettingKeys.SimplexPrice), SimplexDefault),
            PrintConfigNormalizer.NormalizePrice(document.GetNode(SettingKeys.DuplexPrice), DuplexDefault),
            PrintConfigNormalizer.NormalizePrice(document.GetNode(SettingKeys.ColorSimplexPrice), ColorSimplexDefault),
            PrintConfigNormalizer.NormalizePrice(document.GetNode(SettingKeys.ColorDuplexPrice), ColorDuplexDefault));
    }

    public static void WritePrices(
        string configPath,
        decimal simplex,
        decimal duplex,
        decimal colorSimplex,
        decimal colorDuplex)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(configPath);
        PrintConfigStore.Update(configPath, document =>
        {
            document.SimplexPrice = simplex;
            document.DuplexPrice = duplex;
            document.ColorSimplexPrice = colorSimplex;
            document.ColorDuplexPrice = colorDuplex;
        });
    }
}
