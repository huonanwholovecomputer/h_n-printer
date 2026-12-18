using System.Globalization;
using Hn.Persistence;

namespace Hn.Printing.Capabilities;

/// <summary>云端下发的单队列能力结论（printer_state.capabilities / devices 表）。</summary>
public sealed record CapabilityRecord(
    bool? AutoDuplex,
    string Source,
    string VerifiedBy = "",
    string VerifiedAt = "");

public sealed record CapabilityReportItem(
    string Queue,
    bool? AutoDuplex,
    string Source,
    string By,
    string At);

public sealed record CapabilityUpdate(
    string Queue,
    bool AutoDuplex,
    string CapabilitySource,
    bool ManualDuplex,
    string VerifiedAt,
    string VerifiedBy,
    string Note);

/// <summary>
/// 双面能力判定（P1-02a，对应 Python capability_sync.py / PrinterProfile.apply_probe / gui._effective_duplex）：
///   · 能力按打印队列名记（profile 字典键），一台电脑多队列互不覆盖；
///   · 来源优先级 manual &gt; probe &gt; unknown；人工结论不被自动探测覆盖；
///   · 云端只回填 source=manual 的结论，且本地更新的章（verified_at 不早于云端）不被旧章翻案；
///   · 只改能力四件套，不动 first/reverse_second/second_rotate_180/speed 等实测参数；
///   · 单页硬闸门：有效页数==1 ⇒ 生效值一律 off；虚拟打印机豁免（不出纸、不配对纸页）。
/// </summary>
public static class CapabilityResolver
{
    public const string Manual = "manual";
    public const string Probe = "probe";
    public const string Unknown = "unknown";
    public const string CloudByPrefix = "云端";
    public const string CloudNote = "云端记录同步：由已盖章的设备上报，本机自动采纳（可在「打印机双面能力」里改回）";

    public static readonly string[] VirtualPrinterKeywords =
    {
        "print to pdf", "xps document writer", "print to onenote", "onenote",
        "pdfcreator", "cute pdf", "cutepdf", "pdf24", "novapdf", "bullzip", "primopdf",
        "pdf-xchange", "docucom", "adobe pdf", "wps pdf", "foxit pdf", "print to file",
        "virtual printer",
    };

    public static readonly string[] VirtualPortMarks = { "portprompt:", "file:", "nul:", ".pdf" };

    public static bool IsVirtualPrinter(string? queue, string? driver = null, string? port = null)
    {
        if (LooksVirtual(queue))
        {
            return true;
        }

        if (string.IsNullOrEmpty(driver) && string.IsNullOrEmpty(port))
        {
            return false;
        }

        return LooksVirtual(driver)
               || LooksVirtual(port)
               || VirtualPortMarks.Any(mark => (port ?? string.Empty).Trim().ToLowerInvariant().Contains(mark, StringComparison.Ordinal));
    }

    private static bool LooksVirtual(string? text)
    {
        var s = (text ?? string.Empty).Trim().ToLowerInvariant();
        return s.Length > 0 && VirtualPrinterKeywords.Any(k => s.Contains(k, StringComparison.Ordinal));
    }

    /// <summary>有效来源：manual 且结论为 bool ⇒ manual；否则有 bool 结论 ⇒ probe；否则 unknown。</summary>
    public static (bool? Verdict, string Source) Effective(PrinterProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        if (profile.AutoDuplex is bool value)
        {
            return profile.CapabilitySource == Manual ? (value, Manual) : (value, Probe);
        }

        return (null, Unknown);
    }

    /// <summary>写自动探测结论：已人工确认（source=manual）一律拒绝（返回 false，不改任何字段）。</summary>
    public static bool ApplyProbe(PrinterProfile profile, bool? autoDuplex, string? note = null)
    {
        ArgumentNullException.ThrowIfNull(profile);
        if (profile.CapabilitySource == Manual)
        {
            return false;
        }

        profile.AutoDuplex = autoDuplex;
        profile.CapabilitySource = Probe;
        if (!string.IsNullOrEmpty(note))
        {
            profile.Note = note;
        }

        return true;
    }

    /// <summary>人工覆盖：只写能力四件套（source 恒 manual；manual_duplex 派生=不支持自动双面）。</summary>
    public static void ApplyManual(
        PrinterProfile profile,
        bool autoDuplex,
        string verifiedBy,
        string verifiedAt,
        string? note = null)
    {
        ArgumentNullException.ThrowIfNull(profile);
        profile.AutoDuplex = autoDuplex;
        profile.CapabilitySource = Manual;
        profile.ManualDuplex = !autoDuplex;
        profile.VerifiedAt = verifiedAt ?? string.Empty;
        profile.VerifiedBy = verifiedBy ?? string.Empty;
        if (note is not null)
        {
            profile.Note = note;
        }
    }

    /// <summary>
    /// 单页硬闸门（硬规矩 1）：有效页数==1 ⇒ off；请求 on 且全部选中页都是单面（封面拆单覆盖全部）⇒ off；
    /// 虚拟打印机豁免（不出纸、页面不会两两配对；保持请求归一化结果）；页数未知(0)不当作 1 页。
    /// </summary>
    public static string EffectiveDuplex(
        string? requestedDuplex,
        int effectivePages,
        bool simplexCoversAll = false,
        bool isVirtualPrinter = false)
    {
        var requested = requestedDuplex == "on" ? "on" : "off";
        if (isVirtualPrinter)
        {
            return requested;
        }

        if (effectivePages == 1)
        {
            return "off";
        }

        if (requested == "on" && simplexCoversAll)
        {
            return "off";
        }

        return requested;
    }

    /// <summary>本地档案 → 云端 capabilities 上报体（manual/probe 才报；当前在役队列无结论也报一条 unknown）。最多 32 条。</summary>
    public static List<CapabilityReportItem> BuildReport(
        IReadOnlyDictionary<string, PrinterProfile> profiles,
        string? currentQueue = null)
    {
        var outMap = new Dictionary<string, CapabilityReportItem>(StringComparer.Ordinal);
        var order = new List<string>();
        foreach (var pair in profiles ?? new Dictionary<string, PrinterProfile>())
        {
            var queue = (pair.Key ?? string.Empty).Trim();
            if (queue.Length == 0)
            {
                continue;
            }

            var verdict = pair.Value?.AutoDuplex;
            string source;
            if (pair.Value?.CapabilitySource == Manual && verdict is bool)
            {
                source = Manual;
            }
            else if (verdict is bool)
            {
                source = Probe;
            }
            else
            {
                continue;
            }

            var item = new CapabilityReportItem(
                queue,
                verdict,
                source,
                Truncate(StripCloudPrefix(pair.Value?.VerifiedBy), 30),
                pair.Value?.VerifiedAt ?? string.Empty);
            if (!outMap.ContainsKey(queue))
            {
                order.Add(queue);
            }

            outMap[queue] = item;
        }

        var current = (currentQueue ?? string.Empty).Trim();
        if (current.Length > 0 && !outMap.ContainsKey(current))
        {
            outMap[current] = new CapabilityReportItem(current, null, Probe, string.Empty, string.Empty);
            order.Add(current);
        }

        return order.Take(32).Select(q => outMap[q]).ToList();
    }

    /// <summary>
    /// 云端能力表 → 本机写回计划（只采纳 source=manual 且结论为 bool；本地 manual 更新/相同则不翻案）。
    /// 不修改入参；调用方按返回值写 profile 并落盘。
    /// </summary>
    public static List<CapabilityUpdate> PlanCloudUpdates(
        IReadOnlyDictionary<string, CapabilityRecord>? cloudCaps,
        IReadOnlyDictionary<string, PrinterProfile> profiles,
        DateTime? nowLocal = null)
    {
        var updates = new List<CapabilityUpdate>();
        if (cloudCaps is null)
        {
            return updates;
        }

        foreach (var pair in cloudCaps)
        {
            var queue = (pair.Key ?? string.Empty).Trim();
            var cap = pair.Value;
            if (queue.Length == 0 || cap?.AutoDuplex is not bool verdict)
            {
                continue;
            }

            if (cap.Source != Manual)
            {
                continue;
            }

            if (profiles.TryGetValue(queue, out var local) && local is not null)
            {
                if (local.CapabilitySource == Manual)
                {
                    if (local.AutoDuplex == verdict)
                    {
                        continue;
                    }

                    var localAt = local.VerifiedAt ?? string.Empty;
                    var cloudAt = cap.VerifiedAt ?? string.Empty;
                    if (localAt.Length > 0 && cloudAt.Length > 0 && string.CompareOrdinal(localAt, cloudAt) >= 0)
                    {
                        continue;
                    }
                }
            }

            var by = Truncate((cap.VerifiedBy ?? string.Empty).Trim(), 30);
            updates.Add(new CapabilityUpdate(
                queue,
                verdict,
                Manual,
                !verdict,
                string.IsNullOrEmpty(cap.VerifiedAt) ? FormatLocalNow(nowLocal) : cap.VerifiedAt,
                by.Length > 0 ? $"{CloudByPrefix}：{by}" : CloudByPrefix,
                CloudNote));
        }

        return updates;
    }

    public static int ApplyCloudUpdates(
        IDictionary<string, PrinterProfile> profiles,
        IReadOnlyDictionary<string, CapabilityRecord>? cloudCaps,
        DateTime? nowLocal = null)
    {
        var updates = PlanCloudUpdates(cloudCaps, profiles as IReadOnlyDictionary<string, PrinterProfile>
                                                  ?? new Dictionary<string, PrinterProfile>(profiles), nowLocal);
        foreach (var u in updates)
        {
            if (!profiles.TryGetValue(u.Queue, out var profile) || profile is null)
            {
                profile = new PrinterProfile();
                profiles[u.Queue] = profile;
            }

            profile.AutoDuplex = u.AutoDuplex;
            profile.CapabilitySource = u.CapabilitySource;
            profile.ManualDuplex = u.ManualDuplex;
            profile.VerifiedAt = u.VerifiedAt;
            profile.VerifiedBy = u.VerifiedBy;
            profile.Note = u.Note;
        }

        return updates.Count;
    }

    private static string StripCloudPrefix(string? by)
    {
        var s = (by ?? string.Empty).Trim();
        const string head = "云端：";
        while (s.StartsWith(head, StringComparison.Ordinal))
        {
            s = s[head.Length..].Trim();
        }

        return s;
    }

    private static string Truncate(string? text, int max)
    {
        var s = text ?? string.Empty;
        return s.Length <= max ? s : s[..max];
    }

    private static string FormatLocalNow(DateTime? now) =>
        (now ?? DateTime.Now).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
}
