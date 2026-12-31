using System.Text.Json.Nodes;
using Hn.Core.Duplex;

namespace Hn.Station;

// ---------------------------------------------------------------------------
// 冻结公共契约（Cloud / Printing / Runner / Control / CLI 均按此实现）
// 只放接口与记录定义，不实现 CloudLink / Runner / Printer 本体。
// ---------------------------------------------------------------------------

public sealed record CloudHttpResponse(
    int Status,
    byte[] Body,
    IReadOnlyDictionary<string, string>? Headers = null);

public sealed record CloudDownloadResult(
    int Status,
    long Bytes,
    string? ErrorBody = null);

public interface ICloudTransport : IDisposable
{
    Task<CloudHttpResponse> RequestAsync(
        string method,
        string url,
        IReadOnlyDictionary<string, string>? headers = null,
        byte[]? body = null,
        CancellationToken ct = default);

    Task<CloudDownloadResult> DownloadToFileAsync(
        string url,
        string destinationPath,
        IReadOnlyDictionary<string, string>? headers = null,
        long maxBytes = 100 * 1024 * 1024,
        CancellationToken ct = default);
}

public sealed record CloudPullResult(
    IReadOnlyList<JsonObject> Orders,
    bool TakeOrders = true,
    JsonObject? Raw = null,
    JsonObject? StationCapabilities = null);

public sealed record CloudReportOutcome(
    bool Sent,
    bool Queued,
    string Error = "");

public sealed record FlushResult(
    int Sent,
    int Failed,
    int Pending,
    double? NextWait = null,
    string LastError = "");

public sealed record CloudDownloadInfo(
    string Path,
    long Bytes,
    string Sha256,
    string Md5);

public interface IStationCloud : IDisposable
{
    StationConfig Config { get; }
    StationLedger Ledger { get; }

    Task<CloudPullResult> PullAsync(int? limit = null, CancellationToken ct = default);
    Task<IReadOnlyList<JsonObject>> PollCommandsAsync(int limit = 20, CancellationToken ct = default);
    Task<bool> AckCommandAsync(string cmdId, bool ok, string message = "", CancellationToken ct = default);
    Task<CloudReportOutcome> ReportAsync(StationMessage message, CancellationToken ct = default);
    Task SendNowAsync(StationMessage message, CancellationToken ct = default);
    Task<FlushResult> FlushOutboxAsync(bool force = false, int limit = 100, CancellationToken ct = default);

    Task<CloudDownloadInfo> DownloadToFileAsync(
        string url,
        string destinationPath,
        long maxBytes = 100 * 1024 * 1024,
        string? expectedSha256 = null,
        string? expectedMd5 = null,
        CancellationToken ct = default);

    void Close();
}

/// <summary>站点单任务打印参数（与 Python job_runner / printer_dryrun 口径一致）。</summary>
public sealed record StationPrintOptions
{
    public string ColorMode { get; init; } = "grayscale";
    public int PagesPerSheet { get; init; } = 1;
    public bool Collate { get; init; } = true;
    public string PptOptionsJson { get; init; } = "{}";
    public string PageRange { get; init; } = "";
    public string SimplexPages { get; init; } = "";
    public bool UploaderIsAdmin { get; init; }
    public bool AllowCloudCom { get; init; }
    public string ImageOrientation { get; init; } = "auto";
    public int Copies { get; init; } = 1;
    public string Duplex { get; init; } = "off";
    public string DuplexMode { get; init; } = "long-edge";
    public string Orientation { get; init; } = "";
    public string Paper { get; init; } = "A4";
    public string PrinterName { get; init; } = "";
    public string JobName { get; init; } = "HN station";
    public string SourceMd5 { get; init; } = "";
    public string FileName { get; init; } = "";
}

public sealed record StationCheckResult(bool Ok, string Detail);

public sealed record StationPrintResult(bool Ok, string Message);

/// <summary>
/// 已准备好的站点 PDF：
/// <para><see cref="SourcePageIndices"/> = 选中的 1-based 源页码；</para>
/// <para><see cref="EffectivePageIndices"/> = 最终待打印 PDF 的 1-based 页码（N-up 生效时 1..nupPages，否则同源页）；</para>
/// <para><see cref="EffectivePageRange"/> = 未 N-up 时保留原页码范围，N-up 生效时为空串。</para>
/// </summary>
public sealed record StationPreparedPdf(
    string PdfPath,
    int TotalPages,
    IReadOnlyList<int> SourcePageIndices,
    IReadOnlyList<int> EffectivePageIndices,
    string EffectivePageRange,
    int PagesPerSheet,
    bool NupApplied);

public interface IStationPrinter : IDisposable
{
    string PrinterName { get; }
    string Paper { get; }

    StationCheckResult CheckReady();
    StationPreparedPdf PreparePdf(string sourcePath, string outputPdfPath, string sourceMd5, StationPrintOptions options, CancellationToken ct = default);
    StationPrintResult PrintPdf(string pdfPath, StationPreparedPdf prepared, StationPrintOptions options, CancellationToken ct = default);
    PrintPlan PlanManualDuplex(StationPreparedPdf prepared, StationPrintOptions options, bool secondRotate180 = true);
    StationPrintResult PrintPlanPass(string pdfPath, PrintPlan plan, int which, bool secondRotate180, StationPrintOptions options, CancellationToken ct = default);
}

public interface IStationLog
{
    void Debug(string message);
    void Info(string message);
    void Warning(string message);
    void Error(string message);
}

/// <summary>默认空日志实现；单例 <see cref="Instance"/>，也可直接 new。</summary>
public sealed class NullStationLog : IStationLog
{
    public static NullStationLog Instance { get; } = new();

    public void Debug(string message) { }
    public void Info(string message) { }
    public void Warning(string message) { }
    public void Error(string message) { }
}
