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
    public const string BigJobChunkSides = "big_job_chunk_sides";
    public const string BigJobChunkThreshold = "big_job_chunk_threshold";
    public const string BigJobChunkPauseMs = "big_job_chunk_pause_ms";
    public const string PrinterHealthGate = "printer_health_gate";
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
    public const int ChunkSidesDefault = 40;
    public const int ChunkSidesMin = 0;
    public const int ChunkSidesMax = 400;
    public const int ChunkThresholdDefault = 60;
    public const int ChunkThresholdMin = 0;
    public const int ChunkThresholdMax = 100000;
    public const int ChunkPauseDefault = 400;
    public const int ChunkPauseMin = 0;
    public const int ChunkPauseMax = 5000;

    public required string PaperSize { get; init; }
    public required string ScaleMode { get; init; }
    public required int ScalePercent { get; init; }
    public required bool BlankSplitAsk { get; init; }
    public required double BlankSplitThresholdManual { get; init; }
    public required double BlankSplitThresholdAuto { get; init; }
    public required int BigJobChunkSides { get; init; }
    public required int BigJobChunkThreshold { get; init; }
    public required int BigJobChunkPauseMs { get; init; }
    public required bool PrinterHealthGate { get; init; }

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
            BigJobChunkSides = sides,
            BigJobChunkThreshold = threshold,
            BigJobChunkPauseMs = pause,
            PrinterHealthGate = health,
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
        SettingKeys.BlankSplitThresholdManual, SettingKeys.BlankSplitThresholdAuto,
        SettingKeys.BigJobChunkSides, SettingKeys.BigJobChunkThreshold, SettingKeys.BigJobChunkPauseMs,
        SettingKeys.PrinterHealthGate,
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
            }

            written.Add(key);
        }

        return written;
    }
}
