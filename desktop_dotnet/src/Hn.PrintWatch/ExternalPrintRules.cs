using System.Text.Json.Nodes;

namespace Hn.PrintWatch;

public static class ExternalPrintConstants
{
    public const string DuplexOn = "on";
    public const string DuplexOff = "off";
    public const string DuplexUnknown = "";
    public const string SourceAuto = "auto";
    public const string SourceConfirmed = "confirmed";
    public const string SourceUnknown = "unknown";
    public const int ColorUnknown = 0;
    public const int ColorMono = 1;
    public const int ColorColor = 2;
    public const string StatusNew = "new";
    public static readonly string[] Statuses = { StatusNew, "confirmed", "ignored" };
    public static readonly string[] ManualStatuses = { "sent", "pending", "failed", "cancelled" };
    public static readonly string[] ManualOrderTypes = { "receive", "self" };
}

/// <summary>
/// W4b 外部打印记账记录（字段对齐 Python print_watch.ExternalPrint 的数据模型；只做纯数据/规则，不读取 spooler、不写账本）：
///   · 作业身份 Identity=(Printer,JobId,Submitted)，不是 JobId 单独（spooler 重启 JobId 会从 1 重排）；
///   · 单页硬闸门：仅 Pages==1 且 Duplex=on 时归一为 off（页数未知 0 不猜）；PagesSource/Duplex/Color/Status/ManualStatus/ManualType 白名单兜底；
///   · AmountFor = 与 printer_config.calc_cost 同口径：单面每页一张；双面按 manual_duplex.charge_units 的口径
///     把 simplex_pages 指定的页改为单面张（其余页两页一张，奇数余 1 张单面），再乘份数；
///     页数缺失或单双面未确认 → null（不是 0）；Amount 四舍五入 2 位；
///   · AutoConfirmable = 页数&gt;0 且 Duplex 为 on/off（与 AmountFor 同一判据两面）。
/// </summary>
public sealed record ExternalPrintRecord
{
    public int JobId { get; init; }
    public string Printer { get; init; } = "";
    public string Document { get; init; } = "";
    public string User { get; init; } = "";
    public int Pages { get; init; }
    public string PagesSource { get; init; } = ExternalPrintConstants.SourceUnknown;
    public string Duplex { get; init; } = ExternalPrintConstants.DuplexUnknown;
    public string SimplexPages { get; init; } = "";
    public int Color { get; init; } = ExternalPrintConstants.ColorUnknown;
    public int Copies { get; init; } = 1;
    public long SizeBytes { get; init; }
    public string DetectedAt { get; init; } = "";
    public long Submitted { get; init; }
    public bool PrinterVirtual { get; init; }
    public string Status { get; init; } = ExternalPrintConstants.StatusNew;
    public string ManualStatus { get; init; } = "";
    public string ManualStatusBy { get; init; } = "";
    public string ManualStatusAt { get; init; } = "";
    public string ManualOwner { get; init; } = "";
    public string ManualType { get; init; } = "";

    public (string Printer, int JobId, string DetectedAt) Key => (Printer, JobId, DetectedAt);
    public (string Printer, int JobId) JobKey => (Printer, JobId);
    public (string Printer, int JobId, long Submitted) Identity => (Printer, JobId, Submitted);
}

public static class ExternalPrintRules
{
    public static string NormalizeDuplex(int pages, string? duplex)
    {
        var text = (duplex ?? "").Trim().ToLowerInvariant();
        if (text is not (ExternalPrintConstants.DuplexOn or ExternalPrintConstants.DuplexOff or ExternalPrintConstants.DuplexUnknown))
        {
            text = ExternalPrintConstants.DuplexUnknown;
        }

        // 对齐 print_watch.normalize_duplex：只有「页数已知且 ==1」才把 on 降为 off；
        // 页数未知(0)不猜（保持输入/unknown），1 页且未确认双面也保持 unknown。
        return pages == 1 && text == ExternalPrintConstants.DuplexOn ? ExternalPrintConstants.DuplexOff : text;
    }

    public static ExternalPrintRecord Normalize(ExternalPrintRecord record)
    {
        var pages = Math.Max(0, record.Pages);
        var pagesSource = record.PagesSource is ExternalPrintConstants.SourceAuto or ExternalPrintConstants.SourceConfirmed
            ? record.PagesSource
            : ExternalPrintConstants.SourceUnknown;
        var duplex = NormalizeDuplex(pages, record.Duplex);
        var color = record.Color is ExternalPrintConstants.ColorMono or ExternalPrintConstants.ColorColor
            ? record.Color
            : ExternalPrintConstants.ColorUnknown;
        var status = ExternalPrintConstants.Statuses.Contains(record.Status) ? record.Status : ExternalPrintConstants.StatusNew;
        var manualStatus = ExternalPrintConstants.ManualStatuses.Contains(record.ManualStatus) ? record.ManualStatus : "";
        var manualType = ExternalPrintConstants.ManualOrderTypes.Contains(record.ManualType) ? record.ManualType : "";
        return record with
        {
            Pages = pages,
            Copies = Math.Max(1, record.Copies),
            JobId = Math.Max(0, record.JobId),
            SizeBytes = Math.Max(0, record.SizeBytes),
            Printer = record.Printer ?? "",
            Document = record.Document ?? "",
            User = record.User ?? "",
            DetectedAt = record.DetectedAt ?? "",
            SimplexPages = record.SimplexPages ?? "",
            PagesSource = pagesSource,
            Duplex = duplex,
            Color = color,
            Status = status,
            ManualStatus = manualStatus,
            ManualStatusBy = record.ManualStatusBy ?? "",
            ManualStatusAt = record.ManualStatusAt ?? "",
            ManualOwner = (record.ManualOwner ?? "").Trim(),
            ManualType = manualType,
        };
    }

    public static ExternalPrintRecord? TryFromJson(JsonNode? node)
    {
        if (node is not JsonObject obj) return null;
        try
        {
            int Int(string name, int fallback = 0)
            {
                if (obj[name] is JsonValue v)
                {
                    if (v.TryGetValue<int>(out var i)) return i;
                    if (v.TryGetValue<long>(out var l) && l is >= int.MinValue and <= int.MaxValue) return (int)l;
                    if (v.TryGetValue<double>(out var d) && double.IsFinite(d)) return (int)d;
                    if (v.TryGetValue<string>(out var s) && int.TryParse(s, out var p)) return p;
                }

                return fallback;
            }

            long Long(string name)
            {
                if (obj[name] is JsonValue v)
                {
                    if (v.TryGetValue<long>(out var l)) return l;
                    if (v.TryGetValue<int>(out var i)) return i;
                    if (v.TryGetValue<double>(out var d) && double.IsFinite(d)) return (long)d;
                    if (v.TryGetValue<string>(out var s) && long.TryParse(s, out var p)) return p;
                }

                return 0;
            }

            string Text(string name) =>
                obj[name] is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";

            bool Bool(string name) =>
                obj[name] is JsonValue v && (v.TryGetValue<bool>(out var b) && b || v.TryGetValue<int>(out var i) && i != 0);

            var raw = new ExternalPrintRecord
            {
                JobId = Int("job_id"),
                Printer = Text("printer"),
                Document = Text("document"),
                User = Text("user"),
                Pages = Int("pages"),
                PagesSource = Text("pages_source"),
                Duplex = Text("duplex"),
                SimplexPages = Text("simplex_pages"),
                Color = Int("color"),
                Copies = Int("copies", 1),
                SizeBytes = Long("size_bytes"),
                DetectedAt = Text("detected_at"),
                Submitted = Long("submitted"),
                PrinterVirtual = Bool("printer_virtual"),
                Status = Text("status"),
                ManualStatus = Text("manual_status"),
                ManualStatusBy = Text("manual_status_by"),
                ManualStatusAt = Text("manual_status_at"),
                ManualOwner = Text("manual_owner"),
                ManualType = Text("manual_type"),
            };
            if (raw.Copies <= 0) raw = raw with { Copies = 1 };
            return Normalize(raw);
        }
        catch (Exception exception) when (exception is InvalidOperationException or FormatException or OverflowException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>解析 "1,3-5" → 页号集合（只保留 1..pages 内，忽略脏段；倒序范围视作空）。</summary>
    public static HashSet<int> ParseSimplexPages(string? text, int pages)
    {
        var set = new HashSet<int>();
        if (pages <= 0 || string.IsNullOrWhiteSpace(text)) return set;
        foreach (var rawPart in text.Split(new[] { ',', '，', ';', '；', ' ' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var dash = rawPart.IndexOf('-');
            int start, end;
            if (dash < 0)
            {
                if (!int.TryParse(rawPart, out start)) continue;
                end = start;
            }
            else
            {
                if (!int.TryParse(rawPart[..dash].Trim(), out start) || !int.TryParse(rawPart[(dash + 1)..].Trim(), out end)) continue;
            }

            if (start > end) continue;
            start = Math.Max(1, start);
            end = Math.Min(pages, end);
            for (var page = start; page <= end; page++) set.Add(page);
        }

        return set;
    }

    /// <summary>与 printer_config.calc_cost 同口径的外部打印金额；页数未知/单双面未确认返回 null。</summary>
    public static double? AmountFor(ExternalPrintRecord? record, double simplexPrice, double duplexPrice)
    {
        if (record is null) return null;
        var pages = record.Pages;
        if (pages <= 0) return null;
        var duplex = NormalizeDuplex(pages, record.Duplex);
        if (duplex is not (ExternalPrintConstants.DuplexOn or ExternalPrintConstants.DuplexOff)) return null;
        var copies = Math.Max(1, record.Copies);
        if (duplex == ExternalPrintConstants.DuplexOff)
        {
            return Math.Round(pages * simplexPrice * copies, 2, MidpointRounding.AwayFromZero);
        }

        var simplexSet = ParseSimplexPages(record.SimplexPages, pages);
        var simplexCount = simplexSet.Count;
        var doublePages = pages - simplexCount;
        var pairs = doublePages / 2;
        var remainder = doublePages % 2 + simplexCount;
        return Math.Round((pairs * duplexPrice + remainder * simplexPrice) * copies, 2, MidpointRounding.AwayFromZero);
    }

    public static bool AutoConfirmable(ExternalPrintRecord? record)
    {
        if (record is null || record.Pages <= 0) return false;
        return record.Duplex is ExternalPrintConstants.DuplexOn or ExternalPrintConstants.DuplexOff;
    }
}
