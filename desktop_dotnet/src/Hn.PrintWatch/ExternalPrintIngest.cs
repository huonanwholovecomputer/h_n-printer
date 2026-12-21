namespace Hn.PrintWatch;

public sealed record ExternalPrintJob
{
    public string Printer { get; init; } = "";
    public int JobId { get; init; }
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
}

public enum ExternalPrintIngestOutcome
{
    Added,
    DuplicateKey,
    DuplicateIdentity,
    Rejected,
}

public sealed record ExternalPrintIngestResult(ExternalPrintIngestOutcome Outcome, ExternalPrintRecord? Record, string? Reason = null)
{
    public bool Added => Outcome == ExternalPrintIngestOutcome.Added;
}

/// <summary>
/// W4b 外部打印摄入（spooler 事件 → 账本）：不读 spooler、不写真实路径，只组合 ExternalPrintRules + ExternalPrintStore：
///   · 打印机为空或 JobId&lt;0 拒绝（Rejected）；Copies≤0→1、Pages&lt;0→0、Duplex 单页归一；
///   · 重复判定先查 Key=(Printer,JobId,DetectedAt) → DuplicateKey；再查 Identity=(Printer,JobId,Submitted) → DuplicateIdentity；
///     同一 JobId 但 submitted 不同（spooler 重启重排）允许新增；
///   · 可自动确认（Pages&gt;0 且归一后 Duplex=on/off）→ 状态直接 confirmed；否则 new（等人工补录/标记）；
///   · 来源 PagesSource/颜色等仍由 ExternalPrintRules.Normalize 白名单兜底；Add 返回 false 时按 DuplicateKey 返回。
/// </summary>
public static class ExternalPrintIngest
{
    public static ExternalPrintIngestResult Ingest(ExternalPrintStore store, ExternalPrintJob job)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(job);
        if (string.IsNullOrWhiteSpace(job.Printer)) return new(ExternalPrintIngestOutcome.Rejected, null, "缺少打印机");
        if (job.JobId < 0) return new(ExternalPrintIngestOutcome.Rejected, null, "JobId 无效");

        var record = ExternalPrintRules.Normalize(new ExternalPrintRecord
        {
            JobId = job.JobId,
            Printer = job.Printer.Trim(),
            Document = job.Document,
            User = job.User,
            Pages = job.Pages,
            PagesSource = job.PagesSource,
            Duplex = job.Duplex,
            SimplexPages = job.SimplexPages,
            Color = job.Color,
            Copies = job.Copies,
            SizeBytes = job.SizeBytes,
            DetectedAt = job.DetectedAt,
            Submitted = job.Submitted,
            PrinterVirtual = job.PrinterVirtual,
            Status = ExternalPrintConstants.StatusNew,
        });
        if (ExternalPrintRules.AutoConfirmable(record)) record = record with { Status = "confirmed" };

        var existing = store.Load();
        if (existing.Any(item => item.Key == record.Key)) return new(ExternalPrintIngestOutcome.DuplicateKey, record, "同一作业事件已记账");
        if (existing.Any(item => item.Identity == record.Identity)) return new(ExternalPrintIngestOutcome.DuplicateIdentity, record, "同一作业身份已记账");
        if (!store.Add(record)) return new(ExternalPrintIngestOutcome.DuplicateKey, record, "写入时发现重复");
        return new(ExternalPrintIngestOutcome.Added, record);
    }
}
